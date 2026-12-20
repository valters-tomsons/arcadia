using System.Collections.Frozen;
using System.Data;
using Arcadia.EA;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NPTicket;

namespace Arcadia.Storage;

public sealed class Database
{
    private readonly ILogger _logger;
    private readonly IServiceProvider _serviceProvider;

    private readonly bool _initialized;
    private ulong _defaultUserId = 1000000000000;

    public Database(ILogger<Database> logger, IServiceProvider serviceProvider, IOptions<DebugSettings> options)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;

        if (options.Value.DisableDatabase) return;

        try
        {
            using var conn = _serviceProvider.GetRequiredService<IDbConnection>();

            conn.Execute("PRAGMA journal_mode=WAL;");

            conn.Execute("CREATE TABLE IF NOT EXISTS server_startup (started_at DATETIME DEFAULT CURRENT_TIMESTAMP)");

            conn.Execute(
            """
            CREATE TABLE IF NOT EXISTS onslaught_stats (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                MapKey TEXT NOT NULL,
                Difficulty TEXT NOT NULL,
                PlayerName TEXT NOT NULL,
                GameTime TEXT NOT NULL,
                FinishedAt DATETIME DEFAULT CURRENT_TIMESTAMP
            )
            """);

            conn.Execute(
            """
            CREATE TABLE IF NOT EXISTS login_metrics (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                Username TEXT NOT NULL,
                Platform TEXT NOT NULL,
                GameID TEXT NOT NULL,

                FirstLoginDate DATETIME DEFAULT CURRENT_TIMESTAMP,
                LastLoginDate DATETIME DEFAULT CURRENT_TIMESTAMP,
                LoginCount INTEGER DEFAULT 1,

                UNIQUE(Username, Platform, GameID)
            )
            """);

            conn.Execute(
            """
            CREATE TABLE IF NOT EXISTS stats (
                Username TEXT NOT NULL,
                Platform TEXT NOT NULL,
                Subdomain TEXT NOT NULL,
                Key TEXT NOT NULL,

                Value TEXT NOT NULL,

                PRIMARY KEY (Username, Platform, Subdomain, Key)
            ) WITHOUT ROWID
            """);

            conn.Execute(
            """
            CREATE TABLE IF NOT EXISTS users (
                UserId INTEGER PRIMARY KEY AUTOINCREMENT,
                Username TEXT NOT NULL,
                Platform TEXT NOT NULL,
                PlatformId INTEGER NULL,

                UNIQUE(Username, Platform)
            );

            INSERT OR IGNORE INTO sqlite_sequence (name, seq) 
            SELECT 'users', 1000000000000 
            WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = 'users');
            """);

            _initialized = true;
        }
        catch (Exception e)
        {
            _logger.LogCritical(e, "Failed to initialize database, it will not be used!");
        }
    }

    public void RecordStartup()
    {
        if (!_initialized) return;

        using var conn = _serviceProvider.GetRequiredService<IDbConnection>();
        conn.Execute("INSERT INTO server_startup DEFAULT VALUES");
    }

    public void RecordOnslaughtCompletion(OnslaughtLevelCompleteMessage[] messages)
    {
        if (messages.Length == 0 || !_initialized) return;

        try
        {
            using var conn = _serviceProvider.GetRequiredService<IDbConnection>();

            foreach (var msg in messages)
            {
                conn.Execute(
                """
                INSERT INTO onslaught_stats (
                    MapKey, 
                    Difficulty,
                    PlayerName,
                    GameTime
                ) VALUES (
                    @MapKey, 
                    @Difficulty, 
                    @PlayerName, 
                    @GameTime
                );
                """,
                new
                {
                    msg.MapKey,
                    msg.Difficulty,
                    msg.PlayerName,
                    GameTime = msg.GameTime.ToString()
                });
            }
        }
        catch (Exception e)
        {
            _logger.LogCritical(e, "Failed to record onslaught stats!");
        }
    }

    public void RecordLoginMetric(Ticket ticket, string platformName)
    {
        if (!_initialized) return;

        try
        {
            using var conn = _serviceProvider.GetRequiredService<IDbConnection>();

            conn.Execute(
            """
            INSERT INTO login_metrics (Username, Platform, GameID) 
            VALUES (@Username, @Platform, @GameID)
            ON CONFLICT(Username, Platform, GameID) 
            DO UPDATE SET 
                LoginCount = LoginCount + 1,
                LastLoginDate = CURRENT_TIMESTAMP
            """,
            new
            {
                ticket.Username,
                Platform = platformName,
                GameID = ticket.TitleId
            });
        }
        catch (Exception e)
        {
            _logger.LogCritical(e, "Failed to record login metric!");
        }
    }

    public IReadOnlyDictionary<string, string> GetStatsByUser(PlasmaUser user, string partitionId, string[] keys)
    {
        if (!_initialized ||
            keys.Length == 0 ||
            string.IsNullOrWhiteSpace(user.Username) ||
            string.IsNullOrWhiteSpace(user.Platform)
        ) return FrozenDictionary<string, string>.Empty;

        var subdomain = partitionId.Split('/').LastOrDefault();
        if (string.IsNullOrWhiteSpace(subdomain)) return FrozenDictionary<string, string>.Empty;

        try
        {
            using var conn = _serviceProvider.GetRequiredService<IDbConnection>();

            var results = conn.Query(
            """
            SELECT Key, Value
            FROM stats
            WHERE 
                Username = @Username AND
                Platform = @Platform AND
                Subdomain = @Subdomain AND
                Key in @Keys
            """,
            new
            {
                user.Username,
                user.Platform,
                Subdomain = subdomain,
                Keys = keys
            })?.ToDictionary(
                row => (string)row.Key!,
                row => (string)row.Value!
            );

            return results ?? [];
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to get stats: {Message}", e.Message);
            return FrozenDictionary<string, string>.Empty;
        }
    }

    /// <summary>
    /// Applies rank UpdateStats updates. Type (ut) is 0 set, 1 high, 2 low, 3 increment, 4 decrement. Games send values
    /// as offsets from their own defaults, so a missing value counts as 0.
    /// </summary>
    public void UpdateStatsByUser(PlasmaUser user, string partitionId, IEnumerable<(string Key, int Type, double Value)> stats)
    {
        if (!_initialized ||
            string.IsNullOrWhiteSpace(user.Username) ||
            string.IsNullOrWhiteSpace(user.Platform)
        ) return;

        var subdomain = partitionId.Split('/').LastOrDefault();
        if (string.IsNullOrWhiteSpace(subdomain)) return;

        try
        {
            var updates = stats.Select(x => new
            {
                user.Username,
                user.Platform,
                Subdomain = subdomain,
                x.Key,
                x.Type,
                x.Value
            });

            using var conn = _serviceProvider.GetRequiredService<IDbConnection>();

            conn.Execute(
            """
            INSERT OR REPLACE INTO stats (Username, Platform, Subdomain, Key, Value)
            SELECT @Username, @Platform, @Subdomain, @Key,
                CASE @Type
                    WHEN 1 THEN COALESCE(MAX(Current, @Value), @Value)
                    WHEN 2 THEN COALESCE(MIN(Current, @Value), @Value)
                    WHEN 3 THEN COALESCE(Current, 0) + @Value
                    WHEN 4 THEN COALESCE(Current, 0) - @Value
                    ELSE @Value
                END
            FROM (SELECT (SELECT CAST(Value AS REAL) FROM stats WHERE Username = @Username AND Platform = @Platform AND Subdomain = @Subdomain AND Key = @Key) AS Current)
            """,
            updates);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to update stats: {Message}", e.Message);
        }
    }

    public record TopStatRow(ulong UserId, string Username, string Value, Dictionary<string, string> Extra);

    /// <summary>Leaderboard: players of the partition ordered by a stat, 1-based inclusive rank range.</summary>
    public IReadOnlyList<TopStatRow> GetTopStats(string partitionId, string key, int minRank, int maxRank, bool descending, string[] extraKeys)
    {
        if (!_initialized || maxRank < minRank || minRank < 1) return [];

        var subdomain = partitionId.Split('/').LastOrDefault();
        if (string.IsNullOrWhiteSpace(subdomain)) return [];

        try
        {
            using var conn = _serviceProvider.GetRequiredService<IDbConnection>();

            var order = descending ? "DESC" : "ASC";
            var rows = conn.Query(
            $"""
            SELECT u.UserId AS UserId, s.Username AS Username, s.Platform AS Platform, s.Value AS Value
            FROM stats s
            JOIN users u ON u.Username = s.Username AND u.Platform = s.Platform
            WHERE s.Subdomain = @Subdomain AND s.Key = @Key
            ORDER BY CAST(s.Value AS REAL) {order}, s.Username ASC
            LIMIT @Limit OFFSET @Offset
            """,
            new { Subdomain = subdomain, Key = key, Limit = maxRank - minRank + 1, Offset = minRank - 1 }).ToList();

            var extras = conn.Query(
                "SELECT Username, Platform, Key, Value FROM stats WHERE Subdomain = @Subdomain AND Key IN @Keys AND Username IN @Usernames",
                new { Subdomain = subdomain, Keys = extraKeys, Usernames = rows.Select(x => (string)x.Username).ToArray() })
                .ToLookup(x => ((string)x.Username, (string)x.Platform));

            var result = new List<TopStatRow>();
            foreach (var row in rows)
            {
                var extra = new Dictionary<string, string>();
                foreach (var e in extras[((string)row.Username, (string)row.Platform)]) extra[(string)e.Key] = (string)e.Value;

                result.Add(new TopStatRow((ulong)(long)row.UserId, (string)row.Username, (string)row.Value, extra));
            }

            return result;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to get top stats: {Message}", e.Message);
            return [];
        }
    }

    /// <summary>A user's value and 1-based rank for the given key, or null if they have none.</summary>
    public (string Value, int Rank)? GetUserRank(PlasmaUser user, string partitionId, string key, bool descending)
    {
        if (!_initialized ||
            string.IsNullOrWhiteSpace(key) ||
            string.IsNullOrWhiteSpace(user.Username) ||
            string.IsNullOrWhiteSpace(user.Platform)
        ) return null;

        var subdomain = partitionId.Split('/').LastOrDefault();
        if (string.IsNullOrWhiteSpace(subdomain)) return null;

        try
        {
            using var conn = _serviceProvider.GetRequiredService<IDbConnection>();

            // Same ordering as GetTopStats: value, then username
            var ahead = descending ? ">" : "<";
            var row = conn.QueryFirstOrDefault(
            $"""
            SELECT
                s.Value AS Value,
                1 + (
                    SELECT COUNT(*) FROM stats o
                    JOIN users ou ON ou.Username = o.Username AND ou.Platform = o.Platform
                    WHERE o.Subdomain = s.Subdomain AND o.Key = s.Key AND (
                        CAST(o.Value AS REAL) {ahead} CAST(s.Value AS REAL) OR
                        (CAST(o.Value AS REAL) = CAST(s.Value AS REAL) AND o.Username < s.Username)
                    )
                ) AS Rank
            FROM stats s
            WHERE s.Username = @Username AND s.Platform = @Platform AND s.Subdomain = @Subdomain AND s.Key = @Key
            """,
            new { user.Username, user.Platform, Subdomain = subdomain, Key = key });

            if (row is null) return null;
            return ((string)row.Value, (int)(long)row.Rank);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to get user rank: {Message}", e.Message);
            return null;
        }
    }

    public double SumStats(string partitionId, string key)
    {
        if (!_initialized) return 0;

        var subdomain = partitionId.Split('/').LastOrDefault();

        try
        {
            using var conn = _serviceProvider.GetRequiredService<IDbConnection>();
            return conn.ExecuteScalar<double?>("SELECT SUM(CAST(Value AS REAL)) FROM stats WHERE Subdomain = @Subdomain AND Key = @Key", new { Subdomain = subdomain, Key = key }) ?? 0;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to sum stats: {Message}", e.Message);
            return 0;
        }
    }

    public PlasmaUser GetOrCreateUser(string username, string platformName, ulong? platformId)
    {
        if (!_initialized)
        {
            return new()
            {
                UserId = Interlocked.Increment(ref _defaultUserId),
                Platform = platformName,
                Username = username
            };
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(platformName);

        using var conn = _serviceProvider.GetRequiredService<IDbConnection>();

        var user = conn.QueryFirstOrDefault<PlasmaUser?>(
        """
            SELECT * FROM users 
            WHERE Username = @Username AND Platform = @Platform;
            """,
        new { Username = username, Platform = platformName });

        if (user is not null) return user;

        var userId = conn.ExecuteScalar<ulong>(
        """
            INSERT INTO users (Username, Platform, PlatformId) 
            VALUES (@Username, @Platform, @PlatformId)
            RETURNING UserId;
            """,
        new { Username = username, Platform = platformName, PlatformId = platformId });

        return new()
        {
            UserId = userId,
            Username = username,
            Platform = platformName,
            PlatformId = platformId
        };
    }

    public PlasmaUser? FindUserByName(string username, string prefferedPlatform)
    {
        if (!_initialized) return null;

        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefferedPlatform);

        using var conn = _serviceProvider.GetRequiredService<IDbConnection>();

        return conn.QueryFirstOrDefault<PlasmaUser?>(
        """
            SELECT * FROM users 
            WHERE Username = @Username
            ORDER BY 
                CASE WHEN Platform = @Platform THEN 0 ELSE 1 END,
                Platform
            """,
        new { Username = username, Platform = prefferedPlatform });
    }

    public PlasmaUser? FindUserById(ulong userId)
    {
        if (!_initialized) return null;

        ArgumentOutOfRangeException.ThrowIfZero(userId);

        using var conn = _serviceProvider.GetRequiredService<IDbConnection>();

        return conn.QueryFirstOrDefault<PlasmaUser?>(
        """
            SELECT * FROM users 
            WHERE UserId = @UserId
            """,
        new { UserId = userId });
    }
}
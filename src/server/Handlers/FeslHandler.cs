using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using Arcadia.EA;
using Arcadia.EA.Constants;
using Arcadia.EA.Ports;
using Arcadia.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NPTicket;

namespace Arcadia.Handlers;

public class FeslHandler
{
    private readonly FrozenDictionary<string, Func<Packet, Task>> _handlers;

    private readonly ILogger<FeslHandler> _logger;
    private readonly IOptions<ArcadiaSettings> _settings;
    private readonly SharedCounters _sharedCounters;
    private readonly ConnectionManager _sharedCache;
    private readonly IEAConnection _conn;
    private readonly StatsStorage _stats;
    private readonly Database _db;

    private PlasmaSession? _session;

    private const string MissingStatValue = "0.0";

    private string clientString = string.Empty;
    private string partitionId = string.Empty;
    private string subDomain = string.Empty;

    private decimal? beachModVersion = null;
    private const decimal MinBeachModVersion = 0.6M;

    private readonly static TimeSpan PingPeriod = TimeSpan.FromSeconds(60);
    private readonly static TimeSpan MemCheckPeriod = TimeSpan.FromSeconds(120);
    private static int? DefaultTheaterPort;

    private readonly Timer _pingTimer;
    private readonly Timer _memchTimer;

    public FeslHandler(IEAConnection conn, ILogger<FeslHandler> logger, IOptions<ArcadiaSettings> settings, SharedCounters sharedCounters, ConnectionManager sharedCache, StatsStorage stats, Database db)
    {
        _logger = logger;
        _settings = settings;
        _sharedCounters = sharedCounters;
        _sharedCache = sharedCache;
        _conn = conn;
        _stats = stats;
        _db = db;

        _pingTimer = new(async _ => await SendPing(), null, Timeout.Infinite, Timeout.Infinite);
        _memchTimer = new(async _ => await SendMemCheck(), null, Timeout.Infinite, Timeout.Infinite);
        DefaultTheaterPort ??= settings.Value.ListenPorts.First(PortExtensions.IsTheater);

        _handlers = new Dictionary<string, Func<Packet, Task>>()
        {
            ["fsys/Hello"] = HandleHello,
            ["mods/Hello"] = HandleModsHello,
            ["fsys/MemCheck"] = HandleMemCheck,
            ["fsys/Ping"] = HandlePing,
            ["fsys/GetPingSites"] = HandleGetPingSites,
            ["fsys/Goodbye"] = HandleGoodbye,
            ["pnow/Start"] = HandlePlayNow,
            ["acct/NuPS3Login"] = HandleNuPs3Login,
            ["acct/PS3Login"] = HandlePs3Login,
            ["acct/NuLogin"] = HandleNuLogin,
            ["acct/Login"] = HandleLogin,
            ["acct/NuGetPersonas"] = HandleNuGetPersonas,
            ["acct/NuLoginPersona"] = HandleNuLoginPersona,
            ["acct/NuGetTos"] = HandleGetTos,
            ["acct/GetTos"] = HandleGetTos,
            ["acct/NuPS3AddAccount"] = HandleAddAccount,
            ["acct/LookupUserInfo"] = HandleLookupUserInfo,
            ["acct/NuLookupUserInfo"] = HandleLookupUserInfo,
            ["acct/NuGetEntitlements"] = HandleNuGetEntitlements,
            ["acct/NuGetEntitlementCount"] = HandleNuGetEntitlementCount,
            ["acct/NuEntitleUser"] = HandleNuEntitleUser,
            ["acct/GetEntitlementByBundle"] = HandleGetEntitlementByBundle,
            ["subs/GetEntitlementByBundle"] = HandleGetEntitlementByBundle,
            ["acct/GetLockerURL"] = HandleGetLockerUrl,
            ["recp/GetRecord"] = HandleGetRecord,
            ["recp/GetRecordAsMap"] = HandleGetRecordAsMap,
            ["asso/GetAssociations"] = HandleGetAssociations,
            ["pres/PresenceSubscribe"] = HandlePresenceSubscribe,
            ["pres/SetPresenceStatus"] = HandleSetPresenceStatus,
            ["rank/GetStats"] = HandleGetStats,
            ["rank/GetStatsForOwners"] = HandleGetStats,
            ["rank/GetTopNAndStats"] = HandleGetTopNAndStats,
            ["rank/GetRankedStats"] = HandleGetRankedStats,
            ["rank/GetRankedStatsForOwners"] = HandleGetRankedStatsForOwners,
            ["rank/UpdateStats"] = HandleUpdateStats,
            ["xmsg/GetMessages"] = HandleGetMessages,
            ["acct/GetTelemetryToken"] = HandleGetTelemetryToken,

            // Don't warn for known safe stubs
            ["acct/NuGrantEntitlement"] = AcknowledgeRequest,
            ["xmsg/ModifySettings"] = AcknowledgeRequest,
            ["mtrx/ReportMetrics"] = AcknowledgeRequest,
            ["rank/ReportMetrics"] = AcknowledgeRequest,
            ["pnow/ReportMetrics"] = AcknowledgeRequest,
            ["pnow/Cancel"] = AcknowledgeRequest
        }.ToFrozenDictionary();
    }

    public async Task<PlasmaSession> HandleClientConnection(Stream network, string clientEndpoint, string serverEndpoint, CancellationToken ct)
    {
        try
        {
            _conn.Initialize(network, clientEndpoint, serverEndpoint, ct);
            await foreach (var packet in _conn.ReceiveAsync(_logger))
            {
                await HandlePacket(packet);
            }

        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error in fesl: {Message}", e.Message);
        }
        finally
        {
            await DisposeTimers();
        }

        if (_session is not null)
        {
            await _sharedCache.RemovePlasmaSession(_session);

            if (Utils.IsGodfather2Partition(_session.PartitionId))
            {
                await BroadcastPresence(_session, "disc");
            }
        }

        _logger.LogInformation("Closing FESL connection: {clientEndpoint} | {name}", clientEndpoint, _session?.User.Username);

        return _session ?? new()
        {
            FeslConnection = _conn,
            User = new()
            {
                UserId = 0,
                Username = string.Empty,
                Platform = string.Empty
            },
            LKEY = string.Empty,
            ClientString = string.Empty,
            PartitionId = string.Empty
        };
    }

    public async Task HandlePacket(Packet packet)
    {
        var reqTxn = packet.TXN;
        var packetType = packet.Type;
        _handlers.TryGetValue($"{packetType}/{reqTxn}", out var handler);

        if (handler is not null)
        {
            await handler(packet);
        }
        else
        {
            _logger.LogWarning("Unknown packet type: {type}, TXN: {txn}", packet.Type, reqTxn);
            await AcknowledgeRequest(packet);
        }
    }

    private async Task HandleHello(Packet request)
    {
        clientString = request["clientString"];
        subDomain = clientString.Split('-').First().ToUpperInvariant();
        partitionId = $"/{request["sku"]}/{subDomain}";

        const string hostName = "theater.ps3.arcadia";

        var currentTime = DateTime.UtcNow.ToString("MMM-dd-yyyy HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        var serverHelloData = new Dictionary<string, string>
                {
                    { "domainPartition.domain", request["sku"] },
                    { "messengerIp", _settings.Value.MessengerAddress ?? hostName },
                    { "messengerPort", $"{_settings.Value.MessengerPort}" },
                    { "domainPartition.subDomain", subDomain },
                    { "TXN", "Hello" },
                    { "activityTimeoutSecs", "0" },
                    { "curTime", currentTime },
                    { "theaterIp", _settings.Value.TheaterAddress ?? hostName },
                    { "theaterPort", $"{DefaultTheaterPort}" }
                };

        if (request["clientString"].StartsWith("skate2"))
        {
            serverHelloData.Add("customUrl", (_settings.Value.TheaterAddress ?? hostName) + "/customUrl");
        }

        var helloPacket = new Packet("fsys", FeslTransmissionType.SinglePacketResponse, request.Id, serverHelloData);
        await _conn.SendPacket(helloPacket);
        await SendMemCheck();
    }

    private Task HandleModsHello(Packet request)
    {
        var identifier = request.DataDict.GetValueOrDefault("BEACHMOD")?.Trim() ?? string.Empty;
        beachModVersion = decimal.Parse(identifier.TrimStart('v'), CultureInfo.InvariantCulture);

        _logger.LogInformation("BeachMod {ModVersion} client detected", beachModVersion);
        return Task.CompletedTask;
    }

    private async Task HandleGoodbye(Packet request)
    {
        var response = new Dictionary<string, string> { { "TXN", request.TXN } };
        await _conn.SendPacket(new Packet(request.Type, FeslTransmissionType.SinglePacketResponse, request.Id, response));
        await _conn.Terminate();
    }

    private async Task HandlePlayNow(Packet request)
    {
        var pnowId = _sharedCounters.GetNextPnowId();

        await _conn.SendPacket(
            new(request.Type, FeslTransmissionType.SinglePacketResponse, request.Id, new()
            {
                { "TXN", "Start" },
                { "id.id", $"{pnowId}" },
                { "id.partition", partitionId },
            })
        );

        var pnowResult = new Dictionary<string, string>
        {
            { "TXN", "Status" },
            { "id.id", $"{pnowId}" },
            { "id.partition", partitionId },
            { "sessionState", "COMPLETE" },
        };

        if (_session is null) throw new();

        // Playgroups (TYPE=P, e.g. BF1943 squads) are lobbies, not games to play in
        var servers = _sharedCache.GetPartitionServers(partitionId).Where(x => x.CanJoin && x.UID != _session.User.UserId && x.Data.GetValueOrDefault("TYPE") != "P").ToArray();
        if (servers.Length > 0)
        {
            var listGames = request["players.0.props.{sessionType}"] == "listServers";

            pnowResult.Add("props.{}", "3");
            pnowResult.Add("props.{resultType}", listGames ? PlayNowResultType.LIST : PlayNowResultType.JOIN);
            pnowResult.Add("props.{avgFit}", "1.0");
            pnowResult.Add("props.{games}.[]", $"{servers.Length}");

            for (var i = 0; i < servers.Length; i++)
            {
                pnowResult.Add($"props.{{games}}.{i}.gid", $"{servers[i].GID}");
                pnowResult.Add($"props.{{games}}.{i}.lid", $"{servers[i].LID}");
            }
        }
        else if (_session?.PartitionId.EndsWith("MOHAIR") == true)
        {
            pnowResult.Add("props.{}", "1");
            pnowResult.Add("props.{resultType}", PlayNowResultType.NOMATCH);
        }
        else
        {
            pnowResult.Add("props.{}", "1");
            pnowResult.Add("props.{resultType}", PlayNowResultType.NOSERVER);
        }

        await _conn.SendPacket(new(request.Type, FeslTransmissionType.SinglePacketResponse, request.Id, pnowResult));
    }

    private async Task HandleGetRecord(Packet request)
    {
        var responseData = new Dictionary<string, string>
        {
            { "TXN", request.TXN },
            { "localizedMessage", "Nope" },
            { "errorContainer.[]", "0" },
            { "errorCode", "5000" },
        };

        await _conn.SendPacket(new Packet("recp", FeslTransmissionType.SinglePacketResponse, request.Id, responseData));
    }

    private async Task HandleGetRecordAsMap(Packet request)
    {
        var responseData = new Dictionary<string, string>
        {
            { "TXN", request.TXN },
            { "TTL", "0" },
            { "state", "1" },
            { "values.{}", "0" }
        };

        await _conn.SendPacket(new Packet("recp", FeslTransmissionType.SinglePacketResponse, request.Id, responseData));
    }

    private async Task HandleGetStats(Packet request)
    {
        // Override BF1943 minimum player count requirement
        // if (request["keys.1"] == "pm_minplayers")
        // {
        //     responseData.Add("stats.[]", "1");
        //     responseData.Add("stats.0.key", "pm_minplayers");
        //     responseData.Add("stats.0.value", "1.0");
        // }

        if (_session is null) throw new NotImplementedException();

        var responseData = new Dictionary<string, string>
        {
            { "TXN", "GetStats" },
        };

        var keysStr = request.DataDict["keys.[]"] ?? "0";
        responseData.Add("stats.[]", keysStr);

        var keyCount = int.Parse(keysStr, CultureInfo.InvariantCulture);
        if (keyCount > 2000)
        {
            throw new($"Too many stat keys '{keyCount}' in a request!");
        }

        var keys = new string[keyCount];
        var values = new string[keyCount];

        for (var i = 0; i < keyCount; i++)
        {
            keys[i] = request.DataDict[$"keys.{i}"];
            values[i] = string.Empty;
        }

        IReadOnlyDictionary<string, string> keyResults;
        if (request["ownerType"] == "11")
        {
            // Game-wide values: BF1943 unlocks Coral Sea once global_kills (everyone's kills) reaches 1,000,000
            keyResults = new Dictionary<string, string> { ["global_kills"] = _db.SumStats(_session.PartitionId, "kills").ToString(CultureInfo.InvariantCulture) };
        }
        else
        {
            var owner = FindStatsOwner(request["owner"]);
            keyResults = owner is null ? new Dictionary<string, string>() : _db.GetStatsByUser(owner, _session.PartitionId, keys);

            // BF1943 score is derived (template formula), the game only uploads its parts
            if (owner is not null && _session.PartitionId.EndsWith("/BEACH") && keys.Contains("score"))
            {
                var parts = _db.GetStatsByUser(owner, _session.PartitionId, ["sc_general", "sc_team", "sc_bonus", "sc_squad", "sc_objective"]);
                if (parts.Count > 0)
                {
                    var score = parts.Values.Sum(x => double.Parse(x, CultureInfo.InvariantCulture));
                    keyResults = new Dictionary<string, string>(keyResults) { ["score"] = score.ToString(CultureInfo.InvariantCulture) };
                }
            }
        }

        for (var i = 0; i < keyCount; i++)
        {
            var key = keys[i];

            responseData.Add($"stats.{i}.key", key);
            responseData.Add($"stats.{i}.value", keyResults.GetValueOrDefault(key) ?? MissingStatValue);
        }

        var packet = new Packet("rank", FeslTransmissionType.SinglePacketResponse, request.Id, responseData);
        await _conn.SendPacket(packet);
    }

    private async Task HandleGetRankedStats(Packet request)
    {
        if (_session is null) throw new NotImplementedException();

        var responseData = new Dictionary<string, string>
        {
            { "TXN", request.TXN },
            { "rankedStats.[]", "1" }, // request.DataDict["owners.[]"];
            { "rankedStats.0.ownerId", request["owners.0.ownerId"] },
            { "rankedStats.0.ownerType", "1" },
        };

        var keysStr = request.DataDict["keys.[]"] ?? "0";
        responseData.Add("rankedStats.0.rankedStats.[]", keysStr);

        var keyCount = int.Parse(keysStr, CultureInfo.InvariantCulture);
        if (keyCount > 2000)
        {
            throw new($"Too many stat keys '{keyCount}' in a request!");
        }

        var keys = new string[keyCount];
        for (var i = 0; i < keyCount; i++)
        {
            keys[i] = request.DataDict[$"keys.{i}"];
        }

        var keyResults = _db.GetStatsByUser(_session.User, _session.PartitionId, keys);
        for (var i = 0; i < keyCount; i++)
        {
            var key = keys[i];

            responseData.Add($"stats.{i}.key", key);
            responseData.Add($"stats.{i}.value", keyResults.GetValueOrDefault(key) ?? MissingStatValue);
            responseData.Add($"stats.{i}.rank", "-1");
        }

        var packet = new Packet(request.Type, FeslTransmissionType.SinglePacketResponse, request.Id, responseData);
        await _conn.SendPacket(packet);
    }

    private async Task HandleGetTopNAndStats(Packet request)
    {
        var responseData = new Dictionary<string, string> { { "TXN", request.TXN } };

        _ = int.TryParse(request["minRank"], out var minRank);
        _ = int.TryParse(request["maxRank"], out var maxRank);
        _ = int.TryParse(request["rankOrder"], out var rankOrder);
        _ = int.TryParse(request["keys.[]"], out var keyCount);
        if (keyCount is < 0 or > 200) keyCount = 0;

        // Raw client values: clamp before computing the range so extreme values can't overflow past the cap
        minRank = Math.Max(minRank, 1);
        maxRank = (int)Math.Min(maxRank, minRank + 199L);

        var extraKeys = new string[keyCount];
        for (var i = 0; i < keyCount; i++) extraKeys[i] = request[$"keys.{i}"];

        IReadOnlyList<Database.TopStatRow> rows = _session is null || string.IsNullOrEmpty(request["key"])
            ? Array.Empty<Database.TopStatRow>()
            : _db.GetTopStats(_session.PartitionId, request["key"], minRank, maxRank, descending: rankOrder == 0, extraKeys);

        responseData.Add("stats.[]", $"{rows.Count}");
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            responseData.Add($"stats.{i}.rank", $"{minRank + i}");
            responseData.Add($"stats.{i}.owner", $"{row.UserId}");
            responseData.Add($"stats.{i}.name", row.Username);
            responseData.Add($"stats.{i}.value", row.Value);
            responseData.Add($"stats.{i}.text", row.Value);

            // the client reads the additional stat count from entry 0 only, so every entry carries the full key list
            responseData.Add($"stats.{i}.addStats.[]", $"{keyCount}");
            for (var j = 0; j < keyCount; j++)
            {
                var value = row.Extra.GetValueOrDefault(extraKeys[j]) ?? MissingStatValue;
                responseData.Add($"stats.{i}.addStats.{j}.key", extraKeys[j]);
                responseData.Add($"stats.{i}.addStats.{j}.value", value);
                responseData.Add($"stats.{i}.addStats.{j}.text", value);
            }
        }

        if (rows.Count == 0)
        {
            responseData.Add("stats.0.addStats.[]", "0");
        }

        var packet = new Packet(request.Type, FeslTransmissionType.SinglePacketResponse, request.Id, responseData);
        await _conn.SendPacket(packet);
    }

    private async Task HandleGetRankedStatsForOwners(Packet request)
    {
        if (_session is null) throw new NotImplementedException();

        var keyCount = int.Parse(request.DataDict.GetValueOrDefault("keys.[]", "0"));
        var ownerCount = int.Parse(request.DataDict.GetValueOrDefault("owners.[]", "0"));

        var responseData = new Dictionary<string, string>
        {
            { "TXN", request.TXN },
            { "rankedStats.[]", $"{ownerCount}" },
            { "rankedStats.0.rankedStats.[]", $"{keyCount}" }
        };

        var keys = new string[keyCount];
        for (var i = 0; i < keyCount; i++)
        {
            keys[i] = request.DataDict[$"keys.{i}"];
        }

        for (var i = 0; i < ownerCount; i++)
        {
            var ownerId = request.DataDict[$"owners.{i}.ownerId"];
            var owner = FindStatsOwner(ownerId);
            var ownerResults = owner is null ? new Dictionary<string, string>() : _db.GetStatsByUser(owner, _session.PartitionId, keys);
            responseData.Add($"rankedStats.{i}.ownerId", ownerId);
            responseData.Add($"rankedStats.{i}.ownerType", "1");

            for (var j = 0; j < keyCount; j++)
            {
                var statName = request.DataDict[$"keys.{j}"];
                responseData.Add($"rankedStats.{i}.rankedStats.{j}.key", statName);
                responseData.Add($"rankedStats.{i}.rankedStats.{j}.value", ownerResults.GetValueOrDefault(keys[j], MissingStatValue));
                responseData.Add($"rankedStats.{i}.rankedStats.{j}.rank", "-1");
            }
        }

        var packet = new Packet(request.Type, FeslTransmissionType.SinglePacketResponse, request.Id, responseData);
        await _conn.SendPacket(packet);
    }

    private static Packet CreatePresenceEvent(PlasmaSession subject, string show, bool initial)
    {
        var data = new Dictionary<string, string>
        {
            { "TXN", "AsyncPresenceStatusEvent" },
            { "owner.id", $"{subject.User.UserId}" },
            { "owner.name", subject.User.Username },
            { "owner.type", "1" },
            { "initial", initial ? "1" : "0" },
            { "status.show", show },
            { "status.status", subject.PresenceText },
            { "status.attributes.{joinable}", subject.PresenceJoinable ? "true" : "false" },
            { "status.attributes.{voiceenabled}", "false" },
            { "status.attributes.{passive}", "false" },
            { "status.attributes.[]", "3" },
        };

        return new Packet("pres", FeslTransmissionType.SinglePacketRequest, 0, data);
    }

    private async Task BroadcastPresence(PlasmaSession subject, string show)
    {
        foreach (var subscriber in _sharedCache.FindPresenceSubscribers(subject.PartitionId, subject.User.UserId))
        {
            if (subscriber.FeslConnection is null) continue;

            try
            {
                await subscriber.FeslConnection.SendPacket(CreatePresenceEvent(subject, show, initial: false));
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Failed to deliver presence update to {User}", subscriber.User.Username);
            }
        }
    }

    private async Task HandleSetPresenceStatus(Packet request)
    {
        // Only Godfather 2 tracks presence; other games get the plain acknowledgement
        if (_session is null || !Utils.IsGodfather2Partition(_session.PartitionId))
        {
            await AcknowledgeRequest(request);
            return;
        }

        var show = request["status.show"];
        _session.PresenceShow = string.IsNullOrEmpty(show) ? "chat" : show;
        _session.PresenceText = request["status.status"];
        _session.PresenceJoinable = request["status.attributes.{joinable}"] == "true";

        await AcknowledgeRequest(request);
        await BroadcastPresence(_session, _session.PresenceShow);
    }

    private async Task HandlePresenceSubscribe(Packet request)
    {
        if (_session is null) throw new NotImplementedException();

        if (Utils.IsGodfather2Partition(_session.PartitionId))
        {
            await HandleGodfather2PresenceSubscribe(request, _session);
            return;
        }

        var responseData = new Dictionary<string, string>
        {
            { "TXN", "PresenceSubscribe" },
            { "responses.0.outcome", "0" },
            { "responses.[]", "1" },
            { "responses.0.owner.type", "1" },
            { "responses.0.owner.id", $"{_session.User.UserId}" },
        };

        var packet = new Packet("pres", FeslTransmissionType.SinglePacketResponse, request.Id, responseData);
        await _conn.SendPacket(packet);
    }

    private async Task HandleGodfather2PresenceSubscribe(Packet request, PlasmaSession session)
    {
        _ = int.TryParse(request["requests.[]"], out var requestCount);
        var watched = new List<(ulong UserId, string Name, PlasmaSession? Online)>();

        for (var i = 0; i < requestCount; i++)
        {
            _ = ulong.TryParse(request[$"requests.{i}.userId"], out var userId);

            // userId 0 = friend that has no account yet; answer it, but there is nothing to subscribe to
            if (userId == 0)
            {
                watched.Add((0, string.Empty, null));
                continue;
            }

            var online = _sharedCache.FindSessionByUID(userId);
            var name = online?.User.Username ?? _db.FindUserById(userId)?.Username ?? string.Empty;
            session.PresenceSubscriptions.Add(userId);
            watched.Add((userId, name, online));
        }

        var responseData = new Dictionary<string, string>
        {
            { "TXN", "PresenceSubscribe" },
            { "responses.[]", $"{watched.Count}" },
        };

        for (var i = 0; i < watched.Count; i++)
        {
            responseData.Add($"responses.{i}.outcome", "0");
            responseData.Add($"responses.{i}.owner.type", "1");
            responseData.Add($"responses.{i}.owner.id", $"{watched[i].UserId}");
            responseData.Add($"responses.{i}.owner.name", watched[i].Name);
        }

        await _conn.SendPacket(new Packet("pres", FeslTransmissionType.SinglePacketResponse, request.Id, responseData));

        // The friends list only turns green after an initial async status event for each online friend
        foreach (var (_, _, online) in watched)
        {
            if (online is null || online.PartitionId != session.PartitionId) continue;
            await _conn.SendPacket(CreatePresenceEvent(online, online.PresenceShow, initial: true));
        }
    }

    private async Task HandleLookupUserInfo(Packet request)
    {
        if (_session is null) throw new NotImplementedException();

        int queryCount = 0;
        if (request.DataDict.TryGetValue("userInfo.[]", out var reqCount) && !string.IsNullOrWhiteSpace(reqCount))
        {
            queryCount = int.Parse(reqCount);
        }

        var responseData = new Dictionary<string, string>
        {
            { "TXN", request.TXN },
            { "userInfo.[]", $"{queryCount}" }
        };

        for (var i = 0; i < queryCount; i++)
        {
            var username = request[$"userInfo.{i}.userName"];
            var userId = request[$"userInfo.{i}.userId"];

            PlasmaUser? user = null;
            if (!string.IsNullOrWhiteSpace(username))
            {
                responseData.Add($"userInfo.{i}.userName", username);
                user = _db.FindUserByName(username, _session.User.Platform);
            }
            else if (!string.IsNullOrWhiteSpace(userId))
            {
                responseData.Add($"userInfo.{i}.userId", userId);
                user = _db.FindUserById(ulong.Parse(userId));
            }

            if (user is null) continue;

            responseData.TryAdd($"userInfo.{i}.userId", $"{user.UserId}");
            responseData.TryAdd($"userInfo.{i}.userName", user.Username);
            responseData.Add($"userInfo.{i}.namespace", "PS3_SUB");

            if (user.PlatformId is null || user.PlatformId == 0) continue;
            responseData.Add($"userInfo.{i}.xuid", $"{user.PlatformId}");
        }

        var packet = new Packet("acct", FeslTransmissionType.SinglePacketResponse, request.Id, responseData);
        await _conn.SendPacket(packet);
    }

    private async Task HandleGetAssociations(Packet request)
    {
        if (_session is null) throw new NotImplementedException();

        var assoType = request.DataDict["type"] as string ?? string.Empty;
        var responseData = new Dictionary<string, string>
        {
            { "TXN", "GetAssociations" },
            { "domainPartition.domain", request.DataDict["domainPartition.domain"] },
            { "domainPartition.subDomain", request.DataDict["domainPartition.subDomain"] },
            { "owner.id", $"{_session.User.UserId}" },
            { "owner.type", "1" },
            { "type", assoType },
            { "owner.name", _session.User.Username },
            { "maxListSize", "100" },
            { "members.[]", "0" },
        };

        var packet = new Packet("asso", FeslTransmissionType.SinglePacketResponse, request.Id, responseData);
        await _conn.SendPacket(packet);
    }

    private async Task HandleGetPingSites(Packet request)
    {
        var responseData = new Dictionary<string, string>
        {
            { "TXN", "GetPingSites" },
            { "pingSite.[]", "0"},
            { "minPingSitesToPing", "0"}
        };

        var packet = new Packet("fsys", FeslTransmissionType.SinglePacketResponse, request.Id, responseData);
        await _conn.SendPacket(packet);
    }

    private async Task HandleGetTos(Packet request)
    {
        var tos = "Welcome to Arcadia!\nBeware, here be dragons!";

        if (beachModVersion is not null && beachModVersion < MinBeachModVersion)
        {
            tos = """
            NOTICE!

            Your Beachmod version is outdated, you won't be able to play online!
            Update Beachmod or uninstall it.
            """;
        }

        var data = new Dictionary<string, string>
        {
            { "TXN", request.TXN },
            { "version", "20426_17.20426_17" },
            { "tos", $"{System.Net.WebUtility.UrlEncode(tos).Replace('+', ' ')}" },
        };

        var packet = new Packet("acct", FeslTransmissionType.SinglePacketResponse, request.Id, data);
        await _conn.SendPacket(packet);
    }

    private async Task HandleLogin(Packet request)
    {
        var name = request["name"];
        if (string.IsNullOrWhiteSpace(name)) throw new("Rejecting empty username!");

        _session = await _sharedCache.CreatePlasmaConnection(_conn, name, clientString, partitionId, "PC", null);

        await _conn.SendPacket(new("acct", FeslTransmissionType.SinglePacketResponse, request.Id, new()
        {
            { "TXN", request.TXN },
            { "name", name },
            { "lkey", _session.LKEY }
        }));
    }

    private async Task HandleNuLogin(Packet request)
    {
        var nuid = request["nuid"];
        if (nuid.Contains('@'))
        {
            nuid = nuid.Split('@')[0];
        }

        _session = await _sharedCache.CreatePlasmaConnection(_conn, nuid, clientString, partitionId, "PC", null);

        var loginResponseData = new Dictionary<string, string>
        {
            { "TXN", request.TXN },
            
            // ! TODO: This is not good!
            { "encryptedLoginInfo", "Ciyvab0tregdVsBtboIpeChe4G6uzC1v5_-SIxmvSL" + "bjbfvmobxvmnawsthtgggjqtoqiatgilpigaqqzhejglhbaokhzltnstufrfouwrvzyphyrspmnzprxcocyodg" }
        };

        var loginPacket = new Packet("acct", FeslTransmissionType.SinglePacketResponse, request.Id, loginResponseData);
        await _conn.SendPacket(loginPacket);
    }

    private async Task HandleNuGetPersonas(Packet request)
    {
        if (_session is null) throw new NotImplementedException();

        var loginResponseData = new Dictionary<string, string>
        {
            { "TXN", request.TXN },
            { "personas.[]", "1" },
            { "personas.0", _session.User.Username },
        };

        var packet = new Packet(request.Type, FeslTransmissionType.SinglePacketResponse, request.Id, loginResponseData);
        await _conn.SendPacket(packet);
    }
    
    private async Task HandleNuLoginPersona(Packet request)
    {
        var loginResponseData = new Dictionary<string, string>
        {
            { "TXN", request.TXN },
            { "lkey", _session!.LKEY },
            { "profileId", $"{_session.User.UserId}" },
            { "userId", $"{_session.User.UserId}" }
        };

        var packet = new Packet(request.Type, FeslTransmissionType.SinglePacketResponse, request.Id, loginResponseData);
        await _conn.SendPacket(packet);
    }

    private async Task HandleNuGetEntitlements(Packet request)
    {
        if (_session is null) throw new NotImplementedException();

        var response = new Dictionary<string, string>()
        {
            { "TXN", request.TXN },
        };

        var groupName = request["groupName"];
        switch(groupName)
        {
            case "BFBC2PS3":
                response.AddEntitlements(_session.User.UserId, [
                    (groupName, 1111100001, "BFBC2:PS3:ONSLAUGHT_PDLC"),
                    (groupName, 1111100002, "BFBC2:PS3:CIAB"),
                    (groupName, 1111100003, "BFBC2:PS3:VIP_PDLC")
                ]);
                break;
            case "BattlefieldBadCompany2":
                response.AddEntitlements(_session.User.UserId, [
                    (groupName, 1100000001, "BFBC2:COMMON:GAMESTOP")
                ]);
                break;
            default:
                response.Add("entitlements.[]", "0");
                break;
        }

        var packet = new Packet(request.Type, FeslTransmissionType.SinglePacketResponse, request.Id, response);
        await _conn.SendPacket(packet);
    }

    private bool HasGodfather2PreOrder()
    {
        if (_session is null || !Utils.IsGodfather2Partition(_session.PartitionId)) return false;

        var stats = _db.GetStatsByUser(_session.User, _session.PartitionId, ["entitlement_preorder"]);
        return stats.TryGetValue("entitlement_preorder", out var value)
            && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && number > 0;
    }

    // Godfather 2's "keymaster" check (UIFrontend::CheckKeyCodeEntitled) reads `entitlementCount` from this reply;
    // 0 or missing makes it prompt for a key code (NuEntitleUser), non-zero skips the prompt and unlocks the pre-order crew.
    private async Task HandleNuGetEntitlementCount(Packet request)
    {
        var response = new Dictionary<string, string>()
        {
            { "TXN", request.TXN },
            { "entitlementCount", HasGodfather2PreOrder() ? "1" : "0" },
        };

        var packet = new Packet(request.Type, FeslTransmissionType.SinglePacketResponse, request.Id, response);
        await _conn.SendPacket(packet);
    }

    // Key redemption. The client treats a reply without an error as a valid key, error 180 as "already redeemed", and any other error as an invalid key.
    private async Task HandleNuEntitleUser(Packet request)
    {
        if (_session is null || !Utils.IsGodfather2Partition(_session.PartitionId))
        {
            await SendError(request, 101);
            return;
        }

        if (HasGodfather2PreOrder())
        {
            // client (UIFrontend::OnlineKeyCheckDoneCallback) re-checks the count on this code
            await SendError(request, 180);
            return;
        }

        var key = request["key"].Trim();
        var expected = _settings.Value.Godfather2PreOrderKey;
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(expected) || !string.Equals(key, expected, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Invalid Godfather 2 key entered by {Username}", _session.User.Username);
            await SendError(request, 101, "Invalid key");
            return;
        }

        _db.UpdateStatsByUser(_session.User, _session.PartitionId, [("entitlement_preorder", 0, 1d)]);
        _logger.LogInformation("{Username} redeemed the Godfather 2 pre-order key", _session.User.Username);

        await AcknowledgeRequest(request);
    }

    private async Task HandleGetEntitlementByBundle(Packet request)
    {
        var response = new Dictionary<string, string>()
        {
            { "TXN", request.TXN },
            { "entitlements.[]", "0" },
        };

        var packet = new Packet(request.Type, FeslTransmissionType.SinglePacketResponse, request.Id, response);
        await _conn.SendPacket(packet);
    }

    private async Task HandleGetLockerUrl(Packet request)
    {
        var loginResponseData = new Dictionary<string, string>
        {
            { "TXN", request.TXN },
            { "url", "http://127.0.0.1/arcadia.jsp" }
        };

        var packet = new Packet(request.Type, FeslTransmissionType.SinglePacketResponse, request.Id, loginResponseData);
        await _conn.SendPacket(packet);
    }

    // BC1, AO2
    private async Task HandlePs3Login(Packet request)
    {
        var ticketPayload = request["ticket"];
        var ticketBytes = Convert.FromHexString(ticketPayload[1..]);
        var ticket = Ticket.ReadFromBytes(ticketBytes);
        var onlineId = ticket.Username;

        ArgumentException.ThrowIfNullOrWhiteSpace(onlineId);

        var platform = Utils.GetOnlinePlatformName(ticket.SignatureIdentifier) ?? throw new("Cannot create PS3 login without online platform!");
        _session = await _sharedCache.CreatePlasmaConnection(_conn, onlineId, clientString, partitionId, platform, ticket.UserId);

        _db.RecordLoginMetric(ticket, _session.User.Platform);

        var loginResponseData = new Dictionary<string, string>
        {
            { "TXN", request.TXN },
            { "lkey", _session.LKEY },
            { "userId", $"{_session.User.UserId}" },
            { "screenName", _session.User.Username }
        };

        var loginPacket = new Packet("acct", FeslTransmissionType.SinglePacketResponse, request.Id, loginResponseData);
        await _conn.SendPacket(loginPacket);
    }

    // BC2, 1943
    private async Task HandleNuPs3Login(Packet request)
    {
        if (beachModVersion is not null && beachModVersion < MinBeachModVersion)
        {
            _logger.LogInformation("Refusing outdated Beachmod {ModVersion}", beachModVersion);
            await SendError(request, 101);
            return;
        }

        var ticketPayload = request["ticket"];
        var ticketBytes = Convert.FromHexString(ticketPayload[1..]);
        var ticket = Ticket.ReadFromBytes(ticketBytes);
        var onlineId = ticket.Username;

        var existingSession = _sharedCache.FindPartitionSessionByUser(partitionId, onlineId);
        if (existingSession is not null)
        {
            await SendError(request, 121);
            return;
        }

        var platform = Utils.GetOnlinePlatformName(ticket.SignatureIdentifier) ?? throw new("Cannot create PS3 login without online platform!");
        _session = await _sharedCache.CreatePlasmaConnection(_conn, onlineId, clientString, partitionId, platform, ticket.UserId);

        _db.RecordLoginMetric(ticket, _session.User.Platform);

        var loginResponseData = new Dictionary<string, string>
        {
            { "TXN", "NuPS3Login" },
            { "lkey", _session.LKEY },
            { "userId", $"{_session.User.UserId}" },
            { "personaName", _session.User.Username }
        };

        var loginPacket = new Packet("acct", FeslTransmissionType.SinglePacketResponse, request.Id, loginResponseData);
        await _conn.SendPacket(loginPacket);
    }

    private async Task SendInvalidLogin1943(Packet request)
    {
        var loginResponseData = new Dictionary<string, string>
        {
            { "TXN", "NuPS3Login" },
            { "localizedMessage", "Nope" },
            { "errorContainer.[]", "0" },
            { "errorCode", "101" }

            // 101: unknown user
            // 102: account disabled
            // 103: account banned
            // 105: account pending authorization
            // 120: account not entitled
            // 121: too many login attempts
            // 122: invalid password
            // 123: game has not been registered (?)
        };

        var loginPacket = new Packet("acct", FeslTransmissionType.SinglePacketResponse, request.Id, loginResponseData);
        await _conn.SendPacket(loginPacket);
    }

    private async Task HandleAddAccount(Packet request)
    {
        var data = new Dictionary<string, string>
        {
            {"TXN", "NuPS3AddAccount"}
        };

        var resultPacket = new Packet("acct", FeslTransmissionType.SinglePacketResponse, request.Id, data);
        await _conn.SendPacket(resultPacket);
    }

    private async Task HandleGetMessages(Packet request)
    {
        var response = new Dictionary<string, string>
        {
            { "TXN", request.TXN },
            { "messages.[]", "0" }
        };

        var packet = new Packet(request.Type, FeslTransmissionType.SinglePacketResponse, request.Id, response);
        await _conn.SendPacket(packet);
    }

    // No owner (or ourselves) is the sender; anyone may write anyone's stats, game hosts write their players'
    private PlasmaUser? FindStatsOwner(string ownerId)
    {
        if (!ulong.TryParse(ownerId, out var uid) || uid == 0 || uid == _session!.User.UserId) return _session!.User;
        return _db.FindUserById(uid);
    }

    private async Task HandleUpdateStats(Packet request)
    {
        if (_session is null) throw new NotImplementedException();

        if (!int.TryParse(request["u.[]"], out var ownerCount)) ownerCount = 1;

        List<OnslaughtLevelCompleteMessage>? onslaughtStats = null;

        for (var o = 0; o < ownerCount; o++)
        {
            if (!int.TryParse(request[$"u.{o}.s.[]"], out var statsCount) || statsCount < 1) continue;

            var owner = FindStatsOwner(request[$"u.{o}.o"]);
            if (owner is null)
            {
                _logger.LogWarning("Ignoring stats of unknown owner {Owner}", request[$"u.{o}.o"]);
                continue;
            }

            _logger.LogTrace("Client submitting {statsCount} stats for {Owner}!", statsCount, owner.Username);

            var stats = new List<(string Key, int Type, double Value)>();

            for (var i = 0; i < statsCount; i++)
            {
                var key = request.DataDict[$"u.{o}.s.{i}.k"];
                if (!double.TryParse(request[$"u.{o}.s.{i}.v"], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) continue;
                _ = int.TryParse(request[$"u.{o}.s.{i}.ut"], out var updateType);
                stats.Add((key, updateType, value));

                // Discord notification for BFBC2 Onslaught map completions
                if (key.StartsWith("time_mp") && key.EndsWith("_c") && clientString.Equals("BFBC2-PS3", StringComparison.InvariantCultureIgnoreCase))
                {
                    onslaughtStats ??= [];

                    var server = _sharedCache.FindGameWithPlayerByUid(partitionId, owner.UserId) ?? throw new Exception("Player not in server?");
                    var onslaughtMessage = new OnslaughtLevelCompleteMessage
                    {
                        PlayerName = owner.Username,
                        MapKey = key.Replace("time_mp", string.Empty).Replace("_c", string.Empty),
                        Difficulty = server.Data["B-U-difficulty"],
                        GameTime = TimeSpan.FromSeconds(Math.Abs(value))
                    };

                    _logger.LogTrace("Posting Onslaught stats message: {Message}", onslaughtMessage);
                    onslaughtStats.Add(onslaughtMessage);
                }
            }

            _db.UpdateStatsByUser(owner, _session.PartitionId, stats);
        }

        if (onslaughtStats is not null)
        {
            _stats.PostLevelComplete([.. onslaughtStats]);
        }

        await AcknowledgeRequest(request);
    }

    private async Task HandleGetTelemetryToken(Packet request)
    {
        const string ip = "127.0.0.1";
        const int port = 9946;
        const string locale = "enUS";

        byte[] payload = Convert.FromBase64String(
            "9LuVt72Urfg87tntysq2jviQiKu2jt2v5+Sl48btl7L13IXjwoSMmLLo4KGmrI2Y5OaI48KEjJiw4MCB06yYmrfm5Mnjxpia"
        );

        string tokenPrefix = $"{ip},{port},{locale},";
        byte[] prefixBytes = Encoding.ASCII.GetBytes(tokenPrefix);

        byte[] tokenBytes = new byte[prefixBytes.Length + payload.Length];
        Buffer.BlockCopy(prefixBytes, 0, tokenBytes, 0, prefixBytes.Length);
        Buffer.BlockCopy(payload, 0, tokenBytes, prefixBytes.Length, payload.Length);

        string base64Token = Convert.ToBase64String(tokenBytes);

        var response = new Dictionary<string, string>
        {
            { "TXN", request.TXN },
            { "filters", string.Empty },
            { "enabled", string.Empty },
            { "disabled", string.Empty },
            { "telemetryToken", base64Token }
        };

        var packet = new Packet(request.Type, FeslTransmissionType.SinglePacketResponse, request.Id, response);
        await _conn.SendPacket(packet);
    }

    private async Task AcknowledgeRequest(Packet request)
    {
        var response = new Dictionary<string, string>
        {
            { "TXN", request.TXN }
        };

        var packet = new Packet(request.Type, FeslTransmissionType.SinglePacketResponse, request.Id, response);
        await _conn.SendPacket(packet);
    }

    private Task HandlePing(Packet _)
    {
        _pingTimer.Change(PingPeriod, PingPeriod);
        return Task.CompletedTask;
    }

    private Task HandleMemCheck(Packet packet)
    {
        _memchTimer.Change(MemCheckPeriod, MemCheckPeriod);
        HandlePing(packet);

        return Task.CompletedTask;
    }

    private async Task SendMemCheck()
    {
        var memCheckData = new Dictionary<string, string>
            {
                { "TXN", "MemCheck" },
                { "memcheck.[]", "0" },
                { "type", "0" },
                { "salt", PacketUtils.GenerateSalt() }
            };

        // FESL backend is requesting the client to respond to the memcheck, so this is a request
        // But since memchecks are not part of the meaningful conversation with the client, they don't have a packed id
        var memcheckPacket = new Packet("fsys", FeslTransmissionType.SinglePacketRequest, 0, memCheckData);

        try
        {
            await _conn.SendPacket(memcheckPacket);
        }
        catch
        {
            await DisposeTimers();
        }
    }

    private async Task SendPing()
    {
        if (_session?.FeslConnection?.NetworkStream?.CanWrite != true || _session.TheaterConnection?.NetworkStream?.CanWrite != true)
        {
            return;
        }

        var feslPing = new Packet("fsys", FeslTransmissionType.SinglePacketRequest, 0, new() { { "TXN", "Ping" } });
        var theaterPing = new Packet("PING", TheaterTransmissionType.Request, 0);

        try
        {
            await _conn.SendPacket(feslPing);
            await _session.TheaterConnection.SendPacket(theaterPing);
        }
        catch
        {
            await DisposeTimers();
        }
    }

    private async Task SendError(Packet req, int code, string? localizedMessage = null)
    {
        var response = new Dictionary<string, string>
        {
            { "TXN", req.TXN },
            { "localizedMessage", localizedMessage ?? string.Empty },
            { "errorContainer.[]", "0" },
            { "errorCode", $"{code}" }
        };

        var loginPacket = new Packet("acct", FeslTransmissionType.SinglePacketResponse, req.Id, response);
        await _conn.SendPacket(loginPacket);
    }

    private async Task DisposeTimers()
    {
        _pingTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _memchTimer.Change(Timeout.Infinite, Timeout.Infinite);
        await _pingTimer.DisposeAsync();
        await _memchTimer.DisposeAsync();
    }
}
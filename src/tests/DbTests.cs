using Xunit;
using AutoFixture;
using AutoFixture.AutoMoq;
using System.Data;
using Microsoft.Data.Sqlite;
using Moq;
using Dapper;
using Castle.DynamicProxy;
using Arcadia.EA;
using Arcadia.Storage;

namespace tests;

public sealed class DbTests
{
    internal class NoDisposeInterceptor : IInterceptor
    {
        public void Intercept(IInvocation invocation)
        {
            if (invocation.Method.Name == "Dispose") return;
            invocation.Proceed();
        }
    }

    private readonly IFixture fixture;
    private readonly Mock<IServiceProvider> serviceMock;
    private readonly Database db;

    private readonly SqliteConnection sqlite = new("Data Source=DbTests;Mode=Memory;Cache=Shared");

    public DbTests()
    {
        fixture = new Fixture().Customize(new AutoMoqCustomization());

        sqlite.Open();

        var generator = new ProxyGenerator();
        var connProxy = generator.CreateInterfaceProxyWithTarget<IDbConnection>(sqlite, new NoDisposeInterceptor());

        serviceMock = fixture.Freeze<Mock<IServiceProvider>>();
        serviceMock.Setup(x => x.GetService(typeof(IDbConnection))).Returns(connProxy);

        db = fixture.Create<Database>();
    }

    [Fact]
    public void RecordStartup_Inserts()
    {
        var initialCount = sqlite.ExecuteScalar<int>("SELECT COUNT(*) FROM server_startup");
        Assert.Equal(0, initialCount);

        db.RecordStartup();
        var startedAt = sqlite.ExecuteScalar<string>("SELECT started_at FROM server_startup");
        Assert.True(DateTime.TryParse(startedAt, out var _));

        var afterCount = sqlite.ExecuteScalar<int>("SELECT COUNT(*) FROM server_startup");
        Assert.Equal(1, afterCount);
    }

    [Fact]
    public void UpdateStats_AppliesUpdateTypes()
    {
        var user = new PlasmaUser { UserId = 1, Username = "statsUser", Platform = "ps3" };
        string[] keys = ["set", "high", "low", "inc", "dec"];

        db.UpdateStatsByUser(user, "/ps3/BEACH", [("set", 0, 5), ("high", 1, -2), ("low", 2, 3), ("inc", 3, 2), ("dec", 4, 2)]);
        db.UpdateStatsByUser(user, "/ps3/BEACH", [("set", 0, 1), ("high", 1, 4), ("low", 2, -1), ("inc", 3, 2.5), ("dec", 4, 1)]);

        var stats = db.GetStatsByUser(user, "/ps3/BEACH", keys).ToDictionary(x => x.Key, x => double.Parse(x.Value, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(new Dictionary<string, double> { ["set"] = 1, ["high"] = 4, ["low"] = -1, ["inc"] = 4.5, ["dec"] = -3 }, stats);
        Assert.Empty(db.GetStatsByUser(user, "/ps3/BFBC2", keys));
    }

    [Fact]
    public void GetTopStats_OrdersByValueWithinRankRange()
    {
        double[] scores = [5, 30, 10, 20];
        for (var i = 0; i < scores.Length; i++)
        {
            var user = db.GetOrCreateUser($"top{i}", "ps3", null);
            db.UpdateStatsByUser(user, "/ps3/TOPSTATS", [("score", 0, scores[i]), ("kills", 0, i)]);
        }

        var other = db.GetOrCreateUser("topOther", "ps3", null);
        db.UpdateStatsByUser(other, "/ps3/TOPOTHER", [("score", 0, 100)]);

        var descending = db.GetTopStats("/ps3/TOPSTATS", "score", 1, 10, descending: true, ["kills"]);
        Assert.Equal(["top1", "top3", "top2", "top0"], descending.Select(x => x.Username));
        Assert.Equal(3, double.Parse(descending[1].Extra["kills"], System.Globalization.CultureInfo.InvariantCulture));

        var ascending = db.GetTopStats("/ps3/TOPSTATS", "score", 2, 3, descending: false, []);
        Assert.Equal(["top2", "top3"], ascending.Select(x => x.Username));
        Assert.All(ascending, x => Assert.Empty(x.Extra));

        Assert.Empty(db.GetTopStats("/ps3/TOPSTATS", "score", 3, 2, descending: true, []));
        Assert.Empty(db.GetTopStats("/ps3/TOPSTATS", "score", 0, 2, descending: true, []));
    }

    [Fact]
    public void UpdateStats_FirstHighLowKeepsSubmittedValue()
    {
        var user = new PlasmaUser { UserId = 2, Username = "firstWrite", Platform = "ps3" };

        db.UpdateStatsByUser(user, "/ps3/SIMPSONS", [("low", 2, 219.338), ("high", 1, 12.5)]);

        var stats = db.GetStatsByUser(user, "/ps3/SIMPSONS", ["low", "high"]).ToDictionary(x => x.Key, x => double.Parse(x.Value, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(219.338, stats["low"], 3);
        Assert.Equal(12.5, stats["high"], 3);

        db.UpdateStatsByUser(user, "/ps3/SIMPSONS", [("low", 2, 300), ("high", 1, 5)]);
        stats = db.GetStatsByUser(user, "/ps3/SIMPSONS", ["low", "high"]).ToDictionary(x => x.Key, x => double.Parse(x.Value, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(219.338, stats["low"], 3);
        Assert.Equal(12.5, stats["high"], 3);
    }

    [Fact]
    public void GetUserRank_MatchesTopStatsOrdering()
    {
        double[] scores = [5, 30, 10, 20, 20];
        var users = new List<PlasmaUser>();
        for (var i = 0; i < scores.Length; i++)
        {
            var user = db.GetOrCreateUser($"rank{i}", "ps3", null);
            users.Add(user);
            db.UpdateStatsByUser(user, "/ps3/RANKME", [("score", 0, scores[i])]);
        }

        foreach (var descending in new[] { true, false })
        {
            var top = db.GetTopStats("/ps3/RANKME", "score", 1, 10, descending, []);
            for (var i = 0; i < top.Count; i++)
            {
                var user = users.First(x => x.Username == top[i].Username);
                var rank = db.GetUserRank(user, "/ps3/RANKME", "score", descending);
                Assert.Equal(i + 1, rank?.Rank);
                Assert.Equal(top[i].Value, rank?.Value);
            }
        }

        var nobody = db.GetOrCreateUser("rankNone", "ps3", null);
        Assert.Null(db.GetUserRank(nobody, "/ps3/RANKME", "score", true));
        Assert.Null(db.GetUserRank(users[0], "/ps3/RANKME", "missing", true));
    }
}
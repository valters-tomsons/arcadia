using Arcadia.EA;
using static Arcadia.EA.Constants.FeslTransmissionType;
using AutoFixture;
using AutoFixture.AutoMoq;
using Moq;
using Xunit;
using System.Collections.Concurrent;
using System.Data;
using Arcadia.Handlers;
using Arcadia.Storage;
using Castle.DynamicProxy;
using Microsoft.Data.Sqlite;

namespace tests;

public class FeslHandlerTests
{
    private readonly IFixture fixture;
    private readonly Mock<IEAConnection> mockConnection;
    private readonly FeslHandler handler;
    private readonly ConnectionManager sharedCache;
    private readonly Database db;

    private readonly ConcurrentQueue<Packet> responses = new();
    private readonly SqliteConnection sqlite = new($"Data Source=FeslHandlerTests-{Guid.NewGuid()};Mode=Memory;Cache=Shared");

    public FeslHandlerTests()
    {
        fixture = new Fixture().Customize(new AutoMoqCustomization());
        mockConnection = fixture.Freeze<Mock<IEAConnection>>();

        mockConnection.Setup(x => x.SendPacket(It.IsAny<Packet>()))
                      .Callback<Packet>(responses.Enqueue)
                      .Returns(Task.FromResult(true))
                      .Verifiable();

        sqlite.Open();
        var connProxy = new ProxyGenerator().CreateInterfaceProxyWithTarget<IDbConnection>(sqlite, new DbTests.NoDisposeInterceptor());
        fixture.Freeze<Mock<IServiceProvider>>().Setup(x => x.GetService(typeof(IDbConnection))).Returns(connProxy);

        db = fixture.Freeze<Database>();
        sharedCache = fixture.Freeze<ConnectionManager>();
        handler = fixture.Create<FeslHandler>();
    }

    private async Task<PlasmaSession> Login(string clientString, string name)
    {
        await handler.HandlePacket(new Packet("fsys", SinglePacketRequest, 0, new() { ["TXN"] = "Hello", ["clientString"] = clientString, ["sku"] = "ps3" }));
        await handler.HandlePacket(new Packet("acct", SinglePacketRequest, 0, new() { ["TXN"] = "Login", ["name"] = name }));
        responses.Clear();

        var partitionId = $"/ps3/{clientString.Split('-')[0].ToUpperInvariant()}";
        return sharedCache.FindPartitionSessionByUser(partitionId, name)!;
    }

    [Theory]
    [InlineData("beach-ps3")]
    public async Task ClientHello_Responds_ServerHelloAndMemCheck(string clientString, string? clientType = null)
    {
        Dictionary<string, string> requestData = new()
        {
            ["TXN"] = "Hello",
            ["clientString"] = clientString,
            ["sku"] = "ps3"
        };
        if (clientType is not null) requestData.Add("clientType", clientType);
        var request = new Packet("fsys", SinglePacketRequest, 0, requestData);

        await handler.HandlePacket(request);

        mockConnection.Verify();
        Assert.True(responses.TryDequeue(out var serverHello));
        Assert.Equal("fsys", serverHello.Type);
        Assert.Equal("Hello", serverHello.TXN);
        Assert.Equal("ps3", serverHello["domainPartition.domain"]);

        Assert.True(responses.TryDequeue(out var memCheck));
        Assert.Equal("fsys", memCheck.Type);
        Assert.Equal("MemCheck", memCheck.TXN);
    }

    [Theory]
    [InlineData(int.MinValue, int.MaxValue, 1, 200)]
    [InlineData(0, 500, 1, 200)]
    [InlineData(3, 4, 3, 2)]
    [InlineData(int.MaxValue - 1, int.MaxValue, int.MaxValue - 1, 0)]
    [InlineData(10, 5, 10, 0)]
    public async Task GetTopNAndStats_ClampsRankRange(int minRank, int maxRank, int expectedFirstRank, int expectedCount)
    {
        for (var i = 0; i < 205; i++)
        {
            var user = db.GetOrCreateUser($"player{i:D3}", "PC", null);
            db.UpdateStatsByUser(user, "/ps3/BEACH", [("score", 0, i), ("kills", 0, 2 * i)]);
        }

        await Login("beach-ps3", "viewer");
        await handler.HandlePacket(new Packet("rank", SinglePacketRequest, 1, new()
        {
            ["TXN"] = "GetTopNAndStats",
            ["key"] = "score",
            ["minRank"] = $"{minRank}",
            ["maxRank"] = $"{maxRank}",
            ["rankOrder"] = "0",
            ["keys.[]"] = "1",
            ["keys.0"] = "kills",
        }));

        Assert.True(responses.TryDequeue(out var response));
        Assert.Equal($"{expectedCount}", response["stats.[]"]);
        if (expectedCount == 0)
        {
            Assert.Equal("0", response["stats.0.addStats.[]"]);
            return;
        }

        // descending by score: rank N is player (205 - N)
        var lastIndex = expectedCount - 1;
        Assert.Equal($"{expectedFirstRank}", response["stats.0.rank"]);
        Assert.Equal($"player{205 - expectedFirstRank:D3}", response["stats.0.name"]);
        Assert.Equal($"{expectedFirstRank + lastIndex}", response[$"stats.{lastIndex}.rank"]);
        Assert.Equal($"player{205 - expectedFirstRank - lastIndex:D3}", response[$"stats.{lastIndex}.name"]);
        Assert.Equal("kills", response[$"stats.{lastIndex}.addStats.0.key"]);
        Assert.Equal(2 * (205 - expectedFirstRank - lastIndex), double.Parse(response[$"stats.{lastIndex}.addStats.0.value"], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task PresenceSubscribe_Godfather2_RepliesPerFriendAndSendsInitialStatus()
    {
        var self = await Login("godfather2-ps3", "self");
        var friend = await sharedCache.CreatePlasmaConnection(Mock.Of<IEAConnection>(), "friend", "godfather2-ps3", "/ps3/GODFATHER2", "PC", null);

        await handler.HandlePacket(new Packet("pres", SinglePacketRequest, 1, new()
        {
            ["TXN"] = "PresenceSubscribe",
            ["requests.[]"] = "2",
            ["requests.0.userId"] = $"{friend.User.UserId}",
            ["requests.1.userId"] = "0",
        }));

        Assert.True(responses.TryDequeue(out var response));
        Assert.Equal("2", response["responses.[]"]);
        Assert.Equal($"{friend.User.UserId}", response["responses.0.owner.id"]);
        Assert.Equal("friend", response["responses.0.owner.name"]);
        Assert.Equal("0", response["responses.1.owner.id"]);
        Assert.Contains(friend.User.UserId, self.PresenceSubscriptions);

        Assert.True(responses.TryDequeue(out var status));
        Assert.Equal("AsyncPresenceStatusEvent", status.TXN);
        Assert.Equal($"{friend.User.UserId}", status["owner.id"]);
        Assert.Equal("1", status["initial"]);
        Assert.Empty(responses);
    }

    [Fact]
    public async Task PresenceSubscribe_OtherGames_RepliesWithOwnId()
    {
        var self = await Login("beach-ps3", "self");
        var friend = await sharedCache.CreatePlasmaConnection(Mock.Of<IEAConnection>(), "friend", "beach-ps3", "/ps3/BEACH", "PC", null);

        await handler.HandlePacket(new Packet("pres", SinglePacketRequest, 1, new()
        {
            ["TXN"] = "PresenceSubscribe",
            ["requests.[]"] = "1",
            ["requests.0.userId"] = $"{friend.User.UserId}",
        }));

        Assert.True(responses.TryDequeue(out var response));
        Assert.Equal("1", response["responses.[]"]);
        Assert.Equal($"{self.User.UserId}", response["responses.0.owner.id"]);
        Assert.Equal("0", response["responses.0.outcome"]);
        Assert.Empty(self.PresenceSubscriptions);
        Assert.Empty(responses);
    }

    [Fact]
    public async Task GetTopNAndMe_AppendsCallerWhenOutsideWindow()
    {
        for (var i = 0; i < 10; i++)
        {
            var user = db.GetOrCreateUser($"player{i}", "PC", null);
            db.UpdateStatsByUser(user, "/ps3/BEACH", [("score", 0, 100 + i)]);
        }

        var session = await Login("beach-ps3", "viewer");
        db.UpdateStatsByUser(session.User, "/ps3/BEACH", [("score", 0, 1)]);

        async Task<Packet> Request(string txn)
        {
            await handler.HandlePacket(new Packet("rank", SinglePacketRequest, 1, new()
            {
                ["TXN"] = txn,
                ["key"] = "score",
                ["minRank"] = "1",
                ["maxRank"] = "3",
                ["rankOrder"] = "0",
            }));
            Assert.True(responses.TryDequeue(out var response));
            return response;
        }

        var topN = await Request("GetTopN");
        Assert.Equal("3", topN["stats.[]"]);
        Assert.False(topN.DataDict.ContainsKey("stats.0.addStats.[]"));
        Assert.Equal("player9", topN["stats.0.name"]);

        var withMe = await Request("GetTopNAndMe");
        Assert.Equal("4", withMe["stats.[]"]);
        Assert.Equal("viewer", withMe["stats.3.name"]);
        Assert.Equal("11", withMe["stats.3.rank"]);
        // Stats are stored as REAL, so the text may be "1" or "1.0"
        Assert.Equal(1d, double.Parse(withMe["stats.3.value"], System.Globalization.CultureInfo.InvariantCulture));
    }
}

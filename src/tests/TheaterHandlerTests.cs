using Arcadia.EA;
using static Arcadia.EA.Constants.FeslTransmissionType;
using AutoFixture;
using AutoFixture.AutoMoq;
using Moq;
using Xunit;
using System.Collections.Concurrent;
using Arcadia.Handlers;
using Arcadia.Storage;

namespace tests;

public class TheaterHandlerTests
{
    private readonly IFixture fixture;
    private readonly Mock<IEAConnection> mockConnection;
    private readonly TheaterHandler handler;
    private readonly ConnectionManager sharedCache;

    private readonly ConcurrentQueue<Packet> responses = new();

    public TheaterHandlerTests()
    {
        fixture = new Fixture().Customize(new AutoMoqCustomization());
        mockConnection = fixture.Freeze<Mock<IEAConnection>>();

        mockConnection.Setup(x => x.SendPacket(It.IsAny<Packet>()))
                      .Callback<Packet>(responses.Enqueue)
                      .Returns(Task.FromResult(true))
                      .Verifiable();

        sharedCache = fixture.Freeze<ConnectionManager>();
        handler = fixture.Create<TheaterHandler>();
    }

    [Theory]
    [InlineData("PS3", "0")]
    public async Task ClientConn_ServerResponds(string plat, string prot)
    {
        Dictionary<string, string> requestData = new()
        {
            ["TID"] = "0",
            ["PLAT"] = plat,
            ["PROT"] = prot
        };
        var request = new Packet("CONN", SinglePacketRequest, 0, requestData);

        await handler.HandlePacket(request);

        mockConnection.Verify();
        Assert.NotEmpty(responses);
        Assert.True(responses.TryDequeue(out var response));
        Assert.Equal("CONN", response.Type);
        Assert.NotEqual("0", response["TIME"]);
    }

    [Theory]
    [InlineData("GODFATHER2", true)]
    [InlineData("BEACH", false)]
    public async Task GDAT_FriendLookupByUid_OnlyForGodfather2(string subdomain, bool expectGame)
    {
        var partitionId = $"/ps3/{subdomain}";
        var hostConnection = new Mock<IEAConnection>();
        hostConnection.Setup(x => x.RemoteAddress).Returns("127.0.0.1");

        var host = await sharedCache.CreatePlasmaConnection(hostConnection.Object, "host", "", partitionId, "PC", null);
        var self = await sharedCache.CreatePlasmaConnection(Mock.Of<IEAConnection>(), "self", "", partitionId, "PC", null);

        var game = new GameServerListing { PartitionId = partitionId, Platform = "ps3", UID = host.User.UserId, GID = 5, LID = 257, NAME = "game", TheaterConnection = hostConnection.Object, CanJoin = true };
        await sharedCache.AddGameListing(game, new Dictionary<string, string>
        {
            ["PORT"] = "3659",
            ["MAX-PLAYERS"] = "4",
            ["TYPE"] = "G",
            ["JOIN"] = "O",
            ["B-version"] = "1",
            ["B-numObservers"] = "0",
            ["B-maxObservers"] = "0",
        });
        game.ConnectedPlayers[host.User.UserId] = host;

        await handler.HandlePacket(new Packet("USER", SinglePacketRequest, 0, new() { ["TID"] = "1", ["LKEY"] = self.LKEY }));
        responses.Clear();

        await handler.HandlePacket(new Packet("GDAT", SinglePacketRequest, 0, new() { ["TID"] = "2", ["UID"] = $"{host.User.UserId}" }));

        Assert.True(responses.TryDequeue(out var response));
        if (expectGame)
        {
            Assert.Equal("5", response["GID"]);
            Assert.Equal(["GDET", "PDAT"], responses.Select(x => x.Type));
        }
        else
        {
            // no USER and no GID: the original path answers "no game"
            Assert.Equal(string.Empty, response["GID"]);
            Assert.Empty(responses);
        }
    }

    [Theory]
    [InlineData("ZCKwOLleWWVqFvL5ePDjrA%3d%3d")]
    [InlineData("AIuJNsmNRWs41BO/gCfBNvQ%3d")]
    public void EncodeEkey_MatchesTeamFortress2Form(string ekey)
    {
        var key = Convert.FromBase64String(ekey.Replace("%3d", "="));

        Assert.Equal(ekey, TheaterHandler.EncodeEkey(key[0] == 0 ? key[1..] : key));
    }

    [Fact]
    public async Task GDAT_TeamFortress2_SendsPlayerData()
    {
        const string partitionId = "/ps3/hl2-2008";
        var hostConnection = new Mock<IEAConnection>();
        hostConnection.Setup(x => x.RemoteAddress).Returns("127.0.0.1");

        var host = await sharedCache.CreatePlasmaConnection(hostConnection.Object, "host", "", partitionId, "PC", null);
        var player = await sharedCache.CreatePlasmaConnection(Mock.Of<IEAConnection>(), "player", "", partitionId, "PC", null);
        var self = await sharedCache.CreatePlasmaConnection(Mock.Of<IEAConnection>(), "self", "", partitionId, "PC", null);

        var game = new GameServerListing { PartitionId = partitionId, Platform = "pc", UID = host.User.UserId, GID = 5, LID = 257, NAME = "game", TheaterConnection = hostConnection.Object, CanJoin = true };
        await sharedCache.AddGameListing(game, new Dictionary<string, string>
        {
            ["PORT"] = "27015",
            ["MAX-PLAYERS"] = "16",
            ["TYPE"] = "G",
            ["JOIN"] = "O",
            ["B-version"] = "6.0",
            ["B-numObservers"] = "0",
            ["B-maxObservers"] = "0",
        });
        player.PID = 2;
        game.ConnectedPlayers[player.User.UserId] = player;

        await handler.HandlePacket(new Packet("USER", SinglePacketRequest, 0, new() { ["TID"] = "1", ["LKEY"] = self.LKEY }));
        responses.Clear();

        await handler.HandlePacket(new Packet("GDAT", SinglePacketRequest, 0, new() { ["TID"] = "3", ["LID"] = "257", ["GID"] = "5" }));

        Assert.Equal(["GDAT", "GDET", "PDAT"], responses.Select(x => x.Type));
        var gdat = responses.First();
        Assert.Equal("PC", gdat["PL"]);
        Assert.Equal("6.0", gdat["V"]);
        var pdat = responses.Last();
        Assert.Equal(["NAME", "TID", "PID", "UID", "LID", "GID"], pdat.DataDict.Keys);
        Assert.Equal(["player", "3", "2", $"{player.User.UserId}", "257", "5"], pdat.DataDict.Values);
    }
}

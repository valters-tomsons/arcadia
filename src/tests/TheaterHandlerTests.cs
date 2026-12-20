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
}

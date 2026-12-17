using System.Collections.Concurrent;

namespace Arcadia.EA;

public class GameServerListing
{
    public IEAConnection? TheaterConnection { get; init; }
    public ConcurrentDictionary<string, string> Data { get; init; } = new();

    public required string PartitionId { get; init; }
    public GameId? Game => Utils.GetGameId(PartitionId);
    public required string Platform { get; init; }

    public ulong UID { get; init; }
    public long GID { get; init; }
    public int LID { get; init; }

    public string UGID { get; init; } = string.Empty;
    public string SECRET { get; init; } = string.Empty;
    public string EKEY { get; init; } = string.Empty;
    public string NAME { get; init; } = string.Empty;

    public bool CanJoin { get; set; }
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.Now;

    public HashSet<ulong> FailedPlayers { get; init; } = [];

    public ConcurrentDictionary<ulong, PlasmaSession> ConnectedPlayers { get; init; } = [];
    public ConcurrentDictionary<ulong, DateTimeOffset> JoinedPlayers { get; init; } = [];

    public ConcurrentDictionary<ulong, DateTimeOffset> Reservations { get; init; } = [];
    public int ReservedPlayers
    {
        get
        {
            foreach (var reservation in Reservations.Where(x => x.Value <= DateTimeOffset.Now))
            {
                Reservations.TryRemove(reservation);
            }

            return Reservations.Count(x => x.Value > DateTimeOffset.Now && !ConnectedPlayers.ContainsKey(x.Key));
        }
    }

    private ConcurrentDictionary<long, PlasmaSession> _joinQueue { get; init; } = [];
    private long _pid = 0;

    private ServerReset? _reset;

    public void EnqueuePlayer(PlasmaSession playerSession)
    {
        var pid = ++_pid;
        playerSession.PID = pid;
        _joinQueue[pid] = playerSession;
    }

    public PlasmaSession? DequeuePlayer(int pid)
    {
        if (1 > pid) return null;
        if (!_joinQueue.TryRemove(pid, out var player)) return null;
        return player;
    }

    public bool TryStartReset(ServerReset reset)
    {
        return Interlocked.CompareExchange(ref _reset, reset, null) is null;
    }

    public void HoldReset(ulong uid, DateTimeOffset expiry)
    {
        if (_reset is { } reset && uid == reset.Uid) reset.Held.TrySetResult(expiry);
    }

    public void UpdateReset(string ticket)
    {
        if (_reset is { } reset && reset.Held.Task.IsCompleted && ticket == reset.Ticket) reset.Completed.TrySetResult();
    }

    public void ReleaseReset(ulong? uid)
    {
        if (_reset is { } reset && (uid is null || uid == reset.Uid)) reset.Completed.TrySetCanceled();
    }

    public void EndReset(ServerReset reset)
    {
        Interlocked.CompareExchange(ref _reset, null, reset);
    }
}

public sealed class ServerReset(string ticket, ulong uid)
{
    public string Ticket { get; } = ticket;
    public ulong Uid { get; } = uid;
    public TaskCompletionSource<DateTimeOffset> Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
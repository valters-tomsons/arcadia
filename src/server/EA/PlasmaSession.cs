namespace Arcadia.EA;

public class PlasmaSession
{
    public IEAConnection? FeslConnection { get; set; }
    public IEAConnection? TheaterConnection { get; set; }

    public required PlasmaUser User { get; init; }

    public required string LKEY { get; init; }
    public required string ClientString { get; init; }
    public required string PartitionId { get; init; }
    public GameId? Game => Utils.GetGameId(PartitionId);

    public long PID { get; set; }
    public long EGAM_TID { get; set; }
    public string? EGAM_TICKET { get; set; }

    public string PresenceShow { get; set; } = "chat";
    public string PresenceText { get; set; } = string.Empty;
    public bool PresenceJoinable { get; set; }
    public HashSet<ulong> PresenceSubscriptions { get; } = [];
}
namespace Locksmith.Core;

/// <summary>
/// One durable event in the lease journal. Replay order is the source of
/// truth: applying events in <see cref="Seq"/> order rebuilds the lock table.
/// </summary>
public sealed record JournalEvent(
    long Seq,
    string Kind, // "granted" | "released" | "renewed" | "expired"
    string Name,
    string? HolderId,
    long? Token,
    DateTimeOffset? AcquiredAtUtc,
    DateTimeOffset? ExpiresAtUtc);

/// <summary>Compacted state written by a checkpoint.</summary>
public sealed record JournalSnapshot(
    long LastSeq,
    List<Lease> Leases,
    Dictionary<string, long> FencingCounters);

/// <summary>
/// Append-only durability for the lock manager. The journal is the write-ahead
/// log; a snapshot is an optional compaction point. Implementations must be
/// safe to call from the lock manager's internal lock.
/// </summary>
public interface ILeaseJournal
{
    /// <summary>Appends an event and returns it with its assigned sequence number.</summary>
    JournalEvent Append(string kind, string name, string? holderId, long? token,
        DateTimeOffset? acquiredAtUtc, DateTimeOffset? expiresAtUtc);

    IReadOnlyList<JournalEvent> ReadAll();

    JournalSnapshot? ReadSnapshot();

    /// <summary>
    /// Writes a snapshot of the live locks and fencing counters, then truncates
    /// the journal. Events appended after this call get higher sequence numbers.
    /// </summary>
    void Checkpoint(IReadOnlyList<Lease> liveLeases, IReadOnlyDictionary<string, long> fencingCounters);

    long LastSeq { get; }
}

namespace Locksmith.Core;

/// <summary>
/// A granted lock lease. The <see cref="FencingToken"/> is the holder's proof
/// of ownership: it increases monotonically per lock name, so any token a
/// previous holder still carries is stale the moment a new lease is granted.
/// </summary>
public sealed record Lease(
    string Name,
    string HolderId,
    long FencingToken,
    DateTimeOffset AcquiredAtUtc,
    DateTimeOffset ExpiresAtUtc)
{
    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAtUtc;

    public TimeSpan Remaining(DateTimeOffset now) => ExpiresAtUtc - now;
}

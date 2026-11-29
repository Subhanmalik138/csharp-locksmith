namespace Locksmith.Core;

public enum AcquireStatus
{
    Granted,
    Held,      // Another holder owns the lock right now.
    TimedOut,  // Waited the full wait timeout without being granted.
    Invalid    // Bad name, holder id, or TTL.
}

public sealed record AcquireResult(
    AcquireStatus Status,
    Lease? Lease,
    string? CurrentHolderId,
    DateTimeOffset? CurrentExpiresAtUtc,
    string? Message)
{
    public bool IsGranted => Status == AcquireStatus.Granted;
}

public enum ReleaseStatus
{
    Released,
    NotHeld,     // Nobody holds this lock.
    WrongHolder, // Held by someone else.
    StaleToken,  // Token is not the current fencing token — this holder lost the lease.
    Invalid
}

public sealed record ReleaseResult(ReleaseStatus Status, string? Message)
{
    public bool IsReleased => Status == ReleaseStatus.Released;
}

public enum RenewStatus
{
    Renewed,
    NotHeld,
    WrongHolder,
    StaleToken,
    Invalid
}

public sealed record RenewResult(RenewStatus Status, Lease? Lease, string? Message)
{
    public bool IsRenewed => Status == RenewStatus.Renewed;
}

/// <summary>Read-only view of one lock, for list/status endpoints.</summary>
public sealed record LockInfo(
    string Name,
    string HolderId,
    long FencingToken,
    DateTimeOffset AcquiredAtUtc,
    DateTimeOffset ExpiresAtUtc,
    int Waiters);

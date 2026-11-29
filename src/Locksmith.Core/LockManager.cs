using System.Text.RegularExpressions;

namespace Locksmith.Core;

/// <summary>
/// Thread-safe in-memory lock table with fencing tokens, TTL leases, and a
/// FIFO wait queue per lock name.
///
/// Safety rules:
/// <list type="bullet">
///   <item>A lock is granted to at most one holder at a time.</item>
///   <item>Every grant bumps a per-name fencing counter. A release or renew
///   carrying any other token is rejected as stale — a holder that lost its
///   lease can never free or extend the next holder's lease.</item>
///   <item>Leases expire on their own. A crashed holder cannot wedge a lock:
///   the sweeper frees it and grants the next waiter in arrival order.</item>
///   <item>Waiters are FIFO. A waiter whose deadline passes is skipped, never
///   granted late.</item>
/// </list>
/// The manager is durable when constructed with an <see cref="ILeaseJournal"/>:
/// every grant, release, renew, and expiry is journaled before the caller is
/// told, and the lock table is rebuilt by replaying the journal at startup.
/// Queued waiters are not persisted — after a restart, waiters must retry.
/// </summary>
public sealed class LockManager : IDisposable
{
    private static readonly Regex NamePattern = new(@"^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$", RegexOptions.Compiled);
    private static readonly Regex HolderPattern = new(@"^\S{1,256}$", RegexOptions.Compiled);
    private static readonly TimeSpan MinTtl = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxTtl = TimeSpan.FromHours(24);

    private sealed class LockState
    {
        public Lease? Current;
        public long FencingCounter;
        public readonly Queue<Waiter> Waiters = new();
    }

    private sealed class Waiter
    {
        public required string HolderId;
        public required TimeSpan Ttl;
        public required DateTimeOffset DeadlineUtc;
        public required TaskCompletionSource<AcquireResult> Completion;
        public CancellationTokenRegistration CancellationRegistration;
        public bool Cancelled;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, LockState> _locks = new(StringComparer.Ordinal);
    private readonly ILeaseJournal? _journal;
    private readonly Timer _sweeper;
    private bool _disposed;

    public LockManager(ILeaseJournal? journal = null, TimeSpan? sweepInterval = null)
    {
        _journal = journal;
        _sweeper = new Timer(_ => Sweep(), null,
            sweepInterval ?? TimeSpan.FromMilliseconds(100),
            sweepInterval ?? TimeSpan.FromMilliseconds(100));
        if (_journal is not null)
        {
            // Hold the gate while replaying: the sweeper timer is already
            // armed and must not observe a half-recovered lock table.
            lock (_gate)
            {
                Recover();
            }
        }
    }

    // ------------------------------------------------------------------
    // Acquire
    // ------------------------------------------------------------------

    /// <summary>Try to grant the lock immediately; never waits.</summary>
    public AcquireResult TryAcquire(string name, string holderId, TimeSpan ttl)
    {
        var invalid = Validate(name, holderId, ttl);
        if (invalid is not null)
        {
            return new AcquireResult(AcquireStatus.Invalid, null, null, null, invalid);
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var state = GetOrCreate(name);
            var now = DateTimeOffset.UtcNow;
            ExpireIfNeeded(state, now);

            if (state.Current is not null)
            {
                return new AcquireResult(AcquireStatus.Held, null,
                    state.Current.HolderId, state.Current.ExpiresAtUtc,
                    $"Lock '{name}' is held by '{state.Current.HolderId}'.");
            }

            return GrantLocked(state, name, holderId, ttl, now);
        }
    }

    /// <summary>
    /// Try immediately, then queue in FIFO order for up to
    /// <paramref name="waitTimeout"/> if the lock is held. Returns
    /// <see cref="AcquireStatus.TimedOut"/> if nobody freed it in time.
    /// </summary>
    public async Task<AcquireResult> AcquireAsync(
        string name, string holderId, TimeSpan ttl, TimeSpan waitTimeout,
        CancellationToken cancellationToken = default)
    {
        var immediate = TryAcquire(name, holderId, ttl);
        if (immediate.Status is AcquireStatus.Granted or AcquireStatus.Invalid)
        {
            return immediate;
        }

        if (waitTimeout <= TimeSpan.Zero)
        {
            return immediate;
        }

        var waiter = new Waiter
        {
            HolderId = holderId,
            Ttl = ttl,
            DeadlineUtc = DateTimeOffset.UtcNow + waitTimeout,
            Completion = new TaskCompletionSource<AcquireResult>(
                TaskCreationOptions.RunContinuationsAsynchronously)
        };

        lock (_gate)
        {
            ThrowIfDisposed();
            // The lock may have freed between TryAcquire and the enqueue.
            var retry = TryAcquire(name, holderId, ttl);
            if (retry.Status is AcquireStatus.Granted or AcquireStatus.Invalid)
            {
                return retry;
            }

            var state = GetOrCreate(name);
            state.Waiters.Enqueue(waiter);
        }

        if (cancellationToken.CanBeCanceled)
        {
            waiter.CancellationRegistration = cancellationToken.Register(() =>
            {
                waiter.Cancelled = true;
                waiter.Completion.TrySetResult(new AcquireResult(
                    AcquireStatus.TimedOut, null, null, null, "Acquire cancelled."));
            });
        }

        try
        {
            return await waiter.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            waiter.CancellationRegistration.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // Release / renew
    // ------------------------------------------------------------------

    public ReleaseResult Release(string name, string holderId, long fencingToken)
    {
        var invalid = Validate(name, holderId, null);
        if (invalid is not null)
        {
            return new ReleaseResult(ReleaseStatus.Invalid, invalid);
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var state = GetOrCreate(name);
            var now = DateTimeOffset.UtcNow;
            ExpireIfNeeded(state, now);

            if (state.Current is null)
            {
                return new ReleaseResult(ReleaseStatus.NotHeld, $"Lock '{name}' is not held.");
            }

            // The token is checked before the holder: a previous holder
            // carrying a superseded token is stale, not merely "wrong".
            if (state.Current.FencingToken != fencingToken)
            {
                return new ReleaseResult(ReleaseStatus.StaleToken,
                    $"Token {fencingToken} is stale; the current token for '{name}' is {state.Current.FencingToken}.");
            }

            if (!string.Equals(state.Current.HolderId, holderId, StringComparison.Ordinal))
            {
                return new ReleaseResult(ReleaseStatus.WrongHolder,
                    $"Lock '{name}' is held by '{state.Current.HolderId}', not '{holderId}'.");
            }

            state.Current = null;
            Journal("released", name, holderId, fencingToken, null, null);
            GrantNextLocked(state, name, now);
            return new ReleaseResult(ReleaseStatus.Released, null);
        }
    }

    public RenewResult Renew(string name, string holderId, long fencingToken, TimeSpan ttl)
    {
        var invalid = Validate(name, holderId, ttl);
        if (invalid is not null)
        {
            return new RenewResult(RenewStatus.Invalid, null, invalid);
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            var state = GetOrCreate(name);
            var now = DateTimeOffset.UtcNow;
            ExpireIfNeeded(state, now);

            if (state.Current is null)
            {
                return new RenewResult(RenewStatus.NotHeld, null, $"Lock '{name}' is not held.");
            }

            // Token first: a previous holder with a superseded token is stale.
            if (state.Current.FencingToken != fencingToken)
            {
                return new RenewResult(RenewStatus.StaleToken, null,
                    $"Token {fencingToken} is stale; the current token for '{name}' is {state.Current.FencingToken}.");
            }

            if (!string.Equals(state.Current.HolderId, holderId, StringComparison.Ordinal))
            {
                return new RenewResult(RenewStatus.WrongHolder, null,
                    $"Lock '{name}' is held by '{state.Current.HolderId}', not '{holderId}'.");
            }

            var renewed = state.Current with { ExpiresAtUtc = now + ttl };
            state.Current = renewed;
            Journal("renewed", name, holderId, fencingToken, renewed.AcquiredAtUtc, renewed.ExpiresAtUtc);
            return new RenewResult(RenewStatus.Renewed, renewed, null);
        }
    }

    // ------------------------------------------------------------------
    // Inspection
    // ------------------------------------------------------------------

    public LockInfo? GetStatus(string name)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (!_locks.TryGetValue(name, out var state))
            {
                return null;
            }

            ExpireIfNeeded(state, DateTimeOffset.UtcNow);
            return state.Current is null
                ? null
                : new LockInfo(name, state.Current.HolderId, state.Current.FencingToken,
                    state.Current.AcquiredAtUtc, state.Current.ExpiresAtUtc, state.Waiters.Count);
        }
    }

    public IReadOnlyList<LockInfo> ListLocks()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var now = DateTimeOffset.UtcNow;
            var result = new List<LockInfo>();
            foreach (var (name, state) in _locks)
            {
                ExpireIfNeeded(state, now);
                if (state.Current is not null)
                {
                    result.Add(new LockInfo(name, state.Current.HolderId, state.Current.FencingToken,
                        state.Current.AcquiredAtUtc, state.Current.ExpiresAtUtc, state.Waiters.Count));
                }
            }

            result.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            return result;
        }
    }

    public int LockCount
    {
        get { lock (_gate) { return _locks.Values.Count(s => s.Current is not null); } }
    }

    /// <summary>
    /// Writes a snapshot of the live locks and fencing counters and truncates
    /// the journal. Safe to call periodically and on graceful shutdown.
    /// </summary>
    public void Checkpoint()
    {
        if (_journal is null)
        {
            return;
        }

        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            var live = new List<Lease>();
            var counters = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var (name, state) in _locks)
            {
                counters[name] = state.FencingCounter;
                ExpireIfNeeded(state, now);
                if (state.Current is not null)
                {
                    live.Add(state.Current);
                }
            }

            _journal.Checkpoint(live, counters);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _sweeper.Dispose();
    }

    // ------------------------------------------------------------------
    // Internals — all called with _gate held.
    // ------------------------------------------------------------------

    private LockState GetOrCreate(string name)
    {
        if (!_locks.TryGetValue(name, out var state))
        {
            state = new LockState();
            _locks[name] = state;
        }

        return state;
    }

    private AcquireResult GrantLocked(LockState state, string name, string holderId, TimeSpan ttl, DateTimeOffset now)
    {
        var token = ++state.FencingCounter;
        var lease = new Lease(name, holderId, token, now, now + ttl);
        state.Current = lease;
        Journal("granted", name, holderId, token, lease.AcquiredAtUtc, lease.ExpiresAtUtc);
        return new AcquireResult(AcquireStatus.Granted, lease, null, null, null);
    }

    /// <summary>Grants the lock to the first live waiter in FIFO order, if any.</summary>
    private void GrantNextLocked(LockState state, string name, DateTimeOffset now)
    {
        while (state.Current is null && state.Waiters.Count > 0)
        {
            var waiter = state.Waiters.Dequeue();
            if (waiter.Cancelled || now >= waiter.DeadlineUtc)
            {
                waiter.Completion.TrySetResult(new AcquireResult(
                    AcquireStatus.TimedOut, null, null, null, "Wait timed out before the lock freed."));
                continue;
            }

            var result = GrantLocked(state, name, waiter.HolderId, waiter.Ttl, now);
            waiter.Completion.TrySetResult(result);
            return;
        }
    }

    /// <summary>Frees an expired lease and hands the lock to the next waiter.</summary>
    private void ExpireIfNeeded(LockState state, DateTimeOffset now)
    {
        if (state.Current is not null && state.Current.IsExpired(now))
        {
            var expired = state.Current;
            state.Current = null;
            Journal("expired", expired.Name, expired.HolderId, expired.FencingToken, null, null);
            GrantNextLocked(state, expired.Name, now);
        }
    }

    private void Sweep()
    {
        try
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                var now = DateTimeOffset.UtcNow;
                foreach (var (name, state) in _locks)
                {
                    ExpireIfNeeded(state, now);
                    // Drop waiters whose deadline passed even if the lock is held.
                    while (state.Waiters.Count > 0)
                    {
                        var head = state.Waiters.Peek();
                        if (!head.Cancelled && head.DeadlineUtc > now)
                        {
                            break;
                        }

                        state.Waiters.Dequeue();
                        head.Completion.TrySetResult(new AcquireResult(
                            AcquireStatus.TimedOut, null, null, null, "Wait timed out."));
                    }
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Timer fired during disposal; nothing to do.
        }
    }

    private void Recover()
    {
        // Called once from the constructor, before the sweeper can race us.
        var now = DateTimeOffset.UtcNow;
        var snapshot = _journal!.ReadSnapshot();
        var lastSeq = snapshot?.LastSeq ?? 0;

        if (snapshot is not null)
        {
            foreach (var lease in snapshot.Leases)
            {
                if (lease.IsExpired(now))
                {
                    continue;
                }

                var state = GetOrCreate(lease.Name);
                state.Current = lease;
            }

            foreach (var (name, counter) in snapshot.FencingCounters)
            {
                GetOrCreate(name).FencingCounter = counter;
            }
        }

        foreach (var e in _journal.ReadAll())
        {
            if (e.Seq <= lastSeq)
            {
                continue;
            }

            var state = GetOrCreate(e.Name);
            switch (e.Kind)
            {
                case "granted":
                    if (e.Token is not null && e.HolderId is not null
                        && e.AcquiredAtUtc is not null && e.ExpiresAtUtc is not null)
                    {
                        var lease = new Lease(e.Name, e.HolderId, e.Token.Value, e.AcquiredAtUtc.Value, e.ExpiresAtUtc.Value);
                        if (!lease.IsExpired(now))
                        {
                            state.Current = lease;
                        }

                        state.FencingCounter = Math.Max(state.FencingCounter, e.Token.Value);
                    }

                    break;

                case "released":
                case "expired":
                    if (state.Current is not null && e.Token is not null
                        && state.Current.FencingToken == e.Token.Value)
                    {
                        state.Current = null;
                    }

                    break;

                case "renewed":
                    if (state.Current is not null && e.Token is not null
                        && state.Current.FencingToken == e.Token.Value && e.ExpiresAtUtc is not null)
                    {
                        state.Current = state.Current with { ExpiresAtUtc = e.ExpiresAtUtc.Value };
                    }

                    break;
            }
        }

        // Leases that expired while the service was down must not come back.
        foreach (var state in _locks.Values)
        {
            if (state.Current is not null && state.Current.IsExpired(now))
            {
                state.Current = null;
            }
        }
    }

    private void Journal(string kind, string name, string? holderId, long? token,
        DateTimeOffset? acquiredAtUtc, DateTimeOffset? expiresAtUtc)
    {
        if (_journal is null)
        {
            return;
        }

        try
        {
            _journal.Append(kind, name, holderId, token, acquiredAtUtc, expiresAtUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Durability failed; the grant still stands in memory.
            // Losing a journal write is bad, but refusing the lock would be
            // worse — surface it loudly instead of failing silently.
            Console.Error.WriteLine($"[locksmith] WARNING: journal append failed ({kind} {name}): {ex.Message}");
        }
    }

    private static string? Validate(string name, string holderId, TimeSpan? ttl)
    {
        if (!NamePattern.IsMatch(name))
        {
            return "Lock name must be 1-128 characters: letters, digits, '.', '_', '-', ':' — starting with a letter or digit.";
        }

        if (!HolderPattern.IsMatch(holderId))
        {
            return "Holder id must be 1-256 non-whitespace characters.";
        }

        if (ttl is not null && (ttl.Value < MinTtl || ttl.Value > MaxTtl))
        {
            return "TTL must be between 1 second and 24 hours.";
        }

        return null;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}

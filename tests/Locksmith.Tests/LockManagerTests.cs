using Locksmith.Core;
using Xunit;

namespace Locksmith.Tests;

public sealed class LockManagerTests
{
    private static LockManager NewManager() => new(sweepInterval: TimeSpan.FromMilliseconds(20));

    [Fact]
    public void Acquire_GrantsFirstHolder_WithTokenOne()
    {
        using var manager = NewManager();
        var result = manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(30));

        Assert.Equal(AcquireStatus.Granted, result.Status);
        Assert.NotNull(result.Lease);
        Assert.Equal(1, result.Lease!.FencingToken);
        Assert.Equal("worker-1", result.Lease.HolderId);
    }

    [Fact]
    public void Acquire_SecondHolder_ReportsCurrentHolder()
    {
        using var manager = NewManager();
        manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(30));

        var result = manager.TryAcquire("backup", "worker-2", TimeSpan.FromSeconds(30));

        Assert.Equal(AcquireStatus.Held, result.Status);
        Assert.Equal("worker-1", result.CurrentHolderId);
        Assert.NotNull(result.CurrentExpiresAtUtc);
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("has/slash")]
    [InlineData("has#hash")]
    public void Acquire_InvalidName_IsRejected(string name)
    {
        using var manager = NewManager();
        var result = manager.TryAcquire(name, "worker-1", TimeSpan.FromSeconds(30));
        Assert.Equal(AcquireStatus.Invalid, result.Status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(90000)] // > 24h
    public void Acquire_InvalidTtl_IsRejected(double seconds)
    {
        using var manager = NewManager();
        var result = manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(seconds));
        Assert.Equal(AcquireStatus.Invalid, result.Status);
    }

    [Fact]
    public void Release_WithCurrentToken_FreesLock()
    {
        using var manager = NewManager();
        var lease = manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(30)).Lease!;

        var released = manager.Release("backup", "worker-1", lease.FencingToken);

        Assert.Equal(ReleaseStatus.Released, released.Status);
        Assert.Equal(AcquireStatus.Granted,
            manager.TryAcquire("backup", "worker-2", TimeSpan.FromSeconds(30)).Status);
    }

    [Fact]
    public void Release_WrongHolder_IsRejected()
    {
        using var manager = NewManager();
        var lease = manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(30)).Lease!;

        var result = manager.Release("backup", "worker-2", lease.FencingToken);

        Assert.Equal(ReleaseStatus.WrongHolder, result.Status);
        Assert.NotNull(manager.GetStatus("backup")); // Still held.
    }

    [Fact]
    public void Release_StaleToken_IsRejected_AndDoesNotFreeNextHoldersLease()
    {
        using var manager = NewManager();
        var first = manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(1)).Lease!;
        Thread.Sleep(1200); // Lease expires; sweeper frees it.
        var second = manager.TryAcquire("backup", "worker-2", TimeSpan.FromSeconds(30)).Lease!;
        Assert.Equal(2, second.FencingToken);

        // The first holder, unaware it lost the lease, tries to release.
        var result = manager.Release("backup", "worker-1", first.FencingToken);

        Assert.Equal(ReleaseStatus.StaleToken, result.Status);
        Assert.Equal("worker-2", manager.GetStatus("backup")!.HolderId);
    }

    [Fact]
    public void Release_FreeLock_ReturnsNotHeld()
    {
        using var manager = NewManager();
        Assert.Equal(ReleaseStatus.NotHeld, manager.Release("backup", "worker-1", 1).Status);
    }

    [Fact]
    public void Renew_ExtendsExpiry_AndKeepsToken()
    {
        using var manager = NewManager();
        var lease = manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(30)).Lease!;

        var renewed = manager.Renew("backup", "worker-1", lease.FencingToken, TimeSpan.FromSeconds(300));

        Assert.Equal(RenewStatus.Renewed, renewed.Status);
        Assert.Equal(lease.FencingToken, renewed.Lease!.FencingToken);
        Assert.True(renewed.Lease.ExpiresAtUtc > lease.ExpiresAtUtc);
    }

    [Fact]
    public void Renew_StaleToken_IsRejected()
    {
        using var manager = NewManager();
        var first = manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(1)).Lease!;
        Thread.Sleep(1200);
        var second = manager.TryAcquire("backup", "worker-2", TimeSpan.FromSeconds(30)).Lease!;

        var result = manager.Renew("backup", "worker-1", first.FencingToken, TimeSpan.FromSeconds(60));

        Assert.Equal(RenewStatus.StaleToken, result.Status);
        Assert.Equal(second.ExpiresAtUtc, manager.GetStatus("backup")!.ExpiresAtUtc);
    }

    [Fact]
    public void ExpiredLease_FreesLockAutomatically()
    {
        using var manager = NewManager();
        manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(1));
        Thread.Sleep(1300);

        Assert.Null(manager.GetStatus("backup"));
        Assert.Equal(AcquireStatus.Granted,
            manager.TryAcquire("backup", "worker-2", TimeSpan.FromSeconds(30)).Status);
    }

    [Fact]
    public async Task AcquireAsync_WaitsForRelease_ThenGrants()
    {
        using var manager = NewManager();
        var lease = manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(30)).Lease!;

        var waiting = manager.AcquireAsync("backup", "worker-2", TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);

        manager.Release("backup", "worker-1", lease.FencingToken);
        var granted = await waiting;

        Assert.Equal(AcquireStatus.Granted, granted.Status);
        Assert.Equal("worker-2", granted.Lease!.HolderId);
    }

    [Fact]
    public async Task AcquireAsync_TimesOut_WhenLockStaysHeld()
    {
        using var manager = NewManager();
        manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(30));

        var result = await manager.AcquireAsync("backup", "worker-2", TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(200));

        Assert.Equal(AcquireStatus.TimedOut, result.Status);
    }

    [Fact]
    public async Task WaitQueue_IsFifo()
    {
        using var manager = NewManager();
        var first = manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(30)).Lease!;

        // Enqueued synchronously, in call order.
        var tA = manager.AcquireAsync("backup", "a", TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10));
        var tB = manager.AcquireAsync("backup", "b", TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10));
        var tC = manager.AcquireAsync("backup", "c", TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10));

        manager.Release("backup", "worker-1", first.FencingToken);
        var grantedA = await tA;
        Assert.Equal("a", grantedA.Lease!.HolderId);

        manager.Release("backup", "a", grantedA.Lease.FencingToken);
        var grantedB = await tB;
        Assert.Equal("b", grantedB.Lease!.HolderId);

        manager.Release("backup", "b", grantedB.Lease.FencingToken);
        var grantedC = await tC;
        Assert.Equal("c", grantedC.Lease!.HolderId);
    }

    [Fact]
    public async Task ConcurrentAcquire_GrantsExactlyOneWinner()
    {
        using var manager = NewManager();
        var tasks = Enumerable.Range(0, 20)
            .Select(i => Task.Run(() => manager.TryAcquire("race", $"worker-{i}", TimeSpan.FromSeconds(30))))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.Single(results, r => r.Status == AcquireStatus.Granted);
        Assert.Equal(19, results.Count(r => r.Status == AcquireStatus.Held));
    }

    [Fact]
    public void FencingTokens_AreMonotonicPerLockName()
    {
        using var manager = NewManager();
        var tokens = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            var lease = manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(30)).Lease!;
            tokens.Add(lease.FencingToken);
            manager.Release("backup", "worker-1", lease.FencingToken);
        }

        Assert.Equal(new[] { 1L, 2L, 3L }, tokens);
    }

    [Fact]
    public void FencingCounters_AreIndependentPerLockName()
    {
        using var manager = NewManager();
        var a = manager.TryAcquire("lock-a", "w", TimeSpan.FromSeconds(30)).Lease!;
        var b = manager.TryAcquire("lock-b", "w", TimeSpan.FromSeconds(30)).Lease!;

        Assert.Equal(1, a.FencingToken);
        Assert.Equal(1, b.FencingToken);
    }

    [Fact]
    public void ListLocks_ReturnsHeldLocksSorted()
    {
        using var manager = NewManager();
        manager.TryAcquire("zebra", "w", TimeSpan.FromSeconds(30));
        manager.TryAcquire("alpha", "w", TimeSpan.FromSeconds(30));
        manager.TryAcquire("middle", "w", TimeSpan.FromSeconds(30));

        var locks = manager.ListLocks();

        Assert.Equal(new[] { "alpha", "middle", "zebra" }, locks.Select(l => l.Name));
        Assert.Equal(3, manager.LockCount);
    }

    [Fact]
    public void GetStatus_FreeLock_ReturnsNull()
    {
        using var manager = NewManager();
        Assert.Null(manager.GetStatus("nothing"));
    }
}

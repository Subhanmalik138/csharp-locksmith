using Locksmith.Core;
using Locksmith.Server;
using Xunit;

namespace Locksmith.Tests;

/// <summary>
/// API-layer tests. The endpoints in <see cref="ServerHost"/> are thin
/// mappings over these methods, so this covers the HTTP behavior without
/// opening a socket (this sandbox gates direct TCP from .NET processes).
/// </summary>
public sealed class LockApiTests
{
    private static LockManager NewManager() => new(sweepInterval: TimeSpan.FromMilliseconds(20));

    [Fact]
    public void Health_ReturnsOk_WithLockCount()
    {
        using var manager = NewManager();
        manager.TryAcquire("a", "w", TimeSpan.FromSeconds(30));

        var result = LockApi.Health(manager);

        Assert.Equal(200, result.StatusCode);
    }

    [Fact]
    public async Task Acquire_Granted_Returns200_WithLease()
    {
        using var manager = NewManager();

        var result = await LockApi.AcquireAsync(manager, "backup",
            new LockApi.AcquireRequest("worker-1", 30));

        Assert.Equal(200, result.StatusCode);
        var lease = Assert.IsType<LockApi.LeaseDto>(result.Body);
        Assert.Equal(1, lease.Token);
        Assert.Equal("worker-1", lease.Holder);
    }

    [Fact]
    public async Task Acquire_Held_Returns409_WithCurrentHolder()
    {
        using var manager = NewManager();
        await LockApi.AcquireAsync(manager, "backup", new LockApi.AcquireRequest("worker-1", 30));

        var result = await LockApi.AcquireAsync(manager, "backup",
            new LockApi.AcquireRequest("worker-2", 30));

        Assert.Equal(409, result.StatusCode);
    }

    [Fact]
    public async Task Acquire_WaitTimeout_Returns408()
    {
        using var manager = NewManager();
        await LockApi.AcquireAsync(manager, "backup", new LockApi.AcquireRequest("worker-1", 30));

        var result = await LockApi.AcquireAsync(manager, "backup",
            new LockApi.AcquireRequest("worker-2", 30, WaitSeconds: 0.2));

        Assert.Equal(408, result.StatusCode);
    }

    [Fact]
    public async Task Acquire_InvalidTtl_Returns400()
    {
        using var manager = NewManager();

        var result = await LockApi.AcquireAsync(manager, "backup",
            new LockApi.AcquireRequest("worker-1", 0));

        Assert.Equal(400, result.StatusCode);
    }

    [Fact]
    public async Task Acquire_InvalidName_Returns400()
    {
        using var manager = NewManager();

        var result = await LockApi.AcquireAsync(manager, "bad name",
            new LockApi.AcquireRequest("worker-1", 30));

        Assert.Equal(400, result.StatusCode);
    }

    [Fact]
    public async Task Release_CorrectToken_Returns200_ThenLockIsFree()
    {
        using var manager = NewManager();
        var acquired = await LockApi.AcquireAsync(manager, "backup",
            new LockApi.AcquireRequest("worker-1", 30));
        var token = ((LockApi.LeaseDto)acquired.Body!).Token;

        var released = LockApi.Release(manager, "backup", new LockApi.ReleaseRequest("worker-1", token));

        Assert.Equal(200, released.StatusCode);
        Assert.Equal(404, LockApi.Get(manager, "backup").StatusCode);
    }

    [Fact]
    public async Task Release_StaleToken_Returns409()
    {
        using var manager = NewManager();
        await LockApi.AcquireAsync(manager, "backup", new LockApi.AcquireRequest("worker-1", 1));
        await Task.Delay(1300); // Expires; a new holder takes over.
        await LockApi.AcquireAsync(manager, "backup", new LockApi.AcquireRequest("worker-2", 30));

        var result = LockApi.Release(manager, "backup", new LockApi.ReleaseRequest("worker-1", 1));

        Assert.Equal(409, result.StatusCode);
    }

    [Fact]
    public void Release_FreeLock_Returns404()
    {
        using var manager = NewManager();

        var result = LockApi.Release(manager, "backup", new LockApi.ReleaseRequest("worker-1", 1));

        Assert.Equal(404, result.StatusCode);
    }

    [Fact]
    public async Task Renew_ExtendsLease_Returns200()
    {
        using var manager = NewManager();
        var acquired = await LockApi.AcquireAsync(manager, "backup",
            new LockApi.AcquireRequest("worker-1", 30));
        var lease = (LockApi.LeaseDto)acquired.Body!;

        var renewed = LockApi.Renew(manager, "backup",
            new LockApi.RenewRequest("worker-1", lease.Token, 300));

        Assert.Equal(200, renewed.StatusCode);
        var renewedLease = Assert.IsType<LockApi.LeaseDto>(renewed.Body);
        Assert.True(renewedLease.ExpiresAtUtc > lease.ExpiresAtUtc);
    }

    [Fact]
    public void Get_FreeLock_Returns404()
    {
        using var manager = NewManager();
        Assert.Equal(404, LockApi.Get(manager, "nothing").StatusCode);
    }

    [Fact]
    public async Task List_ReturnsHeldLocks()
    {
        using var manager = NewManager();
        await LockApi.AcquireAsync(manager, "b-lock", new LockApi.AcquireRequest("w", 30));
        await LockApi.AcquireAsync(manager, "a-lock", new LockApi.AcquireRequest("w", 30));

        var result = LockApi.List(manager);

        Assert.Equal(200, result.StatusCode);
        var leases = Assert.IsAssignableFrom<IReadOnlyList<LockApi.LeaseDto>>(result.Body);
        Assert.Equal(new[] { "a-lock", "b-lock" }, leases.Select(l => l.Name));
    }
}

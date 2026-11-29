using Locksmith.Core;
using Xunit;

namespace Locksmith.Tests;

public sealed class JournalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(),
        "locksmith-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void Recovery_RestoresHeldLocks_AndFencingCounters()
    {
        var journal = new JsonlLeaseJournal(_dir);
        using (var manager = new LockManager(journal))
        {
            manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(300));
            manager.TryAcquire("deploy", "worker-2", TimeSpan.FromSeconds(300));
        }

        // Simulate a restart: fresh journal + manager over the same directory.
        using var recovered = new LockManager(new JsonlLeaseJournal(_dir));

        Assert.Equal("worker-1", recovered.GetStatus("backup")!.HolderId);
        Assert.Equal("worker-2", recovered.GetStatus("deploy")!.HolderId);

        // The fencing counter survived: the next grant is token 2, not 1.
        recovered.Release("backup", "worker-1", 1);
        var next = recovered.TryAcquire("backup", "worker-3", TimeSpan.FromSeconds(30)).Lease!;
        Assert.Equal(2, next.FencingToken);
    }

    [Fact]
    public void Recovery_DropsLeases_ThatExpiredWhileDown()
    {
        var journal = new JsonlLeaseJournal(_dir);
        using (var manager = new LockManager(journal))
        {
            manager.TryAcquire("short", "worker-1", TimeSpan.FromSeconds(1));
            manager.TryAcquire("long", "worker-1", TimeSpan.FromSeconds(300));
        }

        Thread.Sleep(1300); // "short" expires while the service is down.

        using var recovered = new LockManager(new JsonlLeaseJournal(_dir));

        Assert.Null(recovered.GetStatus("short"));
        Assert.NotNull(recovered.GetStatus("long"));
    }

    [Fact]
    public void Recovery_ReplaysReleases_AndRenews_InOrder()
    {
        var journal = new JsonlLeaseJournal(_dir);
        using (var manager = new LockManager(journal))
        {
            var lease = manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(300)).Lease!;
            manager.Renew("backup", "worker-1", lease.FencingToken, TimeSpan.FromSeconds(600));
            manager.Release("backup", "worker-1", lease.FencingToken);
            manager.TryAcquire("backup", "worker-2", TimeSpan.FromSeconds(300));
        }

        using var recovered = new LockManager(new JsonlLeaseJournal(_dir));

        var status = recovered.GetStatus("backup")!;
        Assert.Equal("worker-2", status.HolderId);
        Assert.Equal(2, status.FencingToken);
    }

    [Fact]
    public void Checkpoint_SnapshotsState_AndRecoveryUsesIt()
    {
        var journal = new JsonlLeaseJournal(_dir);
        using (var manager = new LockManager(journal))
        {
            manager.TryAcquire("backup", "worker-1", TimeSpan.FromSeconds(300));
            manager.Checkpoint();
        }

        Assert.True(File.Exists(Path.Combine(_dir, "snapshot.json")));
        Assert.Equal(0, new FileInfo(Path.Combine(_dir, "journal.jsonl")).Length);

        using var recovered = new LockManager(new JsonlLeaseJournal(_dir));
        Assert.Equal("worker-1", recovered.GetStatus("backup")!.HolderId);

        // Events after the checkpoint still replay on top of the snapshot.
        recovered.Release("backup", "worker-1", 1);
        using var recovered2 = new LockManager(new JsonlLeaseJournal(_dir));
        Assert.Null(recovered2.GetStatus("backup"));
    }

    [Fact]
    public void ReadAll_SkipsTornFinalLine()
    {
        var journal = new JsonlLeaseJournal(_dir);
        journal.Append("granted", "backup", "worker-1", 1,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(30));
        File.AppendAllText(Path.Combine(_dir, "journal.jsonl"), "{\"seq\":2,\"kind\":\"gran");

        var events = new JsonlLeaseJournal(_dir).ReadAll();

        Assert.Single(events);
        Assert.Equal("granted", events[0].Kind);
    }

    [Fact]
    public void Journal_AssignsIncreasingSequenceNumbers()
    {
        var journal = new JsonlLeaseJournal(_dir);
        var first = journal.Append("granted", "a", "w", 1, null, null);
        var second = journal.Append("released", "a", "w", 1, null, null);

        Assert.True(second.Seq > first.Seq);
        Assert.Equal(2, journal.ReadAll().Count);
    }
}

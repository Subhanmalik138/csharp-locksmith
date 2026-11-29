using Locksmith.Core;

namespace Locksmith.Server;

/// <summary>
/// The HTTP API for <see cref="LockManager"/>, built on Kestrel minimal APIs.
/// Binds to loopback by default; use --bind 0.0.0.0 to expose it.
///
/// Endpoints:
///   GET  /health                    — liveness + lock count
///   GET  /locks                     — all held locks
///   GET  /locks/{name}              — one lock's status (404 when free)
///   POST /locks/{name}/acquire      — grant (409 when held; ?wait supported)
///   POST /locks/{name}/release      — release (fencing-token checked)
///   POST /locks/{name}/renew        — extend a lease (fencing-token checked)
/// </summary>
public static class ServerHost
{
    public sealed record AcquireRequest(string Holder, double TtlSeconds, double? WaitSeconds = null);
    public sealed record ReleaseRequest(string Holder, long Token);
    public sealed record RenewRequest(string Holder, long Token, double TtlSeconds);
    public sealed record LeaseDto(string Name, string Holder, long Token, DateTimeOffset AcquiredAtUtc, DateTimeOffset ExpiresAtUtc);
    public sealed record ErrorDto(string Error);

    public static LeaseDto ToDto(Lease lease) => new(
        lease.Name, lease.HolderId, lease.FencingToken, lease.AcquiredAtUtc, lease.ExpiresAtUtc);

    /// <summary>Builds the app around an existing manager (used by tests and by RunAsync).</summary>
    public static WebApplication CreateApp(LockManager manager, string bindAddress, int port)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://{bindAddress}:{port}");
        var app = builder.Build();

        app.MapGet("/health", () => Results.Json(new
        {
            status = "ok",
            locks = manager.LockCount,
            timeUtc = DateTimeOffset.UtcNow
        }));

        app.MapGet("/locks", () => Results.Json(
            manager.ListLocks().Select(l => new LeaseDto(
                l.Name, l.HolderId, l.FencingToken, l.AcquiredAtUtc, l.ExpiresAtUtc))));

        app.MapGet("/locks/{name}", (string name) =>
        {
            var info = manager.GetStatus(name);
            return info is null
                ? Results.NotFound(new ErrorDto($"Lock '{name}' is not held."))
                : Results.Json(new LeaseDto(info.Name, info.HolderId, info.FencingToken,
                    info.AcquiredAtUtc, info.ExpiresAtUtc));
        });

        app.MapPost("/locks/{name}/acquire", async (string name, AcquireRequest req) =>
        {
            if (req.TtlSeconds is < 1 or > 86_400)
            {
                return Results.BadRequest(new ErrorDto("ttlSeconds must be between 1 and 86400."));
            }

            var ttl = TimeSpan.FromSeconds(req.TtlSeconds);
            AcquireResult result;
            if (req.WaitSeconds is > 0)
            {
                result = await manager.AcquireAsync(name, req.Holder, ttl,
                    TimeSpan.FromSeconds(req.WaitSeconds.Value));
            }
            else
            {
                result = manager.TryAcquire(name, req.Holder, ttl);
            }

            return result.Status switch
            {
                AcquireStatus.Granted => Results.Json(ToDto(result.Lease!)),
                AcquireStatus.Held => Results.Conflict(new
                {
                    error = result.Message,
                    holder = result.CurrentHolderId,
                    expiresAtUtc = result.CurrentExpiresAtUtc
                }),
                AcquireStatus.TimedOut => Results.StatusCode(StatusCodes.Status408RequestTimeout),
                _ => Results.BadRequest(new ErrorDto(result.Message ?? "Invalid acquire request."))
            };
        });

        app.MapPost("/locks/{name}/release", (string name, ReleaseRequest req) =>
        {
            var result = manager.Release(name, req.Holder, req.Token);
            return result.Status switch
            {
                ReleaseStatus.Released => Results.Json(new { released = true }),
                ReleaseStatus.NotHeld => Results.NotFound(new ErrorDto(result.Message ?? "Not held.")),
                ReleaseStatus.WrongHolder => Results.Conflict(new ErrorDto(result.Message ?? "Wrong holder.")),
                ReleaseStatus.StaleToken => Results.Conflict(new ErrorDto(result.Message ?? "Stale token.")),
                _ => Results.BadRequest(new ErrorDto(result.Message ?? "Invalid release request."))
            };
        });

        app.MapPost("/locks/{name}/renew", (string name, RenewRequest req) =>
        {
            if (req.TtlSeconds is < 1 or > 86_400)
            {
                return Results.BadRequest(new ErrorDto("ttlSeconds must be between 1 and 86400."));
            }

            var result = manager.Renew(name, req.Holder, req.Token, TimeSpan.FromSeconds(req.TtlSeconds));
            return result.Status switch
            {
                RenewStatus.Renewed => Results.Json(ToDto(result.Lease!)),
                RenewStatus.NotHeld => Results.NotFound(new ErrorDto(result.Message ?? "Not held.")),
                RenewStatus.WrongHolder => Results.Conflict(new ErrorDto(result.Message ?? "Wrong holder.")),
                RenewStatus.StaleToken => Results.Conflict(new ErrorDto(result.Message ?? "Stale token.")),
                _ => Results.BadRequest(new ErrorDto(result.Message ?? "Invalid renew request."))
            };
        });

        return app;
    }

    /// <summary>
    /// Parses CLI args (--port, --data, --bind), recovers the lock table from
    /// the journal, and serves until cancelled. Checkpoints every 30 seconds
    /// and once more on graceful shutdown.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        var port = GetOption(args, "--port", Environment.GetEnvironmentVariable("LOCKSMITH_PORT") ?? "5299");
        var dataDir = GetOption(args, "--data", Environment.GetEnvironmentVariable("LOCKSMITH_DATA") ?? "locksmith-data");
        var bind = GetOption(args, "--bind", "127.0.0.1");

        if (!int.TryParse(port, out var portNumber) || portNumber is < 1 or > 65535)
        {
            Console.Error.WriteLine("Invalid --port (1-65535).");
            return 2;
        }

        var journal = new JsonlLeaseJournal(dataDir);
        using var manager = new LockManager(journal);
        var app = CreateApp(manager, bind, portNumber);

        // Periodic checkpointing keeps the journal short and recovery fast.
        using var checkpointTimer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        var checkpointTask = Task.Run(async () =>
        {
            try
            {
                while (await checkpointTimer.WaitForNextTickAsync(cancellationToken))
                {
                    manager.Checkpoint();
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown: fall through to the final checkpoint below.
            }
        }, cancellationToken);

        Console.WriteLine($"Locksmith listening on http://{bind}:{portNumber} (data: {Path.GetFullPath(dataDir)})");
        await app.RunAsync(cancellationToken);
        manager.Checkpoint();
        checkpointTimer.Dispose();
        await checkpointTask;
        return 0;
    }

    private static string GetOption(string[] args, string name, string fallback)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == name)
            {
                return args[i + 1];
            }
        }

        return fallback;
    }
}

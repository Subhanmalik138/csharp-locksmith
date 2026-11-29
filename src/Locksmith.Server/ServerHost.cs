using Locksmith.Core;

namespace Locksmith.Server;

/// <summary>
/// The HTTP transport for <see cref="LockManager"/>, built on Kestrel minimal
/// APIs. All decisions live in <see cref="LockApi"/> (unit-testable without
/// a socket); this class only maps results onto HTTP responses and owns the
/// process lifecycle: journal recovery, periodic checkpoints, graceful stop.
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
    /// <summary>Builds the app around an existing manager (used by tests and by RunAsync).</summary>
    public static WebApplication CreateApp(LockManager manager, string bindAddress, int port)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://{bindAddress}:{port}");
        var app = builder.Build();

        app.MapGet("/health", () => ToIResult(LockApi.Health(manager)));
        app.MapGet("/locks", () => ToIResult(LockApi.List(manager)));
        app.MapGet("/locks/{name}", (string name) => ToIResult(LockApi.Get(manager, name)));
        app.MapPost("/locks/{name}/acquire",
            async (string name, LockApi.AcquireRequest req) =>
                ToIResult(await LockApi.AcquireAsync(manager, name, req)));
        app.MapPost("/locks/{name}/release",
            (string name, LockApi.ReleaseRequest req) =>
                ToIResult(LockApi.Release(manager, name, req)));
        app.MapPost("/locks/{name}/renew",
            (string name, LockApi.RenewRequest req) =>
                ToIResult(LockApi.Renew(manager, name, req)));

        return app;
    }

    private static IResult ToIResult(LockApi.Result result) =>
        result.Body is null
            ? Results.StatusCode(result.StatusCode)
            : Results.Json(result.Body, statusCode: result.StatusCode);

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

using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Locksmith.Server;

namespace Locksmith.Cli;

/// <summary>
/// The `locksmith` command-line client.
///
///   locksmith serve [--port 5299] [--data DIR] [--bind ADDR]
///   locksmith acquire NAME [--holder ID] [--ttl SECONDS] [--wait SECONDS]
///   locksmith release NAME --token N [--holder ID]
///   locksmith renew   NAME --token N [--ttl SECONDS] [--holder ID]
///   locksmith exec    NAME [--ttl SECONDS] [--wait SECONDS] -- COMMAND...
///   locksmith list
///   locksmith status  NAME
///
/// Every command takes --server URL (default http://127.0.0.1:5299).
/// Exit codes: 0 success, 1 lock conflict / not found / server unreachable,
/// 2 usage error. `exec` exits with the child process's exit code.
/// </summary>
public static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private const string Usage = """
        locksmith — distributed lock service client

        Usage:
          locksmith serve [--port 5299] [--data DIR] [--bind ADDR]
              Start the lock server (default: http://127.0.0.1:5299).

          locksmith acquire NAME [--holder ID] [--ttl SECONDS] [--wait SECONDS]
              Acquire a lock. Prints the fencing token on success.
              --wait queues for up to SECONDS instead of failing at once.

          locksmith release NAME --token N [--holder ID]
              Release a lock. A stale token is rejected (exit 1).

          locksmith renew NAME --token N [--ttl SECONDS] [--holder ID]
              Extend a lease. A stale token is rejected (exit 1).

          locksmith exec NAME [--ttl SECONDS] [--wait SECONDS] -- COMMAND [ARGS...]
              Acquire the lock, run COMMAND, release it, and exit with the
              command's exit code. Like flock, but across machines.

          locksmith list
              List all held locks.

          locksmith status NAME
              Show one lock, or report it free.

        Options:
          --server URL   Lock server base URL (default http://127.0.0.1:5299).
          --holder ID    Defaults to "<machine>-<pid>".
          --ttl SECONDS  Lease lifetime (default 30, 1-86400).
        """;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 2 : 0;
        }

        var command = args[0];
        var rest = args.Skip(1).ToArray();

        try
        {
            return command switch
            {
                "serve" => await ServerHost.RunAsync(rest),
                "acquire" => await AcquireAsync(rest),
                "release" => await ReleaseAsync(rest),
                "renew" => await RenewAsync(rest),
                "exec" => await ExecAsync(rest),
                "list" => await ListAsync(rest),
                "status" => await StatusAsync(rest),
                _ => Fail($"Unknown command '{command}'. Run `locksmith --help`.", 2)
            };
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"Cannot reach the lock server: {ex.Message}");
            Console.Error.WriteLine("Is it running? Start one with `locksmith serve`.");
            return 1;
        }
    }

    // ------------------------------------------------------------------
    // Commands
    // ------------------------------------------------------------------

    private static async Task<int> AcquireAsync(string[] args)
    {
        var (name, opts) = ParseNameAndOptions(args, "acquire");
        if (name is null)
        {
            return 2;
        }

        var holder = opts.GetValueOrDefault("--holder") ?? DefaultHolder();
        var ttl = ParseDouble(opts, "--ttl", 30);
        var wait = ParseDouble(opts, "--wait", 0);
        if (ttl is null || wait is null)
        {
            return 2;
        }

        using var client = CreateClient(opts);
        var response = await client.PostAsJsonAsync(
            $"/locks/{Uri.EscapeDataString(name)}/acquire",
            new { holder, ttlSeconds = ttl.Value, waitSeconds = wait.Value },
            JsonOptions);
        var body = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            Console.Error.WriteLine(ExtractError(body) ?? $"Acquire failed ({(int)response.StatusCode}).");
            return 1;
        }

        var lease = JsonSerializer.Deserialize<ServerHost.LeaseDto>(body, JsonOptions)!;
        Console.WriteLine($"Acquired '{lease.Name}' — token {lease.Token}, holder '{lease.Holder}', expires {lease.ExpiresAtUtc:O}");
        return 0;
    }

    private static async Task<int> ReleaseAsync(string[] args)
    {
        var (name, opts) = ParseNameAndOptions(args, "release");
        if (name is null)
        {
            return 2;
        }

        if (!TryGetToken(opts, out var token))
        {
            return 2;
        }

        var holder = opts.GetValueOrDefault("--holder") ?? DefaultHolder();
        using var client = CreateClient(opts);
        var response = await client.PostAsJsonAsync(
            $"/locks/{Uri.EscapeDataString(name)}/release",
            new { holder, token },
            JsonOptions);

        if (response.IsSuccessStatusCode)
        {
            Console.WriteLine($"Released '{name}'.");
            return 0;
        }

        Console.Error.WriteLine(ExtractError(await response.Content.ReadAsStringAsync())
            ?? $"Release failed ({(int)response.StatusCode}).");
        return 1;
    }

    private static async Task<int> RenewAsync(string[] args)
    {
        var (name, opts) = ParseNameAndOptions(args, "renew");
        if (name is null)
        {
            return 2;
        }

        if (!TryGetToken(opts, out var token))
        {
            return 2;
        }

        var holder = opts.GetValueOrDefault("--holder") ?? DefaultHolder();
        var ttl = ParseDouble(opts, "--ttl", 30);
        if (ttl is null)
        {
            return 2;
        }

        using var client = CreateClient(opts);
        var response = await client.PostAsJsonAsync(
            $"/locks/{Uri.EscapeDataString(name)}/renew",
            new { holder, token, ttlSeconds = ttl.Value },
            JsonOptions);
        var body = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            Console.Error.WriteLine(ExtractError(body) ?? $"Renew failed ({(int)response.StatusCode}).");
            return 1;
        }

        var lease = JsonSerializer.Deserialize<ServerHost.LeaseDto>(body, JsonOptions)!;
        Console.WriteLine($"Renewed '{lease.Name}' — token {lease.Token}, now expires {lease.ExpiresAtUtc:O}");
        return 0;
    }

    private static async Task<int> ExecAsync(string[] args)
    {
        // Split at "--": everything after it is the child command.
        var separator = Array.IndexOf(args, "--");
        if (separator < 0)
        {
            Console.Error.WriteLine("Usage: locksmith exec NAME [--ttl S] [--wait S] -- COMMAND [ARGS...]");
            return 2;
        }

        var name = args[0];
        var opts = ParseOptions(args[1..separator]);
        var childArgs = args[(separator + 1)..];
        if (string.IsNullOrWhiteSpace(name) || childArgs.Length == 0)
        {
            Console.Error.WriteLine("Usage: locksmith exec NAME [--ttl S] [--wait S] -- COMMAND [ARGS...]");
            return 2;
        }

        var holder = opts.GetValueOrDefault("--holder") ?? DefaultHolder();
        var ttl = ParseDouble(opts, "--ttl", 30);
        var wait = ParseDouble(opts, "--wait", 0);
        if (ttl is null || wait is null)
        {
            return 2;
        }

        using var client = CreateClient(opts);
        var acquire = await client.PostAsJsonAsync(
            $"/locks/{Uri.EscapeDataString(name)}/acquire",
            new { holder, ttlSeconds = ttl.Value, waitSeconds = wait.Value },
            JsonOptions);
        if (!acquire.IsSuccessStatusCode)
        {
            Console.Error.WriteLine(ExtractError(await acquire.Content.ReadAsStringAsync())
                ?? $"Could not acquire '{name}' ({(int)acquire.StatusCode}).");
            return 1;
        }

        var lease = JsonSerializer.Deserialize<ServerHost.LeaseDto>(
            await acquire.Content.ReadAsStringAsync(), JsonOptions)!;

        var child = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = childArgs[0],
                UseShellExecute = false
            }
        };
        foreach (var a in childArgs.Skip(1))
        {
            child.StartInfo.ArgumentList.Add(a);
        }

        // Keep the lease alive for long-running commands: renew at half TTL.
        using var renewTimer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, ttl.Value / 2)));
        var renewCts = new CancellationTokenSource();
        var renewTask = Task.Run(async () =>
        {
            try
            {
                while (await renewTimer.WaitForNextTickAsync(renewCts.Token))
                {
                    var r = await client.PostAsJsonAsync(
                        $"/locks/{Uri.EscapeDataString(name)}/renew",
                        new { holder, token = lease.Token, ttlSeconds = ttl.Value },
                        JsonOptions, renewCts.Token);
                    if (!r.IsSuccessStatusCode)
                    {
                        Console.Error.WriteLine("Warning: lease renewal failed; the lock may expire mid-command.");
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
        }, renewCts.Token);

        int exitCode;
        try
        {
            child.Start();
            await child.WaitForExitAsync();
            exitCode = child.ExitCode;
        }
        finally
        {
            await renewCts.CancelAsync();
            renewTimer.Dispose();
            await client.PostAsJsonAsync(
                $"/locks/{Uri.EscapeDataString(name)}/release",
                new { holder, token = lease.Token },
                JsonOptions);
        }

        _ = renewTask; // Renewal errors are already reported; don't fail the run on them.
        return exitCode;
    }

    private static async Task<int> ListAsync(string[] args)
    {
        var opts = ParseOptions(args);
        using var client = CreateClient(opts);
        var leases = await client.GetFromJsonAsync<List<ServerHost.LeaseDto>>("/locks", JsonOptions);
        if (leases is null || leases.Count == 0)
        {
            Console.WriteLine("No locks held.");
            return 0;
        }

        Console.WriteLine($"{"Lock",-24} {"Holder",-20} {"Token",-8} Expires (UTC)");
        foreach (var l in leases)
        {
            Console.WriteLine($"{l.Name,-24} {l.Holder,-20} {l.Token,-8} {l.ExpiresAtUtc:O}");
        }

        return 0;
    }

    private static async Task<int> StatusAsync(string[] args)
    {
        var (name, opts) = ParseNameAndOptions(args, "status");
        if (name is null)
        {
            return 2;
        }

        using var client = CreateClient(opts);
        var response = await client.GetAsync($"/locks/{Uri.EscapeDataString(name)}");
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            Console.WriteLine($"'{name}' is free.");
            return 0;
        }

        if (!response.IsSuccessStatusCode)
        {
            Console.Error.WriteLine($"Status check failed ({(int)response.StatusCode}).");
            return 1;
        }

        var lease = JsonSerializer.Deserialize<ServerHost.LeaseDto>(
            await response.Content.ReadAsStringAsync(), JsonOptions)!;
        Console.WriteLine($"'{lease.Name}' held by '{lease.Holder}' — token {lease.Token}, expires {lease.ExpiresAtUtc:O}");
        return 0;
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static (string? Name, Dictionary<string, string> Options) ParseNameAndOptions(string[] args, string command)
    {
        if (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"Usage: locksmith {command} NAME [options]");
            return (null, new Dictionary<string, string>());
        }

        return (args[0], ParseOptions(args[1..]));
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var opts = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"Unexpected argument '{arg}'.");
                continue;
            }

            var eq = arg.IndexOf('=');
            if (eq > 0)
            {
                opts[arg[..eq]] = arg[(eq + 1)..];
            }
            else if (i + 1 < args.Length)
            {
                opts[arg] = args[++i];
            }
            else
            {
                Console.Error.WriteLine($"Option '{arg}' needs a value.");
            }
        }

        return opts;
    }

    private static double? ParseDouble(Dictionary<string, string> opts, string name, double fallback)
    {
        if (!opts.TryGetValue(name, out var raw))
        {
            return fallback;
        }

        if (!double.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            Console.Error.WriteLine($"Option '{name}' must be a number, got '{raw}'.");
            return null;
        }

        return value;
    }

    private static bool TryGetToken(Dictionary<string, string> opts, out long token)
    {
        token = 0;
        if (!opts.TryGetValue("--token", out var raw) || !long.TryParse(raw, out token))
        {
            Console.Error.WriteLine("A --token N option is required.");
            return false;
        }

        return true;
    }

    private static HttpClient CreateClient(Dictionary<string, string> opts)
    {
        var server = opts.GetValueOrDefault("--server") ?? "http://127.0.0.1:5299";
        var baseUri = new Uri(server.TrimEnd('/'));
        // Loopback never needs a proxy. Skipping it also keeps the CLI working
        // behind corporate proxies (and sandboxes) that mishandle localhost.
        var handler = new SocketsHttpHandler { UseProxy = !baseUri.IsLoopback };
        return new HttpClient(handler) { BaseAddress = baseUri };
    }

    private static string DefaultHolder() =>
        $"{Environment.MachineName}-{Environment.ProcessId}";

    private static string? ExtractError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error))
            {
                return error.GetString();
            }
        }
        catch (JsonException)
        {
            // Not JSON — fall through to the raw body.
        }

        return string.IsNullOrWhiteSpace(body) ? null : body;
    }

    private static int Fail(string message, int code)
    {
        Console.Error.WriteLine(message);
        return code;
    }
}

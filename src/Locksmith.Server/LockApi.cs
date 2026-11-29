using Locksmith.Core;

namespace Locksmith.Server;

/// <summary>
/// The API decision layer, kept free of Kestrel so it can be unit-tested
/// without opening a socket. <see cref="ServerHost"/> only maps these
/// results onto HTTP responses.
/// </summary>
public static class LockApi
{
    public sealed record AcquireRequest(string Holder, double TtlSeconds, double? WaitSeconds = null);
    public sealed record ReleaseRequest(string Holder, long Token);
    public sealed record RenewRequest(string Holder, long Token, double TtlSeconds);
    public sealed record LeaseDto(string Name, string Holder, long Token, DateTimeOffset AcquiredAtUtc, DateTimeOffset ExpiresAtUtc);
    public sealed record ErrorDto(string Error);

    /// <summary>An API outcome: an HTTP status code plus an optional JSON body.</summary>
    public sealed record Result(int StatusCode, object? Body);

    public static LeaseDto ToDto(Lease lease) => new(
        lease.Name, lease.HolderId, lease.FencingToken, lease.AcquiredAtUtc, lease.ExpiresAtUtc);

    public static Result Health(LockManager manager) => new(200, new
    {
        status = "ok",
        locks = manager.LockCount,
        timeUtc = DateTimeOffset.UtcNow
    });

    public static Result List(LockManager manager) => new(200,
        manager.ListLocks().Select(l => new LeaseDto(
            l.Name, l.HolderId, l.FencingToken, l.AcquiredAtUtc, l.ExpiresAtUtc)).ToList());

    public static Result Get(LockManager manager, string name)
    {
        var info = manager.GetStatus(name);
        return info is null
            ? new Result(404, new ErrorDto($"Lock '{name}' is not held."))
            : new Result(200, new LeaseDto(info.Name, info.HolderId, info.FencingToken,
                info.AcquiredAtUtc, info.ExpiresAtUtc));
    }

    public static async Task<Result> AcquireAsync(LockManager manager, string name, AcquireRequest req)
    {
        if (req.TtlSeconds is < 1 or > 86_400)
        {
            return new Result(400, new ErrorDto("ttlSeconds must be between 1 and 86400."));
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
            AcquireStatus.Granted => new Result(200, ToDto(result.Lease!)),
            AcquireStatus.Held => new Result(409, new
            {
                error = result.Message,
                holder = result.CurrentHolderId,
                expiresAtUtc = result.CurrentExpiresAtUtc
            }),
            AcquireStatus.TimedOut => new Result(408, null),
            _ => new Result(400, new ErrorDto(result.Message ?? "Invalid acquire request."))
        };
    }

    public static Result Release(LockManager manager, string name, ReleaseRequest req)
    {
        var result = manager.Release(name, req.Holder, req.Token);
        return result.Status switch
        {
            ReleaseStatus.Released => new Result(200, new { released = true }),
            ReleaseStatus.NotHeld => new Result(404, new ErrorDto(result.Message ?? "Not held.")),
            ReleaseStatus.WrongHolder => new Result(409, new ErrorDto(result.Message ?? "Wrong holder.")),
            ReleaseStatus.StaleToken => new Result(409, new ErrorDto(result.Message ?? "Stale token.")),
            _ => new Result(400, new ErrorDto(result.Message ?? "Invalid release request."))
        };
    }

    public static Result Renew(LockManager manager, string name, RenewRequest req)
    {
        if (req.TtlSeconds is < 1 or > 86_400)
        {
            return new Result(400, new ErrorDto("ttlSeconds must be between 1 and 86400."));
        }

        var result = manager.Renew(name, req.Holder, req.Token, TimeSpan.FromSeconds(req.TtlSeconds));
        return result.Status switch
        {
            RenewStatus.Renewed => new Result(200, ToDto(result.Lease!)),
            RenewStatus.NotHeld => new Result(404, new ErrorDto(result.Message ?? "Not held.")),
            RenewStatus.WrongHolder => new Result(409, new ErrorDto(result.Message ?? "Wrong holder.")),
            RenewStatus.StaleToken => new Result(409, new ErrorDto(result.Message ?? "Stale token.")),
            _ => new Result(400, new ErrorDto(result.Message ?? "Invalid renew request."))
        };
    }
}

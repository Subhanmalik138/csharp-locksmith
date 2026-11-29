# Locksmith

A distributed lock service in C# — fencing tokens, TTL leases, FIFO wait
queues, and crash-safe journal persistence, with an HTTP API and a CLI client.

## The problem

When several processes or machines coordinate through a shared resource — a
cron job that must run on exactly one node, a deploy that must not overlap
with itself, a file that two workers must not write at once — you need a lock
that survives crashes and stale holders. A lock file on disk does not cut it:
a crashed holder never releases it, and a slow holder can be mistaken for
dead while it is still writing.

Locksmith is a small, single-binary service that hands out named locks with
three guarantees:

1. **Fencing tokens** — every grant carries a monotonically increasing token
   per lock name. A holder that lost its lease (expiry, crash, slow network)
   holds a stale token, and any guarded operation must reject it.
2. **TTL leases** — a lock that is never renewed expires on its own, so a
   crashed holder cannot wedge the system forever.
3. **FIFO wait queue** — contenders queue in arrival order instead of
   thundering-herd retrying, so the next holder is deterministic.

## Quick start

```bash
# Start the server (default port 5299, data in ./locksmith-data)
dotnet run --project src/Locksmith.Cli -- serve

# In another shell: acquire a lock for 30 seconds
dotnet run --project src/Locksmith.Cli -- acquire nightly-backup --ttl 30
# Acquired 'nightly-backup' — token 1, holder 'mypc-1234', expires 2026-11-29T19:05:00Z

# Release it (stale tokens are rejected)
dotnet run --project src/Locksmith.Cli -- release nightly-backup --token 1
# Released 'nightly-backup'.

# Or run a command under the lock, flock-style — the lease is renewed
# automatically while the command runs, and released when it exits:
dotnet run --project src/Locksmith.Cli -- exec nightly-backup --ttl 60 -- ./backup.sh
```

## CLI reference

```
locksmith serve [--port 5299] [--data DIR] [--bind ADDR]
    Start the lock server (default http://127.0.0.1:5299).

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
```

Every command takes `--server URL` (default `http://127.0.0.1:5299`).
`--holder` defaults to `<machine>-<pid>`. Exit codes: 0 success,
1 lock conflict / not found / server unreachable, 2 usage error.

## HTTP API

| Method | Endpoint | Success | Conflict |
|---|---|---|---|
| `GET` | `/health` | `200 {"status":"ok","locks":n}` | — |
| `GET` | `/locks` | `200 [lease, …]` | — |
| `GET` | `/locks/{name}` | `200 lease` | `404` when free |
| `POST` | `/locks/{name}/acquire` | `200 lease` | `409` when held, `408` on wait timeout |
| `POST` | `/locks/{name}/release` | `200 {"released":true}` | `409` stale token / wrong holder, `404` not held |
| `POST` | `/locks/{name}/renew` | `200 lease` | `409` stale token / wrong holder, `404` not held |

Bodies:

```json
// POST /locks/nightly-backup/acquire
{ "holder": "worker-1", "ttlSeconds": 30, "waitSeconds": 10 }

// 200 — the lease. Keep the token: it is your proof of ownership.
{ "name": "nightly-backup", "holder": "worker-1", "token": 1,
  "acquiredAtUtc": "2026-11-29T19:04:30Z", "expiresAtUtc": "2026-11-29T19:05:00Z" }

// 409 — someone else holds it; the response tells you who and until when.
{ "error": "Lock 'nightly-backup' is held by 'worker-1'.",
  "holder": "worker-1", "expiresAtUtc": "2026-11-29T19:05:00Z" }
```

```bash
curl -s -X POST localhost:5299/locks/deploy/acquire \
  -H 'Content-Type: application/json' \
  -d '{"holder":"ci-42","ttlSeconds":60}'
```

## Fencing tokens — why they matter

A TTL alone is not enough. Imagine a worker that acquires a lock for 30
seconds, then gets stuck in a long GC pause. The lease expires, another
worker takes the lock, and then the first worker wakes up and writes — two
writers, one resource. The token fixes this: every grant bumps a per-name
counter, so the second worker holds token 2 while the first still carries
token 1. Any operation guarded by the lock must present its token, and the
service rejects anything that is not the current token. The stale holder's
release and renew calls fail with `409 StaleToken` instead of freeing the
new holder's lease, and the guarded resource itself can reject token 1 the
same way. Tokens never go backwards, even across restarts — the fencing
counter is part of the journaled state.

## Durability and recovery

Every grant, release, renew, and expiry is appended to `journal.jsonl` and
flushed to disk *before* the caller is told the outcome, so a granted lease
survives a crash. On startup the server replays the journal in sequence
order to rebuild the lock table, and drops any lease whose expiry passed
while it was down. Every 30 seconds (and on graceful shutdown) it writes a
`snapshot.json` of the live locks and fencing counters and truncates the
journal, so recovery stays fast as the journal grows. A torn final line
from a crash mid-write is skipped on replay; a corrupt snapshot is ignored
and recovery falls back to the full journal. Queued waiters are *not*
persisted — after a restart, waiters must retry, which is the safe default.

## Design decisions

- **One lock object, no lock-free cleverness.** All lock-table mutations
  happen under a single `lock`, with waiter continuations forced async so
  no user code ever runs while the gate is held. The critical section is
  microseconds of dictionary work; the simplicity is worth more than the
  contention it could ever cause at this scale.
- **The API layer is socket-free.** `LockApi` holds every endpoint decision
  (status codes, conflict bodies, validation) as pure functions over
  `LockManager`; `ServerHost` only maps results onto HTTP. That makes the
  whole API unit-testable without a listener, and keeps the Kestrel wiring
  thin enough to verify by inspection.
- **Journal-before-acknowledge.** A grant is not durable until its journal
  line is flushed. If the flush fails, the grant still stands in memory and
  the failure is logged loudly — refusing the lock would be worse than a
  gap in durability, and a silent gap would be worst of all.
- **Loopback skips the proxy.** The CLI never routes loopback requests
  through an HTTP proxy, so it works behind corporate proxies that
  mishandle `localhost`.
- **Names are validated, not escaped.** Lock names match
  `^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$` and holder ids contain no
  whitespace, so names are safe as URL path segments and journal keys
  without any encoding layer to get wrong.

## Project layout

```
src/Locksmith.Core/     LockManager, Lease, journal (ILeaseJournal + JSONL impl)
src/Locksmith.Server/   LockApi (decisions) + ServerHost (Kestrel wiring, lifecycle)
src/Locksmith.Cli/      `locksmith` client: serve/acquire/release/renew/exec/list/status
tests/Locksmith.Tests/  xUnit: manager, journal/recovery, and API layers
```

## Running the tests

```bash
dotnet test
```

42 test cases across 37 xUnit tests: fencing-token rules (stale release/renew rejected, tokens
monotonic per name), TTL expiry, FIFO wait order, wait timeouts, a 20-way
concurrent-acquire race (exactly one winner), journal replay and checkpoint
recovery (including leases that expired while down), and the full API layer
(status codes and bodies for every endpoint).

## Tech stack

- C# / .NET 8, no third-party dependencies in the service itself
- Kestrel minimal APIs for the HTTP layer
- xUnit for tests

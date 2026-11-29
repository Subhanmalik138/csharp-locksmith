# Locksmith

A distributed lock service in C# — fencing tokens, TTL leases, FIFO wait
queues, and crash-safe journal persistence, with an HTTP API and a CLI client.

> **Status:** under construction — the core lock manager, HTTP API, CLI, and
> tests are being built up commit by commit. See the commit history for the
> build story.

## The problem

When several processes or machines coordinate through a shared resource —
a cron job that must run on exactly one node, a deploy that must not overlap
with itself, a file that two workers must not write at once — you need a
lock that survives crashes and stale holders. A lock file on disk does not
cut it: a crashed holder never releases it, and a slow holder can be
mistaken for dead while it is still writing.

Locksmith is a small, single-binary service that hands out named locks with
three guarantees:

1. **Fencing tokens** — every grant carries a monotonically increasing token
   per lock name. A holder that lost its lease (expiry, crash, slow network)
   holds a stale token, and any guarded operation must reject it.
2. **TTL leases** — a lock that is never renewed expires on its own, so a
   crashed holder cannot wedge the system forever.
3. **FIFO wait queue** — contenders queue in arrival order instead of
   thundering-herd retrying, so the next holder is deterministic.

## Layout

- `src/Locksmith.Core/` — the lock manager, lease model, and journal store.
- `src/Locksmith.Server/` — the HTTP API (Kestrel, minimal APIs).
- `src/Locksmith.Cli/` — the `locksmith` command-line client.
- `tests/Locksmith.Tests/` — xUnit tests.

## Quick start

```bash
# Start the server (default port 5299, data in ./locksmith-data)
dotnet run --project src/Locksmith.Cli -- serve

# In another shell: acquire a lock for 30 seconds
dotnet run --project src/Locksmith.Cli -- acquire nightly-backup --ttl 30
# => token 1, expires 2026-11-29T19:05:00Z

# Release it (stale tokens are rejected)
dotnet run --project src/Locksmith.Cli -- release nightly-backup --token 1
```

Full usage, API reference, and design notes are in the README sections below
as they land.

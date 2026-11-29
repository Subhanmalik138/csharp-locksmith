using System.Text.Json;

namespace Locksmith.Core;

/// <summary>
/// JSON-lines journal on disk: one event per line in
/// <c>journal.jsonl</c>, plus an atomically replaced <c>snapshot.json</c>.
/// Each append is flushed to disk before it returns, so a granted lease is
/// durable before the caller hears about it.
/// </summary>
public sealed class JsonlLeaseJournal : ILeaseJournal
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly string _journalPath;
    private readonly string _snapshotPath;
    private readonly string _snapshotTmpPath;
    private readonly object _gate = new();
    private long _lastSeq;

    public JsonlLeaseJournal(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        Directory.CreateDirectory(dataDirectory);
        _journalPath = Path.Combine(dataDirectory, "journal.jsonl");
        _snapshotPath = Path.Combine(dataDirectory, "snapshot.json");
        _snapshotTmpPath = Path.Combine(dataDirectory, "snapshot.json.tmp");

        // Recover the sequence counter from whatever is already on disk.
        var snapshot = ReadSnapshot();
        _lastSeq = snapshot?.LastSeq ?? 0;
        foreach (var e in ReadAll())
        {
            if (e.Seq > _lastSeq)
            {
                _lastSeq = e.Seq;
            }
        }
    }

    public long LastSeq
    {
        get { lock (_gate) { return _lastSeq; } }
    }

    public JournalEvent Append(string kind, string name, string? holderId, long? token,
        DateTimeOffset? acquiredAtUtc, DateTimeOffset? expiresAtUtc)
    {
        lock (_gate)
        {
            var e = new JournalEvent(++_lastSeq, kind, name, holderId, token, acquiredAtUtc, expiresAtUtc);
            var line = JsonSerializer.Serialize(e, JsonOptions);
            // Append + flush per event: a crash must never lose a grant.
            using var stream = new FileStream(_journalPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream);
            writer.WriteLine(line);
            writer.Flush();
            stream.Flush(flushToDisk: true);
            return e;
        }
    }

    public IReadOnlyList<JournalEvent> ReadAll()
    {
        lock (_gate)
        {
            if (!File.Exists(_journalPath))
            {
                return Array.Empty<JournalEvent>();
            }

            var events = new List<JournalEvent>();
            foreach (var line in File.ReadLines(_journalPath))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var e = JsonSerializer.Deserialize<JournalEvent>(line, JsonOptions);
                    if (e is not null)
                    {
                        events.Add(e);
                    }
                }
                catch (JsonException)
                {
                    // A torn final line from a crash mid-write: skip it.
                    // Events are only ever appended, so later lines stay valid.
                }
            }

            return events;
        }
    }

    public JournalSnapshot? ReadSnapshot()
    {
        lock (_gate)
        {
            if (!File.Exists(_snapshotPath))
            {
                return null;
            }

            try
            {
                var json = File.ReadAllText(_snapshotPath);
                return JsonSerializer.Deserialize<JournalSnapshot>(json, JsonOptions);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // A corrupt snapshot is not fatal: the journal still holds
                // every event, so recovery replays from the beginning.
                return null;
            }
        }
    }

    public void Checkpoint(IReadOnlyList<Lease> liveLeases, IReadOnlyDictionary<string, long> fencingCounters)
    {
        lock (_gate)
        {
            var snapshot = new JournalSnapshot(
                _lastSeq,
                liveLeases.ToList(),
                fencingCounters.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal));

            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            File.WriteAllText(_snapshotTmpPath, json);
            File.Move(_snapshotTmpPath, _snapshotPath, overwrite: true);

            // Journal is now redundant up to _lastSeq; start a fresh one.
            // The sequence counter keeps increasing so replay stays ordered.
            using (var stream = new FileStream(_journalPath, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                stream.Flush(flushToDisk: true);
            }
        }
    }
}

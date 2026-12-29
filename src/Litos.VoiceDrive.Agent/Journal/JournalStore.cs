using System.Globalization;
using System.Runtime.InteropServices;
using Litos.VoiceDrive.Agent.Memory;
using Microsoft.Data.Sqlite;

namespace Litos.VoiceDrive.Agent.Journal;

/// <summary>What an entry is about: the personal diary, the work log, or both (docs/voice-drive-journal.md §4.1).</summary>
public static class JournalKind
{
    public const string Diary = "diary", Work = "work", Both = "both";

    /// <summary>A kind from what the model or the screen sent; anything unclear is the diary.</summary>
    public static string Of(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        Work or "work log" or "worklog" or "log" => Work,
        Both or "day" => Both,
        _ => Diary,
    };

    /// <summary>How the driver hears it named.</summary>
    public static string Spoken(string kind) => kind switch { Work => "work log", Both => "journal", _ => "diary" };

    /// <summary>Whether an entry of <paramref name="kind"/> belongs when only <paramref name="wanted"/> is asked for.</summary>
    public static bool Matches(string kind, string? wanted) => wanted is null || kind == Both || kind == wanted;
}

/// <summary>One journal entry. <see cref="Day"/> is the phone's local date when it was said.</summary>
public sealed record JournalEntry(long Id, DateOnly Day, DateTimeOffset At, string Kind, string Text, string? Journey, DateTimeOffset Updated);

/// <summary>A stretch of a drive's lines that were journaling: left out of the memory pass (§6). Both ends included; no end means to the drive's end.</summary>
public sealed record PrivateRange(long Id, string Journey, int FromSeq, int? ToSeq)
{
    public bool Covers(int seq) => seq >= FromSeq && (ToSeq is not { } to || seq <= to);
}

/// <summary>
/// The driver's journal on the phone (docs/voice-drive-journal.md §5): one SQLite database beside memory and history,
/// so it survives app updates, Android's own backup and the passphrase backup file. A full-text index for keyword
/// search and, when an embeddings key is set, an embedding per entry for search by meaning, made in the background so
/// saving never waits on the network. Deleting removes the entry for good: it's a private diary. The schema carries
/// a version (<c>user_version</c>) so a later app upgrades the file in place instead of starting a new journal.
/// Thread-safe: the drive, the screen and Litos share the one instance.
/// </summary>
public sealed class JournalStore : IDisposable
{
    public const int SchemaVersion = 1;
    public const int MaxText = 8000;

    readonly SqliteConnection _db;
    readonly IEmbedder? _embedder;
    readonly TimeProvider _clock;
    readonly bool _embedOnAdd;
    readonly object _gate = new();
    readonly SemaphoreSlim _embedding = new(1, 1);
    bool _disposed;

    public JournalStore(string path, IEmbedder? embedder = null, TimeProvider? clock = null, bool embedOnAdd = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        _embedder = embedder;
        _clock = clock ?? TimeProvider.System;
        _embedOnAdd = embedOnAdd;
        Exec("PRAGMA journal_mode = WAL;");
        Migrate();
    }

    /// <summary>Raised after any change to the entries, on the changing thread (the Journal screen refreshes).</summary>
    public event Action? Changed;

    public TimeZoneInfo Zone => _clock.LocalTimeZone;

    /// <summary>The phone's local date now.</summary>
    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), Zone).DateTime);

    /// <summary>Creates the tables for a new file, or upgrades an older one step by step. Never drops entries.</summary>
    void Migrate()
    {
        var version = Convert.ToInt32(Scalar("PRAGMA user_version"), CultureInfo.InvariantCulture);
        if (version < 1)
        {
            Exec("""
                CREATE TABLE IF NOT EXISTS entries(
                    id INTEGER PRIMARY KEY,
                    day TEXT NOT NULL,
                    at TEXT NOT NULL,
                    kind TEXT NOT NULL,
                    text TEXT NOT NULL,
                    journey TEXT,
                    updated TEXT NOT NULL,
                    embedding BLOB,
                    embedding_model TEXT);
                CREATE INDEX IF NOT EXISTS entries_day ON entries(day);
                CREATE VIRTUAL TABLE IF NOT EXISTS entries_fts USING fts5(text, content='entries', content_rowid='id', tokenize='unicode61 remove_diacritics 0');
                CREATE TRIGGER IF NOT EXISTS entries_ai AFTER INSERT ON entries BEGIN
                    INSERT INTO entries_fts(rowid, text) VALUES (new.id, new.text); END;
                CREATE TRIGGER IF NOT EXISTS entries_ad AFTER DELETE ON entries BEGIN
                    INSERT INTO entries_fts(entries_fts, rowid, text) VALUES ('delete', old.id, old.text); END;
                CREATE TRIGGER IF NOT EXISTS entries_au AFTER UPDATE OF text ON entries BEGIN
                    INSERT INTO entries_fts(entries_fts, rowid, text) VALUES ('delete', old.id, old.text);
                    INSERT INTO entries_fts(rowid, text) VALUES (new.id, new.text); END;
                CREATE TABLE IF NOT EXISTS private_turns(
                    id INTEGER PRIMARY KEY,
                    journey TEXT NOT NULL,
                    from_seq INTEGER NOT NULL,
                    to_seq INTEGER);
                CREATE INDEX IF NOT EXISTS private_turns_journey ON private_turns(journey);
                PRAGMA user_version = 1;
                """);
        }
        // Later versions: if (version < 2) { ALTER TABLE …; PRAGMA user_version = 2; }
    }

    // ---------- entries ----------

    /// <summary>Saves an entry now (or at <paramref name="at"/>); its embedding is made afterwards, in the background.</summary>
    public JournalEntry Add(string text, string? kind, string? journey = null, DateTimeOffset? at = null)
    {
        var clean = Clean(text);
        if (clean.Length == 0) throw new ArgumentException("An entry needs some text.", nameof(text));
        var when = at ?? _clock.GetUtcNow();
        JournalEntry entry;
        lock (_gate)
        {
            using var cmd = Command("INSERT INTO entries(day, at, kind, text, journey, updated) VALUES ($d, $a, $k, $t, $j, $u) RETURNING id");
            cmd.Parameters.AddWithValue("$d", DayOf(when).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$a", Stamp(when));
            cmd.Parameters.AddWithValue("$k", JournalKind.Of(kind));
            cmd.Parameters.AddWithValue("$t", clean);
            cmd.Parameters.AddWithValue("$j", (object?)journey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$u", Stamp(_clock.GetUtcNow()));
            entry = Get((long)cmd.ExecuteScalar()!)!;
        }
        AfterChange();
        return entry;
    }

    /// <summary>Changes an entry's text and, if given, its kind. Null when there is no such entry.</summary>
    public JournalEntry? Edit(long id, string? text, string? kind = null)
    {
        JournalEntry? entry;
        lock (_gate)
        {
            var current = Get(id);
            if (current is null) return null;
            var clean = text is null ? current.Text : Clean(text);
            if (clean.Length == 0) throw new ArgumentException("An entry needs some text.", nameof(text));
            using var cmd = Command(clean == current.Text
                ? "UPDATE entries SET kind = $k, updated = $u WHERE id = $id"
                : "UPDATE entries SET text = $t, kind = $k, updated = $u, embedding = NULL, embedding_model = NULL WHERE id = $id");
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$t", clean);
            cmd.Parameters.AddWithValue("$k", kind is null ? current.Kind : JournalKind.Of(kind));
            cmd.Parameters.AddWithValue("$u", Stamp(_clock.GetUtcNow()));
            cmd.ExecuteNonQuery();
            entry = Get(id);
        }
        AfterChange();
        return entry;
    }

    /// <summary>Removes an entry for good, from the search index too.</summary>
    public bool Delete(long id)
    {
        bool gone;
        lock (_gate)
        {
            using var cmd = Command("DELETE FROM entries WHERE id = $id");
            cmd.Parameters.AddWithValue("$id", id);
            gone = cmd.ExecuteNonQuery() > 0;
        }
        if (gone) Changed?.Invoke();
        return gone;
    }

    public JournalEntry? Get(long id)
    {
        lock (_gate)
        {
            using var cmd = Command($"SELECT {Columns} FROM entries WHERE id = $id");
            cmd.Parameters.AddWithValue("$id", id);
            return Read(cmd).FirstOrDefault();
        }
    }

    /// <summary>The most recent entry said in <paramref name="journey"/>, for "change / delete that last entry".</summary>
    public JournalEntry? LastIn(string journey)
    {
        lock (_gate)
        {
            using var cmd = Command($"SELECT {Columns} FROM entries WHERE journey = $j ORDER BY at DESC, id DESC LIMIT 1");
            cmd.Parameters.AddWithValue("$j", journey);
            return Read(cmd).FirstOrDefault();
        }
    }

    /// <summary>The entries from <paramref name="from"/> to <paramref name="to"/> (both included), oldest first.</summary>
    public IReadOnlyList<JournalEntry> Between(DateOnly from, DateOnly to, string? kind = null, int limit = 500)
    {
        lock (_gate)
        {
            using var cmd = Command($"SELECT {Columns} FROM entries WHERE day >= $f AND day <= $t ORDER BY at, id LIMIT $l");
            cmd.Parameters.AddWithValue("$f", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$t", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$l", Math.Clamp(limit, 1, 5000));
            return [.. Read(cmd).Where(e => JournalKind.Matches(e.Kind, kind))];
        }
    }

    /// <summary>The newest entries first, for the Journal screen.</summary>
    public IReadOnlyList<JournalEntry> Recent(int limit = 300)
    {
        lock (_gate)
        {
            using var cmd = Command($"SELECT {Columns} FROM entries ORDER BY at DESC, id DESC LIMIT $l");
            cmd.Parameters.AddWithValue("$l", Math.Clamp(limit, 1, 5000));
            return Read(cmd);
        }
    }

    public int Count()
    {
        lock (_gate) return Convert.ToInt32(Scalar("SELECT COUNT(*) FROM entries"), CultureInfo.InvariantCulture);
    }

    /// <summary>Entries containing any of the words (keywords only, on the phone, no network), best first.</summary>
    public IReadOnlyList<JournalEntry> Find(string words, int limit = 10, string? kind = null)
    {
        if (MemoryStore.FtsQuery(words) is not { } match) return [];
        lock (_gate)
            return [.. KeywordIds(match, null, null).Select(Get).OfType<JournalEntry>().Where(e => JournalKind.Matches(e.Kind, kind)).Take(Math.Clamp(limit, 1, 100))];
    }

    /// <summary>Below this cosine similarity an entry isn't counted as related.</summary>
    public double MinSimilarity { get; init; } = 0.45;

    /// <summary>
    /// Keyword matches and, with embeddings, matches by meaning, merged by rank, within the dates and kind given; the
    /// best <paramref name="limit"/> come back in date order. With no query, simply the entries in the range.
    /// </summary>
    public async Task<IReadOnlyList<JournalEntry>> SearchAsync(string? query, DateOnly? from = null, DateOnly? to = null, string? kind = null, int limit = 20, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        if (string.IsNullOrWhiteSpace(query))
        {
            var all = Between(from ?? DateOnly.MinValue, to ?? DateOnly.MaxValue, kind, 5000);
            return [.. all.Skip(Math.Max(0, all.Count - limit))]; // the latest, when the range holds more
        }
        var vector = await EmbedAsync(query, ct);
        lock (_gate)
        {
            var scores = new Dictionary<long, double>();
            void Rank(IEnumerable<long> ids)
            {
                var rank = 0;
                foreach (var id in ids) scores[id] = scores.GetValueOrDefault(id) + 1.0 / (60 + ++rank);
            }
            if (MemoryStore.FtsQuery(query) is { } match) Rank(KeywordIds(match, from, to));
            if (vector is not null)
            {
                using var cmd = Command("SELECT id, embedding FROM entries WHERE embedding IS NOT NULL AND embedding_model = $m AND day >= $f AND day <= $t");
                cmd.Parameters.AddWithValue("$m", _embedder!.Model);
                AddRange(cmd, from, to);
                var near = new List<(long Id, double Score)>();
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read())
                    {
                        var other = Floats((byte[])reader[1]);
                        if (other.Length == vector.Length) near.Add((reader.GetInt64(0), Cosine(vector, other)));
                    }
                Rank(near.Where(n => n.Score >= MinSimilarity).OrderByDescending(n => n.Score).Take(100).Select(n => n.Id));
            }
            return [.. scores.OrderByDescending(s => s.Value).Select(s => Get(s.Key)).OfType<JournalEntry>()
                .Where(e => JournalKind.Matches(e.Kind, kind)).Take(limit).OrderBy(e => e.At).ThenBy(e => e.Id)];
        }
    }

    List<long> KeywordIds(string match, DateOnly? from, DateOnly? to)
    {
        using var cmd = Command("SELECT e.id FROM entries_fts f JOIN entries e ON e.id = f.rowid WHERE entries_fts MATCH $q AND e.day >= $f AND e.day <= $t ORDER BY bm25(entries_fts) LIMIT 100");
        cmd.Parameters.AddWithValue("$q", match);
        AddRange(cmd, from, to);
        var ids = new List<long>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    static void AddRange(SqliteCommand cmd, DateOnly? from, DateOnly? to)
    {
        cmd.Parameters.AddWithValue("$f", (from ?? DateOnly.MinValue).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$t", (to ?? DateOnly.MaxValue).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    // ---------- embeddings ----------

    /// <summary>
    /// Makes the embeddings entries are missing (new, edited, or made by another embedding model). Stops at the first
    /// one that can't be made (no key, no signal): the next call carries on. Answers how many it made.
    /// </summary>
    public async Task<int> EmbedMissingAsync(CancellationToken ct = default)
    {
        if (_embedder is null) return 0;
        await _embedding.WaitAsync(ct);
        try
        {
            var made = 0;
            while (!ct.IsCancellationRequested && !_disposed)
            {
                var model = _embedder.Model;
                List<(long Id, string Text)> todo = [];
                lock (_gate)
                {
                    if (_disposed) break;
                    using var cmd = Command("SELECT id, text FROM entries WHERE embedding IS NULL OR embedding_model IS NOT $m ORDER BY id LIMIT 20");
                    cmd.Parameters.AddWithValue("$m", model);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read()) todo.Add((reader.GetInt64(0), reader.GetString(1)));
                }
                if (todo.Count == 0) break;
                foreach (var (id, text) in todo)
                {
                    var vector = await EmbedAsync(text, ct);
                    if (vector is null) return made;
                    lock (_gate)
                    {
                        if (_disposed) return made;
                        using var cmd = Command("UPDATE entries SET embedding = $e, embedding_model = $m WHERE id = $id AND text = $t");
                        cmd.Parameters.AddWithValue("$id", id);
                        cmd.Parameters.AddWithValue("$t", text); // edited meanwhile: left for the next round
                        cmd.Parameters.AddWithValue("$e", Bytes(vector));
                        cmd.Parameters.AddWithValue("$m", model);
                        if (cmd.ExecuteNonQuery() > 0) made++;
                    }
                }
            }
            return made;
        }
        finally { _embedding.Release(); }
    }

    void AfterChange()
    {
        Changed?.Invoke();
        if (_embedOnAdd && _embedder is not null)
            _ = Task.Run(async () =>
            {
                try { await EmbedMissingAsync(); }
                catch (Exception ex) when (ex is ObjectDisposedException or SqliteException or InvalidOperationException) { } // closed meanwhile: the next start fills it in
            });
    }

    async Task<float[]?> EmbedAsync(string text, CancellationToken ct)
    {
        if (_embedder is null) return null;
        try
        {
            return await _embedder.EmbedAsync(text, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null; // no signal, or the key ran out: keyword search still works
        }
    }

    // ---------- private ranges (§6) ----------

    /// <summary>Marks lines of a drive as journaling, from <paramref name="fromSeq"/>; no end leaves it open until <see cref="ClosePrivate"/>.</summary>
    public long MarkPrivate(string journey, int fromSeq, int? toSeq)
    {
        lock (_gate)
        {
            using var cmd = Command("INSERT INTO private_turns(journey, from_seq, to_seq) VALUES ($j, $f, $t) RETURNING id");
            cmd.Parameters.AddWithValue("$j", journey);
            cmd.Parameters.AddWithValue("$f", Math.Max(0, fromSeq));
            cmd.Parameters.AddWithValue("$t", (object?)toSeq ?? DBNull.Value);
            return (long)cmd.ExecuteScalar()!;
        }
    }

    public void ClosePrivate(long id, int toSeq)
    {
        lock (_gate)
        {
            using var cmd = Command("UPDATE private_turns SET to_seq = max(from_seq, $t) WHERE id = $id");
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$t", toSeq);
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<PrivateRange> PrivateRanges(string journey)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT id, journey, from_seq, to_seq FROM private_turns WHERE journey = $j ORDER BY from_seq");
            cmd.Parameters.AddWithValue("$j", journey);
            var ranges = new List<PrivateRange>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                ranges.Add(new PrivateRange(reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2), reader.IsDBNull(3) ? null : reader.GetInt32(3)));
            return ranges;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _db.Dispose();
        }
    }

    // ---------- helpers ----------

    const string Columns = "id, day, at, kind, text, journey, updated";

    DateOnly DayOf(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, Zone).DateTime);

    static List<JournalEntry> Read(SqliteCommand cmd)
    {
        var entries = new List<JournalEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            entries.Add(new JournalEntry(reader.GetInt64(0),
                DateOnly.ParseExact(reader.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture)));
        return entries;
    }

    SqliteCommand Command(string sql)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        return cmd;
    }

    void Exec(string sql)
    {
        using var cmd = Command(sql);
        cmd.ExecuteNonQuery();
    }

    object? Scalar(string sql)
    {
        using var cmd = Command(sql);
        return cmd.ExecuteScalar();
    }

    static string Clean(string text)
    {
        var clean = (text ?? "").Trim();
        return clean.Length <= MaxText ? clean : clean[..MaxText];
    }

    static string Stamp(DateTimeOffset at) => at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    static byte[] Bytes(float[] vector) => MemoryMarshal.AsBytes(vector.AsSpan()).ToArray();

    static float[] Floats(byte[] bytes) => MemoryMarshal.Cast<byte, float>(bytes).ToArray();

    static double Cosine(float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        return na == 0 || nb == 0 ? 0 : dot / Math.Sqrt(na * nb);
    }
}

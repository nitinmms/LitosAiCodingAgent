using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace Litos.VoiceDrive.Agent.Memory;

/// <summary>One saved memory. <see cref="Tags"/> are comma-free words.</summary>
public sealed record MemoryItem(long Id, string Content, IReadOnlyList<string> Tags, DateTimeOffset Created, DateTimeOffset Updated);

/// <summary>
/// Litos's long-term memory on the phone (docs/ReadMe_VoiceDrive_PhoneFirst.md §4.4): one SQLite database with a
/// full-text index for keyword search, and an embedding per memory, when an embeddings API is available, for search by
/// meaning. Search merges both, so names and exact words are never missed and paraphrases are still found. Deleting
/// stamps <c>deleted_at</c> rather than removing the row, as the PC's memory does.
/// </summary>
public sealed class MemoryStore : IDisposable
{
    public const int MaxContent = 4000;

    readonly SqliteConnection _db;
    readonly IEmbedder? _embedder;
    readonly TimeProvider _clock;
    readonly SemaphoreSlim _gate = new(1, 1);

    public MemoryStore(string path, IEmbedder? embedder = null, TimeProvider? clock = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        _embedder = embedder;
        _clock = clock ?? TimeProvider.System;
        Exec("""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS memories(
                id INTEGER PRIMARY KEY,
                content TEXT NOT NULL,
                tags TEXT NOT NULL DEFAULT '',
                created TEXT NOT NULL,
                updated TEXT NOT NULL,
                deleted_at TEXT,
                embedding BLOB,
                embedding_model TEXT);
            CREATE VIRTUAL TABLE IF NOT EXISTS memories_fts USING fts5(content, tags, content='memories', content_rowid='id', tokenize='unicode61 remove_diacritics 0');
            CREATE TRIGGER IF NOT EXISTS memories_ai AFTER INSERT ON memories BEGIN
                INSERT INTO memories_fts(rowid, content, tags) VALUES (new.id, new.content, new.tags); END;
            CREATE TRIGGER IF NOT EXISTS memories_ad AFTER DELETE ON memories BEGIN
                INSERT INTO memories_fts(memories_fts, rowid, content, tags) VALUES ('delete', old.id, old.content, old.tags); END;
            CREATE TRIGGER IF NOT EXISTS memories_au AFTER UPDATE OF content, tags ON memories BEGIN
                INSERT INTO memories_fts(memories_fts, rowid, content, tags) VALUES ('delete', old.id, old.content, old.tags);
                INSERT INTO memories_fts(rowid, content, tags) VALUES (new.id, new.content, new.tags); END;
            """);
    }

    /// <summary>Whether search by meaning is on (an embeddings API key), not only keywords.</summary>
    public bool SearchesByMeaning => _embedder is not null;

    public async Task<MemoryItem> StoreAsync(string content, IReadOnlyList<string> tags, CancellationToken ct = default)
    {
        content = Clean(content);
        var vector = await EmbedAsync(content, ct);
        var now = Stamp(_clock.GetUtcNow());
        await _gate.WaitAsync(ct);
        try
        {
            using var cmd = Command("INSERT INTO memories(content, tags, created, updated, embedding, embedding_model) VALUES ($c, $t, $n, $n, $e, $m) RETURNING id");
            cmd.Parameters.AddWithValue("$c", content);
            cmd.Parameters.AddWithValue("$t", JoinTags(tags));
            cmd.Parameters.AddWithValue("$n", now);
            cmd.Parameters.AddWithValue("$e", vector is null ? DBNull.Value : Bytes(vector));
            cmd.Parameters.AddWithValue("$m", vector is null ? DBNull.Value : _embedder!.Model);
            var id = (long)cmd.ExecuteScalar()!;
            return Get(id)!;
        }
        finally { _gate.Release(); }
    }

    public async Task<MemoryItem?> UpdateAsync(long id, string? content, IReadOnlyList<string>? tags, CancellationToken ct = default)
    {
        var current = await GetAsync(id, ct);
        if (current is null) return null;
        var text = content is null ? current.Content : Clean(content);
        var vector = content is null ? null : await EmbedAsync(text, ct);
        await _gate.WaitAsync(ct);
        try
        {
            using var cmd = Command(content is null
                ? "UPDATE memories SET tags = $t, updated = $n WHERE id = $id AND deleted_at IS NULL"
                : "UPDATE memories SET content = $c, tags = $t, updated = $n, embedding = $e, embedding_model = $m WHERE id = $id AND deleted_at IS NULL");
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$c", text);
            cmd.Parameters.AddWithValue("$t", JoinTags(tags ?? current.Tags));
            cmd.Parameters.AddWithValue("$n", Stamp(_clock.GetUtcNow()));
            cmd.Parameters.AddWithValue("$e", vector is null ? DBNull.Value : Bytes(vector));
            cmd.Parameters.AddWithValue("$m", vector is null ? DBNull.Value : _embedder!.Model);
            cmd.ExecuteNonQuery();
            return Get(id);
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var cmd = Command("UPDATE memories SET deleted_at = $n WHERE id = $id AND deleted_at IS NULL");
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$n", Stamp(_clock.GetUtcNow()));
            return cmd.ExecuteNonQuery() > 0;
        }
        finally { _gate.Release(); }
    }

    public async Task<MemoryItem?> GetAsync(long id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { return Get(id); }
        finally { _gate.Release(); }
    }

    /// <summary>Newest first; with <paramref name="tag"/>, only memories carrying it.</summary>
    public async Task<IReadOnlyList<MemoryItem>> ListAsync(int limit, string? tag = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var cmd = Command("SELECT id, content, tags, created, updated FROM memories WHERE deleted_at IS NULL"
                + (tag is null ? "" : " AND (',' || tags || ',') LIKE $tag") + " ORDER BY updated DESC, id DESC LIMIT $limit");
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
            if (tag is not null) cmd.Parameters.AddWithValue("$tag", "%," + Tag(tag) + ",%");
            return Read(cmd);
        }
        finally { _gate.Release(); }
    }

    public async Task<int> CountAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var cmd = Command("SELECT COUNT(*) FROM memories WHERE deleted_at IS NULL");
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Keyword matches and, when embeddings are on, matches by meaning, merged by rank (reciprocal rank fusion), best
    /// first.
    /// </summary>
    public async Task<IReadOnlyList<MemoryItem>> SearchAsync(string query, int limit = 8, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 50);
        var vector = await EmbedAsync(query, ct);
        await _gate.WaitAsync(ct);
        try
        {
            var scores = new Dictionary<long, double>();
            void Rank(IEnumerable<long> ids)
            {
                var rank = 0;
                foreach (var id in ids) scores[id] = scores.GetValueOrDefault(id) + 1.0 / (60 + ++rank);
            }

            if (FtsQuery(query) is { } match)
            {
                using var cmd = Command("SELECT m.id FROM memories_fts f JOIN memories m ON m.id = f.rowid WHERE memories_fts MATCH $q AND m.deleted_at IS NULL ORDER BY bm25(memories_fts) LIMIT 50");
                cmd.Parameters.AddWithValue("$q", match);
                var ids = new List<long>();
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read()) ids.Add(reader.GetInt64(0));
                Rank(ids);
            }
            if (vector is not null)
            {
                using var cmd = Command("SELECT id, embedding FROM memories WHERE deleted_at IS NULL AND embedding IS NOT NULL AND embedding_model = $m");
                cmd.Parameters.AddWithValue("$m", _embedder!.Model);
                var near = new List<(long Id, double Score)>();
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read())
                    {
                        var other = Floats((byte[])reader[1]);
                        if (other.Length == vector.Length) near.Add((reader.GetInt64(0), Cosine(vector, other)));
                    }
                // Only those reasonably close, so a search with no real answer doesn't return the whole memory.
                Rank(near.Where(n => n.Score >= MinSimilarity).OrderByDescending(n => n.Score).Take(50).Select(n => n.Id));
            }
            return [.. scores.OrderByDescending(s => s.Value).Take(limit).Select(s => Get(s.Key)).OfType<MemoryItem>()];
        }
        finally { _gate.Release(); }
    }

    /// <summary>Below this cosine similarity a memory isn't counted as related.</summary>
    public double MinSimilarity { get; init; } = 0.45;

    /// <summary>All memories, for Export and the backup file.</summary>
    public async Task<IReadOnlyList<MemoryItem>> AllAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var cmd = Command("SELECT id, content, tags, created, updated FROM memories WHERE deleted_at IS NULL ORDER BY id");
            return Read(cmd);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Puts back memories from a backup file, keeping their dates; embeddings are made again.</summary>
    public async Task<int> RestoreAsync(IEnumerable<MemoryItem> items, CancellationToken ct = default)
    {
        var count = 0;
        foreach (var item in items)
        {
            var vector = await EmbedAsync(item.Content, ct);
            await _gate.WaitAsync(ct);
            try
            {
                using var cmd = Command("INSERT INTO memories(content, tags, created, updated, embedding, embedding_model) VALUES ($c, $t, $cr, $u, $e, $m)");
                cmd.Parameters.AddWithValue("$c", Clean(item.Content));
                cmd.Parameters.AddWithValue("$t", JoinTags(item.Tags));
                cmd.Parameters.AddWithValue("$cr", Stamp(item.Created));
                cmd.Parameters.AddWithValue("$u", Stamp(item.Updated));
                cmd.Parameters.AddWithValue("$e", vector is null ? DBNull.Value : Bytes(vector));
                cmd.Parameters.AddWithValue("$m", vector is null ? DBNull.Value : _embedder!.Model);
                cmd.ExecuteNonQuery();
                count++;
            }
            finally { _gate.Release(); }
        }
        return count;
    }

    public void Dispose()
    {
        _db.Dispose();
        _gate.Dispose();
    }

    // ---------- helpers ----------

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

    /// <summary>The words of a query as an FTS5 expression: each quoted, any of them; null when there are none.</summary>
    internal static string? FtsQuery(string query)
    {
        var words = System.Text.RegularExpressions.Regex.Matches(query, @"[\p{L}\p{M}\p{N}]+").Select(m => m.Value).Where(w => w.Length > 1 || !char.IsAscii(w[0])).Distinct().Take(20).ToList();
        return words.Count == 0 ? null : string.Join(" OR ", words.Select(w => "\"" + w.Replace("\"", "") + "\""));
    }

    MemoryItem? Get(long id)
    {
        using var cmd = Command("SELECT id, content, tags, created, updated FROM memories WHERE id = $id AND deleted_at IS NULL");
        cmd.Parameters.AddWithValue("$id", id);
        return Read(cmd).FirstOrDefault();
    }

    static List<MemoryItem> Read(SqliteCommand cmd)
    {
        var items = new List<MemoryItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            items.Add(new MemoryItem(reader.GetInt64(0), reader.GetString(1), SplitTags(reader.GetString(2)),
                DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture), DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture)));
        return items;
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

    static string Clean(string content)
    {
        var text = content.Trim();
        return text.Length <= MaxContent ? text : text[..MaxContent];
    }

    static string Tag(string tag) => tag.Trim().ToLowerInvariant().Replace(",", " ");

    static string JoinTags(IEnumerable<string> tags) => string.Join(",", tags.Select(Tag).Where(t => t.Length > 0).Distinct());

    static IReadOnlyList<string> SplitTags(string tags) => tags.Split(',', StringSplitOptions.RemoveEmptyEntries);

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

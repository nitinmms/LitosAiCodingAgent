using System.Globalization;
using Litos.VoiceDrive.Contracts;
using Microsoft.Data.Sqlite;

namespace Litos.VoiceDrive.Agent.History;

/// <summary>A drive's conversation, as conversation_history lists it.</summary>
public sealed record JourneySummary(string JourneyId, DateTimeOffset Started, DateTimeOffset Ended, int Lines, string FirstWords);

/// <summary>
/// The drives' conversations, saved on the phone (§4.4, replacing the PC's S2sHistoryIngest): every line said, by
/// journey and number, so a line saved twice (a checkpoint repeated) is one line. Readers (asks, the memory pass)
/// keep their own place in each journey, so each line is passed on once.
/// </summary>
public sealed class HistoryStore : IDisposable
{
    readonly SqliteConnection _db;
    readonly object _gate = new();

    public HistoryStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Exec("""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS lines(journey TEXT NOT NULL, seq INTEGER NOT NULL, at TEXT NOT NULL, role TEXT NOT NULL, text TEXT NOT NULL, PRIMARY KEY(journey, seq));
            CREATE INDEX IF NOT EXISTS lines_at ON lines(at);
            CREATE TABLE IF NOT EXISTS marks(reader TEXT NOT NULL, journey TEXT NOT NULL, through INTEGER NOT NULL, PRIMARY KEY(reader, journey));
            """);
    }

    /// <summary>Saves lines; one already saved (same journey and number) is replaced, so a transcript filled in later wins.</summary>
    public void Save(string journeyId, IEnumerable<VoiceTurnLine> lines)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line.Text)) continue;
                using var cmd = Command("INSERT OR REPLACE INTO lines(journey, seq, at, role, text) VALUES ($j, $s, $a, $r, $t)");
                cmd.Transaction = tx;
                cmd.Parameters.AddWithValue("$j", journeyId);
                cmd.Parameters.AddWithValue("$s", line.Seq);
                cmd.Parameters.AddWithValue("$a", line.At.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$r", line.Role);
                cmd.Parameters.AddWithValue("$t", line.Text.Trim());
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>A journey's lines in order, from <paramref name="afterSeq"/> on.</summary>
    public IReadOnlyList<VoiceTurnLine> Lines(string journeyId, int afterSeq = -1)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT seq, role, text, at FROM lines WHERE journey = $j AND seq > $s ORDER BY seq");
            cmd.Parameters.AddWithValue("$j", journeyId);
            cmd.Parameters.AddWithValue("$s", afterSeq);
            return ReadLines(cmd);
        }
    }

    /// <summary>The lines <paramref name="reader"/> hasn't had yet; <see cref="Mark"/> records that it has.</summary>
    public IReadOnlyList<VoiceTurnLine> Unread(string reader, string journeyId) => Lines(journeyId, Through(reader, journeyId));

    public int Through(string reader, string journeyId)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT through FROM marks WHERE reader = $r AND journey = $j");
            cmd.Parameters.AddWithValue("$r", reader);
            cmd.Parameters.AddWithValue("$j", journeyId);
            return cmd.ExecuteScalar() is long through ? (int)through : -1;
        }
    }

    public void Mark(string reader, string journeyId, int throughSeq)
    {
        lock (_gate)
        {
            using var cmd = Command("INSERT INTO marks(reader, journey, through) VALUES ($r, $j, $t) ON CONFLICT(reader, journey) DO UPDATE SET through = MAX(through, $t)");
            cmd.Parameters.AddWithValue("$r", reader);
            cmd.Parameters.AddWithValue("$j", journeyId);
            cmd.Parameters.AddWithValue("$t", throughSeq);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>The journeys with something the memory pass hasn't been through (a pass that couldn't run before the app stopped).</summary>
    public IReadOnlyList<string> JourneysUnreadBy(string reader)
    {
        lock (_gate)
        {
            using var cmd = Command("SELECT l.journey FROM lines l LEFT JOIN marks m ON m.reader = $r AND m.journey = l.journey GROUP BY l.journey HAVING MAX(l.seq) > COALESCE(MAX(m.through), -1) ORDER BY MAX(l.at)");
            cmd.Parameters.AddWithValue("$r", reader);
            var journeys = new List<string>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) journeys.Add(r.GetString(0));
            return journeys;
        }
    }

    /// <summary>The newest journeys first.</summary>
    public IReadOnlyList<JourneySummary> Journeys(int limit = 20, DateTimeOffset? from = null, DateTimeOffset? to = null)
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT journey, MIN(at), MAX(at), COUNT(*),
                       (SELECT text FROM lines f WHERE f.journey = l.journey ORDER BY seq LIMIT 1)
                FROM lines l GROUP BY journey
                HAVING ($from IS NULL OR MAX(at) >= $from) AND ($to IS NULL OR MIN(at) < $to)
                ORDER BY MAX(at) DESC LIMIT $limit
                """);
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));
            cmd.Parameters.AddWithValue("$from", from is { } f ? f.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
            cmd.Parameters.AddWithValue("$to", to is { } t ? t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
            var list = new List<JourneySummary>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var first = r.GetString(4);
                list.Add(new JourneySummary(r.GetString(0), Parse(r.GetString(1)), Parse(r.GetString(2)), r.GetInt32(3), first.Length <= 80 ? first : first[..80] + "…"));
            }
            return list;
        }
    }

    /// <summary>Lines containing all of <paramref name="words"/>, newest first.</summary>
    public IReadOnlyList<(string JourneyId, VoiceTurnLine Line)> Search(string words, int limit = 30)
    {
        var terms = words.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(6).ToList();
        if (terms.Count == 0) return [];
        lock (_gate)
        {
            using var cmd = Command("SELECT journey, seq, role, text, at FROM lines WHERE "
                + string.Join(" AND ", terms.Select((_, i) => $"text LIKE $w{i}")) + " ORDER BY at DESC LIMIT $limit");
            for (var i = 0; i < terms.Count; i++) cmd.Parameters.AddWithValue($"$w{i}", "%" + terms[i].Replace("%", "").Replace("_", "") + "%");
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));
            var found = new List<(string, VoiceTurnLine)>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) found.Add((r.GetString(0), new VoiceTurnLine(r.GetInt32(1), r.GetString(2), r.GetString(3), Parse(r.GetString(4)))));
            return found;
        }
    }

    /// <summary>Drops journeys whose last line is older than <paramref name="before"/>.</summary>
    public int Forget(DateTimeOffset before)
    {
        lock (_gate)
        {
            using var cmd = Command("DELETE FROM lines WHERE journey IN (SELECT journey FROM lines GROUP BY journey HAVING MAX(at) < $b)");
            cmd.Parameters.AddWithValue("$b", before.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            return cmd.ExecuteNonQuery();
        }
    }

    public void Dispose() => _db.Dispose();

    static List<VoiceTurnLine> ReadLines(SqliteCommand cmd)
    {
        var lines = new List<VoiceTurnLine>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) lines.Add(new VoiceTurnLine(r.GetInt32(0), r.GetString(1), r.GetString(2), Parse(r.GetString(3))));
        return lines;
    }

    static DateTimeOffset Parse(string at) => DateTimeOffset.Parse(at, CultureInfo.InvariantCulture);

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
}

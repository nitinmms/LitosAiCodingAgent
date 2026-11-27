using Litos.Gui.Buzzies.Routines;
using Microsoft.Data.Sqlite;

namespace Litos.Gui.Tests.Buzzies;

/// <summary>
/// The v3 migration (design §3 BuzzyDb v3): an existing v2 database gains the watched-folder
/// columns and the processed-inputs table without losing its routines, and a processed file is
/// remembered once per routine and never twice.
/// </summary>
public sealed class BuzzyDbV3Tests : IDisposable
{
    private static readonly DateTimeOffset Now = Routines.Monday9;
    private readonly TempDir _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string DatabasePath => Path.Combine(_temp.Path, "buzzies.db");

    /// <summary>A real v2 database, built the way v2 built it, with one routine in it.</summary>
    private string CreateVersion2Database()
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        void Run(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        Run("""
            CREATE TABLE routines (
                id TEXT PRIMARY KEY, buzzy_id TEXT NOT NULL, name TEXT NOT NULL, prompt TEXT NOT NULL,
                trigger TEXT NOT NULL, time_of_day TEXT, day_of_week INTEGER, interval_minutes INTEGER,
                time_zone TEXT NOT NULL, enabled INTEGER NOT NULL, max_minutes INTEGER NOT NULL,
                max_tokens INTEGER NOT NULL, missed_runs TEXT NOT NULL, created_at TEXT NOT NULL,
                last_scheduled_at TEXT, skill_name TEXT, skill_version INTEGER);
            CREATE TABLE routine_runs (
                id TEXT PRIMARY KEY, routine_id TEXT NOT NULL, buzzy_id TEXT NOT NULL, occurrence_key TEXT NOT NULL,
                trigger TEXT NOT NULL, status TEXT NOT NULL, queued_at TEXT NOT NULL, started_at TEXT, finished_at TEXT,
                session_id TEXT, summary TEXT, error TEXT, input_tokens INTEGER NOT NULL DEFAULT 0,
                output_tokens INTEGER NOT NULL DEFAULT 0, outputs TEXT NOT NULL DEFAULT '[]',
                UNIQUE (routine_id, occurrence_key));
            INSERT INTO routines VALUES ('old-1', 'scout', 'Morning', 'Do it.', 'Daily', '09:00', NULL, NULL,
                'UTC', 1, 10, 100000, 'Skip', '2026-11-20T09:00:00.0000000Z', NULL, NULL, NULL);
            PRAGMA user_version = 2;
            """);
        return DatabasePath;
    }

    [Fact]
    public void AnExistingVersion2Database_IsUpgraded_AndItsRoutinesKeepTheirDefaults()
    {
        var db = new BuzzyDb(CreateVersion2Database());

        var routine = Assert.Single(db.ListRoutines());

        Assert.Equal("Morning", routine.Name);
        Assert.Null(routine.InputFolder);
        Assert.Null(routine.InputPattern);
        Assert.True(routine.OnlyUnprocessed);
        Assert.False(routine.UsesInputFolder);
    }

    [Fact]
    public void TheUpgrade_ReachesVersion3_AndCreatesTheProcessedInputsTable()
    {
        _ = new BuzzyDb(CreateVersion2Database());

        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var version = connection.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        Assert.Equal(3L, Convert.ToInt64(version.ExecuteScalar()));

        using var table = connection.CreateCommand();
        table.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name = 'routine_processed_inputs';";
        Assert.Equal("routine_processed_inputs", table.ExecuteScalar() as string);
    }

    [Fact]
    public void TheNewFields_RoundTrip()
    {
        var db = new BuzzyDb(DatabasePath);
        var routine = Routines.Manual("scout", Now) with
        {
            InputFolder = Path.Combine(_temp.Path, "inbox"),
            InputPattern = "Sales *.xlsx",
            OnlyUnprocessed = false,
        };

        db.SaveRoutine(routine);

        var saved = db.GetRoutine(routine.Id)!;
        Assert.Equal(routine.InputFolder, saved.InputFolder);
        Assert.Equal("Sales *.xlsx", saved.InputPattern);
        Assert.False(saved.OnlyUnprocessed);
        Assert.True(saved.UsesInputFolder);
        Assert.Equal(routine.InputFolder, saved.Input.Folder);
    }

    [Fact]
    public void OnlyUnprocessed_DefaultsToTrue_WhenNeverSet()
    {
        var db = new BuzzyDb(DatabasePath);
        var routine = Routines.Manual("scout", Now);
        db.SaveRoutine(routine);

        Assert.True(db.GetRoutine(routine.Id)!.OnlyUnprocessed);
    }

    [Fact]
    public void MarkProcessed_IsIdempotent()
    {
        var db = new BuzzyDb(DatabasePath);
        var routine = Routines.Manual("scout", Now);
        db.SaveRoutine(routine);

        Assert.False(db.IsProcessed(routine.Id, "abc"));
        db.MarkProcessed(routine.Id, "abc", "/in/a.xlsx", "run-1", Now);
        db.MarkProcessed(routine.Id, "abc", "/in/a.xlsx", "run-2", Now.AddHours(1));

        Assert.True(db.IsProcessed(routine.Id, "abc"));
        Assert.False(db.IsProcessed(routine.Id, "other"));
    }

    [Fact]
    public void AProcessedFile_IsPerRoutine()
    {
        var db = new BuzzyDb(DatabasePath);
        var one = Routines.Manual("scout", Now);
        var two = Routines.Manual("scout", Now);
        db.SaveRoutine(one);
        db.SaveRoutine(two);

        db.MarkProcessed(one.Id, "abc", "/in/a.xlsx", null, Now);

        Assert.True(db.IsProcessed(one.Id, "abc"));
        Assert.False(db.IsProcessed(two.Id, "abc"));
    }

    [Fact]
    public void ClearProcessed_MakesTheFilesAvailableAgain()
    {
        var db = new BuzzyDb(DatabasePath);
        var routine = Routines.Manual("scout", Now);
        db.SaveRoutine(routine);
        db.MarkProcessed(routine.Id, "abc", "/in/a.xlsx", null, Now);

        db.ClearProcessed(routine.Id);

        Assert.False(db.IsProcessed(routine.Id, "abc"));
    }

    [Fact]
    public void DeletingARoutine_ClearsItsProcessedRows_AndLeavesOtherRoutinesAlone()
    {
        var db = new BuzzyDb(DatabasePath);
        var kept = Routines.Manual("scout", Now);
        var deleted = Routines.Manual("scout", Now);
        db.SaveRoutine(kept);
        db.SaveRoutine(deleted);
        db.MarkProcessed(kept.Id, "keep", "/in/k.xlsx", null, Now);
        db.MarkProcessed(deleted.Id, "gone", "/in/g.xlsx", null, Now);

        db.DeleteRoutine(deleted.Id);

        Assert.False(db.IsProcessed(deleted.Id, "gone"));
        Assert.True(db.IsProcessed(kept.Id, "keep"));
    }

    [Fact]
    public void DeletingABuzzy_ClearsItsProcessedRows()
    {
        var db = new BuzzyDb(DatabasePath);
        var routine = Routines.Manual("scout", Now);
        db.SaveRoutine(routine);
        db.MarkProcessed(routine.Id, "abc", "/in/a.xlsx", null, Now);

        db.DeleteForBuzzy("scout");

        // Read straight from the table: IsProcessed would answer for a routine that no longer exists.
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM routine_processed_inputs;";
        Assert.Equal(0L, Convert.ToInt64(command.ExecuteScalar()));
    }
}

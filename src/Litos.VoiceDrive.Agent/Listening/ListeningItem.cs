using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Litos.VoiceDrive.Agent.Listening;

public static class ListeningKind
{
    /// <summary>A real podcast episode: the live voice talks about it, never as its hosts.</summary>
    public const string Podcast = "podcast";

    /// <summary>A show Litos made, with two hosts of its own: the live voice answers as one of them.</summary>
    public const string Show = "show";
}

/// <summary>One line of a programme: when it is said (seconds into the audio), by whom, and the words.</summary>
public sealed record ProgrammeLine(double At, string Speaker, string Text);

public sealed record Chapter(double At, string Title)
{
    /// <summary>What was said in it, in a few sentences: made only once the driver has heard it.</summary>
    public string? Notes { get; set; }
}

/// <summary>One part of a made show. Written and voiced just before it is needed, so unheard parts cost nothing.</summary>
public sealed record ShowSegment(string Title, IReadOnlyList<string> Points)
{
    /// <summary>The voiced audio, or null until it is made.</summary>
    public string? AudioFile { get; set; }
    public double Seconds { get; set; }
    /// <summary>Its lines, timed from the segment's own start.</summary>
    public List<ProgrammeLine> Lines { get; set; } = [];

    [JsonIgnore]
    public bool Ready => AudioFile is not null && File.Exists(AudioFile);
}

/// <summary>Something to listen to and talk about (docs/voice-drive-listening.md): a podcast episode or a made show, with the driver's place in it.</summary>
public sealed class ListeningItem
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Title { get; set; }

    /// <summary>The podcast's name; empty for a made show.</summary>
    public string Show { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTimeOffset? Published { get; set; }

    public string? AudioUrl { get; set; }
    /// <summary>The downloaded audio, when the driver downloaded it.</summary>
    public string? AudioFile { get; set; }
    public string? TranscriptUrl { get; set; }
    public string? TranscriptType { get; set; }
    public bool TranscriptRead { get; set; }

    /// <summary>The transcript may be out of step with the audio (adverts put in, chapters that don't match).</summary>
    public bool TimingUnsure { get; set; }

    public double DurationSeconds { get; set; }
    public double Position { get; set; }
    /// <summary>The furthest point heard: what comes after it is not given away.</summary>
    public double HeardTo { get; set; }
    public DateTimeOffset? LastPlayed { get; set; }
    public bool Finished { get; set; }
    public List<Chapter> Chapters { get; set; } = [];

    // ---------- a made show ----------

    public string Topic { get; set; } = "";
    public string Style { get; set; } = "";
    public List<ShowSegment> Segments { get; set; } = [];
    /// <summary>What the show may say, each with where it comes from: all the hosts know.</summary>
    public List<string> Facts { get; set; } = [];
    /// <summary>What the driver asked to change along the way.</summary>
    public List<string> Requests { get; set; } = [];

    [JsonIgnore]
    public bool IsShow => Kind == ListeningKind.Show;

    /// <summary>"the Dwarkesh Podcast episode …", for speaking.</summary>
    [JsonIgnore]
    public string Spoken => IsShow ? $"your show \"{Title}\"" : $"\"{Title}\" from {Show}";

    /// <summary>A stable id for an address, so the same episode keeps its place.</summary>
    public static string IdFor(string address) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(address)))[..12];

    /// <summary>"1:02:09" or "18:40".</summary>
    public static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t:mm\\:ss}" : $"{t.Minutes}:{t:ss}";
    }
}

/// <summary>
/// The programmes listened to, one JSON file each, with a podcast's transcript beside it. The audio is kept elsewhere
/// (<see cref="AudioFolder"/>): it is large, so it is left out of the phone's backup.
/// </summary>
public sealed class ListeningStore
{
    public const int MaxItems = 40;

    readonly string _folder;
    readonly object _gate = new();
    readonly Dictionary<string, ListeningItem> _items = new();

    public ListeningStore(string folder, string audioFolder)
    {
        _folder = Directory.CreateDirectory(folder).FullName;
        AudioFolder = Directory.CreateDirectory(audioFolder).FullName;
        foreach (var file in Directory.EnumerateFiles(_folder, "*.item.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<ListeningItem>(File.ReadAllText(file)) is { } item) _items[item.Id] = item;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // half-written when the app stopped: that programme is forgotten, not the rest
            }
        }
    }

    public string AudioFolder { get; }

    /// <summary>The most recently played (or made) first.</summary>
    public IReadOnlyList<ListeningItem> All()
    {
        lock (_gate) return [.. _items.Values.OrderByDescending(i => i.LastPlayed ?? DateTimeOffset.MinValue)];
    }

    public ListeningItem? Get(string id)
    {
        lock (_gate) return _items.GetValueOrDefault(id);
    }

    public void Save(ListeningItem item)
    {
        lock (_gate)
        {
            _items[item.Id] = item;
            Write(ItemPath(item.Id), JsonSerializer.Serialize(item));
            foreach (var old in _items.Values.OrderByDescending(i => i.LastPlayed ?? DateTimeOffset.MaxValue).Skip(MaxItems).ToList()) Delete(old.Id);
        }
    }

    public void SaveLines(string id, IReadOnlyList<ProgrammeLine> lines)
    {
        lock (_gate) Write(LinesPath(id), JsonSerializer.Serialize(lines));
    }

    public IReadOnlyList<ProgrammeLine> Lines(string id)
    {
        lock (_gate)
        {
            try
            {
                return File.Exists(LinesPath(id)) ? JsonSerializer.Deserialize<List<ProgrammeLine>>(File.ReadAllText(LinesPath(id))) ?? [] : [];
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                return [];
            }
        }
    }

    public void Delete(string id)
    {
        lock (_gate)
        {
            if (!_items.Remove(id, out var item)) return;
            DeleteAudio(item);
            File.Delete(ItemPath(id));
            File.Delete(LinesPath(id));
        }
    }

    /// <summary>Deletes the audio kept for a programme (only files in <see cref="AudioFolder"/>); its place and notes stay.</summary>
    public void DeleteAudio(ListeningItem item)
    {
        foreach (var file in item.Segments.Select(s => s.AudioFile).Append(item.AudioFile))
            if (file is not null && Path.GetDirectoryName(Path.GetFullPath(file)) == AudioFolder) File.Delete(file);
        item.AudioFile = null;
        foreach (var s in item.Segments) s.AudioFile = null;
    }

    string ItemPath(string id) => Path.Combine(_folder, id + ".item.json");
    string LinesPath(string id) => Path.Combine(_folder, id + ".lines.json");

    static void Write(string path, string text)
    {
        File.WriteAllText(path + ".tmp", text);
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

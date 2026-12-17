using System.Text.Json;
using Litos.VoiceDrive.Core.Drive;
using Litos.VoiceDrive.Core.Link;

namespace Litos.VoiceDrive;

/// <summary>The user's settings, kept in Preferences.</summary>
public sealed record VoiceSettings
{
    /// <summary>openWakeWord score needed to wake (0–1). Lower hears you over road noise but wakes by mistake more often.</summary>
    public float WakeThreshold { get; init; } = 0.5f;

    /// <summary>Seconds after an answer during which a follow-up needs no wake word; 0 = off.</summary>
    public int FollowUpSeconds { get; init; } = 8;

    /// <summary>TextToSpeech rate, 1 = normal.</summary>
    public float SpeechRate { get; init; } = 1.0f;

    /// <summary>BCP 47 tag for both speech recognition and the voice.</summary>
    public string Language { get; init; } = "en-IN";

    /// <summary>Only listen for the wake word while a Bluetooth hands-free device (the car) is connected.</summary>
    public bool OnlyInCar { get; init; } = true;

    /// <summary>End the question after a shorter pause when the sentence sounds finished (0.8 s instead of the recogniser's own wait).</summary>
    public bool QuickEndOfSpeech { get; init; } = true;

    /// <summary>Say "Hey Jarvis" while Litos is talking to cut it off (barge-in).</summary>
    public bool InterruptByVoice { get; init; } = true;

    public DriveSettings ToDriveSettings() => new() { FollowUpWindow = TimeSpan.FromSeconds(FollowUpSeconds) };

    const string Key = "voice-settings";

    public static VoiceSettings Load()
    {
        var json = Preferences.Default.Get(Key, "");
        try { return string.IsNullOrEmpty(json) ? new() : JsonSerializer.Deserialize<VoiceSettings>(json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    public void Save() => Preferences.Default.Set(Key, JsonSerializer.Serialize(this));
}

/// <summary>The pairing (with the phone's AWS key) in SecureStorage, which Android backs with the Keystore.</summary>
public static class PairingStore
{
    const string Key = "pairing";

    public static async Task<PhonePairing?> LoadAsync()
    {
        try
        {
            var json = await SecureStorage.Default.GetAsync(Key);
            return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<PhonePairing>(json);
        }
        catch (Exception)
        {
            // A restored backup or a reset Keystore can make the stored value unreadable: pair again.
            SecureStorage.Default.Remove(Key);
            return null;
        }
    }

    public static Task SaveAsync(PhonePairing pairing) => SecureStorage.Default.SetAsync(Key, JsonSerializer.Serialize(pairing));

    public static void Clear() => SecureStorage.Default.Remove(Key);
}

/// <summary>A small rolling log file the user can share from Settings. Never holds the AWS secret.</summary>
public sealed class DriveLog
{
    readonly object _gate = new();
    readonly string _path = Path.Combine(FileSystem.AppDataDirectory, "drive.log");

    public void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}";
        System.Diagnostics.Debug.WriteLine(line);
        lock (_gate)
        {
            try
            {
                if (File.Exists(_path) && new FileInfo(_path).Length > 2_000_000)
                {
                    var keep = File.ReadAllText(_path);
                    File.WriteAllText(_path, keep[^1_000_000..]);
                }
                File.AppendAllText(_path, line + "\n");
            }
            catch (IOException)
            {
            }
        }
    }

    public string Read()
    {
        lock (_gate) return File.Exists(_path) ? File.ReadAllText(_path) : "";
    }

    public string FilePath => _path;
}

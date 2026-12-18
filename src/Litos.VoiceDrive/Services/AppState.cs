using System.Text.Json;
using Litos.VoiceDrive.Core.Drive;
using Litos.VoiceDrive.Core.Link;
using Litos.VoiceDrive.Core.Realtime;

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

    /// <summary>
    /// "classic": the wake word, then your question goes to Litos on your PC and its answer is spoken (the default).
    /// "live": a live speech-to-speech conversation (docs/ReadMe_VoiceDrive_S2S.md) with the model chosen below.
    /// </summary>
    public string VoiceMode { get; init; } = VoiceModes.Live;

    /// <summary>Live mode: where the live model runs, <see cref="LiveProviders.OpenRouter"/> or <see cref="LiveProviders.Gemini"/>; each has its own key.</summary>
    public string LiveProvider { get; init; } = LiveProviders.OpenRouter;

    /// <summary>Live mode: the OpenRouter model id, chosen from OpenRouter's own list of speech-to-speech models.</summary>
    public string LiveOpenRouterModel { get; init; } = RealtimeOptions.FishModel;

    /// <summary>Live mode: the Gemini Live model id, chosen from the models the Gemini key can use.</summary>
    public string LiveGeminiModel { get; init; } = RealtimeOptions.DefaultGeminiModel;

    /// <summary>Live mode: let Gemini check facts with Google Search while talking (Gemini only; free up to Google's monthly allowance).</summary>
    public bool LiveGoogleSearch { get; init; } = true;

    /// <summary>
    /// Live mode: how the driver's words are turned into text for Litos. <see cref="LiveTranscribers.Auto"/>: the live
    /// model's own transcript where it gives one (Gemini), else Gemini Flash-Lite on OpenRouter;
    /// <see cref="LiveTranscribers.Off"/>: not recorded; anything else: that OpenRouter model id.
    /// </summary>
    public string LiveTranscriber { get; init; } = LiveTranscribers.Auto;

    /// <summary>Live mode: close the paid session after this many seconds with nothing said (§5.5).</summary>
    public int LiveIdleSeconds { get; init; } = 60;

    /// <summary>Live mode: turn-taking, "auto", "low" (waits longer before answering) or "high".</summary>
    public string LiveEagerness { get; init; } = "auto";

    public bool Live => VoiceMode == VoiceModes.Live;

    public RealtimeProvider Provider => LiveProvider == LiveProviders.Gemini ? RealtimeProvider.Gemini : RealtimeProvider.OpenRouter;

    public string LiveModel => Provider == RealtimeProvider.Gemini ? LiveGeminiModel : LiveOpenRouterModel;

    public DriveSettings ToDriveSettings() => new() { FollowUpWindow = TimeSpan.FromSeconds(FollowUpSeconds) };

    public RealtimeOptions ToRealtimeOptions() => new()
    {
        Provider = Provider,
        Model = LiveModel,
        IdleTimeout = TimeSpan.FromSeconds(Math.Clamp(LiveIdleSeconds, 15, 600)),
        Eagerness = LiveEagerness,
        GoogleSearch = LiveGoogleSearch,
    };

    const string Key = "voice-settings";

    public static VoiceSettings Load()
    {
        var json = Preferences.Default.Get(Key, "");
        try { return string.IsNullOrEmpty(json) ? new() : JsonSerializer.Deserialize<VoiceSettings>(json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    public void Save() => Preferences.Default.Set(Key, JsonSerializer.Serialize(this));
}

public static class VoiceModes
{
    public const string Classic = "classic";
    public const string Live = "live";
}

public static class LiveTranscribers
{
    public const string Auto = "auto";
    public const string Off = "off";
}

public static class LiveProviders
{
    public const string OpenRouter = "openrouter";
    public const string Gemini = "gemini";

    public static string Name(RealtimeProvider provider) => provider == RealtimeProvider.Gemini ? "Gemini" : "OpenRouter";
}

/// <summary>
/// The user's own live-mode keys, one per provider (docs/ReadMe_VoiceDrive_S2S.md §5.1), in SecureStorage only: never
/// in settings, the log, or anything sent to the PC. If secure storage fails there is no key, never a plain-text copy.
/// </summary>
public static class LiveKeyStore
{
    static string Key(RealtimeProvider provider) => provider == RealtimeProvider.Gemini ? "gemini-key" : "openrouter-key";

    public static async Task<string?> LoadAsync(RealtimeProvider provider)
    {
        try
        {
            var key = await SecureStorage.Default.GetAsync(Key(provider));
            return string.IsNullOrWhiteSpace(key) ? null : key;
        }
        catch (Exception)
        {
            SecureStorage.Default.Remove(Key(provider));
            return null;
        }
    }

    public static Task SaveAsync(RealtimeProvider provider, string key) => SecureStorage.Default.SetAsync(Key(provider), key.Trim());

    public static void Clear(RealtimeProvider provider) => SecureStorage.Default.Remove(Key(provider));

    /// <summary>"sk-or-…1a2b": enough to recognise it, never enough to use it.</summary>
    public static string Mask(string key) => key.Length <= 10 ? "…" : key[..6] + "…" + key[^4..];
}

/// <summary>
/// The last model list fetched from each provider. The list itself always comes live from the provider (Settings
/// fetches it on opening and after a key is saved); this copy is only shown while the provider can't be reached.
/// </summary>
public sealed record LiveModelList(IReadOnlyList<RealtimeModelInfo> Models, DateTimeOffset FetchedAt)
{
    static string Key(RealtimeProvider provider) => "live-models-" + LiveProviders.Name(provider).ToLowerInvariant();

    /// <summary>The list of OpenRouter models that can transcribe the driver's words.</summary>
    public const string TranscriptionKey = "live-models-transcription";

    public static LiveModelList? Load(RealtimeProvider provider) => Load(Key(provider));

    public static LiveModelList? Load(string key)
    {
        var json = Preferences.Default.Get(key, "");
        try { return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<LiveModelList>(json); }
        catch (JsonException) { return null; }
    }

    public void Save(RealtimeProvider provider) => Save(Key(provider));

    public void Save(string key) => Preferences.Default.Set(key, JsonSerializer.Serialize(this));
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

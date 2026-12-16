using Android.Content;
using Android.OS;
using Litos.VoiceDrive.Core.Drive;
using Litos.VoiceDrive.Core.Link;
using Litos.VoiceDrive.Core.WakeWord;

namespace Litos.VoiceDrive;

/// <summary>One line of the conversation as the Drive screen shows it.</summary>
public sealed record TranscriptLine(DateTime At, string Who, string Text);

/// <summary>
/// The app's one drive, shared by the screens, the foreground service and the steering-wheel buttons.
/// Start → the service starts and runs <see cref="DriveSession"/> until Stop (or the notification's Stop).
/// </summary>
public sealed class DriveHost
{
    public static DriveHost Instance { get; } = new();

    public const string WakeModel = "hey_jarvis_v0.1.onnx";
    public const string WakeWordSpoken = "Hey Jarvis";

    readonly object _gate = new();
    readonly List<TranscriptLine> _transcript = new();
    Context _ctx = null!;
    CarWatcher _car = null!;
    WakeWordDetector? _detector;
    DriveSession? _session;
    CancellationTokenSource? _stop;

    public DriveLog Log { get; } = new();

    /// <summary>Files Litos sent (§13.5): the Files screen's list, kept across drives.</summary>
    public PhoneFiles Files { get; } = new();

    /// <summary>The music trial (§13.7). Created in InitAsync.</summary>
    public MusicControl Music { get; private set; } = null!;

    /// <summary>A screen to show once the app is on screen (the file notification asks for "files"); the layout navigates and clears it.</summary>
    public string? PendingPage { get; private set; }

    public void RequestPage(string page)
    {
        PendingPage = page;
        Changed?.Invoke();
    }

    public string? TakePendingPage()
    {
        var page = PendingPage;
        PendingPage = null;
        return page;
    }
    public VoiceSettings Settings { get; private set; } = new();
    public PhonePairing? Pairing { get; private set; }
    public bool Loaded { get; private set; }
    public bool Driving { get; private set; }
    public DriveState State { get; private set; } = DriveState.Stopped;
    public bool? PcOnline { get; private set; }
    public TimeSpan? PcLatency { get; private set; }
    public bool CarConnected => _car?.Connected ?? false;
    public string? CarName => _car?.CarName;
    public string? LastProblem { get; private set; }

    public IReadOnlyList<TranscriptLine> Transcript { get { lock (_gate) return _transcript.ToArray(); } }

    /// <summary>Raised on any thread when anything the screens show has changed.</summary>
    public event Action? Changed;

    public async Task InitAsync(Context ctx)
    {
        if (Loaded) return;
        _ctx = ctx.ApplicationContext!;
        Settings = VoiceSettings.Load();
        _car = new CarWatcher(_ctx);
        _car.Changed += () => Changed?.Invoke();
        Files.Init(_ctx, Log.Write);
        Files.Changed += () => Changed?.Invoke();
        Music = new MusicControl(_ctx, Log.Write);
        Pairing = await PairingStore.LoadAsync();
        Loaded = true;
        Log.Write($"--- app started. Android {Build.VERSION.Release}, {Build.Manufacturer} {Build.Model}. Paired: {Pairing is not null}.");
        Changed?.Invoke();
    }

    public void SaveSettings(VoiceSettings settings)
    {
        Settings = settings;
        settings.Save();
        Changed?.Invoke();
    }

    public async Task PairAsync(PhonePairing pairing)
    {
        await PairingStore.SaveAsync(pairing);
        Pairing = pairing;
        PcOnline = null;
        Log.Write($"Paired as {pairing.DeviceId}, key {pairing.MaskedKeyId}, region {pairing.Region}.");
        Changed?.Invoke();
    }

    public void Unpair()
    {
        StopDrive();
        PairingStore.Clear();
        Pairing = null;
        PcOnline = null;
        Log.Write("Unpaired.");
        Changed?.Invoke();
    }

    // ---------- driving ----------

    /// <summary>Starts the foreground service, which calls <see cref="RunDriveAsync"/>. Must be called while the app is on screen.</summary>
    public void StartDrive()
    {
        if (Driving || Pairing is null) return;
        Driving = true;
        LastProblem = null;
        Changed?.Invoke();
        _ctx.StartForegroundService(new Intent(_ctx, typeof(DriveService)));
    }

    public void StopDrive() => _stop?.Cancel();

    /// <summary>The steering-wheel button, the car's voice button, or Talk/Interrupt on screen.</summary>
    public void Press() => _session?.Press();

    internal async Task RunDriveAsync()
    {
        var pairing = Pairing;
        if (pairing is null) return;
        using var stop = new CancellationTokenSource();
        _stop = stop;
        AndroidVoiceIo? io = null;
        MediaButtons? buttons = null;
        CallWatcher? calls = null;
        try
        {
            _detector ??= await LoadDetectorAsync();
            using var queue = new SqsPhoneQueue(pairing);
            io = new AndroidVoiceIo(_ctx, _detector, _car, () => Settings, Log.Write);
            var session = new DriveSession(queue, io, Settings.ToDriveSettings(), pairing.DeviceId, Log.Write, Files.Offer);
            session.Changed += OnDriveEvent;
            _session = session;
            Files.Announce = session.Announce;
            buttons = new MediaButtons(_ctx, session.Press, Log.Write);
            buttons.Start();
            calls = new CallWatcher(_ctx, session.CallStarted, session.CallEnded, Log.Write);
            calls.Start();
            Log.Write($"Drive started, session {session.SessionId}.");
            await session.RunAsync(stop.Token);
        }
        catch (Exception ex)
        {
            LastProblem = $"{ex.GetType().Name}: {ex.Message}";
            Log.Write("Drive failed: " + LastProblem);
        }
        finally
        {
            Files.Announce = null;
            calls?.Stop();
            calls?.Dispose();
            buttons?.Stop();
            io?.Dispose();
            _session = null;
            _stop = null;
            Driving = false;
            State = DriveState.Stopped;
            Log.Write("Drive stopped.");
            _ctx.StopService(new Intent(_ctx, typeof(DriveService)));
            Changed?.Invoke();
        }
    }

    void OnDriveEvent(DriveEvent e)
    {
        switch (e.Kind)
        {
            case DriveEventKind.State:
                State = e.State ?? State;
                break;
            case DriveEventKind.PcOnline:
                PcOnline = true;
                PcLatency = e.Latency;
                break;
            case DriveEventKind.PcOffline:
                PcOnline = false;
                break;
            case DriveEventKind.You:
                Add("You", e.Text);
                break;
            case DriveEventKind.Litos:
                Add("Litos", e.Text);
                break;
            case DriveEventKind.Tool:
                Add("Tool", e.Text);
                break;
            case DriveEventKind.Notice:
                Add("Phone", e.Text);
                break;
        }
        Changed?.Invoke();
    }

    void Add(string who, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        Log.Write($"{who}: {text}");
        lock (_gate)
        {
            _transcript.Add(new TranscriptLine(DateTime.Now, who, text));
            if (_transcript.Count > 100) _transcript.RemoveAt(0);
        }
    }

    /// <summary>The Settings screen's Test button: a ping through the running drive, or a one-off check.</summary>
    public async Task<TimeSpan?> TestLinkAsync()
    {
        var pairing = Pairing ?? throw new InvalidOperationException("Not paired.");
        TimeSpan? latency;
        if (_session is { } session)
        {
            latency = await session.PingAsync(CancellationToken.None);
        }
        else
        {
            using var queue = new SqsPhoneQueue(pairing);
            latency = await LinkCheck.PingAsync(queue, pairing.DeviceId, TimeSpan.FromSeconds(10), CancellationToken.None);
        }
        PcOnline = latency is not null;
        PcLatency = latency;
        Log.Write(latency is null ? "Test: the PC didn't answer." : $"Test: the PC answered in {latency.Value.TotalMilliseconds:0} ms.");
        Changed?.Invoke();
        return latency;
    }

    /// <summary>The wake-word engine, loaded once. The music trial borrows it while no drive is running.</summary>
    internal async Task<WakeWordDetector> GetDetectorAsync() => _detector ??= await LoadDetectorAsync();

    static async Task<WakeWordDetector> LoadDetectorAsync()
    {
        static async Task<byte[]> Read(string name)
        {
            await using var stream = await FileSystem.OpenAppPackageFileAsync(name);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            return copy.ToArray();
        }
        var mel = await Read("melspectrogram.onnx");
        var embedding = await Read("embedding_model.onnx");
        var wake = await Read(WakeModel);
        return await Task.Run(() => new WakeWordDetector(mel, embedding, wake));
    }
}

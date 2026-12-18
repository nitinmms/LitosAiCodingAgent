using Android.Content;
using Android.OS;
using Litos.VoiceDrive.Core.Drive;
using Litos.VoiceDrive.Core.Link;
using Litos.VoiceDrive.Core.Realtime;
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
    RealtimeDrive? _live;
    CancellationTokenSource? _stop;

    public DriveLog Log { get; } = new();

    /// <summary>Files Litos sent (§13.5): the Files screen's list, kept across drives.</summary>
    public PhoneFiles Files { get; } = new();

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

    /// <summary>Live mode's state while a live drive runs; null in classic mode.</summary>
    public RealtimeState? LiveState => _live?.State;

    /// <summary>Live mode's figures for the current (or last) live drive: speed and estimated cost.</summary>
    public RealtimeStats? LiveStats { get; private set; }

    CallerTranscriber? _transcriber;

    /// <summary>What transcribing the driver's words has cost this drive (OpenRouter models only), or null if none.</summary>
    public decimal? TranscriptionUsd => _transcriber is { SpentUsd: > 0 } t ? t.SpentUsd : null;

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
        if (Driving || (Pairing is null && !Settings.Live)) return; // live mode works without a PC (it just can't ask Litos)
        Driving = true;
        LastProblem = null;
        Changed?.Invoke();
        _ctx.StartForegroundService(new Intent(_ctx, typeof(DriveService)));
    }

    public void StopDrive() => _stop?.Cancel();

    /// <summary>The steering-wheel button, the car's voice button, or Talk/Interrupt on screen.</summary>
    public void Press()
    {
        if (_live is { } live) live.Press();
        else _session?.Press();
    }

    internal async Task RunDriveAsync()
    {
        if (Settings.Live)
        {
            await RunLiveDriveAsync();
            return;
        }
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

    /// <summary>
    /// Live mode (docs/ReadMe_VoiceDrive_S2S.md): the same wake word, car link, buttons and call handling as a classic
    /// drive, but a live conversation with the chosen model (OpenRouter or Gemini), opened on the wake word and closed
    /// after a quiet minute or when the driver says "stand by". When paired, it asks Litos on the PC for tasks and facts,
    /// keeps Litos up to date with the conversation, and starts with what Litos remembers about the driver.
    /// </summary>
    async Task RunLiveDriveAsync()
    {
        using var stop = new CancellationTokenSource();
        _stop = stop;
        AndroidVoiceIo? io = null;
        MediaButtons? buttons = null;
        CallWatcher? calls = null;
        SqsPhoneQueue? queue = null;
        Task checkpoints = Task.CompletedTask;
        Task inbox = Task.CompletedTask;
        try
        {
            _detector ??= await LoadDetectorAsync();
            io = new AndroidVoiceIo(_ctx, _detector, _car, () => Settings, Log.Write);
            // Paired with the PC: the live model can hand requests to Litos (ask_litos), also its fallback for facts.
            // The conversation is recorded for Litos (with every ask, and saved every minute) and, for models that
            // don't transcribe the driver, the driver's turns are transcribed beside it.
            LitosLink? litos = null;
            JourneyLedger? ledger = null;
            CallerTranscriber? transcriber = null;
            string? profile = null; // what Litos remembers about the driver, once it has answered
            if (Pairing is { } pairing)
            {
                queue = new SqsPhoneQueue(pairing);
                ledger = new JourneyLedger(Guid.NewGuid().ToString("N"));
                litos = new LitosLink(queue, pairing.DeviceId, ledger, Log.Write);
                if (TranscriptionModel(Settings) is { } model)
                    transcriber = new CallerTranscriber(ModelHttp, _ => LiveKeyStore.LoadAsync(RealtimeProvider.OpenRouter), Log.Write) { Model = model };
                _transcriber = transcriber;
                checkpoints = litos.RunCheckpointsAsync(TimeSpan.FromSeconds(60), stop.Token);
                litos.FileArrived += Files.Offer; // downloaded into Download/Litos like a classic drive's
                var link = litos;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        profile = await link.GetProfileAsync(stop.Token);
                    }
                    catch (System.OperationCanceledException)
                    {
                    }
                });
            }
            var live = new RealtimeDrive(io, () => new AndroidRealtimeAudio(24000, Log.Write),
                o => RealtimeSessionBase.Create(o, new WebSocketTransport(), Log.Write),
                (provider, _) => LiveKeyStore.LoadAsync(provider), LiveOptions, Log.Write)
            {
                AskLitos = litos is null ? null : litos.AskAsync,
                Ledger = ledger,
                TranscribeCaller = transcriber is null ? null : (pcm, ct) => transcriber.TranscribeAsync(pcm, 24000, ct),
                OwnTranscriptionOnly = Settings.LiveTranscriber != LiveTranscribers.Auto,
                DriverProfile = () => profile,
            };
            live.Changed += () =>
            {
                State = live.State switch
                {
                    RealtimeState.Standby => DriveState.Waiting,
                    RealtimeState.Connecting => DriveState.Sending,
                    RealtimeState.Active => DriveState.Speaking,
                    _ => DriveState.Stopped,
                };
                LiveStats = live.Stats;
                LastProblem = live.LastProblem;
                Changed?.Invoke();
            };
            live.Said += text =>
            {
                Add("Litos", text);
                Changed?.Invoke();
            };
            live.Heard += text =>
            {
                Add("You", text);
                Changed?.Invoke();
            };
            _live = live;
            if (litos is not null)
            {
                // Files and notices Litos sends between asks (a background job finishing, send_to_phone), standing by too.
                litos.NoticeArrived += live.Notify;
                Files.Announce = live.Notify;
                inbox = litos.RunInboxAsync(stop.Token);
            }
            buttons = new MediaButtons(_ctx, live.Press, Log.Write);
            buttons.Start();
            calls = new CallWatcher(_ctx, live.CallStarted, live.CallEnded, Log.Write);
            calls.Start();
            Log.Write($"Live drive started ({Settings.LiveModel} on {LiveProviders.Name(Settings.Provider)}, "
                + (litos is null ? "not paired: no Litos tools" : "Litos on the PC available") + $", quiet close after {Settings.LiveIdleSeconds} s, turn-taking {Settings.LiveEagerness}).");
            await live.RunAsync(stop.Token);
        }
        catch (Exception ex)
        {
            LastProblem = $"{ex.GetType().Name}: {ex.Message}";
            Log.Write("Live drive failed: " + LastProblem);
        }
        finally
        {
            Files.Announce = null;
            calls?.Stop();
            calls?.Dispose();
            buttons?.Stop();
            io?.Dispose();
            await inbox.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await checkpoints.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); // the last save
            queue?.Dispose();
            _live = null;
            _stop = null;
            Driving = false;
            State = DriveState.Stopped;
            Log.Write("Live drive stopped." + (LiveStats is { } s ? $" Connected {s.Connected.TotalMinutes:0.0} min in {s.Sessions} session(s)"
                + (s.EstimatedUsd is { } usd ? $", about ${usd:0.00}." : ", billed by tokens (see the provider's usage page).") : ""));
            _ctx.StopService(new Intent(_ctx, typeof(DriveService)));
            Changed?.Invoke();
        }
    }

    /// <summary>The live settings, with the chosen model's per-hour price from the last fetched list (for the running cost).</summary>
    RealtimeOptions LiveOptions()
    {
        var options = Settings.ToRealtimeOptions();
        return options with { UsdPerHour = LiveModelList.Load(options.Provider)?.Models.FirstOrDefault(m => m.Id == options.Model)?.Price?.PerHour };
    }

    /// <summary>The Settings screen's live-mode Test: opens a session on the chosen model with the saved key and closes it at once (a few seconds, billed).</summary>
    public async Task<string> TestLiveAsync()
    {
        var options = LiveOptions();
        var provider = LiveProviders.Name(options.Provider);
        var key = await LiveKeyStore.LoadAsync(options.Provider);
        if (key is null) return $"Save your {provider} key first.";
        var started = DateTime.Now;
        await using var client = RealtimeSessionBase.Create(options, new WebSocketTransport(), Log.Write);
        try
        {
            await client.ConnectAsync(key, CancellationToken.None);
            var took = DateTime.Now - started;
            Log.Write($"Live test: {options.Model} on {provider} ready in {took.TotalSeconds:0.0} s.");
            return $"Connected to {options.Model} in {took.TotalSeconds:0.0} s, then closed.";
        }
        catch (Exception ex) when (ex is RealtimeConnectException or RealtimeSetupException or System.Net.WebSockets.WebSocketException)
        {
            Log.Write("Live test failed: " + ex.Message);
            return ex is RealtimeConnectException { Fatal: true } ? ex.Message + $" Check the {provider} key and its credit or access." : ex.Message;
        }
    }

    static readonly HttpClient ModelHttp = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>
    /// The OpenRouter model that transcribes the driver's words, or null when none is needed (Gemini's own transcript
    /// on Auto) or wanted (Off).
    /// </summary>
    public static string? TranscriptionModel(VoiceSettings settings) => settings.LiveTranscriber switch
    {
        LiveTranscribers.Off => null,
        LiveTranscribers.Auto => settings.Provider == RealtimeProvider.Gemini ? null : CallerTranscriber.DefaultModel,
        var model => model,
    };

    /// <summary>OpenRouter's current list of models that can transcribe speech (public; no key needed), kept for offline use.</summary>
    public async Task<(LiveModelList? List, string? Problem)> RefreshTranscriptionModelsAsync()
    {
        try
        {
            var list = new LiveModelList(await RealtimeModelCatalog.ListTranscriptionModelsAsync(ModelHttp, CancellationToken.None), DateTimeOffset.Now);
            list.Save(LiveModelList.TranscriptionKey);
            return (list, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            var problem = ex is TaskCanceledException ? "No answer within 20 s." : ex.Message;
            Log.Write("Transcription model list failed: " + problem);
            return (LiveModelList.Load(LiveModelList.TranscriptionKey), problem);
        }
    }

    /// <summary>
    /// Fetches the provider's current list of speech-to-speech models with the saved key and keeps a copy for when the
    /// provider can't be reached. Returns the list and, if the fetch failed, why (the saved copy is returned then).
    /// </summary>
    public async Task<(LiveModelList? List, string? Problem)> RefreshModelsAsync(RealtimeProvider provider)
    {
        var key = await LiveKeyStore.LoadAsync(provider);
        if (key is null) return (null, null);
        try
        {
            var list = new LiveModelList(await RealtimeModelCatalog.ListAsync(ModelHttp, provider, key, CancellationToken.None), DateTimeOffset.Now);
            list.Save(provider);
            Log.Write($"{LiveProviders.Name(provider)} lists {list.Models.Count} live models.");
            return (list, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            var problem = ex is TaskCanceledException ? "No answer within 20 s." : ex.Message;
            Log.Write($"{LiveProviders.Name(provider)} model list failed: {problem}");
            return (LiveModelList.Load(provider), problem);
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

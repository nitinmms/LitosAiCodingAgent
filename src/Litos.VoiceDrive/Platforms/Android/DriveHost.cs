using Android.Content;
using Android.OS;
using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Drive;
using Litos.VoiceDrive.Core.Link;
using Litos.VoiceDrive.Core.Realtime;
using Litos.VoiceDrive.Core.WakeWord;

namespace Litos.VoiceDrive;

/// <summary>One line of the conversation as the Drive screen shows it.</summary>
public sealed record TranscriptLine(DateTime At, string Who, string Text);

/// <summary>
/// The app's one drive, shared by the screens, the foreground service and the steering-wheel buttons.
/// Start → the service starts and runs a live drive (<see cref="RealtimeDrive"/>) until Stop (or the notification's Stop).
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
    RealtimeDrive? _live;
    CancellationTokenSource? _stop;
    Action<PhonePairing>? _attachLitos; // set while a drive runs
    LiveLink? _link;                    // the drive's line to the PC, when paired
    Task? _init;

    /// <summary>Held by whoever reads the replies queue: a drive for as long as it runs, else a Test or a file being shared, one short read at a time.</summary>
    readonly SemaphoreSlim _replies = new(1, 1);

    /// <summary>Notices read while no drive was running, told in the next one.</summary>
    readonly System.Collections.Concurrent.ConcurrentQueue<string> _noticesForNextDrive = new();

    public DriveLog Log { get; } = new();

    /// <summary>Files Litos sent (§13.5): the Files screen's list, kept across drives.</summary>
    public PhoneFiles Files { get; } = new();

    /// <summary>Files the user shared from the phone to talk about (§13.9).</summary>
    public SharedFiles Shared { get; private set; } = null!;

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
    public RealtimeState State { get; private set; } = RealtimeState.Stopped;
    public bool? PcOnline { get; private set; }
    public TimeSpan? PcLatency { get; private set; }
    public bool CarConnected => _car?.Connected ?? false;
    public string? CarName => _car?.CarName;
    public string? LastProblem { get; private set; }

    /// <summary>Figures for the current (or last) drive: speed and estimated cost.</summary>
    public RealtimeStats? LiveStats { get; private set; }

    CallerTranscriber? _transcriber;

    /// <summary>What transcribing the driver's words has cost this drive (OpenRouter models only), or null if none.</summary>
    public decimal? TranscriptionUsd => _transcriber is { SpentUsd: > 0 } t ? t.SpentUsd : null;

    public IReadOnlyList<TranscriptLine> Transcript { get { lock (_gate) return _transcript.ToArray(); } }

    /// <summary>Raised on any thread when anything the screens show has changed.</summary>
    public event Action? Changed;

    /// <summary>Called on the main thread by whichever screen opens first, the app's own or <see cref="ShareActivity"/>.</summary>
    public Task InitAsync(Context ctx) => _init ??= InitCoreAsync(ctx);

    async Task InitCoreAsync(Context ctx)
    {
        _ctx = ctx.ApplicationContext!;
        Settings = VoiceSettings.Load();
        _car = new CarWatcher(_ctx);
        _car.Changed += () => Changed?.Invoke();
        Files.Init(_ctx, Log.Write);
        Files.Changed += () => Changed?.Invoke();
        Shared = new SharedFiles(Path.Combine(FileSystem.AppDataDirectory, "shared"), ShareHttp, SendShareAsync, ReadRepliesOnceAsync, Log.Write);
        Shared.Changed += () => Changed?.Invoke();
        Shared.Finished += OnShareFinished;
        Pairing = await PairingStore.LoadAsync();
        Shared.Load();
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
        _attachLitos?.Invoke(pairing); // a live drive already running gets Litos now, not only the next one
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

    /// <summary>Starts the foreground service, which calls <see cref="RunDriveAsync"/>. Works without a PC (it just can't ask Litos). Must be called while the app is on screen.</summary>
    public void StartDrive()
    {
        if (Driving) return;
        Driving = true;
        LastProblem = null;
        Changed?.Invoke();
        _ctx.StartForegroundService(new Intent(_ctx, typeof(DriveService)));
    }

    public void StopDrive() => _stop?.Cancel();

    /// <summary>The steering-wheel button, the car's voice button, or Talk/Interrupt on screen.</summary>
    public void Press() => _live?.Press();

    /// <summary>
    /// One drive (docs/ReadMe_VoiceDrive_S2S.md): a live conversation with the chosen model (OpenRouter or Gemini), opened
    /// on the wake word and closed after a quiet minute or when the driver says "stand by". When paired, it asks Litos on the PC for tasks and facts,
    /// keeps Litos up to date with the conversation, and starts with what Litos remembers about the driver.
    /// </summary>
    internal async Task RunDriveAsync()
    {
        using var stop = new CancellationTokenSource();
        _stop = stop;
        AndroidVoiceIo? io = null;
        MediaButtons? buttons = null;
        CallWatcher? calls = null;
        var reading = false;
        try
        {
            await _replies.WaitAsync(stop.Token); // a file being shared may be mid-read (2 s at most)
            reading = true;
            _detector ??= await LoadDetectorAsync();
            io = new AndroidVoiceIo(_ctx, _detector, _car, () => Settings, Log.Write);
            // The conversation is recorded whether paired or not: waking again carries on from it, and once paired it goes
            // to Litos. For models that don't transcribe the driver, the driver's turns are transcribed beside it.
            var ledger = new JourneyLedger(Guid.NewGuid().ToString("N"));
            CallerTranscriber? transcriber = null;
            if (TranscriptionModel(Settings) is { } model)
                transcriber = new CallerTranscriber(ModelHttp, _ => LiveKeyStore.LoadAsync(RealtimeProvider.OpenRouter), Log.Write) { Model = model };
            _transcriber = transcriber;
            string? profile = null; // what Litos remembers about the driver, once it has answered
            var live = new RealtimeDrive(io, () => new AndroidRealtimeAudio(24000, Log.Write),
                o => RealtimeSessionBase.Create(o, new WebSocketTransport(), Log.Write),
                (provider, _) => LiveKeyStore.LoadAsync(provider), LiveOptions, Log.Write)
            {
                Ledger = ledger,
                TranscribeCaller = transcriber is null ? null : (pcm, ct) => transcriber.TranscribeAsync(pcm, 24000, ct),
                OwnTranscriptionOnly = Settings.LiveTranscriber != LiveTranscribers.Auto,
                DriverProfile = () => profile,
                SharedFiles = Shared.ConversationNote,
            };
            live.Changed += () =>
            {
                State = live.State;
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
            Files.Announce = live.Notify;
            while (_noticesForNextDrive.TryDequeue(out var notice)) live.Notify(notice);
            // Paired with the PC, now or later in the drive: the live model can hand requests to Litos (ask_litos, also its
            // fallback for facts), the conversation is saved there every minute, and files and notices come from it.
            void Attach(PhonePairing pairing)
            {
                var next = new LiveLink(pairing, ledger, live, Files.Offer, Shared.OnUpload, text => profile = text, Log.Write);
                var previous = Interlocked.Exchange(ref _link, next);
                live.AskLitos = next.Litos.AskAsync;
                if (previous is not null) _ = previous.CloseAsync(); // paired again: the old queues are no longer read
                if (live.State == RealtimeState.Active) Log.Write("Litos on the PC is available from the next wake.");
            }
            if (Pairing is { } paired) Attach(paired);
            _attachLitos = Attach;
            buttons = new MediaButtons(_ctx, live.Press, Log.Write);
            buttons.Start();
            calls = new CallWatcher(_ctx, live.CallStarted, live.CallEnded, Log.Write);
            calls.Start();
            Log.Write($"Live drive started ({Settings.LiveModel} on {LiveProviders.Name(Settings.Provider)}, "
                + (_link is null ? "not paired: no Litos tools" : "Litos on the PC available") + $", quiet close after {Settings.LiveIdleSeconds} s, turn-taking {Settings.LiveEagerness}).");
            await live.RunAsync(stop.Token);
        }
        catch (Exception ex)
        {
            LastProblem = $"{ex.GetType().Name}: {ex.Message}";
            Log.Write("Live drive failed: " + LastProblem);
        }
        finally
        {
            _attachLitos = null;
            Files.Announce = null;
            calls?.Stop();
            calls?.Dispose();
            buttons?.Stop();
            io?.Dispose();
            if (Interlocked.Exchange(ref _link, null) is { } link) await link.CloseAsync(); // with the last save
            if (reading) _replies.Release();
            _live = null;
            _stop = null;
            Driving = false;
            State = RealtimeState.Stopped;
            Log.Write("Live drive stopped." + (LiveStats is { } s ? $" Connected {s.Connected.TotalMinutes:0.0} min in {s.Sessions} session(s)"
                + (s.EstimatedUsd is { } usd ? $", about ${usd:0.00}." : ", billed by tokens (see the provider's usage page).") : ""));
            _ctx.StopService(new Intent(_ctx, typeof(DriveService)));
            Changed?.Invoke();
        }
    }

    /// <summary>A live drive's running connection to Litos on the PC; replaced if the phone is paired again mid-drive.</summary>
    sealed class LiveLink
    {
        readonly CancellationTokenSource _stop = new();
        readonly SqsPhoneQueue _queue;
        readonly Task _running;

        public LiveLink(PhonePairing pairing, JourneyLedger ledger, RealtimeDrive live, Action<VoiceFile> onFile, Action<VoiceUpload> onUpload, Action<string?> onProfile, Action<string> log)
        {
            _queue = new SqsPhoneQueue(pairing);
            Litos = new LitosLink(_queue, pairing.DeviceId, ledger, log);
            Litos.FileArrived += onFile; // downloaded into Download/Litos
            Litos.UploadArrived += onUpload;
            Litos.NoticeArrived += live.Notify;
            var ct = _stop.Token;
            _running = Task.WhenAll(
                Task.Run(() => Litos.RunCheckpointsAsync(TimeSpan.FromSeconds(60), ct)),
                Task.Run(() => Litos.RunInboxAsync(ct)), // standing by too
                Task.Run(async () => onProfile(await Litos.GetProfileAsync(ct))));
        }

        public LitosLink Litos { get; }

        /// <summary>Stops reading, saves what the PC doesn't have yet, and lets go of the queues.</summary>
        public async Task CloseAsync()
        {
            await _stop.CancelAsync();
            await _running.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _queue.Dispose();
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
        if (_link is { } link)
        {
            latency = await link.Litos.PingAsync(CancellationToken.None);
        }
        else
        {
            await _replies.WaitAsync();
            try
            {
                using var queue = new SqsPhoneQueue(pairing);
                latency = await LinkCheck.PingAsync(queue, pairing.DeviceId, TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            finally
            {
                _replies.Release();
            }
        }
        PcOnline = latency is not null;
        PcLatency = latency;
        Log.Write(latency is null ? "Test: the PC didn't answer." : $"Test: the PC answered in {latency.Value.TotalMilliseconds:0} ms.");
        Changed?.Invoke();
        return latency;
    }

    // ---------- files shared from the phone (§13.9) ----------

    static readonly HttpClient ShareHttp = new() { Timeout = TimeSpan.FromMinutes(5) }; // 25 MB on a weak signal

    async Task<bool> SendShareAsync(string type, VoiceShare share, CancellationToken ct)
    {
        if (Pairing is not { } pairing) return false;
        using var queue = new SqsPhoneQueue(pairing);
        await queue.SendAsync(VoiceRequest.ForShare(type, pairing.DeviceId, Guid.NewGuid().ToString("N"), share, DateTimeOffset.UtcNow), ct);
        return true;
    }

    /// <summary>One short read of the replies queue, when no drive is reading it; anything that isn't for this is passed on as a drive would.</summary>
    async Task ReadRepliesOnceAsync(CancellationToken ct)
    {
        if (!await _replies.WaitAsync(TimeSpan.FromMilliseconds(300), ct)) return; // a drive (or another share) is reading, and passes on ours
        try
        {
            if (Pairing is not { } pairing) return;
            using var queue = new SqsPhoneQueue(pairing);
            foreach (var reply in await ((IPhoneQueue)queue).ReceiveAsync(TimeSpan.FromSeconds(2), ct))
            {
                if (reply.Upload is { } upload) Shared.OnUpload(upload);
                else if (reply.File is { } file) Files.Offer(file);
                else if (reply.Type == VoiceReplyTypes.Notice && !string.IsNullOrWhiteSpace(reply.Text)) _noticesForNextDrive.Enqueue(reply.Text);
            }
        }
        finally
        {
            _replies.Release();
        }
    }

    /// <summary>A conversation under way gets the file (or hears why not); otherwise the next one starts with it.</summary>
    void OnShareFinished(SharedFile file)
    {
        if (_live is not { } live) return;
        if (file.Status == SharedFileStatus.Failed) live.Notify(SpokenLines.ShareFailed(file.Name, file.Problem ?? ""));
        else if (file.InConversation) live.ShareFile(SharedFiles.ArrivalNote(file));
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

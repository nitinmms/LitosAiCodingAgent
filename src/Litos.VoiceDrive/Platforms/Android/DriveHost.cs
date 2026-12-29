using Android.Content;
using Android.OS;
using Litos.VoiceDrive.Agent;
using Litos.VoiceDrive.Agent.Backup;
using Litos.VoiceDrive.Agent.Briefing;
using Litos.VoiceDrive.Agent.Grill;
using Litos.VoiceDrive.Agent.Listening;
using Litos.VoiceDrive.Agent.Making;
using Litos.VoiceDrive.Agent.Reading;
using Litos.VoiceDrive.Agent.Tools;
using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Drive;
using Litos.VoiceDrive.Core.Link;
using Litos.VoiceDrive.Core.Realtime;
using Litos.VoiceDrive.Core.Tasks;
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

    /// <summary>Litos itself, in the app (docs/ReadMe_VoiceDrive_PhoneFirst.md §4.1): answers ask_litos, keeps memory, makes files.</summary>
    public PhoneLitos Litos { get; private set; } = null!;

    /// <summary>Podcasts and made shows (docs/voice-drive-listening.md): plays while the drive stands by, pauses while it talks.</summary>
    public ListeningController Listening { get; private set; } = null!;

    /// <summary>Makes shows, for Litos and the Listen screen.</summary>
    public MakeShowTool MakeShow { get; private set; } = null!;

    /// <summary>Where Litos's own data lives: memory, history, sessions and the files it made.</summary>
    public static string LitosFolder => Path.Combine(FileSystem.AppDataDirectory, "litos");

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
        await LitosKeyStore.LoadAllAsync();
        Litos = NewLitos();
        var made = new MadeFiles(Path.Combine(LitosFolder, "made"), (file, _) => Task.FromResult(Files.AddMade(file.Path, file.Name)));
        _making = new MakingContext(made, () => Shared.Files,
            new ImageGenerator(LitosKeyStore.Get, () => Settings.LitosProvider.Length > 0 ? Settings.LitosProvider : null));
        var reader = new SharedFileReader(Litos.AskPlainAsync, new WebPageReader());
        Shared = new SharedFiles(Path.Combine(FileSystem.AppDataDirectory, "shared"), ShareHttp, SendShareAsync, ReadRepliesOnceAsync, Log.Write)
        {
            ReadLocally = reader.ReadAsync, // read here, on the phone, not sent to the PC
        };
        Shared.Changed += () => Changed?.Invoke();
        Shared.Finished += OnShareFinished;
        Pairing = await PairingStore.LoadAsync();
        Shared.Load();
        Listening = NewListening();
        Listening.Changed += () => Changed?.Invoke();
        MakeShow = new MakeShowTool(Listening.Shows, OnShowReady, OnShowFailed);
        PhoneReminders.Arm(_ctx); // in case an alarm was lost (the app force-stopped)
        _ = Task.Run(() => Litos.CatchUpMemoryAsync(null)); // passes that were due when the app last stopped
        _ = Task.Run(() => Litos.Journal.EmbedMissingAsync()); // journal entries saved with no signal or no key: searchable by meaning once there is
        _ = Task.Run(() => Litos.PrepareBriefingIfStaleAsync()); // the next briefing's open threads and dates, if not made in the last 12 hours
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

    /// <summary>A reminder came due during a drive: the drive says it. False when no drive can say it (it is shown instead).</summary>
    public bool Remind(string text)
    {
        if (_live is not { } live) return false;
        Log.Write($"Reminder due: {text}");
        live.Remind(text);
        return true;
    }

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
            io = new AndroidVoiceIo(_ctx, _detector, () => Settings, Listening, Log.Write);
            // The conversation is recorded whether paired or not: waking again carries on from it, and once paired it goes
            // to Litos. For models that don't transcribe the driver, the driver's turns are transcribed beside it.
            var ledger = new JourneyLedger(Guid.NewGuid().ToString("N"));
            CallerTranscriber? transcriber = null;
            if (TranscriptionModel(Settings) is { } model)
                transcriber = new CallerTranscriber(ModelHttp, _ => LiveKeyStore.LoadAsync(RealtimeProvider.OpenRouter), Log.Write) { Model = model };
            _transcriber = transcriber;
            string? profile = null; // what Litos on the PC remembers, when paired and Litos here has no key
            var mine = await Litos.ProfileAsync(); // what Litos here remembers: a database read, no model call
            var lists = PhoneReminders.Lists(_ctx);
            var journey = ledger.JourneyId;
            // Grill me (docs/voice-drive-grillme.md): the voice's grill tool, answered here at once; Litos prepares the questions.
            var grill = Litos.HasModel
                ? Litos.NewGrillTool(() => (journey, ledger.Lines is { Count: > 0 } said ? said[^1].Seq : -1), () => Litos.SaveLines(journey, ledger.Lines))
                : null;
            var grillStart = grill is null ? null : Litos.Grills.DriveStartLine(journey);
            // The journal (docs/voice-drive-journal.md): the voice's journal tool, answered here at once, with or without a Litos key.
            var journal = Litos.NewJournalTool(() => (journey, ledger.Lines is { Count: > 0 } heard ? heard[^1].Seq : -1));
            var live = new RealtimeDrive(io, () => new AndroidRealtimeAudio(24000, Log.Write),
                o => RealtimeSessionBase.Create(o, new WebSocketTransport(), Log.Write),
                (provider, _) => LiveKeyStore.LoadAsync(provider), LiveOptions, Log.Write)
            {
                Ledger = ledger,
                TranscribeCaller = transcriber is null ? null : (pcm, ct) => transcriber.TranscribeAsync(pcm, 24000, ct),
                OwnTranscriptionOnly = Settings.LiveTranscriber != LiveTranscribers.Auto,
                // What Litos on the PC remembers, and the open items on the phone's lists.
                DriverProfile = () => string.Join("\n", new[] { mine ?? profile, lists.OpenSummary(), grillStart }.Where(p => !string.IsNullOrWhiteSpace(p))),
                LocalTools = () => grill is null ? [.. PhoneTaskTools.Create(lists), journal.Tool(), new ListenTool(Listening).Tool()]
                    : [.. PhoneTaskTools.Create(lists), journal.Tool(), grill.Tool(), new ListenTool(Listening).Tool()],
                Listening = () => Listening.ConversationNote(),
                ListeningQuiet = () => Listening.QuietLimits,
                SharedFiles = Shared.ConversationNote,
            };
            live.Changed += () =>
            {
                Listening.OnDriveState(live.State); // first: waking the voice must pause a podcast at once
                // A conversation closed (standby): what was said is saved, and Litos goes through it for memories.
                if (State == RealtimeState.Active && live.State == RealtimeState.Standby) _ = PassAsync(journey, ledger);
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
            // Litos in the app answers ask_litos. Only with no key for it does a paired PC answer instead.
            if (Litos.HasModel) live.AskLitos = (task, ct) => Litos.AskAsync(journey, task, ledger.Lines, ct);
            while (_noticesForNextDrive.TryDequeue(out var notice)) live.Notify(notice);
            // Reminders for "next time I drive", and any that rang with no drive on and weren't answered.
            foreach (var reminder in PhoneReminders.ForDrive(_ctx)) live.Remind(reminder);
            // The drive-start briefing (docs/voice-drive-briefing.md): put together here at once, offered after the reminders.
            try
            {
                var settings = Settings;
                if (Litos.StartBriefing(new BriefingSettings(settings.BriefingMode, settings.BriefingCity, BriefingSettings.TopicsFrom(settings.BriefingTopics), settings.BriefingMemoryTopics)) is { } briefing)
                {
                    live.Brief(briefing.Instructions);
                    Log.Write($"Briefing ready ({briefing.Keys.Count} item{(briefing.Keys.Count == 1 ? "" : "s")}{(briefing.FirstOfDay ? ", first drive today" : ", what's new")}).");
                }
            }
            catch (Exception ex)
            {
                Log.Write($"The briefing couldn't be put together: {ex.GetType().Name}: {ex.Message}");
            }
            // Paired with the PC, now or later in the drive: the live model can hand requests to Litos (ask_litos, also its
            // fallback for facts), the conversation is saved there every minute, and files and notices come from it.
            void Attach(PhonePairing pairing)
            {
                var next = new LiveLink(pairing, ledger, live, Files.Offer, Shared.OnUpload, text => profile = text, Log.Write);
                var previous = Interlocked.Exchange(ref _link, next);
                if (!Litos.HasModel) live.AskLitos = next.Litos.AskAsync;
                if (previous is not null) _ = previous.CloseAsync(); // paired again: the old queues are no longer read
                if (live.State == RealtimeState.Active) Log.Write("Litos on the PC is available from the next wake.");
            }
            if (Pairing is { } paired) Attach(paired);
            _attachLitos = Attach;
            buttons = new MediaButtons(_ctx, live.Press, Log.Write);
            buttons.Start();
            var grillPausedForCall = false;
            calls = new CallWatcher(_ctx,
                () =>
                {
                    grillPausedForCall = grill?.PauseForCall() == true; // a grilling pauses by itself for a call (grill me §7)
                    Listening.OnCall(true);
                    live.CallStarted();
                },
                () =>
                {
                    live.CallEnded();
                    Listening.OnCall(false);
                    if (grillPausedForCall) live.Notify("The grilling was paused for the phone call. Offer once to carry on with it (grill resume).");
                    else if (journal.SessionOpen) live.Notify("A journal session was under way before the phone call, not saved yet. Offer once to carry on with it.");
                    grillPausedForCall = false;
                },
                Log.Write);
            calls.Start();
            Log.Write($"Live drive started ({Settings.LiveModel} on {LiveProviders.Name(Settings.Provider)}, "
                + (Litos.HasModel ? "Litos in the app" : _link is null ? "no key for Litos: no Litos tools" : "Litos on the PC") + $", quiet close after {Settings.LiveIdleSeconds} s, turn-taking {Settings.LiveEagerness}).");
            try
            {
                await live.RunAsync(stop.Token);
            }
            finally
            {
                _ = PassAsync(journey, ledger, driveEnded: true); // the drive's last conversation, for memory
            }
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
            Listening.OnCall(false);
            Listening.OnDriveState(RealtimeState.Stopped); // also when the drive failed before it began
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

    MakingContext _making = null!;

    // ---------- podcasts and shows (docs/voice-drive-listening.md) ----------

    static readonly HttpClient ListeningHttp = new() { Timeout = TimeSpan.FromMinutes(4), DefaultRequestHeaders = { { "User-Agent", "LitosVoiceDrive/1.0 (Android)" } } };

    ListeningController NewListening()
    {
        var store = new ListeningStore(Path.Combine(LitosFolder, "listening"), Path.Combine(_ctx.NoBackupFilesDir!.AbsolutePath, "listening"));
        string Talking() => Settings.LiveProvider; // with keys for both, the provider the driver talks through goes first
        return new ListeningController(new ListeningParts
        {
            Store = store,
            Player = new AndroidListeningPlayer(_ctx, Log.Write),
            Directory = new PodcastDirectory(ListeningHttp, Path.Combine(LitosFolder, "listening", "podcasts"), Log.Write),
            Shows = new ShowMaker(new ShowSources
            {
                Store = store,
                Speech = new SpeechMaker(ListeningHttp, LitosKeyStore.Get, Talking, Log.Write),
                Files = () => Shared.Files,
                Ask = (instructions, content, ct) => Litos.AskPlainAsync(instructions, content, ct),
                Search = () => Litos.WebSearch,
                WorkLog = () => [.. Litos.Journal.Between(Litos.Journal.Today.AddDays(-7), Litos.Journal.Today)
                    .Where(e => e.Kind == Agent.Journal.JournalKind.Work).Select(e => $"{e.Day:dddd d MMMM}: {e.Text}")],
                Log = Log.Write,
            }),
            Recent = new RecentAudio(ListeningHttp, LitosKeyStore.Get, (provider, ct) => Litos.DefaultModelAsync(provider, ct), Talking, Log.Write),
            Http = ListeningHttp,
            Ask = (instructions, content, ct) => Litos.AskPlainAsync(instructions, content, ct),
            Notice = LitosNotice,
            Log = Log.Write,
        });
    }

    /// <summary>A show can start: the driver is asked at once when nothing else is on, else the next time they talk to it.</summary>
    void OnShowReady(ListeningItem show)
    {
        var ask = $"The show the driver asked for, \"{show.Title}\", is ready. Tell them in one short sentence and ask whether to play it now. If yes, call listen with action play_show.";
        if (_live is { } live && !Listening.Wanted) live.Brief(ask);
        else LitosNotice($"Your show \"{show.Title}\" is ready. Say if you'd like to hear it.");
        Changed?.Invoke();
    }

    void OnShowFailed(string why)
    {
        ShowProblem = why;
        Log.Write($"The show couldn't be made: {why}");
        if (_live is not null) LitosNotice($"The show couldn't be made: {why}");
        Changed?.Invoke();
    }

    /// <summary>Why the last show couldn't be made, for the Listen screen.</summary>
    public string? ShowProblem { get; private set; }

    /// <summary>Makes a show asked for on the Listen screen.</summary>
    public void MakeAShow(ShowRequest request)
    {
        ShowProblem = null;
        MakeShow.Start(request);
        Changed?.Invoke();
    }

    /// <summary>Plays from the Listen screen; starts a drive if none is on, so the driver can break in.</summary>
    public void PlayNow(ListeningItem item, double? at = null)
    {
        Listening.Play(item, at);
        if (!Driving) StartDrive();
    }

    PhoneLitos NewLitos() => new(new PhoneLitosOptions
    {
        DataFolder = LitosFolder,
        Lists = PhoneReminders.Lists(_ctx),
        Key = LitosKeyStore.Get,
        Model = () => Settings.LitosProvider.Length > 0 ? new LitosModel(Settings.LitosProvider, Settings.LitosModel) : null,
        MoreTools = LitosTools,
        SharedFiles = () => Shared?.Files ?? [],
        Notice = LitosNotice,
        Log = Log.Write,
    });

    /// <summary>The model Litos uses now, for Settings: "Gemini: gemini-flash-latest", or why there is none.</summary>
    public async Task<string> LitosModelLabelAsync()
    {
        try
        {
            return await Litos.ModelAsync(CancellationToken.None) is { } m ? $"{ChatProviders.Name(m.Provider)}: {m.Model}" : "None: Litos needs a key for one of these providers.";
        }
        catch (Exception ex)
        {
            return $"Couldn't check ({ex.Message}).";
        }
    }

    /// <summary>The provider's current list of text models, for Settings' model choice.</summary>
    public async Task<(IReadOnlyList<string> Models, string? Problem)> LitosModelsAsync(string provider)
    {
        if (LitosKeyStore.Get(provider) is not { } key) return ([], "No key.");
        try
        {
            var models = await ChatProviders.Create(provider, key).ListModelsAsync(CancellationToken.None);
            return ([.. models.Select(m => m.Id).Order(StringComparer.Ordinal)], null);
        }
        catch (Exception ex)
        {
            Log.Write($"{ChatProviders.Name(provider)} model list failed: {ex.Message}");
            return ([], ex.Message);
        }
    }

    // ---------- the backup file (§4.10) ----------

    /// <summary>Seals keys, settings, memory, history, the journal, lists and reminders into one file; the answer is its path, for sharing.</summary>
    public string BackUp(string passphrase)
    {
        var entries = new Dictionary<string, byte[]>
        {
            ["keys.json"] = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(LitosKeyStore.All),
            ["settings.json"] = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Settings),
            ["lists.json"] = System.Text.Encoding.UTF8.GetBytes(PhoneReminders.Lists(_ctx).Snapshot()),
            ["memory.db"] = PhoneBackup.ReadDatabase(Path.Combine(LitosFolder, "memory.db")),
            ["history.db"] = PhoneBackup.ReadDatabase(Path.Combine(LitosFolder, "history.db")),
            ["journal.db"] = PhoneBackup.ReadDatabase(Path.Combine(LitosFolder, "journal.db")),
        };
        var grills = Path.Combine(LitosFolder, "grill");
        if (Directory.Exists(grills))
            foreach (var file in Directory.EnumerateFiles(grills, "*.json")) entries["grill/" + Path.GetFileName(file)] = File.ReadAllBytes(file);
        var path = Path.Combine(FileSystem.CacheDirectory, $"Litos backup {DateTime.Now:yyyy-MM-dd}" + PhoneBackup.Extension);
        File.WriteAllBytes(path, PhoneBackup.Seal(entries, passphrase));
        Log.Write($"Backup made ({new FileInfo(path).Length:N0} bytes, {LitosKeyStore.All.Count} keys).");
        return path;
    }

    /// <summary>Puts back everything in a backup file. Not during a drive: Litos is closed and opened again around it.</summary>
    public async Task<string> RestoreAsync(byte[] file, string passphrase)
    {
        if (Driving) return "Stop the drive first.";
        var entries = PhoneBackup.Open(file, passphrase); // a wrong passphrase stops here, before anything changes
        if (entries.TryGetValue("keys.json", out var keys))
            foreach (var (name, key) in System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(keys) ?? [])
                if (LitosKeyStore.Names.Contains(name)) await LitosKeyStore.SaveAsync(name, key);
        if (entries.TryGetValue("settings.json", out var settings) && System.Text.Json.JsonSerializer.Deserialize<VoiceSettings>(settings) is { } restored)
            SaveSettings(restored);
        if (entries.TryGetValue("lists.json", out var lists)) PhoneReminders.Lists(_ctx).Restore(System.Text.Encoding.UTF8.GetString(lists));
        Litos.Dispose();
        foreach (var db in new[] { "memory.db", "history.db", "journal.db" })
            if (entries.TryGetValue(db, out var bytes) && bytes.Length > 0)
            {
                var path = Path.Combine(LitosFolder, db);
                foreach (var extra in new[] { "-wal", "-shm", "-journal" }) File.Delete(path + extra);
                File.WriteAllBytes(path, bytes);
            }
        foreach (var (name, bytes) in entries.Where(e => e.Key.StartsWith("grill/", StringComparison.Ordinal)))
        {
            var folder = Directory.CreateDirectory(Path.Combine(LitosFolder, "grill")).FullName;
            File.WriteAllBytes(Path.Combine(folder, Path.GetFileName(name)), bytes);
        }
        Litos = NewLitos();
        PhoneReminders.Arm(_ctx);
        Log.Write("Backup restored.");
        Changed?.Invoke();
        var memories = await Litos.Memory.CountAsync();
        _ = Task.Run(() => Litos.Journal.EmbedMissingAsync());
        return $"Restored: {LitosKeyStore.All.Count} keys, your settings, lists and reminders, {memories} memories and {Litos.Journal.Count()} journal entries.";
    }

    /// <summary>The app's tools for Litos beyond its own: the shared files, and making files.</summary>
    IReadOnlyList<global::Litos.Agent.Tools.ITool> LitosTools() => [new SharedFilesTool(() => Shared.Files), MakeShow, .. _making.Tools()];

    /// <summary>A background job finished: the drive says it, or the next drive does.</summary>
    void LitosNotice(string text)
    {
        if (_live is { } live) live.Notify(text);
        else _noticesForNextDrive.Enqueue(text);
    }

    /// <summary>Saves the conversation so far to Litos's history and runs its memory pass, in the background.</summary>
    async Task PassAsync(string journey, JourneyLedger ledger, bool driveEnded = false)
    {
        try
        {
            Litos.SaveLines(journey, ledger.Lines);
            if (Litos.HasModel)
            {
                await Litos.MemoryPassAsync(journey);
                if (driveEnded) await Litos.PrepareBriefingAsync(); // the drive's journal entries are in: ready for the next drive's briefing
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Memory pass failed: {ex.GetType().Name}: {ex.Message}");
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
        if (Listening is { Wanted: true, Current.IsShow: true }) options = options with { GeminiVoice = ShowHosts.MayaGemini }; // Maya answers in her own voice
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

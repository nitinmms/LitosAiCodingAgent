using Android.App;
using Android.Content;
using Android.Media;
using Android.Media.Session;
using Android.OS;
using Android.Speech;
using Android.Speech.Tts;
using Android.Views;
using Java.Util;
using TextToSpeech = Android.Speech.Tts.TextToSpeech;
using Encoding = Android.Media.Encoding;
using Litos.VoiceDrive.Core.WakeWord;

namespace Litos.VoiceDrive.AudioSpike;

/// <summary>
/// Step 0 car audio spike. Answers three questions in the user's own car:
/// (a) does SpeechRecognizer hear the car microphone in Bluetooth hands-free mode,
/// (b) does a steering-wheel button reach our MediaSession while hands-free audio is on,
/// (c) does a hands-free wake-word loop (no touching the phone) survive 20 minutes with the screen locked,
/// and which microphone (phone or car) can hear the wake word while the car plays music.
/// Throwaway code: everything runs on the main thread, nothing is clever.
/// </summary>
public sealed class AudioSpike
{
    public static AudioSpike Instance { get; } = new();

    readonly Handler _main = new(Looper.MainLooper!);
    Context _ctx = null!;
    AudioManager _audio = null!;
    TextToSpeech? _tts;
    bool _ttsReady;
    SpeechRecognizer? _recognizer;
    MediaSession? _session;
    AudioTrack? _silence;
    Action<string>? _afterSpeak;
    CommunicationDeviceListener? _deviceListener;
    WakeListener? _wakeListener;
    public const string WakeModel = "hey_jarvis_v0.1.onnx";
    public const string WakeWordSpoken = "Hey Jarvis";

    // Loop state
    bool _loopRunning;
    DateTime _loopStarted, _loopEnds, _lastHeard;
    int _heard, _heardWhileLocked, _errors;
    readonly Dictionary<string, int> _errorCounts = new();
    TimeSpan _longestSilence;

    public event Action? Changed;
    public bool LoopRunning => _loopRunning;
    public string LogPath => Path.Combine(_ctx.FilesDir!.AbsolutePath, "audio-spike.log");
    public List<string> Lines { get; } = new();

    public void Init(Context ctx)
    {
        if (_audio is not null) return;
        _ctx = ctx.ApplicationContext!;
        _audio = (AudioManager)_ctx.GetSystemService(Context.AudioService)!;
        Log($"--- spike started. Android {Build.VERSION.Release} (API {(int)Build.VERSION.SdkInt}), {Build.Manufacturer} {Build.Model}");
        var recognizer = Android.Provider.Settings.Secure.GetString(_ctx.ContentResolver, "voice_recognition_service");
        Log($"Speech recognizer service: {recognizer ?? "(not readable)"}; on-device recognizer available: "
            + (OperatingSystem.IsAndroidVersionAtLeast(31) ? SpeechRecognizer.IsOnDeviceRecognitionAvailable(_ctx).ToString() : "n/a"));
        var power = (PowerManager)_ctx.GetSystemService(Context.PowerService)!;
        Log(power.IsIgnoringBatteryOptimizations(_ctx.PackageName)
            ? "Battery: unrestricted (good for the 20-minute test)."
            : "Battery: OPTIMISED. The phone may put the app to sleep with the screen locked. Tap App settings, then Battery, and choose Unrestricted (or turn optimisation off).");
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            _deviceListener = new CommunicationDeviceListener(d => Log($"Communication device changed → {Describe(d)}"));
            _audio.AddOnCommunicationDeviceChangedListener(_ctx.MainExecutor!, _deviceListener);
        }
        _ = LoadWakeWordEngineAsync();
        _tts = new TextToSpeech(_ctx, new TtsInit(status =>
        {
            _ttsReady = status == OperationResult.Success;
            Log(_ttsReady ? $"Text to speech ready (engine {_tts?.DefaultEngine})." : $"Text to speech failed to start: {status}");
            if (_ttsReady)
            {
                _tts!.SetAudioAttributes(new AudioAttributes.Builder()
                    .SetUsage(AudioUsageKind.VoiceCommunication)!
                    .SetContentType(AudioContentType.Speech)!
                    .Build()!);
                _tts.SetOnUtteranceProgressListener(new TtsProgress(this));
            }
        }));
    }

    // ---------- logging ----------

    public void Log(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff}  {message}";
        Android.Util.Log.Info("AudioSpike", line);
        lock (Lines) { Lines.Add(line); if (Lines.Count > 500) Lines.RemoveAt(0); }
        try { File.AppendAllText(LogPath, line + "\n"); } catch { }
        Changed?.Invoke();
    }

    public string ReadLog() => File.Exists(LogPath) ? File.ReadAllText(LogPath) : "";

    public void ClearLog()
    {
        try { File.Delete(LogPath); } catch { }
        lock (Lines) Lines.Clear();
        Log("Log cleared.");
    }

    // ---------- 1. route audio to the car (hands-free) ----------

    public void RouteToCar()
    {
        _audio.Mode = Mode.InCommunication;
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            var devices = _audio.AvailableCommunicationDevices;
            Log("Available communication devices: " + string.Join(", ", devices.Select(Describe)));
            var sco = devices.FirstOrDefault(d => d.Type == AudioDeviceType.BluetoothSco);
            if (sco is null)
            {
                Log("No Bluetooth hands-free device found. Is the phone connected to the car (calls/phone audio enabled)?");
                return;
            }
            var ok = _audio.SetCommunicationDevice(sco);
            Log($"SetCommunicationDevice({Describe(sco)}) → {ok}. Now: {Describe(_audio.CommunicationDevice)}");
        }
        else
        {
#pragma warning disable CA1422
            _audio.StartBluetoothSco();
            _audio.BluetoothScoOn = true;
#pragma warning restore CA1422
            Log("Started Bluetooth SCO (pre-Android 12 path).");
        }
    }

    public void ReleaseRoute()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) _audio.ClearCommunicationDevice();
        else
        {
#pragma warning disable CA1422
            _audio.BluetoothScoOn = false;
            _audio.StopBluetoothSco();
#pragma warning restore CA1422
        }
        _audio.Mode = Mode.Normal;
        Log("Audio route released (mode normal).");
    }

    // ---------- 2. speak ----------

    public void Speak(string text, Action<string>? after = null)
    {
        if (!_ttsReady) { Log("Text to speech not ready yet."); after?.Invoke("not-ready"); return; }
        _afterSpeak = after;
        var id = Guid.NewGuid().ToString("N");
        Log($"Speaking: \"{text}\"");
        _tts!.Speak(text, QueueMode.Flush, null, id);
    }

    sealed class TtsProgress(AudioSpike spike) : UtteranceProgressListener
    {
        public override void OnStart(string? utteranceId) { }
        public override void OnDone(string? utteranceId) => spike._main.Post(() => spike.SpeakFinished("done"));
        [Obsolete] public override void OnError(string? utteranceId) => spike._main.Post(() => spike.SpeakFinished("error"));
        public override void OnError(string? utteranceId, TextToSpeechError errorCode) => spike._main.Post(() => spike.SpeakFinished($"error {errorCode}"));
    }

    void SpeakFinished(string outcome)
    {
        Log($"Finished speaking ({outcome}).");
        var next = _afterSpeak; _afterSpeak = null;
        next?.Invoke(outcome);
    }

    // ---------- 3. listen ----------

    public void ListenOnce(Action<string?, string?>? after = null)
    {
        if (!SpeechRecognizer.IsRecognitionAvailable(_ctx)) { Log("Speech recognition is not available on this phone."); after?.Invoke(null, "unavailable"); return; }
        // Reuse one recognizer: destroying and recreating it every time made the next start fail with
        // ServerDisconnected (car log, 2026-12-15). It is only recreated after an error that breaks it.
        _recognizer ??= SpeechRecognizer.CreateSpeechRecognizer(_ctx)!;
        var started = DateTime.Now;
        _recognizer.SetRecognitionListener(new Listener(this, started, after));
        var intent = new Intent(RecognizerIntent.ActionRecognizeSpeech);
        intent.PutExtra(RecognizerIntent.ExtraLanguageModel, RecognizerIntent.LanguageModelFreeForm);
        intent.PutExtra(RecognizerIntent.ExtraPartialResults, true);
        intent.PutExtra(RecognizerIntent.ExtraLanguage, Java.Util.Locale.Default!.ToLanguageTag());
        _recognizer.StartListening(intent);
        Log("Listening…");
    }

    public void StopListening()
    {
        _recognizer?.Cancel();
        _recognizer?.Destroy();
        _recognizer = null;
    }

    sealed class Listener(AudioSpike spike, DateTime started, Action<string?, string?>? after) : Java.Lang.Object, IRecognitionListener
    {
        bool _done;
        public void OnReadyForSpeech(Bundle? @params)
        {
            spike.Log($"Ready for speech after {(DateTime.Now - started).TotalMilliseconds:0} ms. Recording from: {spike.RecordingDevices()}");
        }
        public void OnBeginningOfSpeech() => spike.Log("Speech started. Recording from: " + spike.RecordingDevices());
        public void OnRmsChanged(float rmsdB) { }
        public void OnBufferReceived(byte[]? buffer) { }
        public void OnEndOfSpeech() => spike.Log("Speech ended.");
        public void OnPartialResults(Bundle? partialResults)
        {
            var text = partialResults?.GetStringArrayList(SpeechRecognizer.ResultsRecognition)?.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(text)) spike.Log($"  partial: {text}");
        }
        public void OnResults(Bundle? results)
        {
            if (_done) return; _done = true;
            var text = results?.GetStringArrayList(SpeechRecognizer.ResultsRecognition)?.FirstOrDefault();
            spike.Log($"Heard: \"{text}\" ({(DateTime.Now - started).TotalSeconds:0.0} s after starting)");
            after?.Invoke(text, null);
        }
        public void OnError(SpeechRecognizerError error)
        {
            if (_done) return; _done = true;
            spike.Log($"Recognizer error: {error}");
            if (error is not (SpeechRecognizerError.NoMatch or SpeechRecognizerError.SpeechTimeout))
            {
                spike._recognizer?.Destroy();
                spike._recognizer = null;
            }
            after?.Invoke(null, error.ToString());
        }
        public void OnEvent(int eventType, Bundle? @params) { }
    }

    /// <summary>Which input device(s) any app is recording from right now: the proof that it's the car mic, not the phone's.</summary>
    string RecordingDevices()
    {
        var configs = _audio.ActiveRecordingConfigurations;
        if (configs is null || configs.Count == 0) return "(no active recording visible)";
        return string.Join("; ", configs.Select(c => $"{c.ClientAudioSource} via {Describe(c.AudioDevice)}"));
    }

    // ---------- 4. steering-wheel / media buttons ----------

    public void StartMediaButtons()
    {
        if (_session is null)
        {
            _session = new MediaSession(_ctx, "LitosAudioSpike");
            _session.SetCallback(new SessionCallback(this));
        }
        _session.SetPlaybackState(new PlaybackState.Builder()
            .SetActions(PlaybackState.ActionPlay | PlaybackState.ActionPause | PlaybackState.ActionPlayPause
                        | PlaybackState.ActionSkipToNext | PlaybackState.ActionSkipToPrevious | PlaybackState.ActionStop)!
            .SetState(PlaybackStateCode.Playing, 0, 1f)!
            .Build()!);
        _session.Active = true;
        PlaySilence();
        Log("Media session active. Press steering-wheel buttons (play/pause, next, voice, call/answer, hang up) and watch for 'Button:' lines.");
    }

    public void StopMediaButtons()
    {
        if (_session is null) return;
        _session.Active = false;
        _session.Release();
        _session = null;
        Log("Media session stopped.");
    }

    /// <summary>Android sends media buttons to the app that last played media, so play half a second of silence.</summary>
    void PlaySilence()
    {
        _silence?.Release();
        const int rate = 16000;
        var samples = new short[rate / 2];
        _silence = new AudioTrack.Builder()
            .SetAudioAttributes(new AudioAttributes.Builder().SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Music)!.Build()!)!
            .SetAudioFormat(new AudioFormat.Builder().SetEncoding(Encoding.Pcm16bit)!.SetSampleRate(rate)!.SetChannelMask(ChannelOut.Mono)!.Build()!)!
            .SetTransferMode(AudioTrackMode.Static)!
            .SetBufferSizeInBytes(samples.Length * 2)!
            .Build()!;
        _silence.Write(samples, 0, samples.Length);
        _silence.Play();
    }

    sealed class SessionCallback(AudioSpike spike) : MediaSession.Callback
    {
        public override bool OnMediaButtonEvent(Intent mediaButtonIntent)
        {
#pragma warning disable CA1422, CS0618
            var key = mediaButtonIntent.GetParcelableExtra(Intent.ExtraKeyEvent) as KeyEvent;
#pragma warning restore CA1422, CS0618
            if (key is not null)
                spike.Log($"Button: {key.KeyCode} {key.Action} (repeat {key.RepeatCount}){(spike._loopRunning ? " [during loop]" : "")}");
            else
                spike.Log("Button: media button intent with no key event");
            return true; // handled: we only want to see what arrives
        }
        public override void OnPlay() => spike.Log("Button → OnPlay");
        public override void OnPause() => spike.Log("Button → OnPause");
        public override void OnSkipToNext() => spike.Log("Button → OnSkipToNext");
        public override void OnSkipToPrevious() => spike.Log("Button → OnSkipToPrevious");
        public override void OnStop() => spike.Log("Button → OnStop");
    }

    // ---------- 4b. car voice / call button (Bluetooth "start voice assistant") ----------

    public void OnLaunchIntent(Intent? intent)
    {
        var action = intent?.Action;
        if (action is null || action == Intent.ActionMain) return;
        Log($"Button: car asked for a voice assistant ({action}) {ScreenState()}");
        if (_loopRunning) return; // the loop owns the microphone; the log line is the result
        RouteToCar();
        _main.PostDelayed(() => Speak("Yes?", _ => ListenOnce()), 1200);
    }

    async Task LoadWakeWordEngineAsync()
    {
        try
        {
            var started = DateTime.Now;
            async Task<byte[]> Read(string name)
            {
                await using var stream = await FileSystem.OpenAppPackageFileAsync(name);
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy);
                return copy.ToArray();
            }
            var mel = await Read("melspectrogram.onnx");
            var embedding = await Read("embedding_model.onnx");
            var wake = await Read(WakeModel);
            var detector = await Task.Run(() => new WakeWordDetector(mel, embedding, wake));
            _wakeListener = new WakeListener(detector, Log);
            Log($"Wake-word engine loaded ({WakeModel}) in {(DateTime.Now - started).TotalMilliseconds:0} ms.");
        }
        catch (Exception ex)
        {
            Log($"Wake-word engine failed to load: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ---------- 5. hands-free wake-word loop ----------
    //
    // The real app must never need a touch once started: it waits for the wake word, answers, and goes
    // back to waiting. This loop is that flow with an echo in place of the agent:
    //   wait for wake word → (switch to car hands-free) → "Yes?" → listen → "I heard …" → back to waiting.
    // "Litos, what's the March total" in one breath skips the "Yes?".
    // The wake word is spotted by the ordinary speech recognizer, matched against a list of spellings it
    // tends to produce for "Litos"; the log keeps every raw transcript so the list can be tuned.
    // A dedicated wake-word engine (Porcupine / openWakeWord) is a step 3 decision; this spike answers
    // whether the car + phone audio path supports always-listening at all, and with which microphone.

    /// <summary>Phone / Car: the speech recognizer listens for the wake word (beeps, dips music).
    /// Engine: openWakeWord on the phone mic listens silently; the recognizer only runs after a wake.</summary>
    public enum WakeMic { Phone, Car, Engine }

    public string[] WakePhrases { get; set; } =
        ["litos", "leto's", "letos", "leto", "lytos", "lightos", "light os", "leetos", "lito's", "lido's", "lotus", "le toss", "lee toss"];

    WakeMic _wakeMic;
    int _wakes, _commands, _wakeChecks;

    public void StartLoop(TimeSpan length, WakeMic wakeMic)
    {
        if (_loopRunning) return;
        if (wakeMic == WakeMic.Engine && _wakeListener is null) { Log("The wake-word engine isn't loaded (see the log above)."); return; }
        _loopRunning = true;
        _wakeMic = wakeMic;
        _loopStarted = _lastHeard = DateTime.Now;
        _loopEnds = _loopStarted + length;
        _heard = _heardWhileLocked = _errors = _wakes = _commands = _wakeChecks = 0;
        _errorCounts.Clear();
        _longestSilence = TimeSpan.Zero;
        Log($"=== Wake-word loop started for {length.TotalMinutes:0} minutes, waiting on the {wakeMic} microphone. "
            + "Lock the screen. Say \"Litos\" (then your question) now and then; say \"Litos, stop test\" to end. ===");
        LoopService.Start(_ctx);
        if (wakeMic == WakeMic.Car) RouteToCar(); else ReleaseRoute();
        _main.PostDelayed(WaitForWake, 1500);
    }

    public void StopLoop(string why)
    {
        if (!_loopRunning) return;
        _loopRunning = false;
        _wakeListener?.Stop();
        StopListening();
        LoopService.Stop(_ctx);
        var ran = DateTime.Now - _loopStarted;
        Log($"=== Loop stopped ({why}) after {ran:mm\\:ss}. Wake checks {_wakeChecks}, wakes {_wakes}, commands heard {_commands} "
            + $"(of which {_heardWhileLocked} while locked), recognizer errors {_errors}: "
            + string.Join(", ", _errorCounts.Select(kv => $"{kv.Key} ×{kv.Value}"))
            + $". Longest gap between wakes {_longestSilence:mm\\:ss}. ===");
        Changed?.Invoke();
    }

    void WaitForWake()
    {
        if (!_loopRunning) return;
        if (DateTime.Now >= _loopEnds) { Converse(() => Speak("Twenty minutes are up. The test is finished.", _ => StopLoop("time up"))); return; }
        _wakeChecks++;
        if (_wakeMic == WakeMic.Engine)
        {
            _wakeListener!.Start(score => _main.Post(() => OnEngineWake(score)));
            return;
        }
        ListenOnce((text, error) =>
        {
            if (!_loopRunning) return;
            if (text is null)
            {
                CountError(error);
                _main.PostDelayed(WaitForWake, _recognizer is null ? 600 : 200); // nobody talking is normal: listen again (a little later if the recognizer had to be reset)
                return;
            }
            var rest = AfterWakeWord(text);
            if (rest is null) { Log($"  (no wake word in \"{text}\")"); _main.Post(WaitForWake); return; }

            _wakes++;
            var gap = DateTime.Now - _lastHeard;
            if (gap > _longestSilence) _longestSilence = gap;
            _lastHeard = DateTime.Now;
            Log($"[wake {_wakes}] {ScreenState()}, heard \"{text}\"");
            if (rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2) Converse(() => Answer(rest));
            else Converse(() => Speak("Yes?", _ => ListenOnce((command, err) =>
            {
                if (command is null) { CountError(err); Speak("Sorry, I didn't catch that.", _ => BackToWaiting()); }
                else Answer(command);
            })));
        });
    }

    /// <summary>
    /// The engine heard the wake word. Start the recognizer straight away on the phone mic so "Hey Jarvis, what time is it"
    /// works in one breath; if nothing follows, ask "Yes?" on the car speakers and listen again.
    /// </summary>
    void OnEngineWake(float score)
    {
        _wakeListener!.Stop(); // releases the microphone before the recognizer takes it
        if (!_loopRunning) return;
        _wakes++;
        var gap = DateTime.Now - _lastHeard;
        if (gap > _longestSilence) _longestSilence = gap;
        _lastHeard = DateTime.Now;
        Log($"[wake {_wakes}] {ScreenState()}, engine score {score:0.00}");
        ListenOnce((text, error) =>
        {
            if (!_loopRunning) return;
            if (!string.IsNullOrWhiteSpace(text)) { Converse(() => Answer(text)); return; }
            if (error is not null) CountError(error);
            Converse(() => Speak("Yes?", _ => ListenOnce((command, err) =>
            {
                if (command is null) { CountError(err); Speak("Sorry, I didn't catch that.", _ => BackToWaiting()); }
                else Answer(command);
            })));
        });
    }

    /// <summary>Text after the wake word, "" when the wake word was said alone, null when it wasn't said.</summary>
    string? AfterWakeWord(string text)
    {
        var lower = text.ToLowerInvariant();
        foreach (var phrase in WakePhrases)
        {
            var at = lower.IndexOf(phrase, StringComparison.Ordinal);
            if (at >= 0) return text[(at + phrase.Length)..].Trim(' ', ',', '.', '?', '!');
        }
        return null;
    }

    void Answer(string command)
    {
        _commands++;
        if (ScreenState().Contains("locked")) _heardWhileLocked++;
        Log($"[command {_commands}] \"{command}\", route {Describe(CurrentCommunicationDevice())}");
        if (command.Contains("stop test", StringComparison.OrdinalIgnoreCase)) { Speak("Stopping the test.", _ => StopLoop("said stop test")); return; }
        Speak($"I heard: {command}", _ => BackToWaiting());
    }

    /// <summary>Run a spoken exchange on the car's hands-free audio, switching to it first if waiting used the phone mic.</summary>
    void Converse(Action exchange)
    {
        if (_wakeMic == WakeMic.Car) { exchange(); return; }
        var switching = DateTime.Now;
        RouteToCar();
        // Give the car a moment to open the hands-free link before the first word, or it gets clipped.
        _main.PostDelayed(() => { Log($"  switched to car audio in {(DateTime.Now - switching).TotalMilliseconds:0} ms (fixed wait)"); exchange(); }, 1200);
    }

    void BackToWaiting()
    {
        if (_wakeMic != WakeMic.Car) ReleaseRoute();
        _main.PostDelayed(WaitForWake, 300);
    }

    void CountError(string? error)
    {
        _errors++;
        _errorCounts[error ?? "?"] = _errorCounts.GetValueOrDefault(error ?? "?") + 1;
    }

    string ScreenState()
    {
        var power = (PowerManager)_ctx.GetSystemService(Context.PowerService)!;
        var keyguard = (KeyguardManager)_ctx.GetSystemService(Context.KeyguardService)!;
        return $"screen {(power.IsInteractive ? "on" : "off")}, {(keyguard.IsKeyguardLocked ? "locked" : "unlocked")}";
    }

    AudioDeviceInfo? CurrentCommunicationDevice() =>
        OperatingSystem.IsAndroidVersionAtLeast(31) ? _audio.CommunicationDevice : null;

    // ---------- helpers ----------

    public string Status()
    {
        var route = OperatingSystem.IsAndroidVersionAtLeast(31) ? Describe(_audio.CommunicationDevice) : "(pre-Android 12)";
        var loop = _loopRunning ? $"loop running ({_wakeMic} mic), {(_loopEnds - DateTime.Now):mm\\:ss} left, wakes {_wakes}" : "loop stopped";
        return $"mode {_audio.Mode}, route {route}, media session {(_session?.Active == true ? "on" : "off")}, {loop}";
    }

    static string Describe(AudioDeviceInfo? d) =>
        d is null ? "(none)" : $"{d.Type} \"{d.ProductName}\"";

    sealed class TtsInit(Action<OperationResult> onInit) : Java.Lang.Object, TextToSpeech.IOnInitListener
    {
        public void OnInit(OperationResult status) => onInit(status);
    }

    sealed class CommunicationDeviceListener(Action<AudioDeviceInfo?> changed) : Java.Lang.Object, AudioManager.IOnCommunicationDeviceChangedListener
    {
        public void OnCommunicationDeviceChanged(AudioDeviceInfo? device) => changed(device);
    }
}

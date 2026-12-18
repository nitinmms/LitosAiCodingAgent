using System.Collections.Concurrent;
using Android.Content;
using Android.Media;
using Android.OS;
using Android.Speech;
using Android.Speech.Tts;
using Litos.VoiceDrive.Core.Drive;
using Litos.VoiceDrive.Core.WakeWord;
using TextToSpeech = Android.Speech.Tts.TextToSpeech;

namespace Litos.VoiceDrive;

/// <summary>
/// <see cref="IVoiceIo"/> on Android, as proven in the car audio test (docs/ReadMe_VoiceDrive.md §13.2):
/// openWakeWord on the phone mic while waiting; SpeechRecognizer for the question; TextToSpeech with
/// voice-call audio attributes, so it follows the car's hands-free link when that is on.
/// </summary>
sealed class AndroidVoiceIo : IVoiceIo, IDisposable
{
    readonly Context _ctx;
    readonly AudioManager _audio;
    readonly WakeWordDetector _detector;
    readonly CarWatcher _car;
    readonly Func<VoiceSettings> _settings;
    readonly Action<string> _log;
    readonly TextToSpeech _tts;
    readonly TaskCompletionSource<bool> _ttsReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly ConcurrentDictionary<string, TaskCompletionSource> _utterances = new();
    readonly ToneGenerator _tones = new(Android.Media.Stream.VoiceCall, 70);
    SpeechRecognizer? _recognizer; // main thread only
    bool _carOn;

    public AndroidVoiceIo(Context ctx, WakeWordDetector detector, CarWatcher car, Func<VoiceSettings> settings, Action<string> log)
    {
        _ctx = ctx;
        _audio = (AudioManager)ctx.GetSystemService(Context.AudioService)!;
        _detector = detector;
        _car = car;
        _settings = settings;
        _log = log;
        _tts = new TextToSpeech(ctx, new TtsInit(status =>
        {
            if (status != OperationResult.Success)
            {
                _log($"Text to speech failed to start: {status}");
                _ttsReady.TrySetResult(false);
                return;
            }
            _tts!.SetAudioAttributes(new AudioAttributes.Builder()
                .SetUsage(AudioUsageKind.VoiceCommunication)!
                .SetContentType(AudioContentType.Speech)!
                .Build()!);
            _tts.SetOnUtteranceProgressListener(new TtsProgress(this));
            _ttsReady.TrySetResult(true);
        }));
    }

    // ---------- waiting for the wake word ----------

    public async Task WaitForWakeWordAsync(CancellationToken ct)
    {
        while (true)
        {
            var onlyInCar = _settings().OnlyInCar;
            if (onlyInCar && !_car.Connected)
            {
                _log("Waiting for the car to connect before listening.");
                await _car.WaitConnectedAsync(ct);
                _log($"Car connected: {_car.CarName}.");
            }

            var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var listener = new WakeListener(_detector, _settings().WakeThreshold, _log);
            using var stop = ct.Register(() =>
            {
                listener.Stop();
                heard.TrySetCanceled(ct);
            });
            listener.Start(_ => heard.TrySetResult(), ex => heard.TrySetException(ex));

            using var carGone = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var disconnected = onlyInCar ? _car.WaitDisconnectedAsync(carGone.Token) : Task.Delay(Timeout.Infinite, carGone.Token);
            var first = await Task.WhenAny(heard.Task, disconnected);
            carGone.Cancel();
            listener.Stop();
            if (first == heard.Task)
            {
                await heard.Task;
                return;
            }
            ct.ThrowIfCancellationRequested();
            _log("Car disconnected: stopped listening for the wake word.");
        }
    }

    // ---------- speech hints ----------

    IReadOnlyList<string> _speechHints = [];

    public void UseSpeechHints(IReadOnlyList<string> hints) => Volatile.Write(ref _speechHints, hints);

        // ---------- barge-in ----------

    const float BargeInMargin = 0.15f;

    /// <summary>
    /// The wake word while Litos is talking or working (docs/ReadMe_VoiceDriveConversation.md §5.4). Read from the
    /// VoiceCommunication input, which during the hands-free call applies Android's echo cancellation to Litos's own
    /// voice; Litos never says "Hey Jarvis" itself, and a slightly higher threshold than usual keeps what echo is left
    /// from setting it off.
    /// </summary>
    public async Task WaitForBargeInAsync(CancellationToken ct)
    {
        var settings = _settings();
        if (!settings.InterruptByVoice)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return;
        }
        var threshold = Math.Min(settings.WakeThreshold + BargeInMargin, 0.9f);
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = new WakeListener(_detector, threshold, _log, AudioSource.VoiceCommunication);
        listener.Start(_ => heard.TrySetResult(), ex => heard.TrySetException(ex));
        try
        {
            await heard.Task.WaitAsync(ct);
        }
        finally
        {
            listener.Stop(); // joins the thread: the microphone is free for SpeechRecognizer afterwards
        }
    }

    // ---------- listening for the question ----------

    /// <summary>
    /// One listen for a question. If Android's recogniser fails before any speech (the 2026-12-16 car test had a
    /// "Client" error four seconds after the wake word), it is tried once more on a fresh recogniser, quietly,
    /// rather than making the user start again. After speech has begun a retry would miss the words, so it isn't.
    /// </summary>
    public async Task<string?> ListenAsync(ListenFrom from, TimeSpan startTimeout, CancellationToken ct)
    {
        var (text, error, spoke) = await ListenOnceAsync(startTimeout, ct);
        if (error is { } failed && !spoke && Retriable(failed))
        {
            _log($"Speech recognizer error {failed} before any speech: listening again.");
            await Task.Delay(300, ct);
            (text, error, spoke) = await ListenOnceAsync(startTimeout, ct);
            if (error is { } again) _log($"Speech recognizer error again: {again}.");
        }
        // An error before any speech, even after the retry: recognition can't start, which the driver should hear
        // about rather than "Sorry, I didn't catch that" (2026-12-17).
        if (error is { } final && !spoke) throw new SpeechUnavailableException(final.ToString());
        _log(text is null ? $"Heard nothing ({from})." : $"Heard ({from}): \"{text}\"");
        return text;
    }

    static bool Retriable(SpeechRecognizerError error) => error is SpeechRecognizerError.Client or SpeechRecognizerError.RecognizerBusy
        or SpeechRecognizerError.Server or SpeechRecognizerError.Network or SpeechRecognizerError.NetworkTimeout;

    async Task<(string? Text, SpeechRecognizerError? Error, bool Spoke)> ListenOnceAsync(TimeSpan startTimeout, CancellationToken ct)
    {
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        SpeechRecognizerError? failure = null;
        var language = _settings().Language;
        var quickEnd = _settings().QuickEndOfSpeech;
        var partial = (Text: (string?)null, At: DateTime.MinValue);
        var partialGate = new object();
        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            _recognizer ??= SpeechRecognizer.CreateSpeechRecognizer(_ctx)!;
            _recognizer.SetRecognitionListener(new Listener(
                onStarted: () => started = true,
                onPartial: text =>
                {
                    if (!string.IsNullOrWhiteSpace(text)) lock (partialGate) partial = (text, DateTime.UtcNow);
                },
                onDone: text => result.TrySetResult(string.IsNullOrWhiteSpace(text) ? null : text),
                onError: error =>
                {
                    if (error is not (SpeechRecognizerError.NoMatch or SpeechRecognizerError.SpeechTimeout))
                    {
                        failure = error;
                        _log($"Speech recognizer error: {error}");
                        _recognizer?.Destroy();
                        _recognizer = null;
                    }
                    result.TrySetResult(null);
                }));
            var intent = new Intent(RecognizerIntent.ActionRecognizeSpeech);
            intent.PutExtra(RecognizerIntent.ExtraLanguageModel, RecognizerIntent.LanguageModelFreeForm);
            intent.PutExtra(RecognizerIntent.ExtraLanguage, language);
            intent.PutExtra(RecognizerIntent.ExtraPartialResults, quickEnd);
            // Names from the conversation so far, e.g. "NIFT Raebareli" (Android 13+; recognisers that don't take
            // biasing strings ignore them).
            var hints = Volatile.Read(ref _speechHints);
            if (hints.Count > 0 && OperatingSystem.IsAndroidVersionAtLeast(33))
                intent.PutStringArrayListExtra("android.speech.extra.BIASING_STRINGS", hints.Take(50).ToList());
            _recognizer.StartListening(intent);
        });

        // The recognizer itself gives up after several seconds of silence; this makes the window the caller asked for.
        // A second is added for the recognizer to get going (it takes 0.2–0.5 s in the car test).
        _ = Task.Delay(startTimeout + TimeSpan.FromSeconds(1), ct).ContinueWith(t =>
        {
            if (t.IsCanceled || started || result.Task.IsCompleted) return;
            MainThread.BeginInvokeOnMainThread(() => _recognizer?.Cancel());
            result.TrySetResult(null);
        }, TaskScheduler.Default);

        // docs/ReadMe_VoiceDriveConversation.md §5.2: Android's recogniser decides itself when speech has ended. When the
        // words so far look like a finished sentence, stop it after a shorter pause; it then returns what it heard.
        // Otherwise (or if this recogniser sends no partial results) its own end-of-speech applies, as before.
        using var quickStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (quickEnd)
        {
            _ = Task.Run(async () =>
            {
                while (!result.Task.IsCompleted)
                {
                    await Task.Delay(100, quickStop.Token);
                    var (heard, at) = Read();
                    if (heard is null || EndOfSpeech.PauseAfter(heard) != EndOfSpeech.Quick) continue;
                    if (DateTime.UtcNow - at < EndOfSpeech.Quick) continue;
                    _log($"Sentence looks finished (\"{heard}\"): ending the listen early.");
                    MainThread.BeginInvokeOnMainThread(() => _recognizer?.StopListening());
                    return;
                }
            }, quickStop.Token).ContinueWith(_ => { }, TaskScheduler.Default);
        }
        (string? Text, DateTime At) Read() { lock (partialGate) return partial; }

        using var stop = ct.Register(() =>
        {
            MainThread.BeginInvokeOnMainThread(() => _recognizer?.Cancel());
            result.TrySetCanceled(ct);
        });
        var text = await result.Task;
        quickStop.Cancel();
        // StopListening normally brings the final result at once; if a recogniser returns nothing, keep the partial.
        if (text is null && failure is null && Read().Text is { } lastHeard) text = lastHeard;
        return (text, failure, started);
    }

    sealed class Listener(Action onStarted, Action<string?> onPartial, Action<string?> onDone, Action<SpeechRecognizerError> onError)
        : Java.Lang.Object, IRecognitionListener
    {
        public void OnBeginningOfSpeech() => onStarted();
        public void OnResults(Bundle? results) => onDone(results?.GetStringArrayList(SpeechRecognizer.ResultsRecognition)?.FirstOrDefault());
        public void OnError(SpeechRecognizerError error) => onError(error);
        public void OnReadyForSpeech(Bundle? @params) { }
        public void OnRmsChanged(float rmsdB) { }
        public void OnBufferReceived(byte[]? buffer) { }
        public void OnEndOfSpeech() { }
        public void OnPartialResults(Bundle? partialResults) =>
            onPartial(partialResults?.GetStringArrayList(SpeechRecognizer.ResultsRecognition)?.FirstOrDefault());
        public void OnEvent(int eventType, Bundle? @params) { }
    }

    // ---------- speaking ----------

    public async Task SpeakAsync(string text, CancellationToken ct)
    {
        if (!await _ttsReady.Task) return;
        var settings = _settings();
        // Hindi and Hinglish answers come in Devanagari (the voice prompt asks for it), as do the phone's Hindi fillers:
        // the configured English voice can't read that script, so use a Hindi voice when the phone has one.
        var language = SpokenLines.HasDevanagari(text) ? "hi-IN" : settings.Language;
        var set = _tts.SetLanguage(Java.Util.Locale.ForLanguageTag(language));
        if (language != settings.Language && set is (LanguageAvailableResult.MissingData or LanguageAvailableResult.NotSupported))
        {
            _log("No Hindi voice on this phone: using the default voice.");
            _tts.SetLanguage(Java.Util.Locale.ForLanguageTag(settings.Language));
        }
        _tts.SetSpeechRate(settings.SpeechRate);
        var id = Guid.NewGuid().ToString("N");
        var spoken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _utterances[id] = spoken;
        using var stop = ct.Register(() =>
        {
            _tts.Stop();
            spoken.TrySetCanceled(ct);
        });
        _tts.Speak(text, QueueMode.Add, null, id);
        try
        {
            await spoken.Task;
        }
        finally
        {
            _utterances.TryRemove(id, out _);
        }
    }

    void Finished(string? id)
    {
        if (id is not null && _utterances.TryGetValue(id, out var spoken)) spoken.TrySetResult();
    }

    sealed class TtsProgress(AndroidVoiceIo io) : UtteranceProgressListener
    {
        public override void OnStart(string? utteranceId) { }
        public override void OnDone(string? utteranceId) => io.Finished(utteranceId);
        [Obsolete] public override void OnError(string? utteranceId) => io.Finished(utteranceId);
        public override void OnError(string? utteranceId, TextToSpeechError errorCode) => io.Finished(utteranceId);
        public override void OnStop(string? utteranceId, bool interrupted) => io.Finished(utteranceId);
    }

    sealed class TtsInit(Action<OperationResult> onInit) : Java.Lang.Object, TextToSpeech.IOnInitListener
    {
        public void OnInit(OperationResult status) => onInit(status);
    }

    // ---------- car audio ----------

    public async Task UseCarAudioAsync(CancellationToken ct)
    {
        if (_carOn) return;
        _carOn = true;
        _audio.Mode = Mode.InCommunication;
        var handsFree = CarWatcher.HandsFreeDevice(_audio);
        if (handsFree is null)
        {
            // No car or Bluetooth headset: use the phone's loudspeaker so a desk test can still be heard.
            var speaker = _audio.AvailableCommunicationDevices.FirstOrDefault(d => d.Type == AudioDeviceType.BuiltinSpeaker);
            if (speaker is not null) _audio.SetCommunicationDevice(speaker);
            _log("No hands-free device: using the phone's speaker.");
            return;
        }
        if (!_audio.SetCommunicationDevice(handsFree))
        {
            _log($"The phone refused to switch to {handsFree.ProductName}.");
            return;
        }
        // The switch completes a moment later (about 0.5 s in the car test); speaking before it clips the first words.
        var until = DateTime.Now.AddSeconds(3);
        while (_audio.CommunicationDevice?.Type != AudioDeviceType.BluetoothSco && DateTime.Now < until)
            await Task.Delay(50, ct);
        await Task.Delay(300, ct);
        _log(_audio.CommunicationDevice?.Type == AudioDeviceType.BluetoothSco
            ? $"Speaking through {handsFree.ProductName}."
            : $"{handsFree.ProductName} didn't take the audio within 3 s; carrying on.");
    }

    public void ReleaseCarAudio()
    {
        if (!_carOn) return;
        _carOn = false;
        _audio.ClearCommunicationDevice();
        _audio.Mode = Mode.Normal;
    }

    public void PlayTone(DriveTone tone) => _tones.StartTone(tone switch
    {
        DriveTone.Thinking => Tone.PropAck,
        DriveTone.Unavailable => Tone.PropNack, // falling: something didn't work
        DriveTone.Sleeping => Tone.PropPrompt, // standing by until the wake word
        _ => Tone.PropBeep2,
    }, tone switch { DriveTone.Unavailable => 400, DriveTone.Sleeping => 300, _ => 150 });

    public void Dispose()
    {
        ReleaseCarAudio();
        _tts.Shutdown();
        _tones.Release();
        MainThread.BeginInvokeOnMainThread(() =>
        {
            _recognizer?.Destroy();
            _recognizer = null;
        });
    }
}

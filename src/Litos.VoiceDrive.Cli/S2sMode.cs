using System.Diagnostics;
using System.Threading.Channels;
using Litos.VoiceDrive.Core.Drive;
using Litos.VoiceDrive.Core.Link;
using Litos.VoiceDrive.Core.Realtime;
using NAudio.Wave;

/// <summary>
/// <c>--s2s</c>: the speech-to-speech car check (docs/ReadMe_VoiceDrive_S2S.md, M0) on a PC, against the real OpenRouter
/// realtime endpoint (or Gemini Live directly with --provider gemini), using the same <see cref="RealtimeDrive"/> as the
/// phone. The key comes from OPENROUTER_API_KEY, or GEMINI_API_KEY / GOOGLE_API_KEY for Gemini.
///
///   litos-voice --s2s --models [--provider gemini]   lists the speech-to-speech models the key can use, then quits.
///   Add --profile litos-phone --requests <url> --replies <url> --device <id> to give the model ask_litos, answered by
///   Litos on this PC over the paired queues (as the phone does when paired). --no-search turns Google Search off.
///   litos-voice --s2s                       PC microphone and speakers (use headphones: there is no echo cancelling).
///                                           Enter wakes it (or interrupts it while it talks); q + Enter quits.
///   litos-voice --s2s --wav a.wav --wav b.wav --wav !c.wav [--out run.wav] [--idle 8] [--eagerness low] [--provider gemini] [--model gemini-4-live]
///                                           plays the clips as the driver's speech, one after each reply; a clip
///                                           starting with ! is said over the reply, 2 s into it (barge-in). Writes a
///                                           stereo WAV (left: what was sent, right: what came back) and prints timings.
/// </summary>
static class S2sMode
{
    public static async Task<int> RunAsync(string[] args)
    {
        var provider = string.Equals(Value(args, "--provider"), "gemini", StringComparison.OrdinalIgnoreCase) ? RealtimeProvider.Gemini : RealtimeProvider.OpenRouter;
        var key = provider == RealtimeProvider.Gemini
            ? Environment.GetEnvironmentVariable("GEMINI_API_KEY") ?? Environment.GetEnvironmentVariable("GOOGLE_API_KEY")
            : Environment.GetEnvironmentVariable("OPENROUTER_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
        {
            Console.Error.WriteLine(provider == RealtimeProvider.Gemini ? "Set GEMINI_API_KEY first." : "Set OPENROUTER_API_KEY first.");
            return 2;
        }
        if (args.Contains("--models"))
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            foreach (var m in await RealtimeModelCatalog.ListAsync(http, provider, key, CancellationToken.None))
                Console.WriteLine($"{m.Id,-50} {m.Label}");
            return 0;
        }
        var clips = Values(args, "--wav").ToList();
        var options = new RealtimeOptions
        {
            Provider = provider,
            IdleTimeout = TimeSpan.FromSeconds(double.Parse(Value(args, "--idle") ?? (clips.Count > 0 ? "8" : "60"))),
            Eagerness = Value(args, "--eagerness") ?? "auto",
            GoogleSearch = !args.Contains("--no-search"),
            Model = Value(args, "--model") ?? (provider == RealtimeProvider.Gemini ? RealtimeOptions.DefaultGeminiModel : RealtimeOptions.FishModel),
        };
        using (var priceHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(15) })
        {
            // The price as OpenRouter's API states it (Google's own list has none; OpenRouter's entry for the same model does).
            var price = await RealtimeModelCatalog.GetOpenRouterPriceAsync(priceHttp,
                provider == RealtimeProvider.Gemini ? "google/" + options.Model : options.Model, CancellationToken.None);
            options = options with { UsdPerHour = price?.PerHour };
            Console.WriteLine($"{options.Model}: {price?.Label ?? "price not given by the API"}");
        }
        var clock = Stopwatch.StartNew();
        void Print(string line) => Console.WriteLine($"{clock.Elapsed.TotalSeconds,7:0.00}s  {line}");

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        var io = new ConsoleWakeIo(Print);
        IRealtimeAudio audio;
        WavScriptAudio? script = null;
        if (clips.Count > 0)
        {
            script = new WavScriptAudio(clips, options.SampleRate, Print);
            audio = script;
        }
        else
        {
            audio = new SoundCardAudio(options.SampleRate);
        }

        using var queue = LitosQueue(args);
        var ledger = queue is null ? null : new JourneyLedger(Guid.NewGuid().ToString("N"));
        var litos = queue is null ? null : new LitosLink(queue, Value(args, "--device")!, ledger!, m => Print("(log) " + m));
        using var transcribeHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var openRouterKey = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY");
        var transcriber = queue is null || string.IsNullOrWhiteSpace(openRouterKey) ? null
            : new CallerTranscriber(transcribeHttp, _ => Task.FromResult<string?>(openRouterKey), m => Print("(log) " + m));
        // What Litos remembers about the driver. The app asks in the background; a WAV run waits for it, so the first
        // session already has it.
        string? profile = null;
        if (litos is not null)
        {
            profile = await litos.GetProfileAsync(stop.Token);
            Print(profile is null ? "Litos remembers nothing about you yet." : "Litos remembers:\n" + profile);
        }
        var drive = new RealtimeDrive(io, () => audio, o => RealtimeSessionBase.Create(o, new WebSocketTransport(), m => Print("(log) " + m)),
            (_, _) => Task.FromResult<string?>(key), () => options, m => Print("(log) " + m))
        {
            AskLitos = litos is null ? null : async (task, ct) =>
            {
                Print("ask_litos: " + task);
                var answer = await litos.AskAsync(task, ct);
                Print("Litos answered: " + answer);
                return answer;
            },
            Ledger = ledger,
            TranscribeCaller = transcriber is null ? null : (pcm, ct) => transcriber.TranscribeAsync(pcm, options.SampleRate, ct),
            DriverProfile = () => profile,
        };
        using var stopCheckpoints = new CancellationTokenSource();
        var checkpoints = litos?.RunCheckpointsAsync(TimeSpan.FromSeconds(60), stopCheckpoints.Token) ?? Task.CompletedTask;
        drive.Said += text => Print("Litos: " + text);
        drive.Heard += text => Print("You: " + text);
        var lastState = RealtimeState.Stopped;
        drive.Changed += () =>
        {
            if (drive.State == lastState) return;
            lastState = drive.State;
            Print($"[{drive.State}]");
            // A WAV run is one session: once it has closed and gone back to waiting, it's over.
            if (script is not null && drive.State == RealtimeState.Standby && drive.Stats.Sessions > 0) stop.Cancel();
        };

        var run = drive.RunAsync(stop.Token);
        if (script is not null)
        {
            io.Wake();
            script.Finished += () => Print("(all clips said; waiting for the idle close)");
        }
        else
        {
            Print("Press Enter to wake it (Enter again interrupts it); q + Enter quits. Use headphones.");
            _ = Task.Run(() =>
            {
                while (Console.ReadLine() is { } line && !stop.IsCancellationRequested)
                {
                    if (line.Trim() == "q") { stop.Cancel(); break; }
                    if (drive.State == RealtimeState.Standby) io.Wake();
                    else drive.Press();
                }
            });
        }
        await run;
        await stopCheckpoints.CancelAsync();
        await checkpoints; // the last save of the conversation
        if (transcriber is { SpentUsd: > 0 }) Print($"Transcribing your words cost ${transcriber.SpentUsd:0.0000}.");

        var stats = drive.Stats;
        Print($"Done. Sessions {stats.Sessions}, connected {stats.Connected.TotalSeconds:0} s, "
            + (stats.EstimatedUsd is { } usd ? $"about ${usd:0.000}; " : "billed by tokens (see the provider's usage page); ")
            + $"wake to ready {stats.LastWakeToReady?.TotalSeconds:0.0} s; model's last reply started {stats.LastReplyLatency?.TotalMilliseconds:0} ms after its cue"
            + (stats.LastLitosTime is { } litosTook ? $"; Litos took {litosTook.TotalSeconds:0.0} s" : "") + $"; barge-ins {stats.BargeIns}.");
        if (drive.LastProblem is { } problem) Print("Problem: " + problem);
        if (script is not null)
        {
            var path = Value(args, "--out") ?? Path.Combine(Path.GetTempPath(), $"litos-s2s-{DateTime.Now:yyyyMMdd-HHmmss}.wav");
            script.Save(path);
            Print("Recording: " + path);
        }
        audio.Dispose();
        return drive.LastProblem is null && stats.Sessions > 0 ? 0 : 1;
    }

    static string? Value(string[] args, string name) => Values(args, name).LastOrDefault();

    /// <summary>The paired queues, when the Litos options are given (the key from the named AWS profile only, as in --drive).</summary>
    static SqsPhoneQueue? LitosQueue(string[] args)
    {
        if (Value(args, "--profile") is not { } profile || Value(args, "--requests") is not { } requests
            || Value(args, "--replies") is not { } replies || Value(args, "--device") is null) return null;
        if (!new Amazon.Runtime.CredentialManagement.CredentialProfileStoreChain().TryGetAWSCredentials(profile, out var credentials))
            throw new InvalidOperationException($"AWS profile '{profile}' not found.");
        return new SqsPhoneQueue(new PhonePairing(requests, replies, Value(args, "--device")!, "", "", DateTimeOffset.Now), credentials);
    }

    static IEnumerable<string> Values(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] == name) yield return args[i + 1];
    }

    /// <summary>Only the wake word matters in this mode: Enter, or the WAV script starting.</summary>
    sealed class ConsoleWakeIo(Action<string> print) : IVoiceIo
    {
        readonly Channel<bool> _wakes = Channel.CreateUnbounded<bool>();

        public void Wake() => _wakes.Writer.TryWrite(true);

        public async Task WaitForWakeWordAsync(CancellationToken ct) => await _wakes.Reader.ReadAsync(ct);
        public Task<string?> ListenAsync(ListenFrom from, TimeSpan startTimeout, CancellationToken ct) => throw new NotSupportedException();
        public Task SpeakAsync(string text, CancellationToken ct) => throw new NotSupportedException();
        public Task UseCarAudioAsync(CancellationToken ct) => Task.CompletedTask;
        public void ReleaseCarAudio() { }
        public void PlayTone(DriveTone tone) => print($"(tone {tone})");
    }

    /// <summary>The PC's default microphone and speakers through NAudio (Windows).</summary>
    sealed class SoundCardAudio : IRealtimeAudio
    {
        readonly WaveFormat _format;
        readonly BufferedWaveProvider _playback;
        readonly WaveOutEvent _out = new() { DesiredLatency = 120 };
        WaveInEvent? _in;

        public SoundCardAudio(int rate)
        {
            _format = new WaveFormat(rate, 16, 1);
            _playback = new BufferedWaveProvider(_format) { BufferDuration = TimeSpan.FromMinutes(2), DiscardOnBufferOverflow = true };
            _out.Init(_playback);
            _out.Play();
        }

        public void Start(Action<ReadOnlyMemory<byte>> onFrame)
        {
            _in = new WaveInEvent { WaveFormat = _format, BufferMilliseconds = 20 };
            _in.DataAvailable += (_, e) => onFrame(e.Buffer.AsMemory(0, e.BytesRecorded));
            _in.StartRecording();
        }

        public void Play(ReadOnlyMemory<byte> pcm) => _playback.AddSamples(pcm.ToArray(), 0, pcm.Length);
        public void Flush() => _playback.ClearBuffer();
        public bool IsPlaying => _playback.BufferedDuration > TimeSpan.FromMilliseconds(30);

        public void Dispose()
        {
            _in?.StopRecording();
            _in?.Dispose();
            _in = null;
        }
    }

    /// <summary>
    /// Plays WAV clips into the session as the driver, in real time with silence between, and records both directions on
    /// one timeline. Playback is simulated by the clock: a reply "plays" for as long as its audio lasts.
    /// </summary>
    sealed class WavScriptAudio : IRealtimeAudio
    {
        const int FrameMs = 20;
        readonly int _rate;
        readonly Action<string> _print;
        readonly List<(byte[] Pcm, bool OverReply, string Name)> _clips;
        readonly object _gate = new();
        readonly Stopwatch _timeline = new();
        readonly List<short> _sent = new();
        short[] _received = new short[0];
        long _playEndSample; // timeline sample where queued reply audio ends
        long _replyStartedSample = -1;
        CancellationTokenSource? _feeding;

        public event Action? Finished;

        public WavScriptAudio(IEnumerable<string> paths, int rate, Action<string> print)
        {
            _rate = rate;
            _print = print;
            _clips = paths.Select(p =>
            {
                var overReply = p.StartsWith('!');
                var path = overReply ? p[1..] : p;
                return (ReadPcm(path, rate), overReply, Path.GetFileName(path));
            }).ToList();
        }

        long Now => (long)(_timeline.Elapsed.TotalSeconds * _rate);

        public bool IsPlaying { get { lock (_gate) return _playEndSample > Now; } }

        public void Start(Action<ReadOnlyMemory<byte>> onFrame)
        {
            _feeding = new CancellationTokenSource();
            var ct = _feeding.Token;
            _timeline.Restart();
            _ = Task.Run(async () =>
            {
                var frame = _rate * FrameMs / 1000 * 2;
                var silence = new byte[frame];
                var next = 0;
                var sentAt = 0L;
                var queue = new Queue<byte>();
                var tick = Stopwatch.StartNew();
                long frames = 0;
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        // Decide whether the next clip starts now.
                        if (queue.Count == 0 && next < _clips.Count)
                        {
                            var clip = _clips[next];
                            bool go;
                            lock (_gate)
                            {
                                var now = Now;
                                if (next == 0) go = true;
                                else if (_replyStartedSample <= sentAt) go = false; // no reply yet to the last clip
                                else if (clip.OverReply) go = now - _replyStartedSample >= _rate * 2;
                                else go = _playEndSample <= now - _rate * 3 / 2; // 1.5 s after the reply finished
                            }
                            if (go)
                            {
                                foreach (var b in clip.Pcm) queue.Enqueue(b);
                                _print($"(driver says {clip.Name}{(clip.OverReply ? ", over the reply" : "")})");
                                next++;
                                sentAt = Now;
                                if (next == _clips.Count) _ = Task.Delay(clip.Pcm.Length * 1000 / (_rate * 2)).ContinueWith(_ => Finished?.Invoke());
                            }
                        }
                        var chunk = new byte[frame];
                        if (queue.Count > 0)
                            for (var i = 0; i < frame; i++) chunk[i] = queue.Count > 0 ? queue.Dequeue() : (byte)0;
                        else chunk = silence;
                        lock (_gate)
                            for (var i = 0; i < frame; i += 2) _sent.Add(BitConverter.ToInt16(chunk, i));
                        onFrame(chunk);
                        frames++;
                        var due = TimeSpan.FromMilliseconds(frames * FrameMs) - tick.Elapsed;
                        if (due > TimeSpan.Zero) await Task.Delay(due, ct);
                    }
                }
                catch (OperationCanceledException)
                {
                }
            }, ct);
        }

        public void Play(ReadOnlyMemory<byte> pcm)
        {
            lock (_gate)
            {
                var now = Now;
                if (_playEndSample <= now) _replyStartedSample = now; // a new stretch of reply audio begins
                var at = Math.Max(_playEndSample, now);
                var samples = pcm.Length / 2;
                if (_received.Length < at + samples) Array.Resize(ref _received, (int)(at + samples) + _rate * 10);
                var span = pcm.Span;
                for (var i = 0; i < samples; i++) _received[at + i] = BitConverter.ToInt16(span.Slice(i * 2, 2));
                _playEndSample = at + samples;
            }
        }

        public void Flush()
        {
            lock (_gate)
            {
                var now = Now;
                for (var i = now; i < Math.Min(_playEndSample, _received.Length); i++) _received[i] = 0; // never heard
                _playEndSample = now;
            }
        }

        public void Save(string path)
        {
            lock (_gate)
            {
                var length = Math.Max(_sent.Count, (int)Math.Min(_received.Length, Math.Max(_playEndSample, 0)));
                using var writer = new WaveFileWriter(path, new WaveFormat(_rate, 16, 2));
                var bytes = new byte[length * 4];
                for (var i = 0; i < length; i++)
                {
                    BitConverter.TryWriteBytes(bytes.AsSpan(i * 4), i < _sent.Count ? _sent[i] : (short)0);
                    BitConverter.TryWriteBytes(bytes.AsSpan(i * 4 + 2), i < _received.Length ? _received[i] : (short)0);
                }
                writer.Write(bytes, 0, bytes.Length);
            }
        }

        public void Dispose() => _feeding?.Cancel();

        /// <summary>Reads a WAV as PCM16 mono at <paramref name="rate"/> (NAudio resamples and downmixes as needed).</summary>
        static byte[] ReadPcm(string path, int rate)
        {
            using var reader = new AudioFileReader(path);
            ISampleProvider samples = reader;
            if (samples.WaveFormat.Channels > 1) samples = new NAudio.Wave.SampleProviders.StereoToMonoSampleProvider(samples);
            if (samples.WaveFormat.SampleRate != rate) samples = new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(samples, rate);
            var pcm16 = new NAudio.Wave.SampleProviders.SampleToWaveProvider16(samples);
            using var copy = new MemoryStream();
            var buffer = new byte[16384];
            int read;
            while ((read = pcm16.Read(buffer, 0, buffer.Length)) > 0) copy.Write(buffer, 0, read);
            return copy.ToArray();
        }
    }
}

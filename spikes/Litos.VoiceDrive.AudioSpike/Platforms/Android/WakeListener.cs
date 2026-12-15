using Android.Media;
using Litos.VoiceDrive.Core.WakeWord;

namespace Litos.VoiceDrive.AudioSpike;

/// <summary>
/// Reads the phone microphone directly with AudioRecord and runs openWakeWord on it. Unlike SpeechRecognizer this
/// makes no sound, takes no audio focus (so car music keeps playing) and needs no network.
/// Runs on its own thread; <see cref="Stop"/> must be called before SpeechRecognizer uses the microphone.
/// </summary>
public sealed class WakeListener(WakeWordDetector detector, Action<string> log)
{
    public float Threshold { get; set; } = 0.5f;
    const float NearMiss = 0.2f;

    Thread? _thread;
    volatile bool _running;

    public bool Running => _running;

    public void Start(Action<float> onWake)
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(() => Run(onWake)) { IsBackground = true, Name = "wake-word" };
        _thread.Start();
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join(2000);
        _thread = null;
    }

    void Run(Action<float> onWake)
    {
        var minBuffer = AudioRecord.GetMinBufferSize(WakeWordDetector.SampleRate, ChannelIn.Mono, Encoding.Pcm16bit);
        var record = new AudioRecord(AudioSource.VoiceRecognition, WakeWordDetector.SampleRate, ChannelIn.Mono, Encoding.Pcm16bit,
            Math.Max(minBuffer, WakeWordDetector.ChunkSamples * 2 * 4));
        if (record.State != State.Initialized)
        {
            log("Wake-word engine: could not open the microphone.");
            record.Release();
            _running = false;
            return;
        }

        detector.Reset();
        var chunk = new short[WakeWordDetector.ChunkSamples];
        var chunks = 0;
        var peak = 0f;
        var busy = TimeSpan.Zero;
        var reportAt = DateTime.Now.AddSeconds(30);
        record.StartRecording();
        log($"Wake-word engine listening (phone mic via {record.RoutedDevice?.Type.ToString() ?? "default"}, threshold {Threshold:0.00}).");
        try
        {
            while (_running)
            {
                var filled = 0;
                while (filled < chunk.Length && _running)
                {
                    var read = record.Read(chunk, filled, chunk.Length - filled);
                    if (read < 0) { log($"Wake-word engine: microphone read failed ({read})."); _running = false; break; }
                    filled += read;
                }
                if (!_running) break;

                var started = DateTime.Now;
                var score = detector.Process(chunk);
                busy += DateTime.Now - started;
                chunks++;
                peak = Math.Max(peak, score);

                if (score >= Threshold)
                {
                    log($"Wake word detected (score {score:0.00}).");
                    _running = false;
                    onWake(score);
                    break;
                }
                if (score >= NearMiss) log($"  wake-word near miss (score {score:0.00})");

                if (DateTime.Now >= reportAt)
                {
                    log($"  engine: {chunks} chunks in the last 30 s, {busy.TotalMilliseconds / Math.Max(chunks, 1):0.0} ms each (of 80), peak score {peak:0.00}");
                    chunks = 0; peak = 0; busy = TimeSpan.Zero;
                    reportAt = DateTime.Now.AddSeconds(30);
                }
            }
        }
        catch (Exception ex)
        {
            log($"Wake-word engine crashed: {ex.GetType().Name}: {ex.Message}");
            _running = false;
        }
        finally
        {
            record.Stop();
            record.Release();
        }
    }
}

using Android.Media;
using Litos.VoiceDrive.Core.WakeWord;

namespace Litos.VoiceDrive;

/// <summary>
/// Reads the phone microphone with AudioRecord and runs openWakeWord on it, on its own thread. Unlike
/// SpeechRecognizer it makes no sound, takes no audio focus (car music keeps playing) and needs no network.
/// <see cref="Stop"/> joins the thread, so the microphone is free for SpeechRecognizer once it returns.
/// </summary>
/// <param name="source">The microphone input. VoiceRecognition while waiting; VoiceCommunication for barge-in during a
/// turn, which in a hands-free call is the car's mic with Android's echo cancellation applied (§5.4).</param>
sealed class WakeListener(WakeWordDetector detector, float threshold, Action<string> log, AudioSource source = AudioSource.VoiceRecognition)
{
    const float NearMiss = 0.25f;
    Thread? _thread;
    volatile bool _running;

    public void Start(Action<float> onWake, Action<Exception> onFailed)
    {
        _running = true;
        _thread = new Thread(() => Run(onWake, onFailed)) { IsBackground = true, Name = "wake-word" };
        _thread.Start();
    }

    public void Stop()
    {
        _running = false;
        if (_thread is { } thread && thread != Thread.CurrentThread) thread.Join(2000);
        _thread = null;
    }

    void Run(Action<float> onWake, Action<Exception> onFailed)
    {
        AudioRecord? record = null;
        try
        {
            var minBuffer = AudioRecord.GetMinBufferSize(WakeWordDetector.SampleRate, ChannelIn.Mono, Encoding.Pcm16bit);
            record = new AudioRecord(source, WakeWordDetector.SampleRate, ChannelIn.Mono, Encoding.Pcm16bit,
                Math.Max(minBuffer, WakeWordDetector.ChunkSamples * 2 * 4));
            if (record.State != State.Initialized) throw new InvalidOperationException("The microphone could not be opened.");

            detector.Reset();
            var chunk = new short[WakeWordDetector.ChunkSamples];
            var chunks = 0;
            var peak = 0f;
            var busy = TimeSpan.Zero;
            var reportAt = DateTime.Now.AddMinutes(1);
            record.StartRecording();
            log($"Waiting for the wake word (threshold {threshold:0.00}).");

            while (_running)
            {
                var filled = 0;
                while (filled < chunk.Length && _running)
                {
                    var read = record.Read(chunk, filled, chunk.Length - filled);
                    if (read < 0) throw new InvalidOperationException($"Reading the microphone failed ({read}).");
                    filled += read;
                }
                if (!_running) return;

                var started = DateTime.Now;
                var score = detector.Process(chunk);
                busy += DateTime.Now - started;
                chunks++;
                peak = Math.Max(peak, score);

                if (score >= threshold)
                {
                    log($"Wake word heard (score {score:0.00}).");
                    _running = false;
                    record.Stop();
                    record.Release();
                    record = null;
                    onWake(score);
                    return;
                }
                if (score >= NearMiss) log($"Wake word near miss (score {score:0.00}).");
                if (DateTime.Now >= reportAt)
                {
                    log($"Wake-word engine: {busy.TotalMilliseconds / Math.Max(chunks, 1):0.0} ms per 80 ms chunk, peak score {peak:0.00} in the last minute.");
                    chunks = 0;
                    peak = 0;
                    busy = TimeSpan.Zero;
                    reportAt = DateTime.Now.AddMinutes(1);
                }
            }
        }
        catch (Exception ex)
        {
            _running = false;
            onFailed(ex);
        }
        finally
        {
            if (record is not null)
            {
                try { record.Stop(); } catch { }
                record.Release();
            }
        }
    }
}

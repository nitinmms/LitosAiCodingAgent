using System.Collections.Concurrent;
using System.Diagnostics;
using Android.Media;
using Android.Media.Audiofx;
using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive;

/// <summary>
/// Microphone and speaker at the same time for a live speech-to-speech session (docs/ReadMe_VoiceDrive_S2S.md §5.3).
/// Both are on the voice-call path, like the classic drive's barge-in listener and TextToSpeech: in the car that is
/// the hands-free link, and the VoiceCommunication input has Android's echo cancellation, so the model mostly doesn't
/// hear itself. The microphone stays live while it talks, so the driver can interrupt.
/// </summary>
sealed class AndroidRealtimeAudio : IRealtimeAudio
{
    const int FrameMs = 20;
    readonly int _rate;
    readonly Action<string> _log;
    readonly AudioTrack _track;
    readonly BlockingCollection<(byte[] Pcm, int Generation)> _toPlay = new(boundedCapacity: 2000);
    readonly Thread _player;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly object _gate = new();
    Thread? _recorder;
    volatile bool _running = true;
    int _generation;
    double _playEndMs; // on _clock: when the audio handed to the speaker so far will have finished

    public AndroidRealtimeAudio(int rate, Action<string> log)
    {
        _rate = rate;
        _log = log;
        var minBuffer = AudioTrack.GetMinBufferSize(rate, ChannelOut.Mono, Encoding.Pcm16bit);
        _track = new AudioTrack.Builder()
            .SetAudioAttributes(new AudioAttributes.Builder()
                .SetUsage(AudioUsageKind.VoiceCommunication)!
                .SetContentType(AudioContentType.Speech)!
                .Build()!)!
            .SetAudioFormat(new AudioFormat.Builder()
                .SetEncoding(Encoding.Pcm16bit)!
                .SetSampleRate(rate)!
                .SetChannelMask(ChannelOut.Mono)!
                .Build()!)!
            .SetTransferMode(AudioTrackMode.Stream)!
            .SetBufferSizeInBytes(Math.Max(minBuffer, rate * 2 / 5))! // ~200 ms: small, so a flush is quick
            .Build()!;
        _track.Play();
        _player = new Thread(PlayLoop) { IsBackground = true, Name = "realtime-speaker" };
        _player.Start();
    }

    public bool IsPlaying
    {
        get { lock (_gate) return _playEndMs > _clock.Elapsed.TotalMilliseconds; }
    }

    public void Start(Action<ReadOnlyMemory<byte>> onFrame)
    {
        _recorder = new Thread(() => RecordLoop(onFrame)) { IsBackground = true, Name = "realtime-mic" };
        _recorder.Start();
    }

    void RecordLoop(Action<ReadOnlyMemory<byte>> onFrame)
    {
        AudioRecord? record = null;
        AcousticEchoCanceler? echo = null;
        NoiseSuppressor? noise = null;
        try
        {
            var frameBytes = _rate * FrameMs / 1000 * 2;
            var minBuffer = AudioRecord.GetMinBufferSize(_rate, ChannelIn.Mono, Encoding.Pcm16bit);
            record = new AudioRecord(AudioSource.VoiceCommunication, _rate, ChannelIn.Mono, Encoding.Pcm16bit, Math.Max(minBuffer, frameBytes * 8));
            if (record.State != State.Initialized) throw new InvalidOperationException("The microphone could not be opened.");
            if (AcousticEchoCanceler.IsAvailable)
            {
                echo = AcousticEchoCanceler.Create(record.AudioSessionId);
                echo?.SetEnabled(true);
            }
            if (NoiseSuppressor.IsAvailable)
            {
                noise = NoiseSuppressor.Create(record.AudioSessionId);
                noise?.SetEnabled(true);
            }
            _log($"Live microphone on: {_rate} Hz, echo cancelling {(echo?.Enabled == true ? "on" : "not available")}, noise suppression {(noise?.Enabled == true ? "on" : "not available")}.");
            record.StartRecording();
            while (_running)
            {
                var frame = new byte[frameBytes];
                var filled = 0;
                while (filled < frameBytes && _running)
                {
                    var read = record.Read(frame, filled, frameBytes - filled);
                    if (read < 0) throw new InvalidOperationException($"Reading the microphone failed ({read}).");
                    filled += read;
                }
                if (_running) onFrame(frame);
            }
        }
        catch (Exception ex)
        {
            _log($"Live microphone stopped: {ex.Message}");
        }
        finally
        {
            echo?.Release();
            noise?.Release();
            if (record is not null)
            {
                try { record.Stop(); } catch { }
                record.Release();
            }
        }
    }

    public void Play(ReadOnlyMemory<byte> pcm)
    {
        var generation = Volatile.Read(ref _generation);
        lock (_gate)
        {
            var now = _clock.Elapsed.TotalMilliseconds;
            _playEndMs = Math.Max(_playEndMs, now) + pcm.Length * 1000.0 / (_rate * 2);
        }
        _toPlay.TryAdd((pcm.ToArray(), generation));
    }

    void PlayLoop()
    {
        try
        {
            foreach (var (pcm, generation) in _toPlay.GetConsumingEnumerable())
            {
                if (!_running) return;
                if (generation != Volatile.Read(ref _generation)) continue; // queued before an interruption
                _track.Write(pcm, 0, pcm.Length); // blocks while the track's buffer is full; Flush unblocks it
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    public void Flush()
    {
        Interlocked.Increment(ref _generation);
        while (_toPlay.TryTake(out _)) { }
        lock (_gate) _playEndMs = 0;
        try
        {
            _track.Pause();
            _track.Flush();
            _track.Play();
        }
        catch (Java.Lang.IllegalStateException)
        {
        }
    }

    public void Dispose()
    {
        if (!_running) return;
        _running = false;
        _recorder?.Join(1000);
        _toPlay.CompleteAdding();
        try { _track.Pause(); _track.Flush(); } catch (Java.Lang.IllegalStateException) { }
        _player.Join(1000);
        _track.Release();
    }
}

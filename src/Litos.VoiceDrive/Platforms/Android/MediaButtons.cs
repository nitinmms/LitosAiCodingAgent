using Android.Content;
using Android.Media;
using Android.Media.Session;
using Android.Views;

namespace Litos.VoiceDrive;

/// <summary>
/// Steering-wheel buttons. In the car test only Next and Previous reached the phone (volume stays in the car, and
/// the call button goes to the phone's call handling). Next, Previous, Play/Pause and the headset button count as one
/// press of the Talk button. Plain Play and Pause do not: in the second car test the car sent MediaPlay by itself a
/// dozen times, usually just as Litos started speaking (the car resuming "music" when the hands-free link switched),
/// and each one cut the answer off. Those are swallowed and only logged.
/// Android sends media keys to the app that last played media, hence the half second of silence on start. If a
/// music app on the phone plays afterwards, the keys go to it instead.
/// </summary>
sealed class MediaButtons
{
    readonly Context _ctx;
    readonly Action _press;
    readonly Action<string> _log;
    MediaSession? _session;

    public MediaButtons(Context ctx, Action press, Action<string> log)
    {
        _ctx = ctx;
        _press = press;
        _log = log;
    }

    public void Start()
    {
        _session ??= new MediaSession(_ctx, "LitosVoiceDrive");
        _session.SetCallback(new Callback(this));
        _session.SetPlaybackState(new PlaybackState.Builder()
            .SetActions(PlaybackState.ActionPlay | PlaybackState.ActionPause | PlaybackState.ActionPlayPause
                        | PlaybackState.ActionSkipToNext | PlaybackState.ActionSkipToPrevious)!
            .SetState(PlaybackStateCode.Playing, 0, 1f)!
            .Build()!);
        _session.Active = true;
        PlaySilence();
    }

    public void Stop()
    {
        if (_session is null) return;
        _session.Active = false;
        _session.Release();
        _session = null;
    }

    static void PlaySilence()
    {
        const int rate = 16000;
        var samples = new short[rate / 2];
        var track = new AudioTrack.Builder()
            .SetAudioAttributes(new AudioAttributes.Builder().SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Music)!.Build()!)!
            .SetAudioFormat(new AudioFormat.Builder().SetEncoding(Encoding.Pcm16bit)!.SetSampleRate(rate)!.SetChannelMask(ChannelOut.Mono)!.Build()!)!
            .SetTransferMode(AudioTrackMode.Static)!
            .SetBufferSizeInBytes(samples.Length * 2)!
            .Build()!;
        track.Write(samples, 0, samples.Length);
        track.Play();
        _ = Task.Delay(1500).ContinueWith(_ => track.Release());
    }

    sealed class Callback(MediaButtons owner) : MediaSession.Callback
    {
        static readonly Keycode[] Talk =
            [Keycode.MediaNext, Keycode.MediaPrevious, Keycode.MediaPlayPause, Keycode.Headsethook];

        // Sent by the car on its own; claimed (so no other app starts playing) but never a press.
        static readonly Keycode[] Ignored = [Keycode.MediaPlay, Keycode.MediaPause];

        public override bool OnMediaButtonEvent(Intent mediaButtonIntent)
        {
#pragma warning disable CA1422, CS0618
            var key = mediaButtonIntent.GetParcelableExtra(Intent.ExtraKeyEvent) as KeyEvent;
#pragma warning restore CA1422, CS0618
            if (key is null) return false;
            if (Ignored.Contains(key.KeyCode))
            {
                if (key.Action == KeyEventActions.Down && key.RepeatCount == 0)
                    owner._log($"Ignored {key.KeyCode} from the car.");
                return true;
            }
            if (!Talk.Contains(key.KeyCode)) return false;
            if (key.Action == KeyEventActions.Down && key.RepeatCount == 0)
            {
                owner._log($"Steering-wheel button: {key.KeyCode}.");
                owner._press();
            }
            return true;
        }
    }
}

using Android.Content;
using Android.Media;
using Android.OS;
using Litos.VoiceDrive.Agent.Listening;

namespace Litos.VoiceDrive;

/// <summary>
/// Plays podcasts and shows with Android's MediaPlayer, as media (the car's music channel, not the call link). It asks
/// for the sound like any player, so music stops for it; a navigation prompt pauses it for a moment; and another app
/// taking the sound for good pauses it until the driver asks for it again.
/// </summary>
sealed class AndroidListeningPlayer : Java.Lang.Object, IListeningPlayer, AudioManager.IOnAudioFocusChangeListener
{
    const float Quiet = 0.2f;

    readonly Context _ctx;
    readonly AudioManager _audio;
    readonly Action<string> _log;
    readonly object _gate = new();
    readonly AudioAttributes _attributes;
    readonly AudioFocusRequestClass _focus;
    MediaPlayer? _player;
    bool _ready, _wanted, _heldBack; // _heldBack: another sound (a navigation prompt) has the car for a moment
    double _position;
    int _dips;

    public AndroidListeningPlayer(Context ctx, Action<string> log)
    {
        _ctx = ctx;
        _log = log;
        _audio = (AudioManager)ctx.GetSystemService(Context.AudioService)!;
        _attributes = new AudioAttributes.Builder().SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Speech)!.Build()!;
        _focus = new AudioFocusRequestClass.Builder(AudioFocus.Gain).SetAudioAttributes(_attributes)!.SetWillPauseWhenDucked(true)!
            .SetOnAudioFocusChangeListener(this, new Handler(Looper.MainLooper!))!.Build()!;
    }

    public event Action? Ended;
    public event Action<string>? Failed;
    public event Action? TakenOver;

    public double? Duration { get; private set; }

    public double Position
    {
        get
        {
            lock (_gate)
            {
                if (_player is { } p && _ready)
                {
                    try { _position = p.CurrentPosition / 1000.0; } catch (Java.Lang.IllegalStateException) { }
                }
                return _position;
            }
        }
    }

    public void Play(string source, double fromSeconds)
    {
        string? problem = null;
        lock (_gate)
        {
            Close();
            _position = fromSeconds;
            Duration = null;
            _wanted = true;
            _heldBack = false;
            if (_audio.RequestAudioFocus(_focus) != AudioFocusRequest.Granted) problem = "the phone wouldn't give it the sound";
            else
            {
                var player = _player = new MediaPlayer();
                player.SetAudioAttributes(_attributes);
                player.SetWakeMode(_ctx, WakeLockFlags.Partial);
                player.Prepared += (_, _) => OnReady(player, fromSeconds);
                player.Completion += (_, _) =>
                {
                    lock (_gate)
                    {
                        if (player != _player) return;
                        _position = Duration ?? _position;
                        Close();
                    }
                    Ended?.Invoke();
                };
                player.Error += (_, e) =>
                {
                    e.Handled = true; // else Android also reports it as finished
                    lock (_gate)
                    {
                        if (player != _player) return;
                        Close();
                    }
                    Failed?.Invoke($"{e.What} {e.Extra}");
                };
                try
                {
                    player.SetDataSource(source);
                    player.PrepareAsync();
                }
                catch (Exception ex) when (ex is Java.IO.IOException or Java.Lang.IllegalStateException or Java.Lang.IllegalArgumentException or Java.Lang.SecurityException)
                {
                    Close();
                    problem = ex.Message;
                }
            }
        }
        if (problem is not null) _ = Task.Run(() => Failed?.Invoke(problem)); // not from inside Play: the caller hasn't finished
    }

    void OnReady(MediaPlayer player, double from)
    {
        lock (_gate)
        {
            if (player != _player) return;
            Duration = player.Duration > 0 ? player.Duration / 1000.0 : null;
            if (from > 0) player.SeekTo((long)(from * 1000), MediaPlayerSeekMode.Closest);
            _ready = true;
            if (_wanted && !_heldBack) player.Start();
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            _wanted = false;
            _ = Position; // kept before it goes
            Close();
            _audio.AbandonAudioFocusRequest(_focus);
        }
    }

    public void Dip(TimeSpan time)
    {
        lock (_gate)
        {
            if (_player is null || !_ready) return;
            _player.SetVolume(Quiet, Quiet);
            var mine = ++_dips;
            _ = Task.Delay(time).ContinueWith(_ =>
            {
                lock (_gate)
                    if (mine == _dips && _ready) _player?.SetVolume(1, 1);
            });
        }
    }

    public void OnAudioFocusChange(AudioFocus change)
    {
        var over = false;
        lock (_gate)
        {
            if (!_wanted || _player is null) return;
            switch (change)
            {
                case AudioFocus.LossTransient or AudioFocus.LossTransientCanDuck:
                    _heldBack = true;
                    if (_ready && _player.IsPlaying) _player.Pause();
                    break;
                case AudioFocus.Gain:
                    _heldBack = false;
                    if (_ready) _player.Start();
                    break;
                case AudioFocus.Loss:
                    over = true;
                    break;
            }
        }
        if (over) TakenOver?.Invoke();
    }

    /// <summary>Lets go of the player; the lock is held.</summary>
    void Close()
    {
        _ready = false;
        _dips++;
        var player = _player;
        _player = null;
        if (player is null) return;
        try { player.Reset(); } catch (Java.Lang.IllegalStateException) { }
        player.Release();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Pause();
        base.Dispose(disposing);
    }
}

using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.Media.Browse;
using Android.Media.Session;
using Android.OS;
using Android.Provider;
using Android.Service.Notification;

namespace Litos.VoiceDrive;

/// <summary>
/// Empty on purpose. Android only lets an app see and control other apps' media sessions (what's playing, pause,
/// skip, "play this song") if the user has given it Notification access, and that access is granted to a
/// NotificationListenerService. Voice Drive never reads notifications; it only needs the access.
/// </summary>
[Service(Name = "com.litos.voicedrive.MusicListener", Exported = true, Label = "Litos Voice Drive music control",
    Permission = "android.permission.BIND_NOTIFICATION_LISTENER_SERVICE")]
[IntentFilter(["android.service.notification.NotificationListenerService"])]
public sealed class MusicListener : NotificationListenerService
{
}

/// <summary>An installed app that can be asked to play music.</summary>
public sealed record MusicApp(string Package, string Label, bool OpensFromSearch, bool HasBrowser);

/// <summary>What the watched music app is doing, as its media session reports it.</summary>
public sealed record NowPlaying(string Package, string? Title, string? Artist, string State, long PositionMs, long DurationMs);

public enum PlayMethod { Auto, Session, Browser, OpenApp }

/// <summary>
/// The music trial (docs/ReadMe_VoiceDrive.md §13.7): ask a music app to play a song by name, watch it, and pause it
/// when the song ends so Litos can speak again. Three ways to ask, tried in order by Auto, because which one works
/// depends on the app and on Android's limits on starting other apps' screens while the phone is locked:
/// 1. Session: the app's running media session, PlayFromSearch. No screen opens. Needs Notification access and the
///    app to have played recently.
/// 2. Browser: connect to the app's MediaBrowserService (as Android Auto does) and PlayFromSearch on its session.
///    No screen opens. Some apps only accept callers they know.
/// 3. OpenApp: the standard MEDIA_PLAY_FROM_SEARCH intent. Opens the app; Android may block it in the background.
/// Every attempt is checked (did the app start playing within 8 s?) and logged, which is the point of the trial.
/// </summary>
public sealed class MusicControl
{
    static readonly TimeSpan Verify = TimeSpan.FromSeconds(8);

    readonly Context _ctx;
    readonly Action<string> _log;
    readonly Handler _main = new(Looper.MainLooper!);
    readonly Dictionary<string, (MediaController Controller, ControllerCallback Callback)> _watched = new();
    SessionsListener? _sessionsListener;

    // The song being played for the user: set by Play, filled in when the app reports its first track.
    string? _target;
    string? _songTitle;
    DateTime _armedAt;
    bool _justThisSong;

    public MusicControl(Context ctx, Action<string> log)
    {
        _ctx = ctx.ApplicationContext!;
        _log = log;
    }

    /// <summary>Raised on the main thread whenever NowPlaying or access may have changed.</summary>
    public event Action? Changed;

    /// <summary>Raised on the main thread with the title of a song that has just finished (and been paused, in just-this-song mode).</summary>
    public event Action<string>? SongEnded;

    public NowPlaying? Current { get; private set; }

    ComponentName Listener => new(_ctx, Java.Lang.Class.FromType(typeof(MusicListener)));

    MediaSessionManager Sessions => (MediaSessionManager)_ctx.GetSystemService(Context.MediaSessionService)!;

    public bool HasAccess =>
        ((NotificationManager)_ctx.GetSystemService(Context.NotificationService)!).IsNotificationListenerAccessGranted(Listener);

    /// <summary>Opens Android's page for granting Notification access, straight to this app where Android allows it.</summary>
    public void OpenAccessSettings()
    {
        var intent = new Intent("android.settings.NOTIFICATION_LISTENER_DETAIL_SETTINGS")
            .PutExtra("android.provider.extra.NOTIFICATION_LISTENER_COMPONENT_NAME", Listener.FlattenToString())
            .AddFlags(ActivityFlags.NewTask);
        try { _ctx.StartActivity(intent); }
        catch (ActivityNotFoundException) { _ctx.StartActivity(new Intent("android.settings.ACTION_NOTIFICATION_LISTENER_SETTINGS").AddFlags(ActivityFlags.NewTask)); }
    }

    /// <summary>Apps that answer "play from search", or that offer a media browser (as music apps do for Android Auto).</summary>
    public IReadOnlyList<MusicApp> FindApps()
    {
        var pm = _ctx.PackageManager!;
#pragma warning disable CA1422, CS0618 // the flags-object overloads are API 33+; the app runs on 31+
        var search = pm.QueryIntentActivities(new Intent(MediaStore.IntentActionMediaPlayFromSearch), 0)
            .Select(r => r.ActivityInfo?.PackageName).OfType<string>().ToHashSet();
        var browsers = pm.QueryIntentServices(new Intent("android.media.browse.MediaBrowserService"), 0)
            .Select(r => r.ServiceInfo?.PackageName).OfType<string>().ToHashSet();
#pragma warning restore CA1422, CS0618
        return search.Union(browsers)
            .Where(p => p != _ctx.PackageName)
            .Select(p => new MusicApp(p, Label(pm, p), search.Contains(p), browsers.Contains(p)))
            .OrderBy(a => a.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    static string Label(PackageManager pm, string package)
    {
        try
        {
#pragma warning disable CA1422, CS0618
            return pm.GetApplicationLabel(pm.GetApplicationInfo(package, 0)) ?? package;
#pragma warning restore CA1422, CS0618
        }
        catch (PackageManager.NameNotFoundException) { return package; }
    }

    /// <summary>Starts following the phone's media sessions. Needs Notification access; does nothing without it.</summary>
    public void Start()
    {
        if (!HasAccess || _sessionsListener is not null) return;
        _sessionsListener = new SessionsListener(this);
        Sessions.AddOnActiveSessionsChangedListener(_sessionsListener, Listener, _main);
        Attach(Sessions.GetActiveSessions(Listener));
        _log("Music: following the phone's media sessions.");
    }

    public void Stop()
    {
        if (_sessionsListener is not null)
        {
            try { Sessions.RemoveOnActiveSessionsChangedListener(_sessionsListener); } catch { }
            _sessionsListener = null;
        }
        foreach (var (controller, callback) in _watched.Values) controller.UnregisterCallback(callback);
        _watched.Clear();
    }

    void Attach(IList<MediaController>? controllers)
    {
        var live = controllers ?? [];
        foreach (var gone in _watched.Keys.Except(live.Select(c => c.PackageName!)).ToList())
        {
            _watched[gone].Controller.UnregisterCallback(_watched[gone].Callback);
            _watched.Remove(gone);
        }
        foreach (var controller in live)
        {
            var package = controller.PackageName!;
            if (package == _ctx.PackageName || _watched.ContainsKey(package)) continue;
            var callback = new ControllerCallback(this, controller);
            controller.RegisterCallback(callback, _main);
            _watched[package] = (controller, callback);
            Report(controller);
        }
    }

    MediaController? ControllerFor(string package) =>
        _watched.TryGetValue(package, out var w) ? w.Controller
            : HasAccess ? Sessions.GetActiveSessions(Listener)?.FirstOrDefault(c => c.PackageName == package) : null;

    /// <summary>
    /// Asks <paramref name="package"/> to play <paramref name="query"/>. Returns a line for the screen saying which
    /// way worked, or why none did. With <paramref name="justThisSong"/> the app is paused when the song ends.
    /// </summary>
    public async Task<string> PlayAsync(string package, string query, PlayMethod method, bool justThisSong)
    {
        _target = package;
        _songTitle = null;
        _armedAt = DateTime.UtcNow;
        _justThisSong = justThisSong;
        _log($"Music: play \"{query}\" in {package}, method {method}, {(justThisSong ? "just this song" : "keep playing")}. Access: {HasAccess}. Screen on: {ScreenOn}.");

        PlayMethod[] order = method == PlayMethod.Auto ? [PlayMethod.Session, PlayMethod.Browser, PlayMethod.OpenApp] : [method];
        var tried = new List<string>();
        foreach (var how in order)
        {
            string? problem;
            try
            {
                problem = how switch
                {
                    PlayMethod.Session => PlayThroughSession(package, query),
                    PlayMethod.Browser => await PlayThroughBrowserAsync(package, query),
                    _ => OpenApp(package, query),
                };
            }
            catch (Exception ex)
            {
                problem = $"{ex.GetType().Name}: {ex.Message}";
            }
            if (problem is null)
            {
                if (!HasAccess)
                {
                    _log($"Music: {how} sent; can't check it started without Notification access.");
                    return $"Asked through {Name(how)}. Without Notification access I can't tell whether it started.";
                }
                if (await StartedPlayingAsync(package))
                {
                    _log($"Music: {how} worked, playing within {(DateTime.UtcNow - _armedAt).TotalSeconds:0.0} s.");
                    return $"Playing, through {Name(how)}.";
                }
                problem = "the app didn't start playing within 8 s";
            }
            _log($"Music: {how} failed: {problem}.");
            tried.Add($"{Name(how)}: {problem}");
        }
        _target = null;
        return "Didn't play. " + string.Join("; ", tried) + ".";
    }

    static string Name(PlayMethod method) => method switch
    {
        PlayMethod.Session => "the app's media session",
        PlayMethod.Browser => "the app's media browser",
        PlayMethod.OpenApp => "opening the app",
        _ => method.ToString(),
    };

    bool ScreenOn => ((PowerManager)_ctx.GetSystemService(Context.PowerService)!).IsInteractive;

    string? PlayThroughSession(string package, string query)
    {
        if (!HasAccess) return "needs Notification access";
        var controller = ControllerFor(package);
        if (controller is null) return "the app has no media session yet (play something in it once)";
        var actions = controller.PlaybackState?.Actions ?? 0;
        if ((actions & PlaybackState.ActionPlayFromSearch) == 0)
            _log($"Music: {package}'s session doesn't list play-from-search (actions {actions}); trying anyway.");
        controller.GetTransportControls().PlayFromSearch(query, new Bundle());
        return null;
    }

    async Task<string?> PlayThroughBrowserAsync(string package, string query)
    {
        var pm = _ctx.PackageManager!;
#pragma warning disable CA1422, CS0618
        var service = pm.QueryIntentServices(new Intent("android.media.browse.MediaBrowserService").SetPackage(package), 0).FirstOrDefault()?.ServiceInfo;
#pragma warning restore CA1422, CS0618
        if (service is null) return "the app has no media browser";

        var connected = new TaskCompletionSource<MediaBrowser?>(TaskCreationOptions.RunContinuationsAsynchronously);
        MediaBrowser? browser = null;
        _main.Post(() =>
        {
            browser = new MediaBrowser(_ctx, new ComponentName(service.PackageName!, service.Name!), new BrowserCallback(connected, () => browser), null);
            browser.Connect();
        });
        var done = await Task.WhenAny(connected.Task, Task.Delay(TimeSpan.FromSeconds(6)));
        if (done != connected.Task || connected.Task.Result is not { } ok)
        {
            _main.Post(() => browser?.Disconnect());
            return done != connected.Task ? "the media browser didn't answer" : "the app refused the connection";
        }
        var controller = new MediaController(_ctx, ok.SessionToken);
        controller.GetTransportControls().PlayFromSearch(query, new Bundle());
        // Stay connected a little: some apps drop the request if the caller disconnects at once.
        _ = Task.Delay(TimeSpan.FromSeconds(15)).ContinueWith(_ => _main.Post(() => ok.Disconnect()));
        return null;
    }

    string? OpenApp(string package, string query)
    {
        var intent = new Intent(MediaStore.IntentActionMediaPlayFromSearch)
            .SetPackage(package)
            .PutExtra(MediaStore.ExtraMediaFocus, "vnd.android.cursor.item/*")
            .PutExtra(SearchManager.Query, query)
            .AddFlags(ActivityFlags.NewTask);
        _ctx.StartActivity(intent);
        return null;
    }

    async Task<bool> StartedPlayingAsync(string package)
    {
        var until = DateTime.UtcNow + Verify;
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(400);
            var state = ControllerFor(package)?.PlaybackState?.State;
            if (state == PlaybackStateCode.Playing && (DateTime.UtcNow - _armedAt) > TimeSpan.FromSeconds(0.5)) return true;
        }
        return false;
    }

    public void Pause() => Transport(t => t.Pause(), "pause");

    public void Resume() => Transport(t => t.Play(), "resume");

    public void Next() => Transport(t => t.SkipToNext(), "next");

    public void StopMusic()
    {
        Transport(t => t.Pause(), "stop");
        _target = null;
        _songTitle = null;
    }

    /// <summary>True when the app being followed (the last one asked to play, else whatever is playing) is playing.</summary>
    public bool IsPlaying => Current?.State == "playing";

    void Transport(Action<MediaController.TransportControls> act, string what)
    {
        var package = _target ?? Current?.Package;
        var controller = package is null ? null : ControllerFor(package);
        if (controller is null)
        {
            _log($"Music: nothing to {what} (no session to control).");
            return;
        }
        act(controller.GetTransportControls());
        _log($"Music: {what} sent to {package}.");
    }

    void Report(MediaController controller)
    {
        var package = controller.PackageName!;
        var metadata = controller.Metadata;
        var title = metadata?.GetString(MediaMetadata.MetadataKeyTitle);
        var artist = metadata?.GetString(MediaMetadata.MetadataKeyArtist);
        var duration = metadata?.GetLong(MediaMetadata.MetadataKeyDuration) ?? 0;
        var playback = controller.PlaybackState;
        var state = playback?.State switch
        {
            PlaybackStateCode.Playing => "playing",
            PlaybackStateCode.Paused => "paused",
            PlaybackStateCode.Buffering or PlaybackStateCode.Connecting => "loading",
            PlaybackStateCode.Stopped => "stopped",
            PlaybackStateCode.Error => "error",
            PlaybackStateCode.SkippingToNext or PlaybackStateCode.SkippingToPrevious or PlaybackStateCode.SkippingToQueueItem => "skipping",
            _ => "idle",
        };
        var position = playback?.Position ?? 0;

        // Show the app we asked to play; otherwise whichever app is playing, otherwise the last one heard from.
        if (_target is null || _target == package)
            if (_target is not null || state == "playing" || Current is null || Current.Package == package)
                Current = new NowPlaying(package, title, artist, state, position, duration);

        if (_target == package) FollowSong(controller, title, state, position, duration);
        Changed?.Invoke();
    }

    void FollowSong(MediaController controller, string? title, string state, long position, long duration)
    {
        if (_songTitle is null)
        {
            // The first track the app plays after the request is the song (within a minute, to skip stale reports).
            if (state == "playing" && !string.IsNullOrEmpty(title) && DateTime.UtcNow - _armedAt < TimeSpan.FromMinutes(1))
            {
                _songTitle = title;
                _log($"Music: now playing \"{title}\"{(duration > 0 ? $" ({duration / 1000 / 60}:{duration / 1000 % 60:00})" : "")}.");
            }
            return;
        }

        var nextTrack = !string.IsNullOrEmpty(title) && title != _songTitle;
        var finished = state is "stopped" or "idle" || (state == "paused" && duration > 0 && position >= duration - 3000);
        if (!nextTrack && !finished) return;

        var song = _songTitle;
        _songTitle = null;
        _log($"Music: \"{song}\" ended ({(nextTrack ? $"the app moved on to \"{title}\"" : $"state {state}")}).");
        if (_justThisSong && nextTrack)
        {
            controller.GetTransportControls().Pause();
            _log("Music: paused the app (just this song).");
        }
        if (_justThisSong) _target = null;
        SongEnded?.Invoke(song);
    }

    sealed class SessionsListener(MusicControl owner) : Java.Lang.Object, MediaSessionManager.IOnActiveSessionsChangedListener
    {
        public void OnActiveSessionsChanged(IList<MediaController>? controllers) => owner.Attach(controllers);
    }

    sealed class ControllerCallback(MusicControl owner, MediaController controller) : MediaController.Callback
    {
        public override void OnPlaybackStateChanged(PlaybackState? state) => owner.Report(controller);

        public override void OnMetadataChanged(MediaMetadata? metadata) => owner.Report(controller);

        public override void OnSessionDestroyed() => owner.Changed?.Invoke();
    }

    sealed class BrowserCallback(TaskCompletionSource<MediaBrowser?> done, Func<MediaBrowser?> browser) : MediaBrowser.ConnectionCallback
    {
        public override void OnConnected() => done.TrySetResult(browser());

        public override void OnConnectionFailed() => done.TrySetResult(null);

        public override void OnConnectionSuspended() => done.TrySetResult(null);
    }
}

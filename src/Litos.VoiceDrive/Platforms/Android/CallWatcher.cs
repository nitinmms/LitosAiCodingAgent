using Android.Content;
using Android.Media;

namespace Litos.VoiceDrive;

/// <summary>
/// Notices phone calls so the drive can get out of the way (second car test: two calls came in and Litos kept
/// talking over them). Watches the audio mode rather than the call state, because the audio mode needs no
/// READ_PHONE_STATE permission on Android 12+: the phone's call handling switches it to Ringtone while a call
/// rings and InCall while it is answered, and those win over this app's own InCommunication (the call handling is
/// privileged). InCommunication itself is left alone: this app sets it for the car link, and so does any internet
/// calling app, so it says nothing about a real call.
/// </summary>
sealed class CallWatcher : Java.Lang.Object, AudioManager.IOnModeChangedListener
{
    readonly Context _ctx;
    readonly AudioManager _audio;
    readonly Action _started;
    readonly Action _ended;
    readonly Action<string> _log;
    bool _inCall;
    bool _listening;

    public CallWatcher(Context ctx, Action started, Action ended, Action<string> log)
    {
        _ctx = ctx;
        _audio = (AudioManager)ctx.GetSystemService(Context.AudioService)!;
        _started = started;
        _ended = ended;
        _log = log;
    }

    public void Start()
    {
        _audio.AddOnModeChangedListener(_ctx.MainExecutor!, this);
        _listening = true;
        OnModeChanged((int)_audio.Mode); // a drive started while a call is already going on
    }

    public void Stop()
    {
        if (!_listening) return;
        _audio.RemoveOnModeChangedListener(this);
        _listening = false;
    }

    public void OnModeChanged(int mode)
    {
        var call = IsCall((Mode)mode);
        if (call == _inCall) return;
        _inCall = call;
        _log(call ? $"Phone call ({(Mode)mode}): pausing Litos." : "Phone call over.");
        if (call) _started();
        else _ended();
    }

    static bool IsCall(Mode mode) =>
        mode is Mode.Ringtone or Mode.InCall or Mode.CallScreening or Mode.CallRedirect;
}

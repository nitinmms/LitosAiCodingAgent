using Android;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.Telephony;

namespace Litos.VoiceDrive;

/// <summary>
/// Notices phone calls so the drive gets out of the way: it stops talking and, above all, lets go of the car's
/// hands-free link, which the car shows as a call of its own.
/// Two signals, either of which counts:
/// - The call state (ringing, answered, idle) from TelephonyManager. Needs the Phone permission
///   (READ_PHONE_STATE). Added after the third car test (2026-12-16): a call rang while Litos held the car link,
///   the car never played the ring, and the audio mode below never changed, so the app didn't notice the call.
/// - The audio mode: the phone's call handling switches it to Ringtone or InCall. It needs no permission, so it
///   stays as the fallback. InCommunication is left alone: this app sets it for the car link itself.
/// Every audio-mode change is logged, so a drive log shows what the phone did during a call.
/// </summary>
sealed class CallWatcher : Java.Lang.Object, AudioManager.IOnModeChangedListener
{
    readonly Context _ctx;
    readonly AudioManager _audio;
    readonly TelephonyManager _telephony;
    readonly Action _started;
    readonly Action _ended;
    readonly Action<string> _log;
    readonly object _gate = new();
    PhoneState? _phoneState;
    bool _phoneBusy, _modeCall, _inCall, _listening;

    public CallWatcher(Context ctx, Action started, Action ended, Action<string> log)
    {
        _ctx = ctx;
        _audio = (AudioManager)ctx.GetSystemService(Context.AudioService)!;
        _telephony = (TelephonyManager)ctx.GetSystemService(Context.TelephonyService)!;
        _started = started;
        _ended = ended;
        _log = log;
    }

    public static bool HasPhonePermission(Context ctx) =>
        ctx.CheckSelfPermission(Manifest.Permission.ReadPhoneState) == Permission.Granted;

    public void Start()
    {
        _audio.AddOnModeChangedListener(_ctx.MainExecutor!, this);
        _listening = true;
        if (HasPhonePermission(_ctx))
        {
            _phoneState = new PhoneState(this);
            _telephony.RegisterTelephonyCallback(_ctx.MainExecutor!, _phoneState);
            _log("Watching for calls (call state and audio mode).");
        }
        else
        {
            _log("No Phone permission: watching for calls by audio mode only, which can miss a call while Litos is talking.");
        }
        OnModeChanged((int)_audio.Mode); // a drive started while a call is already going on
    }

    public void Stop()
    {
        if (!_listening) return;
        _audio.RemoveOnModeChangedListener(this);
        if (_phoneState is not null) _telephony.UnregisterTelephonyCallback(_phoneState);
        _phoneState = null;
        _listening = false;
    }

    public void OnModeChanged(int mode)
    {
        _log($"Audio mode: {(Mode)mode}.");
        lock (_gate) _modeCall = IsCall((Mode)mode);
        Update($"audio mode {(Mode)mode}");
    }

    void OnCallState(int state)
    {
        var name = state switch { 1 => "ringing", 2 => "answered or dialling", _ => "idle" };
        _log($"Call state: {name}.");
        lock (_gate) _phoneBusy = state != 0; // TelephonyManager.CALL_STATE_IDLE
        Update($"call {name}");
    }

    void Update(string why)
    {
        bool call;
        lock (_gate)
        {
            call = _phoneBusy || _modeCall;
            if (call == _inCall) return;
            _inCall = call;
        }
        _log(call ? $"Phone call ({why}): pausing Litos and letting go of the car." : "Phone call over.");
        if (call) _started();
        else _ended();
    }

    static bool IsCall(Mode mode) =>
        mode is Mode.Ringtone or Mode.InCall or Mode.CallScreening or Mode.CallRedirect;

    sealed class PhoneState(CallWatcher owner) : TelephonyCallback, TelephonyCallback.ICallStateListener
    {
        public void OnCallStateChanged(int state) => owner.OnCallState(state);
    }
}

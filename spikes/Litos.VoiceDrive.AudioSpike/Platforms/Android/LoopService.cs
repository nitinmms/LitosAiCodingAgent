using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace Litos.VoiceDrive.AudioSpike;

/// <summary>
/// Keeps the app alive with the screen locked during the hands-free test: a microphone-type foreground
/// service (Android 14+ requires the type) plus a partial wake lock. The listening itself runs in AudioSpike.
/// </summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMicrophone)]
public sealed class LoopService : Service
{
    const string ChannelId = "audio-test";
    PowerManager.WakeLock? _wakeLock;

    public static void Start(Context ctx) => ctx.StartForegroundService(new Intent(ctx, typeof(LoopService)));
    public static void Stop(Context ctx) => ctx.StopService(new Intent(ctx, typeof(LoopService)));

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var notifications = (NotificationManager)GetSystemService(NotificationService)!;
        notifications.CreateNotificationChannel(new NotificationChannel(ChannelId, "Audio test", NotificationImportance.Low));
        var open = PendingIntent.GetActivity(this, 0, new Intent(this, typeof(MainActivity)), PendingIntentFlags.Immutable);
        var notification = new Notification.Builder(this, ChannelId)
            .SetContentTitle("Litos audio test")!
            .SetContentText("Listening for “Litos”")!
            .SetSmallIcon(ApplicationInfo!.Icon)!
            .SetContentIntent(open)!
            .SetOngoing(true)!
            .Build()!;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
            StartForeground(1, notification, ForegroundService.TypeMicrophone);
        else
            StartForeground(1, notification);

        if (_wakeLock is null)
        {
            var power = (PowerManager)GetSystemService(PowerService)!;
            _wakeLock = power.NewWakeLock(WakeLockFlags.Partial, "LitosAudioTest:loop")!;
            _wakeLock.Acquire(30 * 60 * 1000L);
        }
        AudioSpike.Instance.Log("Foreground service started (microphone type) with a partial wake lock.");
        return StartCommandResult.NotSticky;
    }

    public override void OnDestroy()
    {
        if (_wakeLock?.IsHeld == true) _wakeLock.Release();
        _wakeLock = null;
        AudioSpike.Instance.Log("Foreground service stopped.");
        base.OnDestroy();
    }
}

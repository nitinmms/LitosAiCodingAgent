using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace Litos.VoiceDrive;

// The car's voice/call button over Bluetooth hands-free may ask the phone for a voice assistant
// (VOICE_SEARCH_HANDS_FREE). Registered so that, if Android offers Voice Drive, it acts as the Talk button.
[IntentFilter(["android.speech.action.VOICE_SEARCH_HANDS_FREE", "android.intent.action.VOICE_COMMAND"], Categories = [Intent.CategoryDefault])]
[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    /// <summary>The "Litos sent you a file" notification, or something shared (<see cref="ShareActivity"/>): open the app on its Files screen.</summary>
    public const string OpenFilesAction = "com.litos.voicedrive.OPEN_FILES";

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var wanted = new List<string> { Manifest.Permission.RecordAudio, Manifest.Permission.BluetoothConnect, Manifest.Permission.ReadPhoneState };
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) wanted.Add(Manifest.Permission.PostNotifications);
        var missing = wanted.Where(p => CheckSelfPermission(p) != Permission.Granted).ToArray();
        if (missing.Length > 0) RequestPermissions(missing, 1);
        _ = DriveHost.Instance.InitAsync(this);
        HandleVoiceButton(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        HandleVoiceButton(intent);
    }

    static void HandleVoiceButton(Intent? intent)
    {
        var action = intent?.Action;
        if (action is null || action == Intent.ActionMain) return;
        if (action == OpenFilesAction)
        {
            DriveHost.Instance.RequestPage("files");
            return;
        }
        DriveHost.Instance.Log.Write($"Car voice button ({action}).");
        DriveHost.Instance.Press();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        for (var i = 0; i < permissions.Length; i++)
            DriveHost.Instance.Log.Write($"Permission {permissions[i].Split('.').Last()}: {grantResults[i]}");
    }

    public static bool HasMicrophone(Context ctx) => ctx.CheckSelfPermission(Manifest.Permission.RecordAudio) == Permission.Granted;

    public static bool BatteryUnrestricted(Context ctx) =>
        ((PowerManager)ctx.GetSystemService(PowerService)!).IsIgnoringBatteryOptimizations(ctx.PackageName);

    public static void OpenAppSettings(Context ctx) =>
        ctx.StartActivity(new Intent(Android.Provider.Settings.ActionApplicationDetailsSettings, Android.Net.Uri.Parse("package:" + ctx.PackageName))
            .AddFlags(ActivityFlags.NewTask));
}

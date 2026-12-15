using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace Litos.VoiceDrive.AudioSpike;

// The car's call / voice button over Bluetooth hands-free asks the phone to start a voice assistant
// (VOICE_SEARCH_HANDS_FREE). Registering for it tests whether that button can mean "talk to Litos".
[IntentFilter(["android.speech.action.VOICE_SEARCH_HANDS_FREE", "android.intent.action.VOICE_COMMAND"], Categories = [Intent.CategoryDefault])]
[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        AudioSpike.Instance.Init(this);
        var wanted = new List<string> { Manifest.Permission.RecordAudio };
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) wanted.Add(Manifest.Permission.BluetoothConnect);
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) wanted.Add(Manifest.Permission.PostNotifications);
        var missing = wanted.Where(p => CheckSelfPermission(p) != Permission.Granted).ToArray();
        if (missing.Length > 0) RequestPermissions(missing, 1);
        AudioSpike.Instance.OnLaunchIntent(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        AudioSpike.Instance.OnLaunchIntent(intent);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        for (var i = 0; i < permissions.Length; i++)
            AudioSpike.Instance.Log($"Permission {permissions[i].Split('.').Last()}: {grantResults[i]}");
    }
}

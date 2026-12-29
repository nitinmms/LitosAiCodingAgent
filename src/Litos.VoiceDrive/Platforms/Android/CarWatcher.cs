using Android.Content;
using Android.Media;
using Android.OS;

namespace Litos.VoiceDrive;

/// <summary>
/// Whether the phone is connected to the car, only to show it on Home (nothing depends on it), taken to mean: a Bluetooth hands-free (SCO) device is available.
/// A Bluetooth speaker with a microphone counts too, which is what a desk test uses.
/// </summary>
sealed class CarWatcher : AudioDeviceCallback
{
    readonly AudioManager _audio;

    public CarWatcher(Context ctx)
    {
        _audio = (AudioManager)ctx.GetSystemService(Context.AudioService)!;
        Refresh();
        _audio.RegisterAudioDeviceCallback(this, new Handler(Looper.MainLooper!));
    }

    public bool Connected { get; private set; }
    public string? CarName { get; private set; }
    public event Action? Changed;

    public override void OnAudioDevicesAdded(AudioDeviceInfo[]? addedDevices) => Refresh();
    public override void OnAudioDevicesRemoved(AudioDeviceInfo[]? removedDevices) => Refresh();

    void Refresh()
    {
        var sco = HandsFreeDevice(_audio);
        var connected = sco is not null;
        var name = sco?.ProductName;
        if (connected == Connected && name == CarName) return;
        Connected = connected;
        CarName = name;
        Changed?.Invoke();
    }

    public static AudioDeviceInfo? HandsFreeDevice(AudioManager audio) =>
        OperatingSystem.IsAndroidVersionAtLeast(31)
            ? audio.AvailableCommunicationDevices.FirstOrDefault(d => d.Type == AudioDeviceType.BluetoothSco)
            : audio.GetDevices(GetDevicesTargets.Outputs)?.FirstOrDefault(d => d.Type == AudioDeviceType.BluetoothSco);
}

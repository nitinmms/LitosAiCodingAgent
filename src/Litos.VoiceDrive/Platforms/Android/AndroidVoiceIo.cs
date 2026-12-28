using Android.Content;
using Android.Media;
using Litos.VoiceDrive.Core.Drive;
using Litos.VoiceDrive.Core.WakeWord;

namespace Litos.VoiceDrive;

/// <summary>
/// <see cref="IVoiceIo"/> on Android, as proven in the car audio test (docs/ReadMe_VoiceDrive.md §13.2):
/// openWakeWord on the phone mic while waiting, then the car's hands-free link for the live conversation.
/// </summary>
sealed class AndroidVoiceIo : IVoiceIo, IDisposable
{
    readonly AudioManager _audio;
    readonly WakeWordDetector _detector;
    readonly CarWatcher _car;
    readonly Func<VoiceSettings> _settings;
    readonly Action<string> _log;
    readonly ToneGenerator _tones = new(Android.Media.Stream.VoiceCall, 70);
    bool _carOn;

    public AndroidVoiceIo(Context ctx, WakeWordDetector detector, CarWatcher car, Func<VoiceSettings> settings, Action<string> log)
    {
        _audio = (AudioManager)ctx.GetSystemService(Context.AudioService)!;
        _detector = detector;
        _car = car;
        _settings = settings;
        _log = log;
    }

    // ---------- waiting for the wake word ----------

    public async Task WaitForWakeWordAsync(CancellationToken ct)
    {
        while (true)
        {
            var onlyInCar = _settings().OnlyInCar;
            if (onlyInCar && !_car.Connected)
            {
                _log("Waiting for the car to connect before listening.");
                await _car.WaitConnectedAsync(ct);
                _log($"Car connected: {_car.CarName}.");
            }

            var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var listener = new WakeListener(_detector, _settings().WakeThreshold, _log);
            using var stop = ct.Register(() =>
            {
                listener.Stop();
                heard.TrySetCanceled(ct);
            });
            listener.Start(_ => heard.TrySetResult(), ex => heard.TrySetException(ex));

            using var carGone = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var disconnected = onlyInCar ? _car.WaitDisconnectedAsync(carGone.Token) : Task.Delay(Timeout.Infinite, carGone.Token);
            var first = await Task.WhenAny(heard.Task, disconnected);
            carGone.Cancel();
            listener.Stop();
            if (first == heard.Task)
            {
                await heard.Task;
                return;
            }
            ct.ThrowIfCancellationRequested();
            _log("Car disconnected: stopped listening for the wake word.");
        }
    }

    // ---------- car audio ----------

    public async Task UseCarAudioAsync(CancellationToken ct)
    {
        if (_carOn) return;
        _carOn = true;
        _audio.Mode = Mode.InCommunication;
        var handsFree = CarWatcher.HandsFreeDevice(_audio);
        if (handsFree is null)
        {
            // No car or Bluetooth headset: use the phone's loudspeaker so a desk test can still be heard.
            var speaker = _audio.AvailableCommunicationDevices.FirstOrDefault(d => d.Type == AudioDeviceType.BuiltinSpeaker);
            if (speaker is not null) _audio.SetCommunicationDevice(speaker);
            _log("No hands-free device: using the phone's speaker.");
            return;
        }
        if (!_audio.SetCommunicationDevice(handsFree))
        {
            _log($"The phone refused to switch to {handsFree.ProductName}.");
            return;
        }
        // The switch completes a moment later (about 0.5 s in the car test); speaking before it clips the first words.
        var until = DateTime.Now.AddSeconds(3);
        while (_audio.CommunicationDevice?.Type != AudioDeviceType.BluetoothSco && DateTime.Now < until)
            await Task.Delay(50, ct);
        await Task.Delay(300, ct);
        _log(_audio.CommunicationDevice?.Type == AudioDeviceType.BluetoothSco
            ? $"Speaking through {handsFree.ProductName}."
            : $"{handsFree.ProductName} didn't take the audio within 3 s; carrying on.");
    }

    public void ReleaseCarAudio()
    {
        if (!_carOn) return;
        _carOn = false;
        _audio.ClearCommunicationDevice();
        _audio.Mode = Mode.Normal;
    }

    public void PlayTone(DriveTone tone) => _tones.StartTone(tone switch
    {
        DriveTone.Thinking => Tone.PropAck,
        DriveTone.Unavailable => Tone.PropNack, // falling: something didn't work
        DriveTone.Sleeping => Tone.PropPrompt, // standing by until the wake word
        DriveTone.Reminder => Tone.CdmaAlertAutoredialLite, // a reminder is due: a conversation opens to say it
        _ => Tone.PropBeep2,
    }, tone switch { DriveTone.Unavailable => 400, DriveTone.Sleeping => 300, DriveTone.Reminder => 700, _ => 150 });

    public void Dispose()
    {
        ReleaseCarAudio();
        _tones.Release();
    }
}

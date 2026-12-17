# Litos Voice Drive for iPhone

The iPhone version of `src/Litos.VoiceDrive` (Android): talk to Litos on your PC from the car. Same screens, same
pairing code, same AWS queues and the same conversation rules (docs/ReadMe_VoiceDrive.md). SwiftUI, iOS 17 or later,
so it runs on iOS 26.6.

## Build and run

```sh
brew install xcodegen               # once
./scripts/fetch-onnxruntime.sh      # once: ONNX Runtime from Microsoft's NuGet package, into Vendor/ (not committed)
xcodegen                            # after adding or removing files (project.yml is the source of truth)
open LitosVoiceDrive.xcodeproj
```

- **On an iPhone running iOS 26.x you need Xcode 26.** Older Xcode can't install apps on an iOS 26 phone. In Xcode, pick
  your team under Signing & Capabilities (or set `DEVELOPMENT_TEAM` in project.yml), connect the phone, and Run. A
  free Apple ID works for sideloading; the app then has to be re-signed every 7 days.
- **In the Simulator** everything except the car runs: the wake word and speech recognition use the Mac's
  microphone, and answers play on the Mac's speakers. The Simulator has no camera, so pair with **Read the code from a
  photo**: screenshot the QR code on the PC's Voice page, drag the screenshot onto the Simulator (it goes into Photos),
  then pick it. Turn off Settings › Only listen in the car, since the Simulator never connects to a car.

## Tests

The shared logic in `App/Core` is plain Swift, tested on the Mac the way Litos.VoiceDrive.Core is tested on a PC:

```sh
swift test
```

Those are the C# tests ported one for one (conversation flow, pairing, the link check, the wake word against the same
WAV clips), plus checks of the JSON the .NET side writes and of AWS request signing. In Xcode they are the
`LitosVoiceDriveTests` target (Product › Test).

## How it maps to Android

| Android | iPhone |
|---|---|
| Litos.VoiceDrive.Core (C#) | `App/Core`: Swift port of DriveSession, pairing, the protocol and the openWakeWord engine |
| AWS SDK for SQS | `SqsPhoneQueue`: SQS's JSON API with Signature V4 signing (CryptoKit); no SDK |
| ONNX Runtime (NuGet) | ONNX Runtime's C API from the iOS framework in the same NuGet package |
| Microphone foreground service + wake lock | The microphone runs for the whole drive in the `audio` background mode, which keeps the app alive with the screen locked |
| SpeechRecognizer | iOS speech recognition (Speech framework), on the phone when iOS supports it for the language |
| TextToSpeech, voice-call audio | AVSpeechSynthesizer in voice-chat mode, routed to the car's Bluetooth hands-free |
| CarWatcher (Bluetooth SCO device) | `CarWatcher`: a Bluetooth or CarPlay audio route |
| CallWatcher (call state, audio mode) | `CallWatcher`: CallKit's call observer, no permission needed |
| MediaSession buttons | `MediaButtons`: remote commands, off by default (see below) |
| Pairing in SecureStorage (Keystore) | Keychain, this device only, readable after first unlock |
| Download/Litos | The Files app, On My iPhone › Voice Drive › Litos |
| Car voice button (VOICE_SEARCH_HANDS_FREE) | Not on iPhone: the car's voice button always opens Siri |

## Differences to know about

- **Steering-wheel buttons are a setting, off by default.** iOS only sends them to the app that is playing audio. Turning
  it on makes Voice Drive that app, which pauses music playing from the phone itself. Off, music keeps playing and the
  wake word is the way in.
- **"Only listen in the car"** goes by the audio route, so it sees a car that plays media over Bluetooth (almost every
  car), or CarPlay. A car with only hands-free calling isn't noticed until the first conversation; turn the setting off
  for one of those.
- The orange microphone dot stays on during a drive. That is iOS showing the wake-word listening, as Android's ongoing
  notification does.
- Not yet tried in a car. The audio switching (car on and off, calls) follows Apple's documented behaviour and the
  Android car tests, but needs its own car test, as Android had.

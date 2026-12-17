import SwiftUI

/// Settings (Android: Components/Pages/Settings.razor).
struct SettingsView: View {
    @EnvironmentObject var host: DriveHost
    @Binding var path: [Page]
    @State private var testing = false
    @State private var testResult: String?
    @State private var confirmUnpair = false

    private var s: VoiceSettings { host.settings }

    private func update(_ change: (inout VoiceSettings) -> Void) {
        var new = host.settings
        change(&new)
        host.saveSettings(new)
    }

    /// 1–10, higher = more sensitive; the threshold is 0.85 − 0.05 × sensitivity, as on Android.
    private var sensitivity: Binding<Double> {
        Binding(get: { Double(((0.85 - s.wakeThreshold) / 0.05).rounded()) },
                set: { value in update { $0.wakeThreshold = 0.85 - Float(value) * 0.05 } })
    }

    var body: some View {
        Screen {
            Card(title: "Wake word") {
                Row(label: "Wake word", sub: "Say it, then your question. A “Litos” wake word comes later.", divider: false) {
                    Text("“\(DriveHost.wakeWordSpoken)”").font(.system(size: 14)).foregroundStyle(Theme.soft)
                }
                sliderRow(label: "Sensitivity: \(Int(sensitivity.wrappedValue)) of 10",
                          sub: "Higher hears you over road noise, but wakes by mistake more often",
                          value: sensitivity, range: 1...10, step: 1)
                Row(label: "Follow-ups without the wake word", sub: "Keep listening briefly after an answer") {
                    Picker("", selection: Binding(get: { s.followUpSeconds }, set: { v in update { $0.followUpSeconds = v } })) {
                        Text("Off").tag(0); Text("8 s").tag(8); Text("15 s").tag(15)
                    }
                    .pickerStyle(.menu).tint(Theme.amber)
                }
            }

            Card(title: "Listening") {
                Row(label: "Only listen in the car",
                    sub: "Listens for the wake word only while the phone is connected to the car (or another Bluetooth audio device)",
                    divider: false) {
                    Toggle("", isOn: Binding(get: { s.onlyInCar }, set: { v in update { $0.onlyInCar = v } })).labelsHidden().tint(Theme.amber)
                }
                Row(label: "Language", sub: "For recognising you and for the voice") {
                    Picker("", selection: Binding(get: { s.language }, set: { v in update { $0.language = v } })) {
                        Text("English (India)").tag("en-IN"); Text("English (UK)").tag("en-GB"); Text("English (US)").tag("en-US")
                    }
                    .pickerStyle(.menu).tint(Theme.amber)
                }
                Row(label: "Recognise speech on the iPhone",
                    sub: "iOS's built-in recogniser, after the wake word only. On: offline where iOS supports it. Off: Apple's servers, which can be more accurate.") {
                    Toggle("", isOn: Binding(get: { s.onDeviceSpeech }, set: { v in update { $0.onDeviceSpeech = v } })).labelsHidden().tint(Theme.amber)
                }
                Row(label: "Answer sooner when you've finished",
                    sub: "Sends your question after a short pause (0.8 s) when the sentence sounds finished, and waits the full 1.4 s after words like \"and\" or \"um\". Turn off if it cuts you off.") {
                    Toggle("", isOn: Binding(get: { s.quickEndOfSpeech }, set: { v in update { $0.quickEndOfSpeech = v } })).labelsHidden().tint(Theme.amber)
                }
                Row(label: "Interrupt by saying \"Hey Jarvis\"",
                    sub: "While Litos is talking or working, the wake word cuts it off and it listens to you. Say \"stop\" or \"never mind\" to end there.") {
                    Toggle("", isOn: Binding(get: { s.interruptByVoice }, set: { v in update { $0.interruptByVoice = v } })).labelsHidden().tint(Theme.amber)
                }
                Row(label: "Steering-wheel buttons",
                    sub: "Next/Previous on the wheel act as Talk and Interrupt. iOS only sends them to the app playing audio, so music playing from this phone pauses during a drive. Takes effect at the next Start.") {
                    Toggle("", isOn: Binding(get: { s.steeringWheelButtons }, set: { v in update { $0.steeringWheelButtons = v } })).labelsHidden().tint(Theme.amber)
                }
            }

            Card(title: "Voice") {
                sliderRow(label: String(format: "Speaking speed: %.1f×", s.speechRate), sub: nil,
                          value: Binding(get: { Double(s.speechRate) }, set: { v in update { $0.speechRate = Float((v * 10).rounded() / 10) } }),
                          range: 0.7...1.5, step: 0.1, divider: false)
                Row(label: "iOS's built-in voice", sub: "For a nicer voice, download an Enhanced or Premium one in Settings › Accessibility › Spoken Content › Voices.") {
                    SmallButton(title: "Play a sample") { host.playSample() }
                }
            }

            Card(title: "Your PC") {
                if let p = host.pairing {
                    Row(label: p.deviceId, sub: "Paired \(p.pairedAt.formatted(date: .abbreviated, time: .omitted)) · key \(p.maskedKeyId) · \(p.region)", divider: false) {
                        Text(host.pcOnline == true ? "Online" : host.pcOnline == false ? "Not answering" : "")
                            .font(.system(size: 14)).foregroundStyle(host.pcOnline == true ? Theme.good : Theme.bad)
                    }
                    Row(label: "If the PC is slow", sub: "Says “still trying” after 10 s, gives up after 30 s")
                    VStack(alignment: .leading, spacing: 8) {
                        Theme.divider.frame(height: 1)
                        HStack(spacing: 10) {
                            SmallButton(title: testing ? "Testing…" : "Test", disabled: testing) { Task { await test() } }
                            SmallButton(title: "Pair again") { path.append(.pair) }
                            SmallButton(title: confirmUnpair ? "Tap again to unpair" : "Unpair", danger: true) {
                                if confirmUnpair {
                                    host.unpair()
                                    path.removeAll()
                                } else {
                                    confirmUnpair = true
                                }
                            }
                        }
                        .padding(.horizontal, 16)
                        if let testResult { Text(testResult).font(.system(size: 13)).foregroundStyle(Theme.muted).padding(.horizontal, 16) }
                    }
                    .padding(.bottom, 12)
                } else {
                    Row(label: "Not paired", divider: false) { SmallButton(title: "Pair") { path.append(.pair) } }
                }
            }

            Card(title: "Privacy") {
                Row(label: "What leaves the phone",
                    sub: "Nothing while waiting for the wake word: that runs on the phone. After it, your words are recognised by iOS (on the phone, or by Apple if on-device recognition is off or unavailable), then go to your PC over your AWS queues. Audio is never stored.",
                    divider: false)
            }

            Card(title: "Diagnostics") {
                Row(label: "Version \(Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "?")", divider: false) {
                    HStack(spacing: 10) {
                        ShareLink(item: host.log.fileURL) {
                            Text("Share log").font(.system(size: 14, weight: .semibold)).foregroundStyle(Theme.text)
                                .padding(.horizontal, 14).frame(height: 44)
                                .background(Theme.field, in: RoundedRectangle(cornerRadius: 12))
                                .overlay(RoundedRectangle(cornerRadius: 12).stroke(Theme.border))
                        }
                        SmallButton(title: "App settings") { host.openAppSettings() }
                    }
                }
            }
        }
        .navigationTitle("Settings")
        .navigationBarTitleDisplayMode(.inline)
    }

    private func sliderRow(label: String, sub: String?, value: Binding<Double>, range: ClosedRange<Double>, step: Double,
                           divider: Bool = true) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            if divider { Theme.divider.frame(height: 1) }
            VStack(alignment: .leading, spacing: 3) {
                Text(label).font(.system(size: 15, weight: .medium)).foregroundStyle(Theme.text)
                if let sub { Text(sub).font(.system(size: 13)).foregroundStyle(Theme.muted) }
                Slider(value: value, in: range, step: step).tint(Theme.amber)
            }
            .padding(.horizontal, 16).padding(.vertical, 10)
        }
    }

    private func test() async {
        testing = true
        testResult = nil
        do {
            let latency = try await host.testLink()
            testResult = latency.map { String(format: "Your PC answered in %.1f s.", $0.seconds) }
                ?? "Your PC didn't answer within 10 seconds. Is it on, with Litos running and Voice enabled?"
        } catch {
            testResult = "Couldn't reach AWS: \(error.localizedDescription)"
        }
        testing = false
    }
}

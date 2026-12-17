import SwiftUI

/// The Drive screen (Android: Components/Pages/Home.razor).
struct HomeView: View {
    @EnvironmentObject var host: DriveHost
    @Binding var path: [Page]

    var body: some View {
        VStack(spacing: 16) {
            if host.pairing == nil {
                Spacer()
                hero(title: "Pair with your PC",
                     subtitle: "Voice Drive sends what you say to Litos on your PC and speaks its answers in the car. Pair once with the code on the PC's Voice page.",
                     active: false)
                Spacer()
                BigButton(title: "Pair with your PC", primary: true) { path.append(.pair) }
            } else {
                chips
                warnings
                Spacer(minLength: 0)
                hero(title: title, subtitle: subtitle, active: host.driving)
                if let problem = host.lastProblem {
                    Text(problem).font(.system(size: 15)).foregroundStyle(Theme.bad).multilineTextAlignment(.center)
                }
                Spacer(minLength: 0)
                conversation
                buttons
                Text(host.driving
                     ? "Lock the screen any time; Voice Drive keeps listening." + (host.settings.steeringWheelButtons ? " Steering-wheel Next/Previous = \(actionLabel)." : "")
                     : "Start once before you drive. After that, no need to touch the phone.")
                    .font(.system(size: 12)).foregroundStyle(Theme.faint).multilineTextAlignment(.center)
                    .frame(maxWidth: .infinity)
            }
        }
        .padding(.horizontal, 16).padding(.bottom, 16)
        .background(Theme.background.ignoresSafeArea())
        .navigationTitle("Litos Voice Drive")
        .navigationBarTitleDisplayMode(.inline)
        .toolbar {
            ToolbarItemGroup(placement: .topBarTrailing) {
                Button { path.append(.files) } label: { Image(systemName: "folder") }.accessibilityLabel("Files from Litos")
                Button { path.append(.settings) } label: { Image(systemName: "gearshape") }.accessibilityLabel("Settings")
            }
        }
        .onAppear { host.refreshPermissions() }
    }

    // ---------- pieces ----------

    private var chips: some View {
        HStack(spacing: 10) {
            chip(name: "Car", dot: host.carConnected ? Theme.good : Theme.muted.opacity(0.6),
                 value: host.carConnected ? host.carName ?? "Connected" : "Not connected")
            chip(name: "PC", dot: pcDot, value: pcText)
        }
        .padding(.top, 4)
    }

    private func chip(name: String, dot: Color, value: String) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 6) {
                Circle().fill(dot).frame(width: 8, height: 8)
                Text(name).font(.system(size: 12)).foregroundStyle(Theme.muted)
            }
            Text(value).font(.system(size: 15, weight: .semibold)).foregroundStyle(Theme.text).lineLimit(1)
        }
        .padding(.horizontal, 14).padding(.vertical, 12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Theme.surface, in: RoundedRectangle(cornerRadius: 14))
    }

    @ViewBuilder private var warnings: some View {
        if !host.micAllowed || !host.speechAllowed {
            Warning {
                Text("Voice Drive needs the microphone and speech recognition. Allow them in Settings › Voice Drive.")
                SmallButton(title: "Open Settings") { host.openAppSettings() }
            }
        }
    }

    private func hero(title: String, subtitle: String, active: Bool) -> some View {
        VStack(spacing: 16) {
            Companion(active: active, listening: host.state == .listening || host.state == .speaking)
            Text(title).font(.system(size: 26, weight: .semibold)).foregroundStyle(Theme.text)
            if !subtitle.isEmpty {
                Text(subtitle).font(.system(size: 15)).foregroundStyle(Color(hex: 0xB4BBC5))
                    .multilineTextAlignment(.center).frame(maxWidth: 320)
            }
        }
        .frame(maxWidth: .infinity)
    }

    @ViewBuilder private var conversation: some View {
        let lines = host.transcript.suffix(6)
        if !lines.isEmpty {
            VStack(alignment: .leading, spacing: 8) {
                Text("CONVERSATION").font(.system(size: 12)).tracking(0.6).foregroundStyle(Theme.muted)
                ForEach(Array(lines)) { line in
                    (Text("\(line.who): ").foregroundColor(line.who == "Litos" ? Theme.amber : Theme.muted) + Text(line.text).foregroundColor(Theme.text))
                        .font(.system(size: 14))
                }
            }
            .padding(.horizontal, 16).padding(.vertical, 14)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(Theme.surface, in: RoundedRectangle(cornerRadius: 16))
        }
    }

    private var buttons: some View {
        HStack(spacing: 10) {
            if !host.driving {
                BigButton(title: "Start", primary: true, disabled: !host.micAllowed) { host.startDrive() }
            } else {
                BigButton(title: "Stop") { host.stopDrive() }
                BigButton(title: actionLabel, primary: true, disabled: host.state == .listening || host.state == .stopped) { host.press() }
            }
        }
    }

    // ---------- words ----------

    private var pcDot: Color {
        switch host.pcOnline {
        case true?: return Theme.good
        case false?: return Theme.bad
        case nil: return Theme.muted.opacity(0.6)
        }
    }

    private var pcText: String {
        switch host.pcOnline {
        case true?: return host.pcLatency.map { String(format: "Online · %.1f s", $0.seconds) } ?? "Online"
        case false?: return "Not answering"
        case nil: return host.driving ? "Checking…" : "Not checked"
        }
    }

    private var waitingForCar: Bool { host.settings.onlyInCar && !host.carConnected }

    private var title: String {
        guard host.driving else { return "Ready" }
        switch host.state {
        case .waiting: return waitingForCar ? "Waiting for the car" : "Say “\(DriveHost.wakeWordSpoken)”"
        case .listening: return "Listening…"
        case .sending: return "Sending to your PC…"
        case .working: return "Your PC is on it"
        case .speaking: return "Speaking"
        case .stopped: return "Starting…"
        }
    }

    private var subtitle: String {
        guard host.driving else { return "Tap Start, then say “\(DriveHost.wakeWordSpoken)” and your question." }
        switch host.state {
        case .waiting where waitingForCar:
            return "It starts listening when the phone connects to the car over Bluetooth (you can change this in Settings)."
        case .waiting: return "…then your question, in one go if you like. Car music keeps playing."
        case .working, .speaking: return "Press Interrupt to stop it and ask something else."
        default: return ""
        }
    }

    private var actionLabel: String {
        [.sending, .working, .speaking].contains(host.state) ? "Interrupt" : "Talk now"
    }
}

/// The little robot from the app icon, in an amber ring that breathes while a drive is on.
struct Companion: View {
    let active: Bool
    let listening: Bool
    @State private var pulse = false

    var body: some View {
        ZStack {
            Circle().stroke(active ? Theme.amber.opacity(pulse ? 0.15 : 0.45) : Theme.amberRing, lineWidth: 2)
                .frame(width: 176, height: 176)
                .scaleEffect(active && pulse ? 1.06 : 1)
            Image("Companion").resizable().scaledToFill().frame(width: 140, height: 140)
                .saturation(active ? 1 : 0.2).opacity(active ? 1 : 0.75)
                .scaleEffect(listening ? 1.06 : 1)
                .clipShape(Circle())
                .overlay(Circle().stroke(active ? Theme.amber : Theme.border, lineWidth: 2))
        }
        .frame(width: 184, height: 184)
        .animation(.easeInOut(duration: 0.35), value: listening)
        .onAppear { withAnimation(.easeInOut(duration: 1.6).repeatForever(autoreverses: true)) { pulse = true } }
        .accessibilityHidden(true)
    }
}

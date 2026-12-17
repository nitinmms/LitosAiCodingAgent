import SwiftUI
import UserNotifications

@main
struct LitosVoiceDriveApp: App {
    @UIApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate
    @StateObject private var host = DriveHost()

    var body: some Scene {
        WindowGroup {
            RootView()
                .environmentObject(host)
                .preferredColorScheme(.dark)
                .tint(Theme.amber)
                .onAppear { appDelegate.host = host }
        }
    }
}

struct RootView: View {
    @EnvironmentObject var host: DriveHost
    @State private var path: [Page] = []

    var body: some View {
        NavigationStack(path: $path) {
            HomeView(path: $path)
                .navigationDestination(for: Page.self) { page in
                    switch page {
                    case .pair: PairView(path: $path)
                    case .settings: SettingsView(path: $path)
                    case .files: FilesView(files: host.files)
                    }
                }
        }
        .toolbarBackground(Theme.background, for: .navigationBar)
        // The "Litos sent you a file" notification asks for the Files screen.
        .onChange(of: host.pendingPage) { _, page in
            guard let page else { return }
            host.pendingPage = nil
            path = [page]
        }
    }
}

final class AppDelegate: NSObject, UIApplicationDelegate, UNUserNotificationCenterDelegate {
    weak var host: DriveHost?

    func application(_ application: UIApplication, didFinishLaunchingWithOptions launchOptions: [UIApplication.LaunchOptionsKey: Any]? = nil) -> Bool {
        UNUserNotificationCenter.current().delegate = self
        return true
    }

    /// Show the file notification even while the app is open (it usually isn't on screen while driving anyway).
    func userNotificationCenter(_ center: UNUserNotificationCenter, willPresent notification: UNNotification) async -> UNNotificationPresentationOptions {
        [.banner, .sound]
    }

    func userNotificationCenter(_ center: UNUserNotificationCenter, didReceive response: UNNotificationResponse) async {
        guard response.notification.request.content.userInfo["page"] as? String == "files" else { return }
        await MainActor.run { host?.pendingPage = .files }
    }
}

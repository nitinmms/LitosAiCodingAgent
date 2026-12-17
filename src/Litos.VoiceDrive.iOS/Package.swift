// swift-tools-version:5.10
// Runs the app's tests on the Mac: `swift test` (after scripts/fetch-onnxruntime.sh). The conversation flow, the
// queue link, pairing and the wake-word engine (App/Core) are plain Swift, so they are tested here, the way
// Litos.VoiceDrive.Core is tested on a PC. The iOS app itself is built from LitosVoiceDrive.xcodeproj (project.yml).
import PackageDescription

let vendor = Context.packageDirectory + "/Vendor/macos"

let package = Package(
    name: "LitosVoiceDrive",
    platforms: [.macOS(.v14)],
    targets: [
        .systemLibrary(name: "COnnxRuntime", path: "MacTests/COnnxRuntime"),
        .target(
            name: "LitosVoiceDrive",
            dependencies: ["COnnxRuntime"],
            path: "App/Core",
            exclude: ["LitosVoiceDrive-Bridging-Header.h"],
            linkerSettings: [.unsafeFlags(["-L", vendor, "-Xlinker", "-rpath", "-Xlinker", vendor])]),
        .testTarget(name: "LitosVoiceDriveTests", dependencies: ["LitosVoiceDrive"], path: "Tests"),
    ])

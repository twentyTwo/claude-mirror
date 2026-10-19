// swift-tools-version:5.9
import PackageDescription

// The core engine and the CLI are plain Foundation and also build on Linux (CI and tests);
// the SwiftUI app target only exists on macOS.
var products: [Product] = [
    .library(name: "ClaudeMirrorCore", targets: ["ClaudeMirrorCore"]),
    .executable(name: "claude-mirror", targets: ["claude-mirror"]),
]
var targets: [Target] = [
    .target(name: "ClaudeMirrorCore", path: "Sources/ClaudeMirrorCore"),
    .executableTarget(name: "claude-mirror", dependencies: ["ClaudeMirrorCore"], path: "Sources/claude-mirror"),
    .testTarget(name: "ClaudeMirrorCoreTests", dependencies: ["ClaudeMirrorCore"], path: "Tests/ClaudeMirrorCoreTests"),
]

#if os(macOS)
products.append(.executable(name: "ClaudeMirror", targets: ["ClaudeMirror"]))
targets.append(.executableTarget(name: "ClaudeMirror", dependencies: ["ClaudeMirrorCore"], path: "Sources/ClaudeMirror"))
#endif

let package = Package(
    name: "ClaudeMirror",
    platforms: [.macOS(.v14)],
    products: products,
    targets: targets
)

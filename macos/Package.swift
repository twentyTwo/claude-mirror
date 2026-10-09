// swift-tools-version:5.9
import PackageDescription

let package = Package(
    name: "ClaudeMirror",
    platforms: [.macOS(.v13)],
    targets: [
        .executableTarget(
            name: "ClaudeMirror",
            path: "Sources/ClaudeMirror",
            resources: [.copy("Resources/pricing.json")]
        ),
        .testTarget(
            name: "ClaudeMirrorTests",
            dependencies: ["ClaudeMirror"],
            path: "Tests/ClaudeMirrorTests"
        ),
    ]
)

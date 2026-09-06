// swift-tools-version:5.9
import PackageDescription

let package = Package(
    name: "ClaudeLens",
    platforms: [.macOS(.v13)],
    targets: [
        .executableTarget(
            name: "ClaudeLens",
            path: "Sources/ClaudeLens",
            resources: [.copy("Resources/pricing.json")]
        ),
        .testTarget(
            name: "ClaudeLensTests",
            dependencies: ["ClaudeLens"],
            path: "Tests/ClaudeLensTests"
        ),
    ]
)

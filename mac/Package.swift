// swift-tools-version:5.9
import PackageDescription

let package = Package(
    name: "CardputerRemote",
    platforms: [.macOS(.v14)],
    targets: [
        .executableTarget(
            name: "CardputerRemote",
            path: "Sources/CardputerRemote",
            swiftSettings: [.unsafeFlags(["-Osize"])],
            linkerSettings: [
                .linkedFramework("ScreenCaptureKit"),
                .linkedFramework("CoreImage"),
                .linkedFramework("ApplicationServices"),
                .linkedFramework("ServiceManagement"),
            ]
        )
    ],
    swiftLanguageVersions: [.v5]
)

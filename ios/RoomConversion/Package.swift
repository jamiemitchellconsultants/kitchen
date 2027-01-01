// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "RoomConversion",
    platforms: [.iOS(.v17), .macOS(.v14)],
    products: [.library(name: "RoomConversion", targets: ["RoomConversion"])],
    targets: [
        .target(name: "RoomConversion"),
        .testTarget(name: "RoomConversionTests", dependencies: ["RoomConversion"]),
    ]
)

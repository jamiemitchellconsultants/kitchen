// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "RoomConversion",
    platforms: [.iOS(.v17), .macOS(.v14)],
    products: [
        .library(name: "RoomConversion", targets: ["RoomConversion"]),
        .library(name: "KitchenClient", targets: ["KitchenClient"]),
    ],
    targets: [
        .target(name: "RoomConversion"),
        .target(name: "KitchenClient", dependencies: ["RoomConversion"]),
        .testTarget(name: "RoomConversionTests", dependencies: ["RoomConversion"]),
        .testTarget(name: "KitchenClientTests", dependencies: ["KitchenClient", "RoomConversion"]),
    ]
)

import Foundation

/// A position in RoomPlan's world: metres, with Y pointing up.
public struct WorldPoint: Equatable, Sendable {
    public var x: Double
    public var y: Double
    public var z: Double

    public init(x: Double, y: Double, z: Double) {
        self.x = x
        self.y = y
        self.z = z
    }
}

/// An upright rectangle found by the scan: a wall, door, window or opening. Sizes are in metres.
public struct ScannedSurface: Sendable {
    public var id: UUID
    public var parent: UUID?
    public var centre: WorldPoint
    /// The direction of the surface's width. Its length and sign don't matter.
    public var along: WorldPoint
    public var width: Double
    public var height: Double

    public init(id: UUID = UUID(), parent: UUID? = nil, centre: WorldPoint, along: WorldPoint, width: Double, height: Double) {
        self.id = id
        self.parent = parent
        self.centre = centre
        self.along = along
        self.width = width
        self.height = height
    }

    var top: Double { centre.y + height / 2 }
    var bottom: Double { centre.y - height / 2 }
}

/// What the converter needs from a RoomPlan `CapturedRoom`, without depending on RoomPlan.
public struct Scan: Sendable {
    public var walls: [ScannedSurface]
    public var doors: [ScannedSurface]
    public var windows: [ScannedSurface]
    public var openings: [ScannedSurface]
    public var sinks: [WorldPoint]
    public var hasCurvedWalls: Bool

    public init(
        walls: [ScannedSurface], doors: [ScannedSurface] = [], windows: [ScannedSurface] = [],
        openings: [ScannedSurface] = [], sinks: [WorldPoint] = [], hasCurvedWalls: Bool = false
    ) {
        self.walls = walls
        self.doors = doors
        self.windows = windows
        self.openings = openings
        self.sinks = sinks
        self.hasCurvedWalls = hasCurvedWalls
    }
}

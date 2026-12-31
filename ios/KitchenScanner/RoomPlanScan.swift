import RoomConversion
import RoomPlan
import simd

extension Scan {
    init(_ captured: CapturedRoom) {
        self.init(
            walls: captured.walls.map(ScannedSurface.init),
            doors: captured.doors.map(ScannedSurface.init),
            windows: captured.windows.map(ScannedSurface.init),
            openings: captured.openings.map(ScannedSurface.init),
            sinks: captured.objects.filter { $0.category == .sink }.map { WorldPoint($0.transform.columns.3) },
            hasCurvedWalls: captured.walls.contains { $0.curve != nil })
    }
}

extension ScannedSurface {
    init(_ surface: CapturedRoom.Surface) {
        self.init(
            id: surface.identifier,
            parent: surface.parentIdentifier,
            centre: WorldPoint(surface.transform.columns.3),
            along: WorldPoint(surface.transform.columns.0),
            width: Double(surface.dimensions.x),
            height: Double(surface.dimensions.y))
    }
}

extension WorldPoint {
    init(_ v: simd_float4) {
        self.init(x: Double(v.x), y: Double(v.y), z: Double(v.z))
    }
}

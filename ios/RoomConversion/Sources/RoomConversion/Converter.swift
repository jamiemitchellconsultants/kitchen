import Foundation

public struct ConvertedRoom: Sendable {
    public var room: Room
    /// Things the person should check, in plain English.
    public var warnings: [String]
}

public enum ConversionError: Error, Equatable, LocalizedError {
    case notEnoughWalls

    public var errorDescription: String? {
        "The scan didn't find enough walls to make a room. Scan again, moving slowly along every wall."
    }
}

/// Turns a scan into the room format.
///
/// RoomPlan gives a loose set of walls in no particular order. This joins them end to end into one
/// anticlockwise outline, with the longest wall as wall 0, running along X from the origin.
public func convert(_ scan: Scan, name: String) throws -> ConvertedRoom {
    guard scan.walls.count >= 2,
          let floor = scan.walls.map(\.bottom).min(),
          let ceiling = scan.walls.map(\.top).max()
    else { throw ConversionError.notEnoughWalls }

    var warnings: [String] = []
    if scan.hasCurvedWalls {
        warnings.append("A curved wall was turned into a straight one.")
    }

    let chain = anticlockwise(joinEndToEnd(scan.walls.map(Segment.init)))
    let outline = makeOutline(chain, warnings: &warnings)
    guard outline.points.count >= 3 else { throw ConversionError.notEnoughWalls }

    // Put corner 0 at the origin and wall 0 along X.
    let origin = outline.points[0]
    let direction = (outline.points[1] - origin).unit
    func place(_ p: Point) -> Point {
        let v = p - origin
        return Point(x: v.dot(direction), y: direction.cross(v))
    }

    let ceilingHeight = millimetres(ceiling - floor)
    var room = Room(
        name: name, source: .scanned, ceilingHeight: ceilingHeight,
        corners: outline.points.map { p in
            let q = place(p)
            return Corner(x: millimetres(q.x), y: millimetres(q.y))
        },
        openings: [], services: [])

    let found = scan.doors.map { (OpeningKind.door, $0) }
        + scan.windows.map { (OpeningKind.window, $0) }
        + scan.openings.map { (OpeningKind.opening, $0) }
    for (kind, surface) in found {
        let centre = Point(surface.centre)
        guard let k = chain.firstIndex(where: { $0.id == surface.parent })
            ?? chain.indices.min(by: { chain[$0].distance(to: centre) < chain[$1].distance(to: centre) })
        else { continue }

        let wall = outline.wallOfSegment[k]
        let start = outline.points[wall]
        let end = outline.points[(wall + 1) % outline.points.count]
        let length = room.length(ofWall: wall)
        let width = min(millimetres(surface.width), length)
        let middle = millimetres((centre - start).dot((end - start).unit))
        let offset = min(max(0, middle - width / 2), length - width)

        // A scan rarely puts the bottom of a door exactly on the floor.
        var sill = max(0, millimetres(surface.bottom - floor))
        if kind != .window && sill < 100 { sill = 0 }
        let top = min(ceilingHeight, millimetres(surface.top - floor))
        guard width > 0, top > sill else { continue }
        room.openings.append(Opening(kind: kind, wall: wall, offset: offset, width: width, height: top - sill, sill: sill))
    }

    for sink in scan.sinks {
        let p = place(Point(sink))
        let (x, y) = (millimetres(p.x), millimetres(p.y))
        room.services.append(ServicePoint(kind: .water, x: x, y: y, height: 400))
        room.services.append(ServicePoint(kind: .waste, x: x, y: y, height: 300))
    }
    if !scan.sinks.isEmpty {
        warnings.append("Water and waste were guessed from where the sink is.")
    }

    return ConvertedRoom(room: room, warnings: warnings)
}

private func millimetres(_ metres: Double) -> Int { Int((metres * 1000).rounded()) }

// MARK: - Plan geometry, in metres, seen from above

struct Point: Equatable {
    var x: Double
    var y: Double

    init(x: Double, y: Double) {
        self.x = x
        self.y = y
    }

    /// From above, with X to the right, RoomPlan's Z points down the page.
    init(_ p: WorldPoint) {
        self.init(x: p.x, y: -p.z)
    }

    static func + (a: Point, b: Point) -> Point { Point(x: a.x + b.x, y: a.y + b.y) }
    static func - (a: Point, b: Point) -> Point { Point(x: a.x - b.x, y: a.y - b.y) }
    static func * (a: Point, k: Double) -> Point { Point(x: a.x * k, y: a.y * k) }
    func dot(_ o: Point) -> Double { x * o.x + y * o.y }
    func cross(_ o: Point) -> Double { x * o.y - y * o.x }
    var length: Double { hypot(x, y) }
    var unit: Point { length > 0 ? self * (1 / length) : Point(x: 1, y: 0) }
}

struct Segment {
    var id: UUID
    var start: Point
    var end: Point

    init(_ s: ScannedSurface) {
        id = s.id
        let half = Point(s.along).unit * (s.width / 2)
        start = Point(s.centre) - half
        end = Point(s.centre) + half
    }

    var length: Double { (end - start).length }

    var reversed: Segment {
        var copy = self
        (copy.start, copy.end) = (end, start)
        return copy
    }

    func distance(to p: Point) -> Double {
        let v = end - start
        let t = length > 0 ? min(1, max(0, (p - start).dot(v) / v.dot(v))) : 0
        return (start + v * t - p).length
    }
}

/// Starts with the longest wall and repeatedly adds the unused wall whose end is nearest.
func joinEndToEnd(_ walls: [Segment]) -> [Segment] {
    var unused = walls
    guard let longest = unused.indices.max(by: { unused[$0].length < unused[$1].length }) else { return [] }
    var chain = [unused.remove(at: longest)]
    while !unused.isEmpty {
        let end = chain[chain.count - 1].end
        func gap(_ s: Segment) -> Double { min((s.start - end).length, (s.end - end).length) }
        let next = unused.remove(at: unused.indices.min { gap(unused[$0]) < gap(unused[$1]) }!)
        chain.append((next.start - end).length <= (next.end - end).length ? next : next.reversed)
    }
    return chain
}

/// Reverses a clockwise chain, keeping the same wall first.
func anticlockwise(_ chain: [Segment]) -> [Segment] {
    let points = chain.flatMap { [$0.start, $0.end] }
    let area = points.indices.reduce(0) { $0 + points[$1].cross(points[($1 + 1) % points.count]) }
    guard area < 0, let first = chain.first else { return chain }
    return [first.reversed] + chain.dropFirst().reversed().map(\.reversed)
}

struct Outline {
    var points: [Point] = []
    /// The wall number that each segment of the chain became.
    var wallOfSegment: [Int] = []
}

/// Walls that nearly meet get one shared corner. A bigger gap is closed with a straight wall.
func makeOutline(_ chain: [Segment], warnings: inout [String]) -> Outline {
    let joints: [[Point]] = chain.indices.map { k in
        joint(from: chain[k], to: chain[(k + 1) % chain.count])
    }
    var outline = Outline()
    for k in chain.indices {
        // A segment starts at the last point of the joint before it.
        let before = joints[(k + chain.count - 1) % chain.count]
        outline.wallOfSegment.append(outline.points.count)
        outline.points.append(before[before.count - 1])
        if joints[k].count == 2 {
            outline.points.append(joints[k][0])
            let gap = Int(((joints[k][1] - joints[k][0]).length * 1000).rounded())
            warnings.append("Wall \(outline.points.count - 1) wasn't scanned. It fills a gap of \(gap) mm.")
        }
    }
    return outline
}

private func joint(from a: Segment, to b: Segment) -> [Point] {
    guard (b.start - a.end).length <= 0.3 else { return [a.end, b.start] }
    let (u, v) = ((a.end - a.start).unit, (b.end - b.start).unit)
    let sine = u.cross(v)
    if abs(sine) > 0.17 {
        let meeting = a.end + u * ((b.start - a.end).cross(v) / sine)
        if (meeting - a.end).length <= 0.5 && (meeting - b.start).length <= 0.5 { return [meeting] }
    }
    return [(a.end + b.start) * 0.5]
}

import Foundation
import Testing
@testable import RoomConversion

/// Builds a wall between two points on the floor, in metres, using RoomPlan's axes.
private func wall(_ x1: Double, _ z1: Double, _ x2: Double, _ z2: Double, floor: Double = -1.2, height: Double = 2.4) -> ScannedSurface {
    ScannedSurface(
        centre: WorldPoint(x: (x1 + x2) / 2, y: floor + height / 2, z: (z1 + z2) / 2),
        along: WorldPoint(x: x2 - x1, y: 0, z: z2 - z1),
        width: hypot(x2 - x1, z2 - z1), height: height)
}

private func surface(on parent: ScannedSurface?, x: Double, z: Double, bottom: Double, width: Double, height: Double,
                     floor: Double = -1.2) -> ScannedSurface {
    ScannedSurface(parent: parent?.id, centre: WorldPoint(x: x, y: floor + bottom + height / 2, z: z),
                   along: WorldPoint(x: 1, y: 0, z: 0), width: width, height: height)
}

private func signedArea(_ corners: [Corner]) -> Int {
    corners.indices.reduce(0) { sum, i in
        let (a, b) = (corners[i], corners[(i + 1) % corners.count])
        return sum + a.x * b.y - b.x * a.y
    }
}

// 4.2 m by 3 m. The near wall (z = 0) is the bottom of the plan, and the far wall is at z = -3.
private let near = wall(0, 0, 4.2, 0)
private let right = wall(4.2, 0, 4.2, -3)
private let far = wall(4.2, -3, 0, -3)
private let left = wall(0, -3, 0, 0)
private let rectangle = [Corner(x: 0, y: 0), Corner(x: 4200, y: 0), Corner(x: 4200, y: 3000), Corner(x: 0, y: 3000)]

@Test func rectangleBecomesFourAnticlockwiseCorners() throws {
    let result = try convert(Scan(walls: [near, right, far, left]), name: "Kitchen")
    #expect(result.room.corners == rectangle)
    #expect(result.room.ceilingHeight == 2400)
    #expect(result.room.source == .scanned)
    #expect(result.warnings.isEmpty)
}

@Test func wallOrderAndDirectionDoNotMatter() throws {
    for walls in [[left, far, near, right], [far, near, left, right]] {
        for flip in [false, true] {
            let mixed = walls.enumerated().map { i, w in
                var w = w
                if flip == (i % 2 == 0) { w.along = WorldPoint(x: -w.along.x, y: 0, z: -w.along.z) }
                return w
            }
            let room = try convert(Scan(walls: mixed), name: "Kitchen").room
            #expect(room.corners == rectangle)
        }
    }
}

@Test func roomIsSquaredUpWhateverWayThePhoneFaced() throws {
    let angle = 0.7
    func turn(_ p: WorldPoint) -> WorldPoint {
        WorldPoint(x: p.x * cos(angle) - p.z * sin(angle) + 5, y: p.y, z: p.x * sin(angle) + p.z * cos(angle) - 2)
    }
    let walls = [near, right, far, left].map { w in
        var w = w
        let (from, to) = (turn(WorldPoint(x: 0, y: 0, z: 0)), turn(w.along))
        w.centre = turn(w.centre)
        w.along = WorldPoint(x: to.x - from.x, y: 0, z: to.z - from.z)
        return w
    }
    let corners = try convert(Scan(walls: walls), name: "Kitchen").room.corners
    #expect(corners == rectangle)
}

@Test func wallsThatNearlyMeetShareACorner() throws {
    let short = wall(4.2, -0.1, 4.2, -2.95)
    let result = try convert(Scan(walls: [near, short, far, left]), name: "Kitchen")
    #expect(result.room.corners == rectangle)
    #expect(result.warnings.isEmpty)
}

@Test func missingWallIsFilledAndReported() throws {
    let door = surface(on: far, x: 1, z: -3, bottom: 0, width: 0.8, height: 2)
    let result = try convert(Scan(walls: [near, far, left], doors: [door]), name: "Kitchen")
    #expect(Set(result.room.corners.map { "\($0.x),\($0.y)" }) == ["0,0", "4200,0", "4200,3000", "0,3000"])
    #expect(result.warnings.count == 1)
    #expect(result.warnings[0].contains("3000 mm"))
    // The filled wall must not shift the numbering that the door relies on.
    let wall = result.room.openings[0].wall
    #expect(result.room.length(ofWall: wall) == 4200)
    #expect(result.room.corners[wall].y == 3000 || result.room.corners[(wall + 1) % 4].y == 3000)
}

@Test func lShapedRoomKeepsItsInsideCorner() throws {
    let walls = [
        wall(0, 0, 5, 0), wall(5, 0, 5, -2), wall(5, -2, 2, -2),
        wall(2, -2, 2, -4), wall(2, -4, 0, -4), wall(0, -4, 0, 0),
    ]
    let room = try convert(Scan(walls: walls.reversed()), name: "Kitchen").room
    #expect(room.corners.contains(Corner(x: 2000, y: 2000)))
    #expect(room.corners.count == 6)
    #expect(signedArea(room.corners) == 2 * 14_000_000)
}

@Test func openingsAreMeasuredFromTheStartOfTheirWall() throws {
    // On the far wall, which runs right to left, x = 1 is 3.2 m from the start.
    let door = surface(on: far, x: 1, z: -3, bottom: 0.02, width: 0.8, height: 2)
    let window = surface(on: nil, x: 2, z: 0.05, bottom: 1, width: 1.2, height: 1.1)
    let room = try convert(Scan(walls: [near, right, far, left], doors: [door], windows: [window]), name: "Kitchen").room

    let far = try #require(room.openings.first)
    #expect(room.length(ofWall: far.wall) == 4200)
    // Either long wall can be wall 0, so check where the door is rather than its wall number.
    #expect(far == Opening(kind: .door, wall: far.wall, offset: 2800, width: 800, height: 2020, sill: 0))
    #expect(room.openings[1] == Opening(kind: .window, wall: (far.wall + 2) % 4, offset: 1400, width: 1200, height: 1100, sill: 1000))
}

@Test func openingsAreKeptInsideTheirWallAndBelowTheCeiling() throws {
    let wide = surface(on: near, x: 4, z: 0, bottom: 0, width: 1, height: 2.6)
    let opening = try convert(Scan(walls: [near, right, far, left], openings: [wide]), name: "Kitchen").room.openings[0]
    #expect(opening.offset + opening.width == 4200)
    #expect(opening.height == 2400)
}

@Test func sinkSuggestsWaterAndWaste() throws {
    let result = try convert(Scan(walls: [near, right, far, left], sinks: [WorldPoint(x: 2, y: 0, z: -0.3)]), name: "Kitchen")
    #expect(result.room.services.map(\.kind) == [.water, .waste])
    #expect(result.warnings.count == 1)
}

@Test func tooFewWallsIsAnError() {
    #expect(throws: ConversionError.notEnoughWalls) { try convert(Scan(walls: []), name: "Kitchen") }
    #expect(throws: ConversionError.notEnoughWalls) { try convert(Scan(walls: [near]), name: "Kitchen") }
}

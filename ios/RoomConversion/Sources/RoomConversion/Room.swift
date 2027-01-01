import Foundation

// The room format in docs/room-format.md. Every length is a whole number of millimetres.

public enum RoomSource: String, Codable, Sendable { case sample, measured, scanned }

public enum OpeningKind: String, Codable, Sendable, CaseIterable { case door, window, opening }

public enum ServiceKind: String, Codable, Sendable, CaseIterable {
    case water, waste, gas, electric, extraction, boiler, radiator
}

public struct Corner: Codable, Equatable, Sendable {
    public var x: Int
    public var y: Int

    public init(x: Int, y: Int) {
        self.x = x
        self.y = y
    }
}

/// The side a door is hinged, seen from inside the room.
public enum DoorHinge: String, Codable, Sendable { case left, right }

public struct Opening: Codable, Equatable, Sendable {
    public var kind: OpeningKind
    public var wall: Int
    public var offset: Int
    public var width: Int
    public var height: Int
    public var sill: Int
    public var hinge: DoorHinge?

    public init(kind: OpeningKind, wall: Int, offset: Int, width: Int, height: Int, sill: Int, hinge: DoorHinge? = nil) {
        self.kind = kind
        self.wall = wall
        self.offset = offset
        self.width = width
        self.height = height
        self.sill = sill
        self.hinge = hinge
    }
}

public struct ServicePoint: Codable, Equatable, Sendable {
    public var kind: ServiceKind
    public var x: Int
    public var y: Int
    public var height: Int

    public init(kind: ServiceKind, x: Int, y: Int, height: Int) {
        self.kind = kind
        self.x = x
        self.y = y
        self.height = height
    }
}

public struct Room: Codable, Equatable, Sendable {
    public var name: String
    public var source: RoomSource
    public var ceilingHeight: Int
    public var corners: [Corner]
    public var openings: [Opening]
    public var services: [ServicePoint]

    public init(
        name: String, source: RoomSource, ceilingHeight: Int,
        corners: [Corner], openings: [Opening], services: [ServicePoint]
    ) {
        self.name = name
        self.source = source
        self.ceilingHeight = ceilingHeight
        self.corners = corners
        self.openings = openings
        self.services = services
    }

    /// The length of wall `wall`, which runs from that corner to the next one.
    public func length(ofWall wall: Int) -> Int {
        let v = vector(ofWall: wall)
        return Int(hypot(v.x, v.y).rounded())
    }

    /// Corrects a wall to a tape-measured length, keeping every wall's direction where it can.
    ///
    /// The far end of the wall moves, along with the walls after it, until a parallel wall takes up
    /// the difference. In a rectangle that means the opposite wall changes too. If no wall is
    /// parallel, only the far corner moves.
    public mutating func setLength(_ newLength: Int, ofWall wall: Int) {
        let old = vector(ofWall: wall)
        let oldLength = hypot(old.x, old.y)
        guard newLength > 0, oldLength > 0, newLength != length(ofWall: wall) else { return }

        let count = corners.count
        let change = Double(newLength) - oldLength
        let dx = old.x / oldLength * change
        let dy = old.y / oldLength * change

        // Walls wall+1 ..< absorber slide sideways unchanged; the absorber changes length.
        let absorber = (2..<count).map { (wall + $0) % count }.first { candidate in
            let v = vector(ofWall: candidate)
            let sine = (old.x * v.y - old.y * v.x) / (oldLength * hypot(v.x, v.y))
            return abs(sine) < 0.17 // within about 10 degrees
        }
        let lengthBefore = absorber.map { length(ofWall: $0) }

        var corner = (wall + 1) % count
        let last = absorber ?? corner
        while true {
            corners[corner].x = Int((Double(corners[corner].x) + dx).rounded())
            corners[corner].y = Int((Double(corners[corner].y) + dy).rounded())
            if corner == last { break }
            corner = (corner + 1) % count
        }

        // The absorber's start moved but its openings did not, so their offsets change.
        if let absorber, let lengthBefore {
            let shift = length(ofWall: absorber) - lengthBefore
            for i in openings.indices where openings[i].wall == absorber {
                openings[i].offset = max(0, openings[i].offset + shift)
            }
        }
    }

    private func vector(ofWall wall: Int) -> (x: Double, y: Double) {
        let a = corners[wall]
        let b = corners[(wall + 1) % corners.count]
        return (Double(b.x - a.x), Double(b.y - a.y))
    }
}

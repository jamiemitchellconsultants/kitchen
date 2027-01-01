import Foundation
import Testing
@testable import RoomConversion

private func room(_ corners: [(Int, Int)], openings: [Opening] = []) -> Room {
    Room(name: "Test", source: .sample, ceilingHeight: 2400,
         corners: corners.map { Corner(x: $0.0, y: $0.1) }, openings: openings, services: [])
}

@Test func correctingOneWallOfARectangleKeepsItSquare() {
    var r = room([(0, 0), (4200, 0), (4200, 3000), (0, 3000)])
    r.setLength(4150, ofWall: 0)
    #expect(r == room([(0, 0), (4150, 0), (4150, 3000), (0, 3000)]))
    r.setLength(3020, ofWall: 3)
    #expect((0..<4).map { r.length(ofWall: $0) } == [4150, 3020, 4150, 3020])
}

@Test func openingsOnTheOppositeWallStayWhereTheyAre() {
    let door = Opening(kind: .door, wall: 2, offset: 300, width: 800, height: 2000, sill: 0)
    var r = room([(0, 0), (4200, 0), (4200, 3000), (0, 3000)], openings: [door])
    r.setLength(4300, ofWall: 0)
    // It was 300 from x = 4200, so it starts at x = 3900, which is now 400 from x = 4300.
    #expect(r.openings[0].offset == 400)
}

@Test func correctingAnLShapeMovesOnlyWhatItMust() {
    var r = room([(0, 0), (5000, 0), (5000, 2000), (2000, 2000), (2000, 4000), (0, 4000)])
    r.setLength(5100, ofWall: 0)
    #expect(r == room([(0, 0), (5100, 0), (5100, 2000), (2000, 2000), (2000, 4000), (0, 4000)]))
}

@Test func correctingATriangleMovesOneCorner() {
    var r = room([(0, 0), (3000, 0), (0, 4000)])
    r.setLength(3300, ofWall: 0)
    #expect(r == room([(0, 0), (3300, 0), (0, 4000)]))
}

@Test func impossibleLengthsAreIgnored() {
    let before = room([(0, 0), (4200, 0), (4200, 3000), (0, 3000)])
    var r = before
    r.setLength(0, ofWall: 0)
    r.setLength(-5, ofWall: 0)
    #expect(r == before)
}

/// The API refuses unknown and missing fields, so this format has to match the shared sample exactly.
@Test func readsAndWritesTheSharedSampleUnchanged() throws {
    let sample = URL(filePath: #filePath).appending(path: "../../../../../samples/room.json").standardized
    let original = try Data(contentsOf: sample)
    let rewritten = try JSONEncoder().encode(JSONDecoder().decode(Room.self, from: original))
    let expected = try JSONSerialization.jsonObject(with: original) as? NSDictionary
    #expect(try JSONSerialization.jsonObject(with: rewritten) as? NSDictionary == expected)
}

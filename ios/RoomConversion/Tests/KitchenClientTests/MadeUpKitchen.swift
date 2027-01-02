import Foundation
import RoomConversion
@testable import KitchenClient

struct Person: Sendable {
    let id = UUID()
    var name: String
    var email: String

    static let jo = Person(name: "Jo Smith", email: "jo@example.test")
    static let alex = Person(name: "Alex Example", email: "alex@example.test")
}

/// Stands in for the whole site, and answers as it does. It can lose what it is sent, or only its answer.
actor MadeUpKitchen: Web {
    enum Line { case works, down, losesAnswer }

    private(set) var groups: [Membership]
    private(set) var rooms: [UUID: (group: UUID, room: Room, updatedAt: String)] = [:]
    private(set) var asked: [String] = []
    private var line = Line.works
    private var hasEnded = false
    private var most = 50
    private var saves = 0
    private var person = Person.jo

    init(groups: [Membership]) { self.groups = groups }

    func now(in groups: [Membership]) { self.groups = groups }
    /// Whoever signs in from now on, and whoever is signed in too.
    func now(_ person: Person, in groups: [Membership]) { (self.person, self.groups) = (person, groups) }
    func now(line: Line) { self.line = line }
    func now(most: Int) { self.most = most }
    /// As after a new password: no token is good any more.
    func endSignIns() { hasEnded = true }
    func delete(_ id: UUID) { rooms[id] = nil }
    func forgetAsked() { asked = [] }

    /// Someone works on the room in the planner, on 3 January.
    func change(_ id: UUID, _ change: @Sendable (inout Room) -> Void) {
        change(&rooms[id]!.room)
        saves += 1
        rooms[id]!.updatedAt = "2027-01-03T12:00:00.\(saves)Z"
    }

    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        asked.append("\(request.httpMethod!) \(request.url!.path())")
        if line == .down { throw URLError(.notConnectedToInternet) }
        let (status, body) = try answer(request)
        if line == .losesAnswer, request.httpMethod != "GET", !request.isForTokens {
            line = .works
            throw URLError(.networkConnectionLost)
        }
        return (body, HTTPURLResponse(url: request.url!, statusCode: status, httpVersion: nil, headerFields: nil)!)
    }

    private func answer(_ request: URLRequest) throws -> (Int, Data) {
        if request.isForTokens {
            if request.form["grant_type"] == "authorization_code" { hasEnded = false }
            return hasEnded ? (400, Data(#"{"error":"invalid_grant"}"#.utf8))
                : (200, Data(#"{"access_token":"access","refresh_token":"refresh","expires_in":300}"#.utf8))
        }
        if request.isForSigningOut { return (204, Data()) }
        if hasEnded { return (401, Data()) }

        let url = request.url!, parts = url.pathComponents
        if url.path() == "/api/me" {
            return (200, try JSONEncoder().encode(Me(id: person.id, name: person.name, email: person.email, groups: groups)))
        }
        guard let group = groups.first(where: { $0.id.uuidString == parts[3] }) else { return (404, Data()) }
        if request.httpMethod == "GET" { return stored(UUID(uuidString: parts[5])!, in: group) }
        if group.role == .view { return problem(403, "You can look at this kitchen, but not change it.") }
        if request.httpMethod == "POST" {
            let query = URLComponents(url: url, resolvingAgainstBaseURL: false)!.queryItems!
            let id = UUID(uuidString: query.first { $0.name == "id" }!.value!)!
            let room = try JSONDecoder().decode(Room.self, from: request.httpBody!)
            if let had = rooms[id] {
                return had.group == group.id && had.room == room ? stored(id, in: group) : problem(409, "This id is taken.")
            }
            if rooms.count >= most { return problem(409, "This group has \(most) rooms, and there can't be more. Delete one first.") }
            save(id, group.id, room)
            return stored(id, in: group)
        }
        let id = UUID(uuidString: parts[5])!
        guard let had = rooms[id], had.group == group.id else { return (404, Data()) }
        struct Scan: Decodable { let name: String, ceilingHeight: Int, corners: [Corner], openings: [Opening], seen: String }
        let scan = try JSONDecoder().decode(Scan.self, from: request.httpBody!)
        if scan.seen != had.updatedAt {
            return (409, Data(#"{"detail":"It changed.","code":"changed","changedAt":"\#(had.updatedAt)"}"#.utf8))
        }
        save(id, group.id, Room(name: scan.name, source: had.room.source, ceilingHeight: scan.ceilingHeight, corners: scan.corners,
                                openings: scan.openings, services: had.room.services))
        return stored(id, in: group)
    }

    private func save(_ id: UUID, _ group: UUID, _ room: Room) {
        saves += 1
        rooms[id] = (group, room, "2027-01-02T12:00:00.\(saves)Z")
    }

    private func stored(_ id: UUID, in group: Membership) -> (Int, Data) {
        guard let had = rooms[id], had.group == group.id else { return (404, Data()) }
        return (200, try! JSONEncoder().encode(StoredRoom(id: id, updatedAt: had.updatedAt, room: had.room)))
    }

    private func problem(_ status: Int, _ detail: String) -> (Int, Data) { (status, Data(#"{"detail":"\#(detail)"}"#.utf8)) }
}

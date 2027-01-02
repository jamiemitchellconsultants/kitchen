import Foundation
import RoomConversion

/// What someone can do in a group.
public enum GroupRole: String, Codable, Sendable { case view, edit, owner }

/// A group that someone is in, and what they can do there.
public struct Membership: Codable, Equatable, Sendable {
    public let id: UUID
    public let name: String
    public let role: GroupRole

    public init(id: UUID, name: String, role: GroupRole) {
        self.id = id
        self.name = name
        self.role = role
    }
}

/// Whoever is signed in.
public struct Me: Codable, Equatable, Sendable {
    public let id: UUID
    public let name: String
    public let email: String
    public let groups: [Membership]

    public init(id: UUID, name: String, email: String, groups: [Membership]) {
        self.id = id
        self.name = name
        self.email = email
        self.groups = groups
    }
}

public struct StoredRoom: Codable, Sendable {
    public let id: UUID
    /// The text it came as. Kitchen compares it exactly, and a `Date` would lose its last decimals.
    public let updatedAt: String
    public let room: Room

    public init(id: UUID, updatedAt: String, room: Room) {
        self.id = id
        self.updatedAt = updatedAt
        self.room = room
    }
}

public enum KitchenError: Error, Equatable {
    case signedOut
    case offline
    /// The room was changed in Kitchen, at this time, since the phone last saw it. Nothing was saved.
    case changed(at: String)
    case gone
    /// The id of a new room is in use, or there is no space for another room.
    case taken(String)
    case notAllowed(String)
    case refused(String)

    static let keychain = refused("This phone's keychain can't be used just now. Unlock the phone and try again.")
}

/// What the app asks Kitchen for. Everything it throws is a `KitchenError`.
public struct KitchenAPI: Sendable {
    private struct Scan: Encodable {
        let name: String
        let ceilingHeight: Int
        let corners: [Corner]
        let openings: [Opening]
        let seen: String
    }

    private struct Problem: Decodable {
        let detail: String?
        let code: String?
        let changedAt: String?
        let errors: [String: [String]]?
    }

    private let site: Site
    private let session: Session

    public init(site: Site, session: Session) {
        self.site = site
        self.session = session
    }

    public func me() async throws -> Me {
        try await request("GET", site.kitchen.appending(path: "api/me"))
    }

    public func room(_ id: UUID, in group: UUID) async throws -> StoredRoom {
        try await request("GET", rooms(group).appending(path: id.uuidString))
    }

    /// Adds a room under an id that the app chose. To try again, use the same id: Kitchen gives back the room it has, or
    /// answers `taken` if that is no longer the same.
    public func add(_ room: Room, id: UUID, to group: UUID) async throws -> StoredRoom {
        try await request("POST", rooms(group).appending(queryItems: [URLQueryItem(name: "id", value: id.uuidString)]), room, about: room)
    }

    /// Updates a room from a corrected scan, if it is still as it was at `seen`.
    public func update(_ id: UUID, _ room: Room, seen: String, in group: UUID) async throws -> StoredRoom {
        // Kitchen checks the room with its own services, which the phone doesn't know.
        var scan = room
        scan.services = []
        return try await request("PUT", rooms(group).appending(path: "\(id.uuidString)/scan"), Scan(
            name: room.name, ceilingHeight: room.ceilingHeight, corners: room.corners, openings: room.openings, seen: seen), about: scan)
    }

    private func rooms(_ group: UUID) -> URL {
        site.kitchen.appending(path: "api/groups/\(group.uuidString)/rooms")
    }

    /// The room is what the request is about, to say what Kitchen has against it.
    private func request<Answer: Decodable>(
        _ method: String, _ url: URL, _ body: (any Encodable)? = nil, about room: Room? = nil
    ) async throws -> Answer {
        var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: requestTimeout)
        request.httpMethod = method
        if let body {
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            request.httpBody = try JSONEncoder().encode(body)
        }
        let (data, response) = try await session.send(request)
        guard (200..<300).contains(response.statusCode) else { throw Self.refusal(response.statusCode, data, room) }
        guard let answer = try? JSONDecoder().decode(Answer.self, from: data) else {
            throw KitchenError.refused("Something answered at Kitchen's address, but it isn't Kitchen.")
        }
        return answer
    }

    private static func refusal(_ status: Int, _ data: Data, _ room: Room?) -> KitchenError {
        let problem = try? JSONDecoder().decode(Problem.self, from: data)
        if status == 404 { return .gone }
        if status == 403 { return .notAllowed(problem?.detail ?? "You can't do this in Kitchen.") }
        if status == 409, problem?.code == nil { return .taken(problem?.detail ?? "Kitchen can't save this room.") }
        if status == 409, problem?.code == "changed", let at = problem?.changedAt { return .changed(at: at) }
        if let errors = problem?.errors, !errors.isEmpty { return .refused(words(for: errors, about: room)) }
        return .refused(problem?.detail ?? "Kitchen answered with error \(status).")
    }
}

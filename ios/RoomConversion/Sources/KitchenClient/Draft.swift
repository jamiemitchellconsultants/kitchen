import Foundation
import RoomConversion

/// The room being checked on the phone, and what became of it in Kitchen. There is one at a time.
public struct Draft: Codable, Sendable {
    /// New for each scan, so that an answer about an older scan is never taken to be about this one.
    public let id: UUID
    public var room: Room
    public let warnings: [String]
    /// Set once the room has been sent, so that sending again can update it.
    public internal(set) var sent: Sent?
    /// The room as it was when it was last sent.
    var sentRoom: Room?
    var newRoom: NewRoom?
    /// What was sent without hearing whether Kitchen saved it. If Kitchen has one of these, this phone made the change.
    var tried: [Room] = []

    public init(room: Room, warnings: [String]) {
        id = UUID()
        self.room = room
        self.warnings = warnings
    }

    /// Only the room has to be there. Anything else that is missing, or has another form, may come from another version of
    /// the app, and isn't worth losing a scan for.
    public init(from decoder: any Decoder) throws {
        let saved = try decoder.container(keyedBy: CodingKeys.self)
        room = try saved.decode(Room.self, forKey: .room)
        id = (try? saved.decode(UUID.self, forKey: .id)) ?? UUID()
        warnings = (try? saved.decode([String].self, forKey: .warnings)) ?? []
        sent = try? saved.decode(Sent.self, forKey: .sent)
        sentRoom = try? saved.decode(Room.self, forKey: .sentRoom)
        newRoom = try? saved.decode(NewRoom.self, forKey: .newRoom)
        tried = (try? saved.decode([Room].self, forKey: .tried)) ?? []
    }

    /// Whether everything on the phone has been sent.
    public var isInKitchen: Bool { sent != nil && sentRoom == room }

    /// The group that has everything on the phone.
    public var sentTo: String? { isInKitchen ? sent?.groupName : nil }

    mutating func trying() { if !tried.contains(room) { tried.append(room) } }

    /// For trying the app without scanning.
    public static var example: Draft {
        var room = exampleRoom
        room.name = "Example kitchen"
        return Draft(room: room, warnings: [])
    }
}

/// The id that the phone chose for a room that it is adding, kept until Kitchen has answered, so that trying again can't add
/// a second room.
struct NewRoom: Codable, Sendable {
    let id: UUID
    let group: UUID
    /// Who is adding it. The group is their choice, and nobody else's.
    var person: UUID?
}

extension Room {
    /// Whether the other one has the same of everything that an update takes from the phone. Services and hinges are Kitchen's.
    func isSameScan(as other: Room) -> Bool {
        func scanned(_ room: Room) -> Room {
            var room = room
            room.source = .scanned
            room.services = []
            for i in room.openings.indices { room.openings[i].hinge = nil }
            return room
        }
        return scanned(self) == scanned(other)
    }
}

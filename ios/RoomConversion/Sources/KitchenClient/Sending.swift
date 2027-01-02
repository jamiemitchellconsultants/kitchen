import Foundation

/// Where the scan on the phone was sent, and which version of the room that made.
public struct Sent: Codable, Sendable, Equatable {
    public let group: UUID
    /// As it was then, to say where the room is without asking Kitchen.
    public let groupName: String
    public let room: UUID
    /// The room's `updatedAt`, as Kitchen gave it. Empty if the phone never saw what Kitchen has.
    public let seen: String
    /// Who sent it. The group is their choice, and nobody else's.
    public let person: UUID?

    public init(group: UUID, groupName: String, room: UUID, seen: String, person: UUID? = nil) {
        self.group = group
        self.groupName = groupName
        self.room = room
        self.seen = seen
        self.person = person
    }

    func seen(at time: String) -> Sent { Sent(group: group, groupName: groupName, room: room, seen: time, person: person) }
}

/// What to do when someone presses Send.
public enum SendStep: Equatable, Sendable {
    case signIn
    case noGroup
    /// They can look at their groups' rooms, but not change any.
    case viewOnly
    case choose([Membership])
    case add(to: Membership)
    case ask(Ask)
    /// The room that was sent before can't be updated. There is at least one group to add a new one to.
    case onlyNew(to: [Membership], why: String)
}

/// Whether to update the room that was sent before, or to save a new one.
public struct Ask: Equatable, Sendable {
    public let group: Membership
    /// The room's name in Kitchen.
    public let roomName: String
    /// When it was changed in Kitchen, if that was after the phone last saw it. To update it anyway, send this as `seen`.
    public let changedAt: String?

    public init(group: Membership, roomName: String, changedAt: String?) {
        self.group = group
        self.roomName = roomName
        self.changedAt = changedAt
    }

    init(group: Membership, stored: StoredRoom, seen: String) {
        self.init(group: group, roomName: stored.room.name, changedAt: stored.updatedAt == seen ? nil : stored.updatedAt)
    }

    public var question: String { "\"\(roomName)\" is in \(group.name) already." }

    /// Said before the choices, if it was changed.
    public func warning(in zone: TimeZone = .current) -> String? {
        guard let changedAt else { return nil }
        let day = Self.date(changedAt).map { date in
            var style = Date.FormatStyle(locale: Locale(identifier: "en_GB"), timeZone: zone).day().month(.wide)
            style.timeZone = zone
            return " on \(date.formatted(style)),"
        }
        return "It was changed in Kitchen\(day ?? "") after you sent it. "
            + "Updating replaces those walls, doors and windows with the ones on this phone."
    }

    private static func date(_ text: String) -> Date? {
        // To the second is enough for a day, and the number of decimals varies.
        let seconds = text.replacing(/\.\d+/, with: "")
        return try? Date(seconds, strategy: .iso8601)
    }
}

/// Decides what comes next from who is signed in, where this scan was sent, and what Kitchen says about that room now.
///
/// If the scan was sent before, look the room up first, and stop if Kitchen can't be reached. Without an answer about the
/// room this asks all the same: that can't replace a change unseen, because Kitchen compares `seen` again.
public func nextStep(me: Me?, sent: Sent?, found: Result<StoredRoom, KitchenError>?) -> SendStep {
    guard let me else { return .signIn }
    if me.groups.isEmpty { return .noGroup }
    let editable = me.groups.filter { $0.role != .view }
    if editable.isEmpty { return .viewOnly }
    guard let sent else { return editable.count == 1 ? .add(to: editable[0]) : .choose(editable) }

    guard let group = me.groups.first(where: { $0.id == sent.group }) else {
        return .onlyNew(to: editable, why: "You're not in the group that it was sent to.")
    }
    if group.role == .view {
        return .onlyNew(to: editable, why: "You can look at the rooms in \(group.name) now, but not change them.")
    }
    switch found {
    case .success(let stored):
        return .ask(Ask(group: group, stored: stored, seen: sent.seen))
    case .failure(.signedOut): return .signIn
    case .failure(.gone): return .onlyNew(to: editable, why: "It was deleted in Kitchen.")
    case .failure(.notAllowed(let why)): return .onlyNew(to: editable, why: why)
    case .failure(.changed(let at)): return .ask(Ask(group: group, roomName: "This room", changedAt: at))
    case .failure(.offline), .failure(.refused), .failure(.taken), nil: return .ask(Ask(group: group, roomName: "This room", changedAt: nil))
    }
}

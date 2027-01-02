import RoomConversion

/// Kitchen's reasons for refusing a room, under the headings that the form has. Kitchen names the fields of the room format,
/// such as openings[1].height.
func words(for errors: [String: [String]], about room: Room?) -> String {
    errors.map { field, reasons in
        let (place, heading) = heading(of: field, in: room)
        let why = reasons.map { named($0, in: room) }.joined(separator: " ")
        return (place, heading.map { "\($0): \(why)" } ?? why)
    }
    .sorted { ($0.0, $0.1) < ($1.0, $1.1) }
    .map(\.1).joined(separator: "\n")
}

/// Where it is on the form, and what it is called there. Without a heading, it isn't on the form.
private func heading(of field: String, in room: Room?) -> (place: Int, heading: String?) {
    let unknown = (Int.max, String?.none)
    guard let match = field.wholeMatch(of: /(\w+)(?:\[(\d{1,4})\])?(?:\.(\w+))?/) else { return unknown }
    let (list, number, part) = (match.1, match.2.flatMap { Int($0) }, match.3)
    switch list {
    case "name": return (0, "Name")
    case "ceilingHeight": return (1, "Ceiling height")
    case "corners": return (2, "Measurements")
    case "openings":
        guard let number, let opening = opening(number, in: room) else { return unknown }
        let names = ["offset": "from start of wall", "width": "width", "height": "height", "sill": "height above floor", "wall": "wall"]
        let heading = opening.prefix(1).uppercased() + opening.dropFirst()
        return (10 + number, heading + (part.flatMap { names[String($0)] }.map { ", \($0)" } ?? ""))
    case "services":
        guard let number, let services = room?.services, services.indices.contains(number) else { return unknown }
        return (10_000 + number, services[number].kind.rawValue.capitalized)
    default: return unknown
    }
}

/// Such as "door on wall 2".
private func opening(_ number: Int, in room: Room?) -> String? {
    guard let openings = room?.openings, openings.indices.contains(number) else { return nil }
    return "\(openings[number].kind.rawValue) on wall \(openings[number].wall)"
}

/// A reason can name another opening.
private func named(_ reason: String, in room: Room?) -> String {
    reason.replacing(/openings\[(\d{1,4})\]/) { match in
        Int(match.1).flatMap { opening($0, in: room) }.map { "the \($0)" } ?? "another opening"
    }
}

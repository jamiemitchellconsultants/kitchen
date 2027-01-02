import Foundation
import RoomConversion
import Testing
@testable import KitchenClient

/// A folder that is removed afterwards.
private final class Folder {
    let url = URL.temporaryDirectory.appending(path: "KitchenClientTests-\(UUID())")
    var file: DraftFile { DraftFile(folder: url) }

    init() throws { try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true) }
    deinit { try? FileManager.default.removeItem(at: url) }

    func put(_ text: String) throws { try Data(text.utf8).write(to: url.appending(path: "draft.json")) }
    var contents: [String: String] {
        get throws {
            Dictionary(uniqueKeysWithValues: try FileManager.default.contentsOfDirectory(at: url, includingPropertiesForKeys: nil)
                .map { ($0.lastPathComponent, String(decoding: try Data(contentsOf: $0), as: UTF8.self)) })
        }
    }
}

private func json(_ change: (inout [String: Any]) -> Void) throws -> String {
    var draft = try #require(JSONSerialization.jsonObject(with: JSONEncoder().encode(Draft.example)) as? [String: Any])
    change(&draft)
    return String(decoding: try JSONSerialization.data(withJSONObject: draft), as: UTF8.self)
}

@Test func aDraftIsReadAsItWasSaved() throws {
    let folder = try Folder()
    #expect(folder.file.read() == nil)
    var draft = Draft(room: exampleRoom, warnings: ["Check wall 2."])
    draft.sent = Sent(group: UUID(), groupName: "Smith family", room: UUID(), seen: "then", person: UUID())
    draft.sentRoom = exampleRoom
    draft.newRoom = NewRoom(id: UUID(), group: UUID(), person: UUID())
    draft.trying()
    try folder.file.write(draft)
    let read = try #require(DraftFile(folder: folder.url).read())
    #expect(try JSONEncoder.sorted.encode(read) == JSONEncoder.sorted.encode(draft))
    #expect(try folder.contents.count == 1)
}

/// As if this version came before or after the one that saved it.
@Test func aDraftFromAnotherVersionKeepsItsRoom() throws {
    for change in [
        { $0 = ["room": $0["room"]!] },
        { $0["later"] = ["a": 1] },
        { $0["tried"] = nil },
        { $0["sent"] = ["group": "another form"] },
        { $0["newRoom"] = 7 },
        { $0["tried"] = [["name": "no room"]] },
    ] as [(inout [String: Any]) -> Void] {
        let folder = try Folder()
        try folder.put(json(change))
        let file = folder.file
        #expect(file.read()?.room == Draft.example.room)
        #expect(!file.hasUnreadable)
    }
}

@Test func aDraftThatCantBeReadIsKeptAside() throws {
    let folder = try Folder()
    try folder.put("{ from a later version")
    let file = folder.file
    #expect(file.read() == nil)
    #expect(file.hasUnreadable)
    // An update of the app may be able to read it, so until something else is saved it stays where it is.
    #expect(try folder.contents == ["draft.json": "{ from a later version"])

    try file.write(.example)
    #expect(try folder.contents["draft.unreadable.json"] == "{ from a later version")
    #expect(DraftFile(folder: folder.url).read()?.room == Draft.example.room)
    #expect(DraftFile(folder: folder.url).hasUnreadable)
    try file.write(.example)
    #expect(try folder.contents.count == 2)
    #expect(try folder.contents["draft.unreadable.json"] == "{ from a later version")
}

@Test func onlyTheLastOneThatCantBeReadIsKept() throws {
    let folder = try Folder()
    for text in ["one", "two"] {
        try folder.put(text)
        let file = folder.file
        #expect(file.read() == nil)
        try file.write(.example)
    }
    #expect(try folder.contents.count == 2)
    #expect(try folder.contents["draft.unreadable.json"] == "two")
}

@Test func aNewScanRemovesWhatCouldntBeRead() throws {
    let folder = try Folder()
    try folder.put("old")
    let file = folder.file
    _ = file.read()
    try file.write(.example)
    file.removeUnreadable()
    #expect(!file.hasUnreadable)
    #expect(try Array(folder.contents.keys) == ["draft.json"])
    #expect(file.read() != nil)
}

@Test func noDraftRemovesTheFileButNotWhatCantBeRead() throws {
    let folder = try Folder()
    try folder.file.write(.example)
    try folder.file.write(nil)
    #expect(try folder.contents.isEmpty)
    try folder.put("old")
    let file = folder.file
    _ = file.read()
    try file.write(nil)
    #expect(try folder.contents == ["draft.unreadable.json": "old"])
}

private extension JSONEncoder {
    static var sorted: JSONEncoder {
        let encoder = JSONEncoder()
        encoder.outputFormatting = .sortedKeys
        return encoder
    }
}

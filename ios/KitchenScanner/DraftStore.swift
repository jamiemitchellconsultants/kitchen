import Foundation
import RoomConversion
import RoomPlan

/// The room being checked. There is one at a time, saved on the phone after every change.
struct Draft: Codable {
    var room: Room
    var warnings: [String]
    /// Set once the room has been sent, so that sending again updates it.
    var serverID: UUID?
}

@MainActor
final class DraftStore: ObservableObject {
    @Published var draft: Draft? {
        didSet { save() }
    }
    @Published var saveError: String?

    private static let folder = URL.applicationSupportDirectory
    private static let draftFile = folder.appending(path: "draft.json")
    /// RoomPlan's own result, kept so a scan can be converted again without rescanning.
    private static let rawFile = folder.appending(path: "kitchen.scan.json")
    private static let sharedRoomFile = URL.temporaryDirectory.appending(path: "kitchen.room.json")

    init() {
        if let data = try? Data(contentsOf: Self.draftFile) {
            draft = try? JSONDecoder().decode(Draft.self, from: data)
        }
    }

    func finish(_ captured: CapturedRoom) throws {
        let converted = try convert(Scan(captured), name: "My kitchen")
        try FileManager.default.createDirectory(at: Self.folder, withIntermediateDirectories: true)
        try JSONEncoder().encode(captured).write(to: Self.rawFile, options: .atomic)
        draft = Draft(room: converted.room, warnings: converted.warnings)
    }

    var rawScan: URL? {
        FileManager.default.fileExists(atPath: Self.rawFile.path()) ? Self.rawFile : nil
    }

    func roomFile() -> URL? {
        guard let room = draft?.room, let data = try? JSONEncoder().encode(room) else { return nil }
        do {
            try data.write(to: Self.sharedRoomFile, options: .atomic)
            return Self.sharedRoomFile
        } catch {
            return nil
        }
    }

    private func save() {
        do {
            guard let draft else {
                try? FileManager.default.removeItem(at: Self.draftFile)
                return
            }
            try FileManager.default.createDirectory(at: Self.folder, withIntermediateDirectories: true)
            try JSONEncoder().encode(draft).write(to: Self.draftFile, options: .atomic)
            saveError = nil
        } catch {
            saveError = "This room couldn't be saved on the phone: \(error.localizedDescription)"
        }
    }
}

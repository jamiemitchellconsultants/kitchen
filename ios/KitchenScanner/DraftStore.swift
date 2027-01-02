import Foundation
import KitchenClient
import RoomConversion
import RoomPlan

/// Keeps the draft on the phone, and saves it after every change.
@MainActor
final class DraftStore: ObservableObject, DraftHolder {
    @Published var draft: Draft? {
        didSet { save() }
    }
    @Published var saveError: String?

    private static let folder = URL.applicationSupportDirectory
    private let file = DraftFile(folder: folder)
    /// RoomPlan's own result, kept so a scan can be converted again without rescanning.
    private static let rawFile = folder.appending(path: "kitchen.scan.json")
    private static let sharedRoomFile = URL.temporaryDirectory.appending(path: "kitchen.room.json")

    init() { draft = file.read() }

    /// Whether there is a room here that this version of the app can't read.
    var hasUnreadable: Bool { file.hasUnreadable }

    func finish(_ captured: CapturedRoom) throws {
        let converted = try convert(Scan(captured), name: "My kitchen")
        try FileManager.default.createDirectory(at: Self.folder, withIntermediateDirectories: true)
        try JSONEncoder().encode(captured).write(to: Self.rawFile, options: .atomic)
        draft = Draft(room: converted.room, warnings: converted.warnings)
        if saveError == nil { file.removeUnreadable() }
    }

    /// Nil for the example room, which has none.
    var rawScan: URL? {
        draft?.room.source == .scanned && FileManager.default.fileExists(atPath: Self.rawFile.path()) ? Self.rawFile : nil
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
            try file.write(draft)
            saveError = nil
        } catch {
            saveError = "This room couldn't be saved on the phone: \(error.localizedDescription)"
        }
    }
}

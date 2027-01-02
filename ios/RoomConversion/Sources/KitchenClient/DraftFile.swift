import Foundation

/// The draft as it is kept on the phone. One that can't be read, such as from a later version of the app, is set aside
/// before anything takes its place, so that no scan is lost.
public final class DraftFile {
    private let file: URL
    private let unreadable: URL
    private var couldNotRead = false

    public init(folder: URL) {
        file = folder.appending(path: "draft.json")
        unreadable = folder.appending(path: "draft.unreadable.json")
    }

    /// Nil if there is none, or none that can be read.
    public func read() -> Draft? {
        let draft = (try? Data(contentsOf: file)).flatMap { try? JSONDecoder().decode(Draft.self, from: $0) }
        couldNotRead = draft == nil && exists(file)
        return draft
    }

    public func write(_ draft: Draft?) throws {
        if couldNotRead {
            // Moving it keeps its protection. There is at most one.
            if exists(unreadable) { try FileManager.default.removeItem(at: unreadable) }
            try FileManager.default.moveItem(at: file, to: unreadable)
            couldNotRead = false
        }
        if let draft {
            try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
            try JSONEncoder().encode(draft).write(to: file, options: .atomic)
        } else if exists(file) {
            try FileManager.default.removeItem(at: file)
        }
    }

    public var hasUnreadable: Bool { couldNotRead || exists(unreadable) }

    /// For when a new scan has taken its place.
    public func removeUnreadable() { try? FileManager.default.removeItem(at: unreadable) }

    private func exists(_ url: URL) -> Bool { FileManager.default.fileExists(atPath: url.path(percentEncoded: false)) }
}

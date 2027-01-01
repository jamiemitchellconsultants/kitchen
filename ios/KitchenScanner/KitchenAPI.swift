import Foundation
import RoomConversion

struct KitchenAPI {
    struct Failure: LocalizedError {
        let errorDescription: String?
    }

    private struct Saved: Decodable { let id: UUID }
    private struct Problem: Decodable {
        let title: String?
        let detail: String?
        let errors: [String: [String]]?
    }

    let base: URL

    init(address: String) throws {
        var text = address.trimmingCharacters(in: .whitespaces)
        if !text.contains("://") { text = "http://" + text }
        guard let url = URL(string: text), url.host() != nil else {
            throw Failure(errorDescription: "That address doesn't look right. It should be like http://your-mac.local:8080.")
        }
        base = url
    }

    /// Updates the room if it was sent before and is still there, and otherwise adds it.
    func send(_ room: Room, id: UUID?) async throws -> UUID {
        if let id, let saved = try await request("PUT", "api/rooms/\(id.uuidString)", room) { return saved }
        guard let saved = try await request("POST", "api/rooms", room) else {
            throw Failure(errorDescription: "Something answered at that address, but it isn't the kitchen API.")
        }
        return saved
    }

    /// Returns nil if the server answers that there is no such room.
    private func request(_ method: String, _ path: String, _ room: Room) async throws -> UUID? {
        var request = URLRequest(url: base.appending(path: path), timeoutInterval: 15)
        request.httpMethod = method
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = try JSONEncoder().encode(room)

        let (data, response) = try await URLSession.shared.data(for: request)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        if status == 404 { return nil }
        guard (200..<300).contains(status) else {
            let problem = try? JSONDecoder().decode(Problem.self, from: data)
            let fields = (problem?.errors ?? [:]).sorted { $0.key < $1.key }.map { "\($0.key): \($0.value.joined(separator: " "))" }
            let message = fields.isEmpty ? problem?.detail ?? "The Mac answered with error \(status)." : fields.joined(separator: "\n")
            throw Failure(errorDescription: message)
        }
        return try JSONDecoder().decode(Saved.self, from: data).id
    }
}

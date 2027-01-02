import Foundation
@testable import KitchenClient

let site = Site(kitchen: "kitchen.example.test", realm: "auth.example.test/realms/kitchen")!

/// Stands in for Keycloak and Kitchen, and records what it was asked. Each answer takes a moment, so that requests overlap.
actor StandIn: Web {
    struct Answer: Sendable {
        var status: Int
        var body: String

        init(_ status: Int, _ body: String = "") {
            self.status = status
            self.body = body
        }
    }

    private(set) var requests: [URLRequest] = []
    private var answer: @Sendable (URLRequest) async throws -> Answer

    init(_ answer: @escaping @Sendable (URLRequest) async throws -> Answer) {
        self.answer = answer
    }

    func now(_ answer: @escaping @Sendable (URLRequest) async throws -> Answer) { self.answer = answer }

    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        requests.append(request)
        let answer = answer
        try await Task.sleep(for: .milliseconds(5))
        let given = try await answer(request)
        return (Data(given.body.utf8), HTTPURLResponse(url: request.url!, statusCode: given.status, httpVersion: nil, headerFields: nil)!)
    }

    var toKeycloak: [URLRequest] { requests.filter(\.isForTokens) }
    var toKitchen: [URLRequest] { requests.filter { $0.url?.host() == "kitchen.example.test" } }
}

/// Stands in for the keychain. It holds a `Secret`, as the keychain shows nothing of what it has either.
final class Shelf: TokenStore, @unchecked Sendable {
    struct Locked: Error {}

    private let lock = NSLock()
    private var token: Secret?
    private var locked = false

    init(_ token: String? = nil) { self.token = token.map(Secret.init) }

    func setLocked(_ value: Bool) { lock.withLock { locked = value } }
    func read() throws -> String? { try lock.withLock { if locked { throw Locked() }; return token?.value } }
    func save(_ new: String) throws { try lock.withLock { if locked { throw Locked() }; token = Secret(new) } }
    func clear() throws { try lock.withLock { if locked { throw Locked() }; token = nil } }
}

final class Clock: @unchecked Sendable {
    private let lock = NSLock()
    private var time = Date(timeIntervalSince1970: 1_800_000_000)

    var now: Date { lock.withLock { time } }
    func pass(_ seconds: TimeInterval) { lock.withLock { time += seconds } }
}

/// Gives a different number each time.
actor Counter {
    private var count = 0
    func next() -> Int { count += 1; return count }
}

extension URLRequest {
    var isForTokens: Bool { url?.path().hasSuffix("/protocol/openid-connect/token") == true }
    var isForSigningOut: Bool { url?.path().hasSuffix("/protocol/openid-connect/logout") == true }
    var token: String? { value(forHTTPHeaderField: "Authorization") }

    var form: [String: String] {
        var parts = URLComponents()
        parts.percentEncodedQuery = httpBody.map { String(decoding: $0, as: UTF8.self) }
        return Dictionary(uniqueKeysWithValues: (parts.queryItems ?? []).map { ($0.name, $0.value ?? "") })
    }
}

func tokens(_ access: String, refresh: String? = nil, lasts: Int = 300) -> StandIn.Answer {
    let kept = refresh.map { #","refresh_token":"\#($0)""# } ?? ""
    return .init(200, #"{"access_token":"\#(access)","expires_in":\#(lasts),"token_type":"Bearer","new":{"field":1}\#(kept)}"#)
}

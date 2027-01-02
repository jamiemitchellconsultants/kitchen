import CryptoKit
import Foundation

/// Where Kitchen is, and the Keycloak realm that people sign in to.
public struct Site: Sendable {
    public let kitchen: URL
    public let realm: URL

    /// Without a scheme it is https, or http on this machine. Nil if either address is empty or can't be used.
    public init?(kitchen: String, realm: String) {
        guard let kitchen = Self.address(kitchen), let realm = Self.address(realm) else { return nil }
        self.kitchen = kitchen
        self.realm = realm
    }

    private static func address(_ typed: String) -> URL? {
        var text = typed.trimmingCharacters(in: .whitespacesAndNewlines)
        // A build setting can't hold "//", which starts a comment there, so "localhost:8080" has to be enough.
        if !text.contains("://") { text = (isLocal(URL(string: "http://" + text)) ? "http://" : "https://") + text }
        while text.hasSuffix("/") { text.removeLast() }
        guard let url = URL(string: text), let host = url.host(), !host.isEmpty,
              url.user() == nil, url.query() == nil, url.fragment() == nil,
              url.scheme == "https" || (url.scheme == "http" && isLocal(url))
        else { return nil }
        return url
    }

    private static func isLocal(_ url: URL?) -> Bool { url?.host() == "localhost" }

    /// The page of the planner that opens a room.
    public func address(of sent: Sent) -> URL {
        URL(string: "\(kitchen.absoluteString)/#room/\(sent.group.uuidString.lowercased())/\(sent.room.uuidString.lowercased())")!
    }

    /// What the site says about privacy. Anyone can open it.
    public var privacy: URL { kitchen.appending(path: "privacy") }

    func signIn(_ step: String) -> URL { realm.appending(path: "protocol/openid-connect/\(step)") }
}

public enum SignInError: Error, Equatable {
    /// It answers another request, comes from elsewhere, or has no code in it.
    case notOurs
    /// The person said No.
    case declined
}

/// One try at signing in: the page to show, and what shows that an answer belongs to it.
public struct SignInRequest: Sendable {
    static let client = "kitchen-scanner"
    static let returnAddress = "com.jamiemitchellconsultants.kitchenscanner:/signed-in"
    /// What the address that a sign-in comes back to starts with.
    public static let scheme = String(returnAddress.prefix { $0 != ":" })

    public let address: URL
    let verifier: Secret
    private let state: Secret

    public init(site: Site) {
        self.init(site: site, verifier: Self.random(), state: Self.random())
    }

    init(site: Site, verifier: String, state: String) {
        self.verifier = Secret(verifier)
        self.state = Secret(state)
        address = site.signIn("auth").appending(queryItems: [
            URLQueryItem(name: "response_type", value: "code"),
            URLQueryItem(name: "client_id", value: Self.client),
            URLQueryItem(name: "redirect_uri", value: Self.returnAddress),
            URLQueryItem(name: "scope", value: "kitchen:rooms offline_access"),
            URLQueryItem(name: "state", value: state),
            URLQueryItem(name: "code_challenge", value: Self.base64URL(SHA256.hash(data: Data(verifier.utf8)))),
            URLQueryItem(name: "code_challenge_method", value: "S256"),
        ])
    }

    /// The code in the address that the sign-in came back to.
    public func code(from callback: URL) throws -> String {
        let (answer, ours) = (URLComponents(url: callback, resolvingAgainstBaseURL: false), URLComponents(string: Self.returnAddress))
        func only(_ name: String) -> String? {
            let values = (answer?.queryItems ?? []).filter { $0.name == name }
            return values.count == 1 ? values[0].value : nil
        }
        guard let answer, answer.scheme?.lowercased() == ours?.scheme, answer.host == nil, answer.path == ours?.path,
              only("state") == state.value
        else { throw SignInError.notOurs }
        if only("error") == "access_denied" { throw SignInError.declined }
        guard let code = only("code"), !code.isEmpty else { throw SignInError.notOurs }
        return code
    }

    private static func random() -> String {
        base64URL((0..<32).map { _ in UInt8.random(in: .min ... .max) })
    }

    private static func base64URL(_ bytes: some Sequence<UInt8>) -> String {
        Data(bytes).base64EncodedString()
            .replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
    }
}

/// Keeps a token or the like out of descriptions, and so out of logs.
struct Secret: Equatable, Sendable, CustomStringConvertible, CustomDebugStringConvertible, CustomReflectable {
    let value: String

    init(_ value: String) { self.value = value }

    var description: String { "(hidden)" }
    var debugDescription: String { description }
    var customMirror: Mirror { Mirror(self, children: []) }
}

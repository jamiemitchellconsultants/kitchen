import Foundation

/// Where the refresh token is kept: on the phone, the keychain.
public protocol TokenStore: Sendable {
    func read() throws -> String?
    func save(_ token: String) throws
    func clear() throws
}

/// Sends requests: on the phone, URLSession.
public protocol Web: Sendable {
    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse)
}

/// Keeps someone signed in, and sends requests as them. Everything it throws is a `KitchenError`, but for `isSignedIn`,
/// which throws what the store does.
public actor Session {
    private struct Access {
        let token: Secret
        let ends: Date
    }

    private struct Tokens: Decodable {
        let access_token: String
        let refresh_token: String?
        let expires_in: Double
    }

    private struct Refusal: Decodable { let error: String }

    private let site: Site
    private let store: any TokenStore
    private let web: any Web
    private let now: @Sendable () -> Date

    private var access: Access?
    /// Everyone who needs a new token waits for the same one.
    private var renewal: Task<Access, any Error>?
    /// Goes up when someone signs in or out, so that what was asked for before then has no effect after it.
    private var signIn = 0

    public init(site: Site, store: any TokenStore, web: any Web, now: @escaping @Sendable () -> Date) {
        self.site = site
        self.store = store
        self.web = web
        self.now = now
    }

    public var isSignedIn: Bool {
        get throws { try store.read() != nil }
    }

    /// Ends a sign-in by trading its code for tokens. If that fails, whoever was signed in still is. Otherwise their sign-in
    /// is ended at Keycloak too, if it can be, without waiting for that.
    public func finish(_ request: SignInRequest, code: String) async throws {
        let asked = now()
        let failed = KitchenError.refused("The sign-in didn't finish. Try again.")
        guard let tokens = try await tokens([
            "grant_type": "authorization_code", "code": code, "code_verifier": request.verifier.value,
            "redirect_uri": SignInRequest.returnAddress,
        ]), let refresh = tokens.refresh_token else { throw failed }
        let earlier = try stored {
            let earlier = try store.read()
            try store.save(refresh)
            return earlier
        }
        replaceSignIn(with: Access(token: Secret(tokens.access_token), ends: asked + tokens.expires_in))
        if let earlier { Task { await end(earlier) } }
    }

    /// Ends it at Keycloak if it can, and always on the phone.
    public func signOut() async {
        let refresh = try? store.read()
        forget()
        if let refresh { await end(refresh) }
    }

    private func end(_ refresh: String) async {
        _ = try? await reach(form("logout", ["refresh_token": refresh]))
    }

    /// Adds the token to a request for Kitchen and sends it. Kitchen can refuse a token before it ends, so after a 401 it
    /// tries once more with a new one.
    public func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        let mine = signIn
        let first = try await current(for: mine)
        let answer = try await reach(request, with: first)
        guard answer.1.statusCode == 401 else { return answer }

        // Another request may have renewed it since.
        if access?.token == first.token { access = nil }
        let again = try await reach(request, with: current(for: mine))
        guard again.1.statusCode == 401 else { return again }
        if signIn == mine { await signOut() }
        throw KitchenError.signedOut
    }

    // MARK: - Tokens

    /// A token with a minute or more left, or a new one.
    private func current(for mine: Int) async throws -> Access {
        guard signIn == mine else { throw KitchenError.signedOut }
        if let access, access.ends.timeIntervalSince(now()) >= 60 { return access }
        let task = renewal ?? Task { try await renew() }
        renewal = task
        let renewed = try await task.value
        guard signIn == mine else { throw KitchenError.signedOut }
        return renewed
    }

    private func renew() async throws -> Access {
        let mine = signIn
        defer { if signIn == mine { renewal = nil } }
        guard let refresh = try stored({ try store.read() }) else { throw KitchenError.signedOut }
        let asked = now()
        let tokens = try await tokens(["grant_type": "refresh_token", "refresh_token": refresh])
        guard signIn == mine else { throw KitchenError.signedOut }
        guard let tokens else {
            forget()
            throw KitchenError.signedOut
        }
        // If it can't be saved, the new access token still works, and Keycloak may take the old refresh token again.
        if let new = tokens.refresh_token { try? store.save(new) }
        let renewed = Access(token: Secret(tokens.access_token), ends: asked + tokens.expires_in)
        access = renewed
        return renewed
    }

    private func replaceSignIn(with new: Access?) {
        signIn += 1
        renewal = nil
        access = new
    }

    private func forget() {
        replaceSignIn(with: nil)
        try? store.clear()
    }

    private func stored<T>(_ use: () throws -> T) throws -> T {
        do { return try use() } catch { throw KitchenError.keychain }
    }

    // MARK: - Requests

    /// Nil if Keycloak says that the code or the refresh token is no longer good.
    private func tokens(_ fields: [String: String]) async throws -> Tokens? {
        let (data, response) = try await reach(form("token", fields))
        let status = response.statusCode
        if status == 200, let tokens = try? JSONDecoder().decode(Tokens.self, from: data) { return tokens }
        guard (400..<500).contains(status) else { throw KitchenError.offline }
        if (try? JSONDecoder().decode(Refusal.self, from: data))?.error == "invalid_grant" { return nil }
        // Its description isn't passed on, because it could repeat what was sent.
        throw KitchenError.refused("Kitchen's sign-in answered with error \(status).")
    }

    private func form(_ step: String, _ fields: [String: String]) -> URLRequest {
        var request = URLRequest(url: site.signIn(step), timeoutInterval: requestTimeout)
        request.httpMethod = "POST"
        request.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        let plain = CharacterSet(charactersIn: "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~")
        request.httpBody = Data(fields.merging(["client_id": SignInRequest.client]) { given, _ in given }
            .map { "\($0.key)=\($0.value.addingPercentEncoding(withAllowedCharacters: plain)!)" }.joined(separator: "&").utf8)
        return request
    }

    private func reach(_ request: URLRequest, with access: Access) async throws -> (Data, HTTPURLResponse) {
        var request = request
        request.setValue("Bearer \(access.token.value)", forHTTPHeaderField: "Authorization")
        return try await reach(request)
    }

    private func reach(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        do { return try await web.send(request) } catch { throw KitchenError.offline }
    }
}

/// In seconds.
let requestTimeout: TimeInterval = 20

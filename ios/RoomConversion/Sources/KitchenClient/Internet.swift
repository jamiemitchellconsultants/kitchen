import Foundation

/// The network, as the app uses it: nothing is kept, and a redirect is given back and not followed, so that no other site is
/// sent a token.
public final class Internet: NSObject, Web, URLSessionTaskDelegate {
    private let session: URLSession

    public override convenience init() { self.init(Self.settings()) }

    init(_ settings: URLSessionConfiguration) { session = URLSession(configuration: settings) }

    static func settings(within seconds: TimeInterval = requestTimeout) -> URLSessionConfiguration {
        let settings = URLSessionConfiguration.ephemeral
        settings.timeoutIntervalForResource = seconds
        settings.requestCachePolicy = .reloadIgnoringLocalCacheData
        settings.urlCache = nil
        settings.urlCredentialStorage = nil
        settings.httpCookieStorage = nil
        settings.httpShouldSetCookies = false
        return settings
    }

    public func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        let (data, response) = try await session.data(for: request, delegate: self)
        guard let response = response as? HTTPURLResponse else { throw URLError(.badServerResponse) }
        return (data, response)
    }

    public func urlSession(
        _ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse, newRequest request: URLRequest
    ) async -> URLRequest? { nil }
}

import Foundation
import Testing
@testable import KitchenClient

/// Answers in place of the network. Everything it is asked is at a host of the test's own.
private final class Wire: URLProtocol, @unchecked Sendable {
    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
    override func stopLoading() {}

    override func startLoading() {
        let url = request.url!
        guard url.host() == "kitchen.example.test" else {
            client?.urlProtocol(self, didFailWithError: URLError(.badServerResponse))
            return
        }
        if url.path() == "/silent" { return }
        let moved = url.path() == "/moved"
        let to = "https://elsewhere.example.test/"
        let response = HTTPURLResponse(url: url, statusCode: moved ? 302 : 200, httpVersion: nil,
                                       headerFields: moved ? ["Location": to] : ["Set-Cookie": "a=b"])!
        if moved {
            client?.urlProtocol(self, wasRedirectedTo: URLRequest(url: URL(string: to)!), redirectResponse: response)
        }
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .allowed)
        client?.urlProtocol(self, didLoad: Data("yes".utf8))
        client?.urlProtocolDidFinishLoading(self)
    }
}

private func internet(within seconds: TimeInterval = 20) -> Internet {
    let settings = Internet.settings(within: seconds)
    settings.protocolClasses = [Wire.self]
    return Internet(settings)
}

private func ask(_ path: String) -> URLRequest { URLRequest(url: URL(string: "https://kitchen.example.test/\(path)")!) }

@Test func itGivesTheAnswer() async throws {
    let (data, response) = try await internet().send(ask("rooms"))
    #expect(response.statusCode == 200)
    #expect(String(decoding: data, as: UTF8.self) == "yes")
}

@Test func itGoesNowhereElseWithTheToken() async throws {
    var request = ask("moved")
    request.setValue("Bearer secret", forHTTPHeaderField: "Authorization")
    let (_, response) = try await internet().send(request)
    #expect(response.statusCode == 302)
    #expect(response.url?.host() == "kitchen.example.test")
}

@Test func itGivesUpInTime() async {
    await #expect(throws: URLError.self) { try await internet(within: 0.2).send(ask("silent")) }
}

@Test func itKeepsNothing() {
    let settings = Internet.settings()
    #expect(settings.urlCache == nil)
    #expect(settings.httpCookieStorage == nil)
    #expect(!settings.httpShouldSetCookies)
    #expect(settings.urlCredentialStorage == nil)
    #expect(settings.timeoutIntervalForResource == 20)
    #expect(requestTimeout == 20)
}

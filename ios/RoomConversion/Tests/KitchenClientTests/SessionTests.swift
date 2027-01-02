import Foundation
import Testing
@testable import KitchenClient

private let ask = URLRequest(url: URL(string: "https://kitchen.example.test/api/me")!)

/// Signed in, with an access token that lasts as long as it says.
private func signedIn(
    lasts: Int = 300, _ answer: @escaping @Sendable (URLRequest) async throws -> StandIn.Answer
) async throws -> (session: Session, web: StandIn, shelf: Shelf, clock: Clock) {
    let (shelf, clock) = (Shelf(), Clock())
    let web = StandIn { _ in tokens("access-0", refresh: "refresh-0", lasts: lasts) }
    let session = Session(site: site, store: shelf, web: web, now: { clock.now })
    try await session.finish(SignInRequest(site: site), code: "the-code")
    await web.now(answer)
    return (session, web, shelf, clock)
}

@Test func signingInTradesTheCodeForTokens() async throws {
    let (shelf, web) = (Shelf(), StandIn { _ in tokens("access-0", refresh: "refresh-0") })
    let session = Session(site: site, store: shelf, web: web, now: { Date() })
    #expect(try await session.isSignedIn == false)
    try await session.finish(SignInRequest(site: site, verifier: "the-verifier", state: "s"), code: "a+b&c")

    let request = try #require(await web.requests.first)
    #expect(request.httpMethod == "POST")
    #expect(request.url?.absoluteString == "https://auth.example.test/realms/kitchen/protocol/openid-connect/token")
    #expect(request.value(forHTTPHeaderField: "Content-Type") == "application/x-www-form-urlencoded")
    #expect(request.httpBody.map { String(decoding: $0, as: UTF8.self) }?.contains("code=a%2Bb%26c") == true)
    #expect(request.form == [
        "grant_type": "authorization_code", "client_id": "kitchen-scanner", "code": "a+b&c", "code_verifier": "the-verifier",
        "redirect_uri": "com.jamiemitchellconsultants.kitchenscanner:/signed-in",
    ])
    #expect(try shelf.read() == "refresh-0")
    #expect(try await session.isSignedIn)
}

@Test func aSignInThatFailsKeepsTheOneThereWas() async throws {
    let (session, web, shelf, _) = try await signedIn { _ in .init(400, #"{"error":"invalid_grant"}"#) }
    await #expect(throws: KitchenError.self) { try await session.finish(SignInRequest(site: site), code: "old") }
    #expect(try shelf.read() == "refresh-0")
    await web.now { $0.isForTokens ? .init(500) : .init(200) }
    _ = try await session.send(ask)
    #expect(await web.toKitchen.map(\.token) == ["Bearer access-0"])
}

@Test(arguments: [true, false])
func someoneElseSigningInEndsTheEarlierSignIn(_ canEnd: Bool) async throws {
    let (session, web, shelf, _) = try await signedIn { request in
        if request.isForSigningOut { if canEnd { return .init(204) } else { throw URLError(.networkConnectionLost) } }
        return request.isForTokens ? tokens("access-other", refresh: "refresh-other") : .init(200)
    }
    try await session.finish(SignInRequest(site: site), code: "other")
    #expect(try shelf.read() == "refresh-other")
    _ = try await session.send(ask)
    #expect(await web.toKitchen.map(\.token) == ["Bearer access-other"])
    for _ in 0..<200 where await !web.requests.contains(where: \.isForSigningOut) { try await Task.sleep(for: .milliseconds(5)) }
    #expect(await web.requests.filter(\.isForSigningOut).map(\.form)
        == [["client_id": "kitchen-scanner", "refresh_token": "refresh-0"]])
}

@Test func withoutASignInNothingIsSent() async throws {
    let web = StandIn { _ in .init(200) }
    let session = Session(site: site, store: Shelf(), web: web, now: { Date() })
    await #expect(throws: KitchenError.signedOut) { try await session.send(ask) }
    #expect(await web.requests.isEmpty)
}

@Test func itRenewsAfterTheAppStartsAgain() async throws {
    let web = StandIn { $0.isForTokens ? tokens("access-1") : .init(200) }
    let session = Session(site: site, store: Shelf("refresh-0"), web: web, now: { Date() })
    _ = try await session.send(ask)
    #expect(await web.toKeycloak.map(\.form) == [
        ["grant_type": "refresh_token", "client_id": "kitchen-scanner", "refresh_token": "refresh-0"],
    ])
    #expect(await web.toKitchen.map(\.token) == ["Bearer access-1"])
}

@Test(arguments: [(241.0, 1), (240.0, 0), (239.0, 0), (400.0, 1)])
func itRenewsBeforeTheTokenEnds(_ passed: TimeInterval, _ renewals: Int) async throws {
    let (session, web, _, clock) = try await signedIn(lasts: 300) { $0.isForTokens ? tokens("access-1") : .init(200) }
    let before = await web.toKeycloak.count
    clock.pass(passed)
    try await withThrowingTaskGroup(of: Void.self) { group in
        for _ in 0..<10 { group.addTask { _ = try await session.send(ask) } }
        try await group.waitForAll()
    }
    #expect(await web.toKeycloak.count - before == renewals)
    #expect(await web.toKitchen.map(\.token) == Array(repeating: "Bearer access-\(renewals)", count: 10))
}

@Test func itTriesOnceMoreAfterA401() async throws {
    let (session, web, _, _) = try await signedIn { request in
        if request.isForTokens { return tokens("access-1") }
        return request.token == "Bearer access-1" ? .init(200, "yes") : .init(401)
    }
    let (data, response) = try await session.send(ask)
    #expect(response.statusCode == 200)
    #expect(String(decoding: data, as: UTF8.self) == "yes")
    #expect(await web.toKitchen.map(\.token) == ["Bearer access-0", "Bearer access-1"])
}

@Test func tenThatGetA401RenewOnce() async throws {
    let (session, web, _, _) = try await signedIn { request in
        if request.isForTokens { return tokens("access-1") }
        return request.token == "Bearer access-1" ? .init(200) : .init(401)
    }
    let before = await web.toKeycloak.count
    try await withThrowingTaskGroup(of: Void.self) { group in
        for _ in 0..<10 { group.addTask { _ = try await session.send(ask) } }
        try await group.waitForAll()
    }
    #expect(await web.toKeycloak.count - before == 1)
}

@Test func aSecond401SignsOut() async throws {
    let (session, web, shelf, _) = try await signedIn { $0.isForTokens ? tokens("access-1") : .init(401) }
    await #expect(throws: KitchenError.signedOut) { try await session.send(ask) }
    #expect(await web.toKitchen.count == 2)
    #expect(try shelf.read() == nil)
}

@Test func aRefusedRenewalSignsOut() async throws {
    let (session, web, shelf, clock) = try await signedIn { _ in
        .init(400, #"{"error":"invalid_grant","error_description":"Session not active"}"#)
    }
    clock.pass(300)
    await #expect(throws: KitchenError.signedOut) { try await session.send(ask) }
    #expect(try shelf.read() == nil)
    #expect(try await session.isSignedIn == false)
    #expect(await web.toKitchen.isEmpty)
}

@Test(arguments: [StandIn.Answer(500), .init(502, "<html>"), .init(200, "<html>"), nil])
func aRenewalThatDoesntArriveKeepsTheSignIn(_ answer: StandIn.Answer?) async throws {
    let (session, web, shelf, clock) = try await signedIn { _ in
        guard let answer else { throw URLError(.notConnectedToInternet) }
        return answer
    }
    clock.pass(300)
    await #expect(throws: KitchenError.offline) { try await session.send(ask) }
    #expect(try shelf.read() == "refresh-0")
    await web.now { $0.isForTokens ? tokens("access-1") : .init(200) }
    _ = try await session.send(ask)
}

@Test(arguments: [URLError.Code.timedOut, .cannotFindHost, .secureConnectionFailed, .networkConnectionLost])
func anyNetworkErrorIsOffline(_ code: URLError.Code) async throws {
    let (session, _, _, _) = try await signedIn { _ in throw URLError(code) }
    await #expect(throws: KitchenError.offline) { try await session.send(ask) }
}

@Test func aNewRefreshTokenIsKept() async throws {
    let counter = Counter()
    let (session, web, shelf, clock) = try await signedIn { request in
        guard request.isForTokens else { return .init(200) }
        let n = await counter.next()
        return tokens("access-\(n)", refresh: "refresh-\(n)")
    }
    for n in 1...2 {
        clock.pass(300)
        _ = try await session.send(ask)
        #expect(try shelf.read() == "refresh-\(n)")
    }
    #expect(await web.toKeycloak.compactMap { $0.form["refresh_token"] } == ["refresh-0", "refresh-1"])
}

@Test func signingOutEndsItAtKeycloakAndOnThePhone() async throws {
    let (session, web, shelf, _) = try await signedIn { _ in .init(204) }
    await session.signOut()
    #expect(try shelf.read() == nil)
    let request = try #require(await web.requests.last)
    #expect(request.isForSigningOut)
    #expect(request.httpMethod == "POST")
    #expect(request.form == ["client_id": "kitchen-scanner", "refresh_token": "refresh-0"])
    await #expect(throws: KitchenError.signedOut) { try await session.send(ask) }
}

@Test func signingOutWorksWithoutAConnection() async throws {
    let (session, _, shelf, _) = try await signedIn { _ in throw URLError(.notConnectedToInternet) }
    await session.signOut()
    #expect(try shelf.read() == nil)
    #expect(try await session.isSignedIn == false)
}

@Test func aRenewalThatEndsAfterSigningOutChangesNothing() async throws {
    let (session, web, shelf, clock) = try await signedIn { request in
        if request.isForTokens { try await Task.sleep(for: .milliseconds(100)) }
        return tokens("access-1", refresh: "refresh-1")
    }
    clock.pass(300)
    let before = await web.toKeycloak.count
    let sending = Task { try await session.send(ask) }
    while await web.toKeycloak.count == before { await Task.yield() }
    await session.signOut()
    await #expect(throws: KitchenError.signedOut) { try await sending.value }
    #expect(try shelf.read() == nil)
    #expect(await web.toKitchen.isEmpty)
}

/// Otherwise one person's room could be sent again as someone else.
@Test func aRequestIsNotSentAgainAsSomeoneElse() async throws {
    let (session, web, shelf, _) = try await signedIn { request in
        if request.isForTokens { return tokens("access-other", refresh: "refresh-other") }
        try await Task.sleep(for: .milliseconds(100))
        return .init(401)
    }
    let sending = Task { try await session.send(ask) }
    while await web.toKitchen.isEmpty { await Task.yield() }
    try await session.finish(SignInRequest(site: site), code: "other")
    await #expect(throws: KitchenError.signedOut) { try await sending.value }
    #expect(await web.toKitchen.map(\.token) == ["Bearer access-0"])
    #expect(try shelf.read() == "refresh-other")
}

@Test func aKeychainThatCantBeReadSignsNobodyOut() async throws {
    let (session, _, shelf, clock) = try await signedIn { $0.isForTokens ? tokens("access-1") : .init(200) }
    clock.pass(300)
    shelf.setLocked(true)
    await #expect(throws: KitchenError.refused("This phone's keychain can't be used just now. Unlock the phone and try again.")) {
        try await session.send(ask)
    }
    shelf.setLocked(false)
    _ = try await session.send(ask)
}

@Test func noTokenIsInADescriptionOrError() async throws {
    let secrets = ["access-0", "refresh-0", "the-verifier", "the-code"]
    func expectNone(_ thing: Any) {
        var dumped = ""
        dump(thing, to: &dumped)
        for text in [String(describing: thing), String(reflecting: thing), dumped] {
            for secret in secrets { #expect(!text.contains(secret), "\(secret) is in \(text)") }
        }
    }
    let request = SignInRequest(site: site, verifier: "the-verifier", state: "s")
    expectNone(request)
    let (session, web, _, clock) = try await signedIn { _ in .init(200) }
    expectNone(session)
    expectNone(KitchenAPI(site: site, session: session))

    clock.pass(300)
    let echo = #"{"error":"strange","error_description":"refresh-0 access-0 the-code the-verifier"}"#
    for answer in [StandIn.Answer(401, echo), .init(500, echo), .init(200, echo), .init(400, echo)] {
        await web.now { _ in answer }
        do {
            _ = try await session.send(ask)
            Issue.record("It should have failed")
        } catch { expectNone(error) }
        do {
            try await session.finish(request, code: "the-code")
            Issue.record("It should have failed")
        } catch { expectNone(error) }
    }
}

import Foundation
import Testing
@testable import KitchenClient

private let back = "com.jamiemitchellconsultants.kitchenscanner:/signed-in"

private func query(_ url: URL) -> [String: String] {
    Dictionary(uniqueKeysWithValues: URLComponents(url: url, resolvingAgainstBaseURL: false)!.queryItems!.map { ($0.name, $0.value ?? "") })
}

@Test(arguments: [
    ("kitchen.example.test", "https://kitchen.example.test"),
    (" kitchen.example.test/ ", "https://kitchen.example.test"),
    ("https://kitchen.example.test", "https://kitchen.example.test"),
    ("localhost:8080", "http://localhost:8080"),
    ("http://localhost:8080", "http://localhost:8080"),
    ("https://localhost:8443", "https://localhost:8443"),
])
func anAddressNeedsNoScheme(_ typed: String, _ expected: String) {
    #expect(Site(kitchen: typed, realm: "auth.example.test/realms/kitchen")?.kitchen.absoluteString == expected)
}

@Test(arguments: [
    "", "  ", "http://kitchen.example.test", "http://localhost.example.test", "ftp://kitchen.example.test",
    "sam:secret@kitchen.example.test", "kitchen.example.test?a=b", "https://",
])
func anAddressThatCantBeUsedIsNoSite(_ typed: String) {
    #expect(Site(kitchen: typed, realm: "auth.example.test/realms/kitchen") == nil)
    #expect(Site(kitchen: "kitchen.example.test", realm: typed) == nil)
}

@Test func theRealmKeepsItsPath() {
    #expect(site.realm.absoluteString == "https://auth.example.test/realms/kitchen")
}

/// RFC 7636, appendix B.
@Test func theChallengeIsTheOneInTheStandard() {
    let request = SignInRequest(site: site, verifier: "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk", state: "s")
    #expect(query(request.address)["code_challenge"] == "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM")
}

@Test func itAsksForRoomsAndToStaySignedIn() {
    let request = SignInRequest(site: site)
    #expect(request.address.absoluteString.hasPrefix("https://auth.example.test/realms/kitchen/protocol/openid-connect/auth?"))
    var asked = query(request.address)
    #expect(asked.removeValue(forKey: "state")?.count == 43)
    #expect(asked.removeValue(forKey: "code_challenge")?.count == 43)
    #expect(asked == [
        "response_type": "code", "client_id": "kitchen-scanner", "scope": "kitchen:rooms offline_access",
        "code_challenge_method": "S256", "redirect_uri": back,
    ])
}

@Test func everySignInIsItsOwn() {
    let (one, other) = (query(SignInRequest(site: site).address), query(SignInRequest(site: site).address))
    #expect(one["state"] != other["state"])
    #expect(one["code_challenge"] != other["code_challenge"])
}

@Test func theCodeComesFromOurAnswer() throws {
    let request = SignInRequest(site: site, verifier: "v", state: "abc")
    #expect(try request.code(from: URL(string: "\(back)?state=abc&session_state=x&iss=y&code=the-code")!) == "the-code")
}

@Test(arguments: [
    "\(back)?state=other&code=c", "\(back)?code=c", "\(back)?state=abc", "\(back)?state=abc&code=", back,
    "\(back)?state=abc&state=other&code=c", "\(back)?state=other&error=access_denied", "\(back)?state=abc&error=server_error",
    "com.jamiemitchellconsultants.kitchenscanner:/elsewhere?state=abc&code=c",
    "com.jamiemitchellconsultants.kitchenscanner://signed-in?state=abc&code=c",
    "com.jamiemitchellconsultants.kitchenscanner://example.test/signed-in?state=abc&code=c",
    "https://example.test/signed-in?state=abc&code=c",
])
func anAnswerThatIsntOursIsRefused(_ callback: String) {
    let request = SignInRequest(site: site, verifier: "v", state: "abc")
    #expect(throws: SignInError.notOurs) { try request.code(from: URL(string: callback)!) }
}

@Test func decliningIsNotAFault() {
    let request = SignInRequest(site: site, verifier: "v", state: "abc")
    #expect(throws: SignInError.declined) {
        try request.code(from: URL(string: "\(back)?error=access_denied&error_description=No&state=abc")!)
    }
}

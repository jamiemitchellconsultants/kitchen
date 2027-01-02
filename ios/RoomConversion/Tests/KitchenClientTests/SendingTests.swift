import Foundation
import RoomConversion
import Testing
@testable import KitchenClient

private let (family, parents, neighbours) = (
    Membership(id: UUID(), name: "Smith family", role: .edit), Membership(id: UUID(), name: "Parents", role: .owner),
    Membership(id: UUID(), name: "Neighbours", role: .view)
)
private let familyToView = Membership(id: family.id, name: family.name, role: .view)
private let roomID = UUID()
private let (then, later) = ("2027-01-02T10:11:12.1234567Z", "2027-01-03T08:00:00.5Z")
private let sent = Sent(group: family.id, groupName: family.name, room: roomID, seen: then)

private func me(_ groups: Membership...) -> Me {
    Me(id: UUID(), name: "Jo Smith", email: "jo@example.test", groups: groups)
}

private func found(_ updatedAt: String) -> Result<StoredRoom, KitchenError> {
    .success(StoredRoom(id: roomID, updatedAt: updatedAt, room: exampleRoom))
}

private let name = "Sample kitchen (made up)"

@Test(arguments: [
    (nil, nil, nil, .signIn),
    (nil, sent, found(then), .signIn),
    (me(), nil, nil, .noGroup),
    (me(), sent, nil, .noGroup),
    (me(neighbours), nil, nil, .viewOnly),
    (me(neighbours, family), nil, nil, .add(to: family)),
    (me(neighbours, family, parents), nil, nil, .choose([family, parents])),
    (me(family, parents), sent, found(then), .ask(Ask(group: family, roomName: name, changedAt: nil))),
    (me(family), sent, found(later), .ask(Ask(group: family, roomName: name, changedAt: later))),
    (me(family, neighbours), sent, .failure(.gone), .onlyNew(to: [family], why: "It was deleted in Kitchen.")),
    (me(family), sent, .failure(.notAllowed("Not this one.")), .onlyNew(to: [family], why: "Not this one.")),
    (me(family), sent, .failure(.signedOut), .signIn),
    (me(familyToView, parents), sent, nil,
     .onlyNew(to: [parents], why: "You can look at the rooms in Smith family now, but not change them.")),
    (me(familyToView, parents), sent, found(then),
     .onlyNew(to: [parents], why: "You can look at the rooms in Smith family now, but not change them.")),
    (me(familyToView), sent, nil, .viewOnly),
    (me(parents), sent, .failure(.gone), .onlyNew(to: [parents], why: "You're not in the group that it was sent to.")),
] as [(Me?, Sent?, Result<StoredRoom, KitchenError>?, SendStep)])
func whatHappensNext(_ me: Me?, _ sent: Sent?, _ found: Result<StoredRoom, KitchenError>?, _ step: SendStep) {
    #expect(nextStep(me: me, sent: sent, found: found) == step)
}

/// Kitchen still refuses the update if the room changed, so asking is safe, and adding a second room isn't.
@Test(arguments: [nil, .failure(.offline), .failure(.refused("Busy."))] as [Result<StoredRoom, KitchenError>?])
func aRoomThatWasntLookedUpIsNeverAddedAgain(_ found: Result<StoredRoom, KitchenError>?) {
    #expect(nextStep(me: me(family), sent: sent, found: found) == .ask(Ask(group: family, roomName: "This room", changedAt: nil)))
}

// MARK: - Requests

private func api(_ answer: @escaping @Sendable (URLRequest) async throws -> StandIn.Answer) -> (api: KitchenAPI, web: StandIn) {
    let web = StandIn { $0.isForTokens ? tokens("access") : try await answer($0) }
    return (KitchenAPI(site: site, session: Session(site: site, store: Shelf("refresh"), web: web, now: { Date() })), web)
}

private func stored(_ id: UUID, _ updatedAt: String = then) throws -> StandIn.Answer {
    let room = String(decoding: try JSONEncoder().encode(exampleRoom), as: UTF8.self)
    return .init(200, #"{"id":"\#(id.uuidString.lowercased())","updatedAt":"\#(updatedAt)","room":\#(room),"later":true}"#)
}

private func object(_ data: Data?) throws -> NSDictionary {
    let data = try #require(data)
    return try #require(JSONSerialization.jsonObject(with: data) as? NSDictionary)
}

@Test func itFindsWhoTheyAreAndTheirGroups() async throws {
    let (api, web) = api { _ in
        .init(200, #"{"id":"\#(roomID)","name":"Jo Smith","email":"jo@example.test","admin":false,"groups":[{"id":"\#(family.id)","name":"Smith family","role":"edit","since":"x"}]}"#)
    }
    let me = try await api.me()
    #expect(me.name == "Jo Smith")
    #expect(me.groups == [family])
    let request = try #require(await web.toKitchen.first)
    #expect(request.httpMethod == "GET")
    #expect(request.url?.absoluteString == "https://kitchen.example.test/api/me")
}

@Test func theTimeStaysTheTextItCameAs() async throws {
    let (api, web) = api { _ in try stored(roomID) }
    let room = try await api.room(roomID, in: family.id)
    #expect(room.updatedAt == then)
    #expect(room.room == exampleRoom)
    _ = try await api.update(roomID, exampleRoom, seen: room.updatedAt, in: family.id)

    let requests = await web.toKitchen
    let path = "https://kitchen.example.test/api/groups/\(family.id)/rooms/\(roomID)"
    #expect(requests.map { "\($0.httpMethod!) \($0.url!)" } == ["GET \(path)", "PUT \(path)/scan"])
    var expected = try #require(object(JSONEncoder().encode(exampleRoom)) as? [String: Any])
    expected["source"] = nil
    expected["services"] = nil
    expected["seen"] = then
    #expect(try object(requests[1].httpBody) == expected as NSDictionary)
    #expect(requests[1].value(forHTTPHeaderField: "Content-Type") == "application/json")
}

/// The connection is lost just after Kitchen saved the room.
@Test func sendingANewRoomAgainUsesTheSameId() async throws {
    actor Rooms {
        var saved: [String: Data] = [:]
        func add(_ request: URLRequest) -> Bool {
            let id = URLComponents(url: request.url!, resolvingAgainstBaseURL: false)!.queryItems!.first { $0.name == "id" }!.value!
            defer { saved[id] = request.httpBody }
            return saved[id] == nil
        }
    }
    let rooms = Rooms()
    let (api, web) = api { request in
        if await rooms.add(request) { throw URLError(.networkConnectionLost) }
        return try stored(roomID)
    }
    await #expect(throws: KitchenError.offline) { try await api.add(exampleRoom, id: roomID, to: family.id) }
    #expect(try await api.add(exampleRoom, id: roomID, to: family.id).id == roomID)
    #expect(await rooms.saved.count == 1)
    let requests = await web.toKitchen
    #expect(requests.map { "\($0.httpMethod!) \($0.url!)" }
        == Array(repeating: "POST https://kitchen.example.test/api/groups/\(family.id)/rooms?id=\(roomID)", count: 2))
    #expect(try object(requests[1].httpBody) == object(JSONEncoder().encode(exampleRoom)))
}

@Test(arguments: [
    (409, #"{"detail":"It changed.","code":"changed","changedAt":"2027-01-03T08:00:00.5Z"}"#, .changed(at: later)),
    (409, #"{"detail":"This id is taken."}"#, .taken("This id is taken.")),
    (409, #"{"detail":"It changed.","code":"changed"}"#, .refused("It changed.")),
    (404, "", .gone),
    (403, #"{"detail":"You can look at this kitchen, but not change it."}"#, .notAllowed("You can look at this kitchen, but not change it.")),
    (403, "", .notAllowed("You can't do this in Kitchen.")),
    (400, #"{"title":"Invalid","errors":{"openings[0]":["Too wide.","Too high."],"name":["Empty."]}}"#,
     .refused("Name: Empty.\nWindow on wall 0: Too wide. Too high.")),
    (429, #"{"detail":"Wait a minute."}"#, .refused("Wait a minute.")),
    (502, "<html>", .refused("Kitchen answered with error 502.")),
    (200, "<html>", .refused("Something answered at Kitchen's address, but it isn't Kitchen.")),
] as [(Int, String, KitchenError)])
func whatARefusalMeans(_ status: Int, _ body: String, _ expected: KitchenError) async {
    let (api, _) = api { _ in .init(status, body) }
    await #expect(throws: expected) { try await api.update(roomID, exampleRoom, seen: then, in: family.id) }
}

/// The words that Validation.cs uses, under the headings that the form has.
@Test(arguments: [
    (["openings[1].height": ["Reaches above the ceiling."]], "Door on wall 2, height: Reaches above the ceiling."),
    (["openings[1].offset": ["Must not be negative."]], "Door on wall 2, from start of wall: Must not be negative."),
    (["openings[0].sill": ["Must not be negative."]], "Window on wall 0, height above floor: Must not be negative."),
    (["openings[1]": ["Overlaps openings[0]."]], "Door on wall 2: Overlaps the window on wall 0."),
    (["ceilingHeight": ["Must be above 0."]], "Ceiling height: Must be above 0."),
    (["corners": ["Walls must not cross, touch or have zero length."]], "Measurements: Walls must not cross, touch or have zero length."),
    (["corners[2].x": ["Too far."]], "Measurements: Too far."),
    (["services[1].height": ["Must not be negative."]], "Waste: Must not be negative."),
    // What isn't on the form.
    (["seen": ["Not a time."]], "Not a time."),
    (["openings[7].width": ["Too wide."], "services[9].x": ["Too far."], "$.corners": ["Not a number."]], "Not a number.\nToo far.\nToo wide."),
    (["openings[1]": ["Overlaps openings[7]."]], "Door on wall 2: Overlaps another opening."),
    // In the form's order.
    (["openings[1].width": ["B."], "openings[0].width": ["A."], "corners": ["C."], "name": ["N."]],
     "Name: N.\nMeasurements: C.\nWindow on wall 0, width: A.\nDoor on wall 2, width: B."),
] as [([String: [String]], String)])
func aRefusalUsesTheFormsOwnWords(_ errors: [String: [String]], _ expected: String) async throws {
    let body = String(decoding: try JSONEncoder().encode(["errors": errors]), as: UTF8.self)
    let (api, _) = api { _ in .init(400, body) }
    await #expect(throws: KitchenError.refused(expected)) { try await api.add(exampleRoom, id: roomID, to: family.id) }
}

/// An update keeps Kitchen's services, which needn't be the phone's.
@Test func aRefusedUpdateDoesntNameThePhonesServices() async {
    let (api, _) = api { _ in .init(400, #"{"errors":{"services[1].height":["Must not be negative."]}}"#) }
    await #expect(throws: KitchenError.refused("Must not be negative.")) {
        try await api.update(roomID, exampleRoom, seen: then, in: family.id)
    }
}

@Test func theExampleRoomIsTheSample() throws {
    let sample = URL(filePath: #filePath).appending(path: "../../../../../samples/room.json").standardized
    #expect(try JSONDecoder().decode(Room.self, from: Data(contentsOf: sample)) == exampleRoom)
}

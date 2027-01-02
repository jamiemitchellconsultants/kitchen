import Foundation
import RoomConversion
import Testing
@testable import KitchenClient

private let family = Membership(id: UUID(), name: "Smith family", role: .edit)
private let parents = Membership(id: UUID(), name: "Parents", role: .owner)
private let familyToView = Membership(id: family.id, name: family.name, role: .view)
private let offline = "Kitchen can't be reached. Your scan is safe on this phone. Try again when you're online."
private let signedOut = "You've been signed out. Sign in, then send again."

@MainActor private final class Drafts: DraftHolder {
    var draft: Draft?
    init(_ draft: Draft?) { self.draft = draft }
}

/// A phone with the example room on it.
@MainActor private final class Phone {
    enum SignIn { case agrees, closes, saysNo, comesFromElsewhere, cannotOpen }

    let kitchen: MadeUpKitchen
    let shelf: Shelf
    let settings: UserDefaults
    private(set) var drafts: Drafts
    private(set) var sender: Sender!
    var atSignIn = SignIn.agrees
    /// For each time the sign-in page was shown, whether it was private.
    private(set) var pages: [Bool] = []

    init(in groups: [Membership] = [family], signedIn: Bool = true, isNew: Bool = false) {
        kitchen = MadeUpKitchen(groups: groups)
        shelf = Shelf(signedIn ? "refresh" : nil)
        settings = UserDefaults(suiteName: "KitchenClientTests-\(UUID())")!
        drafts = Drafts(.example)
        settings.set(!isNew, forKey: "hasStarted")
        start()
    }

    private func start() {
        sender = Sender(site: site, store: shelf, web: kitchen, drafts: drafts, settings: settings) { [weak self] address, isPrivate in
            guard let self else { return nil }
            self.pages.append(isPrivate)
            let state = URLComponents(url: address, resolvingAgainstBaseURL: false)!.queryItems!.first { $0.name == "state" }!.value!
            let back = "com.jamiemitchellconsultants.kitchenscanner:/signed-in"
            switch self.atSignIn {
            case .agrees: return URL(string: "\(back)?state=\(state)&code=c")
            case .closes: return nil
            case .saysNo: return URL(string: "\(back)?state=\(state)&error=access_denied")
            case .comesFromElsewhere: return URL(string: "\(back)?state=other&code=c")
            case .cannotOpen: throw URLError(.unknown)
            }
        }
    }

    /// The app is closed and opened again, with what was saved on the phone.
    func restart() throws {
        drafts = Drafts(try JSONDecoder().decode(Draft.self, from: JSONEncoder().encode(drafts.draft!)))
        start()
    }

    func correct(_ height: Int = 2450) { drafts.draft!.room.ceilingHeight = height }

    /// Sent once, without trouble.
    func sent() async -> Sent {
        await sender.send()
        return drafts.draft!.sent!
    }
}

private func ask(_ changedAt: String? = nil, in group: Membership = family) -> Sender.Question {
    .update(Ask(group: group, roomName: "Example kitchen", changedAt: changedAt))
}

// MARK: - A new room

@MainActor @Test func aNewRoomGoesToTheOnlyGroup() async throws {
    let phone = Phone()
    #expect(phone.drafts.draft?.isInKitchen == false)
    let sent = await phone.sent()
    let saved = try #require(await phone.kitchen.rooms[sent.room])
    #expect(saved.room == phone.drafts.draft?.room)
    #expect(sent == Sent(group: family.id, groupName: "Smith family", room: sent.room, seen: saved.updatedAt, person: Person.jo.id))
    #expect(phone.drafts.draft?.sentTo == "Smith family")
    #expect(phone.sender.address == site.address(of: sent))
    #expect(phone.sender.message == nil)
    #expect(phone.sender.question == nil)
    #expect(!phone.sender.isBusy)
}

@MainActor @Test func withTwoGroupsItAsksWhich() async {
    let phone = Phone(in: [family, parents])
    await phone.sender.send()
    #expect(phone.sender.question == .which([family, parents]))
    #expect(await phone.kitchen.rooms.isEmpty)
    await phone.sender.add(to: parents)
    #expect(phone.sender.question == nil)
    #expect(phone.drafts.draft?.sent?.group == parents.id)
}

@MainActor @Test func aGroupThatWasChosenIsntAskedFor() async {
    let phone = Phone(in: [family, parents])
    phone.sender.chosen = parents.id
    #expect(await phone.sent().group == parents.id)
}

@MainActor @Test func whenTheGroupIsFullItSaysSoInKitchensWords() async {
    let phone = Phone()
    await phone.kitchen.now(most: 0)
    await phone.sender.send()
    #expect(phone.sender.message == "This group has 0 rooms, and there can't be more. Delete one first.")
    #expect(phone.drafts.draft?.sent == nil)
}

// MARK: - A connection that is lost

@MainActor @Test func aLostAnswerMakesNoSecondRoom() async throws {
    let phone = Phone()
    await phone.kitchen.now(line: .losesAnswer)
    await phone.sender.send()
    #expect(phone.sender.message == offline)
    #expect(phone.drafts.draft?.isInKitchen == false)
    try phone.restart()
    await phone.sender.send()
    #expect(await phone.kitchen.rooms.count == 1)
    #expect(phone.drafts.draft?.isInKitchen == true)
}

@MainActor @Test func aCorrectionAfterALostAnswerAsks() async throws {
    let phone = Phone()
    await phone.kitchen.now(line: .losesAnswer)
    await phone.sender.send()
    phone.correct()
    try phone.restart()
    await phone.sender.send()
    // It was this phone that saved it, so there is nothing to warn about.
    #expect(phone.sender.question == ask())
    #expect(phone.drafts.draft?.isInKitchen == false)
    await phone.sender.update()
    #expect(await phone.kitchen.rooms.values.map(\.room.ceilingHeight) == [2450])
    #expect(phone.drafts.draft?.isInKitchen == true)
}

@MainActor @Test func aChangeInKitchenAfterALostAnswerIsWarnedAbout() async throws {
    let phone = Phone()
    await phone.kitchen.now(line: .losesAnswer)
    await phone.sender.send()
    let id = try #require(await phone.kitchen.rooms.keys.first)
    await phone.kitchen.change(id) { $0.ceilingHeight = 2300 }
    phone.correct()
    let changedAt = await phone.kitchen.rooms[id]?.updatedAt
    await phone.sender.send()
    #expect(phone.sender.question == ask(changedAt))
    // The warning stays after Cancel.
    phone.sender.question = nil
    await phone.sender.send()
    #expect(phone.sender.question == ask(changedAt))
}

@MainActor @Test func aRoomThatNeverArrivedIsAdded() async throws {
    let phone = Phone()
    await phone.sender.refresh()
    await phone.kitchen.now(line: .down)
    await phone.sender.send()
    #expect(phone.sender.message == offline)
    await phone.kitchen.now(line: .works)
    phone.correct()
    try phone.restart()
    await phone.sender.send()
    #expect(await phone.kitchen.rooms.values.map(\.room.ceilingHeight) == [2450])
    #expect(phone.drafts.draft?.isInKitchen == true)
}

@MainActor @Test func afterALostAnswerAnotherGroupGetsARoomOfItsOwn() async {
    let phone = Phone(in: [family, parents])
    phone.sender.chosen = family.id
    await phone.kitchen.now(line: .losesAnswer)
    await phone.sender.send()
    phone.sender.chosen = parents.id
    #expect(await phone.sent().group == parents.id)
    #expect(await Set(phone.kitchen.rooms.values.map(\.group)) == [family.id, parents.id])
}

/// The id is in use by a room that isn't in the group.
@MainActor @Test func anIdThatIsTakenElsewhereIsReplaced() async throws {
    let phone = Phone(in: [family, parents])
    phone.sender.chosen = family.id
    let first = await phone.sent()
    phone.drafts.draft = .example
    phone.drafts.draft!.newRoom = NewRoom(id: first.room, group: parents.id)
    phone.sender.chosen = parents.id
    let second = await phone.sent()
    #expect(second.room != first.room)
    #expect(await phone.kitchen.rooms.count == 2)
}

@MainActor @Test func aLostAnswerToAnUpdateIsNoChangeInKitchen() async throws {
    let phone = Phone()
    let sent = await phone.sent()
    await phone.kitchen.change(sent.room) { $0.openings[1].hinge = .right }
    phone.correct()
    await phone.sender.send()
    await phone.kitchen.now(line: .losesAnswer)
    await phone.sender.update()
    #expect(phone.sender.message == offline)
    phone.correct(2460)
    try phone.restart()
    await phone.sender.send()
    #expect(phone.sender.question == ask())
}

// MARK: - Sending again

@MainActor @Test func sendingAgainAsksAndUpdates() async {
    let phone = Phone()
    let sent = await phone.sent()
    phone.correct()
    #expect(phone.drafts.draft?.sentTo == nil)
    await phone.sender.send()
    #expect(phone.sender.question == ask())
    #expect(await phone.kitchen.rooms[sent.room]?.room.ceilingHeight == 2400)
    await phone.sender.update()
    #expect(phone.sender.question == nil)
    #expect(await phone.kitchen.rooms[sent.room]?.room.ceilingHeight == 2450)
    #expect(await phone.kitchen.rooms.count == 1)
    #expect(phone.drafts.draft?.isInKitchen == true)
}

@MainActor @Test func aChangeInKitchenIsWarnedAboutAndThenReplaced() async {
    let phone = Phone()
    let sent = await phone.sent()
    await phone.kitchen.change(sent.room) { $0.services.removeLast() }
    phone.correct()
    await phone.sender.send()
    #expect(phone.sender.question == ask(await phone.kitchen.rooms[sent.room]?.updatedAt))
    await phone.sender.update()
    #expect(await phone.kitchen.rooms[sent.room]?.room.ceilingHeight == 2450)
    #expect(phone.drafts.draft?.isInKitchen == true)
}

@MainActor @Test func aChangeWhileItAsksMakesItAskAgain() async {
    let phone = Phone()
    let sent = await phone.sent()
    phone.correct()
    await phone.sender.send()
    await phone.kitchen.change(sent.room) { $0.ceilingHeight = 2300 }
    await phone.sender.update()
    #expect(phone.sender.question == ask(await phone.kitchen.rooms[sent.room]?.updatedAt))
    #expect(await phone.kitchen.rooms[sent.room]?.room.ceilingHeight == 2300)
    await phone.sender.update()
    #expect(await phone.kitchen.rooms[sent.room]?.room.ceilingHeight == 2450)
}

@MainActor @Test func savingAsNewLeavesTheFirstRoom() async {
    let phone = Phone()
    let first = await phone.sent()
    phone.correct()
    await phone.sender.send()
    await phone.sender.saveAsNew()
    let second = phone.drafts.draft?.sent
    #expect(second?.room != first.room)
    #expect(await phone.kitchen.rooms.count == 2)
    #expect(await phone.kitchen.rooms[first.room]?.room.ceilingHeight == 2400)
}

@MainActor @Test func cancellingChangesNothing() async {
    let phone = Phone()
    let sent = await phone.sent()
    phone.correct()
    await phone.sender.send()
    phone.sender.question = nil
    #expect(phone.drafts.draft?.sent == sent)
    #expect(await phone.kitchen.rooms.values.map(\.room.ceilingHeight) == [2400])
}

@MainActor @Test func aDeletedRoomCanOnlyBeSavedAsNew() async {
    let phone = Phone()
    let sent = await phone.sent()
    await phone.kitchen.delete(sent.room)
    phone.correct()
    await phone.sender.send()
    #expect(phone.sender.question == .onlyNew(to: [family], why: "It was deleted in Kitchen."))
    await phone.sender.saveAsNew()
    #expect(await phone.kitchen.rooms.count == 1)
    #expect(phone.drafts.draft?.isInKitchen == true)
}

@MainActor @Test func aRoomThatIsDeletedWhileItAsksCanOnlyBeSavedAsNew() async {
    let phone = Phone()
    let sent = await phone.sent()
    phone.correct()
    await phone.sender.send()
    await phone.kitchen.delete(sent.room)
    await phone.sender.update()
    #expect(phone.sender.question == .onlyNew(to: [family], why: "It was deleted in Kitchen."))
}

@MainActor @Test func whoCanNoLongerEditTheGroupIsOfferedAnother() async {
    let phone = Phone(in: [family, parents])
    phone.sender.chosen = family.id
    _ = await phone.sent()
    phone.correct()
    await phone.sender.send()
    await phone.kitchen.now(in: [familyToView, parents])
    await phone.sender.update()
    #expect(phone.sender.question
        == .onlyNew(to: [parents], why: "You can look at the rooms in Smith family now, but not change them."))
    await phone.sender.saveAsNew()
    #expect(phone.drafts.draft?.sent?.group == parents.id)
}

@MainActor @Test func savingAsNewAsksWhichGroupIfItCantTell() async {
    let other = Membership(id: UUID(), name: "Flat", role: .edit)
    let phone = Phone(in: [family])
    _ = await phone.sent()
    await phone.kitchen.now(in: [parents, other])
    await phone.sender.send()
    #expect(phone.sender.question == .onlyNew(to: [parents, other], why: "You're not in the group that it was sent to."))
    await phone.sender.saveAsNew()
    #expect(phone.sender.question == .which([parents, other]))
}

@MainActor @Test func offlineItStopsBeforeAsking() async {
    let phone = Phone()
    _ = await phone.sent()
    phone.correct()
    await phone.kitchen.now(line: .down)
    await phone.sender.send()
    #expect(phone.sender.question == nil)
    #expect(phone.sender.message == offline)
    await phone.kitchen.now(line: .works)
    await phone.sender.send()
    #expect(phone.sender.message == nil)
}

/// A scan that finishes while the one before it is still being sent.
@MainActor @Test func anAnswerAboutAnOlderScanIsntTakenForThisOne() async {
    for alreadySaved in [false, true] {
        let phone = Phone()
        let sending = Task { await phone.sender.send() }
        while !phone.sender.isBusy { await Task.yield() }
        while alreadySaved, await phone.kitchen.rooms.isEmpty { await Task.yield() }
        phone.drafts.draft = .example
        await sending.value
        #expect(await phone.kitchen.rooms.count == (alreadySaved ? 1 : 0))
        #expect(phone.drafts.draft?.sent == nil)
        #expect(phone.drafts.draft?.newRoom == nil)
    }
}

@MainActor @Test func aCorrectionMadeWhileSendingIsStillToBeSent() async {
    let phone = Phone()
    let sending = Task { await phone.sender.send() }
    while await phone.kitchen.rooms.isEmpty { await Task.yield() }
    phone.correct()
    await sending.value
    #expect(phone.drafts.draft?.sent != nil)
    #expect(phone.drafts.draft?.isInKitchen == false)
    #expect(phone.drafts.draft?.room.ceilingHeight == 2450)
}

@MainActor @Test func pressingTwiceSendsOnce() async {
    let phone = Phone()
    async let one: Void = phone.sender.send()
    async let two: Void = phone.sender.send()
    _ = await (one, two)
    #expect(await phone.kitchen.asked.filter { $0.hasPrefix("POST /api") }.count == 1)
}

// MARK: - Signing in and out

@MainActor @Test func signingInFromSendGoesOnToSend() async {
    let phone = Phone(signedIn: false)
    await phone.sender.send()
    #expect(phone.pages == [false])
    #expect(phone.drafts.draft?.isInKitchen == true)
    #expect(phone.sender.account == .signedIn(name: "Jo Smith", groups: [family]))
}

@MainActor @Test(arguments: [Phone.SignIn.closes, .saysNo])
private func closingTheSheetOrSayingNoChangesNothing(_ what: Phone.SignIn) async {
    let phone = Phone(signedIn: false)
    await phone.sender.refresh()
    phone.atSignIn = what
    await phone.sender.send()
    #expect(phone.sender.message == nil)
    #expect(phone.sender.account == .signedOut)
    #expect(phone.drafts.draft?.room == Draft.example.room)
    #expect(await phone.kitchen.asked.isEmpty)
    await phone.sender.signIn()
    #expect(phone.sender.message == nil)
    #expect(!phone.sender.isBusy)
}

@MainActor @Test(arguments: [Phone.SignIn.comesFromElsewhere, .cannotOpen])
private func aSignInThatGoesWrongSaysSo(_ what: Phone.SignIn) async {
    let phone = Phone(signedIn: false)
    phone.atSignIn = what
    await phone.sender.signIn()
    #expect(phone.sender.message == "The sign-in didn't finish. Try again.")
    #expect(phone.sender.account == .signedOut)
}

@MainActor @Test func theSheetAfterSigningOutIsPrivate() async throws {
    let phone = Phone()
    await phone.sender.refresh()
    await phone.sender.signOut()
    #expect(phone.sender.account == .signedOut)
    #expect(await phone.kitchen.asked.last?.hasSuffix("/logout") == true)
    try phone.restart()
    phone.atSignIn = .closes
    await phone.sender.signIn()
    phone.atSignIn = .agrees
    await phone.sender.signIn()
    #expect(phone.pages == [true, true])
    // Only the first one after it.
    await phone.kitchen.endSignIns()
    await phone.sender.send()
    await phone.sender.send()
    #expect(phone.pages == [true, true, false])
}

@MainActor @Test func someoneInNoGroupCanUseAnotherLogin() async {
    let phone = Phone(in: [])
    await phone.sender.send()
    #expect(phone.sender.account.obstacle == "You need an invitation. Open the link you were sent first.")
    #expect(phone.sender.account.isInNoGroup)
    #expect(phone.sender.message == nil)

    phone.atSignIn = .closes
    await phone.sender.useAnotherLogin()
    #expect(phone.sender.account.isInNoGroup)
    phone.atSignIn = .agrees
    await phone.kitchen.now(in: [family])
    await phone.sender.useAnotherLogin()
    #expect(phone.pages == [true, true])
    #expect(phone.sender.account == .signedIn(name: "Jo Smith", groups: [family]))
    #expect(phone.sender.account.obstacle == nil)
}

@MainActor @Test func whoCanOnlyViewIsToldToAsk() async {
    let phone = Phone(in: [familyToView])
    await phone.sender.send()
    #expect(phone.sender.account.obstacle == "You can look at your group's kitchen, but not change it. Ask its owner.")
    #expect(!phone.sender.account.isInNoGroup)
    #expect(await phone.kitchen.rooms.isEmpty)
}

@MainActor @Test func beingSignedOutWhileSendingKeepsTheScan() async {
    let phone = Phone()
    await phone.sender.refresh()
    await phone.kitchen.endSignIns()
    await phone.sender.send()
    #expect(phone.sender.message == signedOut)
    #expect(phone.sender.account == .signedOut)
    #expect(phone.pages.isEmpty)
    await phone.sender.send()
    #expect(phone.pages == [false])
    #expect(phone.drafts.draft?.isInKitchen == true)
}

@MainActor @Test func beingSignedOutWhileItAsksLetsThemSignInAgain() async {
    let phone = Phone()
    _ = await phone.sent()
    phone.correct()
    await phone.sender.send()
    await phone.kitchen.endSignIns()
    await phone.sender.update()
    #expect(phone.sender.message == signedOut)
    #expect(phone.sender.account == .signedOut)
    await phone.sender.send()
    #expect(phone.pages == [false])
    #expect(phone.sender.question == ask())
}

@MainActor @Test func aNewlyInstalledAppIsSignedOut() async throws {
    let phone = Phone(isNew: true)
    await phone.sender.refresh()
    #expect(phone.sender.account == .signedOut)
    #expect(try phone.shelf.read() == nil)
    #expect(await phone.kitchen.asked.isEmpty)
    await phone.sender.signIn()
    try phone.restart()
    await phone.sender.refresh()
    #expect(phone.sender.account == .signedIn(name: "Jo Smith", groups: [family]))
}

@MainActor @Test func aNewlyInstalledAppThatCantClearTheKeychainUsesNobodysSignIn() async throws {
    let phone = Phone(isNew: true)
    phone.shelf.setLocked(true)
    await phone.sender.send()
    #expect(phone.sender.message == "This phone's keychain can't be used just now. Unlock the phone and try again.")
    phone.shelf.setLocked(false)
    await phone.sender.refresh()
    #expect(phone.sender.account == .signedOut)
    #expect(try phone.shelf.read() == nil)
}

/// Kitchen knows no name for someone who hasn't signed in on its page yet.
@MainActor @Test(arguments: [("", "jo@example.test", "jo@example.test"), ("", "", nil)] as [(String, String, String?)])
func someoneWithoutANameIsShownByTheirAddress(_ name: String, _ email: String, _ shown: String?) async {
    let phone = Phone(in: [])
    await phone.kitchen.now(Person(name: name, email: email), in: [])
    await phone.sender.refresh()
    #expect(phone.sender.account == .signedIn(name: shown, groups: []))
}

@MainActor @Test func startingOfflineSaysNothingAndStaysSignedIn() async {
    let phone = Phone()
    await phone.kitchen.now(line: .down)
    await phone.sender.refresh()
    #expect(phone.sender.account == .signedIn(name: nil, groups: nil))
    #expect(phone.sender.message == nil)
}

@MainActor @Test func theGroupShownIsWhereANewRoomWouldGo() async {
    let phone = Phone(in: [family, parents, Membership(id: UUID(), name: "Neighbours", role: .view)])
    await phone.sender.refresh()
    #expect(phone.sender.account.editable == [family, parents])
    #expect(phone.sender.group == nil)
    phone.sender.chosen = parents.id
    #expect(phone.sender.group == parents)
    _ = await phone.sent()
    phone.sender.chosen = nil
    #expect(phone.sender.group == parents)
}

// MARK: - Two people on one phone

private let flat = Membership(id: UUID(), name: "Holiday flat", role: .edit)

/// The ways in which someone stops being signed in, or someone else takes their place.
private enum Leaving: CaseIterable { case signsOut, isSignedOut, isReplaced }

@MainActor extension Phone {
    /// Jo leaves, and the next one to sign in is someone else, or Jo again.
    fileprivate func now(_ person: Person, in groups: [Membership], after leaving: Leaving) async {
        switch leaving {
        case .signsOut: await sender.signOut()
        case .isSignedOut:
            await kitchen.endSignIns()
            await sender.refresh()
            #expect(sender.account == .signedOut)
        case .isReplaced: break
        }
        await kitchen.now(person, in: groups)
        if leaving == .isReplaced { await sender.useAnotherLogin() }
    }
}

@MainActor @Test(arguments: Leaving.allCases)
private func whatOnePersonChoseIsNotTheNextOnesChoice(_ leaving: Leaving) async {
    let phone = Phone(in: [family, parents])
    await phone.sender.refresh()
    phone.sender.chosen = parents.id
    await phone.now(.alex, in: [flat, parents], after: leaving)
    await phone.sender.send()
    #expect(phone.sender.question == .which([flat, parents]))
    #expect(phone.sender.group == nil)
    #expect(await phone.kitchen.rooms.isEmpty)
    await phone.sender.add(to: flat)
    #expect(await phone.kitchen.rooms.values.map(\.group) == [flat.id])
}

@MainActor @Test(arguments: Leaving.allCases, [MadeUpKitchen.Line.down, .losesAnswer])
private func whereOnePersonTriedToSendIsNotTheNextOnesChoice(_ leaving: Leaving, _ line: MadeUpKitchen.Line) async throws {
    let phone = Phone(in: [family, parents])
    await phone.sender.refresh()
    phone.sender.chosen = parents.id
    await phone.kitchen.now(line: line)
    await phone.sender.send()
    #expect(phone.sender.message == offline)
    await phone.kitchen.now(line: .works)
    let saved = await phone.kitchen.rooms.count
    try phone.restart()
    await phone.sender.refresh()
    await phone.now(.alex, in: [flat, parents], after: leaving)
    await phone.sender.send()
    #expect(phone.sender.question == .which([flat, parents]))
    #expect(await phone.kitchen.rooms.count == saved)
    await phone.sender.add(to: flat)
    #expect(phone.drafts.draft?.sent?.group == flat.id)
    #expect(await phone.kitchen.rooms.count == saved + 1)
}

@MainActor @Test(arguments: Leaving.allCases)
private func theSamePersonFinishesWhatTheyBeganWithoutASecondRoom(_ leaving: Leaving) async throws {
    let phone = Phone(in: [family, parents])
    await phone.sender.refresh()
    phone.sender.chosen = parents.id
    await phone.kitchen.now(line: .losesAnswer)
    await phone.sender.send()
    try phone.restart()
    await phone.sender.refresh()
    await phone.now(.jo, in: [family, parents], after: leaving)
    await phone.sender.send()
    #expect(phone.sender.question == nil)
    #expect(phone.drafts.draft?.isInKitchen == true)
    #expect(await phone.kitchen.rooms.values.map(\.group) == [parents.id])
}

/// It is the same scan, so it is the same room, whoever in the group sends it.
@MainActor @Test func anotherPersonWhoChoosesTheSameGroupMakesNoSecondRoom() async {
    let phone = Phone(in: [family, parents])
    await phone.sender.refresh()
    phone.sender.chosen = parents.id
    await phone.kitchen.now(line: .losesAnswer)
    await phone.sender.send()
    await phone.now(.alex, in: [flat, parents], after: .signsOut)
    await phone.sender.send()
    await phone.sender.add(to: parents)
    #expect(await phone.kitchen.rooms.count == 1)
    #expect(phone.drafts.draft?.isInKitchen == true)
}

@MainActor @Test func aNewRoomDoesntGoWhereSomeoneElseSentTheFirstOne() async {
    let phone = Phone(in: [family, parents])
    await phone.sender.refresh()
    phone.sender.chosen = parents.id
    _ = await phone.sent()
    #expect(phone.sender.saveAsNewWords == "Save as a new room in Parents")
    await phone.now(.alex, in: [flat, parents], after: .signsOut)
    await phone.sender.send()
    #expect(phone.sender.question == ask(in: parents))
    #expect(phone.sender.saveAsNewWords == "Save as a new room")
    await phone.sender.saveAsNew()
    #expect(phone.sender.question == .which([flat, parents]))
    #expect(await phone.kitchen.rooms.count == 1)
}

@MainActor @Test func aNewRoomNamesItsGroupIfThereAreSeveral() async {
    let phone = Phone(in: [family, parents])
    await phone.sender.refresh()
    #expect(phone.sender.saveAsNewWords == "Save as a new room")
    phone.sender.chosen = family.id
    #expect(phone.sender.saveAsNewWords == "Save as a new room in Smith family")
    await phone.kitchen.now(.jo, in: [family])
    await phone.sender.refresh()
    #expect(phone.sender.saveAsNewWords == "Save as a new room")
}

// MARK: - Words

@Test(arguments: [
    (nil, nil),
    ("2027-01-03T08:00:00.1234567Z", "3 January"),
    ("2027-01-03T08:00:00Z", "3 January"),
    ("2027-01-02T23:30:00.5Z", "3 January"),
])
func theWarningGivesTheDayWhereThePhoneIs(_ changedAt: String?, _ day: String?) {
    let ask = Ask(group: family, roomName: "Kitchen", changedAt: changedAt)
    #expect(ask.question == #""Kitchen" is in Smith family already."#)
    #expect(ask.warning(in: TimeZone(secondsFromGMT: 3600)!) == day.map {
        "It was changed in Kitchen on \($0), after you sent it. Updating replaces those walls, doors and windows with the ones on this phone."
    })
}

@Test func aTimeThatCantBeReadStillWarns() {
    #expect(Ask(group: family, roomName: "Kitchen", changedAt: "soon").warning()?.hasPrefix("It was changed in Kitchen after you sent it.") == true)
}

@Test func aRoomHasAnAddressInKitchen() {
    let sent = Sent(group: family.id, groupName: family.name, room: UUID(), seen: "")
    #expect(site.address(of: sent).absoluteString
        == "https://kitchen.example.test/#room/\(family.id.uuidString.lowercased())/\(sent.room.uuidString.lowercased())")
}

@Test func thePrivacyPageIsOnTheSite() {
    #expect(site.privacy.absoluteString == "https://kitchen.example.test/privacy")
}

@Test func theExampleIsTheSampleUnderAnotherName() {
    var room = exampleRoom
    room.name = "Example kitchen"
    #expect(Draft.example.room == room)
    #expect(Draft.example.id != Draft.example.id)
}

import Combine
import Foundation
import RoomConversion

/// Where the app keeps its one draft. Setting it saves it on the phone.
@MainActor public protocol DraftHolder: AnyObject {
    var draft: Draft? { get set }
}

/// Shows a page to sign in on, and gives the address that it came back to. Nil if the person closed it. A private one knows
/// nothing of who is signed in to Safari.
public typealias SignInPage = @MainActor (_ address: URL, _ isPrivate: Bool) async throws -> URL?

/// Who is signed in, as far as the phone knows.
public enum Account: Equatable, Sendable {
    case signedOut
    /// Without a name and groups, Kitchen hasn't said yet.
    case signedIn(name: String?, groups: [Membership]?)

    /// The groups that they can send a room to.
    public var editable: [Membership] {
        guard case .signedIn(_, let groups?) = self else { return [] }
        return groups.filter { $0.role != .view }
    }

    public var isInNoGroup: Bool { if case .signedIn(_, []?) = self { true } else { false } }

    /// Why they can't send anything.
    public var obstacle: String? {
        guard case .signedIn(_, .some) = self, editable.isEmpty else { return nil }
        return isInNoGroup ? "You need an invitation. Open the link you were sent first."
            : "You can look at your group's kitchen, but not change it. Ask its owner."
    }
}

/// Sends the draft to Kitchen, signing in first if need be. The app shows what this says and passes on what is pressed.
///
/// The draft is only ever added to, so a scan can't be lost here. What is needed to try again is saved with it before
/// anything is sent.
@MainActor public final class Sender: ObservableObject {
    public enum Question: Equatable, Sendable {
        case which([Membership])
        case update(Ask)
        case onlyNew(to: [Membership], why: String)
    }

    @Published public private(set) var account = Account.signedOut
    @Published public private(set) var isBusy = false
    /// What went wrong, in words for the person.
    @Published public private(set) var message: String?
    /// To cancel, set it to nil.
    @Published public var question: Question?
    /// The group they chose for a new room, where there are several. It is gone when they sign out or anyone signs in.
    @Published public var chosen: UUID?

    private let site: Site
    private let store: any TokenStore
    private let drafts: any DraftHolder
    private let settings: UserDefaults
    private let page: SignInPage
    private let session: Session
    private let api: KitchenAPI
    /// Goes up when someone signs in or out, so that an older answer doesn't say who is signed in.
    private var signIn = 0
    /// Whoever is signed in, once Kitchen has said.
    private var person: UUID?
    /// The draft that was there when a button was pressed.
    private var pressedFor: UUID?
    /// Nil if another scan has taken its place since. That one is only sent when someone asks.
    private var draft: Draft? { drafts.draft.flatMap { $0.id == pressedFor ? $0 : nil } }

    /// The keychain outlives the app, so a sign-in from before it was installed is removed the first time.
    private static let hasStarted = "hasStarted"
    /// After signing out, the next sign-in asks who they are.
    private static let asksWho = "asksWho"

    public init(
        site: Site, store: any TokenStore, web: any Web, drafts: any DraftHolder, settings: UserDefaults, page: @escaping SignInPage
    ) {
        self.site = site
        self.store = store
        self.drafts = drafts
        self.settings = settings
        self.page = page
        session = Session(site: site, store: store, web: web, now: { Date() })
        api = KitchenAPI(site: site, session: session)
    }

    /// The group that a new room would go to, if that is clear. Where someone else sent this scan, or tried to, says nothing
    /// about where this person wants it.
    public var group: Membership? {
        let editable = account.editable
        var likely = [chosen]
        if let person, let draft = drafts.draft {
            if draft.newRoom?.person == person { likely.append(draft.newRoom?.group) }
            if draft.sent?.person == person { likely.append(draft.sent?.group) }
        }
        let known = likely.compactMap { id in editable.first { $0.id == id } }
        return known.first ?? (editable.count == 1 ? editable[0] : nil)
    }

    public var saveAsNewWords: String {
        guard account.editable.count > 1, let group else { return "Save as a new room" }
        return "Save as a new room in \(group.name)"
    }

    /// What the site says about privacy.
    public var privacy: URL { site.privacy }

    /// The draft's room in the planner, once it has been sent.
    public var address: URL? { drafts.draft?.sent.map(site.address) }

    // MARK: - What can be pressed

    /// Finds out who is signed in. It says nothing if it can't, because nobody asked.
    public func refresh() async {
        guard !isBusy else { return }
        _ = try? await whoIsSignedIn()
    }

    public func signIn() async {
        await work { if try await self.showPage(isPrivate: false) { _ = try await self.whoIsSignedIn() } }
    }

    /// Whoever is signed in stays so, unless someone else signs in.
    public func useAnotherLogin() async {
        await work { if try await self.showPage(isPrivate: true) { _ = try await self.whoIsSignedIn() } }
    }

    public func signOut() async {
        await work {
            self.settings.set(true, forKey: Self.asksWho)
            self.someoneElse(.signedOut)
            await self.session.signOut()
        }
    }

    public func send() async {
        await work { try await self.decide(maySignIn: true) }
    }

    /// Adds the room to the group they chose when asked which.
    public func add(to group: Membership) async {
        chosen = group.id
        await work { try await self.addRoom(to: group) }
    }

    public func update() async {
        guard case .update(let ask) = question else { return }
        await work { try await self.updateRoom(ask) }
    }

    public func saveAsNew() async {
        await work {
            if let group = self.group { try await self.addRoom(to: group) } else { self.question = .which(self.account.editable) }
        }
    }

    /// One thing at a time.
    private func work(_ what: @MainActor () async throws -> Void) async {
        guard !isBusy else { return }
        isBusy = true
        pressedFor = drafts.draft?.id
        message = nil
        question = nil
        defer { isBusy = false }
        do { try await what() } catch {
            if error as? KitchenError == .signedOut { account = .signedOut }
            message = words(for: error)
        }
    }

    private func words(for error: any Error) -> String {
        switch error as? KitchenError {
        case .offline: "Kitchen can't be reached. Your scan is safe on this phone. Try again when you're online."
        case .signedOut: "You've been signed out. Sign in, then send again."
        case .refused(let why), .notAllowed(let why), .taken(let why): why
        case .gone, .changed, nil: "Something went wrong. Your scan is safe on this phone. Try again."
        }
    }

    // MARK: - Signing in

    /// Nil if nobody is.
    private func whoIsSignedIn() async throws -> Me? {
        if !settings.bool(forKey: Self.hasStarted) {
            guard (try? store.clear()) != nil else { throw KitchenError.keychain }
            settings.set(true, forKey: Self.hasStarted)
        }
        let before = signIn
        do {
            guard try await session.isSignedIn else { throw KitchenError.signedOut }
            if before == signIn, account == .signedOut { account = .signedIn(name: nil, groups: nil) }
            let me = try await api.me()
            if before == signIn {
                person = me.id
                account = .signedIn(name: [me.name, me.email].first { !$0.isEmpty }, groups: me.groups)
            }
            return me
        } catch KitchenError.signedOut {
            guard before == signIn else { throw KitchenError.signedOut }
            let wasSignedIn = account != .signedOut
            account = .signedOut
            if wasSignedIn { throw KitchenError.signedOut }
            return nil
        } catch let error as KitchenError {
            throw error
        } catch {
            throw KitchenError.keychain
        }
    }

    /// False if they closed the page or said No.
    private func showPage(isPrivate: Bool) async throws -> Bool {
        let request = SignInRequest(site: site)
        do {
            guard let back = try await page(request.address, isPrivate || settings.bool(forKey: Self.asksWho)) else { return false }
            try await session.finish(request, code: request.code(from: back))
        } catch SignInError.declined {
            return false
        } catch let error as KitchenError {
            throw error
        } catch {
            throw KitchenError.refused("The sign-in didn't finish. Try again.")
        }
        settings.set(true, forKey: Self.hasStarted)
        settings.set(false, forKey: Self.asksWho)
        someoneElse(.signedIn(name: nil, groups: nil))
        return true
    }

    /// From here on it may be another person, who doesn't take over anything that was chosen before.
    private func someoneElse(_ account: Account) {
        signIn += 1
        person = nil
        chosen = nil
        self.account = account
    }

    // MARK: - Sending

    private func decide(maySignIn: Bool) async throws {
        let me = try await whoIsSignedIn()
        var found: Result<StoredRoom, KitchenError>?
        if let draft, let sent = draft.sent, account.editable.contains(where: { $0.id == sent.group }) {
            let (now, answer) = try await lookUp(sent, tried: draft.tried)
            change { $0.sent = now }
            found = answer
        }
        guard let draft else { return }
        try await take(nextStep(me: me, sent: draft.sent, found: found), maySignIn: maySignIn)
    }

    private func take(_ step: SendStep, maySignIn: Bool = false) async throws {
        switch step {
        case .signIn:
            guard maySignIn else { throw KitchenError.signedOut }
            if try await showPage(isPrivate: false) { try await decide(maySignIn: false) }
        case .noGroup, .viewOnly: break // The account says so.
        case .choose(let groups):
            if let group { try await addRoom(to: group) } else { question = .which(groups) }
        case .add(let group): try await addRoom(to: group)
        case .ask(let ask): question = .update(ask)
        case .onlyNew(let groups, let why): question = .onlyNew(to: groups, why: why)
        }
    }

    /// What Kitchen has now of a room that was sent. It throws if that can't be found out. If the last change there was this
    /// phone's own, whose answer was lost, the phone has seen it.
    private func lookUp(_ sent: Sent, tried: [Room]) async throws -> (Sent, Result<StoredRoom, KitchenError>) {
        do {
            let stored = try await api.room(sent.room, in: sent.group)
            let isOurs = tried.contains { $0.isSameScan(as: stored.room) }
            return (isOurs ? sent.seen(at: stored.updatedAt) : sent, .success(stored))
        } catch KitchenError.gone {
            return (sent, .failure(.gone))
        } catch KitchenError.notAllowed(let why) {
            return (sent, .failure(.notAllowed(why)))
        }
    }

    private func addRoom(to group: Membership, again: Bool = false) async throws {
        guard let draft else { return }
        let id = draft.newRoom.flatMap { $0.group == group.id ? $0.id : nil } ?? UUID()
        change {
            $0.newRoom = NewRoom(id: id, group: group.id, person: person)
            $0.trying()
        }
        do {
            took(draft, try await api.add(draft.room, id: id, to: group.id), in: group.id, named: group.name)
        } catch KitchenError.taken(let why) {
            // Kitchen has a room with this id, or no space for another. Only the room itself tells which.
            let unseen = Sent(group: group.id, groupName: group.name, room: id, seen: "", person: person)
            let (sent, found) = try await lookUp(unseen, tried: draft.tried)
            switch found {
            case .success(let stored):
                change {
                    $0.sent = sent
                    $0.newRoom = nil
                }
                try await take(.ask(Ask(group: group, stored: stored, seen: sent.seen)))
            case .failure:
                if again { throw KitchenError.refused(why) }
                change { $0.newRoom = nil }
                try await addRoom(to: group, again: true)
            }
        } catch KitchenError.gone {
            throw KitchenError.refused("You're not in \(group.name) any more.")
        }
    }

    private func updateRoom(_ ask: Ask) async throws {
        guard let draft, let sent = draft.sent else { return }
        change { $0.trying() }
        do {
            let stored = try await api.update(sent.room, draft.room, seen: ask.changedAt ?? sent.seen, in: sent.group)
            took(draft, stored, in: sent.group, named: ask.group.name)
        } catch KitchenError.changed(let at) {
            question = .update(Ask(group: ask.group, roomName: ask.roomName, changedAt: at))
        } catch KitchenError.gone {
            try await decide(maySignIn: false)
        } catch KitchenError.notAllowed {
            try await decide(maySignIn: false)
        }
    }

    private func took(_ draft: Draft, _ stored: StoredRoom, in group: UUID, named name: String) {
        change {
            $0.sent = Sent(group: group, groupName: name, room: stored.id, seen: stored.updatedAt, person: person)
            $0.sentRoom = draft.room
            $0.newRoom = nil
            $0.tried = []
        }
    }

    /// Notes something about the draft. Corrections made in the meantime stay.
    private func change(_ note: (inout Draft) -> Void) {
        guard var draft else { return }
        note(&draft)
        drafts.draft = draft
    }
}

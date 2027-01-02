import KitchenClient
import SwiftUI

/// The part of the form that signs in and sends the room. What it says and asks is decided by `Sender`.
struct SendView: View {
    @EnvironmentObject private var store: DraftStore
    @ObservedObject var sender: Sender
    /// A measurement that is still being typed isn't in the room yet.
    let isTyping: Bool

    var body: some View {
        Section("Send to Kitchen") {
            account
            if let obstacle = sender.account.obstacle {
                Text(obstacle)
                if sender.account.isInNoGroup {
                    button("Use another login") { await sender.useAnotherLogin() }
                }
            } else {
                group
                if let sentTo = store.draft?.sentTo, let address = sender.address {
                    Label("Sent to \(sentTo).", systemImage: "checkmark.circle").foregroundStyle(.green)
                    Link("Open in Kitchen", destination: address)
                    button("Send again") { await sender.send() }
                } else {
                    button("Send") { await sender.send() }.disabled(isTyping)
                }
            }
            if sender.isBusy { ProgressView().frame(maxWidth: .infinity).accessibilityLabel("Please wait") }
            if let message = sender.message { Text(message).foregroundStyle(.red) }
        }
    }

    @ViewBuilder
    private var account: some View {
        switch sender.account {
        case .signedOut:
            button("Sign in") { await sender.signIn() }
        case .signedIn(let name, _):
            let who = Text(name.map { "Signed in as \($0)" } ?? "Signed in")
            let out = button("Sign out") { await sender.signOut() }.buttonStyle(.borderless)
            ViewThatFits(in: .horizontal) {
                HStack { who; Spacer(); out }
                VStack(alignment: .leading, spacing: 12) { who; out }
            }
        }
    }

    @ViewBuilder
    private var group: some View {
        let editable = sender.account.editable
        if editable.count > 1 {
            Picker("Kitchen", selection: Binding { sender.group?.id } set: { sender.chosen = $0 }) {
                if sender.group == nil { Text("Choose").tag(UUID?.none) }
                ForEach(editable, id: \.id) { Text($0.name).tag(Optional($0.id)) }
            }
            .pickerStyle(.navigationLink)
            .disabled(sender.isBusy)
        } else if let only = editable.first {
            LabeledContent("Kitchen", value: only.name)
        }
    }

    private func button(_ title: String, _ press: @escaping () async -> Void) -> some View {
        Button(title) { Task { await press() } }.disabled(sender.isBusy)
    }
}

/// What sending needs of the whole form, because the form only loads the sections that are in view.
struct Asking: ViewModifier {
    @EnvironmentObject private var store: DraftStore
    @Environment(\.scenePhase) private var scenePhase
    @ObservedObject var sender: Sender

    func body(content: Content) -> some View {
        content
            .sheet(item: $sender.question) { QuestionView(question: $0, sender: sender) }
            .task(id: scenePhase) { if scenePhase == .active { await sender.refresh() } }
            .onChange(of: sender.message) { _, message in announce(message) }
            .onChange(of: store.draft?.sentTo) { _, group in announce(group.map { "Sent to \($0)." }) }
    }

    private func announce(_ words: String?) {
        if let words { AccessibilityNotification.Announcement(words).post() }
    }
}

/// Asks where the room goes, or whether it replaces the one that was sent before.
private struct QuestionView: View {
    let question: Sender.Question
    let sender: Sender

    var body: some View {
        Form {
            switch question {
            case .which(let groups):
                Section("Send it to which group?") {
                    ForEach(groups, id: \.id) { group in button(group.name) { await sender.add(to: group) } }
                }
            case .update(let ask):
                Section {
                    Text(ask.question).font(.headline)
                    if let warning = ask.warning() { Label(warning, systemImage: "exclamationmark.triangle") }
                }
                Section {
                    button("Update it") { await sender.update() }
                } footer: {
                    VStack(alignment: .leading, spacing: 4) {
                        Text("Walls, doors, windows and height change.")
                        Text("Services, door hinges and designs stay as they are in Kitchen.")
                        Text("Units don't move with the walls, so check your designs afterwards.")
                    }
                }
                saveAsNew
            case .onlyNew(_, let why):
                Section {
                    Text("This room can't be updated.").font(.headline)
                    Text(why)
                }
                saveAsNew
            }
            Section { Button("Cancel", role: .cancel) { sender.question = nil } }
        }
        .presentationDetents([.medium, .large])
    }

    private var saveAsNew: some View {
        Section { button("Save as a new room") { await sender.saveAsNew() } }
    }

    private func button(_ title: String, _ press: @escaping () async -> Void) -> some View {
        Button(title) { Task { await press() } }
    }
}

extension Sender.Question: @retroactive Identifiable {
    /// The same for all, so that one question can follow another in the same sheet.
    public var id: Int { 0 }
}

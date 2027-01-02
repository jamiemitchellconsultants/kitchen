import KitchenClient
import RoomConversion
import SwiftUI

/// Lets the person check the scan against a tape measure, correct it and send it.
struct ReviewView: View {
    @EnvironmentObject private var store: DraftStore
    let sender: Sender?
    @FocusState private var focused: String?

    var body: some View {
        if let draft = store.draft {
            if let sender { form(draft).modifier(Asking(sender: sender)) } else { form(draft) }
        }
    }

    private func form(_ draft: Draft) -> some View {
        Form {
            Section {
                PlanView(room: draft.room).frame(height: 240)
                LabeledContent("Name") {
                    TextField("Name", text: room.name).multilineTextAlignment(.trailing).focused($focused, equals: "name")
                }
            } footer: {
                Text("Numbers are walls. Blue is a window, orange a door and green an open gap. Check the measurements below, then send the room to Kitchen at the end.")
            }

            if let error = store.saveError {
                Section { Text(error).foregroundStyle(.red) }
            }
            if !draft.warnings.isEmpty {
                Section("Check these") {
                    ForEach(draft.warnings, id: \.self) { Label($0, systemImage: "exclamationmark.triangle") }
                }
            }

            Section {
                length("Ceiling height", id: "ceiling", room.ceilingHeight)
                ForEach(draft.room.corners.indices, id: \.self) { wall in
                    MillimetreField(label: "Wall \(wall)", id: "wall\(wall)", value: draft.room.length(ofWall: wall), focused: $focused) {
                        store.draft?.room.setLength($0, ofWall: wall)
                    }
                }
            } header: {
                Text("Measurements")
            } footer: {
                Text("In millimetres. Correcting a wall also changes the wall opposite, to keep the room's shape.")
            }

            ForEach(draft.room.openings.indices, id: \.self) { i in
                openingSection(i)
            }

            Section {
                ForEach(draft.room.services.indices, id: \.self) { i in
                    LabeledContent(draft.room.services[i].kind.rawValue.capitalized) {
                        Text(verbatim: "\(draft.room.services[i].x), \(draft.room.services[i].y)")
                    }
                }
                .onDelete { store.draft?.room.services.remove(atOffsets: $0) }
            } header: {
                Text("Services")
            } footer: {
                Text(draft.room.services.isEmpty ? "None found." : "Swipe to delete a wrong guess.")
            }

            if let sender {
                SendView(sender: sender, isTyping: focused != nil)
            } else {
                Section("Send to Kitchen") {
                    Text("This copy of the app doesn't know where Kitchen is, so it can't send. You can still share the room file.")
                }
            }
            shareSection
        }
        .toolbar {
            ToolbarItemGroup(placement: .keyboard) {
                Spacer()
                Button("Done") { focused = nil }
            }
        }
    }

    @ViewBuilder
    private func openingSection(_ i: Int) -> some View {
        if let opening = store.draft?.room.openings[safe: i] {
            let binding = openingBinding(at: i, fallback: opening)
            Section("\(opening.kind.rawValue.capitalized) on wall \(opening.wall)") {
                Picker("Type", selection: binding.kind) {
                    ForEach(OpeningKind.allCases, id: \.self) { Text($0.rawValue.capitalized) }
                }
                length("From start of wall", id: "offset\(i)", binding.offset)
                length("Width", id: "width\(i)", binding.width)
                length("Height", id: "height\(i)", binding.height)
                length("Height above floor", id: "sill\(i)", binding.sill)
                Button("Delete", role: .destructive) {
                    focused = nil
                    store.draft?.room.openings.remove(at: i)
                }
                .accessibilityLabel("Delete the \(opening.kind.rawValue) on wall \(opening.wall)")
            }
        }
    }

    private var shareSection: some View {
        Section {
            if let file = store.roomFile() { ShareLink("Share the room file", item: file) }
            if let raw = store.rawScan { ShareLink("Share the raw scan", item: raw) }
        } header: {
            Text("Share")
        } footer: {
            Text("The files describe your home, so take care who you share them with.")
        }
    }

    // MARK: - Bindings

    private var room: Binding<Room> {
        let fallback = store.draft!.room
        return Binding { store.draft?.room ?? fallback } set: { store.draft?.room = $0 }
    }

    /// Safe to read after the opening has been deleted, which SwiftUI can do while a row animates away.
    private func openingBinding(at i: Int, fallback: Opening) -> Binding<Opening> {
        Binding {
            store.draft?.room.openings[safe: i] ?? fallback
        } set: { new in
            if store.draft?.room.openings.indices.contains(i) == true { store.draft?.room.openings[i] = new }
        }
    }

    private func length(_ label: String, id: String, _ value: Binding<Int>) -> some View {
        MillimetreField(label: label, id: id, value: value.wrappedValue, focused: $focused) { value.wrappedValue = $0 }
    }
}

/// A whole-millimetre field that takes effect when editing ends, not on every key.
private struct MillimetreField: View {
    let label: String
    let id: String
    let value: Int
    var focused: FocusState<String?>.Binding
    let onCommit: (Int) -> Void
    @State private var text = ""

    var body: some View {
        LabeledContent(label) {
            TextField(label, text: $text)
                .keyboardType(.numberPad)
                .multilineTextAlignment(.trailing)
                .monospacedDigit()
                .focused(focused, equals: id)
        }
        .onAppear { text = String(value) }
        .onChange(of: value) { text = String(value) }
        .onChange(of: focused.wrappedValue) { old, new in
            guard old == id, new != id else { return }
            if let number = Int(text), number != value { onCommit(number) }
            text = String(value)
        }
    }
}

extension Array {
    subscript(safe i: Int) -> Element? { indices.contains(i) ? self[i] : nil }
}

import KitchenClient
import RoomPlan
import SwiftUI

struct HomeView: View {
    @EnvironmentObject private var store: DraftStore
    let sender: Sender?
    @State private var scanning = false
    @State private var confirmingReplace = false

    var body: some View {
        Group {
            if store.draft != nil {
                ReviewView(sender: sender)
                    .toolbar {
                        if RoomCaptureSession.isSupported {
                            ToolbarItem(placement: .topBarTrailing) {
                                Button("New scan") { confirmingReplace = true }
                            }
                        }
                    }
            } else {
                ContentUnavailableView {
                    Label("No scan yet", systemImage: "square.split.bottomrightquarter")
                } description: {
                    Text(RoomCaptureSession.isSupported
                        ? "Clear the floor edges and open the blinds. Walk slowly round the room, pointing the phone at each wall from floor to ceiling."
                        : "Scanning needs an iPhone Pro. You can try the example room.")
                    if store.hasUnreadable {
                        Text("This version of the app can't open the room that was here. It's kept until you scan again, in case an update can open it.")
                    }
                } actions: {
                    if RoomCaptureSession.isSupported {
                        Button("Scan the kitchen") { scanning = true }.buttonStyle(.borderedProminent)
                        example
                    } else {
                        example.buttonStyle(.borderedProminent)
                    }
                    if let sender { PrivacyLink(address: sender.privacy) }
                }
            }
        }
        .navigationTitle("Kitchen Scanner")
        .navigationBarTitleDisplayMode(.inline)
        .fullScreenCover(isPresented: $scanning) { ScanView() }
        .confirmationDialog("Replace this room?", isPresented: $confirmingReplace, titleVisibility: .visible) {
            Button("Scan and replace", role: .destructive) { scanning = true }
        } message: {
            Text("When the new scan finishes, it replaces the room on this phone, including your corrections. Rooms already sent to Kitchen stay there.")
        }
    }

    private var example: some View {
        Button("Try an example room") { store.draft = .example }
    }
}

import RoomPlan
import SwiftUI

struct HomeView: View {
    @EnvironmentObject private var store: DraftStore
    @State private var scanning = false
    @State private var confirmingReplace = false

    var body: some View {
        Group {
            if store.draft != nil {
                ReviewView()
                    .toolbar {
                        ToolbarItem(placement: .topBarTrailing) {
                            Button("New scan") { confirmingReplace = true }
                        }
                    }
            } else {
                ContentUnavailableView {
                    Label("No scan yet", systemImage: "square.split.bottomrightquarter")
                } description: {
                    Text("Clear the floor edges and open the blinds. Walk slowly round the room, pointing the phone at each wall from floor to ceiling.")
                } actions: {
                    Button("Scan the kitchen") { scanning = true }
                        .buttonStyle(.borderedProminent)
                        .disabled(!RoomCaptureSession.isSupported)
                    if !RoomCaptureSession.isSupported {
                        Text("Scanning needs an iPhone or iPad with LiDAR.")
                    }
                }
            }
        }
        .navigationTitle("Kitchen Scanner")
        .navigationBarTitleDisplayMode(.inline)
        .fullScreenCover(isPresented: $scanning) { ScanView() }
        .confirmationDialog("Replace this room?", isPresented: $confirmingReplace, titleVisibility: .visible) {
            Button("Scan and replace", role: .destructive) { scanning = true }
        } message: {
            Text("When the new scan finishes, it replaces the room on this phone, including your corrections. Rooms already sent to your Mac stay there.")
        }
    }
}

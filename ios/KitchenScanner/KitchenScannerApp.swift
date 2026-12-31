import SwiftUI

@main
struct KitchenScannerApp: App {
    @StateObject private var store = DraftStore()

    var body: some Scene {
        WindowGroup {
            NavigationStack {
                HomeView()
            }
            .environmentObject(store)
        }
    }
}

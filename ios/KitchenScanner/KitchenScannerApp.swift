import KitchenClient
import SwiftUI

@main
struct KitchenScannerApp: App {
    @StateObject private var store: DraftStore
    /// Nil if this copy of the app doesn't know where Kitchen is.
    private let sender: Sender?

    init() {
        let store = DraftStore(), sheet = SignInSheet()
        _store = StateObject(wrappedValue: store)
        sender = Site.ofThisBuild.map {
            Sender(site: $0, store: KeychainStore(), web: Internet(), drafts: store, settings: .standard, page: { try await sheet.show($0, isPrivate: $1) })
        }
    }

    var body: some Scene {
        WindowGroup {
            NavigationStack {
                HomeView(sender: sender)
            }
            .environmentObject(store)
        }
    }
}

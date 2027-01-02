import Foundation
import KitchenClient

extension Site {
    /// Where Kitchen is, from ios/Local.xcconfig. Nil if this copy of the app was built without it.
    static let ofThisBuild: Site? = {
        func setting(_ name: String) -> String { Bundle.main.object(forInfoDictionaryKey: name) as? String ?? "" }
        return Site(kitchen: setting("KitchenSite"), realm: setting("KitchenRealm"))
    }()
}

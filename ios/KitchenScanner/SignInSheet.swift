import AuthenticationServices
import KitchenClient

/// Apple's sheet for signing in on a web page. Only it receives the address that the page comes back to.
@MainActor
final class SignInSheet: NSObject, ASWebAuthenticationPresentationContextProviding {
    private var sheet: ASWebAuthenticationSession?
    private var answer: CheckedContinuation<URL?, any Error>?

    /// Nil if the person closed it. A private one shares nothing with Safari.
    func show(_ address: URL, isPrivate: Bool) async throws -> URL? {
        defer { sheet = nil }
        return try await withCheckedThrowingContinuation { answer in
            self.answer = answer
            let sheet = ASWebAuthenticationSession(url: address, callbackURLScheme: SignInRequest.scheme) { back, error in
                Task { @MainActor in self.finish(back, error) }
            }
            sheet.presentationContextProvider = self
            sheet.prefersEphemeralWebBrowserSession = isPrivate
            self.sheet = sheet
            if !sheet.start() { finish(nil, ASWebAuthenticationSessionError(.presentationContextInvalid)) }
        }
    }

    /// A sheet that can't start may say so twice, and only the first counts.
    private func finish(_ back: URL?, _ error: (any Error)?) {
        if let error, (error as? ASWebAuthenticationSessionError)?.code != .canceledLogin {
            answer?.resume(throwing: error)
        } else {
            answer?.resume(returning: back)
        }
        answer = nil
    }

    func presentationAnchor(for session: ASWebAuthenticationSession) -> ASPresentationAnchor {
        let scenes = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }
        return scenes.compactMap(\.keyWindow).first ?? ASPresentationAnchor()
    }
}

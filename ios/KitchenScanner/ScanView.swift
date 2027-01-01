import RoomPlan
import SwiftUI

/// Runs one RoomPlan scan and builds the final room from it.
@MainActor
final class Scanner: NSObject, ObservableObject {
    enum State { case scanning, processing, failed(String) }

    @Published var state = State.scanning
    let view = RoomCaptureView(frame: .zero)
    var onFinish: ((CapturedRoom) throws -> Void)?
    private var cancelled = false

    override init() {
        super.init()
        view.captureSession.delegate = self
    }

    func start() {
        state = .scanning
        view.captureSession.run(configuration: RoomCaptureSession.Configuration())
    }

    func finish() {
        state = .processing
        view.captureSession.stop()
    }

    func cancel() {
        cancelled = true
        view.captureSession.stop()
    }

    private func process(_ data: CapturedRoomData, error: Error?) async {
        guard !cancelled else { return }
        if let error {
            state = .failed(error.localizedDescription)
            return
        }
        state = .processing
        do {
            let room = try await RoomBuilder(options: [.beautifyObjects]).capturedRoom(from: data)
            guard !cancelled else { return }
            try onFinish?(room)
        } catch {
            state = .failed(error.localizedDescription)
        }
    }
}

extension Scanner: RoomCaptureSessionDelegate {
    nonisolated func captureSession(_ session: RoomCaptureSession, didEndWith data: CapturedRoomData, error: (any Error)?) {
        Task { @MainActor in await self.process(data, error: error) }
    }
}

struct ScanView: View {
    @EnvironmentObject private var store: DraftStore
    @Environment(\.dismiss) private var dismiss
    @StateObject private var scanner = Scanner()

    var body: some View {
        ZStack {
            CaptureView(view: scanner.view).ignoresSafeArea()
            switch scanner.state {
            case .scanning:
                EmptyView()
            case .processing:
                ProgressView("Building the room…")
                    .padding(24)
                    .background(.regularMaterial, in: .rect(cornerRadius: 12))
            case .failed(let message):
                VStack(spacing: 16) {
                    Text("The scan didn't work").font(.headline)
                    Text(message).multilineTextAlignment(.center)
                    Button("Scan again") { scanner.start() }.buttonStyle(.borderedProminent)
                }
                .padding(24)
                .background(.regularMaterial, in: .rect(cornerRadius: 12))
                .padding()
            }
        }
        .safeAreaInset(edge: .top) {
            HStack {
                Button("Cancel") {
                    scanner.cancel()
                    dismiss()
                }
                Spacer()
                if case .scanning = scanner.state {
                    Button("Done") { scanner.finish() }.fontWeight(.semibold)
                }
            }
            .buttonStyle(.bordered)
            .padding(.horizontal)
        }
        .onAppear {
            UIApplication.shared.isIdleTimerDisabled = true
            scanner.onFinish = { room in
                try store.finish(room)
                dismiss()
            }
            scanner.start()
        }
        .onDisappear { UIApplication.shared.isIdleTimerDisabled = false }
    }
}

private struct CaptureView: UIViewRepresentable {
    let view: RoomCaptureView

    func makeUIView(context: Context) -> RoomCaptureView { view }
    func updateUIView(_ uiView: RoomCaptureView, context: Context) {}
}

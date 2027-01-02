import RoomConversion
import SwiftUI

/// The room from above, with numbered walls.
struct PlanView: View {
    let room: Room
    /// Room for half a wall's number, which grows with the text.
    @ScaledMetric(relativeTo: .caption) private var number = 8.0

    var body: some View {
        Canvas { context, size in
            let xs = room.corners.map { Double($0.x) }, ys = room.corners.map { Double($0.y) }
            guard let minX = xs.min(), let maxX = xs.max(), let minY = ys.min(), let maxY = ys.max(),
                  maxX > minX, maxY > minY else { return }
            let gap = number + 8, margin = gap + number + 4
            let scale = min((size.width - 2 * margin) / (maxX - minX), (size.height - 2 * margin) / (maxY - minY))
            let left = (size.width - (maxX - minX) * scale) / 2
            let top = (size.height - (maxY - minY) * scale) / 2
            func place(_ x: Double, _ y: Double) -> CGPoint {
                CGPoint(x: left + (x - minX) * scale, y: top + (maxY - y) * scale)
            }

            var outline = Path()
            outline.addLines(room.corners.map { place(Double($0.x), Double($0.y)) })
            outline.closeSubpath()
            context.fill(outline, with: .color(.secondary.opacity(0.12)))
            context.stroke(outline, with: .color(.primary), lineWidth: 3)

            for wall in room.corners.indices {
                let a = room.corners[wall], b = room.corners[(wall + 1) % room.corners.count]
                let dx = Double(b.x - a.x), dy = Double(b.y - a.y)
                let length = hypot(dx, dy)
                guard length > 0 else { continue }
                func along(_ distance: Double) -> CGPoint {
                    place(Double(a.x) + dx * distance / length, Double(a.y) + dy * distance / length)
                }

                for opening in room.openings where opening.wall == wall {
                    var line = Path()
                    line.move(to: along(Double(opening.offset)))
                    line.addLine(to: along(Double(opening.offset + opening.width)))
                    context.stroke(line, with: .color(colour(opening.kind)), lineWidth: 7)
                }

                // The room is on the left of each wall, so outside is to the right.
                let middle = along(length / 2)
                context.draw(Text("\(wall)").font(.caption.bold()),
                             at: CGPoint(x: middle.x + dy / length * gap, y: middle.y + dx / length * gap))
            }
        }
        .accessibilityLabel("Plan of the room, with \(room.corners.count) walls and \(room.openings.count) openings")
    }

    private func colour(_ kind: OpeningKind) -> Color {
        switch kind {
        case .door: .orange
        case .window: .blue
        case .opening: .green
        }
    }
}

import SwiftUI

struct ContentView: View {
    private static let colors: [Color] = [.yellow, .red, .green, .cyan, .orange, .pink, .purple, .white]

    @State private var colorIndex = 0

    var body: some View {
        ZStack {
            Color.black.ignoresSafeArea()

            Text("Hello World")
                .font(.system(size: 56, weight: .heavy, design: .rounded))
                .foregroundStyle(Self.colors[colorIndex])
                .minimumScaleFactor(0.5)
                .lineLimit(1)
                .padding()
                .accessibilityHint("Tap to change the color")
        }
        // The whole screen is the tap target, so the text is easy to hit.
        .contentShape(Rectangle())
        .onTapGesture {
            withAnimation(.easeInOut(duration: 0.25)) {
                colorIndex = (colorIndex + 1) % Self.colors.count
            }
        }
    }
}

#Preview {
    ContentView()
}

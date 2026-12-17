import SwiftUI

/// The Android app's colours (wwwroot/app.css), so both phones look like the same product.
enum Theme {
    static let background = Color(hex: 0x0B0E13)
    static let surface = Color(hex: 0x161B23)
    static let field = Color(hex: 0x0F1319)
    static let border = Color(hex: 0x2B323D)
    static let divider = Color(hex: 0x222935)
    static let text = Color(hex: 0xE8EAED)
    static let soft = Color(hex: 0xC9CED6)
    static let muted = Color(hex: 0x9AA3AF)
    static let faint = Color(hex: 0x8B94A1)
    static let amber = Color(hex: 0xF5A524)
    static let amberDeep = Color(hex: 0x2A2213)
    static let amberRing = Color(hex: 0x3A2F16)
    static let onAmber = Color(hex: 0x1A1406)
    static let good = Color(hex: 0x4ADE80)
    static let bad = Color(hex: 0xF87171)
    static let warnFill = Color(hex: 0x2A1A12)
    static let warnBorder = Color(hex: 0x7C2D12)
}

extension Color {
    init(hex: UInt32) {
        self.init(red: Double((hex >> 16) & 0xFF) / 255, green: Double((hex >> 8) & 0xFF) / 255, blue: Double(hex & 0xFF) / 255)
    }
}

/// A full-width card with an uppercase heading, like the Android settings sections (.sec).
struct Card<Content: View>: View {
    let title: String
    @ViewBuilder let content: Content

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            Text(title.uppercased())
                .font(.system(size: 12, weight: .semibold)).tracking(0.6)
                .foregroundStyle(Theme.muted)
                .padding(.horizontal, 16).padding(.top, 14).padding(.bottom, 4)
            content
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Theme.surface, in: RoundedRectangle(cornerRadius: 16))
    }
}

/// One row inside a `Section`: a label with an optional explanation, and whatever goes on the right.
struct Row<Trailing: View>: View {
    let label: String
    var sub: String?
    var divider = true
    @ViewBuilder var trailing: Trailing

    var body: some View {
        VStack(spacing: 0) {
            if divider { Theme.divider.frame(height: 1) }
            HStack(alignment: .center, spacing: 12) {
                VStack(alignment: .leading, spacing: 3) {
                    Text(label).font(.system(size: 15, weight: .medium)).foregroundStyle(Theme.text)
                    if let sub { Text(sub).font(.system(size: 13)).foregroundStyle(Theme.muted).fixedSize(horizontal: false, vertical: true) }
                }
                Spacer(minLength: 0)
                trailing
            }
            .padding(.horizontal, 16).padding(.vertical, 10)
            .frame(minHeight: 56)
        }
    }
}

extension Row where Trailing == EmptyView {
    init(label: String, sub: String? = nil, divider: Bool = true) {
        self.init(label: label, sub: sub, divider: divider) { EmptyView() }
    }
}

struct SmallButton: View {
    let title: String
    var danger = false
    var disabled = false
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            Text(title).font(.system(size: 14, weight: .semibold))
                .foregroundStyle(danger ? Theme.bad : Theme.text)
                .padding(.horizontal, 14).frame(height: 44)
                .background(Theme.field, in: RoundedRectangle(cornerRadius: 12))
                .overlay(RoundedRectangle(cornerRadius: 12).stroke(Theme.border))
        }
        .buttonStyle(.plain)
        .disabled(disabled)
        .opacity(disabled ? 0.5 : 1)
    }
}

struct BigButton: View {
    let title: String
    var primary = false
    var disabled = false
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            Text(title).font(.system(size: 17, weight: .semibold))
                .foregroundStyle(primary ? Theme.onAmber : Theme.text)
                .frame(maxWidth: .infinity).frame(height: 64)
                .background(primary ? Theme.amber : Theme.surface, in: RoundedRectangle(cornerRadius: 16))
                .overlay(RoundedRectangle(cornerRadius: 16).stroke(primary ? .clear : Theme.border))
        }
        .buttonStyle(.plain)
        .disabled(disabled)
        .opacity(disabled ? 0.5 : 1)
    }
}

struct Warning<Content: View>: View {
    @ViewBuilder let content: Content
    var body: some View {
        VStack(alignment: .leading, spacing: 8) { content }
            .font(.system(size: 14)).foregroundStyle(Theme.text)
            .padding(.horizontal, 14).padding(.vertical, 12)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(Theme.warnFill, in: RoundedRectangle(cornerRadius: 14))
            .overlay(RoundedRectangle(cornerRadius: 14).stroke(Theme.warnBorder))
    }
}

/// The screen background and padding every page shares.
struct Screen<Content: View>: View {
    @ViewBuilder let content: Content
    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) { content }
                .padding(.horizontal, 16).padding(.top, 8).padding(.bottom, 24)
        }
        .background(Theme.background.ignoresSafeArea())
        .scrollContentBackground(.hidden)
    }
}

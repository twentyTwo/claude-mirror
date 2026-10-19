import AppKit
import ClaudeMirrorCore
import ServiceManagement
import SwiftUI

@main
struct ClaudeMirrorApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate
    @StateObject private var model = AppModel()

    var body: some Scene {
        Window("Claude Mirror", id: "main") {
            ContentView()
                .environmentObject(model)
                .environment(\.palette, model.palette)
                .tint(ColorThemes.accent(model.settings.colorTheme))
                .frame(minWidth: 900, minHeight: 600)
                .onAppear { model.start() }
        }
        .defaultSize(width: 1180, height: 780)
        .commands {
            CommandGroup(after: .toolbar) {
                Button("Refresh") { Task { await model.refresh() } }
                    .keyboardShortcut("r", modifiers: .command)
            }
            CommandGroup(replacing: .newItem) {}
        }

        // Closing the window keeps the app in the menu bar: the meter there stays live.
        MenuBarExtra {
            MenuBarPanel()
                .environmentObject(model)
                .environment(\.palette, model.palette)
                .tint(ColorThemes.accent(model.settings.colorTheme))
                .onAppear { model.start() }
        } label: {
            MenuBarLabel(pressure: model.pressure, text: model.menuBarText)
        }
        .menuBarExtraStyle(.window)

        Settings {
            SettingsView()
                .environmentObject(model)
                .environment(\.palette, model.palette)
                .tint(ColorThemes.accent(model.settings.colorTheme))
        }
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }
}

/// The status item: two mini bars (5h over 7d) and the percentages as text.
struct MenuBarLabel: View {
    var pressure: UsagePressure?
    var text: String

    var body: some View {
        if pressure?.fiveHourFraction == nil && pressure?.weeklyFraction == nil {
            Image(systemName: "gauge.with.dots.needle.33percent")
        } else {
            HStack(spacing: 4) {
                Image(nsImage: UsageIndicator.menuBarImage(five: pressure?.fiveHourFraction, seven: pressure?.weeklyFraction))
                Text(text)
            }
        }
    }
}

extension AppModel {
    /// "5h 24% · 7d 68%" for the status item.
    var menuBarText: String {
        guard let p = pressure else { return "" }
        return [p.fiveHourFraction.map { "5h \(Fmt.percent($0))" }, p.weeklyFraction.map { "7d \(Fmt.percent($0))" }]
            .compactMap { $0 }.joined(separator: " · ")
    }
}

/// Launch at login through the system's login items (System Settings › General › Login Items).
enum LoginItem {
    static var isEnabled: Bool { SMAppService.mainApp.status == .enabled }

    static func set(_ enabled: Bool) throws {
        if enabled { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
    }
}

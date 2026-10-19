import AppKit
import ClaudeMirrorCore
import SwiftUI

/// The Settings window (⌘,): appearance and color theme, launch at login, and the data sources.
struct SettingsView: View {
    var body: some View {
        TabView {
            AppearanceSettings()
                .tabItem { Label("General", systemImage: "gearshape") }
            DataSettings()
                .tabItem { Label("Data", systemImage: "externaldrive") }
        }
        .frame(width: 600)
    }
}

struct AppearanceSettings: View {
    @EnvironmentObject private var model: AppModel
    @State private var launchAtLogin = LoginItem.isEnabled
    @State private var loginError: String?

    var body: some View {
        Form {
            Section {
                Picker("Appearance", selection: Binding(get: { model.settings.theme }, set: { t in model.update { $0.theme = t } })) {
                    ForEach(AppThemePreference.allCases, id: \.self) { Text($0.label).tag($0) }
                }
                .pickerStyle(.radioGroup)
            } footer: {
                Detail("Light or dark, or follow macOS.")
            }

            Section {
                ColorThemePicker()
            } header: {
                Text("Color theme")
            } footer: {
                Detail("Each theme is an accent color (top) with a matching set of chart colors (bottom). Limit colors (green, amber, red) stay the same.")
            }

            Section {
                Toggle("Open Claude Mirror at login", isOn: $launchAtLogin)
                    .onChange(of: launchAtLogin) { _, enabled in
                        do {
                            try LoginItem.set(enabled)
                            loginError = nil
                        } catch {
                            loginError = error.localizedDescription
                            launchAtLogin = LoginItem.isEnabled
                        }
                    }
                if let loginError { Text(loginError).font(.caption).foregroundStyle(Status.high.text) }
            } footer: {
                Detail("Closing the window keeps Claude Mirror in the menu bar, where the 5-hour and weekly meter stays live. Quit from the menu bar panel.")
            }
        }
        .formStyle(.grouped)
        .padding(.vertical, 8)
    }
}

/// The whole combination per theme: the accent band over the theme's three chart colors.
struct ColorThemePicker: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 10), count: 3), spacing: 10) {
            ForEach(ColorThemes.all, id: \.id) { theme in
                let selected = model.settings.colorTheme == theme.id
                let chart = ChartColors.categorical(theme.id)
                Button {
                    model.update { $0.colorTheme = theme.id }
                } label: {
                    VStack(spacing: 6) {
                        VStack(spacing: 2) {
                            RoundedRectangle(cornerRadius: 3).fill(ColorThemes.accent(theme.id)).frame(height: 14)
                            HStack(spacing: 2) {
                                ForEach(0..<3, id: \.self) { RoundedRectangle(cornerRadius: 3).fill(chart[$0]).frame(height: 14) }
                            }
                        }
                        .padding(4)
                        .background(.background, in: RoundedRectangle(cornerRadius: 6))
                        .overlay(RoundedRectangle(cornerRadius: 6).strokeBorder(selected ? Color.accentColor : Color.secondary.opacity(0.3), lineWidth: selected ? 2 : 1))
                        Text(theme.name).font(.caption)
                    }
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .help("\(theme.name): \(theme.description)")
                .accessibilityLabel("\(theme.name): \(theme.description)")
                .accessibilityAddTraits(selected ? .isSelected : [])
            }
        }
    }
}

struct DataSettings: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        Form {
            Section {
                PathField(title: "Claude folder", placeholder: TranscriptLoader.defaultClaudeDirectory, directory: true,
                          value: model.settings.claudeDirectoryOverride) { v in model.update { $0.claudeDirectoryOverride = v } }
                PathField(title: "Pricing table", placeholder: "Bundled pricing.json", directory: false,
                          value: model.settings.pricingOverridePath) { v in model.update { $0.pricingOverridePath = v } }
                PathField(title: "claude executable", placeholder: "Found automatically", directory: false,
                          value: model.settings.claudeCliPath) { v in model.update { $0.claudeCliPath = v } }
            } header: {
                Text("Sources")
            } footer: {
                Detail("Transcripts are read from the Claude folder's projects directory. The pricing table is a JSON file of USD per 1M tokens per model prefix; costs are estimates. The claude executable is used for Personalized tips.")
            }

            Section {
                BudgetField(title: "5-hour budget", value: model.settings.fiveHourTokenBudget) { v in model.update { $0.fiveHourTokenBudget = v } }
                BudgetField(title: "Weekly budget", value: model.settings.weeklyTokenBudget) { v in model.update { $0.weeklyTokenBudget = v } }
            } header: {
                Text("Token budgets")
            } footer: {
                Detail("Only used when no real limit data is available (no live fetch and no Claude Code cache). 0 turns a budget off.")
            }

            Section {
                LabeledContent("Settings file") {
                    Button("Show in Finder") {
                        NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: AppSettings.defaultPath)])
                    }
                }
            } footer: {
                Detail(AppSettings.defaultPath).textSelection(.enabled)
            }
        }
        .formStyle(.grouped)
        .padding(.vertical, 8)
    }
}

/// A path setting: the current value (or what's used without one), Choose… and Reset.
struct PathField: View {
    var title: String
    var placeholder: String
    var directory: Bool
    var value: String?
    var onChange: (String?) -> Void

    var body: some View {
        LabeledContent(title) {
            HStack {
                Text(value ?? placeholder)
                    .foregroundStyle(value == nil ? .secondary : .primary)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .help(value ?? placeholder)
                Button("Choose…") { choose() }
                if value != nil {
                    Button("Reset") { onChange(nil) }
                }
            }
        }
    }

    private func choose() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = directory
        panel.canChooseFiles = !directory
        panel.allowsMultipleSelection = false
        panel.showsHiddenFiles = true
        if directory { panel.directoryURL = URL(fileURLWithPath: Paths.home) }
        if panel.runModal() == .OK, let url = panel.url { onChange(url.path) }
    }
}

struct BudgetField: View {
    var title: String
    var value: Int
    var onChange: (Int) -> Void
    @State private var text = ""

    var body: some View {
        LabeledContent(title) {
            HStack {
                TextField("0", text: $text)
                    .multilineTextAlignment(.trailing)
                    .frame(width: 140)
                    .onSubmit { commit() }
                Text("tokens").foregroundStyle(.secondary)
            }
        }
        .onAppear { text = value > 0 ? String(value) : "" }
        .onDisappear { commit() }
    }

    private func commit() {
        let digits = text.filter(\.isNumber)
        onChange(Int(digits) ?? 0)
    }
}

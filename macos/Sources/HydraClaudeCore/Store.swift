// Config store - the macOS counterpart of Store in HydraClaude.cs.
//
// Everything HydraClaude owns lives in ~/Library/Application Support/ClaudeProfiles, outside
// Claude.app, so a Claude auto-update (which replaces the whole bundle) never touches it.

import Foundation

public struct ProfileEntry: Codable, Equatable, Identifiable, Sendable {
    // Identity for the UI only; never written to disk, so the file stays hand-editable.
    public let id: UUID
    public var name: String
    // Empty dir means "launch with no --user-data-dir", i.e. the stock Claude instance.
    public var dir: String
    public var extraArgs: String
    public var lastLaunched: String

    public var isStock: Bool { dir.isEmpty }

    public init(name: String, dir: String = "", extraArgs: String = "", lastLaunched: String = "") {
        self.id = UUID()
        self.name = name
        self.dir = dir
        self.extraArgs = extraArgs
        self.lastLaunched = lastLaunched
    }

    enum CodingKeys: String, CodingKey { case name, dir, extraArgs, lastLaunched }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = UUID()
        name = try c.decode(String.self, forKey: .name)
        dir = try c.decodeIfPresent(String.self, forKey: .dir) ?? ""
        extraArgs = try c.decodeIfPresent(String.self, forKey: .extraArgs) ?? ""
        lastLaunched = try c.decodeIfPresent(String.self, forKey: .lastLaunched) ?? ""
    }
}

public struct HydraConfig: Codable, Equatable, Sendable {
    public var schema: Int
    // Overridable so a future bundle id change can be fixed from the UI, not a rebuild.
    public var bundleIdentifier: String
    // A specific Claude.app to launch instead of whatever Launch Services finds.
    public var appPathOverride: String
    // The "I'm still in the menu bar" hint is shown once, then never again.
    public var trayHintShown: Bool
    public var profiles: [ProfileEntry]

    public init(schema: Int = 1, bundleIdentifier: String = ClaudeApp.defaultBundleIdentifier,
                appPathOverride: String = "", trayHintShown: Bool = false,
                profiles: [ProfileEntry] = []) {
        self.schema = schema
        self.bundleIdentifier = bundleIdentifier
        self.appPathOverride = appPathOverride
        self.trayHintShown = trayHintShown
        self.profiles = profiles
    }

    enum CodingKeys: String, CodingKey {
        case schema, bundleIdentifier, appPathOverride, trayHintShown, profiles
    }

    // Every key is optional, so a hand-trimmed file still loads.
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        schema = try c.decodeIfPresent(Int.self, forKey: .schema) ?? 1
        bundleIdentifier = try c.decodeIfPresent(String.self, forKey: .bundleIdentifier) ?? ""
        appPathOverride = try c.decodeIfPresent(String.self, forKey: .appPathOverride) ?? ""
        trayHintShown = try c.decodeIfPresent(Bool.self, forKey: .trayHintShown) ?? false
        profiles = try c.decodeIfPresent([ProfileEntry].self, forKey: .profiles) ?? []
    }
}

public final class Store {
    public var config: HydraConfig
    public let root: URL

    public var configURL: URL { root.appendingPathComponent("hydraclaude.json") }

    public static var defaultRoot: URL {
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/ClaudeProfiles", isDirectory: true)
    }

    // Where the stock (no --user-data-dir) instance keeps its data. Confirmed from the command
    // line of a running Claude: its helpers carry --user-data-dir=~/Library/Application Support/Claude.
    public static var stockDir: String {
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/Claude", isDirectory: true).path
    }

    public init(root: URL, config: HydraConfig) {
        self.root = root
        self.config = config
    }

    public func defaultDir(for name: String) -> String {
        root.appendingPathComponent(name, isDirectory: true).path
    }

    // Names of profiles this process removed or renamed, so a merge with the file on disk does
    // not bring them back.
    private var forgotten = Set<String>()

    public func forget(_ name: String) { forgotten.insert(name.lowercased()) }

    static func read(_ url: URL) throws -> HydraConfig? {
        guard FileManager.default.fileExists(atPath: url.path) else { return nil }
        var cfg = try JSONDecoder().decode(HydraConfig.self, from: Data(contentsOf: url))
        // Launcher and the running scan use the path as stored, so a hand-typed ~ is expanded once here.
        for i in cfg.profiles.indices where cfg.profiles[i].dir.hasPrefix("~") {
            cfg.profiles[i].dir = (cfg.profiles[i].dir as NSString).expandingTildeInPath
        }
        return cfg
    }

    public static func load(root: URL = Store.defaultRoot) -> Store {
        let url = root.appendingPathComponent("hydraclaude.json")
        var config: HydraConfig?
        do {
            config = try read(url)
        } catch {
            // A corrupt config must never block a launch: keep the bad file for inspection (a
            // new copy each time, so a second failure cannot overwrite the first) and carry on
            // with a freshly seeded one.
            let stamp = ISO8601DateFormatter().string(from: Date()).replacingOccurrences(of: ":", with: "")
            try? FileManager.default.copyItem(at: url, to: url.appendingPathExtension("bad-\(stamp)"))
        }

        var cfg = config ?? seed(root: root)
        if cfg.bundleIdentifier.trimmingCharacters(in: .whitespaces).isEmpty {
            cfg.bundleIdentifier = ClaudeApp.defaultBundleIdentifier
        }
        cfg.schema = 1
        return Store(root: root, config: cfg)
    }

    // Another HydraClaude process (a desktop shortcut) may have saved since this one loaded.
    // Take in the profiles it added and the newest launch times, so neither side wipes the
    // other's changes.
    public static func merge(_ mine: inout HydraConfig, disk: HydraConfig?, forgotten: Set<String>) {
        guard let disk else { return }
        for d in disk.profiles where !d.name.isEmpty {
            if let i = mine.profiles.firstIndex(where: { $0.name.caseInsensitiveCompare(d.name) == .orderedSame }) {
                if d.lastLaunched > mine.profiles[i].lastLaunched { mine.profiles[i].lastLaunched = d.lastLaunched }
            } else if !forgotten.contains(d.name.lowercased()) {
                mine.profiles.append(d)
            }
        }
    }

    // First run: adopt whatever profile folders already exist, plus the stock instance.
    static func seed(root: URL) -> HydraConfig {
        var cfg = HydraConfig()
        cfg.profiles.append(ProfileEntry(name: "Default"))

        let fm = FileManager.default
        let children = (try? fm.contentsOfDirectory(at: root, includingPropertiesForKeys: [.isDirectoryKey])) ?? []
        for child in children.sorted(by: { $0.lastPathComponent < $1.lastPathComponent }) {
            let leaf = child.lastPathComponent
            if leaf.hasPrefix(".") { continue }
            guard (try? child.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) == true else { continue }
            // Built from root rather than child.path, which comes back as /private/var/... for
            // a root under /var: the stored path should read the way the user knows the folder.
            cfg.profiles.append(ProfileEntry(name: leaf, dir: root.appendingPathComponent(leaf).path))
        }
        return cfg
    }

    public func find(_ name: String) -> ProfileEntry? {
        config.profiles.first { $0.name.caseInsensitiveCompare(name) == .orderedSame }
    }

    public func index(of id: UUID) -> Int? {
        config.profiles.firstIndex { $0.id == id }
    }

    public func save() throws {
        // A file that cannot be read (corrupt, mid-write) is simply not merged.
        Store.merge(&config, disk: try? Store.read(configURL), forgotten: forgotten)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        let enc = JSONEncoder()
        // Sorted keys: JSONEncoder otherwise emits them in a different order on every save,
        // which makes a hand-edited file churn.
        enc.outputFormatting = [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        // .atomic writes a temp file and renames it over, so an interrupted save cannot
        // truncate the config.
        try enc.encode(config).write(to: configURL, options: .atomic)
    }
}

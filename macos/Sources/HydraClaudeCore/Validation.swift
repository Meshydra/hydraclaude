// The rules the profile sheet enforces - the macOS counterpart of ProfileDialog.Commit.

import Foundation

public enum ProfileValidation {
    public enum Problem: Equatable, CustomStringConvertible {
        case emptyName, badName, nameTaken(String), noFolder, folderTaken(String), unsafeFolder(String)

        public var description: String {
            switch self {
            case .emptyName: return "Give the profile a name."
            case .badName: return "A profile name cannot contain / or : or line breaks, or start with a full stop or a dash."
            case .nameTaken(let n): return "There is already a profile called \"\(n)\"."
            case .noFolder: return "Choose a data folder, or tick the stock data folder box."
            case .folderTaken(let n): return "That folder overlaps the folder of the \"\(n)\" profile. Two profiles cannot share one."
            case .unsafeFolder(let held): return "That folder holds other data (\(held)). Pick a folder of its own."
            }
        }
    }

    public static func check(name rawName: String, dir rawDir: String, useStock: Bool,
                             editing id: UUID?, in profiles: [ProfileEntry],
                             root: String = Store.defaultRoot.path) -> Problem? {
        if let problem = nameProblem(rawName) { return problem }
        let name = rawName.trimmingCharacters(in: .whitespaces)
        if let clash = profiles.first(where: { $0.id != id && $0.name.caseInsensitiveCompare(name) == .orderedSame }) {
            return .nameTaken(clash.name)
        }
        if useStock { return nil }
        let dir = rawDir.trimmingCharacters(in: .whitespaces)
        if dir.isEmpty { return .noFolder }
        return folderProblem(dir, excluding: id, in: profiles, root: root)
    }

    // A name becomes a folder under the root, a command-line argument and part of a shortcut
    // script, so it must be a plain folder name that cannot be read as an option.
    public static func nameProblem(_ rawName: String) -> Problem? {
        let name = rawName.trimmingCharacters(in: .whitespaces)
        if name.isEmpty { return .emptyName }
        if name.contains("/") || name.contains(":") || name.hasPrefix(".") || name.hasPrefix("-")
            || name.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) {
            return .badName
        }
        return nil
    }

    // A profile folder can later be moved to the Bin, so it must never be or contain the
    // profiles root, the stock Claude data, the home or Library folders, or another profile's
    // folder, and must not sit inside the stock Claude data.
    public static func folderProblem(_ dir: String, excluding id: UUID?, in profiles: [ProfileEntry],
                                     root: String = Store.defaultRoot.path) -> Problem? {
        let norm = Paths.normalize(dir)
        if norm.isEmpty || norm == "/" { return .unsafeFolder("/") }

        let home = FileManager.default.homeDirectoryForCurrentUser.path
        let guarded = [root, Store.stockDir, home,
                       (home as NSString).appendingPathComponent("Library"),
                       (home as NSString).appendingPathComponent("Library/Application Support")]
        for g in guarded where sameOrInside(Paths.normalize(g), norm) {
            return .unsafeFolder(g)
        }
        if sameOrInside(norm, Paths.normalize(Store.stockDir)) { return .unsafeFolder(Store.stockDir) }

        for p in profiles where p.id != id && !p.isStock {
            let other = Paths.normalize(p.dir)
            if sameOrInside(norm, other) || sameOrInside(other, norm) { return .folderTaken(p.name) }
        }
        return nil
    }

    // Both paths already normalised.
    static func sameOrInside(_ child: String, _ parent: String) -> Bool {
        child == parent || child.hasPrefix(parent + "/")
    }
}

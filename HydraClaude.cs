// HydraClaude - a profile manager for the Claude Desktop app on Windows.
//
// Claude Desktop ships as an MSIX package. Two consequences drive the whole design:
//
//   1. The exe under C:\Program Files\WindowsApps cannot be started directly (always
//      "Access is denied"), so the app has to be *activated* through its package identity
//      (AUMID). Activation is also the only way to pass --user-data-dir, which is what
//      actually separates one profile from another.
//   2. The package auto-updates, and every update changes the install path and the package
//      full name. Anything that pins a path rots. So nothing here lives inside the package:
//      profile data, this exe and its config all sit under %LOCALAPPDATA%\ClaudeProfiles,
//      and the AUMID is re-resolved from the package family at every launch rather than
//      baked in.
//
// Run with no arguments for the manager window; run as `HydraClaude.exe <ProfileName>` to
// launch one profile straight away (that is what the desktop shortcuts do).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Xml;

namespace HydraClaude
{
    // ---------------------------------------------------------------- config

    [DataContract]
    public class ProfileEntry
    {
        [DataMember(Name = "name", Order = 0)] public string Name;
        // Empty Dir means "launch with no --user-data-dir", i.e. the stock Claude instance.
        [DataMember(Name = "dir", Order = 1)] public string Dir;
        [DataMember(Name = "extraArgs", Order = 2)] public string ExtraArgs;
        [DataMember(Name = "lastLaunched", Order = 3)] public string LastLaunched;
        // Where links this profile opens go: "" (same as other links), "edge" or "chrome", and
        // the browser's own profile folder name ("Profile 4"). Never the profile's display
        // name or account: those can name a person.
        [DataMember(Name = "browser", Order = 4)] public string Browser;
        [DataMember(Name = "browserProfile", Order = 5)] public string BrowserProfile;

        public bool IsStock { get { return string.IsNullOrEmpty(Dir); } }

        // A folder under %LOCALAPPDATA% is saved in that form, so the config never holds the
        // Windows user name. Store.Save expands it again even if writing fails.
        [OnSerializing] void Shrink(StreamingContext c) { Dir = Paths.Shrink(Dir); }
        [OnSerialized] void Grow(StreamingContext c) { Dir = Paths.Expand(Dir); }
        [OnDeserialized] void Loaded(StreamingContext c) { Dir = Paths.Expand(Dir); }
    }

    public static class Paths
    {
        const string Token = "%LOCALAPPDATA%";

        public static string Shrink(string dir)
        {
            if (string.IsNullOrEmpty(dir) || Demo.On) return dir;
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData).TrimEnd('\\');
            if (string.Equals(dir, local, StringComparison.OrdinalIgnoreCase)) return Token;
            return dir.StartsWith(local + "\\", StringComparison.OrdinalIgnoreCase)
                ? Token + dir.Substring(local.Length) : dir;
        }

        public static string Expand(string dir)
        {
            return string.IsNullOrEmpty(dir) || !dir.StartsWith(Token, StringComparison.OrdinalIgnoreCase)
                ? dir : Environment.ExpandEnvironmentVariables(dir);
        }
    }

    [DataContract]
    public class HydraConfig
    {
        [DataMember(Name = "schema", Order = 0)] public int Schema;
        // Overridable so a future package rename can be fixed from the UI, not a rebuild.
        [DataMember(Name = "packageFamilyName", Order = 1)] public string PackageFamilyName;
        [DataMember(Name = "aumidOverride", Order = 2)] public string AumidOverride;
        // The "I'm still in the notification area" balloon is shown once, then never again.
        [DataMember(Name = "trayHintShown", Order = 3)] public bool TrayHintShown;
        [DataMember(Name = "profiles", Order = 4)] public List<ProfileEntry> Profiles;
        // The browser that handled web links before HydraClaude did (a ProgId such as
        // ChromeHTML), so links that do not come from a profile still reach it.
        [DataMember(Name = "passThroughProgId", Order = 5)] public string PassThroughProgId;
    }

    // HYDRACLAUDE_DEMO=1 shows four made-up profiles under a made-up user folder, saves nothing
    // and launches nothing: for README screenshots that must not show anyone's real profiles.
    // HYDRACLAUDE_DEMO=new also opens the New profile dialog.
    public static class Demo
    {
        static readonly string Mode = Environment.GetEnvironmentVariable("HYDRACLAUDE_DEMO");
        public static bool On { get { return !string.IsNullOrEmpty(Mode); } }
        public static bool OpenNew { get { return Mode == "new"; } }

        public const string Home = @"C:\Users\you";

        public static HydraConfig Config()
        {
            Func<string, string, double, ProfileEntry> p = (name, dir, hoursAgo) => new ProfileEntry
            {
                Name = name, Dir = dir, ExtraArgs = "",
                LastLaunched = hoursAgo < 0 ? "" : DateTime.Now.AddHours(-hoursAgo).ToUniversalTime()
                    .ToString("o", CultureInfo.InvariantCulture),
            };
            return new HydraConfig
            {
                Schema = 1,
                PackageFamilyName = Packaging.DefaultFamily,
                AumidOverride = "",
                TrayHintShown = true,
                Profiles = new List<ProfileEntry>
                {
                    p("Default", "", 0.5),
                    p("Work", Path.Combine(Store.Root, "Work"), 1),
                    p("Personal", Path.Combine(Store.Root, "Personal"), 30),
                    p("Side project", Path.Combine(Store.Root, "Side project"), -1),
                },
            };
        }

        public static HashSet<string> Running()
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                RunningScan.Normalize(Store.StockDir),
                RunningScan.Normalize(Path.Combine(Store.Root, "Work")),
            };
        }
    }

    public class Store
    {
        public HydraConfig Config;

        public static string Root
        {
            get
            {
                return Demo.On ? Demo.Home + @"\AppData\Local\ClaudeProfiles" : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ClaudeProfiles");
            }
        }

        public static string ConfigPath { get { return Path.Combine(Root, "hydraclaude.json"); } }

        // Where the stock (no --user-data-dir) instance keeps its data, as its child processes
        // show it. Claude 19.x uses %LOCALAPPDATA%\Claude-Data\<family>; older builds used
        // %APPDATA%\Claude. Only shown and opened: which window is the stock one is decided by
        // RunningScan.Owns, which does not depend on this path.
        public static string StockDir
        {
            get
            {
                if (Demo.On) return Demo.Home + @"\AppData\Roaming\Claude";
                var current = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Claude-Data", Packaging.DefaultFamily.ToLowerInvariant());
                return Directory.Exists(current) ? current : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude");
            }
        }

        public static string DefaultDirFor(string name) { return Path.Combine(Root, name); }

        // Names of profiles this process removed or renamed, so a merge with the file on disk
        // does not bring them back.
        readonly HashSet<string> _forgotten = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public void Forget(string name) { if (!string.IsNullOrEmpty(name)) _forgotten.Add(name); }

        // Null when there is no config yet. A file that is only locked for a moment (another
        // HydraClaude saving it) is retried, and one that stays locked throws, so it is never
        // mistaken for a corrupt file and seeded over.
        static HydraConfig Read()
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (!File.Exists(ConfigPath)) return null;
                    using (var fs = File.OpenRead(ConfigPath))
                        return (HydraConfig)new DataContractJsonSerializer(typeof(HydraConfig)).ReadObject(fs);
                }
                catch (IOException)
                {
                    if (attempt == 5) throw;
                    Thread.Sleep(150);
                }
            }
        }

        public static Store Load()
        {
            var store = new Store();
            if (Demo.On) { store.Config = Demo.Config(); return store; }
            try { store.Config = Read(); }
            catch (IOException) { throw; }
            catch
            {
                // A corrupt config must never block a launch: keep the bad file for inspection
                // (a new copy each time, so a second failure cannot overwrite the first) and
                // carry on with a freshly seeded one.
                try { File.Copy(ConfigPath, ConfigPath + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), true); }
                catch { }
                store.Config = null;
            }

            if (store.Config == null) store.Config = Seed();
            if (store.Config.Profiles == null) store.Config.Profiles = new List<ProfileEntry>();
            store.Config.Profiles.RemoveAll(p => p == null || string.IsNullOrEmpty(p.Name));
            // The stock entry is always there (README), so bring it back if it went missing.
            if (!store.Config.Profiles.Any(p => p.IsStock))
                store.Config.Profiles.Insert(0, new ProfileEntry
                {
                    Name = store.Find("Default") == null ? "Default" : "Default (stock)",
                    Dir = "", ExtraArgs = "", LastLaunched = "",
                });
            if (string.IsNullOrEmpty(store.Config.PackageFamilyName))
                store.Config.PackageFamilyName = Packaging.DefaultFamily;
            store.Config.Schema = 1;
            return store;
        }

        // First run: adopt whatever profile folders already exist, plus the stock instance.
        static HydraConfig Seed()
        {
            var cfg = new HydraConfig
            {
                Schema = 1,
                PackageFamilyName = Packaging.DefaultFamily,
                AumidOverride = "",
                Profiles = new List<ProfileEntry>()
            };

            cfg.Profiles.Add(new ProfileEntry { Name = "Default", Dir = "", ExtraArgs = "", LastLaunched = "" });

            try
            {
                foreach (var dir in Directory.GetDirectories(Root).OrderBy(d => d))
                {
                    var leaf = Path.GetFileName(dir);
                    if (leaf.StartsWith(".")) continue;
                    cfg.Profiles.Add(new ProfileEntry { Name = leaf, Dir = dir, ExtraArgs = "", LastLaunched = "" });
                }
            }
            catch { }

            return cfg;
        }

        public ProfileEntry Find(string name)
        {
            return Config.Profiles.FirstOrDefault(
                p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        // Another HydraClaude process (a desktop shortcut) may have saved since this one loaded.
        // Take in the profiles it added and the newest launch times, so neither side wipes the
        // other's changes.
        // shortcut: a profile removed here and re-created by a shortcut while this manager stays
        // open is dropped again at the next save; fine for one person, revisit if it bites.
        public static void Merge(HydraConfig mine, HydraConfig disk, ICollection<string> forgotten)
        {
            if (disk == null || disk.Profiles == null) return;
            foreach (var d in disk.Profiles)
            {
                if (d == null || string.IsNullOrEmpty(d.Name)) continue;
                var m = mine.Profiles.FirstOrDefault(
                    p => string.Equals(p.Name, d.Name, StringComparison.OrdinalIgnoreCase));
                if (m == null)
                {
                    if (!forgotten.Contains(d.Name)) mine.Profiles.Add(d);
                }
                else if (string.CompareOrdinal(d.LastLaunched ?? "", m.LastLaunched ?? "") > 0)
                    m.LastLaunched = d.LastLaunched;
            }
        }

        // Pull in what other HydraClaude processes saved. A file that cannot be read is skipped.
        public void Refresh()
        {
            if (Demo.On) return;
            try { Merge(Config, Read(), _forgotten); }
            catch { }
        }

        // Null when the name is usable. A name becomes a folder under Root and a command-line
        // argument, so it must be a plain folder name that cannot be read as a switch.
        public static string CheckName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "Give the profile a name.";
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return "A profile name cannot contain \\ / : * ? \" < > |";
            if (name.StartsWith("-")) return "A profile name cannot start with a dash.";
            if (name.EndsWith(".")) return "A profile name cannot end with a dot.";
            return null;
        }

        // Null when the folder is safe to give a profile. A profile folder can later be sent to
        // the Recycle Bin, so it must never be or contain the profiles root, the stock Claude
        // data, the user's own folders, a whole drive, or another profile's folder.
        public static string CheckDir(string dir, ProfileEntry self, IEnumerable<ProfileEntry> all)
        {
            string full;
            try { full = RunningScan.Normalize(Path.GetFullPath(dir)); }
            catch { return "\"" + dir + "\" is not a valid folder path."; }

            var drive = Path.GetPathRoot(full) ?? "";
            if (full.Length == 0
                || string.Equals(full, drive.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return "A whole drive cannot be a profile folder.";

            var guarded = new[]
            {
                Root, StockDir,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            };
            foreach (var g in guarded)
                if (SameOrInside(RunningScan.Normalize(g), full))
                    return "\"" + full + "\" holds other data (" + g + "). Pick a folder of its own.";
            if (SameOrInside(full, RunningScan.Normalize(StockDir)))
                return "That folder is inside the stock Claude data folder.";

            foreach (var x in all)
            {
                if (x == self || x.IsStock) continue;
                var other = RunningScan.Normalize(x.Dir);
                if (SameOrInside(full, other) || SameOrInside(other, full))
                    return "That folder overlaps the folder of the \"" + x.Name
                         + "\" profile. Two profiles cannot share one.";
            }
            return null;
        }

        // Both paths already normalised: full, no trailing backslash.
        static bool SameOrInside(string child, string parent)
        {
            return string.Equals(child, parent, StringComparison.OrdinalIgnoreCase)
                || child.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);
        }

        public void Save()
        {
            if (Demo.On) return;
            Refresh();
            Directory.CreateDirectory(Root);
            // One temp file per process: two HydraClaude processes saving at once must not
            // write into the same file.
            var tmp = ConfigPath + "." + System.Diagnostics.Process.GetCurrentProcess().Id + ".tmp";
            try
            {
                using (var fs = File.Create(tmp))
                using (var w = JsonReaderWriterFactory.CreateJsonWriter(fs, Encoding.UTF8, false, true, "  "))
                {
                    var ser = new DataContractJsonSerializer(typeof(HydraConfig));
                    ser.WriteObject(w, Config);
                    w.Flush();
                }
            }
            finally
            {
                foreach (var p in Config.Profiles) p.Dir = Paths.Expand(p.Dir);
            }
            // Replace rather than overwrite, so an interrupted save cannot truncate the config.
            if (File.Exists(ConfigPath)) File.Replace(tmp, ConfigPath, null);
            else File.Move(tmp, ConfigPath);
        }
    }

    // ------------------------------------------------------------- packaging

    public class PackageInfo
    {
        public string Aumid;
        public string FullName;
        public string Version;
        public string Family;
        public string Source;   // "package" | "override" | "fallback"
        public string Error;

        public bool Resolved { get { return Source == "package" || Source == "override"; } }
    }

    // Resolves the AUMID from the installed package instead of hard-coding it, so an
    // auto-update (new version, new package full name) cannot break the launcher.
    public static class Packaging
    {
        public const string DefaultFamily = "Claude_pzs8sxrjxfjjc";
        public const string FallbackAumid = "Claude_pzs8sxrjxfjjc!Claude";
        const string PreferredAppId = "Claude";     // the package also ships SshAskpass / SshProxy
        const int ERROR_INSUFFICIENT_BUFFER = 122;
        const uint PACKAGE_FILTER_HEAD_DIRECT = 0x30;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern int FindPackagesByPackageFamily(string packageFamilyName, uint packageFilters,
            ref uint count, IntPtr packageFullNames, ref uint bufferLength, IntPtr buffer,
            IntPtr packageProperties);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern int OpenPackageInfoByFullName(string packageFullName, uint reserved,
            out IntPtr packageInfoReference);

        [DllImport("kernel32.dll")]
        static extern int GetPackageApplicationIds(IntPtr packageInfoReference, ref uint bufferLength,
            IntPtr buffer, out uint count);

        [DllImport("kernel32.dll")]
        static extern int ClosePackageInfo(IntPtr packageInfoReference);

        public static string[] FindFullNames(string family)
        {
            uint count = 0, bufLen = 0;
            int rc = FindPackagesByPackageFamily(family, PACKAGE_FILTER_HEAD_DIRECT,
                ref count, IntPtr.Zero, ref bufLen, IntPtr.Zero, IntPtr.Zero);
            if (rc != ERROR_INSUFFICIENT_BUFFER || count == 0) return new string[0];

            IntPtr names = Marshal.AllocHGlobal((int)count * IntPtr.Size);
            IntPtr buffer = Marshal.AllocHGlobal((int)bufLen * 2);
            IntPtr props = Marshal.AllocHGlobal((int)count * 4);
            try
            {
                rc = FindPackagesByPackageFamily(family, PACKAGE_FILTER_HEAD_DIRECT,
                    ref count, names, ref bufLen, buffer, props);
                if (rc != 0) return new string[0];

                var result = new string[count];
                for (int i = 0; i < count; i++)
                    result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(names, i * IntPtr.Size));
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(names);
                Marshal.FreeHGlobal(buffer);
                Marshal.FreeHGlobal(props);
            }
        }

        public static string[] GetAppIds(string packageFullName)
        {
            IntPtr info;
            if (OpenPackageInfoByFullName(packageFullName, 0, out info) != 0) return new string[0];
            try
            {
                uint len = 0, count = 0;
                int rc = GetPackageApplicationIds(info, ref len, IntPtr.Zero, out count);
                if (rc != ERROR_INSUFFICIENT_BUFFER || count == 0) return new string[0];

                IntPtr buf = Marshal.AllocHGlobal((int)len);
                try
                {
                    rc = GetPackageApplicationIds(info, ref len, buf, out count);
                    if (rc != 0) return new string[0];

                    var ids = new string[count];
                    for (int i = 0; i < count; i++)
                        ids[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buf, i * IntPtr.Size));
                    return ids;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { ClosePackageInfo(info); }
        }

        // Package full names look like Claude_2.2553.1.0_x64__pzs8sxrjxfjjc.
        static Version VersionOf(string fullName)
        {
            try
            {
                var parts = fullName.Split('_');
                Version v;
                if (parts.Length > 1 && Version.TryParse(parts[1], out v)) return v;
            }
            catch { }
            return new Version(0, 0);
        }

        static string Qualify(string family, string id)
        {
            return id != null && id.Contains("!") ? id : family + "!" + id;
        }

        static string AppIdOf(string aumid)
        {
            int bang = aumid.IndexOf('!');
            return bang < 0 ? aumid : aumid.Substring(bang + 1);
        }

        public static PackageInfo Resolve(HydraConfig cfg)
        {
            string family = string.IsNullOrEmpty(cfg.PackageFamilyName)
                ? DefaultFamily : cfg.PackageFamilyName.Trim();

            var info = new PackageInfo { Family = family };

            string[] fullNames;
            try { fullNames = FindFullNames(family); }
            catch (Exception ex) { fullNames = new string[0]; info.Error = ex.Message; }

            if (fullNames.Length > 0)
            {
                var best = fullNames.OrderByDescending(VersionOf).First();
                info.FullName = best;
                info.Version = VersionOf(best).ToString();

                // GetPackageApplicationIds already hands back complete AUMIDs
                // ("Claude_pzs8sxrjxfjjc!Claude"), so these must not be prefixed again.
                var ids = GetAppIds(best).Select(i => Qualify(family, i)).ToArray();
                string aumid = ids.FirstOrDefault(
                    i => string.Equals(AppIdOf(i), PreferredAppId, StringComparison.OrdinalIgnoreCase));
                if (aumid == null && ids.Length > 0) aumid = ids[0];
                if (aumid != null)
                {
                    info.Aumid = aumid;
                    info.Source = "package";
                }
                else info.Error = "Package found but it declares no applications.";
            }
            else if (info.Error == null)
            {
                info.Error = "No installed package matches the family name \"" + family + "\".";
            }

            // An explicit override always wins - it is the escape hatch when detection is wrong.
            if (!string.IsNullOrEmpty(cfg.AumidOverride) && cfg.AumidOverride.Trim().Length > 0)
            {
                info.Aumid = cfg.AumidOverride.Trim();
                info.Source = "override";
            }
            else if (info.Aumid == null)
            {
                info.Aumid = FallbackAumid;
                info.Source = "fallback";
            }

            return info;
        }
    }

    // ------------------------------------------------------------- launching

    public static class Launcher
    {
        [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IApplicationActivationManager
        {
            [PreserveSig]
            int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
                                    [MarshalAs(UnmanagedType.LPWStr)] string arguments,
                                    int options, out uint processId);
        }

        [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
        class ApplicationActivationManager { }

        // url = a claude:// link to hand over, passed the way the package's own protocol
        // registration does (`-- "%1"`), so the profile's running window picks it up.
        public static string BuildArgs(ProfileEntry p, string url = null)
        {
            var sb = new StringBuilder();
            if (!p.IsStock) sb.Append("--user-data-dir=\"").Append(p.Dir.TrimEnd('\\')).Append("\"");
            if (!string.IsNullOrEmpty(p.ExtraArgs))
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(p.ExtraArgs.Trim());
            }
            if (!string.IsNullOrEmpty(url))
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append("-- \"").Append(url.Replace("\"", "%22")).Append('"');
            }
            return sb.ToString();
        }

        // Returns null on success, or a human-readable error.
        public static string Launch(ProfileEntry p, PackageInfo pkg, string url = null)
        {
            if (Demo.On) return null;
            try
            {
                // Started from inside Claude's package (a link clicked in Claude), a new folder
                // would land in the package cache; a missing folder is left to Claude instead.
                if (!p.IsStock && !Cli.InsidePackage()) Directory.CreateDirectory(p.Dir);

                var mgr = (IApplicationActivationManager)new ApplicationActivationManager();
                uint pid;
                int hr = mgr.ActivateApplication(pkg.Aumid, BuildArgs(p, url), 0, out pid);
                if (hr != 0) Marshal.ThrowExceptionForHR(hr);

                p.LastLaunched = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                return null;
            }
            catch (Exception ex)
            {
                var sb = new StringBuilder();
                sb.AppendLine("Could not start the \"" + p.Name + "\" profile.");
                sb.AppendLine();
                sb.AppendLine("AUMID:   " + pkg.Aumid + "  (" + pkg.Source + ")");
                if (!string.IsNullOrEmpty(pkg.FullName)) sb.AppendLine("Package: " + pkg.FullName);
                sb.AppendLine("Args:    " + BuildArgs(p, url));
                sb.AppendLine();
                sb.AppendLine(ex.Message);
                if (pkg.Source == "fallback")
                {
                    sb.AppendLine();
                    sb.AppendLine("The package could not be detected, so a built-in AUMID was used. Run");
                    sb.AppendLine("    Get-StartApps | ? Name -like \"*laude*\"");
                    sb.AppendLine("in PowerShell and paste the AppID into Settings.");
                }
                return sb.ToString();
            }
        }
    }

    // ------------------------------------------------------- claude:// links

    // Signing in with SSO ends on a claude:// link. The package's handler starts Claude.exe with
    // no --user-data-dir, so Electron's single-instance lock hands the link to the stock window
    // and a profile waiting for its sign-in never gets it. HydraClaude registers as a second
    // claude:// handler (picked once in Settings > Default apps) and forwards each link to
    // the profile that is open. The old HKCU\Software\Classes\claude key is ignored by
    // Windows (tested 2026-12-21): the package registration wins unless the user picks another.
    public static class Links
    {
        public const string ProgId = "HydraClaude.Url";
        public const string WebProgId = "HydraClaude.Web";
        const int SHCNE_ASSOCCHANGED = 0x08000000;

        [DllImport("shell32.dll")]
        static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
        // Registered the way a per-user browser (Chrome) is, so Settings > Default apps offers
        // HydraClaude for HTTP and HTTPS.
        const string AppKey = @"Software\Clients\StartMenuInternet\HydraClaude";
        const string CapKey = AppKey + @"\Capabilities";
        const string OldCapRoot = @"Software\HydraClaude";     // before 2026-12-21

        // Idempotent. Per user (HKCU, no elevation) unless HydraClaude is installed for all users
        // (--install-machine), when the machine-wide entries are used and any per-user copy is
        // removed so Settings sees one HydraClaude. Web links (http/https) are offered per user
        // only while some profile has a browser set. Returns true when the config changed.
        public static bool Register(HydraConfig cfg, string exePath)
        {
            if (Demo.On) return false;
            if (MachineInstalled() || MsiInstalled())
            {
                DeleteKeys(Microsoft.Win32.Registry.CurrentUser);
                try { File.Delete(Shortcuts.StartMenuPath(false)); } catch { }
            }
            else
            {
                try { WriteKeys(Microsoft.Win32.Registry.CurrentUser, exePath,
                                cfg.Profiles.Any(p => !string.IsNullOrEmpty(p.Browser))); }
                catch { }
                try { Shortcuts.EnsureStartMenu(exePath, false); } catch { }
            }
            // Without this Settings > Default apps keeps its old list and never offers HydraClaude.
            try { SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero); } catch { }

            var current = CurrentWebHandler();
            if (string.IsNullOrEmpty(current) || current == WebProgId || current == cfg.PassThroughProgId) return false;
            cfg.PassThroughProgId = current;
            return true;
        }

        // Written by the MSI: Installed=1 always, LinkHandling=1 only with its optional "Link
        // handling" feature. Installed by the MSI without it, HydraClaude registers nothing at all,
        // not even per user. IT can deploy that with: msiexec /i HydraClaude.msi ADDLOCAL=Main
        const string MsiKey = @"Software\Meshydra\HydraClaude";

        static object MsiValue(string name)
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(MsiKey))
                    return k == null ? null : k.GetValue(name);
            }
            catch { return null; }
        }

        public static bool MsiInstalled() { return Equals(MsiValue("Installed"), 1); }

        public static bool LinkHandlingOff() { return MsiInstalled() && !Equals(MsiValue("LinkHandling"), 1); }

        public static bool MachineInstalled()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"Software\RegisteredApplications"))
                    return k != null && k.GetValue("HydraClaude") != null;
            }
            catch { return false; }
        }

        // The same entries under HKCU or HKLM: both hives use the same paths below Software.
        static void WriteKeys(Microsoft.Win32.RegistryKey hive, string exePath, bool web)
        {
            using (var k = hive.CreateSubKey(@"Software\Classes\" + ProgId))
            {
                k.SetValue("", "Claude link (HydraClaude)");
                NameApp(k, exePath);
                using (var i = k.CreateSubKey("DefaultIcon")) i.SetValue("", "\"" + exePath + "\",0");
                using (var c = k.CreateSubKey(@"shell\open\command"))
                    c.SetValue("", "\"" + exePath + "\" --open-url \"%1\"");
            }
            using (var k = hive.CreateSubKey(@"Software\Classes\" + WebProgId))
            {
                k.SetValue("", "Web link (HydraClaude)");
                NameApp(k, exePath);
                using (var i = k.CreateSubKey("DefaultIcon")) i.SetValue("", "\"" + exePath + "\",0");
                using (var c = k.CreateSubKey(@"shell\open\command"))
                    c.SetValue("", "\"" + exePath + "\" --open-web \"%1\"");
            }
            // Settings > Default apps hides a handler that Windows can only call "HydraClaude.exe".
            using (var k = hive.CreateSubKey(@"Software\Classes\Applications\HydraClaude.exe"))
                k.SetValue("FriendlyAppName", "HydraClaude");
            using (var k = hive.CreateSubKey(AppKey))
            {
                k.SetValue("", "HydraClaude");
                using (var i = k.CreateSubKey("DefaultIcon")) i.SetValue("", "\"" + exePath + "\",0");
                using (var c = k.CreateSubKey(@"shell\open\command")) c.SetValue("", "\"" + exePath + "\"");
            }
            try { hive.DeleteSubKeyTree(OldCapRoot, false); } catch { }
            using (var k = hive.CreateSubKey(CapKey))
            {
                k.SetValue("ApplicationName", "HydraClaude");
                k.SetValue("ApplicationIcon", "\"" + exePath + "\",0");
                k.SetValue("ApplicationDescription",
                    "Opens claude:// links (SSO sign-in) in the right Claude profile, and links from each profile in its own browser");
                using (var sm = k.CreateSubKey("Startmenu")) sm.SetValue("StartMenuInternet", "HydraClaude");
                using (var u = k.CreateSubKey("URLAssociations"))
                {
                    u.SetValue("claude", ProgId);
                    foreach (var scheme in new[] { "http", "https" })
                        if (web) u.SetValue(scheme, WebProgId);
                        else u.DeleteValue(scheme, false);
                }
            }
            using (var k = hive.CreateSubKey(@"Software\RegisteredApplications"))
                k.SetValue("HydraClaude", CapKey);
        }

        static void DeleteKeys(Microsoft.Win32.RegistryKey hive)
        {
            foreach (var key in new[] { @"Software\Classes\" + ProgId, @"Software\Classes\" + WebProgId,
                                        @"Software\Classes\Applications\HydraClaude.exe", AppKey, OldCapRoot })
                try { hive.DeleteSubKeyTree(key, false); } catch { }
            try
            {
                using (var k = hive.OpenSubKey(@"Software\RegisteredApplications", true))
                    if (k != null) k.DeleteValue("HydraClaude", false);
            }
            catch { }
        }

        public static string MachineDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "HydraClaude"); }
        }

        static readonly string[] Payload = { "HydraClaude.exe", "hydra.ico", "hydra-tray-light.ico", "hydra-tray-dark.ico" };

        // `HydraClaude.exe --install-machine` (run as administrator): copies this exe and its icons
        // to Program Files\HydraClaude and registers that copy for every user, the way Chrome and
        // Edge register, so Settings > Default apps can offer it. Run it again to update the copy.
        // Returns null on success, or what went wrong.
        public static string InstallMachine(string exePath)
        {
            try
            {
                var from = Path.GetDirectoryName(exePath);
                var dest = MachineDir;
                Directory.CreateDirectory(dest);
                if (!string.Equals(RunningScan.Normalize(from), RunningScan.Normalize(dest), StringComparison.OrdinalIgnoreCase))
                    foreach (var f in Payload)
                        if (File.Exists(Path.Combine(from, f))) File.Copy(Path.Combine(from, f), Path.Combine(dest, f), true);
                var exe = Path.Combine(dest, "HydraClaude.exe");
                WriteKeys(Microsoft.Win32.Registry.LocalMachine, exe, true);
                Shortcuts.EnsureStartMenu(exe, true);
                DeleteKeys(Microsoft.Win32.Registry.CurrentUser);
                try { File.Delete(Shortcuts.StartMenuPath(false)); } catch { }
                SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        // `HydraClaude.exe --uninstall-machine` (run as administrator). Profiles and the per-user
        // config are left alone; the next start of a per-user copy registers it for that user again.
        public static string UninstallMachine()
        {
            try
            {
                DeleteKeys(Microsoft.Win32.Registry.LocalMachine);
                try { File.Delete(Shortcuts.StartMenuPath(true)); } catch { }
                foreach (var f in Payload)
                    try { File.Delete(Path.Combine(MachineDir, f)); } catch { }
                try { Directory.Delete(MachineDir); } catch { }   // only if empty
                SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        public static bool IsAdmin()
        {
            try
            {
                return new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        static void NameApp(Microsoft.Win32.RegistryKey progId, string exePath)
        {
            using (var a = progId.CreateSubKey("Application"))
            {
                a.SetValue("ApplicationName", "HydraClaude");
                a.SetValue("ApplicationIcon", "\"" + exePath + "\",0");
                a.SetValue("ApplicationCompany", "Meshydra");
            }
        }

        // The ProgId Windows sends https links to right now.
        public static string CurrentWebHandler() { return CurrentHandler("https"); }

        // Null when the user never picked one: Windows then uses Claude's own package handler.
        public static string CurrentHandler(string scheme)
        {
            foreach (var leaf in new[] { "UserChoiceLatest", "UserChoice" })
                try
                {
                    using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\" + scheme + "\\" + leaf))
                    {
                        var id = k == null ? null : k.GetValue("ProgId") as string;
                        if (!string.IsNullOrEmpty(id)) return id;
                    }
                }
                catch { }
            return null;
        }

        // True while sign-in links still go to Claude's own handler although a profile needs them.
        // Windows 11 (seen 2026-12-21) only offers the Claude package itself for claude:// in
        // Default apps, so the way round it is Paste sign-in link in the manager.
        public static bool SignInNeedsSetup(HydraConfig cfg)
        {
            return !Demo.On && cfg.Profiles.Any(p => !p.IsStock) && CurrentHandler("claude") != ProgId;
            // (with link handling left out of the MSI this stays true, and Paste sign-in link is the way)
        }

        public static void OpenDefaultApps()
        {
            try { System.Diagnostics.Process.Start("ms-settings:defaultapps?registeredAppUser=HydraClaude"); }
            catch { }
        }

        // `HydraClaude.exe --unregister`: takes back everything Register wrote. Windows then
        // sends claude:// to Claude again and asks once which browser to use.
        public static void Unregister()
        {
            DeleteKeys(Microsoft.Win32.Registry.CurrentUser);
            try { File.Delete(Shortcuts.StartMenuPath(false)); } catch { }
        }

        // The profile whose Claude window has this process in it (a web link's caller), or null.
        public static ProfileEntry SourceProfile(List<ProfileEntry> profiles, List<RunningScan.Window> windows, int pid)
        {
            var w = windows.FirstOrDefault(x => x.Pids.Contains(pid));
            return w == null ? null : profiles.FirstOrDefault(p => RunningScan.Owns(p, w.Dir, profiles));
        }

        // Profiles with a window open, most recently launched first. None open = the stock
        // instance, which is what the link would have reached anyway.
        public static List<ProfileEntry> Targets(List<ProfileEntry> profiles, HashSet<string> runningDirs)
        {
            var open = profiles.Where(p => runningDirs.Any(d => RunningScan.Owns(p, d, profiles)))
                .OrderByDescending(p => p.LastLaunched ?? "", StringComparer.Ordinal).ToList();
            if (open.Count == 0) open.AddRange(profiles.Where(p => p.IsStock).Take(1));
            return open;
        }
    }

    // ------------------------------------------------- which profiles are up

    // Which profiles currently have a window open.
    //
    // The main process is no help: when Claude is started from the Start menu its command line
    // carries no --user-data-dir at all. Every *child* process (renderer, gpu, utility) is
    // spawned with the path Electron resolved, including the stock instance, which shows up as
    // %APPDATA%\Claude. So only command lines that actually carry the flag are counted.
    public static class RunningScan
    {
        // The WMI query has to reach into every process's PEB to read a command line: measured
        // at ~40ms against ~2.7ms for a plain process count. The count only moves when a window
        // opens or closes, so it gates the expensive query and an idle tick stays ~15x cheaper.
        public static int ProcessCount()
        {
            var procs = System.Diagnostics.Process.GetProcessesByName("claude");
            try { return procs.Length; }
            finally { foreach (var p in procs) p.Dispose(); }
        }

        public class Proc { public int Pid, Parent; public string Dir; }

        // One open Claude window: its main process (the topmost claude.exe), the data folder its
        // processes carry and every claude.exe under it.
        public class Window { public int Main; public string Dir; public List<int> Pids = new List<int>(); }

        public static List<Proc> List()
        {
            var procs = new List<Proc>();
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT ProcessId, ParentProcessId, CommandLine FROM Win32_Process WHERE Name = 'claude.exe'"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject mo in results)
                    {
                        var cmd = mo["CommandLine"] as string;
                        procs.Add(new Proc
                        {
                            Pid = (int)(uint)mo["ProcessId"],
                            Parent = (int)(uint)mo["ParentProcessId"],
                            Dir = cmd == null ? null : ExtractDataDir(cmd),
                        });
                    }
                }
            }
            catch { }
            return procs;
        }

        // A tree with no data folder anywhere is not a Claude Desktop window: the Claude Code
        // CLI is also called claude.exe.
        public static List<Window> Windows(List<Proc> procs)
        {
            var byPid = new Dictionary<int, Proc>();
            foreach (var p in procs) byPid[p.Pid] = p;
            var wins = new Dictionary<int, Window>();
            foreach (var p in procs)
            {
                var top = p;
                for (int i = 0; i < 32 && top.Parent != top.Pid && byPid.ContainsKey(top.Parent); i++)
                    top = byPid[top.Parent];
                Window w;
                if (!wins.TryGetValue(top.Pid, out w)) wins[top.Pid] = w = new Window { Main = top.Pid };
                w.Pids.Add(p.Pid);
                if (w.Dir == null && p.Dir != null) w.Dir = Normalize(p.Dir);
            }
            return wins.Values.Where(w => w.Dir != null).ToList();
        }

        public static HashSet<string> Scan()
        {
            return new HashSet<string>(Windows(List()).Select(w => w.Dir), StringComparer.OrdinalIgnoreCase);
        }

        // The stock entry owns every open data folder no other profile claims. Claude has moved
        // the stock folder before (%APPDATA%\Claude to %LOCALAPPDATA%\Claude-Data\...), so this
        // must not depend on that path.
        public static bool Owns(ProfileEntry p, string dir, IEnumerable<ProfileEntry> all)
        {
            if (string.IsNullOrEmpty(dir)) return false;
            if (!p.IsStock) return string.Equals(Normalize(p.Dir), dir, StringComparison.OrdinalIgnoreCase);
            return !all.Any(x => !x.IsStock && string.Equals(Normalize(x.Dir), dir, StringComparison.OrdinalIgnoreCase));
        }

        // Stops every Claude window of this profile, main process first. Returns how many
        // windows it stopped.
        public static int Close(ProfileEntry p, List<ProfileEntry> all)
        {
            if (Demo.On) return 0;
            int closed = 0;
            foreach (var w in Windows(List()).Where(x => Owns(p, x.Dir, all)))
            {
                foreach (var pid in new[] { w.Main }.Concat(w.Pids.Where(x => x != w.Main)))
                    try
                    {
                        using (var proc = System.Diagnostics.Process.GetProcessById(pid))
                            if (string.Equals(proc.ProcessName, "claude", StringComparison.OrdinalIgnoreCase))
                                proc.Kill();   // a reused pid is never a claude.exe of someone else's
                    }
                    catch { }      // already gone with its parent
                closed++;
            }
            return closed;
        }

        public static int ParentOf(int pid)
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT ParentProcessId FROM Win32_Process WHERE ProcessId = " + pid))
                using (var results = searcher.Get())
                    foreach (ManagementObject mo in results) return (int)(uint)mo["ParentProcessId"];
            }
            catch { }
            return 0;
        }

        // Returns null when the command line says nothing about the data directory.
        static string ExtractDataDir(string commandLine)
        {
            const string flag = "--user-data-dir=";
            int i = commandLine.IndexOf(flag, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;

            int start = i + flag.Length;
            if (start >= commandLine.Length) return null;
            if (commandLine[start] == '"')
            {
                int end = commandLine.IndexOf('"', start + 1);
                return end < 0 ? commandLine.Substring(start + 1)
                               : commandLine.Substring(start + 1, end - start - 1);
            }
            int space = commandLine.IndexOf(' ', start);
            return space < 0 ? commandLine.Substring(start)
                             : commandLine.Substring(start, space - start);
        }

        public static string Normalize(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return "";
            try { return Path.GetFullPath(dir).TrimEnd('\\'); }
            catch { return dir.TrimEnd('\\'); }
        }
    }

    // Holds the last known answer and only pays for a full scan when the process count moved.
    public class RunningTracker
    {
        int _count = -1;
        public HashSet<string> Dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Returns true when Dirs changed. Safe to call from a background thread.
        public bool Refresh(bool force)
        {
            if (Demo.On)
            {
                if (Dirs.Count > 0) return false;
                Dirs = Demo.Running();
                return true;
            }
            int now;
            try { now = RunningScan.ProcessCount(); }
            catch { return false; }

            if (!force && now == _count) return false;
            _count = now;

            var found = now == 0
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : RunningScan.Scan();
            if (found.SetEquals(Dirs)) return false;

            Dirs = found;
            return true;
        }

        public bool IsRunning(ProfileEntry p, List<ProfileEntry> all)
        {
            return Dirs.Any(d => RunningScan.Owns(p, d, all));
        }
    }

    // Icons sit next to the exe so the build can drop in new artwork without a recompile.
    public static class Assets
    {
        public static string Dir
        {
            get { return Path.GetDirectoryName(Application.ExecutablePath); }
        }

        public static string App { get { return Path.Combine(Dir, "hydra.ico"); } }

        public static string Tray
        {
            get
            {
                // A monochrome tray glyph has to invert with the taskbar, or it disappears.
                return Path.Combine(Dir, Theme.IsSystemDark() ? "hydra-tray-dark.ico"
                                                              : "hydra-tray-light.ico");
            }
        }

        public static Icon Load(string path, int size)
        {
            try
            {
                if (File.Exists(path)) return new Icon(path, size, size);
            }
            catch { }
            try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { return SystemIcons.Application; }
        }
    }

    // -------------------------------------------------------------- browsers

#pragma warning disable 649     // filled in by the JSON reader
    [DataContract]
    class LocalState
    {
        [DataMember(Name = "profile")] public ProfileSection Profile;

        [DataContract]
        public class ProfileSection { [DataMember(Name = "info_cache")] public Dictionary<string, Info> InfoCache; }

        [DataContract]
        public class Info { [DataMember(Name = "name")] public string Name; }
    }
#pragma warning restore 649

    public static class Browsers
    {
        public static readonly string[] Ids = { "edge", "chrome" };

        public static string Label(string id)
        {
            return id == "edge" ? "Microsoft Edge" : id == "chrome" ? "Google Chrome" : "Same as other links";
        }

        static string ExeName(string id) { return id == "edge" ? "msedge.exe" : id == "chrome" ? "chrome.exe" : null; }

        static string DataDir(string id)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return id == "edge" ? Path.Combine(local, @"Microsoft\Edge\User Data")
                 : id == "chrome" ? Path.Combine(local, @"Google\Chrome\User Data") : null;
        }

        // Null when the browser is not installed.
        public static string Exe(string id)
        {
            var name = ExeName(id);
            if (name == null) return null;
            foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
                try
                {
                    using (var k = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + name))
                    {
                        var exe = k == null ? null : (k.GetValue("") as string ?? "").Trim('"');
                        if (!string.IsNullOrEmpty(exe) && File.Exists(exe)) return exe;
                    }
                }
                catch { }
            return null;
        }

        // The browser's profiles (folder name, display name), read live from its Local State.
        // Display names can name a person, so they are shown and never saved.
        public static List<KeyValuePair<string, string>> Profiles(string id)
        {
            var list = new List<KeyValuePair<string, string>>();
            if (Demo.On)    // screenshots must never show the real browser's profile names
            {
                list.Add(new KeyValuePair<string, string>("Profile 1", "Work"));
                list.Add(new KeyValuePair<string, string>("Default", "Personal"));
                return list;
            }
            var dir = DataDir(id);
            if (dir == null) return list;
            try
            {
                var ser = new DataContractJsonSerializer(typeof(LocalState),
                    new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
                LocalState state;
                using (var fs = new FileStream(Path.Combine(dir, "Local State"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    state = (LocalState)ser.ReadObject(fs);
                if (state.Profile == null || state.Profile.InfoCache == null) return list;
                foreach (var kv in state.Profile.InfoCache.OrderBy(k => k.Value == null ? "" : k.Value.Name))
                    if (SafeProfile(kv.Key))
                        list.Add(new KeyValuePair<string, string>(kv.Key, kv.Value == null || string.IsNullOrEmpty(kv.Value.Name) ? kv.Key : kv.Value.Name));
            }
            catch { }
            return list;
        }

        // A browser profile folder name goes onto a command line, so only plain names pass.
        public static bool SafeProfile(string name)
        {
            return !string.IsNullOrEmpty(name) && name.Length <= 64
                && name.All(c => char.IsLetterOrDigit(c) || c == ' ' || c == '_' || c == '-' || c == '.');
        }

        // Only http(s), with the two characters that could end a quoted argument escaped.
        public static string CleanUrl(string url)
        {
            Uri u;
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out u)
                || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)) return null;
            return url.Trim().Replace("\"", "%22").Replace(" ", "%20");
        }

        public static bool Open(string id, string profile, string url)
        {
            var exe = Exe(id);
            if (exe == null) return false;
            var args = (SafeProfile(profile) ? "--profile-directory=\"" + profile + "\" " : "")
                     + "--single-argument " + url;
            return Start(exe, args);
        }

        // Splits a ProgId's open command into exe and arguments with %1 swapped for the link.
        public static string[] Command(string command, string url)
        {
            if (string.IsNullOrEmpty(command)) return null;
            command = command.Trim();
            string exe, rest;
            if (command.StartsWith("\""))
            {
                int end = command.IndexOf('"', 1);
                if (end < 0) return null;
                exe = command.Substring(1, end - 1);
                rest = command.Substring(end + 1).Trim();
            }
            else
            {
                int sp = command.IndexOf(' ');
                exe = sp < 0 ? command : command.Substring(0, sp);
                rest = sp < 0 ? "" : command.Substring(sp + 1).Trim();
            }
            rest = rest.Contains("%1") ? rest.Replace("%1", url) : (rest + " " + url).Trim();
            return new[] { exe, rest };
        }

        // Opens the link the way the browser that was the default before HydraClaude would.
        public static bool PassThrough(string progId, string url)
        {
            if (!string.IsNullOrEmpty(progId) && progId != Links.WebProgId)
                try
                {
                    using (var k = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(progId + @"\shell\open\command"))
                    {
                        var cmd = Command(k == null ? null : k.GetValue("") as string, url);
                        if (cmd != null && File.Exists(cmd[0]) && Start(cmd[0], cmd[1])) return true;
                    }
                }
                catch { }
            return Open("edge", null, url);     // every Windows install has Edge
        }

        static bool Start(string exe, string args)
        {
            try
            {
                using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, args)
                    { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) })) { }
                return true;
            }
            catch { return false; }
        }
    }

    // ----------------------------------------------------------- command line

    public class Cli
    {
        public string Profile, Url, Web;
        public bool Gui, SelfTest, Unregister, InstallMachine, UninstallMachine;

        public static Cli Parse(string[] args)
        {
            var c = new Cli();
            for (int n = 0; n < args.Length; n++)
            {
                var a = args[n];
                if (string.IsNullOrEmpty(a)) continue;
                if (a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)) { c.SelfTest = true; continue; }
                if (a.Equals("--unregister", StringComparison.OrdinalIgnoreCase)) { c.Unregister = true; continue; }
                if (a.Equals("--install-machine", StringComparison.OrdinalIgnoreCase)) { c.InstallMachine = true; continue; }
                if (a.Equals("--uninstall-machine", StringComparison.OrdinalIgnoreCase)) { c.UninstallMachine = true; continue; }
                if (a.Equals("--open-url", StringComparison.OrdinalIgnoreCase) && n + 1 < args.Length) { c.Url = args[++n]; continue; }
                if (a.Equals("--open-web", StringComparison.OrdinalIgnoreCase) && n + 1 < args.Length) { c.Web = args[++n]; continue; }
                if (a.Equals("--gui", StringComparison.OrdinalIgnoreCase)
                    || a.Equals("/gui", StringComparison.OrdinalIgnoreCase)) { c.Gui = true; continue; }
                if (a.StartsWith("-") || a.StartsWith("/")) continue;
                if (c.Profile == null) c.Profile = a.Trim();
            }
            return c;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern int GetCurrentPackageFullName(ref int length, StringBuilder name);

        // True when this process inherited a package identity, which happens when it is started
        // from inside Claude (a Claude Code terminal, or a link clicked in Claude). Windows then
        // redirects any folder or file it creates under %LOCALAPPDATA% into Claude's package
        // cache, which an uninstall deletes.
        public static bool InsidePackage()
        {
            const int APPMODEL_ERROR_NO_PACKAGE = 15700;
            int len = 0;
            try { return GetCurrentPackageFullName(ref len, null) != APPMODEL_ERROR_NO_PACKAGE; }
            catch { return false; }     // Windows 7: no package API, so no packages either
        }
    }

    // ------------------------------------------------------------- shortcuts

    public static class Shortcuts
    {
        // Late-bound WScript.Shell keeps this free of an interop assembly, so the whole app
        // stays a single-file csc build.
        public static string Create(ProfileEntry p, string exePath, string iconPath)
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var safe = p.Name;
            foreach (var c in Path.GetInvalidFileNameChars()) safe = safe.Replace(c, '-');
            var lnk = Path.Combine(desktop, "Claude - " + safe + ".lnk");
            Write(lnk, exePath, "\"" + p.Name + "\"", "Claude Desktop - " + p.Name + " profile (HydraClaude)",
                File.Exists(iconPath) ? iconPath + ",0" : exePath + ",0");
            return lnk;
        }

        // Settings > Default apps only offers apps it can find in the Start menu, so HydraClaude
        // keeps a shortcut there pointing at wherever it runs from.
        public static string StartMenuPath(bool allUsers)
        {
            return Path.Combine(Environment.GetFolderPath(allUsers ? Environment.SpecialFolder.CommonPrograms
                                                                   : Environment.SpecialFolder.Programs), "HydraClaude.lnk");
        }

        public static void EnsureStartMenu(string exePath, bool allUsers)
        {
            Write(StartMenuPath(allUsers), exePath, "", "Claude Desktop profiles (HydraClaude)", exePath + ",0");
        }

        static void Write(string lnk, string exePath, string args, string description, string icon)
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) throw new InvalidOperationException("WScript.Shell is not available.");
            object shell = Activator.CreateInstance(shellType);

            object link = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod,
                null, shell, new object[] { lnk });
            var linkType = link.GetType();

            SetProp(linkType, link, "TargetPath", exePath);
            SetProp(linkType, link, "Arguments", args);
            SetProp(linkType, link, "WorkingDirectory", Path.GetDirectoryName(exePath));
            SetProp(linkType, link, "Description", description);
            SetProp(linkType, link, "IconLocation", icon);
            linkType.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
        }

        static void SetProp(Type t, object target, string name, object value)
        {
            t.InvokeMember(name, BindingFlags.SetProperty, null, target, new object[] { value });
        }
    }
}

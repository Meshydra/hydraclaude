// `HydraClaude.exe --selftest` checks the rules that guard profile data: which names and
// folders are allowed, and how two HydraClaude processes merge their saves. It touches no
// files. Exit code 0 = all passed. Output goes to stdout, so pipe it to see it:
//     HydraClaude.exe --selftest | more

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HydraClaude
{
    public static class SelfTest
    {
        static int _failed;

        static void Check(bool ok, string what)
        {
            if (!ok) { _failed++; Console.WriteLine("FAIL  " + what); }
        }

        public static int Run()
        {
            _failed = 0;

            Check(Store.CheckName("Work") == null, "plain name is allowed");
            Check(Store.CheckName("Client A") == null, "name with a space is allowed");
            foreach (var bad in new[] { "", ".", "..", "x.", "-work", "a/b", "a\\b", "C:x", "a\nb" })
                Check(Store.CheckName(bad) != null, "name is rejected: [" + bad + "]");

            var work = new ProfileEntry { Name = "Work", Dir = Store.DefaultDirFor("Work") };
            var all = new List<ProfileEntry> { new ProfileEntry { Name = "Default", Dir = "" }, work };

            Check(Store.CheckDir(Store.DefaultDirFor("Client"), null, all) == null, "new folder under the root");
            Check(Store.CheckDir(work.Dir, work, all) == null, "a profile keeps its own folder");
            Check(Store.CheckDir(@"D:\Claude\Client", null, all) == null, "folder elsewhere on a drive");

            var dangerous = new[]
            {
                Store.Root,
                Store.DefaultDirFor(".."),                      // %LOCALAPPDATA%
                Store.StockDir,
                Path.Combine(Store.StockDir, "x"),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"C:\",
                Path.GetPathRoot(Store.Root),
                work.Dir,                                       // another profile's folder
                Path.Combine(work.Dir, "sub"),                  // inside another profile
            };
            foreach (var bad in dangerous)
                Check(Store.CheckDir(bad, null, all) != null, "folder is rejected: " + bad);

            var mine = new HydraConfig { Profiles = new List<ProfileEntry>
            {
                new ProfileEntry { Name = "A", LastLaunched = "2026-01-01T00:00:00Z" },
            } };
            var disk = new HydraConfig { Profiles = new List<ProfileEntry>
            {
                new ProfileEntry { Name = "a", LastLaunched = "2026-02-01T00:00:00Z" },
                new ProfileEntry { Name = "B" },
                new ProfileEntry { Name = "Gone" },
            } };
            Store.Merge(mine, disk, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "gone" });
            Check(mine.Profiles.Count == 2 && mine.Profiles[1].Name == "B",
                "merge adds a profile another process saved, and skips one removed here");
            Check(mine.Profiles[0].LastLaunched == "2026-02-01T00:00:00Z", "merge keeps the newest launch time");
            Store.Merge(mine, null, new HashSet<string>());
            Check(mine.Profiles.Count == 2, "merge with no file on disk changes nothing");

            var stock = all[0];
            Check(Launcher.BuildArgs(work, "claude://x") == "--user-data-dir=\"" + work.Dir + "\" -- \"claude://x\"",
                "a link goes after -- with the profile's folder");
            Check(Launcher.BuildArgs(stock, "claude://x") == "-- \"claude://x\"", "a link to the stock instance");
            var up = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RunningScan.Normalize(work.Dir) };
            Check(Links.Targets(all, up).Count == 1 && Links.Targets(all, up)[0] == work, "link goes to the one open profile");
            Check(Links.Targets(all, new HashSet<string>())[0] == stock, "nothing open: link goes to the stock instance");
            up.Add(RunningScan.Normalize(Store.StockDir));
            Check(Links.Targets(all, up).Count == 2, "two open: both offered");

            // which window is which profile
            var stockOld = RunningScan.Normalize(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude"));
            var stockNew = RunningScan.Normalize(@"C:\Users\x\AppData\Local\Claude-Data\claude_pzs8sxrjxfjjc");
            Check(RunningScan.Owns(stock, stockNew, all) && RunningScan.Owns(stock, stockOld, all),
                "the stock entry owns a data folder no profile claims, wherever Claude keeps it");
            Check(!RunningScan.Owns(stock, RunningScan.Normalize(work.Dir), all), "the stock entry does not own a profile's folder");
            Check(RunningScan.Owns(work, RunningScan.Normalize(work.Dir), all) && !RunningScan.Owns(work, stockNew, all),
                "a profile owns only its own folder");
            var up2 = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { stockNew, RunningScan.Normalize(work.Dir) };
            Check(Links.Targets(all, up2).Count == 2, "stock in its new folder and a profile: both offered for a link");

            var procs = new List<RunningScan.Proc>
            {
                new RunningScan.Proc { Pid = 10, Parent = 4 },                    // main, no flag (stock)
                new RunningScan.Proc { Pid = 11, Parent = 10, Dir = stockNew },
                new RunningScan.Proc { Pid = 12, Parent = 11, Dir = stockNew },
                new RunningScan.Proc { Pid = 13, Parent = 10 },                   // Claude Code inside it
                new RunningScan.Proc { Pid = 20, Parent = 5, Dir = work.Dir },    // profile main carries the flag
                new RunningScan.Proc { Pid = 21, Parent = 20, Dir = work.Dir },
                new RunningScan.Proc { Pid = 30, Parent = 6 },                    // Claude Code CLI on its own
            };
            var wins = RunningScan.Windows(procs);
            Check(wins.Count == 2, "two Claude windows found; the lone Claude Code CLI is not one");
            var sw = wins.FirstOrDefault(w => w.Main == 10);
            Check(sw != null && sw.Pids.Count == 4 && sw.Dir == stockNew, "a window holds its whole process tree");
            Check(Links.SourceProfile(all, wins, 13) == stock, "a link from inside the stock window comes from the stock entry");
            Check(Links.SourceProfile(all, wins, 20) == work, "a link from a profile's main process comes from that profile");
            Check(Links.SourceProfile(all, wins, 999) == null, "a link from anything else comes from no profile");
            var loop = RunningScan.Windows(new List<RunningScan.Proc>
                { new RunningScan.Proc { Pid = 1, Parent = 2, Dir = "x" }, new RunningScan.Proc { Pid = 2, Parent = 1 } });
            Check(loop.Count == 1, "a parent loop cannot hang the scan");

            // command line
            var cli = Cli.Parse(new[] { "--open-url", "claude://login?x=1" });
            Check(cli.Url == "claude://login?x=1" && cli.Profile == null, "a link is never read as a profile name");
            cli = Cli.Parse(new[] { "--open-web", "https://a.example/", "Work" });
            Check(cli.Web == "https://a.example/" && cli.Profile == "Work", "web link and profile name both read");
            cli = Cli.Parse(new[] { " Work ", "--gui" });
            Check(cli.Profile == "Work" && cli.Gui && cli.Url == null, "profile name with --gui");
            Check(Cli.Parse(new[] { "--open-url" }).Url == null, "--open-url with nothing after it is ignored");
            cli = Cli.Parse(new[] { "--install-machine" });
            Check(cli.InstallMachine && !cli.UninstallMachine && cli.Profile == null, "--install-machine is a switch, not a profile");

            // browsers
            Check(Browsers.SafeProfile("Profile 4") && Browsers.SafeProfile("Default"), "plain browser profile names pass");
            Check(!Browsers.SafeProfile("x\" --evil") && !Browsers.SafeProfile(""), "browser profile names that could add arguments fail");
            Check(Browsers.CleanUrl("https://a.example/a b\"c") == "https://a.example/a%20b%22c", "a web link cannot end a quoted argument");
            Check(Browsers.CleanUrl("file:///C:/x") == null && Browsers.CleanUrl("javascript:alert(1)") == null,
                "only http and https links are opened");
            var cmd = Browsers.Command("\"C:\\Chrome\\chrome.exe\" --single-argument %1", "https://a/");
            Check(cmd != null && cmd[0] == @"C:\Chrome\chrome.exe" && cmd[1] == "--single-argument https://a/", "Chrome's open command");
            cmd = Browsers.Command("C:\\ff\\firefox.exe -osint -url \"%1\"", "https://a/");
            Check(cmd != null && cmd[0] == @"C:\ff\firefox.exe" && cmd[1] == "-osint -url \"https://a/\"", "an unquoted open command");

            // nothing personal in the saved config
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var shrunk = Paths.Shrink(Path.Combine(local, @"ClaudeProfiles\Work"));
            Check(shrunk == @"%LOCALAPPDATA%\ClaudeProfiles\Work", "a profile folder is saved without the user name");
            Check(Paths.Expand(shrunk) == Path.Combine(local, @"ClaudeProfiles\Work"), "and read back to the real folder");
            var cfg = new HydraConfig { Profiles = new List<ProfileEntry> { new ProfileEntry { Name = "Work", Dir = Path.Combine(local, @"ClaudeProfiles\Work") } } };
            var ms = new MemoryStream();
            new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(HydraConfig)).WriteObject(ms, cfg);
            var json = System.Text.Encoding.UTF8.GetString(ms.ToArray());
            Check(!json.Contains(Environment.UserName + "\\\\") && json.Contains("%LOCALAPPDATA%"), "the saved config holds no user name");
            Check(cfg.Profiles[0].Dir == Path.Combine(local, @"ClaudeProfiles\Work"), "saving leaves the folder usable in memory");
            ms.Position = 0;
            var back = (HydraConfig)new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(HydraConfig)).ReadObject(ms);
            Check(back.Profiles[0].Dir == cfg.Profiles[0].Dir, "a saved folder reads back to the real path");
            Check(Paths.Shrink(@"D:\Claude\Client") == @"D:\Claude\Client", "a folder elsewhere is saved as it is");

            Console.WriteLine(_failed == 0 ? "selftest ok" : _failed + " check(s) failed");
            return _failed == 0 ? 0 : 1;
        }
    }
}

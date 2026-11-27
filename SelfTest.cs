// `HydraClaude.exe --selftest` checks the rules that guard profile data: which names and
// folders are allowed, and how two HydraClaude processes merge their saves. It touches no
// files. Exit code 0 = all passed. Output goes to stdout, so pipe it to see it:
//     HydraClaude.exe --selftest | more

using System;
using System.Collections.Generic;
using System.IO;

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

            Console.WriteLine(_failed == 0 ? "selftest ok" : _failed + " check(s) failed");
            return _failed == 0 ? 0 : 1;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace EndfieldSteamBridge
{
    internal static class CoreTests
    {
        private static int count;
        private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); count++; Console.WriteLine("PASS " + message); }
        private static void Throws(Action action, string message)
        { bool threw = false; try { action(); } catch (InvalidDataException) { threw = true; } catch (IOException) { threw = true; } catch (InvalidOperationException) { threw = true; } Check(threw, message); }
        // Steam beta appinfo shard (v42): header, index, key string table, data.
        private static void WriteShard(string file, Dictionary<string, object> root)
        {
            var keys = new List<string>(); var body = new MemoryStream(); var w = new BinaryWriter(body);
            Action<Dictionary<string, object>> write = null;
            write = d =>
            {
                foreach (var p in d)
                {
                    int k = keys.IndexOf(p.Key); if (k < 0) { k = keys.Count; keys.Add(p.Key); }
                    var child = p.Value as Dictionary<string, object>;
                    w.Write((byte)(child != null ? 0 : 1)); w.Write(k);
                    if (child != null) write(child); else { w.Write(Encoding.UTF8.GetBytes((string)p.Value)); w.Write((byte)0); }
                }
                w.Write((byte)8);
            };
            w.Write(new byte[20]); write(root); w.Flush();
            byte[] entry = body.ToArray();
            var table = new MemoryStream(); foreach (string k in keys) { byte[] b = Encoding.UTF8.GetBytes(k); table.Write(b, 0, b.Length); table.WriteByte(0); }
            var index = new MemoryStream(); var x = new BinaryWriter(index);
            x.Write(730u); x.Write(0u); x.Write(4u); x.Write(5u); x.Write(new byte[5]); // another app's record comes first
            x.Write(App.AppId); x.Write(4u); x.Write((uint)entry.Length); x.Write(3u); x.Write(new byte[3]); x.Flush();
            using (var f = new BinaryWriter(File.Create(file)))
            {
                foreach (uint v in new uint[] { 0x0756442A, 1, 0x25, 256, 2, (uint)index.Length, (uint)keys.Count, (uint)table.Length, (uint)(4 + entry.Length), 0, 0 }) f.Write(v);
                f.Write(index.ToArray()); f.Write(table.ToArray()); f.Write(new byte[] { 1, 2, 3, 4 }); f.Write(entry);
            }
        }
        private static void RecoveryTests(string root, Metadata metadata)
        {
            string exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "EndfieldBridge.exe");
            string pref = Path.Combine(root, "preferences.json");
            File.WriteAllText(pref, "{bad");
            Check(Detection.SavedPaths(pref) == null && File.ReadAllText(pref) == "{bad", "broken path preferences ignored without erasing them");
            App.Save(pref, new RuntimeConfig { ChannelId = "removed" });
            Check(Detection.SavedPaths(pref) == null, "unknown saved channel does not block fresh setup");
            {
                string steam = Path.Combine(root, "empty-restore");
                string manifest = Path.Combine(steam, "steamapps", "appmanifest_4732690.acf");
                var files = new InstallFiles(Path.Combine(steam, "data"));
                var state = files.Prepare(steam, manifest, exe, metadata, 42, false);
                files.Commit(state);
                File.Delete(Path.Combine(state.BridgeDirectory, "Endfield.exe"));
                File.Delete(Path.Combine(state.BridgeDirectory, ".endfield-steam-bridge"));
                files.Restore(state);
                Check(!Directory.Exists(state.BridgeDirectory) && !File.Exists(manifest), "restore accepts an empty bridge folder");
                File.WriteAllText(manifest, "external");
                Throws(() => files.Restore(state), "resumed restore stops on new Steam record");
                Check(File.ReadAllText(manifest) == "external", "new Steam record preserved across restore retry");
            }
            for (int mode = 0; mode < 5; mode++) {
                string steam = Path.Combine(root, "auto" + mode), home = Path.Combine(steam, "data");
                string manifest = Path.Combine(steam, "steamapps", "appmanifest_4732690.acf");
                string directory = InstallFiles.BridgePath(manifest);
                var files = new InstallFiles(home);
                if (mode == 0) Directory.CreateDirectory(directory);
                else {
                    var old = files.Prepare(steam, manifest, exe, metadata, 42, false);
                    files.Commit(old);
                    string marker = Path.Combine(directory, ".endfield-steam-bridge");
                    File.WriteAllText(marker, "invalid");
                    Throws(() => files.Restore(old), "invalid marker blocks restore before Steam changes");
                    Check(File.Exists(manifest) && old.Phase == "enabled", "failed restore keeps manifest and state");
                    File.WriteAllText(marker, old.Token);
                    if (mode == 1) Directory.Move(Path.Combine(home, "backups"), Path.Combine(home, "offline"));
                    if (mode == 2 || mode == 3) {
                        File.Delete(marker); File.Delete(Path.Combine(directory, "Endfield.exe")); Directory.Delete(directory);
                        if (mode == 3) {
                            files.Sync(old, new Metadata { Executable = "Endfield.exe", Build = "456", Depots = metadata.Depots }, exe);
                            Check(File.Exists(marker) && File.Exists(Path.Combine(directory, "Endfield.exe")), "sync rebuilds missing managed folder");
                            Check(File.ReadAllText(manifest) == File.ReadAllText(old.ManagedManifestBackup), "sync refreshes recovery copy");
                        }
                    }
                    if (mode == 4) {
                        File.WriteAllText(Path.Combine(directory, "foreign.txt"), "unrelated");
                        files.Restore(old); files.FinishRestore();
                        Throws(() => files.RepairOriginal(directory, manifest, 42), "unrelated files remain protected on re-enable");
                        continue;
                    }
                    File.Delete(files.StatePath);
                }
                Check(InstallFiles.NeedsRepair(manifest), "auto recovery detected mode=" + mode);
                var state = files.Prepare(steam, manifest, exe, metadata, 42, false, repair: true);
                files.Commit(state);
                Check(!state.WasInstalled && (mode == 2 || Directory.Exists(state.RepairBackup)), "old bridge not treated as real client mode=" + mode);
                files.Restore(state); files.FinishRestore();
                Check(!File.Exists(manifest), "restore does not reinstate stale bridge mode=" + mode);
            }
        }
        private static void RepairTests(string root, Metadata metadata)
        {
            string exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "EndfieldBridge.exe");
            for (int mode = 0; mode < 3; mode++) {
                string steam = Path.Combine(root, "repair" + mode), home = Path.Combine(steam, "data");
                string manifest = Path.Combine(steam, "steamapps", "appmanifest_4732690.acf");
                Directory.CreateDirectory(Path.GetDirectoryName(manifest));
                string original = "\"AppState\" { \"appid\" \"4732690\" \"installdir\" \"Original\" }";
                if (mode == 1) File.WriteAllText(manifest, original);
                var files = new InstallFiles(home);
                var old = files.Prepare(steam, manifest, exe, metadata, 42, false);
                files.Commit(old); File.Delete(files.StatePath);
                if (mode == 2) File.Delete(manifest);
                string marker = Path.Combine(old.BridgeDirectory, ".endfield-steam-bridge");
                string extra = Path.Combine(old.BridgeDirectory, "notes.txt");
                Func<Installation> repair = () => files.Prepare(steam, manifest, exe, metadata, 42, false, repair: true);
                Throws(() => files.Prepare(steam, manifest, exe, metadata, 42, false), "no folder replacement outside recovery path");
                File.WriteAllText(extra, "preserve");
                Throws(() => repair(), "unknown file blocks repair");
                Check(File.ReadAllText(extra) == "preserve" && !File.Exists(files.StatePath), "refusal preserves unrelated data");
                File.Delete(extra); File.WriteAllText(marker, "bad");
                Throws(() => repair(), "invalid marker blocks repair"); File.WriteAllText(marker, old.Token);
                if (mode != 2) Throws(() => files.Prepare(steam, manifest, exe, metadata, 43, false, repair: true), "other account blocked");
                Throws(() => files.Prepare(steam, manifest, exe + ".missing", metadata, 42, false, repair: true), "failed repair rolls back");
                Check(File.ReadAllText(marker) == old.Token && File.Exists(manifest) == (mode != 2), "rollback restores old directory and manifest");
                if (mode == 1) {
                    string hidden = old.ManagedManifestBackup + ".hidden";
                    File.Move(old.ManagedManifestBackup, hidden);
                    Throws(() => repair(), "missing backup match blocks repair");
                    File.Move(hidden, old.ManagedManifestBackup);
                }
                var state = repair(); files.Commit(state);
                Check(File.ReadAllText(Path.Combine(state.RepairBackup, ".endfield-steam-bridge")) == old.Token, "old files retained separately");
                Check(state.WasInstalled == (mode == 1), "orphan manifest never promoted to original");
                files.Restore(state); files.FinishRestore();
                Check(mode == 1 ? File.ReadAllText(manifest) == original : !File.Exists(manifest), "restore returns pre-bridge Steam state");
            }
        }
        private static void PerformanceTests(string root)
        {
            string name = @"Local\Bridge-test-" + Guid.NewGuid().ToString("N");
            using (var session = new System.Threading.Mutex(true, name))
                Check(InstallService.SessionActive(name), "pause updates during session");
            Check(!InstallService.SessionActive(name), "watcher does not retain session lock");
            Check(!BridgeRuntime.EndStartupChecks(2, 4999, 5000) && BridgeRuntime.EndStartupChecks(2, 5000, 5000), "stable game retires startup scans");
            Check(!BridgeRuntime.EndStartupChecks(0, 65000, 0) && BridgeRuntime.EndStartupChecks(0, 0, 60000), "updates can wait; missing game window has bounded scans");
            foreach (System.Diagnostics.ProcessPriorityClass level in Enum.GetValues(typeof(System.Diagnostics.ProcessPriorityClass)))
                Check(BridgeRuntime.LowPriority((uint)level) == (level == System.Diagnostics.ProcessPriorityClass.Idle || level == System.Diagnostics.ProcessPriorityClass.BelowNormal), "priority policy " + level);
            string executable = typeof(CoreTests).Assembly.Location;
            using (var signal = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.ManualReset, name + "-done"))
            using (var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(executable, "--test-child " + name + "-done") { UseShellExecute = false, CreateNoWindow = true }))
            {
                try
                {
                    long ticks = child.StartTime.ToUniversalTime().Ticks;
                    Check(BridgeRuntime.WaitForProcess(child.Id, ticks + 1, 0) == BridgeRuntime.ExitWait.Unavailable, "refuse recycled pid");
                    Check(BridgeRuntime.WaitForProcess(child.Id, ticks, 30) == BridgeRuntime.ExitWait.Running, "live process wait timeout");
                    child.PriorityClass = System.Diagnostics.ProcessPriorityClass.BelowNormal;
                    Check(BridgeRuntime.NormalizeOwned(child.Id, ticks + 1, executable) == "unverified", "skip priority for stale process");
                    Check(BridgeRuntime.NormalizeOwned(child.Id, ticks, executable + ".other") == "unverified" && BridgeRuntime.ReadPriority(child.Id) == "BelowNormal", "never change unrelated process");
                    Check(BridgeRuntime.NormalizeOwned(child.Id, ticks, executable) == "BelowNormal -> Normal", "correct inherited below-normal priority");
                    child.PriorityClass = System.Diagnostics.ProcessPriorityClass.Idle;
                    Check(BridgeRuntime.NormalizeOwned(child.Id, ticks, executable) == "Idle -> Normal", "correct inherited idle priority");
                    Check(BridgeRuntime.NormalizeOwned(child.Id, ticks, executable) == "Normal", "normal needs no change");
                    string report = Path.Combine(root, "performance.json");
                    BridgeRuntime.SavePerformance(report, child.Id, true, 0, "Normal");
                    string json = File.ReadAllText(report);
                    Check(json.Contains("Normal") && !json.Contains(root), "minimal local priority diagnostic");
                    using (var timer = new System.Threading.Timer(delegate { signal.Set(); }, null, 200, System.Threading.Timeout.Infinite))
                        Check(BridgeRuntime.WaitForProcess(child.Id, ticks, 5000) == BridgeRuntime.ExitWait.Exited, "process exit wakes waiting bridge");
                }
                finally { signal.Set(); child.WaitForExit(5000); }
            }
        }
        private static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--test-child")
                using (var done = System.Threading.EventWaitHandle.OpenExisting(args[1])) return done.WaitOne(10000) ? 0 : 1;
            if (args.Length == 2 && args[0] == "--run-task") { ScheduledTasks.Run(args[1]); return 0; }
            if (args.Length >= 1 && args[0] == "--scheduler-smoke") return SchedulerSmoke(args.Length == 2 ? args[1] : null);
            if (args.Length == 2 && args[0] == "--export-scripts")
            {
                App.Save(args[1], new Dictionary<string, string> {
                    { "official", GameChannel.Official.StartScript(true) },
                    { "officialReady", GameChannel.Official.StartScript(false) },
                    { "bilibili", GameChannel.Bilibili.StartScript(true) },
                    { "bilibiliReady", GameChannel.Bilibili.StartScript(false) },
                    { "arkB", GameChannel.Bilibili.StartScript(true, "arknights") },
                    { "arknights", GameChannel.Official.StartScript(true, "arknights") }
                }); return 0;
            }
            if (args.Length == 4 && args[0] == "--launcher-check")
            {
                var channel = GameChannel.Get(args[1]); string launcher = Detection.FindLauncher(channel.Id);
                string endpoint = BridgeRuntime.FindGamePage(Int32.Parse(args[2]), launcher, channel);
                if (endpoint == null) { App.Save(args[3], new { channel = channel.Id, state = "no-matching-page" }); return 1; }
                using (var cdp = new BridgeRuntime.Cdp(endpoint)) App.Save(args[3], new { channel = channel.Id, state = cdp.Evaluate(channel.StartScript(false)) });
                return 0;
            }
            string root = Path.Combine(Path.GetTempPath(), "EndfieldBridge-tests-空 格-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                ChannelTests(root);
                DetectionAutoFillTests(root);
                Check(GameChannel.All.Length == 2, "dual edition exposes both channels");
                GameChannel.RequireSupported(null); GameChannel.RequireSupported("official"); GameChannel.RequireSupported("bilibili");
                Throws(() => GameChannel.RequireSupported("unknown"), "reject unsupported channels");
                string marker = Path.Combine(root, "boundary.bin");
                File.WriteAllText(marker, new string('x', 32765) + "abcd1234");
                Check(GameChannel.HasMarker(marker, "abcd1234"), "marker spans read boundary");
                string launcherExe = @"C:\HG\Launcher.exe", gamePath = @"C:\HG\games\Arknights.exe";
                Check(BridgeRuntime.LauncherOnly(@"C:\HG\1.6\Games.exe", launcherExe, gamePath), "retire launcher UI");
                foreach (var path in new[] { gamePath, @"C:\HG\games\Games.exe", @"C:\HG2\Games.exe", @"C:\HG\PCGamePlatform.exe", @"C:\HG\Endfield.exe" })
                    Check(!BridgeRuntime.LauncherOnly(path, launcherExe, gamePath), "preserve non-launcher " + path);
                WindowsSettingsTests(root);
                Check(App.UserMessage(App.WithHint(new IOException(@"C:\private"), "请保留备份。")) == "请保留备份。", "file notice hides path and preserves warning");
                Check(App.UserMessage(new UnauthorizedAccessException()).Contains("管理员"), "permission hint");
                Check(!App.UserMessage(new Exception("internal details")).Contains("internal"), "unknown error hides technical details");
                Check(ScheduledTasks.TaskHint(new System.Runtime.InteropServices.COMException("details", unchecked((int)0x80041315))).Contains("启用"), "task hint gives next step");
                Check(ScheduledTasks.Describe("创建", new System.Runtime.InteropServices.COMException("service unavailable", unchecked((int)0x80041315))).Contains("任务计划程序"), "scheduler service failure gives actionable advice");
                Check(ScheduledTasks.Describe("创建", new System.Runtime.InteropServices.COMException("unspecified", unchecked((int)0x80004005))).Contains("0x80004005"), "scheduler preserves original HRESULT");
                Check(App.Json.Deserialize<RuntimeConfig>("{\"Game\":\"legacy\"}").ArknightsGame == null, "legacy installations retain single-game launch");
                PerformanceTests(root);
                var quiet = new BridgeRuntime.QuietStart();
                Check(!quiet.NeedsWindow(0, false) && quiet.NeedsWindow(15000, false), "quiet by default, reveal stalled launcher");
                quiet.Observe("clicked");
                Check(!quiet.NeedsWindow(14000, false) && !quiet.NeedsWindow(55000, false), "allow slow game after click");
                Check(quiet.NeedsWindow(59000, false) && !quiet.NeedsWindow(59000, true), "restore only when game window missing");
                quiet = new BridgeRuntime.QuietStart(); quiet.Observe("covered");
                Check(!quiet.NeedsWindow(0, false) && quiet.NeedsWindow(2000, false), "persistent prompt reveals launcher");
                quiet.Observe("ready"); Check(!quiet.NeedsWindow(2500, false), "short obstruction resets");
                foreach (var reason in new[] { "manual", "updating" }) {
                    quiet = new BridgeRuntime.QuietStart(); quiet.Observe(reason);
                    Check(quiet.NeedsWindow(1, false), "immediate handoff " + reason);
                }
                foreach (var windowName in new[] { "Launcher", "Games", "QtWebEngineProcess", "Endfield", "Arknights" })
                    Check(BridgeRuntime.QuietStart.Eligible(@"C:\HG\" + windowName + ".exe", @"C:\HG\Launcher.exe", @"C:\HG\Game\Endfield.exe") == (windowName == "Launcher" || windowName == "Games"), "quiet window filter " + windowName);
                Check(BridgeRuntime.AcceptSteamLaunch("4732690", null, false), "accept normal Steam app identity");
                Check(BridgeRuntime.AcceptSteamLaunch(null, "4732690", false), "accept SteamGameId when SteamAppId is missing");
                Check(BridgeRuntime.AcceptSteamLaunch("0", "4732690", false), "accept SteamGameId when SteamAppId is zero");
                Check(BridgeRuntime.AcceptSteamLaunch(null, null, true), "accept managed installation without environment or Steam process access");
                Check(BridgeRuntime.AcceptSteamLaunch("0", "0", true), "accept managed installation with zero identities");
                Check(BridgeRuntime.AcceptSteamLaunch("480", null, true), "accept managed installation with inherited app identity");
                Check(BridgeRuntime.AcceptSteamLaunch("480", "123", true), "accept managed installation with both identities stale");
                Check(BridgeRuntime.AcceptSteamLaunch("4732690", "480", false), "accept expected app identity despite conflicting game identity");
                Check(BridgeRuntime.AcceptSteamLaunch("480", "4732690", false), "accept expected game identity despite conflicting app identity");
                Check(BridgeRuntime.AcceptSteamLaunch(" 4732690 ", null, false), "trim Steam identity whitespace");
                Check(!BridgeRuntime.AcceptSteamLaunch(null, null, false), "reject unmanaged launch without any Steam identity");
                Check(!BridgeRuntime.AcceptSteamLaunch("480", "123", false), "reject unmanaged launch with unrelated identities");
                var vdf = KeyValues.Parse("//comment\n\"root\" { \"path\" \"D:\\\\游戏\\\\Endfield\" \"a\" { \"b\" \"quoted\\\"text\" } }");
                var roundtrip = KeyValues.Parse(KeyValues.Render(vdf));
                Check(KeyValues.String(KeyValues.Child(roundtrip, "root"), "path") == @"D:\游戏\Endfield", "VDF Unicode path roundtrip");
                Check(KeyValues.String(KeyValues.Child(KeyValues.Child(roundtrip, "root"), "a"), "b") == "quoted\"text", "VDF escaped quotes");
                Check(Arguments.Quote(@"C:\a b\") == "\"C:\\a b\\\\\"", "Windows trailing slash quoting");
                string exe = Path.Combine(root, "source.exe"); File.WriteAllBytes(exe, new byte[] { 77, 90, 1, 2 });
                var metadata = new Metadata { Executable = "Endfield.exe", Build = "123", Depots = new Dictionary<string, string> { { "4732691", "987" } } };
                RecoveryTests(root, metadata);
                RepairTests(root, metadata);
                for (int mode = 0; mode < 5; mode++)
                {
                    string steam = Path.Combine(root, "Steam " + mode), home = Path.Combine(root, "data " + mode);
                    string manifest = Path.Combine(steam, "steamapps", "appmanifest_4732690.acf"); Directory.CreateDirectory(Path.GetDirectoryName(manifest));
                    byte[] original = Encoding.UTF8.GetBytes("\ufeff\"AppState\"\r\n{\r\n\t\"installdir\" \"Original international\"\r\n}\r\n");
                    string official = Path.Combine(steam, "steamapps", "common", "Original international", "Endfield.exe");
                    if (mode == 1 || mode == 2 || mode == 4) { File.WriteAllBytes(manifest, original); Directory.CreateDirectory(Path.GetDirectoryName(official)); File.WriteAllText(official, "original game"); }
                    var service = new InstallFiles(home); var state = service.Prepare(steam, manifest, exe, metadata, 76561197960265728UL, mode == 4);
                    Check(File.Exists(service.StatePath), "transaction state saved before mutation mode=" + mode);
                    if (mode == 2)
                    {
                        service.Commit(state); service.Rollback(state);
                        Check(File.ReadAllBytes(manifest).SequenceEqual(original), "rollback restores exact original bytes"); continue;
                    }
                    if (mode != 3) service.Commit(state);
                    if (mode == 1)
                    {
                        Throws(() => service.Prepare(steam, manifest, exe, metadata, 1, false), "repeat enable cannot overwrite original backup");
                        File.WriteAllText(Path.Combine(state.BridgeDirectory, "user-note.txt"), "keep");
                    }
                    service.Restore(state); service.FinishRestore();
                    Check(!File.Exists(service.StatePath), "restore clears state mode=" + mode);
                    Check(state.WasInstalled ? File.ReadAllBytes(manifest).SequenceEqual(original) : !File.Exists(manifest), "restore previous Steam install state mode=" + mode);
                    if (mode == 1 || mode == 4) Check(File.ReadAllText(official) == "original game", "international game files preserved mode=" + mode);
                    if (mode == 1) Check(File.ReadAllText(Path.Combine(state.BridgeDirectory, "user-note.txt")) == "keep", "uninstall preserves unrelated files");
                }
                {
                    string steam = Path.Combine(root, "copy-failure"), home = Path.Combine(root, "copy-failure-data");
                    string manifest = Path.Combine(steam, "steamapps", "appmanifest_4732690.acf");
                    Directory.CreateDirectory(Path.GetDirectoryName(manifest)); File.WriteAllText(manifest, "original manifest");
                    var service = new InstallFiles(home);
                    Throws(() => service.Prepare(steam, manifest, exe + ".missing", metadata, 1, false), "failed bridge copy rolls back");
                    Check(File.ReadAllText(manifest) == "original manifest" && !File.Exists(service.StatePath), "failed install leaves original manifest and no active state");
                }
                {
                    string steam = Path.Combine(root, "validation"), home = Path.Combine(root, "validation-data");
                    string manifest = Path.Combine(steam, "steamapps", "appmanifest_4732690.acf");
                    var service = new InstallFiles(home); var state = service.Prepare(steam, manifest, exe, metadata, 1, false); service.Commit(state);
                    File.WriteAllText(manifest, "\"AppState\" { \"installdir\" \"External game\" }");
                    Throws(() => service.Restore(state), "external manifest changes are preserved for review");
                    File.Copy(state.ManagedManifestBackup, manifest, true); service.Restore(state); service.FinishRestore();
                }
                {
                    string steam = Path.Combine(root, "sync"), home = Path.Combine(root, "sync-data");
                    string manifest = Path.Combine(steam, "steamapps", "appmanifest_4732690.acf");
                    var service = new InstallFiles(home); var state = service.Prepare(steam, manifest, exe, metadata, 1, false); service.Commit(state);
                    Check(!InstallFiles.UpdatePending(state, exe, metadata), "fresh bridge is up to date");
                    var updated = new Metadata { Executable = "Endfield.exe", Build = "456", Depots = new Dictionary<string, string> { { "4732691", "654" } } };
                    Check(InstallFiles.UpdatePending(state, exe, updated), "new Steam build is reported as pending");
                    // Steam queued the international update, began downloading and replaced the entry point.
                    File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"StateFlags\"	\"4\"", "\"StateFlags\"	\"6\""));
                    Check(InstallFiles.UpdatePending(state, exe, metadata), "queued Steam update is reported as pending");
                    string target;
                    Check(InstallFiles.UpdateQueued(manifest, out target), "watcher sees Steam's queued update");
                    string noCache = null;
                    try { Detection.ReadAppInfo(Path.Combine(root, "no-steam")); } catch (FileNotFoundException error) { noCache = error.Message; Check(!App.UserMessage(error).Contains(root) && App.UserMessage(error).Contains("游戏库"), "cache dialog omits diagnostics"); }
                    Check(noCache != null && noCache.Contains("appcache 内容：目录不存在") && noCache.Contains("Steam 测试版：否"), "missing appinfo error explains the Steam cache state");
                    string beta = Path.Combine(root, "beta-steam"), shard = KeyValues.AppInfoShard(beta, App.AppId);
                    Directory.CreateDirectory(Path.GetDirectoryName(shard));
                    var shardRoot = new Dictionary<string, object> { { "appinfo", new Dictionary<string, object> {
                        { "config", new Dictionary<string, object> { { "launch", new Dictionary<string, object> { { "0", new Dictionary<string, object> { { "executable", "Endfield.exe" } } } } } } },
                        { "depots", new Dictionary<string, object> { { "4732691", new Dictionary<string, object> { { "manifests", new Dictionary<string, object> { { "public", new Dictionary<string, object> { { "gid", "8812" } } } } } } },
                            { "branches", new Dictionary<string, object> { { "public", new Dictionary<string, object> { { "buildid", "26643802" } } } } } } } } } };
                    WriteShard(shard, shardRoot);
                    var sharded = Detection.ReadAppInfo(beta);
                    Check(shard.EndsWith(@"appcache\appinfo\appinfo_25.vdf") && sharded.Build == "26643802" && sharded.Executable == "Endfield.exe" && sharded.Depots["4732691"] == "8812", "Steam beta's sharded appinfo cache is read");
                    Check(Detection.AppInfoDiagnostics(beta).Contains("1 个分片"), "diagnostics list the appinfo shards");
                    string renamed = Path.Combine(root, "renamed-steam"), oddShard = Path.Combine(renamed, "appcache", "appinfo", "appinfo_9f.vdf");
                    Directory.CreateDirectory(Path.GetDirectoryName(oddShard));
                    WriteShard(oddShard, shardRoot);
                    Check(Detection.ReadAppInfo(renamed).Build == "26643802", "shard with an unexpected name is found by scanning the cache");
                    string stale = Path.Combine(beta, "appcache", "appinfo.vdf"); File.WriteAllText(stale, "stale cache");
                    File.SetLastWriteTimeUtc(stale, File.GetLastWriteTimeUtc(shard).AddDays(-1));
                    Check(Detection.ReadAppInfo(beta).Build == "26643802", "newer appinfo shard wins over a stale appinfo.vdf");
                    File.SetLastWriteTimeUtc(stale, File.GetLastWriteTimeUtc(shard).AddDays(1));
                    Check(Detection.ReadAppInfo(beta).Build == "26643802", "unreadable newer appinfo.vdf falls back to the shard cache");
                    string watch = InstallService.WatchTaskXml(@"C:\Bridge & Tools\EndfieldSteamBridge.exe", root);
                    Check(watch.Contains("<LogonTrigger>") && watch.Contains("<Arguments>--watch</Arguments>") && watch.Contains("Bridge &amp; Tools") && watch.Contains("<RunLevel>HighestAvailable</RunLevel>"), "update watcher starts at logon with the helper's privileges");
                    Check(watch.Contains("<Priority>4</Priority>") && InstallService.AssistantTaskXml(@"C:\Bridge\EndfieldSteamBridge.exe", root).Contains("<Priority>4</Priority>"), "scheduled tasks run at normal priority, not Task Scheduler's below-normal default");
                    using (var self = System.Diagnostics.Process.GetCurrentProcess())
                    {
                        self.PriorityClass = System.Diagnostics.ProcessPriorityClass.BelowNormal;
                        BridgeRuntime.RestoreNormalPriority();
                        self.Refresh();
                        Check(self.PriorityClass == System.Diagnostics.ProcessPriorityClass.Normal, "helper restores normal priority so the launcher and game inherit it");
                    }
                    string partial = Path.Combine(steam, "steamapps", "downloading", "4732690", "international.pak");
                    Directory.CreateDirectory(Path.GetDirectoryName(partial)); File.WriteAllText(partial, "partial");
                    File.WriteAllText(Path.Combine(steam, "steamapps", "downloading", "state_4732690_4732691.patch"), "patch");
                    File.WriteAllText(Path.Combine(state.BridgeDirectory, "Endfield.exe"), "international entry");
                    string summary = service.Sync(state, updated, exe);
                    var acf = KeyValues.Child(KeyValues.Parse(File.ReadAllText(manifest)), "AppState");
                    Check(KeyValues.String(acf, "buildid") == "456" && KeyValues.String(acf, "StateFlags") == "4" && KeyValues.String(KeyValues.Child(KeyValues.Child(acf, "InstalledDepots"), "4732691"), "manifest") == "654", "sync points manifest at latest public build");
                    Check(KeyValues.String(acf, "installdir") == "Endfield Steam CN Bridge", "sync keeps bridge install directory");
                    Check(!Directory.Exists(Path.GetDirectoryName(partial)) && Directory.GetFiles(Path.Combine(steam, "steamapps", "downloading")).Length == 0, "sync drops partial international download");
                    Check(File.ReadAllBytes(Path.Combine(state.BridgeDirectory, "Endfield.exe")).SequenceEqual(File.ReadAllBytes(exe)) && summary.Contains("修复"), "sync repairs overwritten bridge entry");
                    Check(!InstallFiles.UpdatePending(state, exe, updated), "synced bridge is up to date");
                    Check(!InstallFiles.UpdateQueued(manifest, out target), "watcher stops after sync");
                    File.WriteAllText(manifest, "\"AppState\" { \"installdir\" \"External game\" }");
                    Throws(() => service.Sync(state, updated, exe), "sync refuses externally changed manifest");
                    File.Copy(state.ManagedManifestBackup, manifest, true);
                    service.Restore(state); service.FinishRestore();
                    Check(!File.Exists(manifest) && !Directory.Exists(state.BridgeDirectory), "restore after sync removes bridge");
                }
                Console.WriteLine("ALL " + count + " CHECKS PASSED"); return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
            finally
            {
                string full = Path.GetFullPath(root);
                if (full.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) && Path.GetFileName(full).StartsWith("EndfieldBridge-tests-")) Directory.Delete(full, true);
            }
        }
        private static void ChannelTests(string root)
        {
            Check(GameChannel.Get(App.Json.Deserialize<RuntimeConfig>("{\"Launcher\":\"legacy\"}").ChannelId) == GameChannel.Official, "legacy config defaults to official server");
            var games = new Dictionary<string, string>(); var launchers = new Dictionary<string, string>();
            foreach (var channel in new[] { GameChannel.Official, GameChannel.Bilibili })
            {
                string folder = Path.Combine(root, channel.Id), launcher = Path.Combine(folder, "Launcher.exe"), gameRoot = Path.Combine(folder, "games", "Arknights Endfield");
                Directory.CreateDirectory(gameRoot); File.WriteAllText(launcher, "MZ public-build-marker/" + channel.LauncherCode);
                byte[] pe = new byte[256]; pe[0] = 0x4d; pe[1] = 0x5a; pe[0x3c] = 0x80; pe[0x80] = 0x50; pe[0x81] = 0x45; pe[0x84] = 0x64; pe[0x85] = 0x86;
                string game = Path.Combine(gameRoot, "Endfield.exe"); File.WriteAllBytes(game, pe);
                File.WriteAllText(Path.Combine(gameRoot, "UnityPlayer.dll"), "fixture");
                Directory.CreateDirectory(Path.Combine(gameRoot, "Endfield_Data")); File.WriteAllText(Path.Combine(gameRoot, "Endfield_Data", "app.info"), "Hypergryph\nEndfield\n");
                Directory.CreateDirectory(Path.Combine(gameRoot, "U8Data", "config")); File.WriteAllText(Path.Combine(gameRoot, "U8Data", "config", "config.gryph"), "fixture");
                File.WriteAllText(Path.Combine(gameRoot, "u8_channel.dll"), "MZ/" + channel.SdkMarker);
                games[channel.Id] = game; launchers[channel.Id] = launcher;
                bool ready; string status = Detection.ClientStatus(launcher, game, channel.Id, out ready);
                Check(ready, channel.Id + " launcher and game match without official-only SDK files");
                string wrong = channel == GameChannel.Official ? "bilibili" : "official";
                Detection.ClientStatus(launcher, game, wrong, out ready); Check(!ready, "reject wrong server selection for " + channel.Id);
                Detection.ClientStatus(launcher, null, channel.Id, out ready); Check(!ready, "launcher-only install cannot enable " + channel.Id);
                string prefix = new Uri(Path.Combine(folder, "1.6.0", "res", "web", "index.html")).AbsoluteUri;
                string fragment = "#?app_code=6LL0KJuqHBVz33WK&region=cn&is_game=true&channel=" + channel.Number + "&sub_channel=" + channel.Number + "&launcher_channel_name=" + channel.Id;
                Check(channel.MatchesPage(prefix + fragment, launcher), "accept exact local launcher page " + channel.Id);
                Check(!GameChannel.Get(wrong).MatchesPage(prefix + fragment, launcher), "reject other channel page " + channel.Id);
                Check(!channel.MatchesPage(prefix + fragment.Replace("app_code=6LL0KJuqHBVz33WK", "app_code=6LL0KJuqHBVz33WKsuffix"), launcher), "reject partial game identity " + channel.Id);
                Check(!channel.MatchesPage("https://example.invalid/res/web/index.html" + fragment, launcher), "reject remote launcher page " + channel.Id);
                Check(!channel.MatchesPage(prefix + fragment + "&channel=" + channel.Number, launcher), "reject duplicate channel parameters " + channel.Id);
                string foreign = new Uri(Path.Combine(root, "other-launcher", "res", "web", "index.html")).AbsoluteUri;
                Check(!channel.MatchesPage(foreign + fragment, launcher), "reject another launcher directory " + channel.Id);
            }
            bool matched;
            string arkRoot = Path.Combine(root, "arknights"), arkInfo = Path.Combine(arkRoot, "Arknights_Data", "app.info");
            Directory.CreateDirectory(Path.GetDirectoryName(arkInfo)); File.WriteAllText(arkInfo, "HyperGryph\nArknights\n");
            string arkGame = Path.Combine(arkRoot, "Arknights.exe"); File.WriteAllText(arkGame, "fixture"); File.WriteAllText(Path.Combine(arkRoot, "UnityPlayer.dll"), "fixture");
            Check(Detection.ValidArknights(arkGame), "detect Arknights native client");
            Check(!Detection.ValidArknights(games["official"]), "Endfield is not an Arknights client");
            Check(Detection.ArknightsReady(launchers["official"], arkGame), "Arknights uses official launcher");
            Check(!Detection.ArknightsReady(launchers["bilibili"], arkGame), "reject Bilibili launcher for official Arknights");
            Check(Detection.ArknightsReady(launchers["bilibili"], arkGame, "bilibili"), "Bilibili Arknights launcher");
            string arkOnly = Path.Combine(arkRoot, "bin", "Launcher.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(arkOnly));
            File.WriteAllText(arkOnly, "Ae1Pa3Oi2PRHpLAP");
            Check(Detection.ArknightsReady(arkOnly, arkGame, "bilibili"), "Arknights Bilibili dedicated launcher");
            Check(!Detection.ArknightsReady(arkOnly, arkGame, "official"), "reject dedicated Bilibili launcher for official");
            Check(GameChannel.IdentifyLauncher(arkOnly) == null, "dedicated launcher is not Endfield");
            File.WriteAllText(Path.Combine(arkRoot, "u8_channel.dll"), GameChannel.Official.SdkMarker);
            Check(!Detection.ArknightsReady(launchers["bilibili"], arkGame, "bilibili"), "reject mismatched Arknights SDK");
            Check(Detection.LauncherCommandPath("  \"" + arkOnly + "\" --url %1") == arkOnly, "quoted launcher protocol");
            Check(Detection.LauncherCommandPath(arkOnly + " %1") == arkOnly, "unquoted launcher protocol with spaces");
            Check(Detection.LauncherCommandPath(arkOnly + ".tmp") == null, "reject extra launcher extension");
            string sdkPath = Path.Combine(arkRoot, "u8_channel.dll");
            File.WriteAllText(arkOnly, "Ae1Pa3Oi2PRHpLAP", System.Text.Encoding.Unicode);
            File.WriteAllText(sdkPath, GameChannel.Bilibili.SdkMarker);
            File.WriteAllText(arkInfo, "HYPERGRYPH\narknights");
            Check(Detection.ArknightsReady(arkOnly, arkGame, "bilibili"), "wide dedicated code and mixed case metadata");
            string localArk = Path.Combine(arkRoot, "Launcher.exe");
            File.Copy(arkOnly, localArk);
            var found = new DetectionResult { ChannelId = "bilibili", Launcher = launchers["bilibili"] };
            Detection.ResolveArknights(found, GameChannel.Bilibili, null, null, arkGame);
            Check(found.ArknightsReady && found.ArknightsLauncher == localArk, "two B servers prefer game-local launcher");
            Detection.ResolveArknights(found, GameChannel.Bilibili, null, arkOnly, arkGame);
            Check(found.ArknightsReady && found.ArknightsLauncher == arkOnly && found.ArknightsGame == arkGame, "explicit launcher and client override automatic choices");
            File.WriteAllText(localArk, GameChannel.Official.LauncherCode);
            Check(Detection.ArknightsReady(arkOnly, arkGame, "bilibili"), "confirmed SDK wins over unrelated parent launcher");
            File.WriteAllText(sdkPath, GameChannel.Official.SdkMarker, System.Text.Encoding.Unicode);
            Check(!Detection.ArknightsReady(arkOnly, arkGame, "bilibili"), "reject wrong wide SDK");
            File.Delete(sdkPath);
            Check(!Detection.ArknightsReady(arkOnly, arkGame, "bilibili"), "ambiguous client retains parent check");
            File.Delete(localArk);
            File.WriteAllText(arkOnly, "unknown");
            Check(!Detection.ArknightsReady(arkOnly, arkGame, "bilibili"), "unknown launcher is not trusted by filename");
            foreach (var end in GameChannel.All) foreach (var ark in GameChannel.All)
            {
                var config = new RuntimeConfig { Launcher = launchers[end.Id], ChannelId = end.Id, Game = games[end.Id],
                    ArknightsLauncher = launchers[ark.Id], ArknightsChannelId = ark.Id, ArknightsGame = arkGame };
                var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
#if ARKNIGHTS_ONLY
                config.Game = config.Launcher = null;
                foreach (var id in new[] { "arknights" })
#else
                foreach (var id in new[] { "endfield", "arknights" })
#endif
                {
                    var copy = App.Json.Deserialize<RuntimeConfig>(App.Json.Serialize(config));
                    typeof(BridgeRuntime).GetField("Config", flags).SetValue(null, copy);
                    typeof(BridgeRuntime).GetMethod("SelectTarget", flags).Invoke(null, new object[] { id });
                    var expected = id == "endfield" ? end : ark;
                    Check(copy.ChannelId == expected.Id && copy.Launcher == launchers[expected.Id] &&
                        copy.Game == (id == "endfield" ? games[end.Id] : arkGame), "select " + id + " in " + end.Id + "/" + ark.Id);
                }
            }
            string arkPage = new Uri(Path.Combine(Path.GetDirectoryName(launchers["official"]), "1.6.0", "res", "web", "index.html")).AbsoluteUri +
                "#?app_code=ark-fixture&theme=arknights&region=cn&is_game=true&channel=1&sub_channel=1&launcher_channel_name=official";
            Check(GameChannel.Official.MatchesPage(arkPage, launchers["official"], "arknights"), "match local Arknights page");
            Check(!GameChannel.Official.MatchesPage(arkPage, launchers["official"]), "Arknights page cannot start Endfield");
            Check(!GameChannel.Official.MatchesPage(arkPage.Replace("theme=arknights", "theme=popucom"), launchers["official"], "arknights"), "reject other launcher game themes");
            Check(!GameChannel.Official.MatchesPage(arkPage.Replace("ark-fixture", "6LL0KJuqHBVz33WK"), launchers["official"], "arknights"), "reject Endfield identity on Arknights theme");
            Detection.ClientStatus(launchers["official"], games["bilibili"], "official", out matched); Check(!matched, "reject official launcher paired with bilibili game");
            Detection.ClientStatus(launchers["bilibili"], games["official"], "bilibili", out matched); Check(!matched, "reject bilibili launcher paired with official game");
        }
        private static void DetectionAutoFillTests(string root)
        {
            foreach (var channel in GameChannel.All)
            {
                string folder = Path.Combine(root, "auto-fill 中文 空格 " + channel.Id);
                Directory.CreateDirectory(folder);
                string launcher = Path.Combine(folder, "Launcher.exe");
                File.WriteAllText(launcher, "MZ public-build-marker/" + channel.LauncherCode);
                Check(Detection.DetectGameFromLauncher(launcher) == null, "launcher without game falls back to manual selection " + channel.Id);
                string newer = BuildAutoFillGame(Path.Combine(folder, "games", "Endfield Game"), channel);
                Check(Detection.DetectGameFromLauncher(launcher) == newer, "detect alternate install layout with Unicode and spaces " + channel.Id);
                string legacy = BuildAutoFillGame(Path.Combine(folder, "games", "Arknights Endfield"), channel);
                Check(Detection.DetectGameFromLauncher(launcher) == legacy, "prefer existing legacy layout when both valid " + channel.Id);
                File.Delete(Path.Combine(Path.GetDirectoryName(legacy), "UnityPlayer.dll"));
                Check(Detection.DetectGameFromLauncher(launcher) == newer, "skip incomplete client and try alternate layout " + channel.Id);
                var other = channel.Id == "official" ? GameChannel.Bilibili : GameChannel.Official;
                BuildAutoFillGame(Path.GetDirectoryName(legacy), other);
                Check(Detection.DetectGameFromLauncher(launcher) == newer, "skip wrong server before matching alternate layout " + channel.Id);
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(newer), "u8_channel.dll"), "MZ/" + other.SdkMarker);
                Check(Detection.DetectGameFromLauncher(launcher) == null, "never auto-fill a different server client " + channel.Id);
                BuildAutoFillGame(Path.GetDirectoryName(newer), channel);
                string manual = BuildAutoFillGame(Path.Combine(folder, "manual location"), channel);
                Check(Detection.ResolveGame(manual, newer, true, launcher) == manual, "preserve manual game path " + channel.Id);
                Check(Detection.ResolveGame(null, manual, true, launcher) == manual, "preserve valid saved game path " + channel.Id);
                Check(Detection.ResolveGame(null, manual, false, launcher) == newer, "ignore saved path when switching server " + channel.Id);
                Check(Detection.ResolveGame(" ", null, true, launcher) == newer, "blank input allows automatic detection " + channel.Id);
                Check(Detection.ResolveGame(null, "missing.exe", true, launcher) == newer, "stale saved file falls back to detection " + channel.Id);
                Check(Detection.ResolveGame("selected-but-invalid.exe", null, true, launcher) == "selected-but-invalid.exe", "retain explicit invalid selection for UI validation " + channel.Id);
            }
            Check(Detection.DetectGameFromLauncher(null) == null, "missing launcher remains a manual selection");
        }
        private static string BuildAutoFillGame(string folder, GameChannel channel)
        {
            Directory.CreateDirectory(folder);
            byte[] pe = new byte[256]; pe[0] = 0x4d; pe[1] = 0x5a; pe[0x3c] = 0x80; pe[0x80] = 0x50; pe[0x81] = 0x45; pe[0x84] = 0x64; pe[0x85] = 0x86;
            string game = Path.Combine(folder, "Endfield.exe"); File.WriteAllBytes(game, pe);
            File.WriteAllText(Path.Combine(folder, "UnityPlayer.dll"), "fixture");
            Directory.CreateDirectory(Path.Combine(folder, "Endfield_Data")); File.WriteAllText(Path.Combine(folder, "Endfield_Data", "app.info"), "Hypergryph\nEndfield\n");
            Directory.CreateDirectory(Path.Combine(folder, "U8Data", "config")); File.WriteAllText(Path.Combine(folder, "U8Data", "config", "config.gryph"), "fixture");
            File.WriteAllText(Path.Combine(folder, "u8_channel.dll"), "MZ/" + channel.SdkMarker);
            return game;
        }
        private static int SchedulerSmoke(string mediumLauncher)
        {
            string root = Path.Combine(Path.GetTempPath(), "Bridge任务 空格 & " + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string name = App.TaskName + "-Test-" + Guid.NewGuid().ToString("N");
            string marker = Path.Combine(root, "ran.txt"), script = Path.Combine(root, "run.vbs");
            File.WriteAllText(script, "Set f = CreateObject(\"Scripting.FileSystemObject\").CreateTextFile(\"" + marker.Replace("\"", "\"\"") + "\", True)\r\nf.Write \"ok\"\r\nf.Close", Encoding.Unicode);
            string xml = InstallService.AssistantTaskXml(Path.Combine(Environment.SystemDirectory, "wscript.exe"), root)
                .Replace("<Arguments>--assist</Arguments>", "<Arguments>" + System.Security.SecurityElement.Escape("//B //NoLogo " + Arguments.Quote(script)) + "</Arguments>");
            try
            {
                ScheduledTasks.Register(name, xml);
                ScheduledTasks.Register(name, xml);
                Check(true, "native task create/update accepts Unicode, spaces and XML-sensitive paths");
                if (mediumLauncher == null) ScheduledTasks.Run(name);
                else {
                    using(var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(mediumLauncher,
                        "--start-medium " + Arguments.Quote(System.Reflection.Assembly.GetExecutingAssembly().Location) + " --run-task " + Arguments.Quote(name)) { UseShellExecute = false, CreateNoWindow = true })) process.WaitForExit();
                }
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while(!File.Exists(marker) && DateTime.UtcNow < deadline) System.Threading.Thread.Sleep(100);
                Check(File.Exists(marker), "native task Run executes the registered helper" + (mediumLauncher == null ? "" : " from a Medium process"));
                ScheduledTasks.Delete(name); ScheduledTasks.Delete(name);
                Check(true, "native task delete treats only missing task as already deleted");
                bool specific = false;
                try { ScheduledTasks.Register(name, "<invalid/>"); }
                catch(InvalidOperationException error) { specific = error.InnerException is System.Runtime.InteropServices.COMException && error.Message.Contains("0x800"); Console.WriteLine(error.Message); }
                Check(specific, "task API failure keeps exact system HRESULT in displayed message");
                return 0;
            }
            finally { ScheduledTasks.Delete(name); Directory.Delete(root, true); }
        }
        private static void WindowsSettingsTests(string root)
        {
            Check(App.Json.Deserialize<Installation>("{\"Version\":\"0.2.3\"}").SteamCompatibility == null, "old installation record remains readable");
            Check(!App.Json.Deserialize<BridgeRuntime.Request>("{\"Pid\":42}").Delegated, "old requests retain direct elevated launch");
            var request = new BridgeRuntime.Request { Delegated = true, GameId = "endfield", Pid = 42, StartTicks = 1234, Id = "session", SteamEnvironment = new Dictionary<string,string> { {"SteamAppId", "4732690"} } };
            var restored = App.Json.Deserialize<BridgeRuntime.Request>(App.Json.Serialize(request));
            Check(restored.Delegated && restored.Pid == 42 && restored.StartTicks == 1234 && restored.SteamEnvironment["SteamAppId"] == "4732690", "delegated handoff retains session owner and Steam environment");
            Check(SteamWindowsSettings.MayRestore("RUNASADMIN", "RUNASADMIN", null), "restore owned legacy administrator setting");
            Check(!SteamWindowsSettings.MayRestore("RUNASADMIN HIGHDPIAWARE", "RUNASADMIN", null), "preserve later manual compatibility edits");
            string fixtureExe = Path.Combine(root, "legacy Steam", "steam.exe");
            const string layers = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
            var changes = new List<SteamCompatibilityChange> { new SteamCompatibilityChange { Executable = fixtureExe, Original = "~ WIN7RTM HIGHDPIAWARE", Applied = "RUNASADMIN", OriginalKind = 1 } };
            using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(layers))
            {
                try
                {
                    key.SetValue(fixtureExe, "RUNASADMIN");
                    SteamWindowsSettings.RestoreCompatibility(changes, delegate { });
                    Check((string)key.GetValue(fixtureExe) == "~ WIN7RTM HIGHDPIAWARE", "restore exact original legacy compatibility");
                    changes[0].Original = null;
                    key.SetValue(fixtureExe, "RUNASADMIN");
                    SteamWindowsSettings.RestoreCompatibility(changes, delegate { });
                    Check(key.GetValue(fixtureExe) == null, "remove legacy value when originally absent");
                    key.SetValue(fixtureExe, "RUNASADMIN HIGHDPIAWARE");
                    SteamWindowsSettings.RestoreCompatibility(changes, delegate { });
                    Check((string)key.GetValue(fixtureExe) == "RUNASADMIN HIGHDPIAWARE", "keep user's later registry edits");
                }
                finally { key.DeleteValue(fixtureExe, false); }
            }
        }
    }
}
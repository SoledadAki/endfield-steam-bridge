using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace EndfieldSteamBridge
{
    internal static class Detection
    {
        public static string FindSteam()
        {
            // SteamPath can point at a leftover install after Steam was moved; the running client is authoritative.
            foreach (var process in System.Diagnostics.Process.GetProcessesByName("steam"))
                using (process)
                {
                    try { string exe = process.MainModule.FileName; if (File.Exists(exe)) return Path.GetDirectoryName(Path.GetFullPath(exe)); }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (InvalidOperationException) { }
                }
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
            {
                string path = key == null ? null : Convert.ToString(key.GetValue("SteamPath"));
                if (!String.IsNullOrEmpty(path) && File.Exists(Path.Combine(path, "steam.exe"))) return Path.GetFullPath(path);
            }
            throw App.WithHint(new InvalidOperationException("请先安装并登录 Steam。"));
        }
        public static List<string> Libraries(string steam)
        {
            var paths = new List<string> { steam };
            string file = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            if (File.Exists(file))
            {
                var folders = KeyValues.Child(KeyValues.Parse(File.ReadAllText(file)), "libraryfolders");
                if (folders != null) foreach (var folder in folders)
                {
                    uint id; if (!UInt32.TryParse(folder.Key, out id)) continue;
                    string path = KeyValues.String(folder.Value as Dictionary<string, object>, "path") ?? folder.Value as string;
                    if (!String.IsNullOrEmpty(path) && Directory.Exists(path) && !paths.Exists(p => Same(p, path))) paths.Add(Path.GetFullPath(path));
                }
            }
            return paths;
        }
        public static Metadata ReadAppInfo(string steam)
        {
            string file = Path.Combine(steam, "appcache", "appinfo.vdf");
            var shards = KeyValues.AppInfoShards(steam); // 分片文件名不可靠，逐个尝试
            var sources = new List<string>(shards);
            if (File.Exists(file))
            {
                // After switching Steam between stable and beta the other format's cache stays behind; read the newer one.
                DateTime shardTime = shards.Count == 0 ? DateTime.MinValue : File.GetLastWriteTimeUtc(shards[0]);
                if (shardTime > File.GetLastWriteTimeUtc(file)) sources.Add(null); else sources.Insert(0, null);
            }
            var errors = new List<Exception>();
            foreach (string source in sources)
            {
                try { return source == null ? KeyValues.ReadAppInfo(file) : KeyValues.ReadAppInfoShard(source); }
                catch (FileNotFoundException error) { errors.Add(error); }
                catch (InvalidDataException error) { errors.Add(error); }
            }
            var missing = errors.OfType<FileNotFoundException>().FirstOrDefault();
            string message = missing != null ? missing.Message : errors.Count > 0 ? errors[0].Message
                : "Steam 尚未生成游戏元数据缓存：" + file + "。请在 Steam 中打开终末地的库页面，完全退出 Steam 后重新打开，再重试。";
            throw App.WithHint(new FileNotFoundException(message + "\n\n" + AppInfoDiagnostics(steam), file, missing ?? (errors.Count > 0 ? errors[0] : null)),
                "请在 Steam 游戏库打开《终末地》页面，再重新检测。");
        }
        // Keep cache details available for diagnostics.
        internal static string AppInfoDiagnostics(string steam)
        {
            string cache = Path.Combine(steam, "appcache"), listing;
            try { listing = Directory.Exists(cache) ? String.Join("、", Directory.GetFileSystemEntries(cache).Select(Path.GetFileName).Take(12)) : "目录不存在"; }
            catch (Exception error) { listing = "无法读取（" + error.Message + "）"; }
            string shardDir = Path.Combine(cache, "appinfo"), shards;
            try
            {
                string[] files = Directory.Exists(shardDir) ? Directory.GetFiles(shardDir, "appinfo_*.vdf") : new string[0];
                shards = files.Length + " 个分片" + (files.Length == 0 ? "" : "（" + string.Join("、", files.Take(6).Select(Path.GetFileName)) + "）");
            }
            catch (Exception error) { shards = "无法读取（" + error.Message + "）"; }
            var registered = new List<string>();
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                if (key != null) registered.Add("SteamPath=" + key.GetValue("SteamPath"));
            foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
                using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                using (var key = root.OpenSubKey(@"SOFTWARE\Valve\Steam"))
                    if (key != null && key.GetValue("InstallPath") != null) registered.Add("InstallPath=" + key.GetValue("InstallPath"));
            return "诊断信息：appcache 内容：" + (listing.Length == 0 ? "空" : listing) +
                "；appinfo 目录：" + (Directory.Exists(cache) ? shards : "无 appcache") +
                "；Steam 测试版：" + (File.Exists(Path.Combine(steam, "package", "beta")) ? "是" : "否") +
                "；注册表：" + (registered.Count == 0 ? "无" : String.Join("，", registered.Distinct()));
        }
        public static bool Same(string a, string b) { return a != null && b != null && String.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
        private const string ArkBiliCode = "Ae1Pa3Oi2PRHpLAP";
        private static string IdentifyArkLauncher(string path)
        {
            return GameChannel.IdentifyLauncher(path) ??
                (ValidLauncher(path) && GameChannel.HasMarker(path, ArkBiliCode) ? GameChannel.Bilibili.Id : null);
        }
        private static string RegisteredLauncher(GameChannel channel, string code)
        {
            using (var key = Registry.ClassesRoot.OpenSubKey(@"hypergryphlauncher-" + code + @"\shell\open\command"))
            {
                string value = key == null ? "" : Convert.ToString(key.GetValue(""));
                if (value.StartsWith("\""))
                {
                    int end = value.IndexOf('"', 1);
                    if (end > 1) {
                        string path = value.Substring(1, end - 1);
                        string id = code == ArkBiliCode ? IdentifyArkLauncher(path) : GameChannel.IdentifyLauncher(path);
                        if (id == channel.Id) return path;
                    }
                }
            }
            return null;
        }
        public static string FindLauncher(string channelId)
        {
            var channel = GameChannel.Get(channelId);
            string registered = RegisteredLauncher(channel, channel.LauncherCode);
            if (registered != null) return registered;
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                    using (var root = RegistryKey.OpenBaseKey(hive, view))
                    using (var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                    {
                        if (key == null) continue;
                        foreach (string name in key.GetSubKeyNames()) using (var item = key.OpenSubKey(name))
                        {
                            if (item == null || Convert.ToString(item.GetValue("DisplayName")) != "鹰角启动器") continue;
                            string location = Convert.ToString(item.GetValue("InstallLocation"));
                            if (!String.IsNullOrEmpty(location))
                            {
                                string candidate = Path.Combine(location, "Launcher.exe");
                                if (GameChannel.IdentifyLauncher(candidate) == channel.Id) return candidate;
                            }
                        }
                    }
            return null;
        }
        public static bool ValidLauncher(string path)
        { return !String.IsNullOrEmpty(path) && File.Exists(path) && Path.GetFileName(path).Equals("Launcher.exe", StringComparison.OrdinalIgnoreCase); }
        public static bool ValidGame(string path)
        {
            try { return ValidGameFiles(path); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
        private static bool ValidGameFiles(string path)
        {
            if (String.IsNullOrEmpty(path) || !File.Exists(path) || !Path.GetFileName(path).Equals("Endfield.exe", StringComparison.OrdinalIgnoreCase)) return false;
            string root = Path.GetDirectoryName(path);
            if (!File.Exists(Path.Combine(root, "UnityPlayer.dll")) || !File.Exists(Path.Combine(root, "Endfield_Data", "app.info")) ||
                !File.Exists(Path.Combine(root, "U8Data", "config", "config.gryph")) || !File.Exists(Path.Combine(root, "u8_channel.dll"))) return false;
            string info = File.ReadAllText(Path.Combine(root, "Endfield_Data", "app.info"));
            if (!info.Contains("Hypergryph") || !info.Contains("Endfield")) return false;
            using (var r = new BinaryReader(File.OpenRead(path)))
            {
                if (r.BaseStream.Length < 64 || r.ReadUInt16() != 0x5a4d) return false;
                r.BaseStream.Position = 0x3c; int offset = r.ReadInt32();
                if (offset < 64 || offset + 6 > r.BaseStream.Length) return false;
                r.BaseStream.Position = offset; return r.ReadUInt32() == 0x4550 && r.ReadUInt16() == 0x8664;
            }
        }
        public static string ClientStatus(string launcher, string game, string channelId, out bool ready)
        {
            var channel = GameChannel.Get(channelId); ready = false;
            if (!ValidLauncher(launcher)) return "未找到" + channel.Name + "启动器，请手动选择 Launcher.exe";
            string launcherChannel = GameChannel.IdentifyLauncher(launcher);
            if (launcherChannel != channel.Id) return launcherChannel == null ? "请选择" + channel.Name + "启动器" : "区服不符，请选择" + channel.Name + "启动器";
            if (!ValidGame(game)) return "请安装" + channel.Name + "游戏或选择安装位置";
            string gameChannel = GameChannel.IdentifyGame(game);
            if (gameChannel != channel.Id) return gameChannel == null ? "请在启动器中检查游戏文件" : "区服不符，请选择" + channel.Name + "客户端";
            ready = true; return channel.Name + "启动器与客户端匹配 · 文件结构可用";
        }
        // Adapted from aflyhorse's PR #3:
        // https://github.com/SoledadAki/endfield-steam-bridge/pull/3
        internal static string DetectGameFromLauncher(string launcher)
        {
            if (!ValidLauncher(launcher)) return null;
            try
            {
                string channel = GameChannel.IdentifyLauncher(launcher);
                if (channel == null) return null;
                string root = Path.GetDirectoryName(Path.GetFullPath(launcher));
                foreach (string folder in new[] { "Arknights Endfield", "Endfield Game" })
                {
                    string candidate = Path.Combine(root, "games", folder, "Endfield.exe");
                    if (ValidGame(candidate) && GameChannel.IdentifyGame(candidate) == channel) return candidate;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (System.Security.SecurityException) { }
            return null;
        }
        internal static string ResolveGame(string providedGame, string configGame, bool sameChannel, string launcher)
        {
            // An explicit selection wins, so the UI can explain invalid files
            // instead of silently replacing the user's chosen path.
            if (!String.IsNullOrWhiteSpace(providedGame)) return providedGame;
            if (sameChannel && ValidGame(configGame)) return configGame;
            return DetectGameFromLauncher(launcher);
        }
        private static bool UpdatePending(Installation state, string steam)
        {
            if (state == null || state.Phase != "enabled") return false;
            Metadata latest = null;
            try { latest = ReadAppInfo(steam); }
            catch (IOException) { }
            catch (InvalidDataException) { }
            try { return InstallFiles.UpdatePending(state, App.FrontendExe, latest); }
            catch (IOException) { return false; }
            catch (InvalidDataException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
        internal static RuntimeConfig SavedPaths(string path)
        {
            if (!File.Exists(path)) return null;
            try {
                var config = App.Load<RuntimeConfig>(path);
                if (config == null) return null;
                GameChannel.Get(config.ChannelId);
#if DUAL_GAME
                GameChannel.Get(config.ArknightsChannelId);
#endif
                return config;
            }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (InvalidDataException) { return null; }
            catch (FormatException) { return null; }
        }
        public static DetectionResult Scan(string launcher, string game, string channelId = null, string arkId = null, string arkLauncher = null, string arkGame = null)
        {
            var result = new DetectionResult();
            try
            {
                GameChannel.RequireSupported(channelId);
                if (File.Exists(App.StatePath)) result.Installation = App.Load<Installation>(App.StatePath);
                result.SteamRoot = FindSteam(); result.Account = SteamAccount.ProbeIsolated(result.SteamRoot);
                RuntimeConfig config = SavedPaths(App.ConfigPath);
                var channel = GameChannel.Get(channelId); result.ChannelId = channel.Id;
                bool sameChannel = config != null && (String.IsNullOrEmpty(config.ChannelId) || config.ChannelId == channel.Id);
                result.Launcher = launcher ?? (sameChannel && ValidLauncher(config.Launcher) ? config.Launcher : FindLauncher(channel.Id));
                result.Game = ResolveGame(game, config == null ? null : config.Game, sameChannel, result.Launcher);
                result.GameStatus = ClientStatus(result.Launcher, result.Game, channel.Id, out result.ClientReady);
                result.UpdatePending = UpdatePending(result.Installation, result.SteamRoot);
                var ark = GameChannel.Get(arkId);
                result.ArknightsChannelId = ark.Id;
                bool reuse = config != null && GameChannel.Get(config.ArknightsChannelId) == ark;
                result.ArknightsLauncher = arkLauncher ?? (reuse && IdentifyArkLauncher(config.ArknightsLauncher) == ark.Id
                    ? config.ArknightsLauncher : channel == ark && ValidLauncher(result.Launcher) ? result.Launcher :
                        (ark == GameChannel.Bilibili ? RegisteredLauncher(ark, ArkBiliCode) : null) ?? FindLauncher(ark.Id));
                result.ArknightsGame = arkGame ?? (reuse ? config.ArknightsGame : null);
                if (arkGame == null && !ValidArknights(result.ArknightsGame) && result.ArknightsLauncher != null)
                {
                    string candidate = Path.Combine(Path.GetDirectoryName(result.ArknightsLauncher), "games", "Arknights", "Arknights.exe");
                    result.ArknightsGame = ValidArknights(candidate) ? candidate : null;
                }
                result.ArknightsReady = ArknightsReady(result.ArknightsLauncher, result.ArknightsGame, ark.Id);
            }
            catch (Exception e) { result.Error = App.UserMessage(e); }
            return result;
        }
        internal static bool ValidArknights(string path)
        {
            if (String.IsNullOrEmpty(path) || !File.Exists(path) || !Path.GetFileName(path).Equals("Arknights.exe", StringComparison.OrdinalIgnoreCase)) return false;
            string root = Path.GetDirectoryName(path), info = Path.Combine(root, "Arknights_Data", "app.info");
            if (!File.Exists(info) || !File.Exists(Path.Combine(root, "UnityPlayer.dll"))) return false;
            string text = File.ReadAllText(info);
            return text.IndexOf("Hypergryph", StringComparison.OrdinalIgnoreCase) >= 0 && text.Contains("Arknights");
        }
        internal static bool ArknightsReady(string launcher, string game, string channelId = null)
        {
            var channel = GameChannel.Get(channelId);
            if (IdentifyArkLauncher(launcher) != channel.Id || !ValidArknights(game)) return false;
            string folder = Path.GetDirectoryName(game);
            string sdk = Path.Combine(folder, "u8_channel.dll");
            foreach (var other in GameChannel.All)
                if (other != channel && GameChannel.HasMarker(sdk, other.SdkMarker)) return false;
            for (int i = 0; i < 4 && folder != null; i++, folder = Path.GetDirectoryName(folder))
            {
                string id = IdentifyArkLauncher(Path.Combine(folder, "Launcher.exe"));
                if (id != null) return id == channel.Id;
            }
            return true;
        }
    }
}

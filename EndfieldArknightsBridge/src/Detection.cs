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
            if (!ValidLauncher(path)) return null;
            string known = GameChannel.IdentifyLauncher(path);
            if (known != null) return known;
            if (GameChannel.HasMarker(path, ArkBiliCode) || HasWideMarker(path, ArkBiliCode)) return GameChannel.Bilibili.Id;
            foreach (var channel in GameChannel.All)
                if (HasWideMarker(path, channel.LauncherCode)) return channel.Id;
            return null;
        }
        private static bool HasWideMarker(string path, string marker)
        {
            return GameChannel.HasBytes(path, System.Text.Encoding.Unicode.GetBytes(marker));
        }
        private static string RegisteredLauncher(GameChannel channel, string code)
        {
            using (var key = Registry.ClassesRoot.OpenSubKey(@"hypergryphlauncher-" + code + @"\shell\open\command"))
            {
                string command = key == null ? "" : Convert.ToString(key.GetValue(""));
                string path = LauncherCommandPath(command);
                string id = code == ArkBiliCode ? IdentifyArkLauncher(path) : GameChannel.IdentifyLauncher(path);
                if (id == channel.Id) return path;
            }
            return null;
        }
        internal static string LauncherCommandPath(string command)
        {
            // Parse only the executable. Never forward registration arguments to the launcher.
            string value = (command ?? "").Trim();
            if (value.StartsWith("\""))
            {
                int end = value.IndexOf('"', 1);
                return end > 1 ? value.Substring(1, end - 1) : null;
            }
            const string suffix = @"\Launcher.exe";
            int index = value.IndexOf(suffix, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return null;
            int length = index + suffix.Length;
            return length == value.Length || Char.IsWhiteSpace(value[length]) ? value.Substring(0, length) : null;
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
#if ARKNIGHTS_ONLY
                arkId = arkId ?? channelId;
                result.ChannelId = GameChannel.Get(arkId).Id;
                result.ClientReady = true; // No Endfield installation is required.
#else
                var channel = GameChannel.Get(channelId); result.ChannelId = channel.Id;
                bool sameChannel = config != null && (String.IsNullOrEmpty(config.ChannelId) || config.ChannelId == channel.Id);
                result.Launcher = launcher ?? (sameChannel && ValidLauncher(config.Launcher) ? config.Launcher : FindLauncher(channel.Id));
                result.Game = ResolveGame(game, config == null ? null : config.Game, sameChannel, result.Launcher);
                result.GameStatus = ClientStatus(result.Launcher, result.Game, channel.Id, out result.ClientReady);
#endif
                result.UpdatePending = UpdatePending(result.Installation, result.SteamRoot);
                ResolveArknights(result, GameChannel.Get(arkId), config, arkLauncher, arkGame);
            }
            catch (Exception e) { result.Error = App.UserMessage(e); }
            return result;
        }
        private static string NearbyLauncher(string game)
        {
            if (String.IsNullOrEmpty(game)) return null;
            string folder = Path.GetDirectoryName(game);
            for (int i = 0; i < 4 && folder != null; i++, folder = Path.GetDirectoryName(folder))
            {
                string candidate = Path.Combine(folder, "Launcher.exe");
                if (IdentifyArkLauncher(candidate) != null) return candidate;
            }
            return null;
        }
        internal static void ResolveArknights(DetectionResult result, GameChannel ark, RuntimeConfig config,
            string launcher, string game)
        {
            result.ArknightsChannelId = ark.Id;
            bool reuse = config != null && GameChannel.Get(config.ArknightsChannelId) == ark;
            string saved = reuse ? config.ArknightsLauncher : null;
            if (game == null && reuse && ValidArknights(config.ArknightsGame) &&
                (launcher == null || Same(launcher, saved))) game = config.ArknightsGame;
            if (launcher == null)
            {
                string local = NearbyLauncher(game);
                if (local != null && IdentifyArkLauncher(local) == ark.Id) launcher = local;
                // Prefer the dedicated registration over a shared Endfield path, even on two B accounts.
                if (launcher == null && ark == GameChannel.Bilibili) launcher = RegisteredLauncher(ark, ArkBiliCode);
                if (launcher == null && IdentifyArkLauncher(saved) == ark.Id) launcher = saved;
                if (launcher == null && result.ChannelId == ark.Id && IdentifyArkLauncher(result.Launcher) == ark.Id)
                    launcher = result.Launcher;
                if (launcher == null) launcher = FindLauncher(ark.Id);
            }
            if (game == null && ValidLauncher(launcher))
            {
                string candidate = Path.Combine(Path.GetDirectoryName(launcher), "games", "Arknights", "Arknights.exe");
                if (ValidArknights(candidate)) game = candidate;
            }
            result.ArknightsLauncher = launcher;
            result.ArknightsGame = game;
            result.ArknightsStatus = ArknightsError(launcher, game, ark.Id);
            result.ArknightsReady = result.ArknightsStatus == null;
        }
        internal static bool ValidArknights(string path)
        {
            if (String.IsNullOrEmpty(path) || !File.Exists(path) || !Path.GetFileName(path).Equals("Arknights.exe", StringComparison.OrdinalIgnoreCase)) return false;
            string root = Path.GetDirectoryName(path), info = Path.Combine(root, "Arknights_Data", "app.info");
            if (!File.Exists(info) || !File.Exists(Path.Combine(root, "UnityPlayer.dll"))) return false;
            string text = File.ReadAllText(info);
            return text.IndexOf("Hypergryph", StringComparison.OrdinalIgnoreCase) >= 0 &&
                text.IndexOf("Arknights", StringComparison.OrdinalIgnoreCase) >= 0 &&
                text.IndexOf("Endfield", StringComparison.OrdinalIgnoreCase) < 0;
        }
        internal static bool ArknightsReady(string launcher, string game, string channelId = null)
        {
            return ArknightsError(launcher, game, channelId) == null;
        }
        internal static string ArknightsError(string launcher, string game, string channelId)
        {
            var channel = GameChannel.Get(channelId);
            if (!ValidLauncher(launcher)) return "请选择明日方舟启动器 Launcher.exe。";
            string id = IdentifyArkLauncher(launcher);
            if (id == null) return "无法识别明日方舟启动器，请选择安装目录里的 Launcher.exe。";
            if (id != channel.Id) return "明日方舟启动器是" + GameChannel.Get(id).Name + "，请核对区服。";
            if (!File.Exists(game)) return "请选择明日方舟客户端 Arknights.exe。";
            if (!ValidArknights(game)) return "未识别到完整的明日方舟客户端，请核对路径或修复游戏。";
            string sdk = Path.Combine(Path.GetDirectoryName(game), "u8_channel.dll");
            bool matching = GameChannel.HasMarker(sdk, channel.SdkMarker) || HasWideMarker(sdk, channel.SdkMarker);
            foreach (var other in GameChannel.All)
                if (other != channel && (GameChannel.HasMarker(sdk, other.SdkMarker) || HasWideMarker(sdk, other.SdkMarker)))
                    return "明日方舟客户端与所选区服不符，请核对客户端。";
            // A client SDK is stronger evidence than an unrelated launcher in an ancestor folder.
            if (!matching)
            {
                string nearby = NearbyLauncher(game);
                if (nearby != null && !Same(nearby, launcher))
                {
                    string nearbyId = IdentifyArkLauncher(nearby);
                    if (nearbyId != null && nearbyId != channel.Id) return "明日方舟安装目录中的启动器与所选区服不符。";
                }
            }
            return null;
        }
    }
}

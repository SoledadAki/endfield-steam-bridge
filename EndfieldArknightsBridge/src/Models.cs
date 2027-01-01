using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace EndfieldSteamBridge
{
    internal static class App
    {
        // Keep technical details on the original exception, not in the dialog.
        internal static Exception WithHint(Exception error, string hint = null)
        {
            error.Data["BridgeHint"] = hint ?? error.Message;
            return error;
        }
        internal static string UserMessage(Exception error)
        {
            string hint = error.Data["BridgeHint"] as string;
            if (!String.IsNullOrWhiteSpace(hint)) return hint;
            if (error is UnauthorizedAccessException || error.HResult == unchecked((int)0x80070005))
                return "权限不足，请以管理员身份运行本工具。";
            if (error is FileNotFoundException || error is DirectoryNotFoundException)
                return "找不到文件，请检查安装位置。";
            if (error is IOException) return "无法读写文件，请检查文件是否被占用。";
            if (error is TimeoutException) return "等待超时，请重试。";
            return "请重试。若仍未成功，请反馈出错前的操作。";
        }
        public const string Version = "0.3.5";
        public const uint AppId = 4732690;
        public static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        public static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EndfieldSteamBridge");
        public static readonly string StatePath = Path.Combine(Home, "installation.json");
        public static readonly string ConfigPath = Path.Combine(Home, "runtime.json");
        public static readonly string RuntimeExe = Path.Combine(Home, "app", "EndfieldSteamBridge.exe");
        public static readonly string FrontendExe = Path.Combine(Home, "app", "EndfieldBridge.exe");

        public static string TaskName { get { return "EndfieldSteamBridge-" + System.Security.Principal.WindowsIdentity.GetCurrent().User.Value; } }
        public static void Save(string path, object value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                File.WriteAllText(temp, Json.Serialize(value), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
            } finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        public static void ExtractFrontend()
        {
            using (var resource = typeof(App).Assembly.GetManifestResourceStream("EndfieldSteamBridge.Frontend"))
            {
                if (resource == null) throw App.WithHint(new InvalidDataException("程序文件不完整，请重新下载。"));
                Directory.CreateDirectory(Path.GetDirectoryName(FrontendExe));
                using (var output = File.Create(FrontendExe)) resource.CopyTo(output);
            }
        }
        public static T Load<T>(string path) { return Json.Deserialize<T>(File.ReadAllText(path)); }
    }
    public sealed class RuntimeConfig
    {
        public string ArknightsChannelId { get; set; }
        public string ArknightsLauncher { get; set; }
        public string ArknightsGame { get; set; }
        public string ChannelId { get; set; }
        public string Launcher { get; set; }
        public string Game { get; set; }
        public string SteamRoot { get; set; }
        public string TaskName { get; set; }
        public int DebugPort { get; set; }
    }
    public sealed class Installation
    {
        public System.Collections.Generic.List<SteamCompatibilityChange> SteamCompatibility { get; set; }
        public SteamStartupBackup SteamStartup { get; set; }
        public string SteamLaunchTaskName { get; set; }
        public string ChannelId { get; set; }
        public string Version { get; set; }
        public string SteamRoot { get; set; }
        public string ManifestPath { get; set; }
        public string OriginalManifestBackup { get; set; }
        public string PreviousManifestBackup { get; set; }
        public string RepairBackup { get; set; }
        public string BridgeDirectory { get; set; }
        public string Token { get; set; }
        public string TaskName { get; set; }
        public bool WasInstalled { get; set; }
        public string Phase { get; set; }
        public string ManagedManifestBackup { get; set; }
        public string Executable { get; set; }
    }
    public sealed class Ownership
    {
        public bool Known { get; set; }
        public bool Owned { get; set; }
        public bool Installed { get; set; }
        public ulong SteamId { get; set; }
        public string Name { get; set; }
        public string Error { get; set; }
    }
    internal sealed class DetectionResult
    {
        public string ArknightsChannelId { get; set; }
        public string ArknightsLauncher;
        public string ArknightsGame;
        public bool ArknightsReady;
        public string ArknightsStatus;
        public string ChannelId;
        public bool ClientReady;
        public string SteamRoot;
        public Ownership Account;
        public string Launcher { get; set; }
        public string Game { get; set; }
        public string GameStatus { get; set; }
        public Installation Installation;
        public bool UpdatePending;
        public string Error;
    }
    internal sealed class Metadata
    {
        public string Build;
        public string Executable;
        public System.Collections.Generic.Dictionary<string, string> Depots = new System.Collections.Generic.Dictionary<string, string>();
    }
}

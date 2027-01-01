using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// Steam keeps an asInvoker front end alive. A scheduled high-privilege helper
// owns launcher/overlay operations when Steam itself is not elevated.
namespace EndfieldSteamBridge
{
internal static partial class BridgeRuntime
{
    private static readonly string Root = App.Home;
    private static RuntimeConfig Config;
    private static string GameId = "endfield";
    private static string Launcher { get { return Config.Launcher; } }
    private static string Game { get { return Config.Game; } }
    private static GameChannel Channel { get { return GameChannel.Get(Config.ChannelId); } }
    private static string TaskName { get { return Config.TaskName; } }
    private static int Port;
    private static readonly string RequestPath = Path.Combine(Root, "request.json");
    private static readonly string StatusPath = Path.Combine(Root, "status.json");
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

    internal sealed class Request
    {
        internal readonly QuietStart Quiet = new QuietStart();
        public bool Delegated { get; set; }
        public int BrokerPid { get; set; }
        public long BrokerStartTicks { get; set; }
        public Dictionary<string, string> SteamEnvironment { get; set; }
        public string GameId { get; set; }
        public int Pid { get; set; }
        public int DebugPort { get; set; }
        public long StartTicks { get; set; }
        public string Id { get; set; }
        public int LauncherPid { get; set; }
        public long LauncherStartTicks { get; set; }
    }

    public static int Run()
    {
        Config = App.Load<RuntimeConfig>(App.ConfigPath);
#if DUAL_GAME
        GameChannel.RequireSupported(Config.ChannelId);
#endif
        string appId = Environment.GetEnvironmentVariable("SteamAppId");
        string gameId = Environment.GetEnvironmentVariable("SteamGameId");
        bool installedBridge = IsInstalledBridge();
        bool steamRunning = ConfiguredSteamRunning();
        Log("launch", "SteamAppId=" + (appId ?? "<missing>") + "; SteamGameId=" + (gameId ?? "<missing>") +
            "; installedBridge=" + installedBridge + "; steamRunning=" + steamRunning);
        if (!AcceptSteamLaunch(appId, gameId, installedBridge))
            throw App.WithHint(new InvalidOperationException("请打开 Endfield Steam Bridge 重新载入游戏。"));
        bool created;
        using (var mutex = new Mutex(true, SessionMutex, out created))
        {
            if (!created) return 0;
#if ARKNIGHTS_ONLY
            SelectTarget("arknights");
#elif DUAL_GAME
            if (!String.IsNullOrEmpty(Config.ArknightsGame))
            {
                using (var picker = new GameSelectionForm(Config))
                {
                    if (picker.ShowDialog() != DialogResult.OK) return 0;
                    SelectTarget(picker.SelectedGame);
                }
            }
#endif
            bool administrator = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
            Log("launch", "前端管理员权限=" + administrator);
            if (!administrator) return DelegateLaunch();
            RestoreNormalPriority();
            return Bridge();
        }
    }
    public static int RunAssist()
    {
        RestoreNormalPriority();
        Config = App.Load<RuntimeConfig>(App.ConfigPath);
        return Assist();
    }
    // Task Scheduler starts actions at priority 7: below-normal CPU, low I/O and
    // memory priority. The launcher and game inherit it from this helper, which
    // made the game stutter compared with the official launcher. Tasks registered
    // by older versions lack <Priority>, so reset it here as well.
    internal static void RestoreNormalPriority()
    {
        try
        {
            using (var self = Process.GetCurrentProcess())
            {
                var before = self.PriorityClass;
                if (before == ProcessPriorityClass.BelowNormal || before == ProcessPriorityClass.Idle) self.PriorityClass = ProcessPriorityClass.Normal;
                int memory = 5, io = 2; // MEMORY_PRIORITY_NORMAL, IoPriorityNormal
                SetProcessInformation(self.Handle, 0, ref memory, 4);
                NtSetInformationProcess(self.Handle, 33, ref io, 4);
                if (before != self.PriorityClass) Log("launch", "辅助程序优先级 " + before + " → " + self.PriorityClass + "。");
            }
        }
        catch (Exception error) { Log("launch", "无法调整辅助程序优先级：" + error.Message); }
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref int info, int size);
    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationProcess(IntPtr process, int infoClass, ref int info, int size);
    private static int DelegateLaunch()
    {
        Request request;
        using (var self = Process.GetCurrentProcess())
            request = new Request { Delegated = true, GameId = GameId, Pid = self.Id, StartTicks = self.StartTime.ToUniversalTime().Ticks, Id = Guid.NewGuid().ToString("N"), SteamEnvironment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) };
        foreach (DictionaryEntry value in Environment.GetEnvironmentVariables())
        {
            string name = Convert.ToString(value.Key);
            if (name.StartsWith("Steam", StringComparison.OrdinalIgnoreCase) || name.StartsWith("GameOverlay", StringComparison.OrdinalIgnoreCase))
                request.SteamEnvironment[name] = Convert.ToString(value.Value);
        }
        WriteJson(RequestPath, request);
        Status(request, "broker-waiting", "等待管理员辅助程序启动。");
        ScheduledTasks.Run(TaskName);
        bool brokerStarted = false, missingBroker = false;
        int brokerPid = 0; long brokerTicks = 0;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                var status = Json.Deserialize<Dictionary<string, object>>(ReadShared(StatusPath));
                if (Convert.ToString(status["id"]) == request.Id)
                {
                    string state = Convert.ToString(status["state"]);
                    if (state == "finished") return 0;
                    if (state == "broker-error") return 1; // The elevated helper already showed the error.
                }
                if (!brokerStarted)
                {
                    var current = Json.Deserialize<Request>(ReadShared(RequestPath));
                    if (current.Id == request.Id && current.BrokerPid > 0)
                    {
                        brokerPid = current.BrokerPid; brokerTicks = current.BrokerStartTicks;
                        brokerStarted = true;
                    }
                }
            }
            catch (IOException) { }
            if (brokerStarted && CreationTicks(brokerPid) != brokerTicks)
            {
                // A terminal status may have replaced the last snapshot just before exit.
                if (missingBroker) throw App.WithHint(new InvalidOperationException("启动中断，请重新载入游戏。"));
                missingBroker = true;
            }
            if (!brokerStarted && DateTime.UtcNow >= deadline) throw App.WithHint(new TimeoutException("启动超时，请重试。若仍超时，请重新载入游戏。"));
            // Read terminal status after helper exit. Keep a bounded fallback for
            // restricted handles and helpers delayed during shutdown.
            if (!brokerStarted || missingBroker) Thread.Sleep(200);
            else if (WaitForProcess(brokerPid, brokerTicks, 30000) == ExitWait.Unavailable) Thread.Sleep(2000);
        }
    }
    private static int DelegatedAssist(Request request)
    {
        if (!BridgeAlive(request)) return 0;
        try
        {
            using (var self = Process.GetCurrentProcess()) { request.BrokerPid = self.Id; request.BrokerStartTicks = self.StartTime.ToUniversalTime().Ticks; }
            WriteJson(RequestPath, request);
            if (request.SteamEnvironment != null)
                foreach (var item in request.SteamEnvironment)
                    if (item.Key.StartsWith("Steam", StringComparison.OrdinalIgnoreCase) || item.Key.StartsWith("GameOverlay", StringComparison.OrdinalIgnoreCase)) Environment.SetEnvironmentVariable(item.Key, item.Value);
            Environment.SetEnvironmentVariable("SteamAppId", App.AppId.ToString());
            Environment.SetEnvironmentVariable("SteamGameId", App.AppId.ToString());
            Environment.SetEnvironmentVariable("SteamOverlayGameId", App.AppId.ToString());
            Environment.SetEnvironmentVariable("SteamClientLaunch", "1");
            string renderer = Path.Combine(Config.SteamRoot, "GameOverlayRenderer64.dll");
            IntPtr module = LoadLibraryEx(renderer, IntPtr.Zero, 8);
            if (module == IntPtr.Zero) throw App.WithHint(new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Steam 叠加层启动失败，请重启 Steam。"));
            Log("launch", "管理员辅助程序已初始化 Steam 原生叠加层。");
            request.SteamEnvironment = null;
            WriteJson(RequestPath, request);
            int result = Bridge(request);
            Status(request, result == 0 ? "finished" : "broker-error", result == 0 ? "本轮游戏已退出。" : "游戏启动未完成。");
            return result;
        }
        catch (Exception error) { MessageBox.Show(App.UserMessage(error), "游戏启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error); Status(request, "broker-error", error.Message); return 1; }
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, int flags);
    private static void SelectTarget(string gameId)
    {
        if (gameId != "arknights" && gameId != "endfield") throw App.WithHint(new InvalidDataException("无法识别所选游戏。"));
#if DUAL_GAME
        GameChannel.RequireSupported(Config.ChannelId);
#endif
#if ARKNIGHTS_ONLY
        if (gameId != "arknights") throw App.WithHint(new InvalidDataException("此版本只支持明日方舟。"));
#endif
        GameId = gameId;
#if DUAL_GAME
        if (gameId == "arknights")
        {
            Config.Launcher = Config.ArknightsLauncher;
            Config.Game = Config.ArknightsGame;
            Config.ChannelId = GameChannel.Get(Config.ArknightsChannelId).Id;
        }
#else
        if (gameId != "endfield") throw App.WithHint(new InvalidDataException("此版本只支持终末地。"));
#endif
    }
    internal static bool AcceptSteamLaunch(string appId, string gameId, bool installedBridge)
    {
        // A managed installation is sufficient. Steam's environment and process
        // visibility can vary with offline mode, elevation and inherited values.
        string expected = App.AppId.ToString();
        return installedBridge || String.Equals((appId ?? "").Trim(), expected, StringComparison.Ordinal) ||
            String.Equals((gameId ?? "").Trim(), expected, StringComparison.Ordinal);
    }
    private static bool IsInstalledBridge()
    {
        if (!File.Exists(App.StatePath)) return false;
        var state = App.Load<Installation>(App.StatePath);
        return state.Phase == "enabled" && Detection.Same(state.SteamRoot, Config.SteamRoot) &&
            Detection.Same(Application.ExecutablePath, Path.Combine(state.BridgeDirectory, state.Executable));
    }
    private static bool ConfiguredSteamRunning()
    {
        // Already-installed bridges also support Steam offline mode and launches
        // where app environment variables were lost. No online login probe here.
        string steamExe = Path.Combine(Config.SteamRoot, "steam.exe");
        foreach (var process in Process.GetProcessesByName("steam"))
            using (process)
            {
                if (Detection.Same(ImagePath(process.Id), steamExe)) return true;
            }
        return false;
    }
    private static bool SessionPath(string path)
    {
        return path != null && (path.StartsWith(Path.GetDirectoryName(Launcher) + "\\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(Path.GetDirectoryName(Game) + "\\", StringComparison.OrdinalIgnoreCase));
    }
    private static int Bridge(Request owner = null)
    {
        Request request = null;
        var ownedLaunchers = new Dictionary<int, long>();
        bool launchedHere = false;
        bool gameObserved = false;
        try
        {
            if (owner != null && !BridgeAlive(owner)) return 0;
            bool ready;
            string clientStatus;
#if DUAL_GAME
            if (GameId == "arknights") { clientStatus = Detection.ArknightsError(Launcher, Game, Channel.Id); ready = clientStatus == null; }
            else
#endif
            clientStatus = Detection.ClientStatus(Launcher, Game, Channel.Id, out ready);
            if (!ready) throw App.WithHint(new InvalidOperationException(clientStatus));
            Log("bridge", "启动 " + GameId + " / " + Channel.Name + "；SteamAppId=" + Environment.GetEnvironmentVariable("SteamAppId"));
            if (GameRunning()) throw App.WithHint(new InvalidOperationException("游戏已在运行，请退出后再从 Steam 启动。"));
            {
                var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
                listener.Start(); Port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
                if (LauncherRunning()) throw App.WithHint(new InvalidOperationException("请在右下角托盘退出鹰角启动器，再从 Steam 启动。"));
                if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                    throw App.WithHint(new InvalidOperationException("请以管理员身份运行本工具，重新载入游戏。"));
                using (var self = Process.GetCurrentProcess())
                    request = owner ?? new Request { GameId = GameId, Pid = self.Id, StartTicks = self.StartTime.ToUniversalTime().Ticks, Id = Guid.NewGuid().ToString("N"), DebugPort = Port };
                request.DebugPort = Port;
                WriteJson(RequestPath, request);
                var info = new ProcessStartInfo
                {
                    FileName = Launcher, Arguments = "--game=" + GameId,
                    WorkingDirectory = Path.GetDirectoryName(Launcher), UseShellExecute = false
                };
                info.EnvironmentVariables["QTWEBENGINE_REMOTE_DEBUGGING"] = "127.0.0.1:" + Port;
                // Restore only the app identifiers after verifying this Steam launch.
                info.EnvironmentVariables["SteamAppId"] = App.AppId.ToString();
                info.EnvironmentVariables["SteamGameId"] = App.AppId.ToString();
                if (owner != null && !BridgeAlive(owner)) return 0;
                // Keep the environment Steam assigned to this official app entry.
                using (var launcher = Process.Start(info))
                {
                    launchedHere = true;
                    ownedLaunchers[launcher.Id] = launcher.StartTime.ToUniversalTime().Ticks;
                    request.LauncherPid = launcher.Id;
                    request.LauncherStartTicks = ownedLaunchers[launcher.Id];
                    NormalizeOwned(request.LauncherPid, request.LauncherStartTicks, Launcher);
                    WriteJson(RequestPath, request);
                    Log("bridge", "打开" + Channel.Name + "启动器 PID=" + launcher.Id);
                }
                if (owner == null)
                {
                    ScheduledTasks.Run(TaskName);
                }
                else
                {
                    var watcher = new Thread(delegate() { WatchBridge(request); }); watcher.IsBackground = true; watcher.Start();
                    var assistant = new Thread(delegate() { AssistStart(request); }); assistant.IsBackground = true; assistant.Start();
                }
                Log("bridge", "等待自动启动国服。");
                // Game updates can take any length of time. Wait while this
                // session's launcher is open; closing it ends the Steam session.
                var launcherGone = DateTime.MaxValue;
                while (!GameRunning())
                {
                    if (LauncherRunning()) launcherGone = DateTime.MaxValue;
                    else if (launcherGone == DateTime.MaxValue) launcherGone = DateTime.UtcNow;
                    else if (DateTime.UtcNow - launcherGone > TimeSpan.FromSeconds(10)) { Log("bridge", "启动器已关闭，结束 Steam 本次运行。"); return 0; }
                    Thread.Sleep(500);
                }
            }
            Log("bridge", "检测到国服游戏，跟踪游玩时长。");
            gameObserved = true;
            // The out-of-tree watcher owns launcher cleanup and overlay checks.
            WaitForGames();
            Log("bridge", "国服已退出，结束 Steam 本次运行。");
            return 0;
        }
        catch (Exception error)
        {
            Log("bridge", "错误：" + error.Message);
            MessageBox.Show(App.UserMessage(error), "游戏启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally
        {
            if (launchedHere && (!gameObserved || !GameRunning()))
            {
                TrackSession(ownedLaunchers);
                CloseOwnedLaunchers(ownedLaunchers, true);
            }

        }
    }

    private static int Assist()
    {
        Request request;
        try { request = Json.Deserialize<Request>(File.ReadAllText(RequestPath)); Port = request.DebugPort; SelectTarget(request.GameId ?? "endfield"); }
        catch (Exception error) { Log("watch", "无法读取本轮启动记录：" + error.Message); return 1; }
        if (request.Delegated) return DelegatedAssist(request);
        if (!BridgeAlive(request))
        {
            // Steam may have stopped the bridge while Task Scheduler was still
            // starting this helper. The recorded root identifies that session.
            CleanupStoppedSession(request);
            return 0;
        }
        var watcher = new Thread(delegate() { WatchBridge(request); });
        watcher.IsBackground = true;
        watcher.Start();
        int result = AssistStart(request);
        // Stay outside Steam's process tree for the entire session. Steam Stop
        // forcibly terminates the bridge and cannot execute its finally block.
        watcher.Join();
        return result;
    }

    private static int AssistStart(Request request)
    {
        try
        {
            if (!BridgeAlive(request)) return 0;
            Status(request, "preparing", "准备" + Channel.Name + "启动器。");
            if (GameRunning()) { Status(request, "started", "国服已经运行。"); return 0; }

            // These variables apply only to this launcher and its child processes.
            // No user/system environment settings or launcher files are changed.
            string endpoint;
            Status(request, "waiting", "等待国服开始游戏按钮。");
            var deadline = DateTime.UtcNow.AddMinutes(15);
            var nextClick = DateTime.MinValue;
            string lastState = "等待游戏页面";
            while (DateTime.UtcNow < deadline && BridgeAlive(request))
            {
                if (GameRunning()) { Status(request, "started", "已检测到国服。"); return 0; }
                endpoint = FindGamePage(Port, Launcher, Channel, GameId);
                if (endpoint == null) { Thread.Sleep(500); continue; }
                try
                {
                    using (var cdp = new Cdp(endpoint))
                    {
                        while (DateTime.UtcNow < deadline && BridgeAlive(request))
                        {
                            if (GameRunning()) { Status(request, "started", "已检测到国服。"); return 0; }
                            // Recheck the current page after navigation; only the
                            // selected game's ready, uncovered button is clicked.
#if DUAL_GAME
                            string state = cdp.Evaluate(Channel.StartScript(DateTime.UtcNow >= nextClick, GameId));
#else
                            string state = cdp.Evaluate(Channel.StartScript(DateTime.UtcNow >= nextClick));
#endif
                            if (state != lastState) { Log("assist", "按钮状态：" + state); lastState = state; }
                            request.Quiet.Observe(state);
                            if (state == "wrong-page") break;
                            if (state.StartsWith("update:"))
                            {
                                // The user updates in the open launcher and starts the
                                // game there; Steam keeps this session until then.
                                Status(request, "updating", Channel.Name + "需要更新，已停止自动开始；请在启动器中完成更新后点击开始游戏。");
                                return 0;
                            }
                            if (state == "clicked")
                            {
                                Status(request, "clicked", "已自动触发" + Channel.Name + "开始游戏按钮。");
                                // Allow time for the launcher to change state. If
                                // it returns to ready without a game, retry later.
                                nextClick = DateTime.UtcNow.AddSeconds(15);
                            }
                            Thread.Sleep(700);
                        }
                    }
                }
                catch (Exception error)
                {
                    if (!(error is IOException) && !(error is WebSocketException) && !(error is OperationCanceledException)) throw;
                    string state = "页面重连：" + error.Message;
                    if (state != lastState) { Log("assist", state); lastState = state; }
                }
                Thread.Sleep(500);
            }
            if (!BridgeAlive(request)) return 0;
            throw new TimeoutException("自动开始等待超时，最后状态：" + lastState + "。\n请处理启动器中的更新或弹窗，再手动点击开始游戏；Steam 仍会正常计时。");
        }
        catch (Exception error)
        {
            Log("assist", "自动开始未完成：" + error.Message);
            if (request != null && BridgeAlive(request))
            {
                Status(request, "manual", error.Message);
                MessageBox.Show("请先处理启动器中的提示或更新，再点击“开始游戏”。Steam 会继续计时。", "请手动启动游戏", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            return 1;
        }
    }

    private static void WatchBridge(Request request)
    {
        var owned = SessionRoot(request);
        Log("watch", "停止监护已就绪；桥接 PID=" + request.Pid + "，启动器根 PID=" + request.LauncherPid);
        var stable = new Stopwatch();
        int windowPid = 0;
        var nextScan = DateTime.MinValue;
        var gameSeen = new Stopwatch();
        int checkedPid = 0;
        string priorityCheck = "unverified";
        bool retired = false;
        var elapsed = Stopwatch.StartNew();
        var quiet = request.Quiet;
        quiet.Hide(owned, Launcher, Game);
        while (BridgeAlive(request))
        {
            if (DateTime.UtcNow >= nextScan)
            {
                TrackSession(owned);
                int pid = ReadyGameWindow(owned);
                if (pid != windowPid) { stable.Restart(); windowPid = pid; }
                int gamePid = pid != 0 ? pid : GamePid();
                if (gamePid == 0) gameSeen.Reset();
                else if (!gameSeen.IsRunning) gameSeen.Start();
                // Correct inherited priority as soon as the game is identified,
                // not after loading. Never keep enforcing it during gameplay.
                long gameTicks;
                if (gamePid != 0 && gamePid != checkedPid && owned.TryGetValue(gamePid, out gameTicks))
                {
                    priorityCheck = NormalizeOwned(gamePid, gameTicks, Game);
                    if (priorityCheck != "unverified") checkedPid = gamePid;
                }
                if (EndStartupChecks(pid, stable.ElapsedMilliseconds, gameSeen.ElapsedMilliseconds))
                {
                    bool stableWindow = pid != 0 && stable.ElapsedMilliseconds >= 5000 && ReadyGameWindow(owned) == pid;
                    if (stableWindow)
                    {
                        RemoveLauncherOverlay(owned);
                        CloseOwnedLaunchers(owned, true);
                    }
                    // If the game has no identifiable window, leave the launcher alone.
                    SavePerformance(Path.Combine(Root, "performance.json"), gamePid, stableWindow, LauncherProcesses().Count,
                        checkedPid == gamePid ? priorityCheck : "unverified");
                    retired = true;
                }
                nextScan = DateTime.UtcNow.AddMilliseconds(quiet != null && elapsed.ElapsedMilliseconds < 3000 ? 250 : 1000);
            }
            if (quiet != null)
            {
                if (retired || quiet.NeedsWindow(elapsed.ElapsedMilliseconds, windowPid != 0))
                {
                    quiet.Restore(owned, Launcher, Game);
                    quiet = null; // Never hide the window again after handing it to the player.
                }
                else quiet.Hide(owned, Launcher, Game);
            }
            if (retired)
            {
                // Steam Stop ends the frontend. No process tree, window or overlay
                // enumeration while playing; take one last snapshot during cleanup.
                if (WaitForProcess(request.Pid, request.StartTicks, Timeout.Infinite) != ExitWait.Exited)
                    while (BridgeAlive(request)) Thread.Sleep(1000);
                break;
            }
            Thread.Sleep(quiet == null ? 500 : (elapsed.ElapsedMilliseconds < 3000 ? 40 : 150));
        }
        if (quiet != null) quiet.Restore(owned, Launcher, Game);
        Log("watch", "桥接已结束，清理本轮残留进程。");
        TrackSession(owned);
        CloseOwnedLaunchers(owned);
        Log("watch", "本轮停止清理完成。");
        // Also dismiss any helper-owned error dialog left open during a stop.
        Environment.Exit(0);
    }

    private static Dictionary<int, long> SessionRoot(Request request)
    {
        var owned = new Dictionary<int, long>();
        if (request.LauncherPid > 0 && request.LauncherStartTicks > 0)
            owned[request.LauncherPid] = request.LauncherStartTicks;
        return owned;
    }

    private static void CleanupStoppedSession(Request request)
    {
        var owned = SessionRoot(request);
        TrackSession(owned);
        CloseOwnedLaunchers(owned);
        Log("watch", "启动期间已取消，清理完成。");
    }

    private static void TrackSession(Dictionary<int, long> owned)
    {
        // Match descendants of this launch's recorded root, not every launcher
        // or game on the machine. Retain exited parents to discover their children.
        try
        {
            var candidates = new List<int[]>();
            using (var searcher = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId FROM Win32_Process WHERE Name='Launcher.exe' OR Name='Games.exe' OR Name='QtWebEngineProcess.exe' OR Name='Endfield.exe' OR Name='Arknights.exe' OR Name='CefViewWing.exe' OR Name='UnityCrashHandler64.exe' OR Name='PCGamePlatform.exe' OR Name='PlatformProcess.exe' OR Name='game_security_protection.exe' OR Name='BLWebBrowser.exe'"))
            using (var rows = searcher.Get())
                foreach (ManagementObject row in rows)
                    using (row) candidates.Add(new[] { Convert.ToInt32(row["ProcessId"]), Convert.ToInt32(row["ParentProcessId"]) });
            bool added;
            do
            {
                added = false;
                foreach (var candidate in candidates)
                {
                    int pid = candidate[0], parent = candidate[1];
                    if (owned.ContainsKey(pid) || !owned.ContainsKey(parent)) continue;
                    long started = CreationTicks(pid);
                    string path = ImagePath(pid);
                    if (started < owned[parent] || !SessionPath(path)) continue;
                    owned[pid] = started;
                    added = true;
                }
            } while (added);
        }
        catch (UnauthorizedAccessException) { }
        catch (COMException) { }
        catch (ManagementException error) { Log("watch", "读取本轮进程树失败：" + error.Message); }
    }

    internal static string FindGamePage(int port, string launcher, GameChannel channel, string gameId = "endfield")
    {
        try
        {
            var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/json/list");
            request.Proxy = null; request.Timeout = 1000; request.ReadWriteTimeout = 1000;
            using (var response = request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream()))
            {
                var pages = Json.DeserializeObject(reader.ReadToEnd()) as object[];
                if (pages == null) return null;
                foreach (var item in pages)
                {
                    var page = item as Dictionary<string, object>;
                    if (page == null || !page.ContainsKey("url") || !page.ContainsKey("webSocketDebuggerUrl")) continue;
                    string url = Convert.ToString(page["url"]);
#if DUAL_GAME
                    if (!channel.MatchesPage(url, launcher, gameId)) continue;
#else
                    if (!channel.MatchesPage(url, launcher)) continue;
#endif
                    var endpoint = new Uri(Convert.ToString(page["webSocketDebuggerUrl"]));
                    if (endpoint.Scheme == "ws" && endpoint.Host == "127.0.0.1" && endpoint.Port == port) return endpoint.AbsoluteUri;
                }
            }
        }
        catch (WebException) { }
        return null;
    }

    internal sealed class Cdp : IDisposable
    {
        private readonly ClientWebSocket socket = new ClientWebSocket();
        private int nextId;
        public Cdp(string endpoint)
        {
            socket.Options.Proxy = null;
            using (var timeout = new CancellationTokenSource(5000)) socket.ConnectAsync(new Uri(endpoint), timeout.Token).GetAwaiter().GetResult();
        }
        public string Evaluate(string expression)
        {
            int id = ++nextId;
            var command = new { id = id, method = "Runtime.evaluate", @params = new { expression = expression, returnByValue = true } };
            using (var timeout = new CancellationTokenSource(5000))
            {
                byte[] data = Encoding.UTF8.GetBytes(Json.Serialize(command));
                socket.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Text, true, timeout.Token).GetAwaiter().GetResult();
                var buffer = new byte[16384];
                while (true)
                {
                    using (var message = new MemoryStream())
                    {
                        WebSocketReceiveResult received;
                        do
                        {
                            received = socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token).GetAwaiter().GetResult();
                            if (received.MessageType == WebSocketMessageType.Close) throw new IOException("启动器页面连接已关闭。");
                            message.Write(buffer, 0, received.Count);
                        } while (!received.EndOfMessage);
                        var reply = Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(message.ToArray()));
                        if (!reply.ContainsKey("id") || Convert.ToInt32(reply["id"]) != id) continue;
                        if (reply.ContainsKey("error")) throw new IOException("启动器页面拒绝自动操作。");
                        var result = (Dictionary<string, object>)reply["result"];
                        if (result.ContainsKey("exceptionDetails")) throw new IOException("启动器按钮识别脚本执行失败。");
                        var value = (Dictionary<string, object>)result["result"];
                        return value.ContainsKey("value") ? Convert.ToString(value["value"]) : "no-value";
                    }
                }
            }
        }
        public void Dispose() { socket.Dispose(); }
    }

    private static bool BridgeAlive(Request request)
    {
        if (request == null) return false;
        try
        {
            using (var bridge = Process.GetProcessById(request.Pid))
                return !bridge.HasExited && bridge.StartTime.ToUniversalTime().Ticks == request.StartTicks &&
                    (bridge.ProcessName == "Endfield" || bridge.ProcessName == "EndfieldSteamBridge");
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }
    private static bool LauncherRunning()
    {
        return LauncherProcesses().Count != 0;
    }
    private static Dictionary<int, long> LauncherProcesses()
    {
        var result = new Dictionary<int, long>();
        foreach (string name in new[] { "Launcher", "Games", "QtWebEngineProcess" })
            foreach (var process in Process.GetProcessesByName(name))
                using (process)
                {
                    try
                    {
                        string path = ImagePath(process.Id);
                        if (path != null && path.StartsWith(Path.GetDirectoryName(Launcher) + "\\", StringComparison.OrdinalIgnoreCase))
                            result[process.Id] = process.StartTime.ToUniversalTime().Ticks;
                    }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                }
        return result;
    }
    private static int ReadyGameWindow(Dictionary<int, long> owned)
    {
        foreach (var pair in owned)
        {
            if (CreationTicks(pair.Key) != pair.Value || !String.Equals(ImagePath(pair.Key), Game, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using (var process = Process.GetProcessById(pair.Key))
                    if (process.MainWindowHandle != IntPtr.Zero) return pair.Key;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        return 0;
    }
    internal static bool LauncherOnly(string path, string launcher, string game)
    {
        if (String.IsNullOrEmpty(path) || !path.StartsWith(Path.GetDirectoryName(launcher) + "\\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(Path.GetDirectoryName(game) + "\\", StringComparison.OrdinalIgnoreCase)) return false;
        string name = Path.GetFileName(path);
        return String.Equals(path, launcher, StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Games.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("QtWebEngineProcess.exe", StringComparison.OrdinalIgnoreCase);
    }
    private static void CloseOwnedLaunchers(Dictionary<int, long> owned, bool launcherOnly = false)
    {
        // This bridge's newly opened launcher must finish as well, otherwise
        // Steam keeps the app running after the actual game has exited.
        foreach (var pair in owned)
        {
            try
            {
                using (var process = Process.GetProcessById(pair.Key))
                {
                    if (process.HasExited || CreationTicks(process.Id) != pair.Value) continue;
                    string path = ImagePath(process.Id);
                    if (!SessionPath(path) || (launcherOnly && !LauncherOnly(path, Launcher, Game))) continue;
                    string name = process.ProcessName;
                    process.Kill();
                    process.WaitForExit(500);
                    Log("cleanup", "关闭本轮进程 " + name + " PID=" + process.Id);
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception error) { Log("bridge", "启动器收尾失败：" + error.Message); }
        }
    }
    private static void RemoveLauncherOverlay(Dictionary<int, long> owned)
    {
        // Steam creates a UI context in both the Qt launcher and the game. Its
        // notification queue selected the launcher, hiding screenshot toasts.
        // Retire only our launcher's UI once the real game's UI exists. Valve's
        // renderer stays loaded, preserving its normal child-process hooks.
        try
        {
            var launcherUis = new List<int>();
            bool gameUiReady = false;
            using (var searcher = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='gameoverlayui64.exe'"))
            using (var rows = searcher.Get())
                foreach (ManagementObject row in rows)
                    using (row)
                    {
                        string command = Convert.ToString(row["CommandLine"]);
                        if (!Regex.IsMatch(command, @"(?:^|\s)-gameid\s+4732690(?:\s|$)")) continue;
                        var match = Regex.Match(command, @"(?:^|\s)-pid\s+(\d+)(?:\s|$)");
                        if (!match.Success) continue;
                        int target = Int32.Parse(match.Groups[1].Value);
                        int ui = Convert.ToInt32(row["ProcessId"]);
                        string path = ImagePath(target);
                        if (String.Equals(path, Game, StringComparison.OrdinalIgnoreCase)) gameUiReady = true;
                        else if (target == Process.GetCurrentProcess().Id && Detection.Same(path, App.RuntimeExe)) launcherUis.Add(ui);
                        else if (owned.ContainsKey(target))
                        {
                            using (var launcher = Process.GetProcessById(target))
                                if (launcher.StartTime.ToUniversalTime().Ticks == owned[target] && path != null &&
                                    path.StartsWith(Path.GetDirectoryName(Launcher) + "\\", StringComparison.OrdinalIgnoreCase)) launcherUis.Add(ui);
                        }
                    }
            if (!gameUiReady) return;
            foreach (int ui in launcherUis)
                using (var process = Process.GetProcessById(ui))
                {
                    if (process.ProcessName != "gameoverlayui64") continue;
                    process.Kill();
                    Log("bridge", "关闭启动器重复叠加层 PID=" + ui + "；保留国服叠加层和截图通知。");
                }
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (UnauthorizedAccessException) { }
        catch (COMException) { }
        catch (ManagementException error) { Log("bridge", "叠加层状态检查失败：" + error.Message); }
        catch (System.ComponentModel.Win32Exception error) { Log("bridge", "叠加层收尾失败：" + error.Message); }
    }
    private static bool GameRunning() { return GamePid() != 0; }
    private static int GamePid()
    {
        int self; using (var current = Process.GetCurrentProcess()) self = current.Id;
        int found = 0;
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Game)))
            using (process)
                if (found == 0 && process.Id != self && String.Equals(ImagePath(process.Id), Game, StringComparison.OrdinalIgnoreCase))
                    found = process.Id;
        return found;
    }
    private static string ImagePath(int processId)
    {
        IntPtr handle = OpenProcess(0x1000, false, processId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var path = new StringBuilder(2048);
            int length = path.Capacity;
            return QueryFullProcessImageName(handle, 0, path, ref length) ? path.ToString() : null;
        }
        finally { CloseHandle(handle); }
    }
    private static long CreationTicks(int processId)
    {
        IntPtr handle = OpenProcess(0x1000, false, processId);
        if (handle == IntPtr.Zero) return 0;
        try
        {
            long created, exited, kernel, user;
            return GetProcessTimes(handle, out created, out exited, out kernel, out user) ? DateTime.FromFileTimeUtc(created).Ticks : 0;
        }
        finally { CloseHandle(handle); }
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inherit, int processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int size);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
    private static void Status(Request request, string state, string message)
    {
        request.Quiet.Observe(state);
        WriteJson(StatusPath, new { id = request.Id, state = state });
        Log("assist", message);
    }
    private static string ReadShared(string path)
    {
        // Do not block the helper's atomic replacement while polling.
        using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(input)) return reader.ReadToEnd();
    }
    private static void WriteJson(string path, object value)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, Json.Serialize(value), new UTF8Encoding(false));
        if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
    }
    // Release builds omit these trace calls; no diagnostic files are written.
    [Conditional("DEBUG")]
    private static void Log(string role, string message) { Debug.WriteLine(role + ": " + message); }
}
}

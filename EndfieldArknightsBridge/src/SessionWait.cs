using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace EndfieldSteamBridge
{
internal static partial class BridgeRuntime
{
    internal const string SessionMutex = @"Local\SteamEndfieldCNBridge";
    internal enum ExitWait { Unavailable, Running, Exited }
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, int milliseconds);
    [DllImport("kernel32.dll")]
    private static extern uint GetPriorityClass(IntPtr handle);

    // Query identity and wait on the same handle: a recycled PID cannot redirect the wait.
    internal static ExitWait WaitForProcess(int pid, long ticks, int timeout)
    {
        if (pid <= 0 || ticks <= 0) return ExitWait.Unavailable;
        const int synchronize = 0x100000, queryLimited = 0x1000;
        IntPtr handle = OpenProcess(synchronize | queryLimited, false, pid);
        if (handle == IntPtr.Zero) return ExitWait.Unavailable;
        try
        {
            long created, exited, kernel, user;
            if (!GetProcessTimes(handle, out created, out exited, out kernel, out user) ||
                DateTime.FromFileTimeUtc(created).Ticks != ticks) return ExitWait.Unavailable;
            switch (WaitForSingleObject(handle, timeout))
            {
                case 0: return ExitWait.Exited;
                case 258: return ExitWait.Running;
                default: return ExitWait.Unavailable;
            }
        }
        finally { CloseHandle(handle); }
    }

    private static void WaitForGames()
    {
        // A client may hand off to another instance. Check again only on exit,
        // or at low frequency if Windows refuses SYNCHRONIZE access.
        int pid;
        while ((pid = GamePid()) != 0)
        {
            long ticks = CreationTicks(pid);
            if (ticks == 0 || !String.Equals(ImagePath(pid), Game, StringComparison.OrdinalIgnoreCase) ||
                WaitForProcess(pid, ticks, Timeout.Infinite) != ExitWait.Exited) Thread.Sleep(2000);
        }
    }

    internal static bool EndStartupChecks(int windowPid, long stableMs, long gameMs)
    {
        return (windowPid != 0 && stableMs >= 5000) || gameMs >= 60000;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetPriorityClass(IntPtr process, uint priority);

    internal static bool LowPriority(uint priority)
    {
        return priority == (uint)ProcessPriorityClass.Idle || priority == (uint)ProcessPriorityClass.BelowNormal;
    }

    internal static string ReadPriority(int pid)
    {
        IntPtr handle = OpenProcess(0x1000, false, pid);
        if (handle == IntPtr.Zero) return "Unknown";
        try
        {
            uint value = GetPriorityClass(handle);
            return value == 0 ? "Unknown" : ((ProcessPriorityClass)value).ToString();
        }
        finally { CloseHandle(handle); }
    }

    // Request write access only for a low-priority process from our launch tree.
    // Recheck both identity and priority on the handle that will be changed.
    internal static string NormalizeOwned(int pid, long ticks, string expectedPath)
    {
        if (ticks <= 0 || CreationTicks(pid) != ticks || String.IsNullOrEmpty(expectedPath) ||
            !String.Equals(ImagePath(pid), expectedPath, StringComparison.OrdinalIgnoreCase)) return "unverified";
        string before = ReadPriority(pid);
        if (before != "Idle" && before != "BelowNormal") return before;
        IntPtr handle = OpenProcess(0x1000 | 0x200, false, pid);
        if (handle == IntPtr.Zero) return before + ": denied";
        try
        {
            long created, exited, kernel, user;
            if (!GetProcessTimes(handle, out created, out exited, out kernel, out user) ||
                DateTime.FromFileTimeUtc(created).Ticks != ticks) return "unverified";
            if (!LowPriority(GetPriorityClass(handle))) return before + ": changed";
            if (!SetPriorityClass(handle, (uint)ProcessPriorityClass.Normal)) return before + ": failed " + Marshal.GetLastWin32Error();
            return before + " -> " + ((ProcessPriorityClass)GetPriorityClass(handle)).ToString();
        }
        finally { CloseHandle(handle); }
    }

    // One local snapshot, no account, paths or command lines.
    internal static void SavePerformance(string destination, int pid, bool stableWindow, int remaining, string action)
    {
        try
        {
            App.Save(destination, new { version = App.Version, time = DateTime.Now.ToString("s"), game = GameId,
                gamePriority = ReadPriority(pid), priorityCheck = action,
                stableWindow, remainingLauncherProcesses = remaining });
        }
        catch (Exception e) { Debug.WriteLine(e.Message); }
    }
}
}

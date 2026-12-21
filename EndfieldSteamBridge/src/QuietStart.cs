using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace EndfieldSteamBridge
{
internal static partial class BridgeRuntime
{
    // Shared only by the assistant and watcher for one launch (never persisted).
    internal sealed class QuietStart
    {
        private volatile bool manual, clicked;
        private long coveredSince = -1, clickedSince = -1;
        private readonly Dictionary<IntPtr, int> hidden = new Dictionary<IntPtr, int>();
        internal void Observe(string state)
        {
            if (state == "clicked") clicked = true;
            if (state == "manual" || state == "updating") manual = true;
            covered = state == "covered";
        }
        private volatile bool covered;
        internal bool NeedsWindow(long ms, bool gameWindow)
        {
            if (manual) return true;
            if (gameWindow) return false;
            if (!covered) coveredSince = -1;
            else if (coveredSince < 0) coveredSince = ms;
            if (clicked && clickedSince < 0) clickedSince = ms;
            // Reveal on a persistent obstruction or a slow start. A reveal alone
            // doesn't cancel automatic start: a slow PC can still finish loading.
            return (coveredSince >= 0 && ms - coveredSince >= 2000) ||
                (clickedSince < 0 ? ms >= 15000 : ms - clickedSince >= 45000);
        }

        private delegate bool WindowCallback(IntPtr window, IntPtr data);
        [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, int command);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int size);
        [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
        private const int GW_OWNER = 4, SW_HIDE = 0, SW_SHOWNOACTIVATE = 4;

        internal static bool Eligible(string path, string launcher, string game)
        {
            return LauncherOnly(path, launcher, game) &&
                !String.Equals(Path.GetFileName(path), "QtWebEngineProcess.exe", StringComparison.OrdinalIgnoreCase);
        }
        private static bool Matches(int pid, Dictionary<int, long> owned, string launcher, string game)
        {
            long ticks;
            return owned.TryGetValue(pid, out ticks) && ticks > 0 && CreationTicks(pid) == ticks && Eligible(ImagePath(pid), launcher, game);
        }
        internal void Hide(Dictionary<int, long> owned, string launcher, string game)
        {
            EnumWindows(delegate(IntPtr window, IntPtr data) {
                int pid;
                GetWindowThreadProcessId(window, out pid);
                if (!owned.ContainsKey(pid) || !IsWindowVisible(window) ||
                    !Matches(pid, owned, launcher, game)) return true;
                // Never conceal a native dialog or an owned popup.
                var name = new StringBuilder(128);
                GetClassName(window, name, name.Capacity);
                if (name.ToString() == "#32770" || GetWindow(window, GW_OWNER) != IntPtr.Zero) return true;
                if (ShowWindowAsync(window, SW_HIDE)) hidden[window] = pid;
                return true;
            }, IntPtr.Zero);
        }
        internal void Restore(Dictionary<int, long> owned, string launcher, string game)
        {
            foreach (var pair in hidden)
            {
                int pid;
                GetWindowThreadProcessId(pair.Key, out pid);
                if (pid != pair.Value || !Matches(pid, owned, launcher, game)) continue;
                ShowWindowAsync(pair.Key, SW_SHOWNOACTIVATE);
            }
            hidden.Clear();
        }
    }
}
}

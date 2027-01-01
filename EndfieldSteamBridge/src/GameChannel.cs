using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace EndfieldSteamBridge
{
    internal sealed class GameChannel
    {
        public static readonly GameChannel Official = new GameChannel("official", "官服", "abYeZZ16BPluCFyT", "1", "u8sdk_hg_pc");
        public static readonly GameChannel Bilibili = new GameChannel("bilibili", "Bilibili 服", "RhAij5MdwvTWpQ8N", "2", "u8sdk_bilibili_pc");
        public static readonly GameChannel[] All = new[] { Official, Bilibili };
        public readonly string Id, Name, LauncherCode, Number, SdkMarker;
        private GameChannel(string id, string name, string launcherCode, string number, string sdkMarker)
        { Id = id; Name = name; LauncherCode = launcherCode; Number = number; SdkMarker = sdkMarker; }
        public static GameChannel Get(string id)
        {
            // Runtime configs written before server selection always used the official server.
            if (String.IsNullOrEmpty(id) || id == Official.Id) return Official;
            if (id == Bilibili.Id) return Bilibili;
            throw App.WithHint(new InvalidDataException("不支持的服务器类型：" + id), "请重新选择区服。");
        }
        public override string ToString() { return Name; }
        // Scan both channel IDs in ASCII and UTF-16LE in one pass. Never load the DLL.
        private static readonly byte[][] LauncherMarkers = Markers(Official.LauncherCode, Bilibili.LauncherCode);
        private static readonly byte[][] SdkMarkers = Markers(Official.SdkMarker, Bilibili.SdkMarker);
        private static byte[][] Markers(string official, string bili)
        {
            return new[] { Encoding.ASCII.GetBytes(official), Encoding.Unicode.GetBytes(official),
                Encoding.ASCII.GetBytes(bili), Encoding.Unicode.GetBytes(bili) };
        }
        private static bool Contains(byte[] data, int count, byte[] needle)
        {
            int last = count - needle.Length;
            for (int i = 0; i <= last; i++)
            {
                i = Array.IndexOf(data, needle[0], i, last - i + 1);
                if (i < 0) break;
                int j = 1;
                while (j < needle.Length && data[i + j] == needle[j]) j++;
                if (j == needle.Length) return true;
            }
            return false;
        }
        private static string ReadChannel(string path, byte[][] markers)
        {
            const int block = 32768;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length > 128L * 1024 * 1024) return null;
                int overlap = Math.Max(markers[1].Length, markers[3].Length) - 1;
                var buffer = new byte[block + overlap];
                int carry = 0, read;
                bool official = false, bili = false;
                while ((read = stream.Read(buffer, carry, block)) > 0)
                {
                    int count = carry + read;
                    official = official || Contains(buffer, count, markers[0]) || Contains(buffer, count, markers[1]);
                    bili = bili || Contains(buffer, count, markers[2]) || Contains(buffer, count, markers[3]);
                    if (official && bili) return null;
                    carry = Math.Min(overlap, count);
                    Buffer.BlockCopy(buffer, count - carry, buffer, 0, carry);
                }
                return official ? Official.Id : bili ? Bilibili.Id : null;
            }
        }
        public static string IdentifyLauncher(string path)
        {
            if (!Detection.ValidLauncher(path)) return null;
            try { return ReadChannel(path, LauncherMarkers); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
        public static string IdentifyGame(string path)
        {
            if (!Detection.ValidGame(path)) return null;
            try { return ReadChannel(Path.Combine(Path.GetDirectoryName(path), "u8_channel.dll"), SdkMarkers); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
        public bool MatchesPage(string url, string launcher)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || !uri.IsFile || uri.IsUnc || !String.IsNullOrEmpty(uri.Host)) return false;
            string root = Path.GetDirectoryName(Path.GetFullPath(launcher)) + Path.DirectorySeparatorChar;
            string path = Path.GetFullPath(uri.LocalPath);
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || path.IndexOf("\\res\\web\\", StringComparison.OrdinalIgnoreCase) < 0) return false;
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string pair in uri.Fragment.TrimStart('#', '?').Split('&'))
            {
                int equals = pair.IndexOf('='); if (equals < 0) continue;
                string key = Uri.UnescapeDataString(pair.Substring(0, equals));
                if (values.ContainsKey(key)) return false;
                values[key] = Uri.UnescapeDataString(pair.Substring(equals + 1));
            }
            return Is(values, "app_code", "6LL0KJuqHBVz33WK") && Is(values, "region", "cn") && Is(values, "is_game", "true") &&
                Is(values, "channel", Number) && Is(values, "sub_channel", Number) && Is(values, "launcher_channel_name", Id);
        }
        private static bool Is(Dictionary<string, string> values, string key, string expected)
        { string value; return values.TryGetValue(key, out value) && value == expected; }
        public string StartScript(bool click)
        {
            return @"(function() {
                const p = new URLSearchParams(location.hash.replace(/^#\??/, ''));
                if (p.get('app_code') !== '6LL0KJuqHBVz33WK' || p.get('region') !== 'cn' || p.get('is_game') !== 'true' ||
                    p.get('channel') !== " + App.Json.Serialize(Number) + @" || p.get('sub_channel') !== " + App.Json.Serialize(Number) + @" ||
                    p.get('launcher_channel_name') !== " + App.Json.Serialize(Id) + @") return 'wrong-page';
                const visible = e => !!(e.offsetWidth && e.offsetHeight && e.getClientRects().length);
                const nodes = Array.from(document.querySelectorAll('.clamp-text-2,button,[role=button],.cursor-pointer')).filter(visible);
                const ready = [];
                for (const node of nodes) {
                    if (node.textContent.replace(/\s/g, '') !== '开始游戏') continue;
                    const target = node.closest('button,[role=button],.cursor-pointer');
                    if (target && !ready.some(e => e.target === target)) ready.push({ node, target });
                }
                const labels = nodes.map(e => e.textContent.replace(/\s/g, ''));
                // Leave downloads and updates to the user; never click through them.
                if (!ready.length && labels.some(t => /^(下载游戏|更新游戏|继续下载|继续更新|暂停下载|暂停更新|下载中|更新中|校验中|解压中|安装中|准备更新|准备下载)/.test(t)))
                    return 'update: ' + labels.join(' / ').slice(0, 180);
                if (ready.length !== 1) return 'not-ready: ' + nodes.map(e => e.textContent.trim()).join(' / ').slice(0, 180);
                const e = ready[0].node, target = ready[0].target;
                if (!target || target.closest('.cursor-not-allowed,[disabled],[aria-disabled=true]')) return 'disabled';
                const r = e.getBoundingClientRect(), top = document.elementFromPoint(r.x + r.width/2, r.y + r.height/2);
                if (!top || !target.contains(top)) return 'covered';
                " + (click ? "e.click(); return 'clicked';" : "return 'ready';") + @"
            })()";
        }
    }
}

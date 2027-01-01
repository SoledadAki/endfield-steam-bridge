using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace EndfieldSteamBridge
{
    internal sealed class MainForm : Form
    {
        private readonly Bitmap backgroundArt;
        private readonly Color ink = Color.FromArgb(32, 45, 57), blue = Color.FromArgb(26, 112, 180), muted = Color.FromArgb(92, 108, 120);
        private Label account, client, installed, status, headline;
        private ComboBox server;
        private TextBox launcher, game;
        private string selectedLauncher, selectedGame;
        private Button enable, restore, sync, refresh, chooseLauncher, chooseGame;
        private DetectionResult current;
        private bool busy, previewRendering;
        public MainForm()
        {
            using (var stream = typeof(MainForm).Assembly.GetManifestResourceStream("EndfieldSteamBridge.Background"))
            using (var image = Image.FromStream(stream)) backgroundArt = new Bitmap(image);
            DoubleBuffered = true;
            ResizeRedraw = true;
            Text = "Endfield Steam Bridge · 终末地版";
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = new Font("Microsoft YaHei UI", 9.5f);
            ForeColor = ink; BackColor = Color.FromArgb(240, 243, 245);
            StartPosition = FormStartPosition.CenterScreen; ClientSize = new Size(820, 750);
            MinimumSize = new Size(820, 785); AutoScaleMode = AutoScaleMode.Dpi;
            var layout = new BufferedLayoutPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Padding = new Padding(32, 24, 32, 20), ColumnCount = 1, RowCount = 7 };
            foreach (int height in new[] { 32, 64, 8 }) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            foreach (int height in new[] { 64, 40, 28 }) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            Controls.Add(layout);
            layout.Controls.Add(MakeLabel("终末地版  /  STEAM BRIDGE                                  v" + App.Version, 10, muted), 0, 0);
            headline = MakeLabel("官服终末地接入Steam启动", 26, ink); layout.Controls.Add(headline, 0, 1);

            var card = new BufferedLayoutPanel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(184, Color.White), Padding = new Padding(20, 14, 20, 10), ColumnCount = 1, RowCount = 10, Margin = new Padding(0) };
            foreach (int h in new[] { 25, 40, 25, 40, 33, 42, 42, 25, 36 }) card.RowStyles.Add(new RowStyle(SizeType.Absolute, h));
            card.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.Controls.Add(card, 0, 3);
            card.Controls.Add(MakeLabel("01   STEAM 账号与游戏库", 10, muted), 0, 0);
            account = MakeLabel("正在检测…", 11, ink); card.Controls.Add(account, 0, 1);
            card.Controls.Add(MakeLabel("02   国服客户端", 10, muted), 0, 2);
            var serverRow = new BufferedLayoutPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, ColumnCount = 2, Margin = new Padding(0, 0, 0, 6) };
            serverRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 60)); serverRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            serverRow.Controls.Add(MakeLabel("服务器", 9, muted), 0, 0);
            server = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230, Margin = new Padding(0, 3, 0, 0) };
            server.Items.AddRange(GameChannel.All); server.SelectedItem = GameChannel.Official;
            if (File.Exists(App.ConfigPath))
            {
                try { server.SelectedItem = GameChannel.Get(App.Load<RuntimeConfig>(App.ConfigPath).ChannelId); }
                catch (Exception) { /* Normal detection will report an unreadable existing config. */ }
            }
            serverRow.Controls.Add(server, 1, 0); card.Controls.Add(serverRow, 0, 3);
            client = MakeLabel("正在查找鹰角启动器与国服…", 10, ink); card.Controls.Add(client, 0, 4);
            card.Controls.Add(PathRow("启动器", out launcher, out chooseLauncher), 0, 5);
            card.Controls.Add(PathRow("客户端", out game, out chooseGame), 0, 6);
            card.Controls.Add(MakeLabel("03   载入状态", 10, muted), 0, 7);
            installed = MakeLabel("尚未载入", 10, ink); card.Controls.Add(installed, 0, 8);
            chooseLauncher.Click += delegate { Choose(true); }; chooseGame.Click += delegate { Choose(false); };
            server.SelectedIndexChanged += async delegate
            {
                if (busy) return;
                selectedLauncher = selectedGame = null;
                launcher.Clear(); game.Clear(); await RefreshDetection();
            };
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Padding = new Padding(0, 12, 0, 0), Margin = new Padding(0) };
            enable = MakeButton("一键载入国服", 190, true); restore = MakeButton("撤回载入国服", 190, false); sync = MakeButton("同步游戏更新", 150, false); refresh = MakeButton("重新检测", 126, false);
            actions.Controls.AddRange(new Control[] { enable, restore, sync, refresh }); layout.Controls.Add(actions, 0, 4);
            enable.Click += async delegate { await Mutate(report => InstallService.Enable(current, report, ShowConflict), "载入完成。等待 Steam 启动完成后，点击终末地的“开始游戏”。"); };
            restore.Click += async delegate { await Mutate(InstallService.Restore, "已撤回国服载入并恢复 Steam。等待客户端启动后，可检查游戏库按钮。"); };
            // The summary from the sync itself is the most useful outcome text.
            sync.Click += async delegate { await Mutate(InstallService.Sync, null); };
            refresh.Click += async delegate { await RefreshDetection(); };
            status = MakeLabel("首次使用请先登录 Steam，并将《明日方舟：终末地》添加入库。", 9.5f, muted);
            status.Padding = new Padding(0, 5, 0, 0); layout.Controls.Add(status, 0, 5);
            var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, WrapContents = false, Margin = new Padding(0) };
            var library = new LinkLabel { Text = "打开 Steam 游戏库", AutoSize = true, BackColor = Color.Transparent, LinkColor = blue, Margin = new Padding(0, 0, 22, 0) };
            library.LinkClicked += delegate { Process.Start("steam://nav/games/details/" + App.AppId); };
            var logs = new LinkLabel { Text = "安装备份", AutoSize = true, BackColor = Color.Transparent, LinkColor = blue, Margin = new Padding(0, 0, 22, 0) };
            logs.LinkClicked += delegate { Directory.CreateDirectory(App.Home); Process.Start("explorer.exe", Arguments.Quote(App.Home)); };
            var project = new LinkLabel { Text = "项目已开源！喜欢的话请给该项目点个⭐", AutoSize = true, BackColor = Color.Transparent, LinkColor = blue, LinkBehavior = LinkBehavior.HoverUnderline, Cursor = Cursors.Hand, Margin = new Padding(0) };
            project.LinkClicked += delegate { Process.Start(new ProcessStartInfo("https://github.com/SoledadAki/endfield-steam-bridge") { UseShellExecute = true }); };
            footer.Controls.Add(library); footer.Controls.Add(logs); footer.Controls.Add(project); layout.Controls.Add(footer, 0, 6);
            Shown += async delegate { if (!previewRendering) await RefreshDetection(); };
            FormClosing += delegate(object s, FormClosingEventArgs e) { if (busy) { e.Cancel = true; status.Text = "正在处理，请等待当前操作完成。"; } };
            SetBusy(true);
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (backgroundArt == null || ClientSize.Width == 0 || ClientSize.Height == 0) { base.OnPaintBackground(e); return; }
            float scale = Math.Max((float)ClientSize.Width / backgroundArt.Width, (float)ClientSize.Height / backgroundArt.Height);
            float width = backgroundArt.Width * scale, height = backgroundArt.Height * scale;
            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            e.Graphics.DrawImage(backgroundArt, (ClientSize.Width - width) / 2, (ClientSize.Height - height) / 2, width, height);
            // Keep the illustration visible behind the translucent content;
            // the stronger wash at the edges keeps the heading and notes readable.
            using (var wash = new LinearGradientBrush(ClientRectangle, Color.White, Color.White, 90f))
            {
                wash.InterpolationColors = new ColorBlend {
                    Colors = new[] { Color.FromArgb(202, Color.White), Color.FromArgb(126, Color.White), Color.FromArgb(24, Color.White), Color.FromArgb(24, Color.White), Color.FromArgb(218, Color.White) },
                    Positions = new[] { 0f, .24f, .40f, .74f, 1f }
                };
                e.Graphics.FillRectangle(wash, ClientRectangle);
            }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing && backgroundArt != null) backgroundArt.Dispose();
            base.Dispose(disposing);
        }
        private sealed class BufferedLayoutPanel : TableLayoutPanel
        {
            public BufferedLayoutPanel() { DoubleBuffered = true; ResizeRedraw = true; }
        }
        private Label MakeLabel(string text, float size, Color color)
        { return new Label { Text = text, Font = new Font("Microsoft YaHei UI", size), ForeColor = color, BackColor = Color.Transparent, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Margin = new Padding(0) }; }
        private Button MakeButton(string text, int width, bool primary)
        {
            var b = new Button { Text = text, Width = width, Height = 40, FlatStyle = FlatStyle.Flat, BackColor = primary ? blue : Color.White, ForeColor = primary ? Color.White : ink, Margin = new Padding(0, 0, 12, 0), Cursor = Cursors.Hand };
            b.FlatAppearance.BorderColor = primary ? blue : Color.FromArgb(200, 210, 218); return b;
        }
        private Control PathRow(string title, out TextBox text, out Button browse)
        {
            var row = new BufferedLayoutPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, ColumnCount = 3, Margin = new Padding(0, 0, 0, 6) };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 76)); row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64));
            row.Controls.Add(MakeLabel(title, 9, muted), 0, 0);
            text = new TextBox { Dock = DockStyle.Fill, ReadOnly = true, BackColor = Color.FromArgb(247, 249, 250), BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 3, 8, 0), Font = new Font("Microsoft YaHei UI", 9) };
            browse = MakeButton("选择", 60, false); browse.Dock = DockStyle.Fill; browse.Height = 30; browse.Margin = new Padding(0);
            row.Controls.Add(text, 1, 0); row.Controls.Add(browse, 2, 0); return row;
        }
        private async void Choose(bool isLauncher)
        {
            using (var dialog = new OpenFileDialog { Filter = isLauncher ? "鹰角启动器 (Launcher.exe)|Launcher.exe" : "国服终末地 (Endfield.exe)|Endfield.exe", Title = isLauncher ? "选择国服鹰角启动器根目录中的 Launcher.exe" : "选择国服游戏目录中的 Endfield.exe", CheckFileExists = true })
                if (dialog.ShowDialog(this) == DialogResult.OK) { if (isLauncher) selectedLauncher = dialog.FileName; else selectedGame = dialog.FileName; await RefreshDetection(); }
        }
        private void SetBusy(bool value)
        {
            busy = value;
            refresh.Enabled = chooseLauncher.Enabled = chooseGame.Enabled = server.Enabled = !value;
            bool stateExists = File.Exists(App.StatePath);
            enable.Enabled = !value && !stateExists && current != null && current.Error == null && current.Account != null && current.Account.Known && current.Account.Owned && current.ClientReady;
            restore.Enabled = !value && stateExists && current != null && current.Installation != null;
            sync.Enabled = !value && stateExists && current != null && current.Installation != null && current.Installation.Phase == "enabled";
        }
        private async Task RefreshDetection()
        {
            SetBusy(true); status.Text = "正在读取当前 Steam 账号与国服安装位置…";
            string l = selectedLauncher, g = selectedGame;
            string channelId = ((GameChannel)server.SelectedItem).Id;
            try { current = await Task.Run(() => Detection.Scan(l, g, channelId)); Populate(); }
            finally { SetBusy(false); }
        }
        private void Populate()
        {
            var a = current.Account;
            var channel = (GameChannel)server.SelectedItem;
            headline.Text = channel == GameChannel.Official ? "官服终末地接入Steam启动" : "B服终末地接入Steam启动";
            account.Text = a == null || !a.Known ? (a == null ? "Steam 未就绪" : a.Error) : (a.Owned ? "已拥有终末地  ·  " : "尚未拥有终末地  ·  ") + (a.Name ?? a.SteamId.ToString());
            account.ForeColor = a != null && a.Known && a.Owned ? blue : Color.FromArgb(162, 85, 30);
            launcher.Text = current.Launcher ?? selectedLauncher ?? ""; game.Text = current.Game ?? selectedGame ?? "";
            client.Text = current.GameStatus ?? "等待 Steam 检测完成";
            var state = current.Installation;
            installed.Text = state == null ? (File.Exists(App.StatePath) ? "无法读取载入记录，请保留备份。" : "尚未载入。原来的 Steam 游戏文件会保留。") : state.Phase != "enabled" ? "上次操作尚未完成，请点击“撤回载入国服”还原。"
                : current.UpdatePending ? "已载入" + GameChannel.Get(state.ChannelId).Name + "  ·  Steam 提示有更新，请勿在 Steam 中下载" : "已载入" + GameChannel.Get(state.ChannelId).Name;
            installed.ForeColor = current.UpdatePending ? Color.FromArgb(162, 85, 30) : ink;
            status.Text = current.Error ?? (a == null || !a.Known ? "请确认 Steam 已在线登录，再点“重新检测”。" : !a.Owned ? "请先在 Steam 商店将终末地免费添加入库，再重新检测。"
                : current.UpdatePending ? "游戏更新后请点击“同步游戏更新”跳过国际服下载，国服请在鹰角启动器中更新。操作时会重启 Steam。" : "操作时会重启 Steam，请先关闭游戏与启动器。");
        }
        private void ShowConflict(string directory)
        {
            if (InvokeRequired) { Invoke(new Action<string>(ShowConflict), directory); return; }
            using (var dialog = new Form { Text = "请检查安装目录", Font = Font, BackColor = Color.White,
                StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
                MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink })
            {
                var panel = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(20) };
                panel.Controls.Add(new Label { Text = "无法确认旧文件或安装记录，已保留原文件。", ForeColor = ink, AutoSize = true });
                var path = new TextBox { Text = directory, ReadOnly = true, Width = 384, BorderStyle = BorderStyle.None,
                    BackColor = Color.White, ForeColor = muted, Margin = new Padding(3, 10, 3, 20) };
                panel.Controls.Add(path);
                var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
                var open = MakeButton("打开目录", 120, true); open.DialogResult = DialogResult.Retry;
                var cancel = MakeButton("取消", 120, false); cancel.DialogResult = DialogResult.Cancel;
                buttons.Controls.AddRange(new Control[] { open, cancel }); panel.Controls.Add(buttons);
                dialog.Controls.Add(panel); dialog.CancelButton = cancel; dialog.ActiveControl = cancel;
                var choice = dialog.ShowDialog(this);
                if (choice == DialogResult.Retry && Directory.Exists(directory))
                    Process.Start(new ProcessStartInfo("explorer.exe", Arguments.Quote(directory)) { UseShellExecute = false });
            }
        }
        private async Task Mutate(Action<Action<string>> operation, string done)
        {
            SetBusy(true);
            string last = null;
            Action<string> report = message => { last = message; if (!IsDisposed) BeginInvoke((Action)(() => status.Text = message)); };
            string outcome = null; bool succeeded = false;
            try
            {
                await Task.Run(() => operation(report));
                outcome = done ?? last; succeeded = true;
            }
            catch (OperationCanceledException) { outcome = "已取消载入，未修改文件。"; }
            catch (Exception e) { outcome = App.UserMessage(e); MessageBox.Show(this, outcome, "操作未完成", MessageBoxButtons.OK, MessageBoxIcon.Information); }
            finally
            {
                if (current == null) current = new DetectionResult();
                try { current.Installation = File.Exists(App.StatePath) ? App.Load<Installation>(App.StatePath) : null; }
                catch (Exception) { current.Installation = null; outcome = "无法读取载入记录，请保留备份。"; }
                if (succeeded) current.UpdatePending = false;
                Populate(); status.Text = outcome; SetBusy(false);
            }
        }
        public void SavePreview(string path, string channelId = null)
        {
            previewRendering = true; server.SelectedItem = GameChannel.Get(channelId); CreateControl(); current = Detection.Scan(null, null, ((GameChannel)server.SelectedItem).Id); Populate(); SetBusy(false); Show(); ActiveControl = refresh; launcher.SelectionLength = 0; Application.DoEvents();
            using (var bitmap = new Bitmap(Width, Height)) { DrawToBitmap(bitmap, new Rectangle(0, 0, Width, Height)); bitmap.Save(path); }
            Hide();
        }
    }
}

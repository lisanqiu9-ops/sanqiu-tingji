using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("三秋听记正在更新")]
[assembly: AssemblyProduct("三秋听记")]
[assembly: AssemblyDescription("三秋听记更新进度提示窗")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace SanqiuTingji.UpdaterUi
{
    internal sealed class Options
    {
        public int OldPid;
        public string Version = "";
        public string Language = "zh-CN";
        public string InstallDir = "";
        public string ShownEvent = "";
        public string ReadyEvent = @"Local\SanqiuTingji.update-ready";
        public int TimeoutSeconds = 120;
        public string SnapshotPath = "";
        public string SnapshotState = "installing";
        public bool IsEnglish
        {
            get { return Language != null && Language.StartsWith("en", StringComparison.OrdinalIgnoreCase); }
        }

        public static Options Parse(string[] args)
        {
            var opt = new Options();
            if (args == null) return opt;
            for (int i = 0; i < args.Length; i++)
            {
                string key = args[i];
                string val = i + 1 < args.Length ? args[i + 1] : null;
                if (val == null) continue;
                if (key == "--old-pid")
                {
                    int pid;
                    if (int.TryParse(val, out pid) && pid > 0) opt.OldPid = pid;
                    i++;
                }
                else if (key == "--version") { opt.Version = val.Trim().TrimStart('v', 'V'); i++; }
                else if (key == "--lang") { opt.Language = val.Trim(); i++; }
                else if (key == "--install-dir") { opt.InstallDir = NormalizeDir(val); i++; }
                else if (key == "--shown-event") { opt.ShownEvent = val.Trim(); i++; }
                else if (key == "--ready-event") { opt.ReadyEvent = val.Trim(); i++; }
                else if (key == "--timeout-sec")
                {
                    int sec;
                    if (int.TryParse(val, out sec) && sec >= 2 && sec <= 600) opt.TimeoutSeconds = sec;
                    i++;
                }
                else if (key == "--snapshot") { opt.SnapshotPath = val.Trim(); i++; }
                else if (key == "--state") { opt.SnapshotState = val.Trim().ToLowerInvariant(); i++; }
            }
            return opt;
        }

        private static string NormalizeDir(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            try
            {
                return Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            Options opt = Options.Parse(args);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (!string.IsNullOrEmpty(opt.SnapshotPath))
            {
                using (var form = new UpdatingForm(opt, true))
                {
                    form.RenderSnapshot(opt.SnapshotPath);
                }
                return 0;
            }

            using (var form = new UpdatingForm(opt, false))
            {
                Application.Run(form);
            }
            return 0;
        }
    }

    internal enum Stage
    {
        Preparing,
        Installing,
        Restarting,
        Fallback
    }

    internal sealed class UpdatingForm : Form
    {
        private const int WM_NCLBUTTONDOWN = 0x00A1;
        private const int HTCAPTION = 0x0002;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;
        private const int DWMWA_BORDER_COLOR = 34;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint SYNCHRONIZE = 0x00100000;
        private const uint WAIT_OBJECT_0 = 0x00000000;

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, int flags, StringBuilder exeName, ref int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private readonly Options opt;
        private readonly bool snapshotMode;
        private readonly float dpiScale;
        private readonly Icon appIcon;
        private readonly Bitmap logoBitmap;
        private readonly EventWaitHandle readyEvent;
        private readonly System.Windows.Forms.Timer animTimer;
        private readonly System.Windows.Forms.Timer pollTimer;
        private readonly Stopwatch clock = Stopwatch.StartNew();

        private readonly Font titleFont;
        private readonly Font subtitleFont;
        private readonly Font hintFont;
        private readonly Font btnFont;

        private Stage stage = Stage.Preparing;
        private double phase = 0.28;
        private bool oldExited;
        private long oldExitedMs;
        private bool sawUpdater;
        private long updaterExitedMs = -1;
        private long newAppSeenMs = -1;
        private long fallbackAtMs = -1;
        private bool shownSignaled;

        private Rectangle minRect;
        private Rectangle closeRect;
        private Rectangle actionBtnRect;
        private Rectangle progressRect;
        private bool hoverMin;
        private bool hoverClose;
        private bool hoverAction;

        public UpdatingForm(Options opt, bool snapshotMode)
        {
            this.opt = opt;
            this.snapshotMode = snapshotMode;

            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
            {
                dpiScale = g.DpiX / 96f;
                if (dpiScale < 1f) dpiScale = 1f;
            }

            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.UserPaint |
                ControlStyles.ResizeRedraw,
                true);

            Text = opt.IsEnglish ? "Updating SanqiuTingji" : "三秋听记正在更新";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = snapshotMode ? FormStartPosition.Manual : FormStartPosition.CenterScreen;
            if (snapshotMode) Location = new Point(-32000, -32000);
            ShowInTaskbar = !snapshotMode;
            MaximizeBox = false;
            MinimizeBox = true;
            BackColor = Color.White;
            ClientSize = new Size(S(436), S(156));

            appIcon = LoadAppIcon();
            if (appIcon != null) Icon = appIcon;
            logoBitmap = LoadLogoBitmap(appIcon, S(52));

            titleFont = new Font("Microsoft YaHei UI", 11.8f, FontStyle.Bold, GraphicsUnit.Point);
            subtitleFont = new Font("Microsoft YaHei UI", 9.0f, FontStyle.Regular, GraphicsUnit.Point);
            hintFont = new Font("Microsoft YaHei UI", 8.0f, FontStyle.Regular, GraphicsUnit.Point);
            btnFont = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Regular, GraphicsUnit.Point);

            UpdateLayoutRects();

            if (snapshotMode)
            {
                ApplySnapshotState(opt.SnapshotState);
                return;
            }

            readyEvent = TryCreateReadyEvent(opt.ReadyEvent);
            if (opt.OldPid <= 0)
            {
                oldExited = true;
                oldExitedMs = 0;
                stage = Stage.Installing;
            }

            animTimer = new System.Windows.Forms.Timer();
            animTimer.Interval = 28;
            animTimer.Tick += OnAnimTick;
            animTimer.Start();

            pollTimer = new System.Windows.Forms.Timer();
            pollTimer.Interval = 250;
            pollTimer.Tick += OnPollTick;
            pollTimer.Start();
        }

        private int S(int px)
        {
            return (int)Math.Round(px * dpiScale);
        }

        private void UpdateLayoutRects()
        {
            int btnW = S(28);
            int btnH = S(26);
            int top = S(12);
            closeRect = new Rectangle(ClientSize.Width - S(14) - btnW, top, btnW, btnH);
            minRect = new Rectangle(closeRect.Left - S(4) - btnW, top, btnW, btnH);
            progressRect = new Rectangle(S(24), S(104), ClientSize.Width - S(48), S(7));
            int actW = S(78);
            int actH = S(28);
            actionBtnRect = new Rectangle(ClientSize.Width - S(24) - actW, ClientSize.Height - S(18) - actH, actW, actH);
        }

        private void ApplySnapshotState(string state)
        {
            if (state == "preparing") stage = Stage.Preparing;
            else if (state == "restarting") stage = Stage.Restarting;
            else if (state == "fallback") stage = Stage.Fallback;
            else stage = Stage.Installing;
            phase = 0.34;
        }

        public void RenderSnapshot(string outputPath)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (var bmp = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    PaintCard(g, true);
                }
                bmp.Save(outputPath, ImageFormat.Png);
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int pref = DWMWCP_ROUND;
                int hr = DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
                if (hr == 0)
                {
                    int borderBgr = 0x00E6DCE0; // soft cool rim (#E0DCE6)
                    DwmSetWindowAttribute(Handle, DWMWA_BORDER_COLOR, ref borderBgr, sizeof(int));
                }
            }
            catch
            {
                // Windows 10 or non-DWM environment: fall back cleanly to our GDI+ border.
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            SignalShownEvent();
        }

        private void SignalShownEvent()
        {
            if (shownSignaled || string.IsNullOrEmpty(opt.ShownEvent)) return;
            shownSignaled = true;
            try
            {
                EventWaitHandle ev;
                if (EventWaitHandle.TryOpenExisting(opt.ShownEvent, out ev))
                {
                    using (ev) ev.Set();
                }
            }
            catch
            {
                // Never fail UI startup over a signaling race.
            }
        }

        private void OnAnimTick(object sender, EventArgs e)
        {
            if (stage == Stage.Fallback)
            {
                animTimer.Stop();
                Invalidate();
                return;
            }
            phase += 0.017;
            if (phase >= 1.0) phase -= 1.0;
            Invalidate(new Rectangle(progressRect.Left - 2, progressRect.Top - 2, progressRect.Width + 4, progressRect.Height + 4));
        }

        private void OnPollTick(object sender, EventArgs e)
        {
            long elapsedMs = clock.ElapsedMilliseconds;
            if (readyEvent != null && readyEvent.WaitOne(0))
            {
                Close();
                return;
            }

            if (elapsedMs >= opt.TimeoutSeconds * 1000L)
            {
                Close();
                return;
            }

            if (stage == Stage.Fallback)
            {
                if (IsNewAppRunning())
                {
                    Close();
                    return;
                }
                if (fallbackAtMs >= 0 && elapsedMs - fallbackAtMs >= 30000L)
                {
                    Close();
                }
                return;
            }

            if (!oldExited)
            {
                if (!IsProcessAlive(opt.OldPid))
                {
                    oldExited = true;
                    oldExitedMs = elapsedMs;
                    SetStage(Stage.Installing);
                }
                return;
            }

            if (IsNewAppRunning())
            {
                SetStage(Stage.Restarting);
                if (newAppSeenMs < 0) newAppSeenMs = elapsedMs;
                else if (elapsedMs - newAppSeenMs >= 600L)
                {
                    Close();
                }
                return;
            }

            bool updaterRunning = IsUpdaterRunning();
            if (updaterRunning)
            {
                sawUpdater = true;
                updaterExitedMs = -1;
                SetStage(Stage.Installing);
                return;
            }

            if (sawUpdater)
            {
                if (updaterExitedMs < 0)
                {
                    updaterExitedMs = elapsedMs;
                    SetStage(Stage.Restarting);
                }
                else if (elapsedMs - updaterExitedMs >= 10000L)
                {
                    EnterFallback(elapsedMs);
                }
            }
            else if (elapsedMs - oldExitedMs >= 15000L)
            {
                EnterFallback(elapsedMs);
            }
        }

        private void SetStage(Stage next)
        {
            if (stage == next) return;
            stage = next;
            Invalidate();
        }

        private void EnterFallback(long nowMs)
        {
            stage = Stage.Fallback;
            fallbackAtMs = nowMs;
            Invalidate();
        }

        private string GetTitleText()
        {
            if (stage == Stage.Fallback)
                return opt.IsEnglish ? "Update finished" : "更新程序已结束";
            return opt.IsEnglish ? "Updating SanqiuTingji" : "三秋听记正在更新";
        }

        private string GetSubtitleText()
        {
            string ver = string.IsNullOrEmpty(opt.Version) ? "" : " v" + opt.Version;
            if (opt.IsEnglish)
            {
                switch (stage)
                {
                    case Stage.Preparing:
                        return "Preparing to install" + ver + "...";
                    case Stage.Restarting:
                        return "Installation complete. Reopening SanqiuTingji...";
                    case Stage.Fallback:
                        return "If SanqiuTingji did not reopen automatically, please launch it manually.";
                    default:
                        return "Installing" + ver + ". SanqiuTingji will reopen automatically...";
                }
            }
            switch (stage)
            {
                case Stage.Preparing:
                    return "正在准备安装" + ver + "…";
                case Stage.Restarting:
                    return "安装已完成，正在重新打开三秋听记…";
                case Stage.Fallback:
                    return "如未自动打开，请从桌面或开始菜单手动启动三秋听记。";
                default:
                    return "正在安装" + ver + "，完成后会自动重新打开…";
            }
        }

        private string GetHintText()
        {
            if (stage == Stage.Fallback)
                return opt.IsEnglish ? "This window will close automatically." : "此提示窗将自动关闭";
            return opt.IsEnglish
                ? "Please wait. Closing this window won't interrupt the update."
                : "请稍候，关闭此窗口不会中断后台更新";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            PaintCard(e.Graphics, false);
        }

        private void PaintCard(Graphics g, bool drawRoundedOuter)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Rectangle bounds = new Rectangle(0, 0, ClientSize.Width, ClientSize.Height);
            GraphicsPath outer = null;
            GraphicsState outerClip = null;
            if (drawRoundedOuter)
            {
                g.Clear(Color.Transparent);
                outer = RoundedRect(new RectangleF(0.5f, 0.5f, bounds.Width - 1f, bounds.Height - 1f), S(14));
                using (var bg = new LinearGradientBrush(bounds, Color.FromArgb(255, 255, 255), Color.FromArgb(247, 250, 255), 90f))
                {
                    g.FillPath(bg, outer);
                }
                outerClip = g.Save();
                g.SetClip(outer);
            }
            else
            {
                using (var bg = new LinearGradientBrush(bounds, Color.FromArgb(255, 255, 255), Color.FromArgb(247, 250, 255), 90f))
                {
                    g.FillRectangle(bg, bounds);
                }
            }

            // Subtle top accent sheen matching SanqiuTingji Liquid Glass identity.
            using (var sheen = new LinearGradientBrush(
                new Rectangle(0, 0, bounds.Width, S(3)),
                Color.FromArgb(0x36, 0xA8, 0xFF),
                Color.FromArgb(0x00, 0x66, 0xE0),
                0f))
            {
                g.FillRectangle(sheen, 0, 0, bounds.Width, S(3));
            }

            // App mark on left.
            int logoSize = S(48);
            Rectangle logoRect = new Rectangle(S(24), S(26), logoSize, logoSize);
            if (logoBitmap != null)
            {
                g.DrawImage(logoBitmap, logoRect);
            }

            // Window control buttons (minimize, hide/close).
            DrawCaptionButton(g, minRect, hoverMin, false);
            DrawCaptionButton(g, closeRect, hoverClose, true);

            // Heading and stage status.
            int textX = logoRect.Right + S(16);
            int textW = minRect.Left - textX - S(8);
            RectangleF titleRect = new RectangleF(textX, S(25), textW, S(26));
            RectangleF subRect = new RectangleF(textX, S(53), ClientSize.Width - textX - S(24), S(42));

            g.TextRenderingHint = drawRoundedOuter ? TextRenderingHint.AntiAliasGridFit : TextRenderingHint.ClearTypeGridFit;
            using (var titleBrush = new SolidBrush(Color.FromArgb(0x14, 0x18, 0x24)))
            using (var subBrush = new SolidBrush(Color.FromArgb(0x5B, 0x64, 0x76)))
            using (var hintBrush = new SolidBrush(Color.FromArgb(0x8A, 0x93, 0xA6)))
            using (var leftMid = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            using (var leftWrap = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisWord })
            using (var centerMid = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString(GetTitleText(), titleFont, titleBrush, titleRect, leftMid);
                g.DrawString(GetSubtitleText(), subtitleFont, subBrush, subRect, leftWrap);

                if (stage != Stage.Fallback)
                {
                    DrawProgressBar(g, progressRect);
                    RectangleF hintRect = new RectangleF(S(24), progressRect.Bottom + S(11), ClientSize.Width - S(48), S(22));
                    g.DrawString(GetHintText(), hintFont, hintBrush, hintRect, leftMid);
                }
                else
                {
                    RectangleF hintRect = new RectangleF(S(24), actionBtnRect.Top, actionBtnRect.Left - S(32), actionBtnRect.Height);
                    g.DrawString(GetHintText(), hintFont, hintBrush, hintRect, leftMid);

                    using (GraphicsPath bp = RoundedRect(actionBtnRect, S(8)))
                    using (var fill = new SolidBrush(hoverAction ? Color.FromArgb(0x00, 0x66, 0xE0) : Color.FromArgb(0x00, 0x7A, 0xFF)))
                    {
                        g.FillPath(fill, bp);
                    }
                    g.DrawString(opt.IsEnglish ? "Close" : "关闭", btnFont, Brushes.White, actionBtnRect, centerMid);
                }
            }

            if (drawRoundedOuter)
            {
                g.Restore(outerClip);
                using (var border = new Pen(Color.FromArgb(215, 224, 238), 1f))
                {
                    g.DrawPath(border, outer);
                }
                outer.Dispose();
            }
            else
            {
                using (var border = new Pen(Color.FromArgb(222, 229, 240), 1f))
                {
                    g.DrawRectangle(border, 0, 0, bounds.Width - 1, bounds.Height - 1);
                }
            }
        }

        private void DrawCaptionButton(Graphics g, Rectangle rect, bool hovered, bool isClose)
        {
            if (hovered)
            {
                using (GraphicsPath hp = RoundedRect(rect, S(6)))
                using (var fill = new SolidBrush(isClose ? Color.FromArgb(24, 0xFF, 0x3B, 0x30) : Color.FromArgb(16, 0x14, 0x18, 0x24)))
                {
                    g.FillPath(fill, hp);
                }
            }
            Color stroke = hovered && isClose ? Color.FromArgb(0xD9, 0x2D, 0x20) : Color.FromArgb(0x6B, 0x72, 0x80);
            float cx = rect.Left + rect.Width / 2f;
            float cy = rect.Top + rect.Height / 2f;
            float r = 4.2f * dpiScale;
            using (var pen = new Pen(stroke, 1.4f * dpiScale))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                if (isClose)
                {
                    g.DrawLine(pen, cx - r, cy - r, cx + r, cy + r);
                    g.DrawLine(pen, cx + r, cy - r, cx - r, cy + r);
                }
                else
                {
                    g.DrawLine(pen, cx - r, cy + 0.5f, cx + r, cy + 0.5f);
                }
            }
        }

        private void DrawProgressBar(Graphics g, Rectangle rect)
        {
            float radius = rect.Height / 2f;
            using (GraphicsPath track = RoundedRect(rect, radius))
            using (var trackBrush = new SolidBrush(Color.FromArgb(0xE6, 0xEE, 0xFB)))
            {
                g.FillPath(trackBrush, track);

                GraphicsState saved = g.Save();
                g.SetClip(track);

                if (stage == Stage.Restarting)
                {
                    using (var fill = new LinearGradientBrush(rect, Color.FromArgb(0x28, 0x99, 0xFF), Color.FromArgb(0x00, 0x7A, 0xFF), 0f))
                    {
                        g.FillRectangle(fill, rect);
                    }
                }
                else
                {
                    // Smooth ease-in-out sliding pill indicator.
                    double eased = 0.5 - 0.5 * Math.Cos(phase * Math.PI * 2.0);
                    float barW = rect.Width * 0.34f;
                    float travel = rect.Width + barW;
                    float left = rect.Left - barW + (float)(phase * travel);
                    float pillW = barW * (0.85f + 0.25f * (float)eased);
                    RectangleF pill = new RectangleF(left, rect.Top, pillW, rect.Height);
                    using (GraphicsPath pillPath = RoundedRect(pill, radius))
                    using (var pillBrush = new LinearGradientBrush(
                        pill,
                        Color.FromArgb(0x36, 0xA8, 0xFF),
                        Color.FromArgb(0x00, 0x68, 0xE6),
                        0f))
                    {
                        g.FillPath(pillBrush, pillPath);
                    }
                }

                g.Restore(saved);
            }
        }

        private static GraphicsPath RoundedRect(RectangleF rect, float radius)
        {
            float d = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));
            var path = new GraphicsPath();
            if (d <= 0.1f)
            {
                path.AddRectangle(rect);
                return path;
            }
            path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool m = minRect.Contains(e.Location);
            bool c = closeRect.Contains(e.Location);
            bool a = stage == Stage.Fallback && actionBtnRect.Contains(e.Location);
            if (m != hoverMin || c != hoverClose || a != hoverAction)
            {
                hoverMin = m;
                hoverClose = c;
                hoverAction = a;
                Cursor = (m || c || a) ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverMin || hoverClose || hoverAction)
            {
                hoverMin = hoverClose = hoverAction = false;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (minRect.Contains(e.Location))
            {
                WindowState = FormWindowState.Minimized;
                return;
            }
            if (closeRect.Contains(e.Location) || (stage == Stage.Fallback && actionBtnRect.Contains(e.Location)))
            {
                Close();
                return;
            }
            ReleaseCapture();
            SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
        }

        private static EventWaitHandle TryCreateReadyEvent(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            try
            {
                bool createdNew;
                var ev = new EventWaitHandle(false, EventResetMode.ManualReset, name, out createdNew);
                if (!createdNew) ev.Reset();
                return ev;
            }
            catch
            {
                return null;
            }
        }

        private static Icon LoadAppIcon()
        {
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("SanqiuTingji.ico"))
                {
                    if (s != null) return new Icon(s, new Size(48, 48));
                }
            }
            catch { }
            try
            {
                return Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch
            {
                return null;
            }
        }

        private static Bitmap LoadLogoBitmap(Icon icon, int size)
        {
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("SanqiuTingji.ico"))
                {
                    if (s != null)
                    {
                        using (var br = new BinaryReader(s))
                        {
                            // Multi-size ICO authored by Icons.SaveIco stores raw PNG entries (16..256px).
                            s.Position = 4;
                            int count = br.ReadUInt16();
                            int bestSize = -1;
                            int bestLen = 0;
                            int bestOffset = 0;
                            int want = Math.Max(size * 2, 64);
                            for (int i = 0; i < count; i++)
                            {
                                int w = br.ReadByte();
                                if (w == 0) w = 256;
                                br.ReadByte(); // height
                                br.ReadByte(); // colors
                                br.ReadByte(); // reserved
                                br.ReadUInt16(); // planes
                                br.ReadUInt16(); // bpp
                                int len = br.ReadInt32();
                                int offset = br.ReadInt32();
                                if (bestSize < 0
                                    || (bestSize < want && w > bestSize)
                                    || (w >= want && w < bestSize))
                                {
                                    bestSize = w;
                                    bestLen = len;
                                    bestOffset = offset;
                                }
                            }
                            if (bestLen > 8 && bestOffset > 0 && bestOffset + bestLen <= s.Length)
                            {
                                s.Position = bestOffset;
                                byte[] data = br.ReadBytes(bestLen);
                                if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
                                {
                                    using (var ms = new MemoryStream(data))
                                    using (var raw = Image.FromStream(ms))
                                    {
                                        return new Bitmap(raw);
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            if (icon == null) return null;
            try
            {
                using (var sized = new Icon(icon, new Size(size, size)))
                {
                    return sized.ToBitmap();
                }
            }
            catch
            {
                try { return icon.ToBitmap(); }
                catch { return null; }
            }
        }

        private static bool IsProcessAlive(int pid)
        {
            if (pid <= 0) return false;
            IntPtr h = OpenProcess(SYNCHRONIZE, false, pid);
            if (h == IntPtr.Zero) return false;
            try
            {
                return WaitForSingleObject(h, 0) != WAIT_OBJECT_0;
            }
            finally
            {
                CloseHandle(h);
            }
        }

        private bool IsNewAppRunning()
        {
            int selfPid = Process.GetCurrentProcess().Id;
            Process[] procs;
            try { procs = Process.GetProcessesByName("SanqiuTingji"); }
            catch { return false; }

            bool found = false;
            for (int i = 0; i < procs.Length; i++)
            {
                Process p = procs[i];
                try
                {
                    if (found) continue;
                    int id = p.Id;
                    if (id == selfPid || id == opt.OldPid) continue;
                    if (!string.IsNullOrEmpty(opt.InstallDir))
                    {
                        string img = TryGetProcessPath(id);
                        if (string.IsNullOrEmpty(img) || !IsUnderDir(img, opt.InstallDir)) continue;
                    }
                    found = true;
                }
                catch { }
                finally { p.Dispose(); }
            }
            return found;
        }

        private bool IsUpdaterRunning()
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName("Update"); }
            catch { return false; }

            bool found = false;
            for (int i = 0; i < procs.Length; i++)
            {
                Process p = procs[i];
                try
                {
                    if (found) continue;
                    string img = TryGetProcessPath(p.Id);
                    if (!string.IsNullOrEmpty(opt.InstallDir))
                    {
                        if (!string.IsNullOrEmpty(img) && IsUnderDir(img, opt.InstallDir))
                            found = true;
                    }
                    else if (!string.IsNullOrEmpty(img))
                    {
                        found = true;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
            return found;
        }

        private static string TryGetProcessPath(int pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int len = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref len) ? sb.ToString(0, len) : null;
            }
            finally
            {
                CloseHandle(h);
            }
        }

        private static bool IsUnderDir(string filePath, string dir)
        {
            if (string.IsNullOrEmpty(filePath) || string.IsNullOrEmpty(dir)) return false;
            string prefix = dir + Path.DirectorySeparatorChar;
            return filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (animTimer != null) animTimer.Dispose();
                if (pollTimer != null) pollTimer.Dispose();
                if (readyEvent != null) readyEvent.Dispose();
                if (logoBitmap != null) logoBitmap.Dispose();
                if (appIcon != null) appIcon.Dispose();
                if (titleFont != null) titleFont.Dispose();
                if (subtitleFont != null) subtitleFont.Dispose();
                if (hintFont != null) hintFont.Dispose();
                if (btnFont != null) btnFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

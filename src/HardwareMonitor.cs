using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

public class HardwareMonitor : Form
{
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")]
    static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")]
    static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int vKey);
    [DllImport("Gdi32.dll", EntryPoint = "CreateRoundRectRgn")]
    static extern IntPtr CreateRoundRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect, int nWidthEllipse, int nHeightEllipse);
    [DllImport("Gdi32.dll")]
    static extern bool DeleteObject(IntPtr hObject);
    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdProcessId);
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll")]
    static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")]
    static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);
    [DllImport("shcore.dll")]
    static extern int SetProcessDpiAwareness(int awareness);
    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
    [DllImport("shcore.dll")]
    static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }

    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    const uint SWP_NOMOVE = 0x0002;
    const uint SWP_NOSIZE = 0x0001;
    const uint SWP_NOACTIVATE = 0x0010;
    const int GWL_EXSTYLE = -20;
    const int WS_EX_TOPMOST = 0x00000008;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WS_EX_NOACTIVATE = 0x08000000;
    const uint GW_HWNDPREV = 3;
    const uint MONITOR_DEFAULTTONEAREST = 2;
    const int WM_DPICHANGED = 0x02E0;
    const string SMARTCLOCK_ISOLATED_MUTEX = "Local\\SmartClockIsolated_v1";

    // 基准逻辑尺寸（1.0x = 96 DPI）
    const int BASE_W = 250;
    const int BASE_H = 162;
    const int BASE_CORNER_RADIUS = 16;
    const float BASE_FONT_PX = 13.333f; // 10pt @ 96 DPI，使用 Pixel 单位保证跨 DPI 精确一致
    const int SNAP_DISTANCE = 30;
    const int REFRESH_INTERVAL = 2000;
    const int RIGHT_SNAP_OFFSET = 0;
    const int BOTTOM_SNAP_MARGIN = 6; // 贴底边时留出少量边距（按屏幕缩放），避免底边绿框被切/贴死屏幕下沿
    const double GB = 1024.0 * 1024.0 * 1024.0;
    const string AUTOSTART_TASK_NAME = "HardwareMonitorOverlay";
    const int SETTINGS_VERSION = 2;

    // ---- 缩放与多屏状态 ----
    float currentScale = 1.0f;
    float primaryScaleOverride = 0f;   // 0 = 自动适配
    float secondaryScaleOverride = 0f; // 0 = 自动适配
    int currentCornerRadius = BASE_CORNER_RADIUS;
    bool isScaling = false;
    int zCheckTick = 0;
    bool hasPrimaryPos = false;
    Point primaryPos = Point.Empty;
    bool hasSecondaryPos = false;
    Point secondaryPos = Point.Empty;
    bool preferSecondaryOnPlug = true;
    bool lastSmartClockIsolated = false;
    System.Windows.Forms.Timer displayChangeTimer;

    static readonly float[] SCALE_PRESETS = new float[] { 0f, 1.0f, 1.25f, 1.5f, 1.75f, 1.92f, 2.1f, 2.3f, 2.5f };
    static readonly string[] SCALE_LABELS = new string[]
    {
        "自动适配（按屏幕）",
        "100% (250×162)",
        "125% (313×203)",
        "150% (375×243)",
        "175% (438×284)",
        "192% (480×311)",
        "210% (525×340)",
        "230% (575×373)",
        "250% (625×405)",
    };

    // ---- HWiNFO 数据源看门狗 ----
    int hwFailStreak = 0;
    long hwLastPollTime = 0;
    int hwStaleStreak = 0;
    static DateTime hwLastRestart = DateTime.MinValue;
    bool hwHealthy = false;
    const int HW_FAIL_LIMIT = 3;
    const int HW_STALE_LIMIT = 30;
    const int HW_RESTART_COOLDOWN_MIN = 3;
    static int hwRestarting = 0;
    static bool hwLaunchedByUs = false;
    static int hwLaunchedPid = 0;

    // ---- 采样状态 ----
    int isSampling = 0;
    int nvidiaSmiState = 0;
    double cachedVramTotalGb = -1;
    PerformanceCounter cpuPdh;
    PerformanceCounter diskReadPc;
    PerformanceCounter diskWritePc;

    // ---- UI 控件 ----
    Font uiFont;
    // 缓存不同缩放档位的 Font，运行期绝不 Dispose 正在被 Label 引用的 Font（防止跨屏拖动触发 WM_DPICHANGED 时出现 GDI+ "参数无效" 红叉崩溃）
    readonly Dictionary<int, Font> fontCache = new Dictionary<int, Font>();
    Label lblCpuName, lblCpuPct, lblCpuTemp;
    Label lblRamName, lblRamPct, lblRamGb;
    Label lblGpuName, lblGpuPct, lblGpuTemp, lblGpuGb;
    Label lblDiskName, lblDiskPct, lblDiskTemp, lblDiskGb;
    Label lblIO;
    Label lblFpsName, lblFpsValue;
    System.Windows.Forms.Timer timer;
    System.Windows.Forms.Timer rightClickTimer;
    NotifyIcon trayIcon;
    Icon trayIconObj;
    MenuItem ctxLockItem;
    MenuItem trayLockItem;
    MenuItem trayVisibleItem;
    MenuItem trayAutoStartItem;
    List<MenuItem> ctxScaleItems = new List<MenuItem>();
    List<MenuItem> trayScaleItems = new List<MenuItem>();

    // ---- PresentMon ----
    Process presentMonProc;
    Thread pmThread;
    readonly object fpsLock = new object();
    Dictionary<int, float> fpsByPid = new Dictionary<int, float>();
    Dictionary<int, int> fpsTickByPid = new Dictionary<int, int>();
    int colApp = -1, colPid = -1, colMsBetween = -1;
    bool pmReady = false;
    const int FPS_EXPIRE_MS = 3000;

    bool locked = false;
    bool dragging = false;
    Point dragOffset;

    class SampleSnapshot
    {
        public bool HwHealthy;
        public string CpuPct;
        public string CpuTemp;
        public string RamPct;
        public string RamGb;
        public string GpuPct;
        public string GpuTemp;
        public string GpuGb;
        public string DiskPct;
        public string DiskTemp;
        public string DiskGb;
        public string IoText;
        public string FpsText;
    }

    public HardwareMonitor()
    {
        this.FormBorderStyle = FormBorderStyle.None;
        this.StartPosition = FormStartPosition.Manual;
        this.AutoScaleMode = AutoScaleMode.None;
        this.Opacity = 0.82;
        this.TopMost = true;
        this.ShowInTaskbar = false;
        this.DoubleBuffered = true;

        uiFont = GetOrCreateFont(1.0f);

        lblCpuName = MakeLabel("CPU");
        lblCpuPct = MakeLabel("");
        lblCpuTemp = MakeLabel("");
        lblRamName = MakeLabel("RAM");
        lblRamPct = MakeLabel("");
        lblRamGb = MakeLabel("");
        lblGpuName = MakeLabel("GPU");
        lblGpuPct = MakeLabel("");
        lblGpuTemp = MakeLabel("");
        lblGpuGb = MakeLabel("");
        lblDiskName = MakeLabel("DISK");
        lblDiskPct = MakeLabel("");
        lblDiskTemp = MakeLabel("");
        lblDiskGb = MakeLabel("");
        lblIO = MakeLabel("");
        lblFpsName = MakeLabel("FPS");
        lblFpsValue = MakeLabel("");

        this.Controls.Add(lblCpuName); this.Controls.Add(lblCpuPct); this.Controls.Add(lblCpuTemp);
        this.Controls.Add(lblRamName); this.Controls.Add(lblRamPct); this.Controls.Add(lblRamGb);
        this.Controls.Add(lblGpuName); this.Controls.Add(lblGpuPct); this.Controls.Add(lblGpuTemp); this.Controls.Add(lblGpuGb);
        this.Controls.Add(lblDiskName); this.Controls.Add(lblDiskPct); this.Controls.Add(lblDiskTemp); this.Controls.Add(lblDiskGb);
        this.Controls.Add(lblIO);
        this.Controls.Add(lblFpsName);
        this.Controls.Add(lblFpsValue);

        // 先读设置并按目标屏幕确定缩放与初始位置
        Point initPos;
        bool hasSavedPos = LoadSettings(out initPos);
        Screen initScreen = hasSavedPos ? Screen.FromPoint(initPos) : FindPreferredScreen();
        ApplyScale(GetTargetScaleForScreen(initScreen));
        this.Location = hasSavedPos ? ClampLocationToScreen(initPos, initScreen) : DefaultLocationOnScreen(initScreen);

        InitMenusAndTray();
        UpdateScaleMenuChecks();

        BindDrag(this);
        foreach (Control c in this.Controls) BindDrag(c);

        // 监听显示拓扑变化（副屏插拔 / 软断副屏 / 休眠唤醒）：防抖 1.2s 后自动归位并切换匹配缩放
        displayChangeTimer = new System.Windows.Forms.Timer();
        displayChangeTimer.Interval = 1200;
        displayChangeTimer.Tick += (s, e) =>
        {
            displayChangeTimer.Stop();
            OnDisplayTopologySettled();
        };
        SystemEvents.DisplaySettingsChanged += OnSystemDisplaySettingsChanged;

        rightClickTimer = new System.Windows.Forms.Timer();
        rightClickTimer.Interval = 150;
        rightClickTimer.Tick += (s, e) =>
        {
            bool scIsolated = IsSmartClockIsolated();
            if (scIsolated != lastSmartClockIsolated)
            {
                lastSmartClockIsolated = scIsolated;
                UpdateClickThrough();
            }

            // SmartClock 处于「主副屏隔离」期间且本浮窗在副屏上：暂停右键解锁与 SetWindowPos 置顶轮询，零干扰全屏游戏
            bool suppressForIsolation = scIsolated && !Screen.FromControl(this).Primary;
            if (suppressForIsolation) return;

            if (locked && this.Visible && (GetAsyncKeyState(0x02) & 0x8000) != 0)
            {
                var p = Cursor.Position;
                if (p.X >= this.Location.X && p.X <= this.Location.X + this.Width &&
                    p.Y >= this.Location.Y && p.Y <= this.Location.Y + this.Height)
                {
                    SetLocked(false);
                    this.ContextMenu.Show(this, this.PointToClient(p));
                }
            }

            // 每 300ms 检查一次图层：若有 TopMost 伴随窗口（如副屏 SmartClock）压在浮窗上，静默置顶（不抢焦点）
            zCheckTick++;
            if (zCheckTick >= 2)
            {
                zCheckTick = 0;
                if (this.Visible && !dragging) EnsureAboveTopMostSiblings();
            }
        };
        rightClickTimer.Start();

        InitPerformanceCounters();
        StartPresentMon();

        Task.Run(new Action(() =>
        {
            try { EnsureHwInfo(false); } catch { }
        }));

        timer = new System.Windows.Forms.Timer();
        timer.Interval = REFRESH_INTERVAL;
        timer.Tick += (s, e) => TriggerSample();
        timer.Start();

        this.BringToFront();
        SetWindowPos(this.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        UpdateClickThrough();
        TriggerSample();
    }

    static void EnablePerMonitorDpiAwareness()
    {
        try
        {
            // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
            if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
        }
        catch { }
        try
        {
            // PROCESS_PER_MONITOR_DPI_AWARE = 2
            SetProcessDpiAwareness(2);
        }
        catch { }
    }

    static float GetScreenDpiScale(Screen scr)
    {
        try
        {
            var pt = new POINT { X = scr.Bounds.Left + scr.Bounds.Width / 2, Y = scr.Bounds.Top + scr.Bounds.Height / 2 };
            IntPtr hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            uint dx, dy;
            if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, 0, out dx, out dy) == 0 && dx >= 72 && dx <= 480)
                return dx / 96.0f;
        }
        catch { }
        return 1.0f;
    }

    float GetTargetScaleForScreen(Screen scr)
    {
        bool isPrimary = (scr == null || scr.Primary);
        float over = isPrimary ? primaryScaleOverride : secondaryScaleOverride;
        if (over >= 0.8f && over <= 3.0f) return over;

        float dpiScale = GetScreenDpiScale(scr ?? Screen.PrimaryScreen);
        if (!isPrimary && dpiScale <= 1.05f && scr.Bounds.Width >= 1920)
        {
            // 副屏为 100% 缩放的高分屏（如 2048×1536 智能时钟副屏）时，
            // 默认放大到 1.92x（480×311，较 1.35x 面积约放大 2 倍），便于桌面侧屏远距一眼看清
            return 1.92f;
        }
        return dpiScale;
    }

    static int S(int basePx, float scale)
    {
        return (int)Math.Round(basePx * scale);
    }

    Font GetOrCreateFont(float scale)
    {
        float px = BASE_FONT_PX * scale;
        int key = (int)Math.Round(px * 2f); // 0.5px 精度缓存，主副屏来回拖动零分配、零销毁
        Font f;
        if (!fontCache.TryGetValue(key, out f))
        {
            f = new Font("Consolas", key / 2f, FontStyle.Bold, GraphicsUnit.Pixel);
            fontCache[key] = f;
        }
        return f;
    }

    void ApplyScale(float scale)
    {
        if (isScaling) return;
        if (scale < 0.8f) scale = 0.8f;
        if (scale > 3.0f) scale = 3.0f;

        int w = S(BASE_W, scale);
        int h = S(BASE_H, scale);
        if (w <= 4 || h <= 4) return;
        if (Math.Abs(scale - currentScale) < 0.01f && this.Width == w && this.Height == h && uiFont != null)
            return;

        isScaling = true;
        this.SuspendLayout();
        try
        {
            currentScale = scale;
            currentCornerRadius = Math.Max(8, S(BASE_CORNER_RADIUS, scale));

            this.Size = new Size(w, h);
            // GDI CreateRoundRectRgn 右/下边界不包含在区域内，传 w+1/h+1 防止右/下边缘绿框被裁掉
            IntPtr hrgn = CreateRoundRectRgn(0, 0, w + 1, h + 1, currentCornerRadius, currentCornerRadius);
            try
            {
                Region oldRegion = this.Region;
                this.Region = Region.FromHrgn(hrgn);
                if (oldRegion != null) oldRegion.Dispose();
            }
            finally { if (hrgn != IntPtr.Zero) DeleteObject(hrgn); }

            // 复用缓存字体，绝不在布局/重绘过程中 Dispose 旧字体
            uiFont = GetOrCreateFont(scale);

            int c1 = S(10, scale), c2 = S(56, scale), c3 = S(100, scale), c4 = S(155, scale);
            int lh = S(22, scale);
            LayoutLabel(lblCpuName, c1, S(12, scale), S(46, scale), lh);
            LayoutLabel(lblCpuPct, c2, S(12, scale), S(42, scale), lh);
            LayoutLabel(lblCpuTemp, c3, S(12, scale), S(52, scale), lh);

            LayoutLabel(lblRamName, c1, S(36, scale), S(44, scale), lh);
            LayoutLabel(lblRamPct, c2, S(36, scale), S(42, scale), lh);
            LayoutLabel(lblRamGb, c4, S(36, scale), S(92, scale), lh);

            LayoutLabel(lblGpuName, c1, S(60, scale), S(44, scale), lh);
            LayoutLabel(lblGpuPct, c2, S(60, scale), S(42, scale), lh);
            LayoutLabel(lblGpuTemp, c3, S(60, scale), S(52, scale), lh);
            LayoutLabel(lblGpuGb, c4, S(60, scale), S(92, scale), lh);

            LayoutLabel(lblDiskName, c1, S(84, scale), S(44, scale), lh);
            LayoutLabel(lblDiskPct, c2, S(84, scale), S(42, scale), lh);
            LayoutLabel(lblDiskTemp, c3, S(84, scale), S(52, scale), lh);
            LayoutLabel(lblDiskGb, c4, S(84, scale), S(92, scale), lh);

            LayoutLabel(lblIO, S(42, scale), S(108, scale), S(198, scale), lh);

            LayoutLabel(lblFpsName, c1, S(132, scale), S(44, scale), lh);
            LayoutLabel(lblFpsValue, c2, S(132, scale), S(100, scale), lh);
        }
        finally
        {
            this.ResumeLayout(true);
            isScaling = false;
        }
        this.Invalidate();
    }

    void LayoutLabel(Label lbl, int x, int y, int w, int h)
    {
        if (!ReferenceEquals(lbl.Font, uiFont)) lbl.Font = uiFont;
        lbl.Location = new Point(x, y);
        lbl.Size = new Size(w, h);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_DPICHANGED)
        {
            // 拖动中或正在缩放时跳过重入，避免 WinForms 在 Size/Location 改动瞬间重复触发缩放
            if (dragging || isScaling) return;
            try
            {
                Screen scr = Screen.FromControl(this);
                float target = GetTargetScaleForScreen(scr);
                if (Math.Abs(target - currentScale) > 0.02f)
                {
                    ApplyScale(target);
                    SnapToEdge();
                    UpdateScaleMenuChecks();
                }
            }
            catch { }
            return;
        }
        base.WndProc(ref m);
    }

    static bool IsSmartClockIsolated()
    {
        try
        {
            Mutex m;
            if (Mutex.TryOpenExisting(SMARTCLOCK_ISOLATED_MUTEX, out m))
            {
                m.Dispose();
                return true;
            }
        }
        catch { }
        return false;
    }

    static Screen FindSecondaryScreenOnly()
    {
        Screen clockScreen = FindSmartClockScreen();
        if (clockScreen != null && !clockScreen.Primary) return clockScreen;
        foreach (Screen scr in Screen.AllScreens)
        {
            if (!scr.Primary) return scr;
        }
        return null;
    }

    void OnSystemDisplaySettingsChanged(object sender, EventArgs e)
    {
        try
        {
            if (this.IsDisposed || !this.IsHandleCreated) return;
            this.BeginInvoke(new Action(() =>
            {
                if (displayChangeTimer != null)
                {
                    displayChangeTimer.Stop();
                    displayChangeTimer.Start();
                }
            }));
        }
        catch { }
    }

    /// <summary>
    /// 显示拓扑稳定后的自动自适应：
    /// - 副屏断开（物理拔线 / 软断副屏）：保留已保存的副屏坐标不覆盖，自动切回主屏并采用主屏合理缩放；
    /// - 副屏恢复连接（且用户倾向放在副屏）：自动迁回副屏已记忆坐标与副屏缩放，并保持在 SmartClock 上层。
    /// </summary>
    void OnDisplayTopologySettled()
    {
        try
        {
            if (dragging || this.IsDisposed) return;
            Screen sec = FindSecondaryScreenOnly();
            if (sec != null && preferSecondaryOnPlug)
            {
                Screen cur = Screen.FromControl(this);
                bool needMoveToSec = cur.Primary || !sec.Bounds.Contains(this.Location.X + 20, this.Location.Y + 20);
                float targetScale = GetTargetScaleForScreen(sec);
                ApplyScale(targetScale);
                if (needMoveToSec)
                {
                    Point targetPos = (hasSecondaryPos && sec.Bounds.Contains(secondaryPos.X + 20, secondaryPos.Y + 20))
                        ? ClampLocationToScreen(secondaryPos, sec)
                        : DefaultLocationOnScreen(sec);
                    isScaling = true;
                    try { this.Location = targetPos; }
                    finally { isScaling = false; }
                }
                else
                {
                    isScaling = true;
                    try { this.Location = ClampLocationToScreen(this.Location, sec); }
                    finally { isScaling = false; }
                }
                UpdateScaleMenuChecks();
                if (!lastSmartClockIsolated)
                    SetWindowPos(this.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            else if (sec == null)
            {
                // 副屏断开：切回主屏并使用主屏缩放，故意不调 SaveSettings() 以保护 SecondaryX/Y 不被冲掉
                Screen pri = Screen.PrimaryScreen;
                ApplyScale(GetTargetScaleForScreen(pri));
                Point targetPos = (hasPrimaryPos && pri.Bounds.Contains(primaryPos.X + 20, primaryPos.Y + 20))
                    ? ClampLocationToScreen(primaryPos, pri)
                    : DefaultLocationOnScreen(pri);
                isScaling = true;
                try { this.Location = targetPos; }
                finally { isScaling = false; }
                UpdateScaleMenuChecks();
                SetWindowPos(this.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
        }
        catch { }
    }

    /// <summary>
    /// 优先定位到副屏（先找 SmartClock 智能时钟所在屏幕，其次任意非主屏，单屏时回落主屏）。
    /// </summary>
    static Screen FindPreferredScreen()
    {
        Screen clockScreen = FindSmartClockScreen();
        if (clockScreen != null) return clockScreen;

        foreach (Screen scr in Screen.AllScreens)
        {
            if (!scr.Primary) return scr;
        }
        return Screen.PrimaryScreen;
    }

    static Screen FindSmartClockScreen()
    {
        Screen found = null;
        try
        {
            EnumWindows(delegate (IntPtr hWnd, IntPtr lp)
            {
                if (!IsWindowVisible(hWnd)) return true;
                var title = new StringBuilder(128);
                GetWindowText(hWnd, title, title.Capacity);
                string t = title.ToString();
                bool match = t.IndexOf("SmartClock", StringComparison.OrdinalIgnoreCase) >= 0
                          || t.IndexOf("智能时钟", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!match) return true;

                RECT r;
                if (GetWindowRect(hWnd, out r) && (r.Right - r.Left) > 200 && (r.Bottom - r.Top) > 200)
                {
                    found = Screen.FromRectangle(new Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top));
                    return false;
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        return found;
    }

    /// <summary>
    /// 图层守护：检查 Z-order 中排在本浮窗之上的可见 TopMost 窗口（特别是副屏 SmartClock），
    /// 若有与本浮窗重叠的 TopMost 窗口压在上面，静默重新置顶（SWP_NOACTIVATE 不抢焦点）。
    /// </summary>
    void EnsureAboveTopMostSiblings()
    {
        try
        {
            if (!this.IsHandleCreated) return;
            Rectangle myRect = this.Bounds;
            IntPtr cur = GetWindow(this.Handle, GW_HWNDPREV);
            int guard = 0;
            bool needRaise = false;

            while (cur != IntPtr.Zero && guard++ < 64)
            {
                if (IsWindowVisible(cur))
                {
                    int ex = GetWindowLong(cur, GWL_EXSTYLE);
                    if ((ex & WS_EX_TOPMOST) != 0)
                    {
                        var clsBuf = new StringBuilder(64);
                        GetClassName(cur, clsBuf, clsBuf.Capacity);
                        string cls = clsBuf.ToString();

                        // 忽略右键菜单、系统手写/输入面板、任务栏与系统弹出层
                        if (cls != "#32768"
                            && cls.IndexOf("ShellHandwritingCanvas", StringComparison.OrdinalIgnoreCase) < 0
                            && cls.IndexOf("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) < 0
                            && cls.IndexOf("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) < 0
                            && cls.IndexOf("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) < 0
                            && cls.IndexOf("TaskListThumbnailWnd", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            RECT r;
                            if (GetWindowRect(cur, out r))
                            {
                                Rectangle other = new Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                                if (other.Width > 50 && other.Height > 50 && other.IntersectsWith(myRect))
                                {
                                    needRaise = true;
                                    break;
                                }
                            }
                        }
                    }
                }
                cur = GetWindow(cur, GW_HWNDPREV);
            }

            if (needRaise)
            {
                SetWindowPos(this.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
        }
        catch { }
    }

    void InitMenusAndTray()
    {
        var menu = new ContextMenu();
        ctxLockItem = new MenuItem("锁定");
        ctxLockItem.Click += (s, e) => SetLocked(!locked);
        var ctxScaleMenu = BuildScaleSubmenu(ctxScaleItems);
        var ctxMoveSec = new MenuItem("移到副屏");
        ctxMoveSec.Click += (s, e) => MoveToPreferredSecondary();
        var ctxRestartHw = new MenuItem("重启 HWiNFO");
        ctxRestartHw.Click += (s, e) => TriggerManualHwRestart();
        var ctxExit = new MenuItem("退出");
        ctxExit.Click += (s, e) => this.Close();

        menu.MenuItems.Add(ctxLockItem);
        menu.MenuItems.Add(ctxScaleMenu);
        menu.MenuItems.Add(ctxMoveSec);
        menu.MenuItems.Add(ctxRestartHw);
        menu.MenuItems.Add("-");
        menu.MenuItems.Add(ctxExit);
        this.ContextMenu = menu;

        try
        {
            var trayMenu = new ContextMenu();
            trayVisibleItem = new MenuItem("隐藏浮窗");
            trayVisibleItem.Click += (s, e) => ToggleVisibility();
            trayLockItem = new MenuItem("锁定（鼠标穿透）");
            trayLockItem.Click += (s, e) => SetLocked(!locked);
            var trayScaleMenu = BuildScaleSubmenu(trayScaleItems);
            var trayMoveSec = new MenuItem("移到副屏（智能时钟上层）");
            trayMoveSec.Click += (s, e) => MoveToPreferredSecondary();
            var trayResetPos = new MenuItem("重置窗口位置");
            trayResetPos.Click += (s, e) =>
            {
                Screen scr = FindPreferredScreen();
                ApplyScale(GetTargetScaleForScreen(scr));
                this.Location = DefaultLocationOnScreen(scr);
                SaveSettings();
                UpdateScaleMenuChecks();
                if (!this.Visible) ToggleVisibility();
                SetWindowPos(this.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            };
            var trayRestartHw = new MenuItem("重启 HWiNFO 数据源");
            trayRestartHw.Click += (s, e) => TriggerManualHwRestart();
            trayAutoStartItem = new MenuItem("开机自启（免 UAC）");
            trayAutoStartItem.Checked = IsAutoStartEnabled();
            trayAutoStartItem.Click += (s, e) => ToggleAutoStart();
            var trayExit = new MenuItem("退出");
            trayExit.Click += (s, e) => this.Close();

            trayMenu.MenuItems.Add(trayVisibleItem);
            trayMenu.MenuItems.Add(trayLockItem);
            trayMenu.MenuItems.Add(trayScaleMenu);
            trayMenu.MenuItems.Add(trayMoveSec);
            trayMenu.MenuItems.Add(trayResetPos);
            trayMenu.MenuItems.Add("-");
            trayMenu.MenuItems.Add(trayRestartHw);
            trayMenu.MenuItems.Add(trayAutoStartItem);
            trayMenu.MenuItems.Add("-");
            trayMenu.MenuItems.Add(trayExit);

            trayIconObj = CreateTrayIcon();
            trayIcon = new NotifyIcon();
            trayIcon.Icon = trayIconObj;
            trayIcon.Text = "硬件监控浮窗";
            trayIcon.ContextMenu = trayMenu;
            trayIcon.Visible = true;
            trayIcon.DoubleClick += (s, e) => ToggleVisibility();
        }
        catch { }
    }

    MenuItem BuildScaleSubmenu(List<MenuItem> bucket)
    {
        var parent = new MenuItem("当前屏缩放");
        for (int i = 0; i < SCALE_PRESETS.Length; i++)
        {
            float preset = SCALE_PRESETS[i];
            var mi = new MenuItem(SCALE_LABELS[i]);
            mi.Tag = preset;
            mi.Click += (s, e) => OnSelectScalePreset(preset);
            parent.MenuItems.Add(mi);
            bucket.Add(mi);
        }
        return parent;
    }

    void OnSelectScalePreset(float preset)
    {
        Screen scr = Screen.FromControl(this);
        if (scr.Primary) primaryScaleOverride = preset;
        else secondaryScaleOverride = preset;

        ApplyScale(GetTargetScaleForScreen(scr));
        this.Location = ClampLocationToScreen(this.Location, scr);
        SnapToEdge();
        SaveSettings();
        UpdateScaleMenuChecks();
        SetWindowPos(this.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    void UpdateScaleMenuChecks()
    {
        Screen scr = Screen.FromControl(this);
        float over = scr.Primary ? primaryScaleOverride : secondaryScaleOverride;
        foreach (var mi in ctxScaleItems)
            mi.Checked = Math.Abs((float)mi.Tag - over) < 0.01f;
        foreach (var mi in trayScaleItems)
            mi.Checked = Math.Abs((float)mi.Tag - over) < 0.01f;
    }

    void MoveToPreferredSecondary()
    {
        Screen scr = FindPreferredScreen();
        ApplyScale(GetTargetScaleForScreen(scr));
        this.Location = DefaultLocationOnScreen(scr);
        SaveSettings();
        UpdateScaleMenuChecks();
        if (!this.Visible) ToggleVisibility();
        SetWindowPos(this.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    static Icon CreateTrayIcon()
    {
        using (var bmp = new Bitmap(16, 16))
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.FromArgb(22, 24, 34));
            using (var border = new Pen(Color.FromArgb(0, 200, 80), 1.5f))
                g.DrawRectangle(border, 1, 1, 13, 13);
            using (var bar = new SolidBrush(Color.FromArgb(0, 200, 80)))
            {
                g.FillRectangle(bar, 3, 9, 2, 4);
                g.FillRectangle(bar, 7, 5, 2, 8);
                g.FillRectangle(bar, 11, 7, 2, 6);
            }
            IntPtr hIcon = bmp.GetHicon();
            try { return (Icon)Icon.FromHandle(hIcon).Clone(); }
            finally { DestroyIcon(hIcon); }
        }
    }

    void SetLocked(bool value)
    {
        locked = value;
        if (ctxLockItem != null) ctxLockItem.Text = locked ? "解锁" : "锁定";
        if (trayLockItem != null) trayLockItem.Text = locked ? "解锁（恢复拖拽）" : "锁定（鼠标穿透）";
        UpdateClickThrough();
    }

    void ToggleVisibility()
    {
        if (this.Visible)
        {
            this.Hide();
            if (trayVisibleItem != null) trayVisibleItem.Text = "显示浮窗";
        }
        else
        {
            this.Show();
            SetWindowPos(this.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            if (trayVisibleItem != null) trayVisibleItem.Text = "隐藏浮窗";
        }
    }

    void TriggerManualHwRestart()
    {
        hwLastRestart = DateTime.Now;
        hwFailStreak = 0;
        hwStaleStreak = 0;
        Task.Run(new Action(() =>
        {
            try { EnsureHwInfo(true); } catch { }
        }));
    }

    static bool IsAutoStartEnabled()
    {
        try
        {
            using (var p = new Process())
            {
                p.StartInfo.FileName = "schtasks.exe";
                p.StartInfo.Arguments = "/Query /TN \"" + AUTOSTART_TASK_NAME + "\"";
                p.StartInfo.UseShellExecute = false;
                p.StartInfo.CreateNoWindow = true;
                p.StartInfo.RedirectStandardOutput = true;
                p.StartInfo.RedirectStandardError = true;
                p.Start();
                p.WaitForExit(3000);
                return p.ExitCode == 0;
            }
        }
        catch { return false; }
    }

    void ToggleAutoStart()
    {
        bool enable = !IsAutoStartEnabled();
        try
        {
            string exePath = Application.ExecutablePath;
            string args = enable
                ? "/Create /TN \"" + AUTOSTART_TASK_NAME + "\" /TR \"\\\"" + exePath + "\\\"\" /SC ONLOGON /RL HIGHEST /F"
                : "/Delete /TN \"" + AUTOSTART_TASK_NAME + "\" /F";
            using (var p = new Process())
            {
                p.StartInfo.FileName = "schtasks.exe";
                p.StartInfo.Arguments = args;
                p.StartInfo.UseShellExecute = false;
                p.StartInfo.CreateNoWindow = true;
                p.StartInfo.RedirectStandardOutput = true;
                p.StartInfo.RedirectStandardError = true;
                p.Start();
                p.WaitForExit(5000);
                if (p.ExitCode == 0)
                {
                    if (trayAutoStartItem != null) trayAutoStartItem.Checked = enable;
                }
                else
                {
                    string err = p.StandardError.ReadToEnd().Trim();
                    MessageBox.Show("设置开机自启失败：" + err, "硬件监控", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show("设置开机自启失败：" + ex.Message, "硬件监控", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    void BindDrag(Control ctl)
    {
        ctl.MouseDown += (s, e) =>
        {
            if (e.Button == MouseButtons.Left && !locked)
            {
                dragging = true;
                dragOffset = new Point(Cursor.Position.X - this.Location.X, Cursor.Position.Y - this.Location.Y);
            }
        };
        ctl.MouseMove += (s, e) =>
        {
            if (dragging && !locked)
                this.Location = new Point(Cursor.Position.X - dragOffset.X, Cursor.Position.Y - dragOffset.Y);
        };
        ctl.MouseUp += (s, e) =>
        {
            if (dragging)
            {
                dragging = false;
                Screen scr = Screen.FromPoint(Cursor.Position);
                float target = GetTargetScaleForScreen(scr);
                if (Math.Abs(target - currentScale) > 0.02f)
                {
                    // 跨屏松手后按新屏幕比例重算尺寸，保持窗口中心近似不变
                    int cx = this.Location.X + this.Width / 2;
                    int cy = this.Location.Y + this.Height / 2;
                    ApplyScale(target);
                    isScaling = true;
                    try
                    {
                        this.Location = ClampLocationToScreen(new Point(cx - this.Width / 2, cy - this.Height / 2), scr);
                    }
                    finally { isScaling = false; }
                    UpdateScaleMenuChecks();
                }
                SnapToEdge();
                SaveSettings();
                SetWindowPos(this.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
        };
    }

    Label MakeLabel(string text)
    {
        var lbl = new Label();
        lbl.Text = text;
        lbl.Font = uiFont;
        lbl.ForeColor = Color.FromArgb(0, 200, 80);
        lbl.BackColor = Color.Transparent;
        return lbl;
    }

    static string SettingsFilePath()
    {
        return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "monitor_settings.ini");
    }

    Point DefaultLocationOnScreen(Screen scr)
    {
        var area = (scr ?? Screen.PrimaryScreen).WorkingArea;
        int marginX = S(14, currentScale);
        // 副屏上通常有智能时钟顶栏（约 84px），避开顶部按钮条
        int topY = (scr != null && !scr.Primary) ? area.Top + 92 : area.Top + S(100, currentScale);
        int x = area.Right - this.Width - marginX;
        if (x < area.Left) x = area.Left;
        return new Point(x, topY);
    }

    Point ClampLocationToScreen(Point p, Screen scr)
    {
        var area = (scr ?? Screen.PrimaryScreen).WorkingArea;
        int x = p.X, y = p.Y;
        if (x < area.Left) x = area.Left;
        if (y < area.Top) y = area.Top;
        if (x + this.Width > area.Right) x = Math.Max(area.Left, area.Right - this.Width);
        if (y + this.Height > area.Bottom) y = Math.Max(area.Top, area.Bottom - this.Height);
        return new Point(x, y);
    }

    bool LoadSettings(out Point savedPos)
    {
        savedPos = Point.Empty;
        try
        {
            string path = SettingsFilePath();
            if (!File.Exists(path)) return false;

            int ver = 0;
            int x = 0, y = 0;
            bool gotX = false, gotY = false;
            int px = 0, py = 0;
            bool gotPx = false, gotPy = false;
            int sx = 0, sy = 0;
            bool gotSx = false, gotSy = false;

            foreach (string raw in File.ReadAllLines(path))
            {
                int idx = raw.IndexOf('=');
                if (idx <= 0) continue;
                string k = raw.Substring(0, idx).Trim();
                string v = raw.Substring(idx + 1).Trim();
                int iv;
                float fv;
                if (k.Equals("FormatVersion", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out iv)) ver = iv;
                else if (k.Equals("X", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out iv)) { x = iv; gotX = true; }
                else if (k.Equals("Y", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out iv)) { y = iv; gotY = true; }
                else if (k.Equals("PrimaryX", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out iv)) { px = iv; gotPx = true; }
                else if (k.Equals("PrimaryY", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out iv)) { py = iv; gotPy = true; }
                else if (k.Equals("SecondaryX", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out iv)) { sx = iv; gotSx = true; }
                else if (k.Equals("SecondaryY", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out iv)) { sy = iv; gotSy = true; }
                else if (k.Equals("PreferSecondary", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out iv)) preferSecondaryOnPlug = (iv != 0);
                else if (k.Equals("PrimaryScale", StringComparison.OrdinalIgnoreCase) && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out fv)) primaryScaleOverride = fv;
                else if (k.Equals("SecondaryScale", StringComparison.OrdinalIgnoreCase) && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out fv)) secondaryScaleOverride = fv;
            }

            if (gotPx && gotPy) { hasPrimaryPos = true; primaryPos = new Point(px, py); }
            if (gotSx && gotSy) { hasSecondaryPos = true; secondaryPos = new Point(sx, sy); }

            // 旧版非 Per-Monitor DPI 坐标（无 FormatVersion=2）丢弃，让新版自动落到副屏默认位置
            if (ver < SETTINGS_VERSION || (!gotX && !gotPx && !gotSx)) return false;

            // 兼容旧 FormatVersion=2 仅有 X/Y 的配置：若 X/Y 不在主屏内，自动作为副屏坐标记住
            if (gotX && gotY && !hasSecondaryPos && !Screen.PrimaryScreen.Bounds.Contains(x + 20, y + 20))
            {
                hasSecondaryPos = true;
                secondaryPos = new Point(x, y);
            }

            Screen sec = FindSecondaryScreenOnly();
            if (sec != null && preferSecondaryOnPlug && hasSecondaryPos && sec.Bounds.Contains(secondaryPos.X + 20, secondaryPos.Y + 20))
            {
                savedPos = secondaryPos;
                return true;
            }
            if (sec == null && hasPrimaryPos && Screen.PrimaryScreen.Bounds.Contains(primaryPos.X + 20, primaryPos.Y + 20))
            {
                savedPos = primaryPos;
                return true;
            }

            if (gotX && gotY)
            {
                foreach (Screen scr in Screen.AllScreens)
                {
                    if (scr.Bounds.Contains(x + 20, y + 20))
                    {
                        savedPos = new Point(x, y);
                        return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    void SaveSettings()
    {
        try
        {
            Screen cur = Screen.FromControl(this);
            bool hasSecNow = (FindSecondaryScreenOnly() != null);
            if (cur != null && !cur.Primary)
            {
                hasSecondaryPos = true;
                secondaryPos = this.Location;
                preferSecondaryOnPlug = true;
            }
            else
            {
                hasPrimaryPos = true;
                primaryPos = this.Location;
                // 只有在「副屏当前已连接，用户却主动拖回主屏」时才取消自动回副屏倾向
                if (hasSecNow) preferSecondaryOnPlug = false;
            }

            var sb = new StringBuilder();
            sb.AppendLine("FormatVersion=" + SETTINGS_VERSION);
            sb.AppendLine("X=" + this.Location.X);
            sb.AppendLine("Y=" + this.Location.Y);
            if (hasPrimaryPos)
            {
                sb.AppendLine("PrimaryX=" + primaryPos.X);
                sb.AppendLine("PrimaryY=" + primaryPos.Y);
            }
            if (hasSecondaryPos)
            {
                sb.AppendLine("SecondaryX=" + secondaryPos.X);
                sb.AppendLine("SecondaryY=" + secondaryPos.Y);
            }
            sb.AppendLine("PreferSecondary=" + (preferSecondaryOnPlug ? "1" : "0"));
            sb.AppendLine("PrimaryScale=" + primaryScaleOverride.ToString("0.##", CultureInfo.InvariantCulture));
            sb.AppendLine("SecondaryScale=" + secondaryScaleOverride.ToString("0.##", CultureInfo.InvariantCulture));
            File.WriteAllText(SettingsFilePath(), sb.ToString(), Encoding.ASCII);
        }
        catch { }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        try { SystemEvents.DisplaySettingsChanged -= OnSystemDisplaySettingsChanged; } catch { }
        try { if (displayChangeTimer != null) { displayChangeTimer.Stop(); displayChangeTimer.Dispose(); } } catch { }
        try { if (timer != null) { timer.Stop(); timer.Dispose(); } } catch { }
        try { if (rightClickTimer != null) { rightClickTimer.Stop(); rightClickTimer.Dispose(); } } catch { }
        try { if (trayIcon != null) { trayIcon.Visible = false; trayIcon.Dispose(); } } catch { }
        try { if (trayIconObj != null) trayIconObj.Dispose(); } catch { }
        try
        {
            foreach (var f in fontCache.Values)
            {
                try { if (f != null) f.Dispose(); } catch { }
            }
            fontCache.Clear();
        }
        catch { }
        try { if (cpuPdh != null) cpuPdh.Dispose(); } catch { }
        try { if (diskReadPc != null) diskReadPc.Dispose(); } catch { }
        try { if (diskWritePc != null) diskWritePc.Dispose(); } catch { }
        try
        {
            if (presentMonProc != null)
            {
                if (!presentMonProc.HasExited) presentMonProc.Kill();
                presentMonProc.Dispose();
            }
        }
        catch { }

        CleanupSelfLaunchedHwInfo();
        base.OnFormClosing(e);
    }

    static void CleanupSelfLaunchedHwInfo()
    {
        if (!hwLaunchedByUs) return;
        try
        {
            if (hwLaunchedPid > 0)
            {
                using (var p = Process.GetProcessById(hwLaunchedPid))
                {
                    if (!p.HasExited && p.ProcessName.IndexOf("HWiNFO", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (!p.CloseMainWindow() || !p.WaitForExit(1500))
                            p.Kill();
                    }
                }
            }
        }
        catch { }
    }

    void UpdateClickThrough()
    {
        bool forcePassive = lastSmartClockIsolated && !Screen.FromControl(this).Primary;
        int style = GetWindowLong(this.Handle, GWL_EXSTYLE);
        if (locked || forcePassive) style |= WS_EX_TRANSPARENT;
        else style &= ~WS_EX_TRANSPARENT;
        if (forcePassive) style |= WS_EX_NOACTIVATE;
        else style &= ~WS_EX_NOACTIVATE;
        SetWindowLong(this.Handle, GWL_EXSTYLE, style);
    }

    void SnapToEdge()
    {
        var area = Screen.FromControl(this).WorkingArea;
        int snap = S(SNAP_DISTANCE, currentScale);
        int bottomMargin = S(BOTTOM_SNAP_MARGIN, currentScale);
        int x = this.Location.X;
        int y = this.Location.Y;

        if (x < area.Left + snap) x = area.Left;
        else if (x + this.Width > area.Right - snap) x = area.Right - this.Width + RIGHT_SNAP_OFFSET;

        if (y < area.Top + snap) y = area.Top;
        else if (y + this.Height > area.Bottom - snap) y = area.Bottom - this.Height - bottomMargin;

        this.Location = new Point(x, y);
    }

    void InitPerformanceCounters()
    {
        Task.Run(new Action(() =>
        {
            try
            {
                var c = new PerformanceCounter("Processor", "% Processor Time", "_Total");
                c.NextValue();
                cpuPdh = c;
            }
            catch { }
            try
            {
                var r = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total");
                var w = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total");
                r.NextValue();
                w.NextValue();
                diskReadPc = r;
                diskWritePc = w;
            }
            catch { }
        }));
    }

    double CpuUsageFromPdh()
    {
        try
        {
            var c = cpuPdh;
            if (c == null) return double.NaN;
            return c.NextValue();
        }
        catch { return double.NaN; }
    }

    void TriggerSample()
    {
        if (Interlocked.CompareExchange(ref isSampling, 1, 0) != 0) return;
        Task.Run(new Action(() =>
        {
            try
            {
                SampleSnapshot snap = CollectSample();
                if (!this.IsDisposed && this.IsHandleCreated)
                {
                    this.BeginInvoke(new Action(() => ApplySnapshot(snap)));
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref isSampling, 0);
            }
        }));
    }

    SampleSnapshot CollectSample()
    {
        var snap = new SampleSnapshot();

        HwInfoData hw = HwInfoData.Read();
        var rd = hw.Readings();

        bool needRestart = false;
        string restartReason = null;
        if (rd.Count == 0)
        {
            hwFailStreak++;
            hwStaleStreak = 0;
            hwHealthy = false;
            if (hwFailStreak >= HW_FAIL_LIMIT)
            {
                needRestart = true;
                restartReason = "watchdog: 连续 " + HW_FAIL_LIMIT + " 次读不到读数，重启 HWiNFO @ " + DateTime.Now.ToString("HH:mm:ss");
            }
        }
        else
        {
            hwFailStreak = 0;
            if (hw.PollTime > 0 && hw.PollTime == hwLastPollTime)
            {
                hwStaleStreak++;
                if (hwStaleStreak >= HW_STALE_LIMIT)
                {
                    hwHealthy = false;
                    needRestart = true;
                    restartReason = "watchdog: HWiNFO poll_time 连续 " + HW_STALE_LIMIT + " 次未更新（可能触发 12h 共享内存限期），重启 HWiNFO @ " + DateTime.Now.ToString("HH:mm:ss");
                }
                else
                {
                    hwHealthy = true;
                }
            }
            else
            {
                hwLastPollTime = hw.PollTime;
                hwStaleStreak = 0;
                hwHealthy = true;
            }
        }

        if (needRestart
            && Volatile.Read(ref hwRestarting) == 0
            && (DateTime.Now - hwLastRestart).TotalMinutes > HW_RESTART_COOLDOWN_MIN)
        {
            hwLastRestart = DateTime.Now;
            hwFailStreak = 0;
            hwStaleStreak = 0;
            try
            {
                File.AppendAllText(
                    Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "hwinfo_launch.log"),
                    restartReason + Environment.NewLine);
            }
            catch { }
            Task.Run(new Action(() =>
            {
                try { EnsureHwInfo(true); } catch { }
            }));
        }

        snap.HwHealthy = hwHealthy;

        double cpuUse = HwMatch.CpuUsage(rd);
        if (double.IsNaN(cpuUse)) cpuUse = CpuUsageFromPdh();
        double cpuTemp = HwMatch.CpuTemp(rd);
        snap.CpuPct = HwMatch.Fmt(cpuUse, "F0", "%").PadLeft(4);
        snap.CpuTemp = HwMatch.Fmt(cpuTemp, "F0", "°C");

        try
        {
            var ci = new Microsoft.VisualBasic.Devices.ComputerInfo();
            ulong usedRAM = ci.TotalPhysicalMemory - ci.AvailablePhysicalMemory;
            double usedGB = Math.Round((double)usedRAM / GB, 1);
            double totalGB = Math.Round((double)ci.TotalPhysicalMemory / GB, 1);
            int ramPct = ci.TotalPhysicalMemory > 0 ? (int)((double)usedRAM / ci.TotalPhysicalMemory * 100) : 0;
            snap.RamPct = string.Format("{0,3}%", ramPct);
            snap.RamGb = IsNum(usedGB) && IsNum(totalGB) && totalGB > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0}/{1}GB", usedGB, totalGB)
                : "--";
        }
        catch
        {
            snap.RamPct = "  --";
            snap.RamGb = "--";
        }

        double gpuUse = HwMatch.GpuUsage(rd);
        double gpuTemp = HwMatch.GpuTemp(rd);
        snap.GpuPct = HwMatch.Fmt(gpuUse, "F0", "%").PadLeft(4);
        snap.GpuTemp = HwMatch.Fmt(gpuTemp, "F0", "°C");
        snap.GpuGb = GetGpuMemGb(rd);

        double diskAct = HwMatch.DiskActivity(rd);
        double diskTemp = HwMatch.DiskTemp(rd);
        snap.DiskPct = HwMatch.Fmt(diskAct, "F0", "%").PadLeft(4);
        snap.DiskTemp = HwMatch.Fmt(diskTemp, "F0", "°C");
        snap.DiskGb = GetTotalDiskUsage();

        var io = GetDiskSpeed();
        snap.IoText = string.Format("R:{0}  W:{1}", io.r, io.w);

        snap.FpsText = GetFpsText();
        return snap;
    }

    void ApplySnapshot(SampleSnapshot snap)
    {
        if (this.IsDisposed || snap == null) return;
        try
        {
            lblCpuName.Text = snap.HwHealthy ? "CPU" : "⚠CPU";
            lblCpuName.ForeColor = snap.HwHealthy
                ? Color.FromArgb(0, 200, 80)
                : Color.FromArgb(230, 160, 40);

            lblCpuPct.Text = snap.CpuPct;
            lblCpuTemp.Text = snap.CpuTemp;
            lblRamPct.Text = snap.RamPct;
            lblRamGb.Text = snap.RamGb;
            lblGpuPct.Text = snap.GpuPct;
            lblGpuTemp.Text = snap.GpuTemp;
            lblGpuGb.Text = snap.GpuGb;
            lblDiskPct.Text = snap.DiskPct;
            lblDiskTemp.Text = snap.DiskTemp;
            lblDiskGb.Text = snap.DiskGb;
            lblIO.Text = snap.IoText;
            lblFpsValue.Text = snap.FpsText;
        }
        catch { }
    }

    static string FmtNum(double v, string format)
    {
        return HwMatch.Fmt(v, format, "");
    }

    static bool IsNum(double v)
    {
        return !double.IsNaN(v) && !double.IsInfinity(v);
    }

    string GetGpuMemGb(List<HwReading> rd)
    {
        if (HwMatch.HasDgpuGroup(rd) && !HwMatch.HasAwakeDgpu(rd))
            return "--";

        if (nvidiaSmiState != -1)
        {
            try
            {
                using (var p = new Process())
                {
                    p.StartInfo.FileName = "nvidia-smi";
                    p.StartInfo.Arguments = "--query-gpu=memory.used,memory.total --format=csv,noheader,nounits";
                    p.StartInfo.UseShellExecute = false;
                    p.StartInfo.RedirectStandardOutput = true;
                    p.StartInfo.CreateNoWindow = true;
                    p.Start();
                    nvidiaSmiState = 1;
                    string output = p.StandardOutput.ReadToEnd().Trim();
                    if (!p.WaitForExit(1500))
                    {
                        try { p.Kill(); } catch { }
                    }
                    else
                    {
                        int nl = output.IndexOf('\n');
                        if (nl > 0) output = output.Substring(0, nl).Trim();
                        var parts = output.Split(',');
                        if (parts.Length >= 2)
                        {
                            double usedRaw, totalRaw;
                            if (double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out usedRaw)
                                && double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out totalRaw)
                                && IsNum(usedRaw) && IsNum(totalRaw) && totalRaw > 0)
                            {
                                double used = Math.Round(usedRaw / 1024.0, 1);
                                double total = Math.Round(totalRaw / 1024.0, 0);
                                return string.Format(CultureInfo.InvariantCulture, "{0}/{1}GB", used, total);
                            }
                            return "--";
                        }
                    }
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                nvidiaSmiState = -1;
            }
            catch { }
        }

        try
        {
            if (cachedVramTotalGb < 0) cachedVramTotalGb = VramTotalGb();
            double totalGb = cachedVramTotalGb;
            double usedMb = HwMatch.VramUsedMb(rd);
            if (double.IsNaN(usedMb))
            {
                double pct = HwMatch.VramUsagePct(rd);
                if (!double.IsNaN(pct) && totalGb > 0) usedMb = pct / 100.0 * totalGb * 1024.0;
            }
            if (IsNum(totalGb) && totalGb > 0 && IsNum(usedMb))
                return FmtNum(usedMb / 1024.0, "0.#") + "/" + FmtNum(totalGb, "0.#") + "GB";
            return "--";
        }
        catch { }
        return "--";
    }

    static double VramTotalGb()
    {
        try
        {
            long best = 0;
            using (var baseKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
            {
                if (baseKey == null) return 0;
                foreach (string sub in baseKey.GetSubKeyNames())
                {
                    using (var k = baseKey.OpenSubKey(sub))
                    {
                        if (k == null) continue;
                        object o = k.GetValue("HardwareInformation.qwMemorySize");
                        byte[] b = o as byte[];
                        if (b != null && b.Length >= 8)
                        {
                            long v = BitConverter.ToInt64(b, 0);
                            if (v > best) best = v;
                        }
                        else if (o is long && (long)o > best) best = (long)o;
                        else if (o is int && (int)o > best) best = (int)o;
                    }
                }
            }
            return best > 0 ? best / GB : 0;
        }
        catch { return 0; }
    }

    string GetTotalDiskUsage()
    {
        try
        {
            long total = 0, used = 0;
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.IsReady && drive.DriveType == DriveType.Fixed)
                {
                    total += drive.TotalSize;
                    used += drive.TotalSize - drive.AvailableFreeSpace;
                }
            }
            if (total <= 0) return "--";
            return string.Format(CultureInfo.InvariantCulture, "{0}/{1}GB",
                Math.Round((double)used / GB, 0), Math.Round((double)total / GB, 0));
        }
        catch { return "--"; }
    }

    struct RW { public string r; public string w; }
    RW GetDiskSpeed()
    {
        var res = new RW { r = "--", w = "--" };
        try
        {
            var r = diskReadPc;
            var w = diskWritePc;
            if (r != null && w != null)
            {
                res.r = FormatSpeed(r.NextValue());
                res.w = FormatSpeed(w.NextValue());
            }
        }
        catch { res.r = "--"; res.w = "--"; }
        return res;
    }

    string FormatSpeed(double bytesPerSec)
    {
        if (!IsNum(bytesPerSec) || bytesPerSec < 0) return "--";
        if (bytesPerSec >= GB) return (bytesPerSec / GB).ToString("F2", CultureInfo.InvariantCulture) + "GB/s";
        if (bytesPerSec >= 1024 * 1024) return (bytesPerSec / (1024 * 1024)).ToString("F1", CultureInfo.InvariantCulture) + "MB/s";
        return (bytesPerSec / 1024).ToString("F0", CultureInfo.InvariantCulture) + "KB/s";
    }

    void StartPresentMon()
    {
        try
        {
            string pmPath = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "PresentMon.exe");
            if (!File.Exists(pmPath)) return;

            presentMonProc = new Process();
            presentMonProc.StartInfo.FileName = pmPath;
            presentMonProc.StartInfo.Arguments = "--output_stdout --no_csv --no_console_stats --stop_existing_session";
            presentMonProc.StartInfo.UseShellExecute = false;
            presentMonProc.StartInfo.RedirectStandardOutput = true;
            presentMonProc.StartInfo.CreateNoWindow = true;
            presentMonProc.EnableRaisingEvents = true;
            presentMonProc.Start();

            pmThread = new Thread(PresentMonReadLoop);
            pmThread.IsBackground = true;
            pmThread.Start();
        }
        catch { }
    }

    void PresentMonReadLoop()
    {
        try
        {
            string line;
            while (presentMonProc != null && (line = presentMonProc.StandardOutput.ReadLine()) != null)
            {
                var parts = line.Split(',');
                if (colApp == -1)
                {
                    for (int i = 0; i < parts.Length; i++)
                    {
                        string h = parts[i].Trim();
                        if (h == "Application") colApp = i;
                        else if (h == "ProcessID") colPid = i;
                        else if (h == "MsBetweenPresents") colMsBetween = i;
                    }
                    if (colApp >= 0 && colPid >= 0 && colMsBetween >= 0) pmReady = true;
                    continue;
                }
                if (!pmReady || parts.Length <= colMsBetween || parts.Length <= colPid || parts.Length <= colApp) continue;
                string appName = parts[colApp].Trim();
                // 过滤副屏 SmartClock、本浮窗及桌面系统外壳进程，防止 1Hz 时钟刷屏污染 FPS 读数
                if (appName.Equals("SmartClock.exe", StringComparison.OrdinalIgnoreCase)
                    || appName.Equals("HardwareMonitor.exe", StringComparison.OrdinalIgnoreCase)
                    || appName.Equals("硬件监控.exe", StringComparison.OrdinalIgnoreCase)
                    || appName.Equals("dwm.exe", StringComparison.OrdinalIgnoreCase)
                    || appName.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)
                    || appName.Equals("TextInputHost.exe", StringComparison.OrdinalIgnoreCase)
                    || appName.Equals("SearchHost.exe", StringComparison.OrdinalIgnoreCase))
                    continue;
                int pid;
                double msBetween;
                if (!int.TryParse(parts[colPid].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)) continue;
                if (!double.TryParse(parts[colMsBetween].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out msBetween)) continue;
                if (msBetween <= 0) continue;
                float fps = (float)(1000.0 / msBetween);
                if (fps > 1000 || float.IsNaN(fps) || float.IsInfinity(fps)) continue;
                int now = Environment.TickCount;
                lock (fpsLock)
                {
                    fpsByPid[pid] = fps;
                    fpsTickByPid[pid] = now;
                }
            }
        }
        catch { }
    }

    int GetForegroundPid()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            return (int)pid;
        }
        catch { return 0; }
    }

    string GetFpsText()
    {
        try
        {
            int fgPid = GetForegroundPid();
            int now = Environment.TickCount;
            float fps = 0;
            lock (fpsLock)
            {
                List<int> expired = null;
                foreach (var kv in fpsTickByPid)
                {
                    if (unchecked(now - kv.Value) > FPS_EXPIRE_MS)
                    {
                        if (expired == null) expired = new List<int>();
                        expired.Add(kv.Key);
                    }
                }
                if (expired != null)
                {
                    foreach (int pid in expired)
                    {
                        fpsByPid.Remove(pid);
                        fpsTickByPid.Remove(pid);
                    }
                }

                if (fgPid > 0 && fpsByPid.ContainsKey(fgPid))
                {
                    fps = fpsByPid[fgPid];
                }
                else
                {
                    float best = 0;
                    foreach (var kv in fpsByPid) if (kv.Value > best) best = kv.Value;
                    fps = best;
                }
            }
            return fps > 0 ? string.Format(CultureInfo.InvariantCulture, "{0:F0} FPS", fps) : "-- FPS";
        }
        catch { return "-- FPS"; }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (this.ClientRectangle.Width <= 4 || this.ClientRectangle.Height <= 4) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var brush = new LinearGradientBrush(this.ClientRectangle,
            Color.FromArgb(35, 35, 50), Color.FromArgb(15, 15, 25), 90f))
            g.FillRectangle(brush, this.ClientRectangle);
        float penW = 1.0f;
        float half = penW / 2f;
        float left = half;
        float top = half;
        float right = this.Width - 1f - half;
        float bottom = this.Height - 1f - half;
        float d = Math.Max(4f, currentCornerRadius - penW);
        using (var pen = new Pen(Color.FromArgb(0, 200, 80), penW))
        using (var path = new GraphicsPath())
        {
            path.AddArc(left, top, d, d, 180, 90);
            path.AddArc(right - d, top, d, d, 270, 90);
            path.AddArc(right - d, bottom - d, d, d, 0, 90);
            path.AddArc(left, bottom - d, d, d, 90, 90);
            path.CloseFigure();
            g.DrawPath(pen, path);
        }
    }

    [STAThread]
    public static void Main()
    {
        EnablePerMonitorDpiAwareness();

        bool createdNew;
        using (var mutex = new Mutex(true, "Global\\HardwareMonitoringAssistant_SingleInstance", out createdNew))
        {
            if (!createdNew)
            {
                MessageBox.Show("硬件监控浮窗已在运行中（可在右下角托盘图标操作）。",
                    "硬件监控", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (!EnsureHwInfoReady())
            {
                if (MessageBox.Show(
                        "没有 HWiNFO 就取不到温度（CPU / GPU / 硬盘温度会为空）。\r\n\r\n仍要继续运行吗？",
                        "硬件监控", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                    return;
            }

            Application.EnableVisualStyles();
            Application.Run(new HardwareMonitor());
        }
    }

    // ===== HWiNFO 自动获取与配置 =====

    static readonly string[] HWINFO_INI_LINES = new string[]
    {
        "[Settings]",
        "SensorsOnly=1",
        "Autorun=1",
        "OpenSystemSummary=0",
        "ShowWelcomeAndProgress=0",
        "MinimalizeMainWnd=1",
        "MinimalizeSensors=1",
        "MinimalizeSensorsClose=1",
        "SensorsSM=1",
        "OpenSensors=1",
        "SMMemSize=2097152",
        "AutoUpdate=0",
        "StartMinimized=1",
        "NoInfo=1",
        "AutoStart=1",
        "MinMainOnStart=1",
        "Theme=3",
        "SensorsFontFace=Segoe UI",
        "SensorsFontHeight=16",
    };

    static void SetIniKey(List<string> lines, string key, string value, ref bool changed)
    {
        string prefix = key + "=";
        string desired = prefix + value;
        int found = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].Trim().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                if (found < 0)
                {
                    found = i;
                    if (!lines[i].Trim().Equals(desired, StringComparison.OrdinalIgnoreCase))
                    {
                        lines[i] = desired;
                        changed = true;
                    }
                }
                else
                {
                    lines.RemoveAt(i);
                    i--;
                    changed = true;
                }
            }
        }
        if (found < 0)
        {
            int at = lines.FindIndex(l => l.Trim().Equals("[Settings]", StringComparison.OrdinalIgnoreCase));
            if (at >= 0) lines.Insert(at + 1, desired);
            else lines.Add(desired);
            changed = true;
        }
    }

    static void EnsureHwInfoIni(string hwDir)
    {
        try
        {
            Directory.CreateDirectory(hwDir);
            string ini = Path.Combine(hwDir, "HWiNFO64.INI");
            if (!File.Exists(ini))
            {
                File.WriteAllLines(ini, HWINFO_INI_LINES, Encoding.ASCII);
                return;
            }

            var lines = new List<string>(File.ReadAllLines(ini));
            bool changed = false;
            if (!lines.Exists(l => l.Trim().Equals("[Settings]", StringComparison.OrdinalIgnoreCase)))
            {
                lines.Insert(0, "[Settings]");
                changed = true;
            }
            SetIniKey(lines, "SensorsSM", "1", ref changed);
            SetIniKey(lines, "OpenSensors", "1", ref changed);

            if (changed) File.WriteAllLines(ini, lines.ToArray(), Encoding.ASCII);
        }
        catch { }
    }

    const string HWiNFO_MAP = "Global\\HWiNFO_SENS_SM2";

    static string FindHwInfoExe(string appDir)
    {
        string[] cands = new string[]
        {
            Path.Combine(appDir, "HWiNFO", "HWiNFO64.exe"),
            Path.Combine(appDir, "HWiNFO64.exe"),
            Path.Combine(appDir, "..", "HWiNFO", "HWiNFO64.exe"),
            Path.Combine(appDir, "..", "..", "HWiNFO", "HWiNFO64.exe"),
        };
        foreach (var c in cands)
        {
            try { if (File.Exists(c)) return Path.GetFullPath(c); } catch { }
        }
        try
        {
            foreach (var p in Process.GetProcessesByName("HWiNFO64"))
            {
                try { if (p.MainModule != null && File.Exists(p.MainModule.FileName)) return p.MainModule.FileName; } catch { }
            }
        }
        catch { }
        return null;
    }

    static bool HwInfoMapExists()
    {
        try
        {
            using (var mmf = MemoryMappedFile.OpenExisting(HWiNFO_MAP, MemoryMappedFileRights.Read))
            { return true; }
        }
        catch { return false; }
    }

    static bool EnsureHwInfoReady()
    {
        string appDir = Path.GetDirectoryName(Application.ExecutablePath);
        string hwDir = Path.Combine(appDir, "HWiNFO");
        string exe = Path.Combine(hwDir, "HWiNFO64.exe");

        string foundExe = FindHwInfoExe(appDir);
        if (foundExe != null)
        {
            EnsureHwInfoIni(Path.GetDirectoryName(foundExe));
            return true;
        }

        EnsureHwInfoIni(hwDir);
        if (File.Exists(exe)) return true;

        if (TryDownloadHwInfo(hwDir, exe)) return true;

        var r = MessageBox.Show(
            "缺少 HWiNFO64.exe —— 它是免费的硬件传感器工具，温度数据要靠它。\r\n\r\n" +
            "点【是】：打开官网下载页（下 Portable 便携版），下载完回来选文件\r\n" +
            "点【否】：直接选择我已经下载好的文件（.zip 或 HWiNFO64.exe）\r\n" +
            "点【取消】：这次不装（其它数据照常显示，温度为空）",
            "硬件监控 —— 需要 HWiNFO", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Information);

        if (r == DialogResult.Cancel) return false;

        if (r == DialogResult.Yes)
        {
            try { Process.Start("https://www.hwinfo.com/download/"); } catch { }
            if (MessageBox.Show(
                    "下载完成后点【确定】，然后选中下载到的文件（zip 或 HWiNFO64.exe），程序会自动装好。",
                    "硬件监控", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
                return false;
        }

        using (var dlg = new OpenFileDialog())
        {
            dlg.Title = "选择已下载的 HWiNFO（.zip 或 HWiNFO64.exe）";
            dlg.Filter = "HWiNFO 压缩包或程序 (*.zip;*.exe)|*.zip;*.exe|所有文件 (*.*)|*.*";
            if (dlg.ShowDialog() != DialogResult.OK) return false;
            return InstallHwInfoFrom(dlg.FileName, hwDir, exe);
        }
    }

    static bool InstallHwInfoFrom(string file, string hwDir, string exe)
    {
        try
        {
            Directory.CreateDirectory(hwDir);
            if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using (var zip = ZipFile.OpenRead(file))
                {
                    bool got = false;
                    foreach (var e in zip.Entries)
                    {
                        if (e.Name.Equals("HWiNFO64.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            e.ExtractToFile(exe, true);
                            got = true;
                        }
                        else if (e.Name.Equals("HWiNFO64.INI", StringComparison.OrdinalIgnoreCase))
                        {
                            string dst = Path.Combine(hwDir, "HWiNFO64.INI");
                            if (!File.Exists(dst)) e.ExtractToFile(dst, true);
                        }
                    }
                    if (!got)
                    {
                        MessageBox.Show("这个压缩包里没找到 HWiNFO64.exe，请确认下载的是 HWiNFO 的 Portable 版。",
                            "硬件监控", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return false;
                    }
                }
            }
            else
            {
                File.Copy(file, exe, true);
            }
            EnsureHwInfoIni(hwDir);
            return File.Exists(exe);
        }
        catch (Exception ex)
        {
            MessageBox.Show("安装 HWiNFO 失败：" + ex.Message, "硬件监控", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    static bool TryDownloadHwInfo(string hwDir, string exe)
    {
        try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
        catch { }
        string[] urls = new string[]
        {
            "https://www.hwinfo.com/files/hwi_854.zip",
        };
        foreach (var u in urls)
        {
            try
            {
                string tmp = Path.Combine(Path.GetTempPath(), "hwinfo-auto.zip");
                using (var wc = new WebClient())
                {
                    wc.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                    wc.DownloadFile(u, tmp);
                }
                if (InstallHwInfoFrom(tmp, hwDir, exe))
                {
                    try { File.Delete(tmp); } catch { }
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    static bool EnsureHwInfo(bool forceRestart)
    {
        if (Interlocked.CompareExchange(ref hwRestarting, 1, 0) != 0) return false;
        string appDir = Path.GetDirectoryName(Application.ExecutablePath);
        string log = Path.Combine(appDir, "hwinfo_launch.log");
        var sb = new StringBuilder();
        try
        {
            if (!forceRestart && HwInfoMapExists())
            {
                var probe = HwInfoData.Read();
                if (probe.Readings().Count > 0)
                {
                    sb.AppendLine("reused existing HWiNFO shared memory at " + DateTime.Now.ToString("HH:mm:ss"));
                    File.WriteAllText(log, sb.ToString());
                    return true;
                }
            }

            string exe = FindHwInfoExe(appDir);
            if (exe == null)
            {
                sb.AppendLine("exe not found in any candidate path (appDir=" + appDir + ")");
                File.WriteAllText(log, sb.ToString());
                return false;
            }
            sb.AppendLine("exe = " + exe);

            string hwDir = Path.GetDirectoryName(exe);
            EnsureHwInfoIni(hwDir);
            sb.AppendLine("ini ensured at " + Path.Combine(hwDir, "HWiNFO64.INI"));

            int killed = 0;
            foreach (var p in Process.GetProcessesByName("HWiNFO64"))
            {
                try { p.Kill(); killed++; } catch { }
                finally { try { p.Dispose(); } catch { } }
            }
            if (killed > 0)
            {
                sb.AppendLine("killed " + killed + " instance(s)");
                Thread.Sleep(2500);
            }

            var psi = new ProcessStartInfo(exe);
            psi.WorkingDirectory = hwDir;
            psi.UseShellExecute = true;
            using (var proc = Process.Start(psi))
            {
                hwLaunchedByUs = true;
                hwLaunchedPid = (proc != null) ? proc.Id : 0;
                hwLastRestart = DateTime.Now;
            }
            sb.AppendLine("launched (pid=" + hwLaunchedPid + ") at " + DateTime.Now.ToString("HH:mm:ss"));

            bool ok = false;
            for (int i = 0; i < 20; i++)
            {
                Thread.Sleep(1000);
                if (HwInfoMapExists())
                {
                    ok = true;
                    sb.AppendLine("shared memory ready after " + (i + 1) + "s");
                    break;
                }
            }
            if (!ok) sb.AppendLine("WARN: shared memory never appeared（检查 INI 的 SensorsSM / 是否有安全软件拦截）");

            File.WriteAllText(log, sb.ToString());
            return ok;
        }
        catch (Exception ex)
        {
            sb.AppendLine("error: " + ex.Message);
            try { File.WriteAllText(log, sb.ToString()); } catch { }
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref hwRestarting, 0);
        }
    }
}

// ===== HWiNFO 共享内存读取（按需读头 + 复用缓冲区，避免每 2 秒分配 31 MB LOH）=====
class Reading
{
    public string sensor;
    public string label;
    public double value;
}

class HwInfoData
{
    static readonly object bufLock = new object();
    static byte[] sharedBuf = new byte[0];

    List<Reading> list = new List<Reading>();
    public long PollTime;

    public static HwInfoData Read()
    {
        var d = new HwInfoData();
        try
        {
            using (var mmf = MemoryMappedFile.OpenExisting("Global\\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read))
            using (var view = mmf.CreateViewStream(0, 0, MemoryMappedFileAccess.Read))
            {
                if (view.Length < 44) return d;
                byte[] hdr = new byte[44];
                if (ReadExact(view, hdr, 0, 44) < 44) return d;
                if (BitConverter.ToUInt32(hdr, 0) != 0x53695748) return d;

                d.PollTime = BitConverter.ToInt64(hdr, 12);
                uint offSensor = BitConverter.ToUInt32(hdr, 20);
                uint szSensor = BitConverter.ToUInt32(hdr, 24);
                uint nSensor = BitConverter.ToUInt32(hdr, 28);
                uint offReading = BitConverter.ToUInt32(hdr, 32);
                uint szReading = BitConverter.ToUInt32(hdr, 36);
                uint nReading = BitConverter.ToUInt32(hdr, 40);

                if (szSensor < 264 || szReading < 292 || nSensor > 10000 || nReading > 100000) return d;

                long endSensor = (long)offSensor + (long)nSensor * szSensor;
                long endReading = (long)offReading + (long)nReading * szReading;
                long needed = Math.Max(endSensor, endReading);
                if (needed <= 44 || needed > view.Length || needed > 64 * 1024 * 1024) return d;

                lock (bufLock)
                {
                    if (sharedBuf.Length < needed) sharedBuf = new byte[needed];
                    view.Position = 0;
                    if (ReadExact(view, sharedBuf, 0, (int)needed) < needed) return d;

                    string[] sensorNames = new string[nSensor];
                    for (int i = 0; i < nSensor; i++)
                    {
                        int b = (int)(offSensor + (uint)i * szSensor);
                        sensorNames[i] = AStr(sharedBuf, b + 8, 256);
                    }

                    d.list.Capacity = (int)nReading;
                    for (int j = 0; j < nReading; j++)
                    {
                        int b = (int)(offReading + (uint)j * szReading);
                        uint sidx = BitConverter.ToUInt32(sharedBuf, b + 4);
                        string label = AStr(sharedBuf, b + 12, 256);
                        double val = BitConverter.ToDouble(sharedBuf, b + 284);
                        string sn = sidx < sensorNames.Length ? sensorNames[sidx] : "";
                        d.list.Add(new Reading { sensor = sn, label = label, value = val });
                    }
                }
            }
        }
        catch { }
        return d;
    }

    static int ReadExact(Stream s, byte[] buf, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = s.Read(buf, offset + total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    public List<HwReading> Readings()
    {
        var res = new List<HwReading>(list.Count);
        foreach (var r in list)
        {
            var x = new HwReading();
            x.Sensor = r.sensor;
            x.Label = (r.label ?? "").Trim();
            x.Value = r.value;
            res.Add(x);
        }
        return res;
    }

    static string AStr(byte[] buf, int off, int n)
    {
        int max = Math.Min(off + n, buf.Length);
        var sb = new StringBuilder();
        for (int i = off; i < max; i++)
        {
            if (buf[i] == 0) break;
            sb.Append((char)buf[i]);
        }
        return sb.ToString();
    }
}

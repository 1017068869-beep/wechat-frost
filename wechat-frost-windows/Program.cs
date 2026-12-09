using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

/// <summary>
/// 只盖住微信自己的窗口。鼠标路径只读光标坐标，不安装事件拦截。
/// </summary>
internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Native.EnableDpi();
        Mutex mutex = new Mutex(false, "Local\\WeChatFrost");
        try
        {
            if (!mutex.WaitOne(0)) return;
        }
        catch (AbandonedMutexException)
        {
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new FrostApp());
        GC.KeepAlive(mutex);
    }
}

internal sealed class FrostApp : ApplicationContext
{
    private const int MinWidth = 200;
    private const int MinHeight = 160;

    private readonly int myPid = Process.GetCurrentProcess().Id;
    private readonly HashSet<string> ignoredOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> screenshotOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private NotifyIcon tray;
    private ToolStripMenuItem stateItem;
    private ToolStripMenuItem pauseItem;
    private Icon coveredIcon;
    private Icon pausedIcon;
    private bool paused;
    private System.Windows.Forms.Timer mouseTimer;
    private System.Windows.Forms.Timer geometryTimer;
    private bool trackingMotion;
    private DateTime motionQuietAt = DateTime.MinValue;
    private DateTime namesFreshUntil = DateTime.MinValue;
    private Dictionary<int, string> nameByPid = new Dictionary<int, string>();
    private HashSet<int> wechatPids = new HashSet<int>();
    private List<ListedWindow> cachedWindows = new List<ListedWindow>();
    private Dictionary<IntPtr, Overlay> overlays = new Dictionary<IntPtr, Overlay>();
    private HashSet<IntPtr> revealed = new HashSet<IntPtr>();
    private bool liftingForScreenshot;
    private DateTime screenshotLiftUntil = DateTime.MinValue;

    public FrostApp()
    {
        ignoredOwners.Add("Progman");
        ignoredOwners.Add("WorkerW");
        screenshotOwners.Add("ScreenClippingHost");
        screenshotOwners.Add("SnippingTool");
        Native.RegisterOverlayClass();
        BuildTray();
        Log("started pid " + myPid);
        mouseTimer = new System.Windows.Forms.Timer();
        mouseTimer.Interval = 16;
        mouseTimer.Tick += delegate { Safe(SyncMouse); };
        mouseTimer.Start();
        SetGeometryRate(false);
        SyncGeometry();
    }

    private void BuildTray()
    {
        coveredIcon = MakeIcon(false);
        pausedIcon = MakeIcon(true);
        tray = new NotifyIcon();
        tray.Icon = coveredIcon;
        tray.Text = "微信磨砂";
        tray.Visible = true;
        ContextMenuStrip menu = new ContextMenuStrip();
        stateItem = new ToolStripMenuItem("正在查找微信");
        stateItem.Enabled = false;
        pauseItem = new ToolStripMenuItem("暂停");
        pauseItem.Click += delegate { TogglePause(); };
        ToolStripMenuItem quit = new ToolStripMenuItem("退出");
        quit.Click += delegate { Quit(); };
        menu.Items.Add(stateItem);
        menu.Items.Add(pauseItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(quit);
        tray.ContextMenuStrip = menu;
    }

    private void TogglePause()
    {
        paused = !paused;
        pauseItem.Text = paused ? "继续" : "暂停";
        tray.Icon = paused ? pausedIcon : coveredIcon;
        if (paused)
        {
            foreach (Overlay overlay in overlays.Values)
            {
                overlay.SetCovered(false);
            }
            stateItem.Text = "已暂停";
        }
        Log(paused ? "paused" : "resumed");
    }

    private void Quit()
    {
        mouseTimer.Stop();
        geometryTimer.Stop();
        foreach (Overlay overlay in overlays.Values)
        {
            overlay.Destroy();
        }
        overlays.Clear();
        tray.Visible = false;
        tray.Dispose();
        coveredIcon.Dispose();
        pausedIcon.Dispose();
        ExitThread();
    }

    private void Safe(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log("error " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>
    /// 窗口范围。静止时每 0.2 秒看一次，正在移动时每秒 30 次。
    /// </summary>
    private void SyncGeometry()
    {
        EnsureNames();
        cachedWindows = Native.ListWindows(nameByPid);
        if (wechatPids.Count == 0)
        {
            RemoveOverlays(new HashSet<IntPtr>());
            UpdateStatus();
            return;
        }

        HashSet<IntPtr> seen = new HashSet<IntPtr>();
        bool moved = false;
        for (int i = 0; i < cachedWindows.Count; i++)
        {
            ListedWindow window = cachedWindows[i];
            if (!wechatPids.Contains(window.Pid)) continue;
            if (!window.OnScreen) continue;
            if (window.Width < MinWidth || window.Height < MinHeight) continue;
            seen.Add(window.Hwnd);
            Overlay overlay;
            if (!overlays.TryGetValue(window.Hwnd, out overlay))
            {
                overlay = new Overlay(window.Hwnd, window.Rect);
                overlays[window.Hwnd] = overlay;
                moved = true;
                Log("cover " + window.Hwnd.ToInt64() + " " + window.Width + "x" + window.Height);
            }
            if (!Native.Near(overlay.Rect, window.Rect))
            {
                overlay.Move(window.Rect);
                moved = true;
            }
            if (!paused && overlay.Covering && !IsSnapped(overlay, window.Hwnd))
            {
                overlay.Restack();
            }
        }
        RemoveOverlays(seen);
        if (moved)
        {
            motionQuietAt = DateTime.UtcNow.AddMilliseconds(600);
            SetGeometryRate(true);
        }
        else if (trackingMotion && DateTime.UtcNow > motionQuietAt)
        {
            SetGeometryRate(false);
        }
        if (paused) return;
        SyncMouse();
    }

    private void UpdateStatus()
    {
        if (paused) return;
        string next;
        if (wechatPids.Count == 0) next = "微信没在运行";
        else if (overlays.Count == 0) next = "没找到微信窗口";
        else if (liftingForScreenshot) next = "正在截屏，遮罩已掀开";
        else if (revealed.Count > 0) next = "鼠标在微信上，已掀开";
        else next = "正在遮住微信";
        if (stateItem.Text != next) stateItem.Text = next;
    }

    /// <summary>
    /// 只比较光标和上一轮记下的矩形。输入法候选框悬在微信上时，底下那扇也保持掀开。
    /// </summary>
    private void SyncMouse()
    {
        if (paused) return;
        bool shot = ScreenshotIsActive();
        if (shot) screenshotLiftUntil = DateTime.UtcNow.AddMilliseconds(400);
        if (shot || DateTime.UtcNow < screenshotLiftUntil)
        {
            if (!liftingForScreenshot) Log("screenshot lift");
            liftingForScreenshot = true;
            foreach (Overlay overlay in overlays.Values)
            {
                overlay.SetCovered(false);
            }
            revealed = new HashSet<IntPtr>(overlays.Keys);
            UpdateStatus();
            return;
        }
        if (liftingForScreenshot) Log("screenshot restore");
        liftingForScreenshot = false;

        Native.POINT cursor;
        Native.GetCursorPos(out cursor);
        ListedWindow hit = FrontWindow(cursor.X, cursor.Y);
        IntPtr foreground = Native.GetForegroundWindow();
        uint foregroundPidRaw;
        Native.GetWindowThreadProcessId(foreground, out foregroundPidRaw);
        bool wechatActive = wechatPids.Contains((int)foregroundPidRaw);
        bool hitIsWeChat = hit.Hwnd != IntPtr.Zero && wechatPids.Contains(hit.Pid);
        bool hitIsIme = hit.Hwnd != IntPtr.Zero && IsInputMethod(hit);
        bool interacting = hitIsWeChat || (wechatActive && hitIsIme);

        HashSet<IntPtr> reveal = new HashSet<IntPtr>();
        if (interacting)
        {
            List<int> containing = new List<int>();
            for (int i = 0; i < cachedWindows.Count; i++)
            {
                ListedWindow window = cachedWindows[i];
                if (!overlays.ContainsKey(window.Hwnd)) continue;
                if (Native.Contains(window.Rect, cursor.X, cursor.Y)) containing.Add(i);
            }
            if (containing.Count == 0 && (hitIsIme || hitIsWeChat))
            {
                for (int i = 0; i < cachedWindows.Count; i++)
                {
                    if (overlays.ContainsKey(cachedWindows[i].Hwnd))
                    {
                        containing.Add(i);
                        break;
                    }
                }
            }
            if (containing.Count > 0)
            {
                int anchor = containing[0];
                for (int n = 1; n < containing.Count; n++)
                {
                    if (containing[n] < anchor) anchor = containing[n];
                }
                for (int n = 0; n < containing.Count; n++)
                {
                    reveal.Add(cachedWindows[containing[n]].Hwnd);
                }
                RECTHolder anchorRect = cachedWindows[anchor].Rect;
                for (int i = 0; i < anchor; i++)
                {
                    ListedWindow window = cachedWindows[i];
                    if (!overlays.ContainsKey(window.Hwnd)) continue;
                    if (Native.Intersects(window.Rect, anchorRect)) reveal.Add(window.Hwnd);
                }
            }
        }

        foreach (KeyValuePair<IntPtr, Overlay> pair in overlays)
        {
            pair.Value.SetCovered(!reveal.Contains(pair.Key));
        }
        revealed = reveal;
        UpdateStatus();
    }

    /// <summary>
    /// 截图选择层会铺满一整块屏幕。截完以后 SnippingTool 进程还在，不能靠进程名判断。
    /// </summary>
    private bool ScreenshotIsActive()
    {
        for (int i = 0; i < cachedWindows.Count; i++)
        {
            ListedWindow window = cachedWindows[i];
            if (!window.OnScreen) continue;
            if (!screenshotOwners.Contains(window.Owner)) continue;
            if (Native.CoversSomeMonitor(window.Rect)) return true;
        }
        return false;
    }

    private ListedWindow FrontWindow(int x, int y)
    {
        for (int i = 0; i < cachedWindows.Count; i++)
        {
            ListedWindow window = cachedWindows[i];
            if (window.Pid == myPid) continue;
            if (!window.OnScreen) continue;
            if (window.Alpha <= 0.01f) continue;
            if (ignoredOwners.Contains(window.Owner)) continue;
            if (IsPet(window)) continue;
            if (Native.Contains(window.Rect, x, y)) return window;
        }
        return new ListedWindow();
    }

    /// <summary>
    /// ChatGPT / Codex 的小宠物是浮在最上面的透明层，鼠标停在上面时仍按底下的窗口判断。
    /// 普通的 ChatGPT 窗口不在此列。
    /// </summary>
    private bool IsPet(ListedWindow window)
    {
        if (!IsPetOwner(window.Owner)) return false;
        int ex = window.ExStyle;
        if ((ex & Native.WS_EX_TRANSPARENT) != 0) return true;
        if (window.Alpha < 0.2f) return true;
        bool topmost = (ex & Native.WS_EX_TOPMOST) != 0;
        bool tool = (ex & Native.WS_EX_TOOLWINDOW) != 0;
        int area = window.Width * window.Height;
        if (topmost && (tool || area < 220 * 220)) return true;
        if (tool && (ex & Native.WS_EX_NOACTIVATE) != 0 && area < 320 * 320) return true;
        return false;
    }

    private static bool IsPetOwner(string owner)
    {
        return owner.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase)
            || owner.Equals("Codex", StringComparison.OrdinalIgnoreCase)
            || owner.Equals("codex", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsInputMethod(ListedWindow window)
    {
        string owner = window.Owner;
        if (owner.IndexOf("输入法", StringComparison.Ordinal) >= 0) return true;
        if (owner.IndexOf("Input Method", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (owner.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase)) return true;
        if (owner.Equals("ChsIME", StringComparison.OrdinalIgnoreCase)) return true;
        if (owner.Equals("ctfmon", StringComparison.OrdinalIgnoreCase)) return true;
        string[] names = new string[]
        {
            "TextInputMenuAgent", "Sogou", "搜狗输入法", "QQPinyin", "QQ输入法",
            "BaiduPinyin", "百度输入法", "WeType", "微信键盘", "iFlyIME"
        };
        for (int i = 0; i < names.Length; i++)
        {
            if (owner.Equals(names[i], StringComparison.OrdinalIgnoreCase)) return true;
        }
        string cls = window.ClassName;
        if (cls.IndexOf("IME", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (cls.IndexOf("Candidate", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    /// <summary>
    /// 遮罩应紧贴自己的那扇窗。中间若夹了别的程序，就把遮罩收回去。
    /// </summary>
    private bool IsSnapped(Overlay overlay, IntPtr target)
    {
        IntPtr hwnd = Native.GetWindow(overlay.Hwnd, Native.GW_HWNDNEXT);
        int guard = 0;
        while (hwnd != IntPtr.Zero && guard < 40)
        {
            guard++;
            if (hwnd == target) return true;
            if (!IsOurOverlay(hwnd)) return false;
            hwnd = Native.GetWindow(hwnd, Native.GW_HWNDNEXT);
        }
        return false;
    }

    private bool IsOurOverlay(IntPtr hwnd)
    {
        foreach (Overlay overlay in overlays.Values)
        {
            if (overlay.Hwnd == hwnd) return true;
        }
        return false;
    }

    private void RemoveOverlays(HashSet<IntPtr> seen)
    {
        List<IntPtr> stale = new List<IntPtr>();
        foreach (IntPtr id in overlays.Keys)
        {
            if (!seen.Contains(id) || !Native.IsWindow(id)) stale.Add(id);
        }
        for (int i = 0; i < stale.Count; i++)
        {
            Overlay overlay;
            if (!overlays.TryGetValue(stale[i], out overlay)) continue;
            overlay.Destroy();
            overlays.Remove(stale[i]);
            Log("removed window " + stale[i].ToInt64());
        }
    }

    private void EnsureNames()
    {
        if (DateTime.UtcNow < namesFreshUntil && nameByPid.Count > 0) return;
        Dictionary<int, string> map = new Dictionary<int, string>();
        HashSet<int> wechat = new HashSet<int>();
        Process[] all = Process.GetProcesses();
        for (int i = 0; i < all.Length; i++)
        {
            try
            {
                string name = all[i].ProcessName;
                map[all[i].Id] = name;
                if (IsWeChatName(name)) wechat.Add(all[i].Id);
            }
            catch (Exception)
            {
            }
            finally
            {
                all[i].Dispose();
            }
        }
        nameByPid = map;
        wechatPids = wechat;
        namesFreshUntil = DateTime.UtcNow.AddMilliseconds(500);
    }

    private static bool IsWeChatName(string name)
    {
        return name.Equals("Weixin", StringComparison.OrdinalIgnoreCase)
            || name.Equals("WeChat", StringComparison.OrdinalIgnoreCase)
            || name.Equals("WeChatAppEx", StringComparison.OrdinalIgnoreCase)
            || name.Equals("WeChatPlayer", StringComparison.OrdinalIgnoreCase);
    }

    private void SetGeometryRate(bool fast)
    {
        int interval = fast ? 33 : 200;
        if (geometryTimer == null)
        {
            trackingMotion = fast;
            geometryTimer = new System.Windows.Forms.Timer();
            geometryTimer.Interval = interval;
            geometryTimer.Tick += delegate { Safe(SyncGeometry); };
            geometryTimer.Start();
            return;
        }
        if (trackingMotion == fast) return;
        trackingMotion = fast;
        geometryTimer.Interval = interval;
    }

    private static Icon MakeIcon(bool paused)
    {
        Bitmap bmp = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using (Pen pen = new Pen(Color.FromArgb(37, 99, 235), 2.4f))
            using (SolidBrush brush = new SolidBrush(Color.FromArgb(37, 99, 235)))
            {
                g.DrawEllipse(pen, 5f, 10f, 22f, 12f);
                g.FillEllipse(brush, 13f, 12f, 6f, 6f);
                if (!paused) g.DrawLine(pen, 6f, 26f, 26f, 6f);
            }
        }
        IntPtr handle = bmp.GetHicon();
        Icon wrapped = Icon.FromHandle(handle);
        Icon clone = (Icon)wrapped.Clone();
        wrapped.Dispose();
        bmp.Dispose();
        return clone;
    }

    private static void Log(string message)
    {
        try
        {
            string line = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss") + " " + message + Environment.NewLine;
            string path = Path.Combine(Path.GetTempPath(), "wechat-frost.log");
            File.AppendAllText(path, line, Encoding.UTF8);
        }
        catch (Exception)
        {
        }
    }
}

internal struct ListedWindow
{
    public IntPtr Hwnd;
    public int Pid;
    public RECTHolder Rect;
    public string Owner;
    public string ClassName;
    public int ExStyle;
    public float Alpha;
    public bool OnScreen;
    public int Width;
    public int Height;
}

internal struct RECTHolder
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
}

internal sealed class Overlay
{
    public readonly IntPtr Target;
    public readonly IntPtr Hwnd;
    public RECTHolder Rect;
    public bool Covering;

    public Overlay(IntPtr target, RECTHolder rect)
    {
        Target = target;
        Rect = rect;
        int width = Math.Max(1, rect.Right - rect.Left);
        int height = Math.Max(1, rect.Bottom - rect.Top);
        Hwnd = Native.CreateWindowEx(
            Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE,
            Native.OverlayClass,
            "",
            Native.WS_POPUP,
            rect.Left,
            rect.Top,
            width,
            height,
            IntPtr.Zero,
            IntPtr.Zero,
            Native.Module,
            IntPtr.Zero);
        if (Hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException("CreateWindowEx " + Native.GetLastError());
        }
        Native.ApplyFrost(Hwnd);
        Native.Place(Hwnd, target, rect.Left, rect.Top, width, height, Native.SWP_SHOWWINDOW);
        Covering = true;
    }

    public void Move(RECTHolder rect)
    {
        Rect = rect;
        int width = Math.Max(1, rect.Right - rect.Left);
        int height = Math.Max(1, rect.Bottom - rect.Top);
        if (Covering)
        {
            Native.Place(Hwnd, Target, rect.Left, rect.Top, width, height, 0);
        }
        else
        {
            Native.SetWindowPos(
                Hwnd,
                IntPtr.Zero,
                rect.Left,
                rect.Top,
                width,
                height,
                Native.SWP_NOACTIVATE | Native.SWP_NOZORDER | Native.SWP_NOOWNERZORDER);
        }
    }

    public void Restack()
    {
        Native.Place(Hwnd, Target, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_SHOWWINDOW);
    }

    public void SetCovered(bool covered)
    {
        if (Covering == covered) return;
        Covering = covered;
        if (!covered)
        {
            Native.ShowWindow(Hwnd, Native.SW_HIDE);
            return;
        }
        Native.ApplyFrost(Hwnd);
        int width = Math.Max(1, Rect.Right - Rect.Left);
        int height = Math.Max(1, Rect.Bottom - Rect.Top);
        Native.Place(Hwnd, Target, Rect.Left, Rect.Top, width, height, Native.SWP_SHOWWINDOW);
    }

    public void Destroy()
    {
        if (Hwnd != IntPtr.Zero) Native.DestroyWindow(Hwnd);
        Covering = false;
    }
}

internal static class Native
{
    public const string OverlayClass = "WeChatFrostOverlay";
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_LAYERED = 0x00080000;
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const int WS_POPUP = unchecked((int)0x80000000);
    public const uint LWA_ALPHA = 0x2;
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_SHOWWINDOW = 0x0040;
    public const uint SWP_NOOWNERZORDER = 0x0200;
    public const int SW_HIDE = 0;
    public const int GW_HWNDNEXT = 2;
    public const int GW_HWNDPREV = 3;
    public const int GWL_EXSTYLE = -20;
    public const int DWMWA_CLOAKED = 14;
    public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    public static IntPtr Module;
    private static WndProc proc;
    private static bool registered;

    public delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize;
        public int style;
        public WndProc lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int cxLeftWidth;
        public int cxRightWidth;
        public int cyTopHeight;
        public int cyBottomHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateWindowEx(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    public static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hwnd, IntPtr hwndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    public static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    public static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out uint crKey, out byte bAlpha, out uint dwFlags);

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumProc lpEnumFunc, IntPtr lParam);

    public delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    private delegate bool MonitorProc(IntPtr monitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorProc proc, IntPtr data);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hwnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern int GetWindowLong(IntPtr hwnd, int nIndex);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hwnd, int uCmd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern int SetWindowRgn(IntPtr hwnd, IntPtr hRgn, bool bRedraw);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, int lpCursorName);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int fnObject);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    [DllImport("kernel32.dll")]
    public static extern int GetLastError();

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    public static void EnableDpi()
    {
        try
        {
            SetProcessDpiAwarenessContext(new IntPtr(-4));
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// SetWindowPos 的插入点是排在自己前面的那扇窗。要盖住微信，得插到它上面那一扇的后面。
    /// </summary>
    public static void Place(IntPtr overlay, IntPtr target, int x, int y, int width, int height, uint extra)
    {
        IntPtr above = GetWindow(target, GW_HWNDPREV);
        int guard = 0;
        while (above != IntPtr.Zero && guard < 16)
        {
            StringBuilder cls = new StringBuilder(64);
            GetClassName(above, cls, cls.Capacity);
            if (!cls.ToString().Equals(OverlayClass, StringComparison.Ordinal)) break;
            above = GetWindow(above, GW_HWNDPREV);
            guard++;
        }
        SetWindowPos(overlay, above, x, y, width, height, SWP_NOACTIVATE | SWP_NOOWNERZORDER | extra);
    }

    public static void RegisterOverlayClass()
    {
        if (registered) return;
        Module = GetModuleHandle(null);
        proc = OverlayProc;
        WNDCLASSEX wc = new WNDCLASSEX();
        wc.cbSize = Marshal.SizeOf(typeof(WNDCLASSEX));
        wc.lpfnWndProc = proc;
        wc.hInstance = Module;
        wc.hCursor = LoadCursor(IntPtr.Zero, 32512);
        wc.hbrBackground = IntPtr.Zero;
        wc.lpszClassName = OverlayClass;
        RegisterClassEx(ref wc);
        registered = true;
    }

    /// <summary>
    /// 磨砂。不用分层窗口：分层窗口的亚克力不吃圆角区域，四角会盖住微信自己的圆角。
    /// </summary>
    public static void ApplyFrost(IntPtr hwnd)
    {
        int backdrop = 3;
        DwmSetWindowAttribute(hwnd, 38, ref backdrop, 4);
        int host = 1;
        DwmSetWindowAttribute(hwnd, 17, ref host, 4);
        int corner = 2;
        DwmSetWindowAttribute(hwnd, 33, ref corner, 4);
        MARGINS margins = new MARGINS();
        margins.cxLeftWidth = -1;
        margins.cxRightWidth = -1;
        margins.cyTopHeight = -1;
        margins.cyBottomHeight = -1;
        DwmExtendFrameIntoClientArea(hwnd, ref margins);

        AccentPolicy policy = new AccentPolicy();
        policy.AccentState = 4;
        policy.AccentFlags = 2;
        policy.GradientColor = 0xC8F0F0F2;
        int size = Marshal.SizeOf(typeof(AccentPolicy));
        IntPtr data = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, data, false);
            WindowCompositionAttributeData attribute = new WindowCompositionAttributeData();
            attribute.Attribute = 19;
            attribute.Data = data;
            attribute.SizeOfData = size;
            SetWindowCompositionAttribute(hwnd, ref attribute);
        }
        finally
        {
            Marshal.FreeHGlobal(data);
        }
    }

    private static IntPtr OverlayProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == 0x84) return new IntPtr(-1);
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    public static List<ListedWindow> ListWindows(Dictionary<int, string> names)
    {
        List<ListedWindow> list = new List<ListedWindow>();
        EnumProc callback = delegate(IntPtr hwnd, IntPtr lParam)
        {
            ListedWindow window = Describe(hwnd, names);
            if (window.Hwnd != IntPtr.Zero) list.Add(window);
            return true;
        };
        EnumWindows(callback, IntPtr.Zero);
        return list;
    }

    private static ListedWindow Describe(IntPtr hwnd, Dictionary<int, string> names)
    {
        ListedWindow window = new ListedWindow();
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return window;
        int cloaked;
        DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out cloaked, 4);
        if (cloaked != 0) return window;
        uint pidRaw;
        GetWindowThreadProcessId(hwnd, out pidRaw);
        int pid = (int)pidRaw;
        string owner;
        if (!names.TryGetValue(pid, out owner)) owner = "";
        if (owner.Equals("WeChatFrost", StringComparison.OrdinalIgnoreCase)) return window;
        RECT rect;
        if (!GetWindowRect(hwnd, out rect)) return window;
        RECT extended;
        int hr = DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out extended, Marshal.SizeOf(typeof(RECT)));
        int windowWidth = rect.Right - rect.Left;
        int extendedWidth = extended.Right - extended.Left;
        if (hr == 0 && extendedWidth > 0 && extended.Bottom > extended.Top && windowWidth > 0
            && Math.Abs(extendedWidth - windowWidth) * 5 < windowWidth)
        {
            rect = extended;
        }
        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return window;
        StringBuilder className = new StringBuilder(256);
        GetClassName(hwnd, className, className.Capacity);
        window.Hwnd = hwnd;
        window.Pid = pid;
        window.Owner = owner;
        window.ClassName = className.ToString();
        window.ExStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        window.Alpha = ReadAlpha(hwnd, window.ExStyle);
        window.Rect = ToHolder(rect);
        window.Width = width;
        window.Height = height;
        window.OnScreen = rect.Left > -8000 && rect.Top > -8000;
        return window;
    }

    private static float ReadAlpha(IntPtr hwnd, int exStyle)
    {
        if ((exStyle & WS_EX_LAYERED) == 0) return 1f;
        uint key;
        byte alpha;
        uint flags;
        if (!GetLayeredWindowAttributes(hwnd, out key, out alpha, out flags)) return 1f;
        if ((flags & LWA_ALPHA) == 0) return 1f;
        return alpha / 255f;
    }

    private static RECTHolder ToHolder(RECT rect)
    {
        RECTHolder holder = new RECTHolder();
        holder.Left = rect.Left;
        holder.Top = rect.Top;
        holder.Right = rect.Right;
        holder.Bottom = rect.Bottom;
        return holder;
    }

    public static bool Near(RECTHolder a, RECTHolder b)
    {
        return Math.Abs(a.Left - b.Left) <= 1
            && Math.Abs(a.Top - b.Top) <= 1
            && Math.Abs((a.Right - a.Left) - (b.Right - b.Left)) <= 1
            && Math.Abs((a.Bottom - a.Top) - (b.Bottom - b.Top)) <= 1;
    }

    public static bool Contains(RECTHolder rect, int x, int y)
    {
        return x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;
    }

    public static bool Intersects(RECTHolder a, RECTHolder b)
    {
        return a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;
    }

    public static bool CoversSomeMonitor(RECTHolder window)
    {
        bool hit = false;
        MonitorProc proc = delegate(IntPtr monitor, IntPtr hdc, ref RECT rect, IntPtr data)
        {
            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            if (width < 100 || height < 100) return true;
            int left = Math.Max(window.Left, rect.Left);
            int top = Math.Max(window.Top, rect.Top);
            int right = Math.Min(window.Right, rect.Right);
            int bottom = Math.Min(window.Bottom, rect.Bottom);
            if (right - left >= width * 3 / 4 && bottom - top >= height * 3 / 4) hit = true;
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
        return hit;
    }
}

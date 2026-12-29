using System.Runtime.InteropServices;

namespace IHaveApple.Native;

/// <summary>
/// Windows 原生窗口能力集合：
/// - DWM Win11 圆角与深色模式
/// - SetWindowSubclass 拦截 WM_SIZING 锁等比缩放、WM_HOTKEY 老板键、托盘消息
/// - SetThreadExecutionState 防息屏/休眠
/// - 原生系统托盘图标与右键菜单
/// </summary>
public sealed class WindowNativeServices : IDisposable
{
    private const uint WmSizing = 0x0214;
    private const uint WmSysCommand = 0x0112;
    private const long ScMaximize = 0xF030;
    private const uint WmSetCursor = 0x0020;
    private const uint WmDpiChanged = 0x02E0;
    private const uint WmDisplayChange = 0x007E;
    private const uint WmHotkey = 0x0312;
    private const uint WmTrayIcon = 0x8001;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmGetMinMaxInfo = 0x0024;
    private const uint SwHide = 0;
    private const uint SwShow = 5;
    private const uint SwRestore = 9;

    private const int HotkeyIdBoss = 0x4948;
    private const uint DwmwaUseImmersiveDarkMode = 20;
    private const uint DwmwaWindowCornerPreference = 33;
    private const uint DwmwcpRound = 2;
    private const uint DwmwcpDoNotRound = 1;

    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;

    private const uint NifMessage = 0x01;
    private const uint NifIcon = 0x02;
    private const uint NifTip = 0x04;
    private const uint NimAdd = 0x00;
    private const uint NimDelete = 0x02;
    private const uint MfString = 0x0000;
    private const uint MfSeparator = 0x0800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;

    private const uint CmdTrayShow = 1001;
    private const uint CmdTrayPlayPause = 1002;
    private const uint CmdTrayNext = 1003;
    private const uint CmdTrayQuit = 1004;

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData);

    private readonly IntPtr _hwnd;
    private readonly SubclassProc _subclassProc;
    private bool _subclassed;
    private bool _hotkeyRegistered;
    private bool _trayAdded;
    private IntPtr _trayIconHandle;
    private double _aspect = 9.0 / 16.0;
    private bool _cursorHidden;
    private bool _disposed;

    public event Action? BossKeyPressed;
    public event Action? DisplayOrDpiChanged;
    public event Action? UserResizing;
    public event Action? MaximizeRequested;
    public event Action? TrayShowRequested;
    public event Action? TrayPlayPauseRequested;
    public event Action? TrayNextRequested;
    public event Action? TrayQuitRequested;

    public WindowNativeServices(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _subclassProc = WindowProc;
        InstallSubclass();
        ApplyWin11Chrome(rounded: true);
    }

    public void SetAspect(double aspect)
    {
        if (aspect > 0.05)
        {
            _aspect = aspect;
        }
    }

    /// <summary>空闲隐藏视频区鼠标光标（通过 WM_SETCURSOR 实现，移出窗口或移动立即恢复，无全局计数泄漏）。</summary>
    public void SetCursorHidden(bool hidden)
    {
        if (_cursorHidden == hidden) return;
        _cursorHidden = hidden;
        if (hidden)
            SetCursor(IntPtr.Zero);
    }

    public void ApplyWin11Chrome(bool rounded)
    {
        int dark = 1;
        _ = DwmSetWindowAttribute(_hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        int pref = (int)(rounded ? DwmwcpRound : DwmwcpDoNotRound);
        _ = DwmSetWindowAttribute(_hwnd, DwmwaWindowCornerPreference, ref pref, sizeof(int));
    }

    public bool RegisterBossKey(string shortcut)
    {
        UnregisterBossKey();
        if (string.IsNullOrWhiteSpace(shortcut)) return false;

        if (!TryParseShortcut(shortcut, out var mods, out var vk))
            return false;

        _hotkeyRegistered = RegisterHotKey(_hwnd, HotkeyIdBoss, mods | 0x4000 /* MOD_NOREPEAT */, vk);
        return _hotkeyRegistered;
    }

    public void UnregisterBossKey()
    {
        if (_hotkeyRegistered)
        {
            UnregisterHotKey(_hwnd, HotkeyIdBoss);
            _hotkeyRegistered = false;
        }
    }

    public void SetKeepAwake(bool keepAwake)
    {
        _ = SetThreadExecutionState(keepAwake
            ? (EsContinuous | EsSystemRequired | EsDisplayRequired)
            : EsContinuous);
    }

    public void ShowWindowNative(bool visible)
    {
        ShowWindow(_hwnd, visible ? SwShow : SwHide);
        if (visible)
        {
            ShowWindow(_hwnd, SwRestore);
            SetForegroundWindow(_hwnd);
        }
    }

    public void EnsureTrayIcon(bool visible)
    {
        if (visible && !_trayAdded)
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (_trayIconHandle == IntPtr.Zero && File.Exists(iconPath))
            {
                _trayIconHandle = LoadImageW(IntPtr.Zero, iconPath, 1 /* IMAGE_ICON */, 32, 32, 0x0010 /* LR_LOADFROMFILE */);
            }

            var nid = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = 1,
                uFlags = NifMessage | NifIcon | NifTip,
                uCallbackMessage = WmTrayIcon,
                hIcon = _trayIconHandle != IntPtr.Zero ? _trayIconHandle : LoadIconW(IntPtr.Zero, new IntPtr(32512)),
                szTip = "IHaveApple"
            };
            _trayAdded = Shell_NotifyIconW(NimAdd, ref nid);
        }
        else if (!visible && _trayAdded)
        {
            RemoveTrayIcon();
        }
    }

    public void RemoveTrayIcon()
    {
        if (!_trayAdded) return;
        var nid = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1
        };
        Shell_NotifyIconW(NimDelete, ref nid);
        _trayAdded = false;
    }

    public static bool SystemReducedMotion()
    {
        bool enabled = true;
        const uint spiGetClientAreaAnimation = 0x1042;
        return SystemParametersInfoW(spiGetClientAreaAnimation, 0, ref enabled, 0) && !enabled;
    }

    public IntRect GetCurrentMonitorWorkArea()
    {
        var mon = MonitorFromWindow(_hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (mon != IntPtr.Zero && GetMonitorInfoW(mon, ref info))
        {
            return new IntRect(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom);
        }
        return new IntRect(0, 0, 1920, 1040);
    }

    /// <summary>按目标矩形查询其所在（或最近）显示器的工作区与 DPI 缩放比，避免跨屏恢复时误用主屏 DPI。</summary>
    public (IntRect WorkArea, double DpiScale) GetMonitorWorkAreaAndScaleForRect(IntRect rect)
    {
        var rc = new RECT { Left = rect.Left, Top = rect.Top, Right = rect.Right, Bottom = rect.Bottom };
        var mon = MonitorFromRect(ref rc, 2 /* MONITOR_DEFAULTTONEAREST */);
        if (mon == IntPtr.Zero)
            return (GetCurrentMonitorWorkArea(), GetDpiScale());

        var work = GetCurrentMonitorWorkArea();
        var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (GetMonitorInfoW(mon, ref info))
            work = new IntRect(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom);

        var scale = GetDpiScale();
        try
        {
            if (GetDpiForMonitor(mon, 0 /* MDT_EFFECTIVE_DPI */, out var dpiX, out _) == 0 && dpiX > 0)
                scale = dpiX / 96.0;
        }
        catch { }

        return (work, scale);
    }

    public double GetDpiScale()
    {
        var dpi = GetDpiForWindow(_hwnd);
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    private void InstallSubclass()
    {
        _subclassed = SetWindowSubclass(_hwnd, _subclassProc, 1, 0);
    }

    private IntPtr WindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData)
    {
        switch (uMsg)
        {
            case WmSizing:
                var rc = Marshal.PtrToStructure<RECT>(lParam);
                var work = GetCurrentMonitorWorkArea();
                var (_, minPxH) = AspectRatioMath.ComputeMinPixelSize(_aspect, GetDpiScale(), work.Height);
                var fitted = AspectRatioMath.FitAspect(
                    wParam.ToInt32(),
                    new IntRect(rc.Left, rc.Top, rc.Right, rc.Bottom),
                    _aspect,
                    minPxH,
                    work.Height);
                var outRc = new RECT { Left = fitted.Left, Top = fitted.Top, Right = fitted.Right, Bottom = fitted.Bottom };
                Marshal.StructureToPtr(outRc, lParam, false);
                UserResizing?.Invoke();
                return new IntPtr(1);

            case WmSysCommand when (wParam.ToInt64() & 0xFFF0) == ScMaximize:
                // 双击顶栏仍会发 SC_MAXIMIZE（即使 IsMaximizable=false），改为等比的「适应屏幕高度」
                MaximizeRequested?.Invoke();
                return IntPtr.Zero;

            case WmGetMinMaxInfo:
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                var (minW, minH) = AspectRatioMath.ComputeMinPixelSize(_aspect, GetDpiScale(), GetCurrentMonitorWorkArea().Height);
                mmi.ptMinTrackSize.X = minW;
                mmi.ptMinTrackSize.Y = minH;
                Marshal.StructureToPtr(mmi, lParam, false);
                return IntPtr.Zero;

            case WmSetCursor:
                // 仅客户区（HTCLIENT = 1）隐藏光标，边框缩放手柄照常显示
                if (_cursorHidden && (lParam.ToInt64() & 0xFFFF) == 1)
                {
                    SetCursor(IntPtr.Zero);
                    return new IntPtr(1);
                }
                break;

            case WmDpiChanged:
            case WmDisplayChange:
                var ret = DefSubclassProc(hWnd, uMsg, wParam, lParam);
                DisplayOrDpiChanged?.Invoke();
                return ret;

            case WmHotkey when wParam.ToInt32() == HotkeyIdBoss:
                BossKeyPressed?.Invoke();
                return IntPtr.Zero;

            case WmTrayIcon:
                var ev = (uint)(lParam.ToInt64() & 0xFFFF);
                if (ev == WmLButtonUp)
                    TrayShowRequested?.Invoke();
                else if (ev == WmRButtonUp)
                    ShowTrayMenu();
                return IntPtr.Zero;
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void ShowTrayMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenuW(menu, MfString, CmdTrayShow, "显示 / 隐藏窗口");
            AppendMenuW(menu, MfString, CmdTrayPlayPause, "播放 / 暂停");
            AppendMenuW(menu, MfString, CmdTrayNext, "下一集");
            AppendMenuW(menu, MfSeparator, 0, null);
            AppendMenuW(menu, MfString, CmdTrayQuit, "退出 IHaveApple");

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            var cmd = TrackPopupMenu(menu, TpmRightButton | TpmReturnCmd, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
            switch (cmd)
            {
                case CmdTrayShow: TrayShowRequested?.Invoke(); break;
                case CmdTrayPlayPause: TrayPlayPauseRequested?.Invoke(); break;
                case CmdTrayNext: TrayNextRequested?.Invoke(); break;
                case CmdTrayQuit: TrayQuitRequested?.Invoke(); break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static bool TryParseShortcut(string shortcut, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;
        var parts = shortcut.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var raw in parts)
        {
            var p = raw.ToUpperInvariant();
            switch (p)
            {
                case "ALT": modifiers |= 0x0001; break;
                case "CTRL":
                case "CONTROL": modifiers |= 0x0002; break;
                case "SHIFT": modifiers |= 0x0004; break;
                case "WIN": modifiers |= 0x0008; break;
                case "`":
                case "~":
                case "OEM3": vk = 0xC0; break;
                case "SPACE": vk = 0x20; break;
                case "ESC":
                case "ESCAPE": vk = 0x1B; break;
                default:
                    if (p.Length == 1 && char.IsLetterOrDigit(p[0]))
                    {
                        vk = p[0];
                    }
                    else if (p.StartsWith('F') && int.TryParse(p[1..], out var fn) && fn is >= 1 and <= 12)
                    {
                        vk = (uint)(0x6F + fn);
                    }
                    break;
            }
        }
        return vk != 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SetKeepAwake(false);
        UnregisterBossKey();
        RemoveTrayIcon();
        if (_trayIconHandle != IntPtr.Zero)
        {
            DestroyIcon(_trayIconHandle);
            _trayIconHandle = IntPtr.Zero;
        }
        if (_subclassed)
        {
            RemoveWindowSubclass(_hwnd, _subclassProc, 1);
            _subclassed = false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, uint dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, uint nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref RECT lprc, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref bool pvParam, uint fWinIni);

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, uint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);
}

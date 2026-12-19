using System.Runtime.InteropServices;

namespace IHaveApple.Native;

/// <summary>
/// 单实例守卫：避免重复启动多个客户端争抢 8899 端口；重复打开时直接唤醒已有窗口。
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = @"Local\IHaveApple_WinUI3_SingleInstance";
    private Mutex? _mutex;

    public bool IsPrimary { get; private set; }

    public bool TryAcquireOrActivateExisting()
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        IsPrimary = createdNew;
        if (!createdNew)
        {
            ActivateExistingWindow();
            _mutex.Dispose();
            _mutex = null;
        }
        return IsPrimary;
    }

    private static void ActivateExistingWindow()
    {
        var currentPid = Environment.ProcessId;
        EnumWindows((hwnd, lParam) =>
        {
            _ = GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == currentPid) return true;

            var buf = new char[256];
            var len = GetWindowTextW(hwnd, buf, buf.Length);
            if (len > 0)
            {
                var title = new string(buf, 0, len);
                if (title.Contains("IHaveApple", StringComparison.Ordinal))
                {
                    ShowWindow(hwnd, 9 /* SW_RESTORE */);
                    SetForegroundWindow(hwnd);
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
    }

    public void Dispose()
    {
        if (_mutex is not null)
        {
            if (IsPrimary)
            {
                try { _mutex.ReleaseMutex(); } catch { }
            }
            _mutex.Dispose();
            _mutex = null;
        }
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, [Out] char[] lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace IHaveApple.Services;

/// <summary>
/// 托管本地 ohgd.exe 守护进程：
/// - 绑定 Windows JobObject (KILL_ON_JOB_CLOSE)，无论正常退出还是异常崩溃绝不残留孤儿进程
/// - 自动发现打包目录 (hgd/ohgd.exe)、环境变量 (IHAVEAPPLE_SDK) 或开发目录
/// - 支持切换缓存目录时热重启，并校验 /v1/health 就绪
/// </summary>
public sealed class OhgdProcessHost : IDisposable
{
    public const string BaseUrl = "http://127.0.0.1:8899";

    private readonly HttpClient _healthClient = new() { Timeout = TimeSpan.FromSeconds(2) };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private IntPtr _jobHandle;
    private string _activeCacheDir = "";
    private bool _disposed;

    public string? ResolvedExePath { get; private set; }

    public async Task<bool> EnsureRunningAsync(string videoCacheDir, int maxCacheMB = 2048, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(videoCacheDir);

            // 若已在运行且缓存目录未变，直接复用
            if (await IsHealthyAsync(ct) &&
                (string.IsNullOrEmpty(_activeCacheDir) || string.Equals(_activeCacheDir, videoCacheDir, StringComparison.OrdinalIgnoreCase)))
            {
                _activeCacheDir = videoCacheDir;
                return true;
            }

            if (_process is not null && !_process.HasExited)
            {
                StopLocked();
            }

            var exe = FindOhgdExecutable();
            if (exe is null)
            {
                Debug.WriteLine("[ohgd] 未找到 ohgd.exe");
                return false;
            }

            ResolvedExePath = exe;
            var sdkDir = Path.GetDirectoryName(exe)!;
            var configFile = Path.Combine(sdkDir, "config.json");
            var profilePath = Path.Combine(Path.GetDirectoryName(videoCacheDir)!, "anonymous.json");

            var args = new List<string>
            {
                "-addr", "127.0.0.1:8899",
                "-cache", videoCacheDir,
                "-profile", profilePath,
                "-max-cache-mb", Math.Max(256, maxCacheMB).ToString()
            };

            if (File.Exists(configFile))
            {
                args.Add("-config");
                args.Add(configFile);
            }

            var bundledFfmpeg = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
            if (File.Exists(bundledFfmpeg))
            {
                args.Add("-ffmpeg");
                args.Add(bundledFfmpeg);
            }

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = sdkDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            var proc = Process.Start(psi);
            if (proc is null) return false;

            _process = proc;
            _activeCacheDir = videoCacheDir;
            AttachToJobObject(proc);

            // 守护进程异常退出自动自愈重启
            proc.EnableRaisingEvents = true;
            var capturedCache = videoCacheDir;
            var capturedMaxMb = maxCacheMB;
            proc.Exited += (_, _) =>
            {
                if (_disposed) return;
                AppLogger.Warn($"[ohgd] 进程意外退出 (code={proc.ExitCode})，1.5 秒后自动拉起");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1500);
                    if (!_disposed && !string.IsNullOrEmpty(capturedCache))
                    {
                        try { await EnsureRunningAsync(capturedCache, capturedMaxMb); } catch { }
                    }
                });
            };

            // 异步消费日志防止缓冲区满阻塞子进程
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!proc.StandardError.EndOfStream)
                    {
                        var line = await proc.StandardError.ReadLineAsync();
                        if (line is not null) Debug.WriteLine("[ohgd] " + line);
                    }
                }
                catch { }
            });

            // 轮询 /v1/health 等待就绪（最多 10 秒）
            for (var i = 0; i < 40; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (proc.HasExited) return false;
                if (await IsHealthyAsync(ct)) return true;
                await Task.Delay(250, ct);
            }

            return await IsHealthyAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> IsHealthyAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _healthClient.GetAsync($"{BaseUrl}/v1/health", ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task RestartAsync(string newVideoCacheDir, int maxCacheMB = 2048, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            StopLocked();
            _activeCacheDir = "";
        }
        finally
        {
            _gate.Release();
        }
        await EnsureRunningAsync(newVideoCacheDir, maxCacheMB, ct);
    }

    public static string? FindOhgdExecutable()
    {
        var envDir = Environment.GetEnvironmentVariable("IHAVEAPPLE_SDK");
        var baseDir = AppContext.BaseDirectory;
        var repoRoot = FindRepoRoot(baseDir);

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(envDir))
            candidates.Add(Path.Combine(envDir, "ohgd.exe"));

        candidates.Add(Path.Combine(baseDir, "hgd", "ohgd.exe"));
        candidates.Add(Path.Combine(baseDir, "ohgd.exe"));

        if (repoRoot is not null)
        {
            candidates.Add(Path.Combine(repoRoot, "dist", "IHaveApple", "hgd", "ohgd.exe"));
            candidates.Add(Path.Combine(repoRoot, "sdk", "hgd", "ohgd.exe"));
            candidates.Add(Path.Combine(repoRoot, "..", "hongguo", "hgd", "ohgd.exe"));
        }

        return candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
    }

    private static string? FindRepoRoot(string startDir)
    {
        var dir = new DirectoryInfo(startDir);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "sdk", "hgd")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private void StopLocked()
    {
        if (_process is null) return;
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(2000);
            }
        }
        catch { }
        finally
        {
            _process.Dispose();
            _process = null;
        }
    }

    private void AttachToJobObject(Process proc)
    {
        try
        {
            if (_jobHandle == IntPtr.Zero)
            {
                _jobHandle = CreateJobObjectW(IntPtr.Zero, null);
                if (_jobHandle == IntPtr.Zero) return;

                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                    {
                        LimitFlags = 0x2000 // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    }
                };
                SetInformationJobObject(_jobHandle, 9 /* JobObjectExtendedLimitInformation */, ref info, (uint)Marshal.SizeOf(info));
            }
            AssignProcessToJobObject(_jobHandle, proc.Handle);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopLocked();
        if (_jobHandle != IntPtr.Zero)
        {
            CloseHandle(_jobHandle);
            _jobHandle = IntPtr.Zero;
        }
        _healthClient.Dispose();
        _gate.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}

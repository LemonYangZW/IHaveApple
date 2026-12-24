using System.Reflection;
using System.Runtime.InteropServices;

namespace IHaveApple.Native;

/// <summary>
/// libmpv-2.dll 原生绑定：直接走 Direct3D 11 DirectComposition（零拷贝 GPU 硬解）。
/// </summary>
internal static partial class LibMpvNative
{
    private const string DllName = "libmpv-2";

    public const int MpvFormatNone = 0;
    public const int MpvFormatString = 1;
    public const int MpvFormatFlag = 3;
    public const int MpvFormatInt64 = 4;
    public const int MpvFormatDouble = 5;

    public const int MpvEventNone = 0;
    public const int MpvEventShutdown = 1;
    public const int MpvEventLogMessage = 2;
    public const int MpvEventStartFile = 6;
    public const int MpvEventEndFile = 7;
    public const int MpvEventFileLoaded = 8;
    public const int MpvEventIdle = 11;
    public const int MpvEventVideoReconfig = 17;
    public const int MpvEventSeek = 20;
    public const int MpvEventPlaybackRestart = 21;
    public const int MpvEventPropertyChange = 22;

    // mpv_log_level：数值越小越严重
    public const int MpvLogLevelFatal = 10;
    public const int MpvLogLevelError = 20;
    public const int MpvLogLevelWarn = 30;

    public const int MpvEndFileReasonEof = 0;
    public const int MpvEndFileReasonStop = 2;
    public const int MpvEndFileReasonQuit = 3;
    public const int MpvEndFileReasonError = 4;

    private static bool _resolverRegistered;

    public static void EnsureResolver()
    {
        if (_resolverRegistered) return;
        _resolverRegistered = true;
        NativeLibrary.SetDllImportResolver(typeof(LibMpvNative).Assembly, ResolveLibMpv);
    }

    private static IntPtr ResolveLibMpv(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, DllName, StringComparison.OrdinalIgnoreCase))
            return IntPtr.Zero;

        var baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "lib", "libmpv-2.dll"),
            Path.Combine(baseDir, "libmpv-2.dll"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "prototype", "lib", "libmpv-2.dll")),
        ];

        foreach (var path in candidates)
        {
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle))
                return handle;
        }

        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEvent
    {
        public int EventId;
        public int Error;
        public ulong ReplyUserdata;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventProperty
    {
        public IntPtr Name;
        public int Format;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvLogMessageData
    {
        public IntPtr Prefix;
        public IntPtr Level;
        public IntPtr Text;
        public int LogLevel;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEndFileData
    {
        public int Reason;
        public int Error;
        public long PlaylistEntryId;
        public long PlaylistInsertId;
        public int PlaylistInsertNumEntries;
    }

    [LibraryImport(DllName, EntryPoint = "mpv_create")]
    public static partial IntPtr Create();

    [LibraryImport(DllName, EntryPoint = "mpv_initialize")]
    public static partial int Initialize(IntPtr ctx);

    [LibraryImport(DllName, EntryPoint = "mpv_terminate_destroy")]
    public static partial void TerminateDestroy(IntPtr ctx);

    [LibraryImport(DllName, EntryPoint = "mpv_wakeup")]
    public static partial void Wakeup(IntPtr ctx);

    [LibraryImport(DllName, EntryPoint = "mpv_free")]
    public static partial void Free(IntPtr data);

    [LibraryImport(DllName, EntryPoint = "mpv_set_option_string", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SetOptionString(IntPtr ctx, string name, string value);

    [LibraryImport(DllName, EntryPoint = "mpv_set_property_string", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SetPropertyString(IntPtr ctx, string name, string value);

    [LibraryImport(DllName, EntryPoint = "mpv_set_property", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SetProperty(IntPtr ctx, string name, int format, ref double data);

    [LibraryImport(DllName, EntryPoint = "mpv_set_property", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int SetPropertyFlag(IntPtr ctx, string name, int format, ref int data);

    [LibraryImport(DllName, EntryPoint = "mpv_get_property", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int GetPropertyInt64(IntPtr ctx, string name, int format, out long data);

    [LibraryImport(DllName, EntryPoint = "mpv_get_property", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int GetPropertyDouble(IntPtr ctx, string name, int format, out double data);

    [LibraryImport(DllName, EntryPoint = "mpv_get_property", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int GetPropertyFlag(IntPtr ctx, string name, int format, out int data);

    [LibraryImport(DllName, EntryPoint = "mpv_get_property_string", StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr GetPropertyStringRaw(IntPtr ctx, string name);

    [LibraryImport(DllName, EntryPoint = "mpv_observe_property", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int ObserveProperty(IntPtr ctx, ulong replyUserdata, string name, int format);

    [LibraryImport(DllName, EntryPoint = "mpv_request_log_messages", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int RequestLogMessages(IntPtr ctx, string minLevel);

    [LibraryImport(DllName, EntryPoint = "mpv_command_string", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int CommandString(IntPtr ctx, string args);

    [LibraryImport(DllName, EntryPoint = "mpv_command")]
    public static partial int Command(IntPtr ctx, IntPtr[] args);

    [LibraryImport(DllName, EntryPoint = "mpv_wait_event")]
    public static partial IntPtr WaitEvent(IntPtr ctx, double timeout);

    [LibraryImport(DllName, EntryPoint = "mpv_error_string")]
    public static partial IntPtr ErrorStringRaw(int error);

    public static string GetPropertyString(IntPtr ctx, string name)
    {
        var ptr = GetPropertyStringRaw(ctx, name);
        if (ptr == IntPtr.Zero) return string.Empty;
        try
        {
            return Marshal.PtrToStringUTF8(ptr) ?? string.Empty;
        }
        finally
        {
            Free(ptr);
        }
    }

    public static string ErrorString(int error)
    {
        var ptr = ErrorStringRaw(error);
        return ptr == IntPtr.Zero ? $"mpv error {error}" : (Marshal.PtrToStringUTF8(ptr) ?? $"mpv error {error}");
    }

    public static int RunCommand(IntPtr ctx, params string[] args)
    {
        var ptrs = new IntPtr[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
                ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            ptrs[args.Length] = IntPtr.Zero;
            return Command(ctx, ptrs);
        }
        finally
        {
            for (var i = 0; i < args.Length; i++)
            {
                if (ptrs[i] != IntPtr.Zero)
                    Marshal.FreeCoTaskMem(ptrs[i]);
            }
        }
    }
}

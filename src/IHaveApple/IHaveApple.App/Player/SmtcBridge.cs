using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Media;
using Windows.Storage.Streams;
using WinRT;

namespace IHaveApple.Player;

/// <summary>
/// Windows 系统媒体传输控制（SMTC）：
/// 支持键盘多媒体键、Win11 锁屏与任务栏媒体浮层显示剧名、集数和上下集切换。
/// 通过标准 WinRT IInspectable 激活工厂第 6 槽安全调用 GetForWindow。
/// </summary>
public sealed class SmtcBridge : IDisposable
{
    private static readonly Guid IidSmtcInterop = new("ddb0472d-c911-4a1f-86d9-dc3d71a95f5a");
    private static readonly Guid IidSmtc = new("99fa3ff4-1742-42a6-902e-087d41f965ec");

    private SystemMediaTransportControls? _smtc;

    public event Action? PlayRequested;
    public event Action? PauseRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;

    public unsafe void Initialize(IntPtr hwnd)
    {
        try
        {
            using var factory = ActivationFactory.Get("Windows.Media.SystemMediaTransportControls", IidSmtcInterop);
            var thisPtr = factory.ThisPtr;
            var vtable = *(IntPtr**)thisPtr;
            var getForWindow = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)vtable[6];

            var riid = IidSmtc;
            IntPtr smtcPtr = IntPtr.Zero;
            var hr = getForWindow(thisPtr, hwnd, &riid, &smtcPtr);
            if (hr != 0 || smtcPtr == IntPtr.Zero)
            {
                Debug.WriteLine($"[smtc] GetForWindow failed HR=0x{hr:X}");
                return;
            }

            _smtc = MarshalInterface<SystemMediaTransportControls>.FromAbi(smtcPtr);
            Marshal.Release(smtcPtr);

            _smtc.IsEnabled = true;
            _smtc.IsPlayEnabled = true;
            _smtc.IsPauseEnabled = true;
            _smtc.IsNextEnabled = true;
            _smtc.IsPreviousEnabled = true;
            _smtc.ButtonPressed += OnButtonPressed;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[smtc] init skipped: {ex.Message}");
        }
    }

    public void UpdateState(bool playing)
    {
        if (_smtc is null) return;
        _smtc.PlaybackStatus = playing ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;
    }

    public void UpdateMetadata(string title, string subtitle, string? coverUri = null)
    {
        if (_smtc is null) return;
        try
        {
            var updater = _smtc.DisplayUpdater;
            updater.Type = MediaPlaybackType.Video;
            updater.VideoProperties.Title = title;
            updater.VideoProperties.Subtitle = subtitle;
            if (!string.IsNullOrWhiteSpace(coverUri) && Uri.TryCreate(coverUri, UriKind.Absolute, out var uri))
            {
                updater.Thumbnail = RandomAccessStreamReference.CreateFromUri(uri);
            }
            updater.Update();
        }
        catch
        {
        }
    }

    private void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        switch (args.Button)
        {
            case SystemMediaTransportControlsButton.Play: PlayRequested?.Invoke(); break;
            case SystemMediaTransportControlsButton.Pause: PauseRequested?.Invoke(); break;
            case SystemMediaTransportControlsButton.Next: NextRequested?.Invoke(); break;
            case SystemMediaTransportControlsButton.Previous: PreviousRequested?.Invoke(); break;
        }
    }

    public void Dispose()
    {
        if (_smtc is not null)
        {
            _smtc.ButtonPressed -= OnButtonPressed;
            _smtc.IsEnabled = false;
            _smtc = null;
        }
    }
}

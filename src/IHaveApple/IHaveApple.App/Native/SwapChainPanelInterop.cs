using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;
using WinRT;

namespace IHaveApple.Native;

[StructLayout(LayoutKind.Sequential)]
internal struct DxgiMatrix3x2F
{
    public float M11;
    public float M12;
    public float M21;
    public float M22;
    public float M31;
    public float M32;
}

/// <summary>
/// WinUI 3 SwapChainPanel 与 IDXGISwapChain2 原生互操作（零 [ComImport]，100% 兼容 IL Trimming / NativeAOT）：
/// - ISwapChainPanelNative::SetSwapChain（IUnknown + 3 = slot 3）
/// - IDXGISwapChain2::SetMatrixTransform（经 Windows SDK dxgi1_3.h 核验 = slot 34），用于抵消高 DPI 笔记本的二次缩放
/// </summary>
internal static class SwapChainPanelExtensions
{
    private static readonly Guid IidSwapChainPanelNative = new("63aad0b8-7c24-40ff-85a8-640d944cc325");
    private static readonly Guid IidDxgiSwapChain2 = new("a8be2ac4-199f-4946-b331-79599fb98de7");

    public static unsafe int AttachSwapChain(this SwapChainPanel panel, IntPtr swapChainPtr)
    {
        var objRef = ((IWinRTObject)panel).NativeObject;
        var rawPtr = objRef.ThisPtr;
        var iid = IidSwapChainPanelNative;

        var qiHr = Marshal.QueryInterface(rawPtr, in iid, out var nativePtr);
        if (qiHr != 0 || nativePtr == IntPtr.Zero)
            return qiHr;

        try
        {
            var vtable = *(IntPtr**)nativePtr;
            var setSwapChain = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtable[3];
            return setSwapChain(nativePtr, swapChainPtr);
        }
        finally
        {
            Marshal.Release(nativePtr);
        }
    }

    /// <summary>
    /// 设置 DXGI Composition SwapChain 的反向 DPI 缩放矩阵（1 / CompositionScale），
    /// 确保在 125% / 150% / 175% / 200% 高 DPI 笔记本上以 1:1 物理像素铺满窗口，不发生二次放大与裁切。
    /// </summary>
    public static unsafe int SetSwapChainInverseScale(IntPtr swapChainPtr, double scaleX, double scaleY)
    {
        if (swapChainPtr == IntPtr.Zero) return -1;

        var iid = IidDxgiSwapChain2;
        var qiHr = Marshal.QueryInterface(swapChainPtr, in iid, out var sc2Ptr);
        if (qiHr != 0 || sc2Ptr == IntPtr.Zero)
            return qiHr;

        try
        {
            var matrix = new DxgiMatrix3x2F
            {
                M11 = (float)(1.0 / Math.Max(0.5, scaleX)),
                M22 = (float)(1.0 / Math.Max(0.5, scaleY))
            };
            var vtable = *(IntPtr**)sc2Ptr;
            var setMatrixTransform = (delegate* unmanaged[Stdcall]<IntPtr, DxgiMatrix3x2F*, int>)vtable[34];
            return setMatrixTransform(sc2Ptr, &matrix);
        }
        finally
        {
            Marshal.Release(sc2Ptr);
        }
    }
}

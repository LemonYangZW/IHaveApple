using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;
using WinRT;

namespace IHaveApple.Native;

/// <summary>
/// WinUI 3 Microsoft.UI.Xaml.Controls.SwapChainPanel 原生绑定（ISwapChainPanelNative）。
/// 采用零 [ComImport] 的直接 QueryInterface + vtable[3] 调用，100% 兼容 .NET 9 IL Trimming 与 NativeAOT。
/// </summary>
internal static class SwapChainPanelExtensions
{
    private static readonly Guid IidSwapChainPanelNative = new("63aad0b8-7c24-40ff-85a8-640d944cc325");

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
            // ISwapChainPanelNative 继承自 IUnknown（0:QI, 1:AddRef, 2:Release, 3:SetSwapChain）
            var vtable = *(IntPtr**)nativePtr;
            var setSwapChain = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtable[3];
            return setSwapChain(nativePtr, swapChainPtr);
        }
        finally
        {
            Marshal.Release(nativePtr);
        }
    }
}

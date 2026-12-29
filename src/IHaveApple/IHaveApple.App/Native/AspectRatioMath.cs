namespace IHaveApple.Native;

public readonly record struct IntRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

/// <summary>
/// WM_SIZING 等比缩放矩形修正（纯数学逻辑，与 Win32 句柄解耦以便单元测试）。
/// </summary>
public static class AspectRatioMath
{
    public const int WmszLeft = 1;
    public const int WmszRight = 2;
    public const int WmszTop = 3;
    public const int WmszTopLeft = 4;
    public const int WmszTopRight = 5;
    public const int WmszBottom = 6;
    public const int WmszBottomLeft = 7;
    public const int WmszBottomRight = 8;

    public static IntRect FitAspect(int edge, IntRect rect, double aspect, int minHeight, int maxHeight)
    {
        if (aspect <= 0.05) aspect = 9.0 / 16.0;
        var w = (double)Math.Max(1, rect.Width);
        var h = (double)Math.Max(1, rect.Height);

        if (edge is WmszLeft or WmszRight)
        {
            h = w / aspect;
        }
        else if (edge is WmszTop or WmszBottom)
        {
            w = h * aspect;
        }
        else if (w / h > aspect)
        {
            h = w / aspect;
        }

        var clampedH = (int)Math.Round(Math.Clamp(h, Math.Max(100, minHeight), Math.Max(minHeight, maxHeight)));
        var clampedW = (int)Math.Round(clampedH * aspect);

        var left = rect.Left;
        var top = rect.Top;
        var right = rect.Right;
        var bottom = rect.Bottom;

        if (edge is WmszLeft or WmszTopLeft or WmszBottomLeft)
            left = right - clampedW;
        else
            right = left + clampedW;

        if (edge is WmszTop or WmszTopLeft or WmszTopRight)
            top = bottom - clampedH;
        else
            bottom = top + clampedH;

        return new IntRect(left, top, right, bottom);
    }

    public static (int MinWidth, int MinHeight) ComputeMinLogicalSize(double aspect)
    {
        if (aspect <= 0.05) aspect = 9.0 / 16.0;
        var minW = aspect >= 1.0 ? 340 : 260;
        var minH = (int)Math.Round(minW / aspect);
        return (minW, minH);
    }

    /// <summary>
    /// 目标屏上的实际最小窗口尺寸（物理像素）。固定 DIP 底线会随系统缩放放大，在高缩放笔记本上会顶到工作区高度
    /// （1080p 200%：924 / 984px），窗口几乎拖不动；因此最小高度不超过工作区 60%，
    /// 但保留 200 DIP 宽的可用底线，且该底线最多占工作区 85%，始终留出缩放余量。
    /// </summary>
    public static (int MinWidth, int MinHeight) ComputeMinPixelSize(double aspect, double dpiScale, int workHeight)
    {
        if (aspect <= 0.05) aspect = 9.0 / 16.0;
        var scale = Math.Max(0.75, dpiScale);
        var (_, logicalH) = ComputeMinLogicalSize(aspect);
        var usableFloor = Math.Min(200 / aspect * scale, workHeight * 0.85);
        var screenLimit = Math.Max(workHeight * 0.6, usableFloor);
        var minH = (int)Math.Round(Math.Min(logicalH * scale, screenLimit));
        // 宽度向下取整：不能比 FitAspect 按高度算出的宽度更大，否则系统会二次钳位破坏比例
        return ((int)Math.Floor(minH * aspect), minH);
    }
}

using System;

namespace PowerLessToy.NotifyPosition.Core;

public readonly record struct DipRect(double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;
}

public static class LayoutMath
{
    /// <summary>
    /// Converts a physical pixel rectangle from Win32 GetMonitorInfo into WPF logical DIPs (96 DPI baseline).
    /// </summary>
    public static DipRect ConvertPhysicalRectToDips(int left, int top, int right, int bottom, uint dpiX, uint dpiY)
    {
        double safeDpiX = dpiX > 0 ? dpiX : 96.0;
        double safeDpiY = dpiY > 0 ? dpiY : 96.0;

        double dipLeft = left * 96.0 / safeDpiX;
        double dipTop = top * 96.0 / safeDpiY;
        double dipWidth = (right - left) * 96.0 / safeDpiX;
        double dipHeight = (bottom - top) * 96.0 / safeDpiY;

        return new DipRect(dipLeft, dipTop, dipWidth, dipHeight);
    }

    /// <summary>
    /// Applies burst aggregation formatting while preserving the original notification title in Body.
    /// </summary>
    public static void ApplyAggregation(NotificationModel notification, int recentCount)
    {
        if (notification == null) return;

        string originalTitle = notification.Title;
        notification.Title = $"{notification.AppName} ({recentCount} 件の新着通知)";
        notification.Body = $"短時間に多数の通知を受信しました。\n最新: {originalTitle}";
    }
}

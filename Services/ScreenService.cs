using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using QuickNote.Models;

namespace QuickNote.Services;

/// <summary>
/// 多显示器屏幕检测与窗口几何校正。
/// 锁屏、远程桌面、Windows 更新、分辨率/DPI 缩放变化或显示器增减后，
/// 持久化的窗口坐标可能落到所有屏幕之外，尺寸也可能膨胀到离谱大小
/// （DPI 突变时 WPF 重算 DIP 尺寸并被误持久化）。启动/显示窗口时统一校正。
/// </summary>
public static class ScreenService
{
    /// <summary>校正后窗口四周保留的边距（物理像素）。</summary>
    private const double ScreenMargin = 10;

    /// <summary>
    /// 锁屏/远程桌面切换、显示设置变化时，WPF 会因 DPI 重算触发虚假的
    /// LocationChanged/SizeChanged，把异常几何写进持久化。事件发生后短暂冻结
    /// 几何同步，避免脏数据落盘。
    /// </summary>
    private static DateTime _geometryFreezeUntil = DateTime.MinValue;

    /// <summary>当前是否允许把窗口几何同步到数据模型（冻结期内为 false）。</summary>
    public static bool CanPersistGeometry => DateTime.UtcNow >= _geometryFreezeUntil;

    /// <summary>系统会话/显示环境变化时调用，短暂冻结窗口几何持久化。</summary>
    public static void NotifyDisplayEnvironmentChanging()
        => _geometryFreezeUntil = DateTime.UtcNow.AddSeconds(5);

    /// <summary>
    /// 校正窗口到合适的大小和位置：尺寸超过最大单屏工作区（扣除边距）视为异常，
    /// 直接重置为固定默认尺寸；位置完整夹进与窗口交叠最多的显示器工作区
    /// （完全在屏幕外则退回主屏）。每次启动/显示窗口时调用。
    /// </summary>
    public static void EnsureSaneBounds(Window window)
    {
        var monitors = EnumerateMonitorRects();
        if (monitors.Count == 0) return;
        double scale = GetTransformToDevice(window);

        // 尺寸上限：所有显示器中最大的工作区（物理像素换算回 DIP）；
        // 任一维度达到或超限即重置为默认尺寸（含旧版贴屏收缩留下的贴屏值）
        double maxWidth = monitors.Max(m => m.Work.Width) / scale - 2 * ScreenMargin;
        double maxHeight = monitors.Max(m => m.Work.Height) / scale - 2 * ScreenMargin;
        if (window.Width >= maxWidth || window.Height >= maxHeight)
        {
            window.Width = Note.DefaultWindowWidth;
            window.Height = Note.DefaultWindowHeight;
        }

        // 目标显示器：与窗口交叠面积最大者；完全无交叠时退回主屏
        var rect = GetWindowRect(window);
        var target = monitors
            .OrderByDescending(m => OverlapArea(rect, m.Rect))
            .ThenByDescending(m => m.IsPrimary)
            .First();

        double left = Math.Clamp(rect.Left,
            target.Work.Left + ScreenMargin,
            Math.Max(target.Work.Left + ScreenMargin, target.Work.Right - rect.Width - ScreenMargin));
        double top = Math.Clamp(rect.Top,
            target.Work.Top + ScreenMargin,
            Math.Max(target.Work.Top + ScreenMargin, target.Work.Bottom - rect.Height - ScreenMargin));

        // 显示器坐标是物理像素，写回窗口属性需换算回 DIP
        window.Left = left / scale;
        window.Top = top / scale;
    }

    private static double OverlapArea(Rect a, Rect b)
    {
        var overlap = Rect.Intersect(a, b);
        return overlap.IsEmpty ? 0 : overlap.Width * overlap.Height;
    }

    /// <summary>窗口矩形（物理像素）：WPF 窗口坐标是 DIP，按窗口 DPI 缩放换算。</summary>
    private static Rect GetWindowRect(Window window)
    {
        double scale = GetTransformToDevice(window);
        return new Rect(window.Left * scale, window.Top * scale,
            window.Width * scale, window.Height * scale);
    }

    private static double GetTransformToDevice(Window window)
    {
        var source = PresentationSource.FromVisual(window);
        return source?.CompositionTarget is CompositionTarget target
            ? target.TransformToDevice.M11
            : 1.0;
    }

    /// <summary>枚举所有显示器的显示区域与工作区（均为物理像素，与 GetWindowRect 同坐标系）。</summary>
    private static List<MonitorBounds> EnumerateMonitorRects()
    {
        var result = new List<MonitorBounds>();

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            (IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data) =>
            {
                var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMonitor, ref info))
                {
                    result.Add(new MonitorBounds(
                        ToRect(info.rcMonitor),
                        ToRect(info.rcWork),
                        (info.dwFlags & MONITORINFOF_PRIMARY) != 0));
                }
                return true;
            }, IntPtr.Zero);

        return result;
    }

    private static Rect ToRect(RECT r)
        => new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    private readonly record struct MonitorBounds(Rect Rect, Rect Work, bool IsPrimary);

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lpRect, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    private const int MONITORINFOF_PRIMARY = 0x1;
}
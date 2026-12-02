using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;

namespace HYWDebugAssistant.FrameworkUi.Views;

/// <summary>
/// **教程窗的窗口区域**：只保留"本应用窗口"那几块矩形，再按需扣掉一个洞（仅 Windows）。
/// </summary>
/// <remarks>
/// <para>
/// 教程的"玻璃拦住鼠标、洞里能点到真实控件"只有两种跨窗口实现：逐像素 alpha（分层窗口）与窗口区域镂空。
/// 前者能不能放行鼠标取决于渲染后端走哪条路径，不是我们能保证的；区域镂空是平台语义：
/// <b>区域外的像素既不存在、也不接收输入</b>，与渲染后端无关。
/// </para>
/// <para>
/// 顺带解决"只覆盖应用自己的窗口"：区域由若干矩形**取并集**得到，
/// 于是玻璃只出现在那些窗口上，桌面与别的程序都不会被盖住——它们和教程无关。
/// </para>
/// <para>
/// <b>坐标系</b>：<c>SetWindowRgn</c> 收的是**窗口坐标**（无边框窗即客户区），单位是物理像素。
/// 调用方负责把 DIP 矩形换算成物理像素再交进来。
/// </para>
/// </remarks>
internal static class TutorialWindowRegion
{
    private const int RgnOr = 2;
    private const int RgnDiff = 4;

    /// <summary>区域设成"若干块矩形取并集，再减去一个洞"。</summary>
    /// <param name="window">目标窗口（尚未创建平台句柄时安全返回 false）。</param>
    /// <param name="covered">要保留的矩形（窗口坐标，物理像素）；空 = 整窗。</param>
    /// <param name="hole">要扣掉的洞（窗口坐标，物理像素）；<see langword="null"/> = 不扣。</param>
    /// <returns>是否真的设置了区域（非 Windows 或句柄缺失 ⇒ false）。</returns>
    /// <remarks>
    /// **失败不抛**：教程是可选装饰，区域设置不上就退化为"整块玻璃、不可交互"，
    /// 与"启动窗建不出来就继续启动"同一取向。
    /// </remarks>
    public static bool Apply(Window window, IReadOnlyList<PixelRect> covered, PixelRect? hole)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(covered);

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        // 起点是空区域（不是整窗）：只保留调用方点名的那些矩形。
        var region = CreateRectRgn(0, 0, 0, 0);
        if (region == IntPtr.Zero)
        {
            return false;
        }

        var owned = true;

        try
        {
            if (covered.Count == 0)
            {
                var width = Math.Max(1, (int)Math.Ceiling(window.ClientSize.Width));
                var height = Math.Max(1, (int)Math.Ceiling(window.ClientSize.Height));
                var full = CreateRectRgn(0, 0, width, height);
                if (full == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    if (CombineRgn(region, region, full, RgnOr) == 0)
                    {
                        return false;
                    }
                }
                finally
                {
                    _ = DeleteObject(full);
                }
            }
            else
            {
                foreach (var rect in covered)
                {
                    if (rect.Width <= 0 || rect.Height <= 0)
                    {
                        continue;
                    }

                    var piece = CreateRectRgn(rect.X, rect.Y, rect.X + rect.Width, rect.Y + rect.Height);
                    if (piece == IntPtr.Zero)
                    {
                        return false;
                    }

                    try
                    {
                        if (CombineRgn(region, region, piece, RgnOr) == 0)
                        {
                            return false;
                        }
                    }
                    finally
                    {
                        _ = DeleteObject(piece);
                    }
                }
            }

            if (hole is { } cut)
            {
                var piece = CreateRectRgn(cut.X, cut.Y, cut.X + cut.Width, cut.Y + cut.Height);
                if (piece == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    if (CombineRgn(region, region, piece, RgnDiff) == 0)
                    {
                        return false;
                    }
                }
                finally
                {
                    _ = DeleteObject(piece);
                }
            }

            // 成功时系统接管区域的所有权，不得再删除。
            var applied = SetWindowRgn(handle, region, redraw: true) != 0;
            if (applied)
            {
                owned = false;
            }

            return applied;
        }
        finally
        {
            if (owned && region != IntPtr.Zero)
            {
                _ = DeleteObject(region);
            }
        }
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int CombineRgn(IntPtr destination, IntPtr source1, IntPtr source2, int mode);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, [MarshalAs(UnmanagedType.Bool)] bool redraw);
}

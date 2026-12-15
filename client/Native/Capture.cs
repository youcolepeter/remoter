using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RemoterClient3.Native;

public sealed class CapturedScreen
{
    public int Width;
    public int Height;
    public byte[] Bgra = Array.Empty<byte>();
}

[StructLayout(LayoutKind.Sequential)]
public struct RECT
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BITMAPINFOHEADER
{
    public uint biSize;
    public int biWidth;
    public int biHeight;
    public ushort biPlanes;
    public ushort biBitCount;
    public uint biCompression;
    public uint biSizeImage;
    public int biXPelsPerMeter;
    public int biYPelsPerMeter;
    public uint biClrUsed;
    public uint biClrImportant;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BITMAPINFO
{
    public BITMAPINFOHEADER bmiHeader;
    public uint bmiColors;
}

/// <summary>被控端屏幕采集：GDI 抓虚拟桌面 → 等比缩放 → 脏矩形 → JPEG。</summary>
public static class Capture
{
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const uint SrcCopy = 0x00CC0020;
    private const uint DibRgbColors = 0;
    private const int BiRgb = 0;
    private const int Halftone = 4;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BITMAPINFO info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(
        IntPtr dest, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, uint rop);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(
        IntPtr dest, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, uint rop);

    public static (int left, int top, int width, int height) VirtualBounds() =>
        (GetSystemMetrics(SmXVirtualScreen),
            GetSystemMetrics(SmYVirtualScreen),
            GetSystemMetrics(SmCxVirtualScreen),
            GetSystemMetrics(SmCyVirtualScreen));

    public static (int width, int height) MonitorSize()
    {
        var (_, _, width, height) = VirtualBounds();
        return (width, height);
    }

    public static CapturedScreen? CaptureScaled(int maxWidth)
    {
        var (_, _, virtualWidth, virtualHeight) = VirtualBounds();
        if (virtualWidth <= 0 || virtualHeight <= 0)
        {
            return null;
        }
        var width = Math.Max(maxWidth, 640);
        width = Math.Min(width, virtualWidth);
        var height = Math.Max((int)((long)virtualHeight * width / virtualWidth), 2);
        return GrabScreen(width, height);
    }

    private static CapturedScreen? GrabScreen(int width, int height)
    {
        var (left, top, virtualWidth, virtualHeight) = VirtualBounds();
        var native = width == virtualWidth && height == virtualHeight;

        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return null;
        }
        var memoryDc = CreateCompatibleDC(screenDc);
        if (memoryDc == IntPtr.Zero)
        {
            ReleaseDC(IntPtr.Zero, screenDc);
            return null;
        }
        var info = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BiRgb,
            },
        };
        var bitmap = CreateDIBSection(screenDc, ref info, DibRgbColors, out var bits, IntPtr.Zero, 0);
        if (bitmap == IntPtr.Zero || bits == IntPtr.Zero)
        {
            DeleteDC(memoryDc);
            ReleaseDC(IntPtr.Zero, screenDc);
            return null;
        }
        try
        {
            var previous = SelectObject(memoryDc, bitmap);
            bool copied;
            if (native)
            {
                copied = BitBlt(memoryDc, 0, 0, width, height, screenDc, left, top, SrcCopy);
            }
            else
            {
                SetStretchBltMode(memoryDc, Halftone);
                copied = StretchBlt(
                    memoryDc, 0, 0, width, height,
                    screenDc, left, top, virtualWidth, virtualHeight, SrcCopy);
            }
            SelectObject(memoryDc, previous);
            if (!copied)
            {
                return null;
            }
            var pixels = new byte[width * height * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return new CapturedScreen { Width = width, Height = height, Bgra = pixels };
        }
        finally
        {
            DeleteObject(bitmap);
            DeleteDC(memoryDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>与上一帧对比，返回变化区域的包围盒；变化过大时返回整屏。</summary>
    public static (int x, int y, int width, int height)? DirtyRect(
        byte[] previous, byte[] current, int width, int height)
    {
        if (previous.Length != current.Length || previous.Length == 0)
        {
            return (0, 0, width, height);
        }
        var rowBytes = width * 4;
        var minX = width;
        var minY = height;
        var maxX = -1;
        var maxY = -1;
        long changed = 0;
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * rowBytes;
            var rowChanged = false;
            var x = 0;
            while (x < width)
            {
                var offset = rowStart + x * 4;
                var diff = Math.Abs(current[offset] - previous[offset])
                           + Math.Abs(current[offset + 1] - previous[offset + 1])
                           + Math.Abs(current[offset + 2] - previous[offset + 2]);
                if (diff > 12)
                {
                    if (!rowChanged)
                    {
                        minY = Math.Min(minY, y);
                        maxY = Math.Max(maxY, y);
                        rowChanged = true;
                    }
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                    changed++;
                    x += 2;
                    continue;
                }
                x++;
            }
        }
        if (maxX < 0 || maxY < 0)
        {
            return null;
        }
        if (changed * 100 > (long)width * height * 45)
        {
            return (0, 0, width, height);
        }
        var right = Math.Min(maxX + 1, width);
        var bottom = Math.Min(maxY + 1, height);
        if (right <= minX || bottom <= minY)
        {
            return null;
        }
        return (minX, minY, right - minX, bottom - minY);
    }

    /// <summary>把 BGRA 区域裁成 JPEG（用于直连视频通道）。</summary>
    public static byte[]? EncodeRegion(
        CapturedScreen screen, int x, int y, int width, int height, int quality)
    {
        x = Math.Min(x, Math.Max(0, screen.Width - 2));
        y = Math.Min(y, Math.Max(0, screen.Height - 2));
        width = Math.Max(1, Math.Min(width, screen.Width - x));
        height = Math.Max(1, Math.Min(height, screen.Height - y));
        var stride = width * 4;
        var region = new byte[stride * height];
        for (var row = 0; row < height; row++)
        {
            Buffer.BlockCopy(screen.Bgra, ((y + row) * screen.Width + x) * 4, region, row * stride, stride);
        }
        try
        {
            var source = BitmapSource.Create(
                width, height, 96, 96, PixelFormats.Bgra32, null, region, stride);
            var encoder = new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return stream.ToArray();
        }
        catch (Exception error)
        {
            Core.Util.Trace($"jpeg-encode-failed {error.Message}");
            return null;
        }
    }

    /// <summary>把本客户端所有窗口区域涂黑，避免同机联调时画面无限嵌套。</summary>
    public static int MaskClientWindows(CapturedScreen screen)
    {
        var handles = new List<IntPtr>();
        EnumWindows(
            (hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out var pid);
                if (IsSameClientProcess(pid))
                {
                    handles.Add(hwnd);
                }
                return true;
            },
            IntPtr.Zero);
        if (handles.Count == 0)
        {
            return 0;
        }
        var (originX, originY, virtualWidth, virtualHeight) = VirtualBounds();
        if (virtualWidth <= 0 || virtualHeight <= 0)
        {
            return 0;
        }
        var masked = 0;
        foreach (var hwnd in handles)
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
            {
                continue;
            }
            if (!GetWindowRect(hwnd, out var rect))
            {
                continue;
            }
            FillRect(screen, rect, originX, originY, virtualWidth, virtualHeight);
            masked++;
        }
        return masked;
    }

    private static readonly ConcurrentDictionary<uint, bool> ProcessCache = new();
    private static readonly uint SelfPid = (uint)Environment.ProcessId;
    private static readonly string SelfName = Process.GetCurrentProcess().ProcessName;

    private static bool IsSameClientProcess(uint pid)
    {
        if (pid == SelfPid)
        {
            return true;
        }
        return ProcessCache.GetOrAdd(
            pid,
            value =>
            {
                try
                {
                    return string.Equals(
                        Process.GetProcessById((int)value).ProcessName,
                        SelfName,
                        StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    return false;
                }
            });
    }

    private static void FillRect(
        CapturedScreen screen, RECT rect, int originX, int originY, int virtualWidth, int virtualHeight)
    {
        var scaleX = (float)screen.Width / virtualWidth;
        var scaleY = (float)screen.Height / virtualHeight;
        var x0 = (int)Math.Floor((rect.Left - originX) * scaleX);
        var y0 = (int)Math.Floor((rect.Top - originY) * scaleY);
        var x1 = (int)Math.Ceiling((rect.Right - originX) * scaleX);
        var y1 = (int)Math.Ceiling((rect.Bottom - originY) * scaleY);
        x0 = Math.Max(x0, 0);
        y0 = Math.Max(y0, 0);
        x1 = Math.Min(x1, screen.Width);
        y1 = Math.Min(y1, screen.Height);
        if (x1 <= x0 || y1 <= y0)
        {
            return;
        }
        for (var y = y0; y < y1; y++)
        {
            Array.Clear(screen.Bgra, (y * screen.Width + x0) * 4, (x1 - x0) * 4);
        }
    }
}

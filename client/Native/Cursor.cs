using System.Runtime.InteropServices;

namespace RemoterClient3.Native;

public sealed class CursorSnapshot
{
    public uint ShapeId;
    public int Width;
    public int Height;
    public short HotX;
    public short HotY;
    public byte[] Rgba = Array.Empty<byte>();
    public float X;
    public float Y;
    public bool Visible;
    public bool ChangedShape;
}

/// <summary>光标通道：读取系统光标图像、热点与位置。</summary>
public static class CursorReader
{
    private const int CursorShowing = 0x00000001;
    private const int DibRgbColors = 0;
    private const int BiRgb = 0;
    private const uint SmXVirtualScreen = 76;
    private const uint SmYVirtualScreen = 77;
    private const uint SmCxVirtualScreen = 78;
    private const uint SmCyVirtualScreen = 79;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public uint cbSize;
        public uint flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public int fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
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
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO info);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern int GetObjectW(IntPtr obj, int size, out BITMAP bitmap);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(
        IntPtr hdc, IntPtr bitmap, uint start, int lines, byte[] bits, ref BITMAPINFO info, uint usage);

    public static CursorSnapshot? Snapshot(uint lastShape)
    {
        var info = new CURSORINFO { cbSize = (uint)Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref info))
        {
            return null;
        }
        var (left, top, width, height) = Capture.VirtualBounds();
        var x = (float)(info.ptScreenPos.X - left) / Math.Max(1, width);
        var y = (float)(info.ptScreenPos.Y - top) / Math.Max(1, height);
        x = Math.Clamp(x, 0f, 1f);
        y = Math.Clamp(y, 0f, 1f);
        var visible = (info.flags & CursorShowing) != 0;
        var shapeId = (uint)info.hCursor.ToInt64();
        if (!visible || info.hCursor == IntPtr.Zero)
        {
            return new CursorSnapshot
            {
                ShapeId = shapeId, X = x, Y = y, Visible = false, ChangedShape = false,
            };
        }
        if (shapeId == lastShape)
        {
            return new CursorSnapshot
            {
                ShapeId = shapeId, X = x, Y = y, Visible = true, ChangedShape = false,
            };
        }
        if (!GetIconInfo(info.hCursor, out var icon))
        {
            return new CursorSnapshot
            {
                ShapeId = shapeId, X = x, Y = y, Visible = true, ChangedShape = false,
            };
        }
        try
        {
            var hotX = (short)icon.xHotspot;
            var hotY = (short)icon.yHotspot;
            if (icon.hbmColor == IntPtr.Zero)
            {
                return new CursorSnapshot
                {
                    ShapeId = shapeId, HotX = hotX, HotY = hotY, X = x, Y = y,
                    Visible = true, ChangedShape = true,
                };
            }
            if (GetObjectW(icon.hbmColor, Marshal.SizeOf<BITMAP>(), out var bitmap) == 0)
            {
                return new CursorSnapshot
                {
                    ShapeId = shapeId, HotX = hotX, HotY = hotY, X = x, Y = y,
                    Visible = true, ChangedShape = true,
                };
            }
            var bitmapWidth = Math.Clamp(bitmap.bmWidth, 0, 256);
            var bitmapHeight = Math.Clamp(bitmap.bmHeight, 0, 256);
            if (bitmapWidth == 0 || bitmapHeight == 0)
            {
                return new CursorSnapshot
                {
                    ShapeId = shapeId, HotX = hotX, HotY = hotY, X = x, Y = y,
                    Visible = true, ChangedShape = true,
                };
            }
            var dib = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = bitmapWidth,
                    biHeight = -bitmapHeight,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BiRgb,
                },
            };
            var dc = CreateCompatibleDC(IntPtr.Zero);
            if (dc == IntPtr.Zero)
            {
                return new CursorSnapshot
                {
                    ShapeId = shapeId, HotX = hotX, HotY = hotY, X = x, Y = y,
                    Visible = true, ChangedShape = true,
                };
            }
            var bgra = new byte[bitmapWidth * bitmapHeight * 4];
            int lines;
            try
            {
                lines = GetDIBits(dc, icon.hbmColor, 0u, bitmapHeight, bgra, ref dib, DibRgbColors);
            }
            finally
            {
                DeleteDC(dc);
            }
            if (lines == 0)
            {
                return new CursorSnapshot
                {
                    ShapeId = shapeId, HotX = hotX, HotY = hotY, X = x, Y = y,
                    Visible = true, ChangedShape = true,
                };
            }
            var hasAlpha = false;
            for (var index = 3; index < bgra.Length; index += 4)
            {
                if (bgra[index] != 0)
                {
                    hasAlpha = true;
                    break;
                }
            }
            if (!hasAlpha)
            {
                return new CursorSnapshot
                {
                    ShapeId = shapeId, HotX = hotX, HotY = hotY, X = x, Y = y,
                    Visible = true, ChangedShape = true,
                };
            }
            if (hotX < 0 || hotX >= bitmapWidth)
            {
                hotX = (short)Math.Clamp(hotX, 0, bitmapWidth - 1);
            }
            if (hotY < 0 || hotY >= bitmapHeight)
            {
                hotY = (short)Math.Clamp(hotY, 0, bitmapHeight - 1);
            }
            var rgba = new byte[bgra.Length];
            for (var index = 0; index < bgra.Length; index += 4)
            {
                rgba[index] = bgra[index + 2];
                rgba[index + 1] = bgra[index + 1];
                rgba[index + 2] = bgra[index];
                rgba[index + 3] = bgra[index + 3];
            }
            return new CursorSnapshot
            {
                ShapeId = shapeId,
                Width = bitmapWidth,
                Height = bitmapHeight,
                HotX = hotX,
                HotY = hotY,
                Rgba = rgba,
                X = x,
                Y = y,
                Visible = true,
                ChangedShape = true,
            };
        }
        finally
        {
            if (icon.hbmColor != IntPtr.Zero)
            {
                DeleteObject(icon.hbmColor);
            }
            if (icon.hbmMask != IntPtr.Zero)
            {
                DeleteObject(icon.hbmMask);
            }
        }
    }
}

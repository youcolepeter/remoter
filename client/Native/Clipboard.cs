using System.Runtime.InteropServices;

namespace RemoterClient3.Native;

/// <summary>剪贴板文本同步（按钮触发，避免后台频繁读写）。</summary>
public static unsafe class ClipboardSync
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint format, IntPtr data);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(IntPtr handle);

    private static bool OpenWithRetry()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                return true;
            }
            Thread.Sleep(15);
        }
        return false;
    }

    public static string? ReadText()
    {
        if (!OpenWithRetry())
        {
            return null;
        }
        try
        {
            var handle = GetClipboardData(CfUnicodeText);
            if (handle == IntPtr.Zero)
            {
                return null;
            }
            var pointer = (char*)GlobalLock(handle);
            if (pointer == null)
            {
                return null;
            }
            try
            {
                var length = 0;
                while (length < 4 * 1024 * 1024 && pointer[length] != '\0')
                {
                    length++;
                }
                var text = new string(pointer, 0, length);
                return text.Length == 0 ? null : text;
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static bool WriteText(string text)
    {
        var wide = text + "\0";
        var bytes = (UIntPtr)(wide.Length * 2);
        var global = GlobalAlloc(GmemMoveable, bytes);
        if (global == IntPtr.Zero)
        {
            return false;
        }
        var pointer = (char*)GlobalLock(global);
        if (pointer == null)
        {
            return false;
        }
        try
        {
            for (var index = 0; index < wide.Length; index++)
            {
                pointer[index] = wide[index];
            }
        }
        finally
        {
            GlobalUnlock(global);
        }
        if (!OpenWithRetry())
        {
            return false;
        }
        try
        {
            if (!EmptyClipboard())
            {
                return false;
            }
            return SetClipboardData(CfUnicodeText, global) != IntPtr.Zero;
        }
        finally
        {
            CloseClipboard();
        }
    }
}

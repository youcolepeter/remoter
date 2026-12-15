using System.Runtime.InteropServices;
using RemoterClient3.Core;

namespace RemoterClient3.Native;

/// <summary>被控端输入注入：SendInput + 虚拟桌面绝对坐标。</summary>
public static class Inject
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseMove = 0x0001;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint MouseMiddleDown = 0x0020;
    private const uint MouseMiddleUp = 0x0040;
    private const uint MouseXDown = 0x0080;
    private const uint MouseXUp = 0x0100;
    private const uint MouseWheel = 0x0800;
    private const uint MouseAbsolute = 0x8000;
    private const uint MouseVirtualDesk = 0x4000;

    private const uint KeyUp = 0x0002;
    private const uint KeyExtended = 0x0001;
    private const uint KeyUnicode = 0x0004;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION union;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);

    private static readonly object KeyLock = new();
    private static readonly HashSet<(ushort vk, ushort scan, bool extended)> Pressed = new();
    private static int _failureLogged;

    public static void Apply(InputEvent input)
    {
        switch (input.Kind)
        {
            case 1:
                AbsoluteMove(input.X, input.Y);
                break;
            case 2:
                AbsoluteMove(input.X, input.Y);
                MouseButton(input.Button, input.Down);
                break;
            case 3:
                SendMouse(0, 0, unchecked((uint)input.Delta), MouseWheel);
                break;
            case 4:
                Key(
                    input.Vk,
                    input.Scan,
                    (input.Flags & InputEvent.FlagExtended) != 0,
                    (input.Flags & InputEvent.FlagDown) != 0);
                break;
            case 5:
                WriteText(input.Text);
                break;
        }
    }

    /// <summary>会话结束时释放所有按下的键，避免对端出现“卡键”。</summary>
    public static void ReleaseAll()
    {
        List<(ushort vk, ushort scan, bool extended)> keys;
        lock (KeyLock)
        {
            keys = new List<(ushort, ushort, bool)>(Pressed);
            Pressed.Clear();
        }
        foreach (var key in keys)
        {
            var flags = KeyUp | (key.extended ? KeyExtended : 0u);
            SendKey(key.vk, key.scan, flags);
        }
    }

    private static void AbsoluteMove(float x, float y)
    {
        // 桌面上没有前台窗口时（最后一个窗口被最小化/关闭），SendInput 的移动会被系统丢弃；
        // SetCursorPos 不依赖前台窗口，优先使用。
        var left = GetSystemMetrics(SmXVirtualScreen);
        var top = GetSystemMetrics(SmYVirtualScreen);
        var width = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var height = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));
        var px = left + (int)Math.Round(Math.Clamp(x, 0f, 1f) * width);
        var py = top + (int)Math.Round(Math.Clamp(y, 0f, 1f) * height);
        if (SetCursorPos(px, py))
        {
            return;
        }
        var dx = (int)Math.Round(Math.Clamp(x, 0f, 1f) * 65535.0);
        var dy = (int)Math.Round(Math.Clamp(y, 0f, 1f) * 65535.0);
        SendMouse(dx, dy, 0, MouseMove | MouseAbsolute | MouseVirtualDesk);
    }

    private static void MouseButton(byte button, bool down)
    {
        uint flag;
        uint data = 0;
        switch (button)
        {
            case 0:
                flag = down ? MouseLeftDown : MouseLeftUp;
                break;
            case 1:
                flag = down ? MouseRightDown : MouseRightUp;
                break;
            case 2:
                flag = down ? MouseMiddleDown : MouseMiddleUp;
                break;
            case 3:
                flag = down ? MouseXDown : MouseXUp;
                data = 1;
                break;
            case 4:
                flag = down ? MouseXDown : MouseXUp;
                data = 2;
                break;
            default:
                return;
        }
        SendMouse(0, 0, data, flag);
    }

    private static void SendMouse(int dx, int dy, uint data, uint flags)
    {
        var input = new INPUT
        {
            type = InputMouse,
            union = new INPUTUNION
            {
                mi = new MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    mouseData = data,
                    dwFlags = flags,
                },
            },
        };
        SendInputRetry(new[] { input });
    }

    private static void SendInputRetry(INPUT[] inputs)
    {
        var size = Marshal.SizeOf<INPUT>();
        if (SendInput((uint)inputs.Length, inputs, size) > 0)
        {
            return;
        }
        if (GetForegroundWindow() == IntPtr.Zero)
        {
            var shell = GetShellWindow();
            if (shell != IntPtr.Zero)
            {
                SetForegroundWindow(shell);
            }
        }
        Thread.Sleep(5);
        if (SendInput((uint)inputs.Length, inputs, size) == 0)
        {
            if (Interlocked.Increment(ref _failureLogged) <= 5)
            {
                Util.Trace("sendinput-rejected");
            }
        }
    }

    private static void Key(ushort vk, ushort scan, bool extended, bool down)
    {
        var flags = extended ? KeyExtended : 0u;
        lock (KeyLock)
        {
            if (down)
            {
                Pressed.Add((vk, scan, extended));
            }
            else
            {
                flags |= KeyUp;
                Pressed.Remove((vk, scan, extended));
            }
        }
        SendKey(vk, scan, flags);
    }

    private static void SendKey(ushort vk, ushort scan, uint flags)
    {
        var input = new INPUT
        {
            type = InputKeyboard,
            union = new INPUTUNION
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = scan,
                    dwFlags = flags,
                },
            },
        };
        SendInputRetry(new[] { input });
    }

    private static void WriteText(string text)
    {
        foreach (var unit in text)
        {
            SendKey(0, unit, KeyUnicode);
            SendKey(0, unit, KeyUnicode | KeyUp);
        }
    }
}

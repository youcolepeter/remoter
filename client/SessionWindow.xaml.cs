using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RemoterClient3.Core;

namespace RemoterClient3;

public partial class SessionWindow : Window
{
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpFrameChanged = 0x0020;
    private const uint MonitorDefaultToNearest = 2;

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
        public uint dwFlags;
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(
        IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint code, uint type);

    private readonly Engine _engine;
    private readonly SessionView _session;
    private readonly DispatcherTimer _timer;
    private readonly Image _frameImage;
    private readonly Image _cursorImage;
    private readonly Stopwatch _moveClock = Stopwatch.StartNew();
    private bool _barVisible;

    private WriteableBitmap? _frameBitmap;
    private byte[] _pixels = Array.Empty<byte>();
    private int _frameWidth;
    private int _frameHeight;
    private long _lastFrameSeq = -1;

    private WriteableBitmap? _cursorBitmap;
    private CursorShapeImage? _cursorShape;
    private Rect _videoRect = Rect.Empty;

    private (float x, float y)? _pendingMove;
    private bool _suppressClose;
    private bool _fullscreen;
    private Rect _restoreRect;

    private static readonly HashSet<ushort> ExtendedKeys = new()
    {
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28,
        0x2D, 0x2E, 0x5D, 0x6F, 0x90, 0xA3, 0xA5,
    };

    public SessionWindow(Engine engine, SessionView session)
    {
        _engine = engine;
        _session = session;
        InitializeComponent();

        _frameImage = new Image
        {
            Stretch = Stretch.Fill,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        RenderOptions.SetBitmapScalingMode(_frameImage, BitmapScalingMode.HighQuality);
        VideoCanvas.Children.Add(_frameImage);

        _cursorImage = new Image
        {
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        VideoCanvas.Children.Add(_cursorImage);

        VideoCanvas.MouseMove += OnVideoMouseMove;
        VideoCanvas.MouseDown += OnVideoMouseDown;
        VideoCanvas.MouseUp += OnVideoMouseUp;
        VideoCanvas.MouseWheel += OnVideoMouseWheel;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
        TextInput += OnTextInput;
        SizeChanged += (_, _) => UpdateLayoutRect();
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Width = Math.Min(Width, Math.Max(480, area.Width - 40));
            Height = Math.Min(Height, Math.Max(320, area.Height - 40));
            Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
            Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
            Activate();
            Focus();
            Keyboard.Focus(this);
            UpdateLayoutRect();
            _restoreRect = new Rect(Left, Top, ActualWidth, ActualHeight);
            var dpi = VisualTreeHelper.GetDpi(this);
            Util.Trace(
                $"session-window rect={Left:0},{Top:0},{ActualWidth:0}x{ActualHeight:0} dpi={dpi.DpiScaleX:0.##}");
        };
        TopBar.MouseLeftButtonDown += (_, args) =>
        {
            if (FindAncestor<Button>(args.OriginalSource as DependencyObject) != null)
            {
                return;
            }
            if (args.ClickCount == 2)
            {
                ToggleFullscreen();
                return;
            }
            if (_fullscreen)
            {
                return;
            }
            try
            {
                DragMove();
            }
            catch
            {
                // 拖动过程中的异常忽略
            }
        };
        Closing += OnClosing;

        lock (_session.Sync)
        {
            PeerText.Text = string.IsNullOrEmpty(_session.PeerName)
                ? "远程会话"
                : $"正在控制 {_session.PeerName}";
        }
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T typed)
            {
                return typed;
            }
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    public void RefreshOverlay()
    {
        float fps;
        int rtt;
        int kbps;
        bool connected;
        string peer;
        lock (_session.Sync)
        {
            fps = _session.Fps;
            rtt = _session.Rtt;
            kbps = _session.Kbps;
            connected = _session.Connected;
            peer = _session.PeerName;
        }
        PeerText.Text = string.IsNullOrEmpty(peer) ? "远程会话" : $"正在控制 {peer}";
        StatsText.Text = connected
            ? $"{fps:0.0} fps · {rtt} ms · {kbps} kbps"
            : "连接已断开";
        HintText.Text = connected ? "" : "连接已断开，正在结束会话…";
        HintText.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
    }

    public void CloseSilently()
    {
        _suppressClose = true;
        _timer.Stop();
        Close();
    }

    private void Tick()
    {
        UpdateFrame();
        UpdateCursor();
        RefreshOverlay();
        FlushMove();
    }

    private void ToolbarToggleButton_Click(object sender, RoutedEventArgs e) =>
        SetTopBarVisible(!_barVisible);

    private void SetTopBarVisible(bool show)
    {
        if (show == _barVisible)
        {
            return;
        }
        _barVisible = show;
        Util.Trace($"topbar visible={show}");
        TopBar.IsHitTestVisible = show;
        TopBar.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(show ? 1.0 : 0.0, TimeSpan.FromMilliseconds(120)));
    }

    private void UpdateFrame()
    {
        byte[]? buffer = null;
        var width = 0;
        var height = 0;
        var changed = false;
        lock (_session.Sync)
        {
            if (_session.Frame != null && _session.FrameSeq != _lastFrameSeq)
            {
                width = _session.Frame.Width;
                height = _session.Frame.Height;
                buffer = new byte[width * height * 4];
                Buffer.BlockCopy(_session.Frame.Bgra, 0, buffer, 0, buffer.Length);
                _lastFrameSeq = _session.FrameSeq;
                changed = true;
            }
        }
        if (!changed || buffer == null || width <= 0 || height <= 0)
        {
            return;
        }
        if (_frameBitmap == null || _frameWidth != width || _frameHeight != height)
        {
            _frameWidth = width;
            _frameHeight = height;
            _frameBitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            _frameImage.Source = _frameBitmap;
            _frameImage.Visibility = Visibility.Visible;
            _pixels = new byte[width * height * 4];
            UpdateLayoutRect();
        }
        Buffer.BlockCopy(buffer, 0, _pixels, 0, _pixels.Length);
        _frameBitmap.WritePixels(new Int32Rect(0, 0, width, height), _pixels, width * 4, 0);
    }

    private void UpdateLayoutRect()
    {
        var availableWidth = VideoCanvas.ActualWidth;
        var availableHeight = VideoCanvas.ActualHeight;
        if (_frameWidth <= 0 || _frameHeight <= 0 || availableWidth <= 0 || availableHeight <= 0)
        {
            return;
        }
        var scale = Math.Min(availableWidth / _frameWidth, availableHeight / _frameHeight);
        var width = _frameWidth * scale;
        var height = _frameHeight * scale;
        _videoRect = new Rect(
            (availableWidth - width) / 2,
            (availableHeight - height) / 2,
            width,
            height);
        _frameImage.Width = width;
        _frameImage.Height = height;
        Canvas.SetLeft(_frameImage, _videoRect.X);
        Canvas.SetTop(_frameImage, _videoRect.Y);
    }

    private void UpdateCursor()
    {
        CursorShapeImage? shape;
        float x;
        float y;
        bool visible;
        lock (_session.Sync)
        {
            shape = _session.Cursor.Image;
            x = _session.Cursor.X;
            y = _session.Cursor.Y;
            visible = _session.Cursor.Visible;
        }
        if (!visible || shape == null || shape.Width <= 0 || shape.Height <= 0 || _videoRect.IsEmpty)
        {
            _cursorImage.Visibility = Visibility.Collapsed;
            return;
        }
        if (_cursorShape != shape || _cursorBitmap == null)
        {
            _cursorShape = shape;
            var bgra = new byte[shape.Width * shape.Height * 4];
            for (var index = 0; index < bgra.Length; index += 4)
            {
                bgra[index] = shape.Rgba[index + 2];
                bgra[index + 1] = shape.Rgba[index + 1];
                bgra[index + 2] = shape.Rgba[index];
                bgra[index + 3] = shape.Rgba[index + 3];
            }
            _cursorBitmap = new WriteableBitmap(
                shape.Width, shape.Height, 96, 96, PixelFormats.Bgra32, null);
            _cursorBitmap.WritePixels(
                new Int32Rect(0, 0, shape.Width, shape.Height), bgra, shape.Width * 4, 0);
            _cursorImage.Source = _cursorBitmap;
        }
        var scale = _videoRect.Width / Math.Max(1, _frameWidth);
        _cursorImage.Width = shape.Width * scale;
        _cursorImage.Height = shape.Height * scale;
        Canvas.SetLeft(
            _cursorImage,
            _videoRect.X + x * _videoRect.Width - shape.HotX * scale);
        Canvas.SetTop(
            _cursorImage,
            _videoRect.Y + y * _videoRect.Height - shape.HotY * scale);
        _cursorImage.Visibility = Visibility.Visible;
    }

    private bool CanControl()
    {
        lock (_session.Sync)
        {
            return _session.Connected && _session.InputEnabled && _session.Role == SessionRole.Controller;
        }
    }

    private static float NormalizeX(Rect rect, Point point) =>
        (float)Math.Clamp((point.X - rect.X) / Math.Max(1, rect.Width), 0, 1);

    private static float NormalizeY(Rect rect, Point point) =>
        (float)Math.Clamp((point.Y - rect.Y) / Math.Max(1, rect.Height), 0, 1);

    private void OnVideoMouseMove(object sender, MouseEventArgs e)
    {
        if (!CanControl() || _videoRect.IsEmpty)
        {
            return;
        }
        var point = e.GetPosition(VideoCanvas);
        if (!_videoRect.Contains(point))
        {
            return;
        }
        _pendingMove = (NormalizeX(_videoRect, point), NormalizeY(_videoRect, point));
        if (_moveClock.ElapsedMilliseconds >= 4)
        {
            FlushMove();
        }
    }

    private void FlushMove()
    {
        var pending = _pendingMove;
        if (pending == null)
        {
            return;
        }
        _pendingMove = null;
        if (!CanControl())
        {
            return;
        }
        _engine.SendInput(InputEvent.Move(pending.Value.x, pending.Value.y));
        _moveClock.Restart();
    }

    private void OnVideoMouseDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        if (!CanControl() || _videoRect.IsEmpty)
        {
            return;
        }
        var point = e.GetPosition(VideoCanvas);
        if (!_videoRect.Contains(point))
        {
            return;
        }
        var button = e.ChangedButton switch
        {
            MouseButton.Left => (byte)0,
            MouseButton.Right => (byte)1,
            MouseButton.Middle => (byte)2,
            MouseButton.XButton1 => (byte)3,
            MouseButton.XButton2 => (byte)4,
            _ => (byte)255,
        };
        if (button == 255)
        {
            return;
        }
        _engine.SendInput(
            InputEvent.ButtonEvent(button, true, NormalizeX(_videoRect, point), NormalizeY(_videoRect, point)));
        VideoCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void OnVideoMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (VideoCanvas.IsMouseCaptured)
        {
            VideoCanvas.ReleaseMouseCapture();
        }
        if (!CanControl())
        {
            return;
        }
        var button = e.ChangedButton switch
        {
            MouseButton.Left => (byte)0,
            MouseButton.Right => (byte)1,
            MouseButton.Middle => (byte)2,
            MouseButton.XButton1 => (byte)3,
            MouseButton.XButton2 => (byte)4,
            _ => (byte)255,
        };
        if (button == 255)
        {
            return;
        }
        var point = e.GetPosition(VideoCanvas);
        _engine.SendInput(
            InputEvent.ButtonEvent(button, false, NormalizeX(_videoRect, point), NormalizeY(_videoRect, point)));
        e.Handled = true;
    }

    private void OnVideoMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!CanControl())
        {
            return;
        }
        _engine.SendInput(InputEvent.Wheel(e.Delta));
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        if (key == Key.Q && ctrl && alt)
        {
            _engine.Enqueue(new EndSessionCommand());
            e.Handled = true;
            return;
        }
        if (key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }
        if (key == Key.Escape && _fullscreen)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }
        if (key == Key.F4 && alt)
        {
            return;
        }
        if (!CanControl())
        {
            return;
        }
        var vk = (ushort)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0)
        {
            return;
        }
        var scan = (ushort)MapVirtualKeyW(vk, 0);
        var extended = ExtendedKeys.Contains(vk);
        var flags = (byte)(InputEvent.FlagDown | (extended ? InputEvent.FlagExtended : 0));
        _engine.SendInput(InputEvent.Key(vk, scan, flags));
        e.Handled = true;
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.F11 || (key == Key.Escape && _fullscreen))
        {
            e.Handled = true;
            return;
        }
        if (!CanControl())
        {
            return;
        }
        var vk = (ushort)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0)
        {
            return;
        }
        var scan = (ushort)MapVirtualKeyW(vk, 0);
        var extended = ExtendedKeys.Contains(vk);
        var flags = (byte)(extended ? InputEvent.FlagExtended : 0);
        _engine.SendInput(InputEvent.Key(vk, scan, flags));
        e.Handled = true;
    }

    private void OnTextInput(object sender, TextCompositionEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text) || !CanControl())
        {
            return;
        }
        var filtered = new string(e.Text.Where(ch => ch >= 0x80).ToArray());
        if (filtered.Length == 0)
        {
            return;
        }
        _engine.SendInput(InputEvent.TextEvent(filtered));
        e.Handled = true;
    }

    private void ToggleFullscreen()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }
        if (!_fullscreen)
        {
            _restoreRect = new Rect(Left, Top, ActualWidth, ActualHeight);
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var bounds = info.rcMonitor;
                SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    bounds.Left,
                    bounds.Top,
                    bounds.Right - bounds.Left,
                    bounds.Bottom - bounds.Top,
                    SwpNoZOrder | SwpFrameChanged);
            }
            _fullscreen = true;
        }
        else
        {
            SetWindowPos(
                hwnd,
                IntPtr.Zero,
                (int)_restoreRect.X,
                (int)_restoreRect.Y,
                Math.Max(640, (int)_restoreRect.Width),
                Math.Max(400, (int)_restoreRect.Height),
                SwpNoZOrder | SwpFrameChanged);
            _fullscreen = false;
        }
        Activate();
        Focus();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _timer.Stop();
        if (!_suppressClose)
        {
            _engine.Enqueue(new EndSessionCommand());
        }
    }

    private void FullscreenButton_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ClipboardButton_Click(object sender, RoutedEventArgs e) =>
        _engine.Enqueue(new SendClipboardCommand());

    private void DisconnectButton_Click(object sender, RoutedEventArgs e) =>
        _engine.Enqueue(new EndSessionCommand());

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}

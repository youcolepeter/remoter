using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RemoterClient3.Native;

namespace RemoterClient3.Core;

public readonly record struct LinkEndpoint(string Host, ushort Port);

/// <summary>数据面写入端：输入最高优先级，光标/视频只保留最新值。</summary>
public sealed class Outbox
{
    private readonly ConcurrentQueue<byte[]> _input = new();
    private readonly BlockingCollection<(byte channel, byte[] payload)> _reliable = new();
    private byte[]? _cursor;
    private byte[]? _video;

    public volatile int Pace = 16;

    public void SendInput(InputEvent input) => _input.Enqueue(input.Encode());

    public void SendTrusted(byte channel, byte[] payload) => _reliable.Add((channel, payload));

    public void SendClipboard(string text) =>
        _reliable.Add((Channels.Clipboard, ControlMsg.Clipboard(text)));

    public void SendBye(string reason) =>
        _reliable.Add((Channels.Control, ControlMsg.Bye(reason)));

    internal bool TryDequeueInput(out byte[] payload) => _input.TryDequeue(out payload!);

    internal void SetCursor(byte[] payload) => Interlocked.Exchange(ref _cursor, payload);

    internal void SetVideo(byte[] payload) => Interlocked.Exchange(ref _video, payload);

    internal byte[]? TakeCursor() => Interlocked.Exchange(ref _cursor, null);

    internal byte[]? TakeVideo() => Interlocked.Exchange(ref _video, null);

    internal bool TryTakeReliable(out (byte channel, byte[] payload) item) =>
        _reliable.TryTake(out item);

    internal bool TryTakeReliable(out (byte channel, byte[] payload) item, int milliseconds) =>
        _reliable.TryTake(out item, milliseconds);
}

public sealed record LinkEvent(string Kind, SessionRole Role, Outbox? Outbox, string Detail = "")
{
    public const string Ready = "ready";
    public const string Failed = "failed";
    public const string Closed = "closed";
}

public sealed class LinkConfig
{
    public SessionRole Role;
    public string SessionId = "";
    public string PeerId = "";
    public string Token = "";
    public string LocalDeviceId = "";
    public string LocalName = "";
    public SessionView View = new();
    public Action<LinkEvent> Events = _ => { };
    public Action<ToastKind, string, string> Notify = (_, _, _) => { };
    public int VideoPreset = 2;
    public CancellationToken Stop;
}

internal enum ReadStatus
{
    Frame,
    Timeout,
    Closed,
}

/// <summary>把 TCP 流切成 (channel, payload) 帧，兼容读超时导致的半包。</summary>
internal sealed class FrameReader
{
    private readonly Stream _stream;
    private byte[] _buffer = new byte[64 * 1024];
    private int _length;

    public FrameReader(Stream stream)
    {
        _stream = stream;
    }

    public ReadStatus Read(int pollMilliseconds, out byte channel, out byte[] payload)
    {
        channel = 0;
        payload = Array.Empty<byte>();
        while (true)
        {
            if (TryParse(out channel, out payload, out var oversized))
            {
                return ReadStatus.Frame;
            }
            if (oversized)
            {
                throw new InvalidDataException("数据帧超过大小上限");
            }
            if (_length == _buffer.Length)
            {
                Array.Resize(ref _buffer, _buffer.Length * 2);
            }
            int count;
            try
            {
                _stream.ReadTimeout = pollMilliseconds;
                count = _stream.Read(_buffer, _length, _buffer.Length - _length);
            }
            catch (IOException error) when (IsTimeout(error))
            {
                return ReadStatus.Timeout;
            }
            catch (ObjectDisposedException)
            {
                return ReadStatus.Closed;
            }
            if (count <= 0)
            {
                return ReadStatus.Closed;
            }
            _length += count;
        }
    }

    private bool TryParse(out byte channel, out byte[] payload, out bool oversized)
    {
        channel = 0;
        payload = Array.Empty<byte>();
        oversized = false;
        if (_length < 5)
        {
            return false;
        }
        var length = (int)((uint)(_buffer[0] << 24 | _buffer[1] << 16 | _buffer[2] << 8 | _buffer[3]));
        if (length < 0 || length > Channels.MaxPayload)
        {
            oversized = true;
            return false;
        }
        if (_length < 5 + length)
        {
            return false;
        }
        channel = _buffer[4];
        payload = new byte[length];
        Array.Copy(_buffer, 5, payload, 0, length);
        var consumed = 5 + length;
        var remaining = _length - consumed;
        if (remaining > 0)
        {
            Array.Copy(_buffer, consumed, _buffer, 0, remaining);
        }
        _length = remaining;
        return true;
    }

    internal static bool IsTimeout(Exception error)
    {
        if (error is SocketException socket)
        {
            return socket.SocketErrorCode == SocketError.TimedOut
                   || socket.SocketErrorCode == SocketError.WouldBlock;
        }
        if (error.InnerException is SocketException inner)
        {
            return inner.SocketErrorCode == SocketError.TimedOut
                   || inner.SocketErrorCode == SocketError.WouldBlock;
        }
        return false;
    }
}

/// <summary>直连数据面：握手、五通道调度、画面解码、输入注入与光标转发。</summary>
public static class DataChannel
{
    private static readonly byte[] HelloError =
        Channels.EncodeFrame(Channels.Control, ControlMsg.Error("E_LINK_HELLO", "直连握手缺失"));

    public static void Accept(TcpListener listener, LinkConfig config)
    {
        TcpClient? client = null;
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(25);
            while (!config.Stop.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                if (listener.Pending())
                {
                    client = listener.AcceptTcpClient();
                    break;
                }
                Thread.Sleep(40);
            }
        }
        catch (Exception error)
        {
            Util.Trace($"accept-failed {error.Message}");
        }
        finally
        {
            try
            {
                listener.Stop();
            }
            catch
            {
                // ignore
            }
        }
        if (client == null)
        {
            config.Events(new LinkEvent(LinkEvent.Failed, config.Role, null, "未收到主控端直连"));
            return;
        }

        try
        {
            var stream = client.GetStream();
            var reader = new FrameReader(stream);
            var hello = ReadHello(reader, 6000);
            if (hello == null)
            {
                WriteAll(stream, HelloError);
                Close(client);
                return;
            }
            var tokenOk = Util.ConstantTimeEquals(hello.Token, config.Token);
            if (hello.Role != "controller" ||
                hello.SessionId != config.SessionId ||
                hello.DeviceId != config.PeerId ||
                !tokenOk)
            {
                WriteAll(
                    stream,
                    Channels.EncodeFrame(
                        Channels.Control,
                        ControlMsg.Error("E_LINK_AUTH", "直连握手校验失败")));
                Close(client);
                return;
            }
            var (width, height) = Capture.MonitorSize();
            WriteAll(
                stream,
                Channels.EncodeFrame(
                    Channels.Control,
                    ControlMsg.HelloOk(Math.Max(0, width), Math.Max(0, height))));
            StartStream(client, stream, reader, config);
        }
        catch (Exception error)
        {
            Util.Trace($"accept-handshake-failed {Unwrap(error).Message}");
            config.Events(
                new LinkEvent(LinkEvent.Failed, config.Role, null, Unwrap(error).Message));
            Close(client);
        }
    }

    public static void Connect(IReadOnlyList<LinkEndpoint> endpoints, LinkConfig config)
    {
        var lastError = "对端未提供可用的直连端点";
        foreach (var endpoint in endpoints)
        {
            TcpClient? client = null;
            try
            {
                client = new TcpClient();
                var task = client.ConnectAsync(endpoint.Host, endpoint.Port);
                if (!task.Wait(3000))
                {
                    lastError = $"{endpoint.Host}:{endpoint.Port}: 连接超时";
                    client.Dispose();
                    continue;
                }
                client.NoDelay = true;
                var stream = client.GetStream();
                var reader = new FrameReader(stream);
                stream.WriteTimeout = 6000;
                WriteAll(
                    stream,
                    Channels.EncodeFrame(
                        Channels.Control,
                        ControlMsg.Hello(
                            "controller",
                            config.SessionId,
                            config.Token,
                            config.LocalDeviceId,
                            config.LocalName)));
                var accepted = false;
                var deadline = DateTime.UtcNow.AddSeconds(6);
                while (DateTime.UtcNow < deadline)
                {
                    var status = reader.Read(500, out var channel, out var payload);
                    if (status == ReadStatus.Closed)
                    {
                        break;
                    }
                    if (status != ReadStatus.Frame || channel != Channels.Control)
                    {
                        continue;
                    }
                    var message = ControlMsg.Parse(payload);
                    if (message == null)
                    {
                        continue;
                    }
                    if (message.T == "helloOk")
                    {
                        accepted = true;
                        break;
                    }
                    if (message.T == "error")
                    {
                        lastError = $"{endpoint.Host}:{endpoint.Port}: {message.Detail}（{message.Code}）";
                        break;
                    }
                }
                if (accepted)
                {
                    StartStream(client, stream, reader, config);
                    return;
                }
            }
            catch (Exception error)
            {
                lastError = $"{endpoint.Host}:{endpoint.Port}: {Unwrap(error).Message}";
                if (client != null)
                {
                    Close(client);
                }
            }
        }
        config.Events(new LinkEvent(LinkEvent.Failed, config.Role, null, lastError));
    }

    private static ControlMsg.HelloInfo? ReadHello(FrameReader reader, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var status = reader.Read(300, out var channel, out var payload);
            if (status == ReadStatus.Closed)
            {
                return null;
            }
            if (status != ReadStatus.Frame || channel != Channels.Control)
            {
                continue;
            }
            return ControlMsg.ReadHello(payload);
        }
        return null;
    }

    private static void StartStream(TcpClient client, NetworkStream stream, FrameReader reader, LinkConfig config)
    {
        client.NoDelay = true;
        stream.WriteTimeout = 6000;
        stream.ReadTimeout = 80;
        var outbox = new Outbox();
        var view = config.View;
        var token = config.Stop;

        var writer = new Thread(() => WriteLoop(stream, outbox, token))
        {
            IsBackground = true,
            Name = "link-writer",
        };
        writer.Start();

        var readerThread = new Thread(() => ReadLoop(stream, reader, outbox, config, token))
        {
            IsBackground = true,
            Name = "link-reader",
        };
        readerThread.Start();

        if (config.Role == SessionRole.Controlled)
        {
            var capture = new Thread(() => CaptureLoop(outbox, view, config.VideoPreset, token))
            {
                IsBackground = true,
                Name = "capture",
            };
            capture.Start();
        }

        config.Events(new LinkEvent(LinkEvent.Ready, config.Role, outbox));
    }

    private static void WriteLoop(NetworkStream stream, Outbox outbox, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var wrote = false;
                while (outbox.TryDequeueInput(out var payload))
                {
                    WriteFrame(stream, Channels.Input, payload);
                    wrote = true;
                }
                var cursor = outbox.TakeCursor();
                if (cursor != null)
                {
                    WriteFrame(stream, Channels.Cursor, cursor);
                    wrote = true;
                }
                if (outbox.TryTakeReliable(out var reliable))
                {
                    WriteFrame(stream, reliable.channel, reliable.payload);
                    wrote = true;
                }
                var video = outbox.TakeVideo();
                if (video != null)
                {
                    var watch = Stopwatch.StartNew();
                    WriteFrame(stream, Channels.Video, video);
                    var elapsed = watch.ElapsedMilliseconds;
                    if (elapsed > 80)
                    {
                        outbox.Pace = 66;
                    }
                    else if (elapsed > 40)
                    {
                        outbox.Pace = 33;
                    }
                    else if (elapsed < 18)
                    {
                        outbox.Pace = 16;
                    }
                    wrote = true;
                }
                if (!wrote)
                {
                    if (outbox.TryTakeReliable(out var pending, 2))
                    {
                        WriteFrame(stream, pending.channel, pending.payload);
                    }
                }
            }
            catch (Exception error)
            {
                Util.Trace($"link-write-closed {error.Message}");
                return;
            }
        }
    }

    private static void ReadLoop(
        NetworkStream stream, FrameReader reader, Outbox outbox, LinkConfig config, CancellationToken stop)
    {
        var view = config.View;
        var framesInWindow = 0;
        var bytesInWindow = 0L;
        var window = Stopwatch.StartNew();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var status = reader.Read(80, out var channel, out var payload);
                if (status == ReadStatus.Closed)
                {
                    config.Events(new LinkEvent(LinkEvent.Closed, config.Role, null, "对端关闭了直连通道"));
                    return;
                }
                if (status == ReadStatus.Timeout)
                {
                    continue;
                }
                switch (channel)
                {
                    case Channels.Input when config.Role == SessionRole.Controlled:
                    {
                        var input = InputEvent.Decode(payload);
                        if (input != null)
                        {
                            Inject.Apply(input);
                        }
                        break;
                    }
                    case Channels.Cursor when config.Role == SessionRole.Controller:
                    {
                        var cursor = CursorMsg.Decode(payload);
                        if (cursor != null)
                        {
                            ApplyCursor(view, cursor);
                        }
                        break;
                    }
                    case Channels.Video when config.Role == SessionRole.Controller:
                    {
                        var frame = VideoFrame.Decode(payload);
                        if (frame != null)
                        {
                            framesInWindow++;
                            bytesInWindow += payload.Length;
                            ApplyVideo(view, frame);
                        }
                        if (window.ElapsedMilliseconds >= 1000)
                        {
                            var seconds = Math.Max(window.Elapsed.TotalSeconds, 0.001);
                            lock (view.Sync)
                            {
                                view.Fps = (float)(framesInWindow / seconds);
                                view.Kbps = (int)(bytesInWindow * 8 / 1000.0 / seconds);
                            }
                            framesInWindow = 0;
                            bytesInWindow = 0;
                            window.Restart();
                        }
                        break;
                    }
                    case Channels.Control:
                    {
                        var message = ControlMsg.Parse(payload);
                        if (message == null)
                        {
                            break;
                        }
                        switch (message.T)
                        {
                            case "ping":
                                outbox.SendTrusted(
                                    Channels.Control,
                                    ControlMsg.Pong(message.Ts));
                                break;
                            case "pong":
                            {
                                var rtt = (int)Math.Min(Math.Max(Util.NowMillis() - message.Ts, 0), 9999);
                                lock (view.Sync)
                                {
                                    view.Rtt = rtt;
                                    view.PongAtMs = Util.NowMillis();
                                }
                                break;
                            }
                            case "bye":
                                config.Events(new LinkEvent(LinkEvent.Closed, config.Role, null, message.Reason));
                                return;
                            case "clipboard":
                                if (ClipboardSync.WriteText(message.Text))
                                {
                                    config.Notify(
                                        ToastKind.Ok,
                                        "已接收对方的剪贴板文本",
                                        $"{message.Text.Length} 个字符");
                                }
                                break;
                            case "error":
                                config.Notify(
                                    ToastKind.Warn,
                                    "对端数据通道报错",
                                    $"{message.Detail}（{message.Code}）");
                                break;
                        }
                        break;
                    }
                    case Channels.Clipboard:
                    {
                        var message = ControlMsg.Parse(payload);
                        if (message is { T: "clipboard" } &&
                            ClipboardSync.WriteText(message.Text))
                        {
                            config.Notify(
                                ToastKind.Ok,
                                "已接收对方的剪贴板文本",
                                $"{message.Text.Length} 个字符");
                        }
                        break;
                    }
                }
            }
        }
        catch (Exception error)
        {
            if (!FrameReader.IsTimeout(error))
            {
                config.Events(new LinkEvent(
                    LinkEvent.Closed,
                    config.Role,
                    null,
                    $"直连中断: {Unwrap(error).Message}"));
            }
        }
        finally
        {
            Inject.ReleaseAll();
        }
    }

    private static void CaptureLoop(Outbox outbox, SessionView view, int preset, CancellationToken stop)
    {
        var (maxWidth, baseQuality, targetKbps) = AppSettings.VideoProfile(preset);
        var quality = baseQuality;
        var minQuality = Math.Max(35, baseQuality - 30);
        var previous = Array.Empty<byte>();
        uint seq = 0;
        var lastKeyframe = Stopwatch.StartNew();
        uint lastShape = 0;
        long windowBytes = 0;
        var window = Stopwatch.StartNew();
        while (!stop.IsCancellationRequested)
        {
            var started = Stopwatch.StartNew();
            var screen = Capture.CaptureScaled(maxWidth);
            if (screen != null)
            {
                Capture.MaskClientWindows(screen);
                var full = previous.Length != screen.Bgra.Length || lastKeyframe.ElapsedMilliseconds > 3000;
                var rect = full
                    ? (0, 0, screen.Width, screen.Height)
                    : Capture.DirtyRect(previous, screen.Bgra, screen.Width, screen.Height);
                if (rect != null)
                {
                    var (x, y, width, height) = rect.Value;
                    if (width > 0 && height > 0)
                    {
                        var jpeg = Capture.EncodeRegion(screen, x, y, width, height, quality);
                        if (jpeg != null)
                        {
                            windowBytes += jpeg.Length;
                            seq++;
                            var keyframe = x == 0 && y == 0 && width == screen.Width && height == screen.Height;
                            if (keyframe)
                            {
                                lastKeyframe.Restart();
                            }
                            var frame = new VideoFrame
                            {
                                Seq = seq,
                                ScreenWidth = (ushort)Math.Min(screen.Width, ushort.MaxValue),
                                ScreenHeight = (ushort)Math.Min(screen.Height, ushort.MaxValue),
                                X = (ushort)Math.Min(x, ushort.MaxValue),
                                Y = (ushort)Math.Min(y, ushort.MaxValue),
                                Width = (ushort)Math.Min(width, ushort.MaxValue),
                                Height = (ushort)Math.Min(height, ushort.MaxValue),
                                Keyframe = keyframe,
                                Jpeg = jpeg,
                            };
                            outbox.SetVideo(frame.Encode());
                        }
                    }
                }
                previous = screen.Bgra;
            }

            var snapshot = CursorReader.Snapshot(lastShape);
            if (snapshot != null)
            {
                if (snapshot.ChangedShape)
                {
                    lastShape = snapshot.ShapeId;
                    var shape = new CursorMsg.Shape
                    {
                        Id = snapshot.ShapeId,
                        Width = (ushort)Math.Clamp(snapshot.Width, 0, ushort.MaxValue),
                        Height = (ushort)Math.Clamp(snapshot.Height, 0, ushort.MaxValue),
                        HotX = snapshot.HotX,
                        HotY = snapshot.HotY,
                        Rgba = snapshot.Rgba,
                    };
                    outbox.SetCursor(shape.Encode());
                }
                else
                {
                    var (screenWidth, screenHeight) = Capture.MonitorSize();
                    var pos = new CursorMsg.Pos
                    {
                        X = snapshot.X,
                        Y = snapshot.Y,
                        Visible = snapshot.Visible,
                        ScreenWidth = (ushort)Math.Clamp(screenWidth, 0, ushort.MaxValue),
                        ScreenHeight = (ushort)Math.Clamp(screenHeight, 0, ushort.MaxValue),
                    };
                    outbox.SetCursor(pos.Encode());
                }
            }

            // 按目标码率自适应调整 JPEG 质量：超限降质，余量充足回升到档位上限
            if (window.ElapsedMilliseconds >= 1000)
            {
                var kbps = (int)(windowBytes * 8 / 1000);
                if (targetKbps > 0)
                {
                    if (kbps > targetKbps * 12 / 10)
                    {
                        quality = Math.Max(minQuality, quality - 6);
                    }
                    else if (kbps < targetKbps * 8 / 10)
                    {
                        quality = Math.Min(baseQuality, quality + 2);
                    }
                }
                Util.Trace($"capture preset={preset} quality={quality} kbps={kbps}");
                windowBytes = 0;
                window.Restart();
            }

            var pace = Math.Max(outbox.Pace, 16);
            var elapsed = (int)started.ElapsedMilliseconds;
            if (elapsed < pace)
            {
                Thread.Sleep(pace - elapsed);
            }
        }
    }

    private static void ApplyCursor(SessionView view, CursorMsg message)
    {
        lock (view.Sync)
        {
            switch (message)
            {
                case CursorMsg.Pos pos:
                    view.Cursor.X = pos.X;
                    view.Cursor.Y = pos.Y;
                    view.Cursor.Visible = pos.Visible;
                    view.Cursor.ScreenWidth = pos.ScreenWidth;
                    view.Cursor.ScreenHeight = pos.ScreenHeight;
                    break;
                case CursorMsg.Shape shape:
                    view.Cursor.ShapeId = shape.Id;
                    view.Cursor.Image = shape.Width == 0 || shape.Height == 0
                        ? null
                        : new CursorShapeImage
                        {
                            Width = shape.Width,
                            Height = shape.Height,
                            HotX = shape.HotX,
                            HotY = shape.HotY,
                            Rgba = shape.Rgba,
                        };
                    break;
            }
        }
    }

    private static void ApplyVideo(SessionView view, VideoFrame frame)
    {
        if (!DecodeJpeg(frame.Jpeg, out var width, out var height, out var pixels) ||
            width == 0 ||
            height == 0)
        {
            return;
        }
        lock (view.Sync)
        {
            var screenWidth = Math.Max(1, (int)frame.ScreenWidth);
            var screenHeight = Math.Max(1, (int)frame.ScreenHeight);
            if (view.Frame == null ||
                view.Frame.Width != screenWidth ||
                view.Frame.Height != screenHeight)
            {
                view.Frame = new FrameBuffer
                {
                    Width = screenWidth,
                    Height = screenHeight,
                    Bgra = new byte[screenWidth * screenHeight * 4],
                };
            }
            var buffer = view.Frame;
            if (frame.Keyframe &&
                frame.X == 0 &&
                frame.Y == 0 &&
                frame.Width == screenWidth &&
                frame.Height == screenHeight)
            {
                Array.Clear(buffer.Bgra);
            }
            CopyRegion(
                buffer.Bgra,
                screenWidth,
                screenHeight,
                frame.X,
                frame.Y,
                width,
                height,
                pixels);
            view.FrameSeq++;
        }
    }

    private static void CopyRegion(
        byte[] destination,
        int destinationWidth,
        int destinationHeight,
        int x,
        int y,
        int width,
        int height,
        byte[] source)
    {
        if (x >= destinationWidth || y >= destinationHeight)
        {
            return;
        }
        var copyWidth = Math.Min(width, destinationWidth - x);
        var copyHeight = Math.Min(height, destinationHeight - y);
        for (var row = 0; row < copyHeight; row++)
        {
            var sourceStart = row * width * 4;
            var destinationStart = ((y + row) * destinationWidth + x) * 4;
            var bytes = copyWidth * 4;
            if (sourceStart + bytes <= source.Length && destinationStart + bytes <= destination.Length)
            {
                Buffer.BlockCopy(source, sourceStart, destination, destinationStart, bytes);
            }
        }
    }

    private static bool DecodeJpeg(byte[] jpeg, out int width, out int height, out byte[] bgra)
    {
        width = 0;
        height = 0;
        bgra = Array.Empty<byte>();
        try
        {
            using var stream = new MemoryStream(jpeg);
            var decoder = new JpegBitmapDecoder(
                stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            width = converted.PixelWidth;
            height = converted.PixelHeight;
            var stride = width * 4;
            bgra = new byte[stride * height];
            converted.CopyPixels(bgra, stride, 0);
            return true;
        }
        catch (Exception error)
        {
            Util.Trace($"jpeg-decode-failed {error.Message}");
            return false;
        }
    }

    private static void WriteFrame(NetworkStream stream, byte channel, byte[] payload) =>
        WriteAll(stream, Channels.EncodeFrame(channel, payload));

    private static void WriteAll(Stream stream, byte[] data)
    {
        stream.Write(data, 0, data.Length);
        stream.Flush();
    }

    private static void Close(TcpClient client)
    {
        try
        {
            client.Close();
        }
        catch
        {
            // ignore
        }
    }

    private static Exception Unwrap(Exception error) =>
        error is AggregateException aggregate && aggregate.InnerException != null
            ? aggregate.InnerException
            : error;
}

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace RemoterClient3.Core;

/// <summary>直连数据面：帧头 u32(BE) 长度 + u8 通道 + 负载。</summary>
public static class Channels
{
    public const byte Control = 0;
    public const byte Input = 1;
    public const byte Cursor = 2;
    public const byte Video = 3;
    public const byte Clipboard = 4;

    public const int MaxPayload = 8 * 1024 * 1024;

    public static byte[] EncodeFrame(byte channel, byte[] payload)
    {
        var frame = new byte[payload.Length + 5];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)payload.Length);
        frame[4] = channel;
        payload.CopyTo(frame, 5);
        return frame;
    }
}

public sealed class InputEvent
{
    public const byte FlagDown = 0x01;
    public const byte FlagExtended = 0x02;

    public byte Kind { get; private init; }
    public float X { get; private init; }
    public float Y { get; private init; }
    public byte Button { get; private init; }
    public bool Down { get; private init; }
    public int Delta { get; private init; }
    public ushort Vk { get; private init; }
    public ushort Scan { get; private init; }
    public byte Flags { get; private init; }
    public string Text { get; private init; } = "";

    public static InputEvent Move(float x, float y) => new() { Kind = 1, X = x, Y = y };

    public static InputEvent ButtonEvent(byte button, bool down, float x, float y) =>
        new() { Kind = 2, Button = button, Down = down, X = x, Y = y };

    public static InputEvent Wheel(int delta) => new() { Kind = 3, Delta = delta };

    public static InputEvent Key(ushort vk, ushort scan, byte flags) =>
        new() { Kind = 4, Vk = vk, Scan = scan, Flags = flags };

    public static InputEvent TextEvent(string text) => new() { Kind = 5, Text = text };

    public byte[] Encode()
    {
        switch (Kind)
        {
            case 1:
            {
                var buffer = new byte[9];
                buffer[0] = 1;
                BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(1), X);
                BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(5), Y);
                return buffer;
            }
            case 2:
            {
                var buffer = new byte[11];
                buffer[0] = 2;
                buffer[1] = Button;
                buffer[2] = (byte)(Down ? 1 : 0);
                BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(3), X);
                BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(7), Y);
                return buffer;
            }
            case 3:
            {
                var buffer = new byte[5];
                buffer[0] = 3;
                BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(1), Delta);
                return buffer;
            }
            case 4:
            {
                var buffer = new byte[6];
                buffer[0] = 4;
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(1), Vk);
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(3), Scan);
                buffer[5] = Flags;
                return buffer;
            }
            default:
            {
                var text = Encoding.UTF8.GetBytes(Text);
                var buffer = new byte[text.Length + 1];
                buffer[0] = 5;
                text.CopyTo(buffer, 1);
                return buffer;
            }
        }
    }

    public static InputEvent? Decode(byte[] data)
    {
        if (data.Length < 1)
        {
            return null;
        }
        switch (data[0])
        {
            case 1 when data.Length >= 9:
                return Move(
                    BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(1)),
                    BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(5)));
            case 2 when data.Length >= 11:
                return ButtonEvent(
                    data[1],
                    data[2] != 0,
                    BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(3)),
                    BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(7)));
            case 3 when data.Length >= 5:
                return Wheel(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(1)));
            case 4 when data.Length >= 6:
                return Key(
                    BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(1)),
                    BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(3)),
                    data[5]);
            case 5:
                return TextEvent(Encoding.UTF8.GetString(data, 1, data.Length - 1));
            default:
                return null;
        }
    }
}

public abstract class CursorMsg
{
    public sealed class Pos : CursorMsg
    {
        public float X;
        public float Y;
        public bool Visible;
        public ushort ScreenWidth;
        public ushort ScreenHeight;
    }

    public sealed class Shape : CursorMsg
    {
        public uint Id;
        public ushort Width;
        public ushort Height;
        public short HotX;
        public short HotY;
        public byte[] Rgba = Array.Empty<byte>();
    }

    public byte[] Encode()
    {
        switch (this)
        {
            case Pos pos:
            {
                var buffer = new byte[14];
                buffer[0] = 1;
                BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(1), pos.X);
                BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(5), pos.Y);
                buffer[9] = (byte)(pos.Visible ? 1 : 0);
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(10), pos.ScreenWidth);
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(12), pos.ScreenHeight);
                return buffer;
            }
            default:
            {
                var shape = (Shape)this;
                var buffer = new byte[13 + shape.Rgba.Length];
                buffer[0] = 2;
                BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1), shape.Id);
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(5), shape.Width);
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(7), shape.Height);
                BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(9), shape.HotX);
                BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(11), shape.HotY);
                shape.Rgba.CopyTo(buffer, 13);
                return buffer;
            }
        }
    }

    public static CursorMsg? Decode(byte[] data)
    {
        if (data.Length < 1)
        {
            return null;
        }
        switch (data[0])
        {
            case 1 when data.Length >= 14:
                return new Pos
                {
                    X = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(1)),
                    Y = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(5)),
                    Visible = data[9] != 0,
                    ScreenWidth = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(10)),
                    ScreenHeight = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(12)),
                };
            case 2 when data.Length >= 13:
            {
                var width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(5));
                var height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(7));
                var expected = 13 + width * height * 4;
                if (data.Length < expected)
                {
                    return null;
                }
                var rgba = new byte[width * height * 4];
                Array.Copy(data, 13, rgba, 0, rgba.Length);
                return new Shape
                {
                    Id = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1)),
                    Width = width,
                    Height = height,
                    HotX = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(9)),
                    HotY = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(11)),
                    Rgba = rgba,
                };
            }
            default:
                return null;
        }
    }
}

/// <summary>视频帧：JPEG 只覆盖脏矩形，主控端把区域贴回本地画布。</summary>
public sealed class VideoFrame
{
    public uint Seq;
    public ushort ScreenWidth;
    public ushort ScreenHeight;
    public ushort X;
    public ushort Y;
    public ushort Width;
    public ushort Height;
    public bool Keyframe;
    public byte[] Jpeg = Array.Empty<byte>();

    public byte[] Encode()
    {
        var buffer = new byte[18 + Jpeg.Length];
        buffer[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1), Seq);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(5), ScreenWidth);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(7), ScreenHeight);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(9), X);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(11), Y);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(13), Width);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(15), Height);
        buffer[17] = (byte)(Keyframe ? 1 : 0);
        Jpeg.CopyTo(buffer, 18);
        return buffer;
    }

    public static VideoFrame? Decode(byte[] data)
    {
        if (data.Length < 18 || data[0] != 1)
        {
            return null;
        }
        var jpeg = new byte[data.Length - 18];
        Array.Copy(data, 18, jpeg, 0, jpeg.Length);
        return new VideoFrame
        {
            Seq = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1)),
            ScreenWidth = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(5)),
            ScreenHeight = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(7)),
            X = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(9)),
            Y = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(11)),
            Width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(13)),
            Height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(15)),
            Keyframe = data[17] != 0,
            Jpeg = jpeg,
        };
    }
}

/// <summary>控制通道消息（JSON，字段 t 区分类型）。</summary>
public sealed class ControlMsg
{
    public string T = "";
    public string Code = "";
    public string Detail = "";
    public string Text = "";
    public string Reason = "";
    public long Ts;

    public static ControlMsg? Parse(byte[] payload)
    {
        try
        {
            var text = Encoding.UTF8.GetString(payload);
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (!root.TryGetProperty("t", out var tag))
            {
                return null;
            }
            var message = new ControlMsg { T = tag.GetString() ?? "" };
            if (root.TryGetProperty("code", out var code))
            {
                message.Code = code.GetString() ?? "";
            }
            if (root.TryGetProperty("detail", out var detail))
            {
                message.Detail = detail.GetString() ?? "";
            }
            if (root.TryGetProperty("text", out var body))
            {
                message.Text = body.GetString() ?? "";
            }
            if (root.TryGetProperty("reason", out var reason))
            {
                message.Reason = reason.GetString() ?? "";
            }
            if (root.TryGetProperty("ts", out var ts) && ts.TryGetInt64(out var value))
            {
                message.Ts = value;
            }
            return message;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public sealed class HelloInfo
    {
        public string Role = "";
        public string SessionId = "";
        public string Token = "";
        public string DeviceId = "";
        public string Name = "";
    }

    public static HelloInfo? ReadHello(byte[] payload)
    {
        try
        {
            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(payload));
            var root = document.RootElement;
            if (!root.TryGetProperty("t", out var tag) || tag.GetString() != "hello")
            {
                return null;
            }
            return new HelloInfo
            {
                Role = root.TryGetProperty("role", out var role) ? role.GetString() ?? "" : "",
                SessionId = root.TryGetProperty("sessionId", out var session) ? session.GetString() ?? "" : "",
                Token = root.TryGetProperty("token", out var token) ? token.GetString() ?? "" : "",
                DeviceId = root.TryGetProperty("deviceId", out var device) ? device.GetString() ?? "" : "",
                Name = root.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "",
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static byte[] Hello(string role, string sessionId, string token, string deviceId, string name) =>
        Json(new { t = "hello", role, sessionId, token, deviceId, name });

    public static byte[] HelloOk(int screenWidth, int screenHeight) =>
        Json(new { t = "helloOk", screenWidth, screenHeight });

    public static byte[] Error(string code, string detail) => Json(new { t = "error", code, detail });

    public static byte[] Ping(long ts) => Json(new { t = "ping", ts });

    public static byte[] Pong(long ts) => Json(new { t = "pong", ts });

    public static byte[] Bye(string reason) => Json(new { t = "bye", reason });

    public static byte[] Clipboard(string text) => Json(new { t = "clipboard", text });

    private static byte[] Json(object value) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value));
}

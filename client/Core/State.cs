namespace RemoterClient3.Core;

public enum SignalStatus
{
    Offline,
    Connecting,
    Online,
}

public enum SessionRole
{
    Controller,
    Controlled,
}

public enum ToastKind
{
    Ok,
    Warn,
    Error,
}

public sealed class FrameBuffer
{
    public int Width;
    public int Height;
    public byte[] Bgra = Array.Empty<byte>();
}

public sealed class CursorShapeImage
{
    public int Width;
    public int Height;
    public int HotX;
    public int HotY;
    public byte[] Rgba = Array.Empty<byte>();
}

public sealed class CursorView
{
    public float X;
    public float Y;
    public bool Visible;
    public uint ShapeId;
    public int ScreenWidth;
    public int ScreenHeight;
    public CursorShapeImage? Image;
}

/// <summary>会话视图：引擎线程写入，界面线程在锁内读取。</summary>
public sealed class SessionView
{
    public readonly object Sync = new();

    public SessionRole Role;
    public string SessionId = "";
    public string PeerName = "";
    public string PeerNumber = "";
    public string StatusText = "";
    public bool Connected;
    public long StartedMs;
    public float Fps;
    public int Rtt;
    public int Kbps;
    public long PongAtMs;
    public FrameBuffer? Frame;
    public long FrameSeq;
    public CursorView Cursor = new();
    public bool InputEnabled;
}

public sealed class ToastItem
{
    public ToastKind Kind;
    public string Text = "";
    public string Detail = "";
    public long Created;
}

public sealed class AppState
{
    public Identity? Identity;
    public string ServerUrl = "http://192.168.0.201/remoter";
    public SignalStatus Status = SignalStatus.Offline;
    public string SignalDetail = "";
    public Health? Health;
    public List<TrustView> Trusts = new();
    public PairCode? PairCode;
    public string PairError = "";
    public DeviceView? Lookup;
    public string LookupError = "";
    public SessionView? Session;
    public List<ToastItem> Toasts = new();
    public bool Busy;
    public int ProtocolVersion = 1;

    public string? TrustPairKey(string deviceId)
    {
        foreach (var trust in Trusts)
        {
            if (trust.DeviceId == deviceId)
            {
                return trust.PairKey;
            }
        }
        return null;
    }

    public void Toast(ToastKind kind, string text, string detail)
    {
        Toasts.Add(new ToastItem
        {
            Kind = kind,
            Text = text,
            Detail = detail,
            Created = Util.NowMillis(),
        });
        while (Toasts.Count > 4)
        {
            Toasts.RemoveAt(0);
        }
    }
}

public abstract record EngineCommand;

public sealed record RegisterCommand(string ServerUrl, string Name) : EngineCommand;

public sealed record ChangeServerCommand(string ServerUrl) : EngineCommand;

public sealed record RenameCommand(string Name) : EngineCommand;

public sealed record RefreshCommand : EngineCommand;

public sealed record LookupCommand(string Number) : EngineCommand;

public sealed record CreatePairCodeCommand : EngineCommand;

public sealed record RedeemCodeCommand(string Code) : EngineCommand;

public sealed record RevokeTrustCommand(string PeerId) : EngineCommand;

public sealed record RevokeDeviceCommand : EngineCommand;

public sealed record StartSessionCommand(string PeerId) : EngineCommand;

public sealed record EndSessionCommand : EngineCommand;

public sealed record SendClipboardCommand : EngineCommand;

public sealed record UpdateVideoSettingsCommand(int Preset) : EngineCommand;

public sealed record ShutdownCommand : EngineCommand;

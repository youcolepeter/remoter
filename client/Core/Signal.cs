using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoterClient3.Core;

public sealed class Signal
{
    [JsonPropertyName("v")] public ushort V { get; set; }
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("ts")] public long Ts { get; set; }
    [JsonPropertyName("from")] public string From { get; set; } = "";
    [JsonPropertyName("to")] public string To { get; set; } = "";
    [JsonPropertyName("sig")] public string Sig { get; set; } = "";
    [JsonPropertyName("payload")] public string Payload { get; set; } = "";
}

public static class SignalingProtocol
{
    public const ushort ProtocolVersion = 1;
    public const long ClockSkewMs = 5 * 60 * 1000;

    public static readonly string[] SupportedVersions = { "1", "0" };

    private static readonly HashSet<string> KnownTypes = new(StringComparer.Ordinal)
    {
        "auth.challenge", "auth.response", "register", "presence", "pair.begin", "pair.confirm",
        "connect.request", "connect.incoming", "connect.accept", "connect.reject", "sdp.offer",
        "sdp.answer", "ice.candidate", "session.ready", "bye", "ping", "pong", "error",
    };

    private static string SignedFields(Signal signal) =>
        string.Join(
            "\n",
            signal.V,
            signal.Id,
            signal.Type,
            signal.Ts,
            signal.From,
            signal.To,
            signal.Payload);

    public static string Sign(byte[] key, Signal signal)
    {
        var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(SignedFields(signal)));
        return Util.Hex(mac);
    }

    public static bool VerifySignature(byte[] key, Signal signal) =>
        Util.ConstantTimeEquals(signal.Sig, Sign(key, signal));

    /// <summary>与服务端/对端校验顺序保持一致：版本 → 字段 → 时间 → 去重 → 签名。</summary>
    public static bool Validate(Signal signal, MessageIdCache seen, byte[] key, out string error)
    {
        error = "";
        if (!SupportedVersions.Contains(signal.V.ToString()))
        {
            error = "E_VERSION_UNSUPPORTED";
            return false;
        }
        if (signal.Id.Length == 0 ||
            signal.Type.Length == 0 ||
            signal.From.Length == 0 ||
            signal.To.Length == 0)
        {
            error = "E_ENVELOPE";
            return false;
        }
        if (Math.Abs(Util.NowMillis() - signal.Ts) > ClockSkewMs)
        {
            error = "E_STALE_TS";
            return false;
        }
        if (seen.Contains(signal.Id))
        {
            error = "E_DUPLICATE_ID";
            return false;
        }
        if (signal.Sig.Length == 0)
        {
            error = "E_SIGNATURE_REQUIRED";
            return false;
        }
        if (!KnownTypes.Contains(signal.Type))
        {
            seen.Add(signal.Id);
            return false;
        }
        if (!VerifySignature(key, signal))
        {
            error = "E_SIGNATURE_INVALID";
            return false;
        }
        seen.Add(signal.Id);
        return true;
    }

    public static Signal Build(
        string from,
        string to,
        string type,
        string payloadJson,
        byte[] key,
        long counter)
    {
        var ts = Util.NowMillis();
        var signal = new Signal
        {
            V = ProtocolVersion,
            Id = $"sig_{ts:x}_{counter:x}",
            Type = type,
            Ts = ts,
            From = from,
            To = to,
            Payload = payloadJson,
        };
        signal.Sig = Sign(key, signal);
        return signal;
    }

    public static Signal? Parse(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<Signal>(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Serialize(Signal signal) => JsonSerializer.Serialize(signal);
}

/// <summary>5 分钟 TTL 的消息 ID 去重缓存。</summary>
public sealed class MessageIdCache
{
    private const long TtlMs = 5 * 60 * 1000;
    private const int MaxEntries = 10_000;

    private readonly Dictionary<string, long> _entries = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    private void Prune(long now)
    {
        while (_order.Count > 0)
        {
            var id = _order.Peek();
            if (!_entries.TryGetValue(id, out var at) || now - at > TtlMs)
            {
                _order.Dequeue();
                _entries.Remove(id);
            }
            else
            {
                break;
            }
        }
    }

    public bool Contains(string id)
    {
        Prune(Util.NowMillis());
        return _entries.ContainsKey(id);
    }

    public void Add(string id)
    {
        var now = Util.NowMillis();
        if (!_entries.ContainsKey(id))
        {
            _order.Enqueue(id);
        }
        _entries[id] = now;
        while (_entries.Count > MaxEntries && _order.Count > 0)
        {
            var oldest = _order.Dequeue();
            _entries.Remove(oldest);
        }
    }
}

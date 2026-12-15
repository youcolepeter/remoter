using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoterClient3.Core;

public sealed class DeviceView
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("number")] public string Number { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("platform")] public string Platform { get; set; } = "";
    [JsonPropertyName("online")] public bool Online { get; set; }
    [JsonPropertyName("trusted")] public bool Trusted { get; set; }
}

public sealed class TrustView
{
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("number")] public string Number { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("platform")] public string Platform { get; set; } = "";
    [JsonPropertyName("online")] public bool Online { get; set; }
    [JsonPropertyName("pairKey")] public string PairKey { get; set; } = "";
    [JsonPropertyName("createdAt")] public long CreatedAt { get; set; }
}

public sealed class PairCode
{
    [JsonPropertyName("code")] public string Code { get; set; } = "";
    [JsonPropertyName("expiresAt")] public long ExpiresAt { get; set; }
    [JsonPropertyName("attemptsLeft")] public int AttemptsLeft { get; set; }
}

public sealed class PairRedeem
{
    [JsonPropertyName("peer")] public DeviceView Peer { get; set; } = new();
    [JsonPropertyName("pairKey")] public string PairKey { get; set; } = "";
}

public sealed class SessionTicket
{
    [JsonPropertyName("sessionId")] public string SessionId { get; set; } = "";
    [JsonPropertyName("ticket")] public string Ticket { get; set; } = "";
    [JsonPropertyName("expiresAt")] public long ExpiresAt { get; set; }
    [JsonPropertyName("target")] public DeviceView Target { get; set; } = new();
    [JsonPropertyName("pairKey")] public string PairKey { get; set; } = "";
}

public sealed class SessionInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("state")] public string State { get; set; } = "";
    [JsonPropertyName("mode")] public string Mode { get; set; } = "";
}

public sealed class RegisteredDevice
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("number")] public string Number { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("platform")] public string Platform { get; set; } = "";
    [JsonPropertyName("secret")] public string Secret { get; set; } = "";
}

public sealed class RegisterResult
{
    [JsonPropertyName("protocolVersion")] public int ProtocolVersion { get; set; }
    [JsonPropertyName("device")] public RegisteredDevice Device { get; set; } = new();
    [JsonPropertyName("serverTime")] public long ServerTime { get; set; }
}

public sealed class Health
{
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("protocolVersion")] public int ProtocolVersion { get; set; }
    [JsonPropertyName("online")] public int Online { get; set; }
    [JsonPropertyName("devices")] public int Devices { get; set; }
}

public sealed class Identity
{
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("number")] public string Number { get; set; } = "";
    [JsonPropertyName("secret")] public string Secret { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("platform")] public string Platform { get; set; } = "windows";
    [JsonPropertyName("serverUrl")] public string ServerUrl { get; set; } = "";

    [JsonIgnore] public string Token => $"{DeviceId}.{Secret}";

    private static string IdentityPath
    {
        get
        {
            // 多实例联调时可指向独立身份文件，避免互相覆盖。
            var overridePath = Environment.GetEnvironmentVariable("REMOTER_CLIENT3_IDENTITY");
            if (!string.IsNullOrWhiteSpace(overridePath))
            {
                return overridePath;
            }
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Remoter",
                "client3",
                "identity.json");
        }
    }

    public static Identity? Load()
    {
        try
        {
            var path = IdentityPath;
            if (!File.Exists(path))
            {
                return null;
            }
            return JsonSerializer.Deserialize<Identity>(File.ReadAllText(path));
        }
        catch (Exception error)
        {
            Util.LogError(error);
            return null;
        }
    }

    public void Save()
    {
        try
        {
            var path = IdentityPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(
                path,
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception error)
        {
            Util.LogError(error);
        }
    }

    public static void Clear()
    {
        try
        {
            if (File.Exists(IdentityPath))
            {
                File.Delete(IdentityPath);
            }
        }
        catch (Exception error)
        {
            Util.LogError(error);
        }
    }
}

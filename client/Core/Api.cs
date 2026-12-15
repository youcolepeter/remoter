using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace RemoterClient3.Core;

public sealed class ApiError : Exception
{
    public string Code { get; }
    public int Status { get; }

    public ApiError(string code, string detail, int status = 0) : base($"{detail}（{code}）")
    {
        Code = code;
        Status = status;
    }
}

/// <summary>与 src/server 对接的 REST 客户端，设备凭据走 Bearer 头。</summary>
public sealed class Api
{
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly Endpoint _base;
    private readonly string _token;

    public Api(Endpoint endpoint, string token = "")
    {
        _base = endpoint;
        _token = token;
    }

    private JsonDocument Call(string method, string path, object? body, bool auth)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), _base.HttpUrl(path));
        if (auth && _token.Length > 0)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        }
        if (body != null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(body),
                Encoding.UTF8,
                "application/json");
        }
        HttpResponseMessage response;
        try
        {
            response = Client.Send(request);
        }
        catch (Exception error)
        {
            throw new ApiError("E_NETWORK", error.Message);
        }
        using (response)
        {
            var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(text);
            }
            catch (JsonException)
            {
                document = JsonDocument.Parse("{\"code\":\"E_HTTP\",\"detail\":\"响应内容无法解析\"}");
            }
            var root = document.RootElement;
            if ((int)response.StatusCode is < 200 or >= 300)
            {
                var code = root.TryGetProperty("code", out var codeValue)
                    ? codeValue.GetString() ?? "E_HTTP"
                    : "E_HTTP";
                var detail = root.TryGetProperty("detail", out var detailValue)
                    ? detailValue.GetString() ?? "请求失败"
                    : "请求失败";
                document.Dispose();
                throw new ApiError(code, detail, (int)response.StatusCode);
            }
            return document;
        }
    }

    private static T Typed<T>(JsonDocument document)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(document.RootElement.GetRawText(), JsonOptions)
                   ?? throw new ApiError("E_DECODE", "响应为空");
        }
        catch (JsonException error)
        {
            throw new ApiError("E_DECODE", $"响应结构不匹配: {error.Message}");
        }
    }

    public Health Healthz()
    {
        using var document = Call("GET", "/api/v1/healthz", null, false);
        return Typed<Health>(document);
    }

    public RegisterResult Register(string name)
    {
        var body = new
        {
            name,
            platform = "windows",
            capabilities = new
            {
                native = true,
                transport = new[] { "native-tcp-v1" },
                clipboard = new[] { "text" },
                multiMonitor = true,
            },
        };
        using var document = Call("POST", "/api/v1/devices", body, false);
        return Typed<RegisterResult>(document);
    }

    public DeviceView Me()
    {
        using var document = Call("GET", "/api/v1/devices/me", null, true);
        var root = document.RootElement;
        if (root.TryGetProperty("device", out var device))
        {
            return JsonSerializer.Deserialize<DeviceView>(device.GetRawText(), JsonOptions) ?? new DeviceView();
        }
        return new DeviceView();
    }

    public DeviceView Rename(string name)
    {
        using var document = Call("PATCH", "/api/v1/devices/me", new { name }, true);
        var root = document.RootElement;
        if (root.TryGetProperty("device", out var device))
        {
            return JsonSerializer.Deserialize<DeviceView>(device.GetRawText(), JsonOptions) ?? new DeviceView();
        }
        return new DeviceView();
    }

    public void Heartbeat()
    {
        using var document = Call("POST", "/api/v1/devices/me/heartbeat", null, true);
    }

    public DeviceView Lookup(string number)
    {
        using var document = Call(
            "GET",
            $"/api/v1/devices/lookup?number={Uri.EscapeDataString(number)}",
            null,
            true);
        return Typed<DeviceView>(document);
    }

    public void RevokeDevice()
    {
        using var document = Call("POST", "/api/v1/devices/me/revoke", null, true);
    }

    public PairCode CreatePairCode()
    {
        using var document = Call("POST", "/api/v1/pairing/codes", null, true);
        return Typed<PairCode>(document);
    }

    public PairRedeem RedeemPairCode(string code)
    {
        using var document = Call("POST", "/api/v1/pairing/redeem", new { code }, true);
        return Typed<PairRedeem>(document);
    }

    public List<TrustView> Trusts()
    {
        using var document = Call("GET", "/api/v1/trusts", null, true);
        var root = document.RootElement;
        if (root.TryGetProperty("trusts", out var trusts))
        {
            return JsonSerializer.Deserialize<List<TrustView>>(trusts.GetRawText(), JsonOptions) ?? new();
        }
        return new();
    }

    public void RevokeTrust(string peerId)
    {
        using var document = Call(
            "DELETE",
            $"/api/v1/trusts/{Uri.EscapeDataString(peerId)}",
            null,
            true);
    }

    public SessionTicket CreateSession(string targetId)
    {
        var body = new
        {
            targetId,
            mode = "attended",
            permissions = new[] { "view", "control", "clipboard" },
        };
        using var document = Call("POST", "/api/v1/sessions", body, true);
        return Typed<SessionTicket>(document);
    }

    public void CloseSession(string sessionId)
    {
        using var document = Call(
            "DELETE",
            $"/api/v1/sessions/{Uri.EscapeDataString(sessionId)}",
            null,
            true);
    }

    public List<SessionInfo> Sessions()
    {
        using var document = Call("GET", "/api/v1/sessions", null, true);
        var root = document.RootElement;
        if (root.TryGetProperty("sessions", out var sessions))
        {
            return JsonSerializer.Deserialize<List<SessionInfo>>(sessions.GetRawText(), JsonOptions) ?? new();
        }
        return new();
    }
}

using System.Globalization;

namespace RemoterClient3.Core;

/// <summary>寻址服务地址：仅支持明文 http，可带反向代理路径前缀。</summary>
public sealed class Endpoint
{
    public string Host { get; }
    public int Port { get; }
    public string Prefix { get; }

    private Endpoint(string host, int port, string prefix)
    {
        Host = host;
        Port = port;
        Prefix = prefix;
    }

    public string HostHeader => Port == 80 ? Host : $"{Host}:{Port}";

    public string Display => $"http://{HostHeader}{Prefix}";

    public string HttpUrl(string path) => $"http://{HostHeader}{Prefix}{path}";

    public string WebSocketUrl(string path, string token) =>
        $"ws://{HostHeader}{Prefix}{path}?token={Uri.EscapeDataString(token)}";

    public static Endpoint Parse(string raw)
    {
        var trimmed = raw.Trim().TrimEnd('/');
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("服务地址不能为空");
        }
        var withScheme = trimmed.Contains("://", StringComparison.Ordinal)
            ? trimmed
            : $"http://{trimmed}";
        if (withScheme.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("原生客户端当前仅支持 http:// 寻址服务（可在本机反向代理终止 TLS）");
        }
        if (!withScheme.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("仅支持 http:// 服务地址");
        }
        var rest = withScheme["http://".Length..];
        string authority;
        string prefix;
        var slash = rest.IndexOf('/');
        if (slash >= 0)
        {
            authority = rest[..slash];
            prefix = rest[slash..].TrimEnd('/');
        }
        else
        {
            authority = rest;
            prefix = "";
        }
        if (authority.Length == 0)
        {
            throw new ArgumentException("服务地址缺少主机名");
        }
        var colon = authority.LastIndexOf(':');
        if (colon > 0)
        {
            var host = authority[..colon];
            if (!int.TryParse(
                    authority[(colon + 1)..],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var port) ||
                port <= 0 ||
                port > 65535)
            {
                throw new ArgumentException("服务端口不合法");
            }
            return new Endpoint(host, port, prefix);
        }
        return new Endpoint(authority, 80, prefix);
    }
}

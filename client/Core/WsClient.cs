using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;

namespace RemoterClient3.Core;

/// <summary>WebSocket 信令客户端：后台接收线程 + 同步发送。</summary>
public sealed class WsClient : IDisposable
{
    private readonly ClientWebSocket _socket;
    private readonly ConcurrentQueue<string> _messages = new();
    private readonly object _sendLock = new();
    private volatile bool _closed;
    private string _closeReason = "";

    public bool Closed => _closed;
    public string CloseReason => _closeReason;

    private WsClient(ClientWebSocket socket)
    {
        _socket = socket;
    }

    public static WsClient Connect(Endpoint endpoint, string path, string token)
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        var uri = new Uri(endpoint.WebSocketUrl(path, token));
        try
        {
            socket.ConnectAsync(uri, CancellationToken.None)
                .Wait(TimeSpan.FromSeconds(8));
        }
        catch (Exception error)
        {
            socket.Dispose();
            throw new InvalidOperationException($"信令握手失败: {Unwrap(error).Message}");
        }
        if (socket.State != WebSocketState.Open)
        {
            socket.Dispose();
            throw new InvalidOperationException("信令握手未完成");
        }
        var client = new WsClient(socket);
        var thread = new Thread(client.ReceiveLoop) { IsBackground = true, Name = "ws-receive" };
        thread.Start();
        return client;
    }

    private static Exception Unwrap(Exception error) =>
        error is AggregateException aggregate && aggregate.InnerException != null
            ? aggregate.InnerException
            : error;

    private void ReceiveLoop()
    {
        var buffer = new byte[16 * 1024];
        var builder = new StringBuilder();
        try
        {
            while (_socket.State == WebSocketState.Open)
            {
                var result = _socket
                    .ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    var code = _socket.CloseStatus.HasValue ? (int)_socket.CloseStatus.Value : 0;
                    _closeReason = $"{code} {_socket.CloseStatusDescription}".Trim();
                    _closed = true;
                    return;
                }
                builder.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                if (result.EndOfMessage)
                {
                    _messages.Enqueue(builder.ToString());
                    builder.Clear();
                }
            }
        }
        catch (Exception error)
        {
            _closeReason = Unwrap(error).Message;
        }
        _closed = true;
    }

    /// <summary>取走当前已到达的文本消息，并返回连接是否已关闭。</summary>
    public (List<string> messages, bool closed) Poll()
    {
        var messages = new List<string>();
        while (_messages.TryDequeue(out var message))
        {
            messages.Add(message);
        }
        return (messages, _closed);
    }

    public void SendText(string text)
    {
        lock (_sendLock)
        {
            if (_socket.State != WebSocketState.Open)
            {
                throw new InvalidOperationException("信令连接已关闭");
            }
            _socket
                .SendAsync(
                    new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)),
                    WebSocketMessageType.Text,
                    true,
                    CancellationToken.None)
                .Wait(TimeSpan.FromSeconds(5));
        }
    }

    public void Dispose()
    {
        try
        {
            _socket.Dispose();
        }
        catch
        {
            // ignore
        }
    }
}

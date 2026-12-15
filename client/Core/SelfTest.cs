using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace RemoterClient3.Core;

/// <summary>无界面自检：--selftest 覆盖控制面，--e2e 覆盖完整直连数据面。</summary>
public static class SelfTest
{
    public static bool Run(string server)
    {
        var endpoint = Endpoint.Parse(server);
        Console.WriteLine($"[selftest] 解析服务地址: {endpoint.Display}");

        var anonymous = new Api(endpoint);
        var health = anonymous.Healthz();
        Console.WriteLine(
            $"[selftest] healthz ok: version={health.Version} protocol={health.ProtocolVersion} online={health.Online}");

        var name = $"client3-selftest-{Environment.ProcessId}";
        var registration = anonymous.Register(name);
        Console.WriteLine(
            $"[selftest] 注册成功: number={registration.Device.Number} device={registration.Device.Id}");

        var token = $"{registration.Device.Id}.{registration.Device.Secret}";
        var api = new Api(endpoint, token);
        var me = api.Me();
        if (me.Number != registration.Device.Number)
        {
            throw new InvalidOperationException("设备信息与注册结果不一致");
        }
        Console.WriteLine($"[selftest] /devices/me ok: {me.Name}");

        using var client = WsClient.Connect(endpoint, "/ws/signal", token);
        Console.WriteLine("[selftest] WebSocket 信令握手成功");
        Thread.Sleep(150);
        var (messages, closed) = client.Poll();
        Console.WriteLine(
            $"[selftest] 接收 {messages.Count} 条信令消息，连接{(closed ? "已关闭" : "保持打开")}");
        if (closed)
        {
            throw new InvalidOperationException(client.CloseReason);
        }

        var trusts = api.Trusts();
        Console.WriteLine($"[selftest] /trusts ok: {trusts.Count} 条");

        api.RevokeDevice();
        Console.WriteLine("[selftest] 已吊销测试设备");
        return true;
    }

    public static bool RunE2E(string server)
    {
        var endpoint = Endpoint.Parse(server);
        Console.WriteLine($"[e2e] 服务地址: {endpoint.Display}");

        var (aId, aToken, aNumber, aName) = Register(endpoint, "client3-e2e-A");
        var (bId, bToken, bNumber, bName) = Register(endpoint, "client3-e2e-B");
        Console.WriteLine($"[e2e] A={aNumber} B={bNumber}");

        var aApi = new Api(endpoint, aToken);
        var bApi = new Api(endpoint, bToken);

        var code = aApi.CreatePairCode();
        var redeemed = bApi.RedeemPairCode(code.Code);
        Console.WriteLine($"[e2e] 配对完成: {redeemed.Peer.Name}");
        var aPairKey = aApi.Trusts().First(trust => trust.DeviceId == bId).PairKey;
        var bPairKey = bApi.Trusts().First(trust => trust.DeviceId == aId).PairKey;

        using var wsA = WsClient.Connect(endpoint, "/ws/signal", aToken);
        using var wsB = WsClient.Connect(endpoint, "/ws/signal", bToken);
        Console.WriteLine("[e2e] 双方信令已连接");

        var ticket = aApi.CreateSession(bId);
        var requestPayload = JsonSerializer.Serialize(
            new
            {
                sessionId = ticket.SessionId,
                ticket = ticket.Ticket,
                mode = "attended",
                permissions = new[] { "view", "control", "clipboard" },
                transport = "native-tcp-v1",
                name = aName,
                number = aNumber,
            });
        var requestSignal = SignalingProtocol.Build(
            aId, bId, "connect.request", requestPayload, Key(aPairKey), 1);
        wsA.SendText(SignalingProtocol.Serialize(requestSignal));
        Console.WriteLine("[e2e] A 已发送 connect.request");

        var seenB = new MessageIdCache();
        var incoming = WaitSignal(wsB, "connect.request", TimeSpan.FromSeconds(6));
        if (!SignalingProtocol.Validate(incoming, seenB, Key(bPairKey), out var error))
        {
            throw new InvalidOperationException($"B 验证 connect.request 签名失败: {error}");
        }
        using var requestDocument = JsonDocument.Parse(incoming.Payload);
        var sessionId = requestDocument.RootElement.TryGetProperty("sessionId", out var sessionValue)
            ? sessionValue.GetString() ?? ""
            : "";
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var linkToken = Util.RandomToken() + Util.RandomToken();
        var acceptPayload = JsonSerializer.Serialize(
            new
            {
                sessionId,
                transport = "native-tcp-v1",
                token = linkToken,
                endpoints = new[] { new { host = "127.0.0.1", port } },
                mode = "attended",
                permissions = new[] { "view", "control", "clipboard" },
                name = bName,
                number = bNumber,
            });
        var acceptSignal = SignalingProtocol.Build(
            bId, aId, "connect.accept", acceptPayload, Key(bPairKey), 2);
        wsB.SendText(SignalingProtocol.Serialize(acceptSignal));
        Console.WriteLine($"[e2e] B 已回复 connect.accept，端口 {port}");

        var aView = new SessionView { Role = SessionRole.Controller, SessionId = sessionId };
        var bView = new SessionView { Role = SessionRole.Controlled, SessionId = sessionId };
        var aStop = new CancellationTokenSource();
        var bStop = new CancellationTokenSource();
        var aEvents = new System.Collections.Concurrent.ConcurrentQueue<LinkEvent>();
        var bEvents = new System.Collections.Concurrent.ConcurrentQueue<LinkEvent>();

        var bConfig = new LinkConfig
        {
            Role = SessionRole.Controlled,
            SessionId = sessionId,
            PeerId = aId,
            Token = linkToken,
            LocalDeviceId = bId,
            LocalName = bName,
            View = bView,
            Events = bEvents.Enqueue,
            Notify = (_, _, _) => { },
            Stop = bStop.Token,
        };
        new Thread(() => DataChannel.Accept(listener, bConfig))
        {
            IsBackground = true,
            Name = "e2e-accept",
        }.Start();

        var seenA = new MessageIdCache();
        var accepted = WaitSignal(wsA, "connect.accept", TimeSpan.FromSeconds(6));
        if (!SignalingProtocol.Validate(accepted, seenA, Key(aPairKey), out error))
        {
            throw new InvalidOperationException($"A 验证 connect.accept 签名失败: {error}");
        }
        using var acceptDocument = JsonDocument.Parse(accepted.Payload);
        var acceptRoot = acceptDocument.RootElement;
        var token = acceptRoot.GetProperty("token").GetString() ?? "";
        var first = acceptRoot.GetProperty("endpoints")[0];
        var host = first.GetProperty("host").GetString() ?? "127.0.0.1";
        var targetPort = first.GetProperty("port").GetUInt16();
        if (token.Length == 0 || targetPort == 0)
        {
            throw new InvalidOperationException("connect.accept 端点信息不完整");
        }

        var aConfig = new LinkConfig
        {
            Role = SessionRole.Controller,
            SessionId = sessionId,
            PeerId = bId,
            Token = token,
            LocalDeviceId = aId,
            LocalName = aName,
            View = aView,
            Events = aEvents.Enqueue,
            Notify = (_, _, _) => { },
            Stop = aStop.Token,
        };
        new Thread(() => DataChannel.Connect(new[] { new LinkEndpoint(host, targetPort) }, aConfig))
        {
            IsBackground = true,
            Name = "e2e-connect",
        }.Start();

        Outbox? aOutbox = null;
        Outbox? bOutbox = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && (aOutbox == null || bOutbox == null))
        {
            while (aEvents.TryDequeue(out var aEvent))
            {
                switch (aEvent.Kind)
                {
                    case LinkEvent.Ready:
                        aOutbox = aEvent.Outbox;
                        break;
                    case LinkEvent.Failed:
                        throw new InvalidOperationException($"A 直连失败: {aEvent.Detail}");
                    case LinkEvent.Closed:
                        throw new InvalidOperationException($"A 直连断开: {aEvent.Detail}");
                }
            }
            while (bEvents.TryDequeue(out var bEvent))
            {
                switch (bEvent.Kind)
                {
                    case LinkEvent.Ready:
                        bOutbox = bEvent.Outbox;
                        break;
                    case LinkEvent.Failed:
                        throw new InvalidOperationException($"B 直连失败: {bEvent.Detail}");
                    case LinkEvent.Closed:
                        throw new InvalidOperationException($"B 直连断开: {bEvent.Detail}");
                }
            }
            Thread.Sleep(20);
        }
        if (aOutbox == null || bOutbox == null)
        {
            throw new InvalidOperationException("直连未就绪");
        }
        Console.WriteLine("[e2e] 直连握手完成（native TCP 多通道）");

        aOutbox.SendTrusted(Channels.Control, ControlMsg.Ping(Util.NowMillis()));

        var monitor = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        var gotFrame = false;
        var gotPong = false;
        var rtt = 0;
        var cursorScreen = (0, 0);
        while (DateTime.UtcNow < monitor)
        {
            lock (aView.Sync)
            {
                gotFrame = aView.Frame is { Width: > 0, Height: > 0 };
                gotPong = aView.PongAtMs > 0;
                rtt = aView.Rtt;
                cursorScreen = (aView.Cursor.ScreenWidth, aView.Cursor.ScreenHeight);
            }
            if (gotFrame && gotPong && cursorScreen.Item1 > 0)
            {
                break;
            }
            Thread.Sleep(40);
        }
        if (!gotFrame)
        {
            throw new InvalidOperationException("未在超时内收到远程画面帧");
        }
        if (!gotPong)
        {
            throw new InvalidOperationException("控制通道心跳未收到 pong");
        }
        Console.WriteLine($"[e2e] 已收到画面帧，RTT≈{rtt}ms，光标通道 {cursorScreen.Item1}x{cursorScreen.Item2}");

        // 输入通道：主控端发 Move，主控端收到的光标位置应跟随变化
        float startX;
        float startY;
        lock (aView.Sync)
        {
            startX = aView.Cursor.X;
            startY = aView.Cursor.Y;
        }
        var targetX = startX > 0.5f ? 0.15f : 0.85f;
        var targetY = startY > 0.5f ? 0.15f : 0.85f;
        aOutbox.SendInput(InputEvent.Move(targetX, targetY));
        var inputDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        var moved = false;
        while (DateTime.UtcNow < inputDeadline)
        {
            lock (aView.Sync)
            {
                moved = Math.Abs(aView.Cursor.X - targetX) < 0.2f &&
                        Math.Abs(aView.Cursor.Y - targetY) < 0.2f;
            }
            if (moved)
            {
                break;
            }
            Thread.Sleep(50);
        }
        if (!moved)
        {
            throw new InvalidOperationException("输入注入后光标位置未跟随变化");
        }
        Console.WriteLine("[e2e] 输入注入验证通过（Move → SetCursorPos → 光标通道回传）");

        aStop.Cancel();
        bStop.Cancel();
        Thread.Sleep(150);
        aApi.CloseSession(ticket.SessionId);
        aApi.RevokeDevice();
        bApi.RevokeDevice();
        Console.WriteLine("[e2e] 清理完成");
        return true;
    }

    private static byte[] Key(string pairKey) =>
        Util.HexDecode(pairKey) ?? throw new InvalidOperationException("配对密钥格式无效");

    private static (string id, string token, string number, string name) Register(Endpoint endpoint, string label)
    {
        var name = $"{label}-{Environment.ProcessId}";
        var registration = new Api(endpoint).Register(name);
        return (
            registration.Device.Id,
            $"{registration.Device.Id}.{registration.Device.Secret}",
            registration.Device.Number,
            registration.Device.Name);
    }

    private static Signal WaitSignal(WsClient client, string type, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var (messages, closed) = client.Poll();
            foreach (var message in messages)
            {
                var signal = SignalingProtocol.Parse(message);
                if (signal != null && signal.Type == type)
                {
                    return signal;
                }
            }
            if (closed)
            {
                throw new InvalidOperationException($"信令连接关闭: {client.CloseReason}");
            }
            Thread.Sleep(15);
        }
        throw new TimeoutException($"等待 {type} 超时");
    }
}

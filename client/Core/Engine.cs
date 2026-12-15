using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RemoterClient3.Native;

namespace RemoterClient3.Core;

/// <summary>引擎线程：注册 / 配对 / 会话票据 / WebSocket 信令 / 直连数据面编排。</summary>
public sealed class Engine
{
    private sealed class EngineSession
    {
        public SessionRole Role;
        public string SessionId = "";
        public string PeerId = "";
        public string PairKey = "";
        public string Token = "";
        public int VideoPreset = 2;
        public Outbox? Outbox;
        public readonly CancellationTokenSource Stop = new();
        public DateTime Started = DateTime.UtcNow;
        public DateTime PingAt = DateTime.UtcNow.AddSeconds(1);
        public SessionView View = new();
    }

    private sealed class PendingIncoming
    {
        public Signal Signal = new();
        public string Payload = "";
        public string PairKey = "";
    }

    private readonly object _lock = new();
    private readonly AppState _state = new();
    private readonly ConcurrentQueue<EngineCommand> _commands = new();
    private readonly ConcurrentQueue<LinkEvent> _events = new();
    private readonly MessageIdCache _seen = new();

    private Identity? _identity;
    private Endpoint? _base;
    private WsClient? _ws;
    private DateTime _reconnectAt = DateTime.UtcNow;
    private int _reconnectDelay = 1;
    private DateTime _nextHeartbeat = DateTime.UtcNow.AddSeconds(20);
    private DateTime _nextRefresh = DateTime.UtcNow.AddSeconds(20);
    private DateTime _lastRefresh = DateTime.MinValue;
    private PendingIncoming? _pending;
    private EngineSession? _session;
    private long _idCounter;
    private Thread? _thread;
    private volatile bool _shutdown;

    public Engine()
    {
        Settings = AppSettings.Load();
        Bootstrap();
    }

    /// <summary>本机设置（画面清晰度等），会话建立时下发到数据面。</summary>
    public AppSettings Settings { get; }

    public T WithState<T>(Func<AppState, T> handler)
    {
        lock (_lock)
        {
            return handler(_state);
        }
    }

    public void Enqueue(EngineCommand command) => _commands.Enqueue(command);

    /// <summary>界面线程直接投递输入事件，避免经由命令队列带来的额外延迟。</summary>
    public void SendInput(InputEvent input) => _session?.Outbox?.SendInput(input);

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "engine" };
        _thread.Start();
    }

    public void Shutdown()
    {
        _shutdown = true;
        _commands.Enqueue(new ShutdownCommand());
        _thread?.Join(TimeSpan.FromSeconds(2));
    }

    private void Bootstrap()
    {
        var identity = Identity.Load();
        if (identity == null)
        {
            return;
        }
        _identity = identity;
        try
        {
            _base = Endpoint.Parse(identity.ServerUrl);
        }
        catch (ArgumentException)
        {
            _base = null;
        }
        lock (_lock)
        {
            _state.Identity = identity;
            _state.ServerUrl = identity.ServerUrl;
            _state.Status = SignalStatus.Connecting;
        }
    }

    private void Run()
    {
        while (!_shutdown)
        {
            try
            {
                DrainCommands();
                TickSignaling();
                DrainEvents();
                Periodic();
            }
            catch (Exception error)
            {
                Util.LogError(error);
            }
            Thread.Sleep(8);
        }
        FinishSession("shutdown", true);
        _ws?.Dispose();
    }

    // ------------------------------------------------------------- 命令

    private void DrainCommands()
    {
        while (_commands.TryDequeue(out var command))
        {
            try
            {
                HandleCommand(command);
            }
            catch (Exception error)
            {
                Util.LogError(error);
                Toast(ToastKind.Error, "操作失败", error.Message);
            }
        }
    }

    private void HandleCommand(EngineCommand command)
    {
        switch (command)
        {
            case RegisterCommand register:
                Register(register.ServerUrl, register.Name);
                break;
            case ChangeServerCommand change:
                ChangeServer(change.ServerUrl);
                break;
            case RenameCommand rename:
                Rename(rename.Name);
                break;
            case RefreshCommand:
                Refresh(true);
                break;
            case LookupCommand lookup:
                Lookup(lookup.Number);
                break;
            case CreatePairCodeCommand:
                CreatePairCode();
                break;
            case RedeemCodeCommand redeem:
                RedeemCode(redeem.Code);
                break;
            case RevokeTrustCommand revoke:
                RevokeTrust(revoke.PeerId);
                break;
            case RevokeDeviceCommand:
                RevokeDevice();
                break;
            case StartSessionCommand start:
                StartSession(start.PeerId);
                break;
            case EndSessionCommand:
                FinishSession("closed-by-user", true);
                break;
            case SendClipboardCommand:
                SendClipboard();
                break;
            case UpdateVideoSettingsCommand updateVideo:
                Settings.VideoPreset = Math.Clamp(updateVideo.Preset, 0, 4);
                Settings.Save();
                Toast(
                    ToastKind.Ok,
                    "画面清晰度已更新",
                    $"{AppSettings.PresetName(Settings.VideoPreset)}（下一次会话生效）");
                break;
            case ShutdownCommand:
                _shutdown = true;
                break;
        }
    }

    private Api? Api()
    {
        if (_base == null || _identity == null)
        {
            return null;
        }
        return new Api(_base, _identity.Token);
    }

    private void Register(string serverUrl, string name)
    {
        Endpoint endpoint;
        try
        {
            endpoint = Endpoint.Parse(serverUrl);
        }
        catch (ArgumentException error)
        {
            Toast(ToastKind.Error, "服务地址无效", error.Message);
            return;
        }
        lock (_lock)
        {
            _state.Busy = true;
            _state.ServerUrl = endpoint.Display;
        }
        try
        {
            var result = new Api(endpoint).Register(name);
            var identity = new Identity
            {
                DeviceId = result.Device.Id,
                Number = result.Device.Number,
                Secret = result.Device.Secret,
                Name = result.Device.Name,
                Platform = "windows",
                ServerUrl = endpoint.Display,
            };
            identity.Save();
            _base = endpoint;
            _identity = identity;
            lock (_lock)
            {
                _state.Identity = identity;
                _state.ServerUrl = endpoint.Display;
                _state.Busy = false;
                _state.Status = SignalStatus.Connecting;
                _state.ProtocolVersion = Math.Max(1, result.ProtocolVersion);
            }
            Toast(
                ToastKind.Ok,
                "设备已注册",
                $"编号 {Util.DisplayNumber(identity.Number)}");
            DisconnectWs();
            _reconnectAt = DateTime.UtcNow;
            _reconnectDelay = 1;
            Refresh(false);
        }
        catch (ApiError error)
        {
            lock (_lock)
            {
                _state.Busy = false;
            }
            Toast(ToastKind.Error, "注册失败", error.Message);
        }
    }

    private void ChangeServer(string url)
    {
        Endpoint endpoint;
        try
        {
            endpoint = Endpoint.Parse(url);
        }
        catch (ArgumentException error)
        {
            Toast(ToastKind.Error, "服务地址无效", error.Message);
            return;
        }
        _base = endpoint;
        if (_identity != null)
        {
            _identity.ServerUrl = endpoint.Display;
            _identity.Save();
        }
        lock (_lock)
        {
            _state.ServerUrl = endpoint.Display;
            _state.Status = SignalStatus.Connecting;
        }
        DisconnectWs();
        _reconnectAt = DateTime.UtcNow;
        _reconnectDelay = 1;
        Refresh(false);
        Toast(ToastKind.Ok, "服务地址已更新", endpoint.Display);
    }

    private void Rename(string name)
    {
        var api = Api();
        if (api == null)
        {
            return;
        }
        try
        {
            var device = api.Rename(name);
            if (_identity != null)
            {
                _identity.Name = device.Name;
                _identity.Save();
            }
            lock (_lock)
            {
                if (_state.Identity != null)
                {
                    _state.Identity.Name = device.Name;
                }
            }
            Toast(ToastKind.Ok, "设备名称已更新", device.Name);
        }
        catch (ApiError error)
        {
            Toast(ToastKind.Error, "更新名称失败", error.Message);
        }
    }

    private void Refresh(bool notify)
    {
        var api = Api();
        if (api == null)
        {
            return;
        }
        try
        {
            var health = api.Healthz();
            lock (_lock)
            {
                _state.ProtocolVersion = Math.Max(1, health.ProtocolVersion);
                _state.Health = health;
            }
        }
        catch (ApiError)
        {
            // 健康检查失败不影响后续请求
        }
        try
        {
            var trusts = api.Trusts();
            lock (_lock)
            {
                _state.Trusts = trusts;
            }
        }
        catch (ApiError error)
        {
            if (error.Status is 401 or 403)
            {
                Toast(ToastKind.Warn, "设备凭据失效", error.Message);
            }
        }
        _lastRefresh = DateTime.UtcNow;
        if (notify)
        {
            Util.Trace("state-refreshed");
        }
    }

    private void Lookup(string number)
    {
        var cleaned = new string(number.Where(char.IsAsciiDigit).ToArray());
        if (cleaned.Length != 9)
        {
            lock (_lock)
            {
                _state.Lookup = null;
                _state.LookupError = "请输入 9 位设备编号";
            }
            return;
        }
        var api = Api();
        if (api == null)
        {
            return;
        }
        try
        {
            var device = api.Lookup(cleaned);
            lock (_lock)
            {
                _state.Lookup = device;
                _state.LookupError = "";
            }
        }
        catch (ApiError error)
        {
            lock (_lock)
            {
                _state.Lookup = null;
                _state.LookupError = error.Message;
            }
        }
    }

    private void CreatePairCode()
    {
        var api = Api();
        if (api == null)
        {
            return;
        }
        try
        {
            var code = api.CreatePairCode();
            lock (_lock)
            {
                _state.PairCode = code;
                _state.PairError = "";
            }
        }
        catch (ApiError error)
        {
            lock (_lock)
            {
                _state.PairError = error.Message;
            }
        }
    }

    private void RedeemCode(string code)
    {
        var api = Api();
        if (api == null)
        {
            return;
        }
        try
        {
            var result = api.RedeemPairCode(code);
            lock (_lock)
            {
                _state.PairError = "";
            }
            Refresh(false);
            Toast(ToastKind.Ok, "配对完成", result.Peer.Name);
        }
        catch (ApiError error)
        {
            lock (_lock)
            {
                _state.PairError = error.Message;
            }
        }
    }

    private void RevokeTrust(string peerId)
    {
        var api = Api();
        if (api == null)
        {
            return;
        }
        try
        {
            api.RevokeTrust(peerId);
            Refresh(false);
            Toast(ToastKind.Ok, "已撤销信任", peerId);
        }
        catch (ApiError error)
        {
            Toast(ToastKind.Error, "撤销失败", error.Message);
        }
    }

    private void RevokeDevice()
    {
        var api = Api();
        if (api != null)
        {
            try
            {
                api.RevokeDevice();
            }
            catch (ApiError error)
            {
                Toast(ToastKind.Error, "吊销失败", error.Message);
                return;
            }
        }
        FinishSession("device-revoked", false);
        DisconnectWs();
        Identity.Clear();
        _identity = null;
        _base = null;
        lock (_lock)
        {
            _state.Identity = null;
            _state.Trusts.Clear();
            _state.Lookup = null;
            _state.PairCode = null;
            _state.Status = SignalStatus.Offline;
            _state.SignalDetail = "";
            _state.Busy = false;
        }
        Toast(ToastKind.Warn, "设备已吊销", "请重新注册设备并完成配对");
    }

    private void SendClipboard()
    {
        var text = ClipboardSync.ReadText();
        if (text == null)
        {
            Toast(ToastKind.Warn, "剪贴板为空", "当前剪贴板没有文本");
            return;
        }
        var outbox = _session?.Outbox;
        if (outbox == null)
        {
            return;
        }
        outbox.SendClipboard(text);
        Toast(ToastKind.Ok, "剪贴板已发送到对端", $"{text.Length} 个字符");
    }

    // ------------------------------------------------------------- 会话

    private void StartSession(string peerId)
    {
        if (_session != null)
        {
            Toast(ToastKind.Warn, "已有进行中的会话", "请先结束当前远程连接");
            return;
        }
        var api = Api();
        var identity = _identity;
        if (api == null || identity == null)
        {
            Toast(ToastKind.Warn, "信令未连接", "请检查寻址服务");
            return;
        }
        TrustView? trust = null;
        lock (_lock)
        {
            trust = _state.Trusts.FirstOrDefault(item => item.DeviceId == peerId);
        }
        if (trust == null)
        {
            Toast(ToastKind.Warn, "尚未建立信任", "请先完成配对");
            return;
        }
        try
        {
            var ticket = api.CreateSession(peerId);
            var payload = JsonSerializer.Serialize(
                new
                {
                    sessionId = ticket.SessionId,
                    ticket = ticket.Ticket,
                    mode = "attended",
                    permissions = new[] { "view", "control", "clipboard" },
                    transport = "native-tcp-v1",
                    name = identity.Name,
                    number = identity.Number,
                    videoPreset = Settings.VideoPreset,
                });
            if (!SendSignal("connect.request", peerId, payload, ticket.PairKey))
            {
                return;
            }
            var session = new EngineSession
            {
                Role = SessionRole.Controller,
                SessionId = ticket.SessionId,
                PeerId = peerId,
                PairKey = ticket.PairKey,
                VideoPreset = Settings.VideoPreset,
            };
            session.View.SessionId = ticket.SessionId;
            session.View.PeerName = trust.Name;
            session.View.PeerNumber = trust.Number;
            session.View.Role = SessionRole.Controller;
            session.View.StatusText = "已发送连接请求 · 等待对方接受";
            session.View.StartedMs = Util.NowMillis();
            _session = session;
            lock (_lock)
            {
                _state.Session = session.View;
            }
            Toast(ToastKind.Ok, "已发送连接请求", $"等待 {trust.Name} 接受");
        }
        catch (ApiError error)
        {
            Toast(ToastKind.Error, "发起连接失败", error.Message);
        }
    }

    private void AcceptIncoming()
    {
        var pending = _pending;
        if (pending == null)
        {
            return;
        }
        _pending = null;
        var peerId = pending.Signal.From;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(pending.Payload);
        }
        catch (JsonException)
        {
            return;
        }
        using (document)
        {
            var payload = document.RootElement;
            var peerName = payload.TryGetProperty("name", out var nameValue)
                ? nameValue.GetString() ?? "对端设备"
                : "对端设备";
            var peerNumber = payload.TryGetProperty("number", out var numberValue)
                ? numberValue.GetString() ?? ""
                : "";
            TcpListener listener;
            try
            {
                listener = new TcpListener(IPAddress.Any, 0);
                listener.Start();
            }
            catch (Exception error)
            {
                Toast(ToastKind.Error, "无法监听直连端口", error.Message);
                RejectIncoming(peerId, pending.PairKey, "bind-failed");
                return;
            }
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var token = Util.RandomToken();
            var endpoints = LocalEndpoints(port);
            var sessionId = payload.TryGetProperty("sessionId", out var sessionValue)
                ? sessionValue.GetString() ?? ""
                : "";
            var mode = payload.TryGetProperty("mode", out var modeValue)
                ? modeValue.GetString() ?? "attended"
                : "attended";
            var permissions = payload.TryGetProperty("permissions", out var permissionsValue)
                ? permissionsValue.GetRawText()
                : "[\"view\",\"control\",\"clipboard\"]";
            var videoPreset = payload.TryGetProperty("videoPreset", out var presetValue) &&
                              presetValue.TryGetInt32(out var presetNumber)
                ? Math.Clamp(presetNumber, 0, 4)
                : Settings.VideoPreset;
            var identity = _identity ?? new Identity
            {
                DeviceId = "dev_native",
                Number = "000000000",
                Name = "本机",
            };

            var view = new SessionView
            {
                Role = SessionRole.Controlled,
                SessionId = sessionId,
                PeerName = peerName,
                PeerNumber = peerNumber,
                StatusText = "已接受请求 · 等待主控端建立直连",
                StartedMs = Util.NowMillis(),
            };
            var session = new EngineSession
            {
                Role = SessionRole.Controlled,
                SessionId = sessionId,
                PeerId = peerId,
                PairKey = pending.PairKey,
                Token = token,
                VideoPreset = videoPreset,
                View = view,
            };
            _session = session;
            lock (_lock)
            {
                _state.Session = view;
            }

            var acceptPayload = $"{{\"sessionId\":{JsonSerializer.Serialize(sessionId)},\"transport\":\"native-tcp-v1\",\"token\":{JsonSerializer.Serialize(token)},\"endpoints\":{JsonSerializer.Serialize(endpoints)},\"mode\":{JsonSerializer.Serialize(mode)},\"permissions\":{permissions},\"name\":{JsonSerializer.Serialize(identity.Name)},\"number\":{JsonSerializer.Serialize(identity.Number)}}}";
            if (!SendSignal("connect.accept", peerId, acceptPayload, pending.PairKey))
            {
                FinishSession("accept-failed", false);
                return;
            }

            var config = new LinkConfig
            {
                Role = SessionRole.Controlled,
                SessionId = sessionId,
                PeerId = peerId,
                Token = token,
                LocalDeviceId = identity.DeviceId,
                LocalName = identity.Name,
                View = view,
                Events = _events.Enqueue,
                Notify = Toast,
                VideoPreset = session.VideoPreset,
                Stop = session.Stop.Token,
            };
            var thread = new Thread(() => DataChannel.Accept(listener, config))
            {
                IsBackground = true,
                Name = "link-accept",
            };
            thread.Start();
            Toast(ToastKind.Ok, "已接受远程请求", peerName);
        }
    }

    private static List<object> LocalEndpoints(int port)
    {
        var hosts = new List<string> { "127.0.0.1" };
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect("8.8.8.8", 80);
            if (socket.LocalEndPoint is IPEndPoint address)
            {
                var ip = address.Address.ToString();
                if (!hosts.Contains(ip))
                {
                    hosts.Add(ip);
                }
            }
        }
        catch
        {
            // 无外网时只提供回环端点
        }
        return hosts.Select(host => (object)new { host, port }).ToList();
    }

    private void RejectIncoming(string peerId, string pairKey, string reason)
    {
        var payload = JsonSerializer.Serialize(new { reason });
        SendSignal("connect.reject", peerId, payload, pairKey);
    }

    private void FinishSession(string reason, bool notifyPeer)
    {
        var session = _session;
        _pending = null;
        if (session == null)
        {
            return;
        }
        _session = null;
        Util.Trace($"session-end role={session.Role} reason={reason}");
        session.Stop.Cancel();
        session.Outbox?.SendBye(reason);
        if (notifyPeer && _ws != null)
        {
            var payload = JsonSerializer.Serialize(new { sessionId = session.SessionId, reason });
            SendSignal("bye", session.PeerId, payload, session.PairKey);
        }
        lock (_lock)
        {
            _state.Session = null;
        }
    }

    // ------------------------------------------------------------- 数据面事件

    private void DrainEvents()
    {
        while (_events.TryDequeue(out var linkEvent))
        {
            switch (linkEvent.Kind)
            {
                case LinkEvent.Ready:
                {
                    var session = _session;
                    if (session == null)
                    {
                        linkEvent.Outbox?.SendBye("stale-link");
                        continue;
                    }
                    if (session.Role != linkEvent.Role)
                    {
                        linkEvent.Outbox?.SendBye("role-mismatch");
                        continue;
                    }
                    session.Outbox = linkEvent.Outbox;
                    lock (session.View.Sync)
                    {
                        session.View.Connected = true;
                        session.View.InputEnabled = session.Role == SessionRole.Controller;
                        session.View.StartedMs = Util.NowMillis();
                        session.View.StatusText = session.Role == SessionRole.Controller
                            ? "已连接 · 正在控制对端"
                            : "本机被控中";
                    }
                    Util.Trace($"link-ready role={session.Role}");
                    break;
                }
                case LinkEvent.Failed:
                    Util.Trace($"link-failed {linkEvent.Detail}");
                    if (_session != null)
                    {
                        Toast(ToastKind.Error, "建立直连失败", linkEvent.Detail);
                        FinishSession("link-failed", true);
                    }
                    break;
                case LinkEvent.Closed:
                    Util.Trace($"link-closed {linkEvent.Detail}");
                    if (_session != null)
                    {
                        Toast(ToastKind.Warn, "远程连接已断开", linkEvent.Detail);
                        FinishSession("link-lost", true);
                    }
                    break;
            }
        }
    }

    // ------------------------------------------------------------- 信令

    private void TickSignaling()
    {
        if (_identity == null)
        {
            return;
        }
        if (_ws == null)
        {
            if (DateTime.UtcNow < _reconnectAt)
            {
                return;
            }
            if (_base == null)
            {
                return;
            }
            lock (_lock)
            {
                _state.Status = SignalStatus.Connecting;
                _state.SignalDetail = "";
            }
            try
            {
                _ws = WsClient.Connect(_base, "/ws/signal", _identity.Token);
                _reconnectDelay = 1;
                lock (_lock)
                {
                    _state.Status = SignalStatus.Online;
                    _state.SignalDetail = "";
                }
                Refresh(false);
            }
            catch (Exception error)
            {
                lock (_lock)
                {
                    _state.Status = SignalStatus.Offline;
                    _state.SignalDetail = error.Message;
                }
                _reconnectAt = DateTime.UtcNow.AddSeconds(_reconnectDelay);
                _reconnectDelay = Math.Min(_reconnectDelay * 2, 15);
            }
            return;
        }

        var ws = _ws;
        if (ws == null)
        {
            return;
        }
        var (messages, closed) = ws.Poll();
        foreach (var message in messages)
        {
            try
            {
                HandleSignalText(message);
            }
            catch (Exception error)
            {
                Util.LogError(error);
            }
        }
        if (!closed)
        {
            return;
        }
        var closeReason = ws.CloseReason;
        _ws = null;
        ws.Dispose();
        var revoked = closeReason.Contains("4403", StringComparison.Ordinal);
        lock (_lock)
        {
            _state.Status = SignalStatus.Offline;
            _state.SignalDetail = closeReason;
        }
        if (revoked)
        {
            Toast(ToastKind.Error, "设备已吊销", "请重新注册设备");
        }
        _reconnectAt = DateTime.UtcNow.AddSeconds(Math.Max(_reconnectDelay, 1));
        _reconnectDelay = Math.Min(_reconnectDelay * 2, 15);
    }

    private void HandleSignalText(string text)
    {
        var signal = SignalingProtocol.Parse(text);
        if (signal == null)
        {
            return;
        }
        if (signal.From == "server")
        {
            HandleServerSignal(signal);
        }
        else
        {
            HandlePeerSignal(signal);
        }
    }

    private void HandleServerSignal(Signal signal)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(signal.Payload);
        }
        catch (JsonException)
        {
            return;
        }
        using (document)
        {
            var payload = document.RootElement;
            switch (signal.Type)
            {
                case "presence":
                {
                    var kind = payload.TryGetProperty("kind", out var kindValue)
                        ? kindValue.GetString()
                        : "";
                    if (kind is "update" or "snapshot" &&
                        (DateTime.UtcNow - _lastRefresh).TotalSeconds > 1)
                    {
                        Refresh(false);
                    }
                    break;
                }
                case "bye":
                {
                    var sessionId = payload.TryGetProperty("sessionId", out var idValue)
                        ? idValue.GetString()
                        : null;
                    var reason = payload.TryGetProperty("reason", out var reasonValue)
                        ? reasonValue.GetString() ?? "bye"
                        : "bye";
                    var session = _session;
                    var matches = session != null &&
                                  (sessionId == null || sessionId == session.SessionId);
                    if (matches)
                    {
                        Toast(ToastKind.Warn, "会话已结束", reason);
                        FinishSession(reason, false);
                    }
                    break;
                }
                case "error":
                {
                    var code = payload.TryGetProperty("code", out var codeValue)
                        ? codeValue.GetString() ?? "E_SIGNAL"
                        : "E_SIGNAL";
                    var detail = payload.TryGetProperty("detail", out var detailValue)
                        ? detailValue.GetString() ?? "信令错误"
                        : "信令错误";
                    Toast(ToastKind.Warn, "信令服务提示", $"{detail}（{code}）");
                    break;
                }
            }
        }
    }

    private void HandlePeerSignal(Signal signal)
    {
        switch (signal.Type)
        {
            case "connect.request":
                HandleConnectRequest(signal);
                break;
            case "connect.accept":
                HandleConnectAccept(signal);
                break;
            case "connect.reject":
            {
                var session = _session;
                if (session == null ||
                    session.Role != SessionRole.Controller ||
                    session.PeerId != signal.From)
                {
                    return;
                }
                var reason = PayloadString(signal.Payload, "reason") ?? "rejected";
                Toast(ToastKind.Warn, "对方拒绝了连接", reason);
                FinishSession("rejected", false);
                break;
            }
            case "bye":
            {
                var session = _session;
                if (session == null || session.PeerId != signal.From)
                {
                    return;
                }
                var reason = PayloadString(signal.Payload, "reason") ?? "bye";
                Toast(ToastKind.Warn, "对方结束了会话", reason);
                FinishSession(reason, false);
                break;
            }
            case "sdp.offer":
            case "sdp.answer":
            case "ice.candidate":
            {
                var session = _session;
                if (session != null && session.PeerId == signal.From && session.Outbox == null)
                {
                    Toast(
                        ToastKind.Error,
                        "对端使用 WebRTC 数据通道",
                        "原生客户端只接受 native-tcp-v1 直连端点");
                    FinishSession("webrtc-unsupported", true);
                }
                break;
            }
        }
    }

    private void HandleConnectRequest(Signal signal)
    {
        var pairKey = WithState(state => state.TrustPairKey(signal.From));
        if (pairKey == null)
        {
            Toast(ToastKind.Warn, "收到未配对设备的连接请求", signal.From);
            return;
        }
        if (!VerifySignal(signal, pairKey))
        {
            Toast(ToastKind.Warn, "连接请求签名无效", signal.From);
            return;
        }
        if (_session != null || _pending != null)
        {
            RejectIncoming(signal.From, pairKey, "busy");
            return;
        }
        var peerName = PayloadString(signal.Payload, "name") ?? "对端设备";
        _pending = new PendingIncoming
        {
            Signal = signal,
            Payload = signal.Payload,
            PairKey = pairKey,
        };
        // 已配对设备直接接通，不再要求被控端确认。
        Toast(ToastKind.Ok, "已自动接受远程请求", $"已配对设备 {peerName} 正在建立直连");
        AcceptIncoming();
    }

    private void HandleConnectAccept(Signal signal)
    {
        var session = _session;
        if (session == null ||
            session.Role != SessionRole.Controller ||
            session.PeerId != signal.From)
        {
            return;
        }
        if (!VerifySignal(signal, session.PairKey))
        {
            Toast(ToastKind.Warn, "连接应答签名无效", signal.From);
            return;
        }
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(signal.Payload);
        }
        catch (JsonException)
        {
            return;
        }
        using (document)
        {
            var payload = document.RootElement;
            var token = payload.TryGetProperty("token", out var tokenValue)
                ? tokenValue.GetString() ?? ""
                : "";
            var endpoints = new List<LinkEndpoint>();
            if (payload.TryGetProperty("endpoints", out var endpointsValue) &&
                endpointsValue.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in endpointsValue.EnumerateArray())
                {
                    if (item.TryGetProperty("host", out var hostValue) &&
                        item.TryGetProperty("port", out var portValue) &&
                        portValue.TryGetInt32(out var port) &&
                        port is > 0 and <= 65535)
                    {
                        endpoints.Add(new LinkEndpoint(hostValue.GetString() ?? "127.0.0.1", (ushort)port));
                    }
                }
            }
            if (token.Length == 0 || endpoints.Count == 0)
            {
                if (payload.TryGetProperty("sdp", out _))
                {
                    Toast(
                        ToastKind.Error,
                        "对端使用 WebRTC 数据通道",
                        "原生客户端只接受 native-tcp-v1 直连端点");
                }
                else
                {
                    Toast(
                        ToastKind.Error,
                        "对方未返回直连端点",
                        "请确认双方使用同一版本的原生客户端");
                }
                FinishSession("no-native-endpoint", true);
                return;
            }
            session.Token = token;
            lock (session.View.Sync)
            {
                session.View.StatusText = "对方已接受 · 正在建立直连";
            }
            var identity = _identity ?? new Identity
            {
                DeviceId = "dev_native",
                Number = "000000000",
                Name = "本机",
            };
            var config = new LinkConfig
            {
                Role = SessionRole.Controller,
                SessionId = session.SessionId,
                PeerId = session.PeerId,
                Token = token,
                LocalDeviceId = identity.DeviceId,
                LocalName = identity.Name,
                View = session.View,
                Events = _events.Enqueue,
                Notify = Toast,
                VideoPreset = session.VideoPreset,
                Stop = session.Stop.Token,
            };
            var thread = new Thread(() => DataChannel.Connect(endpoints, config))
            {
                IsBackground = true,
                Name = "link-connect",
            };
            thread.Start();
        }
    }

    private static string? PayloadString(string payload, string name)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.TryGetProperty(name, out var value)
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private bool VerifySignal(Signal signal, string pairKey)
    {
        var key = Util.HexDecode(pairKey);
        if (key == null)
        {
            return false;
        }
        return SignalingProtocol.Validate(signal, _seen, key, out _);
    }

    private bool SendSignal(string type, string to, string payload, string pairKey)
    {
        var identity = _identity;
        if (identity == null)
        {
            return false;
        }
        var key = Util.HexDecode(pairKey);
        if (key == null)
        {
            Toast(ToastKind.Error, "配对密钥无效", "请重新配对设备");
            return false;
        }
        var ws = _ws;
        if (ws == null)
        {
            Toast(ToastKind.Warn, "信令未连接", "请检查寻址服务");
            return false;
        }
        _idCounter++;
        var signal = SignalingProtocol.Build(identity.DeviceId, to, type, payload, key, _idCounter);
        try
        {
            ws.SendText(SignalingProtocol.Serialize(signal));
            return true;
        }
        catch (Exception error)
        {
            Toast(ToastKind.Warn, "发送信令失败", error.Message);
            return false;
        }
    }

    // ------------------------------------------------------------- 周期任务

    private void Periodic()
    {
        var now = DateTime.UtcNow;
        if (now >= _nextHeartbeat)
        {
            _nextHeartbeat = now.AddSeconds(20);
            try
            {
                Api()?.Heartbeat();
            }
            catch (ApiError)
            {
                // 心跳失败由信令重连兜底
            }
        }
        if (now >= _nextRefresh)
        {
            _nextRefresh = now.AddSeconds(25);
            if (_identity != null && _ws != null)
            {
                Refresh(false);
            }
        }
        lock (_lock)
        {
            var stale = Util.NowMillis() - 5000;
            _state.Toasts.RemoveAll(item => item.Created < stale);
        }
        var session = _session;
        if (session == null)
        {
            return;
        }
        if (session.Outbox != null && session.Role == SessionRole.Controller && now >= session.PingAt)
        {
            session.PingAt = now.AddSeconds(1);
            session.Outbox.SendTrusted(Channels.Control, ControlMsg.Ping(Util.NowMillis()));
        }
        if (session.Outbox == null && (now - session.Started).TotalSeconds > 25)
        {
            Toast(ToastKind.Error, "建立直连超时", "请检查两端网络或防火墙是否放行 TCP");
            FinishSession("connect-timeout", true);
        }
    }

    private void DisconnectWs()
    {
        var ws = _ws;
        _ws = null;
        ws?.Dispose();
    }

    private void Toast(ToastKind kind, string text, string detail)
    {
        lock (_lock)
        {
            _state.Toast(kind, text, detail);
        }
    }
}

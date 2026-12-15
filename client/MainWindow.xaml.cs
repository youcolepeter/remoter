using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using RemoterClient3.Core;

namespace RemoterClient3;

public partial class MainWindow : Window
{
    private sealed class Snapshot
    {
        public Identity? Identity;
        public string ServerUrl = "";
        public SignalStatus Status;
        public string SignalDetail = "";
        public List<TrustView> Trusts = new();
        public PairCode? PairCode;
        public string PairError = "";
        public DeviceView? Lookup;
        public string LookupError = "";
        public SessionView? Session;
        public List<ToastItem> Toasts = new();
        public bool Busy;
    }

    private sealed class TrustItem
    {
        public string DeviceId { get; init; } = "";
        public string Name { get; init; } = "";
        public string Subtitle { get; init; } = "";
        public string StatusText { get; init; } = "";
        public Brush StatusBackground { get; init; } = Brushes.Transparent;
        public Brush StatusForeground { get; init; } = Brushes.Gray;
    }

    private readonly Engine _engine;
    private readonly DispatcherTimer _timer;
    private SessionWindow? _sessionWindow;
    private string _toastSignature = "";
    private string _trustSignature = "";
    private bool _suspendQuality;

    public MainWindow(Engine engine)
    {
        _engine = engine;
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Loaded += (_, _) =>
        {
            ClampToWorkArea();
            var server = _engine.WithState(state => state.ServerUrl);
            SettingsServer.Text = server;
            SettingsName.Text = Environment.MachineName;
            _suspendQuality = true;
            QualityCombo.SelectedIndex = Math.Clamp(_engine.Settings.VideoPreset, 0, 4);
            _suspendQuality = false;
            Refresh();
        };
        Closing += OnClosing;
    }

    private void ClampToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(480, area.Width - 24));
        Height = Math.Min(Height, Math.Max(360, area.Height - 24));
        Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
        Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        var hasSession = _engine.WithState(state => state.Session != null);
        if (hasSession)
        {
            // 正在远程时关闭窗口只收进任务栏，避免误关导致会话中断
            e.Cancel = true;
            WindowState = WindowState.Minimized;
            return;
        }
        _timer.Stop();
        _sessionWindow?.CloseSilently();
    }

    private Snapshot Capture()
    {
        return _engine.WithState(state => new Snapshot
        {
            Identity = state.Identity,
            ServerUrl = state.ServerUrl,
            Status = state.Status,
            SignalDetail = state.SignalDetail,
            Trusts = new List<TrustView>(state.Trusts),
            PairCode = state.PairCode,
            PairError = state.PairError,
            Lookup = state.Lookup,
            LookupError = state.LookupError,
            Session = state.Session,
            Toasts = new List<ToastItem>(state.Toasts),
            Busy = state.Busy,
        });
    }

    private void Refresh()
    {
        var snapshot = Capture();
        var identity = snapshot.Identity;
        DeviceNumberText.Text = identity == null ? "--- --- ---" : Util.DisplayNumber(identity.Number);
        DeviceNameText.Text = identity?.Name ?? "";
        ServerText.Text = snapshot.ServerUrl;
        BannerSubtitle.Text = identity == null
            ? "本机尚未注册设备，点击右侧按钮完成注册"
            : $"已注册 · 信令 {StatusText(snapshot.Status)} · 已配对 {snapshot.Trusts.Count} 台设备";
        SignalText.Text = snapshot.Status switch
        {
            SignalStatus.Online => "信令：在线",
            SignalStatus.Connecting => "信令：连接中",
            _ => string.IsNullOrEmpty(snapshot.SignalDetail)
                ? "信令：未连接"
                : $"信令：离线（{snapshot.SignalDetail}）",
        };
        RegisterButton.Visibility = identity == null ? Visibility.Visible : Visibility.Collapsed;

        if (SettingsServer.IsKeyboardFocusWithin == false && !string.IsNullOrEmpty(snapshot.ServerUrl))
        {
            SettingsServer.Text = snapshot.ServerUrl;
        }
        if (identity != null && !SettingsName.IsKeyboardFocusWithin &&
            !string.IsNullOrEmpty(identity.Name))
        {
            SettingsName.Text = identity.Name;
        }
        SettingsName.IsEnabled = identity != null;
        SettingsServer.IsEnabled = identity == null || snapshot.Status != SignalStatus.Online;

        UpdatePairing(snapshot);
        UpdateLookup(snapshot);
        UpdateTrusts(snapshot);
        UpdateSession(snapshot);
        UpdateToasts(snapshot);
    }

    private static string StatusText(SignalStatus status) => status switch
    {
        SignalStatus.Online => "在线",
        SignalStatus.Connecting => "连接中",
        _ => "离线",
    };

    private void UpdatePairing(Snapshot snapshot)
    {
        if (snapshot.PairCode == null)
        {
            PairCodeText.Text = "";
            PairCodeHint.Text = "";
        }
        else
        {
            PairCodeText.Text = snapshot.PairCode.Code;
            var left = snapshot.PairCode.ExpiresAt - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            PairCodeHint.Text = left > 0
                ? $"在另一台设备上兑换此配对码，剩余 {left} 秒（可用 {snapshot.PairCode.AttemptsLeft} 次）"
                : "配对码已过期，请重新生成";
        }
        PairErrorText.Text = snapshot.PairError;
    }

    private void UpdateLookup(Snapshot snapshot)
    {
        if (snapshot.Lookup != null)
        {
            LookupResultText.Text =
                $"找到 {snapshot.Lookup.Name}（{Util.DisplayNumber(snapshot.Lookup.Number)}）· {(snapshot.Lookup.Online ? "在线" : "离线")}";
            return;
        }
        LookupResultText.Text = snapshot.LookupError;
    }

    private void UpdateTrusts(Snapshot snapshot)
    {
        TrustCountText.Text = snapshot.Trusts.Count == 0 ? "" : $"共 {snapshot.Trusts.Count} 台";
        TrustEmptyText.Visibility = snapshot.Trusts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var signature = string.Join(
            "|",
            snapshot.Trusts.Select(trust => $"{trust.DeviceId}:{trust.Name}:{trust.Online}"));
        if (signature == _trustSignature)
        {
            return;
        }
        _trustSignature = signature;
        var items = snapshot.Trusts
            .Select(trust => new TrustItem
            {
                DeviceId = trust.DeviceId,
                Name = trust.Name,
                Subtitle = $"{Util.DisplayNumber(trust.Number)} · {trust.Platform}",
                StatusText = trust.Online ? "在线" : "离线",
                StatusBackground = trust.Online
                    ? new SolidColorBrush(Color.FromRgb(0xE6, 0xF7, 0xEC))
                    : new SolidColorBrush(Color.FromRgb(0xF0, 0xF2, 0xF7)),
                StatusForeground = trust.Online
                    ? new SolidColorBrush(Color.FromRgb(0x1F, 0x92, 0x4E))
                    : new SolidColorBrush(Color.FromRgb(0x7A, 0x83, 0x97)),
            })
            .ToList();
        TrustList.ItemsSource = items;
    }

    private void UpdateSession(Snapshot snapshot)
    {
        var session = snapshot.Session;
        if (session == null)
        {
            SessionCard.Visibility = Visibility.Collapsed;
            if (_sessionWindow != null)
            {
                _sessionWindow.CloseSilently();
                _sessionWindow = null;
            }
            return;
        }
        bool connected;
        string peerName;
        string peerNumber;
        string status;
        string roleText;
        float fps;
        int rtt;
        int kbps;
        SessionRole role;
        lock (session.Sync)
        {
            connected = session.Connected;
            peerName = session.PeerName;
            peerNumber = session.PeerNumber;
            status = session.StatusText;
            fps = session.Fps;
            rtt = session.Rtt;
            kbps = session.Kbps;
            role = session.Role;
        }
        roleText = role == SessionRole.Controller ? "我控制对端" : "对端控制我";
        SessionCard.Visibility = Visibility.Visible;
        SessionRoleText.Text = roleText;
        SessionTitle.Text = role == SessionRole.Controller
            ? $"正在控制 {peerName}"
            : $"本机被控中 · {peerName}";
        SessionStatus.Text = $"{status}（{Util.DisplayNumber(peerNumber)}）";
        SessionStats.Text = connected
            ? $"画面 {fps:0.0} fps · 延迟 {rtt} ms · 带宽 {kbps} kbps"
            : "直连通道建立中…";
        OpenSessionButton.Visibility =
            role == SessionRole.Controller ? Visibility.Visible : Visibility.Collapsed;
        EndSessionButton.IsEnabled = !snapshot.Busy;
        SendClipboardButton.IsEnabled = connected;

        if (role == SessionRole.Controller && connected)
        {
            if (_sessionWindow == null)
            {
                _sessionWindow = CreateSessionWindow(session);
            }
            _sessionWindow.RefreshOverlay();
        }
        else if (_sessionWindow != null)
        {
            _sessionWindow.CloseSilently();
            _sessionWindow = null;
        }
    }

    private SessionWindow CreateSessionWindow(SessionView session)
    {
        var window = new SessionWindow(_engine, session) { Owner = this };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_sessionWindow, window))
            {
                _sessionWindow = null;
            }
        };
        window.Show();
        return window;
    }

    private void UpdateToasts(Snapshot snapshot)
    {
        var signature = string.Join(
            "|",
            snapshot.Toasts.Select(item => $"{item.Created}:{item.Text}"));
        if (signature == _toastSignature)
        {
            return;
        }
        _toastSignature = signature;
        ToastPanel.Children.Clear();
        foreach (var toast in snapshot.Toasts)
        {
            var (color, prefix) = toast.Kind switch
            {
                ToastKind.Ok => (Color.FromRgb(0x1F, 0x92, 0x4E), "成功"),
                ToastKind.Warn => (Color.FromRgb(0xC0, 0x7A, 0x00), "提示"),
                _ => (Color.FromRgb(0xD1, 0x43, 0x43), "错误"),
            };
            var text = new System.Windows.Controls.TextBlock
            {
                FontSize = 12,
                Margin = new Thickness(0, 2, 0, 2),
                Foreground = new SolidColorBrush(color),
                Text = $"[{prefix}] {toast.Text} · {toast.Detail}",
                TextWrapping = TextWrapping.Wrap,
            };
            ToastPanel.Children.Add(text);
        }
    }

    private void QualityCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_suspendQuality || QualityCombo.SelectedIndex < 0)
        {
            return;
        }
        _engine.Enqueue(new UpdateVideoSettingsCommand(QualityCombo.SelectedIndex));
    }

    private void RegisterButton_Click(object sender, RoutedEventArgs e)
    {
        var server = string.IsNullOrWhiteSpace(SettingsServer.Text)
            ? "http://192.168.0.201/remoter"
            : SettingsServer.Text.Trim();
        var name = string.IsNullOrWhiteSpace(SettingsName.Text)
            ? Environment.MachineName
            : SettingsName.Text.Trim();
        _engine.Enqueue(new RegisterCommand(server, name));
    }

    private void CreatePairButton_Click(object sender, RoutedEventArgs e) =>
        _engine.Enqueue(new CreatePairCodeCommand());

    private void RedeemButton_Click(object sender, RoutedEventArgs e)
    {
        var code = RedeemInput.Text.Trim();
        if (code.Length == 0)
        {
            MessageBox.Show("请输入配对码", "Remoter", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _engine.Enqueue(new RedeemCodeCommand(code));
    }

    private void LookupButton_Click(object sender, RoutedEventArgs e) =>
        _engine.Enqueue(new LookupCommand(LookupInput.Text));

    private void ConnectByNumberButton_Click(object sender, RoutedEventArgs e)
    {
        var digits = new string(LookupInput.Text.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length != 9)
        {
            MessageBox.Show("请输入 9 位设备编号", "Remoter", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var peerId = _engine.WithState(
            state => state.Trusts.FirstOrDefault(trust => trust.Number == digits)?.DeviceId);
        if (peerId == null)
        {
            MessageBox.Show("该设备尚未与本机配对", "Remoter", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _engine.Enqueue(new StartSessionCommand(peerId));
    }

    private void ConnectTrustButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string peerId })
        {
            _engine.Enqueue(new StartSessionCommand(peerId));
        }
    }

    private void RevokeTrustButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string peerId } &&
            MessageBox.Show("确认撤销对该设备的信任？", "Remoter", MessageBoxButton.YesNo, MessageBoxImage.Question) ==
            MessageBoxResult.Yes)
        {
            _engine.Enqueue(new RevokeTrustCommand(peerId));
        }
    }

    private void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var identity = _engine.WithState(state => state.Identity);
        if (identity == null)
        {
            RegisterButton_Click(sender, e);
            return;
        }
        var server = SettingsServer.Text.Trim();
        if (server.Length > 0 && server != identity.ServerUrl)
        {
            _engine.Enqueue(new ChangeServerCommand(server));
        }
        var name = SettingsName.Text.Trim();
        if (name.Length > 0 && name != identity.Name)
        {
            _engine.Enqueue(new RenameCommand(name));
        }
    }

    private void RevokeDeviceButton_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
                "吊销后本机需要重新注册并重新配对，确认继续？",
                "Remoter",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) == MessageBoxResult.Yes)
        {
            _engine.Enqueue(new RevokeDeviceCommand());
        }
    }

    private void OpenSessionButton_Click(object sender, RoutedEventArgs e)
    {
        var session = _engine.WithState(state => state.Session);
        if (session == null)
        {
            return;
        }
        if (_sessionWindow == null)
        {
            _sessionWindow = CreateSessionWindow(session);
        }
        _sessionWindow.Activate();
    }

    private void EndSessionButton_Click(object sender, RoutedEventArgs e) =>
        _engine.Enqueue(new EndSessionCommand());

    private void SendClipboardButton_Click(object sender, RoutedEventArgs e) =>
        _engine.Enqueue(new SendClipboardCommand());
}

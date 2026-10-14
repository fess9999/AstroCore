using System.ComponentModel;
using System.IO.Ports;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using AstroCore.Wpf;

namespace AstroCore.Serial;

/// <summary>What <see cref="SerialConnection"/> needs from a link — <see cref="LineSerialPort"/> in a plugin, a fake in tests.</summary>
public interface ISerialLink
{
    bool    IsConnected     { get; }
    string? FirmwareVersion { get; }
    Task<bool> ConnectAsync(string comPort, CancellationToken ct = default);
    void Disconnect();
    event Action? UnexpectedDisconnect;

    /// <summary>When the last line arrived; null = none since connect, or not tracked.</summary>
    DateTime? LastLineUtc => null;
}

public enum ConnectionState
{
    /// <summary>Not wanted: never connected, or the user pressed Disconnect.</summary>
    Disconnected,
    /// <summary>Wanted, but the configured port is not present (device unplugged) or none is configured.</summary>
    Waiting,
    Connecting,
    Connected,
    /// <summary>The port is present but the attempt failed (busy, wrong device, no reply); retrying with back-off.</summary>
    Failed,
    Scanning,
}

/// <summary>
/// Keeps a plugin connected to its device on one configured COM port: connects at NINA start
/// when <see cref="AutoConnect"/> is on, follows the device as it is unplugged and plugged back
/// in, and exposes the state, a status line and the Connect / Disconnect / Scan commands for
/// both the plugin's Options page and its dock panel.
/// <para>
/// The port is watched, not hammered: every <see cref="PollInterval"/> it checks whether the
/// configured port exists (<see cref="SerialPort.GetPortNames"/>, which opens nothing) and only
/// opens it when it does. That matters on an Arduino Nano, which may reboot on an open. A port
/// that is present but fails is retried after <see cref="RetryDelays"/>, not every poll.
/// Auto-connect only ever opens the configured port; <see cref="ScanAsync"/>, which opens every
/// accessible port in turn, runs only when asked.
/// </para>
/// <para>
/// "Wanted" is the one piece of intent: set by <see cref="Start"/> from AutoConnect, by Connect,
/// by a successful Scan and by turning AutoConnect on; cleared by Disconnect. While wanted, the
/// connection is maintained — including after a manual Connect with AutoConnect off.
/// </para>
/// <para>
/// A device that streams can also be watched for silence (<see cref="SilenceTimeout"/>): a
/// port that stays open while the firmware has hung looks connected forever otherwise.
/// </para>
/// </summary>
public sealed class SerialConnection : INotifyPropertyChanged, IDisposable
{
    private readonly ISerialLink _link;
    private readonly string      _tag;
    private readonly Func<string[]> _listPorts;
    private readonly Func<string, CancellationToken, Task<bool>> _probe;
    private readonly SemaphoreSlim _gate = new(1, 1);   // one open/probe at a time
    private CancellationTokenSource? _watchCts;

    private volatile bool _wanted;
    private int      _failures;
    private DateTime _nextAttemptUtc = DateTime.MinValue;
    private DateTime _connectedUtc;
    private string?  _lostAt;

    public SerialConnection(ISerialLink link, string tag,
                            Func<string[]>? listPorts = null,
                            Func<string, CancellationToken, Task<bool>>? probe = null)
    {
        _link      = link;
        _tag       = tag;
        _listPorts = listPorts ?? SerialPort.GetPortNames;
        _probe     = probe ?? ((port, ct) => LineSerialPort.ProbeAsync(port, tag, ct));
        _link.UnexpectedDisconnect += OnUnexpectedDisconnect;

        ConnectCommand      = new AsyncRelayCommand(ConnectAsync, () => !IsConnected && State != ConnectionState.Scanning);
        DisconnectCommand   = new RelayCommand(Disconnect, () => _wanted || IsConnected);
        ScanCommand         = new AsyncRelayCommand(async () => await ScanAsync(), () => !IsConnected && State != ConnectionState.Scanning);
        RefreshPortsCommand = new RelayCommand(RefreshPorts);
        RefreshPorts();
    }

    // ── Tunables (tests shorten them) ─────────────────────────────────────────

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);
    public IReadOnlyList<TimeSpan> RetryDelays { get; set; } =
        new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60) };
    public TimeSpan ScanTimeout { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Drop and reconnect a link that has received nothing for this long (counted from the
    /// connect if nothing came since). Null = off, the default: only for devices that send on
    /// their own, and the link must track <see cref="ISerialLink.LastLineUtc"/>. Pair it with
    /// <see cref="LineSerialPort.ResetOnConnect"/> so the reconnect also resets a hung board.
    /// The reconnect is immediate; if the device then fails to identify, the usual back-off applies.
    /// </summary>
    public TimeSpan? SilenceTimeout { get; set; }

    /// <summary>
    /// Runs after IDENTIFY succeeds, before the state becomes Connected — the place for a
    /// device handshake. Throwing fails the attempt (disconnect, back off, retry).
    /// </summary>
    public Func<CancellationToken, Task>? AfterConnect { get; set; }

    // ── State ─────────────────────────────────────────────────────────────────

    private ConnectionState _state = ConnectionState.Disconnected;
    public ConnectionState State => _state;

    private string _status = "Disconnected";
    public string Status => _status;

    public bool IsConnected => _state == ConnectionState.Connected;

    /// <summary>Raised after every state or status change — on the UI thread when there is one.</summary>
    public event EventHandler? StateChanged;

    private string[] _availablePorts = Array.Empty<string>();
    public string[] AvailablePorts => _availablePorts;

    private string _portName = "";
    /// <summary>The configured port. Changing it drops a connection on the old port; if wanted, the new one is tried.</summary>
    public string PortName
    {
        get => _portName;
        set
        {
            value ??= "";
            if (string.Equals(value, _portName, StringComparison.OrdinalIgnoreCase)) return;
            _portName = value;
            Raise();
            if (_link.IsConnected) _link.Disconnect();   // explicit: raises no UnexpectedDisconnect
            ResetBackoff();
            _lostAt = null;
            if (_wanted)
            {
                // Leave Connected before checking, or the check sees "connected" and does nothing.
                SetState(ConnectionState.Waiting, $"Switching to {(value.Length > 0 ? value : "no port")}…");
                _ = CheckNowAsync();
            }
            else SetState(ConnectionState.Disconnected, "Disconnected");
        }
    }

    private bool _autoConnect;
    /// <summary>Connect at <see cref="Start"/> and keep connected. Turning it on also connects now.</summary>
    public bool AutoConnect
    {
        get => _autoConnect;
        set
        {
            if (value == _autoConnect) return;
            _autoConnect = value;
            Raise();
            if (value && !_wanted && _watchCts is not null)
            {
                _wanted = true;
                ResetBackoff();
                _ = CheckNowAsync();
            }
        }
    }

    // ── Commands ──────────────────────────────────────────────────────────────

    public ICommand ConnectCommand      { get; }
    public ICommand DisconnectCommand   { get; }
    public ICommand ScanCommand         { get; }
    public ICommand RefreshPortsCommand { get; }

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    /// <summary>Begin watching. Call once, at plugin start.</summary>
    public void Start()
    {
        if (_watchCts is not null) return;
        _watchCts = new CancellationTokenSource();
        _wanted   = AutoConnect;
        if (!_wanted) SetState(ConnectionState.Disconnected, "Disconnected");
        _ = WatchAsync(_watchCts.Token);
    }

    private async Task WatchAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await CheckNowAsync(ct); } catch (OperationCanceledException) { return; } catch { }
            try { await Task.Delay(PollInterval, ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// One pass of the watch loop: refresh the port list and, if a connection is wanted and due,
    /// try the configured port. Public so tests can drive it without the timer.
    /// </summary>
    public async Task CheckNowAsync(CancellationToken ct = default)
    {
        RefreshPorts();
        if (IsConnected) CheckSilence();
        if (!_wanted || IsConnected || State == ConnectionState.Scanning) return;

        if (string.IsNullOrWhiteSpace(PortName))
        {
            SetState(ConnectionState.Waiting, "No COM port selected");
            return;
        }
        if (!AvailablePorts.Contains(PortName, StringComparer.OrdinalIgnoreCase))
        {
            ResetBackoff();   // a re-plugged device is tried at once, not after an old back-off
            SetState(ConnectionState.Waiting,
                     _lostAt is null ? $"Waiting for {PortName} — device not present"
                                     : $"Connection lost at {_lostAt} — waiting for {PortName}");
            return;
        }
        if (DateTime.UtcNow < _nextAttemptUtc) return;

        await AttemptAsync(ct);
    }

    private async Task AttemptAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!_wanted || IsConnected) return;
            var port = PortName;
            SetState(ConnectionState.Connecting, $"Connecting {port}…");
            try
            {
                if (!await _link.ConnectAsync(port, ct))
                    throw new InvalidOperationException($"no {_tag} device answered");
                if (AfterConnect is not null) await AfterConnect(ct);

                _failures     = 0;
                _lostAt       = null;
                _connectedUtc = DateTime.UtcNow;
                SetState(ConnectionState.Connected, $"Connected — {port} (firmware {_link.FirmwareVersion ?? "?"})");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _link.Disconnect();
                var delay = RetryDelays[Math.Min(_failures, RetryDelays.Count - 1)];
                _failures++;
                _nextAttemptUtc = DateTime.UtcNow + delay;
                SetState(ConnectionState.Failed, $"{port}: {Describe(ex)} — retrying in {delay.TotalSeconds:0} s");
            }
        }
        finally { _gate.Release(); }
    }

    private static string Describe(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "port in use by another program",
        OperationCanceledException  => "no reply",
        _                           => ex.Message,
    };

    // ── User actions ──────────────────────────────────────────────────────────

    /// <summary>Connect to the configured port now, and keep the connection.</summary>
    public async Task ConnectAsync()
    {
        _wanted = true;
        ResetBackoff();
        await CheckNowAsync();
    }

    /// <summary>Disconnect, and stop maintaining the connection until Connect (or the next NINA start).</summary>
    public void Disconnect()
    {
        _wanted = false;
        _lostAt = null;
        _link.Disconnect();
        SetState(ConnectionState.Disconnected, "Disconnected");
    }

    /// <summary>
    /// Probe every accessible COM port for the device (each one opened, so every Arduino on the
    /// machine reboots) and connect to the first that answers. Returns its port, or null.
    /// A port held by another program fails to open and is skipped.
    /// </summary>
    public async Task<string?> ScanAsync()
    {
        if (IsConnected) return PortName;
        await _gate.WaitAsync();
        string? found = null;
        try
        {
            RefreshPorts();
            var ports = AvailablePorts;
            if (ports.Length == 0)
            {
                SetState(ConnectionState.Failed, "Scan: no COM ports on this machine");
                return null;
            }
            SetState(ConnectionState.Scanning, $"Scanning {ports.Length} port(s) for {_tag}…");
            using var cts = new CancellationTokenSource(ScanTimeout);
            var results = await Task.WhenAll(ports.Select(async p =>
            {
                try { return (Port: p, Found: await _probe(p, cts.Token)); }
                catch { return (Port: p, Found: false); }
            }));
            found = results.FirstOrDefault(r => r.Found).Port;
            if (found is null)
            {
                SetState(ConnectionState.Failed, $"Scan: no {_tag} device on {string.Join(", ", ports)}");
                return null;
            }
        }
        finally { _gate.Release(); }

        _wanted   = true;
        _portName = found;   // set directly: the setter's own reconnect is what follows anyway
        Raise(nameof(PortName));
        ResetBackoff();
        SetState(ConnectionState.Connecting, $"Found {_tag} on {found}");
        await CheckNowAsync();
        return found;
    }

    public void RefreshPorts()
    {
        string[] ports;
        try { ports = _listPorts().OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray(); }
        catch { ports = Array.Empty<string>(); }
        if (ports.SequenceEqual(_availablePorts, StringComparer.OrdinalIgnoreCase)) return;
        _availablePorts = ports;
        Raise(nameof(AvailablePorts));
    }

    private void CheckSilence()
    {
        if (SilenceTimeout is not { } limit) return;
        var last = _link.LastLineUtc is { } t && t > _connectedUtc ? t : _connectedUtc;
        if (DateTime.UtcNow - last < limit) return;

        _link.Disconnect();   // explicit: raises no UnexpectedDisconnect
        _lostAt = DateTime.Now.ToString("HH:mm:ss");
        ResetBackoff();
        SetState(_wanted ? ConnectionState.Waiting : ConnectionState.Disconnected,
                 $"No data for {limit.TotalSeconds:0} s at {_lostAt}{(_wanted ? " — reconnecting" : "")}");
    }

    // ── Events from the link ──────────────────────────────────────────────────

    private void OnUnexpectedDisconnect()
    {
        _lostAt = DateTime.Now.ToString("HH:mm:ss");
        ResetBackoff();
        SetState(_wanted ? ConnectionState.Waiting : ConnectionState.Disconnected,
                 $"Connection lost at {_lostAt}{(_wanted ? " — reconnecting" : "")}");
    }

    // ── Plumbing ──────────────────────────────────────────────────────────────

    private void ResetBackoff()
    {
        _failures       = 0;
        _nextAttemptUtc = DateTime.MinValue;
    }

    private void SetState(ConnectionState state, string status)
    {
        if (state == _state && status == _status) return;
        _state  = state;
        _status = status;
        OnUi(() =>
        {
            PropertyChanged?.Invoke(this, new(nameof(State)));
            PropertyChanged?.Invoke(this, new(nameof(Status)));
            PropertyChanged?.Invoke(this, new(nameof(IsConnected)));
            StateChanged?.Invoke(this, EventArgs.Empty);
            CommandManager.InvalidateRequerySuggested();
        });
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? name = null)
        => OnUi(() => PropertyChanged?.Invoke(this, new(name)));

    // State changes come from the watch loop and the serial reader thread; bindings, command
    // requery and the plugins' handlers all want the UI thread. Without one (tests), run inline.
    private static void OnUi(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }

    public void Dispose()
    {
        _watchCts?.Cancel();
        _link.UnexpectedDisconnect -= OnUnexpectedDisconnect;
        _link.Disconnect();
    }
}

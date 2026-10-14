using System.Collections.Concurrent;
using System.IO.Ports;

namespace AstroCore.Serial;

/// <summary>
/// Line-oriented USB serial link to an Arduino running an AstroCore-style firmware:
/// 115200 8N1, CRLF lines, a "&lt;TAG&gt;:READY" boot banner, and an IDENTIFY command that
/// answers "&lt;TAG&gt;:&lt;version&gt;".
///
/// Responses to commands are queued and consumed by <see cref="QueryAsync"/> and the
/// WaitFor helpers. Lines the device sends on its own (telemetry, touch events …) are
/// picked out by <see cref="IsUnsolicited"/> and raised through <see cref="UnsolicitedLine"/>
/// instead, so they never get mistaken for a reply.
///
/// Extracted from AutoPolarAlign's ApaSerial on 2026-09-29.
/// </summary>
public class LineSerialPort : ISerialLink, IDisposable
{
    private SerialPort? _port;
    private long _lastLineTicks;   // UTC ticks of the last line received, 0 = none yet
    private readonly ConcurrentQueue<string> _lineQueue = new();
    private readonly SemaphoreSlim _lineAvailable = new(0);
    private CancellationTokenSource? _readerCts;
    private bool _explicitDisconnect;

    /// <summary>Firmware tag without the colon, e.g. "APA" or "CLS".</summary>
    public string Tag { get; }

    public int BaudRate { get; init; } = 115200;

    /// <summary>Lines matching this are raised via <see cref="UnsolicitedLine"/>, not queued.</summary>
    public Func<string, bool> IsUnsolicited { get; init; } = _ => false;

    /// <summary>
    /// Reset the board on every connect by pulsing DTR. Opening the port alone resets a Nano
    /// only sometimes: with DTR off, whether the driver glitches it on open is up to the
    /// USB-serial chip (CloudSensor 2026-10-13: one reconnect reset it, the next didn't). Off by
    /// default, because a reset loses whatever the firmware holds in RAM (AutoPolarAlign's
    /// motor state). <see cref="ProbeAsync"/> (Scan) is unaffected.
    /// </summary>
    public bool ResetOnConnect { get; init; }

    /// <summary>When the last line (reply or unsolicited) arrived, or null if none since connect.</summary>
    public DateTime? LastLineUtc
    {
        get
        {
            long t = Interlocked.Read(ref _lastLineTicks);
            return t == 0 ? null : new DateTime(t, DateTimeKind.Utc);
        }
    }

    /// <summary>Raised on the reader thread for every → command sent and ← line received.</summary>
    public event Action<string>? Logged;

    /// <summary>Raised on the reader thread for each line matched by <see cref="IsUnsolicited"/>.</summary>
    public event Action<string>? UnsolicitedLine;

    /// <summary>Raised on the reader thread when the port closes unexpectedly.</summary>
    public event Action? UnexpectedDisconnect;

    public LineSerialPort(string tag) => Tag = tag;

    public bool IsConnected => _port?.IsOpen == true;

    public string? PortName => _port?.PortName;

    /// <summary>Firmware version from IDENTIFY ("1.1"), or null when not connected.</summary>
    public string? FirmwareVersion { get; private set; }

    private string Prefix => Tag + ":";
    private string Banner => Tag + ":READY";

    // ── Port autodiscovery ────────────────────────────────────────────────────

    /// <summary>
    /// Opens <paramref name="comPort"/> briefly, sends IDENTIFY, and returns true if the
    /// firmware replies with "&lt;tag&gt;:…". The port is closed regardless of outcome.
    /// Safe to call in parallel across multiple ports.
    /// </summary>
    public static async Task<bool> ProbeAsync(string comPort, string tag, CancellationToken ct, int baudRate = 115200)
    {
        SerialPort? port = null;
        try
        {
            port = new SerialPort(comPort, baudRate, Parity.None, 8, StopBits.One)
            {
                ReadTimeout  = 2000,
                WriteTimeout = 1000,
                NewLine      = "\r\n"
            };
            await Task.Run(() => port.Open(), ct);
            await Task.Delay(2000, ct);                       // a Nano may reset on open; wait out the bootloader
            try { if (port.BytesToRead > 0) port.ReadExisting(); } catch { }
            port.WriteLine("IDENTIFY");
            // A streaming device may interleave telemetry before the reply — read a few lines.
            for (int i = 0; i < 5; i++)
            {
                string reply = (await Task.Run(() => port.ReadLine(), ct)).TrimEnd();
                if (reply.StartsWith(tag + ":", StringComparison.Ordinal) && reply != tag + ":READY")
                    return true;
            }
            return false;
        }
        catch { return false; }
        finally
        {
            try { port?.Close(); } catch { }
            port?.Dispose();
        }
    }

    /// <summary>Probes every COM port in parallel and returns the first that identifies as <paramref name="tag"/>.</summary>
    public static async Task<string?> FindPortAsync(string tag, CancellationToken ct)
    {
        var ports = SerialPort.GetPortNames();
        var results = await Task.WhenAll(ports.Select(p => ProbeAsync(p, tag, ct)));
        for (int i = 0; i < ports.Length; i++)
            if (results[i]) return ports[i];
        return null;
    }

    // ── Connect / disconnect ──────────────────────────────────────────────────

    public async Task<bool> ConnectAsync(string comPort, CancellationToken ct = default)
    {
        _explicitDisconnect = true;
        Disconnect();
        _explicitDisconnect = false;

        _port = new SerialPort(comPort, BaudRate, Parity.None, 8, StopBits.One)
        {
            ReadTimeout  = 2000,
            WriteTimeout = 2000,
            NewLine      = "\r\n"
        };
        // Open on a thread-pool thread so the UI stays responsive.
        await Task.Run(() => _port.Open(), ct);
        Interlocked.Exchange(ref _lastLineTicks, 0);
        if (ResetOnConnect) await PulseResetAsync(ct);

        _readerCts = new CancellationTokenSource();
        // ReadLoopAsync calls SerialPort.ReadLine() which is synchronous and blocks for up to
        // ReadTimeout ms on each call. Must run on a dedicated thread pool thread, never inline
        // on the UI thread (which would freeze NINA during every 2-second timeout cycle).
        _ = Task.Run(() => ReadLoopAsync(_readerCts.Token), _readerCts.Token);

        // After a reset (ResetOnConnect, or the open itself when the driver toggles DTR) the
        // bootloader runs for ~1–2 s before setup() prints the banner. A fixed short wait let the
        // banner arrive after the drain and get taken as the IDENTIFY reply (AutoPolarAlign run
        // logs). Wait for the banner, then ask; without a reset it doesn't come and IDENTIFY decides.
        await WaitForBootBannerAsync(TimeSpan.FromSeconds(3), ct);
        DrainQueue();

        // Apply a 10-second timeout so a non-responsive Arduino fails quickly.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        var reply = await QueryAsync("IDENTIFY", timeout.Token);
        if (reply == Banner) reply = await ReadLineAsync(timeout.Token);   // banner was later than 3 s after all
        bool ok = reply.StartsWith(Prefix, StringComparison.Ordinal);
        FirmwareVersion = ok ? reply[Prefix.Length..] : null;
        return ok;
    }

    // The Nano's auto-reset: DTR → 100 nF → RESET (10 kΩ pull-up). Asserting DTR drives the pin
    // low and the capacitor passes that edge as a ~1 ms reset pulse. Deassert first so the
    // assert is a real edge even if the driver left DTR on at open, then leave it off.
    private async Task PulseResetAsync(CancellationToken ct)
    {
        var port = _port!;
        port.DtrEnable = false;
        await Task.Delay(50, ct);
        port.DtrEnable = true;
        await Task.Delay(100, ct);
        port.DtrEnable = false;
        Logged?.Invoke("→ (DTR reset)");
    }

    private async Task WaitForBootBannerAsync(TimeSpan max, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(max);
        try
        {
            while (await ReadLineAsync(wait.Token) != Banner) { }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // No banner within the window: the board did not reset on open. IDENTIFY still decides.
        }
    }

    public void Disconnect()
    {
        _explicitDisconnect = true;
        FirmwareVersion = null;
        _readerCts?.Cancel();
        _readerCts = null;
        try { _port?.Close(); } catch { }
        _port?.Dispose();
        _port = null;
        DrainQueue();
    }

    // ── Command helpers ───────────────────────────────────────────────────────

    /// <summary>Send command, return first response line.</summary>
    public async Task<string> QueryAsync(string command, CancellationToken ct = default)
    {
        DrainQueue();
        WriteLine(command);
        return await ReadLineAsync(ct);
    }

    /// <summary>Send command, wait for ACK then DONE:label; returns the label.</summary>
    public async Task<string> CommandWithDoneAsync(string command, CancellationToken ct)
    {
        WriteLine(command);
        await WaitForLineAsync("ACK", ct);
        var done = await WaitForPrefixAsync("DONE:", ct);
        return done["DONE:".Length..];
    }

    /// <summary>Writes straight to the port, bypassing the reply queue. Safe from any thread.</summary>
    public void WriteRaw(string command)
    {
        try { _port?.WriteLine(command); } catch { }
        Logged?.Invoke($"→ {command} (raw)");
    }

    protected void WriteLine(string cmd)
    {
        Logged?.Invoke($"→ {cmd}");
        _port?.WriteLine(cmd);
    }

    protected async Task<string> ReadLineAsync(CancellationToken ct)
    {
        await _lineAvailable.WaitAsync(ct);
        _lineQueue.TryDequeue(out var line);
        return line ?? "";
    }

    public async Task WaitForLineAsync(string expected, CancellationToken ct)
    {
        while (true)
        {
            var line = await ReadLineAsync(ct);
            if (line == expected) return;
            if (line.StartsWith("ERROR:", StringComparison.Ordinal))
                throw new InvalidOperationException($"Arduino: {line}");
        }
    }

    public async Task<string> WaitForPrefixAsync(string prefix, CancellationToken ct)
    {
        while (true)
        {
            var line = await ReadLineAsync(ct);
            if (line.StartsWith(prefix, StringComparison.Ordinal)) return line;
            if (line.StartsWith("ERROR:", StringComparison.Ordinal))
                throw new InvalidOperationException($"Arduino: {line}");
        }
    }

    // ── Reader loop ───────────────────────────────────────────────────────────

    /// <summary>
    /// Hook for subclasses that need to inspect every received line (before queueing)
    /// — AutoPolarAlign's DBG:AZ:START flag is one. Runs on the reader thread.
    /// </summary>
    protected virtual void OnLineReceived(string line) { }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _port?.IsOpen == true)
            {
                string? line = null;
                try { line = _port.ReadLine()?.Trim(); }
                catch (TimeoutException) { continue; }
                catch { break; }

                if (!string.IsNullOrEmpty(line))
                {
                    Interlocked.Exchange(ref _lastLineTicks, DateTime.UtcNow.Ticks);
                    Logged?.Invoke($"← {line}");
                    if (IsUnsolicited(line))
                    {
                        try { UnsolicitedLine?.Invoke(line); } catch { /* a bad handler must not kill the reader */ }
                        continue;
                    }
                    OnLineReceived(line);
                    _lineQueue.Enqueue(line);
                    _lineAvailable.Release();
                }
                await Task.Yield();
            }
        }
        catch (OperationCanceledException) { }

        if (!_explicitDisconnect && !ct.IsCancellationRequested)
        {
            FirmwareVersion = null;
            _port?.Dispose();
            _port = null;
            UnexpectedDisconnect?.Invoke();
        }
    }

    private void DrainQueue()
    {
        while (_lineQueue.TryDequeue(out _)) { }
        while (_lineAvailable.CurrentCount > 0) _lineAvailable.Wait(0);
    }

    public void Dispose()
    {
        Disconnect();
        GC.SuppressFinalize(this);
    }
}

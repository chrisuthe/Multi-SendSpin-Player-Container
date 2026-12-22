using MultiRoomAudio.Audio.PulseAudio;
using Sendspin.SDK.Client;
using Sendspin.SDK.Connection;
using Sendspin.SDK.Connection.Noise.Pairing;

namespace MultiRoomAudio.Services;

internal sealed class LineInConfig
{
    public Guid IdentityId { get; set; }
    public string Name { get; set; } = "";
    public string Device { get; set; } = "";
    public string? Server { get; set; }
}

internal record LineInStatus(Guid Id, string Name, string Device, string Status, string? Pin, bool Gesture);

internal sealed class LineInService(ConfigurationService config, string configPath, bool mock,
    ILoggerFactory logs, Func<CancellationToken, Task<Uri>> discover) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1);
    private readonly List<Source> _sources = [];
    private bool _loaded;

    internal sealed class RetryState(string name, ILogger<LineInService> logger)
    {
        private string? _lastReason;
        private int _seconds;
        internal TimeSpan Delay => TimeSpan.FromSeconds(Math.Max(5, _seconds));

        internal void Connected()
        {
            _lastReason = null;
            _seconds = 0;
        }

        internal string InputUnavailable()
        {
            _seconds = 0;
            WarnOnce("Input unavailable");
            return "Input unavailable - retrying";
        }

        internal string Failed(Exception error, bool discovering = false)
        {
            _seconds = Math.Clamp(_seconds * 2, 5, 60);
            // Never log exception text: it can include server-supplied details.
            var reason = error is SendspinHandshakeException handshake
                ? handshake.Kind.ToString() : error.GetType().Name;
            WarnOnce(discovering ? $"mDNS discovery failed ({reason})" : reason);
            return error is SendspinHandshakeException failure &&
                PlayerManagerService.ShouldRetryHandshakeSlowly(failure.Kind, CancellationToken.None)
                ? "Requires Music Assistant 2.10.7 or later" : "Connection failed - retrying";
        }

        private void WarnOnce(string reason)
        {
            if (_lastReason == reason)
                return;
            _lastReason = reason;
            logger.LogWarning("Line-in '{Name}': {Reason}. Retrying automatically.", name, reason);
        }
    }

    private sealed class Source(LineInConfig settings, ILogger<LineInService> logger)
    {
        internal LineInConfig Settings { get; } = settings;
        internal readonly RetryState Retry = new(settings.Name, logger);
        internal readonly CancellationTokenSource Stop = new();
        internal readonly PairingWindow Window = new();
        internal volatile string Status = "Connecting";
        internal volatile string? Pin;
        internal volatile bool Gesture;
        internal Task Worker = Task.CompletedTask;

        internal async Task CloseAsync()
        {
            Stop.Cancel();
            try
            {
                await Worker;
            }
            catch (OperationCanceledException) when (Stop.IsCancellationRequested) { }
            finally { Stop.Dispose(); }
        }
    }

    internal async Task InitializeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_loaded)
                return;
            foreach (var entry in config.LoadLineIns())
                Start(entry);
            _loaded = true;
        }
        finally { _gate.Release(); }
    }

    internal async Task<LineInStatus[]> ListAsync()
    {
        await _gate.WaitAsync();
        try
        {
            return _sources.Select(s => new LineInStatus(s.Settings.IdentityId, s.Settings.Name,
                s.Settings.Device, s.Status, s.Pin, s.Gesture)).ToArray();
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> AddAsync(string name, string device, string? server)
    {
        await InitializeAsync();
        await _gate.WaitAsync();
        try
        {
            if (_sources.Any(s => s.Settings.Device == device ||
                s.Settings.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return false;
            var entry = new LineInConfig { IdentityId = Guid.NewGuid(), Name = name, Device = device, Server = server };
            config.SaveLineIns(_sources.Select(s => s.Settings).Append(entry));
            Start(entry);
            return true;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> OpenWindowAsync(Guid id)
    {
        await _gate.WaitAsync();
        try
        {
            var source = _sources.Find(s => s.Settings.IdentityId == id);
            if (source is not { Gesture: true })
                return false;
            source.Window.Open();
            source.Gesture = false;
            return true;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> DeleteAsync(Guid id)
    {
        await _gate.WaitAsync();
        try
        {
            var source = _sources.Find(s => s.Settings.IdentityId == id);
            if (source == null)
                return false;
            config.SaveLineIns(_sources.Where(s => s != source).Select(s => s.Settings));
            await source.CloseAsync();
            _sources.Remove(source);
            try
            {
                PlayerIdentity.Delete(configPath, id);
            }
            catch
            {
                Start(source.Settings);
                config.SaveLineIns(_sources.Select(s => s.Settings));
                throw;
            }
            return true;
        }
        finally { _gate.Release(); }
    }

    private void Start(LineInConfig entry)
    {
        var source = new Source(entry, logs.CreateLogger<LineInService>());
        _sources.Add(source);
        source.Worker = Task.Run(() => RunAsync(source, source.Stop.Token));
    }

    private async Task RunAsync(Source source, CancellationToken ct)
    {
        var entry = source.Settings;
        while (!ct.IsCancellationRequested)
        {
            var discovering = false;
            try
            {
                var devices = await LineInCapture.DevicesAsync(mock, ct);
                if (!devices.Any(d => d.Id == entry.Device))
                    source.Status = source.Retry.InputUnavailable();
                else
                {
                    discovering = entry.Server == null;
                    var uri = entry.Server == null ? await discover(ct) : new Uri(entry.Server);
                    discovering = false;
                    await ConnectAsync(source, uri, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                source.Status = source.Retry.Failed(ex, discovering);
            }
            finally
            {
                source.Pin = null;
                source.Gesture = false;
            }
            await Task.Delay(source.Retry.Delay, ct);
        }
    }

    private async Task ConnectAsync(Source source, Uri uri, CancellationToken ct)
    {
        var entry = source.Settings;
        var (identity, records) = PlayerIdentity.Open(configPath, entry.IdentityId);
        var directory = PlayerIdentity.DirectoryFor(configPath, entry.IdentityId);
        await using var capture = new LineInCapture(entry.Device, mock);
        await using var client = SendspinClientService.CreateForDial(logs, new SendspinClientOptions
        {
            Identity = identity,
            PairingRecordStore = records,
            PairingCodeLockoutStore = new FilePairingCodeLockoutStore(Path.Combine(directory, "lockout.json")),
            PairingWindow = source.Window,
            PresentPairingCodeAsync = (code, token) =>
            {
                source.Pin = string.Join(" ", code.Groups);
                token.Register(() => source.Pin = null);
                return ValueTask.CompletedTask;
            },
            Capabilities = new ClientCapabilities
            {
                ClientName = entry.Name,
                Roles = ["source@v1"],
                SourceRoleSupport = new(),
                PairingCodeMethods = ["dynamic_pairing_code"]
            },
            CaptureDevice = capture
        }, new ConnectionOptions { AutoReconnect = false });
        client.PairingGestureRequested += (_, _) => source.Gesture = true;
        await client.ConnectAsync(uri, ct);
        source.Retry.Connected();
        var nextCheck = DateTime.UtcNow.AddSeconds(5);
        while (client.ConnectionState == ConnectionState.Connected)
        {
            if (capture.Failed)
            {
                source.Status = "Capture failed - retrying";
                return;
            }
            if (DateTime.UtcNow >= nextCheck)
            {
                if (!(await LineInCapture.DevicesAsync(mock, ct)).Any(d => d.Id == entry.Device))
                {
                    source.Status = source.Retry.InputUnavailable();
                    return;
                }
                nextCheck = DateTime.UtcNow.AddSeconds(5);
            }
            source.Status = capture.Streaming ? "Streaming" :
                client.TrustLevel == SendspinTrustLevel.Paired ? "Ready" : "Pair in Music Assistant";
            await Task.Delay(500, ct);
        }
        source.Status = "Disconnected - retrying";
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await Task.WhenAll(_sources.Select(s => s.CloseAsync()));
        }
        finally { _gate.Release(); }
    }
}

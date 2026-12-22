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

    private sealed class Source(LineInConfig settings)
    {
        internal LineInConfig Settings { get; } = settings;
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
        var source = new Source(entry);
        _sources.Add(source);
        source.Worker = Task.Run(() => RunAsync(source, source.Stop.Token));
    }

    private async Task RunAsync(Source source, CancellationToken ct)
    {
        var entry = source.Settings;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var devices = await LineInCapture.DevicesAsync(mock, ct);
                if (!devices.Any(d => d.Id == entry.Device))
                    source.Status = "Input unavailable - retrying";
                else
                    await ConnectAsync(source, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logs.CreateLogger<LineInService>().LogWarning("Line-in connection failed ({Type})", ex.GetType().Name);
                source.Status = "Connection failed - retrying";
            }
            finally
            {
                source.Pin = null;
                source.Gesture = false;
            }
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    private async Task ConnectAsync(Source source, CancellationToken ct)
    {
        var entry = source.Settings;
        source.Status = "Connecting";
        var uri = entry.Server == null ? await discover(ct) : new Uri(entry.Server);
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
                    source.Status = "Input unavailable - retrying";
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

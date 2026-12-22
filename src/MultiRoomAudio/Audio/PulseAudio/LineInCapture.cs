using System.Runtime.InteropServices;
using System.Text.Json;
using Sendspin.SDK.Audio.Source;
using Sendspin.SDK.Models;
using Sendspin.SDK.Synchronization;
using static MultiRoomAudio.Audio.PulseAudio.PulseAudioNative;

namespace MultiRoomAudio.Audio.PulseAudio;

internal record LineInDevice(string Id, string Description);

internal sealed class LineInCapture(string device, bool mock) : IAudioCaptureDevice
{
    private CancellationTokenSource? _stop;
    private Task? _pump;
    internal bool Streaming => _pump is { IsCompleted: false };
    internal bool Failed => _pump?.IsFaulted == true;
    public AudioFormat Format { get; } = new() { Codec = "pcm", SampleRate = 48000, Channels = 2, BitDepth = 16 };
    public event EventHandler<CapturedAudio>? AudioCaptured;

    internal static async Task<LineInDevice[]> DevicesAsync(bool mock, CancellationToken ct)
    {
        if (mock)
            return [new("mock.line-in", "Mock line-in")];

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        var result = await PactlCommandRunner.RunAsync(["--format=json", "list", "sources"], timeout.Token);
        if (result.ExitCode != 0)
            return [];
        return ParseDevices(result.Output);
    }

    internal static LineInDevice[] ParseDevices(string json)
    {
        using var sources = JsonDocument.Parse(json);
        return sources.RootElement.EnumerateArray()
            .Where(s => s.GetProperty("name").GetString() is { Length: > 0 } name &&
                !name.EndsWith(".monitor", StringComparison.OrdinalIgnoreCase) &&
                (!s.TryGetProperty("properties", out var props) ||
                    !props.TryGetProperty("device.class", out var kind) || kind.GetString() != "monitor") &&
                (!s.TryGetProperty("monitor_of_sink", out var sink) || sink.ToString() is "" or "n/a" or "4294967295"))
            .Select(s => new LineInDevice(s.GetProperty("name").GetString()!, s.GetProperty("description").GetString()!))
            .ToArray();
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await StopAsync();
        if (!(await DevicesAsync(mock, cancellationToken)).Any(d => d.Id == device))
            throw new IOException("Line-in device unavailable");

        _stop = new();
        _pump = mock ? SimulateAsync(_stop.Token) : RecordAsync(_stop.Token);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_stop == null)
            return;
        _stop.Cancel();
        try
        {
            await _pump!;
        }
        catch (OperationCanceledException) { }
        catch (IOException) { } // The connection loop reports failed capture and retries.
        finally
        {
            _stop.Dispose();
            _stop = null;
            _pump = null;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private void Emit(byte[] pcm, long timestamp) =>
        AudioCaptured?.Invoke(this, new CapturedAudio(pcm, timestamp));

    private async Task SimulateAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        var silence = new byte[3840];
        while (await timer.WaitForNextTickAsync(ct))
            Emit(silence, HighPrecisionTimer.Shared.GetCurrentTimeMicroseconds() - 20000);
    }

    private async Task RecordAsync(CancellationToken ct)
    {
        var loop = MainloopNew();
        if (loop == IntPtr.Zero)
            throw new IOException("Cannot create PulseAudio main loop");
        IntPtr context = IntPtr.Zero, stream = IntPtr.Zero;
        try
        {
            context = ContextNew(MainloopGetApi(loop), "MultiRoom Audio line-in");
            if (context == IntPtr.Zero || ContextConnect(context, null, 0, IntPtr.Zero) < 0)
                throw new IOException("Cannot connect to PulseAudio");

            var spec = new SampleSpec { Format = SampleFormat.S16LE, Rate = 48000, Channels = 2 };
            var attr = new BufferAttr { MaxLength = BytesForMs(ref spec, 100), FragSize = BytesForMs(ref spec, 20) };
            var deadline = Environment.TickCount64 + 5000;
            // One owner, nonblocking iterations: cancellation also releases a silent or unplugged input.
            while (!ct.IsCancellationRequested)
            {
                if (MainloopIterate(loop, 0, IntPtr.Zero) < 0 || ContextGetState(context) >= ContextState.Failed)
                    throw new IOException("PulseAudio disconnected");
                if (stream == IntPtr.Zero && ContextGetState(context) == ContextState.Ready)
                {
                    stream = StreamNew(context, "Line-in", ref spec, IntPtr.Zero);
                    // Never let PulseAudio rescue an unplugged stream onto a different microphone.
                    if (stream == IntPtr.Zero || StreamConnectRecord(stream, device, ref attr,
                        StreamFlags.DontMove | StreamFlags.AdjustLatency | StreamFlags.AutoTimingUpdate) < 0)
                        throw new IOException("Cannot open line-in");
                }
                var state = stream == IntPtr.Zero ? StreamState.Unconnected : StreamGetState(stream);
                if (state == StreamState.Ready)
                    Drain(stream);
                else if (state >= StreamState.Failed || Environment.TickCount64 >= deadline)
                    throw new IOException("Line-in disconnected or timed out");
                await Task.Delay(5, ct);
            }
        }
        finally
        {
            if (stream != IntPtr.Zero)
            {
                StreamDisconnect(stream);
                StreamUnref(stream);
            }
            if (context != IntPtr.Zero)
            {
                ContextDisconnect(context);
                ContextUnref(context);
            }
            MainloopFree(loop);
        }
    }

    private void Drain(IntPtr stream)
    {
        while (true)
        {
            if (StreamPeek(stream, out var data, out var length) < 0)
                throw new IOException("Cannot read line-in");
            if (length == 0)
                return;
            var pcm = new byte[length];
            if (data != IntPtr.Zero) // A PulseAudio hole represents silence.
                Marshal.Copy(data, pcm, 0, pcm.Length);
            var delay = StreamGetLatency(stream, out var latency, out _) == 0
                ? (long)latency : pcm.Length * 1000000L / 192000;
            if (StreamDrop(stream) < 0)
                throw new IOException("Cannot release line-in buffer");
            Emit(pcm, HighPrecisionTimer.Shared.GetCurrentTimeMicroseconds() - delay);
        }
    }
}

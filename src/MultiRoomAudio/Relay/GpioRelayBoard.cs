using System.Device.Gpio;
using System.Device.Gpio.Drivers;
using System.Runtime.InteropServices;
using MultiRoomAudio.Models;

namespace MultiRoomAudio.Relay;

internal interface IGpioOutputs : IDisposable
{
    void OpenOutput(int line, bool high);
    void Write(int line, bool high);
}

internal sealed class GpioOutputs(GpioController controller) : IGpioOutputs
{
    internal static IGpioOutputs Create()
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Local GPIO requires Linux.");

        var chip = FindHeader(Directory.EnumerateFiles("/dev", "gpiochip*"), Probe);
        return new GpioOutputs(new GpioController(new LibGpiodDriver(chip)));
    }

    internal static int FindHeader(IEnumerable<string> paths, Func<int, (string? Name, string? Label)> probe)
    {
        int? selected = null;
        string? name = null;
        string? failure = null;
        foreach (var path in paths)
        {
            if (!int.TryParse(Path.GetFileName(path).AsSpan("gpiochip".Length), out var number) || number < 0)
                continue;

            (string? Name, string? Label) chip;
            try
            {
                chip = probe(number);
            }
            catch (IOException ex)
            {
                failure ??= $"{path}: {ex.Message}";
                continue;
            }

            if (chip.Name == null || chip.Label is not ("pinctrl-rp1" or "pinctrl-bcm2711" or "pinctrl-bcm2835"))
                continue;

            // The same kernel chip may appear as both gpiochip0 and gpiochip4.
            if (name != null && name != chip.Name)
                throw new IOException("Multiple Raspberry Pi header chips found. Map only the header chip.");
            name = chip.Name;
            selected ??= number;
        }

        return selected ?? throw new IOException(failure ?? "No Raspberry Pi header chip found under /dev/gpiochip*.");
    }

    // The v1 managed iterator can dereference a null native handle if any chip is inaccessible.
    private static (string? Name, string? Label) Probe(int number)
    {
        var chip = gpiod_chip_open_by_number(number);
        if (chip == IntPtr.Zero)
            throw new IOException(Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError()));
        try
        {
            return (Marshal.PtrToStringUTF8(gpiod_chip_name(chip)), Marshal.PtrToStringUTF8(gpiod_chip_label(chip)));
        }
        finally
        {
            gpiod_chip_close(chip);
        }
    }

    [DllImport("libgpiod.so.2", SetLastError = true)]
    private static extern IntPtr gpiod_chip_open_by_number(int number);

    [DllImport("libgpiod.so.2")]
    private static extern IntPtr gpiod_chip_name(IntPtr chip);

    [DllImport("libgpiod.so.2")]
    private static extern IntPtr gpiod_chip_label(IntPtr chip);

    [DllImport("libgpiod.so.2")]
    private static extern void gpiod_chip_close(IntPtr chip);

    public void OpenOutput(int line, bool high) =>
        controller.OpenPin(line, PinMode.Output, high ? PinValue.High : PinValue.Low);

    public void Write(int line, bool high) => controller.Write(line, high ? PinValue.High : PinValue.Low);
    public void Dispose() => controller.Dispose();
}

/// <summary>Local header lines exposed as one-based logical relay channels.</summary>
internal sealed class GpioRelayBoard(string id, GpioSettings? settings, Func<IGpioOutputs> create) : IRelayBoard
{
    private IGpioOutputs? _outputs;
    private bool _disposed;
    private readonly int[] _lines = settings?.Lines ?? [];
    private readonly bool _activeLow = settings?.ActiveLow == true;

    public string SerialNumber => id;
    public int ChannelCount => _lines.Length;
    public bool IsConnected => _outputs != null;
    public int CurrentState { get; private set; }
    internal string? Error { get; private set; }

    public bool Open()
    {
        if (_disposed || IsConnected)
            return IsConnected;
        Error = GpioSettings.Validate(settings);
        if (Error != null)
            return false;

        int? opening = null;
        try
        {
            _outputs = create();
            foreach (var line in _lines)
            {
                opening = line;
                _outputs.OpenOutput(line, _activeLow);
            }
            CurrentState = 0;
            return true;
        }
        catch (Exception ex)
        {
            Error = opening == null
                ? $"Cannot open GPIO chip. Check device mapping and permissions: {ex.GetBaseException().Message}"
                : $"Cannot open GPIO line {opening}. Check permissions and whether it is in use: {ex.Message}";
            Close();
            return false;
        }
    }

    public bool OpenBySerial(string serialNumber) => Open();

    public bool SetRelay(int channel, bool on)
    {
        if (_outputs == null || channel < 1 || channel > ChannelCount)
            return false;
        var mask = 1 << (channel - 1);
        _outputs.Write(_lines[channel - 1], on != _activeLow);
        CurrentState = on ? CurrentState | mask : CurrentState & ~mask;
        return true;
    }

    public RelayState GetRelay(int channel)
    {
        if (!IsConnected || channel < 1 || channel > ChannelCount)
            return RelayState.Unknown;
        return (CurrentState & (1 << (channel - 1))) == 0 ? RelayState.Off : RelayState.On;
    }

    public bool AllOff()
    {
        for (int channel = 1; channel <= ChannelCount; channel++)
            if (!SetRelay(channel, false))
                return false;
        return IsConnected;
    }

    public void Close()
    {
        _outputs?.Dispose();
        _outputs = null;
    }

    public void Dispose()
    {
        Close();
        _disposed = true;
    }
}

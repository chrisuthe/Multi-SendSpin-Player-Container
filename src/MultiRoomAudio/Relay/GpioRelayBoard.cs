using System.Device.Gpio;
using System.Device.Gpio.Drivers;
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
        if (!OperatingSystem.IsLinux() || !Directory.EnumerateFiles("/dev", "gpiochip*").Any())
            throw new IOException("No /dev/gpiochip device found. Map the Raspberry Pi header chip into the container.");

        var chips = LibGpiodDriver.GetAvailableChips()
            .Where(c => c.Label is "pinctrl-rp1" or "pinctrl-bcm2711" or "pinctrl-bcm2835")
            .ToArray();
        if (chips.Length != 1)
            throw new IOException("Cannot identify a unique Pi header chip. Check /dev/gpiochip permissions and mapping.");

        return new GpioOutputs(new GpioController(new LibGpiodDriver(chips[0].Id)));
    }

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

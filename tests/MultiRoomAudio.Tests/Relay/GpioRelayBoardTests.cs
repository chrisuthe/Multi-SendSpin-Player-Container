using MultiRoomAudio.Models;
using MultiRoomAudio.Relay;
using MultiRoomAudio.Tests.Services;
using Xunit;

namespace MultiRoomAudio.Tests.Relay;

public class GpioRelayBoardTests
{
    [Fact]
    public void SkipsUnreadableChipsAndNonHeaderLabels()
    {
        var selected = GpioOutputs.FindHeader(["/dev/gpiochip0", "/dev/gpiochip1", "/dev/gpiochip4"], number => number switch
        {
            0 => throw new IOException("Permission denied"),
            1 => ("gpiochip1", "raspberrypi-exp-gpio"),
            _ => ("gpiochip4", "pinctrl-rp1")
        });
        Assert.Equal(4, selected);
    }

    [Fact]
    public void AliasesAreOneChipButDistinctHeadersAreAmbiguous()
    {
        string[] paths = ["/dev/gpiochip0", "/dev/gpiochip4"];
        Assert.Equal(0, GpioOutputs.FindHeader(paths, _ => ("gpiochip0", "pinctrl-rp1")));
        Assert.Throws<IOException>(() => GpioOutputs.FindHeader(paths, n => ($"gpiochip{n}", "pinctrl-rp1")));
    }

    private sealed class Outputs : IGpioOutputs
    {
        public List<(int Line, bool High)> Opens { get; } = [];
        public List<(int Line, bool High)> Writes { get; } = [];
        public int? Busy { get; init; }
        public bool Disposed { get; private set; }

        public void OpenOutput(int line, bool high)
        {
            if (line == Busy)
                throw new IOException("busy");
            Opens.Add((line, high));
        }

        public void Write(int line, bool high) => Writes.Add((line, high));
        public void Dispose() => Disposed = true;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OpensInactiveAndSwitchesInChannelOrder(bool activeLow)
    {
        var outputs = new Outputs();
        var settings = new GpioSettings { Lines = [27, 17], ActiveLow = activeLow };
        using var board = new GpioRelayBoard("GPIO:test", settings, () => outputs);
        Assert.True(board.Open());
        Assert.Equal([(27, activeLow), (17, activeLow)], outputs.Opens);
        Assert.Empty(outputs.Writes);
        Assert.True(board.SetRelay(2, true));
        Assert.Equal(2, board.CurrentState);
        Assert.Equal(RelayState.On, board.GetRelay(2));
        Assert.True(board.AllOff());
        Assert.Equal([(17, !activeLow), (27, activeLow), (17, activeLow)], outputs.Writes);
        Assert.Equal(0, board.CurrentState);
    }

    [Fact]
    public void BusyLineReleasesEarlierRequests()
    {
        var outputs = new Outputs { Busy = 22 };
        using var board = new GpioRelayBoard("GPIO:test", new() { Lines = [17, 22], ActiveLow = true }, () => outputs);
        Assert.False(board.Open());
        Assert.Contains("line 22", board.Error);
        Assert.True(outputs.Disposed);
        Assert.False(board.IsConnected);
    }

    [Theory]
    [InlineData(17, 17)]
    [InlineData(-1, 2)]
    [InlineData(1, 28)]
    public async Task InvalidWiringIsNotSaved(int first, int second)
    {
        await using var service = TriggerTestHarness.CreateMockService();
        Assert.Throws<ArgumentException>(() => service.AddBoard("GPIO:test", null, 2,
            gpio: new() { Lines = [first, second], ActiveLow = false }));
        Assert.Null(service.GetBoardStatus("GPIO:test"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExistingYamlAndGpioSurviveRestart(bool activeLow)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "triggers.yaml"), """
                enabled: true
                boards:
                - board_id: VIRTUAL:existing
                  board_type: Virtual
                  channel_count: 8
                """);
            await using (var service = TriggerTestHarness.CreateMockService(configPath: dir.FullName))
            {
                await service.InitializeAsync(default);
                Assert.True(service.GetBoardStatus("VIRTUAL:existing")!.IsConnected);
                Assert.True(service.AddBoard("GPIO:test", null, 8, gpio: new() { Lines = [22, 17, 27], ActiveLow = activeLow }));
                Assert.Throws<ArgumentException>(() => service.AddBoard("GPIO:other", null, 1,
                    gpio: new() { Lines = [17], ActiveLow = true }));
            }
            await using var restarted = TriggerTestHarness.CreateMockService(configPath: dir.FullName);
            await restarted.InitializeAsync(default);
            Assert.True(restarted.SetOverride("GPIO:test", 3, true));
            var status = restarted.GetBoardStatus("GPIO:test")!;
            Assert.Equal(3, status.ChannelCount);
            Assert.Equal([22, 17, 27], status.Gpio!.Lines);
            Assert.Equal(activeLow, status.Gpio.ActiveLow);
            Assert.Equal(4, status.CurrentRelayStates);
        }
        finally
        {
            dir.Delete(true);
        }
    }
}

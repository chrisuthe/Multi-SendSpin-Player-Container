using MultiRoomAudio.Models;
using MultiRoomAudio.Relay;
using Xunit;

namespace MultiRoomAudio.Tests.Services;

public class FtdiIdentityTests
{
    private sealed class Devices : IRelayDeviceEnumerator
    {
        public List<FtdiDeviceInfo> Boards { get; } = new();
        public bool IsHardwareAvailable => true;
        public List<FtdiDeviceInfo> GetFtdiDevices() => FtdiDeviceInfo.ResolveIdentities(Boards);
        public List<RelayDeviceInfo> GetAllDevices() => GetFtdiDevices().Select(RelayDeviceInfo.FromFtdi).ToList();
    }

    [Theory]
    [InlineData("AQ02IRSH")]
    [InlineData("FTDI:12345678")]
    public void UniqueSerial_FollowsBoardButRefusesAmbiguousReconnect(string serial)
    {
        var devices = new Devices { Boards = { new(0, serial, null, false, "1-2") } };
        var service = TriggerTestHarness.CreateMockService(devices);
        var board = Assert.Single(service.GetAllAvailableDevices());
        Assert.False(board.IsPathBased);
        Assert.False(board.BoardId.StartsWith("FTDI:", StringComparison.Ordinal));
        service.SetEnabled(true);
        service.AddBoard(board.BoardId, "Amp", 8);
        service.SetEnabled(false);
        Assert.Equal(serial, service.GetBoardStatus(board.BoardId)!.SerialNumber);
        devices.Boards[0] = devices.Boards[0] with { UsbPath = "2-3" };
        Assert.Equal(board.BoardId, Assert.Single(service.GetAllAvailableDevices()).BoardId);
        service.SetEnabled(true);
        Assert.True(service.GetBoardStatus(board.BoardId)!.IsConnected);
        Assert.False(service.GetBoardStatus(board.BoardId)!.IsPortBased);

        service.SetEnabled(false);
        devices.Boards.Add(new(1, serial, null, false, "1-2"));
        service.SetEnabled(true);
        Assert.False(service.GetBoardStatus(board.BoardId)!.IsConnected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("CLONE")]
    public void MissingOrDuplicateSerial_UsesDistinctPorts(string? serial)
    {
        var devices = new Devices
        {
            Boards = { new(0, serial, null, false, "1-1"), new(1, serial, null, false, "1-2") }
        };
        var boards = devices.GetAllDevices();
        Assert.All(boards, b =>
        {
            Assert.True(b.IsPathBased);
            Assert.Equal($"FTDI:{FtdiDeviceInfo.StableHash(b.UsbPath!)}", b.BoardId);
            Assert.Equal(serial, b.SerialNumber);
        });
        Assert.NotEqual(boards[0].BoardId, boards[1].BoardId);
    }

    [Fact]
    public void SerialMatchingAnotherBoardsPortId_IsNotHiddenAsLegacyAlias()
    {
        var id = $"FTDI:{FtdiDeviceInfo.StableHash("1-1")}";
        var devices = new Devices { Boards = { new(0, id, null, false, "1-2") } };
        var service = TriggerTestHarness.CreateMockService(devices);
        service.AddBoard(id, "Amp", 8);
        Assert.NotEqual(id, Assert.Single(service.GetAllAvailableDevices()).BoardId);
    }

    [Fact]
    public async Task SavedPort_ReloadsAssignmentsWithoutOfferingSerialAlias()
    {
        var devices = new Devices { Boards = { new(0, "AQ02IRSH", null, false, "1-2") } };
        var path = Directory.CreateTempSubdirectory();
        try
        {
            var id = $"FTDI:{FtdiDeviceInfo.StableHash("1-2")}";
            var service = TriggerTestHarness.CreateMockService(devices, path.FullName);
            service.AddBoard(id, "Amp", 8);
            service.ConfigureTrigger(id, 1, new List<string> { "zoneA" }, 30, "Living Room");

            var restarted = TriggerTestHarness.CreateMockService(devices, path.FullName);
            await restarted.InitializeAsync(CancellationToken.None);
            Assert.Equal(id, Assert.Single(restarted.GetAllAvailableDevices()).BoardId);
            Assert.Equal(id, Assert.Single(restarted.GetAvailableDevices()).GetBoardId());
            restarted.SetEnabled(true);
            var status = restarted.GetBoardStatus(id)!;
            Assert.True(status.IsPortBased);
            Assert.True(status.IsConnected);
            Assert.Equal("Living Room", status.Triggers[0].ZoneName);
            Assert.Equal("zoneA", Assert.Single(status.Triggers[0].CustomSinkNames));
        }
        finally
        {
            path.Delete(recursive: true);
        }
    }
}

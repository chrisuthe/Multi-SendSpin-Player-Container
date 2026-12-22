using Microsoft.Extensions.Logging.Abstractions;
using MultiRoomAudio.Models;
using MultiRoomAudio.Services;
using MultiRoomAudio.Utilities;
using Xunit;

namespace MultiRoomAudio.Tests.Services;

public class RemapSinkTests
{
    [Theory]
    [InlineData(1, "mono", "rear-right")]
    [InlineData(2, "front-left,front-right", "rear-left,rear-right")]
    public void RemapArgs_RouteOnlyToSelectedChannels(int channels, string output, string master)
    {
        var args = PaModuleRunner.BuildRemapArgs("room", "card", channels, output, master, false);

        Assert.Contains($"channel_map={output}", args);
        Assert.Contains($"master_channel_map={master}", args);
        Assert.Contains("remix=false", args);
    }

    [Fact]
    public void SavedRemaps_DisableOnlyLegacyMonoDefault()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                # [MRA-IMPORTED] load-module module-remap-sink sink_name=imported master=card \
                # [MRA-IMPORTED] channels=1 channel_map=mono master_channel_map=rear-right remix=yes
                load-module module-remap-sink sink_name=legacy master=card channels=1 channel_map=mono master_channel_map=rear-right remix=yes
                """);
            var parser = new DefaultPaParser(NullLogger<DefaultPaParser>.Instance, path);
            var legacy = Mono("legacy");
            var imported = Mono("imported");
            var intentional = Mono("intentional");
            intentional.RemixExplicit = true;
            var stereo = Mono("stereo");
            stereo.Channels = 2;
            stereo.ChannelMappings =
            [
                new() { OutputChannel = "front-left", MasterChannel = "rear-left" },
                new() { OutputChannel = "front-right", MasterChannel = "rear-right" }
            ];

            CustomSinksService.FixLegacyMonoRemix([legacy, imported, intentional, stereo], parser);

            Assert.False(legacy.Remix);
            Assert.True(imported.Remix);
            Assert.True(intentional.Remix);
            Assert.True(stereo.Remix);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static CustomSinkConfiguration Mono(string name) => new()
    {
        Name = name,
        Type = CustomSinkType.Remap,
        MasterSink = "card",
        Channels = 1,
        ChannelMappings = [new() { OutputChannel = "mono", MasterChannel = "rear-right" }],
        Remix = true
    };
}

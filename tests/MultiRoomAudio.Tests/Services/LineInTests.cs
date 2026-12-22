using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MultiRoomAudio.Audio.PulseAudio;
using MultiRoomAudio.Models;
using MultiRoomAudio.Services;
using Sendspin.SDK.Connection;
using Xunit;

namespace MultiRoomAudio.Tests.Services;

public sealed class LineInTests
{
    [Fact]
    public void OfflineRetriesBackOffAndWarnOnlyOnTransitions()
    {
        var logger = new CapturingLogger<LineInService>();
        var retry = new LineInService.RetryState("Vinyl", logger);
        var offline = new InvalidOperationException("private detail");
        foreach (var seconds in new[] { 5, 10, 20, 40, 60, 60 })
        {
            retry.Failed(offline, discovering: true);
            Assert.Equal(TimeSpan.FromSeconds(seconds), retry.Delay);
        }
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("mDNS", warning.Message);

        var legacy = new SendspinHandshakeException(HandshakeFailureKind.LegacyServer, "private detail");
        Assert.Equal("Requires Music Assistant 2.10.7 or later", retry.Failed(legacy));
        retry.Failed(legacy);
        Assert.Equal(2, logger.Entries.Count);
        Assert.Contains("LegacyServer", logger.Entries[1].Message);
        Assert.All(logger.Entries, e => Assert.DoesNotContain("private detail", e.Message));

        retry.Connected();
        retry.Failed(legacy);
        Assert.Equal(TimeSpan.FromSeconds(5), retry.Delay);
        Assert.Equal(3, logger.Entries.Count);
    }

    [Fact]
    public void VersionRejectionShowsUpgradeHintButTransientDisconnectDoesNot()
    {
        var retry = new LineInService.RetryState("Vinyl", NullLogger<LineInService>.Instance);
        var rejected = new SendspinHandshakeException(HandshakeFailureKind.ServerError, "unsupported_version");
        Assert.Equal("Requires Music Assistant 2.10.7 or later", retry.Failed(rejected));
        Assert.DoesNotContain("Requires", retry.Failed(new SendspinHandshakeException(HandshakeFailureKind.ConnectionClosed)));
    }

    [Fact]
    public void MissingInputKeepsShortPollEvenAfterConnectionFailures()
    {
        var logger = new CapturingLogger<LineInService>();
        var retry = new LineInService.RetryState("Vinyl", logger);
        retry.Failed(new TimeoutException());
        retry.Failed(new TimeoutException());
        retry.InputUnavailable();
        retry.InputUnavailable();
        Assert.Equal(TimeSpan.FromSeconds(5), retry.Delay);
        Assert.Equal(2, logger.Entries.Count);
        Assert.Contains("Input unavailable", logger.Entries[1].Message);
    }

    [Fact]
    public void PlaybackStillQualifiesForMusicAssistantGuestApproval()
    {
        var caps = PlayerManagerService.PlaybackCapabilities(new PlayerCreateRequest { Name = "Office" },
            [], 30000, new VersionService());
        Assert.True(caps.UnpairedAccessEnabled);
        Assert.Equal(["controller@v1", "player@v1", "metadata@v1"], caps.Roles);
    }

    [Fact]
    public void SourcesExcludeMonitorDevices()
    {
        var devices = LineInCapture.ParseDevices("""
            [
              {"name":"out.monitor","description":"Sink"},
              {"name":"loop","description":"Loop","properties":{"device.class":"monitor"}},
              {"name":"alias","description":"Alias","monitor_of_sink":0},
              {"name":"mic","description":"Microphone","monitor_of_sink":null}
            ]
            """);
        Assert.Equal("mic", Assert.Single(devices).Id);
    }

    [Fact]
    public async Task CapturesWholeStereoFramesOnlyBetweenStartAndStop()
    {
        await using var capture = new LineInCapture("mock.line-in", true);
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        capture.AudioCaptured += (_, audio) =>
        {
            Interlocked.Increment(ref count);
            first.TrySetResult(audio.Pcm.Length);
        };
        Assert.False(capture.Streaming);
        await capture.StartAsync();
        var bytes = await first.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(bytes > 0 && bytes % 4 == 0);
        await capture.StopAsync();
        var stopped = count;
        await Task.Delay(60);
        Assert.Equal(stopped, count);
        Assert.False(capture.Streaming);
    }

    [Fact]
    public async Task MissingInputNeverFallsBackToDefault()
    {
        await using var capture = new LineInCapture("unplugged", true);
        await Assert.ThrowsAsync<IOException>(() => capture.StartAsync());
        Assert.False(capture.Streaming);
    }

    [Fact]
    public async Task RestoresMissingInputAndDeletesOnlyItsOwnIdentity()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var env = TriggerTestHarness.CreateEnvironment(root.FullName);
            ConfigurationService Load() => new(NullLogger<ConfigurationService>.Instance, env);
            LineInService Create() => new(Load(), root.FullName, true, NullLoggerFactory.Instance,
                _ => throw new InvalidOperationException("No server expected"));
            var player = Guid.NewGuid();
            PlayerIdentity.Open(root.FullName, player);
            await using (var service = Create())
                Assert.True(await service.AddAsync("Record player", "missing", "ws://localhost:8927/sendspin"));
            var saved = Assert.Single(Load().LoadLineIns());
            Assert.Equal("ws://localhost:8927/sendspin", saved.Server);
            PlayerIdentity.Open(root.FullName, saved.IdentityId);
            await using var restored = Create();
            await restored.InitializeAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (Assert.Single(await restored.ListAsync()).Status == "Connecting")
                await Task.Delay(10, timeout.Token);
            var source = Assert.Single(await restored.ListAsync());
            Assert.Equal("Record player", source.Name);
            Assert.Contains("Input unavailable", source.Status);
            Assert.True(await restored.DeleteAsync(saved.IdentityId));
            Assert.Empty(Load().LoadLineIns());
            Assert.False(Directory.Exists(PlayerIdentity.DirectoryFor(root.FullName, saved.IdentityId)));
            Assert.True(Directory.Exists(PlayerIdentity.DirectoryFor(root.FullName, player)));
        }
        finally { root.Delete(true); }
    }
}

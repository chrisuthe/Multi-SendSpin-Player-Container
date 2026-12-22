using MultiRoomAudio.Audio;
using Sendspin.SDK.Audio;
using Sendspin.SDK.Models;
using Sendspin.SDK.Synchronization;
using Xunit;

namespace MultiRoomAudio.Tests.Audio;

public class PlaybackStartupTests
{
    [Fact]
    public void ScheduledSilence_DoesNotFinishStartupUntilFirstSamples()
    {
        var format = new AudioFormat { Codec = "pcm", SampleRate = 48000, Channels = 2, BitDepth = 16 };
        var clock = new KalmanClockSynchronizer();
        clock.ProcessMeasurement(0, 500, 500, 1000);
        clock.ProcessMeasurement(10000, 10500, 10500, 11000);
        using var buffer = new TimedAudioBuffer(format, clock);
        buffer.Write(new float[19200], 1_000_000);
        var logger = new CapturingLogger<BufferedAudioSampleSource>();
        long elapsedMs = 100;
        var source = new BufferedAudioSampleSource(buffer, () => elapsedMs * 1000, logger);
        source.TrackStartup(() => elapsedMs, beforeOutputMs: 25);
        var samples = new float[960];

        elapsedMs = 300;
        source.Read(samples, 0, samples.Length);
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("stream/start"));

        elapsedMs = 1000;
        source.Read(samples, 0, samples.Length);
        elapsedMs = 1010;
        source.Read(samples, 0, samples.Length);

        var entry = Assert.Single(logger.Entries, e => e.Message.Contains("stream/start"));
        Assert.Contains("stream/start to samples=1000ms, beforeOutput=25ms, outputInit=75ms, " +
            "sourceToFirstCallback=200ms, callbackToSamples=700ms, zeroReads=1", entry.Message);
    }
}

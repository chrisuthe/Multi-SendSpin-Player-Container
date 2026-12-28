using Microsoft.Extensions.Logging;
using MultiRoomAudio.Utilities;
using Sendspin.SDK.Synchronization;
using Xunit;

namespace MultiRoomAudio.Tests;

public class PrefixedLoggerTests
{
    private const string Correction =
        "⚡ Adaptive forgetting triggered (#{Count}): prediction error {Error:F0}μs > " +
        "threshold {Threshold:F0}μs. Scaling covariance by {Factor:F6} for faster recovery.";

    [Fact]
    public void InformationLevelKeepsOtherClockWarningsAndErrors()
    {
        var sink = new CapturingLogger<KalmanClockSynchronizer> { MinimumLevel = LogLevel.Information };
        var logger = new PrefixedLogger<KalmanClockSynchronizer>(sink, "[Study] ");

        logger.LogWarning(Correction, 77, 1200, 972, 4.0);
        logger.LogWarning("Dropping time measurement with non-positive round trip: {Rtt}μs", 0);
        logger.LogError(Correction, 78, 1300, 972, 4.0);

        Assert.Collection(sink.Entries,
            warning => Assert.Equal((LogLevel.Warning, "[Study] Dropping time measurement with non-positive round trip: 0μs"), warning),
            error => Assert.Equal(LogLevel.Error, error.Level));
    }

    [Fact]
    public void DebugLevelShowsClockCorrectionWithPlayerPrefix()
    {
        var sink = new CapturingLogger<KalmanClockSynchronizer> { MinimumLevel = LogLevel.Debug };
        var logger = new PrefixedLogger<KalmanClockSynchronizer>(sink, "[Study] ");

        logger.LogWarning(Correction, 77, 1200, 972, 4.0);

        var entry = Assert.Single(sink.Entries);
        Assert.Equal(LogLevel.Debug, entry.Level);
        Assert.StartsWith("[Study] ⚡ Adaptive forgetting triggered (#77):", entry.Message);
    }
}

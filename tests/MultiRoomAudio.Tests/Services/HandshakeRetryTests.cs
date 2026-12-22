using MultiRoomAudio.Services;
using Sendspin.SDK.Connection;
using Xunit;

namespace MultiRoomAudio.Tests.Services;

public class HandshakeRetryTests
{
    [Theory]
    [InlineData(HandshakeFailureKind.LegacyServer)]
    [InlineData(HandshakeFailureKind.ServerError)]
    [InlineData(HandshakeFailureKind.HandshakeRejected)]
    public void PossibleServerUpgrade_RetriesSlowlyUnlessPlayerCancelled(HandshakeFailureKind kind)
    {
        Assert.True(PlayerManagerService.ShouldRetryHandshakeSlowly(kind, CancellationToken.None));
        Assert.False(PlayerManagerService.ShouldRetryHandshakeSlowly(kind, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void TransientDisconnect_UsesNormalReconnectInsteadOfVersionError()
    {
        Assert.False(PlayerManagerService.ShouldRetryHandshakeSlowly(
            HandshakeFailureKind.ConnectionClosed, CancellationToken.None));
    }
}

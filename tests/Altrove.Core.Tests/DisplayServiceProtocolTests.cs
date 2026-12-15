using Altrove.Core.VirtualDisplay;

namespace Altrove.Core.Tests;

public class DisplayServiceProtocolTests
{
    [Fact]
    public void ReadyAndFailedRoundTrip()
    {
        Assert.Equal((3, (string?)null), DisplayServiceProtocol.ParseReply(DisplayServiceProtocol.Ready(3)));
        Assert.Equal((1, (string?)"il dispositivo non risponde"),
            DisplayServiceProtocol.ParseReply(DisplayServiceProtocol.Failed(1, "il dispositivo\r\nnon risponde")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("altrove-display x ok")]
    [InlineData("altrove-display 0 ok")]
    [InlineData("altrove-display 1 maybe")]
    [InlineData("altrove-display 1 ok extra")]
    public void OtherTextIsNotAReply(string? line) => Assert.Null(DisplayServiceProtocol.ParseReply(line));

    [Fact]
    public void ErrorWithoutReasonStillFails() =>
        Assert.NotNull(DisplayServiceProtocol.ParseReply("altrove-display 2 error")?.Error);

    [Fact]
    public void OffOnlyAfterTheLastConnection()
    {
        var leases = new DisplayLeases();
        leases.Acquire();
        leases.Acquire();
        Assert.Null(leases.Release());
        var token = leases.Release();
        Assert.NotNull(token);
        Assert.True(leases.StillIdle(token!.Value));
    }

    [Fact]
    public void AConnectionDuringTheDelayKeepsItOn()
    {
        var leases = new DisplayLeases();
        leases.Acquire();
        var token = leases.Release()!.Value;
        leases.Acquire();
        Assert.False(leases.StillIdle(token));
        // And when that one goes too, only the new token turns it off.
        var later = leases.Release()!.Value;
        Assert.False(leases.StillIdle(token));
        Assert.True(leases.StillIdle(later));
    }

    [Fact]
    public void ReleaseWithoutAcquireIsIgnored() => Assert.Null(new DisplayLeases().Release());
}

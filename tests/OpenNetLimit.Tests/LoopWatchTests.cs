using OpenNetLimit.Engine.Interception;
using Xunit;

namespace OpenNetLimit.Tests;

public sealed class LoopWatchTests
{
    [Fact]
    public void ALoopOnOneBatchForThreeSeconds_IsLetGoOnce_WhileTheOtherGoesOn_AndEndsOnceItsBack()
    {
        // The unbiased interrupt time, which a sleep and resume doesn't move.
        long now = 0;
        var network = new LoopWatch("network loop", () => now);
        var forward = new LoopWatch("forward loop", () => now);

        // Waiting for packets on an idle PC, for as long as it likes.
        now += 60_000;
        Assert.False(network.CheckStalled());
        network.Busy();
        now += LoopWatch.StallMs - 1;
        Assert.True(network.Done());
        Assert.False(network.CheckStalled());

        network.Busy();
        now += LoopWatch.StallMs - 1;
        Assert.False(network.CheckStalled());
        now += 1;
        Assert.True(network.CheckStalled());
        Assert.False(network.CheckStalled());
        Assert.False(network.Returned);
        // The other loop keeps handling its batches.
        forward.Busy();
        Assert.True(forward.Done());
        Assert.False(forward.CheckStalled());

        // Back from the batch it was stuck in, the loop ends there.
        Assert.False(network.Done());
        Assert.True(network.Returned);
        Assert.False(forward.Stalled);
    }
}

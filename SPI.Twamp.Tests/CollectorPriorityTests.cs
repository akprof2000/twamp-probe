using SPI.Twamp.Collector;
using SPI.Twamp.Server.Contracts;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace SPI.Twamp.Tests;

public sealed class CollectorPriorityTests
{
    private sealed class Clock : TimeProvider
    {
        public long Seconds { get; set; }
        public override long GetTimestamp() => Seconds;
        public override long TimestampFrequency => 1;
    }

    [Theory]
    [InlineData(90, 15)]
    [InlineData(10, 93)]
    public void ResourcePressureRequiresSustainedLoadAndStableRecovery(double cpu, double memory)
    {
        var clock = new Clock();
        var load = new CollectorLoad(new ConfigurationBuilder().Build(), clock);
        for (int i = 0; i < 2; i++) load.ObserveResources(cpu, memory);
        Assert.Null(load.Pressure("p"));
        load.ObserveResources(cpu, memory);
        Assert.NotNull(load.Pressure("p"));
        load.ObserveResources(10, 10);
        clock.Seconds = 50;
        load.ObserveResources(82, 10);
        clock.Seconds = 60;
        load.ObserveResources(10, 10);
        Assert.NotNull(load.Pressure("p"));
        clock.Seconds += 60;
        load.ObserveResources(10, 10);
        Assert.Null(load.Pressure("p"));
    }

    [Fact]
    public void SlowBatchIsLocalToProbeAndIncludesCooldownAfterCancellation()
    {
        var clock = new Clock();
        var load = new CollectorLoad(new ConfigurationBuilder().Build(), clock);
        clock.Seconds = 300;
        Assert.Null(load.Pressure("p"));
        load.StartBatch("p");
        clock.Seconds += 29;
        load.StartBatch("p");
        Assert.Null(load.Pressure("p"));
        clock.Seconds++;
        Assert.NotNull(load.Pressure("p"));
        Assert.Null(load.Pressure("other"));
        load.EndBatch("p");
        clock.Seconds += 59;
        Assert.NotNull(load.Pressure("p"));
        clock.Seconds++;
        Assert.Null(load.Pressure("p"));
    }

    [Fact]
    public void BusyOwnerOnlyYieldsToReadyPeerAndHealthyOwnerRetainsPriority()
    {
        var b = new CollectorPriority(1);
        var ready = new PeerPresence("a", 1, true);
        var busy = new PeerPresence("a", 1, false, true);
        Assert.True(b.ShouldCollect([busy, busy], true, true));
        Assert.True(b.ShouldCollect([null, null], true, true));
        Assert.False(b.ShouldCollect([busy, ready], true, true));
        Assert.False(b.ShouldCollect([ready, busy], true, true));
        Assert.False(b.ShouldCollect([ready], false, true));
        Assert.True(b.ShouldCollect([busy], false, true));
        Assert.False(b.ShouldCollect([busy, busy], true, false));
        Assert.False(b.ShouldCollect([null, ready], true, false));
        Assert.True(new CollectorPriority(0).ShouldCollect([busy,busy], true, false));
        var only = new CollectorPriority(0);
        Assert.True(only.ShouldCollect([], true, true));
        Assert.True(only.ShouldCollect([], true, false));
    }
    [Fact]
    public void WaitsThreeCyclesForEachHigherPriorityAndResetsAfterRecovery()
    {
        var firstReserve = new CollectorPriority(1);
        Assert.False(firstReserve.MayCollect([false]));
        Assert.False(firstReserve.MayCollect([false]));
        Assert.True(firstReserve.MayCollect([false]));
        Assert.False(firstReserve.MayCollect([true]));
        Assert.False(firstReserve.MayCollect([false]));
        var secondReserve = new CollectorPriority(2);
        for (int i = 0; i < 5; i++) Assert.False(secondReserve.MayCollect([false, false]));
        Assert.True(secondReserve.MayCollect([false, false]));
        Assert.False(secondReserve.MayCollect([false, true]));
        for (int i = 0; i < 2; i++) Assert.False(secondReserve.MayCollect([false, false]));
        Assert.True(secondReserve.MayCollect([false, false]));
    }
}

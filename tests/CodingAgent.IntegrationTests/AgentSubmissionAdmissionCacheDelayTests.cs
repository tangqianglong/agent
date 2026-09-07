using CodingAgent.Api.Jobs;

namespace CodingAgent.IntegrationTests;

public sealed class AgentSubmissionAdmissionCacheDelayTests
{
    [Fact]
    public void Apply_OnlyShortensTheMaximumCacheLifetime()
    {
        var samples = new Queue<double>([0, 0.5, 1]);
        var delay = new AgentSubmissionAdmissionCacheDelay(
            jitterRatio: 0.2,
            nextRandomDouble: () => samples.Dequeue());
        var maximum = TimeSpan.FromSeconds(2);

        Assert.Equal(TimeSpan.FromSeconds(2), delay.Apply(maximum));
        Assert.Equal(TimeSpan.FromSeconds(1.8), delay.Apply(maximum));
        Assert.Equal(TimeSpan.FromSeconds(1.6), delay.Apply(maximum));
    }

    [Fact]
    public void Apply_ClampsHostileSamplesWithoutExtendingTheMaximum()
    {
        var samples = new Queue<double>([double.NegativeInfinity, -1, 2, double.NaN]);
        var delay = new AgentSubmissionAdmissionCacheDelay(
            jitterRatio: 0.5,
            nextRandomDouble: () => samples.Dequeue());
        var maximum = TimeSpan.FromSeconds(10);

        Assert.Equal(TimeSpan.FromSeconds(7.5), delay.Apply(maximum));
        Assert.Equal(TimeSpan.FromSeconds(10), delay.Apply(maximum));
        Assert.Equal(TimeSpan.FromSeconds(5), delay.Apply(maximum));
        Assert.Equal(TimeSpan.FromSeconds(7.5), delay.Apply(maximum));
    }

    [Fact]
    public void Apply_ZeroJitterDoesNotInvokeRandomSource()
    {
        var delay = new AgentSubmissionAdmissionCacheDelay(
            jitterRatio: 0,
            nextRandomDouble: () => throw new InvalidOperationException("must not be called"));

        Assert.Equal(TimeSpan.FromSeconds(2), delay.Apply(TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(0.51)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Constructor_RejectsInvalidJitterRatio(double jitterRatio)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new AgentSubmissionAdmissionCacheDelay(jitterRatio));
    }

    [Fact]
    public void Apply_RejectsNonPositiveMaximumDelay()
    {
        var delay = new AgentSubmissionAdmissionCacheDelay(jitterRatio: 0.2);

        Assert.Throws<ArgumentOutOfRangeException>(() => delay.Apply(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => delay.Apply(TimeSpan.FromTicks(-1)));
    }
}

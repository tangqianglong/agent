using CodingAgent.Api.Jobs;

namespace CodingAgent.IntegrationTests;

public sealed class WorkerAdmissionRetryDelayTests
{
    [Fact]
    public void Apply_AddsOnlyBoundedPositiveJitter()
    {
        var samples = new Queue<double>([0, 0.5, 1]);
        var delay = new WorkerAdmissionRetryDelay(
            jitterRatio: 0.2,
            nextRandomDouble: () => samples.Dequeue());
        var minimum = TimeSpan.FromSeconds(5);

        Assert.Equal(TimeSpan.FromSeconds(5), delay.Apply(minimum));
        Assert.Equal(TimeSpan.FromSeconds(5.5), delay.Apply(minimum));
        Assert.Equal(TimeSpan.FromSeconds(6), delay.Apply(minimum));
    }

    [Fact]
    public void Apply_ClampsHostileSamplesWithoutViolatingBounds()
    {
        var samples = new Queue<double>([double.NegativeInfinity, -1, 2, double.NaN]);
        var delay = new WorkerAdmissionRetryDelay(
            jitterRatio: 0.5,
            nextRandomDouble: () => samples.Dequeue());
        var minimum = TimeSpan.FromSeconds(10);

        Assert.Equal(TimeSpan.FromSeconds(12.5), delay.Apply(minimum));
        Assert.Equal(TimeSpan.FromSeconds(10), delay.Apply(minimum));
        Assert.Equal(TimeSpan.FromSeconds(15), delay.Apply(minimum));
        Assert.Equal(TimeSpan.FromSeconds(12.5), delay.Apply(minimum));
    }

    [Fact]
    public void Apply_ZeroJitterDoesNotInvokeRandomSource()
    {
        var delay = new WorkerAdmissionRetryDelay(
            jitterRatio: 0,
            nextRandomDouble: () => throw new InvalidOperationException("must not be called"));

        Assert.Equal(TimeSpan.FromSeconds(5), delay.Apply(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(0.51)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Constructor_RejectsInvalidJitterRatio(double jitterRatio)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new WorkerAdmissionRetryDelay(jitterRatio));
    }

    [Fact]
    public void Apply_RejectsNonPositiveMinimumDelay()
    {
        var delay = new WorkerAdmissionRetryDelay(jitterRatio: 0.2);

        Assert.Throws<ArgumentOutOfRangeException>(() => delay.Apply(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => delay.Apply(TimeSpan.FromTicks(-1)));
    }
}

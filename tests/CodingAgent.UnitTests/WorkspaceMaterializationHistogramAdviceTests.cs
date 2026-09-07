using System.Diagnostics.Metrics;
using CodingAgent.Application.Observability;

namespace CodingAgent.UnitTests;

public sealed class WorkspaceMaterializationHistogramAdviceTests
{
    [Fact]
    public void Histograms_DeclareBoundedProductionScaleBuckets()
    {
        double[] expectedDurationSeconds =
            [0, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 900];
        long[] expectedEntries =
            [0, 1, 10, 100, 1_000, 10_000, 50_000, 100_000, 250_000];
        long[] expectedFiles =
            [0, 1, 10, 100, 1_000, 10_000, 50_000, 100_000];
        long[] expectedBytes =
            [0, 4_096, 65_536, 1_048_576, 16_777_216, 67_108_864, 268_435_456, 512_000_000, 1_000_000_000, 5_000_000_000];

        Assert.Equal(
            expectedDurationSeconds,
            Assert.IsType<InstrumentAdvice<double>>(
                AgentDiagnostics.RestrictedWorkspaceMaterializationDurationSeconds.Advice)
                .HistogramBucketBoundaries);
        Assert.Equal(
            expectedEntries,
            Assert.IsType<InstrumentAdvice<long>>(
                AgentDiagnostics.RestrictedWorkspaceMaterializationEntriesObserved.Advice)
                .HistogramBucketBoundaries);
        Assert.Equal(
            expectedFiles,
            Assert.IsType<InstrumentAdvice<long>>(
                AgentDiagnostics.RestrictedWorkspaceMaterializationFilesObserved.Advice)
                .HistogramBucketBoundaries);
        Assert.Equal(
            expectedBytes,
            Assert.IsType<InstrumentAdvice<long>>(
                AgentDiagnostics.RestrictedWorkspaceMaterializationBytesCompleted.Advice)
                .HistogramBucketBoundaries);
    }

    [Fact]
    public void HistogramBuckets_AreStrictlyIncreasingAndCoverConfiguredProductionLimits()
    {
        var duration = GetBoundaries(AgentDiagnostics.RestrictedWorkspaceMaterializationDurationSeconds);
        var entries = GetBoundaries(AgentDiagnostics.RestrictedWorkspaceMaterializationEntriesObserved);
        var files = GetBoundaries(AgentDiagnostics.RestrictedWorkspaceMaterializationFilesObserved);
        var bytes = GetBoundaries(AgentDiagnostics.RestrictedWorkspaceMaterializationBytesCompleted);

        AssertStrictlyIncreasing(duration);
        AssertStrictlyIncreasing(entries);
        AssertStrictlyIncreasing(files);
        AssertStrictlyIncreasing(bytes);
        Assert.Equal(900, duration[^1]);
        Assert.Equal(250_000, entries[^1]);
        Assert.Equal(100_000, files[^1]);
        Assert.Equal(5_000_000_000, bytes[^1]);
    }

    private static IReadOnlyList<T> GetBoundaries<T>(Histogram<T> histogram)
        where T : struct =>
        Assert.IsType<InstrumentAdvice<T>>(histogram.Advice).HistogramBucketBoundaries ??
        throw new InvalidOperationException("Histogram advice must declare explicit bucket boundaries.");

    private static void AssertStrictlyIncreasing<T>(IReadOnlyList<T> values)
        where T : struct, IComparable<T>
    {
        Assert.NotEmpty(values);
        for (var index = 1; index < values.Count; index++)
            Assert.True(values[index - 1].CompareTo(values[index]) < 0);
    }
}

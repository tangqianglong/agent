using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Evaluation;

public sealed class AgentRunEvaluationSummary
{
    public int TotalJobs { get; init; }
    public int TerminalJobs { get; init; }
    public int SucceededJobs { get; init; }
    public int FailedJobs { get; init; }
    public int CancelledJobs { get; init; }
    public double SuccessRate { get; init; }
    public double ValidationPassRate { get; init; }
    public double AverageDurationSeconds { get; init; }
    public double P95DurationSeconds { get; init; }
    public int TotalLlmCalls { get; init; }
    public double AverageLlmCalls { get; init; }
    public double AverageReviewIterations { get; init; }
    public double AverageBuildFixIterations { get; init; }
    public int PatchSelections { get; init; }
    public int DeterministicFallbacks { get; init; }
    public double DeterministicFallbackRate { get; init; }
}

/// <summary>聚合持久化 Job，提供不依赖模型供应商的稳定回归指标。</summary>
public static class AgentRunEvaluator
{
    public static AgentRunEvaluationSummary Evaluate(IEnumerable<AgentRunJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        var all = jobs.ToArray();
        var terminal = all.Where(job => job.IsTerminal).ToArray();
        var results = terminal.Where(job => job.Result is not null).Select(job => job.Result!).ToArray();
        var durations = terminal
            .Where(job => job.StartedAt.HasValue && job.CompletedAt.HasValue)
            .Select(job => Math.Max(0, (job.CompletedAt!.Value - job.StartedAt!.Value).TotalSeconds))
            .OrderBy(value => value)
            .ToArray();
        var selections = results
            .SelectMany(result => (result.PatchSelections ?? []).OfType<PatchSelectionResult>())
            .ToArray();
        var succeeded = terminal.Count(job => job.Status == AgentJobStatus.Succeeded);
        var failed = terminal.Count(job => job.Status == AgentJobStatus.Failed);
        var cancelled = terminal.Count(job => job.Status == AgentJobStatus.Cancelled);
        var validationResults = results.Where(result => result.Validation is not null).ToArray();
        var fallbacks = selections.Count(selection => selection.UsedFallback);

        return new AgentRunEvaluationSummary
        {
            TotalJobs = all.Length,
            TerminalJobs = terminal.Length,
            SucceededJobs = succeeded,
            FailedJobs = failed,
            CancelledJobs = cancelled,
            SuccessRate = Ratio(succeeded, terminal.Length),
            ValidationPassRate = Ratio(validationResults.Count(result => result.Validation.IsSuccessful), validationResults.Length),
            AverageDurationSeconds = Average(durations),
            P95DurationSeconds = Percentile95(durations),
            TotalLlmCalls = SaturatingSum(results.Select(result => result.LlmCalls)),
            AverageLlmCalls = Average(results.Select(result => (double)result.LlmCalls)),
            AverageReviewIterations = Average(results.Select(result => (double)result.ReviewIterations)),
            AverageBuildFixIterations = Average(results.Select(result => (double)result.BuildFixIterations)),
            PatchSelections = selections.Length,
            DeterministicFallbacks = fallbacks,
            DeterministicFallbackRate = Ratio(fallbacks, selections.Length)
        };
    }

    private static int SaturatingSum(IEnumerable<int> values)
    {
        long total = 0;
        foreach (var value in values)
        {
            total += value;
            if (total >= int.MaxValue) return int.MaxValue;
            if (total <= int.MinValue) return int.MinValue;
        }

        return (int)total;
    }

    private static double Ratio(int numerator, int denominator) => denominator == 0 ? 0 : (double)numerator / denominator;
    private static double Average(IEnumerable<double> values)
    {
        var array = values as double[] ?? values.ToArray();
        return array.Length == 0 ? 0 : array.Average();
    }

    private static double Percentile95(double[] sortedValues)
    {
        if (sortedValues.Length == 0) return 0;
        var nearestRank = (int)Math.Ceiling(sortedValues.Length * 0.95);
        return sortedValues[Math.Clamp(nearestRank - 1, 0, sortedValues.Length - 1)];
    }
}

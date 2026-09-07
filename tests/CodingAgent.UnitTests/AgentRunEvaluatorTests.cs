using CodingAgent.Application.Evaluation;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed class AgentRunEvaluatorTests
{
    [Fact]
    public void Evaluate_AggregatesReliabilityCostAndFallbackMetrics()
    {
        var started = DateTimeOffset.Parse("2026-08-09T00:00:00Z");
        var jobs = new[]
        {
            new AgentRunJob
            {
                Status = AgentJobStatus.Succeeded,
                StartedAt = started,
                CompletedAt = started.AddSeconds(10),
                Result = new AgentRunResult
                {
                    Status = AgentRunStatus.Succeeded,
                    LlmCalls = 5,
                    ReviewIterations = 2,
                    BuildFixIterations = 0,
                    Validation = SuccessfulValidation(),
                    PatchSelections =
                    [
                        new PatchSelectionResult { UsedFallback = true },
                        new PatchSelectionResult { UsedFallback = false }
                    ]
                }
            },
            new AgentRunJob
            {
                Status = AgentJobStatus.Failed,
                StartedAt = started,
                CompletedAt = started.AddSeconds(20)
            },
            new AgentRunJob
            {
                Status = AgentJobStatus.Cancelled,
                Result = new AgentRunResult
                {
                    Status = AgentRunStatus.Cancelled,
                    LlmCalls = 3,
                    ReviewIterations = 1,
                    BuildFixIterations = 1
                }
            }
        };

        var summary = AgentRunEvaluator.Evaluate(jobs);

        Assert.Equal(3, summary.TotalJobs);
        Assert.Equal(3, summary.TerminalJobs);
        Assert.Equal(1d / 3d, summary.SuccessRate, precision: 8);
        Assert.Equal(0.5, summary.ValidationPassRate);
        Assert.Equal(15, summary.AverageDurationSeconds);
        Assert.Equal(20, summary.P95DurationSeconds);
        Assert.Equal(8, summary.TotalLlmCalls);
        Assert.Equal(4, summary.AverageLlmCalls);
        Assert.Equal(0.5, summary.DeterministicFallbackRate);
    }

    [Fact]
    public void Evaluate_MalformedNestedMetrics_DoNotThrowAndTotalsSaturate()
    {
        var jobs = new[]
        {
            new AgentRunJob
            {
                Status = AgentJobStatus.Succeeded,
                Result = new AgentRunResult
                {
                    LlmCalls = int.MaxValue,
                    Validation = new ValidationSummary { QualityGates = null! },
                    PatchSelections = [null!]
                }
            },
            new AgentRunJob
            {
                Status = AgentJobStatus.Succeeded,
                Result = new AgentRunResult { LlmCalls = int.MaxValue }
            }
        };

        var summary = AgentRunEvaluator.Evaluate(jobs);

        Assert.Equal(int.MaxValue, summary.TotalLlmCalls);
        Assert.Equal(0, summary.PatchSelections);
        Assert.Equal(0, summary.DeterministicFallbacks);
        Assert.Equal(0, summary.ValidationPassRate);
    }

    [Fact]
    public void Evaluate_EmptyInput_ReturnsZeroMetrics()
    {
        var summary = AgentRunEvaluator.Evaluate([]);

        Assert.Equal(0, summary.TotalJobs);
        Assert.Equal(0, summary.SuccessRate);
        Assert.Equal(0, summary.P95DurationSeconds);
    }

    private static ValidationSummary SuccessfulValidation()
    {
        static CommandResult Success() => new() { Status = CommandExecutionStatus.Succeeded };
        return new ValidationSummary { Restore = Success(), Build = Success(), Test = Success() };
    }
}

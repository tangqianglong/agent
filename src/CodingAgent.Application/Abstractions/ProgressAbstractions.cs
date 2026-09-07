using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Abstractions;

/// <summary>接收自动开发状态机的实时、结构化进度。</summary>
public interface IAgentRunProgressReporter
{
    ValueTask ReportAsync(AgentRunProgress progress, CancellationToken cancellationToken);
}

/// <summary>同步 API 和测试默认使用的空进度接收器。</summary>
public sealed class NullAgentRunProgressReporter : IAgentRunProgressReporter
{
    public static NullAgentRunProgressReporter Instance { get; } = new();
    private NullAgentRunProgressReporter() { }

    public ValueTask ReportAsync(AgentRunProgress progress, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

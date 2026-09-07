using CodingAgent.Api.Jobs;

namespace CodingAgent.IntegrationTests;

internal static class TestAdmissionGates
{
    public static IAgentSubmissionAdmissionGate OpenSubmission { get; } =
        new OpenAgentSubmissionAdmissionGate();

    public static IWorkerExecutionAdmissionGate OpenWorker { get; } =
        new OpenWorkerExecutionAdmissionGate();

    private sealed class OpenAgentSubmissionAdmissionGate : IAgentSubmissionAdmissionGate
    {
        public TimeSpan RetryAfter => TimeSpan.FromSeconds(30);

        public Task<AgentSubmissionAdmissionDecision> CheckAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new AgentSubmissionAdmissionDecision(
                AgentSubmissionAdmissionOutcome.Open,
                RetryAfter));
        }
    }

    private sealed class OpenWorkerExecutionAdmissionGate : IWorkerExecutionAdmissionGate
    {
        public Task<WorkerExecutionAdmissionDecision> CheckAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(WorkerExecutionAdmissionDecision.Accepted("test-explicit-open"));
        }
    }
}

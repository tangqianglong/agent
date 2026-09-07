namespace CodingAgent.Api.Jobs;

/// <summary>
/// Fails API startup when the durable admission state is unavailable or corrupt. A valid Frozen
/// state is operationally healthy and intentionally starts in reject-new-work mode.
/// </summary>
public sealed class AgentSubmissionAdmissionStartupValidator(
    IAgentSubmissionAdmissionGate gate) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var decision = await gate.CheckAsync(cancellationToken);
        if (decision.Outcome == AgentSubmissionAdmissionOutcome.Unavailable)
            throw new InvalidOperationException("Submission admission control is unavailable or invalid.");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

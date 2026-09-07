using CodingAgent.Api.Conversations;
using CodingAgent.Application.Abstractions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

public sealed class AgentConversationStoreHealthCheck(IConversationMemory conversationMemory) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (conversationMemory is IConversationStoreInitializer initializer)
                await initializer.InitializeAsync(cancellationToken);

            return HealthCheckResult.Healthy("Agent conversation store is available.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Agent conversation store is unavailable.", exception);
        }
    }
}

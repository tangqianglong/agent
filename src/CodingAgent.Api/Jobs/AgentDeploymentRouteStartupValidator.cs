namespace CodingAgent.Api.Jobs;

internal sealed class AgentDeploymentRouteStartupValidator(
    IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = services.GetRequiredService<AgentDeploymentRouteAdmissionContext>();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

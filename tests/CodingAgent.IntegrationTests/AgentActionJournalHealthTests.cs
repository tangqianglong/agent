using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using CodingAgent.Api.Journal;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.IntegrationTests;

public sealed class AgentActionJournalHealthTests
{
    [Fact]
    public async Task DisabledJournal_DoesNotRequireRepository_AndIsHealthy()
    {
        var options = new AgentActionJournalOptions { Provider = "Disabled" };
        var validator = new ActionJournalStartupValidator(options, []);
        var healthCheck = new AgentActionJournalHealthCheck(options, []);

        await validator.StartAsync(CancellationToken.None);
        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("disabled", result.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SqlServerJournal_InvalidSchemaFailsStartup_AndReadiness()
    {
        var failure = new InvalidOperationException("Action journal schema mismatch: missing AgentRunAttempts.RunId");
        var repository = new ProbeRepository(failure);
        var options = new AgentActionJournalOptions { Provider = "SqlServer" };
        var validator = new ActionJournalStartupValidator(options, [repository]);
        var healthCheck = new AgentActionJournalHealthCheck(options, [repository]);

        var startupFailure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => validator.StartAsync(CancellationToken.None));
        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Same(failure, startupFailure);
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Same(failure, result.Exception);
        Assert.Equal(2, repository.InitializeCalls);
    }

    [Fact]
    public async Task SqlServerJournal_ValidSchemaStartsAndIsHealthy()
    {
        var repository = new ProbeRepository();
        var options = new AgentActionJournalOptions { Provider = "SqlServer" };
        var validator = new ActionJournalStartupValidator(options, [repository]);
        var healthCheck = new AgentActionJournalHealthCheck(options, [repository]);

        await validator.StartAsync(CancellationToken.None);
        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal(2, repository.InitializeCalls);
    }

    [Fact]
    public async Task SqlServerJournal_RequiresExactlyOneRepository()
    {
        var options = new AgentActionJournalOptions { Provider = "SqlServer" };
        var missing = new ActionJournalStartupValidator(options, []);
        var duplicate = new ActionJournalStartupValidator(options, [new ProbeRepository(), new ProbeRepository()]);

        var missingFailure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => missing.StartAsync(CancellationToken.None));
        var duplicateFailure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => duplicate.StartAsync(CancellationToken.None));

        Assert.Contains("requires an IActionJournalRepository", missingFailure.Message, StringComparison.Ordinal);
        Assert.Contains("Exactly one IActionJournalRepository", duplicateFailure.Message, StringComparison.Ordinal);
    }

    private sealed class ProbeRepository(Exception? initializeFailure = null) : IActionJournalRepository
    {
        public int InitializeCalls { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken = default)
        {
            InitializeCalls++;
            return initializeFailure is null ? Task.CompletedTask : Task.FromException(initializeFailure);
        }

        public Task<RunAttemptHandle> PrepareRunAttemptAsync(ActionJournalLease lease, RunAttemptDefinition definition, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<RunAttemptActionConvergence> ConvergeRunAttemptActionsAsync(
            ActionJournalLease lease,
            Guid runAttemptId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RunAttemptActionConvergence(0, 0, 0, 0, 0));

        public Task<RunAttemptHandle> TransitionRunAttemptAsync(ActionJournalLease lease, Guid runAttemptId, RunAttemptTransition transition, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<NodeExecutionHandle> PrepareNodeExecutionAsync(ActionJournalLease lease, NodeExecutionDefinition definition, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ActionOperationHandle> PrepareActionOperationAsync(ActionJournalLease lease, ActionOperationDefinition definition, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ActionOperationHandle> TransitionActionOperationAsync(ActionJournalLease lease, Guid operationId, ActionOperationTransition transition, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<VerifiedActionOutput?> GetVerifiedOutputAsync(Guid operationId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ActionOperationEvent>> GetEventsAsync(Guid operationId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}

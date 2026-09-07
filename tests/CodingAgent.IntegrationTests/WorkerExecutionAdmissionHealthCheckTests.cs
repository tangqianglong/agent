using CodingAgent.Api.Health;
using CodingAgent.Api.Jobs;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class WorkerExecutionAdmissionHealthCheckTests
{
    private static readonly HealthCheckContext Context = new();

    [Fact]
    public void Constructor_RequiresFinalAdmissionAuthority()
    {
        Assert.Throws<ArgumentNullException>(() => new WorkerExecutionAdmissionHealthCheck(null!));
    }

    [Fact]
    public async Task AcceptedDecision_IsHealthy()
    {
        var check = CreateCheck(WorkerExecutionAdmissionDecision.Accepted("runtime-gate-accepted"));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal(WorkerExecutionAdmissionHealthCheck.HealthyDescription, result.Description);
    }

    [Theory]
    [InlineData("runtime-gate-timeout", WorkerExecutionAdmissionHealthCheck.TimeoutDescription)]
    [InlineData("runtime-gate-unavailable", WorkerExecutionAdmissionHealthCheck.UnavailableDescription)]
    [InlineData("runtime-gate-invalid-decision", WorkerExecutionAdmissionHealthCheck.InvalidDecisionDescription)]
    public async Task AuthorityFailures_AreUnhealthyWithFixedDescription(
        string reasonCode,
        string expectedDescription)
    {
        var check = CreateCheck(WorkerExecutionAdmissionDecision.Denied(
            reasonCode,
            TimeSpan.FromSeconds(5)));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal(expectedDescription, result.Description);
    }

    [Fact]
    public async Task ComponentDenial_IsUnhealthyWithoutReasonLeakage()
    {
        const string componentReason = "tenant-sensitive-component-denial";
        var check = CreateCheck(WorkerExecutionAdmissionDecision.Denied(
            componentReason,
            TimeSpan.FromSeconds(5)));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal(WorkerExecutionAdmissionHealthCheck.DeniedDescription, result.Description);
        Assert.DoesNotContain(componentReason, result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MalformedAcceptedDecision_FailsClosed()
    {
        var malformed = new WorkerExecutionAdmissionDecision(
            true,
            "runtime-gate-accepted",
            TimeSpan.FromSeconds(1));
        var check = CreateCheck(malformed);

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal(WorkerExecutionAdmissionHealthCheck.InvalidDecisionDescription, result.Description);
    }

    [Fact]
    public async Task NullDecision_FailsClosed()
    {
        var check = new WorkerExecutionAdmissionHealthCheck(new DelegateGate(
            _ => Task.FromResult<WorkerExecutionAdmissionDecision>(null!)));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal(WorkerExecutionAdmissionHealthCheck.InvalidDecisionDescription, result.Description);
    }

    [Fact]
    public async Task UnexpectedException_FailsClosedWithoutMessageLeakage()
    {
        const string secret = "credential-secret-do-not-leak";
        var check = new WorkerExecutionAdmissionHealthCheck(new DelegateGate(
            _ => Task.FromException<WorkerExecutionAdmissionDecision>(new InvalidOperationException(secret))));

        var result = await check.CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal(WorkerExecutionAdmissionHealthCheck.FailedDescription, result.Description);
        Assert.DoesNotContain(secret, result.Description, StringComparison.Ordinal);
        Assert.Null(result.Exception);
    }

    [Fact]
    public async Task CallerCancellation_IsPropagated()
    {
        var check = new WorkerExecutionAdmissionHealthCheck(new DelegateGate(async cancellationToken =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return WorkerExecutionAdmissionDecision.Accepted("unreachable");
        }));
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => check.CheckHealthAsync(Context, caller.Token));

        Assert.Equal(caller.Token, exception.CancellationToken);
    }

    [Fact]
    public async Task RealBoundedAuthorityTimeout_IsUnhealthy()
    {
        var bounded = CreateBoundedGate(
            new DelegateGate(async cancellationToken =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return WorkerExecutionAdmissionDecision.Accepted("unreachable");
            }),
            TimeSpan.FromMilliseconds(30));
        var check = new WorkerExecutionAdmissionHealthCheck(bounded);

        var result = await check.CheckHealthAsync(Context).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal(WorkerExecutionAdmissionHealthCheck.TimeoutDescription, result.Description);
    }

    [Fact]
    public async Task RealBoundedAuthorityCallerCancellation_IsPropagated()
    {
        var bounded = CreateBoundedGate(
            new DelegateGate(async cancellationToken =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return WorkerExecutionAdmissionDecision.Accepted("unreachable");
            }),
            TimeSpan.FromSeconds(1));
        var check = new WorkerExecutionAdmissionHealthCheck(bounded);
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => check.CheckHealthAsync(Context, caller.Token));

        Assert.Equal(caller.Token, exception.CancellationToken);
    }

    private static WorkerExecutionAdmissionHealthCheck CreateCheck(
        WorkerExecutionAdmissionDecision decision) =>
        new(new DelegateGate(_ => Task.FromResult(decision)));

    private static BoundedWorkerExecutionAdmissionGate CreateBoundedGate(
        IWorkerExecutionAdmissionGate inner,
        TimeSpan timeout) =>
        new(
            inner,
            timeout,
            TimeProvider.System,
            NullLogger<BoundedWorkerExecutionAdmissionGate>.Instance);

    private sealed class DelegateGate(
        Func<CancellationToken, Task<WorkerExecutionAdmissionDecision>> check)
        : IWorkerExecutionAdmissionGate
    {
        public Task<WorkerExecutionAdmissionDecision> CheckAsync(
            CancellationToken cancellationToken = default) => check(cancellationToken);
    }
}

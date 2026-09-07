using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using CodingAgent.Api.Middleware;
using CodingAgent.Api.Security;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.IntegrationTests;

public sealed class CommandApprovalOperatorCredentialRevocationTests
{
    private const string CurrentKey =
        "current-central-revocation-operator-key-material-at-least-32-bytes";
    private const string ReplacementKey =
        "replacement-central-revocation-operator-key-material-at-least-32-bytes";
    private const string OperatorHeader = "X-Agent-Command-Approval-Operator-Key";
    private const string CurrentCredentialId =
        "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    private const string ReplacementCredentialId =
        "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";
    private const string CurrentActorSha256 =
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ReplacementActorSha256 =
        "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string ProjectScopeSha256 =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly DateTimeOffset Now =
        new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public async Task ResolveAsync_CentrallyRevokedCredentialFailsAuthentication()
    {
        var source = SnapshotSource(Revocation(CurrentCredentialId));
        var resolver = CreateSqlResolver(source, CreateCredential(CurrentKey, CurrentCredentialId));
        var context = CreateContext(CurrentKey);

        var resolution = await resolver.ResolveAsync(context, CancellationToken.None);

        Assert.False(resolution.IsAuthenticated);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, resolution.Status);
        Assert.Equal(1, source.CallCount);
        Assert.Equal([CurrentCredentialId], source.LastConfiguredCredentialIds);
    }

    [Fact]
    public async Task ResolveAsync_NonRevokedCredentialRemainsAuthenticated()
    {
        var source = SnapshotSource();
        var resolver = CreateSqlResolver(source, CreateCredential(CurrentKey, CurrentCredentialId));

        var resolution = await resolver.ResolveAsync(CreateContext(CurrentKey), CancellationToken.None);

        Assert.True(resolution.IsAuthenticated);
        Assert.Equal(CurrentCredentialId, resolution.CredentialIdSha256);
        Assert.Equal(CurrentActorSha256, resolution.ActorSha256);
        Assert.Equal(1, source.CallCount);
    }

    [Fact]
    public async Task ResolveAsync_SourceUnavailableFailsClosedWithDedicatedException()
    {
        var source = new FakeRevocationSource((_, _) =>
            Task.FromException<CommandApprovalOperatorCredentialRevocationSnapshot>(
                new InvalidOperationException("internal source detail must be wrapped")));
        var resolver = CreateSqlResolver(source, CreateCredential(CurrentKey, CurrentCredentialId));

        var exception = await Assert.ThrowsAsync<CommandApprovalOperatorCredentialRevocationUnavailableException>(
            () => resolver.ResolveAsync(CreateContext(CurrentKey), CancellationToken.None));

        Assert.IsType<InvalidOperationException>(exception.InnerException);
        Assert.DoesNotContain("internal source detail", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolveAsync_MalformedCentralSnapshotsFailClosed()
    {
        var current = Revocation(CurrentCredentialId, sequence: 1);
        var replacement = Revocation(ReplacementCredentialId, sequence: 2);
        var malformed = new (string Name, CommandApprovalOperatorCredentialRevocationSnapshot Snapshot)[]
        {
            ("negative-high-watermark", Snapshot(-1)),
            ("non-utc-observation", new CommandApprovalOperatorCredentialRevocationSnapshot(
                Now.ToOffset(TimeSpan.FromHours(1)), 0, [])),
            ("unknown-credential", Snapshot(1, Revocation(new string('e', 64)))),
            ("noncanonical-credential", Snapshot(1, Revocation(new string('A', 64)))),
            ("zero-sequence", Snapshot(1, Revocation(CurrentCredentialId, sequence: 0))),
            ("sequence-above-high-watermark", Snapshot(1, Revocation(CurrentCredentialId, sequence: 2))),
            ("non-increasing-sequence", Snapshot(2, replacement, current)),
            ("duplicate-credential", Snapshot(
                2,
                current,
                Revocation(CurrentCredentialId, sequence: 2))),
            ("non-utc-revocation", Snapshot(
                1,
                Revocation(CurrentCredentialId, revokedAtUtc: Now.ToOffset(TimeSpan.FromHours(1))))),
            ("future-revocation", Snapshot(
                1,
                Revocation(CurrentCredentialId, revokedAtUtc: Now.AddSeconds(1))))
        };

        foreach (var (name, snapshot) in malformed)
        {
            var source = new FakeRevocationSource((_, _) => Task.FromResult(snapshot));
            var resolver = CreateSqlResolver(
                source,
                CreateCredential(CurrentKey, CurrentCredentialId),
                CreateCredential(
                    ReplacementKey,
                    ReplacementCredentialId,
                    ReplacementActorSha256));

            var exception = await Record.ExceptionAsync(
                () => resolver.ResolveAsync(CreateContext(CurrentKey), CancellationToken.None));

            Assert.True(
                exception is CommandApprovalOperatorCredentialRevocationUnavailableException,
                $"Malformed snapshot '{name}' did not fail closed with the dedicated exception: {exception}");
        }
    }

    [Fact]
    public async Task ResolveAsync_SameHttpRequestCachesCentralLookupTask()
    {
        var source = SnapshotSource();
        var resolver = CreateSqlResolver(source, CreateCredential(CurrentKey, CurrentCredentialId));
        var context = CreateContext(CurrentKey);

        var first = await resolver.ResolveAsync(context, CancellationToken.None);
        var second = await resolver.ResolveAsync(context, CancellationToken.None);

        Assert.True(first.IsAuthenticated);
        Assert.Equal(first, second);
        Assert.Equal(1, source.CallCount);
    }

    [Fact]
    public async Task ResolveAsync_CallerCancellationIsNotReclassifiedAsSourceUnavailable()
    {
        var source = new FakeRevocationSource(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Snapshot();
        });
        var resolver = CreateSqlResolver(source, CreateCredential(CurrentKey, CurrentCredentialId));
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var exception = await Record.ExceptionAsync(
            () => resolver.ResolveAsync(CreateContext(CurrentKey), cancellation.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(exception);
        Assert.IsNotType<CommandApprovalOperatorCredentialRevocationUnavailableException>(exception);
    }

    [Fact]
    public void RateLimitPartition_UsesCredentialInstanceOnlyForCentralRevocationMode()
    {
        var sqlSource = SnapshotSource();
        var sqlResolver = CreateSqlResolver(
            sqlSource,
            CreateCredential(CurrentKey, CurrentCredentialId));
        var configurationOptions = CreateOptions(
            CommandApprovalOperatorCredentialRevocationMode.ConfigurationOnly,
            CreateCredential(CurrentKey, CurrentCredentialId));
        var configurationResolver = new CommandApprovalOperatorCredentialResolver(
            configurationOptions,
            new FixedTimeProvider(Now));

        var sqlPartition = sqlResolver.GetRateLimitPartitionKey(CreateContext(CurrentKey));
        var configurationPartition = configurationResolver.GetRateLimitPartitionKey(
            CreateContext(CurrentKey));

        Assert.Equal(
            $"operator:authenticated:credential-sha256:{CurrentCredentialId}",
            sqlPartition);
        Assert.StartsWith(
            "operator:authenticated:authorization-sha256:",
            configurationPartition,
            StringComparison.Ordinal);
        Assert.Equal(0, sqlSource.CallCount);
    }

    [Fact]
    public async Task Middleware_SourceUnavailableReturns503WithoutInvokingDownstream()
    {
        var source = UnavailableSource();
        var resolver = CreateSqlResolver(source, CreateCredential(CurrentKey, CurrentCredentialId));
        var nextCalled = false;
        var middleware = new CommandApprovalOperatorAuthenticationMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            resolver);
        var context = CreateContext(CurrentKey);

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal("1", context.Response.Headers.RetryAfter);
        Assert.Equal("application/problem+json", context.Response.ContentType);
        Assert.False(context.Response.Headers.ContainsKey("WWW-Authenticate"));
    }

    [Fact]
    public async Task Controller_SourceUnavailableReturns503WithoutCallingStore()
    {
        var source = UnavailableSource();
        var options = CreateOptions(
            CommandApprovalOperatorCredentialRevocationMode.SqlServer,
            CreateCredential(CurrentKey, CurrentCredentialId));
        var store = new CountingOperatorStore();
        var context = CreateContext(CurrentKey);
        var controller = new CommandApprovalOperatorController(
            store,
            new CommandApprovalOperatorCredentialResolver(
                options,
                new FixedTimeProvider(Now),
                source),
            options)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };

        var result = await controller.ListPendingAsync(cancellationToken: CancellationToken.None);

        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, objectResult.StatusCode);
        Assert.Equal("1", context.Response.Headers.RetryAfter);
        Assert.Equal(0, store.CallCount);
    }

    [Fact]
    public async Task HealthCheck_SourceUnavailableIsUnhealthyAndLowSensitivity()
    {
        var resolver = CreateSqlResolver(
            UnavailableSource(),
            CreateCredential(CurrentKey, CurrentCredentialId));
        var healthCheck = new CommandApprovalOperatorCredentialHealthCheck(resolver);

        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal(true, result.Data["centralRevocationEnabled"]);
        Assert.Equal(false, result.Data["centralRevocationAvailable"]);
        Assert.DoesNotContain(CurrentCredentialId, string.Join('|', result.Data.Values), StringComparison.Ordinal);
        Assert.DoesNotContain(CurrentActorSha256, string.Join('|', result.Data.Values), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HealthCheck_CentralRevocationRemovesLastApproverCoverage()
    {
        var resolver = CreateSqlResolver(
            SnapshotSource(Revocation(CurrentCredentialId)),
            CreateCredential(CurrentKey, CurrentCredentialId));
        var healthCheck = new CommandApprovalOperatorCredentialHealthCheck(resolver);

        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal(0, result.Data["activeCredentialCount"]);
        Assert.Equal(1, result.Data["centrallyRevokedCredentialCount"]);
        Assert.Equal(1L, result.Data["centralRevocationHighWatermark"]);
        Assert.Equal(Now, result.Data["centralRevocationObservedAtUtc"]);
    }

    [Fact]
    public async Task HealthCheck_UnrevokedReplacementPreservesApproverCoverage()
    {
        var resolver = CreateSqlResolver(
            SnapshotSource(Revocation(CurrentCredentialId)),
            CreateCredential(CurrentKey, CurrentCredentialId),
            CreateCredential(
                ReplacementKey,
                ReplacementCredentialId,
                ReplacementActorSha256));
        var healthCheck = new CommandApprovalOperatorCredentialHealthCheck(resolver);

        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal(1, result.Data["activeCredentialCount"]);
        Assert.Equal(1, result.Data["centrallyRevokedCredentialCount"]);
        Assert.True((double)result.Data["minimumApproverCoverageSeconds"] > 3_000);
    }

    private static CommandApprovalOperatorCredentialResolver CreateSqlResolver(
        ICommandApprovalOperatorCredentialRevocationSource source,
        params AgentCommandApprovalOperatorCredentialOptions[] credentials) => new(
        CreateOptions(CommandApprovalOperatorCredentialRevocationMode.SqlServer, credentials),
        new FixedTimeProvider(Now),
        source);

    private static AgentCommandApprovalOperatorOptions CreateOptions(
        CommandApprovalOperatorCredentialRevocationMode mode,
        params AgentCommandApprovalOperatorCredentialOptions[] credentials) => new()
        {
            Enabled = true,
            ApiKeyHeaderName = OperatorHeader,
            CredentialRevocationMode = mode,
            CredentialExpiryWarningSeconds = 900,
            Credentials = [.. credentials]
        };

    private static AgentCommandApprovalOperatorCredentialOptions CreateCredential(
        string apiKey,
        string credentialIdSha256,
        string actorSha256 = CurrentActorSha256) => new()
        {
            ApiKey = apiKey,
            CredentialIdSha256 = credentialIdSha256,
            ActorSha256 = actorSha256,
            Role = CommandApprovalOperatorRole.Approver,
            ProjectScopeSha256 = ProjectScopeSha256,
            NotBeforeUtc = Now.AddHours(-1),
            ExpiresAtUtc = Now.AddHours(1)
        };

    private static FakeRevocationSource SnapshotSource(
        params CommandApprovalOperatorCredentialRevocation[] revocations) =>
        new((_, _) => Task.FromResult(Snapshot(
            revocations.Length == 0 ? 0 : revocations.Max(item => item.Sequence),
            revocations)));

    private static FakeRevocationSource UnavailableSource() =>
        new((_, _) => Task.FromException<CommandApprovalOperatorCredentialRevocationSnapshot>(
            new CommandApprovalOperatorCredentialRevocationUnavailableException()));

    private static CommandApprovalOperatorCredentialRevocationSnapshot Snapshot(
        long highWatermark = 0,
        params CommandApprovalOperatorCredentialRevocation[] revocations) =>
        new(Now, highWatermark, revocations);

    private static CommandApprovalOperatorCredentialRevocation Revocation(
        string credentialIdSha256,
        long sequence = 1,
        DateTimeOffset? revokedAtUtc = null) =>
        new(sequence, credentialIdSha256, revokedAtUtc ?? Now.AddMinutes(-1));

    private static DefaultHttpContext CreateContext(string apiKey)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/operator/command-approvals";
        context.Request.Headers[OperatorHeader] = apiKey;
        context.Response.Body = new MemoryStream();
        context.TraceIdentifier = "central-revocation-test";
        return context;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FakeRevocationSource(
        Func<IReadOnlyList<string>, CancellationToken,
            Task<CommandApprovalOperatorCredentialRevocationSnapshot>> handler) :
        ICommandApprovalOperatorCredentialRevocationSource
    {
        public int CallCount { get; private set; }
        public IReadOnlyList<string> LastConfiguredCredentialIds { get; private set; } = [];

        public Task<CommandApprovalOperatorCredentialRevocationSnapshot> GetRevocationsAsync(
            IReadOnlyList<string> configuredCredentialIds,
            CancellationToken cancellationToken)
        {
            CallCount++;
            LastConfiguredCredentialIds = configuredCredentialIds.ToArray();
            return handler(configuredCredentialIds, cancellationToken);
        }
    }

    private sealed class CountingOperatorStore : ICommandApprovalOperatorStore
    {
        public int CallCount { get; private set; }

        public Task<CommandApprovalOperatorPage> ListPendingAsync(
            string projectScopeSha256,
            string? cursor,
            int pageSize,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new CommandApprovalOperatorPage([], null));
        }

        public Task<CommandApprovalOperatorDetail?> GetAsync(
            Guid approvalId,
            string projectScopeSha256,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult<CommandApprovalOperatorDetail?>(null);
        }

        public Task<CommandApprovalDecisionResponse> DecideAsync(
            CommandApprovalDecisionCommand command,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new CommandApprovalDecisionResponse(
                command.ApprovalId,
                command.OperationId,
                command.DecisionStatus,
                Now,
                Now,
                false,
                AgentJobStatus.Queued,
                Now,
                true));
        }
    }
}

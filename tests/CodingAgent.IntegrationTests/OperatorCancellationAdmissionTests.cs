using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using CodingAgent.Api.Middleware;
using CodingAgent.Api.Security;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.IntegrationTests;

public sealed class OperatorCancellationAdmissionTests
{
    private static readonly DateTimeOffset Now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private const string Key = "cancellation-operator-test-key-material-at-least-32-bytes";
    private const string Header = "X-Agent-Command-Approval-Operator-Key";
    private const string CredentialId = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

    [Theory]
    [InlineData("configuration")]
    [InlineData("sql")]
    [InlineData("cached")]
    public async Task PreCanceledResolution_DoesNotAdmitOrQuery(string mode)
    {
        using var fixture = new Fixture(mode);
        fixture.Source.Release();
        if (mode == "cached")
            Assert.True((await fixture.Resolver.ResolveAsync(fixture.Context, CancellationToken.None)).IsAuthenticated);
        var previousCalls = fixture.Source.CallCount;
        fixture.Cancellation.Cancel();

        var exception = await ObserveAsync(fixture.Resolver.ResolveAsync(fixture.Context, fixture.Token));

        Assert.Equal(previousCalls, fixture.Source.CallCount);
        AssertCanceled(exception, fixture.Token);
    }

    [Fact]
    public async Task PendingResolution_RejectsSuccessfulCompletionAfterCancellation()
    {
        using var fixture = new Fixture();
        var pending = fixture.Resolver.ResolveAsync(fixture.Context, fixture.Token);
        Assert.False(pending.IsCompleted);
        fixture.Cancellation.Cancel();
        fixture.Source.Release();

        AssertCanceled(await ObserveAsync(pending), fixture.Token);
        Assert.Equal(1, fixture.Source.CallCount);
        Assert.Equal(fixture.Token, fixture.Source.LastToken);
    }

    [Fact]
    public async Task CompletedCache_RechecksCancellationAfterInitialObservation()
    {
        using var fixture = new Fixture();
        fixture.Source.Release();
        Assert.True((await fixture.Resolver.ResolveAsync(fixture.Context, fixture.Token)).IsAuthenticated);
        // Cancellation occurs after an entry check, while Resolve reads the clock.
        // The cached Task is already successful; WaitAsync need not check its token.
        fixture.Clock.AfterNextRead = fixture.Cancellation.Cancel;

        AssertCanceled(await ObserveAsync(fixture.Resolver.ResolveAsync(fixture.Context, fixture.Token)), fixture.Token);
        Assert.Equal(1, fixture.Source.CallCount);
    }

    [Theory]
    [InlineData("configuration")]
    [InlineData("cached")]
    [InlineData("pending")]
    public async Task Middleware_CanceledRequestNeverInvokesNext(string mode)
    {
        using var fixture = new Fixture(mode);
        var nextCalls = 0;
        if (mode == "cached")
        {
            fixture.Source.Release();
            Assert.True((await fixture.Resolver.ResolveAsync(fixture.Context, fixture.Token)).IsAuthenticated);
        }
        if (mode != "pending") fixture.Cancellation.Cancel();
        var middleware = new CommandApprovalOperatorAuthenticationMiddleware(
            _ => { nextCalls++; return Task.CompletedTask; }, fixture.Resolver);
        var pending = middleware.InvokeAsync(fixture.Context);
        if (mode == "pending")
        {
            Assert.False(pending.IsCompleted);
            fixture.Cancellation.Cancel();
            fixture.Source.Release();
        }
        var exception = await ObserveAsync(pending);

        Assert.Equal(0, nextCalls);
        AssertCanceled(exception, fixture.Token);
        Assert.Equal(0, fixture.Context.Response.Body.Length);
        Assert.False(fixture.Context.Response.Headers.ContainsKey("Retry-After"));
        Assert.False(fixture.Context.Response.Headers.ContainsKey("WWW-Authenticate"));
    }

    [Theory]
    [InlineData("list")]
    [InlineData("get")]
    [InlineData("grant")]
    [InlineData("deny")]
    public async Task Controller_CanceledLookupNeverReachesStore(string action)
    {
        using var fixture = new Fixture();
        var store = new CountingStore();
        var controller = new CommandApprovalOperatorController(store, fixture.Resolver, fixture.Options)
        {
            ControllerContext = new ControllerContext { HttpContext = fixture.Context }
        };
        fixture.Context.Request.Headers["Idempotency-Key"] = "canceled-operator-decision";
        var request = new CommandApprovalDecisionRequest(Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Now, "operator-reviewed");
        async Task<IActionResult> InvokeAsync() => action switch
        {
            "list" => (await controller.ListPendingAsync(cancellationToken: fixture.Token)).Result!,
            "get" => (await controller.GetAsync(Guid.NewGuid(), fixture.Token)).Result!,
            "grant" => (await controller.GrantAsync(Guid.NewGuid(), request, fixture.Token)).Result!,
            "deny" => (await controller.DenyAsync(Guid.NewGuid(), request, fixture.Token)).Result!,
            _ => throw new InvalidOperationException()
        };
        var pending = InvokeAsync();
        Assert.False(pending.IsCompleted);
        fixture.Cancellation.Cancel();
        fixture.Source.Release();
        var exception = await ObserveAsync(pending);

        Assert.Equal(0, store.CallCount);
        AssertCanceled(exception, fixture.Token);
        Assert.Equal(1, fixture.Source.CallCount);
    }

    [Theory]
    [InlineData("configuration")]
    [InlineData("sql")]
    [InlineData("disabled")]
    public async Task PreCanceledCoverage_DoesNotPublishOrQuery(string mode)
    {
        using var fixture = new Fixture(mode);
        fixture.Source.Release();
        fixture.Cancellation.Cancel();

        var exception = await ObserveAsync(fixture.Resolver.GetCredentialCoverageAsync(fixture.Token));

        Assert.Equal(0, fixture.Source.CallCount);
        AssertCanceled(exception, fixture.Token);
    }

    [Fact]
    public async Task PendingCoverage_RejectsSuccessfulCompletionAfterCancellation()
    {
        using var fixture = new Fixture();
        var pending = fixture.Resolver.GetCredentialCoverageAsync(fixture.Token);
        Assert.False(pending.IsCompleted);
        fixture.Cancellation.Cancel();
        fixture.Source.Release();

        AssertCanceled(await ObserveAsync(pending), fixture.Token);
        Assert.Equal(1, fixture.Source.CallCount);
    }

    [Fact]
    public async Task HealthCheck_DoesNotPublishHealthyAfterCanceledLookup()
    {
        using var fixture = new Fixture();
        var check = new CommandApprovalOperatorCredentialHealthCheck(fixture.Resolver);
        var pending = check.CheckHealthAsync(new HealthCheckContext(), fixture.Token);
        Assert.False(pending.IsCompleted);
        fixture.Cancellation.Cancel();
        fixture.Source.Release();

        AssertCanceled(await ObserveAsync(pending), fixture.Token);
        Assert.Equal(1, fixture.Source.CallCount);
    }

    [Theory]
    [InlineData("configuration")]
    [InlineData("sql")]
    public async Task UncanceledRequest_RetainsAuthenticationCachingAndHealth(string mode)
    {
        using var fixture = new Fixture(mode);
        fixture.Source.Release();
        var first = await fixture.Resolver.ResolveAsync(fixture.Context, fixture.Token);
        var second = await fixture.Resolver.ResolveAsync(fixture.Context, fixture.Token);
        Assert.True(first.IsAuthenticated);
        Assert.True(first.CanGrant);
        Assert.Equal(first, second);
        Assert.Equal(mode == "sql" ? 1 : 0, fixture.Source.CallCount);
        var health = await new CommandApprovalOperatorCredentialHealthCheck(fixture.Resolver)
            .CheckHealthAsync(new HealthCheckContext(), fixture.Token);
        Assert.Equal(HealthStatus.Healthy, health.Status);
        Assert.Equal(mode == "sql" ? 2 : 0, fixture.Source.CallCount);
    }

    [Theory]
    [InlineData("revoked", StatusCodes.Status401Unauthorized)]
    [InlineData("malformed", StatusCodes.Status503ServiceUnavailable)]
    [InlineData("unavailable", StatusCodes.Status503ServiceUnavailable)]
    [InlineData("foreign-cancellation", StatusCodes.Status503ServiceUnavailable)]
    public async Task UncanceledSourceRejection_RemainsFailClosed(string outcome, int expectedStatus)
    {
        using var fixture = new Fixture();
        fixture.Source.Release(outcome);
        var nextCalls = 0;
        var middleware = new CommandApprovalOperatorAuthenticationMiddleware(
            _ => { nextCalls++; return Task.CompletedTask; }, fixture.Resolver);

        await middleware.InvokeAsync(fixture.Context);

        Assert.Equal(0, nextCalls);
        Assert.Equal(expectedStatus, fixture.Context.Response.StatusCode);
        Assert.Equal(expectedStatus == 503, fixture.Context.Response.Headers.ContainsKey("Retry-After"));
        Assert.Equal(expectedStatus == 401, fixture.Context.Response.Headers.ContainsKey("WWW-Authenticate"));
        Assert.False(fixture.Token.IsCancellationRequested);
    }

    private static Task<Exception?> ObserveAsync(Task pending) =>
        Record.ExceptionAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));

    private static void AssertCanceled(Exception? exception, CancellationToken token)
    {
        var canceled = Assert.IsAssignableFrom<OperationCanceledException>(exception);
        Assert.Equal(token, canceled.CancellationToken);
        Assert.True(token.IsCancellationRequested);
    }

    private sealed class ControlledClock : TimeProvider
    {
        public Action? AfterNextRead { get; set; }
        public override DateTimeOffset GetUtcNow()
        {
            var callback = AfterNextRead;
            AfterNextRead = null;
            callback?.Invoke();
            return Now;
        }
    }

    private sealed class DeferredSource : ICommandApprovalOperatorCredentialRevocationSource
    {
        private readonly TaskCompletionSource<CommandApprovalOperatorCredentialRevocationSnapshot> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CallCount { get; private set; }
        public CancellationToken LastToken { get; private set; }
        public Task<CommandApprovalOperatorCredentialRevocationSnapshot> GetRevocationsAsync(
            IReadOnlyList<string> configuredCredentialIds, CancellationToken cancellationToken)
        {
            Assert.Equal([CredentialId], configuredCredentialIds);
            CallCount++;
            LastToken = cancellationToken;
            // Model successful I/O racing cancellation: forwarding a token does not
            // guarantee that a provider cancels instead of returning its result.
            return _completion.Task;
        }
        public void Release(string outcome = "allow")
        {
            switch (outcome)
            {
                case "unavailable":
                    _completion.TrySetException(new CommandApprovalOperatorCredentialRevocationUnavailableException());
                    break;
                case "foreign-cancellation":
                    _completion.TrySetException(new OperationCanceledException("source-internal cancellation"));
                    break;
                case "revoked":
                    _completion.TrySetResult(new(Now, 1, [new(1, CredentialId, Now)]));
                    break;
                case "malformed":
                    _completion.TrySetResult(new(Now, -1, []));
                    break;
                default:
                    _completion.TrySetResult(new(Now, 0, []));
                    break;
            }
        }
    }

    private sealed class Fixture : IDisposable
    {
        public ControlledClock Clock { get; } = new();
        public DeferredSource Source { get; } = new();
        public DefaultHttpContext Context { get; } = new();
        public CancellationTokenSource Cancellation { get; } = new();
        public CancellationToken Token => Cancellation.Token;
        public AgentCommandApprovalOperatorOptions Options { get; }
        public CommandApprovalOperatorCredentialResolver Resolver { get; }
        public Fixture(string mode = "sql")
        {
            Options = new AgentCommandApprovalOperatorOptions
            {
                Enabled = mode != "disabled",
                ApiKeyHeaderName = Header,
                CredentialRevocationMode = mode == "configuration"
                    ? CommandApprovalOperatorCredentialRevocationMode.ConfigurationOnly
                    : CommandApprovalOperatorCredentialRevocationMode.SqlServer,
                CredentialExpiryWarningSeconds = 900,
                Credentials = [new AgentCommandApprovalOperatorCredentialOptions
                {
                    ApiKey = Key,
                    CredentialIdSha256 = CredentialId,
                    ActorSha256 = new string('a', 64),
                    ProjectScopeSha256 = new string('b', 64),
                    Role = CommandApprovalOperatorRole.Approver,
                    NotBeforeUtc = Now.AddHours(-1),
                    ExpiresAtUtc = Now.AddHours(1)
                }]
            };
            Resolver = new CommandApprovalOperatorCredentialResolver(Options, Clock, Source);
            Context.Request.Path = "/api/operator/command-approvals";
            Context.Request.Headers[Header] = Key;
            Context.RequestAborted = Token;
            Context.Response.Body = new MemoryStream();
        }
        public void Dispose()
        {
            Source.Release();
            Context.Response.Body.Dispose();
            Cancellation.Dispose();
        }
    }

    private sealed class CountingStore : ICommandApprovalOperatorStore
    {
        public int CallCount { get; private set; }
        public Task<CommandApprovalOperatorPage> ListPendingAsync(string scope, string? cursor,
            int pageSize, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new CommandApprovalOperatorPage([], null));
        }
        public Task<CommandApprovalOperatorDetail?> GetAsync(Guid approvalId, string scope,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult<CommandApprovalOperatorDetail?>(null);
        }
        public Task<CommandApprovalDecisionResponse> DecideAsync(CommandApprovalDecisionCommand command,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new CommandApprovalDecisionResponse(command.ApprovalId,
                command.OperationId, command.DecisionStatus, Now, Now, false, AgentJobStatus.Queued, Now, true));
        }
    }
}

using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Middleware;
using CodingAgent.Api.Security;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace CodingAgent.IntegrationTests;

public sealed class OperatorCredentialAwaitWindowTests
{
    private static readonly DateTimeOffset Now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private const string Key = "await-window-operator-test-key-material-at-least-32-bytes";
    private const string Header = "X-Agent-Command-Approval-Operator-Key";
    private const string CredentialId = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

    [Theory]
    [InlineData("expiry")]
    [InlineData("revocation")]
    [InlineData("not-before")]
    public async Task PendingLookup_RechecksWindowBeforeReturningAuthentication(string boundary)
    {
        using var fixture = new Fixture(boundary);
        var pending = fixture.Resolver.ResolveAsync(fixture.Context, CancellationToken.None);
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, fixture.Source.CallCount);
        fixture.Clock.Set(fixture.RejectedAt(boundary));
        fixture.Source.Release(fixture.Clock.GetUtcNow());

        AssertInvalid(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        // The existing per-request invalid state stays invalid even after UTC recovery.
        fixture.Clock.Set(Now);
        AssertInvalid(await fixture.Resolver.ResolveAsync(fixture.Context, CancellationToken.None));
        Assert.Equal(1, fixture.Source.CallCount);
    }

    [Theory]
    [InlineData("expiry")]
    [InlineData("revocation")]
    public async Task CachedLookup_RechecksWindowAfterPreAwaitObservation(string boundary)
    {
        using var fixture = new Fixture(boundary);
        fixture.Source.Release(Now);
        var initial = await fixture.Resolver.ResolveAsync(fixture.Context, CancellationToken.None);
        Assert.True(initial.IsAuthenticated);
        var end = fixture.RejectedAt(boundary);
        fixture.Clock.Set(end.AddTicks(-1));
        // Deterministically advance after the initial Resolve observation. This exercises
        // the cached-task return branch without concurrent access to HttpContext.Items.
        fixture.Clock.SetAfterNextRead(end);

        AssertInvalid(await fixture.Resolver.ResolveAsync(fixture.Context, CancellationToken.None));
        Assert.Equal(1, fixture.Source.CallCount);
    }

    [Fact]
    public async Task PendingLookup_CannotRevivePreviouslyObservedInvalidRequest()
    {
        using var fixture = new Fixture("expiry");
        var pending = fixture.Resolver.ResolveAsync(fixture.Context, CancellationToken.None);
        fixture.Clock.Set(fixture.RejectedAt("expiry"));
        AssertInvalid(fixture.Resolver.Resolve(fixture.Context));
        fixture.Clock.Set(Now);
        fixture.Source.Release(Now);

        AssertInvalid(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        AssertInvalid(await fixture.Resolver.ResolveAsync(fixture.Context, CancellationToken.None));
        Assert.Equal(1, fixture.Source.CallCount);
    }

    [Theory]
    [InlineData("expiry")]
    [InlineData("revocation")]
    [InlineData("not-before")]
    public async Task Middleware_DoesNotInvokeNextWhenWindowEndsDuringLookup(string boundary)
    {
        using var fixture = new Fixture(boundary);
        var nextCalled = false;
        var middleware = new CommandApprovalOperatorAuthenticationMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; }, fixture.Resolver);
        var pending = middleware.InvokeAsync(fixture.Context);
        Assert.False(pending.IsCompleted);
        fixture.Clock.Set(fixture.RejectedAt(boundary));
        fixture.Source.Release(fixture.Clock.GetUtcNow());
        await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, fixture.Context.Response.StatusCode);
        Assert.Equal("AgentOperatorKey", fixture.Context.Response.Headers.WWWAuthenticate);
        Assert.Equal("application/problem+json", fixture.Context.Response.ContentType);
        Assert.False(fixture.Context.Response.Headers.ContainsKey("Retry-After"));
        fixture.Context.Response.Body.Position = 0;
        using var reader = new StreamReader(fixture.Context.Response.Body, leaveOpen: true);
        var body = await reader.ReadToEndAsync();
        Assert.DoesNotContain(Key, body, StringComparison.Ordinal);
        Assert.DoesNotContain(CredentialId, body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("get")]
    [InlineData("grant")]
    [InlineData("deny")]
    public async Task Controller_DoesNotReachStoreWhenCredentialExpiresDuringLookup(string action)
    {
        using var fixture = new Fixture("expiry");
        var store = new CountingStore();
        var controller = new CommandApprovalOperatorController(store, fixture.Resolver, fixture.Options)
        {
            ControllerContext = new ControllerContext { HttpContext = fixture.Context }
        };
        fixture.Context.Request.Headers["Idempotency-Key"] = "await-window-decision";
        var request = new CommandApprovalDecisionRequest(Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Now, "operator-reviewed");
        async Task<IActionResult> InvokeAsync() => action switch
        {
            "list" => (await controller.ListPendingAsync(cancellationToken: CancellationToken.None)).Result!,
            "get" => (await controller.GetAsync(Guid.NewGuid(), CancellationToken.None)).Result!,
            "grant" => (await controller.GrantAsync(Guid.NewGuid(), request, CancellationToken.None)).Result!,
            "deny" => (await controller.DenyAsync(Guid.NewGuid(), request, CancellationToken.None)).Result!,
            _ => throw new InvalidOperationException()
        };
        var pending = InvokeAsync();
        Assert.False(pending.IsCompleted);
        fixture.Clock.Set(fixture.RejectedAt("expiry"));
        fixture.Source.Release(fixture.Clock.GetUtcNow());
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, store.CallCount);
        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        Assert.Equal(StatusCodes.Status401Unauthorized, unauthorized.StatusCode);
        Assert.Equal(StatusCodes.Status401Unauthorized, Assert.IsType<ProblemDetails>(unauthorized.Value).Status);
        Assert.Equal(1, fixture.Source.CallCount);
    }

    [Theory]
    [InlineData("expiry")]
    [InlineData("revocation")]
    [InlineData("not-before")]
    public async Task ValidSideOfBoundary_RemainsAuthenticatedAndReusesLookup(string boundary)
    {
        using var fixture = new Fixture(boundary);
        var pending = fixture.Resolver.ResolveAsync(fixture.Context, CancellationToken.None);
        fixture.Clock.Set(boundary == "not-before" ? Now.AddHours(-1) : fixture.RejectedAt(boundary).AddTicks(-1));
        fixture.Source.Release(fixture.Clock.GetUtcNow());
        var resolution = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(resolution.IsAuthenticated);
        Assert.Equal(CredentialId, resolution.CredentialIdSha256);
        Assert.True(resolution.CanGrant);
        Assert.Equal(resolution, await fixture.Resolver.ResolveAsync(fixture.Context, CancellationToken.None));
        Assert.Equal(1, fixture.Source.CallCount);
    }

    private static void AssertInvalid(CommandApprovalOperatorCredentialResolution resolution)
    {
        Assert.False(resolution.IsAuthenticated);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, resolution.Status);
        Assert.Null(resolution.CredentialIdSha256);
        Assert.Null(resolution.ActorSha256);
        Assert.Null(resolution.AuthorizationSha256);
        Assert.Null(resolution.ProjectScopeSha256);
        Assert.Null(resolution.Role);
        Assert.Null(resolution.AuthenticatedPartitionKey);
        Assert.False(resolution.CanRead);
        Assert.False(resolution.CanGrant);
        Assert.False(resolution.CanDeny);
    }

    private sealed class MutableClock : TimeProvider
    {
        private long _utcTicks = Now.UtcTicks;
        private long _afterNextRead;
        public override DateTimeOffset GetUtcNow()
        {
            var current = Interlocked.Read(ref _utcTicks);
            var next = Interlocked.Exchange(ref _afterNextRead, 0);
            if (next != 0) Interlocked.Exchange(ref _utcTicks, next);
            return new DateTimeOffset(current, TimeSpan.Zero);
        }
        public void Set(DateTimeOffset time) => Interlocked.Exchange(ref _utcTicks, time.UtcTicks);
        public void SetAfterNextRead(DateTimeOffset time) => Interlocked.Exchange(ref _afterNextRead, time.UtcTicks);
    }

    private sealed class DeferredSource : ICommandApprovalOperatorCredentialRevocationSource
    {
        private readonly TaskCompletionSource<CommandApprovalOperatorCredentialRevocationSnapshot> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        public int CallCount => Volatile.Read(ref _calls);
        public Task<CommandApprovalOperatorCredentialRevocationSnapshot> GetRevocationsAsync(
            IReadOnlyList<string> configuredCredentialIds, CancellationToken cancellationToken)
        {
            Assert.Equal([CredentialId], configuredCredentialIds);
            Interlocked.Increment(ref _calls);
            return _completion.Task.WaitAsync(cancellationToken);
        }
        public void Release(DateTimeOffset now) => _completion.TrySetResult(new(now, 0, []));
    }

    private sealed class Fixture : IDisposable
    {
        public MutableClock Clock { get; } = new();
        public DeferredSource Source { get; } = new();
        public DefaultHttpContext Context { get; } = new();
        public AgentCommandApprovalOperatorOptions Options { get; }
        public CommandApprovalOperatorCredentialResolver Resolver { get; }
        public Fixture(string boundary)
        {
            Options = new AgentCommandApprovalOperatorOptions
            {
                Enabled = true,
                ApiKeyHeaderName = Header,
                CredentialRevocationMode = CommandApprovalOperatorCredentialRevocationMode.SqlServer,
                CredentialExpiryWarningSeconds = 900,
                Credentials = [new AgentCommandApprovalOperatorCredentialOptions
                {
                    ApiKey = Key,
                    CredentialIdSha256 = CredentialId,
                    ActorSha256 = new string('a', 64),
                    ProjectScopeSha256 = new string('b', 64),
                    Role = CommandApprovalOperatorRole.Approver,
                    NotBeforeUtc = Now.AddHours(-1),
                    ExpiresAtUtc = Now.AddHours(1),
                    RevokedAtUtc = boundary == "revocation" ? Now.AddMinutes(30) : null
                }]
            };
            Resolver = new CommandApprovalOperatorCredentialResolver(Options, Clock, Source);
            Context.Request.Path = "/api/operator/command-approvals";
            Context.Request.Headers[Header] = Key;
            Context.Response.Body = new MemoryStream();
            Context.TraceIdentifier = "operator-await-window-test";
        }
        public DateTimeOffset RejectedAt(string boundary) => boundary switch
        {
            "expiry" => Now.AddHours(1),
            "revocation" => Now.AddMinutes(30),
            "not-before" => Now.AddHours(-1).AddTicks(-1),
            _ => throw new InvalidOperationException()
        };
        public void Dispose()
        {
            Source.Release(Clock.GetUtcNow());
            Context.Response.Body.Dispose();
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

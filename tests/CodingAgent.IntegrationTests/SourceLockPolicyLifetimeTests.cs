using CodingAgent.Api.Coordination;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.IntegrationTests;

public sealed class SourceLockPolicyLifetimeTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    // Normalization only: these paths are never created and no Git process is launched.
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "source-lock-policy-fixture");

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(0, 99)]
    [InlineData(1, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 99)]
    public async Task Local_HeldLeaseCannotBeBypassedByMutatingOriginalOptions(int captured, int changed)
    {
        var options = Options(captured);
        var git = new RootOnlyGit();
        var provider = new ProjectLockProvider(options, git);
        using var guard = new CancellationTokenSource(Limit);
        var first = await provider.AcquireAsync(Request(captured, second: false), guard.Token);
        Task<IProjectLockLease>? pending = null;
        IProjectLockLease? second = null;
        try
        {
            await first.EnsureActiveAsync(guard.Token);
            options.IdentityMode = (SourceMutationLockIdentityMode)changed;
            pending = provider.AcquireAsync(Request(captured, second: true), guard.Token).AsTask();
            // All work before WaitAsync is synchronous in this fixture. No sleep or timing inference.
            Assert.False(pending.IsCompleted, "A held logical source must stay serialized within one provider lifetime.");
            Assert.Equal(captured == 0 ? 2 : 0, git.RootCalls);
            await first.DisposeAsync();
            second = await pending.WaitAsync(Limit);
            await second.EnsureActiveAsync(guard.Token);
        }
        finally
        {
            await first.DisposeAsync();
            await guard.CancelAsync();
            if (second is null && pending is not null)
            {
                // Recover even an incorrectly admitted lease when the red assertion throws.
                _ = await Record.ExceptionAsync(async () => second = await pending.WaitAsync(Limit));
                Assert.True(pending.IsCompleted, "The owned local acquire must settle during fixture cleanup.");
            }
            if (second is not null) await second.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(0, 99)]
    [InlineData(1, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 99)]
    public async Task Sql_ResourceAndTimeoutDispatchRemainCoherentForProviderLifetime(int captured, int changed)
    {
        var options = Options(captured);
        var git = new RootOnlyGit();
        var dispatch = new StopBeforeSql();
        var provider = Create(sql: true, options, git, dispatch);
        await Assert.ThrowsAsync<DispatchStoppedException>(() =>
            provider.AcquireAsync(Request(captured, second: false), CancellationToken.None).AsTask());
        options.IdentityMode = (SourceMutationLockIdentityMode)changed;
        options.SqlAcquireTimeoutSeconds = 299;
        options.SqlCleanupTimeoutSeconds = 119;
        await Assert.ThrowsAsync<DispatchStoppedException>(() =>
            provider.AcquireAsync(Request(captured, second: true), CancellationToken.None).AsTask());
        Assert.Equal(2, dispatch.Calls.Count);
        Assert.Equal(dispatch.Calls[0], dispatch.Calls[1]);
        Assert.Equal(30_000, dispatch.Calls[1].AcquireMilliseconds);
        Assert.Equal(TimeSpan.FromSeconds(15), dispatch.Calls[1].CleanupTimeout);
        Assert.Equal(captured == 0 ? 2 : 0, git.RootCalls);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "")]
    [InlineData(false, "tenant/repo\nforged")]
    [InlineData(false, "tenant/\0repo")]
    [InlineData(true, null)]
    [InlineData(true, "")]
    [InlineData(true, "tenant/repo\nforged")]
    [InlineData(true, "tenant/\0repo")]
    public async Task ExplicitAdmission_CannotBeDisabledByMutatingOriginalOptions(bool sql, string? identity)
    {
        var options = Options(1);
        var git = new RootOnlyGit();
        var dispatch = new StopBeforeSql();
        var provider = Create(sql, options, git, dispatch);
        options.IdentityMode = SourceMutationLockIdentityMode.Path;
        var error = await AcquireAndReleaseAsync(provider, new ProjectLockRequest(Root, identity));
        if (identity is null) Assert.IsType<InvalidOperationException>(error);
        else Assert.IsAssignableFrom<ArgumentException>(error);
        Assert.Equal(0, git.RootCalls);
        Assert.Empty(dispatch.Calls);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task CapturedInvalidMode_CannotBeRevivedByMutatingOriginalOptions(bool sql, int changed)
    {
        var options = Options(99);
        var git = new RootOnlyGit();
        var dispatch = new StopBeforeSql();
        var provider = Create(sql, options, git, dispatch);
        options.IdentityMode = (SourceMutationLockIdentityMode)changed;
        var error = await AcquireAndReleaseAsync(provider, Request(changed, second: false));
        Assert.Contains("'99'", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        Assert.Equal(0, git.RootCalls);
        Assert.Empty(dispatch.Calls);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task NewlyConstructedProvider_AdoptsNewModeWithoutChangingExistingProvider(bool sql, int captured)
    {
        var options = Options(captured);
        var oldProvider = Create(sql, options, new RootOnlyGit(), new StopBeforeSql());
        options.IdentityMode = captured == 0 ? SourceMutationLockIdentityMode.Explicit : SourceMutationLockIdentityMode.Path;
        var replacement = Create(sql, options, new RootOnlyGit(), new StopBeforeSql());
        var request = new ProjectLockRequest(Root); // Path mode accepts; Explicit must refuse absent identity.
        AssertDecision(await AcquireAndReleaseAsync(replacement, request), sql, requireIdentity: captured == 0);
        AssertDecision(await AcquireAndReleaseAsync(oldProvider, request), sql, requireIdentity: captured == 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NullOptions_StillFailClosed(bool sql) =>
        Assert.Throws<ArgumentNullException>(() => Create(sql, null!, new RootOnlyGit(), new StopBeforeSql()));

    private static void AssertDecision(Exception? error, bool sql, bool requireIdentity)
    {
        if (requireIdentity) Assert.IsType<InvalidOperationException>(error);
        else if (sql) Assert.IsType<DispatchStoppedException>(error);
        else Assert.Null(error);
    }

    private static async Task<Exception?> AcquireAndReleaseAsync(IProjectLockProvider provider, ProjectLockRequest request)
    {
        using var guard = new CancellationTokenSource(Limit);
        IProjectLockLease? lease = null;
        try
        {
            return await Record.ExceptionAsync(async () => lease = await provider.AcquireAsync(request, guard.Token));
        }
        finally
        {
            if (lease is not null) await lease.DisposeAsync();
        }
    }

    private static SourceMutationLockOptions Options(int mode) => new() { IdentityMode = (SourceMutationLockIdentityMode)mode };

    private static ProjectLockRequest Request(int captured, bool second) => new(
        Path.Combine(Root, second ? "different-mount" : "first-mount"),
        captured == 0 && second ? "tenant/other-source" : "tenant/stable-source");

    private static IProjectLockProvider Create(bool sql, SourceMutationLockOptions options, RootOnlyGit git, StopBeforeSql dispatch) =>
        sql
            ? new SqlServerProjectLockProvider(
                "Server=127.0.0.1;Database=isolated_policy_test;Integrated Security=true;Encrypt=true;TrustServerCertificate=false",
                git, options, dispatch.InvokeAsync)
            : new ProjectLockProvider(options, git);

    private sealed record Dispatch(string Resource, int AcquireMilliseconds, TimeSpan CleanupTimeout);
    private sealed class DispatchStoppedException : Exception;

    private sealed class StopBeforeSql
    {
        public List<Dispatch> Calls { get; } = [];
        public Task<ISqlServerProjectLockSession> InvokeAsync(
            string connectionString, string resource, int acquireMilliseconds, TimeSpan cleanupTimeout, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(new Dispatch(resource, acquireMilliseconds, cleanupTimeout));
            // Existing provider factory seam: prove resource selection, not actual SQL session behavior.
            // Never open a socket, create a database, start a lease monitor, or write connection data.
            return Task.FromException<ISqlServerProjectLockSession>(new DispatchStoppedException());
        }
    }

    private sealed class RootOnlyGit : IGitTool
    {
        public int RootCalls { get; private set; }
        public Task<string?> GetRepositoryRootAsync(string projectPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RootCalls++;
            return Task.FromResult<string?>(Root);
        }
        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CommandResult> CommitAsync(string projectPath, string message, IReadOnlyCollection<string> relativePaths, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}

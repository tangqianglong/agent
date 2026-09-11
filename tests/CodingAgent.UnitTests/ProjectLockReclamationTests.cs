using System.Collections;
using System.Reflection;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed class ProjectLockReclamationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleasedHistoricalKeysAreNotRetained(bool explicitIdentity)
    {
        var provider = Provider(explicitIdentity);
        for (var index = 0; index < 128; index++)
        {
            await using (var lease = await provider.AcquireAsync(Request(index), CancellationToken.None))
            {
                Assert.Equal(1, Retained(provider));
                await lease.EnsureActiveAsync(CancellationToken.None);
            }
            Assert.Equal(0, Retained(provider));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DifferentLiveKeysReclaimIndependently(bool explicitIdentity)
    {
        var provider = Provider(explicitIdentity);
        await using var first = await provider.AcquireAsync(Request(1), CancellationToken.None);
        await using var second = await provider.AcquireAsync(Request(2), CancellationToken.None);
        Assert.Equal(2, Retained(provider));
        await first.DisposeAsync();
        Assert.Equal(1, Retained(provider));
        await second.EnsureActiveAsync(CancellationToken.None);
        await second.DisposeAsync();
        Assert.Equal(0, Retained(provider));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrecancelledAcquireDoesNotRetainAnEntry(bool explicitIdentity)
    {
        var provider = Provider(explicitIdentity);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.AcquireAsync(Request(1), cancellation.Token).AsTask());
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(0, Retained(provider));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledWaiterDoesNotRetireTheHolderOrLeakItsReference(bool explicitIdentity)
    {
        var provider = Provider(explicitIdentity);
        await using var holder = await provider.AcquireAsync(Request(1), CancellationToken.None);
        using var cancellation = new CancellationTokenSource(Limit);
        var waiting = provider.AcquireAsync(Request(1), cancellation.Token).AsTask();
        Assert.False(waiting.IsCompleted);
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(1, Retained(provider));
        await holder.EnsureActiveAsync(CancellationToken.None);
        await holder.DisposeAsync();
        Assert.Equal(0, Retained(provider));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandoffKeepsOneGateUntilTheLastQueuedLeaseExits(bool explicitIdentity)
    {
        var provider = Provider(explicitIdentity);
        using var deadline = new CancellationTokenSource(Limit);
        await using var first = await provider.AcquireAsync(Request(1), deadline.Token);
        var pendingSecond = provider.AcquireAsync(Request(1), deadline.Token).AsTask();
        Assert.False(pendingSecond.IsCompleted);
        await first.DisposeAsync();
        await using var second = await pendingSecond.WaitAsync(Limit);
        var pendingThird = provider.AcquireAsync(Request(1), deadline.Token).AsTask();
        Assert.False(pendingThird.IsCompleted);
        Assert.Equal(1, Retained(provider));
        await second.DisposeAsync();
        await using var third = await pendingThird.WaitAsync(Limit);
        await third.EnsureActiveAsync(deadline.Token);
        await third.DisposeAsync();
        Assert.Equal(0, Retained(provider));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleDoubleReleaseCannotRetireAReplacementGate(bool explicitIdentity)
    {
        var provider = Provider(explicitIdentity);
        using var deadline = new CancellationTokenSource(Limit);
        var old = await provider.AcquireAsync(Request(1), deadline.Token);
        await old.DisposeAsync();
        await using var replacement = await provider.AcquireAsync(Request(1), deadline.Token);
        await old.DisposeAsync();
        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() =>
            old.EnsureActiveAsync(CancellationToken.None).AsTask());
        await replacement.EnsureActiveAsync(deadline.Token);
        var pending = provider.AcquireAsync(Request(1), deadline.Token).AsTask();
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, Retained(provider));
        await replacement.DisposeAsync();
        await using var last = await pending.WaitAsync(Limit);
        await last.DisposeAsync();
        Assert.Equal(0, Retained(provider));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentDisposeReleasesOneReferenceOnly(bool explicitIdentity)
    {
        var provider = Provider(explicitIdentity);
        var lease = await provider.AcquireAsync(Request(1), CancellationToken.None);
        await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(async () =>
            await lease.DisposeAsync()))).WaitAsync(Limit);
        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() =>
            lease.EnsureActiveAsync(CancellationToken.None).AsTask());
        Assert.Equal(0, Retained(provider));
        await using var next = await provider.AcquireAsync(Request(1), CancellationToken.None);
        await next.EnsureActiveAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContentionAndKeyReusePreserveMutualExclusionAndDrain(bool explicitIdentity)
    {
        var provider = Provider(explicitIdentity);
        using var deadline = new CancellationTokenSource(Limit);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var completed = 0;
        var tasks = Enumerable.Range(0, 24).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            for (var index = 0; index < 32; index++)
            {
                await using var lease = await provider.AcquireAsync(Request(1), deadline.Token);
                Assert.Equal(1, Interlocked.Increment(ref active));
                try
                {
                    await Task.Yield();
                    await lease.EnsureActiveAsync(deadline.Token);
                    Interlocked.Increment(ref completed);
                }
                finally { Interlocked.Decrement(ref active); }
            }
        })).ToArray();
        start.SetResult();
        await Task.WhenAll(tasks).WaitAsync(Limit);
        Assert.Equal(768, completed);
        Assert.Equal(0, active);
        Assert.Equal(0, Retained(provider));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationRacingHandoffDoesNotSplitOrLeakTheGate(bool explicitIdentity)
    {
        var provider = Provider(explicitIdentity);
        for (var index = 0; index < 64; index++)
        {
            using var cancellation = new CancellationTokenSource(Limit);
            var holder = await provider.AcquireAsync(Request(1), cancellation.Token);
            var waiting = provider.AcquireAsync(Request(1), cancellation.Token).AsTask();
            Assert.False(waiting.IsCompleted);
            await Task.WhenAll(Task.Run(cancellation.Cancel), Task.Run(async () =>
                await holder.DisposeAsync())).WaitAsync(Limit);
            try
            {
                await using var acquired = await waiting.WaitAsync(Limit);
                await acquired.EnsureActiveAsync(CancellationToken.None);
            }
            catch (OperationCanceledException error)
            {
                Assert.Equal(cancellation.Token, error.CancellationToken);
            }
            await holder.DisposeAsync();
            Assert.Equal(0, Retained(provider));
            await using var next = await provider.AcquireAsync(Request(1), CancellationToken.None);
            await next.EnsureActiveAsync(CancellationToken.None);
        }
        Assert.Equal(0, Retained(provider));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidIdentityDoesNotCreateAnyGate(bool explicitIdentity)
    {
        var provider = Provider(explicitIdentity);
        var request = explicitIdentity
            ? new ProjectLockRequest(Request(1).ProjectPath)
            : new ProjectLockRequest(" ");
        var error = await Record.ExceptionAsync(() => provider.AcquireAsync(request, CancellationToken.None).AsTask());
        Assert.NotNull(error);
        if (explicitIdentity) Assert.IsType<InvalidOperationException>(error);
        else Assert.IsType<ArgumentException>(error);
        Assert.Equal(0, Retained(provider));
    }

    [Fact]
    public async Task CancellationDuringRepositoryResolutionDoesNotRetainAnEntry()
    {
        using var cancellation = new CancellationTokenSource();
        var git = new ResolvingGitTool((path, token) =>
        {
            Assert.Equal(cancellation.Token, token);
            cancellation.Cancel();
            return Task.FromResult<string?>(path);
        });
        var provider = new ProjectLockProvider(git);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.AcquireAsync(Request(1), cancellation.Token).AsTask());
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(0, Retained(provider));
    }

    [Fact]
    public async Task BlockedRepositoryResolutionDoesNotBlockAnUnrelatedKey()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(Limit);
        var git = new ResolvingGitTool(async (path, token) =>
        {
            if (path == Request(1).ProjectPath)
            {
                entered.TrySetResult();
                await resume.Task.WaitAsync(token);
            }
            return path;
        });
        var provider = new ProjectLockProvider(git);
        var first = provider.AcquireAsync(Request(1), deadline.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(Limit);
            await using var unrelated = await provider.AcquireAsync(Request(2), deadline.Token);
            await unrelated.EnsureActiveAsync(deadline.Token);
            Assert.False(first.IsCompleted);
        }
        finally { resume.TrySetResult(); }
        await using (var completed = await first.WaitAsync(Limit))
            await completed.EnsureActiveAsync(deadline.Token);
        Assert.Equal(0, Retained(provider));
    }

    // No filesystem writes: these are stable identities, not source workspaces.
    private static ProjectLockRequest Request(int key) => new(
        Path.GetFullPath(Path.Combine(Path.GetTempPath(), "project-lock-reclamation", key.ToString())),
        $"tenant/repository-{key}");

    private static ProjectLockProvider Provider(bool explicitIdentity) => new(new SourceMutationLockOptions
    {
        IdentityMode = explicitIdentity ? SourceMutationLockIdentityMode.Explicit : SourceMutationLockIdentityMode.Path
    });

    // Observe only the existing registry size, never semaphore internals or a new production API.
    private static int Retained(ProjectLockProvider provider) => Assert.IsAssignableFrom<ICollection>(
        typeof(ProjectLockProvider).GetField("_locks", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(provider)).Count;

    private sealed class ResolvingGitTool(Func<string, CancellationToken, Task<string?>> resolve) : IGitTool
    {
        public Task<string?> GetRepositoryRootAsync(string path, CancellationToken token) => resolve(path, token);
        public Task<bool> IsRepositoryAsync(string path, CancellationToken token) => throw new NotSupportedException();
        public Task<string?> GetHeadShaAsync(string path, CancellationToken token) => throw new NotSupportedException();
        public Task<CommandResult> DiffAsync(string path, CancellationToken token) => throw new NotSupportedException();
        public Task<CommandResult> CommitAsync(string path, string message, IReadOnlyCollection<string> relativePaths,
            CancellationToken token) => throw new NotSupportedException();
    }
}

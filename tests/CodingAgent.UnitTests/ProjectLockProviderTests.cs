using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed class ProjectLockProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-project-lock-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task AcquireAsync_DifferentRepositorySubdirectoriesShareOneProcessLock()
    {
        var firstPath = Path.Combine(_root, "src", "one");
        var secondPath = Path.Combine(_root, "tests", "two");
        Directory.CreateDirectory(firstPath);
        Directory.CreateDirectory(secondPath);
        var sut = new ProjectLockProvider(new RepositoryRootGitTool(_root));

        await using var first = await sut.AcquireAsync(firstPath, CancellationToken.None);
        using var waitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var secondAcquire = sut.AcquireAsync(secondPath, waitTimeout.Token).AsTask();
        await Task.Delay(50, waitTimeout.Token);

        Assert.False(secondAcquire.IsCompleted);
        await first.DisposeAsync();
        await using var second = await secondAcquire;
    }


    [Fact]
    public async Task ExplicitIdentity_SameSourceAcrossDifferentMountPathsIsSerialized()
    {
        var firstPath = Path.Combine(_root, "node-a", "repo");
        var secondPath = Path.Combine(_root, "node-b", "different-mount");
        Directory.CreateDirectory(firstPath);
        Directory.CreateDirectory(secondPath);
        var sut = new ProjectLockProvider(new SourceMutationLockOptions
        {
            IdentityMode = SourceMutationLockIdentityMode.Explicit
        });

        await using var first = await sut.AcquireAsync(
            new ProjectLockRequest(firstPath, "tenant-a/storage-7/repository-42"),
            CancellationToken.None);
        using var waitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var secondAcquire = sut.AcquireAsync(
            new ProjectLockRequest(secondPath, "tenant-a/storage-7/repository-42"),
            waitTimeout.Token).AsTask();
        await Task.Delay(50, waitTimeout.Token);

        Assert.False(secondAcquire.IsCompleted);
        await first.DisposeAsync();
        await using var second = await secondAcquire;
    }

    [Fact]
    public async Task ExplicitIdentity_DifferentTenantScopedSourcesAtSamePathDoNotShareLock()
    {
        Directory.CreateDirectory(_root);
        var sut = new ProjectLockProvider(new SourceMutationLockOptions
        {
            IdentityMode = SourceMutationLockIdentityMode.Explicit
        });

        await using var first = await sut.AcquireAsync(
            new ProjectLockRequest(_root, "tenant-a/repository-42"),
            CancellationToken.None);
        using var waitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var second = await sut.AcquireAsync(
            new ProjectLockRequest(_root, "tenant-b/repository-42"),
            waitTimeout.Token);
    }

    [Fact]
    public async Task ExplicitIdentity_MissingIdentityFailsClosed()
    {
        Directory.CreateDirectory(_root);
        var sut = new ProjectLockProvider(new SourceMutationLockOptions
        {
            IdentityMode = SourceMutationLockIdentityMode.Explicit
        });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.AcquireAsync(new ProjectLockRequest(_root), CancellationToken.None).AsTask());

        Assert.Contains("SourceIdentity", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PathMode_IgnoresExplicitIdentityUntilCoordinatedModeSwitch()
    {
        var firstPath = Path.Combine(_root, "src", "one");
        var secondPath = Path.Combine(_root, "tests", "two");
        Directory.CreateDirectory(firstPath);
        Directory.CreateDirectory(secondPath);
        var sut = new ProjectLockProvider(
            new SourceMutationLockOptions { IdentityMode = SourceMutationLockIdentityMode.Path },
            new RepositoryRootGitTool(_root));

        await using var first = await sut.AcquireAsync(
            new ProjectLockRequest(firstPath, "tenant-a/repository-1"),
            CancellationToken.None);
        using var waitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var secondAcquire = sut.AcquireAsync(
            new ProjectLockRequest(secondPath, "tenant-b/repository-2"),
            waitTimeout.Token).AsTask();
        await Task.Delay(50, waitTimeout.Token);

        Assert.False(secondAcquire.IsCompleted);
        await first.DisposeAsync();
        await using var second = await secondAcquire;
    }

    [Fact]
    public void SourceIdentity_NormalizesUnicodeButRemainsCaseSensitive()
    {
        var composed = SourceMutationIdentity.ComputeDigest(" tenant/仓库/café ");
        var decomposed = SourceMutationIdentity.ComputeDigest("tenant/仓库/café");
        var differentCase = SourceMutationIdentity.ComputeDigest("Tenant/仓库/café");

        Assert.Equal(composed, decomposed);
        Assert.NotEqual(composed, differentCase);
        Assert.Equal(64, composed.Length);
    }

    [Fact]
    public void SourceIdentity_RejectsOversizedAndControlCharacterValues()
    {
        Assert.Throws<ArgumentException>(() =>
            SourceMutationIdentity.Normalize(new string('x', SourceMutationIdentity.MaxLength + 1)));
        Assert.Throws<ArgumentException>(() =>
            SourceMutationIdentity.Normalize("tenant/repo\nforged"));
    }

    [Fact]
    public async Task LockHandle_DisposeIsIdempotent()
    {
        Directory.CreateDirectory(_root);
        var sut = new ProjectLockProvider();
        var handle = await sut.AcquireAsync(_root, CancellationToken.None);

        await handle.DisposeAsync();
        await handle.DisposeAsync();
        await using var reacquired = await sut.AcquireAsync(_root, CancellationToken.None);
    }

    [Fact]
    public async Task LockHandle_AfterDisposeFailsClosedOnOwnershipProbe()
    {
        Directory.CreateDirectory(_root);
        var sut = new ProjectLockProvider();
        var handle = await sut.AcquireAsync(_root, CancellationToken.None);
        await handle.DisposeAsync();

        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(async () =>
            await handle.EnsureActiveAsync(CancellationToken.None));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class RepositoryRootGitTool(string repositoryRoot) : IGitTool
    {
        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(new string('a', 40));

        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(Succeeded("diff"));

        public Task<CommandResult> CommitAsync(
            string projectPath,
            string message,
            IReadOnlyCollection<string> relativePaths,
            CancellationToken cancellationToken) =>
            Task.FromResult(Succeeded("commit"));

        public Task<string?> GetRepositoryRootAsync(
            string projectPath,
            CancellationToken cancellationToken) =>
            Task.FromResult<string?>(repositoryRoot);

        private static CommandResult Succeeded(string arguments) => new()
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "git",
            Arguments = arguments,
            ExitCode = 0
        };
    }
}

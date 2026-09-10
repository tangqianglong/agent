using System.Collections.Concurrent;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;

namespace CodingAgent.Infrastructure.Projects;

/// <summary>
/// Process-local project lock used by development and tests. Path mode lifts subdirectories to the
/// Git repository root. Explicit mode uses the stable control-plane source identity and therefore
/// behaves like the distributed provider when repositories are mounted at different node paths.
/// </summary>
public sealed class ProjectLockProvider : IProjectLockProvider
{
    private readonly IGitTool? _gitTool;
    private readonly SourceMutationLockIdentityMode _identityMode;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public ProjectLockProvider(IGitTool? gitTool = null)
        : this(new SourceMutationLockOptions(), gitTool) { }

    public ProjectLockProvider(SourceMutationLockOptions options, IGitTool? gitTool = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        // One provider must never split its lock namespace when the shared options object changes.
        // A mode switch requires a new provider and coordinated draining of older Workers.
        _identityMode = options.IdentityMode;
        _gitTool = gitTool;
    }

    public ValueTask<IProjectLockLease> AcquireAsync(
        string projectPath,
        CancellationToken cancellationToken) =>
        AcquireAsync(new ProjectLockRequest(projectPath), cancellationToken);

    public async ValueTask<IProjectLockLease> AcquireAsync(
        ProjectLockRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ProjectPath);

        var key = _identityMode switch
        {
            SourceMutationLockIdentityMode.Path => await ResolvePathKeyAsync(
                request.ProjectPath,
                cancellationToken),
            SourceMutationLockIdentityMode.Explicit => "explicit:" + SourceMutationIdentity.ComputeDigest(
                request.SourceIdentity ?? throw new InvalidOperationException(
                    "SourceMutationLock:IdentityMode=Explicit requires AgentRunRequest.SourceIdentity.")),
            _ => throw new InvalidOperationException(
                $"Unsupported source mutation lock identity mode '{_identityMode}'.")
        };

        var gate = _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Releaser(gate);
    }

    private async Task<string> ResolvePathKeyAsync(
        string projectPath,
        CancellationToken cancellationToken)
    {
        var normalizedPath = Path.GetFullPath(projectPath);
        if (_gitTool is not null)
        {
            var repositoryRoot = await _gitTool.GetRepositoryRootAsync(normalizedPath, cancellationToken);
            if (!string.IsNullOrWhiteSpace(repositoryRoot))
                normalizedPath = Path.GetFullPath(repositoryRoot);
        }

        return "path:" + NormalizePathKey(normalizedPath);
    }

    private static string NormalizePathKey(string path)
    {
        var normalized = Path.TrimEndingDirectorySeparator(path);
        return OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
    }

    private sealed class Releaser(SemaphoreSlim gate) : IProjectLockLease
    {
        private int _released;

        public CancellationToken LeaseLostToken => CancellationToken.None;

        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _released) != 0)
                throw new ProjectLockLeaseLostException("The process-local source mutation lease has already been released.");
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                gate.Release();
            return ValueTask.CompletedTask;
        }
    }
}

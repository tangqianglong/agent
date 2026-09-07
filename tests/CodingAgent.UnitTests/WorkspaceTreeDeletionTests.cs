using CodingAgent.Infrastructure.Workspaces;

namespace CodingAgent.UnitTests;

public sealed class WorkspaceTreeDeletionTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-workspace-delete-tests",
        Guid.NewGuid().ToString("N"));

    public WorkspaceTreeDeletionTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task DeleteAsync_DeletesNestedTreeAndReadOnlyFile()
    {
        var target = Path.Combine(_root, "target");
        var nested = target;
        for (var depth = 0; depth < 256; depth++)
        {
            nested = Path.Combine(nested, "d");
            Directory.CreateDirectory(nested);
        }

        var file = Path.Combine(nested, "payload.txt");
        await File.WriteAllTextAsync(file, "payload");
        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);

        await WorkspaceTreeDeletion.DeleteAsync(target, CancellationToken.None);

        Assert.False(Directory.Exists(target));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task DeleteAsync_PreCanceledTokenPreservesRoot()
    {
        var target = Path.Combine(_root, "cancelled");
        Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(Path.Combine(target, "payload.txt"), "payload");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => WorkspaceTreeDeletion.DeleteAsync(target, cancellation.Token));

        Assert.True(Directory.Exists(target));
    }

    [Fact]
    public async Task VerifyDeletionPostconditionAsync_WaitsForNamespaceAbsence()
    {
        var time = new ManualTimestampTimeProvider();
        var probes = 0;
        var delays = 0;

        await WorkspaceTreeDeletion.VerifyDeletionPostconditionAsync(
            "virtual-root",
            _ => ++probes < 3,
            (delay, token) =>
            {
                token.ThrowIfCancellationRequested();
                delays++;
                time.Advance(delay);
                return ValueTask.CompletedTask;
            },
            time,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(1),
            CancellationToken.None);

        Assert.Equal(3, probes);
        Assert.Equal(2, delays);
    }

    [Fact]
    public async Task VerifyDeletionPostconditionAsync_IndeterminateProbeFailsClosedAtDeadline()
    {
        var time = new ManualTimestampTimeProvider();
        var probes = 0;

        var error = await Assert.ThrowsAsync<IOException>(
            () => WorkspaceTreeDeletion.VerifyDeletionPostconditionAsync(
                "virtual-root",
                _ =>
                {
                    probes++;
                    throw new UnauthorizedAccessException("pending-delete");
                },
                (delay, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    time.Advance(delay);
                    return ValueTask.CompletedTask;
                },
                time,
                TimeSpan.FromSeconds(3),
                TimeSpan.FromSeconds(1),
                CancellationToken.None));

        Assert.Contains(
            WorkspaceTreeDeletion.DeletionPostconditionFailedMessage,
            error.Message,
            StringComparison.Ordinal);
        Assert.IsType<UnauthorizedAccessException>(error.InnerException);
        Assert.Equal(4, probes);
    }

    [Fact]
    public async Task VerifyDeletionPostconditionAsync_HonorsCancellationWhileWaiting()
    {
        var time = new ManualTimestampTimeProvider();
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => WorkspaceTreeDeletion.VerifyDeletionPostconditionAsync(
                "virtual-root",
                _ => true,
                (delay, token) =>
                {
                    time.Advance(delay);
                    cancellation.Cancel();
                    token.ThrowIfCancellationRequested();
                    return ValueTask.CompletedTask;
                },
                time,
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(1),
                cancellation.Token));
    }

    [Fact]
    public void ImplementationContract_UsesExplicitFramesInsteadOfManagedRecursion()
    {
        var root = RepositoryTestPaths.FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(
            root,
            "src",
            "CodingAgent.Infrastructure",
            "Workspaces",
            "WorkspaceTreeDeletion.cs"));
        var cleanup = File.ReadAllText(Path.Combine(
            root,
            "src",
            "CodingAgent.Infrastructure",
            "Workspaces",
            "DeveloperSessionWorkspaceCleanup.cs"));
        var manager = File.ReadAllText(Path.Combine(
            root,
            "src",
            "CodingAgent.Infrastructure",
            "Workspaces",
            "WorkspaceManager.cs"));

        Assert.Contains("new Stack<DirectoryFrame>()", source, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteTreeCore(", source, StringComparison.Ordinal);
        Assert.Contains("WorkspaceTreeDeletion.DeleteAsync", cleanup, StringComparison.Ordinal);
        Assert.Contains("WorkspaceTreeDeletion.DeleteAsync", manager, StringComparison.Ordinal);
        Assert.Contains("await _deleteWorkspaceTree(markerRoot, cancellationToken);", manager, StringComparison.Ordinal);
        Assert.Contains("await _deleteWorkspaceTree(deletionRoot, cancellationToken);", manager, StringComparison.Ordinal);
        Assert.DoesNotContain("Directory.Delete(markerRoot, recursive: true)", manager, StringComparison.Ordinal);
        Assert.DoesNotContain("Directory.Delete(path, recursive: true)", manager, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
        }
        Directory.Delete(_root, recursive: true);
    }

    private sealed class ManualTimestampTimeProvider : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

        public void Advance(TimeSpan duration) => Interlocked.Add(ref _timestamp, duration.Ticks);
    }
}

using System.Reflection;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Workspaces;

namespace CodingAgent.UnitTests;

[Collection(WorkspaceMaterializationTelemetryCollection.Name)]
public sealed class WorkspaceManagerConfigurationCustodyTests : IDisposable
{
    private const string Marker = ".coding-agent-workspace.json";
    private readonly string _owner = Guid.NewGuid().ToString("N");
    private readonly string _scratch = Path.GetFullPath(Path.GetTempPath());
    private readonly string _root;
    private readonly string _source;
    private readonly string _workspaces;
    private readonly string _alternate;

    public WorkspaceManagerConfigurationCustodyTests()
    {
        AssertPlainAncestors(_scratch);
        _root = Path.Combine(_scratch, "workspace-config-custody-" + _owner);
        Assert.False(Directory.Exists(_root) || File.Exists(_root));
        _source = Path.Combine(_root, "source");
        _workspaces = Path.Combine(_root, "isolated");
        _alternate = Path.Combine(_root, "alternate");
        Directory.CreateDirectory(_source);
        Directory.CreateDirectory(_alternate);
        File.WriteAllText(Path.Combine(_root, ".fixture-owner"), _owner);
        File.WriteAllText(Path.Combine(_source, "A.txt"), "1234");
        File.WriteAllText(Path.Combine(_source, "B.txt"), "5678");
        File.WriteAllText(Path.Combine(_alternate, "keep.txt"), "alternate-canary");
    }

    public static IEnumerable<object[]> LimitMutations()
    {
        foreach (var durable in new[] { false, true })
            foreach (var midflight in new[] { false, true })
                foreach (var limit in new[] { "files", "entries", "file-bytes", "total-bytes" })
                    foreach (var mutation in new[] { "relax", "tighten", "zero", "negative" })
                        yield return [durable, midflight, limit, mutation];
    }

    [Theory]
    [MemberData(nameof(LimitMutations))]
    public async Task CopyRetainsConstructionLimits(bool durable, bool midflight, string limit, string mutation)
    {
        var options = Options();
        var reject = mutation == "relax";
        if (reject) SetLimit(options, limit, StrictLimit(limit));
        var store = new LocalWorkspaceCheckpointStore();
        var git = DispatchProxy.Create<IGitTool, RepositoryProbe>();
        var probe = (RepositoryProbe)git;
        var manager = new WorkspaceManager(options, midflight ? git : null, null, store);
        var identity = Identity();
        void Mutate() => SetLimit(options, limit, mutation switch
        {
            "relax" => 100,
            "tighten" => StrictLimit(limit),
            "zero" => 0,
            _ => -1
        });
        Task<WorkspaceHandle> operation;
        if (midflight)
        {
            operation = Create(manager, identity, durable);
            await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(operation.IsCompleted);
            Mutate();
            probe.Release.SetResult(false);
        }
        else
        {
            Mutate();
            operation = Create(manager, identity, durable);
        }
        if (reject)
        {
            var error = await Assert.ThrowsAsync<IOException>(() => operation);
            Assert.Equal(LimitMessage(limit), error.Message);
            await AssertFailedCreation(store, identity, durable, _workspaces);
        }
        else
        {
            var handle = await operation;
            AssertCopy(handle, identity, _workspaces);
            await Delete(manager, store, identity, handle, durable);
        }
        Assert.Equal(midflight ? 1 : 0, probe.Calls);
        AssertCanaries();
    }

    public static IEnumerable<object[]> RootMutations()
    {
        foreach (var durable in new[] { false, true })
            foreach (var midflight in new[] { false, true })
                foreach (var mutation in new[] { "alternate", "null", "malformed" })
                    yield return [durable, midflight, mutation];
    }

    [Theory]
    [MemberData(nameof(RootMutations))]
    public async Task CreationRetainsCanonicalRoot(bool durable, bool midflight, string mutation)
    {
        var options = Options();
        options.WorkspaceRoot = Path.Combine(_workspaces, "unused", "..");
        var store = new LocalWorkspaceCheckpointStore();
        var git = DispatchProxy.Create<IGitTool, RepositoryProbe>();
        var probe = (RepositoryProbe)git;
        var manager = new WorkspaceManager(options, midflight ? git : null, null, store);
        Assert.False(Directory.Exists(_workspaces));
        var identity = Identity();
        Task<WorkspaceHandle> operation;
        if (midflight)
        {
            operation = Create(manager, identity, durable);
            await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(operation.IsCompleted);
            options.WorkspaceRoot = MutatedRoot(mutation);
            probe.Release.SetResult(false);
        }
        else
        {
            options.WorkspaceRoot = MutatedRoot(mutation);
            operation = Create(manager, identity, durable);
        }
        var handle = await operation;
        AssertCopy(handle, identity, _workspaces);
        await Delete(manager, store, identity, handle, durable);
        Assert.Equal(midflight ? 1 : 0, probe.Calls);
        AssertCanaries();
    }

    [Theory]
    [InlineData(false, "alternate")]
    [InlineData(false, "null")]
    [InlineData(false, "malformed")]
    [InlineData(true, "alternate")]
    [InlineData(true, "null")]
    [InlineData(true, "malformed")]
    public async Task CleanupRetainsOriginalRoot(bool durable, string mutation)
    {
        var options = Options();
        var store = new LocalWorkspaceCheckpointStore();
        var manager = new WorkspaceManager(options, store);
        var identity = Identity();
        var handle = await Create(manager, identity, durable);
        options.WorkspaceRoot = MutatedRoot(mutation);
        await Delete(manager, store, identity, handle, durable);
        AssertCanaries();
    }

    [Theory]
    [InlineData("alternate")]
    [InlineData("null")]
    [InlineData("malformed")]
    public async Task DurableTakeoverRetainsRootMarkerAndGeneration(string mutation)
    {
        var options = Options();
        var store = new LocalWorkspaceCheckpointStore();
        var manager = new WorkspaceManager(options, store);
        var identity = Identity();
        var first = await Create(manager, identity, true);
        var marker = File.ReadAllBytes(Path.Combine(first.RootPath, Marker));
        File.WriteAllText(Path.Combine(first.RootPath, "generated.txt"), "resume-canary");
        options.WorkspaceRoot = MutatedRoot(mutation);
        var takeover = identity with { Lease = identity.Lease with { LeaseOwner = "worker-2", FencingToken = 8 } };
        var recovered = await Create(manager, takeover, true);
        Assert.Equal(first.RootPath, recovered.RootPath);
        Assert.Equal(first.WorkspaceId, recovered.WorkspaceId);
        Assert.Equal(first.Generation, recovered.Generation);
        Assert.Equal(8, recovered.LastFencingToken);
        Assert.Equal(marker, File.ReadAllBytes(Path.Combine(recovered.RootPath, Marker)));
        Assert.Equal("resume-canary", File.ReadAllText(Path.Combine(recovered.RootPath, "generated.txt")));
        await Delete(manager, store, takeover, recovered, true);
        AssertCanaries();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeparateInstancesOwnSeparateRootAndLimitSnapshots(bool durable)
    {
        var options = Options();
        var store = new LocalWorkspaceCheckpointStore();
        var first = new WorkspaceManager(options, store);
        options.WorkspaceRoot = _alternate;
        options.MaxWorkspaceFileBytes = 3;
        var second = new WorkspaceManager(options, store);
        options.WorkspaceRoot = _workspaces;
        options.MaxWorkspaceFileBytes = 100;
        var firstIdentity = Identity();
        var handle = await Create(first, firstIdentity, durable);
        AssertCopy(handle, firstIdentity, _workspaces);
        var secondIdentity = Identity();
        var error = await Assert.ThrowsAsync<IOException>(() => Create(second, secondIdentity, durable));
        Assert.Equal(WorkspaceManager.WorkspaceFileByteLimitExceededMessage, error.Message);
        await AssertFailedCreation(store, secondIdentity, durable, _alternate);
        await Delete(first, store, firstIdentity, handle, durable);
        AssertCanaries();
    }

    public static IEnumerable<object[]> UnchangedLimits()
    {
        foreach (var durable in new[] { false, true })
            foreach (var limit in new[] { "files", "entries", "file-bytes", "total-bytes" })
                yield return [durable, limit];
    }

    [Theory]
    [MemberData(nameof(UnchangedLimits))]
    public async Task UnchangedStrictLimitsStillFailClosed(bool durable, string limit)
    {
        var options = Options();
        SetLimit(options, limit, StrictLimit(limit));
        var store = new LocalWorkspaceCheckpointStore();
        var manager = new WorkspaceManager(options, store);
        var identity = Identity();
        var error = await Assert.ThrowsAsync<IOException>(() => Create(manager, identity, durable));
        Assert.Equal(LimitMessage(limit), error.Message);
        await AssertFailedCreation(store, identity, durable, _workspaces);
        AssertCanaries();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RelativeRootAndExactLimitsRemainSupported(bool durable)
    {
        var options = Options();
        options.WorkspaceRoot = Path.GetRelativePath(Path.Combine(_scratch, "CodingAgent"), _workspaces);
        options.MaxWorkspaceFiles = 2;
        options.MaxWorkspaceTreeEntries = 2;
        options.MaxWorkspaceFileBytes = 4;
        options.MaxWorkspaceBytes = 8;
        var store = new LocalWorkspaceCheckpointStore();
        var manager = new WorkspaceManager(options, store);
        Assert.False(Directory.Exists(_workspaces));
        var identity = Identity();
        var handle = await Create(manager, identity, durable);
        AssertCopy(handle, identity, _workspaces);
        await Delete(manager, store, identity, handle, durable);
        AssertCanaries();
    }

    [Fact]
    public async Task MutatedRootCannotAuthorizeForgedLegacyDeletion()
    {
        var options = Options();
        var manager = new WorkspaceManager(options);
        options.WorkspaceRoot = _root;
        var forged = new WorkspaceHandle(_source, _source, true);
        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() => manager.DeleteWorkspaceAsync(forged, CancellationToken.None));
        AssertCanaries();
    }

    [Fact]
    public async Task UnchangedRootStillRejectsForgedLegacyDeletion()
    {
        var manager = new WorkspaceManager(Options());
        var forged = new WorkspaceHandle(_source, _source, true);
        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() => manager.DeleteWorkspaceAsync(forged, CancellationToken.None));
        AssertCanaries();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledCopyPreservesFailureCleanup(bool durable)
    {
        var store = new LocalWorkspaceCheckpointStore();
        var manager = new WorkspaceManager(Options(), store);
        var identity = Identity();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => durable
            ? manager.AcquireIsolatedWorkspaceAsync(identity.Context, identity.Lease, _source, cancellation.Token)
            : manager.CreateIsolatedWorkspaceAsync(identity.Context.RunId, _source, cancellation.Token));
        Assert.False(File.Exists(Path.Combine(_workspaces, identity.Context.RunId.ToString("N"), Marker)));
        if (!durable) Assert.False(Directory.Exists(Path.Combine(_workspaces, identity.Context.RunId.ToString("N"))));
        AssertCanaries();
    }

    [Fact]
    public void ConstructionRejectsMalformedRootBeforeAnyWorkspaceCreation()
    {
        var options = Options();
        options.WorkspaceRoot = "invalid\0root";
        Assert.Throws<ArgumentException>(() => new WorkspaceManager(options));
        Assert.False(Directory.Exists(_workspaces));
        AssertCanaries();
    }

    [Fact]
    public void ConstructionRejectsNullOptions()
    {
        Assert.Throws<ArgumentNullException>(() => new WorkspaceManager(null!));
        Assert.False(Directory.Exists(_workspaces));
        AssertCanaries();
    }

    private AgentOptions Options() => new()
    {
        WorkspaceRoot = _workspaces,
        MaxWorkspaceFiles = 100,
        MaxWorkspaceTreeEntries = 100,
        MaxWorkspaceFileBytes = 100,
        MaxWorkspaceBytes = 100
    };

    private string MutatedRoot(string mutation) => mutation switch
    {
        "alternate" => _alternate,
        "null" => null!,
        _ => "invalid\0root"
    };

    private static long StrictLimit(string limit) => limit switch { "file-bytes" => 3, "total-bytes" => 7, _ => 1 };
    private static void SetLimit(AgentOptions options, string limit, long value)
    {
        switch (limit)
        {
            case "files": options.MaxWorkspaceFiles = (int)value; break;
            case "entries": options.MaxWorkspaceTreeEntries = (int)value; break;
            case "file-bytes": options.MaxWorkspaceFileBytes = value; break;
            case "total-bytes": options.MaxWorkspaceBytes = value; break;
            default: throw new ArgumentOutOfRangeException(nameof(limit));
        }
    }

    private static string LimitMessage(string limit) => limit switch
    {
        "files" => "项目文件数超过隔离工作区上限：1。",
        "entries" => WorkspaceManager.WorkspaceTreeEntryLimitExceededMessage,
        "file-bytes" => WorkspaceManager.WorkspaceFileByteLimitExceededMessage,
        "total-bytes" => WorkspaceManager.WorkspaceTotalByteLimitExceededMessage,
        _ => throw new ArgumentOutOfRangeException(nameof(limit))
    };

    private Task<WorkspaceHandle> Create(WorkspaceManager manager, ExecutionIdentity identity, bool durable) => durable
        ? manager.AcquireIsolatedWorkspaceAsync(identity.Context, identity.Lease, _source, CancellationToken.None)
        : manager.CreateIsolatedWorkspaceAsync(identity.Context.RunId, _source, CancellationToken.None);

    private static async Task Delete(WorkspaceManager manager, LocalWorkspaceCheckpointStore store,
        ExecutionIdentity identity, WorkspaceHandle handle, bool durable)
    {
        if (durable)
        {
            await manager.DeleteWorkspaceAsync(handle, identity.Lease, CancellationToken.None);
            var checkpoint = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
            Assert.Equal(WorkspaceCheckpointState.Cleaned, checkpoint.State);
        }
        else await manager.DeleteWorkspaceAsync(handle, CancellationToken.None);
        Assert.False(Directory.Exists(handle.RootPath));
    }

    private static async Task AssertFailedCreation(LocalWorkspaceCheckpointStore store, ExecutionIdentity identity,
        bool durable, string root)
    {
        var target = Path.Combine(root, identity.Context.RunId.ToString("N"));
        Assert.False(File.Exists(Path.Combine(target, Marker)));
        if (durable)
        {
            var checkpoint = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
            Assert.Equal(target, checkpoint.Definition.CanonicalRoot);
            Assert.Equal(WorkspaceCheckpointState.ManualRecovery, checkpoint.State);
            Assert.Equal("workspace-creation-incomplete", checkpoint.ManualRecoveryReason);
            Assert.True(Directory.Exists(target));
        }
        else Assert.False(Directory.Exists(target));
    }

    private static void AssertCopy(WorkspaceHandle handle, ExecutionIdentity identity, string root)
    {
        Assert.Equal(Path.Combine(root, identity.Context.RunId.ToString("N")), handle.RootPath);
        Assert.Equal("1234", File.ReadAllText(Path.Combine(handle.RootPath, "A.txt")));
        Assert.Equal("5678", File.ReadAllText(Path.Combine(handle.RootPath, "B.txt")));
    }

    private void AssertCanaries()
    {
        Assert.Equal("1234", File.ReadAllText(Path.Combine(_source, "A.txt")));
        Assert.Equal("5678", File.ReadAllText(Path.Combine(_source, "B.txt")));
        Assert.Equal("alternate-canary", File.ReadAllText(Path.Combine(_alternate, "keep.txt")));
    }

    private static ExecutionIdentity Identity()
    {
        var runId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        return new(new AgentRunExecutionContext(runId, attemptId, 1), new AgentJournalExecutionLease(
            Guid.NewGuid(), runId, attemptId, 1, "worker-1", 7, "unit-worker/v1", "unit-orchestrator/v1", 8));
    }

    private sealed record ExecutionIdentity(AgentRunExecutionContext Context, AgentJournalExecutionLease Lease);

    public class RepositoryProbe : DispatchProxy
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Assert.Equal(nameof(IGitTool.IsRepositoryAsync), targetMethod?.Name);
            Calls++;
            Entered.TrySetResult();
            return Release.Task;
        }
    }

    private static void AssertPlainAncestors(string path)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(path)); current is not null; current = current.Parent)
            Assert.False((current.Attributes & FileAttributes.ReparsePoint) != 0);
    }

    public void Dispose()
    {
        // Refuse recursive cleanup unless this exact generated fixture and every entry are ordinary owned paths.
        Assert.Equal(Path.Combine(_scratch, "workspace-config-custody-" + _owner), Path.GetFullPath(_root));
        Assert.Equal("workspace-config-custody-" + _owner, Path.GetRelativePath(_scratch, _root));
        AssertPlainAncestors(_root);
        Assert.Equal(_owner, File.ReadAllText(Path.Combine(_root, ".fixture-owner")));
        var pending = new Stack<string>();
        pending.Push(_root);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                Assert.StartsWith(_root + Path.DirectorySeparatorChar, Path.GetFullPath(entry), StringComparison.Ordinal);
                var attributes = File.GetAttributes(entry);
                Assert.False((attributes & FileAttributes.ReparsePoint) != 0);
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
            }
        }
        Directory.Delete(_root, recursive: true);
    }
}

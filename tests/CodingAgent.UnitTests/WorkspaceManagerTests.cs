using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Workspaces;

namespace CodingAgent.UnitTests;

[Collection(WorkspaceMaterializationTelemetryCollection.Name)]
public sealed class WorkspaceManagerTests : IDisposable
{
    private const string MarkerFileName = ".coding-agent-workspace.json";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "coding-agent-workspace-tests", Guid.NewGuid().ToString("N"));
    private readonly string _source;
    private readonly string _workspaces;

    public WorkspaceManagerTests()
    {
        _source = Path.Combine(_root, "source");
        _workspaces = Path.Combine(_root, "isolated");
        Directory.CreateDirectory(_source);
    }

    [Fact]
    public void RestrictedWorkspaceMaterializationMetrics_RejectUnknownDimensionsAndInvalidValues()
    {
        var callbacks = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Name.StartsWith(
                    "coding_agent.restricted_workspace.materialization.",
                    StringComparison.Ordinal))
                {
                    current.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => Interlocked.Increment(ref callbacks));
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => Interlocked.Increment(ref callbacks));
        listener.Start();

        Assert.False(AgentDiagnostics.TryRecordRestrictedWorkspaceMaterialization(
            "git",
            "completed",
            "none",
            0,
            0,
            0,
            0));
        Assert.False(AgentDiagnostics.TryRecordRestrictedWorkspaceMaterialization(
            "legacy",
            "completed",
            "cancelled",
            0,
            0,
            0,
            0));
        Assert.False(AgentDiagnostics.TryRecordRestrictedWorkspaceMaterialization(
            "durable",
            "failed",
            "file-byte-limit",
            0,
            0,
            0,
            0));
        Assert.False(AgentDiagnostics.TryRecordRestrictedWorkspaceMaterialization(
            "legacy",
            "completed",
            "none",
            double.NaN,
            0,
            0,
            0));
        Assert.False(AgentDiagnostics.TryRecordRestrictedWorkspaceMaterialization(
            "legacy",
            "completed",
            "none",
            0,
            -1,
            0,
            0));

        Assert.Equal(0, Volatile.Read(ref callbacks));
    }

    [Fact]
    public void RestrictedWorkspaceMaterializationFailureClassification_UsesStableBoundedReasons()
    {
        Assert.Equal(
            ("rejected", "tree-entry-limit"),
            WorkspaceManager.ClassifyRestrictedWorkspaceMaterializationFailure(
                new IOException(WorkspaceManager.WorkspaceTreeEntryLimitExceededMessage)));
        Assert.Equal(
            ("rejected", "file-byte-limit"),
            WorkspaceManager.ClassifyRestrictedWorkspaceMaterializationFailure(
                new IOException(WorkspaceManager.WorkspaceFileByteLimitExceededMessage)));
        Assert.Equal(
            ("rejected", "total-byte-limit"),
            WorkspaceManager.ClassifyRestrictedWorkspaceMaterializationFailure(
                new IOException(WorkspaceManager.WorkspaceTotalByteLimitExceededMessage)));
        Assert.Equal(
            ("failed", "io-failure"),
            WorkspaceManager.ClassifyRestrictedWorkspaceMaterializationFailure(
                new IOException("source became unavailable")));
        Assert.Equal(
            ("rejected", "security-boundary"),
            WorkspaceManager.ClassifyRestrictedWorkspaceMaterializationFailure(
                new UnauthorizedAccessException("access denied")));
        Assert.Equal(
            ("failed", "unexpected"),
            WorkspaceManager.ClassifyRestrictedWorkspaceMaterializationFailure(
                new InvalidOperationException("unexpected")));
    }

    [Fact]
    public async Task CreateIsolatedWorkspace_RecordsCompletedResourceMetricsWithoutPayloadTags()
    {
        File.WriteAllBytes(Path.Combine(_source, "A.bin"), [1, 2, 3]);
        Directory.CreateDirectory(Path.Combine(_source, "empty"));
        var longs = new ConcurrentQueue<LongMeasurement>();
        var doubles = new ConcurrentQueue<DoubleMeasurement>();
        using var listener = ListenForRestrictedWorkspaceMaterialization(longs, doubles);
        var sut = new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = _workspaces,
            MaxWorkspaceTreeEntries = 2,
            MaxWorkspaceFiles = 1,
            MaxWorkspaceBytes = 3,
            MaxWorkspaceFileBytes = 3
        });

        var workspace = await sut.CreateIsolatedWorkspaceAsync(
            Guid.NewGuid(),
            _source,
            CancellationToken.None);

        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(Path.Combine(workspace.RootPath, "A.bin")));
        AssertSingleLongMeasurement(
            longs,
            AgentDiagnostics.RestrictedWorkspaceMaterializationAttemptMetricName,
            1,
            "legacy",
            "completed",
            "none");
        AssertSingleLongMeasurement(
            longs,
            AgentDiagnostics.RestrictedWorkspaceMaterializationEntriesMetricName,
            2,
            "legacy",
            "completed",
            "none");
        AssertSingleLongMeasurement(
            longs,
            AgentDiagnostics.RestrictedWorkspaceMaterializationFilesMetricName,
            1,
            "legacy",
            "completed",
            "none");
        AssertSingleLongMeasurement(
            longs,
            AgentDiagnostics.RestrictedWorkspaceMaterializationBytesMetricName,
            3,
            "legacy",
            "completed",
            "none");
        var duration = Assert.Single(
            doubles,
            measurement => measurement.Instrument ==
                AgentDiagnostics.RestrictedWorkspaceMaterializationDurationMetricName);
        Assert.True(duration.Value >= 0);
        AssertStableWorkspaceMetricTags(duration.Tags, "legacy", "completed", "none");
    }

    [Fact]
    public async Task CreateIsolatedWorkspace_RecordsFileByteLimitRejectionAndCompletedBytesOnly()
    {
        File.WriteAllBytes(Path.Combine(_source, "A.bin"), [1, 2, 3, 4]);
        var longs = new ConcurrentQueue<LongMeasurement>();
        var doubles = new ConcurrentQueue<DoubleMeasurement>();
        using var listener = ListenForRestrictedWorkspaceMaterialization(longs, doubles);
        var runId = Guid.NewGuid();
        var sut = new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = _workspaces,
            MaxWorkspaceTreeEntries = 1,
            MaxWorkspaceFiles = 1,
            MaxWorkspaceBytes = 10,
            MaxWorkspaceFileBytes = 3
        });

        var error = await Assert.ThrowsAsync<IOException>(() =>
            sut.CreateIsolatedWorkspaceAsync(runId, _source, CancellationToken.None));

        Assert.Equal(WorkspaceManager.WorkspaceFileByteLimitExceededMessage, error.Message);
        Assert.False(Directory.Exists(Path.Combine(_workspaces, runId.ToString("N"))));
        AssertSingleLongMeasurement(
            longs,
            AgentDiagnostics.RestrictedWorkspaceMaterializationAttemptMetricName,
            1,
            "legacy",
            "rejected",
            "file-byte-limit");
        AssertSingleLongMeasurement(
            longs,
            AgentDiagnostics.RestrictedWorkspaceMaterializationEntriesMetricName,
            1,
            "legacy",
            "rejected",
            "file-byte-limit");
        AssertSingleLongMeasurement(
            longs,
            AgentDiagnostics.RestrictedWorkspaceMaterializationFilesMetricName,
            1,
            "legacy",
            "rejected",
            "file-byte-limit");
        AssertSingleLongMeasurement(
            longs,
            AgentDiagnostics.RestrictedWorkspaceMaterializationBytesMetricName,
            0,
            "legacy",
            "rejected",
            "file-byte-limit");
        var duration = Assert.Single(
            doubles,
            measurement => measurement.Instrument ==
                AgentDiagnostics.RestrictedWorkspaceMaterializationDurationMetricName);
        AssertStableWorkspaceMetricTags(duration.Tags, "legacy", "rejected", "file-byte-limit");
    }

    [Fact]
    public async Task DurableAcquire_RecordsDurableMaterializationMode()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "source");
        var identity = CreateExecutionIdentity();
        var longs = new ConcurrentQueue<LongMeasurement>();
        var doubles = new ConcurrentQueue<DoubleMeasurement>();
        using var listener = ListenForRestrictedWorkspaceMaterialization(longs, doubles);
        var store = new LocalWorkspaceCheckpointStore();
        var sut = new WorkspaceManager(
            new AgentOptions
            {
                WorkspaceRoot = _workspaces,
                MaxWorkspaceTreeEntries = 1,
                MaxWorkspaceFiles = 1,
                MaxWorkspaceBytes = 6,
                MaxWorkspaceFileBytes = 6
            },
            git: null,
            sandboxLifecycle: null,
            store);

        var workspace = await sut.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);

        Assert.Equal("source", await File.ReadAllTextAsync(Path.Combine(workspace.RootPath, "A.cs")));
        AssertSingleLongMeasurement(
            longs,
            AgentDiagnostics.RestrictedWorkspaceMaterializationAttemptMetricName,
            1,
            "durable",
            "completed",
            "none");
        AssertSingleLongMeasurement(
            longs,
            AgentDiagnostics.RestrictedWorkspaceMaterializationBytesMetricName,
            6,
            "durable",
            "completed",
            "none");
    }

    [Fact]
    public async Task CreateIsolatedWorkspace_HostileMetricListenerCannotReplaceFailureOrCleanup()
    {
        File.WriteAllBytes(Path.Combine(_source, "A.bin"), new byte[4]);
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Name.StartsWith(
                    "coding_agent.restricted_workspace.materialization.",
                    StringComparison.Ordinal))
                {
                    current.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("hostile metric listener"));
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
            throw new InvalidOperationException("hostile metric listener"));
        listener.Start();
        var runId = Guid.NewGuid();
        var sut = new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = _workspaces,
            MaxWorkspaceTreeEntries = 1,
            MaxWorkspaceFiles = 1,
            MaxWorkspaceBytes = 10,
            MaxWorkspaceFileBytes = 3
        });

        var error = await Assert.ThrowsAsync<IOException>(() =>
            sut.CreateIsolatedWorkspaceAsync(runId, _source, CancellationToken.None));

        Assert.Equal(WorkspaceManager.WorkspaceFileByteLimitExceededMessage, error.Message);
        Assert.False(Directory.Exists(Path.Combine(_workspaces, runId.ToString("N"))));
    }

    [Fact]
    public async Task CreateIsolatedWorkspace_AllowsExactSingleFileByteLimit()
    {
        var expected = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
        File.WriteAllBytes(Path.Combine(_source, "A.bin"), expected);
        var runId = Guid.NewGuid();
        var sut = new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = _workspaces,
            MaxWorkspaceFiles = 1,
            MaxWorkspaceBytes = expected.Length,
            MaxWorkspaceFileBytes = expected.Length
        });

        var workspace = await sut.CreateIsolatedWorkspaceAsync(runId, _source, CancellationToken.None);

        Assert.Equal(expected, await File.ReadAllBytesAsync(Path.Combine(workspace.RootPath, "A.bin")));
    }

    [Fact]
    public async Task CreateIsolatedWorkspace_RejectsSingleFileByteLimitPlusOneAndCleansPartialCopy()
    {
        File.WriteAllBytes(Path.Combine(_source, "A.bin"), new byte[33]);
        var runId = Guid.NewGuid();
        var sut = new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = _workspaces,
            MaxWorkspaceFiles = 1,
            MaxWorkspaceBytes = 100,
            MaxWorkspaceFileBytes = 32
        });

        var error = await Assert.ThrowsAsync<IOException>(() =>
            sut.CreateIsolatedWorkspaceAsync(runId, _source, CancellationToken.None));

        Assert.Equal(WorkspaceManager.WorkspaceFileByteLimitExceededMessage, error.Message);
        Assert.DoesNotContain(_source, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(_workspaces, runId.ToString("N"))));
    }

    [Fact]
    public async Task CreateIsolatedWorkspace_AllowsExactWorkspaceTotalByteLimit()
    {
        File.WriteAllBytes(Path.Combine(_source, "A.bin"), new byte[16]);
        File.WriteAllBytes(Path.Combine(_source, "B.bin"), new byte[16]);
        var runId = Guid.NewGuid();
        var sut = new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = _workspaces,
            MaxWorkspaceFiles = 2,
            MaxWorkspaceBytes = 32,
            MaxWorkspaceFileBytes = 32
        });

        var workspace = await sut.CreateIsolatedWorkspaceAsync(runId, _source, CancellationToken.None);

        Assert.Equal(16, new FileInfo(Path.Combine(workspace.RootPath, "A.bin")).Length);
        Assert.Equal(16, new FileInfo(Path.Combine(workspace.RootPath, "B.bin")).Length);
    }

    [Fact]
    public async Task CreateIsolatedWorkspace_RejectsWorkspaceTotalByteLimitPlusOneAndCleansPartialCopy()
    {
        File.WriteAllBytes(Path.Combine(_source, "A.bin"), new byte[16]);
        File.WriteAllBytes(Path.Combine(_source, "B.bin"), new byte[17]);
        var runId = Guid.NewGuid();
        var sut = new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = _workspaces,
            MaxWorkspaceFiles = 2,
            MaxWorkspaceBytes = 32,
            MaxWorkspaceFileBytes = 100
        });

        var error = await Assert.ThrowsAsync<IOException>(() =>
            sut.CreateIsolatedWorkspaceAsync(runId, _source, CancellationToken.None));

        Assert.Equal(WorkspaceManager.WorkspaceTotalByteLimitExceededMessage, error.Message);
        Assert.DoesNotContain(_source, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(_workspaces, runId.ToString("N"))));
    }

    [Fact]
    public async Task DurableAcquire_FileByteLimitMarksIncompleteAndNeverPublishesMarker()
    {
        File.WriteAllBytes(Path.Combine(_source, "A.bin"), new byte[33]);
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var sut = new WorkspaceManager(
            new AgentOptions
            {
                WorkspaceRoot = _workspaces,
                MaxWorkspaceTreeEntries = 1,
                MaxWorkspaceFiles = 1,
                MaxWorkspaceBytes = 100,
                MaxWorkspaceFileBytes = 32
            },
            git: null,
            sandboxLifecycle: null,
            store);

        var error = await Assert.ThrowsAsync<IOException>(() => sut.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None));

        var checkpoint = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceManager.WorkspaceFileByteLimitExceededMessage, error.Message);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, checkpoint.State);
        Assert.Equal("workspace-creation-incomplete", checkpoint.ManualRecoveryReason);
        Assert.True(Directory.Exists(checkpoint.Definition.CanonicalRoot));
        Assert.False(File.Exists(Path.Combine(checkpoint.Definition.CanonicalRoot, MarkerFileName)));
    }
    [Fact]
    public async Task CreateIsolatedWorkspace_RejectsFileCountOverLimitAndCleansPartialCopy()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "a");
        File.WriteAllText(Path.Combine(_source, "B.cs"), "b");
        var runId = Guid.NewGuid();
        var sut = new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = _workspaces,
            MaxWorkspaceFiles = 1,
            MaxWorkspaceBytes = 100,
            MaxWorkspaceFileBytes = 100
        });

        await Assert.ThrowsAsync<IOException>(() => sut.CreateIsolatedWorkspaceAsync(runId, _source, CancellationToken.None));

        Assert.False(Directory.Exists(Path.Combine(_workspaces, runId.ToString("N"))));
    }

    [Fact]
    public async Task CreateIsolatedWorkspace_AllowsExactSharedTreeEntryBudget()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "a");
        Directory.CreateDirectory(Path.Combine(_source, "empty"));
        var runId = Guid.NewGuid();
        var sut = new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = _workspaces,
            MaxWorkspaceTreeEntries = 2,
            MaxWorkspaceFiles = 1,
            MaxWorkspaceBytes = 100,
            MaxWorkspaceFileBytes = 100
        });

        var workspace = await sut.CreateIsolatedWorkspaceAsync(runId, _source, CancellationToken.None);

        Assert.Equal("a", File.ReadAllText(Path.Combine(workspace.RootPath, "A.cs")));
        Assert.True(Directory.Exists(Path.Combine(workspace.RootPath, "empty")));
    }

    [Fact]
    public async Task CreateIsolatedWorkspace_RejectsTreeEntryBudgetPlusOneAndCleansPartialCopy()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "a");
        Directory.CreateDirectory(Path.Combine(_source, "empty-a"));
        Directory.CreateDirectory(Path.Combine(_source, "empty-b"));
        var runId = Guid.NewGuid();
        var sut = new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = _workspaces,
            MaxWorkspaceTreeEntries = 2,
            MaxWorkspaceFiles = 2,
            MaxWorkspaceBytes = 100,
            MaxWorkspaceFileBytes = 100
        });

        var error = await Assert.ThrowsAsync<IOException>(() =>
            sut.CreateIsolatedWorkspaceAsync(runId, _source, CancellationToken.None));

        Assert.Equal(WorkspaceManager.WorkspaceTreeEntryLimitExceededMessage, error.Message);
        Assert.DoesNotContain(_source, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(_workspaces, runId.ToString("N"))));
    }

    [Fact]
    public async Task CreateIsolatedWorkspace_IgnoredAndEmptyDirectoriesConsumeGlobalTreeEntryBudget()
    {
        Directory.CreateDirectory(Path.Combine(_source, "bin"));
        Directory.CreateDirectory(Path.Combine(_source, "empty"));
        var runId = Guid.NewGuid();
        var sut = new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = _workspaces,
            MaxWorkspaceTreeEntries = 1,
            MaxWorkspaceFiles = 1,
            MaxWorkspaceBytes = 100,
            MaxWorkspaceFileBytes = 100
        });

        var error = await Assert.ThrowsAsync<IOException>(() =>
            sut.CreateIsolatedWorkspaceAsync(runId, _source, CancellationToken.None));

        Assert.Equal(WorkspaceManager.WorkspaceTreeEntryLimitExceededMessage, error.Message);
        Assert.False(Directory.Exists(Path.Combine(_workspaces, runId.ToString("N"))));
    }

    [Fact]
    public async Task CreateIsolatedWorkspace_PreCancelledEnumerationCleansPartialWorkspaceAndRecordsCancellation()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "a");
        var longs = new ConcurrentQueue<LongMeasurement>();
        var doubles = new ConcurrentQueue<DoubleMeasurement>();
        using var listener = ListenForRestrictedWorkspaceMaterialization(longs, doubles);
        var runId = Guid.NewGuid();
        var sut = new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = _workspaces,
            MaxWorkspaceTreeEntries = 2,
            MaxWorkspaceFiles = 1,
            MaxWorkspaceBytes = 100,
            MaxWorkspaceFileBytes = 100
        });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.CreateIsolatedWorkspaceAsync(runId, _source, cancellation.Token));

        Assert.False(Directory.Exists(Path.Combine(_workspaces, runId.ToString("N"))));
        AssertSingleLongMeasurement(
            longs,
            AgentDiagnostics.RestrictedWorkspaceMaterializationAttemptMetricName,
            1,
            "legacy",
            "cancelled",
            "cancelled");
        AssertSingleLongMeasurement(
            longs,
            AgentDiagnostics.RestrictedWorkspaceMaterializationEntriesMetricName,
            0,
            "legacy",
            "cancelled",
            "cancelled");
        AssertSingleLongMeasurement(
            longs,
            AgentDiagnostics.RestrictedWorkspaceMaterializationFilesMetricName,
            0,
            "legacy",
            "cancelled",
            "cancelled");
        AssertSingleLongMeasurement(
            longs,
            AgentDiagnostics.RestrictedWorkspaceMaterializationBytesMetricName,
            0,
            "legacy",
            "cancelled",
            "cancelled");
        var duration = Assert.Single(
            doubles,
            measurement => measurement.Instrument ==
                AgentDiagnostics.RestrictedWorkspaceMaterializationDurationMetricName);
        AssertStableWorkspaceMetricTags(duration.Tags, "legacy", "cancelled", "cancelled");
    }

    [Fact]
    public async Task CreateIsolatedWorkspace_RejectsTotalBytesOverLimit()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "12345");
        File.WriteAllText(Path.Combine(_source, "B.cs"), "67890");
        var sut = new WorkspaceManager(new AgentOptions
        {
            WorkspaceRoot = _workspaces,
            MaxWorkspaceFiles = 10,
            MaxWorkspaceBytes = 9,
            MaxWorkspaceFileBytes = 100
        });

        await Assert.ThrowsAsync<IOException>(() => sut.CreateIsolatedWorkspaceAsync(Guid.NewGuid(), _source, CancellationToken.None));
    }

    [Fact]
    public async Task CreateIsolatedWorkspace_RejectsExistingRunDirectory()
    {
        var runId = Guid.NewGuid();
        Directory.CreateDirectory(Path.Combine(_workspaces, runId.ToString("N")));
        var sut = new WorkspaceManager(new AgentOptions { WorkspaceRoot = _workspaces });

        await Assert.ThrowsAsync<IOException>(() => sut.CreateIsolatedWorkspaceAsync(runId, _source, CancellationToken.None));
    }

    [Fact]
    public async Task DurableAcquire_TreeEntryLimitMarksIncompleteAndNeverPublishesMarker()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "a");
        Directory.CreateDirectory(Path.Combine(_source, "empty"));
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var sut = new WorkspaceManager(
            new AgentOptions
            {
                WorkspaceRoot = _workspaces,
                MaxWorkspaceTreeEntries = 1,
                MaxWorkspaceFiles = 1,
                MaxWorkspaceBytes = 100,
                MaxWorkspaceFileBytes = 100
            },
            git: null,
            sandboxLifecycle: null,
            store);

        var error = await Assert.ThrowsAsync<IOException>(() => sut.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None));

        var checkpoint = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceManager.WorkspaceTreeEntryLimitExceededMessage, error.Message);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, checkpoint.State);
        Assert.Equal("workspace-creation-incomplete", checkpoint.ManualRecoveryReason);
        Assert.True(Directory.Exists(checkpoint.Definition.CanonicalRoot));
        Assert.False(File.Exists(Path.Combine(checkpoint.Definition.CanonicalRoot, MarkerFileName)));
    }

    [Fact]
    public async Task DurableAcquire_FirstCreate_WritesCanonicalMarkerWithoutSourcePath()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "source");
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var sut = CreateDurableManager(store);

        var handle = await sut.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);

        var markerPath = Path.Combine(handle.MarkerRoot!, MarkerFileName);
        var marker = await File.ReadAllTextAsync(markerPath);
        Assert.True(handle.CheckpointManaged);
        Assert.Equal(identity.Context.RunId, handle.RunId);
        Assert.Equal(identity.Context.RunAttemptId, handle.RunAttemptId);
        Assert.NotNull(handle.WorkspaceId);
        Assert.NotNull(handle.Generation);
        Assert.Equal(identity.Lease.FencingToken, handle.LastFencingToken);
        Assert.Equal("source", await File.ReadAllTextAsync(Path.Combine(handle.RootPath, "A.cs")));
        Assert.StartsWith("{\"schemaVersion\":1,", marker, StringComparison.Ordinal);
        Assert.DoesNotContain(Path.GetFullPath(_source), marker, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"\"workspaceId\":\"{handle.WorkspaceId:N}\"", marker, StringComparison.Ordinal);
        Assert.Equal(marker.Trim(), marker);
    }

    [Fact]
    public async Task DurableAcquire_ValidMarker_AttachesSameGenerationWithoutRecopy()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "source");
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var firstManager = CreateDurableManager(store);
        var first = await firstManager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);
        File.WriteAllText(Path.Combine(first.RootPath, "generated.bin"), "artifact");

        var takeoverLease = identity.Lease with { LeaseOwner = "worker-2", FencingToken = identity.Lease.FencingToken + 1 };
        var second = await CreateDurableManager(store).AcquireIsolatedWorkspaceAsync(
            identity.Context,
            takeoverLease,
            _source,
            CancellationToken.None);

        Assert.Equal(first.WorkspaceId, second.WorkspaceId);
        Assert.Equal(first.Generation, second.Generation);
        Assert.Equal("artifact", await File.ReadAllTextAsync(Path.Combine(second.RootPath, "generated.bin")));
        Assert.Equal(takeoverLease.FencingToken, second.LastFencingToken);
    }

    [Fact]
    public async Task DurableAcquire_ExistingDirectoryWithoutMarker_FailsClosedAndMarksManualRecovery()
    {
        var identity = CreateExecutionIdentity();
        var target = Path.Combine(_workspaces, identity.Context.RunId.ToString("N"));
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "unknown.txt"), "do not delete");
        var store = new LocalWorkspaceCheckpointStore();

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            CreateDurableManager(store).AcquireIsolatedWorkspaceAsync(
                identity.Context,
                identity.Lease,
                _source,
                CancellationToken.None));

        Assert.True(Directory.Exists(target));
        Assert.Equal("do not delete", File.ReadAllText(Path.Combine(target, "unknown.txt")));
        var snapshot = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, snapshot.State);
    }

    [Fact]
    public async Task DurableAcquire_TamperedMarker_FailsClosedAndPreservesDirectory()
    {
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var manager = CreateDurableManager(store);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(identity.Context, identity.Lease, _source, CancellationToken.None);
        await File.AppendAllTextAsync(Path.Combine(handle.MarkerRoot!, MarkerFileName), " ");
        var takeoverLease = identity.Lease with { LeaseOwner = "worker-2", FencingToken = identity.Lease.FencingToken + 1 };

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            CreateDurableManager(store).AcquireIsolatedWorkspaceAsync(
                identity.Context,
                takeoverLease,
                _source,
                CancellationToken.None));

        Assert.True(Directory.Exists(handle.MarkerRoot));
        var snapshot = await store.AcquireAsync(takeoverLease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, snapshot.State);
    }

    [Fact]
    public async Task DurableAcquire_ActiveDirectoryMissing_FailsClosed()
    {
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var manager = CreateDurableManager(store);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(identity.Context, identity.Lease, _source, CancellationToken.None);
        Directory.Delete(handle.MarkerRoot!, recursive: true);
        var takeoverLease = identity.Lease with { LeaseOwner = "worker-2", FencingToken = identity.Lease.FencingToken + 1 };

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            CreateDurableManager(store).AcquireIsolatedWorkspaceAsync(
                identity.Context,
                takeoverLease,
                _source,
                CancellationToken.None));

        var snapshot = await store.AcquireAsync(takeoverLease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, snapshot.State);
    }

    [Fact]
    public async Task DurableDelete_StaleFenceIsRejectedAndDirectoryIsPreserved()
    {
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var manager = CreateDurableManager(store);
        var staleHandle = await manager.AcquireIsolatedWorkspaceAsync(identity.Context, identity.Lease, _source, CancellationToken.None);
        var currentLease = identity.Lease with { LeaseOwner = "worker-2", FencingToken = identity.Lease.FencingToken + 1 };
        await CreateDurableManager(store).AcquireIsolatedWorkspaceAsync(
            identity.Context,
            currentLease,
            _source,
            CancellationToken.None);

        await Assert.ThrowsAsync<WorkspaceCheckpointConcurrencyException>(() =>
            manager.DeleteWorkspaceAsync(staleHandle, identity.Lease, CancellationToken.None));

        Assert.True(Directory.Exists(staleHandle.MarkerRoot));
        Assert.True(File.Exists(Path.Combine(staleHandle.MarkerRoot!, MarkerFileName)));
    }

    [Fact]
    public async Task DurableDelete_MarkerMismatchFailsClosedWithoutDeleting()
    {
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var manager = CreateDurableManager(store);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(identity.Context, identity.Lease, _source, CancellationToken.None);
        var markerPath = Path.Combine(handle.MarkerRoot!, MarkerFileName);
        var marker = await File.ReadAllTextAsync(markerPath);
        marker = marker.Replace(handle.Generation!.Value.ToString("N"), Guid.NewGuid().ToString("N"), StringComparison.Ordinal);
        await File.WriteAllTextAsync(markerPath, marker);

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            manager.DeleteWorkspaceAsync(handle, identity.Lease, CancellationToken.None));

        Assert.True(Directory.Exists(handle.MarkerRoot));
        var snapshot = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, snapshot.State);
    }

    [Fact]
    public async Task DurableDelete_ValidMarker_CompletesCleanup()
    {
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var manager = CreateDurableManager(store);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(identity.Context, identity.Lease, _source, CancellationToken.None);

        await manager.DeleteWorkspaceAsync(handle, identity.Lease, CancellationToken.None);

        Assert.False(Directory.Exists(handle.MarkerRoot));
        var snapshot = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.Cleaned, snapshot.State);
    }

    [Fact]
    public async Task DurableDelete_DeletionPostconditionFailureRemainsPendingAndRetriesSafely()
    {
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var handle = await CreateDurableManager(store).AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);
        var deleteAttempts = 0;
        var failure = new IOException(WorkspaceTreeDeletion.DeletionPostconditionFailedMessage);
        var failingManager = CreateDurableManager(
            store,
            deleteWorkspaceTree: (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref deleteAttempts);
                return Task.FromException(failure);
            });

        var observed = await Assert.ThrowsAsync<IOException>(() =>
            failingManager.DeleteWorkspaceAsync(handle, identity.Lease, CancellationToken.None));

        Assert.Same(failure, observed);
        Assert.Equal(1, deleteAttempts);
        Assert.True(Directory.Exists(handle.MarkerRoot));
        var pending = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.CleanupPending, pending.State);
        Assert.Equal(WorkspaceCleanupMode.Delete, pending.CleanupIntent?.Mode);

        await CreateDurableManager(store).DeleteWorkspaceAsync(
            handle,
            identity.Lease,
            CancellationToken.None);

        Assert.False(Directory.Exists(handle.MarkerRoot));
        var cleaned = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.Cleaned, cleaned.State);
    }

    [Fact]
    public async Task DurableDelete_CancellationDuringTreeDeletionRemainsPendingAndRetriesSafely()
    {
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var handle = await CreateDurableManager(store).AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var cancellingManager = CreateDurableManager(
            store,
            deleteWorkspaceTree: (_, token) =>
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancellingManager.DeleteWorkspaceAsync(handle, identity.Lease, cancellation.Token));

        Assert.True(Directory.Exists(handle.MarkerRoot));
        var pending = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.CleanupPending, pending.State);
        Assert.Equal(WorkspaceCleanupMode.Delete, pending.CleanupIntent?.Mode);

        await CreateDurableManager(store).DeleteWorkspaceAsync(
            handle,
            identity.Lease,
            CancellationToken.None);

        Assert.False(Directory.Exists(handle.MarkerRoot));
        var cleaned = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.Cleaned, cleaned.State);
    }

    [Fact]
    public async Task DurableAcquire_CreatingWithoutDirectory_RebuildsSameGeneration()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "source");
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var definition = CreateRestrictedDefinition(identity, Guid.NewGuid(), Guid.NewGuid());
        await store.GetOrCreateAsync(identity.Lease, definition);

        var handle = await CreateDurableManager(store).AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);

        Assert.Equal(definition.WorkspaceId, handle.WorkspaceId);
        Assert.Equal(definition.Generation, handle.Generation);
        Assert.True(File.Exists(Path.Combine(handle.MarkerRoot!, MarkerFileName)));
    }

    [Fact]
    public async Task DurableAcquire_MarkerWrittenBeforeActivate_AttachesAndActivates()
    {
        var identity = CreateExecutionIdentity();
        var innerStore = new LocalWorkspaceCheckpointStore();
        var throwingStore = new ThrowOnceActivateStore(innerStore);
        var firstManager = CreateDurableManager(throwingStore);

        await Assert.ThrowsAsync<WorkspaceCheckpointConcurrencyException>(() =>
            firstManager.AcquireIsolatedWorkspaceAsync(
                identity.Context,
                identity.Lease,
                _source,
                CancellationToken.None));
        var target = Path.Combine(_workspaces, identity.Context.RunId.ToString("N"));
        Assert.True(File.Exists(Path.Combine(target, MarkerFileName)));
        Assert.Equal(WorkspaceCheckpointState.Creating,
            (await innerStore.AcquireAsync(identity.Lease, identity.Context.RunAttemptId)).State);

        var takeoverLease = identity.Lease with { LeaseOwner = "worker-2", FencingToken = identity.Lease.FencingToken + 1 };
        var attached = await CreateDurableManager(throwingStore).AcquireIsolatedWorkspaceAsync(
            identity.Context,
            takeoverLease,
            _source,
            CancellationToken.None);

        Assert.Equal(WorkspaceCheckpointState.Active,
            (await innerStore.AcquireAsync(takeoverLease, identity.Context.RunAttemptId)).State);
        Assert.Equal(target, attached.MarkerRoot, ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public async Task DurableGitWorktree_CreateAndAttach_UsesSameMarkerAndGeneration()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "git-source");
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var git = new FakeGitTool(_source);
        var manager = CreateDurableManager(store, git);

        var first = await manager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);
        var takeoverLease = identity.Lease with { LeaseOwner = "worker-2", FencingToken = identity.Lease.FencingToken + 1 };
        var second = await CreateDurableManager(store, git).AcquireIsolatedWorkspaceAsync(
            identity.Context,
            takeoverLease,
            _source,
            CancellationToken.None);

        Assert.Equal(WorkspaceIsolationKind.GitWorktree, first.Kind);
        Assert.Equal(first.WorkspaceId, second.WorkspaceId);
        Assert.Equal(first.Generation, second.Generation);
        Assert.Equal(1, git.CreateCount);
        Assert.Equal("git-source", await File.ReadAllTextAsync(Path.Combine(second.RootPath, "A.cs")));
        var marker = await File.ReadAllTextAsync(Path.Combine(first.MarkerRoot!, MarkerFileName));
        Assert.Contains("\"kind\":\"git-worktree\"", marker, StringComparison.Ordinal);
        Assert.DoesNotContain(Path.GetFullPath(_source), marker, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DurableGitArchive_RemovesWorktreePreservesBranchAndCompletesCheckpoint()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "git-source");
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var git = new FakeGitTool(_source);
        var manager = CreateDurableManager(store, git);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);

        await manager.ArchiveWorkspaceAsync(handle, identity.Lease, CancellationToken.None);

        Assert.False(Directory.Exists(handle.MarkerRoot));
        Assert.Equal(1, git.ArchiveCount);
        Assert.Equal(0, git.DeleteBranchCount);
        Assert.Equal(
            WorkspaceCheckpointState.Cleaned,
            (await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId)).State);
    }

    [Fact]
    public async Task DurableGitArchive_StaleFenceIsRejectedWithoutRemovingWorktree()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "git-source");
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var git = new FakeGitTool(_source);
        var manager = CreateDurableManager(store, git);
        var staleHandle = await manager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);
        var takeoverLease = identity.Lease with
        {
            LeaseOwner = "worker-2",
            FencingToken = identity.Lease.FencingToken + 1
        };
        await CreateDurableManager(store, git).AcquireIsolatedWorkspaceAsync(
            identity.Context,
            takeoverLease,
            _source,
            CancellationToken.None);

        await Assert.ThrowsAsync<WorkspaceCheckpointConcurrencyException>(() =>
            manager.ArchiveWorkspaceAsync(staleHandle, identity.Lease, CancellationToken.None));

        Assert.True(Directory.Exists(staleHandle.MarkerRoot));
        Assert.Equal(0, git.ArchiveCount);
        Assert.Equal(0, git.DeleteBranchCount);
    }

    [Fact]
    public async Task DurableGitArchive_InvalidMarkerFailsClosedAndPreservesBranchEvidence()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "git-source");
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var git = new FakeGitTool(_source);
        var manager = CreateDurableManager(store, git);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);
        var markerPath = Path.Combine(handle.MarkerRoot!, MarkerFileName);
        var marker = await File.ReadAllTextAsync(markerPath);
        await File.WriteAllTextAsync(
            markerPath,
            marker.Replace(handle.Generation!.Value.ToString("N"), Guid.NewGuid().ToString("N"), StringComparison.Ordinal));

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            manager.ArchiveWorkspaceAsync(handle, identity.Lease, CancellationToken.None));

        Assert.True(Directory.Exists(handle.MarkerRoot));
        Assert.Equal(0, git.ArchiveCount);
        Assert.Equal(0, git.DeleteBranchCount);
        Assert.Equal(
            WorkspaceCheckpointState.ManualRecovery,
            (await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId)).State);
    }
    [Fact]
    public async Task DurableAcquire_OversizedMarker_FailsClosedAndPreservesDirectory()
    {
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var manager = CreateDurableManager(store);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(identity.Context, identity.Lease, _source, CancellationToken.None);
        await File.WriteAllBytesAsync(Path.Combine(handle.MarkerRoot!, MarkerFileName), new byte[65 * 1024]);
        var takeoverLease = identity.Lease with { LeaseOwner = "worker-2", FencingToken = identity.Lease.FencingToken + 1 };

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            CreateDurableManager(store).AcquireIsolatedWorkspaceAsync(
                identity.Context,
                takeoverLease,
                _source,
                CancellationToken.None));

        Assert.True(Directory.Exists(handle.MarkerRoot));
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery,
            (await store.AcquireAsync(takeoverLease, identity.Context.RunAttemptId)).State);
    }

    [Fact]
    public async Task DurableGitCleanup_TransientSandboxFailureLeavesPendingAndRetriesSafely()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "git-source");
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var git = new FakeGitTool(_source);
        var sandbox = new ThrowOnceSandboxLifecycle();
        var manager = CreateDurableManager(store, git, sandbox);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);

        await Assert.ThrowsAsync<IOException>(() =>
            manager.DeleteWorkspaceAsync(handle, identity.Lease, CancellationToken.None));

        var pending = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.CleanupPending, pending.State);
        Assert.Equal(WorkspaceCleanupMode.Delete, pending.CleanupIntent?.Mode);
        Assert.True(Directory.Exists(handle.MarkerRoot));
        Assert.Equal(0, git.ArchiveCount);
        Assert.Equal(0, git.DeleteBranchCount);

        await manager.DeleteWorkspaceAsync(handle, identity.Lease, CancellationToken.None);

        var cleaned = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.Cleaned, cleaned.State);
        Assert.False(Directory.Exists(handle.MarkerRoot));
        Assert.Equal(1, git.ArchiveCount);
        Assert.Equal(1, git.DeleteBranchCount);
        Assert.Equal(2, sandbox.CleanupAttempts);
    }

    [Fact]
    public async Task DurableGitCreate_IndeterminateProcessOutcomeMarksManualRecoveryAndNeverRetries()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "source");
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var git = new FakeGitTool(_source) { ThrowIndeterminateOnCreate = true };
        var manager = CreateDurableManager(store, git);

        await Assert.ThrowsAsync<CommandProcessOutcomeIndeterminateException>(() =>
            manager.AcquireIsolatedWorkspaceAsync(
                identity.Context,
                identity.Lease,
                _source,
                CancellationToken.None));

        var manual = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, manual.State);
        Assert.Equal("git-worktree-creation-outcome-unverified", manual.ManualRecoveryReason);
        Assert.Equal(1, git.CreateCount);

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            manager.AcquireIsolatedWorkspaceAsync(
                identity.Context,
                identity.Lease,
                _source,
                CancellationToken.None));
        Assert.Equal(1, git.CreateCount);
    }

    [Fact]
    public async Task DurableGitCreate_CancelledAfterPhysicalCreateRecoversFromEvidenceWithoutRedispatch()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "source");
        var identity = CreateExecutionIdentity();
        var definition = CreateGitDefinition(identity);
        var store = new LocalWorkspaceCheckpointStore();
        using var cancellation = new CancellationTokenSource();
        var git = new FakeGitTool(_source) { AfterCreate = cancellation.Cancel };
        var manager = CreateDurableManager(store, git);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manager.AcquireIsolatedWorkspaceAsync(
                identity.Context,
                identity.Lease,
                _source,
                cancellation.Token));

        var dispatched = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.GitWorktreeCreateDispatched, dispatched.State);
        Assert.Null(dispatched.ManualRecoveryReason);
        Assert.Equal(1, git.CreateCount);
        Assert.False(File.Exists(Path.Combine(definition.CanonicalRoot, MarkerFileName)));
        Assert.Empty(Directory.EnumerateFiles(
            definition.CanonicalRoot,
            $"{MarkerFileName}.*.tmp",
            SearchOption.TopDirectoryOnly));

        var recovered = await manager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);

        Assert.Equal(1, git.CreateCount);
        Assert.True(File.Exists(Path.Combine(recovered.MarkerRoot!, MarkerFileName)));
        Assert.Equal(
            WorkspaceCheckpointState.Active,
            (await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId)).State);
    }

    [Fact]
    public async Task DurableGitCreate_DispatchedWithoutPhysicalEvidenceNeverRetries()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "source");
        var identity = CreateExecutionIdentity();
        var definition = CreateGitDefinition(identity);
        var store = new LocalWorkspaceCheckpointStore();
        await store.GetOrCreateAsync(identity.Lease, definition);
        await store.DispatchGitWorktreeCreationAsync(
            identity.Lease,
            definition.WorkspaceId,
            definition.Generation);
        var git = new FakeGitTool(_source);

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            CreateDurableManager(store, git).AcquireIsolatedWorkspaceAsync(
                identity.Context,
                identity.Lease,
                _source,
                CancellationToken.None));

        var manual = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, manual.State);
        Assert.Equal("git-worktree-creation-outcome-unverified", manual.ManualRecoveryReason);
        Assert.Equal(0, git.CreateCount);
    }

    [Fact]
    public async Task DurableGitCreate_DispatchedExactWorktreeIsRecoveredWithoutRedispatch()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "source");
        var identity = CreateExecutionIdentity();
        var definition = CreateGitDefinition(identity);
        var store = new LocalWorkspaceCheckpointStore();
        await store.GetOrCreateAsync(identity.Lease, definition);
        await store.DispatchGitWorktreeCreationAsync(
            identity.Lease,
            definition.WorkspaceId,
            definition.Generation);
        var git = new FakeGitTool(_source);
        git.SeedCreatedWorktree(definition.CanonicalRoot, definition.TemporaryBranch!);

        var handle = await CreateDurableManager(store, git).AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);

        Assert.Equal(0, git.CreateCount);
        Assert.True(File.Exists(Path.Combine(handle.MarkerRoot!, MarkerFileName)));
        Assert.Equal(
            WorkspaceCheckpointState.Active,
            (await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId)).State);
    }

    [Fact]
    public async Task DurableGitRemoval_IndeterminateProcessOutcomeMarksManualRecoveryAndNeverRetries()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "source");
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var git = new FakeGitTool(_source) { ThrowIndeterminateOnRemoval = true };
        var manager = CreateDurableManager(store, git);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);

        await Assert.ThrowsAsync<CommandProcessOutcomeIndeterminateException>(() =>
            manager.DeleteWorkspaceAsync(handle, identity.Lease, CancellationToken.None));

        var manual = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, manual.State);
        Assert.Equal("git-worktree-removal-outcome-unverified", manual.ManualRecoveryReason);
        Assert.Equal(1, git.ArchiveCount);
        Assert.Equal(0, git.DeleteBranchCount);

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            manager.DeleteWorkspaceAsync(handle, identity.Lease, CancellationToken.None));
        Assert.Equal(1, git.ArchiveCount);
        Assert.Equal(0, git.DeleteBranchCount);
    }

    [Fact]
    public async Task DurableGitRemoval_DispatchedAndMissingAdvancesWithoutRedispatch()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "source");
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var git = new FakeGitTool(_source);
        var manager = CreateDurableManager(store, git);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);
        var checkpoint = await store.BeginCleanupAsync(
            identity.Lease,
            handle.WorkspaceId!.Value,
            handle.Generation!.Value,
            new WorkspaceCleanupIntent
            {
                Mode = WorkspaceCleanupMode.PreserveGitBranch,
                GitBranchHeadObjectId = new string('a', 40)
            });
        await store.DispatchGitWorktreeRemovalAsync(
            identity.Lease,
            checkpoint.Definition.WorkspaceId,
            checkpoint.Definition.Generation);
        git.SimulateWorktreeRemoved(preserveBranch: true);

        await manager.ArchiveWorkspaceAsync(handle, identity.Lease, CancellationToken.None);

        Assert.Equal(0, git.ArchiveCount);
        Assert.Equal(
            WorkspaceCheckpointState.Cleaned,
            (await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId)).State);
    }

    [Fact]
    public async Task DurableGitBranchDeletion_IndeterminateProcessOutcomeMarksManualRecoveryAndNeverRetries()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "source");
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var git = new FakeGitTool(_source) { ThrowIndeterminateOnBranchDeletion = true };
        var manager = CreateDurableManager(store, git);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);

        await Assert.ThrowsAsync<CommandProcessOutcomeIndeterminateException>(() =>
            manager.DeleteWorkspaceAsync(handle, identity.Lease, CancellationToken.None));

        var manual = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, manual.State);
        Assert.Equal("git-branch-deletion-outcome-unverified", manual.ManualRecoveryReason);
        Assert.Equal(1, git.ArchiveCount);
        Assert.Equal(1, git.DeleteBranchCount);

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            manager.DeleteWorkspaceAsync(handle, identity.Lease, CancellationToken.None));
        Assert.Equal(1, git.ArchiveCount);
        Assert.Equal(1, git.DeleteBranchCount);
    }

    [Fact]
    public async Task DurableGitBranchDeletion_DispatchedAndMissingCompletesWithoutRedispatch()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "source");
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var git = new FakeGitTool(_source);
        var manager = CreateDurableManager(store, git);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);
        var checkpoint = await store.BeginCleanupAsync(
            identity.Lease,
            handle.WorkspaceId!.Value,
            handle.Generation!.Value,
            new WorkspaceCleanupIntent
            {
                Mode = WorkspaceCleanupMode.Delete,
                GitBranchHeadObjectId = new string('a', 40)
            });
        await store.DispatchGitWorktreeRemovalAsync(
            identity.Lease,
            checkpoint.Definition.WorkspaceId,
            checkpoint.Definition.Generation);
        git.SimulateWorktreeRemoved(preserveBranch: true);
        await store.ConfirmGitWorktreeRemovedAsync(
            identity.Lease,
            checkpoint.Definition.WorkspaceId,
            checkpoint.Definition.Generation);
        await store.DispatchGitBranchDeletionAsync(
            identity.Lease,
            checkpoint.Definition.WorkspaceId,
            checkpoint.Definition.Generation);
        git.SimulateBranchDeleted();

        await manager.DeleteWorkspaceAsync(handle, identity.Lease, CancellationToken.None);

        Assert.Equal(0, git.DeleteBranchCount);
        Assert.Equal(
            WorkspaceCheckpointState.Cleaned,
            (await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId)).State);
    }

    [Fact]
    public async Task DurableGitBranchDeletion_DispatchedButBranchStillExistsRequiresManualRecovery()
    {
        File.WriteAllText(Path.Combine(_source, "A.cs"), "source");
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var git = new FakeGitTool(_source);
        var manager = CreateDurableManager(store, git);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(
            identity.Context,
            identity.Lease,
            _source,
            CancellationToken.None);
        var checkpoint = await store.BeginCleanupAsync(
            identity.Lease,
            handle.WorkspaceId!.Value,
            handle.Generation!.Value,
            new WorkspaceCleanupIntent
            {
                Mode = WorkspaceCleanupMode.Delete,
                GitBranchHeadObjectId = new string('a', 40)
            });
        await store.DispatchGitWorktreeRemovalAsync(
            identity.Lease,
            checkpoint.Definition.WorkspaceId,
            checkpoint.Definition.Generation);
        git.SimulateWorktreeRemoved(preserveBranch: true);
        await store.ConfirmGitWorktreeRemovedAsync(
            identity.Lease,
            checkpoint.Definition.WorkspaceId,
            checkpoint.Definition.Generation);
        await store.DispatchGitBranchDeletionAsync(
            identity.Lease,
            checkpoint.Definition.WorkspaceId,
            checkpoint.Definition.Generation);

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            manager.DeleteWorkspaceAsync(handle, identity.Lease, CancellationToken.None));

        var manual = await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, manual.State);
        Assert.Equal("git-branch-deletion-outcome-unverified", manual.ManualRecoveryReason);
        Assert.Equal(0, git.DeleteBranchCount);
    }

    [Fact]
    public async Task DurableDelete_PreserveLeavesWorkspaceActive()
    {
        var identity = CreateExecutionIdentity();
        var store = new LocalWorkspaceCheckpointStore();
        var manager = CreateDurableManager(store);
        var handle = await manager.AcquireIsolatedWorkspaceAsync(identity.Context, identity.Lease, _source, CancellationToken.None);
        handle.Preserve = true;

        await manager.DeleteWorkspaceAsync(handle, identity.Lease, CancellationToken.None);

        Assert.True(Directory.Exists(handle.MarkerRoot));
        Assert.Equal(WorkspaceCheckpointState.Active,
            (await store.AcquireAsync(identity.Lease, identity.Context.RunAttemptId)).State);
    }

    [Fact]
    public async Task LegacyDelete_UsesVerifiedWorkspaceTreeDeletion()
    {
        await File.WriteAllTextAsync(Path.Combine(_source, "keep.txt"), "payload");
        var deletionCalls = 0;
        var manager = new WorkspaceManager(
            new AgentOptions
            {
                WorkspaceRoot = _workspaces,
                MaxWorkspaceFiles = 100,
                MaxWorkspaceTreeEntries = 250,
                MaxWorkspaceBytes = 1_000_000,
                MaxWorkspaceFileBytes = 1_000_000
            },
            git: null,
            sandboxLifecycle: null,
            DisabledWorkspaceCheckpointStore.Instance,
            leaseAccessor: null,
            async (path, token) =>
            {
                Interlocked.Increment(ref deletionCalls);
                await WorkspaceTreeDeletion.DeleteAsync(path, token);
            });
        var handle = await manager.CreateIsolatedWorkspaceAsync(
            Guid.NewGuid(),
            _source,
            CancellationToken.None);

        await manager.DeleteWorkspaceAsync(handle, CancellationToken.None);

        Assert.Equal(1, deletionCalls);
        Assert.False(Directory.Exists(handle.MarkerRoot));
        Assert.False(File.Exists(handle.MarkerRoot));
    }

    [Fact]
    public async Task LegacyDelete_RefusesWorkspaceOutsideConfiguredRoot()
    {
        File.WriteAllText(Path.Combine(_source, "keep.txt"), "keep");
        var manager = new WorkspaceManager(new AgentOptions { WorkspaceRoot = _workspaces });
        var forged = new WorkspaceHandle(_source, _source, true);

        await Assert.ThrowsAsync<WorkspaceIntegrityException>(() =>
            manager.DeleteWorkspaceAsync(forged, CancellationToken.None));

        Assert.Equal("keep", File.ReadAllText(Path.Combine(_source, "keep.txt")));
    }
    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
        }
        try { Directory.Delete(_root, true); } catch (UnauthorizedAccessException) { }
    }

    private WorkspaceManager CreateDurableManager(
        IWorkspaceCheckpointStore store,
        IGitTool? git = null,
        IExecutionSandboxLifecycle? sandboxLifecycle = null,
        Func<string, CancellationToken, Task>? deleteWorkspaceTree = null) => new(
        new AgentOptions
        {
            WorkspaceRoot = _workspaces,
            MaxWorkspaceFiles = 100,
            MaxWorkspaceTreeEntries = 250,
            MaxWorkspaceBytes = 1_000_000,
            MaxWorkspaceFileBytes = 1_000_000
        },
        git,
        sandboxLifecycle,
        store,
        leaseAccessor: null,
        deleteWorkspaceTree ?? WorkspaceTreeDeletion.DeleteAsync);

    private static MeterListener ListenForRestrictedWorkspaceMaterialization(
        ConcurrentQueue<LongMeasurement> longs,
        ConcurrentQueue<DoubleMeasurement> doubles)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Name.StartsWith(
                    "coding_agent.restricted_workspace.materialization.",
                    StringComparison.Ordinal))
                {
                    current.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            longs.Enqueue(new LongMeasurement(instrument.Name, value, CopyTags(tags))));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            doubles.Enqueue(new DoubleMeasurement(instrument.Name, value, CopyTags(tags))));
        listener.Start();
        return listener;
    }

    private static Dictionary<string, object?> CopyTags(
        ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var tag in tags)
            copy.Add(tag.Key, tag.Value);
        return copy;
    }

    private static void AssertSingleLongMeasurement(
        ConcurrentQueue<LongMeasurement> measurements,
        string instrument,
        long value,
        string mode,
        string outcome,
        string reason)
    {
        var measurement = Assert.Single(
            measurements,
            current => current.Instrument == instrument);
        Assert.Equal(value, measurement.Value);
        AssertStableWorkspaceMetricTags(measurement.Tags, mode, outcome, reason);
    }

    private static void AssertStableWorkspaceMetricTags(
        IReadOnlyDictionary<string, object?> tags,
        string mode,
        string outcome,
        string reason)
    {
        Assert.Equal(3, tags.Count);
        Assert.Equal(mode, tags["mode"]);
        Assert.Equal(outcome, tags["outcome"]);
        Assert.Equal(reason, tags["reason"]);
        Assert.DoesNotContain(tags.Keys, key =>
            key.Contains("path", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("source", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("run", StringComparison.OrdinalIgnoreCase));
    }

    private sealed record LongMeasurement(
        string Instrument,
        long Value,
        IReadOnlyDictionary<string, object?> Tags);

    private sealed record DoubleMeasurement(
        string Instrument,
        double Value,
        IReadOnlyDictionary<string, object?> Tags);

    private static ExecutionIdentity CreateExecutionIdentity(long fencingToken = 7)
    {
        var jobId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var runAttemptId = Guid.NewGuid();
        const int attemptNo = 1;
        return new ExecutionIdentity(
            new AgentRunExecutionContext(runId, runAttemptId, attemptNo),
            new AgentJournalExecutionLease(
                jobId,
                runId,
                runAttemptId,
                attemptNo,
                "worker-1",
                fencingToken,
                "unit-worker/v1",
                "unit-orchestrator/v1",
                8));
    }

    private WorkspaceCheckpointDefinition CreateRestrictedDefinition(
        ExecutionIdentity identity,
        Guid workspaceId,
        Guid generation)
    {
        var source = Path.GetFullPath(_source);
        var target = Path.GetFullPath(Path.Combine(_workspaces, identity.Context.RunId.ToString("N")));
        return new WorkspaceCheckpointDefinition
        {
            JobId = identity.Lease.JobId,
            RunId = identity.Context.RunId,
            RunAttemptId = identity.Context.RunAttemptId,
            AttemptNo = identity.Context.AttemptNo,
            WorkspaceId = workspaceId,
            Generation = generation,
            CanonicalRoot = target,
            CanonicalSourcePath = source,
            SourceIdentity = CreatePathIdentity(source),
            Kind = WorkspaceIsolationKind.RestrictedCopy,
            ProjectRelativePath = "."
        };
    }

    private WorkspaceCheckpointDefinition CreateGitDefinition(ExecutionIdentity identity)
    {
        var source = Path.GetFullPath(_source);
        var target = Path.GetFullPath(Path.Combine(_workspaces, identity.Context.RunId.ToString("N")));
        return new WorkspaceCheckpointDefinition
        {
            JobId = identity.Lease.JobId,
            RunId = identity.Context.RunId,
            RunAttemptId = identity.Context.RunAttemptId,
            AttemptNo = identity.Context.AttemptNo,
            WorkspaceId = Guid.NewGuid(),
            Generation = Guid.NewGuid(),
            CanonicalRoot = target,
            CanonicalSourcePath = source,
            SourceIdentity = CreatePathIdentity(source),
            Kind = WorkspaceIsolationKind.GitWorktree,
            ProjectRelativePath = ".",
            RepositoryRoot = source,
            RepositoryIdentity = CreatePathIdentity(source),
            WorktreeRoot = target,
            TemporaryBranch = $"coding-agent/{identity.Context.RunId:N}",
            BaseHeadSha = new string('a', 40),
            SourceBranch = "main",
            SourceStatus = string.Empty
        };
    }

    private static string CreatePathIdentity(string path)
    {
        var canonical = Path.GetFullPath(path);
        var root = Path.GetPathRoot(canonical);
        if (root is null || !string.Equals(canonical, root,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            canonical = Path.TrimEndingDirectorySeparator(canonical);
        if (OperatingSystem.IsWindows()) canonical = canonical.ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private sealed record ExecutionIdentity(AgentRunExecutionContext Context, AgentJournalExecutionLease Lease);

    private sealed class ThrowOnceSandboxLifecycle : IExecutionSandboxLifecycle
    {
        private int _remainingFailures = 1;
        public int CleanupAttempts { get; private set; }

        public Task CleanupWorkspaceAsync(string workspacePath, CancellationToken cancellationToken)
        {
            CleanupAttempts++;
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Exchange(ref _remainingFailures, 0) == 1)
                throw new IOException("Simulated transient Docker cleanup failure.");
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowOnceActivateStore(IWorkspaceCheckpointStore inner) : IWorkspaceCheckpointStore
    {
        private int _remainingFailures = 1;
        public bool IsDurabilityEnabled => true;

        public Task<WorkspaceCheckpointSnapshot> GetOrCreateAsync(AgentJournalExecutionLease lease, WorkspaceCheckpointDefinition definition, CancellationToken cancellationToken = default) =>
            inner.GetOrCreateAsync(lease, definition, cancellationToken);

        public Task<WorkspaceCheckpointSnapshot> AcquireAsync(AgentJournalExecutionLease lease, Guid runAttemptId, CancellationToken cancellationToken = default) =>
            inner.AcquireAsync(lease, runAttemptId, cancellationToken);

        public Task<WorkspaceCheckpointSnapshot?> TryAcquireAsync(AgentJournalExecutionLease lease, Guid runAttemptId, CancellationToken cancellationToken = default) =>
            inner.TryAcquireAsync(lease, runAttemptId, cancellationToken);

        public Task<WorkspaceCheckpointSnapshot> DispatchGitWorktreeCreationAsync(
            AgentJournalExecutionLease lease,
            Guid workspaceId,
            Guid generation,
            CancellationToken cancellationToken = default) =>
            inner.DispatchGitWorktreeCreationAsync(lease, workspaceId, generation, cancellationToken);

        public Task<WorkspaceCheckpointSnapshot> ActivateAsync(AgentJournalExecutionLease lease, Guid workspaceId, Guid generation, string markerHash, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _remainingFailures, 0) == 1)
                throw new WorkspaceCheckpointConcurrencyException("Simulated crash before activation commit.");
            return inner.ActivateAsync(lease, workspaceId, generation, markerHash, cancellationToken);
        }

        public Task<WorkspaceCheckpointSnapshot> BeginCleanupAsync(
            AgentJournalExecutionLease lease,
            Guid workspaceId,
            Guid generation,
            WorkspaceCleanupIntent intent,
            CancellationToken cancellationToken = default) =>
            inner.BeginCleanupAsync(lease, workspaceId, generation, intent, cancellationToken);

        public Task<WorkspaceCheckpointSnapshot> DispatchGitWorktreeRemovalAsync(
            AgentJournalExecutionLease lease,
            Guid workspaceId,
            Guid generation,
            CancellationToken cancellationToken = default) =>
            inner.DispatchGitWorktreeRemovalAsync(lease, workspaceId, generation, cancellationToken);

        public Task<WorkspaceCheckpointSnapshot> ConfirmGitWorktreeRemovedAsync(
            AgentJournalExecutionLease lease,
            Guid workspaceId,
            Guid generation,
            CancellationToken cancellationToken = default) =>
            inner.ConfirmGitWorktreeRemovedAsync(lease, workspaceId, generation, cancellationToken);

        public Task<WorkspaceCheckpointSnapshot> DispatchGitBranchDeletionAsync(
            AgentJournalExecutionLease lease,
            Guid workspaceId,
            Guid generation,
            CancellationToken cancellationToken = default) =>
            inner.DispatchGitBranchDeletionAsync(lease, workspaceId, generation, cancellationToken);

        public Task<WorkspaceCheckpointSnapshot> CompleteCleanupAsync(AgentJournalExecutionLease lease, Guid workspaceId, Guid generation, CancellationToken cancellationToken = default) =>
            inner.CompleteCleanupAsync(lease, workspaceId, generation, cancellationToken);

        public Task<WorkspaceCheckpointSnapshot> MarkManualRecoveryAsync(AgentJournalExecutionLease lease, Guid workspaceId, Guid generation, string reasonCode, CancellationToken cancellationToken = default) =>
            inner.MarkManualRecoveryAsync(lease, workspaceId, generation, reasonCode, cancellationToken);
    }

    private sealed class FakeGitTool(string repositoryRoot) : IGitTool
    {
        private string? _worktreePath;
        private string? _branchReference;
        private bool _worktreeRegistered;
        private bool _branchExists;
        private static readonly string HeadObjectId = new('a', 40);

        public int CreateCount { get; private set; }
        public int ArchiveCount { get; private set; }
        public int DeleteBranchCount { get; private set; }
        public bool ThrowIndeterminateOnCreate { get; init; }
        public bool ThrowIndeterminateOnRemoval { get; init; }
        public bool ThrowIndeterminateOnBranchDeletion { get; init; }
        public Action? AfterCreate { get; init; }

        public void SeedCreatedWorktree(string worktreePath, string branchName)
        {
            _worktreePath = Path.GetFullPath(worktreePath);
            _branchReference = $"refs/heads/{branchName}";
            _worktreeRegistered = true;
            _branchExists = true;
            Directory.CreateDirectory(worktreePath);
            File.Copy(Path.Combine(repositoryRoot, "A.cs"), Path.Combine(worktreePath, "A.cs"));
        }

        public void SimulateWorktreeRemoved(bool preserveBranch)
        {
            _worktreeRegistered = false;
            if (!preserveBranch) _branchExists = false;
            if (_worktreePath is not null && Directory.Exists(_worktreePath))
                Directory.Delete(_worktreePath, recursive: true);
        }

        public void SimulateBranchDeleted() => _branchExists = false;

        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<string?> GetRepositoryRootAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(_worktreePath is not null && PathEquals(projectPath, _worktreePath)
                ? _worktreePath
                : repositoryRoot);
        public Task<CommandResult> ValidateRepositorySafetyAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(Success());
        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(HeadObjectId);
        public Task<string?> GetCurrentReferenceAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(_worktreePath is not null && PathEquals(projectPath, _worktreePath)
                ? _branchReference
                : "refs/heads/main");
        public Task<string?> GetCurrentBranchAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult<string?>("main");
        public Task<string?> GetReferenceObjectIdAsync(
            string root,
            string referenceName,
            CancellationToken cancellationToken) =>
            Task.FromResult<string?>(_branchExists && string.Equals(referenceName, _branchReference, StringComparison.Ordinal)
                ? HeadObjectId
                : null);
        public Task<CommandResult> StatusAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(Success());

        public Task<CommandResult> CreateWorktreeAsync(string root, string worktreePath, string branchName, CancellationToken cancellationToken)
        {
            CreateCount++;
            if (ThrowIndeterminateOnCreate)
                throw new CommandProcessOutcomeIndeterminateException("Simulated indeterminate Git worktree creation.");
            _worktreePath = Path.GetFullPath(worktreePath);
            _branchReference = $"refs/heads/{branchName}";
            _worktreeRegistered = true;
            _branchExists = true;
            Directory.CreateDirectory(worktreePath);
            File.Copy(Path.Combine(repositoryRoot, "A.cs"), Path.Combine(worktreePath, "A.cs"));
            AfterCreate?.Invoke();
            return Task.FromResult(Success());
        }

        public Task<CommandResult> RemoveWorktreeAsync(string root, string worktreePath, string branchName, CancellationToken cancellationToken)
        {
            DeleteBranchCount++;
            _worktreeRegistered = false;
            _branchExists = false;
            if (Directory.Exists(worktreePath)) Directory.Delete(worktreePath, recursive: true);
            return Task.FromResult(Success());
        }

        public Task<CommandResult> RemoveWorktreePreserveBranchAsync(
            string root,
            string worktreePath,
            string branchName,
            CancellationToken cancellationToken)
        {
            ArchiveCount++;
            if (ThrowIndeterminateOnRemoval)
                throw new CommandProcessOutcomeIndeterminateException("Simulated indeterminate Git worktree removal.");
            _worktreeRegistered = false;
            if (Directory.Exists(worktreePath)) Directory.Delete(worktreePath, recursive: true);
            return Task.FromResult(Success());
        }

        public Task<GitWorktreeRegistration?> GetWorktreeRegistrationAsync(
            string root,
            string worktreePath,
            CancellationToken cancellationToken) =>
            Task.FromResult<GitWorktreeRegistration?>(
                _worktreeRegistered && _worktreePath is not null && PathEquals(worktreePath, _worktreePath)
                    ? new GitWorktreeRegistration
                    {
                        WorktreePath = _worktreePath,
                        HeadObjectId = HeadObjectId,
                        BranchReference = _branchReference,
                        IsBare = false,
                        IsDetached = false,
                        IsLocked = false,
                        IsPrunable = false
                    }
                    : null);

        public Task<GitWorktreeInspectionResult> InspectWorktreeRegistrationAsync(
            string root,
            string worktreePath,
            CancellationToken cancellationToken) =>
            Task.FromResult(_worktreeRegistered && _worktreePath is not null && PathEquals(worktreePath, _worktreePath)
                ? new GitWorktreeInspectionResult
                {
                    Status = GitInspectionStatus.Found,
                    Registration = new GitWorktreeRegistration
                    {
                        WorktreePath = _worktreePath,
                        HeadObjectId = HeadObjectId,
                        BranchReference = _branchReference,
                        IsBare = false,
                        IsDetached = false,
                        IsLocked = false,
                        IsPrunable = false
                    }
                }
                : new GitWorktreeInspectionResult { Status = GitInspectionStatus.Missing });

        public Task<GitReferenceInspectionResult> InspectReferenceAsync(
            string root,
            string referenceName,
            CancellationToken cancellationToken) =>
            Task.FromResult(_branchExists && string.Equals(referenceName, _branchReference, StringComparison.Ordinal)
                ? new GitReferenceInspectionResult
                {
                    Status = GitInspectionStatus.Found,
                    ReferenceName = referenceName,
                    ObjectId = HeadObjectId
                }
                : new GitReferenceInspectionResult
                {
                    Status = GitInspectionStatus.Missing,
                    ReferenceName = referenceName
                });

        public Task<GitReferenceUpdateResult> DeleteReferenceIfMatchesAsync(
            string root,
            string referenceName,
            string expectedObjectId,
            CancellationToken cancellationToken)
        {
            if (ThrowIndeterminateOnBranchDeletion)
            {
                DeleteBranchCount++;
                _branchExists = false;
                throw new CommandProcessOutcomeIndeterminateException("Simulated indeterminate Git branch deletion.");
            }
            if (!_branchExists)
            {
                return Task.FromResult(new GitReferenceUpdateResult
                {
                    Status = GitReferenceUpdateStatus.AlreadyUpdated,
                    ReferenceName = referenceName
                });
            }
            if (!string.Equals(referenceName, _branchReference, StringComparison.Ordinal) ||
                !string.Equals(expectedObjectId, HeadObjectId, StringComparison.Ordinal))
            {
                return Task.FromResult(new GitReferenceUpdateResult
                {
                    Status = GitReferenceUpdateStatus.Conflict,
                    ReferenceName = referenceName,
                    ObservedObjectId = HeadObjectId
                });
            }

            DeleteBranchCount++;
            _branchExists = false;
            return Task.FromResult(new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Updated,
                ReferenceName = referenceName
            });
        }

        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(Success());
        public Task<CommandResult> CommitAsync(string projectPath, string message, IReadOnlyCollection<string> relativePaths, CancellationToken cancellationToken) => Task.FromResult(Success());

        private static bool PathEquals(string left, string right) =>
            string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        private static CommandResult Success() => new()
        {
            Status = CommandExecutionStatus.Succeeded,
            ExitCode = 0
        };
    }
}


using System.Collections;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.Integration;
using CodingAgent.Infrastructure.Memory;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;
using CodingAgent.Infrastructure.Workspaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    private static readonly string[] ValidationCancellationModes = ["isolated", "repair", "source", "durable-source"];
    private static readonly string[] ValidationCancellationCommands = ["restore", "build", "test", "quality"];
    private static readonly string[] ValidationCancellationStages =
    [
        "restore.dispatch", "restore.return", "validation.restore.completed",
        "build.dispatch", "build.return", "validation.build.completed",
        "test.dispatch", "test.return", "validation.test.completed",
        "quality.dispatch", "quality.return", "validation.gate-a.completed", "validation.gate-b.completed"
    ];

    public static IEnumerable<object[]> ValidationCancellationBoundaryCases()
    {
        foreach (var mode in ValidationCancellationModes)
        foreach (var stage in ValidationCancellationStages.Where(stage => !stage.EndsWith(".dispatch", StringComparison.Ordinal)))
            yield return [mode, stage];
    }

    [Theory]
    [MemberData(nameof(ValidationCancellationBoundaryCases))]
    public async Task ValidationCancellation_ReturnAndPublicationFenceLaterCommandsAndRepair(string mode, string boundary)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateValidationCancellationHarness(mode, cancellation, boundary);
        var result = await RunValidationCancellationAsync(h);
        var position = Array.IndexOf(ValidationCancellationStages, boundary);
        Assert.Equal(ValidationCancellationStages.Take(position + 1).Append("run.cancelled"), h.Trace);
        await AssertValidationCancellationStoppedAsync(h, result);
    }

    public static IEnumerable<object[]> ValidationCancellationPayloadCases()
    {
        foreach (var mode in new[] { "isolated", "repair" })
        foreach (var command in ValidationCancellationCommands)
        foreach (var payload in new[] { "null", "throw", "failed" })
        foreach (var cancel in new[] { false, true })
            yield return [mode, command, payload, cancel];
    }

    [Theory]
    [MemberData(nameof(ValidationCancellationPayloadCases))]
    public async Task ValidationCancellation_LatePayloadIsNotFailureOrValidationAdoption(string mode, string command, string payload, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateValidationCancellationHarness(mode, cancellation, cancel ? command + ".return" : null);
        h.Command = command; h.Payload = payload;
        var result = await RunValidationCancellationAsync(h);
        if (cancel)
        {
            Assert.Equal(ValidationCancellationStages.Take(Array.IndexOf(ValidationCancellationStages, command + ".return") + 1).Append("run.cancelled"), h.Trace);
            await AssertValidationCancellationStoppedAsync(h, result);
        }
        else
        {
            Assert.Equal(payload == "failed" ? AgentRunStatus.MaxIterationsExceeded : AgentRunStatus.Failed, result.Status);
            Assert.DoesNotContain("run.cancelled", h.Trace);
            Assert.Equal(Array.IndexOf(ValidationCancellationCommands, command) + 1, h.TargetOperations.Count);
            Assert.False(result.Validation.IsSuccessful);
            Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
            Assert.Equal(mode == "repair" ? 1 : 0, result.BuildFixIterations);
            Assert.Equal(1, h.CleanupCalls);
            Assert.True(h.Locks.Lease?.DisposeCalled);
            AssertValidationCancellationProducerOwnership(h);
        }
    }

    public static IEnumerable<object[]> ValidationCancellationAsyncCases()
    {
        foreach (var mode in ValidationCancellationModes)
        foreach (var command in ValidationCancellationCommands)
        foreach (var payload in new[] { "success", "failed", "null", "throw" })
            yield return [mode, command, payload];
    }

    [Theory]
    [MemberData(nameof(ValidationCancellationAsyncCases))]
    public async Task ValidationCancellation_ActuallyLateToolIsDrainedBeforeCancellationSettles(string mode, string command, string payload)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateValidationCancellationHarness(mode, cancellation, null);
        h.Command = command; h.Payload = payload; h.Delay = true;
        var run = RunValidationCancellationAsync(h);
        var prefix = 0; var pendingBefore = false; var pendingAfter = false;
        try
        {
            await h.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            pendingBefore = !run.IsCompleted; prefix = h.Trace.Count;
            h.Cancel(); pendingAfter = !run.IsCompleted;
        }
        finally { h.Release.TrySetResult(); }
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(pendingBefore); Assert.True(pendingAfter);
        Assert.Equal(new[] { command + ".return", "run.cancelled" }, h.Trace.Skip(prefix));
        await AssertValidationCancellationStoppedAsync(h, result);
    }

    public static IEnumerable<object[]> ValidationCancellationCriticalCases()
    {
        foreach (var mode in new[] { "isolated", "repair" })
        foreach (var command in ValidationCancellationCommands)
        foreach (var kind in new[] { "integrity", "deadline", "artifact", "journal", "indeterminate", "budget", "prompt" })
        foreach (var cancel in new[] { false, true })
            yield return [mode, command, kind, cancel];
    }

    [Theory]
    [MemberData(nameof(ValidationCancellationCriticalCases))]
    public async Task ValidationCancellation_ExplicitCriticalExceptionPrecedenceIsPreserved(string mode, string command, string kind, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateValidationCancellationHarness(mode, cancellation, cancel ? command + ".return" : null);
        h.Command = command;
        var sentinel = kind switch
        {
            "integrity" => (Exception)new DurableOperationIntegrityException("Validation integrity sentinel"),
            "deadline" => new DurableOperationDeadlineExceededException("Validation deadline sentinel"),
            "artifact" => new OrchestrationArtifactIntegrityException("Validation artifact sentinel"),
            "journal" => new SourceIntegrationJournalException("Validation journal sentinel"),
            "indeterminate" => new CommandProcessOutcomeIndeterminateException("Validation process sentinel"),
            "budget" => new AgentBudgetExceededException(Guid.NewGuid(), 1),
            _ => new AgentPromptMemoryAdmissionRejectedException(AgentPromptMemoryAdmissionFailure.QueueFull, 2, 1)
        };
        h.Exception = sentinel;
        var run = RunValidationCancellationAsync(h);
        if (kind == "integrity") Assert.Same(sentinel, await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => run));
        else if (kind == "indeterminate") Assert.Same(sentinel, await Assert.ThrowsAsync<CommandProcessOutcomeIndeterminateException>(() => run));
        else if (kind == "prompt") Assert.Same(sentinel, await Assert.ThrowsAsync<AgentPromptMemoryAdmissionRejectedException>(() => run));
        else
        {
            var result = await run;
            Assert.Equal(kind == "deadline" ? AgentRunStatus.TimedOut : kind == "budget" ? AgentRunStatus.MaxIterationsExceeded : AgentRunStatus.Failed, result.Status);
            Assert.Contains(sentinel.Message, result.FailureReason, StringComparison.Ordinal);
        }
        Assert.Equal(Array.IndexOf(ValidationCancellationCommands, command) + 1, h.TargetOperations.Count);
        Assert.DoesNotContain("run.cancelled", h.Trace);
        Assert.Equal(1, h.CleanupCalls);
        Assert.Equal(kind is "integrity" or "indeterminate", h.PreservedAtCleanup);
        Assert.False(h.CleanupTokenCanBeCanceled);
        Assert.True(h.Locks.Lease?.DisposeCalled);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        AssertValidationCancellationProducerOwnership(h);
    }

    public static IEnumerable<object[]> ValidationCancellationControlCases()
    {
        foreach (var mode in ValidationCancellationModes)
        foreach (var failure in new[] { "none", "restore", "build", "test", "quality" })
            yield return [mode, failure];
    }

    [Theory]
    [MemberData(nameof(ValidationCancellationControlCases))]
    public async Task ValidationCancellation_ActiveSuccessFailureAndSourceRollbackRemainReal(string mode, string failure)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateValidationCancellationHarness(mode, cancellation, null);
        h.Command = failure; h.Payload = failure == "none" ? "success" : "failed";
        var result = await RunValidationCancellationAsync(h);
        var success = failure == "none";
        Assert.False(cancellation.IsCancellationRequested);
        Assert.Equal(success ? AgentRunStatus.Succeeded : h.IsSourceMode ? AgentRunStatus.Failed : AgentRunStatus.MaxIterationsExceeded, result.Status);
        // Journaled failure does not return a new summary; the prior isolated summary stays visible.
        if (mode != "durable-source" || success) Assert.Equal(success, result.Validation.IsSuccessful);
        Assert.Equal(mode == "repair" ? 1 : 0, result.BuildFixIterations);
        Assert.Equal(success ? $"public sealed class Sample {{ public int Value => {h.DeveloperCalls}; }}" : "public class Sample {}",
            await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.Equal(success ? 4 : Array.IndexOf(ValidationCancellationCommands, failure) + 1, h.TargetOperations.Count);
        Assert.All(h.TargetOperations, operation => Assert.Equal(h.TargetNode, operation.NodeKey));
        Assert.Equal(success && mode == "durable-source", result.DurableSourceIntegrationTerminal);
        if (mode == "durable-source") Assert.Contains(success ? SourceIntegrationState.Completed : SourceIntegrationState.RolledBack, h.Journal.TargetStates);
        Assert.Equal(1, h.CleanupCalls); Assert.True(h.Locks.Lease?.DisposeCalled);
        AssertValidationCancellationProducerOwnership(h);
    }

    [Theory]
    [InlineData("isolated", "patch.applied.to.workspace", false, true)]
    [InlineData("isolated", "validation.started", false, true)]
    [InlineData("repair", "repair.index.return", false, true)]
    [InlineData("repair", "repair.index.return", true, true)]
    [InlineData("repair", "repair.index.return", true, false)]
    [InlineData("repair", "validation.repair.started", false, true)]
    public async Task ValidationCancellation_AdmissionDoesNotConsumeIndexOrStartCommands(string mode, string boundary, bool invalidIndex, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateValidationCancellationHarness(mode, cancellation, cancel ? boundary : null);
        h.AdmissionBoundary = boundary; h.InvalidRepairIndex = invalidIndex;
        var result = await RunValidationCancellationAsync(h);
        Assert.Equal(new[] { boundary, cancel ? "run.cancelled" : "run.failed" }, h.Trace);
        Assert.Empty(h.TargetOperations);
        if (cancel) await AssertValidationCancellationStoppedAsync(h, result);
        else
        {
            Assert.Equal(AgentRunStatus.Failed, result.Status);
            Assert.Equal(1, result.BuildFixIterations);
            Assert.Equal(1, h.DeveloperCalls);
            Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        }
    }

    [Theory]
    [InlineData("isolated")]
    [InlineData("repair")]
    [InlineData("source")]
    [InlineData("durable-source")]
    public async Task ValidationCancellation_QualityEnumerationStopsPullingAndDisposesOnCancellation(string mode)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateValidationCancellationHarness(mode, cancellation, "quality.enumeration");
        h.CancelEnumeration = true;
        var result = await RunValidationCancellationAsync(h);
        Assert.Equal(ValidationCancellationStages.Take(11).Concat(new[] { "quality.enumeration", "run.cancelled" }), h.Trace);
        Assert.Equal(1, h.Quality!.MoveNextCalls);
        Assert.True(h.Quality.Disposed);
        await AssertValidationCancellationStoppedAsync(h, result);
    }

    private ValidationCancellationHarness CreateValidationCancellationHarness(string mode, CancellationTokenSource cancellation, string? boundary)
    {
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "workspaces"), MaxReviewIterations = 2,
            MaxBuildFixIterations = mode == "repair" ? 1 : 0, MaxParallelism = 1, DeveloperCandidateCount = 1, MaxDeveloperCandidateCount = 4 };
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root], AllowedExecutables = ["dotnet", "git"] });
        return new ValidationCancellationHarness(mode, cancellation, boundary, _project, options, validator);
    }

    private async Task<AgentRunResult> RunValidationCancellationAsync(ValidationCancellationHarness h)
    {
        var git = new FakeGitTool();
        var fingerprint = new SourceIntegrationFingerprintProvider(h.Validator, h.Options);
        var integration = new SourceIntegrationCoordinator(h.Journal, fingerprint, h, git, NullLogger<SourceIntegrationCoordinator>.Instance);
        var sut = new AgentOrchestrator(new FakePlanner(), h, new FakePatchJudge(), new FakeReviewer(0), h, new InMemoryProjectMemory(),
            h.Memory, h.Validator, h, h.Locks, h, h, git, integration, fingerprint, h.Leases, new AgentExecutionBudget(), h.Options,
            NullLogger<AgentOrchestrator>.Instance);
        var request = new AgentRunRequest { Task = "Make Sample sealed", ProjectPath = _project };
        if (h.Mode != "durable-source") return await sut.RunAsync(request, h, h.Cancellation.Token);
        var context = CreateDurableContext();
        using var leaseScope = h.Leases.Push(CreateLease(context));
        return await sut.RunAsync(request, context, h, h.Cancellation.Token);
    }

    private async Task AssertValidationCancellationStoppedAsync(ValidationCancellationHarness h, AgentRunResult result)
    {
        Assert.Equal(AgentRunStatus.Cancelled, result.Status);
        Assert.Equal(h.OperationsAtCancel, h.Operations.Count);
        Assert.Equal(h.DevelopersAtCancel, h.DeveloperCalls);
        Assert.Equal(h.IndexesAtCancel, h.IndexCalls);
        Assert.Equal(h.WorkspaceAppliesAtCancel, h.WorkspaceApplyCalls);
        Assert.Equal(h.SourceAppliesAtCancel, h.SourceForwardApplyCalls);
        Assert.Equal(h.WorkspaceAtCancel, h.WorkspaceAtCleanup);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.Equal(h.IsSourceMode ? 1 : 0, h.RecoveryWrites);
        Assert.Equal(h.Mode == "repair" ? 1 : 0, result.BuildFixIterations);
        Assert.False(result.DurableSourceIntegrationTerminal);
        if (h.Mode == "durable-source")
        {
            Assert.Contains(SourceIntegrationState.RolledBack, h.Journal.TargetStates);
            Assert.DoesNotContain(SourceIntegrationState.Validated, h.Journal.TargetStates);
            Assert.DoesNotContain(SourceIntegrationState.Completed, h.Journal.TargetStates);
        }
        var adopted = new[] { result.Validation.Restore, result.Validation.Build, result.Validation.Test }.Concat(result.Validation.QualityGates.Values);
        Assert.DoesNotContain(adopted, command => h.Produced.Any(p => p.Target && ReferenceEquals(p.Result, command)));
        Assert.DoesNotContain(await h.Memory.GetAsync(result.ResourceOwner, result.ConversationId, CancellationToken.None), entry => entry.Type == ConversationEntryType.Error);
        Assert.Equal(1, h.CleanupCalls); Assert.True(h.PreservedAtCleanup); Assert.False(h.CleanupTokenCanBeCanceled);
        Assert.True(h.Locks.Lease?.DisposeCalled);
        AssertValidationCancellationProducerOwnership(h);
    }

    private static void AssertValidationCancellationProducerOwnership(ValidationCancellationHarness h)
    {
        foreach (var produced in h.Produced) Assert.Equal(produced.Json, JsonSerializer.Serialize(produced.Result));
    }

    // Tools ignore cancellation and the patch wrapper uses the real fixture applier with None.
    // Source recovery writes are counted separately from new forward mutation.
    private sealed class ValidationCancellationHarness : IDotnetTool, IDeveloperAgent, IProjectIndexer, IWorkspaceManager,
        IPatchApplier, IAgentRunProgressReporter
    {
        private readonly string _source;
        private readonly string? _boundary;
        private readonly WorkspaceManager _workspaceManager;
        private readonly ProjectIndexer _indexer;
        private readonly PatchApplier _applier;
        private bool _started;
        private bool _targetPass;
        public ValidationCancellationHarness(string mode, CancellationTokenSource cancellation, string? boundary, string source,
            AgentOptions options, ProjectPathValidator validator)
        {
            Journal = new TrackingSourceIntegrationJournal(isDurable: mode == "durable-source");
            Mode = mode; Cancellation = cancellation; _boundary = boundary; _source = source; Options = options; Validator = validator;
            _workspaceManager = new WorkspaceManager(options); _indexer = new ProjectIndexer(options); _applier = new PatchApplier(validator);
        }
        public string Mode { get; }
        public bool IsSourceMode => Mode is "source" or "durable-source";
        public string TargetNode => IsSourceMode ? "validation/source/final" : "validation/isolated/pass/" + (Mode == "repair" ? "1" : "0");
        public AgentOptions Options { get; }
        public ProjectPathValidator Validator { get; }
        public CancellationTokenSource Cancellation { get; }
        public TrackingProjectLockProvider Locks { get; } = new();
        public TrackingSourceIntegrationJournal Journal { get; }
        public AgentExecutionLeaseAccessor Leases { get; } = new();
        public InMemoryConversationMemory Memory { get; } = new();
        public WorkspaceHandle? Workspace { get; private set; }
        public List<string> Trace { get; } = [];
        public List<DurableOperationContext> Operations { get; } = [];
        public List<DurableOperationContext> TargetOperations { get; } = [];
        public List<(CommandResult Result, string Json, bool Target)> Produced { get; } = [];
        public string Command { get; set; } = "none";
        public string Payload { get; set; } = "success";
        public Exception? Exception { get; set; }
        public bool Delay { get; set; }
        public bool CancelEnumeration { get; set; }
        public string? AdmissionBoundary { get; set; }
        public bool InvalidRepairIndex { get; set; }
        public ValidationCancellationQuality? Quality { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DeveloperCalls { get; private set; }
        public int IndexCalls { get; private set; }
        public int WorkspaceApplyCalls { get; private set; }
        public int SourceForwardApplyCalls { get; private set; }
        public int RecoveryWrites { get; private set; }
        public int OperationsAtCancel { get; private set; }
        public int DevelopersAtCancel { get; private set; }
        public int IndexesAtCancel { get; private set; }
        public int WorkspaceAppliesAtCancel { get; private set; }
        public int SourceAppliesAtCancel { get; private set; }
        public string? WorkspaceAtCancel { get; private set; }
        public string? WorkspaceAtCleanup { get; private set; }
        public int CleanupCalls { get; private set; }
        public bool CleanupTokenCanBeCanceled { get; private set; }
        public bool PreservedAtCleanup { get; private set; }
        public void Cancel()
        {
            OperationsAtCancel = Operations.Count; DevelopersAtCancel = DeveloperCalls; IndexesAtCancel = IndexCalls;
            WorkspaceAppliesAtCancel = WorkspaceApplyCalls; SourceAppliesAtCancel = SourceForwardApplyCalls;
            WorkspaceAtCancel = File.ReadAllText(Path.Combine(Workspace!.RootPath, "Sample.cs")); Cancellation.Cancel();
        }
        public void Arrive(string stage)
        {
            if (_started) Trace.Add(stage);
            if (stage == _boundary && !Cancellation.IsCancellationRequested) Cancel();
        }
        public Task<CommandResult> RestoreAsync(string path, CancellationToken token) => throw new InvalidOperationException("Expected durable command context");
        public Task<CommandResult> BuildAsync(string path, CancellationToken token) => throw new InvalidOperationException("Expected durable command context");
        public Task<CommandResult> TestAsync(string path, CancellationToken token) => throw new InvalidOperationException("Expected durable command context");
        public Task<CommandResult> RestoreAsync(string path, DurableOperationContext operation, CancellationToken token) => ExecuteCommandAsync(operation, "restore");
        public Task<CommandResult> BuildAsync(string path, DurableOperationContext operation, CancellationToken token) => ExecuteCommandAsync(operation, "build");
        public Task<CommandResult> TestAsync(string path, DurableOperationContext operation, CancellationToken token) => ExecuteCommandAsync(operation, "test");
        private async Task<bool> BeginAsync(DurableOperationContext operation, string command)
        {
            Operations.Add(operation); _targetPass = operation.NodeKey == TargetNode;
            if (!_targetPass) return false;
            _started = true; TargetOperations.Add(operation); Arrive(command + ".dispatch");
            if (Delay && Command == command) { Entered.TrySetResult(); await Release.Task; }
            Arrive(command + ".return");
            if (Command == command)
            {
                if (Exception is not null) throw Exception;
                if (Payload == "throw") throw new InvalidOperationException("Ordinary validation failure");
            }
            return true;
        }
        private CommandResult MakeResult(string command, bool target, bool failed)
        {
            var result = new CommandResult { Status = failed ? CommandExecutionStatus.Failed : CommandExecutionStatus.Succeeded,
                FileName = "dotnet", Arguments = command, ExitCode = failed ? 1 : 0, StandardError = failed ? "Synthetic validation failure" : "",
                TotalTests = command == "test" ? 1 : null, PassedTests = command == "test" ? failed ? 0 : 1 : null };
            Produced.Add((result, JsonSerializer.Serialize(result), target)); return result;
        }
        private async Task<CommandResult> ExecuteCommandAsync(DurableOperationContext operation, string command)
        {
            var target = await BeginAsync(operation, command);
            if (target && Command == command && Payload == "null") return null!;
            return MakeResult(command, target, target && Command == command && Payload == "failed" ||
                Mode == "repair" && operation.NodeKey == "validation/isolated/pass/0" && command == "build");
        }
        public async Task<IReadOnlyDictionary<string, CommandResult>> RunConfiguredQualityGatesAsync(string path, DurableOperationContext operation, CancellationToken token)
        {
            var target = await BeginAsync(operation, "quality");
            if (target && Command == "quality" && Payload == "null") return null!;
            var values = new Dictionary<string, CommandResult> { ["gate-a"] = MakeResult("gate-a", target, target && Command == "quality" && Payload == "failed"),
                ["gate-b"] = MakeResult("gate-b", target, false) };
            if (target && CancelEnumeration) return Quality = new ValidationCancellationQuality(values, () => Arrive("quality.enumeration"));
            return values;
        }
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken token)
        {
            DeveloperCalls++; var file = context.ProjectIndex.Files.Single(f => f.RelativePath == "Sample.cs");
            return Task.FromResult(new CodePatch { WorkItemId = context.WorkItem.Id, AuthorRole = context.WorkItem.RequiredRole, Summary = "Seal type",
                Changes = [new FilePatch { FilePath = file.RelativePath, Operation = PatchOperation.Update, OriginalContentHash = file.ContentHash,
                    OriginalContent = file.Content, NewContent = $"public sealed class Sample {{ public int Value => {DeveloperCalls}; }}", Reason = "Compatibility" }] });
        }
        public async Task<ProjectIndex> BuildIndexAsync(string path, CancellationToken token)
        {
            IndexCalls++; var index = await _indexer.BuildIndexAsync(path, CancellationToken.None);
            if (Mode == "repair" && IndexCalls == 3 && AdmissionBoundary == "repair.index.return")
            { _started = true; Arrive("repair.index.return"); if (InvalidRepairIndex) return null!; }
            return index;
        }
        public Task<IReadOnlyList<ProjectSearchResult>> SearchAsync(ProjectIndex index, string query, int limit, CancellationToken token) =>
            _indexer.SearchAsync(index, query, limit, CancellationToken.None);
        public ValueTask ReportAsync(AgentRunProgress progress, CancellationToken token)
        {
            if (progress.EventType == AdmissionBoundary) { _started = true; Arrive(progress.EventType); }
            else if (_started) Arrive(progress.EventType);
            return ValueTask.CompletedTask;
        }
        public async Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(Guid id, string path, CancellationToken token)
        { Workspace = await _workspaceManager.CreateIsolatedWorkspaceAsync(id, path, token); return Workspace; }
        public Task<WorkspaceHandle> AcquireIsolatedWorkspaceAsync(AgentRunExecutionContext context, string path, CancellationToken token) =>
            CreateIsolatedWorkspaceAsync(context.RunId, path, token);
        public Task DeleteWorkspaceAsync(WorkspaceHandle workspace, CancellationToken token)
        {
            CleanupCalls++; PreservedAtCleanup = workspace.Preserve; CleanupTokenCanBeCanceled = token.CanBeCanceled;
            WorkspaceAtCleanup = File.ReadAllText(Path.Combine(workspace.RootPath, "Sample.cs"));
            return _workspaceManager.DeleteWorkspaceAsync(workspace, token);
        }
        public Task<PatchRollbackToken> ApplyAsync(string path, CodePatch patch, IReadOnlyCollection<string> allowed, CancellationToken token)
        {
            if (path.Equals(_source, StringComparison.OrdinalIgnoreCase))
            { if (Journal.TargetStates.LastOrDefault() == SourceIntegrationState.RollingBack) RecoveryWrites++; else SourceForwardApplyCalls++; }
            else WorkspaceApplyCalls++;
            return _applier.ApplyAsync(path, patch, allowed, CancellationToken.None);
        }
        public Task RollbackAsync(PatchRollbackToken rollback, CancellationToken token)
        { RecoveryWrites++; return _applier.RollbackAsync(rollback, CancellationToken.None); }
    }

    private sealed class ValidationCancellationQuality(IReadOnlyDictionary<string, CommandResult> values, Action firstMove) : IReadOnlyDictionary<string, CommandResult>
    {
        public int MoveNextCalls { get; private set; }
        public bool Disposed { get; private set; }
        public CommandResult this[string key] => values[key];
        public IEnumerable<string> Keys => values.Keys;
        public IEnumerable<CommandResult> Values => values.Values;
        public int Count => values.Count;
        public bool ContainsKey(string key) => values.ContainsKey(key);
        public bool TryGetValue(string key, out CommandResult value) => values.TryGetValue(key, out value!);
        public IEnumerator<KeyValuePair<string, CommandResult>> GetEnumerator()
        {
            try
            {
                foreach (var pair in values)
                {
                    MoveNextCalls++; if (MoveNextCalls == 1) firstMove(); yield return pair;
                }
                MoveNextCalls++;
            }
            finally { Disposed = true; }
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

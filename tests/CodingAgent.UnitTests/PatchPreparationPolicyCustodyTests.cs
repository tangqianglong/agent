using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

[Collection("Patch-set input admission")]
public sealed class PatchPreparationPolicyCustodyTests : IDisposable
{
    private const string OrdinaryLimit = "Patch application exceeds the configured preparation payload limit.";
    private const string SetLimitMessage = "Patch set exceeds the configured preparation input limit.";
    private readonly string _owner = Guid.NewGuid().ToString("N");
    private readonly string _scratch = Path.GetFullPath(Path.GetTempPath());
    private readonly string _root;
    private readonly string _project;

    public PatchPreparationPolicyCustodyTests()
    {
        AssertPlainAncestors(_scratch);
        _root = Path.Combine(_scratch, "patch-policy-custody-" + _owner);
        Assert.False(Directory.Exists(_root) || File.Exists(_root));
        _project = Path.Combine(_root, "project");
        Directory.CreateDirectory(_project);
        File.WriteAllText(Path.Combine(_root, ".fixture-owner"), _owner);
        File.WriteAllText(Path.Combine(_root, "keep.txt"), "synthetic-canary");
    }

    private static string[] Limits() => ["ordinary-bytes", "ordinary-files", "set-bytes", "set-changes"];
    private static string[] Mutations() => ["relax", "tighten", "zero", "negative", "above-maximum"];
    private static bool IsSet(string limit) => limit.StartsWith("set-", StringComparison.Ordinal);
    private static int Admit(string limit) => limit.EndsWith("bytes", StringComparison.Ordinal) ? 256 : 2;
    private static int Maximum(string limit) => limit switch
    {
        "ordinary-bytes" => AgentOptions.MaximumPatchPreparationBytes,
        "ordinary-files" => 100_000,
        "set-bytes" => AgentOptions.MaximumPatchSetPreparationBytes,
        "set-changes" => AgentOptions.MaximumPatchSetChanges,
        _ => throw new ArgumentOutOfRangeException(nameof(limit))
    };
    private static int Changed(string limit, string mutation) => mutation switch
    {
        "relax" => Admit(limit), "tighten" => 1, "zero" => 0, "negative" => -1,
        "above-maximum" => Maximum(limit) + 1, _ => throw new ArgumentOutOfRangeException(nameof(mutation))
    };
    private static void Set(AgentOptions options, string limit, int value)
    {
        switch (limit)
        {
            case "ordinary-bytes": options.MaxPatchPreparationBytes = value; break;
            case "ordinary-files": options.MaxPatchFiles = value; break;
            case "set-bytes": options.MaxPatchSetPreparationBytes = value; break;
            case "set-changes": options.MaxPatchSetChanges = value; break;
            default: throw new ArgumentOutOfRangeException(nameof(limit));
        }
    }

    public static IEnumerable<object[]> OrdinaryMutations()
    {
        foreach (var limit in Limits().Where(x => !IsSet(x)))
            foreach (var leased in new[] { false, true })
                foreach (var mutation in Mutations()) yield return [limit, leased, mutation];
    }
    public static IEnumerable<object[]> SetMutations()
    {
        foreach (var limit in Limits().Where(IsSet))
            foreach (var durable in new[] { false, true })
                foreach (var outer in new[] { false, true })
                    foreach (var mutation in Mutations()) yield return [limit, durable, outer, mutation];
    }
    public static IEnumerable<object[]> InvalidConstruction()
    {
        foreach (var limit in Limits())
            foreach (var variant in new[] { false, true })
                foreach (var invalid in new[] { 0, -1, Maximum(limit) + 1 }) yield return [limit, variant, invalid];
    }
    public static IEnumerable<object[]> Unchanged()
    {
        foreach (var limit in Limits())
            foreach (var variant in new[] { false, true })
                foreach (var reject in new[] { false, true })
                    foreach (var outer in IsSet(limit) ? new[] { false, true } : [false]) yield return [limit, variant, reject, outer];
    }
    public static IEnumerable<object[]> ExistingSnapshots()
    {
        foreach (var limit in Limits())
            foreach (var durable in IsSet(limit) ? new[] { false, true } : [false]) yield return [limit, durable];
    }
    public static IEnumerable<object[]> BetweenPatches()
    {
        foreach (var limit in Limits().Where(x => !IsSet(x)))
            foreach (var mutation in new[] { "tighten", "zero", "above-maximum" }) yield return [limit, mutation];
    }

    [Theory, MemberData(nameof(OrdinaryMutations))]
    public Task OrdinaryAdmissionRetainsConstructionLimits(string limit, bool leased, string mutation) =>
        Exercise(limit, leased, false, mutation == "relax", mutation);

    [Theory, MemberData(nameof(SetMutations))]
    public Task WholeSetAdmissionRetainsConstructionLimits(string limit, bool durable, bool outer, string mutation) =>
        Exercise(limit, durable, outer, mutation == "relax", mutation);

    [Theory, MemberData(nameof(Unchanged))]
    public Task UnchangedPoliciesPreserveAdmissionAndRollback(string limit, bool variant, bool reject, bool outer) =>
        Exercise(limit, variant, outer, reject, null);

    private async Task Exercise(string limit, bool variant, bool outer, bool reject, string? mutation)
    {
        var options = new AgentOptions();
        Set(options, limit, reject ? 1 : Admit(limit));
        var recorder = new RecordingExecutor(_project);
        var sut = Create(options, IsSet(limit) && variant ? recorder : null);
        if (mutation is not null) Set(options, limit, Changed(limit, mutation));
        var lease = new TestLease();
        if (reject)
        {
            await AssertRejected(() => Apply(sut, limit, variant, outer, lease), limit);
            Assert.Equal(0, lease.Calls);
            Assert.Empty(recorder.Requests);
            AssertFiles();
        }
        else
        {
            var rollback = await Apply(sut, limit, variant, outer, lease);
            AssertFiles("A.cs", "B.cs");
            Assert.Equal(IsSet(limit) && variant ? 2 : 0, recorder.Requests.Count);
            if (rollback is not null)
            {
                if (variant) await sut.RollbackAsync(rollback, lease, CancellationToken.None);
                else await sut.RollbackAsync(rollback, CancellationToken.None);
                AssertFiles();
            }
        }
    }

    [Theory, MemberData(nameof(InvalidConstruction))]
    public async Task InvalidCapturedPolicyCannotBeRepairedThroughCallerObject(string limit, bool variant, int invalid)
    {
        var options = new AgentOptions();
        Set(options, limit, invalid);
        // Keep the existing validation timing: construction succeeds, use rejects.
        var recorder = new RecordingExecutor(_project);
        var sut = Create(options, IsSet(limit) && variant ? recorder : null);
        Set(options, limit, Admit(limit));
        var lease = new TestLease();
        await AssertRejected(() => Apply(sut, limit, variant, true, lease), limit);
        Assert.Equal(0, lease.Calls);
        Assert.Empty(recorder.Requests);
        AssertFiles();
    }

    [Theory, MemberData(nameof(BetweenPatches))]
    public async Task CompatibilitySetRetainsPerPatchBudgetAcrossActualAwait(string limit, string mutation)
    {
        var options = new AgentOptions();
        Set(options, limit, Admit(limit));
        var sut = Create(options);
        var lease = new TestLease { PauseFirst = true };
        var request = Request([Patch("A.cs"), Patch("B.cs", "C.cs")]);
        var execution = sut.ApplyPatchSetAsync(request, lease, CancellationToken.None);
        await MutateDuringAwait(execution, lease, () => Set(options, limit, Changed(limit, mutation)));
        AssertFiles("A.cs", "B.cs", "C.cs");
        Assert.True(lease.Calls > 1);
    }

    [Theory, MemberData(nameof(ExistingSnapshots))]
    public async Task ExistingPerCallSnapshotSurvivesActualAwait(string limit, bool durable)
    {
        var options = new AgentOptions();
        Set(options, limit, Admit(limit));
        var recorder = new RecordingExecutor(_project);
        var sut = Create(options, durable ? recorder : null);
        var lease = new TestLease { PauseFirst = true };
        var execution = Apply(sut, limit, IsSet(limit) ? durable : true, false, lease);
        await MutateDuringAwait(execution, lease, () => Set(options, limit, 0));
        AssertFiles("A.cs", "B.cs");
        Assert.Equal(durable ? 2 : 0, recorder.Requests.Count);
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("compatibility")]
    [InlineData("durable")]
    public async Task CancellationBeforeFirstMutationStillPropagates(string mode)
    {
        var options = new AgentOptions();
        var recorder = new RecordingExecutor(_project);
        var sut = Create(options, mode == "durable" ? recorder : null);
        var lease = new TestLease { PauseFirst = true };
        using var cancellation = new CancellationTokenSource();
        Task execution = mode == "ordinary"
            ? sut.ApplyAsync(_project, Patch("A.cs", "B.cs"), ["*.cs"], lease, cancellation.Token)
            : sut.ApplyPatchSetAsync(Request([Patch("A.cs", "B.cs")]), lease, cancellation.Token);
        try
        {
            await lease.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(execution.IsCompleted);
            options.MaxPatchFiles = 0;
            options.MaxPatchSetChanges = 0;
        }
        finally { cancellation.Cancel(); lease.Release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        Assert.Empty(recorder.Requests);
        AssertFiles();
    }

    [Theory]
    [InlineData("ordinary-bytes")]
    [InlineData("ordinary-files")]
    [InlineData("set-bytes")]
    [InlineData("set-changes")]
    public async Task InstancesOwnSeparatePoliciesFromOneOptionsObject(string limit)
    {
        var options = new AgentOptions();
        Set(options, limit, 1);
        var strict = Create(options);
        Set(options, limit, Admit(limit));
        var admitted = Create(options);
        Set(options, limit, 1);
        await AssertRejected(() => Apply(strict, limit, true, true, new TestLease()), limit);
        AssertFiles();
        await Apply(admitted, limit, true, true, new TestLease());
        AssertFiles("A.cs", "B.cs");
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task ExistingDefaultConstructorsStillApplyAndRollback(bool explicitExecutor)
    {
        var validator = Validator();
        var sut = explicitExecutor ? new PatchApplier(validator, null) : new PatchApplier(validator);
        var rollback = await sut.ApplyAsync(_project, Patch("A.cs", "B.cs"), ["*.cs"], CancellationToken.None);
        AssertFiles("A.cs", "B.cs");
        await sut.RollbackAsync(rollback, CancellationToken.None);
        AssertFiles();
    }

    [Fact]
    public void NullOptionsRemainRejectedAtConstruction()
    {
        var error = Assert.Throws<ArgumentNullException>(() => new PatchApplier(Validator(), null, null!));
        Assert.Equal("options", error.ParamName);
        AssertFiles();
    }

    private IProjectPathValidator Validator() => new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_project] });
    private PatchApplier Create(AgentOptions options, IDurableFileMutationExecutor? executor = null) => new(Validator(), executor, options);
    private static CodePatch Patch(params string[] names) => new()
    {
        Changes = names.Select(name => new FilePatch { FilePath = name, Operation = PatchOperation.Create, NewContent = "after-" + name }).ToList()
    };
    private PatchSetMutationRequest Request(IReadOnlyList<CodePatch> patches) => new(
        SourceIntegrationDurableOperationContextFactory.Create(Guid.Parse("61111111-1111-1111-1111-111111111111"),
            Guid.Parse("62222222-2222-2222-2222-222222222222"), new string('e', 64), SourceIntegrationMutationPhase.Apply),
        _project, patches, ["*.cs"], SourceIntegrationMutationPhase.Apply);
    private async Task<PatchRollbackToken?> Apply(PatchApplier sut, string limit, bool variant, bool outer, TestLease lease)
    {
        if (IsSet(limit))
        {
            await sut.ApplyPatchSetAsync(Request(outer ? [Patch("A.cs"), Patch("B.cs")] : [Patch("A.cs", "B.cs")]),
                lease, CancellationToken.None);
            return null;
        }
        return variant
            ? await sut.ApplyAsync(_project, Patch("A.cs", "B.cs"), ["*.cs"], lease, CancellationToken.None)
            : await sut.ApplyAsync(_project, Patch("A.cs", "B.cs"), ["*.cs"], CancellationToken.None);
    }
    private static async Task AssertRejected(Func<Task> action, string limit)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(action);
        Assert.Equal(IsSet(limit) ? SetLimitMessage : OrdinaryLimit, error.Message);
    }
    private void AssertFiles(params string[] names)
    {
        Assert.Equal(names.Order(StringComparer.Ordinal), Directory.GetFiles(_project).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        foreach (var name in names) Assert.Equal("after-" + name, File.ReadAllText(Path.Combine(_project, name)));
        Assert.Equal("synthetic-canary", File.ReadAllText(Path.Combine(_root, "keep.txt")));
    }
    private static async Task MutateDuringAwait(Task execution, TestLease lease, Action mutate)
    {
        Exception? barrierError;
        try
        {
            barrierError = await Record.ExceptionAsync(async () =>
            {
                await lease.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.False(execution.IsCompleted);
                mutate();
            });
        }
        finally { lease.Release.TrySetResult(); }
        // Always drain the execution before fixture cleanup, including unexpected barrier failure.
        var executionError = await Record.ExceptionAsync(() => execution);
        Assert.Null(barrierError);
        Assert.Null(executionError);
    }

    private sealed class TestLease : IProjectLockLease
    {
        public bool PauseFirst { get; init; }
        public int Calls { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken LeaseLostToken => CancellationToken.None;
        public async ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++Calls == 1 && PauseFirst)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingExecutor(string root) : IDurableFileMutationExecutor
    {
        public List<DurableFileMutationRequest> Requests { get; } = [];
        public Task<DurableFileMutationResult> ExecuteAsync(DurableFileMutationRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(Path.Combine(root, request.RelativePath), Path.GetFullPath(request.TargetPath));
            AssertPlainAncestors(root);
            Assert.Equal(DurableFileMutationKind.Create, request.Mutation);
            Assert.Null(request.BeforeContent);
            Assert.Equal("source-integration-patch-set/v1", request.HandlerVersion);
            Assert.Equal(DurableFileMutationContractVersions.ComparisonAwareOperationSchemaVersion, request.OperationSchemaVersion);
            Assert.Equal(DurableFileMutationContractVersions.ComparisonAwareReceiptSchemaVersion, request.ReceiptSchemaVersion);
            Assert.Equal(DurableFileMutationNodeContracts.SourceIntegrationNodeType, request.NodeType);
            Assert.NotNull(request.MutationLease);
            var bytes = Assert.IsType<byte[]>(request.AfterContent);
            using (var output = new FileStream(request.TargetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) output.Write(bytes);
            Requests.Add(request);
            return Task.FromResult(new DurableFileMutationResult(null,
                DurableFileMutationIdentity.ComputeRelativePathSha256(request.RelativePath), null, null, false));
        }
    }

    private static void AssertPlainAncestors(string path)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(path)); current is not null; current = current.Parent)
            Assert.False((current.Attributes & FileAttributes.ReparsePoint) != 0);
    }
    public void Dispose()
    {
        Assert.Equal(Path.Combine(_scratch, "patch-policy-custody-" + _owner), Path.GetFullPath(_root));
        Assert.Equal("patch-policy-custody-" + _owner, Path.GetRelativePath(_scratch, _root));
        AssertPlainAncestors(_root);
        Assert.Equal(_owner, File.ReadAllText(Path.Combine(_root, ".fixture-owner")));
        Assert.Equal("synthetic-canary", File.ReadAllText(Path.Combine(_root, "keep.txt")));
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

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.DependencyInjection;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class InitialPatchWriteScopeTests : IDisposable
{
    // 0: ordinary leased; 1/2: durable apply/rollback; 3/4: compatibility apply/rollback;
    // 5: ordinary without a lease. Failed fixtures remain under redirected TEMP for inspection.
    private readonly string root = Path.Combine(Path.GetTempPath(), "coding-agent-initial-scope-460", Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper output;
    private readonly TrackingValidator validator;
    private readonly TrackingExecutor executor = new();
    private bool testCompleted;

    public InitialPatchWriteScopeTests(ITestOutputHelper output)
    {
        this.output = output;
        Directory.CreateDirectory(root);
        validator = new TrackingValidator(new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [root] }));
    }

    public static IEnumerable<object[]> LateGrants() =>
        from mode in Enumerable.Range(0, 5)
        from operation in Enumerable.Range(0, 3)
        from container in Enumerable.Range(0, 3)
        select new object[] { mode, operation, container };
    public static IEnumerable<object[]> PrefixCases() =>
        from mode in Enumerable.Range(0, 6)
        from separatePatches in new[] { false, true }
        select new object[] { mode, separatePatches };
    public static IEnumerable<object[]> Revocations() =>
        from mode in Enumerable.Range(0, 5)
        from operation in Enumerable.Range(0, 3)
        from clear in new[] { false, true }
        select new object[] { mode, operation, clear };
    public static IEnumerable<object[]> AcceptedCases() =>
        from mode in Enumerable.Range(0, 6)
        from operation in Enumerable.Range(0, 3)
        from glob in new[] { false, true }
        select new object[] { mode, operation, glob };
    public static IEnumerable<object[]> Modes() => Enumerable.Range(0, 6).Select(mode => new object[] { mode });
    public static IEnumerable<object[]> InvalidPaths() =>
        from mode in Enumerable.Range(0, 6)
        from path in new[] { "../outside.txt", "src//bad.txt", "src/./bad.txt" }
        select new object[] { mode, path };

    [Theory, MemberData(nameof(LateGrants))]
    public async Task GrantAfterFirstRealAsyncLeaseWait_CannotAuthorizeInitiallyDeniedInput(int mode, int operation, int container)
    {
        var change = Change("src/a.txt", operation);
        Seed(change);
        var list = new List<string> { "unrelated/**" };
        var array = new[] { "unrelated/**" };
        IReadOnlyCollection<string> allowed = container switch { 0 => list, 1 => array, _ => list.AsReadOnly() };
        var lease = new TestLease(call => { if (call == 1) { list[0] = "**"; array[0] = "**"; } });

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Apply(mode, [Patch(change)], allowed, lease));

        Assert.Equal(0, lease.Calls);
        Assert.Equal(0, validator.ResolveCalls);
        Assert.Empty(executor.Requests);
        AssertBefore(change);
        Assert.DoesNotContain("**", allowed);
        testCompleted = true;
    }

    [Theory, MemberData(nameof(PrefixCases))]
    public async Task UnauthorizedLaterMember_RejectsEntireInputBeforeAnyPrefixOrLease(int mode, bool separatePatches)
    {
        var a = Change("allowed.txt", 0);
        var b = Change("denied.txt", 0);
        IReadOnlyList<CodePatch> patches = separatePatches ? [Patch(a), Patch(b)] : [Patch(a, b)];
        var lease = new TestLease();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Apply(mode, patches, ["allowed.txt"], lease));

        Assert.Equal(0, lease.Calls);
        Assert.Equal(0, validator.ResolveCalls);
        Assert.Empty(executor.Requests);
        Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
        testCompleted = true;
    }

    [Theory, MemberData(nameof(Revocations))]
    public async Task ExistingPostAwaitRevocationCheck_IsNotReplacedBySnapshotOnlyAuthorization(int mode, int operation, bool clear)
    {
        var change = Change("src/a.txt", operation);
        Seed(change);
        var allowed = new List<string> { "**" };
        var lease = new TestLease(call => { if (call == 1) { if (clear) allowed.Clear(); else allowed[0] = "elsewhere/**"; } });

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Apply(mode, [Patch(change)], allowed.AsReadOnly(), lease));

        Assert.Equal(1, lease.Calls);
        Assert.Equal(0, validator.ResolveCalls);
        Assert.Empty(executor.Requests);
        AssertBefore(change);
        testCompleted = true;
    }

    [Theory, MemberData(nameof(AcceptedCases))]
    public async Task UnchangedAuthorizedInput_PreservesRealCreateUpdateDeleteAndGlobSemantics(int mode, int operation, bool glob)
    {
        var change = Change("src\\a.txt", operation);
        Seed(change);
        var lease = new TestLease();

        await Apply(mode, [Patch(change)], [glob ? "src\\*.txt" : "src/a.txt"], lease);

        var path = FileFor(change.FilePath);
        if (change.NewContent is null) Assert.False(File.Exists(path));
        else Assert.Equal(Encoding.UTF8.GetBytes(change.NewContent), File.ReadAllBytes(path));
        if (mode is 1 or 2)
        {
            var request = Assert.Single(executor.Requests);
            Assert.Equal("src/a.txt", request.RelativePath);
            Assert.Equal("source-integration-patch-set/v1", request.HandlerVersion);
            Assert.Same(lease, request.MutationLease);
        }
        else Assert.Empty(executor.Requests);
        testCompleted = true;
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task UnauthorizedCreateDeleteNetNoOp_IsStillDeniedBeforeLease(int mode)
    {
        var created = Change("denied.txt", 0);
        var deleted = new FilePatch { FilePath = "denied.txt", Operation = PatchOperation.Delete, OriginalContent = created.NewContent, OriginalContentHash = TextContentHasher.Compute(created.NewContent!) };
        var lease = new TestLease();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Apply(mode, [Patch(created), Patch(deleted)], ["elsewhere/**"], lease));

        Assert.Equal(0, lease.Calls);
        Assert.Equal(0, validator.ResolveCalls);
        Assert.Empty(executor.Requests);
        Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Theory, MemberData(nameof(Modes))]
    public async Task PreCancellation_RemainsTerminalBeforeAuthorityOrWrite(int mode)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var lease = new TestLease();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Apply(mode, [Patch(Change("a.txt", 0))], ["**"], lease, cancellation.Token));

        Assert.Equal(0, lease.Calls);
        Assert.Equal(0, validator.ResolveCalls);
        Assert.Empty(executor.Requests);
        Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Theory, MemberData(nameof(InvalidPaths))]
    public async Task UnsafeLaterPath_CannotCauseAnAuthorizedPrefixWrite(int mode, string path)
    {
        var lease = new TestLease();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Apply(mode, [Patch(Change("a.txt", 0)), Patch(Change(path, 0))], ["**"], lease));

        Assert.Equal(0, lease.Calls);
        Assert.Equal(0, validator.ResolveCalls);
        Assert.Empty(executor.Requests);
        Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task ActualProductionDescriptor_RejectsInitialScopeBeforeLease(bool rollback)
    {
        var config = new ConfigurationBuilder().AddValidAgentSecurityDefaults().Build();
        var registered = new ServiceCollection();
        registered.AddCodingAgent(config, runsWorker: false);
        var descriptor = Assert.Single(registered, d => d.ServiceType == typeof(IPatchApplier));
        var boundOptions = Assert.IsType<AgentOptions>(Assert.Single(registered, d => d.ServiceType == typeof(AgentOptions)).ImplementationInstance);
        var selected = new ServiceCollection();
        selected.AddSingleton(boundOptions);
        selected.AddSingleton<IProjectPathValidator>(validator);
        selected.AddSingleton<IDurableFileMutationExecutor>(executor);
        ((IServiceCollection)selected).Add(descriptor);
        using var provider = selected.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sut = scope.ServiceProvider.GetRequiredService<IPatchApplier>();
        var allowed = new List<string> { "elsewhere/**" };
        var lease = new TestLease(call => { if (call == 1) allowed.Add("**"); });

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sut.ApplyPatchSetAsync(Request([Patch(Change("a.txt", 0))], allowed, rollback), lease, CancellationToken.None));

        Assert.Equal(0, lease.Calls);
        Assert.Equal(0, validator.ResolveCalls);
        Assert.Empty(executor.Requests);
        Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Fact]
    public async Task OrdinaryUnleased_LaterValidatorCallbackCannotGrantAnotherInputPath()
    {
        var allowed = new List<string> { "allowed.txt" };
        validator.OnResolve = () => allowed.Add("**");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Apply(5, [Patch(Change("allowed.txt", 0), Change("denied.txt", 0))], allowed, new TestLease()));

        Assert.Equal(0, validator.ResolveCalls);
        Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    private async Task Apply(int mode, IReadOnlyList<CodePatch> patches, IReadOnlyCollection<string> allowed, TestLease lease, CancellationToken token = default)
    {
        var sut = new PatchApplier(validator, mode is 1 or 2 ? executor : null);
        if (mode is 0 or 5)
        {
            var patch = new CodePatch { Changes = patches.SelectMany(p => p.Changes).ToList() };
            if (mode == 5) await sut.ApplyAsync(root, patch, allowed, token);
            else await sut.ApplyAsync(root, patch, allowed, lease, token);
        }
        else await sut.ApplyPatchSetAsync(Request(patches, allowed, mode is 2 or 4), lease, token);
    }

    private PatchSetMutationRequest Request(IReadOnlyList<CodePatch> patches, IReadOnlyCollection<string> allowed, bool rollback)
    {
        var phase = rollback ? SourceIntegrationMutationPhase.Rollback : SourceIntegrationMutationPhase.Apply;
        return new(SourceIntegrationDurableOperationContextFactory.Create(Guid.Parse("71111111-1111-1111-1111-111111111111"), Guid.Parse("72222222-2222-2222-2222-222222222222"), new string('f', 64), phase), root, patches, allowed, phase);
    }
    private static CodePatch Patch(params FilePatch[] changes) => new() { Changes = [.. changes] };
    private static FilePatch Change(string path, int operation) => new()
    {
        FilePath = path,
        Operation = operation switch { 0 => PatchOperation.Create, 1 => PatchOperation.Update, _ => PatchOperation.Delete },
        OriginalContent = operation == 0 ? null : "before",
        OriginalContentHash = operation == 0 ? null : TextContentHasher.Compute("before"),
        NewContent = operation == 2 ? null : "after"
    };
    private string FileFor(string path) => Path.Combine(root, path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));
    private void Seed(FilePatch change)
    {
        var path = FileFor(change.FilePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (change.OriginalContent is not null) File.WriteAllBytes(path, Encoding.UTF8.GetBytes(change.OriginalContent));
    }
    private void AssertBefore(FilePatch change)
    {
        var path = FileFor(change.FilePath);
        if (change.OriginalContent is null) Assert.False(File.Exists(path));
        else Assert.Equal(Encoding.UTF8.GetBytes(change.OriginalContent), File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
    }
    public void Dispose()
    {
        output.WriteLine("SCOPE460 " + JsonSerializer.Serialize(new
        {
            root,
            files = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order().Select(path => new
            { path, length = new FileInfo(path).Length, sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) }).ToArray()
        }));
        if (testCompleted) Directory.Delete(root, recursive: true);
    }

    private sealed class TestLease(Action<int>? onCall = null) : IProjectLockLease
    {
        public int Calls { get; private set; }
        public CancellationToken LeaseLostToken => CancellationToken.None;
        public async ValueTask EnsureActiveAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var call = ++Calls;
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            onCall?.Invoke(call);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class TrackingValidator(IProjectPathValidator inner) : IProjectPathValidator
    {
        public int ResolveCalls { get; private set; }
        public Action? OnResolve { get; set; }
        public string ValidateAndNormalize(string path) => inner.ValidateAndNormalize(path);
        public string ResolveContainedPath(string projectPath, string relativePath)
        {
            ResolveCalls++;
            OnResolve?.Invoke();
            return inner.ResolveContainedPath(projectPath, relativePath);
        }
    }
    private sealed class TrackingExecutor : IDurableFileMutationExecutor
    {
        public List<DurableFileMutationRequest> Requests { get; } = [];
        public Task<DurableFileMutationResult> ExecuteAsync(DurableFileMutationRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requests.Add(request);
            if (request.AfterContent is null) File.Delete(request.TargetPath);
            else File.WriteAllBytes(request.TargetPath, request.AfterContent);
            return Task.FromResult(new DurableFileMutationResult(null, DurableFileMutationIdentity.ComputeRelativePathSha256(request.RelativePath), null, null, false));
        }
    }
}

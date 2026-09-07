using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class PatchApplierTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "coding-agent-patch", Guid.NewGuid().ToString("N"));
    private readonly PatchApplier _sut;

    public PatchApplierTests()
    {
        Directory.CreateDirectory(_root);
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] });
        _sut = new PatchApplier(validator);
    }

    [Fact]
    public async Task ApplyAndRollback_UpdatesAndRestoresFile()
    {
        const string original = "public class A {}";
        const string updated = "public sealed class A {}";
        File.WriteAllText(Path.Combine(_root, "A.cs"), original, new UTF8Encoding(false));
        var patch = new CodePatch
        {
            WorkItemId = "1",
            Changes = [new FilePatch { FilePath = "A.cs", Operation = PatchOperation.Update, OriginalContentHash = Hash(original), OriginalContent = original, NewContent = updated }]
        };

        var token = await _sut.ApplyAsync(_root, patch, ["*.cs"], CancellationToken.None);
        Assert.Equal(updated, await File.ReadAllTextAsync(Path.Combine(_root, "A.cs"), CancellationToken.None));
        await _sut.RollbackAsync(token, CancellationToken.None);
        Assert.Equal(original, await File.ReadAllTextAsync(Path.Combine(_root, "A.cs"), CancellationToken.None));
    }

    [Fact]
    public async Task Apply_AcceptsTextHash_WhenExistingUtf8FileHasBom()
    {
        const string original = "public class BomFile {}";
        const string updated = "public sealed class BomFile {}";
        File.WriteAllText(Path.Combine(_root, "BomFile.cs"), original, new UTF8Encoding(true));
        var patch = new CodePatch
        {
            WorkItemId = "bom",
            Changes =
            [
                new FilePatch
                {
                    FilePath = "BomFile.cs",
                    Operation = PatchOperation.Update,
                    OriginalContentHash = Hash(original),
                    OriginalContent = original,
                    NewContent = updated
                }
            ]
        };

        await _sut.ApplyAsync(_root, patch, ["*.cs"], CancellationToken.None);

        Assert.Equal(updated, await File.ReadAllTextAsync(Path.Combine(_root, "BomFile.cs"), CancellationToken.None));
    }
    [Fact]
    public async Task Apply_RejectsHashConflict_WithoutChangingFile()
    {
        const string original = "current";
        File.WriteAllText(Path.Combine(_root, "A.cs"), original, new UTF8Encoding(false));
        var patch = new CodePatch
        {
            WorkItemId = "1",
            Changes = [new FilePatch { FilePath = "A.cs", Operation = PatchOperation.Update, OriginalContentHash = Hash("stale"), NewContent = "new" }]
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.ApplyAsync(_root, patch, ["**"], CancellationToken.None));
        Assert.Equal(original, await File.ReadAllTextAsync(Path.Combine(_root, "A.cs"), CancellationToken.None));
    }

    [Fact]
    public async Task Apply_WhenLeaseIsLostBeforeAtomicReplace_DoesNotOverwriteTarget()
    {
        const string original = "current";
        const string updated = "stale-worker-update";
        var target = Path.Combine(_root, "A.cs");
        File.WriteAllText(target, original, new UTF8Encoding(false));
        var patch = new CodePatch
        {
            WorkItemId = "lease-loss",
            Changes =
            [
                new FilePatch
                {
                    FilePath = "A.cs",
                    Operation = PatchOperation.Update,
                    OriginalContentHash = Hash(original),
                    NewContent = updated
                }
            ]
        };
        await using var lease = new FailOnEnsureLease(failOnCall: 4);

        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() =>
            _sut.ApplyAsync(_root, patch, ["*.cs"], lease, CancellationToken.None));

        Assert.Equal(original, await File.ReadAllTextAsync(target, CancellationToken.None));
        Assert.Single(Directory.GetFiles(_root, ".A.cs.*.tmp", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task Apply_RejectsModuleBoundaryViolation()
    {
        var patch = new CodePatch
        {
            WorkItemId = "1",
            Changes = [new FilePatch { FilePath = "other/Secret.cs", Operation = PatchOperation.Create, NewContent = "secret" }]
        };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _sut.ApplyAsync(_root, patch, ["src/**"], CancellationToken.None));
    }

    [Fact]
    public async Task ApplyPatchSet_AggregatesSequentialChangesPerPathIntoOneDurableMutation()
    {
        const string original = "before";
        const string middle = "middle";
        const string final = "after";
        var target = Path.Combine(_root, "A.cs");
        await File.WriteAllTextAsync(target, original, new UTF8Encoding(false));
        var executor = new RecordingDurableFileMutationExecutor();
        var sut = CreateDurableSut(executor);
        await using var lease = new AlwaysActiveLease();
        var patches = new[]
        {
            UpdatePatch("first", "A.cs", original, middle),
            UpdatePatch("second", "A.cs", middle, final)
        };

        await sut.ApplyPatchSetAsync(
            CreatePatchSetRequest(_root, patches, SourceIntegrationMutationPhase.Apply),
            lease,
            CancellationToken.None);

        var request = Assert.Single(executor.Requests);
        Assert.Equal(Encoding.UTF8.GetBytes(original), request.BeforeContent);
        Assert.Equal(Encoding.UTF8.GetBytes(final), request.AfterContent);
        Assert.Equal(DurableFileContentComparison.BomAwareText, request.BeforeComparison);
        Assert.Equal(DurableFileContentComparison.ExactBytes, request.AfterComparison);
        Assert.Equal(final, await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task ApplyPatchSet_PreflightsAllPathsBeforeFirstDurableWrite()
    {
        var first = Path.Combine(_root, "A.cs");
        var second = Path.Combine(_root, "B.cs");
        await File.WriteAllTextAsync(first, "before-a", new UTF8Encoding(false));
        await File.WriteAllTextAsync(second, "third-party", new UTF8Encoding(false));
        var executor = new RecordingDurableFileMutationExecutor();
        var sut = CreateDurableSut(executor);
        await using var lease = new AlwaysActiveLease();
        var patches = new[]
        {
            UpdatePatch("a", "A.cs", "before-a", "after-a"),
            UpdatePatch("b", "B.cs", "before-b", "after-b")
        };

        await Assert.ThrowsAsync<PatchSetStateConflictException>(() => sut.ApplyPatchSetAsync(
            CreatePatchSetRequest(_root, patches, SourceIntegrationMutationPhase.Apply),
            lease,
            CancellationToken.None));

        Assert.Empty(executor.Requests);
        Assert.Equal("before-a", await File.ReadAllTextAsync(first));
        Assert.Equal("third-party", await File.ReadAllTextAsync(second));
    }

    [Fact]
    public async Task ApplyPatchSet_PartialDurablePrefix_ReplaysRemainingFiles()
    {
        var first = Path.Combine(_root, "A.cs");
        var second = Path.Combine(_root, "B.cs");
        await File.WriteAllTextAsync(first, "before-a", new UTF8Encoding(false));
        await File.WriteAllTextAsync(second, "before-b", new UTF8Encoding(false));
        var executor = new RecordingDurableFileMutationExecutor { ThrowAfterApplyingCall = 1 };
        var sut = CreateDurableSut(executor);
        await using var lease = new AlwaysActiveLease();
        var patches = new[]
        {
            UpdatePatch("a", "A.cs", "before-a", "after-a"),
            UpdatePatch("b", "B.cs", "before-b", "after-b")
        };
        var request = CreatePatchSetRequest(_root, patches, SourceIntegrationMutationPhase.Apply);

        await Assert.ThrowsAsync<IOException>(() =>
            sut.ApplyPatchSetAsync(request, lease, CancellationToken.None));
        Assert.Equal("after-a", await File.ReadAllTextAsync(first));
        Assert.Equal("before-b", await File.ReadAllTextAsync(second));

        await sut.ApplyPatchSetAsync(request, lease, CancellationToken.None);

        Assert.Equal("after-a", await File.ReadAllTextAsync(first));
        Assert.Equal("after-b", await File.ReadAllTextAsync(second));
        Assert.Equal(3, executor.Requests.Count);
        Assert.Equal(executor.Requests[0].Context.ActionKey, executor.Requests[1].Context.ActionKey);
    }

    [Fact]
    public async Task RollbackPatchSet_PartialDurablePrefix_ReplaysToSemanticPreTree()
    {
        var first = Path.Combine(_root, "A.cs");
        var second = Path.Combine(_root, "B.cs");
        await File.WriteAllTextAsync(first, "after-a", new UTF8Encoding(false));
        await File.WriteAllTextAsync(second, "after-b", new UTF8Encoding(false));
        var executor = new RecordingDurableFileMutationExecutor { ThrowAfterApplyingCall = 1 };
        var sut = CreateDurableSut(executor);
        await using var lease = new AlwaysActiveLease();
        var inverse = new[]
        {
            UpdatePatch("rollback/a", "A.cs", "after-a", "before-a"),
            UpdatePatch("rollback/b", "B.cs", "after-b", "before-b")
        };
        var request = CreatePatchSetRequest(_root, inverse, SourceIntegrationMutationPhase.Rollback);

        await Assert.ThrowsAsync<IOException>(() =>
            sut.ApplyPatchSetAsync(request, lease, CancellationToken.None));
        Assert.Equal("before-a", await File.ReadAllTextAsync(first));
        Assert.Equal("after-b", await File.ReadAllTextAsync(second));

        await sut.ApplyPatchSetAsync(request, lease, CancellationToken.None);

        Assert.Equal("before-a", await File.ReadAllTextAsync(first));
        Assert.Equal("before-b", await File.ReadAllTextAsync(second));
        Assert.All(executor.Requests, item =>
        {
            Assert.Equal(DurableFileContentComparison.ExactBytes, item.BeforeComparison);
            Assert.Equal(DurableFileContentComparison.BomAwareText, item.AfterComparison);
        });
    }

    [Fact]
    public async Task RollbackPatchSet_UntouchedBomFile_IsAlreadyAtSemanticAfterState()
    {
        var first = Path.Combine(_root, "A.cs");
        var second = Path.Combine(_root, "B.cs");
        await File.WriteAllTextAsync(first, "after-a", new UTF8Encoding(false));
        var bomBefore = new UTF8Encoding(true).GetBytes("before-b");
        await File.WriteAllBytesAsync(second, bomBefore);
        var executor = new RecordingDurableFileMutationExecutor();
        var sut = CreateDurableSut(executor);
        await using var lease = new AlwaysActiveLease();
        var inverse = new[]
        {
            UpdatePatch("rollback/a", "A.cs", "after-a", "before-a"),
            UpdatePatch("rollback/b", "B.cs", "after-b", "before-b")
        };

        await sut.ApplyPatchSetAsync(
            CreatePatchSetRequest(_root, inverse, SourceIntegrationMutationPhase.Rollback),
            lease,
            CancellationToken.None);

        Assert.Equal("before-a", await File.ReadAllTextAsync(first));
        Assert.Equal(bomBefore, await File.ReadAllBytesAsync(second));
        Assert.True(executor.ResultsByPath["B.cs"].ReconciledExistingState);
    }

    [Fact]
    public async Task ApplyPatchSet_UnknownState_ThrowsHashedConflictWithoutAnyWrite()
    {
        var target = Path.Combine(_root, "SensitiveName.cs");
        await File.WriteAllTextAsync(target, "third-party", new UTF8Encoding(false));
        var executor = new RecordingDurableFileMutationExecutor();
        var sut = CreateDurableSut(executor);
        await using var lease = new AlwaysActiveLease();
        var patches = new[] { UpdatePatch("work", "SensitiveName.cs", "before", "after") };

        var exception = await Assert.ThrowsAsync<PatchSetStateConflictException>(() => sut.ApplyPatchSetAsync(
            CreatePatchSetRequest(_root, patches, SourceIntegrationMutationPhase.Apply),
            lease,
            CancellationToken.None));

        Assert.Equal(DurableFileMutationIdentity.ComputeRelativePathSha256("SensitiveName.cs"),
            exception.RelativePathSha256);
        Assert.DoesNotContain("SensitiveName.cs", exception.Message, StringComparison.Ordinal);
        Assert.Empty(executor.Requests);
        Assert.Equal("third-party", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task ApplyPatchSet_ActionKeyIsStableAcrossPhysicalProjectCopies()
    {
        var copyA = Path.Combine(_root, "copy-a");
        var copyB = Path.Combine(_root, "copy-b");
        Directory.CreateDirectory(copyA);
        Directory.CreateDirectory(copyB);
        await File.WriteAllTextAsync(Path.Combine(copyA, "A.cs"), "before", new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(copyB, "A.cs"), "before", new UTF8Encoding(false));
        var executor = new RecordingDurableFileMutationExecutor();
        var sut = CreateDurableSut(executor);
        await using var lease = new AlwaysActiveLease();
        var patches = new[] { UpdatePatch("work", "A.cs", "before", "after") };

        await sut.ApplyPatchSetAsync(
            CreatePatchSetRequest(copyA, patches, SourceIntegrationMutationPhase.Apply),
            lease,
            CancellationToken.None);
        await sut.ApplyPatchSetAsync(
            CreatePatchSetRequest(copyB, patches, SourceIntegrationMutationPhase.Apply),
            lease,
            CancellationToken.None);

        Assert.Equal(2, executor.Requests.Count);
        Assert.Equal(executor.Requests[0].Context.ActionKey, executor.Requests[1].Context.ActionKey);
        Assert.Equal(
            DurableFileMutationIdentity.CreateActionKey("A.cs"),
            executor.Requests[0].Context.ActionKey);
        Assert.DoesNotContain(copyA, executor.Requests[0].Context.NodeKey, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(copyB, executor.Requests[1].Context.NodeKey, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ApplyPatchSet_InvalidSequentialManifest_DoesNotDispatchOrWrite()
    {
        var target = Path.Combine(_root, "A.cs");
        await File.WriteAllTextAsync(target, "before", new UTF8Encoding(false));
        var executor = new RecordingDurableFileMutationExecutor();
        var sut = CreateDurableSut(executor);
        await using var lease = new AlwaysActiveLease();
        var patches = new[]
        {
            UpdatePatch("first", "A.cs", "before", "middle"),
            UpdatePatch("second", "A.cs", "different-middle", "after")
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ApplyPatchSetAsync(
            CreatePatchSetRequest(_root, patches, SourceIntegrationMutationPhase.Apply),
            lease,
            CancellationToken.None));

        Assert.Empty(executor.Requests);
        Assert.Equal("before", await File.ReadAllTextAsync(target));
    }

    private PatchApplier CreateDurableSut(IDurableFileMutationExecutor executor)
    {
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] });
        return new PatchApplier(validator, executor);
    }

    private static PatchSetMutationRequest CreatePatchSetRequest(
        string projectPath,
        IReadOnlyList<CodePatch> patches,
        SourceIntegrationMutationPhase phase)
    {
        var context = SourceIntegrationDurableOperationContextFactory.Create(
            Guid.Parse("61111111-1111-1111-1111-111111111111"),
            Guid.Parse("62222222-2222-2222-2222-222222222222"),
            new string('e', 64),
            phase);
        return new PatchSetMutationRequest(context, projectPath, patches, ["**"], phase);
    }

    private static CodePatch UpdatePatch(
        string workItemId,
        string path,
        string before,
        string after) =>
        new()
        {
            WorkItemId = workItemId,
            AuthorRole = "test",
            Summary = "test update",
            Changes =
            [
                new FilePatch
                {
                    FilePath = path,
                    Operation = PatchOperation.Update,
                    OriginalContent = before,
                    OriginalContentHash = Hash(before),
                    NewContent = after
                }
            ]
        };

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed class RecordingDurableFileMutationExecutor : IDurableFileMutationExecutor
    {
        private int calls;

        public List<DurableFileMutationRequest> Requests { get; } = [];
        public Dictionary<string, DurableFileMutationResult> ResultsByPath { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public int? ThrowAfterApplyingCall { get; set; }

        public async Task<DurableFileMutationResult> ExecuteAsync(
            DurableFileMutationRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.MutationLease is not null)
                await request.MutationLease.EnsureActiveAsync(cancellationToken);
            Requests.Add(request);
            var currentCall = Interlocked.Increment(ref calls);
            var current = File.Exists(request.TargetPath)
                ? await File.ReadAllBytesAsync(request.TargetPath, cancellationToken)
                : null;
            var reconciled = Matches(current, request.AfterContent, request.AfterComparison);
            if (!reconciled)
            {
                if (!Matches(current, request.BeforeContent, request.BeforeComparison))
                    throw new InvalidOperationException("Recording executor observed an unknown file state.");
                if (request.AfterContent is null)
                {
                    File.Delete(request.TargetPath);
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(request.TargetPath)!);
                    await File.WriteAllBytesAsync(request.TargetPath, request.AfterContent, cancellationToken);
                }
            }

            var result = new DurableFileMutationResult(
                null,
                DurableFileMutationIdentity.ComputeRelativePathSha256(request.RelativePath),
                null,
                null,
                reconciled);
            ResultsByPath[request.RelativePath] = result;
            if (ThrowAfterApplyingCall == currentCall)
            {
                ThrowAfterApplyingCall = null;
                throw new IOException("Injected process exit after durable file mutation.");
            }

            return result;
        }

        private static bool Matches(
            byte[]? current,
            byte[]? expected,
            DurableFileContentComparison comparison)
        {
            if (current is null || expected is null) return current is null && expected is null;
            return comparison switch
            {
                DurableFileContentComparison.ExactBytes => current.AsSpan().SequenceEqual(expected),
                DurableFileContentComparison.BomAwareText => string.Equals(
                    TextContentHasher.Compute(current),
                    TextContentHasher.Compute(expected),
                    StringComparison.OrdinalIgnoreCase),
                _ => false
            };
        }
    }

    private sealed class AlwaysActiveLease : IProjectLockLease
    {
        public CancellationToken LeaseLostToken => CancellationToken.None;

        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FailOnEnsureLease(int failOnCall) : IProjectLockLease
    {
        private readonly CancellationTokenSource _lost = new();
        private int _ensureCalls;

        public CancellationToken LeaseLostToken => _lost.Token;

        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _ensureCalls) >= failOnCall)
            {
                _lost.Cancel();
                throw new ProjectLockLeaseLostException("Injected lease loss before atomic replace.");
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _lost.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}



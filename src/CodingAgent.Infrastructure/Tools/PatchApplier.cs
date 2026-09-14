using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.Infrastructure.Tools;

/// <summary>唯一具有真实写权限的组件；执行边界、哈希和事务回滚检查。</summary>
public sealed class PatchApplier : IPatchApplier
{
    private const string SourceIntegrationHandlerVersion = "source-integration-patch-set/v1";
    private static readonly Encoding PatchEncoding = new UTF8Encoding(false);
    private readonly int maxPatchPreparationBytes;
    private readonly int maxPatchFiles;
    private readonly int maxPatchSetPreparationBytes;
    private readonly int maxPatchSetChanges;
    private readonly IProjectPathValidator pathValidator;
    private readonly IDurableFileMutationExecutor? durableFileMutationExecutor;

    public PatchApplier(IProjectPathValidator pathValidator)
        : this(pathValidator, null)
    {
    }

    public PatchApplier(
        IProjectPathValidator pathValidator,
        IDurableFileMutationExecutor? durableFileMutationExecutor)
        : this(pathValidator, durableFileMutationExecutor, new AgentOptions())
    {
    }

    public PatchApplier(
        IProjectPathValidator pathValidator,
        IDurableFileMutationExecutor? durableFileMutationExecutor,
        AgentOptions options)
    {
        this.pathValidator = pathValidator;
        this.durableFileMutationExecutor = durableFileMutationExecutor;
        ArgumentNullException.ThrowIfNull(options);
        maxPatchPreparationBytes = options.MaxPatchPreparationBytes;
        maxPatchFiles = options.MaxPatchFiles;
        maxPatchSetPreparationBytes = options.MaxPatchSetPreparationBytes;
        maxPatchSetChanges = options.MaxPatchSetChanges;
    }

    public Task<PatchRollbackToken> ApplyAsync(
        string projectPath,
        CodePatch patch,
        IReadOnlyCollection<string> allowedPaths,
        CancellationToken cancellationToken) =>
        ApplyCoreAsync(projectPath, patch, allowedPaths, null, cancellationToken);

    public Task<PatchRollbackToken> ApplyAsync(
        string projectPath,
        CodePatch patch,
        IReadOnlyCollection<string> allowedPaths,
        IProjectLockLease mutationLease,
        CancellationToken cancellationToken) =>
        ApplyCoreAsync(projectPath, patch, allowedPaths, mutationLease, cancellationToken);

    public Task RollbackAsync(PatchRollbackToken token, CancellationToken cancellationToken) =>
        RollbackCoreAsync(token, null, cancellationToken);

    public Task RollbackAsync(
        PatchRollbackToken token,
        IProjectLockLease mutationLease,
        CancellationToken cancellationToken) =>
        RollbackCoreAsync(token, mutationLease, cancellationToken);

    public async Task ApplyPatchSetAsync(
        PatchSetMutationRequest request,
        IProjectLockLease mutationLease,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Context);
        ArgumentNullException.ThrowIfNull(request.Patches);
        ArgumentNullException.ThrowIfNull(request.AllowedPaths);
        ArgumentNullException.ThrowIfNull(mutationLease);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ProjectPath);
        if (request.AllowedPaths.Count == 0)
            throw new UnauthorizedAccessException("The patch set has no allowed write paths.");
        if (!Enum.IsDefined(request.Phase))
            throw new ArgumentOutOfRangeException(nameof(request), "Patch-set mutation phase is invalid.");

        // Admit and freeze the complete input before hashing, physical observation, or dispatch.
        // The compatibility path receives the same whole-set boundary, not only per-patch limits.
        var patches = PreparePatchSet(request.Patches, cancellationToken);
        // Authorize every admitted input before the first await, including later compatibility
        // patches and net no-ops. A lease callback cannot grant an initially denied operation.
        foreach (var patch in patches)
            EnsureInitialWriteScope(patch.Changes, request.AllowedPaths, cancellationToken);

        // Compatibility for direct unit construction. Production DI always supplies the durable executor.
        if (durableFileMutationExecutor is null)
        {
            foreach (var patch in patches)
            {
                await ApplyCoreAsync(
                    request.ProjectPath,
                    patch,
                    request.AllowedPaths,
                    mutationLease,
                    cancellationToken);
            }
            return;
        }

        var manifest = BuildManifest(patches);
        var planned = new List<PlannedMutation>(manifest.Count);
        foreach (var entry in manifest)
        {
            await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
            if (!GlobMatcher.IsMatch(entry.RelativePath, request.AllowedPaths))
            {
                throw new UnauthorizedAccessException(
                    $"File {entry.RelativePath} is outside the patch-set write scope.");
            }

            if (!entry.PreExists && !entry.PostExists)
                continue;

            var target = pathValidator.ResolveContainedPath(request.ProjectPath, entry.RelativePath);
            EnsureNoLinkTraversal(request.ProjectPath, target);
            planned.Add(new PlannedMutation(entry, target));
        }

        var beforeComparison = request.Phase == SourceIntegrationMutationPhase.Apply
            ? DurableFileContentComparison.BomAwareText
            : DurableFileContentComparison.ExactBytes;
        var afterComparison = request.Phase == SourceIntegrationMutationPhase.Apply
            ? DurableFileContentComparison.ExactBytes
            : DurableFileContentComparison.BomAwareText;

        // Validate the complete affected set before the first dispatch so unrelated drift does not
        // turn into a larger partial write. The durable executor repeats this check at every mutation.
        foreach (var mutation in planned)
        {
            await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
            await EnsureCurrentStateIsRecoverableAsync(
                mutation,
                beforeComparison,
                afterComparison,
                cancellationToken);
        }

        foreach (var mutation in planned)
        {
            await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
            var entry = mutation.Entry;
            await durableFileMutationExecutor.ExecuteAsync(
                new DurableFileMutationRequest(
                    request.Context.ForAction(DurableFileMutationIdentity.CreateActionKey(entry.RelativePath)),
                    mutation.TargetPath,
                    entry.RelativePath,
                    GetMutationKind(entry),
                    Encode(entry.PreExists, entry.PreContent),
                    Encode(entry.PostExists, entry.PostContent),
                    SourceIntegrationHandlerVersion,
                    DurableFileMutationContractVersions.ComparisonAwareOperationSchemaVersion,
                    DurableFileMutationContractVersions.ComparisonAwareReceiptSchemaVersion,
                    beforeComparison,
                    afterComparison,
                    DurableFileMutationNodeContracts.SourceIntegrationNodeType,
                    DurableFileMutationNodeContracts.SourceIntegrationNodeHandlerVersion,
                    DurableFileMutationNodeContracts.SourceIntegrationNodeSchemaVersion,
                    mutationLease),
                cancellationToken);
        }
    }

    private async Task<PatchRollbackToken> ApplyCoreAsync(
        string projectPath,
        CodePatch patch,
        IReadOnlyCollection<string> allowedPaths,
        IProjectLockLease? mutationLease,
        CancellationToken cancellationToken)
    {
        if (allowedPaths.Count == 0) throw new UnauthorizedAccessException("任务没有任何允许写入路径。");
        var (changes, budget) = PrepareOrdinaryPatch(patch, cancellationToken);
        EnsureInitialWriteScope(changes, allowedPaths, cancellationToken);
        var token = new PatchRollbackToken { ProjectPath = Path.GetFullPath(projectPath) };
        try
        {
            foreach (var change in changes)
            {
                await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
                var relative = NormalizeRelative(change.FilePath);
                if (!GlobMatcher.IsMatch(relative, allowedPaths))
                    throw new UnauthorizedAccessException($"文件 {relative} 超出工作项允许范围。允许范围：{string.Join(", ", allowedPaths)}");

                var target = pathValidator.ResolveContainedPath(projectPath, relative);
                EnsureNoLinkTraversal(projectPath, target);
                var exists = File.Exists(target);
                // Rejected operations never need a rollback snapshot. In particular, Create must
                // not read an already-existing large file just to report that it already exists.
                switch (change.Operation)
                {
                    case PatchOperation.Create when exists:
                        throw new IOException($"创建文件失败，目标已存在：{relative}");
                    case PatchOperation.Update when !exists:
                        throw new FileNotFoundException("更新文件失败，目标不存在。", relative);
                    case PatchOperation.Delete when !exists:
                        throw new FileNotFoundException("删除文件失败，目标不存在。", relative);
                    case PatchOperation.Create or PatchOperation.Update or PatchOperation.Delete:
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(change.Operation));
                }

                if (change.Operation != PatchOperation.Delete)
                {
                    if (change.NewContent is null)
                        throw new InvalidOperationException(change.Operation == PatchOperation.Create
                            ? $"创建文件缺少 NewContent：{relative}"
                            : $"更新文件缺少 NewContent：{relative}");
                    // Reserve exact encoded size before allocating the proposed byte array.
                    budget.Charge(PatchEncoding.GetByteCount(change.NewContent));
                }
                var existingBytes = exists
                    ? await BoundedFileObservation.ReadAsync(target, budget.Remaining, cancellationToken)
                    : null;
                if (exists)
                {
                    if (existingBytes is null) throw PreparationLimitExceeded();
                    budget.Charge(existingBytes.LongLength);
                }
                FileSnapshot applied;

                switch (change.Operation)
                {
                    case PatchOperation.Create:
                        if (exists) throw new IOException($"创建文件失败，目标已存在：{relative}");
                        if (change.NewContent is null) throw new InvalidOperationException($"创建文件缺少 NewContent：{relative}");
                        var createdBytes = PatchEncoding.GetBytes(change.NewContent);
                        applied = CreateAppliedSnapshot(relative, existingBytes, createdBytes);
                        await AtomicWriteBytesAsync(target, createdBytes, mutationLease, cancellationToken, overwrite: false);
                        break;
                    case PatchOperation.Update:
                        if (!exists) throw new FileNotFoundException("更新文件失败，目标不存在。", relative);
                        ValidateHash(relative, existingBytes!, change.OriginalContentHash);
                        if (change.NewContent is null) throw new InvalidOperationException($"更新文件缺少 NewContent：{relative}");
                        var updatedBytes = PatchEncoding.GetBytes(change.NewContent);
                        applied = CreateAppliedSnapshot(relative, existingBytes, updatedBytes);
                        await AtomicWriteBytesAsync(target, updatedBytes, mutationLease, cancellationToken);
                        break;
                    case PatchOperation.Delete:
                        if (!exists) throw new FileNotFoundException("删除文件失败，目标不存在。", relative);
                        ValidateHash(relative, existingBytes!, change.OriginalContentHash);
                        applied = CreateAppliedSnapshot(relative, existingBytes, null);
                        await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
                        File.Delete(target);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(change.Operation));
                }
                // Only completed mutations can authorize compensation; validation failures own no write.
                RecordAppliedSnapshot(token, applied);
            }
            return token;
        }
        catch (ProjectLockLeaseLostException)
        {
            // A stale worker must not perform compensating writes after it can no longer prove
            // mutation authority. Durable reconciliation owns the partial filesystem evidence.
            throw;
        }
        catch (OperationCanceledException exception) when (
            mutationLease?.LeaseLostToken.IsCancellationRequested == true)
        {
            throw new ProjectLockLeaseLostException(
                "Source mutation lease was lost while applying a patch; automatic rollback was suppressed.",
                exception);
        }
        catch (Exception exception)
        {
            try
            {
                await RollbackCoreAsync(token, mutationLease, CancellationToken.None);
            }
            catch (ProjectLockLeaseLostException leaseException)
            {
                throw new ProjectLockLeaseLostException(
                    "Source mutation authority was lost while compensating a failed patch; partial state was preserved for durable reconciliation.",
                    new AggregateException(exception, leaseException));
            }
            catch (Exception compensationException)
            {
                throw new AggregateException(
                    "Patch application failed and conditional compensation could not complete safely.",
                    exception, compensationException);
            }
            throw;
        }
    }

    private static void EnsureInitialWriteScope(
        IReadOnlyList<FilePatch> changes,
        IReadOnlyCollection<string> allowedPaths,
        CancellationToken cancellationToken)
    {
        // This is an additional entry check, not a replacement for the live post-await checks.
        // Retain those checks so narrowing/revoking the caller's scope is not silently ignored.
        foreach (var change in changes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = NormalizeRelative(change.FilePath);
            if (!GlobMatcher.IsMatch(relative, allowedPaths))
                throw new UnauthorizedAccessException("Patch input is outside the initial allowed write scope.");
        }
    }

    private IReadOnlyList<CodePatch> PreparePatchSet(
        IReadOnlyList<CodePatch> patches, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var maximumBytes = maxPatchSetPreparationBytes;
        var maximumChanges = maxPatchSetChanges;
        if (maximumBytes is < 1 or > AgentOptions.MaximumPatchSetPreparationBytes ||
            maximumChanges is < 1 or > AgentOptions.MaximumPatchSetChanges)
            throw PatchSetInputLimitExceeded();

        // Each valid patch has at least one change, so this also bounds the outer allocation.
        var patchCount = patches.Count;
        if (patchCount == 0)
            throw new ArgumentException("Patch set cannot be empty.", "request");
        if (patchCount < 0 || patchCount > maximumChanges)
            throw PatchSetInputLimitExceeded();

        long remainingBytes = maximumBytes;
        var remainingChanges = maximumChanges;
        var frozen = new CodePatch[patchCount];
        for (var patchIndex = 0; patchIndex < patchCount; patchIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var patch = patches[patchIndex] ??
                        throw new ArgumentException($"Patch set contains a null patch at index {patchIndex}.", nameof(patches));
            var inputs = patch.Changes;
            ArgumentNullException.ThrowIfNull(inputs);
            var changeCount = inputs.Count;
            if (changeCount == 0)
                throw new ArgumentException($"Patch {patchIndex} has no changes.", nameof(patches));
            if (changeCount > remainingChanges)
                throw PatchSetInputLimitExceeded();
            remainingChanges -= changeCount;
            var changes = new List<FilePatch>(changeCount);
            for (var changeIndex = 0; changeIndex < changeCount; changeIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var input = inputs[changeIndex] ?? throw new ArgumentException(
                    $"Patch {patchIndex} contains a null change at index {changeIndex}.", nameof(patches));
                // Only copied immutable strings may enter the admitted manifest. Copying a list of
                // mutable FilePatch references would let later caller edits bypass this admission.
                var change = new FilePatch
                {
                    FilePath = input.FilePath,
                    Operation = input.Operation,
                    OriginalContentHash = input.OriginalContentHash,
                    OriginalContent = input.OriginalContent,
                    NewContent = input.NewContent,
                    UnifiedDiff = input.UnifiedDiff,
                    Reason = input.Reason
                };
                Charge(2L * ((change.FilePath?.Length ?? 0) + (long)(change.OriginalContentHash?.Length ?? 0) +
                    (change.OriginalContent?.Length ?? 0) + (change.NewContent?.Length ?? 0) +
                    (change.UnifiedDiff?.Length ?? 0) + (change.Reason?.Length ?? 0)));
                if (change.OriginalContent is not null) Charge(PatchEncoding.GetByteCount(change.OriginalContent));
                if (change.NewContent is not null) Charge(PatchEncoding.GetByteCount(change.NewContent));
                changes.Add(change);
            }
            // Patch headers/commands are not consumed by either mutation path and are not copied.
            frozen[patchIndex] = new CodePatch { Changes = changes };
        }
        return frozen;

        void Charge(long bytes)
        {
            if (bytes < 0 || bytes > remainingBytes) throw PatchSetInputLimitExceeded();
            remainingBytes -= bytes;
        }
    }

    private static InvalidOperationException PatchSetInputLimitExceeded() => new(
        "Patch set exceeds the configured preparation input limit.");

    private (FilePatch[] Changes, PatchPreparationBudget Budget) PrepareOrdinaryPatch(
        CodePatch patch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(patch);
        var inputs = patch.Changes;
        ArgumentNullException.ThrowIfNull(inputs);
        var count = inputs.Count;
        var maximumBytes = maxPatchPreparationBytes;
        var maximumFiles = maxPatchFiles;
        if (maximumBytes is < 1 or > AgentOptions.MaximumPatchPreparationBytes ||
            maximumFiles is < 1 or > 100_000 || count > maximumFiles)
            throw PreparationLimitExceeded();

        var budget = new PatchPreparationBudget(maximumBytes);
        var changes = new FilePatch[count];
        for (var index = 0; index < changes.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var input = inputs[index];
            ArgumentNullException.ThrowIfNull(input);
            // Freeze references to immutable strings and the list shape before the first await.
            // Charging the copies prevents later caller mutations from bypassing admission.
            var change = new FilePatch
            {
                FilePath = input.FilePath,
                Operation = input.Operation,
                OriginalContentHash = input.OriginalContentHash,
                OriginalContent = input.OriginalContent,
                NewContent = input.NewContent,
                UnifiedDiff = input.UnifiedDiff,
                Reason = input.Reason
            };
            budget.Charge(2L * ((change.FilePath?.Length ?? 0) + (long)(change.OriginalContentHash?.Length ?? 0) +
                (change.OriginalContent?.Length ?? 0) + (change.NewContent?.Length ?? 0) +
                (change.UnifiedDiff?.Length ?? 0) + (change.Reason?.Length ?? 0)));
            changes[index] = change;
        }
        return (changes, budget);
    }

    private sealed class PatchPreparationBudget(long maximumBytes)
    {
        public long Remaining { get; private set; } = maximumBytes;
        public void Charge(long bytes)
        {
            if (bytes < 0 || bytes > Remaining) throw PreparationLimitExceeded();
            Remaining -= bytes;
        }
    }

    private static InvalidOperationException PreparationLimitExceeded() => new(
        "Patch application exceeds the configured preparation payload limit.");

    private static FileSnapshot CreateAppliedSnapshot(string relative, byte[]? before, byte[]? after) => new()
    {
        RelativePath = relative,
        Existed = before is not null,
        Content = before,
        AppliedExists = after is not null,
        AppliedLength = after?.LongLength ?? 0,
        AppliedContentSha256 = after is null ? null : Convert.ToHexString(SHA256.HashData(after))
    };

    private static void RecordAppliedSnapshot(PatchRollbackToken token, FileSnapshot applied)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var index = token.Snapshots.FindIndex(value => string.Equals(value.RelativePath, applied.RelativePath, comparison));
        if (index < 0)
        {
            token.Snapshots.Add(applied);
            return;
        }

        // A path can be edited repeatedly in one patch. Its compensation is the initial
        // before-state -> latest committed state pair, not a replay of intermediate snapshots.
        var original = token.Snapshots[index];
        token.Snapshots[index] = new FileSnapshot
        {
            RelativePath = original.RelativePath,
            Existed = original.Existed,
            Content = original.Content,
            AppliedExists = applied.AppliedExists,
            AppliedLength = applied.AppliedLength,
            AppliedContentSha256 = applied.AppliedContentSha256
        };
    }

    private async Task RollbackCoreAsync(
        PatchRollbackToken token,
        IProjectLockLease? mutationLease,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        cancellationToken.ThrowIfCancellationRequested();
        var projectPath = Path.GetFullPath(token.ProjectPath);
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var planned = new List<(FileSnapshot Snapshot, string Target)>();
        foreach (var snapshot in token.Snapshots.ToArray())
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            var relative = NormalizeRelative(snapshot.RelativePath);
            if (!seen.Add(relative) || snapshot.AppliedExists is null ||
                snapshot.Existed != (snapshot.Content is not null) ||
                snapshot.AppliedLength is < 0 or > int.MaxValue ||
                (snapshot.AppliedExists == false && (snapshot.AppliedLength != 0 || snapshot.AppliedContentSha256 is not null)) ||
                (snapshot.AppliedExists == true && (snapshot.AppliedContentSha256 is not { Length: 64 } hash ||
                    !hash.All(value => value is >= '0' and <= '9' or >= 'A' and <= 'F'))))
                throw RollbackConflict(relative);

            // Freeze caller-owned snapshot arrays before awaiting any authority or I/O.
            var frozen = new FileSnapshot
            {
                RelativePath = relative,
                Existed = snapshot.Existed,
                Content = snapshot.Content?.ToArray(),
                AppliedExists = snapshot.AppliedExists,
                AppliedLength = snapshot.AppliedLength,
                AppliedContentSha256 = snapshot.AppliedContentSha256
            };
            planned.Add((frozen, pathValidator.ResolveContainedPath(projectPath, relative)));
        }

        // No compensating write is allowed when the already-observed set contains a conflict.
        // This is not an atomic filesystem snapshot: each actual mutation rechecks again below.
        foreach (var (snapshot, target) in planned)
        {
            await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
            _ = await NeedsRollbackAsync(projectPath, target, snapshot, cancellationToken);
        }

        foreach (var (snapshot, target) in planned.AsEnumerable().Reverse())
        {
            await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
            if (!await NeedsRollbackAsync(projectPath, target, snapshot, cancellationToken)) continue;
            if (snapshot.Existed)
            {
                await AtomicWriteBytesAsync(target, snapshot.Content!, mutationLease, cancellationToken,
                    overwrite: snapshot.AppliedExists == true,
                    shouldWrite: token => NeedsRollbackAsync(projectPath, target, snapshot, token));
            }
            else
            {
                await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
                if (await NeedsRollbackAsync(projectPath, target, snapshot, cancellationToken)) File.Delete(target);
            }
        }
    }

    private static async Task<bool> NeedsRollbackAsync(
        string projectPath, string target, FileSnapshot snapshot, CancellationToken cancellationToken)
    {
        EnsureNoLinkTraversal(projectPath, target);
        byte[]? current;
        var exists = true;
        try
        {
            current = await BoundedFileObservation.ReadAsync(target,
                Math.Max(snapshot.Content?.LongLength ?? 0, snapshot.AppliedLength), cancellationToken);
        }
        catch (FileNotFoundException) { exists = false; current = null; }
        catch (DirectoryNotFoundException) { exists = false; current = null; }

        if (!exists)
        {
            if (!snapshot.Existed) return false;
            if (snapshot.AppliedExists == false) return true;
        }
        else if (current is not null)
        {
            if (snapshot.Existed && current.AsSpan().SequenceEqual(snapshot.Content)) return false;
            if (snapshot.AppliedExists == true && current.LongLength == snapshot.AppliedLength &&
                string.Equals(Convert.ToHexString(SHA256.HashData(current)), snapshot.AppliedContentSha256, StringComparison.Ordinal))
                return true;
        }
        // Oversized is present-but-conflicting, never the missing state.
        throw RollbackConflict(snapshot.RelativePath);
    }

    private static InvalidOperationException RollbackConflict(string relative) => new(
        "Patch compensation rejected unknown evidence or conflicting physical state. RelativePathSha256=" +
        DurableFileMutationIdentity.ComputeRelativePathSha256(relative));

    private static IReadOnlyList<PatchManifestEntry> BuildManifest(IReadOnlyList<CodePatch> patches)
    {
        var states = new Dictionary<string, MutablePatchState>(StringComparer.OrdinalIgnoreCase);
        for (var patchIndex = 0; patchIndex < patches.Count; patchIndex++)
        {
            var patch = patches[patchIndex] ??
                        throw new ArgumentException($"Patch set contains a null patch at index {patchIndex}.", nameof(patches));
            if (patch.Changes.Count == 0)
                throw new ArgumentException($"Patch {patchIndex} has no changes.", nameof(patches));

            for (var changeIndex = 0; changeIndex < patch.Changes.Count; changeIndex++)
            {
                var change = patch.Changes[changeIndex] ??
                             throw new ArgumentException(
                                 $"Patch {patchIndex} contains a null change at index {changeIndex}.",
                                 nameof(patches));
                var relative = NormalizeRelative(change.FilePath);
                var canonical = OperatingSystem.IsWindows()
                    ? relative.ToUpperInvariant()
                    : relative;
                if (!states.TryGetValue(canonical, out var state))
                {
                    state = change.Operation switch
                    {
                        PatchOperation.Create => new MutablePatchState(relative, false, null),
                        PatchOperation.Update or PatchOperation.Delete => new MutablePatchState(
                            relative,
                            true,
                            ValidateOriginalContentPayload(change, relative)),
                        _ => throw new ArgumentOutOfRangeException(
                            nameof(change.Operation), change.Operation, "Unknown patch operation.")
                    };
                    states.Add(canonical, state);
                }

                ApplyManifestChange(state, change, relative);
            }
        }

        return states
            .OrderBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => new PatchManifestEntry(
                item.Value.RelativePath,
                item.Value.PreExists,
                item.Value.PreContent,
                item.Value.CurrentExists,
                item.Value.CurrentContent))
            .ToArray();
    }

    private static void ApplyManifestChange(
        MutablePatchState state,
        FilePatch change,
        string relativePath)
    {
        switch (change.Operation)
        {
            case PatchOperation.Create:
                if (state.CurrentExists)
                    throw new InvalidOperationException($"Create targets an existing patch-set path: {relativePath}");
                if (change.OriginalContent is not null || change.OriginalContentHash is not null)
                    throw new InvalidOperationException($"Create carries original content evidence: {relativePath}");
                if (change.NewContent is null)
                    throw new InvalidOperationException($"Create is missing NewContent: {relativePath}");
                state.CurrentExists = true;
                state.CurrentContent = change.NewContent;
                break;

            case PatchOperation.Update:
                EnsureManifestCurrent(state, change, relativePath);
                if (change.NewContent is null)
                    throw new InvalidOperationException($"Update is missing NewContent: {relativePath}");
                state.CurrentContent = change.NewContent;
                break;

            case PatchOperation.Delete:
                EnsureManifestCurrent(state, change, relativePath);
                if (change.NewContent is not null)
                    throw new InvalidOperationException($"Delete carries NewContent: {relativePath}");
                state.CurrentExists = false;
                state.CurrentContent = null;
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(change.Operation), change.Operation, "Unknown patch operation.");
        }
    }

    private static void EnsureManifestCurrent(
        MutablePatchState state,
        FilePatch change,
        string relativePath)
    {
        if (!state.CurrentExists || state.CurrentContent is null)
            throw new InvalidOperationException($"Patch operation targets an absent patch-set path: {relativePath}");
        var supplied = ValidateOriginalContentPayload(change, relativePath);
        var suppliedHash = TextContentHasher.Compute(supplied);
        var currentHash = TextContentHasher.Compute(state.CurrentContent);
        if (!string.Equals(suppliedHash, currentHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Sequential patches disagree about original content for {relativePath}.");
        }
    }

    private static string ValidateOriginalContentPayload(FilePatch change, string relativePath)
    {
        if (change.OriginalContent is null || string.IsNullOrWhiteSpace(change.OriginalContentHash))
            throw new InvalidOperationException($"Update/delete lacks original content evidence: {relativePath}");
        var actual = TextContentHasher.Compute(change.OriginalContent);
        if (!string.Equals(actual, change.OriginalContentHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Original content hash does not match payload: {relativePath}");
        return change.OriginalContent;
    }

    private static async Task EnsureCurrentStateIsRecoverableAsync(
        PlannedMutation mutation,
        DurableFileContentComparison beforeComparison,
        DurableFileContentComparison afterComparison,
        CancellationToken cancellationToken)
    {
        if (Directory.Exists(mutation.TargetPath))
            throw new PatchSetStateConflictException(
                DurableFileMutationIdentity.ComputeRelativePathSha256(mutation.Entry.RelativePath));

        byte[]? current;
        try
        {
            if (File.Exists(mutation.TargetPath))
            {
                // Bound the read by either recoverable frozen state. BOM-aware comparisons
                // allow equivalent UTF8/16/32 encodings; byte comparisons retain exact length.
                var maximumBytes = Math.Max(
                    mutation.Entry.PreExists ? BoundedFileObservation.MaximumBytes(
                        Encoding.UTF8.GetByteCount(mutation.Entry.PreContent ?? string.Empty),
                        beforeComparison == DurableFileContentComparison.BomAwareText) : 0,
                    mutation.Entry.PostExists ? BoundedFileObservation.MaximumBytes(
                        Encoding.UTF8.GetByteCount(mutation.Entry.PostContent ?? string.Empty),
                        afterComparison == DurableFileContentComparison.BomAwareText) : 0);
                current = await BoundedFileObservation.ReadAsync(mutation.TargetPath, maximumBytes, cancellationToken);
                if (current is null)
                    throw new PatchSetStateConflictException(
                        DurableFileMutationIdentity.ComputeRelativePathSha256(mutation.Entry.RelativePath));
            }
            else current = null;
        }
        catch (FileNotFoundException)
        {
            current = null;
        }
        catch (DirectoryNotFoundException)
        {
            current = null;
        }

        if (Matches(
                current,
                mutation.Entry.PreExists,
                mutation.Entry.PreContent,
                beforeComparison) ||
            Matches(
                current,
                mutation.Entry.PostExists,
                mutation.Entry.PostContent,
                afterComparison))
        {
            return;
        }

        throw new PatchSetStateConflictException(
            DurableFileMutationIdentity.ComputeRelativePathSha256(mutation.Entry.RelativePath));
    }

    private static bool Matches(
        byte[]? current,
        bool expectedExists,
        string? expectedContent,
        DurableFileContentComparison comparison)
    {
        if (!expectedExists) return current is null;
        if (current is null || expectedContent is null) return false;
        return comparison switch
        {
            DurableFileContentComparison.ExactBytes =>
                current.AsSpan().SequenceEqual(new UTF8Encoding(false).GetBytes(expectedContent)),
            DurableFileContentComparison.BomAwareText =>
                string.Equals(
                    TextContentHasher.Compute(current),
                    TextContentHasher.Compute(expectedContent),
                    StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static DurableFileMutationKind GetMutationKind(PatchManifestEntry entry) =>
        (entry.PreExists, entry.PostExists) switch
        {
            (false, true) => DurableFileMutationKind.Create,
            (true, true) => DurableFileMutationKind.Update,
            (true, false) => DurableFileMutationKind.Delete,
            _ => throw new InvalidOperationException("A no-op patch manifest entry cannot be dispatched.")
        };

    private static byte[]? Encode(bool exists, string? content) =>
        exists ? new UTF8Encoding(false).GetBytes(content ?? string.Empty) : null;

    private static string NormalizeRelative(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (Path.IsPathRooted(path))
            throw new UnauthorizedAccessException("Patch paths must be relative.");
        var normalized = path.Replace('\\', '/').TrimStart('/');
        if (normalized.Length == 0 ||
            normalized.Length > DeveloperSessionCompletionArtifactProtocol.MaximumFilePathCharacters)
            throw new UnauthorizedAccessException("Patch path is empty or too long.");
        var segments = normalized.Split('/', StringSplitOptions.None);
        if (segments.Any(segment =>
                segment.Length == 0 || segment is "." or ".." ||
                segment.Contains('\0') || segment.Contains('\r') || segment.Contains('\n') ||
                segment.Contains(':')))
        {
            throw new UnauthorizedAccessException("Patch path contains an unsafe segment.");
        }
        return normalized;
    }

    private static void ValidateHash(string relative, byte[] bytes, string? expected)
    {
        if (string.IsNullOrWhiteSpace(expected))
            throw new InvalidOperationException($"更新或删除文件必须提供 OriginalContentHash：{relative}");
        // 与 ProjectIndexer 使用完全相同的 BOM 感知文本规范化策略。
        var actual = TextContentHasher.Compute(bytes);
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"文件在生成补丁后发生变化，拒绝覆盖：{relative}。Expected={expected}, Actual={actual}");
    }

    private static async Task AtomicWriteBytesAsync(
        string target,
        ReadOnlyMemory<byte> content,
        IProjectLockLease? mutationLease,
        CancellationToken cancellationToken,
        bool overwrite = true,
        Func<CancellationToken, Task<bool>>? shouldWrite = null)
    {
        var directory = Path.GetDirectoryName(target)!;
        await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
            await File.WriteAllBytesAsync(temp, content, cancellationToken);
            await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
            if (shouldWrite is not null && !await shouldWrite(cancellationToken)) return;
            File.Move(temp, target, overwrite);
        }
        finally
        {
            await DeleteOwnedTemporaryFileBestEffortAsync(temp, mutationLease);
        }
    }

    private static async Task DeleteOwnedTemporaryFileBestEffortAsync(
        string temp,
        IProjectLockLease? mutationLease)
    {
        if (!File.Exists(temp)) return;
        if (mutationLease?.LeaseLostToken.IsCancellationRequested == true) return;

        try
        {
            await EnsureMutationAuthorityAsync(mutationLease, CancellationToken.None);
            File.Delete(temp);
        }
        catch (ProjectLockLeaseLostException)
        {
            // Preserve the worker-owned temp file as evidence rather than writing after lease loss.
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static async ValueTask EnsureMutationAuthorityAsync(
        IProjectLockLease? mutationLease,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (mutationLease is not null)
            await mutationLease.EnsureActiveAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private sealed class MutablePatchState(string relativePath, bool exists, string? content)
    {
        public string RelativePath { get; } = relativePath;
        public bool PreExists { get; } = exists;
        public string? PreContent { get; } = content;
        public bool CurrentExists { get; set; } = exists;
        public string? CurrentContent { get; set; } = content;
    }

    private sealed record PatchManifestEntry(
        string RelativePath,
        bool PreExists,
        string? PreContent,
        bool PostExists,
        string? PostContent);

    private sealed record PlannedMutation(PatchManifestEntry Entry, string TargetPath);

    private static void EnsureNoLinkTraversal(string root, string target)
    {
        var relative = Path.GetRelativePath(root, target);
        var current = new DirectoryInfo(root);
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).SkipLast(1))
        {
            current = new DirectoryInfo(Path.Combine(current.FullName, segment));
            if (current.Exists && current.LinkTarget is not null)
                throw new UnauthorizedAccessException($"路径包含符号链接或目录连接点：{current.FullName}");
        }
    }
}

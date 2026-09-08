using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.Infrastructure.Execution;

/// <summary>
/// Executes create/update/delete as a conditional before-state to after-state transition. The SQL
/// journal receives only logical identities and digests; source bytes, plaintext paths, and random
/// physical workspace paths never cross the durable boundary.
/// </summary>
public sealed class DurableFileMutationExecutor(
    IDurableOperationStore operationStore,
    IAgentExecutionLeaseAccessor leaseAccessor) : IDurableFileMutationExecutor
{
    private const string ObservationType = "file.result";
    private const string ReceiptContractV1 = "file-result-receipt/v1";
    private const string ReceiptContractV2 = "file-result-receipt/v2";
    // A matching hash cannot authorize physical recovery from missing or ambiguous receipt fields.
    private static readonly JsonSerializerOptions ReceiptJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public async Task<DurableFileMutationResult> ExecuteAsync(
        DurableFileMutationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var contract = ValidateRequest(request);
        var targetPath = Path.GetFullPath(request.TargetPath);
        EnsureNoReparsePoints(targetPath);

        if (!operationStore.IsDurable)
        {
            var local = await ReconcilePhysicalStateAsync(
                targetPath,
                request.Mutation,
                contract.Before,
                contract.After,
                request.BeforeComparison,
                request.AfterComparison,
                request.MutationLease,
                cancellationToken);
            return CreateResult(null, contract, local.Reconciled);
        }

        var lease = leaseAccessor.Current ?? throw new DurableOperationLeaseRejectedException(
            "Durable file mutation requires the current fenced job lease.");
        ValidateLeaseIdentity(lease);
        ValidateDurableContract(request);
        cancellationToken.ThrowIfCancellationRequested();

        var definition = CreateDefinition(lease, request, contract);
        var snapshot = await operationStore.GetOrPrepareAsync(lease, definition, cancellationToken);
        ValidateSnapshotIdentity(snapshot, lease, definition);
        return await DispatchOrRecoverAsync(
            lease,
            snapshot,
            definition,
            request,
            contract,
            targetPath,
            cancellationToken);
    }

    private async Task<DurableFileMutationResult> DispatchOrRecoverAsync(
        AgentJournalExecutionLease lease,
        DurableOperationSnapshot snapshot,
        DurableOperationDefinition definition,
        DurableFileMutationRequest request,
        FileMutationContract contract,
        string targetPath,
        CancellationToken cancellationToken)
    {
        switch (snapshot.Status)
        {
            case DurableOperationStatus.Verified:
                _ = RestoreReceipt(snapshot, definition, request, contract);
                return await RestoreAndReconcileAsync(
                    snapshot,
                    definition,
                    request,
                    contract,
                    targetPath,
                    CancellationToken.None);
            case DurableOperationStatus.Observed:
                return await VerifyObservedAsync(
                    lease,
                    snapshot,
                    definition,
                    request,
                    contract,
                    targetPath,
                    CancellationToken.None);
            case DurableOperationStatus.ManualRecovery:
                throw UnknownDispatch(snapshot);
            case DurableOperationStatus.Failed:
                throw TerminalFailure(snapshot);
            case DurableOperationStatus.Dispatched:
                return await ReconcileDispatchedAsync(
                    lease,
                    snapshot,
                    definition,
                    request,
                    contract,
                    targetPath,
                    CancellationToken.None);
            case DurableOperationStatus.Prepared:
                break;
            default:
                throw new DurableOperationIntegrityException(
                    $"File operation {snapshot.OperationId} has unsupported status {snapshot.Status}.");
        }

        var authorization = await operationStore.AuthorizeDispatchAsync(
            lease,
            snapshot.OperationId,
            $"file://{snapshot.OperationId:N}",
            cancellationToken);
        snapshot = authorization.Snapshot;
        ValidateSnapshotIdentity(snapshot, lease, definition);

        if (authorization.DispatchGranted)
        {
            if (!authorization.DispatchOwnedByCurrentLease || snapshot.Status != DurableOperationStatus.Dispatched)
                throw new DurableOperationIntegrityException(
                    $"File operation {snapshot.OperationId} returned an invalid dispatch grant.");
            return await ReconcileDispatchedAsync(
                lease,
                snapshot,
                definition,
                request,
                contract,
                targetPath,
                CancellationToken.None);
        }

        return snapshot.Status switch
        {
            DurableOperationStatus.Verified => await RestoreAndReconcileAsync(
                snapshot, definition, request, contract, targetPath, CancellationToken.None),
            DurableOperationStatus.Observed => await VerifyObservedAsync(
                lease, snapshot, definition, request, contract, targetPath, CancellationToken.None),
            DurableOperationStatus.Dispatched => await ReconcileDispatchedAsync(
                lease, snapshot, definition, request, contract, targetPath, CancellationToken.None),
            DurableOperationStatus.ManualRecovery => throw UnknownDispatch(snapshot),
            DurableOperationStatus.Failed => throw TerminalFailure(snapshot),
            _ => throw new DurableOperationIntegrityException(
                $"File operation {snapshot.OperationId} denied dispatch from unsupported status {snapshot.Status}.")
        };
    }

    private async Task<DurableFileMutationResult> ReconcileDispatchedAsync(
        AgentJournalExecutionLease lease,
        DurableOperationSnapshot snapshot,
        DurableOperationDefinition definition,
        DurableFileMutationRequest request,
        FileMutationContract contract,
        string targetPath,
        CancellationToken settlementToken)
    {
        ValidateExternalIdentity(snapshot);
        PhysicalReconciliation reconciliation;
        try
        {
            reconciliation = await ReconcilePhysicalStateAsync(
                targetPath,
                request.Mutation,
                contract.Before,
                contract.After,
                request.BeforeComparison,
                request.AfterComparison,
                request.MutationLease,
                settlementToken);
        }
        catch (ProjectLockLeaseLostException)
        {
            throw;
        }
        catch (FileMutationStateConflictException)
        {
            var manual = await operationStore.MarkManualRecoveryAsync(
                lease,
                snapshot.OperationId,
                "file_state_conflict",
                "current_state_matches_neither_before_nor_after",
                settlementToken);
            ValidateSnapshotIdentity(manual, lease, definition);
            if (manual.Status != DurableOperationStatus.ManualRecovery)
                throw new DurableOperationIntegrityException(
                    $"File operation {snapshot.OperationId} did not enter ManualRecovery after a state conflict.");
            throw new DurableOperationUnknownDispatchException(
                $"File operation {snapshot.OperationId} found an ambiguous physical state and requires manual recovery.");
        }
        catch (Exception ex) when (ex is not DurableOperationException)
        {
            await TryMarkUnknownAsync(
                lease,
                snapshot.OperationId,
                "file_mutation_failed_after_dispatch",
                settlementToken);
            throw new DurableOperationUnknownDispatchException(
                $"File operation {snapshot.OperationId} failed after dispatch authorization; its physical outcome requires recovery.",
                ex);
        }

        var receiptJson = CreateReceiptJson(definition, request, contract);
        if (receiptJson.Length > DurableOperationPayloadLimits.MaximumReceiptCharacters)
        {
            await TryMarkUnknownAsync(lease, snapshot.OperationId, "file_receipt_too_large", settlementToken);
            throw new DurableOperationUnknownDispatchException(
                $"File operation {snapshot.OperationId} produced an oversized durable receipt.");
        }

        var receiptHash = ComputeSha256(Encoding.UTF8.GetBytes(receiptJson));
        try
        {
            snapshot = await operationStore.ObserveAsync(
                lease,
                snapshot.OperationId,
                ObservationType,
                receiptJson,
                receiptHash,
                request.ReceiptSchemaVersion,
                settlementToken);
        }
        catch (Exception ex)
        {
            await TryMarkUnknownAsync(
                lease,
                snapshot.OperationId,
                "file_result_checkpoint_failed",
                settlementToken);
            throw new DurableOperationUnknownDispatchException(
                $"File operation {snapshot.OperationId} completed, but its result checkpoint failed; blind replay is forbidden.",
                ex);
        }

        ValidateSnapshotIdentity(snapshot, lease, definition);
        var verified = await VerifyObservedAsync(
            lease,
            snapshot,
            definition,
            request,
            contract,
            targetPath,
            settlementToken);
        return verified with { ReconciledExistingState = reconciliation.Reconciled };
    }

    private async Task<DurableFileMutationResult> VerifyObservedAsync(
        AgentJournalExecutionLease lease,
        DurableOperationSnapshot snapshot,
        DurableOperationDefinition definition,
        DurableFileMutationRequest request,
        FileMutationContract contract,
        string targetPath,
        CancellationToken settlementToken)
    {
        _ = RestoreReceipt(snapshot, definition, request, contract);
        PhysicalReconciliation reconciliation;
        try
        {
            reconciliation = await ReconcilePhysicalStateAsync(
                targetPath,
                request.Mutation,
                contract.Before,
                contract.After,
                request.BeforeComparison,
                request.AfterComparison,
                request.MutationLease,
                settlementToken);
        }
        catch (FileMutationStateConflictException ex)
        {
            throw new DurableOperationIntegrityException(
                $"Observed file operation {snapshot.OperationId} no longer matches its frozen before/after states.", ex);
        }

        var verified = await operationStore.VerifyAsync(
            lease,
            snapshot.OperationId,
            snapshot.ReceiptHash!,
            settlementToken);
        ValidateSnapshotIdentity(verified, lease, definition);
        if (verified.Status != DurableOperationStatus.Verified)
            throw new DurableOperationIntegrityException(
                $"File operation {snapshot.OperationId} did not enter Verified after receipt verification.");
        return CreateResult(snapshot.OperationId, contract, reconciliation.Reconciled);
    }

    private static async Task<DurableFileMutationResult> RestoreAndReconcileAsync(
        DurableOperationSnapshot snapshot,
        DurableOperationDefinition definition,
        DurableFileMutationRequest request,
        FileMutationContract contract,
        string targetPath,
        CancellationToken settlementToken)
    {
        _ = RestoreReceipt(snapshot, definition, request, contract);
        PhysicalReconciliation reconciliation;
        try
        {
            reconciliation = await ReconcilePhysicalStateAsync(
                targetPath,
                request.Mutation,
                contract.Before,
                contract.After,
                request.BeforeComparison,
                request.AfterComparison,
                request.MutationLease,
                settlementToken);
        }
        catch (FileMutationStateConflictException ex)
        {
            throw new DurableOperationIntegrityException(
                $"Verified file operation {snapshot.OperationId} cannot be materialized because the physical state matches neither before nor after.",
                ex);
        }

        return CreateResult(snapshot.OperationId, contract, reconciliation.Reconciled);
    }

    private static async Task<PhysicalReconciliation> ReconcilePhysicalStateAsync(
        string targetPath,
        DurableFileMutationKind mutation,
        FileContentState expectedBefore,
        FileContentState expectedAfter,
        DurableFileContentComparison beforeComparison,
        DurableFileContentComparison afterComparison,
        IProjectLockLease? mutationLease,
        CancellationToken cancellationToken)
    {
        await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
        var current = await ReadStateAsync(targetPath,
            MaximumObservationBytes(expectedBefore, expectedAfter, beforeComparison, afterComparison), cancellationToken);
        if (StatesEqual(current, expectedAfter, afterComparison))
            return new PhysicalReconciliation(true);
        if (!StatesEqual(current, expectedBefore, beforeComparison))
            throw new FileMutationStateConflictException();

        await ApplyMutationAsync(
            targetPath,
            mutation,
            expectedBefore,
            expectedAfter,
            beforeComparison,
            afterComparison,
            mutationLease,
            cancellationToken);
        await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
        var verified = await ReadStateAsync(targetPath,
            MaximumObservationBytes(expectedBefore, expectedAfter, beforeComparison, afterComparison), cancellationToken);
        if (!StatesEqual(verified, expectedAfter, afterComparison))
            throw new DurableOperationIntegrityException(
                "File mutation completed without producing the frozen after-state digest.");
        return new PhysicalReconciliation(false);
    }

    private static async Task ApplyMutationAsync(
        string targetPath,
        DurableFileMutationKind mutation,
        FileContentState expectedBefore,
        FileContentState expectedAfter,
        DurableFileContentComparison beforeComparison,
        DurableFileContentComparison afterComparison,
        IProjectLockLease? mutationLease,
        CancellationToken cancellationToken)
    {
        await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
        var latest = await ReadStateAsync(targetPath,
            MaximumObservationBytes(expectedBefore, expectedAfter, beforeComparison, afterComparison), cancellationToken);
        if (StatesEqual(latest, expectedAfter, afterComparison)) return;
        if (!StatesEqual(latest, expectedBefore, beforeComparison))
            throw new FileMutationStateConflictException();

        switch (mutation)
        {
            case DurableFileMutationKind.Create:
                await AtomicWriteAsync(
                    targetPath,
                    expectedBefore,
                    expectedAfter,
                    beforeComparison,
                    afterComparison,
                    overwrite: false,
                    preserveMetadata: false,
                    mutationLease,
                    cancellationToken);
                break;
            case DurableFileMutationKind.Update:
                await AtomicWriteAsync(
                    targetPath,
                    expectedBefore,
                    expectedAfter,
                    beforeComparison,
                    afterComparison,
                    overwrite: true,
                    preserveMetadata: true,
                    mutationLease,
                    cancellationToken);
                break;
            case DurableFileMutationKind.Delete:
                await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
                File.Delete(targetPath);
                break;
            default:
                throw new DurableOperationIntegrityException($"Unsupported file mutation kind {mutation}.");
        }
    }

    private static async Task AtomicWriteAsync(
        string targetPath,
        FileContentState expectedBefore,
        FileContentState expectedAfter,
        DurableFileContentComparison beforeComparison,
        DurableFileContentComparison afterComparison,
        bool overwrite,
        bool preserveMetadata,
        IProjectLockLease? mutationLease,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(targetPath) ??
                        throw new DurableOperationIntegrityException("File mutation target has no parent directory.");
        await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
        Directory.CreateDirectory(directory);
        EnsureNoReparsePoints(directory);

        FileAttributes? attributes = null;
        UnixFileMode? unixMode = null;
        if (preserveMetadata && File.Exists(targetPath))
        {
            attributes = File.GetAttributes(targetPath);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                unixMode = File.GetUnixFileMode(targetPath);
        }

        var tempPath = Path.Combine(
            directory,
            $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.agent-tmp");
        try
        {
            await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
            await using (var stream = new FileStream(
                             tempPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(expectedAfter.Content!, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
            var latest = await ReadStateAsync(targetPath,
            MaximumObservationBytes(expectedBefore, expectedAfter, beforeComparison, afterComparison), cancellationToken);
            if (StatesEqual(latest, expectedAfter, afterComparison)) return;
            if (!StatesEqual(latest, expectedBefore, beforeComparison))
                throw new FileMutationStateConflictException();

            await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
            File.Move(tempPath, targetPath, overwrite);
            await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
            if (attributes.HasValue) File.SetAttributes(targetPath, attributes.Value);
            if (unixMode.HasValue && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
                File.SetUnixFileMode(targetPath, unixMode.Value);
        }
        finally
        {
            await DeleteOwnedTemporaryFileBestEffortAsync(tempPath, mutationLease);
        }
    }

    private static async Task DeleteOwnedTemporaryFileBestEffortAsync(
        string tempPath,
        IProjectLockLease? mutationLease)
    {
        if (!File.Exists(tempPath) || mutationLease?.LeaseLostToken.IsCancellationRequested == true)
            return;

        try
        {
            await EnsureMutationAuthorityAsync(mutationLease, CancellationToken.None);
            File.Delete(tempPath);
        }
        catch (ProjectLockLeaseLostException)
        {
            // Preserve the worker-owned temp file as recovery evidence after fencing loss.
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

    private static long MaximumObservationBytes(
        FileContentState before,
        FileContentState after,
        DurableFileContentComparison beforeComparison,
        DurableFileContentComparison afterComparison) => Math.Max(
            before.Exists ? BoundedFileObservation.MaximumBytes(before.Length, beforeComparison == DurableFileContentComparison.BomAwareText) : 0,
            after.Exists ? BoundedFileObservation.MaximumBytes(after.Length, afterComparison == DurableFileContentComparison.BomAwareText) : 0);

    private static async Task<FileContentState> ReadStateAsync(
        string targetPath,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(targetPath)) return FileContentState.Missing;
        EnsureNoReparsePoints(targetPath);
        try
        {
            var content = await BoundedFileObservation.ReadAsync(targetPath, maximumBytes, cancellationToken);
            // A too-large physical state cannot equal either frozen candidate. Keep it distinct
            // from Missing so every existing conflict/post-write-integrity route remains intact.
            return content is null ? FileContentState.Oversized : FileContentState.FromContent(content);
        }
        catch (FileNotFoundException)
        {
            return FileContentState.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            return FileContentState.Missing;
        }
    }

    private static void EnsureNoReparsePoints(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new DurableOperationIntegrityException(
                        "Durable file mutation refuses reparse-point or symbolic-link paths.");
            }
            catch (FileNotFoundException)
            {
                // Continue with the nearest existing parent.
            }
            catch (DirectoryNotFoundException)
            {
                // Continue with the nearest existing parent.
            }

            var parent = Directory.GetParent(current)?.FullName;
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal)) break;
            current = parent;
        }
    }

    private static DurableOperationDefinition CreateDefinition(
        AgentJournalExecutionLease lease,
        DurableFileMutationRequest request,
        FileMutationContract contract)
    {
        var node = OperationIdentity.CreateNode(
            OperationIdentity.CreateRunAttempt(lease.JobId, lease.AttemptNo),
            request.Context.NodeKey);
        var workspaceId = request.Context.WorkspaceId!.Value;
        var workspaceGeneration = request.Context.WorkspaceGeneration!.Value;
        var workingDirectoryIdentity = NormalizeComponent(
            request.Context.WorkingDirectoryIdentity,
            nameof(request.Context.WorkingDirectoryIdentity));
        var environment = new FileMutationEnvironmentFingerprint(
            workingDirectoryIdentity,
            GetFilesystemBackend());
        var verification = new FileMutationVerificationContract(
            GetReceiptContract(request.ReceiptSchemaVersion),
            request.ReceiptSchemaVersion);
        object semanticInput = request.OperationSchemaVersion == DurableFileMutationContractVersions.OperationSchemaVersion
            ? new FileMutationSemanticInputV1(
                workspaceId,
                workspaceGeneration,
                contract.RelativePathSha256,
                (byte)request.Mutation,
                contract.Before.Exists,
                contract.BeforeDigest,
                contract.Before.Length,
                contract.After.Exists,
                contract.AfterDigest,
                contract.After.Length)
            : new FileMutationSemanticInputV2(
                workspaceId,
                workspaceGeneration,
                contract.RelativePathSha256,
                (byte)request.Mutation,
                contract.Before.Exists,
                contract.BeforeDigest,
                contract.Before.Length,
                (byte)request.BeforeComparison,
                contract.After.Exists,
                contract.AfterDigest,
                contract.After.Length,
                (byte)request.AfterComparison);
        var envelope = new OperationInputEnvelope(
            GetActionType(request.Mutation),
            request.HandlerVersion,
            semanticInput,
            environment,
            verification);
        var prepared = OperationIdentity.CreateOperation(
            node,
            request.Context.ActionKey,
            envelope);
        var nodeInputHash = OperationIdentity.ComputeInputHash(new OperationInputEnvelope(
            request.NodeType,
            request.NodeHandlerVersion,
            new FileMutationNodeSemanticInput(
                node.NodeKey,
                workingDirectoryIdentity,
                workspaceId,
                workspaceGeneration),
            environment,
            verification));

        return new DurableOperationDefinition(
            prepared.OperationId,
            prepared.Node.NodeExecutionId,
            prepared.Node.NodeKey,
            nodeInputHash,
            request.NodeType,
            request.NodeHandlerVersion,
            request.NodeSchemaVersion,
            prepared.ActionKey,
            prepared.ActionType,
            DurableReplayClass.VerifyThenRetry,
            prepared.Input.InputHash,
            request.HandlerVersion,
            request.OperationSchemaVersion,
            request.ReceiptSchemaVersion);
    }

    private static FileMutationContract ValidateRequest(DurableFileMutationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request.Context);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TargetPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RelativePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.HandlerVersion);
        _ = NormalizeComponent(request.Context.NodeKey, nameof(request.Context.NodeKey));
        _ = NormalizeComponent(request.Context.ActionKey, nameof(request.Context.ActionKey));
        _ = NormalizeComponent(
            request.Context.WorkingDirectoryIdentity,
            nameof(request.Context.WorkingDirectoryIdentity));
        _ = NormalizeComponent(request.HandlerVersion, nameof(request.HandlerVersion));
        _ = NormalizeComponent(request.NodeType, nameof(request.NodeType));
        _ = NormalizeComponent(request.NodeHandlerVersion, nameof(request.NodeHandlerVersion));
        if (!Enum.IsDefined(request.Mutation))
            throw new ArgumentOutOfRangeException(nameof(request), "File mutation kind is invalid.");
        if (!Enum.IsDefined(request.BeforeComparison) || !Enum.IsDefined(request.AfterComparison))
            throw new ArgumentOutOfRangeException(nameof(request), "File content comparison mode is invalid.");
        if (request.OperationSchemaVersion <= 0 || request.ReceiptSchemaVersion <= 0 ||
            request.NodeSchemaVersion <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "File mutation schema versions must be positive.");
        }

        var before = request.BeforeContent is null
            ? FileContentState.Missing
            : FileContentState.FromContent(request.BeforeContent);
        var after = request.AfterContent is null
            ? FileContentState.Missing
            : FileContentState.FromContent(request.AfterContent);
        // A missing semantic digest denotes malformed text, never an admissible text identity.
        // Reject frozen semantic inputs before any physical mutation or durable journal access.
        if ((before.Exists && request.BeforeComparison == DurableFileContentComparison.BomAwareText && before.TextSha256 is null) ||
            (after.Exists && request.AfterComparison == DurableFileContentComparison.BomAwareText && after.TextSha256 is null))
        {
            throw new InvalidDataException(TextContentHasher.InvalidUnicodeMessage);
        }

        var validShape = request.Mutation switch
        {
            DurableFileMutationKind.Create => !before.Exists && after.Exists,
            DurableFileMutationKind.Update => before.Exists && after.Exists,
            DurableFileMutationKind.Delete => before.Exists && !after.Exists,
            _ => false
        };
        if (!validShape)
            throw new ArgumentException(
                "File mutation before/after existence does not match create/update/delete semantics.",
                nameof(request));

        var relativePathSha256 = DurableFileMutationIdentity.ComputeRelativePathSha256(request.RelativePath);
        var expectedActionKey = $"mutate/{relativePathSha256}";
        if (!string.Equals(request.Context.ActionKey, expectedActionKey, StringComparison.Ordinal))
            throw new DurableOperationDeterminismException(
                "File mutation ActionKey does not match the canonical relative-path digest.");
        return new FileMutationContract(
            relativePathSha256,
            before,
            after,
            request.BeforeComparison,
            request.AfterComparison);
    }

    private static void ValidateDurableContract(DurableFileMutationRequest request)
    {
        if (!request.Context.HasWorkspaceIncarnation ||
            request.Context.WorkspaceId is not Guid workspaceId ||
            request.Context.WorkspaceGeneration is not Guid workspaceGeneration ||
            workspaceId == Guid.Empty || workspaceGeneration == Guid.Empty)
        {
            throw new DurableOperationIntegrityException(
                "Durable file mutation requires a non-empty WorkspaceId and WorkspaceGeneration.");
        }

        var isLegacyExactContract =
            request.OperationSchemaVersion == DurableFileMutationContractVersions.OperationSchemaVersion &&
            request.ReceiptSchemaVersion == DurableFileMutationContractVersions.ReceiptSchemaVersion &&
            request.BeforeComparison == DurableFileContentComparison.ExactBytes &&
            request.AfterComparison == DurableFileContentComparison.ExactBytes;
        var isComparisonAwareContract =
            request.OperationSchemaVersion == DurableFileMutationContractVersions.ComparisonAwareOperationSchemaVersion &&
            request.ReceiptSchemaVersion == DurableFileMutationContractVersions.ComparisonAwareReceiptSchemaVersion;
        if (!isLegacyExactContract && !isComparisonAwareContract)
        {
            throw new DurableOperationIntegrityException(
                "Durable file mutation requires either the legacy exact-byte v1 contract or the comparison-aware v2 contract.");
        }
    }

    private static void ValidateLeaseIdentity(AgentJournalExecutionLease lease)
    {
        var expectedRunAttemptId = OperationIdentity.CreateRunAttemptId(lease.JobId, lease.AttemptNo);
        var expectedRunId = OperationIdentity.CreateRunId(lease.JobId, lease.AttemptNo);
        if (lease.RunAttemptId != expectedRunAttemptId || lease.RunId != expectedRunId)
            throw new DurableOperationIntegrityException(
                $"Durable file lease identity does not match job {lease.JobId} attempt {lease.AttemptNo}.");
    }

    private static void ValidateSnapshotIdentity(
        DurableOperationSnapshot snapshot,
        AgentJournalExecutionLease lease,
        DurableOperationDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.OperationId != definition.OperationId ||
            snapshot.RunAttemptId != lease.RunAttemptId ||
            snapshot.NodeExecutionId != definition.NodeExecutionId ||
            !string.Equals(snapshot.NodeKey, definition.NodeKey, StringComparison.Ordinal) ||
            !string.Equals(snapshot.ActionKey, definition.ActionKey, StringComparison.Ordinal) ||
            !string.Equals(snapshot.InputHash, definition.InputHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new DurableOperationIntegrityException(
                $"File operation {definition.OperationId} was loaded with a conflicting logical identity.");
        }

        if (snapshot.ReplayClass != DurableReplayClass.VerifyThenRetry)
            throw new DurableOperationDeterminismException(
                $"File operation {definition.OperationId} replay policy changed after preparation.");
        if (snapshot.DispatchCount is < 0 or > 1)
            throw new DurableOperationIntegrityException(
                $"File operation {definition.OperationId} contains invalid dispatch count {snapshot.DispatchCount}.");
        if (snapshot.Status is DurableOperationStatus.Dispatched or DurableOperationStatus.Observed or
            DurableOperationStatus.Verified or DurableOperationStatus.ManualRecovery)
        {
            ValidateExternalIdentity(snapshot);
        }
    }

    private static void ValidateExternalIdentity(DurableOperationSnapshot snapshot)
    {
        var expected = $"file://{snapshot.OperationId:N}";
        if (!string.Equals(snapshot.ExternalIdentity, expected, StringComparison.Ordinal))
            throw new DurableOperationIntegrityException(
                $"File operation {snapshot.OperationId} has a conflicting external identity.");
    }

    private static string CreateReceiptJson(
        DurableOperationDefinition definition,
        DurableFileMutationRequest request,
        FileMutationContract contract)
    {
        var common = new FileMutationReceiptData(
            request.ReceiptSchemaVersion,
            definition.OperationId,
            definition.InputHash,
            request.Context.WorkspaceId!.Value,
            request.Context.WorkspaceGeneration!.Value,
            contract.RelativePathSha256,
            (byte)request.Mutation,
            contract.Before.Exists,
            contract.BeforeDigest,
            contract.Before.Length,
            (byte)request.BeforeComparison,
            contract.After.Exists,
            contract.AfterDigest,
            contract.After.Length,
            (byte)request.AfterComparison,
            GetFilesystemBackend());

        return request.ReceiptSchemaVersion switch
        {
            DurableFileMutationContractVersions.ReceiptSchemaVersion =>
                CanonicalJsonV1.Serialize(new FileMutationReceiptV1(
                    common.SchemaVersion,
                    common.OperationId,
                    common.InputHash,
                    common.WorkspaceId,
                    common.WorkspaceGeneration,
                    common.RelativePathSha256,
                    common.Mutation,
                    common.BeforeExists,
                    common.BeforeSha256,
                    common.BeforeLength,
                    common.AfterExists,
                    common.AfterSha256,
                    common.AfterLength,
                    common.FilesystemBackend)),
            DurableFileMutationContractVersions.ComparisonAwareReceiptSchemaVersion =>
                CanonicalJsonV1.Serialize(new FileMutationReceiptV2(
                    common.SchemaVersion,
                    common.OperationId,
                    common.InputHash,
                    common.WorkspaceId,
                    common.WorkspaceGeneration,
                    common.RelativePathSha256,
                    common.Mutation,
                    common.BeforeExists,
                    common.BeforeSha256,
                    common.BeforeLength,
                    common.BeforeComparison,
                    common.AfterExists,
                    common.AfterSha256,
                    common.AfterLength,
                    common.AfterComparison,
                    common.FilesystemBackend)),
            _ => throw new DurableOperationIntegrityException(
                $"Unsupported file receipt schema {request.ReceiptSchemaVersion}.")
        };
    }

    private static FileMutationReceiptData RestoreReceipt(
        DurableOperationSnapshot snapshot,
        DurableOperationDefinition definition,
        DurableFileMutationRequest request,
        FileMutationContract contract)
    {
        if (string.IsNullOrEmpty(snapshot.ReceiptJson) ||
            string.IsNullOrEmpty(snapshot.ReceiptHash) ||
            snapshot.ReceiptSchemaVersion is null)
        {
            throw new DurableOperationIntegrityException(
                $"File operation {snapshot.OperationId} is {snapshot.Status} without a durable receipt.");
        }
        if (snapshot.ReceiptJson.Length > DurableOperationPayloadLimits.MaximumReceiptCharacters)
            throw new DurableOperationIntegrityException(
                $"File operation {snapshot.OperationId} contains an oversized durable receipt.");

        var actualHash = ComputeSha256(Encoding.UTF8.GetBytes(snapshot.ReceiptJson));
        if (!IsSha256(snapshot.ReceiptHash) ||
            !CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(actualHash),
                Convert.FromHexString(snapshot.ReceiptHash)))
        {
            throw new DurableOperationIntegrityException(
                $"File operation {snapshot.OperationId} receipt hash does not match its payload.");
        }

        FileMutationReceiptData receipt;
        try
        {
            receipt = request.ReceiptSchemaVersion switch
            {
                DurableFileMutationContractVersions.ReceiptSchemaVersion =>
                    ToReceiptData(JsonSerializer.Deserialize<FileMutationReceiptV1>(snapshot.ReceiptJson, ReceiptJsonOptions) ??
                                  throw new JsonException("Receipt JSON was null.")),
                DurableFileMutationContractVersions.ComparisonAwareReceiptSchemaVersion =>
                    ToReceiptData(JsonSerializer.Deserialize<FileMutationReceiptV2>(snapshot.ReceiptJson, ReceiptJsonOptions) ??
                                  throw new JsonException("Receipt JSON was null.")),
                _ => throw new JsonException("Unsupported receipt schema.")
            };
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new DurableOperationIntegrityException(
                $"File operation {snapshot.OperationId} receipt could not be parsed.", ex);
        }

        if (snapshot.ReceiptSchemaVersion != request.ReceiptSchemaVersion ||
            receipt.SchemaVersion != request.ReceiptSchemaVersion ||
            receipt.OperationId != definition.OperationId ||
            !string.Equals(receipt.InputHash, definition.InputHash, StringComparison.OrdinalIgnoreCase) ||
            receipt.WorkspaceId != request.Context.WorkspaceId ||
            receipt.WorkspaceGeneration != request.Context.WorkspaceGeneration ||
            !string.Equals(receipt.RelativePathSha256, contract.RelativePathSha256, StringComparison.OrdinalIgnoreCase) ||
            receipt.Mutation != (byte)request.Mutation ||
            receipt.BeforeExists != contract.Before.Exists ||
            !DigestEquals(receipt.BeforeSha256, contract.BeforeDigest) ||
            receipt.BeforeLength != contract.Before.Length ||
            receipt.BeforeComparison != (byte)request.BeforeComparison ||
            receipt.AfterExists != contract.After.Exists ||
            !DigestEquals(receipt.AfterSha256, contract.AfterDigest) ||
            receipt.AfterLength != contract.After.Length ||
            receipt.AfterComparison != (byte)request.AfterComparison ||
            !string.Equals(receipt.FilesystemBackend, GetFilesystemBackend(), StringComparison.Ordinal))
        {
            throw new DurableOperationIntegrityException(
                $"File operation {snapshot.OperationId} receipt identity or schema does not match the frozen mutation contract.");
        }

        ValidateStateMetadata(receipt.BeforeExists, receipt.BeforeSha256, receipt.BeforeLength, "before");
        ValidateStateMetadata(receipt.AfterExists, receipt.AfterSha256, receipt.AfterLength, "after");
        return receipt;
    }

    private static FileMutationReceiptData ToReceiptData(FileMutationReceiptV1 receipt) => new(
        receipt.SchemaVersion,
        receipt.OperationId,
        receipt.InputHash,
        receipt.WorkspaceId,
        receipt.WorkspaceGeneration,
        receipt.RelativePathSha256,
        receipt.Mutation,
        receipt.BeforeExists,
        receipt.BeforeSha256,
        receipt.BeforeLength,
        (byte)DurableFileContentComparison.ExactBytes,
        receipt.AfterExists,
        receipt.AfterSha256,
        receipt.AfterLength,
        (byte)DurableFileContentComparison.ExactBytes,
        receipt.FilesystemBackend);

    private static FileMutationReceiptData ToReceiptData(FileMutationReceiptV2 receipt) => new(
        receipt.SchemaVersion,
        receipt.OperationId,
        receipt.InputHash,
        receipt.WorkspaceId,
        receipt.WorkspaceGeneration,
        receipt.RelativePathSha256,
        receipt.Mutation,
        receipt.BeforeExists,
        receipt.BeforeSha256,
        receipt.BeforeLength,
        receipt.BeforeComparison,
        receipt.AfterExists,
        receipt.AfterSha256,
        receipt.AfterLength,
        receipt.AfterComparison,
        receipt.FilesystemBackend);

    private static void ValidateStateMetadata(bool exists, string? sha256, long length, string label)
    {
        if (exists)
        {
            if (length < 0 || sha256 is null || !IsSha256(sha256))
                throw new DurableOperationIntegrityException(
                    $"File receipt contains invalid {label}-state metadata.");
        }
        else if (sha256 is not null || length != 0)
        {
            throw new DurableOperationIntegrityException(
                $"File receipt contains invalid missing {label}-state metadata.");
        }
    }

    private async Task TryMarkUnknownAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        string errorCode,
        CancellationToken cancellationToken)
    {
        try
        {
            await operationStore.MarkManualRecoveryAsync(
                lease,
                operationId,
                "unknown_dispatch",
                errorCode,
                cancellationToken.IsCancellationRequested ? CancellationToken.None : cancellationToken);
        }
        catch
        {
            // Preserve the original unknown-dispatch error. Recovery will inspect the frozen file state.
        }
    }

    private static DurableFileMutationResult CreateResult(
        Guid? operationId,
        FileMutationContract contract,
        bool reconciled) =>
        new(
            operationId,
            contract.RelativePathSha256,
            contract.BeforeDigest,
            contract.AfterDigest,
            reconciled);

    private static DurableOperationUnknownDispatchException UnknownDispatch(DurableOperationSnapshot snapshot) =>
        new($"File operation {snapshot.OperationId} is in manual recovery ({snapshot.ErrorCode ?? "unknown"}).");

    private static DurableOperationException TerminalFailure(DurableOperationSnapshot snapshot) =>
        new($"File operation {snapshot.OperationId} is terminally failed ({snapshot.ErrorCode ?? "unknown"}).");

    private static string GetReceiptContract(short schemaVersion) => schemaVersion switch
    {
        DurableFileMutationContractVersions.ReceiptSchemaVersion => ReceiptContractV1,
        DurableFileMutationContractVersions.ComparisonAwareReceiptSchemaVersion => ReceiptContractV2,
        _ => throw new DurableOperationIntegrityException($"Unsupported file receipt schema {schemaVersion}.")
    };

    private static string GetActionType(DurableFileMutationKind mutation) => mutation switch
    {
        DurableFileMutationKind.Create => "file/create",
        DurableFileMutationKind.Update => "file/update",
        DurableFileMutationKind.Delete => "file/delete",
        _ => throw new DurableOperationIntegrityException($"Unsupported file mutation kind {mutation}.")
    };

    private static string GetFilesystemBackend() =>
        OperatingSystem.IsWindows() ? "host-filesystem/windows/v1" :
        OperatingSystem.IsLinux() ? "host-filesystem/linux/v1" :
        OperatingSystem.IsMacOS() ? "host-filesystem/macos/v1" :
        "host-filesystem/unknown/v1";

    private static bool StatesEqual(
        FileContentState left,
        FileContentState right,
        DurableFileContentComparison comparison)
    {
        if (left.Exists != right.Exists) return false;
        if (!left.Exists) return true;
        return comparison switch
        {
            DurableFileContentComparison.ExactBytes =>
                left.Length == right.Length && DigestEquals(left.ExactSha256, right.ExactSha256),
            DurableFileContentComparison.BomAwareText =>
                left.TextSha256 is not null && right.TextSha256 is not null &&
                DigestEquals(left.TextSha256, right.TextSha256),
            _ => false
        };
    }

    private static bool DigestEquals(string? left, string? right)
    {
        if (left is null || right is null) return left is null && right is null;
        if (!IsSha256(left) || !IsSha256(right)) return false;
        return CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(left),
            Convert.FromHexString(right));
    }

    private static string ComputeSha256(byte[] content) =>
        Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static string NormalizeComponent(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Normalize(NormalizationForm.FormC)
            .Trim();
        if (normalized.Length == 0 || normalized.Contains('\0') || normalized.Contains('\n'))
            throw new ArgumentException(
                "Identity components cannot be empty or contain NUL/line breaks.",
                parameterName);
        return normalized;
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(char.IsAsciiHexDigit);

    private sealed record FileMutationContract(
        string RelativePathSha256,
        FileContentState Before,
        FileContentState After,
        DurableFileContentComparison BeforeComparison,
        DurableFileContentComparison AfterComparison)
    {
        public string? BeforeDigest => Before.GetDigest(BeforeComparison);
        public string? AfterDigest => After.GetDigest(AfterComparison);
    }

    private sealed record FileContentState(
        bool Exists,
        byte[]? Content,
        string? ExactSha256,
        string? TextSha256,
        long Length)
    {
        public static FileContentState Missing { get; } = new(false, null, null, null, 0);
        public static FileContentState Oversized { get; } = new(true, null, null, null, -1);

        public static FileContentState FromContent(byte[] content)
        {
            ArgumentNullException.ThrowIfNull(content);
            var copy = content.ToArray();
            return new FileContentState(
                true,
                copy,
                ComputeSha256(copy),
                TextContentHasher.TryCompute(copy, out var textHash) ? textHash?.ToLowerInvariant() : null,
                copy.LongLength);
        }

        public string? GetDigest(DurableFileContentComparison comparison) => comparison switch
        {
            DurableFileContentComparison.ExactBytes => ExactSha256,
            DurableFileContentComparison.BomAwareText => TextSha256,
            _ => null
        };
    }

    private sealed record PhysicalReconciliation(bool Reconciled);
    private sealed class FileMutationStateConflictException : Exception;

    private sealed record FileMutationSemanticInputV1(
        Guid WorkspaceId,
        Guid WorkspaceGeneration,
        string RelativePathSha256,
        byte Mutation,
        bool BeforeExists,
        string? BeforeSha256,
        long BeforeLength,
        bool AfterExists,
        string? AfterSha256,
        long AfterLength);

    private sealed record FileMutationSemanticInputV2(
        Guid WorkspaceId,
        Guid WorkspaceGeneration,
        string RelativePathSha256,
        byte Mutation,
        bool BeforeExists,
        string? BeforeSha256,
        long BeforeLength,
        byte BeforeComparison,
        bool AfterExists,
        string? AfterSha256,
        long AfterLength,
        byte AfterComparison);

    private sealed record FileMutationEnvironmentFingerprint(
        string WorkingDirectoryIdentity,
        string FilesystemBackend);

    private sealed record FileMutationVerificationContract(string ContractId, short SchemaVersion);

    private sealed record FileMutationNodeSemanticInput(
        string NodeKey,
        string WorkingDirectoryIdentity,
        Guid WorkspaceId,
        Guid WorkspaceGeneration);

    private sealed record FileMutationReceiptData(
        short SchemaVersion,
        Guid OperationId,
        string InputHash,
        Guid WorkspaceId,
        Guid WorkspaceGeneration,
        string RelativePathSha256,
        byte Mutation,
        bool BeforeExists,
        string? BeforeSha256,
        long BeforeLength,
        byte BeforeComparison,
        bool AfterExists,
        string? AfterSha256,
        long AfterLength,
        byte AfterComparison,
        string FilesystemBackend);

    private sealed record FileMutationReceiptV1(
        short SchemaVersion,
        Guid OperationId,
        string InputHash,
        Guid WorkspaceId,
        Guid WorkspaceGeneration,
        string RelativePathSha256,
        byte Mutation,
        bool BeforeExists,
        string? BeforeSha256,
        long BeforeLength,
        bool AfterExists,
        string? AfterSha256,
        long AfterLength,
        string FilesystemBackend);

    private sealed record FileMutationReceiptV2(
        short SchemaVersion,
        Guid OperationId,
        string InputHash,
        Guid WorkspaceId,
        Guid WorkspaceGeneration,
        string RelativePathSha256,
        byte Mutation,
        bool BeforeExists,
        string? BeforeSha256,
        long BeforeLength,
        byte BeforeComparison,
        bool AfterExists,
        string? AfterSha256,
        long AfterLength,
        byte AfterComparison,
        string FilesystemBackend);
}

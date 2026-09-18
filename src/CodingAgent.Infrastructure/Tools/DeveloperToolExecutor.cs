using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Utilities;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Workspaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.Infrastructure.Tools;

/// <summary>在一次性会话副本中执行固定的开发工具集合；模型从不提供可执行文件或任意命令参数。</summary>
public sealed class DeveloperToolExecutor : IDeveloperToolExecutor
{
    private const string FileMutationHandlerVersion = DeveloperToolSessionContractProtocol.FileMutationHandlerVersion;
    private const string ParentBaselineDriftReason = "parent-baseline-drift";
    private const string MaterializedBaselineMismatchReason = "materialized-baseline-mismatch";
    private readonly IProjectPathValidator pathValidator;
    private readonly IDotnetTool dotnetTool;
    private readonly AgentOptions options;
    private readonly int maxCommandOutputLength;
    private readonly bool requireAuthenticatedDeveloperVerificationBeforeFinish;
    private readonly IDurableOperationStore commandOperationStore;
    private readonly IAgentExecutionLeaseAccessor executionLeaseAccessor;
    private readonly IDurableFileMutationExecutor fileMutationExecutor;
    private readonly IDeveloperSessionCheckpointStore sessionCheckpointStore;
    private readonly IDeveloperSessionStepStore sessionStepStore;
    private readonly IDeveloperSessionBaselineFingerprintProvider baselineFingerprintProvider;
    private readonly IDeveloperSessionWorkspaceCleanup sessionWorkspaceCleanup;
    private readonly IWorkspaceFingerprintProvider workspaceFingerprintProvider;
    private readonly IDeveloperReceiptAuthenticator receiptAuthenticator;

    public DeveloperToolExecutor(
        IProjectPathValidator pathValidator,
        IDotnetTool dotnetTool,
        AgentOptions options,
        IDurableOperationStore? commandOperationStore = null,
        IAgentExecutionLeaseAccessor? executionLeaseAccessor = null,
        IDurableFileMutationExecutor? durableFileMutationExecutor = null,
        IDeveloperSessionCheckpointStore? sessionCheckpointStore = null,
        IDeveloperSessionStepStore? sessionStepStore = null,
        IDeveloperSessionBaselineFingerprintProvider? baselineFingerprintProvider = null,
        IDeveloperSessionWorkspaceCleanup? sessionWorkspaceCleanup = null,
        IWorkspaceFingerprintProvider? workspaceFingerprintProvider = null,
        IDeveloperReceiptAuthenticator? receiptAuthenticator = null)
    {
        this.pathValidator = pathValidator;
        this.dotnetTool = dotnetTool;
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        options.ValidateCommandExecutionPolicy();
        maxCommandOutputLength = options.MaxCommandOutputLength;
        requireAuthenticatedDeveloperVerificationBeforeFinish =
            options.RequireAuthenticatedDeveloperVerificationBeforeFinish;
        this.commandOperationStore = commandOperationStore ?? DisabledDurableOperationStore.Instance;
        this.executionLeaseAccessor = executionLeaseAccessor ?? new AgentExecutionLeaseAccessor();
        fileMutationExecutor = durableFileMutationExecutor ?? new DurableFileMutationExecutor(
            this.commandOperationStore,
            this.executionLeaseAccessor);
        this.sessionCheckpointStore = sessionCheckpointStore ??
            DisabledDeveloperSessionCheckpointStore.Instance;
        this.sessionStepStore = sessionStepStore ??
            this.sessionCheckpointStore as IDeveloperSessionStepStore ??
            DisabledDeveloperSessionStepStore.Instance;
        this.baselineFingerprintProvider = baselineFingerprintProvider ??
            new DeveloperSessionBaselineFingerprintProvider(options);
        this.sessionWorkspaceCleanup = sessionWorkspaceCleanup ?? new DeveloperSessionWorkspaceCleanup(
            options,
            new DeveloperSessionCleanupOptions(),
            NullLogger<DeveloperSessionWorkspaceCleanup>.Instance);
        this.workspaceFingerprintProvider = workspaceFingerprintProvider ?? new WorkspaceFingerprintProvider();
        this.receiptAuthenticator = receiptAuthenticator ?? DisabledDeveloperReceiptAuthenticator.Instance;
    }

    public async Task<DeveloperToolSession> OpenAsync(
        DeveloperContext context,
        CancellationToken cancellationToken)
    {
        // Capture before the first callback/await, including completed-checkpoint recovery.
        var authority = DeveloperToolExecutionAuthority.Capture(context);
        var source = Path.GetFullPath(authority.ProjectIndex.ProjectPath);
        var toolSessionContract = DeveloperToolSessionContractProtocol.Current;
        var checkpointManaged = sessionCheckpointStore.IsDurabilityEnabled &&
            authority.CommandWorkspace is not null;
        DeveloperSessionCheckpointSnapshot? checkpoint = null;
        AgentJournalExecutionLease? lease = null;
        string? parentBaseline = null;

        if (checkpointManaged)
        {
            var workspace = authority.CommandWorkspace!;
            if (!workspace.HasParentWorkspaceIncarnation || workspace.NodeKeyHash is null)
                throw new DeveloperSessionCheckpointException(
                    "Durable Developer session checkpointing requires the frozen parent workspace identity and node-key hash.");
            lease = executionLeaseAccessor.Current ??
                throw new DeveloperSessionCheckpointException(
                    "Durable Developer session checkpointing requires the current fenced execution lease.");

            checkpoint = await sessionCheckpointStore.GetExistingAsync(
                lease,
                workspace.WorkspaceId,
                workspace.WorkspaceGeneration,
                cancellationToken);
            if (checkpoint?.State == DeveloperSessionCheckpointState.Completed)
                return CreateRecoveredSession(context, authority, checkpoint);
            ThrowIfTerminalCheckpoint(checkpoint, workspace.WorkspaceId);
            if (checkpoint is not null)
                DeveloperToolSessionContractProtocol.EnsureExactMatch(
                    checkpoint.Definition.ToolSessionContract,
                    toolSessionContract);

            if (!sessionStepStore.IsDurabilityEnabled)
                throw new DeveloperSessionCheckpointException(
                    "Durable Developer session checkpointing requires the fenced step journal.");
            parentBaseline = await baselineFingerprintProvider.ComputeAsync(source, cancellationToken);
            var definition = CreateCheckpointDefinition(lease, workspace, parentBaseline);
            try
            {
                checkpoint = await sessionCheckpointStore.GetOrCreateAsync(
                    lease,
                    definition,
                    cancellationToken);
                DeveloperToolSessionContractProtocol.EnsureExactMatch(
                    checkpoint.Definition.ToolSessionContract,
                    toolSessionContract);
            }
            catch (DeveloperSessionBaselineDriftException)
            {
                await sessionCheckpointStore.MarkManualRecoveryAsync(
                    lease,
                    workspace.WorkspaceId,
                    workspace.WorkspaceGeneration,
                    ParentBaselineDriftReason,
                    cancellationToken);
                throw;
            }

            if (checkpoint.State == DeveloperSessionCheckpointState.Completed)
                return CreateRecoveredSession(context, authority, checkpoint);
            ThrowIfTerminalCheckpoint(checkpoint, workspace.WorkspaceId);
        }

        var managedRoot = Path.IsPathRooted(options.WorkspaceRoot)
            ? Path.GetFullPath(options.WorkspaceRoot)
            : Path.GetFullPath(Path.Combine(Path.GetTempPath(), "CodingAgent", options.WorkspaceRoot));
        var root = Path.Combine(managedRoot, "developer-sessions", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await CopyDirectoryAsync(source, root, cancellationToken);
            if (checkpointManaged)
            {
                var materializedFingerprint = await baselineFingerprintProvider.ComputeAsync(
                    root,
                    cancellationToken);
                var currentParentFingerprint = await baselineFingerprintProvider.ComputeAsync(
                    source,
                    cancellationToken);
                if (!string.Equals(parentBaseline, materializedFingerprint, StringComparison.Ordinal) ||
                    !string.Equals(parentBaseline, currentParentFingerprint, StringComparison.Ordinal))
                {
                    await sessionCheckpointStore.MarkManualRecoveryAsync(
                        lease!,
                        authority.CommandWorkspace!.WorkspaceId,
                        authority.CommandWorkspace.WorkspaceGeneration,
                        MaterializedBaselineMismatchReason,
                        cancellationToken);
                    throw new DeveloperSessionCheckpointException(
                        "Developer parent workspace changed while materializing the isolated session copy.");
                }

                checkpoint = await sessionCheckpointStore.MarkMaterializedAsync(
                    lease!,
                    authority.CommandWorkspace!.WorkspaceId,
                    authority.CommandWorkspace.WorkspaceGeneration,
                    cancellationToken);
                DeveloperToolSessionContractProtocol.EnsureExactMatch(
                    checkpoint.Definition.ToolSessionContract,
                    toolSessionContract);
                if (checkpoint.State == DeveloperSessionCheckpointState.ManualRecovery)
                    throw new DeveloperSessionCheckpointException(
                        "Developer session entered manual recovery before materialization could commit.");
            }

            var expectedWorkspaceSnapshot = await workspaceFingerprintProvider.ComputeAsync(
                root,
                cancellationToken);
            var session = new DeveloperToolSession(context, authority)
            {
                SourcePath = source,
                WorkingPath = root,
                DurableCheckpointManaged = checkpointManaged,
                DurableStepJournalManaged = checkpointManaged,
                ToolSessionContract = toolSessionContract,
                DurableSessionId = checkpointManaged ? authority.CommandWorkspace!.WorkspaceId : null,
                DurableSessionGeneration = checkpointManaged
                    ? authority.CommandWorkspace!.WorkspaceGeneration
                    : null,
                DurableIdentitySha256 = checkpointManaged
                    ? DeveloperToolSessionContractProtocol.CreateIdentitySha256(
                        authority.CommandWorkspace!.WorkspaceId,
                        authority.CommandWorkspace.WorkspaceGeneration,
                        toolSessionContract)
                    : null,
                OwnsPhysicalWorkspace = true,
                ExpectedWorkspaceSnapshotSha256 = expectedWorkspaceSnapshot
            };
            session.WorkspaceSnapshotState.ObserveView(session.ExpectedWorkspaceSnapshotSha256);
            session.WorkspaceSnapshotState.EnsureIntact();
            return session;
        }
        catch (Exception openFailure)
        {
            try
            {
                await sessionWorkspaceCleanup.CleanupAsync(root, CancellationToken.None);
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException(
                    "Developer session materialization failed and cleanup custody could not be established.",
                    openFailure,
                    cleanupFailure);
            }
            throw;
        }
    }

    private static DeveloperToolSession CreateRecoveredSession(
        DeveloperContext context,
        DeveloperToolExecutionAuthority authority,
        DeveloperSessionCheckpointSnapshot checkpoint)
    {
        var artifact = checkpoint.CompletionArtifact ??
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Completed Developer session is missing its immutable patch artifact.");
        var patch = DeveloperSessionCompletionArtifactProtocol.Deserialize(artifact);
        if (!string.Equals(patch.WorkItemId, authority.WorkItemId, StringComparison.Ordinal) ||
            !string.Equals(patch.AuthorRole, authority.AuthorRole, StringComparison.Ordinal))
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Recovered Developer patch identity does not match the current work item.");
        var contract = checkpoint.Definition.ToolSessionContract;
        if (contract is not null)
            DeveloperToolSessionContractProtocol.Validate(contract);
        return new DeveloperToolSession(context, authority)
        {
            DurableCheckpointManaged = true,
            DurableStepJournalManaged = false,
            ToolSessionContract = contract,
            DurableSessionId = checkpoint.Definition.SessionId,
            DurableSessionGeneration = checkpoint.Definition.SessionGeneration,
            DurableIdentitySha256 = contract is null
                ? null
                : DeveloperToolSessionContractProtocol.CreateIdentitySha256(
                    checkpoint.Definition.SessionId,
                    checkpoint.Definition.SessionGeneration,
                    contract),
            OwnsPhysicalWorkspace = false,
            RecoveredPatch = patch
        };
    }

    private static void ThrowIfTerminalCheckpoint(
        DeveloperSessionCheckpointSnapshot? checkpoint,
        Guid sessionId)
    {
        if (checkpoint?.State == DeveloperSessionCheckpointState.ManualRecovery)
            throw new DeveloperSessionCheckpointException(
                $"Developer session {sessionId:D} is frozen for manual recovery: " +
                $"{checkpoint.ManualRecoveryReason ?? "unspecified"}.");
        if (checkpoint?.State == DeveloperSessionCheckpointState.Aborted)
            throw new DeveloperSessionCheckpointException(
                $"Developer session {sessionId:D} is terminally aborted: " +
                $"{checkpoint.TerminationReason ?? "unspecified"}.");
    }

    public Task<IReadOnlyList<DeveloperSessionStepSnapshot>> LoadStepsAsync(
        DeveloperToolSession session,
        CancellationToken cancellationToken)
    {
        if (!session.DurableStepJournalManaged)
            return Task.FromResult<IReadOnlyList<DeveloperSessionStepSnapshot>>([]);
        var (lease, workspace) = GetStepJournalContext(session);
        return sessionStepStore.GetStepsAsync(
            lease,
            workspace.WorkspaceId,
            workspace.WorkspaceGeneration,
            cancellationToken);
    }

    public Task<DeveloperSessionStepSnapshot> PrepareStepAsync(
        DeveloperToolSession session,
        DeveloperSessionStepDefinition definition,
        CancellationToken cancellationToken)
    {
        if (!session.DurableStepJournalManaged)
            throw new DeveloperSessionStepException(
                "Developer session is not managed by the durable step journal.");
        var (lease, workspace) = GetStepJournalContext(session);
        ValidateStepIdentity(workspace, definition.SessionId, definition.SessionGeneration);
        return sessionStepStore.PrepareStepAsync(lease, definition, cancellationToken);
    }

    public Task<DeveloperSessionStepSnapshot> CompleteStepAsync(
        DeveloperToolSession session,
        DeveloperSessionStepCompletion completion,
        CancellationToken cancellationToken)
    {
        if (!session.DurableStepJournalManaged)
            throw new DeveloperSessionStepException(
                "Developer session is not managed by the durable step journal.");
        var (lease, workspace) = GetStepJournalContext(session);
        ValidateStepIdentity(workspace, completion.SessionId, completion.SessionGeneration);
        return sessionStepStore.CompleteStepAsync(lease, completion, cancellationToken);
    }

    public Task<DeveloperObservation> ExecuteAsync(
        DeveloperToolSession session,
        DeveloperAction action,
        CancellationToken cancellationToken) =>
        ExecuteAsync(session, action, null, cancellationToken);

    public async Task<DeveloperObservation> ExecuteAsync(
        DeveloperToolSession session,
        DeveloperAction action,
        DurableOperationContext? durableOperation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (action is BuildAction or TestAction or ApplyTextEditsAction or GetDiffAction)
            ValidateDurableOperation(session, durableOperation, action);
        if (action is not AbortAction && session.HasRecoveredPatch)
        {
            session.EnsureRecoveredPatchUnchanged();
            throw new DeveloperSessionCheckpointException(
                "Completed Developer recovery cannot re-enter tool execution.");
        }
        if (action is not AbortAction) EnsureSessionStateAllowedForModel(session);

        // Retain inherited cancellation, durable/session denial, count and payload precedence.
        // Admit metadata before making an owned copy; never clone an oversized edit graph.
        EditPreparationBudget? preparationBudget = null;
        if (action is ApplyTextEditsAction edits)
        {
            if (edits.Edits.Count == 0) throw new InvalidOperationException("ApplyTextEdits 至少需要一个编辑。");
            preparationBudget = CreatePreparationBudget(edits);
        }
        var actionSnapshot = DeveloperToolActionSnapshot.Capture(action);
        action = actionSnapshot.Value;
        void EnsureActionUnchanged()
        {
            cancellationToken.ThrowIfCancellationRequested();
            actionSnapshot.EnsureUnchanged();
        }
        EnsureActionUnchanged();

        var observation = action switch
        {
            SearchTextAction value => await SearchAsync(session, value, EnsureActionUnchanged, cancellationToken),
            ListFilesAction value => await ListFilesAsync(session, value, cancellationToken),
            ReadFileAction value => await ReadFileAsync(session, value.FilePath, null, null, EnsureActionUnchanged, cancellationToken),
            ReadFileRangeAction value => await ReadFileAsync(session, value.FilePath, value.StartLine, value.EndLine, EnsureActionUnchanged, cancellationToken),
            FindSymbolAction value => FindSymbol(session, value),
            FindReferencesAction value => FindReferences(session, value),
            InspectProjectAction value => InspectProject(session, value),
            ApplyTextEditsAction value => await ApplyEditsAsync(session, value, durableOperation, preparationBudget!, EnsureActionUnchanged, cancellationToken),
            GetDiffAction => await GetDiffAsync(session, durableOperation, EnsureActionUnchanged, cancellationToken),
            BuildAction => await RunBuildAsync(session, durableOperation, EnsureActionUnchanged, cancellationToken),
            TestAction value => await RunTestAsync(session, value, durableOperation, EnsureActionUnchanged, cancellationToken),
            FinishAction => Observation(action, true, false, "Finish 请求已验证。", BuildCombinedDiff(session)),
            AbortAction value => Observation(action, false, false, value.Message, string.Empty),
            _ => throw new InvalidOperationException($"不支持的 DeveloperAction：{action.GetType().Name}")
        };
        // Check only successful returns, outside signing fallback and primary-error paths.
        cancellationToken.ThrowIfCancellationRequested();
        if (action is not AbortAction) EnsureSessionStateAllowedForModel(session);
        EnsureActionUnchanged();
        return observation;
    }

    public async Task<CodePatch> CreatePatchAsync(
        DeveloperToolSession session,
        string summary,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Completion already owns its summary and payload. Export a fresh detached copy without
        // requiring a physical workspace, command receipt, new lease, or second completion write.
        if (session.HasRecoveredPatch) return session.CaptureRecoveredPatchForReturn()!;
        EnsureSessionStateAllowedForModel(session);
        var patch = new CodePatch
        {
            WorkItemId = session.ExecutionAuthority.WorkItemId,
            AuthorRole = session.ExecutionAuthority.AuthorRole,
            Summary = summary,
            Changes = session.ChangeState.CaptureChanges()
        };
        if (session.DurableCheckpointManaged)
        {
            var workspace = session.ExecutionAuthority.CommandWorkspace ??
                throw new DeveloperSessionCheckpointException(
                    "Checkpoint-managed Developer session lost its logical workspace identity.");
            var lease = executionLeaseAccessor.Current ??
                throw new DeveloperSessionCheckpointException(
                    "Checkpoint-managed Developer session completion requires the current fenced execution lease.");
            var artifact = DeveloperSessionCompletionArtifactProtocol.Create(patch);
            var completed = await sessionCheckpointStore.MarkCompletedAsync(
                lease,
                workspace.WorkspaceId,
                workspace.WorkspaceGeneration,
                artifact,
                cancellationToken);
            if (completed.State != DeveloperSessionCheckpointState.Completed ||
                completed.CompletionArtifact is null)
                throw new DeveloperSessionCompletionArtifactIntegrityException(
                    "Developer session completion did not commit its immutable patch artifact.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSessionStateAllowedForModel(session);
        return patch;
    }

    public async Task MarkAbortedAsync(
        DeveloperToolSession session,
        string reasonCode,
        CancellationToken cancellationToken)
    {
        if (!session.DurableCheckpointManaged) return;
        var workspace = session.ExecutionAuthority.CommandWorkspace ??
            throw new DeveloperSessionCheckpointException(
                "Checkpoint-managed Developer session lost its logical workspace identity.");
        var lease = executionLeaseAccessor.Current ??
            throw new DeveloperSessionCheckpointException(
                "Checkpoint-managed Developer session abort requires the current fenced execution lease.");
        var checkpoint = await sessionCheckpointStore.MarkAbortedAsync(
            lease,
            workspace.WorkspaceId,
            workspace.WorkspaceGeneration,
            reasonCode,
            cancellationToken);
        if (checkpoint.State != DeveloperSessionCheckpointState.Aborted)
            throw new DeveloperSessionCheckpointException(
                "Developer session abort did not commit a terminal checkpoint.");
    }

    public Task CloseAsync(DeveloperToolSession session, CancellationToken cancellationToken) =>
        session.OwnsPhysicalWorkspace
            ? sessionWorkspaceCleanup.CleanupAsync(session.WorkingPath, cancellationToken)
            : Task.CompletedTask;

    private async Task<DeveloperObservation> SearchAsync(DeveloperToolSession session, SearchTextAction action, Action ensureActionUnchanged, CancellationToken cancellationToken)
    {
        var query = action.Query;
        var matches = new List<string>();
        foreach (var file in EnumerateReadableFiles(session, action.PathGlob, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ensureActionUnchanged();
            if (matches.Count >= Math.Clamp(action.Limit, 1, 100)) break;
            string content;
            try
            {
                var safeFile = await SafeFileAccess.ReadAllTextAsync(
                    session.WorkingPath,
                    file.FullPath,
                    options.MaxIndexFileBytes,
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                EnsureSessionStateAllowedForModel(session);
                ensureActionUnchanged();
                if (safeFile is null) continue;
                content = safeFile.Content;
                // Classify the complete bounded snapshot, not a matching line or a stale index entry.
                if (SensitiveFilePolicy.ContainsSensitiveContent(content)) continue;
            }
            catch (DecoderFallbackException) { continue; }
            var lines = SplitLines(content);
            for (var i = 0; i < lines.Length && matches.Count < Math.Clamp(action.Limit, 1, 100); i++)
            {
                if (lines[i].Contains(query, StringComparison.OrdinalIgnoreCase))
                    matches.Add($"{file.RelativePath}:{i + 1}: {BoundedText.TruncateMiddle(lines[i], 500)}");
            }
        }
        var contentText = BoundedText.TruncateMiddle(string.Join('\n', matches), options.MaxDeveloperObservationCharacters);
        return Observation(action, true, matches.Count > 0, $"找到 {matches.Count} 个匹配。", contentText, matches.Select(x => x.Split(':')[0]).Distinct().ToList());
    }

    private Task<DeveloperObservation> ListFilesAsync(DeveloperToolSession session, ListFilesAction action, CancellationToken cancellationToken)
    {
        var files = new List<string>(5_000);
        foreach (var file in EnumerateReadableFiles(session, action.PathGlob, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (files.Count < 5_000) files.Add(file.RelativePath);
        }

        return Task.FromResult(Observation(action, true, files.Count > 0, $"列出 {files.Count} 个允许访问的文件。",
            BoundedText.TruncateMiddle(string.Join('\n', files), options.MaxDeveloperObservationCharacters), files));
    }

    private async Task<DeveloperObservation> ReadFileAsync(DeveloperToolSession session, string rawPath, int? startLine, int? endLine, Action ensureActionUnchanged, CancellationToken cancellationToken)
    {
        var relative = ValidateReadPath(session, rawPath);
        var target = pathValidator.ResolveContainedPath(session.WorkingPath, relative);
        if (!File.Exists(target)) throw new FileNotFoundException("读取文件不存在。", relative);
        var safeFile = await SafeFileAccess.ReadAllTextAsync(
            session.WorkingPath,
            target,
            options.MaxIndexFileBytes,
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSessionStateAllowedForModel(session);
        ensureActionUnchanged();
        if (safeFile is null)
            throw new IOException("文件超过允许的模型读取大小限制，已拒绝读取。");
        var content = safeFile.Content;
        SensitiveFilePolicy.EnsureContentAllowedForModelRead(content);
        var expectedFileHash = TextContentHasher.Compute(content);
        if (startLine is not null || endLine is not null)
        {
            var lines = SplitLines(content);
            var start = Math.Clamp(startLine ?? 1, 1, Math.Max(1, lines.Length));
            var end = Math.Clamp(endLine ?? start, start, Math.Max(start, lines.Length));
            content = string.Join('\n', lines.Skip(start - 1).Take(end - start + 1).Select((line, index) => $"{start + index,6}: {line}"));
        }
        session.ReadFiles.Add(relative);
        content = BoundedText.TruncateMiddle(content, options.MaxDeveloperObservationCharacters);
        return Observation(startLine is null ? new ReadFileAction { FilePath = relative } : new ReadFileRangeAction { FilePath = relative },
            true, true, $"已读取 {relative}。 expectedFileHash={expectedFileHash}", content, [relative]);
    }

    private static DeveloperObservation FindSymbol(DeveloperToolSession session, FindSymbolAction action)
    {
        var symbols = session.ExecutionAuthority.ProjectIndex.Symbols
            .Where(x => CanRead(session, x.RelativePath) && (x.Name.Contains(action.Query, StringComparison.OrdinalIgnoreCase) || x.QualifiedName.Contains(action.Query, StringComparison.OrdinalIgnoreCase)))
            .Take(Math.Clamp(action.Limit, 1, 100))
            .Select(x => $"{x.Id} | {x.Kind} {x.QualifiedName} | {x.RelativePath}:{x.Line}")
            .ToList();
        return Observation(action, true, symbols.Count > 0, $"找到 {symbols.Count} 个符号。", string.Join('\n', symbols), symbols.Select(x => x.Split('|')[2].Trim().Split(':')[0]).ToList());
    }

    private static DeveloperObservation FindReferences(DeveloperToolSession session, FindReferencesAction action)
    {
        var refs = session.ExecutionAuthority.ProjectIndex.SymbolReferences
            .Where(x => CanRead(session, x.RelativePath) && (x.TargetSymbolId.Equals(action.SymbolId, StringComparison.OrdinalIgnoreCase) || x.TargetQualifiedName.Contains(action.SymbolId, StringComparison.OrdinalIgnoreCase)))
            .Take(Math.Clamp(action.Limit, 1, 200))
            .Select(x => $"{x.ReferenceKind} | {x.RelativePath}:{x.Line} | {x.SourceSymbolId} -> {x.TargetQualifiedName}")
            .ToList();
        return Observation(action, true, refs.Count > 0, $"找到 {refs.Count} 个引用。", string.Join('\n', refs), refs.Select(x => x.Split('|')[1].Trim().Split(':')[0]).ToList());
    }

    private DeveloperObservation InspectProject(DeveloperToolSession session, InspectProjectAction action)
    {
        var projects = session.ExecutionAuthority.ProjectIndex.Projects
            .Where(x => string.IsNullOrWhiteSpace(action.ProjectPath) || x.RelativePath.Equals(Normalize(action.ProjectPath), StringComparison.OrdinalIgnoreCase))
            .Select(x => $"{x.RelativePath}\n  TFM: {string.Join(", ", x.TargetFrameworks)}\n  Project refs: {string.Join(", ", x.ProjectReferences)}\n  Packages: {string.Join(", ", x.PackageReferences.Select(p => p.Name + "@" + p.Version))}")
            .ToList();
        return Observation(action, true, projects.Count > 0, $"检查了 {projects.Count} 个项目。",
            BoundedText.TruncateMiddle(string.Join("\n", projects), options.MaxDeveloperObservationCharacters));
    }

    private async Task<DeveloperObservation> ApplyEditsAsync(
        DeveloperToolSession session,
        ApplyTextEditsAction action,
        DurableOperationContext? durableOperation,
        EditPreparationBudget preparationBudget,
        Action ensureActionUnchanged,
        CancellationToken cancellationToken)
    {
        _ = await EnsureExpectedWorkspaceSnapshotAsync(session, ensureActionUnchanged, cancellationToken);
        var grouped = action.Edits.GroupBy(x => ValidateWritePath(session, x.FilePath), StringComparer.OrdinalIgnoreCase).ToArray();
        EnsureSessionStateAllowedForModel(session);
        ensureActionUnchanged();
        // Authorize the whole batch before dispatch. Ordinary edit conflicts are deferred
        // to their execution position so partial edits still refresh the workspace snapshot.
        var prepared = new List<PreparedFileEdits>(grouped.Length);
        foreach (var group in grouped)
            prepared.Add(await PrepareFileEditsAsync(session, group.Key, group.ToList(), preparationBudget, ensureActionUnchanged, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSessionStateAllowedForModel(session);
        ensureActionUnchanged();
        EnsureProjectedPatchWithinLimits(session, prepared);

        var results = new List<TextEditResult>();
        foreach (var file in prepared)
        {
            var actionKey = DurableFileMutationIdentity.CreateActionKey(file.Relative);
            var fileOperation = durableOperation?.ForAction(actionKey) ?? new DurableOperationContext(
                $"developer/local-file/{session.Id:N}",
                actionKey,
                $"developer-local/{session.Id:N}");
            results.Add(await ApplyFileEditsAsync(
                session,
                file,
                fileOperation,
                ensureActionUnchanged,
                cancellationToken));
            var updatedSnapshot = await workspaceFingerprintProvider.ComputeAsync(
                session.WorkingPath,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            EnsureSessionStateAllowedForModel(session);
            ensureActionUnchanged();
            session.AdvanceWorkspaceSnapshot(updatedSnapshot);
        }
        session.LastDiff = BuildCombinedDiff(session);
        return new DeveloperObservation
        {
            ActionType = "applyTextEdits",
            Success = true,
            ProducedNewInformation = true,
            Summary = $"已安全应用 {action.Edits.Count} 个局部编辑到 {grouped.Length} 个文件。",
            Content = BoundedText.TruncateMiddle(session.LastDiff, options.MaxDeveloperObservationCharacters),
            Files = grouped.Select(x => x.Key).ToList(),
            Edits = results
        };
    }

    private sealed record PreparedFileEdits(
        string Target,
        string Relative,
        List<TextEdit> Edits,
        PatchOperation Operation,
        byte[]? OriginalBytes,
        string OriginalText,
        string? OriginalHash,
        byte[]? UpdatedBytes,
        DurableFileMutationKind Mutation)
    {
        public ExceptionDispatchInfo? ValidationFailure { get; init; }
    }

    private async Task<PreparedFileEdits> PrepareFileEditsAsync(
        DeveloperToolSession session,
        string relative,
        List<TextEdit> edits,
        EditPreparationBudget preparationBudget,
        Action ensureActionUnchanged,
        CancellationToken cancellationToken)
    {
        var target = pathValidator.ResolveContainedPath(session.WorkingPath, relative);
        var operation = edits.Select(x => x.Operation).Distinct().ToArray();
        var op = operation[0];
        var exists = File.Exists(target);
        byte[]? originalBytes = exists
            ? await ReadEditBytesAsync(session, target, cancellationToken, preparationBudget) : null;
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSessionStateAllowedForModel(session);
        ensureActionUnchanged();
        var sourceCharacters = exists ? TextContentHasher.CountCharacters(originalBytes!) : 0;
        EnsureFileCharacterLimit(sourceCharacters);
        preparationBudget.Charge(2L * sourceCharacters);
        var originalText = exists ? Decode(originalBytes!, out _) : string.Empty;
        // Inspect the complete source before exposing its identity in a conflict error,
        // selecting edit ranges, or deriving a diff with apparently harmless context.
        SensitiveFilePolicy.EnsureContentAllowedForModelRead(originalText);
        // The retained SHA256 identity is 64 UTF-16 characters, independent of encoding.
        if (exists) preparationBudget.Charge(128);
        var originalHash = exists ? Hash(originalText) : null;

        try
        {
            if (operation.Length != 1)
                throw new InvalidOperationException($"同一文件的一批编辑不能混合操作类型：{relative}");
            byte[]? updatedBytes;
            DurableFileMutationKind mutation;
            if (op == PatchOperation.Create)
            {
                if (exists) throw new IOException($"创建文件失败，目标已存在：{relative}");
                if (edits.Count != 1 || edits[0].Replacement is null)
                    throw new InvalidOperationException("创建文件必须提供唯一 replacement。");
                EnsureFileCharacterLimit(edits[0].Replacement!.Length);
                mutation = DurableFileMutationKind.Create;
                updatedBytes = Encode(edits[0].Replacement!, new UTF8Encoding(false), includePreamble: false, preparationBudget);
            }
            else
            {
                if (!exists) throw new FileNotFoundException("编辑文件不存在。", relative);
                foreach (var edit in edits)
                {
                    if (string.IsNullOrWhiteSpace(edit.ExpectedFileHash) ||
                        !originalHash!.Equals(edit.ExpectedFileHash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"文件哈希冲突：{relative}。Expected={edit.ExpectedFileHash}, Actual={originalHash}");
                    }
                }

                if (op == PatchOperation.Delete)
                {
                    if (edits.Count != 1) throw new InvalidOperationException("删除文件只能有一个编辑。");
                    mutation = DurableFileMutationKind.Delete;
                    updatedBytes = null;
                }
                else
                {
                    var ranges = edits.Select(edit => ResolveRange(originalText, edit, relative))
                        .OrderBy(x => x.Start)
                        .ToArray();
                    for (var i = 1; i < ranges.Length; i++)
                    {
                        if (ranges[i].Start < ranges[i - 1].End)
                            throw new InvalidOperationException($"同一批文本编辑存在重叠区间：{relative}");
                    }

                    var updated = originalText;
                    foreach (var range in ranges.OrderByDescending(x => x.Start))
                    {
                        // Check in long arithmetic before allocating the intermediate text.
                        // Retain the existing ordering, including same-position insertions.
                        EnsureFileCharacterLimit((long)updated.Length - (range.End - range.Start) + range.Replacement.Length);
                        updated = updated[..range.Start] + range.Replacement + updated[range.End..];
                    }
                    var encoding = DetectEncoding(originalBytes!, out var bom);
                    mutation = DurableFileMutationKind.Update;
                    updatedBytes = Encode(updated, encoding, bom, preparationBudget);
                }
            }

            var proposedText = updatedBytes is null ? null : Decode(updatedBytes, out _);
            if (proposedText is not null)
                SensitiveFilePolicy.EnsureContentAllowedForModelRead(proposedText);
            var baselineContent = session.ChangeState.Changes.TryGetValue(relative, out var previousChange)
                ? previousChange.OriginalContent : exists ? originalText : null;
            _ = BoundedFileDiff(relative, baselineContent, proposedText);
            return new PreparedFileEdits(target, relative, edits, op, originalBytes, originalText,
                originalHash, updatedBytes, mutation);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or FileNotFoundException ||
            exception.GetType() == typeof(IOException))
        {
            // Only ordinary edit-validation failures are delayed. Source reads above,
            // authorization denials, invalid Unicode and cancellation still fail pre-dispatch.
            return new PreparedFileEdits(target, relative, edits, op, originalBytes, originalText,
                originalHash, null, default)
            {
                ValidationFailure = ExceptionDispatchInfo.Capture(exception)
            };
        }
    }

    private async Task<TextEditResult> ApplyFileEditsAsync(
        DeveloperToolSession session,
        PreparedFileEdits prepared,
        DurableOperationContext fileOperation,
        Action ensureActionUnchanged,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSessionStateAllowedForModel(session);
        ensureActionUnchanged();
        prepared.ValidationFailure?.Throw();
        var (target, relative, edits, op, originalBytes, originalText, originalHash, updatedBytes, mutation) = prepared;
        var exists = originalBytes is not null;
        _ = await fileMutationExecutor.ExecuteAsync(
            new DurableFileMutationRequest(
                fileOperation,
                target,
                relative,
                mutation,
                originalBytes,
                updatedBytes,
                FileMutationHandlerVersion),
            cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        EnsureSessionStateAllowedForModel(session);
        ensureActionUnchanged();
        var newBytes = File.Exists(target) ? await ReadEditBytesAsync(session, target, cancellationToken) : null;
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSessionStateAllowedForModel(session);
        ensureActionUnchanged();
        var newText = newBytes is null ? null : Decode(newBytes, out _);
        if (newText is not null)
            SensitiveFilePolicy.EnsureContentAllowedForModelRead(newText);
        session.ChangeState.Changes.TryGetValue(relative, out var previousChange);
        var baselineContent = previousChange is null ? (exists ? originalText : null) : previousChange.OriginalContent;
        var baselineHash = previousChange is null ? (exists ? originalHash : null) : previousChange.OriginalContentHash;
        var baselineExists = baselineContent is not null;
        var diff = BoundedFileDiff(relative, baselineContent, newText);
        var projected = session.ChangeState.Changes.ToDictionary(x => x.Key, x => PatchCharacters(x.Value), StringComparer.OrdinalIgnoreCase);
        UpdateProjectedPatch(projected, relative, baselineContent, newText, diff);
        var currentReason = string.Join("; ", edits.Select(x => x.Reason).Where(x => !string.IsNullOrWhiteSpace(x)));
        var reason = string.Join("; ", new[] { previousChange?.Reason, currentReason }.Where(x => !string.IsNullOrWhiteSpace(x)));

        if (string.Equals(baselineContent, newText, StringComparison.Ordinal))
        {
            session.ChangeState.Record(relative, null, session.Changes);
        }
        else
        {
            session.ChangeState.Record(relative, new FilePatch
            {
                FilePath = relative,
                Operation = baselineExists
                    ? newText is null ? PatchOperation.Delete : PatchOperation.Update
                    : PatchOperation.Create,
                OriginalContentHash = baselineHash,
                OriginalContent = baselineContent,
                NewContent = newText,
                UnifiedDiff = diff,
                Reason = reason
            }, session.Changes);
        }

        return new TextEditResult
        {
            FilePath = relative,
            Operation = op,
            OriginalHash = originalHash,
            NewHash = newText is null ? null : Hash(newText),
            UnifiedDiff = diff
        };
    }

    private async Task<DeveloperObservation> GetDiffAsync(
        DeveloperToolSession session,
        DurableOperationContext? durableOperation,
        Action ensureActionUnchanged,
        CancellationToken cancellationToken)
    {
        var workspaceSnapshot = await EnsureExpectedWorkspaceSnapshotAsync(session, ensureActionUnchanged, cancellationToken);
        var diff = BuildCombinedDiff(session);
        session.LastDiff = diff;
        var changes = session.ChangeState.CaptureChanges();
        var hasChanges = changes.Count > 0;
        var patchOperation = durableOperation?.ForAction("getdiff");
        var patchVerification = patchOperation is null || string.IsNullOrWhiteSpace(session.DurableIdentitySha256)
            ? null
            : await CreatePatchVerificationReceiptAsync(
                session,
                patchOperation,
                changes,
                workspaceSnapshot,
                cancellationToken);
        return new DeveloperObservation
        {
            ActionType = "getDiff",
            Success = hasChanges,
            ProducedNewInformation = hasChanges,
            Summary = $"Diff 包含 {changes.Count} 个文件。",
            Content = BoundedText.TruncateMiddle(diff, options.MaxDeveloperObservationCharacters),
            Files = changes.Select(change => change.FilePath).OrderBy(path => path, StringComparer.Ordinal).ToList(),
            PatchVerification = patchVerification
        };
    }

    private async Task<DeveloperObservation> RunBuildAsync(
        DeveloperToolSession session,
        DurableOperationContext? commandOperation,
        Action ensureActionUnchanged,
        CancellationToken cancellationToken)
    {
        var workspaceSnapshot = await EnsureExpectedWorkspaceSnapshotAsync(session, ensureActionUnchanged, cancellationToken);
        var restoreOperation = commandOperation?.ForAction("restore");
        var restore = restoreOperation is null
            ? await dotnetTool.RestoreAsync(session.WorkingPath, cancellationToken)
            : await dotnetTool.RestoreAsync(session.WorkingPath, restoreOperation, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSessionStateAllowedForModel(session);
        ensureActionUnchanged();
        restore.StandardOutput = BoundedText.TruncateMiddle(restore.StandardOutput, maxCommandOutputLength);
        restore.StandardError = BoundedText.TruncateMiddle(restore.StandardError, maxCommandOutputLength);
        // Restore can execute project logic too. Do not dispatch Build on a drifted source tree.
        var postRestoreSnapshot = await workspaceFingerprintProvider.ComputeAsync(
            session.WorkingPath,
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSessionStateAllowedForModel(session);
        ensureActionUnchanged();
        var restoreSnapshotCoherent = FixedTimeSha256Equals(workspaceSnapshot, postRestoreSnapshot);
        if (!restore.IsSuccess || !restoreSnapshotCoherent)
        {
            return new DeveloperObservation
            {
                ActionType = "build",
                Success = false,
                ProducedNewInformation = true,
                Summary = restoreSnapshotCoherent
                    ? "Restore 失败，未执行 Build。"
                    : "Restore 结束，但源码工作区发生了未受控漂移；未执行 Build。",
                Command = restore,
                Content = restore.StandardOutput + "\n" + restore.StandardError
            };
        }

        var buildOperation = commandOperation?.ForAction("build");
        var command = buildOperation is null
            ? await dotnetTool.BuildAsync(session.WorkingPath, cancellationToken)
            : await dotnetTool.BuildAsync(session.WorkingPath, buildOperation, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSessionStateAllowedForModel(session);
        ensureActionUnchanged();
        command.StandardOutput = BoundedText.TruncateMiddle(command.StandardOutput, maxCommandOutputLength);
        command.StandardError = BoundedText.TruncateMiddle(command.StandardError, maxCommandOutputLength);
        var postBuildSnapshot = await workspaceFingerprintProvider.ComputeAsync(
            session.WorkingPath,
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSessionStateAllowedForModel(session);
        ensureActionUnchanged();
        var snapshotCoherent = FixedTimeSha256Equals(workspaceSnapshot, postBuildSnapshot);
        var succeeded = command.IsSuccess && snapshotCoherent;
        return new DeveloperObservation
        {
            ActionType = "build",
            Success = succeeded,
            ProducedNewInformation = true,
            Summary = !snapshotCoherent
                ? "Build 命令结束，但源码工作区快照发生漂移；成功结果不具备生产完成资格。"
                : command.IsSuccess ? "Restore 和 Build 成功。" : "Restore 成功，但 Build 失败。",
            Command = command,
            CommandVerification = succeeded
                ? await CreateCommandVerificationReceiptAsync(
                    session,
                    "build",
                    buildOperation,
                    command,
                    workspaceSnapshot,
                    cancellationToken)
                : null,
            Content = command.StandardOutput + "\n" + command.StandardError
        };
    }

    private async Task<DeveloperObservation> RunTestAsync(
        DeveloperToolSession session,
        TestAction action,
        DurableOperationContext? commandOperation,
        Action ensureActionUnchanged,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(action.ProjectPath)) ValidateReadPath(session, action.ProjectPath);
        var workspaceSnapshot = await EnsureExpectedWorkspaceSnapshotAsync(session, ensureActionUnchanged, cancellationToken);
        var testOperation = commandOperation?.ForAction("test");
        var command = testOperation is null
            ? await dotnetTool.TestAsync(session.WorkingPath, cancellationToken)
            : await dotnetTool.TestAsync(session.WorkingPath, testOperation, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSessionStateAllowedForModel(session);
        ensureActionUnchanged();
        command.StandardOutput = BoundedText.TruncateMiddle(command.StandardOutput, maxCommandOutputLength);
        command.StandardError = BoundedText.TruncateMiddle(command.StandardError, maxCommandOutputLength);
        var postTestSnapshot = await workspaceFingerprintProvider.ComputeAsync(
            session.WorkingPath,
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSessionStateAllowedForModel(session);
        ensureActionUnchanged();
        var snapshotCoherent = FixedTimeSha256Equals(workspaceSnapshot, postTestSnapshot);
        var succeeded = command.IsSuccess && snapshotCoherent;
        return new DeveloperObservation
        {
            ActionType = "test",
            Success = succeeded,
            ProducedNewInformation = true,
            Summary = !snapshotCoherent
                ? "Test 命令结束，但源码工作区快照发生漂移；成功结果不具备生产完成资格。"
                : command.IsSuccess ? "Test 成功。" : "Test 失败。",
            Command = command,
            CommandVerification = succeeded
                ? await CreateCommandVerificationReceiptAsync(
                    session,
                    "test",
                    testOperation,
                    command,
                    workspaceSnapshot,
                    cancellationToken)
                : null,
            Content = command.StandardOutput + "\n" + command.StandardError
        };
    }

    private async ValueTask<DeveloperCommandVerificationReceipt?> CreateCommandVerificationReceiptAsync(
        DeveloperToolSession session,
        string actionType,
        DurableOperationContext? operation,
        CommandResult command,
        string workspaceSnapshotSha256,
        CancellationToken cancellationToken)
    {
        if (operation is null || string.IsNullOrWhiteSpace(session.DurableIdentitySha256))
            return null;

        var authenticationRequired = requireAuthenticatedDeveloperVerificationBeforeFinish;
        if (CanSignReceiptOrThrow(authenticationRequired))
        {
            try
            {
                return await DeveloperCommandVerificationReceiptProtocol.CreateAuthenticatedAsync(
                    actionType,
                    session.DurableIdentitySha256,
                    operation,
                    command,
                    workspaceSnapshotSha256,
                    receiptAuthenticator,
                    cancellationToken);
            }
            catch (Exception exception) when (IsReceiptSigningRuntimeFailure(exception))
            {
                if (authenticationRequired)
                    throw new DeveloperReceiptSigningUnavailableException();
            }
        }

        return DeveloperCommandVerificationReceiptProtocol.Create(
            actionType,
            session.DurableIdentitySha256,
            operation,
            command,
            workspaceSnapshotSha256);
    }

    private async ValueTask<DeveloperPatchVerificationReceipt> CreatePatchVerificationReceiptAsync(
        DeveloperToolSession session,
        DurableOperationContext operation,
        IReadOnlyCollection<FilePatch> changes,
        string workspaceSnapshotSha256,
        CancellationToken cancellationToken)
    {
        var authenticationRequired = requireAuthenticatedDeveloperVerificationBeforeFinish;
        if (CanSignReceiptOrThrow(authenticationRequired))
        {
            try
            {
                return await DeveloperPatchVerificationReceiptProtocol.CreateAuthenticatedAsync(
                    session.DurableIdentitySha256!,
                    operation,
                    changes,
                    workspaceSnapshotSha256,
                    receiptAuthenticator,
                    cancellationToken);
            }
            catch (Exception exception) when (IsReceiptSigningRuntimeFailure(exception))
            {
                if (authenticationRequired)
                    throw new DeveloperReceiptSigningUnavailableException();
            }
        }

        return DeveloperPatchVerificationReceiptProtocol.Create(
            session.DurableIdentitySha256!,
            operation,
            changes,
            workspaceSnapshotSha256);
    }

    private bool CanSignReceiptOrThrow(bool authenticationRequired)
    {
        try
        {
            if (receiptAuthenticator.CanSign) return true;
        }
        catch (Exception exception) when (IsReceiptSigningRuntimeFailure(exception))
        {
            if (authenticationRequired)
                throw new DeveloperReceiptSigningUnavailableException();
            return false;
        }

        if (authenticationRequired)
            throw new DeveloperReceiptSigningUnavailableException();
        return false;
    }

    private static bool IsReceiptSigningRuntimeFailure(Exception exception) =>
        exception is not DurableOperationException &&
        exception is InvalidOperationException or
            CryptographicException or
            DeveloperReceiptAuthenticationProviderUnavailableException;

    private async Task<string> EnsureExpectedWorkspaceSnapshotAsync(
        DeveloperToolSession session,
        Action ensureActionUnchanged,
        CancellationToken cancellationToken)
    {
        var expectedSnapshot = session.VerificationWorkspaceSnapshotSha256;
        if (string.IsNullOrWhiteSpace(expectedSnapshot))
            throw new InvalidOperationException(
                "Developer tool session does not have an established source-workspace snapshot.");
        var current = await workspaceFingerprintProvider.ComputeAsync(
            session.WorkingPath,
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSessionStateAllowedForModel(session);
        ensureActionUnchanged();
        if (!FixedTimeSha256Equals(expectedSnapshot, current))
            throw new InvalidOperationException(
                "Developer source workspace changed outside the controlled edit pipeline; verification is fail-closed.");
        return current;
    }

    private static bool FixedTimeSha256Equals(string left, string right)
    {
        if (!IsLowercaseSha256(left) || !IsLowercaseSha256(right)) return false;
        return CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(left),
            Convert.FromHexString(right));
    }

    private static bool IsLowercaseSha256(string? value) =>
        value is { Length: 64 } &&
        value.All(character => char.IsAsciiHexDigit(character)) &&
        string.Equals(value, value.ToLowerInvariant(), StringComparison.Ordinal);

    private (AgentJournalExecutionLease Lease, DeveloperCommandWorkspaceContext Workspace)
        GetStepJournalContext(DeveloperToolSession session)
    {
        var workspace = session.ExecutionAuthority.CommandWorkspace ??
            throw new DeveloperSessionStepException(
                "Checkpoint-managed Developer session lost its logical workspace identity.");
        var lease = executionLeaseAccessor.Current ??
            throw new DeveloperSessionStepConcurrencyException(
                "Durable Developer session step access requires the current fenced execution lease.");
        return (lease, workspace);
    }

    private static void ValidateStepIdentity(
        DeveloperCommandWorkspaceContext workspace,
        Guid sessionId,
        Guid sessionGeneration)
    {
        if (workspace.WorkspaceId != sessionId || workspace.WorkspaceGeneration != sessionGeneration)
            throw new DeveloperSessionStepIntegrityException(
                "Developer step journal identity does not match the candidate workspace incarnation.");
    }

    private void ValidateDurableOperation(
        DeveloperToolSession session,
        DurableOperationContext? durableOperation,
        DeveloperAction action)
    {
        if (!commandOperationStore.IsDurable) return;
        if (executionLeaseAccessor.Current is null)
        {
            throw new DurableOperationLeaseRejectedException(
                "Durable Developer side effects require the current fenced job lease.");
        }

        var expectedWorkspace = session.ExecutionAuthority.CommandWorkspace ??
            throw new DurableOperationIntegrityException(
                "Durable Developer side effects require a stable candidate workspace incarnation.");
        if (durableOperation is null)
        {
            throw new DurableOperationIntegrityException(
                "Durable Developer side effects require a stable operation identity.");
        }

        if (durableOperation.WorkspaceId != expectedWorkspace.WorkspaceId ||
            durableOperation.WorkspaceGeneration != expectedWorkspace.WorkspaceGeneration ||
            !string.Equals(
                durableOperation.WorkingDirectoryIdentity,
                expectedWorkspace.WorkingDirectoryIdentity,
                StringComparison.Ordinal))
        {
            throw new DurableOperationIntegrityException(
                "Developer operation does not match the candidate workspace incarnation.");
        }

        var (expectedActionKey, expectedCategory) = action switch
        {
            ApplyTextEditsAction => ("mutate", "/session/file/"),
            GetDiffAction => ("inspect", "/session/inspection/"),
            _ => ("execute", "/session/command/")
        };
        if (!string.Equals(durableOperation.ActionKey, expectedActionKey, StringComparison.Ordinal) ||
            !durableOperation.NodeKey.Contains(expectedCategory, StringComparison.Ordinal))
        {
            throw new DurableOperationDeterminismException(
                "Developer operation category or root ActionKey does not match the requested side effect.");
        }
    }

    private IEnumerable<(string FullPath, string RelativePath)> EnumerateReadableFiles(
        DeveloperToolSession session,
        string? extraGlob,
        CancellationToken cancellationToken)
    {
        var indexedSensitivePaths = session.ExecutionAuthority.ProjectIndex.Files
            .Where(file => file.IsSensitive)
            .Select(file => Normalize(file.RelativePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var indexedReadablePaths = session.ExecutionAuthority.ProjectIndex.Files
            .Where(file => !file.IsSensitive)
            .Select(file => Normalize(file.RelativePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var full in SafeFileTree.EnumerateFiles(
                     session.WorkingPath,
                     DeveloperSessionFilePolicy.IgnoredDirectoryNames,
                     options.MaxProjectTreeEntries,
                     cancellationToken))
        {
            var relative = Normalize(Path.GetRelativePath(session.WorkingPath, full));
            if (!CanRead(session, relative, indexedReadablePaths, indexedSensitivePaths)) continue;
            if (!string.IsNullOrWhiteSpace(extraGlob) && !GlobMatcher.IsMatch(relative, extraGlob)) continue;
            yield return (full, relative);
        }
    }

    private string ValidateWritePath(DeveloperToolSession session, string raw)
    {
        var relative = ValidateContainedRelativePath(session, raw);
        if (!IsWriteAllowed(session, relative))
            throw new UnauthorizedAccessException($"Developer 写入路径超出 AllowedPaths：{raw}");
        if (!CanRead(session, relative))
            throw new UnauthorizedAccessException("Developer cannot edit a file that is not authorized for model access.");
        return relative;
    }

    private string ValidateReadPath(DeveloperToolSession session, string raw)
    {
        var relative = ValidateContainedRelativePath(session, raw);
        if (!CanRead(session, relative))
            throw new UnauthorizedAccessException($"Developer 禁止读取未索引、敏感或非目标文件：{raw}");
        return relative;
    }

    private string ValidateContainedRelativePath(DeveloperToolSession session, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || Path.IsPathRooted(raw))
            throw new UnauthorizedAccessException("Developer 工具路径必须是非空相对路径。");
        var relative = Normalize(raw);
        if (relative.Split('/').Any(x => x is "" or "." or ".."))
            throw new UnauthorizedAccessException($"Developer 工具路径包含非法片段：{raw}");
        _ = pathValidator.ResolveContainedPath(session.WorkingPath, relative);
        return relative;
    }

    private static bool CanRead(DeveloperToolSession session, string relative)
    {
        relative = Normalize(relative);
        if (relative.Split('/').Any(DeveloperSessionFilePolicy.IsIgnoredDirectory) ||
            SensitiveFilePolicy.IsSensitiveRelativePath(relative)) return false;
        var indexed = session.ExecutionAuthority.ProjectIndex.Files.FirstOrDefault(file =>
            Normalize(file.RelativePath).Equals(relative, StringComparison.OrdinalIgnoreCase));
        return indexed is not null ? !indexed.IsSensitive : IsWriteAllowed(session, relative);
    }

    private static bool CanRead(
        DeveloperToolSession session,
        string relative,
        IReadOnlySet<string> indexedReadablePaths,
        IReadOnlySet<string> indexedSensitivePaths)
    {
        relative = Normalize(relative);
        // Explicit sensitive denies always take precedence over a broad write allowlist.
        if (SensitiveFilePolicy.IsSensitiveRelativePath(relative) || indexedSensitivePaths.Contains(relative)) return false;
        return indexedReadablePaths.Contains(relative) || IsWriteAllowed(session, relative);
    }

    private static bool IsWriteAllowed(DeveloperToolSession session, string relative) =>
        GlobMatcher.IsMatch(Normalize(relative), session.ExecutionAuthority.AllowedPaths);
    private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');
    private static string[] SplitLines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static (int Start, int End, string Replacement) ResolveRange(string content, TextEdit edit, string relative)
    {
        if (edit.Replacement is null) throw new InvalidOperationException($"更新编辑缺少 replacement：{relative}");
        if (edit.OldText is not null)
        {
            var first = content.IndexOf(edit.OldText, StringComparison.Ordinal);
            if (first < 0) throw new InvalidOperationException($"oldText 在文件中没有匹配：{relative}");
            if (content.IndexOf(edit.OldText, first + edit.OldText.Length, StringComparison.Ordinal) >= 0)
                throw new InvalidOperationException($"oldText 在文件中存在多个匹配：{relative}");
            return (first, first + edit.OldText.Length, edit.Replacement);
        }
        if (edit.StartLine is null || edit.StartColumn is null || edit.EndLine is null || edit.EndColumn is null)
            throw new InvalidOperationException($"更新编辑必须提供唯一 oldText 或完整行列范围：{relative}");
        var start = Offset(content, edit.StartLine.Value, edit.StartColumn.Value);
        var end = Offset(content, edit.EndLine.Value, edit.EndColumn.Value);
        if (end < start) throw new InvalidOperationException($"编辑结束位置早于开始位置：{relative}");
        return (start, end, edit.Replacement);
    }

    private static int Offset(string content, int line, int column)
    {
        if (line < 1 || column < 1) throw new InvalidOperationException("行列号从 1 开始。");
        var currentLine = 1; var offset = 0;
        while (currentLine < line && offset < content.Length)
        {
            if (content[offset++] == '\n') currentLine++;
        }
        if (currentLine != line) throw new InvalidOperationException("编辑行号超出文件范围。");
        var result = offset + column - 1;
        var lineEnd = content.IndexOf('\n', offset);
        if (lineEnd < 0) lineEnd = content.Length;
        if (result > lineEnd) throw new InvalidOperationException("编辑列号超出行范围。");
        return result;
    }

    private static Encoding DetectEncoding(byte[] bytes, out bool bom)
    {
        bom = false;
        // UTF-32 LE starts with the UTF-16 LE BOM; test the longer preambles first.
        if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE, 0, 0 })) { bom = true; return new UTF32Encoding(false, true, true); }
        if (bytes.AsSpan().StartsWith(new byte[] { 0, 0, 0xFE, 0xFF })) { bom = true; return new UTF32Encoding(true, true, true); }
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) { bom = true; return new UTF8Encoding(true); }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) { bom = true; return new UnicodeEncoding(false, true); }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) { bom = true; return new UnicodeEncoding(true, true); }
        return new UTF8Encoding(false);
    }

    private static string Decode(byte[] bytes, out Encoding encoding)
    {
        encoding = DetectEncoding(bytes, out _);
        return TextContentHasher.Decode(bytes);
    }

    private static byte[] Encode(string content, Encoding encoding, bool includePreamble, EditPreparationBudget preparationBudget)
    {
        var actual = encoding switch
        {
            UTF8Encoding => new UTF8Encoding(includePreamble, throwOnInvalidBytes: true),
            UnicodeEncoding => new UnicodeEncoding(
                encoding.CodePage == Encoding.BigEndianUnicode.CodePage,
                includePreamble,
                throwOnInvalidBytes: true),
            _ => encoding
        };
        byte[] payload;
        try
        {
            // GetByteCount uses the exact same strict encoding before allocating payload/BOM.
            preparationBudget.Charge((long)actual.GetByteCount(content) +
                (includePreamble ? actual.Preamble.Length : 0));
            payload = actual.GetBytes(content);
        }
        catch (EncoderFallbackException)
        {
            throw new InvalidDataException(TextContentHasher.InvalidUnicodeMessage);
        }
        var preamble = includePreamble ? actual.GetPreamble() : [];
        if (preamble.Length == 0) return payload;
        var result = new byte[preamble.Length + payload.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(payload, 0, result, preamble.Length, payload.Length);
        return result;
    }

    private const string PayloadLimitMessage = "Developer edit or patch exceeds the configured payload limit.";
    private long FileCharacterLimit => Math.Min(Math.Max(1, options.MaxFilePatchCharacters), Math.Max(1, options.MaxPatchCharacters));
    private static InvalidDataException PayloadLimitExceeded() => new(PayloadLimitMessage);

    private void EnsureFileCharacterLimit(long characters)
    {
        if (characters > FileCharacterLimit) throw PayloadLimitExceeded();
    }

    private async Task<byte[]> ReadEditBytesAsync(DeveloperToolSession session, string target,
        CancellationToken cancellationToken, EditPreparationBudget? preparationBudget = null)
    {
        // Supported Unicode fits in four bytes per UTF-16 code unit plus a four-byte BOM.
        // Also bound the next source read by the remaining batch allowance, not just per file.
        var fileMaximum = checked(4 * FileCharacterLimit + 4);
        var maximum = Math.Min(fileMaximum, preparationBudget?.Remaining ?? fileMaximum);
        if (maximum <= 0) throw PreparationLimitExceeded();
        var file = await SafeFileAccess.ReadAllBytesAsync(session.WorkingPath, target,
            maximum, cancellationToken);
        if (file is null)
            throw maximum < fileMaximum ? PreparationLimitExceeded() : PayloadLimitExceeded();
        preparationBudget?.Charge(file.Content.LongLength);
        return file.Content;
    }

    private static InvalidDataException PreparationLimitExceeded() =>
        new("Developer edit batch exceeds the configured preparation payload limit.");

    private sealed class EditPreparationBudget(long maximumBytes)
    {
        public long Remaining { get; private set; } = maximumBytes;

        // Conservative logical-payload ledger, NOT object overhead, peak heap or process RSS.
        // Do not refund proposals discarded by ordinary deferred validation failures.
        public void Charge(long bytes)
        {
            if (bytes < 0 || bytes > Remaining) throw PreparationLimitExceeded();
            Remaining -= bytes;
        }

        public void ChargeText(string? text) => Charge(2L * (text?.Length ?? 0));
    }

    private EditPreparationBudget CreatePreparationBudget(ApplyTextEditsAction action)
    {
        if (action.Edits.Count > AgentOptions.MaximumTextEditsPerAction ||
            options.MaxDeveloperEditPreparationBytes is < 1 or > AgentOptions.MaximumDeveloperEditPreparationBytes)
            throw PreparationLimitExceeded();
        var budget = new EditPreparationBudget(options.MaxDeveloperEditPreparationBytes);
        // Check already-materialized metadata before path normalization, grouping or conflict
        // formatting. Upstream JSON parsing/serialization is a separate admission boundary.
        budget.ChargeText(action.Reason);
        foreach (var edit in action.Edits)
        {
            budget.ChargeText(edit.FilePath);
            budget.ChargeText(edit.ExpectedFileHash);
            budget.ChargeText(edit.OldText);
            budget.ChargeText(edit.Replacement);
            budget.ChargeText(edit.Reason);
        }
        return budget;
    }

    private string BoundedFileDiff(string relative, string? original, string? updated)
    {
        var contentCharacters = (long)(original?.Length ?? 0) + (updated?.Length ?? 0);
        EnsureFileCharacterLimit(contentCharacters);
        return UnifiedDiff(relative, original, updated, FileCharacterLimit - contentCharacters);
    }

    private static long PatchCharacters(FilePatch change) =>
        (long)(change.OriginalContent?.Length ?? 0) + (change.NewContent?.Length ?? 0) + (change.UnifiedDiff?.Length ?? 0);

    private void EnsurePatchResourceLimits(IEnumerable<long> fileCharacters, int count)
    {
        if (count > Math.Max(1, options.MaxPatchFiles)) throw PayloadLimitExceeded();
        long total = 0;
        foreach (var characters in fileCharacters)
        {
            EnsureFileCharacterLimit(characters);
            total = checked(total + characters);
            if (total > Math.Max(1, options.MaxPatchCharacters)) throw PayloadLimitExceeded();
        }
    }

    private void UpdateProjectedPatch(Dictionary<string, long> projected, string relative, string? original, string? updated, string diff)
    {
        if (string.Equals(original, updated, StringComparison.Ordinal)) projected.Remove(relative);
        else projected[relative] = (long)(original?.Length ?? 0) + (updated?.Length ?? 0) + diff.Length;
        EnsurePatchResourceLimits(projected.Values, projected.Count);
    }

    private void EnsureProjectedPatchWithinLimits(DeveloperToolSession session, List<PreparedFileEdits> prepared)
    {
        var projected = session.ChangeState.Changes.ToDictionary(x => x.Key, x => PatchCharacters(x.Value), StringComparer.OrdinalIgnoreCase);
        foreach (var file in prepared)
        {
            // A deferred ordinary error ends dispatch at this position. Later sources and
            // proposals have still been authorized and individually bounded during preparation.
            if (file.ValidationFailure is not null) break;
            var baseline = session.ChangeState.Changes.TryGetValue(file.Relative, out var previous)
                ? previous.OriginalContent : file.OriginalBytes is null ? null : file.OriginalText;
            var updated = file.UpdatedBytes is null ? null : Decode(file.UpdatedBytes, out _);
            var diff = BoundedFileDiff(file.Relative, baseline, updated);
            UpdateProjectedPatch(projected, file.Relative, baseline, updated, diff);
        }
    }

    private void EnsureSessionStateAllowedForModel(DeveloperToolSession session)
    {
        session.ChangeState.ObserveView(session.Changes);
        session.WorkspaceSnapshotState.ObserveView(session.ExpectedWorkspaceSnapshotSha256);
        // Keep count admission ahead of traversing an injected, potentially oversized view.
        EnsurePatchResourceLimits(session.Changes.Values.Select(change => change is null
            ? throw new DeveloperToolChangeIntegrityException()
            : PatchCharacters(change)), session.Changes.Count);
        foreach (var (key, change) in session.Changes)
        {
            // Keep established sensitive/path denials; readable does not imply writable.
            _ = ValidateReadPath(session, key);
            _ = ValidateReadPath(session, change.FilePath);
            _ = ValidateWritePath(session, key);
            _ = ValidateWritePath(session, change.FilePath);
            if (change.OriginalContent is not null)
                SensitiveFilePolicy.EnsureContentAllowedForModelRead(change.OriginalContent);
            if (change.NewContent is not null)
                SensitiveFilePolicy.EnsureContentAllowedForModelRead(change.NewContent);
            SensitiveFilePolicy.EnsureContentAllowedForModelRead(change.UnifiedDiff);
        }
        // Exact keys and all seven FilePatch fields must match the canonical graph.
        session.ChangeState.EnsureIntact();
        session.WorkspaceSnapshotState.EnsureIntact();
    }

    private string BuildCombinedDiff(DeveloperToolSession session)
    {
        EnsureSessionStateAllowedForModel(session);
        return string.Join("\n", session.ChangeState.Changes.Values
            .OrderBy(x => x.FilePath, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.UnifiedDiff));
    }

    internal static string UnifiedDiff(string relative, string? original, string? updated) =>
        UnifiedDiff(relative, original, updated, int.MaxValue);

    private static string UnifiedDiff(string relative, string? original, string? updated, long maximumCharacters)
    {
        var oldLines = original is null ? [] : SplitLines(original);
        var newLines = updated is null ? [] : SplitLines(updated);
        var prefix = 0;
        while (prefix < oldLines.Length && prefix < newLines.Length && oldLines[prefix] == newLines[prefix]) prefix++;
        var suffix = 0;
        while (suffix < oldLines.Length - prefix && suffix < newLines.Length - prefix && oldLines[^(suffix + 1)] == newLines[^(suffix + 1)]) suffix++;
        var contextStart = Math.Max(0, prefix - 3);
        var oldEnd = oldLines.Length - suffix;
        var newEnd = newLines.Length - suffix;
        var contextEndOld = Math.Min(oldLines.Length, oldEnd + 3);
        var contextEndNew = Math.Min(newLines.Length, newEnd + 3);
        var sb = new StringBuilder();
        void AppendLine(string value, string marker)
        {
            // StringBuilder.MaxCapacity is not a hard limit; check before each append.
            if ((long)sb.Length + marker.Length + value.Length + Environment.NewLine.Length > maximumCharacters)
                throw PayloadLimitExceeded();
            sb.Append(marker).AppendLine(value);
        }
        AppendLine(relative, "--- a/");
        AppendLine(relative, "+++ b/");
        AppendLine($"@@ -{contextStart + 1},{contextEndOld - contextStart} +{contextStart + 1},{contextEndNew - contextStart} @@", "");
        for (var i = contextStart; i < prefix; i++) AppendLine(oldLines[i], " ");
        for (var i = prefix; i < oldEnd; i++) AppendLine(oldLines[i], "-");
        for (var i = prefix; i < newEnd; i++) AppendLine(newLines[i], "+");
        for (var i = 0; i < Math.Min(3, suffix); i++) AppendLine(oldLines[oldEnd + i], " ");
        return sb.ToString();
    }

    private static DeveloperObservation Observation(DeveloperAction action, bool success, bool fresh, string summary, string content, List<string>? files = null) => new()
    {
        ActionType = action.GetType().Name.Replace("Action", string.Empty),
        Success = success,
        ProducedNewInformation = fresh,
        Summary = summary,
        Content = content,
        Files = files ?? []
    };

    private DeveloperSessionCheckpointDefinition CreateCheckpointDefinition(
        AgentJournalExecutionLease lease,
        DeveloperCommandWorkspaceContext workspace,
        string parentBaseline) =>
        new()
        {
            JobId = lease.JobId,
            RunId = lease.RunId,
            RunAttemptId = lease.RunAttemptId,
            AttemptNo = lease.AttemptNo,
            SessionId = workspace.WorkspaceId,
            SessionGeneration = workspace.WorkspaceGeneration,
            ParentWorkspaceId = workspace.ParentWorkspaceId!.Value,
            ParentWorkspaceGeneration = workspace.ParentWorkspaceGeneration!.Value,
            NodeKeyHash = workspace.NodeKeyHash!,
            ParentBaselineFingerprint = parentBaseline,
            FingerprintSchemaVersion = baselineFingerprintProvider.SchemaVersion,
            ToolSessionContract = DeveloperToolSessionContractProtocol.Current
        };

    private async Task CopyDirectoryAsync(string source, string destination, CancellationToken cancellationToken)
    {
        // Capture one operation's budgets; this is not an atomic snapshot of mutable AgentOptions.
        var maximumFiles = options.MaxWorkspaceFiles;
        var maximumEntries = options.MaxWorkspaceTreeEntries;
        var maximumFileBytes = options.MaxWorkspaceFileBytes;
        var maximumBytes = options.MaxWorkspaceBytes;
        if (maximumFiles <= 0 || maximumEntries <= 0 || maximumFileBytes <= 0 || maximumBytes <= 0)
            throw new IOException("Developer 会话副本超过资源上限。");
        cancellationToken.ThrowIfCancellationRequested();

        source = SafePathGuard.ValidateExistingDirectory(source);
        destination = Path.GetFullPath(destination);
        var destinationParent = SafePathGuard.ValidateExistingDirectory(Path.GetDirectoryName(destination)!);
        var stack = new Stack<(string Source, string Destination)>(); stack.Push((source, destination));
        var files = 0; var entries = 0; long bytes = 0;
        while (stack.TryPop(out var item))
        {
            cancellationToken.ThrowIfCancellationRequested();
            SafePathGuard.EnsureContainedPath(source, item.Source, targetMustExist: true);
            SafePathGuard.EnsureContainedPath(destinationParent, item.Destination, targetMustExist: false);
            Directory.CreateDirectory(item.Destination);
            SafePathGuard.ValidateExistingDirectory(item.Destination);
            foreach (var entry in Directory.EnumerateFileSystemEntries(item.Source, "*", new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = false,
                ReturnSpecialDirectories = false,
                AttributesToSkip = 0
            }))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entries >= maximumEntries)
                    throw new IOException("Developer 会话副本超过资源上限。");
                entries++;
                var attributes = File.GetAttributes(entry);
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                FileSystemInfo info = isDirectory ? new DirectoryInfo(entry) : new FileInfo(entry);
                if (info.LinkTarget is not null || (attributes & FileAttributes.ReparsePoint) != 0)
                    throw new DeveloperSessionCheckpointException(isDirectory
                        ? $"Developer session copy cannot traverse reparse-point directory '{info.Name}'."
                        : $"Developer session copy cannot include reparse-point file '{info.Name}'.");
                SafePathGuard.EnsureContainedPath(source, entry, targetMustExist: true);
                if (isDirectory)
                {
                    // Ignored directory entries consume budget, but their descendants are not enumerated.
                    if (!DeveloperSessionFilePolicy.IsIgnoredDirectory(info.Name))
                        stack.Push((entry, Path.Combine(item.Destination, info.Name)));
                    continue;
                }

                var length = ((FileInfo)info).Length;
                if (files >= maximumFiles || length > maximumFileBytes || length > maximumBytes - bytes)
                    throw new IOException("Developer 会话副本超过资源上限。");
                files++;
                var target = Path.Combine(item.Destination, info.Name);
                SafePathGuard.EnsureContainedPath(destinationParent, target, targetMustExist: false);
                await using var output = new FileStream(
                    target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                // Metadata is only an early rejection; bound reads/writes and charge actual copied bytes.
                var copiedBytes = await SafeFileAccess.CopyFileWithinLimitsAsync(
                    source, entry, output, maximumFileBytes, maximumBytes - bytes, cancellationToken);
                bytes = checked(bytes + copiedBytes);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

}





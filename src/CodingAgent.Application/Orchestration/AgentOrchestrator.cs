using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Utilities;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Logging;

namespace CodingAgent.Application.Orchestration;

/// <summary>
/// 确定性自动开发状态机。LLM 负责规划、实现建议和审查；文件写入、循环上限、构建测试与回滚由代码控制。
/// </summary>
public sealed class AgentOrchestrator(
    IPlannerAgent planner,
    IDeveloperAgent developer,
    IPatchJudgeAgent patchJudge,
    IReviewerAgent reviewer,
    IProjectIndexer indexer,
    IProjectMemory projectMemory,
    IConversationMemory conversationMemory,
    IProjectPathValidator pathValidator,
    IWorkspaceManager workspaceManager,
    IProjectLockProvider projectLockProvider,
    IPatchApplier patchApplier,
    IDotnetTool dotnetTool,
    IGitTool gitTool,
    SourceIntegrationCoordinator sourceIntegrationCoordinator,
    ISourceIntegrationFingerprintProvider sourceIntegrationFingerprintProvider,
    IAgentExecutionLeaseAccessor executionLeaseAccessor,
    IAgentExecutionBudget executionBudget,
    AgentOptions options,
    ILogger<AgentOrchestrator> logger) : IAgentOrchestrator
{
    // This detaches scalar values, not the entire mutable options object or request graph.
    // Configuration owners must serialize changes if they need an atomic multi-field reload.
    private sealed record RunPolicy(
        int MaxRunDurationSeconds,
        int MaxLlmCallsPerRun,
        int MaxParallelism,
        int DeveloperCandidateCount,
        int MaxDeveloperCandidateCount,
        int MaxBuildFixIterations,
        int MaxPatchCharacters,
        int MaxReviewIterations,
        int MaxRepeatedPatchSelections,
        int MaxPlanSteps,
        int MaxRawPlanSteps,
        int MaxRawPlanCollectionEntries,
        int MaxRawPlanCharacters,
        int MaxAllowedPathsPerStep,
        int MaxTargetFilesPerStep,
        int MaxDependenciesPerStep,
        int MaxPatchFiles,
        int MaxFilePatchCharacters,
        int MaxValidationFeedbackCharacters)
    {
        public static RunPolicy Capture(AgentOptions options) => new(
            options.MaxRunDurationSeconds,
            options.MaxLlmCallsPerRun,
            options.MaxParallelism,
            options.DeveloperCandidateCount,
            options.MaxDeveloperCandidateCount,
            options.MaxBuildFixIterations,
            options.MaxPatchCharacters,
            options.MaxReviewIterations,
            options.MaxRepeatedPatchSelections,
            options.MaxPlanSteps,
            options.MaxRawPlanSteps,
            options.MaxRawPlanCollectionEntries,
            options.MaxRawPlanCharacters,
            options.MaxAllowedPathsPerStep,
            options.MaxTargetFilesPerStep,
            options.MaxDependenciesPerStep,
            options.MaxPatchFiles,
            options.MaxFilePatchCharacters,
            options.MaxValidationFeedbackCharacters);
    }

    // Request setters remain available to API/job callers. Detach every consumed value before
    // collaborators can run, rather than treating their mutable object as execution authority.
    private sealed record RunInput(
        Guid? ConversationId,
        AgentResourceOwner ResourceOwner,
        string Task,
        string ProjectPath,
        string? SourceIdentity,
        bool CommitChanges,
        int? MaxParallelism,
        int? DeveloperCandidateCount,
        bool RequireHumanApproval,
        ApprovalIntegrationMode ApprovalMode)
    {
        public static RunInput Capture(AgentRunRequest request, AgentResourceOwner? authoritativeOwner) => new(
            request.ConversationId,
            authoritativeOwner ?? request.ResourceOwner,
            request.Task,
            request.ProjectPath,
            request.SourceIdentity,
            request.CommitChanges,
            request.MaxParallelism,
            request.DeveloperCandidateCount,
            request.RequireHumanApproval,
            request.ApprovalMode);
    }

    private const string RepairDiagnosticBudgetMessage = "Repair diagnostic parsing exceeded its safety budget.";
    // Build output is untrusted. Preserve diagnostic captures without quadratic near-miss scans.
    private static readonly Regex RepairDiagnosticPattern = new(
        @"(?<path>(?:[A-Za-z]:)?[^\r\n():]+\.(?:cs|csproj|props|targets))\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        TimeSpan.FromMilliseconds(250));

    public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken) =>
        RunCoreAsync(request, null, NullAgentRunProgressReporter.Instance, cancellationToken);

    public Task<AgentRunResult> RunAsync(
        AgentRunRequest request,
        IAgentRunProgressReporter progressReporter,
        CancellationToken cancellationToken) =>
        RunCoreAsync(request, null, progressReporter, cancellationToken);

    public Task<AgentRunResult> RunAsync(
        AgentRunRequest request,
        AgentRunExecutionContext executionContext,
        IAgentRunProgressReporter progressReporter,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(executionContext);
        return RunCoreAsync(request, executionContext, progressReporter, cancellationToken);
    }

    private async Task<AgentRunResult> RunCoreAsync(
        AgentRunRequest request,
        AgentRunExecutionContext? executionContext,
        IAgentRunProgressReporter progressReporter,
        CancellationToken cancellationToken)
    {
        // One run owns one scalar policy. Capture before lease/budget/reporting callbacks or awaits;
        // subsequent runs may use updated configuration without changing an in-flight run's limits.
        var input = RunInput.Capture(request, executionContext?.Owner);
        var policy = RunPolicy.Capture(options);
        var maxParallelism = Math.Clamp(input.MaxParallelism ?? policy.MaxParallelism, 1, Math.Max(1, policy.MaxParallelism));
        var developerCandidateCount = Math.Clamp(
            input.DeveloperCandidateCount ?? policy.DeveloperCandidateCount,
            1,
            Math.Max(1, policy.MaxDeveloperCandidateCount));

        ArgumentException.ThrowIfNullOrWhiteSpace(input.Task, "request.Task");
        if (input.ConversationId == Guid.Empty)
            throw new ArgumentException("ConversationId 不能是空 Guid。", nameof(request));
        var conversationId = input.ConversationId ?? Guid.NewGuid();
        var owner = input.ResourceOwner;
        // Preserve existing caller-visible defaults, but never read these write-backs for this run.
        request.ConversationId = conversationId;
        request.ResourceOwner = owner;
        var callerCancellationToken = cancellationToken;
        var executionLease = executionLeaseAccessor.Current;
        ValidateSourceIntegrationExecutionContext(executionContext, executionLease, sourceIntegrationCoordinator.IsDurable);
        var configuredRunDuration = TimeSpan.FromSeconds(Math.Max(1, policy.MaxRunDurationSeconds));
        var effectiveRunDuration = executionContext?.RemainingRunDuration ?? configuredRunDuration;
        using var runTimeout = new CancellationTokenSource();
        if (effectiveRunDuration <= TimeSpan.Zero)
            runTimeout.Cancel();
        else
            runTimeout.CancelAfter(effectiveRunDuration);
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken, runTimeout.Token);
        cancellationToken = linkedCancellation.Token;

        var result = new AgentRunResult
        {
            RunId = executionContext?.RunId ?? Guid.NewGuid(),
            Status = AgentRunStatus.Planning,
            ConversationId = conversationId,
            ResourceOwner = owner
        };
        using var executionBudgetScope = executionBudget.BeginRun(result.RunId, Math.Max(1, policy.MaxLlmCallsPerRun));
        WorkspaceHandle? workspace = null;
        IProjectLockLease? projectLock = null;
        CancellationTokenSource? sourceLeaseCancellation = null;
        var sourceRollbacks = new Stack<PatchRollbackToken>();
        var sourceIntegrationTerminal = false;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ReportAsync(progressReporter, result.RunId, AgentRunStatus.Planning, "planning.started",
                "PlannerAgent 正在验证项目路径并建立隔离工作区。", cancellationToken);
            // Collaborators may return successfully after cancellation. Own each next dispatch
            // and payload-consumption boundary; passing a token alone is not acknowledgement.
            cancellationToken.ThrowIfCancellationRequested();
            var projectPath = pathValidator.ValidateAndNormalize(input.ProjectPath);
            var sourceIdentity = SourceMutationIdentity.NormalizeOptional(input.SourceIdentity);
            request.SourceIdentity = sourceIdentity;
            projectLock = await projectLockProvider.AcquireAsync(
                new ProjectLockRequest(projectPath, sourceIdentity),
                cancellationToken);
            sourceLeaseCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                projectLock.LeaseLostToken);
            cancellationToken = sourceLeaseCancellation.Token;
            cancellationToken.ThrowIfCancellationRequested();
            await projectLock.EnsureActiveAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await RememberAsync(result.ResourceOwner, result.RunId, result.ConversationId, "requirement", ConversationEntryType.UserRequirement, "User", input.Task, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            workspace = executionContext is null
                ? await workspaceManager.CreateIsolatedWorkspaceAsync(result.RunId, projectPath, cancellationToken)
                : await workspaceManager.AcquireIsolatedWorkspaceAsync(executionContext, projectPath, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var suppliedIndex = await indexer.BuildIndexAsync(workspace.RootPath, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var index = OrchestrationProjectIndexSnapshot.Capture(suppliedIndex);
            await projectMemory.SetAsync(projectPath, OrchestrationProjectIndexSnapshot.Capture(index), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await ReportAsync(progressReporter, result.RunId, AgentRunStatus.Planning, "project.indexed",
                $"项目索引完成：{index.Files.Count} 文件、{index.Symbols.Count} 符号、{index.SymbolReferences.Count} 引用、{index.CallGraph.Count} 调用边、{index.Projects.Count} 项目。", cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // Durable planner replay must see the same pre-run conversation snapshot. Entries written by
            // this RunId (including a plan from a crashed execution) are outputs of the current run and
            // would otherwise change the prompt during takeover. The requirement is already supplied
            // explicitly, so filtering current-run entries does not remove user intent.
            var suppliedHistory = await conversationMemory.GetAsync(result.ResourceOwner, result.ConversationId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var history = suppliedHistory.Where(entry => entry.RunId != result.RunId)
                .ToArray();

            var suppliedPlan = await planner.CreatePlanAsync(new PlannerContext(input.Task, OrchestrationProjectIndexSnapshot.Capture(index), history, result.ConversationId), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // Bound the complete producer graph, including metadata and discarded nodes,
            // before graph validation, rewiring, snapshot allocation or plan publication.
            OrchestrationRawPlanAdmission.Validate(suppliedPlan, policy.MaxRawPlanSteps,
                policy.MaxRawPlanCollectionEntries, policy.MaxRawPlanCharacters);
            var removedValidationSteps = NormalizePlanCore(suppliedPlan, index, Math.Max(1, policy.MaxDependenciesPerStep));
            // Keep remaining effective-plan validation after normalization and before snapshot copying.
            ValidatePlan(suppliedPlan, policy, allowEmptyPlan: removedValidationSteps.Count > 0);
            var plan = OrchestrationPlanSnapshot.Capture(suppliedPlan);
            // Validate the owned graph too; the producer's object is never execution authority.
            ValidatePlan(plan, policy, allowEmptyPlan: removedValidationSteps.Count > 0);
            if (removedValidationSteps.Count > 0)
                logger.LogInformation("已移除由确定性验证阶段覆盖的冗余计划步骤：{StepIds}", string.Join(", ", removedValidationSteps));
            cancellationToken.ThrowIfCancellationRequested();
            result.Plan = plan;
            await RememberAsync(result.ResourceOwner, result.RunId, result.ConversationId, "plan", ConversationEntryType.Plan, "PlannerAgent", JsonSerializer.Serialize(plan), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await ReportAsync(progressReporter, result.RunId, AgentRunStatus.Planning, "plan.created",
                $"执行计划已生成：{plan.Steps.Count} 个工作项。", cancellationToken, role: "PlannerAgent");
            // Empty normalized plans bypass the work loop and must not enter validation either.
            cancellationToken.ThrowIfCancellationRequested();

            var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var remaining = plan.Steps.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);

            while (remaining.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ready = remaining.Values
                    .Where(step => step.Dependencies.All(completed.Contains))
                    .Take(maxParallelism)
                    .ToArray();

                if (ready.Length == 0)
                    throw new InvalidOperationException("任务依赖图无法继续执行，可能包含循环或缺失依赖。");

                result.Status = AgentRunStatus.Developing;
                await ReportAsync(progressReporter, result.RunId, AgentRunStatus.Developing, "development.batch.started",
                    $"开始并行执行 {ready.Length} 个工作项：{string.Join(", ", ready.Select(x => x.Title))}", cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var suppliedCurrentIndex = await indexer.BuildIndexAsync(workspace.RootPath, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var currentIndex = OrchestrationProjectIndexSnapshot.Capture(suppliedCurrentIndex);
                var executions = await Task.WhenAll(ready.Select(step => ExecuteWorkItemAsync(
                    input.Task, plan, step, currentIndex, workspace, result, progressReporter,
                    developerCandidateCount, policy, cancellationToken)));
                cancellationToken.ThrowIfCancellationRequested();
                EnsureReviewAccountingConsistent(result);

                // 同一批任务虽然并行生成补丁，但补丁应用严格串行并进行内容哈希检查。
                foreach (var execution in executions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!execution.Review.Approved)
                        throw new MaxIterationsExceededException($"任务 {execution.Step.Id} 在最大审核次数内未获批准。");

                    var rollback = await patchApplier.ApplyAsync(
                        workspace.RootPath,
                        execution.Patch,
                        execution.Step.AllowedPaths,
                        projectLock,
                        cancellationToken);

                    result.Changes.Add(execution.Patch);
                    execution.Step.Status = WorkItemStatus.Completed;
                    completed.Add(execution.Step.Id);
                    remaining.Remove(execution.Step.Id);
                    await RememberAsync(result.ResourceOwner, result.RunId, result.ConversationId, $"development/{execution.Step.Id}/applied", ConversationEntryType.Development, execution.Patch.AuthorRole, JsonSerializer.Serialize(execution.Patch), cancellationToken);
                    await ReportAsync(progressReporter, result.RunId, AgentRunStatus.Developing, "patch.applied.to.workspace",
                        $"工作项 {execution.Step.Title} 的 Patch 已应用到隔离工作区。", cancellationToken,
                        execution.Step.Id, execution.Patch.AuthorRole);
                    _ = rollback; // 临时工作区失败时整体删除，无需逐补丁回滚。
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            result.Status = AgentRunStatus.Validating;
            await ReportAsync(progressReporter, result.RunId, AgentRunStatus.Validating, "validation.started",
                "开始在隔离工作区执行 restore、build 和 test。", cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var isolatedValidation = await ValidateAsync(
                workspace.RootPath,
                $"validation/isolated/pass/{result.BuildFixIterations}",
                "isolated-workspace",
                workspace.WorkspaceId,
                workspace.Generation,
                result.RunId,
                progressReporter,
                cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            result.Validation = isolatedValidation;

            // 编译或测试失败时，自动创建“验证修复”工作项并进入 Developer -> Reviewer 循环。
            while (!result.Validation.IsSuccessful && result.BuildFixIterations < policy.MaxBuildFixIterations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.BuildFixIterations++;
                var feedback = BuildValidationFeedback(result.Validation, policy.MaxValidationFeedbackCharacters);
                var suppliedRepairIndex = await indexer.BuildIndexAsync(workspace.RootPath, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentNullException.ThrowIfNull(suppliedRepairIndex);
                var repairIndex = OrchestrationProjectIndexSnapshot.Capture(suppliedRepairIndex);
                var repairAllowedPaths = BuildRepairAllowedPaths(plan, repairIndex, result, feedback);
                var repairStep = new TaskStep
                {
                    Id = $"validation-fix-{result.BuildFixIterations}",
                    Title = "修复自动验证错误",
                    Description = "根据 restore/build/test 输出修复项目，不能规避或删除测试。",
                    Module = "Integration",
                    RequiredRole = "BuildFixer",
                    AllowedPaths = repairAllowedPaths,
                    TargetFiles = repairAllowedPaths.ToList(),
                    AcceptanceCriteria = ["dotnet restore 成功", "dotnet build 成功", "dotnet test 成功"]
                };

                await ReportAsync(progressReporter, result.RunId, AgentRunStatus.Developing, "validation.repair.started",
                    $"验证失败，启动第 {result.BuildFixIterations} 轮自动修复。", cancellationToken,
                    repairStep.Id, repairStep.RequiredRole, result.BuildFixIterations);
                cancellationToken.ThrowIfCancellationRequested();
                var previousTestCount = result.Validation.Test?.TotalTests;
                var execution = await ExecuteWorkItemAsync(
                    input.Task, plan, repairStep, repairIndex, workspace, result, progressReporter,
                    developerCandidateCount, policy, cancellationToken, feedback);
                cancellationToken.ThrowIfCancellationRequested();
                EnsureReviewAccountingConsistent(result);
                if (!execution.Review.Approved)
                    throw new MaxIterationsExceededException("自动编译修复补丁未通过审核。");

                await patchApplier.ApplyAsync(workspace.RootPath, execution.Patch, repairStep.AllowedPaths, projectLock, cancellationToken);
                result.Changes.Add(execution.Patch);
                var repairValidation = await ValidateAsync(
                workspace.RootPath,
                $"validation/isolated/pass/{result.BuildFixIterations}",
                "isolated-workspace",
                workspace.WorkspaceId,
                workspace.Generation,
                result.RunId,
                progressReporter,
                cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                result.Validation = repairValidation;
                if (previousTestCount is > 0 && result.Validation.Test?.TotalTests is { } currentTestCount && currentTestCount < previousTestCount)
                    throw new InvalidOperationException($"测试发现数量从 {previousTestCount} 异常下降到 {currentTestCount}，拒绝验证通过。");
            }

            if (!result.Validation.IsSuccessful)
                throw new MaxIterationsExceededException("达到最大自动编译修复次数，项目仍未通过验证。");

            EnsureReviewAccountingConsistent(result);
            if (input.RequireHumanApproval)
            {
                if (workspace.Kind != WorkspaceIsolationKind.GitWorktree || workspace.RepositoryRoot is null || workspace.WorktreeRoot is null ||
                    workspace.TemporaryBranch is null || workspace.BaseHeadSha is null)
                    throw new InvalidOperationException("人工审批检查点要求目标项目是可创建 Git worktree 的仓库。");

                var candidateMessage = $"feat(agent): {plan.Goal}";
                var candidate = await CreateOrRecoverApprovalCandidateAsync(
                    workspace,
                    result.Changes,
                    candidateMessage,
                    projectLock,
                    cancellationToken);
                var patchDiff = string.Join("\n", result.Changes.SelectMany(x => x.Changes).Select(x => x.UnifiedDiff));
                var reviewDiff = BoundedText.TruncateMiddle(
                    string.Join("\n", new[] { candidate.Diff, patchDiff }.Where(x => !string.IsNullOrWhiteSpace(x))),
                    policy.MaxPatchCharacters);

                result.CommitSha = candidate.CommitSha;
                result.Approval = new ApprovalCheckpoint
                {
                    RepositoryRoot = workspace.RepositoryRoot,
                    SourcePath = projectPath,
                    SourceLockIdentity = sourceIdentity,
                    WorktreePath = workspace.WorktreeRoot,
                    TemporaryBranch = workspace.TemporaryBranch,
                    BaseHeadSha = workspace.BaseHeadSha,
                    SourceStatus = workspace.SourceStatus ?? string.Empty,
                    CommitSha = candidate.CommitSha,
                    Diff = reviewDiff,
                    ChangedFiles = candidate.ChangedFiles.ToList(),
                    CandidateCommitEvidenceVersion = ApprovalGitEvidence.CandidateVersion,
                    CandidateCommitParentSha = candidate.ParentSha,
                    CandidateCommitTreeSha = candidate.TreeSha,
                    CandidateCommitMessageHash = ApprovalGitEvidence.HashMessage(candidateMessage),
                    CandidateCommitPatchSetHash = candidate.PatchSetHash,
                    CandidateCommitPostTreeHash = candidate.PostTreeHash,
                    CandidateCommitAffectedPathsHash = candidate.AffectedPathsHash,
                    WorkspaceCheckpointManaged = workspace.CheckpointManaged,
                    WorkspaceJobId = workspace.JobId,
                    WorkspaceRunId = workspace.RunId,
                    WorkspaceRunAttemptId = workspace.RunAttemptId,
                    WorkspaceAttemptNo = workspace.AttemptNo,
                    WorkspaceId = workspace.WorkspaceId,
                    WorkspaceGeneration = workspace.Generation,
                    WorkspaceMarkerRoot = workspace.MarkerRoot,
                    WorkspaceMarkerHash = workspace.MarkerHash,
                    WorkspaceSourceIdentity = workspace.SourceIdentity,
                    WorkspaceRepositoryIdentity = workspace.RepositoryIdentity,
                    WorkspaceProjectRelativePath = workspace.ProjectRelativePath,
                    IntegrationMode = input.ApprovalMode,
                    RiskSummary = BuildRiskSummary(result.Changes)
                };
                result.Status = AgentRunStatus.AwaitingApproval;
                workspace.Preserve = true;
                await ReportAsync(progressReporter, result.RunId, AgentRunStatus.AwaitingApproval, "approval.awaiting",
                    $"隔离验证通过，待审批 Commit {candidate.CommitSha[..Math.Min(12, candidate.CommitSha.Length)]} 已保存；原始工作区未修改。", CancellationToken.None);
                return result;
            }

            // 在隔离工作区验证通过后，才把经过审核的补丁集成到真实项目。
            // A durable lease switches this phase to the fenced source-integration state machine;
            // process-local rollback tokens remain only for non-durable/direct invocation compatibility.
            result.Status = AgentRunStatus.Integrating;
            await ReportAsync(progressReporter, result.RunId, AgentRunStatus.Integrating, "integration.started",
                $"隔离验证通过，开始把 {result.Changes.Count} 个 Patch 事务性集成到目标项目。", cancellationToken);

            if (executionLease is not null)
            {
                var sourceWorkspaceIncarnation = CreateSourceWorkspaceIncarnation(executionContext);
                var sourceIsRepository = input.CommitChanges &&
                    await gitTool.IsRepositoryAsync(projectPath, cancellationToken);
                if (sourceIsRepository && string.IsNullOrWhiteSpace(workspace.BaseHeadSha))
                {
                    throw new DurableOperationIntegrityException(
                        "Durable source commit requires the immutable base HEAD captured by the workspace checkpoint.");
                }

                string? targetReferenceName = null;
                if (sourceIsRepository && gitTool.SupportsAtomicReferenceUpdates)
                {
                    if (workspace.SourceBranch is null)
                    {
                        throw new DurableOperationIntegrityException(
                            "Atomic durable source commit requires the target branch captured by the workspace checkpoint.");
                    }
                    if (workspace.SourceBranch.Length == 0)
                    {
                        throw new DurableOperationIntegrityException(
                            "Atomic durable source commit does not publish from detached HEAD. Check out an explicit branch and retry.");
                    }

                    targetReferenceName = "refs/heads/" + workspace.SourceBranch;
                }

                using var deferredSourceCancellation = executionContext?.DeferCancellationUntilSourceIntegration == true
                    ? CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken,
                        executionContext.SourceIntegrationCancellationToken)
                    : null;
                var sourceIntegrationCancellationToken = deferredSourceCancellation?.Token ?? cancellationToken;
                var integration = await sourceIntegrationCoordinator.ExecuteAsync(
                    new SourceIntegrationExecution
                    {
                        Lease = executionLease,
                        SourceMutationLease = projectLock,
                        SourceId = sourceWorkspaceIncarnation.WorkspaceId!.Value,
                        SourceGeneration = sourceWorkspaceIncarnation.Generation!.Value,
                        ProjectPath = projectPath,
                        Patches = result.Changes,
                        CommitRequested = sourceIsRepository,
                        BaseCommitSha = sourceIsRepository ? workspace.BaseHeadSha : null,
                        TargetReferenceName = targetReferenceName,
                        CommitMessage = $"feat(agent): {plan.Goal}"
                    },
                    token => ValidateAsync(
                        projectPath,
                        "validation/source/final",
                        "source-workspace",
                        sourceWorkspaceIncarnation.WorkspaceId,
                        sourceWorkspaceIncarnation.Generation,
                        result.RunId,
                        progressReporter,
                        token),
                    sourceIntegrationCancellationToken);

                if (integration.TerminalState is not (SourceIntegrationState.Completed or SourceIntegrationState.Committed))
                {
                    throw new DurableOperationIntegrityException(
                        $"Source integration returned non-terminal success state {integration.TerminalState}.");
                }

                // Point of no return: the durable journal and source tree now agree on a successful
                // terminal fact. Caller cancellation or timeout must not rewrite that fact as a
                // cancelled/failed run while final conversation and progress records are emitted.
                sourceIntegrationTerminal = true;
                result.DurableSourceIntegrationTerminal = true;
                if (integration.Validation is not null)
                    result.Validation = integration.Validation;
                if (integration.CommitSha is not null)
                    result.CommitSha = integration.CommitSha;
            }
            else
            {
                foreach (var patch in result.Changes)
                {
                    var step = plan.Steps.FirstOrDefault(x => x.Id.Equals(patch.WorkItemId, StringComparison.OrdinalIgnoreCase));
                    var allowedPaths = step?.AllowedPaths ?? ["**"];
                    await projectLock.EnsureActiveAsync(cancellationToken);
                    var token = await patchApplier.ApplyAsync(projectPath, patch, allowedPaths, projectLock, cancellationToken);
                    sourceRollbacks.Push(token);
                }

                var sourceWorkspaceIncarnation = CreateSourceWorkspaceIncarnation(executionContext);
                await projectLock.EnsureActiveAsync(cancellationToken);
                var sourceValidation = await ValidateAsync(
                    projectPath,
                    "validation/source/final",
                    "source-workspace",
                    sourceWorkspaceIncarnation.WorkspaceId,
                    sourceWorkspaceIncarnation.Generation,
                    result.RunId,
                    progressReporter,
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!sourceValidation.IsSuccessful)
                {
                    await RollbackAllAsync(sourceRollbacks, projectLock, cancellationToken);
                    result.Validation = sourceValidation;
                    throw new InvalidOperationException("集成到目标项目后的最终验证失败，已自动回滚。\n" + BuildValidationFeedback(sourceValidation, policy.MaxValidationFeedbackCharacters));
                }

                result.Validation = sourceValidation;
                if (input.CommitChanges && await gitTool.IsRepositoryAsync(projectPath, cancellationToken))
                {
                    var commitPaths = result.Changes
                        .SelectMany(patch => patch.Changes)
                        .Select(change => NormalizePlanPath(change.FilePath).TrimStart('/'))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    await projectLock.EnsureActiveAsync(cancellationToken);
                    var commit = await gitTool.CommitAsync(projectPath, $"feat(agent): {plan.Goal}", commitPaths, projectLock, cancellationToken);
                    if (!commit.IsSuccess)
                        throw new InvalidOperationException("代码已通过验证，但 Git 提交失败：" + commit.StandardError);
                    result.CommitSha = await gitTool.GetHeadShaAsync(projectPath, cancellationToken);
                }
            }

            result.Status = AgentRunStatus.Succeeded;
            result.CompletedAt = DateTimeOffset.UtcNow;
            if (sourceIntegrationTerminal)
            {
                await RememberTerminalSuccessBestEffortAsync(result);
            }
            else
            {
                await RememberAsync(result.ResourceOwner, result.RunId, result.ConversationId, "integration/succeeded", ConversationEntryType.Integration, "IntegrationAgent", "所有补丁已集成并通过 restore/build/test。", cancellationToken);
            }

            await ReportAsync(progressReporter, result.RunId, AgentRunStatus.Succeeded, "run.completed",
                "工作流完成：所有补丁已审核、集成并通过质量门禁。", CancellationToken.None);
            return result;
        }
        catch (OperationCanceledException) when (sourceIntegrationTerminal)
        {
            // A terminal durable source integration is an immutable success fact. A misbehaving
            // observer may still throw OperationCanceledException even with CancellationToken.None;
            // preserve success and make the idempotent completion record best-effort.
            logger.LogWarning("Cancellation was observed after terminal source integration for run {RunId}; preserving success.", result.RunId);
            result.Status = AgentRunStatus.Succeeded;
            result.FailureReason = null;
            result.CompletedAt ??= DateTimeOffset.UtcNow;
            await RememberTerminalSuccessBestEffortAsync(result);
            return result;
        }
        catch (OperationCanceledException exception) when (
            projectLock?.LeaseLostToken.IsCancellationRequested == true)
        {
            if (workspace is not null)
                workspace.Preserve = true;
            throw new ProjectLockLeaseLostException(
                "The source mutation lease was lost; automatic rollback and workspace cleanup were stopped to avoid stale-worker writes.",
                exception);
        }
        catch (OperationCanceledException) when (runTimeout.IsCancellationRequested && !callerCancellationToken.IsCancellationRequested)
        {
            if (sourceRollbacks.Count > 0)
                await RollbackAllAsync(sourceRollbacks, projectLock, CancellationToken.None);
            result.Status = AgentRunStatus.TimedOut;
            result.FailureReason = executionContext?.DeadlineAtUtc is not null
                ? $"运行已达到首次创建时冻结的 durable 截止时间（原始硬上限 {executionContext.MaxRunDurationSeconds} 秒），已安全终止。"
                : $"运行超过 {Math.Max(1, policy.MaxRunDurationSeconds)} 秒的硬时限，已安全终止。";
            result.CompletedAt = DateTimeOffset.UtcNow;
            await RememberAsync(result.ResourceOwner, result.RunId, result.ConversationId, "run/timed-out", ConversationEntryType.Error, "Orchestrator", result.FailureReason, CancellationToken.None);
            await ReportAsync(progressReporter, result.RunId, AgentRunStatus.TimedOut, "run.timed-out",
                result.FailureReason, CancellationToken.None);
            return result;
        }
        catch (OperationCanceledException)
        {
            // Cancellation may mean host shutdown or lease loss. In both cases the same durable
            // RunAttempt can be resumed by another worker, so deleting its workspace here would
            // destroy recoverable state and make verified command receipts unsafe to replay.
            if (workspace is not null)
                workspace.Preserve = true;
            if (sourceRollbacks.Count > 0)
                await RollbackAllAsync(sourceRollbacks, projectLock, CancellationToken.None);
            result.Status = AgentRunStatus.Cancelled;
            result.FailureReason = "运行已取消。";
            result.CompletedAt = DateTimeOffset.UtcNow;
            await ReportAsync(progressReporter, result.RunId, AgentRunStatus.Cancelled, "run.cancelled",
                result.FailureReason, CancellationToken.None);
            return result;
        }
        catch (DurableOperationDeadlineExceededException exception)
        {
            logger.LogWarning(
                exception,
                "A SQL-authoritative durable dispatch deadline rejected new work for run {RunId}.",
                result.RunId);
            if (sourceRollbacks.Count > 0)
                await RollbackAllAsync(sourceRollbacks, projectLock, CancellationToken.None);
            result.Status = AgentRunStatus.TimedOut;
            result.FailureReason = executionContext?.DeadlineAtUtc is not null
                ? $"运行已达到首次创建时冻结的 durable 截止时间（原始硬上限 {executionContext.MaxRunDurationSeconds} 秒），数据库已拒绝新的副作用 dispatch。"
                : exception.Message;
            result.CompletedAt = DateTimeOffset.UtcNow;
            await RememberAsync(result.ResourceOwner, result.RunId, result.ConversationId, "run/timed-out", ConversationEntryType.Error, "Orchestrator", result.FailureReason, CancellationToken.None);
            await ReportAsync(progressReporter, result.RunId, AgentRunStatus.TimedOut, "run.timed-out",
                result.FailureReason, CancellationToken.None);
            return result;
        }
        catch (AgentBudgetExceededException ex)
        {
            if (sourceRollbacks.Count > 0)
                await RollbackAllAsync(sourceRollbacks, projectLock, CancellationToken.None);
            result.Status = AgentRunStatus.MaxIterationsExceeded;
            result.FailureReason = ex.Message;
            result.CompletedAt = DateTimeOffset.UtcNow;
            await RememberAsync(result.ResourceOwner, result.RunId, result.ConversationId, "run/budget-exceeded", ConversationEntryType.Error, "Orchestrator", ex.Message, CancellationToken.None);
            await ReportAsync(progressReporter, result.RunId, AgentRunStatus.MaxIterationsExceeded, "run.budget-exceeded",
                ex.Message, CancellationToken.None);
            return result;
        }
        catch (MaxIterationsExceededException ex)
        {
            if (sourceRollbacks.Count > 0)
                await RollbackAllAsync(sourceRollbacks, projectLock, CancellationToken.None);
            result.Status = AgentRunStatus.MaxIterationsExceeded;
            result.FailureReason = ex.Message;
            result.CompletedAt = DateTimeOffset.UtcNow;
            await RememberAsync(result.ResourceOwner, result.RunId, result.ConversationId, "run/max-iterations", ConversationEntryType.Error, "Orchestrator", ex.Message, CancellationToken.None);
            await ReportAsync(progressReporter, result.RunId, AgentRunStatus.MaxIterationsExceeded, "run.max-iterations",
                ex.Message, CancellationToken.None);
            return result;
        }
        catch (AgentPromptMemoryAdmissionRejectedException exception)
        {
            logger.LogWarning(
                "Agent run {RunId} was rejected by process-local prompt-memory admission ({Reason}); no rejected prompt operation was dispatched.",
                result.RunId,
                exception.TelemetryReason);
            if (sourceRollbacks.Count > 0)
                await RollbackAllAsync(sourceRollbacks, projectLock, CancellationToken.None);
            throw;
        }
        catch (DurableOperationException)
        {
            // A durable LLM, command, or file side effect may have completed even when its receipt
            // could not be finalized. Preserve the exact workspace evidence for reconciliation.
            if (workspace is not null)
                workspace.Preserve = true;
            throw;
        }
        catch (CommandProcessOutcomeIndeterminateException)
        {
            // The command may still be using the workspace or source tree. Ordinary failure
            // settlement would race it with rollback/cleanup and hide the host's recovery signal.
            if (workspace is not null)
                workspace.Preserve = true;
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Agent run {RunId} failed", result.RunId);
            if (sourceRollbacks.Count > 0)
                await RollbackAllAsync(sourceRollbacks, projectLock, CancellationToken.None);
            result.Status = AgentRunStatus.Failed;
            result.FailureReason = ex.Message;
            result.CompletedAt = DateTimeOffset.UtcNow;
            await RememberAsync(result.ResourceOwner, result.RunId, result.ConversationId, "run/failed", ConversationEntryType.Error, "Orchestrator", ex.Message, CancellationToken.None);
            await ReportAsync(progressReporter, result.RunId, AgentRunStatus.Failed, "run.failed",
                ex.Message, CancellationToken.None);
            return result;
        }
        finally
        {
            result.LlmCalls = executionBudget.GetCurrent()?.ConsumedLlmCalls ?? 0;
            try
            {
                if (workspace is not null)
                {
                    if (executionContext?.DeferWorkspaceCleanupToHost == true)
                    {
                        workspace.Preserve = true;
                        logger.LogDebug(
                            "Durable job host owns final cleanup for run {RunId}; preserving workspace checkpoint until the run finalization target is frozen.",
                            result.RunId);
                    }

                    if (projectLock?.LeaseLostToken.IsCancellationRequested == true)
                    {
                        workspace.Preserve = true;
                        logger.LogCritical(
                            "Source mutation lease was lost for run {RunId}; preserving workspace {WorkspacePath} instead of performing stale cleanup.",
                            result.RunId,
                            workspace.RootPath);
                    }
                    else if (!workspace.Preserve && projectLock is not null)
                    {
                        try
                        {
                            await projectLock.EnsureActiveAsync(CancellationToken.None);
                        }
                        catch (ProjectLockLeaseLostException exception)
                        {
                            workspace.Preserve = true;
                            logger.LogCritical(
                                exception,
                                "Could not prove source mutation lease ownership while cleaning workspace {WorkspacePath}; workspace was preserved.",
                                workspace.RootPath);
                        }
                    }

                    await workspaceManager.DeleteWorkspaceAsync(workspace, CancellationToken.None);
                }
            }
            catch (Exception exception)
            {
                if (workspace is not null)
                    workspace.Preserve = true;
                logger.LogCritical(
                    exception,
                    "Workspace cleanup failed for run {RunId}; source mutation lease release will still be attempted.",
                    result.RunId);
                if (!sourceIntegrationTerminal && result.Status == AgentRunStatus.Succeeded)
                {
                    result.Status = AgentRunStatus.Failed;
                    result.FailureReason = "Workspace cleanup failed after the run completed.";
                    result.CompletedAt = DateTimeOffset.UtcNow;
                }
            }
            finally
            {
                sourceLeaseCancellation?.Dispose();
                if (projectLock is not null)
                {
                    try
                    {
                        await projectLock.DisposeAsync();
                    }
                    catch (Exception exception)
                    {
                        logger.LogCritical(exception, "Failed to release source mutation lease for run {RunId}", result.RunId);
                        if (!sourceIntegrationTerminal && result.Status == AgentRunStatus.Succeeded)
                        {
                            result.Status = AgentRunStatus.Failed;
                            result.FailureReason = "Source mutation lease release could not be confirmed.";
                            result.CompletedAt = DateTimeOffset.UtcNow;
                        }
                    }
                }
            }
        }
    }

    private async Task<WorkItemExecution> ExecuteWorkItemAsync(
        string requirement,
        TaskPlan plan,
        TaskStep step,
        ProjectIndex index,
        WorkspaceHandle workspace,
        AgentRunResult run,
        IAgentRunProgressReporter progressReporter,
        int developerCandidateCount,
        RunPolicy policy,
        CancellationToken cancellationToken,
        string? validationFeedback = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReviewResult? review = null;
        CodePatch? patch = null;
        string? previousPatchFingerprint = null;
        var repeatedPatchSelections = 0;
        step.Status = WorkItemStatus.InProgress;
        await ReportAsync(progressReporter, run.RunId, AgentRunStatus.Developing, "work-item.started",
            $"{step.RequiredRole} 开始执行：{step.Title}", cancellationToken, step.Id, step.RequiredRole);
        cancellationToken.ThrowIfCancellationRequested();

        for (var attempt = 1; attempt <= policy.MaxReviewIterations; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selected = await CreateAndSelectPatchAsync(
                requirement,
                plan,
                step,
                index,
                workspace,
                review,
                validationFeedback,
                developerCandidateCount,
                attempt,
                run,
                progressReporter,
                policy,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            patch = selected.Patch;
            var patchFingerprint = ComputePatchFingerprint(patch);
            repeatedPatchSelections = patchFingerprint.Equals(previousPatchFingerprint, StringComparison.Ordinal)
                ? repeatedPatchSelections + 1
                : 1;
            previousPatchFingerprint = patchFingerprint;
            if (repeatedPatchSelections >= Math.Max(2, policy.MaxRepeatedPatchSelections))
            {
                var message = $"工作项 {step.Id} 连续 {repeatedPatchSelections} 次选择了内容完全相同的补丁，判定为无进展循环。";
                await ReportAsync(progressReporter, run.RunId, AgentRunStatus.Developing, "work-item.stuck",
                    message, cancellationToken, step.Id, step.RequiredRole, attempt, false);
                throw new MaxIterationsExceededException(message);
            }

            await ReportAsync(progressReporter, run.RunId, AgentRunStatus.Developing, "patch.created",
                $"{patch.AuthorRole} 已生成 Patch，包含 {patch.Changes.Count} 个文件变更。", cancellationToken,
                step.Id, patch.AuthorRole, attempt);
            cancellationToken.ThrowIfCancellationRequested();

            run.Status = AgentRunStatus.Reviewing;
            await ReportAsync(progressReporter, run.RunId, AgentRunStatus.Reviewing, "review.started",
                $"ReviewerAgent 开始第 {attempt} 轮审核：{step.Title}", cancellationToken,
                step.Id, "ReviewerAgent", attempt);
            cancellationToken.ThrowIfCancellationRequested();
            var reviewHistory = await conversationMemory.GetAsync(run.ResourceOwner, run.ConversationId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var reviewView = OrchestrationPlanSnapshot.CreateAgentView(plan, step);
            var reviewPatchView = OrchestrationArtifactSnapshot.CapturePatch(patch);
            ReviewResult suppliedReview;
            try
            {
                suppliedReview = await reviewer.ReviewAsync(
                    new ReviewerContext(requirement, reviewView.Plan, reviewView.WorkItem, reviewPatchView,
                        OrchestrationProjectIndexSnapshot.Capture(index), reviewHistory), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not DurableOperationException
                and not OrchestrationArtifactIntegrityException)
            {
                // A late ordinary failure is cancellation, not an adopted review or a failed run.
                // Explicit integrity/deadline exceptions keep their existing precedence.
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            cancellationToken.ThrowIfCancellationRequested();
            OrchestrationArtifactSnapshot.EnsurePatchUnchanged(patch, reviewPatchView);
            ArgumentNullException.ThrowIfNull(suppliedReview);
            review = OrchestrationArtifactSnapshot.CaptureReview(suppliedReview)!;
            cancellationToken.ThrowIfCancellationRequested();
            lock (run.Reviews)
            {
                run.ReviewIterations++;
                run.Reviews.Add(review);
            }
            await RememberAsync(run.ResourceOwner, run.RunId, run.ConversationId, $"review/{step.Id}/attempt/{attempt}", ConversationEntryType.Review, review.ReviewerRole, JsonSerializer.Serialize(review), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await ReportAsync(progressReporter, run.RunId, AgentRunStatus.Reviewing, "review.completed",
                review.Approved
                    ? $"第 {attempt} 轮审核通过：{step.Title}"
                    : $"第 {attempt} 轮审核要求修复 {review.Issues.Count} 个问题：{step.Title}",
                cancellationToken, step.Id, review.ReviewerRole, attempt, review.Approved);
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogInformation(
                "工作项 {StepId} 第 {Attempt} 轮审核：Approved={Approved}; Summary={Summary}; Issues={Issues}",
                step.Id,
                attempt,
                review.Approved,
                review.Summary,
                JsonSerializer.Serialize(review.Issues));

            if (review.Approved)
            {
                step.Status = WorkItemStatus.Approved;
                return new WorkItemExecution(step, patch, review);
            }

            step.Status = WorkItemStatus.ChangesRequested;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new WorkItemExecution(step, patch!, review!);
    }

    private static void EnsureReviewAccountingConsistent(AgentRunResult run)
    {
        lock (run.Reviews)
        {
            if (run.ReviewIterations != run.Reviews.Count)
            {
                throw new OrchestrationArtifactIntegrityException(
                    $"Review accounting is inconsistent: {run.ReviewIterations} iterations but {run.Reviews.Count} adopted reviews.");
            }
        }
    }

    private static readonly string[] CandidateStrategies =
    [
        "最小安全变更：优先最少文件和最小差异，严格保持兼容性。",
        "兼容与健壮性：覆盖边界条件、错误处理和现有调用方兼容。",
        "可维护与可测试：优先清晰抽象、可读性和可验证设计。",
        "安全与性能：重点降低安全风险、资源消耗和潜在慢路径。"
    ];

    private async Task<(CodePatch Patch, PatchSelectionResult Selection)> CreateAndSelectPatchAsync(
        string requirement,
        TaskPlan plan,
        TaskStep step,
        ProjectIndex index,
        WorkspaceHandle workspace,
        ReviewResult? previousReview,
        string? validationFeedback,
        int candidateCount,
        int attempt,
        AgentRunResult run,
        IAgentRunProgressReporter progressReporter,
        RunPolicy policy,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await ReportAsync(progressReporter, run.RunId, AgentRunStatus.Developing, "patch.candidates.started",
            $"并行生成 {candidateCount} 个 Developer 候选方案：{step.Title}", cancellationToken,
            step.Id, step.RequiredRole, attempt);
        cancellationToken.ThrowIfCancellationRequested();

        var candidateTasks = Enumerable.Range(0, candidateCount)
            .Select(indexOfCandidate => GenerateCandidateAsync(
                plan, step, index, workspace, previousReview, validationFeedback, attempt, indexOfCandidate,
                run.RunId, run.ConversationId, run.ResourceOwner, progressReporter, policy, cancellationToken));
        // Drain every started candidate; cancellation must not abandon in-flight collaborators.
        var candidates = await Task.WhenAll(candidateTasks);
        cancellationToken.ThrowIfCancellationRequested();
        var validCandidates = candidates
            .Where(candidate => candidate.IsValid)
            .OrderByDescending(candidate => candidate.DeterministicScore)
            .ThenBy(candidate => candidate.CandidateId, StringComparer.Ordinal)
            .ToArray();

        if (validCandidates.Length == 0)
        {
            var details = string.Join(" | ", candidates.Select(candidate =>
                $"{candidate.CandidateId}: {string.Join("; ", candidate.ValidationErrors)}"));
            throw new InvalidOperationException($"工作项 {step.Id} 的所有 Developer 候选均未通过安全验证。{details}");
        }

        PatchCandidate selectedCandidate;
        PatchJudgeDecision? decision = null;
        var usedFallback = false;
        string summary;

        if (validCandidates.Length == 1)
        {
            selectedCandidate = validCandidates[0];
            summary = "只有一个候选通过确定性验证，直接选择该候选。";
        }
        else
        {
            await ReportAsync(progressReporter, run.RunId, AgentRunStatus.Developing, "patch.judge.started",
                $"PatchJudgeAgent 正在评估 {validCandidates.Length} 个有效候选。", cancellationToken,
                step.Id, "PatchJudgeAgent", attempt);
            cancellationToken.ThrowIfCancellationRequested();
            PatchCandidate[]? judgeCandidates = null;
            try
            {
                var judgeHistory = await conversationMemory.GetAsync(run.ResourceOwner, run.ConversationId, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var judgeView = OrchestrationPlanSnapshot.CreateAgentView(plan, step);
                judgeCandidates = OrchestrationArtifactSnapshot.CreateCandidateViews(validCandidates);
                decision = await patchJudge.SelectBestAsync(new PatchJudgeContext(
                    requirement, judgeView.Plan, judgeView.WorkItem, OrchestrationProjectIndexSnapshot.Capture(index), judgeCandidates,
                    OrchestrationArtifactSnapshot.CaptureReview(previousReview), validationFeedback, judgeHistory), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                OrchestrationArtifactSnapshot.EnsureCandidatesUnchanged(validCandidates, judgeCandidates);
                var selectedCandidateId = decision.SelectedCandidateId;
                selectedCandidate = validCandidates.FirstOrDefault(candidate =>
                    candidate.CandidateId.Equals(selectedCandidateId, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException($"PatchJudge 返回了未知候选 ID：{selectedCandidateId}");
                summary = decision.Summary;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not DurableOperationException
                and not OrchestrationArtifactIntegrityException)
            {
                // Do not turn cancelled late returns/failures into integrity checks or fallback.
                cancellationToken.ThrowIfCancellationRequested();
                // Also reject edits made before an ordinary Judge failure. Never mask cancellation
                // or durable integrity/deadline exceptions with a check in finally.
                if (judgeCandidates is not null)
                    OrchestrationArtifactSnapshot.EnsureCandidatesUnchanged(validCandidates, judgeCandidates);
                usedFallback = true;
                selectedCandidate = validCandidates[0];
                summary = $"PatchJudge 不可用，已使用确定性评分回退：{ex.Message}";
                logger.LogWarning(ex, "PatchJudge failed for work item {WorkItemId}; deterministic fallback selected {CandidateId}",
                    step.Id, selectedCandidate.CandidateId);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var knownIds = validCandidates.Select(candidate => candidate.CandidateId).ToHashSet(StringComparer.Ordinal);
        var selection = new PatchSelectionResult
        {
            WorkItemId = step.Id,
            Attempt = attempt,
            SelectedCandidateId = selectedCandidate.CandidateId,
            Summary = summary,
            UsedFallback = usedFallback,
            Candidates = candidates.ToList(),
            Scores = decision?.Scores
                .Where(score => knownIds.Contains(score.CandidateId))
                .GroupBy(score => score.CandidateId, StringComparer.Ordinal)
                .Select(group => OrchestrationArtifactSnapshot.CaptureScore(group.First()))
                .ToList() ?? []
        };
        cancellationToken.ThrowIfCancellationRequested();
        lock (run.PatchSelections)
            run.PatchSelections.Add(selection);

        await ReportAsync(progressReporter, run.RunId, AgentRunStatus.Developing, "patch.selected",
            $"已选择候选 {selectedCandidate.CandidateId}（确定性评分 {selectedCandidate.DeterministicScore:F1}）{(usedFallback ? "，使用回退策略" : string.Empty)}。",
            cancellationToken, step.Id, "PatchJudgeAgent", attempt);
        cancellationToken.ThrowIfCancellationRequested();
        return (selectedCandidate.Patch, selection);
    }

    private async Task<PatchCandidate> GenerateCandidateAsync(
        TaskPlan plan,
        TaskStep step,
        ProjectIndex index,
        WorkspaceHandle workspace,
        ReviewResult? previousReview,
        string? validationFeedback,
        int attempt,
        int candidateIndex,
        Guid runId,
        Guid conversationId,
        AgentResourceOwner owner,
        IAgentRunProgressReporter progressReporter,
        RunPolicy policy,
        CancellationToken cancellationToken)
    {
        var candidateId = $"{step.Id}-a{attempt}-c{candidateIndex + 1}";
        var strategy = CandidateStrategies[candidateIndex % CandidateStrategies.Length];
        var candidate = new PatchCandidate { CandidateId = candidateId, Strategy = strategy };
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sharedHistory = await conversationMemory.GetAsync(owner, conversationId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var developerNodeKey = LlmOperationContextFactory.DeveloperSessionAction(
                step.Id,
                candidateId,
                previousReview is not null,
                !string.IsNullOrWhiteSpace(validationFeedback),
                sessionRound: 1).NodeKey;
            var commandWorkspace = CreateDeveloperCommandWorkspace(workspace, developerNodeKey);
            var developerView = OrchestrationPlanSnapshot.CreateAgentView(plan, step);
            var developerContext = new DeveloperContext(
                developerView.WorkItem,
                developerView.Plan,
                OrchestrationProjectIndexSnapshot.Capture(index),
                OrchestrationArtifactSnapshot.CaptureReview(previousReview),
                validationFeedback,
                candidateId,
                strategy,
                conversationId,
                sharedHistory,
                commandWorkspace,
                owner);
            var suppliedPatch = developer is IDeveloperSessionRunner sessionRunner
                ? await sessionRunner.RunSessionAsync(developerContext, runId, progressReporter, cancellationToken)
                : await developer.CreatePatchAsync(developerContext, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // Apply existing admission limits before allocating a copy. Rejected candidates keep
            // their diagnostics and default empty patch, never an unvalidated producer-owned graph.
            ValidatePatch(step, suppliedPatch, index, policy);
            var ownedPatch = OrchestrationArtifactSnapshot.CapturePatch(suppliedPatch);
            ValidatePatch(step, ownedPatch, index, policy);
            candidate.Patch = ownedPatch;
            candidate.IsValid = true;
            candidate.DeterministicScore = ScoreCandidate(step, candidate.Patch);
            await ReportAsync(progressReporter, runId, AgentRunStatus.Developing, "patch.candidate.created",
                $"候选 {candidateId} 已通过确定性验证，评分 {candidate.DeterministicScore:F1}。", cancellationToken,
                step.Id, step.RequiredRole, attempt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DurableOperationException and not DurableOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            candidate.ValidationErrors.Add(ex.Message);
            await ReportAsync(progressReporter, runId, AgentRunStatus.Developing, "patch.candidate.rejected",
                $"候选 {candidateId} 被安全验证拒绝：{ex.Message}", cancellationToken,
                step.Id, step.RequiredRole, attempt, false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return candidate;
    }

    private static DeveloperCommandWorkspaceContext? CreateDeveloperCommandWorkspace(
        WorkspaceHandle workspace,
        string developerNodeKey)
    {
        if (!workspace.WorkspaceId.HasValue && !workspace.Generation.HasValue) return null;
        if (workspace.WorkspaceId is not Guid workspaceId ||
            workspace.Generation is not Guid workspaceGeneration)
        {
            throw new DurableOperationIntegrityException(
                "Developer command durability requires both WorkspaceId and WorkspaceGeneration.");
        }

        return DeveloperDurableOperationContextFactory.CreateWorkspace(
            workspaceId,
            workspaceGeneration,
            developerNodeKey);
    }

    private static void ValidateSourceIntegrationExecutionContext(
        AgentRunExecutionContext? executionContext,
        AgentJournalExecutionLease? executionLease,
        bool durableJournalConfigured)
    {
        if (executionLease is null)
        {
            if (durableJournalConfigured)
            {
                throw new DurableOperationIntegrityException(
                    "Durable source-integration storage is configured, but the job host did not install a fenced execution lease.");
            }
            return;
        }

        if (executionContext is null)
        {
            throw new DurableOperationIntegrityException(
                "A fenced execution lease cannot be used without a durable run execution context.");
        }

        if (executionContext.DeadlineAtUtc is null ||
            executionContext.RemainingRunDuration is null ||
            executionContext.MaxRunDurationSeconds is null)
        {
            throw new DurableOperationIntegrityException(
                "A fenced durable run execution context must include its frozen deadline, remaining duration, and original duration.");
        }
        if (executionContext.DeadlineAtUtc.Value.Offset != TimeSpan.Zero)
        {
            throw new DurableOperationIntegrityException(
                "The durable run deadline must use the UTC offset.");
        }
        if (executionContext.MaxRunDurationSeconds is < 1 or > 604_800)
        {
            throw new DurableOperationIntegrityException(
                "The durable run original duration is outside the supported production range.");
        }
        if (executionContext.RemainingRunDuration.Value >
            TimeSpan.FromSeconds(executionContext.MaxRunDurationSeconds.Value))
        {
            throw new DurableOperationIntegrityException(
                "The durable run remaining duration cannot exceed its frozen original duration.");
        }

        if (executionLease.RunId != executionContext.RunId ||
            executionLease.RunAttemptId != executionContext.RunAttemptId ||
            executionLease.AttemptNo != executionContext.AttemptNo)
        {
            throw new DurableOperationIntegrityException(
                "The fenced execution lease does not match the orchestrator run-attempt identity.");
        }
    }

    private static (Guid? WorkspaceId, Guid? Generation) CreateSourceWorkspaceIncarnation(
        AgentRunExecutionContext? executionContext)
    {
        if (executionContext is null) return (null, null);

        // The source workspace is not yet represented by its own durable checkpoint. Bind command
        // receipts to this run attempt and rely on the content fingerprint for drift detection so a
        // takeover can reuse only an identical source tree. A future source-integration journal can
        // replace this derived incarnation with a persisted source generation.
        return (
            OperationIdentity.CreateNodeExecutionId(executionContext.RunAttemptId, "workspace/source/id"),
            OperationIdentity.CreateNodeExecutionId(executionContext.RunAttemptId, "workspace/source/generation/v1"));
    }

    private static double ScoreCandidate(TaskStep step, CodePatch patch)
    {
        var score = 100d;
        score -= Math.Min(25, Math.Max(0, patch.Changes.Count - 1) * 5);
        score -= Math.Min(35, patch.Changes.Sum(change =>
            Math.Abs((change.NewContent?.Length ?? 0) - (change.OriginalContent?.Length ?? 0))) / 1000d);
        score -= patch.Changes.Count(change => string.IsNullOrWhiteSpace(change.UnifiedDiff)) * 8;
        score -= patch.Changes.Count(change => change.Operation == PatchOperation.Delete) * 15;

        var targets = step.TargetFiles.Select(NormalizePlanPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (targets.Count > 0)
        {
            var changed = patch.Changes.Select(change => NormalizePlanPath(change.FilePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            score += Math.Min(10, changed.Count(targets.Contains) * 3);
            score -= changed.Count(path => !targets.Contains(path)) * 3;
        }

        return Math.Clamp(score, 0, 110);
    }

    private async Task<ValidationSummary> ValidateAsync(
        string projectPath,
        string nodeKey,
        string workingDirectoryIdentity,
        Guid? workspaceId,
        Guid? workspaceGeneration,
        Guid runId,
        IAgentRunProgressReporter progressReporter,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var summary = new ValidationSummary
            {
                Restore = await dotnetTool.RestoreAsync(
                    projectPath,
                    new DurableOperationContext(nodeKey, "restore", workingDirectoryIdentity, workspaceId, workspaceGeneration),
                    cancellationToken)
            };
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(summary.Restore);
            summary.Restore = CaptureValidationCommand(summary.Restore);
            await ReportCommandAsync(progressReporter, runId, "restore", summary.Restore, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!summary.Restore.IsSuccess) return summary;

            summary.Build = await dotnetTool.BuildAsync(
                projectPath,
                new DurableOperationContext(nodeKey, "build", workingDirectoryIdentity, workspaceId, workspaceGeneration),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(summary.Build);
            summary.Build = CaptureValidationCommand(summary.Build);
            await ReportCommandAsync(progressReporter, runId, "build", summary.Build, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!summary.Build.IsSuccess) return summary;

            summary.Test = await dotnetTool.TestAsync(
                projectPath,
                new DurableOperationContext(nodeKey, "test", workingDirectoryIdentity, workspaceId, workspaceGeneration),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(summary.Test);
            summary.Test = CaptureValidationCommand(summary.Test);
            await ReportCommandAsync(progressReporter, runId, "test", summary.Test, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!summary.Test.IsSuccess) return summary;

            var configuredGates = await dotnetTool.RunConfiguredQualityGatesAsync(
                projectPath,
                new DurableOperationContext(nodeKey, "quality", workingDirectoryIdentity, workspaceId, workspaceGeneration),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(configuredGates);
            foreach (var gate in configuredGates)
            {
                // Check each producer pull; foreach disposes the enumerator on cancellation.
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentNullException.ThrowIfNull(gate.Value);
                summary.QualityGates.Add(gate.Key, CaptureValidationCommand(gate.Value));
            }
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var gate in summary.QualityGates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ReportCommandAsync(progressReporter, runId, gate.Key, gate.Value, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }
            cancellationToken.ThrowIfCancellationRequested();
            return summary;
        }
        catch (Exception ex) when (ex is not CommandProcessOutcomeIndeterminateException &&
            ContainsIndeterminateCommandProcess(ex))
        {
            // Normalize before cancellation/source settlement can mistake an adapter's wrapper
            // for proof of exit. Retain the complete original cause, not just one aggregate leaf.
            throw new CommandProcessOutcomeIndeterminateException(
                "A validation command reported an indeterminate process outcome through an exception wrapper.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DurableOperationException
            and not OrchestrationArtifactIntegrityException and not SourceIntegrationJournalException
            and not CommandProcessOutcomeIndeterminateException and not AgentBudgetExceededException
            and not AgentPromptMemoryAdmissionRejectedException)
        {
            // Drain the awaited collaborator, then discard ordinary late failures. Keep explicit
            // integrity, indeterminate-process, deadline and admission contracts authoritative.
            // Throw here (inside the source-validation callback) so its coordinator settles cancellation.
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    private static bool ContainsIndeterminateCommandProcess(Exception exception)
    {
        var pending = new Stack<Exception>();
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        pending.Push(exception);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current)) continue;
            if (current is CommandProcessOutcomeIndeterminateException) return true;
            if (current is AggregateException aggregate)
            {
                // InnerException exposes only the first aggregate cause. Walk every distinct
                // node without recursion, repeated shared-subgraph expansion or producer equality.
                foreach (var inner in aggregate.InnerExceptions) pending.Push(inner);
            }
            else if (current.InnerException is { } inner)
            {
                pending.Push(inner);
            }
        }
        return false;
    }

    // CommandResult is mutable and may be retained/reused by the tool. Own each returned value
    // before observers, later commands, or another quality entry can change its validation meaning.
    // Strings are immutable; this is not an atomic snapshot of concurrent producer writes.
    private static CommandResult CaptureValidationCommand(CommandResult command) => new()
    {
        Status = command.Status,
        FileName = command.FileName,
        Arguments = command.Arguments,
        ExitCode = command.ExitCode,
        StandardOutput = command.StandardOutput,
        StandardError = command.StandardError,
        Duration = command.Duration,
        TotalTests = command.TotalTests,
        PassedTests = command.PassedTests,
        FailedTests = command.FailedTests,
        SkippedTests = command.SkippedTests
    };

    private static ValueTask ReportCommandAsync(
        IAgentRunProgressReporter reporter,
        Guid runId,
        string command,
        CommandResult result,
        CancellationToken cancellationToken) =>
        reporter.ReportAsync(new AgentRunProgress
        {
            RunId = runId,
            Status = AgentRunStatus.Validating,
            EventType = $"validation.{command}.completed",
            Message = $"dotnet {command} {(result.IsSuccess ? "成功" : "失败")}，耗时 {result.Duration.TotalSeconds:F1} 秒。"
        }, cancellationToken);

    private async ValueTask ReportAsync(
        IAgentRunProgressReporter reporter,
        Guid runId,
        AgentRunStatus status,
        string eventType,
        string message,
        CancellationToken cancellationToken,
        string? workItemId = null,
        string? role = null,
        int? attempt = null,
        bool? approved = null)
    {
        try
        {
            await reporter.ReportAsync(new AgentRunProgress
            {
                RunId = runId,
                Status = status,
                EventType = eventType,
                Message = message,
                WorkItemId = workItemId,
                Role = role,
                Attempt = attempt,
                Approved = approved
            }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 可观测性故障不能破坏代码修改事务；记录后继续主流程。
            logger.LogWarning(ex, "Failed to publish progress event {EventType} for run {RunId}", eventType, runId);
        }
    }

    /// <summary>
    /// 清理不能产生独立代码交付物的冗余步骤，包括统一验证步骤，以及与后续开发步骤修改同一文件的纯架构前置步骤。
    /// 若后续步骤依赖被移除步骤，则把依赖安全地重连到该步骤的前置依赖。
    /// </summary>
    internal static IReadOnlyList<string> NormalizePlan(TaskPlan plan, ProjectIndex? projectIndex = null) =>
        NormalizePlanCore(plan, projectIndex, int.MaxValue);

    private static IReadOnlyList<string> NormalizePlanCore(TaskPlan plan, ProjectIndex? projectIndex, int maxDependenciesPerStep)
    {
        var byId = new Dictionary<string, TaskStep>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in plan.Steps)
        {
            if (string.IsNullOrWhiteSpace(step.Id) || !byId.TryAdd(step.Id, step))
                throw new InvalidOperationException("TaskPlan 包含空或重复的任务 Id。");
        }

        // Validate the complete supplied graph before erasing or rewiring any node. Otherwise
        // disconnected invalid validation steps, or cycles through removed steps, can disappear.
        ValidateDependencyGraph(byId);

        // Share only already-visited candidate target prefixes for this call. Keep the
        // original candidate ordering and early-match behavior, including malformed tails.
        var candidateTargets = new OrchestrationPlanTargetLookup(NormalizePlanPath);
        var removed = plan.Steps
            .Where(step => IsDeterministicValidationStep(step) || IsRedundantArchitectStep(step, plan.Steps, candidateTargets))
            .ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        if (removed.Count == 0)
        {
            EnsureEmptyRepositoryScaffoldPrecedesSource(plan, projectIndex);
            return [];
        }

        // Cache only for this normalization. Shared removed DAGs must not be expanded once
        // per path; terminal strings/order are properties of the removed node's own edges.
        var resolvedRemoved = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        void AddTerminal(HashSet<string> seen, List<string> terminals, string terminal, string ownerId)
        {
            if (seen.Contains(terminal)) return;
            // Check before growing either collection. Duplicate/case-varied edges consume
            // no new slot; the effective policy was captured before invoking collaborators.
            if (seen.Count >= maxDependenciesPerStep)
                throw new InvalidOperationException($"任务 {ownerId} 的依赖数量超过上限 {maxDependenciesPerStep}。");
            seen.Add(terminal);
            terminals.Add(terminal);
        }

        IReadOnlyList<string> Resolve(string dependencyId, string ownerId)
        {
            if (!removed.TryGetValue(dependencyId, out var removedStep))
                return [dependencyId];
            if (resolvedRemoved.TryGetValue(dependencyId, out var cached))
                return cached;

            // Explicit postorder traversal avoids consuming one call frame per removed node.
            var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { removedStep.Id };
            var pending = new Stack<(TaskStep Step, int NextDependency)>();
            pending.Push((removedStep, 0));
            while (pending.TryPop(out var frame))
            {
                var (current, nextDependency) = frame;
                if (nextDependency < current.Dependencies.Count)
                {
                    pending.Push((current, nextDependency + 1));
                    var childId = current.Dependencies[nextDependency];
                    if (removed.TryGetValue(childId, out var child) && !resolvedRemoved.ContainsKey(childId))
                    {
                        if (!visiting.Add(child.Id))
                            throw new InvalidOperationException("TaskPlan 被移除的冗余步骤包含循环依赖。");
                        pending.Push((child, 0));
                    }
                    continue;
                }

                var terminals = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var childId in current.Dependencies)
                {
                    if (removed.ContainsKey(childId))
                    {
                        foreach (var terminal in resolvedRemoved[childId])
                            AddTerminal(seen, terminals, terminal, ownerId);
                    }
                    else
                    {
                        // Preserve the original edge spelling, not the retained node's ID.
                        AddTerminal(seen, terminals, childId, ownerId);
                    }
                }
                resolvedRemoved.Add(current.Id, terminals.ToArray());
                visiting.Remove(current.Id);
            }
            return resolvedRemoved[dependencyId];
        }

        // A reachable removed node's terminals are a subset of its retained caller's
        // final union. The complete graph is acyclic, so none can be that caller itself.
        // Bound each closure as well as the union, but do not resolve disconnected nodes.
        // Stage all rewrites so an expansion-limit failure leaves the producer untouched.
        var rewrites = new List<(TaskStep Step, List<string> Dependencies)>();
        foreach (var step in plan.Steps.Where(x => !removed.ContainsKey(x.Id)))
        {
            var dependencies = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dependencyId in step.Dependencies)
            foreach (var terminal in Resolve(dependencyId, step.Id))
                if (!terminal.Equals(step.Id, StringComparison.OrdinalIgnoreCase))
                    AddTerminal(seen, dependencies, terminal, step.Id);
            rewrites.Add((step, dependencies));
        }

        foreach (var (step, dependencies) in rewrites) step.Dependencies = dependencies;
        plan.Steps.RemoveAll(x => removed.ContainsKey(x.Id));
        EnsureEmptyRepositoryScaffoldPrecedesSource(plan, projectIndex);
        return removed.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void EnsureEmptyRepositoryScaffoldPrecedesSource(TaskPlan plan, ProjectIndex? projectIndex)
    {
        if (projectIndex is null || projectIndex.Projects.Count > 0 || plan.Steps.Count < 2) return;

        var scaffold = plan.Steps
            .Where(IsProjectScaffoldStep)
            .OrderByDescending(step => step.TargetFiles.Count(IsProjectDefinitionPath))
            .ThenBy(step => plan.Steps.IndexOf(step))
            .FirstOrDefault();
        if (scaffold is null) return;

        foreach (var step in plan.Steps)
        {
            if (ReferenceEquals(step, scaffold) || IsProjectScaffoldStep(step)) continue;
            if (!step.Dependencies.Contains(scaffold.Id, StringComparer.OrdinalIgnoreCase))
                step.Dependencies.Add(scaffold.Id);
        }
    }

    private static bool IsProjectScaffoldStep(TaskStep step) =>
        step.TargetFiles.Any(IsProjectDefinitionPath) ||
        $"{step.Title} {step.Description}".Contains("scaffold", StringComparison.OrdinalIgnoreCase) ||
        step.Title.Contains("脚手架", StringComparison.OrdinalIgnoreCase) ||
        step.Title.Contains("项目结构", StringComparison.OrdinalIgnoreCase);

    private static bool IsProjectDefinitionPath(string path)
    {
        var normalized = NormalizePlanPath(path);
        return normalized.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("Directory.Build.props", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("Directory.Packages.props", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("global.json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDeterministicValidationStep(TaskStep step)
    {
        var title = step.Title.ToLowerInvariant();
        var searchable = $"{step.Title} {step.Description} {step.Module}".ToLowerInvariant();
        string[] mutationMarkers =
        [
            "实现", "新增", "添加", "创建", "修改", "更新", "删除", "修复", "重构", "补充",
            "implement", "add", "create", "update", "delete", "fix", "refactor", "change"
        ];
        string[] validationMarkers =
        [
            "构建", "编译", "还原", "测试验证", "完整测试", "运行测试", "验证",
            " build", "compile", "restore", "validate", "validation", "verification", "run tests"
        ];

        var hasMutationIntent = mutationMarkers.Any(title.Contains);
        var hasValidationIntent = validationMarkers.Any(searchable.Contains);
        return hasValidationIntent && !hasMutationIntent;
    }
    /// <summary>
    /// Architect 可以独立修改 ADR、接口或项目结构，但不能先修改一个文件，再让开发角色重复负责同一文件。
    /// 后一种计划会导致后续角色没有可生成的差异，因此在执行前移除并重连依赖。
    /// </summary>
    private static bool IsRedundantArchitectStep(TaskStep step, IReadOnlyCollection<TaskStep> allSteps,
        OrchestrationPlanTargetLookup candidateTargets)
    {
        if (!step.RequiredRole.Equals("Architect", StringComparison.OrdinalIgnoreCase) || step.TargetFiles.Count == 0)
            return false;

        var architectTargets = step.TargetFiles
            .Select(NormalizePlanPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return allSteps.Any(candidate =>
            !ReferenceEquals(candidate, step) &&
            !candidate.RequiredRole.Equals("Architect", StringComparison.OrdinalIgnoreCase) &&
            candidate.Dependencies.Contains(step.Id, StringComparer.OrdinalIgnoreCase) &&
            candidateTargets.Overlaps(candidate, architectTargets));
    }

    private static string NormalizePlanPath(string path) => path.Replace('\\', '/').Trim();

    private static string ValidatePlanPath(string path, bool allowGlob, string field)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException($"{field} 包含空路径。");
        if (Path.IsPathRooted(path))
            throw new InvalidOperationException($"{field} 必须使用相对路径：{path}");

        var normalized = NormalizePlanPath(path);
        if (normalized.Contains(':', StringComparison.Ordinal) ||
            normalized.Split('/').Any(segment => segment.Length == 0 || segment is "." or ".."))
            throw new InvalidOperationException($"{field} 包含非法路径：{path}");
        if (!allowGlob && normalized.IndexOfAny(['*', '?']) >= 0)
            throw new InvalidOperationException($"{field} 必须是具体文件，不能包含 glob：{path}");
        return normalized;
    }

    private static void ValidatePlan(TaskPlan plan, RunPolicy policy, bool allowEmptyPlan = false)
    {
        if (string.IsNullOrWhiteSpace(plan.Goal)) throw new InvalidOperationException("PlannerAgent 返回的 Goal 为空。");
        if (plan.Steps.Count == 0 && !allowEmptyPlan) throw new InvalidOperationException("PlannerAgent 没有生成可执行任务。");
        if (plan.Steps.Count > Math.Max(1, policy.MaxPlanSteps))
            throw new InvalidOperationException($"TaskPlan 包含 {plan.Steps.Count} 个工作项，超过上限 {Math.Max(1, policy.MaxPlanSteps)}。");

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targetOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in plan.Steps)
        {
            if (string.IsNullOrWhiteSpace(step.Id) || !ids.Add(step.Id))
                throw new InvalidOperationException("TaskPlan 包含空或重复的任务 Id。");
            if (step.AllowedPaths.Count == 0)
                throw new InvalidOperationException($"任务 {step.Id} 未声明 AllowedPaths，拒绝无边界写入。");
            if (step.AllowedPaths.Count > Math.Max(1, policy.MaxAllowedPathsPerStep))
                throw new InvalidOperationException($"任务 {step.Id} 的 AllowedPaths 数量超过上限 {Math.Max(1, policy.MaxAllowedPathsPerStep)}。");
            foreach (var allowedPath in step.AllowedPaths)
                ValidatePlanPath(allowedPath, allowGlob: true, $"任务 {step.Id} 的 AllowedPaths");
            if (step.TargetFiles.Count > Math.Max(1, policy.MaxTargetFilesPerStep))
                throw new InvalidOperationException($"任务 {step.Id} 的 TargetFiles 数量超过上限 {Math.Max(1, policy.MaxTargetFilesPerStep)}。");
            foreach (var targetFile in step.TargetFiles)
            {
                var normalizedTarget = ValidatePlanPath(targetFile, allowGlob: false, $"任务 {step.Id} 的 TargetFiles");
                if (!IsAllowedPath(normalizedTarget, step.AllowedPaths))
                    throw new InvalidOperationException($"任务 {step.Id} 的目标文件 {normalizedTarget} 不在 AllowedPaths 范围内。");
                if (targetOwners.TryGetValue(normalizedTarget, out var owner))
                    throw new InvalidOperationException($"目标文件 {normalizedTarget} 同时分配给任务 {owner} 和 {step.Id}，拒绝冲突所有权。");
                targetOwners[normalizedTarget] = step.Id;
            }
            if (step.Dependencies.Count > Math.Max(1, policy.MaxDependenciesPerStep))
                throw new InvalidOperationException($"任务 {step.Id} 的依赖数量超过上限 {Math.Max(1, policy.MaxDependenciesPerStep)}。");
            if (step.Dependencies.Count != step.Dependencies.Distinct(StringComparer.OrdinalIgnoreCase).Count())
                throw new InvalidOperationException($"任务 {step.Id} 包含重复依赖。");
        }

        ValidateDependencyGraph(plan.Steps.ToDictionary(step => step.Id, StringComparer.OrdinalIgnoreCase));
    }

    private static void ValidateDependencyGraph(IReadOnlyDictionary<string, TaskStep> byId)
    {
        var indegree = byId.ToDictionary(pair => pair.Key, pair => pair.Value.Dependencies.Count, StringComparer.OrdinalIgnoreCase);
        var dependents = byId.ToDictionary(pair => pair.Key, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var step in byId.Values)
        foreach (var dependency in step.Dependencies)
        {
            if (dependency is null || !dependents.TryGetValue(dependency, out var successors))
                throw new InvalidOperationException($"TaskPlan 引用了不存在的依赖：{dependency}");
            // Raw removable paths may contain repeated edges. Keep their multiplicity aligned
            // with indegree; normalization still deduplicates them under the existing policy.
            successors.Add(step.Id);
        }

        // Visit each node and edge once instead of rescanning every dependency for each node.
        var queue = new Queue<string>(indegree.Where(pair => pair.Value == 0).Select(pair => pair.Key));
        var visited = 0;
        while (queue.TryDequeue(out var id))
        {
            visited++;
            foreach (var dependent in dependents[id])
                if (--indegree[dependent] == 0) queue.Enqueue(dependent);
        }
        if (visited != byId.Count) throw new InvalidOperationException("TaskPlan 包含循环依赖。");
    }

    private static void ValidatePatch(TaskStep step, CodePatch patch, ProjectIndex index, RunPolicy policy)
    {
        if (!string.Equals(step.Id, patch.WorkItemId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"补丁 WorkItemId 与当前任务不匹配：{patch.WorkItemId}");
        if (patch.Changes.Count == 0)
            throw new InvalidOperationException($"任务 {step.Id} 没有生成任何文件修改。");
        if (patch.Changes.Count > Math.Max(1, policy.MaxPatchFiles))
            throw new InvalidOperationException($"补丁修改 {patch.Changes.Count} 个文件，超过上限 {Math.Max(1, policy.MaxPatchFiles)}。");
        var totalPatchCharacters = patch.Changes.Sum(change =>
            (long)(change.OriginalContent?.Length ?? 0) +
            (change.NewContent?.Length ?? 0) +
            (change.UnifiedDiff?.Length ?? 0));
        if (totalPatchCharacters > Math.Max(1, policy.MaxPatchCharacters))
            throw new InvalidOperationException($"补丁载荷 {totalPatchCharacters} 字符，超过上限 {Math.Max(1, policy.MaxPatchCharacters)}。");
        if (step.AllowedPaths.Count == 0)
            throw new UnauthorizedAccessException($"任务 {step.Id} 未声明允许写入路径。");

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in patch.Changes)
        {
            var filePatchCharacters =
                (long)(change.OriginalContent?.Length ?? 0) +
                (change.NewContent?.Length ?? 0) +
                (change.UnifiedDiff?.Length ?? 0);
            if (filePatchCharacters > Math.Max(1, policy.MaxFilePatchCharacters))
                throw new InvalidOperationException($"文件补丁 {change.FilePath} 的载荷 {filePatchCharacters} 字符，超过上限 {Math.Max(1, policy.MaxFilePatchCharacters)}。");
            if (string.IsNullOrWhiteSpace(change.FilePath))
                throw new InvalidOperationException("补丁包含空文件路径。");
            if (Path.IsPathRooted(change.FilePath))
                throw new UnauthorizedAccessException($"补丁路径必须为相对路径：{change.FilePath}");

            var relative = NormalizePlanPath(change.FilePath).TrimStart('/');
            if (relative.Length == 0 || relative.Split('/').Any(segment => segment is ".." or "."))
                throw new UnauthorizedAccessException($"补丁路径包含非法穿越片段：{change.FilePath}");
            if (!seenPaths.Add(relative))
                throw new InvalidOperationException($"同一补丁不能重复修改文件：{relative}");
            if (!IsAllowedPath(relative, step.AllowedPaths))
                throw new UnauthorizedAccessException($"文件 {relative} 超出工作项允许范围：{string.Join(", ", step.AllowedPaths)}");

            var source = index.Files.FirstOrDefault(file =>
                file.RelativePath.Equals(relative, StringComparison.OrdinalIgnoreCase));
            if (source?.IsSensitive == true)
                throw new InvalidOperationException($"文件包含潜在敏感信息，禁止由 LLM 修改：{relative}");
            if (source?.IsContentTruncated == true)
                throw new InvalidOperationException($"文件内容被截断，拒绝不完整覆盖：{relative}");

            switch (change.Operation)
            {
                case PatchOperation.Create:
                    if (source is not null)
                        throw new InvalidOperationException($"Create 操作的文件已存在：{relative}");
                    if (change.OriginalContentHash is not null || change.OriginalContent is not null)
                        throw new InvalidOperationException($"Create 操作不能携带原始内容或哈希：{relative}");
                    if (change.NewContent is null)
                        throw new InvalidOperationException($"Create 操作缺少 NewContent：{relative}");
                    break;

                case PatchOperation.Update:
                    ValidateExistingFilePatch(relative, change, source, requireNewContent: true);
                    if (string.Equals(change.OriginalContent, change.NewContent, StringComparison.Ordinal))
                        throw new InvalidOperationException($"Update 操作没有产生实际内容变化：{relative}");
                    break;

                case PatchOperation.Delete:
                    ValidateExistingFilePatch(relative, change, source, requireNewContent: false);
                    if (change.NewContent is not null)
                        throw new InvalidOperationException($"Delete 操作的 NewContent 必须为 null：{relative}");
                    break;

                default:
                    throw new InvalidOperationException($"未知 PatchOperation：{change.Operation}");
            }

            ValidateTestIntegrity(step, relative, change, source);
        }
    }

    private static void ValidateExistingFilePatch(
        string relative,
        FilePatch change,
        ProjectFileEntry? source,
        bool requireNewContent)
    {
        if (source is null)
            throw new InvalidOperationException($"补丁引用了索引中不存在的文件：{relative}");
        if (string.IsNullOrWhiteSpace(change.OriginalContentHash))
            throw new InvalidOperationException($"更新或删除必须提供 originalContentHash：{relative}");
        if (!source.ContentHash.Equals(change.OriginalContentHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"补丁原始哈希与项目索引不一致：{relative}");
        if (change.OriginalContent is null || !source.Content.Equals(change.OriginalContent, StringComparison.Ordinal))
            throw new InvalidOperationException($"补丁必须包含与索引完全一致的 originalContent：{relative}");
        if (requireNewContent && change.NewContent is null)
            throw new InvalidOperationException($"Update 操作缺少 NewContent：{relative}");
    }

    internal static void ValidateTestIntegrity(TaskStep step, string relative, FilePatch change, ProjectFileEntry? source)
    {
        if (!step.RequiredRole.Equals("BuildFixer", StringComparison.OrdinalIgnoreCase)) return;
        var oldText = change.OriginalContent ?? source?.Content ?? string.Empty;
        var newText = change.NewContent ?? string.Empty;
        var isTest = oldText.Contains("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase) ||
                     oldText.Contains("<IsTestProject>true", StringComparison.OrdinalIgnoreCase) ||
                     relative.Contains("test", StringComparison.OrdinalIgnoreCase) ||
                     oldText.Contains("[Fact", StringComparison.OrdinalIgnoreCase) || oldText.Contains("[Test", StringComparison.OrdinalIgnoreCase);
        if (change.Operation == PatchOperation.Delete && (isTest || relative.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"BuildFixer 禁止删除测试或项目文件：{relative}");
        string[] skipMarkers = ["Skip =", "Skip=", "[Ignore", ".Skip(", "Explicit = true"];
        if (skipMarkers.Any(marker => newText.Contains(marker, StringComparison.OrdinalIgnoreCase) && !oldText.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"BuildFixer 禁止新增 Skip/Ignore：{relative}");
        if (newText.Contains("<IsTestProject>false", StringComparison.OrdinalIgnoreCase) && !oldText.Contains("<IsTestProject>false", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"BuildFixer 禁止将 IsTestProject 改为 false：{relative}");
        string[] testDependencies = ["Microsoft.NET.Test.Sdk", "xunit", "NUnit", "MSTest"];
        if (testDependencies.Any(dep => oldText.Contains(dep, StringComparison.OrdinalIgnoreCase) && !newText.Contains(dep, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"BuildFixer 禁止删除测试依赖：{relative}");
        string[] exclusionMarkers = ["<ProjectReference Remove=", "<Compile Remove=", "<DefaultItemExcludes>", "<DefaultItemExcludes Condition="];
        if (exclusionMarkers.Any(marker => newText.Contains(marker, StringComparison.OrdinalIgnoreCase) &&
                                           !oldText.Contains(marker, StringComparison.OrdinalIgnoreCase)) &&
            newText.Contains("test", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"BuildFixer 禁止从项目中排除测试：{relative}");
        if ((relative.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)) &&
            RemovedTestBearingLines(oldText, newText))
            throw new InvalidOperationException($"BuildFixer 禁止从解决方案中移除测试项目：{relative}");
        string[] ineffectiveAssertions = ["Assert.True(true", "Assert.False(false", "Assert.NotNull(new object", "Assert.Empty(Array.Empty"];
        if (ineffectiveAssertions.Any(marker => newText.Contains(marker, StringComparison.OrdinalIgnoreCase) && !oldText.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"BuildFixer 禁止把失败断言改为无效断言：{relative}");
    }

    private static bool RemovedTestBearingLines(string oldText, string newText)
    {
        var oldLines = oldText.Replace("\r\n", "\n").Split('\n')
            .Select(x => x.Trim()).Where(x => x.Contains("test", StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newLines = newText.Replace("\r\n", "\n").Split('\n')
            .Select(x => x.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return oldLines.Any(line => !newLines.Contains(line));
    }

    private static List<string> BuildRepairAllowedPaths(TaskPlan plan, ProjectIndex repairIndex, AgentRunResult result, string feedback)
    {
        ArgumentNullException.ThrowIfNull(feedback);
        // Reuse the existing validated configuration ceiling; never truncate into partial authority.
        if (feedback.Length > AgentOptions.MaximumValidationFeedbackCharacters)
            throw new InvalidOperationException(RepairDiagnosticBudgetMessage);

        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in result.Changes.SelectMany(x => x.Changes)) allowed.Add(NormalizePlanPath(change.FilePath));
        foreach (var file in repairIndex.Files)
            if (plan.Steps.Any(step => IsAllowedPath(NormalizePlanPath(file.RelativePath), step.AllowedPaths)))
                allowed.Add(NormalizePlanPath(file.RelativePath));
        try
        {
            // MatchCollection is lazy: keep the entire enumeration inside the fail-closed boundary.
            foreach (Match match in RepairDiagnosticPattern.Matches(feedback))
            {
                var candidate = match.Groups["path"].Value.Trim().Replace('\\', '/');
                if (Path.IsPathRooted(candidate)) candidate = NormalizePlanPath(Path.GetRelativePath(repairIndex.ProjectPath, candidate));
                if (!candidate.StartsWith("..", StringComparison.Ordinal) && repairIndex.Files.Any(x => x.RelativePath.Equals(candidate, StringComparison.OrdinalIgnoreCase))) allowed.Add(candidate);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Never expose the exception's input, retry, or return the already accumulated scope.
            throw new InvalidOperationException(RepairDiagnosticBudgetMessage);
        }
        if (allowed.Count == 0) throw new InvalidOperationException("无法从原始工作项、已修改文件和失败诊断计算 BuildFixer 权限。");
        return allowed.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsAllowedPath(string relativePath, IEnumerable<string> patterns)
    {
        const string budgetMessage = "Allowed-path matching exceeded its safety budget.";
        ArgumentNullException.ThrowIfNull(relativePath);
        if (relativePath.Length > DeveloperSessionCompletionArtifactProtocol.MaximumFilePathCharacters)
            throw new InvalidOperationException(budgetMessage);
        foreach (var rawPattern in patterns)
        {
            // Check raw length before trimming/escaping or an unrestricted-pattern shortcut.
            ArgumentNullException.ThrowIfNull(rawPattern);
            if (rawPattern.Length > DeveloperSessionCompletionArtifactProtocol.MaximumFilePathCharacters)
                throw new InvalidOperationException(budgetMessage);
            var pattern = NormalizePlanPath(rawPattern).TrimStart('/');
            if (pattern is "**" or "*") return true;
            var regex = @"\A" + Regex.Escape(pattern)
                .Replace(@"\*\*", ".*")
                .Replace(@"\*", "[^/]*")
                .Replace(@"\?", "[^/]") + @"\z";
            try
            {
                if (Regex.IsMatch(relativePath, regex,
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
                        TimeSpan.FromMilliseconds(250)))
                    return true;
            }
            catch (Exception error) when (error is RegexMatchTimeoutException or NotSupportedException)
            {
                // A failed policy evaluation must not continue to a later permissive pattern.
                throw new InvalidOperationException(budgetMessage);
            }
        }

        return false;
    }

    private async Task RememberTerminalSuccessBestEffortAsync(AgentRunResult result)
    {
        try
        {
            await RememberAsync(
                result.ResourceOwner,
                result.RunId,
                result.ConversationId,
                "integration/succeeded",
                ConversationEntryType.Integration,
                "IntegrationAgent",
                "所有补丁已集成并通过 restore/build/test。",
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Conversation memory is auxiliary after the durable source journal reaches a success
            // terminal. The RunAttempt owner will still persist the authoritative run outcome.
            logger.LogError(ex, "Failed to persist terminal integration conversation event for run {RunId}", result.RunId);
        }
    }

    private async Task RememberAsync(AgentResourceOwner owner, Guid runId, Guid conversationId, string eventKey, ConversationEntryType type, string role, string content, CancellationToken cancellationToken, string? recipientRole = null) =>
        await conversationMemory.AddAsync(owner, new ConversationEntry
        {
            Id = OperationIdentity.CreateConversationEntryId(runId, eventKey),
            RunId = runId,
            ConversationId = conversationId,
            Type = type,
            Role = role,
            RecipientRole = recipientRole,
            Content = content
        }, cancellationToken);

    private async Task RollbackAllAsync(
        Stack<PatchRollbackToken> tokens,
        IProjectLockLease? sourceMutationLease,
        CancellationToken cancellationToken)
    {
        while (tokens.TryPop(out var token))
        {
            try
            {
                if (sourceMutationLease is not null)
                {
                    await sourceMutationLease.EnsureActiveAsync(cancellationToken);
                    await patchApplier.RollbackAsync(token, sourceMutationLease, cancellationToken);
                }
                else
                {
                    await patchApplier.RollbackAsync(token, cancellationToken);
                }
            }
            catch (ProjectLockLeaseLostException exception)
            {
                logger.LogCritical(
                    exception,
                    "Rollback token {TokenId} was not executed because source mutation lease ownership was lost.",
                    token.Id);
                break;
            }
            catch (Exception exception)
            {
                logger.LogCritical(exception, "Rollback token {TokenId} failed", token.Id);
            }
        }
    }

    private async Task<ApprovalCandidateCommit> CreateOrRecoverApprovalCandidateAsync(
        WorkspaceHandle workspace,
        IReadOnlyList<CodePatch> patches,
        string message,
        IProjectLockLease projectLock,
        CancellationToken cancellationToken)
    {
        var worktreeRoot = workspace.WorktreeRoot
            ?? throw new InvalidOperationException("审批候选提交缺少 Git worktree root。");
        var baseHeadSha = workspace.BaseHeadSha
            ?? throw new InvalidOperationException("审批候选提交缺少基线 HEAD。");
        if (!ApprovalGitEvidence.IsFullObjectId(baseHeadSha))
            throw new InvalidOperationException("审批候选提交的基线 HEAD 不是完整 Git object ID。");

        var fingerprint = sourceIntegrationFingerprintProvider.Create(patches);
        var observedPostTree = await sourceIntegrationFingerprintProvider.ObserveTreeHashAsync(
            workspace.RootPath,
            fingerprint.AffectedPaths,
            cancellationToken);
        if (!string.Equals(observedPostTree, fingerprint.PostTreeHash, StringComparison.Ordinal))
            throw new InvalidOperationException("隔离工作区内容与待审批 patch fingerprint 不一致，拒绝创建或恢复候选提交。");

        var expectedPaths = MapProjectPathsToRepositoryPaths(
            fingerprint.AffectedPaths,
            workspace.ProjectRelativePath);
        var expectedPathsHash = ApprovalGitEvidence.HashPaths(expectedPaths);
        var expectedReference = $"refs/heads/{workspace.TemporaryBranch}";
        var currentHead = await gitTool.GetHeadShaAsync(worktreeRoot, cancellationToken)
            ?? throw new InvalidOperationException("无法读取待审批 worktree HEAD。");
        if (!ApprovalGitEvidence.IsFullObjectId(currentHead))
            throw new InvalidOperationException("待审批 worktree HEAD 不是完整 Git object ID。");

        await VerifyCandidateReferenceAsync(worktreeRoot, expectedReference, currentHead, cancellationToken);
        CommandResult diff;
        if (string.Equals(currentHead, baseHeadSha, StringComparison.OrdinalIgnoreCase))
        {
            var changedFiles = await gitTool.GetChangedFilesAsync(worktreeRoot, cancellationToken);
            EnsureExactApprovalPaths(changedFiles, expectedPaths, "隔离工作区修改路径与 patch fingerprint 不一致");
            diff = await gitTool.DiffAsync(worktreeRoot, cancellationToken);
            if (!diff.IsSuccess)
                throw new InvalidOperationException("无法生成审批 Diff：" + diff.StandardError);

            await projectLock.EnsureActiveAsync(cancellationToken);
            var commit = await gitTool.CommitAsync(worktreeRoot, message, expectedPaths, projectLock, cancellationToken);
            if (!commit.IsSuccess)
                throw new InvalidOperationException("创建待审批 Commit 失败：" + commit.StandardError);
            currentHead = await gitTool.GetHeadShaAsync(worktreeRoot, cancellationToken)
                ?? throw new InvalidOperationException("Git commit 已执行，但无法读取待审批 Commit SHA。");
        }
        else
        {
            // A previous process may have committed successfully and crashed before publishing the
            // approval checkpoint. Recover only when the complete Git identity is provable.
            diff = await gitTool.DiffAsync(worktreeRoot, baseHeadSha, currentHead, cancellationToken);
            if (!diff.IsSuccess)
                throw new InvalidOperationException("无法生成已恢复候选提交的审批 Diff：" + diff.StandardError);
        }

        if (!ApprovalGitEvidence.IsFullObjectId(currentHead))
            throw new InvalidOperationException("待审批 Commit SHA 不是完整 Git object ID。");
        await VerifyCandidateReferenceAsync(worktreeRoot, expectedReference, currentHead, cancellationToken);

        var status = await gitTool.StatusAsync(worktreeRoot, cancellationToken);
        if (!status.IsSuccess || status.StandardOutput.Length != 0)
            throw new InvalidOperationException("待审批 Commit 后 worktree 不是可证明的 clean 状态，拒绝发布审批检查点。");
        var parentSha = await gitTool.GetCommitParentShaAsync(worktreeRoot, currentHead, cancellationToken);
        if (!string.Equals(parentSha, baseHeadSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("待审批 Commit 的 parent 与冻结基线不一致，拒绝恢复或发布审批检查点。");
        var treeSha = await gitTool.GetTreeShaAsync(worktreeRoot, currentHead, cancellationToken);
        if (!ApprovalGitEvidence.IsFullObjectId(treeSha))
            throw new InvalidOperationException("无法读取待审批 Commit tree object ID。");
        var observedMessage = await gitTool.GetCommitMessageAsync(worktreeRoot, currentHead, cancellationToken);
        if (observedMessage is null ||
            !string.Equals(
                ApprovalGitEvidence.NormalizeMessage(observedMessage),
                ApprovalGitEvidence.NormalizeMessage(message),
                StringComparison.Ordinal))
            throw new InvalidOperationException("待审批 Commit message 与本次候选身份不一致，拒绝恢复或发布审批检查点。");
        var committedPaths = await gitTool.GetChangedFilesBetweenAsync(
            worktreeRoot,
            baseHeadSha,
            currentHead,
            cancellationToken);
        if (committedPaths is null)
            throw new InvalidOperationException("无法读取待审批 Commit 的 changed-path evidence。");
        EnsureExactApprovalPaths(committedPaths, expectedPaths, "待审批 Commit 包含非预期路径或缺少预期路径");

        observedPostTree = await sourceIntegrationFingerprintProvider.ObserveTreeHashAsync(
            workspace.RootPath,
            fingerprint.AffectedPaths,
            cancellationToken);
        if (!string.Equals(observedPostTree, fingerprint.PostTreeHash, StringComparison.Ordinal))
            throw new InvalidOperationException("待审批 Commit 后受影响路径内容与冻结 patch fingerprint 不一致。");

        return new ApprovalCandidateCommit(
            currentHead.ToLowerInvariant(),
            parentSha!.ToLowerInvariant(),
            treeSha!.ToLowerInvariant(),
            expectedPaths,
            diff.StandardOutput,
            fingerprint.PatchSetHash,
            fingerprint.PostTreeHash,
            expectedPathsHash);
    }

    private async Task VerifyCandidateReferenceAsync(
        string worktreeRoot,
        string expectedReference,
        string expectedHead,
        CancellationToken cancellationToken)
    {
        var currentReference = await gitTool.GetCurrentReferenceAsync(worktreeRoot, cancellationToken);
        if (!string.Equals(currentReference, expectedReference, StringComparison.Ordinal))
            throw new InvalidOperationException("待审批 worktree 不再位于冻结的临时分支，拒绝自动恢复候选提交。");
        var referenceHead = await gitTool.GetReferenceObjectIdAsync(
            worktreeRoot,
            expectedReference,
            cancellationToken);
        if (!string.Equals(referenceHead, expectedHead, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("待审批临时分支 ref 与 worktree HEAD 不一致，拒绝自动恢复候选提交。");
    }

    private static IReadOnlyList<string> MapProjectPathsToRepositoryPaths(
        IReadOnlyList<string> projectPaths,
        string projectRelativePath)
    {
        var prefix = projectRelativePath.Replace('\\', '/').Trim('/');
        if (prefix is "." or "") prefix = string.Empty;
        if (prefix.Length > 0 &&
            (Path.IsPathRooted(prefix) || prefix.Any(char.IsControl) ||
             prefix.Split('/', StringSplitOptions.None).Any(segment => segment.Length == 0 || segment is "." or "..")))
            throw new InvalidOperationException("工作区 project-relative path 非法，无法建立审批 Git evidence。");
        return projectPaths
            .Select(path => prefix.Length == 0 ? path.Replace('\\', '/') : $"{prefix}/{path.Replace('\\', '/')}")
            .ToArray();
    }

    private static void EnsureExactApprovalPaths(
        IReadOnlyCollection<string> observed,
        IReadOnlyCollection<string> expected,
        string message)
    {
        string observedHash;
        string expectedHash;
        try
        {
            observedHash = ApprovalGitEvidence.HashPaths(observed);
            expectedHash = ApprovalGitEvidence.HashPaths(expected);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException(message + "；路径 evidence 非法。", exception);
        }
        if (!string.Equals(observedHash, expectedHash, StringComparison.Ordinal))
            throw new InvalidOperationException(message + "，拒绝继续。 ");
    }

    private static string BuildRiskSummary(IEnumerable<CodePatch> patches)
    {
        var changes = patches.SelectMany(x => x.Changes).ToArray();
        var deletes = changes.Count(x => x.Operation == PatchOperation.Delete);
        var projectFiles = changes.Count(x => x.FilePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || x.FilePath.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || x.FilePath.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase));
        var testFiles = changes.Count(x => x.FilePath.Contains("test", StringComparison.OrdinalIgnoreCase));
        return $"变更 {changes.Length} 个文件；删除 {deletes} 个；项目/解决方案文件 {projectFiles} 个；疑似测试文件 {testFiles} 个。";
    }

    private static string BuildValidationFeedback(ValidationSummary summary, int maximumCharacters)
    {
        // Retain the same head and final diagnostics without materializing all command outputs first.
        var feedback = new BoundedTextBuffer(maximumCharacters);
        AppendCommand(feedback, "RESTORE", summary.Restore?.StandardOutput, summary.Restore?.StandardError);
        feedback.Append("\n");
        AppendCommand(feedback, "BUILD", summary.Build?.StandardOutput, summary.Build?.StandardError);
        feedback.Append("\n");
        AppendCommand(feedback, "TEST", summary.Test?.StandardOutput, summary.Test?.StandardError);
        feedback.Append("\n");

        var firstGate = true;
        foreach (var gate in summary.QualityGates)
        {
            if (!firstGate) feedback.Append("\n");
            firstGate = false;
            // Unlike absent base stages, a null configured gate result must still fail closed.
            AppendCommand(feedback, gate.Key.ToUpperInvariant(), gate.Value.StandardOutput, gate.Value.StandardError);
        }
        return feedback.ToString();

        static void AppendCommand(BoundedTextBuffer buffer, string label, string? stdout, string? stderr)
        {
            buffer.Append(label.AsSpan());
            buffer.Append(":\n");
            buffer.Append(stdout.AsSpan());
            buffer.Append("\n");
            buffer.Append(stderr.AsSpan());
        }
    }

    private static string ComputePatchFingerprint(CodePatch patch)
    {
        var canonical = new StringBuilder();
        foreach (var change in patch.Changes.OrderBy(item => NormalizePlanPath(item.FilePath), StringComparer.OrdinalIgnoreCase))
        {
            canonical.Append(NormalizePlanPath(change.FilePath)).Append('\0')
                .Append((int)change.Operation).Append('\0')
                .Append(change.OriginalContentHash).Append('\0')
                .Append(change.NewContent).Append('\0');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }

    private sealed record ApprovalCandidateCommit(
        string CommitSha,
        string ParentSha,
        string TreeSha,
        IReadOnlyList<string> ChangedFiles,
        string Diff,
        string PatchSetHash,
        string PostTreeHash,
        string AffectedPathsHash);

    private sealed record WorkItemExecution(TaskStep Step, CodePatch Patch, ReviewResult Review);
    private sealed class MaxIterationsExceededException(string message) : Exception(message);
}










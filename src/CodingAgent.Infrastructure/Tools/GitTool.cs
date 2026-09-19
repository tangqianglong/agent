using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Workspaces;

namespace CodingAgent.Infrastructure.Tools;

public sealed class GitTool : IGitTool
{
    // Match the assignment marker, not its value: Git permits values that
    // differ from regex whitespace rules, including an empty assignment.
    private static readonly Regex RiskyAttribute = new(
        @"(^|\s)[-!]?(filter|merge)(=|\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private const string WorkspaceMarkerExclusionPathspec =
        $":(top,literal,exclude){WorkspaceMarkerStore.FileName}";
    private const string WorkspaceMarkerLiteralPathspec =
        $":(top,literal){WorkspaceMarkerStore.FileName}";
    private readonly IShellTool _shell;
    private readonly int _maxAttributeScanDirectories;
    private readonly int _maxAttributeFileBytes;

    public GitTool(IShellTool shell) : this(shell, new AgentOptions()) { }
    public GitTool(IShellTool shell, AgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _shell = shell;
        _maxAttributeScanDirectories = options.MaxWorkspaceFiles;
        _maxAttributeFileBytes = options.MaxIndexFileBytes;
    }

    public bool SupportsAtomicReferenceUpdates => true;
    public bool SupportsWorktreeCustody => true;

    public async Task<IGitWorktreeCustodyLease> AcquireWorktreeCustodyAsync(
        string projectPath,
        string expectedReferenceName,
        IProjectLockLease mutationLease,
        TimeSpan acquisitionTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mutationLease);
        if (!IsSafeBranchReferenceName(expectedReferenceName))
        {
            throw new GitWorktreeCustodyUnavailableException(
                "Git worktree custody requires a canonical refs/heads/* target.");
        }
        if (acquisitionTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(acquisitionTimeout));

        await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
        var gitDirectoryResult = await _shell.ExecuteAsync(
            CreateCommand(projectPath, ["rev-parse", "--absolute-git-dir"]),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var gitDirectory = ParseGitPathEvidence(gitDirectoryResult);
        if (gitDirectory is null)
            throw new GitWorktreeCustodyUnavailableException(
                "Git did not return a clean, valid worktree-specific repository directory.");
        if (!Directory.Exists(gitDirectory))
            throw new GitWorktreeCustodyUnavailableException("The Git worktree-specific repository directory does not exist.");

        await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
        return await GitWorktreeCustodyLease.AcquireAsync(
            CreateCommand(projectPath, ["update-index", "--index-info"]),
            CreateCommand(projectPath, ["update-ref", "--stdin"]),
            Path.Combine(gitDirectory, "index.lock"),
            Path.Combine(gitDirectory, "HEAD.lock"),
            expectedReferenceName,
            mutationLease,
            acquisitionTimeout,
            cancellationToken);
    }

    public async Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken)
    {
        var result = await _shell.ExecuteAsync(
            CreateCommand(projectPath, ["rev-parse", "--is-inside-work-tree"]), cancellationToken);
        // Git can exit successfully while reporting false (for example inside its metadata directory).
        // Only complete, diagnostic-free affirmative evidence authorizes worktree behavior.
        return result.IsSuccess && result.ExitCode == 0 && result.StandardError == string.Empty &&
               result.StandardOutput is "true" or "true\n" or "true\r\n";
    }

    public async Task<CommandResult> ValidateRepositorySafetyAsync(string projectPath, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rootResult = await _shell.ExecuteAsync(CreateCommand(projectPath, ["rev-parse", "--show-toplevel"]), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var repositoryRoot = ParseGitPathEvidence(rootResult);
            if (repositoryRoot is null)
                return rootResult is { IsSuccess: false } ? rootResult
                    : Rejected("Git 未返回可信的仓库根目录，无法完成安全扫描。", "safety-check");
            if (!Directory.Exists(repositoryRoot))
                return Rejected($"Git 仓库根目录不存在：{repositoryRoot}", "safety-check");

            var reservedMarkerPath = Path.Combine(repositoryRoot, WorkspaceMarkerStore.FileName);
            if (File.Exists(reservedMarkerPath) || Directory.Exists(reservedMarkerPath))
            {
                return Rejected(
                    $"仓库根目录使用了 Agent 保留的工作区 marker 名称：{WorkspaceMarkerStore.FileName}",
                    "safety-check");
            }

            var markerInHead = await _shell.ExecuteAsync(
                CreateCommand(repositoryRoot, ["ls-tree", "-z", "--name-only", "HEAD", "--", WorkspaceMarkerLiteralPathspec]),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (markerInHead is { IsSuccess: false })
                return markerInHead;
            // Missing/diagnostic output is not proof that the reserved marker is absent.
            if (markerInHead is not { Status: CommandExecutionStatus.Succeeded, ExitCode: 0, StandardOutput: { }, StandardError: "" })
                return Rejected("Git 未返回可信的保留 marker 检查结果，无法完成安全扫描。", "safety-check");
            if (markerInHead.StandardOutput.Length != 0)
            {
                return Rejected(
                    $"仓库 HEAD 使用了 Agent 保留的工作区 marker 名称：{WorkspaceMarkerStore.FileName}",
                    "safety-check");
            }

            // 直接读取当前工作树中的 attributes，避免在第一次 status/worktree checkout 前触发 filter。
            var workingTreeCheck = ScanWorkingTreeAttributes(repositoryRoot, cancellationToken);
            if (workingTreeCheck is not null) return workingTreeCheck;

            cancellationToken.ThrowIfCancellationRequested();
            var commonDirectoryResult = await _shell.ExecuteAsync(
                CreateCommand(repositoryRoot, ["rev-parse", "--git-common-dir"]), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var commonDirectory = ParseGitPathEvidence(commonDirectoryResult, repositoryRoot);
            if (commonDirectory is null)
                return commonDirectoryResult is { IsSuccess: false } ? commonDirectoryResult
                    : Rejected("Git 未返回可信的 common directory，无法完成安全扫描。", "safety-check");
            var infoCheck = ScanAttributeFile(Path.Combine(commonDirectory, "info", "attributes"), cancellationToken);
            if (infoCheck is not null) return infoCheck;

            // 从 HEAD 的 blob 直接 grep 所有 .gitattributes；git grep <tree> 不进行 checkout/clean/smudge。
            // Attribute parsing can honor a driver in NUL-bearing bytes. Never skip
            // such blobs as binary: a no-match result is safety admission evidence.
            // Case-variant attribute names can be active on case-insensitive
            // worktrees even when the current worktree has no such file.
            // Any driver assignment is unsafe regardless of its value.
            cancellationToken.ThrowIfCancellationRequested();
            var grep = await _shell.ExecuteAsync(CreateCommand(repositoryRoot,
            [
                "grep", "-a", "-n", "-E",
                "(^|[[:space:]])[-!]?(filter|merge)(=|[[:space:]]|$)",
                "HEAD", "--", ":(icase).gitattributes", ":(glob,icase)**/.gitattributes"
            ]), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (grep is null)
                return Rejected("Git 未返回 attributes 检查结果，无法完成安全扫描。", "safety-check");
            // Exit 1 alone is not proof of no matches: native Git can report
            // unreadable input on stderr and still exit 1. Require complete evidence.
            if (grep.Status == CommandExecutionStatus.Failed && grep.ExitCode == 1 &&
                grep.StandardOutput == string.Empty && grep.StandardError == string.Empty)
                return Succeeded("repository-safety-check");
            if (grep.IsSuccess)
                return Rejected("仓库提交中包含 Git filter 或 merge driver 属性；为避免 checkout/cherry-pick 启动宿主进程，已拒绝执行。", "safety-check");
            return new CommandResult
            {
                Status = CommandExecutionStatus.Failed,
                FileName = "git",
                Arguments = "repository-safety-check",
                ExitCode = grep.ExitCode,
                StandardError = "无法完成 Git attributes 安全扫描：" + grep.StandardError,
                StandardOutput = grep.StandardOutput,
                Duration = grep.Duration
            };
        }
        catch (IOException exception)
        {
            return Rejected("读取 Git attributes 时发生 I/O 错误，已按不安全仓库拒绝：" + exception.Message, "safety-check");
        }
        catch (UnauthorizedAccessException exception)
        {
            return Rejected("无权读取 Git attributes，已按不安全仓库拒绝：" + exception.Message, "safety-check");
        }
        catch (ArgumentException exception)
        {
            return Rejected("Git attributes 路径无效，已按不安全仓库拒绝：" + exception.Message, "safety-check");
        }
        catch (NotSupportedException exception)
        {
            return Rejected("Git attributes 路径不受支持，已按不安全仓库拒绝：" + exception.Message, "safety-check");
        }
    }

    public async Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken)
    {
        return await ReadObjectIdentityAsync(projectPath, "HEAD", cancellationToken);
    }

    public async Task<string?> GetHeadCommitMessageAsync(string projectPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _shell.ExecuteAsync(CreateCommand(projectPath, ["log", "-1", "--format=%B"]), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // A matching operation marker is not evidence if command execution is untrusted.
        // This admits execution only; output completeness needs separate truncation provenance.
        return result is { Status: CommandExecutionStatus.Succeeded, ExitCode: 0, StandardError: "", StandardOutput: not null }
            ? NormalizeCommitMessageOutput(result.StandardOutput)
            : null;
    }

    public async Task<string?> GetCommitMessageAsync(
        string projectPath,
        string revision,
        CancellationToken cancellationToken)
    {
        if (!IsSafeRevision(revision)) return null;
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _shell.ExecuteAsync(
            // Use the already authorized log capability; show is intentionally not allowed.
            // Bound the read to this revision and keep it separate from path arguments.
            CreateCommand(projectPath, ["log", "-1", "--format=%B", revision, "--"]),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return result is { Status: CommandExecutionStatus.Succeeded, ExitCode: 0, StandardError: "", StandardOutput: not null }
            ? NormalizeCommitMessageOutput(result.StandardOutput)
            : null;
    }

    public async Task<string?> GetCommitParentShaAsync(
        string projectPath,
        string revision,
        CancellationToken cancellationToken)
    {
        if (!IsSafeRevision(revision)) return null;
        return await ReadObjectIdentityAsync(projectPath, $"{revision}^", cancellationToken);
    }

    public async Task<string?> GetTreeShaAsync(string projectPath, string revision, CancellationToken cancellationToken)
    {
        if (!IsSafeRevision(revision)) return null;
        return await ReadObjectIdentityAsync(projectPath, $"{revision}^{{tree}}", cancellationToken);
    }

    private async Task<string?> ReadObjectIdentityAsync(
        string projectPath,
        string expression,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _shell.ExecuteAsync(
            CreateCommand(projectPath, ["rev-parse", expression]), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // Approval/recovery compares these identities to frozen evidence. A plausible
        // stdout alone cannot authorize mutation or cleanup after an incomplete read.
        if (result is not { IsSuccess: true, ExitCode: 0, StandardError: "", StandardOutput: { Length: >= 40 and <= 66 } })
            return null;

        var text = result.StandardOutput;
        var objectId = text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2]
            : text.EndsWith('\n') ? text[..^1] : text;
        // Accept one optional Git line ending, not arbitrary whitespace or extra rows.
        return IsFullObjectId(objectId) && objectId.Any(ch => ch != '0')
            ? objectId.ToLowerInvariant()
            : null;
    }

    public async Task<string?> GetCurrentReferenceAsync(
        string projectPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _shell.ExecuteAsync(
            CreateCommand(projectPath, ["symbolic-ref", "-q", "HEAD"]),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return ParseCurrentBranchIdentity(result, fullReference: true);
    }

    private static string? ParseCurrentBranchIdentity(CommandResult? result, bool fullReference)
    {
        // Identity comparisons must not trust plausible stdout from an incomplete or
        // contradictory execution. Keep the existing canonical-ref length policy.
        if (result is not { Status: CommandExecutionStatus.Succeeded, ExitCode: 0, StandardError: "", StandardOutput: { Length: <= 1026 } })
            return null;

        var text = result.StandardOutput;
        // Git emits no bytes for a detached --show-current read; a blank row is not
        // equivalent. Only nonempty identities may have one optional line ending.
        if (!fullReference && text.Length == 0) return string.Empty;
        var identity = text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2]
            : text.EndsWith('\n') ? text[..^1] : text;
        if (identity.Length == 0) return null;
        var referenceName = fullReference ? identity : "refs/heads/" + identity;
        return IsSafeBranchReferenceName(referenceName) ? identity : null;
    }

    public async Task<string?> GetReferenceObjectIdAsync(
        string projectPath,
        string referenceName,
        CancellationToken cancellationToken)
    {
        var inspection = await InspectReferenceAsync(projectPath, referenceName, cancellationToken);
        return inspection.Status == GitInspectionStatus.Found ? inspection.ObjectId : null;
    }

    public async Task<GitReferenceInspectionResult> InspectReferenceAsync(
        string repositoryRoot,
        string referenceName,
        CancellationToken cancellationToken)
    {
        if (!IsSafeReferenceName(referenceName))
        {
            return new GitReferenceInspectionResult
            {
                Status = GitInspectionStatus.Failed,
                ReferenceName = referenceName,
                StandardError = "Git reference name is invalid."
            };
        }

        var existence = await _shell.ExecuteAsync(
            CreateCommand(repositoryRoot, ["show-ref", "--verify", "--quiet", referenceName]),
            cancellationToken);
        // Quiet output is authoritative only when both pipes and the execution outcome
        // agree. A diagnostic-bearing exit 1 cannot prove that a retained ref is absent.
        if (existence is not { Status: CommandExecutionStatus.Succeeded, ExitCode: 0, StandardOutput: "", StandardError: "" })
        {
            return new GitReferenceInspectionResult
            {
                Status = IsCleanReferenceAbsence(existence) ? GitInspectionStatus.Missing : GitInspectionStatus.Failed,
                ReferenceName = referenceName,
                StandardError = existence?.StandardError ?? "Git reference existence evidence is unavailable."
            };
        }

        var result = await _shell.ExecuteAsync(
            CreateCommand(repositoryRoot, ["show-ref", "--verify", "--hash", referenceName]),
            cancellationToken);
        if (result is { Status: CommandExecutionStatus.Succeeded })
        {
            var text = result is { ExitCode: 0, StandardError: "", StandardOutput: { Length: >= 40 and <= 66 } }
                ? result.StandardOutput : string.Empty;
            var objectId = text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2]
                : text.EndsWith('\n') ? text[..^1] : text;
            // One optional line ending is allowed, not Trim() forgiveness, extra rows,
            // diagnostics, or the all-zero sentinel that does not identify an object.
            return IsFullObjectId(objectId) && objectId.Any(ch => ch != '0')
                ? new GitReferenceInspectionResult
                {
                    Status = GitInspectionStatus.Found,
                    ReferenceName = referenceName,
                    ObjectId = objectId.ToLowerInvariant()
                }
                : new GitReferenceInspectionResult
                {
                    Status = GitInspectionStatus.Failed,
                    ReferenceName = referenceName,
                    StandardError = "Git returned untrusted object ID evidence for the requested reference."
                };
        }

        // Cancellation, timeout, rejection, an unknown outcome, or no result is not
        // a normal failed hash read and must not start disappearance recovery.
        if (result is not { Status: CommandExecutionStatus.Failed })
        {
            return new GitReferenceInspectionResult
            {
                Status = GitInspectionStatus.Failed,
                ReferenceName = referenceName,
                StandardError = result?.StandardError ?? "Git reference value evidence is unavailable."
            };
        }

        // The reference can be deleted between the existence probe and the value read. Re-probe so
        // a normal concurrent disappearance is reported as Missing rather than an ambiguous failure.
        var afterFailure = await _shell.ExecuteAsync(
            CreateCommand(repositoryRoot, ["show-ref", "--verify", "--quiet", referenceName]),
            CancellationToken.None);
        return new GitReferenceInspectionResult
        {
            Status = IsCleanReferenceAbsence(afterFailure) ? GitInspectionStatus.Missing : GitInspectionStatus.Failed,
            ReferenceName = referenceName,
            StandardError = result.StandardError + Environment.NewLine + afterFailure?.StandardError
        };
    }

    private static bool IsCleanReferenceAbsence(CommandResult? result) =>
        result is { Status: CommandExecutionStatus.Failed, ExitCode: 1, StandardOutput: "", StandardError: "" };

    public async Task<GitReferenceUpdateResult> DeleteReferenceIfMatchesAsync(
        string repositoryRoot,
        string referenceName,
        string expectedObjectId,
        CancellationToken cancellationToken)
    {
        if (!IsSafeReferenceName(referenceName) || !IsFullObjectId(expectedObjectId))
        {
            return new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Failed,
                ReferenceName = referenceName,
                StandardError = "Git compare-delete requires a safe reference and full object ID."
            };
        }

        var expected = expectedObjectId.ToLowerInvariant();
        var before = await InspectReferenceAsync(repositoryRoot, referenceName, cancellationToken);
        if (before.Status == GitInspectionStatus.Missing)
        {
            return new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.AlreadyUpdated,
                ReferenceName = referenceName
            };
        }
        if (before.Status == GitInspectionStatus.Failed)
        {
            return new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Indeterminate,
                ReferenceName = referenceName,
                StandardError = before.StandardError
            };
        }
        if (!string.Equals(before.ObjectId, expected, StringComparison.Ordinal))
        {
            return new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Conflict,
                ReferenceName = referenceName,
                ObservedObjectId = before.ObjectId
            };
        }

        var deletion = await _shell.ExecuteAsync(
            CreateCommand(repositoryRoot, ["update-ref", "-d", referenceName, expected]),
            cancellationToken);
        GitReferenceInspectionResult after;
        try
        {
            after = await InspectReferenceAsync(repositoryRoot, referenceName, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            return new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Indeterminate,
                ReferenceName = referenceName,
                StandardError = deletion.StandardError + Environment.NewLine + exception.Message
            };
        }

        if (after.Status == GitInspectionStatus.Missing)
        {
            return new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Updated,
                ReferenceName = referenceName
            };
        }
        if (after.Status == GitInspectionStatus.Found &&
            !string.Equals(after.ObjectId, expected, StringComparison.Ordinal))
        {
            return new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Conflict,
                ReferenceName = referenceName,
                ObservedObjectId = after.ObjectId,
                StandardError = deletion.StandardError
            };
        }

        return new GitReferenceUpdateResult
        {
            Status = after.Status == GitInspectionStatus.Failed
                ? GitReferenceUpdateStatus.Indeterminate
                : GitReferenceUpdateStatus.Failed,
            ReferenceName = referenceName,
            ObservedObjectId = after.ObjectId,
            StandardError = deletion.StandardError + Environment.NewLine + after.StandardError
        };
    }

    public async Task<bool> IsAncestorAsync(
        string projectPath,
        string ancestorRevision,
        string descendantRevision,
        CancellationToken cancellationToken)
    {
        if (!IsSafeRevision(ancestorRevision) || !IsSafeRevision(descendantRevision)) return false;
        // A is reachable from B only when reachable(A) minus reachable(B) is empty.
        // Keep this read within the canonical log capability; peel both inputs as commits.
        var result = await _shell.ExecuteAsync(
            CreateCommand(projectPath, ["log", "--no-patch", "--no-show-signature", "-1", "--format=%H",
                $"{ancestorRevision}^{{commit}}", $"^{descendantRevision}^{{commit}}", "--"]),
            cancellationToken);
        return result.IsSuccess && result.ExitCode == 0 &&
            result.StandardOutput == string.Empty && result.StandardError == string.Empty;
    }

    public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) =>
        _shell.ExecuteAsync(CreateCommand(projectPath, ["diff", "--no-ext-diff", "--no-textconv", "--", WorkspaceMarkerExclusionPathspec]), cancellationToken);

    public Task<CommandResult> DiffAsync(
        string projectPath,
        string baseRevision,
        string targetRevision,
        CancellationToken cancellationToken)
    {
        if (!IsSafeRevision(baseRevision) || !IsSafeRevision(targetRevision))
            return Task.FromResult(Rejected("Git diff revision 非法。"));
        return _shell.ExecuteAsync(
            CreateCommand(projectPath, [
                "diff", "--no-ext-diff", "--no-textconv", "--no-renames",
                baseRevision, targetRevision, "--", WorkspaceMarkerExclusionPathspec
            ]),
            cancellationToken);
    }

    public async Task<GitCommitObjectResult> CreateCommitObjectAsync(
        string projectPath,
        string message,
        IReadOnlyCollection<string> relativePaths,
        string parentObjectId,
        IProjectLockLease mutationLease,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mutationLease);
        if (!IsSafeRevision(parentObjectId))
            return RejectedCommitObject("Parent Git object ID is invalid.");

        var paths = NormalizeCommitPaths(relativePaths, out var rejection);
        if (rejection is not null)
            return RejectedCommitObject(rejection.StandardError);

        var literalPathspecs = paths!.Select(path => $":(literal){path}").ToArray();
        var attributes = await CheckFiltersAsync(projectPath, paths!, cancellationToken);
        if (attributes is not null)
            return RejectedCommitObject(attributes.StandardError);

        var indexPath = GitCommandEnvironmentPolicy.CreateTemporaryIndexPath();
        var environment = CreateTemporaryIndexEnvironment(indexPath);
        try
        {
            await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
            var pathKinds = CheckCommitPathKinds(projectPath, paths!, cancellationToken);
            if (pathKinds is not null) return RejectedCommitObject(pathKinds.StandardError);
            var readTree = await _shell.ExecuteAsync(
                CreateCommand(projectPath, ["read-tree", parentObjectId.ToLowerInvariant()], environment),
                cancellationToken);
            if (!readTree.IsSuccess) return FailedCommitObject(readTree.StandardError);

            var addArguments = new List<string> { "add", "--" };
            addArguments.AddRange(literalPathspecs);
            await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
            pathKinds = CheckCommitPathKinds(projectPath, paths!, cancellationToken);
            if (pathKinds is not null) return RejectedCommitObject(pathKinds.StandardError);
            var add = await _shell.ExecuteAsync(CreateCommand(projectPath, addArguments, environment), cancellationToken);
            if (!add.IsSuccess) return FailedCommitObject(add.StandardError);

            await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
            var writeTree = await _shell.ExecuteAsync(
                CreateCommand(projectPath, ["write-tree"], environment),
                cancellationToken);
            var treeObjectId = writeTree.IsSuccess ? writeTree.StandardOutput.Trim().ToLowerInvariant() : null;
            if (treeObjectId is null || !IsSafeRevision(treeObjectId))
                return FailedCommitObject(writeTree.StandardError.Length > 0
                    ? writeTree.StandardError
                    : "git write-tree did not return a valid tree object ID.");

            await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
            var commitTree = await _shell.ExecuteAsync(
                CreateCommand(
                    projectPath,
                    ["commit-tree", treeObjectId, "-p", parentObjectId.ToLowerInvariant(), "-m", message],
                    environment),
                cancellationToken);
            var commitObjectId = commitTree.IsSuccess ? commitTree.StandardOutput.Trim().ToLowerInvariant() : null;
            if (commitObjectId is null || !IsSafeRevision(commitObjectId))
                return FailedCommitObject(commitTree.StandardError.Length > 0
                    ? commitTree.StandardError
                    : "git commit-tree did not return a valid commit object ID.");

            return new GitCommitObjectResult
            {
                Status = CommandExecutionStatus.Succeeded,
                CommitObjectId = commitObjectId
            };
        }
        finally
        {
            try
            {
                if (File.Exists(indexPath)) File.Delete(indexPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    public async Task<GitReferenceUpdateResult> CompareExchangeReferenceAsync(
        string projectPath,
        string referenceName,
        string newObjectId,
        string expectedOldObjectId,
        IProjectLockLease mutationLease,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mutationLease);
        if (!IsSafeBranchReferenceName(referenceName) ||
            !IsSafeRevision(newObjectId) ||
            !IsSafeRevision(expectedOldObjectId))
        {
            return new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Failed,
                ReferenceName = referenceName,
                StandardError = "Git compare-and-swap requires a canonical refs/heads/* target and full object IDs; detached HEAD is not supported."
            };
        }

        var normalizedNew = newObjectId.ToLowerInvariant();
        var normalizedExpected = expectedOldObjectId.ToLowerInvariant();
        await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
        var update = await _shell.ExecuteAsync(
            CreateCommand(
                projectPath,
                ["update-ref", "--no-deref", referenceName, normalizedNew, normalizedExpected]),
            cancellationToken);
        if (update.IsSuccess)
        {
            return new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Updated,
                ReferenceName = referenceName,
                ObservedObjectId = normalizedNew
            };
        }

        string? observed;
        try
        {
            observed = await GetReferenceObjectIdAsync(projectPath, referenceName, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Indeterminate,
                ReferenceName = referenceName,
                StandardError = update.StandardError + Environment.NewLine + exception.Message
            };
        }

        if (string.Equals(observed, normalizedNew, StringComparison.Ordinal))
        {
            return new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.AlreadyUpdated,
                ReferenceName = referenceName,
                ObservedObjectId = observed,
                StandardError = update.StandardError
            };
        }

        if (observed is null)
        {
            return new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Indeterminate,
                ReferenceName = referenceName,
                StandardError = update.StandardError
            };
        }

        return new GitReferenceUpdateResult
        {
            Status = string.Equals(observed, normalizedExpected, StringComparison.Ordinal)
                ? GitReferenceUpdateStatus.Failed
                : GitReferenceUpdateStatus.Conflict,
            ReferenceName = referenceName,
            ObservedObjectId = observed,
            StandardError = update.StandardError
        };
    }

    public Task<CommandResult> CommitAsync(
        string projectPath,
        string message,
        IReadOnlyCollection<string> relativePaths,
        CancellationToken cancellationToken) =>
        CommitCoreAsync(projectPath, message, relativePaths, null, cancellationToken);

    public Task<CommandResult> CommitAsync(
        string projectPath,
        string message,
        IReadOnlyCollection<string> relativePaths,
        IProjectLockLease mutationLease,
        CancellationToken cancellationToken) =>
        CommitCoreAsync(projectPath, message, relativePaths, mutationLease, cancellationToken);

    private async Task<CommandResult> CommitCoreAsync(
        string projectPath,
        string message,
        IReadOnlyCollection<string> relativePaths,
        IProjectLockLease? mutationLease,
        CancellationToken cancellationToken)
    {
        var paths = NormalizeCommitPaths(relativePaths, out var rejection);
        if (rejection is not null) return rejection;

        var literalPathspecs = paths!.Select(path => $":(literal){path}").ToArray();
        var attributes = await CheckFiltersAsync(projectPath, paths!, cancellationToken);
        if (attributes is not null) return attributes;

        var addArguments = new List<string> { "add", "--" };
        addArguments.AddRange(literalPathspecs);
        await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
        var pathKinds = CheckCommitPathKinds(projectPath, paths!, cancellationToken);
        if (pathKinds is not null) return pathKinds;
        var add = await _shell.ExecuteAsync(CreateCommand(projectPath, addArguments), cancellationToken);
        if (!add.IsSuccess) return add;

        // commit 也携带同一组 pathspec，避免把用户预先暂存的无关文件一起提交。
        // hooks、fsmonitor、GPG signing、全局配置和凭据通过受控环境关闭。
        var commitArguments = new List<string> { "commit", "-m", message, "--" };
        commitArguments.AddRange(literalPathspecs);
        await EnsureMutationAuthorityAsync(mutationLease, cancellationToken);
        pathKinds = CheckCommitPathKinds(projectPath, paths!, cancellationToken);
        if (pathKinds is not null) return pathKinds;
        return await _shell.ExecuteAsync(
            CreateCommand(projectPath, commitArguments, CreateCommitIdentityEnvironment()),
            cancellationToken);
    }
    public async Task<string?> GetRepositoryRootAsync(string projectPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _shell.ExecuteAsync(CreateCommand(projectPath, ["rev-parse", "--show-toplevel"]), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return ParseGitPathEvidence(result);
    }

    private static string? ParseGitPathEvidence(CommandResult? result, string? relativeTo = null)
    {
        if (result is not { Status: CommandExecutionStatus.Succeeded, ExitCode: 0, StandardError: "", StandardOutput: { } })
            return null;

        // rev-parse prints raw path data followed by a newline. Unlike ref names,
        // POSIX paths can contain CR/LF: strip only the command's final delimiter.
        // Trimming can select a different common directory and miss info/attributes.
        var path = result.StandardOutput;
        path = OperatingSystem.IsWindows() && path.EndsWith("\r\n", StringComparison.Ordinal) ? path[..^2]
            : path.EndsWith('\n') ? path[..^1] : path;
        if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                // Only --git-common-dir may be relative, always to the observed root.
                // Do not complete a drive-relative/root-relative path using process state.
                if (relativeTo is null || Path.IsPathRooted(path)) return null;
                return Path.GetFullPath(path, relativeTo);
            }
            return Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    public async Task<string?> GetCurrentBranchAsync(string projectPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _shell.ExecuteAsync(CreateCommand(projectPath, ["branch", "--show-current"]), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return ParseCurrentBranchIdentity(result, fullReference: false);
    }

    public async Task<GitWorktreeRegistration?> GetWorktreeRegistrationAsync(
        string repositoryRoot,
        string worktreePath,
        CancellationToken cancellationToken)
    {
        var inspection = await InspectWorktreeRegistrationAsync(
            repositoryRoot,
            worktreePath,
            cancellationToken);
        return inspection.Status == GitInspectionStatus.Found ? inspection.Registration : null;
    }

    public async Task<GitWorktreeInspectionResult> InspectWorktreeRegistrationAsync(
        string repositoryRoot,
        string worktreePath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreePath);
        var canonicalRepositoryRoot = Path.GetFullPath(repositoryRoot);
        var canonicalWorktreePath = Path.GetFullPath(worktreePath);
        var result = await _shell.ExecuteAsync(
            CreateCommand(canonicalRepositoryRoot, ["worktree", "list", "--porcelain", "-z"]),
            cancellationToken);
        if (result is null || result.Status != CommandExecutionStatus.Succeeded || result.ExitCode != 0 ||
            result.StandardOutput is null || result.StandardError != string.Empty)
        {
            return new GitWorktreeInspectionResult
            {
                Status = GitInspectionStatus.Failed,
                StandardError = string.IsNullOrWhiteSpace(result?.StandardError)
                    ? "Git worktree inspection did not return clean successful evidence."
                    : result.StandardError
            };
        }

        var parsed = ParseWorktreeRegistration(result.StandardOutput, canonicalWorktreePath);
        return !parsed.IsValid
            ? new GitWorktreeInspectionResult
            {
                Status = GitInspectionStatus.Failed,
                StandardError = "Git returned malformed worktree porcelain output."
            }
            : parsed.Registration is null
                ? new GitWorktreeInspectionResult { Status = GitInspectionStatus.Missing }
                : new GitWorktreeInspectionResult
                {
                    Status = GitInspectionStatus.Found,
                    Registration = parsed.Registration
                };
    }

    public Task<CommandResult> StatusAsync(string projectPath, CancellationToken cancellationToken) =>
        _shell.ExecuteAsync(CreateCommand(projectPath, ["status", "--porcelain=v1", "--untracked-files=all", "--", WorkspaceMarkerExclusionPathspec]), cancellationToken);

    public Task<CommandResult> CreateWorktreeAsync(string repositoryRoot, string worktreePath, string branchName, CancellationToken cancellationToken)
    {
        ValidateBranchName(branchName);
        var fullTarget = Path.GetFullPath(worktreePath);
        return _shell.ExecuteAsync(CreateCommand(repositoryRoot, ["worktree", "add", "-b", branchName, fullTarget, "HEAD"]), cancellationToken);
    }

    public async Task<CommandResult> RemoveWorktreeAsync(string repositoryRoot, string worktreePath, string branchName, CancellationToken cancellationToken)
    {
        ValidateBranchName(branchName);
        var remove = await _shell.ExecuteAsync(CreateCommand(repositoryRoot, ["worktree", "remove", "--force", Path.GetFullPath(worktreePath)]), cancellationToken);
        if (!remove.IsSuccess) return remove;
        return await _shell.ExecuteAsync(CreateCommand(repositoryRoot, ["branch", "-D", branchName]), cancellationToken);
    }

    public Task<CommandResult> RemoveWorktreePreserveBranchAsync(
        string repositoryRoot,
        string worktreePath,
        string branchName,
        CancellationToken cancellationToken)
    {
        // Validate persisted metadata even though the branch is intentionally not passed to the shell.
        ValidateBranchName(branchName);
        return _shell.ExecuteAsync(
            CreateCommand(repositoryRoot, ["worktree", "remove", "--force", Path.GetFullPath(worktreePath)]),
            cancellationToken);
    }
    public async Task<IReadOnlyList<string>> GetChangedFilesAsync(string projectPath, CancellationToken cancellationToken)
    {
        var result = await _shell.ExecuteAsync(
            CreateCommand(projectPath, [
                "status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames",
                "--", WorkspaceMarkerExclusionPathspec
            ]),
            cancellationToken);
        if (!result.IsSuccess) return [];
        return ParseStatusPaths(result.StandardOutput) ?? [];
    }

    public async Task<IReadOnlyList<string>?> GetChangedFilesBetweenAsync(
        string projectPath,
        string baseRevision,
        string targetRevision,
        CancellationToken cancellationToken)
    {
        if (!IsSafeRevision(baseRevision) || !IsSafeRevision(targetRevision)) return null;
        var result = await _shell.ExecuteAsync(
            CreateCommand(projectPath, [
                "diff", "--name-only", "-z", "--no-renames", baseRevision, targetRevision,
                "--", WorkspaceMarkerExclusionPathspec
            ]),
            cancellationToken);
        return result.IsSuccess ? ParseNulPaths(result.StandardOutput) : null;
    }

    public Task<CommandResult> CherryPickAsync(string repositoryRoot, string commitSha, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(commitSha) || commitSha.Any(ch => !Uri.IsHexDigit(ch)) || commitSha.Length is < 7 or > 64)
            return Task.FromResult(Rejected("Cherry-pick commit SHA 非法。"));
        return _shell.ExecuteAsync(
            CreateCommand(repositoryRoot, ["cherry-pick", "-x", commitSha], CreateCommitIdentityEnvironment()),
            cancellationToken);
    }

    public Task<CommandResult> AbortCherryPickAsync(string repositoryRoot, CancellationToken cancellationToken) =>
        _shell.ExecuteAsync(CreateCommand(repositoryRoot, ["cherry-pick", "--abort"]), cancellationToken);

    private static string NormalizeCommitMessageOutput(string output) =>
        output.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimEnd('\n');

    private static IReadOnlyList<string>? ParseStatusPaths(string porcelain)
    {
        if (porcelain.Length == 0) return [];
        if (porcelain[^1] != '\0') return null;
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in porcelain.Split('\0', StringSplitOptions.None)[..^1])
        {
            if (field.Length < 4 || field[2] != ' ') return null;
            var path = NormalizeObservedPath(field[3..]);
            if (path is null || !seen.Add(path)) return null;
            paths.Add(path);
        }
        return paths;
    }

    private static IReadOnlyList<string>? ParseNulPaths(string output)
    {
        if (output.Length == 0) return [];
        if (output[^1] != '\0') return null;
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in output.Split('\0', StringSplitOptions.None)[..^1])
        {
            var path = NormalizeObservedPath(field);
            if (path is null || !seen.Add(path)) return null;
            paths.Add(path);
        }
        return paths;
    }

    private static string? NormalizeObservedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.Any(char.IsControl)) return null;
        var normalized = path.Replace('\\', '/').TrimStart('/');
        if (normalized.Length == 0 || normalized.Length > 4096 ||
            normalized.Split('/', StringSplitOptions.None).Any(segment => segment.Length == 0 || segment is "." or ".."))
            return null;
        return normalized;
    }

    private static bool IsSafeBranchReferenceName(string referenceName) =>
        referenceName.StartsWith("refs/heads/", StringComparison.Ordinal) && IsSafeReferenceName(referenceName);

    private static bool IsSafeReferenceName(string referenceName)
    {
        if (string.Equals(referenceName, "HEAD", StringComparison.Ordinal)) return true;
        if (string.IsNullOrWhiteSpace(referenceName) ||
            !referenceName.StartsWith("refs/heads/", StringComparison.Ordinal) ||
            referenceName.Length > 1024 ||
            referenceName.Contains("..", StringComparison.Ordinal) ||
            referenceName.Contains("@{", StringComparison.Ordinal) ||
            referenceName.EndsWith(".", StringComparison.Ordinal) ||
            referenceName.EndsWith("/", StringComparison.Ordinal) ||
            referenceName.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is '~' or '^' or ':' or '?' or '*' or '[' or '\\'))
        {
            return false;
        }

        return referenceName.Split('/').All(segment =>
            segment.Length > 0 &&
            !segment.StartsWith(".", StringComparison.Ordinal) &&
            !segment.EndsWith(".lock", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSafeRevision(string revision) =>
        !string.IsNullOrWhiteSpace(revision) &&
        revision.Length is >= 7 and <= 64 &&
        revision.All(Uri.IsHexDigit);
    private static WorktreeRegistrationParseResult ParseWorktreeRegistration(
        string porcelain,
        string expectedWorktreePath)
    {
        if (porcelain.Length == 0 || !porcelain.EndsWith("\0\0", StringComparison.Ordinal))
            return WorktreeRegistrationParseResult.Invalid;

        var seenPaths = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string? path = null;
        string? head = null;
        string? branch = null;
        var isBare = false;
        var isDetached = false;
        var isLocked = false;
        var isPrunable = false;
        GitWorktreeRegistration? match = null;

        bool CompleteRecord()
        {
            if (path is null) return false;
            if (isBare && (head is not null || branch is not null || isDetached)) return false;
            if (!isBare && (head is null || !IsFullObjectId(head))) return false;
            if (branch is not null && (!IsSafeReferenceName(branch) || isDetached || isBare)) return false;
            if (!isBare && branch is null && !isDetached) return false;

            string canonicalPath;
            try
            {
                if (!Path.IsPathFullyQualified(path)) return false;
                canonicalPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }

            if (!seenPaths.Add(canonicalPath)) return false;
            if (PathEquals(canonicalPath, expectedWorktreePath))
            {
                if (match is not null) return false;
                match = new GitWorktreeRegistration
                {
                    WorktreePath = canonicalPath,
                    HeadObjectId = head ?? string.Empty,
                    BranchReference = branch,
                    IsBare = isBare,
                    IsDetached = isDetached,
                    IsLocked = isLocked,
                    IsPrunable = isPrunable
                };
            }

            path = null;
            head = null;
            branch = null;
            isBare = false;
            isDetached = false;
            isLocked = false;
            isPrunable = false;
            return true;
        }

        var fields = porcelain.Split('\0', StringSplitOptions.None);
        // The final split item is a sentinel after the last NUL, not another empty record.
        for (var index = 0; index < fields.Length - 1; index++)
        {
            var field = fields[index];
            if (field.Length == 0)
            {
                if (!CompleteRecord()) return WorktreeRegistrationParseResult.Invalid;
                continue;
            }
            if (field.StartsWith("worktree ", StringComparison.Ordinal))
            {
                if (path is not null) return WorktreeRegistrationParseResult.Invalid;
                path = field[9..];
                if (string.IsNullOrWhiteSpace(path)) return WorktreeRegistrationParseResult.Invalid;
            }
            else if (field.StartsWith("HEAD ", StringComparison.Ordinal))
            {
                if (path is null || head is not null) return WorktreeRegistrationParseResult.Invalid;
                head = field[5..].ToLowerInvariant();
            }
            else if (field.StartsWith("branch ", StringComparison.Ordinal))
            {
                if (path is null || branch is not null) return WorktreeRegistrationParseResult.Invalid;
                branch = field[7..];
            }
            else if (field == "bare")
            {
                if (path is null || isBare) return WorktreeRegistrationParseResult.Invalid;
                isBare = true;
            }
            else if (field == "detached")
            {
                if (path is null || isDetached) return WorktreeRegistrationParseResult.Invalid;
                isDetached = true;
            }
            else if (field == "locked" || field.StartsWith("locked ", StringComparison.Ordinal))
            {
                if (path is null || isLocked) return WorktreeRegistrationParseResult.Invalid;
                isLocked = true;
            }
            else if (field == "prunable" || field.StartsWith("prunable ", StringComparison.Ordinal))
            {
                if (path is null || isPrunable) return WorktreeRegistrationParseResult.Invalid;
                isPrunable = true;
            }
            else
            {
                return WorktreeRegistrationParseResult.Invalid;
            }
        }

        return path is null && seenPaths.Count > 0
            ? new WorktreeRegistrationParseResult(true, match)
            : WorktreeRegistrationParseResult.Invalid;
    }

    private sealed record WorktreeRegistrationParseResult(
        bool IsValid,
        GitWorktreeRegistration? Registration)
    {
        public static WorktreeRegistrationParseResult Invalid { get; } = new(false, null);
    }

    private static bool IsFullObjectId(string objectId) =>
        objectId.Length is 40 or 64 && objectId.All(Uri.IsHexDigit);

    private static bool PathEquals(string left, string right) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void ValidateBranchName(string branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName) || branchName.Length > 120 ||
            branchName.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '/' or '.')) ||
            branchName.Contains("..", StringComparison.Ordinal) || branchName.StartsWith("-", StringComparison.Ordinal))
            throw new InvalidOperationException("临时 Git 分支名非法。");
    }

    private static IReadOnlyList<string>? NormalizeCommitPaths(
        IReadOnlyCollection<string> relativePaths,
        out CommandResult? rejection)
    {
        var paths = new List<string>();
        foreach (var rawPath in relativePaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath) || Path.IsPathRooted(rawPath))
            {
                rejection = Rejected("提交路径必须是非空相对路径。");
                return null;
            }

            var normalized = rawPath.Replace('\\', '/').TrimStart('/');
            if (normalized.Length == 0 || normalized.Split('/').Any(segment => segment is "." or ".."))
            {
                rejection = Rejected($"提交路径包含非法穿越片段：{rawPath}");
                return null;
            }
            if (string.Equals(normalized, WorkspaceMarkerStore.FileName, StringComparison.OrdinalIgnoreCase))
            {
                rejection = Rejected($"提交路径使用了 Agent 保留的工作区 marker：{WorkspaceMarkerStore.FileName}");
                return null;
            }
            if (!paths.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                paths.Add(normalized);
        }

        if (paths.Count == 0)
        {
            rejection = Rejected("没有可提交的 Agent 文件路径。");
            return null;
        }

        rejection = null;
        return paths;
    }

    private static CommandResult? CheckCommitPathKinds(
        string projectPath,
        IReadOnlyCollection<string> relativePaths,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var root = Path.GetFullPath(projectPath);
            foreach (var relativePath in relativePaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fullPath = Path.GetFullPath(Path.Combine(root, relativePath));
                try
                {
                    // A literal directory pathspec still stages descendants, whose
                    // attributes were not inspected by checking the directory name.
                    if ((File.GetAttributes(fullPath) & FileAttributes.Directory) != 0)
                        return Rejected("Commit selections must name individual files, not existing directories.");
                }
                catch (FileNotFoundException)
                {
                    // A missing leaf must remain admissible to commit file deletion.
                }
                catch (DirectoryNotFoundException)
                {
                    // The deleted file's parent may also have been removed.
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Directory.Exists masks metadata errors as absence. Do not turn an
            // unreadable or invalid selection into permission to mutate the index.
            return Rejected("Unable to verify commit selection file types; refusing Git mutation.");
        }

        return null;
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
    private async Task<CommandResult?> CheckFiltersAsync(
        string projectPath,
        IReadOnlyCollection<string> relativePaths,
        CancellationToken cancellationToken)
    {
        var pathKinds = CheckCommitPathKinds(projectPath, relativePaths, cancellationToken);
        if (pathKinds is not null) return pathKinds;

        // check-attr accepts pathnames, not pathspec magic: prefixing :(literal)
        // would inspect a different name. Keep literal pathspecs on add/commit only.
        var arguments = new List<string> { "check-attr", "-z", "filter", "merge", "--" };
        arguments.AddRange(relativePaths);
        var result = await _shell.ExecuteAsync(CreateCommand(projectPath, arguments), cancellationToken);
        if (!result.IsSuccess) return result;

        const string invalidResult = "git check-attr 返回了不完整或不匹配的结果，拒绝执行可能触发外部驱动器的提交。";
        // Git can return exit 0 and unspecified attributes after a read failure.
        // Diagnostics or missing capture evidence must never authorize mutation.
        if (result.ExitCode != 0 || result.StandardError != string.Empty || result.StandardOutput is null)
            return Rejected(invalidResult);

        // Bounded process capture can succeed with truncated diagnostic text. Require
        // the complete NUL protocol, including its terminator, not merely triples.
        var fields = result.StandardOutput.Split('\0', StringSplitOptions.None);
        if (fields.LongLength != (long)relativePaths.Count * 6 + 1 || fields[^1].Length != 0)
            return Rejected(invalidResult);

        // Tuple string equality is ordinal: each exact pathname needs both attributes.
        var remaining = new HashSet<(string Path, string Attribute)>();
        foreach (var path in relativePaths)
        {
            remaining.Add((path, "filter"));
            remaining.Add((path, "merge"));
        }

        for (var index = 0; index < fields.Length - 1; index += 3)
        {
            var attribute = fields[index + 1];
            if (!remaining.Remove((fields[index], attribute)))
                return Rejected(invalidResult);
            var value = fields[index + 2];
            if (!value.Equals("unspecified", StringComparison.Ordinal) &&
                !value.Equals("unset", StringComparison.Ordinal))
                return Rejected($"文件 {fields[index]} 配置了 Git {attribute}={value}，自动提交可能执行外部进程，已拒绝。");
        }

        return null;
    }

    private CommandResult? ScanWorkingTreeAttributes(string repositoryRoot, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(repositoryRoot);
        var directories = 0;
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++directories > _maxAttributeScanDirectories)
                return Rejected("Git attributes 安全扫描超过目录上限。", "safety-check");
            foreach (var file in Directory.EnumerateFiles(directory, ".gitattributes", SearchOption.TopDirectoryOnly))
            {
                var check = ScanAttributeFile(file, cancellationToken);
                if (check is not null) return check;
            }
            var queueCheck = QueueAttributeDirectories(Directory.EnumerateDirectories(directory), pending, directories, cancellationToken);
            if (queueCheck is not null) return queueCheck;
        }
        return null;
    }

    private CommandResult? QueueAttributeDirectories(IEnumerable<string> children, Stack<string> pending, int visited, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var iterator = children.GetEnumerator();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hasNext = iterator.MoveNext();
            cancellationToken.ThrowIfCancellationRequested();
            if (!hasNext) return null;
            var child = iterator.Current;
            var info = new DirectoryInfo(child);
            if (info.Name.Equals(".git", StringComparison.OrdinalIgnoreCase) || SafeFileTree.IsLink(child, true)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            // Include the pending frontier: a wide parent must not queue its entire
            // listing before the existing visited-directory limit can reject it.
            if ((long)visited + pending.Count >= _maxAttributeScanDirectories)
                return Rejected("Git attributes 安全扫描超过目录上限。", "safety-check");
            pending.Push(child);
        }
    }

    private CommandResult? ScanAttributeFile(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return null;
        var info = new FileInfo(path);
        if (SafeFileTree.IsLink(path, false))
            return Rejected($"Git attributes 文件不能是符号链接：{path}", "safety-check");
        if (info.Length > _maxAttributeFileBytes)
            return Rejected($"Git attributes 文件超过安全扫描上限：{path}", "safety-check");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ScanAttributeStream(stream, path, cancellationToken);
    }

    private CommandResult? ScanAttributeStream(Stream stream, string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_maxAttributeFileBytes < 0)
            return Rejected($"Git attributes 文件超过安全扫描上限：{path}", "safety-check");
        using var bounded = new AttributeReadLimitStream(stream, _maxAttributeFileBytes, cancellationToken);
        // Git reads attribute rules as bytes, not BOM-selected UTF-16/32 text.
        // Preserve ASCII rule tokens even after a misleading encoding preamble.
        using var reader = new StreamReader(bounded, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var line = reader.ReadLine();
                cancellationToken.ThrowIfCancellationRequested();
                if (line is null) return null;
                // Match Git's blank set, not Unicode whitespace or ASCII VT/FF:
                // those bytes can start a pattern even when followed by '#'.
                var trimmed = line.AsSpan().TrimStart(" \t\r\n");
                if (trimmed.Length == 0 || trimmed[0] == '#') continue;
                if (RiskyAttribute.IsMatch(trimmed))
                    return Rejected($"Git attributes 包含 filter 或 merge driver，拒绝在宿主 Git 中执行：{path}", "safety-check");
            }
        }
        catch (IOException) when (bounded.LimitExceeded)
        {
            return Rejected($"Git attributes 文件超过安全扫描上限：{path}", "safety-check");
        }
    }

    // Budget bytes actually returned by the input, not pre-open length metadata.
    // The one-byte EOF probe never reaches the decoder when it exceeds the limit.
    // This wrapper leaves the caller-owned stream open; FileStream may read ahead.
    private sealed class AttributeReadLimitStream(Stream inner, int maximumBytes, CancellationToken cancellationToken) : Stream
    {
        private long _remaining = maximumBytes;
        public bool LimitExceeded { get; private set; }
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty) return 0;
            var requested = (int)Math.Min(buffer.Length, _remaining + 1);
            var read = inner.Read(buffer[..requested]);
            cancellationToken.ThrowIfCancellationRequested();
            if (read < 0 || read > requested)
                throw new IOException("Git attribute stream returned an invalid byte count.");
            if (read > _remaining)
            {
                LimitExceeded = true;
                throw new IOException("Git attribute stream exceeded its read budget.");
            }
            _remaining -= read;
            return read;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static ShellCommand CreateCommand(
        string projectPath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?>? environmentOverrides = null) =>
        new(
            "git",
            arguments,
            projectPath,
            EnvironmentVariables: GitCommandEnvironmentPolicy.CreateEnvironment(environmentOverrides),
            ClearInheritedEnvironment: true);

    private static IReadOnlyDictionary<string, string?> CreateCommitIdentityEnvironment() =>
        new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["GIT_AUTHOR_NAME"] = "Coding Agent",
            ["GIT_AUTHOR_EMAIL"] = "coding-agent@localhost.invalid",
            ["GIT_COMMITTER_NAME"] = "Coding Agent",
            ["GIT_COMMITTER_EMAIL"] = "coding-agent@localhost.invalid"
        };

    private static IReadOnlyDictionary<string, string?> CreateTemporaryIndexEnvironment(string indexPath)
    {
        var environment = new Dictionary<string, string?>(CreateCommitIdentityEnvironment(), StringComparer.Ordinal)
        {
            ["GIT_INDEX_FILE"] = indexPath
        };
        return environment;
    }

    private static GitCommitObjectResult RejectedCommitObject(string error) => new()
    {
        Status = CommandExecutionStatus.Rejected,
        StandardError = error
    };

    private static GitCommitObjectResult FailedCommitObject(string error) => new()
    {
        Status = CommandExecutionStatus.Failed,
        StandardError = error
    };

    private static void EnsureEmptyFile(string path)
    {
        if (File.Exists(path)) return;
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
    }

    private static CommandResult Succeeded(string arguments) => new()
    {
        Status = CommandExecutionStatus.Succeeded,
        FileName = "git",
        Arguments = arguments,
        ExitCode = 0
    };

    private static CommandResult Rejected(string error, string arguments = "commit") => new()
    {
        Status = CommandExecutionStatus.Rejected,
        FileName = "git",
        Arguments = arguments,
        StandardError = error
    };
}



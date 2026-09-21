namespace CodingAgent.Domain.Models;

public enum ApprovalIntegrationMode { CommitOnly, CherryPick }

public enum ApprovalDecisionPhase { Prepared, RepositoryIntegrated, WorkspaceArchived, WorkspaceCleaned }

public sealed class ApprovalCheckpoint
{
    public string RepositoryRoot { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    /// <summary>
    /// Persisted stable source-mutation identity used by approval/rejection recovery. It is distinct
    /// from WorkspaceSourceIdentity, which protects node-local checkpoint path integrity.
    /// </summary>
    public string? SourceLockIdentity { get; set; }
    public string WorktreePath { get; set; } = string.Empty;
    public string TemporaryBranch { get; set; } = string.Empty;
    public string BaseHeadSha { get; set; } = string.Empty;
    public string SourceStatus { get; set; } = string.Empty;
    public string CommitSha { get; set; } = string.Empty;
    public string Diff { get; set; } = string.Empty;
    public List<string> ChangedFiles { get; set; } = [];
    public string RiskSummary { get; set; } = string.Empty;

    // Candidate commit evidence is frozen before the approval checkpoint is published. It lets a
    // takeover distinguish "git commit completed but the Job snapshot did not" from an unrelated
    // branch mutation without persisting source contents or the complete patch payload twice.
    public int CandidateCommitEvidenceVersion { get; set; }
    public string? CandidateCommitParentSha { get; set; }
    public string? CandidateCommitTreeSha { get; set; }
    public string? CandidateCommitMessageHash { get; set; }
    public string? CandidateCommitPatchSetHash { get; set; }
    public string? CandidateCommitPostTreeHash { get; set; }
    public string? CandidateCommitAffectedPathsHash { get; set; }

    // Durable workspace identity is persisted with the approval intent so a later API/worker
    // process can perform fenced cleanup without trusting only an absolute filesystem path.
    public bool WorkspaceCheckpointManaged { get; set; }
    public Guid? WorkspaceJobId { get; set; }
    public Guid? WorkspaceRunId { get; set; }
    public Guid? WorkspaceRunAttemptId { get; set; }
    public int? WorkspaceAttemptNo { get; set; }
    public Guid? WorkspaceId { get; set; }
    public Guid? WorkspaceGeneration { get; set; }
    public string? WorkspaceMarkerRoot { get; set; }
    public string? WorkspaceMarkerHash { get; set; }
    public string? WorkspaceSourceIdentity { get; set; }
    public string? WorkspaceRepositoryIdentity { get; set; }
    public string WorkspaceProjectRelativePath { get; set; } = ".";

    public ApprovalIntegrationMode IntegrationMode { get; set; } = ApprovalIntegrationMode.CommitOnly;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DecidedAt { get; set; }
    public string? Decision { get; set; }
    public Guid? DecisionOperationId { get; set; }
    public DateTimeOffset? DecisionStartedAt { get; set; }
    public int DecisionJournalVersion { get; set; }
    public DateTimeOffset? DecisionExecutionStartedAt { get; set; }
    public ApprovalDecisionPhase? DecisionPhase { get; set; }

    // Every safe-to-retry reset advances this monotonic generation. Durable stores use it to
    // distinguish an explicitly retriable decision attempt from an unauthorized second decision.
    public int DecisionRetryGeneration { get; set; }

    // Principal-scoped digests only; raw caller keys are never persisted. The append-only history
    // keeps prior attempts replayable after a later retry generation becomes current.
    public List<ApprovalDecisionIdempotencyEntry> DecisionIdempotencyHistory { get; set; } = [];

    // CommitOnly approvals release the worktree but retain the exact candidate branch temporarily.
    // Version 0 records an explicit local-only opt-out, version 1 requires the durable TTL ledger,
    // and null is reserved for legacy snapshots. The identity and expiry are frozen with the intent.
    public int? RetainedBranchContractVersion { get; set; }
    public Guid? RetainedBranchRetentionId { get; set; }
    public DateTimeOffset? RetainedBranchCreatedAt { get; set; }
    public DateTimeOffset? RetainedBranchExpiresAt { get; set; }

    public string? IntegrationHeadSha { get; set; }
    public int? IntegrationCommitEvidenceVersion { get; set; }
    public string? IntegrationCommitParentSha { get; set; }
    public string? IntegrationCommitTreeSha { get; set; }
    public string? IntegrationCommitMessageHash { get; set; }
    public string? IntegrationCommitIdentityHash { get; set; }
}

public sealed record ApprovalDecisionIdempotencyEntry(
    int RetryGeneration,
    string KeyHash,
    string RequestHash,
    Guid? DecisionOperationId);

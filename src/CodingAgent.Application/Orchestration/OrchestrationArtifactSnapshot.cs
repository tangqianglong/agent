using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Orchestration;

/// <summary>
/// Owns agent-produced artifacts and creates detached read views. Callers validate patches before
/// and after capture; copying is not an atomic snapshot of a concurrently mutating producer.
/// </summary>
internal static class OrchestrationArtifactSnapshot
{
    internal static CodePatch CapturePatch(CodePatch patch) => new()
    {
        WorkItemId = patch.WorkItemId,
        AuthorRole = patch.AuthorRole,
        Summary = patch.Summary,
        BaseCommitSha = patch.BaseCommitSha,
        Changes = patch.Changes?.Select(CaptureFile).ToList()!,
        SuggestedCommands = patch.SuggestedCommands?.ToList()!
    };

    internal static FilePatch CaptureFile(FilePatch? file) => file is null ? null! : new()
    {
        FilePath = file.FilePath,
        Operation = file.Operation,
        OriginalContentHash = file.OriginalContentHash,
        OriginalContent = file.OriginalContent,
        NewContent = file.NewContent,
        UnifiedDiff = file.UnifiedDiff,
        Reason = file.Reason
    };

    internal static PatchCandidate[] CreateCandidateViews(IReadOnlyList<PatchCandidate> candidates) =>
        candidates.Select(candidate => new PatchCandidate
        {
            CandidateId = candidate.CandidateId,
            Strategy = candidate.Strategy,
            Patch = CapturePatch(candidate.Patch),
            IsValid = candidate.IsValid,
            DeterministicScore = candidate.DeterministicScore,
            ValidationErrors = candidate.ValidationErrors?.ToList()!
        }).ToArray();

    internal static ReviewResult? CaptureReview(ReviewResult? review) => review is null ? null : new()
    {
        Approved = review.Approved,
        ReviewerRole = review.ReviewerRole,
        Summary = review.Summary,
        Issues = review.Issues?.Select(issue => issue is null ? null! : new ReviewIssue
        {
            FilePath = issue.FilePath,
            Line = issue.Line,
            Severity = issue.Severity,
            Category = issue.Category,
            Problem = issue.Problem,
            Suggestion = issue.Suggestion
        }).ToList()!
    };

    internal static PatchCandidateScore CaptureScore(PatchCandidateScore score) => new()
    {
        CandidateId = score.CandidateId,
        Correctness = score.Correctness,
        Minimality = score.Minimality,
        Maintainability = score.Maintainability,
        Security = score.Security,
        Testability = score.Testability,
        Risk = score.Risk,
        TotalScore = score.TotalScore,
        Reasoning = score.Reasoning,
        Concerns = score.Concerns?.ToList()!
    };

    // A read-only collaborator that edits its view during the call must fail closed, not cause
    // deterministic Judge fallback or silently approve different content. Later retained-view
    // edits cannot reach the private canonical graph. These checks deliberately cover metadata
    // too, unlike the existing semantic fingerprint used only for repeated-patch detection.
    internal static void EnsurePatchUnchanged(CodePatch expected, CodePatch actual)
    {
        if (!SamePatch(expected, actual))
            throw new OrchestrationArtifactIntegrityException("Reviewer modified its read-only patch view.");
    }

    internal static void EnsureCandidatesUnchanged(IReadOnlyList<PatchCandidate> expected, IReadOnlyList<PatchCandidate> actual)
    {
        if (!SameSequence(expected, actual, SameCandidate))
            throw new OrchestrationArtifactIntegrityException("PatchJudge modified its read-only candidate views.");
    }

    private static bool SameCandidate(PatchCandidate? expected, PatchCandidate? actual) =>
        expected is null ? actual is null : actual is not null &&
        expected.CandidateId == actual.CandidateId &&
        expected.Strategy == actual.Strategy &&
        expected.IsValid == actual.IsValid &&
        expected.DeterministicScore.Equals(actual.DeterministicScore) &&
        SameSequence(expected.ValidationErrors, actual.ValidationErrors, SameString) &&
        SamePatch(expected.Patch, actual.Patch);

    internal static bool SamePatch(CodePatch? expected, CodePatch? actual) =>
        expected is null ? actual is null : actual is not null &&
        expected.WorkItemId == actual.WorkItemId &&
        expected.AuthorRole == actual.AuthorRole &&
        expected.Summary == actual.Summary &&
        expected.BaseCommitSha == actual.BaseCommitSha &&
        SameSequence(expected.SuggestedCommands, actual.SuggestedCommands, SameString) &&
        SameSequence(expected.Changes, actual.Changes, SameFile);

    internal static bool SameFile(FilePatch? expected, FilePatch? actual) =>
        expected is null ? actual is null : actual is not null &&
        expected.FilePath == actual.FilePath &&
        expected.Operation == actual.Operation &&
        expected.OriginalContentHash == actual.OriginalContentHash &&
        expected.OriginalContent == actual.OriginalContent &&
        expected.NewContent == actual.NewContent &&
        expected.UnifiedDiff == actual.UnifiedDiff &&
        expected.Reason == actual.Reason;

    private static bool SameString(string? expected, string? actual) => expected == actual;

    private static bool SameSequence<T>(IReadOnlyList<T>? expected, IReadOnlyList<T>? actual, Func<T, T, bool> same)
    {
        if (expected is null) return actual is null;
        if (actual is null || expected.Count != actual.Count) return false;
        for (var i = 0; i < expected.Count; i++)
            if (!same(expected[i], actual[i])) return false;
        return true;
    }
}

internal sealed class OrchestrationArtifactIntegrityException(string message) : InvalidOperationException(message);

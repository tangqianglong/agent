using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Agents;

// Receipt-verification custody in fresh recording and recovery, not permission to
// advance executor-owned state.
// Only bound GetDiff needs a detached patch graph; command receipts use the snapshot.
internal sealed class DeveloperVerificationViewSnapshot
{
    private readonly DeveloperToolSession session;
    private readonly Dictionary<string, FilePatch>? changes;
    private bool integrityLost;

    private DeveloperVerificationViewSnapshot(DeveloperToolSession session, bool includeChanges)
    {
        this.session = session;
        WorkspaceSnapshotSha256 = session.VerificationWorkspaceSnapshotSha256;
        if (includeChanges)
        {
            changes = new(StringComparer.Ordinal);
            foreach (var (key, value) in session.Changes)
                changes.Add(key, OrchestrationArtifactSnapshot.CaptureFile(value));
        }
    }

    internal string? WorkspaceSnapshotSha256 { get; }
    // Runner/protocol consumers only. Never give these owned mutable objects to callbacks.
    internal IReadOnlyCollection<FilePatch> Changes => changes is null ? Array.Empty<FilePatch>() : changes.Values;

    internal static DeveloperVerificationViewSnapshot Capture(DeveloperToolSession session, bool includeChanges) =>
        new(session, includeChanges);

    internal void EnsureUnchanged()
    {
        // Keep the real executor's sticky integrity check and its original exception category.
        // Do not compare only the public setter or rebaseline its private expected snapshot.
        var snapshot = session.VerificationWorkspaceSnapshotSha256;
        if (!string.Equals(WorkspaceSnapshotSha256, snapshot, StringComparison.Ordinal)) integrityLost = true;
        if (!integrityLost && changes is not null)
        {
            if (session.Changes.Count != changes.Count) integrityLost = true;
            else
            {
                // Exact ordinal keys, independent of the compatibility map's comparer and
                // insertion order. Count check bounds replacement traversal; strings stay exact.
                foreach (var (key, value) in session.Changes)
                {
                    if (!changes.TryGetValue(key, out var expected) ||
                        !OrchestrationArtifactSnapshot.SameFile(expected, value))
                    {
                        integrityLost = true;
                        break;
                    }
                }
            }
        }
        if (integrityLost)
            throw new DeveloperSessionStepIntegrityException("Developer runner verification view changed during recording.");
    }
}

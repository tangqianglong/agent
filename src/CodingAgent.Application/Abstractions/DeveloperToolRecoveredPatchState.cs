using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Abstractions;

/// <summary>
/// Owns the initial completed artifact, not the compatible mutable public view. These are
/// point-in-time checks, not an atomic snapshot or a sandbox against hostile in-process code.
/// </summary>
internal sealed class DeveloperToolRecoveredPatchState(CodePatch initial)
{
    private readonly CodePatch canonical = OrchestrationArtifactSnapshot.CapturePatch(initial);
    private bool validated;
    private bool integrityLost;

    internal void EnsureUnchanged(CodePatch? view, DeveloperToolExecutionAuthority authority)
    {
        if (!OrchestrationArtifactSnapshot.SamePatch(canonical, view)) integrityLost = true;
        if (integrityLost)
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Recovered Developer completion patch lost its owned artifact integrity.");
        if (validated) return;

        // Context may be initialized before or after RecoveredPatch. Validate against its frozen
        // authority at admission, but never recapture the artifact from the public view there.
        if (authority is null ||
            !string.Equals(canonical.WorkItemId, authority.WorkItemId, StringComparison.Ordinal) ||
            !string.Equals(canonical.AuthorRole, authority.AuthorRole, StringComparison.Ordinal))
        {
            integrityLost = true;
            throw new DeveloperSessionCompletionArtifactIntegrityException(
                "Recovered Developer patch identity does not match the session authority.");
        }
        try
        {
            // Reuse the persisted-artifact semantic and serialized-size contract, including for
            // manually constructed sessions. This is not a pre-allocation memory bound.
            _ = DeveloperSessionCompletionArtifactProtocol.Create(canonical);
            validated = true;
        }
        catch (DeveloperSessionCompletionArtifactIntegrityException)
        {
            integrityLost = true;
            throw;
        }
    }

    internal CodePatch CaptureForReturn(CodePatch? view, DeveloperToolExecutionAuthority authority)
    {
        EnsureUnchanged(view, authority);
        return OrchestrationArtifactSnapshot.CapturePatch(canonical);
    }
}

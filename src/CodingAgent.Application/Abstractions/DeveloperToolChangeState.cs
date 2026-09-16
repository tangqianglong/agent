using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Abstractions;

/// <summary>
/// The real executor owns change history; the public dictionary is only a detached view.
/// This detects observed in-process view drift, not arbitrary concurrent mutation or reflection.
/// </summary>
internal sealed class DeveloperToolChangeState
{
    private readonly Dictionary<string, FilePatch> changes = new(StringComparer.OrdinalIgnoreCase);
    private bool integrityViolated;

    internal IReadOnlyDictionary<string, FilePatch> Changes => changes;

    // Latch first, then let the executor retain established authorization/content denials.
    // Restoring the public view cannot reopen a session whose integrity was already lost.
    internal void ObserveView(Dictionary<string, FilePatch> view)
    {
        if (integrityViolated) return;
        if (changes.Count != view.Count ||
            !changes.Keys.OrderBy(key => key, StringComparer.Ordinal).SequenceEqual(
                view.Keys.OrderBy(key => key, StringComparer.Ordinal), StringComparer.Ordinal))
        {
            integrityViolated = true;
            return;
        }
        foreach (var (key, expected) in changes)
        {
            if (!view.TryGetValue(key, out var actual) || !OrchestrationArtifactSnapshot.SameFile(expected, actual))
            {
                integrityViolated = true;
                return;
            }
        }
    }

    internal void EnsureIntact()
    {
        if (integrityViolated) throw new DeveloperToolChangeIntegrityException();
    }

    internal List<FilePatch> CaptureChanges()
    {
        EnsureIntact();
        return changes.Values.OrderBy(change => change.FilePath, StringComparer.OrdinalIgnoreCase)
            .Select(OrchestrationArtifactSnapshot.CaptureFile).ToList();
    }

    internal void Record(string key, FilePatch? change, Dictionary<string, FilePatch> view)
    {
        ObserveView(view);
        EnsureIntact();
        if (change is null)
        {
            changes.Remove(key);
            view.Remove(key);
            return;
        }
        changes[key] = OrchestrationArtifactSnapshot.CaptureFile(change);
        view[key] = OrchestrationArtifactSnapshot.CaptureFile(change);
    }
}

// Not an ordinary model-correctable tool error or an optional receipt-signing failure.
// Do not include the rejected path, content or collaborator exception in this message.
internal sealed class DeveloperToolChangeIntegrityException()
    : Exception("Developer session change view lost integrity; the session cannot continue.");

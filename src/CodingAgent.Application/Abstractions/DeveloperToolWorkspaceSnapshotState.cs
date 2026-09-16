namespace CodingAgent.Application.Abstractions;

// The public setter is a compatibility view, not permission to rebaseline a real executor.
// Manual sessions seed once on their first assignment, before executor admission.
internal sealed class DeveloperToolWorkspaceSnapshotState
{
    private bool initialized;
    private bool executorOwned;
    private bool integrityLost;
    private string? expectedSnapshot;

    internal void SeedInitial(string? snapshot)
    {
        if (initialized) return;
        initialized = true;
        expectedSnapshot = snapshot;
    }

    internal void ObserveView(string? view)
    {
        executorOwned = true;
        initialized = true;
        if (!string.Equals(expectedSnapshot, view, StringComparison.Ordinal)) integrityLost = true;
    }

    internal void EnsureIntact()
    {
        if (integrityLost) throw new DeveloperToolWorkspaceSnapshotIntegrityException();
    }

    internal string? CaptureForVerification(string? view)
    {
        // Alternative IDeveloperToolExecutor implementations retain their public contract.
        // Real sessions bind on open; manually constructed sessions bind on admission.
        if (!executorOwned) return view;
        ObserveView(view);
        EnsureIntact();
        return expectedSnapshot;
    }

    internal void Advance(string? view, string snapshot)
    {
        ObserveView(view);
        EnsureIntact();
        expectedSnapshot = snapshot;
    }
}

// Terminal: neither recoverable model input nor an optional signing-provider failure.
internal sealed class DeveloperToolWorkspaceSnapshotIntegrityException : Exception
{
    internal DeveloperToolWorkspaceSnapshotIntegrityException()
        : base("Developer tool session workspace-snapshot integrity was lost; verification is fail-closed.") { }
}

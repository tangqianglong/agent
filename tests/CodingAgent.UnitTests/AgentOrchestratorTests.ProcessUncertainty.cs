using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    public static IEnumerable<object[]> ProcessUncertaintyValidationCases()
    {
        foreach (var mode in ValidationCancellationModes)
        foreach (var command in ValidationCancellationCommands)
        foreach (var cancel in new[] { false, true })
        foreach (var asynchronous in new[] { false, true })
            yield return [mode, command, cancel, asynchronous];
    }

    [Theory]
    [MemberData(nameof(ProcessUncertaintyValidationCases))]
    public async Task ProcessUncertainty_RawSignalPreservesEvidenceWithoutRollbackOrTerminalFailure(
        string mode, string command, bool cancel, bool asynchronous)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateValidationCancellationHarness(mode, cancellation, cancel && !asynchronous ? command + ".return" : null);
        var sentinel = new CommandProcessOutcomeIndeterminateException("Process terminal state is not proven.");
        h.Command = command; h.Exception = sentinel; h.Delay = asynchronous;
        var run = RunValidationCancellationAsync(h);
        var pendingBefore = false; var pendingAfter = false;
        if (asynchronous)
        {
            try
            {
                await h.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                pendingBefore = !run.IsCompleted;
                if (cancel) h.Cancel();
                pendingAfter = !run.IsCompleted;
            }
            finally { h.Release.TrySetResult(); }
        }
        var failure = await Record.ExceptionAsync(async () => await run.WaitAsync(TimeSpan.FromSeconds(10)));
        if (asynchronous) { Assert.True(pendingBefore); Assert.True(pendingAfter); }
        Assert.Equal(cancel, cancellation.IsCancellationRequested);
        Assert.Equal(Array.IndexOf(ValidationCancellationCommands, command) + 1, h.TargetOperations.Count);
        Assert.Equal(mode == "repair" ? 2 : 1, h.DeveloperCalls);
        Assert.Equal(h.IsSourceMode ? 1 : 0, h.SourceForwardApplyCalls);
        // A raw uncertainty signal is not proof of process exit. Do not recover the source or
        // physically delete the workspace while its producer may still use either location.
        Assert.Equal(0, h.RecoveryWrites);
        Assert.True(h.PreservedAtCleanup);
        Assert.Equal(1, h.CleanupCalls);
        Assert.False(h.CleanupTokenCanBeCanceled);
        Assert.NotNull(h.Workspace);
        Assert.True(h.Workspace.Preserve);
        Assert.True(Directory.Exists(h.Workspace.RootPath));
        Assert.Equal(h.WorkspaceAtCleanup, await File.ReadAllTextAsync(Path.Combine(h.Workspace.RootPath, "Sample.cs")));
        Assert.Equal(h.IsSourceMode ? "public sealed class Sample { public int Value => 1; }" : "public class Sample {}",
            await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.Same(sentinel, failure);
        Assert.DoesNotContain("run.failed", h.Trace);
        Assert.DoesNotContain("run.cancelled", h.Trace);
        Assert.DoesNotContain("run.completed", h.Trace);
        Assert.Equal(command + ".return", h.Trace[^1]);
        Assert.True(h.Locks.Lease?.DisposeCalled);
        if (mode == "durable-source")
        {
            Assert.Contains(SourceIntegrationState.PatchApplied, h.Journal.TargetStates);
            Assert.Equal(SourceIntegrationState.Validating, h.Journal.TargetStates[^1]);
            Assert.DoesNotContain(SourceIntegrationState.RollingBack, h.Journal.TargetStates);
            Assert.DoesNotContain(SourceIntegrationState.RolledBack, h.Journal.TargetStates);
            Assert.DoesNotContain(SourceIntegrationState.Validated, h.Journal.TargetStates);
            Assert.DoesNotContain(SourceIntegrationState.Completed, h.Journal.TargetStates);
        }
        AssertValidationCancellationProducerOwnership(h);
    }
}

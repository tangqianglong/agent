using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    private static readonly string[] ProcessUncertaintyWrapperKinds =
        ["wrapped", "aggregate-second", "nested", "cancellation", "task-cancellation"];

    public static IEnumerable<object[]> ProcessUncertaintyWrappedValidationCases()
    {
        foreach (var mode in ValidationCancellationModes)
        foreach (var command in ValidationCancellationCommands)
        foreach (var kind in ProcessUncertaintyWrapperKinds)
        foreach (var cancel in new[] { false, true })
        foreach (var asynchronous in new[] { false, true })
            yield return [mode, command, kind, cancel, asynchronous];
    }

    [Theory]
    [MemberData(nameof(ProcessUncertaintyWrappedValidationCases))]
    public async Task ProcessUncertaintyWrappers_ValidationRetainsCompleteCauseAndPreservesEvidence(
        string mode, string command, string kind, bool cancel, bool asynchronous)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateValidationCancellationHarness(mode, cancellation, cancel && !asynchronous ? command + ".return" : null);
        var leaf = new CommandProcessOutcomeIndeterminateException("private-leaf-process-details");
        var wrapper = CreateProcessUncertaintyWrapper(kind, leaf, cancellation.Token);
        h.Command = command; h.Exception = wrapper; h.Delay = asynchronous;
        var (_, failure) = await RunProcessUncertaintyWrapperAsync(h, cancel, asynchronous);
        await AssertWrappedProcessUncertaintyPreservedAsync(h, wrapper, failure, command, cancel);
        Assert.Equal("private-leaf-process-details", leaf.Message);
    }

    public static IEnumerable<object[]> ProcessUncertaintyOrdinaryWrapperCases()
    {
        foreach (var mode in new[] { "isolated", "repair" })
        foreach (var command in ValidationCancellationCommands)
        foreach (var kind in ProcessUncertaintyWrapperKinds)
        foreach (var cancel in new[] { false, true })
        foreach (var asynchronous in new[] { false, true })
            yield return [mode, command, kind, cancel, asynchronous];
    }

    [Theory]
    [MemberData(nameof(ProcessUncertaintyOrdinaryWrapperCases))]
    public async Task ProcessUncertaintyWrappers_OrdinaryCausesKeepFailureAndCancellationSemantics(
        string mode, string command, string kind, bool cancel, bool asynchronous)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateValidationCancellationHarness(mode, cancellation, cancel && !asynchronous ? command + ".return" : null);
        h.Command = command;
        h.Exception = CreateProcessUncertaintyWrapper(kind, new InvalidOperationException("Ordinary settled failure."), cancellation.Token);
        h.Delay = asynchronous;
        var (result, failure) = await RunProcessUncertaintyWrapperAsync(h, cancel, asynchronous);
        Assert.Null(failure);
        Assert.NotNull(result);
        AssertOrdinaryProcessWrapperOutcome(h, result, command, cancel || kind is "cancellation" or "task-cancellation");
        Assert.Equal(cancel, cancellation.IsCancellationRequested);
    }

    public static IEnumerable<object[]> ProcessUncertaintyWrapperGraphCases()
    {
        foreach (var shape in new[] { "deep", "shared", "reference-first", "reference-last" })
        foreach (var hasSignal in new[] { false, true })
        foreach (var cancel in new[] { false, true })
            yield return [shape, hasSignal, cancel];
    }

    [Theory]
    [MemberData(nameof(ProcessUncertaintyWrapperGraphCases))]
    public async Task ProcessUncertaintyWrappers_CompleteGraphTraversalUsesReferenceIdentityWithoutRecursion(
        string shape, bool hasSignal, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateValidationCancellationHarness("isolated", cancellation, cancel ? "restore.return" : null);
        Exception leaf = hasSignal
            ? new CommandProcessOutcomeIndeterminateException("private-leaf-process-details")
            : new InvalidOperationException("Ordinary leaf.");
        Exception wrapper;
        if (shape == "deep")
        {
            wrapper = leaf;
            for (var i = 0; i < 8192; i++) wrapper = new InvalidOperationException("Deep adapter.", wrapper);
        }
        else if (shape == "shared")
        {
            Exception shared = new InvalidOperationException("Shared ordinary leaf.");
            for (var i = 0; i < 48; i++)
                shared = new InvalidOperationException("Shared adapter.", new AggregateException(shared, shared));
            // Inspect the complete shared branch even when no uncertainty exists. A recursive
            // walk without reference de-duplication would expand the same graph exponentially.
            wrapper = new InvalidOperationException("Shared root.", new AggregateException(leaf, shared));
        }
        else
        {
            var ordinary = new ProcessUncertaintyIdentityWrapper(new InvalidOperationException("Ordinary identity leaf."));
            var candidate = new ProcessUncertaintyIdentityWrapper(leaf);
            wrapper = new InvalidOperationException("Identity root.", shape == "reference-first"
                ? new AggregateException(candidate, ordinary)
                : new AggregateException(ordinary, candidate));
        }
        h.Command = "restore"; h.Exception = wrapper;
        var (result, failure) = await RunProcessUncertaintyWrapperAsync(h, cancel, asynchronous: false);
        if (hasSignal)
            await AssertWrappedProcessUncertaintyPreservedAsync(h, wrapper, failure, "restore", cancel);
        else
        {
            Assert.Null(failure); Assert.NotNull(result);
            AssertOrdinaryProcessWrapperOutcome(h, result, "restore", cancel);
        }
    }

    private static Exception CreateProcessUncertaintyWrapper(string kind, Exception leaf, CancellationToken token) => kind switch
    {
        "wrapped" => new InvalidOperationException("Command adapter failed.", leaf),
        "aggregate-second" => new AggregateException("Multiple command outcomes.", new InvalidOperationException("Other settled failure."), leaf),
        "nested" => new InvalidOperationException("Outer adapter.", new AggregateException(
            new InvalidOperationException("Other settled failure."), new InvalidOperationException("Inner adapter.", leaf))),
        "cancellation" => new OperationCanceledException("Adapter reported cancellation.", leaf, token),
        "task-cancellation" => new TaskCanceledException("Adapter task reported cancellation.", leaf),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private async Task<(AgentRunResult? Result, Exception? Failure)> RunProcessUncertaintyWrapperAsync(
        ValidationCancellationHarness h, bool cancel, bool asynchronous)
    {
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
        AgentRunResult? result = null;
        var failure = await Record.ExceptionAsync(async () => { result = await run.WaitAsync(TimeSpan.FromSeconds(10)); });
        if (asynchronous) { Assert.True(pendingBefore); Assert.True(pendingAfter); }
        return (result, failure);
    }

    private async Task AssertWrappedProcessUncertaintyPreservedAsync(ValidationCancellationHarness h,
        Exception wrapper, Exception? failure, string command, bool cancel)
    {
        var surfaced = Assert.IsType<CommandProcessOutcomeIndeterminateException>(failure);
        Assert.NotSame(wrapper, surfaced);
        Assert.Same(wrapper, surfaced.InnerException);
        Assert.Same(wrapper, h.Exception);
        Assert.DoesNotContain("private-leaf-process-details", surfaced.Message);
        Assert.Equal(cancel, h.Cancellation.IsCancellationRequested);
        Assert.Equal(Array.IndexOf(ValidationCancellationCommands, command) + 1, h.TargetOperations.Count);
        Assert.Equal(h.Mode == "repair" ? 2 : 1, h.DeveloperCalls);
        Assert.Equal(h.IsSourceMode ? 1 : 0, h.SourceForwardApplyCalls);
        Assert.Equal(0, h.RecoveryWrites);
        Assert.Equal(1, h.CleanupCalls); Assert.True(h.PreservedAtCleanup); Assert.False(h.CleanupTokenCanBeCanceled);
        Assert.NotNull(h.Workspace); Assert.True(h.Workspace.Preserve); Assert.True(Directory.Exists(h.Workspace.RootPath));
        Assert.Equal(h.WorkspaceAtCleanup, await File.ReadAllTextAsync(Path.Combine(h.Workspace.RootPath, "Sample.cs")));
        Assert.Equal(h.IsSourceMode ? "public sealed class Sample { public int Value => 1; }" : "public class Sample {}",
            await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.DoesNotContain("run.failed", h.Trace); Assert.DoesNotContain("run.cancelled", h.Trace); Assert.DoesNotContain("run.completed", h.Trace);
        Assert.Equal(command + ".return", h.Trace[^1]); Assert.True(h.Locks.Lease?.DisposeCalled);
        if (h.Mode == "durable-source")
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

    private static void AssertOrdinaryProcessWrapperOutcome(ValidationCancellationHarness h, AgentRunResult result,
        string command, bool cancelled)
    {
        Assert.Equal(cancelled ? AgentRunStatus.Cancelled : AgentRunStatus.Failed, result.Status);
        Assert.Equal(cancelled ? "run.cancelled" : "run.failed", h.Trace[^1]);
        Assert.DoesNotContain("run.completed", h.Trace);
        Assert.Equal(Array.IndexOf(ValidationCancellationCommands, command) + 1, h.TargetOperations.Count);
        Assert.Equal(h.Mode == "repair" ? 2 : 1, h.DeveloperCalls);
        Assert.Equal(0, h.RecoveryWrites);
        Assert.Equal(1, h.CleanupCalls); Assert.Equal(cancelled, h.PreservedAtCleanup); Assert.False(h.CleanupTokenCanBeCanceled);
        Assert.NotNull(h.Workspace); Assert.Equal(cancelled, Directory.Exists(h.Workspace.RootPath));
        Assert.True(h.Locks.Lease?.DisposeCalled);
        AssertValidationCancellationProducerOwnership(h);
    }

    private sealed class ProcessUncertaintyIdentityWrapper(Exception innerException) : Exception("Identity-sensitive adapter.", innerException)
    {
        public override bool Equals(object? obj) => throw new InvalidOperationException("Do not invoke producer exception equality.");
        public override int GetHashCode() => throw new InvalidOperationException("Do not invoke producer exception hashing.");
    }
}

using System.Collections;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.Integration;
using CodingAgent.Infrastructure.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    public static IEnumerable<object[]> ValidationOwnershipMutationCases()
    {
        foreach (var mode in ValidationCancellationModes)
        foreach (var command in ValidationCancellationCommands)
        foreach (var status in Enum.GetValues<CommandExecutionStatus>())
        foreach (var asynchronous in new[] { false, true })
            yield return [mode, command, status, asynchronous];
    }

    [Theory]
    [MemberData(nameof(ValidationOwnershipMutationCases))]
    public async Task ValidationOwnership_LateProducerMutationCannotRewriteValidationDecision(
        string mode, string command, CommandExecutionStatus status, bool asynchronous)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateValidationOwnershipHarness(mode, cancellation, command, status);
        h.MutateAtReport = true; h.AsyncReport = asynchronous;
        var run = RunValidationOwnershipAsync(h);
        var pendingBefore = false; var pendingAfter = false;
        if (asynchronous)
        {
            try
            {
                await h.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                pendingBefore = !run.IsCompleted;
                h.MutateTarget();
                pendingAfter = !run.IsCompleted;
            }
            finally { h.Release.TrySetResult(); }
        }
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
        if (asynchronous) { Assert.True(pendingBefore); Assert.True(pendingAfter); }
        Assert.Equal(1, h.Mutations);
        Assert.Equal(h.MutatedJson, JsonSerializer.Serialize(h.MutatedProducer));
        await AssertValidationOwnershipResultAsync(h, result, status, detached: true);
    }

    public static IEnumerable<object[]> ValidationOwnershipControlCases()
    {
        foreach (var mode in ValidationCancellationModes)
        foreach (var command in ValidationCancellationCommands)
        foreach (var status in Enum.GetValues<CommandExecutionStatus>())
            yield return [mode, command, status];
    }

    [Theory]
    [MemberData(nameof(ValidationOwnershipControlCases))]
    public async Task ValidationOwnership_ActiveCommandStatusesKeepExistingFlowAndMetadata(
        string mode, string command, CommandExecutionStatus status)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateValidationOwnershipHarness(mode, cancellation, command, status);
        var result = await RunValidationOwnershipAsync(h);
        Assert.Equal(0, h.Mutations);
        await AssertValidationOwnershipResultAsync(h, result, status, detached: false);
    }

    public static IEnumerable<object[]> ValidationOwnershipMetadataCases()
    {
        foreach (var mode in ValidationCancellationModes)
        foreach (var nullable in new[] { false, true })
            yield return [mode, nullable];
    }

    [Theory]
    [MemberData(nameof(ValidationOwnershipMetadataCases))]
    public async Task ValidationOwnership_CompletedResultDoesNotRetainProducerReferences(string mode, bool nullable)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateValidationOwnershipHarness(mode, cancellation, "none", CommandExecutionStatus.Succeeded);
        h.NullableMetadata = nullable;
        var result = await RunValidationOwnershipAsync(h);
        await AssertValidationOwnershipResultAsync(h, result, CommandExecutionStatus.Succeeded, detached: false);
        var admitted = JsonSerializer.Serialize(result.Validation);
        foreach (var produced in h.Produced) ValidationOwnershipHarness.Poison(produced.Producer);
        Assert.Equal(admitted, JsonSerializer.Serialize(result.Validation));
        AssertValidationOwnershipDetached(h, result.Validation);
    }

    [Theory]
    [MemberData(nameof(ValidationOwnershipMetadataCases))]
    public async Task ValidationOwnership_ProducerMayReuseItsCommandObjectWithoutCorruptingEarlierResults(string mode, bool nullable)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateValidationOwnershipHarness(mode, cancellation, "none", CommandExecutionStatus.Succeeded);
        h.ReuseCommand = true; h.NullableMetadata = nullable;
        var result = await RunValidationOwnershipAsync(h);
        Assert.True(h.Produced.Where(p => p.Slot is "restore" or "build" or "test")
            .All(p => ReferenceEquals(h.SharedCommand, p.Producer)));
        await AssertValidationOwnershipResultAsync(h, result, CommandExecutionStatus.Succeeded, detached: true);
    }

    [Theory]
    [InlineData("isolated", false)]
    [InlineData("isolated", true)]
    [InlineData("repair", false)]
    [InlineData("repair", true)]
    [InlineData("source", false)]
    [InlineData("source", true)]
    [InlineData("durable-source", false)]
    [InlineData("durable-source", true)]
    public async Task ValidationOwnership_QualityEntriesAreCapturedBeforeNextProducerPull(string mode, bool initiallySuccessful)
    {
        using var cancellation = new CancellationTokenSource();
        var status = initiallySuccessful ? CommandExecutionStatus.Succeeded : CommandExecutionStatus.Failed;
        var h = CreateValidationOwnershipHarness(mode, cancellation, "quality", status);
        h.ReuseQualityEntries = true;
        var result = await RunValidationOwnershipAsync(h);
        Assert.True(h.Quality!.Disposed);
        Assert.Equal(3, h.Quality.MoveNextCalls);
        Assert.Same(h.Produced.Single(p => p.Node == h.Inner.TargetNode && p.Slot == "gate-a").Producer,
            h.Produced.Single(p => p.Node == h.Inner.TargetNode && p.Slot == "gate-b").Producer);
        await AssertValidationOwnershipResultAsync(h, result, status, detached: true);
    }

    private ValidationOwnershipHarness CreateValidationOwnershipHarness(
        string mode, CancellationTokenSource cancellation, string command, CommandExecutionStatus status) =>
        new(CreateValidationCancellationHarness(mode, cancellation, null), command, status);

    private async Task<AgentRunResult> RunValidationOwnershipAsync(ValidationOwnershipHarness h)
    {
        var inner = h.Inner;
        var git = new FakeGitTool();
        var fingerprint = new SourceIntegrationFingerprintProvider(inner.Validator, inner.Options);
        var integration = new SourceIntegrationCoordinator(inner.Journal, fingerprint, inner, git, NullLogger<SourceIntegrationCoordinator>.Instance);
        var sut = new AgentOrchestrator(new FakePlanner(), inner, new FakePatchJudge(), new FakeReviewer(0), inner, new InMemoryProjectMemory(),
            inner.Memory, inner.Validator, inner, inner.Locks, inner, h, git, integration, fingerprint, inner.Leases,
            new AgentExecutionBudget(), inner.Options, NullLogger<AgentOrchestrator>.Instance);
        var request = new AgentRunRequest { Task = "Make Sample sealed", ProjectPath = _project };
        if (inner.Mode != "durable-source") return await sut.RunAsync(request, h, inner.Cancellation.Token);
        var context = CreateDurableContext();
        using var leaseScope = inner.Leases.Push(CreateLease(context));
        return await sut.RunAsync(request, context, h, inner.Cancellation.Token);
    }

    private async Task AssertValidationOwnershipResultAsync(
        ValidationOwnershipHarness h, AgentRunResult result, CommandExecutionStatus commandStatus, bool detached)
    {
        var inner = h.Inner;
        var success = commandStatus == CommandExecutionStatus.Succeeded;
        Assert.False(inner.Cancellation.IsCancellationRequested);
        Assert.Equal(success ? AgentRunStatus.Succeeded : inner.IsSourceMode ? AgentRunStatus.Failed : AgentRunStatus.MaxIterationsExceeded, result.Status);
        Assert.Equal(inner.Mode == "repair" ? 1 : 0, result.BuildFixIterations);
        Assert.Equal(inner.Mode == "repair" ? 2 : 1, inner.DeveloperCalls);
        Assert.Equal(success ? 4 : Array.IndexOf(ValidationCancellationCommands, h.Command) + 1, inner.TargetOperations.Count);
        Assert.Equal(success ? $"public sealed class Sample {{ public int Value => {inner.DeveloperCalls}; }}" : "public class Sample {}",
            await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.Equal(inner.IsSourceMode || success ? inner.Mode == "repair" ? 2 : 1 : 0, inner.SourceForwardApplyCalls);
        Assert.Equal(inner.IsSourceMode && !success ? 1 : 0, inner.RecoveryWrites);
        Assert.Equal(success && inner.Mode == "durable-source", result.DurableSourceIntegrationTerminal);
        if (inner.Mode == "durable-source")
        {
            Assert.Contains(success ? SourceIntegrationState.Completed : SourceIntegrationState.RolledBack, inner.Journal.TargetStates);
            if (!success) Assert.DoesNotContain(SourceIntegrationState.Validated, inner.Journal.TargetStates);
        }
        var resultNode = success ? "validation/source/final" : inner.Mode == "durable-source" ? "validation/isolated/pass/0" : inner.TargetNode;
        var expected = new ValidationSummary();
        foreach (var produced in h.Produced.Where(p => p.Node == resultNode))
        {
            var command = JsonSerializer.Deserialize<CommandResult>(produced.BeforeJson)!;
            switch (produced.Slot)
            {
                case "restore": expected.Restore = command; break;
                case "build": expected.Build = command; break;
                case "test": expected.Test = command; break;
                default: expected.QualityGates.Add(produced.Slot, command); break;
            }
        }
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(result.Validation));
        // Constructed progress must use the admitted entry, not a later state of a reusable producer.
        foreach (var produced in h.Produced.Where(p => p.Node == inner.TargetNode))
        {
            var command = JsonSerializer.Deserialize<CommandResult>(produced.BeforeJson)!;
            var report = Assert.Single(h.Progress, p => p.Node == inner.TargetNode && p.EventType == $"validation.{produced.Slot}.completed");
            Assert.Equal($"dotnet {produced.Slot} {(command.IsSuccess ? "成功" : "失败")}，耗时 {command.Duration.TotalSeconds:F1} 秒。", report.Message);
        }
        if (detached) AssertValidationOwnershipDetached(h, result.Validation);
        Assert.Equal(1, inner.CleanupCalls); Assert.False(inner.CleanupTokenCanBeCanceled);
        Assert.True(inner.Locks.Lease?.DisposeCalled);
    }

    private static void AssertValidationOwnershipDetached(ValidationOwnershipHarness h, ValidationSummary summary)
    {
        var commands = new[] { summary.Restore, summary.Build, summary.Test }.Concat(summary.QualityGates.Values).Where(c => c is not null).ToArray();
        foreach (var command in commands)
            Assert.DoesNotContain(h.Produced, produced => ReferenceEquals(produced.Producer, command));
        Assert.Equal(commands.Length, commands.Distinct(ReferenceEqualityComparer.Instance).Count());
    }

    // Reuse the prior real repair/workspace/applier/lease fixture without editing it. This wrapper
    // models a tool retaining/reusing its mutable DTOs; producer mutation is deliberate test input.
    private sealed class ValidationOwnershipHarness(ValidationCancellationHarness inner, string command, CommandExecutionStatus status)
        : IDotnetTool, IAgentRunProgressReporter
    {
        private string _currentNode = "";
        public ValidationCancellationHarness Inner { get; } = inner;
        public string Command { get; } = command;
        public CommandExecutionStatus TargetStatus { get; } = status;
        public List<ValidationOwnershipProduced> Produced { get; } = [];
        public List<(string Node, string EventType, string Message)> Progress { get; } = [];
        public bool MutateAtReport { get; set; }
        public bool AsyncReport { get; set; }
        public bool NullableMetadata { get; set; }
        public bool ReuseCommand { get; set; }
        public bool ReuseQualityEntries { get; set; }
        public CommandResult? SharedCommand { get; private set; }
        public CommandResult? MutatedProducer { get; private set; }
        public string? MutatedJson { get; private set; }
        public int Mutations { get; private set; }
        public ValidationOwnershipQuality? Quality { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void MutateTarget()
        {
            var slot = Command == "quality" ? "gate-a" : Command;
            MutatedProducer = Produced.Single(p => p.Node == Inner.TargetNode && p.Slot == slot).Producer;
            Poison(MutatedProducer); MutatedJson = JsonSerializer.Serialize(MutatedProducer); Mutations++;
        }
        public static void Poison(CommandResult value)
        {
            value.Status = value.Status == CommandExecutionStatus.Succeeded ? CommandExecutionStatus.Failed : CommandExecutionStatus.Succeeded;
            value.FileName = "late-file"; value.Arguments = "late-arguments"; value.ExitCode = 97;
            value.StandardOutput = "late-stdout"; value.StandardError = "late-stderr"; value.Duration = TimeSpan.FromSeconds(999);
            value.TotalTests = 701; value.PassedTests = 702; value.FailedTests = 703; value.SkippedTests = 704;
        }
        public async ValueTask ReportAsync(AgentRunProgress progress, CancellationToken token)
        {
            if (progress.EventType.StartsWith("validation.", StringComparison.Ordinal) && progress.EventType.EndsWith(".completed", StringComparison.Ordinal))
                Progress.Add((_currentNode, progress.EventType, progress.Message));
            var slot = Command == "quality" ? "gate-a" : Command;
            if (MutateAtReport && Mutations == 0 && _currentNode == Inner.TargetNode && progress.EventType == $"validation.{slot}.completed")
            {
                if (AsyncReport) { Entered.TrySetResult(); await Release.Task; }
                else MutateTarget();
            }
            await Inner.ReportAsync(progress, token);
        }
        public Task<CommandResult> RestoreAsync(string path, CancellationToken token) => throw new InvalidOperationException("Expected operation context");
        public Task<CommandResult> BuildAsync(string path, CancellationToken token) => throw new InvalidOperationException("Expected operation context");
        public Task<CommandResult> TestAsync(string path, CancellationToken token) => throw new InvalidOperationException("Expected operation context");
        public async Task<CommandResult> RestoreAsync(string path, DurableOperationContext operation, CancellationToken token) =>
            Capture(operation.NodeKey, "restore", await Inner.RestoreAsync(path, operation, token));
        public async Task<CommandResult> BuildAsync(string path, DurableOperationContext operation, CancellationToken token) =>
            Capture(operation.NodeKey, "build", await Inner.BuildAsync(path, operation, token));
        public async Task<CommandResult> TestAsync(string path, DurableOperationContext operation, CancellationToken token) =>
            Capture(operation.NodeKey, "test", await Inner.TestAsync(path, operation, token));
        public async Task<IReadOnlyDictionary<string, CommandResult>> RunConfiguredQualityGatesAsync(
            string path, DurableOperationContext operation, CancellationToken token)
        {
            var gates = await Inner.RunConfiguredQualityGatesAsync(path, operation, token);
            _currentNode = operation.NodeKey;
            if (ReuseQualityEntries && operation.NodeKey == Inner.TargetNode) return Quality = new ValidationOwnershipQuality(this, operation.NodeKey);
            return gates.ToDictionary(pair => pair.Key, pair => Capture(operation.NodeKey, pair.Key, pair.Value));
        }
        public CommandResult Capture(string node, string slot, CommandResult original)
        {
            _currentNode = node;
            var targeted = node == Inner.TargetNode && slot == (Command == "quality" ? "gate-a" : Command);
            var result = NewResult(node, slot, targeted ? TargetStatus : original.Status);
            if (ReuseCommand && slot is "restore" or "build" or "test")
            {
                SharedCommand ??= new CommandResult(); Overwrite(SharedCommand, result); result = SharedCommand;
            }
            Record(node, slot, result); return result;
        }
        public CommandResult NewResult(string node, string slot, CommandExecutionStatus resultStatus)
        {
            var n = Produced.Count + 1;
            return new CommandResult
            {
                Status = resultStatus, FileName = NullableMetadata ? null! : $"tool-{n}", Arguments = NullableMetadata ? null! : $"{node}/{slot}/{n}",
                ExitCode = NullableMetadata ? null : resultStatus == CommandExecutionStatus.Succeeded ? 0 : 17,
                StandardOutput = NullableMetadata ? null! : $"stdout-{n}", StandardError = NullableMetadata ? null! : $"stderr-{n}",
                Duration = TimeSpan.FromTicks(1234567 + n * TimeSpan.TicksPerSecond), TotalTests = NullableMetadata ? null : 100 + n,
                PassedTests = NullableMetadata ? null : 100 + n - 5 - (resultStatus == CommandExecutionStatus.Succeeded ? 0 : 1),
                FailedTests = NullableMetadata ? null : resultStatus == CommandExecutionStatus.Succeeded ? 0 : 1,
                SkippedTests = NullableMetadata ? null : 5
            };
        }
        public void Record(string node, string slot, CommandResult result) => Produced.Add(new(node, slot, result, JsonSerializer.Serialize(result)));
        public static void Overwrite(CommandResult target, CommandResult source)
        {
            foreach (var property in typeof(CommandResult).GetProperties().Where(p => p.CanWrite)) property.SetValue(target, property.GetValue(source));
        }
    }

    private sealed record ValidationOwnershipProduced(string Node, string Slot, CommandResult Producer, string BeforeJson);

    private sealed class ValidationOwnershipQuality(ValidationOwnershipHarness owner, string node) : IReadOnlyDictionary<string, CommandResult>
    {
        public int MoveNextCalls { get; private set; }
        public bool Disposed { get; private set; }
        public int Count => 2;
        public IEnumerable<string> Keys => ["gate-a", "gate-b"];
        public IEnumerable<CommandResult> Values => this.Select(p => p.Value);
        public CommandResult this[string key] => throw new NotSupportedException();
        public bool ContainsKey(string key) => key is "gate-a" or "gate-b";
        public bool TryGetValue(string key, out CommandResult value) => throw new NotSupportedException();
        public IEnumerator<KeyValuePair<string, CommandResult>> GetEnumerator()
        {
            try
            {
                var shared = owner.NewResult(node, "gate-a", owner.TargetStatus);
                owner.Record(node, "gate-a", shared); MoveNextCalls++; yield return new("gate-a", shared);
                ValidationOwnershipHarness.Overwrite(shared, owner.NewResult(node, "gate-b", CommandExecutionStatus.Succeeded));
                owner.Record(node, "gate-b", shared); MoveNextCalls++; yield return new("gate-b", shared);
                MoveNextCalls++;
            }
            finally { Disposed = true; }
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

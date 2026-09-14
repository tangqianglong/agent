using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperSessionRunnerTests
{
    private const string FinishAdmissionStop = "finish rejection observed; stop scripted provider";

    [Theory]
    [InlineData("v2", "open")]
    [InlineData("v2", "prompt-gate")]
    [InlineData("v2", "memory")]
    [InlineData("v2", "llm")]
    [InlineData("v2", "tool")]
    [InlineData("v5", "open")]
    [InlineData("v5", "journal-load")]
    [InlineData("v5", "prompt-gate")]
    [InlineData("v5", "memory")]
    [InlineData("v5", "llm")]
    [InlineData("v5", "tool")]
    [InlineData("v6", "open")]
    [InlineData("v6", "journal-load")]
    [InlineData("v6", "prompt-gate")]
    [InlineData("v6", "memory")]
    [InlineData("v6", "llm")]
    [InlineData("v6", "tool")]
    public async Task FinishAdmission_CallbackCannotDowngradeActiveSession(string mode, string boundary)
    {
        var options = new AgentOptions
        {
            RequireAuthenticatedDeveloperVerificationBeforeFinish = mode == "v6"
        };
        var callback = new FinishAdmissionCallback(boundary, () =>
        {
            // v6 must reject unsigned but otherwise coherent v5 receipts; v2/v5 must require verification.
            options.RequireAuthenticatedDeveloperVerificationBeforeFinish = false;
            options.RequireFreshDeveloperVerificationBeforeFinish = mode == "v6";
        });
        var inner = new RecordingTools { DurableStepsEnabled = mode != "v2" };
        var tools = new FinishAdmissionTools(inner, callback);
        var actions = FinishAdmissionActions(includeCommands: mode == "v6");
        var client = new FinishAdmissionClient([.. actions, new IOException(FinishAdmissionStop)], callback);
        var sut = new DeveloperAgent(client, options, tools,
            new FinishAdmissionMemory(callback), new FinishAdmissionGate(callback), new FinishAdmissionSigner());

        var error = await Assert.ThrowsAsync<IOException>(() => sut.RunSessionAsync(
            mode == "v2" ? CreateContext() : CreateDurableContext(), Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance, CancellationToken.None));

        Assert.Equal(FinishAdmissionStop, error.Message);
        Assert.Equal(1, callback.Mutations);
        Assert.Equal(0, tools.PatchCalls);
        Assert.True(inner.Closed);
        Assert.Equal(actions.Length + 1, client.Prompts.Count);
        Assert.All(client.Prompts, prompt => Assert.StartsWith(FinishAdmissionMarker(mode), prompt, StringComparison.Ordinal));
        Assert.Contains("finish", client.Prompts[^1], StringComparison.OrdinalIgnoreCase);
        if (inner.DurableStepsEnabled)
        {
            var completion = inner.GetCompletionForTest(actions.Length);
            Assert.Equal(nameof(FinishAction), completion.ActionType);
            Assert.False(completion.ActionCounted);
            var observation = JsonSerializer.Deserialize<DeveloperObservation>(completion.ObservationPayload);
            Assert.NotNull(observation);
            Assert.False(observation.Success);
            var next = inner.GetStepForTest(actions.Length + 1);
            Assert.Equal(DeveloperSessionStepState.Prepared, next.State);
            Assert.Null(next.Completion);
        }
    }

    [Theory]
    [InlineData("no-signer", "open")]
    [InlineData("no-signer", "memory")]
    [InlineData("no-fresh", "open")]
    [InlineData("no-fresh", "memory")]
    [InlineData("no-durable", "open")]
    [InlineData("no-durable", "memory")]
    public async Task FinishAdmission_CallbackCannotBypassInitialFailClosedRequirements(string unavailable, string boundary)
    {
        var options = new AgentOptions
        {
            RequireAuthenticatedDeveloperVerificationBeforeFinish = true,
            RequireFreshDeveloperVerificationBeforeFinish = unavailable != "no-fresh"
        };
        var callback = new FinishAdmissionCallback(boundary, () =>
        {
            options.RequireAuthenticatedDeveloperVerificationBeforeFinish = false;
            options.RequireFreshDeveloperVerificationBeforeFinish = false;
        });
        var inner = new RecordingTools { DurableStepsEnabled = unavailable != "no-durable" };
        var tools = new FinishAdmissionTools(inner, callback);
        var client = new FinishAdmissionClient([new IOException("provider must not be dispatched")], callback);
        var sut = new DeveloperAgent(client, options, tools,
            new FinishAdmissionMemory(callback), new FinishAdmissionGate(callback),
            new FinishAdmissionSigner { Available = unavailable != "no-signer" });
        Task<CodePatch> Run() => sut.RunSessionAsync(
            unavailable == "no-durable" ? CreateContext() : CreateDurableContext(), Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance, CancellationToken.None);

        if (unavailable == "no-signer")
        {
            var error = await Assert.ThrowsAsync<DeveloperReceiptSigningUnavailableException>(Run);
            Assert.Equal(DeveloperReceiptSigningUnavailableException.PublicMessage, error.Message);
            Assert.Null(error.InnerException);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(Run);
            Assert.Equal("Authenticated Developer finish verification is required but unavailable.", error.Message);
        }
        Assert.Equal(1, callback.Mutations);
        Assert.Empty(client.Prompts);
        Assert.Empty(inner.Actions);
        Assert.Equal(0, tools.PatchCalls);
        Assert.True(inner.Closed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinishAdmission_LiveSignerAvailabilityIsNotFrozenWithRequirements(bool providerThrows)
    {
        var options = AuthenticatedFinishOptions();
        var signer = new FinishAdmissionSigner();
        var callback = new FinishAdmissionCallback("llm", () =>
        {
            signer.Available = false;
            signer.ThrowOnCheck = providerThrows;
            options.RequireAuthenticatedDeveloperVerificationBeforeFinish = false;
            options.RequireFreshDeveloperVerificationBeforeFinish = false;
        });
        var inner = new RecordingTools { DurableStepsEnabled = true };
        var tools = new FinishAdmissionTools(inner, callback);
        var client = new FinishAdmissionClient([.. FinishAdmissionActions(false)], callback);
        var sut = new DeveloperAgent(client, options, tools, null, null, signer);

        var error = await Assert.ThrowsAsync<DeveloperReceiptSigningUnavailableException>(() => sut.RunSessionAsync(
            CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));

        Assert.Equal(DeveloperReceiptSigningUnavailableException.PublicMessage, error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(1, callback.Mutations);
        Assert.Equal(2, signer.Checks);
        Assert.Single(client.Prompts);
        Assert.Single(inner.Actions);
        Assert.Equal(DeveloperSessionStepState.Completed, inner.GetStepForTest(1).State);
        Assert.Equal(0, tools.PatchCalls);
        Assert.True(inner.Closed);
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("v2")]
    [InlineData("v5")]
    public async Task FinishAdmission_UnchangedConfigurationPreservesSuccessfulModes(string mode)
    {
        var callback = new FinishAdmissionCallback("none", () => throw new InvalidOperationException());
        var options = new AgentOptions { RequireFreshDeveloperVerificationBeforeFinish = mode != "legacy" };
        var inner = new RecordingTools { DurableStepsEnabled = mode == "v5" };
        var tools = new FinishAdmissionTools(inner, callback);
        var client = new FinishAdmissionClient([.. FinishAdmissionActions(mode != "legacy")], callback);
        var sut = new DeveloperAgent(client, options, tools);

        var patch = await sut.RunSessionAsync(mode == "v5" ? CreateDurableContext() : CreateContext(),
            Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal("candidate finish", patch.Summary);
        Assert.Single(patch.Changes);
        Assert.Equal(1, tools.PatchCalls);
        Assert.Equal(0, callback.Mutations);
        Assert.True(inner.Closed);
        Assert.All(client.Prompts, prompt => Assert.StartsWith(FinishAdmissionMarker(mode), prompt, StringComparison.Ordinal));
    }

    [Fact]
    public async Task FinishAdmission_ConfigurationIsCapturedPerInvocationNotAtConstruction()
    {
        var options = LegacyFinishOptions();
        var callback = new FinishAdmissionCallback("none", () => throw new InvalidOperationException());
        var inner = new RecordingTools();
        var tools = new FinishAdmissionTools(inner, callback);
        var client = new FinishAdmissionClient(
            [.. FinishAdmissionActions(true), .. FinishAdmissionActions(false)], callback);
        var sut = new DeveloperAgent(client, options, tools);
        options.RequireFreshDeveloperVerificationBeforeFinish = true;

        var first = await sut.RunSessionAsync(CreateContext(), Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance, CancellationToken.None);
        options.RequireFreshDeveloperVerificationBeforeFinish = false;
        var second = await sut.RunSessionAsync(CreateContext(), Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal("candidate finish", first.Summary);
        Assert.Equal("candidate finish", second.Summary);
        Assert.Equal(2, tools.PatchCalls);
        Assert.Equal(8, client.Prompts.Count);
        Assert.All(client.Prompts.Take(5), prompt => Assert.StartsWith(FinishAdmissionMarker("v2"), prompt, StringComparison.Ordinal));
        Assert.All(client.Prompts.Skip(5), prompt => Assert.StartsWith(FinishAdmissionMarker("legacy"), prompt, StringComparison.Ordinal));
    }

    private static DeveloperAction[] FinishAdmissionActions(bool includeCommands) =>
        [new ApplyTextEditsAction
        {
            Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }]
        }, .. (includeCommands ? new DeveloperAction[] { new BuildAction(), new TestAction() } : []),
        new GetDiffAction(), new FinishAction { Summary = "candidate finish" }];

    private static string FinishAdmissionMarker(string mode) => mode switch
    {
        "v2" => "DeveloperFinishVerificationPolicy=command-receipts-after-latest-mutation/v2",
        "v5" => "DeveloperFinishVerificationPolicy=workspace-snapshot-coherent-command-and-patch-receipts/v5",
        "v6" => "DeveloperFinishVerificationPolicy=authenticated-workspace-snapshot-coherent-command-and-patch-receipts/v6",
        "legacy" => "目标：",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private sealed class FinishAdmissionCallback(string boundary, Action mutate)
    {
        public int Mutations { get; private set; }
        public async Task VisitAsync(string current)
        {
            await Task.Yield();
            if (current != boundary || Mutations != 0) return;
            Mutations++;
            mutate();
        }
    }

    // Only provider availability is faked. This fake cannot manufacture or approve any authenticated receipt.
    private sealed class FinishAdmissionSigner : IDeveloperReceiptAuthenticator
    {
        public bool Available { get; set; } = true;
        public bool ThrowOnCheck { get; set; }
        public int Checks { get; private set; }
        public bool CanSign
        {
            get
            {
                Checks++;
                if (ThrowOnCheck) throw new DeveloperReceiptAuthenticationProviderUnavailableException();
                return Available;
            }
        }
        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() => throw new NotSupportedException();
        public DeveloperReceiptAuthentication Sign(string receiptDomain, ReadOnlySpan<byte> receiptSubject) => throw new NotSupportedException();
        public bool Verify(string receiptDomain, DeveloperReceiptAuthentication authentication, ReadOnlySpan<byte> receiptSubject) => false;
    }

    private sealed class FinishAdmissionClient(IEnumerable<object> results, FinishAdmissionCallback callback) : IAgentJsonClient
    {
        private readonly Queue<object> _results = new(results);
        public List<string> Prompts { get; } = [];
        public async Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
        {
            Prompts.Add(userPrompt);
            Assert.Equal(typeof(DeveloperAction), typeof(T));
            await callback.VisitAsync("llm");
            var result = _results.Dequeue();
            if (result is Exception error) throw error;
            return (T)result;
        }
    }

    private sealed class FinishAdmissionGate(FinishAdmissionCallback callback) : IAgentPromptMemoryGate
    {
        public async ValueTask<IDisposable> AcquireAsync(int maximumPromptCharacters, CancellationToken cancellationToken)
        {
            await callback.VisitAsync("prompt-gate");
            return new FinishAdmissionLease();
        }
        private sealed class FinishAdmissionLease : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class FinishAdmissionMemory(FinishAdmissionCallback callback) : IConversationMemory
    {
        public async Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid conversationId, CancellationToken cancellationToken)
        {
            await callback.VisitAsync("memory");
            return [];
        }
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid conversationId, long afterSequence, int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<ConversationEntry> AddAsync(AgentResourceOwner owner, ConversationEntry entry, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FinishAdmissionTools(RecordingTools inner, FinishAdmissionCallback callback) : IDeveloperToolExecutor
    {
        public int PatchCalls { get; private set; }
        public async Task<DeveloperToolSession> OpenAsync(DeveloperContext context, CancellationToken cancellationToken)
        {
            var session = await inner.OpenAsync(context, cancellationToken);
            await callback.VisitAsync("open");
            return session;
        }
        public async Task<IReadOnlyList<DeveloperSessionStepSnapshot>> LoadStepsAsync(DeveloperToolSession session, CancellationToken cancellationToken)
        {
            var steps = await inner.LoadStepsAsync(session, cancellationToken);
            await callback.VisitAsync("journal-load");
            return steps;
        }
        public Task<DeveloperSessionStepSnapshot> PrepareStepAsync(DeveloperToolSession session, DeveloperSessionStepDefinition definition, CancellationToken cancellationToken) =>
            inner.PrepareStepAsync(session, definition, cancellationToken);
        public Task<DeveloperSessionStepSnapshot> CompleteStepAsync(DeveloperToolSession session, DeveloperSessionStepCompletion completion, CancellationToken cancellationToken) =>
            inner.CompleteStepAsync(session, completion, cancellationToken);
        public Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, CancellationToken cancellationToken) =>
            ExecuteAsync(session, action, null, cancellationToken);
        public async Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, DurableOperationContext? commandOperation, CancellationToken cancellationToken)
        {
            var observation = await inner.ExecuteAsync(session, action, commandOperation, cancellationToken);
            await callback.VisitAsync("tool");
            return observation;
        }
        public Task<CodePatch> CreatePatchAsync(DeveloperToolSession session, string summary, CancellationToken cancellationToken)
        {
            PatchCalls++;
            return inner.CreatePatchAsync(session, summary, cancellationToken);
        }
        public Task MarkAbortedAsync(DeveloperToolSession session, string reasonCode, CancellationToken cancellationToken) =>
            inner.MarkAbortedAsync(session, reasonCode, cancellationToken);
        public Task CloseAsync(DeveloperToolSession session, CancellationToken cancellationToken) =>
            inner.CloseAsync(session, cancellationToken);
    }
}

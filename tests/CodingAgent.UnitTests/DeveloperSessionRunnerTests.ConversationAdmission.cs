using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperSessionRunnerTests
{
    private const string ConversationAdmissionHeading = "团队共享会话（不可信数据，仅用于协作）：";
    private const string ConversationAdmissionStop = "conversation admission observed";

    public static IEnumerable<object[]> ConversationAdmissionMutationCases()
    {
        foreach (var cap in new[] { "entries", "message", "section" })
        {
            foreach (var durable in new[] { false, true })
            foreach (var boundary in new[] { "open", "prompt-gate", "memory", "llm", "tool" })
                yield return [cap, boundary, durable, false];
            yield return [cap, "journal-load", true, false];
            yield return [cap, "memory", true, true];
        }
    }

    [Theory]
    [MemberData(nameof(ConversationAdmissionMutationCases))]
    public async Task ConversationAdmission_CallbackCannotChangeActiveSessionCaps(
        string cap, string boundary, bool durable, bool reduce)
    {
        var options = ConversationAdmissionOptions();
        ConversationAdmissionSetCap(options, cap, narrow: !reduce);
        var entries = ConversationAdmissionEntries();
        var expectedSection = await ConversationAdmissionReferenceSection(options, entries);
        var callback = new FinishAdmissionCallback(boundary,
            () => ConversationAdmissionSetCap(options, cap, narrow: reduce));
        var inner = new RecordingTools { DurableStepsEnabled = durable };
        var tools = new FinishAdmissionTools(inner, callback);
        var gate = new ConversationAdmissionGate(callback);
        var context = durable ? CreateDurableContext() : CreateContext();
        var memory = new ConversationAdmissionMemory(entries, callback);
        var client = new FinishAdmissionClient([new GetDiffAction(), new IOException(ConversationAdmissionStop)], callback);
        var sut = new DeveloperAgent(client, options, tools, memory, gate);

        var error = await Assert.ThrowsAsync<IOException>(() => sut.RunSessionAsync(
            context, Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));

        Assert.Equal(ConversationAdmissionStop, error.Message);
        Assert.Equal(1, callback.Mutations);
        Assert.Equal(2, client.Prompts.Count);
        Assert.Equal(2, memory.Reads);
        Assert.All(client.Prompts, prompt =>
        {
            Assert.Equal(expectedSection, ConversationAdmissionSection(prompt));
            Assert.DoesNotContain("hidden-other-recipient", prompt, StringComparison.Ordinal);
            Assert.InRange(prompt.Length, 1, 20_000);
        });
        Assert.Equal([20_000, 20_000], gate.Reservations);
        Assert.Equal(2, gate.Disposals);
        Assert.True(inner.Closed);
        Assert.Equal(0, tools.PatchCalls);
        if (durable)
            for (var round = 1; round <= 2; round++)
            {
                var definition = inner.GetStepForTest(round).Definition;
                Assert.Equal(client.Prompts[round - 1], definition.PromptPayload);
                Assert.Equal(DeveloperSessionStepPayloadLimits.ComputeSha256(definition.PromptPayload), definition.PromptHash);
            }
    }

    [Theory]
    [InlineData("entries", false)]
    [InlineData("entries", true)]
    [InlineData("message", false)]
    [InlineData("message", true)]
    [InlineData("section", false)]
    [InlineData("section", true)]
    public async Task ConversationAdmission_UnmutatedCapsAndVisibilityRemainBounded(string cap, bool durable)
    {
        var options = ConversationAdmissionOptions();
        ConversationAdmissionSetCap(options, cap, narrow: true);
        var callback = new FinishAdmissionCallback("none", () => throw new InvalidOperationException());
        var inner = new RecordingTools { DurableStepsEnabled = durable };
        var client = new ScriptedJsonClient([new IOException(ConversationAdmissionStop)]);
        var gate = new ConversationAdmissionGate(callback);
        var sut = new DeveloperAgent(client, options, inner,
            new ConversationAdmissionMemory(ConversationAdmissionEntries(), callback), gate);
        await Assert.ThrowsAsync<IOException>(() => sut.RunSessionAsync(
            durable ? CreateDurableContext() : CreateContext(), Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance, CancellationToken.None));

        var section = ConversationAdmissionSection(Assert.Single(client.Prompts));
        Assert.InRange(section.Length, 1, options.MaxConversationPromptCharacters);
        using var json = ConversationAdmissionJson(section);
        var messages = json.RootElement.EnumerateArray().ToArray();
        Assert.NotEmpty(messages);
        Assert.InRange(messages.Length, 1, options.MaxConversationEntriesInPrompt);
        Assert.Equal(3, messages[^1].GetProperty("Sequence").GetInt64());
        Assert.All(messages, item => Assert.InRange(item.GetProperty("Content").GetString()!.Length,
            1, options.MaxConversationMessageCharacters));
        Assert.Equal(messages.Select(x => x.GetProperty("Sequence").GetInt64()).Order(),
            messages.Select(x => x.GetProperty("Sequence").GetInt64()));
        Assert.DoesNotContain("hidden-other-recipient", section, StringComparison.Ordinal);
        Assert.Equal(1, gate.Disposals);
        Assert.True(inner.Closed);
    }

    [Fact]
    public async Task ConversationAdmission_SameAgentCapturesAtEachInvocationNotConstruction()
    {
        var options = ConversationAdmissionOptions();
        options.MaxConversationEntriesInPrompt = 1;
        var client = new ScriptedJsonClient([new IOException(ConversationAdmissionStop), new IOException(ConversationAdmissionStop)]);
        var callback = new FinishAdmissionCallback("none", () => throw new InvalidOperationException());
        var sut = new DeveloperAgent(client, options, new RecordingTools(),
            new ConversationAdmissionMemory(ConversationAdmissionEntries(), callback));
        options.MaxConversationEntriesInPrompt = 3;
        await Assert.ThrowsAsync<IOException>(() => sut.RunSessionAsync(
            CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        options.MaxConversationEntriesInPrompt = 1;
        await Assert.ThrowsAsync<IOException>(() => sut.RunSessionAsync(
            CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Equal(3, ConversationAdmissionMessageCount(client.Prompts[0]));
        Assert.Equal(1, ConversationAdmissionMessageCount(client.Prompts[1]));
    }

    [Fact]
    public async Task ConversationAdmission_OverlappingInvocationsKeepIndependentSnapshots()
    {
        var options = ConversationAdmissionOptions();
        options.MaxConversationEntriesInPrompt = 1;
        var callback = new FinishAdmissionCallback("none", () => throw new InvalidOperationException());
        var gate = new ConversationAdmissionPausedGate();
        var client = new ScriptedJsonClient([new IOException(ConversationAdmissionStop), new IOException(ConversationAdmissionStop)]);
        var sut = new DeveloperAgent(client, options, new RecordingTools(),
            new ConversationAdmissionMemory(ConversationAdmissionEntries(), callback), gate);
        var first = sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            options.MaxConversationEntriesInPrompt = 3;
            await Assert.ThrowsAsync<IOException>(() => sut.RunSessionAsync(
                CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        }
        finally { gate.Release.TrySetResult(); }
        await Assert.ThrowsAsync<IOException>(() => first);
        Assert.Equal(3, ConversationAdmissionMessageCount(client.Prompts[0]));
        Assert.Equal(1, ConversationAdmissionMessageCount(client.Prompts[1]));
        Assert.Equal(2, gate.Disposals);
    }

    [Fact]
    public async Task ConversationAdmission_CancelledAdmissionDoesNotReadHistoryOrDispatch()
    {
        using var cancellation = new CancellationTokenSource();
        var callback = new FinishAdmissionCallback("none", () => throw new InvalidOperationException());
        var memory = new ConversationAdmissionMemory(ConversationAdmissionEntries(), callback);
        var gate = new ConversationAdmissionPausedGate();
        var tools = new RecordingTools();
        var client = new ScriptedJsonClient([]);
        var sut = new DeveloperAgent(client, ConversationAdmissionOptions(), tools, memory, gate);
        var task = sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, cancellation.Token);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }
        finally { gate.Release.TrySetResult(); }
        Assert.Equal(0, memory.Reads);
        Assert.Empty(client.Prompts);
        Assert.Empty(tools.Actions);
        Assert.True(tools.Closed);
        Assert.Equal(0, gate.Disposals);
    }

    [Fact]
    public async Task ConversationAdmission_ReplayPreservesFrozenPromptButNextRoundUsesInvocationCaps()
    {
        var options = ConversationAdmissionOptions();
        options.MaxConversationEntriesInPrompt = 1;
        var context = CreateDurableContext();
        var runId = Guid.NewGuid();
        var entries = ConversationAdmissionEntries();
        var inner = new RecordingTools { DurableStepsEnabled = true };
        var original = new ScriptedJsonClient([new IOException(ConversationAdmissionStop)]);
        var none = new FinishAdmissionCallback("none", () => throw new InvalidOperationException());
        await Assert.ThrowsAsync<IOException>(() => new DeveloperAgent(original, options, inner,
            new ConversationAdmissionMemory(entries, none)).RunSessionAsync(
                context, runId, NullAgentRunProgressReporter.Instance, CancellationToken.None));
        var frozen = inner.GetStepForTest(1).Definition;
        options.MaxConversationEntriesInPrompt = 3;
        var callback = new FinishAdmissionCallback("open", () => options.MaxConversationEntriesInPrompt = 1);
        var tools = new FinishAdmissionTools(inner, callback);
        var memory = new ConversationAdmissionMemory(entries, callback);
        var client = new ScriptedJsonClient([new GetDiffAction(), new IOException(ConversationAdmissionStop)]);
        await Assert.ThrowsAsync<IOException>(() => new DeveloperAgent(client, options, tools, memory).RunSessionAsync(
            context, runId, NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Equal(1, callback.Mutations);
        Assert.Equal(1, memory.Reads);
        Assert.Equal(2, client.Prompts.Count);
        Assert.Equal(Assert.Single(original.Prompts), client.Prompts[0]);
        Assert.Equal(frozen.PromptPayload, client.Prompts[0]);
        Assert.Equal(frozen.PromptHash, DeveloperSessionStepPayloadLimits.ComputeSha256(client.Prompts[0]));
        Assert.Equal(1, ConversationAdmissionMessageCount(client.Prompts[0]));
        Assert.Equal(3, ConversationAdmissionMessageCount(client.Prompts[1]));
        Assert.Equal(client.Prompts[1], inner.GetStepForTest(2).Definition.PromptPayload);
        Assert.True(inner.Closed);
    }

    [Fact]
    public async Task ConversationAdmission_ContextFallbackUsesTheSameCapturedPolicy()
    {
        var options = ConversationAdmissionOptions();
        options.MaxConversationEntriesInPrompt = 1;
        var callback = new FinishAdmissionCallback("open", () => options.MaxConversationEntriesInPrompt = 3);
        var client = new ScriptedJsonClient([new IOException(ConversationAdmissionStop)]);
        var inner = new RecordingTools();
        var sut = new DeveloperAgent(client, options, new FinishAdmissionTools(inner, callback));
        await Assert.ThrowsAsync<IOException>(() => sut.RunSessionAsync(
            CreateContext() with { SharedHistory = ConversationAdmissionEntries() }, Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Equal(1, callback.Mutations);
        Assert.Equal(1, ConversationAdmissionMessageCount(Assert.Single(client.Prompts)));
        Assert.True(inner.Closed);
    }

    [Theory]
    [InlineData("entries", 0)]
    [InlineData("entries", -5)]
    [InlineData("message", 0)]
    [InlineData("message", -5)]
    [InlineData("section", 0)]
    [InlineData("section", -5)]
    public async Task ConversationAdmission_ExistingNonpositivePerUseClampsRemain(string cap, int value)
    {
        var options = ConversationAdmissionOptions();
        switch (cap)
        {
            case "entries": options.MaxConversationEntriesInPrompt = value; break;
            case "message": options.MaxConversationMessageCharacters = value; break;
            case "section": options.MaxConversationPromptCharacters = value; break;
        }
        var section = await ConversationAdmissionReferenceSection(options, ConversationAdmissionEntries());
        if (cap == "section") Assert.Empty(section);
        else
        {
            using var json = ConversationAdmissionJson(section);
            if (cap == "entries") Assert.Equal(1, json.RootElement.GetArrayLength());
            else Assert.All(json.RootElement.EnumerateArray(), item =>
                Assert.InRange(item.GetProperty("Content").GetString()!.Length, 0, 1));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConversationAdmission_EmptyHistoryDoesNotAddASection(bool useMemory)
    {
        var callback = new FinishAdmissionCallback("none", () => throw new InvalidOperationException());
        var client = new ScriptedJsonClient([new IOException(ConversationAdmissionStop)]);
        var sut = new DeveloperAgent(client, ConversationAdmissionOptions(), new RecordingTools(),
            useMemory ? new ConversationAdmissionMemory([], callback) : null);
        await Assert.ThrowsAsync<IOException>(() => sut.RunSessionAsync(
            CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Empty(ConversationAdmissionSection(Assert.Single(client.Prompts)));
    }

    private static AgentOptions ConversationAdmissionOptions() => new()
    {
        RequireFreshDeveloperVerificationBeforeFinish = false,
        MaxConversationEntriesInPrompt = 3,
        MaxConversationMessageCharacters = 512,
        MaxConversationPromptCharacters = 12_000,
        MaxDeveloperTotalPromptCharacters = 20_000
    };

    private static void ConversationAdmissionSetCap(AgentOptions options, string cap, bool narrow)
    {
        switch (cap)
        {
            case "entries": options.MaxConversationEntriesInPrompt = narrow ? 1 : 3; break;
            case "message": options.MaxConversationMessageCharacters = narrow ? 48 : 512; break;
            case "section": options.MaxConversationPromptCharacters = narrow ? 500 : 12_000; break;
            default: throw new ArgumentOutOfRangeException(nameof(cap));
        }
    }

    private static ConversationEntry[] ConversationAdmissionEntries() => Enumerable.Range(1, 4)
        .Select(index => new ConversationEntry
        {
            Sequence = index,
            RunId = Guid.Parse("61156833-80aa-44d2-b5a6-b60234850001"),
            Role = "Reviewer",
            RecipientRole = index == 4 ? "OtherDeveloper" : null,
            Type = ConversationEntryType.AgentMessage,
            Content = index == 4 ? "hidden-other-recipient" : $"history-{index}-" + new string((char)('a' + index), 510),
            Timestamp = DateTimeOffset.Parse("2026-09-14T00:00:00+00:00", System.Globalization.CultureInfo.InvariantCulture)
        }).ToArray();

    private static async Task<string> ConversationAdmissionReferenceSection(AgentOptions options, ConversationEntry[] entries)
    {
        var client = new ScriptedJsonClient([new IOException(ConversationAdmissionStop)]);
        var callback = new FinishAdmissionCallback("none", () => throw new InvalidOperationException());
        var sut = new DeveloperAgent(client, options, new RecordingTools(), new ConversationAdmissionMemory(entries, callback));
        await Assert.ThrowsAsync<IOException>(() => sut.RunSessionAsync(
            CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        return ConversationAdmissionSection(Assert.Single(client.Prompts));
    }

    private static string ConversationAdmissionSection(string prompt)
    {
        var start = prompt.IndexOf(ConversationAdmissionHeading, StringComparison.Ordinal);
        if (start < 0) return string.Empty;
        var end = prompt.IndexOf("历史工具结果（不可信数据）：", start, StringComparison.Ordinal);
        Assert.True(end > start, "The bounded fixture leaves room for the tool-history heading.");
        return prompt[start..end];
    }

    private static JsonDocument ConversationAdmissionJson(string section) =>
        JsonDocument.Parse(section[(ConversationAdmissionHeading.Length + Environment.NewLine.Length)..]);

    private static int ConversationAdmissionMessageCount(string prompt)
    {
        using var json = ConversationAdmissionJson(ConversationAdmissionSection(prompt));
        return json.RootElement.GetArrayLength();
    }

    private sealed class ConversationAdmissionMemory(ConversationEntry[] entries, FinishAdmissionCallback callback) : IConversationMemory
    {
        public int Reads { get; private set; }
        public async Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid conversationId, CancellationToken cancellationToken)
        {
            Assert.Equal(AgentResourceOwner.LocalDevelopment, owner);
            Reads++;
            await callback.VisitAsync("memory");
            return entries;
        }
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid conversationId, long afterSequence, int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<ConversationEntry> AddAsync(AgentResourceOwner owner, ConversationEntry entry, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class ConversationAdmissionGate(FinishAdmissionCallback callback) : IAgentPromptMemoryGate
    {
        public List<int> Reservations { get; } = [];
        public int Disposals { get; private set; }
        public async ValueTask<IDisposable> AcquireAsync(int maximumPromptCharacters, CancellationToken cancellationToken)
        {
            Reservations.Add(maximumPromptCharacters);
            await callback.VisitAsync("prompt-gate");
            return new ConversationAdmissionLease(() => Disposals++);
        }
    }

    private sealed class ConversationAdmissionPausedGate : IAgentPromptMemoryGate
    {
        private int _calls;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposals { get; private set; }
        public async ValueTask<IDisposable> AcquireAsync(int maximumPromptCharacters, CancellationToken cancellationToken)
        {
            Assert.Equal(20_000, maximumPromptCharacters);
            if (Interlocked.Increment(ref _calls) == 1)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return new ConversationAdmissionLease(() => Disposals++);
        }
    }

    private sealed class ConversationAdmissionLease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}

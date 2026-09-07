using System.Text.Json;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;

namespace CodingAgent.UnitTests;

public sealed class SemanticKernelJsonClientTests
{

    [Fact]
    public async Task CompleteAsync_UsesChatServiceFromAutoSelectedProviderContext()
    {
        var chat = new StubChatCompletionService("{\"value\":\"ok\"}");
        var provider = new StubChatCompletionProvider(new AgentChatCompletionContext(
            "gpt-5.3-codex",
            "highest-version-codex-model",
            Kernel.CreateBuilder().Build(),
            chat));
        var client = new SemanticKernelJsonClient(
            provider,
            new OpenAIOptions
            {
                ApiKey = "test-secret",
                ModelId = "legacy-fixed-model",
                JsonRetryCount = 0,
                MaxOutputTokensPerCall = 1_234
            },
            new AgentOptions(),
            new AgentExecutionBudget(),
            NullLogger<SemanticKernelJsonClient>.Instance);

        var result = await client.CompleteAsync<TestReply>("system", "user", CancellationToken.None);

        Assert.Equal("ok", result.Value);
        Assert.Equal(1, provider.CallCount);
        Assert.Equal(AgentModelPurpose.General, provider.LastRequest?.Purpose);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal([1_234], chat.MaxTokenRequests);
    }

    [Fact]
    public async Task CompleteAsync_ResponseBodyLimitStopsLegacyRetryWithSpecificFailure()
    {
        var bodyLimit = new OpenAIResponseBodyLimitExceededException(maximumBytes: 8, observedBytes: 9);
        var chat = new ThrowingChatCompletionService(bodyLimit);
        var provider = new StubChatCompletionProvider(Context("gpt-5.3-codex", chat));
        var client = new SemanticKernelJsonClient(
            provider,
            new OpenAIOptions
            {
                ApiKey = "test-secret",
                ModelId = "gpt-5.3-codex",
                JsonRetryCount = 3,
                RetryBaseDelayMilliseconds = 0
            },
            new AgentOptions(),
            new AgentExecutionBudget(),
            NullLogger<SemanticKernelJsonClient>.Instance);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CompleteAsync<TestReply>("system", "user", CancellationToken.None));

        Assert.Contains("transport 正文上限", exception.Message, StringComparison.Ordinal);
        Assert.Same(bodyLimit, exception.InnerException);
        Assert.Equal(1, provider.CallCount);
        Assert.Equal(1, chat.CallCount);
    }

    [Fact]
    public async Task CompleteAsync_ResponseBufferAdmissionStopsLegacyRetryWithoutClaimingRemoteNonExecution()
    {
        var admission = new OpenAIResponseBufferAdmissionRejectedException(
            OpenAIResponseBufferAdmissionFailure.CapacityTimeout,
            requestedBytes: 8,
            capacityBytes: 64);
        var chat = new ThrowingChatCompletionService(admission);
        var provider = new StubChatCompletionProvider(Context("gpt-5.3-codex", chat));
        var client = new SemanticKernelJsonClient(
            provider,
            new OpenAIOptions
            {
                ApiKey = "test-secret",
                ModelId = "gpt-5.3-codex",
                JsonRetryCount = 3,
                RetryBaseDelayMilliseconds = 0
            },
            new AgentOptions(),
            new AgentExecutionBudget(),
            NullLogger<SemanticKernelJsonClient>.Instance);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CompleteAsync<TestReply>("system", "user", CancellationToken.None));

        Assert.Contains("缓冲容量", exception.Message, StringComparison.Ordinal);
        Assert.Contains("远端执行和计费状态", exception.Message, StringComparison.Ordinal);
        Assert.Same(admission, exception.InnerException);
        Assert.Equal(1, provider.CallCount);
        Assert.Equal(1, chat.CallCount);
    }

    [Fact]
    public async Task CompleteAsync_RequestBufferAdmissionStopsLegacyRetryWithSpecificPreDispatchFailure()
    {
        var admission = new OpenAIRequestBufferAdmissionRejectedException(
            OpenAIRequestBufferAdmissionFailure.CapacityTimeout,
            requestedBytes: 8,
            capacityBytes: 64);
        var chat = new ThrowingChatCompletionService(admission);
        var provider = new StubChatCompletionProvider(Context("gpt-5.3-codex", chat));
        var client = new SemanticKernelJsonClient(
            provider,
            new OpenAIOptions
            {
                ApiKey = "test-secret",
                ModelId = "gpt-5.3-codex",
                JsonRetryCount = 3,
                RetryBaseDelayMilliseconds = 0
            },
            new AgentOptions(),
            new AgentExecutionBudget(),
            NullLogger<SemanticKernelJsonClient>.Instance);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CompleteAsync<TestReply>("system", "user", CancellationToken.None));

        Assert.Contains("transport buffer", exception.Message, StringComparison.Ordinal);
        Assert.Contains("网络派发前拒绝", exception.Message, StringComparison.Ordinal);
        Assert.Same(admission, exception.InnerException);
        Assert.Equal(1, provider.CallCount);
        Assert.Equal(1, chat.CallCount);
    }

    [Fact]
    public async Task CompleteAsync_RequestBodyLimitStopsLegacyRetryWithSpecificPreDispatchFailure()
    {
        var bodyLimit = new OpenAIRequestBodyLimitExceededException(maximumBytes: 8, observedBytes: 9);
        var chat = new ThrowingChatCompletionService(bodyLimit);
        var provider = new StubChatCompletionProvider(Context("gpt-5.3-codex", chat));
        var client = new SemanticKernelJsonClient(
            provider,
            new OpenAIOptions
            {
                ApiKey = "test-secret",
                ModelId = "gpt-5.3-codex",
                JsonRetryCount = 3,
                RetryBaseDelayMilliseconds = 0
            },
            new AgentOptions(),
            new AgentExecutionBudget(),
            NullLogger<SemanticKernelJsonClient>.Instance);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CompleteAsync<TestReply>("system", "user", CancellationToken.None));

        Assert.Contains("transport 正文上限", exception.Message, StringComparison.Ordinal);
        Assert.Contains("网络派发前拒绝", exception.Message, StringComparison.Ordinal);
        Assert.Same(bodyLimit, exception.InnerException);
        Assert.Equal(1, provider.CallCount);
        Assert.Equal(1, chat.CallCount);
    }

    [Fact]
    public async Task CompleteAsync_SwitchesToNextAutonomousModelAfterInvalidOutput()
    {
        var firstChat = new StubChatCompletionService("not-json");
        var secondChat = new StubChatCompletionService("{\"value\":\"recovered\"}");
        var provider = new RoutingStubProvider(
            Context("gpt-5.3-codex", firstChat),
            Context("gpt-5.6-sol", secondChat));
        var client = new SemanticKernelJsonClient(
            provider,
            new OpenAIOptions
            {
                ApiKey = "test-secret",
                ModelId = "gpt-5.5",
                JsonRetryCount = 1,
                RetryBaseDelayMilliseconds = 0
            },
            new AgentOptions(),
            new AgentExecutionBudget(),
            NullLogger<SemanticKernelJsonClient>.Instance);

        var result = await client.CompleteAsync<TestReply>(
            AgentModelPurpose.Coding,
            "system",
            "user",
            CancellationToken.None);

        Assert.Equal("recovered", result.Value);
        Assert.Equal(["gpt-5.3-codex", "gpt-5.6-sol"], provider.SelectedModels);
        Assert.Contains("gpt-5.3-codex", provider.Exclusions[1]);
        Assert.Equal(AgentModelPurpose.Coding, provider.LastRequest?.Purpose);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(DurableLlmPayloadLimits.MaximumRawResponseCharacters + 1)]
    public void Constructor_RejectsResponseLimitOutsideDurableStorageBoundary(int maximumCharacters)
    {
        var provider = new StubChatCompletionProvider(Context(
            "gpt-5.5",
            new StubChatCompletionService("{\"value\":\"ok\"}")));

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() => new SemanticKernelJsonClient(
            provider,
            new OpenAIOptions
            {
                ApiKey = "test-secret",
                ModelId = "gpt-5.5",
                MaxResponseCharacters = maximumCharacters
            },
            new AgentOptions(),
            new AgentExecutionBudget(),
            NullLogger<SemanticKernelJsonClient>.Instance));

        Assert.Equal(nameof(OpenAIOptions.MaxResponseCharacters), exception.ParamName);
    }

    [Fact]
    public void DeserializeJsonResponse_AcceptsOneStrictObject_WithWhitespaceEscapesAndOutOfOrderDiscriminator()
    {
        const string response = " \n{\"query\":\"class C { \\\"x\\\" }\",\"reason\":\"find\",\"type\":\"searchText\"}\t";

        var action = SemanticKernelJsonClient.DeserializeJsonResponse<DeveloperAction>(response);

        Assert.Equal("class C { \"x\" }", Assert.IsType<SearchTextAction>(action).Query);
    }

    [Fact]
    public void DeserializeJsonResponse_RejectsConcatenatedObjects()
    {
        const string response = "{\"type\":\"listFiles\",\"reason\":\"inspect\"}{\"type\":\"getDiff\",\"reason\":\"done\"}";

        AssertStrictJsonRejected<DeveloperAction>(response);
    }

    [Theory]
    [InlineData("metadata {\"note\":\"draft\"} {\"type\":\"getDiff\",\"reason\":\"inspect\"}")]
    [InlineData("```json\n{\"type\":\"getDiff\",\"reason\":\"inspect\"}\n```")]
    [InlineData("{\"type\":\"getDiff\",\"reason\":\"inspect\"} trailing")]
    public void DeserializeJsonResponse_RejectsProseMarkdownOrTrailingEnvelope(string response)
    {
        AssertStrictJsonRejected<DeveloperAction>(response);
    }

    [Fact]
    public void DeserializeJsonResponse_RejectsCompatibilityWrapper()
    {
        const string response = "{\"metadata\":{\"note\":\"draft\"},\"action\":{\"type\":\"getDiff\",\"reason\":\"inspect\"}}";

        AssertStrictJsonRejected<DeveloperAction>(response);
    }

    [Theory]
    [InlineData("{\"type\":\"getDiff\",\"reason\":\"inspect\",\"reason\":\"override\"}")]
    [InlineData("{\"type\":\"getDiff\",\"reason\":\"inspect\",\"unexpected\":true}")]
    [InlineData("{\"type\":\"getDiff\",\"reason\":\"inspect\",\"Reason\":\"override\"}")]
    public void DeserializeJsonResponse_RejectsDuplicateUnknownOrCaseVariantActionProperty(string response)
    {
        AssertStrictJsonRejected<DeveloperAction>(response);
    }

    [Theory]
    [InlineData("{\"type\":\"applyTextEdits\",\"reason\":\"edit\",\"edits\":[{\"filePath\":\"src/A.cs\",\"operation\":\"Update\",\"replacement\":\"x\",\"reason\":\"first\",\"reason\":\"second\"}]}")]
    [InlineData("{\"type\":\"applyTextEdits\",\"reason\":\"edit\",\"edits\":[{\"filePath\":\"src/A.cs\",\"operation\":\"Update\",\"replacement\":\"x\",\"reason\":\"edit\",\"unexpected\":true}]}")]
    public void DeserializeJsonResponse_RejectsDuplicateOrUnknownNestedProperty(string response)
    {
        AssertStrictJsonRejected<DeveloperAction>(response);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("update")]
    public void DeserializeJsonResponse_RejectsNumericOrCaseVariantEnumValue(string operation)
    {
        var encodedOperation = operation == "1" ? operation : $"\"{operation}\"";
        var response = "{\"type\":\"applyTextEdits\",\"reason\":\"edit\",\"edits\":[{\"filePath\":\"src/A.cs\",\"operation\":" +
            encodedOperation + ",\"replacement\":\"x\",\"reason\":\"edit\"}]}";

        AssertStrictJsonRejected<DeveloperAction>(response);
    }

    [Fact]
    public void DeserializeJsonResponse_AcceptsCanonicalEnumValue()
    {
        const string response = "{\"type\":\"applyTextEdits\",\"reason\":\"edit\",\"edits\":[{\"filePath\":\"src/A.cs\",\"operation\":\"Update\",\"replacement\":\"x\",\"reason\":\"edit\"}]}";

        var action = SemanticKernelJsonClient.DeserializeJsonResponse<DeveloperAction>(response);

        Assert.Equal(PatchOperation.Update, Assert.Single(Assert.IsType<ApplyTextEditsAction>(action).Edits).Operation);
    }

    [Fact]
    public void DeserializeJsonResponse_RoundTripsAllProductionResponseContractsThroughCanonicalReplay()
    {
        var step = new TaskStep
        {
            Id = "step-1",
            Title = "Update target",
            Description = "Change behavior",
            Module = "Core",
            RequiredRole = "BackendDeveloper",
            Dependencies = [],
            TargetFiles = ["src/Target.cs"],
            AllowedPaths = ["src/**"],
            AcceptanceCriteria = ["Builds"],
            Status = WorkItemStatus.Pending
        };
        AssertCanonicalRoundTrip(new TaskPlan
        {
            Goal = "Ship safely",
            Summary = "One bounded change",
            Assumptions = ["Existing tests are authoritative"],
            Risks = ["Compatibility"],
            Modules =
            [
                new ProjectModule
                {
                    Name = "Core",
                    RootPath = "src",
                    Dependencies = [],
                    Owners = ["BackendDeveloper"]
                }
            ],
            Steps = [step]
        });

        AssertCanonicalRoundTrip(new CodePatch
        {
            WorkItemId = "step-1",
            AuthorRole = "BackendDeveloper",
            Summary = "Update target",
            BaseCommitSha = new string('a', 40),
            Changes =
            [
                new FilePatch
                {
                    FilePath = "src/Target.cs",
                    Operation = PatchOperation.Update,
                    OriginalContentHash = new string('b', 64),
                    OriginalContent = "old",
                    NewContent = "new",
                    UnifiedDiff = "@@ -1 +1 @@",
                    Reason = "meet acceptance criteria"
                }
            ],
            SuggestedCommands = ["dotnet test"]
        });

        AssertCanonicalRoundTrip(new PatchJudgeDecision
        {
            SelectedCandidateId = "candidate-a",
            Summary = "lowest-risk candidate",
            Scores =
            [
                new PatchCandidateScore
                {
                    CandidateId = "candidate-a",
                    Correctness = 5,
                    Minimality = 4,
                    Maintainability = 5,
                    Security = 5,
                    Testability = 4,
                    Risk = 1,
                    TotalScore = 22,
                    Reasoning = "bounded change",
                    Concerns = ["none"]
                }
            ]
        });

        AssertCanonicalRoundTrip(new ReviewResult
        {
            Approved = false,
            ReviewerRole = "SecurityReviewer",
            Summary = "one issue",
            Issues =
            [
                new ReviewIssue
                {
                    FilePath = "src/Target.cs",
                    Line = 12,
                    Severity = ReviewSeverity.High,
                    Category = ReviewCategory.Security,
                    Problem = "unsafe input",
                    Suggestion = "validate input"
                }
            ]
        });

        DeveloperAction action = new ApplyTextEditsAction
        {
            Reason = "apply bounded edit",
            Edits =
            [
                new TextEdit
                {
                    FilePath = "src/Target.cs",
                    Operation = PatchOperation.Update,
                    ExpectedFileHash = new string('c', 64),
                    OldText = "old",
                    Replacement = "new",
                    Reason = "meet acceptance criteria"
                }
            ]
        };
        AssertCanonicalRoundTrip(action);
    }

    [Theory]
    [InlineData("{\"value\":null}")]
    [InlineData("{}")]
    public void DeserializeJsonResponse_RejectsNullOrMissingRequiredConstructorParameter(string response)
    {
        AssertStrictJsonRejected<TestReply>(response);
    }

    [Fact]
    public void DeserializeJsonResponse_RejectsPayloadBeyondPinnedMaximumDepth()
    {
        var response = string.Concat(Enumerable.Repeat("{\"child\":", 65)) +
            "null" + new string('}', 65);

        AssertStrictJsonRejected<RecursiveReply>(response);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"value\":\"ok\",}")]
    [InlineData("{/*comment*/\"value\":\"ok\"}")]
    public void DeserializeJsonResponse_RejectsNonObjectTrailingCommaOrComment(string response)
    {
        AssertStrictJsonRejected<TestReply>(response);
    }

    private static void AssertCanonicalRoundTrip<T>(T expected)
    {
        var canonical = CanonicalJsonV1.Serialize(expected);

        var actual = SemanticKernelJsonClient.DeserializeJsonResponse<T>(canonical);

        Assert.Equal(canonical, CanonicalJsonV1.Serialize(actual));
    }

    private static void AssertStrictJsonRejected<T>(string response)
    {
        var exception = Record.Exception(() => SemanticKernelJsonClient.DeserializeJsonResponse<T>(response));

        Assert.NotNull(exception);
        Assert.True(
            exception is JsonException or NotSupportedException,
            $"Expected strict JSON rejection, got {exception.GetType().FullName}: {exception.Message}");
    }

    private sealed record TestReply(string Value);
    private sealed class RecursiveReply { public RecursiveReply? Child { get; set; } }
    private static AgentChatCompletionContext Context(
        string modelId,
        IChatCompletionService chat) =>
        new(modelId, "test-route", Kernel.CreateBuilder().Build(), chat);

    private sealed class RoutingStubProvider(params AgentChatCompletionContext[] contexts)
        : IAgentChatCompletionProvider
    {
        public string EndpointFingerprint { get; } =
            OpenAIEndpointPolicy.Resolve(null).EndpointFingerprint;
        public string TransportFingerprint { get; } =
            OpenAITransportPolicy.Resolve(null, requireEgressProxy: false).TransportFingerprint;
        public List<string> SelectedModels { get; } = [];
        public List<IReadOnlyCollection<string>> Exclusions { get; } = [];
        public AgentModelRequest? LastRequest { get; private set; }

        public Task<AgentChatCompletionContext> GetAsync(
            AgentModelRequest request,
            IReadOnlyCollection<string> excludedModelIds,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            Exclusions.Add(excludedModelIds.ToArray());
            var context = contexts.First(item => !excludedModelIds.Contains(item.ModelId, StringComparer.OrdinalIgnoreCase));
            SelectedModels.Add(context.ModelId);
            return Task.FromResult(context);
        }

        public Task<AgentChatCompletionContext> GetPinnedAsync(
            string modelId,
            string selectionReason,
            CancellationToken cancellationToken)
        {
            var context = contexts.First(item => string.Equals(item.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
            SelectedModels.Add(context.ModelId);
            return Task.FromResult(context with { SelectionReason = selectionReason });
        }
    }


    private sealed class StubChatCompletionProvider(AgentChatCompletionContext context)
        : IAgentChatCompletionProvider
    {
        public string EndpointFingerprint { get; } =
            OpenAIEndpointPolicy.Resolve(null).EndpointFingerprint;
        public string TransportFingerprint { get; } =
            OpenAITransportPolicy.Resolve(null, requireEgressProxy: false).TransportFingerprint;
        public int CallCount { get; private set; }

        public AgentModelRequest? LastRequest { get; private set; }

        public Task<AgentChatCompletionContext> GetAsync(
            AgentModelRequest request,
            IReadOnlyCollection<string> excludedModelIds,
            CancellationToken cancellationToken)
        {
            CallCount++;
            LastRequest = request;
            return Task.FromResult(context);
        }

        public Task<AgentChatCompletionContext> GetPinnedAsync(
            string modelId,
            string selectionReason,
            CancellationToken cancellationToken)
        {
            CallCount++;
            if (!string.Equals(context.ModelId, modelId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Unexpected pinned model '{modelId}'.");
            return Task.FromResult(context with { SelectionReason = selectionReason });
        }
    }

    private sealed class ThrowingChatCompletionService(Exception exception) : IChatCompletionService
    {
        public IReadOnlyDictionary<string, object?> Attributes { get; } =
            new Dictionary<string, object?> { ["ModelId"] = "gpt-5.3-codex" };
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<ChatMessageContent>> GetChatMessageContentsAsync(
            ChatHistory chatHistory,
            PromptExecutionSettings? executionSettings = null,
            Kernel? kernel = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromException<IReadOnlyList<ChatMessageContent>>(exception);
        }

        public async IAsyncEnumerable<StreamingChatMessageContent> GetStreamingChatMessageContentsAsync(
            ChatHistory chatHistory,
            PromptExecutionSettings? executionSettings = null,
            Kernel? kernel = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class StubChatCompletionService(string response) : IChatCompletionService
    {
        private readonly List<int?> _maxTokenRequests = [];

        public IReadOnlyDictionary<string, object?> Attributes { get; } =
            new Dictionary<string, object?> { ["ModelId"] = "gpt-5.3-codex" };
        public int CallCount { get; private set; }
        public int?[] MaxTokenRequests => _maxTokenRequests.ToArray();

        public Task<IReadOnlyList<ChatMessageContent>> GetChatMessageContentsAsync(
            ChatHistory chatHistory,
            PromptExecutionSettings? executionSettings = null,
            Kernel? kernel = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            _maxTokenRequests.Add((executionSettings as OpenAIPromptExecutionSettings)?.MaxTokens);
            var usage = OpenAI.Chat.OpenAIChatModelFactory.ChatTokenUsage(
                outputTokenCount: 3,
                inputTokenCount: 5,
                totalTokenCount: 8,
                outputTokenDetails: null,
                inputTokenDetails: null);
#pragma warning disable OPENAI001
            var completion = OpenAI.Chat.OpenAIChatModelFactory.ChatCompletion(
                id: "unit-test-completion",
                finishReason: OpenAI.Chat.ChatFinishReason.Stop,
                content: new OpenAI.Chat.ChatMessageContent(response),
                role: OpenAI.Chat.ChatMessageRole.Assistant,
                createdAt: DateTimeOffset.UtcNow,
                model: "gpt-5.3-codex",
                usage: usage);
#pragma warning restore OPENAI001
            IReadOnlyList<ChatMessageContent> messages =
            [
                CreateOpenAIMessageContent(
                    completion,
                    "gpt-5.3-codex")
            ];
            return Task.FromResult(messages);
        }

        private static OpenAIChatMessageContent CreateOpenAIMessageContent(
            OpenAI.Chat.ChatCompletion completion,
            string modelId) =>
            (OpenAIChatMessageContent)Activator.CreateInstance(
                typeof(OpenAIChatMessageContent),
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic,
                binder: null,
                args: [completion, modelId, new Dictionary<string, object>()],
                culture: null)!;

        public async IAsyncEnumerable<StreamingChatMessageContent> GetStreamingChatMessageContentsAsync(
            ChatHistory chatHistory,
            PromptExecutionSettings? executionSettings = null,
            Kernel? kernel = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}

using System.ClientModel.Primitives;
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
        Assert.Equal([0.1], chat.Temperatures);
        var responseFormat = Assert.IsAssignableFrom<OpenAI.Chat.ChatResponseFormat>(Assert.Single(chat.ResponseFormats));
        using var responseFormatDocument = JsonDocument.Parse(
            ModelReaderWriter.Write(responseFormat, ModelReaderWriterOptions.Json));
        Assert.Equal("json_schema", responseFormatDocument.RootElement.GetProperty("type").GetString());
        var responseFormatContract = responseFormatDocument.RootElement.GetProperty("json_schema");
        Assert.True(responseFormatContract.GetProperty("strict").GetBoolean());
        var responseSchema = responseFormatContract.GetProperty("schema");
        Assert.True(responseSchema.GetProperty("properties").TryGetProperty("value", out _));
        Assert.False(responseSchema.GetProperty("properties").TryGetProperty("Value", out _));
    }

    [Fact]
    public async Task CompleteAsync_OmitsTemperatureForCodexAutoReviewModel()
    {
        var chat = new StubChatCompletionService("{\"value\":\"ok\"}");
        var provider = new StubChatCompletionProvider(new AgentChatCompletionContext(
            "CoDeX-AuTo-ReViEw",
            "review-model",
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
        Assert.Null(Assert.Single(chat.Temperatures));
        Assert.NotNull(Assert.Single(chat.ResponseFormats));
    }

    [Fact]
    public void CreateCanonicalStructuredOutputSchema_UsesClosedCamelCaseTaskPlanContract()
    {
        var schema = SemanticKernelJsonClient.CreateCanonicalStructuredOutputSchema(typeof(TaskPlan));
        var propertyNames = CollectSchemaPropertyNames(schema);

        Assert.Contains("goal", propertyNames);
        Assert.Contains("summary", propertyNames);
        Assert.Contains("rootPath", propertyNames);
        Assert.Contains("requiredRole", propertyNames);
        Assert.Contains("acceptanceCriteria", propertyNames);
        Assert.DoesNotContain("Goal", propertyNames);
        Assert.DoesNotContain("RootPath", propertyNames);
        Assert.DoesNotContain("RequiredRole", propertyNames);
        Assert.DoesNotContain(propertyNames, static name => name.Length > 0 && char.IsUpper(name[0]));
        AssertObjectSchemasAreClosedAndRequired(schema);
    }

    [Fact]
    public void CreateCanonicalStructuredOutputSchema_EnvelopesPolymorphicDeveloperActionAndUsesStrictEnumSchema()
    {
        var schema = SemanticKernelJsonClient.CreateCanonicalStructuredOutputSchema(typeof(DeveloperAction));

        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.False(schema.TryGetProperty("anyOf", out _));
        var properties = schema.GetProperty("properties");
        Assert.Equal(["result"], properties.EnumerateObject().Select(static property => property.Name).ToArray());
        Assert.Equal(["result"], schema.GetProperty("required").EnumerateArray()
            .Select(static item => item.GetString()!).ToArray());
        Assert.Equal(JsonValueKind.False, schema.GetProperty("additionalProperties").ValueKind);

        var resultSchema = properties.GetProperty("result");
        Assert.Equal(["anyOf"], resultSchema.EnumerateObject()
            .Select(static property => property.Name).ToArray());
        Assert.True(resultSchema.TryGetProperty("anyOf", out var alternatives));
        Assert.NotEmpty(alternatives.EnumerateArray());
        var discriminatorValues = alternatives.EnumerateArray()
            .Select(static alternative =>
            {
                Assert.Equal("object", alternative.GetProperty("type").GetString());
                var discriminator = alternative.GetProperty("properties").GetProperty("type");
                Assert.Equal("string", discriminator.GetProperty("type").GetString());
                Assert.Equal(JsonValueKind.String, discriminator.GetProperty("const").ValueKind);
                return discriminator.GetProperty("const").GetString()!;
            })
            .ToArray();
        Assert.Equal(
            alternatives.GetArrayLength(),
            discriminatorValues.Distinct(StringComparer.Ordinal).Count());
        var operationSchema = Assert.Single(CollectSchemaProperties(schema, "operation"));
        Assert.Equal("string", operationSchema.GetProperty("type").GetString());
        Assert.Equal(
            ["Create", "Update", "Delete"],
            operationSchema.GetProperty("enum").EnumerateArray()
                .Select(static item => item.GetString()!).ToArray());
        AssertObjectSchemasAreClosedAndRequired(schema);
    }

    [Fact]
    public void CreateCanonicalStructuredOutputSchema_LeavesNonPolymorphicContractDirect()
    {
        var schema = SemanticKernelJsonClient.CreateCanonicalStructuredOutputSchema(typeof(TestReply));

        Assert.True(schema.GetProperty("properties").TryGetProperty("value", out _));
        Assert.False(schema.GetProperty("properties").TryGetProperty("result", out _));
        Assert.False(schema.TryGetProperty("anyOf", out _));
        Assert.Equal(
            "ok",
            SemanticKernelJsonClient.DeserializeStructuredOutputResponse<TestReply>("{\"value\":\"ok\"}").Value);
        AssertStructuredJsonRejected<TestReply>("{\"result\":{\"value\":\"ok\"}}");
    }

    [Fact]
    public void DeserializeStructuredOutputResponse_UnwrapsPolymorphicDeveloperAction()
    {
        const string response = "{\"result\":{\"type\":\"applyTextEdits\",\"reason\":\"edit\",\"edits\":[{\"filePath\":\"src/A.cs\",\"operation\":\"Update\",\"replacement\":\"x\",\"reason\":\"edit\"}]}}";

        var action = SemanticKernelJsonClient.DeserializeStructuredOutputResponse<DeveloperAction>(response);

        var edit = Assert.Single(Assert.IsType<ApplyTextEditsAction>(action).Edits);
        Assert.Equal("src/A.cs", edit.FilePath);
        Assert.Equal(PatchOperation.Update, edit.Operation);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"result\":{\"type\":\"getDiff\",\"reason\":\"inspect\"},\"extra\":true}")]
    [InlineData("{\"result\":{\"type\":\"unknown\",\"reason\":\"inspect\"}}")]
    [InlineData("{\"result\":{\"type\":\"applyTextEdits\",\"reason\":\"edit\",\"edits\":[{\"filePath\":\"src/A.cs\",\"operation\":\"update\",\"replacement\":\"x\",\"reason\":\"edit\"}]}}")]
    [InlineData("{\"type\":\"getDiff\",\"reason\":\"inspect\"}")]
    public void DeserializeStructuredOutputResponse_RejectsMalformedPolymorphicEnvelope(string response)
    {
        AssertStructuredJsonRejected<DeveloperAction>(response);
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

    private static HashSet<string> CollectSchemaPropertyNames(JsonElement schema)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        Visit(schema);
        return names;

        void Visit(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                if (element.TryGetProperty("properties", out var properties) &&
                    properties.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in properties.EnumerateObject())
                        names.Add(property.Name);
                }

                foreach (var property in element.EnumerateObject())
                    Visit(property.Value);
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                    Visit(item);
            }
        }
    }

    private static List<JsonElement> CollectSchemaProperties(JsonElement schema, string propertyName)
    {
        var values = new List<JsonElement>();
        Visit(schema);
        return values;

        void Visit(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                if (element.TryGetProperty("properties", out var properties) &&
                    properties.ValueKind == JsonValueKind.Object &&
                    properties.TryGetProperty(propertyName, out var propertySchema))
                    values.Add(propertySchema.Clone());

                foreach (var property in element.EnumerateObject())
                    Visit(property.Value);
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                    Visit(item);
            }
        }
    }

    private static void AssertObjectSchemasAreClosedAndRequired(JsonElement schema)
    {
        Visit(schema);

        static void Visit(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                if (element.TryGetProperty("properties", out var properties) &&
                    properties.ValueKind == JsonValueKind.Object)
                {
                    Assert.True(
                        element.TryGetProperty("additionalProperties", out var additionalProperties),
                        $"Object schema is missing additionalProperties=false: {element.GetRawText()}");
                    Assert.Equal(JsonValueKind.False, additionalProperties.ValueKind);
                    Assert.True(
                        element.TryGetProperty("required", out var required) &&
                        required.ValueKind == JsonValueKind.Array,
                        $"Object schema is missing a required array: {element.GetRawText()}");
                    var requiredNames = required.EnumerateArray()
                        .Select(static item => item.GetString())
                        .ToHashSet(StringComparer.Ordinal);
                    foreach (var property in properties.EnumerateObject())
                        Assert.Contains(property.Name, requiredNames);
                }

                foreach (var property in element.EnumerateObject())
                    Visit(property.Value);
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                    Visit(item);
            }
        }
    }

    private static void AssertStrictJsonRejected<T>(string response)
    {
        var exception = Record.Exception(() => SemanticKernelJsonClient.DeserializeJsonResponse<T>(response));

        Assert.NotNull(exception);
        Assert.True(
            exception is JsonException or NotSupportedException,
            $"Expected strict JSON rejection, got {exception.GetType().FullName}: {exception.Message}");
    }


    private static void AssertStructuredJsonRejected<T>(string response)
    {
        var exception = Record.Exception(() =>
            SemanticKernelJsonClient.DeserializeStructuredOutputResponse<T>(response));

        Assert.NotNull(exception);
        Assert.True(
            exception is JsonException or NotSupportedException,
            $"Expected strict structured JSON rejection, got {exception.GetType().FullName}: {exception.Message}");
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
        private readonly List<double?> _temperatures = [];
        private readonly List<object?> _responseFormats = [];

        public IReadOnlyDictionary<string, object?> Attributes { get; } =
            new Dictionary<string, object?> { ["ModelId"] = "gpt-5.3-codex" };
        public int CallCount { get; private set; }
        public int?[] MaxTokenRequests => _maxTokenRequests.ToArray();
        public double?[] Temperatures => _temperatures.ToArray();
        public object?[] ResponseFormats => _responseFormats.ToArray();

        public Task<IReadOnlyList<ChatMessageContent>> GetChatMessageContentsAsync(
            ChatHistory chatHistory,
            PromptExecutionSettings? executionSettings = null,
            Kernel? kernel = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            var openAISettings = executionSettings as OpenAIPromptExecutionSettings;
            _maxTokenRequests.Add(openAISettings?.MaxTokens);
            _temperatures.Add(openAISettings?.Temperature);
            _responseFormats.Add(openAISettings?.ResponseFormat);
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

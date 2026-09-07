using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Api.Contracts;
using CodingAgent.Api.Idempotency;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace CodingAgent.IntegrationTests;

public sealed class ConversationsEndpointTests : IClassFixture<TestWebApplicationFactory>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly TestWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public ConversationsEndpointTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Messages_CanBeSharedAndReadIncrementallyAcrossSessions()
    {
        var conversationId = Guid.NewGuid();
        var post = await _client.PostAsJsonAsync($"/api/conversations/{conversationId}/messages", new PostConversationMessageRequest
        {
            RunId = Guid.NewGuid(),
            Role = "Architect",
            RecipientRole = "BackendDeveloper",
            Content = "Keep the public contract backward compatible."
        });

        Assert.Equal(HttpStatusCode.Created, post.StatusCode);
        var created = await post.Content.ReadFromJsonAsync<ConversationEntry>(JsonOptions);
        Assert.NotNull(created);
        Assert.Equal(1, created.Sequence);

        var messages = await _client.GetFromJsonAsync<List<ConversationEntry>>($"/api/conversations/{conversationId}/messages?after=0&limit=10", JsonOptions);
        var message = Assert.Single(messages!);
        Assert.Equal("Architect", message.Role);
        Assert.Equal("BackendDeveloper", message.RecipientRole);
        Assert.Equal("Keep the public contract backward compatible.", message.Content);
    }

    [Fact]
    public async Task IdempotencyKey_FirstWriteAndReplay_ReturnSameAuthoritativeEntry()
    {
        var conversationId = Guid.NewGuid();
        var body = new PostConversationMessageRequest
        {
            RunId = Guid.NewGuid(),
            Role = " Architect ",
            RecipientRole = " BackendDeveloper ",
            Content = " Keep the public contract backward compatible. "
        };

        using var first = await SendMessageAsync(_client, conversationId, body, "conversation-replay-key");
        using var replay = await SendMessageAsync(_client, conversationId, body, "conversation-replay-key");

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal("false", Assert.Single(first.Headers.GetValues("Idempotency-Replayed")));
        Assert.Equal("true", Assert.Single(replay.Headers.GetValues("Idempotency-Replayed")));
        var firstEntry = await first.Content.ReadFromJsonAsync<ConversationEntry>(JsonOptions);
        var replayEntry = await replay.Content.ReadFromJsonAsync<ConversationEntry>(JsonOptions);
        Assert.NotNull(firstEntry);
        Assert.NotNull(replayEntry);
        Assert.Equal(firstEntry.Id, replayEntry.Id);
        Assert.Equal(firstEntry.Sequence, replayEntry.Sequence);
        Assert.Equal(firstEntry.Timestamp, replayEntry.Timestamp);
        Assert.Equal("Architect", replayEntry.Role);
        Assert.Equal("BackendDeveloper", replayEntry.RecipientRole);
        Assert.Equal("Keep the public contract backward compatible.", replayEntry.Content);

        var stored = await _client.GetFromJsonAsync<List<ConversationEntry>>(
            $"/api/conversations/{conversationId}/messages?after=0&limit=10",
            JsonOptions);
        Assert.Single(stored!);
    }

    [Fact]
    public async Task IdempotencyKey_SameKeyWithDifferentMessageOrConversation_ReturnsConflict()
    {
        var firstConversationId = Guid.NewGuid();
        var secondConversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var body = new PostConversationMessageRequest
        {
            RunId = runId,
            Role = "Architect",
            Content = "original"
        };

        using var accepted = await SendMessageAsync(_client, firstConversationId, body, "conversation-conflict-key");
        using var contentConflict = await SendMessageAsync(_client, firstConversationId, new PostConversationMessageRequest
        {
            RunId = runId,
            Role = "Architect",
            Content = "drifted"
        }, "conversation-conflict-key");
        using var conversationConflict = await SendMessageAsync(
            _client,
            secondConversationId,
            body,
            "conversation-conflict-key");

        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, contentConflict.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conversationConflict.StatusCode);
        Assert.False(contentConflict.Headers.Contains("Idempotency-Replayed"));
        Assert.False(conversationConflict.Headers.Contains("Idempotency-Replayed"));
        var problem = await contentConflict.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.Equal("Idempotency-Key 已用于不同会话消息", problem?.Title);
    }

    [Theory]
    [InlineData(" key-with-leading-space")]
    [InlineData("key-with-trailing-space ")]
    [InlineData("key,second")]
    public async Task IdempotencyKey_NonCanonicalValue_ReturnsBadRequest(string key)
    {
        using var response = await SendMessageAsync(
            _client,
            Guid.NewGuid(),
            new PostConversationMessageRequest { Role = "Architect", Content = "message" },
            key);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("Idempotency-Replayed"));
    }

    [Fact]
    public void IdempotencyKey_ExplicitEmptyValue_IsRejectedByCanonicalParser()
    {
        var error = Assert.Throws<AgentApiInvalidIdempotencyKeyException>(() =>
            PrincipalScopedIdempotency.ReadSingleValue(new StringValues(string.Empty)));

        Assert.Contains("cannot be empty", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IdempotencyKey_MultipleOrOversizedValues_ReturnBadRequest()
    {
        var body = new PostConversationMessageRequest { Role = "Architect", Content = "message" };
        using var multiple = await SendMessageAsync(
            _client,
            Guid.NewGuid(),
            body,
            ["first", "second"]);
        using var oversized = await SendMessageAsync(
            _client,
            Guid.NewGuid(),
            body,
            new string('界', 86));

        Assert.Equal(HttpStatusCode.BadRequest, multiple.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);
    }

    [Fact]
    public async Task RequiredMutationIdempotency_RejectsMissingHeader()
    {
        using var requiredFactory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentApi:RequireIdempotencyKeyForMutations"] = "true"
                })));
        using var client = requiredFactory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            $"/api/conversations/{Guid.NewGuid()}/messages",
            new PostConversationMessageRequest { Role = "Architect", Content = "message" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("Idempotency-Replayed"));
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.Equal("无效的 Idempotency-Key", problem?.Title);
    }

    private static Task<HttpResponseMessage> SendMessageAsync(
        HttpClient client,
        Guid conversationId,
        PostConversationMessageRequest body,
        string idempotencyKey) =>
        SendMessageAsync(client, conversationId, body, [idempotencyKey]);

    private static async Task<HttpResponseMessage> SendMessageAsync(
        HttpClient client,
        Guid conversationId,
        PostConversationMessageRequest body,
        IReadOnlyList<string> idempotencyKeys)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/conversations/{conversationId}/messages")
        {
            Content = JsonContent.Create(body)
        };
        Assert.True(request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKeys));
        return await client.SendAsync(request);
    }
}

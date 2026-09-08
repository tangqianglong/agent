using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Contracts;
using CodingAgent.Api.Controllers;
using CodingAgent.Api.Conversations;
using CodingAgent.Api.Middleware;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerConversationQueueAdmissionTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private const string ApiKey = "synthetic-conversation-queue-key-round535-only";
    private const string Correlation = "53553553553545358535535535535535";
    private const string SecretContent = "synthetic-content-not-for-overload-response";

    [Fact]
    public void Defaults_AreFiniteAndCaptured()
    {
        var options = new AgentConversationOptions();
        Assert.Equal(64, options.MaxQueuedPayloadOperations);
        Assert.Equal(64, new ConversationPayloadAdmissionGate(10).MaxQueuedOperations);
        var limits = SqlConversationPayloadLimits.Capture(options);
        options.MaxQueuedPayloadOperations = 0;
        Assert.Equal(64, limits.MaxQueuedPayloadOperations);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(64)]
    [InlineData(1024)]
    public void OptionsAndGate_AcceptSupportedOperationCounts(int count)
    {
        var options = Options(count);
        options.ValidatePayloadLimits();
        Assert.Equal(count, SqlConversationPayloadLimits.Capture(options).MaxQueuedPayloadOperations);
        Assert.Equal(count, new ConversationPayloadAdmissionGate(10, count).MaxQueuedOperations);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1025)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void OptionsAndGate_RejectInvalidOperationCounts(int count)
    {
        var options = Options(count);
        var error = Assert.Throws<InvalidOperationException>(options.ValidatePayloadLimits);
        Assert.Contains("MaxQueuedPayloadOperations", error.Message, StringComparison.Ordinal);
        Assert.Contains("operations", error.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => SqlConversationPayloadLimits.Capture(options));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConversationPayloadAdmissionGate(10, count));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(1024)]
    public void Host_RegistersOneGateWithConfiguredQueuePolicy(int count)
    {
        using var parent = new TestWebApplicationFactory();
        using var factory = ConfigureHost(parent, count);
        using var client = factory.CreateClient();
        var gate = factory.Services.GetRequiredService<ConversationPayloadAdmissionGate>();
        Assert.Same(gate, factory.Services.GetRequiredService<ConversationPayloadAdmissionGate>());
        Assert.Equal(count, gate.MaxQueuedOperations);
        Assert.Equal(count, factory.Services.GetRequiredService<AgentConversationOptions>().MaxQueuedPayloadOperations);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1025)]
    public void Host_RejectsInvalidQueuePolicyAtStartup(int count)
    {
        using var parent = new TestWebApplicationFactory();
        using var factory = ConfigureHost(parent, count);
        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("AgentConversations payload byte limits are invalid", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(64, 0)]
    public void Store_RejectsMismatchedGateQueuePolicy(int optionCount, int gateCount)
    {
        var options = Options(optionCount);
        var gate = new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes, gateCount);
        Assert.Throws<InvalidOperationException>(() => Store(options, gate, _ =>
            throw new InvalidOperationException("Constructor must not open SQL.")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(64)]
    [InlineData(1024)]
    public async Task Queue_FullRejectsImmediatelyWithoutRetainingAnotherWaiter(int count)
    {
        var gate = new ConversationPayloadAdmissionGate(10, count);
        using var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var admitted = Enumerable.Range(0, count).Select(_ => Acquire(gate, 1, cleanup.Token)).ToArray();
        try
        {
            Assert.All(admitted, task => Assert.False(task.IsCompleted));
            Assert.Equal(count, gate.QueuedOperations);
            await AssertRejectedNow(() => Acquire(gate, 1, cleanup.Token), cleanup);
            Assert.Equal(count, gate.QueuedOperations);
        }
        finally
        {
            cleanup.Cancel();
            await Drain(admitted);
        }
        Assert.Equal(0, gate.QueuedOperations);
    }

    [Fact]
    public async Task ZeroQueue_StillAllowsImmediateCapacityAndExactlyOnceRelease()
    {
        var gate = new ConversationPayloadAdmissionGate(10, 0);
        var lease = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        try { await AssertRejectedNow(() => Acquire(gate, 1, cleanup.Token), cleanup); }
        finally { lease.Dispose(); lease.Dispose(); }
        using var recovered = await gate.AcquireAsync(10, CancellationToken.None);
        Assert.Equal(0, gate.QueuedOperations);
        await AssertRejectedNow(() => Acquire(gate, 1, cleanup.Token), cleanup);
    }

    [Fact]
    public async Task FullQueue_DoesNotPermitSmallRequestsToBypassFifo()
    {
        var gate = new ConversationPayloadAdmissionGate(10, 1);
        var held = await gate.AcquireAsync(6, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var first = Acquire(gate, 10, cleanup.Token);
        try
        {
            await AssertRejectedNow(() => Acquire(gate, 1, cleanup.Token), cleanup);
            Assert.False(first.IsCompleted);
            held.Dispose();
            using var lease = await first.WaitAsync(Deadline);
            Assert.Equal(0, gate.QueuedOperations);
        }
        finally { cleanup.Cancel(); held.Dispose(); await Drain([first]); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Cancellation_RemovesAnyPositionAndReclaimsOneQueueSlot(int canceledIndex)
    {
        var gate = new ConversationPayloadAdmissionGate(10, 3);
        var held = await gate.AcquireAsync(10, CancellationToken.None);
        var sources = Enumerable.Range(0, 4).Select(_ => new CancellationTokenSource()).ToArray();
        var tasks = sources.Take(3).Select(source => Acquire(gate, 10, source.Token)).ToList();
        try
        {
            sources[canceledIndex].Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tasks[canceledIndex]);
            Assert.Equal(sources[canceledIndex].Token, error.CancellationToken);
            Assert.Equal(2, gate.QueuedOperations);
            tasks.Add(Acquire(gate, 10, sources[3].Token));
            Assert.Equal(3, gate.QueuedOperations);
            held.Dispose();
            var ordered = tasks.Where((_, index) => index != canceledIndex).ToArray();
            for (var i = 0; i < ordered.Length; i++)
            {
                using var lease = await ordered[i].WaitAsync(Deadline);
                Assert.Equal(ordered.Length - i - 1, gate.QueuedOperations);
                Assert.All(ordered.Skip(i + 1), task => Assert.False(task.IsCompleted));
            }
        }
        finally
        {
            foreach (var source in sources) source.Cancel();
            held.Dispose();
            await Drain(tasks);
            foreach (var source in sources) source.Dispose();
        }
        using var recovered = await gate.AcquireAsync(10, CancellationToken.None);
    }

    [Fact]
    public async Task Dispatch_ReclaimsQueueSlotBeforeLeaseIsReleased()
    {
        var gate = new ConversationPayloadAdmissionGate(10, 1);
        var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var first = Acquire(gate, 10, cleanup.Token);
        Task<IDisposable>? second = null;
        try
        {
            held.Dispose();
            using var lease = await first.WaitAsync(Deadline);
            Assert.Equal(0, gate.QueuedOperations);
            second = Acquire(gate, 10, cleanup.Token);
            Assert.False(second.IsCompleted);
            Assert.Equal(1, gate.QueuedOperations);
            await AssertRejectedNow(() => Acquire(gate, 1, cleanup.Token), cleanup);
        }
        finally
        {
            cleanup.Cancel(); held.Dispose();
            await Drain(second is null ? [first] : [first, second]);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(64)]
    public async Task ConcurrentProducers_EnforceExactQueueBoundAndRecover(int count)
    {
        var gate = new ConversationPayloadAdmissionGate(100, count);
        var held = await gate.AcquireAsync(100, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var operations = new Task<IDisposable>?[128];
        var starts = Enumerable.Range(0, operations.Length).Select(index => Task.Run(() =>
        {
            operations[index] = Acquire(gate, 1, cleanup.Token);
        })).ToArray();
        try
        {
            await Task.WhenAll(starts).WaitAsync(Deadline);
            Assert.Equal(count, gate.QueuedOperations);
            Assert.Equal(count, operations.Count(task => !task!.IsCompleted));
            foreach (var task in operations.Where(task => task!.IsCompleted))
                await Assert.ThrowsAsync<ConversationPayloadAdmissionRejectedException>(() => task!);
        }
        finally
        {
            cleanup.Cancel();
            await Task.WhenAll(starts).WaitAsync(Deadline);
            await Drain(operations.OfType<Task<IDisposable>>());
            held.Dispose();
        }
        using var recovered = await gate.AcquireAsync(100, CancellationToken.None);
        Assert.Equal(0, gate.QueuedOperations);
    }

    [Fact]
    public async Task Cancellation_PrecedesQueueFullAndIndependentGateIsUnaffected()
    {
        var gate = new ConversationPayloadAdmissionGate(10, 0);
        using var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Acquire(gate, 1, canceled.Token));
        Assert.Equal(canceled.Token, error.CancellationToken);
        using var independent = await new ConversationPayloadAdmissionGate(10, 0).AcquireAsync(10, CancellationToken.None);
        Assert.Equal(0, gate.QueuedOperations);
    }

    [Theory]
    [InlineData("get", 0)]
    [InlineData("get", 1)]
    [InlineData("add", 0)]
    [InlineData("add", 1)]
    [InlineData("idempotent", 0)]
    [InlineData("idempotent", 1)]
    public async Task Store_RejectsBeforeSqlAndCapturesQueuePolicy(string operation, int count)
    {
        var options = Options(count);
        var gate = new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes, count);
        var opens = 0;
        var expected = new ConnectionSentinelException();
        var store = Store(options, gate, _ =>
        {
            Interlocked.Increment(ref opens);
            return Task.FromException<SqlConnection>(expected);
        });
        options.MaxQueuedPayloadOperations = 1024;
        var held = await gate.AcquireAsync(gate.CapacityBytes, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var queued = Enumerable.Range(0, count).Select(_ => Acquire(gate, 1, cleanup.Token)).ToArray();
        try
        {
            await AssertRejectedNow(() => Invoke(store, operation, cleanup.Token), cleanup);
            Assert.Equal(0, opens);
            Assert.Equal(count, gate.QueuedOperations);
        }
        finally { cleanup.Cancel(); await Drain(queued); held.Dispose(); }
        var error = await Assert.ThrowsAsync<ConnectionSentinelException>(() => Invoke(store, operation, CancellationToken.None));
        Assert.Same(expected, error);
        Assert.Equal(1, opens);
        using var recovered = await gate.AcquireAsync(gate.CapacityBytes, CancellationToken.None);
    }

    [Theory]
    [InlineData("GET", 0)]
    [InlineData("GET", 1)]
    [InlineData("POST", 0)]
    [InlineData("POST", 1)]
    public async Task Http_SaturationReturnsSanitized503WithoutOpeningSql(string method, int count)
    {
        var options = Options(count);
        var gate = new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes, count);
        var opens = 0;
        var store = Store(options, gate, _ =>
        {
            Interlocked.Increment(ref opens);
            return Task.FromException<SqlConnection>(new ConnectionSentinelException());
        });
        using var parent = new TestWebApplicationFactory();
        // Delegate to the real SQL memory, but do not expose IConversationStoreInitializer:
        // fixture startup must never attempt SQL schema initialization.
        using var factory = ConfigureHost(parent, count, new MemoryAdapter(store));
        using var client = factory.CreateClient();
        using var held = await gate.AcquireAsync(gate.CapacityBytes, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var queued = Enumerable.Range(0, count).Select(_ => Acquire(gate, 1, cleanup.Token)).ToArray();
        try
        {
            using var request = Request(method);
            using var timeout = new CancellationTokenSource(Deadline);
            using var response = await client.SendAsync(request, timeout.Token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter?.Delta);
            Assert.Equal(Correlation, Assert.Single(response.Headers.GetValues(CorrelationIdMiddleware.HeaderName)));
            Assert.False(response.Headers.Contains("Idempotency-Replayed"));
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            Assert.InRange(body.Length, 1, 1600);
            Assert.DoesNotContain(SecretContent, body, StringComparison.Ordinal);
            Assert.DoesNotContain(ApiKey, body, StringComparison.Ordinal);
            Assert.DoesNotContain("ConnectionSentinel", body, StringComparison.Ordinal);
            Assert.DoesNotContain("Server=", body, StringComparison.Ordinal);
            var problem = JsonSerializer.Deserialize<ProblemDetails>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.NotNull(problem);
            Assert.Equal(503, problem.Status);
            Assert.Equal("urn:coding-agent:problem:conversation-payload-capacity-exceeded", problem.Type);
            Assert.Equal("conversation_payload_capacity_exceeded", Assert.IsType<JsonElement>(problem.Extensions["code"]).GetString());
            Assert.Equal(Correlation, Assert.IsType<JsonElement>(problem.Extensions["correlationId"]).GetString());
            Assert.Contains("Idempotency-Key", problem.Detail, StringComparison.Ordinal);
            Assert.Equal(0, opens);
            Assert.Equal(count, gate.QueuedOperations);
        }
        finally { cleanup.Cancel(); await Drain(queued); }
    }

    [Theory]
    [InlineData("GET", "scope", 403)]
    [InlineData("POST", "scope", 403)]
    [InlineData("GET", "input", 400)]
    [InlineData("POST", "input", 400)]
    [InlineData("POST", "idempotency", 400)]
    [InlineData("GET", "authentication", 401)]
    [InlineData("POST", "authentication", 401)]
    public async Task Http_AdmissionDoesNotOverrideAuthOrValidation(string method, string failure, int status)
    {
        var memory = new FailureMemory(new ConversationPayloadAdmissionRejectedException());
        using var parent = new TestWebApplicationFactory();
        using var factory = ConfigureHost(parent, 0, memory, restrictedScopes: failure == "scope");
        using var client = factory.CreateClient();
        using var request = Request(method, failure);
        using var timeout = new CancellationTokenSource(Deadline);
        using var response = await client.SendAsync(request, timeout.Token);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Null(response.Headers.RetryAfter);
        Assert.Equal(0, memory.Calls);
    }

    [Theory]
    [InlineData("get", "sql")]
    [InlineData("post", "sql")]
    [InlineData("get", "cancellation")]
    [InlineData("post", "cancellation")]
    [InlineData("get", "invalid-operation")]
    [InlineData("post", "invalid-operation")]
    public async Task Controller_UnrelatedFailuresAreNotReclassified(string method, string kind)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Exception expected = kind switch
        {
            "sql" => new ConnectionSentinelException(),
            "cancellation" => new OperationCanceledException(cancellation.Token),
            _ => new InvalidOperationException("unrelated storage failure")
        };
        var memory = new FailureMemory(expected);
        var context = new DefaultHttpContext();
        var controller = new ConversationsController(memory)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        var observed = await Record.ExceptionAsync(async () =>
        {
            if (method == "get") await controller.GetMessages(Guid.NewGuid());
            else await controller.PostMessage(Guid.NewGuid(), new PostConversationMessageRequest
            { Role = "user", Content = SecretContent }, cancellation.Token);
        });
        Assert.Same(expected, observed);
        Assert.Equal(1, memory.Calls);
        Assert.False(context.Response.Headers.ContainsKey("Retry-After"));
    }

    private static AgentConversationOptions Options(int count) => new()
    {
        Provider = "SqlServer",
        MaxContentUtf8Bytes = 1024,
        MaxPayloadUtf8Bytes = 4096,
        MaxReadBatchPayloadUtf8Bytes = 4096,
        MaxInFlightPayloadMemoryBytes = 24576,
        MaxQueuedPayloadOperations = count
    };

    private static SqlServerConversationMemory Store(AgentConversationOptions options,
        ConversationPayloadAdmissionGate gate, Func<CancellationToken, Task<SqlConnection>> open) => new(
            "Server=synthetic-no-network;Database=synthetic-no-network;Integrated Security=true",
            options, gate, NullLogger<SqlServerConversationMemory>.Instance, open);

    private static ConversationEntry Entry() => new()
    {
        Id = Guid.NewGuid(),
        ConversationId = Guid.NewGuid(),
        RunId = Guid.NewGuid(),
        Role = "user",
        Content = SecretContent,
        Type = ConversationEntryType.AgentMessage
    };

    private static Task Invoke(SqlServerConversationMemory store, string operation, CancellationToken token) => operation switch
    {
        "get" => store.GetAsync(AgentResourceOwner.LocalDevelopment, Guid.NewGuid(), 0, 100, token),
        "add" => store.AddAsync(AgentResourceOwner.LocalDevelopment, Entry(), token),
        _ => store.AddIdempotentAsync(AgentResourceOwner.LocalDevelopment, Entry(),
            new ConversationMessageIdempotency(new string('a', 64), new string('b', 64)), token)
    };

    private static async Task<IDisposable> Acquire(ConversationPayloadAdmissionGate gate, long bytes, CancellationToken token) =>
        await gate.AcquireAsync(bytes, token);

    private static async Task AssertRejectedNow(Func<Task> operation, CancellationTokenSource cleanup)
    {
        Task? task = null;
        try
        {
            task = operation();
            Assert.True(task.IsCompleted, "Queue overflow must fail before retaining a pending operation.");
            var error = await Assert.ThrowsAsync<ConversationPayloadAdmissionRejectedException>(() => task);
            Assert.Equal("The conversation payload admission queue is full.", error.Message);
        }
        finally
        {
            if (task is { IsCompleted: false })
            {
                cleanup.Cancel();
                try { await task.WaitAsync(Deadline); }
                catch (OperationCanceledException) { }
            }
        }
    }

    private static async Task Drain(IEnumerable<Task<IDisposable>> tasks)
    {
        foreach (var task in tasks)
        {
            try { (await task.WaitAsync(Deadline)).Dispose(); }
            catch (OperationCanceledException) { }
            catch (ConversationPayloadAdmissionRejectedException) { }
        }
    }

    private static HttpRequestMessage Request(string method, string? failure = null)
    {
        var url = $"/api/conversations/{Guid.NewGuid():D}/messages";
        if (failure == "input" && method == "GET") url += "?limit=0";
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (failure != "authentication") request.Headers.Add("X-Agent-Api-Key", ApiKey);
        request.Headers.Add(CorrelationIdMiddleware.HeaderName, Correlation);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { role = "user", content = failure == "input" ? " " : SecretContent });
            if (failure != "idempotency") request.Headers.Add("Idempotency-Key", "synthetic-conversation-queue-535");
        }
        return request;
    }

    private static WebApplicationFactory<Program> ConfigureHost(TestWebApplicationFactory parent, int count,
        IConversationMemory? memory = null, bool restrictedScopes = false) => parent.WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["AgentConversations:MaxQueuedPayloadOperations"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["AgentApi:RequireApiKey"] = "true",
                ["AgentApi:RequireIdempotencyKeyForMutations"] = "true",
                ["AgentApi:Credentials:0:ApiKey"] = ApiKey,
                ["AgentApi:Credentials:0:CredentialIdSha256"] = new string('c', 64),
                ["AgentApi:Credentials:0:TenantIdSha256"] = new string('a', 64),
                ["AgentApi:Credentials:0:PrincipalIdSha256"] = new string('b', 64),
                ["AgentApi:Credentials:0:Scopes:0"] = restrictedScopes ? "JobsRead" : "ConversationsRead",
                ["AgentApi:Credentials:0:Scopes:1"] = restrictedScopes ? "JobsSubmit" : "ConversationsWrite",
                ["AgentApi:GlobalPermitLimit"] = "100"
            }));
        if (memory is not null) builder.ConfigureServices(services =>
        {
            services.RemoveAll<IConversationMemory>();
            services.AddSingleton(memory);
        });
    });

    private sealed class MemoryAdapter(SqlServerConversationMemory memory) : IConversationMemory
    {
        public Task<ConversationEntry> AddAsync(AgentResourceOwner owner, ConversationEntry entry, CancellationToken token) =>
            memory.AddAsync(owner, entry, token);
        public Task<ConversationWriteResult> AddIdempotentAsync(AgentResourceOwner owner, ConversationEntry entry,
            ConversationMessageIdempotency? idempotency, CancellationToken token) =>
            memory.AddIdempotentAsync(owner, entry, idempotency, token);
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, CancellationToken token) =>
            memory.GetAsync(owner, id, token);
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, long after, int limit, CancellationToken token) =>
            memory.GetAsync(owner, id, after, limit, token);
    }

    private sealed class FailureMemory(Exception failure) : IConversationMemory
    {
        public int Calls { get; private set; }
        private Task<T> Fail<T>() { Calls++; return Task.FromException<T>(failure); }
        public Task<ConversationEntry> AddAsync(AgentResourceOwner owner, ConversationEntry entry, CancellationToken token) => Fail<ConversationEntry>();
        public Task<ConversationWriteResult> AddIdempotentAsync(AgentResourceOwner owner, ConversationEntry entry,
            ConversationMessageIdempotency? idempotency, CancellationToken token) => Fail<ConversationWriteResult>();
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, CancellationToken token) => Fail<IReadOnlyList<ConversationEntry>>();
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, long after, int limit, CancellationToken token) => Fail<IReadOnlyList<ConversationEntry>>();
    }

    private sealed class ConnectionSentinelException : Exception;
}

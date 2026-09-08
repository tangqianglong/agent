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

public sealed class SqlServerConversationQueueDeadlineTests
{
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(3);
    private const string ApiKey = "synthetic-queue-deadline-key-536";
    private const string Correlation = "53653653653645368636536536536536";

    [Fact]
    public void DefaultsAndSnapshot_AreFiniteAndImmutable()
    {
        var options = new AgentConversationOptions();
        var limits = SqlConversationPayloadLimits.Capture(options);
        options.MaxPayloadQueueWaitMilliseconds = 1;
        Assert.Equal(30_000, limits.MaxPayloadQueueWaitMilliseconds);
        Assert.Equal(30_000, new ConversationPayloadAdmissionGate(10).MaxQueueWaitMilliseconds);
        Assert.Equal(30_000, new ConversationPayloadAdmissionGate(10, 1).MaxQueueWaitMilliseconds);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(30_000)]
    [InlineData(120_000)]
    public void SupportedDeadlines_AreCaptured(int milliseconds)
    {
        var clock = new QueueClock();
        var gate = Gate(clock, milliseconds);
        Assert.Equal(milliseconds, SqlConversationPayloadLimits.Capture(Options(milliseconds)).MaxPayloadQueueWaitMilliseconds);
        Assert.Equal(milliseconds, gate.MaxQueueWaitMilliseconds);
        Assert.Same(clock, gate.QueueTimeProvider);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(120_001)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void InvalidDeadlines_FailClosed(int milliseconds)
    {
        var options = Options(milliseconds);
        var error = Assert.Throws<InvalidOperationException>(options.ValidatePayloadLimits);
        Assert.Contains("MaxPayloadQueueWaitMilliseconds", error.Message, StringComparison.Ordinal);
        Assert.Contains("milliseconds", error.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => SqlConversationPayloadLimits.Capture(options));
        Assert.Throws<ArgumentOutOfRangeException>(() => Gate(new QueueClock(), milliseconds));
    }

    [Fact]
    public void NullClock_IsRejected() => Assert.Throws<ArgumentNullException>(() =>
        new ConversationPayloadAdmissionGate(10, 1, 100, null!));

    [Theory]
    [InlineData(1)]
    [InlineData(120_000)]
    public void Host_UsesConfiguredDeadlineAndInjectedClock(int milliseconds)
    {
        var clock = new QueueClock();
        using var parent = new TestWebApplicationFactory();
        using var host = Host(parent, clock, milliseconds);
        using var client = host.CreateClient();
        var gate = host.Services.GetRequiredService<ConversationPayloadAdmissionGate>();
        Assert.Equal(milliseconds, gate.MaxQueueWaitMilliseconds);
        Assert.Same(clock, gate.QueueTimeProvider);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(120_001)]
    public void Host_RejectsInvalidDeadlineAtStartup(int milliseconds)
    {
        using var parent = new TestWebApplicationFactory();
        using var host = Host(parent, new QueueClock(), milliseconds);
        var error = Assert.ThrowsAny<Exception>(() => host.CreateClient());
        Assert.Contains("AgentConversations payload byte limits are invalid", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(100, 101)]
    [InlineData(30_000, 1)]
    public void Store_RejectsDeadlinePolicyMismatch(int configured, int gateValue)
    {
        var options = Options(configured);
        var gate = new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes, 2, gateValue, new QueueClock());
        Assert.Throws<InvalidOperationException>(() => Store(options, gate, _ =>
            throw new InvalidOperationException("Constructor cannot open SQL.")));
    }

    [Fact]
    public async Task FastPathAndFullQueueRejection_DoNotCreateExtraTimers()
    {
        var clock = new QueueClock();
        var gate = Gate(clock, slots: 1);
        using var held = await gate.AcquireAsync(10, CancellationToken.None);
        Assert.Empty(clock.Timers);
        using var cleanup = new CancellationTokenSource();
        var pending = Acquire(gate, 10, cleanup.Token);
        try
        {
            Assert.Single(clock.Timers);
            await Assert.ThrowsAsync<ConversationPayloadAdmissionRejectedException>(() => Acquire(gate, 1, cleanup.Token));
            Assert.Single(clock.Timers);
        }
        finally { cleanup.Cancel(); await Drain(pending); }
        Assert.Equal(1, clock.Timers.Single().DisposeCalls);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(120_000)]
    public async Task MonotonicDeadline_ExpiresAtBoundaryWithoutReleasingExecutingBytes(int milliseconds)
    {
        var clock = new QueueClock();
        var gate = Gate(clock, milliseconds);
        using var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var pending = Acquire(gate, 10, cleanup.Token);
        try
        {
            clock.JumpUtc(TimeSpan.FromDays(900));
            clock.Advance(milliseconds - 1);
            Assert.Equal(1, gate.QueuedOperations);
            Assert.False(pending.IsCompleted);
            clock.JumpUtc(TimeSpan.FromDays(-1800));
            clock.Advance(1);
            Assert.Equal(0, gate.QueuedOperations);
            await Expired(pending);
            Assert.Equal(1, clock.Timers.Single().DisposeCalls);
            var blocked = Acquire(gate, 10, cleanup.Token);
            Assert.False(blocked.IsCompleted);
            cleanup.Cancel();
            await Drain(blocked);
        }
        finally { cleanup.Cancel(); await Drain(pending); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task DelayedCallbackAtAnyPosition_RemovesExpiredWaitersAndRetainsHeldBytes(int index)
    {
        var clock = new QueueClock();
        var gate = Gate(clock, slots: 3);
        using var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var pending = Enumerable.Range(0, 3).Select(_ => Acquire(gate, 10, cleanup.Token)).ToArray();
        try
        {
            Assert.Equal(3, clock.Timers.Count);
            clock.Advance(100, fire: false);
            clock.Timers[index].FireStale();
            Assert.Equal(0, gate.QueuedOperations);
            foreach (var task in pending) await Expired(task);
            Assert.All(clock.Timers, timer => Assert.Equal(1, timer.DisposeCalls));
        }
        finally { cleanup.Cancel(); await Drain(pending); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedTimerCannotGrantExpiredWaiterOnReleaseOrNewAdmission(bool newAdmission)
    {
        var clock = new QueueClock();
        var gate = Gate(clock, slots: 1);
        var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var expired = Acquire(gate, 10, cleanup.Token);
        Task<IDisposable>? next = null;
        try
        {
            clock.Advance(100, fire: false);
            if (newAdmission)
            {
                next = Acquire(gate, 10, cleanup.Token);
                Assert.Equal(1, gate.QueuedOperations);
                Assert.False(next.IsCompleted);
            }
            held.Dispose();
            Assert.Equal(0, gate.QueuedOperations);
            await Expired(expired);
            if (next is not null) (await next.WaitAsync(TestDeadline)).Dispose();
            using var recovered = await gate.AcquireAsync(10, CancellationToken.None);
        }
        finally { cleanup.Cancel(); held.Dispose(); await Drain(next is null ? [expired] : [expired, next]); }
    }

    [Fact]
    public async Task EarlyTimerCallback_RearmsRemainingMonotonicDeadline()
    {
        var clock = new QueueClock();
        var gate = Gate(clock);
        using var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var pending = Acquire(gate, 10, cleanup.Token);
        try
        {
            Assert.Single(clock.Timers);
            clock.Advance(25, fire: false);
            clock.Timers.Single().FireStale();
            Assert.Equal(1, gate.QueuedOperations);
            Assert.False(pending.IsCompleted);
            clock.Advance(74);
            Assert.False(pending.IsCompleted);
            clock.Advance(1);
            Assert.Equal(0, gate.QueuedOperations);
            await Expired(pending);
        }
        finally { cleanup.Cancel(); await Drain(pending); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GrantedLease_IgnoresStaleTimerAndLaterCancellation(bool cancel)
    {
        var clock = new QueueClock();
        var gate = Gate(clock);
        var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var pending = Acquire(gate, 10, cleanup.Token);
        IDisposable? granted = null;
        try
        {
            held.Dispose();
            granted = await pending.WaitAsync(TestDeadline);
            Assert.Single(clock.Timers);
            Assert.Equal(1, clock.Timers.Single().DisposeCalls);
            if (cancel) cleanup.Cancel();
            clock.Advance(1000);
            clock.Timers.Single().FireStale();
            using var secondCleanup = new CancellationTokenSource();
            var second = Acquire(gate, 10, secondCleanup.Token);
            try { Assert.False(second.IsCompleted); }
            finally { secondCleanup.Cancel(); await Drain(second); }
            granted.Dispose(); granted.Dispose();
            using var recovered = await gate.AcquireAsync(10, CancellationToken.None);
        }
        finally { cleanup.Cancel(); granted?.Dispose(); held.Dispose(); await Drain(pending); }
    }

    [Fact]
    public async Task CallerCancellation_PreservesTokenAndReclaimsTimerAndSlot()
    {
        var clock = new QueueClock();
        var gate = Gate(clock);
        using var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var pending = Acquire(gate, 10, cleanup.Token);
        cleanup.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestDeadline));
        Assert.Equal(cleanup.Token, error.CancellationToken);
        Assert.Equal(0, gate.QueuedOperations);
        Assert.Single(clock.Timers);
        Assert.Equal(1, clock.Timers.Single().DisposeCalls);
        clock.Advance(1000);
        clock.Timers.Single().FireStale();
        Assert.Equal(0, gate.QueuedOperations);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("change")]
    public async Task TimerInitializationFailure_RollsBackWaiterWithoutMaskingPrimary(string phase)
    {
        var clock = new QueueClock { FailCreate = phase == "create", FailChange = phase == "change" };
        var gate = Gate(clock, slots: 1);
        var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        Task<IDisposable>? operation = null;
        try
        {
            operation = Acquire(gate, 10, cleanup.Token);
            Assert.Equal(0, gate.QueuedOperations);
            Assert.Same(clock.Failure, await Record.ExceptionAsync(() => operation.WaitAsync(TestDeadline)));
            cleanup.Cancel();
            Assert.All(clock.Timers, timer => Assert.Equal(1, timer.DisposeCalls));
            held.Dispose();
            using var recovered = await gate.AcquireAsync(10, CancellationToken.None);
        }
        finally { cleanup.Cancel(); held.Dispose(); if (operation is not null) await DrainFault(operation); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimerRearmFailure_IsObservedByWaiterAndReclaimsSlot(bool returnsFalse)
    {
        var clock = new QueueClock();
        var gate = Gate(clock, slots: 1);
        var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var pending = Acquire(gate, 10, cleanup.Token);
        try
        {
            Assert.Single(clock.Timers);
            clock.FailChange = !returnsFalse;
            clock.ReturnFalseChange = returnsFalse;
            clock.Advance(25, fire: false);
            Assert.Null(Record.Exception(() => clock.Timers.Single().FireStale()));
            Assert.Equal(0, gate.QueuedOperations);
            var error = await Record.ExceptionAsync(() => pending.WaitAsync(TestDeadline));
            if (returnsFalse) Assert.IsType<InvalidOperationException>(error);
            else Assert.Same(clock.Failure, error);
            Assert.IsNotType<ConversationPayloadAdmissionTimeoutException>(error);
            Assert.Equal(1, clock.Timers.Single().DisposeCalls);
            held.Dispose();
            using var recovered = await gate.AcquireAsync(10, CancellationToken.None);
        }
        finally { cleanup.Cancel(); held.Dispose(); await DrainFault(pending); }
    }

    [Fact]
    public async Task TimerRefusesInitialArm_FailsClosedWithoutRetainingWaiter()
    {
        var clock = new QueueClock { ReturnFalseChange = true };
        var gate = Gate(clock, slots: 1);
        using var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var pending = Acquire(gate, 10, cleanup.Token);
        try
        {
            Assert.Equal(0, gate.QueuedOperations);
            await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(TestDeadline));
            Assert.Single(clock.Timers);
            Assert.Equal(1, clock.Timers.Single().DisposeCalls);
        }
        finally { cleanup.Cancel(); await DrainFault(pending); }
    }

    [Fact]
    public async Task TimerDisposalFailure_CannotHideGrantedLeaseOrPreventCallerCancellationCleanup()
    {
        var clock = new QueueClock { FailDispose = true };
        var gate = Gate(clock);
        var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var pending = Acquire(gate, 10, cleanup.Token);
        try
        {
            held.Dispose();
            using var lease = await pending.WaitAsync(TestDeadline);
            Assert.Single(clock.Timers);
            Assert.Equal(1, clock.Timers.Single().DisposeCalls);
            clock.Advance(1000);
            clock.Timers.Single().FireStale();
            Assert.Equal(0, gate.QueuedOperations);
        }
        finally { cleanup.Cancel(); held.Dispose(); await Drain(pending); }
        using var recovered = await gate.AcquireAsync(10, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentTimeoutWithReleaseOrCancellation_HasOneTerminalOwner(bool cancel)
    {
        for (var i = 0; i < 32; i++)
        {
            var clock = new QueueClock();
            var gate = Gate(clock);
            var held = await gate.AcquireAsync(10, CancellationToken.None);
            using var cleanup = new CancellationTokenSource();
            var pending = Acquire(gate, 10, cleanup.Token);
            try
            {
                await Task.WhenAll(Task.Run(() => clock.Advance(100)), Task.Run(() =>
                { if (cancel) cleanup.Cancel(); else held.Dispose(); })).WaitAsync(TestDeadline);
                try { (await pending.WaitAsync(TestDeadline)).Dispose(); Assert.False(cancel); }
                catch (ConversationPayloadAdmissionTimeoutException) { }
                catch (OperationCanceledException error) { Assert.True(cancel); Assert.Equal(cleanup.Token, error.CancellationToken); }
                Assert.Equal(0, gate.QueuedOperations);
                Assert.Single(clock.Timers);
                Assert.Equal(1, clock.Timers.Single().DisposeCalls);
            }
            finally { cleanup.Cancel(); held.Dispose(); await Drain(pending); }
            using var recovered = await gate.AcquireAsync(10, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ActualSystemTimer_ExpiresWithoutCallerCancellation()
    {
        var gate = new ConversationPayloadAdmissionGate(10, 1, 20, TimeProvider.System);
        using var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var pending = Acquire(gate, 10, cleanup.Token);
        try { await Expired(pending); Assert.False(cleanup.IsCancellationRequested); Assert.Equal(0, gate.QueuedOperations); }
        finally { cleanup.Cancel(); await Drain(pending); }
    }

    [Theory]
    [InlineData("get")]
    [InlineData("add")]
    [InlineData("idempotent")]
    public async Task Store_TimeoutBeforeSqlAndImmutableDeadlineCapture(string operation)
    {
        var clock = new QueueClock();
        var options = Options(100);
        var gate = new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes, 2, 100, clock);
        var opens = 0;
        var sentinel = new InvalidOperationException("synthetic SQL open sentinel");
        var store = Store(options, gate, _ => { opens++; return Task.FromException<SqlConnection>(sentinel); });
        options.MaxPayloadQueueWaitMilliseconds = 120_000;
        var held = await gate.AcquireAsync(gate.CapacityBytes, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        Task Invoke(CancellationToken token) => operation switch
        {
            "get" => store.GetAsync(AgentResourceOwner.LocalDevelopment, Guid.NewGuid(), 0, 100, token),
            "add" => store.AddAsync(AgentResourceOwner.LocalDevelopment, Entry(), token),
            _ => store.AddIdempotentAsync(AgentResourceOwner.LocalDevelopment, Entry(),
                new ConversationMessageIdempotency(new string('a', 64), new string('b', 64)), token)
        };
        var pending = Invoke(cleanup.Token);
        try
        {
            Assert.Equal(1, gate.QueuedOperations);
            clock.Advance(100);
            Assert.Equal(0, gate.QueuedOperations);
            await Expired(pending);
            Assert.Equal(0, opens);
            held.Dispose();
            Assert.Same(sentinel, await Record.ExceptionAsync(() => Invoke(CancellationToken.None)));
            Assert.Equal(1, opens);
            using var recovered = await gate.AcquireAsync(gate.CapacityBytes, CancellationToken.None);
        }
        finally { cleanup.Cancel(); held.Dispose(); await DrainFault(pending); }
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task Http_QueueDeadlineReturnsSanitized503WithoutSql(string method)
    {
        var clock = new QueueClock();
        var options = Options(100);
        var gate = new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes, 2, 100, clock);
        var opens = 0;
        var store = Store(options, gate, _ => { opens++; throw new InvalidOperationException("Must never open SQL."); });
        using var parent = new TestWebApplicationFactory();
        using var host = Host(parent, clock, 100, new MemoryAdapter(store));
        using var client = host.CreateClient();
        using var held = await gate.AcquireAsync(gate.CapacityBytes, CancellationToken.None);
        using var cleanup = new CancellationTokenSource(TestDeadline);
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/api/conversations/{Guid.NewGuid():D}/messages");
        request.Headers.Add("X-Agent-Api-Key", ApiKey);
        request.Headers.Add(CorrelationIdMiddleware.HeaderName, Correlation);
        if (method == "POST")
        {
            request.Headers.Add("Idempotency-Key", "synthetic-deadline-536");
            request.Content = JsonContent.Create(new { role = "user", content = "synthetic-private-message-536" });
        }
        var pending = client.SendAsync(request, cleanup.Token);
        try
        {
            while (gate.QueuedOperations != 1 && !pending.IsCompleted)
                await Task.Delay(1, cleanup.Token);
            Assert.Equal(1, gate.QueuedOperations);
            clock.Advance(100);
            Assert.Equal(0, gate.QueuedOperations);
            using var response = await pending.WaitAsync(TestDeadline);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter?.Delta);
            Assert.Equal(Correlation, Assert.Single(response.Headers.GetValues(CorrelationIdMiddleware.HeaderName)));
            Assert.False(response.Headers.Contains("Idempotency-Replayed"));
            var body = await response.Content.ReadAsStringAsync(cleanup.Token);
            Assert.InRange(body.Length, 1, 1600);
            Assert.DoesNotContain(ApiKey, body, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-private-message", body, StringComparison.Ordinal);
            Assert.DoesNotContain("Server=", body, StringComparison.Ordinal);
            var problem = JsonSerializer.Deserialize<ProblemDetails>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.NotNull(problem);
            Assert.Equal(503, problem.Status);
            Assert.Equal("urn:coding-agent:problem:conversation-payload-admission-timeout", problem.Type);
            Assert.Equal("conversation_payload_admission_timeout", Assert.IsType<JsonElement>(problem.Extensions["code"]).GetString());
            Assert.Equal(Correlation, Assert.IsType<JsonElement>(problem.Extensions["correlationId"]).GetString());
            Assert.Contains("Idempotency-Key", problem.Detail, StringComparison.Ordinal);
            Assert.Equal(0, opens);
        }
        finally { cleanup.Cancel(); try { (await pending).Dispose(); } catch (OperationCanceledException) { } }
    }

    [Theory]
    [InlineData("get")]
    [InlineData("post")]
    public async Task Controller_PlainTimeoutIsNotReclassified(string method)
    {
        var expected = new TimeoutException("unrelated persistence timeout");
        var controller = new ConversationsController(new FailureMemory(expected))
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var observed = await Record.ExceptionAsync(async () =>
        {
            if (method == "get") await controller.GetMessages(Guid.NewGuid());
            else await controller.PostMessage(Guid.NewGuid(), new PostConversationMessageRequest { Role = "user", Content = "message" }, CancellationToken.None);
        });
        Assert.Same(expected, observed);
        Assert.False(controller.Response.Headers.ContainsKey("Retry-After"));
    }

    private static ConversationPayloadAdmissionGate Gate(QueueClock clock, int milliseconds = 100, int slots = 2) =>
        new(10, slots, milliseconds, clock);
    private static AgentConversationOptions Options(int milliseconds) => new()
    {
        Provider = "SqlServer",
        MaxContentUtf8Bytes = 1024,
        MaxPayloadUtf8Bytes = 4096,
        MaxReadBatchPayloadUtf8Bytes = 4096,
        MaxInFlightPayloadMemoryBytes = 24576,
        MaxQueuedPayloadOperations = 2,
        MaxPayloadQueueWaitMilliseconds = milliseconds
    };
    private static SqlServerConversationMemory Store(AgentConversationOptions options, ConversationPayloadAdmissionGate gate,
        Func<CancellationToken, Task<SqlConnection>> open) => new(
        "Server=synthetic-no-network;Database=synthetic;Integrated Security=true", options, gate,
        NullLogger<SqlServerConversationMemory>.Instance, open);
    private static ConversationEntry Entry() => new()
    {
        Id = Guid.NewGuid(),
        ConversationId = Guid.NewGuid(),
        RunId = Guid.NewGuid(),
        Role = "user",
        Content = "synthetic message",
        Type = ConversationEntryType.AgentMessage
    };
    private static async Task<IDisposable> Acquire(ConversationPayloadAdmissionGate gate, long weight, CancellationToken token) =>
        await gate.AcquireAsync(weight, token);
    private static async Task Expired(Task task)
    {
        var error = await Assert.ThrowsAsync<ConversationPayloadAdmissionTimeoutException>(() => task.WaitAsync(TestDeadline));
        Assert.Equal("The conversation payload admission wait expired.", error.Message);
        Assert.Null(error.InnerException); Assert.Empty(error.Data);
    }
    private static async Task Drain(params Task<IDisposable>[] tasks)
    {
        foreach (var task in tasks)
        {
            try { (await task.WaitAsync(TestDeadline)).Dispose(); }
            catch (OperationCanceledException) { }
            catch (ConversationPayloadAdmissionTimeoutException) { }
        }
    }
    private static async Task DrainFault(Task task)
    {
        try { await task.WaitAsync(TestDeadline); }
        catch (OperationCanceledException) { }
        catch (ConversationPayloadAdmissionTimeoutException) { }
        catch (InvalidOperationException) { }
    }
    private static WebApplicationFactory<Program> Host(TestWebApplicationFactory parent, QueueClock clock, int milliseconds,
        IConversationMemory? memory = null) => parent.WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AgentConversations:MaxPayloadQueueWaitMilliseconds"] = milliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["AgentApi:RequireApiKey"] = "true",
            ["AgentApi:RequireIdempotencyKeyForMutations"] = "true",
            ["AgentApi:Credentials:0:ApiKey"] = ApiKey,
            ["AgentApi:Credentials:0:CredentialIdSha256"] = new string('c', 64),
            ["AgentApi:Credentials:0:TenantIdSha256"] = new string('a', 64),
            ["AgentApi:Credentials:0:PrincipalIdSha256"] = new string('b', 64),
            ["AgentApi:Credentials:0:Scopes:0"] = "ConversationsRead",
            ["AgentApi:Credentials:0:Scopes:1"] = "ConversationsWrite",
            ["AgentApi:GlobalPermitLimit"] = "100"
        }));
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>(); services.AddSingleton<TimeProvider>(clock);
            if (memory is not null) { services.RemoveAll<IConversationMemory>(); services.AddSingleton(memory); }
        });
    });
    private sealed class MemoryAdapter(SqlServerConversationMemory memory) : IConversationMemory
    {
        public Task<ConversationEntry> AddAsync(AgentResourceOwner owner, ConversationEntry entry, CancellationToken token) => memory.AddAsync(owner, entry, token);
        public Task<ConversationWriteResult> AddIdempotentAsync(AgentResourceOwner owner, ConversationEntry entry, ConversationMessageIdempotency? key, CancellationToken token) => memory.AddIdempotentAsync(owner, entry, key, token);
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, CancellationToken token) => memory.GetAsync(owner, id, token);
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, long after, int limit, CancellationToken token) => memory.GetAsync(owner, id, after, limit, token);
    }
    private sealed class FailureMemory(Exception failure) : IConversationMemory
    {
        public Task<ConversationEntry> AddAsync(AgentResourceOwner owner, ConversationEntry entry, CancellationToken token) => Task.FromException<ConversationEntry>(failure);
        public Task<ConversationWriteResult> AddIdempotentAsync(AgentResourceOwner owner, ConversationEntry entry, ConversationMessageIdempotency? key, CancellationToken token) => Task.FromException<ConversationWriteResult>(failure);
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, CancellationToken token) => Task.FromException<IReadOnlyList<ConversationEntry>>(failure);
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, long after, int limit, CancellationToken token) => Task.FromException<IReadOnlyList<ConversationEntry>>(failure);
    }
    private sealed class QueueClock : TimeProvider
    {
        internal readonly object Sync = new();
        private readonly List<QueueTimer> _timers = [];
        private long _timestamp;
        private DateTimeOffset _utc = DateTimeOffset.UnixEpoch;
        public bool FailCreate { get; init; }
        public bool FailChange { get; set; }
        public bool ReturnFalseChange { get; set; }
        public bool FailDispose { get; init; }
        public Exception Failure { get; } = new InvalidOperationException("synthetic timer provider failure");
        public IReadOnlyList<QueueTimer> Timers { get { lock (Sync) return _timers.ToArray(); } }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (Sync) return _timestamp; }
        public override DateTimeOffset GetUtcNow() { lock (Sync) return _utc; }
        public void JumpUtc(TimeSpan delta) { lock (Sync) _utc += delta; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (FailCreate) throw Failure;
            var timer = new QueueTimer(this, callback, state);
            lock (Sync) _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }
        public void Advance(int milliseconds, bool fire = true)
        {
            QueueTimer[] timers;
            lock (Sync) { _timestamp += TimeSpan.FromMilliseconds(milliseconds).Ticks; timers = _timers.ToArray(); }
            if (fire) foreach (var timer in timers) timer.FireIfDue();
        }
        public sealed class QueueTimer(QueueClock clock, TimerCallback callback, object? state) : ITimer
        {
            private long? _due;
            private bool _disposed;
            public int DisposeCalls { get; private set; }
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.Sync)
                {
                    if (clock.FailChange && dueTime != Timeout.InfiniteTimeSpan) throw clock.Failure;
                    if (_disposed || (clock.ReturnFalseChange && dueTime != Timeout.InfiniteTimeSpan)) return false;
                    Assert.Equal(Timeout.InfiniteTimeSpan, period);
                    _due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._timestamp + dueTime.Ticks;
                    return true;
                }
            }
            public void FireIfDue()
            {
                lock (clock.Sync)
                {
                    if (_disposed || _due is null || _due > clock._timestamp) return;
                    _due = null;
                }
                callback(state);
            }
            public void FireStale() { lock (clock.Sync) _due = null; callback(state); }
            public void Dispose()
            {
                lock (clock.Sync) { DisposeCalls++; _disposed = true; _due = null; }
                if (clock.FailDispose) throw clock.Failure;
            }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}

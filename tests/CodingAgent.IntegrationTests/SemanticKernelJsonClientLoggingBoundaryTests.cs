using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;

namespace CodingAgent.IntegrationTests;

public sealed class SemanticKernelJsonClientLoggingBoundaryTests
{
    private const string Model = "gpt-5.5";
    private const string Valid = "{\"value\":\"ok\"}";
    private const string Key = "synthetic-json-logging-key";
    private static readonly LlmOperationContext Operation = new(
        "logging/completion", "llm/complete", "logging/prompt", "v1", "logging-reply", 1,
        LlmJsonParserContracts.StrictSingleObjectV1, "logging-validator/v1");

    [Theory]
    [InlineData("io")]
    [InlineData("json")]
    [InlineData("schema")]
    [InlineData("foreign-cancellation")]
    public async Task LegacySuccess_DiagnosticShapeCannotRedispatchOrChangeRoute(string shape)
    {
        var information = 0;
        using var fixture = new Fixture(new CallbackLogger(entry =>
        {
            if (entry.Level == LogLevel.Information && ++information == 1) throw DiagnosticFailure(shape);
        }), new Step(), new Step(), new Step());
        Assert.Equal("ok", (await fixture.Complete()).Value);
        Assert.Equal(1, information);
        fixture.AssertSingleDispatch();
        Assert.Equal(1, fixture.Provider.RouteCalls);
        Assert.Empty(Assert.Single(fixture.Provider.Exclusions));
        Assert.Equal(new[] { true }, fixture.Chat.StructuredOutput);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualLoggerFactoryAndOpenAIAdapter_SinkFailureCannotRepeatHttpDispatch(bool durable)
    {
        var entries = new ConcurrentQueue<Entry>();
        using var logs = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace)
            .AddProvider(new CallbackProvider(_ => throw new IOException("synthetic sink failure")))
            .AddProvider(new CallbackProvider(entries.Enqueue)));
        var options = Options();
        var handlers = new ConcurrentQueue<CompletionHandler>();
        var factory = new AgentKernelFactory(options, NullLogger<OpenAICompatibilityHandler>.Instance, () =>
        {
            var handler = new CompletionHandler();
            handlers.Enqueue(handler);
            return handler;
        });
        using var provider = new AgentChatCompletionProvider(new Catalog(), options, factory,
            NullLogger<AgentChatCompletionProvider>.Instance);
        using var fixture = new Fixture(logs.CreateLogger<SemanticKernelJsonClient>(), provider, options);
        Assert.Equal("ok", (await fixture.Complete(durable)).Value);
        if (durable)
        {
            Assert.Equal("ok", (await fixture.Complete(true)).Value);
            Assert.Equal(1, fixture.Store.RawWrites);
            Assert.Equal(1, fixture.Store.Verifications);
            Assert.Equal(LlmOperationStatus.Verified, fixture.Store.Snapshot!.Status);
            Assert.Equal(LlmTokenAccountingState.Settled, fixture.Store.Snapshot.LatestDispatch!.TokenAccountingState);
        }
        Assert.Equal(1, Assert.Single(handlers).Calls);
        Assert.Equal(1, fixture.Budget.GetCurrent()!.ConsumedLlmCalls);
        Assert.Contains(entries, entry => entry.Level == LogLevel.Information);
        Assert.All(entries, entry => Assert.DoesNotContain(Key, entry.Message, StringComparison.Ordinal));
        provider.Dispose();
        Assert.Equal(1, Assert.Single(handlers).Disposals);
        // Real adapters, but an in-memory HTTP handler and narrow journal fake: not live acceptance.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegitimateLegacyRetry_WarningFailureCannotAbortOrAlterPolicy(bool schema)
    {
        using var fixture = new Fixture(AlwaysFailing(), schema ? new Step(Failure: SchemaFailure()) : new Step("not json"), new Step());
        Assert.Equal("ok", (await fixture.Complete()).Value);
        Assert.Equal(2, fixture.Chat.Calls);
        Assert.Equal(2, fixture.Budget.GetCurrent()!.ConsumedLlmCalls);
        Assert.Equal(new[] { true, !schema }, fixture.Chat.StructuredOutput);
        Assert.Empty(fixture.Provider.Exclusions[0]);
        Assert.Equal(schema ? Array.Empty<string>() : new[] { Model }, fixture.Provider.Exclusions[1]);
    }

    [Theory]
    [InlineData("io")]
    [InlineData("http503")]
    [InlineData("provider-cancellation")]
    [InlineData("request-limit")]
    [InlineData("request-admission")]
    [InlineData("response-limit")]
    [InlineData("response-admission")]
    public async Task LegacyNativeFailure_RemainsAuthoritativeWithoutResend(string kind)
    {
        var original = NativeFailure(kind);
        using var fixture = new Fixture(AlwaysFailing(), new Step(Failure: original));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Complete());
        Assert.Same(original, error.InnerException);
        fixture.AssertSingleDispatch();
    }

    [Fact]
    public async Task ExhaustedBudget_RemainsFailClosedWithFailingLogger()
    {
        using var fixture = new Fixture(AlwaysFailing(), new Step());
        using var budget = fixture.Budget.BeginRun(Guid.NewGuid(), 1);
        fixture.Budget.ConsumeLlmCall();
        await Assert.ThrowsAsync<AgentBudgetExceededException>(() => fixture.Complete());
        Assert.Equal(0, fixture.Chat.Calls);
        Assert.Equal(1, fixture.Budget.GetCurrent()!.ConsumedLlmCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyCompletionLog_RealCallerCancellationKeepsOriginalToken(bool foreignException)
    {
        using var caller = new CancellationTokenSource();
        using var fixture = new Fixture(new CallbackLogger(entry =>
        {
            if (entry.Level != LogLevel.Information) return;
            caller.Cancel();
            if (foreignException) throw DiagnosticFailure("foreign-cancellation");
        }), new Step());
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Complete(token: caller.Token));
        Assert.Equal(caller.Token, error.CancellationToken);
        fixture.AssertSingleDispatch();
    }

    [Theory]
    [InlineData("json_validation_rejected")]
    [InlineData("raw_response_too_large")]
    [InlineData("canonical_response_too_large")]
    public async Task DurableRejection_WarningFailureCannotLosePersistedReason(string code)
    {
        var raw = code switch
        {
            "json_validation_rejected" => "{\"value\":\"ok\",\"unknown\":1}",
            "raw_response_too_large" => "{\"value\":\"" + new string('x', 2000) + "\"}",
            _ => "{\"value\":\"" + new string('<', DurableLlmPayloadLimits.MaximumParsedResponseCharacters / 5) + "\"}"
        };
        var options = Options();
        options.JsonRetryCount = 0;
        options.MaxResponseCharacters = code == "raw_response_too_large" ? 1024 : DurableLlmPayloadLimits.MaximumRawResponseCharacters;
        var recoveredOversize = code == "raw_response_too_large";
        using var checkpointCancellation = new CancellationTokenSource();
        using var fixture = new Fixture(new CallbackLogger(entry =>
        {
            if (recoveredOversize && entry.Message.StartsWith("Durable agent model response checkpointed:", StringComparison.Ordinal))
                checkpointCancellation.Cancel();
            if (entry.Level == LogLevel.Warning) throw new IOException("rejection sink failure");
        }), options, new Step(recoveredOversize ? Valid : raw));
        if (recoveredOversize)
        {
            // Fresh oversized provider output takes a different definitive-failure path.
            // Exercise this consumer boundary with a recovered, internally hash-consistent
            // store payload above the local cap but below the durable storage cap.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Complete(true, checkpointCancellation.Token));
            fixture.Store.ReplaceRawForRecovery(raw);
        }
        await Assert.ThrowsAsync<DurableOperationException>(() => fixture.Complete(true));
        var dispatch = fixture.Store.Snapshot!.LatestDispatch!;
        Assert.Equal(LlmDispatchStatus.Rejected, dispatch.Status);
        Assert.Equal(code, dispatch.ErrorCode);
        Assert.Equal(raw, dispatch.RawResponse);
        Assert.Equal(Hash(raw), dispatch.RawResponseHash);
        Assert.Equal(LlmTokenAccountingState.Settled, dispatch.TokenAccountingState);
        Assert.Equal(1, fixture.Store.RawWrites);
        Assert.Equal(1, fixture.Store.Rejections);
        Assert.Equal(0, fixture.Store.Verifications);
        fixture.AssertSingleDispatch();
    }

    [Fact]
    public async Task DurableSchemaFallback_LogsCannotAbortSafeRetryOrReplay()
    {
        using var fixture = new Fixture(AlwaysFailing(), new Step(Failure: SchemaFailure()), new Step());
        Assert.Equal("ok", (await fixture.Complete(true)).Value);
        Assert.Equal("ok", (await fixture.Complete(true)).Value);
        Assert.Equal(2, fixture.Chat.Calls);
        Assert.Equal(2, fixture.Budget.GetCurrent()!.ConsumedLlmCalls);
        Assert.Equal(new[] { true, false }, fixture.Chat.StructuredOutput);
        var dispatches = fixture.Store.Snapshot!.Dispatches;
        Assert.Equal(2, dispatches.Count);
        Assert.Equal(LlmDispatchStatus.DefinitiveFailure, dispatches[0].Status);
        Assert.Equal("structured_output_unsupported", dispatches[0].ErrorCode);
        Assert.Equal(LlmTokenAccountingState.Released, dispatches[0].TokenAccountingState);
        Assert.Equal(LlmDispatchStatus.Accepted, dispatches[1].Status);
        Assert.Equal(LlmTokenAccountingState.Settled, dispatches[1].TokenAccountingState);
        Assert.Equal(1, fixture.Store.RawWrites);
        Assert.Equal(1, fixture.Store.Verifications);
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("verify")]
    [InlineData("reject")]
    public async Task JournalFailure_IsNotSwallowedAsDiagnosticFailure(string stage)
    {
        Exception original = stage == "verify" ? new DurableOperationIntegrityException("journal verification conflict")
            : new IOException("journal write failure");
        using var fixture = new Fixture(AlwaysFailing(), new Step(stage == "reject" ? "not json" : Valid));
        fixture.Store.FailureStage = stage;
        fixture.Store.Failure = original;
        var error = await Record.ExceptionAsync(() => fixture.Complete(true));
        if (stage == "raw")
            Assert.Same(original, Assert.IsType<DurableOperationUnknownDispatchException>(error).InnerException);
        else
            Assert.Same(original, error);
        Assert.NotEqual(LlmOperationStatus.Verified, fixture.Store.Snapshot!.Status);
        fixture.AssertSingleDispatch();
    }

    [Fact]
    public async Task VerifiedHashConflict_RemainsFailClosedBeforeCacheLog()
    {
        var fail = false;
        var cacheEvents = 0;
        using var fixture = new Fixture(new CallbackLogger(entry =>
        {
            if (!fail) return;
            if (entry.Message.StartsWith("Durable LLM cache hit:", StringComparison.Ordinal)) cacheEvents++;
            throw new IOException("sink failure");
        }), new Step());
        Assert.Equal("ok", (await fixture.Complete(true)).Value);
        fixture.Store.CorruptParsedHash();
        fail = true;
        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => fixture.Complete(true));
        Assert.Equal(0, cacheEvents);
        Assert.Equal(1, fixture.Store.Verifications);
        fixture.AssertSingleDispatch();
    }

    [Fact]
    public async Task UnknownProviderOutcome_RemainsQuarantinedWithoutResend()
    {
        using var fixture = new Fixture(AlwaysFailing(), new Step(Failure: new IOException("provider outcome unknown")));
        await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => fixture.Complete(true));
        await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => fixture.Complete(true));
        Assert.Equal(LlmOperationStatus.ManualRecovery, fixture.Store.Snapshot!.Status);
        Assert.Equal(LlmDispatchStatus.Indeterminate, fixture.Store.Snapshot.LatestDispatch!.Status);
        Assert.Equal(LlmTokenAccountingState.Held, fixture.Store.Snapshot.LatestDispatch.TokenAccountingState);
        Assert.Equal(0, fixture.Store.RawWrites);
        fixture.AssertSingleDispatch();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DurableDiagnosticCancellation_PreservesTokenAndResumesWithoutRedispatch(bool cache, bool foreignException)
    {
        using var caller = new CancellationTokenSource();
        var armed = !cache;
        var cancellations = 0;
        using var fixture = new Fixture(new CallbackLogger(entry =>
        {
            var prefix = cache ? "Durable LLM cache hit:" : "Durable agent model response checkpointed:";
            if (!armed || !entry.Message.StartsWith(prefix, StringComparison.Ordinal)) return;
            armed = false;
            cancellations++;
            caller.Cancel();
            if (foreignException) throw DiagnosticFailure("foreign-cancellation");
        }), new Step());
        if (cache)
        {
            Assert.Equal("ok", (await fixture.Complete(true)).Value);
            armed = true;
        }
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Complete(true, caller.Token));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(1, cancellations);
        Assert.Equal(cache ? LlmOperationStatus.Verified : LlmOperationStatus.RawObserved, fixture.Store.Snapshot!.Status);
        Assert.Equal(LlmTokenAccountingState.Settled, fixture.Store.Snapshot.LatestDispatch!.TokenAccountingState);
        Assert.Equal(cache ? 1 : 0, fixture.Store.Verifications);
        Assert.Equal("ok", (await fixture.Complete(true)).Value);
        Assert.Equal(1, fixture.Store.RawWrites);
        Assert.Equal(1, fixture.Store.Verifications);
        fixture.AssertSingleDispatch();
    }

    // Synthetic canaries deliberately enter native parser exceptions, never production logs.
    private const string PrivacyCanary = "synthetic-private-json-field-667";
    private const string PrivacyValid = "{\"value\":\"Coding\"}";
    private sealed record PrivacyReply(AgentModelPurpose Value);

    [Theory]
    [InlineData("member")]
    [InlineData("enum")]
    public async Task Privacy_LegacyRetry_OmitsRawExceptionWithoutChangingRetry(string kind)
    {
        var raw = PrivacyInvalidResponse(kind);
        var entries = new ConcurrentQueue<Entry>();
        using var logs = PrivacyLoggerFactory(entries);
        using var fixture = new Fixture(logs.CreateLogger<SemanticKernelJsonClient>(), new Step(raw), new Step(PrivacyValid));
        Assert.Equal(AgentModelPurpose.Coding, (await fixture.Complete<PrivacyReply>()).Value);
        Assert.Equal(2, fixture.Chat.Calls);
        Assert.Equal(2, fixture.Budget.GetCurrent()!.ConsumedLlmCalls);
        Assert.Equal(2, fixture.Provider.RouteCalls);
        Assert.Empty(fixture.Provider.Exclusions[0]);
        Assert.Equal(new[] { Model }, fixture.Provider.Exclusions[1]);
        Assert.Equal(new[] { true, true }, fixture.Chat.StructuredOutput);
        AssertPrivacyDiagnostics(entries, warnings: 1, durable: false);
    }

    [Theory]
    [InlineData("member")]
    [InlineData("enum")]
    public async Task Privacy_LegacyExhaustion_KeepsNativeTerminalErrorButNotLogException(string kind)
    {
        var raw = PrivacyInvalidResponse(kind);
        var entries = new ConcurrentQueue<Entry>();
        using var logs = PrivacyLoggerFactory(entries);
        var options = Options();
        options.JsonRetryCount = 1;
        using var fixture = new Fixture(logs.CreateLogger<SemanticKernelJsonClient>(), options, new Step(raw), new Step(raw));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Complete<PrivacyReply>());
        var native = Assert.IsType<JsonException>(failure.InnerException);
        Assert.Contains(PrivacyCanary, native.Message, StringComparison.Ordinal);
        Assert.Equal(2, fixture.Chat.Calls);
        Assert.Equal(2, fixture.Budget.GetCurrent()!.ConsumedLlmCalls);
        Assert.Equal(2, fixture.Provider.RouteCalls);
        Assert.Empty(fixture.Provider.Exclusions[0]);
        Assert.Equal(new[] { Model }, fixture.Provider.Exclusions[1]);
        Assert.Equal(new[] { true, true }, fixture.Chat.StructuredOutput);
        AssertPrivacyDiagnostics(entries, warnings: 1, durable: false);
    }

    [Theory]
    [InlineData("member", false)]
    [InlineData("member", true)]
    [InlineData("enum", false)]
    [InlineData("enum", true)]
    public async Task Privacy_DurableRejection_KeepsCheckpointAndReasonWithoutLogException(string kind, bool recovered)
    {
        var raw = PrivacyInvalidResponse(kind);
        var entries = new ConcurrentQueue<Entry>();
        using var stopAfterCheckpoint = new CancellationTokenSource();
        using var logs = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace)
            .AddProvider(new CallbackProvider(entries.Enqueue))
            .AddProvider(new CallbackProvider(entry =>
            {
                if (recovered && entry.Message.StartsWith("Durable agent model response checkpointed:", StringComparison.Ordinal))
                    stopAfterCheckpoint.Cancel();
            })));
        var options = Options();
        options.JsonRetryCount = 0;
        using var fixture = new Fixture(logs.CreateLogger<SemanticKernelJsonClient>(), options, new Step(raw));
        if (recovered)
        {
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                fixture.Complete<PrivacyReply>(true, stopAfterCheckpoint.Token));
            Assert.Equal(stopAfterCheckpoint.Token, cancelled.CancellationToken);
            Assert.Equal(LlmOperationStatus.RawObserved, fixture.Store.Snapshot!.Status);
            Assert.Equal(0, fixture.Store.Rejections);
            Assert.DoesNotContain(entries, entry => entry.Level == LogLevel.Warning);
        }
        await Assert.ThrowsAsync<DurableOperationException>(() => fixture.Complete<PrivacyReply>(true));
        await Assert.ThrowsAsync<DurableOperationException>(() => fixture.Complete<PrivacyReply>(true));
        var snapshot = fixture.Store.Snapshot!;
        var dispatch = Assert.Single(snapshot.Dispatches);
        Assert.Equal(LlmOperationStatus.Failed, snapshot.Status);
        Assert.Equal(LlmDispatchStatus.Rejected, dispatch.Status);
        Assert.Equal("local_json_verification", dispatch.FailureClass);
        Assert.Equal("json_validation_rejected", dispatch.ErrorCode);
        Assert.Equal(raw, dispatch.RawResponse);
        Assert.Equal(Hash(raw), dispatch.RawResponseHash);
        Assert.Equal(LlmTokenAccountingState.Settled, dispatch.TokenAccountingState);
        Assert.Null(snapshot.ParsedResponse);
        Assert.Null(snapshot.WinnerDispatchNo);
        Assert.Equal(1, fixture.Store.RawWrites);
        Assert.Equal(1, fixture.Store.Rejections);
        Assert.Equal(0, fixture.Store.Verifications);
        fixture.AssertSingleDispatch();
        AssertPrivacyDiagnostics(entries, warnings: 1, durable: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Privacy_HealthyResponse_RemainsAcceptedAndDurableReplayDoesNotRedispatch(bool durable)
    {
        var entries = new ConcurrentQueue<Entry>();
        using var logs = PrivacyLoggerFactory(entries);
        using var fixture = new Fixture(logs.CreateLogger<SemanticKernelJsonClient>(), new Step(PrivacyValid));
        Assert.Equal(AgentModelPurpose.Coding, (await fixture.Complete<PrivacyReply>(durable)).Value);
        if (durable)
        {
            Assert.Equal(AgentModelPurpose.Coding, (await fixture.Complete<PrivacyReply>(true)).Value);
            Assert.Equal(LlmOperationStatus.Verified, fixture.Store.Snapshot!.Status);
            Assert.Equal(1, fixture.Store.RawWrites);
            Assert.Equal(1, fixture.Store.Verifications);
            Assert.Equal(0, fixture.Store.Rejections);
        }
        fixture.AssertSingleDispatch();
        AssertPrivacyDiagnostics(entries, warnings: 0, durable);
    }

    private static string PrivacyInvalidResponse(string kind)
    {
        var raw = kind switch
        {
            "member" => "{\"value\":\"Coding\",\"" + PrivacyCanary + "\":0}",
            "enum" => "{\"value\":\"" + PrivacyCanary + "\"}",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var native = Assert.Throws<JsonException>(() => SemanticKernelJsonClient.DeserializeJsonResponse<PrivacyReply>(raw));
        Assert.Contains(PrivacyCanary, native.Message, StringComparison.Ordinal);
        return raw;
    }

    private static ILoggerFactory PrivacyLoggerFactory(ConcurrentQueue<Entry> entries) =>
        LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(new CallbackProvider(entries.Enqueue)));

    private static void AssertPrivacyDiagnostics(IEnumerable<Entry> entries, int warnings, bool durable)
    {
        var recorded = entries.ToArray();
        Assert.NotEmpty(recorded);
        var warningEntries = recorded.Where(entry => entry.Level == LogLevel.Warning).ToArray();
        Assert.Equal(warnings, warningEntries.Length);
        Assert.All(warningEntries, entry => Assert.Equal(durable
            ? "Durable LLM dispatch 1 failed local JSON verification; raw response remains checkpointed."
            : $"模型 {Model} 的完整响应已观察但本地输出校验失败；下次重试将自主切换备用模型。", entry.Message));
        Assert.All(recorded, entry =>
        {
            Assert.DoesNotContain(PrivacyCanary, entry.Message + entry.Error, StringComparison.Ordinal);
            Assert.Null(entry.Error);
        });
    }

    private static OpenAIOptions Options() => new()
    {
        Endpoint = "https://provider.example/v1", ApiKey = Key, ModelId = Model,
        JsonRetryCount = 2, RetryBaseDelayMilliseconds = 0, RequestTimeoutSeconds = 30
    };

    private static CallbackLogger AlwaysFailing() => new(_ => throw new IOException("synthetic sink failure"));
    private static HttpOperationException SchemaFailure() => new(HttpStatusCode.BadRequest, "response_format is unsupported", "{}", null);
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    private static Exception DiagnosticFailure(string shape) => shape switch
    {
        "io" => new IOException("diagnostic IO, not provider"),
        "json" => new JsonException("diagnostic JSON, not model output"),
        "schema" => SchemaFailure(),
        "foreign-cancellation" => new OperationCanceledException(new CancellationToken(true)),
        _ => throw new ArgumentOutOfRangeException(nameof(shape))
    };
    private static Exception NativeFailure(string kind) => kind switch
    {
        "io" => new IOException("provider IO failure"),
        "http503" => new HttpOperationException(HttpStatusCode.ServiceUnavailable, "provider unavailable", "{}", null),
        "provider-cancellation" => new OperationCanceledException(new CancellationToken(true)),
        "request-limit" => new OpenAIRequestBodyLimitExceededException(8, 9),
        "response-limit" => new OpenAIResponseBodyLimitExceededException(8, 9),
        "request-admission" => new OpenAIRequestBufferAdmissionRejectedException(OpenAIRequestBufferAdmissionFailure.CapacityTimeout, requestedBytes: 8, capacityBytes: 64),
        "response-admission" => new OpenAIResponseBufferAdmissionRejectedException(OpenAIResponseBufferAdmissionFailure.CapacityTimeout, requestedBytes: 8, capacityBytes: 64),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private sealed record Reply(string Value);
    private sealed record Step(string Content = Valid, Exception? Failure = null);
    private sealed record Entry(LogLevel Level, string Message, Exception? Error);
    private sealed class CallbackLogger(Action<Entry> callback) : ILogger<SemanticKernelJsonClient>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => callback(new(logLevel, formatter(state, exception), exception));
    }
    private sealed class CallbackProvider(Action<Entry> callback) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CallbackLogger(callback);
        public void Dispose() { }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly IDisposable _run;
        private readonly AgentExecutionLeaseAccessor _accessor = new();
        public AgentJournalExecutionLease Lease { get; }
        public AgentExecutionBudget Budget { get; } = new();
        public Chat Chat { get; }
        public Provider Provider { get; }
        public Journal Store { get; }
        public SemanticKernelJsonClient Client { get; }
        public Fixture(ILogger<SemanticKernelJsonClient> logger, params Step[] steps) : this(logger, Options(), steps) { }
        public Fixture(ILogger<SemanticKernelJsonClient> logger, OpenAIOptions options, params Step[] steps)
            : this(logger, null, options, steps) { }
        public Fixture(ILogger<SemanticKernelJsonClient> logger, IAgentChatCompletionProvider? provider,
            OpenAIOptions options, params Step[] steps)
        {
            var job = Guid.Parse("7b908466-9ea5-4d9a-bf5d-1f8ea1cbb508");
            Lease = new(job, OperationIdentity.CreateRunId(job, 1), OperationIdentity.CreateRunAttemptId(job, 1),
                1, "logging-test-worker", 7, "worker/v1", "orchestrator/v1", 16);
            Chat = new(steps);
            Provider = new(Chat, options);
            Store = new(Lease);
            _run = Budget.BeginRun(Lease.RunId, 16);
            Client = new(provider ?? Provider, options, new AgentOptions(), Budget, Store, _accessor, logger);
        }
        public Task<Reply> Complete(bool durable = false, CancellationToken token = default) => Complete<Reply>(durable, token);
        public async Task<T> Complete<T>(bool durable = false, CancellationToken token = default)
        {
            using var lease = durable ? _accessor.Push(Lease) : null;
            return await (durable
                ? Client.CompleteAsync<T>(Operation, AgentModelPurpose.Coding, "Return JSON", "hello", token)
                : Client.CompleteAsync<T>(AgentModelPurpose.Coding, "Return JSON", "hello", token))
                .WaitAsync(TimeSpan.FromSeconds(10));
        }
        public void AssertSingleDispatch()
        {
            Assert.Equal(1, Chat.Calls);
            Assert.Equal(1, Budget.GetCurrent()!.ConsumedLlmCalls);
        }
        public void Dispose() => _run.Dispose();
    }

    private sealed class Provider(Chat chat, OpenAIOptions options) : IAgentChatCompletionProvider
    {
        private readonly AgentChatCompletionContext _context = new(Model, "logging-test-route", Kernel.CreateBuilder().Build(), chat);
        public string EndpointFingerprint => OpenAIEndpointPolicy.Resolve(options.Endpoint).EndpointFingerprint;
        public string TransportFingerprint => OpenAITransportPolicy.Resolve(null, false).TransportFingerprint;
        public int RouteCalls { get; private set; }
        public List<string[]> Exclusions { get; } = [];
        public Task<AgentChatCompletionContext> GetAsync(AgentModelRequest request,
            IReadOnlyCollection<string> excludedModelIds, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RouteCalls++;
            Exclusions.Add(excludedModelIds.ToArray());
            return Task.FromResult(_context);
        }
        public Task<AgentChatCompletionContext> GetPinnedAsync(string modelId, string selectionReason, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(Model, modelId);
            return Task.FromResult(_context);
        }
    }

    private sealed class Chat(params Step[] steps) : IChatCompletionService
    {
        private readonly Queue<Step> _steps = new(steps);
        public int Calls { get; private set; }
        public List<bool> StructuredOutput { get; } = [];
        public IReadOnlyDictionary<string, object?> Attributes { get; } = new Dictionary<string, object?>();
        public Task<IReadOnlyList<ChatMessageContent>> GetChatMessageContentsAsync(ChatHistory chatHistory,
            PromptExecutionSettings? executionSettings = null, Kernel? kernel = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            StructuredOutput.Add((executionSettings as OpenAIPromptExecutionSettings)?.ResponseFormat is not null);
            var step = _steps.Dequeue();
            if (step.Failure is not null) return Task.FromException<IReadOnlyList<ChatMessageContent>>(step.Failure);
            var usage = OpenAI.Chat.OpenAIChatModelFactory.ChatTokenUsage(3, 5, 8, null, null);
#pragma warning disable OPENAI001
            var completion = OpenAI.Chat.OpenAIChatModelFactory.ChatCompletion(
                id: "synthetic-logging-completion", finishReason: OpenAI.Chat.ChatFinishReason.Stop,
                content: new OpenAI.Chat.ChatMessageContent(step.Content), role: OpenAI.Chat.ChatMessageRole.Assistant,
                createdAt: DateTimeOffset.UtcNow, model: Model, usage: usage);
#pragma warning restore OPENAI001
            return Task.FromResult<IReadOnlyList<ChatMessageContent>>(
                [new ChatMessageContent(AuthorRole.Assistant, step.Content, innerContent: completion)]);
        }
        public IAsyncEnumerable<StreamingChatMessageContent> GetStreamingChatMessageContentsAsync(ChatHistory chatHistory,
            PromptExecutionSettings? executionSettings = null, Kernel? kernel = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Streaming is not used by these tests.");
    }

    private sealed class Catalog : IOpenAIModelCatalog
    {
        public Task<OpenAIModelCatalog> GetModelsAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new OpenAIModelCatalog("https://provider.example/v1", Model, true,
                Model, true, "logging-test-catalog", [Model], DateTimeOffset.UtcNow));
        }
    }
    private sealed class CompletionHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public int Disposals { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    id = "chatcmpl-logging-boundary", @object = "chat.completion", created = 0, model = Model,
                    choices = new[] { new { index = 0, message = new { role = "assistant", content = Valid }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 5, completion_tokens = 3, total_tokens = 8 }
                }), Encoding.UTF8, "application/json")
            });
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposals++;
            base.Dispose(disposing);
        }
    }

    // This deliberately small state-machine fake checks lease/identity/transition preconditions.
    // It is not SQL, distributed fencing, concurrent-store, or crash-durability acceptance.
    private sealed class Journal(AgentJournalExecutionLease expectedLease) : ILlmOperationStore
    {
        private LlmOperationDefinition? _definition;
        public bool IsDurable => true;
        public LlmOperationSnapshot? Snapshot { get; private set; }
        public int RawWrites { get; private set; }
        public int Rejections { get; private set; }
        public int Verifications { get; private set; }
        public string? FailureStage { get; set; }
        public Exception? Failure { get; set; }
        public void CorruptParsedHash() => Snapshot = Snapshot! with { ParsedResponseHash = new string('0', 64) };
        public void ReplaceRawForRecovery(string raw)
        {
            Assert.Equal(LlmOperationStatus.RawObserved, Snapshot!.Status);
            var dispatch = Snapshot.LatestDispatch!;
            Assert.Equal(LlmDispatchStatus.RawObserved, dispatch.Status);
            Assert.True(raw.Length <= DurableLlmPayloadLimits.MaximumRawResponseCharacters);
            Update(dispatch with { RawResponse = raw, RawResponseHash = Hash(raw) }, LlmOperationStatus.RawObserved);
        }
        private void Check(AgentJournalExecutionLease lease, CancellationToken token, Guid? operationId = null)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(expectedLease, lease);
            if (operationId is not null) Assert.Equal(Snapshot!.OperationId, operationId.Value);
        }
        private void Fail(string stage)
        {
            if (FailureStage == stage && Failure is not null) throw Failure;
        }
        private LlmDispatchSnapshot Dispatch(int number)
            => Assert.Single(Snapshot!.Dispatches, item => item.DispatchNo == number);
        private LlmOperationSnapshot Update(LlmDispatchSnapshot dispatch, LlmOperationStatus status)
        {
            Snapshot = Snapshot! with
            {
                Status = status,
                Dispatches = Snapshot!.Dispatches.Select(item => item.DispatchNo == dispatch.DispatchNo ? dispatch : item).ToArray()
            };
            return Snapshot;
        }
        public Task<LlmOperationSnapshot> GetOrPrepareAsync(AgentJournalExecutionLease lease,
            LlmOperationDefinition definition, CancellationToken cancellationToken = default)
        {
            Check(lease, cancellationToken);
            if (_definition is not null) Assert.Equal(_definition, definition);
            _definition ??= definition;
            Snapshot ??= new(definition.OperationId, lease.RunAttemptId, definition.NodeKey, definition.ActionKey,
                definition.InputHash, LlmOperationStatus.Prepared, definition.RouteModelId, definition.RouteFingerprint,
                definition.StructuredOutput, 0, null, null, null, []);
            return Task.FromResult(Snapshot);
        }
        public Task<LlmOperationSnapshot?> GetByLogicalKeyAsync(AgentJournalExecutionLease lease,
            string nodeKey, string actionKey, CancellationToken cancellationToken = default)
        {
            Check(lease, cancellationToken);
            if (Snapshot is not null)
            {
                Assert.Equal(Snapshot.NodeKey, nodeKey);
                Assert.Equal(Snapshot.ActionKey, actionKey);
            }
            return Task.FromResult(Snapshot);
        }
        public Task<LlmOperationSnapshot> GetAsync(AgentJournalExecutionLease lease, Guid operationId,
            CancellationToken cancellationToken = default)
        {
            Check(lease, cancellationToken, operationId);
            return Task.FromResult(Snapshot!);
        }
        public Task<LlmDispatchAuthorization> AuthorizeDispatchAsync(AgentJournalExecutionLease lease,
            Guid operationId, LlmDispatchAttemptDefinition attempt, CancellationToken cancellationToken = default)
        {
            Check(lease, cancellationToken, operationId);
            Assert.True(Snapshot!.Status is not LlmOperationStatus.Verified and not LlmOperationStatus.ManualRecovery);
            Assert.True(Snapshot.LatestDispatch is null || Snapshot.LatestDispatch.Status is LlmDispatchStatus.Rejected or LlmDispatchStatus.DefinitiveFailure);
            Assert.True(Snapshot.AuthorizedDispatches < lease.MaxLlmDispatches);
            Assert.Equal(_definition!.RouteModelId, attempt.ModelId);
            Assert.Equal(_definition.RouteFingerprint, attempt.RouteFingerprint);
            Assert.Equal(attempt.ReservedInputTokens + attempt.ReservedOutputTokens, attempt.ReservedTotalTokens);
            var number = Snapshot.AuthorizedDispatches + 1;
            var dispatch = new LlmDispatchSnapshot(number, LlmDispatchStatus.Authorized, attempt.ModelId,
                attempt.RouteFingerprint, attempt.StructuredOutput, attempt.RequestHash, null, null, null, null,
                attempt.ReservedInputTokens, attempt.ReservedOutputTokens, attempt.ReservedTotalTokens, LlmTokenAccountingState.Held);
            Snapshot = Snapshot with
            {
                Status = LlmOperationStatus.Dispatched, AuthorizedDispatches = number,
                Dispatches = [.. Snapshot.Dispatches, dispatch]
            };
            return Task.FromResult(new LlmDispatchAuthorization(true, number, number, lease.MaxLlmDispatches));
        }
        public Task<LlmOperationSettlementResult> RecordRawResponseAsync(AgentJournalExecutionLease lease,
            Guid operationId, int dispatchNo, string rawResponse, string rawResponseHash, LlmTokenUsage usage,
            CancellationToken cancellationToken = default)
        {
            Check(lease, cancellationToken, operationId);
            Fail("raw");
            var dispatch = Dispatch(dispatchNo);
            Assert.Equal(LlmDispatchStatus.Authorized, dispatch.Status);
            Assert.Equal(LlmTokenAccountingState.Held, dispatch.TokenAccountingState);
            Assert.Equal(Hash(rawResponse), rawResponseHash);
            Assert.True(usage.InputTokens <= dispatch.ReservedInputTokens && usage.OutputTokens <= dispatch.ReservedOutputTokens);
            RawWrites++;
            return Task.FromResult(new LlmOperationSettlementResult(Update(dispatch with
            {
                Status = LlmDispatchStatus.RawObserved, RawResponse = rawResponse, RawResponseHash = rawResponseHash,
                TokenAccountingState = LlmTokenAccountingState.Settled,
                InputTokens = usage.InputTokens, OutputTokens = usage.OutputTokens, TotalTokens = usage.TotalTokens
            }, LlmOperationStatus.RawObserved), true));
        }
        public Task<LlmOperationSnapshot> RecordRejectedAsync(AgentJournalExecutionLease lease,
            Guid operationId, int dispatchNo, string failureClass, string errorCode, CancellationToken cancellationToken = default)
        {
            Check(lease, cancellationToken, operationId);
            Fail("reject");
            var dispatch = Dispatch(dispatchNo);
            Assert.Equal(LlmDispatchStatus.RawObserved, dispatch.Status);
            Assert.Equal(LlmTokenAccountingState.Settled, dispatch.TokenAccountingState);
            Rejections++;
            return Task.FromResult(Update(dispatch with
            {
                Status = LlmDispatchStatus.Rejected, FailureClass = failureClass, ErrorCode = errorCode
            }, LlmOperationStatus.Failed));
        }
        public Task<LlmOperationSnapshot> RecordDefinitiveFailureAsync(AgentJournalExecutionLease lease,
            Guid operationId, int dispatchNo, string failureClass, string errorCode, CancellationToken cancellationToken = default)
        {
            Check(lease, cancellationToken, operationId);
            var dispatch = Dispatch(dispatchNo);
            Assert.Equal(LlmDispatchStatus.Authorized, dispatch.Status);
            return Task.FromResult(Update(dispatch with
            {
                Status = LlmDispatchStatus.DefinitiveFailure, FailureClass = failureClass, ErrorCode = errorCode,
                TokenAccountingState = LlmTokenAccountingState.Released
            }, LlmOperationStatus.Failed));
        }
        public Task<LlmOperationSettlementResult> RecordDefinitiveFailureWithUsageAsync(AgentJournalExecutionLease lease,
            Guid operationId, int dispatchNo, string failureClass, string errorCode, LlmTokenUsage usage,
            CancellationToken cancellationToken = default)
        {
            Check(lease, cancellationToken, operationId);
            throw new NotSupportedException("No billed definitive-failure response is scripted by these tests.");
        }
        public Task<LlmOperationSnapshot> RecordIndeterminateAsync(AgentJournalExecutionLease lease,
            Guid operationId, int dispatchNo, string failureClass, string errorCode, CancellationToken cancellationToken = default)
        {
            Check(lease, cancellationToken, operationId);
            var dispatch = Dispatch(dispatchNo);
            Assert.Equal(LlmDispatchStatus.Authorized, dispatch.Status);
            return Task.FromResult(Update(dispatch with
            {
                Status = LlmDispatchStatus.Indeterminate, FailureClass = failureClass, ErrorCode = errorCode
            }, LlmOperationStatus.Dispatched));
        }
        public Task<LlmOperationSnapshot> VerifyAsync(AgentJournalExecutionLease lease,
            Guid operationId, int dispatchNo, string parsedResponse, string parsedResponseHash, CancellationToken cancellationToken = default)
        {
            Check(lease, cancellationToken, operationId);
            Fail("verify");
            var dispatch = Dispatch(dispatchNo);
            Assert.Equal(LlmDispatchStatus.RawObserved, dispatch.Status);
            Assert.Equal(LlmTokenAccountingState.Settled, dispatch.TokenAccountingState);
            Assert.Equal(Hash(parsedResponse), parsedResponseHash);
            Verifications++;
            Update(dispatch with { Status = LlmDispatchStatus.Accepted }, LlmOperationStatus.Verified);
            Snapshot = Snapshot! with
            {
                ParsedResponse = parsedResponse, ParsedResponseHash = parsedResponseHash, WinnerDispatchNo = dispatchNo
            };
            return Task.FromResult(Snapshot);
        }
        public Task<LlmOperationSnapshot> MarkManualRecoveryAsync(AgentJournalExecutionLease lease,
            Guid operationId, string reasonCode, CancellationToken cancellationToken = default)
        {
            Check(lease, cancellationToken, operationId);
            Snapshot = Snapshot! with { Status = LlmOperationStatus.ManualRecovery, ErrorCode = reasonCode };
            return Task.FromResult(Snapshot);
        }
    }
}

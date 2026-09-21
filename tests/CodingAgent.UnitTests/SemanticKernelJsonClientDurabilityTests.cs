using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed partial class SemanticKernelJsonClientDurabilityTests
{
    private const string ModelId = "test-model";
    private const string SystemPrompt = "Return the requested JSON.";
    private const string UserPrompt = "Create a reply.";

    [Fact]
    public async Task DurableDispatch_AppliesOutputCapAndPropagatesReservationAndUsage()
    {
        var measurements = new ConcurrentQueue<LlmTokenAccountingMeasurement>();
        using var listener = ListenForLlmTokenAccounting(measurements);
        var usage = new LlmTokenUsage(7, 3, 10);
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(
            store,
            ScriptedChatCompletionService.ReturningWithUsage("{\"value\":\"ok\"}", usage),
            maxInputTokensPerCall: 100,
            maxOutputTokensPerCall: 20);

        var result = await CompleteAsync(fixture);

        Assert.Equal("ok", result.Value);
        Assert.Equal([20], fixture.Chat.MaxTokenRequests);
        var attempt = Assert.Single(store.AuthorizedAttempts);
        Assert.Equal(100, attempt.ReservedInputTokens);
        Assert.Equal(20, attempt.ReservedOutputTokens);
        Assert.Equal(120, attempt.ReservedTotalTokens);
        Assert.Equal(usage, store.LastRecordedUsage);
        var dispatch = Assert.Single(store.Current.Dispatches);
        Assert.Equal(LlmTokenAccountingState.Settled, dispatch.TokenAccountingState);
        Assert.Equal(usage.InputTokens, dispatch.InputTokens);
        Assert.Equal(usage.OutputTokens, dispatch.OutputTokens);
        Assert.Equal(usage.TotalTokens, dispatch.TotalTokens);

        var replay = await CompleteAsync(fixture);

        Assert.Equal("ok", replay.Value);
        Assert.Equal(1, fixture.Chat.CallCount);
        Assert.Equal(3, measurements.Count);
        Assert.Contains(measurements, measurement =>
            measurement.InstrumentName == AgentDiagnostics.LlmTokensSettledMetricName &&
            measurement.Dimension == "input" && measurement.Value == 7 && measurement.TagCount == 1);
        Assert.Contains(measurements, measurement =>
            measurement.InstrumentName == AgentDiagnostics.LlmTokensSettledMetricName &&
            measurement.Dimension == "output" && measurement.Value == 3 && measurement.TagCount == 1);
        Assert.Contains(measurements, measurement =>
            measurement.InstrumentName == AgentDiagnostics.LlmTokensSettledMetricName &&
            measurement.Dimension == "total" && measurement.Value == 10 && measurement.TagCount == 1);
    }

    [Fact]
    public async Task DurableDispatch_IdempotentSettlementWriteDoesNotReemitSettledTokens()
    {
        var measurements = new ConcurrentQueue<LlmTokenAccountingMeasurement>();
        using var listener = ListenForLlmTokenAccounting(measurements);
        var store = new InMemoryLlmOperationStore { RecordRawResponseWasNewlySettled = false };
        var fixture = CreateFixture(
            store,
            ScriptedChatCompletionService.ReturningWithUsage(
                "{\"value\":\"already-settled\"}",
                new LlmTokenUsage(5, 3, 8)));

        var result = await CompleteAsync(fixture);

        Assert.Equal("already-settled", result.Value);
        Assert.Equal(1, fixture.Chat.CallCount);
        Assert.Equal(1, store.RecordRawResponseCalls);
        Assert.Equal(LlmTokenAccountingState.Settled, Assert.Single(store.Current.Dispatches).TokenAccountingState);
        Assert.Empty(measurements);
    }

    [Fact]
    public async Task DurableDispatch_SettlementConflictEmitsConflictMetricWithoutSettledTokens()
    {
        var measurements = new ConcurrentQueue<LlmTokenAccountingMeasurement>();
        using var listener = ListenForLlmTokenAccounting(measurements);
        var conflict = new DurableOperationDeterminismException("simulated token settlement conflict");
        var store = new InMemoryLlmOperationStore { RecordRawResponseException = conflict };
        var fixture = CreateFixture(
            store,
            ScriptedChatCompletionService.ReturningWithUsage(
                "{\"value\":\"conflict\"}",
                new LlmTokenUsage(5, 3, 8)));

        var error = await Assert.ThrowsAsync<DurableOperationDeterminismException>(() => CompleteAsync(fixture));

        Assert.Same(conflict, error);
        Assert.Equal(1, fixture.Chat.CallCount);
        Assert.Equal(1, store.RecordRawResponseCalls);
        var measurement = Assert.Single(measurements);
        Assert.Equal(AgentDiagnostics.LlmTokenSettlementConflictMetricName, measurement.InstrumentName);
        Assert.Equal(1, measurement.Value);
        Assert.Null(measurement.Dimension);
        Assert.Equal(0, measurement.TagCount);
    }

    [Fact]
    public async Task DurableDispatch_SettlementFailureEmitsErrorMetricAndFailsClosed()
    {
        var measurements = new ConcurrentQueue<LlmTokenAccountingMeasurement>();
        using var listener = ListenForLlmTokenAccounting(measurements);
        var checkpointFailure = new IOException("simulated token settlement write failure");
        var store = new InMemoryLlmOperationStore { RecordRawResponseException = checkpointFailure };
        var fixture = CreateFixture(
            store,
            ScriptedChatCompletionService.ReturningWithUsage(
                "{\"value\":\"error\"}",
                new LlmTokenUsage(5, 3, 8)));

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(fixture));

        Assert.Same(checkpointFailure, error.InnerException);
        Assert.Equal(1, fixture.Chat.CallCount);
        Assert.Equal(1, store.RecordRawResponseCalls);
        var measurement = Assert.Single(measurements);
        Assert.Equal(AgentDiagnostics.LlmTokenSettlementErrorMetricName, measurement.InstrumentName);
        Assert.Equal(1, measurement.Value);
        Assert.Null(measurement.Dimension);
        Assert.Equal(0, measurement.TagCount);
    }
    [Fact]
    public async Task DurableDispatch_MissingUsageRequiresManualRecoveryWithoutAutomaticResend()
    {
        var measurements = new ConcurrentQueue<LlmTokenAccountingMeasurement>();
        using var listener = ListenForLlmTokenAccounting(measurements);
        var store = new InMemoryLlmOperationStore();
        var chat = ScriptedChatCompletionService.ReturningWithoutUsage("{\"value\":\"unknown\"}");
        var fixture = CreateFixture(store, chat, jsonRetryCount: 2);

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(fixture));

        Assert.Contains("provider_token_usage_missing", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(0, store.RecordRawResponseCalls);
        Assert.Equal(1, store.MarkManualRecoveryCalls);
        Assert.Equal("provider_token_usage_missing", Assert.Single(store.ManualRecoveryReasons));
        Assert.Equal(LlmOperationStatus.ManualRecovery, store.Current.Status);
        Assert.Equal(LlmTokenAccountingState.Held, Assert.Single(store.Current.Dispatches).TokenAccountingState);
        var measurement = Assert.Single(measurements);
        Assert.Equal(AgentDiagnostics.LlmTokenUsageMissingMetricName, measurement.InstrumentName);
        Assert.Equal(1, measurement.Value);
        Assert.Null(measurement.Dimension);
        Assert.Equal(0, measurement.TagCount);
    }

    [Theory]
    [InlineData(-1, 3, 2)]
    [InlineData(5, 3, 9)]
    public async Task DurableDispatch_InvalidUsageRequiresManualRecoveryWithoutAutomaticResend(
        int inputTokens,
        int outputTokens,
        int totalTokens)
    {
        var measurements = new ConcurrentQueue<LlmTokenAccountingMeasurement>();
        using var listener = ListenForLlmTokenAccounting(measurements);
        var store = new InMemoryLlmOperationStore();
        var chat = ScriptedChatCompletionService.ReturningWithProviderUsage(
            "{\"value\":\"unknown\"}",
            inputTokens,
            outputTokens,
            totalTokens);
        var fixture = CreateFixture(store, chat, jsonRetryCount: 2);

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(fixture));

        Assert.Contains("provider_token_usage_invalid", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(0, store.RecordRawResponseCalls);
        Assert.Equal(1, store.MarkManualRecoveryCalls);
        Assert.Equal("provider_token_usage_invalid", Assert.Single(store.ManualRecoveryReasons));
        Assert.Equal(LlmOperationStatus.ManualRecovery, store.Current.Status);
        Assert.Equal(LlmTokenAccountingState.Held, Assert.Single(store.Current.Dispatches).TokenAccountingState);
        var measurement = Assert.Single(measurements);
        Assert.Equal(AgentDiagnostics.LlmTokenUsageInvalidMetricName, measurement.InstrumentName);
        Assert.Equal(1, measurement.Value);
        Assert.Null(measurement.Dimension);
        Assert.Equal(0, measurement.TagCount);
    }

    [Fact]
    public async Task DurableDispatch_UsageAboveReservationRequiresManualRecoveryWithoutAutomaticResend()
    {
        var measurements = new ConcurrentQueue<LlmTokenAccountingMeasurement>();
        using var listener = ListenForLlmTokenAccounting(measurements);
        var store = new InMemoryLlmOperationStore();
        var chat = ScriptedChatCompletionService.ReturningWithUsage(
            "{\"value\":\"unknown\"}",
            new LlmTokenUsage(11, 5, 16));
        var fixture = CreateFixture(
            store,
            chat,
            jsonRetryCount: 2,
            maxInputTokensPerCall: 10,
            maxOutputTokensPerCall: 5);

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(fixture));

        Assert.Contains("provider_token_usage_exceeds_reservation", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(0, store.RecordRawResponseCalls);
        Assert.Equal(1, store.MarkManualRecoveryCalls);
        Assert.Equal("provider_token_usage_exceeds_reservation", Assert.Single(store.ManualRecoveryReasons));
        Assert.Equal(LlmOperationStatus.ManualRecovery, store.Current.Status);
        var measurement = Assert.Single(measurements);
        Assert.Equal(AgentDiagnostics.LlmTokenUsageInvalidMetricName, measurement.InstrumentName);
        Assert.Equal(1, measurement.Value);
        Assert.Null(measurement.Dimension);
        Assert.Equal(0, measurement.TagCount);
    }

    [Fact]
    public async Task VerifiedCacheHit_ReturnsCanonicalResponse_WithoutPhysicalProviderDispatch()
    {
        var store = new InMemoryLlmOperationStore
        {
            SeedFactory = (lease, definition) => VerifiedSnapshot(lease, definition, "cached")
        };
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("unused"));

        var result = await CompleteAsync(fixture);

        Assert.Equal("cached", result.Value);
        Assert.Equal(1, fixture.Provider.RouteCalls);
        Assert.Equal(0, fixture.Provider.PinnedCalls);
        Assert.Equal(0, fixture.Chat.CallCount);
        Assert.Equal(0, store.AuthorizeCalls);
        Assert.Equal(0, store.VerifyCalls);
    }

    [Fact]
    public async Task PersistedVerifiedRecovery_DoesNotRequireProviderRoutingOrApiKey()
    {
        var store = new InMemoryLlmOperationStore();
        var initial = CreateFixture(store, ScriptedChatCompletionService.Returning("{\"value\":\"persisted\"}"));
        Assert.Equal("persisted", (await CompleteAsync(initial)).Value);

        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(store, recoveryChat, apiKey: string.Empty);
        var result = await CompleteAsync(recovery);

        Assert.Equal("persisted", result.Value);
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
    }

    [Fact]
    public async Task RawObservedRecovery_VerifiesCheckpointedResponse_WithoutPhysicalProviderDispatch()
    {
        const string raw = "{\"value\":\"recovered\"}";
        var store = new InMemoryLlmOperationStore
        {
            SeedFactory = (lease, definition) => RawObservedSnapshot(lease, definition, raw, Hash(raw))
        };
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("unused"));

        var result = await CompleteAsync(fixture);

        Assert.Equal("recovered", result.Value);
        Assert.Equal(0, fixture.Provider.PinnedCalls);
        Assert.Equal(0, fixture.Chat.CallCount);
        Assert.Equal(0, store.AuthorizeCalls);
        Assert.Equal(1, store.VerifyCalls);
        Assert.Equal(LlmOperationStatus.Verified, store.Current.Status);
    }

    [Theory]
    [InlineData(0xd800)]
    [InlineData(0xdc00)]
    public async Task RawObservedRecovery_RejectsMalformedUtf16BeforeCollidingHashOrProviderDispatch(
        int malformedCodeUnit)
    {
        var replacement = "{\"value\":\"\uFFFD\"}";
        var malformed = "{\"value\":\"" + new string((char)malformedCodeUnit, 1) + "\"}";
        Assert.Equal(Hash(replacement), Hash(malformed));
        var store = new InMemoryLlmOperationStore
        {
            SeedFactory = (lease, definition) =>
                RawObservedSnapshot(lease, definition, malformed, Hash(replacement))
        };
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("unused"));

        var error = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => CompleteAsync(fixture));

        Assert.Contains("malformed UTF-16", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, fixture.Provider.PinnedCalls);
        Assert.Equal(0, fixture.Chat.CallCount);
        Assert.Equal(0, store.AuthorizeCalls);
        Assert.Equal(0, store.VerifyCalls);
        Assert.Equal(0, store.RecordRejectedCalls);
        Assert.Equal(LlmOperationStatus.RawObserved, store.Current.Status);
        Assert.Equal(malformed, Assert.Single(store.Current.Dispatches).RawResponse);
    }

    [Fact]
    public async Task RawObservedRecovery_RejectsAmbiguousCheckpointBeforeVerificationOrProviderDispatch()
    {
        const string raw = "{\"value\":\"first\"}{\"value\":\"second\"}";
        var store = new InMemoryLlmOperationStore
        {
            SeedFactory = (lease, definition) => RawObservedSnapshot(lease, definition, raw, Hash(raw))
        };
        var fixture = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning("unused"),
            jsonRetryCount: 0);

        await Assert.ThrowsAsync<DurableOperationException>(() => CompleteAsync(fixture));

        Assert.Equal(0, fixture.Provider.PinnedCalls);
        Assert.Equal(0, fixture.Chat.CallCount);
        Assert.Equal(0, store.VerifyCalls);
        Assert.Equal(1, store.RecordRejectedCalls);
        Assert.Equal(LlmDispatchStatus.Rejected, store.Current.LatestDispatch?.Status);
        Assert.Equal("json_validation_rejected", store.Current.LatestDispatch?.ErrorCode);
    }

    [Fact]
    public async Task VerifiedDeveloperActionCacheHit_ReplaysCanonicalOutOfOrderDiscriminator()
    {
        var operation = TestOperation with
        {
            ActionKey = "developer-action/replay",
            ResponseContractId = "developer-action"
        };
        DeveloperAction expected = new ReadFileAction
        {
            FilePath = "src/Agent.cs",
            Reason = "inspect"
        };
        var canonical = CanonicalJsonV1.Serialize(expected);
        Assert.True(canonical.IndexOf("\"type\"", StringComparison.Ordinal) >
                    canonical.IndexOf("\"filePath\"", StringComparison.Ordinal));

        var store = new InMemoryLlmOperationStore
        {
            SeedFactory = (lease, definition) => VerifiedValueSnapshot(lease, definition, expected)
        };
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("unused"));

        DeveloperAction result;
        using (fixture.LeaseAccessor.Push(fixture.Lease))
        {
            result = await fixture.Client.CompleteAsync<DeveloperAction>(
                operation,
                AgentModelPurpose.Coding,
                SystemPrompt,
                UserPrompt,
                CancellationToken.None);
        }

        var read = Assert.IsType<ReadFileAction>(result);
        Assert.Equal("src/Agent.cs", read.FilePath);
        Assert.Equal("inspect", read.Reason);
        Assert.Equal(0, fixture.Chat.CallCount);
        Assert.Equal(0, store.VerifyCalls);
    }

    [Fact]
    public async Task DurableDeveloperActionStructuredOutput_UnwrapsEnvelopeAndPersistsDirectCanonicalReplay()
    {
        var operation = TestOperation with
        {
            ActionKey = "developer-action/structured-envelope",
            ResponseContractId = "developer-action"
        };
        const string raw = "{\"result\":{\"type\":\"readFile\",\"filePath\":\"src/Agent.cs\",\"reason\":\"inspect\"}}";
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning(raw));

        DeveloperAction result;
        using (fixture.LeaseAccessor.Push(fixture.Lease))
        {
            result = await fixture.Client.CompleteAsync<DeveloperAction>(
                operation,
                AgentModelPurpose.Coding,
                SystemPrompt,
                UserPrompt,
                CancellationToken.None);
        }

        var read = Assert.IsType<ReadFileAction>(result);
        Assert.Equal("src/Agent.cs", read.FilePath);
        Assert.Equal([true], fixture.Chat.StructuredOutputRequests);
        Assert.DoesNotContain("\"result\"", store.Current.ParsedResponse, StringComparison.Ordinal);
        Assert.Equal(CanonicalJsonV1.Serialize(result), store.Current.ParsedResponse);

        using (fixture.LeaseAccessor.Push(fixture.Lease))
        {
            result = await fixture.Client.CompleteAsync<DeveloperAction>(
                operation,
                AgentModelPurpose.Coding,
                SystemPrompt,
                UserPrompt,
                CancellationToken.None);
        }

        Assert.IsType<ReadFileAction>(result);
        Assert.Equal(1, fixture.Chat.CallCount);
    }

    [Fact]
    public async Task DurableDeveloperActionStructuredOutputRejection_FallsBackToDirectStrictJson()
    {
        var operation = TestOperation with
        {
            ActionKey = "developer-action/structured-fallback",
            ResponseContractId = "developer-action"
        };
        var chat = new ScriptedChatCompletionService(
            _ => Task.FromException<string>(StructuredOutputRejected()),
            _ => Task.FromResult("{\"type\":\"getDiff\",\"reason\":\"inspect\"}"));
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(store, chat, jsonRetryCount: 1);

        DeveloperAction result;
        using (fixture.LeaseAccessor.Push(fixture.Lease))
        {
            result = await fixture.Client.CompleteAsync<DeveloperAction>(
                operation,
                AgentModelPurpose.Coding,
                SystemPrompt,
                UserPrompt,
                CancellationToken.None);
        }

        Assert.IsType<GetDiffAction>(result);
        Assert.Equal([true, false], chat.StructuredOutputRequests);
        Assert.Equal([true, false], store.AuthorizedAttempts.Select(static attempt => attempt.StructuredOutput).ToArray());
        Assert.DoesNotContain("\"result\"", store.Current.ParsedResponse, StringComparison.Ordinal);
        Assert.Equal(LlmOperationStatus.Verified, store.Current.Status);
    }

    [Fact]
    public async Task UnsupportedFrozenParserContract_IsRejectedBeforeRoutingOrProviderDispatch()
    {
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("unused"));
        var operation = TestOperation with { ParserVersion = "semantic-kernel-json/v2" };

        using var leaseScope = fixture.LeaseAccessor.Push(fixture.Lease);
        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            fixture.Client.CompleteAsync<TestReply>(
                operation,
                AgentModelPurpose.Planning,
                SystemPrompt,
                UserPrompt,
                CancellationToken.None));

        Assert.Equal(0, fixture.Provider.RouteCalls);
        Assert.Equal(0, fixture.Provider.PinnedCalls);
        Assert.Equal(0, fixture.Chat.CallCount);
    }

    [Theory]
    [InlineData(LlmDispatchStatus.Authorized, "persisted_authorized_dispatch_without_observation")]
    [InlineData(LlmDispatchStatus.Indeterminate, "persisted_indeterminate_dispatch")]
    public async Task PersistedUnknownDispatch_IsQuarantined_WithoutPhysicalProviderDispatch(
        LlmDispatchStatus persistedStatus,
        string expectedReason)
    {
        var store = new InMemoryLlmOperationStore
        {
            SeedFactory = (lease, definition) => DispatchSnapshot(lease, definition, persistedStatus)
        };
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("unused"));

        await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(fixture));

        Assert.Equal(0, fixture.Provider.PinnedCalls);
        Assert.Equal(0, fixture.Chat.CallCount);
        Assert.Equal(0, store.AuthorizeCalls);
        Assert.Equal(1, store.MarkManualRecoveryCalls);
        Assert.Equal(expectedReason, Assert.Single(store.ManualRecoveryReasons));
        Assert.Equal(LlmOperationStatus.ManualRecovery, store.Current.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AmbiguousTimeoutOrNetworkFailure_IsIndeterminateAndNeverAutomaticallyResent(bool timeout)
    {
        Exception failure = timeout
            ? new TaskCanceledException("provider timed out")
            : new HttpRequestException("connection reset after request write");
        var chat = new ScriptedChatCompletionService(_ => Task.FromException<string>(failure));
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(store, chat);

        var first = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(fixture));
        var second = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(fixture));

        Assert.Same(failure, first.InnerException);
        Assert.Null(second.InnerException);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(1, store.RecordIndeterminateCalls);
        Assert.Equal(1, store.MarkManualRecoveryCalls);
        Assert.Equal(LlmOperationStatus.ManualRecovery, store.Current.Status);
        Assert.Equal(LlmDispatchStatus.Indeterminate, Assert.Single(store.Current.Dispatches).Status);
    }

    [Fact]
    public async Task StructuredOutputDefinitiveRejection_FallsBackToPlainJson()
    {
        var chat = new ScriptedChatCompletionService(
            _ => Task.FromException<string>(StructuredOutputRejected()),
            _ => Task.FromResult("{\"value\":\"plain\"}"));
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(store, chat, jsonRetryCount: 1);

        var result = await CompleteAsync(fixture);

        Assert.Equal("plain", result.Value);
        Assert.Equal([true, false], chat.StructuredOutputRequests);
        Assert.IsAssignableFrom<OpenAI.Chat.ChatResponseFormat>(chat.ResponseFormats[0]);
        Assert.Null(chat.ResponseFormats[1]);
        Assert.Equal([true, false], store.AuthorizedAttempts.Select(item => item.StructuredOutput).ToArray());
        Assert.Equal(2, store.AuthorizeCalls);
        Assert.Equal(1, store.RecordDefinitiveFailureCalls);
        Assert.Equal(0, store.RecordIndeterminateCalls);
        Assert.Equal(LlmOperationStatus.Verified, store.Current.Status);
    }

    [Fact]
    public async Task PlainJsonRejectedAfterStructuredFallback_RemainsInPlainMode()
    {
        var chat = new ScriptedChatCompletionService(
            _ => Task.FromException<string>(StructuredOutputRejected()),
            _ => Task.FromResult("not-json"),
            _ => Task.FromResult("{\"value\":\"fixed\"}"));
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(store, chat, jsonRetryCount: 2);

        var result = await CompleteAsync(fixture);

        Assert.Equal("fixed", result.Value);
        Assert.Equal([true, false, false], chat.StructuredOutputRequests);
        Assert.Equal([true, false, false], store.AuthorizedAttempts.Select(item => item.StructuredOutput).ToArray());
        Assert.Equal(1, store.RecordDefinitiveFailureCalls);
        Assert.Equal(1, store.RecordRejectedCalls);
        Assert.Equal(3, store.AuthorizeCalls);
    }

    [Fact]
    public async Task DurableBudgetExhaustion_DoesNotPhysicallyDispatchProvider()
    {
        var measurements = new ConcurrentQueue<LlmTokenAccountingMeasurement>();
        using var listener = ListenForLlmTokenAccounting(measurements);
        var store = new InMemoryLlmOperationStore
        {
            AllowAuthorization = false,
            AuthorizationDenialReasons =
                LlmDispatchDenialReason.InputTokenBudget |
                LlmDispatchDenialReason.TotalTokenBudget
        };
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("unused"));

        var error = await Assert.ThrowsAsync<AgentBudgetExceededException>(() => CompleteAsync(fixture));

        Assert.Equal(fixture.Lease.RunId, error.RunId);
        Assert.Equal(fixture.Lease.MaxLlmDispatches, error.MaxLlmCalls);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, fixture.Provider.PinnedCalls);
        Assert.Equal(0, fixture.Chat.CallCount);
        Assert.Empty(store.Current.Dispatches);
        Assert.Equal(2, measurements.Count);
        Assert.Contains(measurements, measurement =>
            measurement.InstrumentName == AgentDiagnostics.LlmTokenBudgetExhaustionMetricName &&
            measurement.Dimension == "input" && measurement.Value == 1 && measurement.TagCount == 1);
        Assert.Contains(measurements, measurement =>
            measurement.InstrumentName == AgentDiagnostics.LlmTokenBudgetExhaustionMetricName &&
            measurement.Dimension == "total" && measurement.Value == 1 && measurement.TagCount == 1);
    }

    [Fact]
    public async Task CorruptedRawResponseHash_IsRejectedBeforeProviderDispatch()
    {
        const string raw = "{\"value\":\"checkpointed\"}";
        var store = new InMemoryLlmOperationStore
        {
            SeedFactory = (lease, definition) => RawObservedSnapshot(lease, definition, raw, Hash("different"))
        };
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("unused"));

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => CompleteAsync(fixture));

        Assert.Equal(0, fixture.Provider.PinnedCalls);
        Assert.Equal(0, fixture.Chat.CallCount);
        Assert.Equal(0, store.VerifyCalls);
        Assert.Equal(0, store.RecordRejectedCalls);
    }

    [Fact]
    public async Task CorruptedParsedResponseHash_IsRejectedBeforeProviderDispatch()
    {
        var store = new InMemoryLlmOperationStore
        {
            SeedFactory = (lease, definition) => VerifiedSnapshot(
                lease, definition, "cached", parsedHash: Hash("different"))
        };
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("unused"));

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => CompleteAsync(fixture));

        Assert.Equal(0, fixture.Provider.PinnedCalls);
        Assert.Equal(0, fixture.Chat.CallCount);
        Assert.Equal(0, store.AuthorizeCalls);
    }

    [Fact]
    public async Task FrozenRouteDrift_ThrowsDeterminismError_WithoutProviderDispatch()
    {
        var store = new InMemoryLlmOperationStore
        {
            SeedFactory = (lease, definition) => PreparedSnapshot(lease, definition) with
            {
                RouteModelId = "drifted-model"
            }
        };
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("unused"));

        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() => CompleteAsync(fixture));

        Assert.Equal(0, fixture.Provider.PinnedCalls);
        Assert.Equal(0, fixture.Chat.CallCount);
        Assert.Equal(0, store.AuthorizeCalls);
    }

    [Fact]
    public async Task FrozenInputDrift_ThrowsIntegrityError_WithoutProviderDispatch()
    {
        var store = new InMemoryLlmOperationStore
        {
            SeedFactory = (lease, definition) => PreparedSnapshot(lease, definition) with
            {
                InputHash = Hash("drifted-input")
            }
        };
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("unused"));

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => CompleteAsync(fixture));

        Assert.Equal(0, fixture.Provider.PinnedCalls);
        Assert.Equal(0, fixture.Chat.CallCount);
        Assert.Equal(0, store.AuthorizeCalls);
    }

    [Fact]
    public async Task EquivalentEndpointNormalization_PreservesVerifiedRecoveryWithoutProviderDispatch()
    {
        var store = new InMemoryLlmOperationStore();
        var initial = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning("{\"value\":\"persisted\"}"),
            endpoint: "HTTPS://PROVIDER.Example:443/v1/TenantA/");
        Assert.Equal("persisted", (await CompleteAsync(initial)).Value);

        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(
            store,
            recoveryChat,
            endpoint: "https://provider.example/v1/TenantA");
        var result = await CompleteAsync(recovery);

        Assert.Equal("persisted", result.Value);
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
    }

    [Fact]
    public async Task EquivalentTransportNormalization_ReplaysVerifiedWithoutProviderDispatch()
    {
        var store = new InMemoryLlmOperationStore();
        var initial = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning("{\"value\":\"persisted\"}"),
            egressProxyEndpoint: "HTTP://PROXY.Example:80/",
            requireEgressProxy: true);
        Assert.Equal("persisted", (await CompleteAsync(initial)).Value);

        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(
            store,
            recoveryChat,
            egressProxyEndpoint: "http://proxy.example",
            requireEgressProxy: true);
        var result = await CompleteAsync(recovery);

        Assert.Equal("persisted", result.Value);
        Assert.Equal(initial.Transport.TransportFingerprint, recovery.Transport.TransportFingerprint);
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
    }

    [Fact]
    public async Task FrozenTransportDescriptor_IgnoresRuntimeOptionsMutationForDurableIdentity()
    {
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning("{\"value\":\"stable\"}"),
            egressProxyEndpoint: "http://proxy-a.example:8080",
            requireEgressProxy: true);
        var frozenFingerprint = fixture.Transport.TransportFingerprint;

        fixture.Options.EgressProxyEndpoint = "http://proxy-b.example:8080";
        fixture.Options.RequireEgressProxy = false;
        var result = await CompleteAsync(fixture);

        Assert.Equal("stable", result.Value);
        Assert.Equal(1, fixture.Provider.RouteCalls);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(1, fixture.Chat.CallCount);
        Assert.Equal(frozenFingerprint, fixture.Provider.TransportFingerprint);
        Assert.Equal(
            OpenAITransportPolicy.Resolve("http://proxy-a.example:8080", requireEgressProxy: true)
                .TransportFingerprint,
            fixture.Transport.TransportFingerprint);
    }

    [Fact]
    public void Constructor_RejectsProviderTransportIdentityMismatch()
    {
        var options = new OpenAIOptions
        {
            ApiKey = "unit-test-key",
            ModelId = ModelId
        };
        var endpoint = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var transport = OpenAITransportPolicy.Resolve(null, requireEgressProxy: false);
        var mismatchedTransport = OpenAITransportPolicy.Resolve(
            "http://proxy.example:8080",
            requireEgressProxy: true);
        var provider = new TestChatCompletionProvider(
            ScriptedChatCompletionService.Returning("unused"),
            endpoint.EndpointFingerprint,
            mismatchedTransport.TransportFingerprint);

        var exception = Assert.Throws<InvalidOperationException>(() => new SemanticKernelJsonClient(
            provider,
            options,
            endpoint,
            transport,
            new AgentOptions(),
            new RecordingExecutionBudget(),
            new InMemoryLlmOperationStore(),
            new AgentExecutionLeaseAccessor(),
            NoopLlmDurabilityCheckpoint.Instance,
            NullLogger<SemanticKernelJsonClient>.Instance));

        Assert.Contains("transport identity", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, provider.RouteCalls);
        Assert.Equal(0, provider.PinnedCalls);
    }

    [Fact]
    public async Task FrozenEndpointDescriptor_IgnoresRuntimeOptionsMutationForDurableIdentity()
    {
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning("{\"value\":\"stable\"}"),
            endpoint: "https://provider-a.example/v1/TenantA");

        fixture.Options.Endpoint = "https://provider-b.example/v1/tenanta";
        var result = await CompleteAsync(fixture);

        Assert.Equal("stable", result.Value);
        Assert.Equal(1, fixture.Provider.RouteCalls);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(1, fixture.Chat.CallCount);
        Assert.Equal(
            OpenAIEndpointPolicy.Resolve("https://provider-a.example/v1/TenantA").EndpointFingerprint,
            fixture.Endpoint.EndpointFingerprint);
    }

    [Fact]
    public async Task EndpointPathCaseDrift_ThrowsIntegrityErrorBeforeProviderDispatch()
    {
        var store = new InMemoryLlmOperationStore();
        var initial = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning("{\"value\":\"persisted\"}"),
            endpoint: "https://provider.example/v1/TenantA");
        Assert.Equal("persisted", (await CompleteAsync(initial)).Value);

        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(
            store,
            recoveryChat,
            endpoint: "https://provider.example/v1/tenanta");

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => CompleteAsync(recovery));
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
    }

    [Fact]
    public async Task PreparedEndpointDrift_FailsBeforeNewAuthorizationOrProviderDispatch()
    {
        var store = new InMemoryLlmOperationStore { AllowAuthorization = false };
        var initial = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning("unused"),
            endpoint: "https://provider.example/v1/TenantA");
        await Assert.ThrowsAsync<AgentBudgetExceededException>(() => CompleteAsync(initial));
        Assert.Empty(store.Current.Dispatches);
        Assert.Equal(1, store.AuthorizeCalls);

        store.AllowAuthorization = true;
        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(
            store,
            recoveryChat,
            endpoint: "https://provider.example/v1/tenanta");

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => CompleteAsync(recovery));
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
    }

    [Fact]
    public async Task RejectedEndpointDrift_FailsBeforeNewAuthorizationOrProviderDispatch()
    {
        var store = new InMemoryLlmOperationStore();
        var initial = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning("not-json"),
            jsonRetryCount: 0,
            endpoint: "https://provider.example/v1/TenantA");
        await Assert.ThrowsAsync<DurableOperationException>(() => CompleteAsync(initial));
        Assert.Equal(LlmDispatchStatus.Rejected, store.Current.LatestDispatch?.Status);
        Assert.Equal(1, store.AuthorizeCalls);

        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(
            store,
            recoveryChat,
            jsonRetryCount: 0,
            endpoint: "https://provider.example/v1/tenanta");

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => CompleteAsync(recovery));
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
    }

    [Fact]
    public async Task VerifiedTransportDrift_FailsBeforeRoutingAuthorizationOrProviderDispatch()
    {
        var store = new InMemoryLlmOperationStore();
        var initial = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning("{\"value\":\"persisted\"}"),
            egressProxyEndpoint: "http://proxy-a.example:8080",
            requireEgressProxy: true);
        Assert.Equal("persisted", (await CompleteAsync(initial)).Value);
        Assert.Equal(1, store.AuthorizeCalls);

        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(
            store,
            recoveryChat,
            egressProxyEndpoint: "http://proxy-b.example:8080",
            requireEgressProxy: true);

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => CompleteAsync(recovery));
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
    }

    [Fact]
    public async Task PreparedTransportDrift_FailsBeforeNewAuthorizationOrProviderDispatch()
    {
        var store = new InMemoryLlmOperationStore { AllowAuthorization = false };
        var initial = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning("unused"),
            egressProxyEndpoint: "http://proxy-a.example:8080",
            requireEgressProxy: true);
        await Assert.ThrowsAsync<AgentBudgetExceededException>(() => CompleteAsync(initial));
        Assert.Empty(store.Current.Dispatches);
        Assert.Equal(1, store.AuthorizeCalls);

        store.AllowAuthorization = true;
        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(
            store,
            recoveryChat,
            egressProxyEndpoint: "http://proxy-b.example:8080",
            requireEgressProxy: true);

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => CompleteAsync(recovery));
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
    }

    [Fact]
    public async Task RejectedTransportDrift_FailsBeforeNewAuthorizationOrProviderDispatch()
    {
        var store = new InMemoryLlmOperationStore();
        var initial = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning("not-json"),
            jsonRetryCount: 0,
            egressProxyEndpoint: "http://proxy-a.example:8080",
            requireEgressProxy: true);
        await Assert.ThrowsAsync<DurableOperationException>(() => CompleteAsync(initial));
        Assert.Equal(LlmDispatchStatus.Rejected, store.Current.LatestDispatch?.Status);
        Assert.Equal(1, store.AuthorizeCalls);

        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(
            store,
            recoveryChat,
            jsonRetryCount: 0,
            egressProxyEndpoint: "http://proxy-b.example:8080",
            requireEgressProxy: true);

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => CompleteAsync(recovery));
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
    }

    [Fact]
    public async Task RejectedRetryPolicyDrift_FailsBeforeNewAuthorizationOrProviderDispatch()
    {
        var store = new InMemoryLlmOperationStore();
        var initial = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning("not-json"),
            jsonRetryCount: 0);

        await Assert.ThrowsAsync<DurableOperationException>(() => CompleteAsync(initial));
        Assert.Equal(LlmDispatchStatus.Rejected, store.Current.LatestDispatch?.Status);
        Assert.Equal(1, store.AuthorizeCalls);

        var recoveryChat = ScriptedChatCompletionService.Returning("{\"value\":\"must-not-dispatch\"}");
        var recovery = CreateFixture(
            store,
            recoveryChat,
            jsonRetryCount: 1);

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => CompleteAsync(recovery));
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
    }

    [Fact]
    public async Task StructuredFallbackEndpointDrift_FailsBeforeNewAuthorizationOrProviderDispatch()
    {
        var store = new InMemoryLlmOperationStore();
        var initialChat = new ScriptedChatCompletionService(_ =>
        {
            store.AllowAuthorization = false;
            return Task.FromException<string>(StructuredOutputRejected());
        });
        var initial = CreateFixture(
            store,
            initialChat,
            jsonRetryCount: 1,
            endpoint: "https://provider.example/v1/TenantA");
        await Assert.ThrowsAsync<AgentBudgetExceededException>(() => CompleteAsync(initial));
        Assert.Equal(LlmDispatchStatus.DefinitiveFailure, store.Current.LatestDispatch?.Status);
        Assert.Equal(2, store.AuthorizeCalls);

        store.AllowAuthorization = true;
        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(
            store,
            recoveryChat,
            jsonRetryCount: 1,
            endpoint: "https://provider.example/v1/tenanta");

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => CompleteAsync(recovery));
        Assert.Equal(2, store.AuthorizeCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
    }

    [Fact]
    public async Task ConcurrentSameOperation_AllowsOnlyOnePhysicalDispatch()
    {
        var providerEntered = NewSignal();
        var releaseProvider = NewSignal();
        var chat = new ScriptedChatCompletionService(async cancellationToken =>
        {
            providerEntered.TrySetResult();
            await releaseProvider.Task.WaitAsync(cancellationToken);
            return "{\"value\":\"once\"}";
        });
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(store, chat);

        var first = Task.Run(() => CompleteAsync(fixture));
        await providerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = Task.Run(() => CompleteAsync(fixture));
        await Task.Yield();
        releaseProvider.TrySetResult();

        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.All(results, item => Assert.Equal("once", item.Value));
        Assert.Equal(1, fixture.Provider.RouteCalls);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(1, store.VerifyCalls);
    }

    [Fact]
    public async Task CancellationBeforeAuthorization_DoesNotLeaveAuthorizedDispatch()
    {
        var fencedReadEntered = NewSignal();
        var store = new InMemoryLlmOperationStore
        {
            BeforeGetAsync = async cancellationToken =>
            {
                fencedReadEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        };
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("unused"));
        using var cancellation = new CancellationTokenSource();

        var completion = CompleteAsync(fixture, cancellation.Token);
        await fencedReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);
        Assert.Equal(0, store.AuthorizeCalls);
        Assert.Empty(store.Current.Dispatches);
        Assert.Equal(0, fixture.Provider.PinnedCalls);
        Assert.Equal(0, fixture.Chat.CallCount);
    }

    [Fact]
    public async Task ProviderResponseCheckpointFailure_LeavesAuthorizedDispatchForManualRecovery()
    {
        var store = new InMemoryLlmOperationStore();
        var chat = ScriptedChatCompletionService.Returning("{\"value\":\"observed-only-in-memory\"}");
        var fixture = CreateFixture(
            store,
            chat,
            durabilityCheckpoint: new ThrowingDurabilityCheckpoint(new IOException("simulated process-boundary failure")));

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(fixture));

        Assert.IsType<IOException>(error.InnerException);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(LlmOperationStatus.Dispatched, store.Current.Status);
        var dispatch = Assert.Single(store.Current.Dispatches);
        Assert.Equal(LlmDispatchStatus.Authorized, dispatch.Status);
        Assert.Null(dispatch.RawResponse);
        Assert.Equal(0, store.MarkManualRecoveryCalls);

        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(store, recoveryChat);
        var recoveryError = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(recovery));

        Assert.NotNull(recoveryError);
        Assert.Equal("persisted_authorized_dispatch_without_observation", Assert.Single(store.ManualRecoveryReasons));
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
        Assert.Equal(1, store.MarkManualRecoveryCalls);
        Assert.Equal(LlmOperationStatus.ManualRecovery, store.Current.Status);
        Assert.Equal(LlmDispatchStatus.Authorized, Assert.Single(store.Current.Dispatches).Status);
    }

    [Fact]
    public async Task RequestBufferAdmission_IsCheckpointedAsDefinitivePreDispatchFailure_WithoutManualRecovery()
    {
        var store = new InMemoryLlmOperationStore();
        var chat = new ScriptedChatCompletionService(_ => Task.FromException<string>(
            new OpenAIRequestBufferAdmissionRejectedException(
                OpenAIRequestBufferAdmissionFailure.CapacityTimeout,
                requestedBytes: 8,
                capacityBytes: 64)));
        var fixture = CreateFixture(store, chat, jsonRetryCount: 3);

        var error = await Assert.ThrowsAsync<DurableOperationException>(() => CompleteAsync(fixture));

        Assert.Contains("before network dispatch", error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(OpenAIRequestBufferAdmissionFailure.CapacityTimeout), error.Message, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, store.RecordRawResponseCalls);
        Assert.Equal(1, store.RecordDefinitiveFailureCalls);
        Assert.Equal(0, store.MarkManualRecoveryCalls);
        Assert.Equal(LlmOperationStatus.Failed, store.Current.Status);
        var dispatch = Assert.Single(store.Current.Dispatches);
        Assert.Equal(LlmDispatchStatus.DefinitiveFailure, dispatch.Status);
        Assert.Equal("local_request_buffer_admission", dispatch.FailureClass);
        Assert.Equal("request_buffer_unavailable", dispatch.ErrorCode);
        Assert.Null(dispatch.RawResponse);
    }

    [Fact]
    public async Task RequestBufferAdmissionCheckpointFailure_RemainsAuthorizedAndFailsClosedOnTakeover()
    {
        var checkpointFailure = new IOException("simulated definitive request-buffer checkpoint failure");
        var store = new InMemoryLlmOperationStore
        {
            BeforeRecordDefinitiveFailureAsync = _ => Task.FromException(checkpointFailure)
        };
        var chat = new ScriptedChatCompletionService(_ => Task.FromException<string>(
            new OpenAIRequestBufferAdmissionRejectedException(
                OpenAIRequestBufferAdmissionFailure.QueueFull,
                requestedBytes: 8,
                capacityBytes: 64)));
        var fixture = CreateFixture(store, chat, jsonRetryCount: 3);

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(fixture));

        var aggregate = Assert.IsType<AggregateException>(error.InnerException);
        Assert.Contains(checkpointFailure, aggregate.InnerExceptions);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(1, store.RecordDefinitiveFailureCalls);
        Assert.Equal(0, store.RecordRawResponseCalls);
        Assert.Equal(0, store.MarkManualRecoveryCalls);
        Assert.Equal(LlmOperationStatus.Dispatched, store.Current.Status);
        Assert.Equal(LlmDispatchStatus.Authorized, Assert.Single(store.Current.Dispatches).Status);

        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(store, recoveryChat, jsonRetryCount: 3);

        await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(recovery));

        Assert.Equal("persisted_authorized_dispatch_without_observation", Assert.Single(store.ManualRecoveryReasons));
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
        Assert.Equal(1, store.MarkManualRecoveryCalls);
        Assert.Equal(LlmOperationStatus.ManualRecovery, store.Current.Status);
    }

    [Fact]
    public async Task TransportRequestBodyLimit_IsCheckpointedAsDefinitivePreDispatchFailure_WithoutManualRecovery()
    {
        var store = new InMemoryLlmOperationStore();
        var chat = new ScriptedChatCompletionService(_ => Task.FromException<string>(
            new OpenAIRequestBodyLimitExceededException(maximumBytes: 8, observedBytes: 9)));
        var fixture = CreateFixture(store, chat, jsonRetryCount: 3);

        var error = await Assert.ThrowsAsync<DurableOperationException>(() => CompleteAsync(fixture));

        Assert.Contains("before network dispatch", error.Message, StringComparison.Ordinal);
        Assert.Contains("frozen 8 byte limit", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, store.RecordRawResponseCalls);
        Assert.Equal(1, store.RecordDefinitiveFailureCalls);
        Assert.Equal(0, store.MarkManualRecoveryCalls);
        Assert.Equal(LlmOperationStatus.Failed, store.Current.Status);
        var dispatch = Assert.Single(store.Current.Dispatches);
        Assert.Equal(LlmDispatchStatus.DefinitiveFailure, dispatch.Status);
        Assert.Equal("local_request_body_limit", dispatch.FailureClass);
        Assert.Equal("request_body_too_large", dispatch.ErrorCode);
        Assert.Null(dispatch.RawResponse);
    }

    [Fact]
    public async Task RequestBodyLimitCheckpointFailure_RemainsAuthorizedAndFailsClosedOnTakeover()
    {
        var checkpointFailure = new IOException("simulated definitive request-limit checkpoint failure");
        var store = new InMemoryLlmOperationStore
        {
            BeforeRecordDefinitiveFailureAsync = _ => Task.FromException(checkpointFailure)
        };
        var chat = new ScriptedChatCompletionService(_ => Task.FromException<string>(
            new OpenAIRequestBodyLimitExceededException(maximumBytes: 8, observedBytes: 9)));
        var fixture = CreateFixture(store, chat, jsonRetryCount: 3);

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(fixture));

        var aggregate = Assert.IsType<AggregateException>(error.InnerException);
        Assert.Contains(checkpointFailure, aggregate.InnerExceptions);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(1, store.RecordDefinitiveFailureCalls);
        Assert.Equal(0, store.RecordRawResponseCalls);
        Assert.Equal(0, store.MarkManualRecoveryCalls);
        Assert.Equal(LlmOperationStatus.Dispatched, store.Current.Status);
        Assert.Equal(LlmDispatchStatus.Authorized, Assert.Single(store.Current.Dispatches).Status);

        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(store, recoveryChat, jsonRetryCount: 3);

        await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(recovery));

        Assert.Equal("persisted_authorized_dispatch_without_observation", Assert.Single(store.ManualRecoveryReasons));
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
        Assert.Equal(1, store.MarkManualRecoveryCalls);
        Assert.Equal(LlmOperationStatus.ManualRecovery, store.Current.Status);
    }

    [Fact]
    public async Task TransportResponseBufferAdmission_IsCheckpointedAsDefinitiveFailure_WithoutAutomaticResend()
    {
        var store = new InMemoryLlmOperationStore();
        var chat = new ScriptedChatCompletionService(_ => Task.FromException<string>(
            new OpenAIResponseBufferAdmissionRejectedException(
                OpenAIResponseBufferAdmissionFailure.CapacityTimeout,
                requestedBytes: 8,
                capacityBytes: 64)));
        var fixture = CreateFixture(store, chat, jsonRetryCount: 3);

        var error = await Assert.ThrowsAsync<DurableOperationException>(() => CompleteAsync(fixture));

        Assert.Contains("after response headers", error.Message, StringComparison.Ordinal);
        Assert.Contains("automatic resend is prohibited", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, store.RecordRawResponseCalls);
        Assert.Equal(1, store.RecordDefinitiveFailureCalls);
        Assert.Equal(0, store.MarkManualRecoveryCalls);
        Assert.Equal(LlmOperationStatus.Failed, store.Current.Status);
        var dispatch = Assert.Single(store.Current.Dispatches);
        Assert.Equal(LlmDispatchStatus.DefinitiveFailure, dispatch.Status);
        Assert.Equal("local_response_buffer_admission", dispatch.FailureClass);
        Assert.Equal("response_buffer_unavailable", dispatch.ErrorCode);
        Assert.Null(dispatch.RawResponse);
    }

    [Fact]
    public async Task ResponseBufferAdmissionCheckpointFailure_RemainsAuthorizedAndFailsClosedOnTakeover()
    {
        var checkpointFailure = new IOException("simulated definitive response-admission checkpoint failure");
        var store = new InMemoryLlmOperationStore
        {
            BeforeRecordDefinitiveFailureAsync = _ => Task.FromException(checkpointFailure)
        };
        var chat = new ScriptedChatCompletionService(_ => Task.FromException<string>(
            new OpenAIResponseBufferAdmissionRejectedException(
                OpenAIResponseBufferAdmissionFailure.QueueFull,
                requestedBytes: 8,
                capacityBytes: 64)));
        var fixture = CreateFixture(store, chat, jsonRetryCount: 3);

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(fixture));

        var aggregate = Assert.IsType<AggregateException>(error.InnerException);
        Assert.Contains(checkpointFailure, aggregate.InnerExceptions);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(1, store.RecordDefinitiveFailureCalls);
        Assert.Equal(0, store.RecordRawResponseCalls);
        Assert.Equal(0, store.MarkManualRecoveryCalls);
        Assert.Equal(LlmOperationStatus.Dispatched, store.Current.Status);
        Assert.Equal(LlmDispatchStatus.Authorized, Assert.Single(store.Current.Dispatches).Status);

        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(store, recoveryChat, jsonRetryCount: 3);

        await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(recovery));

        Assert.Equal("persisted_authorized_dispatch_without_observation", Assert.Single(store.ManualRecoveryReasons));
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
        Assert.Equal(1, store.MarkManualRecoveryCalls);
        Assert.Equal(LlmOperationStatus.ManualRecovery, store.Current.Status);
    }

    [Fact]
    public async Task TransportBodyLimit_IsCheckpointedAsDefinitiveFailure_WithoutManualRecovery()
    {
        var store = new InMemoryLlmOperationStore();
        var chat = new ScriptedChatCompletionService(_ => Task.FromException<string>(
            new OpenAIResponseBodyLimitExceededException(maximumBytes: 8, observedBytes: 9)));
        var fixture = CreateFixture(store, chat);

        var error = await Assert.ThrowsAsync<DurableOperationException>(() => CompleteAsync(fixture));

        Assert.Contains("frozen 8 byte limit", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, store.RecordRawResponseCalls);
        Assert.Equal(1, store.RecordDefinitiveFailureCalls);
        Assert.Equal(0, store.MarkManualRecoveryCalls);
        Assert.Equal(LlmOperationStatus.Failed, store.Current.Status);
        var dispatch = Assert.Single(store.Current.Dispatches);
        Assert.Equal(LlmDispatchStatus.DefinitiveFailure, dispatch.Status);
        Assert.Equal("local_response_body_limit", dispatch.FailureClass);
        Assert.Equal("raw_response_too_large", dispatch.ErrorCode);
        Assert.Null(dispatch.RawResponse);
    }

    [Theory]
    [InlineData(0xd800)]
    [InlineData(0xdc00)]
    public async Task MalformedUtf16RawResponse_IsCheckpointedAsDefinitiveFailure_WithoutPersistingPayload(
        int malformedCodeUnit)
    {
        var malformed = new string((char)malformedCodeUnit, 1);
        var raw = "{\"value\":\"" + malformed + "\"}";
        var replacementRaw = "{\"value\":\"\uFFFD\"}";
        Assert.Equal(Hash(replacementRaw), Hash(raw));
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning(raw));

        var error = await Assert.ThrowsAsync<DurableOperationException>(() => CompleteAsync(fixture));

        Assert.Contains("malformed UTF-16", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Chat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, store.RecordRawResponseCalls);
        Assert.Equal(1, store.RecordDefinitiveFailureWithUsageCalls);
        Assert.Equal(0, store.VerifyCalls);
        var dispatch = Assert.Single(store.Current.Dispatches);
        Assert.Equal(LlmDispatchStatus.DefinitiveFailure, dispatch.Status);
        Assert.Equal("local_response_encoding", dispatch.FailureClass);
        Assert.Equal("raw_response_malformed_utf16", dispatch.ErrorCode);
        Assert.Null(dispatch.RawResponse);
        Assert.Null(dispatch.RawResponseHash);
        Assert.Equal(LlmTokenAccountingState.Settled, dispatch.TokenAccountingState);
        Assert.Equal(new LlmTokenUsage(5, 3, 8), store.LastRecordedUsage);
    }

    [Theory]
    [InlineData("\uFFFD")]
    [InlineData("🚀")]
    public async Task WellFormedUnicodeRawResponse_RemainsAccepted(string value)
    {
        var raw = "{\"value\":\"" + value + "\"}";
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning(raw));

        Assert.Equal(value, (await CompleteAsync(fixture)).Value);
        Assert.Equal(raw, Assert.Single(store.Current.Dispatches).RawResponse);
        Assert.Equal(1, store.RecordRawResponseCalls);
        Assert.Equal(0, store.RecordDefinitiveFailureWithUsageCalls);
    }

    [Fact]
    public async Task OversizedRawResponse_IsCheckpointedAsDefinitiveFailure_WithoutPersistingPayload()
    {
        var measurements = new ConcurrentQueue<LlmTokenAccountingMeasurement>();
        using var listener = ListenForLlmTokenAccounting(measurements);
        const int maximumCharacters = 32;
        var raw = new string('x', maximumCharacters + 1);
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning(raw),
            maxResponseCharacters: maximumCharacters);

        var error = await Assert.ThrowsAsync<DurableOperationException>(() => CompleteAsync(fixture));

        Assert.Contains("above the configured limit", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(1, fixture.Chat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, store.RecordRawResponseCalls);
        Assert.Equal(0, store.RecordDefinitiveFailureCalls);
        Assert.Equal(1, store.RecordDefinitiveFailureWithUsageCalls);
        Assert.Equal(0, store.VerifyCalls);
        Assert.Equal(LlmOperationStatus.Failed, store.Current.Status);
        var dispatch = Assert.Single(store.Current.Dispatches);
        Assert.Equal(LlmDispatchStatus.DefinitiveFailure, dispatch.Status);
        Assert.Equal("local_response_limit", dispatch.FailureClass);
        Assert.Equal("raw_response_too_large", dispatch.ErrorCode);
        Assert.Null(dispatch.RawResponse);
        Assert.Null(dispatch.RawResponseHash);
        Assert.Equal(LlmTokenAccountingState.Settled, dispatch.TokenAccountingState);
        Assert.Equal(5, dispatch.InputTokens);
        Assert.Equal(3, dispatch.OutputTokens);
        Assert.Equal(8, dispatch.TotalTokens);
        Assert.Equal(3, measurements.Count);
        Assert.Contains(measurements, measurement =>
            measurement.InstrumentName == AgentDiagnostics.LlmTokensSettledMetricName &&
            measurement.Dimension == "input" && measurement.Value == 5 && measurement.TagCount == 1);
        Assert.Contains(measurements, measurement =>
            measurement.InstrumentName == AgentDiagnostics.LlmTokensSettledMetricName &&
            measurement.Dimension == "output" && measurement.Value == 3 && measurement.TagCount == 1);
        Assert.Contains(measurements, measurement =>
            measurement.InstrumentName == AgentDiagnostics.LlmTokensSettledMetricName &&
            measurement.Dimension == "total" && measurement.Value == 8 && measurement.TagCount == 1);
    }

    [Fact]
    public async Task OversizedRawResponse_IdempotentSettlementWriteDoesNotReemitSettledTokens()
    {
        var measurements = new ConcurrentQueue<LlmTokenAccountingMeasurement>();
        using var listener = ListenForLlmTokenAccounting(measurements);
        const int maximumCharacters = 32;
        var store = new InMemoryLlmOperationStore
        {
            RecordDefinitiveFailureWithUsageWasNewlySettled = false
        };
        var fixture = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning(new string('x', maximumCharacters + 1)),
            maxResponseCharacters: maximumCharacters);

        await Assert.ThrowsAsync<DurableOperationException>(() => CompleteAsync(fixture));

        Assert.Equal(1, fixture.Chat.CallCount);
        Assert.Equal(1, store.RecordDefinitiveFailureWithUsageCalls);
        Assert.Equal(LlmTokenAccountingState.Settled, Assert.Single(store.Current.Dispatches).TokenAccountingState);
        Assert.Empty(measurements);
    }

    [Fact]
    public async Task OversizedRawResponseBeforeCheckpointFailure_RemainsAuthorizedAndRequiresManualRecovery()
    {
        const int maximumCharacters = 32;
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning(new string('x', maximumCharacters + 1)),
            durabilityCheckpoint: new ThrowingDurabilityCheckpoint(new IOException("simulated process-boundary failure")),
            maxResponseCharacters: maximumCharacters);

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(fixture));

        Assert.IsType<IOException>(error.InnerException);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, store.RecordRawResponseCalls);
        Assert.Equal(0, store.RecordDefinitiveFailureCalls);
        Assert.Equal(0, store.RecordDefinitiveFailureWithUsageCalls);
        Assert.Equal(LlmOperationStatus.Dispatched, store.Current.Status);
        var dispatch = Assert.Single(store.Current.Dispatches);
        Assert.Equal(LlmDispatchStatus.Authorized, dispatch.Status);
        Assert.Null(dispatch.RawResponse);

        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(
            store,
            recoveryChat,
            maxResponseCharacters: maximumCharacters);

        await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => CompleteAsync(recovery));

        Assert.Equal("persisted_authorized_dispatch_without_observation", Assert.Single(store.ManualRecoveryReasons));
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recoveryChat.CallCount);
        Assert.Equal(1, store.MarkManualRecoveryCalls);
        Assert.Equal(LlmOperationStatus.ManualRecovery, store.Current.Status);
        Assert.Equal(LlmDispatchStatus.Authorized, Assert.Single(store.Current.Dispatches).Status);
    }

    [Fact]
    public async Task OversizedCanonicalResponse_IsRejectedAfterRawCheckpoint_WithoutVerification()
    {
        var value = new string('<', DurableLlmPayloadLimits.MaximumParsedResponseCharacters / 5);
        var raw = $"{{\"value\":\"{value}\"}}";
        var canonical = CanonicalJsonV1.Serialize(new TestReply(value));
        Assert.True(raw.Length <= DurableLlmPayloadLimits.MaximumRawResponseCharacters);
        Assert.True(canonical.Length > DurableLlmPayloadLimits.MaximumParsedResponseCharacters);

        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(
            store,
            ScriptedChatCompletionService.Returning(raw),
            jsonRetryCount: 0,
            maxResponseCharacters: DurableLlmPayloadLimits.MaximumRawResponseCharacters);

        await Assert.ThrowsAsync<DurableOperationException>(() => CompleteAsync(fixture));

        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(1, store.RecordRawResponseCalls);
        Assert.Equal(1, store.RecordRejectedCalls);
        Assert.Equal(0, store.VerifyCalls);
        Assert.Equal(LlmOperationStatus.Dispatched, store.Current.Status);
        var dispatch = Assert.Single(store.Current.Dispatches);
        Assert.Equal(LlmDispatchStatus.Rejected, dispatch.Status);
        Assert.Equal("local_response_limit", dispatch.FailureClass);
        Assert.Equal("canonical_response_too_large", dispatch.ErrorCode);
        Assert.Equal(raw, dispatch.RawResponse);
        Assert.Equal(Hash(raw), dispatch.RawResponseHash);
    }

    [Fact]
    public async Task CancellationAfterAuthorization_IsQuarantinedAsUnknownDispatch()
    {
        var providerEntered = NewSignal();
        var chat = new ScriptedChatCompletionService(async cancellationToken =>
        {
            providerEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return "unreachable";
        });
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(store, chat);
        using var cancellation = new CancellationTokenSource();

        var completion = CompleteAsync(fixture, cancellation.Token);
        await providerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LlmDispatchStatus.Authorized, Assert.Single(store.Current.Dispatches).Status);
        cancellation.Cancel();

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => completion);
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(1, store.RecordIndeterminateCalls);
        Assert.Equal(1, store.MarkManualRecoveryCalls);
        Assert.Equal(LlmOperationStatus.ManualRecovery, store.Current.Status);
        Assert.Equal(LlmDispatchStatus.Indeterminate, Assert.Single(store.Current.Dispatches).Status);
    }

    [Fact]
    public async Task NonCooperativeProvider_HardDeadlineQuarantinesAndRetainsConcurrencyUntilSettlement()
    {
        var providerEntered = NewSignal();
        var firstProviderResponse = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = new ScriptedChatCompletionService(
            _ =>
            {
                providerEntered.TrySetResult();
                return firstProviderResponse.Task;
            },
            _ => Task.FromResult("{\"value\":\"second\"}"));
        var store = new InMemoryLlmOperationStore();
        var measurements = new ConcurrentQueue<ProviderAbandonmentMeasurement>();
        using var listener = ListenForProviderAbandonments(measurements);
        var slotMeasurements = new ConcurrentQueue<ProviderSlotMeasurement>();
        using var slotListener = ListenForProviderSlotMetrics(slotMeasurements);
        var fixture = CreateFixture(
            store,
            chat,
            providerRequestTimeout: TimeSpan.FromMilliseconds(200),
            providerCancellationGrace: TimeSpan.FromMilliseconds(50),
            maxConcurrentLlmCalls: 1);

        var firstCompletion = CompleteAsync(fixture);
        await providerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(
            () => firstCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsAssignableFrom<TimeoutException>(error.InnerException);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(1, fixture.Provider.PinnedCalls);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(1, store.RecordIndeterminateCalls);
        Assert.Equal(1, store.MarkManualRecoveryCalls);
        Assert.Equal(LlmOperationStatus.ManualRecovery, store.Current.Status);
        Assert.Equal(LlmDispatchStatus.Indeterminate, Assert.Single(store.Current.Dispatches).Status);
        Assert.Contains(measurements, measurement =>
            measurement is { Value: 1, Mode: "durable", Reason: "hard-deadline", TagCount: 2 });
        Assert.Equal(1, ReadProviderSlotMetric(slotListener,
            slotMeasurements,
            AgentDiagnostics.LlmProviderSlotsInUse.Name,
            "durable"));
        Assert.Equal(1, ReadProviderSlotMetric(slotListener,
            slotMeasurements,
            AgentDiagnostics.LlmProviderSlotsAbandonedRetained.Name,
            "durable",
            "hard-deadline"));
        Assert.Contains(slotMeasurements, measurement =>
            measurement is
            {
                InstrumentName: "coding_agent.llm_provider_slots.in_use",
                Value: 1,
                Mode: "durable",
                Reason: null,
                TagCount: 1
            });
        Assert.Contains(slotMeasurements, measurement =>
            measurement is
            {
                InstrumentName: "coding_agent.llm_provider_slots.abandoned_retained",
                Value: 1,
                Mode: "durable",
                Reason: "hard-deadline",
                TagCount: 2
            });

        var secondCompletion = fixture.Client.CompleteAsync<TestReply>(
            SystemPrompt,
            UserPrompt,
            CancellationToken.None);
        await WaitUntilAsync(() => fixture.Provider.RouteCalls == 2, TimeSpan.FromSeconds(5));
        await Task.Delay(100);

        Assert.False(secondCompletion.IsCompleted);
        Assert.Equal(1, chat.CallCount);

        firstProviderResponse.TrySetResult("{\"value\":\"first\"}");
        var second = await secondCompletion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("second", second.Value);
        Assert.Equal(2, chat.CallCount);
        await WaitUntilAsync(
            () => ReadProviderSlotMetric(slotListener,
                    slotMeasurements,
                    AgentDiagnostics.LlmProviderSlotsInUse.Name,
                    "durable") == 0 &&
                ReadProviderSlotMetric(slotListener,
                    slotMeasurements,
                    AgentDiagnostics.LlmProviderSlotsAbandonedRetained.Name,
                    "durable",
                    "hard-deadline") == 0,
            TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task LegacySynchronouslyBlockingProvider_HardDeadlineStopsAutomaticRetry()
    {
        var providerEntered = NewSignal();
        var providerExited = NewSignal();
        using var releaseProvider = new ManualResetEventSlim();
        var chat = new ScriptedChatCompletionService(
            _ =>
            {
                providerEntered.TrySetResult();
                releaseProvider.Wait();
                providerExited.TrySetResult();
                return Task.FromResult("{\"value\":\"late\"}");
            },
            _ => Task.FromResult("{\"value\":\"unexpected-retry\"}"));
        var measurements = new ConcurrentQueue<ProviderAbandonmentMeasurement>();
        using var listener = ListenForProviderAbandonments(measurements);
        var slotMeasurements = new ConcurrentQueue<ProviderSlotMeasurement>();
        using var slotListener = ListenForProviderSlotMetrics(slotMeasurements);
        var fixture = CreateFixture(
            new InMemoryLlmOperationStore(),
            chat,
            jsonRetryCount: 2,
            providerRequestTimeout: TimeSpan.FromMilliseconds(200),
            providerCancellationGrace: TimeSpan.FromMilliseconds(50),
            maxConcurrentLlmCalls: 1);

        try
        {
            var completion = fixture.Client.CompleteAsync<TestReply>(
                SystemPrompt,
                UserPrompt,
                CancellationToken.None);
            await providerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => completion.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.IsAssignableFrom<TimeoutException>(error.InnerException);
            Assert.Equal(1, fixture.Provider.RouteCalls);
            Assert.Equal(1, chat.CallCount);
            Assert.Contains(measurements, measurement =>
                measurement is { Value: 1, Mode: "legacy", Reason: "hard-deadline", TagCount: 2 });
            Assert.Equal(1, ReadProviderSlotMetric(slotListener,
                slotMeasurements,
                AgentDiagnostics.LlmProviderSlotsInUse.Name,
                "legacy"));
            Assert.Equal(1, ReadProviderSlotMetric(slotListener,
                slotMeasurements,
                AgentDiagnostics.LlmProviderSlotsAbandonedRetained.Name,
                "legacy",
                "hard-deadline"));
        }
        finally
        {
            releaseProvider.Set();
            if (providerEntered.Task.IsCompleted)
                await providerExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        await WaitUntilAsync(
            () => ReadProviderSlotMetric(slotListener,
                    slotMeasurements,
                    AgentDiagnostics.LlmProviderSlotsInUse.Name,
                    "legacy") == 0 &&
                ReadProviderSlotMetric(slotListener,
                    slotMeasurements,
                    AgentDiagnostics.LlmProviderSlotsAbandonedRetained.Name,
                    "legacy",
                    "hard-deadline") == 0,
            TimeSpan.FromSeconds(5));
        Assert.Equal(1, fixture.Provider.RouteCalls);
        Assert.Equal(1, chat.CallCount);
    }

    [Fact]
    public async Task ProviderTimeoutException_IsNotMisclassifiedAsOuterHardDeadlineOrRetried()
    {
        var measurements = new ConcurrentQueue<ProviderAbandonmentMeasurement>();
        using var listener = ListenForProviderAbandonments(measurements);
        var chat = new ScriptedChatCompletionService(
            _ => Task.FromException<string>(new TimeoutException("provider timeout")),
            _ => Task.FromResult("{\"value\":\"unexpected-retry\"}"));
        var fixture = CreateFixture(
            new InMemoryLlmOperationStore(),
            chat,
            jsonRetryCount: 1,
            providerRequestTimeout: TimeSpan.FromSeconds(5),
            providerCancellationGrace: TimeSpan.FromMilliseconds(50));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Client.CompleteAsync<TestReply>(
                SystemPrompt,
                UserPrompt,
                CancellationToken.None));

        var providerError = Assert.IsType<TimeoutException>(error.InnerException);
        Assert.Equal("provider timeout", providerError.Message);
        Assert.Equal(1, fixture.Provider.RouteCalls);
        Assert.Equal(1, chat.CallCount);
        Assert.Empty(measurements);
    }

    [Fact]
    public async Task CooperativeSoftTimeout_FailsClosedWithoutAutomaticRetry()
    {
        var measurements = new ConcurrentQueue<ProviderAbandonmentMeasurement>();
        using var listener = ListenForProviderAbandonments(measurements);
        var chat = new ScriptedChatCompletionService(
            async cancellationToken =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return "unreachable";
            },
            _ => Task.FromResult("{\"value\":\"unexpected-retry\"}"));
        var fixture = CreateFixture(
            new InMemoryLlmOperationStore(),
            chat,
            jsonRetryCount: 2,
            providerRequestTimeout: TimeSpan.FromMilliseconds(150),
            providerCancellationGrace: TimeSpan.FromMilliseconds(250));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Client.CompleteAsync<TestReply>(
                SystemPrompt,
                UserPrompt,
                CancellationToken.None));

        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.Equal(1, fixture.Provider.RouteCalls);
        Assert.Equal(1, chat.CallCount);
        Assert.Empty(measurements);
    }

    [Fact]
    public async Task TransientHttpFailureWithoutIdempotencyProof_FailsClosedWithoutAutomaticRetry()
    {
        var providerFailure = new HttpOperationException(
            HttpStatusCode.ServiceUnavailable,
            "provider unavailable",
            "{}",
            null);
        var chat = new ScriptedChatCompletionService(
            _ => Task.FromException<string>(providerFailure),
            _ => Task.FromResult("{\"value\":\"unexpected-retry\"}"));
        var fixture = CreateFixture(
            new InMemoryLlmOperationStore(),
            chat,
            jsonRetryCount: 2,
            providerRequestTimeout: TimeSpan.FromSeconds(5),
            providerCancellationGrace: TimeSpan.FromMilliseconds(50));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Client.CompleteAsync<TestReply>(
                SystemPrompt,
                UserPrompt,
                CancellationToken.None));

        Assert.Same(providerFailure, error.InnerException);
        Assert.Equal(1, fixture.Provider.RouteCalls);
        Assert.Equal(1, chat.CallCount);
    }

    [Fact]
    public async Task AbandonedProviderToken_RemainsUsableUntilPhysicalRequestSettlement()
    {
        var providerEntered = NewSignal();
        var continueProvider = NewSignal();
        var tokenAccess = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = new ScriptedChatCompletionService(async cancellationToken =>
        {
            providerEntered.TrySetResult();
            await continueProvider.Task;
            try
            {
                _ = cancellationToken.WaitHandle;
                tokenAccess.TrySetResult(null);
            }
            catch (Exception ex)
            {
                tokenAccess.TrySetResult(ex);
                throw;
            }

            return "{\"value\":\"late\"}";
        });
        var fixture = CreateFixture(
            new InMemoryLlmOperationStore(),
            chat,
            jsonRetryCount: 0,
            providerRequestTimeout: TimeSpan.FromMilliseconds(150),
            providerCancellationGrace: TimeSpan.FromMilliseconds(50),
            maxConcurrentLlmCalls: 1);

        try
        {
            var completion = fixture.Client.CompleteAsync<TestReply>(
                SystemPrompt,
                UserPrompt,
                CancellationToken.None);
            await providerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => completion.WaitAsync(TimeSpan.FromSeconds(5)));

            continueProvider.TrySetResult();
            var accessError = await tokenAccess.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Null(accessError);
        }
        finally
        {
            continueProvider.TrySetResult();
        }
    }

    [Fact]
    public async Task CallerCancellation_BlockingProviderCancellationCallbackCannotBlockCallerOrReleaseSlot()
    {
        var providerEntered = NewSignal();
        var cancellationCallbackEntered = NewSignal();
        var providerResponse = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCancellationCallback = new ManualResetEventSlim();
        var chat = new ScriptedChatCompletionService(
            async cancellationToken =>
            {
                using var registration = cancellationToken.Register(() =>
                {
                    cancellationCallbackEntered.TrySetResult();
                    releaseCancellationCallback.Wait();
                });
                providerEntered.TrySetResult();
                return await providerResponse.Task;
            },
            _ => Task.FromResult("{\"value\":\"after-blocking-callback\"}"));
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(
            store,
            chat,
            providerRequestTimeout: TimeSpan.FromSeconds(5),
            providerCancellationGrace: TimeSpan.FromMilliseconds(50),
            maxConcurrentLlmCalls: 1);
        using var cancellation = new CancellationTokenSource();

        try
        {
            var firstCompletion = CompleteAsync(fixture, cancellation.Token);
            await providerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await Task.Run(cancellation.Cancel).WaitAsync(TimeSpan.FromSeconds(1));
            var firstError = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(
                () => firstCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsAssignableFrom<OperationCanceledException>(firstError.InnerException);
            await cancellationCallbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var secondCompletion = fixture.Client.CompleteAsync<TestReply>(
                SystemPrompt,
                UserPrompt,
                CancellationToken.None);
            await WaitUntilAsync(() => fixture.Provider.RouteCalls == 2, TimeSpan.FromSeconds(5));
            await Task.Delay(100);

            Assert.False(secondCompletion.IsCompleted);
            Assert.Equal(1, chat.CallCount);

            releaseCancellationCallback.Set();
            providerResponse.TrySetResult("{\"value\":\"late\"}");
            var second = await secondCompletion.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("after-blocking-callback", second.Value);
            Assert.Equal(2, chat.CallCount);
        }
        finally
        {
            releaseCancellationCallback.Set();
            providerResponse.TrySetResult("{\"value\":\"late\"}");
        }
    }

    [Fact]
    public async Task ThrowingProviderCancellationCallback_DoesNotCauseRetryOrLeaseCorruption()
    {
        var chat = new ScriptedChatCompletionService(
            async cancellationToken =>
            {
                using var registration = cancellationToken.Register(
                    () => throw new InvalidOperationException("callback failure"));
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return "unreachable";
            },
            _ => Task.FromResult("{\"value\":\"unexpected-retry\"}"));
        var fixture = CreateFixture(
            new InMemoryLlmOperationStore(),
            chat,
            jsonRetryCount: 2,
            providerRequestTimeout: TimeSpan.FromMilliseconds(150),
            // This test targets a throwing cancellation callback, not hard-deadline classification.
            // Keep the grace well beyond suite-wide scheduler jitter so those contracts cannot race.
            providerCancellationGrace: TimeSpan.FromSeconds(5),
            maxConcurrentLlmCalls: 1);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Client.CompleteAsync<TestReply>(
                SystemPrompt,
                UserPrompt,
                CancellationToken.None));

        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.Equal(1, fixture.Provider.RouteCalls);
        Assert.Equal(1, chat.CallCount);
    }

    [Fact]
    public async Task CallerCancellation_NonCooperativeProviderRetainsConcurrencyUntilSettlement()
    {
        var providerEntered = NewSignal();
        var firstProviderResponse = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = new ScriptedChatCompletionService(
            _ =>
            {
                providerEntered.TrySetResult();
                return firstProviderResponse.Task;
            },
            _ => Task.FromResult("{\"value\":\"after-cancellation\"}"));
        var store = new InMemoryLlmOperationStore();
        var measurements = new ConcurrentQueue<ProviderAbandonmentMeasurement>();
        using var listener = ListenForProviderAbandonments(measurements);
        var slotMeasurements = new ConcurrentQueue<ProviderSlotMeasurement>();
        using var slotListener = ListenForProviderSlotMetrics(slotMeasurements);
        var fixture = CreateFixture(
            store,
            chat,
            providerRequestTimeout: TimeSpan.FromSeconds(5),
            providerCancellationGrace: TimeSpan.FromMilliseconds(50),
            maxConcurrentLlmCalls: 1);
        using var cancellation = new CancellationTokenSource();

        var firstCompletion = CompleteAsync(fixture, cancellation.Token);
        await providerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(
            () => firstCompletion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(1, store.RecordIndeterminateCalls);
        Assert.Equal(1, store.MarkManualRecoveryCalls);
        Assert.Contains(measurements, measurement =>
            measurement is { Value: 1, Mode: "durable", Reason: "caller-cancelled", TagCount: 2 });
        Assert.Equal(1, ReadProviderSlotMetric(slotListener,
            slotMeasurements,
            AgentDiagnostics.LlmProviderSlotsInUse.Name,
            "durable"));
        Assert.Equal(1, ReadProviderSlotMetric(slotListener,
            slotMeasurements,
            AgentDiagnostics.LlmProviderSlotsAbandonedRetained.Name,
            "durable",
            "caller-cancelled"));

        var secondCompletion = fixture.Client.CompleteAsync<TestReply>(
            SystemPrompt,
            UserPrompt,
            CancellationToken.None);
        await WaitUntilAsync(() => fixture.Provider.RouteCalls == 2, TimeSpan.FromSeconds(5));
        await Task.Delay(100);

        Assert.False(secondCompletion.IsCompleted);
        Assert.Equal(1, chat.CallCount);

        firstProviderResponse.TrySetResult("{\"value\":\"cancelled-late\"}");
        var second = await secondCompletion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("after-cancellation", second.Value);
        Assert.Equal(2, chat.CallCount);
        await WaitUntilAsync(
            () => ReadProviderSlotMetric(slotListener,
                    slotMeasurements,
                    AgentDiagnostics.LlmProviderSlotsInUse.Name,
                    "durable") == 0 &&
                ReadProviderSlotMetric(slotListener,
                    slotMeasurements,
                    AgentDiagnostics.LlmProviderSlotsAbandonedRetained.Name,
                    "durable",
                    "caller-cancelled") == 0,
            TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void ProviderSlotObservableGauge_ListenerFailureDoesNotCorruptNextSnapshot()
    {
        var measurements = new ConcurrentQueue<ProviderSlotMeasurement>();
        using var healthyListener = ListenForProviderSlotMetrics(measurements);
        var baseline = ReadProviderSlotMetric(
            healthyListener,
            measurements,
            AgentDiagnostics.LlmProviderSlotsInUse.Name,
            "durable");

        Assert.True(AgentDiagnostics.TryChangeLlmProviderSlotsInUse("durable", 1));
        try
        {
            using var throwingListener = new MeterListener();
            throwingListener.InstrumentPublished = (instrument, current) =>
            {
                if (string.Equals(
                        instrument.Name,
                        AgentDiagnostics.LlmProviderSlotsInUse.Name,
                        StringComparison.Ordinal))
                {
                    current.EnableMeasurementEvents(instrument);
                }
            };
            throwingListener.SetMeasurementEventCallback<long>((_, _, _, _) =>
                throw new InvalidOperationException("simulated listener failure"));
            throwingListener.Start();

            try
            {
                throwingListener.RecordObservableInstruments();
            }
            catch (Exception)
            {
                // A hostile in-process listener may fail its own collection without mutating the source state.
            }

            Assert.Equal(
                baseline + 1,
                ReadProviderSlotMetric(
                    healthyListener,
                    measurements,
                    AgentDiagnostics.LlmProviderSlotsInUse.Name,
                    "durable"));
        }
        finally
        {
            Assert.True(AgentDiagnostics.TryChangeLlmProviderSlotsInUse("durable", -1));
        }

        Assert.Equal(
            baseline,
            ReadProviderSlotMetric(
                healthyListener,
                measurements,
                AgentDiagnostics.LlmProviderSlotsInUse.Name,
                "durable"));
    }

    private static Fixture CreateFixture(
        InMemoryLlmOperationStore store,
        ScriptedChatCompletionService chat,
        int jsonRetryCount = 2,
        string apiKey = "unit-test-key",
        ILlmDurabilityCheckpoint? durabilityCheckpoint = null,
        int maxResponseCharacters = 100_000,
        TimeSpan? providerRequestTimeout = null,
        TimeSpan? providerCancellationGrace = null,
        int maxConcurrentLlmCalls = 8,
        int maxInputTokensPerCall = 1_000_000,
        int maxOutputTokensPerCall = 32_768,
        string? endpoint = null,
        string? egressProxyEndpoint = null,
        bool requireEgressProxy = false)
    {
        var options = new OpenAIOptions
        {
            ApiKey = apiKey,
            ModelId = ModelId,
            Endpoint = endpoint,
            EgressProxyEndpoint = egressProxyEndpoint,
            RequireEgressProxy = requireEgressProxy,
            JsonRetryCount = jsonRetryCount,
            RequestTimeoutSeconds = 30,
            RetryBaseDelayMilliseconds = 0,
            MaxResponseCharacters = maxResponseCharacters,
            MaxInputTokensPerCall = maxInputTokensPerCall,
            MaxOutputTokensPerCall = maxOutputTokensPerCall
        };
        var endpointDescriptor = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var transportDescriptor = OpenAITransportPolicy.Resolve(
            options.EgressProxyEndpoint,
            options.RequireEgressProxy);
        var provider = new TestChatCompletionProvider(
            chat,
            endpointDescriptor.EndpointFingerprint,
            transportDescriptor.TransportFingerprint);
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var lease = CreateLease();
        var client = new SemanticKernelJsonClient(
            provider,
            options,
            endpointDescriptor,
            transportDescriptor,
            new AgentOptions { MaxConcurrentLlmCalls = maxConcurrentLlmCalls },
            new RecordingExecutionBudget(),
            store,
            leaseAccessor,
            durabilityCheckpoint ?? NoopLlmDurabilityCheckpoint.Instance,
            NullLogger<SemanticKernelJsonClient>.Instance,
            providerRequestTimeout ?? TimeSpan.FromSeconds(30),
            providerCancellationGrace ?? TimeSpan.FromSeconds(1));
        return new Fixture(
            client,
            provider,
            chat,
            store,
            leaseAccessor,
            lease,
            options,
            endpointDescriptor,
            transportDescriptor);
    }

    private static async Task<TestReply> CompleteAsync(Fixture fixture, CancellationToken cancellationToken = default)
    {
        using var leaseScope = fixture.LeaseAccessor.Push(fixture.Lease);
        return await fixture.Client.CompleteAsync<TestReply>(
            TestOperation,
            AgentModelPurpose.Planning,
            SystemPrompt,
            UserPrompt,
            cancellationToken);
    }

    private static AgentJournalExecutionLease CreateLease()
    {
        var jobId = Guid.Parse("56d453d1-39af-42fc-bdd0-c60580ea5108");
        const int attemptNo = 1;
        return new AgentJournalExecutionLease(
            jobId,
            OperationIdentity.CreateRunId(jobId, attemptNo),
            OperationIdentity.CreateRunAttemptId(jobId, attemptNo),
            attemptNo,
            "unit-test-worker",
            7,
            "worker/v1",
            "orchestrator/v1",
            16);
    }

    private static LlmOperationSnapshot PreparedSnapshot(
        AgentJournalExecutionLease lease,
        LlmOperationDefinition definition) =>
        new(
            definition.OperationId,
            lease.RunAttemptId,
            definition.NodeKey,
            definition.ActionKey,
            definition.InputHash,
            LlmOperationStatus.Prepared,
            definition.RouteModelId,
            definition.RouteFingerprint,
            definition.StructuredOutput,
            0,
            null,
            null,
            null,
            []);

    private static LlmOperationSnapshot VerifiedSnapshot(
        AgentJournalExecutionLease lease,
        LlmOperationDefinition definition,
        string value,
        string? parsedHash = null)
    {
        var parsed = CanonicalJsonV1.Serialize(new TestReply(value));
        var rawHash = Hash(parsed);
        return PreparedSnapshot(lease, definition) with
        {
            Status = LlmOperationStatus.Verified,
            WinnerDispatchNo = 1,
            ParsedResponse = parsed,
            ParsedResponseHash = parsedHash ?? Hash(parsed),
            AuthorizedDispatches = 1,
            Dispatches =
            [
                new LlmDispatchSnapshot(
                    1,
                    LlmDispatchStatus.Accepted,
                    definition.RouteModelId,
                    definition.RouteFingerprint,
                    definition.StructuredOutput,
                    Hash("verified-request"),
                    parsed,
                    rawHash,
                    null,
                    null,
                    100,
                    20,
                    120,
                    LlmTokenAccountingState.Settled,
                    5,
                    3,
                    8)
            ]
        };
    }

    private static LlmOperationSnapshot VerifiedValueSnapshot<T>(
        AgentJournalExecutionLease lease,
        LlmOperationDefinition definition,
        T value)
    {
        var parsed = CanonicalJsonV1.Serialize(value);
        return PreparedSnapshot(lease, definition) with
        {
            Status = LlmOperationStatus.Verified,
            WinnerDispatchNo = 1,
            ParsedResponse = parsed,
            ParsedResponseHash = Hash(parsed),
            AuthorizedDispatches = 1,
            Dispatches =
            [
                new LlmDispatchSnapshot(
                    1,
                    LlmDispatchStatus.Accepted,
                    definition.RouteModelId,
                    definition.RouteFingerprint,
                    definition.StructuredOutput,
                    Hash("verified-value-request"),
                    parsed,
                    Hash(parsed),
                    null,
                    null,
                    100,
                    20,
                    120,
                    LlmTokenAccountingState.Settled,
                    5,
                    3,
                    8)
            ]
        };
    }

    private static LlmOperationSnapshot RawObservedSnapshot(
        AgentJournalExecutionLease lease,
        LlmOperationDefinition definition,
        string raw,
        string rawHash) =>
        PreparedSnapshot(lease, definition) with
        {
            Status = LlmOperationStatus.RawObserved,
            AuthorizedDispatches = 1,
            Dispatches =
            [
                new LlmDispatchSnapshot(
                    1,
                    LlmDispatchStatus.RawObserved,
                    definition.RouteModelId,
                    definition.RouteFingerprint,
                    definition.StructuredOutput,
                    Hash("raw-request"),
                    raw,
                    rawHash,
                    null,
                    null,
                    100,
                    20,
                    120,
                    LlmTokenAccountingState.Settled,
                    5,
                    3,
                    8)
            ]
        };

    private static LlmOperationSnapshot DispatchSnapshot(
        AgentJournalExecutionLease lease,
        LlmOperationDefinition definition,
        LlmDispatchStatus status) =>
        PreparedSnapshot(lease, definition) with
        {
            Status = status is LlmDispatchStatus.Authorized or
                LlmDispatchStatus.Rejected or
                LlmDispatchStatus.Indeterminate
                    ? LlmOperationStatus.Dispatched
                    : LlmOperationStatus.Failed,
            AuthorizedDispatches = 1,
            Dispatches =
            [
                new LlmDispatchSnapshot(
                    1,
                    status,
                    definition.RouteModelId,
                    definition.RouteFingerprint,
                    definition.StructuredOutput,
                    Hash("unknown-request"),
                    null,
                    null,
                    status == LlmDispatchStatus.Indeterminate ? "provider_network_ambiguous" : null,
                    status == LlmDispatchStatus.Indeterminate ? "HttpRequestException" : null,
                    100,
                    20,
                    120,
                    LlmTokenAccountingState.Held,
                    null,
                    null,
                    null)
            ]
        };

    private static HttpOperationException StructuredOutputRejected() =>
        new(HttpStatusCode.BadRequest, "response_format is unsupported", "{}", null);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static MeterListener ListenForLlmTokenAccounting(
        ConcurrentQueue<LlmTokenAccountingMeasurement> measurements)
    {
        string[] metricNames =
        [
            AgentDiagnostics.LlmTokensSettledMetricName,
            AgentDiagnostics.LlmTokenBudgetExhaustionMetricName,
            AgentDiagnostics.LlmTokenUsageMissingMetricName,
            AgentDiagnostics.LlmTokenUsageInvalidMetricName,
            AgentDiagnostics.LlmTokenSettlementConflictMetricName,
            AgentDiagnostics.LlmTokenSettlementErrorMetricName
        ];
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                metricNames.Contains(instrument.Name, StringComparer.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            string? dimension = null;
            foreach (var tag in tags)
            {
                if (string.Equals(tag.Key, "token.type", StringComparison.Ordinal) ||
                    string.Equals(tag.Key, "budget.type", StringComparison.Ordinal))
                {
                    dimension = tag.Value as string;
                }
            }

            measurements.Enqueue(new LlmTokenAccountingMeasurement(
                instrument.Name,
                value,
                dimension,
                tags.Length));
        });
        listener.Start();
        return listener;
    }

    private static MeterListener ListenForProviderAbandonments(
        ConcurrentQueue<ProviderAbandonmentMeasurement> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.LlmProviderRequestAbandonments.Name,
                    StringComparison.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            string? mode = null;
            string? reason = null;
            foreach (var tag in tags)
            {
                if (string.Equals(tag.Key, "mode", StringComparison.Ordinal))
                    mode = tag.Value as string;
                else if (string.Equals(tag.Key, "reason", StringComparison.Ordinal))
                    reason = tag.Value as string;
            }

            measurements.Enqueue(new ProviderAbandonmentMeasurement(value, mode, reason, tags.Length));
        });
        listener.Start();
        return listener;
    }

    private static MeterListener ListenForProviderSlotMetrics(
        ConcurrentQueue<ProviderSlotMeasurement> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (!string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal))
                return;

            if (string.Equals(instrument.Name, AgentDiagnostics.LlmProviderSlotsInUse.Name, StringComparison.Ordinal) ||
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.LlmProviderSlotsAbandonedRetained.Name,
                    StringComparison.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            string? mode = null;
            string? reason = null;
            foreach (var tag in tags)
            {
                if (string.Equals(tag.Key, "mode", StringComparison.Ordinal))
                    mode = tag.Value as string;
                else if (string.Equals(tag.Key, "reason", StringComparison.Ordinal))
                    reason = tag.Value as string;
            }

            measurements.Enqueue(new ProviderSlotMeasurement(
                instrument.Name,
                value,
                mode,
                reason,
                tags.Length));
        });
        listener.Start();
        return listener;
    }

    private static long ReadProviderSlotMetric(
        MeterListener listener,
        ConcurrentQueue<ProviderSlotMeasurement> measurements,
        string instrumentName,
        string mode,
        string? reason = null)
    {
        listener.RecordObservableInstruments();
        return measurements
            .LastOrDefault(measurement =>
                string.Equals(measurement.InstrumentName, instrumentName, StringComparison.Ordinal) &&
                string.Equals(measurement.Mode, mode, StringComparison.Ordinal) &&
                string.Equals(measurement.Reason, reason, StringComparison.Ordinal))
            ?.Value ?? 0;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var started = DateTime.UtcNow;
        while (!condition())
        {
            if (DateTime.UtcNow - started >= timeout)
                throw new TimeoutException("Condition was not reached before the test timeout.");
            await Task.Delay(10);
        }
    }

    private static readonly LlmOperationContext TestOperation = new(
        "planning/create-plan",
        "llm/complete",
        "unit-test/prompt",
        "v1",
        "unit-test-reply",
        1,
        LlmJsonParserContracts.StrictSingleObjectV1,
        "unit-test-validator/v1");

    private sealed class ThrowingDurabilityCheckpoint(Exception exception) : ILlmDurabilityCheckpoint
    {
        public ValueTask AfterProviderResponseBeforeCheckpointAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromException(exception);
        }
    }

    private sealed record TestReply(string Value);

    private sealed record LlmTokenAccountingMeasurement(
        string InstrumentName,
        long Value,
        string? Dimension,
        int TagCount);
    private sealed record ProviderSlotMeasurement(
        string InstrumentName,
        long Value,
        string? Mode,
        string? Reason,
        int TagCount);
    private sealed record ProviderAbandonmentMeasurement(
        long Value,
        string? Mode,
        string? Reason,
        int TagCount);

    private sealed record Fixture(
        SemanticKernelJsonClient Client,
        TestChatCompletionProvider Provider,
        ScriptedChatCompletionService Chat,
        InMemoryLlmOperationStore Store,
        AgentExecutionLeaseAccessor LeaseAccessor,
        AgentJournalExecutionLease Lease,
        OpenAIOptions Options,
        OpenAIEndpointDescriptor Endpoint,
        OpenAITransportDescriptor Transport);

    private sealed class RecordingExecutionBudget : IAgentExecutionBudget
    {
        public IDisposable BeginRun(Guid runId, int maxLlmCalls) => NoopDisposable.Instance;
        public void ConsumeLlmCall() { }
        public AgentExecutionBudgetSnapshot? GetCurrent() => null;

        private sealed class NoopDisposable : IDisposable
        {
            public static NoopDisposable Instance { get; } = new();
            public void Dispose() { }
        }
    }

    private sealed class TestChatCompletionProvider(
        ScriptedChatCompletionService chat,
        string endpointFingerprint,
        string transportFingerprint)
        : IAgentChatCompletionProvider
    {
        private readonly AgentChatCompletionContext _context = new(
            ModelId,
            "unit-test-route",
            Kernel.CreateBuilder().Build(),
            chat);
        private int _routeCalls;
        private int _pinnedCalls;

        public string EndpointFingerprint { get; } = endpointFingerprint;
        public string TransportFingerprint { get; } = transportFingerprint;
        public int RouteCalls => Volatile.Read(ref _routeCalls);
        public int PinnedCalls => Volatile.Read(ref _pinnedCalls);

        public Task<AgentChatCompletionContext> GetAsync(
            AgentModelRequest request,
            IReadOnlyCollection<string> excludedModelIds,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _routeCalls);
            return Task.FromResult(_context);
        }

        public Task<AgentChatCompletionContext> GetPinnedAsync(
            string modelId,
            string selectionReason,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _pinnedCalls);
            Assert.Equal(ModelId, modelId);
            return Task.FromResult(_context with { SelectionReason = selectionReason });
        }
    }

    private sealed record ScriptedCompletion(
        string Content,
        OpenAI.Chat.ChatTokenUsage? Usage,
        bool IncludeOpenAICompletion = true);

    private sealed class ScriptedChatCompletionService : IChatCompletionService
    {
        private readonly object _sync = new();
        private readonly Queue<Func<CancellationToken, Task<ScriptedCompletion>>> _responses;
        private readonly List<bool> _structuredOutputRequests = [];
        private readonly List<object?> _responseFormats = [];
        private readonly List<int?> _maxTokenRequests = [];
        private int _callCount;

        public ScriptedChatCompletionService(params Func<CancellationToken, Task<string>>[] responses)
        {
            _responses = new Queue<Func<CancellationToken, Task<ScriptedCompletion>>>(
                responses.Select(response => new Func<CancellationToken, Task<ScriptedCompletion>>(
                    async cancellationToken => new ScriptedCompletion(
                        await response(cancellationToken),
                        CreateUsage(inputTokens: 5, outputTokens: 3, totalTokens: 8)))));
        }

        private ScriptedChatCompletionService(
            params Func<CancellationToken, Task<ScriptedCompletion>>[] responses) =>
            _responses = new Queue<Func<CancellationToken, Task<ScriptedCompletion>>>(responses);

        public static ScriptedChatCompletionService Returning(string response) =>
            ReturningWithUsage(response, new LlmTokenUsage(5, 3, 8));

        public static ScriptedChatCompletionService ReturningWithUsage(string response, LlmTokenUsage usage) =>
            new(_ => Task.FromResult(new ScriptedCompletion(
                response,
                CreateUsage(
                    checked((int)usage.InputTokens),
                    checked((int)usage.OutputTokens),
                    checked((int)usage.TotalTokens)))));

        public static ScriptedChatCompletionService ReturningWithoutUsage(string response) =>
            new(_ => Task.FromResult(new ScriptedCompletion(response, null)));

        public static ScriptedChatCompletionService ReturningWithProviderUsage(
            string response,
            int inputTokens,
            int outputTokens,
            int totalTokens) =>
            new(_ => Task.FromResult(new ScriptedCompletion(
                response,
                CreateUsage(inputTokens, outputTokens, totalTokens))));

        public IReadOnlyDictionary<string, object?> Attributes { get; } =
            new Dictionary<string, object?> { ["ModelId"] = ModelId };
        public int CallCount => Volatile.Read(ref _callCount);
        public bool[] StructuredOutputRequests
        {
            get
            {
                lock (_sync) return _structuredOutputRequests.ToArray();
            }
        }
        public object?[] ResponseFormats
        {
            get
            {
                lock (_sync) return _responseFormats.ToArray();
            }
        }
        public int?[] MaxTokenRequests
        {
            get
            {
                lock (_sync) return _maxTokenRequests.ToArray();
            }
        }

        public async Task<IReadOnlyList<ChatMessageContent>> GetChatMessageContentsAsync(
            ChatHistory chatHistory,
            PromptExecutionSettings? executionSettings = null,
            Kernel? kernel = null,
            CancellationToken cancellationToken = default)
        {
            Func<CancellationToken, Task<ScriptedCompletion>> response;
            lock (_sync)
            {
                if (_responses.Count == 0)
                    throw new InvalidOperationException("No scripted provider response remains.");
                response = _responses.Dequeue();
                var openAISettings = executionSettings as OpenAIPromptExecutionSettings;
                _structuredOutputRequests.Add(openAISettings?.ResponseFormat is not null);
                _responseFormats.Add(openAISettings?.ResponseFormat);
                _maxTokenRequests.Add(openAISettings?.MaxTokens);
            }

            Interlocked.Increment(ref _callCount);
            var scripted = await response(cancellationToken);
            if (!scripted.IncludeOpenAICompletion)
                return [new ChatMessageContent(AuthorRole.Assistant, scripted.Content)];

#pragma warning disable OPENAI001
            var completion = OpenAI.Chat.OpenAIChatModelFactory.ChatCompletion(
                id: "unit-test-completion",
                finishReason: OpenAI.Chat.ChatFinishReason.Stop,
                content: new OpenAI.Chat.ChatMessageContent(scripted.Content),
                role: OpenAI.Chat.ChatMessageRole.Assistant,
                createdAt: DateTimeOffset.UtcNow,
                model: ModelId,
                usage: scripted.Usage);
#pragma warning restore OPENAI001
            return
            [
                CreateOpenAIMessageContent(completion)
            ];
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

        private static OpenAIChatMessageContent CreateOpenAIMessageContent(
            OpenAI.Chat.ChatCompletion completion) =>
            (OpenAIChatMessageContent)Activator.CreateInstance(
                typeof(OpenAIChatMessageContent),
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic,
                binder: null,
                args: [completion, ModelId, new Dictionary<string, object>()],
                culture: null)!;

        private static OpenAI.Chat.ChatTokenUsage CreateUsage(
            int inputTokens,
            int outputTokens,
            int totalTokens) =>
            OpenAI.Chat.OpenAIChatModelFactory.ChatTokenUsage(
                outputTokenCount: outputTokens,
                inputTokenCount: inputTokens,
                totalTokenCount: totalTokens,
                outputTokenDetails: null,
                inputTokenDetails: null);
    }

    private sealed class InMemoryLlmOperationStore : ILlmOperationStore
    {
        private const string StructuredOutputUnsupportedCode = "structured_output_unsupported";
        private const int MaximumFailureClassLength = 128;
        private const int MaximumErrorCodeLength = 256;
        private const int MaximumReasonCodeLength = 256;

        private readonly object _sync = new();
        private LlmOperationSnapshot? _snapshot;
        private readonly List<LlmDispatchAttemptDefinition> _authorizedAttempts = [];
        private readonly List<string> _manualRecoveryReasons = [];
        private int _authorizeCalls;
        private int _recordRawResponseCalls;
        private int _verifyCalls;
        private int _recordRejectedCalls;
        private int _recordDefinitiveFailureCalls;
        private int _recordDefinitiveFailureWithUsageCalls;
        private int _recordIndeterminateCalls;
        private LlmTokenUsage? _lastRecordedUsage;
        private int _markManualRecoveryCalls;
        private int _allowAuthorization = 1;
        private int _authorizationDenialReasons = (int)LlmDispatchDenialReason.DispatchLimit;

        public bool IsDurable => true;
        public bool AllowAuthorization
        {
            get => Volatile.Read(ref _allowAuthorization) != 0;
            set => Volatile.Write(ref _allowAuthorization, value ? 1 : 0);
        }
        public LlmDispatchDenialReason AuthorizationDenialReasons
        {
            get => (LlmDispatchDenialReason)Volatile.Read(ref _authorizationDenialReasons);
            set => Volatile.Write(ref _authorizationDenialReasons, (int)value);
        }
        public Exception? RecordRawResponseException { get; init; }
        public bool? RecordRawResponseWasNewlySettled { get; init; }
        public bool? RecordDefinitiveFailureWithUsageWasNewlySettled { get; init; }
        public Func<AgentJournalExecutionLease, LlmOperationDefinition, LlmOperationSnapshot>? SeedFactory { get; init; }
        // Fault injection at the store interface, after the fake validates its own durable state.
        // Existing tests leave this unset; the persisted snapshot is never mutated by this hook.
        public Func<LlmOperationSnapshot, LlmOperationSnapshot>? SnapshotOnReturn { get; set; }
        public Func<CancellationToken, Task>? BeforeGetAsync { get; init; }
        public Func<CancellationToken, Task>? BeforeRecordDefinitiveFailureAsync { get; init; }

        public int AuthorizeCalls => Volatile.Read(ref _authorizeCalls);
        public int RecordRawResponseCalls => Volatile.Read(ref _recordRawResponseCalls);
        public int VerifyCalls => Volatile.Read(ref _verifyCalls);
        public int RecordRejectedCalls => Volatile.Read(ref _recordRejectedCalls);
        public int RecordDefinitiveFailureCalls => Volatile.Read(ref _recordDefinitiveFailureCalls);
        public int RecordDefinitiveFailureWithUsageCalls => Volatile.Read(ref _recordDefinitiveFailureWithUsageCalls);
        public int RecordIndeterminateCalls => Volatile.Read(ref _recordIndeterminateCalls);
        public int MarkManualRecoveryCalls => Volatile.Read(ref _markManualRecoveryCalls);
        public LlmOperationSnapshot Current
        {
            get
            {
                lock (_sync) return _snapshot ?? throw new InvalidOperationException("Operation has not been prepared.");
            }
        }
        public LlmTokenUsage? LastRecordedUsage
        {
            get
            {
                lock (_sync) return _lastRecordedUsage;
            }
        }
        public LlmDispatchAttemptDefinition[] AuthorizedAttempts
        {
            get
            {
                lock (_sync) return _authorizedAttempts.ToArray();
            }
        }
        public string[] ManualRecoveryReasons
        {
            get
            {
                lock (_sync) return _manualRecoveryReasons.ToArray();
            }
        }

        public Task<LlmOperationSnapshot> GetOrPrepareAsync(
            AgentJournalExecutionLease lease,
            LlmOperationDefinition definition,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                _snapshot ??= SeedFactory?.Invoke(lease, definition) ?? PreparedSnapshot(lease, definition);
                ValidateOperationIntegrity(lease);
                return Task.FromResult(SnapshotOnReturn?.Invoke(_snapshot) ?? _snapshot);
            }
        }

        public Task<LlmOperationSnapshot?> GetByLogicalKeyAsync(
            AgentJournalExecutionLease lease,
            string nodeKey,
            string actionKey,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (_snapshot is null ||
                    !string.Equals(_snapshot.NodeKey, nodeKey, StringComparison.Ordinal) ||
                    !string.Equals(_snapshot.ActionKey, actionKey, StringComparison.Ordinal))
                    return Task.FromResult<LlmOperationSnapshot?>(null);
                ValidateOperationIntegrity(lease);
                return Task.FromResult<LlmOperationSnapshot?>(SnapshotOnReturn?.Invoke(_snapshot) ?? _snapshot);
            }
        }

        public async Task<LlmOperationSnapshot> GetAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            CancellationToken cancellationToken = default)
        {
            if (BeforeGetAsync is not null)
                await BeforeGetAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                EnsureOperation(operationId);
                ValidateOperationIntegrity(lease);
                return SnapshotOnReturn?.Invoke(_snapshot!) ?? _snapshot!;
            }
        }

        public Task<LlmDispatchAuthorization> AuthorizeDispatchAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            LlmDispatchAttemptDefinition attempt,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(attempt);
            ValidateRequiredValue(attempt.ModelId, 256, nameof(attempt.ModelId));
            ValidateHash(attempt.RouteFingerprint, nameof(attempt.RouteFingerprint));
            ValidateHash(attempt.RequestHash, nameof(attempt.RequestHash));
            ValidateReservation(lease, attempt);
            Interlocked.Increment(ref _authorizeCalls);
            lock (_sync)
            {
                EnsureOperation(operationId);
                ValidateOperationIntegrity(lease);
                var operation = _snapshot!;
                if (operation.Status is LlmOperationStatus.Verified or LlmOperationStatus.Failed or LlmOperationStatus.ManualRecovery)
                {
                    throw new DurableOperationDeterminismException(
                        $"Durable LLM operation {operationId} is terminal ({operation.Status}) and cannot authorize another dispatch.");
                }

                var latest = operation.LatestDispatch;
                if (latest?.Status is LlmDispatchStatus.Authorized or LlmDispatchStatus.Indeterminate)
                {
                    throw new DurableOperationUnknownDispatchException(
                        $"Durable LLM operation {operationId} dispatch {latest.DispatchNo} has no safely replayable provider outcome.");
                }
                if (latest?.Status is LlmDispatchStatus.RawObserved or LlmDispatchStatus.Accepted)
                {
                    throw new DurableOperationIntegrityException(
                        $"Durable LLM operation {operationId} cannot authorize while dispatch {latest.DispatchNo} is {latest.Status}.");
                }
                if (latest?.Status == LlmDispatchStatus.DefinitiveFailure &&
                    !string.Equals(latest.ErrorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal))
                {
                    throw new DurableOperationIntegrityException(
                        $"Durable LLM operation {operationId} remained nonterminal after an ordinary definitive failure.");
                }

                EnsureDispatchRoute(operation, attempt);
                if (!AllowAuthorization || operation.AuthorizedDispatches >= lease.MaxLlmDispatches)
                {
                    var denialReasons = AllowAuthorization
                        ? LlmDispatchDenialReason.DispatchLimit
                        : AuthorizationDenialReasons;
                    return Task.FromResult(new LlmDispatchAuthorization(
                        false,
                        0,
                        operation.AuthorizedDispatches,
                        lease.MaxLlmDispatches,
                        denialReasons));
                }

                var dispatchNo = checked(operation.AuthorizedDispatches + 1);
                var dispatch = new LlmDispatchSnapshot(
                    dispatchNo,
                    LlmDispatchStatus.Authorized,
                    attempt.ModelId,
                    attempt.RouteFingerprint,
                    attempt.StructuredOutput,
                    attempt.RequestHash,
                    null,
                    null,
                    null,
                    null,
                    attempt.ReservedInputTokens,
                    attempt.ReservedOutputTokens,
                    attempt.ReservedTotalTokens,
                    LlmTokenAccountingState.Held,
                    null,
                    null,
                    null);
                _authorizedAttempts.Add(attempt);
                _snapshot = operation with
                {
                    Status = LlmOperationStatus.Dispatched,
                    AuthorizedDispatches = dispatchNo,
                    Dispatches = [.. operation.Dispatches, dispatch]
                };
                return Task.FromResult(new LlmDispatchAuthorization(
                    true,
                    dispatchNo,
                    dispatchNo,
                    lease.MaxLlmDispatches));
            }
        }

        public Task<LlmOperationSettlementResult> RecordRawResponseAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            int dispatchNo,
            string rawResponse,
            string rawResponseHash,
            LlmTokenUsage usage,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateDispatchNo(dispatchNo);
            ArgumentNullException.ThrowIfNull(rawResponse);
            ArgumentNullException.ThrowIfNull(usage);
            ValidateHash(rawResponseHash, nameof(rawResponseHash));
            EnsurePayloadHash(rawResponse, rawResponseHash, "raw response");
            Interlocked.Increment(ref _recordRawResponseCalls);
            if (RecordRawResponseException is not null)
                throw RecordRawResponseException;
            lock (_sync)
            {
                EnsureOperation(operationId);
                ValidateOperationIntegrity(lease);
                var dispatch = RequireDispatch(operationId, dispatchNo);
                ValidateUsageWithinReservation(dispatch, usage);
                if (dispatch.Status is LlmDispatchStatus.RawObserved or LlmDispatchStatus.Accepted or LlmDispatchStatus.Rejected)
                {
                    EnsureSameRawObservation(dispatch, rawResponse, rawResponseHash, usage);
                    _lastRecordedUsage = usage;
                    return Task.FromResult(new LlmOperationSettlementResult(_snapshot!, false));
                }
                if (dispatch.Status != LlmDispatchStatus.Authorized)
                {
                    throw new DurableOperationDeterminismException(
                        $"Dispatch {dispatchNo} is {dispatch.Status} and cannot acquire a raw response.");
                }

                EnsureNonterminal("record a raw response");
                EnsureLatestDispatch(dispatchNo);
                var snapshot = UpdateDispatch(
                    dispatchNo,
                    current => current with
                    {
                        Status = LlmDispatchStatus.RawObserved,
                        RawResponse = rawResponse,
                        RawResponseHash = rawResponseHash,
                        TokenAccountingState = LlmTokenAccountingState.Settled,
                        InputTokens = usage.InputTokens,
                        OutputTokens = usage.OutputTokens,
                        TotalTokens = usage.TotalTokens
                    },
                    LlmOperationStatus.RawObserved);
                _lastRecordedUsage = usage;
                return Task.FromResult(new LlmOperationSettlementResult(
                    snapshot,
                    RecordRawResponseWasNewlySettled ?? true));
            }
        }

        public Task<LlmOperationSnapshot> RecordRejectedAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            int dispatchNo,
            string failureClass,
            string errorCode,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateFailure(dispatchNo, failureClass, errorCode);
            Interlocked.Increment(ref _recordRejectedCalls);
            lock (_sync)
            {
                return Task.FromResult(RecordFailure(
                    lease, operationId, dispatchNo, failureClass, errorCode, LlmDispatchStatus.Rejected));
            }
        }

        public async Task<LlmOperationSnapshot> RecordDefinitiveFailureAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            int dispatchNo,
            string failureClass,
            string errorCode,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateFailure(dispatchNo, failureClass, errorCode);
            Interlocked.Increment(ref _recordDefinitiveFailureCalls);
            if (BeforeRecordDefinitiveFailureAsync is not null)
                await BeforeRecordDefinitiveFailureAsync(cancellationToken);
            lock (_sync)
            {
                return RecordFailure(
                    lease, operationId, dispatchNo, failureClass, errorCode, LlmDispatchStatus.DefinitiveFailure);
            }
        }

        public async Task<LlmOperationSettlementResult> RecordDefinitiveFailureWithUsageAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            int dispatchNo,
            string failureClass,
            string errorCode,
            LlmTokenUsage usage,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateFailure(dispatchNo, failureClass, errorCode);
            ArgumentNullException.ThrowIfNull(usage);
            Interlocked.Increment(ref _recordDefinitiveFailureWithUsageCalls);
            if (BeforeRecordDefinitiveFailureAsync is not null)
                await BeforeRecordDefinitiveFailureAsync(cancellationToken);
            lock (_sync)
            {
                var snapshot = RecordFailure(
                    lease,
                    operationId,
                    dispatchNo,
                    failureClass,
                    errorCode,
                    LlmDispatchStatus.DefinitiveFailure,
                    usage);
                _lastRecordedUsage = usage;
                return new LlmOperationSettlementResult(
                    snapshot,
                    RecordDefinitiveFailureWithUsageWasNewlySettled ?? true);
            }
        }

        public Task<LlmOperationSnapshot> RecordIndeterminateAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            int dispatchNo,
            string failureClass,
            string errorCode,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateFailure(dispatchNo, failureClass, errorCode);
            Interlocked.Increment(ref _recordIndeterminateCalls);
            lock (_sync)
            {
                return Task.FromResult(RecordFailure(
                    lease, operationId, dispatchNo, failureClass, errorCode, LlmDispatchStatus.Indeterminate));
            }
        }

        public Task<LlmOperationSnapshot> VerifyAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            int dispatchNo,
            string parsedResponse,
            string parsedResponseHash,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateDispatchNo(dispatchNo);
            ArgumentNullException.ThrowIfNull(parsedResponse);
            ValidateHash(parsedResponseHash, nameof(parsedResponseHash));
            EnsurePayloadHash(parsedResponse, parsedResponseHash, "verified canonical response");
            EnsureCanonicalJson(parsedResponse);
            Interlocked.Increment(ref _verifyCalls);
            lock (_sync)
            {
                EnsureOperation(operationId);
                ValidateOperationIntegrity(lease);
                var operation = _snapshot!;
                var dispatch = RequireDispatch(operationId, dispatchNo);
                if (operation.Status == LlmOperationStatus.Verified)
                {
                    if (operation.WinnerDispatchNo == dispatchNo &&
                        dispatch.Status == LlmDispatchStatus.Accepted &&
                        string.Equals(operation.ParsedResponse, parsedResponse, StringComparison.Ordinal) &&
                        string.Equals(operation.ParsedResponseHash, parsedResponseHash, StringComparison.Ordinal))
                        return Task.FromResult(operation);

                    throw new DurableOperationDeterminismException(
                        $"Verified durable LLM operation {operationId} cannot change its winning dispatch or canonical response.");
                }

                EnsureNonterminal("verify a response");
                if (dispatch.Status != LlmDispatchStatus.RawObserved)
                {
                    throw new DurableOperationDeterminismException(
                        $"Dispatch {dispatchNo} is {dispatch.Status}; only RawObserved can be verified.");
                }
                EnsureLatestDispatch(dispatchNo);

                var dispatches = operation.Dispatches.Select(current =>
                    current.DispatchNo == dispatchNo
                        ? current with { Status = LlmDispatchStatus.Accepted }
                        : current).ToArray();
                _snapshot = operation with
                {
                    Status = LlmOperationStatus.Verified,
                    WinnerDispatchNo = dispatchNo,
                    ParsedResponse = parsedResponse,
                    ParsedResponseHash = parsedResponseHash,
                    Dispatches = dispatches
                };
                return Task.FromResult(_snapshot);
            }
        }

        public Task<LlmOperationSnapshot> MarkManualRecoveryAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string reasonCode,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateRequiredValue(reasonCode, MaximumReasonCodeLength, nameof(reasonCode));
            Interlocked.Increment(ref _markManualRecoveryCalls);
            lock (_sync)
            {
                EnsureOperation(operationId);
                ValidateOperationIntegrity(lease);
                var operation = _snapshot!;
                if (operation.Status == LlmOperationStatus.ManualRecovery)
                {
                    if (_manualRecoveryReasons.Count != 1)
                    {
                        throw new DurableOperationIntegrityException(
                            $"Durable LLM operation {operationId} is in ManualRecovery without one frozen reason.");
                    }
                    if (string.Equals(_manualRecoveryReasons[0], reasonCode, StringComparison.Ordinal))
                        return Task.FromResult(operation);
                    throw new DurableOperationDeterminismException(
                        $"Durable LLM operation {operationId} manual-recovery reason is already frozen.");
                }
                if (operation.Status is LlmOperationStatus.Verified or LlmOperationStatus.Failed)
                {
                    throw new DurableOperationDeterminismException(
                        $"Terminal durable LLM operation {operationId} cannot switch from {operation.Status} to ManualRecovery.");
                }
                if (_manualRecoveryReasons.Count != 0)
                {
                    throw new DurableOperationIntegrityException(
                        $"Durable LLM operation {operationId} has a manual-recovery reason while not quarantined.");
                }

                _manualRecoveryReasons.Add(reasonCode);
                _snapshot = operation with { Status = LlmOperationStatus.ManualRecovery };
                return Task.FromResult(_snapshot);
            }
        }

        private LlmOperationSnapshot RecordFailure(
            AgentJournalExecutionLease lease,
            Guid operationId,
            int dispatchNo,
            string failureClass,
            string errorCode,
            LlmDispatchStatus targetStatus,
            LlmTokenUsage? usage = null)
        {
            EnsureOperation(operationId);
            ValidateOperationIntegrity(lease);
            var dispatch = RequireDispatch(operationId, dispatchNo);
            if (usage is not null)
                ValidateUsageWithinReservation(dispatch, usage);
            if (dispatch.Status == targetStatus)
            {
                if (string.Equals(dispatch.FailureClass, failureClass, StringComparison.Ordinal) &&
                    string.Equals(dispatch.ErrorCode, errorCode, StringComparison.Ordinal))
                {
                    EnsureSameFailureAccounting(dispatch, targetStatus, usage);
                    return _snapshot!;
                }
                throw new DurableOperationDeterminismException(
                    $"Dispatch {dispatchNo} {targetStatus} observation is already frozen with different failure data.");
            }

            EnsureNonterminal($"record {targetStatus}");
            EnsureLatestDispatch(dispatchNo);
            var requiredSource = targetStatus == LlmDispatchStatus.Rejected
                ? LlmDispatchStatus.RawObserved
                : LlmDispatchStatus.Authorized;
            if (dispatch.Status != requiredSource)
            {
                throw new DurableOperationDeterminismException(
                    $"Dispatch {dispatchNo} is {dispatch.Status}; {targetStatus} requires {requiredSource}.");
            }

            var structuredOutputFallback = targetStatus == LlmDispatchStatus.DefinitiveFailure &&
                string.Equals(errorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal);
            if (structuredOutputFallback && (!_snapshot!.StructuredOutput || !dispatch.StructuredOutput))
            {
                throw new DurableOperationDeterminismException(
                    "structured_output_unsupported may only be recorded for a structured-output dispatch.");
            }

            var operationStatus = targetStatus == LlmDispatchStatus.DefinitiveFailure && !structuredOutputFallback
                ? LlmOperationStatus.Failed
                : LlmOperationStatus.Dispatched;
            return UpdateDispatch(
                dispatchNo,
                current => current with
                {
                    Status = targetStatus,
                    FailureClass = failureClass,
                    ErrorCode = errorCode,
                    TokenAccountingState = targetStatus switch
                    {
                        LlmDispatchStatus.DefinitiveFailure when usage is not null => LlmTokenAccountingState.Settled,
                        LlmDispatchStatus.DefinitiveFailure => current.TokenAccountingState,
                        _ => current.TokenAccountingState
                    },
                    InputTokens = usage?.InputTokens ?? current.InputTokens,
                    OutputTokens = usage?.OutputTokens ?? current.OutputTokens,
                    TotalTokens = usage?.TotalTokens ?? current.TotalTokens
                },
                operationStatus);
        }

        private LlmOperationSnapshot UpdateDispatch(
            int dispatchNo,
            Func<LlmDispatchSnapshot, LlmDispatchSnapshot> update,
            LlmOperationStatus operationStatus)
        {
            var found = false;
            var dispatches = _snapshot!.Dispatches.Select(dispatch =>
            {
                if (dispatch.DispatchNo != dispatchNo) return dispatch;
                found = true;
                return update(dispatch);
            }).ToArray();
            if (!found)
            {
                throw new DurableOperationUnknownDispatchException(
                    $"Durable LLM operation {_snapshot.OperationId} has no dispatch {dispatchNo}.");
            }
            _snapshot = _snapshot with { Status = operationStatus, Dispatches = dispatches };
            return _snapshot;
        }

        private void ValidateOperationIntegrity(AgentJournalExecutionLease lease)
        {
            var operation = _snapshot ?? throw new DurableOperationIntegrityException("Operation has not been prepared.");
            if (operation.RunAttemptId != lease.RunAttemptId)
            {
                throw new DurableOperationIntegrityException(
                    $"Durable LLM operation {operation.OperationId} belongs to run attempt {operation.RunAttemptId}, not {lease.RunAttemptId}.");
            }
            if (!Enum.IsDefined(operation.Status))
                throw Integrity(operation, "contains an unknown operation status");
            EnsurePersistedHash(operation, operation.InputHash, nameof(operation.InputHash));
            EnsurePersistedHash(operation, operation.RouteFingerprint, nameof(operation.RouteFingerprint));
            if (operation.AuthorizedDispatches < 0)
                throw Integrity(operation, "contains an invalid dispatch count");
            if (operation.Dispatches.Count != operation.AuthorizedDispatches)
                throw Integrity(operation, "authorized dispatch count does not match physical dispatch rows");

            var fallbackSeen = false;
            for (var index = 0; index < operation.Dispatches.Count; index++)
            {
                var dispatch = operation.Dispatches[index];
                if (dispatch.DispatchNo != index + 1 || !Enum.IsDefined(dispatch.Status))
                    throw Integrity(operation, "contains a non-contiguous or unknown dispatch sequence");
                if (!string.Equals(dispatch.ModelId, operation.RouteModelId, StringComparison.Ordinal) ||
                    !string.Equals(dispatch.RouteFingerprint, operation.RouteFingerprint, StringComparison.Ordinal))
                    throw Integrity(operation, $"dispatch {dispatch.DispatchNo} changed the frozen route");
                EnsurePersistedHash(operation, dispatch.RouteFingerprint, $"dispatch {dispatch.DispatchNo} RouteFingerprint");
                EnsurePersistedHash(operation, dispatch.RequestHash, $"dispatch {dispatch.DispatchNo} RequestHash");
                ValidateTokenAccounting(operation, dispatch, lease);

                var expectedStructuredOutput = operation.StructuredOutput && !fallbackSeen;
                if (dispatch.StructuredOutput != expectedStructuredOutput)
                    throw Integrity(operation, $"dispatch {dispatch.DispatchNo} violates structured-output evolution");

                var hasRawResponse = dispatch.RawResponse is not null;
                var hasRawHash = dispatch.RawResponseHash is not null;
                if (hasRawResponse != hasRawHash)
                    throw Integrity(operation, $"dispatch {dispatch.DispatchNo} has incomplete raw evidence");
                var hasFailureClass = !string.IsNullOrWhiteSpace(dispatch.FailureClass);
                var hasErrorCode = !string.IsNullOrWhiteSpace(dispatch.ErrorCode);
                if (hasFailureClass != hasErrorCode)
                    throw Integrity(operation, $"dispatch {dispatch.DispatchNo} has incomplete failure evidence");
                var hasRaw = hasRawResponse && hasRawHash;
                var hasFailure = hasFailureClass && hasErrorCode;
                switch (dispatch.Status)
                {
                    case LlmDispatchStatus.Authorized:
                        if (hasRaw || hasFailure)
                            throw Integrity(operation, $"authorized dispatch {dispatch.DispatchNo} contains an observation");
                        break;
                    case LlmDispatchStatus.RawObserved:
                    case LlmDispatchStatus.Accepted:
                        if (!hasRaw || hasFailure)
                            throw Integrity(operation, $"dispatch {dispatch.DispatchNo} has an invalid raw observation");
                        ValidateRawPayload(operation, dispatch);
                        break;
                    case LlmDispatchStatus.Rejected:
                        if (!hasRaw || !hasFailure)
                            throw Integrity(operation, $"rejected dispatch {dispatch.DispatchNo} has incomplete evidence");
                        ValidateRawPayload(operation, dispatch);
                        break;
                    case LlmDispatchStatus.DefinitiveFailure:
                    case LlmDispatchStatus.Indeterminate:
                        if (hasRaw || !hasFailure)
                            throw Integrity(operation, $"dispatch {dispatch.DispatchNo} has invalid failure evidence");
                        break;
                }

                if (string.Equals(dispatch.ErrorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal))
                {
                    if (dispatch.Status != LlmDispatchStatus.DefinitiveFailure || !dispatch.StructuredOutput || fallbackSeen)
                        throw Integrity(operation, "contains an invalid structured-output fallback marker");
                    fallbackSeen = true;
                }

                if (index < operation.Dispatches.Count - 1 &&
                    dispatch.Status != LlmDispatchStatus.Rejected &&
                    !(dispatch.Status == LlmDispatchStatus.DefinitiveFailure &&
                      string.Equals(dispatch.ErrorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal)))
                {
                    throw Integrity(operation, $"dispatch {dispatch.DispatchNo} is nonterminal but is followed by another dispatch");
                }
            }

            if (operation.AuthorizedDispatches == 0)
            {
                if (operation.Status is not (LlmOperationStatus.Prepared or LlmOperationStatus.ManualRecovery))
                    throw Integrity(operation, "has no dispatch but is neither Prepared nor ManualRecovery");
            }
            else if (operation.Status == LlmOperationStatus.Prepared)
            {
                throw Integrity(operation, "is Prepared after a physical dispatch was authorized");
            }

            var acceptedDispatches = operation.Dispatches.Count(dispatch => dispatch.Status == LlmDispatchStatus.Accepted);
            if (operation.Status == LlmOperationStatus.Verified)
            {
                if (operation.WinnerDispatchNo is null || operation.ParsedResponse is null || operation.ParsedResponseHash is null)
                    throw Integrity(operation, "is Verified without a complete canonical result");
                if (operation.WinnerDispatchNo <= 0 || operation.WinnerDispatchNo > operation.Dispatches.Count ||
                    operation.Dispatches[operation.WinnerDispatchNo.Value - 1].Status != LlmDispatchStatus.Accepted)
                    throw Integrity(operation, "has an invalid winning dispatch");
                if (acceptedDispatches != 1)
                    throw Integrity(operation, "does not have exactly one accepted dispatch");
                EnsurePersistedHash(operation, operation.ParsedResponseHash, nameof(operation.ParsedResponseHash));
                if (!string.Equals(Hash(operation.ParsedResponse), operation.ParsedResponseHash, StringComparison.Ordinal))
                    throw Integrity(operation, "parsed response hash does not match its payload");
                EnsureCanonicalPersistedJson(operation, operation.ParsedResponse);
            }
            else
            {
                if (operation.WinnerDispatchNo is not null || operation.ParsedResponse is not null || operation.ParsedResponseHash is not null)
                    throw Integrity(operation, "contains a verified result while not Verified");
                if (acceptedDispatches != 0)
                    throw Integrity(operation, "contains an accepted dispatch while the operation is not Verified");
            }

            if (operation.Status != LlmOperationStatus.ManualRecovery && _manualRecoveryReasons.Count != 0)
                throw Integrity(operation, "contains a manual-recovery reason while not quarantined");
            if (_manualRecoveryReasons.Count > 1)
                throw Integrity(operation, "contains multiple manual-recovery reasons");

            var latest = operation.LatestDispatch;
            if (operation.Status == LlmOperationStatus.RawObserved && latest?.Status != LlmDispatchStatus.RawObserved)
                throw Integrity(operation, "RawObserved status does not match the latest dispatch");
            if (operation.Status == LlmOperationStatus.Dispatched &&
                (latest?.Status is not (LlmDispatchStatus.Authorized or LlmDispatchStatus.Rejected or
                     LlmDispatchStatus.DefinitiveFailure or LlmDispatchStatus.Indeterminate) ||
                 latest.Status == LlmDispatchStatus.DefinitiveFailure &&
                 !string.Equals(latest.ErrorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal)))
                throw Integrity(operation, "Dispatched status does not match a replayable or unknown latest dispatch");
            if (operation.Status == LlmOperationStatus.Verified && latest?.Status != LlmDispatchStatus.Accepted)
                throw Integrity(operation, "Verified status does not match the latest dispatch");
            if (operation.Status == LlmOperationStatus.Failed &&
                (latest?.Status != LlmDispatchStatus.DefinitiveFailure ||
                 string.Equals(latest.ErrorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal)))
                throw Integrity(operation, "Failed status does not match an ordinary definitive failure");
        }

        private static void EnsureDispatchRoute(
            LlmOperationSnapshot operation,
            LlmDispatchAttemptDefinition attempt)
        {
            if (!string.Equals(operation.RouteModelId, attempt.ModelId, StringComparison.Ordinal) ||
                !string.Equals(operation.RouteFingerprint, attempt.RouteFingerprint, StringComparison.Ordinal))
            {
                throw new DurableOperationDeterminismException(
                    $"Durable LLM operation {operation.OperationId} attempted to change its frozen route.");
            }

            var fallbackAuthorized = operation.Dispatches.Any(dispatch =>
                dispatch.Status == LlmDispatchStatus.DefinitiveFailure &&
                string.Equals(dispatch.ErrorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal));
            var expectedStructuredOutput = operation.StructuredOutput && !fallbackAuthorized;
            if (attempt.StructuredOutput != expectedStructuredOutput)
            {
                throw new DurableOperationDeterminismException(
                    fallbackAuthorized
                        ? "After structured_output_unsupported, durable LLM dispatches must remain non-structured."
                        : "A durable LLM dispatch cannot change the frozen structured-output policy.");
            }
        }

        private LlmDispatchSnapshot RequireDispatch(Guid operationId, int dispatchNo) =>
            _snapshot!.Dispatches.FirstOrDefault(dispatch => dispatch.DispatchNo == dispatchNo)
            ?? throw new DurableOperationUnknownDispatchException(
                $"Durable LLM operation {operationId} has no dispatch {dispatchNo}.");

        private void EnsureNonterminal(string action)
        {
            if (_snapshot!.Status is LlmOperationStatus.Verified or LlmOperationStatus.Failed or LlmOperationStatus.ManualRecovery)
            {
                throw new DurableOperationDeterminismException(
                    $"Terminal durable LLM operation {_snapshot.OperationId} cannot {action} from {_snapshot.Status}.");
            }
        }

        private void EnsureLatestDispatch(int dispatchNo)
        {
            if (dispatchNo != _snapshot!.AuthorizedDispatches)
            {
                throw new DurableOperationDeterminismException(
                    $"Dispatch {dispatchNo} is not the latest authorized dispatch for operation {_snapshot.OperationId}.");
            }
        }

        private static void EnsureSameRawObservation(
            LlmDispatchSnapshot dispatch,
            string rawResponse,
            string rawResponseHash,
            LlmTokenUsage usage)
        {
            if (!string.Equals(dispatch.RawResponse, rawResponse, StringComparison.Ordinal) ||
                !string.Equals(dispatch.RawResponseHash, rawResponseHash, StringComparison.Ordinal) ||
                dispatch.TokenAccountingState != LlmTokenAccountingState.Settled ||
                dispatch.InputTokens != usage.InputTokens ||
                dispatch.OutputTokens != usage.OutputTokens ||
                dispatch.TotalTokens != usage.TotalTokens)
            {
                throw new DurableOperationDeterminismException(
                    $"Dispatch {dispatch.DispatchNo} raw response observation is already frozen with different bytes or token usage.");
            }
        }

        private static void EnsureSameFailureAccounting(
            LlmDispatchSnapshot dispatch,
            LlmDispatchStatus targetStatus,
            LlmTokenUsage? usage)
        {
            var matches = targetStatus switch
            {
                LlmDispatchStatus.DefinitiveFailure when usage is not null =>
                    dispatch.TokenAccountingState == LlmTokenAccountingState.Settled &&
                    dispatch.InputTokens == usage.InputTokens &&
                    dispatch.OutputTokens == usage.OutputTokens &&
                    dispatch.TotalTokens == usage.TotalTokens,
                LlmDispatchStatus.DefinitiveFailure =>
                    dispatch.TokenAccountingState == LlmTokenAccountingState.Held &&
                    dispatch.InputTokens is null &&
                    dispatch.OutputTokens is null &&
                    dispatch.TotalTokens is null,
                LlmDispatchStatus.Indeterminate => dispatch.TokenAccountingState == LlmTokenAccountingState.Held,
                LlmDispatchStatus.Rejected => dispatch.TokenAccountingState == LlmTokenAccountingState.Settled,
                _ => true
            };
            if (!matches)
            {
                throw new DurableOperationDeterminismException(
                    $"Dispatch {dispatch.DispatchNo} {targetStatus} token accounting is already frozen differently.");
            }
        }

        private static void ValidateReservation(
            AgentJournalExecutionLease lease,
            LlmDispatchAttemptDefinition attempt)
        {
            if (attempt.ReservedInputTokens <= 0 ||
                attempt.ReservedOutputTokens <= 0 ||
                attempt.ReservedTotalTokens <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(attempt), "LLM token reservations must be positive.");
            }

            long expectedTotal;
            try
            {
                expectedTotal = checked(attempt.ReservedInputTokens + attempt.ReservedOutputTokens);
            }
            catch (OverflowException exception)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(attempt),
                    attempt,
                    $"LLM token reservations overflow their combined total: {exception.Message}");
            }

            if (attempt.ReservedTotalTokens != expectedTotal)
            {
                throw new ArgumentException(
                    "LLM total token reservation must equal input plus output reservation.",
                    nameof(attempt));
            }
            if (attempt.ReservedInputTokens > lease.MaxLlmInputTokens ||
                attempt.ReservedOutputTokens > lease.MaxLlmOutputTokens ||
                attempt.ReservedTotalTokens > lease.MaxLlmTotalTokens)
            {
                throw new ArgumentOutOfRangeException(nameof(attempt), "LLM token reservation exceeds the execution lease ceiling.");
            }
        }

        private static void ValidateUsageWithinReservation(
            LlmDispatchSnapshot dispatch,
            LlmTokenUsage usage)
        {
            if (usage.InputTokens > dispatch.ReservedInputTokens ||
                usage.OutputTokens > dispatch.ReservedOutputTokens ||
                usage.TotalTokens > dispatch.ReservedTotalTokens)
            {
                throw new DurableOperationDeterminismException(
                    $"Dispatch {dispatch.DispatchNo} token usage exceeds its frozen reservation.");
            }
        }

        private static void ValidateTokenAccounting(
            LlmOperationSnapshot operation,
            LlmDispatchSnapshot dispatch,
            AgentJournalExecutionLease lease)
        {
            if (dispatch.ReservedInputTokens <= 0 ||
                dispatch.ReservedOutputTokens <= 0 ||
                dispatch.ReservedTotalTokens <= 0)
            {
                throw Integrity(operation, $"dispatch {dispatch.DispatchNo} contains a non-positive token reservation");
            }

            long expectedReservationTotal;
            try
            {
                expectedReservationTotal = checked(dispatch.ReservedInputTokens + dispatch.ReservedOutputTokens);
            }
            catch (OverflowException exception)
            {
                throw Integrity(operation, $"dispatch {dispatch.DispatchNo} token reservation overflows", exception);
            }
            if (dispatch.ReservedTotalTokens != expectedReservationTotal)
                throw Integrity(operation, $"dispatch {dispatch.DispatchNo} token reservation total is inconsistent");
            if (dispatch.ReservedInputTokens > lease.MaxLlmInputTokens ||
                dispatch.ReservedOutputTokens > lease.MaxLlmOutputTokens ||
                dispatch.ReservedTotalTokens > lease.MaxLlmTotalTokens)
                throw Integrity(operation, $"dispatch {dispatch.DispatchNo} token reservation exceeds the execution lease ceiling");

            if (dispatch.TokenAccountingState is null || !Enum.IsDefined(dispatch.TokenAccountingState.Value))
                throw Integrity(operation, $"dispatch {dispatch.DispatchNo} has an unknown token accounting state");

            var hasInput = dispatch.InputTokens is not null;
            var hasOutput = dispatch.OutputTokens is not null;
            var hasTotal = dispatch.TotalTokens is not null;
            if (hasInput != hasOutput || hasInput != hasTotal)
                throw Integrity(operation, $"dispatch {dispatch.DispatchNo} has incomplete actual token usage");

            switch (dispatch.TokenAccountingState.Value)
            {
                case LlmTokenAccountingState.Held:
                    if (hasInput)
                        throw Integrity(operation, $"dispatch {dispatch.DispatchNo} has actual usage while tokens are not settled");
                    break;
                case LlmTokenAccountingState.Released:
                    throw Integrity(operation, $"dispatch {dispatch.DispatchNo} uses recovery-only token accounting state in the runtime-store fixture");
                case LlmTokenAccountingState.Settled:
                    if (!hasInput)
                        throw Integrity(operation, $"dispatch {dispatch.DispatchNo} is settled without actual token usage");
                    LlmTokenUsage usage;
                    try
                    {
                        usage = new LlmTokenUsage(
                            dispatch.InputTokens!.Value,
                            dispatch.OutputTokens!.Value,
                            dispatch.TotalTokens!.Value);
                    }
                    catch (Exception exception) when (exception is ArgumentException or OverflowException)
                    {
                        throw Integrity(operation, $"dispatch {dispatch.DispatchNo} has invalid actual token usage", exception);
                    }
                    if (usage.InputTokens > dispatch.ReservedInputTokens ||
                        usage.OutputTokens > dispatch.ReservedOutputTokens ||
                        usage.TotalTokens > dispatch.ReservedTotalTokens)
                        throw Integrity(operation, $"dispatch {dispatch.DispatchNo} actual token usage exceeds its reservation");
                    break;
            }

            var stateMatchesStatus = dispatch.Status switch
            {
                LlmDispatchStatus.Authorized or LlmDispatchStatus.Indeterminate =>
                    dispatch.TokenAccountingState == LlmTokenAccountingState.Held,
                LlmDispatchStatus.RawObserved or LlmDispatchStatus.Accepted or LlmDispatchStatus.Rejected =>
                    dispatch.TokenAccountingState == LlmTokenAccountingState.Settled,
                LlmDispatchStatus.DefinitiveFailure =>
                    dispatch.TokenAccountingState is LlmTokenAccountingState.Held or LlmTokenAccountingState.Settled,
                _ => false
            };
            if (!stateMatchesStatus)
                throw Integrity(operation, $"dispatch {dispatch.DispatchNo} token accounting state does not match its status");
        }

        private static void ValidateRawPayload(
            LlmOperationSnapshot operation,
            LlmDispatchSnapshot dispatch)
        {
            EnsurePersistedHash(operation, dispatch.RawResponseHash, $"dispatch {dispatch.DispatchNo} RawResponseHash");
            if (!string.Equals(Hash(dispatch.RawResponse!), dispatch.RawResponseHash, StringComparison.Ordinal))
                throw Integrity(operation, $"dispatch {dispatch.DispatchNo} raw response hash does not match its payload");
        }

        private static void EnsureCanonicalPersistedJson(LlmOperationSnapshot operation, string value)
        {
            try
            {
                EnsureCanonicalJson(value);
            }
            catch (DurableOperationDeterminismException exception)
            {
                throw Integrity(operation, "parsed response is not canonical JSON", exception);
            }
        }

        private static void EnsureCanonicalJson(string value)
        {
            try
            {
                using var document = JsonDocument.Parse(value);
                if (document.RootElement.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    throw new DurableOperationDeterminismException("Verified canonical JSON cannot be null or undefined.");
                var canonical = CanonicalJsonV1.Serialize(document.RootElement);
                if (!string.Equals(canonical, value, StringComparison.Ordinal))
                {
                    throw new DurableOperationDeterminismException(
                        $"Verified response is not canonical under {CanonicalJsonV1.VersionName}.");
                }
            }
            catch (JsonException exception)
            {
                throw new DurableOperationDeterminismException("Verified response is not valid JSON.", exception);
            }
        }

        private static void EnsurePayloadHash(string payload, string suppliedHash, string description)
        {
            if (!string.Equals(Hash(payload), suppliedHash, StringComparison.Ordinal))
            {
                throw new DurableOperationDeterminismException(
                    $"The supplied {description} hash does not match the UTF-8 payload bytes.");
            }
        }

        private static void ValidateFailure(int dispatchNo, string failureClass, string errorCode)
        {
            ValidateDispatchNo(dispatchNo);
            ValidateRequiredValue(failureClass, MaximumFailureClassLength, nameof(failureClass));
            ValidateRequiredValue(errorCode, MaximumErrorCodeLength, nameof(errorCode));
        }

        private static void ValidateDispatchNo(int dispatchNo)
        {
            if (dispatchNo <= 0)
                throw new ArgumentOutOfRangeException(nameof(dispatchNo), "Dispatch number must be positive.");
        }

        private static void ValidateRequiredValue(string value, int maximumLength, string parameterName)
        {
            ArgumentNullException.ThrowIfNull(value, parameterName);
            if (string.IsNullOrWhiteSpace(value) || value.Length > maximumLength)
            {
                throw new ArgumentException(
                    $"A durable LLM value must be non-empty and no longer than {maximumLength} characters.",
                    parameterName);
            }
        }

        private static void ValidateHash(string value, string parameterName)
        {
            ArgumentNullException.ThrowIfNull(value, parameterName);
            if (!IsHash(value))
            {
                throw new ArgumentException(
                    "A durable LLM SHA-256 value must contain exactly 64 lower-case hexadecimal characters.",
                    parameterName);
            }
        }

        private static void EnsurePersistedHash(
            LlmOperationSnapshot operation,
            string? value,
            string field)
        {
            if (value is null || !IsHash(value))
                throw Integrity(operation, $"contains an invalid {field}");
        }

        private static bool IsHash(string value)
        {
            if (value.Length != 64) return false;
            foreach (var character in value)
            {
                if (!((character >= '0' && character <= '9') ||
                      (character >= 'a' && character <= 'f')))
                    return false;
            }
            return true;
        }

        private static DurableOperationIntegrityException Integrity(
            LlmOperationSnapshot operation,
            string message,
            Exception? innerException = null) =>
            new($"Durable LLM operation {operation.OperationId} {message}.", innerException);

        private void EnsureOperation(Guid operationId)
        {
            if (_snapshot is null || _snapshot.OperationId != operationId)
                throw new DurableOperationIntegrityException($"Operation {operationId} is not prepared.");
        }
    }
}

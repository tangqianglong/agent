using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed partial class DurableCommandExecutorTests
{
    private static readonly string[] ReceiptStructureFields =
    [
        "schemaVersion", "operationId", "inputHash", "workspaceId", "workspaceGeneration",
        "status", "fileName", "arguments", "exitCode", "standardOutput", "standardError",
        "durationTicks", "totalTests", "passedTests", "failedTests", "skippedTests"
    ];

    private static readonly string[] ReceiptStructureNullableFields =
        ["exitCode", "totalTests", "passedTests", "failedTests", "skippedTests"];

    public static IEnumerable<object[]> ReceiptStructureMalformedCases()
    {
        foreach (var state in new[] { DurableOperationStatus.Observed, DurableOperationStatus.Verified })
        {
            foreach (var field in ReceiptStructureFields)
            {
                foreach (var mutation in new[] { "omitted", "miscased", "duplicate", "wrong-type" })
                    yield return [state, field, mutation];
                if (!ReceiptStructureNullableFields.Contains(field))
                    yield return [state, field, "null"];
            }

            foreach (var field in new[]
            {
                "schemaVersion", "status", "exitCode", "durationTicks",
                "totalTests", "passedTests", "failedTests", "skippedTests"
            })
                yield return [state, field, "quoted-number"];

            foreach (var mutation in new[]
            {
                "unknown", "escaped-duplicate", "null-root", "array-root", "string-root",
                "trailing-comma", "comment", "conflicting-duplicate-first", "conflicting-duplicate-last"
            })
                yield return [state, "status", mutation];
        }
    }

    [Theory]
    [MemberData(nameof(ReceiptStructureMalformedCases))]
    public async Task ReceiptStructure_MalformedSelfHashedReceiptRejectsBeforeRestorationSideEffects(
        DurableOperationStatus state,
        string field,
        string mutation)
    {
        DurableOperationSnapshot? seeded = null;
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
            {
                var json = MutateReceiptStructure(CreateReceiptJson(definition, SuccessResult("cached")), field, mutation);
                seeded = Snapshot(lease, definition, state, json, ComputeSha256(json), definition.ReceiptSchemaVersion);
                return seeded;
            }
        };
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("unexpected")));

        var error = await Assert.ThrowsAsync<DurableOperationIntegrityException>(
            () => ExecuteAsync(store, CreateRequest(), dispatcher));

        Assert.NotNull(seeded);
        Assert.Equal($"Command operation {seeded.OperationId} receipt could not be parsed.", error.Message);
        Assert.IsType<JsonException>(error.InnerException);
        Assert.Same(seeded, store.Snapshot);
        Assert.Equal(ComputeSha256(seeded.ReceiptJson!), seeded.ReceiptHash);
        Assert.Equal(1, store.GetOrPrepareCount);
        Assert.Equal(0, store.AuthorizeDispatchCount);
        Assert.Equal(0, store.ObserveCount);
        Assert.Equal(0, store.VerifyCount);
        Assert.Equal(0, store.MarkManualRecoveryCount);
        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Empty(dispatcher.ReconciliationIdentities);
        Assert.Empty(dispatcher.CleanupIdentities);
    }

    public static IEnumerable<object[]> ReceiptStructureValidCases()
    {
        foreach (var state in new[] { DurableOperationStatus.Observed, DurableOperationStatus.Verified })
            foreach (var status in Enum.GetValues<CommandExecutionStatus>())
                foreach (var nullableValues in new[] { false, true })
                    yield return [state, status, nullableValues];
    }

    [Theory]
    [MemberData(nameof(ReceiptStructureValidCases))]
    public async Task ReceiptStructure_CompleteReceiptPreservesNativeValuesWhitespaceAndMemberOrder(
        DurableOperationStatus state,
        CommandExecutionStatus status,
        bool nullableValues)
    {
        var expected = ReceiptStructureResult(status, nullableValues);
        string? receiptJson = null;
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
            {
                using var document = JsonDocument.Parse(CreateReceiptJson(definition, expected));
                var properties = document.RootElement.EnumerateObject().Reverse()
                    .Select(property => JsonSerializer.Serialize(property.Name) + " : " + property.Value.GetRawText());
                receiptJson = " \n{\n " + string.Join(",\n ", properties) + "\n}\t ";
                return Snapshot(lease, definition, state, receiptJson, ComputeSha256(receiptJson), definition.ReceiptSchemaVersion);
            }
        };
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("unexpected")));

        var actual = await ExecuteAsync(store, CreateRequest(), dispatcher);

        AssertReceiptStructureResult(expected, actual);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
        Assert.Equal(receiptJson, store.Snapshot.ReceiptJson);
        Assert.Equal(ComputeSha256(receiptJson!), store.Snapshot.ReceiptHash);
        Assert.Equal(1, store.GetOrPrepareCount);
        Assert.Equal(0, store.AuthorizeDispatchCount);
        Assert.Equal(0, store.ObserveCount);
        Assert.Equal(state == DurableOperationStatus.Observed ? 1 : 0, store.VerifyCount);
        Assert.Equal(0, store.MarkManualRecoveryCount);
        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Empty(dispatcher.ReconciliationIdentities);
        Assert.Equal(store.Snapshot.ExternalIdentity, Assert.Single(dispatcher.CleanupIdentities));
    }

    [Theory]
    [InlineData(CommandExecutionStatus.Succeeded)]
    [InlineData(CommandExecutionStatus.Failed)]
    [InlineData(CommandExecutionStatus.TimedOut)]
    [InlineData(CommandExecutionStatus.Cancelled)]
    [InlineData(CommandExecutionStatus.Rejected)]
    [InlineData(CommandExecutionStatus.Skipped)]
    public async Task ReceiptStructure_FirstDispatchPreservesCanonicalV2ReceiptBytes(CommandExecutionStatus status)
    {
        var expected = ReceiptStructureResult(status, (int)status % 2 == 0);
        var store = new RecordingCommandOperationStore();
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(expected));

        var actual = await ExecuteAsync(store, CreateRequest(), dispatcher);

        AssertReceiptStructureResult(expected, actual);
        var json = CreateReceiptJson(store.LastDefinition!, expected);
        Assert.Equal(json, store.Snapshot!.ReceiptJson);
        Assert.Equal(ComputeSha256(json), store.Snapshot.ReceiptHash);
        Assert.Equal(DurableCommandContractVersions.ReceiptSchemaVersion, store.Snapshot.ReceiptSchemaVersion);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(ReceiptStructureFields.Order(), document.RootElement.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot.Status);
        Assert.Equal(1, store.AuthorizeDispatchCount);
        Assert.Equal(1, store.ObserveCount);
        Assert.Equal(1, store.VerifyCount);
        Assert.Equal(0, store.MarkManualRecoveryCount);
        Assert.Single(dispatcher.DispatchIdentities);
        Assert.Empty(dispatcher.ReconciliationIdentities);
        Assert.Equal(store.Snapshot.ExternalIdentity, Assert.Single(dispatcher.CleanupIdentities));
    }

    private static string MutateReceiptStructure(string json, string field, string mutation)
    {
        var receipt = JsonNode.Parse(json)!.AsObject();
        switch (mutation)
        {
            case "omitted":
                Assert.True(receipt.Remove(field));
                break;
            case "miscased":
                var value = receipt[field]?.DeepClone();
                Assert.True(receipt.Remove(field));
                receipt[char.ToUpperInvariant(field[0]) + field[1..]] = value;
                break;
            case "duplicate":
                return "{" + JsonSerializer.Serialize(field) + ":" + receipt[field]!.ToJsonString() + "," + json[1..];
            case "wrong-type":
                receipt[field] = false;
                break;
            case "null":
                receipt[field] = null;
                break;
            case "quoted-number":
                receipt[field] = receipt[field]!.ToJsonString();
                break;
            case "unknown":
                receipt["unrecognizedField"] = true;
                break;
            case "escaped-duplicate":
                return "{\"\\u0073tatus\":0," + json[1..];
            case "null-root":
                return "null";
            case "array-root":
                return "[" + json + "]";
            case "string-root":
                return JsonSerializer.Serialize(json);
            case "trailing-comma":
                return json[..^1] + ",}";
            case "comment":
                return "{/* not receipt data */" + json[1..];
            case "conflicting-duplicate-first":
                return "{\"status\":1," + json[1..];
            case "conflicting-duplicate-last":
                return json[..^1] + ",\"status\":1}";
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation));
        }

        return receipt.ToJsonString();
    }

    private static CommandResult ReceiptStructureResult(CommandExecutionStatus status, bool nullableValues)
    {
        var result = SuccessResult("cached \"output\"\n\u4e2d\u6587");
        result.Status = status;
        result.StandardError = "diagnostic\tline\n";
        result.Duration = nullableValues ? TimeSpan.Zero : TimeSpan.FromTicks(4294967296);
        result.ExitCode = nullableValues ? null : status == CommandExecutionStatus.Failed ? 23 : 0;
        result.TotalTests = nullableValues ? null : 7;
        result.PassedTests = nullableValues ? null : 4;
        result.FailedTests = nullableValues ? null : 2;
        result.SkippedTests = nullableValues ? null : 1;
        return result;
    }

    private static void AssertReceiptStructureResult(CommandResult expected, CommandResult actual)
    {
        Assert.Equal(expected.Status, actual.Status);
        Assert.Equal(expected.FileName, actual.FileName);
        Assert.Equal(expected.Arguments, actual.Arguments);
        Assert.Equal(expected.ExitCode, actual.ExitCode);
        Assert.Equal(expected.StandardOutput, actual.StandardOutput);
        Assert.Equal(expected.StandardError, actual.StandardError);
        Assert.Equal(expected.Duration, actual.Duration);
        Assert.Equal(expected.TotalTests, actual.TotalTests);
        Assert.Equal(expected.PassedTests, actual.PassedTests);
        Assert.Equal(expected.FailedTests, actual.FailedTests);
        Assert.Equal(expected.SkippedTests, actual.SkippedTests);
    }
}

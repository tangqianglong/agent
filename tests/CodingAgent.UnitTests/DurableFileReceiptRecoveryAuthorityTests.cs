using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed partial class DurableFileMutationExecutorTests
{
    private static readonly string[] FileReceiptV1Fields =
    [
        "schemaVersion", "operationId", "inputHash", "workspaceId", "workspaceGeneration",
        "relativePathSha256", "mutation", "beforeExists", "beforeSha256", "beforeLength",
        "afterExists", "afterSha256", "afterLength", "filesystemBackend"
    ];

    private static string[] FileReceiptFields(short schema) => schema == 1
        ? FileReceiptV1Fields
        : [.. FileReceiptV1Fields, "beforeComparison", "afterComparison"];

    public static IEnumerable<object[]> FileReceiptRecoveryMalformedCases()
    {
        foreach (var state in new[] { DurableOperationStatus.Observed, DurableOperationStatus.Verified })
        {
            foreach (short schema in new short[] { 1, 2 })
            {
                foreach (var field in FileReceiptFields(schema))
                {
                    foreach (var mutation in new[] { "omitted", "miscased", "duplicate" })
                        yield return [schema, state, field, mutation];
                }
                foreach (var field in new[] { "inputHash", "relativePathSha256", "filesystemBackend" })
                    yield return [schema, state, field, "null"];
                foreach (var field in new[] { "schemaVersion", "mutation", "beforeLength", "afterLength" })
                    yield return [schema, state, field, "quoted"];
                if (schema == 2)
                {
                    yield return [schema, state, "beforeComparison", "quoted"];
                    yield return [schema, state, "afterComparison", "quoted"];
                }
                foreach (var field in new[] { "beforeExists", "afterExists", "beforeLength", "operationId" })
                    yield return [schema, state, field, "wrong-type"];
                foreach (var mutation in new[]
                {
                    "root-null", "root-array", "root-string", "unknown", "escaped-duplicate",
                    "conflicting-duplicate", "comment", "trailing-comma"
                })
                    yield return [schema, state, "beforeExists", mutation];
                if (schema == 1)
                    yield return [schema, state, "beforeComparison", "foreign-schema"];
            }
        }
    }

    [Theory]
    [MemberData(nameof(FileReceiptRecoveryMalformedCases))]
    public async Task FileReceiptRecovery_MalformedShapeCannotAuthorizePhysicalCreate(
        short schema, DurableOperationStatus state, string field, string mutation)
    {
        await AssertFileReceiptRecoveryRejectedAsync(schema, state, DurableFileMutationKind.Create, field, mutation);
    }

    public static IEnumerable<object[]> FileReceiptRecoveryMutationCases()
    {
        foreach (short schema in new short[] { 1, 2 })
        {
            foreach (var state in new[] { DurableOperationStatus.Observed, DurableOperationStatus.Verified })
            {
                yield return [schema, state, DurableFileMutationKind.Create, "beforeExists", "omitted"];
                yield return [schema, state, DurableFileMutationKind.Create, "beforeSha256", "omitted"];
                yield return [schema, state, DurableFileMutationKind.Update, "beforeLength", "omitted"];
                yield return [schema, state, DurableFileMutationKind.Update, "beforeLength", "duplicate"];
                yield return [schema, state, DurableFileMutationKind.Delete, "afterExists", "omitted"];
                yield return [schema, state, DurableFileMutationKind.Delete, "afterSha256", "omitted"];
            }
        }
    }

    [Theory]
    [MemberData(nameof(FileReceiptRecoveryMutationCases))]
    public async Task FileReceiptRecovery_IncompleteOrAmbiguousStateCannotAuthorizeCreateUpdateDelete(
        short schema, DurableOperationStatus state, DurableFileMutationKind kind, string field, string mutation)
    {
        await AssertFileReceiptRecoveryRejectedAsync(schema, state, kind, field, mutation);
    }

    public static IEnumerable<object[]> FileReceiptRecoveryValidCases()
    {
        foreach (short schema in new short[] { 1, 2 })
        {
            foreach (var state in new[] { DurableOperationStatus.Observed, DurableOperationStatus.Verified })
            {
                foreach (var kind in Enum.GetValues<DurableFileMutationKind>())
                {
                    foreach (var alreadyAfter in new[] { false, true })
                        yield return [schema, state, kind, alreadyAfter];
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(FileReceiptRecoveryValidCases))]
    public async Task FileReceiptRecovery_CompleteV1AndV2PreserveNullableDigestsAndPhysicalRecovery(
        short schema, DurableOperationStatus state, DurableFileMutationKind kind, bool alreadyAfter)
    {
        await AssertValidFileReceiptRecoveryAsync(schema, state, kind, alreadyAfter,
            DurableFileContentComparison.ExactBytes, DurableFileContentComparison.ExactBytes);
    }

    public static IEnumerable<object[]> FileReceiptRecoveryComparisonCases()
    {
        foreach (var state in new[] { DurableOperationStatus.Observed, DurableOperationStatus.Verified })
        {
            foreach (var before in Enum.GetValues<DurableFileContentComparison>())
            {
                foreach (var after in Enum.GetValues<DurableFileContentComparison>())
                    yield return [state, before, after];
            }
        }
    }

    [Theory]
    [MemberData(nameof(FileReceiptRecoveryComparisonCases))]
    public async Task FileReceiptRecovery_CompleteV2PreservesAllComparisonModePairs(
        DurableOperationStatus state, DurableFileContentComparison before, DurableFileContentComparison after)
    {
        await AssertValidFileReceiptRecoveryAsync(2, state, DurableFileMutationKind.Update, false, before, after);
    }

    private async Task AssertFileReceiptRecoveryRejectedAsync(
        short schema, DurableOperationStatus state, DurableFileMutationKind kind, string field, string mutation)
    {
        var (request, emitted, _) = await CaptureFileRecoveryReceiptAsync(schema, kind);
        var json = MutateFileRecoveryReceipt(emitted.Snapshot!.ReceiptJson!, field, mutation);
        var seed = emitted.Snapshot with
        {
            Status = state,
            ReceiptJson = json,
            ReceiptHash = FileReceiptHash(json)
        };
        var store = new FileRecoveryRecordingStore(emitted.Definition!, seed);
        await using var mutationLease = new FileRecoveryRecordingLease();
        await ResetFileRecoveryTargetAsync(request, request.BeforeContent);
        var entries = Directory.GetFileSystemEntries(root).Order(StringComparer.Ordinal).ToArray();

        var error = await Record.ExceptionAsync(() => new DurableFileMutationExecutor(store, AccessorWithLease())
            .ExecuteAsync(request with { MutationLease = mutationLease }, CancellationToken.None));

        // Self-hashing exercises parsing, not the separate payload/hash mismatch guard.
        Assert.True(error is DurableOperationIntegrityException &&
                    error.Message == $"File operation {seed.OperationId} receipt could not be parsed." &&
                    error.InnerException is JsonException,
            $"Expected structural parse rejection: schema={schema}, state={state}, kind={kind}, field={field}, mutation={mutation}; " +
            $"error={error?.GetType().Name ?? "none"}; exists={File.Exists(request.TargetPath)}; " +
            $"matchesBefore={FileRecoveryTargetMatches(request.TargetPath, request.BeforeContent)}; " +
            $"leaseChecks={mutationLease.EnsureCalls}; verifyCalls={store.VerifyCalls}.");
        Assert.True(FileRecoveryTargetMatches(request.TargetPath, request.BeforeContent));
        Assert.Equal(entries, Directory.GetFileSystemEntries(root).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(0, mutationLease.EnsureCalls);
        Assert.Equal(1, store.PrepareCalls);
        Assert.Equal(0, store.AuthorizeCalls);
        Assert.Equal(0, store.ObserveCalls);
        Assert.Equal(0, store.VerifyCalls);
        Assert.Equal(0, store.ManualRecoveryCalls);
        Assert.Equal(seed, store.Snapshot);
    }

    private async Task AssertValidFileReceiptRecoveryAsync(
        short schema, DurableOperationStatus state, DurableFileMutationKind kind, bool alreadyAfter,
        DurableFileContentComparison beforeComparison, DurableFileContentComparison afterComparison)
    {
        var (request, emitted, original) = await CaptureFileRecoveryReceiptAsync(schema, kind, beforeComparison, afterComparison);
        var seed = emitted.Snapshot! with { Status = state };
        var store = new FileRecoveryRecordingStore(emitted.Definition!, seed);
        await using var mutationLease = new FileRecoveryRecordingLease();
        await ResetFileRecoveryTargetAsync(request, alreadyAfter ? request.AfterContent : request.BeforeContent);

        var actual = await new DurableFileMutationExecutor(store, AccessorWithLease())
            .ExecuteAsync(request with { MutationLease = mutationLease }, CancellationToken.None);

        Assert.Equal(original with { ReconciledExistingState = alreadyAfter }, actual);
        Assert.True(FileRecoveryTargetMatches(request.TargetPath, request.AfterContent));
        Assert.True(mutationLease.EnsureCalls > 0);
        Assert.Equal(1, store.PrepareCalls);
        Assert.Equal(0, store.AuthorizeCalls);
        Assert.Equal(0, store.ObserveCalls);
        Assert.Equal(state == DurableOperationStatus.Observed ? 1 : 0, store.VerifyCalls);
        Assert.Equal(0, store.ManualRecoveryCalls);
        Assert.Equal(seed with { Status = DurableOperationStatus.Verified }, store.Snapshot);
        Assert.Equal(request.AfterContent is null ? [] : [request.TargetPath],
            Directory.GetFileSystemEntries(root).Order(StringComparer.Ordinal).ToArray());
    }

    private async Task<(DurableFileMutationRequest Request, InMemoryOperationStore Store, DurableFileMutationResult Result)>
        CaptureFileRecoveryReceiptAsync(short schema, DurableFileMutationKind kind,
            DurableFileContentComparison beforeComparison = DurableFileContentComparison.ExactBytes,
            DurableFileContentComparison afterComparison = DurableFileContentComparison.ExactBytes)
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        byte[]? before = kind switch
        {
            DurableFileMutationKind.Create => null,
            DurableFileMutationKind.Update => [],
            _ => Bytes("before-private-file-content")
        };
        byte[]? after = kind switch
        {
            DurableFileMutationKind.Create => [],
            DurableFileMutationKind.Update => Bytes("after-private-file-content"),
            _ => null
        };
        var request = schema == 1 ? CreateRequest(target, kind, before, after)
            : CreateComparisonAwareRequest(target, kind, before, after, beforeComparison, afterComparison);
        await ResetFileRecoveryTargetAsync(request, before);
        var emitted = new InMemoryOperationStore();
        var result = await new DurableFileMutationExecutor(emitted, AccessorWithLease())
            .ExecuteAsync(request, CancellationToken.None);
        Assert.Equal(DurableOperationStatus.Verified, emitted.Snapshot!.Status);
        Assert.Equal(schema, emitted.Snapshot.ReceiptSchemaVersion);
        var json = emitted.Snapshot.ReceiptJson!;
        Assert.Equal(FileReceiptHash(json), emitted.Snapshot.ReceiptHash, ignoreCase: true);
        var receipt = JsonNode.Parse(json)!.AsObject();
        Assert.Equal(FileReceiptFields(schema).Order(StringComparer.Ordinal), receipt.Select(x => x.Key).Order(StringComparer.Ordinal));
        Assert.Equal(before is not null, receipt["beforeExists"]!.GetValue<bool>());
        Assert.Equal(after is not null, receipt["afterExists"]!.GetValue<bool>());
        Assert.Equal(before?.LongLength ?? 0, receipt["beforeLength"]!.GetValue<long>());
        Assert.Equal(after?.LongLength ?? 0, receipt["afterLength"]!.GetValue<long>());
        if (before is null) Assert.Null(receipt["beforeSha256"]);
        if (after is null) Assert.Null(receipt["afterSha256"]);
        if (schema == 2)
        {
            Assert.Equal((byte)beforeComparison, receipt["beforeComparison"]!.GetValue<byte>());
            Assert.Equal((byte)afterComparison, receipt["afterComparison"]!.GetValue<byte>());
        }
        Assert.DoesNotContain(target, json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(request.RelativePath, json, StringComparison.Ordinal);
        Assert.DoesNotContain("private-file-content", json, StringComparison.Ordinal);
        Assert.True(FileRecoveryTargetMatches(target, after));
        return (request, emitted, result);
    }

    private async Task ResetFileRecoveryTargetAsync(DurableFileMutationRequest request, byte[]? content)
    {
        var target = Path.GetFullPath(request.TargetPath);
        Assert.Equal(Path.GetFullPath(Path.Combine(root, "Value.txt")), target);
        Assert.Equal(Path.GetFullPath(root), Path.GetDirectoryName(target));
        if (content is null)
            File.Delete(target);
        else
            await File.WriteAllBytesAsync(target, content);
    }

    private static bool FileRecoveryTargetMatches(string target, byte[]? content) => content is null
        ? !File.Exists(target)
        : File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(content);

    private static string FileReceiptHash(string json) => Convert.ToHexStringLower(SHA256.HashData(Bytes(json)));

    private static string MutateFileRecoveryReceipt(string json, string field, string mutation)
    {
        var receipt = JsonNode.Parse(json)!.AsObject();
        var value = receipt[field]?.ToJsonString() ?? "null";
        switch (mutation)
        {
            case "omitted": receipt.Remove(field); break;
            case "miscased":
                receipt.Remove(field);
                receipt[char.ToUpperInvariant(field[0]) + field[1..]] = JsonNode.Parse(value);
                break;
            case "duplicate": return json[..^1] + $",\"{field}\":{value}}}";
            case "null": receipt[field] = null; break;
            case "quoted": receipt[field] = value; break;
            case "wrong-type": receipt[field] = new JsonObject(); break;
            case "root-null": return "null";
            case "root-array": return "[]";
            case "root-string": return "\"receipt\"";
            case "unknown": receipt["unexpectedAuthority"] = true; break;
            case "foreign-schema": receipt["beforeComparison"] = 0; receipt["afterComparison"] = 0; break;
            case "escaped-duplicate": return json[..^1] + $",\"\\u0062eforeExists\":{value}}}";
            case "conflicting-duplicate": return "{\"beforeExists\":true," + json[1..];
            case "comment": return "{/*receipt*/" + json[1..];
            case "trailing-comma": return json[..^1] + ",}";
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        return receipt.ToJsonString();
    }

    private sealed class FileRecoveryRecordingLease : IProjectLockLease
    {
        public int EnsureCalls { get; private set; }
        public CancellationToken LeaseLostToken => CancellationToken.None;
        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureCalls++;
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FileRecoveryRecordingStore(
        DurableOperationDefinition expectedDefinition, DurableOperationSnapshot seed) : IDurableOperationStore
    {
        public bool IsDurable => true;
        public DurableOperationSnapshot Snapshot { get; private set; } = seed;
        public int PrepareCalls { get; private set; }
        public int AuthorizeCalls { get; private set; }
        public int ObserveCalls { get; private set; }
        public int VerifyCalls { get; private set; }
        public int ManualRecoveryCalls { get; private set; }

        public Task<DurableOperationSnapshot> GetOrPrepareAsync(AgentJournalExecutionLease lease,
            DurableOperationDefinition definition, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PrepareCalls++;
            Assert.Equal(Lease, lease);
            Assert.Equal(expectedDefinition, definition);
            return Task.FromResult(Snapshot);
        }

        public Task<DurableDispatchAuthorization> AuthorizeDispatchAsync(AgentJournalExecutionLease lease,
            Guid operationId, string externalIdentity, CancellationToken cancellationToken = default,
            DurableCommandApprovalRequirement approvalRequirement = default)
        {
            AuthorizeCalls++;
            throw new InvalidOperationException("Receipt recovery must not authorize another dispatch.");
        }

        public Task<DurableOperationSnapshot> ObserveAsync(AgentJournalExecutionLease lease, Guid operationId,
            string observationType, string receiptJson, string receiptHash, short receiptSchemaVersion,
            CancellationToken cancellationToken = default)
        {
            ObserveCalls++;
            throw new InvalidOperationException("Receipt recovery must not replace durable evidence.");
        }

        public Task<DurableOperationSnapshot> VerifyAsync(AgentJournalExecutionLease lease, Guid operationId,
            string verificationHash, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            VerifyCalls++;
            Assert.Equal(Lease, lease);
            Assert.Equal(Snapshot.OperationId, operationId);
            Assert.Equal(Snapshot.ReceiptHash, verificationHash);
            Assert.Equal(DurableOperationStatus.Observed, Snapshot.Status);
            Snapshot = Snapshot with { Status = DurableOperationStatus.Verified };
            return Task.FromResult(Snapshot);
        }

        public Task<DurableOperationSnapshot> MarkManualRecoveryAsync(AgentJournalExecutionLease lease,
            Guid operationId, string failureClass, string errorCode, CancellationToken cancellationToken = default)
        {
            ManualRecoveryCalls++;
            throw new InvalidOperationException("Receipt recovery must not mutate recovery state.");
        }
    }
}

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodingAgent.LlmTokenLedgerAudit;

public static class LlmTokenLedgerCanonicalJson
{
    private static readonly JsonSerializerOptions CanonicalReportOptions = CreateReportOptions(indented: false);
    private static readonly JsonSerializerOptions IndentedReportOptions = CreateReportOptions(indented: true);

    public static string ComputeDatasetSha256(LlmTokenLedgerSourceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var stream = new HashingWriteStream(hash))
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            WriteDataset(writer, snapshot);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    public static byte[] SerializeReport(LlmTokenLedgerAuditReport report, bool indented)
    {
        ArgumentNullException.ThrowIfNull(report);
        return JsonSerializer.SerializeToUtf8Bytes(
            report,
            indented ? IndentedReportOptions : CanonicalReportOptions);
    }

    private static JsonSerializerOptions CreateReportOptions(bool indented) =>
        new(JsonSerializerDefaults.Web)
        {
            WriteIndented = indented,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
        };

    private static void WriteDataset(Utf8JsonWriter writer, LlmTokenLedgerSourceSnapshot snapshot)
    {
        writer.WriteStartObject();
        writer.WriteString("schemaVersion", LlmTokenLedgerAuditProtocol.DatasetSchemaVersion);
        writer.WriteString("databaseIdentitySha256", HashDatabaseIdentity(snapshot.DatabaseName));

        writer.WriteStartArray("effectiveMutationPermissions");
        foreach (var permission in snapshot.Permissions.EffectiveMutationPermissions.Order(StringComparer.Ordinal))
            writer.WriteStringValue(permission);
        writer.WriteEndArray();

        writer.WriteStartArray("runAttempts");
        foreach (var row in snapshot.RunAttempts.OrderBy(value => value.RunAttemptId.ToString("D"), StringComparer.Ordinal))
        {
            writer.WriteStartObject();
            writer.WriteString("runAttemptId", row.RunAttemptId);
            writer.WriteNumber("status", row.Status);
            writer.WriteNumber("maxLlmDispatches", row.MaxLlmDispatches);
            writer.WriteNumber("authorizedLlmDispatches", row.AuthorizedLlmDispatches);
            writer.WriteNumber("llmTokenAccountingVersion", row.LlmTokenAccountingVersion);
            writer.WriteNumber("maxLlmInputTokens", row.MaxLlmInputTokens);
            writer.WriteNumber("maxLlmOutputTokens", row.MaxLlmOutputTokens);
            writer.WriteNumber("maxLlmTotalTokens", row.MaxLlmTotalTokens);
            writer.WriteNumber("reservedLlmInputTokens", row.ReservedLlmInputTokens);
            writer.WriteNumber("reservedLlmOutputTokens", row.ReservedLlmOutputTokens);
            writer.WriteNumber("reservedLlmTotalTokens", row.ReservedLlmTotalTokens);
            writer.WriteNumber("consumedLlmInputTokens", row.ConsumedLlmInputTokens);
            writer.WriteNumber("consumedLlmOutputTokens", row.ConsumedLlmOutputTokens);
            writer.WriteNumber("consumedLlmTotalTokens", row.ConsumedLlmTotalTokens);
            writer.WriteString("deadlineAtUtc", FormatTimestamp(row.DeadlineAt));
            writer.WriteNumber("fencingToken", row.FencingToken);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WriteStartArray("operations");
        foreach (var row in snapshot.Operations.OrderBy(value => value.OperationId.ToString("D"), StringComparer.Ordinal))
        {
            writer.WriteStartObject();
            writer.WriteString("operationId", row.OperationId);
            WriteNullableGuid(writer, "runAttemptId", row.RunAttemptId);
            writer.WriteBoolean("runAttemptExists", row.RunAttemptExists);
            writer.WriteNumber("status", row.Status);
            writer.WriteNumber("authorizedDispatches", row.AuthorizedDispatches);
            WriteNullableInt32(writer, "winnerDispatchNo", row.WinnerDispatchNo);
            writer.WriteString("handlerVersion", row.HandlerVersion);
            writer.WriteString("inputHash", row.InputHash);
            WriteNullableString(writer, "failureClass", row.FailureClass);
            WriteNullableString(writer, "errorCode", row.ErrorCode);
            writer.WriteNumber("lastFencingToken", row.LastFencingToken);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WriteStartArray("dispatches");
        foreach (var row in snapshot.Dispatches
                     .OrderBy(value => value.OperationId.ToString("D"), StringComparer.Ordinal)
                     .ThenBy(value => value.DispatchNo))
        {
            writer.WriteStartObject();
            writer.WriteString("operationId", row.OperationId);
            writer.WriteNumber("dispatchNo", row.DispatchNo);
            WriteNullableGuid(writer, "runAttemptId", row.RunAttemptId);
            writer.WriteBoolean("operationExists", row.OperationExists);
            writer.WriteBoolean("runAttemptExists", row.RunAttemptExists);
            writer.WriteNumber("status", row.Status);
            writer.WriteNumber("llmTokenAccountingVersion", row.LlmTokenAccountingVersion);
            WriteNullableByte(writer, "tokenAccountingState", row.TokenAccountingState);
            WriteNullableInt64(writer, "reservedInputTokens", row.ReservedInputTokens);
            WriteNullableInt64(writer, "reservedOutputTokens", row.ReservedOutputTokens);
            WriteNullableInt64(writer, "reservedTotalTokens", row.ReservedTotalTokens);
            WriteNullableInt64(writer, "inputTokens", row.InputTokens);
            WriteNullableInt64(writer, "outputTokens", row.OutputTokens);
            WriteNullableInt64(writer, "totalTokens", row.TotalTokens);
            WriteNullableTimestamp(writer, "tokenUsageSettledAtUtc", row.TokenUsageSettledAt);
            writer.WriteString("authorizedAtUtc", FormatTimestamp(row.AuthorizedAt));
            writer.WriteString("requestHash", row.RequestHash);
            WriteNullableString(writer, "failureClass", row.FailureClass);
            WriteNullableString(writer, "errorCode", row.ErrorCode);
            writer.WriteNumber("lastFencingToken", row.LastFencingToken);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WriteStartArray("recoveries");
        foreach (var row in snapshot.Recoveries
                     .OrderBy(value => value.RecoveryId.ToString("D"), StringComparer.Ordinal))
        {
            writer.WriteStartObject();
            writer.WriteString("recoveryId", row.RecoveryId);
            writer.WriteString("runAttemptId", row.RunAttemptId);
            writer.WriteString("operationId", row.OperationId);
            writer.WriteNumber("dispatchNo", row.DispatchNo);
            writer.WriteNumber("recoveryContractVersion", row.RecoveryContractVersion);
            writer.WriteString("handlerVersion", row.HandlerVersion);
            writer.WriteString("operationInputHash", row.OperationInputHash);
            writer.WriteString("requestHash", row.RequestHash);
            writer.WriteNumber("expectedRunAttemptFencingToken", row.ExpectedRunAttemptFencingToken);
            writer.WriteNumber("expectedDispatchFencingToken", row.ExpectedDispatchFencingToken);
            writer.WriteNumber("reservedInputTokens", row.ReservedInputTokens);
            writer.WriteNumber("reservedOutputTokens", row.ReservedOutputTokens);
            writer.WriteNumber("reservedTotalTokens", row.ReservedTotalTokens);
            writer.WriteNumber("runReservedInputTokensBefore", row.RunReservedInputTokensBefore);
            writer.WriteNumber("runReservedOutputTokensBefore", row.RunReservedOutputTokensBefore);
            writer.WriteNumber("runReservedTotalTokensBefore", row.RunReservedTotalTokensBefore);
            writer.WriteNumber("runReservedInputTokensAfter", row.RunReservedInputTokensAfter);
            writer.WriteNumber("runReservedOutputTokensAfter", row.RunReservedOutputTokensAfter);
            writer.WriteNumber("runReservedTotalTokensAfter", row.RunReservedTotalTokensAfter);
            writer.WriteString("failureClass", row.FailureClass);
            writer.WriteString("errorCode", row.ErrorCode);
            writer.WriteString("approvalEvidenceSha256", row.ApprovalEvidenceSha256);
            writer.WriteString("changeTicketSha256", row.ChangeTicketSha256);
            writer.WriteString("actorSha256", row.ActorSha256);
            writer.WriteString("approvalIssuedAtUtc", FormatTimestamp(row.ApprovalIssuedAt));
            writer.WriteString("approvalExpiresAtUtc", FormatTimestamp(row.ApprovalExpiresAt));
            writer.WriteString("appliedAtUtc", FormatTimestamp(row.AppliedAt));
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
    }

    private static string HashDatabaseIdentity(string databaseName)
    {
        var payload = Encoding.UTF8.GetBytes($"sqlserver-database/v1\n{databaseName}");
        return Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    }

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static void WriteNullableTimestamp(Utf8JsonWriter writer, string name, DateTimeOffset? value)
    {
        if (value.HasValue)
            writer.WriteString(name, FormatTimestamp(value.Value));
        else
            writer.WriteNull(name);
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
            writer.WriteString(name, value);
        else
            writer.WriteNull(name);
    }

    private static void WriteNullableGuid(Utf8JsonWriter writer, string name, Guid? value)
    {
        if (value.HasValue)
            writer.WriteString(name, value.Value);
        else
            writer.WriteNull(name);
    }

    private static void WriteNullableByte(Utf8JsonWriter writer, string name, byte? value)
    {
        if (value.HasValue)
            writer.WriteNumber(name, value.Value);
        else
            writer.WriteNull(name);
    }

    private static void WriteNullableInt32(Utf8JsonWriter writer, string name, int? value)
    {
        if (value.HasValue)
            writer.WriteNumber(name, value.Value);
        else
            writer.WriteNull(name);
    }

    private static void WriteNullableInt64(Utf8JsonWriter writer, string name, long? value)
    {
        if (value.HasValue)
            writer.WriteNumber(name, value.Value);
        else
            writer.WriteNull(name);
    }

    private sealed class HashingWriteStream(IncrementalHash hash) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override void Write(byte[] buffer, int offset, int count) =>
            hash.AppendData(buffer, offset, count);

        public override void Write(ReadOnlySpan<byte> buffer) => hash.AppendData(buffer);

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

public static class LlmTokenLedgerEvidenceWriter
{
    public static async Task<LlmTokenLedgerEvidencePublication> WriteAsync(
        string path,
        LlmTokenLedgerAuditReport report,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(report);

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            throw new DirectoryNotFoundException("The evidence parent directory does not exist.");
        if (File.Exists(fullPath) || Directory.Exists(fullPath))
            throw new IOException("The evidence destination already exists; evidence is never overwritten.");

        var bytes = LlmTokenLedgerCanonicalJson.SerializeReport(report, indented: false);
        var payload = new byte[bytes.Length + 1];
        bytes.CopyTo(payload, 0);
        payload[^1] = (byte)'\n';
        var sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(payload, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, fullPath, overwrite: false);
            return new LlmTokenLedgerEvidencePublication(fullPath, sha256, payload.LongLength);
        }
        catch
        {
            try
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            catch
            {
            }
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}

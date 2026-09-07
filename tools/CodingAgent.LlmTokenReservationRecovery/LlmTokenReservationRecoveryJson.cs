using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace CodingAgent.LlmTokenReservationRecovery;

internal static class LlmTokenReservationRecoveryJson
{
    private static readonly string[] ApprovalPropertyNames =
    [
        "schemaVersion",
        "recoveryContractVersion",
        "transportVersion",
        "handlerVersion",
        "replayManifestSha256",
        "recoveryId",
        "runAttemptId",
        "operationId",
        "dispatchNo",
        "operationInputHash",
        "requestHash",
        "expectedRunAttemptFencingToken",
        "expectedDispatchFencingToken",
        "reservedInputTokens",
        "reservedOutputTokens",
        "reservedTotalTokens",
        "runReservedInputTokensBefore",
        "runReservedOutputTokensBefore",
        "runReservedTotalTokensBefore",
        "runReservedInputTokensAfter",
        "runReservedOutputTokensAfter",
        "runReservedTotalTokensAfter",
        "failureClass",
        "errorCode",
        "approvalEvidenceSha256",
        "changeTicketSha256",
        "actorSha256",
        "approvalIssuedAt",
        "approvalExpiresAt"
    ];

    private static readonly string[] PublisherPropertyNames =
    [
        "schemaVersion",
        "publisher",
        "repository",
        "workflowRef",
        "workflowSha256",
        "runId",
        "runAttempt",
        "protectedEnvironment",
        "approvalEnvelopeSha256",
        "recoveryId",
        "issuedAt",
        "expiresAt",
        "macSha256"
    ];

    internal static async Task<LlmTokenReservationRecoveryApprovalDocument> LoadApprovalAsync(
        string path,
        string expectedSha256,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var rawBytes = await ReadBoundedFileAsync(path, "ApprovalEnvelopeReadFailure", cancellationToken);
        if (!LlmTokenReservationRecoveryProtocol.IsLowercaseSha256(expectedSha256))
            throw Source("ApprovalEnvelopeExpectedSha256Invalid");

        var rawSha256 = LlmTokenReservationRecoveryProtocol.ComputeSha256Hex(rawBytes);
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(rawSha256),
                Convert.FromHexString(expectedSha256)))
        {
            throw Conflict("ApprovalEnvelopeSha256Mismatch");
        }

        LlmTokenReservationRecoveryApproval approval;
        try
        {
            approval = ParseApproval(rawBytes);
        }
        catch (RecoveryInputException)
        {
            throw;
        }
        catch (JsonException)
        {
            throw Source("ApprovalEnvelopeJsonInvalid");
        }
        catch
        {
            throw Source("ApprovalEnvelopeInvalid");
        }

        var canonicalBytes = SerializeApproval(approval);
        if (!rawBytes.AsSpan().SequenceEqual(canonicalBytes))
            throw Source("ApprovalEnvelopeNotCanonical");

        var canonicalSha256 = LlmTokenReservationRecoveryProtocol.ComputeSha256Hex(canonicalBytes);
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(canonicalSha256),
                Convert.FromHexString(expectedSha256)))
        {
            throw Conflict("CanonicalApprovalEnvelopeSha256Mismatch");
        }

        ValidateApproval(approval, nowUtc);
        return new(approval, canonicalSha256, canonicalBytes);
    }

    internal static async Task<LlmTokenReservationRecoveryPublisherAttestation> LoadPublisherAttestationAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var rawBytes = await ReadBoundedFileAsync(
            path,
            "PublisherAttestationReadFailure",
            cancellationToken);

        LlmTokenReservationRecoveryPublisherAttestation attestation;
        try
        {
            attestation = ParsePublisherAttestation(rawBytes);
        }
        catch (RecoveryInputException)
        {
            throw;
        }
        catch (JsonException)
        {
            throw Source("PublisherAttestationJsonInvalid");
        }
        catch
        {
            throw Source("PublisherAttestationInvalid");
        }

        var canonicalBytes = SerializePublisherAttestation(attestation);
        if (!rawBytes.AsSpan().SequenceEqual(canonicalBytes))
            throw Source("PublisherAttestationNotCanonical");

        return attestation;
    }

    internal static byte[] SerializeApproval(LlmTokenReservationRecoveryApproval approval)
    {
        ArgumentNullException.ThrowIfNull(approval);
        return WriteCanonical(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("schemaVersion", approval.SchemaVersion);
            writer.WriteNumber("recoveryContractVersion", approval.RecoveryContractVersion);
            writer.WriteString("transportVersion", approval.TransportVersion);
            writer.WriteString("handlerVersion", approval.HandlerVersion);
            writer.WriteString("replayManifestSha256", approval.ReplayManifestSha256);
            writer.WriteString("recoveryId", approval.RecoveryId.ToString("D"));
            writer.WriteString("runAttemptId", approval.RunAttemptId.ToString("D"));
            writer.WriteString("operationId", approval.OperationId.ToString("D"));
            writer.WriteNumber("dispatchNo", approval.DispatchNo);
            writer.WriteString("operationInputHash", approval.OperationInputHash);
            writer.WriteString("requestHash", approval.RequestHash);
            writer.WriteNumber(
                "expectedRunAttemptFencingToken",
                approval.ExpectedRunAttemptFencingToken);
            writer.WriteNumber(
                "expectedDispatchFencingToken",
                approval.ExpectedDispatchFencingToken);
            writer.WriteNumber("reservedInputTokens", approval.ReservedInputTokens);
            writer.WriteNumber("reservedOutputTokens", approval.ReservedOutputTokens);
            writer.WriteNumber("reservedTotalTokens", approval.ReservedTotalTokens);
            writer.WriteNumber(
                "runReservedInputTokensBefore",
                approval.RunReservedInputTokensBefore);
            writer.WriteNumber(
                "runReservedOutputTokensBefore",
                approval.RunReservedOutputTokensBefore);
            writer.WriteNumber(
                "runReservedTotalTokensBefore",
                approval.RunReservedTotalTokensBefore);
            writer.WriteNumber(
                "runReservedInputTokensAfter",
                approval.RunReservedInputTokensAfter);
            writer.WriteNumber(
                "runReservedOutputTokensAfter",
                approval.RunReservedOutputTokensAfter);
            writer.WriteNumber(
                "runReservedTotalTokensAfter",
                approval.RunReservedTotalTokensAfter);
            writer.WriteString("failureClass", approval.FailureClass);
            writer.WriteString("errorCode", approval.ErrorCode);
            writer.WriteString("approvalEvidenceSha256", approval.ApprovalEvidenceSha256);
            writer.WriteString("changeTicketSha256", approval.ChangeTicketSha256);
            writer.WriteString("actorSha256", approval.ActorSha256);
            writer.WriteString(
                "approvalIssuedAt",
                LlmTokenReservationRecoveryProtocol.FormatTimestamp(approval.ApprovalIssuedAt));
            writer.WriteString(
                "approvalExpiresAt",
                LlmTokenReservationRecoveryProtocol.FormatTimestamp(approval.ApprovalExpiresAt));
            writer.WriteEndObject();
        });
    }

    internal static byte[] SerializePublisherAttestation(
        LlmTokenReservationRecoveryPublisherAttestation attestation)
    {
        ArgumentNullException.ThrowIfNull(attestation);
        return WriteCanonical(writer =>
        {
            WritePublisherAttestationProperties(writer, attestation);
            writer.WriteString("macSha256", attestation.MacSha256);
            writer.WriteEndObject();
        });
    }

    internal static byte[] SerializePublisherAttestationPayload(
        LlmTokenReservationRecoveryPublisherAttestation attestation)
    {
        ArgumentNullException.ThrowIfNull(attestation);
        return WriteCanonical(writer =>
        {
            WritePublisherAttestationProperties(writer, attestation);
            writer.WriteEndObject();
        });
    }

    internal static byte[] SerializeEvidence(LlmTokenReservationRecoveryEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        return WriteCanonical(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("schemaVersion", evidence.SchemaVersion);
            writer.WriteString("approvalEnvelopeSha256", evidence.ApprovalEnvelopeSha256);
            writer.WriteBoolean("wasApplied", evidence.WasApplied);
            writer.WriteString("recoveryId", evidence.RecoveryId.ToString("D"));
            writer.WriteString(
                "appliedAt",
                LlmTokenReservationRecoveryProtocol.FormatTimestamp(evidence.AppliedAt));
            writer.WriteEndObject();
        });
    }

    internal static string ComputePublisherMacSha256(
        LlmTokenReservationRecoveryPublisherAttestation attestation,
        ReadOnlySpan<byte> key)
    {
        var payload = SerializePublisherAttestationPayload(attestation);
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, payload));
    }

    private static LlmTokenReservationRecoveryApproval ParseApproval(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, StrictDocumentOptions());
        var root = RequireExactObject(document.RootElement, ApprovalPropertyNames, "ApprovalEnvelopeShapeInvalid");

        return new(
            RequireString(root[0], "ApprovalSchemaVersionInvalid"),
            RequireInt16(root[1], "RecoveryContractVersionInvalid"),
            RequireString(root[2], "TransportVersionInvalid"),
            RequireString(root[3], "HandlerVersionInvalid"),
            RequireString(root[4], "ReplayManifestSha256Invalid"),
            RequireGuid(root[5], "RecoveryIdInvalid"),
            RequireGuid(root[6], "RunAttemptIdInvalid"),
            RequireGuid(root[7], "OperationIdInvalid"),
            RequireInt32(root[8], "DispatchNoInvalid"),
            RequireString(root[9], "OperationInputHashInvalid"),
            RequireString(root[10], "RequestHashInvalid"),
            RequireInt64(root[11], "RunAttemptFenceInvalid"),
            RequireInt64(root[12], "DispatchFenceInvalid"),
            RequireInt64(root[13], "ReservedInputTokensInvalid"),
            RequireInt64(root[14], "ReservedOutputTokensInvalid"),
            RequireInt64(root[15], "ReservedTotalTokensInvalid"),
            RequireInt64(root[16], "RunReservedInputTokensBeforeInvalid"),
            RequireInt64(root[17], "RunReservedOutputTokensBeforeInvalid"),
            RequireInt64(root[18], "RunReservedTotalTokensBeforeInvalid"),
            RequireInt64(root[19], "RunReservedInputTokensAfterInvalid"),
            RequireInt64(root[20], "RunReservedOutputTokensAfterInvalid"),
            RequireInt64(root[21], "RunReservedTotalTokensAfterInvalid"),
            RequireString(root[22], "FailureClassInvalid"),
            RequireString(root[23], "ErrorCodeInvalid"),
            RequireString(root[24], "ApprovalEvidenceSha256Invalid"),
            RequireString(root[25], "ChangeTicketSha256Invalid"),
            RequireString(root[26], "ActorSha256Invalid"),
            RequireTimestamp(root[27], "ApprovalIssuedAtInvalid"),
            RequireTimestamp(root[28], "ApprovalExpiresAtInvalid"));
    }

    private static LlmTokenReservationRecoveryPublisherAttestation ParsePublisherAttestation(
        byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, StrictDocumentOptions());
        var root = RequireExactObject(
            document.RootElement,
            PublisherPropertyNames,
            "PublisherAttestationShapeInvalid");

        return new(
            RequireString(root[0], "PublisherAttestationSchemaVersionInvalid"),
            RequireString(root[1], "PublisherInvalid"),
            RequireString(root[2], "PublisherRepositoryInvalid"),
            RequireString(root[3], "PublisherWorkflowRefInvalid"),
            RequireString(root[4], "PublisherWorkflowSha256Invalid"),
            RequireInt64(root[5], "PublisherRunIdInvalid"),
            RequireInt32(root[6], "PublisherRunAttemptInvalid"),
            RequireString(root[7], "PublisherProtectedEnvironmentInvalid"),
            RequireString(root[8], "PublisherApprovalEnvelopeSha256Invalid"),
            RequireGuid(root[9], "PublisherRecoveryIdInvalid"),
            RequireTimestamp(root[10], "PublisherIssuedAtInvalid"),
            RequireTimestamp(root[11], "PublisherExpiresAtInvalid"),
            RequireString(root[12], "PublisherMacSha256Invalid"));
    }

    private static void ValidateApproval(
        LlmTokenReservationRecoveryApproval approval,
        DateTimeOffset nowUtc)
    {
        if (!string.Equals(
                approval.SchemaVersion,
                LlmTokenReservationRecoveryProtocol.ApprovalSchemaVersion,
                StringComparison.Ordinal))
        {
            throw Source("ApprovalSchemaVersionUnsupported");
        }
        if (approval.RecoveryContractVersion !=
            LlmTokenReservationRecoveryProtocol.RecoveryContractVersion)
        {
            throw Source("RecoveryContractVersionUnsupported");
        }
        if (!string.Equals(
                approval.TransportVersion,
                LlmTokenReservationRecoveryProtocol.TransportVersion,
                StringComparison.Ordinal) ||
            !string.Equals(
                approval.HandlerVersion,
                LlmTokenReservationRecoveryProtocol.HandlerVersion,
                StringComparison.Ordinal) ||
            !string.Equals(
                approval.ReplayManifestSha256,
                LlmTokenReservationRecoveryProtocol.ReplayManifestSha256,
                StringComparison.Ordinal))
        {
            throw Source("ReplayTupleMismatch");
        }

        if (approval.DispatchNo <= 0 ||
            approval.ExpectedRunAttemptFencingToken <= 0 ||
            approval.ExpectedDispatchFencingToken <= 0)
        {
            throw Source("DispatchOrFencingValueInvalid");
        }

        ValidateHashes(approval);
        ValidateArithmetic(approval);
        ValidateFailurePair(approval);
        ValidateApprovalWindow(approval, nowUtc.ToUniversalTime());
    }

    private static void ValidateHashes(LlmTokenReservationRecoveryApproval approval)
    {
        if (!LlmTokenReservationRecoveryProtocol.IsLowercaseSha256(approval.OperationInputHash) ||
            !LlmTokenReservationRecoveryProtocol.IsLowercaseSha256(approval.RequestHash) ||
            !LlmTokenReservationRecoveryProtocol.IsLowercaseSha256(approval.ApprovalEvidenceSha256) ||
            !LlmTokenReservationRecoveryProtocol.IsLowercaseSha256(approval.ChangeTicketSha256) ||
            !LlmTokenReservationRecoveryProtocol.IsLowercaseSha256(approval.ActorSha256))
        {
            throw Source("ApprovalHashInvalid");
        }
    }

    private static void ValidateArithmetic(LlmTokenReservationRecoveryApproval approval)
    {
        if (approval.ReservedInputTokens < 0 ||
            approval.ReservedOutputTokens < 0 ||
            approval.ReservedTotalTokens <= 0 ||
            approval.ReservedInputTokens > approval.ReservedTotalTokens ||
            approval.ReservedOutputTokens !=
                approval.ReservedTotalTokens - approval.ReservedInputTokens ||
            approval.RunReservedInputTokensBefore < approval.ReservedInputTokens ||
            approval.RunReservedOutputTokensBefore < approval.ReservedOutputTokens ||
            approval.RunReservedTotalTokensBefore < approval.ReservedTotalTokens ||
            approval.RunReservedInputTokensBefore > approval.RunReservedTotalTokensBefore ||
            approval.RunReservedOutputTokensBefore !=
                approval.RunReservedTotalTokensBefore - approval.RunReservedInputTokensBefore ||
            approval.RunReservedInputTokensAfter !=
                approval.RunReservedInputTokensBefore - approval.ReservedInputTokens ||
            approval.RunReservedOutputTokensAfter !=
                approval.RunReservedOutputTokensBefore - approval.ReservedOutputTokens ||
            approval.RunReservedTotalTokensAfter !=
                approval.RunReservedTotalTokensBefore - approval.ReservedTotalTokens ||
            approval.RunReservedInputTokensAfter < 0 ||
            approval.RunReservedOutputTokensAfter < 0 ||
            approval.RunReservedTotalTokensAfter < 0 ||
            approval.RunReservedInputTokensAfter > approval.RunReservedTotalTokensAfter ||
            approval.RunReservedOutputTokensAfter !=
                approval.RunReservedTotalTokensAfter - approval.RunReservedInputTokensAfter)
        {
            throw Source("ReservationArithmeticInvalid");
        }
    }

    private static void ValidateFailurePair(LlmTokenReservationRecoveryApproval approval)
    {
        var allowed =
            string.Equals(
                approval.FailureClass,
                "local_request_buffer_admission",
                StringComparison.Ordinal) &&
            string.Equals(
                approval.ErrorCode,
                "request_buffer_unavailable",
                StringComparison.Ordinal) ||
            string.Equals(
                approval.FailureClass,
                "local_request_body_limit",
                StringComparison.Ordinal) &&
            string.Equals(
                approval.ErrorCode,
                "request_body_too_large",
                StringComparison.Ordinal);

        if (!allowed)
            throw Source("FailurePairNotRecoverable");
    }

    private static void ValidateApprovalWindow(
        LlmTokenReservationRecoveryApproval approval,
        DateTimeOffset nowUtc)
    {
        if (approval.ApprovalExpiresAt <= approval.ApprovalIssuedAt ||
            approval.ApprovalExpiresAt - approval.ApprovalIssuedAt >
                TimeSpan.FromSeconds(
                    LlmTokenReservationRecoveryProtocol.MaximumApprovalLifetimeSeconds))
        {
            throw Source("ApprovalWindowInvalid");
        }
        if (approval.ApprovalIssuedAt > nowUtc)
            throw Source("ApprovalIssuedInFuture");
        if (nowUtc >= approval.ApprovalExpiresAt)
            throw Source("ApprovalExpired");
    }

    private static void WritePublisherAttestationProperties(
        Utf8JsonWriter writer,
        LlmTokenReservationRecoveryPublisherAttestation attestation)
    {
        writer.WriteStartObject();
        writer.WriteString("schemaVersion", attestation.SchemaVersion);
        writer.WriteString("publisher", attestation.Publisher);
        writer.WriteString("repository", attestation.Repository);
        writer.WriteString("workflowRef", attestation.WorkflowRef);
        writer.WriteString("workflowSha256", attestation.WorkflowSha256);
        writer.WriteNumber("runId", attestation.RunId);
        writer.WriteNumber("runAttempt", attestation.RunAttempt);
        writer.WriteString("protectedEnvironment", attestation.ProtectedEnvironment);
        writer.WriteString("approvalEnvelopeSha256", attestation.ApprovalEnvelopeSha256);
        writer.WriteString("recoveryId", attestation.RecoveryId.ToString("D"));
        writer.WriteString(
            "issuedAt",
            LlmTokenReservationRecoveryProtocol.FormatTimestamp(attestation.IssuedAt));
        writer.WriteString(
            "expiresAt",
            LlmTokenReservationRecoveryProtocol.FormatTimestamp(attestation.ExpiresAt));
    }

    private static JsonDocumentOptions StrictDocumentOptions() => new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 8
    };

    private static JsonProperty[] RequireExactObject(
        JsonElement element,
        IReadOnlyList<string> expectedPropertyNames,
        string failureCode)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw Source(failureCode);

        var properties = element.EnumerateObject().ToArray();
        if (properties.Length != expectedPropertyNames.Count)
            throw Source(failureCode);

        for (var index = 0; index < properties.Length; index++)
        {
            if (!string.Equals(
                    properties[index].Name,
                    expectedPropertyNames[index],
                    StringComparison.Ordinal))
            {
                throw Source(failureCode);
            }
        }

        return properties;
    }

    private static string RequireString(JsonProperty property, string failureCode)
    {
        if (property.Value.ValueKind != JsonValueKind.String)
            throw Source(failureCode);
        var value = property.Value.GetString();
        if (string.IsNullOrWhiteSpace(value) || !string.Equals(value, value.Trim(), StringComparison.Ordinal))
            throw Source(failureCode);
        return value;
    }

    private static Guid RequireGuid(JsonProperty property, string failureCode)
    {
        var value = RequireString(property, failureCode);
        if (!LlmTokenReservationRecoveryProtocol.IsCanonicalGuid(value, out var guid))
            throw Source(failureCode);
        return guid;
    }

    private static DateTimeOffset RequireTimestamp(JsonProperty property, string failureCode)
    {
        var value = RequireString(property, failureCode);
        if (!LlmTokenReservationRecoveryProtocol.TryParseTimestamp(value, out var timestamp))
            throw Source(failureCode);
        return timestamp;
    }

    private static short RequireInt16(JsonProperty property, string failureCode)
    {
        if (property.Value.ValueKind != JsonValueKind.Number ||
            !property.Value.TryGetInt16(out var value))
        {
            throw Source(failureCode);
        }
        return value;
    }

    private static int RequireInt32(JsonProperty property, string failureCode)
    {
        if (property.Value.ValueKind != JsonValueKind.Number ||
            !property.Value.TryGetInt32(out var value))
        {
            throw Source(failureCode);
        }
        return value;
    }

    private static long RequireInt64(JsonProperty property, string failureCode)
    {
        if (property.Value.ValueKind != JsonValueKind.Number ||
            !property.Value.TryGetInt64(out var value))
        {
            throw Source(failureCode);
        }
        return value;
    }

    private static byte[] WriteCanonical(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = false,
            SkipValidation = false
        }))
        {
            write(writer);
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static async Task<byte[]> ReadBoundedFileAsync(
        string path,
        string failureCode,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.CompletedTask;
            return LlmTokenReservationRecoveryFileSafety.ReadStableRegularFile(
                path,
                LlmTokenReservationRecoveryProtocol.MaximumInputBytes,
                cancellationToken);
        }
        catch (RecoveryInputException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            throw Source(failureCode);
        }
    }

    private static RecoveryInputException Source(string code) =>
        new(RecoveryInputFailureKind.Source, code);

    private static RecoveryInputException Conflict(string code) =>
        new(RecoveryInputFailureKind.Conflict, code);
}


using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using CodingAgent.Application.Abstractions;

namespace CodingAgent.CommitRetentionRecovery;

internal static class CommitRetentionRecoveryJson
{
    private static readonly string[] ApprovalPropertyNames =
    [
        "schemaVersion",
        "recoveryContractVersion",
        "transportVersion",
        "handlerVersion",
        "replayManifestSha256",
        "recoveryId",
        "retentionId",
        "expectedRevision",
        "jobId",
        "runId",
        "runAttemptId",
        "workspaceId",
        "workspaceGeneration",
        "repositoryIdentity",
        "sourceLockIdentity",
        "referenceName",
        "expectedObjectId",
        "expectedAdmissionControlVersion",
        "admissionFreezeEvidenceSha256",
        "workerDrainEvidenceSha256",
        "workerFenceEvidenceSha256",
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

    internal static async Task<CommitRetentionRecoveryApprovalDocument> LoadApprovalAsync(
        string path,
        string expectedSha256,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var rawBytes = await ReadBoundedFileAsync(path, "ApprovalEnvelopeReadFailure", cancellationToken);
        if (!CommitRetentionRecoveryProtocol.IsLowercaseSha256(expectedSha256))
            throw Source("ApprovalEnvelopeExpectedSha256Invalid");

        var rawSha256 = CommitRetentionRecoveryProtocol.ComputeSha256Hex(rawBytes);
        if (!FixedTimeHexEquals(rawSha256, expectedSha256))
            throw Conflict("ApprovalEnvelopeSha256Mismatch");

        CommitRetentionRecoveryApproval approval;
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
        if (!FixedTimeHexEquals(
                CommitRetentionRecoveryProtocol.ComputeSha256Hex(canonicalBytes),
                expectedSha256))
        {
            throw Conflict("CanonicalApprovalEnvelopeSha256Mismatch");
        }

        ValidateApproval(approval, nowUtc);
        return new(approval, expectedSha256, canonicalBytes);
    }

    internal static async Task<CommitRetentionRecoveryPublisherAttestation> LoadPublisherAttestationAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var rawBytes = await ReadBoundedFileAsync(
            path,
            "PublisherAttestationReadFailure",
            cancellationToken);
        CommitRetentionRecoveryPublisherAttestation attestation;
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

        if (!rawBytes.AsSpan().SequenceEqual(SerializePublisherAttestation(attestation)))
            throw Source("PublisherAttestationNotCanonical");
        return attestation;
    }

    internal static byte[] SerializeApproval(CommitRetentionRecoveryApproval approval)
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
            writer.WriteString("retentionId", approval.RetentionId.ToString("D"));
            writer.WriteNumber("expectedRevision", approval.ExpectedRevision);
            writer.WriteString("jobId", approval.JobId.ToString("D"));
            writer.WriteString("runId", approval.RunId.ToString("D"));
            writer.WriteString("runAttemptId", approval.RunAttemptId.ToString("D"));
            writer.WriteString("workspaceId", approval.WorkspaceId.ToString("D"));
            writer.WriteString("workspaceGeneration", approval.WorkspaceGeneration.ToString("D"));
            writer.WriteString("repositoryIdentity", approval.RepositoryIdentity);
            writer.WriteString("sourceLockIdentity", approval.SourceLockIdentity);
            writer.WriteString("referenceName", approval.ReferenceName);
            writer.WriteString("expectedObjectId", approval.ExpectedObjectId);
            writer.WriteNumber(
                "expectedAdmissionControlVersion",
                approval.ExpectedAdmissionControlVersion);
            writer.WriteString(
                "admissionFreezeEvidenceSha256",
                approval.AdmissionFreezeEvidenceSha256);
            writer.WriteString("workerDrainEvidenceSha256", approval.WorkerDrainEvidenceSha256);
            writer.WriteString("workerFenceEvidenceSha256", approval.WorkerFenceEvidenceSha256);
            writer.WriteString("approvalEvidenceSha256", approval.ApprovalEvidenceSha256);
            writer.WriteString("changeTicketSha256", approval.ChangeTicketSha256);
            writer.WriteString("actorSha256", approval.ActorSha256);
            writer.WriteString(
                "approvalIssuedAt",
                CommitRetentionRecoveryProtocol.FormatTimestamp(approval.ApprovalIssuedAt));
            writer.WriteString(
                "approvalExpiresAt",
                CommitRetentionRecoveryProtocol.FormatTimestamp(approval.ApprovalExpiresAt));
            writer.WriteEndObject();
        });
    }

    internal static byte[] SerializePublisherAttestation(
        CommitRetentionRecoveryPublisherAttestation attestation)
    {
        ArgumentNullException.ThrowIfNull(attestation);
        return WriteCanonical(writer =>
        {
            writer.WriteStartObject();
            WritePublisherClaims(writer, attestation);
            writer.WriteString("macSha256", attestation.MacSha256);
            writer.WriteEndObject();
        });
    }

    internal static string ComputePublisherMacSha256(
        CommitRetentionRecoveryPublisherAttestation attestation,
        ReadOnlySpan<byte> key)
    {
        ArgumentNullException.ThrowIfNull(attestation);
        var claims = WriteCanonical(writer =>
        {
            writer.WriteStartObject();
            WritePublisherClaims(writer, attestation);
            writer.WriteEndObject();
        });
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, claims));
    }

    internal static byte[] SerializeEvidence(CommitRetentionRecoveryEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        return WriteCanonical(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("schemaVersion", evidence.SchemaVersion);
            writer.WriteString("approvalEnvelopeSha256", evidence.ApprovalEnvelopeSha256);
            writer.WriteString("recoveryId", evidence.RecoveryId.ToString("D"));
            writer.WriteString("retentionId", evidence.RetentionId.ToString("D"));
            writer.WriteString("repositoryIdentity", evidence.RepositoryIdentity);
            writer.WriteString("referenceName", evidence.ReferenceName);
            writer.WriteString("expectedObjectId", evidence.ExpectedObjectId);
            writer.WriteBoolean("wasRecorded", evidence.WasRecorded);
            writer.WriteNumber("resultingRevision", evidence.ResultingRevision);
            writer.WriteNumber("resultingStatus", evidence.ResultingStatus);
            writer.WriteString(
                "recordedAt",
                CommitRetentionRecoveryProtocol.FormatTimestamp(evidence.RecordedAt));
            writer.WriteNumber("beforeStatus", (byte)evidence.BeforeStatus);
            WriteNullableString(writer, "beforeObjectId", evidence.BeforeObjectId);
            writer.WriteNumber("deleteStatus", (byte)evidence.DeleteStatus);
            writer.WriteNumber("afterStatus", (byte)evidence.AfterStatus);
            WriteNullableString(writer, "afterObjectId", evidence.AfterObjectId);
            writer.WriteString("outcomeCode", evidence.OutcomeCode);
            writer.WriteBoolean("completed", evidence.Completed);
            writer.WriteEndObject();
        });
    }

    private static CommitRetentionRecoveryApproval ParseApproval(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, StrictDocumentOptions());
        var properties = RequireExactObject(
            document.RootElement,
            ApprovalPropertyNames,
            "ApprovalEnvelopeShapeInvalid");
        return new(
            RequireString(properties[0], "ApprovalSchemaVersionInvalid"),
            RequireInt16(properties[1], "RecoveryContractVersionInvalid"),
            RequireString(properties[2], "TransportVersionInvalid"),
            RequireString(properties[3], "HandlerVersionInvalid"),
            RequireString(properties[4], "ReplayManifestSha256Invalid"),
            RequireGuid(properties[5], "RecoveryIdInvalid"),
            RequireGuid(properties[6], "RetentionIdInvalid"),
            RequireInt64(properties[7], "ExpectedRevisionInvalid"),
            RequireGuid(properties[8], "JobIdInvalid"),
            RequireGuid(properties[9], "RunIdInvalid"),
            RequireGuid(properties[10], "RunAttemptIdInvalid"),
            RequireGuid(properties[11], "WorkspaceIdInvalid"),
            RequireGuid(properties[12], "WorkspaceGenerationInvalid"),
            RequireString(properties[13], "RepositoryIdentityInvalid"),
            RequireString(properties[14], "SourceLockIdentityInvalid"),
            RequireString(properties[15], "ReferenceNameInvalid"),
            RequireString(properties[16], "ExpectedObjectIdInvalid"),
            RequireInt64(properties[17], "ExpectedAdmissionControlVersionInvalid"),
            RequireString(properties[18], "AdmissionFreezeEvidenceSha256Invalid"),
            RequireString(properties[19], "WorkerDrainEvidenceSha256Invalid"),
            RequireString(properties[20], "WorkerFenceEvidenceSha256Invalid"),
            RequireString(properties[21], "ApprovalEvidenceSha256Invalid"),
            RequireString(properties[22], "ChangeTicketSha256Invalid"),
            RequireString(properties[23], "ActorSha256Invalid"),
            RequireTimestamp(properties[24], "ApprovalIssuedAtInvalid"),
            RequireTimestamp(properties[25], "ApprovalExpiresAtInvalid"));
    }

    private static CommitRetentionRecoveryPublisherAttestation ParsePublisherAttestation(
        byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, StrictDocumentOptions());
        var properties = RequireExactObject(
            document.RootElement,
            PublisherPropertyNames,
            "PublisherAttestationShapeInvalid");
        return new(
            RequireString(properties[0], "PublisherAttestationSchemaInvalid"),
            RequireString(properties[1], "PublisherInvalid"),
            RequireString(properties[2], "PublisherRepositoryInvalid"),
            RequireString(properties[3], "PublisherWorkflowRefInvalid"),
            RequireString(properties[4], "PublisherWorkflowSha256Invalid"),
            RequireInt64(properties[5], "PublisherRunIdInvalid"),
            RequireInt32(properties[6], "PublisherRunAttemptInvalid"),
            RequireString(properties[7], "PublisherEnvironmentInvalid"),
            RequireString(properties[8], "PublisherApprovalSha256Invalid"),
            RequireGuid(properties[9], "PublisherRecoveryIdInvalid"),
            RequireTimestamp(properties[10], "PublisherIssuedAtInvalid"),
            RequireTimestamp(properties[11], "PublisherExpiresAtInvalid"),
            RequireString(properties[12], "PublisherMacSha256Invalid"));
    }

    private static void ValidateApproval(
        CommitRetentionRecoveryApproval approval,
        DateTimeOffset nowUtc)
    {
        if (!string.Equals(
                approval.SchemaVersion,
                CommitRetentionRecoveryProtocol.ApprovalSchemaVersion,
                StringComparison.Ordinal))
            throw Source("ApprovalSchemaVersionUnsupported");
        if (approval.RecoveryContractVersion != CommitRetentionRecoveryProtocol.RecoveryContractVersion)
            throw Source("RecoveryContractVersionUnsupported");
        if (!string.Equals(
                approval.TransportVersion,
                CommitRetentionRecoveryProtocol.TransportVersion,
                StringComparison.Ordinal) ||
            !string.Equals(
                approval.HandlerVersion,
                CommitRetentionRecoveryProtocol.HandlerVersion,
                StringComparison.Ordinal) ||
            !string.Equals(
                approval.ReplayManifestSha256,
                CommitRetentionRecoveryProtocol.ReplayManifestSha256,
                StringComparison.Ordinal))
        {
            throw Source("ReplayContractMismatch");
        }

        if (approval.RecoveryId == Guid.Empty || approval.RetentionId == Guid.Empty ||
            approval.JobId == Guid.Empty || approval.RunId == Guid.Empty ||
            approval.RunAttemptId == Guid.Empty || approval.WorkspaceId == Guid.Empty ||
            approval.WorkspaceGeneration == Guid.Empty)
            throw Source("ApprovalIdentityInvalid");
        if (approval.ExpectedRevision < 0 || approval.ExpectedAdmissionControlVersion < 1)
            throw Source("ApprovalVersionInvalid");
        if (!CommitRetentionRecoveryProtocol.IsLowercaseSha256(approval.RepositoryIdentity) ||
            !CommitRetentionRecoveryProtocol.IsLowercaseHex(approval.ExpectedObjectId, 40, 64) ||
            !CommitRetentionRecoveryProtocol.IsLowercaseSha256(approval.AdmissionFreezeEvidenceSha256) ||
            !CommitRetentionRecoveryProtocol.IsLowercaseSha256(approval.WorkerDrainEvidenceSha256) ||
            !CommitRetentionRecoveryProtocol.IsLowercaseSha256(approval.WorkerFenceEvidenceSha256) ||
            !CommitRetentionRecoveryProtocol.IsLowercaseSha256(approval.ApprovalEvidenceSha256) ||
            !CommitRetentionRecoveryProtocol.IsLowercaseSha256(approval.ChangeTicketSha256) ||
            !CommitRetentionRecoveryProtocol.IsLowercaseSha256(approval.ActorSha256))
        {
            throw Source("ApprovalDigestInvalid");
        }

        string normalizedSourceIdentity;
        try
        {
            normalizedSourceIdentity = SourceMutationIdentity.Normalize(approval.SourceLockIdentity);
        }
        catch (ArgumentException)
        {
            throw Source("SourceLockIdentityInvalid");
        }
        if (!string.Equals(
                normalizedSourceIdentity,
                approval.SourceLockIdentity,
                StringComparison.Ordinal))
            throw Source("SourceLockIdentityNotCanonical");
        if (!IsSafeBranchReference(approval.ReferenceName))
            throw Source("ReferenceNameInvalid");

        nowUtc = nowUtc.ToUniversalTime();
        if (approval.ApprovalExpiresAt <= approval.ApprovalIssuedAt ||
            approval.ApprovalExpiresAt - approval.ApprovalIssuedAt >
                TimeSpan.FromSeconds(CommitRetentionRecoveryProtocol.MaximumApprovalLifetimeSeconds) ||
            approval.ApprovalIssuedAt > nowUtc ||
            nowUtc >= approval.ApprovalExpiresAt)
        {
            throw Conflict("ApprovalExpiredOrInvalid");
        }
    }

    private static bool IsSafeBranchReference(string value) =>
        value.StartsWith("refs/heads/", StringComparison.Ordinal) &&
        value.Length is >= 12 and <= 768 &&
        !value.Any(character => character <= ' ' || character == 127) &&
        !value.Contains("..", StringComparison.Ordinal) &&
        !value.Contains("@{", StringComparison.Ordinal) &&
        !value.Contains("//", StringComparison.Ordinal) &&
        !value.Contains("/.", StringComparison.Ordinal) &&
        !value.EndsWith(".", StringComparison.Ordinal) &&
        !value.EndsWith("/", StringComparison.Ordinal) &&
        !value.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) &&
        !value.Contains(".lock/", StringComparison.OrdinalIgnoreCase) &&
        value.IndexOfAny(['~', '^', ':', '?', '*', '[', '\\']) < 0;

    private static void WritePublisherClaims(
        Utf8JsonWriter writer,
        CommitRetentionRecoveryPublisherAttestation attestation)
    {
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
        writer.WriteString("issuedAt", CommitRetentionRecoveryProtocol.FormatTimestamp(attestation.IssuedAt));
        writer.WriteString("expiresAt", CommitRetentionRecoveryProtocol.FormatTimestamp(attestation.ExpiresAt));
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
            if (!string.Equals(properties[index].Name, expectedPropertyNames[index], StringComparison.Ordinal))
                throw Source(failureCode);
        }
        return properties;
    }

    private static string RequireString(JsonProperty property, string failureCode)
    {
        if (property.Value.ValueKind != JsonValueKind.String)
            throw Source(failureCode);
        var value = property.Value.GetString();
        if (string.IsNullOrWhiteSpace(value) ||
            !string.Equals(value, value.Trim(), StringComparison.Ordinal))
            throw Source(failureCode);
        return value;
    }

    private static Guid RequireGuid(JsonProperty property, string failureCode)
    {
        var value = RequireString(property, failureCode);
        if (!CommitRetentionRecoveryProtocol.IsCanonicalGuid(value, out var guid))
            throw Source(failureCode);
        return guid;
    }

    private static DateTimeOffset RequireTimestamp(JsonProperty property, string failureCode)
    {
        var value = RequireString(property, failureCode);
        if (!CommitRetentionRecoveryProtocol.TryParseTimestamp(value, out var timestamp))
            throw Source(failureCode);
        return timestamp;
    }

    private static short RequireInt16(JsonProperty property, string failureCode)
    {
        if (property.Value.ValueKind != JsonValueKind.Number ||
            !property.Value.TryGetInt16(out var value))
            throw Source(failureCode);
        return value;
    }

    private static int RequireInt32(JsonProperty property, string failureCode)
    {
        if (property.Value.ValueKind != JsonValueKind.Number ||
            !property.Value.TryGetInt32(out var value))
            throw Source(failureCode);
        return value;
    }

    private static long RequireInt64(JsonProperty property, string failureCode)
    {
        if (property.Value.ValueKind != JsonValueKind.Number ||
            !property.Value.TryGetInt64(out var value))
            throw Source(failureCode);
        return value;
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string propertyName, string? value)
    {
        if (value is null)
            writer.WriteNull(propertyName);
        else
            writer.WriteString(propertyName, value);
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
            return CommitRetentionRecoveryFileSafety.ReadStableRegularFile(
                path,
                CommitRetentionRecoveryProtocol.MaximumInputBytes,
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

    private static bool FixedTimeHexEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(left),
            Convert.FromHexString(right));

    private static RecoveryInputException Source(string code) =>
        new(RecoveryInputFailureKind.Source, code);

    private static RecoveryInputException Conflict(string code) =>
        new(RecoveryInputFailureKind.Conflict, code);
}

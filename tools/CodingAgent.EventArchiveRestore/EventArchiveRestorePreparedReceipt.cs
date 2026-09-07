using System.Security.Cryptography;
using System.Text.Json;
using CodingAgent.EventArchive;

namespace CodingAgent.EventArchiveRestore;

internal static class EventArchiveRestorePreparedReceiptManager
{
    public const string LegacySchemaVersion = "coding-agent-event-archive-restore-prepared-receipt/v1";
    public const string RuntimePolicySchemaVersion =
        "coding-agent-event-archive-restore-prepared-receipt/v2";
    public const string SchemaVersion = "coding-agent-event-archive-restore-prepared-receipt/v3";
    private const string AuthenticationLabel =
        "coding-agent-event-archive-restore-prepared-receipt/authentication/v1";
    private const int MaximumReceiptBytes = 8 * 1024 * 1024;

    public static string GetPath(EventArchiveRestoreOptions options) =>
        EventArchivePathSafety.NormalizePath(options.EvidencePath + ".prepared.json");

    public static async Task<EventArchiveRestoreVerifiedPreparedReceipt> WriteAsync(
        EventArchiveRestoreOptions options,
        EventArchiveRestorePreparedReceiptUnsigned unsigned,
        byte[] evidenceKey,
        CancellationToken cancellationToken)
    {
        var authentication = EventArchiveRestoreEvidenceManager.ComputeAuthentication(
            unsigned,
            evidenceKey,
            AuthenticationLabel);
        var receipt = new EventArchiveRestorePreparedReceipt(
            unsigned.SchemaVersion,
            unsigned.RestoreId,
            unsigned.StartedAtUtc,
            unsigned.PreparedAtUtc,
            unsigned.Subject,
            unsigned.Target,
            unsigned.Execution,
            unsigned.PreflightVerification,
            unsigned.Integrity,
            unsigned.Limitations,
            authentication,
            unsigned.RuntimePolicy,
            unsigned.RuntimeObservation);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            receipt,
            EventArchiveJson.CreatePersistenceOptions(indented: true));
        byte[]? hash = null;
        try
        {
            hash = SHA256.HashData(bytes);
            await EventArchivePathSafety.WriteDetachedFileAtomicallyAsync(
                options.ArchivePath,
                GetPath(options),
                bytes,
                "Restore prepared receipt",
                cancellationToken);
            return new EventArchiveRestoreVerifiedPreparedReceipt(
                receipt,
                Convert.ToHexString(hash));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (hash is not null) CryptographicOperations.ZeroMemory(hash);
        }
    }

    public static async Task<EventArchiveRestoreVerifiedPreparedReceipt> ReadVerifiedAsync(
        EventArchiveRestoreOptions options,
        byte[] evidenceKey,
        CancellationToken cancellationToken)
    {
        var path = GetPath(options);
        if (!File.Exists(path))
            throw new EventArchiveReadWriteException("The restore prepared receipt file does not exist.");
        var bytes = await EventArchivePathSafety.ReadBoundedFileAsync(
            path,
            MaximumReceiptBytes,
            "The restore prepared receipt file",
            cancellationToken);
        byte[]? hash = null;
        try
        {
            EventArchiveRestorePreparedReceipt receipt;
            try
            {
                receipt = JsonSerializer.Deserialize<EventArchiveRestorePreparedReceipt>(
                    bytes,
                    EventArchiveJson.CreatePersistenceOptions())
                    ?? throw new EventArchiveIntegrityException("The restore prepared receipt is empty.");
            }
            catch (JsonException exception)
            {
                throw new EventArchiveIntegrityException(
                    "The restore prepared receipt contains invalid JSON.",
                    exception);
            }

            if (!ValidateShape(receipt) || !VerifyAuthentication(receipt, evidenceKey))
            {
                throw new EventArchiveIntegrityException(
                    "The restore prepared receipt shape or authentication is invalid.");
            }
            hash = SHA256.HashData(bytes);
            return new EventArchiveRestoreVerifiedPreparedReceipt(
                receipt,
                Convert.ToHexString(hash));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (hash is not null) CryptographicOperations.ZeroMemory(hash);
        }
    }

    private static bool ValidateShape(EventArchiveRestorePreparedReceipt receipt)
    {
        if (receipt.PreparedAtUtc < receipt.StartedAtUtc ||
            !EventArchiveRestoreEvidenceManager.ValidateCoreShape(
                receipt.RestoreId,
                receipt.StartedAtUtc,
                receipt.Subject,
                receipt.Target,
                receipt.Execution,
                receipt.PreflightVerification,
                receipt.Integrity,
                receipt.Limitations) ||
            receipt.Authentication is null ||
            !string.Equals(
                receipt.Authentication.Algorithm,
                EventArchiveRestoreEvidenceManager.AuthenticationAlgorithm,
                StringComparison.Ordinal) ||
            !EventArchiveRestoreEvidenceManager.IsUpperHex(receipt.Authentication.KeyId, 16) ||
            !EventArchiveRestoreEvidenceManager.IsUpperHex(receipt.Authentication.EvidenceHmacSha256, 32))
        {
            return false;
        }

        if (string.Equals(receipt.SchemaVersion, LegacySchemaVersion, StringComparison.Ordinal))
            return receipt.RuntimePolicy is null && receipt.RuntimeObservation is null;
        if (string.Equals(
                receipt.SchemaVersion,
                RuntimePolicySchemaVersion,
                StringComparison.Ordinal))
        {
            return EventArchiveRestoreRuntimePolicyManager.Validate(receipt.RuntimePolicy) &&
                   receipt.RuntimeObservation is null;
        }
        return string.Equals(receipt.SchemaVersion, SchemaVersion, StringComparison.Ordinal) &&
               EventArchiveRestoreRuntimePolicyManager.Validate(receipt.RuntimePolicy) &&
               EventArchiveRestoreRuntimeObservationManager.BindsPolicy(
                   receipt.RuntimeObservation,
                   receipt.RuntimePolicy);
    }

    private static bool VerifyAuthentication(
        EventArchiveRestorePreparedReceipt receipt,
        byte[] evidenceKey)
    {
        object unsigned;
        if (string.Equals(receipt.SchemaVersion, LegacySchemaVersion, StringComparison.Ordinal))
        {
            unsigned = new EventArchiveRestorePreparedReceiptUnsignedV1(
                receipt.SchemaVersion,
                receipt.RestoreId,
                receipt.StartedAtUtc,
                receipt.PreparedAtUtc,
                receipt.Subject,
                receipt.Target,
                receipt.Execution,
                receipt.PreflightVerification,
                receipt.Integrity,
                receipt.Limitations);
        }
        else if (string.Equals(
                     receipt.SchemaVersion,
                     RuntimePolicySchemaVersion,
                     StringComparison.Ordinal))
        {
            if (receipt.RuntimePolicy is null || receipt.RuntimeObservation is not null) return false;
            unsigned = new EventArchiveRestorePreparedReceiptUnsignedV2(
                receipt.SchemaVersion,
                receipt.RestoreId,
                receipt.StartedAtUtc,
                receipt.PreparedAtUtc,
                receipt.Subject,
                receipt.Target,
                receipt.Execution,
                receipt.PreflightVerification,
                receipt.Integrity,
                receipt.Limitations,
                receipt.RuntimePolicy);
        }
        else
        {
            if (receipt.RuntimePolicy is null || receipt.RuntimeObservation is null) return false;
            unsigned = new EventArchiveRestorePreparedReceiptUnsigned(
                receipt.SchemaVersion,
                receipt.RestoreId,
                receipt.StartedAtUtc,
                receipt.PreparedAtUtc,
                receipt.Subject,
                receipt.Target,
                receipt.Execution,
                receipt.PreflightVerification,
                receipt.Integrity,
                receipt.Limitations,
                receipt.RuntimePolicy,
                receipt.RuntimeObservation);
        }
        var expected = EventArchiveRestoreEvidenceManager.ComputeAuthentication(
            unsigned,
            evidenceKey,
            AuthenticationLabel);
        return string.Equals(receipt.Authentication.KeyId, expected.KeyId, StringComparison.Ordinal) &&
               EventArchiveCrypto.FixedTimeEqualsHex(
                   receipt.Authentication.EvidenceHmacSha256,
                   expected.EvidenceHmacSha256);
    }
}

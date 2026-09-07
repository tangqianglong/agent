using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.EventArchive;

namespace CodingAgent.EventArchiveRestore;

internal static class EventArchiveRestoreEvidenceManager
{
    public const string LegacySchemaVersion = "coding-agent-event-archive-restore-evidence/v1";
    public const string PostCommitSchemaVersion = "coding-agent-event-archive-restore-evidence/v2";
    public const string RuntimePolicySchemaVersion = "coding-agent-event-archive-restore-evidence/v3";
    public const string SchemaVersion = "coding-agent-event-archive-restore-evidence/v4";
    public const string CheckSchemaVersion = "coding-agent-event-archive-restore-evidence-check/v4";
    public const string AuthenticationAlgorithm = "HMAC-SHA256 labeled derivation/v1";
    public const string DirectPublicationMode = "direct-post-commit-readback";
    public const string RecoveredPublicationMode = "recovered-post-commit-readback";
    private const string AuthenticationLabel =
        "coding-agent-event-archive-restore-evidence/authentication/v1";
    private const int MaximumEvidenceBytes = 8 * 1024 * 1024;

    public static async Task<EventArchiveRestoreEvidence> WriteAsync(
        EventArchiveRestoreOptions options,
        EventArchiveRestoreEvidenceUnsigned unsigned,
        byte[] evidenceKey,
        CancellationToken cancellationToken)
    {
        var authentication = ComputeAuthentication(unsigned, evidenceKey, AuthenticationLabel);
        var evidence = new EventArchiveRestoreEvidence(
            unsigned.SchemaVersion,
            unsigned.RestoreId,
            unsigned.StartedAtUtc,
            unsigned.CompletedAtUtc,
            unsigned.Subject,
            unsigned.Target,
            unsigned.Execution,
            unsigned.PreflightVerification,
            unsigned.Integrity,
            unsigned.Limitations,
            unsigned.Publication,
            authentication,
            unsigned.RuntimePolicy,
            unsigned.RuntimeObservation);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            evidence,
            EventArchiveJson.CreatePersistenceOptions(indented: true));
        try
        {
            await EventArchivePathSafety.WriteDetachedFileAtomicallyAsync(
                options.ArchivePath,
                options.EvidencePath,
                bytes,
                cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
        return evidence;
    }

    public static async Task<EventArchiveRestoreEvidenceCheckReport> VerifyAsync(
        EventArchiveRestoreOptions options,
        byte[] evidenceKey,
        CancellationToken cancellationToken)
    {
        var path = EventArchivePathSafety.NormalizePath(options.EvidencePath);
        if (!File.Exists(path))
            throw new EventArchiveReadWriteException("The restore evidence file does not exist.");
        var bytes = await EventArchivePathSafety.ReadBoundedFileAsync(
            path,
            MaximumEvidenceBytes,
            "The restore evidence file",
            cancellationToken);
        try
        {
            EventArchiveRestoreEvidence evidence;
            try
            {
                evidence = JsonSerializer.Deserialize<EventArchiveRestoreEvidence>(
                    bytes,
                    EventArchiveJson.CreatePersistenceOptions())
                    ?? throw new EventArchiveIntegrityException("The restore evidence is empty.");
            }
            catch (JsonException exception)
            {
                throw new EventArchiveIntegrityException("The restore evidence contains invalid JSON.", exception);
            }

            var shapeValid = ValidateShape(evidence);
            var authenticationValid = shapeValid && VerifyAuthentication(evidence, evidenceKey);
            var preparedReceiptRequired =
                string.Equals(evidence.SchemaVersion, PostCommitSchemaVersion, StringComparison.Ordinal) ||
                string.Equals(evidence.SchemaVersion, RuntimePolicySchemaVersion, StringComparison.Ordinal) ||
                string.Equals(evidence.SchemaVersion, SchemaVersion, StringComparison.Ordinal);
            var runtimePolicyRequired =
                string.Equals(evidence.SchemaVersion, RuntimePolicySchemaVersion, StringComparison.Ordinal) ||
                string.Equals(evidence.SchemaVersion, SchemaVersion, StringComparison.Ordinal);
            var runtimeObservationRequired = string.Equals(
                evidence.SchemaVersion,
                SchemaVersion,
                StringComparison.Ordinal);
            var runtimePolicyValid = ValidateRuntimePolicyBinding(evidence);
            var runtimeObservationValid = ValidateRuntimeObservationBinding(evidence);
            var preparedReceiptValid = !preparedReceiptRequired;
            if (authenticationValid && preparedReceiptRequired)
            {
                try
                {
                    var verified = await EventArchiveRestorePreparedReceiptManager.ReadVerifiedAsync(
                        options,
                        evidenceKey,
                        cancellationToken);
                    preparedReceiptValid = EvidenceMatchesPreparedReceipt(evidence, verified);
                }
                catch (Exception exception) when (exception is EventArchiveIntegrityException or
                    EventArchiveReadWriteException or IOException or UnauthorizedAccessException)
                {
                    preparedReceiptValid = false;
                }
            }

            var publicationValid = !preparedReceiptRequired || ValidatePublication(evidence);
            var integrityClean = evidence.Integrity?.IsClean == true;
            var isClean = authenticationValid && integrityClean && preparedReceiptValid &&
                          publicationValid && runtimePolicyValid && runtimeObservationValid;
            return new EventArchiveRestoreEvidenceCheckReport(
                CheckSchemaVersion,
                evidence.RestoreId,
                evidence.Subject?.ArchiveId ?? Guid.Empty,
                ReadOnly: true,
                authenticationValid,
                integrityClean,
                preparedReceiptRequired,
                preparedReceiptValid,
                publicationValid,
                runtimePolicyRequired,
                runtimePolicyValid,
                runtimeObservationRequired,
                runtimeObservationValid,
                isClean);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal static EventArchiveRestoreEvidenceAuthentication ComputeAuthentication(
        object unsigned,
        byte[] evidenceKey,
        string labelValue)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            unsigned,
            EventArchiveJson.CreatePersistenceOptions());
        var label = Encoding.UTF8.GetBytes(labelValue);
        var derivedKey = HMACSHA256.HashData(evidenceKey, label);
        byte[]? digest = null;
        try
        {
            digest = HMACSHA256.HashData(derivedKey, payload);
            return new EventArchiveRestoreEvidenceAuthentication(
                AuthenticationAlgorithm,
                EventArchiveCrypto.ComputeKeyId(evidenceKey),
                Convert.ToHexString(digest));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
            CryptographicOperations.ZeroMemory(label);
            CryptographicOperations.ZeroMemory(derivedKey);
            if (digest is not null) CryptographicOperations.ZeroMemory(digest);
        }
    }

    internal static bool ValidateCoreShape(
        Guid restoreId,
        DateTimeOffset startedAtUtc,
        EventArchiveRestoreSubject? subject,
        EventArchiveRestoreTarget? target,
        EventArchiveRestoreExecution? execution,
        EventArchiveVerificationReport? preflightVerification,
        EventArchiveRestoreIntegrity? integrity,
        IReadOnlyList<string>? limitations) =>
        restoreId != Guid.Empty &&
        startedAtUtc != default &&
        subject is not null &&
        subject.ArchiveId != Guid.Empty &&
        !string.IsNullOrWhiteSpace(subject.ManifestSchemaVersion) &&
        IsUpperHex(subject.ManifestSha256, 32) &&
        IsUpperHex(subject.ArchiveContentTreeSha256, 32) &&
        subject.ArchiveContentTreeEntries > 0 &&
        IsUpperHex(subject.ArchiveKeyId, 16) &&
        target is not null &&
        Enum.TryParse<EventArchiveRestoreTargetProvider>(target.Provider, out _) &&
        IsUpperHex(target.IdentityHmacSha256, 32) &&
        IsUpperHex(target.IntentMarkerSha256, 32) &&
        target.InitiallyEmpty &&
        !target.ExistingRowsMutationEnabled &&
        !target.SchemaMutationEnabled &&
        execution is not null &&
        execution.ArchiveReadOnly &&
        !execution.SourceMutationEnabled &&
        execution.TargetMutationEnabled &&
        execution.FullArchiveReadPasses == 3 &&
        execution.Jobs >= 0 &&
        execution.Events >= 0 &&
        IsUpperHex(execution.ExpectedSemanticHmacSha256, 32) &&
        IsUpperHex(execution.RestoredSemanticHmacSha256, 32) &&
        EventArchiveCrypto.FixedTimeEqualsHex(
            execution.ExpectedSemanticHmacSha256,
            execution.RestoredSemanticHmacSha256) &&
        preflightVerification is not null &&
        preflightVerification.ReadOnly &&
        !preflightVerification.RestoreMutationEnabled &&
        preflightVerification.Integrity.IsClean &&
        integrity is not null &&
        integrity.PreflightVerificationClean &&
        integrity.ArchiveStableAcrossPasses &&
        integrity.TargetInitiallyEmpty &&
        integrity.RestoredJobCountMatches &&
        integrity.RestoredEventCountMatches &&
        integrity.RestoredSemanticHmacMatches &&
        integrity.IsClean &&
        limitations is { Count: > 0 } &&
        limitations.All(item => !string.IsNullOrWhiteSpace(item));

    private static bool ValidateShape(EventArchiveRestoreEvidence evidence)
    {
        if (!ValidateCoreShape(
                evidence.RestoreId,
                evidence.StartedAtUtc,
                evidence.Subject,
                evidence.Target,
                evidence.Execution,
                evidence.PreflightVerification,
                evidence.Integrity,
                evidence.Limitations) ||
            evidence.CompletedAtUtc < evidence.StartedAtUtc ||
            evidence.Authentication is null ||
            !string.Equals(evidence.Authentication.Algorithm, AuthenticationAlgorithm, StringComparison.Ordinal) ||
            !IsUpperHex(evidence.Authentication.KeyId, 16) ||
            !IsUpperHex(evidence.Authentication.EvidenceHmacSha256, 32))
        {
            return false;
        }

        if (string.Equals(evidence.SchemaVersion, LegacySchemaVersion, StringComparison.Ordinal))
        {
            return evidence.Publication is null && evidence.RuntimePolicy is null &&
                   evidence.RuntimeObservation is null;
        }
        if (string.Equals(evidence.SchemaVersion, PostCommitSchemaVersion, StringComparison.Ordinal))
        {
            return evidence.RuntimePolicy is null && evidence.RuntimeObservation is null &&
                   ValidatePublication(evidence);
        }
        if (string.Equals(evidence.SchemaVersion, RuntimePolicySchemaVersion, StringComparison.Ordinal))
        {
            return evidence.RuntimeObservation is null &&
                   ValidateRuntimePolicyBinding(evidence) &&
                   ValidatePublication(evidence);
        }
        return string.Equals(evidence.SchemaVersion, SchemaVersion, StringComparison.Ordinal) &&
               ValidateRuntimePolicyBinding(evidence) &&
               ValidateRuntimeObservationBinding(evidence) &&
               ValidatePublication(evidence);
    }

    private static bool ValidatePublication(EventArchiveRestoreEvidence evidence)
    {
        var publication = evidence.Publication;
        if (publication is null ||
            !IsUpperHex(publication.PreparedReceiptSha256, 32) ||
            !publication.PreparedReceiptAuthenticationValid ||
            publication.PostCommitTargetVerifiedAtUtc < evidence.StartedAtUtc ||
            publication.EvidencePublishedAtUtc < publication.PostCommitTargetVerifiedAtUtc)
        {
            return false;
        }

        if (string.Equals(evidence.SchemaVersion, PostCommitSchemaVersion, StringComparison.Ordinal))
        {
            if (!string.Equals(
                    publication.PreparedReceiptSchemaVersion,
                    EventArchiveRestorePreparedReceiptManager.LegacySchemaVersion,
                    StringComparison.Ordinal) ||
                publication.PublicationRuntimePolicy is not null ||
                publication.RuntimePolicyReadPasses is not null ||
                publication.RuntimePolicyStableAcrossPasses is not null ||
                publication.PublicationRuntimeObservation is not null ||
                publication.RuntimeObservationReadPasses is not null ||
                publication.RuntimeObservationStableAcrossPasses is not null)
            {
                return false;
            }
        }
        else if (string.Equals(
                     evidence.SchemaVersion,
                     RuntimePolicySchemaVersion,
                     StringComparison.Ordinal))
        {
            if (!string.Equals(
                    publication.PreparedReceiptSchemaVersion,
                    EventArchiveRestorePreparedReceiptManager.RuntimePolicySchemaVersion,
                    StringComparison.Ordinal) ||
                publication.PublicationRuntimeObservation is not null ||
                publication.RuntimeObservationReadPasses is not null ||
                publication.RuntimeObservationStableAcrossPasses is not null)
            {
                return false;
            }
        }
        else if (string.Equals(evidence.SchemaVersion, SchemaVersion, StringComparison.Ordinal))
        {
            if (!string.Equals(
                    publication.PreparedReceiptSchemaVersion,
                    EventArchiveRestorePreparedReceiptManager.SchemaVersion,
                    StringComparison.Ordinal))
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        if (string.Equals(publication.Mode, DirectPublicationMode, StringComparison.Ordinal))
        {
            return !publication.RecoveryCommandReadOnly &&
                   publication.TargetCommittedAtUtc is { } committedAt &&
                   committedAt >= evidence.StartedAtUtc &&
                   publication.PostCommitTargetVerifiedAtUtc >= committedAt &&
                   evidence.CompletedAtUtc == committedAt;
        }
        if (string.Equals(publication.Mode, RecoveredPublicationMode, StringComparison.Ordinal))
        {
            return publication.RecoveryCommandReadOnly &&
                   publication.TargetCommittedAtUtc is null &&
                   evidence.CompletedAtUtc == publication.PostCommitTargetVerifiedAtUtc;
        }
        return false;
    }

    private static bool ValidateRuntimePolicyBinding(EventArchiveRestoreEvidence evidence)
    {
        if (string.Equals(evidence.SchemaVersion, LegacySchemaVersion, StringComparison.Ordinal))
        {
            return evidence.RuntimePolicy is null && evidence.Publication is null;
        }

        if (string.Equals(evidence.SchemaVersion, PostCommitSchemaVersion, StringComparison.Ordinal))
        {
            return evidence.RuntimePolicy is null &&
                   evidence.Publication is
                   {
                       PublicationRuntimePolicy: null,
                       RuntimePolicyReadPasses: null,
                       RuntimePolicyStableAcrossPasses: null
                   };
        }

        if ((!string.Equals(evidence.SchemaVersion, RuntimePolicySchemaVersion, StringComparison.Ordinal) &&
             !string.Equals(evidence.SchemaVersion, SchemaVersion, StringComparison.Ordinal)) ||
            !EventArchiveRestoreRuntimePolicyManager.Validate(evidence.RuntimePolicy) ||
            evidence.Publication is not { } publication ||
            !EventArchiveRestoreRuntimePolicyManager.Validate(publication.PublicationRuntimePolicy) ||
            publication.RuntimePolicyStableAcrossPasses is not true)
        {
            return false;
        }

        if (string.Equals(publication.Mode, DirectPublicationMode, StringComparison.Ordinal))
        {
            return publication.RuntimePolicyReadPasses == 3 &&
                   RuntimePoliciesEqual(evidence.RuntimePolicy!, publication.PublicationRuntimePolicy!);
        }
        if (string.Equals(publication.Mode, RecoveredPublicationMode, StringComparison.Ordinal))
            return publication.RuntimePolicyReadPasses == 2;
        return false;
    }

    private static bool ValidateRuntimeObservationBinding(EventArchiveRestoreEvidence evidence)
    {
        if (string.Equals(evidence.SchemaVersion, LegacySchemaVersion, StringComparison.Ordinal))
            return evidence.RuntimeObservation is null && evidence.Publication is null;

        if (string.Equals(evidence.SchemaVersion, PostCommitSchemaVersion, StringComparison.Ordinal) ||
            string.Equals(evidence.SchemaVersion, RuntimePolicySchemaVersion, StringComparison.Ordinal))
        {
            return evidence.RuntimeObservation is null &&
                   evidence.Publication is
                   {
                       PublicationRuntimeObservation: null,
                       RuntimeObservationReadPasses: null,
                       RuntimeObservationStableAcrossPasses: null
                   };
        }

        if (!string.Equals(evidence.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !EventArchiveRestoreRuntimeObservationManager.BindsPolicy(
                evidence.RuntimeObservation,
                evidence.RuntimePolicy) ||
            evidence.Publication is not { } publication ||
            !EventArchiveRestoreRuntimeObservationManager.BindsPolicy(
                publication.PublicationRuntimeObservation,
                publication.PublicationRuntimePolicy) ||
            publication.RuntimeObservationStableAcrossPasses is not true)
        {
            return false;
        }

        if (string.Equals(publication.Mode, DirectPublicationMode, StringComparison.Ordinal))
        {
            return publication.RuntimeObservationReadPasses == 3 &&
                   EventArchiveRestoreRuntimeObservationManager.Matches(
                       evidence.RuntimeObservation,
                       publication.PublicationRuntimeObservation);
        }
        if (string.Equals(publication.Mode, RecoveredPublicationMode, StringComparison.Ordinal))
            return publication.RuntimeObservationReadPasses == 2;
        return false;
    }

    private static bool VerifyAuthentication(EventArchiveRestoreEvidence evidence, byte[] evidenceKey)
    {
        object unsigned;
        if (string.Equals(evidence.SchemaVersion, LegacySchemaVersion, StringComparison.Ordinal))
        {
            unsigned = new EventArchiveRestoreEvidenceUnsignedV1(
                evidence.SchemaVersion,
                evidence.RestoreId,
                evidence.StartedAtUtc,
                evidence.CompletedAtUtc,
                evidence.Subject,
                evidence.Target,
                evidence.Execution,
                evidence.PreflightVerification,
                evidence.Integrity,
                evidence.Limitations);
        }
        else if (string.Equals(evidence.SchemaVersion, PostCommitSchemaVersion, StringComparison.Ordinal))
        {
            if (evidence.Publication is null) return false;
            unsigned = new EventArchiveRestoreEvidenceUnsignedV2(
                evidence.SchemaVersion,
                evidence.RestoreId,
                evidence.StartedAtUtc,
                evidence.CompletedAtUtc,
                evidence.Subject,
                evidence.Target,
                evidence.Execution,
                evidence.PreflightVerification,
                evidence.Integrity,
                evidence.Limitations,
                new EventArchiveRestorePublicationV2(
                    evidence.Publication.Mode,
                    evidence.Publication.PreparedReceiptSchemaVersion,
                    evidence.Publication.PreparedReceiptSha256,
                    evidence.Publication.PreparedReceiptAuthenticationValid,
                    evidence.Publication.TargetCommittedAtUtc,
                    evidence.Publication.PostCommitTargetVerifiedAtUtc,
                    evidence.Publication.EvidencePublishedAtUtc,
                    evidence.Publication.RecoveryCommandReadOnly));
        }
        else if (string.Equals(
                     evidence.SchemaVersion,
                     RuntimePolicySchemaVersion,
                     StringComparison.Ordinal))
        {
            if (evidence.Publication is null || evidence.RuntimePolicy is null ||
                evidence.RuntimeObservation is not null)
            {
                return false;
            }
            unsigned = new EventArchiveRestoreEvidenceUnsignedV3(
                evidence.SchemaVersion,
                evidence.RestoreId,
                evidence.StartedAtUtc,
                evidence.CompletedAtUtc,
                evidence.Subject,
                evidence.Target,
                evidence.Execution,
                evidence.PreflightVerification,
                evidence.Integrity,
                evidence.Limitations,
                evidence.Publication,
                evidence.RuntimePolicy);
        }
        else if (string.Equals(evidence.SchemaVersion, SchemaVersion, StringComparison.Ordinal))
        {
            if (evidence.Publication is null || evidence.RuntimePolicy is null ||
                evidence.RuntimeObservation is null)
            {
                return false;
            }
            unsigned = new EventArchiveRestoreEvidenceUnsigned(
                evidence.SchemaVersion,
                evidence.RestoreId,
                evidence.StartedAtUtc,
                evidence.CompletedAtUtc,
                evidence.Subject,
                evidence.Target,
                evidence.Execution,
                evidence.PreflightVerification,
                evidence.Integrity,
                evidence.Limitations,
                evidence.Publication,
                evidence.RuntimePolicy,
                evidence.RuntimeObservation);
        }
        else
        {
            return false;
        }

        var expected = ComputeAuthentication(unsigned, evidenceKey, AuthenticationLabel);
        return string.Equals(evidence.Authentication.KeyId, expected.KeyId, StringComparison.Ordinal) &&
               EventArchiveCrypto.FixedTimeEqualsHex(
                   evidence.Authentication.EvidenceHmacSha256,
                   expected.EvidenceHmacSha256);
    }

    private static bool EvidenceMatchesPreparedReceipt(
        EventArchiveRestoreEvidence evidence,
        EventArchiveRestoreVerifiedPreparedReceipt verified)
    {
        if (evidence.Publication is null ||
            !EventArchiveCrypto.FixedTimeEqualsHex(
                evidence.Publication.PreparedReceiptSha256,
                verified.FileSha256))
        {
            return false;
        }

        var receipt = verified.Receipt;
        var schemasMatch =
            (string.Equals(evidence.SchemaVersion, PostCommitSchemaVersion, StringComparison.Ordinal) &&
             string.Equals(
                 receipt.SchemaVersion,
                 EventArchiveRestorePreparedReceiptManager.LegacySchemaVersion,
                 StringComparison.Ordinal) &&
             receipt.RuntimePolicy is null &&
             receipt.RuntimeObservation is null) ||
            (string.Equals(evidence.SchemaVersion, RuntimePolicySchemaVersion, StringComparison.Ordinal) &&
             string.Equals(
                 receipt.SchemaVersion,
                 EventArchiveRestorePreparedReceiptManager.RuntimePolicySchemaVersion,
                 StringComparison.Ordinal) &&
             EventArchiveRestoreRuntimePolicyManager.Validate(evidence.RuntimePolicy) &&
             RuntimePoliciesEqual(receipt.RuntimePolicy!, evidence.RuntimePolicy!) &&
             receipt.RuntimeObservation is null &&
             evidence.RuntimeObservation is null) ||
            (string.Equals(evidence.SchemaVersion, SchemaVersion, StringComparison.Ordinal) &&
             string.Equals(
                 receipt.SchemaVersion,
                 EventArchiveRestorePreparedReceiptManager.SchemaVersion,
                 StringComparison.Ordinal) &&
             EventArchiveRestoreRuntimePolicyManager.Validate(evidence.RuntimePolicy) &&
             RuntimePoliciesEqual(receipt.RuntimePolicy!, evidence.RuntimePolicy!) &&
             EventArchiveRestoreRuntimeObservationManager.Matches(
                 receipt.RuntimeObservation,
                 evidence.RuntimeObservation));
        return schemasMatch &&
               receipt.RestoreId == evidence.RestoreId &&
               receipt.StartedAtUtc == evidence.StartedAtUtc &&
               JsonValueEquals(receipt.Subject, evidence.Subject) &&
               JsonValueEquals(receipt.Target, evidence.Target) &&
               JsonValueEquals(receipt.Execution, evidence.Execution) &&
               JsonValueEquals(receipt.PreflightVerification, evidence.PreflightVerification) &&
               JsonValueEquals(receipt.Integrity, evidence.Integrity) &&
               JsonValueEquals(receipt.Limitations, evidence.Limitations);
    }

    private static bool RuntimePoliciesEqual(
        EventArchiveRestoreRuntimePolicy first,
        EventArchiveRestoreRuntimePolicy second) =>
        EventArchiveRestoreRuntimePolicyManager.Matches(first, second) &&
        JsonValueEquals(first, second);

    private static bool JsonValueEquals<T>(T first, T second)
    {
        var options = EventArchiveJson.CreatePersistenceOptions();
        var left = JsonSerializer.SerializeToUtf8Bytes(first, options);
        var right = JsonSerializer.SerializeToUtf8Bytes(second, options);
        try
        {
            var leftHash = SHA256.HashData(left);
            var rightHash = SHA256.HashData(right);
            try
            {
                return CryptographicOperations.FixedTimeEquals(leftHash, rightHash);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(leftHash);
                CryptographicOperations.ZeroMemory(rightHash);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(left);
            CryptographicOperations.ZeroMemory(right);
        }
    }

    internal static bool IsUpperHex(string? value, int bytes) =>
        value is not null && value.Length == bytes * 2 &&
        value.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F');
}

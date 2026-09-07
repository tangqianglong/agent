using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodingAgent.EventArchive;

internal static class EventArchiveCustodyReceiptManager
{
    public const string ObservationSchemaVersion = "coding-agent-event-archive-storage-observation/v1";
    public const string ReceiptSchemaVersion = "coding-agent-event-archive-custody-receipt/v1";
    public const string CheckSchemaVersion = "coding-agent-event-archive-custody-receipt-check/v1";
    public const string AuthenticationAlgorithm = "HMAC-SHA256 labeled derivation/v1";
    private const string AuthenticationLabel = "coding-agent-event-archive/custody-receipt-authentication/v1";
    private const int MaximumArtifactBytes = 1024 * 1024;
    private static readonly TimeSpan MaximumFutureClockSkew = TimeSpan.FromMinutes(5);

    public static async Task<EventArchiveCustodyReceipt> RecordAsync(
        EventArchiveOptions options,
        byte[] evidenceKey,
        byte[] custodyKey,
        CancellationToken cancellationToken)
    {
        EnsureDistinctKeys(evidenceKey, custodyKey);
        var receiptPath = RequirePath(options.CustodyReceiptPath, "A custody receipt output path is required.");
        EnsureCustodyPaths(options, receiptPath, receiptMustExist: false);

        var capture = await CaptureAsync(options, evidenceKey, cancellationToken);
        var recorder = await EventArchiveVerificationEvidenceWriter.CreateVerifierIdentityAsync(cancellationToken);
        var unsigned = new EventArchiveCustodyReceiptUnsigned(
            ReceiptSchemaVersion,
            Guid.NewGuid(),
            capture.CapturedAtUtc,
            ReadOnly: true,
            ArchiveMutationEnabled: false,
            StorageMutationEnabled: false,
            capture.Evidence.Subject,
            BuildEvidenceReference(capture),
            BuildStorageReference(capture),
            options.MinimumRetentionUntilUtc!.Value,
            options.MaximumObservationAgeMinutes,
            recorder,
            [
                "The receipt binds a caller-supplied, digest-pinned storage observation to authenticated archive verification evidence and the encrypted archive bytes read at issuance time.",
                "The command does not call a cloud provider API and cannot prove that retention controls remain enabled after issuance.",
                "The receipt HMAC and observation SHA-256 pin are shared-secret and pipeline controls, not a public signature or transparency log.",
                "The command does not upload, overwrite, restore, decrypt, delete, update, or truncate archive or source data."
            ]);
        var receipt = ToReceipt(unsigned, ComputeAuthentication(unsigned, custodyKey));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            receipt,
            EventArchiveJson.CreatePersistenceOptions(indented: true));
        try
        {
            await EventArchivePathSafety.WriteDetachedFileAtomicallyAsync(
                options.ArchivePath,
                receiptPath,
                bytes,
                "Custody receipt",
                cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        return receipt;
    }

    public static async Task<EventArchiveCustodyReceiptCheckReport> VerifyAsync(
        EventArchiveOptions options,
        byte[] evidenceKey,
        byte[] custodyKey,
        CancellationToken cancellationToken)
    {
        EnsureDistinctKeys(evidenceKey, custodyKey);
        var receiptPath = RequirePath(options.CustodyReceiptPath, "A custody receipt path is required.");
        EnsureCustodyPaths(options, receiptPath, receiptMustExist: true);

        var receiptArtifact = await ReadArtifactAsync<EventArchiveCustodyReceipt>(
            receiptPath,
            "The custody receipt",
            cancellationToken);
        ValidateReceiptShape(receiptArtifact.Value);
        var capture = await CaptureAsync(options, evidenceKey, cancellationToken);
        var currentRecorder = await EventArchiveVerificationEvidenceWriter.CreateVerifierIdentityAsync(cancellationToken);
        var finalReceiptArtifact = await ReadArtifactAsync<EventArchiveCustodyReceipt>(
            receiptPath,
            "The custody receipt",
            cancellationToken);
        ValidateReceiptShape(finalReceiptArtifact.Value);
        var receiptArtifactMatches = EventArchiveCrypto.FixedTimeEqualsHex(
            receiptArtifact.Sha256,
            finalReceiptArtifact.Sha256);
        var expectedEvidence = BuildEvidenceReference(capture);
        var expectedStorage = BuildStorageReference(capture);
        var receipt = finalReceiptArtifact.Value;

        var evidenceArtifactMatches = EventArchiveCrypto.FixedTimeEqualsHex(
            receipt.Evidence.ArtifactSha256,
            capture.EvidenceSha256);
        var observationArtifactMatches = EventArchiveCrypto.FixedTimeEqualsHex(
            receipt.Storage.ArtifactSha256,
            capture.ObservationSha256);
        var subjectMatches = receipt.Subject == capture.Evidence.Subject;
        var evidenceMatches = receipt.Evidence == expectedEvidence;
        var storageMatches = receipt.Storage == expectedStorage;
        var retentionRequirementSatisfied =
            receipt.RequiredRetentionUntilUtc == options.MinimumRetentionUntilUtc &&
            receipt.MaximumObservationAgeMinutes == options.MaximumObservationAgeMinutes &&
            receipt.Storage.Retention.RetainUntilUtc >= receipt.RequiredRetentionUntilUtc;
        var observationFresh = IsObservationFresh(
            receipt.Storage.ObservedAtUtc,
            receipt.IssuedAtUtc,
            options.MaximumObservationAgeMinutes);
        var recorderMatches = receipt.Recorder == currentRecorder;
        var authenticationValid = VerifyAuthentication(receipt, custodyKey);
        var isClean = capture.EvidenceCheck.Integrity.IsClean &&
                      receiptArtifactMatches &&
                      evidenceArtifactMatches &&
                      observationArtifactMatches &&
                      subjectMatches &&
                      evidenceMatches &&
                      storageMatches &&
                      retentionRequirementSatisfied &&
                      observationFresh &&
                      recorderMatches &&
                      authenticationValid;

        return new EventArchiveCustodyReceiptCheckReport(
            CheckSchemaVersion,
            receipt.ReceiptId,
            receipt.Subject.ArchiveId,
            ReadOnly: true,
            receipt.Authentication.IsAuthenticated,
            capture.EvidenceCheck,
            new EventArchiveCustodyReceiptCheckIntegrity(
                receiptArtifactMatches,
                evidenceArtifactMatches,
                observationArtifactMatches,
                subjectMatches,
                evidenceMatches,
                storageMatches,
                retentionRequirementSatisfied,
                observationFresh,
                recorderMatches,
                authenticationValid,
                isClean));
    }

    public static bool VerifyAuthentication(EventArchiveCustodyReceipt receipt, byte[] key)
    {
        if (!receipt.Authentication.IsAuthenticated ||
            !string.Equals(receipt.Authentication.Algorithm, AuthenticationAlgorithm, StringComparison.Ordinal) ||
            !IsUpperHex(receipt.Authentication.KeyId, 16) ||
            !IsUpperHex(receipt.Authentication.ReceiptHmacSha256, 32))
        {
            return false;
        }

        var expected = ComputeAuthentication(ToUnsigned(receipt), key);
        return string.Equals(receipt.Authentication.KeyId, expected.KeyId, StringComparison.Ordinal) &&
               EventArchiveCrypto.FixedTimeEqualsHex(
                   receipt.Authentication.ReceiptHmacSha256,
                   expected.ReceiptHmacSha256);
    }

    private static async Task<CustodyCapture> CaptureAsync(
        EventArchiveOptions options,
        byte[] evidenceKey,
        CancellationToken cancellationToken)
    {
        var evidencePath = RequirePath(options.EvidencePath, "Authenticated verification evidence is required.");
        var observationPath = RequirePath(options.StorageObservationPath, "A storage observation is required.");
        var firstEvidence = await ReadArtifactAsync<EventArchiveVerificationEvidence>(
            evidencePath,
            "The detached verification evidence",
            cancellationToken);
        var firstCheck = await EventArchiveVerificationEvidenceVerifier.VerifyAsync(
            options,
            evidenceKey,
            cancellationToken);
        if (!firstCheck.Integrity.IsClean)
            throw new EventArchiveIntegrityException("Custody recording requires clean authenticated verification evidence.");

        var firstObservation = await ReadArtifactAsync<EventArchiveStorageObservation>(
            observationPath,
            "The storage observation",
            cancellationToken);
        EnsurePinnedObservationDigest(options, firstObservation.Sha256);
        var capturedAtUtc = DateTimeOffset.UtcNow;
        ValidateObservation(firstObservation.Value, firstEvidence.Value, options, capturedAtUtc);

        var secondCheck = await EventArchiveVerificationEvidenceVerifier.VerifyAsync(
            options,
            evidenceKey,
            cancellationToken);
        if (!secondCheck.Integrity.IsClean || firstCheck != secondCheck)
            throw new EventArchiveIntegrityException("Verification evidence or archive identity changed during custody capture.");

        var secondEvidence = await ReadArtifactAsync<EventArchiveVerificationEvidence>(
            evidencePath,
            "The detached verification evidence",
            cancellationToken);
        var secondObservation = await ReadArtifactAsync<EventArchiveStorageObservation>(
            observationPath,
            "The storage observation",
            cancellationToken);
        EnsurePinnedObservationDigest(options, secondObservation.Sha256);
        if (!EventArchiveCrypto.FixedTimeEqualsHex(firstEvidence.Sha256, secondEvidence.Sha256) ||
            !EventArchiveCrypto.FixedTimeEqualsHex(firstObservation.Sha256, secondObservation.Sha256))
        {
            throw new EventArchiveIntegrityException(
                "Verification evidence or storage observation changed during custody capture.");
        }
        ValidateObservation(secondObservation.Value, secondEvidence.Value, options, capturedAtUtc);

        return new CustodyCapture(
            secondCheck,
            secondEvidence.Value,
            secondEvidence.Sha256,
            secondObservation.Value,
            secondObservation.Sha256,
            capturedAtUtc);
    }

    private static void ValidateObservation(
        EventArchiveStorageObservation observation,
        EventArchiveVerificationEvidence evidence,
        EventArchiveOptions options,
        DateTimeOffset capturedAtUtc)
    {
        if (!string.Equals(observation.SchemaVersion, ObservationSchemaVersion, StringComparison.Ordinal) ||
            observation.ObservationId == Guid.Empty)
        {
            throw new EventArchiveIntegrityException("The storage observation schema or identity is invalid.");
        }
        if (observation.Subject != evidence.Subject)
            throw new EventArchiveIntegrityException("The storage observation subject does not match verification evidence.");
        if (observation.ObservedAtUtc < evidence.VerifiedAtUtc)
            throw new EventArchiveIntegrityException("The storage observation predates the archive verification evidence.");
        if (!IsObservationFresh(observation.ObservedAtUtc, capturedAtUtc, options.MaximumObservationAgeMinutes))
            throw new EventArchiveIntegrityException("The storage observation is stale or has an invalid future timestamp.");

        var storage = observation.StorageObject;
        var expectedVersionKind = storage.Provider switch
        {
            "aws-s3" => "s3-version-id",
            "azure-blob" => "azure-version-id",
            "google-cloud-storage" => "gcs-generation",
            "custom-worm" => "custom-immutable-version",
            _ => null
        };
        if (expectedVersionKind is null ||
            !string.Equals(storage.ObjectVersionKind, expectedVersionKind, StringComparison.Ordinal) ||
            !IsUpperHex(storage.LocatorSha256, 32) ||
            !IsUpperHex(storage.AccountIdentitySha256, 32) ||
            !IsUpperHex(storage.ObjectSha256, 32) ||
            !IsUpperHex(storage.ProviderMetadataSha256, 32) ||
            storage.ContentLengthBytes <= 0 ||
            storage.ContentLengthBytes > 1L << 60 ||
            !IsSafeText(storage.ObjectVersion, 1, 512) ||
            !IsSafeText(storage.ETag, 1, 256))
        {
            throw new EventArchiveIntegrityException("The storage observation object identity is invalid or unsupported.");
        }

        var retention = observation.Retention;
        if (retention.Mode is not ("compliance" or "external-worm") ||
            !retention.LockEnabled ||
            retention.RetainUntilUtc <= observation.ObservedAtUtc ||
            options.MinimumRetentionUntilUtc is null ||
            options.MinimumRetentionUntilUtc <= capturedAtUtc ||
            retention.RetainUntilUtc < options.MinimumRetentionUntilUtc)
        {
            throw new EventArchiveIntegrityException(
                "The storage observation does not satisfy the required compliance or external-WORM retention window.");
        }

        var observer = observation.Observer;
        if (!observer.AuthenticatedProviderApi ||
            !IsUpperHex(observer.IdentitySha256, 32) ||
            !IsSafeText(observer.ToolName, 1, 128) ||
            !IsSafeText(observer.ToolVersion, 1, 128))
        {
            throw new EventArchiveIntegrityException("The storage observation observer identity is invalid.");
        }
        ValidateLimitations(observation.Limitations, "storage observation");
    }

    private static void ValidateReceiptShape(EventArchiveCustodyReceipt receipt)
    {
        if (receipt.Subject is null || receipt.Evidence is null || receipt.Storage is null ||
            receipt.Storage.StorageObject is null || receipt.Storage.Retention is null ||
            receipt.Storage.Observer is null || receipt.Recorder is null ||
            receipt.Limitations is null || receipt.Authentication is null)
        {
            throw new EventArchiveIntegrityException("The custody receipt is missing required sections.");
        }

        if (!string.Equals(receipt.SchemaVersion, ReceiptSchemaVersion, StringComparison.Ordinal) ||
            receipt.ReceiptId == Guid.Empty ||
            receipt.IssuedAtUtc == default ||
            receipt.IssuedAtUtc > DateTimeOffset.UtcNow + MaximumFutureClockSkew ||
            !receipt.ReadOnly ||
            receipt.ArchiveMutationEnabled ||
            receipt.StorageMutationEnabled ||
            !IsVerificationSubjectShapeValid(receipt.Subject) ||
            !IsEvidenceReferenceShapeValid(receipt.Evidence) ||
            !IsStorageReferenceShapeValid(receipt.Storage) ||
            receipt.MaximumObservationAgeMinutes is < 1 or > 1440 ||
            receipt.RequiredRetentionUntilUtc <= receipt.IssuedAtUtc ||
            receipt.Storage.Retention.RetainUntilUtc < receipt.RequiredRetentionUntilUtc ||
            !IsObservationFresh(
                receipt.Storage.ObservedAtUtc,
                receipt.IssuedAtUtc,
                receipt.MaximumObservationAgeMinutes) ||
            !IsVerifierIdentityShapeValid(receipt.Recorder) ||
            !receipt.Authentication.IsAuthenticated ||
            !string.Equals(receipt.Authentication.Algorithm, AuthenticationAlgorithm, StringComparison.Ordinal) ||
            !IsUpperHex(receipt.Authentication.KeyId, 16) ||
            !IsUpperHex(receipt.Authentication.ReceiptHmacSha256, 32))
        {
            throw new EventArchiveIntegrityException("The custody receipt has an invalid or unsupported shape.");
        }
        ValidateLimitations(receipt.Limitations, "custody receipt");
    }

    private static bool IsVerificationSubjectShapeValid(EventArchiveVerificationSubject subject) =>
        subject.ArchiveId != Guid.Empty &&
        string.Equals(
            subject.ManifestSchemaVersion,
            EventArchiveCreator.ManifestSchemaVersion,
            StringComparison.Ordinal) &&
        IsUpperHex(subject.ManifestSha256, 32) &&
        IsUpperHex(subject.ArchiveContentTreeSha256, 32) &&
        subject.ArchiveContentTreeEntries >= 2 &&
        IsUpperHex(subject.ArchiveKeyId, 16);

    private static bool IsEvidenceReferenceShapeValid(EventArchiveCustodyEvidenceReference evidence) =>
        evidence.EvidenceId != Guid.Empty &&
        string.Equals(
            evidence.SchemaVersion,
            EventArchiveVerificationEvidenceWriter.SchemaVersion,
            StringComparison.Ordinal) &&
        IsUpperHex(evidence.ArtifactSha256, 32) &&
        IsUpperHex(evidence.AuthenticationKeyId, 16) &&
        evidence.Compatibility is not null &&
        IsCompatibilityShapeValid(evidence.Compatibility);

    private static bool IsCompatibilityShapeValid(
        EventArchiveVerificationEvidenceCompatibility compatibility)
    {
        if (!compatibility.PolicyTimeWindowValid ||
            !compatibility.EvidenceSchemaAllowed ||
            !compatibility.ManifestSchemaAllowed ||
            !compatibility.VerificationSchemaAllowed ||
            !compatibility.VerifierArtifactAllowed ||
            !compatibility.IsSatisfied ||
            !IsUpperHex(compatibility.TrustRootSha256, 32))
        {
            return false;
        }

        if (string.Equals(
                compatibility.Mode,
                EventArchiveVerificationEvidenceCompatibilityPolicy.BuiltInMode,
                StringComparison.Ordinal))
        {
            return string.Equals(
                       compatibility.PolicySchemaVersion,
                       EventArchiveVerificationEvidenceCompatibilityPolicy.BuiltInPolicySchemaVersion,
                       StringComparison.Ordinal) &&
                   compatibility.PolicyId is null &&
                   compatibility.ValidFromUtc is null &&
                   compatibility.ValidUntilUtc is null;
        }

        return string.Equals(
                   compatibility.Mode,
                   EventArchiveVerificationEvidenceCompatibilityPolicy.ExternalMode,
                   StringComparison.Ordinal) &&
               string.Equals(
                   compatibility.PolicySchemaVersion,
                   EventArchiveVerificationEvidenceCompatibilityPolicy.ExternalPolicySchemaVersion,
                   StringComparison.Ordinal) &&
               compatibility.PolicyId is { } policyId && policyId != Guid.Empty &&
               compatibility.ValidFromUtc is { } validFromUtc &&
               compatibility.ValidUntilUtc is { } validUntilUtc &&
               validUntilUtc > validFromUtc;
    }

    private static bool IsStorageReferenceShapeValid(EventArchiveCustodyStorageReference storage) =>
        storage.ObservationId != Guid.Empty &&
        string.Equals(storage.SchemaVersion, ObservationSchemaVersion, StringComparison.Ordinal) &&
        IsUpperHex(storage.ArtifactSha256, 32) &&
        storage.ObservedAtUtc != default &&
        IsStorageObjectShapeValid(storage.StorageObject) &&
        IsRetentionShapeValid(storage.Retention, storage.ObservedAtUtc) &&
        IsObserverShapeValid(storage.Observer);

    private static bool IsStorageObjectShapeValid(EventArchiveStorageObjectIdentity storage)
    {
        var expectedVersionKind = storage.Provider switch
        {
            "aws-s3" => "s3-version-id",
            "azure-blob" => "azure-version-id",
            "google-cloud-storage" => "gcs-generation",
            "custom-worm" => "custom-immutable-version",
            _ => null
        };
        return expectedVersionKind is not null &&
               string.Equals(storage.ObjectVersionKind, expectedVersionKind, StringComparison.Ordinal) &&
               IsUpperHex(storage.LocatorSha256, 32) &&
               IsUpperHex(storage.AccountIdentitySha256, 32) &&
               IsUpperHex(storage.ObjectSha256, 32) &&
               IsUpperHex(storage.ProviderMetadataSha256, 32) &&
               storage.ContentLengthBytes is > 0 and <= 1L << 60 &&
               IsSafeText(storage.ObjectVersion, 1, 512) &&
               IsSafeText(storage.ETag, 1, 256);
    }

    private static bool IsRetentionShapeValid(
        EventArchiveStorageRetention retention,
        DateTimeOffset observedAtUtc) =>
        retention.Mode is "compliance" or "external-worm" &&
        retention.LockEnabled &&
        retention.RetainUntilUtc > observedAtUtc;

    private static bool IsObserverShapeValid(EventArchiveStorageObserver observer) =>
        observer.AuthenticatedProviderApi &&
        IsUpperHex(observer.IdentitySha256, 32) &&
        IsSafeText(observer.ToolName, 1, 128) &&
        IsSafeText(observer.ToolVersion, 1, 128);

    private static EventArchiveCustodyEvidenceReference BuildEvidenceReference(CustodyCapture capture) =>
        new(
            capture.Evidence.EvidenceId,
            capture.Evidence.SchemaVersion,
            capture.EvidenceSha256,
            capture.Evidence.Authentication.KeyId!,
            capture.EvidenceCheck.Compatibility);

    private static EventArchiveCustodyStorageReference BuildStorageReference(CustodyCapture capture) =>
        new(
            capture.Observation.ObservationId,
            capture.Observation.SchemaVersion,
            capture.ObservationSha256,
            capture.Observation.ObservedAtUtc,
            capture.Observation.StorageObject,
            capture.Observation.Retention,
            capture.Observation.Observer);

    private static EventArchiveCustodyReceiptAuthentication ComputeAuthentication(
        EventArchiveCustodyReceiptUnsigned receipt,
        byte[] key)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            receipt,
            EventArchiveJson.CreatePersistenceOptions());
        var label = Encoding.UTF8.GetBytes(AuthenticationLabel);
        var derivedKey = HMACSHA256.HashData(key, label);
        byte[]? digest = null;
        try
        {
            digest = HMACSHA256.HashData(derivedKey, payload);
            return new EventArchiveCustodyReceiptAuthentication(
                IsAuthenticated: true,
                AuthenticationAlgorithm,
                EventArchiveCrypto.ComputeKeyId(key),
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

    private static EventArchiveCustodyReceipt ToReceipt(
        EventArchiveCustodyReceiptUnsigned receipt,
        EventArchiveCustodyReceiptAuthentication authentication) =>
        new(
            receipt.SchemaVersion,
            receipt.ReceiptId,
            receipt.IssuedAtUtc,
            receipt.ReadOnly,
            receipt.ArchiveMutationEnabled,
            receipt.StorageMutationEnabled,
            receipt.Subject,
            receipt.Evidence,
            receipt.Storage,
            receipt.RequiredRetentionUntilUtc,
            receipt.MaximumObservationAgeMinutes,
            receipt.Recorder,
            receipt.Limitations,
            authentication);

    private static EventArchiveCustodyReceiptUnsigned ToUnsigned(EventArchiveCustodyReceipt receipt) =>
        new(
            receipt.SchemaVersion,
            receipt.ReceiptId,
            receipt.IssuedAtUtc,
            receipt.ReadOnly,
            receipt.ArchiveMutationEnabled,
            receipt.StorageMutationEnabled,
            receipt.Subject,
            receipt.Evidence,
            receipt.Storage,
            receipt.RequiredRetentionUntilUtc,
            receipt.MaximumObservationAgeMinutes,
            receipt.Recorder,
            receipt.Limitations);

    private static async Task<Artifact<T>> ReadArtifactAsync<T>(
        string path,
        string subject,
        CancellationToken cancellationToken)
    {
        var bytes = await EventArchivePathSafety.ReadBoundedFileAsync(
            path,
            MaximumArtifactBytes,
            subject,
            cancellationToken);
        try
        {
            var sha256 = Convert.ToHexString(SHA256.HashData(bytes));
            try
            {
                var value = JsonSerializer.Deserialize<T>(
                    bytes,
                    EventArchiveJson.CreatePersistenceOptions())
                    ?? throw new EventArchiveIntegrityException($"{subject} is empty.");
                return new Artifact<T>(value, sha256);
            }
            catch (JsonException exception)
            {
                throw new EventArchiveIntegrityException($"{subject} contains invalid JSON.", exception);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void EnsurePinnedObservationDigest(EventArchiveOptions options, string actualSha256)
    {
        if (options.StorageObservationSha256 is null ||
            !EventArchiveCrypto.FixedTimeEqualsHex(options.StorageObservationSha256, actualSha256))
        {
            throw new EventArchiveIntegrityException(
                "The storage observation SHA-256 does not match the required command-line pin.");
        }
    }

    private static void EnsureCustodyPaths(
        EventArchiveOptions options,
        string receiptPath,
        bool receiptMustExist)
    {
        var evidencePath = RequirePath(options.EvidencePath, "Authenticated verification evidence is required.");
        var observationPath = RequirePath(options.StorageObservationPath, "A storage observation is required.");
        EventArchivePathSafety.EnsureDetachedFromArchive(options.ArchivePath, observationPath, "Storage observation");
        EventArchivePathSafety.EnsureDetachedFromArchive(options.ArchivePath, receiptPath, "Custody receipt");
        EventArchivePathSafety.EnsureDistinctFiles(
            evidencePath,
            observationPath,
            "Verification evidence and storage observation must be distinct files.");
        EventArchivePathSafety.EnsureDistinctFiles(
            evidencePath,
            receiptPath,
            "Verification evidence and custody receipt must be distinct files.");
        EventArchivePathSafety.EnsureDistinctFiles(
            observationPath,
            receiptPath,
            "Storage observation and custody receipt must be distinct files.");
        if (options.VerifierPolicyPath is { } policyPath)
        {
            EventArchivePathSafety.EnsureDistinctFiles(
                policyPath,
                observationPath,
                "Verifier policy and storage observation must be distinct files.");
            EventArchivePathSafety.EnsureDistinctFiles(
                policyPath,
                receiptPath,
                "Verifier policy and custody receipt must be distinct files.");
        }
        EventArchivePathSafety.EnsureNoReparsePoints(observationPath, includeLeaf: true);
        if (!File.Exists(observationPath))
            throw new EventArchiveReadWriteException("The storage observation file does not exist.");
        if (receiptMustExist)
        {
            EventArchivePathSafety.EnsureNoReparsePoints(receiptPath, includeLeaf: true);
            if (!File.Exists(receiptPath))
                throw new EventArchiveReadWriteException("The custody receipt file does not exist.");
        }
        else if (File.Exists(receiptPath) || Directory.Exists(receiptPath))
        {
            throw new EventArchiveIntegrityException(
                "The custody receipt output already exists; custody recording never overwrites artifacts.");
        }
    }

    internal static bool IsObservationFresh(
        DateTimeOffset observedAtUtc,
        DateTimeOffset capturedAtUtc,
        int maximumAgeMinutes) =>
        observedAtUtc <= capturedAtUtc + MaximumFutureClockSkew &&
        capturedAtUtc - observedAtUtc <= TimeSpan.FromMinutes(maximumAgeMinutes);

    private static void EnsureDistinctKeys(byte[] evidenceKey, byte[] custodyKey)
    {
        if (evidenceKey.Length == custodyKey.Length &&
            CryptographicOperations.FixedTimeEquals(evidenceKey, custodyKey))
        {
            throw new EventArchiveIntegrityException(
                "The custody receipt key must be distinct from the verification evidence key.");
        }
    }

    private static string RequirePath(string? path, string message) =>
        string.IsNullOrWhiteSpace(path) ? throw new EventArchiveReadWriteException(message) : path;

    private static bool IsSafeText(string value, int minimumLength, int maximumLength) =>
        value.Length >= minimumLength &&
        value.Length <= maximumLength &&
        string.Equals(value, value.Trim(), StringComparison.Ordinal) &&
        !value.Any(character => char.IsControl(character));

    private static bool IsVerifierIdentityShapeValid(EventArchiveVerifierIdentity identity) =>
        string.Equals(
            identity.VerificationSchemaVersion,
            EventArchiveCreator.VerificationSchemaVersion,
            StringComparison.Ordinal) &&
        IsSafeText(identity.AssemblyName, 1, 256) &&
        IsSafeText(identity.InformationalVersion, 1, 256) &&
        IsSafeText(identity.ArtifactName, 1, 256) &&
        !Path.IsPathRooted(identity.ArtifactName) &&
        string.Equals(Path.GetFileName(identity.ArtifactName), identity.ArtifactName, StringComparison.Ordinal) &&
        IsUpperHex(identity.ArtifactSha256, 32);

    private static void ValidateLimitations(IReadOnlyList<string> limitations, string subject)
    {
        if (limitations.Count is < 1 or > 16 || limitations.Any(value => !IsSafeText(value, 1, 512)))
            throw new EventArchiveIntegrityException($"The {subject} limitations are invalid or exceed bounds.");
    }

    private static bool IsUpperHex(string value, int bytes)
    {
        if (value.Length != bytes * 2) return false;
        foreach (var character in value)
        {
            if (character is >= '0' and <= '9' or >= 'A' and <= 'F') continue;
            return false;
        }
        return true;
    }

    private sealed record Artifact<T>(T Value, string Sha256);

    private sealed record CustodyCapture(
        EventArchiveVerificationEvidenceCheckReport EvidenceCheck,
        EventArchiveVerificationEvidence Evidence,
        string EvidenceSha256,
        EventArchiveStorageObservation Observation,
        string ObservationSha256,
        DateTimeOffset CapturedAtUtc);
}

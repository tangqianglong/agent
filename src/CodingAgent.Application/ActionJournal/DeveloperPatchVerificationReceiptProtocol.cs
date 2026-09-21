using System.Security.Cryptography;
using System.Text;
using CodingAgent.Domain.Models;

namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Creates receipts binding a Developer getDiff observation to the durable tool session,
/// deterministic operation, exact final patch set, and source snapshot. Frozen schemas v1/v2
/// remain publicly reproducible. Schema v3 adds detached issuer authentication without changing
/// either frozen patch-set or v2 core-binding envelopes.
/// </summary>
public static class DeveloperPatchVerificationReceiptProtocol
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    public const short LegacySchemaVersion = 1;
    public const short CurrentSchemaVersion = 2;
    public const short AuthenticatedSchemaVersion = 3;
    public const string LegacyContractId = "developer-final-patch-verification-receipt/v1";
    public const string ContractId = "developer-final-patch-verification-receipt/v2";
    public const string AuthenticatedContractId = "developer-final-patch-verification-receipt/v3";
    public const string WorkspaceSnapshotContractId = "workspace-input/v1";
    public const string AuthenticationDomain = "developer-final-patch-verification-receipt/v3";

    /// <summary>Creates the frozen v1 receipt used by finish policy v4.</summary>
    public static DeveloperPatchVerificationReceipt Create(
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        IReadOnlyCollection<FilePatch> changes)
    {
        ValidateInputs(toolSessionIdentitySha256, operation, changes);
        var patchSetSha256 = ComputePatchSetSha256(changes);
        return new DeveloperPatchVerificationReceipt
        {
            SchemaVersion = LegacySchemaVersion,
            ChangeCount = changes.Count,
            PatchSetSha256 = patchSetSha256,
            BindingSha256 = ComputeLegacyBinding(
                toolSessionIdentitySha256,
                operation,
                changes.Count,
                patchSetSha256)
        };
    }

    /// <summary>Creates the frozen v2 receipt bound to the complete source-workspace snapshot.</summary>
    public static DeveloperPatchVerificationReceipt Create(
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        IReadOnlyCollection<FilePatch> changes,
        string workspaceSnapshotSha256)
    {
        ValidateInputs(toolSessionIdentitySha256, operation, changes);
        ValidateWorkspaceSnapshot(workspaceSnapshotSha256);
        var patchSetSha256 = ComputePatchSetSha256(changes);
        return new DeveloperPatchVerificationReceipt
        {
            SchemaVersion = CurrentSchemaVersion,
            ChangeCount = changes.Count,
            PatchSetSha256 = patchSetSha256,
            BindingSha256 = ComputeSnapshotBinding(
                toolSessionIdentitySha256,
                operation,
                changes.Count,
                patchSetSha256,
                workspaceSnapshotSha256),
            WorkspaceSnapshotContractId = WorkspaceSnapshotContractId,
            WorkspaceSnapshotSha256 = workspaceSnapshotSha256
        };
    }

    public static DeveloperPatchVerificationReceipt CreateAuthenticated(
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        IReadOnlyCollection<FilePatch> changes,
        string workspaceSnapshotSha256,
        IDeveloperReceiptAuthenticator authenticator)
    {
        ArgumentNullException.ThrowIfNull(authenticator);
        if (!authenticator.CanSign)
            throw new InvalidOperationException("Developer receipt authenticator cannot sign.");
        ValidateInputs(toolSessionIdentitySha256, operation, changes);
        ValidateWorkspaceSnapshot(workspaceSnapshotSha256);
        var patchSetSha256 = ComputePatchSetSha256(changes);
        var binding = ComputeSnapshotBinding(
            toolSessionIdentitySha256,
            operation,
            changes.Count,
            patchSetSha256,
            workspaceSnapshotSha256);
        var subject = CreateAuthenticationSubject(
            changes.Count,
            patchSetSha256,
            binding,
            workspaceSnapshotSha256);
        var authentication = authenticator.Sign(AuthenticationDomain, subject);
        return new DeveloperPatchVerificationReceipt
        {
            SchemaVersion = AuthenticatedSchemaVersion,
            ChangeCount = changes.Count,
            PatchSetSha256 = patchSetSha256,
            BindingSha256 = binding,
            WorkspaceSnapshotContractId = WorkspaceSnapshotContractId,
            WorkspaceSnapshotSha256 = workspaceSnapshotSha256,
            AuthenticationContractId = authentication.ContractId,
            AuthenticationAlgorithm = authentication.Algorithm,
            AuthenticationKeyId = authentication.KeyId,
            AuthenticationTrustBundleSequence = authentication.TrustBundleSequence,
            AuthenticationSignatureBase64 = authentication.SignatureBase64
        };
    }

    /// <summary>
    /// Matches frozen v1 or v2 against the exact patch set. This overload intentionally rejects v3.
    /// </summary>
    /// <summary>
    /// Cancellation-aware v3 creation path for remote KMS/HSM-backed authenticators. It preserves
    /// the exact v3 receipt subject and serialized contract used by the synchronous compatibility
    /// path.
    /// </summary>
    public static async ValueTask<DeveloperPatchVerificationReceipt> CreateAuthenticatedAsync(
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        IReadOnlyCollection<FilePatch> changes,
        string workspaceSnapshotSha256,
        IDeveloperReceiptAuthenticator authenticator,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authenticator);
        cancellationToken.ThrowIfCancellationRequested();
        if (!authenticator.CanSign)
            throw new InvalidOperationException("Developer receipt authenticator cannot sign.");
        ValidateInputs(toolSessionIdentitySha256, operation, changes);
        ValidateWorkspaceSnapshot(workspaceSnapshotSha256);
        var patchSetSha256 = ComputePatchSetSha256(changes);
        var binding = ComputeSnapshotBinding(
            toolSessionIdentitySha256,
            operation,
            changes.Count,
            patchSetSha256,
            workspaceSnapshotSha256);
        var subject = CreateAuthenticationSubject(
            changes.Count,
            patchSetSha256,
            binding,
            workspaceSnapshotSha256);
        var authentication = await authenticator.SignAsync(
            AuthenticationDomain,
            subject,
            cancellationToken).ConfigureAwait(false);
        return new DeveloperPatchVerificationReceipt
        {
            SchemaVersion = AuthenticatedSchemaVersion,
            ChangeCount = changes.Count,
            PatchSetSha256 = patchSetSha256,
            BindingSha256 = binding,
            WorkspaceSnapshotContractId = WorkspaceSnapshotContractId,
            WorkspaceSnapshotSha256 = workspaceSnapshotSha256,
            AuthenticationContractId = authentication.ContractId,
            AuthenticationAlgorithm = authentication.Algorithm,
            AuthenticationKeyId = authentication.KeyId,
            AuthenticationTrustBundleSequence = authentication.TrustBundleSequence,
            AuthenticationSignatureBase64 = authentication.SignatureBase64
        };
    }

    public static bool Matches(
        DeveloperPatchVerificationReceipt? receipt,
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        IReadOnlyCollection<FilePatch> changes)
    {
        if (!TryValidateReceiptShape(receipt, out var actualPatchSet, out var actualBinding) ||
            !HasNoAuthentication(receipt!))
            return false;

        try
        {
            ValidateInputs(toolSessionIdentitySha256, operation, changes);
            if (receipt!.ChangeCount != changes.Count) return false;
            var expectedPatchSetHex = ComputePatchSetSha256(changes);
            if (!CryptographicOperations.FixedTimeEquals(
                    actualPatchSet,
                    Convert.FromHexString(expectedPatchSetHex)))
                return false;

            string expectedBindingHex;
            switch (receipt.SchemaVersion)
            {
                case LegacySchemaVersion:
                    if (receipt.WorkspaceSnapshotContractId is not null ||
                        receipt.WorkspaceSnapshotSha256 is not null)
                        return false;
                    expectedBindingHex = ComputeLegacyBinding(
                        toolSessionIdentitySha256,
                        operation,
                        changes.Count,
                        expectedPatchSetHex);
                    break;
                case CurrentSchemaVersion:
                    if (!HasValidWorkspaceSnapshot(receipt)) return false;
                    expectedBindingHex = ComputeSnapshotBinding(
                        toolSessionIdentitySha256,
                        operation,
                        changes.Count,
                        expectedPatchSetHex,
                        receipt.WorkspaceSnapshotSha256!);
                    break;
                default:
                    return false;
            }

            return CryptographicOperations.FixedTimeEquals(
                actualBinding,
                Convert.FromHexString(expectedBindingHex));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Matches only frozen v2 and requires the exact patch set and workspace snapshot.</summary>
    public static bool Matches(
        DeveloperPatchVerificationReceipt? receipt,
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        IReadOnlyCollection<FilePatch> changes,
        string workspaceSnapshotSha256)
    {
        if (receipt?.SchemaVersion != CurrentSchemaVersion ||
            !HasNoAuthentication(receipt) || !HasValidWorkspaceSnapshot(receipt) ||
            !TryValidateReceiptShape(receipt, out var actualPatchSet, out var actualBinding))
            return false;

        try
        {
            ValidateInputs(toolSessionIdentitySha256, operation, changes);
            ValidateWorkspaceSnapshot(workspaceSnapshotSha256);
            if (receipt.ChangeCount != changes.Count ||
                !FixedTimeSha256Equals(receipt.WorkspaceSnapshotSha256!, workspaceSnapshotSha256))
                return false;
            var expectedPatchSetHex = ComputePatchSetSha256(changes);
            if (!CryptographicOperations.FixedTimeEquals(
                    actualPatchSet,
                    Convert.FromHexString(expectedPatchSetHex)))
                return false;
            var expectedBindingHex = ComputeSnapshotBinding(
                toolSessionIdentitySha256,
                operation,
                changes.Count,
                expectedPatchSetHex,
                workspaceSnapshotSha256);
            return CryptographicOperations.FixedTimeEquals(
                actualBinding,
                Convert.FromHexString(expectedBindingHex));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Validates frozen v2 receipt identity and metadata without asserting patch contents. Recovery
    /// uses this only during its first pass; a second pass validates the exact reconstructed patch.
    /// </summary>
    public static bool MatchesBoundMetadata(
        DeveloperPatchVerificationReceipt? receipt,
        string toolSessionIdentitySha256,
        DurableOperationContext operation)
    {
        if (receipt?.SchemaVersion != CurrentSchemaVersion ||
            !HasNoAuthentication(receipt) || !HasValidWorkspaceSnapshot(receipt) ||
            !TryValidateReceiptShape(receipt, out _, out var actualBinding))
            return false;
        try
        {
            ValidateMetadataInputs(toolSessionIdentitySha256, operation);
            var expectedBindingHex = ComputeSnapshotBinding(
                toolSessionIdentitySha256,
                operation,
                receipt.ChangeCount,
                receipt.PatchSetSha256,
                receipt.WorkspaceSnapshotSha256!);
            return CryptographicOperations.FixedTimeEquals(
                actualBinding,
                Convert.FromHexString(expectedBindingHex));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static bool MatchesAuthenticated(
        DeveloperPatchVerificationReceipt? receipt,
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        IReadOnlyCollection<FilePatch> changes,
        string workspaceSnapshotSha256,
        IDeveloperReceiptAuthenticator authenticator)
    {
        ArgumentNullException.ThrowIfNull(authenticator);
        if (!TryValidateAuthenticatedShape(receipt, out var actualPatchSet, out var actualBinding,
                out var authentication))
            return false;
        try
        {
            ValidateInputs(toolSessionIdentitySha256, operation, changes);
            ValidateWorkspaceSnapshot(workspaceSnapshotSha256);
            if (receipt!.ChangeCount != changes.Count ||
                !FixedTimeSha256Equals(receipt.WorkspaceSnapshotSha256!, workspaceSnapshotSha256))
                return false;
            var expectedPatchSetHex = ComputePatchSetSha256(changes);
            if (!CryptographicOperations.FixedTimeEquals(
                    actualPatchSet,
                    Convert.FromHexString(expectedPatchSetHex)))
                return false;
            var expectedBindingHex = ComputeSnapshotBinding(
                toolSessionIdentitySha256,
                operation,
                changes.Count,
                expectedPatchSetHex,
                workspaceSnapshotSha256);
            if (!CryptographicOperations.FixedTimeEquals(
                    actualBinding,
                    Convert.FromHexString(expectedBindingHex)))
                return false;
            return authenticator.Verify(
                AuthenticationDomain,
                authentication,
                CreateAuthenticationSubject(
                    changes.Count,
                    expectedPatchSetHex,
                    expectedBindingHex,
                    workspaceSnapshotSha256));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static bool MatchesAuthenticatedBoundMetadata(
        DeveloperPatchVerificationReceipt? receipt,
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        IDeveloperReceiptAuthenticator authenticator)
    {
        ArgumentNullException.ThrowIfNull(authenticator);
        if (!TryValidateAuthenticatedShape(receipt, out _, out var actualBinding,
                out var authentication))
            return false;
        try
        {
            ValidateMetadataInputs(toolSessionIdentitySha256, operation);
            var expectedBindingHex = ComputeSnapshotBinding(
                toolSessionIdentitySha256,
                operation,
                receipt!.ChangeCount,
                receipt.PatchSetSha256,
                receipt.WorkspaceSnapshotSha256!);
            if (!CryptographicOperations.FixedTimeEquals(
                    actualBinding,
                    Convert.FromHexString(expectedBindingHex)))
                return false;
            return authenticator.Verify(
                AuthenticationDomain,
                authentication,
                CreateAuthenticationSubject(
                    receipt.ChangeCount,
                    receipt.PatchSetSha256,
                    expectedBindingHex,
                    receipt.WorkspaceSnapshotSha256!));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static string ComputePatchSetSha256(IReadOnlyCollection<FilePatch> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var ordered = changes
            .Select(CreatePatchChangeEnvelope)
            .OrderBy(change => change.FilePath, StringComparer.Ordinal)
            .ToArray();
        if (ordered.Select(change => change.FilePath).Distinct(StringComparer.Ordinal).Count() != ordered.Length)
            throw new ArgumentException("Developer patch set contains duplicate canonical file paths.", nameof(changes));

        return Convert.ToHexString(
            SHA256.HashData(CanonicalJsonV1.SerializeToUtf8Bytes(
                new PatchSetEnvelope(LegacyContractId, ordered))))
            .ToLowerInvariant();
    }

    private static string ComputeLegacyBinding(
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        int changeCount,
        string patchSetSha256)
    {
        var envelope = new LegacyReceiptBindingEnvelope(
            LegacyContractId,
            toolSessionIdentitySha256,
            operation.NodeKey,
            operation.ActionKey,
            operation.WorkingDirectoryIdentity,
            operation.WorkspaceId,
            operation.WorkspaceGeneration,
            changeCount,
            patchSetSha256);
        return ComputeCanonicalSha256(envelope);
    }

    private static string ComputeSnapshotBinding(
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        int changeCount,
        string patchSetSha256,
        string workspaceSnapshotSha256)
    {
        var envelope = new SnapshotReceiptBindingEnvelope(
            ContractId,
            toolSessionIdentitySha256,
            operation.NodeKey,
            operation.ActionKey,
            operation.WorkingDirectoryIdentity,
            operation.WorkspaceId,
            operation.WorkspaceGeneration,
            changeCount,
            patchSetSha256,
            WorkspaceSnapshotContractId,
            workspaceSnapshotSha256);
        return ComputeCanonicalSha256(envelope);
    }

    private static byte[] CreateAuthenticationSubject(
        int changeCount,
        string patchSetSha256,
        string bindingSha256,
        string workspaceSnapshotSha256) =>
        CanonicalJsonV1.SerializeToUtf8Bytes(new AuthenticationSubjectEnvelope(
            AuthenticatedContractId,
            ContractId,
            changeCount,
            patchSetSha256,
            bindingSha256,
            WorkspaceSnapshotContractId,
            workspaceSnapshotSha256));

    private static string ComputeCanonicalSha256<T>(T envelope) =>
        Convert.ToHexString(SHA256.HashData(CanonicalJsonV1.SerializeToUtf8Bytes(envelope)))
            .ToLowerInvariant();

    private static void ValidateInputs(
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        IReadOnlyCollection<FilePatch> changes)
    {
        ValidateMetadataInputs(toolSessionIdentitySha256, operation);
        ArgumentNullException.ThrowIfNull(changes);
        foreach (var change in changes)
            _ = CreatePatchChangeEnvelope(change);
    }

    private static void ValidateMetadataInputs(
        string toolSessionIdentitySha256,
        DurableOperationContext operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (!IsLowercaseSha256(toolSessionIdentitySha256))
            throw new ArgumentException(
                "Developer tool-session identity must be a lowercase SHA-256 digest.",
                nameof(toolSessionIdentitySha256));
        if (!operation.HasWorkspaceIncarnation)
            throw new ArgumentException(
                "Bound Developer patch verification requires a durable workspace incarnation.",
                nameof(operation));
        if (!string.Equals(operation.ActionKey, "getdiff", StringComparison.Ordinal))
            throw new ArgumentException(
                "Developer patch verification operation must use the getdiff action identity.",
                nameof(operation));
    }

    private static void ValidateWorkspaceSnapshot(string workspaceSnapshotSha256)
    {
        if (!IsLowercaseSha256(workspaceSnapshotSha256))
            throw new ArgumentException(
                "Developer workspace snapshot must be a lowercase SHA-256 digest.",
                nameof(workspaceSnapshotSha256));
    }

    private static bool HasValidWorkspaceSnapshot(DeveloperPatchVerificationReceipt receipt) =>
        string.Equals(
            receipt.WorkspaceSnapshotContractId,
            WorkspaceSnapshotContractId,
            StringComparison.Ordinal) &&
        IsLowercaseSha256(receipt.WorkspaceSnapshotSha256);

    private static bool HasNoAuthentication(DeveloperPatchVerificationReceipt receipt) =>
        receipt.AuthenticationContractId is null &&
        receipt.AuthenticationAlgorithm is null &&
        receipt.AuthenticationKeyId is null &&
        receipt.AuthenticationTrustBundleSequence is null &&
        receipt.AuthenticationSignatureBase64 is null;

    private static bool TryValidateAuthenticatedShape(
        DeveloperPatchVerificationReceipt? receipt,
        out byte[] patchSet,
        out byte[] binding,
        out DeveloperReceiptAuthentication authentication)
    {
        authentication = new DeveloperReceiptAuthentication(string.Empty, string.Empty, string.Empty, 0, string.Empty);
        if (receipt?.SchemaVersion != AuthenticatedSchemaVersion ||
            !HasValidWorkspaceSnapshot(receipt) ||
            !TryValidateReceiptShape(receipt, out patchSet, out binding) ||
            receipt.AuthenticationContractId is null ||
            receipt.AuthenticationAlgorithm is null ||
            receipt.AuthenticationKeyId is null ||
            receipt.AuthenticationTrustBundleSequence is not long sequence ||
            receipt.AuthenticationSignatureBase64 is null)
        {
            patchSet = [];
            binding = [];
            return false;
        }
        authentication = new DeveloperReceiptAuthentication(
            receipt.AuthenticationContractId,
            receipt.AuthenticationAlgorithm,
            receipt.AuthenticationKeyId,
            sequence,
            receipt.AuthenticationSignatureBase64);
        return true;
    }

    private static bool TryValidateReceiptShape(
        DeveloperPatchVerificationReceipt? receipt,
        out byte[] patchSet,
        out byte[] binding)
    {
        patchSet = [];
        binding = [];
        return receipt is not null &&
            receipt.ChangeCount >= 0 &&
            TryDecodeSha256(receipt.PatchSetSha256, out patchSet) &&
            TryDecodeSha256(receipt.BindingSha256, out binding);
    }

    private static PatchChangeEnvelope CreatePatchChangeEnvelope(FilePatch change)
    {
        ArgumentNullException.ThrowIfNull(change);
        ValidatePatchText(change);
        var filePath = ValidateCanonicalRelativePath(change.FilePath);
        if (!Enum.IsDefined(change.Operation))
            throw new ArgumentException("Developer patch set contains an invalid operation.", nameof(change));

        return new PatchChangeEnvelope(
            filePath,
            change.Operation,
            change.OriginalContentHash,
            change.OriginalContent is not null,
            ComputeTextSha256(change.OriginalContent),
            change.NewContent is not null,
            ComputeTextSha256(change.NewContent),
            ComputeTextSha256(change.UnifiedDiff),
            ComputeTextSha256(change.Reason));
    }

    private static void ValidatePatchText(FilePatch change)
    {
        if (change.FilePath is null || change.UnifiedDiff is null || change.Reason is null)
        {
            throw new ArgumentException(
                "Developer patch set requires non-null path, diff, and reason text.",
                nameof(change));
        }
        if (!IsWellFormedUtf16(change.FilePath) ||
            (change.OriginalContentHash is not null && !IsWellFormedUtf16(change.OriginalContentHash)) ||
            (change.OriginalContent is not null && !IsWellFormedUtf16(change.OriginalContent)) ||
            (change.NewContent is not null && !IsWellFormedUtf16(change.NewContent)) ||
            !IsWellFormedUtf16(change.UnifiedDiff) ||
            !IsWellFormedUtf16(change.Reason))
        {
            throw new ArgumentException(
                "Developer patch set requires well-formed UTF-16 text.",
                nameof(change));
        }
    }

    private static bool IsWellFormedUtf16(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (!char.IsSurrogate(character)) continue;
            if (!char.IsHighSurrogate(character) ||
                index + 1 >= value.Length ||
                !char.IsLowSurrogate(value[index + 1]))
                return false;
            index++;
        }
        return true;
    }

    private static string ValidateCanonicalRelativePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || Path.IsPathRooted(value) ||
            value.Contains('\\', StringComparison.Ordinal) ||
            !string.Equals(value, value.Trim(), StringComparison.Ordinal) ||
            value.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new ArgumentException("Developer patch set contains a non-canonical relative file path.");
        return value.Normalize(NormalizationForm.FormC);
    }

    private static string ComputeTextSha256(string? value) =>
        Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(value ?? string.Empty)))
            .ToLowerInvariant();

    private static bool FixedTimeSha256Equals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(left), Convert.FromHexString(right));

    private static bool IsLowercaseSha256(string? value) =>
        value is { Length: 64 } &&
        value.All(character => char.IsAsciiHexDigit(character)) &&
        string.Equals(value, value.ToLowerInvariant(), StringComparison.Ordinal);

    private static bool TryDecodeSha256(string? value, out byte[] bytes)
    {
        bytes = [];
        if (!IsLowercaseSha256(value)) return false;
        bytes = Convert.FromHexString(value!);
        return true;
    }

    private sealed record PatchSetEnvelope(string ContractId, IReadOnlyList<PatchChangeEnvelope> Changes);

    private sealed record PatchChangeEnvelope(
        string FilePath,
        PatchOperation Operation,
        string? OriginalContentHash,
        bool HasOriginalContent,
        string OriginalContentSha256,
        bool HasNewContent,
        string NewContentSha256,
        string UnifiedDiffSha256,
        string ReasonSha256);

    private sealed record LegacyReceiptBindingEnvelope(
        string ContractId,
        string ToolSessionIdentitySha256,
        string NodeKey,
        string ActionKey,
        string WorkingDirectoryIdentity,
        Guid? WorkspaceId,
        Guid? WorkspaceGeneration,
        int ChangeCount,
        string PatchSetSha256);

    private sealed record SnapshotReceiptBindingEnvelope(
        string ContractId,
        string ToolSessionIdentitySha256,
        string NodeKey,
        string ActionKey,
        string WorkingDirectoryIdentity,
        Guid? WorkspaceId,
        Guid? WorkspaceGeneration,
        int ChangeCount,
        string PatchSetSha256,
        string WorkspaceSnapshotContractId,
        string WorkspaceSnapshotSha256);

    private sealed record AuthenticationSubjectEnvelope(
        string ContractId,
        string CoreContractId,
        int ChangeCount,
        string PatchSetSha256,
        string BindingSha256,
        string WorkspaceSnapshotContractId,
        string WorkspaceSnapshotSha256);
}

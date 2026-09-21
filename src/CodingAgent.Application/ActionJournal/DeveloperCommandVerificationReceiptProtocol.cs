using System.Security.Cryptography;
using System.Text;
using CodingAgent.Domain.Models;

namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Creates opaque receipts that bind Developer build/test observations to the exact durable
/// tool-session incarnation, deterministic command operation, terminal command result, and source
/// snapshot. Frozen schemas v1/v2 remain publicly reproducible. Schema v3 adds detached issuer
/// authentication without changing the v2 core binding envelope.
/// </summary>
public static class DeveloperCommandVerificationReceiptProtocol
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    public const short LegacySchemaVersion = 1;
    public const short CurrentSchemaVersion = 2;
    public const short AuthenticatedSchemaVersion = 3;
    public const string LegacyContractId = "developer-command-verification-receipt/v1";
    public const string ContractId = "developer-command-verification-receipt/v2";
    public const string AuthenticatedContractId = "developer-command-verification-receipt/v3";
    public const string WorkspaceSnapshotContractId = "workspace-input/v1";
    public const string AuthenticationDomain = "developer-command-verification-receipt/v3";

    /// <summary>Creates the frozen v1 receipt used by finish policies v3/v4.</summary>
    public static DeveloperCommandVerificationReceipt Create(
        string actionType,
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        CommandResult command)
    {
        ValidateInputs(actionType, toolSessionIdentitySha256, operation, command);
        return new DeveloperCommandVerificationReceipt
        {
            SchemaVersion = LegacySchemaVersion,
            BindingSha256 = ComputeLegacyBinding(
                NormalizeActionType(actionType),
                toolSessionIdentitySha256,
                operation,
                command)
        };
    }

    /// <summary>Creates the frozen v2 receipt bound to the complete source-workspace snapshot.</summary>
    public static DeveloperCommandVerificationReceipt Create(
        string actionType,
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        CommandResult command,
        string workspaceSnapshotSha256)
    {
        ValidateInputs(actionType, toolSessionIdentitySha256, operation, command);
        ValidateWorkspaceSnapshot(workspaceSnapshotSha256);
        return new DeveloperCommandVerificationReceipt
        {
            SchemaVersion = CurrentSchemaVersion,
            BindingSha256 = ComputeSnapshotBinding(
                NormalizeActionType(actionType),
                toolSessionIdentitySha256,
                operation,
                command,
                workspaceSnapshotSha256),
            WorkspaceSnapshotContractId = WorkspaceSnapshotContractId,
            WorkspaceSnapshotSha256 = workspaceSnapshotSha256
        };
    }

    /// <summary>
    /// Creates a v3 receipt whose public core binding remains byte-for-byte equivalent to v2 and
    /// whose detached signature authenticates the receipt kind, v3 contract, and exact v2 binding.
    /// </summary>
    public static DeveloperCommandVerificationReceipt CreateAuthenticated(
        string actionType,
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        CommandResult command,
        string workspaceSnapshotSha256,
        IDeveloperReceiptAuthenticator authenticator)
    {
        ArgumentNullException.ThrowIfNull(authenticator);
        if (!authenticator.CanSign)
            throw new InvalidOperationException("Developer receipt authenticator cannot sign.");
        ValidateInputs(actionType, toolSessionIdentitySha256, operation, command);
        ValidateWorkspaceSnapshot(workspaceSnapshotSha256);
        var binding = ComputeSnapshotBinding(
            NormalizeActionType(actionType),
            toolSessionIdentitySha256,
            operation,
            command,
            workspaceSnapshotSha256);
        var subject = CreateAuthenticationSubject(binding, workspaceSnapshotSha256);
        var authentication = authenticator.Sign(AuthenticationDomain, subject);
        return new DeveloperCommandVerificationReceipt
        {
            SchemaVersion = AuthenticatedSchemaVersion,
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
    /// Cancellation-aware v3 creation path for remote KMS/HSM-backed authenticators. It preserves
    /// the exact v3 receipt subject and serialized contract used by the synchronous compatibility
    /// path.
    /// </summary>
    public static async ValueTask<DeveloperCommandVerificationReceipt> CreateAuthenticatedAsync(
        string actionType,
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        CommandResult command,
        string workspaceSnapshotSha256,
        IDeveloperReceiptAuthenticator authenticator,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authenticator);
        cancellationToken.ThrowIfCancellationRequested();
        if (!authenticator.CanSign)
            throw new InvalidOperationException("Developer receipt authenticator cannot sign.");
        ValidateInputs(actionType, toolSessionIdentitySha256, operation, command);
        ValidateWorkspaceSnapshot(workspaceSnapshotSha256);
        var binding = ComputeSnapshotBinding(
            NormalizeActionType(actionType),
            toolSessionIdentitySha256,
            operation,
            command,
            workspaceSnapshotSha256);
        var subject = CreateAuthenticationSubject(binding, workspaceSnapshotSha256);
        var authentication = await authenticator.SignAsync(
            AuthenticationDomain,
            subject,
            cancellationToken).ConfigureAwait(false);
        return new DeveloperCommandVerificationReceipt
        {
            SchemaVersion = AuthenticatedSchemaVersion,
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
    /// Matches either frozen v1 or v2 core receipt semantics. For v2, the receipt's snapshot is
    /// accepted without asserting which snapshot the caller expected. This overload is retained for
    /// frozen finish policies v3/v4 and intentionally rejects authenticated v3 receipts.
    /// </summary>
    public static bool Matches(
        DeveloperCommandVerificationReceipt? receipt,
        string actionType,
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        CommandResult command)
    {
        if (receipt is null || !HasNoAuthentication(receipt) ||
            !TryDecodeSha256(receipt.BindingSha256, out var actual))
            return false;

        try
        {
            ValidateInputs(actionType, toolSessionIdentitySha256, operation, command);
            var normalizedAction = NormalizeActionType(actionType);
            string expectedHex;
            switch (receipt.SchemaVersion)
            {
                case LegacySchemaVersion:
                    if (receipt.WorkspaceSnapshotContractId is not null ||
                        receipt.WorkspaceSnapshotSha256 is not null)
                        return false;
                    expectedHex = ComputeLegacyBinding(
                        normalizedAction,
                        toolSessionIdentitySha256,
                        operation,
                        command);
                    break;
                case CurrentSchemaVersion:
                    if (!HasValidWorkspaceSnapshot(receipt)) return false;
                    expectedHex = ComputeSnapshotBinding(
                        normalizedAction,
                        toolSessionIdentitySha256,
                        operation,
                        command,
                        receipt.WorkspaceSnapshotSha256!);
                    break;
                default:
                    return false;
            }

            return CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(expectedHex));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Matches only frozen v2 and requires the exact caller-provided workspace snapshot.</summary>
    public static bool Matches(
        DeveloperCommandVerificationReceipt? receipt,
        string actionType,
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        CommandResult command,
        string workspaceSnapshotSha256)
    {
        if (receipt is null || receipt.SchemaVersion != CurrentSchemaVersion ||
            !HasNoAuthentication(receipt) || !HasValidWorkspaceSnapshot(receipt) ||
            !TryDecodeSha256(receipt.BindingSha256, out var actual))
            return false;

        try
        {
            ValidateInputs(actionType, toolSessionIdentitySha256, operation, command);
            ValidateWorkspaceSnapshot(workspaceSnapshotSha256);
            if (!FixedTimeSha256Equals(receipt.WorkspaceSnapshotSha256!, workspaceSnapshotSha256))
                return false;
            var expectedHex = ComputeSnapshotBinding(
                NormalizeActionType(actionType),
                toolSessionIdentitySha256,
                operation,
                command,
                workspaceSnapshotSha256);
            return CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(expectedHex));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Matches only authenticated v3 for the exact command result and workspace snapshot.</summary>
    public static bool MatchesAuthenticated(
        DeveloperCommandVerificationReceipt? receipt,
        string actionType,
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        CommandResult command,
        string workspaceSnapshotSha256,
        IDeveloperReceiptAuthenticator authenticator)
    {
        ArgumentNullException.ThrowIfNull(authenticator);
        if (receipt is null || receipt.SchemaVersion != AuthenticatedSchemaVersion ||
            !HasValidWorkspaceSnapshot(receipt) ||
            !TryDecodeSha256(receipt.BindingSha256, out var actual) ||
            !TryGetAuthentication(receipt, out var authentication))
            return false;
        try
        {
            ValidateInputs(actionType, toolSessionIdentitySha256, operation, command);
            ValidateWorkspaceSnapshot(workspaceSnapshotSha256);
            if (!FixedTimeSha256Equals(receipt.WorkspaceSnapshotSha256!, workspaceSnapshotSha256))
                return false;
            var expectedHex = ComputeSnapshotBinding(
                NormalizeActionType(actionType),
                toolSessionIdentitySha256,
                operation,
                command,
                workspaceSnapshotSha256);
            if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(expectedHex)))
                return false;
            return authenticator.Verify(
                AuthenticationDomain,
                authentication,
                CreateAuthenticationSubject(expectedHex, workspaceSnapshotSha256));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string ComputeLegacyBinding(
        string actionType,
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        CommandResult command)
    {
        var envelope = new LegacyReceiptBindingEnvelope(
            LegacyContractId,
            actionType,
            toolSessionIdentitySha256,
            operation.NodeKey,
            operation.ActionKey,
            operation.WorkingDirectoryIdentity,
            operation.WorkspaceId,
            operation.WorkspaceGeneration,
            command.Status,
            command.FileName,
            command.Arguments,
            command.ExitCode,
            command.Duration.Ticks,
            command.TotalTests,
            command.PassedTests,
            command.FailedTests,
            command.SkippedTests,
            ComputeTextSha256(command.StandardOutput),
            ComputeTextSha256(command.StandardError));
        return ComputeCanonicalSha256(envelope);
    }

    private static string ComputeSnapshotBinding(
        string actionType,
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        CommandResult command,
        string workspaceSnapshotSha256)
    {
        var envelope = new SnapshotReceiptBindingEnvelope(
            ContractId,
            actionType,
            toolSessionIdentitySha256,
            operation.NodeKey,
            operation.ActionKey,
            operation.WorkingDirectoryIdentity,
            operation.WorkspaceId,
            operation.WorkspaceGeneration,
            command.Status,
            command.FileName,
            command.Arguments,
            command.ExitCode,
            command.Duration.Ticks,
            command.TotalTests,
            command.PassedTests,
            command.FailedTests,
            command.SkippedTests,
            ComputeTextSha256(command.StandardOutput),
            ComputeTextSha256(command.StandardError),
            WorkspaceSnapshotContractId,
            workspaceSnapshotSha256);
        return ComputeCanonicalSha256(envelope);
    }

    private static byte[] CreateAuthenticationSubject(
        string bindingSha256,
        string workspaceSnapshotSha256) =>
        CanonicalJsonV1.SerializeToUtf8Bytes(new AuthenticationSubjectEnvelope(
            AuthenticatedContractId,
            ContractId,
            bindingSha256,
            WorkspaceSnapshotContractId,
            workspaceSnapshotSha256));

    private static string ComputeCanonicalSha256<T>(T envelope) =>
        Convert.ToHexString(SHA256.HashData(CanonicalJsonV1.SerializeToUtf8Bytes(envelope)))
            .ToLowerInvariant();

    private static void ValidateInputs(
        string actionType,
        string toolSessionIdentitySha256,
        DurableOperationContext operation,
        CommandResult command)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(command);
        var normalizedAction = NormalizeActionType(actionType);
        if (!IsLowercaseSha256(toolSessionIdentitySha256))
            throw new ArgumentException(
                "Developer tool-session identity must be a lowercase SHA-256 digest.",
                nameof(toolSessionIdentitySha256));
        if (!operation.HasWorkspaceIncarnation)
            throw new ArgumentException(
                "Bound Developer command verification requires a durable workspace incarnation.",
                nameof(operation));
        if (!string.Equals(operation.ActionKey, normalizedAction, StringComparison.Ordinal))
            throw new ArgumentException(
                "Developer command operation does not match the verification action.",
                nameof(operation));
        if (command.FileName is null ||
            command.Arguments is null ||
            command.StandardOutput is null ||
            command.StandardError is null)
        {
            throw new ArgumentException(
                "Developer command verification requires non-null command text fields.",
                nameof(command));
        }
        if (!IsWellFormedUtf16(command.FileName) ||
            !IsWellFormedUtf16(command.Arguments) ||
            !IsWellFormedUtf16(command.StandardOutput) ||
            !IsWellFormedUtf16(command.StandardError))
        {
            throw new ArgumentException(
                "Developer command verification requires well-formed UTF-16 command text fields.",
                nameof(command));
        }
    }

    private static void ValidateWorkspaceSnapshot(string workspaceSnapshotSha256)
    {
        if (!IsLowercaseSha256(workspaceSnapshotSha256))
            throw new ArgumentException(
                "Developer workspace snapshot must be a lowercase SHA-256 digest.",
                nameof(workspaceSnapshotSha256));
    }

    private static bool HasValidWorkspaceSnapshot(DeveloperCommandVerificationReceipt receipt) =>
        string.Equals(
            receipt.WorkspaceSnapshotContractId,
            WorkspaceSnapshotContractId,
            StringComparison.Ordinal) &&
        IsLowercaseSha256(receipt.WorkspaceSnapshotSha256);

    private static bool HasNoAuthentication(DeveloperCommandVerificationReceipt receipt) =>
        receipt.AuthenticationContractId is null &&
        receipt.AuthenticationAlgorithm is null &&
        receipt.AuthenticationKeyId is null &&
        receipt.AuthenticationTrustBundleSequence is null &&
        receipt.AuthenticationSignatureBase64 is null;

    private static bool TryGetAuthentication(
        DeveloperCommandVerificationReceipt receipt,
        out DeveloperReceiptAuthentication authentication)
    {
        authentication = new DeveloperReceiptAuthentication(string.Empty, string.Empty, string.Empty, 0, string.Empty);
        if (receipt.AuthenticationContractId is null ||
            receipt.AuthenticationAlgorithm is null ||
            receipt.AuthenticationKeyId is null ||
            receipt.AuthenticationTrustBundleSequence is not long sequence ||
            receipt.AuthenticationSignatureBase64 is null)
            return false;
        authentication = new DeveloperReceiptAuthentication(
            receipt.AuthenticationContractId,
            receipt.AuthenticationAlgorithm,
            receipt.AuthenticationKeyId,
            sequence,
            receipt.AuthenticationSignatureBase64);
        return true;
    }

    private static string NormalizeActionType(string actionType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actionType);
        var normalized = actionType.Trim().ToLowerInvariant();
        if (normalized is not ("build" or "test"))
            throw new ArgumentException(
                "Developer command verification only supports build or test actions.",
                nameof(actionType));
        return normalized;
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

    private static string ComputeTextSha256(string value) =>
        Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(value)))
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

    private sealed record LegacyReceiptBindingEnvelope(
        string ContractId,
        string ActionType,
        string ToolSessionIdentitySha256,
        string NodeKey,
        string ActionKey,
        string WorkingDirectoryIdentity,
        Guid? WorkspaceId,
        Guid? WorkspaceGeneration,
        CommandExecutionStatus Status,
        string FileName,
        string Arguments,
        int? ExitCode,
        long DurationTicks,
        int? TotalTests,
        int? PassedTests,
        int? FailedTests,
        int? SkippedTests,
        string StandardOutputSha256,
        string StandardErrorSha256);

    private sealed record SnapshotReceiptBindingEnvelope(
        string ContractId,
        string ActionType,
        string ToolSessionIdentitySha256,
        string NodeKey,
        string ActionKey,
        string WorkingDirectoryIdentity,
        Guid? WorkspaceId,
        Guid? WorkspaceGeneration,
        CommandExecutionStatus Status,
        string FileName,
        string Arguments,
        int? ExitCode,
        long DurationTicks,
        int? TotalTests,
        int? PassedTests,
        int? FailedTests,
        int? SkippedTests,
        string StandardOutputSha256,
        string StandardErrorSha256,
        string WorkspaceSnapshotContractId,
        string WorkspaceSnapshotSha256);

    private sealed record AuthenticationSubjectEnvelope(
        string ContractId,
        string CoreContractId,
        string BindingSha256,
        string WorkspaceSnapshotContractId,
        string WorkspaceSnapshotSha256);
}

using CodingAgent.Application.Abstractions;
using System.Security.Cryptography;
using System.Text;

namespace CodingAgent.Application.ActionJournal;

public enum DurableFileMutationKind : byte
{
    Create = 0,
    Update = 1,
    Delete = 2
}

public enum DurableFileContentComparison : byte
{
    ExactBytes = 0,
    BomAwareText = 1
}

public static class DurableFileMutationContractVersions
{
    // Version 1 is the deployed exact-byte Developer contract and must remain replay compatible.
    public const short OperationSchemaVersion = 1;
    public const short ReceiptSchemaVersion = 1;

    // Version 2 adds explicit before/after comparison semantics for source-integration recovery.
    public const short ComparisonAwareOperationSchemaVersion = 2;
    public const short ComparisonAwareReceiptSchemaVersion = 2;
}

public static class DurableFileMutationNodeContracts
{
    public const string DeveloperNodeType = "developer/file-mutation-sequence";
    public const string DeveloperNodeHandlerVersion = "durable-file-node/v1";
    public const short DeveloperNodeSchemaVersion = 1;

    public const string SourceIntegrationNodeType = "source-integration/file-mutation-sequence";
    public const string SourceIntegrationNodeHandlerVersion = "source-integration-file-node/v1";
    public const short SourceIntegrationNodeSchemaVersion = 1;
}

/// <summary>
/// Canonical logical identity for a file mutation. Plaintext relative paths are deliberately excluded
/// from the durable operation input and receipt; callers derive the per-file ActionKey from this digest.
/// </summary>
public static class DurableFileMutationIdentity
{
    public static string NormalizeRelativePath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (Path.IsPathRooted(relativePath))
            throw new ArgumentException("File mutation paths must be relative.", nameof(relativePath));

        var normalized = relativePath.Replace('\\', '/').Normalize(NormalizationForm.FormC);
        var segments = normalized.Split('/');
        if (segments.Length == 0 || segments.Any(segment =>
                segment.Length == 0 || segment is "." or ".." ||
                segment.Contains('\0') || segment.Contains('\r') || segment.Contains('\n') ||
                segment.Contains(':')))
        {
            throw new ArgumentException(
                "File mutation paths cannot contain empty, rooted, traversal, control-character, or drive-qualified segments.",
                nameof(relativePath));
        }

        normalized = string.Join('/', segments);
        return OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
    }

    public static string ComputeRelativePathSha256(string relativePath) =>
        Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(NormalizeRelativePath(relativePath))))
            .ToLowerInvariant();

    public static string CreateActionKey(string relativePath) =>
        $"mutate/{ComputeRelativePathSha256(relativePath)}";
}

/// <summary>
/// One deterministic file-state transition inside a logical Developer candidate workspace.
/// Physical paths and file content are execution-local only; durable journal identity contains only
/// the logical workspace incarnation, relative-path digest, operation kind, and before/after digests.
/// A null content value represents a missing file; an empty byte array represents an existing empty file.
/// </summary>
public sealed record DurableFileMutationRequest(
    DurableOperationContext Context,
    string TargetPath,
    string RelativePath,
    DurableFileMutationKind Mutation,
    byte[]? BeforeContent,
    byte[]? AfterContent,
    string HandlerVersion,
    short OperationSchemaVersion = DurableFileMutationContractVersions.OperationSchemaVersion,
    short ReceiptSchemaVersion = DurableFileMutationContractVersions.ReceiptSchemaVersion,
    DurableFileContentComparison BeforeComparison = DurableFileContentComparison.ExactBytes,
    DurableFileContentComparison AfterComparison = DurableFileContentComparison.ExactBytes,
    string NodeType = DurableFileMutationNodeContracts.DeveloperNodeType,
    string NodeHandlerVersion = DurableFileMutationNodeContracts.DeveloperNodeHandlerVersion,
    short NodeSchemaVersion = DurableFileMutationNodeContracts.DeveloperNodeSchemaVersion,
    IProjectLockLease? MutationLease = null);

public sealed record DurableFileMutationResult(
    Guid? OperationId,
    string RelativePathSha256,
    string? BeforeSha256,
    string? AfterSha256,
    bool ReconciledExistingState);

public interface IDurableFileMutationExecutor
{
    Task<DurableFileMutationResult> ExecuteAsync(
        DurableFileMutationRequest request,
        CancellationToken cancellationToken);
}

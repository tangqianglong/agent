using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.Application.Abstractions;

/// <summary>
/// Durable, non-secret identity for the tool surface accepted by one logical Developer session.
/// Physical workspace paths, endpoint locators, credentials, and process/container instance IDs are
/// intentionally excluded. Future remote/MCP providers must use a different exact ProviderId and
/// freeze their own authenticated server/session identity before dispatch.
/// </summary>
public sealed record DurableToolSessionContract
{
    public required short SchemaVersion { get; init; }
    public required string ProtocolId { get; init; }
    public required string ProviderId { get; init; }
    public required string ToolCatalogSha256 { get; init; }
}

/// <summary>
/// Canonical in-process Developer tool-session contract. The catalog digest binds every accepted
/// action to the handler/replay contract that owns its side effects; it is independent from prompt
/// input hashes and from per-command execution-environment evidence.
/// </summary>
public static class DeveloperToolSessionContractProtocol
{
    public const short CurrentSchemaVersion = 1;
    public const string ProtocolId = "codingagent-tool-session/v1";
    public const string ProviderId = "codingagent-developer-tools/in-process/v1";
    public const string CatalogSchema = "codingagent-developer-tool-catalog/v1";
    public const string FileMutationHandlerVersion = "developer-text-edit/v1";
    public const string DotnetCommandHandlerVersion = "dotnet-tool-command/v3";
    public const string FileMutationReceiptContract = "file-result-receipt/v1";
    public const string StepJournalContract = "codingagent-developer-session-step/v1";

    private static readonly string CatalogDescriptor = string.Join('\n',
    [
        $"schema={CatalogSchema}",
        $"provider={ProviderId}",
        "action=AbortAction;handler=developer-terminal-control/v1",
        $"action=ApplyTextEditsAction;handler={FileMutationHandlerVersion};node={DurableFileMutationNodeContracts.DeveloperNodeHandlerVersion};receipt={FileMutationReceiptContract}",
        $"action=BuildAction;handler={DotnetCommandHandlerVersion}",
        "action=FindReferencesAction;handler=project-semantic-index/v1",
        "action=FindSymbolAction;handler=project-semantic-index/v1",
        "action=FinishAction;handler=developer-terminal-control/v1",
        "action=GetDiffAction;handler=developer-session-diff/v1",
        "action=InspectProjectAction;handler=project-semantic-index/v1",
        "action=ListFilesAction;handler=developer-contained-files/v2",
        "action=ReadFileAction;handler=developer-contained-files/v2",
        "action=ReadFileRangeAction;handler=developer-contained-files/v2",
        "action=ReadTeamMessagesAction;handler=developer-team-workspace/v1",
        "action=SearchTextAction;handler=developer-contained-search/v3",
        "action=SendTeamMessageAction;handler=developer-team-workspace/v1",
        $"action=TestAction;handler={DotnetCommandHandlerVersion}",
        $"step-journal={StepJournalContract};schema={DeveloperSessionStepPayloadLimits.CurrentSchemaVersion}"
    ]);

    public static string ToolCatalogSha256 { get; } = ComputeSha256(CatalogDescriptor);

    public static DurableToolSessionContract Current { get; } = new()
    {
        SchemaVersion = CurrentSchemaVersion,
        ProtocolId = ProtocolId,
        ProviderId = ProviderId,
        ToolCatalogSha256 = ToolCatalogSha256
    };

    public static void Validate(DurableToolSessionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        if (contract.SchemaVersion != CurrentSchemaVersion)
            throw new DeveloperToolSessionContractIntegrityException(
                $"Unsupported Developer tool-session contract schema {contract.SchemaVersion}.");
        if (!string.Equals(contract.ProtocolId, ProtocolId, StringComparison.Ordinal))
            throw new DeveloperToolSessionContractIntegrityException(
                "Developer tool-session protocol identity is invalid or unsupported.");
        if (!string.Equals(contract.ProviderId, ProviderId, StringComparison.Ordinal))
            throw new DeveloperToolSessionContractIntegrityException(
                "Developer tool-session provider identity is invalid or unsupported.");
        ValidateSha256(contract.ToolCatalogSha256, nameof(contract.ToolCatalogSha256));
    }

    public static void EnsureExactMatch(
        DurableToolSessionContract? persisted,
        DurableToolSessionContract expected)
    {
        Validate(expected);
        if (persisted is null)
            throw new DeveloperToolSessionContractCompatibilityException(
                "Legacy Developer session has no durable tool-session contract and cannot be resumed automatically.");
        Validate(persisted);
        if (persisted.SchemaVersion != expected.SchemaVersion ||
            !string.Equals(persisted.ProtocolId, expected.ProtocolId, StringComparison.Ordinal) ||
            !string.Equals(persisted.ProviderId, expected.ProviderId, StringComparison.Ordinal) ||
            !string.Equals(persisted.ToolCatalogSha256, expected.ToolCatalogSha256, StringComparison.Ordinal))
            throw new DeveloperToolSessionContractCompatibilityException(
                "Developer tool-session contract does not exactly match the current tool surface.");
    }

    public static string CreateIdentitySha256(
        Guid sessionId,
        Guid sessionGeneration,
        DurableToolSessionContract contract)
    {
        if (sessionId == Guid.Empty || sessionGeneration == Guid.Empty)
            throw new ArgumentException("Developer tool-session identities cannot be empty.");
        Validate(contract);
        var descriptor = string.Join('\n',
        [
            "schema=codingagent-tool-session-identity/v1",
            $"session={sessionId:D}",
            $"generation={sessionGeneration:D}",
            $"contract-schema={contract.SchemaVersion}",
            $"protocol={contract.ProtocolId}",
            $"provider={contract.ProviderId}",
            $"catalog={contract.ToolCatalogSha256}"
        ]);
        return ComputeSha256(descriptor);
    }

    private static void ValidateSha256(string? value, string parameterName)
    {
        if (value is null || value.Length != 64 ||
            value.Any(character => !char.IsAsciiHexDigit(character)) ||
            !string.Equals(value, value.ToLowerInvariant(), StringComparison.Ordinal))
            throw new DeveloperToolSessionContractIntegrityException(
                $"{parameterName} must be a lowercase 64-character hexadecimal SHA-256 value.");
    }

    private static string ComputeSha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

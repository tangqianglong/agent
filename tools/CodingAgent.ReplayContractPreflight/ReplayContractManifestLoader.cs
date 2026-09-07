using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.ReplayContractPreflight;

public static partial class ReplayContractManifestLoader
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    private static readonly HashSet<string> RootProperties = new(StringComparer.Ordinal)
    {
        "schemaVersion",
        "manifestId",
        "targetOrchestratorVersion",
        "targetWorkerVersion",
        "supportedJournalSchemaVersions",
        "compatibleOrchestratorVersions",
        "compatibleMinimumWorkerVersions",
        "compatibleSourceWorkerVersions",
        "contracts",
        "llmContracts"
    };

    private static readonly HashSet<string> ContractProperties = new(StringComparer.Ordinal)
    {
        "contractId",
        "nodeType",
        "nodeHandlerVersion",
        "nodeSchemaVersion",
        "actionType",
        "actionHandlerVersion",
        "actionSchemaVersion",
        "allowedReplayClasses",
        "observationType",
        "receiptSchemaVersion",
        "commandExecutionContract"
    };

    private static readonly HashSet<string> LlmContractProperties = new(StringComparer.Ordinal)
    {
        "contractId",
        "actionType",
        "handlerVersion",
        "responseContractId",
        "responseContractVersion",
        "parserVersion",
        "validatorVersion"
    };

    private static readonly HashSet<string> CommandExecutionContractProperties = new(StringComparer.Ordinal)
    {
        "schemaVersion",
        "environmentSchemaVersion",
        "backend",
        "environmentDescriptorContractId",
        "backendContractId",
        "lifecycleContractId",
        "captureContractId",
        "routingContractId",
        "toolContractId",
        "toolArtifactSchemaVersion",
        "toolArtifactBinding"
    };

    private static readonly IReadOnlyDictionary<string, byte> ReplayClasses =
        new Dictionary<string, byte>(StringComparer.Ordinal)
        {
            ["Never"] = 0,
            ["VerifyThenRetry"] = 1,
            ["ReplaySafe"] = 2
        };

    public static async Task<ReplayContractManifestEnvelope> LoadAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ReplayContractManifestException(ReplayContractManifestFailureCode.ManifestReadFailed);

        byte[] bytes;
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > ReplayContractManifestProtocol.MaximumManifestBytes)
            {
                throw new ReplayContractManifestException(
                    ReplayContractManifestFailureCode.ManifestTooLarge);
            }

            var expectedLength = checked((int)stream.Length);
            bytes = GC.AllocateUninitializedArray<byte>(expectedLength);
            var offset = 0;
            while (offset < bytes.Length)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(offset), cancellationToken);
                if (read == 0)
                {
                    throw new ReplayContractManifestException(
                        ReplayContractManifestFailureCode.ManifestChangedDuringRead);
                }

                offset += read;
            }

            if (await stream.ReadAsync(new byte[1], cancellationToken) != 0)
            {
                throw new ReplayContractManifestException(
                    ReplayContractManifestFailureCode.ManifestChangedDuringRead);
            }
        }
        catch (ReplayContractManifestException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw new ReplayContractManifestException(
                ReplayContractManifestFailureCode.ManifestReadFailed,
                exception);
        }

        return Load(bytes);
    }

    internal static ReplayContractManifestEnvelope Load(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0)
            throw new ReplayContractManifestException(ReplayContractManifestFailureCode.InvalidUtf8Json);
        if (bytes.Length > ReplayContractManifestProtocol.MaximumManifestBytes)
            throw new ReplayContractManifestException(ReplayContractManifestFailureCode.ManifestTooLarge);
        if (bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf)
            throw new ReplayContractManifestException(ReplayContractManifestFailureCode.InvalidUtf8Json);

        using var document = Parse(bytes);
        EnsureNoDuplicateProperties(document.RootElement);
        EnsureKnownProperties(document.RootElement);

        ReplayContractManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ReplayContractManifest>(bytes, SerializerOptions);
        }
        catch (JsonException exception)
        {
            throw new ReplayContractManifestException(
                ReplayContractManifestFailureCode.InvalidManifest,
                exception);
        }

        if (manifest is null)
            throw new ReplayContractManifestException(ReplayContractManifestFailureCode.InvalidManifest);

        Validate(manifest);
        return new ReplayContractManifestEnvelope(
            manifest,
            Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    internal static byte ParseReplayClass(string value)
    {
        if (!ReplayClasses.TryGetValue(value, out var replayClass))
            throw new ReplayContractManifestException(ReplayContractManifestFailureCode.InvalidManifest);
        return replayClass;
    }

    private static JsonDocument Parse(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return JsonDocument.Parse(
                bytes.ToArray(),
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = 32
                });
        }
        catch (JsonException exception)
        {
            throw new ReplayContractManifestException(
                ReplayContractManifestFailureCode.InvalidUtf8Json,
                exception);
        }
    }

    private static void EnsureNoDuplicateProperties(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                    {
                        throw new ReplayContractManifestException(
                            ReplayContractManifestFailureCode.DuplicateJsonProperty);
                    }

                    EnsureNoDuplicateProperties(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var child in element.EnumerateArray())
                    EnsureNoDuplicateProperties(child);
                break;
        }
    }

    private static void EnsureKnownProperties(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new ReplayContractManifestException(ReplayContractManifestFailureCode.InvalidManifest);

        EnsurePropertySet(root, RootProperties);
        if (!root.TryGetProperty("contracts", out var contracts) ||
            contracts.ValueKind != JsonValueKind.Array)
        {
            throw new ReplayContractManifestException(ReplayContractManifestFailureCode.InvalidManifest);
        }

        foreach (var contract in contracts.EnumerateArray())
        {
            if (contract.ValueKind != JsonValueKind.Object)
                throw new ReplayContractManifestException(ReplayContractManifestFailureCode.InvalidManifest);
            EnsurePropertySet(contract, ContractProperties);
            if (contract.TryGetProperty("commandExecutionContract", out var commandExecutionContract))
            {
                if (commandExecutionContract.ValueKind != JsonValueKind.Object)
                {
                    throw new ReplayContractManifestException(
                        ReplayContractManifestFailureCode.InvalidManifest);
                }

                EnsurePropertySet(commandExecutionContract, CommandExecutionContractProperties);
            }
        }

        if (!root.TryGetProperty("llmContracts", out var llmContracts) ||
            llmContracts.ValueKind != JsonValueKind.Array)
        {
            throw new ReplayContractManifestException(ReplayContractManifestFailureCode.InvalidManifest);
        }

        foreach (var contract in llmContracts.EnumerateArray())
        {
            if (contract.ValueKind != JsonValueKind.Object)
                throw new ReplayContractManifestException(ReplayContractManifestFailureCode.InvalidManifest);
            EnsurePropertySet(contract, LlmContractProperties);
        }
    }

    private static void EnsurePropertySet(JsonElement value, HashSet<string> knownProperties)
    {
        foreach (var property in value.EnumerateObject())
        {
            if (!knownProperties.Contains(property.Name))
            {
                throw new ReplayContractManifestException(
                    ReplayContractManifestFailureCode.UnknownJsonProperty);
            }
        }
    }

    private static void Validate(ReplayContractManifest manifest)
    {
        if (!string.Equals(
                manifest.SchemaVersion,
                ReplayContractManifestProtocol.CurrentSchemaVersion,
                StringComparison.Ordinal) ||
            !ManifestIdRegex().IsMatch(manifest.ManifestId) ||
            !VersionRegex().IsMatch(manifest.TargetOrchestratorVersion) ||
            !VersionRegex().IsMatch(manifest.TargetWorkerVersion))
        {
            Invalid();
        }

        ValidatePositiveSortedSchemas(manifest.SupportedJournalSchemaVersions);
        ValidateSortedVersions(manifest.CompatibleOrchestratorVersions);
        ValidateSortedVersions(manifest.CompatibleMinimumWorkerVersions);
        ValidateSortedVersions(manifest.CompatibleSourceWorkerVersions);

        if (!manifest.CompatibleOrchestratorVersions.Contains(
                manifest.TargetOrchestratorVersion,
                StringComparer.Ordinal) ||
            !manifest.CompatibleMinimumWorkerVersions.Contains(
                manifest.TargetWorkerVersion,
                StringComparer.Ordinal) ||
            !manifest.CompatibleSourceWorkerVersions.Contains(
                manifest.TargetWorkerVersion,
                StringComparer.Ordinal))
        {
            Invalid();
        }

        if (manifest.Contracts is null ||
            manifest.Contracts.Count is 0 or > ReplayContractManifestProtocol.MaximumContracts)
        {
            Invalid();
        }

        var contractIds = new HashSet<string>(StringComparer.Ordinal);
        var tuples = new HashSet<ReplayContractTuple>();
        string? previousContractId = null;
        foreach (var contract in manifest.Contracts)
        {
            if (contract is null ||
                !ManifestIdRegex().IsMatch(contract.ContractId) ||
                !TypeRegex().IsMatch(contract.NodeType) ||
                !VersionRegex().IsMatch(contract.NodeHandlerVersion) ||
                contract.NodeSchemaVersion <= 0 ||
                !TypeRegex().IsMatch(contract.ActionType) ||
                !VersionRegex().IsMatch(contract.ActionHandlerVersion) ||
                contract.ActionSchemaVersion <= 0 ||
                !TypeRegex().IsMatch(contract.ObservationType) ||
                contract.ReceiptSchemaVersion <= 0 ||
                !contractIds.Add(contract.ContractId) ||
                previousContractId is not null &&
                    string.CompareOrdinal(previousContractId, contract.ContractId) >= 0)
            {
                Invalid();
            }

            previousContractId = contract.ContractId;
            ValidateReplayClasses(contract.AllowedReplayClasses);
            ValidateCommandExecutionContract(contract);
            if (!tuples.Add(new ReplayContractTuple(
                    contract.NodeType,
                    contract.NodeHandlerVersion,
                    contract.NodeSchemaVersion,
                    contract.ActionType,
                    contract.ActionHandlerVersion,
                    contract.ActionSchemaVersion)))
            {
                Invalid();
            }
        }


        if (manifest.LlmContracts is null ||
            manifest.LlmContracts.Count is 0 or > ReplayContractManifestProtocol.MaximumContracts)
        {
            Invalid();
        }

        contractIds.Clear();
        var llmTuples = new HashSet<ReplayLlmContractTuple>();
        previousContractId = null;
        foreach (var contract in manifest.LlmContracts)
        {
            if (contract is null ||
                !ManifestIdRegex().IsMatch(contract.ContractId) ||
                !TypeRegex().IsMatch(contract.ActionType) ||
                !VersionRegex().IsMatch(contract.HandlerVersion) ||
                !TypeRegex().IsMatch(contract.ResponseContractId) ||
                contract.ResponseContractVersion <= 0 ||
                !VersionRegex().IsMatch(contract.ParserVersion) ||
                !VersionRegex().IsMatch(contract.ValidatorVersion) ||
                !contractIds.Add(contract.ContractId) ||
                previousContractId is not null &&
                    string.CompareOrdinal(previousContractId, contract.ContractId) >= 0)
            {
                Invalid();
            }

            previousContractId = contract.ContractId;
            if (!llmTuples.Add(new ReplayLlmContractTuple(
                    contract.ActionType,
                    contract.HandlerVersion,
                    contract.ResponseContractId,
                    contract.ResponseContractVersion,
                    contract.ParserVersion,
                    contract.ValidatorVersion)))
            {
                Invalid();
            }
        }
    }

    private static void ValidateCommandExecutionContract(ReplayContractManifestEntry contract)
    {
        var executionContract = contract.CommandExecutionContract;
        if (!string.Equals(contract.ActionType, "process/command", StringComparison.Ordinal))
        {
            if (executionContract is not null)
                Invalid();
            return;
        }

        if (executionContract is null ||
            executionContract.SchemaVersion != DurableCommandExecutionContractProtocol.CurrentSchemaVersion ||
            executionContract.EnvironmentSchemaVersion !=
                CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion ||
            !DurableCommandExecutionContractProtocol.IsCanonicalContractId(
                executionContract.EnvironmentDescriptorContractId) ||
            !DurableCommandExecutionContractProtocol.IsCanonicalContractId(
                executionContract.BackendContractId) ||
            !DurableCommandExecutionContractProtocol.IsCanonicalContractId(
                executionContract.LifecycleContractId) ||
            !DurableCommandExecutionContractProtocol.IsCanonicalContractId(
                executionContract.CaptureContractId) ||
            !DurableCommandExecutionContractProtocol.IsCanonicalContractId(
                executionContract.RoutingContractId) ||
            !DurableCommandExecutionContractProtocol.IsCanonicalContractId(
                executionContract.ToolContractId) ||
            !string.Equals(
                executionContract.RoutingContractId,
                DurableCommandExecutionContractProtocol.RoutingContractId,
                StringComparison.Ordinal) ||
            !string.Equals(
                executionContract.ToolContractId,
                contract.ActionHandlerVersion,
                StringComparison.Ordinal) ||
            executionContract.ToolArtifactSchemaVersion !=
                AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion ||
            !string.Equals(
                executionContract.ToolArtifactBinding,
                DurableCommandExecutionContractProtocol.TargetWriterArtifactBinding,
                StringComparison.Ordinal))
        {
            Invalid();
        }

        var validBackendContract = executionContract.Backend switch
        {
            DurableCommandExecutionContractProtocol.HostBackend =>
                string.Equals(
                    executionContract.EnvironmentDescriptorContractId,
                    DurableCommandExecutionContractProtocol.HostEnvironmentDescriptorContractId,
                    StringComparison.Ordinal) &&
                string.Equals(
                    executionContract.BackendContractId,
                    DurableCommandExecutionContractProtocol.HostBackendContractId,
                    StringComparison.Ordinal) &&
                string.Equals(
                    executionContract.LifecycleContractId,
                    DurableCommandExecutionContractProtocol.HostLifecycleContractId,
                    StringComparison.Ordinal) &&
                string.Equals(
                    executionContract.CaptureContractId,
                    DurableCommandExecutionContractProtocol.HostCaptureContractId,
                    StringComparison.Ordinal),
            DurableCommandExecutionContractProtocol.DockerBackend =>
                string.Equals(
                    executionContract.EnvironmentDescriptorContractId,
                    DurableCommandExecutionContractProtocol.DockerEnvironmentDescriptorContractId,
                    StringComparison.Ordinal) &&
                string.Equals(
                    executionContract.BackendContractId,
                    DurableCommandExecutionContractProtocol.DockerBackendContractId,
                    StringComparison.Ordinal) &&
                string.Equals(
                    executionContract.LifecycleContractId,
                    DurableCommandExecutionContractProtocol.DockerLifecycleContractId,
                    StringComparison.Ordinal) &&
                string.Equals(
                    executionContract.CaptureContractId,
                    DurableCommandExecutionContractProtocol.DockerCaptureContractId,
                    StringComparison.Ordinal),
            _ => false
        };

        if (!validBackendContract)
            Invalid();
    }

    private static void ValidatePositiveSortedSchemas(IReadOnlyList<short>? values)
    {
        if (values is null ||
            values.Count is 0 or > ReplayContractManifestProtocol.MaximumVersionValues)
        {
            Invalid();
        }

        short previous = 0;
        foreach (var value in values)
        {
            if (value <= previous)
                Invalid();
            previous = value;
        }
    }

    private static void ValidateSortedVersions(IReadOnlyList<string>? values)
    {
        if (values is null ||
            values.Count is 0 or > ReplayContractManifestProtocol.MaximumVersionValues)
        {
            Invalid();
        }

        string? previous = null;
        foreach (var value in values)
        {
            if (!VersionRegex().IsMatch(value) ||
                previous is not null && string.CompareOrdinal(previous, value) >= 0)
            {
                Invalid();
            }

            previous = value;
        }
    }

    private static void ValidateReplayClasses(IReadOnlyList<string>? values)
    {
        if (values is null || values.Count is 0 or > 3)
            Invalid();

        var previous = -1;
        foreach (var value in values)
        {
            if (!ReplayClasses.TryGetValue(value, out var current) || current <= previous)
                Invalid();
            previous = current;
        }
    }

    [DoesNotReturn]
    private static void Invalid() =>
        throw new ReplayContractManifestException(ReplayContractManifestFailureCode.InvalidManifest);

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex ManifestIdRegex();

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,51}/v[1-9][0-9]{0,9}$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();

    [GeneratedRegex("^[a-z0-9][a-z0-9._/-]{0,99}$", RegexOptions.CultureInvariant)]
    private static partial Regex TypeRegex();

    private sealed record ReplayContractTuple(
        string NodeType,
        string NodeHandlerVersion,
        short NodeSchemaVersion,
        string ActionType,
        string ActionHandlerVersion,
        short ActionSchemaVersion);

    private sealed record ReplayLlmContractTuple(
        string ActionType,
        string HandlerVersion,
        string ResponseContractId,
        int ResponseContractVersion,
        string ParserVersion,
        string ValidatorVersion);
}

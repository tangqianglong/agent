using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Agents;

/// <summary>
/// Builds the private execution identity used by repeated-action and action-cycle guards.
/// The model-authored top-level rationale is deliberately excluded because it does not change
/// tool execution. Nested edit reasons remain part of the identity because they are reflected in
/// the resulting change metadata.
/// </summary>
internal static class DeveloperActionExecutionFingerprint
{
    public static string Compute(DeveloperAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return ComputeFromCanonicalPayload(DeveloperActionPayloadSerializer.Serialize(action));
    }

    public static string ComputeFromCanonicalPayload(string actionPayload)
    {
        if (actionPayload is null ||
            actionPayload.Length > DeveloperSessionStepPayloadLimits.MaximumActionCharacters)
        {
            throw new DeveloperSessionStepIntegrityException(
                "Developer execution fingerprint action payload is invalid.");
        }

        DeveloperAction action;
        try
        {
            action = JsonSerializer.Deserialize<DeveloperAction>(actionPayload) ??
                throw new JsonException("Developer action payload is null.");
        }
        catch (JsonException exception)
        {
            throw new DeveloperSessionStepIntegrityException(
                $"Developer execution fingerprint action payload is invalid: {exception.Message}");
        }

        if (!string.Equals(
                DeveloperActionPayloadSerializer.Serialize(action),
                actionPayload,
                StringComparison.Ordinal))
        {
            throw new DeveloperSessionStepIntegrityException(
                "Developer execution fingerprint action payload is not canonical.");
        }

        JsonObject root;
        try
        {
            root = JsonNode.Parse(actionPayload) as JsonObject ??
                throw new JsonException("Developer action payload root is not an object.");
        }
        catch (JsonException exception)
        {
            throw new DeveloperSessionStepIntegrityException(
                $"Developer execution fingerprint action payload is invalid: {exception.Message}");
        }

        if (!root.Remove(nameof(DeveloperAction.Reason)))
        {
            throw new DeveloperSessionStepIntegrityException(
                "Developer execution fingerprint action payload is missing its top-level reason.");
        }

        return DeveloperSessionStepPayloadLimits.ComputeSha256(root.ToJsonString());
    }
}

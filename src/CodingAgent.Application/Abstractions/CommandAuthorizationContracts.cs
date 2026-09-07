using System.Security.Cryptography;
using System.Text;

namespace CodingAgent.Application.Abstractions;

/// <summary>Stable schema for the shared command hard-policy evaluation boundary.</summary>
public static class CommandHardPolicyContract
{
    public const short CurrentSchemaVersion = 1;
}

/// <summary>Shared canonical validation for policy identities and non-sensitive decision reasons.</summary>
public static class CommandPolicyEvaluationContract
{
    public const int MaximumReasonCodeCharacters = 128;

    public static bool IsCanonicalPolicySha256(string? value) =>
        value is { Length: 64 } &&
        value.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public static bool IsCanonicalReasonCode(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaximumReasonCodeCharacters)
            return false;

        if (!IsReasonCodeAlphaNumeric(value[0]) || !IsReasonCodeAlphaNumeric(value[^1]))
            return false;

        var previousWasSeparator = false;
        foreach (var character in value)
        {
            if (IsReasonCodeAlphaNumeric(character))
            {
                previousWasSeparator = false;
                continue;
            }
            if (character is not ('-' or '.') || previousWasSeparator)
                return false;
            previousWasSeparator = true;
        }

        return true;
    }

    private static bool IsReasonCodeAlphaNumeric(char character) =>
        character is (>= 'a' and <= 'z') or (>= '0' and <= '9');

    public static string ComputeStablePolicySha256(string canonicalPolicyIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalPolicyIdentity);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPolicyIdentity)))
            .ToLowerInvariant();
    }
}

public enum CommandHardPolicyDisposition : byte
{
    Pass = 0,
    Deny = 1
}

/// <summary>
/// Stable, non-sensitive reason codes emitted by hard-policy evaluation. These codes identify the
/// failed guard without including executable arguments, environment values, or filesystem paths.
/// </summary>
public static class CommandHardPolicyReasonCodes
{
    public const string Passed = "command-hard-policy-passed";
    public const string ArgumentsInvalid = "command-hard-policy-arguments-invalid";
    public const string ArgumentsContainControlCharacters = "command-hard-policy-arguments-control-characters";
    public const string ExecutableNameRejected = "command-hard-policy-executable-name-rejected";
    public const string CapabilityRejected = "command-hard-policy-capability-rejected";
    public const string IsolationRequired = "command-hard-policy-isolation-required";
    public const string ArgumentRejected = "command-hard-policy-argument-rejected";
    public const string EnvironmentRejected = "command-hard-policy-environment-rejected";
    public const string ArgumentPathRejected = "command-hard-policy-argument-path-rejected";
    public const string WorkingDirectoryRejected = "command-hard-policy-working-directory-rejected";
}

/// <summary>
/// Result of fail-closed hard-policy evaluation. <see cref="SafeRejectionMessage"/> must remain
/// bounded and must never contain raw argv, environment values, or filesystem paths. PolicySha256
/// identifies the complete effective policy; reason codes are not policy identities.
/// </summary>
public sealed record CommandHardPolicyEvaluation(
    CommandHardPolicyDisposition Disposition,
    ShellCommand? NormalizedCommand,
    short PolicySchemaVersion,
    string ReasonCode,
    string? SafeRejectionMessage,
    string PolicySha256 = "");

public interface ICommandHardPolicyEvaluator
{
    CommandHardPolicyEvaluation Evaluate(ShellCommand command);
}

/// <summary>Stable schema for command authorization decisions.</summary>
public static class CommandAuthorizationPolicyContract
{
    public const short CurrentSchemaVersion = 1;
}

public enum CommandAuthorizationDisposition : byte
{
    Allow = 0,
    Deny = 1,
    RequireApproval = 2
}

/// <summary>
/// Authorization result carrying the canonical identity of the complete effective policy. A reason
/// code explains one decision but must never be used as the policy identity.
/// </summary>
public sealed record CommandAuthorizationEvaluation(
    CommandAuthorizationDisposition Disposition,
    short PolicySchemaVersion,
    string ReasonCode,
    string PolicySha256 = "");

public interface ICommandAuthorizationPolicy
{
    CommandAuthorizationEvaluation Evaluate(ShellCommand normalizedCommand);
}

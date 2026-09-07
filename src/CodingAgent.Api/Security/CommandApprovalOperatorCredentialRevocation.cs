using CodingAgent.Api.Configuration;

namespace CodingAgent.Api.Security;

public sealed record CommandApprovalOperatorCredentialRevocation(
    long Sequence,
    string CredentialIdSha256,
    DateTimeOffset RevokedAtUtc);

public sealed record CommandApprovalOperatorCredentialRevocationSnapshot(
    DateTimeOffset ObservedAtUtc,
    long HighWatermark,
    IReadOnlyList<CommandApprovalOperatorCredentialRevocation> Revocations);

public interface ICommandApprovalOperatorCredentialRevocationSource
{
    Task<CommandApprovalOperatorCredentialRevocationSnapshot> GetRevocationsAsync(
        IReadOnlyList<string> configuredCredentialIds,
        CancellationToken cancellationToken);
}

public sealed class CommandApprovalOperatorCredentialRevocationUnavailableException : Exception
{
    public CommandApprovalOperatorCredentialRevocationUnavailableException()
        : base("The command-approval operator credential revocation source is unavailable.")
    {
    }

    public CommandApprovalOperatorCredentialRevocationUnavailableException(Exception innerException)
        : base("The command-approval operator credential revocation source is unavailable.", innerException)
    {
    }
}

internal sealed class ConfigurationOnlyCommandApprovalOperatorCredentialRevocationSource(
    TimeProvider timeProvider) : ICommandApprovalOperatorCredentialRevocationSource
{
    public Task<CommandApprovalOperatorCredentialRevocationSnapshot> GetRevocationsAsync(
        IReadOnlyList<string> configuredCredentialIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuredCredentialIds);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new CommandApprovalOperatorCredentialRevocationSnapshot(
            timeProvider.GetUtcNow(),
            0,
            []));
    }
}

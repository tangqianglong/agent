using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;

namespace CodingAgent.Infrastructure.Security;

/// <summary>
/// Validates the final host composition so receipt signing cannot accidentally bypass the
/// process-local deadline and concurrency boundary installed by <c>AddCodingAgent</c>.
/// </summary>
internal static class DeveloperReceiptAuthenticationBoundaryGuard
{
    public static void Validate(
        DeveloperReceiptAuthenticationOptions options,
        IDeveloperReceiptAuthenticator authenticator)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(authenticator);

        if (!options.Enabled)
        {
            if (!ReferenceEquals(authenticator, DisabledDeveloperReceiptAuthenticator.Instance))
            {
                throw new InvalidOperationException(
                    "Developer receipt authentication is disabled, but the registered authenticator can bypass the disabled boundary.");
            }

            return;
        }

        if (authenticator is not BoundedDeveloperReceiptAuthenticator)
        {
            throw new InvalidOperationException(
                "Enabled Developer receipt authentication must resolve to the bounded signing boundary registered by AddCodingAgent. " +
                "Replace the provider inside that boundary rather than replacing IDeveloperReceiptAuthenticator.");
        }
    }
}

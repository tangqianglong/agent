namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Signals that a receipt-authentication provider has classified its current signing failure as
/// transient. Provider adapters must translate only known transient backend failures to this type;
/// cancellation, invalid input, programming errors, and permanent configuration failures must not
/// be wrapped. The exception intentionally carries no provider details or inner exception.
/// </summary>
public sealed class DeveloperReceiptAuthenticationProviderUnavailableException : Exception
{
    public const string PublicMessage =
        "Developer receipt authentication provider is temporarily unavailable.";

    public DeveloperReceiptAuthenticationProviderUnavailableException()
        : base(PublicMessage) { }
}

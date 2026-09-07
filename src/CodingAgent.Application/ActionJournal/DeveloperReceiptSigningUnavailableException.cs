namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Signals a transient loss of the capability required to authenticate a durable Developer
/// verification receipt. The public surface is intentionally fixed and low-sensitivity.
/// </summary>
public sealed class DeveloperReceiptSigningUnavailableException : Exception
{
    public const string PublicMessage =
        "Authenticated Developer receipt signing is temporarily unavailable.";
    public const string FailureCode = "developer_receipt_signing_unavailable";
    public const int DefaultRetryDelaySeconds = 30;
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(DefaultRetryDelaySeconds);

    public DeveloperReceiptSigningUnavailableException()
        : base(PublicMessage) { }
}

using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using Microsoft.Extensions.Hosting;

namespace CodingAgent.Infrastructure.Security;

/// <summary>
/// Fails host startup when the final DI graph replaces the mandatory Developer receipt signing
/// boundary. Registration is owned by <c>AddCodingAgent</c>, not by an individual composition root.
/// </summary>
internal sealed class DeveloperReceiptAuthenticationBoundaryStartupValidator(
    DeveloperReceiptAuthenticationOptions options,
    IDeveloperReceiptAuthenticator authenticator) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        DeveloperReceiptAuthenticationBoundaryGuard.Validate(options, authenticator);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

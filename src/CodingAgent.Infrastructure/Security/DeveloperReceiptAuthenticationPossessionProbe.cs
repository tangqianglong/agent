using System.Security.Cryptography;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CodingAgent.Infrastructure.Security;

internal static class DeveloperReceiptAuthenticationPossessionProbe
{
    private const string ProbeDomain = "provider-possession/v1";
    private const int ChallengeBytes = 32;

    internal static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch
        {
            // Diagnostic sink failures must not change probe outcomes, interrupt recovery,
            // or replace the sanitized exception used to reject permanent startup failures.
        }
    }

    public static async Task ExecuteAsync(
        IDeveloperReceiptAuthenticator authenticator,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authenticator);
        var challenge = RandomNumberGenerator.GetBytes(ChallengeBytes);
        try
        {
            var authentication = await authenticator.SignAsync(
                ProbeDomain,
                challenge,
                cancellationToken).ConfigureAwait(false);
            if (!authenticator.Verify(ProbeDomain, authentication, challenge))
            {
                throw new InvalidOperationException(
                    "Developer receipt authentication possession probe failed local verification.");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(challenge);
        }
    }
}

/// <summary>
/// Proves signing-key possession through the final bounded DI boundary before the host accepts work.
/// A classified transient remote outage leaves the host running but unready; permanent failures stop startup.
/// </summary>
internal sealed class DeveloperReceiptAuthenticationPossessionStartupValidator(
    DeveloperReceiptAuthenticationOptions options,
    IDeveloperReceiptAuthenticator authenticator,
    ILogger<DeveloperReceiptAuthenticationPossessionStartupValidator> logger,
    DeveloperReceiptAuthenticationConfigurationSnapshot? configurationSnapshot = null) : IHostedService
{
    private readonly bool _enabled = (configurationSnapshot ?? new(options)).Enabled;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_enabled)
            return;

        try
        {
            await DeveloperReceiptAuthenticationPossessionProbe.ExecuteAsync(
                authenticator,
                cancellationToken).ConfigureAwait(false);
        }
        catch (DeveloperReceiptAuthenticationProviderUnavailableException)
        {
            DeveloperReceiptAuthenticationPossessionProbe.TryLog(() => logger.LogWarning(
                "Developer receipt authentication provider is unavailable during the startup possession probe; Worker admission remains drained."));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            DeveloperReceiptAuthenticationPossessionProbe.TryLog(() => logger.LogCritical(
                "Developer receipt authentication startup possession probe failed permanently with {ExceptionType}.",
                exception.GetType().FullName));
            throw new InvalidOperationException(
                "Developer receipt authentication startup possession validation failed.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Re-probes only a transiently unavailable external provider at a fixed bounded interval. Permanent
/// provider or trust failures are fail-closed and are not placed into an infinite retry loop.
/// </summary>
internal sealed class DeveloperReceiptAuthenticationProviderRecoveryService : BackgroundService
{
    private readonly DeveloperReceiptAuthenticationOptions _options;
    private readonly IDeveloperReceiptAuthenticator _authenticator;
    private readonly ILogger<DeveloperReceiptAuthenticationProviderRecoveryService> _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public DeveloperReceiptAuthenticationProviderRecoveryService(
        DeveloperReceiptAuthenticationOptions options,
        IDeveloperReceiptAuthenticator authenticator,
        TimeProvider timeProvider,
        ILogger<DeveloperReceiptAuthenticationProviderRecoveryService> logger,
        DeveloperReceiptAuthenticationConfigurationSnapshot? configurationSnapshot = null)
        : this(
            options,
            authenticator,
            logger,
            (delay, cancellationToken) => Task.Delay(delay, timeProvider, cancellationToken),
            configurationSnapshot)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
    }

    internal DeveloperReceiptAuthenticationProviderRecoveryService(
        DeveloperReceiptAuthenticationOptions options,
        IDeveloperReceiptAuthenticator authenticator,
        ILogger<DeveloperReceiptAuthenticationProviderRecoveryService> logger,
        Func<TimeSpan, CancellationToken, Task> delay,
        DeveloperReceiptAuthenticationConfigurationSnapshot? configurationSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(authenticator);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(delay);
        _options = (configurationSnapshot ?? new(options)).CreateOptions();
        _authenticator = authenticator;
        _logger = logger;
        _delay = delay;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled ||
            !string.Equals(
                _options.Provider,
                DeveloperReceiptAuthenticationOptions.AzureKeyVaultProvider,
                StringComparison.Ordinal) ||
            _authenticator is not BoundedDeveloperReceiptAuthenticator boundary)
        {
            return;
        }

        var interval = TimeSpan.FromSeconds(_options.ProviderProbeIntervalSeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            await _delay(interval, stoppingToken).ConfigureAwait(false);
            if (!boundary.RequiresProviderRecoveryProbe ||
                boundary.GetRuntimeStatus().Condition is not
                    DeveloperReceiptAuthenticationRuntimeCondition.Unavailable)
            {
                continue;
            }

            try
            {
                await DeveloperReceiptAuthenticationPossessionProbe.ExecuteAsync(
                    boundary,
                    stoppingToken).ConfigureAwait(false);
                DeveloperReceiptAuthenticationPossessionProbe.TryLog(() => _logger.LogInformation(
                    "Developer receipt authentication provider recovered after a bounded possession probe."));
            }
            catch (DeveloperReceiptAuthenticationProviderUnavailableException)
            {
                DeveloperReceiptAuthenticationPossessionProbe.TryLog(() => _logger.LogWarning(
                    "Developer receipt authentication provider remains unavailable after a bounded possession probe."));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                DeveloperReceiptAuthenticationPossessionProbe.TryLog(() => _logger.LogError(
                    "Developer receipt authentication provider recovery stopped after permanent failure {ExceptionType}.",
                    exception.GetType().FullName));
            }
        }
    }
}

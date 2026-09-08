using CodingAgent.Api.Hosting;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;

namespace CodingAgent.Api.Jobs;

public sealed class DeveloperSessionCleanupReaper(
    IDeveloperSessionWorkspaceCleanup cleanup,
    DeveloperSessionCleanupOptions options,
    ILogger<DeveloperSessionCleanupReaper> logger,
    IHostApplicationLifetime? applicationLifetime = null) : BackgroundService
{
    private readonly DeveloperSessionCleanupLogDispatcher _diagnostics = new();

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _diagnostics.Close();
        return base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _diagnostics.Close();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await RunAsync(stoppingToken).ConfigureAwait(false); }
        finally { _diagnostics.Close(); }
    }

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        // Wait inside ExecuteAsync, never StartAsync: the Host cannot publish ApplicationStarted
        // until every hosted StartAsync/StartedAsync has completed. Hostless callers own admission.
        using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken, applicationLifetime?.ApplicationStopping ?? CancellationToken.None);
        stoppingToken = runCancellation.Token;
        using var closeOnStop = stoppingToken.UnsafeRegister(
            static state => ((DeveloperSessionCleanupLogDispatcher)state!).Close(), _diagnostics);
        if (!await ReaperStartupBarrier.WaitAsync(
                applicationLifetime?.ApplicationStarted ?? new CancellationToken(canceled: true),
                stoppingToken).ConfigureAwait(false))
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = await cleanup.ReapAsync(stoppingToken);
                if (result.ReconciledRecords > 0 || result.DeletedWorkspaces > 0 ||
                    result.RetriedRecords > 0 || result.ExhaustedRecords > 0)
                {
                    _diagnostics.TryLog(() => logger.LogInformation(
                        "Developer-session cleanup sweep completed: reconciled={Reconciled}, deleted={Deleted}, retried={Retried}, exhausted={Exhausted}",
                        result.ReconciledRecords,
                        result.DeletedWorkspaces,
                        result.RetriedRecords,
                        result.ExhaustedRecords));
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("sweep-error");
                _diagnostics.TryLog(() => logger.LogError(exception,
                    "Developer-session cleanup sweep failed; the next bounded sweep will retry"));
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(options.ReaperPollIntervalSeconds), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}

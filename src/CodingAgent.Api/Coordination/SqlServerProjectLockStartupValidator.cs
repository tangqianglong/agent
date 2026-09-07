namespace CodingAgent.Api.Coordination;

/// <summary>
/// Fails Worker startup before the claim loop if the SQL runtime identity cannot use the
/// cross-process source mutation lock.
/// </summary>
public sealed class SqlServerProjectLockStartupValidator(
    SqlServerProjectLockProvider provider,
    ILogger<SqlServerProjectLockStartupValidator> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await provider.ValidateAsync(cancellationToken);
        logger.LogInformation("SQL Server source mutation lock startup validation succeeded");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

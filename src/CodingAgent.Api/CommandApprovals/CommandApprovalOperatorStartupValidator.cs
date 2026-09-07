using CodingAgent.Api.Configuration;
using CodingAgent.Api.Security;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.CommandApprovals;

/// <summary>
/// Fails host startup when the enabled command-approval operator plane is not backed by the
/// isolated, least-privilege SQL Server identity or its central revocation state is unverifiable.
/// </summary>
public sealed class CommandApprovalOperatorStartupValidator : IHostedService
{
    private const string ConnectionStringName = "CodingAgentCommandApprovalOperator";
    private readonly AgentCommandApprovalOperatorOptions _options;
    private readonly IConfiguration _configuration;
    private readonly CommandApprovalOperatorCredentialResolver? _credentials;

    public CommandApprovalOperatorStartupValidator(
        AgentCommandApprovalOperatorOptions options,
        IConfiguration configuration)
        : this(options, configuration, null)
    {
    }

    public CommandApprovalOperatorStartupValidator(
        AgentCommandApprovalOperatorOptions options,
        IConfiguration configuration,
        CommandApprovalOperatorCredentialResolver? credentials)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _credentials = credentials;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return;

        cancellationToken.ThrowIfCancellationRequested();
        // Snapshot once for this startup; request budgets do not bound permission admission.
        var timeoutSeconds = _options.StartupTimeoutSeconds;
        if (timeoutSeconds is < 1 or > 120)
        {
            throw new ArgumentOutOfRangeException(nameof(AgentCommandApprovalOperatorOptions.StartupTimeoutSeconds),
                "StartupTimeoutSeconds must be between 1 and 120.");
        }

        await ExecuteWithDeadlineAsync(timeoutSeconds, ValidateCoreAsync, cancellationToken);
    }

    private async Task ValidateCoreAsync(CancellationToken cancellationToken)
    {
        string? connectionString;
        try
        {
            connectionString = _configuration.GetConnectionString(ConnectionStringName);
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Command-approval operator startup validation could not read its isolated SQL configuration " +
                $"({exception.GetType().Name}).");
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "Enabled command-approval operator startup validation requires " +
                "ConnectionStrings:CodingAgentCommandApprovalOperator.");
        }

        SqlConnection connection;
        try
        {
            connection = await OpenConnectionAsync(connectionString, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SqlException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                "Command-approval operator startup validation was canceled.",
                cancellationToken);
        }
        catch (SqlException exception)
        {
            throw new InvalidOperationException(
                $"Command-approval operator startup validation could not connect to SQL Server " +
                $"(error {exception.Number}).");
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Command-approval operator startup validation could not open its isolated SQL connection " +
                $"({exception.GetType().Name}).");
        }

        await using (connection)
        {
            await SqlServerCommandApprovalOperatorPermissionValidator.ValidateAsync(
                connection,
                cancellationToken);
        }

        if (_options.CredentialRevocationMode !=
            CommandApprovalOperatorCredentialRevocationMode.SqlServer)
        {
            return;
        }

        if (_credentials is null)
        {
            throw new InvalidOperationException(
                "SqlServer command-approval operator credential revocation requires a central revocation resolver.");
        }

        CommandApprovalOperatorCredentialCoverage coverage;
        try
        {
            coverage = await _credentials.GetCredentialCoverageAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (CommandApprovalOperatorCredentialRevocationUnavailableException)
        {
            throw new InvalidOperationException(
                "Command-approval operator startup validation could not verify central credential revocation.");
        }

        if (!coverage.HasRequiredCoverage)
        {
            throw new InvalidOperationException(
                "Central credential revocation leaves insufficient active command-approval Approver coverage.");
        }
    }

    private static async Task ExecuteWithDeadlineAsync(
        int timeoutSeconds,
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            // Await the complete admission operation, including all provider DisposeAsync calls.
            // Cancellation cannot leave a detached permission/coverage check running behind startup.
            await operation(linked.Token);
            cancellationToken.ThrowIfCancellationRequested();
            linked.Token.ThrowIfCancellationRequested();
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Preserve the caller's authority, not a linked/provider token or a cleanup error.
            // Startup exceptions are logged by the host: never retain raw provider/configuration details.
            throw new OperationCanceledException(
                "Command-approval operator startup validation was canceled.", cancellationToken);
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                "Command-approval operator startup validation exceeded its startup deadline.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static async Task<SqlConnection> OpenConnectionAsync(
        string connectionString,
        CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}

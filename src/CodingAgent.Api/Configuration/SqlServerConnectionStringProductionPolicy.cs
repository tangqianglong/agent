using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace CodingAgent.Api.Configuration;

/// <summary>
/// Enforces the process-wide production SQL client contract before the service provider is built.
/// The contract is intentionally limited to connection-establishment, transport, pooling and
/// session-recovery semantics; it does not inspect or emit endpoint or credential material.
/// </summary>
internal sealed class SqlServerConnectionStringProductionPolicy(
    IConfiguration configuration,
    AgentHostRole hostRole,
    bool isProduction)
{
    internal const string ApiApplicationName = "CodingAgent.Api";
    internal const string WorkerApplicationName = "CodingAgent.Worker";
    internal const string OperatorApplicationName = "CodingAgent.CommandApprovalOperator";
    internal const int MinConnectTimeoutSeconds = 5;
    internal const int MaxConnectTimeoutSeconds = 30;
    internal const int MaxPoolSizeLimit = 200;
    internal const int MinLoadBalanceTimeoutSeconds = 60;
    internal const int MaxLoadBalanceTimeoutSeconds = 1_800;

    public void ValidateConfiguration()
    {
        if (!isProduction)
            return;

        var failures = new List<string>();
        var runtimeApplicationName = hostRole switch
        {
            AgentHostRole.Api => ApiApplicationName,
            AgentHostRole.Worker => WorkerApplicationName,
            _ => throw new InvalidOperationException(
                "Production SQL connection validation requires AgentHost:Role=Api or Worker.")
        };

        failures.AddRange(ValidateConnectionString(
            "ConnectionStrings:CodingAgent",
            configuration.GetConnectionString("CodingAgent"),
            runtimeApplicationName));

        if (hostRole == AgentHostRole.Api)
        {
            failures.AddRange(ValidateConnectionString(
                "ConnectionStrings:CodingAgentCommandApprovalOperator",
                configuration.GetConnectionString("CodingAgentCommandApprovalOperator"),
                OperatorApplicationName));
        }

        if (failures.Count > 0)
        {
            throw new OptionsValidationException(
                Options.DefaultName,
                typeof(SqlServerConnectionStringProductionPolicy),
                failures);
        }
    }

    internal static IReadOnlyList<string> ValidateConnectionString(
        string configurationName,
        string? connectionString,
        string expectedApplicationName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configurationName);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedApplicationName);

        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            failures.Add($"Production requires {configurationName}.");
            return failures;
        }

        SqlConnectionStringBuilder builder;
        DbConnectionStringBuilder explicitlyConfigured;
        try
        {
            explicitlyConfigured = new DbConnectionStringBuilder
            {
                ConnectionString = connectionString
            };
            builder = new SqlConnectionStringBuilder(connectionString);
        }
        catch (Exception exception) when (
            exception is ArgumentException or FormatException or OverflowException)
        {
            failures.Add($"Production {configurationName} must be a valid SQL Server connection string.");
            return failures;
        }

        if (string.IsNullOrWhiteSpace(builder.DataSource))
            failures.Add($"Production {configurationName} must specify Server/Data Source.");
        if (string.IsNullOrWhiteSpace(builder.InitialCatalog))
            failures.Add($"Production {configurationName} must specify Database/Initial Catalog.");

        RequireExplicit(explicitlyConfigured, "Encrypt", configurationName, failures);
        if (!(bool)builder.Encrypt)
            failures.Add($"Production {configurationName} requires Encrypt=Mandatory/True or Strict.");

        RequireExplicit(explicitlyConfigured, "TrustServerCertificate", configurationName, failures);
        if (builder.TrustServerCertificate)
            failures.Add($"Production {configurationName} requires TrustServerCertificate=False.");

        RequireExplicit(explicitlyConfigured, "Connect Timeout", configurationName, failures);
        if (builder.ConnectTimeout is < MinConnectTimeoutSeconds or > MaxConnectTimeoutSeconds)
        {
            failures.Add(
                $"Production {configurationName} requires Connect Timeout between " +
                $"{MinConnectTimeoutSeconds} and {MaxConnectTimeoutSeconds} seconds.");
        }

        RequireExplicit(explicitlyConfigured, "Connect Retry Count", configurationName, failures);
        if (builder.ConnectRetryCount != 0)
        {
            failures.Add(
                $"Production {configurationName} requires Connect Retry Count=0 so idle reconnect " +
                "cannot silently cross session-scoped transaction or application-lock boundaries.");
        }

        RequireExplicit(explicitlyConfigured, "MultiSubnetFailover", configurationName, failures);
        if (!builder.MultiSubnetFailover)
            failures.Add($"Production {configurationName} requires MultiSubnetFailover=True.");

        RequireExplicit(explicitlyConfigured, "ApplicationIntent", configurationName, failures);
        if (builder.ApplicationIntent != ApplicationIntent.ReadWrite)
            failures.Add($"Production {configurationName} requires ApplicationIntent=ReadWrite.");

        RequireExplicit(explicitlyConfigured, "Application Name", configurationName, failures);
        if (!string.Equals(builder.ApplicationName, expectedApplicationName, StringComparison.Ordinal))
        {
            failures.Add(
                $"Production {configurationName} requires Application Name={expectedApplicationName}.");
        }

        RequireExplicit(explicitlyConfigured, "Pooling", configurationName, failures);
        if (!builder.Pooling)
            failures.Add($"Production {configurationName} requires Pooling=True for the runtime workload.");

        RequireExplicit(explicitlyConfigured, "Min Pool Size", configurationName, failures);
        if (builder.MinPoolSize != 0)
            failures.Add($"Production {configurationName} requires Min Pool Size=0.");

        RequireExplicit(explicitlyConfigured, "Max Pool Size", configurationName, failures);
        if (builder.MaxPoolSize is < 1 or > MaxPoolSizeLimit)
        {
            failures.Add(
                $"Production {configurationName} requires Max Pool Size between 1 and {MaxPoolSizeLimit}.");
        }

        RequireExplicit(explicitlyConfigured, "Load Balance Timeout", configurationName, failures);
        if (builder.LoadBalanceTimeout is
            < MinLoadBalanceTimeoutSeconds or > MaxLoadBalanceTimeoutSeconds)
        {
            failures.Add(
                $"Production {configurationName} requires Load Balance Timeout between " +
                $"{MinLoadBalanceTimeoutSeconds} and {MaxLoadBalanceTimeoutSeconds} seconds.");
        }

        RequireExplicit(explicitlyConfigured, "Multiple Active Result Sets", configurationName, failures);
        if (builder.MultipleActiveResultSets)
            failures.Add($"Production {configurationName} requires Multiple Active Result Sets=False.");

        RequireExplicit(explicitlyConfigured, "Enlist", configurationName, failures);
        if (builder.Enlist)
            failures.Add($"Production {configurationName} requires Enlist=False.");

        RequireExplicit(explicitlyConfigured, "Persist Security Info", configurationName, failures);
        if (builder.PersistSecurityInfo)
            failures.Add($"Production {configurationName} requires Persist Security Info=False.");

        if (!string.IsNullOrWhiteSpace(builder.AttachDBFilename))
            failures.Add($"Production {configurationName} forbids AttachDbFilename.");
        if (builder.UserInstance)
            failures.Add($"Production {configurationName} forbids User Instance=True.");
        if (!string.IsNullOrWhiteSpace(builder.FailoverPartner))
            failures.Add($"Production {configurationName} forbids Failover Partner; use the HA listener endpoint.");

        return failures;
    }

    private static void RequireExplicit(
        DbConnectionStringBuilder explicitlyConfigured,
        string keyword,
        string configurationName,
        ICollection<string> failures)
    {
        if (!explicitlyConfigured.ContainsKey(keyword))
            failures.Add($"Production {configurationName} must explicitly specify {keyword}.");
    }
}

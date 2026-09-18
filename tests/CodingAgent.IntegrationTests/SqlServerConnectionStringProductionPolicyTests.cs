using CodingAgent.Api.Configuration;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerConnectionStringProductionPolicyTests
{
    [Theory]
    [InlineData(AgentHostRole.Api, "CodingAgent.Api")]
    [InlineData(AgentHostRole.Worker, "CodingAgent.Worker")]
    public void ValidateConnectionString_AcceptsCanonicalRuntimeProfiles(
        AgentHostRole role,
        string expectedApplicationName)
    {
        var connectionString = role == AgentHostRole.Api
            ? TestProductionSqlConnectionStrings.Api
            : TestProductionSqlConnectionStrings.Worker;

        var failures = SqlServerConnectionStringProductionPolicy.ValidateConnectionString(
            "ConnectionStrings:CodingAgent",
            connectionString,
            expectedApplicationName);

        Assert.Empty(failures);
    }

    [Fact]
    public void ValidateConnectionString_AcceptsCanonicalOperatorProfile()
    {
        var failures = SqlServerConnectionStringProductionPolicy.ValidateConnectionString(
            "ConnectionStrings:CodingAgentCommandApprovalOperator",
            TestProductionSqlConnectionStrings.Operator,
            SqlServerConnectionStringProductionPolicy.OperatorApplicationName);

        Assert.Empty(failures);
    }

    [Theory]
    [InlineData(AgentHostRole.Api)]
    [InlineData(AgentHostRole.Worker)]
    public void ValidateConfiguration_AcceptsBoundedLocalProfiles(AgentHostRole role)
    {
        // Configuration-only: no DNS, SQL connection, certificate or host startup.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(CreateBoundedLocalProfiles(role))
            .Build();
        var policy = new SqlServerConnectionStringProductionPolicy(configuration, role, isProduction: true);

        policy.ValidateConfiguration();
    }

    [Theory]
    [InlineData(AgentHostRole.Api, AgentHostRole.Worker, "CodingAgent.Api")]
    [InlineData(AgentHostRole.Worker, AgentHostRole.Api, "CodingAgent.Worker")]
    public void ValidateConfiguration_RejectsSwappedLocalRuntimeProfiles(
        AgentHostRole role,
        AgentHostRole otherRole,
        string expectedApplicationName)
    {
        var values = CreateBoundedLocalProfiles(role);
        values["ConnectionStrings:CodingAgent"] =
            CreateBoundedLocalProfiles(otherRole)["ConnectionStrings:CodingAgent"];
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var policy = new SqlServerConnectionStringProductionPolicy(configuration, role, isProduction: true);

        var exception = Assert.Throws<OptionsValidationException>(policy.ValidateConfiguration);

        Assert.Collection(exception.Failures, failure => Assert.Equal(
            $"Production ConnectionStrings:CodingAgent requires Application Name={expectedApplicationName}.",
            failure));
        Assert.DoesNotContain("agent-sql.internal.invalid", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("local-profile-test-only", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateConfiguration_LocalApiStillRequiresSeparateCommandApprovalProfile()
    {
        var values = CreateBoundedLocalProfiles(AgentHostRole.Api);
        values.Remove("ConnectionStrings:CodingAgentCommandApprovalOperator");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var policy = new SqlServerConnectionStringProductionPolicy(
            configuration, AgentHostRole.Api, isProduction: true);

        var exception = Assert.Throws<OptionsValidationException>(policy.ValidateConfiguration);

        Assert.Collection(exception.Failures, failure => Assert.Equal(
            "Production requires ConnectionStrings:CodingAgentCommandApprovalOperator.", failure));
    }

    [Theory]
    [InlineData("Encrypt", "False", "requires Encrypt")]
    [InlineData("TrustServerCertificate", "True", "TrustServerCertificate=False")]
    [InlineData("Connect Timeout", "0", "Connect Timeout between")]
    [InlineData("Connect Retry Count", "1", "Connect Retry Count=0")]
    [InlineData("MultiSubnetFailover", "False", "MultiSubnetFailover=True")]
    [InlineData("ApplicationIntent", "ReadOnly", "ApplicationIntent=ReadWrite")]
    [InlineData("Application Name", "unexpected", "Application Name=CodingAgent.Api")]
    [InlineData("Pooling", "False", "Pooling=True")]
    [InlineData("Min Pool Size", "1", "Min Pool Size=0")]
    [InlineData("Max Pool Size", "201", "Max Pool Size between")]
    [InlineData("Load Balance Timeout", "0", "Load Balance Timeout between")]
    [InlineData("Multiple Active Result Sets", "True", "Multiple Active Result Sets=False")]
    [InlineData("Enlist", "True", "Enlist=False")]
    [InlineData("Persist Security Info", "True", "Persist Security Info=False")]
    public void ValidateConnectionString_RejectsUnsafeRuntimeSemantics(
        string keyword,
        string value,
        string expectedFailure)
    {
        var builder = new SqlConnectionStringBuilder(TestProductionSqlConnectionStrings.Api)
        {
            [keyword] = value
        };

        var failures = SqlServerConnectionStringProductionPolicy.ValidateConnectionString(
            "ConnectionStrings:CodingAgent",
            builder.ConnectionString,
            SqlServerConnectionStringProductionPolicy.ApiApplicationName);

        Assert.Contains(failures, failure => failure.Contains(expectedFailure, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("AttachDbFilename", "C:\\secret\\agent.mdf", "forbids AttachDbFilename")]
    [InlineData("User Instance", "True", "forbids User Instance")]
    [InlineData("Failover Partner", "private-secondary", "forbids Failover Partner")]
    public void ValidateConnectionString_RejectsUnsupportedTopologyModes(
        string keyword,
        string value,
        string expectedFailure)
    {
        var builder = new SqlConnectionStringBuilder(TestProductionSqlConnectionStrings.Api)
        {
            [keyword] = value
        };

        var failures = SqlServerConnectionStringProductionPolicy.ValidateConnectionString(
            "ConnectionStrings:CodingAgent",
            builder.ConnectionString,
            SqlServerConnectionStringProductionPolicy.ApiApplicationName);

        Assert.Contains(failures, failure => failure.Contains(expectedFailure, StringComparison.Ordinal));
        Assert.DoesNotContain("secret", string.Join(' ', failures), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private-secondary", string.Join(' ', failures), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateConnectionString_RequiresEverySecurityAndRecoveryKeywordExplicitly()
    {
        const string connectionString =
            "Server=tcp:sql.example,1433;Database=CodingAgent;User Id=api;Password=secret;" +
            "Application Name=CodingAgent.Api";

        var failures = SqlServerConnectionStringProductionPolicy.ValidateConnectionString(
            "ConnectionStrings:CodingAgent",
            connectionString,
            SqlServerConnectionStringProductionPolicy.ApiApplicationName);

        foreach (var keyword in new[]
                 {
                     "Encrypt", "TrustServerCertificate", "Connect Timeout", "Connect Retry Count",
                     "MultiSubnetFailover", "ApplicationIntent", "Pooling", "Min Pool Size",
                     "Max Pool Size", "Load Balance Timeout", "Multiple Active Result Sets", "Enlist",
                     "Persist Security Info"
                 })
        {
            Assert.Contains(failures, failure => failure.Contains(
                $"explicitly specify {keyword}",
                StringComparison.Ordinal));
        }

        var flattened = string.Join(' ', failures);
        Assert.DoesNotContain("sql.example", flattened, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", flattened, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateConnectionString_MalformedValueDoesNotLeakConnectionMaterial()
    {
        const string secret = "round246-database-secret";
        var failures = SqlServerConnectionStringProductionPolicy.ValidateConnectionString(
            "ConnectionStrings:CodingAgent",
            $"Server=private-sql;Database=CodingAgent;Password={secret};Unsupported Keyword=value",
            SqlServerConnectionStringProductionPolicy.ApiApplicationName);

        var flattened = string.Join(' ', failures);
        Assert.Contains("must be a valid SQL Server connection string", flattened, StringComparison.Ordinal);
        Assert.DoesNotContain("private-sql", flattened, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, flattened, StringComparison.Ordinal);
        Assert.DoesNotContain("Unsupported Keyword", flattened, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionApiPolicy_RequiresAndValidatesDedicatedOperatorProfile()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CodingAgent"] = TestProductionSqlConnectionStrings.Api,
            ["ConnectionStrings:CodingAgentCommandApprovalOperator"] =
                new SqlConnectionStringBuilder(TestProductionSqlConnectionStrings.Operator)
                {
                    ConnectRetryCount = 1
                }.ConnectionString
        }).Build();
        var policy = new SqlServerConnectionStringProductionPolicy(
            configuration,
            AgentHostRole.Api,
            isProduction: true);

        var exception = Assert.Throws<OptionsValidationException>(policy.ValidateConfiguration);

        Assert.Contains(
            exception.Failures,
            failure => failure.Contains(
                "ConnectionStrings:CodingAgentCommandApprovalOperator requires Connect Retry Count=0",
                StringComparison.Ordinal));
    }

    [Fact]
    public void NonProductionPolicy_DoesNotImposeProductionConnectionContract()
    {
        var configuration = new ConfigurationBuilder().Build();
        var policy = new SqlServerConnectionStringProductionPolicy(
            configuration,
            AgentHostRole.Combined,
            isProduction: false);

        policy.ValidateConfiguration();
    }

    private static Dictionary<string, string?> CreateBoundedLocalProfiles(AgentHostRole role)
    {
        var (userId, applicationName) = role switch
        {
            AgentHostRole.Api => ("coding_agent_local_api", "CodingAgent.Api"),
            AgentHostRole.Worker => ("coding_agent_local_worker", "CodingAgent.Worker"),
            _ => throw new ArgumentOutOfRangeException(nameof(role))
        };
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:CodingAgent"] = CreateBoundedLocalProfile(userId, applicationName)
        };
        if (role == AgentHostRole.Api)
        {
            values["ConnectionStrings:CodingAgentCommandApprovalOperator"] = CreateBoundedLocalProfile(
                "coding_agent_local_command_approval", "CodingAgent.CommandApprovalOperator");
        }

        return values;
    }

    private static string CreateBoundedLocalProfile(string userId, string applicationName)
    {
        // Reserved hostname and dummy credentials are not a deployable connection string.
        const string profile =
            "Server=tcp:agent-sql.internal.invalid,14330;Database=CodingAgentLocal;" +
            "Password=local-profile-test-only;Encrypt=True;TrustServerCertificate=False;" +
            "Connect Timeout=5;Connect Retry Count=0;MultiSubnetFailover=True;ApplicationIntent=ReadWrite;" +
            "Pooling=True;Min Pool Size=0;Max Pool Size=16;Load Balance Timeout=300;" +
            "Multiple Active Result Sets=False;Enlist=False;Persist Security Info=False;";
        // Keep the explicit keyword spellings required by the production contract.
        return profile + $"User Id={userId};Application Name={applicationName};";
    }
}

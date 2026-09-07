namespace CodingAgent.IntegrationTests;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class SqlServerConfiguredFactAttribute : FactAttribute
{
    public SqlServerConfiguredFactAttribute()
    {
        Skip = SqlServerTestEnvironment.GetSkipReason();
    }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class SqlServerConfiguredTheoryAttribute : TheoryAttribute
{
    public SqlServerConfiguredTheoryAttribute()
    {
        Skip = SqlServerTestEnvironment.GetSkipReason();
    }
}

internal static class SqlServerTestEnvironment
{
    internal const string MissingConnectionReason =
        "SQL Server integration tests require CODING_AGENT_SQL_TEST_MASTER_CONNECTION; " +
        "the variable is not configured in this environment.";

    public static string? GetSkipReason() =>
        GetSkipReason(
            Environment.GetEnvironmentVariable("CODING_AGENT_SQL_TEST_MASTER_CONNECTION"),
            Environment.GetEnvironmentVariable("CODING_AGENT_REQUIRE_SQL_TESTS"));

    internal static string? GetSkipReason(string? masterConnection, string? requireSqlTests)
    {
        if (!string.IsNullOrWhiteSpace(masterConnection)) return null;
        return IsEnabled(requireSqlTests) ? null : MissingConnectionReason;
    }

    private static bool IsEnabled(string? value) =>
        string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);
}

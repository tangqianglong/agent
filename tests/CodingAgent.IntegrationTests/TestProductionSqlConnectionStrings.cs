namespace CodingAgent.IntegrationTests;

internal static class TestProductionSqlConnectionStrings
{
    private const string Base =
        "Server=tcp:127.0.0.1,1;Database=CodingAgent;Password=x;" +
        "Encrypt=True;TrustServerCertificate=False;Connect Timeout=5;" +
        "Connect Retry Count=0;MultiSubnetFailover=True;ApplicationIntent=ReadWrite;" +
        "Pooling=True;Min Pool Size=0;Max Pool Size=100;Load Balance Timeout=300;" +
        "Multiple Active Result Sets=False;Enlist=False;Persist Security Info=False;";

    public static string Api => Base + "User Id=api;Application Name=CodingAgent.Api";

    public static string Worker => Base + "User Id=worker;Application Name=CodingAgent.Worker";

    public static string Operator =>
        Base + "User Id=operator;Application Name=CodingAgent.CommandApprovalOperator";
}

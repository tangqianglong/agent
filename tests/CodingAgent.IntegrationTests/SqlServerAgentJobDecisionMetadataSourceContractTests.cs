namespace CodingAgent.IntegrationTests;

public sealed class SqlServerAgentJobDecisionMetadataSourceContractTests
{
    [Fact]
    public void OrdinarySaveAndLegacyImportHaveExplicitDecisionMetadataBoundaries()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src",
            "CodingAgent.Api",
            "Jobs",
            "SqlServerAgentJobStore.cs"));

        Assert.Contains(
            "allowDecisionIdempotencyOnInsert: true",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "allowDecisionIdempotencyOnInsert: false",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "AssertDecisionIdempotencyImmutableAsync(",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "DecisionIdempotencyKeyHash, DecisionIdempotencyRequestHash,\n                 DeploymentRouteSchemaVersion",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "@DecisionIdempotencyKeyHash, @DecisionIdempotencyRequestHash,\n                 @DeploymentRouteSchemaVersion",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "@AllowDecisionIdempotencyOnInsert = 0",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "Decision idempotency metadata may only be created by the atomic decision submission boundary.",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void LegacyDecisionMutationMethodsCannotCarryOrReuseDecisionMetadata()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src",
            "CodingAgent.Api",
            "Jobs",
            "SqlServerAgentJobStore.cs"));

        Assert.True(
            CountOccurrences(source, "RejectDecisionIdempotencyOnLegacyDecisionBoundary(snapshot);") == 2,
            "Both legacy decision mutation methods must reject caller-supplied decision metadata before I/O.");
        Assert.True(
            CountOccurrences(source, "AND DecisionIdempotencyKeyHash IS NULL") >= 2,
            "Both legacy decision UPDATE statements must reject rows already bound to an idempotent decision.");
        Assert.True(
            CountOccurrences(source, "AND DecisionIdempotencyRequestHash IS NULL") >= 2,
            "Both legacy decision UPDATE statements must reject rows already bound to an idempotent decision.");
        Assert.Contains(
            "Decision idempotency metadata is reserved for the atomic SubmitDecisionAsync boundary",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void OrdinaryAndLeasedUpdatesRequireExactDecisionMetadata()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src",
            "CodingAgent.Api",
            "Jobs",
            "SqlServerAgentJobStore.cs"));
        const string keyPredicate =
            "(DecisionIdempotencyKeyHash = @DecisionIdempotencyKeyHash)";
        const string requestPredicate =
            "(DecisionIdempotencyRequestHash = @DecisionIdempotencyRequestHash)";

        Assert.True(
            CountOccurrences(source, keyPredicate) >= 2,
            "Both ordinary and leased UPDATE paths must compare the persisted decision key digest.");
        Assert.True(
            CountOccurrences(source, requestPredicate) >= 2,
            "Both ordinary and leased UPDATE paths must compare the persisted decision request digest.");
        Assert.Contains(
            "snapshot.DecisionIdempotency is null || snapshot.DecisionIdempotency != persisted",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            """new SqlParameter("@DecisionIdempotencyKeyHash", SqlDbType.Char, 64)""",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            """new SqlParameter("@DecisionIdempotencyRequestHash", SqlDbType.Char, 64)""",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DurableDecisionSubmissionValidatesTheCompleteResponseBeforeWritingEventsOrCommitting()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src",
            "CodingAgent.Api",
            "Jobs",
            "SqlServerAgentJobStore.cs"));
        var start = source.IndexOf(
            "private async Task<AgentJobDecisionStoreResult> SubmitDecisionOnceAsync(",
            StringComparison.Ordinal);
        var end = source.IndexOf(
            "internal static async Task<AgentJobDecisionDisposition> ReadDecisionDispositionAsync(",
            start,
            StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var submissionBoundary = source[start..end];

        Assert.Contains("ExecuteReaderAsync(", submissionBoundary, StringComparison.Ordinal);
        Assert.Contains("CommandBehavior.Default", submissionBoundary, StringComparison.Ordinal);
        Assert.DoesNotContain("ExecuteScalarAsync", submissionBoundary, StringComparison.Ordinal);
        var responseValidation = submissionBoundary.IndexOf(
            "ReadDecisionDispositionAsync(reader, cancellationToken)",
            StringComparison.Ordinal);
        var eventInsert = submissionBoundary.IndexOf(
            "InsertNewEventsAsync(connection, transaction, persistenceCandidate, cancellationToken)",
            StringComparison.Ordinal);
        var commit = submissionBoundary.IndexOf(
            "transaction.CommitAsync(cancellationToken)",
            StringComparison.Ordinal);
        Assert.True(responseValidation >= 0 && eventInsert > responseValidation && commit > eventInsert);

        Assert.Contains("reader.FieldCount != 1", source, StringComparison.Ordinal);
        Assert.Contains("reader.GetName(0).Equals(\"Disposition\"", source, StringComparison.Ordinal);
        Assert.Contains("reader.GetFieldType(0) != typeof(int)", source, StringComparison.Ordinal);
        Assert.Contains("reader.ReadAsync(cancellationToken)", source, StringComparison.Ordinal);
        Assert.Contains("reader.NextResultAsync(cancellationToken)", source, StringComparison.Ordinal);
        Assert.Contains("Enum.IsDefined(typeof(AgentJobDecisionDisposition)", source, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        var startIndex = 0;
        while ((startIndex = source.IndexOf(value, startIndex, StringComparison.Ordinal)) >= 0)
        {
            count++;
            startIndex += value.Length;
        }
        return count;
    }

}

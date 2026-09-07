using System.Data;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerAgentJobMutationResponseProtocolTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAcknowledgement_AcceptsDefinedBooleanResult(bool expected)
    {
        using var reader = CreateReader(CreateAcknowledgementTable(expected));

        var actual = await SqlServerAgentJobStore.ReadCancellationAcknowledgementAsync(
            reader,
            CancellationToken.None);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task CancellationAcknowledgement_RejectsInvalidColumnCount()
    {
        using var zeroColumns = CreateReader(new DataTable());
        var missing = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCancellationAcknowledgementAsync(
                zeroColumns,
                CancellationToken.None));
        Assert.Contains("exactly 1 column", missing.Message, StringComparison.Ordinal);

        var extraTable = CreateAcknowledgementTable(true);
        extraTable.Columns.Add("Unexpected", typeof(int));
        using var extraColumns = CreateReader(extraTable);
        var extra = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCancellationAcknowledgementAsync(
                extraColumns,
                CancellationToken.None));
        Assert.Contains("exactly 1 column", extra.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellationAcknowledgement_RejectsWrongNameAndType()
    {
        using var wrongName = CreateReader(CreateTable(
            [("Result", typeof(bool))],
            [true]));
        var name = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCancellationAcknowledgementAsync(
                wrongName,
                CancellationToken.None));
        Assert.Contains("named CanAcknowledge", name.Message, StringComparison.Ordinal);

        using var wrongType = CreateReader(CreateTable(
            [("CanAcknowledge", typeof(byte))],
            [(byte)1]));
        var type = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCancellationAcknowledgementAsync(
                wrongType,
                CancellationToken.None));
        Assert.Contains("CLR type Boolean", type.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellationAcknowledgement_RejectsMissingNullAndMultipleRows()
    {
        using var missingReader = CreateReader(CreateTable([("CanAcknowledge", typeof(bool))]));
        var missing = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCancellationAcknowledgementAsync(
                missingReader,
                CancellationToken.None));
        Assert.Contains("received none", missing.Message, StringComparison.Ordinal);

        using var nullReader = CreateReader(CreateTable(
            [("CanAcknowledge", typeof(bool))],
            new object?[] { null }));
        var nullValue = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCancellationAcknowledgementAsync(
                nullReader,
                CancellationToken.None));
        Assert.Contains("must not be null", nullValue.Message, StringComparison.Ordinal);

        using var multipleReader = CreateReader(CreateTable(
            [("CanAcknowledge", typeof(bool))],
            [true],
            [false]));
        var multiple = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCancellationAcknowledgementAsync(
                multipleReader,
                CancellationToken.None));
        Assert.Contains("more than one", multiple.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellationAcknowledgement_RejectsAdditionalResultSet()
    {
        using var reader = CreateReader(
            CreateAcknowledgementTable(true),
            CreateAcknowledgementTable(false));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCancellationAcknowledgementAsync(
                reader,
                CancellationToken.None));

        Assert.Contains("additional result set", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandApprovalSuspension_AcceptsExactProtocol()
    {
        var approvalId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var requestedAt = DateTimeOffset.Parse("2026-08-29T01:02:03.0000000+00:00");
        var expiresAt = requestedAt.AddMinutes(15);
        using var reader = CreateReader(CreateSuspensionTable(
            approvalId,
            operationId,
            requestedAt,
            expiresAt,
            idempotentReplay: true));

        var result = await SqlServerAgentJobStore.ReadCommandApprovalSuspensionResultAsync(
            reader,
            CancellationToken.None);

        Assert.Equal(approvalId, result.ApprovalId);
        Assert.Equal(operationId, result.OperationId);
        Assert.Equal(requestedAt, result.RequestedAt);
        Assert.Equal(expiresAt, result.ExpiresAt);
        Assert.True(result.IdempotentReplay);
    }

    [Fact]
    public async Task CommandApprovalSuspension_RejectsInvalidColumnCount()
    {
        using var zeroColumns = CreateReader(new DataTable());
        var missing = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCommandApprovalSuspensionResultAsync(
                zeroColumns,
                CancellationToken.None));
        Assert.Contains("exactly 5 columns", missing.Message, StringComparison.Ordinal);

        var extraTable = CreateSuspensionTable();
        extraTable.Columns.Add("Unexpected", typeof(int));
        using var extraColumns = CreateReader(extraTable);
        var extra = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCommandApprovalSuspensionResultAsync(
                extraColumns,
                CancellationToken.None));
        Assert.Contains("exactly 5 columns", extra.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandApprovalSuspension_RejectsWrongNameOrOrder()
    {
        var columns = SuspensionColumns();
        columns[0] = ("OperationId", typeof(Guid));
        columns[1] = ("ApprovalId", typeof(Guid));
        using var reader = CreateReader(CreateTable(columns));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCommandApprovalSuspensionResultAsync(
                reader,
                CancellationToken.None));

        Assert.Contains("column 0", exception.Message, StringComparison.Ordinal);
        Assert.Contains("named ApprovalId", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, typeof(string))]
    [InlineData(1, typeof(string))]
    [InlineData(2, typeof(DateTime))]
    [InlineData(3, typeof(DateTime))]
    [InlineData(4, typeof(byte))]
    public async Task CommandApprovalSuspension_RejectsWrongClrType(int ordinal, Type wrongType)
    {
        var columns = SuspensionColumns();
        columns[ordinal] = (columns[ordinal].Name, wrongType);
        using var reader = CreateReader(CreateTable(columns));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCommandApprovalSuspensionResultAsync(
                reader,
                CancellationToken.None));

        Assert.Contains("CLR type", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "ApprovalId")]
    [InlineData(1, "OperationId")]
    [InlineData(2, "RequestedAt")]
    [InlineData(3, "ExpiresAt")]
    [InlineData(4, "IdempotentReplay")]
    public async Task CommandApprovalSuspension_RejectsNullRequiredValue(int ordinal, string columnName)
    {
        var table = CreateSuspensionTable();
        table.Rows[0][ordinal] = DBNull.Value;
        using var reader = CreateReader(table);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCommandApprovalSuspensionResultAsync(
                reader,
                CancellationToken.None));

        Assert.Contains($"{columnName} must not be null", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandApprovalSuspension_RejectsMissingMultipleAndAdditionalResults()
    {
        using var missingReader = CreateReader(CreateTable(SuspensionColumns()));
        var missing = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCommandApprovalSuspensionResultAsync(
                missingReader,
                CancellationToken.None));
        Assert.Contains("received none", missing.Message, StringComparison.Ordinal);

        var multipleTable = CreateSuspensionTable();
        multipleTable.ImportRow(multipleTable.Rows[0]);
        using var multipleReader = CreateReader(multipleTable);
        var multiple = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCommandApprovalSuspensionResultAsync(
                multipleReader,
                CancellationToken.None));
        Assert.Contains("more than one", multiple.Message, StringComparison.Ordinal);

        using var additionalReader = CreateReader(CreateSuspensionTable(), CreateSuspensionTable());
        var additional = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCommandApprovalSuspensionResultAsync(
                additionalReader,
                CancellationToken.None));
        Assert.Contains("additional result set", additional.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "ApprovalId")]
    [InlineData(1, "OperationId")]
    public async Task CommandApprovalSuspension_RejectsEmptyIdentity(int ordinal, string columnName)
    {
        var table = CreateSuspensionTable();
        table.Rows[0][ordinal] = Guid.Empty;
        using var reader = CreateReader(table);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCommandApprovalSuspensionResultAsync(
                reader,
                CancellationToken.None));

        Assert.Contains($"{columnName} must not be empty", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task CommandApprovalSuspension_RejectsNonPositiveLifetime(int expiryOffsetSeconds)
    {
        var requestedAt = DateTimeOffset.Parse("2026-08-29T01:02:03.0000000+00:00");
        using var reader = CreateReader(CreateSuspensionTable(
            requestedAt: requestedAt,
            expiresAt: requestedAt.AddSeconds(expiryOffsetSeconds)));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadCommandApprovalSuspensionResultAsync(
                reader,
                CancellationToken.None));

        Assert.Contains("later than RequestedAt", exception.Message, StringComparison.Ordinal);
    }

    public static TheoryData<bool, byte, Guid?, byte?, DateTimeOffset?, AgentJobCancellationDisposition>
        ValidCancellationResults =>
        new()
        {
            {
                true,
                (byte)AgentJobCancellationDisposition.Accepted,
                Guid.Parse("0381f89f-7c28-48f8-bd73-6a31624a9e35"),
                (byte)AgentJobStatus.Running,
                DateTimeOffset.Parse("2026-08-29T01:02:03.0000000+00:00"),
                AgentJobCancellationDisposition.Accepted
            },
            {
                false,
                (byte)AgentJobCancellationDisposition.ExactReplay,
                Guid.Parse("0381f89f-7c28-48f8-bd73-6a31624a9e35"),
                (byte)AgentJobStatus.Running,
                DateTimeOffset.Parse("2026-08-29T01:02:03.0000000+00:00"),
                AgentJobCancellationDisposition.ExactReplay
            },
            {
                false,
                (byte)AgentJobCancellationDisposition.NotFound,
                null,
                null,
                null,
                AgentJobCancellationDisposition.NotFound
            },
            {
                false,
                (byte)AgentJobCancellationDisposition.TerminalReplay,
                Guid.Parse("0381f89f-7c28-48f8-bd73-6a31624a9e35"),
                (byte)AgentJobStatus.Cancelled,
                DateTimeOffset.Parse("2026-08-29T01:02:03.0000000+00:00"),
                AgentJobCancellationDisposition.TerminalReplay
            }
        };

    [Theory]
    [MemberData(nameof(ValidCancellationResults))]
    public async Task JobCancellation_AcceptsEachDefinedDisposition(
        bool accepted,
        byte disposition,
        Guid? requestId,
        byte? jobStatus,
        DateTimeOffset? jobUpdatedAt,
        AgentJobCancellationDisposition expected)
    {
        using var reader = CreateReader(CreateCancellationTable(
            accepted,
            disposition,
            requestId,
            jobStatus,
            jobUpdatedAt));

        var result = await SqlServerAgentJobStore.ReadAgentJobCancellationResultAsync(
            reader,
            CancellationToken.None);

        Assert.Equal(expected, result.Disposition);
        Assert.Equal(requestId, result.RequestId);
        Assert.Equal(jobStatus is null ? null : (AgentJobStatus?)jobStatus.Value, result.JobStatus);
        Assert.Equal(jobUpdatedAt, result.JobUpdatedAt);
    }

    [Fact]
    public async Task JobCancellation_RejectsInvalidColumnCount()
    {
        using var zeroColumns = CreateReader(new DataTable());
        var missing = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobCancellationResultAsync(
                zeroColumns,
                CancellationToken.None));
        Assert.Contains("exactly 5 columns", missing.Message, StringComparison.Ordinal);

        var extraTable = CreateCancellationTable();
        extraTable.Columns.Add("Unexpected", typeof(int));
        using var extraColumns = CreateReader(extraTable);
        var extra = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobCancellationResultAsync(
                extraColumns,
                CancellationToken.None));
        Assert.Contains("exactly 5 columns", extra.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JobCancellation_RejectsWrongNameOrOrder()
    {
        var columns = CancellationColumns();
        columns[0] = ("Disposition", typeof(bool));
        columns[1] = ("Accepted", typeof(byte));
        using var reader = CreateReader(CreateTable(columns));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobCancellationResultAsync(
                reader,
                CancellationToken.None));

        Assert.Contains("column 0", exception.Message, StringComparison.Ordinal);
        Assert.Contains("named Accepted", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, typeof(byte))]
    [InlineData(1, typeof(int))]
    [InlineData(2, typeof(string))]
    [InlineData(3, typeof(int))]
    [InlineData(4, typeof(DateTime))]
    public async Task JobCancellation_RejectsWrongClrType(int ordinal, Type wrongType)
    {
        var columns = CancellationColumns();
        columns[ordinal] = (columns[ordinal].Name, wrongType);
        using var reader = CreateReader(CreateTable(columns));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobCancellationResultAsync(
                reader,
                CancellationToken.None));

        Assert.Contains("CLR type", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "Accepted")]
    [InlineData(1, "Disposition")]
    public async Task JobCancellation_RejectsNullRequiredValue(int ordinal, string columnName)
    {
        var table = CreateCancellationTable();
        table.Rows[0][ordinal] = DBNull.Value;
        using var reader = CreateReader(table);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobCancellationResultAsync(
                reader,
                CancellationToken.None));

        Assert.Contains($"{columnName} must not be null", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JobCancellation_RejectsMissingMultipleAndAdditionalResults()
    {
        using var missingReader = CreateReader(CreateTable(CancellationColumns()));
        var missing = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobCancellationResultAsync(
                missingReader,
                CancellationToken.None));
        Assert.Contains("received none", missing.Message, StringComparison.Ordinal);

        var multipleTable = CreateCancellationTable();
        multipleTable.ImportRow(multipleTable.Rows[0]);
        using var multipleReader = CreateReader(multipleTable);
        var multiple = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobCancellationResultAsync(
                multipleReader,
                CancellationToken.None));
        Assert.Contains("more than one", multiple.Message, StringComparison.Ordinal);

        using var additionalReader = CreateReader(CreateCancellationTable(), CreateCancellationTable());
        var additional = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobCancellationResultAsync(
                additionalReader,
                CancellationToken.None));
        Assert.Contains("additional result set", additional.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(255)]
    public async Task JobCancellation_RejectsUnknownDisposition(byte disposition)
    {
        using var reader = CreateReader(CreateCancellationTable(disposition: disposition));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobCancellationResultAsync(
                reader,
                CancellationToken.None));

        Assert.Contains("Disposition value", exception.Message, StringComparison.Ordinal);
        Assert.Contains("outside the supported protocol range", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(255)]
    public async Task JobCancellation_RejectsUnknownJobStatus(byte status)
    {
        using var reader = CreateReader(CreateCancellationTable(
            disposition: (byte)AgentJobCancellationDisposition.ExactReplay,
            requestId: Guid.NewGuid(),
            jobStatus: status,
            jobUpdatedAt: DateTimeOffset.UtcNow));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobCancellationResultAsync(
                reader,
                CancellationToken.None));

        Assert.Contains("JobStatus value", exception.Message, StringComparison.Ordinal);
        Assert.Contains("outside the supported protocol range", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JobCancellation_RejectsInconsistentAcceptedDispositionPair()
    {
        using var reader = CreateReader(CreateCancellationTable(
            accepted: true,
            disposition: (byte)AgentJobCancellationDisposition.ExactReplay,
            requestId: Guid.NewGuid()));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobCancellationResultAsync(
                reader,
                CancellationToken.None));

        Assert.Contains("inconsistent", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JobCancellation_RejectsAcceptedWithoutRequestIdentity()
    {
        using var reader = CreateReader(CreateCancellationTable(
            accepted: true,
            disposition: (byte)AgentJobCancellationDisposition.Accepted));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobCancellationResultAsync(
                reader,
                CancellationToken.None));

        Assert.Contains("must include its immutable RequestId", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JobCancellation_RejectsEmptyRequestIdentity()
    {
        using var reader = CreateReader(CreateCancellationTable(
            disposition: (byte)AgentJobCancellationDisposition.ExactReplay,
            requestId: Guid.Empty));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobCancellationResultAsync(
                reader,
                CancellationToken.None));

        Assert.Contains("RequestId must not be empty", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task JobCancellation_RejectsNotFoundMetadata(int metadataOrdinal)
    {
        Guid? requestId = metadataOrdinal == 0 ? Guid.NewGuid() : null;
        byte? jobStatus = metadataOrdinal == 1 ? (byte)AgentJobStatus.Queued : null;
        DateTimeOffset? updatedAt = metadataOrdinal == 2 ? DateTimeOffset.UtcNow : null;
        using var reader = CreateReader(CreateCancellationTable(
            requestId: requestId,
            jobStatus: jobStatus,
            jobUpdatedAt: updatedAt));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobCancellationResultAsync(
                reader,
                CancellationToken.None));

        Assert.Contains("must not include durable job metadata", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SchemaProcedures_EmitExactNamedResponseColumns()
    {
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var acknowledgement = ExtractProcedure(schema, "AssertAgentJobCancellationAcknowledgement");
        var suspension = ExtractProcedure(schema, "SuspendAgentJobForCommandApproval");
        var cancellation = ExtractProcedure(schema, "RequestAgentJobCancellation");

        Assert.Equal(2, CountOccurrences(acknowledgement, " AS CanAcknowledge;"));
        Assert.Contains("SELECT CAST(0 AS bit) AS CanAcknowledge;", acknowledgement, StringComparison.Ordinal);
        Assert.Contains("SELECT CAST(1 AS bit) AS CanAcknowledge;", acknowledgement, StringComparison.Ordinal);

        foreach (var alias in new[]
                 {
                     "@ApprovalId AS ApprovalId",
                     "@OperationId AS OperationId",
                     "@RequestedAt AS RequestedAt",
                     "@ExpiresAt AS ExpiresAt",
                     "@IdempotentReplay AS IdempotentReplay"
                 })
        {
            Assert.Equal(1, CountOccurrences(suspension, alias));
        }

        foreach (var alias in new[]
                 {
                     "@ResultAccepted AS Accepted",
                     "@ResultDisposition AS Disposition",
                     "@ResultRequestId AS RequestId",
                     "@ResultJobStatus AS JobStatus",
                     "@ResultJobUpdatedAt AS JobUpdatedAt"
                 })
        {
            Assert.Equal(1, CountOccurrences(cancellation, alias));
        }
    }

    [Fact]
    public void StoreSource_ValidatesMutationResponsesBeforeCommitAndDoesNotHideResultSets()
    {
        var schemaPath = SqlServerAgentJobStoreDatabase.FindSchemaScript();
        var repositoryRoot = Directory.GetParent(Path.GetDirectoryName(schemaPath)!)!.FullName;
        var source = File.ReadAllText(Path.Combine(
            repositoryRoot,
            "src",
            "CodingAgent.Api",
            "Jobs",
            "SqlServerAgentJobStore.cs"));

        var acknowledgement = ExtractMethod(
            source,
            "private static async Task<bool> AssertCancellationAcknowledgementAsync(");
        Assert.Contains("CommandBehavior.Default", acknowledgement, StringComparison.Ordinal);
        Assert.Contains("ReadCancellationAcknowledgementAsync", acknowledgement, StringComparison.Ordinal);
        Assert.DoesNotContain("ExecuteScalarAsync", acknowledgement, StringComparison.Ordinal);

        var suspension = ExtractMethod(
            source,
            "private async Task<AgentCommandApprovalSuspensionResult> SuspendForCommandApprovalOnceAsync(");
        Assert.Contains("CommandBehavior.Default", suspension, StringComparison.Ordinal);
        Assert.True(
            suspension.IndexOf("ReadCommandApprovalSuspensionResultAsync", StringComparison.Ordinal) <
            suspension.IndexOf("InsertNewEventsAsync", StringComparison.Ordinal));
        Assert.True(
            suspension.IndexOf("ReadCommandApprovalSuspensionResultAsync", StringComparison.Ordinal) <
            suspension.IndexOf("CommitAsync", StringComparison.Ordinal));

        var cancellation = ExtractMethod(
            source,
            "private async Task<AgentJobCancellationResult> RequestCancellationOnceAsync(");
        Assert.Contains("BeginTransactionAsync", cancellation, StringComparison.Ordinal);
        Assert.Contains("command.Transaction = transaction", cancellation, StringComparison.Ordinal);
        Assert.Contains("CommandBehavior.Default", cancellation, StringComparison.Ordinal);
        Assert.Contains("TryRollbackAsync(transaction)", cancellation, StringComparison.Ordinal);
        Assert.DoesNotContain("CommandBehavior.SingleResult", cancellation, StringComparison.Ordinal);
        Assert.True(
            cancellation.IndexOf("ReadAgentJobCancellationResultAsync", StringComparison.Ordinal) <
            cancellation.IndexOf("CommitAsync", StringComparison.Ordinal));
    }

    private static DataTableReader CreateReader(params DataTable[] tables) => new(tables);

    private static DataTable CreateAcknowledgementTable(bool value) =>
        CreateTable([("CanAcknowledge", typeof(bool))], [value]);

    private static DataTable CreateSuspensionTable(
        Guid? approvalId = null,
        Guid? operationId = null,
        DateTimeOffset? requestedAt = null,
        DateTimeOffset? expiresAt = null,
        bool idempotentReplay = false)
    {
        requestedAt ??= DateTimeOffset.Parse("2026-08-29T01:02:03.0000000+00:00");
        expiresAt ??= requestedAt.Value.AddMinutes(15);
        return CreateTable(
            SuspensionColumns(),
            [
                approvalId ?? Guid.Parse("b94cf91e-1e49-44bf-bfea-1ce6db2400e2"),
                operationId ?? Guid.Parse("ad4cdd69-dc2c-4e5a-8e24-ce509d5e6429"),
                requestedAt.Value,
                expiresAt.Value,
                idempotentReplay
            ]);
    }

    private static DataTable CreateCancellationTable(
        bool accepted = false,
        byte disposition = (byte)AgentJobCancellationDisposition.NotFound,
        Guid? requestId = null,
        byte? jobStatus = null,
        DateTimeOffset? jobUpdatedAt = null) =>
        CreateTable(
            CancellationColumns(),
            [accepted, disposition, requestId, jobStatus, jobUpdatedAt]);

    private static (string Name, Type Type)[] SuspensionColumns() =>
    [
        ("ApprovalId", typeof(Guid)),
        ("OperationId", typeof(Guid)),
        ("RequestedAt", typeof(DateTimeOffset)),
        ("ExpiresAt", typeof(DateTimeOffset)),
        ("IdempotentReplay", typeof(bool))
    ];

    private static (string Name, Type Type)[] CancellationColumns() =>
    [
        ("Accepted", typeof(bool)),
        ("Disposition", typeof(byte)),
        ("RequestId", typeof(Guid)),
        ("JobStatus", typeof(byte)),
        ("JobUpdatedAt", typeof(DateTimeOffset))
    ];

    private static DataTable CreateTable(
        IReadOnlyList<(string Name, Type Type)> columns,
        params object?[][] rows)
    {
        var table = new DataTable();
        foreach (var column in columns) table.Columns.Add(column.Name, column.Type);
        foreach (var values in rows)
        {
            table.Rows.Add(values.Select(value => value ?? DBNull.Value).ToArray());
        }
        return table;
    }

    private static string ExtractProcedure(string schema, string name)
    {
        var start = schema.IndexOf($"CREATE OR ALTER PROCEDURE agent.{name}", StringComparison.Ordinal);
        Assert.True(start >= 0, $"Procedure {name} was not found.");
        var end = schema.IndexOf("\nGO\n", start, StringComparison.Ordinal);
        Assert.True(end > start, $"Procedure {name} was not terminated by GO.");
        return schema[start..end];
    }

    private static string ExtractMethod(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Method {signature} was not found.");
        var bodyStart = source.IndexOf('{', start);
        Assert.True(bodyStart > start);
        var depth = 0;
        for (var index = bodyStart; index < source.Length; index++)
        {
            if (source[index] == '{') depth++;
            if (source[index] != '}') continue;
            depth--;
            if (depth == 0) return source[start..(index + 1)];
        }

        throw new InvalidOperationException($"Method {signature} has no complete body.");
    }

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }
}

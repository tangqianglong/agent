using System.Data;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerAgentJobLeaseResponseProtocolTests
{
    private const string TenantHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string PrincipalHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string DecisionKeyHash = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    private const string DecisionRequestHash = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";
    private const int LeaseDurationMilliseconds = 30_000;
    private static readonly Guid DefaultJobId = Guid.Parse("8f5368f1-b586-465d-9e8b-6623d780355c");
    private static readonly DateTimeOffset LeaseIssuedAt =
        DateTimeOffset.Parse("2026-08-29T12:34:26.0000000+00:00");

    [Fact]
    public async Task Claim_AcceptsExactTypedProtocol()
    {
        var jobId = Guid.NewGuid();
        var parentJobId = Guid.NewGuid();
        using var reader = CreateReader(CreateClaimTable(
            jobId: jobId,
            status: AgentJobStatus.ApprovalIntegrating,
            leaseOwner: "decision-worker-a",
            previousFencingToken: 41,
            fencingToken: 42,
            cancellationRequested: true,
            parentJobId: parentJobId,
            decisionKeyHash: DecisionKeyHash,
            decisionRequestHash: DecisionRequestHash));

        var response = Assert.IsType<SqlServerAgentJobStore.AgentJobLeaseClaimResponse>(
            await SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(reader, CancellationToken.None));

        Assert.Equal(jobId, response.JobId);
        Assert.Equal(new AgentResourceOwner(TenantHash, PrincipalHash), response.Owner);
        Assert.Equal(AgentJobStatus.ApprovalIntegrating, response.Status);
        Assert.Equal("{\"attempt\":2}", response.Payload);
        Assert.Equal("decision-worker-a", response.LeaseOwner);
        Assert.Equal(41, response.PreviousFencingToken);
        Assert.Equal(42, response.FencingToken);
        Assert.Equal(LeaseIssuedAt, response.LeaseIssuedAt);
        Assert.Equal(LeaseIssuedAt.AddMilliseconds(LeaseDurationMilliseconds), response.LeaseExpiresAt);
        Assert.True(response.CancellationRequested);
        Assert.Equal(parentJobId, response.ParentJobId);
        Assert.Equal(
            new AgentJobDecisionIdempotency(DecisionKeyHash, DecisionRequestHash),
            response.DecisionIdempotency);
    }

    [Fact]
    public async Task Claim_AcceptsNoRowAsNoAvailableLease()
    {
        using var reader = CreateReader(CreateTable(ClaimColumns()));
        Assert.Null(await SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(
            reader,
            CancellationToken.None));
    }

    [Fact]
    public async Task Claim_RejectsInvalidColumnCount()
    {
        using var zeroColumns = CreateReader(new DataTable());
        var missing = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(
                zeroColumns,
                CancellationToken.None));
        Assert.Contains("exactly 14 columns", missing.Message, StringComparison.Ordinal);

        var extraTable = CreateClaimTable();
        extraTable.Columns.Add("Unexpected", typeof(int));
        using var extraColumns = CreateReader(extraTable);
        var extra = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(
                extraColumns,
                CancellationToken.None));
        Assert.Contains("exactly 14 columns", extra.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Claim_RejectsWrongColumnNameOrOrder()
    {
        var columns = ClaimColumns();
        columns[0] = ("TenantIdSha256", typeof(Guid));
        columns[1] = ("JobId", typeof(string));
        using var reader = CreateReader(CreateTable(columns));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(
                reader,
                CancellationToken.None));

        Assert.Contains("column 0", exception.Message, StringComparison.Ordinal);
        Assert.Contains("named JobId", exception.Message, StringComparison.Ordinal);
    }

    public static TheoryData<int, Type> ClaimWrongTypes =>
        new()
        {
            { 0, typeof(string) },
            { 1, typeof(Guid) },
            { 2, typeof(Guid) },
            { 3, typeof(int) },
            { 4, typeof(byte[]) },
            { 5, typeof(Guid) },
            { 6, typeof(int) },
            { 7, typeof(int) },
            { 8, typeof(DateTime) },
            { 9, typeof(DateTime) },
            { 10, typeof(byte) },
            { 11, typeof(string) },
            { 12, typeof(byte[]) },
            { 13, typeof(byte[]) }
        };

    [Theory]
    [MemberData(nameof(ClaimWrongTypes))]
    public async Task Claim_RejectsWrongClrType(int ordinal, Type wrongType)
    {
        var columns = ClaimColumns();
        columns[ordinal] = (columns[ordinal].Name, wrongType);
        using var reader = CreateReader(CreateTable(columns));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(
                reader,
                CancellationToken.None));

        Assert.Contains("CLR type", exception.Message, StringComparison.Ordinal);
    }

    public static TheoryData<int, string> RequiredClaimColumns =>
        new()
        {
            { 0, "JobId" },
            { 1, "TenantIdSha256" },
            { 2, "PrincipalIdSha256" },
            { 3, "Status" },
            { 4, "Payload" },
            { 5, "LeaseOwner" },
            { 6, "PreviousFencingToken" },
            { 7, "FencingToken" },
            { 8, "LeaseIssuedAt" },
            { 9, "LeaseExpiresAt" },
            { 10, "CancellationRequested" }
        };

    [Theory]
    [MemberData(nameof(RequiredClaimColumns))]
    public async Task Claim_RejectsNullRequiredValues(int ordinal, string columnName)
    {
        var table = CreateClaimTable();
        table.Rows[0][ordinal] = DBNull.Value;
        using var reader = CreateReader(table);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(
                reader,
                CancellationToken.None));

        Assert.Contains($"{columnName} must not be null", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Claim_RejectsMultipleRowsAndAdditionalResultSets()
    {
        var multipleTable = CreateClaimTable();
        multipleTable.ImportRow(multipleTable.Rows[0]);
        using var multiple = CreateReader(multipleTable);
        var multipleException = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(
                multiple,
                CancellationToken.None));
        Assert.Contains("more than one", multipleException.Message, StringComparison.Ordinal);

        using var additional = CreateReader(CreateClaimTable(), CreateClaimTable());
        var additionalException = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(
                additional,
                CancellationToken.None));
        Assert.Contains("additional result set", additionalException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Claim_RejectsAdditionalResultSetWhenNoLeaseWasClaimed()
    {
        using var reader = CreateReader(CreateTable(ClaimColumns()), CreateClaimTable());
        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(
                reader,
                CancellationToken.None));
        Assert.Contains("additional result set", exception.Message, StringComparison.Ordinal);
    }

    public static TheoryData<Action<DataTable>, string> InvalidClaimSemantics =>
        new()
        {
            { table => table.Rows[0][0] = Guid.Empty, "JobId must not be empty" },
            { table => table.Rows[0][1] = TenantHash.ToUpperInvariant(), "canonical lowercase SHA-256" },
            { table => table.Rows[0][3] = (byte)AgentJobStatus.AwaitingApproval, "lease execution state" },
            { table => table.Rows[0][3] = byte.MaxValue, "lease execution state" },
            { table => table.Rows[0][4] = "   ", "Payload must not be empty" },
            { table => table.Rows[0][5] = "   ", "LeaseOwner must contain" },
            { table => table.Rows[0][5] = new string('w', 201), "LeaseOwner must contain" },
            { table => table.Rows[0][6] = -1L, "exact positive successor" },
            { table => table.Rows[0][7] = 9L, "exact positive successor" },
            { table => table.Rows[0][9] = LeaseIssuedAt, "later than LeaseIssuedAt" },
            { table => table.Rows[0][11] = Guid.Empty, "ParentJobId must not be empty" },
            { table => table.Rows[0][12] = DecisionKeyHash, "both be null or both be present" },
            {
                table =>
                {
                    table.Rows[0][12] = DecisionKeyHash.ToUpperInvariant();
                    table.Rows[0][13] = DecisionRequestHash;
                },
                "canonical lowercase SHA-256"
            }
        };

    [Theory]
    [MemberData(nameof(InvalidClaimSemantics))]
    public async Task Claim_RejectsInvalidSemanticValues(Action<DataTable> mutate, string expectedMessage)
    {
        var table = CreateClaimTable();
        mutate(table);
        using var reader = CreateReader(table);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(
                reader,
                CancellationToken.None));
        Assert.Contains(expectedMessage, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClaimContext_RequiresRequestedIdentityOwnerStatusLeaseOwnerAndLifetime()
    {
        using var reader = CreateReader(CreateClaimTable());
        var response = Assert.IsType<SqlServerAgentJobStore.AgentJobLeaseClaimResponse>(
            await SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(reader, CancellationToken.None));

        SqlServerAgentJobStore.ValidateAgentJobLeaseClaimContext(
            response,
            response.LeaseOwner,
            response.JobId,
            response.Owner,
            LeaseDurationMilliseconds,
            AgentJobStatus.Running);

        AssertClaimContextRejected(response, "different-worker", response.JobId, response.Owner,
            LeaseDurationMilliseconds, "LeaseOwner", AgentJobStatus.Running);
        AssertClaimContextRejected(response, response.LeaseOwner, Guid.NewGuid(), response.Owner,
            LeaseDurationMilliseconds, "JobId", AgentJobStatus.Running);
        AssertClaimContextRejected(response, response.LeaseOwner, response.JobId,
            new AgentResourceOwner(PrincipalHash, TenantHash), LeaseDurationMilliseconds,
            "resource owner", AgentJobStatus.Running);
        AssertClaimContextRejected(response, response.LeaseOwner, response.JobId, response.Owner,
            LeaseDurationMilliseconds, "not valid for this claim boundary", AgentJobStatus.Rejecting);
        AssertClaimContextRejected(response, response.LeaseOwner, response.JobId, response.Owner,
            LeaseDurationMilliseconds + 1, "lease lifetime", AgentJobStatus.Running);
    }

    [Theory]
    [InlineData(false, AgentJobLeaseRenewalStatus.Renewed)]
    [InlineData(true, AgentJobLeaseRenewalStatus.CancellationRequested)]
    public async Task Renewal_AcceptsExactTypedReceiptAndContext(
        bool cancellationRequested,
        AgentJobLeaseRenewalStatus expectedStatus)
    {
        using var reader = CreateReader(CreateRenewalTable(cancellationRequested: cancellationRequested));

        var response = Assert.IsType<SqlServerAgentJobStore.AgentJobLeaseRenewalResponse>(
            await SqlServerAgentJobStore.ReadAgentJobLeaseRenewalResponseAsync(
                reader,
                CancellationToken.None));

        SqlServerAgentJobStore.ValidateAgentJobLeaseRenewalContext(
            response,
            DefaultJobId,
            "worker-a",
            7,
            LeaseDurationMilliseconds);
        Assert.Equal(
            expectedStatus,
            response.CancellationRequested
                ? AgentJobLeaseRenewalStatus.CancellationRequested
                : AgentJobLeaseRenewalStatus.Renewed);
    }

    [Fact]
    public async Task Renewal_AcceptsNoRowAsLost()
    {
        using var reader = CreateReader(CreateTable(RenewalColumns()));
        Assert.Null(await SqlServerAgentJobStore.ReadAgentJobLeaseRenewalResponseAsync(
            reader,
            CancellationToken.None));
    }

    [Fact]
    public async Task Renewal_RejectsInvalidColumnCountNameOrOrder()
    {
        using var missing = CreateReader(CreateTable(RenewalColumns()[..^1]));
        Assert.Contains(
            "exactly 7 columns",
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseRenewalResponseAsync(
                    missing,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);

        var columns = RenewalColumns();
        columns[0] = ("RenewedJobId", typeof(Guid));
        using var wrongName = CreateReader(CreateTable(columns));
        Assert.Contains(
            "named JobId",
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseRenewalResponseAsync(
                    wrongName,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);
    }

    public static TheoryData<int, Type> RenewalWrongTypes =>
        new()
        {
            { 0, typeof(string) },
            { 1, typeof(int) },
            { 2, typeof(Guid) },
            { 3, typeof(int) },
            { 4, typeof(DateTime) },
            { 5, typeof(DateTime) },
            { 6, typeof(byte) }
        };

    [Theory]
    [MemberData(nameof(RenewalWrongTypes))]
    public async Task Renewal_RejectsWrongClrTypes(int ordinal, Type wrongType)
    {
        var columns = RenewalColumns();
        columns[ordinal] = (columns[ordinal].Name, wrongType);
        using var reader = CreateReader(CreateTable(columns));

        Assert.Contains(
            "CLR type",
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseRenewalResponseAsync(
                    reader,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "JobId")]
    [InlineData(1, "Status")]
    [InlineData(2, "LeaseOwner")]
    [InlineData(3, "FencingToken")]
    [InlineData(4, "LeaseRenewedAt")]
    [InlineData(5, "LeaseExpiresAt")]
    [InlineData(6, "CancellationRequested")]
    public async Task Renewal_RejectsNullRequiredValues(int ordinal, string columnName)
    {
        var table = CreateRenewalTable();
        table.Rows[0][ordinal] = DBNull.Value;
        using var reader = CreateReader(table);

        Assert.Contains(
            $"{columnName} must not be null",
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseRenewalResponseAsync(
                    reader,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Renewal_RejectsCardinalityAndAdditionalResults()
    {
        var table = CreateRenewalTable();
        table.ImportRow(table.Rows[0]);
        using var multiple = CreateReader(table);
        Assert.Contains(
            "more than one",
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseRenewalResponseAsync(
                    multiple,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);

        using var additional = CreateReader(CreateRenewalTable(), CreateRenewalTable());
        Assert.Contains(
            "additional result set",
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseRenewalResponseAsync(
                    additional,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);

        using var noRowAdditional = CreateReader(CreateTable(RenewalColumns()), CreateRenewalTable());
        Assert.Contains(
            "additional result set",
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseRenewalResponseAsync(
                    noRowAdditional,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);
    }

    public static TheoryData<Action<DataTable>, string> InvalidRenewalSemantics =>
        new()
        {
            { table => table.Rows[0][0] = Guid.Empty, "JobId must not be empty" },
            { table => table.Rows[0][1] = (byte)AgentJobStatus.AwaitingApproval, "lease execution state" },
            { table => table.Rows[0][1] = byte.MaxValue, "lease execution state" },
            { table => table.Rows[0][2] = "   ", "LeaseOwner must contain" },
            { table => table.Rows[0][2] = new string('w', 201), "LeaseOwner must contain" },
            { table => table.Rows[0][3] = 0L, "FencingToken must be positive" },
            { table => table.Rows[0][5] = LeaseIssuedAt, "later than LeaseRenewedAt" }
        };

    [Theory]
    [MemberData(nameof(InvalidRenewalSemantics))]
    public async Task Renewal_RejectsInvalidSemanticValues(Action<DataTable> mutate, string expectedMessage)
    {
        var table = CreateRenewalTable();
        mutate(table);
        using var reader = CreateReader(table);

        Assert.Contains(
            expectedMessage,
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseRenewalResponseAsync(
                    reader,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RenewalContext_RequiresRequestedIdentityOwnerTokenAndLifetime()
    {
        using var reader = CreateReader(CreateRenewalTable());
        var response = Assert.IsType<SqlServerAgentJobStore.AgentJobLeaseRenewalResponse>(
            await SqlServerAgentJobStore.ReadAgentJobLeaseRenewalResponseAsync(
                reader,
                CancellationToken.None));

        AssertRenewalContextRejected(response, Guid.NewGuid(), "worker-a", 7,
            LeaseDurationMilliseconds, "JobId");
        AssertRenewalContextRejected(response, DefaultJobId, "other-worker", 7,
            LeaseDurationMilliseconds, "LeaseOwner");
        AssertRenewalContextRejected(response, DefaultJobId, "worker-a", 8,
            LeaseDurationMilliseconds, "FencingToken");
        AssertRenewalContextRejected(response, DefaultJobId, "worker-a", 7,
            LeaseDurationMilliseconds + 1, "lease lifetime");
    }

    [Fact]
    public async Task Save_AcceptsExactTypedReceiptAndNoRowAsLeaseLoss()
    {
        using var savedReader = CreateReader(CreateSaveTable());
        var response = Assert.IsType<SqlServerAgentJobStore.AgentJobLeaseSaveResponse>(
            await SqlServerAgentJobStore.ReadAgentJobLeaseSaveResponseAsync(
                savedReader,
                CancellationToken.None));
        Assert.Equal(DefaultJobId, response.JobId);
        Assert.Equal(AgentJobStatus.Running, response.Status);
        Assert.Equal("worker-a", response.LeaseOwner);
        Assert.Equal(7, response.FencingToken);
        Assert.False(response.CancellationRequested);
        Assert.True(response.Saved);

        using var lostReader = CreateReader(CreateTable(SaveColumns()));
        Assert.Null(await SqlServerAgentJobStore.ReadAgentJobLeaseSaveResponseAsync(
            lostReader,
            CancellationToken.None));
    }

    [Fact]
    public async Task Save_RejectsInvalidColumnCountNameOrOrder()
    {
        using var missing = CreateReader(CreateTable(SaveColumns()[..^1]));
        Assert.Contains(
            "exactly 6 columns",
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseSaveResponseAsync(
                    missing,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);

        var columns = SaveColumns();
        columns[0] = ("SavedJobId", typeof(Guid));
        using var wrongName = CreateReader(CreateTable(columns));
        Assert.Contains(
            "named JobId",
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseSaveResponseAsync(
                    wrongName,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);
    }

    public static TheoryData<int, Type> SaveWrongTypes =>
        new()
        {
            { 0, typeof(string) },
            { 1, typeof(int) },
            { 2, typeof(Guid) },
            { 3, typeof(int) },
            { 4, typeof(byte) },
            { 5, typeof(byte) }
        };

    [Theory]
    [MemberData(nameof(SaveWrongTypes))]
    public async Task Save_RejectsWrongClrTypes(int ordinal, Type wrongType)
    {
        var columns = SaveColumns();
        columns[ordinal] = (columns[ordinal].Name, wrongType);
        using var reader = CreateReader(CreateTable(columns));

        Assert.Contains(
            "CLR type",
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseSaveResponseAsync(
                    reader,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "JobId")]
    [InlineData(1, "Status")]
    [InlineData(3, "FencingToken")]
    [InlineData(4, "CancellationRequested")]
    [InlineData(5, "Saved")]
    public async Task Save_RejectsNullRequiredValues(int ordinal, string columnName)
    {
        var table = CreateSaveTable();
        table.Rows[0][ordinal] = DBNull.Value;
        using var reader = CreateReader(table);

        Assert.Contains(
            $"{columnName} must not be null",
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseSaveResponseAsync(
                    reader,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Save_RejectsCardinalityAndAdditionalResults()
    {
        var table = CreateSaveTable();
        table.ImportRow(table.Rows[0]);
        using var multiple = CreateReader(table);
        Assert.Contains(
            "more than one",
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseSaveResponseAsync(
                    multiple,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);

        using var additional = CreateReader(CreateSaveTable(), CreateSaveTable());
        Assert.Contains(
            "additional result set",
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseSaveResponseAsync(
                    additional,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);

        using var noRowAdditional = CreateReader(CreateTable(SaveColumns()), CreateSaveTable());
        Assert.Contains(
            "additional result set",
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseSaveResponseAsync(
                    noRowAdditional,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);
    }

    public static TheoryData<Action<DataTable>, string> InvalidSaveSemantics =>
        new()
        {
            { table => table.Rows[0][0] = Guid.Empty, "JobId must not be empty" },
            { table => table.Rows[0][1] = byte.MaxValue, "supported protocol range" },
            { table => table.Rows[0][2] = "   ", "LeaseOwner must be null or contain" },
            { table => table.Rows[0][2] = new string('w', 201), "LeaseOwner must be null or contain" },
            { table => table.Rows[0][3] = 0L, "FencingToken must be positive" },
            { table => table.Rows[0][5] = false, "Saved must be true" }
        };

    [Theory]
    [MemberData(nameof(InvalidSaveSemantics))]
    public async Task Save_RejectsInvalidSemanticValues(Action<DataTable> mutate, string expectedMessage)
    {
        var table = CreateSaveTable();
        mutate(table);
        using var reader = CreateReader(table);

        Assert.Contains(
            expectedMessage,
            (await Assert.ThrowsAsync<InvalidDataException>(
                () => SqlServerAgentJobStore.ReadAgentJobLeaseSaveResponseAsync(
                    reader,
                    CancellationToken.None))).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaveContext_RequiresSnapshotIdentityStatusTokenLeaseDispositionAndCancellationMonotonicity()
    {
        var snapshot = CreateSnapshot();
        using var retainedReader = CreateReader(CreateSaveTable());
        var retained = Assert.IsType<SqlServerAgentJobStore.AgentJobLeaseSaveResponse>(
            await SqlServerAgentJobStore.ReadAgentJobLeaseSaveResponseAsync(
                retainedReader,
                CancellationToken.None));
        SqlServerAgentJobStore.ValidateAgentJobLeaseSaveContext(retained, snapshot, "worker-a", 7, false);

        using var releasedReader = CreateReader(CreateSaveTable(leaseOwner: null));
        var released = Assert.IsType<SqlServerAgentJobStore.AgentJobLeaseSaveResponse>(
            await SqlServerAgentJobStore.ReadAgentJobLeaseSaveResponseAsync(
                releasedReader,
                CancellationToken.None));
        SqlServerAgentJobStore.ValidateAgentJobLeaseSaveContext(released, snapshot, "worker-a", 7, true);

        AssertSaveContextRejected(retained, CreateSnapshot(jobId: Guid.NewGuid()), "worker-a", 7, false, "JobId");
        AssertSaveContextRejected(retained, CreateSnapshot(status: AgentJobStatus.Failed), "worker-a", 7, false, "Status");
        AssertSaveContextRejected(retained, snapshot, "worker-a", 8, false, "FencingToken");
        AssertSaveContextRejected(retained, snapshot, "other-worker", 7, false, "LeaseOwner");
        AssertSaveContextRejected(retained, snapshot, "worker-a", 7, true, "must be null");
        AssertSaveContextRejected(released, snapshot, "worker-a", 7, false, "LeaseOwner");

        var cancellationSnapshot = CreateSnapshot(cancellationRequested: true);
        using var cancellationLostReader = CreateReader(CreateSaveTable(cancellationRequested: false));
        var cancellationLost = Assert.IsType<SqlServerAgentJobStore.AgentJobLeaseSaveResponse>(
            await SqlServerAgentJobStore.ReadAgentJobLeaseSaveResponseAsync(
                cancellationLostReader,
                CancellationToken.None));
        AssertSaveContextRejected(
            cancellationLost,
            cancellationSnapshot,
            "worker-a",
            7,
            false,
            "CancellationRequested was lost");
    }

    [Fact]
    public void StoreSource_UsesExplicitAliasesAndStrictTransactionalLeaseProtocols()
    {
        var source = ReadStoreSource();
        var claimMethods = new[]
        {
            ExtractMethod(source, "    public async Task<AgentJobLease?> TryClaimNextAsync("),
            ExtractMethod(source, "    private async Task<AgentJobLease?> TryBeginDecisionOnceAsync("),
            ExtractMethod(source, "    private async Task<AgentJobLease?> TryClaimDecisionCoreAsync(")
        };
        var aliases = new[]
        {
            "inserted.JobId AS JobId",
            "inserted.TenantIdSha256 AS TenantIdSha256",
            "inserted.PrincipalIdSha256 AS PrincipalIdSha256",
            "inserted.Status AS Status",
            "inserted.Payload AS Payload",
            "inserted.LeaseOwner AS LeaseOwner",
            "deleted.FencingToken AS PreviousFencingToken",
            "inserted.FencingToken AS FencingToken",
            "CAST(@Now AS datetimeoffset(7)) AS LeaseIssuedAt",
            "inserted.LeaseExpiresAt AS LeaseExpiresAt",
            "inserted.CancellationRequested AS CancellationRequested",
            "inserted.ParentJobId AS ParentJobId",
            "inserted.DecisionIdempotencyKeyHash AS DecisionIdempotencyKeyHash",
            "inserted.DecisionIdempotencyRequestHash AS DecisionIdempotencyRequestHash"
        };

        foreach (var method in claimMethods)
        {
            Assert.Contains("BeginTransactionAsync", method, StringComparison.Ordinal);
            Assert.Contains("command.Transaction = transaction", method, StringComparison.Ordinal);
            Assert.Contains("ExecutePayloadReaderAsync(command, cancellationToken)", method, StringComparison.Ordinal);
            Assert.DoesNotContain("command.ExecuteReaderAsync", method, StringComparison.Ordinal);
            Assert.Contains("ReadAgentJobLeaseClaimResponseAsync", method, StringComparison.Ordinal);
            Assert.Contains("ValidateAgentJobLeaseClaimContext", method, StringComparison.Ordinal);
            Assert.Contains("MaterializeClaimedLeaseAsync", method, StringComparison.Ordinal);
            Assert.Contains("FencingToken < @MaximumFencingToken", method, StringComparison.Ordinal);
            Assert.Contains("FencingToken = @MaximumFencingToken", method, StringComparison.Ordinal);
            Assert.Contains("THROW 51282", method, StringComparison.Ordinal);
            Assert.Contains("new SqlParameter(\"@MaximumFencingToken\", SqlDbType.BigInt) { Value = long.MaxValue }", method, StringComparison.Ordinal);
            Assert.Contains("catch (SqlException exception) when (exception.Number == FencingTokenExhaustedErrorNumber)", method, StringComparison.Ordinal);
            Assert.Contains("throw new AgentJobFencingTokenExhaustedException()", method, StringComparison.Ordinal);
            Assert.Contains("TryRollbackAsync(transaction)", method, StringComparison.Ordinal);
            Assert.DoesNotContain("CommandBehavior.SingleResult", method, StringComparison.Ordinal);
            Assert.True(
                method.IndexOf("ReadAgentJobLeaseClaimResponseAsync", StringComparison.Ordinal) <
                method.IndexOf("ValidateAgentJobLeaseClaimContext", StringComparison.Ordinal));
            Assert.True(
                method.IndexOf("ValidateAgentJobLeaseClaimContext", StringComparison.Ordinal) <
                method.IndexOf("MaterializeClaimedLeaseAsync", StringComparison.Ordinal));
            Assert.True(
                method.IndexOf("MaterializeClaimedLeaseAsync", StringComparison.Ordinal) <
                method.IndexOf("CommitAsync", StringComparison.Ordinal));
            foreach (var alias in aliases) Assert.Contains(alias, method, StringComparison.Ordinal);
        }

        var payloadExecution = ExtractMethod(source, "    internal static Task<DbDataReader> ExecutePayloadReaderAsync(");
        Assert.Contains("command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)", payloadExecution, StringComparison.Ordinal);
        Assert.DoesNotContain("CommandBehavior.Default", payloadExecution, StringComparison.Ordinal);
        Assert.DoesNotContain("CommandBehavior.SingleResult", payloadExecution, StringComparison.Ordinal);

        var renewal = ExtractMethod(
            source,
            "    public async Task<AgentJobLeaseRenewalStatus> RenewLeaseAsync(");
        foreach (var alias in new[]
                 {
                     "inserted.JobId AS JobId",
                     "inserted.Status AS Status",
                     "inserted.LeaseOwner AS LeaseOwner",
                     "inserted.FencingToken AS FencingToken",
                     "CAST(@Now AS datetimeoffset(7)) AS LeaseRenewedAt",
                     "inserted.LeaseExpiresAt AS LeaseExpiresAt",
                     "inserted.CancellationRequested AS CancellationRequested"
                 })
            Assert.Contains(alias, renewal, StringComparison.Ordinal);
        Assert.Contains("BeginTransactionAsync", renewal, StringComparison.Ordinal);
        Assert.Contains("command.Transaction = transaction", renewal, StringComparison.Ordinal);
        Assert.Contains("ReadAgentJobLeaseRenewalResponseAsync", renewal, StringComparison.Ordinal);
        Assert.Contains("ValidateAgentJobLeaseRenewalContext", renewal, StringComparison.Ordinal);
        Assert.DoesNotContain("ExecuteScalarAsync", renewal, StringComparison.Ordinal);
        Assert.True(
            renewal.IndexOf("ReadAgentJobLeaseRenewalResponseAsync", StringComparison.Ordinal) <
            renewal.IndexOf("ValidateAgentJobLeaseRenewalContext", StringComparison.Ordinal));
        Assert.True(
            renewal.IndexOf("ValidateAgentJobLeaseRenewalContext", StringComparison.Ordinal) <
            renewal.IndexOf("CommitAsync", StringComparison.Ordinal));

        var save = ExtractMethod(source, "    private async Task<bool> SaveLeasedOnceAsync(");
        foreach (var alias in new[]
                 {
                     "inserted.JobId AS JobId",
                     "inserted.Status AS Status",
                     "inserted.LeaseOwner AS LeaseOwner",
                     "inserted.FencingToken AS FencingToken",
                     "inserted.CancellationRequested AS CancellationRequested",
                     "CAST(1 AS bit) AS Saved"
                 })
            Assert.Contains(alias, save, StringComparison.Ordinal);
        Assert.Contains("CommandBehavior.Default", save, StringComparison.Ordinal);
        Assert.Contains("ReadAgentJobLeaseSaveResponseAsync", save, StringComparison.Ordinal);
        Assert.Contains("ValidateAgentJobLeaseSaveContext", save, StringComparison.Ordinal);
        Assert.DoesNotContain("ExecuteScalarAsync", save, StringComparison.Ordinal);
        Assert.True(
            save.IndexOf("ReadAgentJobLeaseSaveResponseAsync", StringComparison.Ordinal) <
            save.IndexOf("ValidateAgentJobLeaseSaveContext", StringComparison.Ordinal));
        Assert.True(
            save.IndexOf("ValidateAgentJobLeaseSaveContext", StringComparison.Ordinal) <
            save.IndexOf("InsertNewEventsAsync", StringComparison.Ordinal));
        Assert.True(
            save.IndexOf("InsertNewEventsAsync", StringComparison.Ordinal) <
            save.IndexOf("CommitAsync", StringComparison.Ordinal));
    }

    private static void AssertClaimContextRejected(
        SqlServerAgentJobStore.AgentJobLeaseClaimResponse response,
        string leaseOwner,
        Guid? jobId,
        AgentResourceOwner? owner,
        int leaseDurationMilliseconds,
        string expectedMessage,
        params AgentJobStatus[] statuses)
    {
        var exception = Assert.Throws<InvalidDataException>(
            () => SqlServerAgentJobStore.ValidateAgentJobLeaseClaimContext(
                response,
                leaseOwner,
                jobId,
                owner,
                leaseDurationMilliseconds,
                statuses));
        Assert.Contains(expectedMessage, exception.Message, StringComparison.Ordinal);
    }

    private static void AssertRenewalContextRejected(
        SqlServerAgentJobStore.AgentJobLeaseRenewalResponse response,
        Guid jobId,
        string leaseOwner,
        long fencingToken,
        int leaseDurationMilliseconds,
        string expectedMessage)
    {
        var exception = Assert.Throws<InvalidDataException>(
            () => SqlServerAgentJobStore.ValidateAgentJobLeaseRenewalContext(
                response,
                jobId,
                leaseOwner,
                fencingToken,
                leaseDurationMilliseconds));
        Assert.Contains(expectedMessage, exception.Message, StringComparison.Ordinal);
    }

    private static void AssertSaveContextRejected(
        SqlServerAgentJobStore.AgentJobLeaseSaveResponse response,
        AgentJobSnapshot snapshot,
        string leaseOwner,
        long fencingToken,
        bool releaseLease,
        string expectedMessage)
    {
        var exception = Assert.Throws<InvalidDataException>(
            () => SqlServerAgentJobStore.ValidateAgentJobLeaseSaveContext(
                response,
                snapshot,
                leaseOwner,
                fencingToken,
                releaseLease));
        Assert.Contains(expectedMessage, exception.Message, StringComparison.Ordinal);
    }

    private static string ReadStoreSource()
    {
        var schemaPath = SqlServerAgentJobStoreDatabase.FindSchemaScript();
        var repositoryRoot = Directory.GetParent(Path.GetDirectoryName(schemaPath)!)!.FullName;
        return File.ReadAllText(Path.Combine(
            repositoryRoot,
            "src",
            "CodingAgent.Api",
            "Jobs",
            "SqlServerAgentJobStore.cs"));
    }

    private static DataTableReader CreateReader(params DataTable[] tables) => new(tables);

    private static DataTable CreateClaimTable(
        Guid? jobId = null,
        AgentJobStatus status = AgentJobStatus.Running,
        string leaseOwner = "worker-a",
        long previousFencingToken = 6,
        long fencingToken = 7,
        DateTimeOffset? leaseIssuedAt = null,
        DateTimeOffset? leaseExpiresAt = null,
        bool cancellationRequested = false,
        Guid? parentJobId = null,
        string? decisionKeyHash = null,
        string? decisionRequestHash = null)
    {
        var issuedAt = leaseIssuedAt ?? LeaseIssuedAt;
        return CreateTable(
            ClaimColumns(),
            [
                jobId ?? DefaultJobId,
                TenantHash,
                PrincipalHash,
                (byte)status,
                parentJobId is null ? "{\"attempt\":1}" : "{\"attempt\":2}",
                leaseOwner,
                previousFencingToken,
                fencingToken,
                issuedAt,
                leaseExpiresAt ?? issuedAt.AddMilliseconds(LeaseDurationMilliseconds),
                cancellationRequested,
                parentJobId,
                decisionKeyHash,
                decisionRequestHash
            ]);
    }

    private static (string Name, Type Type)[] ClaimColumns() =>
    [
        ("JobId", typeof(Guid)),
        ("TenantIdSha256", typeof(string)),
        ("PrincipalIdSha256", typeof(string)),
        ("Status", typeof(byte)),
        ("Payload", typeof(string)),
        ("LeaseOwner", typeof(string)),
        ("PreviousFencingToken", typeof(long)),
        ("FencingToken", typeof(long)),
        ("LeaseIssuedAt", typeof(DateTimeOffset)),
        ("LeaseExpiresAt", typeof(DateTimeOffset)),
        ("CancellationRequested", typeof(bool)),
        ("ParentJobId", typeof(Guid)),
        ("DecisionIdempotencyKeyHash", typeof(string)),
        ("DecisionIdempotencyRequestHash", typeof(string))
    ];

    private static DataTable CreateRenewalTable(
        Guid? jobId = null,
        AgentJobStatus status = AgentJobStatus.Running,
        string leaseOwner = "worker-a",
        long fencingToken = 7,
        DateTimeOffset? leaseRenewedAt = null,
        DateTimeOffset? leaseExpiresAt = null,
        bool cancellationRequested = false)
    {
        var renewedAt = leaseRenewedAt ?? LeaseIssuedAt;
        return CreateTable(
            RenewalColumns(),
            [
                jobId ?? DefaultJobId,
                (byte)status,
                leaseOwner,
                fencingToken,
                renewedAt,
                leaseExpiresAt ?? renewedAt.AddMilliseconds(LeaseDurationMilliseconds),
                cancellationRequested
            ]);
    }

    private static (string Name, Type Type)[] RenewalColumns() =>
    [
        ("JobId", typeof(Guid)),
        ("Status", typeof(byte)),
        ("LeaseOwner", typeof(string)),
        ("FencingToken", typeof(long)),
        ("LeaseRenewedAt", typeof(DateTimeOffset)),
        ("LeaseExpiresAt", typeof(DateTimeOffset)),
        ("CancellationRequested", typeof(bool))
    ];

    private static DataTable CreateSaveTable(
        Guid? jobId = null,
        AgentJobStatus status = AgentJobStatus.Running,
        string? leaseOwner = "worker-a",
        long fencingToken = 7,
        bool cancellationRequested = false,
        bool saved = true) =>
        CreateTable(
            SaveColumns(),
            [
                jobId ?? DefaultJobId,
                (byte)status,
                leaseOwner,
                fencingToken,
                cancellationRequested,
                saved
            ]);

    private static (string Name, Type Type)[] SaveColumns() =>
    [
        ("JobId", typeof(Guid)),
        ("Status", typeof(byte)),
        ("LeaseOwner", typeof(string)),
        ("FencingToken", typeof(long)),
        ("CancellationRequested", typeof(bool)),
        ("Saved", typeof(bool))
    ];

    private static AgentJobSnapshot CreateSnapshot(
        Guid? jobId = null,
        AgentJobStatus status = AgentJobStatus.Running,
        bool cancellationRequested = false) =>
        new(new AgentRunJob
        {
            JobId = jobId ?? DefaultJobId,
            Status = status,
            CancellationRequested = cancellationRequested
        }, []);

    private static DataTable CreateTable(
        IReadOnlyList<(string Name, Type Type)> columns,
        params object?[][] rows)
    {
        var table = new DataTable();
        foreach (var column in columns) table.Columns.Add(column.Name, column.Type);
        foreach (var values in rows)
            table.Rows.Add(values.Select(value => value ?? DBNull.Value).ToArray());
        return table;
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
}

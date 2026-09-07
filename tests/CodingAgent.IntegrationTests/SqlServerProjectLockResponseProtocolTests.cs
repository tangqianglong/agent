using System.Data;
using CodingAgent.Api.Coordination;
using CodingAgent.Application.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerProjectLockResponseProtocolTests
{
    private const string Resource = "coding-agent:source:v2:" +
                                    "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Acquire_AcceptsOnlyDocumentedSuccessReceipts(int result)
    {
        using var reader = CreateReader(CreateReceipt(result, "Exclusive"));

        await SqlServerProjectLockResponseProtocol.ReadAcquireAsync(
            reader,
            Resource,
            CancellationToken.None);
    }

    [Theory]
    [InlineData(-1, typeof(TimeoutException))]
    [InlineData(-2, typeof(OperationCanceledException))]
    [InlineData(-3, typeof(InvalidOperationException))]
    [InlineData(-999, typeof(InvalidOperationException))]
    public async Task Acquire_MapsDocumentedFailureCodes(int result, Type expectedExceptionType)
    {
        using var reader = CreateReader(CreateReceipt(result, "NoLock"));

        var exception = await Record.ExceptionAsync(() =>
            SqlServerProjectLockResponseProtocol.ReadAcquireAsync(
                reader,
                Resource,
                CancellationToken.None));

        Assert.IsType(expectedExceptionType, exception);
        Assert.Contains(Resource, exception!.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(17)]
    [InlineData(-4)]
    [InlineData(int.MaxValue)]
    public async Task Acquire_RejectsUndocumentedResultCodes(int result)
    {
        using var reader = CreateReader(CreateReceipt(result, "Exclusive"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlServerProjectLockResponseProtocol.ReadAcquireAsync(
                reader,
                Resource,
                CancellationToken.None));

        Assert.Contains($"unsupported LockResult {result}", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("exclusive")]
    [InlineData("Exclusive ")]
    [InlineData("Shared")]
    [InlineData("NoLock")]
    public async Task Acquire_RequiresCanonicalExclusiveMode(string mode)
    {
        using var reader = CreateReader(CreateReceipt(0, mode));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlServerProjectLockResponseProtocol.ReadAcquireAsync(
                reader,
                Resource,
                CancellationToken.None));

        Assert.Contains("canonical 'Exclusive'", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing-column")]
    [InlineData("extra-column")]
    [InlineData("first-name")]
    [InlineData("second-name")]
    [InlineData("reversed-order")]
    [InlineData("result-type")]
    [InlineData("mode-type")]
    [InlineData("null-result")]
    [InlineData("null-mode")]
    [InlineData("no-row")]
    [InlineData("multiple-rows")]
    [InlineData("trailing-result-set")]
    public async Task Acquire_RejectsMalformedReceipt(string mutation)
    {
        using var reader = CreateReader(CreateMalformedReceipt(mutation, "Exclusive"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlServerProjectLockResponseProtocol.ReadAcquireAsync(
                reader,
                Resource,
                CancellationToken.None));

        Assert.Contains("acquisition returned an invalid response", exception.Message, StringComparison.Ordinal);
        Assert.Contains(Resource, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OwnershipProbe_AcceptsCanonicalExclusiveMode()
    {
        using var reader = CreateReader(CreateProbe("Exclusive"));

        await SqlServerProjectLockResponseProtocol.ReadOwnershipProbeAsync(
            reader,
            Resource,
            CancellationToken.None);
    }

    [Theory]
    [InlineData("exclusive")]
    [InlineData("Exclusive ")]
    [InlineData("Shared")]
    [InlineData("NoLock")]
    public async Task OwnershipProbe_RejectsModeDriftAsLeaseLoss(string mode)
    {
        using var reader = CreateReader(CreateProbe(mode));

        var exception = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() =>
            SqlServerProjectLockResponseProtocol.ReadOwnershipProbeAsync(
                reader,
                Resource,
                CancellationToken.None));

        Assert.Contains("canonical 'Exclusive'", exception.Message, StringComparison.Ordinal);
        Assert.Contains(Resource, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("extra-column")]
    [InlineData("wrong-name")]
    [InlineData("wrong-type")]
    [InlineData("null-mode")]
    [InlineData("no-row")]
    [InlineData("multiple-rows")]
    [InlineData("trailing-result-set")]
    public async Task OwnershipProbe_RejectsMalformedReceiptAsLeaseLoss(string mutation)
    {
        using var reader = CreateReader(CreateMalformedProbe(mutation));

        var exception = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() =>
            SqlServerProjectLockResponseProtocol.ReadOwnershipProbeAsync(
                reader,
                Resource,
                CancellationToken.None));

        Assert.Contains("ownership probe returned an invalid response", exception.Message, StringComparison.Ordinal);
        Assert.Contains(Resource, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Release_AcceptsOnlyDocumentedSuccessAndCanonicalNoLock()
    {
        using var reader = CreateReader(CreateReceipt(0, "NoLock"));

        await SqlServerProjectLockResponseProtocol.ReadReleaseAsync(
            reader,
            Resource,
            CancellationToken.None);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(-1)]
    [InlineData(-2)]
    [InlineData(-3)]
    [InlineData(-999)]
    public async Task Release_RejectsEveryNonZeroResult(int result)
    {
        using var reader = CreateReader(CreateReceipt(result, "NoLock"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlServerProjectLockResponseProtocol.ReadReleaseAsync(
                reader,
                Resource,
                CancellationToken.None));

        Assert.Contains(Resource, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("nolock")]
    [InlineData("NoLock ")]
    [InlineData("Exclusive")]
    [InlineData("Shared")]
    public async Task Release_RequiresCanonicalNoLockMode(string mode)
    {
        using var reader = CreateReader(CreateReceipt(0, mode));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlServerProjectLockResponseProtocol.ReadReleaseAsync(
                reader,
                Resource,
                CancellationToken.None));

        Assert.Contains("canonical 'NoLock'", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing-column")]
    [InlineData("extra-column")]
    [InlineData("first-name")]
    [InlineData("second-name")]
    [InlineData("reversed-order")]
    [InlineData("result-type")]
    [InlineData("mode-type")]
    [InlineData("null-result")]
    [InlineData("null-mode")]
    [InlineData("no-row")]
    [InlineData("multiple-rows")]
    [InlineData("trailing-result-set")]
    public async Task Release_RejectsMalformedReceipt(string mutation)
    {
        using var reader = CreateReader(CreateMalformedReceipt(mutation, "NoLock"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlServerProjectLockResponseProtocol.ReadReleaseAsync(
                reader,
                Resource,
                CancellationToken.None));

        Assert.Contains("release returned an invalid response", exception.Message, StringComparison.Ordinal);
        Assert.Contains(Resource, exception.Message, StringComparison.Ordinal);
    }

    private static DataTable[] CreateMalformedReceipt(string mutation, string mode)
    {
        var table = mutation switch
        {
            "missing-column" => CreateTable(
                [("LockResult", typeof(int))],
                [[0]]),
            "extra-column" => CreateTable(
                [("LockResult", typeof(int)), ("LockMode", typeof(string)), ("Unexpected", typeof(int))],
                [[0, mode, 1]]),
            "first-name" => CreateTable(
                [("lockResult", typeof(int)), ("LockMode", typeof(string))],
                [[0, mode]]),
            "second-name" => CreateTable(
                [("LockResult", typeof(int)), ("lockMode", typeof(string))],
                [[0, mode]]),
            "reversed-order" => CreateTable(
                [("LockMode", typeof(string)), ("LockResult", typeof(int))],
                [[mode, 0]]),
            "result-type" => CreateTable(
                [("LockResult", typeof(long)), ("LockMode", typeof(string))],
                [[0L, mode]]),
            "mode-type" => CreateTable(
                [("LockResult", typeof(int)), ("LockMode", typeof(char[]))],
                [[0, mode.ToCharArray()]]),
            "null-result" => CreateTable(
                [("LockResult", typeof(int)), ("LockMode", typeof(string))],
                [[DBNull.Value, mode]]),
            "null-mode" => CreateTable(
                [("LockResult", typeof(int)), ("LockMode", typeof(string))],
                [[0, DBNull.Value]]),
            "no-row" => CreateTable(
                [("LockResult", typeof(int)), ("LockMode", typeof(string))],
                []),
            "multiple-rows" => CreateTable(
                [("LockResult", typeof(int)), ("LockMode", typeof(string))],
                [[0, mode], [0, mode]]),
            "trailing-result-set" => CreateReceipt(0, mode),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation), mutation, null)
        };

        return mutation == "trailing-result-set"
            ? [table, CreateProbe(mode)]
            : [table];
    }

    private static DataTable[] CreateMalformedProbe(string mutation)
    {
        var table = mutation switch
        {
            "extra-column" => CreateTable(
                [("LockMode", typeof(string)), ("Unexpected", typeof(int))],
                [["Exclusive", 1]]),
            "wrong-name" => CreateTable(
                [("lockMode", typeof(string))],
                [["Exclusive"]]),
            "wrong-type" => CreateTable(
                [("LockMode", typeof(int))],
                [[1]]),
            "null-mode" => CreateTable(
                [("LockMode", typeof(string))],
                [[DBNull.Value]]),
            "no-row" => CreateTable(
                [("LockMode", typeof(string))],
                []),
            "multiple-rows" => CreateTable(
                [("LockMode", typeof(string))],
                [["Exclusive"], ["Exclusive"]]),
            "trailing-result-set" => CreateProbe("Exclusive"),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation), mutation, null)
        };

        return mutation == "trailing-result-set"
            ? [table, CreateProbe("Exclusive")]
            : [table];
    }

    private static DataTable CreateReceipt(int result, string mode) => CreateTable(
        [("LockResult", typeof(int)), ("LockMode", typeof(string))],
        [[result, mode]]);

    private static DataTable CreateProbe(string mode) => CreateTable(
        [("LockMode", typeof(string))],
        [[mode]]);

    private static DataTable CreateTable(
        IReadOnlyList<(string Name, Type Type)> columns,
        IReadOnlyList<object?[]> rows)
    {
        var table = new DataTable();
        foreach (var column in columns)
            table.Columns.Add(column.Name, column.Type);
        foreach (var values in rows)
            table.Rows.Add(values);
        return table;
    }

    private static DataTableReader CreateReader(params DataTable[] tables) => new(tables);
}


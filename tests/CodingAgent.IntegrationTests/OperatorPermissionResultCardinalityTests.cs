using System.Collections;
using System.Data.Common;
using System.Reflection;
using System.Text.Json;
using CodingAgent.Api.CommandApprovals;
using Microsoft.Data.SqlClient;
using Validator = CodingAgent.Api.CommandApprovals.SqlServerCommandApprovalOperatorPermissionValidator;

namespace CodingAgent.IntegrationTests;

public sealed class OperatorPermissionResultCardinalityTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExistingExactPermissionManifestsRemainValid(bool server)
    {
        Assert.Empty(Validator.ValidatePermissionRuleResults(MatchingRules(server), server));
    }

    [Fact]
    public void ExistingMissingRoleManifestStillFailsClosed()
    {
        Assert.NotEmpty(Validator.ValidateEffectiveRoleTokens("database", [], ["public", "coding_agent_command_approval_operator"]));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 0)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    public async Task RoleReaderRetainsCompleteInBudgetRowsAndChecksEndOfSet(int maximum, int rows)
    {
        using var reader = Roles(rows, maximum);
        var actual = await ReadRoles(reader, maximum);
        Assert.Equal(rows, actual.Count); Assert.Equal(rows + 1, reader.ReadCalls);
        Assert.Equal(rows, reader.MaterializedRows.Count); Assert.Equal(0, reader.DisposeCalls);
        for (var i = 0; i < rows; i++) Assert.Equal(new Validator.EffectiveRoleToken(i, "role-" + i, "GRANT OR DENY"), actual[i]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RoleOverproductionRejectsBeforeProjectingFirstExcessRow(int maximum)
    {
        using var reader = Roles(long.MaxValue, maximum);
        var exception = await Assert.ThrowsAsync<CommandApprovalOperatorPermissionValidationException>(() => ReadRoles(reader, maximum));
        Assert.Equal(CommandApprovalOperatorPermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains($"more than {maximum} rows", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("poison-provider-value", exception.ToString(), StringComparison.Ordinal);
        Assert.Equal(maximum + 1, reader.ReadCalls); Assert.Equal(maximum, reader.MaterializedRows.Count);
        Assert.Equal(0, reader.DisposeCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PermissionReaderRetainsExactEngineSpecificManifest(bool server)
    {
        var expected = MatchingRules(server);
        using var reader = Permissions(expected, expected.Count, expected.Count);
        var actual = await ReadPermissions(reader, server);
        Assert.Equal(expected, actual); Assert.Empty(Validator.ValidatePermissionRuleResults(actual, server));
        Assert.Equal(expected.Count + 1, reader.ReadCalls); Assert.Equal(expected.Count, reader.MaterializedRows.Count);
        Assert.Equal(0, reader.DisposeCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PermissionOverproductionRejectsWithoutProjectingExcessOrReadingAgain(bool server)
    {
        var manifest = MatchingRules(server);
        using var reader = Permissions(manifest, long.MaxValue, manifest.Count);
        var exception = await Assert.ThrowsAsync<CommandApprovalOperatorPermissionValidationException>(() => ReadPermissions(reader, server));
        Assert.Equal(CommandApprovalOperatorPermissionValidationFailureKind.Contract, exception.FailureKind);
        Assert.Contains($"more than {manifest.Count} rows", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("poison-provider-value", exception.ToString(), StringComparison.Ordinal);
        Assert.Equal(manifest.Count + 1, reader.ReadCalls); Assert.Equal(manifest.Count, reader.MaterializedRows.Count);
        Assert.Equal(0, reader.DisposeCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShortPermissionResultIsNotAcceptedByExistingManifestValidator(bool server)
    {
        var manifest = MatchingRules(server);
        using var reader = Permissions(manifest, manifest.Count - 1, manifest.Count);
        var actual = await ReadPermissions(reader, server);
        Assert.Equal(manifest.Count - 1, actual.Count);
        Assert.NotEmpty(Validator.ValidatePermissionRuleResults(actual, server));
    }

    [Fact]
    public async Task ShortRoleResultIsNotAcceptedByExistingRoleValidator()
    {
        using var reader = new ScriptedReader(_ => [0, "public", "GRANT OR DENY"], 1, 2);
        var actual = await ReadRoles(reader, 2);
        Assert.NotEmpty(Validator.ValidateEffectiveRoleTokens("database", actual, ["public", "coding_agent_command_approval_operator"]));
    }

    [Fact]
    public async Task TamperedPermissionTupleStillFailsExistingOrdinalValidation()
    {
        var manifest = MatchingRules(true); manifest[0] = manifest[0] with { RuleId = "forged-rule" };
        using var reader = Permissions(manifest, manifest.Count, manifest.Count);
        var actual = await ReadPermissions(reader, true);
        Assert.NotEmpty(Validator.ValidatePermissionRuleResults(actual, true));
    }

    [Fact]
    public async Task NullableRoleValuesStillReachExistingFailClosedValidation()
    {
        using var reader = new ScriptedReader(_ => [null, null, null], 1, 2);
        var actual = await ReadRoles(reader, 2);
        Assert.Equal(new Validator.EffectiveRoleToken(null, null, null), Assert.Single(actual));
        Assert.NotEmpty(Validator.ValidateEffectiveRoleTokens("database", actual, ["public"]));
    }

    [Fact]
    public async Task NullEffectivePermissionStillFailsClosed()
    {
        var manifest = MatchingRules(true); manifest[0] = manifest[0] with { EffectiveGranted = null };
        using var reader = Permissions(manifest, manifest.Count, manifest.Count);
        var actual = await ReadPermissions(reader, true);
        Assert.Null(actual[0].EffectiveGranted); Assert.NotEmpty(Validator.ValidatePermissionRuleResults(actual, true));
    }

    [Theory]
    [InlineData("roles")]
    [InlineData("permissions")]
    public async Task PreCanceledTokenDoesNotReadEvenIfProviderIgnoresCancellation(string kind)
    {
        using var source = new CancellationTokenSource(); source.Cancel();
        using var reader = Roles(1, 2);
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(kind, reader, source.Token));
        Assert.Equal(source.Token, exception.CancellationToken); Assert.Equal(0, reader.ReadCalls); Assert.Empty(reader.MaterializedRows);
    }

    [Theory]
    [InlineData("roles", true)]
    [InlineData("roles", false)]
    [InlineData("permissions", true)]
    [InlineData("permissions", false)]
    public async Task CancellationDuringIgnoredProviderReadRejectsLateRowOrEndOfSet(string kind, bool hasRow)
    {
        using var source = new CancellationTokenSource();
        using var reader = Roles(hasRow ? 1 : 0, 2); reader.AfterRead = _ => source.Cancel();
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(kind, reader, source.Token));
        Assert.Equal(source.Token, exception.CancellationToken); Assert.Equal(1, reader.ReadCalls); Assert.Empty(reader.MaterializedRows);
        Assert.Equal(source.Token, Assert.Single(reader.ReceivedTokens));
    }

    [Fact]
    public async Task CallerCancellationAtExcessRowTakesPriorityOverCardinalityRejection()
    {
        using var source = new CancellationTokenSource(); using var reader = Roles(long.MaxValue, 2);
        reader.AfterRead = call => { if (call == 3) source.Cancel(); };
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadRoles(reader, 2, source.Token));
        Assert.Equal(source.Token, exception.CancellationToken); Assert.Equal(3, reader.ReadCalls); Assert.Equal(2, reader.MaterializedRows.Count);
    }

    [Fact]
    public async Task CallerCancellationAtFinalEndOfSetRejectsLateSuccess()
    {
        using var source = new CancellationTokenSource(); using var reader = Roles(2, 2);
        reader.AfterRead = call => { if (call == 3) source.Cancel(); };
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadRoles(reader, 2, source.Token));
        Assert.Equal(source.Token, exception.CancellationToken); Assert.Equal(3, reader.ReadCalls); Assert.Equal(2, reader.MaterializedRows.Count);
    }

    [Fact]
    public async Task OriginalTokenIsForwardedForEveryReadIncludingEndOfSet()
    {
        using var source = new CancellationTokenSource(); using var reader = Roles(2, 2);
        Assert.Equal(2, (await ReadRoles(reader, 2, source.Token)).Count);
        Assert.Equal(3, reader.ReceivedTokens.Count); Assert.All(reader.ReceivedTokens, token => Assert.Equal(source.Token, token));
    }

    [Fact]
    public async Task LateProviderFailureAfterExpectedRowsIsNotHiddenByTheBound()
    {
        var sentinel = new InvalidOperationException("late-read-failure"); using var reader = Roles(2, 2);
        reader.FailureOnRead = 3; reader.ReadFailure = sentinel;
        Assert.Same(sentinel, await Assert.ThrowsAsync<InvalidOperationException>(() => ReadRoles(reader, 2)));
        Assert.Equal(3, reader.ReadCalls); Assert.Equal(2, reader.MaterializedRows.Count); Assert.Equal(0, reader.DisposeCalls);
    }

    [Fact]
    public async Task ProjectionFailureIsNotRetriedOrConvertedToSuccess()
    {
        using var reader = new ScriptedReader(_ => [0, 123, "GRANT OR DENY"], 1, 2);
        await Assert.ThrowsAsync<InvalidCastException>(() => ReadRoles(reader, 2));
        Assert.Equal(1, reader.ReadCalls); Assert.Single(reader.MaterializedRows); Assert.Equal(0, reader.DisposeCalls);
    }

    [Fact]
    public async Task NegativeCardinalityIsRejectedBeforeReading()
    {
        using var reader = Roles(0, 0);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ReadRoles(reader, -1)); Assert.Equal(0, reader.ReadCalls);
    }

    private static ScriptedReader Roles(long count, int maximum) =>
        new(index => [index, "role-" + index, "GRANT OR DENY"], count, maximum);

    private static ScriptedReader Permissions(IReadOnlyList<Validator.EffectivePermissionRuleResult> rules, long count, int maximum) =>
        new(index =>
        {
            var rule = rules[index];
            return [rule.RuleId, rule.SecurableName, rule.SecurableClass, rule.PermissionName, rule.PermissionScope, rule.ExpectedGranted, rule.EffectiveGranted];
        }, count, maximum);

    private static async Task Read(string kind, DbDataReader reader, CancellationToken token)
    {
        if (kind == "roles") await ReadRoles(reader, 2, token); else await ReadPermissions(reader, true, token);
    }

    private static Task<IReadOnlyList<Validator.EffectiveRoleToken>> ReadRoles(DbDataReader reader, int maximum, CancellationToken token = default) =>
        Invoke<Validator.EffectiveRoleToken>("ReadEffectiveRoleTokensAsync",
            [typeof(DbDataReader), typeof(int), typeof(string), typeof(CancellationToken)], [reader, maximum, "role token", token]);

    private static Task<IReadOnlyList<Validator.EffectivePermissionRuleResult>> ReadPermissions(DbDataReader reader, bool server, CancellationToken token = default) =>
        Invoke<Validator.EffectivePermissionRuleResult>("ReadPermissionRuleResultsAsync",
            [typeof(DbDataReader), typeof(bool), typeof(CancellationToken)], [reader, server, token]);

    private static Task<IReadOnlyList<T>> Invoke<T>(string name, Type[] types, object?[] arguments)
    {
        var method = typeof(Validator).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static, types);
        Assert.NotNull(method); return Assert.IsAssignableFrom<Task<IReadOnlyList<T>>>(method.Invoke(null, arguments));
    }

    private static List<Validator.EffectivePermissionRuleResult> MatchingRules(bool server)
    {
        using var connection = new SqlConnection(); using var command = Validator.CreateValidationCommand(connection);
        using var json = JsonDocument.Parse((string)command.Parameters["@PermissionRulesJson"].Value);
        return json.RootElement.EnumerateArray().Where(rule => server || rule.GetProperty("SecurableClass").GetString() != "SERVER")
            .Select(rule => new Validator.EffectivePermissionRuleResult(rule.GetProperty("RuleId").GetString(), rule.GetProperty("SecurableName").GetString(),
                rule.GetProperty("SecurableClass").GetString(), rule.GetProperty("PermissionName").GetString(), rule.GetProperty("PermissionScope").GetByte(),
                rule.GetProperty("ExpectedGranted").GetBoolean(), rule.GetProperty("ExpectedGranted").GetBoolean() ? 1 : 0)).ToList();
    }

    // A deterministic provider contract double, not a live SQL Server. It refuses any
    // projection after the allowed prefix and any explicit read beyond the one excess row.
    private sealed class ScriptedReader(Func<int, object?[]> values, long rowCount, int allowedMaterializedRows) : DbDataReader
    {
        private int _position = -1;
        public int ReadCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public HashSet<int> MaterializedRows { get; } = [];
        public List<CancellationToken> ReceivedTokens { get; } = [];
        public Action<int>? AfterRead { get; set; }
        public int? FailureOnRead { get; set; }
        public Exception? ReadFailure { get; set; }
        public override bool Read()
        {
            ReadCalls++;
            if (ReadCalls > allowedMaterializedRows + 1) throw new InvalidOperationException("explicit read exceeded safety sentinel");
            if (FailureOnRead == ReadCalls) throw ReadFailure!;
            var result = (long)_position + 1 < rowCount;
            if (result) _position++;
            AfterRead?.Invoke(ReadCalls);
            return result;
        }
        public override Task<bool> ReadAsync(CancellationToken cancellationToken)
        {
            ReceivedTokens.Add(cancellationToken); return Task.FromResult(Read());
        }
        public override object GetValue(int ordinal)
        {
            if (_position < 0 || _position >= allowedMaterializedRows) throw new InvalidOperationException("poison-provider-value must not be materialized");
            MaterializedRows.Add(_position); return values(_position)[ordinal] ?? DBNull.Value;
        }
        public override bool IsDBNull(int ordinal) => GetValue(ordinal) is DBNull;
        public override string GetString(int ordinal) => (string)GetValue(ordinal);
        public override int GetInt32(int ordinal) => (int)GetValue(ordinal);
        public override byte GetByte(int ordinal) => (byte)GetValue(ordinal);
        public override bool GetBoolean(int ordinal) => (bool)GetValue(ordinal);
        public override int FieldCount => throw new NotSupportedException();
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => throw new NotSupportedException();
        public override int Depth => 0;
        public override bool HasRows => rowCount > 0;
        public override bool IsClosed => DisposeCalls > 0;
        public override int RecordsAffected => -1;
        public override bool NextResult() => throw new NotSupportedException();
        public override string GetName(int ordinal) => throw new NotSupportedException();
        public override int GetOrdinal(string name) => throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal) => throw new NotSupportedException();
        public override Type GetFieldType(int ordinal) => throw new NotSupportedException();
        public override int GetValues(object[] values) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => throw new NotSupportedException();
        public override IEnumerator GetEnumerator() => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) DisposeCalls++; base.Dispose(disposing); }
    }
}

using System.Collections;
using System.Reflection;
using System.Text.Json;
using CodingAgent.Api.CommandApprovals;
using Microsoft.Data.SqlClient;
using Validator = CodingAgent.Api.CommandApprovals.SqlServerCommandApprovalOperatorPermissionValidator;

namespace CodingAgent.IntegrationTests;

public sealed class OperatorPermissionDiagnosticsTests
{
    private const string Overflow = "additional permission violations omitted; validation still fails closed";
    private const string Truncated = "[truncated]";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExactPermissionManifestsRemainAccepted(bool server)
    {
        Assert.Empty(Validator.ValidatePermissionRuleResults(MatchingRules(server), server));
    }

    [Theory]
    [InlineData("database", "coding_agent_command_approval_operator")]
    [InlineData("server", null)]
    public void ExactRoleManifestsRemainAccepted(string scope, string? secondRole)
    {
        var names = secondRole is null ? new[] { "public" } : new[] { "public", secondRole };
        var rows = names.Select((name, id) => new Validator.EffectiveRoleToken(id, name, "GRANT OR DENY")).ToArray();
        Assert.Empty(Validator.ValidateEffectiveRoleTokens(scope, rows, names));
    }

    [Fact]
    public void UnsupportedServerTokenScanStillAcceptsOnlyEmptyManifest()
    {
        Assert.Empty(Validator.ValidateEffectiveRoleTokens("server", [], []));
        Assert.NotEmpty(Validator.ValidateEffectiveRoleTokens("server", [new(0, "public", "GRANT OR DENY")], []));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OverproducedPermissionRulesHaveBoundedDiagnosticsAndStillFail(bool server)
    {
        var rows = MatchingRules(server);
        rows.AddRange(Enumerable.Range(0, 10000).Select(id => new Validator.EffectivePermissionRuleResult(
            $"extra-{id}\r\nforged", null, null, null, 255, false, null)));
        AssertBoundedOverflow(Validator.ValidatePermissionRuleResults(rows, server));
    }

    [Fact]
    public void OverproducedRoleTokensHaveBoundedDiagnosticsAndStillFail()
    {
        var rows = Enumerable.Range(0, 10000).Select(id =>
            new Validator.EffectiveRoleToken(id, $"extra-{id}\r\nforged", "DENY ONLY")).ToArray();
        AssertBoundedOverflow(Validator.ValidateEffectiveRoleTokens("database", rows, ["public"]));
    }

    [Theory]
    [InlineData("\r\n", "\\u000d\\u000a")]
    [InlineData("\t", "\\u0009")]
    [InlineData("\0", "\\u0000")]
    [InlineData("\u001b", "\\u001b")]
    [InlineData("\u007f", "\\u007f")]
    [InlineData("\u0085", "\\u0085")]
    [InlineData("\u2028", "\\u2028")]
    [InlineData("\u2029", "\\u2029")]
    [InlineData("\u202e", "\\u202e")]
    [InlineData("\u200b", "\\u200b")]
    public void QuotedDatabaseIdentifiersCannotInjectLogControls(string input, string escaped)
    {
        Assert.Equal($"'left{escaped}right'", Quote("left" + input + "right"));
    }

    [Theory]
    [InlineData(null, "<null>")]
    [InlineData("public", "'public'")]
    [InlineData("数据库🙂", "'数据库🙂'")]
    public void OrdinaryAndNullIdentifierDiagnosticsArePreserved(string? input, string expected)
    {
        Assert.Equal(expected, Quote(input));
    }

    [Fact]
    public void IdentifierQuotesAreUnambiguous()
    {
        Assert.Equal("'O''Brien'", Quote("O'Brien"));
    }

    [Fact]
    public void IdentifierLengthIsBoundedBeforeEmbeddingInIdentityAndRoleDiagnostics()
    {
        var quoted = Quote(new string('x', 100000));
        Assert.InRange(quoted.Length, 1, 258);
        Assert.EndsWith(Truncated + "'", quoted, StringComparison.Ordinal);
        var rows = new[] { new Validator.EffectiveRoleToken(0, new string('x', 100000), "GRANT OR DENY") };
        Assert.All(Validator.ValidateEffectiveRoleTokens("database", rows, ["public"]),
            message => Assert.InRange(message.Length, 1, 512));
    }

    [Fact]
    public void BufferRetainsFirst32ThenOneStableOverflowMarker()
    {
        var buffer = new Buffer();
        for (var i = 0; i < 32; i++) buffer.Add("violation-" + i);
        Assert.Equal(32, buffer.Entries.Count);
        Assert.DoesNotContain(Overflow, buffer.Entries);
        for (var i = 0; i < 100000; i++) buffer.Add("later-" + i);
        Assert.Equal(Enumerable.Range(0, 32).Select(i => "violation-" + i), buffer.Entries.Take(32));
        AssertBoundedOverflow(buffer.Entries);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Entries[-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Entries[33]);
    }

    [Theory]
    [InlineData(511, false)]
    [InlineData(512, false)]
    [InlineData(513, true)]
    [InlineData(100000, true)]
    public void RetainedMessageCharacterBudgetIsExact(int length, bool truncated)
    {
        var buffer = new Buffer(); buffer.Add(new string('x', length));
        var message = Assert.Single(buffer.Entries);
        Assert.Equal(Math.Min(length, 512), message.Length);
        Assert.Equal(truncated, message.EndsWith(Truncated, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(510, false)]
    [InlineData(511, true)]
    public void TruncationNeverSplitsSurrogatePairs(int prefixLength, bool truncated)
    {
        var buffer = new Buffer(); buffer.Add(new string('x', prefixLength) + "🙂");
        var message = Assert.Single(buffer.Entries);
        Assert.True(message.Length <= 512);
        Assert.Equal(truncated, message.EndsWith(Truncated, StringComparison.Ordinal));
        Assert.DoesNotContain('\ufffd', message);
        Assert.Equal(message, System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(message)));
    }

    [Fact]
    public void MessagesIncludingScopeCannotInjectLogControls()
    {
        var violations = Validator.ValidateEffectiveRoleTokens("database\r\nFORGED\u202e", [], ["public"]);
        Assert.NotEmpty(violations);
        Assert.All(violations, message =>
        {
            Assert.DoesNotContain('\r', message); Assert.DoesNotContain('\n', message);
            Assert.DoesNotContain('\u202e', message);
            Assert.Contains("\\u000d\\u000a", message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void AddRangeConsumesEntireInputEvenWhenDiagnosticsAreFull()
    {
        var visited = 0; var buffer = new Buffer();
        IEnumerable<string> Violations()
        {
            for (var i = 0; i < 10000; i++) { visited++; yield return "violation"; }
        }
        buffer.AddRange(Violations());
        Assert.Equal(10000, visited); AssertBoundedOverflow(buffer.Entries);
        Assert.Equal(buffer.Entries, ((IEnumerable)buffer.Instance).Cast<string>());
    }

    [Fact]
    public void OverflowDoesNotSwallowLaterEnumerationFailure()
    {
        var sentinel = new InvalidOperationException("late provider failure"); var buffer = new Buffer();
        IEnumerable<string> Violations()
        {
            for (var i = 0; i < 40; i++) yield return "violation";
            throw sentinel;
        }
        var exception = Assert.Throws<TargetInvocationException>(() => buffer.AddRange(Violations()));
        Assert.Same(sentinel, exception.InnerException); AssertBoundedOverflow(buffer.Entries);
    }

    [Fact]
    public void LargeSafePrincipalScanStillFindsFinalViolationWithoutArbitraryRowCap()
    {
        var buffer = new Buffer();
        for (var i = 0; i < 100000; i++) AddImpersonation(buffer, "USER", "ordinary-" + i, 0);
        Assert.Empty(buffer.Entries);
        AddImpersonation(buffer, "USER", "last-principal", 1);
        Assert.Contains("last-principal", Assert.Single(buffer.Entries), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("USER", null, 0)]
    [InlineData("USER", "principal", null)]
    [InlineData("USER", "principal", -1)]
    [InlineData("USER", "principal", 2)]
    [InlineData("USER", "principal", 1)]
    [InlineData("LOGIN", "principal", 1)]
    public void IndeterminateInvalidAndForbiddenPrincipalPermissionsStillReject(string scope, string? principal, int? effective)
    {
        var buffer = new Buffer(); AddImpersonation(buffer, scope, principal, effective);
        Assert.Single(buffer.Entries);
    }

    [Fact]
    public void ImpersonationFloodRetainsFailureButNotUnboundedDiagnostics()
    {
        var buffer = new Buffer();
        for (var i = 0; i < 10000; i++) AddImpersonation(buffer, "LOGIN", "principal\r\n" + i, 1);
        AssertBoundedOverflow(buffer.Entries);
    }

    private static void AssertBoundedOverflow(IReadOnlyList<string> violations)
    {
        Assert.Equal(33, violations.Count); Assert.Equal(Overflow, violations[32]);
        Assert.All(violations, message =>
        {
            Assert.InRange(message.Length, 1, 512);
            Assert.DoesNotContain('\r', message); Assert.DoesNotContain('\n', message);
        });
        Assert.Equal(1, violations.Count(message => message == Overflow));
        Assert.True(string.Join("; ", violations).Length <= 32 * 512 + Overflow.Length + 64);
    }

    private static string Quote(string? value)
    {
        var method = typeof(Validator).GetMethod("Quote", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method); return Assert.IsType<string>(method.Invoke(null, [value]));
    }

    private static void AddImpersonation(Buffer buffer, string scope, string? principal, int? effective)
    {
        var method = typeof(Validator).GetMethod("AddImpersonationViolation",
            BindingFlags.NonPublic | BindingFlags.Static, [buffer.Instance.GetType(), typeof(string), typeof(string), typeof(int?)]);
        Assert.NotNull(method); method.Invoke(null, [buffer.Instance, scope, principal, effective]);
    }

    private sealed class Buffer
    {
        public object Instance { get; }
        public IReadOnlyList<string> Entries => Assert.IsAssignableFrom<IReadOnlyList<string>>(Instance);
        public Buffer()
        {
            var type = typeof(Validator).Assembly.GetType("CodingAgent.Api.CommandApprovals.OperatorPermissionDiagnostics");
            Assert.NotNull(type); Instance = Activator.CreateInstance(type, nonPublic: true)!;
        }
        public void Add(string value) => Instance.GetType().GetMethod("Add")!.Invoke(Instance, [value]);
        public void AddRange(IEnumerable<string> values) => Instance.GetType().GetMethod("AddRange")!.Invoke(Instance, [values]);
    }

    private static List<Validator.EffectivePermissionRuleResult> MatchingRules(bool server)
    {
        using var connection = new SqlConnection(); using var command = Validator.CreateValidationCommand(connection);
        using var json = JsonDocument.Parse((string)command.Parameters["@PermissionRulesJson"].Value);
        return json.RootElement.EnumerateArray()
            .Where(rule => server || rule.GetProperty("SecurableClass").GetString() != "SERVER")
            .Select(rule => new Validator.EffectivePermissionRuleResult(
                rule.GetProperty("RuleId").GetString(), rule.GetProperty("SecurableName").GetString(),
                rule.GetProperty("SecurableClass").GetString(), rule.GetProperty("PermissionName").GetString(),
                rule.GetProperty("PermissionScope").GetByte(), rule.GetProperty("ExpectedGranted").GetBoolean(),
                rule.GetProperty("ExpectedGranted").GetBoolean() ? 1 : 0)).ToList();
    }
}

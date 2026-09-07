using System.Reflection;
using System.Text;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Security;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace CodingAgent.IntegrationTests;

public sealed class OperatorDecisionTextBoundaryTests
{
    private const string TicketHeader = "X-Agent-Command-Approval-Ticket";
    private const string OperatorKey = "round439-valid-operator-credential-0001";
    private const string ReaderKey = "round439-valid-reader-credential-00002";
    private static readonly string Actor = new('a', 64);
    private static readonly string Scope = new('b', 64);
    private static readonly DateTimeOffset Now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly Guid ApprovalId = Guid.Parse("43900000-0000-0000-0000-000000000001");
    private static readonly CommandApprovalDecisionRequest Request = new(
        Guid.Parse("43900000-0000-0000-0000-000000000002"),
        Guid.Parse("43900000-0000-0000-0000-000000000003"),
        Guid.Parse("43900000-0000-0000-0000-000000000004"),
        Guid.Parse("43900000-0000-0000-0000-000000000005"),
        Guid.Parse("43900000-0000-0000-0000-000000000006"),
        Now, "policy.risk:review-1");

    // Numeric IDs keep malformed UTF-16 out of xUnit/TRX display names.
    public static IEnumerable<object[]> MalformedDecisions() => Matrix(12);
    public static IEnumerable<object[]> ValidDecisions() => Matrix(8);
    public static IEnumerable<object[]> InvalidDecisions() => Matrix(8);
    public static IEnumerable<object[]> MalformedIds() => Enumerable.Range(0, 12).Select(i => new object[] { i });
    public static IEnumerable<object[]> ValidIds() => Enumerable.Range(0, 8).Select(i => new object[] { i });

    private static IEnumerable<object[]> Matrix(int count)
    {
        for (var id = 0; id < count; id++)
            for (var field = 0; field < 2; field++)
                for (var action = 0; action < 2; action++)
                    yield return new object[] { id, field, action };
    }

    [Theory]
    [MemberData(nameof(MalformedDecisions))]
    public async Task Controller_RejectsMalformedBeforeStore(int id, int field, int action)
    {
        var (controller, context, store) = CreateController();
        SetHeaders(context, field, Malformed(id));
        var result = await Decide(controller, action);
        AssertRejected(result, store, field);
    }

    [Theory]
    [MemberData(nameof(MalformedDecisions))]
    public async Task SqlStore_RejectsMalformedBeforeCallerCancellation(int id, int field, int action)
    {
        var command = WithField(Command(action), field, Malformed(id));
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        // This public preflight test cannot open SQL: the existing deadline wrapper
        // throws for this pre-cancelled token before invoking the SQL delegate.
        var exception = await Assert.ThrowsAsync<CommandApprovalOperatorInvalidRequestException>(
            () => CreateSqlStore().DecideAsync(command, caller.Token));
        Assert.Equal("Decision idempotency and ticket headers must each be one canonical bounded value.", exception.Message);
    }

    [Theory]
    [MemberData(nameof(MalformedIds))]
    public void Validator_RejectsDistinctTextThatAliasesExistingStoreHash(int id)
    {
        var malformed = Malformed(id);
        var replacement = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(malformed));
        Assert.NotEqual(malformed, replacement);
        Assert.True(AgentCommandApprovalOperatorOptions.IsValidDecisionHeaderValue(replacement));
        Assert.Equal(StoreHash(replacement), StoreHash(malformed));
        Assert.False(AgentCommandApprovalOperatorOptions.IsValidDecisionHeaderValue(malformed));
    }

    [Theory]
    [MemberData(nameof(ValidDecisions))]
    public async Task Controller_PreservesValidBytesAndExactDecisionIdentity(int id, int field, int action)
    {
        var (controller, context, store) = CreateController();
        var value = Valid(id);
        SetHeaders(context, field, value);
        var result = await Decide(controller, action);
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var response = Assert.IsType<CommandApprovalDecisionResponse>(ok.Value);
        var command = Assert.Single(store.Decisions);
        Assert.Equal(WithField(Command(action), field, value), command);
        Assert.Equal(command.ApprovalId, response.ApprovalId);
        Assert.Equal(command.OperationId, response.OperationId);
        Assert.Equal(command.DecisionStatus, response.Status);
    }

    [Theory]
    [MemberData(nameof(ValidDecisions))]
    public async Task SqlStore_ValidTextPreservesOriginalCallerCancellation(int id, int field, int action)
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateSqlStore().DecideAsync(WithField(Command(action), field, Valid(id)), caller.Token));
        Assert.Equal(caller.Token, exception.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(ValidIds))]
    public void StoreHash_ValidGoldenVectorsRemainUnchanged(int id)
    {
        string[] expected =
        [
            "ca978112ca1bbdcafac231b39a23dc4da786eff8147c4e72b9807785afee48bb",
            "83d544ccc223c057d2bf80d3f2a32982c32c3c0db8e2674820da5064783fb097",
            "4a99557e4033c3539de2eb65472017cad5f9557f7a0625a09f1c3f6e2ba69c4c",
            "bf12767b0f2a56b2190075bae8169f656e3ce8d6357d4aff184bc6c7ea48f9f6",
            "f0443a342c5ef54783a111b51ba56c938e474c32324d90c3a60c9c8e3a37e2d9",
            "1030d1854e9ae8356cce745cb9244127d24177686bfb93a6282cf4918a68618d",
            "4debe69efc8e98656236dd29ad8e91fadc05ad2882b83302ceb06125dbb43926",
            "908c6e603c63a0e3e75b0f37f73e16384ca4607c17976cf4ffa81d83ca122f92"
        ];
        Assert.True(AgentCommandApprovalOperatorOptions.IsValidDecisionHeaderValue(Valid(id)));
        Assert.Equal(expected[id], StoreHash(Valid(id)));
    }

    [Theory]
    [MemberData(nameof(InvalidDecisions))]
    public async Task Controller_PreservesExistingHeaderRestrictions(int id, int field, int action)
    {
        var (controller, context, store) = CreateController();
        SetHeaders(context, field, Invalid(id));
        AssertRejected(await Decide(controller, action), store, field);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Controller_StillRequiresIdempotencyKey(int action)
    {
        var (controller, _, store) = CreateController();
        AssertRejected(await Decide(controller, action), store, 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Controller_StillAllowsAbsentTicket(int action)
    {
        var (controller, context, store) = CreateController();
        context.Request.Headers["Idempotency-Key"] = "decision-valid";
        Assert.IsType<OkObjectResult>((await Decide(controller, action)).Result);
        Assert.Equal(Command(action) with { Ticket = null }, Assert.Single(store.Decisions));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    public async Task Controller_AuthenticationAndRolePrecedeMalformedHeaderValidation(int authentication, int action)
    {
        var (controller, context, store) = CreateController(authentication == 1, authentication == 1);
        SetHeaders(context, 0, Malformed(0));
        context.Request.Headers[TicketHeader] = Malformed(1);
        var result = Assert.IsAssignableFrom<ObjectResult>((await Decide(controller, action)).Result);
        Assert.Equal(authentication == 0 ? 401 : 403, result.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(result.Value);
        Assert.Equal(result.StatusCode, problem.Status);
        Assert.Equal(authentication == 0
            ? "A valid isolated operator credential is required."
            : "The authenticated operator credential is not permitted to perform this action.", problem.Detail);
        Assert.Empty(store.Decisions);
    }

    private static void AssertRejected(ActionResult<CommandApprovalDecisionResponse> result, RecordingStore store, int field)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result.Result);
        Assert.True(objectResult.StatusCode == 400 && store.Decisions.Count == 0,
            $"bad decision text reached response status={objectResult.StatusCode}; store_calls={store.Decisions.Count}");
        var problem = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.Equal(400, problem.Status);
        Assert.Equal("Invalid command-approval decision", problem.Title);
        Assert.Equal(field == 0
            ? "Exactly one canonical Idempotency-Key header value is required."
            : $"{TicketHeader} must be absent or contain exactly one canonical value.", problem.Detail);
    }

    private static void SetHeaders(DefaultHttpContext context, int field, string value)
    {
        context.Request.Headers["Idempotency-Key"] = field == 0 ? value : "decision-valid";
        context.Request.Headers[TicketHeader] = field == 1 ? value : "ticket-valid";
    }

    private static CommandApprovalDecisionCommand WithField(CommandApprovalDecisionCommand command, int field, string value) =>
        field == 0 ? command with { IdempotencyKey = value } : command with { Ticket = value };

    private static CommandApprovalDecisionCommand Command(int action) => new(
        ApprovalId, Request.JobId, Request.RunId, Request.RunAttemptId, Request.NodeExecutionId,
        Request.OperationId, Request.ExpectedUpdatedAt,
        action == 0 ? DurableCommandApprovalStatus.Granted : DurableCommandApprovalStatus.Denied,
        Request.ReasonCode, AgentCommandApprovalOperatorOptions.ProjectScopeSchemaVersion, Scope,
        AgentCommandApprovalOperatorOptions.AuthorizationContractVersion, CommandApprovalOperatorRole.Approver,
        Actor, CommandApprovalOperatorCredentialResolver.ComputeAuthorizationSha256(Actor, CommandApprovalOperatorRole.Approver, Scope),
        "decision-valid", "ticket-valid");

    private static Task<ActionResult<CommandApprovalDecisionResponse>> Decide(CommandApprovalOperatorController controller, int action) =>
        action == 0 ? controller.GrantAsync(ApprovalId, Request, CancellationToken.None)
            : controller.DenyAsync(ApprovalId, Request, CancellationToken.None);

    private static SqlServerCommandApprovalOperatorStore CreateSqlStore() =>
        new("not-a-connection-string", new AgentCommandApprovalOperatorOptions());

    private static string StoreHash(string value)
    {
        var method = typeof(SqlServerCommandApprovalOperatorStore).GetMethod("HashToLowerHex", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return Assert.IsType<string>(method.Invoke(null, new object[] { value }));
    }

    private static string Malformed(int id) => id switch
    {
        0 => "\uD800value",
        1 => "\uDC00value",
        2 => "left\uD800right",
        3 => "left\uDC00right",
        4 => "value\uD800",
        5 => "value\uDC00",
        6 => "left\uDC00\uD800right",
        7 => "left\uD800\uD800right",
        8 => "left\uDC00\uDC00right",
        9 => "left\uD800a\uDC00right",
        10 => "left\uD800\uD83D\uDE00right",
        11 => "left\uD83D\uDE00\uDC00right",
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    private static string Valid(int id) => id switch
    {
        0 => "a",
        1 => "\uFFFD",
        2 => "\u00E9",
        3 => "e\u0301",
        4 => "\U0001F600",
        5 => "\u4E2D\u6587\U0010FFFF",
        6 => new string('a', 1020) + "\U0001F600",
        7 => "interior whitespace value",
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    private static string Invalid(int id) => id switch
    {
        0 => "",
        1 => " leading",
        2 => "trailing ",
        3 => "embedded,comma",
        4 => "embedded\nnewline",
        5 => "embedded\0null",
        6 => new string('a', 1025),
        7 => new string('a', 1021) + "\U0001F600",
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    private static (CommandApprovalOperatorController, DefaultHttpContext, RecordingStore) CreateController(
        bool authenticate = true, bool reader = false)
    {
        var options = new AgentCommandApprovalOperatorOptions
        {
            Enabled = true,
            TicketHeaderName = TicketHeader,
            Credentials = [Credential(OperatorKey, 'c', CommandApprovalOperatorRole.Approver)]
        };
        if (reader)
            options.Credentials.Add(Credential(ReaderKey, 'd', CommandApprovalOperatorRole.Reader));
        var context = new DefaultHttpContext { TraceIdentifier = "operator-text-boundary-test" };
        context.Request.Path = "/api/operator/command-approvals";
        if (authenticate)
            context.Request.Headers[options.ApiKeyHeaderName] = reader ? ReaderKey : OperatorKey;
        var store = new RecordingStore();
        var controller = new CommandApprovalOperatorController(
            store, new CommandApprovalOperatorCredentialResolver(options, new FixedTimeProvider()), options)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        return (controller, context, store);
    }

    private static AgentCommandApprovalOperatorCredentialOptions Credential(string key, char id, CommandApprovalOperatorRole role) => new()
    {
        ApiKey = key,
        CredentialIdSha256 = new string(id, 64),
        ActorSha256 = Actor,
        Role = role,
        ProjectScopeSha256 = Scope,
        NotBeforeUtc = Now.AddHours(-1),
        ExpiresAtUtc = Now.AddHours(1)
    };

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RecordingStore : ICommandApprovalOperatorStore
    {
        public List<CommandApprovalDecisionCommand> Decisions { get; } = [];
        public Task<CommandApprovalOperatorPage> ListPendingAsync(string scope, string? cursor, int pageSize, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected list call in a decision test.");
        public Task<CommandApprovalOperatorDetail?> GetAsync(Guid id, string scope, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected detail call in a decision test.");
        public Task<CommandApprovalDecisionResponse> DecideAsync(CommandApprovalDecisionCommand command, CancellationToken token)
        {
            Decisions.Add(command);
            return Task.FromResult(new CommandApprovalDecisionResponse(command.ApprovalId, command.OperationId,
                command.DecisionStatus, Now, Now, false, AgentJobStatus.Queued, Now, true));
        }
    }
}

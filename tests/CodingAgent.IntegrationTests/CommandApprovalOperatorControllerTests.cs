using System.Security.Cryptography;
using System.Text;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Security;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace CodingAgent.IntegrationTests;

public sealed class CommandApprovalOperatorControllerTests
{
    private const string OperatorKey = "operator-command-approval-key-material-at-least-32-bytes";
    private const string AgentApiKey = "ordinary-agent-api-key-material-at-least-32-bytes";
    private const string OperatorHeader = "X-Agent-Command-Approval-Operator-Key";
    private const string TicketHeader = "X-Agent-Command-Approval-Ticket";
    private const string ProjectScope = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string OperatorActorSha256 =
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly DateTimeOffset CredentialNow =
        new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public async Task Decision_MissingIdempotencyKeyReturnsBadRequestWithoutCallingStore()
    {
        var store = new FakeCommandApprovalOperatorStore();
        var (controller, _) = CreateController(store);

        var result = await controller.GrantAsync(
            Guid.NewGuid(),
            CreateValidRequest(),
            CancellationToken.None);

        var problem = AssertProblem(result, StatusCodes.Status400BadRequest);
        Assert.Equal("Invalid command-approval decision", problem.Title);
        Assert.Contains("Idempotency-Key", problem.Detail, StringComparison.Ordinal);
        Assert.Empty(store.Decisions);
    }

    [Fact]
    public async Task Decision_OrdinaryAgentKeyCannotFormOperatorActor()
    {
        var store = new FakeCommandApprovalOperatorStore();
        var (controller, context) = CreateController(store, includeOperatorCredential: false);
        context.Request.Headers["X-Agent-Api-Key"] = AgentApiKey;
        context.Request.Headers["Idempotency-Key"] = "ordinary-key-attempt";

        var result = await controller.GrantAsync(
            Guid.NewGuid(),
            CreateValidRequest(),
            CancellationToken.None);

        var problem = AssertProblem(result, StatusCodes.Status401Unauthorized);
        Assert.Equal("Command-approval operator authentication required", problem.Title);
        Assert.Empty(store.Decisions);
    }

    [Fact]
    public async Task Decision_RejectsMissingScopeStateAndNonCanonicalReasonCode()
    {
        var store = new FakeCommandApprovalOperatorStore();
        var (controller, context) = CreateController(store);
        context.Request.Headers["Idempotency-Key"] = "scope-validation";
        var approvalId = Guid.NewGuid();
        var valid = CreateValidRequest();
        CommandApprovalDecisionRequest?[] invalidRequests =
        [
            null,
            valid with { JobId = Guid.Empty },
            valid with { RunId = Guid.Empty },
            valid with { RunAttemptId = Guid.Empty },
            valid with { NodeExecutionId = Guid.Empty },
            valid with { OperationId = Guid.Empty },
            valid with { ExpectedUpdatedAt = default },
            valid with { ReasonCode = "UPPERCASE" },
            valid with { ReasonCode = "contains space" },
            valid with { ReasonCode = new string('a', 129) }
        ];

        foreach (var invalidRequest in invalidRequests)
        {
            var result = await controller.GrantAsync(
                approvalId,
                invalidRequest,
                CancellationToken.None);

            var problem = AssertProblem(result, StatusCodes.Status400BadRequest);
            Assert.Equal("Invalid command-approval decision", problem.Title);
        }

        var emptyApprovalResult = await controller.GrantAsync(
            Guid.Empty,
            valid,
            CancellationToken.None);
        AssertProblem(emptyApprovalResult, StatusCodes.Status400BadRequest);
        Assert.Empty(store.Decisions);
    }

    [Theory]
    [InlineData(true, DurableCommandApprovalStatus.Granted)]
    [InlineData(false, DurableCommandApprovalStatus.Denied)]
    public async Task Decision_OperatorCredentialWithoutAgentKeyPassesExactCommandAndStatus(
        bool grant,
        DurableCommandApprovalStatus expectedStatus)
    {
        var store = new FakeCommandApprovalOperatorStore();
        var (controller, context) = CreateController(store);
        context.Request.Headers["Idempotency-Key"] = "decision-receipt-001";
        context.Request.Headers[TicketHeader] = "change-ticket-001";
        var approvalId = Guid.NewGuid();
        var request = CreateValidRequest();

        var result = grant
            ? await controller.GrantAsync(approvalId, request, CancellationToken.None)
            : await controller.DenyAsync(approvalId, request, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var response = Assert.IsType<CommandApprovalDecisionResponse>(ok.Value);
        var command = Assert.Single(store.Decisions);
        Assert.False(context.Request.Headers.ContainsKey("X-Agent-Api-Key"));
        Assert.Equal(approvalId, command.ApprovalId);
        Assert.Equal(request.JobId, command.JobId);
        Assert.Equal(request.RunId, command.RunId);
        Assert.Equal(request.RunAttemptId, command.RunAttemptId);
        Assert.Equal(request.NodeExecutionId, command.NodeExecutionId);
        Assert.Equal(request.OperationId, command.OperationId);
        Assert.Equal(request.ExpectedUpdatedAt, command.ExpectedUpdatedAt);
        Assert.Equal(expectedStatus, command.DecisionStatus);
        Assert.Equal(request.ReasonCode, command.ReasonCode);
        Assert.Equal(ExpectedActorSha256(), command.ActorSha256);
        Assert.Equal(AgentCommandApprovalOperatorOptions.ProjectScopeSchemaVersion, command.ProjectScopeSchemaVersion);
        Assert.Equal(ProjectScope, command.ProjectScopeSha256);
        Assert.Equal(AgentCommandApprovalOperatorOptions.AuthorizationContractVersion, command.AuthorizationContractVersion);
        Assert.Equal(CommandApprovalOperatorRole.Approver, command.AuthorizationRole);
        Assert.Equal(
            CommandApprovalOperatorCredentialResolver.ComputeAuthorizationSha256(
                ExpectedActorSha256(),
                CommandApprovalOperatorRole.Approver,
                ProjectScope),
            command.AuthorizationSha256);
        Assert.Equal("decision-receipt-001", command.IdempotencyKey);
        Assert.Equal("change-ticket-001", command.Ticket);
        Assert.Equal(expectedStatus, response.Status);
    }

    [Theory]
    [InlineData("invalid", StatusCodes.Status400BadRequest)]
    [InlineData("not-found", StatusCodes.Status404NotFound)]
    [InlineData("conflict", StatusCodes.Status409Conflict)]
    [InlineData("unavailable", StatusCodes.Status503ServiceUnavailable)]
    public async Task Decision_MapsStoreExceptionsAndRedactsUnavailableDetails(
        string exceptionKind,
        int expectedStatus)
    {
        const string internalDetail = "sensitive SQL integrity failure 51218 with internal table names";
        var store = new FakeCommandApprovalOperatorStore
        {
            DecisionException = exceptionKind switch
            {
                "invalid" => new CommandApprovalOperatorInvalidRequestException("invalid decision input"),
                "not-found" => new CommandApprovalOperatorNotFoundException(),
                "conflict" => new CommandApprovalOperatorConflictException("concurrency token conflict"),
                "unavailable" => new CommandApprovalOperatorUnavailableException(internalDetail),
                _ => throw new InvalidOperationException("Unknown exception test case.")
            }
        };
        var (controller, context) = CreateController(store);
        context.Request.Headers["Idempotency-Key"] = "exception-mapping";

        var result = await controller.GrantAsync(
            Guid.NewGuid(),
            CreateValidRequest(),
            CancellationToken.None);

        var problem = AssertProblem(result, expectedStatus);
        if (expectedStatus == StatusCodes.Status503ServiceUnavailable)
        {
            Assert.Equal("1", context.Response.Headers.RetryAfter);
            Assert.Equal(
                "The durable command-approval service could not complete the request.",
                problem.Detail);
            Assert.DoesNotContain(internalDetail, problem.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("51218", problem.Detail, StringComparison.Ordinal);
        }
    }

    private static (CommandApprovalOperatorController Controller, DefaultHttpContext Context) CreateController(
        FakeCommandApprovalOperatorStore store,
        bool includeOperatorCredential = true)
    {
        var options = new AgentCommandApprovalOperatorOptions
        {
            Enabled = true,
            ApiKeyHeaderName = OperatorHeader,
            Credentials =
            [
                new AgentCommandApprovalOperatorCredentialOptions
                {
                    ApiKey = OperatorKey,
                    CredentialIdSha256 = ComputeSha256(OperatorKey),
                    ActorSha256 = OperatorActorSha256,
                    Role = CommandApprovalOperatorRole.Approver,
                    ProjectScopeSha256 = ProjectScope,
                    NotBeforeUtc = CredentialNow.AddHours(-1),
                    ExpiresAtUtc = CredentialNow.AddHours(23)
                }
            ],
            TicketHeaderName = TicketHeader
        };
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/operator/command-approvals";
        context.Response.Body = new MemoryStream();
        context.TraceIdentifier = "operator-controller-test";
        if (includeOperatorCredential)
            context.Request.Headers[OperatorHeader] = OperatorKey;

        var controller = new CommandApprovalOperatorController(
            store,
            new CommandApprovalOperatorCredentialResolver(options, new FixedTimeProvider(CredentialNow)),
            options)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        return (controller, context);
    }

    private static CommandApprovalDecisionRequest CreateValidRequest() => new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        Guid.NewGuid(),
        Guid.NewGuid(),
        Guid.NewGuid(),
        new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero),
        "policy.risk:review-1");

    private static string ExpectedActorSha256() => OperatorActorSha256;

    private static string ComputeSha256(string value) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static ProblemDetails AssertProblem<T>(ActionResult<T> result, int expectedStatus)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result.Result);
        Assert.Equal(expectedStatus, objectResult.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.Equal(expectedStatus, problem.Status);
        return problem;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FakeCommandApprovalOperatorStore : ICommandApprovalOperatorStore
    {
        public List<CommandApprovalDecisionCommand> Decisions { get; } = [];
        public Exception? DecisionException { get; init; }

        public Task<CommandApprovalOperatorPage> ListPendingAsync(
            string projectScopeSha256,
            string? cursor,
            int pageSize,
            CancellationToken cancellationToken) =>
            Task.FromResult(new CommandApprovalOperatorPage([], null));

        public Task<CommandApprovalOperatorDetail?> GetAsync(
            Guid approvalId,
            string projectScopeSha256,
            CancellationToken cancellationToken) =>
            Task.FromResult<CommandApprovalOperatorDetail?>(null);

        public Task<CommandApprovalDecisionResponse> DecideAsync(
            CommandApprovalDecisionCommand command,
            CancellationToken cancellationToken)
        {
            Decisions.Add(command);
            if (DecisionException is not null)
                return Task.FromException<CommandApprovalDecisionResponse>(DecisionException);

            var now = new DateTimeOffset(2030, 1, 2, 3, 4, 6, TimeSpan.Zero);
            return Task.FromResult(new CommandApprovalDecisionResponse(
                command.ApprovalId,
                command.OperationId,
                command.DecisionStatus,
                now,
                now,
                false,
                AgentJobStatus.Queued,
                now,
                true));
        }
    }
}

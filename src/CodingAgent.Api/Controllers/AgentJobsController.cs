using CodingAgent.Api.Middleware;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Contracts;
using Microsoft.AspNetCore.RateLimiting;
using CodingAgent.Api.Idempotency;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Security;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;

namespace CodingAgent.Api.Controllers;

[ApiController]
[Route("api/jobs")]
public sealed class AgentJobsController(
    AgentJobManager jobs,
    AgentApiOptions apiOptions,
    SourceIdentityBindingVerifier sourceBindingVerifier,
    IAgentSubmissionAdmissionGate submissionAdmissionGate,
    IHostApplicationLifetime? applicationLifetime = null,
    AgentJobOptions? jobOptions = null,
    ApiKeyCredentialResolver? credentialResolver = null,
    TimeProvider? timeProvider = null) : ControllerBase
{
    // Unclassified backend exception messages are not a public API contract. Keep the
    // existing conflict status without exposing provider diagnostics or implying a safe retry.
    private const string JobControlFailureDetail =
        "The job control request could not be completed. Check the current job state before attempting another action.";

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly IAgentSubmissionAdmissionGate _submissionAdmissionGate =
        submissionAdmissionGate ?? throw new ArgumentNullException(nameof(submissionAdmissionGate));
    private readonly CancellationToken _applicationStopping =
        applicationLifetime?.ApplicationStopping ?? CancellationToken.None;
    private readonly int _eventStreamRetryAfterSeconds =
        jobOptions?.EventStreamRetryAfterSeconds ?? new AgentJobOptions().EventStreamRetryAfterSeconds;
    private static readonly JsonSerializerOptions SseJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>创建一个可持久化、可取消且可实时订阅进度的自动开发任务。</summary>
    [HttpPost]
    [EnableRateLimiting("job-submission")]
    [ProducesResponseType<AgentRunJob>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<AgentRunJob>> CreateAsync([FromBody] RunAgentRequest request, CancellationToken cancellationToken)
    {
        var principal = GetPrincipal();
        if (!principal.HasAllScopes(AgentApiScope.JobsSubmit))
            return ScopeForbidden(AgentApiScope.JobsSubmit);

        try
        {
            await _submissionAdmissionGate.EnsureCanSubmitAsync(cancellationToken);
            if (!sourceBindingVerifier.TryValidate(
                    Request, request.ProjectPath, request.SourceIdentity, out var bindingError))
            {
                return BadRequest(new ProblemDetails
                {
                    Title = "无效的源码身份绑定",
                    Detail = bindingError,
                    Status = StatusCodes.Status400BadRequest
                });
            }

            var domainRequest = request.ToDomain();
            if (apiOptions.RequireHumanApproval)
            {
                domainRequest.RequireHumanApproval = true;
                domainRequest.CommitChanges = false;
            }
            var idempotencyKey = ReadMutationIdempotencyKey();
            var submission = await jobs.CreateAsync(
                domainRequest,
                null,
                idempotencyKey,
                principal.Owner,
                cancellationToken);
            Response.Headers["Idempotency-Replayed"] = submission.Replayed ? "true" : "false";
            return AcceptedAtAction(nameof(Get), new { jobId = submission.Job.JobId }, submission.Job);
        }
        catch (AgentJobSubmissionUnavailableException ex)
        {
            return SubmissionUnavailable(ex.RetryAfter);
        }
        catch (AgentJobInvalidIdempotencyKeyException ex)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "无效的 Idempotency-Key",
                Detail = ex.Message,
                Status = StatusCodes.Status400BadRequest
            });
        }
        catch (AgentJobInvalidSourceIdentityException ex)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "无效的 sourceIdentity",
                Detail = ex.Message,
                Status = StatusCodes.Status400BadRequest
            });
        }
        catch (AgentJobIdempotencyConflictException ex)
        {
            return Conflict(new ProblemDetails
            {
                Title = "Idempotency-Key 已用于不同请求",
                Detail = ex.Message,
                Status = StatusCodes.Status409Conflict
            });
        }
        catch (AgentJobQueueFullException ex)
        {
            Response.Headers.RetryAfter = "30";
            return StatusCode(StatusCodes.Status429TooManyRequests, new ProblemDetails
            {
                Title = "Agent 任务队列已满",
                Detail = ex.Message,
                Status = StatusCodes.Status429TooManyRequests
            });
        }
    }

    /// <summary>获取任务当前快照以及最终 AgentRunResult。</summary>
    [HttpGet("{jobId:guid}")]
    [ProducesResponseType<AgentRunJob>(StatusCodes.Status200OK)]
    [ProducesResponseType<AgentRunJob>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AgentRunJob>> Get(Guid jobId, CancellationToken cancellationToken)
    {
        var principal = GetPrincipal();
        if (!principal.HasAllScopes(AgentApiScope.JobsRead))
            return ScopeForbidden(AgentApiScope.JobsRead);

        var job = await jobs.GetAsync(jobId, principal.Owner, cancellationToken);
        return job is null ? NotFound() : Ok(job);
    }

    /// <summary>通过 Server-Sent Events 按序推送真实 Orchestrator 事件。</summary>
    [HttpGet("{jobId:guid}/events")]
    [EnableRateLimiting(AgentJobOptions.EventStreamRateLimitPolicyName)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task Events(Guid jobId, CancellationToken cancellationToken = default)
    {
        var principal = GetPrincipal();
        if (!principal.HasAllScopes(AgentApiScope.JobsRead))
        {
            await WriteScopeForbiddenAsync(AgentApiScope.JobsRead, cancellationToken);
            return;
        }

        if (!TryResolveEventCursor(out var sequence, out var cursorError))
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await Response.WriteAsJsonAsync(new ProblemDetails
            {
                Title = "Invalid event cursor",
                Detail = cursorError,
                Status = StatusCodes.Status400BadRequest
            }, cancellationToken);
            return;
        }

        using var streamCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _applicationStopping);
        var streamToken = streamCancellation.Token;
        var streamMetricActive = false;
        var closeOutcome = "error";
        try
        {
            streamToken.ThrowIfCancellationRequested();
            var snapshot = await jobs.GetAsync(jobId, principal.Owner, streamToken);
            if (snapshot is null)
            {
                Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            streamToken.ThrowIfCancellationRequested();
            streamMetricActive = AgentDiagnostics.TryChangeJobEventStreamsActive(1);
            Response.StatusCode = StatusCodes.Status200OK;
            Response.ContentType = "text/event-stream";
            Response.Headers.CacheControl = "no-store, no-cache, no-transform";
            Response.Headers.ContentEncoding = "identity";
            Response.Headers["X-Accel-Buffering"] = "no";
            Response.Headers.Vary = "Last-Event-ID";
            var responseBodyFeature = HttpContext.Features.Get<IHttpResponseBodyFeature>()
                ?? throw new InvalidOperationException("The HTTP host does not expose response-body buffering control.");
            responseBodyFeature.DisableBuffering();

            // Idle intervals must survive wall-clock corrections; persisted event time is unchanged.
            var lastFlushTimestamp = _timeProvider.GetTimestamp();
            while (true)
            {
                streamToken.ThrowIfCancellationRequested();
                var terminalObservedBeforePage = snapshot?.IsTerminal == true;
                var events = await jobs.GetEventsAsync(jobId, sequence, principal.Owner, streamToken);
                foreach (var item in events)
                {
                    sequence = item.Sequence;
                    await Response.WriteAsync($"id: {item.Sequence}\n", streamToken);
                    await Response.WriteAsync("event: progress\n", streamToken);
                    await Response.WriteAsync($"data: {JsonSerializer.Serialize(item, SseJsonOptions)}\n\n", streamToken);
                }

                if (events.Count > 0)
                {
                    await Response.Body.FlushAsync(streamToken);
                    lastFlushTimestamp = _timeProvider.GetTimestamp();
                }

                snapshot = await jobs.GetAsync(jobId, principal.Owner, streamToken);
                if (events.Count == 0 && snapshot is null)
                {
                    closeOutcome = "job_missing";
                    break;
                }
                if (events.Count == 0 && snapshot?.IsTerminal == true)
                {
                    // An old empty page cannot certify a newly committed terminal snapshot
                    // that advertises unseen events. Read again after observing that snapshot.
                    // Once terminal was already observed, an empty page closes even across
                    // retained-history gaps; this is not an unbounded watermark wait.
                    if (!terminalObservedBeforePage && snapshot.LastEventSequence > sequence)
                        continue;
                    closeOutcome = "terminal";
                    break;
                }

                // Drain already-persisted pages without polling delays or duplicate look-ahead queries.
                if (events.Count > 0)
                    continue;

                if (_timeProvider.GetElapsedTime(lastFlushTimestamp) > TimeSpan.FromSeconds(10))
                {
                    await Response.WriteAsync(": heartbeat\n\n", streamToken);
                    await Response.Body.FlushAsync(streamToken);
                    lastFlushTimestamp = _timeProvider.GetTimestamp();
                }
                await Task.Delay(300, streamToken);
            }
        }
        catch (OperationCanceledException) when (streamToken.IsCancellationRequested)
        {
            closeOutcome = _applicationStopping.IsCancellationRequested
                ? "application_stopping"
                : "client_cancelled";
            if (_applicationStopping.IsCancellationRequested &&
                !cancellationToken.IsCancellationRequested &&
                !Response.HasStarted)
            {
                await TryWriteEventStreamStoppingResponseAsync(cancellationToken);
            }
        }
        catch (IOException) when (_applicationStopping.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            closeOutcome = _applicationStopping.IsCancellationRequested
                ? "application_stopping"
                : "client_cancelled";
        }
        catch (ObjectDisposedException) when (_applicationStopping.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            closeOutcome = _applicationStopping.IsCancellationRequested
                ? "application_stopping"
                : "client_cancelled";
        }
        catch
        {
            closeOutcome = "error";
            throw;
        }
        finally
        {
            if (streamMetricActive)
            {
                _ = AgentDiagnostics.TryChangeJobEventStreamsActive(-1);
                _ = AgentDiagnostics.TryRecordJobEventStreamClosed(closeOutcome);
            }
        }
    }

    private async Task TryWriteEventStreamStoppingResponseAsync(CancellationToken cancellationToken)
    {
        try
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            Response.Headers.RetryAfter = _eventStreamRetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            Response.Headers.CacheControl = "no-store";
            await Response.WriteAsJsonAsync(new ProblemDetails
            {
                Type = "urn:coding-agent:problem:event-stream-stopping",
                Title = "Agent event stream service is stopping",
                Detail = "This API replica is draining. Reconnect to another ready replica after the advertised delay.",
                Status = StatusCodes.Status503ServiceUnavailable,
                Extensions =
                {
                    ["code"] = "event_stream_stopping",
                    ["retryable"] = true
                }
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (_applicationStopping.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            // Shutdown and client disconnect can race after HasStarted was observed. The 503 is best effort.
        }
        catch (IOException) when (_applicationStopping.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            // A disconnected response body must not turn an expected drain into an unhandled request failure.
        }
        catch (ObjectDisposedException) when (_applicationStopping.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            // Some hosts dispose the response stream while the application-stopping callback is draining requests.
        }
    }

    private bool TryResolveEventCursor(out long sequence, out string? error)
    {
        var hasAfter = Request.Query.TryGetValue("after", out var afterValues);
        var hasLastEventId = Request.Headers.TryGetValue("Last-Event-ID", out var lastEventIdValues);
        var afterSequence = 0L;
        var lastEventIdSequence = 0L;

        if (hasAfter &&
            !TryParseCanonicalEventCursor(afterValues, "after", out afterSequence, out error))
        {
            _ = AgentDiagnostics.TryRecordJobEventCursorResolution("invalid_after");
            sequence = 0;
            return false;
        }

        if (hasLastEventId &&
            !TryParseCanonicalEventCursor(lastEventIdValues, "Last-Event-ID", out lastEventIdSequence, out error))
        {
            _ = AgentDiagnostics.TryRecordJobEventCursorResolution("invalid_last_event_id");
            sequence = 0;
            return false;
        }

        if (hasAfter && hasLastEventId && afterSequence != lastEventIdSequence)
        {
            _ = AgentDiagnostics.TryRecordJobEventCursorResolution("conflict");
            sequence = 0;
            error = "after and Last-Event-ID must identify the same event sequence.";
            return false;
        }

        sequence = hasAfter
            ? afterSequence
            : hasLastEventId
                ? lastEventIdSequence
                : 0;
        var outcome = hasAfter
            ? hasLastEventId
                ? "matching_both"
                : "after"
            : hasLastEventId
                ? "last_event_id"
                : "missing";
        _ = AgentDiagnostics.TryRecordJobEventCursorResolution(outcome);
        error = null;
        return true;
    }

    private static bool TryParseCanonicalEventCursor(
        Microsoft.Extensions.Primitives.StringValues values,
        string sourceName,
        out long sequence,
        out string? error)
    {
        sequence = 0;
        var value = values.Count == 1 ? values[0] : null;
        var isCanonical = value is not null &&
            value.Length <= 19 &&
            (value == "0" ||
             (value.Length > 0 &&
              value[0] is >= '1' and <= '9' &&
              value.All(static character => character is >= '0' and <= '9')));
        if (!isCanonical ||
            !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out sequence))
        {
            sequence = 0;
            error = $"{sourceName} must contain exactly one canonical non-negative integer sequence.";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>取消排队中或正在执行的任务。</summary>
    [HttpPost("{jobId:guid}/cancel")]
    [ProducesResponseType<AgentRunJob>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<AgentRunJob>> Cancel(Guid jobId, CancellationToken cancellationToken)
    {
        var principal = GetPrincipal();
        if (!principal.HasAllScopes(AgentApiScope.JobsControl))
            return ScopeForbidden(AgentApiScope.JobsControl);

        try
        {
            var idempotencyKey = ReadMutationIdempotencyKey();

            var cancellation = await jobs.CancelAsync(
                jobId,
                idempotencyKey,
                principal.Owner,
                cancellationToken);
            Response.Headers["Idempotency-Replayed"] = cancellation.Replayed ? "true" : "false";
            Response.Headers["Cancellation-Disposition"] = cancellation.Disposition.ToString();
            return cancellation.Job is null ? NotFound() : Ok(cancellation.Job);
        }
        catch (AgentJobInvalidIdempotencyKeyException ex)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "无效的 Idempotency-Key",
                Detail = ex.Message,
                Status = StatusCodes.Status400BadRequest
            });
        }
        catch (AgentJobCancellationIdempotencyConflictException ex)
        {
            return Conflict(new ProblemDetails
            {
                Title = "Idempotency-Key 已用于不同取消请求",
                Detail = ex.Message,
                Status = StatusCodes.Status409Conflict
            });
        }
        catch (AgentJobCancellationConflictException ex)
        {
            return Conflict(new ProblemDetails
            {
                Title = "任务正在执行不可中断的审批决定",
                Detail = ex.Message,
                Status = StatusCodes.Status409Conflict
            });
        }
        catch (AgentJobCancellationIdempotencyUnavailableException ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
            {
                Title = "取消请求幂等存储不可用",
                Detail = ex.Message,
                Status = StatusCodes.Status503ServiceUnavailable
            });
        }
    }

    /// <summary>批准已完成隔离验证的任务；可只保留提交，也可受控 cherry-pick 到原始仓库。</summary>
    [HttpPost("{jobId:guid}/approve")]
    [ProducesResponseType<AgentRunJob>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<AgentRunJob>> Approve(
        Guid jobId,
        [FromBody] ApproveAgentJobRequest? request,
        CancellationToken cancellationToken)
    {
        var principal = GetPrincipal();
        if (!principal.HasAllScopes(AgentApiScope.JobsControl))
            return ScopeForbidden(AgentApiScope.JobsControl);

        try
        {
            var idempotencyKey = ReadMutationIdempotencyKey();
            var submission = await jobs.ApproveAsync(
                jobId,
                request?.IntegrationMode,
                idempotencyKey,
                principal.Owner,
                cancellationToken);
            Response.Headers["Idempotency-Replayed"] = submission.Replayed ? "true" : "false";
            var job = submission.Job;
            if (job is null) return NotFound();
            return job.IsTerminal
                ? Ok(job)
                : AcceptedAtAction(nameof(Get), new { jobId = job.JobId }, job);
        }
        catch (AgentJobInvalidIdempotencyKeyException ex)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "无效的 Idempotency-Key",
                Detail = ex.Message,
                Status = StatusCodes.Status400BadRequest
            });
        }
        catch (AgentJobDecisionIdempotencyConflictException ex)
        {
            return Conflict(new ProblemDetails
            {
                Title = "Idempotency-Key 已用于不同审批请求",
                Detail = ex.Message,
                Status = StatusCodes.Status409Conflict
            });
        }
        catch (AgentJobDecisionConflictException ex)
        {
            return Conflict(new ProblemDetails
            {
                Title = "任务已有不同审批决定",
                Detail = ex.Message,
                Status = StatusCodes.Status409Conflict
            });
        }
        catch (AgentJobDecisionIdempotencyUnavailableException ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
            {
                Title = "审批请求幂等存储不可用",
                Detail = ex.Message,
                Status = StatusCodes.Status503ServiceUnavailable
            });
        }
        catch (AgentJobFencingTokenExhaustedException ex)
        {
            return FencingTokenCapacityExhausted(ex);
        }
        catch (InvalidOperationException)
        {
            return Conflict(new ProblemDetails
            {
                Title = "任务当前无法批准",
                Detail = JobControlFailureDetail,
                Status = StatusCodes.Status409Conflict
            });
        }
    }

    /// <summary>拒绝待审批任务并清理隔离 Worktree，不修改原始仓库。</summary>
    [HttpPost("{jobId:guid}/reject")]
    [ProducesResponseType<AgentRunJob>(StatusCodes.Status200OK)]
    [ProducesResponseType<AgentRunJob>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<AgentRunJob>> Reject(Guid jobId, CancellationToken cancellationToken)
    {
        var principal = GetPrincipal();
        if (!principal.HasAllScopes(AgentApiScope.JobsControl))
            return ScopeForbidden(AgentApiScope.JobsControl);

        try
        {
            var idempotencyKey = ReadMutationIdempotencyKey();
            var submission = await jobs.RejectAsync(
                jobId,
                idempotencyKey,
                principal.Owner,
                cancellationToken);
            Response.Headers["Idempotency-Replayed"] = submission.Replayed ? "true" : "false";
            var job = submission.Job;
            if (job is null) return NotFound();
            return job.IsTerminal
                ? Ok(job)
                : AcceptedAtAction(nameof(Get), new { jobId = job.JobId }, job);
        }
        catch (AgentJobInvalidIdempotencyKeyException ex)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "无效的 Idempotency-Key",
                Detail = ex.Message,
                Status = StatusCodes.Status400BadRequest
            });
        }
        catch (AgentJobDecisionIdempotencyConflictException ex)
        {
            return Conflict(new ProblemDetails
            {
                Title = "Idempotency-Key 已用于不同审批请求",
                Detail = ex.Message,
                Status = StatusCodes.Status409Conflict
            });
        }
        catch (AgentJobDecisionConflictException ex)
        {
            return Conflict(new ProblemDetails
            {
                Title = "任务已有不同审批决定",
                Detail = ex.Message,
                Status = StatusCodes.Status409Conflict
            });
        }
        catch (AgentJobDecisionIdempotencyUnavailableException ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
            {
                Title = "审批请求幂等存储不可用",
                Detail = ex.Message,
                Status = StatusCodes.Status503ServiceUnavailable
            });
        }
        catch (AgentJobFencingTokenExhaustedException ex)
        {
            return FencingTokenCapacityExhausted(ex);
        }
        catch (InvalidOperationException)
        {
            return Conflict(new ProblemDetails
            {
                Title = "任务当前无法拒绝",
                Detail = JobControlFailureDetail,
                Status = StatusCodes.Status409Conflict
            });
        }
    }

    /// <summary>基于原始请求创建一个新的重试任务，并保留父任务关联。</summary>
    [HttpPost("{jobId:guid}/retry")]
    [EnableRateLimiting("job-submission")]
    [ProducesResponseType<AgentRunJob>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<AgentRunJob>> Retry(Guid jobId, CancellationToken cancellationToken)
    {
        var requiredScopes = AgentApiScope.JobsControl | AgentApiScope.JobsSubmit;
        var principal = GetPrincipal();
        if (!principal.HasAllScopes(requiredScopes))
            return ScopeForbidden(requiredScopes);

        try
        {
            await _submissionAdmissionGate.EnsureCanSubmitAsync(cancellationToken);
            var idempotencyKey = ReadMutationIdempotencyKey();
            var submission = await jobs.RetryAsync(
                jobId,
                idempotencyKey,
                principal.Owner,
                cancellationToken);
            if (submission is null) return NotFound();
            Response.Headers["Idempotency-Replayed"] = submission.Replayed ? "true" : "false";
            return AcceptedAtAction(nameof(Get), new { jobId = submission.Job.JobId }, submission.Job);
        }
        catch (AgentJobSubmissionUnavailableException ex)
        {
            return SubmissionUnavailable(ex.RetryAfter);
        }
        catch (AgentJobInvalidIdempotencyKeyException ex)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "无效的 Idempotency-Key",
                Detail = ex.Message,
                Status = StatusCodes.Status400BadRequest
            });
        }
        catch (AgentJobIdempotencyConflictException ex)
        {
            return Conflict(new ProblemDetails
            {
                Title = "Idempotency-Key 已用于不同任务提交",
                Detail = ex.Message,
                Status = StatusCodes.Status409Conflict
            });
        }
        catch (AgentJobRetryDeferredException ex)
        {
            Response.Headers.RetryAfter = ex.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
            {
                Type = "urn:coding-agent:problem:retry-deferred",
                Title = "Agent job retry is temporarily deferred",
                Detail = AgentJobRetryDeferredException.PublicDetail,
                Status = StatusCodes.Status503ServiceUnavailable,
                Extensions =
                {
                    ["code"] = AgentJobRetryDeferredException.FailureCode,
                    ["causeCode"] = ex.CauseCode,
                    ["retryAfterSeconds"] = ex.RetryAfterSeconds,
                    ["retryable"] = true,
                    ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(HttpContext)
                }
            });
        }
        catch (AgentJobRetrySuccessorExistsException)
        {
            return Conflict(new ProblemDetails
            {
                Type = "urn:coding-agent:problem:retry-successor-exists",
                Title = "Agent job retry successor already exists",
                Detail = AgentJobRetrySuccessorExistsException.PublicDetail,
                Status = StatusCodes.Status409Conflict,
                Extensions =
                {
                    ["code"] = AgentJobRetrySuccessorExistsException.FailureCode,
                    ["retryable"] = false,
                    ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(HttpContext)
                }
            });
        }
        catch (AgentJobRetryAttemptLimitReachedException ex)
        {
            return Conflict(new ProblemDetails
            {
                Type = "urn:coding-agent:problem:retry-attempt-limit",
                Title = "Agent job retry attempt limit reached",
                Detail = AgentJobRetryAttemptLimitReachedException.PublicDetail,
                Status = StatusCodes.Status409Conflict,
                Extensions =
                {
                    ["code"] = AgentJobRetryAttemptLimitReachedException.FailureCode,
                    ["maxAttemptsPerLineage"] = ex.MaxAttemptsPerLineage,
                    ["retryable"] = false,
                    ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(HttpContext)
                }
            });
        }
        catch (AgentJobQueueFullException ex)
        {
            Response.Headers.RetryAfter = "30";
            return StatusCode(StatusCodes.Status429TooManyRequests, new ProblemDetails
            {
                Title = "Agent 任务队列已满",
                Detail = ex.Message,
                Status = StatusCodes.Status429TooManyRequests
            });
        }
        catch (InvalidOperationException)
        {
            return Conflict(new ProblemDetails { Title = "任务当前不可重试", Detail = JobControlFailureDetail, Status = StatusCodes.Status409Conflict });
        }
    }

    private string? ReadMutationIdempotencyKey()
    {
        try
        {
            return PrincipalScopedIdempotency.ReadOptionalOrRequiredHeader(
                Request,
                apiOptions.RequireIdempotencyKeyForMutations);
        }
        catch (AgentApiInvalidIdempotencyKeyException exception)
        {
            throw new AgentJobInvalidIdempotencyKeyException(exception.Message);
        }
    }

    private AgentApiPrincipal GetPrincipal() =>
        credentialResolver?.GetAuthenticatedPrincipal(HttpContext) ?? AgentApiPrincipal.LocalDevelopment;

    private ObjectResult ScopeForbidden(AgentApiScope requiredScopes) =>
        StatusCode(StatusCodes.Status403Forbidden, CreateScopeProblem(requiredScopes));

    private async Task WriteScopeForbiddenAsync(
        AgentApiScope requiredScopes,
        CancellationToken cancellationToken)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        Response.ContentType = "application/problem+json";
        await Response.WriteAsJsonAsync(
            CreateScopeProblem(requiredScopes),
            options: null,
            contentType: "application/problem+json",
            cancellationToken: cancellationToken);
    }

    private ProblemDetails CreateScopeProblem(AgentApiScope requiredScopes) => new()
    {
        Type = "urn:coding-agent:problem:insufficient-scope",
        Title = "API credential has insufficient scope",
        Detail = "The authenticated API credential is not authorized for this operation.",
        Status = StatusCodes.Status403Forbidden,
        Extensions =
        {
            ["code"] = "insufficient_scope",
            ["requiredScopes"] = AgentApiOptions.AllScopes
                .Where(scope => (requiredScopes & scope) == scope)
                .Select(scope => scope.ToString())
                .ToArray(),
            ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(HttpContext)
        }
    };

    private ObjectResult FencingTokenCapacityExhausted(AgentJobFencingTokenExhaustedException exception) =>
        StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
        {
            Type = "urn:coding-agent:problem:fencing-token-capacity-exhausted",
            Title = "任务租约 fencing token 容量已耗尽",
            Detail = exception.Message,
            Status = StatusCodes.Status503ServiceUnavailable,
            Extensions =
            {
                ["code"] = "fencing_token_capacity_exhausted",
                ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(HttpContext)
            }
        });

    private ObjectResult SubmissionUnavailable(TimeSpan retryAfter)
    {
        Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
            .ToString(CultureInfo.InvariantCulture);
        return StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
        {
            Title = "Agent submissions are temporarily unavailable",
            Detail = "New submissions are not being accepted. Retry later.",
            Status = StatusCodes.Status503ServiceUnavailable
        });
    }
}

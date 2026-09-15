using System.Buffers;
using CodingAgent.Api.Configuration;
using CodingAgent.Application.Observability;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace CodingAgent.Api.Middleware;

/// <summary>
/// Enforces the application request-body byte limit before endpoint model binding. Kestrel/IIS/HTTP.sys
/// retain the same server-level ceiling; this layer provides deterministic ProblemDetails and also
/// covers test hosts and unknown-length request bodies without trusting Content-Length.
/// </summary>
public sealed class RequestBodyLimitMiddleware
{
    // Bound simultaneous buffering lifetimes, not arrival rate. Dedicated listeners do not
    // share permits with public traffic. There is deliberately no queue or per-caller map.
    private readonly SemaphoreSlim _publicBuffers = new(64, 64);
    private readonly SemaphoreSlim _managementBuffers = new(4, 4);
    private readonly SemaphoreSlim _operatorBuffers = new(8, 8);
    private readonly int? _managementPort;
    private readonly int? _operatorPort;
    private const string BufferCapacityReason = "buffer-capacity";
    private const string DeclaredTooLargeReason = "declared-too-large";
    private const string StreamedTooLargeReason = "streamed-too-large";
    private const string UnsupportedContentEncodingReason = "unsupported-content-encoding";
    private const string RequestBodyRateTimeoutReason = "request-body-rate-timeout";
    private const int ReadBufferSize = 16 * 1024;
    private const int MaximumMemoryThresholdBytes = 64 * 1024;
    private readonly RequestDelegate _next;
    private readonly long _maxRequestBodyBytes;
    private readonly ArrayPool<byte> _bufferPool;

    public RequestBodyLimitMiddleware(RequestDelegate next, AgentHttpTransportOptions options)
        : this(next, options, ArrayPool<byte>.Shared)
    {
    }

    // The application host resolves the dedicated-listener options through this constructor.
    public RequestBodyLimitMiddleware(
        RequestDelegate next,
        AgentHttpTransportOptions options,
        AgentManagementListenerOptions managementOptions,
        AgentOperatorListenerOptions operatorOptions)
        : this(next, options, ArrayPool<byte>.Shared, managementOptions, operatorOptions)
    {
    }

    internal RequestBodyLimitMiddleware(
        RequestDelegate next,
        AgentHttpTransportOptions options,
        ArrayPool<byte> bufferPool)
        : this(next, options, bufferPool, null, null)
    {
    }

    private RequestBodyLimitMiddleware(
        RequestDelegate next,
        AgentHttpTransportOptions options,
        ArrayPool<byte> bufferPool,
        AgentManagementListenerOptions? managementOptions,
        AgentOperatorListenerOptions? operatorOptions)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(bufferPool);
        _next = next;
        _maxRequestBodyBytes = options.MaxRequestBodyBytes;
        _bufferPool = new RequestBodyBufferPool(bufferPool);
        // Freeze the partition identity; later mutation cannot move an active capacity boundary.
        _managementPort = managementOptions is { Enabled: true } ? managementOptions.Port : null;
        _operatorPort = operatorOptions is { Enabled: true } ? operatorOptions.Port : null;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ApplyPerRequestServerLimit(context);

        if (HasUnsupportedContentEncoding(context.Request.Headers))
        {
            await RejectAsync(context, StatusCodes.Status415UnsupportedMediaType, UnsupportedContentEncodingReason);
            return;
        }

        if (!CanHaveBody(context))
        {
            // Propagating cancellation to body reads cannot guard the bodyless path.
            context.RequestAborted.ThrowIfCancellationRequested();
            await _next(context);
            return;
        }

        if (context.Request.ContentLength is long declaredLength && declaredLength > _maxRequestBodyBytes)
        {
            await RejectAsync(context, StatusCodes.Status413PayloadTooLarge, DeclaredTooLargeReason);
            return;
        }

        context.RequestAborted.ThrowIfCancellationRequested();
        var admission = context.Connection.LocalPort == _managementPort ? _managementBuffers
            : context.Connection.LocalPort == _operatorPort ? _operatorBuffers : _publicBuffers;
        if (!admission.Wait(0))
        {
            await RejectAsync(context, StatusCodes.Status503ServiceUnavailable, BufferCapacityReason);
            return;
        }

        try
        {
            context.RequestAborted.ThrowIfCancellationRequested();
            await BufferBodyAsync(context);
        }
        finally
        {
            // Keep ownership until the physical pre-read, endpoint and both buffer cleanups
            // settle. Cancellation alone must not admit replacement work over retained buffers.
            admission.Release();
        }
    }

    private async Task BufferBodyAsync(HttpContext context)
    {
        var originalBody = context.Request.Body;
        await using var limitedBody = new RequestBodyCountingStream(originalBody, _maxRequestBodyBytes);
        await using var bufferedBody = new FileBufferingReadStream(
            limitedBody,
            memoryThreshold: (int)Math.Min(_maxRequestBodyBytes, MaximumMemoryThresholdBytes),
            bufferLimit: _maxRequestBodyBytes,
            tempFileDirectoryAccessor: ResolveTempDirectory,
            bytePool: _bufferPool);
        context.Request.Body = bufferedBody;

        byte[]? buffer = null;
        var bodyReadCompleted = false;
        try
        {
            buffer = _bufferPool.Rent(ReadBufferSize);
            while (await bufferedBody.ReadAsync(buffer.AsMemory(0, ReadBufferSize), context.RequestAborted) != 0)
            {
            }

            bufferedBody.Position = 0;
            bodyReadCompleted = true;
            // Successful EOF does not prove that a custom stream honored cancellation.
            context.RequestAborted.ThrowIfCancellationRequested();
            await _next(context);
        }
        catch (BadHttpRequestException exception) when (
            !bodyReadCompleted && exception.StatusCode == StatusCodes.Status400BadRequest)
        {
            if (context.Response.HasStarted)
                throw;

            // Classify only the transport pre-read, never a downstream endpoint failure.
            // Parser messages can contain request data; expose a fixed response instead.
            await RejectAsync(context, StatusCodes.Status400BadRequest, reason: null);
        }
        catch (RequestBodyTooLargeException)
        {
            if (context.Response.HasStarted)
                throw;

            await RejectAsync(context, StatusCodes.Status413PayloadTooLarge, StreamedTooLargeReason);
        }
        catch (BadHttpRequestException exception) when (
            !bodyReadCompleted && exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            if (context.Response.HasStarted)
                throw;

            await RejectAsync(context, StatusCodes.Status413PayloadTooLarge, StreamedTooLargeReason);
        }
        catch (BadHttpRequestException exception) when (
            !bodyReadCompleted && exception.StatusCode == StatusCodes.Status408RequestTimeout)
        {
            if (context.Response.HasStarted)
                throw;

            // Kestrel surfaces minimum-data-rate expiry while this middleware is pre-reading the body.
            // Do not let the generic exception handler turn a client transport timeout into a 500.
            await RejectAsync(
                context,
                StatusCodes.Status408RequestTimeout,
                RequestBodyRateTimeoutReason,
                CancellationToken.None);
        }
        finally
        {
            try
            {
                if (buffer is not null)
                    _bufferPool.Return(buffer);
            }
            finally
            {
                // Restore even when rental or return fails. The outer await-using still
                // owns and disposes the framework buffer (and any temporary file).
                context.Request.Body = originalBody;
            }
        }
    }

    private void ApplyPerRequestServerLimit(HttpContext context)
    {
        var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is null || feature.IsReadOnly)
            return;

        if (feature.MaxRequestBodySize is null || feature.MaxRequestBodySize > _maxRequestBodyBytes)
            feature.MaxRequestBodySize = _maxRequestBodyBytes;
    }

    private static string ResolveTempDirectory() =>
        Environment.GetEnvironmentVariable("ASPNETCORE_TEMP") is { Length: > 0 } configured
            ? configured
            : Path.GetTempPath();

    private static bool CanHaveBody(HttpContext context)
    {
        var detection = context.Features.Get<IHttpRequestBodyDetectionFeature>();
        if (detection is not null)
            return detection.CanHaveBody;

        return context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding");
    }

    private static bool HasUnsupportedContentEncoding(IHeaderDictionary headers)
    {
        if (!headers.TryGetValue("Content-Encoding", out var values))
            return false;

        return values.Count != 1 ||
               values[0] is not { } value ||
               !string.Equals(value, "identity", StringComparison.OrdinalIgnoreCase);
    }

    private Task RejectAsync(HttpContext context, int statusCode, string? reason) =>
        RejectAsync(context, statusCode, reason, context.RequestAborted);

    private async Task RejectAsync(
        HttpContext context,
        int statusCode,
        string? reason,
        CancellationToken cancellationToken)
    {
        if (reason is not null)
            _ = AgentDiagnostics.TryRecordHttpRequestBodyRejection(reason);
        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/problem+json";
        if (statusCode == StatusCodes.Status503ServiceUnavailable)
            context.Response.Headers.RetryAfter = "1";

        var problem = statusCode switch
        {
            StatusCodes.Status503ServiceUnavailable => new ProblemDetails
            {
                Status = statusCode,
                Title = "Request body buffering is busy",
                Detail = "The listener's request body buffer capacity is in use. Retry later.",
                Extensions =
                {
                    ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(context)
                }
            },
            StatusCodes.Status400BadRequest => new ProblemDetails
            {
                Status = statusCode,
                Title = "Malformed request body",
                Detail = "The request body has invalid HTTP framing.",
                Extensions =
                {
                    ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(context)
                }
            },
            StatusCodes.Status413PayloadTooLarge => new ProblemDetails
            {
                Status = statusCode,
                Title = "Request body too large",
                Detail = "The request body exceeds the configured transport limit.",
                Extensions =
                {
                    ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(context),
                    ["maxRequestBodyBytes"] = _maxRequestBodyBytes
                }
            },
            StatusCodes.Status408RequestTimeout => new ProblemDetails
            {
                Status = statusCode,
                Title = "Request body timeout",
                Detail = "The request body did not meet the configured minimum data rate.",
                Extensions =
                {
                    ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(context)
                }
            },
            StatusCodes.Status415UnsupportedMediaType => new ProblemDetails
            {
                Status = statusCode,
                Title = "Unsupported request content encoding",
                Detail = "Request content encoding must be absent or identity.",
                Extensions =
                {
                    ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(context)
                }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(statusCode), statusCode, null)
        };

        await context.Response.WriteAsJsonAsync(
            problem,
            options: null,
            contentType: "application/problem+json",
            cancellationToken: cancellationToken);
    }

    private sealed class RequestBodyCountingStream(Stream inner, long limit) : Stream
    {
        private long _bytesRead;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Count(inner.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer, cancellationToken));

        public override async Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            Count(await inner.ReadAsync(buffer, offset, count, cancellationToken));

        private int Count(int read)
        {
            if (read <= 0)
                return read;

            if (_bytesRead > limit - read)
                throw new RequestBodyTooLargeException();

            _bytesRead += read;
            return read;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            // The ASP.NET host owns the original request stream. This wrapper must not dispose it.
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            GC.SuppressFinalize(this);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RequestBodyTooLargeException : Exception;
}

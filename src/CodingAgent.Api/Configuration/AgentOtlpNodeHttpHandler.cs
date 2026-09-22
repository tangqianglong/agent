using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodingAgent.Api.Configuration;

/// <summary>
/// Windows-only OTLP transport that delegates TLS to a pinned Node/OpenSSL helper so the
/// configured client presentation chain can be sent without publishing issuers to Windows
/// certificate stores. One handler binds to the authority of its first admitted request.
/// </summary>
internal sealed class AgentOtlpNodeHttpHandler : HttpMessageHandler
{
    private const int MaximumFrameBytes = 8 * 1024 * 1024;
    private const int MaximumBodyBytes = 4 * 1024 * 1024;
    private const int MaximumResponseBytes = 1024 * 1024;
    private const int MaximumHeaderBytes = 64 * 1024;
    private const int MaximumNodeBytes = 128 * 1024 * 1024;
    private const int MaximumWorkerBytes = 64 * 1024;
    private const string NodeSha256 = "5c976096e04e5c2c1f091938926234cc9fbebfe9787ddd149351b3b0ecc707b5";
    private const string WorkerSha256 = "057a49546424fbffe1b05f4f79fb531d63e112739b02edce25ab287c6df3a4e4";
    private static readonly byte[] InitializationMagic = "CAOTLP01"u8.ToArray();
    private static readonly TimeSpan CancellationControlTimeout = TimeSpan.FromSeconds(2);

    private readonly string _nodePath;
    private readonly string _workerPath;
    private readonly string _scratchPath;
    // Handler-owned copies prevent caller mutation and are scrubbed after the first startup attempt or disposal.
    private byte[]? _caPem;
    private byte[]? _clientCertificatePem;
    private byte[]? _clientKeyPem;
    private readonly TimeSpan _requestTimeout;
    private readonly SemaphoreSlim _startupGate = new(1, 1);
    private WorkerSession? _session;
    private string? _origin;
    private int _disposed;

    internal AgentOtlpNodeHttpHandler(
        string nodePath,
        string workerPath,
        string scratchPath,
        ReadOnlyMemory<byte> caPem,
        ReadOnlyMemory<byte> clientCertificatePem,
        ReadOnlyMemory<byte> clientKeyPem,
        TimeSpan requestTimeout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(scratchPath);
        if (caPem.IsEmpty || clientCertificatePem.IsEmpty || clientKeyPem.IsEmpty)
            throw new ArgumentException("The OTLP helper requires complete TLS material.");
        if (requestTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));

        _nodePath = Path.GetFullPath(nodePath);
        _workerPath = Path.GetFullPath(workerPath);
        _scratchPath = Path.GetFullPath(scratchPath);
        _requestTimeout = requestTimeout;

        byte[]? ownedCaPem = null;
        byte[]? ownedClientCertificatePem = null;
        byte[]? ownedClientKeyPem = null;
        try
        {
            ownedCaPem = caPem.ToArray();
            ownedClientCertificatePem = clientCertificatePem.ToArray();
            ownedClientKeyPem = clientKeyPem.ToArray();
            _caPem = ownedCaPem;
            _clientCertificatePem = ownedClientCertificatePem;
            _clientKeyPem = ownedClientKeyPem;
        }
        catch
        {
            ZeroTlsMaterial(ownedClientKeyPem);
            ZeroTlsMaterial(ownedClientCertificatePem);
            ZeroTlsMaterial(ownedCaPem);
            throw;
        }
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
        SendCoreAsync(request, cancellationToken).GetAwaiter().GetResult();

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken) =>
        SendCoreAsync(request, cancellationToken);

    private async Task<HttpResponseMessage> SendCoreAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var uri = ValidateRequest(request);
        var authority = uri.GetLeftPart(UriPartial.Authority);
        var session = await GetSessionAsync(authority, cancellationToken).ConfigureAwait(false);
        return await session.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<WorkerSession> GetSessionAsync(string authority, CancellationToken cancellationToken)
    {
        var existing = Volatile.Read(ref _session);
        if (existing is not null)
        {
            RequireSameOrigin(authority);
            return existing;
        }

        await _startupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_session is not null)
            {
                RequireSameOrigin(authority);
                return _session;
            }

            if (_origin is not null && !string.Equals(_origin, authority, StringComparison.Ordinal))
                throw new HttpRequestException("Configured OTLP mutual TLS transport is bound to a different authority.");

            _origin = authority;
            var caPem = Volatile.Read(ref _caPem)
                ?? throw new ObjectDisposedException(nameof(AgentOtlpNodeHttpHandler));
            var clientCertificatePem = Volatile.Read(ref _clientCertificatePem)
                ?? throw new ObjectDisposedException(nameof(AgentOtlpNodeHttpHandler));
            var clientKeyPem = Volatile.Read(ref _clientKeyPem)
                ?? throw new ObjectDisposedException(nameof(AgentOtlpNodeHttpHandler));
            var created = await WorkerSession.CreateAsync(
                _nodePath,
                _workerPath,
                _scratchPath,
                new Uri(authority + "/", UriKind.Absolute),
                caPem,
                clientCertificatePem,
                clientKeyPem,
                _requestTimeout,
                cancellationToken).ConfigureAwait(false);
            if (Interlocked.CompareExchange(ref _session, created, null) is not null)
            {
                created.Dispose();
                throw new InvalidOperationException("OTLP helper session publication failed.");
            }
            if (Volatile.Read(ref _disposed) != 0)
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _session, null, created), created))
                    created.Dispose();
                throw new ObjectDisposedException(nameof(AgentOtlpNodeHttpHandler));
            }
            return created;
        }
        catch
        {
            // A failed startup permanently poisons this handler. A new HttpClient must re-read
            // and revalidate both TLS material and helper identities. This exchange also closes
            // the dispose-during-startup publication race.
            Interlocked.Exchange(ref _disposed, 1);
            Interlocked.Exchange(ref _session, null)?.Dispose();
            throw;
        }
        finally
        {
            try
            {
                // The session has consumed its own bounded initialization frame; retain no handler copy.
                ClearTlsMaterial();
            }
            finally
            {
                _startupGate.Release();
            }
        }
    }

    private void RequireSameOrigin(string authority)
    {
        if (!string.Equals(_origin, authority, StringComparison.Ordinal))
            throw new HttpRequestException("Configured OTLP mutual TLS transport is bound to a different authority.");
    }

    private static Uri ValidateRequest(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RequestUri is not { IsAbsoluteUri: true } uri || uri.Scheme != Uri.UriSchemeHttps)
            throw new HttpRequestException("Configured OTLP mutual TLS transport requires an absolute HTTPS request URI.");
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) || request.Headers.Contains("Host"))
        {
            throw new HttpRequestException(
                "Configured OTLP mutual TLS transport forbids URI user information, query, fragment, and explicit Host headers.");
        }
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Post)
            throw new HttpRequestException("Configured OTLP mutual TLS transport rejected the HTTP method.");
        if (request.Version != HttpVersion.Version11 && request.Version != HttpVersion.Version20)
            throw new HttpRequestException("Configured OTLP mutual TLS transport rejected the HTTP version.");
        if (request.VersionPolicy != HttpVersionPolicy.RequestVersionExact &&
            !(request.Version == HttpVersion.Version11 && request.VersionPolicy == HttpVersionPolicy.RequestVersionOrLower))
        {
            throw new HttpRequestException("Configured OTLP mutual TLS transport rejected the HTTP version policy.");
        }
        return uri;
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing)
            {
                Interlocked.Exchange(ref _disposed, 1);
                try
                {
                    Interlocked.Exchange(ref _session, null)?.Dispose();
                }
                finally
                {
                    ClearTlsMaterial();
                }
            }
        }
        finally
        {
            base.Dispose(disposing);
        }
    }

    private void ClearTlsMaterial()
    {
        try
        {
            ClearTlsMaterial(ref _clientKeyPem);
        }
        finally
        {
            try
            {
                ClearTlsMaterial(ref _clientCertificatePem);
            }
            finally
            {
                ClearTlsMaterial(ref _caPem);
            }
        }
    }

    private static void ClearTlsMaterial(ref byte[]? material)
    {
        ZeroTlsMaterial(Interlocked.Exchange(ref material, null));
    }

    private static void ZeroTlsMaterial(byte[]? material)
    {
        if (material is not null)
            CryptographicOperations.ZeroMemory(material);
    }

    internal static async Task<byte[]> ReadRequestBodyAsync(
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        if (content is null)
            return [];
        if (content.Headers.ContentLength > MaximumBodyBytes)
            throw new HttpRequestException("OTLP helper request body exceeded the configured bound.");

        // HttpContent owns the stream returned by ReadAsStreamAsync. A handler may consume it,
        // but must not dispose caller-owned request content as a side effect of sending it.
        var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
            {
                if (output.Length + count > MaximumBodyBytes)
                    throw new HttpRequestException("OTLP helper request body exceeded the configured bound.");
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    internal static void ClearSensitiveFrameBuffer(MemoryStream buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        var length = checked((int)buffer.Length);
        if (length != 0)
        {
            if (!buffer.TryGetBuffer(out var segment))
                throw new InvalidOperationException("Sensitive OTLP frame buffer is not exposable.");
            CryptographicOperations.ZeroMemory(segment.AsSpan(0, length));
        }
        buffer.SetLength(0);
        buffer.Position = 0;
    }

    private sealed class WorkerSession : IDisposable
    {
        private readonly Process _process;
        private readonly Uri _origin;
        private readonly TimeSpan _requestTimeout;
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly SemaphoreSlim _slots = new(8, 8);
        private readonly ConcurrentDictionary<long, AgentOtlpPendingResponse> _pending = new();
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _lifetime = new();
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _lifecycle = new();
        private readonly Task _reader;
        private readonly Task _stderr;
        private Task? _cleanup;
        private int _activeOperations;
        private int _stopped;
        private readonly AgentOtlpRequestIdSequence _requestIds = new();

        private WorkerSession(Process process, Uri origin, TimeSpan requestTimeout)
        {
            _process = process;
            _origin = origin;
            _requestTimeout = requestTimeout;
            _reader = ReadFramesAsync();
            _stderr = DrainErrorAsync();
        }

        internal static async Task<WorkerSession> CreateAsync(
            string nodePath,
            string workerPath,
            string scratchPath,
            Uri origin,
            ReadOnlyMemory<byte> caPem,
            ReadOnlyMemory<byte> clientCertificatePem,
            ReadOnlyMemory<byte> clientKeyPem,
            TimeSpan requestTimeout,
            CancellationToken cancellationToken)
        {
            ValidateRuntimeDirectory(scratchPath);
            VerifyPinnedFile(nodePath, MaximumNodeBytes, NodeSha256);
            VerifyPinnedFile(workerPath, MaximumWorkerBytes, WorkerSha256);

            var start = new ProcessStartInfo(nodePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(workerPath)!
            };
            start.Environment.Clear();
            foreach (var name in new[] { "SystemRoot", "WINDIR" })
            {
                if (Environment.GetEnvironmentVariable(name) is { } value)
                    start.Environment[name] = value;
            }
            start.Environment["TEMP"] = scratchPath;
            start.Environment["TMP"] = scratchPath;
            start.ArgumentList.Add(workerPath);

            var process = Process.Start(start) ?? throw new HttpRequestException("OTLP helper process did not start.");
            var session = new WorkerSession(process, origin, requestTimeout);
            try
            {
                // Recheck after process creation and before releasing private-key bytes. This is
                // a mutation detector, not a claim of hostile same-token race resistance.
                VerifyPinnedFile(nodePath, MaximumNodeBytes, NodeSha256);
                VerifyPinnedFile(workerPath, MaximumWorkerBytes, WorkerSha256);

                using var startup = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    session._lifetime.Token);
                startup.CancelAfter(TimeSpan.FromSeconds(10));
                await session.WriteInitializationAsync(
                    caPem,
                    clientCertificatePem,
                    clientKeyPem,
                    startup.Token).ConfigureAwait(false);
                await session._ready.Task.WaitAsync(startup.Token).ConfigureAwait(false);
                startup.Token.ThrowIfCancellationRequested();
                return session;
            }
            catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
            {
                session.Dispose();
                throw new TimeoutException("OTLP helper startup timed out.", error);
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }

        internal Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            lock (_lifecycle)
            {
                if (_stopped != 0 || _cleanup is not null)
                    throw new HttpRequestException("OTLP helper is unavailable.");
                _activeOperations++;
            }
            return SendAndReleaseAsync(request, cancellationToken);
        }

        private async Task<HttpResponseMessage> SendAndReleaseAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            try
            {
                return await SendCoreAsync(request, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (_lifecycle)
                {
                    if (--_activeOperations == 0 && _stopped != 0)
                        _drained.TrySetResult();
                }
            }
        }

        private async Task<HttpResponseMessage> SendCoreAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (!string.Equals(uri.GetLeftPart(UriPartial.Authority), _origin.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal))
                throw new HttpRequestException("Configured OTLP mutual TLS transport is bound to a different authority.");

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            linked.CancelAfter(_requestTimeout);
            await _slots.WaitAsync(linked.Token).ConfigureAwait(false);
            long id = 0;
            byte[]? body = null;
            AgentOtlpPendingResponse? completion = null;
            var registered = false;
            try
            {
                body = await ReadRequestBodyAsync(request.Content, linked.Token).ConfigureAwait(false);
                var headers = SerializeHeaders(request);
                id = _requestIds.Next();
                completion = new AgentOtlpPendingResponse();
                if (!_pending.TryAdd(id, completion))
                    throw new HttpRequestException("OTLP helper request identity collision.");
                registered = true;

                await WriteBytesAsync(
                    () => CreateRequestFrame(id, uri, request.Method, request.Version, headers, body),
                    appendNewline: true,
                    linked.Token).ConfigureAwait(false);

                AgentOtlpSensitiveJsonFrame frame;
                try
                {
                    frame = await completion.Task.WaitAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (Volatile.Read(ref _stopped) == 0)
                    {
                        using var cancellationControl = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                        cancellationControl.CancelAfter(CancellationControlTimeout);
                        try
                        {
                            await WriteJsonAsync(
                                new { kind = "cancel", id },
                                cancellationControl.Token).ConfigureAwait(false);
                            using var cancelledFrame = await completion.Task
                                .WaitAsync(cancellationControl.Token)
                                .ConfigureAwait(false);
                        }
                        catch
                        {
                            // A blocked or malformed control channel cannot be reused safely: fail closed
                            // instead of allowing caller cancellation to wait indefinitely.
                            BreakWorker();
                        }
                    }
                    throw;
                }

                using (frame)
                {
                    try
                    {
                        return CreateResponse(frame.RootElement, request);
                    }
                    catch (Exception error) when (
                        error is JsonException or InvalidOperationException or KeyNotFoundException or
                        FormatException or WorkerProtocolException)
                    {
                        BreakWorker();
                        var message = error is WorkerProtocolException
                            ? error.Message
                            : "OTLP helper returned an invalid response frame.";
                        throw new HttpRequestException(message, error);
                    }
                }
            }
            finally
            {
                if (body is not null)
                    CryptographicOperations.ZeroMemory(body);
                if (registered && id != 0 && _pending.TryRemove(id, out var pending))
                    pending.Dispose();
                else
                    completion?.Dispose();
                _slots.Release();
            }
        }

        private static HttpResponseMessage CreateResponse(JsonElement frame, HttpRequestMessage request)
        {
            var errorElement = frame.GetProperty("error");
            if (errorElement.ValueKind != JsonValueKind.Null)
            {
                if (errorElement.ValueKind != JsonValueKind.String)
                    throw new WorkerProtocolException("OTLP helper returned invalid error metadata.");
                var workerError = NormalizeWorkerError(errorElement.GetString());
                var workerDiagnostic = NormalizeWorkerDiagnostic(frame);
                if (workerError == "unrecognized-error" || workerDiagnostic == "invalid")
                    throw new WorkerProtocolException("OTLP helper returned invalid error metadata.");
                throw new HttpRequestException(
                    $"OTLP helper rejected the request ({workerError}; diagnostic={workerDiagnostic}).");
            }

            var status = frame.GetProperty("status").GetInt32();
            var expectedProtocol = request.Version.Major == 2 ? "h2" : "http/1.1";
            if (status is < 100 or > 599 || frame.GetProperty("protocol").GetString() != expectedProtocol)
                throw new WorkerProtocolException("OTLP helper returned invalid response metadata.");
            var responseBody = frame.GetProperty("body").GetBytesFromBase64();
            var response = new HttpResponseMessage((HttpStatusCode)status)
            {
                Version = request.Version,
                RequestMessage = request,
                Content = CreateResponseContent(responseBody)
            };
            try
            {
                AddHeaders(frame.GetProperty("headers"), response, trailers: false);
                AddHeaders(frame.GetProperty("trailers"), response, trailers: true);
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        private static List<string[]> SerializeHeaders(HttpRequestMessage request)
        {
            var headers = new List<string[]>();
            foreach (var header in request.Headers.Concat(request.Content?.Headers.AsEnumerable() ?? []))
                headers.Add([header.Key, string.Join(", ", header.Value)]);
            var encoded = JsonSerializer.SerializeToUtf8Bytes(headers);
            try
            {
                if (headers.Count > 128 || encoded.Length > MaximumHeaderBytes)
                    throw new HttpRequestException("OTLP helper request headers exceeded the configured bound.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(encoded);
            }
            return headers;
        }

        private static void AddHeaders(JsonElement headers, HttpResponseMessage response, bool trailers)
        {
            if (headers.GetRawText().Length > MaximumHeaderBytes)
                throw new WorkerProtocolException("OTLP helper response headers exceeded the configured bound.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in headers.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    throw new WorkerProtocolException(
                        trailers
                            ? "OTLP helper returned invalid trailers."
                            : "OTLP helper returned invalid headers.");
                }

                var values = property.Value.EnumerateArray()
                    .Select(value => value.GetString() ?? throw new JsonException())
                    .ToArray();
                if (trailers)
                {
                    if (!response.TrailingHeaders.TryAddWithoutValidation(property.Name, values))
                        throw new WorkerProtocolException("OTLP helper returned invalid trailers.");
                }
                else if (!response.Headers.TryAddWithoutValidation(property.Name, values) &&
                         !response.Content.Headers.TryAddWithoutValidation(property.Name, values))
                {
                    throw new WorkerProtocolException("OTLP helper returned invalid headers.");
                }
            }
        }

        private async Task WriteInitializationAsync(
            ReadOnlyMemory<byte> caPem,
            ReadOnlyMemory<byte> clientCertificatePem,
            ReadOnlyMemory<byte> clientKeyPem,
            CancellationToken cancellationToken)
        {
            await WriteBytesAsync(
                () => CreateInitializationFrame(_origin, caPem.Span, clientCertificatePem.Span, clientKeyPem.Span),
                appendNewline: false,
                cancellationToken).ConfigureAwait(false);
        }

        private Task WriteJsonAsync(object frame, CancellationToken cancellationToken) =>
            WriteBytesAsync(
                () => JsonSerializer.SerializeToUtf8Bytes(frame),
                appendNewline: true,
                cancellationToken);

        private async Task WriteBytesAsync(
            Func<byte[]> serialize,
            bool appendNewline,
            CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            await _writeGate.WaitAsync(linked.Token).ConfigureAwait(false);
            byte[]? bytes = null;
            var ioStarted = false;
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                bytes = serialize();
                if (bytes.Length > MaximumFrameBytes)
                    throw new HttpRequestException("OTLP helper IPC frame exceeded the configured bound.");
                linked.Token.ThrowIfCancellationRequested();
                ioStarted = true;
                await _process.StandardInput.BaseStream.WriteAsync(bytes, linked.Token).ConfigureAwait(false);
                if (appendNewline)
                    await _process.StandardInput.BaseStream.WriteAsync("\n"u8.ToArray(), linked.Token).ConfigureAwait(false);
                await _process.StandardInput.BaseStream.FlushAsync(linked.Token).ConfigureAwait(false);
            }
            catch (Exception) when (ioStarted)
            {
                BreakWorker();
                throw;
            }
            finally
            {
                if (bytes is not null)
                    CryptographicOperations.ZeroMemory(bytes);
                _writeGate.Release();
            }
        }

        private async Task ReadFramesAsync()
        {
            var buffer = new byte[8192];
            using var line = new MemoryStream();
            try
            {
                int count;
                while ((count = await _process.StandardOutput.BaseStream.ReadAsync(buffer, _lifetime.Token).ConfigureAwait(false)) != 0)
                {
                    try
                    {
                        for (var index = 0; index < count; index++)
                        {
                            if (buffer[index] != (byte)'\n')
                            {
                                if (line.Length == MaximumFrameBytes)
                                    throw new JsonException();
                                line.WriteByte(buffer[index]);
                                continue;
                            }

                            AgentOtlpSensitiveJsonFrame? ownedFrame = null;
                            try
                            {
                                ownedFrame = AgentOtlpSensitiveJsonFrame.Parse(line.ToArray());
                                ClearSensitiveFrameBuffer(line);
                                var frame = ownedFrame.RootElement;
                                var names = frame.EnumerateObject().Select(property => property.Name).ToArray();
                                if (names.Length != names.Distinct(StringComparer.Ordinal).Count())
                                    throw new JsonException();
                                var kind = frame.GetProperty("kind").GetString();
                                if (kind == "ready")
                                {
                                    if (frame.GetProperty("schemaVersion").GetInt32() != 2 || !_ready.TrySetResult())
                                        throw new JsonException();
                                }
                                else if (kind == "response" &&
                                         _pending.TryGetValue(frame.GetProperty("id").GetInt64(), out var waiting))
                                {
                                    if (!waiting.TrySetResult(ownedFrame))
                                        throw new JsonException();
                                    ownedFrame = null;
                                }
                                else
                                {
                                    throw new JsonException();
                                }
                            }
                            finally
                            {
                                ownedFrame?.Dispose();
                            }
                        }
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(buffer.AsSpan(0, count));
                    }
                }
            }
            catch (Exception error) when (
                error is IOException or OperationCanceledException or JsonException or
                InvalidOperationException or KeyNotFoundException)
            {
            }
            finally
            {
                try
                {
                    ClearSensitiveFrameBuffer(line);
                }
                finally
                {
                    try
                    {
                        CryptographicOperations.ZeroMemory(buffer);
                    }
                    finally
                    {
                        BreakWorker();
                    }
                }
            }
        }

        private async Task DrainErrorAsync()
        {
            try
            {
                var buffer = new byte[1024];
                var total = 0;
                int count;
                while ((count = await _process.StandardError.BaseStream.ReadAsync(buffer, _lifetime.Token).ConfigureAwait(false)) != 0)
                {
                    if ((total += count) > 8192)
                    {
                        BreakWorker();
                        return;
                    }
                    CryptographicOperations.ZeroMemory(buffer.AsSpan(0, count));
                }
            }
            catch (Exception error) when (
                error is IOException or OperationCanceledException or InvalidOperationException)
            {
            }
        }

        private void BreakWorker()
        {
            lock (_lifecycle)
            {
                if (_stopped != 0)
                    return;
                _stopped = 1;
                if (_activeOperations == 0)
                    _drained.TrySetResult();
            }

            _ready.TrySetException(new HttpRequestException("OTLP helper is unavailable."));
            foreach (var completion in _pending.Values)
                completion.TrySetException(new HttpRequestException("OTLP helper is unavailable."));
            _lifetime.Cancel();
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }

        private async Task CleanupAsync()
        {
            BreakWorker();
            await Task.WhenAll(_reader, _stderr, _drained.Task).ConfigureAwait(false);
            try
            {
                await _process.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
            }
            _process.StandardInput.Dispose();
            _process.StandardOutput.Dispose();
            _process.StandardError.Dispose();
            _process.Dispose();
            _lifetime.Dispose();
            _writeGate.Dispose();
            _slots.Dispose();
        }

        public void Dispose()
        {
            Task cleanup;
            lock (_lifecycle)
                cleanup = _cleanup ??= Task.Run(CleanupAsync);
            try
            {
                cleanup.Wait(TimeSpan.FromSeconds(10));
            }
            catch (AggregateException)
            {
            }
        }
    }

    private sealed class WorkerProtocolException(string message) : Exception(message);

    internal static byte[] CreateRequestFrame(
        long id,
        Uri uri,
        HttpMethod method,
        Version version,
        IReadOnlyList<string[]> headers,
        byte[] body)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(body);

        // Keep request content as mutable binary until System.Text.Json writes base64 directly
        // into the bounded frame. Avoid an immutable base64 string that cannot be scrubbed.
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            kind = "request",
            id,
            uri = uri.AbsoluteUri,
            method = method.Method,
            protocol = version.Major == 2 ? "h2" : "http/1.1",
            headers,
            body
        });
    }

    internal static HttpContent CreateResponseContent(byte[] responseBody)
    {
        ArgumentNullException.ThrowIfNull(responseBody);
        if (responseBody.Length > MaximumResponseBytes)
        {
            CryptographicOperations.ZeroMemory(responseBody);
            throw new WorkerProtocolException("OTLP helper response exceeded the configured bound.");
        }

        try
        {
            return new AgentOtlpSensitiveByteArrayContent(responseBody);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(responseBody);
            throw;
        }
    }

    private static string NormalizeWorkerDiagnostic(JsonElement frame)
    {
        if (!frame.TryGetProperty("diagnostic", out var diagnostic) ||
            diagnostic.ValueKind == JsonValueKind.Null)
        {
            return "none";
        }

        if (diagnostic.ValueKind != JsonValueKind.String)
            return "invalid";
        var value = diagnostic.GetString();
        if (value is null or { Length: 0 or > 64 } ||
            value.Any(character => character is not (>= 'A' and <= 'Z') and not (>= '0' and <= '9') and not '_'))
        {
            return "invalid";
        }

        return value;
    }
    private static string NormalizeWorkerError(string? value) => value switch
    {
        "shutdown" or "policy" or "timeout" or "response_limit" or "invalid_response" or
        "cancelled" or "request_failed" or "aborted" or "response_failed" or "transport_failed" or
        "tls_hostname_validation" or "tls_server_validation" or "tls_handshake" or "connection_failed" => value,
        _ => "unrecognized-error"
    };

    private static byte[] CreateInitializationFrame(
        Uri origin,
        ReadOnlySpan<byte> caPem,
        ReadOnlySpan<byte> clientCertificatePem,
        ReadOnlySpan<byte> clientKeyPem)
    {
        var originBytes = Encoding.UTF8.GetBytes(origin.GetLeftPart(UriPartial.Authority) + "/");
        try
        {
            var total = checked(24 + originBytes.Length + caPem.Length + clientCertificatePem.Length + clientKeyPem.Length);
            if (originBytes.Length is < 1 or > 2048 || caPem.Length is < 1 or > 131072 ||
                clientCertificatePem.Length is < 1 or > 131072 || clientKeyPem.Length is < 1 or > 131072 ||
                total > MaximumFrameBytes)
            {
                throw new HttpRequestException("OTLP helper initialization material exceeded the configured bound.");
            }

            var frame = GC.AllocateUninitializedArray<byte>(total, pinned: true);
            InitializationMagic.CopyTo(frame, 0);
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8, 4), originBytes.Length);
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(12, 4), caPem.Length);
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(16, 4), clientCertificatePem.Length);
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(20, 4), clientKeyPem.Length);
            var offset = 24;
            originBytes.CopyTo(frame, offset);
            offset += originBytes.Length;
            caPem.CopyTo(frame.AsSpan(offset));
            offset += caPem.Length;
            clientCertificatePem.CopyTo(frame.AsSpan(offset));
            offset += clientCertificatePem.Length;
            clientKeyPem.CopyTo(frame.AsSpan(offset));
            return frame;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(originBytes);
        }
    }

    private static void VerifyPinnedFile(string path, int maximumBytes, string expectedSha256)
    {
        var bytes = AgentOtlpTlsMaterialFileReader.ReadStableBytes(path, maximumBytes, pinned: false);
        try
        {
            var actual = SHA256.HashData(bytes);
            var expected = Convert.FromHexString(expectedSha256);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(actual, expected))
                    throw new InvalidOperationException("The configured OTLP helper identity did not match the reviewed release.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(actual);
                CryptographicOperations.ZeroMemory(expected);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void ValidateRuntimeDirectory(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) ||
                !string.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The configured OTLP helper scratch directory is invalid.");
            }

            var directory = new DirectoryInfo(path);
            if (directory.Parent is null)
                throw new InvalidOperationException("The configured OTLP helper scratch directory is invalid.");

            for (DirectoryInfo? current = directory; current is not null; current = current.Parent)
            {
                current.Refresh();
                if (!current.Exists ||
                    (current.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    current.LinkTarget is not null)
                {
                    throw new InvalidOperationException("The configured OTLP helper scratch directory is invalid.");
                }
            }

            var drive = new DriveInfo(directory.Root.FullName);
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed ||
                !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The configured OTLP helper scratch directory is invalid.");
            }
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("The configured OTLP helper scratch directory is invalid.");
        }
    }
}

internal sealed class AgentOtlpSensitiveJsonFrame : IDisposable
{
    private byte[]? _buffer;
    private JsonDocument? _document;

    private AgentOtlpSensitiveJsonFrame(byte[] buffer, JsonDocument document)
    {
        _buffer = buffer;
        _document = document;
    }

    internal JsonElement RootElement =>
        Volatile.Read(ref _document)?.RootElement ??
        throw new ObjectDisposedException(nameof(AgentOtlpSensitiveJsonFrame));

    internal static AgentOtlpSensitiveJsonFrame Parse(byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        JsonDocument? document = null;
        try
        {
            document = JsonDocument.Parse(buffer.AsMemory());
            return new AgentOtlpSensitiveJsonFrame(buffer, document);
        }
        catch
        {
            document?.Dispose();
            CryptographicOperations.ZeroMemory(buffer);
            throw;
        }
    }

    public void Dispose()
    {
        var document = Interlocked.Exchange(ref _document, null);
        try
        {
            document?.Dispose();
        }
        finally
        {
            if (Interlocked.Exchange(ref _buffer, null) is { } buffer)
                CryptographicOperations.ZeroMemory(buffer);
        }
    }
}

internal sealed class AgentOtlpPendingResponse : IDisposable
{
    private readonly TaskCompletionSource<AgentOtlpSensitiveJsonFrame> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _closed;

    internal Task<AgentOtlpSensitiveJsonFrame> Task => _completion.Task;

    internal bool TrySetResult(AgentOtlpSensitiveJsonFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (Volatile.Read(ref _closed) != 0)
        {
            frame.Dispose();
            return false;
        }

        if (!_completion.TrySetResult(frame))
        {
            frame.Dispose();
            return false;
        }

        if (Volatile.Read(ref _closed) != 0)
            frame.Dispose();
        return true;
    }

    internal bool TrySetException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return Volatile.Read(ref _closed) == 0 && _completion.TrySetException(exception);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0 && _completion.Task.IsCompletedSuccessfully)
            _completion.Task.Result.Dispose();
    }
}

internal sealed class AgentOtlpSensitiveByteArrayContent : ByteArrayContent
{
    private byte[]? _content;

    internal AgentOtlpSensitiveByteArrayContent(byte[] content)
        : base(content ?? throw new ArgumentNullException(nameof(content)))
    {
        _content = content;
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            if (disposing && Interlocked.Exchange(ref _content, null) is { } content)
                CryptographicOperations.ZeroMemory(content);
        }
    }
}

internal sealed class AgentOtlpRequestIdSequence
{
    // JSON numbers are decoded by the Node worker as IEEE-754 doubles. Never emit an
    // identity that Number.isSafeInteger cannot represent exactly.
    internal const long MaximumValue = (1L << 53) - 1;
    private long _current;

    internal long Next()
    {
        while (true)
        {
            var current = Volatile.Read(ref _current);
            if (current < 0 || current >= MaximumValue)
                throw new HttpRequestException("OTLP helper request identity exhausted.");

            var next = current + 1;
            if (Interlocked.CompareExchange(ref _current, next, current) == current)
                return next;
        }
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Experimental candidate, not an adopted Agent transport. Each instance owns its
// process, origin, TLS identity and trust epoch. No global stores or proxy fallback.
internal sealed class NodeHttpHandler : HttpMessageHandler
{
    private const int MaxFrame = 2 * 1024 * 1024, MaxBody = 200000, MaxResponse = 65536;
    private const string NodeHash = "5c976096e04e5c2c1f091938926234cc9fbebfe9787ddd149351b3b0ecc707b5";
    private readonly Process _worker;
    private readonly Uri _origin;
    private readonly SemaphoreSlim _write = new(1), _slots = new(8);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _reader, _stderr;
    private long _nextId;
    private int _stopped;
    private readonly object _lifecycle = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _cleanup;
    private Task _startupWrite = Task.CompletedTask;
    private int _activeOperations, _resourcesDisposed, _exitObserved;
    private static int _liveResources;
    internal static int LiveResources => Volatile.Read(ref _liveResources);
    internal bool ResourcesDisposed => Volatile.Read(ref _resourcesDisposed) != 0;
    internal int SyncSends { get; private set; }
    internal int AsyncSends { get; private set; }
    internal bool IoTasksCompleted => _reader.IsCompleted && _stderr.IsCompleted;
    internal int ActiveOperations { get { lock (_lifecycle) return _activeOperations; } }
    internal int Connections { get; private set; }
    internal int WorkerId { get; }
    internal int VerifiedHandshakes { get; private set; }
    internal int AlpnRejections { get; private set; }
    internal bool WorkerExited { get { lock (_lifecycle) return _exitObserved != 0 || _worker.HasExited; } }
    private NodeHttpHandler(string node, string script, string scratch, Uri origin)
    {
        _origin = origin;
        using (var file = File.OpenRead(node))
            if (!Convert.ToHexString(SHA256.HashData(file)).Equals(NodeHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Runtime digest mismatch.");
        var start = new ProcessStartInfo(node)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(script)!
        };
        // An allowlist, not a partial denylist: inherited NODE_OPTIONS, extra CA,
        // proxy, keylog, OpenSSL config, preload and PATH injections cannot pass.
        start.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR" })
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        start.Environment["TEMP"] = scratch; start.Environment["TMP"] = scratch;
        start.ArgumentList.Add(script);
        _worker = Process.Start(start) ?? throw new InvalidOperationException("Worker start failed.");
        WorkerId = _worker.Id; Interlocked.Increment(ref _liveResources);
        _reader = ReadFramesAsync(); _stderr = DrainErrorAsync();
    }
    internal static async Task<NodeHttpHandler> CreateAsync(string node, string script, string scratch,
        Uri origin, string version, string ca, string cert, string key, CancellationToken cancellationToken = default)
    {
        ValidateUri(origin);
        if (origin.AbsolutePath != "/" || version is not ("TLSv1.2" or "TLSv1.3")) throw new ArgumentException("Invalid epoch.");
        cancellationToken.ThrowIfCancellationRequested();
        var handler = new NodeHttpHandler(node, script, scratch, origin);
        try
        {
            await WorkerStartupBudget.InitializeAsync(
                token => handler._startupWrite = handler.WriteAsync(
                    new { kind = "init", origin = origin.GetLeftPart(UriPartial.Authority), version, ca, cert, key }, token),
                handler._ready.Task, TimeSpan.FromSeconds(5), TimeProvider.System,
                handler._lifetime.Token, cancellationToken).ConfigureAwait(false);
            return handler;
        }
        catch { handler.Dispose(); throw; }
    }
    private static void ValidateUri(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri || uri.Scheme != "https" || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0) throw new HttpRequestException("URI policy.");
    }
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        SyncSends++;
        // HttpProtobuf in OTel 1.17 uses HttpClient.Send on desktop .NET. All
        // continuations below are context-free; do not fake async exporter success.
        return SendTrackedAsync(request, cancellationToken).GetAwaiter().GetResult();
    }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        AsyncSends++;
        return SendTrackedAsync(request, cancellationToken);
    }
    private Task<HttpResponseMessage> SendTrackedAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_lifecycle)
        {
            if (_stopped != 0 || _cleanup is not null) throw new HttpRequestException("Worker stopped.");
            _activeOperations++;
        }
        return SendAndReleaseAsync(request, cancellationToken);
    }
    private async Task<HttpResponseMessage> SendAndReleaseAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try { return await SendCoreAsync(request, cancellationToken).ConfigureAwait(false); }
        finally
        {
            lock (_lifecycle)
                if (--_activeOperations == 0 && _stopped != 0) _drained.TrySetResult();
        }
    }
    private async Task<HttpResponseMessage> SendCoreAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _stopped) != 0) throw new HttpRequestException("Worker stopped.");
        ValidateUri(request.RequestUri);
        if (request.RequestUri!.GetLeftPart(UriPartial.Authority) != _origin.GetLeftPart(UriPartial.Authority) ||
            request.Headers.Host is not null || request.Method != HttpMethod.Get && request.Method != HttpMethod.Post ||
            request.Version != HttpVersion.Version11 && request.Version != HttpVersion.Version20 ||
            (request.VersionPolicy != HttpVersionPolicy.RequestVersionExact &&
             !(request.Version == HttpVersion.Version11 && request.VersionPolicy == HttpVersionPolicy.RequestVersionOrLower))) throw new HttpRequestException("Request policy.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(15));
        await _slots.WaitAsync(linked.Token).ConfigureAwait(false);
        long id = 0;
        try
        {
            var body = Array.Empty<byte>();
            if (request.Content is not null)
            {
                if (request.Content.Headers.ContentLength > MaxBody) throw new HttpRequestException("Request body limit.");
                using var stream = await request.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
                using var bytes = new MemoryStream(); var buffer = new byte[8192];
                int count;
                while ((count = await stream.ReadAsync(buffer, linked.Token).ConfigureAwait(false)) != 0)
                {
                    if (bytes.Length + count > MaxBody) throw new HttpRequestException("Request body limit.");
                    bytes.Write(buffer, 0, count);
                }
                body = bytes.ToArray();
            }
            var headers = new List<string[]>();
            foreach (var header in request.Headers.Concat(request.Content?.Headers.AsEnumerable() ?? []))
                headers.Add([header.Key.ToLowerInvariant(), string.Join(", ", header.Value)]);
            if (headers.Count > 64 || JsonSerializer.SerializeToUtf8Bytes(headers).Length > 32768) throw new HttpRequestException("Header limit.");
            id = Interlocked.Increment(ref _nextId);
            var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_pending.TryAdd(id, completion)) throw new HttpRequestException("Duplicate request.");
            await WriteAsync(new
            {
                kind = "request",
                id,
                uri = request.RequestUri.AbsoluteUri,
                method = request.Method.Method,
                protocol = request.Version.Major == 2 ? "h2" : "http/1.1",
                headers,
                body = Convert.ToBase64String(body)
            }, linked.Token).ConfigureAwait(false);
            JsonElement frame;
            try { frame = await completion.Task.WaitAsync(linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (Volatile.Read(ref _stopped) == 0)
                {
                    try { await WriteAsync(new { kind = "cancel", id }).ConfigureAwait(false); await completion.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                    catch { BreakWorker(); }
                }
                throw;
            }
            VerifiedHandshakes = frame.GetProperty("tlsVerified").GetInt32();
            AlpnRejections = frame.GetProperty("alpnRejected").GetInt32();
            if (frame.GetProperty("error").ValueKind != JsonValueKind.Null) throw new HttpRequestException("Worker rejected request.");
            var status = frame.GetProperty("status").GetInt32();
            if (status is < 100 or > 599 || frame.GetProperty("protocol").GetString() != (request.Version.Major == 2 ? "h2" : "http/1.1"))
                throw new HttpRequestException("Invalid response metadata.");
            var data = frame.GetProperty("body").GetBytesFromBase64();
            if (data.Length > MaxResponse) throw new HttpRequestException("Response body limit.");
            var response = new HttpResponseMessage((HttpStatusCode)status)
            {
                Version = request.Version,
                RequestMessage = request,
                Content = new ByteArrayContent(data)
            };
            try
            {
                AddHeaders(frame.GetProperty("headers"), response, false);
                AddHeaders(frame.GetProperty("trailers"), response, true);
                Connections = frame.GetProperty("connections").GetInt32();
                return response;
            }
            catch { response.Dispose(); throw; }
        }
        finally { if (id != 0) _pending.TryRemove(id, out _); _slots.Release(); }
    }
    private static void AddHeaders(JsonElement headers, HttpResponseMessage response, bool trailers)
    {
        if (headers.GetRawText().Length > 32768) throw new HttpRequestException("Response headers limit.");
        foreach (var property in headers.EnumerateObject())
        {
            var values = property.Value.EnumerateArray().Select(v => v.GetString() ?? throw new JsonException()).ToArray();
            if (trailers)
            { if (!response.TrailingHeaders.TryAddWithoutValidation(property.Name, values)) throw new HttpRequestException("Invalid trailers."); }
            else if (!response.Headers.TryAddWithoutValidation(property.Name, values) && !response.Content.Headers.TryAddWithoutValidation(property.Name, values))
                throw new HttpRequestException("Invalid headers.");
        }
    }
    private Task WriteAsync(object frame, CancellationToken cancellationToken = default) =>
        WorkerControlFrameWriter.WriteAsync(
            () => JsonSerializer.SerializeToUtf8Bytes(frame),
            () => _worker.StandardInput.BaseStream,
            _write,
            _lifetime.Token,
            BreakWorker,
            MaxFrame,
            cancellationToken);
    private async Task ReadFramesAsync()
    {
        try
        {
            var buffer = new byte[8192]; using var line = new MemoryStream();
            int count;
            while ((count = await _worker.StandardOutput.BaseStream.ReadAsync(buffer, _lifetime.Token).ConfigureAwait(false)) != 0)
            {
                for (var i = 0; i < count; i++)
                {
                    if (buffer[i] != 10)
                    { if (line.Length == MaxFrame) throw new JsonException(); line.WriteByte(buffer[i]); continue; }
                    using var document = JsonDocument.Parse(line.ToArray()); line.SetLength(0);
                    var frame = document.RootElement;
                    var names = frame.EnumerateObject().Select(p => p.Name).ToArray();
                    if (names.Length != names.Distinct(StringComparer.Ordinal).Count()) throw new JsonException();
                    var kind = frame.GetProperty("kind").GetString();
                    if (kind == "ready")
                    { if (frame.GetProperty("schemaVersion").GetInt32() != 1 || !_ready.TrySetResult()) throw new JsonException(); }
                    else if (kind == "response" && _pending.TryGetValue(frame.GetProperty("id").GetInt64(), out var waiting))
                    { if (!waiting.TrySetResult(frame.Clone())) throw new JsonException(); }
                    else throw new JsonException();
                }
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or JsonException or InvalidOperationException or KeyNotFoundException) { }
        finally { BreakWorker(); }
    }
    private async Task DrainErrorAsync()
    {
        try
        {
            var buffer = new byte[1024]; int total = 0, count;
            // Drain with a bound, never retain raw exception strings or secrets.
            while ((count = await _worker.StandardError.BaseStream.ReadAsync(buffer, _lifetime.Token).ConfigureAwait(false)) != 0)
                if ((total += count) > 8192) { BreakWorker(); return; }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException) { }
    }
    private void BreakWorker()
    {
        lock (_lifecycle)
        {
            if (_stopped != 0) return;
            _stopped = 1;
            if (_activeOperations == 0) _drained.TrySetResult();
        }
        _ready.TrySetException(new HttpRequestException("Worker unavailable."));
        foreach (var completion in _pending.Values) completion.TrySetException(new HttpRequestException("Worker unavailable."));
        _lifetime.Cancel();
        try { if (!_worker.HasExited) _worker.Kill(); } catch (InvalidOperationException) { }
    }
    internal void KillOwnedForTest() { _worker.Kill(); }
    private async Task CleanupAsync()
    {
        BreakWorker();
        // Never dispose a semaphore/CTS/Process underneath an in-flight user.
        // Dispose has a bounded wait, but cleanup stays alive if a foreign content
        // stream ignores cancellation. That is a failure, not a falsely clean exit.
        await Task.WhenAll(_reader, _stderr, _drained.Task,
            ObserveStartupOutcomeAsync(_startupWrite), ObserveStartupOutcomeAsync(_ready.Task)).ConfigureAwait(false);
        await _worker.WaitForExitAsync().ConfigureAwait(false);
        lock (_lifecycle)
        {
            _exitObserved = 1;
            _worker.StandardInput.Dispose(); _worker.StandardOutput.Dispose(); _worker.StandardError.Dispose();
            _worker.Dispose(); _lifetime.Dispose(); _write.Dispose(); _slots.Dispose();
            Volatile.Write(ref _resourcesDisposed, 1);
            Interlocked.Decrement(ref _liveResources);
        }
    }
    private static async Task ObserveStartupOutcomeAsync(Task operation)
    {
        // CreateAsync has already surfaced failure or timeout. Cleanup still owns
        // the real write/readiness outcomes; a timed-out waiter is not settled I/O.
        try { await operation.ConfigureAwait(false); }
        catch (Exception) { }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Task cleanup;
            lock (_lifecycle) cleanup = _cleanup ??= Task.Run(CleanupAsync);
            cleanup.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        base.Dispose(disposing);
    }
}

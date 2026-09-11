using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Controllers;
using CodingAgent.Api.Middleware;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class ModelsDiagnosticIsolationTests
{
    private const string Canary = "MODEL-DIAGNOSTIC-CANARY-r652";
    private const string Message = "Unable to retrieve the configured provider model catalog.";
    private const string Correlation = "17be3392087b423f86d5b3347033d652";
    private const string Title = "模型列表暂时不可用";
    private const string Detail = "无法从已配置的 OpenAI 兼容服务获取模型列表，请检查 Endpoint、API Key 和网络连接。";

    public static IEnumerable<object[]> Faults()
    {
        for (var kind = 0; kind < 7; kind++)
            for (var fault = 0; fault < 2; fault++) yield return [kind, fault];
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task RealMvcAndLoggerFactory_DiagnosticFailureCannotReplaceDependency503(int kind, int fault)
    {
        var error = DependencyError(kind);
        var catalog = new StubCatalog(_ => Task.FromException<OpenAIModelCatalog>(error));
        using var logs = new LoggerHarness(fault);
        await using var app = await StartAppAsync(catalog, logs.Logger);
        using var client = app.GetTestClient();
        using var response = await SendAsync(client);

        await AssertUnavailableAsync(response);
        Assert.Equal(1, catalog.Calls);
        Assert.True(fault == 0 ? logs.Broken.Calls == 1 : logs.FilterAttempts > 0);
        if (fault == 0) Assert.Same(error, Assert.Single(logs.Healthy.Entries).Exception);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void RealLoggerFactoryControl_FaultIsObservableWithoutTheControllerBoundary(int fault)
    {
        using var logs = new LoggerHarness(fault);
        var thrown = Record.Exception(() => logs.Logger.LogWarning(DependencyError(5), Message));
        Assert.NotNull(thrown);
        Assert.Contains(Canary, thrown.ToString(), StringComparison.Ordinal);
        Assert.True(fault == 0 ? logs.Broken.Calls == 1 : logs.FilterAttempts > 0);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CallerCancellationRemainsOriginalAndNeverEntersDiagnostics(bool taskCanceled, bool alreadyCanceled)
    {
        using var caller = new CancellationTokenSource();
        if (alreadyCanceled) caller.Cancel();
        using var logs = new LoggerHarness(0);
        var completion = new TaskCompletionSource<OpenAIModelCatalog>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observed = default;
        var controller = new ModelsController(new StubCatalog(token => { observed = token; return completion.Task; }), logs.Logger);
        var request = controller.Get(caller.Token);
        caller.Cancel();
        var error = CancellationError(taskCanceled, caller.Token);
        completion.SetException(error);
        var thrown = await Record.ExceptionAsync(() => request.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(error, thrown);
        Assert.Equal(caller.Token, observed);
        Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(thrown).CancellationToken);
        Assert.Equal(0, logs.Broken.Calls);
        Assert.Empty(logs.Healthy.Entries);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task UnexpectedSourceFailuresAreNotSwallowedOrReclassified(int kind)
    {
        Exception error = kind switch { 0 => new ArgumentException(Canary), 1 => new NotSupportedException(Canary), _ => new FormatException(Canary) };
        using var logs = new LoggerHarness(0);
        var controller = new ModelsController(new StubCatalog(_ => Task.FromException<OpenAIModelCatalog>(error)), logs.Logger);
        Assert.Same(error, await Record.ExceptionAsync(() => controller.Get(CancellationToken.None)));
        Assert.Equal(0, logs.Broken.Calls);
        Assert.Empty(logs.Healthy.Entries);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task TypedNonCancellationFailureStillMapsTo503ForAnAlreadyCanceledCaller(int kind)
    {
        using var caller = new CancellationTokenSource(); caller.Cancel();
        using var logs = new LoggerHarness(0);
        var error = DependencyError(kind);
        var controller = new ModelsController(new StubCatalog(_ => Task.FromException<OpenAIModelCatalog>(error)), logs.Logger);
        AssertUnavailable(await controller.Get(caller.Token));
        Assert.Equal(1, logs.Broken.Calls);
        Assert.Same(error, Assert.Single(logs.Healthy.Entries).Exception);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALoggerCancellationExceptionDoesNotBecomeCallerCancellation(bool taskCanceled)
    {
        using var unrelated = new CancellationTokenSource(); unrelated.Cancel();
        using var caller = new CancellationTokenSource();
        var logger = new CallbackLogger(() => throw CancellationError(taskCanceled, unrelated.Token));
        var controller = new ModelsController(new StubCatalog(_ => Task.FromException<OpenAIModelCatalog>(DependencyError(5))), logger);
        AssertUnavailable(await controller.Get(caller.Token));
        Assert.False(caller.IsCancellationRequested);
        Assert.Equal(1, logger.Calls);
    }

    [Fact]
    public async Task HealthyStructuredWarningRetainsOriginalExceptionAndTemplate()
    {
        using var logs = new LoggerHarness(2);
        var error = DependencyError(5);
        var controller = new ModelsController(new StubCatalog(_ => Task.FromException<OpenAIModelCatalog>(error)), logs.Logger);
        AssertUnavailable(await controller.Get(CancellationToken.None));
        foreach (var sink in new[] { logs.Broken, logs.Healthy })
        {
            var entry = Assert.Single(sink.Entries);
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.Equal(0, entry.Event.Id);
            Assert.Same(error, entry.Exception);
            Assert.Equal(Message, entry.Text);
            Assert.Equal(Message, Assert.Single(entry.State, p => p.Key == "{OriginalFormat}").Value);
        }
    }

    [Fact]
    public async Task SuccessfulResultRemainsExactAndNeverEntersWarningDiagnostics()
    {
        using var logs = new LoggerHarness(0);
        var expected = new OpenAIModelCatalog("https://provider.example/v1", "test-model", true, "test-model", true, "configured", ["test-model"], DateTimeOffset.UnixEpoch);
        var controller = new ModelsController(new StubCatalog(_ => Task.FromResult(expected)), logs.Logger);
        var ok = Assert.IsType<OkObjectResult>((await controller.Get(CancellationToken.None)).Result);
        Assert.Same(expected, ok.Value);
        Assert.Equal(0, logs.Broken.Calls);
        Assert.Empty(logs.Healthy.Entries);
    }

    [Fact]
    public async Task ConcurrentRequestsKeep503AndHealthyFanoutWithoutDiagnosticRetry()
    {
        using var logs = new LoggerHarness(0);
        var catalog = new StubCatalog(_ => Task.FromException<OpenAIModelCatalog>(DependencyError(5)));
        await using var app = await StartAppAsync(catalog, logs.Logger);
        using var client = app.GetTestClient();
        await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ =>
        {
            using var response = await SendAsync(client);
            await AssertUnavailableAsync(response);
        }));
        Assert.Equal(12, catalog.Calls);
        Assert.Equal(12, logs.Broken.Calls);
        Assert.Equal(12, logs.Healthy.Entries.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualCatalogTransportOrPayloadFailureStaysSafe503(bool malformedJson)
    {
        using var handler = new TerminalHandler(malformedJson);
        using var catalog = CreateCatalog(handler, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
        using var logs = new LoggerHarness(0);
        await using var app = await StartAppAsync(catalog, logs.Logger);
        using var client = app.GetTestClient();
        using var response = await SendAsync(client);
        await AssertUnavailableAsync(response);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, logs.Broken.Calls);
        Assert.Single(logs.Healthy.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualCatalogDeadlineRetainsPhysicalSingleFlightDespiteBrokenDiagnostics(bool cooperative)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var handler = new ControlledHandler(cooperative);
        using var catalog = CreateCatalog(handler, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(150));
        using var logs = new LoggerHarness(0);
        await using var app = await StartAppAsync(catalog, logs.Logger);
        using var client = app.GetTestClient();
        try
        {
            var first = SendAsync(client, guard.Token);
            await handler.Entered.Task.WaitAsync(guard.Token);
            await handler.CancellationObserved.Task.WaitAsync(guard.Token);
            using var response = await first;
            await AssertUnavailableAsync(response);
            Assert.Equal(1, handler.Calls);
            if (!cooperative)
            {
                Assert.False(handler.Finished.Task.IsCompleted);
                using var follower = await SendAsync(client, guard.Token);
                await AssertUnavailableAsync(follower);
                Assert.Equal(1, handler.Calls);
                Assert.Equal(2, logs.Broken.Calls);
            }
            else Assert.True(handler.Finished.Task.IsCompleted);
        }
        finally
        {
            handler.Release.TrySetResult();
            if (handler.Entered.Task.IsCompleted) await handler.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task<WebApplication> StartAppAsync(IOpenAIModelCatalog catalog, ILogger<ModelsController> logger)
    {
        // In-memory MVC with the production response filters, not a full authentication/deployment fixture.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer(); builder.Logging.ClearProviders();
        builder.Services.AddSingleton(catalog); builder.Services.AddSingleton(logger);
        builder.Services.AddControllers(options => options.Filters.Add<CorrelationIdProblemDetailsResultFilter>()).AddApplicationPart(typeof(ModelsController).Assembly);
        builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
            context.ProblemDetails.Extensions["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(context.HttpContext));
        var app = builder.Build();
        app.UseExceptionHandler(); app.UseMiddleware<CorrelationIdMiddleware>(); app.UseMiddleware<ResponseSecurityHeadersMiddleware>(); app.MapControllers();
        try { using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10)); await app.StartAsync(guard.Token); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, CancellationToken token = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/models");
        request.Headers.Add(CorrelationIdMiddleware.HeaderName, Correlation);
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(token); guard.CancelAfter(TimeSpan.FromSeconds(10));
        return await client.SendAsync(request, guard.Token);
    }

    private static async Task AssertUnavailableAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Canary, body, StringComparison.Ordinal); Assert.DoesNotContain("Exception", body, StringComparison.Ordinal);
        var problem = JsonSerializer.Deserialize<ProblemDetails>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(problem); Assert.Equal(503, problem.Status); Assert.Equal(Title, problem.Title); Assert.Equal(Detail, problem.Detail);
        Assert.Equal(Correlation, Assert.IsType<JsonElement>(problem.Extensions["correlationId"]).GetString());
        Assert.Equal(Correlation, Assert.Single(response.Headers.GetValues(CorrelationIdMiddleware.HeaderName)));
        Assert.True(response.Headers.CacheControl?.NoStore); Assert.True(response.Headers.CacheControl?.NoCache); Assert.True(response.Headers.CacheControl?.NoTransform);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Contains("frame-ancestors 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
    }

    private static void AssertUnavailable(ActionResult<OpenAIModelCatalog> result)
    {
        var value = Assert.IsType<ObjectResult>(result.Result); Assert.Equal(503, value.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(value.Value); Assert.Equal(503, problem.Status); Assert.Equal(Title, problem.Title); Assert.Equal(Detail, problem.Detail);
    }

    private static Exception DependencyError(int kind) => kind switch
    {
        0 => new HttpRequestException(Canary), 1 => new InvalidOperationException(Canary), 2 => new InvalidDataException(Canary),
        3 => new JsonException(Canary), 4 => new TaskCanceledException(Canary), 5 => new TimeoutException(Canary), _ => new OperationCanceledException(Canary)
    };
    private static OperationCanceledException CancellationError(bool taskCanceled, CancellationToken token) => taskCanceled
        ? new TaskCanceledException(Canary, null, token) : new OperationCanceledException(Canary, token);
    private static OpenAIModelCatalogService CreateCatalog(HttpMessageHandler handler, TimeSpan timeout, TimeSpan grace) => new(
        new OpenAIOptions { Endpoint = "https://provider.example/v1", ApiKey = "synthetic-r652", ModelId = "gpt-5.5", ModelCatalogCacheSeconds = 300 },
        handler, NullLogger<OpenAIModelCatalogService>.Instance, timeout, grace);

    private sealed class StubCatalog(Func<CancellationToken, Task<OpenAIModelCatalog>> get) : IOpenAIModelCatalog
    {
        private int _calls; public int Calls => Volatile.Read(ref _calls);
        public Task<OpenAIModelCatalog> GetModelsAsync(CancellationToken token) { Interlocked.Increment(ref _calls); return get(token); }
    }
    private sealed class CallbackLogger(Action callback) : ILogger<ModelsController>
    {
        public int Calls { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter) { Calls++; callback(); }
    }
    private sealed record Entry(LogLevel Level, EventId Event, Exception? Exception, string Text, KeyValuePair<string, object?>[] State);
    private sealed class Sink(bool fail) : ILogger
    {
        private int _calls; public int Calls => Volatile.Read(ref _calls);
        public ConcurrentQueue<Entry> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        {
            Interlocked.Increment(ref _calls);
            if (fail) throw new InvalidOperationException(Canary);
            Entries.Enqueue(new Entry(level, id, error, formatter(state, error), state is IEnumerable<KeyValuePair<string, object?>> pairs ? pairs.ToArray() : []));
        }
    }
    private sealed class Provider(ILogger logger) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => logger;
        public void Dispose() { }
    }
    private sealed class LoggerHarness : IDisposable
    {
        private readonly ILoggerFactory _factory; private int _filterAttempts;
        public Sink Broken { get; } public Sink Healthy { get; } = new(false);
        public int FilterAttempts => Volatile.Read(ref _filterAttempts);
        public ILogger<ModelsController> Logger { get; }
        public LoggerHarness(int fault)
        {
            Broken = new Sink(fault == 0);
            _factory = LoggerFactory.Create(builder =>
            {
                builder.SetMinimumLevel(LogLevel.Trace); builder.AddProvider(new Provider(Broken)); builder.AddProvider(new Provider(Healthy));
                if (fault == 1) builder.AddFilter((category, level) =>
                {
                    if (category == typeof(ModelsController).FullName && level == LogLevel.Warning)
                    { Interlocked.Increment(ref _filterAttempts); throw new InvalidOperationException(Canary); }
                    return true;
                });
            });
            Logger = _factory.CreateLogger<ModelsController>();
        }
        public void Dispose() => _factory.Dispose();
    }
    private sealed class TerminalHandler(bool malformedJson) : HttpMessageHandler
    {
        private int _calls; public int Calls => Volatile.Read(ref _calls);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref _calls);
            return malformedJson ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not-json-" + Canary) })
                : Task.FromException<HttpResponseMessage>(new HttpRequestException(Canary));
        }
    }
    private sealed class ControlledHandler(bool cooperative) : HttpMessageHandler
    {
        private int _calls; public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref _calls);
            using var registration = token.Register(() => CancellationObserved.TrySetResult()); Entered.TrySetResult();
            try { if (cooperative) await Release.Task.WaitAsync(token); else await Release.Task; }
            finally { if (token.IsCancellationRequested) CancellationObserved.TrySetResult(); Finished.TrySetResult(); }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":"gpt-5.5"}]}""", Encoding.UTF8, "application/json") };
        }
    }
}

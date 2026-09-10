using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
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
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class ModelsFailureClassificationTests
{
    private const string Canary = "private-provider-CANARY-r585";
    private const string Correlation = "53bedad6a7fc46c2b1e1c08caa1e6810";
    private const string Title = "模型列表暂时不可用";
    private const string Detail = "无法从已配置的 OpenAI 兼容服务获取模型列表，请检查 Endpoint、API Key 和网络连接。";

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task DependencyFailures_ReturnExistingSafe503WithCorrelationAndSecurityHeaders(int kind)
    {
        var error = DependencyError(kind);
        var logger = new RecordingLogger();
        await using var app = await StartAppAsync(new StubCatalog(_ => Task.FromException<OpenAIModelCatalog>(error)), logger);
        using var client = app.GetTestClient();
        using var response = await SendAsync(client);

        await AssertUnavailableAsync(response);
        AssertWarning(logger, error);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CallerCancellation_PropagatesOriginalExceptionAndTokenWithoutWarning(bool taskCanceled, bool alreadyCanceled)
    {
        using var caller = new CancellationTokenSource();
        if (alreadyCanceled)
            caller.Cancel();
        var logger = new RecordingLogger();
        var result = new TaskCompletionSource<OpenAIModelCatalog>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observed = default;
        var controller = new ModelsController(new StubCatalog(token =>
        {
            observed = token;
            return result.Task;
        }), logger);
        var request = controller.Get(caller.Token);
        caller.Cancel();
        var error = CancellationError(taskCanceled, caller.Token);
        result.SetException(error);

        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(error, thrown);
        Assert.Equal(caller.Token, observed);
        Assert.Equal(caller.Token, thrown.CancellationToken);
        Assert.Empty(logger.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrelatedCanceledToken_DoesNotMasqueradeAsCallerCancellation(bool taskCanceled)
    {
        using var caller = new CancellationTokenSource();
        using var dependency = new CancellationTokenSource();
        dependency.Cancel();
        var error = CancellationError(taskCanceled, dependency.Token);
        var logger = new RecordingLogger();
        var controller = new ModelsController(new StubCatalog(_ => Task.FromException<OpenAIModelCatalog>(error)), logger);

        AssertUnavailable(await controller.Get(caller.Token));
        Assert.False(caller.IsCancellationRequested);
        AssertWarning(logger, error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task NonCancellationDependencyFailures_KeepMappingEvenWithCanceledCaller(int kind)
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var error = DependencyError(kind);
        var logger = new RecordingLogger();
        var controller = new ModelsController(new StubCatalog(_ => Task.FromException<OpenAIModelCatalog>(error)), logger);

        AssertUnavailable(await controller.Get(caller.Token));
        AssertWarning(logger, error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task UnexpectedFailures_AreNotHiddenAsDependencyUnavailability(int kind)
    {
        Exception error = kind switch
        {
            0 => new ArgumentException(Canary),
            1 => new NotSupportedException(Canary),
            _ => new FormatException(Canary)
        };
        var logger = new RecordingLogger();
        var controller = new ModelsController(new StubCatalog(_ => Task.FromException<OpenAIModelCatalog>(error)), logger);

        var thrown = await Record.ExceptionAsync(() => controller.Get(CancellationToken.None));
        Assert.Same(error, thrown);
        Assert.Empty(logger.Entries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ActualCatalog_DeadlineIs503AndPhysicalRefreshRemainsSingleFlightUntilSettlement(bool cooperative)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var handler = new ControlledHandler(cooperative);
        using var catalog = CreateCatalog(handler, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(150));
        var logger = new RecordingLogger();
        await using var app = await StartAppAsync(catalog, logger);
        using var client = app.GetTestClient();
        try
        {
            var first = SendAsync(client, guard.Token);
            await handler.Entered.Task.WaitAsync(guard.Token);
            await handler.CancellationObserved.Task.WaitAsync(guard.Token);
            using var response = await first;
            await AssertUnavailableAsync(response);
            Assert.IsType<TimeoutException>(Assert.Single(logger.Entries).Exception);
            Assert.Equal(1, handler.Calls);
            if (cooperative)
                Assert.True(handler.Finished.Task.IsCompleted);
            if (!cooperative)
            {
                // A hard timeout must not detach the still-running refresh and start another one.
                Assert.False(handler.Finished.Task.IsCompleted);
                using var follower = await SendAsync(client, guard.Token);
                await AssertUnavailableAsync(follower);
                Assert.Equal(1, handler.Calls);
                Assert.Equal(2, logger.Entries.Count);
            }
        }
        finally
        {
            handler.Release.TrySetResult();
            if (handler.Entered.Task.IsCompleted)
                await handler.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        // Settlement cleanup is asynchronous; retry only within the independent test watchdog.
        while (true)
        {
            using var response = await SendAsync(client, guard.Token);
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                await AssertUnavailableAsync(response);
                await Task.Delay(10, guard.Token);
                continue;
            }

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var models = await response.Content.ReadFromJsonAsync<OpenAIModelCatalog>(guard.Token);
            Assert.Equal("gpt-5.5", models?.SelectedModelId);
            break;
        }
        Assert.InRange(handler.Calls, 1, 2);
        var settledCalls = handler.Calls;
        using var cached = await SendAsync(client, guard.Token);
        Assert.Equal(HttpStatusCode.OK, cached.StatusCode);
        Assert.Equal(settledCalls, handler.Calls);
    }

    [Fact]
    public async Task ActualCatalog_CallerCancellationDoesNotLog503OrCancelSharedRefresh()
    {
        var handler = new ControlledHandler(cooperative: false);
        using var catalog = CreateCatalog(handler, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(1));
        using var caller = new CancellationTokenSource();
        var logger = new RecordingLogger();
        var controller = new ModelsController(catalog, logger);
        try
        {
            var canceledRequest = controller.Get(caller.Token);
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            caller.Cancel();
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => canceledRequest.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(caller.Token, thrown.CancellationToken);
            Assert.Empty(logger.Entries);
            Assert.False(handler.CancellationObserved.Task.IsCompleted);

            var survivor = controller.Get(CancellationToken.None);
            handler.Release.TrySetResult();
            var result = await survivor.WaitAsync(TimeSpan.FromSeconds(5));
            var ok = Assert.IsType<OkObjectResult>(result.Result);
            Assert.Equal("gpt-5.5", Assert.IsType<OpenAIModelCatalog>(ok.Value).SelectedModelId);
            Assert.Equal(1, handler.Calls);
            Assert.Empty(logger.Entries);
        }
        finally
        {
            handler.Release.TrySetResult();
            if (handler.Entered.Task.IsCompleted)
                await handler.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task FullProgram_DependencyTimeoutUses503InsteadOfGeneric500()
    {
        // This separate smoke test uses the established factory's owned scratch/disposal lifecycle.
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IOpenAIModelCatalog>();
                services.AddSingleton<IOpenAIModelCatalog>(new StubCatalog(
                    _ => Task.FromException<OpenAIModelCatalog>(new TimeoutException(Canary))));
            });
        });
        using var client = factory.CreateClient();
        using var response = await SendAsync(client);
        await AssertUnavailableAsync(response);
    }

    private static async Task<WebApplication> StartAppAsync(IOpenAIModelCatalog catalog, RecordingLogger logger)
    {
        // Real MVC/exception-handler and production correlation/security filters; no sockets or provider I/O.
        // This focused host does not substitute for full Program authentication/deployment acceptance.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(catalog);
        builder.Services.AddSingleton<ILogger<ModelsController>>(logger);
        builder.Services.AddControllers(options => options.Filters.Add<CorrelationIdProblemDetailsResultFilter>())
            .AddApplicationPart(typeof(ModelsController).Assembly);
        builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
            context.ProblemDetails.Extensions["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(context.HttpContext));
        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseMiddleware<CorrelationIdMiddleware>();
        app.UseMiddleware<ResponseSecurityHeadersMiddleware>();
        app.MapControllers();
        try
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StartAsync(guard.Token);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/models");
        request.Headers.Add(CorrelationIdMiddleware.HeaderName, Correlation);
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(10));
        return await client.SendAsync(request, guard.Token);
    }

    private static async Task AssertUnavailableAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Canary, body, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", body, StringComparison.Ordinal);
        var problem = JsonSerializer.Deserialize<ProblemDetails>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(problem);
        Assert.Equal(503, problem.Status);
        Assert.Equal(Title, problem.Title);
        Assert.Equal(Detail, problem.Detail);
        Assert.Equal(Correlation, Assert.IsType<JsonElement>(problem.Extensions["correlationId"]).GetString());
        Assert.Equal(Correlation, Assert.Single(response.Headers.GetValues(CorrelationIdMiddleware.HeaderName)));
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.NoCache);
        Assert.True(response.Headers.CacheControl?.NoTransform);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Contains("frame-ancestors 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
    }

    private static void AssertUnavailable(ActionResult<OpenAIModelCatalog> result)
    {
        var unavailable = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(503, unavailable.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(unavailable.Value);
        Assert.Equal(503, problem.Status);
        Assert.Equal(Title, problem.Title);
        Assert.Equal(Detail, problem.Detail);
    }

    private static void AssertWarning(RecordingLogger logger, Exception error)
    {
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Same(error, entry.Exception);
    }

    private static Exception DependencyError(int kind) => kind switch
    {
        0 => new HttpRequestException(Canary),
        1 => new InvalidOperationException(Canary),
        2 => new InvalidDataException(Canary),
        3 => new JsonException(Canary),
        4 => new TaskCanceledException(Canary),
        5 => new TimeoutException(Canary),
        _ => new OperationCanceledException(Canary)
    };

    private static OperationCanceledException CancellationError(bool taskCanceled, CancellationToken token) => taskCanceled
        ? new TaskCanceledException(Canary, null, token)
        : new OperationCanceledException(Canary, token);

    private static OpenAIModelCatalogService CreateCatalog(HttpMessageHandler handler, TimeSpan timeout, TimeSpan grace) => new(
        new OpenAIOptions
        {
            Endpoint = "https://provider.example/v1",
            ApiKey = "synthetic-key-r585",
            ModelId = "gpt-5.5",
            ModelCatalogCacheSeconds = 300
        }, handler, NullLogger<OpenAIModelCatalogService>.Instance, timeout, grace);

    private sealed class StubCatalog(Func<CancellationToken, Task<OpenAIModelCatalog>> get) : IOpenAIModelCatalog
    {
        public Task<OpenAIModelCatalog> GetModelsAsync(CancellationToken cancellationToken) => get(cancellationToken);
    }

    private sealed class RecordingLogger : ILogger<ModelsController>
    {
        public ConcurrentQueue<(LogLevel Level, Exception? Exception)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Enqueue((logLevel, exception));
    }

    private sealed class ControlledHandler(bool cooperative) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                using var registration = cancellationToken.Register(() => CancellationObserved.TrySetResult());
                Entered.TrySetResult();
                try
                {
                    if (cooperative)
                        await Release.Task.WaitAsync(cancellationToken);
                    else
                        await Release.Task;
                }
                finally
                {
                    // WaitAsync can settle before an earlier token callback runs; do not let
                    // registration disposal race away the cooperative-cancellation observation.
                    if (cancellationToken.IsCancellationRequested)
                        CancellationObserved.TrySetResult();
                    Finished.TrySetResult();
                }
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"gpt-5.5"}]}""", Encoding.UTF8, "application/json")
            };
        }
    }
}

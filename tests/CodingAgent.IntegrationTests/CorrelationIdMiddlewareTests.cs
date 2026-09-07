using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Middleware;
using CodingAgent.Application.Observability;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;

namespace CodingAgent.IntegrationTests;

public sealed class CorrelationIdMiddlewareTests
{
    private const string ApiKey = "correlation-test-api-key-at-least-32-characters";

    public static TheoryData<string> InvalidCorrelationIds => new()
    {
        string.Empty,
        Guid.Empty.ToString("N"),
        Guid.Empty.ToString("D"),
        "not-a-guid",
        "\r\nx-injected: value",
        new string('a', 37),
        $" {Guid.NewGuid():N}"
    };

    [Fact]
    public async Task MissingHeader_GeneratesCanonicalIdWithoutReplacingServerTraceIdentity()
    {
        var context = CreateContext();
        context.TraceIdentifier = "server-owned-trace-identity";
        string? observedCorrelationId = null;
        string? observedTraceIdentifier = null;
        var middleware = new CorrelationIdMiddleware(innerContext =>
        {
            observedCorrelationId = CorrelationIdMiddleware.GetCorrelationId(innerContext);
            observedTraceIdentifier = innerContext.TraceIdentifier;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context, NullLogger<CorrelationIdMiddleware>.Instance);

        var responseCorrelationId = Assert.Single(context.Response.Headers[CorrelationIdMiddleware.HeaderName]);
        AssertCanonicalCorrelationId(responseCorrelationId);
        Assert.Equal(responseCorrelationId, observedCorrelationId);
        Assert.Equal("server-owned-trace-identity", observedTraceIdentifier);
        Assert.Equal("server-owned-trace-identity", context.TraceIdentifier);
    }

    [Theory]
    [InlineData("00112233445566778899AABBCCDDEEFF")]
    [InlineData("00112233-4455-6677-8899-AABBCCDDEEFF")]
    public async Task SupportedGuidFormats_AreNormalizedToLowercaseN(string supplied)
    {
        var context = CreateContext();
        context.Request.Headers[CorrelationIdMiddleware.HeaderName] = supplied;
        string? observedCorrelationId = null;
        var middleware = new CorrelationIdMiddleware(innerContext =>
        {
            observedCorrelationId = CorrelationIdMiddleware.GetCorrelationId(innerContext);
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context, NullLogger<CorrelationIdMiddleware>.Instance);

        const string expected = "00112233445566778899aabbccddeeff";
        Assert.Equal(expected, observedCorrelationId);
        Assert.Equal(expected, Assert.Single(context.Response.Headers[CorrelationIdMiddleware.HeaderName]));
    }

    [Theory]
    [MemberData(nameof(InvalidCorrelationIds))]
    public async Task InvalidOrOversizedHeader_IsNeverEchoedOrAddedToTheLogScope(string supplied)
    {
        var context = CreateContext();
        context.Request.Headers[CorrelationIdMiddleware.HeaderName] = supplied;
        var logger = new CapturingLogger(throwOnScopeDispose: true);
        var nextCalled = false;
        var middleware = new CorrelationIdMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context, logger);

        var generated = Assert.Single(context.Response.Headers[CorrelationIdMiddleware.HeaderName]);
        Assert.NotNull(generated);
        AssertCanonicalCorrelationId(generated);
        Assert.NotEqual(supplied, generated);
        Assert.True(nextCalled);
        Assert.Equal([generated], logger.ScopeValues);
        if (supplied.Length > 0)
            Assert.DoesNotContain(logger.ScopeValues, value => value.Contains(supplied, StringComparison.Ordinal));
    }

    [Fact]
    public async Task MultipleHeaderValues_AreRejectedWithoutEchoingEitherValue()
    {
        var first = Guid.NewGuid().ToString("N");
        var second = Guid.NewGuid().ToString("D");
        var context = CreateContext();
        context.Request.Headers[CorrelationIdMiddleware.HeaderName] = new StringValues([first, second]);
        var middleware = new CorrelationIdMiddleware(_ => Task.CompletedTask);

        await middleware.InvokeAsync(context, NullLogger<CorrelationIdMiddleware>.Instance);

        var generated = Assert.Single(context.Response.Headers[CorrelationIdMiddleware.HeaderName]);
        AssertCanonicalCorrelationId(generated);
        Assert.NotEqual(first, generated);
        Assert.NotEqual(second, generated);
    }

    [Fact]
    public async Task ResponseHeader_ProblemDetails_AndHealthPayloadUseTheSameCanonicalId()
    {
        using var factory = CreateAuthenticatedFactory();
        using var client = factory.CreateClient();

        var problemGuid = Guid.NewGuid();
        using var problemRequest = new HttpRequestMessage(HttpMethod.Get, "/api/jobs");
        problemRequest.Headers.TryAddWithoutValidation(
            CorrelationIdMiddleware.HeaderName,
            problemGuid.ToString("D").ToUpperInvariant());
        using var problemResponse = await client.SendAsync(problemRequest);

        Assert.Equal(HttpStatusCode.Unauthorized, problemResponse.StatusCode);
        var expectedProblemId = problemGuid.ToString("N");
        Assert.Equal(expectedProblemId, Assert.Single(problemResponse.Headers.GetValues(CorrelationIdMiddleware.HeaderName)));
        using var problemDocument = JsonDocument.Parse(await problemResponse.Content.ReadAsStringAsync());
        Assert.Equal(expectedProblemId, problemDocument.RootElement.GetProperty("correlationId").GetString());

        var healthGuid = Guid.NewGuid();
        using var healthRequest = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        healthRequest.Headers.TryAddWithoutValidation(CorrelationIdMiddleware.HeaderName, healthGuid.ToString("N"));
        using var healthResponse = await client.SendAsync(healthRequest);

        Assert.Equal(HttpStatusCode.OK, healthResponse.StatusCode);
        var expectedHealthId = healthGuid.ToString("N");
        Assert.Equal(expectedHealthId, Assert.Single(healthResponse.Headers.GetValues(CorrelationIdMiddleware.HeaderName)));
        using var healthDocument = JsonDocument.Parse(await healthResponse.Content.ReadAsStringAsync());
        Assert.Equal(expectedHealthId, healthDocument.RootElement.GetProperty("correlationId").GetString());

        var controllerGuid = Guid.NewGuid();
        using var controllerRequest = new HttpRequestMessage(HttpMethod.Post, "/api/jobs")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        controllerRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        controllerRequest.Headers.TryAddWithoutValidation(
            CorrelationIdMiddleware.HeaderName,
            controllerGuid.ToString("D"));
        using var controllerResponse = await client.SendAsync(controllerRequest);

        Assert.Equal(HttpStatusCode.BadRequest, controllerResponse.StatusCode);
        var expectedControllerId = controllerGuid.ToString("N");
        Assert.Equal(
            expectedControllerId,
            Assert.Single(controllerResponse.Headers.GetValues(CorrelationIdMiddleware.HeaderName)));
        using var controllerDocument = JsonDocument.Parse(await controllerResponse.Content.ReadAsStringAsync());
        Assert.Equal(expectedControllerId, controllerDocument.RootElement.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task ResponseStartRestoresCanonicalHeaderAfterDownstreamMutation()
    {
        var supplied = Guid.NewGuid().ToString("D");
        var responseFeature = new CapturingResponseFeature();
        var context = CreateContext();
        context.Features.Set<IHttpResponseFeature>(responseFeature);
        context.Request.Headers[CorrelationIdMiddleware.HeaderName] = supplied;
        var middleware = new CorrelationIdMiddleware(_ => Task.CompletedTask);

        await middleware.InvokeAsync(context, NullLogger<CorrelationIdMiddleware>.Instance);
        context.Response.Headers[CorrelationIdMiddleware.HeaderName] = "downstream-overwrite";
        await responseFeature.FireOnStartingAsync();

        Assert.Equal(
            Guid.Parse(supplied).ToString("N"),
            Assert.Single(context.Response.Headers[CorrelationIdMiddleware.HeaderName]));
    }

    [Fact]
    public async Task ResolutionMetricUsesOnlyDocumentedLowCardinalityOutcomes()
    {
        var outcomes = new ConcurrentQueue<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.HttpCorrelationIdResolutionMetricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var outcome = tags.ToArray().Single(tag => tag.Key == "outcome").Value;
            outcomes.Enqueue(Assert.IsType<string>(outcome));
        });
        listener.Start();

        await InvokeAsync(headers: null);
        await InvokeAsync(new StringValues(Guid.NewGuid().ToString("D")));
        await InvokeAsync(new StringValues("private-invalid-correlation-value"));
        await InvokeAsync(new StringValues([Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N")]));

        string[] expectedOutcomes =
        [
            "accepted",
            "generated_missing",
            "generated_invalid",
            "generated_multiple"
        ];
        Assert.All(expectedOutcomes, expected => Assert.Contains(expected, outcomes));
        Assert.All(outcomes, outcome => Assert.Contains(outcome, expectedOutcomes));
        Assert.DoesNotContain("private-invalid-correlation-value", outcomes);
        Assert.False(AgentDiagnostics.TryRecordHttpCorrelationIdResolution("private-invalid-correlation-value"));
    }

    private static async Task InvokeAsync(StringValues? headers)
    {
        var context = CreateContext();
        if (headers is { } supplied)
            context.Request.Headers[CorrelationIdMiddleware.HeaderName] = supplied;

        var middleware = new CorrelationIdMiddleware(_ => Task.CompletedTask);
        await middleware.InvokeAsync(context, NullLogger<CorrelationIdMiddleware>.Instance);
    }

    private static DefaultHttpContext CreateContext()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> CreateAuthenticatedFactory() =>
        new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentApi:RequireApiKey"] = "true",
                    ["AgentApi:ApiKey"] = ApiKey
                }));
        });

    private static void AssertCanonicalCorrelationId(string? value)
    {
        Assert.NotNull(value);
        Assert.Equal(32, value.Length);
        Assert.True(Guid.TryParseExact(value, "N", out var parsed));
        Assert.NotEqual(Guid.Empty, parsed);
        Assert.Equal(value, value.ToLowerInvariant());
    }

    private sealed class CapturingResponseFeature : IHttpResponseFeature
    {
        private readonly Stack<(Func<object, Task> Callback, object State)> _onStarting = [];
        private readonly Stack<(Func<object, Task> Callback, object State)> _onCompleted = [];

        public int StatusCode { get; set; } = StatusCodes.Status200OK;
        public string? ReasonPhrase { get; set; }
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public Stream Body { get; set; } = new MemoryStream();
        public bool HasStarted { get; private set; }

        public void OnStarting(Func<object, Task> callback, object state) =>
            _onStarting.Push((callback, state));

        public void OnCompleted(Func<object, Task> callback, object state) =>
            _onCompleted.Push((callback, state));

        public async Task FireOnStartingAsync()
        {
            while (_onStarting.TryPop(out var registration))
                await registration.Callback(registration.State);

            HasStarted = true;
        }
    }

    private sealed class CapturingLogger(bool throwOnScopeDispose) : ILogger<CorrelationIdMiddleware>
    {
        public List<string> ScopeValues { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            if (state is IEnumerable<KeyValuePair<string, object>> entries)
            {
                ScopeValues.AddRange(entries
                    .Where(entry => entry.Key == "CorrelationId")
                    .Select(entry => Assert.IsType<string>(entry.Value)));
            }

            return throwOnScopeDispose ? ThrowingDisposable.Instance : NullDisposable.Instance;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
        }
    }

    private sealed class NullDisposable : IDisposable
    {
        public static readonly NullDisposable Instance = new();
        public void Dispose()
        {
        }
    }

    private sealed class ThrowingDisposable : IDisposable
    {
        public static readonly ThrowingDisposable Instance = new();
        public void Dispose() => throw new InvalidOperationException("hostile logger scope");
    }
}

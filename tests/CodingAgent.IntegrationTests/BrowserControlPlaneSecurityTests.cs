using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace CodingAgent.IntegrationTests;

public sealed class BrowserControlPlaneSecurityTests
{
    private const string ApiKey = "browser-console-test-api-key-at-least-32-characters";

    [Fact]
    public async Task Console_ProvidesMemoryOnlyBearerCredentialControls()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync("/", CancellationToken.None);

        Assert.Contains("id=\"apiKeyInput\"", html, StringComparison.Ordinal);
        Assert.Contains("type=\"password\"", html, StringComparison.Ordinal);
        Assert.Contains("autocomplete=\"off\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"connectApiKeyButton\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"clearApiKeyButton\"", html, StringComparison.Ordinal);
        var contractScript = html.IndexOf("/sse-event-contract.js?v=20260827-sse-failure-classification", StringComparison.Ordinal);
        var applicationScript = html.IndexOf("/app.js?v=20260827-sse-failure-classification", StringComparison.Ordinal);
        Assert.True(contractScript >= 0 && applicationScript > contractScript);
        Assert.Contains("MEMORY ONLY", html, StringComparison.Ordinal);
        Assert.Contains("不写入 localStorage、sessionStorage、URL 或任务结果", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsoleScript_CentralizesSameOriginBearerRequestsAndAuthenticatedSse()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClient();

        var script = await client.GetStringAsync("/app.js", CancellationToken.None);

        Assert.Contains("headers.set('Authorization', `Bearer ${credential}`);", script, StringComparison.Ordinal);
        Assert.Contains("url.origin !== window.location.origin", script, StringComparison.Ordinal);
        Assert.Contains("credentials: 'same-origin'", script, StringComparison.Ordinal);
        Assert.Contains("headers: { Accept: 'text/event-stream' }", script, StringComparison.Ordinal);
        Assert.Contains("stream.getReader()", script, StringComparison.Ordinal);
        Assert.Contains("new TextDecoder('utf-8', { fatal: true })", script, StringComparison.Ordinal);
        Assert.Contains("new AbortController()", script, StringComparison.Ordinal);
        Assert.Contains("validateProgressEnvelope(envelope, jobId, lastEventSequence)", script, StringComparison.Ordinal);
        Assert.Contains("validateMalformedEventId(malformedEvent.id, lastEventSequence)", script, StringComparison.Ordinal);
        Assert.Contains("if (decision.disposition === 'stale') return;", script, StringComparison.Ordinal);
        Assert.Contains("window.sessionStorage", script, StringComparison.Ordinal);
        Assert.DoesNotContain("new EventSource", script, StringComparison.Ordinal);
        Assert.DoesNotContain("localStorage", script, StringComparison.Ordinal);
        Assert.DoesNotContain("coding-agent:last-result", script, StringComparison.Ordinal);
        Assert.DoesNotContain("fetch('/api/", script, StringComparison.Ordinal);
        Assert.DoesNotContain("fetch(`/api/", script, StringComparison.Ordinal);
        Assert.DoesNotContain("function eventSequence", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsoleSseContract_RequiresCanonicalMatchingIdentityBeforeCursorAdvance()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClient();

        var contract = await client.GetStringAsync("/sse-event-contract.js", CancellationToken.None);

        Assert.Contains("const canonicalPositiveInteger = /^[1-9][0-9]*$/;", contract, StringComparison.Ordinal);
        Assert.Contains("Number.isSafeInteger(value) && value > 0", contract, StringComparison.Ordinal);
        Assert.Contains("eventId !== payloadSequence", contract, StringComparison.Ordinal);
        Assert.Contains("isExpectedJobId(envelope.payload.jobId, expectedJobId)", contract, StringComparison.Ordinal);
        Assert.Contains("eventId <= afterSequence", contract, StringComparison.Ordinal);
        Assert.Contains("disposition: 'stale'", contract, StringComparison.Ordinal);
        Assert.Contains("disposition: 'skip'", contract, StringComparison.Ordinal);
        Assert.Contains("const maximumRetryAfterSeconds = 3600;", contract, StringComparison.Ordinal);
        Assert.Contains("parseRetryAfterMilliseconds", contract, StringComparison.Ordinal);
        Assert.Contains("const maximumPositiveRetryJitterMilliseconds = 30000;", contract, StringComparison.Ordinal);
        Assert.Contains("const serverFloor = retryAfterMilliseconds || 0;", contract, StringComparison.Ordinal);
        Assert.Contains("return delayBase + Math.floor(randomValue * (jitterCeiling + 1));", contract, StringComparison.Ordinal);
        Assert.Contains("const maximumWatchdogMilliseconds = 120000;", contract, StringComparison.Ordinal);
        Assert.Contains("const maximumReconnectWaitMilliseconds =", contract, StringComparison.Ordinal);
        Assert.Contains("const retryableHttpStatuses = new Set([408, 425, 429, 500, 502, 503, 504]);", contract, StringComparison.Ordinal);
        Assert.Contains("function classifyEventStreamFailure(", contract, StringComparison.Ordinal);
        Assert.Contains("if (protocolFailure) return 'stop';", contract, StringComparison.Ordinal);
        Assert.Contains("status === 404 || status === 410", contract, StringComparison.Ordinal);
        Assert.Contains("retryableHint === false", contract, StringComparison.Ordinal);
        Assert.Contains("function planEventStreamReconnect(", contract, StringComparison.Ordinal);
        Assert.Contains("observedCompleteFrame", contract, StringComparison.Ordinal);
        Assert.Contains("nextBaseDelayMilliseconds", contract, StringComparison.Ordinal);
        Assert.Contains("function createEventStreamReconnectTimer(", contract, StringComparison.Ordinal);
        Assert.Contains("function createEventStreamWatchdog(", contract, StringComparison.Ordinal);
        Assert.Contains("if (generation !== armedGeneration) return;", contract, StringComparison.Ordinal);
        Assert.DoesNotContain("Number(primary || fallback", contract, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsoleScript_IgnoresStaleCredentialFailuresAndPreservesBackgroundJobs()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClient();

        var script = await client.GetStringAsync("/app.js", CancellationToken.None);

        Assert.Contains("const responseCredentialGenerations = new WeakMap();", script, StringComparison.Ordinal);
        Assert.Contains("credentialGeneration !== apiCredentialGeneration", script, StringComparison.Ordinal);
        Assert.Contains("responseCredentialGenerations.set(response, credentialGeneration);", script, StringComparison.Ordinal);
        Assert.Contains("stopJobEvents();", script, StringComparison.Ordinal);
        Assert.Contains("后台 Job 未取消", script, StringComparison.Ordinal);
        Assert.Contains("不会把后台 Job 误判为失败", script, StringComparison.Ordinal);
        Assert.DoesNotContain("completingJob = false;\n    showRunError(error);", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsoleScript_BoundsSseAndSkipsReplayableMalformedEvents()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClient();

        var script = await client.GetStringAsync("/app.js", CancellationToken.None);

        Assert.Contains("const maximumSseEventCharacters = 1024 * 1024;", script, StringComparison.Ordinal);
        Assert.Contains("await reader.cancel()", script, StringComparison.Ordinal);
        Assert.Contains("onMalformedEvent({ id, error });", script, StringComparison.Ordinal);
        Assert.Contains("已跳过损坏的实时事件", script, StringComparison.Ordinal);
        Assert.Contains("error.retryAfterMilliseconds = parseRetryAfterMilliseconds", script, StringComparison.Ordinal);
        Assert.Contains("error.invalidRetryableHint = invalidRetryableHint;", script, StringComparison.Ordinal);
        Assert.Contains("error?.invalidRetryableHint === true", script, StringComparison.Ordinal);
        Assert.Contains("classifyEventStreamFailure(", script, StringComparison.Ordinal);
        Assert.Contains("failureDisposition === 'stop'", script, StringComparison.Ordinal);
        Assert.Contains("eventStreamProtocolError(", script, StringComparison.Ordinal);
        Assert.Contains("planEventStreamReconnect(", script, StringComparison.Ordinal);
        Assert.Contains("const eventStreamConnectTimeoutMilliseconds = 15000;", script, StringComparison.Ordinal);
        Assert.Contains("const eventStreamInactivityTimeoutMilliseconds = 30000;", script, StringComparison.Ordinal);
        Assert.Contains("connectWatchdog.arm();", script, StringComparison.Ordinal);
        Assert.Contains("inactivityWatchdog.arm();", script, StringComparison.Ordinal);
        Assert.Contains("cancelEventStreamReconnectWait();", script, StringComparison.Ordinal);
        Assert.Contains("const wait = eventStreamReconnectWait;", script, StringComparison.Ordinal);
        Assert.Contains("eventStreamReconnectWait = null;", script, StringComparison.Ordinal);
        Assert.Contains("wait.timer = createEventStreamReconnectTimer(", script, StringComparison.Ordinal);
        Assert.Contains("resolve(shouldReconnect && generation === eventStreamGeneration);", script, StringComparison.Ordinal);
        Assert.Contains("if (!await waitForEventStreamReconnect(reconnectPlan.waitMilliseconds, generation)", script, StringComparison.Ordinal);
        Assert.Contains("|| generation !== eventStreamGeneration) return;", script, StringComparison.Ordinal);
        Assert.DoesNotContain("await new Promise(resolve => window.setTimeout(resolve, reconnectWaitMilliseconds))", script, StringComparison.Ordinal);
        Assert.Contains("if (value?.byteLength > 0) onActivity();", script, StringComparison.Ordinal);
        Assert.Contains("if (!isEventStreamContentType(contentType))", script, StringComparison.Ordinal);
        Assert.DoesNotContain("contentType.startsWith('text/event-stream')", script, StringComparison.Ordinal);
        Assert.Contains("normalizeEventStreamTextChunk(", script, StringComparison.Ordinal);
        Assert.Contains("let pendingCarriageReturn = false;", script, StringComparison.Ordinal);
        Assert.DoesNotContain("if (buffer.trim())", script, StringComparison.Ordinal);
        Assert.Contains("if (block.length > 0) onFrame();", script, StringComparison.Ordinal);
        Assert.Contains("() => { streamObservedFrame = true; }", script, StringComparison.Ordinal);
        Assert.Contains("reconnectDelay = reconnectPlan.nextBaseDelayMilliseconds;", script, StringComparison.Ordinal);
        Assert.Contains("实时连接因不可重试的", script, StringComparison.Ordinal);
        Assert.Contains("watchdogReason === 'connect_timeout'", script, StringComparison.Ordinal);
        Assert.Contains("watchdogReason === 'inactivity_timeout'", script, StringComparison.Ordinal);
        Assert.Contains("后台 Job 已不在权威存储中", script, StringComparison.Ordinal);
        Assert.Contains("避免无限重连", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SseEndpoint_RequiresAndAcceptsBearerCredential()
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentApi:RequireApiKey"] = "true",
                    ["AgentApi:ApiKey"] = ApiKey
                }));
        });
        using var client = factory.CreateClient();
        var endpoint = $"/api/jobs/{Guid.NewGuid():D}/events?after=0";

        using var unauthorized = await client.GetAsync(endpoint, CancellationToken.None);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var authorized = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            CancellationToken.None);

        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Equal("Bearer", Assert.Single(unauthorized.Headers.WwwAuthenticate).Scheme);
        Assert.Equal(HttpStatusCode.NotFound, authorized.StatusCode);
    }
}


using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Middleware;
using CodingAgent.Api.Security;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Primitives;

namespace CodingAgent.IntegrationTests;

public sealed class SourceBindingVerifierPolicySnapshotTests
{
    private const string Header = "X-Agent-Source-Binding-Signature";
    private const string OtherHeader = "X-Synthetic-Other-Source-Binding";
    private const string OldKey = "synthetic-only-source-binding-old-key-524";
    private const string NewKey = "synthetic-only-source-binding-new-key-524";
    private const string ApiKey = "synthetic-only-api-credential-policy-524";
    private const string ProjectPath = "F:/synthetic-source-binding-policy-524";
    private const string Identity = "synthetic/tenant/repository-524";
    private const string Correlation = "52452452452445248524524524524524";

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("wrong-key")]
    [InlineData("duplicate")]
    [InlineData("wrong-path")]
    public void EnabledPolicy_CannotBeDisabledThroughOriginalOptions(string fault)
    {
        var options = Options();
        var verifier = new SourceIdentityBindingVerifier(options);
        options.RequireSignedBindings = false;
        var context = SignedContext(fault == "wrong-key" ? NewKey : OldKey);
        if (fault == "missing") context.Request.Headers.Remove(Header);
        if (fault == "malformed") context.Request.Headers[Header] = "v1=not-a-signature";
        if (fault == "duplicate")
            context.Request.Headers[Header] = new StringValues(new[] { Signature(OldKey), Signature(OldKey) });

        Assert.False(verifier.TryValidate(context.Request,
            fault == "wrong-path" ? ProjectPath + "-other" : ProjectPath, Identity, out var error));
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData(OtherHeader)]
    [InlineData("")]
    [InlineData(null)]
    public void CapturedHeader_RemainsUsableAfterOriginalHeaderChanges(string? replacement)
    {
        var options = Options();
        var verifier = new SourceIdentityBindingVerifier(options);
        options.BindingSignatureHeaderName = replacement!;

        Assert.True(verifier.TryValidate(SignedContext(OldKey).Request, ProjectPath, Identity, out var error));
        Assert.Null(error);
    }

    [Fact]
    public void ChangedHeader_DoesNotBecomeAnAlternativeAuthorizationChannel()
    {
        var options = Options();
        var verifier = new SourceIdentityBindingVerifier(options);
        options.BindingSignatureHeaderName = OtherHeader;

        Assert.False(verifier.TryValidate(SignedContext(OldKey, OtherHeader).Request,
            ProjectPath, Identity, out var error));
        Assert.Equal($"Exactly one {Header} header is required.", error);
    }

    [Theory]
    [InlineData("clear", false)]
    [InlineData("clear", true)]
    [InlineData("replace-item", false)]
    [InlineData("replace-item", true)]
    [InlineData("replace-list", false)]
    [InlineData("replace-list", true)]
    public void ExistingCapturedKeyRing_IsNotPartiallyReloaded(string mutation, bool useNewKey)
    {
        var options = Options();
        var verifier = new SourceIdentityBindingVerifier(options);
        if (mutation == "clear") options.BindingSigningKeys.Clear();
        if (mutation == "replace-item") options.BindingSigningKeys[0] = NewKey;
        if (mutation == "replace-list") options.BindingSigningKeys = [NewKey];

        Assert.Equal(!useNewKey, verifier.TryValidate(SignedContext(useNewKey ? NewKey : OldKey).Request,
            ProjectPath, Identity, out var error));
        if (useNewKey) Assert.NotNull(error);
        else Assert.Null(error);
    }

    [Fact]
    public void ExplicitUnsignedConstruction_RemainsUnsignedUntilVerifierIsReplaced()
    {
        var options = new SourceMutationLockOptions();
        var verifier = new SourceIdentityBindingVerifier(options);
        options.RequireSignedBindings = true;
        options.BindingSigningKeys = [OldKey];

        Assert.True(verifier.TryValidate(new DefaultHttpContext().Request, ProjectPath, null, out var error));
        Assert.Null(error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewCoherentlyConfiguredInstance_AdoptsItsOwnPolicy(bool requireSigned)
    {
        var options = Options();
        options.RequireSignedBindings = requireSigned;
        options.BindingSignatureHeaderName = OtherHeader;
        options.BindingSigningKeys = [NewKey];
        var verifier = new SourceIdentityBindingVerifier(options);
        var context = requireSigned ? SignedContext(NewKey, OtherHeader) : new DefaultHttpContext();

        Assert.True(verifier.TryValidate(context.Request, ProjectPath, Identity, out var error));
        Assert.Null(error);
    }

    public static TheoryData<string, string> HttpCases => new()
    {
        { "/api/jobs", "disable-missing" }, { "/api/agent/run", "disable-missing" },
        { "/api/jobs", "disable-malformed" }, { "/api/agent/run", "disable-malformed" },
        { "/api/jobs", "header-old" }, { "/api/agent/run", "header-old" },
        { "/api/jobs", "header-new" }, { "/api/agent/run", "header-new" },
        { "/api/jobs", "key-old" }, { "/api/agent/run", "key-old" },
        { "/api/jobs", "key-new" }, { "/api/agent/run", "key-new" }
    };

    [Theory]
    [MemberData(nameof(HttpCases))]
    public async Task ActualHttp_OriginalOptionsCannotChangeConstructedBindingPolicy(string endpoint, string mutation)
    {
        var store = new NoMutationStore();
        using var factory = CreateFactory(store);
        using var client = factory.CreateClient();
        var options = factory.Services.GetRequiredService<SourceMutationLockOptions>();
        var verifier = factory.Services.GetRequiredService<SourceIdentityBindingVerifier>();
        Assert.Same(verifier, factory.Services.GetRequiredService<SourceIdentityBindingVerifier>());
        Mutate(options, mutation);
        using var request = HttpRequest(endpoint, mutation);
        using var response = await client.SendAsync(request);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.NotNull(problem);
        Assert.Equal(Correlation, Assert.Single(response.Headers.GetValues(CorrelationIdMiddleware.HeaderName)));
        Assert.Equal(0, store.ReadCount);
        Assert.Equal(0, store.WriteCount);
        Assert.False(response.Headers.Contains("Idempotency-Replayed"));
        var bindingAccepted = mutation is "header-old" or "key-old";
        if (bindingAccepted)
        {
            // A distinct existing rejection after HMAC validation proves reachability without
            // granting a job or executing an orchestrator against any filesystem/provider.
            Assert.Equal(endpoint == "/api/jobs" ? HttpStatusCode.BadRequest : HttpStatusCode.Forbidden,
                response.StatusCode);
            Assert.Equal(endpoint == "/api/jobs" ? "无效的 Idempotency-Key" : "同步 Agent 执行已禁用", problem.Title);
        }
        else
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("无效的源码身份绑定", problem.Title);
        }
    }

    [Theory]
    [InlineData("/api/jobs")]
    [InlineData("/api/agent/run")]
    public async Task ActualHttp_AuthenticationStillRejectsBeforeBindingOrMutation(string endpoint)
    {
        var store = new NoMutationStore();
        using var factory = CreateFactory(store);
        using var client = factory.CreateClient();
        _ = factory.Services.GetRequiredService<SourceIdentityBindingVerifier>();
        factory.Services.GetRequiredService<SourceMutationLockOptions>().RequireSignedBindings = false;
        using var request = HttpRequest(endpoint, "disable-missing");
        request.Headers.Authorization = null;
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, store.ReadCount);
        Assert.Equal(0, store.WriteCount);
    }

    private static SourceMutationLockOptions Options() => new()
    {
        IdentityMode = SourceMutationLockIdentityMode.Explicit,
        RequireSignedBindings = true,
        BindingSignatureHeaderName = Header,
        BindingSigningKeys = [OldKey]
    };

    private static string Signature(string key) =>
        SourceIdentityBindingVerifier.CreateSignature(key, ProjectPath, Identity);

    private static DefaultHttpContext SignedContext(string key, string header = Header)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[header] = Signature(key);
        return context;
    }

    private static void Mutate(SourceMutationLockOptions options, string mutation)
    {
        if (mutation.StartsWith("disable-", StringComparison.Ordinal)) options.RequireSignedBindings = false;
        if (mutation.StartsWith("header-", StringComparison.Ordinal)) options.BindingSignatureHeaderName = OtherHeader;
        if (mutation.StartsWith("key-", StringComparison.Ordinal)) options.BindingSigningKeys = [NewKey];
    }

    private static HttpRequestMessage HttpRequest(string endpoint, string mutation)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new
            {
                task = "Synthetic binding policy test only",
                projectPath = ProjectPath,
                sourceIdentity = Identity,
                commitChanges = false
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        request.Headers.Add(CorrelationIdMiddleware.HeaderName, Correlation);
        if (mutation != "disable-missing")
            request.Headers.Add(mutation == "header-new" ? OtherHeader : Header,
                mutation == "disable-malformed" ? "v1=invalid" : Signature(mutation == "key-new" ? NewKey : OldKey));
        return request;
    }

    private static WebApplicationFactory<Program> CreateFactory(NoMutationStore store) =>
        new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("AgentHost:Role", "Combined");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentHost:Role"] = "Combined",
                    ["SourceMutationLock:IdentityMode"] = "Explicit",
                    ["SourceMutationLock:RequireSignedBindings"] = "true",
                    ["SourceMutationLock:BindingSignatureHeaderName"] = Header,
                    ["SourceMutationLock:BindingSigningKeys:0"] = OldKey,
                    ["AgentApi:RequireApiKey"] = "true",
                    ["AgentApi:EnableSynchronousRuns"] = "false",
                    ["AgentApi:RequireIdempotencyKeyForMutations"] = "true",
                    ["AgentApi:Credentials:0:ApiKey"] = ApiKey,
                    ["AgentApi:Credentials:0:CredentialIdSha256"] = new string('c', 64),
                    ["AgentApi:Credentials:0:TenantIdSha256"] = new string('a', 64),
                    ["AgentApi:Credentials:0:PrincipalIdSha256"] = new string('b', 64),
                    ["AgentApi:Credentials:0:Scopes:0"] = "JobsRead",
                    ["AgentApi:Credentials:0:Scopes:1"] = "JobsSubmit",
                    ["AgentApi:GlobalPermitLimit"] = "100",
                    ["AgentApi:JobSubmissionPermitLimit"] = "100"
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAgentJobStore>();
                services.AddSingleton<IAgentJobStore>(store);
            });
        });

    private sealed class NoMutationStore : IAgentJobStore
    {
        private int _reads;
        private int _writes;
        public int ReadCount => Volatile.Read(ref _reads);
        public int WriteCount => Volatile.Read(ref _writes);
        public bool SupportsDistributedLeases => true;
        public bool SupportsDurableDecisionIdempotency => true;
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([]);
        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _reads);
            throw new InvalidOperationException("Synthetic test does not authorize job reads.");
        }
        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _writes);
            throw new InvalidOperationException("Synthetic test does not authorize job writes.");
        }
    }
}

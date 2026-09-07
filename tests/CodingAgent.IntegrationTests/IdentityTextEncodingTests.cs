using System.Security.Cryptography;
using System.Text;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Idempotency;
using CodingAgent.Api.Security;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace CodingAgent.IntegrationTests;

public sealed class IdentityTextEncodingTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 7, 0, 0, 0, TimeSpan.Zero);
    private static readonly AgentResourceOwner Owner = new(new string('a', 64), new string('b', 64));
    private static readonly string[] Namespaces =
    [
        "agent-api-idempotency-key/v2",
        "agent-job-decision-idempotency-key/v1",
        "agent-api-conversation-message-idempotency-key/v1"
    ];

    public static TheoryData<int> MalformedCases => new(Enumerable.Range(0, 12));
    public static TheoryData<int, int> MalformedConfigurationCases => Matrix(3);
    public static TheoryData<int, int> MalformedRequestCases => Matrix(5);

    private static TheoryData<int, int> Matrix(int variants)
    {
        var data = new TheoryData<int, int>();
        for (var id = 0; id < 12; id++)
            for (var variant = 0; variant < variants; variant++)
                data.Add(id, variant);
        return data;
    }

    [Theory]
    [MemberData(nameof(MalformedCases))]
    public void KeyValidators_RejectMalformedUtf16(int id)
    {
        var key = Malformed(id);
        Assert.False(AgentApiOptions.IsValidApiKeyValue(key));
        Assert.False(AgentCommandApprovalOperatorOptions.IsValidApiKeyValue(key));
    }

    [Theory]
    [MemberData(nameof(MalformedConfigurationCases))]
    public void Configuration_RejectsMalformedKeyBeforeHashing(int id, int plane)
    {
        var key = Malformed(id);
        if (plane == 2)
        {
            var options = OperatorOptions(key);
            Assert.Throws<InvalidOperationException>(() => new CommandApprovalOperatorCredentialResolver(options, new FixedClock()));
            Assert.False(options.HasValidScopedCredentials());
            Assert.False(options.HasStrongApiKeys());
        }
        else
        {
            var options = ApiOptions(key, legacy: plane == 1);
            Assert.Throws<InvalidOperationException>(() => new ApiKeyCredentialResolver(options));
            Assert.False(options.HasValidConfiguredCredentials(allowLegacy: true));
            Assert.False(options.HasStrongApiKeys());
        }
    }

    [Theory]
    [MemberData(nameof(MalformedRequestCases))]
    public void Resolver_DoesNotAuthenticateReplacementFallbackAlias(int id, int path)
    {
        var malformed = Malformed(id);
        var configured = Replacement(malformed);
        Assert.NotEqual(configured, malformed);
        Assert.Equal(Encoding.UTF8.GetBytes(configured), Encoding.UTF8.GetBytes(malformed));
        if (path == 4)
        {
            var resolver = new CommandApprovalOperatorCredentialResolver(OperatorOptions(configured), new FixedClock());
            var rejectedContext = Context(malformed, operatorPlane: true);
            var rejected = resolver.Resolve(rejectedContext);
            Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, rejected.Status);
            Assert.Null(rejected.ActorSha256);
            Assert.Null(rejected.CredentialIdSha256);
            Assert.Null(rejected.AuthenticatedPartitionKey);
            Assert.Equal(rejected, resolver.Resolve(rejectedContext));
            var accepted = resolver.Resolve(Context(configured, operatorPlane: true));
            Assert.True(accepted.CanGrant);
            Assert.Equal(new string('d', 64), accepted.ActorSha256);
        }
        else
        {
            var resolver = new ApiKeyCredentialResolver(ApiOptions(configured, legacy: path >= 2));
            var rejectedContext = Context(malformed, bearer: path % 2 == 1);
            var rejected = resolver.Resolve(rejectedContext);
            Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, rejected.Status);
            Assert.Null(rejected.Principal);
            Assert.Null(rejected.AuthenticatedPartitionKey);
            Assert.Equal(rejected, resolver.Resolve(rejectedContext));
            var accepted = resolver.Resolve(Context(configured, bearer: path % 2 == 1));
            Assert.True(accepted.IsAuthenticated);
            if (path < 2) Assert.Equal(Owner, accepted.Principal!.Owner);
            else Assert.Equal(Hash(configured), accepted.Principal!.CredentialIdSha256);
        }
    }

    [Theory]
    [MemberData(nameof(MalformedCases))]
    public void IdempotencyValidator_RejectsMalformedUtf16WithoutEchoingInput(int id)
    {
        var key = Malformed(id);
        Assert.False(PrincipalScopedIdempotency.TryValidate(key, out var error));
        Assert.Equal("Idempotency-Key must contain well-formed Unicode text.", error);
        var exception = Assert.Throws<AgentApiInvalidIdempotencyKeyException>(() =>
            PrincipalScopedIdempotency.ReadSingleValue(new StringValues(key)));
        Assert.Equal(error, exception.Message);
    }

    [Theory]
    [MemberData(nameof(MalformedCases))]
    public void IdempotencyHash_RejectsMalformedKeyInsteadOfAliasingReplacement(int id)
    {
        var key = Malformed(id);
        var expected = PrincipalScopedIdempotency.CreateKeyHash(Replacement(key), Owner, Namespaces[0]);
        Assert.Equal(64, expected.Length);
        Assert.Throws<AgentApiInvalidIdempotencyKeyException>(() =>
            PrincipalScopedIdempotency.CreateKeyHash(key, Owner, Namespaces[0]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Namespace_RejectsLossyAsciiRatherThanAliasing(int id)
    {
        var ns = id switch
        {
            0 => "agent-\u00e9/v1",
            1 => "agent-\u4e2d/v1",
            2 => "agent-\ufffd/v1",
            3 => "agent-\U0001f642/v1",
            4 => "agent-\ud800/v1",
            _ => "agent-\udc00/v1"
        };
        var ascii = Encoding.ASCII.GetString(Encoding.ASCII.GetBytes(ns));
        Assert.NotEqual(ns, ascii);
        Assert.Equal(64, PrincipalScopedIdempotency.CreateKeyHash("key", Owner, ascii).Length);
        var exception = Assert.Throws<ArgumentException>(() =>
            PrincipalScopedIdempotency.CreateKeyHash("key", Owner, ns));
        Assert.Equal("namespaceVersion", exception.ParamName);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void ValidUnicode_RetainsCredentialIdentityAndIdempotencyBytes(int id)
    {
        var key = new string('k', 32) + (id switch
        {
            0 => "plain",
            1 => "\ufffd",
            2 => "\u00e9",
            3 => "e\u0301",
            4 => "\U0001f642",
            _ => "\u4e2d\U0010ffff"
        });
        Assert.True(AgentApiOptions.IsValidApiKeyValue(key));
        Assert.True(AgentCommandApprovalOperatorOptions.IsValidApiKeyValue(key));
        Assert.True(PrincipalScopedIdempotency.TryValidate(key, out var error));
        Assert.Empty(error);
        Assert.Equal(key, PrincipalScopedIdempotency.ReadSingleValue(new StringValues(key)));
        for (var legacy = 0; legacy < 2; legacy++)
        {
            var options = ApiOptions(key, legacy == 1);
            Assert.True(options.HasValidConfiguredCredentials(allowLegacy: true));
            var resolver = new ApiKeyCredentialResolver(options);
            var accepted = resolver.Resolve(Context(key));
            Assert.True(accepted.IsAuthenticated);
            Assert.Equal(accepted.Principal, resolver.Resolve(Context(key, bearer: true)).Principal);
            Assert.Equal(legacy == 1 ? Hash(key) : new string('c', 64), accepted.Principal!.CredentialIdSha256);
            if (legacy == 0) Assert.Equal(Owner, accepted.Principal.Owner);
        }
        var operatorOptions = OperatorOptions(key);
        Assert.True(operatorOptions.HasValidScopedCredentials());
        var operatorResolver = new CommandApprovalOperatorCredentialResolver(operatorOptions, new FixedClock());
        var operatorResult = operatorResolver.Resolve(Context(key, operatorPlane: true));
        Assert.True(operatorResult.CanGrant);
        Assert.Equal(new string('c', 64), operatorResult.CredentialIdSha256);
        Assert.Equal(new string('d', 64), operatorResult.ActorSha256);
        foreach (var ns in Namespaces)
            Assert.Equal(Hash(ns + "\n" + Owner.TenantIdSha256 + "\n" + Owner.PrincipalIdSha256 + "\n" + key),
                PrincipalScopedIdempotency.CreateKeyHash(key, Owner, ns));
    }

    [Theory]
    [InlineData(31, false)]
    [InlineData(32, true)]
    [InlineData(4096, true)]
    [InlineData(4097, false)]
    public void CredentialByteLimits_AreNotUtf16LengthLimits(int bytes, bool accepted)
    {
        var key = new string('a', bytes - 4) + "\U0001f642";
        Assert.Equal(bytes, Encoding.UTF8.GetByteCount(key));
        Assert.Equal(accepted, AgentApiOptions.IsValidApiKeyValue(key));
        Assert.Equal(accepted, AgentCommandApprovalOperatorOptions.IsValidApiKeyValue(key));
    }

    [Theory]
    [InlineData(255, true)]
    [InlineData(256, true)]
    [InlineData(257, false)]
    public void IdempotencyByteLimit_IsUnchanged(int bytes, bool accepted)
    {
        var key = new string('a', bytes - 4) + "\U0001f642";
        Assert.Equal(accepted, PrincipalScopedIdempotency.TryValidate(key, out var error));
        Assert.Equal(accepted ? string.Empty : "Idempotency-Key cannot exceed 256 UTF-8 bytes.", error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ExistingHeaderRestrictions_AreRetained(int id)
    {
        var key = id switch
        {
            0 => "",
            1 => "short",
            2 => new string('k', 32) + ",",
            3 => new string('k', 32) + "\n",
            _ => new string('k', 32) + "\0"
        };
        Assert.False(AgentApiOptions.IsValidApiKeyValue(key));
        Assert.False(AgentCommandApprovalOperatorOptions.IsValidApiKeyValue(key));
        if (id != 1) Assert.False(PrincipalScopedIdempotency.TryValidate(key, out _));
    }

    [Fact]
    public void ValidUnicode_IsNotNormalizedAndDistinctOwnersRemainDistinct()
    {
        var composed = new string('k', 32) + "\u00e9";
        var decomposed = new string('k', 32) + "e\u0301";
        var options = ApiOptions(composed);
        options.Credentials.Add(new AgentApiCredentialOptions
        {
            ApiKey = decomposed,
            CredentialIdSha256 = new string('e', 64),
            TenantIdSha256 = new string('a', 64),
            PrincipalIdSha256 = new string('f', 64),
            Scopes = [AgentApiScope.JobsRead]
        });
        Assert.True(options.HasValidScopedCredentials());
        var resolver = new ApiKeyCredentialResolver(options);
        var first = resolver.Resolve(Context(composed)).Principal!;
        var second = resolver.Resolve(Context(decomposed)).Principal!;
        Assert.NotEqual(first.Owner, second.Owner);
        Assert.NotEqual(first.AuthenticatedPartitionKey, second.AuthenticatedPartitionKey);
        Assert.NotEqual(PrincipalScopedIdempotency.CreateKeyHash(composed, Owner, Namespaces[0]),
            PrincipalScopedIdempotency.CreateKeyHash(decomposed, Owner, Namespaces[0]));
        Assert.NotEqual(PrincipalScopedIdempotency.CreateKeyHash(composed, first.Owner, Namespaces[0]),
            PrincipalScopedIdempotency.CreateKeyHash(composed, second.Owner, Namespaces[0]));
    }

    [Theory]
    [InlineData(0, "fb58672d5b239d5741e1a094dbcb01b182fe528d3931713fbb60864653827058")]
    [InlineData(1, "5324d69111d03a868725abdc317adf46c6c27793f41017588400883c4262a608")]
    [InlineData(2, "f5616bd59f3842b8dc2dff7514134cbcd2f09bc2849ea33ba1b23831ef8c72a2")]
    public void EstablishedNamespaces_KeepGoldenHash(int id, string expected) =>
        Assert.Equal(expected, PrincipalScopedIdempotency.CreateKeyHash("stable-\ufffd-\U0001f642", Owner, Namespaces[id]));

    private static string Malformed(int id)
    {
        var prefix = new string('k', 32);
        return id switch
        {
            0 => "\ud800" + prefix,
            1 => prefix + "\ud800",
            2 => prefix + "\ud800end",
            3 => "\udc00" + prefix,
            4 => prefix + "\udc00",
            5 => prefix + "\udc00end",
            6 => prefix + "\udc00\ud800",
            7 => prefix + "\ud800\udbff",
            8 => prefix + "\udc00\udfff",
            9 => prefix + "\ud800a\udc00",
            10 => prefix + "\ud800\ud800\udc00",
            11 => prefix + "\ud800\udc00\udfff",
            _ => throw new ArgumentOutOfRangeException(nameof(id))
        };
    }

    private static AgentApiOptions ApiOptions(string key, bool legacy = false) => new()
    {
        RequireApiKey = true,
        ApiKey = legacy ? key : string.Empty,
        Credentials = legacy ? [] : [new AgentApiCredentialOptions
        {
            ApiKey = key, CredentialIdSha256 = new string('c', 64),
            TenantIdSha256 = Owner.TenantIdSha256, PrincipalIdSha256 = Owner.PrincipalIdSha256,
            Scopes = [AgentApiScope.JobsRead]
        }]
    };

    private static AgentCommandApprovalOperatorOptions OperatorOptions(string key) => new()
    {
        Enabled = true,
        Credentials = [new AgentCommandApprovalOperatorCredentialOptions
        {
            ApiKey = key, CredentialIdSha256 = new string('c', 64), ActorSha256 = new string('d', 64),
            Role = CommandApprovalOperatorRole.Approver, ProjectScopeSha256 = new string('e', 64),
            NotBeforeUtc = Now.AddHours(-1), ExpiresAtUtc = Now.AddHours(1)
        }]
    };

    private static DefaultHttpContext Context(string key, bool bearer = false, bool operatorPlane = false)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[operatorPlane ? "X-Agent-Command-Approval-Operator-Key" : bearer ? "Authorization" : "X-Agent-Api-Key"] =
            bearer ? "Bearer " + key : key;
        return context;
    }

    private static string Replacement(string value) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(value));
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

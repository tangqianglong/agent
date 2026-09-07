using CodingAgent.Api.Security;
using CodingAgent.Application.Configuration;
using Microsoft.AspNetCore.Http;

namespace CodingAgent.IntegrationTests;

public sealed class SourceIdentityBindingVerifierTests
{
    private const string HeaderName = "X-Agent-Source-Binding-Signature";
    private const string ProjectPath = "/workspace/repositories/repo-42";
    private const string SourceIdentity = "tenant-a/storage-7/repository-42";

    [Fact]
    public void ValidRotatedKeyAndNormalizedIdentity_AreAccepted()
    {
        var oldKey = new string('o', 32);
        var verifier = CreateVerifier(new string('n', 32), oldKey);
        var context = new DefaultHttpContext();
        context.Request.Headers[HeaderName] = SourceIdentityBindingVerifier.CreateSignature(
            oldKey,
            ProjectPath,
            "  tenant-a/storage-7/repository-42  ");

        var accepted = verifier.TryValidate(
            context.Request,
            ProjectPath,
            SourceIdentity,
            out var error);

        Assert.True(accepted);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("/workspace/repositories/repo-43", SourceIdentity)]
    [InlineData(ProjectPath, "tenant-b/storage-7/repository-42")]
    public void SignatureCannotBeReboundToAnotherPathOrIdentity(string projectPath, string sourceIdentity)
    {
        var key = new string('k', 32);
        var verifier = CreateVerifier(key);
        var context = new DefaultHttpContext();
        context.Request.Headers[HeaderName] = SourceIdentityBindingVerifier.CreateSignature(
            key,
            ProjectPath,
            SourceIdentity);

        var accepted = verifier.TryValidate(
            context.Request,
            projectPath,
            sourceIdentity,
            out var error);

        Assert.False(accepted);
        Assert.Contains("invalid", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MissingOrMalformedHeaderFailsClosed()
    {
        var verifier = CreateVerifier(new string('k', 32));
        var context = new DefaultHttpContext();

        Assert.False(verifier.TryValidate(
            context.Request,
            ProjectPath,
            SourceIdentity,
            out var missingError));
        Assert.Contains(HeaderName, missingError, StringComparison.Ordinal);

        context.Request.Headers[HeaderName] = "v1=not-a-signature";
        Assert.False(verifier.TryValidate(
            context.Request,
            ProjectPath,
            SourceIdentity,
            out var malformedError));
        Assert.Contains("64 hexadecimal", malformedError, StringComparison.Ordinal);
    }

    private static SourceIdentityBindingVerifier CreateVerifier(params string[] keys) =>
        new(new SourceMutationLockOptions
        {
            IdentityMode = SourceMutationLockIdentityMode.Explicit,
            RequireSignedBindings = true,
            BindingSignatureHeaderName = HeaderName,
            BindingSigningKeys = [.. keys]
        });
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Security;

namespace CodingAgent.UnitTests;

public sealed class DeveloperReceiptAuthenticationTests
{
    private static readonly Guid WorkspaceId =
        Guid.Parse("4ccf64e4-29f7-462b-a349-c04ca11cdf7e");
    private static readonly Guid WorkspaceGeneration =
        Guid.Parse("df88c92a-6044-438a-8c24-febf192541f2");
    private const string SessionIdentity =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string WorkspaceSnapshot =
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void CommandV3_RealP256SignatureRoundTrips()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("command");
        using var authenticator = fixture.CreateAuthenticator(
            key,
            bundleSequence: 7,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var operation = CreateCommandOperation("build");
        var command = CreateCommand("build", "compiled");

        var receipt = DeveloperCommandVerificationReceiptProtocol.CreateAuthenticated(
            "build",
            SessionIdentity,
            operation,
            command,
            WorkspaceSnapshot,
            authenticator);

        Assert.Equal(DeveloperCommandVerificationReceiptProtocol.AuthenticatedSchemaVersion, receipt.SchemaVersion);
        Assert.Equal(EcdsaDeveloperReceiptAuthenticator.AuthenticationContractId, receipt.AuthenticationContractId);
        Assert.Equal(EcdsaDeveloperReceiptAuthenticator.Algorithm, receipt.AuthenticationAlgorithm);
        Assert.Equal(key.KeyId, receipt.AuthenticationKeyId);
        Assert.Equal(7, receipt.AuthenticationTrustBundleSequence);
        Assert.True(DeveloperCommandVerificationReceiptProtocol.MatchesAuthenticated(
            receipt,
            "build",
            SessionIdentity,
            operation,
            command,
            WorkspaceSnapshot,
            authenticator));
    }

    [Fact]
    public void PatchV3_RealP256SignatureRoundTrips()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("patch");
        using var authenticator = fixture.CreateAuthenticator(
            key,
            bundleSequence: 3,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var changes = CreateChanges();
        var operation = CreatePatchOperation();

        var receipt = DeveloperPatchVerificationReceiptProtocol.CreateAuthenticated(
            SessionIdentity,
            operation,
            changes,
            WorkspaceSnapshot,
            authenticator);

        Assert.Equal(DeveloperPatchVerificationReceiptProtocol.AuthenticatedSchemaVersion, receipt.SchemaVersion);
        Assert.True(DeveloperPatchVerificationReceiptProtocol.MatchesAuthenticated(
            receipt,
            SessionIdentity,
            operation,
            changes,
            WorkspaceSnapshot,
            authenticator));
        Assert.True(DeveloperPatchVerificationReceiptProtocol.MatchesAuthenticatedBoundMetadata(
            receipt,
            SessionIdentity,
            operation,
            authenticator));
    }

    [Fact]
    public async Task CommandAndPatchV3_AsyncCreationPreservesAuthenticatedVerificationContract()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("async-protocol");
        using var authenticator = fixture.CreateAuthenticator(
            key,
            bundleSequence: 9,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var commandOperation = CreateCommandOperation("build");
        var command = CreateCommand("build", "compiled async");
        var patchOperation = CreatePatchOperation();
        var changes = CreateChanges();

        var commandReceipt = await DeveloperCommandVerificationReceiptProtocol.CreateAuthenticatedAsync(
            "build",
            SessionIdentity,
            commandOperation,
            command,
            WorkspaceSnapshot,
            authenticator,
            CancellationToken.None);
        var patchReceipt = await DeveloperPatchVerificationReceiptProtocol.CreateAuthenticatedAsync(
            SessionIdentity,
            patchOperation,
            changes,
            WorkspaceSnapshot,
            authenticator,
            CancellationToken.None);

        Assert.Equal(DeveloperCommandVerificationReceiptProtocol.AuthenticatedSchemaVersion, commandReceipt.SchemaVersion);
        Assert.Equal(DeveloperPatchVerificationReceiptProtocol.AuthenticatedSchemaVersion, patchReceipt.SchemaVersion);
        Assert.Equal(9, commandReceipt.AuthenticationTrustBundleSequence);
        Assert.Equal(9, patchReceipt.AuthenticationTrustBundleSequence);
        Assert.True(DeveloperCommandVerificationReceiptProtocol.MatchesAuthenticated(
            commandReceipt,
            "build",
            SessionIdentity,
            commandOperation,
            command,
            WorkspaceSnapshot,
            authenticator));
        Assert.True(DeveloperPatchVerificationReceiptProtocol.MatchesAuthenticated(
            patchReceipt,
            SessionIdentity,
            patchOperation,
            changes,
            WorkspaceSnapshot,
            authenticator));
    }

    [Fact]
    public void PublicV2RebindingAfterPayloadTamper_DoesNotForgeV3CommandReceipt()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("tamper");
        using var authenticator = fixture.CreateAuthenticator(
            key,
            bundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var operation = CreateCommandOperation("build");
        var command = CreateCommand("build", "original output");
        var receipt = DeveloperCommandVerificationReceiptProtocol.CreateAuthenticated(
            "build",
            SessionIdentity,
            operation,
            command,
            WorkspaceSnapshot,
            authenticator);

        command.StandardOutput = "attacker-controlled output";
        var publiclyRecomputed = DeveloperCommandVerificationReceiptProtocol.Create(
            "build",
            SessionIdentity,
            operation,
            command,
            WorkspaceSnapshot);
        receipt.BindingSha256 = publiclyRecomputed.BindingSha256;

        Assert.False(DeveloperCommandVerificationReceiptProtocol.MatchesAuthenticated(
            receipt,
            "build",
            SessionIdentity,
            operation,
            command,
            WorkspaceSnapshot,
            authenticator));
    }

    [Fact]
    public void CommandAndPatchAuthenticationMetadata_CannotBeSubstitutedAcrossReceiptTypes()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("domain-separation");
        using var authenticator = fixture.CreateAuthenticator(
            key,
            bundleSequence: 2,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var commandOperation = CreateCommandOperation("test");
        var command = CreateCommand("test", "passed");
        var commandReceipt = DeveloperCommandVerificationReceiptProtocol.CreateAuthenticated(
            "test", SessionIdentity, commandOperation, command, WorkspaceSnapshot, authenticator);
        var changes = CreateChanges();
        var patchOperation = CreatePatchOperation();
        var patchReceipt = DeveloperPatchVerificationReceiptProtocol.CreateAuthenticated(
            SessionIdentity, patchOperation, changes, WorkspaceSnapshot, authenticator);

        CopyAuthentication(commandReceipt, patchReceipt);
        Assert.False(DeveloperPatchVerificationReceiptProtocol.MatchesAuthenticated(
            patchReceipt,
            SessionIdentity,
            patchOperation,
            changes,
            WorkspaceSnapshot,
            authenticator));

        var freshPatchReceipt = DeveloperPatchVerificationReceiptProtocol.CreateAuthenticated(
            SessionIdentity, patchOperation, changes, WorkspaceSnapshot, authenticator);
        CopyAuthentication(freshPatchReceipt, commandReceipt);
        Assert.False(DeveloperCommandVerificationReceiptProtocol.MatchesAuthenticated(
            commandReceipt,
            "test",
            SessionIdentity,
            commandOperation,
            command,
            WorkspaceSnapshot,
            authenticator));
    }

    [Theory]
    [InlineData("not-base64")]
    [InlineData("")]
    [InlineData("AQ==")]
    public void MalformedSignature_IsRejected(string signature)
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("malformed-signature");
        using var authenticator = fixture.CreateAuthenticator(
            key,
            bundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var operation = CreateCommandOperation("build");
        var command = CreateCommand("build", "compiled");
        var receipt = DeveloperCommandVerificationReceiptProtocol.CreateAuthenticated(
            "build", SessionIdentity, operation, command, WorkspaceSnapshot, authenticator);
        receipt.AuthenticationSignatureBase64 = signature;

        Assert.False(DeveloperCommandVerificationReceiptProtocol.MatchesAuthenticated(
            receipt,
            "build",
            SessionIdentity,
            operation,
            command,
            WorkspaceSnapshot,
            authenticator));
    }

    [Fact]
    public void UnknownKeyIdAndFutureBundleSequence_AreRejected()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("routing-metadata");
        using var authenticator = fixture.CreateAuthenticator(
            key,
            bundleSequence: 4,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var operation = CreateCommandOperation("build");
        var command = CreateCommand("build", "compiled");
        var receipt = DeveloperCommandVerificationReceiptProtocol.CreateAuthenticated(
            "build", SessionIdentity, operation, command, WorkspaceSnapshot, authenticator);

        receipt.AuthenticationKeyId = new string('b', 64);
        Assert.False(DeveloperCommandVerificationReceiptProtocol.MatchesAuthenticated(
            receipt, "build", SessionIdentity, operation, command, WorkspaceSnapshot, authenticator));

        receipt = DeveloperCommandVerificationReceiptProtocol.CreateAuthenticated(
            "build", SessionIdentity, operation, command, WorkspaceSnapshot, authenticator);
        receipt.AuthenticationTrustBundleSequence = 5;
        Assert.False(DeveloperCommandVerificationReceiptProtocol.MatchesAuthenticated(
            receipt, "build", SessionIdentity, operation, command, WorkspaceSnapshot, authenticator));
    }

    [Fact]
    public void RotationOverlap_NewVerifierAcceptsOldReceiptAndNewSignerIssuesNewReceipt()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var oldKey = fixture.CreateKey("old");
        var newKey = fixture.CreateKey("new");
        var operation = CreateCommandOperation("build");
        var command = CreateCommand("build", "compiled");
        DeveloperCommandVerificationReceipt oldReceipt;
        using (var oldAuthenticator = fixture.CreateAuthenticator(
            oldKey,
            bundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(oldKey)))
        {
            oldReceipt = DeveloperCommandVerificationReceiptProtocol.CreateAuthenticated(
                "build", SessionIdentity, operation, command, WorkspaceSnapshot, oldAuthenticator);
        }

        using var rotatedAuthenticator = fixture.CreateAuthenticator(
            newKey,
            bundleSequence: 2,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(oldKey),
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(newKey));
        var newReceipt = DeveloperCommandVerificationReceiptProtocol.CreateAuthenticated(
            "build", SessionIdentity, operation, command, WorkspaceSnapshot, rotatedAuthenticator);

        Assert.True(DeveloperCommandVerificationReceiptProtocol.MatchesAuthenticated(
            oldReceipt,
            "build",
            SessionIdentity,
            operation,
            command,
            WorkspaceSnapshot,
            rotatedAuthenticator));
        Assert.Equal(1, oldReceipt.AuthenticationTrustBundleSequence);
        Assert.Equal(2, newReceipt.AuthenticationTrustBundleSequence);
        Assert.True(DeveloperCommandVerificationReceiptProtocol.MatchesAuthenticated(
            newReceipt,
            "build",
            SessionIdentity,
            operation,
            command,
            WorkspaceSnapshot,
            rotatedAuthenticator));
    }

    [Fact]
    public void RevokedHistoricalKey_FailsClosedAfterRotation()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var oldKey = fixture.CreateKey("revoked-old");
        var newKey = fixture.CreateKey("active-new");
        var operation = CreateCommandOperation("test");
        var command = CreateCommand("test", "passed");
        DeveloperCommandVerificationReceipt oldReceipt;
        using (var oldAuthenticator = fixture.CreateAuthenticator(
            oldKey,
            bundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(oldKey)))
        {
            oldReceipt = DeveloperCommandVerificationReceiptProtocol.CreateAuthenticated(
                "test", SessionIdentity, operation, command, WorkspaceSnapshot, oldAuthenticator);
        }

        using var rotatedAuthenticator = fixture.CreateAuthenticator(
            newKey,
            bundleSequence: 2,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(
                oldKey,
                DeveloperReceiptAuthenticationTestFixture.NowUtc),
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(newKey));

        Assert.False(DeveloperCommandVerificationReceiptProtocol.MatchesAuthenticated(
            oldReceipt,
            "test",
            SessionIdentity,
            operation,
            command,
            WorkspaceSnapshot,
            rotatedAuthenticator));
    }

    [Fact]
    public void LoadingRejectsRollbackBelowMinimumSequenceAndDigestDrift()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("load-policy");
        var trusted = new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key);
        var rollbackOptions = fixture.CreateOptions(
            key,
            bundleSequence: 2,
            minimumBundleSequence: 3,
            trusted);
        Assert.Throws<InvalidOperationException>(() =>
            EcdsaDeveloperReceiptAuthenticator.Load(rollbackOptions));

        var digestOptions = fixture.CreateOptions(
            key,
            bundleSequence: 3,
            minimumBundleSequence: 3,
            trusted);
        digestOptions.TrustBundleSha256 = new string('0', 64);
        Assert.Throws<InvalidOperationException>(() =>
            EcdsaDeveloperReceiptAuthenticator.Load(digestOptions));
    }

    [Fact]
    public void PrivateKeyMaterial_IsAbsentFromReceiptJsonAndFailureMessages()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("secret-leak");
        using var authenticator = fixture.CreateAuthenticator(
            key,
            bundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var receipt = DeveloperCommandVerificationReceiptProtocol.CreateAuthenticated(
            "build",
            SessionIdentity,
            CreateCommandOperation("build"),
            CreateCommand("build", "compiled"),
            WorkspaceSnapshot,
            authenticator);
        var receiptJson = JsonSerializer.Serialize(receipt);

        Assert.DoesNotContain(key.PrivateKeyPem, receiptJson, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", receiptJson, StringComparison.Ordinal);

        var options = fixture.CreateOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        options.TrustBundleSha256 = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var exception = Assert.Throws<InvalidOperationException>(() =>
            EcdsaDeveloperReceiptAuthenticator.Load(options));
        Assert.DoesNotContain(key.PrivateKeyPem, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void NumericDomainCharacters_AreCanonicalAndDomainChangesAreRejected()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("domain-character");
        using var authenticator = fixture.CreateAuthenticator(
            key,
            bundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var subject = Encoding.UTF8.GetBytes("subject");

        var authentication = authenticator.Sign("receipt-v3/type-1", subject);

        Assert.True(authenticator.Verify("receipt-v3/type-1", authentication, subject));
        Assert.False(authenticator.Verify("receipt-v3/type-2", authentication, subject));
    }

    private static DurableOperationContext CreateCommandOperation(string actionType) =>
        new(
            "developer.session.round-1",
            actionType,
            "developer-session/authentication-test",
            WorkspaceId,
            WorkspaceGeneration);

    private static DurableOperationContext CreatePatchOperation() =>
        new(
            "developer.session.round-2",
            "getdiff",
            "developer-session/authentication-test",
            WorkspaceId,
            WorkspaceGeneration);

    private static CommandResult CreateCommand(string arguments, string output) => new()
    {
        Status = CommandExecutionStatus.Succeeded,
        FileName = "dotnet",
        Arguments = arguments,
        ExitCode = 0,
        StandardOutput = output,
        StandardError = string.Empty,
        Duration = TimeSpan.FromSeconds(1),
        TotalTests = arguments == "test" ? 1 : null,
        PassedTests = arguments == "test" ? 1 : null,
        FailedTests = arguments == "test" ? 0 : null,
        SkippedTests = arguments == "test" ? 0 : null
    };

    private static List<FilePatch> CreateChanges() =>
    [
        new FilePatch
        {
            FilePath = "src/Authenticated.cs",
            Operation = PatchOperation.Update,
            OriginalContentHash = new string('c', 64),
            OriginalContent = "old\n",
            NewContent = "new\n",
            UnifiedDiff = "@@ -1 +1 @@\n-old\n+new\n",
            Reason = "authenticated test"
        }
    ];

    private static void CopyAuthentication(
        DeveloperCommandVerificationReceipt source,
        DeveloperPatchVerificationReceipt destination)
    {
        destination.AuthenticationContractId = source.AuthenticationContractId;
        destination.AuthenticationAlgorithm = source.AuthenticationAlgorithm;
        destination.AuthenticationKeyId = source.AuthenticationKeyId;
        destination.AuthenticationTrustBundleSequence = source.AuthenticationTrustBundleSequence;
        destination.AuthenticationSignatureBase64 = source.AuthenticationSignatureBase64;
    }

    private static void CopyAuthentication(
        DeveloperPatchVerificationReceipt source,
        DeveloperCommandVerificationReceipt destination)
    {
        destination.AuthenticationContractId = source.AuthenticationContractId;
        destination.AuthenticationAlgorithm = source.AuthenticationAlgorithm;
        destination.AuthenticationKeyId = source.AuthenticationKeyId;
        destination.AuthenticationTrustBundleSequence = source.AuthenticationTrustBundleSequence;
        destination.AuthenticationSignatureBase64 = source.AuthenticationSignatureBase64;
    }
}

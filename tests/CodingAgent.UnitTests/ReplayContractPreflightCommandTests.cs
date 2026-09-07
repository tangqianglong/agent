using System.Text.Json;
using CodingAgent.Application.ActionJournal;
using CodingAgent.ReplayContractPreflight;

namespace CodingAgent.UnitTests;

public sealed class ReplayContractPreflightCommandTests
{
    private static readonly string TargetRoot = Path.GetFullPath(".");
    private static readonly ReplayWriterArtifactAdmissionContext Admission = new(
        AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly,
        new AgentWriterArtifactIdentity(1, new string('a', 64)));
    private static readonly string PolicyPath = Path.GetFullPath("compatibility-policy.json");
    private static readonly string PolicyDigest = new('b', 64);
    private static readonly string SignaturePath = Path.GetFullPath("compatibility-signature.json");
    private static readonly string TrustBundlePath = Path.GetFullPath("compatibility-trust-bundle.json");
    private static readonly string TrustBundleDigest = new('c', 64);
    private static readonly string TargetEnvironmentEvidencePath =
        Path.GetFullPath("target-environment-evidence.json");
    private static readonly string TargetEnvironmentEvidenceDigest = new('d', 64);
    private static readonly string TargetImageDigest = "sha256:" + new string('f', 64);
    private static readonly string TargetEnvironmentAttestationSignaturePath =
        Path.GetFullPath("target-environment-attestation-signature.json");
    private static readonly string TargetEnvironmentAttestationTrustBundlePath =
        Path.GetFullPath("target-environment-attestation-trust-bundle.json");
    private static readonly string TargetEnvironmentAttestationTrustBundleDigest = new('1', 64);
    private static readonly ReplayCommandTargetEnvironmentEvidenceContext TargetEnvironment = new(
        new AgentDeploymentRouteIdentity(
            AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
            TargetEnvironmentEvidenceDigest),
        new CommandTargetEnvironmentFingerprint(
            CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion,
            CommandTargetEnvironmentContractProtocol.DescriptorContractId,
            new string('e', 64)));

    [Fact]
    public async Task HelpReturnsZeroWithoutLoadingManifestOrSql()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var calls = 0;

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            ["--help"],
            output,
            error,
            (_, _) =>
            {
                calls++;
                throw new InvalidOperationException();
            },
            (_, _) => throw new InvalidOperationException(),
            (_, _) => Admission,
            (_, _, _, _) => TargetEnvironment,
            TimeProvider.System);

        Assert.Equal(0, exitCode);
        Assert.Equal(0, calls);
        Assert.Contains("seven required durable tables", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("Exit codes: 0 compatible", output.ToString(), StringComparison.Ordinal);
        Assert.Empty(error.ToString());
    }

    [Fact]
    public async Task MissingManifestIsUsageError()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            ["--json"],
            output,
            error,
            (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(),
            (_, _) => Admission,
            (_, _, _, _) => TargetEnvironment,
            TimeProvider.System);

        Assert.Equal(2, exitCode);
        Assert.Empty(output.ToString());
        Assert.Contains("--manifest is required", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--manifest", "reviewed.json", "--manifest", "other.json")]
    [InlineData("--manifest", "reviewed.json", "--connection-string-env", "SQL_ONE", "--connection-string-env", "SQL_TWO")]
    [InlineData("--manifest", "reviewed.json", "--timeout-seconds", "30", "--timeout-seconds", "60")]
    [InlineData("--manifest", "reviewed.json", "--json", "--json")]
    [InlineData("--help", "-h")]
    public async Task DuplicateOptionsAreUsageErrors(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var manifestLoads = 0;
        var sourceCreations = 0;

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            args,
            output,
            error,
            (_, _) =>
            {
                manifestLoads++;
                throw new InvalidOperationException();
            },
            (_, _) =>
            {
                sourceCreations++;
                throw new InvalidOperationException();
            },
            (_, _) => Admission,
            (_, _, _, _) => TargetEnvironment,
            TimeProvider.System);

        Assert.Equal(2, exitCode);
        Assert.Equal(0, manifestLoads);
        Assert.Equal(0, sourceCreations);
        Assert.Empty(output.ToString());
        Assert.Contains("specified", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("Usage:", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("other.json", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingTargetArtifactRootIsUsageErrorBeforeLoadingManifest()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var manifestLoads = 0;

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            ["--manifest", "reviewed.json"],
            output,
            error,
            (_, _) =>
            {
                manifestLoads++;
                throw new InvalidOperationException();
            },
            (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(),
            (_, _, _, _) => TargetEnvironment,
            TimeProvider.System);

        Assert.Equal(2, exitCode);
        Assert.Equal(0, manifestLoads);
        Assert.Empty(output.ToString());
        Assert.Contains("--target-artifact-root is required", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartialCompatibilityPolicyConfigurationIsUsageError(bool includePath)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var args = new List<string>
        {
            "--manifest", "reviewed.json",
            "--target-artifact-root", TargetRoot,
            "--target-environment-evidence", TargetEnvironmentEvidencePath,
            "--target-environment-evidence-sha256", TargetEnvironmentEvidenceDigest,
            "--target-image-digest", TargetImageDigest,
            "--target-environment-attestation-signature", TargetEnvironmentAttestationSignaturePath,
            "--target-environment-attestation-trust-bundle", TargetEnvironmentAttestationTrustBundlePath,
            "--target-environment-attestation-trust-bundle-sha256", TargetEnvironmentAttestationTrustBundleDigest,
            "--minimum-target-environment-attestation-sequence", "1",
            "--minimum-target-environment-trust-bundle-sequence", "1"
        };
        if (includePath)
        {
            args.Add("--compatibility-policy");
            args.Add(PolicyPath);
        }
        else
        {
            args.Add("--compatibility-policy-sha256");
            args.Add(PolicyDigest);
        }

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            args,
            output,
            error,
            (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(),
            (_, _, _, _) => TargetEnvironment,
            TimeProvider.System);

        Assert.Equal(2, exitCode);
        Assert.Empty(output.ToString());
        Assert.Contains("must be specified together", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(PolicyPath, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(PolicyDigest, error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--target-artifact-root")]
    [InlineData("--compatibility-policy")]
    [InlineData("--compatibility-policy-sha256")]
    public async Task DuplicateAdmissionOptionsAreUsageErrors(string option)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var args = new List<string>
        {
            "--manifest", "reviewed.json",
            "--target-artifact-root", TargetRoot,
            "--target-environment-evidence", TargetEnvironmentEvidencePath,
            "--target-environment-evidence-sha256", TargetEnvironmentEvidenceDigest,
            "--target-image-digest", TargetImageDigest,
            "--target-environment-attestation-signature", TargetEnvironmentAttestationSignaturePath,
            "--target-environment-attestation-trust-bundle", TargetEnvironmentAttestationTrustBundlePath,
            "--target-environment-attestation-trust-bundle-sha256", TargetEnvironmentAttestationTrustBundleDigest,
            "--minimum-target-environment-attestation-sequence", "1",
            "--minimum-target-environment-trust-bundle-sequence", "1"
        };
        switch (option)
        {
            case "--target-artifact-root":
                args.Add(option);
                args.Add(TargetRoot);
                break;
            case "--compatibility-policy":
                args.Add(option);
                args.Add(PolicyPath);
                args.Add(option);
                args.Add(PolicyPath);
                args.Add("--compatibility-policy-sha256");
                args.Add(PolicyDigest);
                break;
            default:
                args.Add("--compatibility-policy");
                args.Add(PolicyPath);
                args.Add(option);
                args.Add(PolicyDigest);
                args.Add(option);
                args.Add(PolicyDigest);
                break;
        }

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            args,
            output,
            error,
            (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(),
            (_, _, _, _) => TargetEnvironment,
            TimeProvider.System);

        Assert.Equal(2, exitCode);
        Assert.Empty(output.ToString());
        Assert.Contains("specified", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(PolicyPath, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(PolicyDigest, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectedPinnedPolicyReturnsThreeWithoutEchoingAdmissionInputs()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var sourceCreations = 0;
        var secretTargetRoot = Path.GetFullPath("sensitive-target-artifact");
        var secretPolicyPath = Path.GetFullPath("sensitive-policy.json");
        var secretPolicyDigest = new string('d', 64);
        var secretWriterDigest = new string('e', 64);

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            [
                "--manifest", "reviewed.json",
                "--target-artifact-root", secretTargetRoot,
                "--target-environment-evidence", TargetEnvironmentEvidencePath,
                "--target-environment-evidence-sha256", TargetEnvironmentEvidenceDigest,
            "--target-image-digest", TargetImageDigest,
            "--target-environment-attestation-signature", TargetEnvironmentAttestationSignaturePath,
            "--target-environment-attestation-trust-bundle", TargetEnvironmentAttestationTrustBundlePath,
            "--target-environment-attestation-trust-bundle-sha256", TargetEnvironmentAttestationTrustBundleDigest,
            "--minimum-target-environment-attestation-sequence", "1",
            "--minimum-target-environment-trust-bundle-sequence", "1",
                "--compatibility-policy", secretPolicyPath,
                "--compatibility-policy-sha256", secretPolicyDigest,
                "--compatibility-signature", SignaturePath,
                "--compatibility-trust-bundle", TrustBundlePath,
                "--compatibility-trust-bundle-sha256", TrustBundleDigest,
                "--minimum-policy-sequence", "1",
                "--minimum-trust-bundle-sequence", "1"
            ],
            output,
            error,
            (_, _) => Task.FromResult(LoadManifest()),
            (_, _) =>
            {
                sourceCreations++;
                throw new InvalidOperationException();
            },
            (_, _) => throw new ReplayWriterArtifactAdmissionException(
                ReplayWriterArtifactAdmissionFailureCode.PolicyRejected,
                AgentWriterArtifactCompatibilityPolicyFailureCode.DigestMismatch),
            (_, _, _, _) => TargetEnvironment,
            TimeProvider.System);

        Assert.Equal(3, exitCode);
        Assert.Equal(0, sourceCreations);
        Assert.Empty(output.ToString());
        Assert.Contains("compatibility_error: PolicyRejected", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("compatibility_policy_error: DigestMismatch", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretTargetRoot, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretPolicyPath, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretPolicyDigest, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(SignaturePath, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(TrustBundlePath, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(TrustBundleDigest, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretWriterDigest, error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ReplayWriterArtifactAdmissionFailureCode.TargetArtifactRejected)]
    [InlineData(ReplayWriterArtifactAdmissionFailureCode.PolicyReparsePoint)]
    [InlineData(ReplayWriterArtifactAdmissionFailureCode.PolicyReadFailed)]
    public async Task AdmissionReadOrReparseFailureReturnsFourWithoutEchoingInputs(
        ReplayWriterArtifactAdmissionFailureCode failureCode)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var sourceCreations = 0;
        var secretTargetRoot = Path.GetFullPath("sensitive-target-artifact");
        var secretPolicyPath = Path.GetFullPath("sensitive-policy.json");
        var secretPolicyDigest = new string('f', 64);

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            [
                "--manifest", "reviewed.json",
                "--target-artifact-root", secretTargetRoot,
                "--target-environment-evidence", TargetEnvironmentEvidencePath,
                "--target-environment-evidence-sha256", TargetEnvironmentEvidenceDigest,
            "--target-image-digest", TargetImageDigest,
            "--target-environment-attestation-signature", TargetEnvironmentAttestationSignaturePath,
            "--target-environment-attestation-trust-bundle", TargetEnvironmentAttestationTrustBundlePath,
            "--target-environment-attestation-trust-bundle-sha256", TargetEnvironmentAttestationTrustBundleDigest,
            "--minimum-target-environment-attestation-sequence", "1",
            "--minimum-target-environment-trust-bundle-sequence", "1",
                "--compatibility-policy", secretPolicyPath,
                "--compatibility-policy-sha256", secretPolicyDigest,
                "--compatibility-signature", SignaturePath,
                "--compatibility-trust-bundle", TrustBundlePath,
                "--compatibility-trust-bundle-sha256", TrustBundleDigest,
                "--minimum-policy-sequence", "1",
                "--minimum-trust-bundle-sequence", "1"
            ],
            output,
            error,
            (_, _) => Task.FromResult(LoadManifest()),
            (_, _) =>
            {
                sourceCreations++;
                throw new InvalidOperationException();
            },
            (_, _) => throw new ReplayWriterArtifactAdmissionException(failureCode),
            (_, _, _, _) => TargetEnvironment,
            TimeProvider.System);

        Assert.Equal(4, exitCode);
        Assert.Equal(0, sourceCreations);
        Assert.Empty(output.ToString());
        Assert.Contains($"compatibility_error: {failureCode}", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretTargetRoot, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretPolicyPath, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretPolicyDigest, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(SignaturePath, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(TrustBundlePath, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(TrustBundleDigest, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectedTrustChainReturnsThreeWithStableSanitizedCode()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var args = FullCompatibilityArgs(Path.GetFullPath("sensitive-target"));

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            args,
            output,
            error,
            (_, _) => Task.FromResult(LoadManifest()),
            (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new ReplayWriterArtifactAdmissionException(
                ReplayWriterArtifactAdmissionFailureCode.TrustRejected,
                trustFailureCode:
                    AgentWriterArtifactCompatibilityTrustFailureCode.SignatureInvalid),
            (_, _, _, _) => TargetEnvironment,
            TimeProvider.System);

        Assert.Equal(3, exitCode);
        Assert.Empty(output.ToString());
        Assert.Contains("compatibility_error: TrustRejected", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("compatibility_trust_error: SignatureInvalid", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(SignaturePath, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(TrustBundlePath, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdmissionRunsAfterManifestAndBeforeSqlSourceCreationOrRead()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var calls = new List<string>();

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            ["--manifest", "reviewed.json", "--target-artifact-root", TargetRoot,
            "--target-environment-evidence", TargetEnvironmentEvidencePath,
            "--target-environment-evidence-sha256", TargetEnvironmentEvidenceDigest,
            "--target-image-digest", TargetImageDigest,
            "--target-environment-attestation-signature", TargetEnvironmentAttestationSignaturePath,
            "--target-environment-attestation-trust-bundle", TargetEnvironmentAttestationTrustBundlePath,
            "--target-environment-attestation-trust-bundle-sha256", TargetEnvironmentAttestationTrustBundleDigest,
            "--minimum-target-environment-attestation-sequence", "1",
            "--minimum-target-environment-trust-bundle-sequence", "1", "--json"],
            output,
            error,
            (_, _) =>
            {
                calls.Add("manifest");
                return Task.FromResult(LoadManifest());
            },
            (_, _) =>
            {
                calls.Add("source");
                return new RecordingSource(calls);
            },
            (_, _) =>
            {
                calls.Add("writer-admission");
                return Admission;
            },
            (_, _, _, _) =>
            {
                calls.Add("target-attestation-admission");
                return TargetEnvironment;
            },
            TimeProvider.System);

        Assert.Equal(0, exitCode);
        Assert.Equal(["manifest", "writer-admission", "target-attestation-admission", "source", "read"], calls);
        Assert.Empty(error.ToString());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public async Task TargetEnvironmentEvidencePathAndPinAreRequiredAndCanonical(
        bool includePath,
        bool includePin,
        bool useInvalidValues)
    {
        var args = new List<string>
        {
            "--manifest", "reviewed.json",
            "--target-artifact-root", TargetRoot
        };
        if (includePath)
        {
            args.Add("--target-environment-evidence");
            args.Add(useInvalidValues ? "relative-evidence.json" : TargetEnvironmentEvidencePath);
        }
        if (includePin)
        {
            args.Add("--target-environment-evidence-sha256");
            args.Add(useInvalidValues ? new string('A', 64) : TargetEnvironmentEvidenceDigest);
        }

        var output = new StringWriter();
        var error = new StringWriter();
        var targetLoads = 0;
        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            args,
            output,
            error,
            (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(),
            (_, _, _, _) =>
            {
                targetLoads++;
                throw new InvalidOperationException();
            },
            TimeProvider.System);

        Assert.Equal(2, exitCode);
        Assert.Equal(0, targetLoads);
        Assert.Empty(output.ToString());
        Assert.Contains("target-environment-evidence", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(TargetEnvironmentEvidenceDigest, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnsignedTargetEnvironmentEvidenceFallbackIsRejectedBeforeAnyLoad()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var loads = 0;

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            [
                "--manifest", "reviewed.json",
                "--target-artifact-root", TargetRoot,
                "--target-environment-evidence", TargetEnvironmentEvidencePath,
                "--target-environment-evidence-sha256", TargetEnvironmentEvidenceDigest
            ],
            output,
            error,
            (_, _) =>
            {
                loads++;
                throw new InvalidOperationException();
            },
            (_, _) =>
            {
                loads++;
                throw new InvalidOperationException();
            },
            (_, _) =>
            {
                loads++;
                throw new InvalidOperationException();
            },
            (_, _, _, _) =>
            {
                loads++;
                throw new InvalidOperationException();
            },
            TimeProvider.System);

        Assert.Equal(2, exitCode);
        Assert.Equal(0, loads);
        Assert.Empty(output.ToString());
        Assert.Contains("detached signature", error.ToString(), StringComparison.Ordinal);
        AssertTargetEnvironmentInputsAreNotEchoed(error.ToString());
    }

    [Theory]
    [InlineData("--target-image-digest")]
    [InlineData("--target-environment-attestation-signature")]
    [InlineData("--target-environment-attestation-trust-bundle")]
    [InlineData("--target-environment-attestation-trust-bundle-sha256")]
    [InlineData("--minimum-target-environment-attestation-sequence")]
    [InlineData("--minimum-target-environment-trust-bundle-sequence")]
    public async Task PartialSignedTargetEnvironmentAdmissionIsUsageError(string omittedOption)
    {
        var args = TargetEnvironmentArgs();
        RemoveOptionAndValue(args, omittedOption);
        var output = new StringWriter();
        var error = new StringWriter();
        var manifestLoads = 0;

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            args,
            output,
            error,
            (_, _) =>
            {
                manifestLoads++;
                throw new InvalidOperationException();
            },
            (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(),
            (_, _, _, _) => throw new InvalidOperationException(),
            TimeProvider.System);

        Assert.Equal(2, exitCode);
        Assert.Equal(0, manifestLoads);
        Assert.Empty(output.ToString());
        Assert.Contains("required together", error.ToString(), StringComparison.Ordinal);
        AssertTargetEnvironmentInputsAreNotEchoed(error.ToString());
    }

    [Theory]
    [InlineData("--target-environment-evidence")]
    [InlineData("--target-environment-evidence-sha256")]
    [InlineData("--target-image-digest")]
    [InlineData("--target-environment-attestation-signature")]
    [InlineData("--target-environment-attestation-trust-bundle")]
    [InlineData("--target-environment-attestation-trust-bundle-sha256")]
    [InlineData("--minimum-target-environment-attestation-sequence")]
    [InlineData("--minimum-target-environment-trust-bundle-sequence")]
    public async Task DuplicateTargetEnvironmentAdmissionOptionsAreUsageErrors(string option)
    {
        var args = TargetEnvironmentArgs();
        var optionIndex = args.IndexOf(option);
        Assert.True(optionIndex >= 0);
        args.Add(option);
        args.Add(args[optionIndex + 1]);
        var output = new StringWriter();
        var error = new StringWriter();
        var manifestLoads = 0;

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            args,
            output,
            error,
            (_, _) =>
            {
                manifestLoads++;
                throw new InvalidOperationException();
            },
            (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(),
            (_, _, _, _) => throw new InvalidOperationException(),
            TimeProvider.System);

        Assert.Equal(2, exitCode);
        Assert.Equal(0, manifestLoads);
        Assert.Empty(output.ToString());
        Assert.Contains(option, error.ToString(), StringComparison.Ordinal);
        AssertTargetEnvironmentInputsAreNotEchoed(error.ToString());
    }

    [Theory]
    [InlineData("--minimum-target-environment-attestation-sequence", "0")]
    [InlineData("--minimum-target-environment-attestation-sequence", "-1")]
    [InlineData("--minimum-target-environment-attestation-sequence", "not-a-number")]
    [InlineData("--minimum-target-environment-trust-bundle-sequence", "0")]
    [InlineData("--minimum-target-environment-trust-bundle-sequence", "-1")]
    [InlineData("--minimum-target-environment-trust-bundle-sequence", "not-a-number")]
    [InlineData("--target-image-digest", "sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("--target-image-digest", "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")]
    [InlineData("--target-image-digest", "sha256:ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")]
    [InlineData("--target-environment-attestation-trust-bundle-sha256", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task TargetEnvironmentAdmissionRejectsNonCanonicalSecurityValues(
        string option,
        string invalidValue)
    {
        var args = TargetEnvironmentArgs();
        ReplaceOptionValue(args, option, invalidValue);
        var output = new StringWriter();
        var error = new StringWriter();
        var manifestLoads = 0;

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            args,
            output,
            error,
            (_, _) =>
            {
                manifestLoads++;
                throw new InvalidOperationException();
            },
            (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(),
            (_, _, _, _) => throw new InvalidOperationException(),
            TimeProvider.System);

        Assert.Equal(2, exitCode);
        Assert.Equal(0, manifestLoads);
        Assert.Empty(output.ToString());
        if (invalidValue.Length > 8)
            Assert.DoesNotContain(invalidValue, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TargetEnvironmentTrustRejectionReturnsThreeWithoutEchoingAdmissionInputs()
    {
        const string attestationFloor = "314159265";
        const string trustBundleFloor = "271828182";
        const string keyId = "sha256:secret-target-attestation-key-id";
        const string attestationId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        var args = TargetEnvironmentArgs(attestationFloor, trustBundleFloor);
        var output = new StringWriter();
        var error = new StringWriter();
        var sourceCreations = 0;
        var secretDetails = $"{keyId}|{attestationId}|{TargetImageDigest}|{attestationFloor}|{trustBundleFloor}";

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            args,
            output,
            error,
            (_, _) => Task.FromResult(LoadManifest()),
            (_, _) =>
            {
                sourceCreations++;
                throw new InvalidOperationException();
            },
            (_, _) => Admission,
            (_, _, _, _) => throw new ReplayCommandTargetEnvironmentEvidenceException(
                ReplayCommandTargetEnvironmentEvidenceFailureCode.AttestationTrustRejected,
                CommandTargetEnvironmentAttestationTrustFailureCode.SignatureInvalid,
                new InvalidOperationException(secretDetails)),
            TimeProvider.System);

        var sanitizedError = error.ToString();
        Assert.Equal(3, exitCode);
        Assert.Equal(0, sourceCreations);
        Assert.Empty(output.ToString());
        Assert.Contains(
            "target_environment_error: AttestationTrustRejected",
            sanitizedError,
            StringComparison.Ordinal);
        Assert.Contains(
            "target_environment_trust_error: SignatureInvalid",
            sanitizedError,
            StringComparison.Ordinal);
        AssertTargetEnvironmentInputsAreNotEchoed(sanitizedError);
        Assert.DoesNotContain(keyId, sanitizedError, StringComparison.Ordinal);
        Assert.DoesNotContain(attestationId, sanitizedError, StringComparison.Ordinal);
        Assert.DoesNotContain(attestationFloor, sanitizedError, StringComparison.Ordinal);
        Assert.DoesNotContain(trustBundleFloor, sanitizedError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriterAndTargetAttestationAdmissionShareOneUtcSnapshot()
    {
        var expectedNow = new DateTimeOffset(2026, 8, 21, 12, 34, 56, TimeSpan.Zero);
        var timeProvider = new CountingTimeProvider(expectedNow);
        DateTimeOffset? writerNow = null;
        DateTimeOffset? targetNow = null;
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            TargetEnvironmentArgs(),
            output,
            error,
            (_, _) => Task.FromResult(LoadManifest()),
            (_, _) => throw new InvalidOperationException(),
            (_, nowUtc) =>
            {
                writerNow = nowUtc;
                return Admission;
            },
            (_, _, _, nowUtc) =>
            {
                targetNow = nowUtc;
                throw new ReplayCommandTargetEnvironmentEvidenceException(
                    ReplayCommandTargetEnvironmentEvidenceFailureCode.AttestationTrustRejected);
            },
            timeProvider);

        Assert.Equal(3, exitCode);
        Assert.Equal(expectedNow, writerNow);
        Assert.Equal(expectedNow, targetNow);
        Assert.Equal(1, timeProvider.GetUtcNowCalls);
        Assert.Empty(output.ToString());
    }

    [Theory]
    [InlineData(ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceDigestMismatch, 3)]
    [InlineData(ReplayCommandTargetEnvironmentEvidenceFailureCode.TargetDescriptorRejected, 3)]
    [InlineData(ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceReadFailed, 4)]
    [InlineData(ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceChangedDuringRead, 4)]
    [InlineData(ReplayCommandTargetEnvironmentEvidenceFailureCode.SignatureReadFailed, 4)]
    [InlineData(ReplayCommandTargetEnvironmentEvidenceFailureCode.SignatureChangedDuringRead, 4)]
    [InlineData(ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundleReadFailed, 4)]
    [InlineData(ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundleChangedDuringRead, 4)]
    public async Task TargetEnvironmentFailureIsSanitizedAndPreventsSqlSourceCreation(
        ReplayCommandTargetEnvironmentEvidenceFailureCode failureCode,
        int expectedExitCode)
    {
        const string secret = "registry-password-and-private-path";
        var output = new StringWriter();
        var error = new StringWriter();
        var sourceCreations = 0;

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            [
                "--manifest", "reviewed.json",
                "--target-artifact-root", TargetRoot,
                "--target-environment-evidence", TargetEnvironmentEvidencePath,
                "--target-environment-evidence-sha256", TargetEnvironmentEvidenceDigest,
            "--target-image-digest", TargetImageDigest,
            "--target-environment-attestation-signature", TargetEnvironmentAttestationSignaturePath,
            "--target-environment-attestation-trust-bundle", TargetEnvironmentAttestationTrustBundlePath,
            "--target-environment-attestation-trust-bundle-sha256", TargetEnvironmentAttestationTrustBundleDigest,
            "--minimum-target-environment-attestation-sequence", "1",
            "--minimum-target-environment-trust-bundle-sequence", "1"
            ],
            output,
            error,
            (_, _) => Task.FromResult(LoadManifest()),
            (_, _) =>
            {
                sourceCreations++;
                throw new InvalidOperationException();
            },
            (_, _) => Admission,
            (_, _, _, _) => throw new ReplayCommandTargetEnvironmentEvidenceException(
                failureCode,
                innerException: new InvalidOperationException(secret)),
            TimeProvider.System);

        Assert.Equal(expectedExitCode, exitCode);
        Assert.Equal(0, sourceCreations);
        Assert.Empty(output.ToString());
        Assert.Contains($"target_environment_error: {failureCode}", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal);
        AssertTargetEnvironmentInputsAreNotEchoed(error.ToString());
    }

    [Fact]
    public async Task InvalidManifestReturnsThreeWithoutEchoingPathOrException()
    {
        const string secretPath = "C:\\sensitive\\release\\manifest.json";
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            ["--manifest", secretPath, "--target-artifact-root", TargetRoot,
            "--target-environment-evidence", TargetEnvironmentEvidencePath,
            "--target-environment-evidence-sha256", TargetEnvironmentEvidenceDigest,
            "--target-image-digest", TargetImageDigest,
            "--target-environment-attestation-signature", TargetEnvironmentAttestationSignaturePath,
            "--target-environment-attestation-trust-bundle", TargetEnvironmentAttestationTrustBundlePath,
            "--target-environment-attestation-trust-bundle-sha256", TargetEnvironmentAttestationTrustBundleDigest,
            "--minimum-target-environment-attestation-sequence", "1",
            "--minimum-target-environment-trust-bundle-sequence", "1"],
            output,
            error,
            (_, _) => throw new ReplayContractManifestException(
                ReplayContractManifestFailureCode.DuplicateJsonProperty,
                new InvalidOperationException("secret exception text")),
            (_, _) => throw new InvalidOperationException(),
            (_, _) => Admission,
            (_, _, _, _) => TargetEnvironment,
            TimeProvider.System);

        Assert.Equal(3, exitCode);
        Assert.Empty(output.ToString());
        Assert.Contains("DuplicateJsonProperty", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretPath, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret exception text", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManifestReadFailureReturnsFourWithoutEchoingPath()
    {
        const string secretPath = "C:\\sensitive\\release\\missing.json";
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            ["--manifest", secretPath, "--target-artifact-root", TargetRoot,
            "--target-environment-evidence", TargetEnvironmentEvidencePath,
            "--target-environment-evidence-sha256", TargetEnvironmentEvidenceDigest,
            "--target-image-digest", TargetImageDigest,
            "--target-environment-attestation-signature", TargetEnvironmentAttestationSignaturePath,
            "--target-environment-attestation-trust-bundle", TargetEnvironmentAttestationTrustBundlePath,
            "--target-environment-attestation-trust-bundle-sha256", TargetEnvironmentAttestationTrustBundleDigest,
            "--minimum-target-environment-attestation-sequence", "1",
            "--minimum-target-environment-trust-bundle-sequence", "1"],
            output,
            error,
            (_, _) => throw new ReplayContractManifestException(
                ReplayContractManifestFailureCode.ManifestReadFailed),
            (_, _) => throw new InvalidOperationException(),
            (_, _) => Admission,
            (_, _, _, _) => TargetEnvironment,
            TimeProvider.System);

        Assert.Equal(4, exitCode);
        Assert.DoesNotContain(secretPath, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyJournalReturnsZeroAndMetadataOnlyJson()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await RunWithSnapshotAsync(
            new ReplayContractScanSnapshot([], [], []),
            output,
            error);

        Assert.Equal(0, exitCode);
        Assert.Empty(error.ToString());
        using var document = JsonDocument.Parse(output.ToString());
        var root = document.RootElement;
        Assert.True(root.GetProperty("scanCompleted").GetBoolean());
        Assert.Equal(0, root.GetProperty("runRecordsScanned").GetInt64());
        Assert.Equal(0, root.GetProperty("llmOperationGroupsScanned").GetInt64());
        Assert.Equal(0, root.GetProperty("llmOperationRecordsScanned").GetInt64());
        Assert.Equal(0, root.GetProperty("compatibleLlmOperationRecords").GetInt64());
        Assert.Equal(0, root.GetProperty("developerToolSessionRecordsScanned").GetInt64());
        Assert.Empty(root.GetProperty("issues").EnumerateArray());
        Assert.DoesNotContain("JobId", output.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OperationId", output.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ReceiptJson", output.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ConnectionString", output.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TextReportIncludesDeveloperToolSessionAggregateCounts()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var snapshot = new ReplayContractScanSnapshot(
            [],
            [],
            [],
            new ReplayDeveloperToolSessionAggregateRecord(2, 0, 0, 0, 0));

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            ["--manifest", "reviewed.json", "--target-artifact-root", TargetRoot,
            "--target-environment-evidence", TargetEnvironmentEvidencePath,
            "--target-environment-evidence-sha256", TargetEnvironmentEvidenceDigest,
            "--target-image-digest", TargetImageDigest,
            "--target-environment-attestation-signature", TargetEnvironmentAttestationSignaturePath,
            "--target-environment-attestation-trust-bundle", TargetEnvironmentAttestationTrustBundlePath,
            "--target-environment-attestation-trust-bundle-sha256", TargetEnvironmentAttestationTrustBundleDigest,
            "--minimum-target-environment-attestation-sequence", "1",
            "--minimum-target-environment-trust-bundle-sequence", "1"],
            output,
            error,
            (_, _) => Task.FromResult(LoadManifest()),
            (_, _) => new StaticSource(snapshot),
            (_, _) => Admission,
            (_, _, _, _) => TargetEnvironment,
            TimeProvider.System);

        Assert.Equal(0, exitCode);
        Assert.Empty(error.ToString());
        Assert.Contains("developer_tool_session_records_scanned: 2", output.ToString(), StringComparison.Ordinal);
        Assert.Contains(
            "compatible_developer_tool_session_records: 2",
            output.ToString(),
            StringComparison.Ordinal);
    }
    [Fact]
    public async Task TextReportIncludesLlmOperationAggregateCountsWithoutReplayTupleValues()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var llmOperation = new ReplayLlmOperationAggregateRecord(
            0,
            "agent-orchestrator/v1",
            "coding-agent-worker/v1",
            "coding-agent-worker/v1",
            1,
            3,
            "llm/json-completion",
            "semantic-kernel-json/v10",
            "task-plan",
            1,
            "strict-json-single-object/v1",
            "task-plan-validator/v1",
            2,
            ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
            WriterArtifactSha256: new string('a', 64));
        var snapshot = new ReplayContractScanSnapshot(
            [],
            [],
            [],
            ReplayDeveloperToolSessionAggregateRecord.Empty,
            [llmOperation]);

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            ["--manifest", "reviewed.json", "--target-artifact-root", TargetRoot,
            "--target-environment-evidence", TargetEnvironmentEvidencePath,
            "--target-environment-evidence-sha256", TargetEnvironmentEvidenceDigest,
            "--target-image-digest", TargetImageDigest,
            "--target-environment-attestation-signature", TargetEnvironmentAttestationSignaturePath,
            "--target-environment-attestation-trust-bundle", TargetEnvironmentAttestationTrustBundlePath,
            "--target-environment-attestation-trust-bundle-sha256", TargetEnvironmentAttestationTrustBundleDigest,
            "--minimum-target-environment-attestation-sequence", "1",
            "--minimum-target-environment-trust-bundle-sequence", "1"],
            output,
            error,
            (_, _) => Task.FromResult(LoadManifest()),
            (_, _) => new StaticSource(snapshot),
            (_, _) => Admission,
            (_, _, _, _) => TargetEnvironment,
            TimeProvider.System);

        Assert.Equal(3, exitCode);
        Assert.Empty(error.ToString());
        Assert.Contains("llm_operation_groups_scanned: 1", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("llm_operation_records_scanned: 2", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("compatible_llm_operation_records: 0", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("semantic-kernel-json", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("task-plan-validator", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("strict-json-single-object", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ActiveRunReturnsThreeBecauseCrossBuildEvidenceIsUnprovable()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var run = new ReplayRunAggregateRecord(
            0,
            "agent-orchestrator/v1",
            "coding-agent-worker/v1",
            "coding-agent-worker/v1",
            1,
            1,
            DeploymentRouteSchemaVersion: TargetEnvironment.DeploymentRoute.SchemaVersion,
            DeploymentRouteSha256: TargetEnvironment.DeploymentRoute.Sha256);

        var exitCode = await RunWithSnapshotAsync(
            new ReplayContractScanSnapshot([run], [], []),
            output,
            error);

        Assert.Equal(3, exitCode);
        Assert.Contains("ActiveRunCompatibilityUnprovable", output.ToString(), StringComparison.Ordinal);
        Assert.Empty(error.ToString());
    }

    [Fact]
    public async Task QueryFailureReturnsFourWithSanitizedReport()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await ReplayContractPreflightCommand.RunAsync(
            ["--manifest", "reviewed.json", "--target-artifact-root", TargetRoot,
            "--target-environment-evidence", TargetEnvironmentEvidencePath,
            "--target-environment-evidence-sha256", TargetEnvironmentEvidenceDigest,
            "--target-image-digest", TargetImageDigest,
            "--target-environment-attestation-signature", TargetEnvironmentAttestationSignaturePath,
            "--target-environment-attestation-trust-bundle", TargetEnvironmentAttestationTrustBundlePath,
            "--target-environment-attestation-trust-bundle-sha256", TargetEnvironmentAttestationTrustBundleDigest,
            "--minimum-target-environment-attestation-sequence", "1",
            "--minimum-target-environment-trust-bundle-sequence", "1", "--json"],
            output,
            error,
            (_, _) => Task.FromResult(LoadManifest()),
            (_, _) => new FailingSource(),
            (_, _) => Admission,
            (_, _, _, _) => TargetEnvironment,
            TimeProvider.System);

        Assert.Equal(4, exitCode);
        Assert.Empty(error.ToString());
        Assert.Contains("\"scanFailureCode\": \"QueryFailed\"", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret SQL exception", output.ToString(), StringComparison.Ordinal);
    }

    private static Task<int> RunWithSnapshotAsync(
        ReplayContractScanSnapshot snapshot,
        TextWriter output,
        TextWriter error) =>
        ReplayContractPreflightCommand.RunAsync(
            ["--manifest", "reviewed.json", "--target-artifact-root", TargetRoot,
            "--target-environment-evidence", TargetEnvironmentEvidencePath,
            "--target-environment-evidence-sha256", TargetEnvironmentEvidenceDigest,
            "--target-image-digest", TargetImageDigest,
            "--target-environment-attestation-signature", TargetEnvironmentAttestationSignaturePath,
            "--target-environment-attestation-trust-bundle", TargetEnvironmentAttestationTrustBundlePath,
            "--target-environment-attestation-trust-bundle-sha256", TargetEnvironmentAttestationTrustBundleDigest,
            "--minimum-target-environment-attestation-sequence", "1",
            "--minimum-target-environment-trust-bundle-sequence", "1", "--json"],
            output,
            error,
            (_, _) => Task.FromResult(LoadManifest()),
            (_, _) => new StaticSource(snapshot),
            (_, _) => Admission,
            (_, _, _, _) => TargetEnvironment,
            TimeProvider.System);

    private static List<string> TargetEnvironmentArgs(
        string minimumAttestationSequence = "1",
        string minimumTrustBundleSequence = "1") =>
    [
        "--manifest", "reviewed.json",
        "--target-artifact-root", TargetRoot,
        "--target-environment-evidence", TargetEnvironmentEvidencePath,
        "--target-environment-evidence-sha256", TargetEnvironmentEvidenceDigest,
        "--target-image-digest", TargetImageDigest,
        "--target-environment-attestation-signature", TargetEnvironmentAttestationSignaturePath,
        "--target-environment-attestation-trust-bundle", TargetEnvironmentAttestationTrustBundlePath,
        "--target-environment-attestation-trust-bundle-sha256",
        TargetEnvironmentAttestationTrustBundleDigest,
        "--minimum-target-environment-attestation-sequence", minimumAttestationSequence,
        "--minimum-target-environment-trust-bundle-sequence", minimumTrustBundleSequence
    ];

    private static void RemoveOptionAndValue(List<string> args, string option)
    {
        var optionIndex = args.IndexOf(option);
        Assert.True(optionIndex >= 0);
        args.RemoveRange(optionIndex, 2);
    }

    private static void ReplaceOptionValue(List<string> args, string option, string value)
    {
        var optionIndex = args.IndexOf(option);
        Assert.True(optionIndex >= 0);
        args[optionIndex + 1] = value;
    }

    private static void AssertTargetEnvironmentInputsAreNotEchoed(string text)
    {
        Assert.DoesNotContain(TargetEnvironmentEvidencePath, text, StringComparison.Ordinal);
        Assert.DoesNotContain(TargetEnvironmentEvidenceDigest, text, StringComparison.Ordinal);
        Assert.DoesNotContain(TargetImageDigest, text, StringComparison.Ordinal);
        Assert.DoesNotContain(
            TargetEnvironmentAttestationSignaturePath,
            text,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            TargetEnvironmentAttestationTrustBundlePath,
            text,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            TargetEnvironmentAttestationTrustBundleDigest,
            text,
            StringComparison.Ordinal);
    }

    private static string[] FullCompatibilityArgs(string targetRoot) =>
    [
        "--manifest", "reviewed.json",
        "--target-artifact-root", targetRoot,
        "--target-environment-evidence", TargetEnvironmentEvidencePath,
        "--target-environment-evidence-sha256", TargetEnvironmentEvidenceDigest,
            "--target-image-digest", TargetImageDigest,
            "--target-environment-attestation-signature", TargetEnvironmentAttestationSignaturePath,
            "--target-environment-attestation-trust-bundle", TargetEnvironmentAttestationTrustBundlePath,
            "--target-environment-attestation-trust-bundle-sha256", TargetEnvironmentAttestationTrustBundleDigest,
            "--minimum-target-environment-attestation-sequence", "1",
            "--minimum-target-environment-trust-bundle-sequence", "1",
        "--compatibility-policy", PolicyPath,
        "--compatibility-policy-sha256", PolicyDigest,
        "--compatibility-signature", SignaturePath,
        "--compatibility-trust-bundle", TrustBundlePath,
        "--compatibility-trust-bundle-sha256", TrustBundleDigest,
        "--minimum-policy-sequence", "1",
        "--minimum-trust-bundle-sequence", "1"
    ];

    private static ReplayContractManifestEnvelope LoadManifest() =>
        ReplayContractManifestLoader.Load(File.ReadAllBytes(RepositoryTestPaths.GetReviewedReplayContractManifest()));

    private sealed class CountingTimeProvider(DateTimeOffset nowUtc) : TimeProvider
    {
        public int GetUtcNowCalls { get; private set; }

        public override DateTimeOffset GetUtcNow()
        {
            GetUtcNowCalls++;
            return nowUtc;
        }
    }

    private sealed class StaticSource(ReplayContractScanSnapshot snapshot) : IReplayContractRecordSource
    {
        public Task<ReplayContractScanSnapshot> ReadAsync(
            CommandTargetEnvironmentFingerprint targetEnvironment,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshot);
    }

    private sealed class RecordingSource(List<string> calls) : IReplayContractRecordSource
    {
        public Task<ReplayContractScanSnapshot> ReadAsync(
            CommandTargetEnvironmentFingerprint targetEnvironment,
            CancellationToken cancellationToken = default)
        {
            calls.Add("read");
            return Task.FromResult(new ReplayContractScanSnapshot([], [], []));
        }
    }

    private sealed class FailingSource : IReplayContractRecordSource
    {
        public Task<ReplayContractScanSnapshot> ReadAsync(
            CommandTargetEnvironmentFingerprint targetEnvironment,
            CancellationToken cancellationToken = default) =>
            throw new ReplayContractScanException(
                ReplayContractScanFailureCode.QueryFailed,
                new InvalidOperationException("secret SQL exception"));
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Execution;
using CodingAgent.Infrastructure.Execution;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodingAgent.IntegrationTests;

/// <summary>
/// Provides immutable deployment-route inputs for WebApplicationFactory hosts. SQL-backed and
/// Production hosts receive a real detached ECDSA signature, pinned trust bundle, replay manifest,
/// exact writer-artifact identity, and a Docker descriptor that can also be applied to Worker tests.
/// File/Combined tests receive only the explicit non-durable development route.
/// </summary>
internal static class TestDeploymentRouteMaterial
{
    public const string DevelopmentRouteSha256 =
        "54c65d78ea3af5aec92155f3f893100857f815fd7f14dd9d81555746d22d48cc";
    public const string DockerImage =
        "example.invalid/sandbox@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    public const string DockerInstanceId = "production-worker-tests";
    public const string DockerExpectedDaemonId = "production-daemon-tests";
    public static readonly string DockerExpectedServerLeafCertificateSha256 = new('e', 64);
    public static readonly string DockerExpectedServerPublicKeySpkiSha256 = new('f', 64);

    private const string TargetImageDigest =
        "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly string GitExecutablePath = OperatingSystem.IsWindows()
        ? @"C:\Program Files\Git\cmd\git.exe"
        : "/usr/bin/git";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private static readonly Lazy<SignedMaterial> Signed = new(
        CreateSignedMaterial,
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static void ConfigureDevelopment(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseSetting(
            "AgentDeploymentRoute:DevelopmentRouteSha256",
            DevelopmentRouteSha256);
    }

    public static void ConfigureSigned(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var material = Signed.Value;
        builder.UseSetting("AgentDeploymentRoute:EvidencePath", material.EvidencePath);
        builder.UseSetting("AgentDeploymentRoute:EvidenceSha256", material.EvidenceSha256);
        builder.UseSetting("AgentDeploymentRoute:SignaturePath", material.SignaturePath);
        builder.UseSetting("AgentDeploymentRoute:TrustBundlePath", material.TrustBundlePath);
        builder.UseSetting("AgentDeploymentRoute:TrustBundleSha256", material.TrustBundleSha256);
        builder.UseSetting("AgentDeploymentRoute:TargetImageDigest", TargetImageDigest);
        builder.UseSetting("AgentDeploymentRoute:MinimumAttestationSequence", "1");
        builder.UseSetting("AgentDeploymentRoute:MinimumTrustBundleSequence", "1");
        builder.UseSetting("AgentDeploymentRoute:ReplayManifestPath", material.ReplayManifestPath);
        builder.UseSetting("AgentDeploymentRoute:ReplayManifestSha256", material.ReplayManifestSha256);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IDockerExecutableIdentityProvider>();
            services.AddSingleton<IDockerExecutableIdentityProvider>(
                new FixedDockerExecutableIdentityProvider(
                    TestDockerExecutableIdentity.Create(TestDockerExecutableIdentity.CanonicalPath)));
            services.RemoveAll<IDockerClientTlsMaterialIdentityProvider>();
            services.AddSingleton<IDockerClientTlsMaterialIdentityProvider>(
                new FixedDockerClientTlsMaterialIdentityProvider(CreateWorkerExecutionOptions()));
        });
    }

    public static void ConfigureMatchingDockerWorker(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseSetting("AgentExecution:Backend", "Docker");
        builder.UseSetting("AgentExecution:HostExecutablePaths:git", GitExecutablePath);
        builder.UseSetting("AgentExecution:DockerExecutable", TestDockerExecutableIdentity.CanonicalPath);
        builder.UseSetting(
            "AgentExecution:DockerHost",
            "tcp://docker-sandbox.coding-agent.svc.cluster.local:2376");
        builder.UseSetting(
            "AgentExecution:DockerTlsCaCertificatePath",
            "/var/run/secrets/coding-agent/docker-client/ca.pem");
        builder.UseSetting(
            "AgentExecution:DockerTlsClientCertificatePath",
            "/var/run/secrets/coding-agent/docker-client/cert.pem");
        builder.UseSetting(
            "AgentExecution:DockerTlsClientKeyPath",
            "/var/run/secrets/coding-agent/docker-client/key.pem");
        builder.UseSetting(
            "AgentExecution:DockerCliConfigDirectory",
            "/opt/coding-agent/docker-cli-empty");
        builder.UseSetting("AgentExecution:DockerImage", DockerImage);
        builder.UseSetting("AgentExecution:DockerInstanceId", DockerInstanceId);
        builder.UseSetting("AgentExecution:DockerExpectedDaemonId", DockerExpectedDaemonId);
        builder.UseSetting(
            "AgentExecution:DockerExpectedServerLeafCertificateSha256",
            DockerExpectedServerLeafCertificateSha256);
        builder.UseSetting(
            "AgentExecution:DockerExpectedServerPublicKeySpkiSha256",
            DockerExpectedServerPublicKeySpkiSha256);
        builder.UseSetting("AgentExecution:ContainerWorkspacePath", "/workspace");
        builder.UseSetting("AgentExecution:ContainerCachePath", "/home/app");
        builder.UseSetting("AgentExecution:ContainerUser", "1654:1654");
        builder.UseSetting("AgentExecution:NetworkMode", "none");
        builder.UseSetting("AgentExecution:RestoreNetworkMode", "none");
        builder.UseSetting("AgentExecution:PullPolicy", "never");
        builder.UseSetting("AgentExecution:DockerLogDriver", "local");
        builder.UseSetting("AgentExecution:DockerLogMaxSizeMegabytes", "2");
        builder.UseSetting("AgentExecution:DockerLogMaxFiles", "1");
        builder.UseSetting("AgentExecution:CpuLimit", "2");
        builder.UseSetting("AgentExecution:MemoryLimitBytes", "2147483648");
        builder.UseSetting("AgentExecution:PidsLimit", "256");
        builder.UseSetting("AgentExecution:TempFileSystemBytes", "536870912");
        builder.UseSetting("AgentExecution:ReadOnlyRootFileSystem", "true");
        builder.UseSetting("Agent:CommandTimeoutSeconds", "180");
        builder.UseSetting("Agent:MaxCommandOutputLength", "100000");
        ConfigureSigned(builder);
    }

    private static SignedMaterial CreateSignedMaterial()
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var replayManifestBytes = Encoding.UTF8.GetBytes(
            "{\"schemaVersion\":1,\"contractId\":\"integration-test-replay-manifest\"}");
        var replayManifestSha256 = Hash(replayManifestBytes);
        var descriptor = CreateDockerDescriptor();
        var writerArtifact = AgentWriterArtifactIdentityProvider.Shared;
        var attestationBytes = JsonSerializer.SerializeToUtf8Bytes(
            new CommandTargetEnvironmentAttestation(
                CommandTargetEnvironmentAttestationSignatureProtocol.CurrentAttestationSchemaVersion,
                Guid.NewGuid(),
                1,
                nowUtc.AddMinutes(-5),
                nowUtc.AddDays(6),
                TargetImageDigest,
                writerArtifact.SchemaVersion,
                writerArtifact.Sha256,
                replayManifestSha256,
                descriptor),
            JsonOptions);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var keyId = CommandTargetEnvironmentAttestationSignatureProtocol.ComputeKeyId(publicKey);
        var signature = key.SignData(
            CommandTargetEnvironmentAttestationSignatureProtocol.CreateSignatureInput(
                attestationBytes,
                keyId),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var signatureEnvelopeBytes = Encoding.UTF8.GetBytes($$"""
            {
              "schemaVersion":"{{CommandTargetEnvironmentAttestationSignatureProtocol.CurrentSignatureEnvelopeSchemaVersion}}",
              "attestationSchemaVersion":{{CommandTargetEnvironmentAttestationSignatureProtocol.CurrentAttestationSchemaVersion}},
              "algorithm":"{{CommandTargetEnvironmentAttestationSignatureProtocol.Algorithm}}",
              "keyId":"{{keyId}}",
              "signatureBase64":"{{Convert.ToBase64String(signature)}}"
            }
            """);
        var trustBundleBytes = Encoding.UTF8.GetBytes($$"""
            {
              "schemaVersion":"{{CommandTargetEnvironmentAttestationSignatureProtocol.CurrentTrustBundleSchemaVersion}}",
              "bundleSequence":1,
              "minimumAttestationSequence":1,
              "validFromUtc":"{{nowUtc.AddDays(-1):O}}",
              "validUntilUtc":"{{nowUtc.AddDays(7):O}}",
              "keys":[
                {
                  "keyId":"{{keyId}}",
                  "algorithm":"{{CommandTargetEnvironmentAttestationSignatureProtocol.Algorithm}}",
                  "publicKeySubjectPublicKeyInfoBase64":"{{Convert.ToBase64String(publicKey)}}",
                  "validFromUtc":"{{nowUtc.AddDays(-1):O}}",
                  "validUntilUtc":"{{nowUtc.AddDays(7):O}}",
                  "revokedAtUtc":null
                }
              ],
              "revokedAttestationIds":[]
            }
            """);

        var directory = Path.Combine(
            Path.GetTempPath(),
            "CodingAgent",
            "integration-deployment-route",
            Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var evidencePath = Write(directory, "evidence.json", attestationBytes);
        var signaturePath = Write(directory, "signature.json", signatureEnvelopeBytes);
        var trustBundlePath = Write(directory, "trust-bundle.json", trustBundleBytes);
        var replayManifestPath = Write(directory, "replay-manifest.json", replayManifestBytes);

        return new SignedMaterial(
            evidencePath,
            Hash(attestationBytes),
            signaturePath,
            trustBundlePath,
            Hash(trustBundleBytes),
            replayManifestPath,
            replayManifestSha256);
    }

    private static CommandTargetEnvironmentDescriptor CreateDockerDescriptor()
    {
        var execution = CreateWorkerExecutionOptions();
        return new CommandExecutionEnvironmentFingerprintProvider(
                execution,
                new AgentOptions
                {
                    CommandTimeoutSeconds = 180,
                    MaxCommandOutputLength = 100_000
                },
                new HostExecutableIdentityProvider(execution),
                new FixedDockerExecutableIdentityProvider(
                    TestDockerExecutableIdentity.Create(execution.DockerExecutable)),
                new FixedDockerClientTlsMaterialIdentityProvider(execution))
            .CreateTargetDescriptor();
    }

    private static AgentExecutionOptions CreateWorkerExecutionOptions() => new()
    {
        Backend = "Docker",
        HostExecutablePaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["git"] = GitExecutablePath
        },
        DockerExecutable = TestDockerExecutableIdentity.CanonicalPath,
        DockerHost = "tcp://docker-sandbox.coding-agent.svc.cluster.local:2376",
        DockerTlsCaCertificatePath = "/var/run/secrets/coding-agent/docker-client/ca.pem",
        DockerTlsClientCertificatePath = "/var/run/secrets/coding-agent/docker-client/cert.pem",
        DockerTlsClientKeyPath = "/var/run/secrets/coding-agent/docker-client/key.pem",
        DockerCliConfigDirectory = "/opt/coding-agent/docker-cli-empty",
        DockerImage = DockerImage,
        DockerInstanceId = DockerInstanceId,
        DockerExpectedDaemonId = DockerExpectedDaemonId,
        DockerExpectedServerLeafCertificateSha256 = DockerExpectedServerLeafCertificateSha256,
        DockerExpectedServerPublicKeySpkiSha256 = DockerExpectedServerPublicKeySpkiSha256,
        ContainerWorkspacePath = "/workspace",
        ContainerCachePath = "/home/app",
        ContainerUser = "1654:1654",
        NetworkMode = "none",
        RestoreNetworkMode = "none",
        PullPolicy = "never",
        DockerLogDriver = "local",
        DockerLogMaxSizeMegabytes = 2,
        DockerLogMaxFiles = 1,
        CpuLimit = 2m,
        MemoryLimitBytes = 2_147_483_648,
        PidsLimit = 256,
        TempFileSystemBytes = 536_870_912,
        ReadOnlyRootFileSystem = true
    };

    private static string Write(string directory, string fileName, byte[] bytes)
    {
        var path = Path.Combine(directory, fileName);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string Hash(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed record SignedMaterial(
        string EvidencePath,
        string EvidenceSha256,
        string SignaturePath,
        string TrustBundlePath,
        string TrustBundleSha256,
        string ReplayManifestPath,
        string ReplayManifestSha256);
}

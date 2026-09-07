using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Configuration;

namespace CodingAgent.IntegrationTests;

public sealed class KubernetesSecretIsolationTests
{
    [Fact]
    public void SourceBindingSigningKeys_AreApiOnlyInSourceAndRenderedManifests()
    {
        var apiDeployment = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "api-deployment.yaml"));
        var workerDeployment = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "worker-deployment.yaml"));
        var configMaps = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "configmap.yaml"));
        var secrets = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "secret.example.yaml"));
        var rendered = ReadVerifiedKubernetesArtifact("rendered-base.yaml");

        Assert.Contains("SourceMutationLock__BindingSigningKeys__0", apiDeployment, StringComparison.Ordinal);
        Assert.Contains("source-binding-signing-key", apiDeployment, StringComparison.Ordinal);
        Assert.Contains("source-binding-signing-key-next", apiDeployment, StringComparison.Ordinal);
        Assert.DoesNotContain("BindingSigningKeys", workerDeployment, StringComparison.Ordinal);
        Assert.DoesNotContain("source-binding-signing", workerDeployment, StringComparison.Ordinal);
        Assert.DoesNotContain("coding-agent-api-config", workerDeployment, StringComparison.Ordinal);
        Assert.Contains("coding-agent-api-config", apiDeployment, StringComparison.Ordinal);

        var apiConfig = FindYamlDocument(configMaps, "kind: ConfigMap", "name: coding-agent-api-config");
        Assert.Contains("SourceMutationLock__RequireSignedBindings: \"true\"", apiConfig, StringComparison.Ordinal);
        Assert.Contains(
            "SourceMutationLock__BindingSignatureHeaderName: X-Agent-Source-Binding-Signature",
            apiConfig,
            StringComparison.Ordinal);

        var apiSecret = FindYamlDocument(secrets, "kind: Secret", "name: coding-agent-api-secrets");
        var workerSecret = FindYamlDocument(secrets, "kind: Secret", "name: coding-agent-worker-secrets");
        Assert.Contains("source-binding-signing-key:", apiSecret, StringComparison.Ordinal);
        Assert.Contains("source-binding-signing-key-next:", apiSecret, StringComparison.Ordinal);
        Assert.DoesNotContain("source-binding-signing", workerSecret, StringComparison.Ordinal);

        var renderedApi = FindYamlDocument(rendered, "kind: Deployment\nmetadata:", "name: coding-agent-api");
        var renderedWorker = FindYamlDocument(rendered, "kind: Deployment\nmetadata:", "name: coding-agent-worker");
        Assert.Contains("SourceMutationLock__BindingSigningKeys__0", renderedApi, StringComparison.Ordinal);
        Assert.Contains("source-binding-signing-key", renderedApi, StringComparison.Ordinal);
        Assert.DoesNotContain("BindingSigningKeys", renderedWorker, StringComparison.Ordinal);
        Assert.DoesNotContain("source-binding-signing", renderedWorker, StringComparison.Ordinal);
    }

    [Fact]
    public void CommitRetentionPolicy_IsExactAndWorkerOnlyAcrossBoundManifests()
    {
        var sourceConfigMaps = File.ReadAllText(
            RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "configmap.yaml"));
        var sourceApiDeployment = File.ReadAllText(
            RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "api-deployment.yaml"));
        var sourceWorkerDeployment = File.ReadAllText(
            RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "worker-deployment.yaml"));
        var rendered = ReadVerifiedKubernetesArtifact("rendered-base.yaml");
        var allInOne = ReadVerifiedKubernetesArtifact("validation-input.yaml");

        var manifests = new[] { sourceConfigMaps, rendered, allInOne };
        var expectedSettings = new[]
        {
            "AgentCommitRetention__Enabled: \"true\"",
            "AgentCommitRetention__RetentionHours: \"168\"",
            "AgentCommitRetention__PollIntervalSeconds: \"30\"",
            "AgentCommitRetention__BatchSize: \"32\"",
            "AgentCommitRetention__QueryPageSize: \"32\"",
            "AgentCommitRetention__RetryBaseDelaySeconds: \"5\"",
            "AgentCommitRetention__RetryMaxDelaySeconds: \"300\"",
            "AgentCommitRetention__MaxAttempts: \"20\"",
            "AgentCommitRetention__DispatchRecoveryDelaySeconds: \"120\"",
            "AgentCommitRetention__CommandTimeoutSeconds: \"15\"",
            "AgentCommitRetention__HealthMaxReadyRecords: \"100\""
        };

        foreach (var manifest in manifests)
        {
            var workerConfig = FindYamlDocument(
                manifest,
                "kind: ConfigMap",
                "name: coding-agent-worker-config");
            var sharedConfig = FindYamlDocument(
                manifest,
                "kind: ConfigMap",
                "name: coding-agent-config");
            var apiConfig = FindYamlDocument(
                manifest,
                "kind: ConfigMap",
                "name: coding-agent-api-config");

            foreach (var setting in expectedSettings)
                Assert.Contains(setting, workerConfig, StringComparison.Ordinal);

            Assert.DoesNotContain("AgentCommitRetention__", sharedConfig, StringComparison.Ordinal);
            Assert.DoesNotContain("AgentCommitRetention__", apiConfig, StringComparison.Ordinal);
        }

        var deployments = new[]
        {
            (Api: sourceApiDeployment, Worker: sourceWorkerDeployment),
            (
                Api: FindYamlDocument(rendered, "kind: Deployment\nmetadata:", "name: coding-agent-api"),
                Worker: FindYamlDocument(rendered, "kind: Deployment\nmetadata:", "name: coding-agent-worker")),
            (
                Api: FindYamlDocument(allInOne, "kind: Deployment\nmetadata:", "name: coding-agent-api"),
                Worker: FindYamlDocument(allInOne, "kind: Deployment\nmetadata:", "name: coding-agent-worker"))
        };

        foreach (var (api, worker) in deployments)
        {
            Assert.Contains("name: coding-agent-config", api, StringComparison.Ordinal);
            Assert.Contains("name: coding-agent-api-config", api, StringComparison.Ordinal);
            Assert.DoesNotContain("name: coding-agent-worker-config", api, StringComparison.Ordinal);
            Assert.Contains("name: coding-agent-config", worker, StringComparison.Ordinal);
            Assert.Contains("name: coding-agent-worker-config", worker, StringComparison.Ordinal);
            Assert.DoesNotContain("name: coding-agent-api-config", worker, StringComparison.Ordinal);
            Assert.DoesNotContain("AgentCommitRetention__", api, StringComparison.Ordinal);
            Assert.DoesNotContain("AgentCommitRetention__", worker, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DockerOwnershipClientProfileAndDaemonIdentity_AreFailClosedWorkerConfiguration()
    {
        const string placeholder = "REPLACE_WITH_STABLE_CONTROLLER_INSTANCE_ID";
        var configMaps = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "configmap.yaml"));
        var rendered = ReadVerifiedKubernetesArtifact("rendered-base.yaml");
        var allInOne = ReadVerifiedKubernetesArtifact("validation-input.yaml");

        var sourceSharedConfig = FindYamlDocument(configMaps, "kind: ConfigMap", "name: coding-agent-config");
        var sourceWorkerConfig = FindYamlDocument(
            configMaps,
            "kind: ConfigMap",
            "name: coding-agent-worker-config");
        var sourceApiConfig = FindYamlDocument(
            configMaps,
            "kind: ConfigMap",
            "name: coding-agent-api-config");
        var renderedSharedConfig = FindYamlDocument(rendered, "kind: ConfigMap", "name: coding-agent-config");
        var renderedWorkerConfig = FindYamlDocument(
            rendered,
            "kind: ConfigMap",
            "name: coding-agent-worker-config");
        var renderedApiConfig = FindYamlDocument(
            rendered,
            "kind: ConfigMap",
            "name: coding-agent-api-config");
        var allInOneSharedConfig = FindYamlDocument(allInOne, "kind: ConfigMap", "name: coding-agent-config");
        var allInOneWorkerConfig = FindYamlDocument(
            allInOne,
            "kind: ConfigMap",
            "name: coding-agent-worker-config");
        var allInOneApiConfig = FindYamlDocument(
            allInOne,
            "kind: ConfigMap",
            "name: coding-agent-api-config");

        var workerConfigs = new[] { sourceWorkerConfig, renderedWorkerConfig, allInOneWorkerConfig };
        var nonWorkerConfigs = new[]
        {
            sourceSharedConfig, sourceApiConfig,
            renderedSharedConfig, renderedApiConfig,
            allInOneSharedConfig, allInOneApiConfig
        };
        var expectedDockerClientSettings = new[]
        {
            "AgentExecution__DockerExecutable: /usr/local/bin/docker",
            "AgentExecution__DockerHost: tcp://coding-agent-docker-sandbox.coding-agent-system.svc.cluster.local:2376",
            "AgentExecution__DockerTlsCaCertificatePath: /var/run/secrets/coding-agent/docker-client/ca.pem",
            "AgentExecution__DockerTlsClientCertificatePath: /var/run/secrets/coding-agent/docker-client/cert.pem",
            "AgentExecution__DockerTlsClientKeyPath: /var/run/secrets/coding-agent/docker-client/key.pem",
            "AgentExecution__DockerCliConfigDirectory: /opt/coding-agent/docker-cli-empty",
            "AgentExecution__DockerExpectedServerLeafCertificateSha256: \"\"",
            "AgentExecution__DockerExpectedServerPublicKeySpkiSha256: \"\""
        };

        foreach (var workerConfig in workerConfigs)
        {
            Assert.Contains(
                $"AgentExecution__DockerInstanceId: {placeholder}",
                workerConfig,
                StringComparison.Ordinal);
            Assert.Contains("AgentExecution__DockerExpectedDaemonId: \x22\x22", workerConfig, StringComparison.Ordinal);
            Assert.Contains("AgentExecution__DockerProbeTimeoutSeconds: \x22" + "3" + "\x22", workerConfig, StringComparison.Ordinal);
            foreach (var setting in expectedDockerClientSettings)
                Assert.Contains(setting, workerConfig, StringComparison.Ordinal);
        }

        foreach (var nonWorkerConfig in nonWorkerConfigs)
            Assert.DoesNotContain("AgentExecution__Docker", nonWorkerConfig, StringComparison.Ordinal);

        Assert.False(AgentExecutionOptions.IsValidDockerInstanceId(placeholder));
        Assert.False(AgentExecutionOptions.IsValidDockerDaemonId(string.Empty));

        var inheritedEnvironmentSettings = new[]
        {
            "DOCKER_HOST",
            "DOCKER_TLS_VERIFY",
            "DOCKER_CERT_PATH",
            "DOCKER_CONTEXT",
            "DOCKER_CONFIG",
            "HTTP_PROXY",
            "HTTPS_PROXY",
            "ALL_PROXY",
            "NO_PROXY"
        };
        foreach (var manifest in new[] { configMaps, rendered, allInOne })
        {
            foreach (var setting in inheritedEnvironmentSettings)
                Assert.DoesNotContain($"  {setting}:", manifest, StringComparison.Ordinal);
        }

        var dockerfile = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("Dockerfile"));
        Assert.Contains("/opt/coding-agent/docker-cli-empty", dockerfile, StringComparison.Ordinal);
        Assert.Contains(
            "find /opt/coding-agent -type d -exec chmod 0555 {} +",
            dockerfile,
            StringComparison.Ordinal);

        var workerDeployment = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "worker-deployment.yaml"));
        var renderedWorkerDeployment = FindYamlDocument(
            rendered,
            "kind: Deployment\nmetadata:",
            "name: coding-agent-worker");
        var allInOneWorkerDeployment = FindYamlDocument(
            allInOne,
            "kind: Deployment\nmetadata:",
            "name: coding-agent-worker");
        Assert.DoesNotContain("AgentExecution__DockerInstanceId", workerDeployment, StringComparison.Ordinal);
        Assert.DoesNotContain("fieldRef", sourceWorkerConfig, StringComparison.Ordinal);
        Assert.Contains("type: Recreate", workerDeployment, StringComparison.Ordinal);
        Assert.Contains("type: Recreate", renderedWorkerDeployment, StringComparison.Ordinal);
        Assert.Contains("type: Recreate", allInOneWorkerDeployment, StringComparison.Ordinal);
        Assert.DoesNotContain("maxSurge", workerDeployment, StringComparison.Ordinal);
    }

    [Fact]
    public void DockerClientTlsSecret_IsMaterializedAsPrivateRegularFilesBeforeWorkerStarts()
    {
        var sourceWorker = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "worker-deployment.yaml"));
        var secretExamples = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "secret.example.yaml"));
        var rendered = ReadVerifiedKubernetesArtifact("rendered-base.yaml");
        var allInOne = ReadVerifiedKubernetesArtifact("validation-input.yaml");
        var renderedWorker = FindYamlDocument(rendered, "kind: Deployment\nmetadata:", "name: coding-agent-worker");
        var allInOneWorker = FindYamlDocument(allInOne, "kind: Deployment\nmetadata:", "name: coding-agent-worker");

        foreach (var worker in new[] { sourceWorker, renderedWorker, allInOneWorker })
        {
            Assert.Contains("initContainers:", worker, StringComparison.Ordinal);
            Assert.Contains("name: materialize-docker-client-tls", worker, StringComparison.Ordinal);
            Assert.Contains("supplementalGroupsPolicy: Strict", worker, StringComparison.Ordinal);
            Assert.Contains("source_directory=/var/run/coding-agent/docker-client-source", worker, StringComparison.Ordinal);
            Assert.Contains("destination_directory=/var/run/coding-agent/docker-client", worker, StringComparison.Ordinal);
            Assert.Contains("install -m 0400 --", worker, StringComparison.Ordinal);
            Assert.Contains("1654:1654:400", worker, StringComparison.Ordinal);
            Assert.Contains("secretName: coding-agent-docker-client-tls-v0000", worker, StringComparison.Ordinal);
            Assert.Contains("name: docker-client-tls-source", worker, StringComparison.Ordinal);
            Assert.Contains("name: docker-client-tls-material", worker, StringComparison.Ordinal);
            Assert.Contains("medium: Memory", worker, StringComparison.Ordinal);
            Assert.Contains("sizeLimit: 4Mi", worker, StringComparison.Ordinal);
            Assert.Contains("mountPath: /var/run/secrets/coding-agent/docker-client", worker, StringComparison.Ordinal);
            Assert.DoesNotContain("install -m 0440", worker, StringComparison.Ordinal);

            var images = Regex.Matches(worker, @"(?m)^\s+image:\s+(\S+)\s*$")
                .Select(match => match.Groups[1].Value)
                .ToArray();
            Assert.Equal(4, images.Length);
            Assert.All(images, image => Assert.Equal(images[0], image));

            var applicationContainers = FindPodSpecListSection(worker, "containers");
            Assert.DoesNotContain("docker-client-tls-source", applicationContainers, StringComparison.Ordinal);
            Assert.Contains("docker-client-tls-material", applicationContainers, StringComparison.Ordinal);
        }

        var tlsSecret = FindYamlDocument(
            secretExamples,
            "kind: Secret",
            "name: coding-agent-docker-client-tls-v0000");
        Assert.Contains("immutable: true", tlsSecret, StringComparison.Ordinal);
        Assert.Contains("ca.pem:", tlsSecret, StringComparison.Ordinal);
        Assert.Contains("cert.pem:", tlsSecret, StringComparison.Ordinal);
        Assert.Contains("key.pem:", tlsSecret, StringComparison.Ordinal);
        Assert.DoesNotContain("DockerExpectedServerLeafCertificateSha256", secretExamples, StringComparison.Ordinal);
        Assert.DoesNotContain("DockerExpectedServerPublicKeySpkiSha256", secretExamples, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?m)^  name: coding-agent-docker-client-tls\s*$", secretExamples);
    }

    [Fact]
    public void DeveloperReceiptSigningKey_IsWorkerOnlyAndMaterializedAsPrivateRegularFile()
    {
        var sourceApi = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "api-deployment.yaml"));
        var sourceWorker = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "worker-deployment.yaml"));
        var sourceConfig = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "configmap.yaml"));
        var secretExamples = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "secret.example.yaml"));
        var rendered = ReadVerifiedKubernetesArtifact("rendered-base.yaml");
        var allInOne = ReadVerifiedKubernetesArtifact("validation-input.yaml");
        var renderedApi = FindYamlDocument(rendered, "kind: Deployment\nmetadata:", "name: coding-agent-api");
        var renderedWorker = FindYamlDocument(rendered, "kind: Deployment\nmetadata:", "name: coding-agent-worker");
        var allInOneApi = FindYamlDocument(allInOne, "kind: Deployment\nmetadata:", "name: coding-agent-api");
        var allInOneWorker = FindYamlDocument(allInOne, "kind: Deployment\nmetadata:", "name: coding-agent-worker");

        foreach (var worker in new[] { sourceWorker, renderedWorker, allInOneWorker })
        {
            Assert.Contains("name: materialize-developer-receipt-signing", worker, StringComparison.Ordinal);
            Assert.Contains(
                "source_directory=/var/run/coding-agent/developer-receipt-signing-source",
                worker,
                StringComparison.Ordinal);
            Assert.Contains(
                "destination_directory=/var/run/coding-agent/developer-receipt-signing",
                worker,
                StringComparison.Ordinal);
            Assert.Contains("install -m 0400 --", worker, StringComparison.Ordinal);
            Assert.Contains("1654:1654:400", worker, StringComparison.Ordinal);
            Assert.Contains(
                "secretName: coding-agent-developer-receipt-signing-v0000",
                worker,
                StringComparison.Ordinal);
            Assert.Contains(
                "secretName: coding-agent-developer-receipt-trust-v0000",
                worker,
                StringComparison.Ordinal);
            Assert.Contains("name: developer-receipt-signing-source", worker, StringComparison.Ordinal);
            Assert.Contains("name: developer-receipt-signing-material", worker, StringComparison.Ordinal);
            Assert.Contains("name: developer-receipt-trust", worker, StringComparison.Ordinal);
            Assert.Contains("medium: Memory", worker, StringComparison.Ordinal);
            Assert.Contains("sizeLimit: 1Mi", worker, StringComparison.Ordinal);
            Assert.Contains(
                "mountPath: /opt/coding-agent/developer-receipt-signing",
                worker,
                StringComparison.Ordinal);
            Assert.Contains(
                "mountPath: /opt/coding-agent/developer-receipt-trust/trust-bundle.json",
                worker,
                StringComparison.Ordinal);
            Assert.Contains("subPath: trust-bundle.json", worker, StringComparison.Ordinal);

            var applicationContainers = FindPodSpecListSection(worker, "containers");
            Assert.DoesNotContain(
                "developer-receipt-signing-source",
                applicationContainers,
                StringComparison.Ordinal);
            Assert.Contains(
                "developer-receipt-signing-material",
                applicationContainers,
                StringComparison.Ordinal);
            Assert.Contains("developer-receipt-trust", applicationContainers, StringComparison.Ordinal);
        }

        foreach (var api in new[] { sourceApi, renderedApi, allInOneApi })
        {
            Assert.DoesNotContain("developer-receipt-signing", api, StringComparison.Ordinal);
            Assert.DoesNotContain("developer-receipt-trust", api, StringComparison.Ordinal);
            Assert.DoesNotContain("DeveloperReceiptAuthentication", api, StringComparison.Ordinal);
        }

        foreach (var manifest in new[] { sourceConfig, rendered, allInOne })
        {
            var workerConfig = FindYamlDocument(
                manifest,
                "kind: ConfigMap",
                "name: coding-agent-worker-config");
            var apiConfig = FindYamlDocument(
                manifest,
                "kind: ConfigMap",
                "name: coding-agent-api-config");
            Assert.Contains(
                "Agent__RequireFreshDeveloperVerificationBeforeFinish: \"true\"",
                workerConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "Agent__RequireAuthenticatedDeveloperVerificationBeforeFinish: \"true\"",
                workerConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "DeveloperReceiptAuthentication__Enabled: \"true\"",
                workerConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "DeveloperReceiptAuthentication__SigningKeyPath: /opt/coding-agent/developer-receipt-signing/signing-key.pem",
                workerConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "DeveloperReceiptAuthentication__TrustBundlePath: /opt/coding-agent/developer-receipt-trust/trust-bundle.json",
                workerConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "DeveloperReceiptAuthentication__TrustBundleSha256: \"" + new string('0', 64) + "\"",
                workerConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "DeveloperReceiptAuthentication__MinimumTrustBundleSequence: \"1\"",
                workerConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "DeveloperReceiptAuthentication__ExpirationWarningSeconds: \"604800\"",
                workerConfig,
                StringComparison.Ordinal);
            Assert.DoesNotContain("DeveloperReceiptAuthentication", apiConfig, StringComparison.Ordinal);
        }

        var signingSecret = FindYamlDocument(
            secretExamples,
            "kind: Secret",
            "name: coding-agent-developer-receipt-signing-v0000");
        var trustSecret = FindYamlDocument(
            secretExamples,
            "kind: Secret",
            "name: coding-agent-developer-receipt-trust-v0000");
        Assert.Contains("immutable: true", signingSecret, StringComparison.Ordinal);
        Assert.Contains("signing-key.pem:", signingSecret, StringComparison.Ordinal);
        Assert.Contains("-----BEGIN PRIVATE KEY-----", signingSecret, StringComparison.Ordinal);
        Assert.Contains("immutable: true", trustSecret, StringComparison.Ordinal);
        Assert.Contains("trust-bundle.json:", trustSecret, StringComparison.Ordinal);
        Assert.DoesNotContain("signing-key.pem:", trustSecret, StringComparison.Ordinal);
        Assert.DoesNotContain("-----BEGIN PRIVATE KEY-----", trustSecret, StringComparison.Ordinal);
        Assert.DoesNotMatch(
            @"(?m)^  name: coding-agent-developer-receipt-(?:signing|trust)\s*$",
            secretExamples);
    }

    [Fact]
    public void OperatorListenerTlsSecret_IsRotatedThroughLeastPrivilegeAtomicSidecar()
    {
        var apiDeployment = File.ReadAllText(
            RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "api-deployment.yaml"));
        var configMaps = File.ReadAllText(
            RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "configmap.yaml"));
        var secretExamples = File.ReadAllText(
            RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "secret.example.yaml"));
        var materializer = File.ReadAllText(
            RepositoryTestPaths.GetRepositoryFile("tools", "runtime", "materialize-operator-tls.sh"));
        var dockerfile = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("Dockerfile"));

        var initContainers = FindPodSpecListSection(apiDeployment, "initContainers");
        var sidecarMatch = Regex.Match(
            initContainers,
            @"(?ms)^        - name: materialize-operator-server-tls\n(?<body>.*?)(?=^        - name:|\z)",
            RegexOptions.CultureInvariant);
        Assert.True(sidecarMatch.Success, "Operator TLS native sidecar was not found.");
        var sidecar = sidecarMatch.Value;
        Assert.Contains("restartPolicy: Always", sidecar, StringComparison.Ordinal);
        Assert.Contains("- /usr/local/libexec/materialize-operator-tls", sidecar, StringComparison.Ordinal);
        Assert.Contains("startupProbe:", sidecar, StringComparison.Ordinal);
        Assert.Contains("type: RuntimeDefault", sidecar, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(
            sidecar,
            @"(?m)^            - name: ",
            RegexOptions.CultureInvariant).Count);
        Assert.Contains("name: operator-server-tls-source", sidecar, StringComparison.Ordinal);
        Assert.Contains("name: operator-server-tls-material", sidecar, StringComparison.Ordinal);
        Assert.DoesNotContain("api-secret-files", sidecar, StringComparison.Ordinal);
        Assert.DoesNotContain("otlp-client-tls", sidecar, StringComparison.Ordinal);
        Assert.DoesNotContain("deployment-route-artifacts", sidecar, StringComparison.Ordinal);

        var applicationContainers = FindPodSpecListSection(apiDeployment, "containers");
        Assert.DoesNotContain("operator-server-tls-source", applicationContainers, StringComparison.Ordinal);
        Assert.Contains("name: operator-server-tls-material", applicationContainers, StringComparison.Ordinal);
        Assert.Contains(
            "mountPath: /var/run/secrets/coding-agent/operator-server\n              readOnly: true",
            applicationContainers,
            StringComparison.Ordinal);

        var volumes = FindPodSpecListSection(apiDeployment, "volumes");
        Assert.Contains("secretName: coding-agent-operator-server-tls", volumes, StringComparison.Ordinal);
        Assert.DoesNotContain("secretName: coding-agent-operator-server-tls-v", volumes, StringComparison.Ordinal);
        Assert.Contains(
            "name: operator-server-tls-material\n          emptyDir:\n            medium: Memory\n            sizeLimit: 4Mi",
            volumes,
            StringComparison.Ordinal);

        var operatorSecret = FindYamlDocument(
            secretExamples,
            "kind: Secret",
            "name: coding-agent-operator-server-tls");
        Assert.DoesNotContain("immutable: true", operatorSecret, StringComparison.Ordinal);
        Assert.Contains("ca.pem:", operatorSecret, StringComparison.Ordinal);
        Assert.Contains("cert.pem:", operatorSecret, StringComparison.Ordinal);
        Assert.Contains("key.pem:", operatorSecret, StringComparison.Ordinal);

        var apiConfig = FindYamlDocument(
            configMaps,
            "kind: ConfigMap",
            "name: coding-agent-api-config");
        foreach (var path in new[] { "cert.pem", "key.pem", "ca.pem", "generation" })
        {
            Assert.Contains(
                $"/var/run/secrets/coding-agent/operator-server/current/{path}",
                apiConfig,
                StringComparison.Ordinal);
        }
        Assert.Contains("AgentOperatorListener__ReloadIntervalSeconds: \"5\"", apiConfig, StringComparison.Ordinal);
        Assert.Contains("AgentOperatorListener__MaximumStaleDurationSeconds: \"120\"", apiConfig, StringComparison.Ordinal);
        Assert.Contains("AgentOperatorListener__ExpiryWarningSeconds: \"900\"", apiConfig, StringComparison.Ordinal);

        Assert.Contains("readlink \"${SOURCE_DIRECTORY}/..data\"", materializer, StringComparison.Ordinal);
        Assert.Contains("MAX_FILE_BYTES=${OPERATOR_TLS_MAX_FILE_BYTES:-1048576}", materializer, StringComparison.Ordinal);
        Assert.Contains("install -m 0400 --", materializer, StringComparison.Ordinal);
        Assert.Contains("printf '%s\\n' \"${generation}\"", materializer, StringComparison.Ordinal);
        Assert.Contains("mv -Tf -- \"${temporary_link}\" \"${DESTINATION_DIRECTORY}/current\"", materializer, StringComparison.Ordinal);
        Assert.Contains("RETAINED_OLD_GENERATIONS=${OPERATOR_TLS_RETAINED_OLD_GENERATIONS:-2}", materializer, StringComparison.Ordinal);
        Assert.Contains("retaining the last-known-good generation", materializer, StringComparison.Ordinal);
        Assert.Contains(
            "COPY --chown=0:0 tools/runtime/materialize-operator-tls.sh /usr/local/libexec/materialize-operator-tls",
            dockerfile,
            StringComparison.Ordinal);
        Assert.Contains("chmod 0555 /usr/local/libexec/materialize-operator-tls", dockerfile, StringComparison.Ordinal);
    }

    [Fact]
    public void OtlpMutualTlsSecrets_AreRoleSpecificAndMaterializedAsPrivateRegularFiles()
    {
        var sourceApi = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "api-deployment.yaml"));
        var sourceWorker = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "worker-deployment.yaml"));
        var secretExamples = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "secret.example.yaml"));
        var rendered = ReadVerifiedKubernetesArtifact("rendered-base.yaml");
        var allInOne = ReadVerifiedKubernetesArtifact("validation-input.yaml");

        var manifests = new[]
        {
            (Secret: "coding-agent-api-otlp-client-tls-v0000", ImageCount: 3,
                Source: sourceApi,
                Rendered: FindYamlDocument(rendered, "kind: Deployment\nmetadata:", "name: coding-agent-api"),
                AllInOne: FindYamlDocument(allInOne, "kind: Deployment\nmetadata:", "name: coding-agent-api")),
            (Secret: "coding-agent-worker-otlp-client-tls-v0000", ImageCount: 4,
                Source: sourceWorker,
                Rendered: FindYamlDocument(rendered, "kind: Deployment\nmetadata:", "name: coding-agent-worker"),
                AllInOne: FindYamlDocument(allInOne, "kind: Deployment\nmetadata:", "name: coding-agent-worker"))
        };

        foreach (var role in manifests)
        {
            foreach (var manifest in new[] { role.Source, role.Rendered, role.AllInOne })
            {
                Assert.Contains("name: materialize-otlp-client-tls", manifest, StringComparison.Ordinal);
                Assert.Contains("supplementalGroupsPolicy: Strict", manifest, StringComparison.Ordinal);
                Assert.Contains("source_directory=/var/run/coding-agent/otlp-client-source", manifest, StringComparison.Ordinal);
                Assert.Contains("destination_directory=/var/run/coding-agent/otlp-client", manifest, StringComparison.Ordinal);
                Assert.Contains("install -m 0400 --", manifest, StringComparison.Ordinal);
                Assert.Contains("1654:1654:400", manifest, StringComparison.Ordinal);
                Assert.Contains($"secretName: {role.Secret}", manifest, StringComparison.Ordinal);
                Assert.Contains("name: otlp-client-tls-source", manifest, StringComparison.Ordinal);
                Assert.Contains("name: otlp-client-tls-material", manifest, StringComparison.Ordinal);
                Assert.Contains("medium: Memory", manifest, StringComparison.Ordinal);
                Assert.Contains("sizeLimit: 4Mi", manifest, StringComparison.Ordinal);
                Assert.Contains("mountPath: /var/run/secrets/coding-agent/otlp-client", manifest, StringComparison.Ordinal);
                Assert.DoesNotContain("install -m 0440", manifest, StringComparison.Ordinal);

                var images = Regex.Matches(manifest, @"(?m)^\s+image:\s+(\S+)\s*$")
                    .Select(match => match.Groups[1].Value)
                    .ToArray();
                Assert.Equal(role.ImageCount, images.Length);
                Assert.All(images, image => Assert.Equal(images[0], image));

                var applicationContainers = FindPodSpecListSection(manifest, "containers");
                Assert.DoesNotContain("otlp-client-tls-source", applicationContainers, StringComparison.Ordinal);
                Assert.Contains("otlp-client-tls-material", applicationContainers, StringComparison.Ordinal);
                Assert.DoesNotContain("/var/run/coding-agent/otlp-client-source", applicationContainers, StringComparison.Ordinal);
            }
        }

        Assert.DoesNotContain(
            "coding-agent-worker-otlp-client-tls-v0000",
            sourceApi,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "coding-agent-api-otlp-client-tls-v0000",
            sourceWorker,
            StringComparison.Ordinal);

        foreach (var (name, certificateMarker, keyMarker) in new[]
                 {
                     ("coding-agent-api-otlp-client-tls-v0000", "REPLACE_WITH_API_OTLP_CLIENT_CERTIFICATE", "REPLACE_WITH_API_OTLP_CLIENT_PRIVATE_KEY"),
                     ("coding-agent-worker-otlp-client-tls-v0000", "REPLACE_WITH_WORKER_OTLP_CLIENT_CERTIFICATE", "REPLACE_WITH_WORKER_OTLP_CLIENT_PRIVATE_KEY")
                 })
        {
            var secret = FindYamlDocument(secretExamples, "kind: Secret", $"name: {name}");
            Assert.Contains("immutable: true", secret, StringComparison.Ordinal);
            Assert.Contains("ca.pem:", secret, StringComparison.Ordinal);
            Assert.Contains("cert.pem:", secret, StringComparison.Ordinal);
            Assert.Contains("key.pem:", secret, StringComparison.Ordinal);
            Assert.Contains(certificateMarker, secret, StringComparison.Ordinal);
            Assert.Contains(keyMarker, secret, StringComparison.Ordinal);
        }

        Assert.DoesNotMatch(@"(?m)^  name: coding-agent-(?:api-|worker-)?otlp-client-tls\s*$", secretExamples);
    }

    [Fact]
    public void ProductionOtlpTransport_UsesAuthoritativeReviewedConfigurationAcrossManifests()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "configmap.yaml"));
        var rendered = ReadVerifiedKubernetesArtifact("rendered-base.yaml");
        var allInOne = ReadVerifiedKubernetesArtifact("validation-input.yaml");

        foreach (var manifest in new[] { source, rendered, allInOne })
        {
            var sharedConfig = FindYamlDocument(
                manifest,
                "kind: ConfigMap",
                "name: coding-agent-config");
            var apiConfig = FindYamlDocument(
                manifest,
                "kind: ConfigMap",
                "name: coding-agent-api-config");
            var workerConfig = FindYamlDocument(
                manifest,
                "kind: ConfigMap",
                "name: coding-agent-worker-config");
            Assert.Contains(
                "OpenTelemetry__ShutdownFlushTimeoutMilliseconds: \"65000\"",
                sharedConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "OpenTelemetry__SelfDiagnosticsLogIntervalSeconds: \"60\"",
                sharedConfig,
                StringComparison.Ordinal);
            foreach (var workloadConfig in new[] { apiConfig, workerConfig })
            {
                Assert.DoesNotContain(
                    "OpenTelemetry__ShutdownFlushTimeoutMilliseconds",
                    workloadConfig,
                    StringComparison.Ordinal);
                Assert.DoesNotContain(
                    "OpenTelemetry__SelfDiagnosticsLogIntervalSeconds",
                    workloadConfig,
                    StringComparison.Ordinal);
            }
            Assert.Contains(
                "OpenTelemetry__Otlp__Endpoint: https://otel-collector.observability.svc.cluster.local:4317",
                sharedConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "OpenTelemetry__Otlp__AllowInsecureEndpoint: \"false\"",
                sharedConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "OpenTelemetry__RequireMutualTlsInProduction: \"true\"",
                sharedConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "OpenTelemetry__Otlp__TlsCaCertificatePath: /var/run/secrets/coding-agent/otlp-client/ca.pem",
                sharedConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "OpenTelemetry__Otlp__TlsClientCertificatePath: /var/run/secrets/coding-agent/otlp-client/cert.pem",
                sharedConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "OpenTelemetry__Otlp__TlsClientKeyPath: /var/run/secrets/coding-agent/otlp-client/key.pem",
                sharedConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "OpenTelemetry__Otlp__Compression: None",
                sharedConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "OpenTelemetry__Otlp__MetricTemporalityPreference: Cumulative",
                sharedConfig,
                StringComparison.Ordinal);
            Assert.Contains(
                "OpenTelemetry__Otlp__MetricDefaultHistogramAggregation: ExplicitBucketHistogram",
                sharedConfig,
                StringComparison.Ordinal);
            foreach (var forbiddenEnvironmentVariable in new[]
                     {
                         "OTEL_EXPORTER_OTLP_ENDPOINT",
                         "OTEL_EXPORTER_OTLP_HEADERS",
                         "OTEL_EXPORTER_OTLP_PROTOCOL",
                         "OTEL_EXPORTER_OTLP_TIMEOUT",
                         "OTEL_EXPORTER_OTLP_INSECURE",
                         "OTEL_EXPORTER_OTLP_COMPRESSION",
                         "OTEL_EXPORTER_OTLP_TRACES_HEADERS",
                         "OTEL_EXPORTER_OTLP_METRICS_PROTOCOL",
                         "OTEL_EXPORTER_OTLP_LOGS_TIMEOUT"
                     })
            {
                Assert.DoesNotContain(forbiddenEnvironmentVariable, manifest, StringComparison.Ordinal);
            }
            Assert.DoesNotContain(
                "OTEL_EXPORTER_OTLP_CERTIFICATE",
                manifest,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "OTEL_EXPORTER_OTLP_CLIENT_CERTIFICATE",
                manifest,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "OTEL_EXPORTER_OTLP_CLIENT_KEY",
                manifest,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE",
                manifest,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "OTEL_EXPORTER_OTLP_METRICS_DEFAULT_HISTOGRAM_AGGREGATION",
                manifest,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WorkerTerminationBudget_StartsDrainWithoutPassivePreStopDelay()
    {
        var worker = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "worker-deployment.yaml"));
        var rendered = ReadVerifiedKubernetesArtifact("rendered-base.yaml");
        var allInOne = ReadVerifiedKubernetesArtifact("validation-input.yaml");
        var configMaps = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "configmap.yaml"));
        var renderedWorker = FindYamlDocument(rendered, "kind: Deployment\nmetadata:", "name: coding-agent-worker");
        var allInOneWorker = FindYamlDocument(allInOne, "kind: Deployment\nmetadata:", "name: coding-agent-worker");

        var terminationGraceSeconds = ReadRequiredInt(worker, @"terminationGracePeriodSeconds:\s*(\d+)");
        var drainSeconds = ReadRequiredInt(
            configMaps,
            @"AgentJobs__ShutdownDrainSeconds:\s*""?(\d+)");
        var finalizationReserveSeconds = ReadRequiredInt(
            configMaps,
            @"AgentJobs__ShutdownFinalizationReserveSeconds:\s*""?(\d+)");
        var shutdownFlushTimeoutMilliseconds = ReadRequiredInt(
            configMaps,
            @"OpenTelemetry__ShutdownFlushTimeoutMilliseconds:\s*""?(\d+)");
        var shutdownFlushSeconds = checked((shutdownFlushTimeoutMilliseconds + 999) / 1000);

        Assert.DoesNotContain("preStop:", worker, StringComparison.Ordinal);
        Assert.DoesNotContain("preStop:", renderedWorker, StringComparison.Ordinal);
        Assert.DoesNotContain("preStop:", allInOneWorker, StringComparison.Ordinal);
        Assert.Equal(240, terminationGraceSeconds);
        Assert.Equal(terminationGraceSeconds, ReadRequiredInt(renderedWorker, @"terminationGracePeriodSeconds:\s*(\d+)"));
        Assert.Equal(terminationGraceSeconds, ReadRequiredInt(allInOneWorker, @"terminationGracePeriodSeconds:\s*(\d+)"));
        Assert.Equal(AgentJobOptions.DefaultShutdownFinalizationReserveSeconds, finalizationReserveSeconds);
        Assert.Equal(65_000, shutdownFlushTimeoutMilliseconds);
        Assert.True(
            drainSeconds + finalizationReserveSeconds + shutdownFlushSeconds < terminationGraceSeconds,
            $"Worker termination budget is unsafe: drain={drainSeconds}s, " +
            $"finalization={finalizationReserveSeconds}s, telemetry={shutdownFlushSeconds}s, " +
            $"grace={terminationGraceSeconds}s.");
    }

    [Fact]
    public void ApiTerminationBudget_PreservesTrafficDrainAndTelemetryFlushWindow()
    {
        var api = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "api-deployment.yaml"));
        var rendered = ReadVerifiedKubernetesArtifact("rendered-base.yaml");
        var allInOne = ReadVerifiedKubernetesArtifact("validation-input.yaml");
        var configMaps = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "configmap.yaml"));
        var renderedApi = FindYamlDocument(rendered, "kind: Deployment\nmetadata:", "name: coding-agent-api");
        var allInOneApi = FindYamlDocument(allInOne, "kind: Deployment\nmetadata:", "name: coding-agent-api");
        var shutdownFlushTimeoutMilliseconds = ReadRequiredInt(
            configMaps,
            @"OpenTelemetry__ShutdownFlushTimeoutMilliseconds:\s*""?(\d+)");
        var shutdownFlushSeconds = checked((shutdownFlushTimeoutMilliseconds + 999) / 1000);

        foreach (var apiDeployment in new[] { api, renderedApi, allInOneApi })
        {
            var terminationGraceSeconds = ReadRequiredInt(
                apiDeployment,
                @"terminationGracePeriodSeconds:\s*(\d+)");
            var preStopSeconds = ReadRequiredInt(apiDeployment, @"sleep\s+(\d+)");

            Assert.Equal(120, terminationGraceSeconds);
            Assert.Equal(15, preStopSeconds);
            Assert.True(
                terminationGraceSeconds - preStopSeconds > shutdownFlushSeconds,
                $"API termination budget is unsafe: grace={terminationGraceSeconds}s, " +
                $"preStop={preStopSeconds}s, telemetry={shutdownFlushSeconds}s.");
        }
    }

    [Fact]
    public void ApiHorizontalAutoscaling_IsExactAndWorkerRemainsSingleReplica()
    {
        var sourceApi = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "api-deployment.yaml"));
        var sourceWorker = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "worker-deployment.yaml"));
        var sourceHpa = File.ReadAllText(
            RepositoryTestPaths.GetRepositoryFile("deploy", "kubernetes", "horizontal-pod-autoscaler.yaml"));
        var rendered = ReadVerifiedKubernetesArtifact("rendered-base.yaml");

        Assert.DoesNotMatch(new Regex(@"(?m)^  replicas:\s+"), sourceApi);
        Assert.Single(Regex.Matches(sourceWorker, @"(?m)^  replicas:\s+1\s*$").Cast<Match>());
        Assert.Contains("apiVersion: autoscaling/v2", sourceHpa, StringComparison.Ordinal);
        Assert.Contains("kind: HorizontalPodAutoscaler", sourceHpa, StringComparison.Ordinal);
        Assert.Contains("name: coding-agent-api", sourceHpa, StringComparison.Ordinal);
        Assert.Contains("minReplicas: 2", sourceHpa, StringComparison.Ordinal);
        Assert.Contains("maxReplicas: 8", sourceHpa, StringComparison.Ordinal);
        Assert.Contains("averageUtilization: 65", sourceHpa, StringComparison.Ordinal);
        Assert.Contains("stabilizationWindowSeconds: 600", sourceHpa, StringComparison.Ordinal);

        var renderedApi = FindYamlDocument(rendered, "kind: Deployment\nmetadata:", "name: coding-agent-api");
        var renderedWorker = FindYamlDocument(rendered, "kind: Deployment\nmetadata:", "name: coding-agent-worker");
        var renderedHpa = FindYamlDocument(
            rendered,
            "kind: HorizontalPodAutoscaler\nmetadata:",
            "name: coding-agent-api");
        Assert.DoesNotMatch(new Regex(@"(?m)^  replicas:\s+"), renderedApi);
        Assert.Single(Regex.Matches(renderedWorker, @"(?m)^  replicas:\s+1\s*$").Cast<Match>());
        Assert.Contains("name: coding-agent-api", renderedHpa, StringComparison.Ordinal);
        Assert.DoesNotContain("name: coding-agent-worker", renderedHpa, StringComparison.Ordinal);
        Assert.Contains("minReplicas: 2", renderedHpa, StringComparison.Ordinal);
        Assert.Contains("maxReplicas: 8", renderedHpa, StringComparison.Ordinal);
        Assert.Contains("averageUtilization: 65", renderedHpa, StringComparison.Ordinal);
    }

    private static string ReadVerifiedKubernetesArtifact(string fileName) =>
        KubernetesArtifactTestReader.Read(fileName);

    private static int ReadRequiredInt(string source, string pattern)
    {
        var match = Regex.Match(source, pattern, RegexOptions.CultureInvariant);
        Assert.True(match.Success, $"Required integer pattern was not found: {pattern}");
        return int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string FindPodSpecListSection(string document, string sectionName)
    {
        var marker = $"\n      {sectionName}:\n";
        var markerIndex = document.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(markerIndex >= 0, $"Pod spec section was not found: {sectionName}");

        var sectionStart = markerIndex + marker.Length;
        var remainder = document[sectionStart..];
        var nextPeer = Regex.Match(
            remainder,
            @"(?m)^      [A-Za-z][A-Za-z0-9-]*:.*$");
        return nextPeer.Success ? remainder[..nextPeer.Index] : remainder;
    }

    private static string FindYamlDocument(string yaml, params string[] requiredFragments)
    {
        var matches = Regex.Split(yaml, @"(?m)^---\s*$")
            .Where(document => requiredFragments.All(fragment =>
                document.Contains(fragment, StringComparison.Ordinal)))
            .ToArray();

        Assert.Single(matches);
        return matches[0];
    }

}


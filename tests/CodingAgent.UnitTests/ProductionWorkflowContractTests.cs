using System.Text.RegularExpressions;

namespace CodingAgent.UnitTests;

public sealed class ProductionWorkflowContractTests
{
    [Fact]
    public void ProductionDeveloperFinishVerification_RequiresAuthenticatedWorkerOnlySigningMaterial()
    {
        const string freshJsonSetting = "\"RequireFreshDeveloperVerificationBeforeFinish\": true";
        const string authenticatedJsonSetting =
            "\"RequireAuthenticatedDeveloperVerificationBeforeFinish\": true";
        const string freshKubernetesSetting =
            "Agent__RequireFreshDeveloperVerificationBeforeFinish: \"true\"";
        const string authenticatedKubernetesSetting =
            "Agent__RequireAuthenticatedDeveloperVerificationBeforeFinish: \"true\"";
        const string signingSecret = "coding-agent-developer-receipt-signing-v0000";
        const string trustSecret = "coding-agent-developer-receipt-trust-v0000";
        const string signingPath =
            "/opt/coding-agent/developer-receipt-signing/signing-key.pem";
        const string trustPath =
            "/opt/coding-agent/developer-receipt-trust/trust-bundle.json";
        var baseSettings = ReadRepositoryFile("src/CodingAgent.Api/appsettings.json");
        var productionSettings = ReadRepositoryFile("src/CodingAgent.Api/appsettings.Production.json");
        var kubernetesConfig = ReadRepositoryFile("deploy/kubernetes/configmap.yaml");
        var secretExample = ReadRepositoryFile("deploy/kubernetes/secret.example.yaml");
        var apiDeployment = ReadRepositoryFile("deploy/kubernetes/api-deployment.yaml");
        var workerDeployment = ReadRepositoryFile("deploy/kubernetes/worker-deployment.yaml");
        var program = ReadRepositoryFile("src/CodingAgent.Api/Program.cs");
        var serviceCollectionExtensions = ReadRepositoryFile(
            "src/CodingAgent.Infrastructure/DependencyInjection/ServiceCollectionExtensions.cs");
        var boundaryGuard = ReadRepositoryFile(
            "src/CodingAgent.Infrastructure/Security/DeveloperReceiptAuthenticationBoundaryGuard.cs");
        var startupValidator = ReadRepositoryFile(
            "src/CodingAgent.Infrastructure/Security/DeveloperReceiptAuthenticationBoundaryStartupValidator.cs");

        Assert.Contains(freshJsonSetting, baseSettings, StringComparison.Ordinal);
        Assert.Contains(freshJsonSetting, productionSettings, StringComparison.Ordinal);
        Assert.Contains(authenticatedJsonSetting, productionSettings, StringComparison.Ordinal);
        Assert.Contains(freshKubernetesSetting, kubernetesConfig, StringComparison.Ordinal);
        Assert.Contains(authenticatedKubernetesSetting, kubernetesConfig, StringComparison.Ordinal);
        Assert.Contains("DeveloperReceiptAuthentication__Enabled: \"true\"", kubernetesConfig, StringComparison.Ordinal);
        Assert.Contains($"DeveloperReceiptAuthentication__SigningKeyPath: {signingPath}", kubernetesConfig, StringComparison.Ordinal);
        Assert.Contains($"DeveloperReceiptAuthentication__TrustBundlePath: {trustPath}", kubernetesConfig, StringComparison.Ordinal);
        Assert.Contains("DeveloperReceiptAuthentication__TrustBundleSha256: \"" + new string('0', 64) + "\"", kubernetesConfig, StringComparison.Ordinal);
        Assert.Contains("DeveloperReceiptAuthentication__MinimumTrustBundleSequence: \"1\"", kubernetesConfig, StringComparison.Ordinal);
        Assert.Contains("DeveloperReceiptAuthentication__ExpirationWarningSeconds: \"604800\"", kubernetesConfig, StringComparison.Ordinal);
        Assert.Contains("DeveloperReceiptAuthentication__SignTimeoutSeconds: \"10\"", kubernetesConfig, StringComparison.Ordinal);
        Assert.Contains("DeveloperReceiptAuthentication__SignCancellationGraceSeconds: \"2\"", kubernetesConfig, StringComparison.Ordinal);
        Assert.Contains("DeveloperReceiptAuthentication__MaxConcurrentSignOperations: \"2\"", kubernetesConfig, StringComparison.Ordinal);
        Assert.Contains("\"ExpirationWarningSeconds\": 604800", productionSettings, StringComparison.Ordinal);

        Assert.Contains(
            "AddHostedService<DeveloperReceiptAuthenticationBoundaryStartupValidator>()",
            serviceCollectionExtensions,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "AddHostedService<DeveloperReceiptAuthenticationBoundaryStartupValidator>()",
            program,
            StringComparison.Ordinal);
        Assert.Contains(
            "DeveloperReceiptAuthenticationOptions options",
            startupValidator,
            StringComparison.Ordinal);
        Assert.Contains(
            "IDeveloperReceiptAuthenticator authenticator",
            startupValidator,
            StringComparison.Ordinal);
        Assert.Contains(
            "DeveloperReceiptAuthenticationConfigurationSnapshot? configurationSnapshot = null",
            startupValidator,
            StringComparison.Ordinal);
        Assert.Contains("configurationSnapshot ?? new(options)", startupValidator, StringComparison.Ordinal);
        Assert.Contains(
            "DeveloperReceiptAuthenticationBoundaryGuard.Validate(_configuration.CreateOptions(), authenticator)",
            startupValidator,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "DeveloperReceiptAuthenticationBoundaryGuard.Validate(options, authenticator)",
            startupValidator,
            StringComparison.Ordinal);
        Assert.Contains("is not BoundedDeveloperReceiptAuthenticator", boundaryGuard, StringComparison.Ordinal);
        Assert.Contains(
            "ReferenceEquals(authenticator, DisabledDeveloperReceiptAuthenticator.Instance)",
            boundaryGuard,
            StringComparison.Ordinal);

        Assert.Contains(signingSecret, secretExample, StringComparison.Ordinal);
        Assert.Contains(trustSecret, secretExample, StringComparison.Ordinal);
        Assert.Contains("materialize-developer-receipt-signing", workerDeployment, StringComparison.Ordinal);
        Assert.Contains(signingSecret, workerDeployment, StringComparison.Ordinal);
        Assert.Contains(trustSecret, workerDeployment, StringComparison.Ordinal);
        Assert.Contains(signingPath, kubernetesConfig, StringComparison.Ordinal);
        Assert.Contains(trustPath, kubernetesConfig, StringComparison.Ordinal);
        Assert.DoesNotContain(signingSecret, apiDeployment, StringComparison.Ordinal);
        Assert.DoesNotContain(trustSecret, apiDeployment, StringComparison.Ordinal);
        Assert.DoesNotContain("DeveloperReceiptAuthentication__", apiDeployment, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "Agent__RequireFreshDeveloperVerificationBeforeFinish: \"false\"",
            kubernetesConfig,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "Agent__RequireAuthenticatedDeveloperVerificationBeforeFinish: \"false\"",
            kubernetesConfig,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionCi_RequiresFormattingBuildSqlSandboxAndSecurityGates()
    {
        var workflow = ReadWorkflow("production-ci.yml");
        var buildProperties = ReadRepositoryFile("Directory.Build.props");
        var productionDockerfile = ReadRepositoryFile("Dockerfile");
        var sandboxDockerfile = ReadRepositoryFile("Dockerfile.sandbox");
        var restoreProject = ReadRepositoryFile("tools/CodingAgent.EventArchiveRestore/CodingAgent.EventArchiveRestore.csproj");
        var archiveCoreProject = ReadRepositoryFile("tools/CodingAgent.EventArchive.Core/CodingAgent.EventArchive.Core.csproj");
        var retentionCoreProject = ReadRepositoryFile("tools/CodingAgent.EventRetention.Core/CodingAgent.EventRetention.Core.csproj");
        var sandboxBaseImage = ReadDockerSdkImage(sandboxDockerfile);
        const string hygieneCommand = "python3 tools/ci/validate_repository_text_hygiene.py .";

        Assert.Contains("<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", buildProperties, StringComparison.Ordinal);
        Assert.Contains("<MSBuildTreatWarningsAsErrors>true</MSBuildTreatWarningsAsErrors>", buildProperties, StringComparison.Ordinal);
        Assert.Contains("<RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>", buildProperties, StringComparison.Ordinal);
        Assert.Contains("<RestoreLockedMode>true</RestoreLockedMode>", buildProperties, StringComparison.Ordinal);
        Assert.Contains("<NuGetAudit>true</NuGetAudit>", buildProperties, StringComparison.Ordinal);
        Assert.Contains("<NuGetAuditMode>all</NuGetAuditMode>", buildProperties, StringComparison.Ordinal);
        Assert.Contains("<NuGetAuditLevel>low</NuGetAuditLevel>", buildProperties, StringComparison.Ordinal);
        Assert.Contains("NU1900;NU1901;NU1902;NU1903;NU1904;NU1905", buildProperties, StringComparison.Ordinal);
        Assert.Contains(hygieneCommand, workflow, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(workflow, Regex.Escape(hygieneCommand), RegexOptions.CultureInvariant).Count);
        AssertAppearsBefore(workflow, "- name: Check out source", hygieneCommand);
        AssertAppearsBefore(workflow, hygieneCommand, "- name: Install .NET SDK");
        AssertAppearsBefore(workflow, hygieneCommand, "- name: Restore");
        AssertAppearsBefore(workflow, hygieneCommand, "- name: Verify formatting");
        Assert.Contains("python3 tools/ci/validate_nuget_restore_boundary.py .", workflow, StringComparison.Ordinal);
        Assert.Contains("dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode", workflow, StringComparison.Ordinal);
        Assert.Contains(ProductionSqlServerImageAdmissionTests.ApprovedImage, workflow, StringComparison.Ordinal);
        Assert.Contains("dotnet list CodingAgent.slnx package --vulnerable --include-transitive --format json", workflow, StringComparison.Ordinal);
        ProductionFormattingCoverageTests.AssertSolutionWideFormatting(workflow);
        Assert.Contains("dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror", workflow, StringComparison.Ordinal);
        Assert.Contains("Publish isolated Event archive restore tool", workflow, StringComparison.Ordinal);
        Assert.Contains("tools/CodingAgent.EventArchiveRestore/CodingAgent.EventArchiveRestore.csproj", workflow, StringComparison.Ordinal);
        Assert.Contains("artifacts/event-archive-restore/", workflow, StringComparison.Ordinal);
        Assert.Contains("deploy/sql/event-archive-restore-target.sql", workflow, StringComparison.Ordinal);
        Assert.Contains("python3 tools/ci/validate_event_archive_restore_artifact.py", workflow, StringComparison.Ordinal);
        Assert.Contains("--report artifacts/event-archive-restore/validation-report.json", workflow, StringComparison.Ordinal);
        Assert.Contains("sha256sum event-archive-restore-target.sql", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("sha256sum artifacts/event-archive-restore/sql/event-archive-restore-target.sql", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("CodingAgent.EventArchiveRestore", productionDockerfile, StringComparison.Ordinal);
        Assert.Contains("CodingAgent.EventArchive.Core", restoreProject, StringComparison.Ordinal);
        Assert.Contains("CodingAgent.Domain", restoreProject, StringComparison.Ordinal);
        Assert.DoesNotContain("CodingAgent.Api", restoreProject, StringComparison.Ordinal);
        Assert.DoesNotContain("CodingAgent.EventArchive/CodingAgent.EventArchive.csproj", restoreProject, StringComparison.Ordinal);
        Assert.DoesNotContain("CodingAgent.Api", archiveCoreProject, StringComparison.Ordinal);
        Assert.DoesNotContain("CodingAgent.Api", retentionCoreProject, StringComparison.Ordinal);
        AssertAppearsBefore(workflow, "dotnet publish tools/CodingAgent.EventArchiveRestore/CodingAgent.EventArchiveRestore.csproj", "python3 tools/ci/validate_event_archive_restore_artifact.py");
        AssertAppearsBefore(workflow, "python3 tools/ci/validate_event_archive_restore_artifact.py", "- name: Run all tests with mandatory SQL integration");
        AssertAppearsBefore(workflow, "- name: Publish isolated Event archive restore tool", "- name: Run all tests with mandatory SQL integration");
        Assert.Contains("Publish Developer completion-result preflight tool", workflow, StringComparison.Ordinal);
        Assert.Contains("artifacts/developer-session-result-preflight/", workflow, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_REQUIRE_SQL_TESTS: \"true\"", workflow, StringComparison.Ordinal);
        Assert.Contains("dotnet test CodingAgent.slnx --configuration Release --no-build", workflow, StringComparison.Ordinal);
        Assert.Contains("python3 -m unittest discover -s tools/ci/tests -p \"test_*.py\"", workflow, StringComparison.Ordinal);
        Assert.Contains("python3 tools/ci/validate_release_production_gate.py .github/workflows/release-image.yml", workflow, StringComparison.Ordinal);

        Assert.Contains("- name: Build immutable sandbox image for Docker acceptance", workflow, StringComparison.Ordinal);
        Assert.Contains("--file Dockerfile.sandbox", workflow, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(workflow, Regex.Escape("--no-cache"), RegexOptions.CultureInvariant).Count);
        Assert.Contains("docker image inspect --format '{{.Id}}'", workflow, StringComparison.Ordinal);
        Assert.Contains("^sha256:[0-9a-f]{64}$", workflow, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_DOCKER_TEST_IMAGE=%s", workflow, StringComparison.Ordinal);
        Assert.Contains("sandbox-image-inspect.json", workflow, StringComparison.Ordinal);
        Assert.Contains("sandbox-image-vulnerability-scan.json", workflow, StringComparison.Ordinal);
        Assert.Contains("sandbox-image-sbom.cdx.json", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("DOCKER_ACCEPTANCE_IMAGE", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("docker pull", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain(sandboxBaseImage, workflow, StringComparison.Ordinal);
        Assert.Contains("tools/CodingAgent.CommandCapture/CodingAgent.CommandCapture.csproj", sandboxDockerfile, StringComparison.Ordinal);
        Assert.Contains("/opt/coding-agent/tools/command-capture/", sandboxDockerfile, StringComparison.Ordinal);

        Assert.Contains("CODING_AGENT_REQUIRE_DOCKER_TESTS: \"true\"", workflow, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_DOCKER_TEST_WORKSPACE: ${{ runner.temp }}/coding-agent-docker-tests", workflow, StringComparison.Ordinal);
        Assert.Contains("DOCKER_ACCEPTANCE_INSTANCE_ID: production-ci-${{ github.run_id }}-${{ github.run_attempt }}", workflow, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_DOCKER_TEST_INSTANCE_ID: ${{ env.DOCKER_ACCEPTANCE_INSTANCE_ID }}", workflow, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_DOCKER_TEST_DAEMON_ID=", workflow, StringComparison.Ordinal);
        Assert.Contains("[\"docker\", \"info\", \"--format\", \"{{json .ID}}\"]", workflow, StringComparison.Ordinal);
        Assert.Contains("FullyQualifiedName~CodingAgent.IntegrationTests.DockerDurableCommandLifecycleTests", workflow, StringComparison.Ordinal);
        Assert.Contains("artifacts/docker-acceptance/", workflow, StringComparison.Ordinal);
        Assert.Contains("docker-durable-lifecycle.trx", workflow, StringComparison.Ordinal);
        Assert.Contains("--settings tests/docker-acceptance.runsettings", workflow, StringComparison.Ordinal);
        Assert.Contains("tools/ci/validate_docker_acceptance.py", workflow, StringComparison.Ordinal);
        Assert.Contains("--expected-tests tests/docker-acceptance-tests.txt", workflow, StringComparison.Ordinal);
        Assert.Contains("--image-inspect artifacts/docker-acceptance/sandbox-image-inspect.json", workflow, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_DOCKER_TEST_RUNTIME_PROBE_OUTPUT: ${{ github.workspace }}/artifacts/docker-acceptance/sandbox-runtime-probe.json", workflow, StringComparison.Ordinal);
        Assert.Contains("--runtime-probe artifacts/docker-acceptance/sandbox-runtime-probe.json", workflow, StringComparison.Ordinal);
        Assert.Contains("--expected-image-reference \"${CODING_AGENT_DOCKER_TEST_IMAGE}\"", workflow, StringComparison.Ordinal);
        Assert.Contains("--expected-daemon-id \"${CODING_AGENT_DOCKER_TEST_DAEMON_ID}\"", workflow, StringComparison.Ordinal);
        Assert.Contains("--expected-container-user \"1654:1654\"", workflow, StringComparison.Ordinal);
        Assert.Contains("--expected-memory-bytes 1073741824", workflow, StringComparison.Ordinal);
        Assert.Contains("--expected-pids-limit 128", workflow, StringComparison.Ordinal);
        Assert.Contains("--expected-cpu-millicores 1000", workflow, StringComparison.Ordinal);
        Assert.Contains("--expected-tmpfs-bytes 134217728", workflow, StringComparison.Ordinal);
        Assert.Contains("tools/ci/audit_docker_acceptance_leaks.py", workflow, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(workflow, Regex.Escape("--instance-id \"${DOCKER_ACCEPTANCE_INSTANCE_ID}\""), RegexOptions.CultureInvariant).Count);
        Assert.Contains("--acceptance-evidence artifacts/docker-acceptance/validated-evidence.json", workflow, StringComparison.Ordinal);
        Assert.Contains("validated-evidence.json", workflow, StringComparison.Ordinal);
        Assert.Contains("trivy filesystem --scanners vuln,misconfig --severity HIGH,CRITICAL --exit-code 1", workflow, StringComparison.Ordinal);
        Assert.Contains("- name: Scan immutable sandbox acceptance image", workflow, StringComparison.Ordinal);
        Assert.Contains("- name: Scan production image", workflow, StringComparison.Ordinal);

        AssertAppearsBefore(workflow, "- name: Verify formatting", "- name: Build release with warnings as errors");
        AssertAppearsBefore(workflow, "- name: Build release with warnings as errors", "- name: Validate Kubernetes v1.36 production manifest contract");
        AssertAppearsBefore(workflow, "- name: Validate Kubernetes v1.36 production manifest contract", "- name: Run all tests with mandatory SQL integration");
        AssertAppearsBefore(workflow, "- name: Run all tests with mandatory SQL integration", "- name: Build immutable sandbox image for Docker acceptance");
        AssertAppearsBefore(workflow, "- name: Build immutable sandbox image for Docker acceptance", "- name: Scan immutable sandbox acceptance image");
        AssertAppearsBefore(workflow, "- name: Scan immutable sandbox acceptance image", "- name: Run mandatory Docker durable lifecycle integration");
        AssertAppearsBefore(workflow, "- name: Run mandatory Docker durable lifecycle integration", "- name: Validate mandatory Docker acceptance evidence");
        AssertAppearsBefore(workflow, "- name: Validate mandatory Docker acceptance evidence", "- name: Audit Docker acceptance resource leaks");
        AssertAppearsBefore(workflow, "- name: Audit Docker acceptance resource leaks", "- name: Build production image");
        AssertAppearsBefore(workflow, "- name: Build production image", "- name: Scan production image");
    }

    [Fact]
    public void DockerBuildContexts_ExcludeTransientWorkspaceArtifactsAndFreshNuGetCachesWithoutOverride()
    {
        const string transientRule = ".tmp-*";
        const string cacheRule = ".coding-agent-nuget-*";
        var repositoryRoot = RepositoryTestPaths.FindRepositoryRoot();
        var dockerIgnore = ReadRepositoryFile(".dockerignore").Replace("\r\n", "\n", StringComparison.Ordinal);
        var activeRules = dockerIgnore
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Trim().Length > 0 && !line.TrimStart().StartsWith('#'))
            .ToArray();

        Assert.True(activeRules.Length >= 4);
        Assert.Equal(1, activeRules.Count(line => line == transientRule));
        Assert.Equal(1, activeRules.Count(line => line == cacheRule));
        Assert.Equal(transientRule, activeRules[^4]);
        Assert.Equal(cacheRule, activeRules[^3]);
        Assert.Equal("**/App_Data", activeRules[^2]);
        Assert.Equal("**/App_Data/**", activeRules[^1]);
        Assert.DoesNotContain(
            activeRules,
            line => line.Contains(".tmp-", StringComparison.OrdinalIgnoreCase) && line != transientRule);
        Assert.DoesNotContain(
            activeRules,
            line => line.Contains("coding-agent-nuget", StringComparison.OrdinalIgnoreCase) && line != cacheRule);
        Assert.Empty(Directory.EnumerateFiles(repositoryRoot, "Dockerfile*.dockerignore", SearchOption.TopDirectoryOnly));

        var actionWorkflows = new[]
        {
            ReadWorkflow("release-image.yml"),
            ReadWorkflow("release-csi-probe-image.yml"),
            ReadWorkflow("release-azure-key-vault-verifier-image.yml"),
        };
        var actionRootContexts = actionWorkflows.Sum(workflow => Regex.Matches(
            workflow,
            @"(?m)^          context: \.$",
            RegexOptions.CultureInvariant).Count);
        Assert.Equal(8, actionRootContexts);
        var actionRootDockerfiles = actionWorkflows.Sum(workflow => Regex.Matches(
            workflow,
            @"(?m)^          file: Dockerfile(?:\.[A-Za-z0-9][A-Za-z0-9._-]*)?$",
            RegexOptions.CultureInvariant).Count);
        Assert.Equal(8, actionRootDockerfiles);
        Assert.DoesNotContain("build-contexts:", string.Join("\n", actionWorkflows), StringComparison.Ordinal);

        var production = ReadWorkflow("production-ci.yml");
        var cliBuildCommands = Regex.Matches(
            production,
            @"(?m)^          docker build \\$$",
            RegexOptions.CultureInvariant).Count;
        var cliRootContexts = Regex.Matches(
            production,
            @"(?m)^            \.$",
            RegexOptions.CultureInvariant).Count;
        Assert.Equal(2, cliBuildCommands);
        Assert.Equal(cliBuildCommands, cliRootContexts);
        Assert.Equal(10, actionRootContexts + cliRootContexts);
    }

    [Fact]
    public void ProductionBuildxDaemons_UseExplicitRemoteEntitlementBoundary()
    {
        const string setupBuildxAction =
            "docker/setup-buildx-action@8d2750c68a42422c14e847fe6c8ac0403b4cbd6f";
        var workflows = new[]
        {
            (
                Name: "release-image.yml",
                Endpoints: new[]
                {
                    "endpoint: docker-container://${{ steps.buildkit-primary.outputs.container }}",
                    "endpoint: docker-container://${{ steps.buildkit-repro.outputs.container }}"
                }),
            (
                Name: "release-csi-probe-image.yml",
                Endpoints: new[]
                {
                    "endpoint: docker-container://${{ steps.buildkit-primary.outputs.container }}",
                    "endpoint: docker-container://${{ steps.buildkit-verification.outputs.container }}"
                }),
            (
                Name: "release-azure-key-vault-verifier-image.yml",
                Endpoints: new[]
                {
                    "endpoint: docker-container://${{ steps.buildkit-primary.outputs.container }}",
                    "endpoint: docker-container://${{ steps.buildkit-verification.outputs.container }}"
                })
        };

        foreach (var (name, endpoints) in workflows)
        {
            var workflow = ReadWorkflow(name);
            Assert.Equal(2, Regex.Matches(workflow, @"(?m)^          driver: remote$").Count);
            Assert.Equal(2, Regex.Matches(workflow, @"(?m)^          endpoint: docker-container://").Count);
            Assert.Equal(2, Regex.Matches(
                workflow,
                "uses: " + Regex.Escape(setupBuildxAction),
                RegexOptions.CultureInvariant).Count);
            Assert.Equal(2, Regex.Matches(
                workflow,
                @"(?m)^          version: v0\.36\.1$",
                RegexOptions.CultureInvariant).Count);
            Assert.Equal(2, Regex.Matches(workflow, @"(?m)^          use: false$").Count);
            Assert.Equal(2, Regex.Matches(workflow, @"(?m)^          install: false$").Count);
            Assert.Equal(2, Regex.Matches(workflow, @"(?m)^          cleanup: true$").Count);
            var expectedWorkspaceBindings = name == "release-image.yml" ? 5 : 4;
            Assert.Equal(expectedWorkspaceBindings, Regex.Matches(
                workflow,
                Regex.Escape("--workspace \"${GITHUB_WORKSPACE}\""),
                RegexOptions.CultureInvariant).Count);
            Assert.Equal(8, Regex.Matches(
                workflow,
                Regex.Escape("--container \"${BUILDKIT_CONTAINER}\""),
                RegexOptions.CultureInvariant).Count);
            Assert.Equal(6, Regex.Matches(
                workflow,
                Regex.Escape("--builder \"${BUILDX_BUILDER}\""),
                RegexOptions.CultureInvariant).Count);
            Assert.DoesNotContain(
                "--container \"${{ env.BUILDKIT_CONTAINER }}\"",
                workflow,
                StringComparison.Ordinal);

            foreach (var command in new[] { "start", "verify", "capture", "cleanup" })
            {
                Assert.Equal(2, Regex.Matches(
                    workflow,
                    $"python3 tools/ci/remote_buildkit_boundary.py {command}",
                    RegexOptions.CultureInvariant).Count);
            }

            foreach (var endpoint in endpoints)
            {
                Assert.Contains(endpoint, workflow, StringComparison.Ordinal);
            }

            Assert.DoesNotContain("driver: docker-container", workflow, StringComparison.Ordinal);
            Assert.DoesNotContain("driver-opts:", workflow, StringComparison.Ordinal);
            Assert.DoesNotContain("buildkitd-flags:", workflow, StringComparison.Ordinal);
            Assert.DoesNotContain("buildkitd-config:", workflow, StringComparison.Ordinal);
            Assert.DoesNotContain("buildkitd-config-inline:", workflow, StringComparison.Ordinal);
            Assert.DoesNotContain("allow-insecure-entitlement", workflow, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("security.insecure", workflow, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("network.host", workflow, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(@"(?mi)^          allow\s*:", workflow);
            Assert.DoesNotMatch(@"(?mi)^          (?:config(?:-inline)?|append)\s*:", workflow);
        }

        var releasePromotion = ReadJob(ReadWorkflow("release-image.yml"), "promote");
        Assert.DoesNotContain(setupBuildxAction, releasePromotion, StringComparison.Ordinal);
        Assert.DoesNotContain("remote_buildkit_boundary.py", releasePromotion, StringComparison.Ordinal);
        Assert.Contains("version=\"v0.36.1\"", releasePromotion, StringComparison.Ordinal);
        Assert.Contains(
            "expected=\"48af8a397ebd60178778bf63611dbcebe5f5e7a9be90eb9147b24b9587455778\"",
            releasePromotion,
            StringComparison.Ordinal);
        Assert.Contains(
            "github.com/docker/buildx v0.36.1 1d8dde89b8aba914e05e45366770736fea1fd690",
            releasePromotion,
            StringComparison.Ordinal);

        var helper = ReadRepositoryFile("tools", "ci", "remote_buildkit_boundary.py")
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        var boundedProcess = ReadRepositoryFile("tools", "ci", "bounded_verifier_process.py")
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("moby/buildkit:v0.32.2@", helper, StringComparison.Ordinal);
        Assert.Contains(
            "sha256:28a898719c18a33f4e8000685287fa36fd0dd9560c6440227d3a732d79bb41d8",
            helper,
            StringComparison.Ordinal);
        Assert.Contains("BUILDKIT_COMMAND = (\"--log-format=text\",)", helper, StringComparison.Ordinal);
        Assert.Contains("\"--pull=always\"", helper, StringComparison.Ordinal);
        Assert.Contains("\"--privileged\"", helper, StringComparison.Ordinal);
        Assert.Contains("\"--network\",\n            \"bridge\"", helper, StringComparison.Ordinal);
        Assert.Contains("\"--restart=no\"", helper, StringComparison.Ordinal);
        Assert.Contains("\"Config.Cmd\": list(BUILDKIT_COMMAND)", helper, StringComparison.Ordinal);
        Assert.Contains("\"HostConfig.Privileged\": True", helper, StringComparison.Ordinal);
        Assert.Contains("\"HostConfig.NetworkMode\": \"bridge\"", helper, StringComparison.Ordinal);
        Assert.Contains("\"State.Running\": True", helper, StringComparison.Ordinal);
        Assert.Contains("^Driver:\\s+remote\\s*$", helper, StringComparison.Ordinal);
        Assert.Contains("run((\"docker\", \"buildx\", \"rm\", builder))", helper, StringComparison.Ordinal);
        Assert.Contains(
            "run((\"docker\", \"container\", \"rm\", \"--force\", container))",
            helper,
            StringComparison.Ordinal);
        Assert.Contains("BoundedProcessError, run_bounded", helper, StringComparison.Ordinal);
        Assert.Contains("COMMAND_TIMEOUT_SECONDS = 300", helper, StringComparison.Ordinal);
        Assert.Contains("run_bounded(", helper, StringComparison.Ordinal);
        Assert.Contains("timeout=COMMAND_TIMEOUT_SECONDS", helper, StringComparison.Ordinal);
        Assert.Contains("maximum=MAX_COMMAND_OUTPUT_BYTES", helper, StringComparison.Ordinal);
        Assert.Contains("stdin=subprocess.DEVNULL", boundedProcess, StringComparison.Ordinal);
        Assert.Contains("close_fds=True", boundedProcess, StringComparison.Ordinal);
        Assert.Contains("shell=False", boundedProcess, StringComparison.Ordinal);
        Assert.Contains("if not path.is_absolute():", helper, StringComparison.Ordinal);
        Assert.Contains("sys.platform != \"linux\"", helper, StringComparison.Ordinal);
        Assert.Contains("workspace.anchor != \"/\"", helper, StringComparison.Ordinal);
        Assert.Contains("os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC", helper, StringComparison.Ordinal);
        Assert.Contains(
            "os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC",
            helper,
            StringComparison.Ordinal);
        Assert.Contains("dir_fd=current_fd", helper, StringComparison.Ordinal);
        Assert.Contains("follow_symlinks=False", helper, StringComparison.Ordinal);
        Assert.Contains("value.st_nlink != 1", helper, StringComparison.Ordinal);
        Assert.Contains("os.fsync(file_fd)", helper, StringComparison.Ordinal);
        Assert.Contains("os.fsync(directory_fd)", helper, StringComparison.Ordinal);
        Assert.Contains("Refusing to replace pre-existing BuildKit evidence", helper, StringComparison.Ordinal);
        Assert.DoesNotContain(".write_text(content", helper, StringComparison.Ordinal);
        Assert.DoesNotContain("--allow-insecure-entitlement=", helper, StringComparison.Ordinal);

        foreach (var document in new[]
                 {
                     ReadRepositoryFile("README.md"),
                     ReadRepositoryFile("docs", "production-deployment.md"),
                     ReadRepositoryFile("docs", "operations-runbook.md"),
                 })
        {
            Assert.Contains("explicit BuildKit daemon + Buildx remote driver", document, StringComparison.Ordinal);
            Assert.Contains("BuildKit evidence custody", document, StringComparison.Ordinal);
            Assert.Contains("O_NOFOLLOW", document, StringComparison.Ordinal);
            Assert.Contains("O_EXCL", document, StringComparison.Ordinal);
            Assert.DoesNotContain("buildkitd-flags: --log-format=text", document, StringComparison.Ordinal);
            Assert.Contains(
                "repository/local contract passed; live production acceptance pending",
                document,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void NuGetRestoreContexts_RequireFreshRunJobIsolationAndBypassAmbientHttpCache()
    {
        var workflowContexts = new[]
        {
            (
                Workflow: "production-ci.yml",
                Job: "test-build-scan",
                RestoreStep: "Restore",
                Packages: "${{ github.workspace }}/.coding-agent-nuget-${{ github.run_id }}-${{ github.run_attempt }}-test-build-scan/packages",
                HttpCache: "${{ github.workspace }}/.coding-agent-nuget-${{ github.run_id }}-${{ github.run_attempt }}-test-build-scan/http-cache"),
            (
                Workflow: "release-image.yml",
                Job: "quality-gate",
                RestoreStep: "Restore release source",
                Packages: "${{ github.workspace }}/.coding-agent-nuget-${{ github.run_id }}-${{ github.run_attempt }}-quality-gate/packages",
                HttpCache: "${{ github.workspace }}/.coding-agent-nuget-${{ github.run_id }}-${{ github.run_attempt }}-quality-gate/http-cache"),
            (
                Workflow: "release-image.yml",
                Job: "pushed-sandbox-production-gate",
                RestoreStep: "Restore pushed-digest gate source",
                Packages: "${{ github.workspace }}/.coding-agent-nuget-${{ github.run_id }}-${{ github.run_attempt }}-pushed-sandbox-production-gate/packages",
                HttpCache: "${{ github.workspace }}/.coding-agent-nuget-${{ github.run_id }}-${{ github.run_attempt }}-pushed-sandbox-production-gate/http-cache"),
            (
                Workflow: "publish-evaluation-fixture-registry.yml",
                Job: "preflight",
                RestoreStep: "Restore locked dependency graph",
                Packages: "${{ github.workspace }}/.coding-agent-nuget-${{ github.run_id }}-${{ github.run_attempt }}-preflight/packages",
                HttpCache: "${{ github.workspace }}/.coding-agent-nuget-${{ github.run_id }}-${{ github.run_attempt }}-preflight/http-cache"),
        };

        const string prepareStep = "Prepare fresh NuGet restore caches";
        const string validatorStep = "Validate NuGet restore invocation boundary";
        const string validatorCommand = "run: python3 tools/ci/validate_nuget_restore_boundary.py .";
        var workflowRestoreCommands = new List<string>();

        foreach (var context in workflowContexts)
        {
            var workflow = ReadWorkflow(context.Workflow);
            var job = ReadJob(workflow, context.Job);
            var preflight = ReadStep(job, prepareStep);
            var restore = ReadStep(job, context.RestoreStep);

            Assert.Contains($"      NUGET_PACKAGES: {context.Packages}", job, StringComparison.Ordinal);
            Assert.Contains($"      NUGET_HTTP_CACHE_PATH: {context.HttpCache}", job, StringComparison.Ordinal);
            var usesHardenedJobDefault =
                (context.Workflow == "production-ci.yml" && context.Job == "test-build-scan") ||
                context.Workflow == "release-image.yml";
            if (usesHardenedJobDefault)
            {
                Assert.DoesNotContain("shell:", preflight, StringComparison.Ordinal);
                Assert.Contains(
                    "    defaults:\n" +
                    "      run:\n" +
                    "        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}\n",
                    job,
                    StringComparison.Ordinal);
                Assert.Single(Regex.Matches(job, "(?m)^      BASH_ENV: \"\"$", RegexOptions.CultureInvariant));
                Assert.Single(Regex.Matches(job, "(?m)^      ENV: \"\"$", RegexOptions.CultureInvariant));
            }
            else
            {
                Assert.Contains("shell: bash", preflight, StringComparison.Ordinal);
            }
            Assert.Contains("set -euo pipefail", preflight, StringComparison.Ordinal);
            Assert.Contains("cache_root=\"${NUGET_PACKAGES%/packages}\"", preflight, StringComparison.Ordinal);
            Assert.Contains(
                "expected_root=\"${GITHUB_WORKSPACE}/.coding-agent-nuget-${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}-${GITHUB_JOB}\"",
                preflight,
                StringComparison.Ordinal);
            Assert.Contains("[[ -e \"${cache_root}\" || -L \"${cache_root}\" ]]", preflight, StringComparison.Ordinal);
            Assert.Contains("install -d -m 0700 -- \"${cache_root}\"", preflight, StringComparison.Ordinal);
            Assert.Contains(
                "install -d -m 0700 -- \"${NUGET_PACKAGES}\" \"${NUGET_HTTP_CACHE_PATH}\"",
                preflight,
                StringComparison.Ordinal);
            Assert.Contains(validatorCommand, ReadStep(job, validatorStep), StringComparison.Ordinal);
            AssertStepImmediatelyBefore(job, prepareStep, validatorStep);
            AssertStepImmediatelyBefore(job, validatorStep, context.RestoreStep);

            var command = Regex.Match(
                restore,
                @"(?m)^\s*run:\s*(?<command>dotnet restore[^\r\n]+)$",
                RegexOptions.CultureInvariant);
            Assert.True(command.Success, $"Restore step must expose one literal dotnet restore command: {context.Workflow}/{context.Job}");
            workflowRestoreCommands.Add(command.Groups["command"].Value);
        }

        var dockerRestoreCommands = new List<string>();
        foreach (var dockerfileName in new[] { "Dockerfile", "Dockerfile.sandbox", "Dockerfile.csi-probe" })
        {
            var dockerfile = ReadRepositoryFile(dockerfileName).Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert.Single(Regex.Matches(
                dockerfile,
                @"(?m)^\s*NUGET_PACKAGES=/tmp/coding-agent-nuget/packages \\\s*$",
                RegexOptions.CultureInvariant));
            Assert.Single(Regex.Matches(
                dockerfile,
                @"(?m)^\s*NUGET_HTTP_CACHE_PATH=/tmp/coding-agent-nuget/http-cache\s*$",
                RegexOptions.CultureInvariant));
            Assert.Contains("RUN test ! -e /tmp/coding-agent-nuget \\", dockerfile, StringComparison.Ordinal);
            Assert.Contains("&& test ! -L /tmp/coding-agent-nuget \\", dockerfile, StringComparison.Ordinal);
            Assert.Contains("&& install -d -m 0700 /tmp/coding-agent-nuget \\", dockerfile, StringComparison.Ordinal);
            Assert.Contains(
                "&& install -d -m 0700 \"${NUGET_PACKAGES}\" \"${NUGET_HTTP_CACHE_PATH}\" \\",
                dockerfile,
                StringComparison.Ordinal);

            dockerRestoreCommands.AddRange(
                Regex.Matches(
                        dockerfile,
                        @"(?m)\bdotnet restore\s+[^\r\n]+",
                        RegexOptions.CultureInvariant)
                    .Select(match => match.Value.TrimEnd(' ', '\\')));
        }

        var allRestoreCommands = workflowRestoreCommands.Concat(dockerRestoreCommands).ToArray();
        Assert.Equal(11, allRestoreCommands.Length);
        foreach (var command in allRestoreCommands)
        {
            Assert.Single(Regex.Matches(
                command,
                @"(?<![A-Za-z0-9_-])--no-http-cache(?![A-Za-z0-9_-])",
                RegexOptions.CultureInvariant));
            Assert.DoesNotContain("--packages", command, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("RestorePackagesPath", command, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ProductionCi_RequiresProtectedLinuxEvaluationArtifactCustodyGate()
    {
        var workflow = ReadWorkflow("production-ci.yml");
        var build = ReadJob(workflow, "test-build-scan");
        var custodyStep = ReadStep(build, "Run protected Linux evaluation artifact custody tests");
        var custodyUpload = ReadStep(build, "Upload protected Linux evaluation artifact custody evidence");
        var evaluationTests = ReadRepositoryFile("tests", "CodingAgent.IntegrationTests", "EvaluationCommandTests.cs");

        Assert.Contains("runs-on: ubuntu-24.04", build, StringComparison.Ordinal);
        Assert.Contains("dotnet test tests/CodingAgent.IntegrationTests/CodingAgent.IntegrationTests.csproj", custodyStep, StringComparison.Ordinal);
        Assert.Contains("--configuration Release", custodyStep, StringComparison.Ordinal);
        Assert.Contains("--no-build", custodyStep, StringComparison.Ordinal);
        Assert.Contains("--nologo", custodyStep, StringComparison.Ordinal);
        Assert.Contains("--filter \"FullyQualifiedName~EvaluationCommandTests\"", custodyStep, StringComparison.Ordinal);
        Assert.Contains("--logger \"console;verbosity=minimal\"", custodyStep, StringComparison.Ordinal);
        Assert.Contains("--logger \"trx;LogFileName=evaluation-artifact-custody.trx\"", custodyStep, StringComparison.Ordinal);
        Assert.Contains("--results-directory artifacts/evaluation-artifact-custody", custodyStep, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error", custodyStep, StringComparison.Ordinal);
        Assert.DoesNotContain("if:", custodyStep, StringComparison.Ordinal);

        Assert.Contains("if: always()", custodyUpload, StringComparison.Ordinal);
        Assert.Contains("actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a", custodyUpload, StringComparison.Ordinal);
        Assert.Contains("production-ci-evaluation-artifact-custody-${{ github.sha }}-${{ github.run_id }}-${{ github.run_attempt }}", custodyUpload, StringComparison.Ordinal);
        Assert.Contains("path: artifacts/evaluation-artifact-custody/evaluation-artifact-custody.trx", custodyUpload, StringComparison.Ordinal);
        Assert.Contains("if-no-files-found: error", custodyUpload, StringComparison.Ordinal);
        Assert.Contains("include-hidden-files: false", custodyUpload, StringComparison.Ordinal);
        Assert.Contains("overwrite: false", custodyUpload, StringComparison.Ordinal);
        Assert.Contains("retention-days: 14", custodyUpload, StringComparison.Ordinal);

        AssertAppearsBefore(build, "- name: Run all tests with mandatory SQL integration", "- name: Run protected Linux evaluation artifact custody tests");
        AssertAppearsBefore(build, "- name: Run protected Linux evaluation artifact custody tests", "- name: Upload protected Linux evaluation artifact custody evidence");
        AssertAppearsBefore(build, "- name: Upload protected Linux evaluation artifact custody evidence", "- name: Build immutable sandbox image for Docker acceptance");

        Assert.Contains("JobLoader_RootSymlinkOrReparsePoint_IsRejectedWhenSupported", evaluationTests, StringComparison.Ordinal);
        Assert.Contains("Gate_OutputDirectoryAlias_IsRejectedBeforeEvidenceMutationWhenSupported", evaluationTests, StringComparison.Ordinal);
        Assert.Contains("Gate_FixtureSymlinkOrReparsePoint_IsRejectedWhenSupported", evaluationTests, StringComparison.Ordinal);
        Assert.True(
            Regex.Matches(evaluationTests, "Protected Linux evaluation tests require directory symlink support", RegexOptions.CultureInvariant).Count >= 2,
            "Protected Linux evaluation coverage must fail when directory symlink creation is unavailable.");
        Assert.True(
            Regex.Matches(evaluationTests, "Protected Linux evaluation tests require file symlink support", RegexOptions.CultureInvariant).Count >= 1,
            "Protected Linux evaluation coverage must fail when file symlink creation is unavailable.");
        Assert.True(
            Regex.Matches(evaluationTests, "Protected Linux evaluation tests require hardlink support", RegexOptions.CultureInvariant).Count >= 3,
            "Protected Linux evaluation coverage must fail when hardlink creation is unavailable.");
    }

    [Fact]
    public void ProductionCi_RestoreArtifactClosureAndPublishedRecoveryHelpRemainFailClosed()
    {
        var workflow = ReadWorkflow("production-ci.yml");
        var build = ReadJob(workflow, "test-build-scan");
        var publish = ReadStep(build, "Publish isolated Event archive restore tool");
        var restoreProject = ReadRepositoryFile("tools", "CodingAgent.EventArchiveRestore", "CodingAgent.EventArchiveRestore.csproj");
        var restoreCommand = ReadRepositoryFile("tools", "CodingAgent.EventArchiveRestore", "EventArchiveRestoreCommand.cs");
        var restoreEvidence = ReadRepositoryFile("tools", "CodingAgent.EventArchiveRestore", "EventArchiveRestoreEvidence.cs");
        var preparedReceipt = ReadRepositoryFile("tools", "CodingAgent.EventArchiveRestore", "EventArchiveRestorePreparedReceipt.cs");
        var validator = ReadRepositoryFile("tools", "ci", "validate_event_archive_restore_artifact.py");
        var validatorTests = ReadRepositoryFile("tools", "ci", "tests", "test_event_archive_restore_artifact.py");
        var allowedFirstPartyFiles = ReadPythonStringCollection(validator, "ALLOWED_FIRST_PARTY_FILES");
        var expectedFirstPartyLibraries = ReadPythonStringCollection(validator, "EXPECTED_FIRST_PARTY_LIBRARIES");
        var bannedDependencyPrefixes = ReadPythonStringCollection(validator, "BANNED_DEPENDENCY_PREFIXES");

        Assert.Contains("--output artifacts/event-archive-restore", publish, StringComparison.Ordinal);
        Assert.Contains("/p:UseAppHost=false", publish, StringComparison.Ordinal);
        Assert.Contains("/p:PublishReadyToRun=false", publish, StringComparison.Ordinal);
        Assert.Contains("deploy/sql/event-archive-restore-target.sql", publish, StringComparison.Ordinal);
        Assert.Contains("sha256sum event-archive-restore-target.sql", publish, StringComparison.Ordinal);
        Assert.Contains("CodingAgent.EventArchiveRestore.dll --help", publish, StringComparison.Ordinal);
        Assert.Contains("artifacts/event-archive-restore/published-help.txt", publish, StringComparison.Ordinal);
        Assert.Contains("validate_event_archive_restore_artifact.py", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("CodingAgent.Api", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("CodingAgent.Worker", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("appsettings", publish, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("staticwebassets", publish, StringComparison.OrdinalIgnoreCase);
        AssertAppearsBefore(publish, "CodingAgent.EventArchiveRestore.dll --help", "validate_event_archive_restore_artifact.py");

        Assert.DoesNotContain("CodingAgent.Api", restoreProject, StringComparison.Ordinal);
        Assert.DoesNotContain("CodingAgent.Worker", restoreProject, StringComparison.Ordinal);
        Assert.DoesNotContain("CodingAgent.Infrastructure", restoreProject, StringComparison.Ordinal);
        Assert.Equal(
            [
                "CodingAgent.Domain.dll",
                "CodingAgent.Domain.pdb",
                "CodingAgent.EventArchive.Core.dll",
                "CodingAgent.EventArchive.Core.pdb",
                "CodingAgent.EventArchiveRestore.deps.json",
                "CodingAgent.EventArchiveRestore.dll",
                "CodingAgent.EventArchiveRestore.pdb",
                "CodingAgent.EventArchiveRestore.runtimeconfig.json",
                "CodingAgent.EventRetention.Core.dll",
                "CodingAgent.EventRetention.Core.pdb"
            ],
            allowedFirstPartyFiles);
        Assert.Equal(
            [
                "CodingAgent.Domain",
                "CodingAgent.EventArchive.Core",
                "CodingAgent.EventArchiveRestore",
                "CodingAgent.EventRetention.Core"
            ],
            expectedFirstPartyLibraries);
        Assert.Contains("CodingAgent.Api", bannedDependencyPrefixes);
        Assert.Contains("CodingAgent.Application", bannedDependencyPrefixes);
        Assert.Contains("CodingAgent.Infrastructure", bannedDependencyPrefixes);
        Assert.Contains("Microsoft.AspNetCore", bannedDependencyPrefixes);
        Assert.Contains("Microsoft.SemanticKernel", bannedDependencyPrefixes);
        Assert.Contains("OpenAI", bannedDependencyPrefixes);
        Assert.Contains("OpenTelemetry", bannedDependencyPrefixes);

        Assert.Contains("root / \"published-help.txt\"", validator, StringComparison.Ordinal);
        Assert.Contains("root / \"sql\" / SQL_FILE", validator, StringComparison.Ordinal);
        Assert.Contains("root / \"sql\" / f\"{SQL_FILE}.sha256\"", validator, StringComparison.Ordinal);
        Assert.Contains("lowered_name.startswith(\"appsettings\")", validator, StringComparison.Ordinal);
        Assert.Contains("\"staticwebassets\" in lowered_name", validator, StringComparison.Ordinal);
        Assert.Contains("if path.suffix.lower() == \".exe\":", validator, StringComparison.Ordinal);
        Assert.Contains("if path.name.startswith(\"CodingAgent.\"):", validator, StringComparison.Ordinal);
        Assert.Contains("set(first_party) != EXPECTED_FIRST_PARTY_LIBRARIES", validator, StringComparison.Ordinal);
        Assert.Contains("Restore SQL checksum does not match the published SQL payload.", validator, StringComparison.Ordinal);

        Assert.Contains("Recover final evidence after target commit when only the prepared receipt remains:", validator, StringComparison.Ordinal);
        Assert.Contains("Verify authenticated restore evidence and its schema-matched sibling prepared receipt (read-only):", validator, StringComparison.Ordinal);
        Assert.Contains("--runtime-policy <strict-read-only-json>", validator, StringComparison.Ordinal);
        Assert.Contains("--runtime-observation <strict-dsse-json>", validator, StringComparison.Ordinal);
        Assert.Contains("--runtime-observation-trust-bundle <strict-json>", validator, StringComparison.Ordinal);
        Assert.Contains("--runtime-observation-trust-bundle-sha256 <64-lowercase-hex>", validator, StringComparison.Ordinal);
        Assert.Contains("--runtime-observation-min-sequence <positive-integer>", validator, StringComparison.Ordinal);
        Assert.Contains("--runtime-observation-min-trust-bundle-sequence <positive-integer>", validator, StringComparison.Ordinal);
        Assert.Contains("reads both the strict runtime policy and signed runtime observation three times", validator, StringComparison.Ordinal);
        Assert.Contains("authenticated v3 prepared receipt before commit", validator, StringComparison.Ordinal);
        Assert.Contains("publishing v4 final evidence", validator, StringComparison.Ordinal);
        Assert.Contains("Evidence recovery reads its current runtime policy and signed runtime observation twice.", validator, StringComparison.Ordinal);
        Assert.Contains("pinned organizational key signed the DSSE statement", validator, StringComparison.Ordinal);
        Assert.Contains("observer correctly read Kubernetes", validator, StringComparison.Ordinal);
        Assert.Contains("A prepared receipt is never a success signal.", validator, StringComparison.Ordinal);
        Assert.Contains("cannot prove the original commit time", validator, StringComparison.Ordinal);
        Assert.Contains("SQL evidence recovery must use a separately provisioned SELECT-only identity", validator, StringComparison.Ordinal);
        Assert.Contains("coding_agent_event_archive_restore_recovery", validator, StringComparison.Ordinal);
        Assert.Contains("ApplicationIntent=ReadOnly is only a routing intent, not an authorization boundary", validator, StringComparison.Ordinal);
        Assert.Contains("CodingAgent.EventArchiveRestore recover-evidence", restoreCommand, StringComparison.Ordinal);
        Assert.Contains("coding_agent_event_archive_restore_recovery", restoreCommand, StringComparison.Ordinal);
        Assert.Contains("cannot prove the original commit time or atomicity across detached artifacts and target publication", restoreCommand, StringComparison.Ordinal);
        Assert.Contains("--runtime-policy <strict-read-only-json>", restoreCommand, StringComparison.Ordinal);
        Assert.Contains("--runtime-observation <strict-dsse-json>", restoreCommand, StringComparison.Ordinal);
        Assert.Contains("--runtime-observation-trust-bundle <strict-json>", restoreCommand, StringComparison.Ordinal);
        Assert.Contains("--runtime-observation-trust-bundle-sha256 <64-lowercase-hex>", restoreCommand, StringComparison.Ordinal);
        Assert.Contains("--runtime-observation-min-sequence <positive-integer>", restoreCommand, StringComparison.Ordinal);
        Assert.Contains("--runtime-observation-min-trust-bundle-sequence <positive-integer>", restoreCommand, StringComparison.Ordinal);
        Assert.Contains("--runtime-observation is required for restore or evidence recovery.", restoreCommand, StringComparison.Ordinal);
        Assert.Contains("--runtime-observation-trust-bundle is required for restore or evidence recovery.", restoreCommand, StringComparison.Ordinal);
        Assert.Contains("authenticated v3 prepared receipt before commit", restoreCommand, StringComparison.Ordinal);
        Assert.Contains("publishing v4 final evidence", restoreCommand, StringComparison.Ordinal);
        Assert.Contains("pinned organizational key signed the DSSE statement", restoreCommand, StringComparison.Ordinal);
        Assert.Contains("observer correctly read Kubernetes", restoreCommand, StringComparison.Ordinal);
        Assert.Contains("public const string SchemaVersion = \"coding-agent-event-archive-restore-evidence/v4\";", restoreEvidence, StringComparison.Ordinal);
        Assert.Contains("public const string CheckSchemaVersion = \"coding-agent-event-archive-restore-evidence-check/v4\";", restoreEvidence, StringComparison.Ordinal);
        Assert.Contains("public const string SchemaVersion = \"coding-agent-event-archive-restore-prepared-receipt/v3\";", preparedReceipt, StringComparison.Ordinal);

        Assert.Contains("test_rejects_help_without_recovery_or_non_atomic_boundary", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_api_or_runtime_content", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_banned_dependency_even_without_corresponding_file", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_first_party_dependency_closure_drift", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_sql_checksum_drift", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_sql_without_select_only_recovery_role_contract", validatorTests, StringComparison.Ordinal);
        Assert.Contains("appsettings.Production.json", validatorTests, StringComparison.Ordinal);
        Assert.Contains("CodingAgent.Api.staticwebassets.runtime.json", validatorTests, StringComparison.Ordinal);
        Assert.Contains("CodingAgent.EventArchive.exe", validatorTests, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionCi_RestoreArtifactAndPublicationCustodyRemainStableHandleAndRaceClosed()
    {
        var validator = ReadRepositoryFile("tools", "ci", "validate_event_archive_restore_artifact.py");
        var publication = ReadRepositoryFile("tools", "ci", "event_archive_restore_publication.py");
        var validatorTests = ReadRepositoryFile(
            "tools",
            "ci",
            "tests",
            "test_event_archive_restore_artifact.py");
        var publicationTests = ReadRepositoryFile(
            "tools",
            "ci",
            "tests",
            "test_event_archive_restore_publication.py");

        foreach (var source in new[] { validator, publication })
        {
            Assert.Contains("O_NOFOLLOW", source, StringComparison.Ordinal);
            Assert.Contains("os.fstat", source, StringComparison.Ordinal);
            Assert.Contains("st_nlink", source, StringComparison.Ordinal);
            Assert.Contains("FILE_ATTRIBUTE_REPARSE_POINT", source, StringComparison.Ordinal);
            Assert.Contains("stable_identity", source, StringComparison.Ordinal);
            Assert.Contains("parse_constant=reject_nonstandard_constant", source, StringComparison.Ordinal);
        }

        Assert.Contains("absolute_without_resolving", validator, StringComparison.Ordinal);
        Assert.Contains("require_unchanged_enumerated_tree", validator, StringComparison.Ordinal);
        Assert.Contains("os.path.lexists(report_path)", validator, StringComparison.Ordinal);
        Assert.Contains("flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL", validator, StringComparison.Ordinal);
        Assert.Contains("expected_identity=identities[sql_path]", validator, StringComparison.Ordinal);
        Assert.Contains("expected_identity=identities[checksum_path]", validator, StringComparison.Ordinal);

        Assert.Contains("require_json_string", publication, StringComparison.Ordinal);
        Assert.Contains("require_positive_json_integer", publication, StringComparison.Ordinal);
        Assert.Contains("enumerate_physical_publication_tree", publication, StringComparison.Ordinal);
        Assert.Contains("require_unchanged_publication_tree", publication, StringComparison.Ordinal);
        Assert.Contains("if os.path.lexists(path):", publication, StringComparison.Ordinal);
        Assert.Contains("flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL", publication, StringComparison.Ordinal);

        foreach (var mutationTest in new[]
                 {
                     "test_read_stable_bytes_rejects_identity_change_during_read",
                     "test_rejects_file_replacement_after_initial_enumeration",
                     "test_rejects_tree_mutation_before_final_confirmation",
                     "test_report_writer_never_overwrites_preexisting_bytes",
                     "test_rejects_simulated_nested_windows_reparse_directory",
                     "test_rejects_hard_linked_payload_when_link_count_is_available",
                     "test_enforces_file_count_and_total_byte_bounds"
                 })
        {
            Assert.Contains(mutationTest, validatorTests, StringComparison.Ordinal);
        }

        foreach (var mutationTest in new[]
                 {
                     "test_subject_files_rejects_nested_windows_reparse_directory",
                     "test_validate_predicate_rejects_string_coercion_for_integer_fields",
                     "test_read_bytes_rejects_identity_change_during_read",
                     "test_require_file_rejects_reparse_points_and_hardlinks",
                     "test_finalize_rejects_hard_linked_bundle",
                     "test_verify_rejects_non_string_attestation_id",
                     "test_verify_rejects_top_level_reparse_entry",
                     "test_verify_rejects_tree_identity_drift_before_final_confirmation"
                 })
        {
            Assert.Contains(mutationTest, publicationTests, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ProductionCi_MandatorySqlRecoveryAndPublicationEvidenceDoNotSilentlySkipOrOverclaim()
    {
        var workflow = ReadWorkflow("production-ci.yml");
        var build = ReadJob(workflow, "test-build-scan");
        var mandatorySql = ReadStep(build, "Run all tests with mandatory SQL integration");
        var solution = ReadRepositoryFile("CodingAgent.slnx");
        var sqlRestoreTests = ReadRepositoryFile("tests", "CodingAgent.IntegrationTests", "EventArchiveRestoreSqlServerTests.cs");
        var sqlTestAttributes = ReadRepositoryFile("tests", "CodingAgent.IntegrationTests", "SqlServerTestAttributes.cs");
        var sqlFixture = ReadRepositoryFile("tests", "CodingAgent.IntegrationTests", "SqlServerAgentJobStoreTests.cs");
        var publication = ReadRepositoryFile("tools", "ci", "event_archive_restore_publication.py");
        var publicationTests = ReadRepositoryFile("tools", "ci", "tests", "test_event_archive_restore_publication.py");

        Assert.Contains("CODING_AGENT_REQUIRE_SQL_TESTS: \"true\"", mandatorySql, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_SQL_TEST_MASTER_CONNECTION:", mandatorySql, StringComparison.Ordinal);
        Assert.Contains("dotnet test CodingAgent.slnx --configuration Release --no-build --no-restore --nologo", mandatorySql, StringComparison.Ordinal);
        Assert.DoesNotContain("--filter", mandatorySql, StringComparison.Ordinal);
        Assert.Contains("tests/CodingAgent.IntegrationTests/CodingAgent.IntegrationTests.csproj", solution, StringComparison.Ordinal);

        foreach (var recoveryTest in new[]
                 {
                     "SqlRecovery_RebuildsEvidenceWithoutMutatingArchiveDatabaseOrReceipt",
                     "SqlRecoveryIdentity_NativeSqlPermissionsRejectMutationAndDdlWithoutChangingInputs",
                     "SqlRecovery_TamperedCommittedPayloadFailsWithoutEvidencePublication",
                     "SqlRecovery_TamperedPreparedReceiptFailsWithoutDatabaseMutationOrEvidencePublication"
                 })
        {
            Assert.Matches(
                $@"\[SqlServerConfiguredFact\]\s+public async Task {Regex.Escape(recoveryTest)}\s*\(",
                sqlRestoreTests);
        }

        Assert.DoesNotContain("[Fact(Skip", sqlRestoreTests, StringComparison.Ordinal);
        Assert.DoesNotContain("Skip =", sqlRestoreTests, StringComparison.Ordinal);
        Assert.Contains("Skip = SqlServerTestEnvironment.GetSkipReason();", sqlTestAttributes, StringComparison.Ordinal);
        Assert.Contains("if (!string.IsNullOrWhiteSpace(masterConnection)) return null;", sqlTestAttributes, StringComparison.Ordinal);
        Assert.Contains("return IsEnabled(requireSqlTests) ? null : MissingConnectionReason;", sqlTestAttributes, StringComparison.Ordinal);
        Assert.Contains("SQL integration tests are required, but CODING_AGENT_SQL_TEST_MASTER_CONNECTION is not configured.", sqlFixture, StringComparison.Ordinal);

        Assert.Equal(
            2,
            Regex.Matches(
                publication,
                "\"signatureVerifiedByPublicationScript\": False",
                RegexOptions.CultureInvariant).Count);
        Assert.DoesNotContain("\"signatureVerifiedByPublicationScript\": True", publication, StringComparison.Ordinal);
        Assert.Contains("\"localChecks\": {", publication, StringComparison.Ordinal);
        Assert.Contains("artifactRevalidatedAfterDownload", publication, StringComparison.Ordinal);
        Assert.Contains("bundleSubjectSetMatchesManifest", publication, StringComparison.Ordinal);
        Assert.Contains("bundlePredicateMatchesPublicationPredicate", publication, StringComparison.Ordinal);
        Assert.Contains("Cryptographic trust must also be verified with GitHub CLI.", publication, StringComparison.Ordinal);
        Assert.DoesNotContain("ACTIONS_ID_TOKEN_REQUEST_URL", publication, StringComparison.Ordinal);
        Assert.DoesNotContain("/actions/artifacts/", publication, StringComparison.Ordinal);
        Assert.DoesNotContain("--request DELETE", publication, StringComparison.Ordinal);

        Assert.Contains("def bundle(", publicationTests, StringComparison.Ordinal);
        Assert.Contains("test_finalize_rejects_bundle_subject_drift", publicationTests, StringComparison.Ordinal);
        Assert.Contains("test_finalize_rejects_bundle_predicate_drift", publicationTests, StringComparison.Ordinal);
        Assert.Contains("test_verify_rejects_payload_tampering", publicationTests, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionCi_HighPermissionAttestationJobsHardenBashStartupAtJobBoundary()
    {
        var workflow = ReadWorkflow("production-ci.yml");
        AssertHardenedBashStartupBoundary(ReadJob(workflow, "attest-event-archive-restore"));
        AssertHardenedBashStartupBoundary(ReadJob(workflow, "attest-llm-token-reservation-recovery"));
        AssertHardenedBashStartupBoundary(ReadJob(ReadWorkflow("release-image.yml"), "sign"));

        var validator = ReadRepositoryFile("tools", "ci", "validate_github_attestation_cli_contract.py");
        var mutationTests = ReadRepositoryFile(
            "tools", "ci", "tests", "test_github_attestation_cli_contract.py");
        Assert.Contains("HARDENED_VERIFIER_JOBS", validator, StringComparison.Ordinal);
        Assert.Contains("HARDENED_BASH_JOB_BOUNDARY", validator, StringComparison.Ordinal);
        Assert.Contains(
            "test_rejects_hardened_verifier_job_startup_boundary_mutations",
            mutationTests,
            StringComparison.Ordinal);
        Assert.Contains(
            "test_rejects_step_shell_override_in_hardened_verifier_jobs",
            mutationTests,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionCi_PublishesRestoreOnlyAfterIsolatedAttestation()
    {
        var workflow = ReadWorkflow("production-ci.yml");
        var build = ReadJob(workflow, "test-build-scan");
        var attest = ReadJob(workflow, "attest-event-archive-restore");
        var cleanup = ReadJob(workflow, "cleanup-event-archive-restore-staging");
        var genericEvidence = ReadStep(build, "Upload security and build evidence");
        var staging = ReadStep(build, "Stage validated Event archive restore artifact");
        var download = ReadStep(attest, "Download validated restore staging artifact by ID");
        var prepare = ReadStep(attest, "Revalidate downloaded restore artifact and prepare signed predicate");
        var generate = ReadStep(attest, "Generate GitHub artifact attestation");
        var finalize = ReadStep(attest, "Finalize and structurally verify attested restore publication");
        var cryptographicVerify = ReadStep(attest, "Cryptographically verify exact GitHub attestation identity");
        var finalUpload = ReadStep(attest, "Upload attested Event archive restore publication");
        var deleteStaging = ReadStep(cleanup, "Verify metadata and delete Event archive restore staging artifact");

        Assert.Contains("if: always()", genericEvidence, StringComparison.Ordinal);
        Assert.DoesNotContain("artifacts/event-archive-restore/", genericEvidence, StringComparison.Ordinal);
        Assert.DoesNotContain("id-token: write", build, StringComparison.Ordinal);
        Assert.DoesNotContain("attestations: write", build, StringComparison.Ordinal);
        Assert.Contains("permissions:\n      contents: read", build, StringComparison.Ordinal);

        Assert.Contains("success() &&", staging, StringComparison.Ordinal);
        Assert.Contains("github.event_name == 'push'", staging, StringComparison.Ordinal);
        Assert.Contains("github.event.repository.default_branch", staging, StringComparison.Ordinal);
        Assert.Contains("actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a", staging, StringComparison.Ordinal);
        Assert.Contains("event-archive-restore-staging-${{ github.sha }}-${{ github.run_id }}-${{ github.run_attempt }}", staging, StringComparison.Ordinal);
        Assert.Contains("if-no-files-found: error", staging, StringComparison.Ordinal);
        Assert.Contains("include-hidden-files: false", staging, StringComparison.Ordinal);
        Assert.Contains("retention-days: 1", staging, StringComparison.Ordinal);
        Assert.Contains("event_archive_restore_staging_artifact_id", build, StringComparison.Ordinal);
        Assert.Contains("event_archive_restore_staging_artifact_digest", build, StringComparison.Ordinal);

        Assert.Contains("needs: test-build-scan", attest, StringComparison.Ordinal);
        Assert.Contains("needs.test-build-scan.result == 'success'", attest, StringComparison.Ordinal);
        Assert.Contains("github.event_name == 'push'", attest, StringComparison.Ordinal);
        Assert.Contains("github.event.repository.default_branch", attest, StringComparison.Ordinal);
        Assert.Contains("name: production-artifact", attest, StringComparison.Ordinal);
        Assert.Contains("contents: read", attest, StringComparison.Ordinal);
        Assert.Contains("id-token: write", attest, StringComparison.Ordinal);
        Assert.Contains("attestations: write", attest, StringComparison.Ordinal);
        Assert.DoesNotContain("artifact-metadata: write", attest, StringComparison.Ordinal);

        Assert.Contains("actions/download-artifact@3e5f45b2cfb9172054b4087a40e8e0b5a5461e7c", download, StringComparison.Ordinal);
        Assert.Contains("artifact-ids: ${{ needs.test-build-scan.outputs.event_archive_restore_staging_artifact_id }}", download, StringComparison.Ordinal);
        Assert.Contains("digest-mismatch: error", download, StringComparison.Ordinal);
        Assert.Contains("event_archive_restore_publication.py prepare", prepare, StringComparison.Ordinal);
        Assert.Contains("--source-artifact-digest", prepare, StringComparison.Ordinal);
        Assert.Contains("--environment production-artifact", prepare, StringComparison.Ordinal);

        Assert.Contains("actions/attest@1e69f48acb82d1966a394da916b4c1698aa569d6", generate, StringComparison.Ordinal);
        Assert.Contains("subject-checksums: artifacts/event-archive-restore-publication/subjects.sha256", generate, StringComparison.Ordinal);
        Assert.Contains("predicate-path: artifacts/event-archive-restore-publication/publication-predicate.json", generate, StringComparison.Ordinal);
        Assert.Contains("event_archive_restore_publication.py finalize", finalize, StringComparison.Ordinal);
        Assert.Contains("event_archive_restore_publication.py verify", finalize, StringComparison.Ordinal);
        Assert.Contains("/usr/local/bin/gh attestation verify", cryptographicVerify, StringComparison.Ordinal);
        Assert.Contains("--signer-workflow", cryptographicVerify, StringComparison.Ordinal);
        Assert.Contains("--signer-digest", cryptographicVerify, StringComparison.Ordinal);
        Assert.Contains("--predicate-type", cryptographicVerify, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_PREDICATE_TYPE", cryptographicVerify, StringComparison.Ordinal);
        Assert.Contains("--source-digest", cryptographicVerify, StringComparison.Ordinal);
        Assert.Contains("--source-ref", cryptographicVerify, StringComparison.Ordinal);
        Assert.Contains("--deny-self-hosted-runners", cryptographicVerify, StringComparison.Ordinal);

        Assert.DoesNotContain("if: always()", finalUpload, StringComparison.Ordinal);
        Assert.Contains("actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a", finalUpload, StringComparison.Ordinal);
        Assert.Contains("event-archive-restore-attested-${{ github.sha }}-${{ github.run_id }}-${{ github.run_attempt }}", finalUpload, StringComparison.Ordinal);
        Assert.Contains("if-no-files-found: error", finalUpload, StringComparison.Ordinal);
        Assert.Contains("include-hidden-files: false", finalUpload, StringComparison.Ordinal);

        Assert.Contains("always() &&", cleanup, StringComparison.Ordinal);
        Assert.Contains("needs.test-build-scan.outputs.event_archive_restore_staging_artifact_id != ''", cleanup, StringComparison.Ordinal);
        Assert.Contains("actions: write", cleanup, StringComparison.Ordinal);
        Assert.DoesNotContain("contents: read", cleanup, StringComparison.Ordinal);
        Assert.DoesNotContain("actions/checkout", cleanup, StringComparison.Ordinal);
        Assert.Contains("needs.test-build-scan.outputs.event_archive_restore_staging_artifact_digest != ''", cleanup, StringComparison.Ordinal);
        Assert.Contains("STAGING_ARTIFACT_ID: ${{ needs.test-build-scan.outputs.event_archive_restore_staging_artifact_id }}", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("STAGING_ARTIFACT_DIGEST: ${{ needs.test-build-scan.outputs.event_archive_restore_staging_artifact_digest }}", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_ARTIFACT_PREFIX: event-archive-restore-staging", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("/usr/bin/python3 -I -S - <<'PY'", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("ProxyHandler({})", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("NoRedirectHandler()", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("method=\"GET\"", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("metadata.get(\"name\") != expected_name", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("metadata.get(\"digest\") != expected_digest", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("workflow_run[\"id\"] != int(run_id)", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("workflow_run.get(\"head_sha\") != source_sha", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("workflow_run[\"repository_id\"] != int(repository_id)", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("method=\"DELETE\"", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("response.status != 204 or response.read(1)", deleteStaging, StringComparison.Ordinal);
        Assert.DoesNotContain("--request DELETE", deleteStaging, StringComparison.Ordinal);
        Assert.DoesNotContain("${{", deleteStaging[(deleteStaging.IndexOf("run: |", StringComparison.Ordinal))..], StringComparison.Ordinal);

        AssertAppearsBefore(build, "Upload security and build evidence", "Stage validated Event archive restore artifact");
        AssertAppearsBefore(attest, "Download validated restore staging artifact by ID", "Revalidate downloaded restore artifact and prepare signed predicate");
        AssertAppearsBefore(attest, "Revalidate downloaded restore artifact and prepare signed predicate", "Generate GitHub artifact attestation");
        AssertAppearsBefore(attest, "Generate GitHub artifact attestation", "Finalize and structurally verify attested restore publication");
        AssertAppearsBefore(attest, "Finalize and structurally verify attested restore publication", "Cryptographically verify exact GitHub attestation identity");
        AssertAppearsBefore(attest, "Cryptographically verify exact GitHub attestation identity", "Upload attested Event archive restore publication");
    }

    [Fact]
    public void ProductionCi_PublishesLlmTokenReservationRecoveryOnlyThroughProtectedAttestedCustody()
    {
        var workflow = ReadWorkflow("production-ci.yml");
        var build = ReadJob(workflow, "test-build-scan");
        var eventArchivePublish = ReadStep(build, "Publish isolated Event archive restore tool");
        var publish = ReadStep(build, "Publish isolated LLM token reservation recovery tool");
        var genericEvidence = ReadStep(build, "Upload security and build evidence");
        var staging = ReadStep(build, "Stage validated LLM token reservation recovery artifact");
        var eventArchiveAttest = ReadJob(workflow, "attest-event-archive-restore");
        var attest = ReadJob(workflow, "attest-llm-token-reservation-recovery");
        var checkout = ReadStep(attest, "Check out trusted LLM recovery publication policy");
        var download = ReadStep(attest, "Download validated LLM recovery staging artifact by ID");
        var prepare = ReadStep(attest, "Revalidate downloaded LLM recovery artifact and prepare signed predicate");
        var generate = ReadStep(attest, "Generate LLM token reservation recovery artifact attestation");
        var finalize = ReadStep(attest, "Finalize and structurally verify attested LLM recovery publication");
        var cryptographicVerify = ReadStep(attest, "Cryptographically verify exact LLM recovery GitHub attestation identity");
        var finalUpload = ReadStep(attest, "Upload attested LLM token reservation recovery publication");
        var cleanup = ReadJob(workflow, "cleanup-llm-token-reservation-recovery-staging");
        var deleteStaging = ReadStep(cleanup, "Verify metadata and delete LLM recovery staging artifact");

        Assert.Contains(
            "--no-build \\\n            --no-restore \\\n            --nologo",
            eventArchivePublish,
            StringComparison.Ordinal);
        Assert.Contains(
            "dotnet publish tools/CodingAgent.LlmTokenReservationRecovery/CodingAgent.LlmTokenReservationRecovery.csproj",
            publish,
            StringComparison.Ordinal);
        Assert.Contains("--configuration Release", publish, StringComparison.Ordinal);
        Assert.Contains(
            "--no-build \\\n            --no-restore \\\n            --nologo",
            publish,
            StringComparison.Ordinal);
        Assert.Contains("--output artifacts/llm-token-reservation-recovery", publish, StringComparison.Ordinal);
        Assert.Contains("/p:UseAppHost=false", publish, StringComparison.Ordinal);
        Assert.Contains("/p:PublishReadyToRun=false", publish, StringComparison.Ordinal);
        Assert.Contains(
            "dotnet artifacts/llm-token-reservation-recovery/CodingAgent.LlmTokenReservationRecovery.dll --help \\\n            > artifacts/llm-token-reservation-recovery/published-help.txt",
            publish,
            StringComparison.Ordinal);
        Assert.Contains(
            "python3 tools/ci/validate_llm_token_reservation_recovery_artifact.py \\\n            artifacts/llm-token-reservation-recovery \\\n            --report artifacts/llm-token-reservation-recovery/validation-report.json",
            publish,
            StringComparison.Ordinal);
        Assert.Contains("set -euo pipefail", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error:", publish, StringComparison.Ordinal);
        AssertAppearsBefore(build, "Build release with warnings as errors", "Publish isolated LLM token reservation recovery tool");
        AssertAppearsBefore(
            publish,
            "CodingAgent.LlmTokenReservationRecovery.dll --help",
            "validate_llm_token_reservation_recovery_artifact.py");

        Assert.Contains("if: always()", genericEvidence, StringComparison.Ordinal);
        Assert.DoesNotContain("artifacts/llm-token-reservation-recovery/", genericEvidence, StringComparison.Ordinal);
        Assert.DoesNotContain("CodingAgent.LlmTokenReservationRecovery.dll", genericEvidence, StringComparison.Ordinal);
        Assert.DoesNotContain("id-token: write", build, StringComparison.Ordinal);
        Assert.DoesNotContain("attestations: write", build, StringComparison.Ordinal);
        Assert.Contains("permissions:\n      contents: read", build, StringComparison.Ordinal);
        Assert.Contains(
            "llm_token_reservation_recovery_staging_artifact_id: ${{ steps.llm_token_reservation_recovery_staging.outputs.artifact-id }}",
            build,
            StringComparison.Ordinal);
        Assert.Contains(
            "llm_token_reservation_recovery_staging_artifact_digest: ${{ steps.llm_token_reservation_recovery_staging.outputs.artifact-digest }}",
            build,
            StringComparison.Ordinal);

        Assert.Contains("id: llm_token_reservation_recovery_staging", staging, StringComparison.Ordinal);
        Assert.Contains("success() &&", staging, StringComparison.Ordinal);
        Assert.Contains("github.event_name == 'push'", staging, StringComparison.Ordinal);
        Assert.Contains(
            "github.ref == format('refs/heads/{0}', github.event.repository.default_branch)",
            staging,
            StringComparison.Ordinal);
        Assert.Contains(
            "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a",
            staging,
            StringComparison.Ordinal);
        Assert.Contains(
            "llm-token-reservation-recovery-staging-${{ github.sha }}-${{ github.run_id }}-${{ github.run_attempt }}",
            staging,
            StringComparison.Ordinal);
        Assert.Contains("path: artifacts/llm-token-reservation-recovery/", staging, StringComparison.Ordinal);
        Assert.Contains("if-no-files-found: error", staging, StringComparison.Ordinal);
        Assert.Contains("include-hidden-files: false", staging, StringComparison.Ordinal);
        Assert.Contains("retention-days: 1", staging, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error:", staging, StringComparison.Ordinal);
        AssertAppearsBefore(build, "Upload security and build evidence", "Stage validated LLM token reservation recovery artifact");
        AssertAppearsBefore(build, "Upload verified Kubernetes manifest evidence", "Stage validated LLM token reservation recovery artifact");

        Assert.Contains("needs: test-build-scan", attest, StringComparison.Ordinal);
        Assert.Contains("needs.test-build-scan.result == 'success'", attest, StringComparison.Ordinal);
        Assert.Contains("github.event_name == 'push'", attest, StringComparison.Ordinal);
        Assert.Contains("github.event.repository.default_branch", attest, StringComparison.Ordinal);
        Assert.Contains("runs-on: ubuntu-24.04", attest, StringComparison.Ordinal);
        Assert.Contains("timeout-minutes: 15", attest, StringComparison.Ordinal);
        Assert.Contains("environment:\n      name: production-artifact", attest, StringComparison.Ordinal);
        Assert.Matches(
            @"(?m)^    permissions:\n      contents: read(?: # .+)?\n      id-token: write(?: # .+)?\n      attestations: write(?: # .+)?$",
            attest);
        Assert.DoesNotContain("actions: write", attest, StringComparison.Ordinal);
        Assert.DoesNotContain("artifact-metadata: write", attest, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error:", attest, StringComparison.Ordinal);
        Assert.DoesNotContain("    strategy:", attest, StringComparison.Ordinal);
        Assert.DoesNotContain("    container:", attest, StringComparison.Ordinal);
        Assert.DoesNotContain("    services:", attest, StringComparison.Ordinal);

        Assert.Contains("actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1", checkout, StringComparison.Ordinal);
        Assert.Contains("ref: ${{ github.sha }}", checkout, StringComparison.Ordinal);
        Assert.Contains("fetch-depth: 1", checkout, StringComparison.Ordinal);
        Assert.Contains("persist-credentials: false", checkout, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error:", checkout, StringComparison.Ordinal);

        Assert.Contains(
            "actions/download-artifact@3e5f45b2cfb9172054b4087a40e8e0b5a5461e7c",
            download,
            StringComparison.Ordinal);
        Assert.Contains(
            "artifact-ids: ${{ needs.test-build-scan.outputs.llm_token_reservation_recovery_staging_artifact_id }}",
            download,
            StringComparison.Ordinal);
        Assert.Contains(
            "path: artifacts/llm-token-reservation-recovery-publication/llm-token-reservation-recovery",
            download,
            StringComparison.Ordinal);
        Assert.Contains("digest-mismatch: error", download, StringComparison.Ordinal);
        Assert.DoesNotContain("name:", download[download.IndexOf("with:", StringComparison.Ordinal)..], StringComparison.Ordinal);
        Assert.DoesNotContain("pattern:", download, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error:", download, StringComparison.Ordinal);

        foreach (var binding in new[]
                 {
                     "--server-url \"${GITHUB_SERVER_URL}\"",
                     "--repository \"${GITHUB_REPOSITORY}\"",
                     "--commit-sha \"${GITHUB_SHA}\"",
                     "--ref \"${GITHUB_REF}\"",
                     "--event-name \"${GITHUB_EVENT_NAME}\"",
                     "--default-branch \"${DEFAULT_BRANCH}\"",
                     "--run-id \"${GITHUB_RUN_ID}\"",
                     "--run-attempt \"${GITHUB_RUN_ATTEMPT}\"",
                     "--workflow-ref \"${GITHUB_WORKFLOW_REF}\"",
                     "--workflow-sha \"${GITHUB_WORKFLOW_SHA}\"",
                     "--environment production-artifact",
                     "--source-artifact-id \"${SOURCE_ARTIFACT_ID}\"",
                     "--source-artifact-digest \"${SOURCE_ARTIFACT_DIGEST}\""
                 })
        {
            Assert.Contains(binding, prepare, StringComparison.Ordinal);
        }

        Assert.Contains("llm_token_reservation_recovery_publication.py prepare", prepare, StringComparison.Ordinal);
        Assert.Contains(
            "SOURCE_ARTIFACT_ID: ${{ needs.test-build-scan.outputs.llm_token_reservation_recovery_staging_artifact_id }}",
            prepare,
            StringComparison.Ordinal);
        Assert.Contains(
            "SOURCE_ARTIFACT_DIGEST: ${{ needs.test-build-scan.outputs.llm_token_reservation_recovery_staging_artifact_digest }}",
            prepare,
            StringComparison.Ordinal);
        Assert.Contains("set -euo pipefail", prepare, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error:", prepare, StringComparison.Ordinal);

        Assert.Contains(
            "actions/attest-build-provenance@a2bbfa25375fe432b6a289bc6b6cd05ecd0c4c32",
            generate,
            StringComparison.Ordinal);
        Assert.DoesNotContain("actions/attest@", generate, StringComparison.Ordinal);
        Assert.Contains(
            "subject-checksums: artifacts/llm-token-reservation-recovery-publication/subjects.sha256",
            generate,
            StringComparison.Ordinal);
        Assert.Contains(
            "predicate-type: ${{ github.server_url }}/${{ github.repository }}/attestations/llm-token-reservation-recovery-publication/v1",
            generate,
            StringComparison.Ordinal);
        Assert.Contains(
            "predicate-path: artifacts/llm-token-reservation-recovery-publication/publication-predicate.json",
            generate,
            StringComparison.Ordinal);
        Assert.Contains("show-summary: true", generate, StringComparison.Ordinal);
        Assert.DoesNotContain("if:", generate, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error:", generate, StringComparison.Ordinal);

        Assert.Contains("llm_token_reservation_recovery_publication.py finalize", finalize, StringComparison.Ordinal);
        Assert.Contains("llm_token_reservation_recovery_publication.py verify", finalize, StringComparison.Ordinal);
        foreach (var expectedBinding in new[]
                 {
                     "--expected-repository \"${GITHUB_REPOSITORY}\"",
                     "--expected-commit-sha \"${GITHUB_SHA}\"",
                     "--expected-workflow-sha \"${GITHUB_WORKFLOW_SHA}\"",
                     "--expected-source-artifact-id \"${SOURCE_ARTIFACT_ID}\"",
                     "--expected-source-artifact-digest \"${SOURCE_ARTIFACT_DIGEST}\""
                 })
        {
            Assert.Contains(expectedBinding, finalize, StringComparison.Ordinal);
        }
        Assert.Contains("set -euo pipefail", finalize, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error:", finalize, StringComparison.Ordinal);

        Assert.Contains("version=\"2.97.0\"", attest, StringComparison.Ordinal);
        Assert.Contains("archive_expected=\"a2c9b8497e1f85b1ad0dfcb78b5a622e098801b8e461e459e88e1ee12f018112\"", attest, StringComparison.Ordinal);
        Assert.Contains("binary_expected=\"141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409\"", attest, StringComparison.Ordinal);
        Assert.Contains(
            "/usr/local/bin/gh attestation verify llm-token-reservation-recovery/CodingAgent.LlmTokenReservationRecovery.dll",
            cryptographicVerify,
            StringComparison.Ordinal);
        foreach (var verifierArgument in new[]
                 {
                     "--repo \"${GITHUB_REPOSITORY}\"",
                     "--bundle attestation-bundle.json",
                     "--signer-workflow \"${EXPECTED_SIGNER_WORKFLOW}\"",
                     "--signer-digest \"${EXPECTED_SIGNER_DIGEST}\"",
                     "--predicate-type \"${EXPECTED_PREDICATE_TYPE}\"",
                     "--source-digest \"${GITHUB_SHA}\"",
                     "--source-ref \"${GITHUB_REF}\"",
                     "--deny-self-hosted-runners"
                 })
        {
            Assert.Contains(verifierArgument, cryptographicVerify, StringComparison.Ordinal);
        }
        Assert.Contains(
            "EXPECTED_SIGNER_WORKFLOW: ${{ github.repository }}/.github/workflows/production-ci.yml",
            cryptographicVerify,
            StringComparison.Ordinal);
        Assert.Contains("EXPECTED_SIGNER_DIGEST: ${{ github.workflow_sha }}", cryptographicVerify, StringComparison.Ordinal);
        Assert.Contains(
            "EXPECTED_PREDICATE_TYPE: ${{ github.server_url }}/${{ github.repository }}/attestations/llm-token-reservation-recovery-publication/v1",
            cryptographicVerify,
            StringComparison.Ordinal);
        Assert.Contains("set -euo pipefail", cryptographicVerify, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error:", cryptographicVerify, StringComparison.Ordinal);

        Assert.Contains(
            "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a",
            finalUpload,
            StringComparison.Ordinal);
        Assert.Contains(
            "llm-token-reservation-recovery-attested-${{ github.sha }}-${{ github.run_id }}-${{ github.run_attempt }}",
            finalUpload,
            StringComparison.Ordinal);
        Assert.Contains("path: artifacts/llm-token-reservation-recovery-publication/", finalUpload, StringComparison.Ordinal);
        Assert.Contains("if-no-files-found: error", finalUpload, StringComparison.Ordinal);
        Assert.Contains("include-hidden-files: false", finalUpload, StringComparison.Ordinal);
        Assert.Contains("retention-days: 14", finalUpload, StringComparison.Ordinal);
        Assert.DoesNotContain("if: always()", finalUpload, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error:", finalUpload, StringComparison.Ordinal);

        Assert.Contains("always() &&", cleanup, StringComparison.Ordinal);
        Assert.Contains("- test-build-scan", cleanup, StringComparison.Ordinal);
        Assert.Contains("- attest-llm-token-reservation-recovery", cleanup, StringComparison.Ordinal);
        Assert.Contains("github.event_name == 'push'", cleanup, StringComparison.Ordinal);
        Assert.Contains(
            "needs.test-build-scan.outputs.llm_token_reservation_recovery_staging_artifact_id != ''",
            cleanup,
            StringComparison.Ordinal);
        Assert.Contains("runs-on: ubuntu-24.04", cleanup, StringComparison.Ordinal);
        Assert.Contains("timeout-minutes: 5", cleanup, StringComparison.Ordinal);
        Assert.Contains("permissions:\n      actions: write", cleanup, StringComparison.Ordinal);
        Assert.DoesNotContain("contents: read", cleanup, StringComparison.Ordinal);
        Assert.DoesNotContain("id-token: write", cleanup, StringComparison.Ordinal);
        Assert.DoesNotContain("attestations: write", cleanup, StringComparison.Ordinal);
        Assert.DoesNotContain("actions/checkout", cleanup, StringComparison.Ordinal);
        Assert.Contains(
            "STAGING_ARTIFACT_ID: ${{ needs.test-build-scan.outputs.llm_token_reservation_recovery_staging_artifact_id }}",
            deleteStaging,
            StringComparison.Ordinal);
        Assert.Contains(
            "STAGING_ARTIFACT_DIGEST: ${{ needs.test-build-scan.outputs.llm_token_reservation_recovery_staging_artifact_digest }}",
            deleteStaging,
            StringComparison.Ordinal);
        Assert.Contains("EXPECTED_ARTIFACT_PREFIX: llm-token-reservation-recovery-staging", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("re.fullmatch(r\"[1-9][0-9]{0,19}\", artifact_id)", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("re.fullmatch(r\"[0-9a-f]{64}\", artifact_digest)", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("method=\"GET\"", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("metadata[\"id\"] != int(artifact_id)", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("workflow_run[\"head_repository_id\"] != int(repository_id)", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("method=\"DELETE\"", deleteStaging, StringComparison.Ordinal);
        Assert.Contains("response.status != 204 or response.read(1)", deleteStaging, StringComparison.Ordinal);
        Assert.DoesNotContain("--request DELETE", deleteStaging, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error:", deleteStaging, StringComparison.Ordinal);

        Assert.Equal(2, Regex.Matches(workflow, @"(?m)^      id-token: write(?: # .+)?$", RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(workflow, @"(?m)^      attestations: write(?: # .+)?$", RegexOptions.CultureInvariant).Count);
        var workflowWithoutProtectedAttestationJobs = workflow
            .Replace(eventArchiveAttest, string.Empty, StringComparison.Ordinal)
            .Replace(attest, string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("id-token: write", workflowWithoutProtectedAttestationJobs, StringComparison.Ordinal);
        Assert.DoesNotContain("attestations: write", workflowWithoutProtectedAttestationJobs, StringComparison.Ordinal);

        AssertAppearsBefore(attest, "Check out trusted LLM recovery publication policy", "Download validated LLM recovery staging artifact by ID");
        AssertAppearsBefore(attest, "Download validated LLM recovery staging artifact by ID", "Revalidate downloaded LLM recovery artifact and prepare signed predicate");
        AssertAppearsBefore(attest, "Revalidate downloaded LLM recovery artifact and prepare signed predicate", "Generate LLM token reservation recovery artifact attestation");
        AssertAppearsBefore(attest, "Generate LLM token reservation recovery artifact attestation", "Finalize and structurally verify attested LLM recovery publication");
        AssertAppearsBefore(attest, "Finalize and structurally verify attested LLM recovery publication", "Cryptographically verify exact LLM recovery GitHub attestation identity");
        AssertAppearsBefore(attest, "Cryptographically verify exact LLM recovery GitHub attestation identity", "Upload attested LLM token reservation recovery publication");
        AssertStepImmediatelyBefore(
            attest,
            "Install checksum-pinned GitHub CLI for attestation verification",
            "Cryptographically verify exact LLM recovery GitHub attestation identity");
    }

    [Fact]
    public void GitHubAttestationVerifiers_UseChecksumPinnedGitHubCliInVerifierJob()
    {
        var cases = new (string Workflow, string Job, string VerifierStep, int InvocationCount, string StepSha256, string JobSha256)[]
        {
            (
                "production-ci.yml",
                "attest-event-archive-restore",
                "Cryptographically verify exact GitHub attestation identity",
                1,
                "fc258c9082d501971ca04256ba5ba91d0d2b58358c08760229a40bd3fd9a9ceb",
                "348643ee969068c0039a499002f531385c178a79bde31045c8b392b8a4264d20"),
            (
                "production-ci.yml",
                "attest-llm-token-reservation-recovery",
                "Cryptographically verify exact LLM recovery GitHub attestation identity",
                1,
                "e542817c3347b91723300ea0b2d497308c59f5c1c321aaf01d75e57fa46dc5c1",
                "9fafb8de55f8441f7117cbf4cb45c8658ebf58ec7b98d14d7e618774b0f8e085"),
            (
                "publish-evaluation-fixture-registry.yml",
                "publish",
                "Cryptographically verify exact GitHub attestation identity",
                1,
                "5f5a9ac6de4a6fbe63ef973460c9ccd5d44bad74ae61651681e166da6e27ba31",
                "5c37bf5439d2ac8b315f9a5c1312567a50a02f9075c4d6a191c4873f3e90e54f"),
            (
                "release-image.yml",
                "sign",
                "Verify current and registry-published GitHub attestations",
                2,
                "1bcc157a94fc421d5ad870f6073d1bf3c0f05c3165356fed47eaae2b38605c52",
                "4d28d09dde955412096c07154166c8999fb3e00178f5d9b51ad6e179e49dcda8"),
            (
                "release-csi-probe-image.yml",
                "attest_inventory",
                "Verify current and registry-published CSI probe attestations",
                2,
                "47b8cf88b0450c500bb48a6e2c43ebe0c592c20acf7b610134082cd37b3f8eb6",
                "70c30033dcca93115082a79aec86f5cd1f2387c29f618b24f6c6bdc3b557f32d"),
            (
                "release-azure-key-vault-verifier-image.yml",
                "attest_sign",
                "Verify current and registry-published protected verifier attestations",
                2,
                "2317c45bbf818edf6c6cecee46e946ea3aa88b3f4ca37932debd0e97084a119a",
                "53f37f9081f5c404e4230d0821a2086ab2459bd2da23ee0e9e730a0c46b457a9"),
            (
                "verify-azure-key-vault-release.yml",
                "verify",
                "Verify registry-published verifier provenance and SBOM attestations",
                1,
                "a5650e2645ec90b21661b63e44d690914a74ac3226265efebfc1c2003ede7a3d",
                "9205cf8ae9b2f25bbf678306d0e31392ae9071a246d2182f6f6ce7962a0e4e53")
        };

        foreach (var (workflowName, jobName, verifierStepName, invocationCount, stepSha256, jobSha256) in cases)
        {
            var workflow = ReadWorkflow(workflowName);
            var job = ReadJob(workflow, jobName);
            var installer = ReadStep(job, "Install checksum-pinned GitHub CLI for attestation verification");
            var verifier = ReadStep(job, verifierStepName);

            Assert.Contains("version=\"2.97.0\"", installer, StringComparison.Ordinal);
            Assert.Contains("archive=\"gh_${version}_linux_amd64.tar.gz\"", installer, StringComparison.Ordinal);
            Assert.Contains("archive_expected=\"a2c9b8497e1f85b1ad0dfcb78b5a622e098801b8e461e459e88e1ee12f018112\"", installer, StringComparison.Ordinal);
            Assert.Contains("binary_expected=\"141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409\"", installer, StringComparison.Ordinal);
            Assert.Contains("https://github.com/cli/cli/releases/download/v${version}/${archive}", installer, StringComparison.Ordinal);
            Assert.Contains("--proto '=https'", installer, StringComparison.Ordinal);
            Assert.Contains("--proto-redir '=https'", installer, StringComparison.Ordinal);
            Assert.Contains("--tlsv1.2", installer, StringComparison.Ordinal);
            Assert.Contains("echo \"${archive_expected}  ${archive}\" | sha256sum --check --strict", installer, StringComparison.Ordinal);
            Assert.Contains("echo \"${binary_expected}  gh_${version}_linux_amd64/bin/gh\" | sha256sum --check --strict", installer, StringComparison.Ordinal);
            Assert.Contains("sudo install --mode 0755 \"gh_${version}_linux_amd64/bin/gh\" /usr/local/bin/gh", installer, StringComparison.Ordinal);
            Assert.Contains("echo \"${binary_expected}  /usr/local/bin/gh\" | sha256sum --check --strict", installer, StringComparison.Ordinal);
            Assert.Contains("test \"$(stat --format='%u:%g:%a:%F' /usr/local/bin/gh)\" = \"0:0:755:regular file\"", installer, StringComparison.Ordinal);
            Assert.Contains("/usr/local/bin/gh version | grep --fixed-strings \"gh version ${version} \"", installer, StringComparison.Ordinal);
            Assert.Contains("printf '%s\\n' '/usr/local/bin' >> \"${GITHUB_PATH}\"", installer, StringComparison.Ordinal);
            Assert.Equal(3, Regex.Matches(installer, Regex.Escape("sha256sum --check --strict"), RegexOptions.CultureInvariant).Count);
            Assert.DoesNotContain("        if:", installer, StringComparison.Ordinal);
            Assert.DoesNotContain("continue-on-error:", installer, StringComparison.Ordinal);

            var usesHardenedJobShell =
                (workflowName == "production-ci.yml" &&
                 jobName is "attest-event-archive-restore" or "attest-llm-token-reservation-recovery") ||
                (workflowName == "release-image.yml" && jobName == "sign");
            if (usesHardenedJobShell)
            {
                Assert.DoesNotContain("        shell:", installer, StringComparison.Ordinal);
                Assert.DoesNotContain("        shell:", verifier, StringComparison.Ordinal);
                Assert.Contains(
                    "        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}",
                    job,
                    StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("        shell: bash", installer, StringComparison.Ordinal);
                Assert.Contains("        shell: bash", verifier, StringComparison.Ordinal);
            }

            Assert.Contains("          set -euo pipefail\n", verifier, StringComparison.Ordinal);
            Assert.Contains("echo \"141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409  /usr/local/bin/gh\" | sha256sum --check --strict", verifier, StringComparison.Ordinal);
            Assert.Contains("test \"$(stat --format='%u:%g:%a:%F' /usr/local/bin/gh)\" = \"0:0:755:regular file\"", verifier, StringComparison.Ordinal);
            Assert.Contains("/usr/local/bin/gh version | grep --fixed-strings \"gh version 2.97.0 \"", verifier, StringComparison.Ordinal);
            Assert.DoesNotContain("        if:", verifier, StringComparison.Ordinal);
            Assert.DoesNotContain("continue-on-error:", verifier, StringComparison.Ordinal);
            Assert.Equal(
                invocationCount,
                Regex.Matches(verifier, @"(?m)^\s*/usr/local/bin/gh\s+attestation\s+verify\b", RegexOptions.CultureInvariant).Count);
            var observedStepSha256 = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(verifier)))
                .ToLowerInvariant();
            Assert.Equal(stepSha256, observedStepSha256);

            var stepsIndex = job.IndexOf("    steps:\n", StringComparison.Ordinal);
            Assert.True(stepsIndex >= 0, $"Verifier job must contain one steps mapping: {workflowName}/{jobName}");
            var jobEnvelope = job[..stepsIndex];
            Assert.Single(Regex.Matches(jobEnvelope, @"(?m)^    runs-on: ubuntu-24\.04$", RegexOptions.CultureInvariant));
            Assert.DoesNotContain("    continue-on-error:", jobEnvelope, StringComparison.Ordinal);
            Assert.DoesNotContain("    strategy:", jobEnvelope, StringComparison.Ordinal);
            Assert.DoesNotContain("    container:", jobEnvelope, StringComparison.Ordinal);
            Assert.DoesNotContain("    services:", jobEnvelope, StringComparison.Ordinal);

            var observedJobSha256 = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(job)))
                .ToLowerInvariant();
            Assert.Equal(jobSha256, observedJobSha256);
            AssertStepImmediatelyBefore(
                job,
                "Install checksum-pinned GitHub CLI for attestation verification",
                verifierStepName);
        }

        var validator = ReadRepositoryFile("tools", "ci", "validate_github_attestation_cli_contract.py");
        var validatorTests = ReadRepositoryFile("tools", "ci", "tests", "test_github_attestation_cli_contract.py");
        var workflowLint = ReadRepositoryFile("tools", "ci", "lint_github_actions.sh");
        Assert.Contains("GH_LINUX_AMD64_SHA256", validator, StringComparison.Ordinal);
        Assert.Contains("GH_LINUX_AMD64_BINARY_SHA256", validator, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_VERIFIERS", validator, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_VERIFIER_STEPS", validator, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_VERIFIER_JOBS", validator, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_JOB_IF", validator, StringComparison.Ordinal);
        Assert.Contains("hashlib.sha256", validator, StringComparison.Ordinal);
        Assert.Contains("split_steps", validator, StringComparison.Ordinal);
        Assert.Contains("validate_job_envelope", validator, StringComparison.Ordinal);
        Assert.Contains("CANONICAL_INSTALL_STEP", validator, StringComparison.Ordinal);
        Assert.Contains("VERIFIER_RUN_PREFIX", validator, StringComparison.Ordinal);
        Assert.Contains("STEP_CONTINUE_ON_ERROR", validator, StringComparison.Ordinal);
        Assert.Contains("FORBIDDEN_GH_OVERRIDE", validator, StringComparison.Ordinal);
        Assert.Contains("test_rejects_installer_after_verifier", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_command_wrapper_for_verifier", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_installer_step_if_condition", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_verifier_continue_on_error", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_reviewed_verifier_job_inventory_drift", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_installer_fragments_split_across_unnamed_step", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_missing_expected_verifier_function_call", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_masked_verifier_exit_status", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_split_steps_ignores_needs_sequence_items", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_requires_installer_immediately_before_verifier", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_named_step_between_installer_and_verifier", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_unnamed_step_between_installer_and_verifier", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_post_install_absolute_gh_replacement", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_installer_binary_sha256_drift", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_verifier_entry_binary_sha256_drift", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_verifier_job_self_hosted_runner", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_verifier_job_dynamic_if_drift", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_verifier_job_continue_on_error", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_verifier_job_needs_drift", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_verifier_job_subject_env_drift", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_verifier_job_permissions_drift", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_verifier_job_environment_drift", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_verifier_job_sha256_drift", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_verifier_job_forbidden_strategy", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_job_manifests_match_verifier_inventory", validatorTests, StringComparison.Ordinal);
        Assert.Contains("validate_github_attestation_cli_contract.py", workflowLint, StringComparison.Ordinal);
        Assert.Contains("for python_candidate in python3 python; do", workflowLint, StringComparison.Ordinal);
        Assert.Contains("sys.version_info.major == 3", workflowLint, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleaseImages_PushOnlyByDigestThenGateSignAndPromoteExactSubjects()
    {
        var workflow = ReadWorkflow("release-image.yml");
        var qualityGate = ReadJob(workflow, "quality-gate");
        var publish = ReadJob(workflow, "publish");
        var pushedDigestGate = ReadJob(workflow, "pushed-sandbox-production-gate");
        var sign = ReadJob(workflow, "sign");
        var promote = ReadJob(workflow, "promote");
        var dockerfile = ReadRepositoryFile("Dockerfile");
        var sandboxDockerfile = ReadRepositoryFile("Dockerfile.sandbox");
        var csiProbeDockerfile = ReadRepositoryFile("Dockerfile.csi-probe");
        var azureVerifierDockerfile = ReadRepositoryFile("Dockerfile.azure-key-vault-release-verifier");
        var releaseArtifactCustody = ReadRepositoryFile("tools/ci/release_artifact_custody.py");
        var custodyFinalizeStart = releaseArtifactCustody.IndexOf("def finalize(args: argparse.Namespace) -> None:", StringComparison.Ordinal);
        var custodyVerifyStart = releaseArtifactCustody.IndexOf("def verify(args: argparse.Namespace) -> None:", StringComparison.Ordinal);
        var custodyParseStart = releaseArtifactCustody.IndexOf("def parse_args(", StringComparison.Ordinal);
        Assert.True(custodyFinalizeStart >= 0 && custodyFinalizeStart < custodyVerifyStart);
        Assert.True(custodyVerifyStart < custodyParseStart);
        var custodyFinalize = releaseArtifactCustody[custodyFinalizeStart..custodyVerifyStart];
        var custodyVerify = releaseArtifactCustody[custodyVerifyStart..custodyParseStart];
        var sandboxBaseImage = ReadDockerSdkImage(sandboxDockerfile);
        const string hygieneCommand = "python3 tools/ci/validate_repository_text_hygiene.py .";

        Assert.Contains("permissions:\n  contents: read", workflow, StringComparison.Ordinal);
        Assert.Contains(hygieneCommand, qualityGate, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(qualityGate, Regex.Escape(hygieneCommand), RegexOptions.CultureInvariant));
        AssertAppearsBefore(qualityGate, "- name: Check out source", hygieneCommand);
        AssertAppearsBefore(qualityGate, hygieneCommand, "- name: Install .NET SDK");
        AssertAppearsBefore(qualityGate, hygieneCommand, "- name: Restore release source");
        AssertAppearsBefore(qualityGate, hygieneCommand, "- name: Verify formatting");
        Assert.Contains("python3 tools/ci/validate_nuget_restore_boundary.py .", qualityGate, StringComparison.Ordinal);
        Assert.Contains("python3 tools/ci/validate_nuget_restore_boundary.py .", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode", qualityGate, StringComparison.Ordinal);
        Assert.Contains("dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("src/CodingAgent.Api/packages.lock.json", dockerfile, StringComparison.Ordinal);
        Assert.Contains("src/CodingAgent.Application/packages.lock.json", dockerfile, StringComparison.Ordinal);
        Assert.Contains("src/CodingAgent.Domain/packages.lock.json", dockerfile, StringComparison.Ordinal);
        Assert.Contains("src/CodingAgent.Infrastructure/packages.lock.json", dockerfile, StringComparison.Ordinal);
        Assert.Contains("tools/CodingAgent.SourceIdentityPreflight/packages.lock.json", dockerfile, StringComparison.Ordinal);
        Assert.Contains("tools/CodingAgent.DeveloperSessionResultPreflight/packages.lock.json", dockerfile, StringComparison.Ordinal);
        Assert.Contains("/opt/coding-agent/tools/developer-session-result-preflight/", dockerfile, StringComparison.Ordinal);
        Assert.Contains("tools/CodingAgent.DeveloperSessionCleanupPreflight/packages.lock.json", dockerfile, StringComparison.Ordinal);
        Assert.Contains("/opt/coding-agent/tools/developer-session-cleanup-preflight/", dockerfile, StringComparison.Ordinal);
        Assert.Contains("tools/CodingAgent.ReplayContractPreflight/packages.lock.json", dockerfile, StringComparison.Ordinal);
        Assert.Contains("/opt/coding-agent/tools/replay-contract-preflight/", dockerfile, StringComparison.Ordinal);
        Assert.Contains("/opt/coding-agent/replay-contract-manifests/coding-agent-worker-v1.json", dockerfile, StringComparison.Ordinal);
        Assert.Equal(5, Regex.Matches(dockerfile, @"--locked-mode\b", RegexOptions.CultureInvariant).Count);
        Assert.Contains("tools/CodingAgent.CommandCapture/packages.lock.json", sandboxDockerfile, StringComparison.Ordinal);
        Assert.Contains("dotnet restore tools/CodingAgent.CommandCapture/CodingAgent.CommandCapture.csproj --nologo --configfile NuGet.Config --locked-mode", sandboxDockerfile, StringComparison.Ordinal);
        Assert.Contains("RUN --network=none dotnet publish src/CodingAgent.Api/CodingAgent.Api.csproj", dockerfile, StringComparison.Ordinal);
        Assert.Contains("RUN --network=none dotnet publish tools/CodingAgent.CommandCapture/CodingAgent.CommandCapture.csproj", sandboxDockerfile, StringComparison.Ordinal);
        Assert.Contains("RUN --network=none dotnet publish tools/CodingAgent.CsiProbe/CodingAgent.CsiProbe.csproj", csiProbeDockerfile, StringComparison.Ordinal);
        Assert.Contains("RUN --network=none python3 -I -B", azureVerifierDockerfile, StringComparison.Ordinal);
        Assert.Contains("RUN --network=none chmod 0555 /usr/local/libexec/materialize-operator-tls", dockerfile, StringComparison.Ordinal);
        Assert.Contains("RUN --network=none install -d -m 0755 -o 1654 -g 1654 /workspace /home/app", sandboxDockerfile, StringComparison.Ordinal);
        Assert.Contains("RUN --network=none find /app -type d -exec chmod 0555 {} +", csiProbeDockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("RUN --network=none test ! -e /tmp/coding-agent-nuget", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("RUN --network=none test ! -e /tmp/coding-agent-nuget", sandboxDockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("RUN --network=none test ! -e /tmp/coding-agent-nuget", csiProbeDockerfile, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(dockerfile, Regex.Escape("RUN --network=none dotnet publish"), RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(sandboxDockerfile, Regex.Escape("RUN --network=none dotnet publish"), RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(csiProbeDockerfile, Regex.Escape("RUN --network=none dotnet publish"), RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(azureVerifierDockerfile, Regex.Escape("RUN --network=none python3 -I -B"), RegexOptions.CultureInvariant));
        Assert.True(
            Regex.Matches(dockerfile, @"(?m)^RUN --network=none ", RegexOptions.CultureInvariant).Count == 2,
            "Main Dockerfile must contain exactly two reviewed offline RUN instructions.");
        Assert.True(
            Regex.Matches(sandboxDockerfile, @"(?m)^RUN --network=none ", RegexOptions.CultureInvariant).Count == 2,
            "Sandbox Dockerfile must contain exactly two reviewed offline RUN instructions.");
        Assert.True(
            Regex.Matches(csiProbeDockerfile, @"(?m)^RUN --network=none ", RegexOptions.CultureInvariant).Count == 2,
            "CSI probe Dockerfile must contain exactly two reviewed offline RUN instructions.");
        Assert.Single(Regex.Matches(
            azureVerifierDockerfile,
            @"(?m)^RUN --network=none ",
            RegexOptions.CultureInvariant));

        Assert.Contains("- name: Require protected immutable SemVer tag", qualityGate, StringComparison.Ordinal);
        Assert.Contains("RELEASE_REF: ${{ github.ref }}", qualityGate, StringComparison.Ordinal);
        Assert.Contains("RELEASE_REF_PROTECTED: ${{ github.ref_protected }}", qualityGate, StringComparison.Ordinal);
        Assert.Contains("^refs/tags/v", qualityGate, StringComparison.Ordinal);
        Assert.Contains("SemVer tag without build metadata", qualityGate, StringComparison.Ordinal);
        Assert.Contains("${#release_version} > 128", qualityGate, StringComparison.Ordinal);
        AssertAppearsBefore(qualityGate, "- name: Require protected immutable SemVer tag", "- name: Check out source");
        Assert.Contains(ProductionSqlServerImageAdmissionTests.ApprovedImage, qualityGate, StringComparison.Ordinal);
        Assert.Contains("dotnet list CodingAgent.slnx package --vulnerable --include-transitive --format json", qualityGate, StringComparison.Ordinal);
        ProductionFormattingCoverageTests.AssertSolutionWideFormatting(qualityGate);
        Assert.Contains("dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo -warnaserror", qualityGate, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_REQUIRE_SQL_TESTS: \"true\"", qualityGate, StringComparison.Ordinal);
        Assert.Contains("dotnet test CodingAgent.slnx --configuration Release --no-build", qualityGate, StringComparison.Ordinal);
        Assert.Contains("- name: Run release validator regression tests", qualityGate, StringComparison.Ordinal);
        Assert.Contains("python3 -m unittest discover -s tools/ci/tests -p \"test_*.py\"", qualityGate, StringComparison.Ordinal);
        Assert.Contains("- name: Validate release pushed-digest production-gate contract", qualityGate, StringComparison.Ordinal);
        Assert.Contains("python3 tools/ci/validate_release_production_gate.py .github/workflows/release-image.yml", qualityGate, StringComparison.Ordinal);
        Assert.DoesNotContain("FullyQualifiedName!=", qualityGate, StringComparison.Ordinal);
        Assert.DoesNotContain("CODING_AGENT_REQUIRE_DOCKER_TESTS", qualityGate, StringComparison.Ordinal);
        Assert.DoesNotContain("packages: write", qualityGate, StringComparison.Ordinal);
        Assert.DoesNotContain("id-token:", qualityGate, StringComparison.Ordinal);

        Assert.Contains("needs: quality-gate", publish, StringComparison.Ordinal);
        Assert.Contains("timeout-minutes: 90", publish, StringComparison.Ordinal);
        Assert.Contains("packages: write", publish, StringComparison.Ordinal);
        Assert.Contains("actions/checkout@", publish, StringComparison.Ordinal);
        const string buildKitImage = "moby/buildkit:v0.32.2@sha256:28a898719c18a33f4e8000685287fa36fd0dd9560c6440227d3a732d79bb41d8";
        Assert.Contains("BUILDX_NO_DEFAULT_ATTESTATIONS: \"1\"", publish, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(publish, Regex.Escape("version: v0.36.1"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(publish, Regex.Escape("driver: remote"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(publish, Regex.Escape("endpoint: docker-container://"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(publish, Regex.Escape(buildKitImage), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(publish, Regex.Escape("use: false"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(publish, Regex.Escape("install: false"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(publish, Regex.Escape("cleanup: true"), RegexOptions.CultureInvariant).Count);
        Assert.DoesNotContain("driver: docker-container", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("driver-opts:", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Start primary explicit entitlement-free BuildKit daemon", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Set up primary remote Docker Buildx client", publish, StringComparison.Ordinal);
        Assert.Contains("id: buildx-primary", publish, StringComparison.Ordinal);
        Assert.Contains("name: coding-agent-primary-${{ github.run_id }}-${{ github.run_attempt }}", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Start independent reproducibility explicit entitlement-free BuildKit daemon", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Set up independent reproducibility remote Docker Buildx client", publish, StringComparison.Ordinal);
        Assert.Contains("id: buildx-repro", publish, StringComparison.Ordinal);
        Assert.Contains("name: coding-agent-repro-${{ github.run_id }}-${{ github.run_attempt }}", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Derive immutable source build metadata", publish, StringComparison.Ordinal);
        Assert.Contains("git rev-parse --verify 'HEAD^{commit}'", publish, StringComparison.Ordinal);
        Assert.Contains("\"${source_commit}\" != \"${GITHUB_SHA}\"", publish, StringComparison.Ordinal);
        Assert.Contains("git show --no-patch --format=%ct \"${source_commit}\"", publish, StringComparison.Ordinal);
        Assert.Contains("source-date-epoch=${source_date_epoch}", publish, StringComparison.Ordinal);
        Assert.Contains("created=${source_created}", publish, StringComparison.Ordinal);
        Assert.Contains("app_image: ${{ steps.image.outputs.app }}", publish, StringComparison.Ordinal);
        Assert.Contains("app_digest: ${{ steps.app-build.outputs.digest }}", publish, StringComparison.Ordinal);
        Assert.Contains("sandbox_image: ${{ steps.image.outputs.sandbox }}", publish, StringComparison.Ordinal);
        Assert.Contains("sandbox_digest: ${{ steps.sandbox-build.outputs.digest }}", publish, StringComparison.Ordinal);
        Assert.Contains("sandbox=${repository}-sandbox", publish, StringComparison.Ordinal);
        Assert.Equal(4, Regex.Matches(publish, "uses: docker/build-push-action@", RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(publish, Regex.Escape("builder: ${{ steps.buildx-primary.outputs.name }}"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(publish, Regex.Escape("builder: ${{ steps.buildx-repro.outputs.name }}"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("push-by-digest=true"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("name-canonical=true"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("rewrite-timestamp=true"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("oci-mediatypes=true"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("compatibility-version=30"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("SOURCE_DATE_EPOCH=${{ steps.source.outputs.source-date-epoch }}"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("org.opencontainers.image.revision=${{ steps.source.outputs.commit }}"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("org.opencontainers.image.created=${{ steps.source.outputs.created }}"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("platforms: linux/amd64"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("provenance: false"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("sbom: false"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("no-cache: true"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(publish, Regex.Escape("outputs: type=image,name=${{ steps.image.outputs.app }},push-by-digest=true,name-canonical=true,push=true,rewrite-timestamp=true,oci-mediatypes=true,compatibility-version=30"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(publish, Regex.Escape("outputs: type=image,name=${{ steps.image.outputs.sandbox }},push-by-digest=true,name-canonical=true,push=true,rewrite-timestamp=true,oci-mediatypes=true,compatibility-version=30"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(publish, Regex.Escape("BUILD_DATE=${{ steps.source.outputs.created }}"), RegexOptions.CultureInvariant).Count);
        Assert.Contains("BUILDKIT_IMAGE: " + buildKitImage, publish, StringComparison.Ordinal);
        Assert.Contains("\"schema\": \"coding-agent-build-reproducibility/v2\"", publish, StringComparison.Ordinal);
        Assert.Contains("\"schema\": \"coding-agent-published-image-subjects/v4\"", publish, StringComparison.Ordinal);
        Assert.Contains("\"sourceDateEpoch\": int(source_date_epoch)", publish, StringComparison.Ordinal);
        Assert.Contains("\"buildkitImage\": os.environ[\"BUILDKIT_IMAGE\"]", publish, StringComparison.Ordinal);
        Assert.Contains("\"independentBuildersVerified\": os.environ[\"PRIMARY_BUILDER\"] != os.environ[\"REPRO_BUILDER\"]", publish, StringComparison.Ordinal);
        Assert.Contains("\"noCacheRebuild\": True", publish, StringComparison.Ordinal);
        Assert.Contains("\"rewriteTimestamp\": True", publish, StringComparison.Ordinal);
        Assert.Contains("\"compatibilityVersion\": \"30\"", publish, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(publish, Regex.Escape("\"primaryDigest\": os.environ["), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("\"rebuildDigest\": os.environ["), RegexOptions.CultureInvariant).Count);
        Assert.Contains("\"digestEqualityVerified\": app_equal and sandbox_equal", publish, StringComparison.Ordinal);
        Assert.Contains("if not evidence[\"digestEqualityVerified\"]:", publish, StringComparison.Ordinal);
        Assert.Contains("refusing registry inspection, scanning, signing, or promotion", publish, StringComparison.Ordinal);
        Assert.Contains("not cross-time bit-for-bit reproducibility", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Build and push untagged unattested app candidate by digest", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Build and push untagged unattested sandbox candidate by digest", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Rebuild and push app candidate with independent builder and no cache", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Rebuild and push sandbox candidate with independent builder and no cache", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Verify independent no-cache rebuild digest equality", publish, StringComparison.Ordinal);
        Assert.Contains("APP_REBUILD_DIGEST: ${{ steps.app-rebuild.outputs.digest }}", publish, StringComparison.Ordinal);
        Assert.Contains("SANDBOX_REBUILD_DIGEST: ${{ steps.sandbox-rebuild.outputs.digest }}", publish, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(publish, Regex.Escape("docker buildx inspect --bootstrap"), RegexOptions.CultureInvariant).Count);
        Assert.Contains("file: Dockerfile.sandbox", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Validate pushed digest identities and registry availability", publish, StringComparison.Ordinal);
        Assert.Contains("docker buildx imagetools inspect \"${image}@${digest}\"", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Scan pushed app and sandbox digests before production gate", publish, StringComparison.Ordinal);
        Assert.Contains("${APP_IMAGE}@${APP_DIGEST}", publish, StringComparison.Ordinal);
        Assert.Contains("${SANDBOX_IMAGE}@${SANDBOX_DIGEST}", publish, StringComparison.Ordinal);
        Assert.Contains("evidence_artifact_id: ${{ steps.upload-pushed-candidate-evidence.outputs.artifact-id }}", publish, StringComparison.Ordinal);
        Assert.Contains("evidence_artifact_digest: ${{ steps.upload-pushed-candidate-evidence.outputs.artifact-digest }}", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Finalize exact pushed-candidate artifact custody", publish, StringComparison.Ordinal);
        Assert.Contains("python3 tools/ci/release_artifact_custody.py finalize", publish, StringComparison.Ordinal);
        Assert.Contains("--contract pushed-image-v1", publish, StringComparison.Ordinal);
        Assert.Contains("--workspace \"${GITHUB_WORKSPACE}\"", publish, StringComparison.Ordinal);
        Assert.Contains("EVIDENCE_ARTIFACT_NAME: release-pushed-image-evidence-${{ github.run_id }}-${{ github.run_attempt }}", publish, StringComparison.Ordinal);
        Assert.Contains("SOURCE_COMMIT: ${{ github.sha }}", publish, StringComparison.Ordinal);
        Assert.Contains("RUN_ID: ${{ github.run_id }}", publish, StringComparison.Ordinal);
        Assert.Contains("RUN_ATTEMPT: ${{ github.run_attempt }}", publish, StringComparison.Ordinal);
        Assert.Contains("--artifact-name \"${EVIDENCE_ARTIFACT_NAME}\"", publish, StringComparison.Ordinal);
        Assert.Contains("--source-commit \"${SOURCE_COMMIT}\"", publish, StringComparison.Ordinal);
        Assert.Contains("--run-id \"${RUN_ID}\"", publish, StringComparison.Ordinal);
        Assert.Contains("--run-attempt \"${RUN_ATTEMPT}\"", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Upload finalized untagged pushed-candidate evidence", publish, StringComparison.Ordinal);
        Assert.Contains("if: always() && steps.finalize-pushed-candidate-evidence.outcome == 'success'", publish, StringComparison.Ordinal);
        Assert.Contains("if-no-files-found: error", publish, StringComparison.Ordinal);
        Assert.Contains("include-hidden-files: false", publish, StringComparison.Ordinal);
        Assert.Contains("overwrite: false", publish, StringComparison.Ordinal);
        Assert.Contains("EVIDENCE_ARTIFACT_ID: ${{ steps.upload-pushed-candidate-evidence.outputs.artifact-id }}", publish, StringComparison.Ordinal);
        Assert.Contains("EVIDENCE_ARTIFACT_DIGEST: ${{ steps.upload-pushed-candidate-evidence.outputs.artifact-digest }}", publish, StringComparison.Ordinal);
        Assert.Contains("EVIDENCE_ARTIFACT_URL: ${{ steps.upload-pushed-candidate-evidence.outputs.artifact-url }}", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Prepare isolated pushed-candidate artifact verification destination", publish, StringComparison.Ordinal);
        Assert.Contains("install -d -m 0700 -- \"${VERIFY_DIRECTORY}\"", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Download immutable pushed-candidate artifact by ID", publish, StringComparison.Ordinal);
        Assert.Contains("actions/download-artifact@3e5f45b2cfb9172054b4087a40e8e0b5a5461e7c", publish, StringComparison.Ordinal);
        Assert.Contains("artifact-ids: ${{ steps.upload-pushed-candidate-evidence.outputs.artifact-id }}", publish, StringComparison.Ordinal);
        Assert.Contains("digest-mismatch: error", publish, StringComparison.Ordinal);
        Assert.Contains("- name: Verify downloaded pushed-candidate artifact custody", publish, StringComparison.Ordinal);
        Assert.Contains("python3 tools/ci/release_artifact_custody.py verify", publish, StringComparison.Ordinal);
        Assert.Contains("--workspace \"${RUNNER_TEMP}\"", publish, StringComparison.Ordinal);
        AssertAppearsBefore(publish, "- name: Remove independent reproducibility remote Buildx and BuildKit resources", "- name: Finalize exact pushed-candidate artifact custody");
        AssertAppearsBefore(publish, "- name: Finalize exact pushed-candidate artifact custody", "- name: Upload finalized untagged pushed-candidate evidence");
        AssertAppearsBefore(publish, "- name: Upload finalized untagged pushed-candidate evidence", "- name: Validate immutable pushed-candidate artifact outputs");
        AssertAppearsBefore(publish, "- name: Validate immutable pushed-candidate artifact outputs", "- name: Prepare isolated pushed-candidate artifact verification destination");
        AssertAppearsBefore(publish, "- name: Prepare isolated pushed-candidate artifact verification destination", "- name: Download immutable pushed-candidate artifact by ID");
        AssertAppearsBefore(publish, "- name: Download immutable pushed-candidate artifact by ID", "- name: Verify downloaded pushed-candidate artifact custody");
        Assert.Contains("coding-agent-release-artifact-custody/v1", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("value.st_nlink != 1", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("os.fchmod(file_fd, 0o400)", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("os.fchmod(directory_fd, 0o500)", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("Release artifact membership differs from the reviewed contract", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("Downloaded release artifact bytes differ from the canonical custody manifest", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("Release artifact custody manifest contains duplicate key", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("canonical_manifest(args, files) != payload", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("remaining_total_bytes: int = MAX_TOTAL_BYTES", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("if before.st_size > remaining_total_bytes:", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("min(1024 * 1024, read_limit + 1 - total)", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("remaining_total_bytes=MAX_TOTAL_BYTES - total", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("def validate_reopened_directory_identity(", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("Release evidence path identity drifted before custody completion", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("terminal_payload != manifest_payload", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("terminal_payload != payload", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("terminal_manifest_files != files or terminal_files != files", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Contains("terminal_manifest_files != manifest_files or terminal_observed_files != manifest_files", releaseArtifactCustody, StringComparison.Ordinal);
        Assert.Equal(4, Regex.Matches(releaseArtifactCustody, "hash_contract_files\\(directory_fd, expected\\)", RegexOptions.CultureInvariant).Count);
        Assert.Equal(3, Regex.Matches(releaseArtifactCustody, "read_stable_bytes\\(directory_fd, MANIFEST_NAME, MAX_MANIFEST_BYTES\\)", RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(releaseArtifactCustody, "validate_reopened_directory_identity\\(args.workspace, args.evidence_dir, directory_fd\\)", RegexOptions.CultureInvariant).Count);
        AssertAppearsBefore(custodyFinalize, "write_manifest(directory_fd, manifest_payload)", "os.fchmod(directory_fd, 0o500)");
        AssertAppearsBefore(custodyFinalize, "os.fsync(directory_fd)", "terminal_payload = read_stable_bytes");
        AssertAppearsBefore(custodyFinalize, "terminal_payload = read_stable_bytes", "terminal_files = hash_contract_files");
        AssertAppearsBefore(custodyFinalize, "terminal_files = hash_contract_files", "validate_reopened_directory_identity");
        AssertAppearsBefore(custodyVerify, "os.fsync(directory_fd)", "terminal_payload = read_stable_bytes");
        AssertAppearsBefore(custodyVerify, "terminal_payload = read_stable_bytes", "terminal_observed_files = hash_contract_files");
        AssertAppearsBefore(custodyVerify, "terminal_observed_files = hash_contract_files", "validate_reopened_directory_identity");
        Assert.DoesNotContain("push: true", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("\n          tags:", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("cache-from:", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("cache-to:", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("docker/metadata-action@", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("type=semver", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("type=sha", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("docker buildx imagetools create", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("actions/attest@", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("id-token:", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet test", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("github.event.head_commit.timestamp || github.event.repository.updated_at", publish, StringComparison.Ordinal);
        Assert.DoesNotContain("image=moby/buildkit:buildx-stable-1", publish, StringComparison.Ordinal);
        AssertAppearsBefore(publish, "- name: Derive immutable source build metadata", "- name: Start primary explicit entitlement-free BuildKit daemon");
        AssertAppearsBefore(publish, "- name: Start primary explicit entitlement-free BuildKit daemon", "- name: Set up primary remote Docker Buildx client");
        AssertAppearsBefore(publish, "- name: Set up primary remote Docker Buildx client", "- name: Build and push untagged unattested app candidate by digest");
        AssertAppearsBefore(publish, "- name: Build and push untagged unattested sandbox candidate by digest", "- name: Start independent reproducibility explicit entitlement-free BuildKit daemon");
        AssertAppearsBefore(publish, "- name: Start independent reproducibility explicit entitlement-free BuildKit daemon", "- name: Set up independent reproducibility remote Docker Buildx client");
        AssertAppearsBefore(publish, "- name: Set up independent reproducibility remote Docker Buildx client", "- name: Rebuild and push app candidate with independent builder and no cache");
        AssertAppearsBefore(publish, "- name: Rebuild and push sandbox candidate with independent builder and no cache", "- name: Verify independent no-cache rebuild digest equality");
        AssertAppearsBefore(publish, "- name: Verify independent no-cache rebuild digest equality", "- name: Validate pushed digest identities and registry availability");
        AssertAppearsBefore(publish, "- name: Verify independent no-cache rebuild digest equality", "- name: Scan pushed app and sandbox digests before production gate");
        AssertAppearsBefore(publish, "- name: Validate pushed digest identities and registry availability", "- name: Scan pushed app and sandbox digests before production gate");

        Assert.Contains("needs: publish", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("packages: read", pushedDigestGate, StringComparison.Ordinal);
        Assert.DoesNotContain("packages: write", pushedDigestGate, StringComparison.Ordinal);
        Assert.DoesNotContain("id-token:", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("SANDBOX_IMAGE: ${{ needs.publish.outputs.sandbox_image }}", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("SANDBOX_DIGEST: ${{ needs.publish.outputs.sandbox_digest }}", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_DOCKER_TEST_IMAGE: ${{ needs.publish.outputs.sandbox_image }}@${{ needs.publish.outputs.sandbox_digest }}", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("- name: Pull and inspect the exact pushed sandbox digest", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("docker pull --platform linux/amd64 \"${CODING_AGENT_DOCKER_TEST_IMAGE}\"", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("docker image inspect \"${CODING_AGENT_DOCKER_TEST_IMAGE}\" > artifacts/docker-acceptance/sandbox-image-inspect.json", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_DOCKER_TEST_LOCAL_IMAGE_ID=%s", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_DOCKER_TEST_DAEMON_ID=", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("[\"docker\", \"info\", \"--format\", \"{{json .ID}}\"]", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("- name: Remove registry credentials before repository tests", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("docker logout ghcr.io", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("tools/ci/validate_pushed_image_reference.py", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("--expected-reference \"${CODING_AGENT_DOCKER_TEST_IMAGE}\"", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_REQUIRE_DOCKER_TESTS: \"true\"", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_DOCKER_TEST_WORKSPACE: ${{ runner.temp }}/coding-agent-docker-tests", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_DOCKER_TEST_INSTANCE_ID: ${{ env.DOCKER_ACCEPTANCE_INSTANCE_ID }}", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_DOCKER_TEST_RUNTIME_PROBE_OUTPUT: ${{ github.workspace }}/artifacts/docker-acceptance/sandbox-runtime-probe.json", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("FullyQualifiedName~CodingAgent.IntegrationTests.DockerDurableCommandLifecycleTests", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("docker-durable-lifecycle.trx", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("--settings tests/docker-acceptance.runsettings", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("tools/ci/validate_docker_acceptance.py", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("--expected-tests tests/docker-acceptance-tests.txt", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("--expected-image \"${CODING_AGENT_DOCKER_TEST_LOCAL_IMAGE_ID}\"", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("--runtime-probe artifacts/docker-acceptance/sandbox-runtime-probe.json", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("--expected-image-reference \"${CODING_AGENT_DOCKER_TEST_IMAGE}\"", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("--expected-daemon-id \"${CODING_AGENT_DOCKER_TEST_DAEMON_ID}\"", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("--expected-container-user \"1654:1654\"", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("--expected-memory-bytes 1073741824", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("--expected-pids-limit 128", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("--expected-cpu-millicores 1000", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("--expected-tmpfs-bytes 134217728", pushedDigestGate, StringComparison.Ordinal);
        Assert.Contains("tools/ci/audit_docker_acceptance_leaks.py", pushedDigestGate, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(pushedDigestGate, Regex.Escape("--instance-id \"${DOCKER_ACCEPTANCE_INSTANCE_ID}\""), RegexOptions.CultureInvariant).Count);
        Assert.Contains("--acceptance-evidence artifacts/docker-acceptance/validated-evidence.json", pushedDigestGate, StringComparison.Ordinal);
        Assert.DoesNotContain(sandboxBaseImage, workflow, StringComparison.Ordinal);
        AssertAppearsBefore(pushedDigestGate, "- name: Pull and inspect the exact pushed sandbox digest", "- name: Remove registry credentials before repository tests");
        AssertAppearsBefore(pushedDigestGate, "- name: Remove registry credentials before repository tests", "- name: Validate exact pushed sandbox reference evidence");
        AssertAppearsBefore(pushedDigestGate, "- name: Validate exact pushed sandbox reference evidence", "- name: Run mandatory Docker durable lifecycle against pushed digest");
        AssertAppearsBefore(pushedDigestGate, "- name: Run mandatory Docker durable lifecycle against pushed digest", "- name: Validate pushed-digest Docker acceptance evidence");
        AssertAppearsBefore(pushedDigestGate, "- name: Validate pushed-digest Docker acceptance evidence", "- name: Audit pushed-digest Docker acceptance resource leaks");

        Assert.Contains("needs:\n      - publish\n      - pushed-sandbox-production-gate", sign, StringComparison.Ordinal);
        Assert.Contains("packages: write", sign, StringComparison.Ordinal);
        Assert.Contains("id-token: write", sign, StringComparison.Ordinal);
        Assert.Contains("attestations: write", sign, StringComparison.Ordinal);
        Assert.Contains("APP_IMAGE: ${{ needs.publish.outputs.app_image }}", sign, StringComparison.Ordinal);
        Assert.Contains("APP_DIGEST: ${{ needs.publish.outputs.app_digest }}", sign, StringComparison.Ordinal);
        Assert.Contains("SANDBOX_IMAGE: ${{ needs.publish.outputs.sandbox_image }}", sign, StringComparison.Ordinal);
        Assert.Contains("SANDBOX_DIGEST: ${{ needs.publish.outputs.sandbox_digest }}", sign, StringComparison.Ordinal);
        Assert.Equal(4, Regex.Matches(sign, "uses: actions/attest@", RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(sign, Regex.Escape("push-to-registry: true"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(sign, Regex.Escape("create-storage-record: false"), RegexOptions.CultureInvariant).Count);
        Assert.Contains("- name: Install checksum-pinned GitHub CLI for attestation verification", sign, StringComparison.Ordinal);
        Assert.Contains(@"version=""2.97.0""", sign, StringComparison.Ordinal);
        Assert.Contains(@"archive=""gh_${version}_linux_amd64.tar.gz""", sign, StringComparison.Ordinal);
        Assert.Contains(@"archive_expected=""a2c9b8497e1f85b1ad0dfcb78b5a622e098801b8e461e459e88e1ee12f018112""", sign, StringComparison.Ordinal);
        Assert.Contains(@"binary_expected=""141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409""", sign, StringComparison.Ordinal);
        Assert.Contains("https://github.com/cli/cli/releases/download/v${version}/${archive}", sign, StringComparison.Ordinal);
        Assert.Equal(4, Regex.Matches(sign, Regex.Escape("sha256sum --check --strict"), RegexOptions.CultureInvariant).Count);
        Assert.Contains(@"sudo install --mode 0755 ""gh_${version}_linux_amd64/bin/gh"" /usr/local/bin/gh", sign, StringComparison.Ordinal);
        Assert.Contains(@"test ""$(stat --format='%u:%g:%a:%F' /usr/local/bin/gh)"" = ""0:0:755:regular file""", sign, StringComparison.Ordinal);
        Assert.Contains(@"/usr/local/bin/gh version | grep --fixed-strings ""gh version ${version} """, sign, StringComparison.Ordinal);
        Assert.Contains(@"/usr/local/bin/gh version | grep --fixed-strings ""gh version 2.97.0 """, sign, StringComparison.Ordinal);
        Assert.Contains("- name: Verify current and registry-published GitHub attestations", sign, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(sign, Regex.Escape("/usr/local/bin/gh attestation verify"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(5, Regex.Matches(sign, Regex.Escape("verify_current_bundle"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(5, Regex.Matches(sign, Regex.Escape("verify_registry_bundle"), RegexOptions.CultureInvariant).Count);
        Assert.Single(Regex.Matches(sign, Regex.Escape("--bundle \"${bundle}\""), RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(sign, Regex.Escape("--bundle-from-oci"), RegexOptions.CultureInvariant));
        Assert.Equal(2, Regex.Matches(sign, Regex.Escape("--predicate-type"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(sign, Regex.Escape("--signer-workflow"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(sign, Regex.Escape("--source-ref"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(sign, Regex.Escape("--source-digest"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(sign, Regex.Escape("--deny-self-hosted-runners"), RegexOptions.CultureInvariant).Count);
        Assert.Contains("provenance_type=\"https://slsa.dev/provenance/v1\"", sign, StringComparison.Ordinal);
        Assert.Contains("sbom_type=\"https://cyclonedx.org/bom\"", sign, StringComparison.Ordinal);
        Assert.Contains("verify_current_bundle app-provenance \"${APP_IMAGE}\" \"${APP_DIGEST}\" \"${provenance_type}\" \"${APP_PROVENANCE_BUNDLE}\"", sign, StringComparison.Ordinal);
        Assert.Contains("verify_current_bundle app-sbom \"${APP_IMAGE}\" \"${APP_DIGEST}\" \"${sbom_type}\" \"${APP_SBOM_BUNDLE}\"", sign, StringComparison.Ordinal);
        Assert.Contains("verify_current_bundle sandbox-provenance \"${SANDBOX_IMAGE}\" \"${SANDBOX_DIGEST}\" \"${provenance_type}\" \"${SANDBOX_PROVENANCE_BUNDLE}\"", sign, StringComparison.Ordinal);
        Assert.Contains("verify_current_bundle sandbox-sbom \"${SANDBOX_IMAGE}\" \"${SANDBOX_DIGEST}\" \"${sbom_type}\" \"${SANDBOX_SBOM_BUNDLE}\"", sign, StringComparison.Ordinal);
        Assert.Contains("verify_registry_bundle app-provenance \"${APP_IMAGE}\" \"${APP_DIGEST}\" \"${provenance_type}\"", sign, StringComparison.Ordinal);
        Assert.Contains("verify_registry_bundle app-sbom \"${APP_IMAGE}\" \"${APP_DIGEST}\" \"${sbom_type}\"", sign, StringComparison.Ordinal);
        Assert.Contains("verify_registry_bundle sandbox-provenance \"${SANDBOX_IMAGE}\" \"${SANDBOX_DIGEST}\" \"${provenance_type}\"", sign, StringComparison.Ordinal);
        Assert.Contains("verify_registry_bundle sandbox-sbom \"${SANDBOX_IMAGE}\" \"${SANDBOX_DIGEST}\" \"${sbom_type}\"", sign, StringComparison.Ordinal);
        Assert.Contains("cosign sign --yes \"${APP_IMAGE}@${APP_DIGEST}\"", sign, StringComparison.Ordinal);
        Assert.Contains("cosign sign --yes \"${SANDBOX_IMAGE}@${SANDBOX_DIGEST}\"", sign, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(sign, @"\bcosign verify\b", RegexOptions.CultureInvariant).Count);
        Assert.Contains("- name: Install checksum-verified keyless cosign", sign, StringComparison.Ordinal);
        Assert.Contains("uses: sigstore/cosign-installer@6f9f17788090df1f26f669e9d70d6ae9567deba6", sign, StringComparison.Ordinal);
        Assert.Contains(@"cosign-release: ""v3.1.3""", sign, StringComparison.Ordinal);
        Assert.DoesNotContain("docker buildx imagetools create", sign, StringComparison.Ordinal);
        Assert.DoesNotContain("Publish immutable deployment references", sign, StringComparison.Ordinal);
        Assert.DoesNotContain("actions/checkout@", sign, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet ", sign, StringComparison.Ordinal);
        AssertAppearsBefore(sign, "- name: Generate SBOMs for the gated immutable digests", "- name: Attest gated app build provenance");
        AssertAppearsBefore(sign, "- name: Attest gated sandbox SBOM", "- name: Install checksum-pinned GitHub CLI for attestation verification");
        AssertStepImmediatelyBefore(
            sign,
            "Install checksum-pinned GitHub CLI for attestation verification",
            "Verify current and registry-published GitHub attestations");
        AssertAppearsBefore(sign, "- name: Verify current and registry-published GitHub attestations", "- name: Install checksum-verified keyless cosign");
        AssertAppearsBefore(sign, "- name: Install checksum-verified keyless cosign", "- name: Sign immutable app and sandbox digests with GitHub OIDC");
        AssertAppearsBefore(sign, "- name: Sign immutable app and sandbox digests with GitHub OIDC", "- name: Verify the just-created signature identities");

        Assert.Contains("needs:\n      - publish\n      - sign", promote, StringComparison.Ordinal);
        Assert.Contains("permissions:\n      packages: write", promote, StringComparison.Ordinal);
        Assert.DoesNotContain("id-token:", promote, StringComparison.Ordinal);
        Assert.DoesNotContain("attestations:", promote, StringComparison.Ordinal);
        Assert.DoesNotContain("actions/attest@", promote, StringComparison.Ordinal);
        Assert.DoesNotContain("cosign sign", promote, StringComparison.Ordinal);
        Assert.Contains("- name: Install checksum-pinned Docker Buildx client for tag promotion", promote, StringComparison.Ordinal);
        Assert.Contains("version=\"v0.36.1\"", promote, StringComparison.Ordinal);
        Assert.Contains("expected=\"48af8a397ebd60178778bf63611dbcebe5f5e7a9be90eb9147b24b9587455778\"", promote, StringComparison.Ordinal);
        Assert.Contains("github.com/docker/buildx v0.36.1 1d8dde89b8aba914e05e45366770736fea1fd690", promote, StringComparison.Ordinal);
        Assert.DoesNotContain("docker/setup-buildx-action@", promote, StringComparison.Ordinal);
        Assert.DoesNotContain("remote_buildkit_boundary.py", promote, StringComparison.Ordinal);
        Assert.DoesNotContain(buildKitImage, promote, StringComparison.Ordinal);
        Assert.DoesNotContain("image=moby/buildkit:buildx-stable-1", promote, StringComparison.Ordinal);
        Assert.Contains("GHCR_USERNAME: ${{ github.actor }}", promote, StringComparison.Ordinal);
        Assert.Contains("GHCR_PASSWORD: ${{ github.token }}", promote, StringComparison.Ordinal);
        Assert.Contains("preflight_release_tag()", promote, StringComparison.Ordinal);
        Assert.Contains("https://ghcr.io/token?{query}", promote, StringComparison.Ordinal);
        Assert.Contains("repository:{repository}:pull", promote, StringComparison.Ordinal);
        Assert.Contains("TRANSIENT_STATUS = {408, 425, 429, 500, 502, 503, 504}", promote, StringComparison.Ordinal);
        Assert.Contains("for attempt in range(1, 4):", promote, StringComparison.Ordinal);
        Assert.Contains("{200, 404}", promote, StringComparison.Ordinal);
        Assert.Contains("if manifest_status == 404:", promote, StringComparison.Ordinal);
        Assert.Contains("Docker-Content-Digest", promote, StringComparison.Ordinal);
        Assert.Contains("if observed_digest != expected_digest:", promote, StringComparison.Ordinal);
        Assert.Contains("Refusing to overwrite existing tag", promote, StringComparison.Ordinal);
        Assert.Contains("auth, rate-limit, service, and transport failures block", promote, StringComparison.Ordinal);
        Assert.Contains("preflight_subject app \"${APP_IMAGE}\" \"${APP_DIGEST}\"", promote, StringComparison.Ordinal);
        Assert.Contains("preflight_subject sandbox \"${SANDBOX_IMAGE}\" \"${SANDBOX_DIGEST}\"", promote, StringComparison.Ordinal);
        Assert.Contains("docker buildx imagetools create", promote, StringComparison.Ordinal);
        Assert.Contains("--prefer-index=false", promote, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(promote, Regex.Escape("--tag \"${"), RegexOptions.CultureInvariant).Count);
        Assert.Contains("\"${image}@${digest}\"", promote, StringComparison.Ordinal);
        Assert.Contains("--format '{{json .Manifest.Digest}}'", promote, StringComparison.Ordinal);
        Assert.Contains("if [[ \"${actual_digest}\" != \"${expected_digest}\" ]]", promote, StringComparison.Ordinal);
        Assert.Contains("promote_subject app \"${APP_IMAGE}\" \"${APP_DIGEST}\"", promote, StringComparison.Ordinal);
        Assert.Contains("promote_subject sandbox \"${SANDBOX_IMAGE}\" \"${SANDBOX_DIGEST}\"", promote, StringComparison.Ordinal);
        Assert.Contains("\"schema\": \"coding-agent-release-tag-preflight/v1\"", promote, StringComparison.Ordinal);
        Assert.Contains("\"schema\": \"coding-agent-release-tag-promotion/v2\"", promote, StringComparison.Ordinal);
        Assert.Contains("\"tagOverwritePreflightVerified\": True", promote, StringComparison.Ordinal);
        Assert.Contains("\"digestEqualityVerified\": True", promote, StringComparison.Ordinal);
        Assert.Contains("Registry preflight and tag creation are not an atomic compare-and-swap operation.", promote, StringComparison.Ordinal);
        Assert.Contains("Application: \\`${APP_IMAGE}@${APP_DIGEST}\\`", promote, StringComparison.Ordinal);
        Assert.Contains("Command sandbox: \\`${SANDBOX_IMAGE}@${SANDBOX_DIGEST}\\`", promote, StringComparison.Ordinal);
        Assert.Contains("Deployments must continue to use the digest references above.", promote, StringComparison.Ordinal);
        AssertAppearsBefore(promote, "preflight_subject app \"${APP_IMAGE}\" \"${APP_DIGEST}\"", "promote_subject app \"${APP_IMAGE}\" \"${APP_DIGEST}\"");
        AssertAppearsBefore(promote, "preflight_subject sandbox \"${SANDBOX_IMAGE}\" \"${SANDBOX_DIGEST}\"", "promote_subject app \"${APP_IMAGE}\" \"${APP_DIGEST}\"");
        AssertAppearsBefore(promote, "- name: Promote verified digests after fail-closed tag preflight", "- name: Publish immutable deployment references");
        AssertAppearsBefore(promote, "- name: Publish immutable deployment references", "- name: Upload verified tag-promotion evidence");

        Assert.Single(Regex.Matches(workflow, @"(?m)^\s*id-token:\s*write(?:\s+#\s+.+)?\s*$", RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(workflow, Regex.Escape("docker buildx imagetools create"), RegexOptions.CultureInvariant));
        Assert.Equal(2, Regex.Matches(workflow, Regex.Escape("docker/setup-buildx-action@"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(workflow, Regex.Escape("driver: remote"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(workflow, Regex.Escape("remote_buildkit_boundary.py start"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(workflow, Regex.Escape("remote_buildkit_boundary.py verify"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(workflow, Regex.Escape("remote_buildkit_boundary.py capture"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(workflow, Regex.Escape("remote_buildkit_boundary.py cleanup"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(workflow, Regex.Escape(buildKitImage), RegexOptions.CultureInvariant).Count);
        Assert.DoesNotContain("driver-opts:", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void UbuntuPackages_UseAnImmutableSignedSnapshotAndAreVerifiedFromPushedDigests()
    {
        const string snapshot = "20260819T000000Z";
        const string baseSourcesSha256 = "9a4af756e974a7a6b0a447705d1d12366cfa4d860d8722b652d69d8e1b44e34f";
        const string manifestPath = "/usr/share/coding-agent/manifests/ubuntu-packages.tsv";
        var appDockerfile = ReadRepositoryFile("Dockerfile");
        var sandboxDockerfile = ReadRepositoryFile("Dockerfile.sandbox");
        var installer = ReadRepositoryFile("tools", "container", "install-ubuntu-snapshot-packages.sh");
        var actionlintLint = ReadRepositoryFile("tools", "ci", "lint_github_actions.sh");
        var workflowToolArchiveExtractor = ReadRepositoryFile("tools", "ci", "extract_verified_tool_archive.py");
        var ubuntuSnapshotValidator = ReadRepositoryFile("tools", "ci", "validate_ubuntu_snapshot_contract.py");
        var workflowToolArchiveExtractorTests = ReadRepositoryFile("tools", "ci", "tests", "test_verified_tool_archive_extractor.py");
        var shellLint = ReadRepositoryFile("tools", "ci", "lint_shell_scripts.sh");
        var attributes = ReadRepositoryFile(".gitattributes");
        var manifestValidator = ReadRepositoryFile("tools", "ci", "validate_ubuntu_package_manifest.py");
        var productionCi = ReadWorkflow("production-ci.yml");
        var releaseWorkflow = ReadWorkflow("release-image.yml");
        var qualityGate = ReadJob(releaseWorkflow, "quality-gate");
        var publish = ReadJob(releaseWorkflow, "publish");

        Assert.Contains("python3 tools/ci/validate_ubuntu_snapshot_contract.py .", productionCi, StringComparison.Ordinal);
        Assert.Contains("python3 tools/ci/validate_ubuntu_snapshot_contract.py .", qualityGate, StringComparison.Ordinal);
        Assert.Contains("run: bash tools/ci/lint_github_actions.sh .", productionCi, StringComparison.Ordinal);
        Assert.Contains("run: bash tools/ci/lint_github_actions.sh .", qualityGate, StringComparison.Ordinal);
        Assert.Contains("run: bash tools/ci/lint_shell_scripts.sh .", productionCi, StringComparison.Ordinal);
        Assert.Contains("run: bash tools/ci/lint_shell_scripts.sh .", qualityGate, StringComparison.Ordinal);
        AssertAppearsBefore(productionCi, "run: bash tools/ci/lint_github_actions.sh .", "run: bash tools/ci/lint_shell_scripts.sh .");
        AssertAppearsBefore(qualityGate, "run: bash tools/ci/lint_github_actions.sh .", "run: bash tools/ci/lint_shell_scripts.sh .");
        AssertAppearsBefore(productionCi, "run: bash tools/ci/lint_shell_scripts.sh .", "run: python3 tools/ci/validate_ubuntu_snapshot_contract.py .");
        AssertAppearsBefore(qualityGate, "run: bash tools/ci/lint_shell_scripts.sh .", "run: python3 tools/ci/validate_ubuntu_snapshot_contract.py .");
        Assert.Contains("ACTIONLINT_VERSION=\"1.7.12\"", actionlintLint, StringComparison.Ordinal);
        Assert.Contains("8aca8db96f1b94770f1b0d72b6dddcb1ebb8123cb3712530b08cc387b349a3d8", actionlintLint, StringComparison.Ordinal);
        Assert.Contains("6e7241b51e6817ea6a047693d8e6fed13b31819c9a0dd6c5a726e1592d22f6e9", actionlintLint, StringComparison.Ordinal);
        Assert.Contains("ZIZMOR_VERSION=\"1.29.0\"", actionlintLint, StringComparison.Ordinal);
        Assert.Contains("dd96df044a6e8538d5f423790f453bdd03d49e5b2bcc38214acc41a2f1297839", actionlintLint, StringComparison.Ordinal);
        Assert.Contains("68a6bc6888f10bf0d53658c75885e7c1b7a0588d4c1fbc3f0ca280ad7324bf06", actionlintLint, StringComparison.Ordinal);
        Assert.Contains("--offline", actionlintLint, StringComparison.Ordinal);
        Assert.Contains("--no-config", actionlintLint, StringComparison.Ordinal);
        Assert.Contains("--no-ignores", actionlintLint, StringComparison.Ordinal);
        Assert.Contains("--strict-collection", actionlintLint, StringComparison.Ordinal);
        Assert.Contains("--persona auditor", actionlintLint, StringComparison.Ordinal);
        Assert.Contains("--min-severity low", actionlintLint, StringComparison.Ordinal);
        Assert.Contains("--min-confidence high", actionlintLint, StringComparison.Ordinal);
        Assert.Contains("-shellcheck=", actionlintLint, StringComparison.Ordinal);
        Assert.Contains("-pyflakes=", actionlintLint, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(
            actionlintLint,
            Regex.Escape("--proto-redir '=https'"),
            RegexOptions.CultureInvariant));
        Assert.Contains(
            "verified_tool_archive_extractor=\"${repository_root}/tools/ci/extract_verified_tool_archive.py\"",
            actionlintLint,
            StringComparison.Ordinal);
        Assert.Contains(
            "\"${python_binary}\" \"${verified_tool_archive_extractor}\"",
            actionlintLint,
            StringComparison.Ordinal);
        Assert.Contains("--expected-member \"${expected_member}\"", actionlintLint, StringComparison.Ordinal);
        Assert.DoesNotContain("tar --extract", actionlintLint, StringComparison.Ordinal);
        Assert.DoesNotContain("unzip -q", actionlintLint, StringComparison.Ordinal);
        AssertAppearsBefore(
            actionlintLint,
            "for python_candidate in python3 python; do",
            "download_and_verify \"${actionlint_url}\"");
        AssertAppearsBefore(
            actionlintLint,
            "download_and_verify \"${actionlint_url}\"",
            "extract_verified_archive \"${actionlint_archive_format}\"");

        var extractorSha256 = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(workflowToolArchiveExtractor)))
            .ToLowerInvariant();
        Assert.Equal("c053fa468ac28351510189022c236e7b25d644f01027b8e76788bec43b9d8485", extractorSha256);
        Assert.Contains("MAX_ENTRIES = 64", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("MAX_MEMBER_BYTES = 128 * 1024 * 1024", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("MAX_TOTAL_BYTES = 256 * 1024 * 1024", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("if archive_path.stat().st_nlink != 1:", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("file_type not in (0, stat.S_IFREG, stat.S_IFDIR)", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("elif info.isreg():", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("portable_name = name.casefold()", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("with destination.open(\"xb\") as output:", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("class ArchiveCleanupError(OSError):", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("def destination_is_absent(destination: Path) -> bool:", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("os.lstat(destination)", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("except FileNotFoundError:", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("def remove_failed_destination(destination: Path) -> None:", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("shutil.rmtree(destination)", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("if not destination_is_absent(destination):", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("raise ArchiveCleanupError(", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.DoesNotContain("ignore_errors=True", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.DoesNotContain("os.path.lexists", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("if archive_format in (\"tar-gzip\", \"tar-xz\"):", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("tar_mode = \"r:gz\" if archive_format == \"tar-gzip\" else \"r:xz\"", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains("choices=(\"tar-gzip\", \"tar-xz\", \"zip\")", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.DoesNotContain("archive.extractall(", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.DoesNotContain("archive.extract(", workflowToolArchiveExtractor, StringComparison.Ordinal);
        Assert.Contains(
            "WORKFLOW_TOOL_ARCHIVE_EXTRACTOR_SHA256 = \"c053fa468ac28351510189022c236e7b25d644f01027b8e76788bec43b9d8485\"",
            ubuntuSnapshotValidator,
            StringComparison.Ordinal);
        foreach (var testName in new[]
        {
            "test_extracts_valid_tar_gzip_and_sanitizes_permissions",
            "test_extracts_valid_tar_xz_and_sanitizes_permissions",
            "test_tar_xz_reuses_fail_closed_member_policy",
            "test_extracts_valid_zip",
            "test_rejects_path_traversal_and_absolute_paths",
            "test_rejects_tar_links_and_special_files",
            "test_rejects_zip_symlink_metadata",
            "test_rejects_directory_entries_with_data_or_conflicting_metadata",
            "test_rejects_duplicate_and_case_colliding_members",
            "test_enforces_member_count_size_and_total_expansion_bounds",
            "test_rejects_hardlinked_archive",
            "test_cleans_destination_after_corrupt_archive_failure_and_allows_retry",
            "test_reports_cleanup_failure_without_hiding_the_extraction_failure",
            "test_rejects_cleanup_that_returns_before_the_root_disappears",
            "test_fails_closed_when_destination_absence_probe_is_indeterminate",
            "test_treats_concurrent_root_disappearance_as_successful_cleanup"
        })
        {
            Assert.Contains($"def {testName}(self)", workflowToolArchiveExtractorTests, StringComparison.Ordinal);
        }
        Assert.Contains("\"tools/ci/lint_github_actions.sh\"", shellLint, StringComparison.Ordinal);

        foreach (var dockerfile in new[] { appDockerfile, sandboxDockerfile })
        {
            Assert.Contains($"ARG UBUNTU_SNAPSHOT={snapshot}", dockerfile, StringComparison.Ordinal);
            Assert.Contains($"ARG UBUNTU_BASE_SOURCES_SHA256={baseSourcesSha256}", dockerfile, StringComparison.Ordinal);
            Assert.Contains("source=tools/container/install-ubuntu-snapshot-packages.sh", dockerfile, StringComparison.Ordinal);
            Assert.Contains("target=/usr/local/libexec/install-ubuntu-snapshot-packages.sh,readonly", dockerfile, StringComparison.Ordinal);
            Assert.Contains(manifestPath, dockerfile, StringComparison.Ordinal);
            Assert.DoesNotContain("apt-get update", dockerfile, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("archive.ubuntu.com", dockerfile, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("security.ubuntu.com", dockerfile, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("trusted=yes", dockerfile, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Check-Valid-Until=false", dockerfile, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("ARG CA_CERTIFICATES_VERSION=20260601~24.04.1", appDockerfile, StringComparison.Ordinal);
        Assert.Contains("ARG GIT_VERSION=1:2.43.0-1ubuntu7.3", appDockerfile, StringComparison.Ordinal);
        Assert.Contains("\"ca-certificates=${CA_CERTIFICATES_VERSION}\"", appDockerfile, StringComparison.Ordinal);
        Assert.Contains("\"git=${GIT_VERSION}\"", appDockerfile, StringComparison.Ordinal);
        Assert.Contains("ARG UTIL_LINUX_VERSION=2.39.3-9ubuntu6.5", sandboxDockerfile, StringComparison.Ordinal);
        Assert.Contains("\"util-linux=${UTIL_LINUX_VERSION}\"", sandboxDockerfile, StringComparison.Ordinal);

        Assert.Contains("https://snapshot.ubuntu.com/ubuntu/${snapshot}/", installer, StringComparison.Ordinal);
        Assert.Contains("Suites: noble noble-updates noble-security", installer, StringComparison.Ordinal);
        Assert.Contains("Components: main", installer, StringComparison.Ordinal);
        Assert.Contains("Signed-By: ${ubuntu_keyring}", installer, StringComparison.Ordinal);
        Assert.Contains("Acquire::Check-Valid-Until \"true\";", installer, StringComparison.Ordinal);
        Assert.Contains("APT::Get::AllowUnauthenticated \"false\";", installer, StringComparison.Ordinal);
        Assert.Contains("coding-agent-ubuntu-package-manifest/v1", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", installer, StringComparison.Ordinal);
        Assert.Contains("*.sh text eol=lf", attributes, StringComparison.Ordinal);
        Assert.Contains("SHELLCHECK_VERSION=\"0.11.0\"", shellLint, StringComparison.Ordinal);
        Assert.Contains("SHELLCHECK_LINUX_X86_64_SHA256=\"8c3be12b05d5c177a04c29e3c78ce89ac86f1595681cab149b65b97c4e227198\"", shellLint, StringComparison.Ordinal);
        Assert.Contains("SHELLCHECK_WINDOWS_X86_64_SHA256=\"8a4e35ab0b331c85d73567b12f2a444df187f483e5079ceffa6bda1faa2e740e\"", shellLint, StringComparison.Ordinal);
        Assert.Contains("MINGW*|MSYS*|CYGWIN*)", shellLint, StringComparison.Ordinal);
        Assert.Contains("VERIFIED_TOOL_ARCHIVE_EXTRACTOR_SHA256=\"c053fa468ac28351510189022c236e7b25d644f01027b8e76788bec43b9d8485\"", shellLint, StringComparison.Ordinal);
        Assert.Contains("verified_tool_archive_extractor=\"${repository_root}/tools/ci/extract_verified_tool_archive.py\"", shellLint, StringComparison.Ordinal);
        Assert.Contains("for python_candidate in python3 python; do", shellLint, StringComparison.Ordinal);
        Assert.Contains("sys.version_info.major == 3", shellLint, StringComparison.Ordinal);
        Assert.Contains("\"${VERIFIED_TOOL_ARCHIVE_EXTRACTOR_SHA256}\" \"${verified_tool_archive_extractor}\"", shellLint, StringComparison.Ordinal);
        Assert.Contains("\"${python_binary}\" \"${verified_tool_archive_extractor}\"", shellLint, StringComparison.Ordinal);
        Assert.Contains("--format \"${archive_format}\"", shellLint, StringComparison.Ordinal);
        Assert.Contains("--expected-member \"${expected_member}\"", shellLint, StringComparison.Ordinal);
        Assert.Contains("shellcheck_directory=\"${work_directory}/shellcheck\"", shellLint, StringComparison.Ordinal);
        Assert.Contains("extract_verified_archive \\", shellLint, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(shellLint, Regex.Escape("--proto-redir '=https'"), RegexOptions.CultureInvariant));
        Assert.DoesNotContain("tar --extract", shellLint, StringComparison.Ordinal);
        Assert.DoesNotContain("unzip -q", shellLint, StringComparison.Ordinal);
        AssertAppearsBefore(shellLint, "for python_candidate in python3 python; do", "download_and_verify \"${shellcheck_url}\"");
        AssertAppearsBefore(shellLint, "download_and_verify \"${shellcheck_url}\"", "extract_verified_archive \\");
        Assert.Contains("sha256sum --check --status -", shellLint, StringComparison.Ordinal);
        Assert.Contains("bash -n", shellLint, StringComparison.Ordinal);
        Assert.Contains("--severity=warning", shellLint, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", shellLint, StringComparison.Ordinal);
        Assert.Contains("coding-agent-ubuntu-package-manifest/v1", manifestValidator, StringComparison.Ordinal);

        Assert.Contains($"UBUNTU_SNAPSHOT: \"{snapshot}\"", publish, StringComparison.Ordinal);
        Assert.Contains($"UBUNTU_BASE_SOURCES_SHA256: \"{baseSourcesSha256}\"", publish, StringComparison.Ordinal);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("UBUNTU_SNAPSHOT=${{ env.UBUNTU_SNAPSHOT }}"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("UBUNTU_BASE_SOURCES_SHA256=${{ env.UBUNTU_BASE_SOURCES_SHA256 }}"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("io.coding-agent.build.ubuntu-snapshot=${{ env.UBUNTU_SNAPSHOT }}"), RegexOptions.CultureInvariant).Count);
        Assert.Equal(4, Regex.Matches(publish, Regex.Escape("io.coding-agent.build.ubuntu-packages="), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(publish, Regex.Escape("tools/ci/validate_ubuntu_package_manifest.py"), RegexOptions.CultureInvariant).Count);
        Assert.Contains("\"schema\": \"coding-agent-build-reproducibility/v2\"", publish, StringComparison.Ordinal);
        Assert.Contains("\"schema\": \"coding-agent-published-image-subjects/v4\"", publish, StringComparison.Ordinal);
        Assert.Contains("\"snapshot\": os.environ[\"UBUNTU_SNAPSHOT\"]", publish, StringComparison.Ordinal);
        Assert.Contains("\"baseSourcesSha256\": os.environ[\"UBUNTU_BASE_SOURCES_SHA256\"]", publish, StringComparison.Ordinal);
        Assert.Contains("\"signatureVerificationDisabled\": False", publish, StringComparison.Ordinal);
        Assert.Contains("\"checkValidUntil\": True", publish, StringComparison.Ordinal);
        AssertAppearsBefore(publish, "- name: Validate pushed digest identities and registry availability", "- name: Verify fixed Ubuntu snapshot package manifests in pushed images");
        AssertAppearsBefore(publish, "- name: Verify fixed Ubuntu snapshot package manifests in pushed images", "- name: Scan pushed app and sandbox digests before production gate");
    }

    [Fact]
    public void TrivyInstallation_UsesHashPinnedSafeExtractionAcrossAllProductionConsumers()
    {
        const string installerSha256 = "a29d7d3eba9d436487e0c0989afea5980db28fe61e22ecf5d0fe68eaa2492607";
        const string extractorSha256 = "c053fa468ac28351510189022c236e7b25d644f01027b8e76788bec43b9d8485";
        const string validatorSha256 = "8fbc9cef4cc34aa1a6d4bb285fb86e6519da0885d72a14364990eb7516876a7d";
        const string downloadAction = "actions/download-artifact@3e5f45b2cfb9172054b4087a40e8e0b5a5461e7c";
        var root = RepositoryTestPaths.FindRepositoryRoot();
        var installerPath = Path.Combine(root, "tools", "ci", "install_verified_trivy.sh");
        var extractorPath = Path.Combine(root, "tools", "ci", "extract_verified_tool_archive.py");
        var validatorPath = Path.Combine(root, "tools", "ci", "validate_trivy_install_contract.py");
        var installer = File.ReadAllText(installerPath);
        var extractor = File.ReadAllText(extractorPath);
        var validator = File.ReadAllText(validatorPath);
        var mutationTests = ReadRepositoryFile("tools", "ci", "tests", "test_trivy_install_contract.py");
        var productionCi = ReadWorkflow("production-ci.yml");
        var release = ReadWorkflow("release-image.yml");
        var csiProbeRelease = ReadWorkflow("release-csi-probe-image.yml");
        var azureVerifierRelease = ReadWorkflow("release-azure-key-vault-verifier-image.yml");
        var workflows = string.Concat(productionCi, release, csiProbeRelease, azureVerifierRelease);
        var releasePublish = ReadJob(release, "publish");
        var releaseSign = ReadJob(release, "sign");
        var azureBuildPrimary = ReadJob(azureVerifierRelease, "build_primary");
        var azureCompareScan = ReadJob(azureVerifierRelease, "compare_scan");

        static string Sha256(string path) => Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))
            .ToLowerInvariant();

        Assert.Equal(installerSha256, Sha256(installerPath));
        Assert.Equal(extractorSha256, Sha256(extractorPath));
        Assert.Equal(validatorSha256, Sha256(validatorPath));
        Assert.Contains($"INSTALLER_SHA256 = \"{installerSha256}\"", validator, StringComparison.Ordinal);
        Assert.Contains($"EXTRACTOR_SHA256 = \"{extractorSha256}\"", validator, StringComparison.Ordinal);
        Assert.Contains("readonly TRIVY_VERSION=\"0.72.0\"", installer, StringComparison.Ordinal);
        Assert.Contains("readonly TRIVY_ARCHIVE_SHA256=\"bbb64b9695866ce4a7a8f5c9592002c5961cab378577fa3f8a040df362b9b2ea\"", installer, StringComparison.Ordinal);
        Assert.Contains("readonly TRIVY_BINARY_SHA256=\"0e69edd134a3c338baa1a6806920773615d682b18cbc6a0cba2a3b658ef9b63e\"", installer, StringComparison.Ordinal);
        Assert.Contains("readonly TRIVY_BINARY_SIZE=\"168431778\"", installer, StringComparison.Ordinal);
        Assert.Contains($"readonly VERIFIED_TOOL_ARCHIVE_EXTRACTOR_SHA256=\"{extractorSha256}\"", installer, StringComparison.Ordinal);
        Assert.Contains("--proto-redir '=https'", installer, StringComparison.Ordinal);
        Assert.Contains("--expected-member trivy", installer, StringComparison.Ordinal);
        Assert.Contains("--expected-member-size \"${TRIVY_BINARY_SIZE}\"", installer, StringComparison.Ordinal);
        Assert.Contains("archive_path.stat().st_nlink != 1", extractor, StringComparison.Ordinal);
        Assert.Contains("MAX_MEMBER_BYTES = 128 * 1024 * 1024", extractor, StringComparison.Ordinal);
        Assert.Contains("MAX_EXPECTED_MEMBER_BYTES = 256 * 1024 * 1024", extractor, StringComparison.Ordinal);
        Assert.Contains("member_limit = expected_member_size", extractor, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?m)^\s*(?:tar|unzip)(?:\s|$)", installer);

        Assert.Equal(4, Regex.Matches(
            workflows,
            Regex.Escape("python3 tools/ci/validate_trivy_install_contract.py ."),
            RegexOptions.CultureInvariant).Count);
        var directConsumers = Regex.Matches(
            workflows,
            Regex.Escape("run: bash tools/ci/install_verified_trivy.sh"),
            RegexOptions.CultureInvariant).Count;
        var artifactConsumers = Regex.Matches(
            workflows,
            Regex.Escape("bash \"${TRIVY_TOOLING_DIRECTORY}/install_verified_trivy.sh\""),
            RegexOptions.CultureInvariant).Count;
        Assert.Equal(3, directConsumers);
        Assert.Equal(2, artifactConsumers);
        Assert.Equal(5, directConsumers + artifactConsumers);
        Assert.DoesNotContain("aquasecurity/trivy/releases/download", workflows, StringComparison.Ordinal);
        Assert.DoesNotContain("trivy_0.72.0_Linux-64bit.tar.gz", workflows, StringComparison.Ordinal);

        foreach (var producer in new[] { releasePublish, azureBuildPrimary })
        {
            Assert.Contains("Prepare exact Trivy installer tooling artifact", producer, StringComparison.Ordinal);
            Assert.Contains("Upload exact Trivy installer tooling", producer, StringComparison.Ordinal);
            Assert.Contains("cp --no-clobber -- tools/ci/install_verified_trivy.sh", producer, StringComparison.Ordinal);
            Assert.Contains("cp --no-clobber -- tools/ci/extract_verified_tool_archive.py", producer, StringComparison.Ordinal);
            Assert.Contains(installerSha256, producer, StringComparison.Ordinal);
            Assert.Contains(extractorSha256, producer, StringComparison.Ordinal);
            Assert.Contains("if-no-files-found: error", producer, StringComparison.Ordinal);
            Assert.Contains("include-hidden-files: false", producer, StringComparison.Ordinal);
            Assert.Contains("overwrite: false", producer, StringComparison.Ordinal);
            Assert.Contains("retention-days: 1", producer, StringComparison.Ordinal);
            Assert.Contains("trivy_tooling_artifact_id: ${{ steps.upload-trivy-tooling.outputs.artifact-id }}", producer, StringComparison.Ordinal);
            Assert.Contains("trivy_tooling_artifact_digest: ${{ steps.upload-trivy-tooling.outputs.artifact-digest }}", producer, StringComparison.Ordinal);
        }

        foreach (var consumer in new[] { releaseSign, azureCompareScan })
        {
            Assert.DoesNotContain("actions/checkout@", consumer, StringComparison.Ordinal);
            Assert.Contains("actions: read", consumer, StringComparison.Ordinal);
            Assert.Contains("Download exact Trivy tooling artifact by ID", consumer, StringComparison.Ordinal);
            Assert.Contains($"uses: {downloadAction}", consumer, StringComparison.Ordinal);
            Assert.Contains("artifact-ids: ${{ needs.", consumer, StringComparison.Ordinal);
            Assert.Contains("${{ runner.temp }}/", consumer, StringComparison.Ordinal);
            Assert.Contains("merge-multiple: false", consumer, StringComparison.Ordinal);
            Assert.Contains("digest-mismatch: error", consumer, StringComparison.Ordinal);
            Assert.Contains("Verify and run exact Trivy installer tooling", consumer, StringComparison.Ordinal);
            Assert.Contains("set(entries) != set(expected)", consumer, StringComparison.Ordinal);
            Assert.Contains("not stat.S_ISREG(metadata.st_mode)", consumer, StringComparison.Ordinal);
            Assert.Contains("metadata.st_nlink != 1", consumer, StringComparison.Ordinal);
            Assert.Contains("len(payload) > 131072", consumer, StringComparison.Ordinal);
            Assert.Contains(installerSha256, consumer, StringComparison.Ordinal);
            Assert.Contains(extractorSha256, consumer, StringComparison.Ordinal);
            AssertAppearsBefore(
                consumer,
                "Download exact Trivy tooling artifact by ID",
                "Verify and run exact Trivy installer tooling");
        }

        foreach (var mutationMethod in new[]
        {
            "test_rejects_installer_digest_drift",
            "test_rejects_extractor_digest_drift",
            "test_rejects_missing_direct_consumer",
            "test_rejects_raw_trivy_extraction",
            "test_rejects_no_checkout_boundary_regression",
            "test_rejects_relaxed_artifact_digest_handling",
            "test_rejects_artifact_name_selection",
            "test_rejects_nonisolated_download_destination",
            "test_rejects_extra_file_guard_removal",
            "test_rejects_symlink_guard_removal",
            "test_rejects_hardcoded_installer_hash_drift",
            "test_rejects_symlinked_contract_file",
        })
        {
            Assert.Contains($"def {mutationMethod}(self)", mutationTests, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void KubernetesDeployment_RequiresPinnedSchemaSecurityAndRoleIsolation()
    {
        var namespaceManifest = ReadRepositoryFile("deploy", "kubernetes", "namespace.yaml");
        var serviceAccounts = ReadRepositoryFile("deploy", "kubernetes", "serviceaccounts.yaml");
        var priorityClasses = ReadRepositoryFile("deploy", "kubernetes", "priority-classes.yaml");
        var kustomization = ReadRepositoryFile("deploy", "kubernetes", "kustomization.yaml");
        var apiDeployment = ReadRepositoryFile("deploy", "kubernetes", "api-deployment.yaml");
        var workerDeployment = ReadRepositoryFile("deploy", "kubernetes", "worker-deployment.yaml");
        var migrationJob = ReadRepositoryFile("deploy", "kubernetes", "sql-migration-job.yaml");
        var cleanupRollbackPreflightJob = ReadRepositoryFile(
            "deploy",
            "kubernetes",
            "operations",
            "developer-session-cleanup-rollback-preflight-job.yaml");
        var submissionOperationJob = ReadRepositoryFile(
            "deploy",
            "kubernetes",
            "operations",
            "submission-admission-control-job.yaml");
        var configMap = ReadRepositoryFile("deploy", "kubernetes", "configmap.yaml");
        var services = ReadRepositoryFile("deploy", "kubernetes", "services.yaml");
        var secretExample = ReadRepositoryFile("deploy", "kubernetes", "secret.example.yaml");
        var networkPolicies = ReadRepositoryFile("deploy", "kubernetes", "network-policies.yaml");
        var dockerfile = ReadRepositoryFile("Dockerfile");
        var gate = ReadRepositoryFile("tools", "ci", "validate_kubernetes_manifests.sh");
        var windowsGate = ReadRepositoryFile("tools", "ci", "validate_kubernetes_manifests.ps1");
        var schemaBundleVerifier = ReadRepositoryFile("tools", "ci", "verify_kubernetes_schema_bundle.py");
        var artifactContract = ReadRepositoryFile("tools", "ci", "kubernetes_artifact_contract.py");
        var clusterGate = ReadRepositoryFile("tools", "ci", "validate_kubernetes_cluster_admission.sh");
        var clusterArtifactContract = ReadRepositoryFile(
            "tools",
            "ci",
            "kubernetes_cluster_admission_artifact_contract.py");
        var boundedProcessRunner = ReadRepositoryFile("tools", "ci", "run_bounded_process.py");
        var boundedProcessCapture = ReadRepositoryFile("tools", "ci", "bounded_verifier_process.py");
        var staticContract = ReadRepositoryFile("tools", "ci", "validate_kubernetes_production_contract.py");
        var shellLint = ReadRepositoryFile("tools", "ci", "lint_shell_scripts.sh");
        var operatorTlsMaterializer = ReadRepositoryFile("tools", "runtime", "materialize-operator-tls.sh");
        var productionCi = ReadWorkflow("production-ci.yml");
        var releaseWorkflow = ReadWorkflow("release-image.yml");
        var releaseQualityGate = ReadJob(releaseWorkflow, "quality-gate");

        foreach (var mode in new[] { "enforce", "audit", "warn" })
        {
            Assert.Contains($"pod-security.kubernetes.io/{mode}: restricted", namespaceManifest, StringComparison.Ordinal);
            Assert.Contains($"pod-security.kubernetes.io/{mode}-version: v1.36", namespaceManifest, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("pod-security.kubernetes.io/enforce-version: latest", namespaceManifest, StringComparison.Ordinal);

        Assert.Equal(3, Regex.Matches(serviceAccounts, @"(?m)^kind: ServiceAccount$").Count);
        Assert.Contains("name: coding-agent-api", serviceAccounts, StringComparison.Ordinal);
        Assert.Contains("name: coding-agent-worker", serviceAccounts, StringComparison.Ordinal);
        Assert.Contains("name: coding-agent-migration", serviceAccounts, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(serviceAccounts, @"(?m)^automountServiceAccountToken: false$").Count);
        Assert.Contains("serviceAccountName: coding-agent-api", apiDeployment, StringComparison.Ordinal);
        Assert.Contains("serviceAccountName: coding-agent-worker", workerDeployment, StringComparison.Ordinal);
        Assert.Contains("serviceAccountName: coding-agent-migration", migrationJob, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(cleanupRollbackPreflightJob, @"(?m)^  backoffLimit: 0$"));
        Assert.Single(Regex.Matches(cleanupRollbackPreflightJob, @"(?m)^  activeDeadlineSeconds: 900$"));
        Assert.Single(Regex.Matches(cleanupRollbackPreflightJob, @"(?m)^  ttlSecondsAfterFinished: 86400$"));
        Assert.Single(Regex.Matches(cleanupRollbackPreflightJob, @"(?m)^  podFailurePolicy:$"));
        Assert.Equal(2, Regex.Matches(cleanupRollbackPreflightJob, @"(?m)^      - action:").Count);
        Assert.Single(Regex.Matches(cleanupRollbackPreflightJob, @"(?m)^      - action: FailJob$"));
        Assert.Single(Regex.Matches(cleanupRollbackPreflightJob, @"(?m)^        onExitCodes:$"));
        Assert.Single(Regex.Matches(cleanupRollbackPreflightJob, @"(?m)^          containerName: preflight$"));
        Assert.Single(Regex.Matches(cleanupRollbackPreflightJob, @"(?m)^          operator: In$"));
        Assert.Single(Regex.Matches(cleanupRollbackPreflightJob, @"(?m)^          values: \[2\]$"));
        Assert.Single(Regex.Matches(cleanupRollbackPreflightJob, @"(?m)^      - action: Ignore$"));
        Assert.Single(Regex.Matches(cleanupRollbackPreflightJob, @"(?m)^        onPodConditions:$"));
        Assert.Single(Regex.Matches(cleanupRollbackPreflightJob, @"(?m)^          - type: DisruptionTarget$"));
        Assert.Single(Regex.Matches(cleanupRollbackPreflightJob, @"(?m)^  podReplacementPolicy: Failed$"));
        Assert.True(
            cleanupRollbackPreflightJob.IndexOf("      - action: FailJob", StringComparison.Ordinal)
            < cleanupRollbackPreflightJob.IndexOf("      - action: Ignore", StringComparison.Ordinal));

        Assert.Single(Regex.Matches(migrationJob, @"(?m)^  backoffLimit: 2$"));
        Assert.Single(Regex.Matches(migrationJob, @"(?m)^  activeDeadlineSeconds: 1800$"));
        Assert.Single(Regex.Matches(migrationJob, @"(?m)^  ttlSecondsAfterFinished: 86400$"));
        Assert.Single(Regex.Matches(migrationJob, @"(?m)^  podFailurePolicy:$"));
        Assert.Equal(2, Regex.Matches(migrationJob, @"(?m)^      - action:").Count);
        Assert.Single(Regex.Matches(migrationJob, @"(?m)^      - action: FailJob$"));
        Assert.Single(Regex.Matches(migrationJob, @"(?m)^        onExitCodes:$"));
        Assert.Single(Regex.Matches(migrationJob, @"(?m)^          containerName: sqlcmd$"));
        Assert.Single(Regex.Matches(migrationJob, @"(?m)^          operator: In$"));
        Assert.Single(Regex.Matches(migrationJob, @"(?m)^          values: \[64\]$"));
        Assert.Single(Regex.Matches(migrationJob, @"(?m)^      - action: Ignore$"));
        Assert.Single(Regex.Matches(migrationJob, @"(?m)^        onPodConditions:$"));
        Assert.Single(Regex.Matches(migrationJob, @"(?m)^          - type: DisruptionTarget$"));
        Assert.Single(Regex.Matches(migrationJob, @"(?m)^  podReplacementPolicy: Failed$"));
        Assert.True(
            migrationJob.IndexOf("      - action: FailJob", StringComparison.Ordinal)
            < migrationJob.IndexOf("      - action: Ignore", StringComparison.Ordinal));

        Assert.Single(Regex.Matches(submissionOperationJob, @"(?m)^  backoffLimit: 0$"));
        Assert.Single(Regex.Matches(submissionOperationJob, @"(?m)^  activeDeadlineSeconds: 300$"));
        Assert.Single(Regex.Matches(submissionOperationJob, @"(?m)^  ttlSecondsAfterFinished: 86400$"));
        Assert.Single(Regex.Matches(submissionOperationJob, @"(?m)^  podFailurePolicy:$"));
        Assert.Equal(2, Regex.Matches(submissionOperationJob, @"(?m)^      - action:").Count);
        Assert.Single(Regex.Matches(submissionOperationJob, @"(?m)^      - action: FailJob$"));
        Assert.Single(Regex.Matches(submissionOperationJob, @"(?m)^        onExitCodes:$"));
        Assert.Single(Regex.Matches(submissionOperationJob, @"(?m)^          containerName: sqlcmd$"));
        Assert.Single(Regex.Matches(submissionOperationJob, @"(?m)^          operator: In$"));
        Assert.Single(Regex.Matches(submissionOperationJob, @"(?m)^          values: \[64\]$"));
        Assert.Single(Regex.Matches(submissionOperationJob, @"(?m)^      - action: Ignore$"));
        Assert.Single(Regex.Matches(submissionOperationJob, @"(?m)^        onPodConditions:$"));
        Assert.Single(Regex.Matches(submissionOperationJob, @"(?m)^          - type: DisruptionTarget$"));
        Assert.Single(Regex.Matches(submissionOperationJob, @"(?m)^  podReplacementPolicy: Failed$"));
        Assert.Equal(3, Regex.Matches(submissionOperationJob, @"(?m)^\s+exit 64$").Count);
        Assert.True(
            submissionOperationJob.IndexOf("      - action: FailJob", StringComparison.Ordinal)
            < submissionOperationJob.IndexOf("      - action: Ignore", StringComparison.Ordinal));

        Assert.Equal(2, Regex.Matches(priorityClasses, @"(?m)^kind: PriorityClass$").Count);
        Assert.Single(Regex.Matches(priorityClasses, @"(?m)^  name: coding-agent-api-critical$"));
        Assert.Single(Regex.Matches(priorityClasses, @"(?m)^  name: coding-agent-worker-critical$"));
        Assert.Single(Regex.Matches(priorityClasses, @"(?m)^value: 100000$"));
        Assert.Single(Regex.Matches(priorityClasses, @"(?m)^value: 90000$"));
        Assert.Equal(2, Regex.Matches(priorityClasses, @"(?m)^globalDefault: false$").Count);
        Assert.Equal(2, Regex.Matches(priorityClasses, @"(?m)^preemptionPolicy: Never$").Count);
        Assert.DoesNotContain("  namespace:", priorityClasses, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(apiDeployment, @"(?m)^      priorityClassName: coding-agent-api-critical$"));
        Assert.Single(Regex.Matches(workerDeployment, @"(?m)^      priorityClassName: coding-agent-worker-critical$"));
        Assert.Single(Regex.Matches(kustomization, @"(?m)^  - priority-classes\.yaml$"));

        foreach (var workload in new[] { apiDeployment, workerDeployment, cleanupRollbackPreflightJob, migrationJob, submissionOperationJob })
        {
            Assert.Contains("runAsNonRoot: true", workload, StringComparison.Ordinal);
            Assert.Contains("type: RuntimeDefault", workload, StringComparison.Ordinal);
            Assert.Contains("allowPrivilegeEscalation: false", workload, StringComparison.Ordinal);
            Assert.Contains("readOnlyRootFilesystem: true", workload, StringComparison.Ordinal);
            Assert.Contains("drop: [\"ALL\"]", workload, StringComparison.Ordinal);
            Assert.DoesNotContain("privileged: true", workload, StringComparison.Ordinal);
            Assert.DoesNotContain("hostPath:", workload, StringComparison.Ordinal);
        }

        Assert.Contains("name: default-deny", networkPolicies, StringComparison.Ordinal);
        Assert.Contains("name: allow-api-egress", networkPolicies, StringComparison.Ordinal);
        Assert.Contains("name: allow-worker-egress", networkPolicies, StringComparison.Ordinal);
        Assert.Contains("name: allow-sql-migration-egress", networkPolicies, StringComparison.Ordinal);
        Assert.Contains("name: allow-operator-ingress", networkPolicies, StringComparison.Ordinal);
        Assert.Contains("kubernetes.io/metadata.name: coding-agent-operator-gateway", networkPolicies, StringComparison.Ordinal);
        Assert.Contains("app.kubernetes.io/name: coding-agent-operator-gateway", networkPolicies, StringComparison.Ordinal);
        Assert.Contains("port: 8443", networkPolicies, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(networkPolicies, @"(?m)^            cidr: 192\.0\.2\.0/24$").Count);

        Assert.Contains("AgentHttpTransport__AllowResponseHeaderCompression: \"false\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentHttpTransport__AllowSynchronousIo: \"false\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentHttpTransport__AllowHostHeaderOverride: \"false\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentHttpTransport__AllowAlternateSchemes: \"false\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentHttpTransport__SocketBacklog: \"128\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentHttpTransport__SocketMaxReadBufferBytes: \"131072\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentHttpTransport__SocketMaxWriteBufferBytes: \"65536\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentHttpTransport__SocketWaitForDataBeforeAllocatingBuffer: \"true\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentHttpTransport__SocketNoDelay: \"true\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentHttpTransport__SocketUnsafePreferInlineScheduling: \"false\"", configMap, StringComparison.Ordinal);

        Assert.Contains("AgentManagementListener__Enabled: \"true\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentManagementListener__PublicPort: \"8080\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentManagementListener__Port: \"8081\"", configMap, StringComparison.Ordinal);
        Assert.Contains("name: management-http", apiDeployment, StringComparison.Ordinal);
        Assert.Contains("containerPort: 8081", apiDeployment, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(apiDeployment, @"(?m)^              port: management-http$").Count);
        Assert.Contains("name: management-http", workerDeployment, StringComparison.Ordinal);
        Assert.Contains("containerPort: 8081", workerDeployment, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(workerDeployment, @"(?m)^              port: management-http$").Count);
        Assert.DoesNotContain("targetPort: management-http", services, StringComparison.Ordinal);

        Assert.Contains("AgentOperatorListener__Enabled: \"true\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentOperatorListener__PublicPort: \"8080\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentOperatorListener__Port: \"8443\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentOperatorListener__TlsHandshakeTimeoutSeconds: \"5\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentOperatorListener__ServerCertificatePath: /var/run/secrets/coding-agent/operator-server/current/cert.pem", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentOperatorListener__ServerPrivateKeyPath: /var/run/secrets/coding-agent/operator-server/current/key.pem", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentOperatorListener__ClientCertificateAuthorityPath: /var/run/secrets/coding-agent/operator-server/current/ca.pem", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentOperatorListener__MaterialGenerationPath: /var/run/secrets/coding-agent/operator-server/current/generation", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentOperatorListener__ServerCertificateDnsName: coding-agent-operator.coding-agent-system.svc", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentOperatorListener__ReloadIntervalSeconds: \"5\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentOperatorListener__MaximumStaleDurationSeconds: \"120\"", configMap, StringComparison.Ordinal);
        Assert.Contains("AgentOperatorListener__ExpiryWarningSeconds: \"900\"", configMap, StringComparison.Ordinal);
        Assert.Contains("name: materialize-operator-server-tls", apiDeployment, StringComparison.Ordinal);
        Assert.Contains("restartPolicy: Always", apiDeployment, StringComparison.Ordinal);
        Assert.Contains("- /usr/local/libexec/materialize-operator-tls", apiDeployment, StringComparison.Ordinal);
        Assert.Contains("startupProbe:", apiDeployment, StringComparison.Ordinal);
        Assert.Contains("current/generation", apiDeployment, StringComparison.Ordinal);
        Assert.Contains("containerPort: 8443", apiDeployment, StringComparison.Ordinal);
        Assert.Contains("secretName: coding-agent-operator-server-tls", apiDeployment, StringComparison.Ordinal);
        Assert.DoesNotContain("secretName: coding-agent-operator-server-tls-v", apiDeployment, StringComparison.Ordinal);
        Assert.Contains("mountPath: /var/run/secrets/coding-agent/operator-server", apiDeployment, StringComparison.Ordinal);
        Assert.Contains("name: coding-agent-operator", services, StringComparison.Ordinal);
        Assert.Contains("targetPort: operator-https", services, StringComparison.Ordinal);
        Assert.Contains("appProtocol: https", services, StringComparison.Ordinal);
        var operatorSecret = Regex.Split(secretExample, @"(?m)^---\s*$")
            .Single(document => document.Contains(
                "name: coding-agent-operator-server-tls",
                StringComparison.Ordinal));
        Assert.DoesNotContain("immutable: true", operatorSecret, StringComparison.Ordinal);
        Assert.Contains("REPLACE_WITH_OPERATOR_CLIENT_CA_CERTIFICATE", operatorSecret, StringComparison.Ordinal);
        Assert.Contains("#!/bin/sh\nset -eu", operatorTlsMaterializer, StringComparison.Ordinal);
        Assert.Contains("readlink \"${SOURCE_DIRECTORY}/..data\"", operatorTlsMaterializer, StringComparison.Ordinal);
        Assert.Contains("install -m 0400 --", operatorTlsMaterializer, StringComparison.Ordinal);
        Assert.Contains("mv -Tf -- \"${temporary_link}\" \"${DESTINATION_DIRECTORY}/current\"", operatorTlsMaterializer, StringComparison.Ordinal);
        Assert.Contains("retaining the last-known-good generation", operatorTlsMaterializer, StringComparison.Ordinal);
        Assert.Contains("COPY --chown=0:0 tools/runtime/materialize-operator-tls.sh /usr/local/libexec/materialize-operator-tls", dockerfile, StringComparison.Ordinal);
        Assert.Contains("chmod 0555 /usr/local/libexec/materialize-operator-tls", dockerfile, StringComparison.Ordinal);
        Assert.Contains("EXPOSE 8080\nEXPOSE 8081\nEXPOSE 8443", dockerfile, StringComparison.Ordinal);
        Assert.Contains("validate_operator_listener_kubernetes_contract", staticContract, StringComparison.Ordinal);
        Assert.Contains("tools/runtime/materialize-operator-tls.sh", shellLint, StringComparison.Ordinal);
        Assert.Contains("--shell=sh", shellLint, StringComparison.Ordinal);

        Assert.Contains("readonly KUBERNETES_VERSION=\"1.36.0\"", gate, StringComparison.Ordinal);
        Assert.Contains("readonly KUBERNETES_SCHEMA_COMMIT=\"c8f4e61c63bc529749125ac566bccc6986e08d45\"", gate, StringComparison.Ordinal);
        Assert.Contains("readonly KUSTOMIZE_VERSION=\"5.8.1\"", gate, StringComparison.Ordinal);
        Assert.Contains("readonly KUBECONFORM_VERSION=\"0.8.0\"", gate, StringComparison.Ordinal);
        Assert.Contains("readonly KUBECONFORM_TIMEOUT_SECONDS=\"180\"", gate, StringComparison.Ordinal);
        Assert.Contains("run_bounded_process.py", gate, StringComparison.Ordinal);
        Assert.Contains("--timeout-seconds \"${KUBECONFORM_TIMEOUT_SECONDS}\"", gate, StringComparison.Ordinal);
        Assert.Contains("readonly KUBE_LINTER_VERSION=\"0.8.3\"", gate, StringComparison.Ordinal);
        Assert.Contains("sha256sum --check --status -", gate, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_KUBERNETES_TOOL_CACHE", gate, StringComparison.Ordinal);
        Assert.Contains("Using verified Kubernetes tool cache entry", gate, StringComparison.Ordinal);
        Assert.Contains("published Kubernetes tool cache entry failed SHA-256 verification", gate, StringComparison.Ordinal);
        Assert.Contains("--load-restrictor LoadRestrictionsRootOnly", gate, StringComparison.Ordinal);
        Assert.Contains("-strict", gate, StringComparison.Ordinal);
        Assert.Contains("--do-not-auto-add-defaults", gate, StringComparison.Ordinal);
        Assert.Contains("no-read-only-root-fs", gate, StringComparison.Ordinal);
        Assert.Contains("non-isolated-pod", gate, StringComparison.Ordinal);
        Assert.Contains("validate_kubernetes_production_contract.py", gate, StringComparison.Ordinal);
        Assert.Contains("validate_kubernetes_manifests.ps1", gate, StringComparison.Ordinal);
        Assert.Contains("verify_kubernetes_schema_bundle.py", gate, StringComparison.Ordinal);
        Assert.Contains("kubernetes-schema-bundle.json", gate, StringComparison.Ordinal);
        Assert.Contains("kubernetes-json-schema/v1.36.0-standalone-strict/{{.ResourceKind}}{{.KindSuffix}}.json", gate, StringComparison.Ordinal);
        Assert.DoesNotContain("raw.githubusercontent.com/yannh/kubernetes-json-schema", gate, StringComparison.Ordinal);
        Assert.Contains("MINGW*|MSYS*|CYGWIN*", gate, StringComparison.Ordinal);
        Assert.Contains("kubernetes_artifact_contract.py", gate, StringComparison.Ordinal);
        Assert.Contains("artifact_prepare_arguments=(", gate, StringComparison.Ordinal);
        Assert.Contains("artifact_contract_passed=\"true\"", gate, StringComparison.Ordinal);
        Assert.Contains("--reason gate-failed", gate, StringComparison.Ordinal);
        Assert.Contains("$KUBERNETES_VERSION = \"1.36.0\"", windowsGate, StringComparison.Ordinal);
        Assert.Contains("$KUSTOMIZE_WINDOWS_AMD64_SHA256 = \"8ec7f5e815e526d4622c06df0a7793d8cfb6eb1c74f816b46166097fef8b26c6\"", windowsGate, StringComparison.Ordinal);
        Assert.Contains("$KUBECONFORM_WINDOWS_AMD64_SHA256 = \"e3f56102bcf4f50b034a567e2482a1c5330799983ddd655952310211aef73d93\"", windowsGate, StringComparison.Ordinal);
        Assert.Contains("$KUBE_LINTER_WINDOWS_AMD64_SHA256 = \"8b0ccf51f18ab786fdcdede55046afc701a75c75122e046a2f0d3244bc91274a\"", windowsGate, StringComparison.Ordinal);
        Assert.Contains("Get-FileHash", windowsGate, StringComparison.Ordinal);
        Assert.Contains("$KUBECONFORM_TIMEOUT_SECONDS = \"180\"", windowsGate, StringComparison.Ordinal);
        Assert.Contains("run_bounded_process.py", windowsGate, StringComparison.Ordinal);
        Assert.Contains("\"--timeout-seconds\", $KUBECONFORM_TIMEOUT_SECONDS", windowsGate, StringComparison.Ordinal);
        Assert.Contains("bounded kubeconform strict schema validation", windowsGate, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_KUBERNETES_TOOL_CACHE", windowsGate, StringComparison.Ordinal);
        Assert.Contains("Using verified Kubernetes tool cache entry", windowsGate, StringComparison.Ordinal);
        Assert.Contains("published Kubernetes tool cache entry failed SHA-256 verification", windowsGate, StringComparison.Ordinal);
        Assert.Contains("$cacheDirectory = Split-Path -Parent $CachePath", windowsGate, StringComparison.Ordinal);
        Assert.Contains("$cacheTemporaryPath = Join-Path $cacheDirectory (\".\" + [guid]::NewGuid().ToString(\"N\") + \".tmp\")", windowsGate, StringComparison.Ordinal);
        Assert.DoesNotContain("$cacheTemporaryPath = $CachePath + \".\"", windowsGate, StringComparison.Ordinal);
        Assert.Contains("LoadRestrictionsRootOnly", windowsGate, StringComparison.Ordinal);
        Assert.Contains("verify_kubernetes_schema_bundle.py", windowsGate, StringComparison.Ordinal);
        Assert.Contains("kubernetes-schema-bundle.json", windowsGate, StringComparison.Ordinal);
        Assert.Contains("v1.36.0-standalone-strict", windowsGate, StringComparison.Ordinal);
        Assert.Contains("{{.ResourceKind}}{{.KindSuffix}}.json", windowsGate, StringComparison.Ordinal);
        Assert.DoesNotContain("raw.githubusercontent.com/yannh/kubernetes-json-schema", windowsGate, StringComparison.Ordinal);
        Assert.Contains("refusing unsafe temporary directory", windowsGate, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("kubernetes_artifact_contract.py", windowsGate, StringComparison.Ordinal);
        Assert.Contains("$artifactPrepareArguments = @(", windowsGate, StringComparison.Ordinal);
        Assert.Contains("$artifactContractPassed = $true", windowsGate, StringComparison.Ordinal);
        Assert.Contains("\"--reason\", \"gate-failed\"", windowsGate, StringComparison.Ordinal);
        Assert.Contains("SOURCE_COMMIT = \"c8f4e61c63bc529749125ac566bccc6986e08d45\"", schemaBundleVerifier, StringComparison.Ordinal);
        Assert.Contains("KUBERNETES_VERSION = \"1.36.0\"", schemaBundleVerifier, StringComparison.Ordinal);
        Assert.Contains("MANIFEST_SHA256 = \"550b7bae217330e93e0398fc9ca452b200d3aa906b69038ac005a55256e0eba2\"", schemaBundleVerifier, StringComparison.Ordinal);
        Assert.Contains("README_SHA256 = \"b89216e3d08b624ae29206b737525d43a1f37c6704c35e14d800b792f70269d3\"", schemaBundleVerifier, StringComparison.Ordinal);
        Assert.Contains("(\"priorityclass-scheduling-v1.json\", 17058, \"614e8878ac82099cccc0c55e90f487c09ced6057954cb1c5189f6cccc5799451\")", schemaBundleVerifier, StringComparison.Ordinal);
        Assert.Contains("coding-agent-kubernetes-json-schema-bundle-verification/v1", schemaBundleVerifier, StringComparison.Ordinal);
        Assert.Contains("has_reparse_point", schemaBundleVerifier, StringComparison.Ordinal);
        Assert.Contains("reject_duplicate_pairs", schemaBundleVerifier, StringComparison.Ordinal);
        Assert.Contains("coding-agent-kubernetes-gate-artifacts/v1", artifactContract, StringComparison.Ordinal);
        Assert.Contains("frozenset({\"failed\", \"passed\"})", artifactContract, StringComparison.Ordinal);
        foreach (var commandName in new[] { "prepare", "complete", "fail", "verify" })
        {
            Assert.Contains($"add_parser(\"{commandName}\"", artifactContract, StringComparison.Ordinal);
        }
        Assert.Contains("finalize_parser = subparsers.add_parser(", artifactContract, StringComparison.Ordinal);
        Assert.Contains("\"finalize\"", artifactContract, StringComparison.Ordinal);
        Assert.Contains("metadata_has_reparse_point", artifactContract, StringComparison.Ordinal);
        Assert.Contains("metadata.st_nlink != 1", artifactContract, StringComparison.Ordinal);
        Assert.Contains("hashlib.sha256(payload).hexdigest()", artifactContract, StringComparison.Ordinal);
        Assert.Contains("length and SHA-256 bindings", artifactContract, StringComparison.Ordinal);
        Assert.Contains("a passed Kubernetes artifact attempt cannot be downgraded to failed", artifactContract, StringComparison.Ordinal);
        Assert.Contains("coding-agent-kubernetes-cluster-admission-artifacts/v1", clusterArtifactContract, StringComparison.Ordinal);
        Assert.Contains("artifacts/kubernetes-cluster-admission", clusterArtifactContract, StringComparison.Ordinal);
        Assert.Contains("KIND_LOG_DIRECTORY_NAME = \"kind-logs\"", clusterArtifactContract, StringComparison.Ordinal);
        Assert.Contains("frozenset({\"failed\", \"passed\"})", clusterArtifactContract, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(clusterArtifactContract, "metadata.st_nlink != 1", RegexOptions.CultureInvariant).Count);
        Assert.Contains("hashlib.sha256(payload).hexdigest()", clusterArtifactContract, StringComparison.Ordinal);
        Assert.Contains("requires at least one kind diagnostic log file", clusterArtifactContract, StringComparison.Ordinal);
        Assert.Contains("workflow-finalization", clusterArtifactContract, StringComparison.Ordinal);
        foreach (var commandName in new[] { "prepare", "complete", "fail", "verify" })
        {
            Assert.Contains($"add_parser(\"{commandName}\"", clusterArtifactContract, StringComparison.Ordinal);
        }
        Assert.Contains("finalize_parser = subparsers.add_parser(", clusterArtifactContract, StringComparison.Ordinal);
        Assert.Contains("CODING_AGENT_KUBERNETES_CLUSTER_ADMISSION_ARTIFACT_ATTEMPT_ID", clusterGate, StringComparison.Ordinal);
        Assert.Contains("trap 'cleanup \"$?\"' EXIT", clusterGate, StringComparison.Ordinal);
        Assert.Contains("trap 'handle_signal 129' HUP", clusterGate, StringComparison.Ordinal);
        Assert.Contains("trap 'handle_signal 130' INT", clusterGate, StringComparison.Ordinal);
        Assert.Contains("trap 'handle_signal 143' TERM", clusterGate, StringComparison.Ordinal);
        Assert.Contains("kind-pre-cleanup-clusters.stdout.txt", clusterGate, StringComparison.Ordinal);
        Assert.Contains("kind-post-cleanup-clusters.stdout.txt", clusterGate, StringComparison.Ordinal);
        Assert.Contains("cluster-cleanup-evidence.json", clusterGate, StringComparison.Ordinal);
        Assert.Contains("coding-agent-kubernetes-cluster-admission/v3", clusterGate, StringComparison.Ordinal);
        Assert.Contains("artifactAttemptId", clusterGate, StringComparison.Ordinal);
        Assert.Contains("kubernetes_cluster_admission_artifact_contract.py\" complete", clusterGate, StringComparison.Ordinal);
        Assert.Contains("kubernetes_cluster_admission_artifact_contract.py\" fail", clusterGate, StringComparison.Ordinal);
        Assert.Contains("MAX_TIMEOUT_SECONDS = 3600.0", boundedProcessRunner, StringComparison.Ordinal);
        Assert.Contains("TIMEOUT_EXIT_CODE = 124", boundedProcessRunner, StringComparison.Ordinal);
        Assert.Contains("MAX_OUTPUT_BYTES = 4 * 1024 * 1024", boundedProcessRunner, StringComparison.Ordinal);
        Assert.Contains("CAPTURE_FAILURE_EXIT_CODE = 125", boundedProcessRunner, StringComparison.Ordinal);
        Assert.Contains("completed = run_bounded(", boundedProcessRunner, StringComparison.Ordinal);
        Assert.Contains("executable=resolve_native_executable(command[0])", boundedProcessRunner, StringComparison.Ordinal);
        Assert.Contains("timeout=timeout_seconds", boundedProcessRunner, StringComparison.Ordinal);
        Assert.Contains("maximum=MAX_OUTPUT_BYTES", boundedProcessRunner, StringComparison.Ordinal);
        Assert.Contains("return CAPTURE_FAILURE_EXIT_CODE", boundedProcessRunner, StringComparison.Ordinal);
        Assert.Contains("write_captured(completed.stdout, completed.stderr)", boundedProcessRunner, StringComparison.Ordinal);
        Assert.Contains("CLEANUP_TIMEOUT_SECONDS = 5.0", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("await asyncio.wait_for(loop.subprocess_exec(", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("stdin=subprocess.DEVNULL", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("shell=False, executable=executable", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("len(data) > self.maximum - len(self.buffers[fd])", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("buffer.clear()", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("self.exited.done() and not self.open_pipes and not self.done.done()", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("deadline = loop.time() + timeout", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("max(0, deadline - loop.time())", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("completed = subprocess.CompletedProcess(", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("if loop.time() >= deadline:\n            raise BoundedProcessError(FailureReason.TIMEOUT) from None\n        return completed", boundedProcessCapture.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("transport.close()", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("cleanup_deadline = loop.time() + CLEANUP_TIMEOUT_SECONDS", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("await asyncio.wait_for(asyncio.shield(capture.exited),", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("max(0, cleanup_deadline - loop.time()))", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("if loop.time() >= cleanup_deadline:", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("raise BoundedProcessError(FailureReason.CLEANUP) from None", boundedProcessCapture, StringComparison.Ordinal);
        Assert.Contains("validate_bounded_native_process_contract(", staticContract, StringComparison.Ordinal);
        Assert.Contains("sources[\"bounded_process_runner\"], sources[\"bounded_process_capture\"]", staticContract, StringComparison.Ordinal);
        Assert.Contains("KUBERNETES_VERSION = \"1.36.0\"", staticContract, StringComparison.Ordinal);
        Assert.Contains("tools/ci/validate_kubernetes_manifests.sh", shellLint, StringComparison.Ordinal);

        const string command = "run: bash tools/ci/validate_kubernetes_manifests.sh .";
        const string clusterCommand = "run: bash tools/ci/validate_kubernetes_cluster_admission.sh .";
        const string toolCacheAction = "actions/cache@27d5ce7f107fe9357f9df03efb73ab90386fccae";
        const string uploadArtifactAction = "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a";
        const string toolCacheEnvironment = "CODING_AGENT_KUBERNETES_TOOL_CACHE";
        const string artifactAttemptEnvironment = "CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID";
        const string artifactAttemptBinding = "CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID: ${{ github.run_id }}-${{ github.run_attempt }}-${{ github.job }}";
        const string artifactFinalizer = "python3 tools/ci/kubernetes_artifact_contract.py finalize";
        const string artifactUploadName = "Upload verified Kubernetes manifest evidence";
        const string artifactUploadCondition = "if: always() && steps.kubernetes_artifact_upload_contract.outcome == 'success'";
        const string clusterArtifactAttemptEnvironment = "CODING_AGENT_KUBERNETES_CLUSTER_ADMISSION_ARTIFACT_ATTEMPT_ID";
        const string clusterArtifactAttemptBinding = "CODING_AGENT_KUBERNETES_CLUSTER_ADMISSION_ARTIFACT_ATTEMPT_ID: ${{ github.run_id }}-${{ github.run_attempt }}-${{ github.job }}-cluster-admission";
        const string clusterArtifactFinalizer = "python3 tools/ci/kubernetes_cluster_admission_artifact_contract.py finalize";
        const string clusterArtifactUploadName = "Upload verified Kubernetes cluster admission evidence";
        const string clusterArtifactUploadCondition = "if: always() && steps.kubernetes_cluster_admission_artifact_upload_contract.outcome == 'success'";
        Assert.Contains(command, productionCi, StringComparison.Ordinal);
        Assert.Contains(command, releaseQualityGate, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(productionCi, Regex.Escape(toolCacheAction), RegexOptions.CultureInvariant));
        Assert.Empty(Regex.Matches(releaseQualityGate, Regex.Escape(toolCacheAction), RegexOptions.CultureInvariant));
        Assert.DoesNotContain(toolCacheAction, releaseQualityGate, StringComparison.Ordinal);
        Assert.Equal(9, Regex.Matches(productionCi, Regex.Escape(uploadArtifactAction), RegexOptions.CultureInvariant).Count);
        Assert.Equal(3, Regex.Matches(releaseQualityGate, Regex.Escape(uploadArtifactAction), RegexOptions.CultureInvariant).Count);
        Assert.Single(Regex.Matches(productionCi, toolCacheEnvironment, RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(releaseQualityGate, toolCacheEnvironment, RegexOptions.CultureInvariant));
        Assert.Equal(3, Regex.Matches(productionCi, artifactAttemptEnvironment, RegexOptions.CultureInvariant).Count);
        Assert.Equal(3, Regex.Matches(releaseQualityGate, artifactAttemptEnvironment, RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(productionCi, Regex.Escape(artifactAttemptBinding), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(releaseQualityGate, Regex.Escape(artifactAttemptBinding), RegexOptions.CultureInvariant).Count);
        Assert.Equal(3, Regex.Matches(productionCi, clusterArtifactAttemptEnvironment, RegexOptions.CultureInvariant).Count);
        Assert.Equal(3, Regex.Matches(releaseQualityGate, clusterArtifactAttemptEnvironment, RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(productionCi, Regex.Escape(clusterArtifactAttemptBinding), RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(releaseQualityGate, Regex.Escape(clusterArtifactAttemptBinding), RegexOptions.CultureInvariant).Count);
        Assert.Single(Regex.Matches(productionCi, Regex.Escape(artifactFinalizer), RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(releaseQualityGate, Regex.Escape(artifactFinalizer), RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(productionCi, Regex.Escape(clusterArtifactFinalizer), RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(releaseQualityGate, Regex.Escape(clusterArtifactFinalizer), RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(productionCi, Regex.Escape(artifactUploadCondition), RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(releaseQualityGate, Regex.Escape(artifactUploadCondition), RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(productionCi, Regex.Escape(clusterArtifactUploadCondition), RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(releaseQualityGate, Regex.Escape(clusterArtifactUploadCondition), RegexOptions.CultureInvariant));
        Assert.Equal(9, Regex.Matches(productionCi, "if-no-files-found: error", RegexOptions.CultureInvariant).Count);
        Assert.Equal(3, Regex.Matches(releaseQualityGate, "if-no-files-found: error", RegexOptions.CultureInvariant).Count);
        Assert.Equal(9, Regex.Matches(productionCi, "include-hidden-files: false", RegexOptions.CultureInvariant).Count);
        Assert.Equal(3, Regex.Matches(releaseQualityGate, "include-hidden-files: false", RegexOptions.CultureInvariant).Count);
        Assert.Equal(9, Regex.Matches(productionCi, "overwrite: false", RegexOptions.CultureInvariant).Count);
        Assert.Equal(3, Regex.Matches(releaseQualityGate, "overwrite: false", RegexOptions.CultureInvariant).Count);
        Assert.Contains("continue-on-error: true", productionCi, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error: true", releaseQualityGate, StringComparison.Ordinal);
        AssertAppearsBefore(productionCi, "run: bash tools/ci/lint_shell_scripts.sh .", toolCacheAction);
        AssertAppearsBefore(releaseQualityGate, "run: bash tools/ci/lint_shell_scripts.sh .", toolCacheEnvironment);
        AssertAppearsBefore(productionCi, toolCacheAction, command);
        AssertAppearsBefore(releaseQualityGate, toolCacheEnvironment, command);
        AssertAppearsBefore(productionCi, command, artifactFinalizer);
        AssertAppearsBefore(releaseQualityGate, command, artifactFinalizer);
        AssertAppearsBefore(productionCi, artifactFinalizer, clusterCommand);
        AssertAppearsBefore(releaseQualityGate, artifactFinalizer, clusterCommand);
        AssertAppearsBefore(productionCi, clusterCommand, clusterArtifactFinalizer);
        AssertAppearsBefore(releaseQualityGate, clusterCommand, clusterArtifactFinalizer);
        AssertAppearsBefore(productionCi, clusterArtifactFinalizer, clusterArtifactUploadName);
        AssertAppearsBefore(releaseQualityGate, clusterArtifactFinalizer, clusterArtifactUploadName);
        AssertAppearsBefore(productionCi, artifactFinalizer, artifactUploadName);
        AssertAppearsBefore(releaseQualityGate, artifactFinalizer, artifactUploadName);
        Assert.Contains("production-ci-kubernetes-cluster-admission-evidence-${{ github.run_id }}-${{ github.run_attempt }}", productionCi, StringComparison.Ordinal);
        Assert.Contains("release-quality-kubernetes-cluster-admission-evidence-${{ github.run_id }}-${{ github.run_attempt }}", releaseQualityGate, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(productionCi, "artifacts/kubernetes-cluster-admission/", RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(releaseQualityGate, "artifacts/kubernetes-cluster-admission/", RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(productionCi, "artifacts/kubernetes/", RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(releaseQualityGate, "artifacts/kubernetes/", RegexOptions.CultureInvariant));
    }

    [Fact]
    public void DockerAcceptanceEvidence_BindsPushedDigestRuntimeBoundaryAndBothVolumeClasses()
    {
        var validator = ReadRepositoryFile("tools", "ci", "validate_docker_acceptance.py");
        var leakAudit = ReadRepositoryFile("tools", "ci", "audit_docker_acceptance_leaks.py");
        var expectedTests = ReadRepositoryFile("tests", "docker-acceptance-tests.txt");

        Assert.Contains("coding-agent-docker-acceptance-evidence/v4", validator, StringComparison.Ordinal);
        Assert.Contains("coding-agent-docker-sandbox-runtime-evidence/v1", validator, StringComparison.Ordinal);
        Assert.Contains("coding-agent-sandbox-runtime-probe/v1", validator, StringComparison.Ordinal);
        Assert.Contains("Expected Docker image must be an immutable local sha256 image ID.", validator, StringComparison.Ordinal);
        Assert.Contains("if image_id != expected_image_id:", validator, StringComparison.Ordinal);
        Assert.Contains("expected_reference not in repo_digests", validator, StringComparison.Ordinal);
        Assert.Contains("RepoDigests", validator, StringComparison.Ordinal);
        Assert.Contains("object_pairs_hook=reject_duplicate_pairs", validator, StringComparison.Ordinal);
        Assert.Contains("Runtime probe failedChecks must be an empty array.", validator, StringComparison.Ordinal);
        Assert.Contains("\"runtimeProbe\": input_identity(runtime_raw)", validator, StringComparison.Ordinal);
        Assert.Contains("\"imageIdVerified\": True", validator, StringComparison.Ordinal);
        Assert.Contains("\"validationPassed\": False", validator, StringComparison.Ordinal);
        Assert.Contains("summary[\"validationPassed\"] = True", validator, StringComparison.Ordinal);
        Assert.Contains(
            "DockerDurableCommandLifecycleTests.SandboxRuntimeProbe_EnforcesEffectiveChildBoundary",
            expectedTests,
            StringComparison.Ordinal);

        Assert.Contains("coding-agent-docker-acceptance-evidence/v4", leakAudit, StringComparison.Ordinal);
        Assert.Contains("isinstance(evidence.get(\"validationPassed\"), bool)", leakAudit, StringComparison.Ordinal);
        Assert.Contains("object_pairs_hook=reject_duplicate_pairs", leakAudit, StringComparison.Ordinal);
        Assert.Contains("codingagent-cache-{resource_token}-", leakAudit, StringComparison.Ordinal);
        Assert.Contains("codingagent-result-{resource_token}-", leakAudit, StringComparison.Ordinal);
        Assert.Contains("\"cacheVolumes\": []", leakAudit, StringComparison.Ordinal);
        Assert.Contains("\"resultVolumes\": []", leakAudit, StringComparison.Ordinal);
        Assert.Contains("cacheVolumes={len(cache_volumes)}", leakAudit, StringComparison.Ordinal);
        Assert.Contains("resultVolumes={len(result_volumes)}", leakAudit, StringComparison.Ordinal);
    }

    [Fact]
    public void EvaluationGate_RequiresContentAddressedFixtureRegistryAndEvidenceV2()
    {
        var contract = ReadRepositoryFile("src", "CodingAgent.Application", "Evaluation", "AgentEvaluationGate.cs");
        var fixtureContract = ReadRepositoryFile("src", "CodingAgent.Application", "Evaluation", "AgentEvaluationFixtureRegistry.cs");
        var command = ReadRepositoryFile("tools", "CodingAgent.Evaluation", "EvaluationCommand.cs");
        var verifier = ReadRepositoryFile("tools", "CodingAgent.Evaluation", "EvaluationFixtureRegistryVerifier.cs");
        var evidencePublisher = ReadRepositoryFile("tools", "CodingAgent.Evaluation", "EvaluationEvidencePublisher.cs");
        var registryPublisher = ReadRepositoryFile("tools", "CodingAgent.Evaluation", "EvaluationFixtureRegistryPublisher.cs");
        var artifactPublisher = ReadRepositoryFile("tools", "CodingAgent.Evaluation", "EvaluationArtifactPublisher.cs");
        var documentation = string.Join(
            Environment.NewLine,
            ReadRepositoryFile("README.md"),
            ReadRepositoryFile("docs", "agent-evaluation-gate.md"),
            ReadRepositoryFile("docs", "production-deployment.md"),
            ReadRepositoryFile("docs", "operations-runbook.md"),
            ReadRepositoryFile("docs", "github-agent-comparison.md"),
            ReadRepositoryFile("docs", "production-agent-reference-review.md"));

        Assert.Contains("coding-agent-evaluation-evidence/v2", contract, StringComparison.Ordinal);
        Assert.Contains("coding-agent-evaluation-fixture-registry/v1", fixtureContract, StringComparison.Ordinal);
        Assert.Contains("coding-agent-evaluation-fixture-set/v1", fixtureContract, StringComparison.Ordinal);
        Assert.Contains("--fixture-root", command, StringComparison.Ordinal);
        Assert.Contains("--fixture-registry", command, StringComparison.Ordinal);
        Assert.Contains("publish-registry", command, StringComparison.Ordinal);
        Assert.Contains("--registry-id", command, StringComparison.Ordinal);
        Assert.Contains("--registry-version", command, StringComparison.Ordinal);
        Assert.Contains("--suite-id", command, StringComparison.Ordinal);
        Assert.Contains("--suite-version", command, StringComparison.Ordinal);
        Assert.Contains("may only be specified once", command, StringComparison.Ordinal);
        Assert.Contains("ReadStableFileAsync", verifier, StringComparison.Ordinal);
        Assert.Contains("Fixture root file set changed during verification", verifier, StringComparison.Ordinal);
        Assert.Contains("Fixture file changed after stable verification", verifier, StringComparison.Ordinal);
        Assert.Contains("InspectStableDirectory(root, \"Fixture root\")", verifier, StringComparison.Ordinal);
        Assert.Contains("string operation = \"verification\"", verifier, StringComparison.Ordinal);
        Assert.Contains("Fixture root directory identity changed during {operation}", verifier, StringComparison.Ordinal);
        Assert.True(
            Regex.Matches(
                verifier,
                Regex.Escape("EnsureStableFixtureRoot(root, rootIdentity);"),
                RegexOptions.CultureInvariant).Count >= 8,
            "The fixture-root native identity must be rechecked around registry, enumeration, and file verification passes.");
        Assert.Contains("EvaluationFixtureRegistryVerifier.ReadStableFileAsync", command, StringComparison.Ordinal);
        Assert.Contains("EnsureExactJobFileSet", command, StringComparison.Ordinal);
        Assert.Contains("Job input file set changed during verification", command, StringComparison.Ordinal);
        Assert.Contains("Job file changed after stable verification", command, StringComparison.Ordinal);
        Assert.Contains("InspectStableDirectory(jobRootPath, \"Job input directory\")", command, StringComparison.Ordinal);
        Assert.Contains("Job input directory identity changed during verification", command, StringComparison.Ordinal);
        Assert.True(
            Regex.Matches(
                command,
                Regex.Escape("EnsureStableJobRoot(jobRootPath, jobRoot);"),
                RegexOptions.CultureInvariant).Count >= 8,
            "The Job root native identity must be rechecked around enumeration and file verification passes.");
        Assert.Contains("Evaluation suite changed after stable verification", command, StringComparison.Ordinal);
        Assert.Contains("EvaluationEvidencePublisher.ValidateDestination", command, StringComparison.Ordinal);
        Assert.Contains("Encoding.UTF8.GetBytes(evidenceJson + \"\\n\")", command, StringComparison.Ordinal);
        Assert.Contains("InspectStableDirectory", verifier, StringComparison.Ordinal);
        Assert.Contains("EvaluationArtifactPublisher.PublishAsync", evidencePublisher, StringComparison.Ordinal);
        Assert.Contains("EvaluationArtifactPublisher.PublishAsync", registryPublisher, StringComparison.Ordinal);
        Assert.Contains("InspectFixtureRoot", registryPublisher, StringComparison.Ordinal);
        Assert.Contains("EnumerateExactFixtureSet", registryPublisher, StringComparison.Ordinal);
        Assert.Contains("ReadStableFileAsync", registryPublisher, StringComparison.Ordinal);
        Assert.Contains("ReadFilePassAsync", registryPublisher, StringComparison.Ordinal);
        Assert.True(
            Regex.Matches(
                registryPublisher,
                Regex.Escape("EnsureFixtureSnapshotAsync("),
                RegexOptions.CultureInvariant).Count >= 4,
            "Registry publication must recheck exact fixture bytes before staging, before no-replace publication, and after publication.");
        Assert.Contains("FileMode.CreateNew", artifactPublisher, StringComparison.Ordinal);
        Assert.Contains("FileOptions.Asynchronous | FileOptions.WriteThrough", artifactPublisher, StringComparison.Ordinal);
        Assert.Contains("Flush(flushToDisk: true)", artifactPublisher, StringComparison.Ordinal);
        Assert.Contains("File.Move(temporary, output, overwrite: false)", artifactPublisher, StringComparison.Ordinal);
        Assert.Contains("each attempt must use a unique output path", artifactPublisher, StringComparison.Ordinal);
        Assert.Contains("publication never overwrites artifacts", artifactPublisher, StringComparison.Ordinal);
        Assert.DoesNotContain("overwrite: true", artifactPublisher, StringComparison.Ordinal);

        Assert.DoesNotContain("coding-agent-evaluation-evidence/v1", documentation, StringComparison.Ordinal);
        Assert.Contains("coding-agent-evaluation-evidence/v2", documentation, StringComparison.Ordinal);
        Assert.Contains("--fixture-root", documentation, StringComparison.Ordinal);
        Assert.Contains("--fixture-registry", documentation, StringComparison.Ordinal);
        Assert.Contains("macOS 当前明确 fail closed", documentation, StringComparison.Ordinal);
        Assert.Contains("attempt-unique", documentation, StringComparison.Ordinal);
        Assert.Contains("never-overwrite", documentation, StringComparison.Ordinal);
        Assert.Contains("Job-root native identity", documentation, StringComparison.Ordinal);
        Assert.Contains("Fixture-root native identity", documentation, StringComparison.Ordinal);
        Assert.Contains("不是签名", documentation, StringComparison.Ordinal);
    }

    [Fact]
    public void ProtectedEvaluationFixtureRegistryPublisher_IsFailClosedAndAttested()
    {
        var workflow = ReadWorkflow("publish-evaluation-fixture-registry.yml");
        var validator = ReadRepositoryFile("tools", "ci", "evaluation_fixture_registry_publication.py");
        var validatorTests = ReadRepositoryFile(
            "tools",
            "ci",
            "tests",
            "test_evaluation_fixture_registry_publication.py");
        var readme = ReadRepositoryFile("README.md");
        var evaluationGuide = ReadRepositoryFile("docs", "agent-evaluation-gate.md");
        var deploymentGuide = ReadRepositoryFile("docs", "production-deployment.md");
        var operationsGuide = ReadRepositoryFile("docs", "operations-runbook.md");
        var comparison = ReadRepositoryFile("docs", "github-agent-comparison.md");
        var referenceReview = ReadRepositoryFile("docs", "production-agent-reference-review.md");
        var preflight = ReadJob(workflow, "preflight");
        var publish = ReadJob(workflow, "publish");
        var restore = ReadStep(preflight, "Restore locked dependency graph");
        var audit = ReadStep(preflight, "Audit NuGet vulnerabilities");
        var extractionTests = ReadStep(preflight, "Run fixture archive extraction policy and mutation tests");
        var tests = ReadStep(preflight, "Run exact evaluation publisher and custody tests");
        var publisherUpload = ReadStep(preflight, "Upload attempt-bound publisher bundle");
        var publisherDownload = ReadStep(publish, "Download preflight publisher bundle by immutable ID");
        var publisherVerify = ReadStep(publish, "Verify complete publisher bundle before execution");
        var dispatchBindings = ReadStep(publish, "Validate reviewed source dispatch bindings");
        var metadata = ReadStep(publish, "Fetch immutable source artifact and workflow metadata");
        var sourceValidation = ReadStep(publish, "Validate source artifact provenance before downloading fixture bytes");
        var fixtureDownload = ReadStep(publish, "Download provenance-verified fixture archive into quarantine by immutable ID");
        var safeExtraction = ReadStep(publish, "Safely extract provenance-verified fixture archive");
        var registryPublication = ReadStep(publish, "Publish deterministic registry from the complete downloaded fixture root");
        var prepare = ReadStep(publish, "Prepare canonical publication predicate and subject manifest");
        var attest = ReadStep(publish, "Generate registry artifact attestation");
        var finalize = ReadStep(publish, "Finalize and structurally verify attested registry publication");
        var cryptographicVerify = ReadStep(publish, "Cryptographically verify exact GitHub attestation identity");
        var finalUpload = ReadStep(publish, "Upload attested evaluation fixture registry publication");

        Assert.Contains("on:\n  workflow_dispatch:\n", workflow, StringComparison.Ordinal);
        Assert.Matches(@"(?m)^permissions:\n(?:  # .+\n)?  contents: none(?: # .+)?$", workflow);
        Assert.DoesNotContain("permissions: {}", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("pull_request:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("pull_request_target:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("push:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("schedule:", workflow, StringComparison.Ordinal);
        foreach (var input in new[]
                 {
                     "source_run_id",
                     "source_run_attempt",
                     "source_artifact_id",
                     "source_artifact_name",
                     "source_artifact_digest",
                     "source_commit_sha",
                     "source_workflow_path",
                     "source_workflow_sha256",
                     "registry_id",
                     "registry_version",
                     "suite_id",
                     "suite_version"
                 })
        {
            Assert.Contains($"      {input}:\n", workflow, StringComparison.Ordinal);
        }

        Assert.Contains("runs-on: ubuntu-24.04", preflight, StringComparison.Ordinal);
        Assert.Contains("runs-on: ubuntu-24.04", publish, StringComparison.Ordinal);
        Assert.Contains("[[ \"${GITHUB_REF}\" == \"refs/heads/${DEFAULT_BRANCH}\" ]]", preflight, StringComparison.Ordinal);
        Assert.Contains("[[ \"${REF_PROTECTED}\" == \"true\" ]]", preflight, StringComparison.Ordinal);
        Assert.Contains("[[ \"${WORKFLOW_SHA}\" == \"${GITHUB_SHA}\" ]]", preflight, StringComparison.Ordinal);
        Assert.Contains("[[ \"${RUNNER_ENVIRONMENT}\" == \"github-hosted\" ]]", preflight, StringComparison.Ordinal);
        Assert.Contains("[[ \"${RUNNER_OS}\" == \"Linux\" ]]", preflight, StringComparison.Ordinal);
        Assert.Contains("[[ \"${RUNNER_ARCH}\" == \"X64\" ]]", preflight, StringComparison.Ordinal);
        Assert.Contains("environment:\n      name: production-evaluation-registry-publisher", publish, StringComparison.Ordinal);
        Assert.Contains("if: needs.preflight.result == 'success'", publish, StringComparison.Ordinal);
        Assert.Contains("actions: read", publish, StringComparison.Ordinal);
        Assert.Contains("attestations: write", publish, StringComparison.Ordinal);
        Assert.Contains("contents: read", publish, StringComparison.Ordinal);
        Assert.Contains("id-token: write", publish, StringComparison.Ordinal);

        Assert.Contains("actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1", workflow, StringComparison.Ordinal);
        Assert.Contains("actions/setup-dotnet@a98b56852c35b8e3190ac28c8c2271da59106c68", workflow, StringComparison.Ordinal);
        Assert.Contains("actions/download-artifact@3e5f45b2cfb9172054b4087a40e8e0b5a5461e7c", workflow, StringComparison.Ordinal);
        Assert.Contains("actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a", workflow, StringComparison.Ordinal);
        Assert.Contains("actions/attest@1e69f48acb82d1966a394da916b4c1698aa569d6", workflow, StringComparison.Ordinal);

        Assert.Contains("python3 tools/ci/validate_nuget_restore_boundary.py .", preflight, StringComparison.Ordinal);
        Assert.Contains("dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode", restore, StringComparison.Ordinal);
        Assert.Contains("dotnet list CodingAgent.slnx package --vulnerable --include-transitive --format json", audit, StringComparison.Ordinal);
        Assert.Contains("raise SystemExit(\"NuGet vulnerability gate failed.\")", audit, StringComparison.Ordinal);
        Assert.Contains("python3 -m unittest tools.ci.tests.test_evaluation_fixture_registry_publication -v", extractionTests, StringComparison.Ordinal);
        Assert.Contains("tests/CodingAgent.IntegrationTests/CodingAgent.IntegrationTests.csproj", tests, StringComparison.Ordinal);
        Assert.Contains("--configuration Release", tests, StringComparison.Ordinal);
        Assert.Contains("--no-build", tests, StringComparison.Ordinal);
        Assert.Contains("--no-restore", tests, StringComparison.Ordinal);
        Assert.Contains("--filter \"FullyQualifiedName~EvaluationCommandTests\"", tests, StringComparison.Ordinal);
        Assert.Contains("--logger \"trx;LogFileName=evaluation-command-tests.trx\"", tests, StringComparison.Ordinal);

        Assert.Contains("evaluation-registry-publisher-${{ github.sha }}-${{ github.run_id }}-${{ github.run_attempt }}", publisherUpload, StringComparison.Ordinal);
        Assert.Contains("artifact-ids: ${{ needs.preflight.outputs.publisher_artifact_id }}", publisherDownload, StringComparison.Ordinal);
        Assert.Contains("digest-mismatch: error", publisherDownload, StringComparison.Ordinal);
        Assert.Contains("verify-publisher-bundle", publisherVerify, StringComparison.Ordinal);
        Assert.Contains("--expected-manifest-sha256", publisherVerify, StringComparison.Ordinal);
        Assert.Contains("[[ \"${SOURCE_RUN_ATTEMPT}\" =~ ^[1-9][0-9]*$ ]]", dispatchBindings, StringComparison.Ordinal);
        Assert.Contains("[[ \"${SOURCE_ARTIFACT_NAME}\" =~ ^[A-Za-z0-9][A-Za-z0-9._-]{0,255}$ ]]", dispatchBindings, StringComparison.Ordinal);
        Assert.Contains("[[ \"${SOURCE_WORKFLOW_SHA256}\" =~ ^sha256:[0-9a-f]{64}$ ]]", dispatchBindings, StringComparison.Ordinal);
        Assert.Contains("artifact-ids: ${{ inputs.source_artifact_id }}", fixtureDownload, StringComparison.Ordinal);
        Assert.Contains("repository: ${{ github.repository }}", fixtureDownload, StringComparison.Ordinal);
        Assert.Contains("run-id: ${{ inputs.source_run_id }}", fixtureDownload, StringComparison.Ordinal);
        Assert.Contains("path: artifacts/evaluation-fixture-source-quarantine", fixtureDownload, StringComparison.Ordinal);
        Assert.Contains("skip-decompress: true", fixtureDownload, StringComparison.Ordinal);
        Assert.Contains("digest-mismatch: error", fixtureDownload, StringComparison.Ordinal);
        Assert.Contains("umask 077", safeExtraction, StringComparison.Ordinal);
        Assert.Contains("install -d -m 0700 artifacts", safeExtraction, StringComparison.Ordinal);
        Assert.Contains("extract-source-archive", safeExtraction, StringComparison.Ordinal);
        Assert.Contains("--require-fd-relative", safeExtraction, StringComparison.Ordinal);

        Assert.Contains("/actions/artifacts/${SOURCE_ARTIFACT_ID}", metadata, StringComparison.Ordinal);
        Assert.Contains("/actions/runs/${SOURCE_RUN_ID}", metadata, StringComparison.Ordinal);
        Assert.Contains("validate-source", sourceValidation, StringComparison.Ordinal);
        Assert.Contains("--source-run-id \"${SOURCE_RUN_ID}\"", sourceValidation, StringComparison.Ordinal);
        Assert.Contains("--source-artifact-id \"${SOURCE_ARTIFACT_ID}\"", sourceValidation, StringComparison.Ordinal);
        Assert.Contains("--source-artifact-digest \"${SOURCE_ARTIFACT_DIGEST}\"", sourceValidation, StringComparison.Ordinal);
        Assert.Contains("--source-commit-sha \"${SOURCE_COMMIT_SHA}\"", sourceValidation, StringComparison.Ordinal);
        Assert.Contains("--source-workflow-path \"${SOURCE_WORKFLOW_PATH}\"", sourceValidation, StringComparison.Ordinal);
        Assert.Contains("--repository-id \"${REPOSITORY_ID}\"", sourceValidation, StringComparison.Ordinal);
        Assert.Contains("--default-branch \"${DEFAULT_BRANCH}\"", sourceValidation, StringComparison.Ordinal);

        Assert.Contains("CodingAgent.Evaluation.dll publish-registry", registryPublication, StringComparison.Ordinal);
        Assert.Contains("--fixture-root artifacts/evaluation-fixture-source", registryPublication, StringComparison.Ordinal);
        Assert.Contains("registry_name=\"evaluation-fixture-registry-${GITHUB_SHA}-${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}.json\"", registryPublication, StringComparison.Ordinal);
        Assert.Contains("--output \"${publication_root}/registry/${registry_name}\"", registryPublication, StringComparison.Ordinal);
        Assert.Contains("prepare", prepare, StringComparison.Ordinal);
        Assert.Contains("--extraction-receipt artifacts/evaluation-registry-source-metadata/source-extraction.json", prepare, StringComparison.Ordinal);
        Assert.Contains("--environment production-evaluation-registry-publisher", prepare, StringComparison.Ordinal);
        Assert.Contains("--publisher-artifact-id", prepare, StringComparison.Ordinal);
        Assert.Contains("--publisher-artifact-digest", prepare, StringComparison.Ordinal);
        Assert.Contains("--publisher-manifest-sha256", prepare, StringComparison.Ordinal);

        Assert.Contains("subject-checksums: artifacts/evaluation-fixture-registry-publication/subjects.sha256", attest, StringComparison.Ordinal);
        Assert.Contains("predicate-type: ${{ github.server_url }}/${{ github.repository }}/attestations/evaluation-fixture-registry-publication/v5", attest, StringComparison.Ordinal);
        Assert.Contains("predicate-path: artifacts/evaluation-fixture-registry-publication/publication-predicate.json", attest, StringComparison.Ordinal);
        Assert.Contains("evaluation_fixture_registry_publication.py finalize", finalize, StringComparison.Ordinal);
        Assert.Contains("evaluation_fixture_registry_publication.py verify", finalize, StringComparison.Ordinal);
        Assert.Contains("--expected-source-run-id", finalize, StringComparison.Ordinal);
        Assert.Contains("--expected-source-run-attempt", finalize, StringComparison.Ordinal);
        Assert.Contains("--expected-source-artifact-id", finalize, StringComparison.Ordinal);
        Assert.Contains("--expected-source-artifact-name", finalize, StringComparison.Ordinal);
        Assert.Contains("--expected-source-artifact-digest", finalize, StringComparison.Ordinal);
        Assert.Contains("--expected-source-commit-sha", finalize, StringComparison.Ordinal);
        Assert.Contains("--expected-source-workflow-path", finalize, StringComparison.Ordinal);
        Assert.Contains("--expected-source-workflow-sha256", finalize, StringComparison.Ordinal);
        Assert.Contains("--expected-publisher-artifact-id", finalize, StringComparison.Ordinal);
        Assert.Contains("--expected-publisher-artifact-digest", finalize, StringComparison.Ordinal);
        Assert.Contains("/usr/local/bin/gh attestation verify", cryptographicVerify, StringComparison.Ordinal);
        Assert.Contains("--signer-workflow", cryptographicVerify, StringComparison.Ordinal);
        Assert.Contains("--signer-digest", cryptographicVerify, StringComparison.Ordinal);
        Assert.Contains("--predicate-type", cryptographicVerify, StringComparison.Ordinal);
        Assert.Contains("--source-digest", cryptographicVerify, StringComparison.Ordinal);
        Assert.Contains("--source-ref", cryptographicVerify, StringComparison.Ordinal);
        Assert.Contains("--deny-self-hosted-runners", cryptographicVerify, StringComparison.Ordinal);

        Assert.Contains("evaluation-fixture-registry-attested-${{ github.sha }}-${{ github.run_id }}-${{ github.run_attempt }}", finalUpload, StringComparison.Ordinal);
        Assert.Contains("path: artifacts/evaluation-fixture-registry-publication/", finalUpload, StringComparison.Ordinal);
        Assert.Contains("if-no-files-found: error", finalUpload, StringComparison.Ordinal);
        Assert.Contains("include-hidden-files: false", finalUpload, StringComparison.Ordinal);
        Assert.Contains("overwrite: false", finalUpload, StringComparison.Ordinal);
        Assert.DoesNotContain("evaluation-fixture-source", finalUpload, StringComparison.Ordinal);
        Assert.DoesNotContain("evaluation-registry-publisher-bundle", finalUpload, StringComparison.Ordinal);
        Assert.DoesNotContain("if: always()", finalUpload, StringComparison.Ordinal);
        Assert.DoesNotContain("overwrite: true", workflow, StringComparison.Ordinal);

        AssertAppearsBefore(publish, "Verify complete publisher bundle before execution", "Validate reviewed source dispatch bindings");
        AssertAppearsBefore(publish, "Validate reviewed source dispatch bindings", "Fetch immutable source artifact and workflow metadata");
        AssertAppearsBefore(publish, "Fetch immutable source artifact and workflow metadata", "Validate source artifact provenance before downloading fixture bytes");
        AssertAppearsBefore(publish, "Validate source artifact provenance before downloading fixture bytes", "Download provenance-verified fixture archive into quarantine by immutable ID");
        AssertAppearsBefore(publish, "Download provenance-verified fixture archive into quarantine by immutable ID", "Safely extract provenance-verified fixture archive");
        AssertAppearsBefore(publish, "Safely extract provenance-verified fixture archive", "Publish deterministic registry from the complete downloaded fixture root");
        AssertAppearsBefore(publish, "Publish deterministic registry from the complete downloaded fixture root", "Prepare canonical publication predicate and subject manifest");
        AssertAppearsBefore(publish, "Prepare canonical publication predicate and subject manifest", "Generate registry artifact attestation");
        AssertAppearsBefore(publish, "Generate registry artifact attestation", "Finalize and structurally verify attested registry publication");
        AssertAppearsBefore(publish, "Finalize and structurally verify attested registry publication", "Cryptographically verify exact GitHub attestation identity");
        AssertAppearsBefore(publish, "Cryptographically verify exact GitHub attestation identity", "Upload attested evaluation fixture registry publication");

        Assert.Contains("coding-agent-evaluation-fixture-source/v3", validator, StringComparison.Ordinal);
        Assert.Contains("coding-agent-evaluation-fixture-source-workflow-action-dependencies/v1", validator, StringComparison.Ordinal);
        Assert.Contains("coding-agent-evaluation-fixture-registry-publication-predicate/v5", validator, StringComparison.Ordinal);
        Assert.Contains("coding-agent-evaluation-fixture-registry-publication/v5", validator, StringComparison.Ordinal);
        Assert.Contains("object_pairs_hook=reject_duplicates", validator, StringComparison.Ordinal);
        Assert.Contains("coding-agent-evaluation-fixture-extraction/v4", validator, StringComparison.Ordinal);
        Assert.Contains("secure_extraction_dirfd_supported", validator, StringComparison.Ordinal);
        Assert.Contains("os.supports_dir_fd", validator, StringComparison.Ordinal);
        Assert.Contains("os.scandir in os.supports_fd", validator, StringComparison.Ordinal);
        Assert.Contains("O_DIRECTORY", validator, StringComparison.Ordinal);
        Assert.Contains("O_NOFOLLOW", validator, StringComparison.Ordinal);
        Assert.Contains("dir_fd=", validator, StringComparison.Ordinal);
        Assert.Contains("os.unlink(name, dir_fd=descriptor)", validator, StringComparison.Ordinal);
        Assert.Contains("os.rmdir(name, dir_fd=descriptor)", validator, StringComparison.Ordinal);
        Assert.Contains("ALLOWED_ZIP_COMPRESSION = {zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED}", validator, StringComparison.Ordinal);
        Assert.Contains("filesWereCreatedExclusively", validator, StringComparison.Ordinal);
        Assert.Contains("EXTRACTION_FILE = \"source-extraction.json\"", validator, StringComparison.Ordinal);
        Assert.Contains("sourceReceiptSha256", validator, StringComparison.Ordinal);
        Assert.Contains("sourceExtraction", validator, StringComparison.Ordinal);
        Assert.Contains("sourceExtractionBoundToSourceReceipt", validator, StringComparison.Ordinal);
        Assert.Contains("fdRelativeExtractionRequiredAndUsed", validator, StringComparison.Ordinal);
        Assert.Contains("fdRelativeWasRequired", validator, StringComparison.Ordinal);
        Assert.Contains("terminalInventoryWasRehashed", validator, StringComparison.Ordinal);
        Assert.Contains("\"fixtureDigest\"", validator, StringComparison.Ordinal);
        Assert.Contains("extractionInventoryMatchedRegistry", validator, StringComparison.Ordinal);
        Assert.Contains("extractionFileSetCommitmentMatchedRegistry", validator, StringComparison.Ordinal);
        Assert.Contains("partialDestinationCleanupWasConfigured", validator, StringComparison.Ordinal);
        Assert.Contains("Source workflow run must be completed successfully.", validator, StringComparison.Ordinal);
        Assert.Contains("actionDependencies", validator, StringComparison.Ordinal);
        Assert.Contains("workflowActionDependencyPolicyVerified", validator, StringComparison.Ordinal);
        Assert.Contains("workflowExternalActionsPinnedByCommit", validator, StringComparison.Ordinal);
        Assert.Contains("workflowReusableLocalAndDockerActionsForbidden", validator, StringComparison.Ordinal);
        Assert.Contains("runReportedNoReusableWorkflows", validator, StringComparison.Ordinal);
        Assert.Contains("sourceWorkflowActionDependencyPolicyVerified", validator, StringComparison.Ordinal);
        Assert.Contains("referenced_workflows", validator, StringComparison.Ordinal);
        Assert.Contains("WORKFLOW_QUOTED_KEY.search", validator, StringComparison.Ordinal);
        Assert.Contains("len(block_scalar.group(\"sequence\") or \"\")", validator, StringComparison.Ordinal);
        Assert.Contains("Source workflow must not execute from a fork head repository.", validator, StringComparison.Ordinal);
        Assert.Contains("Source artifact must not originate from a fork head repository.", validator, StringComparison.Ordinal);
        Assert.Contains("Source receipt repository context does not match the protected publisher context.", validator, StringComparison.Ordinal);
        Assert.Contains("Publication root contains an unexpected or missing top-level entry.", validator, StringComparison.Ordinal);
        Assert.Contains("test_extract_source_archive_rejects_traversal_and_absolute_paths", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_extract_source_archive_rejects_duplicate_paths", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_extract_source_archive_rejects_case_insensitive_collisions", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_extract_source_archive_rejects_symlink_entry", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_extract_source_archive_rejects_encrypted_flag", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_extract_source_archive_rejects_unsupported_compression", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_extract_source_archive_enforces_file_count_and_size_bounds", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_extract_source_archive_requires_dirfd_when_requested", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_extract_source_archive_cleans_partial_destination_after_crc_failure", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_extract_source_archive_rejects_directory_entry_with_data", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_extract_source_archive_enforces_entry_depth_and_path_bounds", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_extract_source_archive_rejects_hardlinked_quarantine_archive", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_extract_source_archive_cli_accepts_valid_archive", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_extract_source_archive_cli_enforces_platform_fd_relative_policy", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_extract_source_archive_cli_rejects_digest_mismatch_before_extraction", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_fork_head_repository", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_mutable_action_reference", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_expression_docker_and_noncanonical_action_references", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_local_action_reference", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_commit_pinned_remote_reusable_workflow", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_missing_referenced_workflows_evidence", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_run_reported_reusable_workflow", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_block_scalar_sibling_mutable_action", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_flow_sequence_action_mapping", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_escaped_quoted_flow_mapping_key", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_extended_yaml_anchor_name", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_protected_publisher_workflow_satisfies_action_dependency_policy", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_source_receipt_rejects_tampered_action_dependency_digest", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_source_receipt_rejects_reordered_or_duplicate_action_dependencies", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_source_workflow_scanner_accepts_trailing_comment_and_captures_sibling_after_block_scalar", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_artifact_name_mismatch", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_run_attempt_mismatch", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_workflow_file_digest_mismatch", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_noncanonical_artifact_timestamp", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_head_repository_name_drift", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_artifact_fork_head_repository", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_validate_source_rejects_noncanonical_run_url", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_prepare_rejects_source_repository_context_drift", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_prepare_binds_attested_extraction_receipt_to_exact_source_receipt", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_prepare_rejects_extraction_source_receipt_digest_mismatch", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_prepare_rejects_extraction_artifact_binding_mismatch", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_prepare_rejects_extraction_without_required_fd_relative_evidence", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_prepare_rejects_extraction_registry_inventory_mismatch", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_prepare_rejects_same_size_extraction_content_substitution", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_verify_rejects_tampered_attested_extraction_receipt", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_verify_rejects_expected_source_workflow_digest_mismatch", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_publisher_manifest_rejects_tampered_bundle", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_prepare_rejects_inconsistent_fixture_commitment", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_verify_rejects_unexpected_fixture_bytes_in_publication", validatorTests, StringComparison.Ordinal);

        Assert.Contains("Protected evaluation fixture registry publisher", readme, StringComparison.Ordinal);
        Assert.Contains("### 3.2 Protected registry publisher", evaluationGuide, StringComparison.Ordinal);
        Assert.Contains("受保护 evaluation fixture registry 发布前置 Gate", deploymentGuide, StringComparison.Ordinal);
        Assert.Contains("Evaluation fixture registry 发布运行手册", operationsGuide, StringComparison.Ordinal);
        Assert.Contains("同类项目对 evaluation/runtime 分层的继续吸收", comparison, StringComparison.Ordinal);
        Assert.Contains("Evaluation fixture registry publisher 安全评审结论", referenceReview, StringComparison.Ordinal);
        foreach (var document in new[] { readme, evaluationGuide, deploymentGuide, operationsGuide, comparison, referenceReview })
        {
            Assert.Contains("production-evaluation-registry-publisher", document, StringComparison.Ordinal);
            Assert.Contains("source_run_attempt", document, StringComparison.Ordinal);
            Assert.Contains("source_artifact_name", document, StringComparison.Ordinal);
            Assert.Contains("source_workflow_path", document, StringComparison.Ordinal);
            Assert.Contains("source_workflow_sha256", document, StringComparison.Ordinal);
            Assert.Contains("fixture bytes", document, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("skip-decompress", document, StringComparison.Ordinal);
            Assert.Contains("quarantine", document, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("fd-relative", document, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("terminal rehash", document, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("partial destination cleanup", document, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("source-extraction.json", document, StringComparison.Ordinal);
            Assert.Contains("fixtureDigest", document, StringComparison.Ordinal);
            Assert.Contains("publication-predicate/v5", document, StringComparison.Ordinal);
            Assert.Contains("WORM/object", document, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ProductionWorkflows_DisableImplicitRestoreForAllDotnetCompilationCommands()
    {
        var workflowDirectory = Path.Combine(RepositoryTestPaths.FindRepositoryRoot(), ".github", "workflows");
        var workflowPaths = Directory.GetFiles(workflowDirectory, "*.yml", SearchOption.TopDirectoryOnly)
            .Concat(Directory.GetFiles(workflowDirectory, "*.yaml", SearchOption.TopDirectoryOnly))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        var commandStart = new Regex(
            @"\bdotnet\s+(?:build|test|format|publish|pack)\b",
            RegexOptions.CultureInvariant);
        var continuationArgument = new Regex(
            @"^(?:--|/p:|-warnaserror\b)",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        var missing = new List<string>();

        foreach (var workflowPath in workflowPaths)
        {
            var lines = File.ReadAllLines(workflowPath);
            for (var index = 0; index < lines.Length; index++)
            {
                if (!commandStart.IsMatch(lines[index]))
                {
                    continue;
                }

                var fragments = new List<string> { lines[index].Trim() };
                for (var next = index + 1; next < lines.Length; next++)
                {
                    var trimmed = lines[next].Trim();
                    var shellContinuation = fragments[^1].EndsWith("\\", StringComparison.Ordinal);
                    if (!shellContinuation && !continuationArgument.IsMatch(trimmed))
                    {
                        break;
                    }

                    fragments.Add(trimmed);
                }

                var command = string.Join(' ', fragments);
                if (!command.Contains("--no-restore", StringComparison.Ordinal))
                {
                    missing.Add($"{Path.GetFileName(workflowPath)}:{index + 1}: {command}");
                }
            }
        }

        Assert.True(
            missing.Count == 0,
            "Every dotnet build/test/format/publish/pack command must disable implicit restore:" +
            Environment.NewLine +
            string.Join(Environment.NewLine, missing));
    }

    [Fact]
    public void ProductionCi_DependencyReviewIsPrOnlyAndFailClosed()
    {
        const string action =
            "actions/dependency-review-action@a1d282b36b6f3519aa1f3fc636f609c47dddb294";
        var workflow = ReadWorkflow("production-ci.yml");
        var producerJob = ReadJob(workflow, "dependency-review");
        var consumerJob = ReadJob(workflow, "dependency-license-admission");

        Assert.Contains("if: github.event_name == 'pull_request'", producerJob, StringComparison.Ordinal);
        Assert.Contains("runs-on: ubuntu-24.04", producerJob, StringComparison.Ordinal);
        Assert.Contains("timeout-minutes: 10", producerJob, StringComparison.Ordinal);
        Assert.Matches(
            @"(?m)^    permissions:
      contents: read # Query only dependency metadata for the pull request\.$",
            producerJob);
        Assert.Contains("invalid-license-changes: ${{ steps.dependency_review.outputs.invalid-license-changes }}", producerJob, StringComparison.Ordinal);
        Assert.Contains("id: dependency_review", producerJob, StringComparison.Ordinal);
        Assert.Contains("uses: " + action, producerJob, StringComparison.Ordinal);
        Assert.Contains("repo-token: ${{ github.token }}", producerJob, StringComparison.Ordinal);
        Assert.Contains("vulnerability-check: true", producerJob, StringComparison.Ordinal);
        Assert.Contains("license-check: true", producerJob, StringComparison.Ordinal);
        Assert.Contains("allow-licenses: Apache-2.0, MIT", producerJob, StringComparison.Ordinal);
        Assert.Contains("fail-on-severity: low", producerJob, StringComparison.Ordinal);
        Assert.Contains("fail-on-scopes: unknown, runtime, development", producerJob, StringComparison.Ordinal);
        Assert.Contains("warn-only: false", producerJob, StringComparison.Ordinal);
        Assert.Contains("comment-summary-in-pr: never", producerJob, StringComparison.Ordinal);
        Assert.Contains("retry-on-snapshot-warnings: false", producerJob, StringComparison.Ordinal);
        Assert.Contains("show-openssf-scorecard: false", producerJob, StringComparison.Ordinal);
        Assert.DoesNotContain("run: |", producerJob, StringComparison.Ordinal);
        Assert.DoesNotContain("BASH_ENV", producerJob, StringComparison.Ordinal);

        Assert.Contains("    needs: dependency-review\n", consumerJob, StringComparison.Ordinal);
        Assert.Contains("github.event_name == 'pull_request'", consumerJob, StringComparison.Ordinal);
        Assert.Contains("needs.dependency-review.result == 'success'", consumerJob, StringComparison.Ordinal);
        Assert.Contains("    permissions: {}\n", consumerJob, StringComparison.Ordinal);
        Assert.Contains("    runs-on: ubuntu-24.04\n", consumerJob, StringComparison.Ordinal);
        Assert.Contains("    timeout-minutes: 5\n", consumerJob, StringComparison.Ordinal);
        Assert.Contains("shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}", consumerJob, StringComparison.Ordinal);
        Assert.Contains("BASH_ENV: \"\"", consumerJob, StringComparison.Ordinal);
        Assert.Contains("ENV: \"\"", consumerJob, StringComparison.Ordinal);
        Assert.Contains("INVALID_LICENSE_CHANGES: ${{ needs.dependency-review.outputs.invalid-license-changes }}", consumerJob, StringComparison.Ordinal);
        Assert.Contains("/usr/bin/python3 -I -S - <<'PY'", consumerJob, StringComparison.Ordinal);
        Assert.Contains("def reject_duplicate_members(pairs):", consumerJob, StringComparison.Ordinal);
        Assert.Contains("if name in seen:", consumerJob, StringComparison.Ordinal);
        Assert.Contains("object_pairs_hook=reject_duplicate_members", consumerJob, StringComparison.Ordinal);
        Assert.Contains("except (json.JSONDecodeError, ValueError):", consumerJob, StringComparison.Ordinal);
        Assert.Contains("expected = {\"unlicensed\", \"unresolved\", \"forbidden\"}", consumerJob, StringComparison.Ordinal);
        Assert.Contains("type(payload) is not dict or set(payload) != expected", consumerJob, StringComparison.Ordinal);
        Assert.Contains("type(changes) is not list", consumerJob, StringComparison.Ordinal);
        Assert.Contains("if populated:", consumerJob, StringComparison.Ordinal);
        Assert.Contains("len(raw.encode(\"utf-8\")) > 262144", consumerJob, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(consumerJob, @"(?m)^        run: \|$", RegexOptions.CultureInvariant));
        Assert.DoesNotContain("uses:", consumerJob, StringComparison.Ordinal);
        Assert.DoesNotContain("actions/checkout@", consumerJob, StringComparison.Ordinal);
        Assert.DoesNotContain("github.token", consumerJob, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error:", consumerJob, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-ghsas:", producerJob, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-dependencies-licenses:", producerJob, StringComparison.Ordinal);
        Assert.DoesNotContain("deny-licenses:", producerJob, StringComparison.Ordinal);
        Assert.DoesNotContain("config-file:", producerJob, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(workflow, Regex.Escape(action), RegexOptions.CultureInvariant));

        var producerSha256 = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(producerJob)))
            .ToLowerInvariant();
        var consumerSha256 = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(consumerJob)))
            .ToLowerInvariant();
        Assert.Equal("0df3f57e55ee27c45565724c591ff7b639da2def9de06b963f9be02d1f230dd4", producerSha256);
        Assert.Equal("5d9a443624bac63b11b970186ca33d48844d9ffb6b7437e4292412696fad28b0", consumerSha256);

        var validator = ReadRepositoryFile("tools", "ci", "validate_github_dependency_review_contract.py");
        var validatorTests = ReadRepositoryFile("tools", "ci", "tests", "test_github_dependency_review_contract.py");
        var lint = ReadRepositoryFile("tools", "ci", "lint_github_actions.sh");
        var releaseGate = ReadRepositoryFile("tools", "ci", "validate_release_production_gate.py");
        Assert.Contains("EXPECTED_ACTION_JOB", validator, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_LICENSE_JOB", validator, StringComparison.Ordinal);
        Assert.Contains("test_rejects_any_action_in_isolated_consumer", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_guard_moved_back_into_producer_job", validatorTests, StringComparison.Ordinal);
        Assert.Contains("GitHub dependency review contract rejected the workflows", lint, StringComparison.Ordinal);
        Assert.Contains("validate_dependency_review_contract", releaseGate, StringComparison.Ordinal);
    }

    [Fact]
    public void GitHubDependabotPolicy_IsCanonicalExactAndReleaseBound()
    {
        var config = ReadRepositoryFile(".github", "dependabot.yml");
        Assert.Equal(3, Regex.Matches(
            config,
            @"(?m)^  - package-ecosystem: ",
            RegexOptions.CultureInvariant).Count);
        Assert.Contains("  - package-ecosystem: nuget\n", config, StringComparison.Ordinal);
        Assert.Contains("  - package-ecosystem: github-actions\n", config, StringComparison.Ordinal);
        Assert.Contains("  - package-ecosystem: docker\n", config, StringComparison.Ordinal);
        Assert.Contains("      timezone: Asia/Shanghai\n", config, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(
            config,
            @"(?m)^    rebase-strategy: disabled$",
            RegexOptions.CultureInvariant).Count);
        Assert.DoesNotContain("    rebase-strategy: auto\n", config, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(
            config,
            @"(?m)^    cooldown:$",
            RegexOptions.CultureInvariant).Count);
        Assert.Equal(3, Regex.Matches(
            config,
            @"(?m)^      default-days: 7$",
            RegexOptions.CultureInvariant).Count);
        Assert.DoesNotContain("      default-days: 3\n", config, StringComparison.Ordinal);
        Assert.DoesNotContain("      default-days: 0\n", config, StringComparison.Ordinal);
        Assert.DoesNotContain("      semver-", config, StringComparison.Ordinal);
        Assert.Contains("    labels: [\"dependencies\", \"security-review\"]\n", config, StringComparison.Ordinal);
        Assert.Contains("    labels: [\"dependencies\", \"ci\", \"security-review\"]\n", config, StringComparison.Ordinal);
        Assert.Contains("    labels: [\"dependencies\", \"container\", \"security-review\"]\n", config, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(
            config,
            "\"security-review\"",
            RegexOptions.CultureInvariant).Count);
        Assert.DoesNotContain("    labels: [\"dependencies\", \"ci\"]\n", config, StringComparison.Ordinal);
        Assert.DoesNotContain("    labels: [\"dependencies\", \"container\"]\n", config, StringComparison.Ordinal);
        foreach (var forbidden in new[]
        {
            "registries:",
            "ignore:",
            "allow:",
            "groups:",
            "target-branch:",
            "insecure-external-code-execution:",
            "vendor:",
            "${{"
        })
        {
            Assert.DoesNotContain(forbidden, config, StringComparison.Ordinal);
        }

        var configSha256 = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(config)))
            .ToLowerInvariant();
        Assert.Equal("0d3415566611451fb80f867ff4d25285d8c5a85a1c8e1ba36a6fee92b9e3e558", configSha256);

        var validator = ReadRepositoryFile("tools", "ci", "validate_github_dependabot_contract.py");
        var validatorTests = ReadRepositoryFile("tools", "ci", "tests", "test_github_dependabot_contract.py");
        var lint = ReadRepositoryFile("tools", "ci", "lint_github_actions.sh");
        var releaseGate = ReadRepositoryFile("tools", "ci", "validate_release_production_gate.py");
        Assert.Contains("EXPECTED_CONFIG", validator, StringComparison.Ordinal);
        Assert.Contains("FORBIDDEN_OPTIONS", validator, StringComparison.Ordinal);
        Assert.Contains("MAX_CONFIG_BYTES = 64 * 1024", validator, StringComparison.Ordinal);
        Assert.Contains("text != EXPECTED_CONFIG", validator, StringComparison.Ordinal);
        foreach (var testName in new[]
        {
            "test_rejects_duplicate_top_level_key",
            "test_rejects_duplicate_ecosystem",
            "test_rejects_unknown_ecosystem",
            "test_rejects_forbidden_unreviewed_options",
            "test_rejects_expression_value",
            "test_requires_disabled_rebase_strategy_for_every_ecosystem",
            "test_rejects_missing_rebase_strategy",
            "test_rejects_automatic_rebase_strategy",
            "test_rejects_duplicate_rebase_strategy",
            "test_requires_seven_day_cooldown_for_every_ecosystem",
            "test_rejects_missing_cooldown",
            "test_rejects_zero_day_cooldown",
            "test_rejects_platform_default_cooldown_drift",
            "test_rejects_scalar_cooldown",
            "test_rejects_duplicate_cooldown_mapping",
            "test_rejects_duplicate_cooldown_default_days",
            "test_rejects_unreviewed_cooldown_key",
            "test_requires_security_review_label_for_every_ecosystem",
            "test_rejects_missing_security_review_label_from_nuget",
            "test_rejects_missing_security_review_label_from_github_actions",
            "test_rejects_missing_security_review_label_from_docker",
            "test_rejects_duplicate_security_review_label",
            "test_rejects_security_review_label_order_drift",
            "test_rejects_security_review_label_case_drift",
            "test_rejects_noncanonical_key_order",
            "test_rejects_noncanonical_text_bytes",
            "test_rejects_symlinked_config"
        })
        {
            Assert.Contains($"def {testName}(self)", validatorTests, StringComparison.Ordinal);
        }
        const string dependabotValidatorInvocation =
            "\"${python_binary}\" \"${dependabot_validator}\" \"${repository_root}\"";
        Assert.Contains(dependabotValidatorInvocation, lint, StringComparison.Ordinal);
        AssertAppearsBefore(
            lint,
            dependabotValidatorInvocation,
            "\n\"${actionlint_binary}\" \\\n  -no-color");
        Assert.Contains("validate_dependabot_contract", releaseGate, StringComparison.Ordinal);
        Assert.Contains("GitHub Dependabot contract rejected repository configuration", releaseGate, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionCi_CodeQlSastIsPinnedManualLeastPrivilegeAndRequired()
    {
        const string codeQlSha = "cdf488f595d80d6e07e03d4674febd5ab45fa938";
        var workflow = ReadWorkflow("production-ci.yml");
        var codeQlJob = ReadJob(workflow, "codeql-analysis");
        var requiredJob = ReadJob(workflow, "repository-production-gate");
        var validator = ReadRepositoryFile("tools", "ci", "validate_github_codeql_contract.py");
        var validatorTests = ReadRepositoryFile("tools", "ci", "tests", "test_github_codeql_contract.py");
        var nugetValidator = ReadRepositoryFile("tools", "ci", "validate_nuget_restore_boundary.py");
        var nugetValidatorTests = ReadRepositoryFile("tools", "ci", "tests", "test_nuget_restore_boundary.py");
        var lint = ReadRepositoryFile("tools", "ci", "lint_github_actions.sh");
        var releaseGate = ReadRepositoryFile("tools", "ci", "validate_release_production_gate.py");

        Assert.Contains("    name: CodeQL security analysis\n", codeQlJob, StringComparison.Ordinal);
        Assert.Contains(
            "    permissions:\n" +
            "      actions: read # Read workflow metadata required by CodeQL.\n" +
            "      contents: read # Check out the exact source revision only.\n" +
            "      security-events: write # Upload CodeQL SARIF results only.\n",
            codeQlJob,
            StringComparison.Ordinal);
        Assert.Contains("    runs-on: ubuntu-24.04\n", codeQlJob, StringComparison.Ordinal);
        Assert.Contains("    timeout-minutes: 45\n", codeQlJob, StringComparison.Ordinal);
        Assert.Contains(
            "    defaults:\n" +
            "      run:\n" +
            "        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}\n",
            codeQlJob,
            StringComparison.Ordinal);
        Assert.Contains("      BASH_ENV: \"\"\n", codeQlJob, StringComparison.Ordinal);
        Assert.Contains("      ENV: \"\"\n", codeQlJob, StringComparison.Ordinal);
        Assert.DoesNotContain("        shell: bash\n", codeQlJob, StringComparison.Ordinal);
        Assert.Contains("-${{ github.run_attempt }}-codeql-analysis/packages\n", codeQlJob, StringComparison.Ordinal);
        Assert.Contains("-${{ github.run_attempt }}-codeql-analysis/http-cache\n", codeQlJob, StringComparison.Ordinal);
        Assert.Contains("actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1", codeQlJob, StringComparison.Ordinal);
        Assert.Contains("          persist-credentials: false\n", codeQlJob, StringComparison.Ordinal);
        Assert.Contains("actions/setup-dotnet@a98b56852c35b8e3190ac28c8c2271da59106c68", codeQlJob, StringComparison.Ordinal);
        Assert.Contains("          global-json-file: global.json\n", codeQlJob, StringComparison.Ordinal);
        Assert.Contains($"github/codeql-action/init@{codeQlSha}", codeQlJob, StringComparison.Ordinal);
        Assert.Contains($"github/codeql-action/analyze@{codeQlSha}", codeQlJob, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(
            workflow,
            @"github/codeql-action/(?:init|analyze)@cdf488f595d80d6e07e03d4674febd5ab45fa938",
            RegexOptions.CultureInvariant).Count);
        Assert.DoesNotContain("github/codeql-action/autobuild@", workflow, StringComparison.Ordinal);
        Assert.Contains("          languages: csharp\n", codeQlJob, StringComparison.Ordinal);
        Assert.Contains("          build-mode: manual\n", codeQlJob, StringComparison.Ordinal);
        Assert.Contains("          queries: security-extended\n", codeQlJob, StringComparison.Ordinal);
        Assert.Contains("dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode --no-http-cache", codeQlJob, StringComparison.Ordinal);
        Assert.Contains("dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo", codeQlJob, StringComparison.Ordinal);
        Assert.Contains("          category: \"/language:csharp\"\n", codeQlJob, StringComparison.Ordinal);
        Assert.Contains("          upload: true\n", codeQlJob, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error:", codeQlJob, StringComparison.Ordinal);

        var workflowDirectory = Path.Combine(RepositoryTestPaths.FindRepositoryRoot(), ".github", "workflows");
        var allWorkflowText = string.Join(
            "\n",
            Directory.GetFiles(workflowDirectory, "*.yml", SearchOption.TopDirectoryOnly)
                .Concat(Directory.GetFiles(workflowDirectory, "*.yaml", SearchOption.TopDirectoryOnly))
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(File.ReadAllText));
        Assert.Single(Regex.Matches(
            allWorkflowText,
            @"(?m)^\s*security-events:\s*write(?:\s*#.*)?$",
            RegexOptions.CultureInvariant));

        Assert.Contains("      - codeql-analysis\n", requiredJob, StringComparison.Ordinal);
        Assert.Contains("CODEQL_ANALYSIS_RESULT: ${{ needs.codeql-analysis.result }}", requiredJob, StringComparison.Ordinal);
        Assert.Contains("if [[ \"${CODEQL_ANALYSIS_RESULT}\" != 'success' ]]", requiredJob, StringComparison.Ordinal);
        Assert.Contains("CodeQL security analysis must succeed", requiredJob, StringComparison.Ordinal);

        Assert.Contains("EXPECTED_CODEQL_JOB", validator, StringComparison.Ordinal);
        Assert.Contains("CODEQL_SHA = \"cdf488f595d80d6e07e03d4674febd5ab45fa938\"", validator, StringComparison.Ordinal);
        foreach (var testName in new[]
        {
            "test_rejects_mutable_or_changed_codeql_action_refs",
            "test_rejects_missing_init_analyze_or_autobuild",
            "test_rejects_language_build_mode_query_or_upload_drift",
            "test_rejects_permission_broadening_removal_or_escape",
            "test_rejects_checkout_or_sdk_supply_chain_drift",
            "test_rejects_bash_startup_environment_or_shell_hardening_drift",
            "test_rejects_nuget_cache_restore_or_build_drift",
            "test_rejects_required_gate_codeql_omission_or_weakening",
            "test_rejects_noncanonical_workflow_bytes",
            "test_rejects_symlink_workflow",
        })
        {
            Assert.Contains($"def {testName}(self)", validatorTests, StringComparison.Ordinal);
        }
        Assert.Contains("WORKFLOW_FRESH_CACHE_STEP_JOB_DEFAULT", nugetValidator, StringComparison.Ordinal);
        Assert.Contains("WORKFLOW_HARDENED_BASH_JOB_DEFAULT", nugetValidator, StringComparison.Ordinal);
        Assert.Contains(
            "def test_rejects_hardened_job_default_cache_preflight_startup_boundary_drift(self)",
            nugetValidatorTests,
            StringComparison.Ordinal);
        Assert.Contains(
            "def test_rejects_explicit_step_shell_override_when_job_defaults_are_declared(self)",
            nugetValidatorTests,
            StringComparison.Ordinal);

        const string codeQlValidatorInvocation =
            "\"${python_binary}\" \"${codeql_validator}\" \"${repository_root}\"";
        Assert.Contains(codeQlValidatorInvocation, lint, StringComparison.Ordinal);
        AssertAppearsBefore(lint, codeQlValidatorInvocation, "\n\"${actionlint_binary}\" \\\n  -no-color");
        Assert.Contains("validate_codeql_contract", releaseGate, StringComparison.Ordinal);
        Assert.Contains("GitHub CodeQL contract rejected production-ci", releaseGate, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionCi_ValidationArtifactProducerHardensBashStartupAtJobBoundary()
    {
        var workflow = ReadWorkflow("production-ci.yml");
        var job = ReadJob(workflow, "test-build-scan");
        const string startupBoundary =
            "    timeout-minutes: 75\n" +
            "    defaults:\n" +
            "      run:\n" +
            "        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}\n" +
            "    env:\n" +
            "      BASH_ENV: \"\"\n" +
            "      ENV: \"\"\n" +
            "      NUGET_PACKAGES: ${{ github.workspace }}/.coding-agent-nuget-${{ github.run_id }}-${{ github.run_attempt }}-test-build-scan/packages\n";

        Assert.Contains(startupBoundary, job, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(job, @"(?m)^        shell:", RegexOptions.CultureInvariant));
        Assert.DoesNotContain("        shell: bash\n", job, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(job, "(?m)^      BASH_ENV: \"\"$", RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(job, "(?m)^      ENV: \"\"$", RegexOptions.CultureInvariant));
        Assert.DoesNotContain("\n    continue-on-error:", job, StringComparison.Ordinal);
        Assert.Contains(
            "python3 tools/ci/validate_production_validation_job_shell_contract.py .",
            ReadStep(job, "Validate production validation Bash startup contract"),
            StringComparison.Ordinal);
        Assert.Contains(
            "python3 -m unittest tools.ci.tests.test_production_validation_job_shell_contract",
            job,
            StringComparison.Ordinal);

        var validator = ReadRepositoryFile(
            "tools", "ci", "validate_production_validation_job_shell_contract.py");
        var validatorTests = ReadRepositoryFile(
            "tools", "ci", "tests", "test_production_validation_job_shell_contract.py");
        var lint = ReadRepositoryFile("tools", "ci", "lint_github_actions.sh");
        var releaseGate = ReadRepositoryFile("tools", "ci", "validate_release_production_gate.py");
        Assert.Contains("HARDENED_JOB_BOUNDARY", validator, StringComparison.Ordinal);
        Assert.Contains("shell_declarations", validator, StringComparison.Ordinal);
        foreach (var testName in new[]
                 {
                     "test_rejects_shell_default_removal_weakening_or_step_override",
                     "test_rejects_startup_environment_removal_nonempty_or_step_override",
                     "test_rejects_lint_gate_integration_drift",
                     "test_rejects_release_gate_integration_drift",
                     "test_rejects_noncanonical_workflow_bytes",
                     "test_rejects_symlink_workflow",
                 })
        {
            Assert.Contains($"def {testName}(self)", validatorTests, StringComparison.Ordinal);
        }
        Assert.Contains(
            "production_validation_shell_validator=\"${repository_root}/tools/ci/validate_production_validation_job_shell_contract.py\"",
            lint,
            StringComparison.Ordinal);
        Assert.Contains(
            "production validation job Bash startup contract rejected the workflows",
            lint,
            StringComparison.Ordinal);
        Assert.Contains("validate_production_validation_shell_contract", releaseGate, StringComparison.Ordinal);
        Assert.Contains(
            "Production validation job shell contract rejected production-ci",
            releaseGate,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ReleaseImage_ProductionJobsHardenBashStartupAtJobBoundary()
    {
        var workflow = ReadWorkflow("release-image.yml");
        var reviewedJobs = new (string JobId, int TimeoutMinutes, int RunSteps)[]
        {
            ("quality-gate", 75, 45),
            ("publish", 90, 20),
            ("pushed-sandbox-production-gate", 60, 11),
            ("sign", 40, 8),
            ("promote", 20, 3),
        };

        foreach (var (jobId, timeoutMinutes, runSteps) in reviewedJobs)
        {
            var job = ReadJob(workflow, jobId);
            var startupBoundary =
                $"    timeout-minutes: {timeoutMinutes}\n" +
                "    defaults:\n" +
                "      run:\n" +
                "        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}\n";

            Assert.Contains("    runs-on: ubuntu-24.04\n", job, StringComparison.Ordinal);
            Assert.Contains(startupBoundary, job, StringComparison.Ordinal);
            Assert.Single(Regex.Matches(job, @"(?m)^        shell:", RegexOptions.CultureInvariant));
            Assert.DoesNotContain("        shell: bash\n", job, StringComparison.Ordinal);
            Assert.Single(Regex.Matches(job, "(?m)^      BASH_ENV: \"\"$", RegexOptions.CultureInvariant));
            Assert.Single(Regex.Matches(job, "(?m)^      ENV: \"\"$", RegexOptions.CultureInvariant));
            Assert.DoesNotContain("continue-on-error:", job, StringComparison.Ordinal);
            Assert.Equal(runSteps, Regex.Matches(job, @"(?m)^        run:", RegexOptions.CultureInvariant).Count);
        }

        var validator = ReadRepositoryFile("tools", "ci", "validate_release_workflow_shell_contract.py");
        var validatorTests = ReadRepositoryFile("tools", "ci", "tests", "test_release_workflow_shell_contract.py");
        var lint = ReadRepositoryFile("tools", "ci", "lint_github_actions.sh");
        var releaseGate = ReadRepositoryFile("tools", "ci", "validate_release_production_gate.py");
        Assert.Contains("TARGET_JOBS = {", validator, StringComparison.Ordinal);
        Assert.Contains("SHELL_DECLARATION", validator, StringComparison.Ordinal);
        Assert.Contains("RUN_DECLARATION", validator, StringComparison.Ordinal);
        foreach (var testName in new[]
                 {
                     "test_rejects_missing_reviewed_job",
                     "test_rejects_shell_boundary_removal_or_weakening",
                     "test_rejects_startup_environment_removal_nonempty_or_step_override",
                     "test_rejects_step_shell_override",
                     "test_rejects_runner_timeout_continue_on_error_or_run_count_drift",
                     "test_rejects_lint_integration_drift",
                     "test_rejects_release_gate_integration_drift",
                     "test_rejects_duplicate_job",
                     "test_rejects_noncanonical_workflow_bytes",
                     "test_rejects_symlink_workflow",
                 })
        {
            Assert.Contains($"def {testName}(self)", validatorTests, StringComparison.Ordinal);
        }

        Assert.Contains(
            "release_workflow_shell_validator=\"${repository_root}/tools/ci/validate_release_workflow_shell_contract.py\"",
            lint,
            StringComparison.Ordinal);
        Assert.Contains(
            "release workflow Bash startup contract rejected the workflows",
            lint,
            StringComparison.Ordinal);
        Assert.Contains("RELEASE_WORKFLOW_SHELL_VALIDATOR", releaseGate, StringComparison.Ordinal);
        Assert.Contains("validate_release_workflow_shell_contract", releaseGate, StringComparison.Ordinal);
        Assert.Contains(
            "Release workflow shell contract rejected release-image",
            releaseGate,
            StringComparison.Ordinal);
    }
    [Fact]
    public void ProductionCi_MergeQueueRequiredGateIsStableAndNonCancelling()
    {
        const string expectedTrigger =
            "on:\n" +
            "  push:\n" +
            "    branches: [\"**\"]\n" +
            "  pull_request:\n" +
            "  merge_group:\n" +
            "    types: [checks_requested]\n" +
            "  workflow_dispatch:\n";
        const string expectedConcurrency =
            "concurrency:\n" +
            "  group: production-ci-${{ github.ref }}\n" +
            "  cancel-in-progress: ${{ github.event_name != 'merge_group' }}\n";
        var workflow = ReadWorkflow("production-ci.yml");
        var validationJob = ReadJob(workflow, "test-build-scan");
        var requiredJob = ReadJob(workflow, "repository-production-gate");
        var dependencyReview = ReadJob(workflow, "dependency-review");
        var dependencyLicenseAdmission = ReadJob(workflow, "dependency-license-admission");

        Assert.Single(Regex.Matches(workflow, Regex.Escape(expectedTrigger), RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(workflow, Regex.Escape(expectedConcurrency), RegexOptions.CultureInvariant));
        Assert.Contains("    name: Repository production validation\n", validationJob, StringComparison.Ordinal);
        Assert.Contains("    permissions:\n      contents: read\n", validationJob, StringComparison.Ordinal);
        Assert.Contains("    runs-on: ubuntu-24.04\n", validationJob, StringComparison.Ordinal);
        Assert.Contains("    timeout-minutes: 75\n", validationJob, StringComparison.Ordinal);
        Assert.DoesNotContain("\n    if:", validationJob, StringComparison.Ordinal);
        Assert.DoesNotContain("\n    continue-on-error:", validationJob, StringComparison.Ordinal);
        Assert.DoesNotContain("github.event.pull_request", validationJob, StringComparison.Ordinal);
        Assert.DoesNotContain("github.head_ref", validationJob, StringComparison.Ordinal);
        Assert.DoesNotContain("github.base_ref", validationJob, StringComparison.Ordinal);

        Assert.Contains("    name: Repository production gate\n", requiredJob, StringComparison.Ordinal);
        Assert.Contains("      - test-build-scan\n", requiredJob, StringComparison.Ordinal);
        Assert.Contains("      - codeql-analysis\n", requiredJob, StringComparison.Ordinal);
        Assert.Contains("      - dependency-review\n", requiredJob, StringComparison.Ordinal);
        Assert.Contains("      - dependency-license-admission\n", requiredJob, StringComparison.Ordinal);
        Assert.Contains("    if: ${{ always() }}\n", requiredJob, StringComparison.Ordinal);
        Assert.Contains("    permissions: {}\n", requiredJob, StringComparison.Ordinal);
        Assert.Contains("    runs-on: ubuntu-24.04\n", requiredJob, StringComparison.Ordinal);
        Assert.Contains("    timeout-minutes: 5\n", requiredJob, StringComparison.Ordinal);
        Assert.Contains("        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}\n", requiredJob, StringComparison.Ordinal);
        Assert.Contains("          BASH_ENV: \"\"\n", requiredJob, StringComparison.Ordinal);
        Assert.Contains("          ENV: \"\"\n", requiredJob, StringComparison.Ordinal);
        Assert.Contains("TEST_BUILD_SCAN_RESULT: ${{ needs.test-build-scan.result }}", requiredJob, StringComparison.Ordinal);
        Assert.Contains("CODEQL_ANALYSIS_RESULT: ${{ needs.codeql-analysis.result }}", requiredJob, StringComparison.Ordinal);
        Assert.Contains("DEPENDENCY_REVIEW_RESULT: ${{ needs.dependency-review.result }}", requiredJob, StringComparison.Ordinal);
        Assert.Contains("DEPENDENCY_LICENSE_ADMISSION_RESULT: ${{ needs.dependency-license-admission.result }}", requiredJob, StringComparison.Ordinal);
        Assert.Contains("if [[ \"${TEST_BUILD_SCAN_RESULT}\" != 'success' ]]", requiredJob, StringComparison.Ordinal);
        Assert.Contains("if [[ \"${CODEQL_ANALYSIS_RESULT}\" != 'success' ]]", requiredJob, StringComparison.Ordinal);
        Assert.Contains("push|merge_group|workflow_dispatch)", requiredJob, StringComparison.Ordinal);
        Assert.Contains("expected_dependency_review_result='skipped'", requiredJob, StringComparison.Ordinal);
        Assert.Contains("expected_dependency_review_result='success'", requiredJob, StringComparison.Ordinal);
        Assert.Contains("expected_dependency_license_admission_result='skipped'", requiredJob, StringComparison.Ordinal);
        Assert.Contains("expected_dependency_license_admission_result='success'", requiredJob, StringComparison.Ordinal);
        Assert.Contains("if [[ \"${DEPENDENCY_LICENSE_ADMISSION_RESULT}\" != \"${expected_dependency_license_admission_result}\" ]]", requiredJob, StringComparison.Ordinal);
        Assert.Contains("Unsupported production-ci event", requiredJob, StringComparison.Ordinal);
        Assert.DoesNotContain("actions/checkout@", requiredJob, StringComparison.Ordinal);
        Assert.DoesNotContain("uses:", requiredJob, StringComparison.Ordinal);
        Assert.DoesNotContain("curl ", requiredJob, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("wget ", requiredJob, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("continue-on-error:", requiredJob, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(
            workflow,
            Regex.Escape("    name: Repository production gate\n"),
            RegexOptions.CultureInvariant));
        Assert.Contains("    if: github.event_name == 'pull_request'\n", dependencyReview, StringComparison.Ordinal);
        Assert.Contains("    needs: dependency-review\n", dependencyLicenseAdmission, StringComparison.Ordinal);

        var observedJobSha256 = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(requiredJob)))
            .ToLowerInvariant();
        Assert.Equal("a86f0b530d35cdd8b9fc77783e122211e0f870060a1f60f5130e03ea258fa31a", observedJobSha256);

        var validator = ReadRepositoryFile("tools", "ci", "validate_github_merge_queue_contract.py");
        var validatorTests = ReadRepositoryFile("tools", "ci", "tests", "test_github_merge_queue_contract.py");
        var lint = ReadRepositoryFile("tools", "ci", "lint_github_actions.sh");
        var releaseGate = ReadRepositoryFile("tools", "ci", "validate_release_production_gate.py");
        Assert.Contains("EXPECTED_TRIGGER", validator, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_CONCURRENCY", validator, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_REQUIRED_JOB", validator, StringComparison.Ordinal);
        Assert.Contains("test_rejects_merge_group_cancellation", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_aggregate_if_drift", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_aggregate_bash_startup_environment_drift", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_unknown_event_acceptance", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_validation_result_weakening", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_codeql_result_weakening", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_aggregate_codeql_omission", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_dependency_license_admission_result_weakening", validatorTests, StringComparison.Ordinal);
        Assert.Contains("GitHub merge queue contract rejected the workflows", lint, StringComparison.Ordinal);
        Assert.Contains("validate_merge_queue_contract", releaseGate, StringComparison.Ordinal);
    }

    [Fact]
    public void RestrictedWorkspaceLiveEvidenceAttestation_HardensBashStartupAtTheJobBoundary()
    {
        var workflow = ReadWorkflow("attest-restricted-workspace-materialization-live-evidence.yml");
        var job = ReadJob(workflow, "attest-live-evidence");
        const string shellBoundary =
            "    defaults:\n" +
            "      run:\n" +
            "        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}\n";

        Assert.Contains(shellBoundary, job, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(job, "(?m)^      BASH_ENV: \"\"$", RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(job, "(?m)^      ENV: \"\"$", RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(job, @"(?m)^        shell:", RegexOptions.CultureInvariant));
        Assert.DoesNotContain("        shell: bash\n", job, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(job, "(?m)^      BASH_ENV: \"\"$", RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(job, "(?m)^      ENV: \"\"$", RegexOptions.CultureInvariant));

        var validator = ReadRepositoryFile(
            "tools", "ci", "validate_restricted_workspace_materialization_live_attestation.py");
        var validatorTests = ReadRepositoryFile(
            "tools", "ci", "tests", "test_restricted_workspace_materialization_live_attestation_contract.py");
        Assert.Contains("HARDENED_BASH_JOB_BOUNDARY", validator, StringComparison.Ordinal);
        Assert.Contains("shell_declarations = [line for line in lines", validator, StringComparison.Ordinal);
        Assert.Contains(
            "def test_rejects_signer_workflow_bash_startup_hardening_drift_with_reviewed_hash(self)",
            validatorTests,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionWorkflows_RequiredCheckNameIsRepositoryWideUniqueAndStatic()
    {
        const string requiredName = "Repository production gate";
        var workflowDirectory = Path.Combine(RepositoryTestPaths.FindRepositoryRoot(), ".github", "workflows");
        var workflowPaths = Directory.GetFiles(workflowDirectory, "*.yml", SearchOption.TopDirectoryOnly)
            .Concat(Directory.GetFiles(workflowDirectory, "*.yaml", SearchOption.TopDirectoryOnly))
            .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
            .ToArray();
        var expectedWorkflowFiles = new[]
        {
            "attest-restricted-workspace-materialization-live-evidence.yml",
            "production-ci.yml",
            "publish-evaluation-fixture-registry.yml",
            "release-azure-key-vault-verifier-image.yml",
            "release-csi-probe-image.yml",
            "release-image.yml",
            "verify-azure-key-vault-release.yml",
        };

        Assert.Equal(expectedWorkflowFiles, workflowPaths.Select(Path.GetFileName).ToArray());
        Assert.Null(new DirectoryInfo(workflowDirectory).LinkTarget);

        var observedNames = new List<(string Workflow, string JobId, string DisplayName)>();
        foreach (var workflowPath in workflowPaths)
        {
            Assert.Null(new FileInfo(workflowPath).LinkTarget);
            var workflow = File.ReadAllText(workflowPath);
            Assert.DoesNotContain('\r', workflow);
            Assert.EndsWith("\n", workflow, StringComparison.Ordinal);

            var jobsRoots = Regex.Matches(
                workflow,
                @"(?m)^jobs:\s*$",
                RegexOptions.CultureInvariant);
            Assert.Single(jobsRoots);
            var source = workflow[(jobsRoots[0].Index + jobsRoots[0].Length + 1)..];
            Assert.DoesNotMatch(
                new Regex(@"(?m)^[^\s#].*$", RegexOptions.CultureInvariant),
                source);
            var headers = Regex.Matches(
                source,
                @"(?m)^  ([A-Za-z0-9_-]+):\s*$",
                RegexOptions.CultureInvariant);
            Assert.NotEmpty(headers);
            var seenJobIds = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < headers.Count; index++)
            {
                var header = headers[index];
                var jobId = header.Groups[1].Value;
                Assert.True(seenJobIds.Add(jobId), $"Duplicate job id {jobId} in {Path.GetFileName(workflowPath)}.");
                var end = index + 1 < headers.Count ? headers[index + 1].Index : source.Length;
                var job = source[header.Index..end];
                var nameMatches = Regex.Matches(
                    job,
                    @"(?m)^    name:\s*(.*?)\s*$",
                    RegexOptions.CultureInvariant);
                Assert.True(
                    nameMatches.Count <= 1,
                    $"Job {jobId} in {Path.GetFileName(workflowPath)} has duplicate job-level names.");

                var displayName = jobId;
                if (nameMatches.Count == 1)
                {
                    var scalar = nameMatches[0].Groups[1].Value;
                    Assert.NotEmpty(scalar);
                    Assert.DoesNotContain("${{", scalar, StringComparison.Ordinal);
                    if (scalar.StartsWith('\''))
                    {
                        Assert.EndsWith("'", scalar, StringComparison.Ordinal);
                        displayName = scalar[1..^1].Replace("''", "'", StringComparison.Ordinal);
                    }
                    else if (scalar.StartsWith('"'))
                    {
                        displayName = System.Text.Json.JsonSerializer.Deserialize<string>(scalar);
                        Assert.NotNull(displayName);
                    }
                    else
                    {
                        Assert.Matches(
                            new Regex(
                                @"\A[A-Za-z0-9][A-Za-z0-9 ._()/+:,@-]*\z",
                                RegexOptions.CultureInvariant),
                            scalar);
                        displayName = scalar;
                    }

                    Assert.NotEmpty(displayName);
                    Assert.DoesNotContain('\n', displayName);
                    Assert.DoesNotContain('\r', displayName);
                }

                observedNames.Add((Path.GetFileName(workflowPath), jobId, displayName));
            }
        }

        Assert.Equal(25, observedNames.Count);
        var requiredOwners = observedNames
            .Where(observation => observation.DisplayName == requiredName)
            .ToArray();
        var requiredOwner = Assert.Single(requiredOwners);
        Assert.Equal("production-ci.yml", requiredOwner.Workflow);
        Assert.Equal("repository-production-gate", requiredOwner.JobId);

        var validator = ReadRepositoryFile("tools", "ci", "validate_github_merge_queue_contract.py");
        var validatorTests = ReadRepositoryFile("tools", "ci", "tests", "test_github_merge_queue_contract.py");
        Assert.Contains("_validate_required_name_repository_wide", validator, StringComparison.Ordinal);
        Assert.Contains("workflowFiles={result.workflow_file_count}", validator, StringComparison.Ordinal);
        Assert.Contains("jobNames={result.job_name_count}", validator, StringComparison.Ordinal);
        Assert.Contains("test_rejects_required_name_collision_in_any_workflow_file", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_dynamic_or_ambiguous_secondary_job_names", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_duplicate_secondary_job_name_key", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_step_name_or_default_job_id_cannot_shadow_required_name", validatorTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_symlinked_secondary_workflow", validatorTests, StringComparison.Ordinal);
        Assert.Contains("\\\\u0052epository production gate", validatorTests, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionRepository_PinsWorkflowActionsAndNuGetGraphs()
    {
        var workflowDirectory = Path.Combine(RepositoryTestPaths.FindRepositoryRoot(), ".github", "workflows");
        var workflowPaths = Directory.GetFiles(workflowDirectory, "*.yml", SearchOption.TopDirectoryOnly)
            .Concat(Directory.GetFiles(workflowDirectory, "*.yaml", SearchOption.TopDirectoryOnly))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(workflowPaths);

        var mutableReferences = new List<string>();
        foreach (var workflowPath in workflowPaths)
        {
            var lineNumber = 0;
            foreach (var line in File.ReadLines(workflowPath))
            {
                lineNumber++;
                var match = Regex.Match(
                    line,
                    @"^\s*uses:\s*([^\s#]+)",
                    RegexOptions.CultureInvariant);
                if (!match.Success)
                {
                    continue;
                }

                var actionReference = match.Groups[1].Value;
                var separator = actionReference.LastIndexOf('@');
                var revision = separator >= 0 ? actionReference[(separator + 1)..] : string.Empty;
                if (!Regex.IsMatch(revision, "^[0-9a-fA-F]{40}$", RegexOptions.CultureInvariant))
                {
                    mutableReferences.Add($"{Path.GetFileName(workflowPath)}:{lineNumber}: {actionReference}");
                }
            }
        }

        Assert.True(
            mutableReferences.Count == 0,
            "GitHub Actions must be pinned to immutable 40-character commit SHAs:" +
            Environment.NewLine +
            string.Join(Environment.NewLine, mutableReferences));

        var repositoryRoot = RepositoryTestPaths.FindRepositoryRoot();
        var solution = System.Xml.Linq.XDocument.Load(Path.Combine(repositoryRoot, "CodingAgent.slnx"));
        var missingLockFiles = solution
            .Descendants("Project")
            .Select(project => project.Attribute("Path")?.Value)
            .Where(projectPath => !string.IsNullOrWhiteSpace(projectPath))
            .Select(projectPath => projectPath!.Replace('/', Path.DirectorySeparatorChar))
            .Select(projectPath => Path.Combine(
                repositoryRoot,
                Path.GetDirectoryName(projectPath)!,
                "packages.lock.json"))
            .Where(lockPath => !File.Exists(lockPath))
            .ToArray();

        Assert.True(
            missingLockFiles.Length == 0,
            "Every solution project must commit packages.lock.json:" +
            Environment.NewLine +
            string.Join(Environment.NewLine, missingLockFiles));
    }

    [Fact]
    public void GitHubArtifactUploads_AreImmutableFailClosedAndRerunIsolated()
    {
        const string uploadAction =
            "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a";
        const string runIdExpression = "${{ github.run_id }}";
        const string runAttemptExpression = "${{ github.run_attempt }}";
        var approvedRetentionDays = new HashSet<string>(StringComparer.Ordinal)
        {
            "1",
            "14",
            "30",
            "90"
        };
        var workflowDirectory = Path.Combine(RepositoryTestPaths.FindRepositoryRoot(), ".github", "workflows");
        var workflowPaths = Directory.GetFiles(workflowDirectory, "*.yml", SearchOption.TopDirectoryOnly)
            .Concat(Directory.GetFiles(workflowDirectory, "*.yaml", SearchOption.TopDirectoryOnly))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(7, workflowPaths.Length);
        var totalUploads = 0;
        foreach (var workflowPath in workflowPaths)
        {
            var workflow = File.ReadAllText(workflowPath).Replace("\r\n", "\n", StringComparison.Ordinal);
            var uploads = Regex.Matches(
                workflow,
                "(?ms)^        uses: " + Regex.Escape(uploadAction) +
                @"\n(?<body>.*?)(?=^      - |\z)",
                RegexOptions.CultureInvariant);
            totalUploads += uploads.Count;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match upload in uploads)
            {
                var body = upload.Groups["body"].Value;
                var nameMatch = Regex.Match(
                    body,
                    @"(?m)^          name: (?<name>[^\n]+)$",
                    RegexOptions.CultureInvariant);
                Assert.True(nameMatch.Success, $"Upload name missing in {Path.GetFileName(workflowPath)}.");
                var artifactName = nameMatch.Groups["name"].Value;
                Assert.Single(Regex.Matches(artifactName, Regex.Escape(runIdExpression)));
                Assert.Single(Regex.Matches(artifactName, Regex.Escape(runAttemptExpression)));
                Assert.True(
                    names.Add(artifactName),
                    $"Duplicate upload artifact name in {Path.GetFileName(workflowPath)}: {artifactName}");
                var pathMatches = Regex.Matches(
                    body,
                    @"(?m)^          path: (?<value>[^\n]*)$",
                    RegexOptions.CultureInvariant);
                var pathMatch = Assert.Single(pathMatches.Cast<Match>());
                var pathValue = pathMatch.Groups["value"].Value;
                string[] artifactPaths;
                if (string.Equals(pathValue, "|", StringComparison.Ordinal))
                {
                    var literalPaths = Regex.Match(
                        body,
                        @"(?ms)^          path: \|\n(?<paths>(?:            [^\n]+\n)+)(?=          [A-Za-z0-9_-]+:)",
                        RegexOptions.CultureInvariant);
                    Assert.True(
                        literalPaths.Success,
                        $"Upload path literal block is noncanonical in {Path.GetFileName(workflowPath)}.");
                    artifactPaths = literalPaths.Groups["paths"].Value
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .Select(line => line[12..])
                        .ToArray();
                }
                else
                {
                    Assert.NotEmpty(pathValue);
                    Assert.DoesNotContain(pathValue, new[] { "|-", ">", ">-" });
                    artifactPaths = [pathValue];
                }

                Assert.InRange(artifactPaths.Length, 1, 16);
                var uniquePaths = new HashSet<string>(StringComparer.Ordinal);
                var uniqueNormalizedPaths = new HashSet<string>(StringComparer.Ordinal);
                var normalizedPaths = new List<string>();
                string? expectedPathRoot = null;
                foreach (var artifactPath in artifactPaths)
                {
                    Assert.InRange(artifactPath.Length, 1, 240);
                    Assert.True(
                        uniquePaths.Add(artifactPath),
                        $"Duplicate upload path in {Path.GetFileName(workflowPath)}: {artifactPath}");
                    string suffix;
                    string pathRoot;
                    if (artifactPath.StartsWith("artifacts/", StringComparison.Ordinal))
                    {
                        pathRoot = "artifacts/";
                        suffix = artifactPath[pathRoot.Length..];
                    }
                    else
                    {
                        const string runnerTempPrefix = "${{ runner.temp }}/";
                        Assert.StartsWith(runnerTempPrefix, artifactPath, StringComparison.Ordinal);
                        pathRoot = runnerTempPrefix;
                        suffix = artifactPath[pathRoot.Length..];
                    }

                    expectedPathRoot ??= pathRoot;
                    Assert.Equal(expectedPathRoot, pathRoot);
                    var normalizedPath = artifactPath.TrimEnd('/');
                    Assert.True(
                        uniqueNormalizedPaths.Add(normalizedPath),
                        $"Semantically duplicate upload path in {Path.GetFileName(workflowPath)}: {artifactPath}");
                    normalizedPaths.Add(normalizedPath);
                    suffix = suffix.EndsWith("/", StringComparison.Ordinal) ? suffix[..^1] : suffix;
                    Assert.NotEmpty(suffix);
                    Assert.All(
                        suffix.Split('/'),
                        segment => Assert.Matches("^[A-Za-z0-9][A-Za-z0-9._-]*$", segment));
                }

                for (var leftIndex = 0; leftIndex < normalizedPaths.Count; leftIndex++)
                {
                    for (var rightIndex = leftIndex + 1; rightIndex < normalizedPaths.Count; rightIndex++)
                    {
                        Assert.False(
                            normalizedPaths[leftIndex].StartsWith(normalizedPaths[rightIndex] + "/", StringComparison.Ordinal) ||
                            normalizedPaths[rightIndex].StartsWith(normalizedPaths[leftIndex] + "/", StringComparison.Ordinal),
                            $"Overlapping upload paths in {Path.GetFileName(workflowPath)}.");
                    }
                }

                Assert.Matches(@"(?m)^          if-no-files-found: error$", body);
                Assert.Matches(@"(?m)^          include-hidden-files: false$", body);
                Assert.Matches(@"(?m)^          overwrite: false$", body);
                var retentionMatches = Regex.Matches(
                    body,
                    @"(?m)^          retention-days: (?<days>[0-9]+)$",
                    RegexOptions.CultureInvariant);
                var retentionMatch = Assert.Single(retentionMatches.Cast<Match>());
                Assert.Contains(retentionMatch.Groups["days"].Value, approvedRetentionDays);
            }

            Assert.Equal(
                uploads.Count,
                Regex.Matches(
                    workflow,
                    @"(?m)^        uses: actions/upload-artifact@",
                    RegexOptions.CultureInvariant).Count);
        }

        // One additional upload contains only the mandatory-test diagnostic projection.
        Assert.Equal(29, totalUploads);

        var validator = ReadRepositoryFile("tools/ci/validate_github_artifact_upload_contract.py");
        Assert.Contains("IMMUTABLE_REFERENCE = re.compile(r\"^[0-9a-f]{40}$\"", validator, StringComparison.Ordinal);
        Assert.Contains("RUN_ID_EXPRESSION = \"${{ github.run_id }}\"", validator, StringComparison.Ordinal);
        Assert.Contains("RUN_ATTEMPT_EXPRESSION = \"${{ github.run_attempt }}\"", validator, StringComparison.Ordinal);
        Assert.Contains("APPROVED_RETENTION_DAYS = frozenset({\"1\", \"14\", \"30\", \"90\"})", validator, StringComparison.Ordinal);
        Assert.Contains("REPOSITORY_ARTIFACT_PREFIX = \"artifacts/\"", validator, StringComparison.Ordinal);
        Assert.Contains("RUNNER_TEMP_PREFIX = \"${{ runner.temp }}/\"", validator, StringComparison.Ordinal);
        Assert.Contains("MAX_UPLOAD_PATHS = 16", validator, StringComparison.Ordinal);
        Assert.Contains("MAX_UPLOAD_PATH_LENGTH = 240", validator, StringComparison.Ordinal);
        Assert.Contains("artifact_paths = _parse_upload_paths", validator, StringComparison.Ordinal);
        Assert.Contains("one upload must not mix repository artifacts and runner.temp paths", validator, StringComparison.Ordinal);
        Assert.Contains("duplicate upload path entry after trailing-slash normalization", validator, StringComparison.Ordinal);
        Assert.Contains("upload path entries must not overlap as ancestor and descendant", validator, StringComparison.Ordinal);
        Assert.Contains("\"if-no-files-found\": \"error\"", validator, StringComparison.Ordinal);
        Assert.Contains("\"include-hidden-files\": \"false\"", validator, StringComparison.Ordinal);
        Assert.Contains("\"overwrite\": \"false\"", validator, StringComparison.Ordinal);
        Assert.Contains("if artifact_name.count(RUN_ID_EXPRESSION) != 1:", validator, StringComparison.Ordinal);
        Assert.Contains("if artifact_name.count(RUN_ATTEMPT_EXPRESSION) != 1:", validator, StringComparison.Ordinal);
        Assert.Contains("if artifact_name in artifact_names:", validator, StringComparison.Ordinal);
        Assert.Contains("if len(steps) != raw_occurrences:", validator, StringComparison.Ordinal);

        var lintGate = ReadRepositoryFile("tools/ci/lint_github_actions.sh");
        const string artifactValidatorInvocation =
            "\"${python_binary}\" \"${artifact_upload_validator}\" \"${repository_root}\"";
        Assert.Contains(artifactValidatorInvocation, lintGate, StringComparison.Ordinal);
        AssertAppearsBefore(
            lintGate,
            artifactValidatorInvocation,
            "\n\"${actionlint_binary}\" \\\n  -no-color");

        var mutationTests = ReadRepositoryFile("tools/ci/tests/test_github_artifact_upload_contract.py");
        foreach (var testName in new[]
        {
            "test_rejects_non_commit_action_reference",
            "test_rejects_artifact_name_without_run_id",
            "test_rejects_artifact_name_without_run_attempt",
            "test_rejects_warn_on_missing_files",
            "test_rejects_hidden_file_inclusion",
            "test_rejects_overwrite",
            "test_rejects_missing_explicit_policy_key",
            "test_rejects_missing_explicit_retention",
            "test_rejects_default_retention_zero",
            "test_rejects_unreviewed_retention_tier",
            "test_rejects_expression_retention",
            "test_rejects_noncanonical_leading_zero_retention",
            "test_valid_runner_temp_upload_path_passes",
            "test_valid_canonical_literal_path_block_passes",
            "test_rejects_missing_upload_path",
            "test_rejects_empty_upload_path",
            "test_rejects_folded_upload_path_block",
            "test_rejects_noncanonical_chomped_upload_path_block",
            "test_rejects_repository_artifact_root_upload",
            "test_rejects_repository_root_upload",
            "test_rejects_absolute_upload_path",
            "test_rejects_parent_traversal_upload_path",
            "test_rejects_glob_upload_path",
            "test_rejects_unapproved_upload_path_expression",
            "test_rejects_hidden_upload_path_segment",
            "test_rejects_duplicate_upload_path_entry",
            "test_rejects_trailing_slash_equivalent_upload_path_entry",
            "test_rejects_excessive_upload_path_entry_count",
            "test_rejects_noncanonical_upload_path_declaration_spacing",
            "test_rejects_mixed_upload_path_roots",
            "test_rejects_overlapping_upload_paths",
            "test_rejects_noncanonical_upload_path_block_indentation",
            "test_rejects_nested_content_after_scalar_upload_path",
            "test_rejects_unnamed_direct_uses_step",
            "test_rejects_duplicate_artifact_names_within_workflow",
            "test_rejects_noncanonical_workflow_bytes",
            "test_rejects_symlinked_workflow"
        })
        {
            Assert.Contains($"def {testName}(self)", mutationTests, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void GitHubArtifactDownloads_AreExactFailClosedAndDestinationIsolated()
    {
        const string downloadAction =
            "actions/download-artifact@3e5f45b2cfb9172054b4087a40e8e0b5a5461e7c";
        var workflowDirectory = Path.Combine(RepositoryTestPaths.FindRepositoryRoot(), ".github", "workflows");
        var workflowPaths = Directory.GetFiles(workflowDirectory, "*.yml", SearchOption.TopDirectoryOnly)
            .Concat(Directory.GetFiles(workflowDirectory, "*.yaml", SearchOption.TopDirectoryOnly))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(7, workflowPaths.Length);
        var totalDownloads = 0;
        foreach (var workflowPath in workflowPaths)
        {
            var workflow = File.ReadAllText(workflowPath).Replace("\r\n", "\n", StringComparison.Ordinal);
            var downloads = Regex.Matches(
                workflow,
                "(?ms)^        uses: " + Regex.Escape(downloadAction) +
                @"\n(?<body>.*?)(?=^      - |\z)",
                RegexOptions.CultureInvariant);
            totalDownloads += downloads.Count;
            var destinations = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match download in downloads)
            {
                var body = download.Groups["body"].Value;
                var selectorCount = Regex.Matches(
                    body,
                    @"(?m)^          (?:artifact-ids|name): [^|>\n].*$",
                    RegexOptions.CultureInvariant).Count;
                Assert.Equal(1, selectorCount);
                Assert.DoesNotMatch(@"(?m)^          pattern:", body);
                Assert.Matches(@"(?m)^          digest-mismatch: error$", body);
                Assert.Matches(@"(?m)^          merge-multiple: false$", body);
                var pathMatch = Regex.Match(
                    body,
                    @"(?m)^          path: (?<path>(?:artifacts/|\$\{\{ runner\.temp \}\}/)[^|>\n]+)$",
                    RegexOptions.CultureInvariant);
                Assert.True(pathMatch.Success, $"Bounded download path missing in {Path.GetFileName(workflowPath)}.");
                Assert.True(
                    destinations.Add(pathMatch.Groups["path"].Value),
                    $"Duplicate download destination in {Path.GetFileName(workflowPath)}.");
            }

            Assert.Equal(
                downloads.Count,
                Regex.Matches(
                    workflow,
                    @"(?m)^        uses: actions/download-artifact@",
                    RegexOptions.CultureInvariant).Count);
        }

        Assert.Equal(15, totalDownloads);

        var validator = ReadRepositoryFile("tools/ci/validate_github_artifact_download_contract.py");
        Assert.Contains("IMMUTABLE_REFERENCE = re.compile(r\"^[0-9a-f]{40}$\"", validator, StringComparison.Ordinal);
        Assert.Contains("\"digest-mismatch\": \"error\"", validator, StringComparison.Ordinal);
        Assert.Contains("\"merge-multiple\": \"false\"", validator, StringComparison.Ordinal);
        Assert.Contains("if \"pattern\" in values:", validator, StringComparison.Ordinal);
        Assert.Contains("if len(selectors) != 1:", validator, StringComparison.Ordinal);
        Assert.Contains("if destination in destinations:", validator, StringComparison.Ordinal);
        Assert.Contains("present_cross_run != CROSS_RUN_KEYS", validator, StringComparison.Ordinal);
        Assert.Contains("if len(steps) != raw_occurrences:", validator, StringComparison.Ordinal);

        var lintGate = ReadRepositoryFile("tools/ci/lint_github_actions.sh");
        const string downloadValidatorInvocation =
            "\"${python_binary}\" \"${artifact_download_validator}\" \"${repository_root}\"";
        Assert.Contains(downloadValidatorInvocation, lintGate, StringComparison.Ordinal);
        AssertAppearsBefore(
            lintGate,
            downloadValidatorInvocation,
            "\n\"${actionlint_binary}\" \\\n  -no-color");

        var mutationTests = ReadRepositoryFile("tools/ci/tests/test_github_artifact_download_contract.py");
        foreach (var testName in new[]
        {
            "test_rejects_non_commit_action_reference",
            "test_rejects_missing_exact_selector",
            "test_rejects_multiple_selectors",
            "test_rejects_pattern_selector",
            "test_rejects_multiple_artifact_ids",
            "test_rejects_non_error_digest_policy",
            "test_rejects_missing_digest_policy",
            "test_rejects_merge_multiple",
            "test_rejects_missing_merge_policy",
            "test_rejects_unbounded_destination",
            "test_rejects_parent_traversal_destination",
            "test_rejects_duplicate_destination_within_workflow",
            "test_rejects_incomplete_cross_run_identity",
            "test_rejects_noncanonical_cross_run_token",
            "test_rejects_cross_repository_download",
            "test_rejects_unnamed_direct_uses_step",
            "test_rejects_noncanonical_workflow_bytes",
            "test_rejects_symlinked_workflow"
        })
        {
            Assert.Contains($"def {testName}(self)", mutationTests, StringComparison.Ordinal);
        }
    }
    [Fact]
    public void GitHubArtifactCleanupJobsRequireMetadataBoundDestructiveAuthority()
    {
        var workflow = ReadWorkflow("production-ci.yml");
        var cases = new[]
        {
            (
                Job: "cleanup-event-archive-restore-staging",
                Prefix: "event-archive-restore-staging",
                JobSha256: "cad1e777198fb93407f43646d7efb2f75a0bb66700d73ec0c38ec2f1680c1c49"),
            (
                Job: "cleanup-llm-token-reservation-recovery-staging",
                Prefix: "llm-token-reservation-recovery-staging",
                JobSha256: "8cd6fc36eb736e89d50c54ce3d9ab4784cfd795d0e593cabebc49efff18cf446")
        };

        Assert.Equal(2, Regex.Matches(workflow, @"(?m)^      actions: write(?: # .+)?$", RegexOptions.CultureInvariant).Count);
        Assert.Equal(2, Regex.Matches(workflow, "method=\\\"DELETE\\\"", RegexOptions.CultureInvariant).Count);
        foreach (var item in cases)
        {
            var job = ReadJob(workflow, item.Job);
            var observedSha256 = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(job)))
                .ToLowerInvariant();
            Assert.Equal(item.JobSha256, observedSha256);
            Assert.Contains("permissions:\n      actions: write", job, StringComparison.Ordinal);
            Assert.Contains("shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}", job, StringComparison.Ordinal);
            Assert.Contains("BASH_ENV: \"\"", job, StringComparison.Ordinal);
            Assert.Contains("ENV: \"\"", job, StringComparison.Ordinal);
            Assert.Contains($"EXPECTED_ARTIFACT_PREFIX: {item.Prefix}", job, StringComparison.Ordinal);
            Assert.Contains("/usr/bin/python3 -I -S - <<'PY'", job, StringComparison.Ordinal);
            Assert.Contains("ProxyHandler({})", job, StringComparison.Ordinal);
            Assert.Contains("NoRedirectHandler()", job, StringComparison.Ordinal);
            Assert.Contains("method=\"GET\"", job, StringComparison.Ordinal);
            Assert.Contains("metadata.get(\"digest\") != expected_digest", job, StringComparison.Ordinal);
            Assert.Contains("workflow_run[\"repository_id\"] != int(repository_id)", job, StringComparison.Ordinal);
            Assert.Contains("workflow_run[\"head_repository_id\"] != int(repository_id)", job, StringComparison.Ordinal);
            Assert.Contains("method=\"DELETE\"", job, StringComparison.Ordinal);
            Assert.Contains("response.status != 204 or response.read(1)", job, StringComparison.Ordinal);
            Assert.DoesNotContain("uses:", job, StringComparison.Ordinal);
            Assert.DoesNotContain("continue-on-error:", job, StringComparison.Ordinal);
            Assert.DoesNotContain("--request DELETE", job, StringComparison.Ordinal);
        }

        var validator = ReadRepositoryFile("tools/ci/validate_github_artifact_cleanup_contract.py");
        Assert.Contains("actions: write must exist only in the two reviewed cleanup jobs", validator, StringComparison.Ordinal);
        Assert.Contains("reviewed full-job SHA-256 drifted", validator, StringComparison.Ordinal);
        Assert.Contains("metadata GET must precede DELETE", validator, StringComparison.Ordinal);
        Assert.Contains("ProxyHandler({})", validator, StringComparison.Ordinal);
        Assert.Contains("NoRedirectHandler()", validator, StringComparison.Ordinal);

        var lintGate = ReadRepositoryFile("tools/ci/lint_github_actions.sh");
        const string cleanupValidatorInvocation =
            "\"${python_binary}\" \"${artifact_cleanup_validator}\" \"${repository_root}\"";
        Assert.Contains(cleanupValidatorInvocation, lintGate, StringComparison.Ordinal);
        AssertAppearsBefore(
            lintGate,
            cleanupValidatorInvocation,
            "\n\"${actionlint_binary}\" \\\n  -no-color");

        var mutationTests = ReadRepositoryFile("tools/ci/tests/test_github_artifact_cleanup_contract.py");
        foreach (var testName in new[]
        {
            "test_rejects_unreviewed_full_job_drift",
            "test_rejects_missing_digest_output_guard",
            "test_rejects_noncanonical_artifact_id_range",
            "test_rejects_missing_artifact_digest_validation",
            "test_rejects_wrong_upstream_artifact_id_binding",
            "test_rejects_wrong_upstream_artifact_digest_binding",
            "test_rejects_wrong_expected_artifact_prefix",
            "test_rejects_metadata_name_binding_removal",
            "test_rejects_metadata_digest_binding_removal",
            "test_rejects_workflow_run_binding_removal",
            "test_rejects_source_commit_binding_removal",
            "test_rejects_repository_identity_binding_removal",
            "test_rejects_head_repository_identity_binding_removal",
            "test_rejects_environment_proxy_trust",
            "test_rejects_redirect_handler_removal",
            "test_rejects_delete_before_metadata_get",
            "test_rejects_nonempty_or_non_204_delete_success",
            "test_rejects_curl_delete_fallback",
            "test_rejects_direct_expression_inside_privileged_script",
            "test_rejects_additional_actions_write_job",
            "test_rejects_noncanonical_workflow_bytes",
            "test_rejects_symlinked_production_workflow"
        })
        {
            Assert.Contains($"def {testName}(self)", mutationTests, StringComparison.Ordinal);
        }
    }
    [Fact]
    public void DotnetSdkIdentitySelectionIsDeterministicAcrossProductionBuildPaths()
    {
        var globalJson = ReadRepositoryFile("global.json").Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(
            "{\n  \"sdk\": {\n    \"version\": \"10.0.400\",\n    \"rollForward\": \"disable\",\n    \"allowPrerelease\": false\n  }\n}\n",
            globalJson);

        const string sdkImage =
            "mcr.microsoft.com/dotnet/sdk:10.0.400-noble@sha256:" +
            "e1ffd2a92ae84c1291bc1b6887501f8af98e6331e7af6d4c8d37168c5e87a64c";
        var expectedSdkFromCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["Dockerfile"] = 1,
            ["Dockerfile.sandbox"] = 2,
            ["Dockerfile.csi-probe"] = 1
        };
        foreach (var (dockerfileName, expectedCount) in expectedSdkFromCounts)
        {
            var dockerfile = ReadRepositoryFile(dockerfileName).Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert.Equal(expectedCount, Regex.Matches(
                dockerfile,
                "^FROM " + Regex.Escape(sdkImage) + " AS (?:build|sandbox)$",
                RegexOptions.Multiline | RegexOptions.CultureInvariant).Count);
            Assert.DoesNotContain("ARG DOTNET_SDK_IMAGE", dockerfile, StringComparison.Ordinal);
            Assert.DoesNotContain("FROM $", dockerfile, StringComparison.Ordinal);
            Assert.DoesNotContain("mcr.microsoft.com/dotnet/sdk:10.0.500", dockerfile, StringComparison.Ordinal);
        }

        const string dockerfileFrontend =
            "docker/dockerfile:1.7.1@sha256:a57df69d0ea827fb7266491f2813635de6f17269be881f696fbfdf2d83dda33e";
        const string dockerfileSyntax = "# syntax=" + dockerfileFrontend;

        var productionDockerfiles = new[]
        {
            "Dockerfile",
            "Dockerfile.sandbox",
            "Dockerfile.csi-probe",
            "Dockerfile.azure-key-vault-release-verifier"
        };
        foreach (var dockerfileName in productionDockerfiles)
        {
            var dockerfile = ReadRepositoryFile(dockerfileName).Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert.StartsWith(dockerfileSyntax + "\n", dockerfile, StringComparison.Ordinal);
            Assert.Single(Regex.Matches(
                dockerfile,
                @"(?mi)^#\s*syntax\s*=.*$",
                RegexOptions.CultureInvariant));
            Assert.DoesNotMatch(@"(?m)^ARG\s+(?:BUILDKIT_SYNTAX|DOTNET_SDK_IMAGE|DOTNET_ASPNET_IMAGE|DOTNET_RUNTIME_IMAGE|DOCKER_CLI_IMAGE|PYTHON_IMAGE)(?:=|\s|$)", dockerfile);
            Assert.DoesNotMatch(@"(?m)^FROM\s+[^\n]*\$", dockerfile);
            var fromLines = Regex.Matches(dockerfile, @"(?m)^FROM\s+(?<image>\S+)\s+AS\s+(?<stage>[a-z][a-z0-9-]*)$");
            Assert.NotEmpty(fromLines);
            Assert.All(fromLines.Cast<Match>(), match => Assert.Matches(@"@sha256:[0-9a-f]{64}$", match.Groups["image"].Value));
        }

        const string setupDotnet =
            "actions/setup-dotnet@a98b56852c35b8e3190ac28c8c2271da59106c68";
        const string validatorStep =
            "      - name: Validate deterministic .NET SDK identity\n" +
            "        run: python3 tools/ci/validate_dotnet_sdk_identity.py .\n\n";
        var expectedCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["production-ci.yml"] = 2,
            ["publish-evaluation-fixture-registry.yml"] = 2,
            ["release-image.yml"] = 2
        };
        foreach (var (workflowName, expectedCount) in expectedCounts)
        {
            var workflow = ReadWorkflow(workflowName);
            Assert.Equal(expectedCount, Regex.Matches(
                workflow,
                "^        uses: " + Regex.Escape(setupDotnet) + "$",
                RegexOptions.Multiline | RegexOptions.CultureInvariant).Count);
            Assert.Equal(expectedCount, Regex.Matches(
                workflow,
                Regex.Escape(validatorStep) +
                "      - name: Install \\.NET SDK(?: for CodeQL| for verified publisher bundle)?\\n" +
                "        uses: " + Regex.Escape(setupDotnet) + "\\n" +
                "        with:\\n" +
                "          global-json-file: global\\.json\\n",
                RegexOptions.CultureInvariant).Count);
            Assert.DoesNotContain("dotnet-version:", workflow, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("DOTNET_ROLL_FORWARD", workflow, StringComparison.OrdinalIgnoreCase);
            foreach (var imageArgument in new[]
                     {
                         "DOTNET_SDK_IMAGE=",
                         "DOTNET_ASPNET_IMAGE=",
                         "DOTNET_RUNTIME_IMAGE=",
                         "DOCKER_CLI_IMAGE=",
                         "PYTHON_IMAGE=",
                         "BUILDKIT_SYNTAX="
                     })
            {
                Assert.DoesNotContain(imageArgument, workflow, StringComparison.OrdinalIgnoreCase);
            }
        }

        var validator = ReadRepositoryFile("tools", "ci", "validate_dotnet_sdk_identity.py");
        Assert.Contains("object_pairs_hook=_strict_object", validator, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_ROLL_FORWARD = \"disable\"", validator, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_ALLOW_PRERELEASE = False", validator, StringComparison.Ordinal);
        Assert.Contains("inputs != [\"global-json-file: global.json\"]", validator, StringComparison.Ordinal);
        Assert.Contains("actual_counts != EXPECTED_SETUP_COUNTS", validator, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_DOCKERFILE_FRONTEND", validator, StringComparison.Ordinal);
        Assert.Contains("syntax_lines != [", validator, StringComparison.Ordinal);

        var mutations = ReadRepositoryFile("tools", "ci", "tests", "test_dotnet_sdk_identity.py");
        foreach (var requiredMutation in new[]
                 {
                     "test_rejects_previous_sdk_servicing_version",
                     "test_rejects_previous_sdk_image_across_build_paths",
                     "test_rejects_previous_sdk_digest_under_current_tag",
                     "test_rejects_previous_runtime_image_across_runtime_paths",
                     "test_rejects_previous_runtime_digest_under_current_tag",
                     "test_rejects_duplicate_global_json_member",
                     "test_rejects_latest_feature_roll_forward",
                     "test_rejects_prerelease_sdk_selection",
                     "test_rejects_docker_sdk_tag_drift",
                     "test_rejects_docker_sdk_digest_drift",
                     "test_rejects_dockerfile_frontend_patch_tag_drift",
                     "test_rejects_dockerfile_frontend_moving_minor_tag",
                     "test_rejects_dockerfile_frontend_digest_drift",
                     "test_rejects_dockerfile_frontend_directive_not_first",
                     "test_rejects_dockerfile_buildkit_syntax_argument",
                     "test_rejects_workflow_buildkit_syntax_override",
                     "test_rejects_setup_dotnet_version_override",
                     "test_rejects_mutable_setup_dotnet_reference",
                     "test_rejects_missing_pre_install_validator",
                     "test_rejects_sdk_roll_forward_environment_override",
                     "test_rejects_unreviewed_workflow_setup_dotnet"
                 })
        {
            Assert.Contains(requiredMutation, mutations, StringComparison.Ordinal);
        }
    }
    private static string[] ReadPythonStringCollection(string source, string assignmentName)
    {
        var assignment = Regex.Match(
            source,
            @"(?ms)^" + Regex.Escape(assignmentName) + @"\s*=\s*[{(](?<body>.*?)^[})]\s*$",
            RegexOptions.CultureInvariant);
        Assert.True(assignment.Success, $"Required Python string collection was not found: {assignmentName}");

        return Regex.Matches(
                assignment.Groups["body"].Value,
                "\"(?<value>[^\"]+)\"",
                RegexOptions.CultureInvariant)
            .Select(match => match.Groups["value"].Value)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
    }

    private static string ReadDockerSdkImage(string dockerfile)
    {
        var matches = Regex.Matches(
            dockerfile,
            @"(?m)^FROM (?<image>mcr\.microsoft\.com/dotnet/sdk:\S+@sha256:[0-9a-f]{64}) AS (?:build|sandbox)\s*$",
            RegexOptions.CultureInvariant);
        Assert.NotEmpty(matches);
        var images = matches.Cast<Match>()
            .Select(match => match.Groups["image"].Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Assert.Single(images);
        return images[0];
    }

    [Fact]
    public void ProductionNuGetDirectDependencyBoundary_RequiresLiteralDeclarationsAndLockParity()
    {
        var repositoryRoot = RepositoryTestPaths.FindRepositoryRoot();
        var validator = ReadRepositoryFile("tools/ci/validate_nuget_restore_boundary.py");
        var mutationTests = ReadRepositoryFile("tools/ci/tests/test_nuget_restore_boundary.py");

        Assert.False(File.Exists(Path.Combine(repositoryRoot, "Directory.Packages.props")));
        Assert.Contains("def _validate_direct_package_lock_parity", validator, StringComparison.Ordinal);
        Assert.Contains("PACKAGE_VERSION_LITERAL_PATTERN", validator, StringComparison.Ordinal);
        Assert.Contains("FORBIDDEN_PACKAGE_DECLARATION_ELEMENTS", validator, StringComparison.Ordinal);
        Assert.Contains("requested range", validator, StringComparison.Ordinal);
        Assert.Contains("resolved version", validator, StringComparison.Ordinal);
        Assert.Contains("direct package declarations do not match", validator, StringComparison.Ordinal);

        var projectPaths = new[] { "src", "tests", "tools" }
            .SelectMany(directory => Directory.GetFiles(
                Path.Combine(repositoryRoot, directory),
                "*.csproj",
                SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(23, projectPaths.Length);

        const string packageReferencePattern =
            "<PackageReference\\s+Include=\\\"(?<id>[^\\\"]+)\\\"\\s+Version=\\\"(?<version>[^\\\"]+)\\\"\\s*/>";
        var declarationCount = 0;
        var directLockCount = 0;
        foreach (var projectPath in projectPaths)
        {
            var project = File.ReadAllText(projectPath);
            var declarations = Regex.Matches(
                project,
                packageReferencePattern,
                RegexOptions.CultureInvariant);
            declarationCount += declarations.Count;
            foreach (Match declaration in declarations)
            {
                Assert.Matches(
                    @"^(?:0|[1-9][0-9]*)(?:[.](?:0|[1-9][0-9]*)){1,3}$",
                    declaration.Groups["version"].Value);
            }

            Assert.DoesNotContain("<PackageVersion", project, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<GlobalPackageReference", project, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<PackageDownload", project, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("VersionOverride=", project, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<ManagePackageVersionsCentrally", project, StringComparison.OrdinalIgnoreCase);

            var lockPath = Path.Combine(Path.GetDirectoryName(projectPath)!, "packages.lock.json");
            Assert.True(File.Exists(lockPath), $"Missing lock file for {projectPath}.");
            directLockCount += Regex.Matches(
                File.ReadAllText(lockPath),
                "\\\"type\\\": \\\"Direct\\\"",
                RegexOptions.CultureInvariant).Count;
        }

        Assert.Equal(32, declarationCount);
        Assert.Equal(declarationCount, directLockCount);

        foreach (var mutationName in new[]
        {
            "test_rejects_floating_direct_package_version",
            "test_rejects_ranged_direct_package_version",
            "test_rejects_msbuild_expression_direct_package_version",
            "test_rejects_conditional_direct_package_reference",
            "test_rejects_package_reference_update_authority",
            "test_rejects_child_package_version_metadata",
            "test_rejects_duplicate_case_drifted_package_id",
            "test_rejects_hidden_package_version_authority",
            "test_rejects_unreviewed_central_package_management_file",
            "test_rejects_lock_direct_type_drift",
            "test_rejects_lock_requested_range_drift",
            "test_rejects_lock_resolved_version_drift",
            "test_rejects_extra_direct_package_in_lock",
            "test_rejects_missing_direct_package_declaration",
            "test_rejects_malformed_lock_framework_shape",
        })
        {
            Assert.Contains(mutationName, mutationTests, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RepositoryTextSemanticIntegrity_RejectsHiddenControlsAndUnresolvedReplaySentinel()
    {
        var validator = ReadRepositoryFile("tools/ci/validate_repository_text_hygiene.py");
        var mutationTests = ReadRepositoryFile("tools/ci/tests/test_repository_text_hygiene.py");
        var unresolvedSentinel = string.Concat("$", "tuple");
        const string replayTuple = "openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec";

        Assert.Contains("FORBIDDEN_ASCII_CONTROL_BYTES", validator, StringComparison.Ordinal);
        Assert.Contains("FORBIDDEN_UNRESOLVED_PLACEHOLDERS", validator, StringComparison.Ordinal);
        Assert.Contains("horizontal-tab bytes are forbidden", validator, StringComparison.Ordinal);
        Assert.Contains("ASCII control byte", validator, StringComparison.Ordinal);
        Assert.Contains("unresolved repository placeholder", validator, StringComparison.Ordinal);

        foreach (var mutationName in new[]
        {
            "test_rejects_horizontal_tab",
            "test_rejects_other_ascii_control_bytes",
            "test_rejects_unresolved_replay_tuple_placeholder",
            "test_allows_unrelated_shell_dollar_variables",
        })
        {
            Assert.Contains(mutationName, mutationTests, StringComparison.Ordinal);
        }

        foreach (var path in new[]
        {
            "README.md",
            "docs/operations-runbook.md",
            "docs/production-deployment.md",
            "docs/production-agent-reference-review.md",
            "docs/github-agent-comparison.md",
        })
        {
            var document = ReadRepositoryFile(path.Split('/'));
            Assert.DoesNotContain("\t", document, StringComparison.Ordinal);
            Assert.DoesNotContain(unresolvedSentinel, document, StringComparison.Ordinal);
            Assert.Contains(replayTuple, document, StringComparison.Ordinal);
            Assert.DoesNotContain(
                document,
                character => character != '\n' && character != '\r' &&
                    (character < ' ' || character == '\u007f'));
        }
    }


    [Fact]
    public void ApiHost_FreezesExplicitNonWildcardAllowedHostsBeforeBuildingTheProvider()
    {
        var program = ReadRepositoryFile("src/CodingAgent.Api/Program.cs");
        var policy = ReadRepositoryFile(
            "src/CodingAgent.Api/Configuration/AgentAllowedHostsStartupPolicy.cs");
        var healthCheck = ReadRepositoryFile(
            "src/CodingAgent.Api/Health/AgentConfigurationHealthCheck.cs");
        var kubernetesValidator = ReadRepositoryFile(
            "tools/ci/validate_kubernetes_production_contract.py");
        var kubernetesTests = ReadRepositoryFile(
            "tools/ci/tests/test_kubernetes_contract.py");
        const string captureCall = "AgentAllowedHostsStartupPolicy.Capture(";
        const string applyCall = "AgentAllowedHostsStartupPolicy.Apply(";
        const string buildCall = "builder.Build()";

        Assert.Contains(captureCall, program, StringComparison.Ordinal);
        Assert.Contains(applyCall, program, StringComparison.Ordinal);
        AssertAppearsBefore(program, captureCall, applyCall);
        AssertAppearsBefore(program, applyCall, buildCall);
        Assert.Contains("services.PostConfigure<HostFilteringOptions>", policy, StringComparison.Ordinal);
        Assert.Contains("options.AllowEmptyHosts = false;", policy, StringComparison.Ordinal);
        Assert.Contains("options.IncludeFailureMessage = false;", policy, StringComparison.Ordinal);
        Assert.Contains("StringSplitOptions.TrimEntries", policy, StringComparison.Ordinal);
        Assert.Contains("IsValidProductionValue", healthCheck, StringComparison.Ordinal);
        Assert.Contains("forbidden_top_level_wildcards", kubernetesValidator, StringComparison.Ordinal);
        Assert.Contains(
            "test_rejects_empty_or_top_level_wildcard_allowed_hosts",
            kubernetesTests,
            StringComparison.Ordinal);

        foreach (var wildcard in new[] { "*", "0.0.0.0", "[::]" })
        {
            Assert.Contains($"\"{wildcard}\"", policy, StringComparison.Ordinal);
            Assert.Contains($"\"{wildcard}\"", kubernetesValidator, StringComparison.Ordinal);
        }
    }
    [Fact]
    public void OperatorListener_RejectsMissingOrUnexpectedSniBeforeLeasingTlsMaterial()
    {
        var listener = ReadRepositoryFile(
            "src/CodingAgent.Api/Security/AgentOperatorListenerSecurity.cs");
        const string validationCall = "ValidateServerName(";
        const string acquireCall = "materialProvider.AcquireRequiredMaterial(context.Connection)";

        Assert.Contains("context.ClientHelloInfo.ServerName", listener, StringComparison.Ordinal);
        Assert.Contains("string.IsNullOrEmpty(serverName)", listener, StringComparison.Ordinal);
        Assert.Contains("StringComparison.OrdinalIgnoreCase", listener, StringComparison.Ordinal);
        Assert.Contains(
            "throw new AuthenticationException(ServerNameRejectionMessage);",
            listener,
            StringComparison.Ordinal);
        Assert.Contains(
            "The dedicated operator listener requires the reviewed TLS server name.",
            listener,
            StringComparison.Ordinal);
        Assert.DoesNotContain("AuthenticationException($\"", listener, StringComparison.Ordinal);
        Assert.DoesNotContain("AuthenticationException(string.Format", listener, StringComparison.Ordinal);
        AssertAppearsBefore(listener, validationCall, acquireCall);
    }
    [Fact]
    public void OperatorListener_ReportsOnlyFixedLowCardinalitySecurityRejectionReasons()
    {
        var admission = ReadRepositoryFile(
            "src/CodingAgent.Api/Security/AgentListenerConnectionAdmission.cs");
        var listener = ReadRepositoryFile(
            "src/CodingAgent.Api/Security/AgentOperatorListenerSecurity.cs");

        Assert.Contains(
            "coding_agent.operator_listener.security_rejection",
            admission,
            StringComparison.Ordinal);
        foreach (var reason in new[] { "connection_limit", "server_name", "client_certificate" })
            Assert.Contains($"\"{reason}\"", admission, StringComparison.Ordinal);
        Assert.Contains(
            "new KeyValuePair<string, object?>(\"reason\", GetOperatorRejectionReason(reason))",
            admission,
            StringComparison.Ordinal);
        Assert.DoesNotContain("serverName", admission, StringComparison.Ordinal);
        Assert.DoesNotContain("certificate.Subject", admission, StringComparison.Ordinal);
        Assert.DoesNotContain("RemoteEndPoint", admission, StringComparison.Ordinal);
        Assert.Contains(
            "AgentOperatorListenerRejectionReason.ConnectionLimit",
            admission,
            StringComparison.Ordinal);
        Assert.Contains(
            "AgentOperatorListenerRejectionReason.ServerName",
            listener,
            StringComparison.Ordinal);
        Assert.Contains(
            "AgentOperatorListenerRejectionReason.ClientCertificate",
            listener,
            StringComparison.Ordinal);
        Assert.Contains(
            "Telemetry observers are non-authoritative and must never change rejection semantics.",
            admission,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ListenerAlertPolicy_RequiresOperatorSecurityReasonAlertsAndSparseCounterSemantics()
    {
        var policy = ReadRepositoryFile(
            "deploy/observability/listener-connection-admission-policy.json");
        var validator = ReadRepositoryFile(
            "tools/ci/validate_listener_connection_admission_policy.py");
        var mutationTests = ReadRepositoryFile(
            "tools/ci/tests/test_listener_connection_admission_policy_contract.py");

        foreach (var value in new[]
        {
            "coding_agent.operator_listener.security_rejection",
            "operator-security-connection-limit-critical",
            "operator-security-server-name-critical",
            "operator-security-client-certificate-critical",
            "fixed_operator_security_reason_label_mapping",
            "operator_security_reason_alert_notification_timelines",
            "always-observed active gauge",
        })
            Assert.Contains(value, policy, StringComparison.Ordinal);

        Assert.Contains("SECURITY_REJECTION", validator, StringComparison.Ordinal);
        Assert.Contains("REJECTION_REASONS", validator, StringComparison.Ordinal);
        Assert.Contains("test_rejects_operator_security_alert_raw_total_condition", mutationTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_sparse_counter_runbook_warning_removal", mutationTests, StringComparison.Ordinal);
    }

    [Fact]
    public void ListenerAlertPolicy_RequiresBoundedDeduplicatedNotificationDelivery()
    {
        var policy = ReadRepositoryFile(
            "deploy/observability/listener-connection-admission-policy.json");
        var validator = ReadRepositoryFile(
            "tools/ci/validate_listener_connection_admission_policy.py");
        var mutationTests = ReadRepositoryFile(
            "tools/ci/tests/test_listener_connection_admission_policy_contract.py");

        foreach (var value in new[]
        {
            "notificationDelivery",
            "policy_id",
            "alert_id",
            "crossAlertEngineReplicaDeduplicationRequired",
            "repeatIntervalMustBeMultipleOfGroupInterval",
            "sendResolvedRequired",
            "firstFiringNotificationMustNotBeSuppressed",
            "firstResolvedNotificationMustNotBeSuppressed",
            "aggregateOperatorAdmissionMayNotInhibitReasonAlerts",
            "alert-engine-replica-failover-does-not-duplicate-incident",
        })
            Assert.Contains(value, policy, StringComparison.Ordinal);

        Assert.Contains("notification incident groupBy", validator, StringComparison.Ordinal);
        Assert.Contains("notification repeat interval must be an integer multiple", validator, StringComparison.Ordinal);
        Assert.Contains("test_rejects_disabled_cross_replica_notification_deduplication", mutationTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_first_resolved_notification_suppression", mutationTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_aggregate_alert_inhibition_of_reason_alerts", mutationTests, StringComparison.Ordinal);
    }

    [Fact]
    public void ListenerAlertPolicy_RequiresHardenedNotificationRouteSecurity()
    {
        var policy = ReadRepositoryFile(
            "deploy/observability/listener-connection-admission-policy.json");
        var validator = ReadRepositoryFile(
            "tools/ci/validate_listener_connection_admission_policy.py");
        var mutationTests = ReadRepositoryFile(
            "tools/ci/tests/test_listener_connection_admission_policy_contract.py");

        foreach (var value in new[]
        {
            "routeSecurity",
            "insecureSkipVerifyForbidden",
            "proxyFromEnvironmentForbidden",
            "inlineSecretsForbidden",
            "forbiddenSensitiveFields",
            "receiverMustTolerateDuplicateDeliveryAfterAmbiguousFailure",
            "failedReloadMustRetainLastKnownGoodConfig",
            "secretVersionIdentifierWithoutSecretValueRequired",
        })
            Assert.Contains(value, policy, StringComparison.Ordinal);

        Assert.Contains("notification endpoint policy", validator, StringComparison.Ordinal);
        Assert.Contains("notification payload forbidden fields", validator, StringComparison.Ordinal);
        Assert.Contains("test_rejects_notification_receiver_skip_verify", mutationTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_inline_notification_credentials", mutationTests, StringComparison.Ordinal);
        Assert.Contains("test_rejects_notification_reload_without_last_known_good", mutationTests, StringComparison.Ordinal);
    }

    [Fact]
    public void ListenerAlertPolicy_RequiresDnsRebindingSafeNotificationRouteResolution()
    {
        var policy = ReadRepositoryFile(
            "deploy/observability/listener-connection-admission-policy.json");
        var validator = ReadRepositoryFile(
            "tools/ci/validate_listener_connection_admission_policy.py");
        var mutationTests = ReadRepositoryFile(
            "tools/ci/tests/test_listener_connection_admission_policy_contract.py");

        foreach (var value in new[]
        {
            "resolvedAddressPolicy",
            "trustedResolverBoundaryRequired",
            "allResolvedAddressesMustBeApproved",
            "reject-entire-resolution",
            "validatedAddressMustBeDialedWithoutSecondResolution",
            "connectedPeerAddressMustMatchValidatedAddress",
            "ipv4AndIpv6ValidationRequired",
            "loopbackLinkLocalAndMetadataEndpointsForbidden",
            "dnsRebindingProtectionRequired",
            "staleDnsAnswerFallbackForbidden",
            "directIpFallbackForbidden",
            "tlsServerNameAndHttpHostMustUseReviewedHostname",
            "resolutionOrEgressValidationFailureDisposition",
            "not-healthy",
        })
            Assert.Contains(value, policy, StringComparison.Ordinal);

        Assert.Contains("notification resolved-address policy", validator, StringComparison.Ordinal);
        Assert.Contains("notification mixed DNS answer disposition", validator, StringComparison.Ordinal);
        Assert.Contains("notification resolution or egress validation failure disposition", validator,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_notification_mixed_dns_answer_subset_fallback", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_notification_validated_address_second_resolution", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_notification_connected_peer_address_mismatch_acceptance", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_notification_resolver_failure_as_healthy", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_missing_notification_dns_rebinding_scenario", mutationTests,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ListenerAlertPolicy_RequiresAuthenticatedReplaySafeNotificationMessages()
    {
        var policy = ReadRepositoryFile(
            "deploy/observability/listener-connection-admission-policy.json");
        var validator = ReadRepositoryFile(
            "tools/ci/validate_listener_connection_admission_policy.py");
        var mutationTests = ReadRepositoryFile(
            "tools/ci/tests/test_listener_connection_admission_policy_contract.py");

        foreach (var value in new[]
        {
            "messageAuthenticityPolicy",
            "rfc9421-hmac-sha256/v1",
            "contentDigestAlgorithm",
            "hmac-sha256",
            "coding-agent-notification/v1",
            "x-coding-agent-delivery-id",
            "nonceMustBeUniquePerHttpAttempt",
            "deliveryIdStableAcrossAmbiguousRetries",
            "ambiguousRetryMustUseFreshSignatureAndNonce",
            "receiverMustVerifyDigestAndSignatureBeforeParsingOrProcessing",
            "constantTimeSignatureComparisonRequired",
            "receiverReplayCacheRequired",
            "receiverIdempotencyStoreRequired",
            "acknowledge-without-reprocessing",
            "sameDeliveryIdDifferentDigestDisposition",
            "signatureFreshnessReplayOrIdempotencyFailureDisposition",
            "not-healthy",
        })
            Assert.Contains(value, policy, StringComparison.Ordinal);

        Assert.Contains("notification message authenticity policy", validator, StringComparison.Ordinal);
        Assert.Contains("notification replay cache retention must cover signature age", validator,
            StringComparison.Ordinal);
        Assert.Contains("notification idempotency retention must cover the configured repeat interval", validator,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_notification_signature_covered_component_removal", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_ambiguous_retry_without_fresh_signature_nonce", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_duplicate_delivery_id_different_digest_acceptance", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_notification_authenticity_runbook_removal", mutationTests,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ListenerAlertPolicy_RequiresFailClosedNotificationSigningKeyLifecycle()
    {
        var policy = ReadRepositoryFile(
            "deploy/observability/listener-connection-admission-policy.json");
        var validator = ReadRepositoryFile(
            "tools/ci/validate_listener_connection_admission_policy.py");
        var mutationTests = ReadRepositoryFile(
            "tools/ci/tests/test_listener_connection_admission_policy_contract.py");

        foreach (var value in new[]
        {
            "signingKeyLifecyclePolicy",
            "versionedKeyIdRequired",
            "keyIdMustBindExactSecretVersion",
            "keyAndAlgorithmAllowlistMustBeStatic",
            "remoteKeyDiscoveryFromRequestForbidden",
            "singleActiveSigningKeyRequired",
            "newSignaturesMustUseActiveKey",
            "maximumAcceptedVerificationKeys",
            "twoPhaseRotationRequired",
            "rotationOverlapSeconds",
            "oldKeySigningForbiddenAfterActivation",
            "oldKeyVerificationForbiddenAfterOverlap",
            "forcedRevocationBypassesOverlap",
            "revokedKeyMustBeRejectedImmediately",
            "secretVersionRollbackForbidden",
            "failedNonRevocationReloadMustRetainLastKnownGood",
            "failedRevocationReloadMustStopSigningAndBecomeNotHealthy",
            "keyValuesForbiddenInLogsMetricsAndEvidence",
            "keyStoreReloadOrRevocationStateUncertainDisposition",
            "not-healthy",
        })
            Assert.Contains(value, policy, StringComparison.Ordinal);

        Assert.Contains("notification signing key lifecycle policy", validator, StringComparison.Ordinal);
        Assert.Contains("notification signing key overlap must cover signature age", validator,
            StringComparison.Ordinal);
        Assert.Contains("notification signing key overlap must not exceed replay cache retention", validator,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_request_driven_remote_key_discovery", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_failed_revocation_reload_that_keeps_signing", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_notification_key_lifecycle_runbook_removal", mutationTests,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ListenerAlertPolicy_RequiresLeastPrivilegeNotificationSigningKeyCustody()
    {
        var policy = ReadRepositoryFile(
            "deploy/observability/listener-connection-admission-policy.json");
        var validator = ReadRepositoryFile(
            "tools/ci/validate_listener_connection_admission_policy.py");
        var mutationTests = ReadRepositoryFile(
            "tools/ci/tests/test_listener_connection_admission_policy_contract.py");

        foreach (var value in new[]
        {
            "signingKeyCustodyPolicy",
            "externalSecretStoreRequired",
            "plaintextEnvironmentVariableForbidden",
            "configMapRepositoryOrImageStorageForbidden",
            "exactSecretVersionReadRequired",
            "unversionedOrLatestAliasFallbackForbidden",
            "workloadBoundIdentityRequired",
            "leastPrivilegeSecretGetOnlyRequired",
            "secretListWatchOrEnumeratePermissionForbidden",
            "signerReceiverAndTransportCredentialIdentitySeparationRequired",
            "keyMaterialMayExistOnlyInSignerProcessMemory",
            "maximumInMemoryLeaseSeconds",
            "discardOnRotationRevocationOrShutdownRequired",
            "coreCrashAndDiagnosticDumpExposureForbidden",
            "plaintextSwapOrPagefileExposureForbidden",
            "auditMetadataAllowlist",
            "retain-bounded-last-known-good-and-not-healthy",
            "stop-signing-and-not-healthy",
        })
            Assert.Contains(value, policy, StringComparison.Ordinal);

        Assert.Contains("notification signing key custody policy", validator, StringComparison.Ordinal);
        Assert.Contains("notification signing key memory lease must not exceed signature age", validator,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_uncertain_signer_identity_that_keeps_signing", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_missing_notification_signing_key_dump_exposure_fault", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_notification_signing_key_custody_runbook_removal", mutationTests,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ListenerAlertPolicy_RequiresStrongIndependentlyGeneratedNotificationSigningKeys()
    {
        var policy = ReadRepositoryFile(
            "deploy/observability/listener-connection-admission-policy.json");
        var validator = ReadRepositoryFile(
            "tools/ci/validate_listener_connection_admission_policy.py");
        var mutationTests = ReadRepositoryFile(
            "tools/ci/tests/test_listener_connection_admission_policy_contract.py");

        foreach (var value in new[]
        {
            "signingKeyStrengthPolicy",
            "hmac-sha256-256-bit-random/v1",
            "approved-secret-store-or-cryptographic-module",
            "cryptographicallySecureRandomGenerationRequired",
            "minimumEntropyBits",
            "decodedKeyBytes",
            "base64-rfc4648-canonical",
            "canonicalPaddingRequired",
            "whitespaceOrAlternateAlphabetForbidden",
            "humanChosenPasswordPassphraseOrDictionaryMaterialForbidden",
            "callerSuppliedArbitraryTextForbidden",
            "derivationFromPublicLowEntropyOrPriorKeyMaterialForbidden",
            "independentGenerationPerSecretVersionRequired",
            "reuseAcrossSecretVersionsEnvironmentsTenantsPurposesOrTransportCredentialsForbidden",
            "keyHashFingerprintOrCheckValueExposureForbidden",
            "generationProvenanceEvidenceRequired",
            "generationEvidenceAllowlist",
            "invalidWeakReusedOrUnverifiableKeyDisposition",
            "reject-and-not-healthy",
        })
            Assert.Contains(value, policy, StringComparison.Ordinal);

        Assert.Contains("notification signing key strength policy", validator,
            StringComparison.Ordinal);
        Assert.Contains("notification signing key entropy bits must exactly match decoded key bytes", validator,
            StringComparison.Ordinal);
        Assert.Contains("notification signing key entropy must be at least 256 bits for HMAC-SHA256", validator,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_cross_boundary_signing_key_reuse", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_missing_signing_key_noncanonical_encoding_fault", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_notification_signing_key_generation_strength_runbook_removal", mutationTests,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ListenerAlertPolicy_RequiresStrictNotificationSignatureBaseCanonicalization()
    {
        var policy = ReadRepositoryFile(
            "deploy/observability/listener-connection-admission-policy.json");
        var validator = ReadRepositoryFile(
            "tools/ci/validate_listener_connection_admission_policy.py");
        var mutationTests = ReadRepositoryFile(
            "tools/ci/tests/test_listener_connection_admission_policy_contract.py");

        foreach (var value in new[]
        {
            "signatureBaseCanonicalizationPolicy",
            "rfc9421-rfc9651-strict-signature-base/v1",
            "signatureLabel",
            "coding-agent-notification",
            "rawDuplicateDictionaryKeysOrParametersForbidden",
            "requiredCoveredComponentsInOrder",
            "requiredSingleInstanceCoveredFields",
            "requiredSignatureParametersInOrder",
            "signatureParamsMustBeFinalBaseLine",
            "signatureBaseMustHaveNoTrailingLineSeparator",
            "receiverMustDeriveComponentsFromReceivedTargetMessage",
            "forwardedOrReconstructedTargetFallbackForbidden",
            "signAfterFinalRoutingAndHeaderMaterializationRequired",
            "postSigningCoveredComponentMutationForbidden",
            "rewritingIntermediaryMustVerifyThenResignWithDistinctKeyRequired",
            "malformedAmbiguousDuplicateUnknownOrUnresolvedInputDisposition",
            "reject-and-not-healthy",
        })
            Assert.Contains(value, policy, StringComparison.Ordinal);

        Assert.Contains("notification signature-base canonicalization policy", validator,
            StringComparison.Ordinal);
        Assert.Contains("notification signature-base covered-component order must match", validator,
            StringComparison.Ordinal);
        Assert.Contains("notification signature-base single-instance fields must exactly match", validator,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_raw_duplicate_dictionary_or_parameter_normalization", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_signature_params_before_final_base_line", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_rewriting_intermediary_without_distinct_resign", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_notification_signature_base_runbook_removal", mutationTests,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ListenerAlertPolicy_RequiresStrictContentDigestAndBoundedBodyVerification()
    {
        var policy = ReadRepositoryFile(
            "deploy/observability/listener-connection-admission-policy.json");
        var validator = ReadRepositoryFile(
            "tools/ci/validate_listener_connection_admission_policy.py");
        var mutationTests = ReadRepositoryFile(
            "tools/ci/tests/test_listener_connection_admission_policy_contract.py");

        foreach (var value in new[]
        {
            "contentDigestVerificationPolicy",
            "rfc9530-rfc9651-sha256-strict-content-digest/v1",
            "exactlyOneDigestMemberRequired",
            "digestMemberValueType",
            "decodedDigestBytes",
            "singleContentDigestFieldInstanceRequired",
            "rawDuplicateDictionaryKeysOrParametersForbidden",
            "structuredFieldParsingMustConsumeEntireFieldValue",
            "digestMemberParametersForbidden",
            "canonicalByteSequenceSerializationRequired",
            "trailerContentDigestForbidden",
            "contentEncodingForbidden",
            "received-representation-data-after-transfer-coding-removal-before-any-content-decoding",
            "boundedStreamingOrBufferingRequired",
            "maximumNotificationBodyBytes",
            "chunkedOrUnknownLengthStillSubjectToExactStreamingLimit",
            "oversizeBodyMustBeRejectedBeforeUnboundedAllocation",
            "malformedMismatchedUnsupportedOversizedOrUnverifiableDisposition",
            "reject-and-not-healthy",
        })
            Assert.Contains(value, policy, StringComparison.Ordinal);

        Assert.Contains("notification content-digest verification policy", validator,
            StringComparison.Ordinal);
        Assert.Contains("notification content-digest SHA-256 value must decode to exactly 32 bytes", validator,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_every_content_digest_verification_field_drift", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_missing_content_digest_oversize_fault", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_content_digest_runbook_drill_removal", mutationTests,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ListenerAlertPolicy_RequiresStrictJsonMediaTypeAndExactEnvelopeValidation()
    {
        var policy = ReadRepositoryFile(
            "deploy/observability/listener-connection-admission-policy.json");
        var validator = ReadRepositoryFile(
            "tools/ci/validate_listener_connection_admission_policy.py");
        var mutationTests = ReadRepositoryFile(
            "tools/ci/tests/test_listener_connection_admission_policy_contract.py");

        foreach (var value in new[]
        {
            "notificationPayloadValidationPolicy",
            "rfc8259-rfc9110-strict-json-payload/v1",
            "singleContentTypeFieldInstanceRequired",
            "contentTypeParametersForbidden",
            "mimeSniffingForbidden",
            "duplicateObjectMemberNamesForbiddenAtEveryDepth",
            "duplicateNamesMustBeRejectedBeforeObjectMaterialization",
            "unpairedUnicodeSurrogatesForbidden",
            "nonFiniteOrNonRfc8259NumbersForbidden",
            "maximumJsonNestingDepth",
            "maximumJsonTokens",
            "maximumAggregateStringUtf8Bytes",
            "schemaValidationBeforeReplayOrIdempotencyStateMutationRequired",
            "coding-agent-notification-envelope-json/v1",
            "directNativeAlertmanagerWebhookForbidden",
            "alertmanagerInputMustBeValidatedAndNormalizedBeforeDigestAndSignature",
            "reject-and-not-healthy",
        })
            Assert.Contains(value, policy, StringComparison.Ordinal);

        Assert.Contains("notification payload validation policy", validator,
            StringComparison.Ordinal);
        Assert.Contains("notification envelope token count must match the strict JSON token limit", validator,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_every_notification_payload_validation_field_drift", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_every_notification_envelope_policy_field_drift", mutationTests,
            StringComparison.Ordinal);
        Assert.Contains("test_rejects_notification_json_runbook_drill_removal", mutationTests,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ApiHost_BlocksAmbientForwardedHeadersAndDisablesCrossRequestStringReuse()
    {
        var program = ReadRepositoryFile("src/CodingAgent.Api/Program.cs");
        var policy = ReadRepositoryFile(
            "src/CodingAgent.Api/Configuration/AgentForwardedHeadersStartupPolicy.cs");
        var kubernetesValidator = ReadRepositoryFile(
            "tools/ci/validate_kubernetes_production_contract.py");
        const string preBuilderCall =
            "AgentForwardedHeadersStartupPolicy.RejectAmbientEnvironmentEnablement();";
        const string builderCall = "WebApplication.CreateBuilder(args)";
        const string postBuilderCall =
            "AgentForwardedHeadersStartupPolicy.RejectAmbientConfigurationEnablement(builder.Configuration);";

        foreach (var variableName in new[]
        {
            "ASPNETCORE_FORWARDEDHEADERS_ENABLED",
            "DOTNET_FORWARDEDHEADERS_ENABLED",
            "ForwardedHeaders_Enabled",
        })
        {
            Assert.Contains(variableName, policy, StringComparison.Ordinal);
            Assert.Contains(variableName, kubernetesValidator, StringComparison.Ordinal);
        }

        Assert.Contains("""string.Equals("true", value, StringComparison.OrdinalIgnoreCase)""", policy,
            StringComparison.Ordinal);
        Assert.Contains(preBuilderCall, program, StringComparison.Ordinal);
        Assert.Contains(postBuilderCall, program, StringComparison.Ordinal);
        AssertAppearsBefore(program, preBuilderCall, builderCall);
        AssertAppearsBefore(program, builderCall, postBuilderCall);
        Assert.Contains("options.DisableStringReuse = true;", program, StringComparison.Ordinal);
        Assert.DoesNotContain("UseForwardedHeaders(", program, StringComparison.Ordinal);
    }


    [Fact]
    public void ApiHost_FreezesStrictHttp1CrLfBeforeCreatingTheHostBuilder()
    {
        const string switchName =
            "Microsoft.AspNetCore.Server.Kestrel.DisableHttp1LineFeedTerminators";
        var program = ReadRepositoryFile("src/CodingAgent.Api/Program.cs");
        var policy = ReadRepositoryFile(
            "src/CodingAgent.Api/Configuration/AgentKestrelAppContextPolicy.cs");
        var project = System.Xml.Linq.XDocument.Parse(
            ReadRepositoryFile("src/CodingAgent.Api/CodingAgent.Api.csproj"));

        Assert.Contains(switchName, policy, StringComparison.Ordinal);
        Assert.Contains(
            "AppContext.SetSwitch(DisableHttp1LineFeedTerminatorsSwitchName, isEnabled: true)",
            policy,
            StringComparison.Ordinal);
        Assert.Contains("AgentKestrelAppContextPolicy.Apply();", program, StringComparison.Ordinal);
        AssertAppearsBefore(
            program,
            "AgentKestrelAppContextPolicy.Apply();",
            "WebApplication.CreateBuilder(args)");

        var runtimeOption = Assert.Single(project.Descendants("RuntimeHostConfigurationOption"),
            element => string.Equals((string?)element.Attribute("Include"), switchName, StringComparison.Ordinal));
        Assert.Equal("true", (string?)runtimeOption.Attribute("Value"));
    }

    private static void AssertHardenedBashStartupBoundary(string job)
    {
        const string shellBoundary =
            "    defaults:\n" +
            "      run:\n" +
            "        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}\n";

        Assert.Contains(shellBoundary, job, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(job, "(?m)^      BASH_ENV: \"\"$", RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(job, "(?m)^      ENV: \"\"$", RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(job, @"(?m)^        shell:", RegexOptions.CultureInvariant));
        Assert.DoesNotContain("        shell: bash\n", job, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(job, "(?m)^      BASH_ENV: \"\"$", RegexOptions.CultureInvariant));
        Assert.Single(Regex.Matches(job, "(?m)^      ENV: \"\"$", RegexOptions.CultureInvariant));
    }

    private static string ReadRepositoryFile(params string[] pathSegments) =>
        File.ReadAllText(Path.Combine([RepositoryTestPaths.FindRepositoryRoot(), .. pathSegments]));

    private static string ReadWorkflow(string fileName) =>
        File.ReadAllText(Path.Combine(RepositoryTestPaths.FindRepositoryRoot(), ".github", "workflows", fileName))
            .Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string ReadStep(string job, string stepName)
    {
        var header = $"      - name: {stepName}\n";
        var start = job.IndexOf(header, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Required workflow step was not found: {stepName}");

        var searchStart = start + header.Length;
        var nextStep = Regex.Match(
            job[searchStart..],
            @"(?m)^      -(?:\s|$)",
            RegexOptions.CultureInvariant);
        var end = nextStep.Success ? searchStart + nextStep.Index : job.Length;
        return job[start..end];
    }

    private static string ReadJob(string workflow, string jobName)
    {
        var header = $"  {jobName}:\n";
        var start = workflow.IndexOf(header, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Required workflow job was not found: {jobName}");

        var searchStart = start + header.Length;
        var nextJob = Regex.Match(
            workflow[searchStart..],
            @"(?m)^  [A-Za-z0-9_-]+:\s*$",
            RegexOptions.CultureInvariant);
        var end = nextJob.Success ? searchStart + nextJob.Index : workflow.Length;
        return workflow[start..end];
    }

    private static void AssertAppearsBefore(string source, string first, string second)
    {
        var firstIndex = source.IndexOf(first, StringComparison.Ordinal);
        var secondIndex = source.IndexOf(second, StringComparison.Ordinal);

        Assert.True(firstIndex >= 0, $"Required workflow fragment was not found: {first}");
        Assert.True(secondIndex >= 0, $"Required workflow fragment was not found: {second}");
        Assert.True(firstIndex < secondIndex, $"Workflow fragment '{first}' must appear before '{second}'.");
    }

    private static void AssertStepImmediatelyBefore(string job, string firstStepName, string secondStepName)
    {
        var firstHeader = $"      - name: {firstStepName}\n";
        var secondHeader = $"      - name: {secondStepName}\n";
        var firstIndex = job.IndexOf(firstHeader, StringComparison.Ordinal);
        var secondIndex = job.IndexOf(secondHeader, StringComparison.Ordinal);

        Assert.True(firstIndex >= 0, $"Required workflow step was not found: {firstStepName}");
        Assert.True(secondIndex >= 0, $"Required workflow step was not found: {secondStepName}");
        var searchStart = firstIndex + firstHeader.Length;
        var nextStep = Regex.Match(
            job[searchStart..],
            @"(?m)^      -(?:\s|$)",
            RegexOptions.CultureInvariant);
        Assert.True(nextStep.Success, $"Workflow step '{firstStepName}' must be followed by '{secondStepName}'.");
        Assert.Equal(secondIndex, searchStart + nextStep.Index);
    }

}


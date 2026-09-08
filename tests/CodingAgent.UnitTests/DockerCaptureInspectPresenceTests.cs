using System.Text.Json.Nodes;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed partial class ExecutionBackendTests
{
    public static IEnumerable<object[]> DockerInspectScalarCases()
    {
        foreach (var (section, field) in new[]
        {
            ("HostConfig", "Privileged"),
            ("HostConfig", "AutoRemove"),
            ("HostConfig", "ReadonlyRootfs"),
            ("HostConfig", "PublishAllPorts"),
            ("State", "Running"),
            ("State", "ExitCode")
        })
        {
            foreach (var mutation in new[] { "missing", "null", "miscased", "wrong-type" })
            {
                foreach (var cleanup in new[] { false, true })
                    yield return [section, field, mutation, cleanup];
            }
        }
    }

    [Theory]
    [MemberData(nameof(DockerInspectScalarCases))]
    public async Task DockerInspectBoundary_RequiredScalarCannotBeSynthesized(
        string section, string field, string mutation, bool cleanup)
    {
        const string operationId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: 0);
        var document = JsonNode.Parse(evidence.InspectJson)!.AsArray();
        var properties = document[0]![section]!.AsObject();
        var value = properties[field]!.DeepClone();
        switch (mutation)
        {
            case "missing": Assert.True(properties.Remove(field)); break;
            case "null": properties[field] = null; break;
            case "miscased":
                Assert.True(properties.Remove(field));
                properties[field.ToLowerInvariant()] = value;
                break;
            case "wrong-type": properties[field] = "untrusted-provider-marker"; break;
            default: throw new InvalidOperationException("Unknown test mutation.");
        }
        var runner = CaptureReconciliationRunner(evidence with { InspectJson = document.ToJsonString() });
        var backend = CreateDockerBackend(options, runner);

        if (cleanup)
        {
            var error = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                backend.CleanupExternalExecutionAsync(DurableCommand(operationId),
                    $"command://{operationId}", CancellationToken.None));
            Assert.Equal("Durable Docker cleanup found a conflicting container identity.", error.Message);
        }
        else
        {
            var result = await backend.ReconcileAsync(DurableCommand(operationId),
                $"command://{operationId}", CancellationToken.None);
            Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, result.Status);
            Assert.Equal("container-inspect-invalid-json", result.ErrorCode);
            Assert.Null(result.Result);
        }

        AssertInspectStoppedBeforeEffects(runner, 2);
    }

    public static IEnumerable<object[]> DockerInspectShapeCases()
    {
        foreach (var (mutation, error) in new[]
        {
            ("container-null", "container-inspect-cardinality-invalid"),
            ("mount-null", "container-inspect-mounts-mismatch"),
            ("tmpfs-null", "container-inspect-mounts-mismatch"),
            ("network-null", "container-inspect-network-mismatch"),
            ("network-string", "container-inspect-network-mismatch"),
            ("network-array", "container-inspect-network-mismatch")
        })
        {
            foreach (var cleanup in new[] { false, true })
                yield return [mutation, error, cleanup];
        }
    }

    [Theory]
    [MemberData(nameof(DockerInspectShapeCases))]
    public async Task DockerInspectBoundary_InvalidShapeIsConflictNotRuntimeFault(
        string mutation, string errorCode, bool cleanup)
    {
        const string operationId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: 0);
        var document = JsonNode.Parse(evidence.InspectJson)!.AsArray();
        var container = document[0]!;
        switch (mutation)
        {
            case "container-null": document[0] = null; break;
            case "mount-null": container["Mounts"]![0] = null; break;
            case "tmpfs-null": container["HostConfig"]!["Tmpfs"]!["/tmp"] = null; break;
            case "network-null": container["NetworkSettings"]!["Networks"]!["none"] = null; break;
            case "network-string": container["NetworkSettings"]!["Networks"]!["none"] = "untrusted-provider-marker"; break;
            case "network-array": container["NetworkSettings"]!["Networks"]!["none"] = new JsonArray(); break;
            default: throw new InvalidOperationException("Unknown test mutation.");
        }
        var runner = CaptureReconciliationRunner(evidence with { InspectJson = document.ToJsonString() });
        var backend = CreateDockerBackend(options, runner);

        if (cleanup)
        {
            var error = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                backend.CleanupExternalExecutionAsync(DurableCommand(operationId),
                    $"command://{operationId}", CancellationToken.None));
            Assert.Equal("Durable Docker cleanup found a conflicting container identity.", error.Message);
        }
        else
        {
            var result = await backend.ReconcileAsync(DurableCommand(operationId),
                $"command://{operationId}", CancellationToken.None);
            Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, result.Status);
            Assert.Equal(errorCode, result.ErrorCode);
            Assert.Null(result.Result);
        }

        AssertInspectStoppedBeforeEffects(runner, 2);
    }

    [Theory]
    [InlineData("reconcile", 5)]
    [InlineData("dispatch", 3)]
    [InlineData("cleanup", 4)]
    public async Task DockerInspectBoundary_NullVolumeEntryCannotAuthorizeReadRunOrRemoval(string operation, int calls)
    {
        const string operationId = "cccccccccccccccccccccccccccccccc";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: 0);
        var runner = operation switch
        {
            "reconcile" => CaptureReconciliationRunner(evidence, resultVolumeInspect: Success("[null]")),
            "dispatch" => new RecordingProcessRunner(Success(evidence.ResultVolume), Success(evidence.ResultVolume), Success("[null]")),
            "cleanup" => new RecordingProcessRunner(Success(), Success(), Success(evidence.ResultVolume), Success("[null]")),
            _ => throw new InvalidOperationException("Unknown test operation.")
        };
        var backend = CreateDockerBackend(options, runner);
        if (operation == "reconcile")
        {
            var result = await backend.ReconcileAsync(DurableCommand(operationId),
                $"command://{operationId}", CancellationToken.None);
            Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, result.Status);
            Assert.Equal("result-volume-inspect-cardinality-invalid", result.ErrorCode);
            Assert.Null(result.Result);
        }
        else if (operation == "dispatch")
        {
            var error = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                backend.ExecuteAsync(DurableCommand(operationId), CancellationToken.None));
            Assert.Equal("Docker durable result volume identity conflicts with the logical command.", error.Message);
        }
        else
        {
            var error = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                backend.CleanupExternalExecutionAsync(DurableCommand(operationId),
                    $"command://{operationId}", CancellationToken.None));
            Assert.Equal("Docker result volume cleanup found a conflicting identity.", error.Message);
        }
        // Dispatch has already created its result volume; rejection must stop before container run.
        AssertInspectStoppedBeforeEffects(runner, calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(23)]
    public async Task DockerInspectBoundary_ExplicitScalarEvidencePreservesVerifiedResult(int exitCode)
    {
        const string operationId = "dddddddddddddddddddddddddddddddd";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: exitCode);
        var runner = CaptureReconciliationRunner(evidence);
        var result = await CreateDockerBackend(options, runner).ReconcileAsync(DurableCommand(operationId),
            $"command://{operationId}", CancellationToken.None);
        Assert.Equal(CommandDispatchReconciliationStatus.Completed, result.Status);
        var command = Assert.IsType<CommandResult>(result.Result);
        Assert.Equal(exitCode, command.ExitCode);
        Assert.Equal(exitCode == 0 ? CommandExecutionStatus.Succeeded : CommandExecutionStatus.Failed, command.Status);
        Assert.Equal(evidence.StandardOutput, command.StandardOutput);
        Assert.Equal(evidence.StandardError, command.StandardError);
        Assert.Equal(8, runner.Invocations.Count);
        AssertNoDockerLogs(runner);
    }

    [Fact]
    public async Task DockerInspectBoundary_ExplicitRunningEvidenceDoesNotReadReceipt()
    {
        const string operationId = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "running", running: true, exitCode: 0);
        var runner = CaptureReconciliationRunner(evidence);
        var result = await CreateDockerBackend(options, runner).ReconcileAsync(DurableCommand(operationId),
            $"command://{operationId}", CancellationToken.None);
        Assert.Equal(CommandDispatchReconciliationStatus.Running, result.Status);
        Assert.Equal("container-running", result.ErrorCode);
        Assert.Null(result.Result);
        AssertInspectStoppedBeforeEffects(runner, 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DockerInspectBoundary_NativeOptionalNullableFieldsKeepExistingMeaning(bool explicitNull)
    {
        const string operationId = "ffffffffffffffffffffffffffffffff";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: 0);
        var document = JsonNode.Parse(evidence.InspectJson)!.AsArray();
        var host = document[0]!["HostConfig"]!.AsObject();
        foreach (var field in new[] { "OomKillDisable", "Init" })
        {
            if (explicitNull) host[field] = null;
            else Assert.True(host.Remove(field));
        }
        var runner = CaptureReconciliationRunner(evidence with { InspectJson = document.ToJsonString() });
        var result = await CreateDockerBackend(options, runner).ReconcileAsync(DurableCommand(operationId),
            $"command://{operationId}", CancellationToken.None);
        Assert.Equal(CommandDispatchReconciliationStatus.Completed, result.Status);
        Assert.Equal(0, Assert.IsType<CommandResult>(result.Result).ExitCode);
        Assert.Equal(8, runner.Invocations.Count);
    }

    [Fact]
    public async Task DockerInspectBoundary_DuplicateRequiredScalarRemainsInvalid()
    {
        const string operationId = "11111111111111111111111111111111";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: 0);
        Assert.Contains("\"Privileged\":false", evidence.InspectJson, StringComparison.Ordinal);
        var json = evidence.InspectJson.Replace("\"Privileged\":false", "\"Privileged\":true,\"Privileged\":false", StringComparison.Ordinal);
        var runner = CaptureReconciliationRunner(evidence with { InspectJson = json });
        var result = await CreateDockerBackend(options, runner).ReconcileAsync(DurableCommand(operationId),
            $"command://{operationId}", CancellationToken.None);
        Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, result.Status);
        Assert.Equal("container-inspect-invalid-json", result.ErrorCode);
        Assert.Null(result.Result);
        AssertInspectStoppedBeforeEffects(runner, 2);
    }

    [Theory]
    [InlineData("Privileged", false)]
    [InlineData("Privileged", true)]
    [InlineData("AutoRemove", false)]
    [InlineData("AutoRemove", true)]
    [InlineData("PublishAllPorts", false)]
    [InlineData("PublishAllPorts", true)]
    public async Task DockerInspectBoundary_ExplicitDangerousFlagsRemainRejected(string field, bool cleanup)
    {
        const string operationId = "22222222222222222222222222222222";
        var options = DockerOptions();
        var evidence = DockerEvidence(options, operationId, "exited", running: false, exitCode: 0);
        var document = JsonNode.Parse(evidence.InspectJson)!.AsArray();
        document[0]!["HostConfig"]![field] = true;
        var runner = CaptureReconciliationRunner(evidence with { InspectJson = document.ToJsonString() });
        var backend = CreateDockerBackend(options, runner);
        if (cleanup)
        {
            await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                backend.CleanupExternalExecutionAsync(DurableCommand(operationId),
                    $"command://{operationId}", CancellationToken.None));
        }
        else
        {
            var result = await backend.ReconcileAsync(DurableCommand(operationId),
                $"command://{operationId}", CancellationToken.None);
            Assert.Equal(CommandDispatchReconciliationStatus.IdentityConflict, result.Status);
            Assert.Equal("container-inspect-isolation-mismatch", result.ErrorCode);
            Assert.Null(result.Result);
        }
        AssertInspectStoppedBeforeEffects(runner, 2);
    }

    private static void AssertInspectStoppedBeforeEffects(RecordingProcessRunner runner, int expectedCalls)
    {
        Assert.Equal(expectedCalls, runner.Invocations.Count);
        Assert.All(runner.Cleanups, cleanup => Assert.Null(cleanup));
        Assert.DoesNotContain(runner.Invocations, invocation =>
        {
            var arguments = DockerOperationArguments(invocation);
            return arguments[0] is "run" or "rm" or "logs" ||
                   arguments.Count > 1 && arguments[0] == "volume" && arguments[1] == "rm";
        });
    }
}

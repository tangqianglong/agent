using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Execution;

namespace CodingAgent.UnitTests;

internal static class CommandTargetEnvironmentTestFixture
{
    public static CommandTargetHostEnvironmentDescriptor ValidDockerHostDescriptor(
        CommandTargetHostExecutableDescriptor? git = null) =>
        ValidHostDescriptor(
            [git ?? ValidExecutable("git")]);

    public static CommandTargetHostEnvironmentDescriptor ValidHostDescriptor(
        IReadOnlyList<CommandTargetHostExecutableDescriptor>? executables = null) => new(
        DurableCommandExecutionContractProtocol.HostEnvironmentDescriptorContractId,
        DurableCommandExecutionContractProtocol.HostBackendContractId,
        DurableCommandExecutionContractProtocol.HostLifecycleContractId,
        DurableCommandExecutionContractProtocol.HostCaptureContractId,
        new CommandTargetHostRuntimeDescriptor(
            "Test OS 1.0",
            "X64",
            "X64",
            ".NET 10.0.0",
            "test-x64",
            "10.0.0",
            true),
        CommandTargetEnvironmentContractProtocol.RelevantHostEnvironmentVariableNames
            .Select(name => new CommandTargetHashedEnvironmentEntry(name, false, null))
            .ToArray(),
        executables ??
        [
            ValidExecutable("dotnet", '1', '2'),
            ValidExecutable("git", '3', '4')
        ]);

    public static CommandTargetEnvironmentDescriptor ValidDockerDescriptor(
        CommandTargetHostEnvironmentDescriptor? host = null) => new(
        CommandTargetEnvironmentContractProtocol.DescriptorContractId,
        DurableCommandExecutionContractProtocol.DockerBackend,
        DurableCommandExecutionContractProtocol.RoutingContractId,
        300,
        16_384,
        host ?? ValidDockerHostDescriptor(),
        new CommandTargetDockerEnvironmentDescriptor(
            DurableCommandExecutionContractProtocol.DockerEnvironmentDescriptorContractId,
            DurableCommandExecutionContractProtocol.DockerBackendContractId,
            DurableCommandExecutionContractProtocol.DockerLifecycleContractId,
            DurableCommandExecutionContractProtocol.DockerCaptureContractId,
            "explicit-mtls",
            "docker",
            new string('1', 64),
            new string('9', 64),
            123_456,
            new string('4', 64),
            new string('5', 64),
            new string('6', 64),
            new string('7', 64),
            new string('a', 64),
            1,
            new string('b', 64),
            1,
            new string('c', 64),
            new string('d', 64),
            new string('e', 64),
            new string('f', 64),
            new string('8', 64),
            true,
            true,
            "mcr.microsoft.com/dotnet/sdk@sha256:" + new string('2', 64),
            "production-agent-01",
            new string('3', 64),
            "/workspace",
            "/home/app",
            "1654:1654",
            "none",
            "none",
            "never",
            "local",
            2,
            1,
            2m,
            2_147_483_648,
            256,
            536_870_912,
            true,
            CommandCaptureContract.Schema,
            CommandCaptureContract.ArtifactDirectory));

    public static CommandTargetEnvironmentDescriptor ValidHostTargetDescriptor(
        CommandTargetHostEnvironmentDescriptor? host = null) => new(
        CommandTargetEnvironmentContractProtocol.DescriptorContractId,
        DurableCommandExecutionContractProtocol.HostBackend,
        DurableCommandExecutionContractProtocol.RoutingContractId,
        300,
        16_384,
        host ?? ValidHostDescriptor(),
        null);

    public static CommandTargetHostExecutableDescriptor ValidExecutable(
        string name,
        char pathDigestCharacter = '4',
        char contentDigestCharacter = '5',
        long length = 123_456) => new(
        name,
        new string(pathDigestCharacter, 64),
        new string(contentDigestCharacter, 64),
        length);
}

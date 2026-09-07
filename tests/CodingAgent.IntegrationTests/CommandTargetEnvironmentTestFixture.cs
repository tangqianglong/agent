using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Execution;

namespace CodingAgent.IntegrationTests;

internal static class CommandTargetEnvironmentTestFixture
{
    public static CommandTargetHostEnvironmentDescriptor ValidDockerHostDescriptor(
        CommandTargetHostExecutableDescriptor? git = null) => new(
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
        [git ?? new CommandTargetHostExecutableDescriptor(
            "git",
            new string('4', 64),
            new string('5', 64),
            123_456)]);
}

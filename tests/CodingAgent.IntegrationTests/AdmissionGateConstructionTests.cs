using System.Reflection;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Controllers;
using CodingAgent.Api.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class AdmissionGateConstructionTests
{
    [Theory]
    [InlineData(typeof(AgentController))]
    [InlineData(typeof(AgentJobsController))]
    public void Controllers_RequireSubmissionAdmissionGate(Type controllerType)
    {
        var constructor = Assert.Single(controllerType.GetConstructors(BindingFlags.Instance | BindingFlags.Public));
        var parameter = Assert.Single(
            constructor.GetParameters(),
            item => item.ParameterType == typeof(IAgentSubmissionAdmissionGate));

        Assert.False(parameter.IsOptional);
        Assert.False(parameter.HasDefaultValue);
    }

    [Fact]
    public void Manager_RequiresExplicitNonNullableAdmissionGates()
    {
        var constructor = Assert.Single(
            typeof(AgentJobManager).GetConstructors(BindingFlags.Instance | BindingFlags.Public));
        var nullability = new NullabilityInfoContext();

        foreach (var gateType in new[]
                 {
                     typeof(IWorkerExecutionAdmissionGate),
                     typeof(IAgentSubmissionAdmissionGate)
                 })
        {
            var parameter = Assert.Single(
                constructor.GetParameters(),
                item => item.ParameterType == gateType);

            Assert.False(parameter.IsOptional);
            Assert.False(parameter.HasDefaultValue);
            Assert.Equal(NullabilityState.NotNull, nullability.Create(parameter).ReadState);
        }
    }

    [Fact]
    public void Manager_RejectsMissingSubmissionAdmissionGateDuringConstruction()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var exception = Assert.Throws<ArgumentNullException>(() => new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            CreateFileStore(),
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: null!));

        Assert.Equal("submissionAdmissionGate", exception.ParamName);
    }

    [Fact]
    public void Manager_RejectsMissingWorkerAdmissionGateForWorkerEnabledRoleDuringConstruction()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var exception = Assert.Throws<ArgumentNullException>(() => new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            CreateFileStore(),
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: null!,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission));

        Assert.Equal("workerExecutionAdmissionGate", exception.ParamName);
    }

    [Fact]
    public void Manager_RejectsNonDisabledWorkerGateForApiRole()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var exception = Assert.Throws<InvalidOperationException>(() => new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            CreateFileStore(),
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            hostOptions: new AgentHostOptions { Role = AgentHostRole.Api }));

        Assert.Equal("API-only hosts require the disabled worker execution admission gate.", exception.Message);
    }

    [Theory]
    [InlineData(AgentHostRole.Worker)]
    [InlineData(AgentHostRole.Combined)]
    public void Manager_RejectsDisabledWorkerGateForWorkerEnabledRoles(AgentHostRole role)
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var exception = Assert.Throws<InvalidOperationException>(() => new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            CreateFileStore(),
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: DisabledWorkerExecutionAdmissionGate.Instance,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            hostOptions: new AgentHostOptions { Role = role }));

        Assert.Equal(
            "Worker-enabled host roles cannot use the disabled worker execution admission gate.",
            exception.Message);
    }

    [Fact]
    public async Task DisabledWorkerAdmissionGate_AlwaysDeniesExecution()
    {
        var decision = await DisabledWorkerExecutionAdmissionGate.Instance.CheckAsync(CancellationToken.None);

        Assert.False(decision.CanAcceptWork);
        Assert.Equal(DisabledWorkerExecutionAdmissionGate.ReasonCode, decision.ReasonCode);
        Assert.Equal(DisabledWorkerExecutionAdmissionGate.RetryAfter, decision.RetryAfter);
    }

    private static FileAgentJobStore CreateFileStore() =>
        new(
            Path.Combine(Path.GetTempPath(), "coding-agent-admission-construction", Guid.NewGuid().ToString("N")),
            NullLogger<FileAgentJobStore>.Instance);
}

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.Api.Failpoints;

public static class AgentFailpointServiceCollectionExtensions
{
    /// <summary>
    /// Registers the failpoint abstraction. Enabled failpoints are accepted only in the Testing environment.
    /// Calling this method without configuration registers the disabled no-op implementation.
    /// </summary>
    public static IServiceCollection AddAgentFailpoints(
        this IServiceCollection services,
        IHostEnvironment environment,
        Action<AgentFailpointOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(environment);

        var options = new AgentFailpointOptions();
        configure?.Invoke(options);

        if (options.Enabled && !environment.IsEnvironment("Testing"))
        {
            throw new InvalidOperationException(
                "Enabled agent failpoints are allowed only in the Testing environment. " +
                "Tests that intentionally construct a non-Testing host must use AddAgentFailpointHarnessForTesting.");
        }

        return Register(services, options);
    }

    /// <summary>
    /// Explicitly injects the active harness for tests, including tests that intentionally use a non-Testing host.
    /// This method is the only environment bypass and should never be called by production composition roots.
    /// </summary>
    public static IServiceCollection AddAgentFailpointHarnessForTesting(
        this IServiceCollection services,
        Action<AgentFailpointOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new AgentFailpointOptions { Enabled = true };
        configure(options);

        if (!options.Enabled)
        {
            throw new ArgumentException(
                "The explicit test harness registration must remain enabled.",
                nameof(configure));
        }

        return Register(services, options);
    }

    private static IServiceCollection Register(
        IServiceCollection services,
        AgentFailpointOptions options)
    {
        services.RemoveAll<IAgentFailpoint>();
        services.RemoveAll<IAgentFailpointController>();
        services.RemoveAll<AgentFailpointHarness>();

        if (!options.Enabled)
        {
            services.AddSingleton<IAgentFailpoint>(DisabledAgentFailpoint.Instance);
            return services;
        }

        services.AddSingleton(provider =>
        {
            var logger = provider.GetService<ILoggerFactory>()?
                .CreateLogger(typeof(AgentFailpointHarness).FullName ?? nameof(AgentFailpointHarness))
                ?? NullLogger.Instance;
            return new AgentFailpointHarness(options, logger);
        });
        services.AddSingleton<IAgentFailpoint>(provider => provider.GetRequiredService<AgentFailpointHarness>());
        services.AddSingleton<IAgentFailpointController>(provider => provider.GetRequiredService<AgentFailpointHarness>());
        return services;
    }
}

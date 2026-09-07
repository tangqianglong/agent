using System.Diagnostics;

namespace CodingAgent.Infrastructure.Execution;

internal static class ProcessEnvironmentPolicy
{
    public static void Apply(
        ProcessStartInfo startInfo,
        bool clearInheritedEnvironment,
        IReadOnlyDictionary<string, string?>? environmentVariables)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        if (clearInheritedEnvironment)
            startInfo.Environment.Clear();
        if (environmentVariables is null)
            return;

        foreach (var (name, value) in environmentVariables)
        {
            if (value is null)
                startInfo.Environment.Remove(name);
            else
                startInfo.Environment[name] = value;
        }
    }
}

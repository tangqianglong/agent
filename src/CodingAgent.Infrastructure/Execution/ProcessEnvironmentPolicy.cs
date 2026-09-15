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
        // Validate one captured enumeration before clearing or changing the destination.
        // NUL delimits native entries; '=' separates a variable name from its value.
        List<KeyValuePair<string, string?>>? admittedEntries = null;
        if (environmentVariables is not null)
        {
            admittedEntries = [];
            foreach (var entry in environmentVariables)
            {
                if (string.IsNullOrEmpty(entry.Key) || entry.Key.Contains('=') || entry.Key.Contains('\0'))
                    throw new ArgumentException(
                        "Process environment variable names must be nonempty and contain neither '=' nor NUL.",
                        nameof(environmentVariables));
                if (entry.Value is not null && entry.Value.Contains('\0'))
                    throw new ArgumentException(
                        "Process environment variable values must not contain NUL.", nameof(environmentVariables));
                admittedEntries.Add(entry);
            }
        }
        if (clearInheritedEnvironment)
            startInfo.Environment.Clear();
        if (admittedEntries is null)
            return;

        foreach (var (name, value) in admittedEntries)
        {
            if (value is null)
                startInfo.Environment.Remove(name);
            else
                startInfo.Environment[name] = value;
        }
    }
}

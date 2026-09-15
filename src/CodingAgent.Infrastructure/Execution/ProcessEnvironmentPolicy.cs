using System.Diagnostics;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.Infrastructure.Execution;

internal static class ProcessEnvironmentPolicy
{
    // A raw UTF-16 input budget, independent of canonical JSON bytes or inherited OS entries.
    internal const int MaximumExplicitEnvironmentCharacters = 131_072;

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
            var remainingCharacters = MaximumExplicitEnvironmentCharacters;
            using var enumerator = environmentVariables.GetEnumerator();
            while (enumerator.MoveNext())
            {
                // Bound the actual enumeration, without trusting Count or reading overflow Current.
                if (admittedEntries.Count >= CommandExecutionEnvironmentFingerprintLimits.MaximumEnvironmentVariables)
                    throw new ArgumentException(
                        "Process environment exceeds the maximum entry count.", nameof(environmentVariables));
                var entry = enumerator.Current;
                if (entry.Key?.Length > CommandExecutionEnvironmentFingerprintLimits.MaximumEnvironmentNameCharacters)
                    throw new ArgumentException(
                        "Process environment variable name exceeds the production maximum.", nameof(environmentVariables));
                if (entry.Value?.Length > CommandExecutionEnvironmentFingerprintLimits.MaximumEnvironmentValueCharacters)
                    throw new ArgumentException(
                        "Process environment variable value exceeds the production maximum.", nameof(environmentVariables));
                if (string.IsNullOrEmpty(entry.Key) || entry.Key.Contains('=') || entry.Key.Contains('\0'))
                    throw new ArgumentException(
                        "Process environment variable names must be nonempty and contain neither '=' nor NUL.",
                        nameof(environmentVariables));
                if (entry.Value is not null && entry.Value.Contains('\0'))
                    throw new ArgumentException(
                        "Process environment variable values must not contain NUL.", nameof(environmentVariables));
                // Charge deletions and duplicate names too; the captured input itself is bounded.
                var characters = entry.Key.Length + (entry.Value?.Length ?? 0) + 2;
                if (characters > remainingCharacters)
                    throw new ArgumentException(
                        "Process environment exceeds the explicit character budget.", nameof(environmentVariables));
                remainingCharacters -= characters;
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

namespace CodingAgent.Infrastructure.Execution;

internal static class ProcessPathPolicy
{
    public static void EnsureProcessTransportValid(string? path, string parameterName)
    {
        // Native path transport must not reinterpret a prefix before an embedded terminator.
        if (path?.Contains('\0') == true)
            throw new ArgumentException("Process path must not contain NUL characters.", parameterName);
    }
}

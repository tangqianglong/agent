using System.Text;
using CodingAgent.Application.Abstractions;

namespace CodingAgent.Infrastructure.Tools;

internal static class GitCustodyReadinessLineReader
{
    internal const int MaximumLineChars = 8192;

    internal static async ValueTask<string?> ReadAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var line = new StringBuilder(128);
        var next = new char[1];
        while (true)
        {
            // Check explicitly even when StreamReader can satisfy a read from buffered data.
            cancellationToken.ThrowIfCancellationRequested();
            var read = await reader.ReadAsync(next.AsMemory(), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (read == 0)
                return line.Length == 0 ? null : line.ToString();

            var value = next[0];
            if (value == '\n')
                return line.ToString();
            if (value == '\r')
            {
                // Git report_ok emits a newline (LF or platform CRLF). Do not accept a
                // bare CR before more data as an alternate way to frame a ready response.
                read = await reader.ReadAsync(next.AsMemory(), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (read != 0 && next[0] != '\n')
                    throw new GitWorktreeCustodyUnavailableException(
                        "Git HEAD readiness response has invalid line framing.");
                return line.ToString();
            }

            if (line.Length == MaximumLineChars)
                throw new GitWorktreeCustodyUnavailableException(
                    "Git HEAD readiness response exceeded the line limit.");
            line.Append(value);
        }
    }
}

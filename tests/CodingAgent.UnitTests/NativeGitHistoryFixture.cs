using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

// Test-only native history discovery: no repository, object, ref, index or config writes.
internal sealed record NativeGitHistoryFixture(string Head, string Parent, string Grandparent)
{
    internal const int MaximumHeadParents = 16;
    private const int MaximumOutputLength = 8192;

    public string Resolve(string relation) => relation switch
    {
        "head" => Head,
        "parent" => Parent,
        "grandparent" => Grandparent,
        _ => throw new ArgumentOutOfRangeException(nameof(relation))
    };

    internal static async Task<NativeGitHistoryFixture> ReadAsync(
        Func<string[], CancellationToken, Task<CommandResult>> read,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        token.ThrowIfCancellationRequested();
        var head = await ReadObjectIdAsync(read, "HEAD", token);
        var parents = await ReadParentsAsync(read, head, head, token);
        foreach (var parent in parents)
        {
            // A PR merge's first parent may be root main. Only a valid no-parent
            // row permits moving on; diagnostic or malformed evidence aborts.
            var grandparents = await ReadParentsAsync(read, parent, head, token);
            if (grandparents.Length == 0) continue;
            var grandparent = grandparents[0];
            if (await ReadObjectIdAsync(read, grandparent + "^{commit}", token) != grandparent)
                throw InvalidHistory();
            return new NativeGitHistoryFixture(head, parent, grandparent);
        }
        throw InvalidHistory();
    }

    private static async Task<string[]> ReadParentsAsync(
        Func<string[], CancellationToken, Task<CommandResult>> read, string child, string head, CancellationToken token)
    {
        var line = await ReadLineAsync(read, ["rev-list", "--parents", "--max-count=1", child, "--"], token);
        var fields = line.Split(' ');
        if (fields.Length is < 1 or > MaximumHeadParents + 1 || fields[0] != child ||
            fields.Any(value => value.Length != head.Length || !IsObjectId(value)))
            throw InvalidHistory();
        var parents = fields[1..];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (parents.Any(parent => parent == child || parent == head || !seen.Add(parent)))
            throw InvalidHistory();
        return parents;
    }

    private static async Task<string> ReadObjectIdAsync(
        Func<string[], CancellationToken, Task<CommandResult>> read, string revision, CancellationToken token)
    {
        var line = await ReadLineAsync(read, ["rev-parse", "--verify", revision], token);
        if (!IsObjectId(line)) throw InvalidHistory();
        return line;
    }

    private static async Task<string> ReadLineAsync(
        Func<string[], CancellationToken, Task<CommandResult>> read, string[] arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = await read(arguments, token).WaitAsync(token);
        token.ThrowIfCancellationRequested();
        if (result is null || !result.IsSuccess || result.ExitCode != 0 || result.StandardError != string.Empty ||
            result.StandardOutput is not { Length: > 0 and <= MaximumOutputLength } text || !text.EndsWith('\n'))
            throw InvalidHistory();
        var line = text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2] : text[..^1];
        if (line.IndexOfAny(['\r', '\n', '\0']) >= 0) throw InvalidHistory();
        return line;
    }

    private static bool IsObjectId(string value) => value.Length is 40 or 64 &&
        value.Any(ch => ch != '0') && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static InvalidOperationException InvalidHistory() => new(
        "Native Git history fixture requires complete, bounded commit history with a two-edge path; " +
        "check the mandatory CI checkout fetch-depth: 3. Unavailable or diagnostic evidence is not a skip.");
}

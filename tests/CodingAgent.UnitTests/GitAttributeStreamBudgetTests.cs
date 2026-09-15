using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class GitAttributeStreamBudgetTests
{
    private const string SyntheticPath = "synthetic-attributes";
    private static GitTool Tool(int limit) => new(new RejectShell(), new AgentOptions { MaxIndexFileBytes = limit });
    private static CommandResult? Scan(GitTool tool, Stream stream, CancellationToken token = default)
    {
        var method = typeof(GitTool).GetMethod("ScanAttributeStream", BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(Stream), typeof(string), typeof(CancellationToken)], null);
        Assert.NotNull(method);
        try { return (CommandResult?)method.Invoke(tool, [stream, SyntheticPath, token]); }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }
    private static void AssertLimit(CommandResult? result)
    {
        Assert.NotNull(result);
        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Equal("safety-check", result.Arguments);
        Assert.Equal($"Git attributes 文件超过安全扫描上限：{SyntheticPath}", result.StandardError);
    }
    public static IEnumerable<object[]> Budgets()
    {
        foreach (var limit in new[] { 0, 1, 7, 1023, 1024, 2048 })
            foreach (var chunk in new[] { 1, 3, 1024 }) yield return [limit, chunk];
    }

    [Theory, MemberData(nameof(Budgets))]
    public void ActualBytesCannotExceedBudgetPlusOneDetectionByte(int limit, int chunk)
    {
        using var stream = new ProbeStream(Enumerable.Repeat((byte)'#', limit + 9).ToArray(), chunk);
        var result = Scan(Tool(limit), stream);
        AssertLimit(result);
        Assert.InRange(stream.Delivered, 1L, (long)limit + 1);
        Assert.True(stream.MaxRequested <= (long)limit + 1);
        Assert.False(stream.Disposed);
        Assert.Equal(0, stream.MetadataReads);
    }

    [Theory, InlineData(0), InlineData(7), InlineData(1024)]
    public void GrowingCommentWithoutNewlineHitsBudgetBeforeFiniteEscapeGuard(int limit)
    {
        using var stream = new ProbeStream(null, 3) { EscapeAfter = limit + 2048 };
        CommandResult? result = null;
        var error = Record.Exception(() => result = Scan(Tool(limit), stream));
        Assert.Null(error);
        AssertLimit(result);
        Assert.Equal((long)limit + 1, stream.Delivered);
        Assert.False(stream.EscapeReached);
        Assert.False(stream.Disposed);
    }

    [Theory, MemberData(nameof(Budgets))]
    public void ExactLimitStillRequiresAndAcceptsObservedEof(int limit, int chunk)
    {
        using var stream = new ProbeStream(Enumerable.Repeat((byte)'#', limit).ToArray(), chunk);
        Assert.Null(Scan(Tool(limit), stream));
        Assert.Equal(limit, stream.Delivered);
        Assert.True(stream.EofObserved);
        Assert.False(stream.Disposed);
        Assert.Equal(0, stream.MetadataReads);
    }

    [Theory, InlineData("zero"), InlineData("small"), InlineData("huge"), InlineData("nonseekable")]
    public void MetadataCannotAuthorizeBytesOutsideTheReadBudget(string metadata)
    {
        using var stream = new ProbeStream(Encoding.UTF8.GetBytes("# harmless comment\n"), 2) { Metadata = metadata };
        AssertLimit(Scan(Tool(7), stream));
        Assert.Equal(8, stream.Delivered);
        Assert.Equal(0, stream.MetadataReads);
    }

    [Theory]
    [InlineData("before", 1)]
    [InlineData("before", 1024)]
    [InlineData("during", 1)]
    [InlineData("during", 1024)]
    [InlineData("eof", 1)]
    [InlineData("eof", 1024)]
    public void CancellationBeforeDuringOrAtEofCannotProduceAdmission(string phase, int chunk)
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new ProbeStream(Encoding.UTF8.GetBytes("# safe\n# still safe\n"), chunk);
        if (phase == "before") cancellation.Cancel();
        else stream.AfterRead = read => { if (phase == "during" && read > 0 || phase == "eof" && read == 0) cancellation.Cancel(); };
        Assert.ThrowsAny<OperationCanceledException>(() => Scan(Tool(64), stream, cancellation.Token));
        if (phase == "before") Assert.Equal(0, stream.ReadCalls);
        if (phase == "during") Assert.Equal(1, stream.ReadCalls);
        Assert.False(stream.Disposed);
    }

    public static IEnumerable<object[]> AttributeBytes()
    {
        var cases = new (string Name, byte[] Bytes, bool Risky)[]
        {
            ("safe", Encoding.UTF8.GetBytes("# safe 世界\r\n*.cs text\r\n"), false),
            ("filter", Encoding.UTF8.GetBytes("*.cs filter=x"), true),
            ("merge", Encoding.UTF8.GetBytes("*.cs !merge\n"), true),
            ("comment", Encoding.UTF8.GetBytes("# * filter=x\n"), false),
            ("vertical-tab", Encoding.UTF8.GetBytes("\v# * filter=x\n"), true),
            ("form-feed", Encoding.UTF8.GetBytes("\f# * merge=x\n"), true),
            ("nul", Encoding.UTF8.GetBytes("*\0 text filter=x\n"), true),
            ("utf16-preamble", new byte[] { 0xff, 0xfe }.Concat(Encoding.ASCII.GetBytes("* filter=x\n")).ToArray(), true),
            ("split-driver", Encoding.UTF8.GetBytes("*.cs " + new string('x', 1020) + " filter=x\n"), true),
            ("cr-lines", Encoding.UTF8.GetBytes("*.cs text\r*.cs filter=x\r"), true)
        };
        foreach (var item in cases)
            foreach (var chunk in new[] { 1, 3, 1024 }) yield return [item.Name, item.Bytes, item.Risky, chunk];
    }

    [Theory, MemberData(nameof(AttributeBytes))]
    public void DecodingLineBoundariesAndDriverAdmissionRemainFailClosed(string name, byte[] bytes, bool risky, int chunk)
    {
        Assert.NotEmpty(name);
        using var stream = new ProbeStream(bytes, chunk);
        var result = Scan(Tool(bytes.Length), stream);
        if (risky)
        {
            Assert.NotNull(result);
            Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
            Assert.Contains("filter 或 merge driver", result.StandardError, StringComparison.Ordinal);
        }
        else Assert.Null(result);
        Assert.InRange(stream.Delivered, 0L, bytes.Length);
        Assert.False(stream.Disposed);
    }

    [Theory, InlineData(false), InlineData(true)]
    public void ReadFailuresPropagateAndDoNotCloseCallerOwnedStreams(bool denied)
    {
        using var stream = new ProbeStream(Encoding.UTF8.GetBytes("# safe"), 1)
        {
            Failure = denied ? new UnauthorizedAccessException("synthetic-denial") : new IOException("synthetic-read-failure")
        };
        var error = Record.Exception(() => Scan(Tool(16), stream));
        Assert.Same(stream.Failure, error);
        Assert.False(stream.Disposed);
    }

    [Fact]
    public void BudgetIsFreshForEachFileOnTheSameTool()
    {
        var tool = Tool(7);
        using var first = new ProbeStream(Encoding.ASCII.GetBytes("#######"), 2);
        using var second = new ProbeStream(Encoding.ASCII.GetBytes("########"), 2);
        using var third = new ProbeStream(Encoding.ASCII.GetBytes("#######"), 2);
        Assert.Null(Scan(tool, first));
        AssertLimit(Scan(tool, second));
        Assert.Null(Scan(tool, third));
    }

    [Theory, InlineData(int.MaxValue), InlineData(int.MaxValue - 1)]
    public void DetectionByteArithmeticDoesNotOverflowForRawLargeLimits(int limit)
    {
        using var stream = new ProbeStream(Encoding.UTF8.GetBytes("# safe"), 2);
        Assert.Null(Scan(Tool(limit), stream));
        Assert.True(stream.EofObserved);
    }

    public static IEnumerable<object[]> FilesystemCases()
    {
        foreach (var surface in new[] { "root", "nested", "info" })
            foreach (var kind in new[] { "safe", "oversize", "filter", "empty-zero", "negative", "missing" })
                yield return [surface, kind];
    }

    [Theory, MemberData(nameof(FilesystemCases))]
    public async Task PublicScannerRetainsAllAttributeSurfacesAndAdmission(string surface, string kind)
    {
        using var fixture = new TinyRepository();
        var path = surface == "info" ? Path.Combine(fixture.Common, "info", "attributes")
            : Path.Combine(surface == "nested" ? Path.Combine(fixture.Project, "child") : fixture.Project, ".gitattributes");
        var bytes = Encoding.UTF8.GetBytes(kind == "filter" ? "*.cs filter=synthetic\n"
            : kind == "empty-zero" ? "" : "# 世界\r\n*.cs text\n");
        if (kind != "missing") File.WriteAllBytes(path, bytes);
        var limit = kind switch { "oversize" => bytes.Length - 1, "negative" => -1, "missing" => 0, _ => bytes.Length };
        var shell = new RepositoryShell(fixture.Project, fixture.Common);
        var sut = new GitTool(shell, new AgentOptions { MaxIndexFileBytes = limit, MaxWorkspaceFiles = 64 });
        var result = await sut.ValidateRepositorySafetyAsync(fixture.Project, CancellationToken.None);
        var rejected = kind is "oversize" or "negative" or "filter";
        Assert.Equal(rejected ? CommandExecutionStatus.Rejected : CommandExecutionStatus.Succeeded, result.Status);
        if (rejected)
        {
            Assert.Equal("safety-check", result.Arguments);
            Assert.DoesNotContain("grep", shell.Stages);
            Assert.Contains(kind == "filter" ? "filter 或 merge driver" : "超过安全扫描上限", result.StandardError, StringComparison.Ordinal);
        }
        else Assert.Equal("grep", shell.Stages[^1]);
        if (kind != "missing") Assert.Equal(bytes, File.ReadAllBytes(path));
        fixture.AssertCanary();
    }

    private sealed class ProbeStream(byte[]? bytes, int chunk) : Stream
    {
        public long Delivered { get; private set; }
        public int MaxRequested { get; private set; }
        public int ReadCalls { get; private set; }
        public int MetadataReads { get; private set; }
        public bool EofObserved { get; private set; }
        public bool Disposed { get; private set; }
        public bool EscapeReached { get; private set; }
        public int EscapeAfter { get; init; } = 8192;
        public string Metadata { get; init; } = "nonseekable";
        public Action<int>? AfterRead { get; set; }
        public Exception? Failure { get; init; }
        public override bool CanRead => !Disposed;
        public override bool CanSeek => Metadata != "nonseekable";
        public override bool CanWrite => false;
        public override long Length { get { MetadataReads++; return Metadata switch { "zero" => 0, "small" => 1, "huge" => long.MaxValue, _ => throw new NotSupportedException() }; } }
        public override long Position { get { MetadataReads++; throw new NotSupportedException(); } set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            ReadCalls++;
            MaxRequested = Math.Max(MaxRequested, buffer.Length);
            if (Failure is not null) ExceptionDispatchInfo.Capture(Failure).Throw();
            if (bytes is null && Delivered >= EscapeAfter)
            {
                EscapeReached = true;
                throw new IOException("Finite synthetic guard: old scanner continued without a byte budget.");
            }
            var available = bytes is null ? Math.Min(chunk, EscapeAfter - (int)Delivered) : bytes.Length - (int)Delivered;
            var count = Math.Min(buffer.Length, Math.Min(chunk, available));
            if (bytes is null) buffer[..count].Fill((byte)'#');
            else bytes.AsSpan((int)Delivered, count).CopyTo(buffer);
            Delivered += count;
            if (count == 0) EofObserved = true;
            AfterRead?.Invoke(count);
            return count;
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class RejectShell : IShellTool
    {
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Stream-only scanner tests cannot execute shell commands.");
    }
    private sealed class RepositoryShell(string project, string common) : IShellTool
    {
        public List<string> Stages { get; } = [];
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Assert.Equal("git", command.FileName);
            Assert.Equal(project, command.WorkingDirectory);
            Assert.True(command.ClearInheritedEnvironment);
            var args = command.Arguments;
            var stage = args.SequenceEqual(new[] { "rev-parse", "--show-toplevel" }) ? "root"
                : args.SequenceEqual(new[] { "rev-parse", "--git-common-dir" }) ? "common"
                : args.SequenceEqual(new[] { "ls-tree", "-z", "--name-only", "HEAD", "--", ":(top,literal).coding-agent-workspace.json" }) ? "marker"
                : args.SequenceEqual(new[] { "grep", "-a", "-n", "-E", "(^|[[:space:]])[-!]?(filter|merge)(=|[[:space:]]|$)", "HEAD", "--", ":(icase).gitattributes", ":(glob,icase)**/.gitattributes" }) ? "grep"
                : throw new InvalidOperationException("Only exact read-only synthetic Git queries are allowed.");
            Stages.Add(stage);
            return Task.FromResult(new CommandResult
            {
                FileName = "git", Arguments = string.Join(" ", args), ExitCode = stage == "grep" ? 1 : 0,
                Status = stage == "grep" ? CommandExecutionStatus.Failed : CommandExecutionStatus.Succeeded,
                StandardOutput = stage switch { "root" => project + "\n", "common" => common + "\n", _ => "" }, StandardError = ""
            });
        }
    }
    private sealed class TinyRepository : IDisposable
    {
        private readonly string _owner = Guid.NewGuid().ToString("N");
        private readonly string _scratch = Path.GetFullPath(Path.GetTempPath());
        private readonly string _root;
        public string Project { get; }
        public string Common { get; }
        public TinyRepository()
        {
            AssertPlainAncestors(_scratch);
            _root = Path.Combine(_scratch, "git-attribute-stream-" + _owner);
            Assert.False(Directory.Exists(_root) || File.Exists(_root));
            Project = Path.Combine(_root, "project");
            Common = Path.Combine(_root, "metadata");
            Directory.CreateDirectory(Path.Combine(Project, "child"));
            Directory.CreateDirectory(Path.Combine(Common, "info"));
            File.WriteAllText(Path.Combine(_root, ".fixture-owner"), _owner);
            File.WriteAllText(Path.Combine(_root, "keep.txt"), "synthetic-canary");
        }
        public void AssertCanary()
        {
            Assert.Equal(_owner, File.ReadAllText(Path.Combine(_root, ".fixture-owner")));
            Assert.Equal("synthetic-canary", File.ReadAllText(Path.Combine(_root, "keep.txt")));
        }
        private static void AssertPlainAncestors(string path)
        {
            for (var current = new DirectoryInfo(Path.GetFullPath(path)); current is not null; current = current.Parent)
                Assert.False((current.Attributes & FileAttributes.ReparsePoint) != 0);
        }
        public void Dispose()
        {
            Assert.Equal(Path.Combine(_scratch, "git-attribute-stream-" + _owner), Path.GetFullPath(_root));
            Assert.Equal("git-attribute-stream-" + _owner, Path.GetRelativePath(_scratch, _root));
            AssertPlainAncestors(_root);
            AssertCanary();
            var pending = new Stack<string>();
            pending.Push(_root);
            while (pending.TryPop(out var directory))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    Assert.StartsWith(_root + Path.DirectorySeparatorChar, Path.GetFullPath(entry), StringComparison.Ordinal);
                    var attributes = File.GetAttributes(entry);
                    Assert.False((attributes & FileAttributes.ReparsePoint) != 0);
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                }
            }
            Directory.Delete(_root, recursive: true);
        }
    }
}

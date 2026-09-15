using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class DeveloperBaselineBytePolicyTests : IDisposable
{
    public enum Budget { PerFile, Total }
    public enum Shape { Empty, ZeroLength, Payload }

    private readonly string _owner = Path.Combine(Path.GetTempPath(), "agent-baseline-byte-policy-" + Guid.NewGuid().ToString("N"));
    private readonly string _marker = Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private string Root => Path.Combine(_owner, "workspace");

    public static IEnumerable<object[]> InvalidCases() =>
        from budget in Enum.GetValues<Budget>()
        from value in new[] { 0L, -1L, long.MinValue }
        from shape in Enum.GetValues<Shape>()
        select new object[] { budget, value, shape };

    public static IEnumerable<object[]> RelaxationCases() =>
        from budget in Enum.GetValues<Budget>()
        from value in new[] { 1L, 7L, 64L }
        select new object[] { budget, value };

    public static IEnumerable<object[]> TighteningCases() =>
        from budget in Enum.GetValues<Budget>()
        from value in new[] { 0L, -1L, long.MinValue, 1L }
        select new object[] { budget, value };

    [Theory]
    [MemberData(nameof(InvalidCases))]
    public async Task InvalidByteBudget_RejectsBeforeRentalEvenWithoutPayload(Budget budget, long value, Shape shape)
    {
        CreateFixture(shape == Shape.Empty ? [] : [shape == Shape.ZeroLength ? 0 : 3]);
        var options = Options();
        Set(options, budget, value);
        var pool = new RecordingPool();
        var provider = new DeveloperSessionBaselineFingerprintProvider(options, pool);
        var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => provider.ComputeAsync(Root, CancellationToken.None));
        AssertInvalid(error, budget, value);
        Assert.Equal(0, pool.Rents);
        Assert.Equal(0, pool.Returns);
        var publicError = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            new DeveloperSessionBaselineFingerprintProvider(options).ComputeAsync(Root, CancellationToken.None));
        AssertInvalid(publicError, budget, value);
        AssertUnchanged();
    }

    [Theory]
    [MemberData(nameof(RelaxationCases))]
    public async Task RelaxationAfterCapture_CannotExpandThisInvocation_RefreshesNextInvocation(Budget budget, long limit)
    {
        CreateFixture(budget == Budget.PerFile ? [checked((int)limit + 1)] : [checked((int)limit), 1]);
        var options = Options();
        Set(options, budget, limit);
        var pool = new RecordingPool { OnRent = () => Set(options, budget, long.MaxValue) };
        var provider = new DeveloperSessionBaselineFingerprintProvider(options, pool);
        var error = await Assert.ThrowsAsync<IOException>(() => provider.ComputeAsync(Root, CancellationToken.None));
        AssertLimit(error, budget);
        Assert.Equal(long.MaxValue, Get(options, budget));
        Assert.Equal(1, pool.Rents);
        Assert.Equal(1, pool.Returns);
        AssertUnchanged();

        pool.OnRent = null;
        Assert.Equal(IndependentV1(), await provider.ComputeAsync(Root, CancellationToken.None));
        Assert.Equal(2, pool.Rents);
        Assert.Equal(2, pool.Returns);
        AssertUnchanged();
    }

    [Theory]
    [MemberData(nameof(TighteningCases))]
    public async Task TighteningAfterCapture_DoesNotReplaceAdmittedPolicy_NextInvocationRevalidates(Budget budget, long replacement)
    {
        CreateFixture([3, 2]);
        var options = Options();
        var pool = new RecordingPool { OnRent = () => Set(options, budget, replacement) };
        var provider = new DeveloperSessionBaselineFingerprintProvider(options, pool);
        Assert.Equal(IndependentV1(), await provider.ComputeAsync(Root, CancellationToken.None));
        Assert.Equal(replacement, Get(options, budget));
        Assert.Equal(1, pool.Rents);
        Assert.Equal(1, pool.Returns);
        AssertUnchanged();

        pool.OnRent = null;
        if (replacement < 1)
        {
            var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => provider.ComputeAsync(Root, CancellationToken.None));
            AssertInvalid(error, budget, replacement);
            Assert.Equal(1, pool.Rents);
            Assert.Equal(1, pool.Returns);
        }
        else
        {
            AssertLimit(await Assert.ThrowsAsync<IOException>(() => provider.ComputeAsync(Root, CancellationToken.None)), budget);
            Assert.Equal(2, pool.Rents);
            Assert.Equal(2, pool.Returns);
        }
        AssertUnchanged();
    }

    [Theory]
    [InlineData(Budget.PerFile, -1)]
    [InlineData(Budget.PerFile, 0)]
    [InlineData(Budget.PerFile, 1)]
    [InlineData(Budget.Total, -1)]
    [InlineData(Budget.Total, 0)]
    [InlineData(Budget.Total, 1)]
    public async Task StableBudget_ExactUnderAndOverLimitsPreserveV1AndFailureContract(Budget budget, int delta)
    {
        CreateFixture([3, 2]);
        var options = Options();
        Set(options, budget, (budget == Budget.PerFile ? 3 : 5) + delta);
        var pool = new RecordingPool();
        var provider = new DeveloperSessionBaselineFingerprintProvider(options, pool);
        Assert.Equal((short)1, provider.SchemaVersion);
        if (delta < 0)
            AssertLimit(await Assert.ThrowsAsync<IOException>(() => provider.ComputeAsync(Root, CancellationToken.None)), budget);
        else
            Assert.Equal(IndependentV1(), await provider.ComputeAsync(Root, CancellationToken.None));
        Assert.Equal(1, pool.Rents);
        Assert.Equal(1, pool.Returns);
        AssertUnchanged();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MinimumPositiveBudgets_AdmitEmptyOrZeroLengthManifest(bool zeroLength)
    {
        CreateFixture(zeroLength ? [0] : []);
        var options = Options();
        options.MaxWorkspaceFileBytes = 1;
        options.MaxWorkspaceBytes = 1;
        Assert.Equal(IndependentV1(), await new DeveloperSessionBaselineFingerprintProvider(options).ComputeAsync(Root, CancellationToken.None));
        AssertUnchanged();
    }

    [Theory]
    [InlineData(Budget.PerFile)]
    [InlineData(Budget.Total)]
    public async Task CancellationAfterCapture_StillWinsOverRelaxedBudget(Budget budget)
    {
        CreateFixture([3, 2]);
        var options = Options();
        Set(options, budget, 1);
        using var cancellation = new CancellationTokenSource();
        var pool = new RecordingPool { OnRent = () => { Set(options, budget, long.MaxValue); cancellation.Cancel(); } };
        var provider = new DeveloperSessionBaselineFingerprintProvider(options, pool);
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => provider.ComputeAsync(Root, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(1, pool.Rents);
        Assert.Equal(1, pool.Returns);
        AssertUnchanged();
    }

    private static AgentOptions Options() => new()
    {
        MaxWorkspaceFiles = 4,
        MaxWorkspaceTreeEntries = 4,
        MaxWorkspaceFileBytes = long.MaxValue,
        MaxWorkspaceBytes = long.MaxValue
    };

    private static void Set(AgentOptions options, Budget budget, long value)
    {
        if (budget == Budget.PerFile) options.MaxWorkspaceFileBytes = value;
        else options.MaxWorkspaceBytes = value;
    }

    private static long Get(AgentOptions options, Budget budget) =>
        budget == Budget.PerFile ? options.MaxWorkspaceFileBytes : options.MaxWorkspaceBytes;

    private static void AssertInvalid(ArgumentOutOfRangeException error, Budget budget, long value)
    {
        Assert.Equal(budget == Budget.PerFile ? "maximumFileBytes" : "maximumBytes", error.ParamName);
        Assert.Equal(value, Assert.IsType<long>(error.ActualValue));
    }

    private static void AssertLimit(IOException error, Budget budget)
    {
        if (budget == Budget.PerFile)
            Assert.Equal("Developer baseline file exceeds the per-file safety limit: a.bin", error.Message);
        else
            Assert.Equal("Developer parent workspace exceeds the byte safety limit.", error.Message);
    }

    private string IndependentV1()
    {
        using var manifest = new MemoryStream();
        void Field(string value) { manifest.Write(Encoding.UTF8.GetBytes(value)); manifest.WriteByte(0); }
        Field("developer-session-baseline/v1");
        foreach (var (name, bytes) in _files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            Field(name);
            Field(bytes.Length.ToString(CultureInfo.InvariantCulture));
            manifest.Write(bytes);
            manifest.WriteByte(0);
        }
        return Convert.ToHexString(SHA256.HashData(manifest.ToArray())).ToLowerInvariant();
    }

    private void CreateFixture(int[] lengths)
    {
        Assert.InRange(lengths.Length, 0, 2);
        Assert.False(Directory.Exists(_owner));
        ValidateAncestors(Path.GetDirectoryName(_owner)!);
        Directory.CreateDirectory(_owner);
        File.WriteAllText(Path.Combine(_owner, "owner.txt"), _marker);
        File.WriteAllText(Path.Combine(_owner, "canary.txt"), "untouched-" + _marker);
        Directory.CreateDirectory(Root);
        for (var index = 0; index < lengths.Length; index++)
        {
            Assert.InRange(lengths[index], 0, 65);
            var bytes = Enumerable.Range(0, lengths[index]).Select(i => (byte)(i + 11)).ToArray();
            var name = index == 0 ? "a.bin" : "b.bin";
            _files.Add(name, bytes);
            File.WriteAllBytes(Path.Combine(Root, name), bytes);
        }
        AssertUnchanged();
    }

    private void AssertUnchanged()
    {
        ValidateAncestors(Root);
        Assert.Equal(_marker, File.ReadAllText(Path.Combine(_owner, "owner.txt")));
        Assert.Equal("untouched-" + _marker, File.ReadAllText(Path.Combine(_owner, "canary.txt")));
        Assert.Equal(new[] { "canary.txt", "owner.txt", "workspace" }, Names(_owner));
        Assert.Equal(_files.Keys.Order(StringComparer.Ordinal), Names(Root));
        foreach (var (name, bytes) in _files)
        {
            var path = Path.Combine(Root, name);
            Assert.Equal(0, (int)(File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)));
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
    }

    private static string[] Names(string directory) => Directory.EnumerateFileSystemEntries(directory)
        .Take(9).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray();

    private static void ValidateAncestors(string directory)
    {
        for (DirectoryInfo? current = new(Path.GetFullPath(directory)); current is not null; current = current.Parent)
        {
            var attributes = File.GetAttributes(current.FullName);
            Assert.Equal(0, (int)(attributes & FileAttributes.ReparsePoint));
            Assert.NotEqual(0, (int)(attributes & FileAttributes.Directory));
        }
    }

    private void ValidateOwnedDelete(string path, bool directory)
    {
        var full = Path.GetFullPath(path);
        Assert.StartsWith(Path.GetFullPath(_owner) + Path.DirectorySeparatorChar, full, StringComparison.OrdinalIgnoreCase);
        ValidateAncestors(directory ? full : Path.GetDirectoryName(full)!);
        Assert.Equal(0, (int)(File.GetAttributes(full) & FileAttributes.ReparsePoint));
        Assert.Equal(_marker, File.ReadAllText(Path.Combine(_owner, "owner.txt")));
    }

    public void Dispose()
    {
        if (!Directory.Exists(_owner)) return;
        AssertUnchanged();
        foreach (var name in _files.Keys)
        {
            var path = Path.Combine(Root, name);
            ValidateOwnedDelete(path, directory: false);
            File.Delete(path);
        }
        ValidateOwnedDelete(Root, directory: true);
        Directory.Delete(Root, recursive: false);
        var canary = Path.Combine(_owner, "canary.txt");
        ValidateOwnedDelete(canary, directory: false);
        File.Delete(canary);
        var marker = Path.Combine(_owner, "owner.txt");
        ValidateOwnedDelete(marker, directory: false);
        File.Delete(marker);
        ValidateAncestors(_owner);
        Assert.Empty(Names(_owner));
        Directory.Delete(_owner, recursive: false);
    }

    private sealed class RecordingPool : ArrayPool<byte>
    {
        public Action? OnRent { get; set; }
        public int Rents { get; private set; }
        public int Returns { get; private set; }
        private byte[]? _active;

        public override byte[] Rent(int minimumLength)
        {
            Assert.Null(_active);
            Rents++;
            _active = Enumerable.Repeat((byte)0xa5, minimumLength + 17).ToArray();
            OnRent?.Invoke();
            return _active;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Assert.Same(_active, array);
            Assert.All(array, value => Assert.Equal((byte)0, value));
            Returns++;
            _active = null;
        }
    }
}

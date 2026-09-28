using System.Collections;
using System.Reflection;
using System.Runtime.ExceptionServices;
using CodingAgent.CommandCapture;

namespace CodingAgent.UnitTests;

public sealed class SandboxRuntimeProbeMountInfoTests
{
    private static readonly Type ProbeType = typeof(CommandCaptureCommand).Assembly.GetType(
        "CodingAgent.CommandCapture.SandboxRuntimeProbeCommand", throwOnError: true)!;

    [Fact]
    public void LayeredOverlay_AcceptsLongLowerDirectoryMetadataWithoutChangingMountFlags()
    {
        var layers = string.Join(":", Enumerable.Range(0, 128).Select(index =>
            $"/var/lib/coding-agent/sandboxd/data/overlay2/l/{index:D26}"));
        var mounts = Parse($"41 30 0:39 / / ro,relatime - overlay overlay rw,lowerdir={layers},userxattr\n" +
            "42 41 0:40 / /tmp rw,nosuid,nodev,noexec - tmpfs tmpfs rw,size=16384k\n");

        Assert.Equal(2, mounts.Length);
        Assert.Equal("/", Property<string>(mounts[0], "MountPoint"));
        var rootOptions = Property<IReadOnlySet<string>>(mounts[0], "MountOptions");
        Assert.Contains("ro", rootOptions);
        Assert.DoesNotContain("rw", rootOptions);
        Assert.Contains("lowerdir=" + layers, Property<IReadOnlySet<string>>(mounts[0], "SuperOptions"));
        var tmpOptions = Property<IReadOnlySet<string>>(mounts[1], "AllOptions");
        Assert.Contains("nosuid", tmpOptions);
        Assert.Contains("nodev", tmpOptions);
        Assert.Contains("noexec", tmpOptions);
        Assert.Contains("size=16384k", tmpOptions);
    }

    [Theory]
    [InlineData(129)]
    [InlineData(65536)]
    public void OverlayLowerDirectory_AcceptsOnlyItsBoundedMetadataBudget(int optionLength)
    {
        var option = "lowerdir=" + new string('a', optionLength - "lowerdir=".Length);
        Assert.Single(Parse($"41 30 0:39 / / ro - overlay overlay rw,{option}\n"));
    }

    [Fact]
    public void OverlayLowerDirectory_RejectsMetadataBeyondItsOwnBound()
    {
        var option = "lowerdir=" + new string('a', 65537 - "lowerdir=".Length);
        Assert.Throws<IOException>(() => Parse($"41 30 0:39 / / ro - overlay overlay rw,{option}\n"));
    }

    [Theory]
    [InlineData("tmpfs", "lowerdir", false)]
    [InlineData("ext4", "lowerdir", false)]
    [InlineData("fuse.overlayfs", "lowerdir", false)]
    [InlineData("overlay", "lowerdir", true)]
    [InlineData("overlay", "lowerdirX", false)]
    [InlineData("overlay", "Lowerdir", false)]
    [InlineData("overlay", "upperdir", false)]
    [InlineData("overlay", "workdir", false)]
    [InlineData("overlay", "size", false)]
    public void OtherOptions_KeepTheOriginal128CharacterBound(
        string fileSystem, string name, bool perMountOption)
    {
        var option = name + "=" + new string('a', 129 - name.Length - 1);
        var mountOptions = perMountOption ? "ro," + option : "ro";
        var superOptions = perMountOption ? "rw" : "rw," + option;
        Assert.Throws<IOException>(() => Parse(
            $"41 30 0:39 / / {mountOptions} - {fileSystem} source {superOptions}\n"));
    }

    [Theory]
    [InlineData("ro", "rw")]
    [InlineData("rw", "ro")]
    public void OverlayLowerDirectory_DoesNotSubstituteSuperblockFlagsForPerMountFlags(
        string mountFlag, string superFlag)
    {
        var option = "lowerdir=/" + new string('a', 256);
        var mount = Assert.Single(Parse($"41 30 0:39 / / {mountFlag} - overlay overlay {superFlag},{option}\n"));
        var flags = Property<IReadOnlySet<string>>(mount, "MountOptions");
        Assert.Contains(mountFlag, flags);
        Assert.DoesNotContain(superFlag, flags);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("41 30 0:39 / / - overlay overlay rw")]
    [InlineData("41 30 0:39 / / ro - overlay overlay")]
    public void MalformedMountTable_StillFailsClosed(string line) =>
        Assert.Throws<IOException>(() => Parse(line));

    [Fact]
    public void DuplicateRequiredMount_StillFailsClosed()
    {
        const string line = "41 30 0:39 / / ro - overlay overlay rw,lowerdir=/layer\n";
        var mounts = Invoke("ParseMountInfo", line + line);
        Assert.Throws<IOException>(() => Invoke("GetSingleMount", mounts, "/"));
    }

    private static object[] Parse(string content) =>
        ((IEnumerable)Invoke("ParseMountInfo", content)).Cast<object>().ToArray();

    private static T Property<T>(object value, string name) =>
        (T)value.GetType().GetProperty(name)!.GetValue(value)!;

    private static object Invoke(string method, params object[] arguments)
    {
        try
        {
            return ProbeType.GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, arguments)!;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }
}

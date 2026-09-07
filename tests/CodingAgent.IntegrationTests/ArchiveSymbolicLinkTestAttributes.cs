namespace CodingAgent.IntegrationTests;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class ArchiveSymbolicLinkTheoryAttribute : TheoryAttribute
{
    private static readonly Lazy<string?> UnavailableReason = new(ProbeFileLinkCapability);

    public ArchiveSymbolicLinkTheoryAttribute()
    {
        Skip = UnavailableReason.Value;
    }

    internal static bool IsMissingWindowsPrivilege(Exception exception, bool isWindows) =>
        isWindows && exception is IOException && exception.HResult == unchecked((int)0x80070522);

    private static string? ProbeFileLinkCapability()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"coding-agent-archive-link-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "target.txt");
        var link = Path.Combine(directory, "link.txt");
        try
        {
            File.WriteAllText(target, "archive-link-capability-probe");
            File.CreateSymbolicLink(link, target);
            if ((File.GetAttributes(link) & FileAttributes.ReparsePoint) == 0)
                throw new InvalidOperationException("Symbolic-link capability probe did not produce a reparse point.");
            return null;
        }
        catch (Exception exception) when (IsMissingWindowsPrivilege(exception, OperatingSystem.IsWindows()))
        {
            return "Windows symbolic-link creation privilege is unavailable; link rejection was not executed.";
        }
        finally
        {
            File.Delete(link);
            File.Delete(target);
            Directory.Delete(directory, recursive: false);
        }
    }
}

public sealed class ArchiveSymbolicLinkCapabilityTests
{
    [Theory]
    [InlineData(true, 1314, true)]
    [InlineData(false, 1314, false)]
    [InlineData(true, 5, false)]
    [InlineData(false, 5, false)]
    [InlineData(true, 50, false)]
    [InlineData(true, 112, false)]
    [InlineData(true, 32, false)]
    [InlineData(true, 2, false)]
    public void CapabilitySkip_OnlyMatchesWindowsPrivilegeNotHeld(bool isWindows, int nativeError, bool expected)
    {
        var exception = new IOException("private-capability-error", unchecked((int)0x80070000) | nativeError);
        Assert.Equal(expected, ArchiveSymbolicLinkTheoryAttribute.IsMissingWindowsPrivilege(exception, isWindows));
    }

    [Fact]
    public void CapabilitySkip_DoesNotHideOtherFailureKinds()
    {
        foreach (var exception in new Exception[]
        {
            new UnauthorizedAccessException("private-access-error"),
            new PlatformNotSupportedException("private-platform-error"),
            new ArgumentException("private-input-error"),
            new InvalidOperationException("private-probe-error")
        })
        {
            Assert.False(ArchiveSymbolicLinkTheoryAttribute.IsMissingWindowsPrivilege(exception, isWindows: true));
        }
    }
}

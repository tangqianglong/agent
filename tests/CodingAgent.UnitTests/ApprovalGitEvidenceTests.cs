using CodingAgent.Application.Utilities;

namespace CodingAgent.UnitTests;

public sealed class ApprovalGitEvidenceTests
{
    private const string CommitSha = "0123456789abcdef0123456789abcdef01234567";

    [Fact]
    public void HashMessage_RejectsMalformedUtf16InsteadOfCollidingWithReplacement()
    {
        Assert.Equal(
            "83d544ccc223c057d2bf80d3f2a32982c32c3c0db8e2674820da5064783fb097",
            ApprovalGitEvidence.HashMessage("\uFFFD"));

        var hashError = Assert.Throws<ArgumentException>(() =>
            ApprovalGitEvidence.HashMessage("\uD800"));
        Assert.Equal("message", hashError.ParamName);

        var normalizeError = Assert.Throws<ArgumentException>(() =>
            ApprovalGitEvidence.NormalizeMessage("prefix\uD800suffix"));
        Assert.Equal("message", normalizeError.ParamName);

        var cherryPickError = Assert.Throws<ArgumentException>(() =>
            ApprovalGitEvidence.BuildCherryPickMessage("prefix\uD800suffix", CommitSha));
        Assert.Equal("message", cherryPickError.ParamName);
    }

    [Fact]
    public void HashPaths_RejectsMalformedUtf16InsteadOfCollidingWithReplacement()
    {
        Assert.Equal(
            "26d23ca630a86e6aa4f45505b8b0234af3bf8c20579bf75056dc57aa270fc129",
            ApprovalGitEvidence.HashPaths(["src/\uFFFD.cs"]));

        var error = Assert.Throws<ArgumentException>(() =>
            ApprovalGitEvidence.HashPaths(["src/\uD800.cs"]));
        Assert.Equal("path", error.ParamName);
    }

    [Fact]
    public void WellFormedEvidencePreservesFrozenIdentitiesAndSupplementaryText()
    {
        Assert.Equal(
            "4630beb6c1a03daa31df1fbb98f0406441e7e904855112b4aded3c8aee51668c",
            ApprovalGitEvidence.HashMessage("subject\r\nbody\n"));
        Assert.Equal(
            "7406fd40b734170e19bdc9a2a60be4914a07668a885b774d0abb7e7d4d4bba34",
            ApprovalGitEvidence.HashPaths(["B.cs", "a.cs"]));

        var cherryPick = ApprovalGitEvidence.BuildCherryPickMessage("subject\r\nbody\n", CommitSha);
        Assert.Equal("subject\nbody\n\n(cherry picked from commit " + CommitSha + ")", cherryPick);
        Assert.Equal(
            "311b9afae0a61fee3b84b92e4714177742e4a2b75351b95222cde2880315c67e",
            ApprovalGitEvidence.HashMessage(cherryPick));

        var supplementaryMessage = "release \U0001F680\r\n";
        Assert.Equal("release \U0001F680", ApprovalGitEvidence.NormalizeMessage(supplementaryMessage));
        Assert.True(ApprovalGitEvidence.IsSha256(ApprovalGitEvidence.HashMessage(supplementaryMessage)));
        Assert.True(ApprovalGitEvidence.IsSha256(
            ApprovalGitEvidence.HashPaths(["src/rocket-\U0001F680.cs"])));
    }
}

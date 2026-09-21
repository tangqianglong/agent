using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed class DeveloperSessionCompletionArtifactProtocolTests
{
    [Fact]
    public void CreateAndDeserialize_RoundTripsCanonicalPatchIncludingEnum()
    {
        var patch = CreatePatch();

        var artifact = DeveloperSessionCompletionArtifactProtocol.Create(patch);
        var recovered = DeveloperSessionCompletionArtifactProtocol.Deserialize(artifact);

        Assert.Equal(DeveloperSessionCompletionArtifactProtocol.CurrentSchemaVersion, artifact.SchemaVersion);
        Assert.Equal(DeveloperSessionCompletionArtifactProtocol.ComputeSha256(artifact.PatchPayload), artifact.PatchHash);
        Assert.Equal(patch.WorkItemId, recovered.WorkItemId);
        Assert.Equal(patch.AuthorRole, recovered.AuthorRole);
        Assert.Equal(PatchOperation.Update, Assert.Single(recovered.Changes).Operation);
    }

    [Fact]
    public void Create_V2CanonicalBytesRemainProtocolStable()
    {
        const string expectedPayload =
            "{\"authorRole\":\"developer\",\"baseCommitSha\":null,\"changes\":[{\"filePath\":\"src/example.cs\"," +
            "\"newContent\":\"new\",\"operation\":\"Update\",\"originalContent\":\"old\"," +
            "\"originalContentHash\":\"CBA06B5736FAF67E54B07B561EAE94395E774C517A7D910A54369E1263CCFBD4\"," +
            "\"reason\":\"test\",\"unifiedDiff\":\"@@ -1 \\u002B1 @@\"}]," +
            "\"suggestedCommands\":[\"dotnet test\"],\"summary\":\"persisted patch\",\"workItemId\":\"work-item\"}";
        var artifact = DeveloperSessionCompletionArtifactProtocol.Create(CreatePatch());

        Assert.Equal(expectedPayload, artifact.PatchPayload);
        Assert.Equal("c6b5baa58ee86089f00d23a7226ff83cd1b33119129d9759a76424a30728d76f", artifact.PatchHash);
    }

    [Fact]
    public void CreateAndDeserialize_V2PreservesExactSourceTextAndUnicode()
    {
        const string original = "line-1\r\nCafe\u0301\r\n";
        const string updated = "line-1\r\nCafe\u0301 updated\r\n";
        var patch = CreatePatch(original, updated);

        var artifact = DeveloperSessionCompletionArtifactProtocol.Create(patch);
        var recovered = DeveloperSessionCompletionArtifactProtocol.Deserialize(artifact);
        var change = Assert.Single(recovered.Changes);

        Assert.Equal(2, artifact.SchemaVersion);
        Assert.Equal(original, change.OriginalContent);
        Assert.Equal(updated, change.NewContent);
        Assert.Equal(Hash(original), change.OriginalContentHash);
    }

    [Theory]
    [InlineData(nameof(CodePatch.WorkItemId), "fa83d0ce396086c90651b253b7fa2dbdda0b6f229e9ce54174750d2e38d250da")]
    [InlineData(nameof(CodePatch.AuthorRole), "7aabad328a1bf5ebadfce017a387f4fcd5bb6c0a4f6dc321db8f8fc421226df2")]
    [InlineData(nameof(CodePatch.Summary), "ff8726e9c51fd2b468c86db9feef16730d549cc9e2a3f5c0512743cd4aa12cc7")]
    [InlineData(nameof(CodePatch.BaseCommitSha), "420a55c04463fd39c2f5bdc1d2eacd3042a2376631a44dc90ca729bac65163e3")]
    [InlineData(nameof(CodePatch.SuggestedCommands), "209f13dfd0dd3c58a4054b9efbf1a6876d998413ad0c2b38abf17e5ce73a1b76")]
    [InlineData(nameof(FilePatch.OriginalContent), "588703dc839de349cf499ab65c631abfdea4387c506908e07dd174fee0bc37c8")]
    [InlineData(nameof(FilePatch.NewContent), "96b02c60374e8ddae80228221ac3e56f34206ed93414261762a54bbe30949a3e")]
    [InlineData(nameof(FilePatch.UnifiedDiff), "b463842e3f6bbc88cb2bd31bfa4fde59ec4cde80cb597e893d6ee4f1bdf7bcdc")]
    [InlineData(nameof(FilePatch.Reason), "f2790137cbfe33baa7b157508eeba40275f634f8b55203a6eff5fb8e14970928")]
    public void Create_RejectsMalformedUtf16InsteadOfCollidingWithReplacement(
        string field,
        string replacementArtifactHash)
    {
        var replacement = CreatePatch();
        SetPatchText(replacement, field, "\uFFFD");

        var artifact = DeveloperSessionCompletionArtifactProtocol.Create(replacement);

        Assert.Equal(replacementArtifactHash, artifact.PatchHash);
        var malformed = CreatePatch();
        SetPatchText(malformed, field, "\uD800");
        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Create(malformed));
    }

    [Fact]
    public void CreateAndDeserialize_AllowsWellFormedSurrogatePairsInPatchText()
    {
        const string rocket = "\U0001F680";
        var patch = CreatePatch("old " + rocket, "new " + rocket);
        patch.WorkItemId = "work-" + rocket;
        patch.AuthorRole = "developer-" + rocket;
        patch.Summary = "summary " + rocket;
        patch.BaseCommitSha = "base-" + rocket;
        patch.SuggestedCommands = ["test " + rocket];
        var change = Assert.Single(patch.Changes);
        change.FilePath = "src/rocket-" + rocket + ".cs";
        change.UnifiedDiff = "diff " + rocket;
        change.Reason = "reason " + rocket;

        var recovered = DeveloperSessionCompletionArtifactProtocol.Deserialize(
            DeveloperSessionCompletionArtifactProtocol.Create(patch));

        Assert.Equal(patch.WorkItemId, recovered.WorkItemId);
        Assert.Equal(patch.BaseCommitSha, recovered.BaseCommitSha);
        Assert.Equal(patch.SuggestedCommands, recovered.SuggestedCommands);
        var recoveredChange = Assert.Single(recovered.Changes);
        Assert.Equal(change.FilePath, recoveredChange.FilePath);
        Assert.Equal(change.OriginalContent, recoveredChange.OriginalContent);
        Assert.Equal(change.NewContent, recoveredChange.NewContent);
        Assert.Equal(change.UnifiedDiff, recoveredChange.UnifiedDiff);
        Assert.Equal(change.Reason, recoveredChange.Reason);
    }

    [Fact]
    public void Deserialize_LegacyV1CanonicalPayloadRemainsSupported()
    {
        var patch = CreatePatch("old\n", "new\n");
        var payload = CanonicalJsonV1.Serialize(patch);
        var artifact = new DeveloperSessionCompletionArtifact
        {
            SchemaVersion = DeveloperSessionCompletionArtifactProtocol.LegacyNormalizedSchemaVersion,
            PatchPayload = payload,
            PatchHash = DeveloperSessionCompletionArtifactProtocol.ComputeSha256(payload)
        };

        var recovered = DeveloperSessionCompletionArtifactProtocol.Deserialize(artifact);

        Assert.Equal("old\n", Assert.Single(recovered.Changes).OriginalContent);
    }

    [Fact]
    public void Deserialize_LegacyV1SourceNormalizationDriftFailsClosed()
    {
        const string original = "old\r\n";
        var patch = CreatePatch(original, "new\r\n");
        var payload = CanonicalJsonV1.Serialize(patch);
        var artifact = new DeveloperSessionCompletionArtifact
        {
            SchemaVersion = DeveloperSessionCompletionArtifactProtocol.LegacyNormalizedSchemaVersion,
            PatchPayload = payload,
            PatchHash = DeveloperSessionCompletionArtifactProtocol.ComputeSha256(payload)
        };

        var exception = Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Deserialize(artifact));

        Assert.Contains("original-content hash", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Deserialize_RejectsCorruptHash()
    {
        var artifact = DeveloperSessionCompletionArtifactProtocol.Create(CreatePatch()) with
        {
            PatchHash = new string('0', 64)
        };

        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Deserialize(artifact));
    }

    [Fact]
    public void Deserialize_RejectsInvalidJsonEvenWhenHashMatches()
    {
        const string payload = "{";
        var artifact = new DeveloperSessionCompletionArtifact
        {
            SchemaVersion = DeveloperSessionCompletionArtifactProtocol.CurrentSchemaVersion,
            PatchPayload = payload,
            PatchHash = DeveloperSessionCompletionArtifactProtocol.ComputeSha256(payload)
        };

        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Deserialize(artifact));
    }

    [Fact]
    public void Deserialize_RejectsNonCanonicalJsonEvenWhenHashMatches()
    {
        var canonical = DeveloperSessionCompletionArtifactProtocol.Create(CreatePatch());
        var payload = " " + canonical.PatchPayload;
        var artifact = canonical with
        {
            PatchPayload = payload,
            PatchHash = DeveloperSessionCompletionArtifactProtocol.ComputeSha256(payload)
        };

        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Deserialize(artifact));
    }

    [Fact]
    public void Deserialize_RejectsNumericEnumTokens()
    {
        var canonical = DeveloperSessionCompletionArtifactProtocol.Create(CreatePatch());
        var payload = canonical.PatchPayload.Replace(
            "\"operation\":\"Update\"",
            "\"operation\":1",
            StringComparison.Ordinal);
        Assert.NotEqual(canonical.PatchPayload, payload);
        var artifact = canonical with
        {
            PatchPayload = payload,
            PatchHash = DeveloperSessionCompletionArtifactProtocol.ComputeSha256(payload)
        };

        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Deserialize(artifact));
    }

    [Fact]
    public void Deserialize_RejectsUnknownJsonMembers()
    {
        var canonical = DeveloperSessionCompletionArtifactProtocol.Create(CreatePatch());
        var payload = canonical.PatchPayload[..^1] + ",\"unexpected\":true}";
        var artifact = canonical with
        {
            PatchPayload = payload,
            PatchHash = DeveloperSessionCompletionArtifactProtocol.ComputeSha256(payload)
        };

        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Deserialize(artifact));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(short.MaxValue)]
    public void Validate_RejectsUnsupportedSchema(short schemaVersion)
    {
        var valid = DeveloperSessionCompletionArtifactProtocol.Create(CreatePatch());
        var artifact = valid with { SchemaVersion = schemaVersion };

        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Validate(artifact));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("/src/File.cs")]
    [InlineData("C:/src/File.cs")]
    [InlineData("C:src/File.cs")]
    [InlineData("src\\File.cs")]
    [InlineData("src//File.cs")]
    [InlineData("src/./File.cs")]
    [InlineData("src/../File.cs")]
    [InlineData(" src/File.cs")]
    [InlineData("src/File.cs ")]
    [InlineData("src /File.cs")]
    [InlineData("src/\tFile.cs")]
    [InlineData("src/file.cs:stream")]
    public void Create_RejectsNonCanonicalRelativePath(string filePath)
    {
        var patch = WithChanges(CreatePatch(),
            new FilePatch
            {
                FilePath = filePath,
                Operation = PatchOperation.Create,
                NewContent = "content"
            });

        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Create(patch));
    }

    [Fact]
    public void Create_RejectsPathBeyondMutationBoundaryLimit()
    {
        var patch = WithChanges(CreatePatch(),
            new FilePatch
            {
                FilePath = new string('a',
                    DeveloperSessionCompletionArtifactProtocol.MaximumFilePathCharacters + 1),
                Operation = PatchOperation.Create,
                NewContent = "content"
            });

        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Create(patch));
    }

    [Fact]
    public void Create_RejectsCaseInsensitiveDuplicatePaths()
    {
        var patch = WithChanges(CreatePatch(),
            new FilePatch
            {
                FilePath = "src/File.cs",
                Operation = PatchOperation.Create,
                NewContent = "first"
            },
            new FilePatch
            {
                FilePath = "SRC/file.cs",
                Operation = PatchOperation.Create,
                NewContent = "second"
            });

        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Create(patch));
    }

    [Fact]
    public void Create_RejectsOriginalContentHashMismatch()
    {
        var patch = CreatePatch();
        Assert.Single(patch.Changes).OriginalContentHash = new string('0', 64);

        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Create(patch));
    }

    [Fact]
    public void Create_RejectsInvalidOperationContentState()
    {
        var patch = WithChanges(CreatePatch(),
            new FilePatch
            {
                FilePath = "src/Create.cs",
                Operation = PatchOperation.Create,
                OriginalContent = "must-not-exist",
                NewContent = "new"
            });

        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Create(patch));
    }

    [Fact]
    public void Validate_RejectsCanonicalAndHashValidArtifactWithSemanticPathDrift()
    {
        var valid = DeveloperSessionCompletionArtifactProtocol.Create(CreatePatch());
        var payload = valid.PatchPayload.Replace(
            "src/example.cs",
            "src/../secret.cs",
            StringComparison.Ordinal);
        Assert.NotEqual(valid.PatchPayload, payload);
        var forged = valid with
        {
            PatchPayload = payload,
            PatchHash = DeveloperSessionCompletionArtifactProtocol.ComputeSha256(payload)
        };

        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Validate(forged));
    }

    [Fact]
    public void Create_RejectsNullCollectionsAndEntries()
    {
        var nullChanges = CreatePatch();
        nullChanges.Changes = null!;
        var nullChange = CreatePatch();
        nullChange.Changes = [null!];
        var nullCommand = CreatePatch();
        nullCommand.SuggestedCommands = [null!];

        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Create(nullChanges));
        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Create(nullChange));
        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            DeveloperSessionCompletionArtifactProtocol.Create(nullCommand));
    }

    private static void SetPatchText(CodePatch patch, string field, string value)
    {
        var change = Assert.Single(patch.Changes);
        switch (field)
        {
            case nameof(CodePatch.WorkItemId):
                patch.WorkItemId = value;
                break;
            case nameof(CodePatch.AuthorRole):
                patch.AuthorRole = value;
                break;
            case nameof(CodePatch.Summary):
                patch.Summary = value;
                break;
            case nameof(CodePatch.BaseCommitSha):
                patch.BaseCommitSha = value;
                break;
            case nameof(CodePatch.SuggestedCommands):
                patch.SuggestedCommands = [value];
                break;
            case nameof(FilePatch.OriginalContent):
                change.OriginalContent = value;
                change.OriginalContentHash = Hash(value);
                break;
            case nameof(FilePatch.NewContent):
                change.NewContent = value;
                break;
            case nameof(FilePatch.UnifiedDiff):
                change.UnifiedDiff = value;
                break;
            case nameof(FilePatch.Reason):
                change.Reason = value;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(field), field, null);
        }
    }

    private static CodePatch CreatePatch(string original = "old", string updated = "new") => new()
    {
        WorkItemId = "work-item",
        AuthorRole = "developer",
        Summary = "persisted patch",
        Changes =
        [
            new FilePatch
            {
                FilePath = "src/example.cs",
                Operation = PatchOperation.Update,
                OriginalContentHash = Hash(original),
                OriginalContent = original,
                NewContent = updated,
                UnifiedDiff = "@@ -1 +1 @@",
                Reason = "test"
            }
        ],
        SuggestedCommands = ["dotnet test"]
    };

    private static CodePatch WithChanges(CodePatch patch, params FilePatch[] changes)
    {
        patch.Changes = [.. changes];
        return patch;
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Integration;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed class SourceIntegrationFingerprintProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-source-fingerprint",
        Guid.NewGuid().ToString("N"));
    private readonly SourceIntegrationFingerprintProvider _sut;

    public SourceIntegrationFingerprintProviderTests()
    {
        Directory.CreateDirectory(_root);
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] });
        _sut = new SourceIntegrationFingerprintProvider(validator, new AgentOptions { MaxIndexFileBytes = 1024 * 1024 });
    }

    [Fact]
    public async Task CreateAndObserve_MatchPreAndPostTreeAcrossCreateUpdateDelete()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "update.txt"), "before");
        await File.WriteAllTextAsync(Path.Combine(_root, "delete.txt"), "remove");
        var patches = new[]
        {
            Patch(
                Update("update.txt", "before", "after"),
                Delete("delete.txt", "remove"),
                Create("new.txt", "created"))
        };

        var fingerprint = _sut.Create(patches);

        Assert.Equal(64, fingerprint.PatchSetHash.Length);
        Assert.Equal(fingerprint.PreTreeHash, await _sut.ObserveTreeHashAsync(_root, fingerprint.AffectedPaths));

        await File.WriteAllTextAsync(Path.Combine(_root, "update.txt"), "after");
        File.Delete(Path.Combine(_root, "delete.txt"));
        await File.WriteAllTextAsync(Path.Combine(_root, "new.txt"), "created");

        Assert.Equal(fingerprint.PostTreeHash, await _sut.ObserveTreeHashAsync(_root, fingerprint.AffectedPaths));
    }

    [Fact]
    public void Create_SimulatesSequentialChangesToTheSamePath()
    {
        var patches = new[]
        {
            Patch(Create("a.txt", "one")),
            Patch(Update("a.txt", "one", "two")),
            Patch(Delete("a.txt", "two"))
        };

        var fingerprint = _sut.Create(patches);
        var equivalent = _sut.Create([Patch(Create("a.txt", "one")), Patch(Delete("a.txt", "one"))]);

        Assert.Equal(fingerprint.PreTreeHash, fingerprint.PostTreeHash);
        Assert.Equal(equivalent.PreTreeHash, fingerprint.PreTreeHash);
        Assert.Equal(equivalent.PostTreeHash, fingerprint.PostTreeHash);
        Assert.NotEqual(equivalent.PatchSetHash, fingerprint.PatchSetHash);
    }

    [Fact]
    public async Task ObserveTreeHash_IsBomAwareButDetectsSemanticDrift()
    {
        var path = Path.Combine(_root, "a.txt");
        await File.WriteAllTextAsync(path, "same", new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var fingerprint = _sut.Create([Patch(Update("a.txt", "same", "next"))]);

        Assert.Equal(fingerprint.PreTreeHash, await _sut.ObserveTreeHashAsync(_root, fingerprint.AffectedPaths));

        await File.WriteAllTextAsync(path, "changed");
        Assert.NotEqual(fingerprint.PreTreeHash, await _sut.ObserveTreeHashAsync(_root, fingerprint.AffectedPaths));
    }

    [Fact]
    public void Create_RejectsDivergentSequentialOriginalContent()
    {
        var patches = new[]
        {
            Patch(Create("a.txt", "one")),
            Patch(Update("a.txt", "different", "two"))
        };

        var exception = Assert.Throws<InvalidOperationException>(() => _sut.Create(patches));
        Assert.Contains("disagree", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("a/../../outside.txt")]
    [InlineData("/absolute.txt")]
    public void Create_RejectsUnsafePaths(string path)
    {
        Assert.ThrowsAny<Exception>(() => _sut.Create([Patch(Create(path, "content"))]));
    }

    public static IEnumerable<object[]> MalformedFingerprintMetadataCases()
    {
        foreach (var field in new[] { 0, 1 })
        foreach (var malformedCase in Enumerable.Range(0, 5))
        foreach (var offset in new[] { 0, 1023, 4095 })
            yield return [field, malformedCase, offset];
    }

    [Theory]
    [MemberData(nameof(MalformedFingerprintMetadataCases))]
    public void FingerprintFraming_RejectsMalformedMetadataWithoutReplacementCollision(
        int field, int malformedCase, int offset)
    {
        var value = new string('p', offset) + MalformedFingerprintText(malformedCase) + "-private-marker";
        AssertMalformedFingerprintRejected(field, value);
    }

    public static IEnumerable<object[]> MalformedFingerprintPathCases()
    {
        foreach (var malformedCase in Enumerable.Range(0, 5))
        foreach (var offset in new[] { 0, 1000 })
            yield return [malformedCase, offset];
    }

    [Theory]
    [MemberData(nameof(MalformedFingerprintPathCases))]
    public void FingerprintFraming_RejectsMalformedPathWithoutReplacementCollision(int malformedCase, int offset)
    {
        // Remain below the existing 1024-character path limit: this is Unicode admission,
        // not a path-length failure or a filesystem operation on a malformed path.
        var value = new string('p', offset) + MalformedFingerprintText(malformedCase) + "-private-marker.txt";
        AssertMalformedFingerprintRejected(2, value);
    }

    [Theory]
    [MemberData(nameof(MalformedFingerprintMetadataCases))]
    public void FingerprintFraming_PreservesExistingMalformedContentRejection(
        int field, int malformedCase, int offset)
    {
        var value = new string('p', offset) + MalformedFingerprintText(malformedCase) + "-private-marker";
        var change = field == 0 ? Create("a.txt", value) : Update("a.txt", value, "next");
        AssertFingerprintUnicodeException(Record.Exception(() => _sut.Create([Patch(change)])));
    }

    public static IEnumerable<object[]> ValidFingerprintMetadataCases()
    {
        foreach (var field in new[] { 0, 1 })
        foreach (var valueCase in Enumerable.Range(0, 9))
            yield return [field, valueCase];
    }

    [Theory]
    [MemberData(nameof(ValidFingerprintMetadataCases))]
    public void FingerprintFraming_PreservesValidV1Metadata(int field, int valueCase)
    {
        AssertLegacySingleCreate(FingerprintPatch(field, ValidFingerprintText(valueCase)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void FingerprintFraming_PreservesValidV1ContentAcrossChunkBoundaries(int valueCase)
    {
        AssertLegacySingleCreate(Patch(Create("a.txt", ValidFingerprintText(valueCase)!)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void FingerprintFraming_KeepsNullEmptyAndEmbeddedNulDistinct(int field)
    {
        var hashes = new string?[] { null, "", "\0", "a\0b", "ab" }
            .Select(value => _sut.Create([FingerprintPatch(field, value)]).PatchSetHash)
            .ToArray();
        Assert.Equal(hashes.Length, hashes.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void FingerprintFraming_PreservesIndependentV1GoldenAcrossOperations()
    {
        var patch = Patch(
            Create("Folder/New.txt", "a\0\U0001F642"),
            Update("keep.txt", "\uFEFFbefore", "after\n\u00E9"),
            Delete("gone.txt", "remove"));
        patch.WorkItemId = "work\0\U0001F30D";
        patch.BaseCommitSha = "";
        var fingerprint = _sut.Create([patch]);

        // Independently calculated from the documented binary v1 frame, not from the SUT.
        Assert.Equal("938404f095b0c620084a855f8facb37c1640cd1fc5e715110de9c93af28b7afd", fingerprint.PatchSetHash);
        Assert.Equal("85ac4e2a9b2a08f31dff7466e85068d8e3bc90698c3a1b7f44a50bb0c5ebae27", fingerprint.PreTreeHash);
        Assert.Equal("94df4668990ccafb347971d27e49c920dc4d3cc81d48a334f371936cf9101771", fingerprint.PostTreeHash);
        Assert.Equal(new[] { "Folder/New.txt", "gone.txt", "keep.txt" }, fingerprint.AffectedPaths);
        Assert.Equal(LegacyFingerprintPatchHash(patch), fingerprint.PatchSetHash);
    }

    public static IEnumerable<object[]> LargeFingerprintFields()
    {
        foreach (var field in Enumerable.Range(0, 4))
        foreach (var alphabet in Enumerable.Range(0, 3))
            yield return [field, alphabet];
    }

    [Theory]
    [MemberData(nameof(LargeFingerprintFields))]
    public void FingerprintFraming_DoesNotAllocateFullSizedUtf8Fields(int field, int alphabet)
    {
        const int characters = 512 * 1024;
        var value = alphabet switch
        {
            0 => new string('x', characters),
            1 => new string('\u6C49', characters),
            _ => string.Concat(Enumerable.Repeat("\U0001F642", characters / 2))
        };
        var patch = field switch
        {
            0 or 1 => FingerprintPatch(field, value),
            2 => Patch(Create("a.txt", value)),
            _ => Patch(Update("a.txt", value, "next"))
        };
        CodePatch[] input = [patch];
        // Fixture construction, source strings, expected hashes and warm-up are outside
        // the synchronous managed-allocation measurement. This is not an RSS/CPU limit.
        var expected = _sut.Create(input);
        _sut.Create(input);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = _sut.Create(input);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(expected.PatchSetHash, actual.PatchSetHash);
        Assert.Equal(expected.PreTreeHash, actual.PreTreeHash);
        Assert.Equal(expected.PostTreeHash, actual.PostTreeHash);
        Assert.True(allocated <= 128 * 1024,
            $"Fingerprint temporary allocations must stay below 128 KiB; field={field}, alphabet={alphabet}, allocated={allocated}.");
    }

    private void AssertMalformedFingerprintRejected(int field, string value)
    {
        var replacement = System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(value));
        var malformedPatch = FingerprintPatch(field, value);
        var valid = _sut.Create([FingerprintPatch(field, replacement)]);
        Assert.Equal(LegacyFingerprintPatchHash(malformedPatch), valid.PatchSetHash);

        CodingAgent.Application.Abstractions.SourceIntegrationFingerprint? admitted = null;
        var exception = Record.Exception(() => admitted = _sut.Create([malformedPatch]));
        if (exception is null)
        {
            // The original provider reaches here: record the real public API collision
            // before the fail-closed assertion, rather than testing only a reference hash.
            Assert.Equal(valid.PatchSetHash, admitted!.PatchSetHash);
        }
        Assert.True(exception is InvalidDataException,
            $"Malformed fingerprint field must be rejected; field={field}; replacement-equivalent admission={admitted?.PatchSetHash == valid.PatchSetHash}.");
        AssertFingerprintUnicodeException(exception);
    }

    private static void AssertFingerprintUnicodeException(Exception? exception)
    {
        var invalid = Assert.IsType<InvalidDataException>(exception);
        Assert.Equal("Text content is not valid Unicode for its encoding.", invalid.Message);
        Assert.Null(invalid.InnerException);
        Assert.Empty(invalid.Data);
        Assert.DoesNotContain("private-marker", invalid.ToString(), StringComparison.Ordinal);
    }

    private void AssertLegacySingleCreate(CodePatch patch)
    {
        var fingerprint = _sut.Create([patch]);
        var change = Assert.Single(patch.Changes);
        var canonicalPath = change.FilePath.Replace('\\', '/').ToLowerInvariant();
        Assert.Equal(LegacyFingerprintPatchHash(patch), fingerprint.PatchSetHash);
        Assert.Equal(LegacyFingerprintFrameHash(["source-affected-tree/v1", canonicalPath, "absent", null]),
            fingerprint.PreTreeHash);
        Assert.Equal(LegacyFingerprintFrameHash(["source-affected-tree/v1", canonicalPath, "file", Hash(change.NewContent!).ToLowerInvariant()]),
            fingerprint.PostTreeHash);
    }

    private static CodePatch FingerprintPatch(int field, string? value)
    {
        var patch = Patch(Create("a.txt", "content"));
        switch (field)
        {
            case 0: patch.WorkItemId = value!; break; // Preserve existing runtime null framing.
            case 1: patch.BaseCommitSha = value; break;
            case 2: patch.Changes[0].FilePath = value!; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
        return patch;
    }

    private static string MalformedFingerprintText(int valueCase) => valueCase switch
    {
        0 => "\uD800",
        1 => "\uDC00",
        2 => "\uDC00\uD800",
        3 => "\uD800x",
        4 => "\uD800\uD800",
        _ => throw new ArgumentOutOfRangeException(nameof(valueCase))
    };

    private static string? ValidFingerprintText(int valueCase) => valueCase switch
    {
        0 => null,
        1 => "",
        2 => "a\0b",
        3 => "\uFFFD",
        4 => "e\u0301-\u00E9-\u6C49-\U0001F642",
        5 => new string('x', 1023) + "\U0001F642" + new string('y', 2048),
        6 => new string('\u6C49', 2047) + "\U0001F30D" + new string('\u00E9', 2048),
        7 => "\uFEFF" + string.Concat(Enumerable.Repeat("\U0001F642", 2048)),
        8 => new string('\u6C49', 1024) + "\0" + new string('\u6C49', 1024),
        _ => throw new ArgumentOutOfRangeException(nameof(valueCase))
    };

    private static string LegacyFingerprintPatchHash(CodePatch patch)
    {
        // Independent allocation-heavy reference is deliberately test-only. This also
        // describes the pre-fix replacement behavior for the malformed witness cases.
        var fields = new List<string?>
        {
            "source-patch-set/v1", "1", "0", patch.WorkItemId, patch.BaseCommitSha,
            patch.Changes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        for (var index = 0; index < patch.Changes.Count; index++)
        {
            var change = patch.Changes[index];
            fields.Add(index.ToString(System.Globalization.CultureInfo.InvariantCulture));
            fields.Add(change.FilePath.Replace('\\', '/').ToLowerInvariant());
            fields.Add(((int)change.Operation).ToString(System.Globalization.CultureInfo.InvariantCulture));
            fields.Add(change.OriginalContentHash?.ToLowerInvariant());
            fields.Add(change.OriginalContent);
            fields.Add(change.NewContent);
        }
        return LegacyFingerprintFrameHash(fields);
    }

    private static string LegacyFingerprintFrameHash(IEnumerable<string?> fields)
    {
        using var stream = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (var value in fields)
        {
            if (value is null)
            {
                stream.WriteByte(0);
                continue;
            }
            var bytes = System.Text.Encoding.UTF8.GetBytes(value);
            stream.WriteByte(1);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            stream.Write(length);
            stream.Write(bytes);
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }

    private static CodePatch Patch(params FilePatch[] changes) => new()
    {
        WorkItemId = "step",
        Changes = changes.ToList()
    };

    private static FilePatch Create(string path, string content) => new()
    {
        FilePath = path,
        Operation = PatchOperation.Create,
        NewContent = content
    };

    private static FilePatch Update(string path, string original, string next) => new()
    {
        FilePath = path,
        Operation = PatchOperation.Update,
        OriginalContent = original,
        OriginalContentHash = Hash(original),
        NewContent = next
    };

    private static FilePatch Delete(string path, string original) => new()
    {
        FilePath = path,
        Operation = PatchOperation.Delete,
        OriginalContent = original,
        OriginalContentHash = Hash(original)
    };

    private static string Hash(string content) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

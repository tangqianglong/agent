using System.Text.Json.Nodes;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class ConversationRecentWindowTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 199)]
    [InlineData(true, 199)]
    [InlineData(false, 200)]
    [InlineData(true, 200)]
    [InlineData(false, 201)]
    [InlineData(true, 201)]
    [InlineData(false, 437)]
    [InlineData(true, 437)]
    public async Task RecentWindow_ReturnsNewest200ChronologicallyWithoutChangingForwardPages(bool file, int count)
    {
        using var fixture = new MemoryFixture(file);
        var memory = fixture.Memory;
        var conversationId = Guid.NewGuid();
        var written = await WriteAsync(memory, conversationId, count);

        var recent = await memory.GetAsync(conversationId, CancellationToken.None);
        var owned = await memory.GetAsync(AgentResourceOwner.LocalDevelopment, conversationId, CancellationToken.None);
        var expected = written.TakeLast(200).ToArray();
        Assert.Equal(expected.Select(entry => entry.Id), recent.Select(entry => entry.Id));
        Assert.Equal(expected.Select(entry => entry.Sequence), recent.Select(entry => entry.Sequence));
        Assert.Equal(expected.Select(entry => entry.Content), recent.Select(entry => entry.Content));
        Assert.Equal(expected.Select(entry => entry.Id), owned.Select(entry => entry.Id));
        Assert.All(recent.Zip(owned), pair => Assert.NotSame(pair.First, pair.Second));

        var firstPage = await memory.GetAsync(conversationId, 0, 200, CancellationToken.None);
        var secondPage = await memory.GetAsync(conversationId, 200, 500, CancellationToken.None);
        Assert.Equal(written.Take(200).Select(entry => entry.Id), firstPage.Select(entry => entry.Id));
        Assert.Equal(written.Skip(200).Select(entry => entry.Id), secondPage.Select(entry => entry.Id));
        Assert.Equal(written.Select(entry => entry.Id), firstPage.Concat(secondPage).Select(entry => entry.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecentWindow_SelectionIsOwnerScopedAndReplayDoesNotMoveTheWindow(bool file)
    {
        using var fixture = new MemoryFixture(file);
        var memory = fixture.Memory;
        var owner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        var otherPrincipal = new AgentResourceOwner(owner.TenantIdSha256, new string('c', 64));
        var otherTenant = new AgentResourceOwner(new string('d', 64), owner.PrincipalIdSha256);
        var conversationId = Guid.NewGuid();
        var written = await WriteAsync(memory, conversationId, 201, owner);
        var otherConversation = Guid.NewGuid();
        foreach (var other in new[] { otherPrincipal, otherTenant, AgentResourceOwner.LocalDevelopment })
            await WriteAsync(memory, conversationId, 3, other);
        await WriteAsync(memory, otherConversation, 2, owner);
        var replay = await memory.AddAsync(owner, written[0], CancellationToken.None);
        Assert.Equal(1, replay.Sequence);
        var next = await memory.AddAsync(owner, Entry(conversationId, 202), CancellationToken.None);
        Assert.Equal(202, next.Sequence);

        var recent = await memory.GetAsync(owner, conversationId, CancellationToken.None);
        Assert.Equal(written.Skip(2).Append(next).Select(entry => entry.Id), recent.Select(entry => entry.Id));
        Assert.Equal(Enumerable.Range(3, 200).Select(value => (long)value), recent.Select(entry => entry.Sequence));
        foreach (var other in new[] { otherPrincipal, otherTenant, AgentResourceOwner.LocalDevelopment })
        {
            var foreign = await memory.GetAsync(other, conversationId, CancellationToken.None);
            Assert.Equal(3, foreign.Count);
            Assert.DoesNotContain(foreign, entry => written.Any(own => own.Id == entry.Id));
        }
        Assert.Equal(2, (await memory.GetAsync(owner, otherConversation, CancellationToken.None)).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecentWindow_ReturnedEntriesCannotRewriteStoredHistory(bool file)
    {
        using var fixture = new MemoryFixture(file);
        var memory = fixture.Memory;
        var conversationId = Guid.NewGuid();
        var written = await WriteAsync(memory, conversationId, 201);
        var recent = await memory.GetAsync(conversationId, CancellationToken.None);
        var last = recent[^1];
        last.Id = Guid.NewGuid();
        last.Sequence = long.MaxValue;
        last.Content = "mutated-caller-copy";
        last.ConversationId = Guid.NewGuid();
        last.RecipientRole = "secret-recipient";

        var restored = await fixture.Reopen().GetAsync(conversationId, CancellationToken.None);
        Assert.Equal(written.TakeLast(200).Select(entry => entry.Id), restored.Select(entry => entry.Id));
        Assert.Equal(written.TakeLast(200).Select(entry => entry.Sequence), restored.Select(entry => entry.Sequence));
        Assert.Equal(written[^1].Content, restored[^1].Content);
        Assert.All(restored, entry => Assert.Equal(conversationId, entry.ConversationId));
        Assert.All(restored, entry => Assert.Null(entry.RecipientRole));
    }

    [Fact]
    public async Task RecentWindow_FileReopenSelectsBySequenceNotPhysicalArrayPosition()
    {
        using var fixture = new MemoryFixture(file: true);
        var conversationId = Guid.NewGuid();
        var written = await WriteAsync(fixture.Memory, conversationId, 205);
        var path = fixture.ConversationPath(conversationId);
        var array = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsArray();
        var reordered = new JsonArray(array.Reverse().Select(node => node!.DeepClone()).ToArray());
        await File.WriteAllTextAsync(path, reordered.ToJsonString());
        var bytesBefore = await File.ReadAllBytesAsync(path);

        var recent = await fixture.Reopen().GetAsync(conversationId, CancellationToken.None);

        Assert.Equal(written.TakeLast(200).Select(entry => entry.Id), recent.Select(entry => entry.Id));
        Assert.Equal(written.TakeLast(200).Select(entry => entry.Sequence), recent.Select(entry => entry.Sequence));
        Assert.Equal(bytesBefore, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task RecentWindow_FileRejectsCorruptOldEvidenceOutsideRecentWindowWithoutRewriting()
    {
        using var fixture = new MemoryFixture(file: true);
        var conversationId = Guid.NewGuid();
        await WriteAsync(fixture.Memory, conversationId, 201);
        var path = fixture.ConversationPath(conversationId);
        var array = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsArray();
        array[0]!["id"] = Guid.Empty.ToString();
        await File.WriteAllTextAsync(path, array.ToJsonString());
        var bytesBefore = await File.ReadAllBytesAsync(path);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Reopen().GetAsync(conversationId, CancellationToken.None));
        Assert.Equal(bytesBefore, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecentWindow_CancellationNullOwnerAndUnknownConversationRemainBounded(bool file)
    {
        using var fixture = new MemoryFixture(file);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Memory.GetAsync(Guid.NewGuid(), cancellation.Token));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            fixture.Memory.GetAsync(null!, Guid.NewGuid(), CancellationToken.None));
        Assert.Empty(await fixture.Memory.GetAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Empty(await fixture.Memory.GetAsync(Guid.Empty, CancellationToken.None));
    }

    private static async Task<List<ConversationEntry>> WriteAsync(
        IConversationMemory memory, Guid conversationId, int count, AgentResourceOwner? owner = null)
    {
        var entries = new List<ConversationEntry>(count);
        for (var index = 1; index <= count; index++)
            entries.Add(await memory.AddAsync(owner ?? AgentResourceOwner.LocalDevelopment,
                Entry(conversationId, index), CancellationToken.None));
        return entries;
    }

    private static ConversationEntry Entry(Guid conversationId, int index) => new()
    {
        ConversationId = conversationId,
        RunId = Guid.NewGuid(),
        Type = ConversationEntryType.AgentMessage,
        Role = "Reviewer",
        Content = $"window-entry-{index:D4}"
    };

    private sealed class MemoryFixture : IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "CodingAgent.UnitTests"));
        private readonly string? _storagePath;
        public IConversationMemory Memory { get; }

        public MemoryFixture(bool file)
        {
            if (file)
                _storagePath = Path.Combine(_parent, Guid.NewGuid().ToString("N"));
            Memory = _storagePath is null ? new InMemoryConversationMemory() : OpenFileMemory();
        }

        public IConversationMemory Reopen() => _storagePath is null ? Memory : OpenFileMemory();
        public string ConversationPath(Guid id) => Path.Combine(CheckedStoragePath(), $"{id:N}.json");
        private FileConversationMemory OpenFileMemory() =>
            new(CheckedStoragePath(), NullLogger<FileConversationMemory>.Instance);
        private string CheckedStoragePath()
        {
            var full = Path.GetFullPath(_storagePath!);
            Assert.StartsWith(_parent + Path.DirectorySeparatorChar, full, StringComparison.OrdinalIgnoreCase);
            Assert.True(Guid.TryParseExact(Path.GetFileName(full), "N", out _));
            Assert.Equal(_parent, Path.GetDirectoryName(full));
            Assert.False(Directory.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0);
            return full;
        }
        public void Dispose()
        {
            if (_storagePath is null) return;
            var full = CheckedStoragePath();
            if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
        }
    }
}

using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.DependencyInjection;
using CodingAgent.Infrastructure.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.UnitTests;

public sealed class InMemoryConversationSnapshotOwnershipTests
{
    private static readonly string[] Boundaries =
    [
        "input", "write-result", "entry-replay", "read", "page",
        "idempotent-input", "idempotent-write", "idempotent-replay", "without-key"
    ];

    public static IEnumerable<object[]> MutableBoundaries()
    {
        foreach (var boundary in Boundaries)
        foreach (var field in new[] { "Id", "ConversationId", "RunId", "Sequence", "Type", "Role", "RecipientRole", "Content", "Timestamp" })
        foreach (var tenant in new[] { false, true })
            yield return [boundary, field, tenant];
    }

    [Theory]
    [MemberData(nameof(MutableBoundaries))]
    public async Task CallerMutation_CannotRewriteStoredAuthorityOrPagination(string boundary, string field, bool tenant)
    {
        var fixture = new Fixture(tenant);
        var (exposed, expected, idempotent) = await fixture.ExposeAsync(boundary);
        Mutate(exposed, field);

        Assert.Equal(expected, await fixture.ReadAsync());
        var replay = await fixture.Memory.AddAsync(fixture.Owner, expected.ToEntry(), CancellationToken.None);
        Assert.Equal(expected, Values.From(replay));
        if (idempotent)
        {
            var result = await fixture.Memory.AddIdempotentAsync(
                fixture.Owner, fixture.Request(), fixture.Idempotency, CancellationToken.None);
            Assert.True(result.Replayed);
            Assert.Equal(expected, Values.From(result.Entry));
        }
        var next = await fixture.Memory.AddAsync(fixture.Owner, fixture.Request(), CancellationToken.None);
        Assert.Equal(2, next.Sequence);
        var page = Assert.Single(await fixture.Memory.GetAsync(fixture.Owner, fixture.ConversationId, 1, 1, CancellationToken.None));
        Assert.Equal(next.Id, page.Id);
        Assert.Equal(new long[] { 1, 2 }, (await fixture.Memory.GetAsync(
            fixture.Owner, fixture.ConversationId, CancellationToken.None)).Select(entry => entry.Sequence));
    }

    public static IEnumerable<object[]> TamperedReplayBoundaries()
    {
        foreach (var boundary in new[] { "input", "read", "idempotent-replay" })
        foreach (var tenant in new[] { false, true })
            yield return [boundary, tenant];
    }

    [Theory]
    [MemberData(nameof(TamperedReplayBoundaries))]
    public async Task TamperingWithPublishedContent_CannotAuthorizeConflictingEntryReplay(string boundary, bool tenant)
    {
        var fixture = new Fixture(tenant);
        var (exposed, expected, _) = await fixture.ExposeAsync(boundary);
        exposed.Content = "forged replacement";
        var forged = expected.ToEntry();
        forged.Content = exposed.Content;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Memory.AddAsync(
            fixture.Owner, forged, CancellationToken.None));
        Assert.Equal(expected, await fixture.ReadAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReusingInputAcrossOwners_CannotMutateEarlierOwnerOrEarlierResult(bool tenant)
    {
        var fixture = new Fixture(tenant);
        var shared = fixture.Request();
        var first = await fixture.Memory.AddAsync(fixture.Owner, shared, CancellationToken.None);
        var expected = Values.From(first);
        await fixture.Memory.AddAsync(fixture.OtherOwner, fixture.Request(), CancellationToken.None);
        var second = await fixture.Memory.AddAsync(fixture.OtherOwner, shared, CancellationToken.None);
        Assert.Equal(2, second.Sequence);
        Assert.Equal(expected, Values.From(first));
        Assert.Equal(expected, await fixture.ReadAsync());
        second.Content = "other owner edit";
        shared.Role = "reused input edit";
        Assert.Equal(expected, await fixture.ReadAsync());
        Assert.Equal(new long[] { 1, 2 }, (await fixture.Memory.GetAsync(
            fixture.OtherOwner, fixture.ConversationId, CancellationToken.None)).Select(entry => entry.Sequence));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentReaders_OwnIndependentMutableSnapshots(bool tenant)
    {
        var fixture = new Fixture(tenant);
        var (_, expected, _) = await fixture.ExposeAsync("write-result");
        var snapshots = await Task.WhenAll(Enumerable.Range(0, 32).Select(async _ =>
            Assert.Single(await fixture.Memory.GetAsync(fixture.Owner, fixture.ConversationId, CancellationToken.None))));
        await Task.WhenAll(snapshots.Select((snapshot, index) => Task.Run(() => snapshot.Content = $"reader-{index}")));
        for (var index = 0; index < snapshots.Length; index++)
            Assert.Equal($"reader-{index}", snapshots[index].Content);
        Assert.Equal(expected, await fixture.ReadAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContendedIdempotentResponses_CannotRewriteEachOtherOrFutureReplay(bool tenant)
    {
        var fixture = new Fixture(tenant);
        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => fixture.Memory.AddIdempotentAsync(
            fixture.Owner, fixture.Request(), fixture.Idempotency, CancellationToken.None))));
        Assert.Single(results, result => !result.Replayed);
        var expected = Values.From(results[0].Entry);
        Assert.All(results, result => Assert.Equal(expected, Values.From(result.Entry)));
        await Task.WhenAll(results.Select((result, index) => Task.Run(() => result.Entry.Content = $"response-{index}")));
        for (var index = 0; index < results.Length; index++)
            Assert.Equal($"response-{index}", results[index].Entry.Content);
        Assert.Equal(expected, await fixture.ReadAsync());
        var replay = await fixture.Memory.AddIdempotentAsync(fixture.Owner, fixture.Request(), fixture.Idempotency, CancellationToken.None);
        Assert.True(replay.Replayed);
        Assert.Equal(expected, Values.From(replay.Entry));
    }

    [Fact]
    public async Task DefaultRegisteredSingleton_DoesNotLetOneScopeEditAnotherScopesHistory()
    {
        var configuration = new ConfigurationBuilder().AddValidAgentSecurityDefaults().Build();
        var services = new ServiceCollection();
        services.AddCodingAgent(configuration, runsWorker: false);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var firstScope = provider.CreateScope();
        using var secondScope = provider.CreateScope();
        var memory = firstScope.ServiceProvider.GetRequiredService<IConversationMemory>();
        Assert.IsType<InMemoryConversationMemory>(memory);
        Assert.Same(memory, secondScope.ServiceProvider.GetRequiredService<IConversationMemory>());
        var fixture = new Fixture(tenant: true, memory);
        var (exposed, expected, _) = await fixture.ExposeAsync("write-result");
        exposed.Content = "scope-local redaction";
        var observed = Assert.Single(await secondScope.ServiceProvider.GetRequiredService<IConversationMemory>()
            .GetAsync(fixture.Owner, fixture.ConversationId, CancellationToken.None));
        Assert.Equal(expected, Values.From(observed));
    }

    public static IEnumerable<object[]> CompatibleWrites()
    {
        foreach (var kind in new[] { "write", "idempotent", "without-key" })
        foreach (var tenant in new[] { false, true })
            yield return [kind, tenant];
    }

    [Theory]
    [MemberData(nameof(CompatibleWrites))]
    public async Task SuccessfulWrite_PreservesInputMetadataAssignmentAndAllMessageFields(string kind, bool tenant)
    {
        var fixture = new Fixture(tenant);
        var request = fixture.Request();
        request.ConversationId = Guid.Empty;
        request.RunId = fixture.ConversationId;
        var before = DateTimeOffset.UtcNow;
        var result = kind == "write"
            ? await fixture.Memory.AddAsync(fixture.Owner, request, CancellationToken.None)
            : (await fixture.Memory.AddIdempotentAsync(fixture.Owner, request,
                kind == "idempotent" ? fixture.Idempotency : null, CancellationToken.None)).Entry;
        Assert.Equal(fixture.ConversationId, request.ConversationId);
        Assert.Equal(1, request.Sequence);
        Assert.InRange(request.Timestamp, before, DateTimeOffset.UtcNow);
        Assert.Equal(Values.From(request), Values.From(result));
        Assert.Equal(Values.From(result), await fixture.ReadAsync());
    }

    [Theory]
    [MemberData(nameof(CompatibleWrites))]
    public async Task CancelledWrite_PreservesCallerAndPublishesNothing(string kind, bool tenant)
    {
        var fixture = new Fixture(tenant);
        var request = fixture.Request();
        var original = Values.From(request);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            if (kind == "write") await fixture.Memory.AddAsync(fixture.Owner, request, cancellation.Token);
            else await fixture.Memory.AddIdempotentAsync(fixture.Owner, request,
                kind == "idempotent" ? fixture.Idempotency : null, cancellation.Token);
        });
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(original, Values.From(request));
        Assert.Empty(await fixture.Memory.GetAsync(fixture.Owner, fixture.ConversationId, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrueRequestHashConflict_RemainsRejectedWithoutChangingAuthority(bool tenant)
    {
        var fixture = new Fixture(tenant);
        var (_, expected, _) = await fixture.ExposeAsync("idempotent-write");
        await Assert.ThrowsAsync<ConversationIdempotencyConflictException>(() => fixture.Memory.AddIdempotentAsync(
            fixture.Owner, fixture.Request(), new ConversationMessageIdempotency(fixture.Idempotency.KeyHash, new string('f', 64)),
            CancellationToken.None));
        Assert.Equal(expected, await fixture.ReadAsync());
    }

    [Fact]
    public void SnapshotContract_CoversEveryPublicConversationEntryProperty()
    {
        string[] fields = ["Id", "ConversationId", "RunId", "Sequence", "Type", "Role", "RecipientRole", "Content", "Timestamp"];
        Assert.Equal(fields.Order(), typeof(ConversationEntry).GetProperties().Select(property => property.Name).Order());
    }

    [Fact]
    public async Task LegacyLocalOwnerOverloads_AlsoReturnDetachedSnapshots()
    {
        var memory = new InMemoryConversationMemory();
        var fixture = new Fixture(tenant: false, memory);
        var input = fixture.Request();
        var result = await memory.AddAsync(input, CancellationToken.None);
        var expected = Values.From(result);
        var read = Assert.Single(await memory.GetAsync(fixture.ConversationId, CancellationToken.None));
        var page = Assert.Single(await memory.GetAsync(fixture.ConversationId, 0, 1, CancellationToken.None));
        result.Content = "result edit";
        read.RecipientRole = "reader edit";
        page.Role = "page edit";
        input.Id = Guid.NewGuid();
        Assert.Equal(expected, Values.From(Assert.Single(await memory.GetAsync(fixture.ConversationId, CancellationToken.None))));
    }

    private static void Mutate(ConversationEntry entry, string field)
    {
        switch (field)
        {
            case "Id": entry.Id = Guid.NewGuid(); break;
            case "ConversationId": entry.ConversationId = Guid.NewGuid(); break;
            case "RunId": entry.RunId = Guid.NewGuid(); break;
            case "Sequence": entry.Sequence = 9876; break;
            case "Type": entry.Type = (ConversationEntryType)int.MaxValue; break;
            case "Role": entry.Role = "tampered role"; break;
            case "RecipientRole": entry.RecipientRole = "tampered recipient"; break;
            case "Content": entry.Content = "tampered content"; break;
            case "Timestamp": entry.Timestamp = DateTimeOffset.MinValue; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
    }

    private sealed class Fixture(bool tenant, IConversationMemory? memory = null)
    {
        private static readonly AgentResourceOwner Tenant = new(new string('a', 64), new string('b', 64));
        internal IConversationMemory Memory { get; } = memory ?? new InMemoryConversationMemory();
        internal AgentResourceOwner Owner { get; } = tenant ? Tenant : AgentResourceOwner.LocalDevelopment;
        internal AgentResourceOwner OtherOwner => Owner == Tenant ? AgentResourceOwner.LocalDevelopment : Tenant;
        internal Guid ConversationId { get; } = Guid.NewGuid();
        private Guid RunId { get; } = Guid.NewGuid();
        internal ConversationMessageIdempotency Idempotency { get; } = new(new string('c', 64), new string('d', 64));
        internal ConversationEntry Request() => new()
        {
            ConversationId = ConversationId, RunId = RunId, Role = "Architect", RecipientRole = "Developer", Content = "stable history",
            Type = ConversationEntryType.Plan, Sequence = 73, Timestamp = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)
        };
        internal async Task<Values> ReadAsync() => Values.From(Assert.Single(
            await Memory.GetAsync(Owner, ConversationId, CancellationToken.None)));
        internal async Task<(ConversationEntry Exposed, Values Expected, bool Idempotent)> ExposeAsync(string boundary)
        {
            var input = Request();
            var idempotent = boundary.StartsWith("idempotent-", StringComparison.Ordinal);
            var result = idempotent || boundary == "without-key"
                ? (await Memory.AddIdempotentAsync(Owner, input, idempotent ? Idempotency : null, CancellationToken.None)).Entry
                : await Memory.AddAsync(Owner, input, CancellationToken.None);
            var expected = Values.From(result);
            var exposed = boundary switch
            {
                "input" or "idempotent-input" => input,
                "entry-replay" => await Memory.AddAsync(Owner, expected.ToEntry(), CancellationToken.None),
                "read" => Assert.Single(await Memory.GetAsync(Owner, ConversationId, CancellationToken.None)),
                "page" => Assert.Single(await Memory.GetAsync(Owner, ConversationId, 0, 1, CancellationToken.None)),
                "idempotent-replay" => (await Memory.AddIdempotentAsync(Owner, Request(), Idempotency, CancellationToken.None)).Entry,
                _ => result
            };
            return (exposed, expected, idempotent);
        }
    }

    private sealed record Values(Guid Id, Guid ConversationId, Guid RunId, long Sequence, ConversationEntryType Type,
        string Role, string? RecipientRole, string Content, DateTimeOffset Timestamp)
    {
        internal static Values From(ConversationEntry entry) => new(entry.Id, entry.ConversationId, entry.RunId,
            entry.Sequence, entry.Type, entry.Role, entry.RecipientRole, entry.Content, entry.Timestamp);
        internal ConversationEntry ToEntry() => new()
        {
            Id = Id, ConversationId = ConversationId, RunId = RunId, Sequence = Sequence, Type = Type,
            Role = Role, RecipientRole = RecipientRole, Content = Content, Timestamp = Timestamp
        };
    }
}

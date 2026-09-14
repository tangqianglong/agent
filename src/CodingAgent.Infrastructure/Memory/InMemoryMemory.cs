using System.Collections.Concurrent;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Memory;

// Project indexes belong to one run/request scope, not the lifetime of the host.
public sealed class InMemoryProjectMemory : IProjectMemory, IDisposable
{
    private readonly object _syncRoot = new();
    private readonly Dictionary<string, ProjectIndex> _indexes = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public Task SetAsync(string projectPath, ProjectIndex index, CancellationToken cancellationToken)
    {
        lock (_syncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            _indexes[Path.GetFullPath(projectPath)] = index;
            return Task.CompletedTask;
        }
    }

    public Task<ProjectIndex?> GetAsync(string projectPath, CancellationToken cancellationToken)
    {
        lock (_syncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            _indexes.TryGetValue(Path.GetFullPath(projectPath), out var value);
            return Task.FromResult(value);
        }
    }

    public void Dispose()
    {
        lock (_syncRoot)
        {
            if (_disposed)
                return;

            _disposed = true;
            // Revoke admission and release source graphs atomically; late writes cannot repopulate the store.
            _indexes.Clear();
        }
    }
}

public sealed class InMemoryConversationMemory : IConversationMemory
{
    private readonly ConcurrentDictionary<ConversationKey, ConversationChannel> _channels = new();
    private readonly ConcurrentDictionary<ConversationIdempotencyKey, ConversationIdempotencyState> _idempotency = new();

    public Task<ConversationWriteResult> AddIdempotentAsync(
        AgentResourceOwner owner,
        ConversationEntry entry,
        ConversationMessageIdempotency? idempotency,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(entry);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateEntry(entry);
        if (idempotency is null)
            return Task.FromResult(new ConversationWriteResult(AddCore(owner, entry).ToEntry(), Replayed: false));

        var key = new ConversationIdempotencyKey(owner, idempotency.KeyHash);
        var state = _idempotency.GetOrAdd(
            key,
            static (_, requestHash) => new ConversationIdempotencyState(requestHash),
            idempotency.RequestHash);
        lock (state.SyncRoot)
        {
            if (!state.RequestHash.Equals(idempotency.RequestHash, StringComparison.Ordinal))
                throw new ConversationIdempotencyConflictException();
            if (state.Entry is not null)
                return Task.FromResult(new ConversationWriteResult(state.Entry.ToEntry(), Replayed: true));

            state.Entry = AddCore(owner, entry);
            return Task.FromResult(new ConversationWriteResult(state.Entry.ToEntry(), Replayed: false));
        }
    }

    public Task<ConversationEntry> AddAsync(
        AgentResourceOwner owner,
        ConversationEntry entry,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(entry);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateEntry(entry);
        return Task.FromResult(AddCore(owner, entry).ToEntry());
    }

    private StoredConversationEntry AddCore(AgentResourceOwner owner, ConversationEntry entry)
    {
        var key = new ConversationKey(owner, entry.ConversationId);
        var channel = _channels.GetOrAdd(key, static _ => new ConversationChannel());
        lock (channel.SyncRoot)
        {
            if (channel.EntriesById.TryGetValue(entry.Id, out var existing))
            {
                EnsureSameLogicalEntry(existing, entry);
                return existing;
            }

            entry.Sequence = ++channel.LastSequence;
            entry.Timestamp = DateTimeOffset.UtcNow;
            var stored = StoredConversationEntry.From(entry);
            channel.Entries.Add(stored);
            channel.EntriesById.Add(stored.Id, stored);
            return stored;
        }
    }

    private static void ValidateEntry(ConversationEntry entry)
    {
        if (entry.ConversationId == Guid.Empty) entry.ConversationId = entry.RunId;
        if (entry.ConversationId == Guid.Empty) throw new ArgumentException("ConversationId 不能为空。", nameof(entry));
        if (entry.Id == Guid.Empty) throw new ArgumentException("Id 不能为空。", nameof(entry));
        if (string.IsNullOrWhiteSpace(entry.Role)) throw new ArgumentException("Role 不能为空。", nameof(entry));
        if (string.IsNullOrWhiteSpace(entry.Content)) throw new ArgumentException("Content 不能为空。", nameof(entry));
    }

    public Task<ConversationEntry> AddAsync(
        ConversationEntry entry,
        CancellationToken cancellationToken) =>
        AddAsync(AgentResourceOwner.LocalDevelopment, entry, cancellationToken);

    public Task<IReadOnlyList<ConversationEntry>> GetAsync(
        Guid conversationId,
        CancellationToken cancellationToken) =>
        GetAsync(AgentResourceOwner.LocalDevelopment, conversationId, cancellationToken);

    public Task<IReadOnlyList<ConversationEntry>> GetAsync(
        Guid conversationId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken) =>
        GetAsync(
            AgentResourceOwner.LocalDevelopment,
            conversationId,
            afterSequence,
            limit,
            cancellationToken);

    public Task<IReadOnlyList<ConversationEntry>> GetAsync(
        AgentResourceOwner owner,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_channels.TryGetValue(new ConversationKey(owner, conversationId), out var channel))
            return Task.FromResult<IReadOnlyList<ConversationEntry>>([]);
        lock (channel.SyncRoot)
        {
            // Entries are appended with increasing sequences under the same channel lock.
            // Select only the tail and keep returning detached caller-owned snapshots.
            return Task.FromResult<IReadOnlyList<ConversationEntry>>(channel.Entries
                .TakeLast(200)
                .Select(entry => entry.ToEntry())
                .ToArray());
        }
    }

    public Task<IReadOnlyList<ConversationEntry>> GetAsync(
        AgentResourceOwner owner,
        Guid conversationId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        cancellationToken.ThrowIfCancellationRequested();
        limit = Math.Clamp(limit, 1, 500);
        if (!_channels.TryGetValue(new ConversationKey(owner, conversationId), out var channel))
            return Task.FromResult<IReadOnlyList<ConversationEntry>>([]);
        lock (channel.SyncRoot)
        {
            return Task.FromResult<IReadOnlyList<ConversationEntry>>(channel.Entries
                .Where(entry => entry.Sequence > Math.Max(0, afterSequence))
                .OrderBy(entry => entry.Sequence)
                .Take(limit)
                .Select(entry => entry.ToEntry())
                .ToArray());
        }
    }

    private static void EnsureSameLogicalEntry(StoredConversationEntry existing, ConversationEntry requested)
    {
        if (existing.ConversationId != requested.ConversationId ||
            existing.RunId != requested.RunId ||
            existing.Type != requested.Type ||
            !string.Equals(existing.Role, requested.Role, StringComparison.Ordinal) ||
            !string.Equals(existing.RecipientRole, requested.RecipientRole, StringComparison.Ordinal) ||
            !string.Equals(existing.Content, requested.Content, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Conversation entry {requested.Id} was replayed with conflicting content.");
    }

    private readonly record struct ConversationKey(AgentResourceOwner Owner, Guid ConversationId);

    // Only immutable values belong to the store; callers own every mutable entry they receive.
    private sealed record StoredConversationEntry(
        Guid Id,
        Guid ConversationId,
        Guid RunId,
        long Sequence,
        ConversationEntryType Type,
        string Role,
        string? RecipientRole,
        string Content,
        DateTimeOffset Timestamp)
    {
        public static StoredConversationEntry From(ConversationEntry entry) => new(
            entry.Id, entry.ConversationId, entry.RunId, entry.Sequence, entry.Type,
            entry.Role, entry.RecipientRole, entry.Content, entry.Timestamp);

        public ConversationEntry ToEntry() => new()
        {
            Id = Id,
            ConversationId = ConversationId,
            RunId = RunId,
            Sequence = Sequence,
            Type = Type,
            Role = Role,
            RecipientRole = RecipientRole,
            Content = Content,
            Timestamp = Timestamp
        };
    }

    private sealed class ConversationChannel
    {
        public object SyncRoot { get; } = new();
        public long LastSequence { get; set; }
        public List<StoredConversationEntry> Entries { get; } = [];
        public Dictionary<Guid, StoredConversationEntry> EntriesById { get; } = [];
    }

    private sealed class ConversationIdempotencyState(string requestHash)
    {
        public object SyncRoot { get; } = new();
        public string RequestHash { get; } = requestHash;
        public StoredConversationEntry? Entry { get; set; }
    }

    private readonly record struct ConversationIdempotencyKey(AgentResourceOwner Owner, string KeyHash);
}

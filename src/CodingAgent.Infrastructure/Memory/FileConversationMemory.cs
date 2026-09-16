using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Logging;

namespace CodingAgent.Infrastructure.Memory;

/// <summary>按稳定 tenant/principal owner 与 ConversationId 原子持久化团队消息。</summary>
public sealed class FileConversationMemory(string storagePath, ILogger<FileConversationMemory> logger) : IConversationMemory
{
    private readonly object _lockSync = new();
    private readonly Dictionary<ConversationKey, LockEntry> _locks = new();
    private readonly Dictionary<ConversationIdempotencyKey, LockEntry> _idempotencyLocks = new();
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    // Keep the writer/ledger representation unchanged. Read conversation authority through a
    // constructor contract instead of ConversationEntry's generated ID/timestamp defaults.
    private readonly JsonSerializerOptions _entryReadOptions = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter() }
    };
    // Ledger fields authorize replay and write-ahead recovery. Reject ambiguous authority
    // before it can replace the requested entry identity or touch conversation history.
    private readonly JsonSerializerOptions _idempotencyReadOptions = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };
    private string StoragePath { get; } = Path.GetFullPath(storagePath);

    public async Task<ConversationWriteResult> AddIdempotentAsync(
        AgentResourceOwner owner,
        ConversationEntry entry,
        ConversationMessageIdempotency? idempotency,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(entry);
        entry = SnapshotAndValidateEntry(entry);
        if (idempotency is null)
            return new ConversationWriteResult(
                await AddAsync(owner, entry, cancellationToken),
                Replayed: false);

        var key = new ConversationIdempotencyKey(owner, idempotency.KeyHash);
        var gate = await AcquireLockAsync(_idempotencyLocks, key, cancellationToken);
        try
        {
            var path = GetIdempotencyPath(owner, idempotency.KeyHash);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var record = await LoadIdempotencyAsync(path, cancellationToken);
            if (record is not null)
            {
                if (!record.KeyHash.Equals(idempotency.KeyHash, StringComparison.Ordinal) ||
                    !record.RequestHash.Equals(idempotency.RequestHash, StringComparison.Ordinal))
                {
                    throw new ConversationIdempotencyConflictException();
                }
                if (record.ConversationId != entry.ConversationId)
                    throw new InvalidOperationException("Conversation idempotency ledger is inconsistent with its request hash.");

                entry.Id = record.EntryId;
                var replayed = await AddAsync(owner, entry, cancellationToken);
                return new ConversationWriteResult(replayed, Replayed: true);
            }

            record = new ConversationFileIdempotencyRecord(
                SchemaVersion: 1,
                KeyHash: idempotency.KeyHash,
                RequestHash: idempotency.RequestHash,
                ConversationId: entry.ConversationId,
                EntryId: entry.Id);
            await SaveIdempotencyAsync(path, record, cancellationToken);
            var stored = await AddAsync(owner, entry, cancellationToken);
            return new ConversationWriteResult(stored, Replayed: false);
        }
        finally
        {
            gate.Dispose();
        }
    }
    public async Task<ConversationEntry> AddAsync(
        AgentResourceOwner owner,
        ConversationEntry entry,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(entry);
        entry = SnapshotAndValidateEntry(entry);

        var key = new ConversationKey(owner, entry.ConversationId);
        var gate = await AcquireLockAsync(_locks, key, cancellationToken);
        try
        {
            var path = GetPath(owner, entry.ConversationId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var entries = await LoadCoreAsync(path, entry.ConversationId, cancellationToken);
            var existing = entries.SingleOrDefault(value => value.Id == entry.Id);
            if (existing is not null)
            {
                EnsureSameLogicalEntry(existing, entry);
                return existing;
            }

            var maximumSequence = entries.Count == 0 ? 0 : entries.Max(value => value.Sequence);
            if (maximumSequence == long.MaxValue)
                throw new InvalidOperationException("Conversation sequence space is exhausted.");
            entry.Sequence = maximumSequence + 1;
            entry.Timestamp = DateTimeOffset.UtcNow;
            entries.Add(entry);
            await SaveCoreAsync(path, entries, cancellationToken);
            return entry;
        }
        finally
        {
            gate.Dispose();
        }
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
        CancellationToken cancellationToken) =>
        GetCoreAsync(owner, conversationId, 0, 200, recent: true, cancellationToken);

    public Task<IReadOnlyList<ConversationEntry>> GetAsync(
        AgentResourceOwner owner,
        Guid conversationId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken) =>
        GetCoreAsync(owner, conversationId, afterSequence, limit, recent: false, cancellationToken);

    private async Task<IReadOnlyList<ConversationEntry>> GetCoreAsync(
        AgentResourceOwner owner,
        Guid conversationId,
        long afterSequence,
        int limit,
        bool recent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (conversationId == Guid.Empty) return [];
        limit = Math.Clamp(limit, 1, 500);
        var key = new ConversationKey(owner, conversationId);
        var gate = await AcquireLockAsync(_locks, key, cancellationToken);
        try
        {
            var path = GetPath(owner, conversationId);
            var entries = await LoadCoreAsync(path, conversationId, cancellationToken);
            // Validate all persisted evidence before selecting either bounded read view.
            if (recent)
                return entries.OrderByDescending(entry => entry.Sequence)
                    .Take(limit)
                    .OrderBy(entry => entry.Sequence)
                    .ToArray();
            return entries.Where(entry => entry.Sequence > Math.Max(0, afterSequence))
                .OrderBy(entry => entry.Sequence)
                .Take(limit)
                .ToArray();
        }
        finally
        {
            gate.Dispose();
        }
    }

    private async Task<LockLease<TKey>> AcquireLockAsync<TKey>(
        Dictionary<TKey, LockEntry> registry,
        TKey key,
        CancellationToken cancellationToken) where TKey : notnull
    {
        LockEntry entry;
        lock (_lockSync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!registry.TryGetValue(key, out entry!))
            {
                entry = new LockEntry();
                registry.Add(key, entry);
            }
            // Count queued callers before waiting: a holder must not retire their gate.
            entry.References = checked(entry.References + 1);
        }

        try
        {
            await entry.Gate.WaitAsync(cancellationToken);
        }
        catch
        {
            ReleaseLockReference(registry, key, entry, acquired: false);
            throw;
        }
        return new LockLease<TKey>(this, registry, key, entry);
    }

    private void ReleaseLockReference<TKey>(
        Dictionary<TKey, LockEntry> registry,
        TKey key,
        LockEntry entry,
        bool acquired) where TKey : notnull
    {
        lock (_lockSync)
        {
            if (acquired)
                entry.Gate.Release();
            if (--entry.References == 0)
            {
                // No holder, waiter or in-flight acquisition can use this semaphore now.
                // New admissions share this lock, so an identity cannot have two live gates.
                registry.Remove(key);
                entry.Gate.Dispose();
            }
        }
    }

    private sealed class LockEntry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int References { get; set; }
    }

    private sealed class LockLease<TKey>(
        FileConversationMemory owner,
        Dictionary<TKey, LockEntry> registry,
        TKey key,
        LockEntry entry) : IDisposable where TKey : notnull
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                owner.ReleaseLockReference(registry, key, entry, acquired: true);
        }
    }

    private static ConversationEntry SnapshotAndValidateEntry(ConversationEntry entry)
    {
        // Capture caller-owned values before validation, lock waits or asynchronous file I/O.
        // Normalization, assigned metadata and replay identity belong only to this owned copy.
        entry = new ConversationEntry
        {
            Id = entry.Id,
            ConversationId = entry.ConversationId,
            RunId = entry.RunId,
            Sequence = entry.Sequence,
            Type = entry.Type,
            Role = entry.Role,
            RecipientRole = entry.RecipientRole,
            Content = entry.Content,
            Timestamp = entry.Timestamp
        };
        if (entry.ConversationId == Guid.Empty) entry.ConversationId = entry.RunId;
        if (entry.ConversationId == Guid.Empty) throw new ArgumentException("ConversationId 不能为空。", nameof(entry));
        if (entry.Id == Guid.Empty) throw new ArgumentException("Id 不能为空。", nameof(entry));
        if (string.IsNullOrWhiteSpace(entry.Role)) throw new ArgumentException("Role 不能为空。", nameof(entry));
        if (string.IsNullOrWhiteSpace(entry.Content)) throw new ArgumentException("Content 不能为空。", nameof(entry));
        if (!Enum.IsDefined(entry.Type)) throw new ArgumentException("Type 不受支持。", nameof(entry));
        return entry;
    }
    private static void EnsureSameLogicalEntry(ConversationEntry existing, ConversationEntry requested)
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

    private async Task<List<ConversationEntry>> LoadCoreAsync(
        string path,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return [];
        try
        {
            await using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var records = await JsonSerializer.DeserializeAsync<List<StoredConversationEntry>>(
                stream, _entryReadOptions, cancellationToken)
                ?? throw new JsonException("Conversation history deserialized to null.");
            var entries = new List<ConversationEntry>(records.Count);
            var ids = new HashSet<Guid>();
            var sequences = new HashSet<long>();
            // Validate the complete history before pagination, replay lookup or any rewrite.
            foreach (var record in records)
            {
                if (record is null || record.Id == Guid.Empty ||
                    record.ConversationId != conversationId || record.Sequence <= 0 ||
                    !Enum.IsDefined(record.Type) || string.IsNullOrWhiteSpace(record.Role) ||
                    string.IsNullOrWhiteSpace(record.Content) || record.Timestamp == default ||
                    !ids.Add(record.Id) || !sequences.Add(record.Sequence))
                    throw new JsonException("Conversation history contains invalid or conflicting evidence.");
                entries.Add(new ConversationEntry
                {
                    Id = record.Id,
                    ConversationId = record.ConversationId,
                    RunId = record.RunId,
                    Sequence = record.Sequence,
                    Type = record.Type,
                    Role = record.Role,
                    RecipientRole = record.RecipientRole,
                    Content = record.Content,
                    Timestamp = record.Timestamp
                });
            }
            return entries;
        }
        catch (JsonException ex)
        {
            // Parser paths/messages can contain private payload keys. Keep only bounded diagnostics.
            var diagnostic = new JsonException("Conversation history JSON is invalid.",
                path: null, ex.LineNumber, ex.BytePositionInLine);
            logger.LogError(diagnostic, "共享会话文件损坏：{ConversationId}", conversationId);
            throw new InvalidOperationException($"共享会话文件无法解析：{conversationId}", diagnostic);
        }
    }

    private async Task<ConversationFileIdempotencyRecord?> LoadIdempotencyAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var record = await JsonSerializer.DeserializeAsync<ConversationFileIdempotencyRecord>(
                stream,
                _idempotencyReadOptions,
                cancellationToken)
                ?? throw new JsonException("Conversation idempotency record deserialized to null.");
            if (record.SchemaVersion != 1 ||
                !AgentResourceOwner.IsCanonicalLowerSha256(record.KeyHash) ||
                !AgentResourceOwner.IsCanonicalLowerSha256(record.RequestHash) ||
                record.ConversationId == Guid.Empty ||
                record.EntryId == Guid.Empty)
            {
                throw new JsonException("Conversation idempotency record is structurally invalid.");
            }
            return record;
        }
        catch (JsonException exception)
        {
            // Do not retain the original exception or owner/key-bearing storage path.
            var diagnostic = new JsonException("Conversation idempotency JSON is invalid.",
                path: null, exception.LineNumber, exception.BytePositionInLine);
            logger.LogError(diagnostic, "共享会话幂等账本损坏。");
            throw new InvalidOperationException("共享会话幂等账本无法解析。", diagnostic);
        }
    }

    private async Task SaveIdempotencyAsync(
        string path,
        ConversationFileIdempotencyRecord record,
        CancellationToken cancellationToken)
    {
        var temporaryPath = path + ".tmp";
        try
        {
            await using (var stream = File.Open(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, record, _jsonOptions, cancellationToken);
            File.Move(temporaryPath, path, true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }
    private async Task SaveCoreAsync(
        string path,
        List<ConversationEntry> entries,
        CancellationToken cancellationToken)
    {
        var temporaryPath = path + ".tmp";
        try
        {
            await using (var stream = File.Open(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, entries, _jsonOptions, cancellationToken);
            File.Move(temporaryPath, path, true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private string GetPath(AgentResourceOwner owner, Guid conversationId) =>
        owner == AgentResourceOwner.LocalDevelopment
            ? Path.Combine(StoragePath, $"{conversationId:N}.json")
            : Path.Combine(
                StoragePath,
                "owners",
                owner.TenantIdSha256,
                owner.PrincipalIdSha256,
                $"{conversationId:N}.json");

    private string GetIdempotencyPath(AgentResourceOwner owner, string keyHash) =>
        owner == AgentResourceOwner.LocalDevelopment
            ? Path.Combine(StoragePath, ".idempotency", $"{keyHash}.json")
            : Path.Combine(
                StoragePath,
                "owners",
                owner.TenantIdSha256,
                owner.PrincipalIdSha256,
                ".idempotency",
                $"{keyHash}.json");

    private sealed record StoredConversationEntry(
        Guid Id,
        Guid ConversationId,
        Guid RunId,
        long Sequence,
        ConversationEntryType Type,
        string Role,
        string Content,
        DateTimeOffset Timestamp,
        string? RecipientRole = null);

    private sealed record ConversationFileIdempotencyRecord(
        int SchemaVersion,
        string KeyHash,
        string RequestHash,
        Guid ConversationId,
        Guid EntryId);

    private readonly record struct ConversationKey(AgentResourceOwner Owner, Guid ConversationId);
    private readonly record struct ConversationIdempotencyKey(AgentResourceOwner Owner, string KeyHash);
}

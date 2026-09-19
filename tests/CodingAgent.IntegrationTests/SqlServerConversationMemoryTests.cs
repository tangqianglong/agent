using System.Data;
using System.Net;
using System.Text;
using System.Net.Http.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Contracts;
using CodingAgent.Api.Conversations;
using CodingAgent.Api.Idempotency;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerConversationMemoryTests(SqlServerAgentJobStoreDatabase database)
{
    [Fact]
    public void SchemaScript_DefinesConversationContractAndLeastPrivilege()
    {
        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());

        Assert.Contains("CREATE TABLE agent.AgentConversationEntries", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "TenantIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "PrincipalIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ConversationId uniqueidentifier NOT NULL", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("EntryId uniqueidentifier NOT NULL", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Sequence bigint NOT NULL", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "IdempotencyKeySha256 char(64) COLLATE Latin1_General_100_BIN2 NULL",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "IdempotencyRequestSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Payload nvarchar(max) NOT NULL", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CreatedAt datetimeoffset(7) NOT NULL", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CK_AgentConversationEntries_ResourceOwner", script, StringComparison.Ordinal);
        Assert.Contains("PK_AgentConversationEntries", script, StringComparison.Ordinal);
        Assert.Contains(
            "(TenantIdSha256 ASC, PrincipalIdSha256 ASC, ConversationId ASC, Sequence ASC)",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CK_AgentConversationEntries_IdempotencyPair", script, StringComparison.Ordinal);
        Assert.Contains("CK_AgentConversationEntries_IdempotencyHashFormats", script, StringComparison.Ordinal);
        Assert.Contains("UQ_AgentConversationEntries_EntryId", script, StringComparison.Ordinal);
        Assert.Contains(
            "UNIQUE NONCLUSTERED INDEX UQ_AgentConversationEntries_EntryId",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "(TenantIdSha256 ASC, PrincipalIdSha256 ASC, ConversationId ASC, EntryId ASC)",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "UNIQUE NONCLUSTERED INDEX UQ_AgentConversationEntries_IdempotencyKey",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "(TenantIdSha256 ASC, PrincipalIdSha256 ASC, IdempotencyKeySha256 ASC)",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WHERE IdempotencyKeySha256 IS NOT NULL", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AgentLegacyOwnerTenantIdSha256", script, StringComparison.Ordinal);
        Assert.Contains("AgentLegacyOwnerPrincipalIdSha256", script, StringComparison.Ordinal);
        Assert.Contains(
            "GRANT SELECT, INSERT ON OBJECT::agent.AgentConversationEntries TO coding_agent_runtime",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT UPDATE ON OBJECT::agent.AgentConversationEntries",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT DELETE ON OBJECT::agent.AgentConversationEntries",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT ALTER ON OBJECT::agent.AgentConversationEntries",
            script,
            StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task AddAsync_AllocatesOneThroughThirtyTwoAcrossTwoStoreInstances()
    {
        database.RequireAvailable();
        var connectionString = database.ConnectionString!;
        var firstStore = CreateStore(connectionString);
        var secondStore = CreateStore(connectionString);
        await Task.WhenAll(
            firstStore.InitializeAsync(CancellationToken.None),
            secondStore.InitializeAsync(CancellationToken.None));
        var conversationId = Guid.NewGuid();

        var writes = Enumerable.Range(0, 32)
            .Select(index => (index & 1) == 0
                ? firstStore.AddAsync(CreateEntry(conversationId, index), CancellationToken.None)
                : secondStore.AddAsync(CreateEntry(conversationId, index), CancellationToken.None))
            .ToArray();
        var written = await Task.WhenAll(writes);

        Assert.Equal(Enumerable.Range(1, 32).Select(value => (long)value), written.Select(entry => entry.Sequence).Order());
        Assert.All(written, entry => Assert.NotEqual(default, entry.Timestamp));

        var persisted = await firstStore.GetAsync(conversationId, 0, 100, CancellationToken.None);
        Assert.Equal(Enumerable.Range(1, 32).Select(value => (long)value), persisted.Select(entry => entry.Sequence));
        Assert.Equal(32, persisted.Select(entry => entry.Id).Distinct().Count());
        Assert.Equal(32, persisted.Select(entry => entry.Content).Distinct().Count());
    }

    [SqlServerConfiguredFact]
    public async Task AddAsync_SameConversationAcrossOwners_IsolatedAndSequencesStartAtOne()
    {
        database.RequireAvailable();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var conversationId = Guid.NewGuid();
        var sharedEntryId = Guid.NewGuid();
        var tenantA = new string('a', 64);
        var principalA = new AgentResourceOwner(tenantA, new string('b', 64));
        var principalB = new AgentResourceOwner(tenantA, new string('c', 64));
        var tenantB = new AgentResourceOwner(new string('d', 64), new string('b', 64));

        var entryA = CreateEntry(conversationId, 1);
        entryA.Id = sharedEntryId;
        entryA.Content = "tenant-a/principal-a";
        var entryB = CreateEntry(conversationId, 2);
        entryB.Id = sharedEntryId;
        entryB.Content = "tenant-a/principal-b";
        var entryC = CreateEntry(conversationId, 3);
        entryC.Id = sharedEntryId;
        entryC.Content = "tenant-b/principal-a";

        var written = await Task.WhenAll(
            store.AddAsync(principalA, entryA, CancellationToken.None),
            store.AddAsync(principalB, entryB, CancellationToken.None),
            store.AddAsync(tenantB, entryC, CancellationToken.None));

        Assert.All(written, entry => Assert.Equal(1, entry.Sequence));
        Assert.Equal("tenant-a/principal-a", Assert.Single(
            await store.GetAsync(principalA, conversationId, CancellationToken.None)).Content);
        Assert.Equal("tenant-a/principal-b", Assert.Single(
            await store.GetAsync(principalB, conversationId, CancellationToken.None)).Content);
        Assert.Equal("tenant-b/principal-a", Assert.Single(
            await store.GetAsync(tenantB, conversationId, CancellationToken.None)).Content);
        Assert.Empty(await store.GetAsync(
            new AgentResourceOwner(new string('e', 64), new string('f', 64)),
            conversationId,
            CancellationToken.None));
    }

    [SqlServerConfiguredFact]
    public async Task AddAsync_ReplayAcrossTwoStoreInstances_ReturnsOriginalWithoutDuplicate()
    {
        database.RequireAvailable();
        var firstStore = CreateStore(database.ConnectionString!);
        var secondStore = CreateStore(database.ConnectionString!);
        await Task.WhenAll(
            firstStore.InitializeAsync(CancellationToken.None),
            secondStore.InitializeAsync(CancellationToken.None));
        var conversationId = Guid.NewGuid();
        var entry = CreateEntry(conversationId, 7);

        var first = await firstStore.AddAsync(entry, CancellationToken.None);
        var replay = new ConversationEntry
        {
            Id = entry.Id,
            ConversationId = entry.ConversationId,
            RunId = entry.RunId,
            Sequence = 999,
            Type = entry.Type,
            Role = entry.Role,
            RecipientRole = entry.RecipientRole,
            Content = entry.Content,
            Timestamp = DateTimeOffset.Parse("2001-02-03T04:05:06Z")
        };
        var second = await secondStore.AddAsync(replay, CancellationToken.None);

        Assert.Equal(first.Sequence, second.Sequence);
        Assert.Equal(first.Timestamp, second.Timestamp);
        Assert.Equal(first.Id, second.Id);
        var persisted = await firstStore.GetAsync(conversationId, CancellationToken.None);
        var only = Assert.Single(persisted);
        Assert.Equal(first.Sequence, only.Sequence);
        Assert.Equal(first.Timestamp, only.Timestamp);
    }

    [SqlServerConfiguredFact]
    public async Task AddAsync_SameEntryIdWithDrift_ThrowsAndPreservesOriginal()
    {
        database.RequireAvailable();
        var firstStore = CreateStore(database.ConnectionString!);
        var secondStore = CreateStore(database.ConnectionString!);
        await Task.WhenAll(
            firstStore.InitializeAsync(CancellationToken.None),
            secondStore.InitializeAsync(CancellationToken.None));
        var conversationId = Guid.NewGuid();
        var entry = CreateEntry(conversationId, 11);
        var original = await firstStore.AddAsync(entry, CancellationToken.None);
        var drifted = new ConversationEntry
        {
            Id = entry.Id,
            ConversationId = entry.ConversationId,
            RunId = entry.RunId,
            Type = entry.Type,
            Role = entry.Role,
            RecipientRole = entry.RecipientRole,
            Content = entry.Content + "-drift"
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => secondStore.AddAsync(drifted, CancellationToken.None));

        Assert.Contains("conflicting content", exception.Message, StringComparison.Ordinal);
        var persisted = Assert.Single(await firstStore.GetAsync(conversationId, CancellationToken.None));
        Assert.Equal(original.Id, persisted.Id);
        Assert.Equal(original.Content, persisted.Content);
        Assert.Equal(original.Sequence, persisted.Sequence);
    }

    [SqlServerConfiguredFact]
    public async Task AddIdempotentAsync_ConcurrentEquivalentRequestsAcrossStores_PersistOneAuthoritativeEntry()
    {
        database.RequireAvailable();
        var stores = Enumerable.Range(0, 4)
            .Select(_ => CreateStore(database.ConnectionString!))
            .ToArray();
        await Task.WhenAll(stores.Select(store => store.InitializeAsync(CancellationToken.None)));
        var owner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var idempotency = new ConversationMessageIdempotency(new string('c', 64), new string('d', 64));

        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(index =>
            stores[index % stores.Length].AddIdempotentAsync(
                owner,
                new ConversationEntry
                {
                    ConversationId = conversationId,
                    RunId = runId,
                    Type = ConversationEntryType.AgentMessage,
                    Role = "Architect",
                    RecipientRole = "BackendDeveloper",
                    Content = "same canonical request"
                },
                idempotency,
                CancellationToken.None)));

        Assert.Single(results, result => !result.Replayed);
        Assert.Equal(31, results.Count(result => result.Replayed));
        Assert.Single(results.Select(result => result.Entry.Id).Distinct());
        Assert.Single(results.Select(result => result.Entry.Sequence).Distinct());
        Assert.Single(results.Select(result => result.Entry.Timestamp).Distinct());
        var persisted = Assert.Single(await stores[0].GetAsync(owner, conversationId, CancellationToken.None));
        Assert.Equal(results[0].Entry.Id, persisted.Id);
        Assert.Equal("same canonical request", persisted.Content);
    }

    [SqlServerConfiguredFact]
    public async Task AddIdempotentAsync_ReplayAcrossNewStore_ReturnsOriginalMetadata()
    {
        database.RequireAvailable();
        var owner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var idempotency = new ConversationMessageIdempotency(new string('e', 64), new string('f', 64));
        var firstStore = CreateStore(database.ConnectionString!);
        await firstStore.InitializeAsync(CancellationToken.None);
        var first = await firstStore.AddIdempotentAsync(
            owner,
            new ConversationEntry
            {
                ConversationId = conversationId,
                RunId = runId,
                Type = ConversationEntryType.AgentMessage,
                Role = "Architect",
                Content = "durable replay"
            },
            idempotency,
            CancellationToken.None);

        var restoredStore = CreateStore(database.ConnectionString!);
        await restoredStore.InitializeAsync(CancellationToken.None);
        var replay = await restoredStore.AddIdempotentAsync(
            owner,
            new ConversationEntry
            {
                ConversationId = conversationId,
                RunId = runId,
                Type = ConversationEntryType.AgentMessage,
                Role = "Architect",
                Content = "durable replay"
            },
            idempotency,
            CancellationToken.None);

        Assert.False(first.Replayed);
        Assert.True(replay.Replayed);
        Assert.Equal(first.Entry.Id, replay.Entry.Id);
        Assert.Equal(first.Entry.Sequence, replay.Entry.Sequence);
        Assert.Equal(first.Entry.Timestamp, replay.Entry.Timestamp);
        Assert.Single(await restoredStore.GetAsync(owner, conversationId, CancellationToken.None));
    }

    [SqlServerConfiguredFact]
    public async Task AddIdempotentAsync_SameKeyDifferentRequest_ConflictsAndPreservesOriginal()
    {
        database.RequireAvailable();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var owner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        var conversationId = Guid.NewGuid();
        var keyHash = new string('0', 64);
        var first = await store.AddIdempotentAsync(
            owner,
            CreateEntry(conversationId, 21),
            new ConversationMessageIdempotency(keyHash, new string('1', 64)),
            CancellationToken.None);

        await Assert.ThrowsAsync<ConversationIdempotencyConflictException>(() =>
            store.AddIdempotentAsync(
                owner,
                CreateEntry(Guid.NewGuid(), 22),
                new ConversationMessageIdempotency(keyHash, new string('2', 64)),
                CancellationToken.None));

        var persisted = Assert.Single(await store.GetAsync(owner, conversationId, CancellationToken.None));
        Assert.Equal(first.Entry.Id, persisted.Id);
        Assert.Equal(first.Entry.Content, persisted.Content);
    }

    [SqlServerConfiguredFact]
    public async Task AddIdempotentAsync_SameDigestAcrossPrincipals_IsIsolated()
    {
        database.RequireAvailable();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var ownerA = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        var ownerB = new AgentResourceOwner(new string('a', 64), new string('e', 64));
        var conversationId = Guid.NewGuid();
        var keyHash = new string('3', 64);

        var first = await store.AddIdempotentAsync(
            ownerA,
            CreateEntry(conversationId, 23),
            new ConversationMessageIdempotency(keyHash, new string('4', 64)),
            CancellationToken.None);
        var second = await store.AddIdempotentAsync(
            ownerB,
            CreateEntry(conversationId, 24),
            new ConversationMessageIdempotency(keyHash, new string('5', 64)),
            CancellationToken.None);

        Assert.False(first.Replayed);
        Assert.False(second.Replayed);
        Assert.Equal(1, first.Entry.Sequence);
        Assert.Equal(1, second.Entry.Sequence);
        Assert.Equal(first.Entry.Id, Assert.Single(
            await store.GetAsync(ownerA, conversationId, CancellationToken.None)).Id);
        Assert.Equal(second.Entry.Id, Assert.Single(
            await store.GetAsync(ownerB, conversationId, CancellationToken.None)).Id);
    }

    [SqlServerConfiguredFact]
    public async Task AddIdempotentAsync_PersistsOnlyPrincipalScopedDigestsOutsidePayload()
    {
        database.RequireAvailable();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var owner = new AgentResourceOwner(new string('a', 64), new string('b', 64));
        const string rawKey = "conversation-secret-idempotency-key";
        var keyHash = PrincipalScopedIdempotency.CreateKeyHash(
            rawKey,
            owner,
            "agent-api-conversation-message-idempotency-key/v1");
        var requestHash = PrincipalScopedIdempotency.Sha256Hex(Encoding.UTF8.GetBytes("canonical request"));
        var conversationId = Guid.NewGuid();

        await store.AddIdempotentAsync(
            owner,
            CreateEntry(conversationId, 25),
            new ConversationMessageIdempotency(keyHash, requestHash),
            CancellationToken.None);

        await using var connection = new SqlConnection(database.ConnectionString!);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT IdempotencyKeySha256, IdempotencyRequestSha256, Payload
            FROM agent.AgentConversationEntries
            WHERE TenantIdSha256 = @TenantIdSha256
              AND PrincipalIdSha256 = @PrincipalIdSha256
              AND ConversationId = @ConversationId;
            """;
        command.Parameters.Add(new SqlParameter("@TenantIdSha256", SqlDbType.Char, 64)
        {
            Value = owner.TenantIdSha256
        });
        command.Parameters.Add(new SqlParameter("@PrincipalIdSha256", SqlDbType.Char, 64)
        {
            Value = owner.PrincipalIdSha256
        });
        command.Parameters.Add(new SqlParameter("@ConversationId", SqlDbType.UniqueIdentifier)
        {
            Value = conversationId
        });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(keyHash, reader.GetString(0));
        Assert.Equal(requestHash, reader.GetString(1));
        Assert.DoesNotContain(rawKey, reader.GetString(2), StringComparison.Ordinal);
        Assert.False(await reader.ReadAsync());
    }

    [SqlServerConfiguredFact]
    public async Task GetAsync_RoundTripsEnumAndTimestampAndPagesIncrementallyInSql()
    {
        database.RequireAvailable();
        var store = CreateStore(database.ConnectionString!);
        await store.InitializeAsync(CancellationToken.None);
        var conversationId = Guid.NewGuid();
        var written = new List<ConversationEntry>();

        for (var index = 0; index < 5; index++)
        {
            written.Add(await store.AddAsync(new ConversationEntry
            {
                Id = Guid.NewGuid(),
                ConversationId = conversationId,
                RunId = Guid.NewGuid(),
                Sequence = 9_999,
                Type = index == 3 ? ConversationEntryType.Review : ConversationEntryType.AgentMessage,
                Role = "Reviewer",
                RecipientRole = "Developer",
                Content = $"message-{index}",
                Timestamp = DateTimeOffset.Parse("2000-01-01T01:02:03+08:00")
            }, CancellationToken.None));
        }

        var page = await store.GetAsync(conversationId, afterSequence: 2, limit: 2, CancellationToken.None);
        Assert.Equal([3L, 4L], page.Select(entry => entry.Sequence));
        Assert.Equal(ConversationEntryType.Review, page[1].Type);
        Assert.Equal(written[3].Timestamp, page[1].Timestamp);
        Assert.Equal(written[3].Id, page[1].Id);
        Assert.Equal("Developer", page[1].RecipientRole);

        var finalPage = await store.GetAsync(conversationId, afterSequence: 4, limit: 2, CancellationToken.None);
        var finalEntry = Assert.Single(finalPage);
        Assert.Equal(5, finalEntry.Sequence);
        Assert.Equal(written[4].Timestamp, finalEntry.Timestamp);
    }

    [SqlServerConfiguredFact]
    public async Task SchemaMigration_LegacyConversationWithoutExplicitOwnerContext_FailsClosed()
    {
        database.RequireAvailable();
        var conversationId = Guid.NewGuid();
        var entry = CreateEntry(conversationId, 1);
        entry.Sequence = 1;
        entry.Timestamp = DateTimeOffset.UtcNow;
        var payload = new SqlConversationPayloadCodec(new AgentConversationOptions())
            .SerializeForStorage(entry);
        var connectionString = await CreateLegacyConversationDatabaseAsync(entry, payload);

        var exception = await Assert.ThrowsAsync<SqlException>(
            () => database.ApplySchemaAsync(connectionString));

        Assert.Equal(51292, exception.Number);
        Assert.Contains("explicit canonical AgentLegacyOwner", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task SchemaMigration_LegacyConversationWithExplicitOwner_BackfillsAndValidates()
    {
        database.RequireAvailable();
        var conversationId = Guid.NewGuid();
        var entry = CreateEntry(conversationId, 1);
        entry.Sequence = 1;
        entry.Timestamp = DateTimeOffset.UtcNow;
        var payload = new SqlConversationPayloadCodec(new AgentConversationOptions())
            .SerializeForStorage(entry);
        var connectionString = await CreateLegacyConversationDatabaseAsync(entry, payload);
        var owner = new AgentResourceOwner(new string('a', 64), new string('b', 64));

        await database.ApplySchemaAsync(connectionString, owner);
        await CreateStore(connectionString).InitializeAsync(CancellationToken.None);

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TenantIdSha256, PrincipalIdSha256
            FROM agent.AgentConversationEntries
            WHERE ConversationId = @ConversationId AND EntryId = @EntryId;
            """;
        command.Parameters.Add(new SqlParameter("@ConversationId", SqlDbType.UniqueIdentifier)
        {
            Value = conversationId
        });
        command.Parameters.Add(new SqlParameter("@EntryId", SqlDbType.UniqueIdentifier)
        {
            Value = entry.Id
        });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(owner.TenantIdSha256, reader.GetString(0));
        Assert.Equal(owner.PrincipalIdSha256, reader.GetString(1));
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsSameNamedPrimaryKeyWithWrongDefinition()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentConversationEntries
            (
                TenantIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
                PrincipalIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
                ConversationId uniqueidentifier NOT NULL,
                EntryId uniqueidentifier NOT NULL,
                Sequence bigint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                CONSTRAINT CK_AgentConversationEntries_ResourceOwner CHECK
                (
                    LEN(TenantIdSha256) = 64 AND TenantIdSha256 NOT LIKE '%[^0-9a-f]%' AND
                    LEN(PrincipalIdSha256) = 64 AND PrincipalIdSha256 NOT LIKE '%[^0-9a-f]%'
                ),
                CONSTRAINT PK_AgentConversationEntries
                    PRIMARY KEY CLUSTERED
                        (TenantIdSha256 ASC, PrincipalIdSha256 ASC, Sequence ASC, ConversationId ASC)
            );
            CREATE UNIQUE NONCLUSTERED INDEX UQ_AgentConversationEntries_EntryId
                ON agent.AgentConversationEntries
                    (TenantIdSha256 ASC, PrincipalIdSha256 ASC, ConversationId ASC, EntryId ASC);
            """);
        var store = CreateStore(connectionString);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.InitializeAsync(CancellationToken.None));

        Assert.Contains("docs/sql-server-schema.sql", exception.Message, StringComparison.Ordinal);
        Assert.Contains("TenantIdSha256, PrincipalIdSha256, ConversationId, Sequence", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsMissingEntryIdUniqueIndex()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentConversationEntries
            (
                TenantIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
                PrincipalIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
                ConversationId uniqueidentifier NOT NULL,
                EntryId uniqueidentifier NOT NULL,
                Sequence bigint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                CONSTRAINT CK_AgentConversationEntries_ResourceOwner CHECK
                (
                    LEN(TenantIdSha256) = 64 AND TenantIdSha256 NOT LIKE '%[^0-9a-f]%' AND
                    LEN(PrincipalIdSha256) = 64 AND PrincipalIdSha256 NOT LIKE '%[^0-9a-f]%'
                ),
                CONSTRAINT PK_AgentConversationEntries
                    PRIMARY KEY CLUSTERED
                        (TenantIdSha256 ASC, PrincipalIdSha256 ASC, ConversationId ASC, Sequence ASC)
            );
            """);
        var store = CreateStore(connectionString);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.InitializeAsync(CancellationToken.None));

        Assert.Contains("UQ_AgentConversationEntries_EntryId", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsMalformedEntryIdUniqueIndex()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentConversationEntries
            (
                TenantIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
                PrincipalIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
                ConversationId uniqueidentifier NOT NULL,
                EntryId uniqueidentifier NOT NULL,
                Sequence bigint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                CONSTRAINT CK_AgentConversationEntries_ResourceOwner CHECK
                (
                    LEN(TenantIdSha256) = 64 AND TenantIdSha256 NOT LIKE '%[^0-9a-f]%' AND
                    LEN(PrincipalIdSha256) = 64 AND PrincipalIdSha256 NOT LIKE '%[^0-9a-f]%'
                ),
                CONSTRAINT PK_AgentConversationEntries
                    PRIMARY KEY CLUSTERED
                        (TenantIdSha256 ASC, PrincipalIdSha256 ASC, ConversationId ASC, Sequence ASC)
            );
            CREATE NONCLUSTERED INDEX UQ_AgentConversationEntries_EntryId
                ON agent.AgentConversationEntries
                    (TenantIdSha256 ASC, PrincipalIdSha256 ASC, EntryId ASC, ConversationId ASC);
            """);
        var store = CreateStore(connectionString);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.InitializeAsync(CancellationToken.None));

        Assert.Contains("unique nonclustered index", exception.Message, StringComparison.Ordinal);
        Assert.Contains("TenantIdSha256, PrincipalIdSha256, ConversationId, EntryId", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsFilteredEntryIdUniqueIndex()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentConversationEntries
            (
                TenantIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
                PrincipalIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
                ConversationId uniqueidentifier NOT NULL,
                EntryId uniqueidentifier NOT NULL,
                Sequence bigint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                CONSTRAINT CK_AgentConversationEntries_ResourceOwner CHECK
                (
                    LEN(TenantIdSha256) = 64 AND TenantIdSha256 NOT LIKE '%[^0-9a-f]%' AND
                    LEN(PrincipalIdSha256) = 64 AND PrincipalIdSha256 NOT LIKE '%[^0-9a-f]%'
                ),
                CONSTRAINT PK_AgentConversationEntries
                    PRIMARY KEY CLUSTERED
                        (TenantIdSha256 ASC, PrincipalIdSha256 ASC, ConversationId ASC, Sequence ASC)
            );
            CREATE UNIQUE NONCLUSTERED INDEX UQ_AgentConversationEntries_EntryId
                ON agent.AgentConversationEntries
                    (TenantIdSha256 ASC, PrincipalIdSha256 ASC, ConversationId ASC, EntryId ASC)
                WHERE EntryId <> '00000000-0000-0000-0000-000000000000';
            """);
        var store = CreateStore(connectionString);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.InitializeAsync(CancellationToken.None));

        Assert.Contains("must not be a filtered index", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsMissingResourceOwnerConstraint()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            CreateCompatibleConversationSchemaSql() + """

            ALTER TABLE agent.AgentConversationEntries
                DROP CONSTRAINT CK_AgentConversationEntries_ResourceOwner;
            """);
        var store = CreateStore(connectionString);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.InitializeAsync(CancellationToken.None));

        Assert.Contains(
            "missing CHECK_CONSTRAINT:AgentConversationEntries:CK_AgentConversationEntries_ResourceOwner",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsDisabledResourceOwnerConstraint()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            CreateCompatibleConversationSchemaSql() + """

            ALTER TABLE agent.AgentConversationEntries
                NOCHECK CONSTRAINT CK_AgentConversationEntries_ResourceOwner;
            """);
        var store = CreateStore(connectionString);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.InitializeAsync(CancellationToken.None));

        Assert.Contains("CK_AgentConversationEntries_ResourceOwner must be enabled", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsEnabledButUntrustedResourceOwnerConstraint()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            CreateCompatibleConversationSchemaSql() + """

            ALTER TABLE agent.AgentConversationEntries
                NOCHECK CONSTRAINT CK_AgentConversationEntries_ResourceOwner;
            ALTER TABLE agent.AgentConversationEntries
                CHECK CONSTRAINT CK_AgentConversationEntries_ResourceOwner;
            """);
        var store = CreateStore(connectionString);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.InitializeAsync(CancellationToken.None));

        Assert.Contains("CK_AgentConversationEntries_ResourceOwner must be trusted", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsIncompatibleResourceOwnerConstraint()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            CreateCompatibleConversationSchemaSql() + """

            ALTER TABLE agent.AgentConversationEntries
                DROP CONSTRAINT CK_AgentConversationEntries_ResourceOwner;
            ALTER TABLE agent.AgentConversationEntries WITH CHECK
                ADD CONSTRAINT CK_AgentConversationEntries_ResourceOwner CHECK
                (
                    LEN(TenantIdSha256) = 64 AND
                    LEN(PrincipalIdSha256) = 64
                );
            """);
        var store = CreateStore(connectionString);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.InitializeAsync(CancellationToken.None));

        Assert.Contains("CK_AgentConversationEntries_ResourceOwner has an incompatible definition", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsNullableResourceOwnerColumn()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentConversationEntries
            (
                TenantIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
                PrincipalIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
                ConversationId uniqueidentifier NOT NULL,
                EntryId uniqueidentifier NOT NULL,
                Sequence bigint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                CONSTRAINT CK_AgentConversationEntries_ResourceOwner CHECK
                (
                    LEN(TenantIdSha256) = 64 AND TenantIdSha256 NOT LIKE '%[^0-9a-f]%' AND
                    LEN(PrincipalIdSha256) = 64 AND PrincipalIdSha256 NOT LIKE '%[^0-9a-f]%'
                ),
                CONSTRAINT PK_AgentConversationEntries
                    PRIMARY KEY CLUSTERED (ConversationId ASC, Sequence ASC)
            );
            CREATE UNIQUE NONCLUSTERED INDEX UQ_AgentConversationEntries_EntryId
                ON agent.AgentConversationEntries
                    (TenantIdSha256 ASC, PrincipalIdSha256 ASC, ConversationId ASC, EntryId ASC);
            """);
        var store = CreateStore(connectionString);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.InitializeAsync(CancellationToken.None));

        Assert.Contains("AgentConversationEntries.TenantIdSha256 expected", exception.Message, StringComparison.Ordinal);
        Assert.Contains("NOT NULL", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_RejectsResourceOwnerColumnWithWrongCollation()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            CreateCompatibleConversationSchemaSql(
                "char(64) COLLATE Latin1_General_100_CI_AS NOT NULL"));
        var store = CreateStore(connectionString);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.InitializeAsync(CancellationToken.None));

        Assert.Contains("AgentConversationEntries.TenantIdSha256 expected", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Latin1_General_100_BIN2", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData("IdempotencyKeySha256")]
    [InlineData("IdempotencyRequestSha256")]
    public async Task Initialize_RejectsMissingIdempotencyColumn(string column)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            CreateCompatibleConversationSchemaSql() + $"""

            DROP INDEX UQ_AgentConversationEntries_IdempotencyKey
                ON agent.AgentConversationEntries;
            ALTER TABLE agent.AgentConversationEntries
                DROP CONSTRAINT CK_AgentConversationEntries_IdempotencyPair;
            ALTER TABLE agent.AgentConversationEntries
                DROP CONSTRAINT CK_AgentConversationEntries_IdempotencyHashFormats;
            ALTER TABLE agent.AgentConversationEntries DROP COLUMN {column};
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains($"missing agent.AgentConversationEntries.{column}", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData("IdempotencyKeySha256")]
    [InlineData("IdempotencyRequestSha256")]
    public async Task Initialize_RejectsIdempotencyColumnWithWrongCollation(string column)
    {
        database.RequireAvailable();
        const string wrongDefinition = "char(64) COLLATE Latin1_General_100_CI_AS NULL";
        var schema = column == "IdempotencyKeySha256"
            ? CreateCompatibleConversationSchemaSql(idempotencyKeyColumnDefinition: wrongDefinition)
            : CreateCompatibleConversationSchemaSql(idempotencyRequestColumnDefinition: wrongDefinition);
        var connectionString = await database.CreateDatabaseAsync(schema);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains($"agent.AgentConversationEntries.{column} expected", exception.Message, StringComparison.Ordinal);
        Assert.Contains("COLLATE Latin1_General_100_BIN2", exception.Message, StringComparison.Ordinal);
        Assert.Contains("COLLATE Latin1_General_100_CI_AS", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData("CK_AgentConversationEntries_IdempotencyPair")]
    [InlineData("CK_AgentConversationEntries_IdempotencyHashFormats")]
    public async Task Initialize_RejectsMissingIdempotencyConstraint(string constraintName)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            CreateCompatibleConversationSchemaSql() + $"""

            ALTER TABLE agent.AgentConversationEntries DROP CONSTRAINT {constraintName};
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains(
            $"missing CHECK_CONSTRAINT:AgentConversationEntries:{constraintName}",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData("CK_AgentConversationEntries_IdempotencyPair")]
    [InlineData("CK_AgentConversationEntries_IdempotencyHashFormats")]
    public async Task Initialize_RejectsDisabledIdempotencyConstraint(string constraintName)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            CreateCompatibleConversationSchemaSql() + $"""

            ALTER TABLE agent.AgentConversationEntries NOCHECK CONSTRAINT {constraintName};
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains(
            $"CHECK_CONSTRAINT:AgentConversationEntries:{constraintName} must be enabled",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData("CK_AgentConversationEntries_IdempotencyPair")]
    [InlineData("CK_AgentConversationEntries_IdempotencyHashFormats")]
    public async Task Initialize_RejectsEnabledButUntrustedIdempotencyConstraint(string constraintName)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            CreateCompatibleConversationSchemaSql() + $"""

            ALTER TABLE agent.AgentConversationEntries NOCHECK CONSTRAINT {constraintName};
            ALTER TABLE agent.AgentConversationEntries CHECK CONSTRAINT {constraintName};
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains(
            $"CHECK_CONSTRAINT:AgentConversationEntries:{constraintName} must be trusted",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData(
        "CK_AgentConversationEntries_IdempotencyPair",
        "IdempotencyKeySha256 IS NULL OR IdempotencyRequestSha256 IS NOT NULL")]
    [InlineData(
        "CK_AgentConversationEntries_IdempotencyHashFormats",
        "IdempotencyKeySha256 IS NULL OR LEN(IdempotencyKeySha256) = 64")]
    public async Task Initialize_RejectsWrongIdempotencyConstraintDefinition(
        string constraintName,
        string wrongPredicate)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            CreateCompatibleConversationSchemaSql() + $"""

            ALTER TABLE agent.AgentConversationEntries DROP CONSTRAINT {constraintName};
            ALTER TABLE agent.AgentConversationEntries WITH CHECK
                ADD CONSTRAINT {constraintName} CHECK ({wrongPredicate});
            ALTER TABLE agent.AgentConversationEntries WITH CHECK CHECK CONSTRAINT {constraintName};
            """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains(
            $"CHECK_CONSTRAINT:AgentConversationEntries:{constraintName} has an incompatible definition",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData(
        "DROP INDEX UQ_AgentConversationEntries_IdempotencyKey ON agent.AgentConversationEntries;",
        "missing INDEX:AgentConversationEntries:UQ_AgentConversationEntries_IdempotencyKey")]
    [InlineData(
        "ALTER INDEX UQ_AgentConversationEntries_IdempotencyKey ON agent.AgentConversationEntries DISABLE;",
        "must be enabled and non-hypothetical")]
    [InlineData(
        "DROP INDEX UQ_AgentConversationEntries_IdempotencyKey ON agent.AgentConversationEntries; " +
        "CREATE UNIQUE NONCLUSTERED INDEX UQ_AgentConversationEntries_IdempotencyKey " +
        "ON agent.AgentConversationEntries (TenantIdSha256 ASC, PrincipalIdSha256 ASC, IdempotencyKeySha256 ASC) " +
        "WHERE IdempotencyKeySha256 IS NULL;",
        "must use the exact filter IdempotencyKeySha256 IS NOT NULL")]
    [InlineData(
        "DROP INDEX UQ_AgentConversationEntries_IdempotencyKey ON agent.AgentConversationEntries; " +
        "CREATE UNIQUE NONCLUSTERED INDEX UQ_AgentConversationEntries_IdempotencyKey " +
        "ON agent.AgentConversationEntries (PrincipalIdSha256 ASC, TenantIdSha256 ASC, IdempotencyKeySha256 ASC) " +
        "WHERE IdempotencyKeySha256 IS NOT NULL;",
        "must use ascending key columns")]
    [InlineData(
        "DROP INDEX UQ_AgentConversationEntries_IdempotencyKey ON agent.AgentConversationEntries; " +
        "CREATE UNIQUE NONCLUSTERED INDEX UQ_AgentConversationEntries_IdempotencyKey " +
        "ON agent.AgentConversationEntries (TenantIdSha256 ASC, PrincipalIdSha256 ASC, IdempotencyKeySha256 ASC) " +
        "INCLUDE (Payload) WHERE IdempotencyKeySha256 IS NOT NULL;",
        "must not contain included columns")]
    [InlineData(
        "DROP INDEX UQ_AgentConversationEntries_IdempotencyKey ON agent.AgentConversationEntries; " +
        "CREATE UNIQUE NONCLUSTERED INDEX UQ_AgentConversationEntries_IdempotencyKey " +
        "ON agent.AgentConversationEntries (TenantIdSha256 ASC, PrincipalIdSha256 ASC, IdempotencyKeySha256 ASC) " +
        "WITH (IGNORE_DUP_KEY = ON);",
        "must use IGNORE_DUP_KEY = OFF")]
    public async Task Initialize_RejectsMalformedIdempotencyUniqueIndex(
        string mutation,
        string expectedMessage)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            CreateCompatibleConversationSchemaSql() + "\n" + mutation);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateStore(connectionString).InitializeAsync(CancellationToken.None));

        Assert.Contains(expectedMessage, exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task GetAsync_UnicodePayloadExceedingRemainingBatch_StopsDuringSequentialLobRead()
    {
        database.RequireAvailable();
        var connectionString = database.ConnectionString!;
        var sizingOptions = CreatePayloadOptions(1_024, 8_192, 16_384);
        var sizingCodec = new SqlConversationPayloadCodec(sizingOptions);
        var conversationId = Guid.NewGuid();
        var first = CreateEntry(conversationId, 1);
        first.Sequence = 1;
        first.Timestamp = DateTimeOffset.Parse("2026-08-19T01:02:03.1234567+00:00");
        var second = CreateEntry(conversationId, 2);
        second.Sequence = 2;
        second.Timestamp = DateTimeOffset.Parse("2026-08-19T01:02:04.1234567+00:00");
        second.Content = new string('界', 64);
        var firstPayload = sizingCodec.SerializeForStorage(first);
        var escapedSecondPayload = sizingCodec.SerializeForStorage(second);
        var secondPayload = escapedSecondPayload.Replace(
            "\\u754C",
            "界",
            StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(escapedSecondPayload, secondPayload);
        var firstUtf8Bytes = Encoding.UTF8.GetByteCount(firstPayload);
        var secondUtf8Bytes = Encoding.UTF8.GetByteCount(secondPayload);
        var secondUtf8LowerBound = Encoding.Unicode.GetByteCount(secondPayload) / 2;
        Assert.True(secondUtf8Bytes > secondUtf8LowerBound);
        var maxPayloadBytes = Math.Max(
            SqlConversationPayloadCodec.MinimumRequiredPayloadUtf8Bytes,
            Math.Max(firstUtf8Bytes, secondUtf8Bytes));
        var maxContentBytes = Math.Max(
            Encoding.UTF8.GetByteCount(first.Content),
            Encoding.UTF8.GetByteCount(second.Content));
        var options = CreatePayloadOptions(
            maxContentBytes,
            maxPayloadBytes,
            firstUtf8Bytes + secondUtf8LowerBound);
        var store = CreateStore(connectionString, options);
        await InsertStoredEntryAsync(connectionString, first, firstPayload, first.Timestamp);
        await InsertStoredEntryAsync(connectionString, second, secondPayload, second.Timestamp);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.GetAsync(conversationId, 0, 2, CancellationToken.None));

        Assert.Contains("read batch", exception.Message, StringComparison.Ordinal);
        Assert.Contains("while streaming", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task GetAsync_SameInstantDifferentOffsetInPayload_IsRejectedFromSqlReader()
    {
        database.RequireAvailable();
        var connectionString = database.ConnectionString!;
        var options = new AgentConversationOptions();
        var conversationId = Guid.NewGuid();
        var entry = CreateEntry(conversationId, 3);
        entry.Sequence = 1;
        entry.Timestamp = DateTimeOffset.Parse("2026-08-19T09:02:03.1234567+08:00");
        var payload = new SqlConversationPayloadCodec(options).SerializeForStorage(entry);
        await InsertStoredEntryAsync(
            connectionString,
            entry,
            payload,
            entry.Timestamp.ToUniversalTime());
        var store = CreateStore(connectionString, options);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.GetAsync(conversationId, 0, 1, CancellationToken.None));

        Assert.Contains("metadata does not match", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task GetAsync_IntegerEnumPayload_IsRejectedFromSqlReader()
    {
        database.RequireAvailable();
        var connectionString = database.ConnectionString!;
        var options = new AgentConversationOptions();
        var conversationId = Guid.NewGuid();
        var entry = CreateEntry(conversationId, 4);
        entry.Sequence = 1;
        entry.Timestamp = DateTimeOffset.Parse("2026-08-19T01:02:03.1234567+00:00");
        var payload = new SqlConversationPayloadCodec(options).SerializeForStorage(entry);
        var integerEnumPayload = payload.Replace(
            "\"type\":\"AgentMessage\"",
            "\"type\":6",
            StringComparison.Ordinal);
        Assert.NotEqual(payload, integerEnumPayload);
        await InsertStoredEntryAsync(
            connectionString,
            entry,
            integerEnumPayload,
            entry.Timestamp);
        var store = CreateStore(connectionString, options);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.GetAsync(conversationId, 0, 1, CancellationToken.None));

        Assert.Contains("payload is invalid", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ProgramStartup_RejectsIncompatibleConversationSchema()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentConversationEntries
            (
                ConversationId uniqueidentifier NOT NULL,
                Sequence bigint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                CONSTRAINT PK_AgentConversationEntries
                    PRIMARY KEY NONCLUSTERED (ConversationId ASC, Sequence ASC)
            );
            """);
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("AgentConversations:Provider", "SqlServer");
            builder.UseSetting("ConnectionStrings:CodingAgent", connectionString);
            TestDeploymentRouteMaterial.ConfigureDevelopment(builder);
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentJobs:Provider"] = "File",
                    ["AgentJobs:StoragePath"] = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
                    ["AgentConversations:Provider"] = "SqlServer",
                    ["AgentJournal:Provider"] = "Disabled",
                    ["ConnectionStrings:CodingAgent"] = connectionString,
                    ["AgentExecution:Backend"] = "Host",
                    ["AgentApi:RequireApiKey"] = "false",
                    ["OpenTelemetry:Enabled"] = "false"
                }));
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "SQL Server conversation schema is incompatible",
            FlattenExceptionMessages(exception),
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ProgramDi_ApiAndWorkerRolesUseTheSameSqlConversationProvider()
    {
        database.RequireAvailable();
        var connectionString = database.ConnectionString!;
        await using var apiFactory = CreateFactory(AgentHostRole.Api, connectionString);
        await using var workerFactory = CreateFactory(AgentHostRole.Worker, connectionString);
        using var apiClient = apiFactory.CreateClient();
        using var workerClient = workerFactory.CreateClient();

        Assert.IsType<SqlServerConversationMemory>(apiFactory.Services.GetRequiredService<IConversationMemory>());
        var workerStore = Assert.IsType<SqlServerConversationMemory>(
            workerFactory.Services.GetRequiredService<IConversationMemory>());

        var conversationId = Guid.NewGuid();
        var response = await apiClient.PostAsJsonAsync(
            $"/api/conversations/{conversationId}/messages",
            new PostConversationMessageRequest
            {
                RunId = Guid.NewGuid(),
                Role = "Api",
                RecipientRole = "Worker",
                Content = "shared through SQL Server"
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await workerClient.GetAsync("/health/live")).StatusCode);
        var messages = await workerStore.GetAsync(conversationId, CancellationToken.None);
        var message = Assert.Single(messages);
        Assert.Equal("shared through SQL Server", message.Content);
        Assert.Equal(1, message.Sequence);
    }

    private static string FlattenExceptionMessages(Exception exception)
    {
        var messages = new List<string>();
        for (Exception? current = exception; current is not null; current = current.InnerException)
            messages.Add(current.Message);
        return string.Join(" | ", messages);
    }

    private static SqlServerConversationMemory CreateStore(
        string connectionString,
        AgentConversationOptions? options = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:CodingAgent"] = connectionString
            })
            .Build();
        options ??= new AgentConversationOptions();
        return new SqlServerConversationMemory(
            configuration,
            options,
            new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes),
            NullLogger<SqlServerConversationMemory>.Instance);
    }

    private async Task<string> CreateLegacyConversationDatabaseAsync(
        ConversationEntry entry,
        string payload)
    {
        var connectionString = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentConversationEntries
            (
                ConversationId uniqueidentifier NOT NULL,
                EntryId uniqueidentifier NOT NULL,
                Sequence bigint NOT NULL,
                Payload nvarchar(max) NOT NULL,
                CreatedAt datetimeoffset(7) NOT NULL,
                CONSTRAINT PK_AgentConversationEntries
                    PRIMARY KEY CLUSTERED (ConversationId ASC, Sequence ASC)
            );
            CREATE UNIQUE NONCLUSTERED INDEX UQ_AgentConversationEntries_EntryId
                ON agent.AgentConversationEntries (ConversationId ASC, EntryId ASC);
            """);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO agent.AgentConversationEntries
                (ConversationId, EntryId, Sequence, Payload, CreatedAt)
            VALUES
                (@ConversationId, @EntryId, @Sequence, @Payload, @CreatedAt);
            """;
        command.Parameters.Add(new SqlParameter("@ConversationId", SqlDbType.UniqueIdentifier)
        {
            Value = entry.ConversationId
        });
        command.Parameters.Add(new SqlParameter("@EntryId", SqlDbType.UniqueIdentifier)
        {
            Value = entry.Id
        });
        command.Parameters.Add(new SqlParameter("@Sequence", SqlDbType.BigInt) { Value = entry.Sequence });
        command.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1) { Value = payload });
        command.Parameters.Add(new SqlParameter("@CreatedAt", SqlDbType.DateTimeOffset) { Value = entry.Timestamp });
        await command.ExecuteNonQueryAsync();
        return connectionString;
    }

    private static string CreateCompatibleConversationSchemaSql(
        string tenantColumnDefinition = "char(64) COLLATE Latin1_General_100_BIN2 NOT NULL",
        string idempotencyKeyColumnDefinition = "char(64) COLLATE Latin1_General_100_BIN2 NULL",
        string idempotencyRequestColumnDefinition = "char(64) COLLATE Latin1_General_100_BIN2 NULL") => $$"""
        CREATE SCHEMA agent AUTHORIZATION dbo;
        GO
        CREATE TABLE agent.AgentConversationEntries
        (
            TenantIdSha256 {{tenantColumnDefinition}},
            PrincipalIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
            ConversationId uniqueidentifier NOT NULL,
            EntryId uniqueidentifier NOT NULL,
            Sequence bigint NOT NULL,
            IdempotencyKeySha256 {{idempotencyKeyColumnDefinition}},
            IdempotencyRequestSha256 {{idempotencyRequestColumnDefinition}},
            Payload nvarchar(max) NOT NULL,
            CreatedAt datetimeoffset(7) NOT NULL,
            CONSTRAINT CK_AgentConversationEntries_ResourceOwner CHECK
            (
                LEN(TenantIdSha256) = 64 AND TenantIdSha256 NOT LIKE '%[^0-9a-f]%' AND
                LEN(PrincipalIdSha256) = 64 AND PrincipalIdSha256 NOT LIKE '%[^0-9a-f]%'
            ),
            CONSTRAINT CK_AgentConversationEntries_IdempotencyPair CHECK
            (
                (IdempotencyKeySha256 IS NULL AND IdempotencyRequestSha256 IS NULL)
                OR
                (IdempotencyKeySha256 IS NOT NULL AND IdempotencyRequestSha256 IS NOT NULL)
            ),
            CONSTRAINT CK_AgentConversationEntries_IdempotencyHashFormats CHECK
            (
                (IdempotencyKeySha256 IS NULL AND IdempotencyRequestSha256 IS NULL)
                OR
                (
                    LEN(IdempotencyKeySha256) = 64
                    AND IdempotencyKeySha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                    AND LEN(IdempotencyRequestSha256) = 64
                    AND IdempotencyRequestSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                )
            ),
            CONSTRAINT PK_AgentConversationEntries
                PRIMARY KEY CLUSTERED
                    (TenantIdSha256 ASC, PrincipalIdSha256 ASC, ConversationId ASC, Sequence ASC)
                WITH (IGNORE_DUP_KEY = OFF)
        );
        CREATE UNIQUE NONCLUSTERED INDEX UQ_AgentConversationEntries_EntryId
            ON agent.AgentConversationEntries
                (TenantIdSha256 ASC, PrincipalIdSha256 ASC, ConversationId ASC, EntryId ASC)
            WITH (IGNORE_DUP_KEY = OFF);
        CREATE UNIQUE NONCLUSTERED INDEX UQ_AgentConversationEntries_IdempotencyKey
            ON agent.AgentConversationEntries
                (TenantIdSha256 ASC, PrincipalIdSha256 ASC, IdempotencyKeySha256 ASC)
            WHERE IdempotencyKeySha256 IS NOT NULL
            WITH (IGNORE_DUP_KEY = OFF);
        """;

    private static AgentConversationOptions CreatePayloadOptions(
        int maxContentUtf8Bytes,
        int maxPayloadUtf8Bytes,
        int maxReadBatchPayloadUtf8Bytes) => new()
        {
            Provider = "SqlServer",
            MaxContentUtf8Bytes = maxContentUtf8Bytes,
            MaxPayloadUtf8Bytes = maxPayloadUtf8Bytes,
            MaxReadBatchPayloadUtf8Bytes = maxReadBatchPayloadUtf8Bytes,
            MaxInFlightPayloadMemoryBytes = checked(
                (long)maxReadBatchPayloadUtf8Bytes *
                AgentConversationOptions.PayloadMemoryReservationMultiplier)
        };

    private static async Task InsertStoredEntryAsync(
        string connectionString,
        ConversationEntry entry,
        string payload,
        DateTimeOffset createdAt,
        AgentResourceOwner? owner = null)
    {
        owner ??= AgentResourceOwner.LocalDevelopment;
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO agent.AgentConversationEntries
                (TenantIdSha256, PrincipalIdSha256, ConversationId, EntryId, Sequence, Payload, CreatedAt)
            VALUES
                (@TenantIdSha256, @PrincipalIdSha256, @ConversationId, @EntryId, @Sequence, @Payload, @CreatedAt);
            """;
        command.Parameters.Add(new SqlParameter("@TenantIdSha256", SqlDbType.Char, 64)
        {
            Value = owner.TenantIdSha256
        });
        command.Parameters.Add(new SqlParameter("@PrincipalIdSha256", SqlDbType.Char, 64)
        {
            Value = owner.PrincipalIdSha256
        });
        command.Parameters.Add(
            new SqlParameter("@ConversationId", SqlDbType.UniqueIdentifier) { Value = entry.ConversationId });
        command.Parameters.Add(
            new SqlParameter("@EntryId", SqlDbType.UniqueIdentifier) { Value = entry.Id });
        command.Parameters.Add(new SqlParameter("@Sequence", SqlDbType.BigInt) { Value = entry.Sequence });
        command.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1) { Value = payload });
        command.Parameters.Add(new SqlParameter("@CreatedAt", SqlDbType.DateTimeOffset) { Value = createdAt });
        await command.ExecuteNonQueryAsync();
    }

    private static ConversationEntry CreateEntry(Guid conversationId, int index) => new()
    {
        Id = Guid.NewGuid(),
        ConversationId = conversationId,
        RunId = Guid.NewGuid(),
        Type = ConversationEntryType.AgentMessage,
        Role = index % 2 == 0 ? "Api" : "Worker",
        RecipientRole = index % 2 == 0 ? "Worker" : "Api",
        Content = $"message-{index:D2}"
    };

    private static WebApplicationFactory<Program> CreateFactory(
        AgentHostRole role,
        string connectionString) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("AgentHost:Role", role.ToString());
            builder.UseSetting("AgentJobs:Provider", "SqlServer");
            builder.UseSetting("AgentJournal:Provider", "SqlServer");
            builder.UseSetting("AgentConversations:Provider", "SqlServer");
            builder.UseSetting("ConnectionStrings:CodingAgent", connectionString);
            if (role == AgentHostRole.Worker)
                TestDeploymentRouteMaterial.ConfigureMatchingDockerWorker(builder);
            else
                TestDeploymentRouteMaterial.ConfigureSigned(builder);
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentHost:Role"] = role.ToString(),
                    ["AgentJobs:Provider"] = "SqlServer",
                    ["AgentJournal:Provider"] = "SqlServer",
                    ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false",
                    ["AgentJobs:DurablePollIntervalMilliseconds"] = "1000",
                    ["AgentJobs:WorkerId"] = $"conversation-test-{role}-{Guid.NewGuid():N}",
                    ["AgentConversations:Provider"] = "SqlServer",
                    ["ConnectionStrings:CodingAgent"] = connectionString,
                    ["AgentApi:RequireApiKey"] = "false",
                    ["OpenTelemetry:Enabled"] = "false"
                }));
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });
}

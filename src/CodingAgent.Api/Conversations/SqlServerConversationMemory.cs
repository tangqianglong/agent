using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Journal;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Conversations;

/// <summary>
/// SQL Server-backed shared conversation memory. Sequence allocation is serialized by a key-range lock on the
/// clustered primary key, so independent API and Worker processes cannot allocate the same sequence.
/// </summary>
public sealed class SqlServerConversationMemory : IConversationMemory, IConversationStoreInitializer
{
    private const int MaximumPageSize = 500;
    // A read-only boundary: do not change the shared writer codec or persisted bytes.
    private static readonly JsonSerializerOptions RestoreSerializerOptions = new(SqlConversationPayloadCodec.SerializerOptions)
    {
        AllowDuplicateProperties = false,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                static typeInfo =>
                {
                    if (typeInfo.Type != typeof(ConversationEntry)) return;
                    // The writer emits every mapped field, including explicit defaults/nulls.
                    // Missing evidence must not silently become a different type, run or recipient.
                    // Apply requiredness only on restore; keep the shared writer contract unchanged.
                    foreach (var property in typeInfo.Properties)
                        property.IsRequired = true;
                }
            }
        }
    };
    private static readonly ColumnSpecification[] RequiredColumns =
    [
        new("TenantIdSha256", "char", 64, 0, false, "Latin1_General_100_BIN2"),
        new("PrincipalIdSha256", "char", 64, 0, false, "Latin1_General_100_BIN2"),
        new("ConversationId", "uniqueidentifier", 16, 0, false),
        new("EntryId", "uniqueidentifier", 16, 0, false),
        new("Sequence", "bigint", 8, 0, false),
        new("IdempotencyKeySha256", "char", 64, 0, true, "Latin1_General_100_BIN2"),
        new("IdempotencyRequestSha256", "char", 64, 0, true, "Latin1_General_100_BIN2"),
        new("Payload", "nvarchar", -1, 0, false),
        new("CreatedAt", "datetimeoffset", 10, 7, false)
    ];

    private readonly string _connectionString;
    private readonly SqlConversationPayloadLimits _limits;
    private readonly ConversationPayloadAdmissionGate _payloadAdmissionGate;
    private readonly Func<CancellationToken, Task<SqlConnection>> _openConnectionAsync;
    private readonly SqlConversationPayloadCodec _payloadCodec;

    public SqlServerConversationMemory(
        IConfiguration configuration,
        AgentConversationOptions options,
        ConversationPayloadAdmissionGate payloadAdmissionGate,
        ILogger<SqlServerConversationMemory> logger)
        : this(
            configuration.GetConnectionString("CodingAgent")
                ?? throw new InvalidOperationException(
                    "AgentConversations:Provider=SqlServer 时必须配置 ConnectionStrings:CodingAgent。"),
            options,
            payloadAdmissionGate,
            logger)
    {
    }

    internal SqlServerConversationMemory(
        string connectionString,
        AgentConversationOptions options,
        ConversationPayloadAdmissionGate payloadAdmissionGate,
        ILogger<SqlServerConversationMemory> logger,
        Func<CancellationToken, Task<SqlConnection>>? openConnectionAsync = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("SQL conversation connection string cannot be empty.", nameof(connectionString));
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(payloadAdmissionGate);
        ArgumentNullException.ThrowIfNull(logger);
        var limits = SqlConversationPayloadLimits.Capture(options);
        if (payloadAdmissionGate.CapacityBytes != limits.MaxInFlightPayloadMemoryBytes ||
            payloadAdmissionGate.MaxQueuedOperations != limits.MaxQueuedPayloadOperations ||
            payloadAdmissionGate.MaxQueueWaitMilliseconds != limits.MaxPayloadQueueWaitMilliseconds)
            throw new InvalidOperationException(
                "SQL conversation payload admission capacity does not match the validated options.");

        _connectionString = connectionString;
        _limits = limits;
        _payloadAdmissionGate = payloadAdmissionGate;
        _payloadCodec = new SqlConversationPayloadCodec(limits);
        _openConnectionAsync = openConnectionAsync ?? OpenConfiguredConnectionAsync;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await ValidateSchemaAsync(connection, cancellationToken);
    }

    public async Task<ConversationWriteResult> AddIdempotentAsync(
        AgentResourceOwner owner,
        ConversationEntry entry,
        ConversationMessageIdempotency? idempotency,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(entry);
        var normalizedEntry = CloneAndValidate(entry);
        using var payloadLease = await _payloadAdmissionGate.AcquireAsync(
            _limits.WritePayloadMemoryReservationBytes,
            cancellationToken);
        _payloadCodec.PreflightInsert(normalizedEntry);
        return await SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.ConversationMemory,
            retryCancellationToken => AddOnceAsync(owner, normalizedEntry, idempotency, retryCancellationToken),
            cancellationToken);
    }

    public async Task<ConversationEntry> AddAsync(
        AgentResourceOwner owner,
        ConversationEntry entry,
        CancellationToken cancellationToken) =>
        (await AddIdempotentAsync(owner, entry, idempotency: null, cancellationToken)).Entry;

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

        afterSequence = Math.Max(0, afterSequence);
        limit = Math.Clamp(limit, 1, MaximumPageSize);

        using var payloadLease = await _payloadAdmissionGate.AcquireAsync(
            _limits.ReadPayloadMemoryReservationBytes,
            cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        // Only the internal read mode selects direction; all caller values remain parameters.
        command.CommandText = $"""
            SELECT TOP (@Limit) EntryId, Sequence, CreatedAt, DATALENGTH(Payload), Payload
            FROM agent.AgentConversationEntries WITH (INDEX(PK_AgentConversationEntries))
            WHERE TenantIdSha256 = @TenantIdSha256
              AND PrincipalIdSha256 = @PrincipalIdSha256
              AND ConversationId = @ConversationId
              AND Sequence > @AfterSequence
            ORDER BY Sequence {(recent ? "DESC" : "ASC")};
            """;
        AddOwner(command, owner);
        AddConversationId(command, conversationId);
        command.Parameters.Add(new SqlParameter("@AfterSequence", SqlDbType.BigInt) { Value = afterSequence });
        command.Parameters.Add(new SqlParameter("@Limit", SqlDbType.Int) { Value = limit });

        var entries = new List<ConversationEntry>(limit);
        var readBudget = new ConversationPayloadReadBudget(_limits);
        await using var reader = await command.ExecuteReaderAsync(
            CommandBehavior.SequentialAccess | CommandBehavior.SingleResult,
            cancellationToken);
        var payloadRecord = new SqlConversationPayloadRecord(reader);
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(await ReadStoredEntryAsync(
                payloadRecord,
                conversationId,
                reader.GetGuid(0),
                sequenceOrdinal: 1,
                createdAtOrdinal: 2,
                payloadLengthOrdinal: 3,
                payloadOrdinal: 4,
                readBudget: readBudget,
                cancellationToken: cancellationToken));
        }

        // TOP must select the newest rows first; restore chronological order only after
        // every selected payload has passed the unchanged integrity and byte-budget checks.
        if (recent) entries.Reverse();
        return entries;
    }

    private async Task<ConversationWriteResult> AddOnceAsync(
        AgentResourceOwner owner,
        ConversationEntry source,
        ConversationMessageIdempotency? idempotency,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        try
        {
            ConversationEntry? idempotentReplay = null;
            if (idempotency is not null)
            {
                await using (var idempotencyCommand = connection.CreateCommand())
                {
                    idempotencyCommand.Transaction = transaction;
                    idempotencyCommand.CommandText = """
                        SELECT IdempotencyRequestSha256, ConversationId, EntryId, Sequence,
                               CreatedAt, DATALENGTH(Payload), Payload
                        FROM agent.AgentConversationEntries WITH
                            (UPDLOCK, HOLDLOCK, INDEX(UQ_AgentConversationEntries_IdempotencyKey))
                        WHERE TenantIdSha256 = @TenantIdSha256
                          AND PrincipalIdSha256 = @PrincipalIdSha256
                          AND IdempotencyKeySha256 = @IdempotencyKeySha256;
                        """;
                    AddOwner(idempotencyCommand, owner);
                    AddIdempotency(idempotencyCommand, idempotency);
                    await using var reader = await idempotencyCommand.ExecuteReaderAsync(
                        CommandBehavior.SequentialAccess | CommandBehavior.SingleResult,
                        cancellationToken);
                    if (await reader.ReadAsync(cancellationToken))
                    {
                        var storedRequestHash = reader.GetString(0);
                        if (!storedRequestHash.Equals(idempotency.RequestHash, StringComparison.Ordinal))
                            throw new ConversationIdempotencyConflictException();

                        idempotentReplay = await ReadStoredEntryAsync(
                            new SqlConversationPayloadRecord(reader),
                            reader.GetGuid(1),
                            reader.GetGuid(2),
                            sequenceOrdinal: 3,
                            createdAtOrdinal: 4,
                            payloadLengthOrdinal: 5,
                            payloadOrdinal: 6,
                            readBudget: new ConversationPayloadReadBudget(_limits, singlePayload: true),
                            cancellationToken: cancellationToken);
                    }
                }

                if (idempotentReplay is not null)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new ConversationWriteResult(idempotentReplay, Replayed: true);
                }
            }

            ConversationEntry? existingByEntryId = null;
            bool existingHasIdempotency = false;
            await using (var replayCommand = connection.CreateCommand())
            {
                replayCommand.Transaction = transaction;
                replayCommand.CommandText = """
                    SELECT IdempotencyKeySha256, IdempotencyRequestSha256,
                           Sequence, CreatedAt, DATALENGTH(Payload), Payload
                    FROM agent.AgentConversationEntries WITH
                        (UPDLOCK, HOLDLOCK, INDEX(UQ_AgentConversationEntries_EntryId))
                    WHERE TenantIdSha256 = @TenantIdSha256
                      AND PrincipalIdSha256 = @PrincipalIdSha256
                      AND ConversationId = @ConversationId
                      AND EntryId = @EntryId;
                    """;
                AddOwner(replayCommand, owner);
                AddConversationId(replayCommand, source.ConversationId);
                replayCommand.Parameters.Add(
                    new SqlParameter("@EntryId", SqlDbType.UniqueIdentifier) { Value = source.Id });

                await using var reader = await replayCommand.ExecuteReaderAsync(
                    CommandBehavior.SequentialAccess | CommandBehavior.SingleResult,
                    cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    existingHasIdempotency = !reader.IsDBNull(0) || !reader.IsDBNull(1);
                    if (existingHasIdempotency &&
                        (reader.IsDBNull(0) || reader.IsDBNull(1) || idempotency is null ||
                         !reader.GetString(0).Equals(idempotency.KeyHash, StringComparison.Ordinal) ||
                         !reader.GetString(1).Equals(idempotency.RequestHash, StringComparison.Ordinal)))
                    {
                        throw new ConversationIdempotencyConflictException();
                    }

                    existingByEntryId = await ReadStoredEntryAsync(
                        new SqlConversationPayloadRecord(reader),
                        source.ConversationId,
                        source.Id,
                        sequenceOrdinal: 2,
                        createdAtOrdinal: 3,
                        payloadLengthOrdinal: 4,
                        payloadOrdinal: 5,
                        readBudget: new ConversationPayloadReadBudget(_limits, singlePayload: true),
                        cancellationToken: cancellationToken);
                }
            }

            if (existingByEntryId is not null)
            {
                EnsureSameLogicalEntry(existingByEntryId, source);
                if (idempotency is not null && !existingHasIdempotency)
                {
                    await using var bindCommand = connection.CreateCommand();
                    bindCommand.Transaction = transaction;
                    bindCommand.CommandText = """
                        UPDATE agent.AgentConversationEntries
                        SET IdempotencyKeySha256 = @IdempotencyKeySha256,
                            IdempotencyRequestSha256 = @IdempotencyRequestSha256
                        WHERE TenantIdSha256 = @TenantIdSha256
                          AND PrincipalIdSha256 = @PrincipalIdSha256
                          AND ConversationId = @ConversationId
                          AND EntryId = @EntryId
                          AND IdempotencyKeySha256 IS NULL
                          AND IdempotencyRequestSha256 IS NULL;
                        """;
                    AddOwner(bindCommand, owner);
                    AddConversationId(bindCommand, source.ConversationId);
                    bindCommand.Parameters.Add(
                        new SqlParameter("@EntryId", SqlDbType.UniqueIdentifier) { Value = source.Id });
                    AddIdempotency(bindCommand, idempotency);
                    if (await bindCommand.ExecuteNonQueryAsync(cancellationToken) != 1)
                        throw new InvalidOperationException("Conversation idempotency binding changed concurrently.");
                }

                await transaction.CommitAsync(cancellationToken);
                return new ConversationWriteResult(existingByEntryId, Replayed: idempotency is not null && existingHasIdempotency);
            }

            long sequence;
            DateTimeOffset createdAt;
            await using (var allocateCommand = connection.CreateCommand())
            {
                allocateCommand.Transaction = transaction;
                allocateCommand.CommandText = """
                    SELECT
                        ISNULL(MAX(Sequence), CONVERT(bigint, 0)) + CONVERT(bigint, 1),
                        SYSDATETIMEOFFSET()
                    FROM agent.AgentConversationEntries WITH
                        (UPDLOCK, HOLDLOCK, INDEX(PK_AgentConversationEntries))
                    WHERE TenantIdSha256 = @TenantIdSha256
                      AND PrincipalIdSha256 = @PrincipalIdSha256
                      AND ConversationId = @ConversationId;
                    """;
                AddOwner(allocateCommand, owner);
                AddConversationId(allocateCommand, source.ConversationId);

                await using var reader = await allocateCommand.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                    throw new InvalidOperationException("SQL Server did not return a conversation sequence allocation.");
                sequence = reader.GetInt64(0);
                createdAt = reader.GetDateTimeOffset(1);
            }

            var stored = Clone(source);
            stored.Sequence = sequence;
            stored.Timestamp = createdAt;
            var payload = _payloadCodec.SerializeForStorage(stored);

            await using (var insertCommand = connection.CreateCommand())
            {
                insertCommand.Transaction = transaction;
                insertCommand.CommandText = """
                    INSERT INTO agent.AgentConversationEntries
                        (TenantIdSha256, PrincipalIdSha256, ConversationId, EntryId, Sequence,
                         IdempotencyKeySha256, IdempotencyRequestSha256, Payload, CreatedAt)
                    VALUES
                        (@TenantIdSha256, @PrincipalIdSha256, @ConversationId, @EntryId, @Sequence,
                         @IdempotencyKeySha256, @IdempotencyRequestSha256, @Payload, @CreatedAt);
                    """;
                AddOwner(insertCommand, owner);
                AddConversationId(insertCommand, stored.ConversationId);
                insertCommand.Parameters.Add(
                    new SqlParameter("@EntryId", SqlDbType.UniqueIdentifier) { Value = stored.Id });
                insertCommand.Parameters.Add(new SqlParameter("@Sequence", SqlDbType.BigInt) { Value = stored.Sequence });
                AddIdempotency(insertCommand, idempotency);
                insertCommand.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1) { Value = payload });
                insertCommand.Parameters.Add(new SqlParameter("@CreatedAt", SqlDbType.DateTimeOffset) { Value = stored.Timestamp });
                await insertCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return new ConversationWriteResult(stored, Replayed: false);
        }
        catch
        {
            await TryRollbackAsync(transaction);
            throw;
        }
    }
    private async Task ValidateSchemaAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        var actualColumns = new Dictionary<string, ColumnSpecification>(StringComparer.OrdinalIgnoreCase);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT c.name, ty.name, c.max_length, c.scale, c.is_nullable, c.collation_name
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.columns AS c ON c.object_id = t.object_id
                INNER JOIN sys.types AS ty ON ty.user_type_id = c.user_type_id
                WHERE s.name = N'agent'
                  AND t.name = N'AgentConversationEntries';
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var specification = new ColumnSpecification(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetInt16(2),
                    reader.GetByte(3),
                    reader.GetBoolean(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5));
                actualColumns[specification.Column] = specification;
            }
        }

        var errors = new List<string>();
        foreach (var expected in RequiredColumns)
        {
            if (!actualColumns.TryGetValue(expected.Column, out var actual))
            {
                errors.Add($"missing agent.AgentConversationEntries.{expected.Column}");
                continue;
            }

            if (!expected.Matches(actual))
                errors.Add(
                    $"agent.AgentConversationEntries.{expected.Column} expected {expected.Description}, actual {actual.Description}");
        }

        errors.AddRange(await ValidateResourceOwnerConstraintAsync(connection, cancellationToken));
        errors.AddRange(await ValidateIdempotencyPairConstraintAsync(connection, cancellationToken));
        errors.AddRange(await ValidateIdempotencyHashConstraintAsync(connection, cancellationToken));
        errors.AddRange(await ValidatePrimaryKeyAsync(connection, cancellationToken));
        errors.AddRange(await ValidateEntryIdUniqueIndexAsync(connection, cancellationToken));
        errors.AddRange(await ValidateIdempotencyUniqueIndexAsync(connection, cancellationToken));
        if (errors.Count == 0) return;

        throw new InvalidOperationException(
            "SQL Server conversation schema is incompatible. Apply docs/sql-server-schema.sql before startup. " +
            string.Join("; ", errors));
    }

    private static async Task<IReadOnlyList<string>> ValidateResourceOwnerConstraintAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        const string objectName =
            "CHECK_CONSTRAINT:AgentConversationEntries:CK_AgentConversationEntries_ResourceOwner";
        bool? isDisabled = null;
        bool? isUntrusted = null;
        bool? isNotForReplication = null;
        string? definition = null;

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT cc.is_disabled, cc.is_not_trusted, cc.definition, cc.is_not_for_replication
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.check_constraints AS cc ON cc.parent_object_id = t.object_id
                WHERE s.name = N'agent'
                  AND t.name = N'AgentConversationEntries'
                  AND cc.name = N'CK_AgentConversationEntries_ResourceOwner';
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                isDisabled = reader.GetBoolean(0);
                isUntrusted = reader.GetBoolean(1);
                definition = reader.GetString(2);
                isNotForReplication = reader.GetBoolean(3);
            }
        }

        if (isDisabled is null)
            return [$"missing {objectName}"];

        var errors = new List<string>();
        if (isDisabled == true)
            errors.Add($"{objectName} must be enabled");
        if (isUntrusted == true)
            errors.Add($"{objectName} must be trusted");
        if (isNotForReplication == true)
            errors.Add($"{objectName} must apply during replication");

        const string expectedConstraint =
            "(LEN(TENANTIDSHA256)=(64)ANDNOTTENANTIDSHA256LIKE'%[^0-9a-f]%'AND" +
            "LEN(PRINCIPALIDSHA256)=(64)ANDNOTPRINCIPALIDSHA256LIKE'%[^0-9a-f]%')";
        if (SqlServerDefinitionNormalizer.Normalize(definition) != expectedConstraint)
            errors.Add($"{objectName} has an incompatible definition" +
                SqlServerCheckDefinitionDiagnostic.Describe(expectedConstraint, SqlServerDefinitionNormalizer.Normalize(definition)));

        return errors;
    }

    private static Task<IReadOnlyList<string>> ValidateIdempotencyPairConstraintAsync(
        SqlConnection connection,
        CancellationToken cancellationToken) =>
        ValidateCheckConstraintAsync(
            connection,
            "CK_AgentConversationEntries_IdempotencyPair",
            "(IDEMPOTENCYKEYSHA256ISNULLANDIDEMPOTENCYREQUESTSHA256ISNULLOR" +
            "IDEMPOTENCYKEYSHA256ISNOTNULLANDIDEMPOTENCYREQUESTSHA256ISNOTNULL)",
            cancellationToken);

    private static Task<IReadOnlyList<string>> ValidateIdempotencyHashConstraintAsync(
        SqlConnection connection,
        CancellationToken cancellationToken) =>
        ValidateCheckConstraintAsync(
            connection,
            "CK_AgentConversationEntries_IdempotencyHashFormats",
            "(IDEMPOTENCYKEYSHA256ISNULLANDIDEMPOTENCYREQUESTSHA256ISNULLOR" +
            "LEN(IDEMPOTENCYKEYSHA256)=(64)AND" +
            "NOTIDEMPOTENCYKEYSHA256LIKE('%[^0-9a-f]%')COLLATELATIN1_GENERAL_100_BIN2AND" +
            "LEN(IDEMPOTENCYREQUESTSHA256)=(64)AND" +
            "NOTIDEMPOTENCYREQUESTSHA256LIKE('%[^0-9a-f]%')COLLATELATIN1_GENERAL_100_BIN2)",
            cancellationToken);

    private static async Task<IReadOnlyList<string>> ValidateCheckConstraintAsync(
        SqlConnection connection,
        string constraintName,
        string expectedDefinition,
        CancellationToken cancellationToken)
    {
        var objectName = $"CHECK_CONSTRAINT:AgentConversationEntries:{constraintName}";
        bool? isDisabled = null;
        bool? isUntrusted = null;
        bool? isNotForReplication = null;
        string? definition = null;

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT cc.is_disabled, cc.is_not_trusted, cc.definition, cc.is_not_for_replication
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.check_constraints AS cc ON cc.parent_object_id = t.object_id
                WHERE s.name = N'agent'
                  AND t.name = N'AgentConversationEntries'
                  AND cc.name = @ConstraintName;
                """;
            command.Parameters.Add(new SqlParameter("@ConstraintName", SqlDbType.NVarChar, 128)
            {
                Value = constraintName
            });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                isDisabled = reader.GetBoolean(0);
                isUntrusted = reader.GetBoolean(1);
                definition = reader.GetString(2);
                isNotForReplication = reader.GetBoolean(3);
            }
        }

        if (isDisabled is null)
            return [$"missing {objectName}"];

        var errors = new List<string>();
        if (isDisabled == true)
            errors.Add($"{objectName} must be enabled");
        if (isUntrusted == true)
            errors.Add($"{objectName} must be trusted");
        if (isNotForReplication == true)
            errors.Add($"{objectName} must apply during replication");
        if (SqlServerDefinitionNormalizer.Normalize(definition) != expectedDefinition)
            errors.Add($"{objectName} has an incompatible definition" +
                SqlServerCheckDefinitionDiagnostic.Describe(expectedDefinition, SqlServerDefinitionNormalizer.Normalize(definition)));

        return errors;
    }

    private static async Task<IReadOnlyList<string>> ValidatePrimaryKeyAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var keyColumns = new List<(string Column, int Ordinal, bool Descending, bool Included)>();
        bool? isPrimaryKey = null;
        bool? isUnique = null;
        bool? isDisabled = null;
        bool? isHypothetical = null;
        bool? ignoreDuplicateKey = null;
        byte? indexType = null;

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT i.is_primary_key, i.is_unique, i.is_disabled, i.is_hypothetical,
                   i.ignore_dup_key, i.type, c.name, ic.key_ordinal,
                   ic.is_descending_key, ic.is_included_column
            FROM sys.schemas AS s
            INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
            INNER JOIN sys.indexes AS i ON i.object_id = t.object_id
            INNER JOIN sys.index_columns AS ic
                ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            INNER JOIN sys.columns AS c
                ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE s.name = N'agent'
              AND t.name = N'AgentConversationEntries'
              AND i.name = N'PK_AgentConversationEntries'
            ORDER BY ic.index_column_id;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            isPrimaryKey ??= reader.GetBoolean(0);
            isUnique ??= reader.GetBoolean(1);
            isDisabled ??= reader.GetBoolean(2);
            isHypothetical ??= reader.GetBoolean(3);
            ignoreDuplicateKey ??= reader.GetBoolean(4);
            indexType ??= reader.GetByte(5);
            keyColumns.Add((
                reader.GetString(6),
                reader.GetByte(7),
                reader.GetBoolean(8),
                reader.GetBoolean(9)));
        }

        if (isPrimaryKey is null)
        {
            errors.Add("missing INDEX:AgentConversationEntries:PK_AgentConversationEntries");
            return errors;
        }

        if (isPrimaryKey != true || isUnique != true || indexType != 1)
            errors.Add("PK_AgentConversationEntries must be a unique clustered primary key");
        if (isDisabled == true || isHypothetical == true)
            errors.Add("PK_AgentConversationEntries must be enabled and non-hypothetical");
        if (ignoreDuplicateKey == true)
            errors.Add("PK_AgentConversationEntries must use IGNORE_DUP_KEY = OFF");

        var actualKeyColumns = keyColumns
            .Where(column => !column.Included)
            .OrderBy(column => column.Ordinal)
            .ToArray();
        var expectedColumns = new[] { "TenantIdSha256", "PrincipalIdSha256", "ConversationId", "Sequence" };
        if (actualKeyColumns.Length != expectedColumns.Length ||
            actualKeyColumns.Where((column, index) =>
                column.Ordinal != index + 1 ||
                column.Descending ||
                !column.Column.Equals(expectedColumns[index], StringComparison.OrdinalIgnoreCase)).Any())
            errors.Add(
                "PK_AgentConversationEntries must use ascending key columns " +
                "(TenantIdSha256, PrincipalIdSha256, ConversationId, Sequence) in that order");
        if (keyColumns.Any(column => column.Included))
            errors.Add("PK_AgentConversationEntries must not contain included columns");

        return errors;
    }

    private static async Task<IReadOnlyList<string>> ValidateEntryIdUniqueIndexAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var keyColumns = new List<(string Column, int Ordinal, bool Descending, bool Included)>();
        bool? isUnique = null;
        bool? isDisabled = null;
        bool? isHypothetical = null;
        bool? ignoreDuplicateKey = null;
        byte? indexType = null;
        bool? hasFilter = null;
        string? filterDefinition = null;

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT i.is_unique, i.is_disabled, i.is_hypothetical, i.ignore_dup_key,
                   i.type, i.has_filter, i.filter_definition, c.name, ic.key_ordinal,
                   ic.is_descending_key, ic.is_included_column
            FROM sys.schemas AS s
            INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
            INNER JOIN sys.indexes AS i ON i.object_id = t.object_id
            INNER JOIN sys.index_columns AS ic
                ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            INNER JOIN sys.columns AS c
                ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE s.name = N'agent'
              AND t.name = N'AgentConversationEntries'
              AND i.name = N'UQ_AgentConversationEntries_EntryId'
            ORDER BY ic.index_column_id;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            isUnique ??= reader.GetBoolean(0);
            isDisabled ??= reader.GetBoolean(1);
            isHypothetical ??= reader.GetBoolean(2);
            ignoreDuplicateKey ??= reader.GetBoolean(3);
            indexType ??= reader.GetByte(4);
            hasFilter ??= reader.GetBoolean(5);
            if (!reader.IsDBNull(6)) filterDefinition ??= reader.GetString(6);
            keyColumns.Add((
                reader.GetString(7),
                reader.GetByte(8),
                reader.GetBoolean(9),
                reader.GetBoolean(10)));
        }

        if (isUnique is null)
        {
            errors.Add("missing INDEX:AgentConversationEntries:UQ_AgentConversationEntries_EntryId");
            return errors;
        }

        if (isUnique != true || indexType != 2)
            errors.Add("UQ_AgentConversationEntries_EntryId must be a unique nonclustered index");
        if (isDisabled == true || isHypothetical == true)
            errors.Add("UQ_AgentConversationEntries_EntryId must be enabled and non-hypothetical");
        if (ignoreDuplicateKey == true)
            errors.Add("UQ_AgentConversationEntries_EntryId must use IGNORE_DUP_KEY = OFF");
        if (hasFilter == true || !string.IsNullOrWhiteSpace(filterDefinition))
            errors.Add("UQ_AgentConversationEntries_EntryId must not be a filtered index");

        var actualKeyColumns = keyColumns
            .Where(column => !column.Included)
            .OrderBy(column => column.Ordinal)
            .ToArray();
        var expectedColumns = new[] { "TenantIdSha256", "PrincipalIdSha256", "ConversationId", "EntryId" };
        if (actualKeyColumns.Length != expectedColumns.Length ||
            actualKeyColumns.Where((column, index) =>
                column.Ordinal != index + 1 ||
                column.Descending ||
                !column.Column.Equals(expectedColumns[index], StringComparison.OrdinalIgnoreCase)).Any())
            errors.Add(
                "UQ_AgentConversationEntries_EntryId must use ascending key columns " +
                "(TenantIdSha256, PrincipalIdSha256, ConversationId, EntryId) in that order");
        if (keyColumns.Any(column => column.Included))
            errors.Add("UQ_AgentConversationEntries_EntryId must not contain included columns");

        return errors;
    }

    private static async Task<IReadOnlyList<string>> ValidateIdempotencyUniqueIndexAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        const string indexName = "UQ_AgentConversationEntries_IdempotencyKey";
        var errors = new List<string>();
        var keyColumns = new List<(string Column, int Ordinal, bool Descending, bool Included)>();
        bool? isUnique = null;
        bool? isDisabled = null;
        bool? isHypothetical = null;
        bool? ignoreDuplicateKey = null;
        byte? indexType = null;
        bool? hasFilter = null;
        string? filterDefinition = null;

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT i.is_unique, i.is_disabled, i.is_hypothetical, i.ignore_dup_key,
                   i.type, i.has_filter, i.filter_definition, c.name, ic.key_ordinal,
                   ic.is_descending_key, ic.is_included_column
            FROM sys.schemas AS s
            INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
            INNER JOIN sys.indexes AS i ON i.object_id = t.object_id
            INNER JOIN sys.index_columns AS ic
                ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            INNER JOIN sys.columns AS c
                ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE s.name = N'agent'
              AND t.name = N'AgentConversationEntries'
              AND i.name = N'UQ_AgentConversationEntries_IdempotencyKey'
            ORDER BY ic.index_column_id;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            isUnique ??= reader.GetBoolean(0);
            isDisabled ??= reader.GetBoolean(1);
            isHypothetical ??= reader.GetBoolean(2);
            ignoreDuplicateKey ??= reader.GetBoolean(3);
            indexType ??= reader.GetByte(4);
            hasFilter ??= reader.GetBoolean(5);
            if (!reader.IsDBNull(6)) filterDefinition ??= reader.GetString(6);
            keyColumns.Add((
                reader.GetString(7),
                reader.GetByte(8),
                reader.GetBoolean(9),
                reader.GetBoolean(10)));
        }

        if (isUnique is null)
        {
            errors.Add($"missing INDEX:AgentConversationEntries:{indexName}");
            return errors;
        }

        if (isUnique != true || indexType != 2)
            errors.Add($"{indexName} must be a unique nonclustered index");
        if (isDisabled == true || isHypothetical == true)
            errors.Add($"{indexName} must be enabled and non-hypothetical");
        if (ignoreDuplicateKey == true)
            errors.Add($"{indexName} must use IGNORE_DUP_KEY = OFF");
        if (hasFilter != true ||
            SqlServerDefinitionNormalizer.Normalize(filterDefinition) != "(IDEMPOTENCYKEYSHA256ISNOTNULL)")
            errors.Add($"{indexName} must use the exact filter IdempotencyKeySha256 IS NOT NULL");

        var actualKeyColumns = keyColumns
            .Where(column => !column.Included)
            .OrderBy(column => column.Ordinal)
            .ToArray();
        var expectedColumns = new[] { "TenantIdSha256", "PrincipalIdSha256", "IdempotencyKeySha256" };
        if (actualKeyColumns.Length != expectedColumns.Length ||
            actualKeyColumns.Where((column, index) =>
                column.Ordinal != index + 1 ||
                column.Descending ||
                !column.Column.Equals(expectedColumns[index], StringComparison.OrdinalIgnoreCase)).Any())
            errors.Add(
                $"{indexName} must use ascending key columns " +
                "(TenantIdSha256, PrincipalIdSha256, IdempotencyKeySha256) in that order");
        if (keyColumns.Any(column => column.Included))
            errors.Add($"{indexName} must not contain included columns");

        return errors;
    }

    internal async Task<ConversationEntry> ReadStoredEntryAsync(
        IConversationPayloadRecord record,
        Guid expectedConversationId,
        Guid expectedEntryId,
        int sequenceOrdinal,
        int createdAtOrdinal,
        int payloadLengthOrdinal,
        int payloadOrdinal,
        ConversationPayloadReadBudget readBudget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(readBudget);
        var sequence = record.GetInt64(sequenceOrdinal);
        var createdAt = record.GetDateTimeOffset(createdAtOrdinal);
        var payloadNVarCharBytes = record.GetInt64(payloadLengthOrdinal);
        readBudget.ValidateBeforeMaterialization(
            payloadNVarCharBytes,
            expectedConversationId,
            sequence);

        var maximumPayloadUtf8Bytes = readBudget.GetMaximumMaterializablePayloadBytes();
        using var payloadReader = record.GetTextReader(payloadOrdinal);
        var payload = await _payloadCodec.ReadPersistedPayloadAsync(
            payloadReader,
            maximumPayloadUtf8Bytes,
            readBudget,
            expectedConversationId,
            sequence,
            cancellationToken);
        return DeserializeAndValidate(
            expectedConversationId,
            expectedEntryId,
            sequence,
            createdAt,
            payload.Span);
    }

    private ConversationEntry DeserializeAndValidate(
        Guid expectedConversationId,
        Guid expectedEntryId,
        long expectedSequence,
        DateTimeOffset expectedCreatedAt,
        ReadOnlySpan<byte> payloadUtf8)
    {
        ConversationEntry entry;
        try
        {
            entry = JsonSerializer.Deserialize<ConversationEntry>(
                    payloadUtf8,
                    RestoreSerializerOptions)
                ?? throw new JsonException("Conversation payload deserialized to null.");
        }
        catch (JsonException)
        {
            // Parser paths can contain private payload keys; keep only the relational identity.
            throw new InvalidOperationException(
                $"SQL conversation payload is invalid for {expectedConversationId}/{expectedSequence}.");
        }

        if (entry.ConversationId != expectedConversationId ||
            entry.Id != expectedEntryId ||
            entry.Sequence != expectedSequence ||
            !entry.Timestamp.EqualsExact(expectedCreatedAt))
            throw new InvalidOperationException(
                $"SQL conversation payload metadata does not match its relational key for {expectedConversationId}/{expectedSequence}.");

        if (!Enum.IsDefined(entry.Type))
            throw new InvalidOperationException(
                $"SQL conversation payload contains undefined Type {(int)entry.Type} for " +
                $"{expectedConversationId}/{expectedSequence}.");
        if (string.IsNullOrWhiteSpace(entry.Role) || string.IsNullOrWhiteSpace(entry.Content))
            throw new InvalidOperationException(
                $"SQL conversation payload contains an empty Role or Content for {expectedConversationId}/{expectedSequence}.");
        _payloadCodec.ValidateEntryStringLimits(entry, "database read");
        return entry;
    }

    private ConversationEntry CloneAndValidate(ConversationEntry entry)
    {
        var clone = Clone(entry);
        if (clone.ConversationId == Guid.Empty) clone.ConversationId = clone.RunId;
        if (clone.ConversationId == Guid.Empty)
            throw new ArgumentException("ConversationId 不能为空。", nameof(entry));
        if (clone.Id == Guid.Empty)
            throw new ArgumentException("Id 不能为空。", nameof(entry));
        if (string.IsNullOrWhiteSpace(clone.Role))
            throw new ArgumentException("Role 不能为空。", nameof(entry));
        if (string.IsNullOrWhiteSpace(clone.Content))
            throw new ArgumentException("Content 不能为空。", nameof(entry));
        _payloadCodec.ValidateEntryStringLimits(clone, "write preflight");
        return clone;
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

    private static ConversationEntry Clone(ConversationEntry entry) => new()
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

    private Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken) =>
        _openConnectionAsync(cancellationToken);

    private async Task<SqlConnection> OpenConfiguredConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static void AddOwner(SqlCommand command, AgentResourceOwner owner)
    {
        command.Parameters.Add(new SqlParameter("@TenantIdSha256", SqlDbType.Char, 64)
        {
            Value = owner.TenantIdSha256
        });
        command.Parameters.Add(new SqlParameter("@PrincipalIdSha256", SqlDbType.Char, 64)
        {
            Value = owner.PrincipalIdSha256
        });
    }

    private static void AddConversationId(SqlCommand command, Guid conversationId) =>
        command.Parameters.Add(new SqlParameter("@ConversationId", SqlDbType.UniqueIdentifier) { Value = conversationId });

    private static void AddIdempotency(
        SqlCommand command,
        ConversationMessageIdempotency? idempotency)
    {
        command.Parameters.Add(new SqlParameter("@IdempotencyKeySha256", SqlDbType.Char, 64)
        {
            Value = idempotency?.KeyHash ?? (object)DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@IdempotencyRequestSha256", SqlDbType.Char, 64)
        {
            Value = idempotency?.RequestHash ?? (object)DBNull.Value
        });
    }

    private static async Task TryRollbackAsync(SqlTransaction transaction)
    {
        try
        {
            if (transaction.Connection is not null)
                await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            // The transaction may already have been rolled back by XACT_ABORT or a broken connection.
        }
        catch (SqlException)
        {
            // Preserve the original persistence exception.
        }
    }

    private sealed record ColumnSpecification(
        string Column,
        string Type,
        short MaxLength,
        byte Scale,
        bool Nullable,
        string? Collation = null)
    {
        public string Description =>
            $"{Type}{(Type.Equals("nvarchar", StringComparison.OrdinalIgnoreCase) ? $"({(MaxLength == -1 ? "max" : MaxLength / 2)})" : Type.Equals("char", StringComparison.OrdinalIgnoreCase) ? $"({MaxLength})" : string.Empty)}" +
            $"{(Type.Equals("datetimeoffset", StringComparison.OrdinalIgnoreCase) ? $"({Scale})" : string.Empty)}" +
            (Collation is null ? string.Empty : $" COLLATE {Collation}") + " " +
            (Nullable ? "NULL" : "NOT NULL");

        public bool Matches(ColumnSpecification actual) =>
            Type.Equals(actual.Type, StringComparison.OrdinalIgnoreCase) &&
            MaxLength == actual.MaxLength &&
            (!Type.Equals("datetimeoffset", StringComparison.OrdinalIgnoreCase) || Scale == actual.Scale) &&
            Nullable == actual.Nullable &&
            (Collation is null || Collation.Equals(actual.Collation, StringComparison.OrdinalIgnoreCase));
    }
}


using System.Data;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.ActionJournal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Journal;

public sealed class SqlServerDurableOperationStore(
    string connectionString,
    AgentWriterArtifactIdentity writerArtifactIdentity,
    AgentWriterArtifactCompatibilityPolicy writerArtifactCompatibilityPolicy,
    TimeProvider timeProvider) : IDurableOperationStore
{
    public SqlServerDurableOperationStore(string connectionString)
        : this(
            connectionString,
            AgentWriterArtifactIdentityProvider.Shared,
            AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly,
            TimeProvider.System)
    {
    }

    public SqlServerDurableOperationStore(
        string connectionString,
        AgentWriterArtifactIdentity writerArtifactIdentity)
        : this(
            connectionString,
            writerArtifactIdentity,
            AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly,
            TimeProvider.System)
    {
    }
    private const int IdentityMax = 1024;
    private const int TypeMax = 100;
    private const int VersionMax = 64;
    private const int ContractIdMax = DurableCommandExecutionContractProtocol.MaximumContractIdCharacters;
    private const int BackendMax = 16;
    private const int ExternalIdentityMax = 512;
    private const int FailureClassMax = 64;
    private const int ErrorCodeMax = 128;
    private const int ReceiptSequence = 1;
    private const string CommandActionType = "process/command";
    private const string CommandObservationType = "command.result";
    private const string FileObservationType = "file.result";

    private readonly string _connectionString = !string.IsNullOrWhiteSpace(connectionString)
        ? connectionString
        : throw new ArgumentException("A SQL Server connection string is required.", nameof(connectionString));
    private readonly AgentWriterArtifactIdentity _writerArtifactIdentity =
        AgentWriterArtifactIdentityProtocol.IsValid(writerArtifactIdentity)
            ? writerArtifactIdentity
            : throw new ArgumentException(
                "A current canonical writer artifact identity is required.",
                nameof(writerArtifactIdentity));
    private readonly AgentWriterArtifactCompatibilityPolicy _writerArtifactCompatibilityPolicy =
        writerArtifactCompatibilityPolicy ?? throw new ArgumentNullException(nameof(writerArtifactCompatibilityPolicy));
    private readonly TimeProvider _timeProvider =
        timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    public bool IsDurable => true;

    public Task<DurableOperationSnapshot> GetOrPrepareAsync(
        AgentJournalExecutionLease lease,
        DurableOperationDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateDefinition(lease, definition);
        var nodeHash = Hash(definition.NodeKey);
        var actionHash = Hash(definition.ActionKey);

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(
                connection,
                transaction,
                lease,
                requireWriterArtifactCompatibility: true,
                cancellationToken: cancellationToken);

            var node = await LoadNodeByLogicalKeyAsync(
                connection, transaction, lease.RunAttemptId, nodeHash, cancellationToken);
            if (node is null)
            {
                if (await LoadNodeByIdAsync(connection, transaction, definition.NodeExecutionId, cancellationToken) is not null)
                    throw new DurableOperationIntegrityException(
                        $"NodeExecutionId {definition.NodeExecutionId} is already mapped to another durable operation node.");
                await InsertNodeAsync(connection, transaction, lease, definition, nodeHash, cancellationToken);
            }
            else
            {
                if (!string.Equals(node.NodeKey, definition.NodeKey, StringComparison.Ordinal))
                    throw new DurableOperationIntegrityException("NodeKeyHash collision detected for a durable operation node.");
                EnsureNodeContract(node, definition);
            }

            var operation = await LoadOperationByLogicalKeyAsync(
                connection, transaction, lease.RunAttemptId, nodeHash, actionHash, cancellationToken);
            if (operation is not null)
            {
                if (!string.Equals(operation.NodeKey, definition.NodeKey, StringComparison.Ordinal) ||
                    !string.Equals(operation.ActionKey, definition.ActionKey, StringComparison.Ordinal))
                    throw new DurableOperationIntegrityException("A durable operation logical-key hash collision was detected.");
                EnsureFrozenContract(operation, definition);
                return ToSnapshot(operation);
            }

            if (await LoadOperationByIdAsync(connection, transaction, definition.OperationId, cancellationToken) is not null)
                throw new DurableOperationIntegrityException(
                    $"OperationId {definition.OperationId} is already mapped to another durable operation logical key.");

            await InsertOperationAsync(connection, transaction, lease, definition, actionHash, cancellationToken);
            await AppendEventAsync(
                connection, transaction, lease, definition.OperationId, null,
                DurableOperationStatus.Prepared, 1, "Prepared", null, null, cancellationToken);

            operation = await LoadOperationByIdAsync(connection, transaction, definition.OperationId, cancellationToken)
                ?? throw new DurableOperationIntegrityException(
                    $"Durable operation {definition.OperationId} was not readable after insertion.");
            EnsureFrozenContract(operation, definition);
            return ToSnapshot(operation);
        }, cancellationToken);
    }

    public Task<DurableDispatchAuthorization> AuthorizeDispatchAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        string externalIdentity,
        CancellationToken cancellationToken = default,
        DurableCommandApprovalRequirement approvalRequirement = default)
    {
        ValidateLease(lease);
        ValidateOperationId(operationId);
        ValidateRequired(externalIdentity, ExternalIdentityMax, nameof(externalIdentity));

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(
                connection,
                transaction,
                lease,
                requireWriterArtifactCompatibility: true,
                cancellationToken: cancellationToken);
            var current = await RequireOperationAsync(connection, transaction, lease, operationId, cancellationToken);
            var snapshot = ToSnapshot(current);

            if (snapshot.Status != DurableOperationStatus.Prepared && snapshot.DispatchCount == 1)
            {
                if (!string.Equals(snapshot.ExternalIdentity, externalIdentity, StringComparison.Ordinal))
                    throw new DurableOperationDeterminismException(
                        $"Durable operation {operationId} was already authorized with another external identity.");
                var dispatchOwnedByCurrentLease =
                    current.LastFencingToken == lease.FencingToken &&
                    string.Equals(current.LastLeaseOwner, lease.LeaseOwner, StringComparison.Ordinal);
                return new DurableDispatchAuthorization(
                    snapshot,
                    DispatchGranted: false,
                    dispatchOwnedByCurrentLease);
            }
            if (snapshot.Status != DurableOperationStatus.Prepared)
                throw new DurableOperationIntegrityException(
                    $"Durable operation {operationId} cannot authorize a dispatch from {snapshot.Status}.");

            var sequence = AdvancePersistedEventSequence(current.EventSequence, operationId);

            if (approvalRequirement.IsRequired)
            {
                var proof = approvalRequirement.Proof!;
                var approval = await LoadCommandApprovalForDispatchAsync(
                    connection,
                    transaction,
                    lease,
                    current,
                    cancellationToken);
                if (approval is null)
                {
                    throw new DurableOperationIntegrityException(
                        $"Durable operation {operationId} requires an approval request that does not exist.");
                }

                EnsureApprovalMatches(approval, current, lease, proof);
                await ConsumeApprovalAsync(
                    connection,
                    transaction,
                    lease,
                    current,
                    approval,
                    cancellationToken);
            }
            else if (string.Equals(current.ActionType, CommandActionType, StringComparison.Ordinal))
            {
                await AssertNoCommandApprovalForDispatchAsync(
                    connection,
                    transaction,
                    lease,
                    current,
                    cancellationToken);
            }

            await using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    UPDATE o WITH (UPDLOCK, ROWLOCK)
                    SET Status = @Dispatched, DispatchCount = 1, EventSequence = @Sequence,
                        ExternalIdentity = @ExternalIdentity, WorkerVersion = @WorkerVersion,
                        DispatchWriterArtifactSchemaVersion = @DispatchWriterArtifactSchemaVersion,
                        DispatchWriterArtifactSha256 = @DispatchWriterArtifactSha256,
                        LastLeaseOwner = @LeaseOwner, LastFencingToken = @FencingToken,
                        DispatchedAt = @Now
                    FROM agent.AgentActionOperations AS o
                    INNER JOIN agent.AgentNodeExecutions AS n ON n.NodeExecutionId = o.NodeExecutionId
                    INNER JOIN agent.AgentRunAttempts AS r ON r.RunAttemptId = n.RunAttemptId
                    INNER JOIN agent.AgentJobs AS j ON j.JobId = r.JobId
                    WHERE o.OperationId = @OperationId AND o.Status = @Prepared AND o.DispatchCount = 0
                      AND r.RunAttemptId = @RunAttemptId AND r.Status = @Running
                      AND j.JobId = @JobId AND j.LeaseOwner = @LeaseOwner
                      AND j.FencingToken = @FencingToken AND j.LeaseExpiresAt > @Now
                      ;
                    """;
                AddLease(update, lease);
                update.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
                update.Parameters.Add(new SqlParameter("@Prepared", SqlDbType.TinyInt) { Value = (byte)DurableOperationStatus.Prepared });
                update.Parameters.Add(new SqlParameter("@Dispatched", SqlDbType.TinyInt) { Value = (byte)DurableOperationStatus.Dispatched });
                update.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt) { Value = (byte)RunAttemptStatus.Running });
                update.Parameters.Add(new SqlParameter("@Sequence", SqlDbType.Int) { Value = sequence });
                update.Parameters.Add(new SqlParameter("@ExternalIdentity", SqlDbType.NVarChar, ExternalIdentityMax) { Value = externalIdentity });
                AddWriterArtifactIdentity(update, "Dispatch", _writerArtifactIdentity);
                if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw LeaseRejected(lease, $"authorize operation {operationId}");
            }

            await AppendEventAsync(
                connection, transaction, lease, operationId, DurableOperationStatus.Prepared,
                DurableOperationStatus.Dispatched, sequence, "Dispatched", null, null, cancellationToken);
            var dispatched = await ReloadAsync(
                connection,
                transaction,
                lease,
                operationId,
                requireWriterArtifactCompatibility: true,
                cancellationToken: cancellationToken);
            return new DurableDispatchAuthorization(
                dispatched,
                DispatchGranted: true,
                DispatchOwnedByCurrentLease: true);
        }, cancellationToken);
    }

    public Task<DurableOperationSnapshot> ObserveAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        string observationType,
        string receiptJson,
        string receiptHash,
        short receiptSchemaVersion,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateOperationId(operationId);
        ArgumentNullException.ThrowIfNull(receiptJson);
        if (receiptJson.Length > DurableOperationPayloadLimits.MaximumReceiptCharacters)
            throw new ArgumentOutOfRangeException(
                nameof(receiptJson),
                $"A durable operation receipt cannot exceed {DurableOperationPayloadLimits.MaximumReceiptCharacters:N0} UTF-16 code units.");
        ValidateIdentity(observationType, TypeMax, nameof(observationType));
        ValidateHash(receiptHash, nameof(receiptHash));
        if (receiptSchemaVersion <= 0)
            throw new ArgumentOutOfRangeException(nameof(receiptSchemaVersion));
        EnsurePayloadHash(receiptJson, receiptHash, "durable operation receipt");
        receiptHash = receiptHash.ToLowerInvariant();

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(
                connection,
                transaction,
                lease,
                requireWriterArtifactCompatibility: true,
                cancellationToken: cancellationToken);
            var current = await RequireOperationAsync(connection, transaction, lease, operationId, cancellationToken);
            var snapshot = ToSnapshot(current);
            var expectedObservationType = GetObservationType(current.ActionType);
            if (current.ExpectedReceiptSchemaVersion != receiptSchemaVersion)
            {
                throw new DurableOperationDeterminismException(
                    $"Durable operation {operationId} requires receipt schema version " +
                    $"{current.ExpectedReceiptSchemaVersion}, not {receiptSchemaVersion}.");
            }
            if (!string.Equals(observationType, expectedObservationType, StringComparison.Ordinal))
            {
                throw new DurableOperationDeterminismException(
                    $"Durable operation {operationId} with action type '{current.ActionType}' requires observation type " +
                    $"'{expectedObservationType}', not '{observationType}'.");
            }

            if (snapshot.Status is DurableOperationStatus.Observed or DurableOperationStatus.Verified)
            {
                EnsureSameReceipt(snapshot, receiptJson, receiptHash, receiptSchemaVersion);
                return snapshot;
            }
            if (snapshot.Status != DurableOperationStatus.Dispatched)
                throw new DurableOperationIntegrityException(
                    $"Durable operation {operationId} cannot record a receipt from {snapshot.Status}.");
            if (current.ObservationId is not null)
                throw new DurableOperationIntegrityException(
                    $"Durable operation {operationId} has a receipt while still Dispatched.");

            var sequence = AdvancePersistedEventSequence(current.EventSequence, operationId);
            var outputRef = ObservationRef(operationId);
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    INSERT agent.AgentActionObservations
                    (
                        OperationId, ObservationSequence, ObservationType, ReceiptSchemaVersion,
                        ReceiptHash, ReceiptJson, LeaseOwner, FencingToken, WorkerVersion,
                        WriterArtifactSchemaVersion, WriterArtifactSha256, CapturedAt
                    )
                    SELECT o.OperationId, 1, @ObservationType, @ReceiptSchemaVersion,
                           @ReceiptHash, @ReceiptJson, @LeaseOwner, @FencingToken, @WorkerVersion,
                           @ObservationWriterArtifactSchemaVersion, @ObservationWriterArtifactSha256, @Now
                    FROM agent.AgentActionOperations AS o
                    INNER JOIN agent.AgentNodeExecutions AS n ON n.NodeExecutionId = o.NodeExecutionId
                    INNER JOIN agent.AgentRunAttempts AS r ON r.RunAttemptId = n.RunAttemptId
                    INNER JOIN agent.AgentJobs AS j ON j.JobId = r.JobId
                    WHERE o.OperationId = @OperationId AND o.Status = @Dispatched AND o.DispatchCount = 1
                      AND o.ExpectedReceiptSchemaVersion = @ReceiptSchemaVersion
                      AND r.RunAttemptId = @RunAttemptId AND r.Status = @Running
                      AND j.JobId = @JobId AND j.LeaseOwner = @LeaseOwner
                      AND j.FencingToken = @FencingToken AND j.LeaseExpiresAt > @Now;
                    IF @@ROWCOUNT <> 1
                        THROW 51060, 'Durable operation observation lease or state changed before receipt insertion.', 1;

                    UPDATE o WITH (UPDLOCK, ROWLOCK)
                    SET Status = @Observed, EventSequence = @Sequence,
                        OutputHash = @ReceiptHash, OutputRef = @OutputRef,
                        WorkerVersion = @WorkerVersion, LastLeaseOwner = @LeaseOwner,
                        LastFencingToken = @FencingToken, ObservedAt = @Now
                    FROM agent.AgentActionOperations AS o
                    INNER JOIN agent.AgentNodeExecutions AS n ON n.NodeExecutionId = o.NodeExecutionId
                    INNER JOIN agent.AgentRunAttempts AS r ON r.RunAttemptId = n.RunAttemptId
                    INNER JOIN agent.AgentJobs AS j ON j.JobId = r.JobId
                    WHERE o.OperationId = @OperationId AND o.Status = @Dispatched
                      AND r.RunAttemptId = @RunAttemptId AND r.Status = @Running
                      AND j.JobId = @JobId AND j.LeaseOwner = @LeaseOwner
                      AND j.FencingToken = @FencingToken AND j.LeaseExpiresAt > @Now;
                    IF @@ROWCOUNT <> 1
                        THROW 51061, 'Durable operation observation lease or state changed before transition.', 1;
                    """;
                AddLease(command, lease);
                command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
                command.Parameters.Add(new SqlParameter("@ObservationType", SqlDbType.NVarChar, TypeMax) { Value = observationType });
                command.Parameters.Add(new SqlParameter("@ReceiptSchemaVersion", SqlDbType.SmallInt) { Value = receiptSchemaVersion });
                command.Parameters.Add(new SqlParameter("@ReceiptHash", SqlDbType.Char, 64) { Value = receiptHash });
                command.Parameters.Add(new SqlParameter("@ReceiptJson", SqlDbType.NVarChar, -1) { Value = receiptJson });
                command.Parameters.Add(new SqlParameter("@OutputRef", SqlDbType.NVarChar, 1024) { Value = outputRef });
                AddWriterArtifactIdentity(command, "Observation", _writerArtifactIdentity);
                command.Parameters.Add(new SqlParameter("@Dispatched", SqlDbType.TinyInt) { Value = (byte)DurableOperationStatus.Dispatched });
                command.Parameters.Add(new SqlParameter("@Observed", SqlDbType.TinyInt) { Value = (byte)DurableOperationStatus.Observed });
                command.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt) { Value = (byte)RunAttemptStatus.Running });
                command.Parameters.Add(new SqlParameter("@Sequence", SqlDbType.Int) { Value = sequence });
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await AppendEventAsync(
                connection, transaction, lease, operationId, DurableOperationStatus.Dispatched,
                DurableOperationStatus.Observed, sequence, "Observed", receiptHash, outputRef, cancellationToken);
            return await ReloadAsync(
                connection,
                transaction,
                lease,
                operationId,
                requireWriterArtifactCompatibility: true,
                cancellationToken: cancellationToken);
        }, cancellationToken);
    }

    public Task<DurableOperationSnapshot> VerifyAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        string verificationHash,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateOperationId(operationId);
        ValidateHash(verificationHash, nameof(verificationHash));
        verificationHash = verificationHash.ToLowerInvariant();

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(
                connection,
                transaction,
                lease,
                requireWriterArtifactCompatibility: true,
                cancellationToken: cancellationToken);
            var current = await RequireOperationAsync(connection, transaction, lease, operationId, cancellationToken);
            var snapshot = ToSnapshot(current);

            if (snapshot.Status == DurableOperationStatus.Verified)
            {
                if (!string.Equals(current.VerificationHash, verificationHash, StringComparison.OrdinalIgnoreCase))
                    throw new DurableOperationDeterminismException(
                        $"Durable operation {operationId} was already verified with another hash.");
                return snapshot;
            }
            if (snapshot.Status != DurableOperationStatus.Observed)
                throw new DurableOperationIntegrityException(
                    $"Durable operation {operationId} cannot be verified from {snapshot.Status}.");
            if (!string.Equals(snapshot.ReceiptHash, verificationHash, StringComparison.OrdinalIgnoreCase))
                throw new DurableOperationIntegrityException(
                    $"Durable operation {operationId} verification hash does not match its receipt.");

            var sequence = AdvancePersistedEventSequence(current.EventSequence, operationId);
            var verificationRef = ObservationRef(operationId);
            await using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    UPDATE o WITH (UPDLOCK, ROWLOCK)
                    SET Status = @Verified, EventSequence = @Sequence,
                        VerificationHash = @VerificationHash, VerificationRef = @VerificationRef,
                        WorkerVersion = @WorkerVersion, LastLeaseOwner = @LeaseOwner,
                        LastFencingToken = @FencingToken, VerifiedAt = @Now
                    FROM agent.AgentActionOperations AS o
                    INNER JOIN agent.AgentNodeExecutions AS n ON n.NodeExecutionId = o.NodeExecutionId
                    INNER JOIN agent.AgentRunAttempts AS r ON r.RunAttemptId = n.RunAttemptId
                    INNER JOIN agent.AgentJobs AS j ON j.JobId = r.JobId
                    WHERE o.OperationId = @OperationId AND o.Status = @Observed
                      AND o.OutputHash = @VerificationHash
                      AND r.RunAttemptId = @RunAttemptId AND r.Status = @Running
                      AND j.JobId = @JobId AND j.LeaseOwner = @LeaseOwner
                      AND j.FencingToken = @FencingToken AND j.LeaseExpiresAt > @Now;
                    """;
                AddLease(update, lease);
                update.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
                update.Parameters.Add(new SqlParameter("@Observed", SqlDbType.TinyInt) { Value = (byte)DurableOperationStatus.Observed });
                update.Parameters.Add(new SqlParameter("@Verified", SqlDbType.TinyInt) { Value = (byte)DurableOperationStatus.Verified });
                update.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt) { Value = (byte)RunAttemptStatus.Running });
                update.Parameters.Add(new SqlParameter("@Sequence", SqlDbType.Int) { Value = sequence });
                update.Parameters.Add(new SqlParameter("@VerificationHash", SqlDbType.Char, 64) { Value = verificationHash });
                update.Parameters.Add(new SqlParameter("@VerificationRef", SqlDbType.NVarChar, 1024) { Value = verificationRef });
                if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw LeaseRejected(lease, $"verify operation {operationId}");
            }

            await AppendEventAsync(
                connection, transaction, lease, operationId, DurableOperationStatus.Observed,
                DurableOperationStatus.Verified, sequence, "Verified", verificationHash,
                verificationRef, cancellationToken);
            return await ReloadAsync(
                connection,
                transaction,
                lease,
                operationId,
                requireWriterArtifactCompatibility: true,
                cancellationToken: cancellationToken);
        }, cancellationToken);
    }

    public Task<DurableOperationSnapshot> MarkManualRecoveryAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        string failureClass,
        string errorCode,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateOperationId(operationId);
        ValidateRequired(failureClass, FailureClassMax, nameof(failureClass));
        ValidateRequired(errorCode, ErrorCodeMax, nameof(errorCode));

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(
                connection,
                transaction,
                lease,
                requireWriterArtifactCompatibility: false,
                cancellationToken: cancellationToken);
            var current = await RequireOperationAsync(connection, transaction, lease, operationId, cancellationToken);
            var snapshot = ToSnapshot(current, requireWriterArtifactCompatibility: false);

            if (snapshot.Status == DurableOperationStatus.ManualRecovery)
            {
                if (!string.Equals(snapshot.FailureClass, failureClass, StringComparison.Ordinal) ||
                    !string.Equals(snapshot.ErrorCode, errorCode, StringComparison.Ordinal))
                    throw new DurableOperationDeterminismException(
                        $"Durable operation {operationId} already has different manual-recovery metadata.");
                return snapshot;
            }
            if (snapshot.Status != DurableOperationStatus.Dispatched)
                throw new DurableOperationIntegrityException(
                    $"Durable operation {operationId} cannot enter ManualRecovery from {snapshot.Status}.");

            var sequence = AdvancePersistedEventSequence(current.EventSequence, operationId);
            await using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                    UPDATE o WITH (UPDLOCK, ROWLOCK)
                    SET Status = @ManualRecovery, EventSequence = @Sequence,
                        FailureClass = @FailureClass, RetryDisposition = N'manual_recovery',
                        ErrorCode = @ErrorCode, WorkerVersion = @WorkerVersion,
                        LastLeaseOwner = @LeaseOwner, LastFencingToken = @FencingToken, FailedAt = @Now
                    FROM agent.AgentActionOperations AS o
                    INNER JOIN agent.AgentNodeExecutions AS n ON n.NodeExecutionId = o.NodeExecutionId
                    INNER JOIN agent.AgentRunAttempts AS r ON r.RunAttemptId = n.RunAttemptId
                    INNER JOIN agent.AgentJobs AS j ON j.JobId = r.JobId
                    WHERE o.OperationId = @OperationId AND o.Status = @Dispatched
                      AND r.RunAttemptId = @RunAttemptId AND r.Status = @Running
                      AND j.JobId = @JobId AND j.LeaseOwner = @LeaseOwner
                      AND j.FencingToken = @FencingToken AND j.LeaseExpiresAt > @Now;
                    """;
                AddLease(update, lease);
                update.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
                update.Parameters.Add(new SqlParameter("@Dispatched", SqlDbType.TinyInt) { Value = (byte)DurableOperationStatus.Dispatched });
                update.Parameters.Add(new SqlParameter("@ManualRecovery", SqlDbType.TinyInt) { Value = (byte)DurableOperationStatus.ManualRecovery });
                update.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt) { Value = (byte)RunAttemptStatus.Running });
                update.Parameters.Add(new SqlParameter("@Sequence", SqlDbType.Int) { Value = sequence });
                update.Parameters.Add(new SqlParameter("@FailureClass", SqlDbType.NVarChar, FailureClassMax) { Value = failureClass });
                update.Parameters.Add(new SqlParameter("@ErrorCode", SqlDbType.NVarChar, ErrorCodeMax) { Value = errorCode });
                if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw LeaseRejected(lease, $"mark operation {operationId} for manual recovery");
            }

            await AppendEventAsync(
                connection, transaction, lease, operationId, DurableOperationStatus.Dispatched,
                DurableOperationStatus.ManualRecovery, sequence, "ManualRecovery", null, null, cancellationToken);
            return await ReloadAsync(
                connection,
                transaction,
                lease,
                operationId,
                requireWriterArtifactCompatibility: false,
                cancellationToken: cancellationToken);
        }, cancellationToken);
    }


    private static async Task<PersistedCommandApproval?> LoadCommandApprovalForDispatchAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        PersistedOperation operation,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            EXEC agent.LoadAgentCommandApprovalForDispatch
                @JobId = @JobId,
                @RunId = @RunId,
                @RunAttemptId = @RunAttemptId,
                @NodeExecutionId = @NodeExecutionId,
                @OperationId = @OperationId,
                @LeaseOwner = @LeaseOwner,
                @FencingToken = @FencingToken;
            """;
        AddLease(command, lease);
        command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier)
        {
            Value = operation.NodeExecutionId
        });
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
        {
            Value = operation.OperationId
        });

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return null;

            var approval = new PersistedCommandApproval(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetGuid(3),
                reader.GetGuid(4),
                reader.GetGuid(5),
                (DurableCommandApprovalStatus)reader.GetByte(6),
                reader.GetInt16(7),
                reader.GetInt16(8),
                reader.GetString(9),
                reader.GetInt16(10),
                reader.GetString(11),
                reader.GetInt16(12),
                reader.GetString(13),
                reader.GetInt16(14),
                reader.GetString(15),
                reader.GetInt16(16),
                reader.GetString(17),
                reader.GetInt16(18),
                reader.GetString(19),
                reader.GetInt16(20),
                reader.GetString(21),
                reader.GetString(22),
                reader.GetDateTimeOffset(23),
                reader.GetDateTimeOffset(24),
                reader.GetDateTimeOffset(25));
            if (await reader.ReadAsync(cancellationToken))
                throw ApprovalRejected(operation.OperationId, "resolved more than one approval request");
            return approval;
        }
        catch (SqlException exception) when (exception.Number is >= 51240 and <= 51242)
        {
            throw new DurableOperationIntegrityException(
                $"Durable command approval for operation {operation.OperationId} could not be loaded under the active dispatch lease.",
                exception);
        }
    }

    private static async Task AssertNoCommandApprovalForDispatchAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        PersistedOperation operation,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            EXEC agent.AssertNoAgentCommandApprovalForDispatch
                @JobId = @JobId,
                @RunId = @RunId,
                @RunAttemptId = @RunAttemptId,
                @NodeExecutionId = @NodeExecutionId,
                @OperationId = @OperationId,
                @LeaseOwner = @LeaseOwner,
                @FencingToken = @FencingToken;
            """;
        AddLease(command, lease);
        command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier)
        {
            Value = operation.NodeExecutionId
        });
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
        {
            Value = operation.OperationId
        });

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException exception) when (exception.Number is >= 51243 and <= 51246)
        {
            throw new DurableOperationIntegrityException(
                $"Durable operation {operation.OperationId} could not prove that no command approval is required.",
                exception);
        }
    }

    private static void EnsureApprovalMatches(
        PersistedCommandApproval approval,
        PersistedOperation operation,
        AgentJournalExecutionLease lease,
        DurableCommandApprovalProof proof)
    {
        if (!Enum.IsDefined(approval.Status))
            throw ApprovalRejected(operation.OperationId, "contains an unknown status");
        if (approval.Status != DurableCommandApprovalStatus.Granted)
            throw ApprovalRejected(operation.OperationId, "is not Granted");
        if (approval.SqlNow >= approval.ExpiresAt)
            throw ApprovalRejected(operation.OperationId, "is expired");
        if (approval.ApprovalId != proof.ApprovalId)
            throw ApprovalRejected(operation.OperationId, "does not match the supplied approval identity");
        if (approval.JobId != lease.JobId ||
            approval.RunId != lease.RunId ||
            approval.RunAttemptId != lease.RunAttemptId ||
            approval.NodeExecutionId != operation.NodeExecutionId ||
            approval.OperationId != operation.OperationId)
        {
            throw ApprovalRejected(operation.OperationId, "does not match the current execution chain");
        }

        var binding = proof.Binding;
        if (approval.RequestSchemaVersion != binding.RequestSchemaVersion ||
            approval.CommandFingerprintSchemaVersion != binding.CommandFingerprintSchemaVersion ||
            !string.Equals(approval.CommandFingerprintSha256, binding.CommandFingerprintSha256, StringComparison.Ordinal) ||
            approval.WorkspaceFingerprintSchemaVersion != binding.WorkspaceFingerprintSchemaVersion ||
            !string.Equals(approval.WorkspaceFingerprintSha256, binding.WorkspaceFingerprintSha256, StringComparison.Ordinal) ||
            approval.HardPolicySchemaVersion != binding.HardPolicySchemaVersion ||
            !string.Equals(approval.HardPolicySha256, binding.HardPolicySha256, StringComparison.Ordinal) ||
            approval.AuthorizationPolicySchemaVersion != binding.AuthorizationPolicySchemaVersion ||
            !string.Equals(approval.AuthorizationPolicySha256, binding.AuthorizationPolicySha256, StringComparison.Ordinal) ||
            approval.ExecutionEnvironmentSchemaVersion != binding.ExecutionEnvironmentSchemaVersion ||
            !string.Equals(approval.ExecutionEnvironmentSha256, binding.ExecutionEnvironmentSha256, StringComparison.Ordinal) ||
            approval.TargetEnvironmentSchemaVersion != binding.TargetEnvironmentSchemaVersion ||
            !string.Equals(approval.TargetEnvironmentSha256, binding.TargetEnvironmentSha256, StringComparison.Ordinal) ||
            approval.ToolArtifactSchemaVersion != binding.ToolArtifactSchemaVersion ||
            !string.Equals(approval.ToolArtifactSha256, binding.ToolArtifactSha256, StringComparison.Ordinal) ||
            !string.Equals(approval.OperationInputHash, binding.OperationInputHash, StringComparison.Ordinal))
        {
            throw ApprovalRejected(operation.OperationId, "does not match the supplied exact binding");
        }

        if (!string.Equals(approval.OperationInputHash, operation.InputHash, StringComparison.Ordinal))
            throw ApprovalRejected(operation.OperationId, "does not match the frozen operation input");

        var commandContract = GetCommandExecutionContract(operation);
        if (!string.Equals(operation.ActionType, CommandActionType, StringComparison.Ordinal) ||
            !DurableCommandExecutionContractProtocol.IsCurrent(commandContract, operation.HandlerVersion) ||
            commandContract!.EnvironmentSchemaVersion != approval.ExecutionEnvironmentSchemaVersion ||
            !string.Equals(commandContract.EnvironmentSha256, approval.ExecutionEnvironmentSha256, StringComparison.Ordinal) ||
            commandContract.TargetEnvironmentSchemaVersion != approval.TargetEnvironmentSchemaVersion ||
            !string.Equals(commandContract.TargetEnvironmentSha256, approval.TargetEnvironmentSha256, StringComparison.Ordinal) ||
            commandContract.ToolArtifactSchemaVersion != approval.ToolArtifactSchemaVersion ||
            !string.Equals(commandContract.ToolArtifactSha256, approval.ToolArtifactSha256, StringComparison.Ordinal))
        {
            throw ApprovalRejected(operation.OperationId, "does not match the frozen command execution identities");
        }
    }

    private static async Task ConsumeApprovalAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        PersistedOperation operation,
        PersistedCommandApproval approval,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            EXEC agent.ConsumeAgentCommandApprovalForDispatch
                @ApprovalId = @ApprovalId,
                @JobId = @JobId,
                @RunId = @RunId,
                @RunAttemptId = @RunAttemptId,
                @NodeExecutionId = @NodeExecutionId,
                @OperationId = @OperationId,
                @ExpectedStatus = @ExpectedStatus,
                @ExpectedUpdatedAt = @ExpectedUpdatedAt,
                @LeaseOwner = @LeaseOwner,
                @FencingToken = @FencingToken,
                @WorkerVersion = @WorkerVersion;
            """;
        AddLease(command, lease);
        command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier)
        {
            Value = approval.ApprovalId
        });
        command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier)
        {
            Value = operation.NodeExecutionId
        });
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
        {
            Value = operation.OperationId
        });
        command.Parameters.Add(new SqlParameter("@ExpectedStatus", SqlDbType.TinyInt)
        {
            Value = (byte)DurableCommandApprovalStatus.Granted
        });
        command.Parameters.Add(new SqlParameter("@ExpectedUpdatedAt", SqlDbType.DateTimeOffset)
        {
            Value = approval.UpdatedAt
        });

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) ||
                reader.GetGuid(0) != approval.ApprovalId ||
                reader.GetGuid(1) != operation.OperationId ||
                reader.GetByte(2) != (byte)DurableCommandApprovalStatus.Consumed ||
                reader.IsDBNull(3) ||
                reader.IsDBNull(4) ||
                reader.GetBoolean(5) ||
                await reader.ReadAsync(cancellationToken))
            {
                throw ApprovalRejected(operation.OperationId, "did not return one exact consumed transition");
            }
        }
        catch (SqlException exception) when (exception.Number is >= 51230 and <= 51235)
        {
            throw new DurableOperationIntegrityException(
                $"Durable command approval for operation {operation.OperationId} could not be consumed exactly once.",
                exception);
        }
    }

    private static DurableOperationIntegrityException ApprovalRejected(Guid operationId, string problem) =>
        new($"Durable command approval for operation {operationId} {problem}.");

    private async Task ValidateLeaseAndAttemptAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        bool requireWriterArtifactCompatibility,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            SELECT r.WriterArtifactSchemaVersion, r.WriterArtifactSha256
            FROM agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentJobs))
            INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                ON r.JobId = j.JobId
            WHERE j.JobId = @JobId
              AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken
              AND j.LeaseExpiresAt > @Now
              AND r.RunAttemptId = @RunAttemptId
              AND r.RunId = @RunId
              AND r.AttemptNo = @AttemptNo
              AND r.Status = @Running;
            """;
        AddLease(command, lease);
        command.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt)
        {
            Value = (byte)RunAttemptStatus.Running
        });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw LeaseRejected(lease, "access the durable operation journal");

        EnsureRunAttemptWriterArtifactCompatibility(
            reader.IsDBNull(0) ? null : reader.GetInt16(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            requireWriterArtifactCompatibility);
    }

    private void EnsureRunAttemptWriterArtifactCompatibility(
        short? writerArtifactSchemaVersion,
        string? writerArtifactSha256,
        bool requireWriterArtifactCompatibility)
    {
        if (writerArtifactSchemaVersion is not short schemaVersion ||
            writerArtifactSha256 is not string sha256 ||
            !AgentWriterArtifactIdentityProtocol.IsValid(
                new AgentWriterArtifactIdentity(schemaVersion, sha256)))
        {
            throw new DurableOperationIntegrityException(
                "Run attempt contains invalid immutable writer-artifact provenance.");
        }

        if (!requireWriterArtifactCompatibility)
            return;

        var source = new AgentWriterArtifactIdentity(schemaVersion, sha256);
        var decision = _writerArtifactCompatibilityPolicy.Evaluate(
            new CompatibilityEvaluationContext(
                source,
                _writerArtifactIdentity,
                AgentWriterArtifactPhase.RunAttempt,
                _timeProvider.GetUtcNow()));
        if (!decision.IsCompatible)
        {
            throw new DurableOperationIntegrityException(
                $"Run attempt writer-artifact compatibility was denied: {decision.Code}.");
        }
    }

    private static async Task<PersistedNode?> LoadNodeByLogicalKeyAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid runAttemptId,
        string nodeKeyHash,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = NodeSelect + """
            FROM agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK)
            WHERE n.RunAttemptId = @RunAttemptId AND n.NodeKeyHash = @NodeKeyHash;
            """;
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = runAttemptId });
        command.Parameters.Add(new SqlParameter("@NodeKeyHash", SqlDbType.Char, 64) { Value = nodeKeyHash });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadNode(reader) : null;
    }

    private static async Task<PersistedNode?> LoadNodeByIdAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid nodeExecutionId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = NodeSelect + """
            FROM agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK)
            WHERE n.NodeExecutionId = @NodeExecutionId;
            """;
        command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier) { Value = nodeExecutionId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadNode(reader) : null;
    }

    private static async Task InsertNodeAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        DurableOperationDefinition definition,
        string nodeKeyHash,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            INSERT agent.AgentNodeExecutions
            (
                NodeExecutionId, RunAttemptId, NodeKey, NodeKeyHash, NodeType, NodeAttemptNo,
                Status, InputHash, InputRef, OutputHash, OutputRef, HandlerVersion, SchemaVersion,
                LastFencingToken, PreparedAt, StartedAt, VerifiedAt, FailedAt
            )
            SELECT @NodeExecutionId, r.RunAttemptId, @NodeKey, @NodeKeyHash, @NodeType, 1,
                   @Prepared, @InputHash, NULL, NULL, NULL, @HandlerVersion, @SchemaVersion,
                   @FencingToken, @Now, NULL, NULL, NULL
            FROM agent.AgentJobs AS j
            INNER JOIN agent.AgentRunAttempts AS r ON r.JobId = j.JobId
            WHERE j.JobId = @JobId AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken AND j.LeaseExpiresAt > @Now
              AND r.RunAttemptId = @RunAttemptId AND r.RunId = @RunId
              AND r.AttemptNo = @AttemptNo AND r.Status = @Running;
            """;
        AddLease(command, lease);
        command.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt) { Value = (byte)RunAttemptStatus.Running });
        command.Parameters.Add(new SqlParameter("@Prepared", SqlDbType.TinyInt) { Value = (byte)NodeExecutionStatus.Prepared });
        command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier) { Value = definition.NodeExecutionId });
        command.Parameters.Add(new SqlParameter("@NodeKey", SqlDbType.NVarChar, IdentityMax) { Value = definition.NodeKey });
        command.Parameters.Add(new SqlParameter("@NodeKeyHash", SqlDbType.Char, 64) { Value = nodeKeyHash });
        command.Parameters.Add(new SqlParameter("@NodeType", SqlDbType.NVarChar, TypeMax) { Value = definition.NodeType });
        command.Parameters.Add(new SqlParameter("@InputHash", SqlDbType.Char, 64) { Value = definition.NodeInputHash });
        command.Parameters.Add(new SqlParameter("@HandlerVersion", SqlDbType.NVarChar, VersionMax) { Value = definition.NodeHandlerVersion });
        command.Parameters.Add(new SqlParameter("@SchemaVersion", SqlDbType.SmallInt) { Value = definition.NodeSchemaVersion });
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw LeaseRejected(lease, $"prepare durable operation node {definition.NodeExecutionId}");
    }

    private async Task InsertOperationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        DurableOperationDefinition definition,
        string actionKeyHash,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            INSERT agent.AgentActionOperations
            (
                OperationId, NodeExecutionId, ActionKey, ActionKeyHash, ActionType, Status,
                ReplayClass, InputHash, InputRef, DispatchCount, EventSequence, ExternalIdentity,
                OutputHash, OutputRef, VerificationHash, VerificationRef, FailureClass,
                RetryDisposition, ErrorCode, ErrorRef, WorkerVersion, HandlerVersion, SchemaVersion,
                ExpectedReceiptSchemaVersion, PreparedWriterArtifactSchemaVersion,
                PreparedWriterArtifactSha256, DispatchWriterArtifactSchemaVersion,
                DispatchWriterArtifactSha256, CommandExecutionContractSchemaVersion,
                CommandEnvironmentSchemaVersion, CommandEnvironmentSha256, CommandExecutionBackend,
                CommandEnvironmentDescriptorContractId, CommandBackendContractId,
                CommandLifecycleContractId, CommandCaptureContractId, CommandRoutingContractId,
                CommandToolContractId, CommandTargetEnvironmentSchemaVersion,
                CommandTargetEnvironmentDescriptorContractId, CommandTargetEnvironmentSha256,
                CommandToolArtifactSchemaVersion, CommandToolArtifactSha256,
                LastLeaseOwner, LastFencingToken, PreparedAt, DispatchedAt,
                ObservedAt, VerifiedAt, FailedAt
            )
            SELECT @OperationId, n.NodeExecutionId, @ActionKey, @ActionKeyHash, @ActionType, @Prepared,
                   @ReplayClass, @InputHash, NULL, 0, 1, NULL,
                   NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL,
                   @WorkerVersion, @HandlerVersion, @SchemaVersion, @ExpectedReceiptSchemaVersion,
                   @PreparedWriterArtifactSchemaVersion, @PreparedWriterArtifactSha256, NULL, NULL,
                   @CommandExecutionContractSchemaVersion, @CommandEnvironmentSchemaVersion,
                   @CommandEnvironmentSha256, @CommandExecutionBackend,
                   @CommandEnvironmentDescriptorContractId, @CommandBackendContractId,
                   @CommandLifecycleContractId, @CommandCaptureContractId, @CommandRoutingContractId,
                   @CommandToolContractId, @CommandTargetEnvironmentSchemaVersion,
                   @CommandTargetEnvironmentDescriptorContractId, @CommandTargetEnvironmentSha256,
                   @CommandToolArtifactSchemaVersion, @CommandToolArtifactSha256,
                   @LeaseOwner, @FencingToken, @Now, NULL, NULL, NULL, NULL
            FROM agent.AgentNodeExecutions AS n
            INNER JOIN agent.AgentRunAttempts AS r ON r.RunAttemptId = n.RunAttemptId
            INNER JOIN agent.AgentJobs AS j ON j.JobId = r.JobId
            WHERE n.NodeExecutionId = @NodeExecutionId
              AND r.RunAttemptId = @RunAttemptId AND r.RunId = @RunId
              AND r.AttemptNo = @AttemptNo AND r.Status = @Running
              AND j.JobId = @JobId AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken AND j.LeaseExpiresAt > @Now;
            """;
        AddLease(command, lease);
        command.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt) { Value = (byte)RunAttemptStatus.Running });
        command.Parameters.Add(new SqlParameter("@Prepared", SqlDbType.TinyInt) { Value = (byte)DurableOperationStatus.Prepared });
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = definition.OperationId });
        command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier) { Value = definition.NodeExecutionId });
        command.Parameters.Add(new SqlParameter("@ActionKey", SqlDbType.NVarChar, IdentityMax) { Value = definition.ActionKey });
        command.Parameters.Add(new SqlParameter("@ActionKeyHash", SqlDbType.Char, 64) { Value = actionKeyHash });
        command.Parameters.Add(new SqlParameter("@ActionType", SqlDbType.NVarChar, TypeMax) { Value = definition.ActionType });
        command.Parameters.Add(new SqlParameter("@ReplayClass", SqlDbType.TinyInt) { Value = (byte)definition.ReplayClass });
        command.Parameters.Add(new SqlParameter("@InputHash", SqlDbType.Char, 64) { Value = definition.InputHash });
        command.Parameters.Add(new SqlParameter("@HandlerVersion", SqlDbType.NVarChar, VersionMax) { Value = definition.HandlerVersion });
        command.Parameters.Add(new SqlParameter("@SchemaVersion", SqlDbType.SmallInt) { Value = definition.OperationSchemaVersion });
        command.Parameters.Add(new SqlParameter("@ExpectedReceiptSchemaVersion", SqlDbType.SmallInt)
        {
            Value = definition.ReceiptSchemaVersion
        });
        AddWriterArtifactIdentity(command, "Prepared", _writerArtifactIdentity);
        AddCommandExecutionContract(command, definition.CommandExecutionContract);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw LeaseRejected(lease, $"prepare durable operation operation {definition.OperationId}");
    }

    private static async Task<PersistedOperation?> LoadOperationByLogicalKeyAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid runAttemptId,
        string nodeKeyHash,
        string actionKeyHash,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = OperationSelect + """
            FROM agent.AgentActionOperations AS o WITH (UPDLOCK, HOLDLOCK)
            INNER JOIN agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK)
                ON n.NodeExecutionId = o.NodeExecutionId
            LEFT JOIN agent.AgentActionObservations AS a
                ON a.OperationId = o.OperationId AND a.ObservationSequence = 1
            WHERE n.RunAttemptId = @RunAttemptId
              AND n.NodeKeyHash = @NodeKeyHash
              AND o.ActionKeyHash = @ActionKeyHash;
            """;
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = runAttemptId });
        command.Parameters.Add(new SqlParameter("@NodeKeyHash", SqlDbType.Char, 64) { Value = nodeKeyHash });
        command.Parameters.Add(new SqlParameter("@ActionKeyHash", SqlDbType.Char, 64) { Value = actionKeyHash });
        return await LoadOperationAsync(command, cancellationToken);
    }

    private static async Task<PersistedOperation?> LoadOperationByIdAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = OperationSelect + """
            FROM agent.AgentActionOperations AS o WITH (UPDLOCK, HOLDLOCK)
            INNER JOIN agent.AgentNodeExecutions AS n WITH (UPDLOCK, HOLDLOCK)
                ON n.NodeExecutionId = o.NodeExecutionId
            LEFT JOIN agent.AgentActionObservations AS a
                ON a.OperationId = o.OperationId AND a.ObservationSequence = 1
            WHERE o.OperationId = @OperationId;
            """;
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
        return await LoadOperationAsync(command, cancellationToken);
    }

    private static async Task<PersistedOperation?> LoadOperationAsync(
        SqlCommand command,
        CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadOperation(reader) : null;
    }

    private static async Task<PersistedOperation> RequireOperationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        var operation = await LoadOperationByIdAsync(connection, transaction, operationId, cancellationToken)
            ?? throw new DurableOperationIntegrityException($"Durable operation {operationId} does not exist.");
        if (operation.RunAttemptId != lease.RunAttemptId)
            throw new DurableOperationIntegrityException(
                $"Durable operation {operationId} does not belong to run attempt {lease.RunAttemptId}.");
        return operation;
    }

    private async Task<DurableOperationSnapshot> ReloadAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        Guid operationId,
        bool requireWriterArtifactCompatibility = true,
        CancellationToken cancellationToken = default)
    {
        var operation = await RequireOperationAsync(connection, transaction, lease, operationId, cancellationToken);
        return ToSnapshot(operation, requireWriterArtifactCompatibility);
    }

    private static async Task AppendEventAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        Guid operationId,
        DurableOperationStatus? fromStatus,
        DurableOperationStatus toStatus,
        int sequence,
        string eventType,
        string? payloadHash,
        string? payloadRef,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            INSERT agent.AgentActionOperationEvents
            (
                JobId, RunAttemptId, NodeExecutionId, OperationId, OperationSequence,
                EventType, FromStatus, ToStatus, PublicSummary, PayloadHash, PayloadRef,
                WorkerId, WorkerVersion, FencingToken, CreatedAt
            )
            SELECT j.JobId, r.RunAttemptId, n.NodeExecutionId, o.OperationId, @Sequence,
                   @EventType, @FromStatus, @ToStatus, NULL, @PayloadHash, @PayloadRef,
                   @LeaseOwner, @WorkerVersion, @FencingToken, @Now
            FROM agent.AgentActionOperations AS o
            INNER JOIN agent.AgentNodeExecutions AS n ON n.NodeExecutionId = o.NodeExecutionId
            INNER JOIN agent.AgentRunAttempts AS r ON r.RunAttemptId = n.RunAttemptId
            INNER JOIN agent.AgentJobs AS j ON j.JobId = r.JobId
            WHERE o.OperationId = @OperationId
              AND o.Status = @ToStatus AND o.EventSequence = @Sequence
              AND r.RunAttemptId = @RunAttemptId AND r.RunId = @RunId
              AND r.AttemptNo = @AttemptNo AND r.Status = @Running
              AND j.JobId = @JobId AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken AND j.LeaseExpiresAt > @Now;
            """;
        AddLease(command, lease);
        command.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt) { Value = (byte)RunAttemptStatus.Running });
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
        command.Parameters.Add(new SqlParameter("@Sequence", SqlDbType.Int) { Value = sequence });
        command.Parameters.Add(new SqlParameter("@EventType", SqlDbType.NVarChar, TypeMax) { Value = eventType });
        command.Parameters.Add(new SqlParameter("@FromStatus", SqlDbType.TinyInt)
        {
            Value = fromStatus is null ? DBNull.Value : (byte)fromStatus.Value
        });
        command.Parameters.Add(new SqlParameter("@ToStatus", SqlDbType.TinyInt) { Value = (byte)toStatus });
        command.Parameters.Add(new SqlParameter("@PayloadHash", SqlDbType.Char, 64)
        {
            Value = payloadHash is null ? DBNull.Value : payloadHash
        });
        command.Parameters.Add(new SqlParameter("@PayloadRef", SqlDbType.NVarChar, IdentityMax)
        {
            Value = payloadRef is null ? DBNull.Value : payloadRef
        });
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw LeaseRejected(lease, $"append event {sequence} for durable operation operation {operationId}");
    }

    private Task<T> ExecuteSerializableAsync<T>(
        Func<SqlConnection, SqlTransaction, Task<T>> action,
        CancellationToken cancellationToken) =>
        SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.CommandOperationStore,
            async retryCancellationToken =>
            {
                await using var connection = new SqlConnection(_connectionString);
                await connection.OpenAsync(retryCancellationToken);
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
                    IsolationLevel.Serializable, retryCancellationToken);
                try
                {
                    var result = await action(connection, transaction);
                    await transaction.CommitAsync(retryCancellationToken);
                    return result;
                }
                catch (SqlException exception) when (exception.Number is 2601 or 2627)
                {
                    await TryRollbackAsync(transaction);
                    throw new DurableOperationIntegrityException(
                        "SQL Server rejected a durable operation logical identity, receipt, or event collision.",
                        exception);
                }
                catch
                {
                    await TryRollbackAsync(transaction);
                    throw;
                }
            },
            cancellationToken);

    private static async Task TryRollbackAsync(SqlTransaction transaction)
    {
        try
        {
            if (transaction.Connection is not null)
                await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            // SQL Server may already have rolled the transaction back.
        }
        catch (SqlException)
        {
            // Preserve the original persistence exception.
        }
    }

    private static void EnsureNodeContract(PersistedNode node, DurableOperationDefinition definition)
    {
        if (node.NodeExecutionId != definition.NodeExecutionId)
            throw new DurableOperationDeterminismException(
                $"Durable operation node '{definition.NodeKey}' is frozen with another NodeExecutionId.");
        if (!string.Equals(node.NodeType, definition.NodeType, StringComparison.Ordinal) ||
            !string.Equals(node.InputHash, definition.NodeInputHash, StringComparison.Ordinal) ||
            !string.Equals(node.HandlerVersion, definition.NodeHandlerVersion, StringComparison.Ordinal) ||
            node.SchemaVersion != definition.NodeSchemaVersion)
        {
            throw new DurableOperationDeterminismException(
                $"Durable operation node '{definition.NodeKey}' was prepared with a different frozen contract.");
        }
    }

    private static void EnsureFrozenContract(
        PersistedOperation operation,
        DurableOperationDefinition definition)
    {
        ValidatePersistedOperation(operation);

        if (operation.OperationId != definition.OperationId ||
            operation.NodeExecutionId != definition.NodeExecutionId ||
            !string.Equals(operation.NodeKey, definition.NodeKey, StringComparison.Ordinal) ||
            !string.Equals(operation.ActionKey, definition.ActionKey, StringComparison.Ordinal) ||
            !string.Equals(operation.NodeType, definition.NodeType, StringComparison.Ordinal) ||
            !string.Equals(operation.NodeInputHash, definition.NodeInputHash, StringComparison.Ordinal) ||
            !string.Equals(operation.NodeHandlerVersion, definition.NodeHandlerVersion, StringComparison.Ordinal) ||
            operation.NodeSchemaVersion != definition.NodeSchemaVersion ||
            !string.Equals(operation.ActionType, definition.ActionType, StringComparison.Ordinal) ||
            operation.ReplayClass != definition.ReplayClass ||
            !string.Equals(operation.InputHash, definition.InputHash, StringComparison.Ordinal) ||
            !string.Equals(operation.HandlerVersion, definition.HandlerVersion, StringComparison.Ordinal) ||
            operation.SchemaVersion != definition.OperationSchemaVersion ||
            operation.ExpectedReceiptSchemaVersion != definition.ReceiptSchemaVersion ||
            !FrozenCommandExecutionContractMatches(operation, definition.CommandExecutionContract))
        {
            throw new DurableOperationDeterminismException(
                $"Durable operation {definition.OperationId} was prepared with a different frozen contract.");
        }
    }

    private static bool FrozenCommandExecutionContractMatches(
        PersistedOperation operation,
        DurableCommandExecutionContract? expected)
    {
        var persisted = GetCommandExecutionContract(operation);
        if (Equals(persisted, expected))
            return true;

        var isTerminal = operation.Status is DurableOperationStatus.Verified or
            DurableOperationStatus.Failed or DurableOperationStatus.ManualRecovery;
        return isTerminal &&
            (persisted?.SchemaVersion is DurableCommandExecutionContractProtocol.LegacySchemaVersion or
                DurableCommandExecutionContractProtocol.TargetEnvironmentSchemaVersion or
                DurableCommandExecutionContractProtocol.PreviousSchemaVersion) &&
            DurableCommandExecutionContractProtocol.IsStructurallyValid(
                persisted,
                operation.HandlerVersion);
    }

    private DurableOperationSnapshot ToSnapshot(
        PersistedOperation operation,
        bool requireWriterArtifactCompatibility = true)
    {
        ValidatePersistedOperation(operation);
        if (requireWriterArtifactCompatibility)
            EnsureWriterArtifactCompatibility(operation);
        return new DurableOperationSnapshot(
            operation.OperationId,
            operation.RunAttemptId,
            operation.NodeExecutionId,
            operation.NodeKey,
            operation.ActionKey,
            operation.InputHash,
            operation.Status,
            operation.ReplayClass,
            operation.DispatchCount,
            operation.ExternalIdentity,
            operation.ReceiptJson,
            operation.ReceiptHash,
            operation.ReceiptSchemaVersion,
            operation.FailureClass,
            operation.ErrorCode,
            operation.RetryDisposition);
    }

    internal static int AdvancePersistedEventSequence(int eventSequence, Guid operationId)
    {
        if (eventSequence == int.MaxValue)
        {
            throw new DurableOperationIntegrityException(
                $"Durable operation {operationId} cannot advance EventSequence because its capacity is exhausted.");
        }

        return checked(eventSequence + 1);
    }

    private static void ValidatePersistedOperation(PersistedOperation operation)
    {
        if (!Enum.IsDefined(operation.Status) || !Enum.IsDefined(operation.ReplayClass))
            throw Integrity(operation, "contains an unknown status or replay class");
        if (!Enum.IsDefined(operation.NodeStatus))
            throw Integrity(operation, "contains an unknown node status");
        if (operation.ExpectedReceiptSchemaVersion is null or <= 0)
            throw Integrity(operation, "does not contain a positive frozen expected receipt schema version");

        var commandExecutionContract = GetCommandExecutionContract(operation);
        if (string.Equals(operation.ActionType, CommandActionType, StringComparison.Ordinal))
        {
            if (commandExecutionContract is null)
                throw Integrity(operation, "does not contain an immutable command execution contract envelope");
            var isActive = operation.Status is DurableOperationStatus.Prepared or
                DurableOperationStatus.Dispatched or DurableOperationStatus.Observed;
            var isValid = isActive
                ? DurableCommandExecutionContractProtocol.IsCurrent(
                    commandExecutionContract,
                    operation.HandlerVersion)
                : DurableCommandExecutionContractProtocol.IsStructurallyValid(
                    commandExecutionContract,
                    operation.HandlerVersion);
            if (!isValid)
            {
                throw Integrity(
                    operation,
                    isActive
                        ? "contains a non-current command execution contract envelope"
                        : "contains an invalid historical command execution contract envelope");
            }
        }
        else if (commandExecutionContract is not null)
        {
            throw Integrity(operation, "contains an unexpected command execution contract envelope");
        }

        ValidatePersistedHash(operation, operation.NodeKeyHash, nameof(operation.NodeKeyHash));
        ValidatePersistedHash(operation, operation.NodeInputHash, nameof(operation.NodeInputHash));
        ValidatePersistedHash(operation, operation.ActionKeyHash, nameof(operation.ActionKeyHash));
        ValidatePersistedHash(operation, operation.InputHash, nameof(operation.InputHash));
        if (!string.Equals(Hash(operation.NodeKey), operation.NodeKeyHash, StringComparison.Ordinal))
            throw Integrity(operation, "has a NodeKeyHash that does not match NodeKey");
        if (!string.Equals(Hash(operation.ActionKey), operation.ActionKeyHash, StringComparison.Ordinal))
            throw Integrity(operation, "has an ActionKeyHash that does not match ActionKey");

        if (operation.DispatchCount is < 0 or > 1 || operation.EventSequence <= 0)
            throw Integrity(operation, "contains an invalid dispatch count or event sequence");

        ValidatePersistedWriterArtifactIdentity(
            operation,
            operation.PreparedWriterArtifactSchemaVersion,
            operation.PreparedWriterArtifactSha256,
            "prepare",
            required: true);
        ValidatePersistedWriterArtifactIdentity(
            operation,
            operation.DispatchWriterArtifactSchemaVersion,
            operation.DispatchWriterArtifactSha256,
            "dispatch",
            required: operation.DispatchCount == 1);
        ValidatePersistedWriterArtifactIdentity(
            operation,
            operation.ObservationWriterArtifactSchemaVersion,
            operation.ObservationWriterArtifactSha256,
            "observation",
            required: operation.ObservationId is not null);

        if (operation.Status == DurableOperationStatus.Prepared)
        {
            if (operation.DispatchCount != 0 || operation.ExternalIdentity is not null || operation.ObservationId is not null)
                throw Integrity(operation, "contains dispatched or observed data while Prepared");
        }
        else
        {
            if (operation.DispatchCount != 1 || string.IsNullOrWhiteSpace(operation.ExternalIdentity))
                throw Integrity(operation, "does not contain its single frozen dispatch identity");
        }

        var shouldHaveReceipt = operation.Status is DurableOperationStatus.Observed or DurableOperationStatus.Verified;
        if (!shouldHaveReceipt)
        {
            if (operation.ObservationId is not null || operation.ReceiptJson is not null ||
                operation.ReceiptHash is not null || operation.ReceiptSchemaVersion is not null ||
                operation.OutputHash is not null || operation.OutputRef is not null)
                throw Integrity(operation, $"contains a receipt while {operation.Status}");
        }
        else
        {
            if (operation.ObservationId is null || operation.ObservationSequence != ReceiptSequence ||
                !string.Equals(operation.ObservationType, GetObservationType(operation.ActionType), StringComparison.Ordinal) ||
                operation.ReceiptSchemaVersion is null or <= 0 || operation.ReceiptHash is null)
                throw Integrity(operation, "does not contain a valid immutable receipt row");
            if (operation.ReceiptStorageBytes is null or < 0 ||
                operation.ReceiptStorageBytes > DurableOperationPayloadLimits.MaximumReceiptStorageBytes)
                throw Integrity(operation, "contains an oversized immutable receipt");
            if (operation.ReceiptJson is null)
                throw Integrity(operation, "contains an unreadable immutable receipt");
            ValidatePersistedHash(operation, operation.ReceiptHash, nameof(operation.ReceiptHash));
            if (!string.Equals(Hash(operation.ReceiptJson), operation.ReceiptHash, StringComparison.Ordinal))
                throw Integrity(operation, "contains receipt bytes that do not match ReceiptHash");
            if (!string.Equals(operation.OutputHash, operation.ReceiptHash, StringComparison.Ordinal) ||
                !string.Equals(operation.OutputRef, ObservationRef(operation.OperationId), StringComparison.Ordinal))
                throw Integrity(operation, "contains operation output metadata that does not match its receipt");
        }

        if (operation.Status == DurableOperationStatus.Verified)
        {
            ValidatePersistedHash(operation, operation.VerificationHash, nameof(operation.VerificationHash));
            if (!string.Equals(operation.VerificationHash, operation.ReceiptHash, StringComparison.Ordinal) ||
                !string.Equals(operation.VerificationRef, ObservationRef(operation.OperationId), StringComparison.Ordinal))
                throw Integrity(operation, "contains verification metadata that does not match its receipt");
        }
        else if (operation.VerificationHash is not null || operation.VerificationRef is not null)
        {
            throw Integrity(operation, $"contains verification metadata while {operation.Status}");
        }

        if (operation.Status == DurableOperationStatus.ManualRecovery)
        {
            if (string.IsNullOrWhiteSpace(operation.FailureClass) ||
                string.IsNullOrWhiteSpace(operation.ErrorCode) ||
                !string.Equals(operation.RetryDisposition, "manual_recovery", StringComparison.Ordinal))
                throw Integrity(operation, "does not contain complete manual-recovery metadata");
        }
    }

    private static DurableCommandExecutionContract? GetCommandExecutionContract(
        PersistedOperation operation)
    {
        var hasAnyField =
            operation.CommandExecutionContractSchemaVersion is not null ||
            operation.CommandEnvironmentSchemaVersion is not null ||
            operation.CommandEnvironmentSha256 is not null ||
            operation.CommandExecutionBackend is not null ||
            operation.CommandEnvironmentDescriptorContractId is not null ||
            operation.CommandBackendContractId is not null ||
            operation.CommandLifecycleContractId is not null ||
            operation.CommandCaptureContractId is not null ||
            operation.CommandRoutingContractId is not null ||
            operation.CommandToolContractId is not null ||
            operation.CommandTargetEnvironmentSchemaVersion is not null ||
            operation.CommandTargetEnvironmentDescriptorContractId is not null ||
            operation.CommandTargetEnvironmentSha256 is not null ||
            operation.CommandToolArtifactSchemaVersion is not null ||
            operation.CommandToolArtifactSha256 is not null;
        if (!hasAnyField)
            return null;

        var isComplete =
            operation.CommandExecutionContractSchemaVersion is not null &&
            operation.CommandEnvironmentSchemaVersion is not null &&
            operation.CommandEnvironmentSha256 is not null &&
            operation.CommandExecutionBackend is not null &&
            operation.CommandEnvironmentDescriptorContractId is not null &&
            operation.CommandBackendContractId is not null &&
            operation.CommandLifecycleContractId is not null &&
            operation.CommandCaptureContractId is not null &&
            operation.CommandRoutingContractId is not null &&
            operation.CommandToolContractId is not null &&
            ((operation.CommandTargetEnvironmentSchemaVersion is null &&
              operation.CommandTargetEnvironmentDescriptorContractId is null &&
              operation.CommandTargetEnvironmentSha256 is null) ||
             (operation.CommandTargetEnvironmentSchemaVersion is not null &&
              operation.CommandTargetEnvironmentDescriptorContractId is not null &&
              operation.CommandTargetEnvironmentSha256 is not null)) &&
            ((operation.CommandToolArtifactSchemaVersion is null &&
              operation.CommandToolArtifactSha256 is null) ||
             (operation.CommandToolArtifactSchemaVersion is not null &&
              operation.CommandToolArtifactSha256 is not null));
        if (!isComplete)
            throw Integrity(operation, "contains a partial command execution contract envelope");

        return new DurableCommandExecutionContract(
            operation.CommandExecutionContractSchemaVersion.GetValueOrDefault(),
            operation.CommandEnvironmentSchemaVersion.GetValueOrDefault(),
            operation.CommandEnvironmentSha256!,
            operation.CommandExecutionBackend!,
            operation.CommandEnvironmentDescriptorContractId!,
            operation.CommandBackendContractId!,
            operation.CommandLifecycleContractId!,
            operation.CommandCaptureContractId!,
            operation.CommandRoutingContractId!,
            operation.CommandToolContractId!,
            operation.CommandTargetEnvironmentSchemaVersion,
            operation.CommandTargetEnvironmentDescriptorContractId,
            operation.CommandTargetEnvironmentSha256,
            operation.CommandToolArtifactSchemaVersion,
            operation.CommandToolArtifactSha256);
    }

    private void EnsureWriterArtifactCompatibility(PersistedOperation operation)
    {
        EnsureWriterArtifactCompatibility(
            operation,
            operation.PreparedWriterArtifactSchemaVersion,
            operation.PreparedWriterArtifactSha256,
            "prepare");
        if (operation.DispatchCount == 1)
        {
            EnsureWriterArtifactCompatibility(
                operation,
                operation.DispatchWriterArtifactSchemaVersion,
                operation.DispatchWriterArtifactSha256,
                "dispatch");
        }
        if (operation.ObservationId is not null)
        {
            EnsureWriterArtifactCompatibility(
                operation,
                operation.ObservationWriterArtifactSchemaVersion,
                operation.ObservationWriterArtifactSha256,
                "observation");
        }
    }

    private void EnsureWriterArtifactCompatibility(
        PersistedOperation operation,
        short? schemaVersion,
        string? sha256,
        string phase)
    {
        var source = new AgentWriterArtifactIdentity(schemaVersion!.Value, sha256!);
        var artifactPhase = phase switch
        {
            "prepare" => AgentWriterArtifactPhase.Prepare,
            "dispatch" => AgentWriterArtifactPhase.Dispatch,
            "observation" => AgentWriterArtifactPhase.Observation,
            _ => throw new InvalidOperationException("Unknown durable writer-artifact phase.")
        };
        var decision = _writerArtifactCompatibilityPolicy.Evaluate(
            new CompatibilityEvaluationContext(
                source,
                _writerArtifactIdentity,
                artifactPhase,
                _timeProvider.GetUtcNow()));
        if (!decision.IsCompatible)
        {
            throw Integrity(
                operation,
                $"has {phase} writer-artifact compatibility denied by {decision.Code}");
        }
    }

    private static void ValidatePersistedWriterArtifactIdentity(
        PersistedOperation operation,
        short? schemaVersion,
        string? sha256,
        string phase,
        bool required)
    {
        if (schemaVersion is null && sha256 is null)
        {
            if (required)
                throw Integrity(operation, $"does not contain immutable {phase} writer-artifact provenance");
            return;
        }

        if (schemaVersion is null || sha256 is null ||
            !AgentWriterArtifactIdentityProtocol.IsValid(
                new AgentWriterArtifactIdentity(schemaVersion.Value, sha256)))
        {
            throw Integrity(operation, $"contains invalid immutable {phase} writer-artifact provenance");
        }

        if (!required)
            throw Integrity(operation, $"contains unexpected immutable {phase} writer-artifact provenance");
    }

    private static void EnsureSameReceipt(
        DurableOperationSnapshot snapshot,
        string receiptJson,
        string receiptHash,
        short receiptSchemaVersion)
    {
        if (!string.Equals(snapshot.ReceiptJson, receiptJson, StringComparison.Ordinal) ||
            !string.Equals(snapshot.ReceiptHash, receiptHash, StringComparison.Ordinal) ||
            snapshot.ReceiptSchemaVersion != receiptSchemaVersion)
        {
            throw new DurableOperationDeterminismException(
                $"Durable operation {snapshot.OperationId} already has a different immutable receipt.");
        }
    }

    private static PersistedNode ReadNode(SqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetString(6),
        reader.GetInt16(7),
        (NodeExecutionStatus)reader.GetByte(8));

    private static PersistedOperation ReadOperation(SqlDataReader reader)
    {
        long? receiptStorageBytes = reader.IsDBNull(42) ? null : reader.GetInt64(42);
        var receiptJson = reader.IsDBNull(41) ? null : reader.GetString(41);
        return new PersistedOperation(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.GetString(4),
            reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetInt16(8),
            (NodeExecutionStatus)reader.GetByte(9), reader.GetString(10), reader.GetString(11), reader.GetString(12),
            (DurableOperationStatus)reader.GetByte(13), (DurableReplayClass)reader.GetByte(14), reader.GetString(15),
            reader.GetInt32(16), reader.GetInt32(17), GetNullableString(reader, 18), GetNullableString(reader, 19),
            GetNullableString(reader, 20), GetNullableString(reader, 21), GetNullableString(reader, 22),
            GetNullableString(reader, 23), GetNullableString(reader, 24), GetNullableString(reader, 25),
            reader.GetString(26), reader.GetString(27), reader.GetInt16(28),
            reader.IsDBNull(29) ? null : reader.GetInt16(29),
            reader.IsDBNull(30) ? null : reader.GetInt16(30), GetNullableString(reader, 31),
            reader.IsDBNull(32) ? null : reader.GetInt16(32), GetNullableString(reader, 33),
            reader.GetString(34), reader.GetInt64(35),
            reader.IsDBNull(36) ? null : reader.GetInt64(36), reader.IsDBNull(37) ? null : reader.GetInt32(37),
            GetNullableString(reader, 38), reader.IsDBNull(39) ? null : reader.GetInt16(39), GetNullableString(reader, 40),
            receiptJson, receiptStorageBytes, GetNullableString(reader, 43),
            reader.IsDBNull(44) ? null : reader.GetInt64(44), GetNullableString(reader, 45),
            reader.IsDBNull(46) ? null : reader.GetInt16(46), GetNullableString(reader, 47),
            reader.IsDBNull(48) ? null : reader.GetInt16(48),
            reader.IsDBNull(49) ? null : reader.GetInt16(49), GetNullableString(reader, 50),
            GetNullableString(reader, 51), GetNullableString(reader, 52), GetNullableString(reader, 53),
            GetNullableString(reader, 54), GetNullableString(reader, 55), GetNullableString(reader, 56),
            GetNullableString(reader, 57), reader.IsDBNull(58) ? null : reader.GetInt16(58),
            GetNullableString(reader, 59), GetNullableString(reader, 60),
            reader.IsDBNull(61) ? null : reader.GetInt16(61), GetNullableString(reader, 62));
    }

    private static void AddLease(SqlCommand command, AgentJournalExecutionLease lease)
    {
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId });
        command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier) { Value = lease.RunId });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = lease.RunAttemptId });
        command.Parameters.Add(new SqlParameter("@AttemptNo", SqlDbType.Int) { Value = lease.AttemptNo });
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 200) { Value = lease.LeaseOwner });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken });
        command.Parameters.Add(new SqlParameter("@WorkerVersion", SqlDbType.NVarChar, VersionMax) { Value = lease.WorkerVersion });
    }

    private static void AddWriterArtifactIdentity(
        SqlCommand command,
        string phase,
        AgentWriterArtifactIdentity identity)
    {
        command.Parameters.Add(new SqlParameter(
            $"@{phase}WriterArtifactSchemaVersion",
            SqlDbType.SmallInt)
        {
            Value = identity.SchemaVersion
        });
        command.Parameters.Add(new SqlParameter(
            $"@{phase}WriterArtifactSha256",
            SqlDbType.Char,
            64)
        {
            Value = identity.Sha256
        });
    }

    private static void AddCommandExecutionContract(
        SqlCommand command,
        DurableCommandExecutionContract? contract)
    {
        command.Parameters.Add(new SqlParameter(
            "@CommandExecutionContractSchemaVersion",
            SqlDbType.SmallInt)
        {
            Value = (object?)contract?.SchemaVersion ?? DBNull.Value
        });
        command.Parameters.Add(new SqlParameter(
            "@CommandEnvironmentSchemaVersion",
            SqlDbType.SmallInt)
        {
            Value = (object?)contract?.EnvironmentSchemaVersion ?? DBNull.Value
        });
        command.Parameters.Add(new SqlParameter(
            "@CommandEnvironmentSha256",
            SqlDbType.Char,
            64)
        {
            Value = (object?)contract?.EnvironmentSha256 ?? DBNull.Value
        });
        command.Parameters.Add(new SqlParameter(
            "@CommandExecutionBackend",
            SqlDbType.NVarChar,
            BackendMax)
        {
            Value = (object?)contract?.Backend ?? DBNull.Value
        });
        AddNullableContractId(
            command,
            "@CommandEnvironmentDescriptorContractId",
            contract?.EnvironmentDescriptorContractId);
        AddNullableContractId(command, "@CommandBackendContractId", contract?.BackendContractId);
        AddNullableContractId(command, "@CommandLifecycleContractId", contract?.LifecycleContractId);
        AddNullableContractId(command, "@CommandCaptureContractId", contract?.CaptureContractId);
        AddNullableContractId(command, "@CommandRoutingContractId", contract?.RoutingContractId);
        AddNullableContractId(command, "@CommandToolContractId", contract?.ToolContractId);
        command.Parameters.Add(new SqlParameter(
            "@CommandTargetEnvironmentSchemaVersion",
            SqlDbType.SmallInt)
        {
            Value = (object?)contract?.TargetEnvironmentSchemaVersion ?? DBNull.Value
        });
        AddNullableContractId(
            command,
            "@CommandTargetEnvironmentDescriptorContractId",
            contract?.TargetEnvironmentDescriptorContractId);
        command.Parameters.Add(new SqlParameter(
            "@CommandTargetEnvironmentSha256",
            SqlDbType.Char,
            64)
        {
            Value = (object?)contract?.TargetEnvironmentSha256 ?? DBNull.Value
        });
        command.Parameters.Add(new SqlParameter(
            "@CommandToolArtifactSchemaVersion",
            SqlDbType.SmallInt)
        {
            Value = (object?)contract?.ToolArtifactSchemaVersion ?? DBNull.Value
        });
        command.Parameters.Add(new SqlParameter(
            "@CommandToolArtifactSha256",
            SqlDbType.Char,
            64)
        {
            Value = (object?)contract?.ToolArtifactSha256 ?? DBNull.Value
        });
    }

    private static void AddNullableContractId(
        SqlCommand command,
        string parameterName,
        string? value) =>
        command.Parameters.Add(new SqlParameter(parameterName, SqlDbType.NVarChar, ContractIdMax)
        {
            Value = (object?)value ?? DBNull.Value
        });

    private static void ValidateLease(AgentJournalExecutionLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.JobId == Guid.Empty || lease.RunId == Guid.Empty || lease.RunAttemptId == Guid.Empty)
            throw new ArgumentException("A durable operation lease contains an empty identity.", nameof(lease));
        if (lease.AttemptNo <= 0 || lease.FencingToken <= 0)
            throw new ArgumentOutOfRangeException(nameof(lease), "A durable operation lease contains an invalid attempt or fence.");
        ValidateRequired(lease.LeaseOwner, 200, nameof(lease.LeaseOwner));
        ValidateRequired(lease.WorkerVersion, VersionMax, nameof(lease.WorkerVersion));
        ValidateRequired(lease.OrchestratorVersion, VersionMax, nameof(lease.OrchestratorVersion));
    }

    private static void ValidateDefinition(
        AgentJournalExecutionLease lease,
        DurableOperationDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ValidateOperationId(definition.OperationId);
        if (definition.NodeExecutionId == Guid.Empty)
            throw new ArgumentException("Durable operation NodeExecutionId must not be empty.", nameof(definition));
        ValidateIdentity(definition.NodeKey, IdentityMax, nameof(definition.NodeKey));
        ValidateHash(definition.NodeInputHash, nameof(definition.NodeInputHash));
        ValidateIdentity(definition.NodeType, TypeMax, nameof(definition.NodeType));
        ValidateRequired(definition.NodeHandlerVersion, VersionMax, nameof(definition.NodeHandlerVersion));
        if (definition.NodeSchemaVersion <= 0)
            throw new ArgumentOutOfRangeException(nameof(definition.NodeSchemaVersion));
        ValidateIdentity(definition.ActionKey, IdentityMax, nameof(definition.ActionKey));
        ValidateIdentity(definition.ActionType, TypeMax, nameof(definition.ActionType));
        _ = GetObservationType(definition.ActionType);
        if (!Enum.IsDefined(definition.ReplayClass))
            throw new ArgumentOutOfRangeException(nameof(definition.ReplayClass));
        ValidateHash(definition.InputHash, nameof(definition.InputHash));
        ValidateRequired(definition.HandlerVersion, VersionMax, nameof(definition.HandlerVersion));
        if (definition.OperationSchemaVersion <= 0 || definition.ReceiptSchemaVersion <= 0)
            throw new ArgumentOutOfRangeException(nameof(definition), "Durable operation schema versions must be positive.");

        if (string.Equals(definition.ActionType, CommandActionType, StringComparison.Ordinal))
        {
            if (!DurableCommandExecutionContractProtocol.IsCurrent(
                    definition.CommandExecutionContract,
                    definition.HandlerVersion))
            {
                throw new ArgumentException(
                    "A command durable operation requires a complete current execution contract envelope.",
                    nameof(definition));
            }
        }
        else if (definition.CommandExecutionContract is not null)
        {
            throw new ArgumentException(
                "Only command durable operations may contain an execution contract envelope.",
                nameof(definition));
        }

        var expectedNodeId = OperationIdentity.CreateNodeExecutionId(lease.RunAttemptId, definition.NodeKey);
        if (definition.NodeExecutionId != expectedNodeId)
            throw new DurableOperationDeterminismException(
                $"Durable operation NodeExecutionId {definition.NodeExecutionId} does not match its stable identity (expected {expectedNodeId}).");
        var expectedOperationId = OperationIdentity.CreateOperationId(
            lease.RunAttemptId, definition.NodeKey, definition.ActionKey, definition.ActionType, definition.InputHash);
        if (definition.OperationId != expectedOperationId)
            throw new DurableOperationDeterminismException(
                $"Durable operation OperationId {definition.OperationId} does not match its stable identity (expected {expectedOperationId}).");
    }

    private static void ValidateOperationId(Guid operationId)
    {
        if (operationId == Guid.Empty)
            throw new ArgumentException("Durable operation ID must not be empty.", nameof(operationId));
    }

    private static void ValidateIdentity(string value, int maximumLength, string parameterName)
    {
        ValidateRequired(value, maximumLength, parameterName);
        var normalized = value
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Normalize(NormalizationForm.FormC);
        if (normalized.Contains('\n'))
            throw new ArgumentException("A durable operation identity component cannot contain line breaks.", parameterName);
        if (!string.Equals(value, normalized, StringComparison.Ordinal))
            throw new ArgumentException("A durable operation identity component must already be NFC normalized.", parameterName);
    }

    private static void ValidateRequired(string value, int maximumLength, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("A durable operation value cannot be empty or whitespace.", parameterName);
        if (value.Length > maximumLength)
            throw new ArgumentOutOfRangeException(
                parameterName, value.Length,
                $"A durable operation value cannot exceed {maximumLength} UTF-16 code units.");
    }

    private static void ValidateHash(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (value.Length != 64 || value.Any(character =>
                !((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f'))))
        {
            throw new ArgumentException(
                "A durable operation SHA-256 value must contain exactly 64 lower-case hexadecimal characters.",
                parameterName);
        }
    }

    private static void ValidatePersistedHash(
        PersistedOperation operation,
        string? value,
        string field)
    {
        try
        {
            ValidateHash(value ?? string.Empty, field);
        }
        catch (ArgumentException exception)
        {
            throw Integrity(operation, $"contains an invalid {field}", exception);
        }
    }

    private static void EnsurePayloadHash(string payload, string suppliedHash, string description)
    {
        if (!string.Equals(Hash(payload), suppliedHash, StringComparison.Ordinal))
            throw new DurableOperationDeterminismException(
                $"The supplied {description} hash does not match the UTF-8 payload bytes.");
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();


    private static string GetObservationType(string actionType) => actionType switch
    {
        "process/command" => CommandObservationType,
        "file/create" or "file/update" or "file/delete" => FileObservationType,
        _ => throw new DurableOperationIntegrityException(
            $"Durable operation action type '{actionType}' has no registered observation contract.")
    };

    private static string ObservationRef(Guid operationId) =>
        $"sql://agent/AgentActionObservations/{operationId:N}/{ReceiptSequence}";

    private static string? GetNullableString(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DurableOperationLeaseRejectedException LeaseRejected(
        AgentJournalExecutionLease lease,
        string action) =>
        new(
            $"Cannot {action}: the durable operation lease for job {lease.JobId}, run attempt {lease.RunAttemptId}, " +
            $"owner '{lease.LeaseOwner}', and fencing token {lease.FencingToken} is not current, unexpired, " +
            "or attached to a Running run attempt.");

    private static DurableOperationIntegrityException Integrity(
        PersistedOperation operation,
        string problem,
        Exception? innerException = null) =>
        new($"Durable operation {operation.OperationId} {problem}.", innerException);

    private static readonly string NodeSelect =
        "SELECT n.NodeExecutionId, n.RunAttemptId, n.NodeKey, n.NodeKeyHash, n.NodeType, " +
        "n.InputHash, n.HandlerVersion, n.SchemaVersion, n.Status ";

    private static readonly string OperationSelect =
        "SELECT o.OperationId, n.RunAttemptId, o.NodeExecutionId, n.NodeKey, n.NodeKeyHash, " +
        "n.NodeType, n.InputHash, n.HandlerVersion, n.SchemaVersion, n.Status, " +
        "o.ActionKey, o.ActionKeyHash, o.ActionType, o.Status, o.ReplayClass, o.InputHash, " +
        "o.DispatchCount, o.EventSequence, o.ExternalIdentity, o.OutputHash, o.OutputRef, " +
        "o.VerificationHash, o.VerificationRef, o.FailureClass, o.RetryDisposition, o.ErrorCode, " +
        "o.WorkerVersion, o.HandlerVersion, o.SchemaVersion, o.ExpectedReceiptSchemaVersion, " +
        "o.PreparedWriterArtifactSchemaVersion, o.PreparedWriterArtifactSha256, " +
        "o.DispatchWriterArtifactSchemaVersion, o.DispatchWriterArtifactSha256, " +
        "o.LastLeaseOwner, o.LastFencingToken, a.ObservationId, a.ObservationSequence, a.ObservationType, a.ReceiptSchemaVersion, a.ReceiptHash, " +
        "CASE WHEN a.ReceiptJson IS NULL OR DATALENGTH(a.ReceiptJson) <= " +
        DurableOperationPayloadLimits.MaximumReceiptStorageBytes +
        " THEN a.ReceiptJson ELSE NULL END, CONVERT(bigint, DATALENGTH(a.ReceiptJson)), " +
        "a.LeaseOwner, a.FencingToken, a.WorkerVersion, " +
        "a.WriterArtifactSchemaVersion, a.WriterArtifactSha256, " +
        "o.CommandExecutionContractSchemaVersion, o.CommandEnvironmentSchemaVersion, " +
        "o.CommandEnvironmentSha256, o.CommandExecutionBackend, " +
        "o.CommandEnvironmentDescriptorContractId, o.CommandBackendContractId, " +
        "o.CommandLifecycleContractId, o.CommandCaptureContractId, " +
        "o.CommandRoutingContractId, o.CommandToolContractId, " +
        "o.CommandTargetEnvironmentSchemaVersion, " +
        "o.CommandTargetEnvironmentDescriptorContractId, o.CommandTargetEnvironmentSha256, " +
        "o.CommandToolArtifactSchemaVersion, o.CommandToolArtifactSha256 ";

    private sealed record PersistedCommandApproval(
        Guid ApprovalId,
        Guid JobId,
        Guid RunId,
        Guid RunAttemptId,
        Guid NodeExecutionId,
        Guid OperationId,
        DurableCommandApprovalStatus Status,
        short RequestSchemaVersion,
        short CommandFingerprintSchemaVersion,
        string CommandFingerprintSha256,
        short WorkspaceFingerprintSchemaVersion,
        string WorkspaceFingerprintSha256,
        short HardPolicySchemaVersion,
        string HardPolicySha256,
        short AuthorizationPolicySchemaVersion,
        string AuthorizationPolicySha256,
        short ExecutionEnvironmentSchemaVersion,
        string ExecutionEnvironmentSha256,
        short TargetEnvironmentSchemaVersion,
        string TargetEnvironmentSha256,
        short ToolArtifactSchemaVersion,
        string ToolArtifactSha256,
        string OperationInputHash,
        DateTimeOffset ExpiresAt,
        DateTimeOffset UpdatedAt,
        DateTimeOffset SqlNow);

    private sealed record PersistedNode(
        Guid NodeExecutionId,
        Guid RunAttemptId,
        string NodeKey,
        string NodeKeyHash,
        string NodeType,
        string InputHash,
        string HandlerVersion,
        short SchemaVersion,
        NodeExecutionStatus Status);

    private sealed record PersistedOperation(
        Guid OperationId,
        Guid RunAttemptId,
        Guid NodeExecutionId,
        string NodeKey,
        string NodeKeyHash,
        string NodeType,
        string NodeInputHash,
        string NodeHandlerVersion,
        short NodeSchemaVersion,
        NodeExecutionStatus NodeStatus,
        string ActionKey,
        string ActionKeyHash,
        string ActionType,
        DurableOperationStatus Status,
        DurableReplayClass ReplayClass,
        string InputHash,
        int DispatchCount,
        int EventSequence,
        string? ExternalIdentity,
        string? OutputHash,
        string? OutputRef,
        string? VerificationHash,
        string? VerificationRef,
        string? FailureClass,
        string? RetryDisposition,
        string? ErrorCode,
        string WorkerVersion,
        string HandlerVersion,
        short SchemaVersion,
        short? ExpectedReceiptSchemaVersion,
        short? PreparedWriterArtifactSchemaVersion,
        string? PreparedWriterArtifactSha256,
        short? DispatchWriterArtifactSchemaVersion,
        string? DispatchWriterArtifactSha256,
        string LastLeaseOwner,
        long LastFencingToken,
        long? ObservationId,
        int? ObservationSequence,
        string? ObservationType,
        short? ReceiptSchemaVersion,
        string? ReceiptHash,
        string? ReceiptJson,
        long? ReceiptStorageBytes,
        string? ObservationLeaseOwner,
        long? ObservationFencingToken,
        string? ObservationWorkerVersion,
        short? ObservationWriterArtifactSchemaVersion,
        string? ObservationWriterArtifactSha256,
        short? CommandExecutionContractSchemaVersion,
        short? CommandEnvironmentSchemaVersion,
        string? CommandEnvironmentSha256,
        string? CommandExecutionBackend,
        string? CommandEnvironmentDescriptorContractId,
        string? CommandBackendContractId,
        string? CommandLifecycleContractId,
        string? CommandCaptureContractId,
        string? CommandRoutingContractId,
        string? CommandToolContractId,
        short? CommandTargetEnvironmentSchemaVersion,
        string? CommandTargetEnvironmentDescriptorContractId,
        string? CommandTargetEnvironmentSha256,
        short? CommandToolArtifactSchemaVersion,
        string? CommandToolArtifactSha256);
}


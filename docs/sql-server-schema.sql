/*
    CodingAgent SQL Server durable job and distributed conversation store schema and migration.

    Run this script as a deployment principal (not as the application runtime user).
    It upgrades the original payload-only tables in place, creates the lease/admission indexes,
    and grants the runtime role only the data and metadata permissions used by the SQL-backed stores.

    After running it, add the application's database user to [coding_agent_runtime], for example:
        ALTER ROLE [coding_agent_runtime] ADD MEMBER [coding_agent_app];

    Create a separate audit user and add it only to [coding_agent_llm_token_ledger_auditor]:
        ALTER ROLE [coding_agent_llm_token_ledger_auditor] ADD MEMBER [coding_agent_ledger_audit];
*/
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
SET QUOTED_IDENTIFIER ON;
GO

/* Reject unreviewed platforms before changing the schema. */
DECLARE @SchemaPermissionEngineEdition int = TRY_CONVERT(int, SERVERPROPERTY(N'EngineEdition'));
IF @SchemaPermissionEngineEdition IS NULL OR @SchemaPermissionEngineEdition NOT IN (1, 2, 3, 4, 5, 8)
    THROW 51510, 'Unsupported SQL engine edition for the reviewed schema permission contract.', 1;

BEGIN TRANSACTION;

IF SCHEMA_ID(N'agent') IS NULL
    EXEC(N'CREATE SCHEMA agent AUTHORIZATION dbo;');

DECLARE @AdmissionBootstrapAt datetimeoffset(7) = SYSUTCDATETIME();

IF OBJECT_ID(N'agent.AgentSubmissionAdmissionControl', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentSubmissionAdmissionControl
    (
        ControlId tinyint NOT NULL,
        Mode tinyint NOT NULL,
        Version bigint NOT NULL,
        UpdatedAt datetimeoffset(7) NOT NULL,
        CONSTRAINT PK_AgentSubmissionAdmissionControl PRIMARY KEY CLUSTERED (ControlId),
        CONSTRAINT CK_AgentSubmissionAdmissionControl_ControlId CHECK (ControlId = 1),
        CONSTRAINT CK_AgentSubmissionAdmissionControl_Mode CHECK (Mode IN (0, 1)),
        CONSTRAINT CK_AgentSubmissionAdmissionControl_Version CHECK (Version >= 1)
    );
END;

IF OBJECT_ID(N'agent.AgentSubmissionAdmissionEvents', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentSubmissionAdmissionEvents
    (
        EventId bigint IDENTITY(1, 1) NOT NULL,
        Version bigint NOT NULL,
        Mode tinyint NOT NULL,
        ChangedAt datetimeoffset(7) NOT NULL,
        ChangeTicketSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ActorSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        CONSTRAINT PK_AgentSubmissionAdmissionEvents PRIMARY KEY CLUSTERED (EventId),
        CONSTRAINT UQ_AgentSubmissionAdmissionEvents_Version UNIQUE (Version),
        CONSTRAINT CK_AgentSubmissionAdmissionEvents_Version CHECK (Version >= 1),
        CONSTRAINT CK_AgentSubmissionAdmissionEvents_Mode CHECK (Mode IN (0, 1)),
        CONSTRAINT CK_AgentSubmissionAdmissionEvents_ChangeTicketSha256 CHECK
        (
            DATALENGTH(ChangeTicketSha256) = 64 AND
            ChangeTicketSha256 NOT LIKE '%[^0-9a-f]%'
        ),
        CONSTRAINT CK_AgentSubmissionAdmissionEvents_ActorSha256 CHECK
        (
            DATALENGTH(ActorSha256) = 64 AND
            ActorSha256 NOT LIKE '%[^0-9a-f]%'
        )
    );
END;

IF NOT EXISTS (SELECT 1 FROM agent.AgentSubmissionAdmissionControl WHERE ControlId = 1)
BEGIN
    IF EXISTS (SELECT 1 FROM agent.AgentSubmissionAdmissionControl)
        THROW 51110, 'Submission admission control contains a non-singleton row.', 1;

    IF EXISTS (SELECT 1 FROM agent.AgentSubmissionAdmissionEvents)
        THROW 51111, 'Submission admission audit history exists without control state.', 1;

    INSERT agent.AgentSubmissionAdmissionControl (ControlId, Mode, Version, UpdatedAt)
    VALUES (1, 1, 1, @AdmissionBootstrapAt);

    /* Fixed all-zero digests identify only the fail-closed bootstrap event. */
    INSERT agent.AgentSubmissionAdmissionEvents
        (Version, Mode, ChangedAt, ChangeTicketSha256, ActorSha256)
    VALUES
        (1, 1, @AdmissionBootstrapAt, REPLICATE('0', 64), REPLICATE('0', 64));
END;

IF (SELECT COUNT_BIG(*) FROM agent.AgentSubmissionAdmissionControl) <> 1
   OR EXISTS
   (
       SELECT 1
       FROM agent.AgentSubmissionAdmissionControl
       WHERE ControlId <> 1 OR Mode NOT IN (0, 1) OR Version < 1
   )
    THROW 51112, 'Submission admission control state is invalid.', 1;

IF NOT EXISTS
(
    SELECT 1
    FROM agent.AgentSubmissionAdmissionControl AS control
    INNER JOIN agent.AgentSubmissionAdmissionEvents AS audit
        ON audit.Version = control.Version
       AND audit.Mode = control.Mode
       AND audit.ChangedAt = control.UpdatedAt
    WHERE control.ControlId = 1
)
    THROW 51113, 'Submission admission control state is not backed by matching audit history.', 1;

IF OBJECT_ID(N'agent.AgentJobs', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentJobs
    (
        JobId uniqueidentifier NOT NULL,
        TenantIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        PrincipalIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        Status tinyint NOT NULL
            CONSTRAINT DF_AgentJobs_Status DEFAULT (0),
        Payload nvarchar(max) NOT NULL,
        CreatedAt datetimeoffset(7) NOT NULL,
        UpdatedAt datetimeoffset(7) NOT NULL,
        CancellationRequested bit NOT NULL
            CONSTRAINT DF_AgentJobs_CancellationRequested DEFAULT (0),
        NextAttemptAt datetimeoffset(7) NULL,
        LeaseOwner nvarchar(200) NULL,
        LeaseExpiresAt datetimeoffset(7) NULL,
        FencingToken bigint NOT NULL
            CONSTRAINT DF_AgentJobs_FencingToken DEFAULT (0),
        ParentJobId uniqueidentifier NULL,
        IdempotencyKeyHash char(64) NULL,
        IdempotencyRequestHash char(64) NULL,
        DecisionIdempotencyKeyHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
        DecisionIdempotencyRequestHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
        DeploymentRouteSchemaVersion smallint NULL,
        DeploymentRouteSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
        CONSTRAINT PK_AgentJobs PRIMARY KEY CLUSTERED (JobId),
        CONSTRAINT CK_AgentJobs_ResourceOwner CHECK
        (
            LEN(TenantIdSha256) = 64 AND
            TenantIdSha256 NOT LIKE '%[^0-9a-f]%' AND
            LEN(PrincipalIdSha256) = 64 AND
            PrincipalIdSha256 NOT LIKE '%[^0-9a-f]%'
        ),
        CONSTRAINT CK_AgentJobs_Status CHECK (Status BETWEEN 0 AND 7),
        CONSTRAINT CK_AgentJobs_FencingToken CHECK (FencingToken >= 0),
        CONSTRAINT CK_AgentJobs_RetryLineage CHECK
        (
            ISJSON(Payload) = 1 AND
            TRY_CONVERT(int, JSON_VALUE(Payload, N'$.attempt')) IS NOT NULL AND
            (
                (
                    ParentJobId IS NULL AND
                    JSON_VALUE(Payload, N'$.parentJobId') IS NULL AND
                    TRY_CONVERT(int, JSON_VALUE(Payload, N'$.attempt')) = 1
                ) OR
                (
                    ParentJobId IS NOT NULL AND
                    TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N'$.parentJobId')) = ParentJobId AND
                    ParentJobId <> JobId AND
                    TRY_CONVERT(int, JSON_VALUE(Payload, N'$.attempt')) > 1
                )
            )
        ),
        CONSTRAINT CK_AgentJobs_IdempotencyPair CHECK
        (
            (IdempotencyKeyHash IS NULL AND IdempotencyRequestHash IS NULL) OR
            (IdempotencyKeyHash IS NOT NULL AND IdempotencyRequestHash IS NOT NULL)
        ),
        CONSTRAINT CK_AgentJobs_DecisionIdempotencyPair CHECK
        (
            (DecisionIdempotencyKeyHash IS NULL AND DecisionIdempotencyRequestHash IS NULL) OR
            (
                DecisionIdempotencyKeyHash IS NOT NULL AND
                DecisionIdempotencyRequestHash IS NOT NULL AND
                LEN(DecisionIdempotencyKeyHash) = 64 AND
                DecisionIdempotencyKeyHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
                LEN(DecisionIdempotencyRequestHash) = 64 AND
                DecisionIdempotencyRequestHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            )
        ),
        CONSTRAINT CK_AgentJobs_DeploymentRouteIdentity CHECK
        (
            (DeploymentRouteSchemaVersion IS NULL AND DeploymentRouteSha256 IS NULL) OR
            (
                DeploymentRouteSchemaVersion IS NOT NULL AND
                DeploymentRouteSha256 IS NOT NULL AND
                DeploymentRouteSchemaVersion = 1 AND
                LEN(DeploymentRouteSha256) = 64 AND
                DeploymentRouteSha256 NOT LIKE '%[^0-9a-f]%'
            )
        ),
        CONSTRAINT CK_AgentJobs_LeasePair CHECK
        (
            (LeaseOwner IS NULL AND LeaseExpiresAt IS NULL) OR
            (LeaseOwner IS NOT NULL AND LeaseExpiresAt IS NOT NULL)
        ),
        CONSTRAINT CK_AgentJobs_NextAttemptAt CHECK
        (
            NextAttemptAt IS NULL OR
            (Status = 1 AND LeaseOwner IS NULL AND LeaseExpiresAt IS NULL)
        )
    );
END
ELSE
BEGIN
    /* Upgrade the original payload-only table without guessing at runtime. */
    IF COL_LENGTH(N'agent.AgentJobs', N'TenantIdSha256') IS NULL
        EXEC(N'ALTER TABLE agent.AgentJobs ADD TenantIdSha256
            char(64) COLLATE Latin1_General_100_BIN2 NULL;');

    IF COL_LENGTH(N'agent.AgentJobs', N'PrincipalIdSha256') IS NULL
        EXEC(N'ALTER TABLE agent.AgentJobs ADD PrincipalIdSha256
            char(64) COLLATE Latin1_General_100_BIN2 NULL;');

    DECLARE @AgentLegacyOwnerTenantIdSha256 varchar(8000) =
        TRY_CONVERT(varchar(8000), SESSION_CONTEXT(N'AgentLegacyOwnerTenantIdSha256'));
    DECLARE @AgentLegacyOwnerPrincipalIdSha256 varchar(8000) =
        TRY_CONVERT(varchar(8000), SESSION_CONTEXT(N'AgentLegacyOwnerPrincipalIdSha256'));

    EXEC sys.sp_executesql N'
        IF EXISTS
        (
            SELECT 1
            FROM agent.AgentJobs
            WHERE TenantIdSha256 IS NULL OR PrincipalIdSha256 IS NULL
        )
        BEGIN
            IF @TenantIdSha256 IS NULL OR @PrincipalIdSha256 IS NULL
               OR LEN(@TenantIdSha256) <> 64
               OR @TenantIdSha256 LIKE ''%[^0-9a-f]%'' COLLATE Latin1_General_100_BIN2
               OR LEN(@PrincipalIdSha256) <> 64
               OR @PrincipalIdSha256 LIKE ''%[^0-9a-f]%'' COLLATE Latin1_General_100_BIN2
                THROW 51290, ''Existing AgentJobs require explicit canonical AgentLegacyOwner tenant/principal SESSION_CONTEXT values.'', 1;

            UPDATE agent.AgentJobs
            SET TenantIdSha256 = COALESCE(TenantIdSha256, @TenantIdSha256),
                PrincipalIdSha256 = COALESCE(PrincipalIdSha256, @PrincipalIdSha256)
            WHERE TenantIdSha256 IS NULL OR PrincipalIdSha256 IS NULL;
        END;

        IF EXISTS
        (
            SELECT 1
            FROM agent.AgentJobs
            WHERE LEN(TenantIdSha256) <> 64
               OR TenantIdSha256 LIKE ''%[^0-9a-f]%'' COLLATE Latin1_General_100_BIN2
               OR LEN(PrincipalIdSha256) <> 64
               OR PrincipalIdSha256 LIKE ''%[^0-9a-f]%'' COLLATE Latin1_General_100_BIN2
        )
            THROW 51291, ''Cannot migrate AgentJobs because existing resource-owner digests are not canonical lowercase SHA-256.'', 1;

        ALTER TABLE agent.AgentJobs ALTER COLUMN TenantIdSha256
            char(64) COLLATE Latin1_General_100_BIN2 NOT NULL;
        ALTER TABLE agent.AgentJobs ALTER COLUMN PrincipalIdSha256
            char(64) COLLATE Latin1_General_100_BIN2 NOT NULL;
    ',
    N'@TenantIdSha256 varchar(8000), @PrincipalIdSha256 varchar(8000)',
    @TenantIdSha256 = @AgentLegacyOwnerTenantIdSha256,
    @PrincipalIdSha256 = @AgentLegacyOwnerPrincipalIdSha256;

    IF COL_LENGTH(N'agent.AgentJobs', N'Status') IS NULL
    BEGIN
        ALTER TABLE agent.AgentJobs ADD Status tinyint NULL;
        EXEC(N'
            UPDATE agent.AgentJobs
            SET Status = CASE LOWER(JSON_VALUE(Payload, N''$.status''))
                WHEN N''queued'' THEN 0
                WHEN N''running'' THEN 1
                WHEN N''awaitingapproval'' THEN 2
                WHEN N''succeeded'' THEN 3
                WHEN N''failed'' THEN 4
                WHEN N''cancelled'' THEN 5
                WHEN N''approvalintegrating'' THEN 6
                WHEN N''rejecting'' THEN 7
                ELSE NULL
            END;
            IF EXISTS (SELECT 1 FROM agent.AgentJobs WHERE Status IS NULL)
                THROW 51010, ''Cannot migrate agent.AgentJobs.Status because one or more payloads have an unknown status.'', 1;
            ALTER TABLE agent.AgentJobs ALTER COLUMN Status tinyint NOT NULL;
            ALTER TABLE agent.AgentJobs ADD CONSTRAINT DF_AgentJobs_Status DEFAULT (0) FOR Status;
        ');
    END;

    IF COL_LENGTH(N'agent.AgentJobs', N'CreatedAt') IS NULL
    BEGIN
        ALTER TABLE agent.AgentJobs ADD CreatedAt datetimeoffset(7) NULL;
        EXEC(N'
            UPDATE agent.AgentJobs
            SET CreatedAt = COALESCE(
                TRY_CONVERT(datetimeoffset(7), JSON_VALUE(Payload, N''$.createdAt'')),
                UpdatedAt,
                SYSUTCDATETIME());
            ALTER TABLE agent.AgentJobs ALTER COLUMN CreatedAt datetimeoffset(7) NOT NULL;
        ');
    END;

    IF COL_LENGTH(N'agent.AgentJobs', N'CancellationRequested') IS NULL
    BEGIN
        ALTER TABLE agent.AgentJobs ADD CancellationRequested bit NOT NULL
            CONSTRAINT DF_AgentJobs_CancellationRequested DEFAULT (0) WITH VALUES;
        EXEC(N'
            UPDATE agent.AgentJobs
            SET CancellationRequested = CASE
                WHEN LOWER(JSON_VALUE(Payload, N''$.cancellationRequested'')) = N''true'' THEN 1
                ELSE 0
            END;
        ');
    END;

    IF COL_LENGTH(N'agent.AgentJobs', N'LeaseOwner') IS NULL
        ALTER TABLE agent.AgentJobs ADD LeaseOwner nvarchar(200) NULL;

    IF COL_LENGTH(N'agent.AgentJobs', N'LeaseExpiresAt') IS NULL
        ALTER TABLE agent.AgentJobs ADD LeaseExpiresAt datetimeoffset(7) NULL;

    /* Existing rows predate durable per-job retry scheduling and are immediately eligible. */
    IF COL_LENGTH(N'agent.AgentJobs', N'NextAttemptAt') IS NULL
        ALTER TABLE agent.AgentJobs ADD NextAttemptAt datetimeoffset(7) NULL;

    IF COL_LENGTH(N'agent.AgentJobs', N'FencingToken') IS NULL
        ALTER TABLE agent.AgentJobs ADD FencingToken bigint NOT NULL
            CONSTRAINT DF_AgentJobs_FencingToken DEFAULT (0) WITH VALUES;

    IF COL_LENGTH(N'agent.AgentJobs', N'ParentJobId') IS NULL
        ALTER TABLE agent.AgentJobs ADD ParentJobId uniqueidentifier NULL;

    /*
        Backfill retry lineage from the canonical payload. Invalid, inconsistent, self-referential,
        or duplicate direct successors are never guessed or silently collapsed.
    */
    EXEC(N'
        IF EXISTS
        (
            SELECT 1
            FROM agent.AgentJobs
            WHERE ISJSON(Payload) <> 1
        )
            THROW 51018, ''Cannot migrate retry lineage because a job payload is not valid JSON.'', 1;

        IF EXISTS
        (
            SELECT 1
            FROM agent.AgentJobs
            WHERE JSON_VALUE(Payload, N''$.parentJobId'') IS NOT NULL
              AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N''$.parentJobId'')) IS NULL
        )
            THROW 51018, ''Cannot migrate retry lineage because a payload parentJobId is invalid.'', 1;

        UPDATE agent.AgentJobs
        SET ParentJobId = TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N''$.parentJobId''))
        WHERE ParentJobId IS NULL
          AND JSON_VALUE(Payload, N''$.parentJobId'') IS NOT NULL;

        /* AgentRunJob has always defined an omitted root attempt as one; materialize that default. */
        UPDATE agent.AgentJobs
        SET Payload = JSON_MODIFY(Payload, N''$.attempt'', 1)
        WHERE ParentJobId IS NULL
          AND JSON_VALUE(Payload, N''$.attempt'') IS NULL;

        IF EXISTS
        (
            SELECT 1
            FROM agent.AgentJobs
            WHERE
                (ParentJobId IS NULL AND JSON_VALUE(Payload, N''$.parentJobId'') IS NOT NULL)
                OR
                (ParentJobId IS NOT NULL AND
                    (
                        JSON_VALUE(Payload, N''$.parentJobId'') IS NULL
                        OR ParentJobId <> TRY_CONVERT(
                            uniqueidentifier,
                            JSON_VALUE(Payload, N''$.parentJobId''))
                        OR ParentJobId = JobId
                    ))
        )
            THROW 51018, ''Cannot migrate retry lineage because structured and payload parent identities are inconsistent.'', 1;

        IF EXISTS
        (
            SELECT 1
            FROM agent.AgentJobs AS child
            LEFT JOIN agent.AgentJobs AS parent ON parent.JobId = child.ParentJobId
            WHERE
                (
                    child.ParentJobId IS NULL AND
                    (
                        TRY_CONVERT(int, JSON_VALUE(child.Payload, N''$.attempt'')) IS NULL OR
                        TRY_CONVERT(int, JSON_VALUE(child.Payload, N''$.attempt'')) <> 1
                    )
                )
                OR
                (
                    child.ParentJobId IS NOT NULL AND
                    (
                        parent.JobId IS NULL OR
                        parent.Status NOT IN (3, 4, 5) OR
                        TRY_CONVERT(int, JSON_VALUE(child.Payload, N''$.attempt'')) IS NULL OR
                        TRY_CONVERT(int, JSON_VALUE(parent.Payload, N''$.attempt'')) IS NULL OR
                        CONVERT(bigint, TRY_CONVERT(int, JSON_VALUE(child.Payload, N''$.attempt''))) <>
                            CONVERT(bigint, TRY_CONVERT(int, JSON_VALUE(parent.Payload, N''$.attempt''))) + 1
                    )
                )
        )
            THROW 51020, ''Cannot migrate retry lineage because the durable topology is orphaned, nonterminal, or has noncontiguous attempts.'', 1;
    ');

    IF EXISTS
    (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'agent.AgentJobs')
          AND name = N'CK_AgentJobs_RetryLineage'
    )
        EXEC(N'ALTER TABLE agent.AgentJobs DROP CONSTRAINT CK_AgentJobs_RetryLineage;');

    EXEC(N'ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT CK_AgentJobs_RetryLineage CHECK
    (
        ISJSON(Payload) = 1 AND
        TRY_CONVERT(int, JSON_VALUE(Payload, N''$.attempt'')) IS NOT NULL AND
        (
            (
                ParentJobId IS NULL AND
                JSON_VALUE(Payload, N''$.parentJobId'') IS NULL AND
                TRY_CONVERT(int, JSON_VALUE(Payload, N''$.attempt'')) = 1
            ) OR
            (
                ParentJobId IS NOT NULL AND
                TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N''$.parentJobId'')) = ParentJobId AND
                ParentJobId <> JobId AND
                TRY_CONVERT(int, JSON_VALUE(Payload, N''$.attempt'')) > 1
            )
        )
    );');
    EXEC(N'ALTER TABLE agent.AgentJobs WITH CHECK CHECK CONSTRAINT CK_AgentJobs_RetryLineage;');

    IF COL_LENGTH(N'agent.AgentJobs', N'IdempotencyKeyHash') IS NULL
        ALTER TABLE agent.AgentJobs ADD IdempotencyKeyHash char(64) NULL;

    IF COL_LENGTH(N'agent.AgentJobs', N'IdempotencyRequestHash') IS NULL
        ALTER TABLE agent.AgentJobs ADD IdempotencyRequestHash char(64) NULL;

    IF COL_LENGTH(N'agent.AgentJobs', N'DecisionIdempotencyKeyHash') IS NULL
        ALTER TABLE agent.AgentJobs ADD DecisionIdempotencyKeyHash
            char(64) COLLATE Latin1_General_100_BIN2 NULL;

    IF COL_LENGTH(N'agent.AgentJobs', N'DecisionIdempotencyRequestHash') IS NULL
        ALTER TABLE agent.AgentJobs ADD DecisionIdempotencyRequestHash
            char(64) COLLATE Latin1_General_100_BIN2 NULL;

    /* Existing rows predate exact deployment routing and deliberately remain unknown (NULL/NULL). */
    IF COL_LENGTH(N'agent.AgentJobs', N'DeploymentRouteSchemaVersion') IS NULL
        ALTER TABLE agent.AgentJobs ADD DeploymentRouteSchemaVersion smallint NULL;

    IF COL_LENGTH(N'agent.AgentJobs', N'DeploymentRouteSha256') IS NULL
        ALTER TABLE agent.AgentJobs ADD DeploymentRouteSha256
            char(64) COLLATE Latin1_General_100_BIN2 NULL;

    IF EXISTS
    (
        SELECT 1
        FROM sys.columns AS c
        WHERE c.object_id = OBJECT_ID(N'agent.AgentJobs')
          AND c.name = N'DeploymentRouteSha256'
          AND c.collation_name <> N'Latin1_General_100_BIN2'
    )
        THROW 51015, 'agent.AgentJobs.DeploymentRouteSha256 must use Latin1_General_100_BIN2 collation.', 1;

    /* Replace the original 0..5 constraint so durable approval decision states 6 and 7 are valid. */
    IF EXISTS
    (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'agent.AgentJobs')
          AND name = N'CK_AgentJobs_Status'
    )
        EXEC(N'ALTER TABLE agent.AgentJobs DROP CONSTRAINT CK_AgentJobs_Status;');

    /* Dynamic SQL defers binding when this same batch has just added the Status column. */
    EXEC(N'ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT CK_AgentJobs_Status
        CHECK (Status BETWEEN 0 AND 7);');

    IF NOT EXISTS
    (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'agent.AgentJobs')
          AND name = N'CK_AgentJobs_FencingToken'
    )
        EXEC(N'ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT CK_AgentJobs_FencingToken
            CHECK (FencingToken >= 0);');

    EXEC(N'
        IF EXISTS
        (
            SELECT 1 FROM agent.AgentJobs
            WHERE (LeaseOwner IS NULL AND LeaseExpiresAt IS NOT NULL)
               OR (LeaseOwner IS NOT NULL AND LeaseExpiresAt IS NULL)
        )
            THROW 51011, ''Cannot add the lease-pair constraint because existing lease columns are inconsistent.'', 1;
    ');

    IF NOT EXISTS
    (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'agent.AgentJobs')
          AND name = N'CK_AgentJobs_LeasePair'
    )
        EXEC(N'ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT CK_AgentJobs_LeasePair CHECK
        (
            (LeaseOwner IS NULL AND LeaseExpiresAt IS NULL) OR
            (LeaseOwner IS NOT NULL AND LeaseExpiresAt IS NOT NULL)
        );');

    EXEC(N'
        IF EXISTS
        (
            SELECT 1 FROM agent.AgentJobs
            WHERE (IdempotencyKeyHash IS NULL AND IdempotencyRequestHash IS NOT NULL)
               OR (IdempotencyKeyHash IS NOT NULL AND IdempotencyRequestHash IS NULL)
        )
            THROW 51013, ''Cannot add the idempotency-pair constraint because existing columns are inconsistent.'', 1;
    ');

    EXEC(N'
        IF EXISTS
        (
            SELECT 1 FROM agent.AgentJobs
            WHERE NextAttemptAt IS NOT NULL
              AND (Status <> 1 OR LeaseOwner IS NOT NULL OR LeaseExpiresAt IS NOT NULL)
        )
            THROW 51017, ''Cannot add the next-attempt constraint because an existing schedule is not an unleased Running job.'', 1;
    ');

    IF EXISTS
    (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'agent.AgentJobs')
          AND name = N'CK_AgentJobs_NextAttemptAt'
    )
        EXEC(N'ALTER TABLE agent.AgentJobs DROP CONSTRAINT CK_AgentJobs_NextAttemptAt;');

    EXEC(N'ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT CK_AgentJobs_NextAttemptAt CHECK
    (
        NextAttemptAt IS NULL OR
        (Status = 1 AND LeaseOwner IS NULL AND LeaseExpiresAt IS NULL)
    );');

    IF NOT EXISTS
    (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'agent.AgentJobs')
          AND name = N'CK_AgentJobs_IdempotencyPair'
    )
        EXEC(N'ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT CK_AgentJobs_IdempotencyPair CHECK
        (
            (IdempotencyKeyHash IS NULL AND IdempotencyRequestHash IS NULL) OR
            (IdempotencyKeyHash IS NOT NULL AND IdempotencyRequestHash IS NOT NULL)
        );');

    IF NOT EXISTS
    (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'agent.AgentJobs')
          AND name = N'CK_AgentJobs_DecisionIdempotencyPair'
    )
        EXEC(N'ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT CK_AgentJobs_DecisionIdempotencyPair CHECK
        (
            (DecisionIdempotencyKeyHash IS NULL AND DecisionIdempotencyRequestHash IS NULL) OR
            (
                DecisionIdempotencyKeyHash IS NOT NULL AND
                DecisionIdempotencyRequestHash IS NOT NULL AND
                LEN(DecisionIdempotencyKeyHash) = 64 AND
                DecisionIdempotencyKeyHash NOT LIKE ''%[^0-9a-f]%'' COLLATE Latin1_General_100_BIN2 AND
                LEN(DecisionIdempotencyRequestHash) = 64 AND
                DecisionIdempotencyRequestHash NOT LIKE ''%[^0-9a-f]%'' COLLATE Latin1_General_100_BIN2
            )
        );');

    EXEC(N'
        IF EXISTS
        (
            SELECT 1 FROM agent.AgentJobs
            WHERE
                NOT
                (
                    (DeploymentRouteSchemaVersion IS NULL AND DeploymentRouteSha256 IS NULL) OR
                    (
                        DeploymentRouteSchemaVersion IS NOT NULL AND
                        DeploymentRouteSha256 IS NOT NULL AND
                        DeploymentRouteSchemaVersion = 1 AND
                        LEN(DeploymentRouteSha256) = 64 AND
                        DeploymentRouteSha256 NOT LIKE ''%[^0-9a-f]%''
                    )
                )
        )
            THROW 51016, ''Cannot add the deployment-route constraint because existing route identity columns are invalid.'', 1;
    ');

    IF EXISTS
    (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'agent.AgentJobs')
          AND name = N'CK_AgentJobs_DeploymentRouteIdentity'
    )
        EXEC(N'ALTER TABLE agent.AgentJobs DROP CONSTRAINT CK_AgentJobs_DeploymentRouteIdentity;');

    EXEC(N'ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT CK_AgentJobs_DeploymentRouteIdentity CHECK
    (
        (DeploymentRouteSchemaVersion IS NULL AND DeploymentRouteSha256 IS NULL) OR
        (
            DeploymentRouteSchemaVersion IS NOT NULL AND
            DeploymentRouteSha256 IS NOT NULL AND
            DeploymentRouteSchemaVersion = 1 AND
            LEN(DeploymentRouteSha256) = 64 AND
            DeploymentRouteSha256 NOT LIKE ''%[^0-9a-f]%''
        )
    );');
END;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentJobs')
      AND name = N'CK_AgentJobs_ResourceOwner'
)
    ALTER TABLE agent.AgentJobs DROP CONSTRAINT CK_AgentJobs_ResourceOwner;

EXEC sys.sp_executesql N'ALTER TABLE agent.AgentJobs WITH CHECK
    ADD CONSTRAINT CK_AgentJobs_ResourceOwner CHECK
    (
        LEN(TenantIdSha256) = 64 AND
        TenantIdSha256 NOT LIKE ''%[^0-9a-f]%'' AND
        LEN(PrincipalIdSha256) = 64 AND
        PrincipalIdSha256 NOT LIKE ''%[^0-9a-f]%''
    );
ALTER TABLE agent.AgentJobs WITH CHECK
    CHECK CONSTRAINT CK_AgentJobs_ResourceOwner;';
GO

IF OBJECT_ID(N'agent.AgentJobDecisionIdempotencyLedger', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentJobDecisionIdempotencyLedger
    (
        DecisionIdempotencyKeyHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        JobId uniqueidentifier NOT NULL,
        TenantIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        PrincipalIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        DecisionIdempotencyRequestHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        RetryGeneration int NOT NULL,
        DecisionOperationId uniqueidentifier NULL,
        CreatedAt datetimeoffset(7) NOT NULL,
        CONSTRAINT PK_AgentJobDecisionIdempotencyLedger
            PRIMARY KEY CLUSTERED (DecisionIdempotencyKeyHash),
        CONSTRAINT UX_AgentJobDecisionIdempotencyLedger_JobGeneration
            UNIQUE NONCLUSTERED (JobId, RetryGeneration),
        CONSTRAINT FK_AgentJobDecisionIdempotencyLedger_AgentJobs
            FOREIGN KEY (JobId) REFERENCES agent.AgentJobs(JobId) ON DELETE CASCADE,
        CONSTRAINT CK_AgentJobDecisionIdempotencyLedger_Identity CHECK
        (
            JobId <> '00000000-0000-0000-0000-000000000000' AND
            RetryGeneration >= 0 AND
            LEN(DecisionIdempotencyKeyHash) = 64 AND
            DecisionIdempotencyKeyHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            LEN(DecisionIdempotencyRequestHash) = 64 AND
            DecisionIdempotencyRequestHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            LEN(TenantIdSha256) = 64 AND
            TenantIdSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            LEN(PrincipalIdSha256) = 64 AND
            PrincipalIdSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        ),
        CONSTRAINT CK_AgentJobDecisionIdempotencyLedger_Operation CHECK
        (
            (RetryGeneration = 0 AND DecisionOperationId IS NULL) OR
            (DecisionOperationId IS NOT NULL AND
             DecisionOperationId <> '00000000-0000-0000-0000-000000000000')
        )
    );
END;

IF NOT EXISTS
(
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentJobDecisionIdempotencyLedger')
      AND name = N'UX_AgentJobDecisionIdempotencyLedger_JobOperation'
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_AgentJobDecisionIdempotencyLedger_JobOperation
        ON agent.AgentJobDecisionIdempotencyLedger(JobId, DecisionOperationId)
        WHERE DecisionOperationId IS NOT NULL;
END;

/* Import the single legacy decision identity as generation zero. A missing operation id is
   retained only for replay; the submission procedure will fail closed for a later generation. */
INSERT INTO agent.AgentJobDecisionIdempotencyLedger
(
    DecisionIdempotencyKeyHash, JobId, TenantIdSha256, PrincipalIdSha256,
    DecisionIdempotencyRequestHash, RetryGeneration, DecisionOperationId, CreatedAt
)
SELECT
    job.DecisionIdempotencyKeyHash, job.JobId, job.TenantIdSha256, job.PrincipalIdSha256,
    job.DecisionIdempotencyRequestHash, 0,
    NULLIF(TRY_CONVERT(uniqueidentifier,
        JSON_VALUE(job.Payload, N'$.result.approval.decisionOperationId')),
        '00000000-0000-0000-0000-000000000000'),
    COALESCE(TRY_CONVERT(datetimeoffset(7),
        JSON_VALUE(job.Payload, N'$.result.approval.decisionStartedAt')), job.UpdatedAt)
FROM agent.AgentJobs AS job
WHERE job.DecisionIdempotencyKeyHash IS NOT NULL
  AND NOT EXISTS
  (
      SELECT 1
      FROM agent.AgentJobDecisionIdempotencyLedger AS ledger
      WHERE ledger.DecisionIdempotencyKeyHash = job.DecisionIdempotencyKeyHash
  );

IF EXISTS
(
    SELECT 1
    FROM agent.AgentJobs AS job
    LEFT JOIN agent.AgentJobDecisionIdempotencyLedger AS ledger
      ON ledger.DecisionIdempotencyKeyHash = job.DecisionIdempotencyKeyHash
     AND ledger.JobId = job.JobId
     AND ledger.TenantIdSha256 = job.TenantIdSha256
     AND ledger.PrincipalIdSha256 = job.PrincipalIdSha256
     AND ledger.DecisionIdempotencyRequestHash = job.DecisionIdempotencyRequestHash
    WHERE job.DecisionIdempotencyKeyHash IS NOT NULL
      AND ledger.DecisionIdempotencyKeyHash IS NULL
)
    THROW 51314, 'Existing AgentJobs decision idempotency metadata conflicts with the durable ledger.', 1;

IF OBJECT_ID(N'agent.AgentJobEvents', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentJobEvents
    (
        JobId uniqueidentifier NOT NULL,
        Sequence bigint NOT NULL,
        Payload nvarchar(max) NOT NULL,
        CreatedAt datetimeoffset(7) NOT NULL,
        CONSTRAINT PK_AgentJobEvents PRIMARY KEY CLUSTERED (JobId, Sequence)
    );
END;

IF OBJECT_ID(N'agent.AgentJobCancellationRequests', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentJobCancellationRequests
    (
        JobId uniqueidentifier NOT NULL,
        RequestId uniqueidentifier NOT NULL,
        SchemaVersion smallint NOT NULL,
        FromStatus tinyint NOT NULL,
        ReasonCode nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        Actor nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
        RequestedAt datetimeoffset(7) NOT NULL,
        JobUpdatedAtBefore datetimeoffset(7) NOT NULL,
        LeaseOwner nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        FencingToken bigint NOT NULL,
        RequestFingerprintSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        CONSTRAINT PK_AgentJobCancellationRequests PRIMARY KEY CLUSTERED (JobId),
        CONSTRAINT UQ_AgentJobCancellationRequests_RequestId UNIQUE (RequestId),
        CONSTRAINT CK_AgentJobCancellationRequests_Identity CHECK
        (
            RequestId <> '00000000-0000-0000-0000-000000000000'
            AND SchemaVersion = 1
            AND FromStatus IN (0, 1, 2)
        ),
        CONSTRAINT CK_AgentJobCancellationRequests_ReasonActor CHECK
        (
            ReasonCode = N'job.cancellation-requested'
            AND Actor = N'system'
        ),
        CONSTRAINT CK_AgentJobCancellationRequests_Timeline CHECK
        (
            RequestedAt > JobUpdatedAtBefore
        ),
        CONSTRAINT CK_AgentJobCancellationRequests_LeaseSnapshot CHECK
        (
            FencingToken >= 0
            AND (FromStatus = 1 OR LeaseOwner IS NULL)
        ),
        CONSTRAINT CK_AgentJobCancellationRequests_Fingerprint CHECK
        (
            LEN(RequestFingerprintSha256) = 64
            AND RequestFingerprintSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        )
    );
END;

IF OBJECT_ID(N'agent.AgentJobCancellationIdempotency', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentJobCancellationIdempotency
    (
        IdempotencyKeySha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        RequestSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        JobId uniqueidentifier NOT NULL,
        SchemaVersion smallint NOT NULL,
        InitialDisposition tinyint NOT NULL,
        CancellationRequestId uniqueidentifier NULL,
        CreatedAt datetimeoffset(7) NOT NULL,
        RecordFingerprintSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        CONSTRAINT PK_AgentJobCancellationIdempotency
            PRIMARY KEY CLUSTERED (IdempotencyKeySha256),
        CONSTRAINT CK_AgentJobCancellationIdempotency_Identity CHECK
        (
            JobId <> '00000000-0000-0000-0000-000000000000'
            AND SchemaVersion = 1
            AND InitialDisposition IN (0, 2, 3)
        ),
        CONSTRAINT CK_AgentJobCancellationIdempotency_RequestBinding CHECK
        (
            (InitialDisposition = 0 AND CancellationRequestId IS NOT NULL
             AND CancellationRequestId <> '00000000-0000-0000-0000-000000000000')
            OR (InitialDisposition = 2 AND CancellationRequestId IS NULL)
            OR (InitialDisposition = 3 AND
                (CancellationRequestId IS NULL
                 OR CancellationRequestId <> '00000000-0000-0000-0000-000000000000'))
        ),
        CONSTRAINT CK_AgentJobCancellationIdempotency_HashFormats CHECK
        (
            LEN(IdempotencyKeySha256) = 64
            AND IdempotencyKeySha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            AND LEN(RequestSha256) = 64
            AND RequestSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            AND LEN(RecordFingerprintSha256) = 64
            AND RecordFingerprintSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        )
    );
END;

IF OBJECT_ID(N'agent.AgentConversationEntries', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentConversationEntries
    (
        TenantIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        PrincipalIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ConversationId uniqueidentifier NOT NULL,
        EntryId uniqueidentifier NOT NULL,
        Sequence bigint NOT NULL,
        IdempotencyKeySha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
        IdempotencyRequestSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
        Payload nvarchar(max) NOT NULL,
        CreatedAt datetimeoffset(7) NOT NULL,
        CONSTRAINT PK_AgentConversationEntries
            PRIMARY KEY CLUSTERED
                (TenantIdSha256 ASC, PrincipalIdSha256 ASC, ConversationId ASC, Sequence ASC)
            WITH (IGNORE_DUP_KEY = OFF),
        CONSTRAINT CK_AgentConversationEntries_ResourceOwner CHECK
        (
            LEN(TenantIdSha256) = 64 AND
            TenantIdSha256 NOT LIKE '%[^0-9a-f]%' AND
            LEN(PrincipalIdSha256) = 64 AND
            PrincipalIdSha256 NOT LIKE '%[^0-9a-f]%'
        )
    );
END
ELSE
BEGIN
    IF COL_LENGTH(N'agent.AgentConversationEntries', N'TenantIdSha256') IS NULL
        EXEC(N'ALTER TABLE agent.AgentConversationEntries ADD TenantIdSha256
            char(64) COLLATE Latin1_General_100_BIN2 NULL;');

    IF COL_LENGTH(N'agent.AgentConversationEntries', N'PrincipalIdSha256') IS NULL
        EXEC(N'ALTER TABLE agent.AgentConversationEntries ADD PrincipalIdSha256
            char(64) COLLATE Latin1_General_100_BIN2 NULL;');

    IF COL_LENGTH(N'agent.AgentConversationEntries', N'IdempotencyKeySha256') IS NULL
        EXEC(N'ALTER TABLE agent.AgentConversationEntries ADD IdempotencyKeySha256
            char(64) COLLATE Latin1_General_100_BIN2 NULL;');

    IF COL_LENGTH(N'agent.AgentConversationEntries', N'IdempotencyRequestSha256') IS NULL
        EXEC(N'ALTER TABLE agent.AgentConversationEntries ADD IdempotencyRequestSha256
            char(64) COLLATE Latin1_General_100_BIN2 NULL;');

    DECLARE @AgentLegacyConversationTenantIdSha256 varchar(8000) =
        TRY_CONVERT(varchar(8000), SESSION_CONTEXT(N'AgentLegacyOwnerTenantIdSha256'));
    DECLARE @AgentLegacyConversationPrincipalIdSha256 varchar(8000) =
        TRY_CONVERT(varchar(8000), SESSION_CONTEXT(N'AgentLegacyOwnerPrincipalIdSha256'));

    EXEC sys.sp_executesql N'
        IF EXISTS
        (
            SELECT 1
            FROM agent.AgentConversationEntries
            WHERE TenantIdSha256 IS NULL OR PrincipalIdSha256 IS NULL
        )
        BEGIN
            IF @TenantIdSha256 IS NULL OR @PrincipalIdSha256 IS NULL
               OR LEN(@TenantIdSha256) <> 64
               OR @TenantIdSha256 LIKE ''%[^0-9a-f]%'' COLLATE Latin1_General_100_BIN2
               OR LEN(@PrincipalIdSha256) <> 64
               OR @PrincipalIdSha256 LIKE ''%[^0-9a-f]%'' COLLATE Latin1_General_100_BIN2
                THROW 51292, ''Existing AgentConversationEntries require explicit canonical AgentLegacyOwner tenant/principal SESSION_CONTEXT values.'', 1;

            UPDATE agent.AgentConversationEntries
            SET TenantIdSha256 = COALESCE(TenantIdSha256, @TenantIdSha256),
                PrincipalIdSha256 = COALESCE(PrincipalIdSha256, @PrincipalIdSha256)
            WHERE TenantIdSha256 IS NULL OR PrincipalIdSha256 IS NULL;
        END;

        IF EXISTS
        (
            SELECT 1
            FROM agent.AgentConversationEntries
            WHERE LEN(TenantIdSha256) <> 64
               OR TenantIdSha256 LIKE ''%[^0-9a-f]%'' COLLATE Latin1_General_100_BIN2
               OR LEN(PrincipalIdSha256) <> 64
               OR PrincipalIdSha256 LIKE ''%[^0-9a-f]%'' COLLATE Latin1_General_100_BIN2
        )
            THROW 51293, ''Cannot migrate AgentConversationEntries because existing resource-owner digests are not canonical lowercase SHA-256.'', 1;

        ALTER TABLE agent.AgentConversationEntries ALTER COLUMN TenantIdSha256
            char(64) COLLATE Latin1_General_100_BIN2 NOT NULL;
        ALTER TABLE agent.AgentConversationEntries ALTER COLUMN PrincipalIdSha256
            char(64) COLLATE Latin1_General_100_BIN2 NOT NULL;
    ',
    N'@TenantIdSha256 varchar(8000), @PrincipalIdSha256 varchar(8000)',
    @TenantIdSha256 = @AgentLegacyConversationTenantIdSha256,
    @PrincipalIdSha256 = @AgentLegacyConversationPrincipalIdSha256;
END;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentConversationEntries')
      AND name = N'CK_AgentConversationEntries_ResourceOwner'
)
    ALTER TABLE agent.AgentConversationEntries
        DROP CONSTRAINT CK_AgentConversationEntries_ResourceOwner;

EXEC sys.sp_executesql N'ALTER TABLE agent.AgentConversationEntries WITH CHECK
    ADD CONSTRAINT CK_AgentConversationEntries_ResourceOwner CHECK
    (
        LEN(TenantIdSha256) = 64 AND
        TenantIdSha256 NOT LIKE ''%[^0-9a-f]%'' AND
        LEN(PrincipalIdSha256) = 64 AND
        PrincipalIdSha256 NOT LIKE ''%[^0-9a-f]%''
    );
ALTER TABLE agent.AgentConversationEntries WITH CHECK
    CHECK CONSTRAINT CK_AgentConversationEntries_ResourceOwner;';

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentConversationEntries')
      AND name = N'CK_AgentConversationEntries_IdempotencyPair'
)
    ALTER TABLE agent.AgentConversationEntries
        DROP CONSTRAINT CK_AgentConversationEntries_IdempotencyPair;

EXEC sys.sp_executesql N'ALTER TABLE agent.AgentConversationEntries WITH CHECK
    ADD CONSTRAINT CK_AgentConversationEntries_IdempotencyPair CHECK
    (
        (IdempotencyKeySha256 IS NULL AND IdempotencyRequestSha256 IS NULL)
        OR
        (IdempotencyKeySha256 IS NOT NULL AND IdempotencyRequestSha256 IS NOT NULL)
    );
ALTER TABLE agent.AgentConversationEntries WITH CHECK
    CHECK CONSTRAINT CK_AgentConversationEntries_IdempotencyPair;';

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentConversationEntries')
      AND name = N'CK_AgentConversationEntries_IdempotencyHashFormats'
)
    ALTER TABLE agent.AgentConversationEntries
        DROP CONSTRAINT CK_AgentConversationEntries_IdempotencyHashFormats;

EXEC sys.sp_executesql N'ALTER TABLE agent.AgentConversationEntries WITH CHECK
    ADD CONSTRAINT CK_AgentConversationEntries_IdempotencyHashFormats CHECK
    (
        (IdempotencyKeySha256 IS NULL AND IdempotencyRequestSha256 IS NULL)
        OR
        (
            LEN(IdempotencyKeySha256) = 64
            AND IdempotencyKeySha256 NOT LIKE ''%[^0-9a-f]%'' COLLATE Latin1_General_100_BIN2
            AND LEN(IdempotencyRequestSha256) = 64
            AND IdempotencyRequestSha256 NOT LIKE ''%[^0-9a-f]%'' COLLATE Latin1_General_100_BIN2
        )
    );
ALTER TABLE agent.AgentConversationEntries WITH CHECK
    CHECK CONSTRAINT CK_AgentConversationEntries_IdempotencyHashFormats;';

IF EXISTS
(
    SELECT 1
    FROM sys.indexes AS i
    WHERE i.object_id = OBJECT_ID(N'agent.AgentConversationEntries')
      AND i.name = N'PK_AgentConversationEntries'
      AND
      (
          i.is_primary_key <> 1 OR i.is_unique <> 1 OR i.type <> 1 OR
          i.is_disabled = 1 OR i.is_hypothetical = 1 OR i.ignore_dup_key = 1 OR
          (
              SELECT COUNT(*)
              FROM sys.index_columns AS ic
              WHERE ic.object_id = i.object_id
                AND ic.index_id = i.index_id
                AND ic.key_ordinal > 0
          ) <> 4 OR
          EXISTS
          (
              SELECT 1
              FROM
              (
                  VALUES
                      (1, N'TenantIdSha256'),
                      (2, N'PrincipalIdSha256'),
                      (3, N'ConversationId'),
                      (4, N'Sequence')
              ) AS expected(KeyOrdinal, ColumnName)
              LEFT JOIN sys.index_columns AS ic
                  ON ic.object_id = i.object_id
                 AND ic.index_id = i.index_id
                 AND ic.key_ordinal = expected.KeyOrdinal
              LEFT JOIN sys.columns AS c
                  ON c.object_id = ic.object_id
                 AND c.column_id = ic.column_id
              WHERE c.name IS NULL OR c.name <> expected.ColumnName OR ic.is_descending_key = 1
          )
      )
)
    ALTER TABLE agent.AgentConversationEntries
        DROP CONSTRAINT PK_AgentConversationEntries;

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentConversationEntries')
      AND name = N'PK_AgentConversationEntries'
)
    ALTER TABLE agent.AgentConversationEntries
        ADD CONSTRAINT PK_AgentConversationEntries
        PRIMARY KEY CLUSTERED
            (TenantIdSha256 ASC, PrincipalIdSha256 ASC, ConversationId ASC, Sequence ASC)
        WITH (IGNORE_DUP_KEY = OFF);

/* Stable EntryId makes orchestrator conversation append safe to replay after Worker takeover. */
IF COL_LENGTH(N'agent.AgentConversationEntries', N'EntryId') IS NULL
    EXEC(N'ALTER TABLE agent.AgentConversationEntries ADD EntryId uniqueidentifier NULL;');

/* Dynamic SQL defers column binding when this batch has just added EntryId. */
EXEC(N'
    UPDATE agent.AgentConversationEntries
    SET EntryId = TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, ''$.id''))
    WHERE EntryId IS NULL;

    IF EXISTS
    (
        SELECT 1
        FROM agent.AgentConversationEntries
        WHERE EntryId IS NULL
           OR TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, ''$.id'')) IS NULL
           OR EntryId <> TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, ''$.id''))
    )
        THROW 51020, ''Cannot migrate conversation EntryId because a payload id is missing, invalid, or inconsistent.'', 1;

    IF EXISTS
    (
        SELECT TenantIdSha256, PrincipalIdSha256, ConversationId, EntryId
        FROM agent.AgentConversationEntries
        GROUP BY TenantIdSha256, PrincipalIdSha256, ConversationId, EntryId
        HAVING COUNT_BIG(*) > 1
    )
        THROW 51021, ''Cannot create the conversation EntryId index because duplicate owner-scoped logical entries exist.'', 1;

    ALTER TABLE agent.AgentConversationEntries
        ALTER COLUMN EntryId uniqueidentifier NOT NULL;
');

IF EXISTS
(
    SELECT 1
    FROM sys.indexes AS i
    WHERE i.object_id = OBJECT_ID(N'agent.AgentConversationEntries')
      AND i.name = N'UQ_AgentConversationEntries_EntryId'
      AND
      (
          i.is_unique <> 1 OR i.type <> 2 OR i.is_disabled = 1 OR i.is_hypothetical = 1 OR
          i.ignore_dup_key = 1 OR i.has_filter = 1 OR
          (
              SELECT COUNT(*)
              FROM sys.index_columns AS ic
              WHERE ic.object_id = i.object_id
                AND ic.index_id = i.index_id
                AND ic.key_ordinal > 0
          ) <> 4 OR
          EXISTS
          (
              SELECT 1
              FROM
              (
                  VALUES
                      (1, N'TenantIdSha256'),
                      (2, N'PrincipalIdSha256'),
                      (3, N'ConversationId'),
                      (4, N'EntryId')
              ) AS expected(KeyOrdinal, ColumnName)
              LEFT JOIN sys.index_columns AS ic
                  ON ic.object_id = i.object_id
                 AND ic.index_id = i.index_id
                 AND ic.key_ordinal = expected.KeyOrdinal
              LEFT JOIN sys.columns AS c
                  ON c.object_id = ic.object_id
                 AND c.column_id = ic.column_id
              WHERE c.name IS NULL OR c.name <> expected.ColumnName OR ic.is_descending_key = 1
          )
      )
)
    DROP INDEX UQ_AgentConversationEntries_EntryId ON agent.AgentConversationEntries;

IF NOT EXISTS
(
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentConversationEntries')
      AND name = N'UQ_AgentConversationEntries_EntryId'
)
    EXEC(N'CREATE UNIQUE NONCLUSTERED INDEX UQ_AgentConversationEntries_EntryId
        ON agent.AgentConversationEntries
            (TenantIdSha256 ASC, PrincipalIdSha256 ASC, ConversationId ASC, EntryId ASC)
        WITH (IGNORE_DUP_KEY = OFF);');

IF EXISTS
(
    SELECT 1
    FROM sys.indexes AS i
    WHERE i.object_id = OBJECT_ID(N'agent.AgentConversationEntries')
      AND i.name = N'UQ_AgentConversationEntries_IdempotencyKey'
      AND
      (
          i.is_unique <> 1 OR i.type <> 2 OR i.is_disabled = 1 OR i.is_hypothetical = 1 OR
          i.ignore_dup_key = 1 OR i.has_filter <> 1 OR
          UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
              COALESCE(i.filter_definition, N''), N'[', N''), N']', N''), N' ', N''), CHAR(9), N''), CHAR(13), N''), CHAR(10), N''))
              <> N'(IDEMPOTENCYKEYSHA256ISNOTNULL)' OR
          (
              SELECT COUNT(*)
              FROM sys.index_columns AS ic
              WHERE ic.object_id = i.object_id
                AND ic.index_id = i.index_id
                AND ic.key_ordinal > 0
          ) <> 3 OR
          EXISTS
          (
              SELECT 1
              FROM
              (
                  VALUES
                      (1, N'TenantIdSha256'),
                      (2, N'PrincipalIdSha256'),
                      (3, N'IdempotencyKeySha256')
              ) AS expected(KeyOrdinal, ColumnName)
              LEFT JOIN sys.index_columns AS ic
                  ON ic.object_id = i.object_id
                 AND ic.index_id = i.index_id
                 AND ic.key_ordinal = expected.KeyOrdinal
              LEFT JOIN sys.columns AS c
                  ON c.object_id = ic.object_id
                 AND c.column_id = ic.column_id
              WHERE c.name IS NULL OR c.name <> expected.ColumnName OR ic.is_descending_key = 1
          ) OR
          EXISTS
          (
              SELECT 1
              FROM sys.index_columns AS ic
              WHERE ic.object_id = i.object_id
                AND ic.index_id = i.index_id
                AND ic.is_included_column = 1
          )
      )
)
    DROP INDEX UQ_AgentConversationEntries_IdempotencyKey ON agent.AgentConversationEntries;

IF NOT EXISTS
(
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentConversationEntries')
      AND name = N'UQ_AgentConversationEntries_IdempotencyKey'
)
    EXEC(N'CREATE UNIQUE NONCLUSTERED INDEX UQ_AgentConversationEntries_IdempotencyKey
        ON agent.AgentConversationEntries
            (TenantIdSha256 ASC, PrincipalIdSha256 ASC, IdempotencyKeySha256 ASC)
        WHERE IdempotencyKeySha256 IS NOT NULL
        WITH (IGNORE_DUP_KEY = OFF);');

/*
    P0a action journal. Runtime code validates this contract and never creates or alters it.
    AgentJobs remains the only lease/fencing source of truth; mirrored lease values are audit metadata.
*/
IF OBJECT_ID(N'agent.AgentRunAttempts', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentRunAttempts
    (
        RunAttemptId uniqueidentifier NOT NULL,
        JobId uniqueidentifier NOT NULL,
        AttemptNo int NOT NULL,
        RunId uniqueidentifier NOT NULL,
        InputHash char(64) NOT NULL,
        JournalMode tinyint NOT NULL,
        Status tinyint NOT NULL,
        FinalizationTargetStatus tinyint NULL,
        FinalizationStartedAt datetimeoffset(7) NULL,
        OrchestratorVersion nvarchar(64) NOT NULL,
        MinimumWorkerVersion nvarchar(64) NOT NULL,
        WorkerVersion nvarchar(64) NOT NULL,
        JournalSchemaVersion smallint NOT NULL,
        WriterArtifactSchemaVersion smallint NULL,
        WriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
        LeaseOwner nvarchar(200) NULL,
        LeaseExpiresAt datetimeoffset(7) NULL,
        FencingToken bigint NOT NULL,
        MaxLlmDispatches int NOT NULL
            CONSTRAINT DF_AgentRunAttempts_MaxLlmDispatches DEFAULT (0),
        AuthorizedLlmDispatches int NOT NULL
            CONSTRAINT DF_AgentRunAttempts_AuthorizedLlmDispatches DEFAULT (0),
        LlmTokenAccountingVersion smallint NOT NULL
            CONSTRAINT DF_AgentRunAttempts_LlmTokenAccountingVersion DEFAULT (0),
        MaxLlmInputTokens bigint NOT NULL
            CONSTRAINT DF_AgentRunAttempts_MaxLlmInputTokens DEFAULT (0),
        MaxLlmOutputTokens bigint NOT NULL
            CONSTRAINT DF_AgentRunAttempts_MaxLlmOutputTokens DEFAULT (0),
        MaxLlmTotalTokens bigint NOT NULL
            CONSTRAINT DF_AgentRunAttempts_MaxLlmTotalTokens DEFAULT (0),
        ReservedLlmInputTokens bigint NOT NULL
            CONSTRAINT DF_AgentRunAttempts_ReservedLlmInputTokens DEFAULT (0),
        ReservedLlmOutputTokens bigint NOT NULL
            CONSTRAINT DF_AgentRunAttempts_ReservedLlmOutputTokens DEFAULT (0),
        ReservedLlmTotalTokens bigint NOT NULL
            CONSTRAINT DF_AgentRunAttempts_ReservedLlmTotalTokens DEFAULT (0),
        ConsumedLlmInputTokens bigint NOT NULL
            CONSTRAINT DF_AgentRunAttempts_ConsumedLlmInputTokens DEFAULT (0),
        ConsumedLlmOutputTokens bigint NOT NULL
            CONSTRAINT DF_AgentRunAttempts_ConsumedLlmOutputTokens DEFAULT (0),
        ConsumedLlmTotalTokens bigint NOT NULL
            CONSTRAINT DF_AgentRunAttempts_ConsumedLlmTotalTokens DEFAULT (0),
        StartedAt datetimeoffset(7) NOT NULL,
        DeadlineAt datetimeoffset(7) NOT NULL,
        UpdatedAt datetimeoffset(7) NOT NULL,
        CompletedAt datetimeoffset(7) NULL,
        CONSTRAINT PK_AgentRunAttempts PRIMARY KEY CLUSTERED (RunAttemptId),
        CONSTRAINT UQ_AgentRunAttempts_JobAttempt UNIQUE NONCLUSTERED (JobId, AttemptNo),
        CONSTRAINT UQ_AgentRunAttempts_JobRun UNIQUE NONCLUSTERED (JobId, RunId),
        CONSTRAINT UQ_AgentRunAttempts_ExecutionChain
            UNIQUE NONCLUSTERED (RunAttemptId, JobId, RunId),
        CONSTRAINT FK_AgentRunAttempts_AgentJobs FOREIGN KEY (JobId) REFERENCES agent.AgentJobs(JobId),
        CONSTRAINT CK_AgentRunAttempts_AttemptNo CHECK (AttemptNo > 0),
        CONSTRAINT CK_AgentRunAttempts_JournalMode CHECK (JournalMode = 1),
        CONSTRAINT CK_AgentRunAttempts_Status CHECK (Status >= 0 AND Status <= 4),
        CONSTRAINT CK_AgentRunAttempts_Finalization CHECK
        (
            (Status = 0 AND FinalizationTargetStatus IS NULL AND FinalizationStartedAt IS NULL) OR
            (FinalizationTargetStatus BETWEEN 1 AND 4 AND FinalizationStartedAt IS NOT NULL AND
                (Status = 0 OR Status = FinalizationTargetStatus))
        ),
        CONSTRAINT CK_AgentRunAttempts_Fencing CHECK (FencingToken >= 0),
        CONSTRAINT CK_AgentRunAttempts_Deadline CHECK (DeadlineAt > StartedAt),
        CONSTRAINT CK_AgentRunAttempts_WriterArtifactIdentity CHECK
        (
            (WriterArtifactSchemaVersion IS NULL AND WriterArtifactSha256 IS NULL) OR
            (WriterArtifactSchemaVersion IS NOT NULL AND WriterArtifactSha256 IS NOT NULL AND
                WriterArtifactSchemaVersion = 1 AND
                WriterArtifactSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)
        ),
        CONSTRAINT CK_AgentRunAttempts_LlmBudget CHECK
        (
            MaxLlmDispatches >= 0 AND
            AuthorizedLlmDispatches >= 0 AND
            AuthorizedLlmDispatches <= MaxLlmDispatches AND
            LlmTokenAccountingVersion IN (0, 1) AND
            MaxLlmInputTokens >= 0 AND
            MaxLlmOutputTokens >= 0 AND
            MaxLlmTotalTokens >= 0 AND
            MaxLlmTotalTokens - MaxLlmInputTokens <= MaxLlmOutputTokens AND
            ReservedLlmInputTokens >= 0 AND
            ReservedLlmOutputTokens >= 0 AND
            ReservedLlmTotalTokens >= 0 AND
            ReservedLlmInputTokens <= ReservedLlmTotalTokens AND
            ReservedLlmOutputTokens = ReservedLlmTotalTokens - ReservedLlmInputTokens AND
            ConsumedLlmInputTokens >= 0 AND
            ConsumedLlmOutputTokens >= 0 AND
            ConsumedLlmTotalTokens >= 0 AND
            ConsumedLlmInputTokens <= ConsumedLlmTotalTokens AND
            ConsumedLlmOutputTokens = ConsumedLlmTotalTokens - ConsumedLlmInputTokens AND
            ConsumedLlmInputTokens <= MaxLlmInputTokens AND
            ReservedLlmInputTokens <= MaxLlmInputTokens - ConsumedLlmInputTokens AND
            ConsumedLlmOutputTokens <= MaxLlmOutputTokens AND
            ReservedLlmOutputTokens <= MaxLlmOutputTokens - ConsumedLlmOutputTokens AND
            ConsumedLlmTotalTokens <= MaxLlmTotalTokens AND
            ReservedLlmTotalTokens <= MaxLlmTotalTokens - ConsumedLlmTotalTokens AND
            (
                (LlmTokenAccountingVersion = 0 AND
                    MaxLlmInputTokens = 0 AND MaxLlmOutputTokens = 0 AND MaxLlmTotalTokens = 0 AND
                    ReservedLlmInputTokens = 0 AND ReservedLlmOutputTokens = 0 AND ReservedLlmTotalTokens = 0 AND
                    ConsumedLlmInputTokens = 0 AND ConsumedLlmOutputTokens = 0 AND ConsumedLlmTotalTokens = 0) OR
                (LlmTokenAccountingVersion = 1 AND MaxLlmDispatches > 0 AND
                    MaxLlmInputTokens > 0 AND MaxLlmOutputTokens > 0 AND MaxLlmTotalTokens > 0)
            )
        ),
        CONSTRAINT CK_AgentRunAttempts_LeasePair CHECK
        (
            (LeaseOwner IS NULL AND LeaseExpiresAt IS NULL) OR
            (LeaseOwner IS NOT NULL AND LeaseExpiresAt IS NOT NULL)
        )
    );
END;

/* Compatible upgrade: freeze the intended terminal status before physical workspace cleanup. */
IF COL_LENGTH(N'agent.AgentRunAttempts', N'FinalizationTargetStatus') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD FinalizationTargetStatus tinyint NULL;

IF COL_LENGTH(N'agent.AgentRunAttempts', N'FinalizationStartedAt') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD FinalizationStartedAt datetimeoffset(7) NULL;

/* Backfill terminal legacy rows so the stronger lifecycle constraint can be trusted. */
UPDATE agent.AgentRunAttempts
SET FinalizationTargetStatus = Status,
    FinalizationStartedAt = COALESCE(CompletedAt, UpdatedAt)
WHERE Status BETWEEN 1 AND 4
  AND FinalizationTargetStatus IS NULL
  AND FinalizationStartedAt IS NULL;

IF EXISTS
(
    SELECT 1
    FROM agent.AgentRunAttempts
    WHERE NOT
    (
        (Status = 0 AND FinalizationTargetStatus IS NULL AND FinalizationStartedAt IS NULL) OR
        (FinalizationTargetStatus BETWEEN 1 AND 4 AND FinalizationStartedAt IS NOT NULL AND
            (Status = 0 OR Status = FinalizationTargetStatus))
    )
)
    THROW 51036, 'Cannot add the run-attempt finalization constraint because invalid lifecycle rows exist.', 1;

IF NOT EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentRunAttempts')
      AND name = N'CK_AgentRunAttempts_Finalization'
)
    ALTER TABLE agent.AgentRunAttempts WITH CHECK
        ADD CONSTRAINT CK_AgentRunAttempts_Finalization CHECK
        (
            (Status = 0 AND FinalizationTargetStatus IS NULL AND FinalizationStartedAt IS NULL) OR
            (FinalizationTargetStatus BETWEEN 1 AND 4 AND FinalizationStartedAt IS NOT NULL AND
                (Status = 0 OR Status = FinalizationTargetStatus))
        );

ALTER TABLE agent.AgentRunAttempts WITH CHECK CHECK CONSTRAINT CK_AgentRunAttempts_Finalization;

/*
    Durable run-attempt deadline upgrade. An active legacy row with no frozen deadline is unsafe:
    deriving one from deployment time would silently grant a fresh full budget, so migration fails closed.
    Terminal legacy rows are already non-executable. Backfilling exactly StartedAt + one whole second
    preserves the integer-second recovery contract without granting any executable budget.
*/
IF COL_LENGTH(N'agent.AgentRunAttempts', N'DeadlineAt') IS NULL
BEGIN
    IF EXISTS
    (
        SELECT 1
        FROM agent.AgentRunAttempts
        WHERE Status = 0
    )
        THROW 51043, 'Cannot add the durable run-attempt deadline while active legacy attempts exist.', 1;

    ALTER TABLE agent.AgentRunAttempts ADD DeadlineAt datetimeoffset(7) NULL;
END;

IF EXISTS
(
    SELECT 1
    FROM agent.AgentRunAttempts
    WHERE Status = 0
      AND DeadlineAt IS NULL
)
    THROW 51043, 'Cannot activate the durable run-attempt deadline while an active attempt has no frozen deadline.', 1;

UPDATE agent.AgentRunAttempts
SET DeadlineAt = DATEADD(SECOND, 1, StartedAt)
WHERE Status BETWEEN 1 AND 4
  AND DeadlineAt IS NULL;

IF EXISTS
(
    SELECT 1
    FROM agent.AgentRunAttempts
    WHERE DeadlineAt IS NULL
)
    THROW 51044, 'Cannot require the durable run-attempt deadline because NULL values remain.', 1;

IF EXISTS
(
    SELECT 1
    FROM agent.AgentRunAttempts
    WHERE DeadlineAt <= StartedAt
)
    THROW 51044, 'Cannot trust the durable run-attempt deadline because non-positive intervals exist.', 1;

ALTER TABLE agent.AgentRunAttempts
    ALTER COLUMN DeadlineAt datetimeoffset(7) NOT NULL;

IF EXISTS
(
    SELECT 1
    FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentRunAttempts')
      AND name = N'CK_AgentRunAttempts_Deadline'
)
    ALTER TABLE agent.AgentRunAttempts
        DROP CONSTRAINT CK_AgentRunAttempts_Deadline;

ALTER TABLE agent.AgentRunAttempts WITH CHECK
    ADD CONSTRAINT CK_AgentRunAttempts_Deadline CHECK (DeadlineAt > StartedAt);

ALTER TABLE agent.AgentRunAttempts WITH CHECK CHECK CONSTRAINT
    CK_AgentRunAttempts_Deadline;

/*
    Compatible upgrade: token-accounting version 0 means historical/unmetered. The aggregate
    token counters stay zero in version 0 and therefore never pretend that historical usage was
    measured. GetOrPrepare atomically freezes dispatch and token maxima by upgrading to version 1.
*/
IF COL_LENGTH(N'agent.AgentRunAttempts', N'MaxLlmDispatches') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD MaxLlmDispatches int NOT NULL
        CONSTRAINT DF_AgentRunAttempts_MaxLlmDispatches DEFAULT (0) WITH VALUES;

IF COL_LENGTH(N'agent.AgentRunAttempts', N'AuthorizedLlmDispatches') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD AuthorizedLlmDispatches int NOT NULL
        CONSTRAINT DF_AgentRunAttempts_AuthorizedLlmDispatches DEFAULT (0) WITH VALUES;

IF COL_LENGTH(N'agent.AgentRunAttempts', N'LlmTokenAccountingVersion') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD LlmTokenAccountingVersion smallint NOT NULL
        CONSTRAINT DF_AgentRunAttempts_LlmTokenAccountingVersion DEFAULT (0) WITH VALUES;

IF COL_LENGTH(N'agent.AgentRunAttempts', N'MaxLlmInputTokens') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD MaxLlmInputTokens bigint NOT NULL
        CONSTRAINT DF_AgentRunAttempts_MaxLlmInputTokens DEFAULT (0) WITH VALUES;

IF COL_LENGTH(N'agent.AgentRunAttempts', N'MaxLlmOutputTokens') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD MaxLlmOutputTokens bigint NOT NULL
        CONSTRAINT DF_AgentRunAttempts_MaxLlmOutputTokens DEFAULT (0) WITH VALUES;

IF COL_LENGTH(N'agent.AgentRunAttempts', N'MaxLlmTotalTokens') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD MaxLlmTotalTokens bigint NOT NULL
        CONSTRAINT DF_AgentRunAttempts_MaxLlmTotalTokens DEFAULT (0) WITH VALUES;

IF COL_LENGTH(N'agent.AgentRunAttempts', N'ReservedLlmInputTokens') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD ReservedLlmInputTokens bigint NOT NULL
        CONSTRAINT DF_AgentRunAttempts_ReservedLlmInputTokens DEFAULT (0) WITH VALUES;

IF COL_LENGTH(N'agent.AgentRunAttempts', N'ReservedLlmOutputTokens') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD ReservedLlmOutputTokens bigint NOT NULL
        CONSTRAINT DF_AgentRunAttempts_ReservedLlmOutputTokens DEFAULT (0) WITH VALUES;

IF COL_LENGTH(N'agent.AgentRunAttempts', N'ReservedLlmTotalTokens') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD ReservedLlmTotalTokens bigint NOT NULL
        CONSTRAINT DF_AgentRunAttempts_ReservedLlmTotalTokens DEFAULT (0) WITH VALUES;

IF COL_LENGTH(N'agent.AgentRunAttempts', N'ConsumedLlmInputTokens') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD ConsumedLlmInputTokens bigint NOT NULL
        CONSTRAINT DF_AgentRunAttempts_ConsumedLlmInputTokens DEFAULT (0) WITH VALUES;

IF COL_LENGTH(N'agent.AgentRunAttempts', N'ConsumedLlmOutputTokens') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD ConsumedLlmOutputTokens bigint NOT NULL
        CONSTRAINT DF_AgentRunAttempts_ConsumedLlmOutputTokens DEFAULT (0) WITH VALUES;

IF COL_LENGTH(N'agent.AgentRunAttempts', N'ConsumedLlmTotalTokens') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD ConsumedLlmTotalTokens bigint NOT NULL
        CONSTRAINT DF_AgentRunAttempts_ConsumedLlmTotalTokens DEFAULT (0) WITH VALUES;

DECLARE @AgentRunAttemptLlmDefaults TABLE
(
    ConstraintName sysname NOT NULL,
    ColumnName sysname NOT NULL
);

INSERT @AgentRunAttemptLlmDefaults (ConstraintName, ColumnName)
VALUES
    (N'DF_AgentRunAttempts_MaxLlmDispatches', N'MaxLlmDispatches'),
    (N'DF_AgentRunAttempts_AuthorizedLlmDispatches', N'AuthorizedLlmDispatches'),
    (N'DF_AgentRunAttempts_LlmTokenAccountingVersion', N'LlmTokenAccountingVersion'),
    (N'DF_AgentRunAttempts_MaxLlmInputTokens', N'MaxLlmInputTokens'),
    (N'DF_AgentRunAttempts_MaxLlmOutputTokens', N'MaxLlmOutputTokens'),
    (N'DF_AgentRunAttempts_MaxLlmTotalTokens', N'MaxLlmTotalTokens'),
    (N'DF_AgentRunAttempts_ReservedLlmInputTokens', N'ReservedLlmInputTokens'),
    (N'DF_AgentRunAttempts_ReservedLlmOutputTokens', N'ReservedLlmOutputTokens'),
    (N'DF_AgentRunAttempts_ReservedLlmTotalTokens', N'ReservedLlmTotalTokens'),
    (N'DF_AgentRunAttempts_ConsumedLlmInputTokens', N'ConsumedLlmInputTokens'),
    (N'DF_AgentRunAttempts_ConsumedLlmOutputTokens', N'ConsumedLlmOutputTokens'),
    (N'DF_AgentRunAttempts_ConsumedLlmTotalTokens', N'ConsumedLlmTotalTokens');

DECLARE @RunAttemptDefaultName sysname;
DECLARE @RunAttemptDefaultColumn sysname;
-- EXEC(string) accepts strings and variables, not inline function expressions.
DECLARE @RunAttemptDefaultSql nvarchar(max);
DECLARE RunAttemptLlmDefaultCursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT ConstraintName, ColumnName FROM @AgentRunAttemptLlmDefaults;
OPEN RunAttemptLlmDefaultCursor;
FETCH NEXT FROM RunAttemptLlmDefaultCursor INTO @RunAttemptDefaultName, @RunAttemptDefaultColumn;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF NOT EXISTS
    (
        SELECT 1 FROM sys.default_constraints AS dc
        INNER JOIN sys.columns AS c
            ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
        WHERE dc.parent_object_id = OBJECT_ID(N'agent.AgentRunAttempts')
          AND dc.name = @RunAttemptDefaultName
          AND c.name = @RunAttemptDefaultColumn
    )
    BEGIN
        SET @RunAttemptDefaultSql = N'ALTER TABLE agent.AgentRunAttempts ADD CONSTRAINT ' + QUOTENAME(@RunAttemptDefaultName) +
            N' DEFAULT (0) FOR ' + QUOTENAME(@RunAttemptDefaultColumn) + N';';
        EXEC(@RunAttemptDefaultSql);
    END;

    FETCH NEXT FROM RunAttemptLlmDefaultCursor INTO @RunAttemptDefaultName, @RunAttemptDefaultColumn;
END;
CLOSE RunAttemptLlmDefaultCursor;
DEALLOCATE RunAttemptLlmDefaultCursor;

IF EXISTS
(
    SELECT 1 FROM agent.AgentRunAttempts
    WHERE MaxLlmDispatches < 0 OR AuthorizedLlmDispatches < 0
       OR AuthorizedLlmDispatches > MaxLlmDispatches
       OR LlmTokenAccountingVersion NOT IN (0, 1)
       OR MaxLlmInputTokens < 0 OR MaxLlmOutputTokens < 0 OR MaxLlmTotalTokens < 0
       OR MaxLlmTotalTokens - MaxLlmInputTokens > MaxLlmOutputTokens
       OR ReservedLlmInputTokens < 0 OR ReservedLlmOutputTokens < 0 OR ReservedLlmTotalTokens < 0
       OR ReservedLlmInputTokens > ReservedLlmTotalTokens
       OR ReservedLlmOutputTokens <> ReservedLlmTotalTokens - ReservedLlmInputTokens
       OR ConsumedLlmInputTokens < 0 OR ConsumedLlmOutputTokens < 0 OR ConsumedLlmTotalTokens < 0
       OR ConsumedLlmInputTokens > ConsumedLlmTotalTokens
       OR ConsumedLlmOutputTokens <> ConsumedLlmTotalTokens - ConsumedLlmInputTokens
       OR ConsumedLlmInputTokens > MaxLlmInputTokens
       OR ReservedLlmInputTokens > MaxLlmInputTokens - ConsumedLlmInputTokens
       OR ConsumedLlmOutputTokens > MaxLlmOutputTokens
       OR ReservedLlmOutputTokens > MaxLlmOutputTokens - ConsumedLlmOutputTokens
       OR ConsumedLlmTotalTokens > MaxLlmTotalTokens
       OR ReservedLlmTotalTokens > MaxLlmTotalTokens - ConsumedLlmTotalTokens
       OR (LlmTokenAccountingVersion = 0 AND
           (MaxLlmInputTokens <> 0 OR MaxLlmOutputTokens <> 0 OR MaxLlmTotalTokens <> 0 OR
            ReservedLlmInputTokens <> 0 OR ReservedLlmOutputTokens <> 0 OR ReservedLlmTotalTokens <> 0 OR
            ConsumedLlmInputTokens <> 0 OR ConsumedLlmOutputTokens <> 0 OR ConsumedLlmTotalTokens <> 0))
       OR (LlmTokenAccountingVersion = 1 AND
           (MaxLlmDispatches <= 0 OR MaxLlmInputTokens <= 0 OR MaxLlmOutputTokens <= 0 OR MaxLlmTotalTokens <= 0))
)
    THROW 51030, 'Cannot add durable LLM token accounting because invalid run-attempt counters exist.', 1;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentRunAttempts')
      AND name = N'CK_AgentRunAttempts_LlmBudget'
)
    ALTER TABLE agent.AgentRunAttempts DROP CONSTRAINT CK_AgentRunAttempts_LlmBudget;

ALTER TABLE agent.AgentRunAttempts WITH CHECK
    ADD CONSTRAINT CK_AgentRunAttempts_LlmBudget CHECK
    (
        MaxLlmDispatches >= 0 AND
        AuthorizedLlmDispatches >= 0 AND
        AuthorizedLlmDispatches <= MaxLlmDispatches AND
        LlmTokenAccountingVersion IN (0, 1) AND
        MaxLlmInputTokens >= 0 AND
        MaxLlmOutputTokens >= 0 AND
        MaxLlmTotalTokens >= 0 AND
        MaxLlmTotalTokens - MaxLlmInputTokens <= MaxLlmOutputTokens AND
        ReservedLlmInputTokens >= 0 AND
        ReservedLlmOutputTokens >= 0 AND
        ReservedLlmTotalTokens >= 0 AND
        ReservedLlmInputTokens <= ReservedLlmTotalTokens AND
        ReservedLlmOutputTokens = ReservedLlmTotalTokens - ReservedLlmInputTokens AND
        ConsumedLlmInputTokens >= 0 AND
        ConsumedLlmOutputTokens >= 0 AND
        ConsumedLlmTotalTokens >= 0 AND
        ConsumedLlmInputTokens <= ConsumedLlmTotalTokens AND
        ConsumedLlmOutputTokens = ConsumedLlmTotalTokens - ConsumedLlmInputTokens AND
        ConsumedLlmInputTokens <= MaxLlmInputTokens AND
        ReservedLlmInputTokens <= MaxLlmInputTokens - ConsumedLlmInputTokens AND
        ConsumedLlmOutputTokens <= MaxLlmOutputTokens AND
        ReservedLlmOutputTokens <= MaxLlmOutputTokens - ConsumedLlmOutputTokens AND
        ConsumedLlmTotalTokens <= MaxLlmTotalTokens AND
        ReservedLlmTotalTokens <= MaxLlmTotalTokens - ConsumedLlmTotalTokens AND
        (
            (LlmTokenAccountingVersion = 0 AND
                MaxLlmInputTokens = 0 AND MaxLlmOutputTokens = 0 AND MaxLlmTotalTokens = 0 AND
                ReservedLlmInputTokens = 0 AND ReservedLlmOutputTokens = 0 AND ReservedLlmTotalTokens = 0 AND
                ConsumedLlmInputTokens = 0 AND ConsumedLlmOutputTokens = 0 AND ConsumedLlmTotalTokens = 0) OR
            (LlmTokenAccountingVersion = 1 AND MaxLlmDispatches > 0 AND
                MaxLlmInputTokens > 0 AND MaxLlmOutputTokens > 0 AND MaxLlmTotalTokens > 0)
        )
    );

ALTER TABLE agent.AgentRunAttempts WITH CHECK CHECK CONSTRAINT CK_AgentRunAttempts_LlmBudget;

/*
    Replay schema v2 slice: persist the exact content-addressed Worker artifact that created the
    run contract. Historical rows remain NULL because a digest cannot be reconstructed safely from
    a protocol version. Never invent or mass-backfill this identity.
*/
IF COL_LENGTH(N'agent.AgentRunAttempts', N'WriterArtifactSchemaVersion') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD WriterArtifactSchemaVersion smallint NULL;

IF COL_LENGTH(N'agent.AgentRunAttempts', N'WriterArtifactSha256') IS NULL
    ALTER TABLE agent.AgentRunAttempts ADD
        WriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL;

IF EXISTS
(
    SELECT 1
    FROM agent.AgentRunAttempts
    WHERE (WriterArtifactSchemaVersion IS NULL AND WriterArtifactSha256 IS NOT NULL)
       OR (WriterArtifactSchemaVersion IS NOT NULL AND WriterArtifactSha256 IS NULL)
       OR WriterArtifactSchemaVersion <> 1
       OR WriterArtifactSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
)
    THROW 51038, 'Cannot trust the run writer-artifact identity because partial or invalid values exist.', 1;

/* Rebind the constraint so deployments that briefly received the nullable-v1 predicate cannot retain
   SQL CHECK UNKNOWN semantics that accepted a NULL schema paired with a digest. */
IF EXISTS
(
    SELECT 1
    FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentRunAttempts')
      AND name = N'CK_AgentRunAttempts_WriterArtifactIdentity'
)
    ALTER TABLE agent.AgentRunAttempts
        DROP CONSTRAINT CK_AgentRunAttempts_WriterArtifactIdentity;

ALTER TABLE agent.AgentRunAttempts WITH CHECK
    ADD CONSTRAINT CK_AgentRunAttempts_WriterArtifactIdentity CHECK
    (
        (WriterArtifactSchemaVersion IS NULL AND WriterArtifactSha256 IS NULL) OR
        (WriterArtifactSchemaVersion IS NOT NULL AND WriterArtifactSha256 IS NOT NULL AND
            WriterArtifactSchemaVersion = 1 AND
            WriterArtifactSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)
    );

ALTER TABLE agent.AgentRunAttempts WITH CHECK CHECK CONSTRAINT
    CK_AgentRunAttempts_WriterArtifactIdentity;

/* Durable workspace checkpoint and fenced create-or-attach state. */
IF OBJECT_ID(N'agent.AgentWorkspaceCheckpoints', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentWorkspaceCheckpoints
    (
        WorkspaceId uniqueidentifier NOT NULL,
        RunAttemptId uniqueidentifier NOT NULL,
        JobId uniqueidentifier NOT NULL,
        RunId uniqueidentifier NOT NULL,
        AttemptNo int NOT NULL,
        Generation uniqueidentifier NOT NULL,
        CanonicalRoot nvarchar(2048) NOT NULL,
        CanonicalSourcePath nvarchar(2048) NOT NULL,
        SourceIdentity char(64) NOT NULL,
        Kind tinyint NOT NULL,
        ProjectRelativePath nvarchar(1024) NOT NULL,
        RepositoryRoot nvarchar(2048) NULL,
        RepositoryIdentity char(64) NULL,
        WorktreeRoot nvarchar(2048) NULL,
        TemporaryBranch nvarchar(512) NULL,
        BaseHeadSha nvarchar(128) NULL,
        SourceBranch nvarchar(512) NULL,
        SourceStatus nvarchar(max) NULL,
        State tinyint NOT NULL,
        MarkerHash char(64) NULL,
        CleanupMode tinyint NULL,
        CleanupBranchHeadObjectId nvarchar(128) NULL,
        FailureClass nvarchar(64) NULL,
        ErrorCode nvarchar(128) NULL,
        LastLeaseOwner nvarchar(200) NOT NULL,
        LastFencingToken bigint NOT NULL,
        CreatedAt datetimeoffset(7) NOT NULL,
        UpdatedAt datetimeoffset(7) NOT NULL,
        ActivatedAt datetimeoffset(7) NULL,
        CleanupStartedAt datetimeoffset(7) NULL,
        CleanedAt datetimeoffset(7) NULL,
        ManualRecoveryAt datetimeoffset(7) NULL,
        CONSTRAINT PK_AgentWorkspaceCheckpoints PRIMARY KEY CLUSTERED (WorkspaceId),
        CONSTRAINT UQ_AgentWorkspaceCheckpoints_RunAttempt UNIQUE NONCLUSTERED (RunAttemptId),
        CONSTRAINT FK_AgentWorkspaceCheckpoints_RunAttempt FOREIGN KEY (RunAttemptId)
            REFERENCES agent.AgentRunAttempts(RunAttemptId),
        CONSTRAINT FK_AgentWorkspaceCheckpoints_Job FOREIGN KEY (JobId)
            REFERENCES agent.AgentJobs(JobId),
        CONSTRAINT CK_AgentWorkspaceCheckpoints_AttemptNo CHECK (AttemptNo > 0),
        CONSTRAINT CK_AgentWorkspaceCheckpoints_Kind CHECK (Kind >= 0 AND Kind <= 1),
        CONSTRAINT CK_AgentWorkspaceCheckpoints_State CHECK (State >= 0 AND State <= 8),
        CONSTRAINT CK_AgentWorkspaceCheckpoints_Fencing CHECK (LastFencingToken > 0),
        CONSTRAINT CK_AgentWorkspaceCheckpoints_KindMetadata CHECK
        (
            (Kind = 0 AND RepositoryRoot IS NULL AND RepositoryIdentity IS NULL
                      AND WorktreeRoot IS NULL AND TemporaryBranch IS NULL AND BaseHeadSha IS NULL)
            OR
            (Kind = 1 AND RepositoryRoot IS NOT NULL AND RepositoryIdentity IS NOT NULL
                      AND WorktreeRoot IS NOT NULL AND TemporaryBranch IS NOT NULL AND BaseHeadSha IS NOT NULL)
        ),
        CONSTRAINT CK_AgentWorkspaceCheckpoints_MarkerState CHECK
        (
            (State NOT IN (0, 5) OR MarkerHash IS NULL)
            AND (State IN (0, 4, 5) OR MarkerHash IS NOT NULL)
        ),
        CONSTRAINT CK_AgentWorkspaceCheckpoints_RecoveryState CHECK
        (
            (State = 4 AND FailureClass = N'workspace-checkpoint' AND ErrorCode IS NOT NULL AND ManualRecoveryAt IS NOT NULL)
            OR
            (State <> 4 AND FailureClass IS NULL AND ErrorCode IS NULL AND ManualRecoveryAt IS NULL)
        ),
        CONSTRAINT CK_AgentWorkspaceCheckpoints_CleanupIntent CHECK
        (
            (CleanupStartedAt IS NULL AND CleanupMode IS NULL AND CleanupBranchHeadObjectId IS NULL)
            OR
            (
                CleanupStartedAt IS NOT NULL
                AND
                (
                    (Kind = 0 AND CleanupMode = 0 AND CleanupBranchHeadObjectId IS NULL)
                    OR
                    (Kind = 1 AND CleanupMode IN (0, 1) AND CleanupBranchHeadObjectId IS NOT NULL
                              AND LEN(CleanupBranchHeadObjectId) IN (40, 64)
                              AND CleanupBranchHeadObjectId NOT LIKE N'%[^0-9a-f]%'
                                  COLLATE Latin1_General_100_BIN2)
                )
            )
        ),
        CONSTRAINT CK_AgentWorkspaceCheckpoints_Lifecycle CHECK
        (
            (State NOT IN (0, 5) OR (ActivatedAt IS NULL AND CleanupStartedAt IS NULL AND CleanedAt IS NULL))
            AND (State IN (0, 4, 5) OR ActivatedAt IS NOT NULL)
            AND (State NOT IN (2, 3, 6, 7, 8) OR CleanupStartedAt IS NOT NULL)
            AND (State <> 3 OR CleanedAt IS NOT NULL)
            AND (State NOT IN (5, 6, 7, 8) OR Kind = 1)
            AND (State <> 8 OR CleanupMode = 0)
            AND (CleanupStartedAt IS NULL OR ActivatedAt IS NOT NULL)
            AND (CleanedAt IS NULL OR CleanupStartedAt IS NOT NULL)
            AND UpdatedAt >= CreatedAt
        )
    );
END;

IF COL_LENGTH(N'agent.AgentWorkspaceCheckpoints', N'CleanupMode') IS NULL
    ALTER TABLE agent.AgentWorkspaceCheckpoints ADD CleanupMode tinyint NULL;
IF COL_LENGTH(N'agent.AgentWorkspaceCheckpoints', N'CleanupBranchHeadObjectId') IS NULL
    ALTER TABLE agent.AgentWorkspaceCheckpoints ADD CleanupBranchHeadObjectId nvarchar(128) NULL;

/* Upgrade legacy workspace lifecycle constraints before durable physical-dispatch states are used. */
IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentWorkspaceCheckpoints')
      AND name = N'CK_AgentWorkspaceCheckpoints_State'
)
    ALTER TABLE agent.AgentWorkspaceCheckpoints DROP CONSTRAINT CK_AgentWorkspaceCheckpoints_State;
ALTER TABLE agent.AgentWorkspaceCheckpoints WITH CHECK
    ADD CONSTRAINT CK_AgentWorkspaceCheckpoints_State CHECK (State >= 0 AND State <= 8);
ALTER TABLE agent.AgentWorkspaceCheckpoints
    CHECK CONSTRAINT CK_AgentWorkspaceCheckpoints_State;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentWorkspaceCheckpoints')
      AND name = N'CK_AgentWorkspaceCheckpoints_MarkerState'
)
    ALTER TABLE agent.AgentWorkspaceCheckpoints DROP CONSTRAINT CK_AgentWorkspaceCheckpoints_MarkerState;
ALTER TABLE agent.AgentWorkspaceCheckpoints WITH CHECK
    ADD CONSTRAINT CK_AgentWorkspaceCheckpoints_MarkerState CHECK
    (
        (State NOT IN (0, 5) OR MarkerHash IS NULL)
        AND (State IN (0, 4, 5) OR MarkerHash IS NOT NULL)
    );
ALTER TABLE agent.AgentWorkspaceCheckpoints
    CHECK CONSTRAINT CK_AgentWorkspaceCheckpoints_MarkerState;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentWorkspaceCheckpoints')
      AND name = N'CK_AgentWorkspaceCheckpoints_Lifecycle'
)
    ALTER TABLE agent.AgentWorkspaceCheckpoints DROP CONSTRAINT CK_AgentWorkspaceCheckpoints_Lifecycle;
ALTER TABLE agent.AgentWorkspaceCheckpoints WITH CHECK
    ADD CONSTRAINT CK_AgentWorkspaceCheckpoints_Lifecycle CHECK
    (
        (State NOT IN (0, 5) OR (ActivatedAt IS NULL AND CleanupStartedAt IS NULL AND CleanedAt IS NULL))
        AND (State IN (0, 4, 5) OR ActivatedAt IS NOT NULL)
        AND (State NOT IN (2, 3, 6, 7, 8) OR CleanupStartedAt IS NOT NULL)
        AND (State <> 3 OR CleanedAt IS NOT NULL)
        AND (State NOT IN (5, 6, 7, 8) OR Kind = 1)
        AND (State <> 8 OR CleanupMode = 0)
        AND (CleanupStartedAt IS NULL OR ActivatedAt IS NOT NULL)
        AND (CleanedAt IS NULL OR CleanupStartedAt IS NOT NULL)
        AND UpdatedAt >= CreatedAt
    );
ALTER TABLE agent.AgentWorkspaceCheckpoints
    CHECK CONSTRAINT CK_AgentWorkspaceCheckpoints_Lifecycle;

/* Restricted-copy cleanup has no second Git side effect, so its legacy intent is unambiguous. */
UPDATE agent.AgentWorkspaceCheckpoints
SET CleanupMode = 0
WHERE Kind = 0 AND CleanupStartedAt IS NOT NULL AND CleanupMode IS NULL
  AND CleanupBranchHeadObjectId IS NULL;

/* Never derive a Git cleanup branch generation from BaseHeadSha: it may have advanced before cleanup. */
IF EXISTS
(
    SELECT 1
    FROM agent.AgentWorkspaceCheckpoints
    WHERE Kind = 1 AND CleanupStartedAt IS NOT NULL
      AND (CleanupMode IS NULL OR CleanupBranchHeadObjectId IS NULL)
)
    THROW 51031, 'Cannot enable durable Git cleanup recovery while legacy cleanup rows lack a frozen branch object ID. Drain or repair them manually before rerunning this schema.', 1;

IF EXISTS
(
    SELECT 1
    FROM agent.AgentWorkspaceCheckpoints
    WHERE
        (CleanupStartedAt IS NULL AND (CleanupMode IS NOT NULL OR CleanupBranchHeadObjectId IS NOT NULL))
        OR
        (CleanupStartedAt IS NOT NULL AND
            NOT
            (
                (Kind = 0 AND CleanupMode = 0 AND CleanupBranchHeadObjectId IS NULL)
                OR
                (Kind = 1 AND CleanupMode IN (0, 1) AND CleanupBranchHeadObjectId IS NOT NULL
                          AND LEN(CleanupBranchHeadObjectId) IN (40, 64)
                          AND CleanupBranchHeadObjectId NOT LIKE N'%[^0-9a-f]%'
                              COLLATE Latin1_General_100_BIN2)
            ))
)
    THROW 51032, 'Cannot add the durable workspace cleanup-intent constraint because invalid cleanup evidence exists.', 1;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentWorkspaceCheckpoints')
      AND name = N'CK_AgentWorkspaceCheckpoints_CleanupIntent'
)
    ALTER TABLE agent.AgentWorkspaceCheckpoints
        DROP CONSTRAINT CK_AgentWorkspaceCheckpoints_CleanupIntent;
ALTER TABLE agent.AgentWorkspaceCheckpoints WITH CHECK
    ADD CONSTRAINT CK_AgentWorkspaceCheckpoints_CleanupIntent CHECK
    (
        (CleanupStartedAt IS NULL AND CleanupMode IS NULL AND CleanupBranchHeadObjectId IS NULL)
        OR
        (
            CleanupStartedAt IS NOT NULL
            AND
            (
                (Kind = 0 AND CleanupMode = 0 AND CleanupBranchHeadObjectId IS NULL)
                OR
                (Kind = 1 AND CleanupMode IN (0, 1) AND CleanupBranchHeadObjectId IS NOT NULL
                          AND LEN(CleanupBranchHeadObjectId) IN (40, 64)
                          AND CleanupBranchHeadObjectId NOT LIKE N'%[^0-9a-f]%'
                              COLLATE Latin1_General_100_BIN2)
            )
        )
    );
ALTER TABLE agent.AgentWorkspaceCheckpoints
    CHECK CONSTRAINT CK_AgentWorkspaceCheckpoints_CleanupIntent;

IF NOT EXISTS
(
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentWorkspaceCheckpoints')
      AND name = N'IX_AgentWorkspaceCheckpoints_Resume'
)
    CREATE NONCLUSTERED INDEX IX_AgentWorkspaceCheckpoints_Resume
        ON agent.AgentWorkspaceCheckpoints(JobId, State, UpdatedAt)
        INCLUDE (RunAttemptId, Generation, LastFencingToken);
/* Durable logical Developer session baseline. Physical session paths and source content are never persisted. */
IF OBJECT_ID(N'agent.AgentDeveloperSessionCheckpoints', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentDeveloperSessionCheckpoints
    (
        SessionId uniqueidentifier NOT NULL,
        RunAttemptId uniqueidentifier NOT NULL,
        JobId uniqueidentifier NOT NULL,
        RunId uniqueidentifier NOT NULL,
        AttemptNo int NOT NULL,
        SessionGeneration uniqueidentifier NOT NULL,
        ParentWorkspaceId uniqueidentifier NOT NULL,
        ParentWorkspaceGeneration uniqueidentifier NOT NULL,
        NodeKeyHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ParentBaselineFingerprint char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        FingerprintSchemaVersion smallint NOT NULL,
        ToolSessionContractSchemaVersion smallint NULL,
        ToolSessionProtocolId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        ToolSessionProviderId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        ToolCatalogSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
        State tinyint NOT NULL,
        FailureClass nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        ErrorCode nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        TerminationCode nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        LastLeaseOwner nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        LastFencingToken bigint NOT NULL,
        CreatedAt datetimeoffset(7) NOT NULL,
        UpdatedAt datetimeoffset(7) NOT NULL,
        MaterializedAt datetimeoffset(7) NULL,
        CompletedAt datetimeoffset(7) NULL,
        ManualRecoveryAt datetimeoffset(7) NULL,
        AbortedAt datetimeoffset(7) NULL,
        CONSTRAINT PK_AgentDeveloperSessionCheckpoints PRIMARY KEY CLUSTERED (SessionId),
        CONSTRAINT UQ_AgentDeveloperSessionCheckpoints_Node UNIQUE NONCLUSTERED (RunAttemptId, NodeKeyHash),
        CONSTRAINT UQ_AgentDeveloperSessionCheckpoints_Generation UNIQUE NONCLUSTERED
            (SessionId, SessionGeneration),
        CONSTRAINT FK_AgentDeveloperSessionCheckpoints_RunAttempt FOREIGN KEY (RunAttemptId)
            REFERENCES agent.AgentRunAttempts(RunAttemptId),
        CONSTRAINT FK_AgentDeveloperSessionCheckpoints_Job FOREIGN KEY (JobId)
            REFERENCES agent.AgentJobs(JobId),
        CONSTRAINT FK_AgentDeveloperSessionCheckpoints_ParentWorkspace FOREIGN KEY (ParentWorkspaceId)
            REFERENCES agent.AgentWorkspaceCheckpoints(WorkspaceId),
        CONSTRAINT CK_AgentDeveloperSessionCheckpoints_AttemptNo CHECK (AttemptNo > 0),
        CONSTRAINT CK_AgentDeveloperSessionCheckpoints_FingerprintSchema CHECK (FingerprintSchemaVersion > 0),
        CONSTRAINT CK_AgentDeveloperSessionCheckpoints_State CHECK (State >= 0 AND State <= 4),
        CONSTRAINT CK_AgentDeveloperSessionCheckpoints_Fencing CHECK (LastFencingToken > 0),
        CONSTRAINT CK_AgentDeveloperSessionCheckpoints_HashFormat CHECK
        (
            NodeKeyHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            AND ParentBaselineFingerprint NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        ),
        CONSTRAINT CK_AgentDeveloperSessionCheckpoints_ToolSessionContract CHECK
        (
            (
                ToolSessionContractSchemaVersion IS NULL
                AND ToolSessionProtocolId IS NULL
                AND ToolSessionProviderId IS NULL
                AND ToolCatalogSha256 IS NULL
            )
            OR
            (
                ToolSessionContractSchemaVersion IS NOT NULL
                AND ToolSessionProtocolId IS NOT NULL
                AND ToolSessionProviderId IS NOT NULL
                AND ToolCatalogSha256 IS NOT NULL
                AND ToolSessionContractSchemaVersion = 1
                AND ToolSessionProtocolId = N'codingagent-tool-session/v1'
                AND ToolSessionProviderId = N'codingagent-developer-tools/in-process/v1'
                AND LEN(ToolCatalogSha256) = 64
                AND ToolCatalogSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            )
        ),
        CONSTRAINT CK_AgentDeveloperSessionCheckpoints_RecoveryState CHECK
        (
            (State = 3 AND FailureClass = N'developer-session-checkpoint'
                       AND ErrorCode IS NOT NULL AND ManualRecoveryAt IS NOT NULL)
            OR
            (State <> 3 AND FailureClass IS NULL AND ErrorCode IS NULL AND ManualRecoveryAt IS NULL)
        ),
        CONSTRAINT CK_AgentDeveloperSessionCheckpoints_TerminationState CHECK
        (
            (State = 4 AND TerminationCode IS NOT NULL AND LEN(TerminationCode) > 0 AND AbortedAt IS NOT NULL)
            OR
            (State <> 4 AND TerminationCode IS NULL AND AbortedAt IS NULL)
        ),
        CONSTRAINT CK_AgentDeveloperSessionCheckpoints_Lifecycle CHECK
        (
            (
                (State = 0 AND MaterializedAt IS NULL AND CompletedAt IS NULL)
                OR (State = 1 AND MaterializedAt IS NOT NULL AND CompletedAt IS NULL)
                OR (State = 2 AND MaterializedAt IS NOT NULL AND CompletedAt IS NOT NULL)
                OR (State = 3 AND (CompletedAt IS NULL OR MaterializedAt IS NOT NULL))
                OR (State = 4 AND CompletedAt IS NULL)
            )
            AND (MaterializedAt IS NULL OR MaterializedAt >= CreatedAt)
            AND (CompletedAt IS NULL OR CompletedAt >= COALESCE(MaterializedAt, CreatedAt))
            AND (ManualRecoveryAt IS NULL OR ManualRecoveryAt >= CreatedAt)
            AND (AbortedAt IS NULL OR AbortedAt >= COALESCE(MaterializedAt, CreatedAt))
            AND UpdatedAt >= CreatedAt
        )
    );
END;

/* Add fenced terminal-abort evidence to existing Developer session checkpoints. */
IF COL_LENGTH(N'agent.AgentDeveloperSessionCheckpoints', N'TerminationCode') IS NULL
    ALTER TABLE agent.AgentDeveloperSessionCheckpoints ADD
        TerminationCode nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;
IF COL_LENGTH(N'agent.AgentDeveloperSessionCheckpoints', N'AbortedAt') IS NULL
    ALTER TABLE agent.AgentDeveloperSessionCheckpoints ADD AbortedAt datetimeoffset(7) NULL;

/* Legacy Developer sessions remain all-NULL unknown; upgrade never backfills or defaults this envelope. */
IF COL_LENGTH(N'agent.AgentDeveloperSessionCheckpoints', N'ToolSessionContractSchemaVersion') IS NULL
    ALTER TABLE agent.AgentDeveloperSessionCheckpoints ADD ToolSessionContractSchemaVersion smallint NULL;
IF COL_LENGTH(N'agent.AgentDeveloperSessionCheckpoints', N'ToolSessionProtocolId') IS NULL
    ALTER TABLE agent.AgentDeveloperSessionCheckpoints ADD
        ToolSessionProtocolId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;
IF COL_LENGTH(N'agent.AgentDeveloperSessionCheckpoints', N'ToolSessionProviderId') IS NULL
    ALTER TABLE agent.AgentDeveloperSessionCheckpoints ADD
        ToolSessionProviderId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;
IF COL_LENGTH(N'agent.AgentDeveloperSessionCheckpoints', N'ToolCatalogSha256') IS NULL
    ALTER TABLE agent.AgentDeveloperSessionCheckpoints ADD
        ToolCatalogSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentDeveloperSessionCheckpoints')
      AND name = N'CK_AgentDeveloperSessionCheckpoints_ToolSessionContract'
)
    ALTER TABLE agent.AgentDeveloperSessionCheckpoints
        DROP CONSTRAINT CK_AgentDeveloperSessionCheckpoints_ToolSessionContract;
ALTER TABLE agent.AgentDeveloperSessionCheckpoints WITH CHECK ADD
    CONSTRAINT CK_AgentDeveloperSessionCheckpoints_ToolSessionContract CHECK
    (
        (
            ToolSessionContractSchemaVersion IS NULL
            AND ToolSessionProtocolId IS NULL
            AND ToolSessionProviderId IS NULL
            AND ToolCatalogSha256 IS NULL
        )
        OR
        (
            ToolSessionContractSchemaVersion IS NOT NULL
            AND ToolSessionProtocolId IS NOT NULL
            AND ToolSessionProviderId IS NOT NULL
            AND ToolCatalogSha256 IS NOT NULL
            AND ToolSessionContractSchemaVersion = 1
            AND ToolSessionProtocolId = N'codingagent-tool-session/v1'
            AND ToolSessionProviderId = N'codingagent-developer-tools/in-process/v1'
            AND LEN(ToolCatalogSha256) = 64
            AND ToolCatalogSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        )
    );
ALTER TABLE agent.AgentDeveloperSessionCheckpoints WITH CHECK
    CHECK CONSTRAINT CK_AgentDeveloperSessionCheckpoints_ToolSessionContract;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentDeveloperSessionCheckpoints')
      AND name = N'CK_AgentDeveloperSessionCheckpoints_State'
)
    ALTER TABLE agent.AgentDeveloperSessionCheckpoints
        DROP CONSTRAINT CK_AgentDeveloperSessionCheckpoints_State;
ALTER TABLE agent.AgentDeveloperSessionCheckpoints WITH CHECK ADD
    CONSTRAINT CK_AgentDeveloperSessionCheckpoints_State CHECK (State >= 0 AND State <= 4);
ALTER TABLE agent.AgentDeveloperSessionCheckpoints
    CHECK CONSTRAINT CK_AgentDeveloperSessionCheckpoints_State;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentDeveloperSessionCheckpoints')
      AND name = N'CK_AgentDeveloperSessionCheckpoints_TerminationState'
)
    ALTER TABLE agent.AgentDeveloperSessionCheckpoints
        DROP CONSTRAINT CK_AgentDeveloperSessionCheckpoints_TerminationState;
ALTER TABLE agent.AgentDeveloperSessionCheckpoints WITH CHECK ADD
    CONSTRAINT CK_AgentDeveloperSessionCheckpoints_TerminationState CHECK
    (
        (State = 4 AND TerminationCode IS NOT NULL AND LEN(TerminationCode) > 0 AND AbortedAt IS NOT NULL)
        OR
        (State <> 4 AND TerminationCode IS NULL AND AbortedAt IS NULL)
    );
ALTER TABLE agent.AgentDeveloperSessionCheckpoints
    CHECK CONSTRAINT CK_AgentDeveloperSessionCheckpoints_TerminationState;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentDeveloperSessionCheckpoints')
      AND name = N'CK_AgentDeveloperSessionCheckpoints_Lifecycle'
)
    ALTER TABLE agent.AgentDeveloperSessionCheckpoints
        DROP CONSTRAINT CK_AgentDeveloperSessionCheckpoints_Lifecycle;
ALTER TABLE agent.AgentDeveloperSessionCheckpoints WITH CHECK ADD
    CONSTRAINT CK_AgentDeveloperSessionCheckpoints_Lifecycle CHECK
    (
        (
            (State = 0 AND MaterializedAt IS NULL AND CompletedAt IS NULL)
            OR (State = 1 AND MaterializedAt IS NOT NULL AND CompletedAt IS NULL)
            OR (State = 2 AND MaterializedAt IS NOT NULL AND CompletedAt IS NOT NULL)
            OR (State = 3 AND (CompletedAt IS NULL OR MaterializedAt IS NOT NULL))
            OR (State = 4 AND CompletedAt IS NULL)
        )
        AND (MaterializedAt IS NULL OR MaterializedAt >= CreatedAt)
        AND (CompletedAt IS NULL OR CompletedAt >= COALESCE(MaterializedAt, CreatedAt))
        AND (ManualRecoveryAt IS NULL OR ManualRecoveryAt >= CreatedAt)
        AND (AbortedAt IS NULL OR AbortedAt >= COALESCE(MaterializedAt, CreatedAt))
        AND UpdatedAt >= CreatedAt
    );
ALTER TABLE agent.AgentDeveloperSessionCheckpoints
    CHECK CONSTRAINT CK_AgentDeveloperSessionCheckpoints_Lifecycle;

/* Required by generation-coupled completion artifacts and safe for existing rows because SessionId is the PK. */
IF NOT EXISTS
(
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentDeveloperSessionCheckpoints')
      AND name = N'UQ_AgentDeveloperSessionCheckpoints_Generation'
)
    ALTER TABLE agent.AgentDeveloperSessionCheckpoints
        ADD CONSTRAINT UQ_AgentDeveloperSessionCheckpoints_Generation
        UNIQUE NONCLUSTERED (SessionId, SessionGeneration);

IF NOT EXISTS
(
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentDeveloperSessionCheckpoints')
      AND name = N'IX_AgentDeveloperSessionCheckpoints_Resume'
)
    CREATE NONCLUSTERED INDEX IX_AgentDeveloperSessionCheckpoints_Resume
        ON agent.AgentDeveloperSessionCheckpoints(JobId, State, UpdatedAt)
        INCLUDE (RunAttemptId, SessionGeneration, LastFencingToken);

/* Immutable first-write-wins patch result. Runtime may SELECT and INSERT, never UPDATE or DELETE. */
IF OBJECT_ID(N'agent.AgentDeveloperSessionResults', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentDeveloperSessionResults
    (
        SessionId uniqueidentifier NOT NULL,
        SessionGeneration uniqueidentifier NOT NULL,
        SchemaVersion smallint NOT NULL,
        PatchPayload nvarchar(max) NOT NULL,
        PatchHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        LastLeaseOwner nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        LastFencingToken bigint NOT NULL,
        CreatedAt datetimeoffset(7) NOT NULL,
        CONSTRAINT PK_AgentDeveloperSessionResults PRIMARY KEY CLUSTERED (SessionId),
        CONSTRAINT FK_AgentDeveloperSessionResults_CheckpointGeneration FOREIGN KEY
            (SessionId, SessionGeneration)
            REFERENCES agent.AgentDeveloperSessionCheckpoints(SessionId, SessionGeneration),
        CONSTRAINT CK_AgentDeveloperSessionResults_SchemaVersion CHECK (SchemaVersion > 0),
        CONSTRAINT CK_AgentDeveloperSessionResults_HashFormat CHECK
        (
            PatchHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        ),
        CONSTRAINT CK_AgentDeveloperSessionResults_PayloadLimit CHECK
        (
            DATALENGTH(PatchPayload) <= 4000000
        ),
        CONSTRAINT CK_AgentDeveloperSessionResults_Fencing CHECK (LastFencingToken > 0)
    );
END;

/* Private, append-only Developer LLM-round journal. Payloads may contain source code and command output. */
IF OBJECT_ID(N'agent.AgentDeveloperSessionSteps', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentDeveloperSessionSteps
    (
        SessionId uniqueidentifier NOT NULL,
        SessionGeneration uniqueidentifier NOT NULL,
        RoundNo int NOT NULL,
        SchemaVersion smallint NOT NULL,
        State tinyint NOT NULL,
        PromptPayload nvarchar(max) NOT NULL,
        PromptHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ActionType nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        ActionPayload nvarchar(max) NULL,
        ActionHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
        ObservationPayload nvarchar(max) NULL,
        ObservationHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
        ActionCounted bit NULL,
        LlmCalls int NULL,
        ReadFiles int NULL,
        Searches int NULL,
        Writes int NULL,
        Builds int NULL,
        Tests int NULL,
        TeamMessages int NULL,
        RepeatedActionCount int NULL,
        NoProgressCount int NULL,
        DiffInspected bit NULL,
        HasChanges bit NULL,
        LastLeaseOwner nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        LastFencingToken bigint NOT NULL,
        CreatedAt datetimeoffset(7) NOT NULL,
        UpdatedAt datetimeoffset(7) NOT NULL,
        CompletedAt datetimeoffset(7) NULL,
        CONSTRAINT PK_AgentDeveloperSessionSteps PRIMARY KEY CLUSTERED (SessionId, RoundNo),
        CONSTRAINT FK_AgentDeveloperSessionSteps_Session FOREIGN KEY (SessionId)
            REFERENCES agent.AgentDeveloperSessionCheckpoints(SessionId),
        CONSTRAINT CK_AgentDeveloperSessionSteps_RoundNo CHECK (RoundNo > 0),
        CONSTRAINT CK_AgentDeveloperSessionSteps_SchemaVersion CHECK (SchemaVersion > 0),
        CONSTRAINT CK_AgentDeveloperSessionSteps_State CHECK (State >= 0 AND State <= 1),
        CONSTRAINT CK_AgentDeveloperSessionSteps_Fencing CHECK (LastFencingToken > 0),
        CONSTRAINT CK_AgentDeveloperSessionSteps_HashFormat CHECK
        (
            PromptHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            AND
            (
                (ActionHash IS NULL AND ObservationHash IS NULL)
                OR
                (
                    ActionHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                    AND ObservationHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                )
            )
        ),
        CONSTRAINT CK_AgentDeveloperSessionSteps_PayloadLimits CHECK
        (
            DATALENGTH(PromptPayload) <= 2000000
            AND (ActionPayload IS NULL OR DATALENGTH(ActionPayload) <= 1000000)
            AND (ObservationPayload IS NULL OR DATALENGTH(ObservationPayload) <= 1000000)
        ),
        CONSTRAINT CK_AgentDeveloperSessionSteps_CompletionState CHECK
        (
            (
                State = 0
                AND ActionType IS NULL AND ActionPayload IS NULL AND ActionHash IS NULL
                AND ObservationPayload IS NULL AND ObservationHash IS NULL
                AND ActionCounted IS NULL AND LlmCalls IS NULL AND ReadFiles IS NULL
                AND Searches IS NULL AND Writes IS NULL AND Builds IS NULL AND Tests IS NULL
                AND TeamMessages IS NULL AND RepeatedActionCount IS NULL AND NoProgressCount IS NULL
                AND DiffInspected IS NULL AND HasChanges IS NULL AND CompletedAt IS NULL
            )
            OR
            (
                State = 1
                AND ActionType IS NOT NULL AND LEN(ActionType) > 0
                AND ActionPayload IS NOT NULL AND ActionHash IS NOT NULL
                AND ObservationPayload IS NOT NULL AND ObservationHash IS NOT NULL
                AND ActionCounted IS NOT NULL AND LlmCalls IS NOT NULL AND ReadFiles IS NOT NULL
                AND Searches IS NOT NULL AND Writes IS NOT NULL AND Builds IS NOT NULL AND Tests IS NOT NULL
                AND TeamMessages IS NOT NULL AND RepeatedActionCount IS NOT NULL AND NoProgressCount IS NOT NULL
                AND DiffInspected IS NOT NULL AND HasChanges IS NOT NULL AND CompletedAt IS NOT NULL
            )
        ),
        CONSTRAINT CK_AgentDeveloperSessionSteps_Counters CHECK
        (
            State = 0
            OR
            (
                LlmCalls = RoundNo
                AND ReadFiles >= 0 AND Searches >= 0 AND Writes >= 0
                AND Builds >= 0 AND Tests >= 0 AND TeamMessages >= 0
                AND RepeatedActionCount >= 0 AND NoProgressCount >= 0
            )
        ),
        CONSTRAINT CK_AgentDeveloperSessionSteps_Lifecycle CHECK
        (
            UpdatedAt >= CreatedAt
            AND (CompletedAt IS NULL OR CompletedAt >= CreatedAt)
        )
    );
END;

/* Durable per-source integration checkpoint and side-effect evidence. */
IF OBJECT_ID(N'agent.AgentSourceIntegrations', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentSourceIntegrations
    (
        RunAttemptId uniqueidentifier NOT NULL,
        SourceId uniqueidentifier NOT NULL,
        JobId uniqueidentifier NOT NULL,
        RunId uniqueidentifier NOT NULL,
        AttemptNo int NOT NULL,
        SourceGeneration uniqueidentifier NOT NULL,
        PreTreeHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        PostTreeHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        PatchSetHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        CommitRequested bit NOT NULL,
        BaseCommitSha varchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        TargetReferenceName nvarchar(1024) COLLATE Latin1_General_100_BIN2 NULL,
        State tinyint NOT NULL,
        Revision bigint NOT NULL,
        LastLeaseOwner nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        LastFencingToken bigint NOT NULL,
        LastWorkerVersion nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        LastOrchestratorVersion nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        LastMaxLlmDispatches int NOT NULL,
        LastExpectedState tinyint NULL,
        LastTargetState tinyint NULL,
        LastTransitionLeaseOwner nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        LastTransitionFencingToken bigint NULL,
        LastTransitionWorkerVersion nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        LastTransitionOrchestratorVersion nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        LastTransitionMaxLlmDispatches int NULL,
        LastObservedTreeHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
        LastValidationHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
        LastCommitSha varchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        LastReasonCode nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        PatchAppliedTreeHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
        ValidationHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
        CommitSha varchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        RollbackTreeHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
        CompletionTreeHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
        ManualRecoveryReason nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        ManualRecoveryObservedTreeHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
        CreatedAt datetimeoffset(7) NOT NULL,
        UpdatedAt datetimeoffset(7) NOT NULL,
        CONSTRAINT PK_AgentSourceIntegrations PRIMARY KEY CLUSTERED (RunAttemptId, SourceId),
        CONSTRAINT FK_AgentSourceIntegrations_RunAttempt FOREIGN KEY (RunAttemptId)
            REFERENCES agent.AgentRunAttempts(RunAttemptId),
        CONSTRAINT FK_AgentSourceIntegrations_Job FOREIGN KEY (JobId)
            REFERENCES agent.AgentJobs(JobId),
        CONSTRAINT CK_AgentSourceIntegrations_AttemptNo CHECK (AttemptNo > 0),
        CONSTRAINT CK_AgentSourceIntegrations_State CHECK (State >= 0 AND State <= 12),
        CONSTRAINT CK_AgentSourceIntegrations_CommitDefinition CHECK
        (
            (CommitRequested = 0 AND BaseCommitSha IS NULL AND TargetReferenceName IS NULL) OR
            (CommitRequested = 1 AND BaseCommitSha IS NOT NULL AND LEN(BaseCommitSha) IN (40, 64)
                AND BaseCommitSha NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                AND
                (
                    TargetReferenceName IS NULL OR
                    TargetReferenceName = N'HEAD' OR
                    (
                        TargetReferenceName LIKE N'refs/heads/%' COLLATE Latin1_General_100_BIN2 AND
                        LEN(TargetReferenceName) BETWEEN 12 AND 1024 AND
                        TargetReferenceName NOT LIKE N'%..%' COLLATE Latin1_General_100_BIN2 AND
                        TargetReferenceName NOT LIKE N'%@{%' COLLATE Latin1_General_100_BIN2 AND
                        TargetReferenceName NOT LIKE N'%//%' COLLATE Latin1_General_100_BIN2 AND
                        TargetReferenceName NOT LIKE N'%/.%' COLLATE Latin1_General_100_BIN2 AND
                        LOWER(TargetReferenceName) NOT LIKE N'%.lock/%' COLLATE Latin1_General_100_BIN2 AND
                        LOWER(TargetReferenceName) NOT LIKE N'%.lock' COLLATE Latin1_General_100_BIN2 AND
                        RIGHT(TargetReferenceName, 1) NOT IN (N'.', N'/') AND
                        PATINDEX(N'%[' + NCHAR(1) + N'-' + NCHAR(32) + N']%',
                            TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(NCHAR(127), TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'~', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'^', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N':', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'?', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'*', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'[', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'\', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0
                    )
                ))
        ),
        CONSTRAINT CK_AgentSourceIntegrations_Revision CHECK (Revision > 0),
        CONSTRAINT CK_AgentSourceIntegrations_Fencing CHECK (LastFencingToken > 0),
        CONSTRAINT CK_AgentSourceIntegrations_Budget CHECK (LastMaxLlmDispatches > 0),
        CONSTRAINT CK_AgentSourceIntegrations_HashFormat CHECK
        (
            PreTreeHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            PostTreeHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            PatchSetHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            (LastObservedTreeHash IS NULL OR LastObservedTreeHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (LastValidationHash IS NULL OR LastValidationHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (PatchAppliedTreeHash IS NULL OR PatchAppliedTreeHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (ValidationHash IS NULL OR ValidationHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (RollbackTreeHash IS NULL OR RollbackTreeHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (CompletionTreeHash IS NULL OR CompletionTreeHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (ManualRecoveryObservedTreeHash IS NULL OR ManualRecoveryObservedTreeHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (LastCommitSha IS NULL OR (LEN(LastCommitSha) IN (40, 64) AND LastCommitSha NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)) AND
            (CommitSha IS NULL OR (LEN(CommitSha) IN (40, 64) AND CommitSha NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2))
        ),
        CONSTRAINT CK_AgentSourceIntegrations_TransitionShape CHECK
        (
            (LastTargetState IS NULL AND State = 0 AND LastExpectedState IS NULL
                AND LastTransitionLeaseOwner IS NULL AND LastTransitionFencingToken IS NULL
                AND LastTransitionWorkerVersion IS NULL AND LastTransitionOrchestratorVersion IS NULL
                AND LastTransitionMaxLlmDispatches IS NULL)
            OR
            (LastTargetState IS NOT NULL AND LastTargetState = State AND LastExpectedState IS NOT NULL
                AND LastTransitionLeaseOwner IS NOT NULL AND LastTransitionFencingToken > 0
                AND LastTransitionWorkerVersion IS NOT NULL AND LastTransitionOrchestratorVersion IS NOT NULL
                AND LastTransitionMaxLlmDispatches > 0)
        ),
        CONSTRAINT CK_AgentSourceIntegrations_TransitionEdge CHECK
        (
            LastTargetState IS NULL OR
            (LastExpectedState = 0 AND LastTargetState = 1) OR
            (LastExpectedState = 1 AND LastTargetState IN (2, 7)) OR
            (LastExpectedState = 2 AND LastTargetState IN (3, 7)) OR
            (LastExpectedState = 3 AND LastTargetState IN (4, 7)) OR
            (LastExpectedState = 4 AND
                ((LastTargetState = 5 AND CommitRequested = 1 AND TargetReferenceName IS NULL) OR
                 (LastTargetState = 11 AND CommitRequested = 1 AND TargetReferenceName IS NOT NULL) OR
                 (LastTargetState = 10 AND CommitRequested = 0) OR
                 LastTargetState = 7)) OR
            (LastExpectedState = 5 AND LastTargetState = 6 AND TargetReferenceName IS NULL) OR
            (LastExpectedState = 11 AND LastTargetState = 12 AND TargetReferenceName IS NOT NULL) OR
            (LastExpectedState = 12 AND LastTargetState = 6 AND TargetReferenceName IS NOT NULL) OR
            (LastExpectedState = 7 AND LastTargetState = 8) OR
            (LastExpectedState IN (0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 12) AND LastTargetState = 9)
        ),
        CONSTRAINT CK_AgentSourceIntegrations_TransitionEvidence CHECK
        (
            (LastTargetState IS NULL AND LastObservedTreeHash IS NULL AND LastValidationHash IS NULL
                AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState IN (1, 3, 5, 7, 11) AND LastObservedTreeHash IS NULL
                AND LastValidationHash IS NULL AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 2 AND LastObservedTreeHash = PostTreeHash
                AND LastValidationHash IS NULL AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 4 AND LastObservedTreeHash = PostTreeHash
                AND LastValidationHash IS NOT NULL AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 12 AND LastObservedTreeHash IS NULL
                AND LastValidationHash IS NULL AND LastCommitSha IS NOT NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 6 AND LastObservedTreeHash = PostTreeHash
                AND LastValidationHash IS NULL AND LastCommitSha IS NOT NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 8 AND LastObservedTreeHash = PreTreeHash
                AND LastValidationHash IS NULL AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 10 AND LastObservedTreeHash = PostTreeHash
                AND LastValidationHash IS NULL AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 9 AND LastValidationHash IS NULL AND LastCommitSha IS NULL
                AND LastReasonCode IS NOT NULL AND LEN(LastReasonCode) > 0)
        ),
        CONSTRAINT CK_AgentSourceIntegrations_AggregateEvidence CHECK
        (
            (PatchAppliedTreeHash IS NULL OR PatchAppliedTreeHash = PostTreeHash) AND
            (RollbackTreeHash IS NULL OR RollbackTreeHash = PreTreeHash) AND
            (CompletionTreeHash IS NULL OR CompletionTreeHash = PostTreeHash) AND
            (State NOT IN (2, 3, 4, 5, 6, 10, 11, 12) OR PatchAppliedTreeHash IS NOT NULL) AND
            (State NOT IN (4, 5, 6, 10, 11, 12) OR ValidationHash IS NOT NULL) AND
            (State NOT IN (5, 6, 11, 12) OR CommitRequested = 1) AND
            (State NOT IN (11, 12) OR TargetReferenceName IS NOT NULL) AND
            (State <> 10 OR CommitRequested = 0) AND
            (((State IN (6, 12) OR (State = 9 AND LastExpectedState IN (6, 12))) AND CommitSha IS NOT NULL) OR
             ((State NOT IN (6, 12) AND (State <> 9 OR LastExpectedState NOT IN (6, 12))) AND CommitSha IS NULL)) AND
            (((State = 8 OR (State = 9 AND LastExpectedState = 8)) AND RollbackTreeHash IS NOT NULL) OR
             ((State <> 8 AND (State <> 9 OR LastExpectedState <> 8)) AND RollbackTreeHash IS NULL)) AND
            (((State = 10 OR (State = 9 AND LastExpectedState = 10)) AND CompletionTreeHash IS NOT NULL) OR
             ((State <> 10 AND (State <> 9 OR LastExpectedState <> 10)) AND CompletionTreeHash IS NULL)) AND
            ((State = 9 AND ManualRecoveryReason IS NOT NULL AND LEN(ManualRecoveryReason) > 0)
                OR (State <> 9 AND ManualRecoveryReason IS NULL AND ManualRecoveryObservedTreeHash IS NULL))
        ),
        CONSTRAINT CK_AgentSourceIntegrations_Timestamps CHECK (UpdatedAt >= CreatedAt)
    );
END;

/* Add the immutable atomic-publication target to existing durable checkpoints before binding constraints. */
IF COL_LENGTH(N'agent.AgentSourceIntegrations', N'TargetReferenceName') IS NULL
    ALTER TABLE agent.AgentSourceIntegrations ADD
        TargetReferenceName nvarchar(1024) COLLATE Latin1_General_100_BIN2 NULL;
GO

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentSourceIntegrations')
      AND name = N'CK_AgentSourceIntegrations_State'
)
    ALTER TABLE agent.AgentSourceIntegrations DROP CONSTRAINT CK_AgentSourceIntegrations_State;

ALTER TABLE agent.AgentSourceIntegrations WITH CHECK ADD CONSTRAINT CK_AgentSourceIntegrations_State CHECK
(
State >= 0 AND State <= 12
);
ALTER TABLE agent.AgentSourceIntegrations CHECK CONSTRAINT CK_AgentSourceIntegrations_State;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentSourceIntegrations')
      AND name = N'CK_AgentSourceIntegrations_CommitDefinition'
)
    ALTER TABLE agent.AgentSourceIntegrations DROP CONSTRAINT CK_AgentSourceIntegrations_CommitDefinition;

ALTER TABLE agent.AgentSourceIntegrations WITH CHECK ADD CONSTRAINT CK_AgentSourceIntegrations_CommitDefinition CHECK
(
            (CommitRequested = 0 AND BaseCommitSha IS NULL AND TargetReferenceName IS NULL) OR
            (CommitRequested = 1 AND BaseCommitSha IS NOT NULL AND LEN(BaseCommitSha) IN (40, 64)
                AND BaseCommitSha NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                AND
                (
                    TargetReferenceName IS NULL OR
                    TargetReferenceName = N'HEAD' OR
                    (
                        TargetReferenceName LIKE N'refs/heads/%' COLLATE Latin1_General_100_BIN2 AND
                        LEN(TargetReferenceName) BETWEEN 12 AND 1024 AND
                        TargetReferenceName NOT LIKE N'%..%' COLLATE Latin1_General_100_BIN2 AND
                        TargetReferenceName NOT LIKE N'%@{%' COLLATE Latin1_General_100_BIN2 AND
                        TargetReferenceName NOT LIKE N'%//%' COLLATE Latin1_General_100_BIN2 AND
                        TargetReferenceName NOT LIKE N'%/.%' COLLATE Latin1_General_100_BIN2 AND
                        LOWER(TargetReferenceName) NOT LIKE N'%.lock/%' COLLATE Latin1_General_100_BIN2 AND
                        LOWER(TargetReferenceName) NOT LIKE N'%.lock' COLLATE Latin1_General_100_BIN2 AND
                        RIGHT(TargetReferenceName, 1) NOT IN (N'.', N'/') AND
                        PATINDEX(N'%[' + NCHAR(1) + N'-' + NCHAR(32) + N']%',
                            TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(NCHAR(127), TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'~', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'^', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N':', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'?', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'*', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'[', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'\', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0
                    )
                ))
);
ALTER TABLE agent.AgentSourceIntegrations CHECK CONSTRAINT CK_AgentSourceIntegrations_CommitDefinition;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentSourceIntegrations')
      AND name = N'CK_AgentSourceIntegrations_TransitionEdge'
)
    ALTER TABLE agent.AgentSourceIntegrations DROP CONSTRAINT CK_AgentSourceIntegrations_TransitionEdge;

ALTER TABLE agent.AgentSourceIntegrations WITH CHECK ADD CONSTRAINT CK_AgentSourceIntegrations_TransitionEdge CHECK
(
            LastTargetState IS NULL OR
            (LastExpectedState = 0 AND LastTargetState = 1) OR
            (LastExpectedState = 1 AND LastTargetState IN (2, 7)) OR
            (LastExpectedState = 2 AND LastTargetState IN (3, 7)) OR
            (LastExpectedState = 3 AND LastTargetState IN (4, 7)) OR
            (LastExpectedState = 4 AND
                ((LastTargetState = 5 AND CommitRequested = 1 AND TargetReferenceName IS NULL) OR
                 (LastTargetState = 11 AND CommitRequested = 1 AND TargetReferenceName IS NOT NULL) OR
                 (LastTargetState = 10 AND CommitRequested = 0) OR
                 LastTargetState = 7)) OR
            (LastExpectedState = 5 AND LastTargetState = 6 AND TargetReferenceName IS NULL) OR
            (LastExpectedState = 11 AND LastTargetState = 12 AND TargetReferenceName IS NOT NULL) OR
            (LastExpectedState = 12 AND LastTargetState = 6 AND TargetReferenceName IS NOT NULL) OR
            (LastExpectedState = 7 AND LastTargetState = 8) OR
            (LastExpectedState IN (0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 12) AND LastTargetState = 9)
);
ALTER TABLE agent.AgentSourceIntegrations CHECK CONSTRAINT CK_AgentSourceIntegrations_TransitionEdge;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentSourceIntegrations')
      AND name = N'CK_AgentSourceIntegrations_TransitionEvidence'
)
    ALTER TABLE agent.AgentSourceIntegrations DROP CONSTRAINT CK_AgentSourceIntegrations_TransitionEvidence;

ALTER TABLE agent.AgentSourceIntegrations WITH CHECK ADD CONSTRAINT CK_AgentSourceIntegrations_TransitionEvidence CHECK
(
            (LastTargetState IS NULL AND LastObservedTreeHash IS NULL AND LastValidationHash IS NULL
                AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState IN (1, 3, 5, 7, 11) AND LastObservedTreeHash IS NULL
                AND LastValidationHash IS NULL AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 2 AND LastObservedTreeHash = PostTreeHash
                AND LastValidationHash IS NULL AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 4 AND LastObservedTreeHash = PostTreeHash
                AND LastValidationHash IS NOT NULL AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 12 AND LastObservedTreeHash IS NULL
                AND LastValidationHash IS NULL AND LastCommitSha IS NOT NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 6 AND LastObservedTreeHash = PostTreeHash
                AND LastValidationHash IS NULL AND LastCommitSha IS NOT NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 8 AND LastObservedTreeHash = PreTreeHash
                AND LastValidationHash IS NULL AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 10 AND LastObservedTreeHash = PostTreeHash
                AND LastValidationHash IS NULL AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 9 AND LastValidationHash IS NULL AND LastCommitSha IS NULL
                AND LastReasonCode IS NOT NULL AND LEN(LastReasonCode) > 0)
);
ALTER TABLE agent.AgentSourceIntegrations CHECK CONSTRAINT CK_AgentSourceIntegrations_TransitionEvidence;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentSourceIntegrations')
      AND name = N'CK_AgentSourceIntegrations_AggregateEvidence'
)
    ALTER TABLE agent.AgentSourceIntegrations DROP CONSTRAINT CK_AgentSourceIntegrations_AggregateEvidence;

ALTER TABLE agent.AgentSourceIntegrations WITH CHECK ADD CONSTRAINT CK_AgentSourceIntegrations_AggregateEvidence CHECK
(
            (PatchAppliedTreeHash IS NULL OR PatchAppliedTreeHash = PostTreeHash) AND
            (RollbackTreeHash IS NULL OR RollbackTreeHash = PreTreeHash) AND
            (CompletionTreeHash IS NULL OR CompletionTreeHash = PostTreeHash) AND
            (State NOT IN (2, 3, 4, 5, 6, 10, 11, 12) OR PatchAppliedTreeHash IS NOT NULL) AND
            (State NOT IN (4, 5, 6, 10, 11, 12) OR ValidationHash IS NOT NULL) AND
            (State NOT IN (5, 6, 11, 12) OR CommitRequested = 1) AND
            (State NOT IN (11, 12) OR TargetReferenceName IS NOT NULL) AND
            (State <> 10 OR CommitRequested = 0) AND
            (((State IN (6, 12) OR (State = 9 AND LastExpectedState IN (6, 12))) AND CommitSha IS NOT NULL) OR
             ((State NOT IN (6, 12) AND (State <> 9 OR LastExpectedState NOT IN (6, 12))) AND CommitSha IS NULL)) AND
            (((State = 8 OR (State = 9 AND LastExpectedState = 8)) AND RollbackTreeHash IS NOT NULL) OR
             ((State <> 8 AND (State <> 9 OR LastExpectedState <> 8)) AND RollbackTreeHash IS NULL)) AND
            (((State = 10 OR (State = 9 AND LastExpectedState = 10)) AND CompletionTreeHash IS NOT NULL) OR
             ((State <> 10 AND (State <> 9 OR LastExpectedState <> 10)) AND CompletionTreeHash IS NULL)) AND
            ((State = 9 AND ManualRecoveryReason IS NOT NULL AND LEN(ManualRecoveryReason) > 0)
                OR (State <> 9 AND ManualRecoveryReason IS NULL AND ManualRecoveryObservedTreeHash IS NULL))
);
ALTER TABLE agent.AgentSourceIntegrations CHECK CONSTRAINT CK_AgentSourceIntegrations_AggregateEvidence;

IF NOT EXISTS
(
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentSourceIntegrations')
      AND name = N'IX_AgentSourceIntegrations_Resume'
)
    CREATE NONCLUSTERED INDEX IX_AgentSourceIntegrations_Resume
        ON agent.AgentSourceIntegrations(JobId, State, UpdatedAt)
        INCLUDE (RunAttemptId, SourceId, SourceGeneration, LastFencingToken);

IF OBJECT_ID(N'agent.AgentNodeExecutions', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentNodeExecutions
    (
        NodeExecutionId uniqueidentifier NOT NULL,
        RunAttemptId uniqueidentifier NOT NULL,
        NodeKey nvarchar(1024) NOT NULL,
        NodeKeyHash char(64) NOT NULL,
        NodeType nvarchar(100) NOT NULL,
        NodeAttemptNo int NOT NULL,
        Status tinyint NOT NULL,
        InputHash char(64) NOT NULL,
        InputRef nvarchar(1024) NULL,
        OutputHash char(64) NULL,
        OutputRef nvarchar(1024) NULL,
        HandlerVersion nvarchar(64) NOT NULL,
        SchemaVersion smallint NOT NULL,
        LastFencingToken bigint NOT NULL,
        PreparedAt datetimeoffset(7) NOT NULL,
        StartedAt datetimeoffset(7) NULL,
        VerifiedAt datetimeoffset(7) NULL,
        FailedAt datetimeoffset(7) NULL,
        CONSTRAINT PK_AgentNodeExecutions PRIMARY KEY CLUSTERED (NodeExecutionId),
        CONSTRAINT UQ_AgentNodeExecutions_KeyHash UNIQUE NONCLUSTERED (RunAttemptId, NodeKeyHash),
        CONSTRAINT UQ_AgentNodeExecutions_ExecutionChain
            UNIQUE NONCLUSTERED (NodeExecutionId, RunAttemptId),
        CONSTRAINT FK_AgentNodeExecutions_RunAttempt FOREIGN KEY (RunAttemptId) REFERENCES agent.AgentRunAttempts(RunAttemptId),
        CONSTRAINT CK_AgentNodeExecutions_Status CHECK (Status >= 0 AND Status <= 5),
        CONSTRAINT CK_AgentNodeExecutions_Attempt CHECK (NodeAttemptNo > 0),
        CONSTRAINT CK_AgentNodeExecutions_Fencing CHECK (LastFencingToken >= 0),
        CONSTRAINT CK_AgentNodeExecutions_Output CHECK (Status <> 2 OR OutputHash IS NOT NULL)
    );
END;

IF OBJECT_ID(N'agent.AgentActionOperations', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentActionOperations
    (
        OperationId uniqueidentifier NOT NULL,
        NodeExecutionId uniqueidentifier NOT NULL,
        ActionKey nvarchar(1024) NOT NULL,
        ActionKeyHash char(64) NOT NULL,
        ActionType nvarchar(100) NOT NULL,
        Status tinyint NOT NULL,
        ReplayClass tinyint NOT NULL,
        InputHash char(64) NOT NULL,
        InputRef nvarchar(1024) NULL,
        DispatchCount int NOT NULL,
        EventSequence int NOT NULL,
        ExternalIdentity nvarchar(512) NULL,
        OutputHash char(64) NULL,
        OutputRef nvarchar(1024) NULL,
        VerificationHash char(64) NULL,
        VerificationRef nvarchar(1024) NULL,
        FailureClass nvarchar(64) NULL,
        RetryDisposition nvarchar(64) NULL,
        ErrorCode nvarchar(128) NULL,
        ErrorRef nvarchar(1024) NULL,
        WorkerVersion nvarchar(64) NOT NULL,
        HandlerVersion nvarchar(64) NOT NULL,
        SchemaVersion smallint NOT NULL,
        ExpectedReceiptSchemaVersion smallint NULL,
        PreparedWriterArtifactSchemaVersion smallint NULL,
        PreparedWriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
        DispatchWriterArtifactSchemaVersion smallint NULL,
        DispatchWriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
        CommandExecutionContractSchemaVersion smallint NULL,
        CommandEnvironmentSchemaVersion smallint NULL,
        CommandEnvironmentSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
        CommandExecutionBackend nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL,
        CommandEnvironmentDescriptorContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        CommandBackendContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        CommandLifecycleContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        CommandCaptureContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        CommandRoutingContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        CommandToolContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        CommandTargetEnvironmentSchemaVersion smallint NULL,
        CommandTargetEnvironmentDescriptorContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        CommandTargetEnvironmentSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
        CommandToolArtifactSchemaVersion smallint NULL,
        CommandToolArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
        LastLeaseOwner nvarchar(200) NOT NULL,
        LastFencingToken bigint NOT NULL,
        PreparedAt datetimeoffset(7) NOT NULL,
        DispatchedAt datetimeoffset(7) NULL,
        ObservedAt datetimeoffset(7) NULL,
        VerifiedAt datetimeoffset(7) NULL,
        FailedAt datetimeoffset(7) NULL,
        CONSTRAINT PK_AgentActionOperations PRIMARY KEY CLUSTERED (OperationId),
        CONSTRAINT UQ_AgentActionOperations_ActionKey UNIQUE NONCLUSTERED (NodeExecutionId, ActionKeyHash),
        CONSTRAINT UQ_AgentActionOperations_ExecutionChain
            UNIQUE NONCLUSTERED (OperationId, NodeExecutionId),
        CONSTRAINT FK_AgentActionOperations_NodeExecution FOREIGN KEY (NodeExecutionId) REFERENCES agent.AgentNodeExecutions(NodeExecutionId),
        CONSTRAINT CK_AgentActionOperations_Status CHECK (Status >= 0 AND Status <= 5),
        CONSTRAINT CK_AgentActionOperations_ReplayClass CHECK (ReplayClass >= 0 AND ReplayClass <= 2),
        CONSTRAINT CK_AgentActionOperations_DispatchCount CHECK (DispatchCount >= 0),
        CONSTRAINT CK_AgentActionOperations_EventSequence CHECK (EventSequence > 0),
        CONSTRAINT CK_AgentActionOperations_Fencing CHECK (LastFencingToken >= 0),
        CONSTRAINT CK_AgentActionOperations_ExpectedReceiptSchemaVersion CHECK
        (
            ExpectedReceiptSchemaVersion IS NULL OR ExpectedReceiptSchemaVersion > 0
        ),
        CONSTRAINT CK_AgentActionOperations_CommandExecutionContract CHECK
        (
            (
                ActionType COLLATE Latin1_General_100_BIN2 <> N'process/command'
            AND CommandExecutionContractSchemaVersion IS NULL
            AND CommandEnvironmentSchemaVersion IS NULL
            AND CommandEnvironmentSha256 IS NULL
            AND CommandExecutionBackend IS NULL
            AND CommandEnvironmentDescriptorContractId IS NULL
            AND CommandBackendContractId IS NULL
            AND CommandLifecycleContractId IS NULL
            AND CommandCaptureContractId IS NULL
            AND CommandRoutingContractId IS NULL
            AND CommandToolContractId IS NULL
            AND CommandTargetEnvironmentSchemaVersion IS NULL
            AND CommandTargetEnvironmentDescriptorContractId IS NULL
            AND CommandTargetEnvironmentSha256 IS NULL
            AND CommandToolArtifactSchemaVersion IS NULL
            AND CommandToolArtifactSha256 IS NULL
        )
        OR
        (
            ActionType COLLATE Latin1_General_100_BIN2 = N'process/command'
            AND
            (
                (
                    CommandExecutionContractSchemaVersion IS NULL
                    AND CommandEnvironmentSchemaVersion IS NULL
                    AND CommandEnvironmentSha256 IS NULL
                    AND CommandExecutionBackend IS NULL
                    AND CommandEnvironmentDescriptorContractId IS NULL
                    AND CommandBackendContractId IS NULL
                    AND CommandLifecycleContractId IS NULL
                    AND CommandCaptureContractId IS NULL
                    AND CommandRoutingContractId IS NULL
                    AND CommandToolContractId IS NULL
                    AND CommandTargetEnvironmentSchemaVersion IS NULL
                    AND CommandTargetEnvironmentDescriptorContractId IS NULL
                    AND CommandTargetEnvironmentSha256 IS NULL
                    AND CommandToolArtifactSchemaVersion IS NULL
                    AND CommandToolArtifactSha256 IS NULL
                )
                OR
                (
                    CommandExecutionContractSchemaVersion IS NOT NULL
                    AND CommandEnvironmentSchemaVersion IS NOT NULL
                    AND CommandEnvironmentSha256 IS NOT NULL
                    AND CommandExecutionBackend IS NOT NULL
                    AND CommandEnvironmentDescriptorContractId IS NOT NULL
                    AND CommandBackendContractId IS NOT NULL
                    AND CommandLifecycleContractId IS NOT NULL
                    AND CommandCaptureContractId IS NOT NULL
                    AND CommandRoutingContractId IS NOT NULL
                    AND CommandToolContractId IS NOT NULL
                    AND CommandEnvironmentSchemaVersion = 2
                    AND CommandEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                        COLLATE Latin1_General_100_BIN2
                    AND
                    (
                        (
                            CommandExecutionBackend = N'host'
                            AND
                            (
                                (
                                    CommandExecutionContractSchemaVersion IN (1, 2, 3)
                                    AND CommandEnvironmentDescriptorContractId IN (
                                        N'command-execution-environment/host/v3',
                                        N'command-execution-environment/host/v4',
                                        N'command-execution-environment/host/v5')
                                )
                                OR
                                (
                                    CommandExecutionContractSchemaVersion IN (4, 5, 6, 7, 8)
                                    AND CommandEnvironmentDescriptorContractId =
                                        N'command-execution-environment/host/v5'
                                )
                            )
                            AND CommandBackendContractId = N'command-execution/host/v1'
                            AND CommandLifecycleContractId = N'command-execution-lifecycle/host-process/v1'
                            AND CommandCaptureContractId = N'command-capture/host-process/v1'
                        )
                        OR
                        (
                            CommandExecutionBackend = N'docker'
                            AND
                            (
                                (
                                    CommandExecutionContractSchemaVersion IN (1, 2, 3)
                                    AND CommandEnvironmentDescriptorContractId IN (
                                        N'command-execution-environment/docker/v7',
                                        N'command-execution-environment/docker/v8',
                                        N'command-execution-environment/docker/v9',
                                        N'command-execution-environment/docker/v10')
                                )
                                OR
                                (
                                    CommandExecutionContractSchemaVersion = 4
                                    AND CommandEnvironmentDescriptorContractId =
                                        N'command-execution-environment/docker/v7'
                                )
                                OR
                                (
                                    CommandExecutionContractSchemaVersion = 5
                                    AND CommandEnvironmentDescriptorContractId =
                                        N'command-execution-environment/docker/v8'
                                )
                                OR
                                (
                                    CommandExecutionContractSchemaVersion = 6
                                    AND CommandEnvironmentDescriptorContractId =
                                        N'command-execution-environment/docker/v9'
                                )
                                OR
                                (
                                    CommandExecutionContractSchemaVersion = 7
                                    AND CommandEnvironmentDescriptorContractId =
                                        N'command-execution-environment/docker/v10'
                                )
                                OR
                                (
                                    CommandExecutionContractSchemaVersion = 8
                                    AND CommandEnvironmentDescriptorContractId =
                                        N'command-execution-environment/docker/v11'
                                )
                            )
                            AND CommandBackendContractId = N'command-execution/docker/v5'
                            AND CommandLifecycleContractId = N'command-execution-lifecycle/docker-durable-container/v5'
                            AND CommandCaptureContractId = N'codingagent-command-capture/v1'
                        )
                    )
                    AND CommandRoutingContractId = N'command-execution-routing/dotnet-docker-otherwise-host/v1'
                    AND LEN(CommandToolContractId) > 0
                    AND CommandToolContractId NOT LIKE '%[^-0-9A-Za-z/._]%'
                        COLLATE Latin1_General_100_BIN2
                    AND
                    (
                        (
                            CommandExecutionContractSchemaVersion = 1
                            AND CommandTargetEnvironmentSchemaVersion IS NULL
                            AND CommandTargetEnvironmentDescriptorContractId IS NULL
                            AND CommandTargetEnvironmentSha256 IS NULL
                            AND CommandToolArtifactSchemaVersion IS NULL
                            AND CommandToolArtifactSha256 IS NULL
                        )
                        OR
                        (
                            CommandExecutionContractSchemaVersion = 2
                            AND CommandTargetEnvironmentSchemaVersion = 1
                            AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v1'
                            AND CommandTargetEnvironmentSha256 IS NOT NULL
                            AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                                COLLATE Latin1_General_100_BIN2
                            AND CommandToolArtifactSchemaVersion IS NULL
                            AND CommandToolArtifactSha256 IS NULL
                        )
                        OR
                        (
                            CommandExecutionContractSchemaVersion = 3
                            AND CommandTargetEnvironmentSchemaVersion = 1
                            AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v1'
                            AND CommandTargetEnvironmentSha256 IS NOT NULL
                            AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                                COLLATE Latin1_General_100_BIN2
                            AND CommandToolArtifactSchemaVersion = 1
                            AND CommandToolArtifactSha256 IS NOT NULL
                            AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                                COLLATE Latin1_General_100_BIN2
                        )
                        OR
                        (
                            CommandExecutionContractSchemaVersion = 4
                            AND CommandTargetEnvironmentSchemaVersion = 2
                            AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v2'
                            AND CommandTargetEnvironmentSha256 IS NOT NULL
                            AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                                COLLATE Latin1_General_100_BIN2
                            AND CommandToolArtifactSchemaVersion = 1
                            AND CommandToolArtifactSha256 IS NOT NULL
                            AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                                COLLATE Latin1_General_100_BIN2
                        )
                        OR
                        (
                            CommandExecutionContractSchemaVersion = 5
                            AND CommandTargetEnvironmentSchemaVersion = 3
                            AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v3'
                            AND CommandTargetEnvironmentSha256 IS NOT NULL
                            AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                                COLLATE Latin1_General_100_BIN2
                            AND CommandToolArtifactSchemaVersion = 1
                            AND CommandToolArtifactSha256 IS NOT NULL
                            AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                                COLLATE Latin1_General_100_BIN2
                        )
                        OR
                        (
                            CommandExecutionContractSchemaVersion = 6
                            AND CommandTargetEnvironmentSchemaVersion = 4
                            AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v4'
                            AND CommandTargetEnvironmentSha256 IS NOT NULL
                            AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                                COLLATE Latin1_General_100_BIN2
                            AND CommandToolArtifactSchemaVersion = 1
                            AND CommandToolArtifactSha256 IS NOT NULL
                            AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                                COLLATE Latin1_General_100_BIN2
                        )
                        OR
                        (
                            CommandExecutionContractSchemaVersion = 7
                            AND CommandTargetEnvironmentSchemaVersion = 5
                            AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v5'
                            AND CommandTargetEnvironmentSha256 IS NOT NULL
                            AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                                COLLATE Latin1_General_100_BIN2
                            AND CommandToolArtifactSchemaVersion = 1
                            AND CommandToolArtifactSha256 IS NOT NULL
                            AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                                COLLATE Latin1_General_100_BIN2
                        )
                        OR
                        (
                            CommandExecutionContractSchemaVersion = 8
                            AND CommandTargetEnvironmentSchemaVersion = 6
                            AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v6'
                            AND CommandTargetEnvironmentSha256 IS NOT NULL
                            AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                                COLLATE Latin1_General_100_BIN2
                            AND CommandToolArtifactSchemaVersion = 1
                            AND CommandToolArtifactSha256 IS NOT NULL
                            AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                                COLLATE Latin1_General_100_BIN2
                        )
                    )
                )
            )
        )
        ),
        CONSTRAINT CK_AgentActionOperations_VerifiedOutput CHECK
        (
            Status <> 3 OR (OutputHash IS NOT NULL AND VerificationHash IS NOT NULL)
        )
    );
END;

/*
   Legacy rows deliberately remain NULL: the historical writer's expected receipt contract cannot
   be reconstructed safely. New runtime writes must persist a positive value, and replay preflight
   treats NULL as a rollout blocker rather than accepting an invented backfill.
*/
IF COL_LENGTH(N'agent.AgentActionOperations', N'ExpectedReceiptSchemaVersion') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD ExpectedReceiptSchemaVersion smallint NULL;
GO

IF EXISTS
(
    SELECT 1
    FROM agent.AgentActionOperations
    WHERE ExpectedReceiptSchemaVersion IS NOT NULL
      AND ExpectedReceiptSchemaVersion <= 0
)
    THROW 51037, 'Cannot add the expected receipt contract because invalid schema versions exist.', 1;

IF NOT EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionOperations')
      AND name = N'CK_AgentActionOperations_ExpectedReceiptSchemaVersion'
)
BEGIN
    ALTER TABLE agent.AgentActionOperations WITH CHECK ADD
        CONSTRAINT CK_AgentActionOperations_ExpectedReceiptSchemaVersion CHECK
        (
            ExpectedReceiptSchemaVersion IS NULL OR ExpectedReceiptSchemaVersion > 0
        );
END;
ALTER TABLE agent.AgentActionOperations WITH CHECK CHECK CONSTRAINT
    CK_AgentActionOperations_ExpectedReceiptSchemaVersion;

/*
   Immutable physical-writer provenance. Historical rows remain NULL because deployed bytes cannot
   be reconstructed from WorkerVersion, a mutable image tag, or a protocol string. New runtime
   writes persist the exact content-addressed artifact identity at prepare and first dispatch.
*/
IF COL_LENGTH(N'agent.AgentActionOperations', N'PreparedWriterArtifactSchemaVersion') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD PreparedWriterArtifactSchemaVersion smallint NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'PreparedWriterArtifactSha256') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD PreparedWriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'DispatchWriterArtifactSchemaVersion') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD DispatchWriterArtifactSchemaVersion smallint NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'DispatchWriterArtifactSha256') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD DispatchWriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL;
GO

IF EXISTS
(
    SELECT 1
    FROM agent.AgentActionOperations
    WHERE
        (PreparedWriterArtifactSchemaVersion IS NULL AND PreparedWriterArtifactSha256 IS NOT NULL)
        OR (PreparedWriterArtifactSchemaVersion IS NOT NULL AND PreparedWriterArtifactSha256 IS NULL)
        OR (PreparedWriterArtifactSchemaVersion IS NOT NULL AND
            (PreparedWriterArtifactSchemaVersion <> 1 OR
             PreparedWriterArtifactSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2))
        OR (DispatchWriterArtifactSchemaVersion IS NULL AND DispatchWriterArtifactSha256 IS NOT NULL)
        OR (DispatchWriterArtifactSchemaVersion IS NOT NULL AND DispatchWriterArtifactSha256 IS NULL)
        OR (DispatchWriterArtifactSchemaVersion IS NOT NULL AND
            (DispatchWriterArtifactSchemaVersion <> 1 OR
             DispatchWriterArtifactSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2))
)
    THROW 51039, 'Cannot trust action-operation writer-artifact provenance because partial or invalid values exist.', 1;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionOperations')
      AND name = N'CK_AgentActionOperations_PreparedWriterArtifactIdentity'
)
    ALTER TABLE agent.AgentActionOperations DROP CONSTRAINT CK_AgentActionOperations_PreparedWriterArtifactIdentity;

ALTER TABLE agent.AgentActionOperations WITH CHECK ADD
    CONSTRAINT CK_AgentActionOperations_PreparedWriterArtifactIdentity CHECK
    (
        (PreparedWriterArtifactSchemaVersion IS NULL AND PreparedWriterArtifactSha256 IS NULL)
        OR
        (
            PreparedWriterArtifactSchemaVersion IS NOT NULL
            AND PreparedWriterArtifactSha256 IS NOT NULL
            AND PreparedWriterArtifactSchemaVersion = 1
            AND PreparedWriterArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                COLLATE Latin1_General_100_BIN2
        )
    );

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionOperations')
      AND name = N'CK_AgentActionOperations_DispatchWriterArtifactIdentity'
)
    ALTER TABLE agent.AgentActionOperations DROP CONSTRAINT CK_AgentActionOperations_DispatchWriterArtifactIdentity;

ALTER TABLE agent.AgentActionOperations WITH CHECK ADD
    CONSTRAINT CK_AgentActionOperations_DispatchWriterArtifactIdentity CHECK
    (
        (DispatchWriterArtifactSchemaVersion IS NULL AND DispatchWriterArtifactSha256 IS NULL)
        OR
        (
            DispatchWriterArtifactSchemaVersion IS NOT NULL
            AND DispatchWriterArtifactSha256 IS NOT NULL
            AND DispatchWriterArtifactSchemaVersion = 1
            AND DispatchWriterArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                COLLATE Latin1_General_100_BIN2
        )
    );

ALTER TABLE agent.AgentActionOperations WITH CHECK CHECK CONSTRAINT
    CK_AgentActionOperations_PreparedWriterArtifactIdentity,
    CK_AgentActionOperations_DispatchWriterArtifactIdentity;

/*
   Independent command execution contract evidence. Legacy command rows remain all-NULL because the
   historical environment and backend contract cannot be reconstructed safely. Schema-1 envelopes
   remain readable as terminal history and intentionally have no target-environment fields; schema-2
   envelopes require the exact target-environment contract. Partial envelopes and envelopes on
   non-command actions are rejected by the trusted CHECK constraint. Runtime and replay preflight
   fail closed on legacy all-NULL command rows and on every historical schema that is still active.
*/
IF COL_LENGTH(N'agent.AgentActionOperations', N'CommandExecutionContractSchemaVersion') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD CommandExecutionContractSchemaVersion smallint NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'CommandEnvironmentSchemaVersion') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD CommandEnvironmentSchemaVersion smallint NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'CommandEnvironmentSha256') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD CommandEnvironmentSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'CommandExecutionBackend') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD CommandExecutionBackend nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'CommandEnvironmentDescriptorContractId') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD CommandEnvironmentDescriptorContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'CommandBackendContractId') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD CommandBackendContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'CommandLifecycleContractId') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD CommandLifecycleContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'CommandCaptureContractId') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD CommandCaptureContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'CommandRoutingContractId') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD CommandRoutingContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'CommandToolContractId') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD CommandToolContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'CommandTargetEnvironmentSchemaVersion') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD CommandTargetEnvironmentSchemaVersion smallint NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'CommandTargetEnvironmentDescriptorContractId') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD CommandTargetEnvironmentDescriptorContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'CommandTargetEnvironmentSha256') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD CommandTargetEnvironmentSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'CommandToolArtifactSchemaVersion') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD CommandToolArtifactSchemaVersion smallint NULL;
IF COL_LENGTH(N'agent.AgentActionOperations', N'CommandToolArtifactSha256') IS NULL
    ALTER TABLE agent.AgentActionOperations ADD CommandToolArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL;
GO

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionOperations')
      AND name = N'CK_AgentActionOperations_CommandExecutionContract'
)
    ALTER TABLE agent.AgentActionOperations DROP CONSTRAINT CK_AgentActionOperations_CommandExecutionContract;

ALTER TABLE agent.AgentActionOperations WITH CHECK ADD
    CONSTRAINT CK_AgentActionOperations_CommandExecutionContract CHECK
    (
        (
            ActionType COLLATE Latin1_General_100_BIN2 <> N'process/command'
        AND CommandExecutionContractSchemaVersion IS NULL
        AND CommandEnvironmentSchemaVersion IS NULL
        AND CommandEnvironmentSha256 IS NULL
        AND CommandExecutionBackend IS NULL
        AND CommandEnvironmentDescriptorContractId IS NULL
        AND CommandBackendContractId IS NULL
        AND CommandLifecycleContractId IS NULL
        AND CommandCaptureContractId IS NULL
        AND CommandRoutingContractId IS NULL
        AND CommandToolContractId IS NULL
        AND CommandTargetEnvironmentSchemaVersion IS NULL
        AND CommandTargetEnvironmentDescriptorContractId IS NULL
        AND CommandTargetEnvironmentSha256 IS NULL
        AND CommandToolArtifactSchemaVersion IS NULL
        AND CommandToolArtifactSha256 IS NULL
    )
    OR
    (
        ActionType COLLATE Latin1_General_100_BIN2 = N'process/command'
        AND
        (
            (
                CommandExecutionContractSchemaVersion IS NULL
                AND CommandEnvironmentSchemaVersion IS NULL
                AND CommandEnvironmentSha256 IS NULL
                AND CommandExecutionBackend IS NULL
                AND CommandEnvironmentDescriptorContractId IS NULL
                AND CommandBackendContractId IS NULL
                AND CommandLifecycleContractId IS NULL
                AND CommandCaptureContractId IS NULL
                AND CommandRoutingContractId IS NULL
                AND CommandToolContractId IS NULL
                AND CommandTargetEnvironmentSchemaVersion IS NULL
                AND CommandTargetEnvironmentDescriptorContractId IS NULL
                AND CommandTargetEnvironmentSha256 IS NULL
                AND CommandToolArtifactSchemaVersion IS NULL
                AND CommandToolArtifactSha256 IS NULL
            )
            OR
            (
                CommandExecutionContractSchemaVersion IS NOT NULL
                AND CommandEnvironmentSchemaVersion IS NOT NULL
                AND CommandEnvironmentSha256 IS NOT NULL
                AND CommandExecutionBackend IS NOT NULL
                AND CommandEnvironmentDescriptorContractId IS NOT NULL
                AND CommandBackendContractId IS NOT NULL
                AND CommandLifecycleContractId IS NOT NULL
                AND CommandCaptureContractId IS NOT NULL
                AND CommandRoutingContractId IS NOT NULL
                AND CommandToolContractId IS NOT NULL
                AND CommandEnvironmentSchemaVersion = 2
                AND CommandEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                    COLLATE Latin1_General_100_BIN2
                AND
                (
                    (
                        CommandExecutionBackend = N'host'
                        AND
                        (
                            (
                                CommandExecutionContractSchemaVersion IN (1, 2, 3)
                                AND CommandEnvironmentDescriptorContractId IN (
                                    N'command-execution-environment/host/v3',
                                    N'command-execution-environment/host/v4',
                                    N'command-execution-environment/host/v5')
                            )
                            OR
                            (
                                CommandExecutionContractSchemaVersion IN (4, 5, 6, 7, 8)
                                AND CommandEnvironmentDescriptorContractId =
                                    N'command-execution-environment/host/v5'
                            )
                        )
                        AND CommandBackendContractId = N'command-execution/host/v1'
                        AND CommandLifecycleContractId = N'command-execution-lifecycle/host-process/v1'
                        AND CommandCaptureContractId = N'command-capture/host-process/v1'
                    )
                    OR
                    (
                        CommandExecutionBackend = N'docker'
                        AND
                        (
                            (
                                CommandExecutionContractSchemaVersion IN (1, 2, 3)
                                AND CommandEnvironmentDescriptorContractId IN (
                                    N'command-execution-environment/docker/v7',
                                    N'command-execution-environment/docker/v8',
                                    N'command-execution-environment/docker/v9',
                                    N'command-execution-environment/docker/v10')
                            )
                            OR
                            (
                                CommandExecutionContractSchemaVersion = 4
                                AND CommandEnvironmentDescriptorContractId =
                                    N'command-execution-environment/docker/v7'
                            )
                            OR
                            (
                                CommandExecutionContractSchemaVersion = 5
                                AND CommandEnvironmentDescriptorContractId =
                                    N'command-execution-environment/docker/v8'
                            )
                            OR
                            (
                                CommandExecutionContractSchemaVersion = 6
                                AND CommandEnvironmentDescriptorContractId =
                                    N'command-execution-environment/docker/v9'
                            )
                            OR
                            (
                                CommandExecutionContractSchemaVersion = 7
                                AND CommandEnvironmentDescriptorContractId =
                                    N'command-execution-environment/docker/v10'
                            )
                            OR
                            (
                                CommandExecutionContractSchemaVersion = 8
                                AND CommandEnvironmentDescriptorContractId =
                                    N'command-execution-environment/docker/v11'
                            )
                        )
                        AND CommandBackendContractId = N'command-execution/docker/v5'
                        AND CommandLifecycleContractId = N'command-execution-lifecycle/docker-durable-container/v5'
                        AND CommandCaptureContractId = N'codingagent-command-capture/v1'
                    )
                )
                AND CommandRoutingContractId = N'command-execution-routing/dotnet-docker-otherwise-host/v1'
                AND LEN(CommandToolContractId) > 0
                AND CommandToolContractId NOT LIKE '%[^-0-9A-Za-z/._]%'
                    COLLATE Latin1_General_100_BIN2
                AND
                (
                    (
                        CommandExecutionContractSchemaVersion = 1
                        AND CommandTargetEnvironmentSchemaVersion IS NULL
                        AND CommandTargetEnvironmentDescriptorContractId IS NULL
                        AND CommandTargetEnvironmentSha256 IS NULL
                        AND CommandToolArtifactSchemaVersion IS NULL
                        AND CommandToolArtifactSha256 IS NULL
                    )
                    OR
                    (
                        CommandExecutionContractSchemaVersion = 2
                        AND CommandTargetEnvironmentSchemaVersion = 1
                        AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v1'
                        AND CommandTargetEnvironmentSha256 IS NOT NULL
                        AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                            COLLATE Latin1_General_100_BIN2
                        AND CommandToolArtifactSchemaVersion IS NULL
                        AND CommandToolArtifactSha256 IS NULL
                    )
                    OR
                    (
                        CommandExecutionContractSchemaVersion = 3
                        AND CommandTargetEnvironmentSchemaVersion = 1
                        AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v1'
                        AND CommandTargetEnvironmentSha256 IS NOT NULL
                        AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                            COLLATE Latin1_General_100_BIN2
                        AND CommandToolArtifactSchemaVersion = 1
                        AND CommandToolArtifactSha256 IS NOT NULL
                        AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                            COLLATE Latin1_General_100_BIN2
                    )
                    OR
                    (
                        CommandExecutionContractSchemaVersion = 4
                        AND CommandTargetEnvironmentSchemaVersion = 2
                        AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v2'
                        AND CommandTargetEnvironmentSha256 IS NOT NULL
                        AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                            COLLATE Latin1_General_100_BIN2
                        AND CommandToolArtifactSchemaVersion = 1
                        AND CommandToolArtifactSha256 IS NOT NULL
                        AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                            COLLATE Latin1_General_100_BIN2
                    )
                    OR
                    (
                        CommandExecutionContractSchemaVersion = 5
                        AND CommandTargetEnvironmentSchemaVersion = 3
                        AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v3'
                        AND CommandTargetEnvironmentSha256 IS NOT NULL
                        AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                            COLLATE Latin1_General_100_BIN2
                        AND CommandToolArtifactSchemaVersion = 1
                        AND CommandToolArtifactSha256 IS NOT NULL
                        AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                            COLLATE Latin1_General_100_BIN2
                    )
                    OR
                    (
                        CommandExecutionContractSchemaVersion = 6
                        AND CommandTargetEnvironmentSchemaVersion = 4
                        AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v4'
                        AND CommandTargetEnvironmentSha256 IS NOT NULL
                        AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                            COLLATE Latin1_General_100_BIN2
                        AND CommandToolArtifactSchemaVersion = 1
                        AND CommandToolArtifactSha256 IS NOT NULL
                        AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                            COLLATE Latin1_General_100_BIN2
                    )
                    OR
                    (
                        CommandExecutionContractSchemaVersion = 7
                        AND CommandTargetEnvironmentSchemaVersion = 5
                        AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v5'
                        AND CommandTargetEnvironmentSha256 IS NOT NULL
                        AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                            COLLATE Latin1_General_100_BIN2
                        AND CommandToolArtifactSchemaVersion = 1
                        AND CommandToolArtifactSha256 IS NOT NULL
                        AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                            COLLATE Latin1_General_100_BIN2
                    )
                    OR
                    (
                        CommandExecutionContractSchemaVersion = 8
                        AND CommandTargetEnvironmentSchemaVersion = 6
                        AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v6'
                        AND CommandTargetEnvironmentSha256 IS NOT NULL
                        AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                            COLLATE Latin1_General_100_BIN2
                        AND CommandToolArtifactSchemaVersion = 1
                        AND CommandToolArtifactSha256 IS NOT NULL
                        AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                            COLLATE Latin1_General_100_BIN2
                    )
                )
            )
        )
    )
    );

ALTER TABLE agent.AgentActionOperations WITH CHECK CHECK CONSTRAINT
    CK_AgentActionOperations_CommandExecutionContract;

/* Composite candidate keys make the approval execution chain enforceable by foreign keys.
   They are redundant with the leading primary keys but intentionally freeze the full ownership tuple. */
IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentRunAttempts')
      AND name = N'UQ_AgentRunAttempts_ExecutionChain'
)
    CREATE UNIQUE INDEX UQ_AgentRunAttempts_ExecutionChain
        ON agent.AgentRunAttempts(RunAttemptId, JobId, RunId);

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentNodeExecutions')
      AND name = N'UQ_AgentNodeExecutions_ExecutionChain'
)
    CREATE UNIQUE INDEX UQ_AgentNodeExecutions_ExecutionChain
        ON agent.AgentNodeExecutions(NodeExecutionId, RunAttemptId);

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentActionOperations')
      AND name = N'UQ_AgentActionOperations_ExecutionChain'
)
    CREATE UNIQUE INDEX UQ_AgentActionOperations_ExecutionChain
        ON agent.AgentActionOperations(OperationId, NodeExecutionId);

/*
   Durable, exact-scope command approval records. This is an expand-only dark table:
   the runtime role is denied direct DML until the transactional approval vertical slice is enabled.
*/
IF OBJECT_ID(N'agent.AgentCommandApprovalRequests', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentCommandApprovalRequests
    (
        ApprovalId uniqueidentifier NOT NULL,
        JobId uniqueidentifier NOT NULL,
        RunId uniqueidentifier NOT NULL,
        RunAttemptId uniqueidentifier NOT NULL,
        OperationId uniqueidentifier NOT NULL,
        NodeExecutionId uniqueidentifier NOT NULL,
        Status tinyint NOT NULL,
        ProjectScopeSchemaVersion smallint NOT NULL,
        ProjectScopeSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        RequestSchemaVersion smallint NOT NULL,
        CommandFingerprintSchemaVersion smallint NOT NULL,
        CommandFingerprintSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        WorkspaceFingerprintSchemaVersion smallint NOT NULL,
        WorkspaceFingerprintSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        HardPolicySchemaVersion smallint NOT NULL,
        HardPolicySha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        AuthorizationPolicySchemaVersion smallint NOT NULL,
        AuthorizationPolicySha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ExecutionEnvironmentSchemaVersion smallint NOT NULL,
        ExecutionEnvironmentSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        TargetEnvironmentSchemaVersion smallint NOT NULL,
        TargetEnvironmentSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ToolArtifactSchemaVersion smallint NOT NULL,
        ToolArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        OperationInputHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        RequestReasonCode nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        RequestedAt datetimeoffset(7) NOT NULL,
        ExpiresAt datetimeoffset(7) NOT NULL,
        DecisionAt datetimeoffset(7) NULL,
        DecisionActor nvarchar(256) COLLATE Latin1_General_100_BIN2 NULL,
        DecisionReasonCode nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        DecisionTicketHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
        DecisionIdempotencyKeyHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
        DecisionAuthorizationSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
        ConsumedAt datetimeoffset(7) NULL,
        ConsumedLeaseOwner nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        ConsumedFencingToken bigint NULL,
        ConsumedDispatchCount int NULL,
        UpdatedAt datetimeoffset(7) NOT NULL,
        CONSTRAINT PK_AgentCommandApprovalRequests PRIMARY KEY CLUSTERED (ApprovalId),
        CONSTRAINT UQ_AgentCommandApprovalRequests_Operation UNIQUE NONCLUSTERED (OperationId),
        CONSTRAINT FK_AgentCommandApprovalRequests_Job
            FOREIGN KEY (JobId) REFERENCES agent.AgentJobs(JobId),
        CONSTRAINT FK_AgentCommandApprovalRequests_RunAttempt
            FOREIGN KEY (RunAttemptId) REFERENCES agent.AgentRunAttempts(RunAttemptId),
        CONSTRAINT FK_AgentCommandApprovalRequests_Operation
            FOREIGN KEY (OperationId) REFERENCES agent.AgentActionOperations(OperationId),
        CONSTRAINT FK_AgentCommandApprovalRequests_RunScope
            FOREIGN KEY (RunAttemptId, JobId, RunId)
            REFERENCES agent.AgentRunAttempts(RunAttemptId, JobId, RunId),
        CONSTRAINT FK_AgentCommandApprovalRequests_NodeScope
            FOREIGN KEY (NodeExecutionId, RunAttemptId)
            REFERENCES agent.AgentNodeExecutions(NodeExecutionId, RunAttemptId),
        CONSTRAINT FK_AgentCommandApprovalRequests_OperationScope
            FOREIGN KEY (OperationId, NodeExecutionId)
            REFERENCES agent.AgentActionOperations(OperationId, NodeExecutionId),
        CONSTRAINT CK_AgentCommandApprovalRequests_Status CHECK (Status >= 0 AND Status <= 5),
        CONSTRAINT CK_AgentCommandApprovalRequests_SchemaVersions CHECK
        (
            ProjectScopeSchemaVersion = 1 AND
            RequestSchemaVersion = 1 AND
            CommandFingerprintSchemaVersion > 0 AND
            WorkspaceFingerprintSchemaVersion > 0 AND
            HardPolicySchemaVersion > 0 AND
            AuthorizationPolicySchemaVersion > 0 AND
            ExecutionEnvironmentSchemaVersion > 0 AND
            TargetEnvironmentSchemaVersion > 0 AND
            ToolArtifactSchemaVersion > 0
        ),
        CONSTRAINT CK_AgentCommandApprovalRequests_HashFormats CHECK
        (
            CommandFingerprintSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            WorkspaceFingerprintSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            HardPolicySha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            AuthorizationPolicySha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            ExecutionEnvironmentSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            TargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            ToolArtifactSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            OperationInputHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            (DecisionTicketHash IS NULL OR
                DecisionTicketHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (DecisionIdempotencyKeyHash IS NULL OR
                DecisionIdempotencyKeyHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)
        ),
        CONSTRAINT CK_AgentCommandApprovalRequests_OperatorScope CHECK
        (
            ProjectScopeSchemaVersion = 1 AND
            ProjectScopeSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            (DecisionAuthorizationSha256 IS NULL OR
                DecisionAuthorizationSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)
        ),
        CONSTRAINT CK_AgentCommandApprovalRequests_ReasonCodes CHECK
        (
            LEN(RequestReasonCode) > 0 AND
            RequestReasonCode NOT LIKE '%[^-a-z0-9._:]%' COLLATE Latin1_General_100_BIN2 AND
            (
                DecisionReasonCode IS NULL OR
                (
                    LEN(DecisionReasonCode) > 0 AND
                    DecisionReasonCode NOT LIKE '%[^-a-z0-9._:]%' COLLATE Latin1_General_100_BIN2
                )
            )
        ),
        CONSTRAINT CK_AgentCommandApprovalRequests_RequestWindow CHECK
        (
            RequestedAt < ExpiresAt AND UpdatedAt >= RequestedAt
        ),
        CONSTRAINT CK_AgentCommandApprovalRequests_Lifecycle CHECK
        (
            (
                Status = 0 AND
                DecisionAt IS NULL AND DecisionActor IS NULL AND DecisionReasonCode IS NULL AND
                DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
                DecisionAuthorizationSha256 IS NULL AND
                ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
                ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL
            )
            OR
            (
                Status IN (1, 2) AND
                DecisionAt IS NOT NULL AND DecisionAt >= RequestedAt AND DecisionAt <= ExpiresAt AND
                DecisionActor IS NOT NULL AND LEN(DecisionActor) > 0 AND DecisionReasonCode IS NOT NULL AND
                DecisionIdempotencyKeyHash IS NOT NULL AND
                DecisionAuthorizationSha256 IS NOT NULL AND
                ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
                ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL AND
                UpdatedAt >= DecisionAt
            )
            OR
            (
                Status = 3 AND
                DecisionAt IS NOT NULL AND DecisionAt >= ExpiresAt AND
                DecisionActor IS NOT NULL AND DecisionActor = N'system' AND
                DecisionReasonCode IS NOT NULL AND DecisionReasonCode = N'approval.expired' AND
                DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
                DecisionAuthorizationSha256 IS NULL AND
                ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
                ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL AND
                UpdatedAt >= DecisionAt
            )
            OR
            (
                Status = 4 AND
                DecisionAt IS NOT NULL AND DecisionAt >= RequestedAt AND
                DecisionActor IS NOT NULL AND LEN(DecisionActor) > 0 AND DecisionReasonCode IS NOT NULL AND
                DecisionIdempotencyKeyHash IS NOT NULL AND
                DecisionAuthorizationSha256 IS NOT NULL AND
                ConsumedAt IS NOT NULL AND ConsumedAt >= DecisionAt AND ConsumedAt <= ExpiresAt AND
                ConsumedLeaseOwner IS NOT NULL AND LEN(ConsumedLeaseOwner) > 0 AND
                ConsumedFencingToken IS NOT NULL AND ConsumedFencingToken > 0 AND
                ConsumedDispatchCount IS NOT NULL AND ConsumedDispatchCount = 1 AND UpdatedAt >= ConsumedAt
            )
            OR
            (
                Status = 5 AND
                DecisionAt IS NOT NULL AND DecisionAt >= RequestedAt AND
                DecisionActor IS NOT NULL AND DecisionActor = N'system' AND
                DecisionReasonCode IS NOT NULL AND DecisionReasonCode = N'approval.job-cancelled' AND
                DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
                DecisionAuthorizationSha256 IS NULL AND
                ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
                ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL AND
                UpdatedAt >= DecisionAt
            )
        )
    );

    CREATE INDEX IX_AgentCommandApprovalRequests_JobStatus
        ON agent.AgentCommandApprovalRequests(JobId, Status, RequestedAt)
        INCLUDE (RunAttemptId, OperationId, ExpiresAt);

    CREATE INDEX IX_AgentCommandApprovalRequests_StatusExpiry
        ON agent.AgentCommandApprovalRequests(Status, ExpiresAt, RequestedAt)
        INCLUDE (JobId, OperationId);
END;

/* Upgrade an already-created dark table from independent identifiers to an exact execution chain.
   Existing rows are accepted only when the full Job -> RunAttempt -> Node -> Operation path matches. */
IF COL_LENGTH(N'agent.AgentCommandApprovalRequests', N'NodeExecutionId') IS NULL
    ALTER TABLE agent.AgentCommandApprovalRequests ADD NodeExecutionId uniqueidentifier NULL;

UPDATE approval WITH (UPDLOCK, HOLDLOCK)
SET NodeExecutionId = operation.NodeExecutionId
FROM agent.AgentCommandApprovalRequests AS approval
INNER JOIN agent.AgentActionOperations AS operation
    ON operation.OperationId = approval.OperationId
INNER JOIN agent.AgentNodeExecutions AS node
    ON node.NodeExecutionId = operation.NodeExecutionId
   AND node.RunAttemptId = approval.RunAttemptId
INNER JOIN agent.AgentRunAttempts AS attempt
    ON attempt.RunAttemptId = approval.RunAttemptId
   AND attempt.JobId = approval.JobId
   AND attempt.RunId = approval.RunId
WHERE approval.NodeExecutionId IS NULL;

IF EXISTS
(
    SELECT 1
    FROM agent.AgentCommandApprovalRequests AS approval
    LEFT JOIN agent.AgentActionOperations AS operation
        ON operation.OperationId = approval.OperationId
       AND operation.NodeExecutionId = approval.NodeExecutionId
    LEFT JOIN agent.AgentNodeExecutions AS node
        ON node.NodeExecutionId = approval.NodeExecutionId
       AND node.RunAttemptId = approval.RunAttemptId
    LEFT JOIN agent.AgentRunAttempts AS attempt
        ON attempt.RunAttemptId = approval.RunAttemptId
       AND attempt.JobId = approval.JobId
       AND attempt.RunId = approval.RunId
    WHERE approval.NodeExecutionId IS NULL
       OR operation.OperationId IS NULL
       OR node.NodeExecutionId IS NULL
       OR attempt.RunAttemptId IS NULL
)
    THROW 51128, 'Command approval rows do not match one exact execution ownership chain.', 1;

ALTER TABLE agent.AgentCommandApprovalRequests
    ALTER COLUMN NodeExecutionId uniqueidentifier NOT NULL;

IF OBJECT_ID(N'agent.FK_AgentCommandApprovalRequests_RunScope', N'F') IS NULL
    ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK
        ADD CONSTRAINT FK_AgentCommandApprovalRequests_RunScope
        FOREIGN KEY (RunAttemptId, JobId, RunId)
        REFERENCES agent.AgentRunAttempts(RunAttemptId, JobId, RunId);

IF OBJECT_ID(N'agent.FK_AgentCommandApprovalRequests_NodeScope', N'F') IS NULL
    ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK
        ADD CONSTRAINT FK_AgentCommandApprovalRequests_NodeScope
        FOREIGN KEY (NodeExecutionId, RunAttemptId)
        REFERENCES agent.AgentNodeExecutions(NodeExecutionId, RunAttemptId);

IF OBJECT_ID(N'agent.FK_AgentCommandApprovalRequests_OperationScope', N'F') IS NULL
    ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK
        ADD CONSTRAINT FK_AgentCommandApprovalRequests_OperationScope
        FOREIGN KEY (OperationId, NodeExecutionId)
        REFERENCES agent.AgentActionOperations(OperationId, NodeExecutionId);

ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK CHECK CONSTRAINT
    FK_AgentCommandApprovalRequests_RunScope,
    FK_AgentCommandApprovalRequests_NodeScope,
    FK_AgentCommandApprovalRequests_OperationScope;

/* Bind every approval to the stable, normalized source identity carried in the durable job payload.
   Legacy human decisions cannot be assigned a trustworthy operator authorization after the fact. */
IF COL_LENGTH(N'agent.AgentCommandApprovalRequests', N'ProjectScopeSchemaVersion') IS NULL
    ALTER TABLE agent.AgentCommandApprovalRequests ADD ProjectScopeSchemaVersion smallint NULL;

IF COL_LENGTH(N'agent.AgentCommandApprovalRequests', N'ProjectScopeSha256') IS NULL
    ALTER TABLE agent.AgentCommandApprovalRequests
        ADD ProjectScopeSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL;

IF COL_LENGTH(N'agent.AgentCommandApprovalRequests', N'DecisionAuthorizationSha256') IS NULL
    ALTER TABLE agent.AgentCommandApprovalRequests
        ADD DecisionAuthorizationSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL;

IF EXISTS
(
    SELECT 1
    FROM agent.AgentCommandApprovalRequests
    WHERE Status IN (1, 2, 4)
      AND DecisionAuthorizationSha256 IS NULL
)
    THROW 51133, 'Legacy human command approval decisions require an explicit audited authorization migration.', 1;

UPDATE approval
SET ProjectScopeSchemaVersion = 1,
    ProjectScopeSha256 = LOWER(CONVERT(char(64), HASHBYTES
    (
        'SHA2_256',
        CONVERT
        (
            varchar(max),
            (N'explicit' + NCHAR(0) + JSON_VALUE(job.Payload, N'$.request.sourceIdentity'))
                COLLATE Latin1_General_100_BIN2_UTF8
        )
    ), 2))
FROM agent.AgentCommandApprovalRequests AS approval
INNER JOIN agent.AgentJobs AS job
    ON job.JobId = approval.JobId
WHERE approval.ProjectScopeSchemaVersion IS NULL
  AND approval.ProjectScopeSha256 IS NULL
  AND ISJSON(job.Payload) = 1
  AND JSON_VALUE(job.Payload, N'$.request.sourceIdentity') IS NOT NULL
  AND LEN(JSON_VALUE(job.Payload, N'$.request.sourceIdentity')) BETWEEN 1 AND 512
  AND JSON_VALUE(job.Payload, N'$.request.sourceIdentity') =
      LTRIM(RTRIM(JSON_VALUE(job.Payload, N'$.request.sourceIdentity')));

IF EXISTS
(
    SELECT 1
    FROM agent.AgentCommandApprovalRequests
    WHERE ProjectScopeSchemaVersion IS NULL
       OR ProjectScopeSchemaVersion <> 1
       OR ProjectScopeSha256 IS NULL
       OR ProjectScopeSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
       OR
       (
           DecisionAuthorizationSha256 IS NOT NULL AND
           DecisionAuthorizationSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
       )
)
    THROW 51132, 'Command approval project scope migration requires one stable source identity per durable job.', 1;

ALTER TABLE agent.AgentCommandApprovalRequests
    ALTER COLUMN ProjectScopeSchemaVersion smallint NOT NULL;

ALTER TABLE agent.AgentCommandApprovalRequests
    ALTER COLUMN ProjectScopeSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL;

IF EXISTS
(
    SELECT 1
    FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentCommandApprovalRequests')
      AND name = N'CK_AgentCommandApprovalRequests_SchemaVersions'
)
    ALTER TABLE agent.AgentCommandApprovalRequests
        DROP CONSTRAINT CK_AgentCommandApprovalRequests_SchemaVersions;

ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK
    ADD CONSTRAINT CK_AgentCommandApprovalRequests_SchemaVersions CHECK
    (
        ProjectScopeSchemaVersion = 1 AND
        RequestSchemaVersion = 1 AND
        CommandFingerprintSchemaVersion > 0 AND
        WorkspaceFingerprintSchemaVersion > 0 AND
        HardPolicySchemaVersion > 0 AND
        AuthorizationPolicySchemaVersion > 0 AND
        ExecutionEnvironmentSchemaVersion > 0 AND
        TargetEnvironmentSchemaVersion > 0 AND
        ToolArtifactSchemaVersion > 0
    );

ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK CHECK CONSTRAINT
    CK_AgentCommandApprovalRequests_SchemaVersions;

IF EXISTS
(
    SELECT 1
    FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentCommandApprovalRequests')
      AND name = N'CK_AgentCommandApprovalRequests_OperatorScope'
)
    ALTER TABLE agent.AgentCommandApprovalRequests
        DROP CONSTRAINT CK_AgentCommandApprovalRequests_OperatorScope;

ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK
    ADD CONSTRAINT CK_AgentCommandApprovalRequests_OperatorScope CHECK
    (
        ProjectScopeSchemaVersion = 1 AND
        ProjectScopeSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
        (DecisionAuthorizationSha256 IS NULL OR
            DecisionAuthorizationSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)
    );

ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK CHECK CONSTRAINT
    CK_AgentCommandApprovalRequests_OperatorScope;

/* Expand the frozen approval status domain before enabling first-class cancellation. */
IF EXISTS
(
    SELECT 1
    FROM agent.AgentCommandApprovalRequests
    WHERE Status < 0 OR Status > 5
)
    THROW 51131, 'Cannot expand command approval status because incompatible rows exist.', 1;

IF EXISTS
(
    SELECT 1
    FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentCommandApprovalRequests')
      AND name = N'CK_AgentCommandApprovalRequests_Status'
)
    ALTER TABLE agent.AgentCommandApprovalRequests
        DROP CONSTRAINT CK_AgentCommandApprovalRequests_Status;

ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK
    ADD CONSTRAINT CK_AgentCommandApprovalRequests_Status CHECK (Status >= 0 AND Status <= 5);

ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK CHECK CONSTRAINT
    CK_AgentCommandApprovalRequests_Status;

/* Rebuild the lifecycle predicate on every deployment so legacy dark tables cannot retain
   SQL three-valued-logic gaps. CASE converts UNKNOWN to an explicit preflight failure. */
IF EXISTS
(
    SELECT 1
    FROM agent.AgentCommandApprovalRequests
    WHERE CASE WHEN
        (
            Status = 0 AND
            DecisionAt IS NULL AND DecisionActor IS NULL AND DecisionReasonCode IS NULL AND
            DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
            DecisionAuthorizationSha256 IS NULL AND
            ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
            ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL
        )
        OR
        (
            Status IN (1, 2) AND
            DecisionAt IS NOT NULL AND DecisionAt >= RequestedAt AND DecisionAt <= ExpiresAt AND
            DecisionActor IS NOT NULL AND LEN(DecisionActor) > 0 AND DecisionReasonCode IS NOT NULL AND
            DecisionIdempotencyKeyHash IS NOT NULL AND
            DecisionAuthorizationSha256 IS NOT NULL AND
            ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
            ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL AND
            UpdatedAt >= DecisionAt
        )
        OR
        (
            Status = 3 AND
            DecisionAt IS NOT NULL AND DecisionAt >= ExpiresAt AND
            DecisionActor IS NOT NULL AND DecisionActor = N'system' AND
            DecisionReasonCode IS NOT NULL AND DecisionReasonCode = N'approval.expired' AND
            DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
            DecisionAuthorizationSha256 IS NULL AND
            ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
            ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL AND
            UpdatedAt >= DecisionAt
        )
        OR
        (
            Status = 4 AND
            DecisionAt IS NOT NULL AND DecisionAt >= RequestedAt AND
            DecisionActor IS NOT NULL AND LEN(DecisionActor) > 0 AND DecisionReasonCode IS NOT NULL AND
            DecisionIdempotencyKeyHash IS NOT NULL AND
            DecisionAuthorizationSha256 IS NOT NULL AND
            ConsumedAt IS NOT NULL AND ConsumedAt >= DecisionAt AND ConsumedAt <= ExpiresAt AND
            ConsumedLeaseOwner IS NOT NULL AND LEN(ConsumedLeaseOwner) > 0 AND
            ConsumedFencingToken IS NOT NULL AND ConsumedFencingToken > 0 AND
            ConsumedDispatchCount IS NOT NULL AND ConsumedDispatchCount = 1 AND UpdatedAt >= ConsumedAt
        )
        OR
        (
            Status = 5 AND
            DecisionAt IS NOT NULL AND DecisionAt >= RequestedAt AND
            DecisionActor IS NOT NULL AND DecisionActor = N'system' AND
            DecisionReasonCode IS NOT NULL AND DecisionReasonCode = N'approval.job-cancelled' AND
            DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
            DecisionAuthorizationSha256 IS NULL AND
            ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
            ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL AND
            UpdatedAt >= DecisionAt
        )
        THEN 1 ELSE 0 END = 0
)
    THROW 51129, 'Cannot rebuild command approval lifecycle because incompatible rows exist.', 1;

IF EXISTS
(
    SELECT 1
    FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentCommandApprovalRequests')
      AND name = N'CK_AgentCommandApprovalRequests_Lifecycle'
)
    ALTER TABLE agent.AgentCommandApprovalRequests
        DROP CONSTRAINT CK_AgentCommandApprovalRequests_Lifecycle;

ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK
    ADD CONSTRAINT CK_AgentCommandApprovalRequests_Lifecycle CHECK
    (
        (
            Status = 0 AND
            DecisionAt IS NULL AND DecisionActor IS NULL AND DecisionReasonCode IS NULL AND
            DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
            DecisionAuthorizationSha256 IS NULL AND
            ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
            ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL
        )
        OR
        (
            Status IN (1, 2) AND
            DecisionAt IS NOT NULL AND DecisionAt >= RequestedAt AND DecisionAt <= ExpiresAt AND
            DecisionActor IS NOT NULL AND LEN(DecisionActor) > 0 AND DecisionReasonCode IS NOT NULL AND
            DecisionIdempotencyKeyHash IS NOT NULL AND
            DecisionAuthorizationSha256 IS NOT NULL AND
            ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
            ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL AND
            UpdatedAt >= DecisionAt
        )
        OR
        (
            Status = 3 AND
            DecisionAt IS NOT NULL AND DecisionAt >= ExpiresAt AND
            DecisionActor IS NOT NULL AND DecisionActor = N'system' AND
            DecisionReasonCode IS NOT NULL AND DecisionReasonCode = N'approval.expired' AND
            DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
            DecisionAuthorizationSha256 IS NULL AND
            ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
            ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL AND
            UpdatedAt >= DecisionAt
        )
        OR
        (
            Status = 4 AND
            DecisionAt IS NOT NULL AND DecisionAt >= RequestedAt AND
            DecisionActor IS NOT NULL AND LEN(DecisionActor) > 0 AND DecisionReasonCode IS NOT NULL AND
            DecisionIdempotencyKeyHash IS NOT NULL AND
            DecisionAuthorizationSha256 IS NOT NULL AND
            ConsumedAt IS NOT NULL AND ConsumedAt >= DecisionAt AND ConsumedAt <= ExpiresAt AND
            ConsumedLeaseOwner IS NOT NULL AND LEN(ConsumedLeaseOwner) > 0 AND
            ConsumedFencingToken IS NOT NULL AND ConsumedFencingToken > 0 AND
            ConsumedDispatchCount IS NOT NULL AND ConsumedDispatchCount = 1 AND UpdatedAt >= ConsumedAt
        )
        OR
        (
            Status = 5 AND
            DecisionAt IS NOT NULL AND DecisionAt >= RequestedAt AND
            DecisionActor IS NOT NULL AND DecisionActor = N'system' AND
            DecisionReasonCode IS NOT NULL AND DecisionReasonCode = N'approval.job-cancelled' AND
            DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
            DecisionAuthorizationSha256 IS NULL AND
            ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
            ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL AND
            UpdatedAt >= DecisionAt
        )
    );

ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK CHECK CONSTRAINT
    CK_AgentCommandApprovalRequests_Lifecycle;

IF NOT EXISTS
(
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentCommandApprovalRequests')
      AND name = N'UQ_AgentCommandApprovalRequests_EventScope'
)
    CREATE UNIQUE INDEX UQ_AgentCommandApprovalRequests_EventScope
        ON agent.AgentCommandApprovalRequests
        (
            ApprovalId,
            JobId,
            RunId,
            RunAttemptId,
            NodeExecutionId,
            OperationId
        );

IF EXISTS
(
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentCommandApprovalRequests')
      AND name = N'IX_AgentCommandApprovalRequests_OperatorPending'
)
    DROP INDEX IX_AgentCommandApprovalRequests_OperatorPending
        ON agent.AgentCommandApprovalRequests;

CREATE NONCLUSTERED INDEX IX_AgentCommandApprovalRequests_OperatorPending
    ON agent.AgentCommandApprovalRequests(ProjectScopeSha256, Status, RequestedAt, ApprovalId)
    INCLUDE
    (
        JobId,
        RunId,
        RunAttemptId,
        NodeExecutionId,
        OperationId,
        RequestReasonCode,
        ExpiresAt,
        UpdatedAt
    );

IF NOT EXISTS
(
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentCommandApprovalRequests')
      AND name = N'IX_AgentCommandApprovalRequests_ExpiryReaper'
)
    CREATE NONCLUSTERED INDEX IX_AgentCommandApprovalRequests_ExpiryReaper
        ON agent.AgentCommandApprovalRequests(Status, ExpiresAt, ApprovalId)
        INCLUDE
        (
            JobId,
            RunId,
            RunAttemptId,
            NodeExecutionId,
            OperationId,
            UpdatedAt
        );

/* Reject the superseded pre-dispatch event draft if it ever acquired immutable history.
   An empty draft can be replaced safely; populated history requires an explicit audited migration. */
IF OBJECT_ID(N'agent.AgentCommandApprovalEvents', N'U') IS NOT NULL
   AND COL_LENGTH(N'agent.AgentCommandApprovalEvents', N'ApprovalEventId') IS NULL
BEGIN
    IF EXISTS (SELECT 1 FROM agent.AgentCommandApprovalEvents)
        THROW 51130, 'Cannot replace the legacy command approval event draft because immutable rows exist.', 1;

    DROP TABLE agent.AgentCommandApprovalEvents;
END;

/* Immutable approval transition history. Application roles append only through state procedures. */
IF OBJECT_ID(N'agent.AgentCommandApprovalEvents', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentCommandApprovalEvents
    (
        ApprovalEventId bigint IDENTITY(1,1) NOT NULL,
        ApprovalId uniqueidentifier NOT NULL,
        ApprovalSequence int NOT NULL,
        JobId uniqueidentifier NOT NULL,
        RunId uniqueidentifier NOT NULL,
        RunAttemptId uniqueidentifier NOT NULL,
        NodeExecutionId uniqueidentifier NOT NULL,
        OperationId uniqueidentifier NOT NULL,
        EventType nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        FromStatus tinyint NULL,
        ToStatus tinyint NOT NULL,
        ReasonCode nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        Actor nvarchar(256) COLLATE Latin1_General_100_BIN2 NULL,
        DecisionTicketHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
        DecisionIdempotencyKeyHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
        LeaseOwner nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        FencingToken bigint NULL,
        WorkerVersion nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        CreatedAt datetimeoffset(7) NOT NULL,
        CONSTRAINT PK_AgentCommandApprovalEvents
            PRIMARY KEY CLUSTERED (ApprovalEventId),
        CONSTRAINT UQ_AgentCommandApprovalEvents_ApprovalSequence
            UNIQUE NONCLUSTERED (ApprovalId, ApprovalSequence),
        CONSTRAINT FK_AgentCommandApprovalEvents_RequestScope
            FOREIGN KEY
            (
                ApprovalId,
                JobId,
                RunId,
                RunAttemptId,
                NodeExecutionId,
                OperationId
            )
            REFERENCES agent.AgentCommandApprovalRequests
            (
                ApprovalId,
                JobId,
                RunId,
                RunAttemptId,
                NodeExecutionId,
                OperationId
            ),
        CONSTRAINT CK_AgentCommandApprovalEvents_Sequence CHECK (ApprovalSequence > 0),
        CONSTRAINT CK_AgentCommandApprovalEvents_Lifecycle CHECK
        (
            (
                EventType = N'Created' AND ApprovalSequence = 1 AND
                FromStatus IS NULL AND ToStatus = 0 AND
                Actor IS NOT NULL AND LEN(Actor) > 0 AND
                DecisionIdempotencyKeyHash IS NOT NULL AND
                LeaseOwner IS NOT NULL AND LEN(LeaseOwner) > 0 AND
                FencingToken IS NOT NULL AND FencingToken > 0 AND
                WorkerVersion IS NOT NULL AND LEN(WorkerVersion) > 0
            )
            OR
            (
                EventType = N'Granted' AND ApprovalSequence = 2 AND
                FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 1 AND
                Actor IS NOT NULL AND LEN(Actor) > 0 AND
                DecisionIdempotencyKeyHash IS NOT NULL AND
                LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
            )
            OR
            (
                EventType = N'Denied' AND ApprovalSequence = 2 AND
                FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 2 AND
                Actor IS NOT NULL AND LEN(Actor) > 0 AND
                DecisionIdempotencyKeyHash IS NOT NULL AND
                LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
            )
            OR
            (
                EventType = N'Expired' AND ApprovalSequence = 2 AND
                FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 3 AND
                ReasonCode = N'approval.expired' AND Actor IS NOT NULL AND Actor = N'system' AND
                DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
                LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
            )
            OR
            (
                EventType = N'Cancelled' AND ApprovalSequence = 2 AND
                FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 5 AND
                ReasonCode = N'approval.job-cancelled' AND Actor IS NOT NULL AND Actor = N'system' AND
                DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
                LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
            )
            OR
            (
                EventType = N'Consumed' AND ApprovalSequence = 3 AND
                FromStatus IS NOT NULL AND FromStatus = 1 AND ToStatus = 4 AND
                ReasonCode = N'approval.consumed' AND
                Actor IS NOT NULL AND LEN(Actor) > 0 AND
                DecisionIdempotencyKeyHash IS NOT NULL AND
                LeaseOwner IS NOT NULL AND LEN(LeaseOwner) > 0 AND
                FencingToken IS NOT NULL AND FencingToken > 0 AND
                WorkerVersion IS NOT NULL AND LEN(WorkerVersion) > 0
            )
        ),
        CONSTRAINT CK_AgentCommandApprovalEvents_ReasonCode CHECK
        (
            LEN(ReasonCode) > 0 AND
            ReasonCode NOT LIKE '%[^-a-z0-9._:]%' COLLATE Latin1_General_100_BIN2
        ),
        CONSTRAINT CK_AgentCommandApprovalEvents_Digests CHECK
        (
            (
                Actor IS NULL OR Actor = N'system' OR
                (
                    DATALENGTH(Actor) = 128 AND
                    Actor NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                )
            ) AND
            (
                DecisionTicketHash IS NULL OR
                DecisionTicketHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            ) AND
            (
                DecisionIdempotencyKeyHash IS NULL OR
                DecisionIdempotencyKeyHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            )
        )
    );

    CREATE INDEX IX_AgentCommandApprovalEvents_OperationTime
        ON agent.AgentCommandApprovalEvents(OperationId, CreatedAt)
        INCLUDE (ApprovalId, ApprovalSequence, EventType, ToStatus, ReasonCode);
END;

IF EXISTS
(
    SELECT 1
    FROM agent.AgentCommandApprovalEvents
    WHERE NOT
    (
        (
            EventType = N'Created' AND ApprovalSequence = 1 AND
            FromStatus IS NULL AND ToStatus = 0 AND
            Actor IS NOT NULL AND LEN(Actor) > 0 AND
            DecisionIdempotencyKeyHash IS NOT NULL AND
            LeaseOwner IS NOT NULL AND LEN(LeaseOwner) > 0 AND
            FencingToken IS NOT NULL AND FencingToken > 0 AND
            WorkerVersion IS NOT NULL AND LEN(WorkerVersion) > 0
        )
        OR
        (
            EventType = N'Granted' AND ApprovalSequence = 2 AND
            FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 1 AND
            Actor IS NOT NULL AND LEN(Actor) > 0 AND
            DecisionIdempotencyKeyHash IS NOT NULL AND
            LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
        )
        OR
        (
            EventType = N'Denied' AND ApprovalSequence = 2 AND
            FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 2 AND
            Actor IS NOT NULL AND LEN(Actor) > 0 AND
            DecisionIdempotencyKeyHash IS NOT NULL AND
            LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
        )
        OR
        (
            EventType = N'Expired' AND ApprovalSequence = 2 AND
            FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 3 AND
            ReasonCode = N'approval.expired' AND Actor IS NOT NULL AND Actor = N'system' AND
            DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
            LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
        )
        OR
        (
            EventType = N'Cancelled' AND ApprovalSequence = 2 AND
            FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 5 AND
            ReasonCode = N'approval.job-cancelled' AND Actor IS NOT NULL AND Actor = N'system' AND
            DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
            LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
        )
        OR
        (
            EventType = N'Consumed' AND ApprovalSequence = 3 AND
            FromStatus IS NOT NULL AND FromStatus = 1 AND ToStatus = 4 AND
            ReasonCode = N'approval.consumed' AND
            Actor IS NOT NULL AND LEN(Actor) > 0 AND
            DecisionIdempotencyKeyHash IS NOT NULL AND
            LeaseOwner IS NOT NULL AND LEN(LeaseOwner) > 0 AND
            FencingToken IS NOT NULL AND FencingToken > 0 AND
            WorkerVersion IS NOT NULL AND LEN(WorkerVersion) > 0
        )
    )
)
    THROW 51132, 'Cannot expand the command-approval event lifecycle because incompatible rows exist.', 1;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentCommandApprovalEvents')
      AND name = N'CK_AgentCommandApprovalEvents_Lifecycle'
)
    ALTER TABLE agent.AgentCommandApprovalEvents
        DROP CONSTRAINT CK_AgentCommandApprovalEvents_Lifecycle;

ALTER TABLE agent.AgentCommandApprovalEvents WITH CHECK ADD
    CONSTRAINT CK_AgentCommandApprovalEvents_Lifecycle CHECK
    (
        (
            EventType = N'Created' AND ApprovalSequence = 1 AND
            FromStatus IS NULL AND ToStatus = 0 AND
            Actor IS NOT NULL AND LEN(Actor) > 0 AND
            DecisionIdempotencyKeyHash IS NOT NULL AND
            LeaseOwner IS NOT NULL AND LEN(LeaseOwner) > 0 AND
            FencingToken IS NOT NULL AND FencingToken > 0 AND
            WorkerVersion IS NOT NULL AND LEN(WorkerVersion) > 0
        )
        OR
        (
            EventType = N'Granted' AND ApprovalSequence = 2 AND
            FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 1 AND
            Actor IS NOT NULL AND LEN(Actor) > 0 AND
            DecisionIdempotencyKeyHash IS NOT NULL AND
            LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
        )
        OR
        (
            EventType = N'Denied' AND ApprovalSequence = 2 AND
            FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 2 AND
            Actor IS NOT NULL AND LEN(Actor) > 0 AND
            DecisionIdempotencyKeyHash IS NOT NULL AND
            LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
        )
        OR
        (
            EventType = N'Expired' AND ApprovalSequence = 2 AND
            FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 3 AND
            ReasonCode = N'approval.expired' AND Actor IS NOT NULL AND Actor = N'system' AND
            DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
            LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
        )
        OR
        (
            EventType = N'Cancelled' AND ApprovalSequence = 2 AND
            FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 5 AND
            ReasonCode = N'approval.job-cancelled' AND Actor IS NOT NULL AND Actor = N'system' AND
            DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
            LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
        )
        OR
        (
            EventType = N'Consumed' AND ApprovalSequence = 3 AND
            FromStatus IS NOT NULL AND FromStatus = 1 AND ToStatus = 4 AND
            ReasonCode = N'approval.consumed' AND
            Actor IS NOT NULL AND LEN(Actor) > 0 AND
            DecisionIdempotencyKeyHash IS NOT NULL AND
            LeaseOwner IS NOT NULL AND LEN(LeaseOwner) > 0 AND
            FencingToken IS NOT NULL AND FencingToken > 0 AND
            WorkerVersion IS NOT NULL AND LEN(WorkerVersion) > 0
        )
    );

ALTER TABLE agent.AgentCommandApprovalEvents WITH CHECK CHECK CONSTRAINT
    CK_AgentCommandApprovalEvents_Lifecycle;

/* Immutable command receipts. Runtime is intentionally granted SELECT and INSERT only. */
IF OBJECT_ID(N'agent.AgentActionObservations', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentActionObservations
    (
        ObservationId bigint IDENTITY(1,1) NOT NULL,
        OperationId uniqueidentifier NOT NULL,
        ObservationSequence int NOT NULL,
        ObservationType nvarchar(100) NOT NULL,
        ReceiptSchemaVersion smallint NOT NULL,
        ReceiptHash char(64) NOT NULL,
        ReceiptJson nvarchar(max) NOT NULL,
        LeaseOwner nvarchar(200) NOT NULL,
        FencingToken bigint NOT NULL,
        WorkerVersion nvarchar(64) NOT NULL,
        WriterArtifactSchemaVersion smallint NULL,
        WriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
        CapturedAt datetimeoffset(7) NOT NULL,
        CONSTRAINT PK_AgentActionObservations PRIMARY KEY CLUSTERED (ObservationId),
        CONSTRAINT UQ_AgentActionObservations_OperationSequence
            UNIQUE NONCLUSTERED (OperationId, ObservationSequence),
        CONSTRAINT FK_AgentActionObservations_Operation FOREIGN KEY (OperationId)
            REFERENCES agent.AgentActionOperations(OperationId),
        CONSTRAINT CK_AgentActionObservations_Sequence CHECK (ObservationSequence = 1),
        CONSTRAINT CK_AgentActionObservations_ReceiptSchemaVersion CHECK (ReceiptSchemaVersion > 0),
        CONSTRAINT CK_AgentActionObservations_Fencing CHECK (FencingToken > 0),
        CONSTRAINT CK_AgentActionObservations_ReceiptSize CHECK (DATALENGTH(ReceiptJson) <= 4000000)
    );
END;

IF COL_LENGTH(N'agent.AgentActionObservations', N'WriterArtifactSchemaVersion') IS NULL
    ALTER TABLE agent.AgentActionObservations ADD WriterArtifactSchemaVersion smallint NULL;
IF COL_LENGTH(N'agent.AgentActionObservations', N'WriterArtifactSha256') IS NULL
    ALTER TABLE agent.AgentActionObservations ADD WriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL;

IF EXISTS
(
    SELECT 1
    FROM agent.AgentActionObservations
    WHERE
        (WriterArtifactSchemaVersion IS NULL AND WriterArtifactSha256 IS NOT NULL)
        OR (WriterArtifactSchemaVersion IS NOT NULL AND WriterArtifactSha256 IS NULL)
        OR (WriterArtifactSchemaVersion IS NOT NULL AND
            (WriterArtifactSchemaVersion <> 1 OR
             WriterArtifactSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2))
)
    THROW 51040, 'Cannot trust action-observation writer-artifact provenance because partial or invalid values exist.', 1;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionObservations')
      AND name = N'CK_AgentActionObservations_WriterArtifactIdentity'
)
    ALTER TABLE agent.AgentActionObservations DROP CONSTRAINT CK_AgentActionObservations_WriterArtifactIdentity;

ALTER TABLE agent.AgentActionObservations WITH CHECK ADD
    CONSTRAINT CK_AgentActionObservations_WriterArtifactIdentity CHECK
    (
        (WriterArtifactSchemaVersion IS NULL AND WriterArtifactSha256 IS NULL)
        OR
        (
            WriterArtifactSchemaVersion IS NOT NULL
            AND WriterArtifactSha256 IS NOT NULL
            AND WriterArtifactSchemaVersion = 1
            AND WriterArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                COLLATE Latin1_General_100_BIN2
        )
    );

ALTER TABLE agent.AgentActionObservations WITH CHECK CHECK CONSTRAINT
    CK_AgentActionObservations_WriterArtifactIdentity;

IF EXISTS
(
    SELECT 1 FROM agent.AgentActionObservations
    WHERE ObservationSequence <> 1 OR ReceiptSchemaVersion <= 0 OR FencingToken <= 0
       OR DATALENGTH(ReceiptJson) > 4000000
)
    THROW 51033, 'Cannot trust durable command observation checks because invalid rows exist.', 1;

IF EXISTS
(
    SELECT OperationId, ObservationSequence FROM agent.AgentActionObservations
    GROUP BY OperationId, ObservationSequence HAVING COUNT_BIG(*) > 1
)
    THROW 51034, 'Cannot add the durable command observation unique constraint because duplicate rows exist.', 1;

IF EXISTS
(
    SELECT 1 FROM agent.AgentActionObservations AS a
    LEFT JOIN agent.AgentActionOperations AS o ON o.OperationId = a.OperationId
    WHERE o.OperationId IS NULL
)
    THROW 51035, 'Cannot add the durable command observation foreign key because orphaned rows exist.', 1;

IF NOT EXISTS
(
    SELECT 1 FROM sys.key_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionObservations')
      AND name = N'PK_AgentActionObservations'
)
BEGIN
    IF EXISTS
    (
        SELECT 1 FROM sys.key_constraints
        WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionObservations') AND type = N'PK'
    )
        THROW 51036, 'agent.AgentActionObservations has an incompatible primary key.', 1;
    ALTER TABLE agent.AgentActionObservations
        ADD CONSTRAINT PK_AgentActionObservations PRIMARY KEY CLUSTERED (ObservationId);
END;

IF NOT EXISTS
(
    SELECT 1 FROM sys.key_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionObservations')
      AND name = N'UQ_AgentActionObservations_OperationSequence'
)
    ALTER TABLE agent.AgentActionObservations
        ADD CONSTRAINT UQ_AgentActionObservations_OperationSequence
        UNIQUE NONCLUSTERED (OperationId, ObservationSequence);

IF NOT EXISTS
(
    SELECT 1 FROM sys.foreign_keys
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionObservations')
      AND name = N'FK_AgentActionObservations_Operation'
)
    ALTER TABLE agent.AgentActionObservations WITH CHECK
        ADD CONSTRAINT FK_AgentActionObservations_Operation
        FOREIGN KEY (OperationId) REFERENCES agent.AgentActionOperations(OperationId);

ALTER TABLE agent.AgentActionObservations WITH CHECK
    CHECK CONSTRAINT FK_AgentActionObservations_Operation;

IF NOT EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionObservations')
      AND name = N'CK_AgentActionObservations_Sequence'
)
    ALTER TABLE agent.AgentActionObservations WITH CHECK
        ADD CONSTRAINT CK_AgentActionObservations_Sequence CHECK (ObservationSequence = 1);

IF NOT EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionObservations')
      AND name = N'CK_AgentActionObservations_ReceiptSchemaVersion'
)
    ALTER TABLE agent.AgentActionObservations WITH CHECK
        ADD CONSTRAINT CK_AgentActionObservations_ReceiptSchemaVersion CHECK (ReceiptSchemaVersion > 0);

IF NOT EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionObservations')
      AND name = N'CK_AgentActionObservations_Fencing'
)
    ALTER TABLE agent.AgentActionObservations WITH CHECK
        ADD CONSTRAINT CK_AgentActionObservations_Fencing CHECK (FencingToken > 0);

IF NOT EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionObservations')
      AND name = N'CK_AgentActionObservations_ReceiptSize'
)
    ALTER TABLE agent.AgentActionObservations WITH CHECK
        ADD CONSTRAINT CK_AgentActionObservations_ReceiptSize CHECK (DATALENGTH(ReceiptJson) <= 4000000);

ALTER TABLE agent.AgentActionObservations WITH CHECK CHECK CONSTRAINT
    CK_AgentActionObservations_Sequence,
    CK_AgentActionObservations_ReceiptSchemaVersion,
    CK_AgentActionObservations_Fencing,
    CK_AgentActionObservations_ReceiptSize,
    CK_AgentActionObservations_WriterArtifactIdentity;
/*
    Durable LLM journal. The logical operation freezes deterministic inputs and the initial route;
    every physical provider dispatch is authorized separately before the provider can be called.
*/
IF OBJECT_ID(N'agent.AgentLlmOperations', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentLlmOperations
    (
        OperationId uniqueidentifier NOT NULL,
        RunAttemptId uniqueidentifier NOT NULL,
        /* 400 + 400 nvarchar characters plus RunAttemptId stay below SQL Server's 1700-byte index-key limit. */
        NodeKey nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
        NodeKeyHash char(64) NOT NULL,
        ActionKey nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ActionKeyHash char(64) NOT NULL,
        InputHash char(64) NOT NULL,
        ActionType nvarchar(128) NOT NULL,
        HandlerVersion nvarchar(128) NOT NULL,
        ResponseContractId nvarchar(256) NOT NULL,
        ResponseContractVersion int NOT NULL,
        ParserVersion nvarchar(128) NOT NULL,
        ValidatorVersion nvarchar(128) NOT NULL,
        RouteModelId nvarchar(256) NOT NULL,
        RouteFingerprint char(64) NOT NULL,
        StructuredOutput bit NOT NULL,
        SystemPromptHash char(64) NOT NULL,
        UserPromptHash char(64) NOT NULL,
        Status tinyint NOT NULL,
        AuthorizedDispatches int NOT NULL,
        WinnerDispatchNo int NULL,
        ParsedResponse nvarchar(max) NULL,
        ParsedResponseHash char(64) NULL,
        FailureClass nvarchar(128) NULL,
        ErrorCode nvarchar(256) NULL,
        ManualRecoveryReasonCode nvarchar(256) NULL,
        LastLeaseOwner nvarchar(200) NOT NULL,
        LastFencingToken bigint NOT NULL,
        PreparedAt datetimeoffset(7) NOT NULL,
        UpdatedAt datetimeoffset(7) NOT NULL,
        VerifiedAt datetimeoffset(7) NULL,
        FailedAt datetimeoffset(7) NULL,
        ManualRecoveryAt datetimeoffset(7) NULL,
        CONSTRAINT PK_AgentLlmOperations PRIMARY KEY CLUSTERED (OperationId),
        CONSTRAINT UQ_AgentLlmOperations_LogicalKey UNIQUE NONCLUSTERED
            (RunAttemptId, NodeKey, ActionKey),
        CONSTRAINT FK_AgentLlmOperations_RunAttempt FOREIGN KEY (RunAttemptId)
            REFERENCES agent.AgentRunAttempts(RunAttemptId),
        CONSTRAINT CK_AgentLlmOperations_Status CHECK (Status >= 0 AND Status <= 5),
        CONSTRAINT CK_AgentLlmOperations_ResponseContractVersion CHECK (ResponseContractVersion > 0),
        CONSTRAINT CK_AgentLlmOperations_AuthorizedDispatches CHECK (AuthorizedDispatches >= 0),
        CONSTRAINT CK_AgentLlmOperations_WinnerRange CHECK
            (WinnerDispatchNo IS NULL OR (WinnerDispatchNo > 0 AND WinnerDispatchNo <= AuthorizedDispatches)),
        CONSTRAINT CK_AgentLlmOperations_Fencing CHECK (LastFencingToken > 0),
        CONSTRAINT CK_AgentLlmOperations_PreparedCount CHECK (Status <> 0 OR AuthorizedDispatches = 0),
        CONSTRAINT CK_AgentLlmOperations_ParsedResponseSize CHECK
            (ParsedResponse IS NULL OR DATALENGTH(ParsedResponse) <= 4000000),
        CONSTRAINT CK_AgentLlmOperations_VerifiedPayload CHECK
        (
            (Status = 3 AND WinnerDispatchNo IS NOT NULL AND ParsedResponse IS NOT NULL
                AND ParsedResponseHash IS NOT NULL AND VerifiedAt IS NOT NULL) OR
            (Status <> 3 AND WinnerDispatchNo IS NULL AND ParsedResponse IS NULL
                AND ParsedResponseHash IS NULL AND VerifiedAt IS NULL)
        ),
        CONSTRAINT CK_AgentLlmOperations_FailedState CHECK
        (
            (Status = 4 AND FailureClass IS NOT NULL AND ErrorCode IS NOT NULL AND FailedAt IS NOT NULL) OR
            (Status <> 4 AND FailureClass IS NULL AND ErrorCode IS NULL AND FailedAt IS NULL)
        ),
        CONSTRAINT CK_AgentLlmOperations_ManualRecoveryState CHECK
        (
            (Status = 5 AND ManualRecoveryReasonCode IS NOT NULL AND ManualRecoveryAt IS NOT NULL) OR
            (Status <> 5 AND ManualRecoveryReasonCode IS NULL AND ManualRecoveryAt IS NULL)
        )
    );
END;

IF OBJECT_ID(N'agent.AgentLlmOperations', N'U') IS NOT NULL
   AND EXISTS
   (
       SELECT 1
       FROM agent.AgentLlmOperations
       WHERE ParsedResponse IS NOT NULL
         AND DATALENGTH(ParsedResponse) > 4000000
   )
    THROW 51031, 'Cannot add the durable parsed-response size constraint because oversized payloads exist.', 1;

IF OBJECT_ID(N'agent.AgentLlmOperations', N'U') IS NOT NULL
   AND NOT EXISTS
   (
       SELECT 1
       FROM sys.check_constraints
       WHERE parent_object_id = OBJECT_ID(N'agent.AgentLlmOperations')
         AND name = N'CK_AgentLlmOperations_ParsedResponseSize'
   )
    ALTER TABLE agent.AgentLlmOperations WITH CHECK
        ADD CONSTRAINT CK_AgentLlmOperations_ParsedResponseSize CHECK
            (ParsedResponse IS NULL OR DATALENGTH(ParsedResponse) <= 4000000);

IF OBJECT_ID(N'agent.AgentLlmOperations', N'U') IS NOT NULL
    ALTER TABLE agent.AgentLlmOperations WITH CHECK
        CHECK CONSTRAINT CK_AgentLlmOperations_ParsedResponseSize;

/* Logical LLM keys use ordinal UTF-16 semantics, matching StringComparison.Ordinal in the runtime. */
IF OBJECT_ID(N'agent.AgentLlmOperations', N'U') IS NOT NULL
   AND EXISTS
   (
       SELECT 1
       FROM sys.columns
       WHERE object_id = OBJECT_ID(N'agent.AgentLlmOperations')
         AND name IN (N'NodeKey', N'ActionKey')
         AND collation_name <> N'Latin1_General_100_BIN2'
   )
BEGIN
    IF EXISTS
    (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'agent.AgentLlmOperations')
          AND name = N'UQ_AgentLlmOperations_LogicalKey'
          AND is_unique_constraint = 1
    )
        ALTER TABLE agent.AgentLlmOperations DROP CONSTRAINT UQ_AgentLlmOperations_LogicalKey;
    ELSE IF EXISTS
    (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'agent.AgentLlmOperations')
          AND name = N'UQ_AgentLlmOperations_LogicalKey'
    )
        DROP INDEX UQ_AgentLlmOperations_LogicalKey ON agent.AgentLlmOperations;

    IF EXISTS
    (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID(N'agent.AgentLlmOperations')
          AND name = N'NodeKey'
          AND collation_name <> N'Latin1_General_100_BIN2'
    )
        ALTER TABLE agent.AgentLlmOperations
            ALTER COLUMN NodeKey nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL;

    IF EXISTS
    (
        SELECT 1 FROM sys.columns
        WHERE object_id = OBJECT_ID(N'agent.AgentLlmOperations')
          AND name = N'ActionKey'
          AND collation_name <> N'Latin1_General_100_BIN2'
    )
        ALTER TABLE agent.AgentLlmOperations
            ALTER COLUMN ActionKey nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL;
END;

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentLlmOperations')
      AND name = N'UQ_AgentLlmOperations_LogicalKey'
)
    ALTER TABLE agent.AgentLlmOperations
        ADD CONSTRAINT UQ_AgentLlmOperations_LogicalKey UNIQUE NONCLUSTERED
            (RunAttemptId, NodeKey, ActionKey);

IF OBJECT_ID(N'agent.AgentLlmDispatchAttempts', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentLlmDispatchAttempts
    (
        OperationId uniqueidentifier NOT NULL,
        DispatchNo int NOT NULL,
        Status tinyint NOT NULL,
        ModelId nvarchar(256) NOT NULL,
        RouteFingerprint char(64) NOT NULL,
        StructuredOutput bit NOT NULL,
        RequestHash char(64) NOT NULL,
        LlmTokenAccountingVersion smallint NOT NULL
            CONSTRAINT DF_AgentLlmDispatchAttempts_LlmTokenAccountingVersion DEFAULT (0),
        TokenAccountingState tinyint NULL,
        ReservedInputTokens bigint NULL,
        ReservedOutputTokens bigint NULL,
        ReservedTotalTokens bigint NULL,
        InputTokens bigint NULL,
        OutputTokens bigint NULL,
        TotalTokens bigint NULL,
        TokenUsageSettledAt datetimeoffset(7) NULL,
        RawResponse nvarchar(max) NULL,
        RawResponseHash char(64) NULL,
        FailureClass nvarchar(128) NULL,
        ErrorCode nvarchar(256) NULL,
        LastLeaseOwner nvarchar(200) NOT NULL,
        LastFencingToken bigint NOT NULL,
        AuthorizedAt datetimeoffset(7) NOT NULL,
        ObservedAt datetimeoffset(7) NULL,
        CompletedAt datetimeoffset(7) NULL,
        CONSTRAINT PK_AgentLlmDispatchAttempts PRIMARY KEY CLUSTERED (OperationId, DispatchNo),
        CONSTRAINT FK_AgentLlmDispatchAttempts_Operation FOREIGN KEY (OperationId)
            REFERENCES agent.AgentLlmOperations(OperationId),
        CONSTRAINT CK_AgentLlmDispatchAttempts_DispatchNo CHECK (DispatchNo > 0),
        CONSTRAINT CK_AgentLlmDispatchAttempts_Status CHECK (Status >= 0 AND Status <= 5),
        CONSTRAINT CK_AgentLlmDispatchAttempts_Fencing CHECK (LastFencingToken > 0),
        CONSTRAINT CK_AgentLlmDispatchAttempts_RawResponseSize CHECK
            (RawResponse IS NULL OR DATALENGTH(RawResponse) <= 4000000),
        CONSTRAINT CK_AgentLlmDispatchAttempts_RawState CHECK
        (
            (Status IN (1, 2, 3) AND RawResponse IS NOT NULL AND RawResponseHash IS NOT NULL) OR
            (Status IN (0, 4, 5) AND RawResponse IS NULL AND RawResponseHash IS NULL)
        ),
        CONSTRAINT CK_AgentLlmDispatchAttempts_FailureState CHECK
        (
            (Status IN (3, 4, 5) AND FailureClass IS NOT NULL AND ErrorCode IS NOT NULL) OR
            (Status IN (0, 1, 2) AND FailureClass IS NULL AND ErrorCode IS NULL)
        ),
        CONSTRAINT CK_AgentLlmDispatchAttempts_ObservedState CHECK
        (
            (Status = 0 AND ObservedAt IS NULL) OR
            (Status <> 0 AND ObservedAt IS NOT NULL)
        ),
        CONSTRAINT CK_AgentLlmDispatchAttempts_CompletedState CHECK
        (
            (Status IN (0, 1) AND CompletedAt IS NULL) OR
            (Status IN (2, 3, 4, 5) AND CompletedAt IS NOT NULL)
        ),
        CONSTRAINT CK_AgentLlmDispatchAttempts_TokenAccounting CHECK
        (
            (LlmTokenAccountingVersion = 0 AND
                TokenAccountingState IS NULL AND
                ReservedInputTokens IS NULL AND ReservedOutputTokens IS NULL AND ReservedTotalTokens IS NULL AND
                InputTokens IS NULL AND OutputTokens IS NULL AND TotalTokens IS NULL AND
                TokenUsageSettledAt IS NULL) OR
            (LlmTokenAccountingVersion = 1 AND
                TokenAccountingState IN (0, 1, 2) AND
                ReservedInputTokens >= 0 AND ReservedOutputTokens >= 0 AND ReservedTotalTokens > 0 AND
                ReservedInputTokens <= ReservedTotalTokens AND
                ReservedOutputTokens = ReservedTotalTokens - ReservedInputTokens AND
                (
                    (TokenAccountingState = 0 AND Status IN (0, 4, 5) AND
                        InputTokens IS NULL AND OutputTokens IS NULL AND TotalTokens IS NULL AND
                        TokenUsageSettledAt IS NULL) OR
                    (TokenAccountingState = 1 AND Status IN (1, 2, 3, 4) AND
                        InputTokens IS NOT NULL AND OutputTokens IS NOT NULL AND TotalTokens IS NOT NULL AND
                        InputTokens >= 0 AND OutputTokens >= 0 AND TotalTokens >= 0 AND
                        InputTokens <= TotalTokens AND OutputTokens = TotalTokens - InputTokens AND
                        InputTokens <= ReservedInputTokens AND OutputTokens <= ReservedOutputTokens AND
                        TotalTokens <= ReservedTotalTokens AND TokenUsageSettledAt IS NOT NULL) OR
                    (TokenAccountingState = 2 AND Status = 4 AND
                        InputTokens IS NULL AND OutputTokens IS NULL AND TotalTokens IS NULL AND
                        TokenUsageSettledAt IS NULL AND
                        ((FailureClass COLLATE Latin1_General_100_BIN2 = N'local_request_buffer_admission' AND
                          ErrorCode COLLATE Latin1_General_100_BIN2 = N'request_buffer_unavailable') OR
                         (FailureClass COLLATE Latin1_General_100_BIN2 = N'local_request_body_limit' AND
                          ErrorCode COLLATE Latin1_General_100_BIN2 = N'request_body_too_large')))
                ))
        )
    );
END;

IF OBJECT_ID(N'agent.AgentLlmDispatchAttempts', N'U') IS NOT NULL
   AND EXISTS
   (
       SELECT 1
       FROM agent.AgentLlmDispatchAttempts
       WHERE RawResponse IS NOT NULL
         AND DATALENGTH(RawResponse) > 4000000
   )
    THROW 51032, 'Cannot add the durable raw-response size constraint because oversized payloads exist.', 1;

IF OBJECT_ID(N'agent.AgentLlmDispatchAttempts', N'U') IS NOT NULL
   AND NOT EXISTS
   (
       SELECT 1
       FROM sys.check_constraints
       WHERE parent_object_id = OBJECT_ID(N'agent.AgentLlmDispatchAttempts')
         AND name = N'CK_AgentLlmDispatchAttempts_RawResponseSize'
   )
    ALTER TABLE agent.AgentLlmDispatchAttempts WITH CHECK
        ADD CONSTRAINT CK_AgentLlmDispatchAttempts_RawResponseSize CHECK
            (RawResponse IS NULL OR DATALENGTH(RawResponse) <= 4000000);

IF OBJECT_ID(N'agent.AgentLlmDispatchAttempts', N'U') IS NOT NULL
    ALTER TABLE agent.AgentLlmDispatchAttempts WITH CHECK
        CHECK CONSTRAINT CK_AgentLlmDispatchAttempts_RawResponseSize;

/*
    Versioned per-dispatch token accounting. Historical rows remain version 0 with every accounting
    field NULL. In particular, historical token usage is never backfilled as zero.
*/
IF COL_LENGTH(N'agent.AgentLlmDispatchAttempts', N'LlmTokenAccountingVersion') IS NULL
    ALTER TABLE agent.AgentLlmDispatchAttempts ADD LlmTokenAccountingVersion smallint NOT NULL
        CONSTRAINT DF_AgentLlmDispatchAttempts_LlmTokenAccountingVersion DEFAULT (0) WITH VALUES;

IF COL_LENGTH(N'agent.AgentLlmDispatchAttempts', N'TokenAccountingState') IS NULL
    ALTER TABLE agent.AgentLlmDispatchAttempts ADD TokenAccountingState tinyint NULL;
IF COL_LENGTH(N'agent.AgentLlmDispatchAttempts', N'ReservedInputTokens') IS NULL
    ALTER TABLE agent.AgentLlmDispatchAttempts ADD ReservedInputTokens bigint NULL;
IF COL_LENGTH(N'agent.AgentLlmDispatchAttempts', N'ReservedOutputTokens') IS NULL
    ALTER TABLE agent.AgentLlmDispatchAttempts ADD ReservedOutputTokens bigint NULL;
IF COL_LENGTH(N'agent.AgentLlmDispatchAttempts', N'ReservedTotalTokens') IS NULL
    ALTER TABLE agent.AgentLlmDispatchAttempts ADD ReservedTotalTokens bigint NULL;
IF COL_LENGTH(N'agent.AgentLlmDispatchAttempts', N'InputTokens') IS NULL
    ALTER TABLE agent.AgentLlmDispatchAttempts ADD InputTokens bigint NULL;
IF COL_LENGTH(N'agent.AgentLlmDispatchAttempts', N'OutputTokens') IS NULL
    ALTER TABLE agent.AgentLlmDispatchAttempts ADD OutputTokens bigint NULL;
IF COL_LENGTH(N'agent.AgentLlmDispatchAttempts', N'TotalTokens') IS NULL
    ALTER TABLE agent.AgentLlmDispatchAttempts ADD TotalTokens bigint NULL;
IF COL_LENGTH(N'agent.AgentLlmDispatchAttempts', N'TokenUsageSettledAt') IS NULL
    ALTER TABLE agent.AgentLlmDispatchAttempts ADD TokenUsageSettledAt datetimeoffset(7) NULL;

IF NOT EXISTS
(
    SELECT 1 FROM sys.default_constraints AS dc
    INNER JOIN sys.columns AS c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
    WHERE dc.parent_object_id = OBJECT_ID(N'agent.AgentLlmDispatchAttempts')
      AND dc.name = N'DF_AgentLlmDispatchAttempts_LlmTokenAccountingVersion'
      AND c.name = N'LlmTokenAccountingVersion'
)
    ALTER TABLE agent.AgentLlmDispatchAttempts
        ADD CONSTRAINT DF_AgentLlmDispatchAttempts_LlmTokenAccountingVersion
        DEFAULT (0) FOR LlmTokenAccountingVersion;

IF EXISTS
(
    SELECT 1
    FROM agent.AgentLlmDispatchAttempts
    WHERE (LlmTokenAccountingVersion = 0 AND
            (TokenAccountingState IS NOT NULL OR
             ReservedInputTokens IS NOT NULL OR ReservedOutputTokens IS NOT NULL OR ReservedTotalTokens IS NOT NULL OR
             InputTokens IS NOT NULL OR OutputTokens IS NOT NULL OR TotalTokens IS NOT NULL OR
             TokenUsageSettledAt IS NOT NULL))
       OR (LlmTokenAccountingVersion = 1 AND
            (TokenAccountingState NOT IN (0, 1, 2) OR
             ReservedInputTokens IS NULL OR ReservedOutputTokens IS NULL OR ReservedTotalTokens IS NULL OR
             ReservedInputTokens < 0 OR ReservedOutputTokens < 0 OR ReservedTotalTokens <= 0 OR
             ReservedInputTokens > ReservedTotalTokens OR
             ReservedOutputTokens <> ReservedTotalTokens - ReservedInputTokens OR
             (TokenAccountingState = 0 AND
                (Status NOT IN (0, 4, 5) OR InputTokens IS NOT NULL OR OutputTokens IS NOT NULL OR
                 TotalTokens IS NOT NULL OR TokenUsageSettledAt IS NOT NULL)) OR
             (TokenAccountingState = 1 AND
                (Status NOT IN (1, 2, 3, 4) OR InputTokens IS NULL OR OutputTokens IS NULL OR TotalTokens IS NULL OR
                 InputTokens < 0 OR OutputTokens < 0 OR TotalTokens < 0 OR InputTokens > TotalTokens OR
                 OutputTokens <> TotalTokens - InputTokens OR InputTokens > ReservedInputTokens OR
                 OutputTokens > ReservedOutputTokens OR TotalTokens > ReservedTotalTokens OR
                 TokenUsageSettledAt IS NULL)) OR
             (TokenAccountingState = 2 AND
                (Status <> 4 OR InputTokens IS NOT NULL OR OutputTokens IS NOT NULL OR TotalTokens IS NOT NULL OR
                 TokenUsageSettledAt IS NOT NULL OR
                 NOT ((FailureClass COLLATE Latin1_General_100_BIN2 = N'local_request_buffer_admission' AND
                       ErrorCode COLLATE Latin1_General_100_BIN2 = N'request_buffer_unavailable') OR
                      (FailureClass COLLATE Latin1_General_100_BIN2 = N'local_request_body_limit' AND
                       ErrorCode COLLATE Latin1_General_100_BIN2 = N'request_body_too_large'))))))
       OR LlmTokenAccountingVersion NOT IN (0, 1)
)
    THROW 51047, 'Cannot activate durable LLM dispatch token accounting because incompatible rows exist.', 1;

IF EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentLlmDispatchAttempts')
      AND name = N'CK_AgentLlmDispatchAttempts_TokenAccounting'
)
    ALTER TABLE agent.AgentLlmDispatchAttempts
        DROP CONSTRAINT CK_AgentLlmDispatchAttempts_TokenAccounting;

ALTER TABLE agent.AgentLlmDispatchAttempts WITH CHECK
    ADD CONSTRAINT CK_AgentLlmDispatchAttempts_TokenAccounting CHECK
    (
        (LlmTokenAccountingVersion = 0 AND
            TokenAccountingState IS NULL AND
            ReservedInputTokens IS NULL AND ReservedOutputTokens IS NULL AND ReservedTotalTokens IS NULL AND
            InputTokens IS NULL AND OutputTokens IS NULL AND TotalTokens IS NULL AND
            TokenUsageSettledAt IS NULL) OR
        (LlmTokenAccountingVersion = 1 AND
            TokenAccountingState IN (0, 1, 2) AND
            ReservedInputTokens >= 0 AND ReservedOutputTokens >= 0 AND ReservedTotalTokens > 0 AND
            ReservedInputTokens <= ReservedTotalTokens AND
            ReservedOutputTokens = ReservedTotalTokens - ReservedInputTokens AND
            (
                (TokenAccountingState = 0 AND Status IN (0, 4, 5) AND
                    InputTokens IS NULL AND OutputTokens IS NULL AND TotalTokens IS NULL AND
                    TokenUsageSettledAt IS NULL) OR
                (TokenAccountingState = 1 AND Status IN (1, 2, 3, 4) AND
                    InputTokens IS NOT NULL AND OutputTokens IS NOT NULL AND TotalTokens IS NOT NULL AND
                    InputTokens >= 0 AND OutputTokens >= 0 AND TotalTokens >= 0 AND
                    InputTokens <= TotalTokens AND OutputTokens = TotalTokens - InputTokens AND
                    InputTokens <= ReservedInputTokens AND OutputTokens <= ReservedOutputTokens AND
                    TotalTokens <= ReservedTotalTokens AND TokenUsageSettledAt IS NOT NULL) OR
                (TokenAccountingState = 2 AND Status = 4 AND
                    InputTokens IS NULL AND OutputTokens IS NULL AND TotalTokens IS NULL AND
                    TokenUsageSettledAt IS NULL AND
                    ((FailureClass COLLATE Latin1_General_100_BIN2 = N'local_request_buffer_admission' AND
                      ErrorCode COLLATE Latin1_General_100_BIN2 = N'request_buffer_unavailable') OR
                     (FailureClass COLLATE Latin1_General_100_BIN2 = N'local_request_body_limit' AND
                      ErrorCode COLLATE Latin1_General_100_BIN2 = N'request_body_too_large')))
            ))
    );

ALTER TABLE agent.AgentLlmDispatchAttempts WITH CHECK CHECK CONSTRAINT
    CK_AgentLlmDispatchAttempts_TokenAccounting;

/*
    Immutable evidence for the only token-reservation release currently supported: a definitive
    request-side failure proven to have occurred before provider dispatch. Runtime handlers never
    write this table and never emit Released accounting state; a separate least-privilege operator
    procedure applies the state transition after the run attempt is terminal.
*/
IF OBJECT_ID(N'agent.AgentLlmTokenReservationRecoveries', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentLlmTokenReservationRecoveries
    (
        RecoveryId uniqueidentifier NOT NULL,
        RunAttemptId uniqueidentifier NOT NULL,
        OperationId uniqueidentifier NOT NULL,
        DispatchNo int NOT NULL,
        RecoveryContractVersion smallint NOT NULL,
        HandlerVersion nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        OperationInputHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        RequestHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ExpectedRunAttemptFencingToken bigint NOT NULL,
        ExpectedDispatchFencingToken bigint NOT NULL,
        ReservedInputTokens bigint NOT NULL,
        ReservedOutputTokens bigint NOT NULL,
        ReservedTotalTokens bigint NOT NULL,
        RunReservedInputTokensBefore bigint NOT NULL,
        RunReservedOutputTokensBefore bigint NOT NULL,
        RunReservedTotalTokensBefore bigint NOT NULL,
        RunReservedInputTokensAfter bigint NOT NULL,
        RunReservedOutputTokensAfter bigint NOT NULL,
        RunReservedTotalTokensAfter bigint NOT NULL,
        FailureClass nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ErrorCode nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ApprovalEvidenceSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ChangeTicketSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ActorSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ApprovalIssuedAt datetimeoffset(7) NOT NULL,
        ApprovalExpiresAt datetimeoffset(7) NOT NULL,
        AppliedAt datetimeoffset(7) NOT NULL,
        CONSTRAINT PK_AgentLlmTokenReservationRecoveries PRIMARY KEY CLUSTERED (RecoveryId),
        CONSTRAINT UQ_AgentLlmTokenReservationRecoveries_Dispatch UNIQUE NONCLUSTERED
            (OperationId, DispatchNo),
        CONSTRAINT FK_AgentLlmTokenReservationRecoveries_RunAttempt FOREIGN KEY (RunAttemptId)
            REFERENCES agent.AgentRunAttempts(RunAttemptId),
        CONSTRAINT FK_AgentLlmTokenReservationRecoveries_Dispatch FOREIGN KEY (OperationId, DispatchNo)
            REFERENCES agent.AgentLlmDispatchAttempts(OperationId, DispatchNo),
        CONSTRAINT CK_AgentLlmTokenReservationRecoveries_Contract CHECK
            (RecoveryContractVersion = 1 AND HandlerVersion = N'semantic-kernel-json/v10'),
        CONSTRAINT CK_AgentLlmTokenReservationRecoveries_OperationInputHash CHECK
        (
            DATALENGTH(OperationInputHash) = 64 AND
            OperationInputHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        ),
        CONSTRAINT CK_AgentLlmTokenReservationRecoveries_RequestHash CHECK
        (
            DATALENGTH(RequestHash) = 64 AND
            RequestHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        ),
        CONSTRAINT CK_AgentLlmTokenReservationRecoveries_DispatchNo CHECK (DispatchNo > 0),
        CONSTRAINT CK_AgentLlmTokenReservationRecoveries_Fencing CHECK
            (ExpectedRunAttemptFencingToken > 0 AND ExpectedDispatchFencingToken > 0),
        CONSTRAINT CK_AgentLlmTokenReservationRecoveries_Reservation CHECK
        (
            ReservedInputTokens >= 0 AND ReservedOutputTokens >= 0 AND ReservedTotalTokens > 0 AND
            ReservedInputTokens <= ReservedTotalTokens AND
            ReservedOutputTokens = ReservedTotalTokens - ReservedInputTokens AND
            RunReservedInputTokensBefore >= ReservedInputTokens AND
            RunReservedOutputTokensBefore >= ReservedOutputTokens AND
            RunReservedTotalTokensBefore >= ReservedTotalTokens AND
            RunReservedInputTokensAfter = RunReservedInputTokensBefore - ReservedInputTokens AND
            RunReservedOutputTokensAfter = RunReservedOutputTokensBefore - ReservedOutputTokens AND
            RunReservedTotalTokensAfter = RunReservedTotalTokensBefore - ReservedTotalTokens AND
            RunReservedInputTokensBefore <= RunReservedTotalTokensBefore AND
            RunReservedOutputTokensBefore = RunReservedTotalTokensBefore - RunReservedInputTokensBefore AND
            RunReservedInputTokensAfter <= RunReservedTotalTokensAfter AND
            RunReservedOutputTokensAfter = RunReservedTotalTokensAfter - RunReservedInputTokensAfter
        ),
        CONSTRAINT CK_AgentLlmTokenReservationRecoveries_Failure CHECK
        (
            (FailureClass = N'local_request_buffer_admission' AND ErrorCode = N'request_buffer_unavailable') OR
            (FailureClass = N'local_request_body_limit' AND ErrorCode = N'request_body_too_large')
        ),
        CONSTRAINT CK_AgentLlmTokenReservationRecoveries_ApprovalEvidenceSha256 CHECK
        (
            DATALENGTH(ApprovalEvidenceSha256) = 64 AND
            ApprovalEvidenceSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        ),
        CONSTRAINT CK_AgentLlmTokenReservationRecoveries_ChangeTicketSha256 CHECK
        (
            DATALENGTH(ChangeTicketSha256) = 64 AND
            ChangeTicketSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        ),
        CONSTRAINT CK_AgentLlmTokenReservationRecoveries_ActorSha256 CHECK
        (
            DATALENGTH(ActorSha256) = 64 AND
            ActorSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        ),
        CONSTRAINT CK_AgentLlmTokenReservationRecoveries_ApprovalWindow CHECK
        (
            ApprovalIssuedAt <= AppliedAt AND
            AppliedAt < ApprovalExpiresAt AND
            ApprovalExpiresAt <= DATEADD(SECOND, 86400, ApprovalIssuedAt)
        )
    );
END;

/* Active legacy dispatches cannot be upgraded safely because their provider usage was never frozen. */
IF EXISTS
(
    SELECT 1
    FROM agent.AgentRunAttempts AS r
    WHERE r.Status = 0
      AND r.LlmTokenAccountingVersion = 0
      AND
      (
          r.AuthorizedLlmDispatches > 0 OR EXISTS
          (
              SELECT 1
              FROM agent.AgentLlmOperations AS o
              INNER JOIN agent.AgentLlmDispatchAttempts AS d ON d.OperationId = o.OperationId
              WHERE o.RunAttemptId = r.RunAttemptId
          )
      )
)
    THROW 51048, 'Drain active legacy run attempts with LLM dispatch history before enabling durable token accounting.', 1;

/* Failure evidence lives on the logical operation as well as the physical dispatch. This permits
   a Prepared operation to fail during RunAttempt finalization without fabricating a dispatch. */
IF OBJECT_ID(N'agent.AgentLlmOperations', N'U') IS NOT NULL
   AND COL_LENGTH(N'agent.AgentLlmOperations', N'FailureClass') IS NULL
    ALTER TABLE agent.AgentLlmOperations ADD FailureClass nvarchar(128) NULL;

IF OBJECT_ID(N'agent.AgentLlmOperations', N'U') IS NOT NULL
   AND COL_LENGTH(N'agent.AgentLlmOperations', N'ErrorCode') IS NULL
    ALTER TABLE agent.AgentLlmOperations ADD ErrorCode nvarchar(256) NULL;

IF OBJECT_ID(N'agent.AgentLlmOperations', N'U') IS NOT NULL
BEGIN
    UPDATE operation
    SET FailureClass = dispatch.FailureClass,
        ErrorCode = dispatch.ErrorCode
    FROM agent.AgentLlmOperations AS operation
    CROSS APPLY
    (
        SELECT TOP (1) attempt.Status, attempt.FailureClass, attempt.ErrorCode
        FROM agent.AgentLlmDispatchAttempts AS attempt
        WHERE attempt.OperationId = operation.OperationId
        ORDER BY attempt.DispatchNo DESC
    ) AS dispatch
    WHERE operation.Status = 4
      AND (operation.FailureClass IS NULL OR operation.ErrorCode IS NULL)
      AND dispatch.Status = 4
      AND dispatch.FailureClass IS NOT NULL
      AND dispatch.ErrorCode IS NOT NULL;

    IF EXISTS
    (
        SELECT 1
        FROM agent.AgentLlmOperations
        WHERE (Status = 4 AND (FailureClass IS NULL OR ErrorCode IS NULL OR FailedAt IS NULL))
           OR (Status <> 4 AND (FailureClass IS NOT NULL OR ErrorCode IS NOT NULL OR FailedAt IS NOT NULL))
    )
        THROW 51034, 'Cannot enforce durable LLM operation failure evidence because incompatible rows exist.', 1;

    IF EXISTS
    (
        SELECT 1
        FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'agent.AgentLlmOperations')
          AND name = N'CK_AgentLlmOperations_FailedState'
    )
        ALTER TABLE agent.AgentLlmOperations DROP CONSTRAINT CK_AgentLlmOperations_FailedState;

    ALTER TABLE agent.AgentLlmOperations WITH CHECK
        ADD CONSTRAINT CK_AgentLlmOperations_FailedState CHECK
        (
            (Status = 4 AND FailureClass IS NOT NULL AND ErrorCode IS NOT NULL AND FailedAt IS NOT NULL) OR
            (Status <> 4 AND FailureClass IS NULL AND ErrorCode IS NULL AND FailedAt IS NULL)
        );
    ALTER TABLE agent.AgentLlmOperations WITH CHECK
        CHECK CONSTRAINT CK_AgentLlmOperations_FailedState;
END;

IF OBJECT_ID(N'agent.AgentActionOperationEvents', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentActionOperationEvents
    (
        JournalEventId bigint IDENTITY(1,1) NOT NULL,
        JobId uniqueidentifier NOT NULL,
        RunAttemptId uniqueidentifier NOT NULL,
        NodeExecutionId uniqueidentifier NOT NULL,
        OperationId uniqueidentifier NOT NULL,
        OperationSequence int NOT NULL,
        EventType nvarchar(100) NOT NULL,
        FromStatus tinyint NULL,
        ToStatus tinyint NOT NULL,
        PublicSummary nvarchar(1000) NULL,
        PayloadHash char(64) NULL,
        PayloadRef nvarchar(1024) NULL,
        WorkerId nvarchar(200) NOT NULL,
        WorkerVersion nvarchar(64) NOT NULL,
        FencingToken bigint NOT NULL,
        CreatedAt datetimeoffset(7) NOT NULL,
        CONSTRAINT PK_AgentActionOperationEvents PRIMARY KEY CLUSTERED (JournalEventId),
        CONSTRAINT UQ_AgentActionOperationEvents_OperationSequence UNIQUE NONCLUSTERED (OperationId, OperationSequence),
        CONSTRAINT FK_AgentActionOperationEvents_Operation FOREIGN KEY (OperationId) REFERENCES agent.AgentActionOperations(OperationId),
        CONSTRAINT CK_AgentActionOperationEvents_Sequence CHECK (OperationSequence > 0),
        CONSTRAINT CK_AgentActionOperationEvents_Fencing CHECK (FencingToken >= 0)
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'agent.AgentRunAttempts') AND name = N'IX_AgentRunAttempts_JobStatus')
    CREATE NONCLUSTERED INDEX IX_AgentRunAttempts_JobStatus
        ON agent.AgentRunAttempts(JobId, Status, AttemptNo DESC);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'agent.AgentNodeExecutions') AND name = N'IX_AgentNodeExecutions_Resume')
    CREATE NONCLUSTERED INDEX IX_AgentNodeExecutions_Resume
        ON agent.AgentNodeExecutions(RunAttemptId, Status, PreparedAt)
        INCLUDE (NodeKeyHash, NodeType, OutputHash, OutputRef);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'agent.AgentActionOperations') AND name = N'IX_AgentActionOperations_Resume')
    CREATE NONCLUSTERED INDEX IX_AgentActionOperations_Resume
        ON agent.AgentActionOperations(Status, DispatchedAt, PreparedAt)
        INCLUDE (NodeExecutionId, ActionType, ReplayClass, InputHash, ExternalIdentity, LastFencingToken);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'agent.AgentLlmOperations') AND name = N'IX_AgentLlmOperations_HashIntegrity')
    CREATE NONCLUSTERED INDEX IX_AgentLlmOperations_HashIntegrity
        ON agent.AgentLlmOperations(RunAttemptId, NodeKeyHash, ActionKeyHash);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'agent.AgentLlmOperations') AND name = N'IX_AgentLlmOperations_Resume')
    CREATE NONCLUSTERED INDEX IX_AgentLlmOperations_Resume
        ON agent.AgentLlmOperations(RunAttemptId, Status, UpdatedAt);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'agent.AgentLlmDispatchAttempts') AND name = N'IX_AgentLlmDispatchAttempts_Resume')
    CREATE NONCLUSTERED INDEX IX_AgentLlmDispatchAttempts_Resume
        ON agent.AgentLlmDispatchAttempts(OperationId, Status, DispatchNo);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'agent.AgentActionOperationEvents') AND name = N'IX_AgentActionOperationEvents_JobResume')
    CREATE NONCLUSTERED INDEX IX_AgentActionOperationEvents_JobResume
        ON agent.AgentActionOperationEvents(JobId, JournalEventId)
        INCLUDE (OperationId, EventType, ToStatus, CreatedAt);
/* The exact names below are part of the startup schema contract and query hints. */
/* Dynamic SQL defers column binding when this batch has just added the idempotency columns. */
EXEC(N'
    IF EXISTS
    (
        SELECT IdempotencyKeyHash
        FROM agent.AgentJobs
        WHERE IdempotencyKeyHash IS NOT NULL
        GROUP BY IdempotencyKeyHash
        HAVING COUNT_BIG(*) > 1
    )
        THROW 51014, ''Cannot create the idempotency index because duplicate key hashes exist.'', 1;
');

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentJobs')
      AND name = N'UX_AgentJobs_IdempotencyKeyHash'
)
    EXEC(N'CREATE UNIQUE NONCLUSTERED INDEX UX_AgentJobs_IdempotencyKeyHash
        ON agent.AgentJobs(IdempotencyKeyHash)
        INCLUDE (IdempotencyRequestHash, JobId)
        WHERE IdempotencyKeyHash IS NOT NULL;');

EXEC(N'
    IF EXISTS
    (
        SELECT DecisionIdempotencyKeyHash
        FROM agent.AgentJobs
        WHERE DecisionIdempotencyKeyHash IS NOT NULL
        GROUP BY DecisionIdempotencyKeyHash
        HAVING COUNT_BIG(*) > 1
    )
        THROW 51310, ''Cannot create decision idempotency uniqueness because duplicate key hashes exist.'', 1;
');

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentJobs')
      AND name = N'UX_AgentJobs_DecisionIdempotencyKeyHash'
)
    EXEC(N'CREATE UNIQUE NONCLUSTERED INDEX UX_AgentJobs_DecisionIdempotencyKeyHash
        ON agent.AgentJobs(DecisionIdempotencyKeyHash)
        INCLUDE (DecisionIdempotencyRequestHash, JobId, TenantIdSha256, PrincipalIdSha256)
        WHERE DecisionIdempotencyKeyHash IS NOT NULL
        WITH (IGNORE_DUP_KEY = OFF);');

EXEC(N'
    IF EXISTS
    (
        SELECT ParentJobId
        FROM agent.AgentJobs
        WHERE ParentJobId IS NOT NULL
        GROUP BY ParentJobId
        HAVING COUNT_BIG(*) > 1
    )
        THROW 51019, ''Cannot create retry successor uniqueness because duplicate direct successors exist.'', 1;
');

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentJobs')
      AND name = N'UX_AgentJobs_ParentJobId'
)
    EXEC(N'CREATE UNIQUE NONCLUSTERED INDEX UX_AgentJobs_ParentJobId
        ON agent.AgentJobs(ParentJobId)
        INCLUDE (JobId)
        WHERE ParentJobId IS NOT NULL;');

IF EXISTS
(
    SELECT 1
    FROM sys.indexes AS i
    WHERE i.object_id = OBJECT_ID(N'agent.AgentJobs')
      AND i.name = N'UX_AgentJobs_OwnerJobId'
      AND
      (
          i.is_unique <> 1 OR i.type <> 2 OR i.is_disabled = 1 OR
          i.is_hypothetical = 1 OR i.has_filter = 1 OR
          (
              SELECT COUNT(*)
              FROM sys.index_columns AS ic
              WHERE ic.object_id = i.object_id
                AND ic.index_id = i.index_id
                AND ic.key_ordinal > 0
          ) <> 3 OR
          EXISTS
          (
              SELECT 1
              FROM
              (
                  VALUES
                      (1, N'JobId'),
                      (2, N'TenantIdSha256'),
                      (3, N'PrincipalIdSha256')
              ) AS expected(KeyOrdinal, ColumnName)
              LEFT JOIN sys.index_columns AS ic
                  ON ic.object_id = i.object_id
                 AND ic.index_id = i.index_id
                 AND ic.key_ordinal = expected.KeyOrdinal
              LEFT JOIN sys.columns AS c
                  ON c.object_id = ic.object_id
                 AND c.column_id = ic.column_id
              WHERE c.name IS NULL OR c.name <> expected.ColumnName
          )
      )
)
    DROP INDEX UX_AgentJobs_OwnerJobId ON agent.AgentJobs;

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentJobs')
      AND name = N'UX_AgentJobs_OwnerJobId'
)
    CREATE UNIQUE NONCLUSTERED INDEX UX_AgentJobs_OwnerJobId
        ON agent.AgentJobs(JobId, TenantIdSha256, PrincipalIdSha256);

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentJobs')
      AND name = N'IX_AgentJobs_Admission'
)
    EXEC(N'CREATE NONCLUSTERED INDEX IX_AgentJobs_Admission
        ON agent.AgentJobs(Status, JobId);');

IF EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentJobs')
      AND name = N'IX_AgentJobs_Claim'
)
AND
(
    (SELECT COUNT(*)
     FROM sys.indexes AS i
     INNER JOIN sys.index_columns AS ic
         ON ic.object_id = i.object_id AND ic.index_id = i.index_id
     WHERE i.object_id = OBJECT_ID(N'agent.AgentJobs')
       AND i.name = N'IX_AgentJobs_Claim'
       AND ic.key_ordinal > 0) <> 7
    OR EXISTS
    (
        SELECT 1
        FROM
        (
            VALUES
                (1, N'DeploymentRouteSchemaVersion'),
                (2, N'DeploymentRouteSha256'),
                (3, N'Status'),
                (4, N'NextAttemptAt'),
                (5, N'LeaseExpiresAt'),
                (6, N'CreatedAt'),
                (7, N'JobId')
        ) AS expected(KeyOrdinal, ColumnName)
        LEFT JOIN sys.indexes AS i
            ON i.object_id = OBJECT_ID(N'agent.AgentJobs')
           AND i.name = N'IX_AgentJobs_Claim'
        LEFT JOIN sys.index_columns AS ic
            ON ic.object_id = i.object_id
           AND ic.index_id = i.index_id
           AND ic.key_ordinal = expected.KeyOrdinal
        LEFT JOIN sys.columns AS c
            ON c.object_id = ic.object_id
           AND c.column_id = ic.column_id
        WHERE c.name IS NULL OR c.name <> expected.ColumnName
    )
)
    DROP INDEX IX_AgentJobs_Claim ON agent.AgentJobs;

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentJobs')
      AND name = N'IX_AgentJobs_Claim'
)
    EXEC(N'CREATE NONCLUSTERED INDEX IX_AgentJobs_Claim
        ON agent.AgentJobs(
            DeploymentRouteSchemaVersion,
            DeploymentRouteSha256,
            Status,
            NextAttemptAt,
            LeaseExpiresAt,
            CreatedAt,
            JobId)
        INCLUDE (CancellationRequested, LeaseOwner, FencingToken);');

IF EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentJobs')
      AND name = N'IX_AgentJobs_DecisionClaim'
)
AND
(
    (SELECT COUNT(*)
     FROM sys.indexes AS i
     INNER JOIN sys.index_columns AS ic
         ON ic.object_id = i.object_id AND ic.index_id = i.index_id
     WHERE i.object_id = OBJECT_ID(N'agent.AgentJobs')
       AND i.name = N'IX_AgentJobs_DecisionClaim'
       AND ic.key_ordinal > 0) <> 6
    OR EXISTS
    (
        SELECT 1
        FROM
        (
            VALUES
                (1, N'DeploymentRouteSchemaVersion'),
                (2, N'DeploymentRouteSha256'),
                (3, N'Status'),
                (4, N'LeaseExpiresAt'),
                (5, N'UpdatedAt'),
                (6, N'JobId')
        ) AS expected(KeyOrdinal, ColumnName)
        LEFT JOIN sys.indexes AS i
            ON i.object_id = OBJECT_ID(N'agent.AgentJobs')
           AND i.name = N'IX_AgentJobs_DecisionClaim'
        LEFT JOIN sys.index_columns AS ic
            ON ic.object_id = i.object_id
           AND ic.index_id = i.index_id
           AND ic.key_ordinal = expected.KeyOrdinal
        LEFT JOIN sys.columns AS c
            ON c.object_id = ic.object_id
           AND c.column_id = ic.column_id
        WHERE c.name IS NULL OR c.name <> expected.ColumnName
    )
)
    DROP INDEX IX_AgentJobs_DecisionClaim ON agent.AgentJobs;

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentJobs')
      AND name = N'IX_AgentJobs_DecisionClaim'
)
    EXEC(N'CREATE NONCLUSTERED INDEX IX_AgentJobs_DecisionClaim
        ON agent.AgentJobs(
            DeploymentRouteSchemaVersion,
            DeploymentRouteSha256,
            Status,
            LeaseExpiresAt,
            UpdatedAt,
            JobId)
        INCLUDE (CancellationRequested, LeaseOwner, FencingToken);');

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentJobs')
      AND name = N'IX_AgentJobs_UpdatedAt'
)
    EXEC(N'CREATE NONCLUSTERED INDEX IX_AgentJobs_UpdatedAt
        ON agent.AgentJobs(UpdatedAt, JobId);');

IF NOT EXISTS
(
    SELECT 1 FROM sys.foreign_keys
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentJobs')
      AND name = N'FK_AgentJobs_ParentJob'
)
    ALTER TABLE agent.AgentJobs WITH CHECK
        ADD CONSTRAINT FK_AgentJobs_ParentJob
        FOREIGN KEY (ParentJobId) REFERENCES agent.AgentJobs(JobId);

ALTER TABLE agent.AgentJobs WITH CHECK
    CHECK CONSTRAINT FK_AgentJobs_ParentJob;

IF EXISTS
(
    SELECT 1 FROM sys.foreign_keys
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentJobs')
      AND name = N'FK_AgentJobs_ParentJobOwner'
)
    ALTER TABLE agent.AgentJobs DROP CONSTRAINT FK_AgentJobs_ParentJobOwner;

IF EXISTS
(
    SELECT 1
    FROM agent.AgentJobs AS child
    INNER JOIN agent.AgentJobs AS parent ON parent.JobId = child.ParentJobId
    WHERE child.TenantIdSha256 <> parent.TenantIdSha256
       OR child.PrincipalIdSha256 <> parent.PrincipalIdSha256
)
    THROW 51294, 'Cannot add retry owner isolation because a parent and successor have different resource owners.', 1;

ALTER TABLE agent.AgentJobs WITH CHECK
    ADD CONSTRAINT FK_AgentJobs_ParentJobOwner
    FOREIGN KEY (ParentJobId, TenantIdSha256, PrincipalIdSha256)
    REFERENCES agent.AgentJobs(JobId, TenantIdSha256, PrincipalIdSha256);
ALTER TABLE agent.AgentJobs WITH CHECK
    CHECK CONSTRAINT FK_AgentJobs_ParentJobOwner;

IF EXISTS
(
    SELECT 1
    FROM agent.AgentJobEvents AS e
    LEFT JOIN agent.AgentJobs AS j ON j.JobId = e.JobId
    WHERE j.JobId IS NULL
)
    THROW 51012, 'Cannot add the event foreign key because orphaned agent job events exist.', 1;

IF NOT EXISTS
(
    SELECT 1 FROM sys.foreign_keys
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentJobEvents')
      AND name = N'FK_AgentJobEvents_AgentJobs'
)
    ALTER TABLE agent.AgentJobEvents WITH CHECK
        ADD CONSTRAINT FK_AgentJobEvents_AgentJobs
        FOREIGN KEY (JobId) REFERENCES agent.AgentJobs(JobId) ON DELETE CASCADE;

IF EXISTS
(
    SELECT 1
    FROM agent.AgentJobCancellationRequests AS request
    LEFT JOIN agent.AgentJobs AS job ON job.JobId = request.JobId
    WHERE job.JobId IS NULL
)
    THROW 51041, 'Cannot add the cancellation-request foreign key because orphaned receipts exist.', 1;

IF NOT EXISTS
(
    SELECT 1 FROM sys.foreign_keys
    WHERE parent_object_id = OBJECT_ID(N'agent.AgentJobCancellationRequests')
      AND name = N'FK_AgentJobCancellationRequests_AgentJobs'
)
    ALTER TABLE agent.AgentJobCancellationRequests WITH CHECK
        ADD CONSTRAINT FK_AgentJobCancellationRequests_AgentJobs
        FOREIGN KEY (JobId) REFERENCES agent.AgentJobs(JobId) ON DELETE CASCADE;

IF EXISTS
(
    SELECT 1
    FROM agent.AgentJobs AS job
    WHERE job.CancellationRequested = 1
      AND NOT EXISTS
      (
          SELECT 1
          FROM agent.AgentJobCancellationRequests AS request
          WHERE request.JobId = job.JobId
      )
)
    THROW 51042, 'Cancellation-requested jobs require an immutable request receipt before schema activation.', 1;

/*
    Publish the LLM dispatch deadline trigger in the same transaction as DeadlineAt and the
    durable budget columns. sqlcmd keeps the explicit transaction open across GO batches, and
    CREATE TRIGGER must be the first statement in its batch. Committing first would expose a
    deployment window in which an old Worker could authorize a post-deadline dispatch.
*/
GO
CREATE OR ALTER TRIGGER agent.TR_AgentRunAttempts_EnforceLlmDispatchDeadline
ON agent.AgentRunAttempts
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;

    IF EXISTS
    (
        SELECT 1
        FROM inserted AS i
        INNER JOIN deleted AS d ON d.RunAttemptId = i.RunAttemptId
        WHERE i.AuthorizedLlmDispatches > d.AuthorizedLlmDispatches
          AND i.DeadlineAt <= SYSUTCDATETIME()
    )
        THROW 51045, 'Cannot authorize an LLM dispatch after the durable run-attempt deadline.', 1;
END;
GO

CREATE OR ALTER TRIGGER agent.TR_AgentLlmDispatchAttempts_GuardReleasedAccounting
ON agent.AgentLlmDispatchAttempts
AFTER INSERT, UPDATE
AS
BEGIN
    SET NOCOUNT ON;

    /* Released rows are append-only accounting tombstones. Even a no-op UPDATE is rejected. */
    IF EXISTS
    (
        SELECT 1
        FROM deleted AS d
        INNER JOIN inserted AS i
            ON i.OperationId = d.OperationId AND i.DispatchNo = d.DispatchNo
        WHERE d.TokenAccountingState = 2
    )
        THROW 51350, 'Released LLM token reservations are immutable.', 1;

    /* A release is valid only as a Held-to-Released transition on an existing dispatch. */
    IF EXISTS
    (
        SELECT 1
        FROM inserted AS i
        LEFT JOIN deleted AS d
            ON d.OperationId = i.OperationId AND d.DispatchNo = i.DispatchNo
        WHERE i.TokenAccountingState = 2
          AND (d.OperationId IS NULL OR d.TokenAccountingState <> 0)
    )
        THROW 51351, 'LLM token reservations may only transition from Held to Released.', 1;

    IF EXISTS
    (
        SELECT 1
        FROM inserted AS i
        INNER JOIN deleted AS d
            ON d.OperationId = i.OperationId AND d.DispatchNo = i.DispatchNo
        WHERE i.TokenAccountingState = 2 AND d.TokenAccountingState = 0
    )
    BEGIN
        IF COALESCE(IS_ROLEMEMBER(N'coding_agent_llm_token_reservation_operator'), 0) <> 1
           AND COALESCE(IS_ROLEMEMBER(N'db_owner'), 0) <> 1
           AND COALESCE(IS_SRVROLEMEMBER(N'sysadmin'), 0) <> 1
            THROW 51352, 'The current identity is not authorized to release LLM token reservations.', 1;

        /* The operator may change only the accounting state; every approved fact stays frozen. */
        IF UPDATE(OperationId) OR UPDATE(DispatchNo) OR UPDATE(Status) OR UPDATE(ModelId) OR
           UPDATE(RouteFingerprint) OR UPDATE(StructuredOutput) OR UPDATE(RequestHash) OR
           UPDATE(LlmTokenAccountingVersion) OR UPDATE(ReservedInputTokens) OR
           UPDATE(ReservedOutputTokens) OR UPDATE(ReservedTotalTokens) OR UPDATE(InputTokens) OR
           UPDATE(OutputTokens) OR UPDATE(TotalTokens) OR UPDATE(TokenUsageSettledAt) OR
           UPDATE(RawResponse) OR UPDATE(RawResponseHash) OR UPDATE(FailureClass) OR
           UPDATE(ErrorCode) OR UPDATE(LastLeaseOwner) OR UPDATE(LastFencingToken) OR
           UPDATE(AuthorizedAt) OR UPDATE(ObservedAt) OR UPDATE(CompletedAt)
            THROW 51353, 'A release transition may change only TokenAccountingState.', 1;
    END;
END;
GO

CREATE OR ALTER TRIGGER agent.TR_AgentLlmOperations_GuardReleasedReservationEvidence
ON agent.AgentLlmOperations
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;

    IF EXISTS
    (
        SELECT 1
        FROM inserted AS i
        INNER JOIN deleted AS d ON d.OperationId = i.OperationId
        WHERE EXISTS
        (
            SELECT 1
            FROM agent.AgentLlmDispatchAttempts AS dispatch
            WHERE dispatch.OperationId = i.OperationId
              AND dispatch.TokenAccountingState = 2
        )
    )
        THROW 51354, 'LLM operations with released reservations are immutable.', 1;
END;
GO

CREATE OR ALTER TRIGGER agent.TR_AgentLlmTokenReservationRecoveries_Immutable
ON agent.AgentLlmTokenReservationRecoveries
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    IF EXISTS (SELECT 1 FROM deleted)
        THROW 51355, 'LLM token reservation recovery evidence is immutable.', 1;
END;
GO

CREATE OR ALTER PROCEDURE agent.FreezeAgentRunAttemptLlmBudget
    @JobId uniqueidentifier,
    @RunId uniqueidentifier,
    @RunAttemptId uniqueidentifier,
    @AttemptNo int,
    @LeaseOwner nvarchar(200),
    @FencingToken bigint,
    @MaxLlmDispatches int,
    @MaxLlmInputTokens bigint,
    @MaxLlmOutputTokens bigint,
    @MaxLlmTotalTokens bigint
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @MaxLlmDispatches <= 0 OR
       @MaxLlmInputTokens <= 0 OR @MaxLlmOutputTokens <= 0 OR @MaxLlmTotalTokens <= 0 OR
       @MaxLlmTotalTokens - @MaxLlmInputTokens > @MaxLlmOutputTokens
        THROW 51049, 'Durable LLM dispatch and token maxima must be positive and compatible.', 1;

    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
    UPDATE r WITH (UPDLOCK, HOLDLOCK)
    SET LlmTokenAccountingVersion = 1,
        MaxLlmDispatches = @MaxLlmDispatches,
        MaxLlmInputTokens = @MaxLlmInputTokens,
        MaxLlmOutputTokens = @MaxLlmOutputTokens,
        MaxLlmTotalTokens = @MaxLlmTotalTokens,
        UpdatedAt = @Now
    FROM agent.AgentRunAttempts AS r
    INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK) ON j.JobId = r.JobId
    WHERE r.RunAttemptId = @RunAttemptId
      AND r.JobId = @JobId
      AND r.RunId = @RunId
      AND r.AttemptNo = @AttemptNo
      AND r.Status = 0
      AND r.FinalizationTargetStatus IS NULL
      AND j.LeaseOwner = @LeaseOwner
      AND j.FencingToken = @FencingToken
      AND j.LeaseExpiresAt > @Now
      AND r.LlmTokenAccountingVersion = 0
      AND r.MaxLlmDispatches = 0
      AND r.AuthorizedLlmDispatches = 0
      AND r.MaxLlmInputTokens = 0 AND r.MaxLlmOutputTokens = 0 AND r.MaxLlmTotalTokens = 0
      AND r.ReservedLlmInputTokens = 0 AND r.ReservedLlmOutputTokens = 0 AND r.ReservedLlmTotalTokens = 0
      AND r.ConsumedLlmInputTokens = 0 AND r.ConsumedLlmOutputTokens = 0 AND r.ConsumedLlmTotalTokens = 0
      AND NOT EXISTS
      (
          SELECT 1
          FROM agent.AgentLlmOperations AS o
          INNER JOIN agent.AgentLlmDispatchAttempts AS d ON d.OperationId = o.OperationId
          WHERE o.RunAttemptId = r.RunAttemptId
      );

    IF @@ROWCOUNT <> 1
        THROW 51047, 'Run-attempt LLM budget is stale, partially frozen, or has legacy dispatch history.', 1;
END;
GO

CREATE OR ALTER PROCEDURE agent.ReleaseAgentLlmPreDispatchTokenReservation
    @RecoveryId uniqueidentifier,
    @RunAttemptId uniqueidentifier,
    @OperationId uniqueidentifier,
    @DispatchNo int,
    @RecoveryContractVersion smallint,
    @HandlerVersion nvarchar(256),
    @OperationInputHash varchar(128),
    @RequestHash varchar(128),
    @ExpectedRunAttemptFencingToken bigint,
    @ExpectedDispatchFencingToken bigint,
    @ReservedInputTokens bigint,
    @ReservedOutputTokens bigint,
    @ReservedTotalTokens bigint,
    @RunReservedInputTokensBefore bigint,
    @RunReservedOutputTokensBefore bigint,
    @RunReservedTotalTokensBefore bigint,
    @RunReservedInputTokensAfter bigint,
    @RunReservedOutputTokensAfter bigint,
    @RunReservedTotalTokensAfter bigint,
    @FailureClass nvarchar(256),
    @ErrorCode nvarchar(512),
    @ApprovalEvidenceSha256 varchar(128),
    @ChangeTicketSha256 varchar(128),
    @ActorSha256 varchar(128),
    @ApprovalIssuedAt datetimeoffset(7),
    @ApprovalExpiresAt datetimeoffset(7)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;

    DECLARE @Now datetimeoffset(7);

    IF @RecoveryId IS NULL OR @RecoveryId = '00000000-0000-0000-0000-000000000000' OR
       @RunAttemptId IS NULL OR @RunAttemptId = '00000000-0000-0000-0000-000000000000' OR
       @OperationId IS NULL OR @OperationId = '00000000-0000-0000-0000-000000000000' OR
       @DispatchNo IS NULL OR @DispatchNo <= 0 OR
       @RecoveryContractVersion IS NULL OR @RecoveryContractVersion <> 1 OR
       @HandlerVersion IS NULL OR
       @HandlerVersion COLLATE Latin1_General_100_BIN2 <> N'semantic-kernel-json/v10' OR
       @ExpectedRunAttemptFencingToken IS NULL OR @ExpectedRunAttemptFencingToken <= 0 OR
       @ExpectedDispatchFencingToken IS NULL OR @ExpectedDispatchFencingToken <= 0 OR
       @ReservedInputTokens IS NULL OR @ReservedOutputTokens IS NULL OR @ReservedTotalTokens IS NULL OR
       @RunReservedInputTokensBefore IS NULL OR @RunReservedOutputTokensBefore IS NULL OR
       @RunReservedTotalTokensBefore IS NULL OR @RunReservedInputTokensAfter IS NULL OR
       @RunReservedOutputTokensAfter IS NULL OR @RunReservedTotalTokensAfter IS NULL OR
       @FailureClass IS NULL OR @ErrorCode IS NULL
        THROW 51356, 'The token reservation recovery envelope is incomplete or unsupported.', 1;

    IF @OperationInputHash IS NULL OR DATALENGTH(@OperationInputHash) <> 64 OR
       @OperationInputHash LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @RequestHash IS NULL OR DATALENGTH(@RequestHash) <> 64 OR
       @RequestHash LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @ApprovalEvidenceSha256 IS NULL OR DATALENGTH(@ApprovalEvidenceSha256) <> 64 OR
       @ApprovalEvidenceSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @ChangeTicketSha256 IS NULL OR DATALENGTH(@ChangeTicketSha256) <> 64 OR
       @ChangeTicketSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @ActorSha256 IS NULL OR DATALENGTH(@ActorSha256) <> 64 OR
       @ActorSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        THROW 51357, 'Recovery hashes must be canonical lowercase SHA-256 values.', 1;

    IF @ReservedInputTokens < 0 OR @ReservedOutputTokens < 0 OR @ReservedTotalTokens <= 0 OR
       @ReservedInputTokens > @ReservedTotalTokens OR
       @ReservedOutputTokens <> @ReservedTotalTokens - @ReservedInputTokens OR
       @RunReservedInputTokensBefore < @ReservedInputTokens OR
       @RunReservedOutputTokensBefore < @ReservedOutputTokens OR
       @RunReservedTotalTokensBefore < @ReservedTotalTokens OR
       @RunReservedInputTokensBefore > @RunReservedTotalTokensBefore OR
       @RunReservedOutputTokensBefore <> @RunReservedTotalTokensBefore - @RunReservedInputTokensBefore OR
       @RunReservedInputTokensAfter <> @RunReservedInputTokensBefore - @ReservedInputTokens OR
       @RunReservedOutputTokensAfter <> @RunReservedOutputTokensBefore - @ReservedOutputTokens OR
       @RunReservedTotalTokensAfter <> @RunReservedTotalTokensBefore - @ReservedTotalTokens OR
       @RunReservedInputTokensAfter < 0 OR @RunReservedOutputTokensAfter < 0 OR
       @RunReservedTotalTokensAfter < 0 OR
       @RunReservedInputTokensAfter > @RunReservedTotalTokensAfter OR
       @RunReservedOutputTokensAfter <> @RunReservedTotalTokensAfter - @RunReservedInputTokensAfter
        THROW 51358, 'The approved reservation arithmetic is invalid.', 1;

    IF NOT
    (
        (@FailureClass COLLATE Latin1_General_100_BIN2 = N'local_request_buffer_admission' AND
         @ErrorCode COLLATE Latin1_General_100_BIN2 = N'request_buffer_unavailable') OR
        (@FailureClass COLLATE Latin1_General_100_BIN2 = N'local_request_body_limit' AND
         @ErrorCode COLLATE Latin1_General_100_BIN2 = N'request_body_too_large')
    )
        THROW 51359, 'Only proven pre-dispatch request-side failures may release a reservation.', 1;

    IF @ApprovalIssuedAt IS NULL OR @ApprovalExpiresAt IS NULL OR
       @ApprovalExpiresAt <= @ApprovalIssuedAt OR
       @ApprovalExpiresAt > DATEADD(SECOND, 86400, @ApprovalIssuedAt)
        THROW 51360, 'The protected recovery approval window is invalid.', 1;

    BEGIN TRY
        BEGIN TRANSACTION;

        DECLARE @RunStatus tinyint;
        DECLARE @RunAccountingVersion smallint;
        DECLARE @RunFencingToken bigint;
        DECLARE @CurrentRunReservedInput bigint;
        DECLARE @CurrentRunReservedOutput bigint;
        DECLARE @CurrentRunReservedTotal bigint;

        SELECT
            @RunStatus = Status,
            @RunAccountingVersion = LlmTokenAccountingVersion,
            @RunFencingToken = FencingToken,
            @CurrentRunReservedInput = ReservedLlmInputTokens,
            @CurrentRunReservedOutput = ReservedLlmOutputTokens,
            @CurrentRunReservedTotal = ReservedLlmTotalTokens
        FROM agent.AgentRunAttempts WITH (UPDLOCK, HOLDLOCK)
        WHERE RunAttemptId = @RunAttemptId;

        IF @RunStatus IS NULL
            THROW 51361, 'The approved run attempt does not exist.', 1;

        DECLARE @ExistingAppliedAt datetimeoffset(7);
        SELECT @ExistingAppliedAt = AppliedAt
        FROM agent.AgentLlmTokenReservationRecoveries WITH (UPDLOCK, HOLDLOCK)
        WHERE RecoveryId = @RecoveryId;

        IF @ExistingAppliedAt IS NOT NULL
        BEGIN
            IF NOT EXISTS
            (
                SELECT 1
                FROM agent.AgentLlmTokenReservationRecoveries
                WHERE RecoveryId = @RecoveryId
                  AND RunAttemptId = @RunAttemptId AND OperationId = @OperationId AND DispatchNo = @DispatchNo
                  AND RecoveryContractVersion = @RecoveryContractVersion
                  AND HandlerVersion COLLATE Latin1_General_100_BIN2 = @HandlerVersion
                  AND OperationInputHash = @OperationInputHash AND RequestHash = @RequestHash
                  AND ExpectedRunAttemptFencingToken = @ExpectedRunAttemptFencingToken
                  AND ExpectedDispatchFencingToken = @ExpectedDispatchFencingToken
                  AND ReservedInputTokens = @ReservedInputTokens
                  AND ReservedOutputTokens = @ReservedOutputTokens
                  AND ReservedTotalTokens = @ReservedTotalTokens
                  AND RunReservedInputTokensBefore = @RunReservedInputTokensBefore
                  AND RunReservedOutputTokensBefore = @RunReservedOutputTokensBefore
                  AND RunReservedTotalTokensBefore = @RunReservedTotalTokensBefore
                  AND RunReservedInputTokensAfter = @RunReservedInputTokensAfter
                  AND RunReservedOutputTokensAfter = @RunReservedOutputTokensAfter
                  AND RunReservedTotalTokensAfter = @RunReservedTotalTokensAfter
                  AND FailureClass COLLATE Latin1_General_100_BIN2 = @FailureClass
                  AND ErrorCode COLLATE Latin1_General_100_BIN2 = @ErrorCode
                  AND ApprovalEvidenceSha256 = @ApprovalEvidenceSha256
                  AND ChangeTicketSha256 = @ChangeTicketSha256
                  AND ActorSha256 = @ActorSha256
                  AND ApprovalIssuedAt = @ApprovalIssuedAt
                  AND ApprovalExpiresAt = @ApprovalExpiresAt
            )
                THROW 51362, 'RecoveryId is already bound to a different approval envelope.', 1;

            COMMIT TRANSACTION;
            SELECT CAST(0 AS bit) AS WasApplied, @RecoveryId AS RecoveryId, @ExistingAppliedAt AS AppliedAt;
            RETURN;
        END;

        IF EXISTS
        (
            SELECT 1
            FROM agent.AgentLlmTokenReservationRecoveries WITH (UPDLOCK, HOLDLOCK)
            WHERE OperationId = @OperationId AND DispatchNo = @DispatchNo
        )
            THROW 51363, 'The dispatch reservation was already released by another RecoveryId.', 1;

        IF @RunStatus = 0 OR @RunAccountingVersion <> 1 OR
           @RunFencingToken <> @ExpectedRunAttemptFencingToken OR
           @CurrentRunReservedInput <> @RunReservedInputTokensBefore OR
           @CurrentRunReservedOutput <> @RunReservedOutputTokensBefore OR
           @CurrentRunReservedTotal <> @RunReservedTotalTokensBefore
            THROW 51364, 'The run attempt is active, stale, or no longer matches the approved ledger state.', 1;

        DECLARE @OperationRunAttemptId uniqueidentifier;
        DECLARE @OperationStatus tinyint;
        DECLARE @OperationHandlerVersion nvarchar(128);
        DECLARE @PersistedOperationInputHash char(64);
        DECLARE @OperationFailureClass nvarchar(128);
        DECLARE @OperationErrorCode nvarchar(256);
        DECLARE @OperationFencingToken bigint;

        SELECT
            @OperationRunAttemptId = RunAttemptId,
            @OperationStatus = Status,
            @OperationHandlerVersion = HandlerVersion,
            @PersistedOperationInputHash = InputHash,
            @OperationFailureClass = FailureClass,
            @OperationErrorCode = ErrorCode,
            @OperationFencingToken = LastFencingToken
        FROM agent.AgentLlmOperations WITH (UPDLOCK, HOLDLOCK)
        WHERE OperationId = @OperationId;

        IF @OperationRunAttemptId IS NULL OR @OperationRunAttemptId <> @RunAttemptId OR
           @OperationStatus IS NULL OR @OperationStatus <> 4 OR
           @OperationHandlerVersion IS NULL OR
           @OperationHandlerVersion COLLATE Latin1_General_100_BIN2 <> @HandlerVersion OR
           @PersistedOperationInputHash IS NULL OR
           @PersistedOperationInputHash COLLATE Latin1_General_100_BIN2 <> @OperationInputHash OR
           @OperationFailureClass IS NULL OR
           @OperationFailureClass COLLATE Latin1_General_100_BIN2 <> @FailureClass OR
           @OperationErrorCode IS NULL OR
           @OperationErrorCode COLLATE Latin1_General_100_BIN2 <> @ErrorCode OR
           @OperationFencingToken IS NULL OR
           @OperationFencingToken <> @ExpectedDispatchFencingToken
            THROW 51365, 'The failed logical operation does not match the approved recovery evidence.', 1;

        DECLARE @DispatchStatus tinyint;
        DECLARE @DispatchAccountingVersion smallint;
        DECLARE @DispatchAccountingState tinyint;
        DECLARE @DispatchRequestHash char(64);
        DECLARE @DispatchReservedInput bigint;
        DECLARE @DispatchReservedOutput bigint;
        DECLARE @DispatchReservedTotal bigint;
        DECLARE @DispatchInput bigint;
        DECLARE @DispatchOutput bigint;
        DECLARE @DispatchTotal bigint;
        DECLARE @DispatchSettledAt datetimeoffset(7);
        DECLARE @DispatchRawResponse nvarchar(max);
        DECLARE @DispatchRawResponseHash char(64);
        DECLARE @DispatchFailureClass nvarchar(128);
        DECLARE @DispatchErrorCode nvarchar(256);
        DECLARE @DispatchFencingToken bigint;

        SELECT
            @DispatchStatus = Status,
            @DispatchAccountingVersion = LlmTokenAccountingVersion,
            @DispatchAccountingState = TokenAccountingState,
            @DispatchRequestHash = RequestHash,
            @DispatchReservedInput = ReservedInputTokens,
            @DispatchReservedOutput = ReservedOutputTokens,
            @DispatchReservedTotal = ReservedTotalTokens,
            @DispatchInput = InputTokens,
            @DispatchOutput = OutputTokens,
            @DispatchTotal = TotalTokens,
            @DispatchSettledAt = TokenUsageSettledAt,
            @DispatchRawResponse = RawResponse,
            @DispatchRawResponseHash = RawResponseHash,
            @DispatchFailureClass = FailureClass,
            @DispatchErrorCode = ErrorCode,
            @DispatchFencingToken = LastFencingToken
        FROM agent.AgentLlmDispatchAttempts WITH (UPDLOCK, HOLDLOCK)
        WHERE OperationId = @OperationId AND DispatchNo = @DispatchNo;

        IF @DispatchStatus IS NULL OR @DispatchStatus <> 4 OR
           @DispatchAccountingVersion IS NULL OR @DispatchAccountingVersion <> 1 OR
           @DispatchAccountingState IS NULL OR @DispatchAccountingState <> 0 OR
           @DispatchReservedInput IS NULL OR @DispatchReservedOutput IS NULL OR
           @DispatchReservedTotal IS NULL OR @DispatchRequestHash IS NULL OR
           @DispatchRequestHash COLLATE Latin1_General_100_BIN2 <> @RequestHash OR
           @DispatchReservedInput <> @ReservedInputTokens OR
           @DispatchReservedOutput <> @ReservedOutputTokens OR
           @DispatchReservedTotal <> @ReservedTotalTokens OR
           @DispatchInput IS NOT NULL OR @DispatchOutput IS NOT NULL OR @DispatchTotal IS NOT NULL OR
           @DispatchSettledAt IS NOT NULL OR @DispatchRawResponse IS NOT NULL OR
           @DispatchRawResponseHash IS NOT NULL OR
           @DispatchFailureClass IS NULL OR
           @DispatchFailureClass COLLATE Latin1_General_100_BIN2 <> @FailureClass OR
           @DispatchErrorCode IS NULL OR
           @DispatchErrorCode COLLATE Latin1_General_100_BIN2 <> @ErrorCode OR
           @DispatchFencingToken IS NULL OR
           @DispatchFencingToken <> @ExpectedDispatchFencingToken
            THROW 51366, 'The definitive-failure dispatch does not match the approved held reservation.', 1;

        SET @Now = SYSUTCDATETIME();
        IF @ApprovalIssuedAt > @Now OR @Now >= @ApprovalExpiresAt
            THROW 51360, 'The protected recovery approval is not currently valid.', 1;

        UPDATE agent.AgentRunAttempts
        SET ReservedLlmInputTokens = @RunReservedInputTokensAfter,
            ReservedLlmOutputTokens = @RunReservedOutputTokensAfter,
            ReservedLlmTotalTokens = @RunReservedTotalTokensAfter,
            UpdatedAt = @Now
        WHERE RunAttemptId = @RunAttemptId
          AND Status <> 0
          AND LlmTokenAccountingVersion = 1
          AND FencingToken = @ExpectedRunAttemptFencingToken
          AND ReservedLlmInputTokens = @RunReservedInputTokensBefore
          AND ReservedLlmOutputTokens = @RunReservedOutputTokensBefore
          AND ReservedLlmTotalTokens = @RunReservedTotalTokensBefore;

        IF @@ROWCOUNT <> 1
            THROW 51367, 'The run reservation aggregate changed before recovery could be applied.', 1;

        UPDATE agent.AgentLlmDispatchAttempts
        SET TokenAccountingState = 2
        WHERE OperationId = @OperationId AND DispatchNo = @DispatchNo
          AND Status = 4 AND LlmTokenAccountingVersion = 1 AND TokenAccountingState = 0
          AND LastFencingToken = @ExpectedDispatchFencingToken;

        IF @@ROWCOUNT <> 1
            THROW 51368, 'The dispatch reservation changed before recovery could be applied.', 1;

        INSERT agent.AgentLlmTokenReservationRecoveries
        (
            RecoveryId, RunAttemptId, OperationId, DispatchNo, RecoveryContractVersion, HandlerVersion,
            OperationInputHash, RequestHash, ExpectedRunAttemptFencingToken, ExpectedDispatchFencingToken,
            ReservedInputTokens, ReservedOutputTokens, ReservedTotalTokens,
            RunReservedInputTokensBefore, RunReservedOutputTokensBefore, RunReservedTotalTokensBefore,
            RunReservedInputTokensAfter, RunReservedOutputTokensAfter, RunReservedTotalTokensAfter,
            FailureClass, ErrorCode, ApprovalEvidenceSha256, ChangeTicketSha256, ActorSha256,
            ApprovalIssuedAt, ApprovalExpiresAt, AppliedAt
        )
        VALUES
        (
            @RecoveryId, @RunAttemptId, @OperationId, @DispatchNo, @RecoveryContractVersion, @HandlerVersion,
            @OperationInputHash, @RequestHash, @ExpectedRunAttemptFencingToken, @ExpectedDispatchFencingToken,
            @ReservedInputTokens, @ReservedOutputTokens, @ReservedTotalTokens,
            @RunReservedInputTokensBefore, @RunReservedOutputTokensBefore, @RunReservedTotalTokensBefore,
            @RunReservedInputTokensAfter, @RunReservedOutputTokensAfter, @RunReservedTotalTokensAfter,
            @FailureClass, @ErrorCode, @ApprovalEvidenceSha256, @ChangeTicketSha256, @ActorSha256,
            @ApprovalIssuedAt, @ApprovalExpiresAt, @Now
        );

        COMMIT TRANSACTION;
        SELECT CAST(1 AS bit) AS WasApplied, @RecoveryId AS RecoveryId, @Now AS AppliedAt;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO
COMMIT TRANSACTION;
GO

CREATE OR ALTER PROCEDURE agent.CreateAgentCommandApprovalRequest
    @ApprovalId uniqueidentifier,
    @JobId uniqueidentifier,
    @RunId uniqueidentifier,
    @RunAttemptId uniqueidentifier,
    @NodeExecutionId uniqueidentifier,
    @OperationId uniqueidentifier,
    @ProjectScopeSchemaVersion smallint,
    @ProjectScopeSha256 varchar(128),
    @LeaseOwner nvarchar(400),
    @FencingToken bigint,
    @ExpiresAt datetimeoffset(7),
    @RequestSchemaVersion smallint,
    @CommandFingerprintSchemaVersion smallint,
    @CommandFingerprintSha256 varchar(128),
    @WorkspaceFingerprintSchemaVersion smallint,
    @WorkspaceFingerprintSha256 varchar(128),
    @HardPolicySchemaVersion smallint,
    @HardPolicySha256 varchar(128),
    @AuthorizationPolicySchemaVersion smallint,
    @AuthorizationPolicySha256 varchar(128),
    @ExecutionEnvironmentSchemaVersion smallint,
    @ExecutionEnvironmentSha256 varchar(128),
    @TargetEnvironmentSchemaVersion smallint,
    @TargetEnvironmentSha256 varchar(128),
    @ToolArtifactSchemaVersion smallint,
    @ToolArtifactSha256 varchar(128),
    @OperationInputHash varchar(128),
    @RequestReasonCode nvarchar(256),
    @ActorSha256 varchar(128),
    @IdempotencyKeySha256 varchar(128),
    @TicketSha256 varchar(128) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
    IF @ApprovalId IS NULL OR @JobId IS NULL OR @RunId IS NULL OR @RunAttemptId IS NULL
       OR @NodeExecutionId IS NULL OR @OperationId IS NULL OR @LeaseOwner IS NULL
       OR DATALENGTH(@LeaseOwner) = 0 OR DATALENGTH(@LeaseOwner) > 400
       OR @FencingToken IS NULL OR @FencingToken <= 0
       OR @ExpiresAt IS NULL OR @ExpiresAt <= @Now
       OR @ProjectScopeSchemaVersion <> 1
       OR @RequestSchemaVersion <> 1
       OR @CommandFingerprintSchemaVersion IS NULL OR @CommandFingerprintSchemaVersion <= 0
       OR @WorkspaceFingerprintSchemaVersion IS NULL OR @WorkspaceFingerprintSchemaVersion <= 0
       OR @HardPolicySchemaVersion IS NULL OR @HardPolicySchemaVersion <= 0
       OR @AuthorizationPolicySchemaVersion IS NULL OR @AuthorizationPolicySchemaVersion <= 0
       OR @ExecutionEnvironmentSchemaVersion IS NULL OR @ExecutionEnvironmentSchemaVersion <= 0
       OR @TargetEnvironmentSchemaVersion IS NULL OR @TargetEnvironmentSchemaVersion <= 0
       OR @ToolArtifactSchemaVersion IS NULL OR @ToolArtifactSchemaVersion <= 0
        THROW 51200, 'Command approval request input or expiry is invalid.', 1;

    IF @RequestReasonCode IS NULL
       OR DATALENGTH(@RequestReasonCode) = 0
       OR DATALENGTH(@RequestReasonCode) > 256
       OR @RequestReasonCode COLLATE Latin1_General_100_BIN2 LIKE N'%[^-a-z0-9._:]%'
        THROW 51200, 'Command approval request reason code is not canonical.', 1;

    IF @ProjectScopeSha256 IS NULL
       OR DATALENGTH(@ProjectScopeSha256) <> 64
       OR @ProjectScopeSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @CommandFingerprintSha256 IS NULL
       OR DATALENGTH(@CommandFingerprintSha256) <> 64
       OR @CommandFingerprintSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @WorkspaceFingerprintSha256 IS NULL
       OR DATALENGTH(@WorkspaceFingerprintSha256) <> 64
       OR @WorkspaceFingerprintSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @HardPolicySha256 IS NULL
       OR DATALENGTH(@HardPolicySha256) <> 64
       OR @HardPolicySha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @AuthorizationPolicySha256 IS NULL
       OR DATALENGTH(@AuthorizationPolicySha256) <> 64
       OR @AuthorizationPolicySha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @ExecutionEnvironmentSha256 IS NULL
       OR DATALENGTH(@ExecutionEnvironmentSha256) <> 64
       OR @ExecutionEnvironmentSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @TargetEnvironmentSha256 IS NULL
       OR DATALENGTH(@TargetEnvironmentSha256) <> 64
       OR @TargetEnvironmentSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @ToolArtifactSha256 IS NULL
       OR DATALENGTH(@ToolArtifactSha256) <> 64
       OR @ToolArtifactSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @OperationInputHash IS NULL
       OR DATALENGTH(@OperationInputHash) <> 64
       OR @OperationInputHash COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @ActorSha256 IS NULL
       OR DATALENGTH(@ActorSha256) <> 64
       OR @ActorSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @IdempotencyKeySha256 IS NULL
       OR DATALENGTH(@IdempotencyKeySha256) <> 64
       OR @IdempotencyKeySha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR
       (
           @TicketSha256 IS NOT NULL AND
           (
               DATALENGTH(@TicketSha256) <> 64 OR
               @TicketSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
           )
       )
        THROW 51200, 'Command approval request digests must be exactly 64 lowercase hexadecimal characters.', 1;

    BEGIN TRY
        BEGIN TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
        SET @Now = SYSUTCDATETIME();

        /* Fixed lock order: Job -> RunAttempt -> Node -> Operation -> Request -> Event. */
        DECLARE @WorkerVersion nvarchar(64);

        SELECT @WorkerVersion = operation.WorkerVersion
        FROM agent.AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)
        INNER JOIN agent.AgentRunAttempts AS attempt WITH (UPDLOCK, HOLDLOCK)
            ON attempt.JobId = job.JobId
           AND attempt.RunAttemptId = @RunAttemptId
           AND attempt.RunId = @RunId
        INNER JOIN agent.AgentNodeExecutions AS node WITH (UPDLOCK, HOLDLOCK)
            ON node.RunAttemptId = attempt.RunAttemptId
           AND node.NodeExecutionId = @NodeExecutionId
        INNER JOIN agent.AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)
            ON operation.NodeExecutionId = node.NodeExecutionId
           AND operation.OperationId = @OperationId
        WHERE job.JobId = @JobId
          AND job.Status = 1
          AND job.CancellationRequested = 0
          AND job.LeaseOwner = @LeaseOwner
          AND job.FencingToken = @FencingToken
          AND job.LeaseExpiresAt > @Now
          AND attempt.Status = 0
          AND attempt.LeaseOwner = @LeaseOwner
          AND attempt.FencingToken = @FencingToken
          AND attempt.LeaseExpiresAt > @Now
          AND node.LastFencingToken = @FencingToken
          AND operation.Status = 0
          AND operation.DispatchCount = 0
          AND operation.LastLeaseOwner = @LeaseOwner
          AND operation.LastFencingToken = @FencingToken
          AND operation.ActionType COLLATE Latin1_General_100_BIN2 = N'process/command'
          AND operation.InputHash = @OperationInputHash
          AND operation.CommandEnvironmentSchemaVersion = @ExecutionEnvironmentSchemaVersion
          AND operation.CommandEnvironmentSha256 = @ExecutionEnvironmentSha256
          AND operation.CommandTargetEnvironmentSchemaVersion = @TargetEnvironmentSchemaVersion
          AND operation.CommandTargetEnvironmentSha256 = @TargetEnvironmentSha256
          AND operation.CommandToolArtifactSchemaVersion = @ToolArtifactSchemaVersion
          AND operation.CommandToolArtifactSha256 = @ToolArtifactSha256;

        IF @WorkerVersion IS NULL
            THROW 51201, 'Command approval request does not match a prepared operation under the active lease.', 1;

        IF @ExpiresAt <= @Now
            THROW 51200, 'Command approval request input or expiry is invalid.', 1;

        IF EXISTS
        (
            SELECT 1
            FROM agent.AgentCommandApprovalRequests WITH (UPDLOCK, HOLDLOCK)
            WHERE OperationId = @OperationId
        )
            THROW 51202, 'A command approval request already exists for this operation.', 1;

        IF EXISTS
        (
            SELECT 1
            FROM agent.AgentCommandApprovalRequests WITH (UPDLOCK, HOLDLOCK)
            WHERE ApprovalId = @ApprovalId
        )
            THROW 51203, 'The command approval identifier is already in use.', 1;

        INSERT agent.AgentCommandApprovalRequests
        (
            ApprovalId, JobId, RunId, RunAttemptId, OperationId, NodeExecutionId, Status,
            ProjectScopeSchemaVersion, ProjectScopeSha256,
            RequestSchemaVersion,
            CommandFingerprintSchemaVersion, CommandFingerprintSha256,
            WorkspaceFingerprintSchemaVersion, WorkspaceFingerprintSha256,
            HardPolicySchemaVersion, HardPolicySha256,
            AuthorizationPolicySchemaVersion, AuthorizationPolicySha256,
            ExecutionEnvironmentSchemaVersion, ExecutionEnvironmentSha256,
            TargetEnvironmentSchemaVersion, TargetEnvironmentSha256,
            ToolArtifactSchemaVersion, ToolArtifactSha256,
            OperationInputHash, RequestReasonCode, RequestedAt, ExpiresAt,
            DecisionAt, DecisionActor, DecisionReasonCode, DecisionTicketHash,
            DecisionIdempotencyKeyHash, DecisionAuthorizationSha256,
            ConsumedAt, ConsumedLeaseOwner,
            ConsumedFencingToken, ConsumedDispatchCount, UpdatedAt
        )
        VALUES
        (
            @ApprovalId, @JobId, @RunId, @RunAttemptId, @OperationId, @NodeExecutionId, 0,
            @ProjectScopeSchemaVersion, @ProjectScopeSha256,
            @RequestSchemaVersion,
            @CommandFingerprintSchemaVersion, @CommandFingerprintSha256,
            @WorkspaceFingerprintSchemaVersion, @WorkspaceFingerprintSha256,
            @HardPolicySchemaVersion, @HardPolicySha256,
            @AuthorizationPolicySchemaVersion, @AuthorizationPolicySha256,
            @ExecutionEnvironmentSchemaVersion, @ExecutionEnvironmentSha256,
            @TargetEnvironmentSchemaVersion, @TargetEnvironmentSha256,
            @ToolArtifactSchemaVersion, @ToolArtifactSha256,
            @OperationInputHash, @RequestReasonCode, @Now, @ExpiresAt,
            NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, @Now
        );

        IF @@ROWCOUNT <> 1
            THROW 51204, 'Command approval request creation did not affect exactly one row.', 1;

        DECLARE @NextApprovalSequence int;
        SELECT @NextApprovalSequence = ISNULL(MAX(ApprovalSequence), 0) + 1
        FROM agent.AgentCommandApprovalEvents WITH (UPDLOCK, HOLDLOCK)
        WHERE ApprovalId = @ApprovalId;

        IF @NextApprovalSequence <> 1
            THROW 51205, 'Command approval create event sequence is not exactly one.', 1;

        INSERT agent.AgentCommandApprovalEvents
        (
            ApprovalId, ApprovalSequence, JobId, RunId, RunAttemptId, NodeExecutionId, OperationId,
            EventType, FromStatus, ToStatus, ReasonCode, Actor,
            DecisionTicketHash, DecisionIdempotencyKeyHash,
            LeaseOwner, FencingToken, WorkerVersion, CreatedAt
        )
        VALUES
        (
            @ApprovalId, @NextApprovalSequence, @JobId, @RunId, @RunAttemptId, @NodeExecutionId, @OperationId,
            N'Created', NULL, 0, @RequestReasonCode, CONVERT(nvarchar(256), @ActorSha256),
            @TicketSha256, @IdempotencyKeySha256,
            @LeaseOwner, @FencingToken, @WorkerVersion, @Now
        );

        IF @@ROWCOUNT <> 1
            THROW 51205, 'Command approval request event was not appended exactly once.', 1;

        COMMIT TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

        SELECT
            ApprovalId, OperationId, Status, RequestedAt, ExpiresAt, UpdatedAt,
            CAST(0 AS bit) AS IdempotentReplay
        FROM agent.AgentCommandApprovalRequests
        WHERE ApprovalId = @ApprovalId;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
        THROW;
    END CATCH;
END;
GO

CREATE OR ALTER PROCEDURE agent.SuspendAgentJobForCommandApproval
    @ApprovalId uniqueidentifier,
    @JobId uniqueidentifier,
    @RunId uniqueidentifier,
    @RunAttemptId uniqueidentifier,
    @OperationId uniqueidentifier,
    @ProjectScopeSchemaVersion smallint,
    @ProjectScopeSha256 varchar(128),
    @LeaseOwner nvarchar(400),
    @FencingToken bigint,
    @Status tinyint,
    @Payload nvarchar(max),
    @CancellationRequested bit,
    @ApprovalDurationSeconds int,
    @RequestSchemaVersion smallint,
    @CommandFingerprintSchemaVersion smallint,
    @CommandFingerprintSha256 varchar(128),
    @WorkspaceFingerprintSchemaVersion smallint,
    @WorkspaceFingerprintSha256 varchar(128),
    @HardPolicySchemaVersion smallint,
    @HardPolicySha256 varchar(128),
    @AuthorizationPolicySchemaVersion smallint,
    @AuthorizationPolicySha256 varchar(128),
    @ExecutionEnvironmentSchemaVersion smallint,
    @ExecutionEnvironmentSha256 varchar(128),
    @TargetEnvironmentSchemaVersion smallint,
    @TargetEnvironmentSha256 varchar(128),
    @ToolArtifactSchemaVersion smallint,
    @ToolArtifactSha256 varchar(128),
    @OperationInputHash varchar(128),
    @RequestReasonCode nvarchar(256),
    @ActorSha256 varchar(128),
    @IdempotencyKeySha256 varchar(128),
    @TicketSha256 varchar(128) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @@TRANCOUNT = 0
        THROW 51260, 'Command approval suspension must participate in the caller job transaction.', 1;

    IF @ApprovalId IS NULL OR @JobId IS NULL OR @RunId IS NULL OR @RunAttemptId IS NULL
       OR @OperationId IS NULL OR @LeaseOwner IS NULL
       OR DATALENGTH(@LeaseOwner) = 0 OR DATALENGTH(@LeaseOwner) > 400
       OR @FencingToken IS NULL OR @FencingToken <= 0
       OR @ProjectScopeSchemaVersion <> 1
       OR @Status <> 2 OR @Payload IS NULL OR @CancellationRequested <> 0
       OR @ApprovalDurationSeconds IS NULL OR @ApprovalDurationSeconds < 1
       OR @ApprovalDurationSeconds > 604800
        THROW 51260, 'Command approval suspension input is invalid.', 1;

    IF @ProjectScopeSha256 IS NULL
       OR DATALENGTH(@ProjectScopeSha256) <> 64
       OR @ProjectScopeSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
        THROW 51260, 'Command approval suspension project scope is invalid.', 1;

    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
    DECLARE @NodeExecutionId uniqueidentifier;
    DECLARE @JobStatus tinyint;
    DECLARE @JobPayload nvarchar(max);
    DECLARE @JobCancellationRequested bit;
    DECLARE @JobLeaseOwner nvarchar(200);
    DECLARE @JobLeaseExpiresAt datetimeoffset(7);
    DECLARE @JobFencingToken bigint;
    DECLARE @JobUpdatedAt datetimeoffset(7);
    DECLARE @AttemptStatus tinyint;
    DECLARE @AttemptLeaseOwner nvarchar(200);
    DECLARE @AttemptLeaseExpiresAt datetimeoffset(7);
    DECLARE @AttemptFencingToken bigint;
    DECLARE @OperationLastLeaseOwner nvarchar(200);
    DECLARE @OperationLastFencingToken bigint;

    /* Fixed lock order: Job -> RunAttempt -> Node -> Operation -> Request -> ApprovalEvent. */
    SELECT
        @NodeExecutionId = node.NodeExecutionId,
        @JobStatus = job.Status,
        @JobPayload = job.Payload,
        @JobCancellationRequested = job.CancellationRequested,
        @JobLeaseOwner = job.LeaseOwner,
        @JobLeaseExpiresAt = job.LeaseExpiresAt,
        @JobFencingToken = job.FencingToken,
        @JobUpdatedAt = job.UpdatedAt,
        @AttemptStatus = attempt.Status,
        @AttemptLeaseOwner = attempt.LeaseOwner,
        @AttemptLeaseExpiresAt = attempt.LeaseExpiresAt,
        @AttemptFencingToken = attempt.FencingToken,
        @OperationLastLeaseOwner = operation.LastLeaseOwner,
        @OperationLastFencingToken = operation.LastFencingToken
    FROM agent.AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)
    INNER JOIN agent.AgentRunAttempts AS attempt WITH (UPDLOCK, HOLDLOCK)
        ON attempt.JobId = job.JobId
       AND attempt.RunAttemptId = @RunAttemptId
       AND attempt.RunId = @RunId
    INNER JOIN agent.AgentNodeExecutions AS node WITH (UPDLOCK, HOLDLOCK)
        ON node.RunAttemptId = attempt.RunAttemptId
    INNER JOIN agent.AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)
        ON operation.NodeExecutionId = node.NodeExecutionId
       AND operation.OperationId = @OperationId
    WHERE job.JobId = @JobId
      AND attempt.Status = 0
      AND operation.Status = 0
      AND operation.DispatchCount = 0
      AND operation.ActionType COLLATE Latin1_General_100_BIN2 = N'process/command'
      AND operation.InputHash = @OperationInputHash
      AND operation.CommandEnvironmentSchemaVersion = @ExecutionEnvironmentSchemaVersion
      AND operation.CommandEnvironmentSha256 = @ExecutionEnvironmentSha256
      AND operation.CommandTargetEnvironmentSchemaVersion = @TargetEnvironmentSchemaVersion
      AND operation.CommandTargetEnvironmentSha256 = @TargetEnvironmentSha256
      AND operation.CommandToolArtifactSchemaVersion = @ToolArtifactSchemaVersion
      AND operation.CommandToolArtifactSha256 = @ToolArtifactSha256;

    IF @NodeExecutionId IS NULL
        THROW 51261, 'Command approval suspension does not match one prepared execution chain.', 1;

    DECLARE @IsActiveLease bit = CASE WHEN
        @JobStatus = 1 AND @JobCancellationRequested = 0
        AND @JobLeaseOwner = @LeaseOwner
        AND @JobFencingToken = @FencingToken
        AND @JobLeaseExpiresAt > @Now
        AND @AttemptStatus = 0
        AND @AttemptLeaseOwner = @LeaseOwner
        AND @AttemptFencingToken = @FencingToken
        AND @AttemptLeaseExpiresAt > @Now
        AND @OperationLastLeaseOwner = @LeaseOwner
        AND @OperationLastFencingToken = @FencingToken
        THEN 1 ELSE 0 END;

    DECLARE @ExistingApprovalId uniqueidentifier;
    DECLARE @ExistingStatus tinyint;
    DECLARE @RequestedAt datetimeoffset(7);
    DECLARE @ExpiresAt datetimeoffset(7);

    SELECT
        @ExistingApprovalId = approval.ApprovalId,
        @ExistingStatus = approval.Status,
        @RequestedAt = approval.RequestedAt,
        @ExpiresAt = approval.ExpiresAt
    FROM agent.AgentCommandApprovalRequests AS approval WITH (UPDLOCK, HOLDLOCK)
    WHERE approval.OperationId = @OperationId;

    DECLARE @IdempotentReplay bit;
    IF @ExistingApprovalId IS NULL
    BEGIN
        IF @IsActiveLease = 0
            THROW 51261, 'Command approval suspension lease is stale.', 1;

        SET @ExpiresAt = DATEADD(SECOND, @ApprovalDurationSeconds, @Now);
        DECLARE @Created TABLE
        (
            ApprovalId uniqueidentifier NOT NULL,
            OperationId uniqueidentifier NOT NULL,
            Status tinyint NOT NULL,
            RequestedAt datetimeoffset(7) NOT NULL,
            ExpiresAt datetimeoffset(7) NOT NULL,
            UpdatedAt datetimeoffset(7) NOT NULL,
            IdempotentReplay bit NOT NULL
        );

        INSERT @Created
        EXEC agent.CreateAgentCommandApprovalRequest
            @ApprovalId = @ApprovalId,
            @JobId = @JobId,
            @RunId = @RunId,
            @RunAttemptId = @RunAttemptId,
            @NodeExecutionId = @NodeExecutionId,
            @OperationId = @OperationId,
            @ProjectScopeSchemaVersion = @ProjectScopeSchemaVersion,
            @ProjectScopeSha256 = @ProjectScopeSha256,
            @LeaseOwner = @LeaseOwner,
            @FencingToken = @FencingToken,
            @ExpiresAt = @ExpiresAt,
            @RequestSchemaVersion = @RequestSchemaVersion,
            @CommandFingerprintSchemaVersion = @CommandFingerprintSchemaVersion,
            @CommandFingerprintSha256 = @CommandFingerprintSha256,
            @WorkspaceFingerprintSchemaVersion = @WorkspaceFingerprintSchemaVersion,
            @WorkspaceFingerprintSha256 = @WorkspaceFingerprintSha256,
            @HardPolicySchemaVersion = @HardPolicySchemaVersion,
            @HardPolicySha256 = @HardPolicySha256,
            @AuthorizationPolicySchemaVersion = @AuthorizationPolicySchemaVersion,
            @AuthorizationPolicySha256 = @AuthorizationPolicySha256,
            @ExecutionEnvironmentSchemaVersion = @ExecutionEnvironmentSchemaVersion,
            @ExecutionEnvironmentSha256 = @ExecutionEnvironmentSha256,
            @TargetEnvironmentSchemaVersion = @TargetEnvironmentSchemaVersion,
            @TargetEnvironmentSha256 = @TargetEnvironmentSha256,
            @ToolArtifactSchemaVersion = @ToolArtifactSchemaVersion,
            @ToolArtifactSha256 = @ToolArtifactSha256,
            @OperationInputHash = @OperationInputHash,
            @RequestReasonCode = @RequestReasonCode,
            @ActorSha256 = @ActorSha256,
            @IdempotencyKeySha256 = @IdempotencyKeySha256,
            @TicketSha256 = @TicketSha256;

        SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
        SELECT
            @RequestedAt = RequestedAt,
            @ExpiresAt = ExpiresAt
        FROM @Created;
        SET @IdempotentReplay = 0;
    END
    ELSE
    BEGIN
        IF @ExistingApprovalId <> @ApprovalId OR @ExistingStatus <> 0
           OR NOT EXISTS
           (
               SELECT 1
               FROM agent.AgentCommandApprovalRequests AS approval WITH (UPDLOCK, HOLDLOCK)
               INNER JOIN agent.AgentCommandApprovalEvents AS event WITH (UPDLOCK, HOLDLOCK)
                   ON event.ApprovalId = approval.ApprovalId
                  AND event.ApprovalSequence = 1
               WHERE approval.ApprovalId = @ApprovalId
                 AND approval.JobId = @JobId
                 AND approval.RunId = @RunId
                 AND approval.RunAttemptId = @RunAttemptId
                 AND approval.NodeExecutionId = @NodeExecutionId
                 AND approval.OperationId = @OperationId
                 AND approval.Status = 0
                 AND approval.ProjectScopeSchemaVersion = @ProjectScopeSchemaVersion
                 AND approval.ProjectScopeSha256 = @ProjectScopeSha256
                 AND approval.RequestSchemaVersion = @RequestSchemaVersion
                 AND approval.CommandFingerprintSchemaVersion = @CommandFingerprintSchemaVersion
                 AND approval.CommandFingerprintSha256 = @CommandFingerprintSha256
                 AND approval.WorkspaceFingerprintSchemaVersion = @WorkspaceFingerprintSchemaVersion
                 AND approval.WorkspaceFingerprintSha256 = @WorkspaceFingerprintSha256
                 AND approval.HardPolicySchemaVersion = @HardPolicySchemaVersion
                 AND approval.HardPolicySha256 = @HardPolicySha256
                 AND approval.AuthorizationPolicySchemaVersion = @AuthorizationPolicySchemaVersion
                 AND approval.AuthorizationPolicySha256 = @AuthorizationPolicySha256
                 AND approval.ExecutionEnvironmentSchemaVersion = @ExecutionEnvironmentSchemaVersion
                 AND approval.ExecutionEnvironmentSha256 = @ExecutionEnvironmentSha256
                 AND approval.TargetEnvironmentSchemaVersion = @TargetEnvironmentSchemaVersion
                 AND approval.TargetEnvironmentSha256 = @TargetEnvironmentSha256
                 AND approval.ToolArtifactSchemaVersion = @ToolArtifactSchemaVersion
                 AND approval.ToolArtifactSha256 = @ToolArtifactSha256
                 AND approval.OperationInputHash = @OperationInputHash
                 AND approval.RequestReasonCode = @RequestReasonCode
                 AND event.EventType = N'Created'
                 AND event.FromStatus IS NULL
                 AND event.ToStatus = 0
                 AND event.ReasonCode = @RequestReasonCode
                 AND event.Actor = CONVERT(nvarchar(256), @ActorSha256)
                 AND event.DecisionIdempotencyKeyHash = @IdempotencyKeySha256
                 AND ((event.DecisionTicketHash IS NULL AND @TicketSha256 IS NULL)
                      OR event.DecisionTicketHash = @TicketSha256)
                 AND event.LeaseOwner = @LeaseOwner
                 AND event.FencingToken = @FencingToken
           )
            THROW 51262, 'Existing command approval request does not match the exact suspension replay.', 1;

        DECLARE @IsSuspendedReplay bit = CASE WHEN
            @JobStatus = 2 AND @JobCancellationRequested = 0
            AND @JobLeaseOwner IS NULL AND @JobLeaseExpiresAt IS NULL
            AND @JobFencingToken = @FencingToken
            AND @JobPayload = @Payload
            THEN 1 ELSE 0 END;

        IF @IsActiveLease = 0 AND @IsSuspendedReplay = 0
            THROW 51261, 'Command approval suspension replay is stale.', 1;

        SET @IdempotentReplay = 1;
    END;

    IF @IsActiveLease = 1
    BEGIN
        DECLARE @TransitionAt datetimeoffset(7) = SYSUTCDATETIME();
        IF @TransitionAt <= @JobUpdatedAt
            SET @TransitionAt = DATEADD(NANOSECOND, 100, @JobUpdatedAt);

        UPDATE agent.AgentJobs
        SET Status = 2,
            Payload = @Payload,
            UpdatedAt = @TransitionAt,
            CancellationRequested = 0,
            LeaseOwner = NULL,
            LeaseExpiresAt = NULL
        WHERE JobId = @JobId
          AND Status = 1
          AND CancellationRequested = 0
          AND LeaseOwner = @LeaseOwner
          AND FencingToken = @FencingToken
          AND LeaseExpiresAt > @Now;

        IF @@ROWCOUNT <> 1
            THROW 51261, 'Command approval suspension lost the active job lease.', 1;
    END;

    SELECT
        @ApprovalId AS ApprovalId,
        @OperationId AS OperationId,
        @RequestedAt AS RequestedAt,
        @ExpiresAt AS ExpiresAt,
        @IdempotentReplay AS IdempotentReplay;
END;
GO

CREATE OR ALTER PROCEDURE agent.DecideAgentCommandApprovalRequest
    @ApprovalId uniqueidentifier,
    @JobId uniqueidentifier,
    @RunId uniqueidentifier,
    @RunAttemptId uniqueidentifier,
    @NodeExecutionId uniqueidentifier,
    @OperationId uniqueidentifier,
    @ProjectScopeSchemaVersion smallint,
    @ProjectScopeSha256 varchar(128),
    @ExpectedStatus tinyint,
    @ExpectedUpdatedAt datetimeoffset(7),
    @DecisionStatus tinyint,
    @DecisionReasonCode nvarchar(256),
    @ActorSha256 varchar(128),
    @DecisionAuthorizationSha256 varchar(128),
    @IdempotencyKeySha256 varchar(128),
    @TicketSha256 varchar(128) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @ApprovalId IS NULL OR @JobId IS NULL OR @RunId IS NULL OR @RunAttemptId IS NULL
       OR @NodeExecutionId IS NULL OR @OperationId IS NULL OR @ExpectedUpdatedAt IS NULL
       OR @ProjectScopeSchemaVersion <> 1
       OR @ExpectedStatus <> 0 OR @DecisionStatus NOT IN (1, 2)
        THROW 51210, 'Command approval decision transition is invalid.', 1;

    IF @DecisionReasonCode IS NULL
       OR DATALENGTH(@DecisionReasonCode) = 0
       OR DATALENGTH(@DecisionReasonCode) > 256
       OR @DecisionReasonCode COLLATE Latin1_General_100_BIN2 LIKE N'%[^-a-z0-9._:]%'
        THROW 51210, 'Command approval decision reason code is not canonical.', 1;

    IF @ProjectScopeSha256 IS NULL
       OR DATALENGTH(@ProjectScopeSha256) <> 64
       OR @ProjectScopeSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @ActorSha256 IS NULL
       OR DATALENGTH(@ActorSha256) <> 64
       OR @ActorSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @DecisionAuthorizationSha256 IS NULL
       OR DATALENGTH(@DecisionAuthorizationSha256) <> 64
       OR @DecisionAuthorizationSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @IdempotencyKeySha256 IS NULL
       OR DATALENGTH(@IdempotencyKeySha256) <> 64
       OR @IdempotencyKeySha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR
       (
           @TicketSha256 IS NOT NULL AND
           (
               DATALENGTH(@TicketSha256) <> 64 OR
               @TicketSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
           )
       )
        THROW 51210, 'Command approval decision digests must be exactly 64 lowercase hexadecimal characters.', 1;

    BEGIN TRY
        BEGIN TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;

        DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();

        /* Fixed lock order: Job -> RunAttempt -> Node -> Operation -> Request -> Event. */
        IF NOT EXISTS
        (
            SELECT 1
            FROM agent.AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)
            INNER JOIN agent.AgentRunAttempts AS attempt WITH (UPDLOCK, HOLDLOCK)
                ON attempt.JobId = job.JobId
               AND attempt.RunAttemptId = @RunAttemptId
               AND attempt.RunId = @RunId
            INNER JOIN agent.AgentNodeExecutions AS node WITH (UPDLOCK, HOLDLOCK)
                ON node.RunAttemptId = attempt.RunAttemptId
               AND node.NodeExecutionId = @NodeExecutionId
            INNER JOIN agent.AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)
                ON operation.NodeExecutionId = node.NodeExecutionId
               AND operation.OperationId = @OperationId
            WHERE job.JobId = @JobId
              AND operation.Status = 0
              AND operation.DispatchCount = 0
        )
            THROW 51211, 'Command approval decision does not match one prepared execution chain.', 1;

        DECLARE @CurrentStatus tinyint;
        DECLARE @CurrentUpdatedAt datetimeoffset(7);
        DECLARE @CurrentExpiresAt datetimeoffset(7);
        DECLARE @CurrentActor nvarchar(256);
        DECLARE @CurrentReason nvarchar(128);
        DECLARE @CurrentTicketHash char(64);
        DECLARE @CurrentIdempotencyHash char(64);
        DECLARE @CurrentAuthorizationSha256 char(64);

        SELECT
            @CurrentStatus = Status,
            @CurrentUpdatedAt = UpdatedAt,
            @CurrentExpiresAt = ExpiresAt,
            @CurrentActor = DecisionActor,
            @CurrentReason = DecisionReasonCode,
            @CurrentTicketHash = DecisionTicketHash,
            @CurrentIdempotencyHash = DecisionIdempotencyKeyHash,
            @CurrentAuthorizationSha256 = DecisionAuthorizationSha256
        FROM agent.AgentCommandApprovalRequests WITH (UPDLOCK, HOLDLOCK)
        WHERE ApprovalId = @ApprovalId
          AND JobId = @JobId
          AND RunId = @RunId
          AND RunAttemptId = @RunAttemptId
          AND NodeExecutionId = @NodeExecutionId
          AND OperationId = @OperationId
          AND ProjectScopeSchemaVersion = @ProjectScopeSchemaVersion
          AND ProjectScopeSha256 = @ProjectScopeSha256;

        IF @CurrentStatus IS NULL
            THROW 51211, 'Command approval decision does not match one prepared execution chain.', 1;

        IF @CurrentStatus = @DecisionStatus
           AND @CurrentActor = CONVERT(nvarchar(256), @ActorSha256)
           AND @CurrentReason = @DecisionReasonCode
           AND @CurrentIdempotencyHash = @IdempotencyKeySha256
           AND @CurrentAuthorizationSha256 = @DecisionAuthorizationSha256
           AND ((@CurrentTicketHash IS NULL AND @TicketSha256 IS NULL) OR @CurrentTicketHash = @TicketSha256)
        BEGIN
            COMMIT TRANSACTION;
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
            SELECT
                ApprovalId, OperationId, Status, DecisionAt, UpdatedAt,
                CAST(1 AS bit) AS IdempotentReplay
            FROM agent.AgentCommandApprovalRequests
            WHERE ApprovalId = @ApprovalId
              AND ProjectScopeSha256 = @ProjectScopeSha256;
            RETURN;
        END;

        IF @CurrentStatus <> @ExpectedStatus
            THROW 51212, 'Command approval request has a conflicting terminal decision.', 1;

        IF @CurrentUpdatedAt <> @ExpectedUpdatedAt
            THROW 51213, 'Command approval request state token is stale.', 1;

        IF @Now >= @CurrentExpiresAt
            THROW 51214, 'Command approval request has expired and cannot be decided.', 1;

        UPDATE agent.AgentCommandApprovalRequests
        SET Status = @DecisionStatus,
            DecisionAt = @Now,
            DecisionActor = @ActorSha256,
            DecisionReasonCode = @DecisionReasonCode,
            DecisionTicketHash = @TicketSha256,
            DecisionIdempotencyKeyHash = @IdempotencyKeySha256,
            DecisionAuthorizationSha256 = @DecisionAuthorizationSha256,
            UpdatedAt = @Now
        WHERE ApprovalId = @ApprovalId
          AND JobId = @JobId
          AND RunId = @RunId
          AND RunAttemptId = @RunAttemptId
          AND NodeExecutionId = @NodeExecutionId
          AND OperationId = @OperationId
          AND ProjectScopeSchemaVersion = @ProjectScopeSchemaVersion
          AND ProjectScopeSha256 = @ProjectScopeSha256
          AND Status = @ExpectedStatus
          AND UpdatedAt = @ExpectedUpdatedAt;

        IF @@ROWCOUNT <> 1
            THROW 51213, 'Command approval request state token is stale.', 1;

        DECLARE @NextApprovalSequence int;
        SELECT @NextApprovalSequence = ISNULL(MAX(ApprovalSequence), 0) + 1
        FROM agent.AgentCommandApprovalEvents WITH (UPDLOCK, HOLDLOCK)
        WHERE ApprovalId = @ApprovalId;

        IF @NextApprovalSequence <> 2
            THROW 51215, 'Command approval decision event sequence is not exactly two.', 1;

        INSERT agent.AgentCommandApprovalEvents
        (
            ApprovalId, ApprovalSequence, JobId, RunId, RunAttemptId, NodeExecutionId, OperationId,
            EventType, FromStatus, ToStatus, ReasonCode, Actor,
            DecisionTicketHash, DecisionIdempotencyKeyHash,
            LeaseOwner, FencingToken, WorkerVersion, CreatedAt
        )
        VALUES
        (
            @ApprovalId, @NextApprovalSequence, @JobId, @RunId, @RunAttemptId, @NodeExecutionId, @OperationId,
            CASE @DecisionStatus WHEN 1 THEN N'Granted' ELSE N'Denied' END,
            @ExpectedStatus, @DecisionStatus, @DecisionReasonCode, CONVERT(nvarchar(256), @ActorSha256),
            @TicketSha256, @IdempotencyKeySha256,
            NULL, NULL, NULL, @Now
        );

        IF @@ROWCOUNT <> 1
            THROW 51215, 'Command approval decision event was not appended exactly once.', 1;

        COMMIT TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

        SELECT
            ApprovalId, OperationId, Status, DecisionAt, UpdatedAt,
            CAST(0 AS bit) AS IdempotentReplay
        FROM agent.AgentCommandApprovalRequests
        WHERE ApprovalId = @ApprovalId
          AND ProjectScopeSha256 = @ProjectScopeSha256;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
        THROW;
    END CATCH;
END;
GO

CREATE OR ALTER PROCEDURE agent.DecideAgentCommandApprovalAndRequeueJob
    @ApprovalId uniqueidentifier,
    @JobId uniqueidentifier,
    @RunId uniqueidentifier,
    @RunAttemptId uniqueidentifier,
    @NodeExecutionId uniqueidentifier,
    @OperationId uniqueidentifier,
    @ProjectScopeSchemaVersion smallint,
    @ProjectScopeSha256 varchar(128),
    @AuthorizationContractVersion smallint,
    @AuthorizationRole tinyint,
    @ExpectedStatus tinyint,
    @ExpectedUpdatedAt datetimeoffset(7),
    @DecisionStatus tinyint,
    @DecisionReasonCode nvarchar(256),
    @ActorSha256 varchar(128),
    @DecisionAuthorizationSha256 varchar(128),
    @IdempotencyKeySha256 varchar(128),
    @TicketSha256 varchar(128) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @ApprovalId IS NULL OR @JobId IS NULL OR @RunId IS NULL OR @RunAttemptId IS NULL
       OR @NodeExecutionId IS NULL OR @OperationId IS NULL OR @ExpectedUpdatedAt IS NULL
       OR @ProjectScopeSchemaVersion <> 1
       OR @AuthorizationContractVersion <> 1
       OR @AuthorizationRole NOT IN (1, 2, 3)
       OR @ExpectedStatus <> 0 OR @DecisionStatus NOT IN (1, 2)
        THROW 51210, 'Command approval decision transition is invalid.', 1;

    IF (@DecisionStatus = 1 AND @AuthorizationRole <> 3)
       OR (@DecisionStatus = 2 AND @AuthorizationRole NOT IN (2, 3))
        THROW 51210, 'Command approval operator role does not authorize this decision.', 1;

    IF @DecisionReasonCode IS NULL
       OR DATALENGTH(@DecisionReasonCode) = 0
       OR DATALENGTH(@DecisionReasonCode) > 256
       OR @DecisionReasonCode COLLATE Latin1_General_100_BIN2 LIKE N'%[^-a-z0-9._:]%'
        THROW 51210, 'Command approval decision reason code is not canonical.', 1;

    IF @ProjectScopeSha256 IS NULL
       OR DATALENGTH(@ProjectScopeSha256) <> 64
       OR @ProjectScopeSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @ActorSha256 IS NULL
       OR DATALENGTH(@ActorSha256) <> 64
       OR @ActorSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @DecisionAuthorizationSha256 IS NULL
       OR DATALENGTH(@DecisionAuthorizationSha256) <> 64
       OR @DecisionAuthorizationSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @IdempotencyKeySha256 IS NULL
       OR DATALENGTH(@IdempotencyKeySha256) <> 64
       OR @IdempotencyKeySha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR
       (
           @TicketSha256 IS NOT NULL AND
           (
               DATALENGTH(@TicketSha256) <> 64 OR
               @TicketSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
           )
       )
        THROW 51210, 'Command approval decision digests must be exactly 64 lowercase hexadecimal characters.', 1;

    DECLARE @ExpectedAuthorizationSha256 char(64) =
        LOWER(CONVERT(char(64), HASHBYTES
        (
            'SHA2_256',
            CONVERT
            (
                varchar(256),
                'command-approval-operator-authorization/v1'
                    + CHAR(0) + @ActorSha256
                    + CHAR(0) + CONVERT(varchar(3), @AuthorizationRole)
                    + CHAR(0) + @ProjectScopeSha256
            )
        ), 2));

    IF @DecisionAuthorizationSha256 <> @ExpectedAuthorizationSha256
        THROW 51210, 'Command approval operator authorization binding is invalid.', 1;

    BEGIN TRY
        SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
        BEGIN TRANSACTION;

        DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
        DECLARE @ChainFound bit = 0;
        DECLARE @JobStatus tinyint;
        DECLARE @JobPayload nvarchar(max);
        DECLARE @JobUpdatedAt datetimeoffset(7);
        DECLARE @JobCancellationRequested bit;
        DECLARE @JobLeaseOwner nvarchar(200);
        DECLARE @JobLeaseExpiresAt datetimeoffset(7);
        DECLARE @JobFencingToken bigint;
        DECLARE @AttemptNo int;
        DECLARE @OperationStatus tinyint;
        DECLARE @OperationDispatchCount int;
        DECLARE @OperationActionType nvarchar(128);

        /* Fixed lock order: Job -> RunAttempt -> Node -> Operation -> Request -> ApprovalEvent -> JobEvent. */
        SELECT
            @ChainFound = 1,
            @JobStatus = job.Status,
            @JobPayload = job.Payload,
            @JobUpdatedAt = job.UpdatedAt,
            @JobCancellationRequested = job.CancellationRequested,
            @JobLeaseOwner = job.LeaseOwner,
            @JobLeaseExpiresAt = job.LeaseExpiresAt,
            @AttemptNo = attempt.AttemptNo,
            @OperationStatus = operation.Status,
            @OperationDispatchCount = operation.DispatchCount,
            @OperationActionType = operation.ActionType
        FROM agent.AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)
        INNER JOIN agent.AgentRunAttempts AS attempt WITH (UPDLOCK, HOLDLOCK)
            ON attempt.JobId = job.JobId
           AND attempt.RunAttemptId = @RunAttemptId
           AND attempt.RunId = @RunId
        INNER JOIN agent.AgentNodeExecutions AS node WITH (UPDLOCK, HOLDLOCK)
            ON node.RunAttemptId = attempt.RunAttemptId
           AND node.NodeExecutionId = @NodeExecutionId
        INNER JOIN agent.AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)
            ON operation.NodeExecutionId = node.NodeExecutionId
           AND operation.OperationId = @OperationId
        WHERE job.JobId = @JobId;

        IF @ChainFound = 0
            THROW 51211, 'Command approval decision does not match one execution chain.', 1;

        DECLARE @CurrentStatus tinyint;
        DECLARE @CurrentUpdatedAt datetimeoffset(7);
        DECLARE @CurrentExpiresAt datetimeoffset(7);
        DECLARE @CurrentDecisionAt datetimeoffset(7);
        DECLARE @CurrentActor nvarchar(256);
        DECLARE @CurrentReason nvarchar(128);
        DECLARE @CurrentTicketHash char(64);
        DECLARE @CurrentIdempotencyHash char(64);
        DECLARE @CurrentAuthorizationSha256 char(64);

        SELECT
            @CurrentStatus = Status,
            @CurrentUpdatedAt = UpdatedAt,
            @CurrentExpiresAt = ExpiresAt,
            @CurrentDecisionAt = DecisionAt,
            @CurrentActor = DecisionActor,
            @CurrentReason = DecisionReasonCode,
            @CurrentTicketHash = DecisionTicketHash,
            @CurrentIdempotencyHash = DecisionIdempotencyKeyHash,
            @CurrentAuthorizationSha256 = DecisionAuthorizationSha256
        FROM agent.AgentCommandApprovalRequests WITH (UPDLOCK, HOLDLOCK)
        WHERE ApprovalId = @ApprovalId
          AND JobId = @JobId
          AND RunId = @RunId
          AND RunAttemptId = @RunAttemptId
          AND NodeExecutionId = @NodeExecutionId
          AND OperationId = @OperationId
          AND ProjectScopeSchemaVersion = @ProjectScopeSchemaVersion
          AND ProjectScopeSha256 = @ProjectScopeSha256;

        IF @CurrentStatus IS NULL
            THROW 51211, 'Command approval decision does not match one execution chain.', 1;

        DECLARE @IsIdempotentDecisionReplay bit = CASE WHEN
            (@CurrentStatus = @DecisionStatus OR (@DecisionStatus = 1 AND @CurrentStatus = 4))
            AND @CurrentDecisionAt IS NOT NULL
            AND @CurrentActor = CONVERT(nvarchar(256), @ActorSha256)
            AND @CurrentReason = @DecisionReasonCode
            AND @CurrentIdempotencyHash = @IdempotencyKeySha256
            AND @CurrentAuthorizationSha256 = @DecisionAuthorizationSha256
            AND ((@CurrentTicketHash IS NULL AND @TicketSha256 IS NULL) OR @CurrentTicketHash = @TicketSha256)
            THEN 1 ELSE 0 END;

        IF @CurrentStatus <> 0 AND @IsIdempotentDecisionReplay = 0
            THROW 51212, 'Command approval request has a conflicting terminal decision.', 1;

        IF @IsIdempotentDecisionReplay = 1
        BEGIN
            DECLARE @ReplayApprovalEventCount int;
            DECLARE @ReplayDecisionEventCount int;
            DECLARE @ReplayConsumedEventCount int;

            SELECT
                @ReplayApprovalEventCount = COUNT(*),
                @ReplayDecisionEventCount = COALESCE(SUM(CASE WHEN
                    ApprovalSequence = 2
                    AND EventType = CASE @DecisionStatus WHEN 1 THEN N'Granted' ELSE N'Denied' END
                    AND FromStatus = 0
                    AND ToStatus = @DecisionStatus
                    AND ReasonCode = @DecisionReasonCode
                    AND Actor = CONVERT(nvarchar(256), @ActorSha256)
                    AND DecisionIdempotencyKeyHash = @IdempotencyKeySha256
                    AND ((DecisionTicketHash IS NULL AND @TicketSha256 IS NULL) OR DecisionTicketHash = @TicketSha256)
                    AND LeaseOwner IS NULL
                    AND FencingToken IS NULL
                    AND WorkerVersion IS NULL
                    THEN 1 ELSE 0 END), 0),
                @ReplayConsumedEventCount = COALESCE(SUM(CASE WHEN
                    ApprovalSequence = 3
                    AND EventType = N'Consumed'
                    AND FromStatus = 1
                    AND ToStatus = 4
                    AND ReasonCode = N'approval.consumed'
                    AND LeaseOwner IS NOT NULL
                    AND FencingToken IS NOT NULL
                    AND FencingToken > 0
                    AND WorkerVersion IS NOT NULL
                    THEN 1 ELSE 0 END), 0)
            FROM agent.AgentCommandApprovalEvents WITH (UPDLOCK, HOLDLOCK)
            WHERE ApprovalId = @ApprovalId;

            IF @ReplayDecisionEventCount <> 1
               OR (@CurrentStatus = 4 AND (@ReplayApprovalEventCount <> 3 OR @ReplayConsumedEventCount <> 1))
               OR (@CurrentStatus <> 4 AND (@ReplayApprovalEventCount <> 2 OR @ReplayConsumedEventCount <> 0))
                THROW 51218, 'Command approval replay is missing an exact immutable approval receipt.', 1;

            DECLARE @ReplayJobEventSequence bigint;
            DECLARE @ReplayScopedReceiptCount int;
            DECLARE @ReplayExactReceiptCount int;

            SELECT
                @ReplayJobEventSequence = ISNULL(MAX(Sequence), 0),
                @ReplayScopedReceiptCount = COALESCE(SUM(CASE WHEN
                    TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N'$.progress.workItemId')) = @ApprovalId
                    AND JSON_VALUE(Payload, N'$.progress.eventType') IN
                        (N'job.command-approval-granted', N'job.command-approval-denied')
                    THEN 1 ELSE 0 END), 0),
                @ReplayExactReceiptCount = COALESCE(SUM(CASE WHEN
                    ISJSON(Payload) = 1
                    AND TRY_CONVERT(bigint, JSON_VALUE(Payload, N'$.sequence')) = Sequence
                    AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N'$.jobId')) = @JobId
                    AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N'$.progress.runId')) = @RunId
                    AND JSON_VALUE(Payload, N'$.progress.status') = N'Pending'
                    AND JSON_VALUE(Payload, N'$.progress.eventType') =
                        CASE @DecisionStatus
                            WHEN 1 THEN N'job.command-approval-granted'
                            ELSE N'job.command-approval-denied'
                        END
                    AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N'$.progress.workItemId')) = @ApprovalId
                    AND TRY_CONVERT(int, JSON_VALUE(Payload, N'$.progress.attempt')) = @AttemptNo
                    AND LOWER(JSON_VALUE(Payload, N'$.progress.approved')) =
                        CASE @DecisionStatus WHEN 1 THEN N'true' ELSE N'false' END
                    AND TRY_CONVERT(datetimeoffset(7), JSON_VALUE(Payload, N'$.progress.timestamp')) = CreatedAt
                    THEN 1 ELSE 0 END), 0)
            FROM agent.AgentJobEvents WITH (UPDLOCK, HOLDLOCK)
            WHERE JobId = @JobId;

            IF @ReplayScopedReceiptCount <> 1 OR @ReplayExactReceiptCount <> 1
               OR ISJSON(@JobPayload) <> 1
               OR TRY_CONVERT(bigint, JSON_VALUE(@JobPayload, N'$.lastEventSequence')) <> @ReplayJobEventSequence
                THROW 51218, 'Command approval replay is missing or conflicts with the exact job-resume receipt.', 1;

            COMMIT TRANSACTION;
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

            SELECT
                @ApprovalId AS ApprovalId,
                @OperationId AS OperationId,
                @CurrentStatus AS Status,
                @CurrentDecisionAt AS DecisionAt,
                @CurrentUpdatedAt AS UpdatedAt,
                CAST(1 AS bit) AS IdempotentReplay,
                @JobStatus AS JobStatus,
                @JobUpdatedAt AS JobUpdatedAt,
                CAST(0 AS bit) AS Requeued;
            RETURN;
        END;

        IF @CurrentUpdatedAt <> @ExpectedUpdatedAt
            THROW 51213, 'Command approval request state token is stale.', 1;

        IF @Now >= @CurrentExpiresAt
            THROW 51214, 'Command approval request has expired and cannot be decided.', 1;

        IF @JobStatus <> 2
           OR @JobCancellationRequested <> 0
           OR @JobLeaseOwner IS NOT NULL
           OR @JobLeaseExpiresAt IS NOT NULL
           OR @OperationStatus <> 0
           OR @OperationDispatchCount <> 0
           OR @OperationActionType COLLATE Latin1_General_100_BIN2 <> N'process/command'
           OR ISJSON(@JobPayload) <> 1
           OR TRY_CONVERT(uniqueidentifier, JSON_VALUE(@JobPayload, N'$.jobId')) <> @JobId
           OR JSON_VALUE(@JobPayload, N'$.status') COLLATE Latin1_General_100_BIN2 <> N'AwaitingApproval'
           OR JSON_VALUE(@JobPayload, N'$.runStatus') COLLATE Latin1_General_100_BIN2 <> N'AwaitingApproval'
           OR JSON_VALUE(@JobPayload, N'$.waitState.kind') COLLATE Latin1_General_100_BIN2 <> N'CommandExecution'
           OR LOWER(COALESCE(JSON_VALUE(@JobPayload, N'$.cancellationRequested'), N'')) <> N'false'
           OR JSON_QUERY(@JobPayload, N'$.result') IS NOT NULL
           OR JSON_VALUE(@JobPayload, N'$.failureReason') IS NOT NULL
           OR JSON_VALUE(@JobPayload, N'$.completedAt') IS NOT NULL
            THROW 51216, 'Command approval job wait snapshot is invalid.', 1;

        DECLARE @CreatedApprovalEventCount int;
        SELECT @CreatedApprovalEventCount = COUNT(*)
        FROM agent.AgentCommandApprovalEvents WITH (UPDLOCK, HOLDLOCK)
        WHERE ApprovalId = @ApprovalId
          AND ApprovalSequence = 1
          AND EventType = N'Created'
          AND FromStatus IS NULL
          AND ToStatus = 0;

        IF @CreatedApprovalEventCount <> 1
           OR (SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WITH (UPDLOCK, HOLDLOCK)
               WHERE ApprovalId = @ApprovalId) <> 1
            THROW 51218, 'Command approval request is missing its exact creation receipt.', 1;

        DECLARE @DecisionResult TABLE
        (
            ApprovalId uniqueidentifier NOT NULL,
            OperationId uniqueidentifier NOT NULL,
            Status tinyint NOT NULL,
            DecisionAt datetimeoffset(7) NULL,
            UpdatedAt datetimeoffset(7) NOT NULL,
            IdempotentReplay bit NOT NULL
        );

        INSERT @DecisionResult
        EXEC agent.DecideAgentCommandApprovalRequest
            @ApprovalId = @ApprovalId,
            @JobId = @JobId,
            @RunId = @RunId,
            @RunAttemptId = @RunAttemptId,
            @NodeExecutionId = @NodeExecutionId,
            @OperationId = @OperationId,
            @ProjectScopeSchemaVersion = @ProjectScopeSchemaVersion,
            @ProjectScopeSha256 = @ProjectScopeSha256,
            @ExpectedStatus = @ExpectedStatus,
            @ExpectedUpdatedAt = @ExpectedUpdatedAt,
            @DecisionStatus = @DecisionStatus,
            @DecisionReasonCode = @DecisionReasonCode,
            @ActorSha256 = @ActorSha256,
            @DecisionAuthorizationSha256 = @DecisionAuthorizationSha256,
            @IdempotencyKeySha256 = @IdempotencyKeySha256,
            @TicketSha256 = @TicketSha256;

        SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;

        DECLARE @DecisionAt datetimeoffset(7);
        DECLARE @DecisionUpdatedAt datetimeoffset(7);
        DECLARE @DecisionReplay bit;
        SELECT
            @DecisionAt = DecisionAt,
            @DecisionUpdatedAt = UpdatedAt,
            @DecisionReplay = IdempotentReplay
        FROM @DecisionResult
        WHERE ApprovalId = @ApprovalId
          AND OperationId = @OperationId
          AND Status = @DecisionStatus;

        IF (SELECT COUNT(*) FROM @DecisionResult) <> 1
           OR @DecisionAt IS NULL
           OR @DecisionReplay <> 0
            THROW 51217, 'Command approval decision did not produce one fresh transition.', 1;

        DECLARE @DecisionApprovalEventCount int;
        DECLARE @ExactDecisionApprovalEventCount int;
        SELECT
            @DecisionApprovalEventCount = COUNT(*),
            @ExactDecisionApprovalEventCount = COALESCE(SUM(CASE WHEN
                ApprovalSequence = 2
                AND EventType = CASE @DecisionStatus WHEN 1 THEN N'Granted' ELSE N'Denied' END
                AND FromStatus = 0
                AND ToStatus = @DecisionStatus
                AND ReasonCode = @DecisionReasonCode
                AND Actor = CONVERT(nvarchar(256), @ActorSha256)
                AND DecisionIdempotencyKeyHash = @IdempotencyKeySha256
                AND ((DecisionTicketHash IS NULL AND @TicketSha256 IS NULL) OR DecisionTicketHash = @TicketSha256)
                AND LeaseOwner IS NULL
                AND FencingToken IS NULL
                AND WorkerVersion IS NULL
                THEN 1 ELSE 0 END), 0)
        FROM agent.AgentCommandApprovalEvents WITH (UPDLOCK, HOLDLOCK)
        WHERE ApprovalId = @ApprovalId;

        IF @DecisionApprovalEventCount <> 2 OR @ExactDecisionApprovalEventCount <> 1
            THROW 51218, 'Command approval decision is missing its exact immutable approval receipt.', 1;

        DECLARE @CurrentJobEventSequence bigint;
        SELECT @CurrentJobEventSequence = ISNULL(MAX(Sequence), 0)
        FROM agent.AgentJobEvents WITH (UPDLOCK, HOLDLOCK)
        WHERE JobId = @JobId;

        IF TRY_CONVERT(bigint, JSON_VALUE(@JobPayload, N'$.lastEventSequence')) <> @CurrentJobEventSequence
            THROW 51216, 'Command approval job wait snapshot event sequence is inconsistent.', 1;

        IF @CurrentJobEventSequence = 9223372036854775807
            THROW 51217, 'Command approval job event sequence is exhausted.', 1;

        DECLARE @NextJobEventSequence bigint = @CurrentJobEventSequence + 1;
        DECLARE @ResumeAt datetimeoffset(7) = SYSUTCDATETIME();
        IF @ResumeAt <= @JobUpdatedAt
            SET @ResumeAt = DATEADD(NANOSECOND, 100, @JobUpdatedAt);
        IF @ResumeAt < @DecisionUpdatedAt
            SET @ResumeAt = @DecisionUpdatedAt;

        DECLARE @ResumeEventType nvarchar(128) = CASE @DecisionStatus
            WHEN 1 THEN N'job.command-approval-granted'
            ELSE N'job.command-approval-denied'
        END;
        DECLARE @ResumeMessage nvarchar(512) = CASE @DecisionStatus
            WHEN 1 THEN N'Command execution approval was granted; the job has been requeued.'
            ELSE N'Command execution approval was denied; the job has been requeued for controlled rejection.'
        END;

        DECLARE @UpdatedPayload nvarchar(max) = JSON_MODIFY(@JobPayload, N'$.status', N'Queued');
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.runStatus', N'Pending');
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.waitState', NULL);
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.completedAt', NULL);
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.failureReason', NULL);
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.result', NULL);
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.cancellationRequested', CAST(0 AS bit));
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.currentMessage', @ResumeMessage);
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.lastEventSequence', @NextJobEventSequence);

        IF ISJSON(@UpdatedPayload) <> 1
           OR JSON_VALUE(@UpdatedPayload, N'$.status') <> N'Queued'
           OR JSON_VALUE(@UpdatedPayload, N'$.runStatus') <> N'Pending'
           OR JSON_QUERY(@UpdatedPayload, N'$.waitState') IS NOT NULL
           OR TRY_CONVERT(bigint, JSON_VALUE(@UpdatedPayload, N'$.lastEventSequence')) <> @NextJobEventSequence
            THROW 51217, 'Command approval job payload could not be transitioned to queued.', 1;

        DECLARE @ResumeEventPayload nvarchar(max) =
        (
            SELECT
                @NextJobEventSequence AS [sequence],
                @JobId AS [jobId],
                JSON_QUERY
                (
                    (
                        SELECT
                            @RunId AS [runId],
                            N'Pending' AS [status],
                            @ResumeEventType AS [eventType],
                            @ResumeMessage AS [message],
                            LOWER(CONVERT(nvarchar(36), @ApprovalId)) AS [workItemId],
                            CAST(NULL AS nvarchar(128)) AS [role],
                            @AttemptNo AS [attempt],
                            CAST(CASE @DecisionStatus WHEN 1 THEN 1 ELSE 0 END AS bit) AS [approved],
                            @ResumeAt AS [timestamp]
                        FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES
                    )
                ) AS [progress]
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
        );

        IF ISJSON(@ResumeEventPayload) <> 1
            THROW 51217, 'Command approval job-resume receipt payload is invalid.', 1;

        INSERT agent.AgentJobEvents(JobId, Sequence, Payload, CreatedAt)
        VALUES(@JobId, @NextJobEventSequence, @ResumeEventPayload, @ResumeAt);

        IF @@ROWCOUNT <> 1
            THROW 51217, 'Command approval job-resume receipt was not appended exactly once.', 1;

        UPDATE agent.AgentJobs
        SET Status = 0,
            Payload = @UpdatedPayload,
            UpdatedAt = @ResumeAt,
            CancellationRequested = 0,
            LeaseOwner = NULL,
            LeaseExpiresAt = NULL
        WHERE JobId = @JobId
          AND Status = 2
          AND Payload = @JobPayload
          AND UpdatedAt = @JobUpdatedAt
          AND CancellationRequested = 0
          AND LeaseOwner IS NULL
          AND LeaseExpiresAt IS NULL;

        IF @@ROWCOUNT <> 1
            THROW 51217, 'Command approval job was not requeued exactly once.', 1;

        COMMIT TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

        SELECT
            @ApprovalId AS ApprovalId,
            @OperationId AS OperationId,
            @DecisionStatus AS Status,
            @DecisionAt AS DecisionAt,
            @DecisionUpdatedAt AS UpdatedAt,
            CAST(0 AS bit) AS IdempotentReplay,
            CAST(0 AS tinyint) AS JobStatus,
            @ResumeAt AS JobUpdatedAt,
            CAST(1 AS bit) AS Requeued;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
        THROW;
    END CATCH;
END;
GO

/*
   Central, append-only command-approval operator credential revocation ledger. API identities have
   no direct table permissions; the operator can only read configured IDs through the bounded query
   procedure, while a separately governed security-admin role can only invoke the idempotent revoke
   procedure. Revocation timestamps are generated by SQL Server and cannot be scheduled by callers.
*/
IF OBJECT_ID(N'agent.AgentCommandApprovalOperatorCredentialRevocations', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentCommandApprovalOperatorCredentialRevocations
    (
        RevocationSequence bigint IDENTITY(1, 1) NOT NULL,
        CredentialIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        RevokedAtUtc datetime2(7) NOT NULL
            CONSTRAINT DF_AgentCommandApprovalOperatorCredentialRevocations_RevokedAtUtc
            DEFAULT SYSUTCDATETIME(),
        ReasonCode varchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
        RevokedByActorSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        CONSTRAINT PK_AgentCommandApprovalOperatorCredentialRevocations
            PRIMARY KEY CLUSTERED (RevocationSequence),
        CONSTRAINT UQ_AgentCommandApprovalOperatorCredentialRevocations_CredentialIdSha256
            UNIQUE (CredentialIdSha256),
        CONSTRAINT CK_AgentCommandApprovalOperatorCredentialRevocations_CredentialIdSha256
            CHECK
            (
                DATALENGTH(CredentialIdSha256) = 64
                AND CredentialIdSha256 NOT LIKE '%[^0-9a-f]%'
                    COLLATE Latin1_General_100_BIN2
            ),
        CONSTRAINT CK_AgentCommandApprovalOperatorCredentialRevocations_ReasonCode
            CHECK
            (
                DATALENGTH(ReasonCode) BETWEEN 1 AND 128
                AND ReasonCode = LTRIM(RTRIM(ReasonCode))
                AND ReasonCode NOT LIKE '%[^a-z0-9._-]%'
                    COLLATE Latin1_General_100_BIN2
            ),
        CONSTRAINT CK_AgentCommandApprovalOperatorCredentialRevocations_RevokedByActorSha256
            CHECK
            (
                DATALENGTH(RevokedByActorSha256) = 64
                AND RevokedByActorSha256 NOT LIKE '%[^0-9a-f]%'
                    COLLATE Latin1_General_100_BIN2
            )
    );
END;
GO

CREATE OR ALTER PROCEDURE agent.GetAgentCommandApprovalOperatorCredentialRevocations
    @CredentialIdsJson nvarchar(max)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;

    IF @CredentialIdsJson IS NULL
       OR DATALENGTH(@CredentialIdsJson) > 32768
       OR ISJSON(@CredentialIdsJson) <> 1
       OR LEFT(LTRIM(@CredentialIdsJson), 1) <> N'['
        THROW 51300, 'Command approval operator credential revocation query input is invalid.', 1;

    DECLARE @RawCredentialIds TABLE
    (
        JsonOrdinal int NULL,
        CredentialIdSha256 varchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        JsonType int NOT NULL
    );

    INSERT @RawCredentialIds(JsonOrdinal, CredentialIdSha256, JsonType)
    SELECT
        TRY_CONVERT(int, [key]),
        TRY_CONVERT(varchar(128), [value]),
        [type]
    FROM OPENJSON(@CredentialIdsJson);

    DECLARE @RequestedCredentialCount int =
        (SELECT CONVERT(int, COUNT_BIG(*)) FROM @RawCredentialIds);
    IF @RequestedCredentialCount < 1 OR @RequestedCredentialCount > 100
       OR EXISTS
       (
           SELECT 1
           FROM @RawCredentialIds
           WHERE JsonOrdinal IS NULL
              OR JsonOrdinal < 0
              OR JsonType <> 1
              OR CredentialIdSha256 IS NULL
              OR DATALENGTH(CredentialIdSha256) <> 64
              OR CredentialIdSha256 LIKE '%[^0-9a-f]%'
                    COLLATE Latin1_General_100_BIN2
       )
       OR EXISTS
       (
           SELECT CredentialIdSha256
           FROM @RawCredentialIds
           GROUP BY CredentialIdSha256
           HAVING COUNT_BIG(*) <> 1
       )
        THROW 51300, 'Command approval operator credential revocation query input is invalid.', 1;

    DECLARE @RequestedCredentialIds TABLE
    (
        CredentialIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL
            PRIMARY KEY
    );
    INSERT @RequestedCredentialIds(CredentialIdSha256)
    SELECT CredentialIdSha256
    FROM @RawCredentialIds;

    BEGIN TRANSACTION;
    BEGIN TRY
        DECLARE @ObservedAtUtc datetime2(7) = SYSUTCDATETIME();
        DECLARE @HighWatermark bigint;
        DECLARE @RevokedCredentialCount int;

        SELECT @HighWatermark = COALESCE(MAX(revocation.RevocationSequence), 0)
        FROM agent.AgentCommandApprovalOperatorCredentialRevocations AS revocation WITH (HOLDLOCK);

        SELECT @RevokedCredentialCount = CONVERT(int, COUNT_BIG(*))
        FROM agent.AgentCommandApprovalOperatorCredentialRevocations AS revocation WITH (HOLDLOCK)
        INNER JOIN @RequestedCredentialIds AS requested
            ON requested.CredentialIdSha256 = revocation.CredentialIdSha256;

        SELECT
            CAST(1 AS smallint) AS SchemaVersion,
            TODATETIMEOFFSET(@ObservedAtUtc, '+00:00') AS ObservedAtUtc,
            @HighWatermark AS HighWatermark,
            @RequestedCredentialCount AS RequestedCredentialCount,
            @RevokedCredentialCount AS RevokedCredentialCount;

        SELECT
            revocation.RevocationSequence,
            revocation.CredentialIdSha256,
            TODATETIMEOFFSET(revocation.RevokedAtUtc, '+00:00') AS RevokedAtUtc
        FROM agent.AgentCommandApprovalOperatorCredentialRevocations AS revocation WITH (HOLDLOCK)
        INNER JOIN @RequestedCredentialIds AS requested
            ON requested.CredentialIdSha256 = revocation.CredentialIdSha256
        ORDER BY revocation.RevocationSequence;

        COMMIT TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
        THROW;
    END CATCH;
END;
GO

CREATE OR ALTER PROCEDURE agent.RevokeAgentCommandApprovalOperatorCredential
    @CredentialIdSha256 varchar(128),
    @ReasonCode varchar(128),
    @RevokedByActorSha256 varchar(128)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;

    IF @CredentialIdSha256 IS NULL
       OR DATALENGTH(@CredentialIdSha256) <> 64
       OR @CredentialIdSha256 LIKE '%[^0-9a-f]%'
            COLLATE Latin1_General_100_BIN2
       OR @ReasonCode IS NULL
       OR DATALENGTH(@ReasonCode) NOT BETWEEN 1 AND 128
       OR @ReasonCode <> LTRIM(RTRIM(@ReasonCode))
       OR @ReasonCode LIKE '%[^a-z0-9._-]%'
            COLLATE Latin1_General_100_BIN2
       OR @RevokedByActorSha256 IS NULL
       OR DATALENGTH(@RevokedByActorSha256) <> 64
       OR @RevokedByActorSha256 LIKE '%[^0-9a-f]%'
            COLLATE Latin1_General_100_BIN2
        THROW 51301, 'Command approval operator credential revocation input is invalid.', 1;

    BEGIN TRANSACTION;
    BEGIN TRY
        DECLARE @RevocationSequence bigint;
        DECLARE @RevokedAtUtc datetime2(7);
        DECLARE @ExistingReasonCode varchar(128);
        DECLARE @ExistingActorSha256 char(64);
        DECLARE @AlreadyRevoked bit = 0;

        SELECT
            @RevocationSequence = RevocationSequence,
            @RevokedAtUtc = RevokedAtUtc,
            @ExistingReasonCode = ReasonCode,
            @ExistingActorSha256 = RevokedByActorSha256
        FROM agent.AgentCommandApprovalOperatorCredentialRevocations WITH (UPDLOCK, HOLDLOCK)
        WHERE CredentialIdSha256 = @CredentialIdSha256;

        IF @RevocationSequence IS NULL
        BEGIN
            INSERT agent.AgentCommandApprovalOperatorCredentialRevocations
                (CredentialIdSha256, ReasonCode, RevokedByActorSha256)
            VALUES
                (@CredentialIdSha256, @ReasonCode, @RevokedByActorSha256);

            SET @RevocationSequence = CONVERT(bigint, SCOPE_IDENTITY());
            SELECT @RevokedAtUtc = RevokedAtUtc
            FROM agent.AgentCommandApprovalOperatorCredentialRevocations
            WHERE RevocationSequence = @RevocationSequence;
        END
        ELSE
        BEGIN
            IF @ExistingReasonCode <> @ReasonCode
               OR @ExistingActorSha256 <> @RevokedByActorSha256
                THROW 51302, 'Credential is already revoked with a different immutable receipt.', 1;
            SET @AlreadyRevoked = 1;
        END;

        COMMIT TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

        SELECT
            CAST(1 AS smallint) AS SchemaVersion,
            @RevocationSequence AS RevocationSequence,
            TODATETIMEOFFSET(@RevokedAtUtc, '+00:00') AS RevokedAtUtc,
            @AlreadyRevoked AS AlreadyRevoked;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
        THROW;
    END CATCH;
END;
GO

CREATE OR ALTER PROCEDURE agent.ListPendingAgentCommandApprovalsForOperator
    @ProjectScopeSha256 varchar(128),
    @AfterRequestedAt datetimeoffset(7) = NULL,
    @AfterApprovalId uniqueidentifier = NULL,
    @PageSize int = 50
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @ProjectScopeSha256 IS NULL
       OR DATALENGTH(@ProjectScopeSha256) <> 64
       OR @ProjectScopeSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
       OR @PageSize IS NULL OR @PageSize < 1 OR @PageSize > 100
       OR (@AfterRequestedAt IS NULL AND @AfterApprovalId IS NOT NULL)
       OR (@AfterRequestedAt IS NOT NULL AND @AfterApprovalId IS NULL)
        THROW 51210, 'Command approval operator list query input is invalid.', 1;

    DECLARE @SqlNow datetimeoffset(7) = SYSUTCDATETIME();

    IF @AfterRequestedAt IS NULL
    BEGIN
        SELECT TOP (@PageSize + 1)
            approval.ApprovalId,
            approval.JobId,
            approval.RunId,
            approval.RunAttemptId,
            approval.NodeExecutionId,
            approval.OperationId,
            approval.Status,
            approval.RequestReasonCode,
            approval.RequestedAt,
            approval.ExpiresAt,
            approval.UpdatedAt,
            CAST(CASE WHEN @SqlNow >= approval.ExpiresAt THEN 1 ELSE 0 END AS bit) AS IsExpired,
            job.Status AS JobStatus,
            job.UpdatedAt AS JobUpdatedAt
        FROM agent.AgentCommandApprovalRequests AS approval
        INNER JOIN agent.AgentJobs AS job
            ON job.JobId = approval.JobId
        WHERE approval.ProjectScopeSha256 = @ProjectScopeSha256
          AND approval.Status = 0
        ORDER BY approval.RequestedAt, approval.ApprovalId;

        RETURN;
    END;

    SELECT TOP (@PageSize + 1)
        approval.ApprovalId,
        approval.JobId,
        approval.RunId,
        approval.RunAttemptId,
        approval.NodeExecutionId,
        approval.OperationId,
        approval.Status,
        approval.RequestReasonCode,
        approval.RequestedAt,
        approval.ExpiresAt,
        approval.UpdatedAt,
        CAST(CASE WHEN @SqlNow >= approval.ExpiresAt THEN 1 ELSE 0 END AS bit) AS IsExpired,
        job.Status AS JobStatus,
        job.UpdatedAt AS JobUpdatedAt
    FROM agent.AgentCommandApprovalRequests AS approval
    INNER JOIN agent.AgentJobs AS job
        ON job.JobId = approval.JobId
    WHERE approval.ProjectScopeSha256 = @ProjectScopeSha256
      AND approval.Status = 0
      AND
      (
          approval.RequestedAt > @AfterRequestedAt
          OR
          (
              approval.RequestedAt = @AfterRequestedAt
              AND approval.ApprovalId > @AfterApprovalId
          )
      )
    ORDER BY approval.RequestedAt, approval.ApprovalId;
END;
GO

CREATE OR ALTER PROCEDURE agent.GetAgentCommandApprovalForOperator
    @ApprovalId uniqueidentifier,
    @ProjectScopeSha256 varchar(128)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @ApprovalId IS NULL
       OR @ProjectScopeSha256 IS NULL
       OR DATALENGTH(@ProjectScopeSha256) <> 64
       OR @ProjectScopeSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
        THROW 51210, 'Command approval operator detail query input is invalid.', 1;

    DECLARE @SqlNow datetimeoffset(7) = SYSUTCDATETIME();

    SELECT
        approval.ApprovalId,
        approval.JobId,
        approval.RunId,
        approval.RunAttemptId,
        approval.NodeExecutionId,
        approval.OperationId,
        approval.Status,
        approval.ProjectScopeSchemaVersion,
        approval.ProjectScopeSha256,
        approval.RequestSchemaVersion,
        approval.CommandFingerprintSchemaVersion,
        approval.CommandFingerprintSha256,
        approval.WorkspaceFingerprintSchemaVersion,
        approval.WorkspaceFingerprintSha256,
        approval.HardPolicySchemaVersion,
        approval.HardPolicySha256,
        approval.AuthorizationPolicySchemaVersion,
        approval.AuthorizationPolicySha256,
        approval.ExecutionEnvironmentSchemaVersion,
        approval.ExecutionEnvironmentSha256,
        approval.TargetEnvironmentSchemaVersion,
        approval.TargetEnvironmentSha256,
        approval.ToolArtifactSchemaVersion,
        approval.ToolArtifactSha256,
        approval.OperationInputHash,
        approval.RequestReasonCode,
        approval.RequestedAt,
        approval.ExpiresAt,
        approval.DecisionAt,
        CASE
            WHEN approval.DecisionActor = N'system' THEN NULL
            ELSE approval.DecisionActor
        END AS DecisionActorSha256,
        approval.DecisionAuthorizationSha256,
        approval.DecisionReasonCode,
        approval.ConsumedAt,
        approval.UpdatedAt,
        CAST(CASE WHEN @SqlNow >= approval.ExpiresAt THEN 1 ELSE 0 END AS bit) AS IsExpired,
        job.Status AS JobStatus,
        job.UpdatedAt AS JobUpdatedAt
    FROM agent.AgentCommandApprovalRequests AS approval
    INNER JOIN agent.AgentJobs AS job
        ON job.JobId = approval.JobId
    WHERE approval.ApprovalId = @ApprovalId
      AND approval.ProjectScopeSha256 = @ProjectScopeSha256;
END;
GO

CREATE OR ALTER PROCEDURE agent.ExpireAgentCommandApprovalRequest
    @ApprovalId uniqueidentifier,
    @JobId uniqueidentifier,
    @RunId uniqueidentifier,
    @RunAttemptId uniqueidentifier,
    @NodeExecutionId uniqueidentifier,
    @OperationId uniqueidentifier,
    @ExpectedStatus tinyint,
    @ExpectedUpdatedAt datetimeoffset(7)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @ApprovalId IS NULL OR @JobId IS NULL OR @RunId IS NULL OR @RunAttemptId IS NULL
       OR @NodeExecutionId IS NULL OR @OperationId IS NULL OR @ExpectedUpdatedAt IS NULL
       OR @ExpectedStatus <> 0
        THROW 51220, 'Command approval expiry transition is invalid.', 1;

    BEGIN TRY
        BEGIN TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;

        DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();

        /* Fixed lock order: Job -> RunAttempt -> Node -> Operation -> Request -> Event. */
        IF NOT EXISTS
        (
            SELECT 1
            FROM agent.AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)
            INNER JOIN agent.AgentRunAttempts AS attempt WITH (UPDLOCK, HOLDLOCK)
                ON attempt.JobId = job.JobId
               AND attempt.RunAttemptId = @RunAttemptId
               AND attempt.RunId = @RunId
            INNER JOIN agent.AgentNodeExecutions AS node WITH (UPDLOCK, HOLDLOCK)
                ON node.RunAttemptId = attempt.RunAttemptId
               AND node.NodeExecutionId = @NodeExecutionId
            INNER JOIN agent.AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)
                ON operation.NodeExecutionId = node.NodeExecutionId
               AND operation.OperationId = @OperationId
            WHERE job.JobId = @JobId
              AND operation.Status = 0
              AND operation.DispatchCount = 0
        )
            THROW 51221, 'Command approval expiry does not match one prepared execution chain.', 1;

        DECLARE @CurrentStatus tinyint;
        DECLARE @CurrentUpdatedAt datetimeoffset(7);
        DECLARE @CurrentExpiresAt datetimeoffset(7);

        SELECT
            @CurrentStatus = Status,
            @CurrentUpdatedAt = UpdatedAt,
            @CurrentExpiresAt = ExpiresAt
        FROM agent.AgentCommandApprovalRequests WITH (UPDLOCK, HOLDLOCK)
        WHERE ApprovalId = @ApprovalId
          AND JobId = @JobId
          AND RunId = @RunId
          AND RunAttemptId = @RunAttemptId
          AND NodeExecutionId = @NodeExecutionId
          AND OperationId = @OperationId;

        IF @CurrentStatus IS NULL
            THROW 51221, 'Command approval expiry does not match one prepared execution chain.', 1;

        IF @CurrentStatus = 3
        BEGIN
            COMMIT TRANSACTION;
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
            SELECT
                ApprovalId, OperationId, Status, DecisionAt, UpdatedAt,
                CAST(1 AS bit) AS IdempotentReplay
            FROM agent.AgentCommandApprovalRequests
            WHERE ApprovalId = @ApprovalId;
            RETURN;
        END;

        IF @CurrentStatus <> @ExpectedStatus OR @CurrentUpdatedAt <> @ExpectedUpdatedAt
            THROW 51222, 'Command approval expiry state token is stale.', 1;

        IF @Now < @CurrentExpiresAt
            THROW 51223, 'Command approval request has not reached its SQL expiry time.', 1;

        UPDATE agent.AgentCommandApprovalRequests
        SET Status = 3,
            DecisionAt = @Now,
            DecisionActor = N'system',
            DecisionReasonCode = N'approval.expired',
            DecisionTicketHash = NULL,
            DecisionIdempotencyKeyHash = NULL,
            UpdatedAt = @Now
        WHERE ApprovalId = @ApprovalId
          AND JobId = @JobId
          AND RunId = @RunId
          AND RunAttemptId = @RunAttemptId
          AND NodeExecutionId = @NodeExecutionId
          AND OperationId = @OperationId
          AND Status = @ExpectedStatus
          AND UpdatedAt = @ExpectedUpdatedAt
          AND ExpiresAt <= @Now;

        IF @@ROWCOUNT <> 1
            THROW 51222, 'Command approval expiry state token is stale.', 1;

        DECLARE @NextApprovalSequence int;
        SELECT @NextApprovalSequence = ISNULL(MAX(ApprovalSequence), 0) + 1
        FROM agent.AgentCommandApprovalEvents WITH (UPDLOCK, HOLDLOCK)
        WHERE ApprovalId = @ApprovalId;

        IF @NextApprovalSequence <> 2
            THROW 51224, 'Command approval expiry event sequence is not exactly two.', 1;

        INSERT agent.AgentCommandApprovalEvents
        (
            ApprovalId, ApprovalSequence, JobId, RunId, RunAttemptId, NodeExecutionId, OperationId,
            EventType, FromStatus, ToStatus, ReasonCode, Actor,
            DecisionTicketHash, DecisionIdempotencyKeyHash,
            LeaseOwner, FencingToken, WorkerVersion, CreatedAt
        )
        VALUES
        (
            @ApprovalId, @NextApprovalSequence, @JobId, @RunId, @RunAttemptId, @NodeExecutionId, @OperationId,
            N'Expired', @ExpectedStatus, 3, N'approval.expired', N'system',
            NULL, NULL,
            NULL, NULL, NULL, @Now
        );

        IF @@ROWCOUNT <> 1
            THROW 51224, 'Command approval expiry event was not appended exactly once.', 1;

        COMMIT TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

        SELECT
            ApprovalId, OperationId, Status, DecisionAt, UpdatedAt,
            CAST(0 AS bit) AS IdempotentReplay
        FROM agent.AgentCommandApprovalRequests
        WHERE ApprovalId = @ApprovalId;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
        THROW;
    END CATCH;
END;
GO

CREATE OR ALTER PROCEDURE agent.ListExpiredAgentCommandApprovalsForReaper
    @AfterExpiresAt datetimeoffset(7) = NULL,
    @AfterApprovalId uniqueidentifier = NULL,
    @PageSize int = 100
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @PageSize IS NULL OR @PageSize < 1 OR @PageSize > 500
       OR (@AfterExpiresAt IS NULL AND @AfterApprovalId IS NOT NULL)
       OR (@AfterExpiresAt IS NOT NULL AND @AfterApprovalId IS NULL)
        THROW 51220, 'Command approval expiry reaper query input is invalid.', 1;

    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();

    SELECT TOP (@PageSize)
        approval.ApprovalId,
        approval.JobId,
        approval.RunId,
        approval.RunAttemptId,
        approval.NodeExecutionId,
        approval.OperationId,
        approval.Status,
        approval.ExpiresAt,
        approval.UpdatedAt
    FROM agent.AgentCommandApprovalRequests AS approval
    INNER JOIN agent.AgentJobs AS job
        ON job.JobId = approval.JobId
    INNER JOIN agent.AgentRunAttempts AS attempt
        ON attempt.JobId = job.JobId
       AND attempt.RunAttemptId = approval.RunAttemptId
       AND attempt.RunId = approval.RunId
    INNER JOIN agent.AgentNodeExecutions AS node
        ON node.RunAttemptId = attempt.RunAttemptId
       AND node.NodeExecutionId = approval.NodeExecutionId
    INNER JOIN agent.AgentActionOperations AS operation
        ON operation.NodeExecutionId = node.NodeExecutionId
       AND operation.OperationId = approval.OperationId
    WHERE approval.Status = 0
      AND approval.ExpiresAt <= @Now
      AND job.Status = 2
      AND job.CancellationRequested = 0
      AND job.LeaseOwner IS NULL
      AND job.LeaseExpiresAt IS NULL
      AND operation.Status = 0
      AND operation.DispatchCount = 0
      AND operation.ActionType COLLATE Latin1_General_100_BIN2 = N'process/command'
      AND
      (
          @AfterExpiresAt IS NULL
          OR approval.ExpiresAt > @AfterExpiresAt
          OR (approval.ExpiresAt = @AfterExpiresAt AND approval.ApprovalId > @AfterApprovalId)
      )
    ORDER BY approval.ExpiresAt, approval.ApprovalId;
END;
GO

CREATE OR ALTER PROCEDURE agent.ExpireAgentCommandApprovalAndRequeueJob
    @ApprovalId uniqueidentifier,
    @JobId uniqueidentifier,
    @RunId uniqueidentifier,
    @RunAttemptId uniqueidentifier,
    @NodeExecutionId uniqueidentifier,
    @OperationId uniqueidentifier,
    @ExpectedStatus tinyint,
    @ExpectedUpdatedAt datetimeoffset(7)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @ApprovalId IS NULL OR @JobId IS NULL OR @RunId IS NULL OR @RunAttemptId IS NULL
       OR @NodeExecutionId IS NULL OR @OperationId IS NULL OR @ExpectedUpdatedAt IS NULL
       OR @ExpectedStatus <> 0
        THROW 51220, 'Command approval expiry transition is invalid.', 1;

    BEGIN TRY
        SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
        BEGIN TRANSACTION;

        DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
        DECLARE @ChainFound bit = 0;
        DECLARE @JobStatus tinyint;
        DECLARE @JobPayload nvarchar(max);
        DECLARE @JobUpdatedAt datetimeoffset(7);
        DECLARE @JobCancellationRequested bit;
        DECLARE @JobLeaseOwner nvarchar(200);
        DECLARE @JobLeaseExpiresAt datetimeoffset(7);
        DECLARE @AttemptNo int;
        DECLARE @OperationStatus tinyint;
        DECLARE @OperationDispatchCount int;
        DECLARE @OperationActionType nvarchar(128);

        /* Fixed lock order: Job -> RunAttempt -> Node -> Operation -> Request -> ApprovalEvent -> JobEvent. */
        SELECT
            @ChainFound = 1,
            @JobStatus = job.Status,
            @JobPayload = job.Payload,
            @JobUpdatedAt = job.UpdatedAt,
            @JobCancellationRequested = job.CancellationRequested,
            @JobLeaseOwner = job.LeaseOwner,
            @JobLeaseExpiresAt = job.LeaseExpiresAt,
            @AttemptNo = attempt.AttemptNo,
            @OperationStatus = operation.Status,
            @OperationDispatchCount = operation.DispatchCount,
            @OperationActionType = operation.ActionType
        FROM agent.AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)
        INNER JOIN agent.AgentRunAttempts AS attempt WITH (UPDLOCK, HOLDLOCK)
            ON attempt.JobId = job.JobId
           AND attempt.RunAttemptId = @RunAttemptId
           AND attempt.RunId = @RunId
        INNER JOIN agent.AgentNodeExecutions AS node WITH (UPDLOCK, HOLDLOCK)
            ON node.RunAttemptId = attempt.RunAttemptId
           AND node.NodeExecutionId = @NodeExecutionId
        INNER JOIN agent.AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)
            ON operation.NodeExecutionId = node.NodeExecutionId
           AND operation.OperationId = @OperationId
        WHERE job.JobId = @JobId;

        IF @ChainFound = 0
            THROW 51221, 'Command approval expiry does not match one execution chain.', 1;

        DECLARE @CurrentStatus tinyint;
        DECLARE @CurrentUpdatedAt datetimeoffset(7);
        DECLARE @CurrentExpiresAt datetimeoffset(7);
        DECLARE @CurrentDecisionAt datetimeoffset(7);
        DECLARE @CurrentDecisionActor nvarchar(256);
        DECLARE @CurrentDecisionReason nvarchar(128);
        DECLARE @CurrentTicketHash char(64);
        DECLARE @CurrentIdempotencyHash char(64);

        SELECT
            @CurrentStatus = approval.Status,
            @CurrentUpdatedAt = approval.UpdatedAt,
            @CurrentExpiresAt = approval.ExpiresAt,
            @CurrentDecisionAt = approval.DecisionAt,
            @CurrentDecisionActor = approval.DecisionActor,
            @CurrentDecisionReason = approval.DecisionReasonCode,
            @CurrentTicketHash = approval.DecisionTicketHash,
            @CurrentIdempotencyHash = approval.DecisionIdempotencyKeyHash
        FROM agent.AgentCommandApprovalRequests AS approval WITH (UPDLOCK, HOLDLOCK)
        WHERE approval.ApprovalId = @ApprovalId
          AND approval.JobId = @JobId
          AND approval.RunId = @RunId
          AND approval.RunAttemptId = @RunAttemptId
          AND approval.NodeExecutionId = @NodeExecutionId
          AND approval.OperationId = @OperationId;

        IF @CurrentStatus IS NULL
            THROW 51221, 'Command approval expiry does not match one execution chain.', 1;

        IF @CurrentStatus NOT IN (0, 3)
            THROW 51222, 'Command approval request has a conflicting terminal decision.', 1;

        DECLARE @ApprovalIdempotentReplay bit = CASE WHEN @CurrentStatus = 3 THEN 1 ELSE 0 END;
        DECLARE @ExpiryAt datetimeoffset(7);
        DECLARE @ExpiryUpdatedAt datetimeoffset(7);

        IF @CurrentStatus = 0
        BEGIN
            IF @CurrentUpdatedAt <> @ExpectedUpdatedAt
                THROW 51222, 'Command approval expiry state token is stale.', 1;

            IF @Now < @CurrentExpiresAt
                THROW 51223, 'Command approval request has not reached its SQL expiry time.', 1;

            IF @JobStatus <> 2
               OR @JobCancellationRequested <> 0
               OR @JobLeaseOwner IS NOT NULL
               OR @JobLeaseExpiresAt IS NOT NULL
               OR @OperationStatus <> 0
               OR @OperationDispatchCount <> 0
               OR @OperationActionType COLLATE Latin1_General_100_BIN2 <> N'process/command'
               OR ISJSON(@JobPayload) <> 1
               OR TRY_CONVERT(uniqueidentifier, JSON_VALUE(@JobPayload, N'$.jobId')) <> @JobId
               OR JSON_VALUE(@JobPayload, N'$.status') COLLATE Latin1_General_100_BIN2 <> N'AwaitingApproval'
               OR JSON_VALUE(@JobPayload, N'$.runStatus') COLLATE Latin1_General_100_BIN2 <> N'AwaitingApproval'
               OR JSON_VALUE(@JobPayload, N'$.waitState.kind') COLLATE Latin1_General_100_BIN2 <> N'CommandExecution'
               OR LOWER(COALESCE(JSON_VALUE(@JobPayload, N'$.cancellationRequested'), N'')) <> N'false'
               OR JSON_QUERY(@JobPayload, N'$.result') IS NOT NULL
               OR JSON_VALUE(@JobPayload, N'$.failureReason') IS NOT NULL
               OR JSON_VALUE(@JobPayload, N'$.completedAt') IS NOT NULL
                THROW 51225, 'Command approval expiry job wait snapshot is invalid.', 1;

            DECLARE @CreatedApprovalEventCount int;
            SELECT @CreatedApprovalEventCount = COUNT(*)
            FROM agent.AgentCommandApprovalEvents WITH (UPDLOCK, HOLDLOCK)
            WHERE ApprovalId = @ApprovalId
              AND ApprovalSequence = 1
              AND EventType = N'Created'
              AND FromStatus IS NULL
              AND ToStatus = 0;

            IF @CreatedApprovalEventCount <> 1
               OR (SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WITH (UPDLOCK, HOLDLOCK)
                   WHERE ApprovalId = @ApprovalId) <> 1
                THROW 51224, 'Command approval request is missing its exact creation receipt.', 1;

            DECLARE @ExpiryResult TABLE
            (
                ApprovalId uniqueidentifier NOT NULL,
                OperationId uniqueidentifier NOT NULL,
                Status tinyint NOT NULL,
                DecisionAt datetimeoffset(7) NULL,
                UpdatedAt datetimeoffset(7) NOT NULL,
                IdempotentReplay bit NOT NULL
            );

            INSERT @ExpiryResult
            EXEC agent.ExpireAgentCommandApprovalRequest
                @ApprovalId = @ApprovalId,
                @JobId = @JobId,
                @RunId = @RunId,
                @RunAttemptId = @RunAttemptId,
                @NodeExecutionId = @NodeExecutionId,
                @OperationId = @OperationId,
                @ExpectedStatus = @ExpectedStatus,
                @ExpectedUpdatedAt = @ExpectedUpdatedAt;

            SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;

            DECLARE @ExpiryReplay bit;
            SELECT
                @ExpiryAt = DecisionAt,
                @ExpiryUpdatedAt = UpdatedAt,
                @ExpiryReplay = IdempotentReplay
            FROM @ExpiryResult
            WHERE ApprovalId = @ApprovalId
              AND OperationId = @OperationId
              AND Status = 3;

            IF (SELECT COUNT(*) FROM @ExpiryResult) <> 1
               OR @ExpiryAt IS NULL
               OR @ExpiryReplay <> 0
                THROW 51224, 'Command approval expiry did not produce one fresh transition.', 1;
        END
        ELSE
        BEGIN
            SET @ExpiryAt = @CurrentDecisionAt;
            SET @ExpiryUpdatedAt = @CurrentUpdatedAt;

            IF @ExpiryAt IS NULL
               OR @CurrentDecisionActor COLLATE Latin1_General_100_BIN2 <> N'system'
               OR @CurrentDecisionReason COLLATE Latin1_General_100_BIN2 <> N'approval.expired'
               OR @CurrentTicketHash IS NOT NULL
               OR @CurrentIdempotencyHash IS NOT NULL
                THROW 51227, 'Command approval expiry replay has an invalid terminal state.', 1;
        END;

        DECLARE @ApprovalEventCount int;
        DECLARE @ExactExpiryEventCount int;
        SELECT
            @ApprovalEventCount = COUNT(*),
            @ExactExpiryEventCount = COALESCE(SUM(CASE WHEN
                ApprovalSequence = 2
                AND EventType = N'Expired'
                AND FromStatus = 0
                AND ToStatus = 3
                AND ReasonCode = N'approval.expired'
                AND Actor = N'system'
                AND DecisionTicketHash IS NULL
                AND DecisionIdempotencyKeyHash IS NULL
                AND LeaseOwner IS NULL
                AND FencingToken IS NULL
                AND WorkerVersion IS NULL
                THEN 1 ELSE 0 END), 0)
        FROM agent.AgentCommandApprovalEvents WITH (UPDLOCK, HOLDLOCK)
        WHERE ApprovalId = @ApprovalId;

        IF @ApprovalEventCount <> 2 OR @ExactExpiryEventCount <> 1
            THROW 51227, 'Command approval expiry is missing its exact immutable approval receipt.', 1;

        DECLARE @CurrentJobEventSequence bigint;
        DECLARE @ScopedResumeReceiptCount int;
        DECLARE @ExactResumeReceiptCount int;
        SELECT
            @CurrentJobEventSequence = ISNULL(MAX(Sequence), 0),
            @ScopedResumeReceiptCount = COALESCE(SUM(CASE WHEN
                TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N'$.progress.workItemId')) = @ApprovalId
                AND JSON_VALUE(Payload, N'$.progress.eventType') = N'job.command-approval-expired'
                THEN 1 ELSE 0 END), 0),
            @ExactResumeReceiptCount = COALESCE(SUM(CASE WHEN
                ISJSON(Payload) = 1
                AND TRY_CONVERT(bigint, JSON_VALUE(Payload, N'$.sequence')) = Sequence
                AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N'$.jobId')) = @JobId
                AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N'$.progress.runId')) = @RunId
                AND JSON_VALUE(Payload, N'$.progress.status') = N'Pending'
                AND JSON_VALUE(Payload, N'$.progress.eventType') = N'job.command-approval-expired'
                AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N'$.progress.workItemId')) = @ApprovalId
                AND TRY_CONVERT(int, JSON_VALUE(Payload, N'$.progress.attempt')) = @AttemptNo
                AND LOWER(JSON_VALUE(Payload, N'$.progress.approved')) = N'false'
                AND TRY_CONVERT(datetimeoffset(7), JSON_VALUE(Payload, N'$.progress.timestamp')) = CreatedAt
                THEN 1 ELSE 0 END), 0)
        FROM agent.AgentJobEvents WITH (UPDLOCK, HOLDLOCK)
        WHERE JobId = @JobId;

        IF @ScopedResumeReceiptCount = 1 AND @ExactResumeReceiptCount = 1
        BEGIN
            IF ISJSON(@JobPayload) <> 1
               OR TRY_CONVERT(bigint, JSON_VALUE(@JobPayload, N'$.lastEventSequence')) <> @CurrentJobEventSequence
                THROW 51227, 'Command approval expiry replay conflicts with the exact job-resume receipt.', 1;

            COMMIT TRANSACTION;
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

            SELECT
                @ApprovalId AS ApprovalId,
                @OperationId AS OperationId,
                CAST(3 AS tinyint) AS Status,
                @ExpiryAt AS DecisionAt,
                @ExpiryUpdatedAt AS UpdatedAt,
                CAST(1 AS bit) AS IdempotentReplay,
                @JobStatus AS JobStatus,
                @JobUpdatedAt AS JobUpdatedAt,
                CAST(0 AS bit) AS Requeued;
            RETURN;
        END;

        IF @ScopedResumeReceiptCount <> 0 OR @ExactResumeReceiptCount <> 0
            THROW 51227, 'Command approval expiry has a conflicting job-resume receipt.', 1;

        IF @JobStatus <> 2
           OR @JobCancellationRequested <> 0
           OR @JobLeaseOwner IS NOT NULL
           OR @JobLeaseExpiresAt IS NOT NULL
           OR @OperationStatus <> 0
           OR @OperationDispatchCount <> 0
           OR @OperationActionType COLLATE Latin1_General_100_BIN2 <> N'process/command'
           OR ISJSON(@JobPayload) <> 1
           OR TRY_CONVERT(uniqueidentifier, JSON_VALUE(@JobPayload, N'$.jobId')) <> @JobId
           OR JSON_VALUE(@JobPayload, N'$.status') COLLATE Latin1_General_100_BIN2 <> N'AwaitingApproval'
           OR JSON_VALUE(@JobPayload, N'$.runStatus') COLLATE Latin1_General_100_BIN2 <> N'AwaitingApproval'
           OR JSON_VALUE(@JobPayload, N'$.waitState.kind') COLLATE Latin1_General_100_BIN2 <> N'CommandExecution'
           OR LOWER(COALESCE(JSON_VALUE(@JobPayload, N'$.cancellationRequested'), N'')) <> N'false'
           OR JSON_QUERY(@JobPayload, N'$.result') IS NOT NULL
           OR JSON_VALUE(@JobPayload, N'$.failureReason') IS NOT NULL
           OR JSON_VALUE(@JobPayload, N'$.completedAt') IS NOT NULL
            THROW 51225, 'Command approval expiry job wait snapshot is invalid.', 1;

        IF TRY_CONVERT(bigint, JSON_VALUE(@JobPayload, N'$.lastEventSequence')) <> @CurrentJobEventSequence
            THROW 51225, 'Command approval expiry job wait snapshot event sequence is inconsistent.', 1;

        IF @CurrentJobEventSequence = 9223372036854775807
            THROW 51226, 'Command approval expiry job event sequence is exhausted.', 1;

        DECLARE @NextJobEventSequence bigint = @CurrentJobEventSequence + 1;
        DECLARE @ResumeAt datetimeoffset(7) = SYSUTCDATETIME();
        IF @ResumeAt <= @JobUpdatedAt
            SET @ResumeAt = DATEADD(NANOSECOND, 100, @JobUpdatedAt);
        IF @ResumeAt < @ExpiryUpdatedAt
            SET @ResumeAt = @ExpiryUpdatedAt;

        DECLARE @ResumeMessage nvarchar(512) =
            N'Command execution approval expired; the job has been requeued for controlled rejection.';
        DECLARE @UpdatedPayload nvarchar(max) = JSON_MODIFY(@JobPayload, N'$.status', N'Queued');
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.runStatus', N'Pending');
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.waitState', NULL);
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.completedAt', NULL);
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.failureReason', NULL);
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.result', NULL);
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.cancellationRequested', CAST(0 AS bit));
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.currentMessage', @ResumeMessage);
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.lastEventSequence', @NextJobEventSequence);

        IF ISJSON(@UpdatedPayload) <> 1
           OR JSON_VALUE(@UpdatedPayload, N'$.status') <> N'Queued'
           OR JSON_VALUE(@UpdatedPayload, N'$.runStatus') <> N'Pending'
           OR JSON_QUERY(@UpdatedPayload, N'$.waitState') IS NOT NULL
           OR TRY_CONVERT(bigint, JSON_VALUE(@UpdatedPayload, N'$.lastEventSequence')) <> @NextJobEventSequence
            THROW 51226, 'Command approval expiry job payload could not be transitioned to queued.', 1;

        DECLARE @ResumeEventPayload nvarchar(max) =
        (
            SELECT
                @NextJobEventSequence AS [sequence],
                @JobId AS [jobId],
                JSON_QUERY
                (
                    (
                        SELECT
                            @RunId AS [runId],
                            N'Pending' AS [status],
                            N'job.command-approval-expired' AS [eventType],
                            @ResumeMessage AS [message],
                            LOWER(CONVERT(nvarchar(36), @ApprovalId)) AS [workItemId],
                            CAST(NULL AS nvarchar(128)) AS [role],
                            @AttemptNo AS [attempt],
                            CAST(0 AS bit) AS [approved],
                            @ResumeAt AS [timestamp]
                        FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES
                    )
                ) AS [progress]
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
        );

        IF ISJSON(@ResumeEventPayload) <> 1
            THROW 51226, 'Command approval expiry job-resume receipt payload is invalid.', 1;

        INSERT agent.AgentJobEvents(JobId, Sequence, Payload, CreatedAt)
        VALUES(@JobId, @NextJobEventSequence, @ResumeEventPayload, @ResumeAt);

        IF @@ROWCOUNT <> 1
            THROW 51226, 'Command approval expiry job-resume receipt was not appended exactly once.', 1;

        UPDATE agent.AgentJobs
        SET Status = 0,
            Payload = @UpdatedPayload,
            UpdatedAt = @ResumeAt,
            CancellationRequested = 0,
            LeaseOwner = NULL,
            LeaseExpiresAt = NULL
        WHERE JobId = @JobId
          AND Status = 2
          AND Payload = @JobPayload
          AND UpdatedAt = @JobUpdatedAt
          AND CancellationRequested = 0
          AND LeaseOwner IS NULL
          AND LeaseExpiresAt IS NULL;

        IF @@ROWCOUNT <> 1
            THROW 51226, 'Command approval expiry job was not requeued exactly once.', 1;

        COMMIT TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

        SELECT
            @ApprovalId AS ApprovalId,
            @OperationId AS OperationId,
            CAST(3 AS tinyint) AS Status,
            @ExpiryAt AS DecisionAt,
            @ExpiryUpdatedAt AS UpdatedAt,
            @ApprovalIdempotentReplay AS IdempotentReplay,
            CAST(0 AS tinyint) AS JobStatus,
            @ResumeAt AS JobUpdatedAt,
            CAST(1 AS bit) AS Requeued;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
        THROW;
    END CATCH;
END;
GO

CREATE OR ALTER PROCEDURE agent.SubmitAgentJobDecision
    @JobId uniqueidentifier,
    @TenantIdSha256 char(64),
    @PrincipalIdSha256 char(64),
    @DecisionIdempotencyKeyHash char(64),
    @DecisionIdempotencyRequestHash char(64),
    @DecisionRetryGeneration int = NULL,
    @DecisionOperationId uniqueidentifier = NULL,
    @Status tinyint = NULL,
    @Payload nvarchar(max) = NULL,
    @CancellationRequested bit = NULL,
    @NextAttemptAt datetimeoffset(7) = NULL,
    @AwaitingApprovalStatus tinyint,
    @ApprovalIntegratingStatus tinyint,
    @RejectingStatus tinyint
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @JobId IS NULL OR
       LEN(@TenantIdSha256) <> 64 OR
       @TenantIdSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       LEN(@PrincipalIdSha256) <> 64 OR
       @PrincipalIdSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       LEN(@DecisionIdempotencyKeyHash) <> 64 OR
       @DecisionIdempotencyKeyHash LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       LEN(@DecisionIdempotencyRequestHash) <> 64 OR
       @DecisionIdempotencyRequestHash LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        THROW 51311, 'Agent job decision submission requires canonical identifiers and SHA-256 digests.', 1;

    DECLARE @Disposition int;
    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
    DECLARE @ExistingJobId uniqueidentifier;
    DECLARE @ExistingTenantIdSha256 char(64);
    DECLARE @ExistingPrincipalIdSha256 char(64);
    DECLARE @ExistingRequestHash char(64);
    DECLARE @CurrentStatus tinyint;
    DECLARE @CurrentCancellationRequested bit;
    DECLARE @CurrentLeaseOwner nvarchar(200);
    DECLARE @CurrentLeaseExpiresAt datetimeoffset(7);
    DECLARE @CurrentDecisionKeyHash char(64);
    DECLARE @CurrentDecisionRequestHash char(64);
    DECLARE @CurrentPayload nvarchar(max);
    DECLARE @LedgerCount int = 0;
    DECLARE @LatestRetryGeneration int;
    DECLARE @LatestDecisionKeyHash char(64);
    DECLARE @LatestDecisionRequestHash char(64);
    DECLARE @LatestDecisionOperationId uniqueidentifier;

    BEGIN TRANSACTION;
    BEGIN TRY
        SELECT
            @ExistingJobId = JobId,
            @ExistingTenantIdSha256 = TenantIdSha256,
            @ExistingPrincipalIdSha256 = PrincipalIdSha256,
            @ExistingRequestHash = DecisionIdempotencyRequestHash
        FROM agent.AgentJobDecisionIdempotencyLedger WITH
            (UPDLOCK, HOLDLOCK, INDEX(PK_AgentJobDecisionIdempotencyLedger))
        WHERE DecisionIdempotencyKeyHash = @DecisionIdempotencyKeyHash;

        IF @ExistingJobId IS NOT NULL
        BEGIN
            SET @Disposition = CASE
                WHEN @ExistingJobId = @JobId AND
                     @ExistingTenantIdSha256 = @TenantIdSha256 AND
                     @ExistingPrincipalIdSha256 = @PrincipalIdSha256 AND
                     @ExistingRequestHash = @DecisionIdempotencyRequestHash
                    THEN 1
                ELSE 4
            END;
            COMMIT TRANSACTION;
            SELECT @Disposition AS Disposition;
            RETURN;
        END;

        SELECT
            @CurrentStatus = Status,
            @CurrentCancellationRequested = CancellationRequested,
            @CurrentLeaseOwner = LeaseOwner,
            @CurrentLeaseExpiresAt = LeaseExpiresAt,
            @CurrentDecisionKeyHash = DecisionIdempotencyKeyHash,
            @CurrentDecisionRequestHash = DecisionIdempotencyRequestHash,
            @CurrentPayload = Payload
        FROM agent.AgentJobs WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
        WHERE JobId = @JobId
          AND TenantIdSha256 = @TenantIdSha256
          AND PrincipalIdSha256 = @PrincipalIdSha256;

        IF @CurrentStatus IS NULL
        BEGIN
            COMMIT TRANSACTION;
            SELECT CAST(2 AS int) AS Disposition;
            RETURN;
        END;

        IF @CurrentStatus <> @AwaitingApprovalStatus OR
           @CurrentCancellationRequested <> 0 OR
           (@CurrentLeaseOwner IS NOT NULL AND @CurrentLeaseExpiresAt > @Now)
        BEGIN
            COMMIT TRANSACTION;
            SELECT CAST(3 AS int) AS Disposition;
            RETURN;
        END;

        SELECT @LedgerCount = COUNT(*)
        FROM agent.AgentJobDecisionIdempotencyLedger WITH
            (UPDLOCK, HOLDLOCK, INDEX(UX_AgentJobDecisionIdempotencyLedger_JobGeneration))
        WHERE JobId = @JobId;

        SELECT TOP (1)
            @LatestRetryGeneration = RetryGeneration,
            @LatestDecisionKeyHash = DecisionIdempotencyKeyHash,
            @LatestDecisionRequestHash = DecisionIdempotencyRequestHash,
            @LatestDecisionOperationId = DecisionOperationId
        FROM agent.AgentJobDecisionIdempotencyLedger WITH
            (UPDLOCK, HOLDLOCK, INDEX(UX_AgentJobDecisionIdempotencyLedger_JobGeneration))
        WHERE JobId = @JobId
        ORDER BY RetryGeneration DESC;

        DECLARE @CurrentHistory TABLE
        (
            RetryGeneration int NOT NULL PRIMARY KEY,
            DecisionIdempotencyKeyHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
            DecisionIdempotencyRequestHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
            DecisionOperationId uniqueidentifier NULL
        );
        INSERT INTO @CurrentHistory
            (RetryGeneration, DecisionIdempotencyKeyHash,
             DecisionIdempotencyRequestHash, DecisionOperationId)
        SELECT RetryGeneration, DecisionIdempotencyKeyHash,
               DecisionIdempotencyRequestHash, DecisionOperationId
        FROM OPENJSON(@CurrentPayload, N'$.result.approval.decisionIdempotencyHistory')
        WITH
        (
            RetryGeneration int N'$.retryGeneration',
            DecisionIdempotencyKeyHash char(64) N'$.keyHash',
            DecisionIdempotencyRequestHash char(64) N'$.requestHash',
            DecisionOperationId uniqueidentifier N'$.decisionOperationId'
        );

        IF @LedgerCount = 0
        BEGIN
            IF @CurrentDecisionKeyHash IS NOT NULL OR
               @CurrentDecisionRequestHash IS NOT NULL OR
               COALESCE(TRY_CONVERT(int,
                   JSON_VALUE(@CurrentPayload, N'$.result.approval.decisionRetryGeneration')), 0) <> 0 OR
               JSON_VALUE(@CurrentPayload, N'$.result.approval.decisionOperationId') IS NOT NULL OR
               EXISTS (SELECT 1 FROM @CurrentHistory)
            BEGIN
                COMMIT TRANSACTION;
                SELECT CAST(3 AS int) AS Disposition;
                RETURN;
            END;
        END
        ELSE
        BEGIN
            IF @LatestRetryGeneration IS NULL OR
               @LedgerCount <> @LatestRetryGeneration + 1 OR
               @LatestDecisionOperationId IS NULL OR
               @CurrentDecisionKeyHash <> @LatestDecisionKeyHash OR
               @CurrentDecisionRequestHash <> @LatestDecisionRequestHash OR
               TRY_CONVERT(int,
                   JSON_VALUE(@CurrentPayload, N'$.result.approval.decisionRetryGeneration')) <>
                       @LatestRetryGeneration + 1 OR
               JSON_VALUE(@CurrentPayload, N'$.result.approval.decisionOperationId') IS NOT NULL OR
               (SELECT COUNT(*) FROM @CurrentHistory) <> @LedgerCount OR
               EXISTS
               (
                   SELECT 1
                   FROM agent.AgentJobDecisionIdempotencyLedger AS ledger
                   LEFT JOIN @CurrentHistory AS history
                     ON history.RetryGeneration = ledger.RetryGeneration
                    AND history.DecisionIdempotencyKeyHash = ledger.DecisionIdempotencyKeyHash
                    AND history.DecisionIdempotencyRequestHash = ledger.DecisionIdempotencyRequestHash
                    AND history.DecisionOperationId = ledger.DecisionOperationId
                   WHERE ledger.JobId = @JobId
                     AND history.RetryGeneration IS NULL
               ) OR
               EXISTS
               (
                   SELECT 1
                   FROM agent.AgentJobDecisionIdempotencyLedger
                   WHERE JobId = @JobId
                     AND DecisionOperationId IS NULL
               )
            BEGIN
                COMMIT TRANSACTION;
                SELECT CAST(3 AS int) AS Disposition;
                RETURN;
            END;
        END;

        IF @Status IS NULL OR @Payload IS NULL OR @CancellationRequested IS NULL OR
           @DecisionRetryGeneration IS NULL OR @DecisionRetryGeneration < 0 OR
           @DecisionOperationId IS NULL OR
           @DecisionOperationId = '00000000-0000-0000-0000-000000000000' OR
           @Status NOT IN (@ApprovalIntegratingStatus, @RejectingStatus) OR
           ISJSON(@Payload) <> 1 OR
           TRY_CONVERT(int,
               JSON_VALUE(@Payload, N'$.result.approval.decisionRetryGeneration')) <>
                   @DecisionRetryGeneration OR
           TRY_CONVERT(uniqueidentifier,
               JSON_VALUE(@Payload, N'$.result.approval.decisionOperationId')) <>
                   @DecisionOperationId OR
           @DecisionRetryGeneration <> @LedgerCount
            THROW 51312, 'An agent job decision requires the next complete durable retry generation.', 1;

        DECLARE @CandidateHistory TABLE
        (
            RetryGeneration int NOT NULL PRIMARY KEY,
            DecisionIdempotencyKeyHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
            DecisionIdempotencyRequestHash char(64) COLLATE Latin1_General_100_BIN2 NULL,
            DecisionOperationId uniqueidentifier NULL
        );
        INSERT INTO @CandidateHistory
            (RetryGeneration, DecisionIdempotencyKeyHash,
             DecisionIdempotencyRequestHash, DecisionOperationId)
        SELECT RetryGeneration, DecisionIdempotencyKeyHash,
               DecisionIdempotencyRequestHash, DecisionOperationId
        FROM OPENJSON(@Payload, N'$.result.approval.decisionIdempotencyHistory')
        WITH
        (
            RetryGeneration int N'$.retryGeneration',
            DecisionIdempotencyKeyHash char(64) N'$.keyHash',
            DecisionIdempotencyRequestHash char(64) N'$.requestHash',
            DecisionOperationId uniqueidentifier N'$.decisionOperationId'
        );

        IF (SELECT COUNT(*) FROM @CandidateHistory) <> @DecisionRetryGeneration + 1 OR
           EXISTS
           (
               SELECT 1
               FROM @CandidateHistory
               WHERE RetryGeneration < 0 OR
                     RetryGeneration > @DecisionRetryGeneration OR
                     LEN(DecisionIdempotencyKeyHash) <> 64 OR
                     DecisionIdempotencyKeyHash LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
                     LEN(DecisionIdempotencyRequestHash) <> 64 OR
                     DecisionIdempotencyRequestHash LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
                     DecisionOperationId IS NULL OR
                     DecisionOperationId = '00000000-0000-0000-0000-000000000000'
           ) OR
           NOT EXISTS
           (
               SELECT 1
               FROM @CandidateHistory
               WHERE RetryGeneration = @DecisionRetryGeneration
                 AND DecisionIdempotencyKeyHash = @DecisionIdempotencyKeyHash
                 AND DecisionIdempotencyRequestHash = @DecisionIdempotencyRequestHash
                 AND DecisionOperationId = @DecisionOperationId
           ) OR
           EXISTS
           (
               SELECT 1
               FROM agent.AgentJobDecisionIdempotencyLedger AS ledger
               LEFT JOIN @CandidateHistory AS history
                 ON history.RetryGeneration = ledger.RetryGeneration
                AND history.DecisionIdempotencyKeyHash = ledger.DecisionIdempotencyKeyHash
                AND history.DecisionIdempotencyRequestHash = ledger.DecisionIdempotencyRequestHash
                AND history.DecisionOperationId = ledger.DecisionOperationId
               WHERE ledger.JobId = @JobId
                 AND history.RetryGeneration IS NULL
           ) OR
           EXISTS
           (
               SELECT 1
               FROM @CandidateHistory AS history
               LEFT JOIN agent.AgentJobDecisionIdempotencyLedger AS ledger
                 ON ledger.JobId = @JobId
                AND ledger.RetryGeneration = history.RetryGeneration
                AND ledger.DecisionIdempotencyKeyHash = history.DecisionIdempotencyKeyHash
                AND ledger.DecisionIdempotencyRequestHash = history.DecisionIdempotencyRequestHash
                AND ledger.DecisionOperationId = history.DecisionOperationId
               WHERE history.RetryGeneration < @DecisionRetryGeneration
                 AND ledger.JobId IS NULL
           )
            THROW 51312, 'The prepared decision payload does not extend the durable idempotency ledger exactly once.', 1;

        UPDATE agent.AgentJobs
        SET Status = @Status,
            Payload = @Payload,
            UpdatedAt = @Now,
            CancellationRequested = @CancellationRequested,
            NextAttemptAt = @NextAttemptAt,
            LeaseOwner = NULL,
            LeaseExpiresAt = NULL,
            DecisionIdempotencyKeyHash = @DecisionIdempotencyKeyHash,
            DecisionIdempotencyRequestHash = @DecisionIdempotencyRequestHash
        WHERE JobId = @JobId
          AND TenantIdSha256 = @TenantIdSha256
          AND PrincipalIdSha256 = @PrincipalIdSha256
          AND Status = @AwaitingApprovalStatus
          AND CancellationRequested = 0
          AND (LeaseOwner IS NULL OR LeaseExpiresAt <= @Now)
          AND
          (
              (@LedgerCount = 0 AND
               DecisionIdempotencyKeyHash IS NULL AND
               DecisionIdempotencyRequestHash IS NULL) OR
              (@LedgerCount > 0 AND
               DecisionIdempotencyKeyHash = @LatestDecisionKeyHash AND
               DecisionIdempotencyRequestHash = @LatestDecisionRequestHash)
          );

        IF @@ROWCOUNT <> 1
            THROW 51313, 'Agent job decision submission lost its locked compare-and-set.', 1;

        INSERT INTO agent.AgentJobDecisionIdempotencyLedger
        (
            DecisionIdempotencyKeyHash, JobId, TenantIdSha256, PrincipalIdSha256,
            DecisionIdempotencyRequestHash, RetryGeneration, DecisionOperationId, CreatedAt
        )
        VALUES
        (
            @DecisionIdempotencyKeyHash, @JobId, @TenantIdSha256, @PrincipalIdSha256,
            @DecisionIdempotencyRequestHash, @DecisionRetryGeneration, @DecisionOperationId, @Now
        );

        COMMIT TRANSACTION;
        SELECT CAST(0 AS int) AS Disposition;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO

CREATE OR ALTER PROCEDURE agent.RequestAgentJobCancellation
    @JobId uniqueidentifier,
    @TenantIdSha256 char(64),
    @PrincipalIdSha256 char(64),
    @IdempotencyKeySha256 char(64) = NULL,
    @RequestSha256 char(64) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @JobId IS NULL
       OR @JobId = '00000000-0000-0000-0000-000000000000'
       OR @TenantIdSha256 IS NULL
       OR LEN(@TenantIdSha256) <> 64
       OR @TenantIdSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
       OR @PrincipalIdSha256 IS NULL
       OR LEN(@PrincipalIdSha256) <> 64
       OR @PrincipalIdSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
       OR (@IdempotencyKeySha256 IS NULL AND @RequestSha256 IS NOT NULL)
       OR (@IdempotencyKeySha256 IS NOT NULL AND @RequestSha256 IS NULL)
       OR (@IdempotencyKeySha256 IS NOT NULL AND
           (
               LEN(@IdempotencyKeySha256) <> 64
               OR @IdempotencyKeySha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
               OR LEN(@RequestSha256) <> 64
               OR @RequestSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
           ))
        THROW 51270, 'Agent job cancellation input is invalid.', 1;

    BEGIN TRY
        SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
        BEGIN TRANSACTION;

        DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
        DECLARE @JobFound bit = 0;
        DECLARE @JobStatus tinyint;
        DECLARE @JobPayload nvarchar(max);
        DECLARE @JobUpdatedAt datetimeoffset(7);
        DECLARE @JobCancellationRequested bit;
        DECLARE @JobLeaseOwner nvarchar(200);
        DECLARE @JobLeaseExpiresAt datetimeoffset(7);
        DECLARE @JobFencingToken bigint;
        DECLARE @HasIdempotency bit = CASE WHEN @IdempotencyKeySha256 IS NULL THEN 0 ELSE 1 END;
        DECLARE @IdempotencyReplay bit = 0;
        DECLARE @LedgerFound bit = 0;
        DECLARE @LedgerStoredKeySha256 char(64);
        DECLARE @LedgerStoredRequestSha256 char(64);
        DECLARE @LedgerStoredJobId uniqueidentifier;
        DECLARE @LedgerSchemaVersion smallint;
        DECLARE @LedgerInitialDisposition tinyint;
        DECLARE @LedgerCancellationRequestId uniqueidentifier;
        DECLARE @LedgerCreatedAt datetimeoffset(7);
        DECLARE @LedgerRecordFingerprintSha256 char(64);
        DECLARE @LedgerCanonical nvarchar(max);
        DECLARE @ExpectedLedgerRecordFingerprintSha256 char(64);
        DECLARE @LedgerInitialDispositionToPersist tinyint;
        DECLARE @LedgerCancellationRequestIdToPersist uniqueidentifier;
        DECLARE @ResultAccepted bit;
        DECLARE @ResultDisposition tinyint;
        DECLARE @ResultRequestId uniqueidentifier;
        DECLARE @ResultJobStatus tinyint;
        DECLARE @ResultJobUpdatedAt datetimeoffset(7);
        DECLARE @AcceptedThisCall bit = 0;

        /* Stable ownership root: every cancellation/decision/expiry transition locks the Job first. */
        SELECT
            @JobFound = 1,
            @JobStatus = job.Status,
            @JobPayload = job.Payload,
            @JobUpdatedAt = job.UpdatedAt,
            @JobCancellationRequested = job.CancellationRequested,
            @JobLeaseOwner = job.LeaseOwner,
            @JobLeaseExpiresAt = job.LeaseExpiresAt,
            @JobFencingToken = job.FencingToken
        FROM agent.AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)
        WHERE job.JobId = @JobId
          AND job.TenantIdSha256 = @TenantIdSha256
          AND job.PrincipalIdSha256 = @PrincipalIdSha256;

        /* Job-first lock order prevents cancellation/decision races from crossing ownership roots. */
        IF @HasIdempotency = 1
        BEGIN
            SELECT
                @LedgerFound = 1,
                @LedgerStoredKeySha256 = ledger.IdempotencyKeySha256,
                @LedgerStoredRequestSha256 = ledger.RequestSha256,
                @LedgerStoredJobId = ledger.JobId,
                @LedgerSchemaVersion = ledger.SchemaVersion,
                @LedgerInitialDisposition = ledger.InitialDisposition,
                @LedgerCancellationRequestId = ledger.CancellationRequestId,
                @LedgerCreatedAt = ledger.CreatedAt,
                @LedgerRecordFingerprintSha256 = ledger.RecordFingerprintSha256
            FROM agent.AgentJobCancellationIdempotency AS ledger WITH (UPDLOCK, HOLDLOCK)
            WHERE ledger.IdempotencyKeySha256 = @IdempotencyKeySha256;

            IF @LedgerFound = 1
            BEGIN
                SET @LedgerCanonical =
                (
                    SELECT
                        @LedgerSchemaVersion AS [schemaVersion],
                        @LedgerStoredKeySha256 AS [idempotencyKeySha256],
                        @LedgerStoredRequestSha256 AS [requestSha256],
                        LOWER(CONVERT(nvarchar(36), @LedgerStoredJobId)) AS [jobId],
                        @LedgerInitialDisposition AS [initialDisposition],
                        CASE WHEN @LedgerCancellationRequestId IS NULL THEN NULL
                             ELSE LOWER(CONVERT(nvarchar(36), @LedgerCancellationRequestId)) END
                            AS [cancellationRequestId],
                        @LedgerCreatedAt AS [createdAt]
                    FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES
                );
                SET @ExpectedLedgerRecordFingerprintSha256 = LOWER(CONVERT
                (
                    char(64),
                    HASHBYTES('SHA2_256', CONVERT(varbinary(max), @LedgerCanonical)),
                    2
                ));

                IF @LedgerStoredKeySha256 IS NULL
                   OR LEN(@LedgerStoredKeySha256) <> 64
                   OR @LedgerStoredKeySha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                   OR @LedgerStoredRequestSha256 IS NULL
                   OR LEN(@LedgerStoredRequestSha256) <> 64
                   OR @LedgerStoredRequestSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                   OR @LedgerStoredJobId IS NULL
                   OR @LedgerStoredJobId = '00000000-0000-0000-0000-000000000000'
                   OR @LedgerSchemaVersion <> 1
                   OR @LedgerInitialDisposition NOT IN (0, 2, 3)
                   OR (@LedgerInitialDisposition = 0 AND
                       (@LedgerCancellationRequestId IS NULL OR
                        @LedgerCancellationRequestId = '00000000-0000-0000-0000-000000000000'))
                   OR (@LedgerInitialDisposition = 2 AND @LedgerCancellationRequestId IS NOT NULL)
                   OR (@LedgerInitialDisposition = 3 AND
                       @LedgerCancellationRequestId = '00000000-0000-0000-0000-000000000000')
                   OR @LedgerCreatedAt IS NULL
                   OR @LedgerRecordFingerprintSha256 IS NULL
                   OR LEN(@LedgerRecordFingerprintSha256) <> 64
                   OR @LedgerRecordFingerprintSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                   OR @LedgerRecordFingerprintSha256 COLLATE Latin1_General_100_BIN2 <>
                        @ExpectedLedgerRecordFingerprintSha256 COLLATE Latin1_General_100_BIN2
                    THROW 51281, 'Agent job cancellation idempotency ledger is invalid or corrupted.', 1;

                IF @LedgerStoredJobId <> @JobId
                   OR @LedgerStoredRequestSha256 COLLATE Latin1_General_100_BIN2 <>
                        @RequestSha256 COLLATE Latin1_General_100_BIN2
                    THROW 51280, 'Idempotency key is already bound to a different cancellation request.', 1;

                SET @IdempotencyReplay = 1;
            END;
        END;

        IF @JobFound = 0
        BEGIN
            SET @ResultAccepted = 0;
            SET @ResultDisposition = CASE WHEN @IdempotencyReplay = 1 THEN 1 ELSE 2 END;
            SET @ResultRequestId = CASE WHEN @IdempotencyReplay = 1
                                        THEN @LedgerCancellationRequestId ELSE NULL END;
            SET @ResultJobStatus = NULL;
            SET @ResultJobUpdatedAt = NULL;
            IF @HasIdempotency = 1 AND @LedgerFound = 0
            BEGIN
                SET @LedgerInitialDispositionToPersist = 2;
                SET @LedgerCancellationRequestIdToPersist = NULL;
            END;
            GOTO FinalizeCancellation;
        END;

        IF @JobStatus NOT IN (0, 1, 2, 3, 4, 5, 6, 7)
            THROW 51271, 'Agent job cancellation found an invalid durable job status.', 1;

        DECLARE @PayloadStatus nvarchar(64) = JSON_VALUE(@JobPayload, N'$.status');
        DECLARE @PayloadRunStatus nvarchar(64) = JSON_VALUE(@JobPayload, N'$.runStatus');
        DECLARE @PayloadWaitKind nvarchar(64) = JSON_VALUE(@JobPayload, N'$.waitState.kind');
        DECLARE @PayloadAttempt int = TRY_CONVERT(int, JSON_VALUE(@JobPayload, N'$.attempt'));

        IF ISJSON(@JobPayload) <> 1
           OR TRY_CONVERT(uniqueidentifier, JSON_VALUE(@JobPayload, N'$.jobId')) <> @JobId
           OR @PayloadAttempt IS NULL
           OR @PayloadAttempt <= 0
            THROW 51271, 'Agent job cancellation found an invalid durable payload identity.', 1;

        /* A replay of a previously durable NotFound result never mutates a later row with the same id. */
        IF @IdempotencyReplay = 1 AND @LedgerInitialDisposition = 2
        BEGIN
            SET @ResultAccepted = 0;
            SET @ResultDisposition = 1;
            SET @ResultRequestId = NULL;
            SET @ResultJobStatus = @JobStatus;
            SET @ResultJobUpdatedAt = @JobUpdatedAt;
            GOTO FinalizeCancellation;
        END;

        /*
           Approval integration and rejection own externally visible Git/workspace side effects. A
           cancellation request must not pretend to win once either durable decision intent exists.
           Validate the authoritative decision snapshot first, then return an explicit conflict.
        */
        IF @JobStatus IN (6, 7)
        BEGIN
            DECLARE @ExpectedDecisionStatus nvarchar(64) = CASE @JobStatus
                WHEN 6 THEN N'ApprovalIntegrating'
                WHEN 7 THEN N'Rejecting'
            END;
            DECLARE @DecisionOperationId uniqueidentifier =
                TRY_CONVERT(uniqueidentifier, JSON_VALUE(@JobPayload, N'$.result.approval.decisionOperationId'));
            DECLARE @DecisionStartedAt datetimeoffset(7) =
                TRY_CONVERT(datetimeoffset(7), JSON_VALUE(@JobPayload, N'$.result.approval.decisionStartedAt'));
            DECLARE @DecisionLastEventSequence bigint =
                TRY_CONVERT(bigint, JSON_VALUE(@JobPayload, N'$.lastEventSequence'));
            DECLARE @DecisionEventFound bit = 0;
            DECLARE @DecisionEventSequence bigint;
            DECLARE @DecisionEventPayload nvarchar(max);

            /* Keep the global Job -> cancellation receipt -> event lock order. */
            SELECT TOP (1)
                @DecisionEventFound = 1,
                @DecisionEventSequence = jobEvent.Sequence,
                @DecisionEventPayload = jobEvent.Payload
            FROM agent.AgentJobEvents AS jobEvent WITH (UPDLOCK, HOLDLOCK)
            WHERE jobEvent.JobId = @JobId
            ORDER BY jobEvent.Sequence DESC;

            IF @PayloadStatus IS NULL
               OR @PayloadRunStatus IS NULL
               OR @PayloadStatus COLLATE Latin1_General_100_BIN2 <>
                    @ExpectedDecisionStatus COLLATE Latin1_General_100_BIN2
               OR @PayloadRunStatus COLLATE Latin1_General_100_BIN2 <> N'Integrating'
               OR @JobCancellationRequested <> 0
               OR LOWER(COALESCE(JSON_VALUE(@JobPayload, N'$.cancellationRequested'), N'')) <> N'false'
               OR JSON_QUERY(@JobPayload, N'$.waitState') IS NOT NULL
               OR JSON_VALUE(@JobPayload, N'$.completedAt') IS NOT NULL
               OR JSON_VALUE(@JobPayload, N'$.failureReason') IS NOT NULL
               OR JSON_QUERY(@JobPayload, N'$.result') IS NULL
               OR JSON_QUERY(@JobPayload, N'$.result.approval') IS NULL
               OR @DecisionOperationId IS NULL
               OR @DecisionOperationId = '00000000-0000-0000-0000-000000000000'
               OR @DecisionStartedAt IS NULL
               OR @DecisionLastEventSequence IS NULL
               OR @DecisionLastEventSequence <= 0
               OR @DecisionEventFound = 0
               OR @DecisionEventSequence <> @DecisionLastEventSequence
               OR ISJSON(@DecisionEventPayload) <> 1
               OR TRY_CONVERT(bigint, JSON_VALUE(@DecisionEventPayload, N'$.sequence')) <> @DecisionEventSequence
               OR TRY_CONVERT(uniqueidentifier, JSON_VALUE(@DecisionEventPayload, N'$.jobId')) <> @JobId
               OR (@JobLeaseOwner IS NULL AND @JobLeaseExpiresAt IS NOT NULL)
               OR (@JobLeaseOwner IS NOT NULL AND @JobLeaseExpiresAt IS NULL)
                THROW 51279, 'Active agent job decision cancellation conflict found a corrupted durable snapshot or event timeline.', 1;

            THROW 51278, 'Agent job cancellation conflicts with an active approval decision.', 1;
        END;

        /*
           A terminal cancellation replay is not a generic no-op. Validate the authoritative
           snapshot and its final immutable event before returning Accepted=0 so a stale API cache
           cannot hide durable corruption. Cancelled jobs with CancellationRequested=1 continue
           through the stricter request-receipt replay below.
        */
        IF @JobStatus IN (3, 4)
           OR (@JobStatus = 5 AND @JobCancellationRequested = 0)
        BEGIN
            DECLARE @ExpectedTerminalStatus nvarchar(64) = CASE @JobStatus
                WHEN 3 THEN N'Succeeded'
                WHEN 4 THEN N'Failed'
                WHEN 5 THEN N'Cancelled'
            END;
            DECLARE @TerminalCompletedAt datetimeoffset(7) =
                TRY_CONVERT(datetimeoffset(7), JSON_VALUE(@JobPayload, N'$.completedAt'));
            DECLARE @TerminalResultCompletedAt datetimeoffset(7) =
                TRY_CONVERT(datetimeoffset(7), JSON_VALUE(@JobPayload, N'$.result.completedAt'));
            DECLARE @TerminalResultStatus nvarchar(64) =
                JSON_VALUE(@JobPayload, N'$.result.status');
            DECLARE @TerminalFailureReason nvarchar(max) =
                JSON_VALUE(@JobPayload, N'$.failureReason');
            DECLARE @TerminalResultFailureReason nvarchar(max) =
                JSON_VALUE(@JobPayload, N'$.result.failureReason');
            DECLARE @TerminalCurrentMessage nvarchar(max) =
                JSON_VALUE(@JobPayload, N'$.currentMessage');
            DECLARE @UnexpectedTerminalCancellationRequestCount int;

            /* Preserve the global Job -> cancellation receipt -> event lock order. */
            SELECT @UnexpectedTerminalCancellationRequestCount = COUNT(*)
            FROM agent.AgentJobCancellationRequests WITH (UPDLOCK, HOLDLOCK)
            WHERE JobId = @JobId;

            DECLARE @TerminalEventFound bit = 0;
            DECLARE @TerminalEventSequence bigint;
            DECLARE @TerminalEventPayload nvarchar(max);
            DECLARE @TerminalEventCreatedAt datetimeoffset(7);
            SELECT TOP (1)
                @TerminalEventFound = 1,
                @TerminalEventSequence = event.Sequence,
                @TerminalEventPayload = event.Payload,
                @TerminalEventCreatedAt = event.CreatedAt
            FROM agent.AgentJobEvents AS event WITH (UPDLOCK, HOLDLOCK)
            WHERE event.JobId = @JobId
            ORDER BY event.Sequence DESC;

            DECLARE @PayloadTerminalEventSequence bigint =
                TRY_CONVERT(bigint, JSON_VALUE(@JobPayload, N'$.lastEventSequence'));
            DECLARE @TerminalEventType nvarchar(128) =
                JSON_VALUE(@TerminalEventPayload, N'$.progress.eventType');
            DECLARE @TerminalEventRunStatus nvarchar(64) =
                JSON_VALUE(@TerminalEventPayload, N'$.progress.status');
            DECLARE @TerminalEventTimestamp datetimeoffset(7) =
                TRY_CONVERT(datetimeoffset(7), JSON_VALUE(@TerminalEventPayload, N'$.progress.timestamp'));

            IF @JobLeaseOwner IS NOT NULL
               OR @JobLeaseExpiresAt IS NOT NULL
               OR @JobCancellationRequested <> 0
               OR @PayloadStatus IS NULL
               OR @PayloadRunStatus IS NULL
               OR @TerminalResultStatus IS NULL
               OR LOWER(COALESCE(JSON_VALUE(@JobPayload, N'$.cancellationRequested'), N'')) <> N'false'
               OR @PayloadStatus COLLATE Latin1_General_100_BIN2 <>
                    @ExpectedTerminalStatus COLLATE Latin1_General_100_BIN2
               OR JSON_QUERY(@JobPayload, N'$.waitState') IS NOT NULL
               OR @TerminalCompletedAt IS NULL
               OR JSON_QUERY(@JobPayload, N'$.result') IS NULL
               OR @TerminalResultCompletedAt IS NULL
               OR @TerminalResultCompletedAt <> @TerminalCompletedAt
               OR @TerminalResultStatus COLLATE Latin1_General_100_BIN2 <>
                    @PayloadRunStatus COLLATE Latin1_General_100_BIN2
               OR NULLIF(@TerminalCurrentMessage, N'') IS NULL
               OR @UnexpectedTerminalCancellationRequestCount <> 0
               OR @TerminalEventFound <> 1
               OR @TerminalEventSequence IS NULL
               OR @TerminalEventSequence <= 0
               OR @PayloadTerminalEventSequence <> @TerminalEventSequence
               OR @TerminalEventPayload IS NULL
               OR ISJSON(@TerminalEventPayload) <> 1
               OR TRY_CONVERT(bigint, JSON_VALUE(@TerminalEventPayload, N'$.sequence')) <> @TerminalEventSequence
               OR TRY_CONVERT(uniqueidentifier, JSON_VALUE(@TerminalEventPayload, N'$.jobId')) <> @JobId
               OR @TerminalEventType IS NULL
               OR @TerminalEventRunStatus IS NULL
               OR @TerminalEventRunStatus COLLATE Latin1_General_100_BIN2 <>
                    @PayloadRunStatus COLLATE Latin1_General_100_BIN2
               OR @TerminalEventTimestamp IS NULL
               OR @TerminalEventTimestamp <> @TerminalEventCreatedAt
               OR @TerminalEventCreatedAt < @TerminalCompletedAt
               OR JSON_VALUE(@TerminalEventPayload, N'$.progress.message') IS NULL
               OR JSON_VALUE(@TerminalEventPayload, N'$.progress.message') COLLATE Latin1_General_100_BIN2 <>
                    @TerminalCurrentMessage COLLATE Latin1_General_100_BIN2
                THROW 51277, 'Terminal agent job cancellation replay found a corrupted durable snapshot or event timeline.', 1;

            IF @JobStatus = 3
               AND
               (
                   @PayloadRunStatus COLLATE Latin1_General_100_BIN2 <> N'Succeeded'
                   OR @TerminalFailureReason IS NOT NULL
                   OR @TerminalResultFailureReason IS NOT NULL
                   OR @TerminalEventType COLLATE Latin1_General_100_BIN2 NOT IN
                        (N'job.completed', N'approval.approved', N'job.run-attempt-reconciled')
               )
                THROW 51277, 'Succeeded agent job cancellation replay found an invalid terminal shape.', 1;

            IF @JobStatus = 4
               AND
               (
                   @PayloadRunStatus COLLATE Latin1_General_100_BIN2 NOT IN
                        (N'Failed', N'TimedOut', N'MaxIterationsExceeded')
                   OR NULLIF(@TerminalFailureReason, N'') IS NULL
                   OR NULLIF(@TerminalResultFailureReason, N'') IS NULL
                   OR @TerminalResultFailureReason COLLATE Latin1_General_100_BIN2 <>
                        @TerminalFailureReason COLLATE Latin1_General_100_BIN2
                   OR @TerminalEventType COLLATE Latin1_General_100_BIN2 NOT IN
                        (
                            N'job.completed', N'job.failed', N'job.manual-recovery-required',
                            N'approval.manual-recovery-required', N'job.run-attempt-reconciled'
                        )
               )
                THROW 51277, 'Failed agent job cancellation replay found an invalid terminal shape.', 1;

            IF @JobStatus = 5
               AND
               (
                   @PayloadRunStatus COLLATE Latin1_General_100_BIN2 <> N'Cancelled'
                   OR NULLIF(@TerminalFailureReason, N'') IS NULL
                   OR NULLIF(@TerminalResultFailureReason, N'') IS NULL
                   OR @TerminalResultFailureReason COLLATE Latin1_General_100_BIN2 <>
                        @TerminalFailureReason COLLATE Latin1_General_100_BIN2
                   OR @TerminalEventType COLLATE Latin1_General_100_BIN2 NOT IN
                        (N'job.completed', N'approval.rejected', N'job.run-attempt-reconciled')
               )
                THROW 51277, 'Cancelled agent job replay without a cancellation request found an invalid terminal shape.', 1;

            IF @IdempotencyReplay = 1 AND @LedgerCancellationRequestId IS NOT NULL
                THROW 51281, 'Terminal cancellation idempotency replay has an unexpected request receipt binding.', 1;

            SET @ResultAccepted = 0;
            SET @ResultDisposition = CASE WHEN @IdempotencyReplay = 1 THEN 1 ELSE 3 END;
            SET @ResultRequestId = CASE WHEN @IdempotencyReplay = 1
                                        THEN @LedgerCancellationRequestId ELSE NULL END;
            SET @ResultJobStatus = @JobStatus;
            SET @ResultJobUpdatedAt = @JobUpdatedAt;
            IF @HasIdempotency = 1 AND @LedgerFound = 0
            BEGIN
                SET @LedgerInitialDispositionToPersist = 3;
                SET @LedgerCancellationRequestIdToPersist = NULL;
            END;
            GOTO FinalizeCancellation;
        END;

        DECLARE @ApprovalId uniqueidentifier;
        DECLARE @ApprovalRunId uniqueidentifier;
        DECLARE @ApprovalRunAttemptId uniqueidentifier;
        DECLARE @ApprovalNodeExecutionId uniqueidentifier;
        DECLARE @ApprovalOperationId uniqueidentifier;
        DECLARE @ApprovalAttemptNo int;
        DECLARE @ApprovalStatus tinyint;
        DECLARE @ApprovalRequestedAt datetimeoffset(7);
        DECLARE @ApprovalExpiresAt datetimeoffset(7);
        DECLARE @ApprovalUpdatedAt datetimeoffset(7);
        DECLARE @ApprovalDecisionAt datetimeoffset(7);
        DECLARE @ApprovalDecisionActor nvarchar(256);
        DECLARE @ApprovalDecisionReason nvarchar(128);
        DECLARE @ApprovalDecisionTicketHash char(64);
        DECLARE @ApprovalDecisionIdempotencyKeyHash char(64);
        DECLARE @ApprovalConsumedAt datetimeoffset(7);
        DECLARE @ApprovalConsumedLeaseOwner nvarchar(200);
        DECLARE @ApprovalConsumedFencingToken bigint;
        DECLARE @ApprovalConsumedDispatchCount int;
        DECLARE @ApprovalRequestReasonCode nvarchar(128);
        DECLARE @OperationStatus tinyint;
        DECLARE @OperationDispatchCount int;
        DECLARE @OperationActionType nvarchar(128);
        DECLARE @PendingApprovalCount int = 0;
        DECLARE @CancelledApprovalCount int = 0;

        DECLARE @CancellationRequestCount int = 0;
        DECLARE @CancellationRequestId uniqueidentifier;
        DECLARE @CancellationRequestSchemaVersion smallint;
        DECLARE @CancellationRequestFromStatus tinyint;
        DECLARE @CancellationRequestReasonCode nvarchar(128);
        DECLARE @CancellationRequestActor nvarchar(256);
        DECLARE @CancellationRequestRequestedAt datetimeoffset(7);
        DECLARE @CancellationRequestJobUpdatedAtBefore datetimeoffset(7);
        DECLARE @CancellationRequestLeaseOwner nvarchar(200);
        DECLARE @CancellationRequestFencingToken bigint;
        DECLARE @CancellationRequestFingerprintSha256 char(64);
        DECLARE @CancellationRequestCanonical nvarchar(max);
        DECLARE @ExpectedCancellationRequestFingerprintSha256 char(64);

        IF @JobCancellationRequested = 1 AND @JobStatus IN (1, 5)
        BEGIN
            SELECT @CancellationRequestCount = COUNT(*)
            FROM agent.AgentJobCancellationRequests WITH (UPDLOCK, HOLDLOCK)
            WHERE JobId = @JobId;

            IF @CancellationRequestCount <> 1
                THROW 51274, 'Cancellation-requested agent job is missing its immutable request receipt.', 1;

            SELECT
                @CancellationRequestId = RequestId,
                @CancellationRequestSchemaVersion = SchemaVersion,
                @CancellationRequestFromStatus = FromStatus,
                @CancellationRequestReasonCode = ReasonCode,
                @CancellationRequestActor = Actor,
                @CancellationRequestRequestedAt = RequestedAt,
                @CancellationRequestJobUpdatedAtBefore = JobUpdatedAtBefore,
                @CancellationRequestLeaseOwner = LeaseOwner,
                @CancellationRequestFencingToken = FencingToken,
                @CancellationRequestFingerprintSha256 = RequestFingerprintSha256
            FROM agent.AgentJobCancellationRequests WITH (UPDLOCK, HOLDLOCK)
            WHERE JobId = @JobId;

            SET @CancellationRequestCanonical =
            (
                SELECT
                    @CancellationRequestSchemaVersion AS [schemaVersion],
                    LOWER(CONVERT(nvarchar(36), @CancellationRequestId)) AS [requestId],
                    LOWER(CONVERT(nvarchar(36), @JobId)) AS [jobId],
                    @CancellationRequestFromStatus AS [fromStatus],
                    @CancellationRequestReasonCode AS [reasonCode],
                    @CancellationRequestActor AS [actor],
                    @CancellationRequestRequestedAt AS [requestedAt],
                    @CancellationRequestJobUpdatedAtBefore AS [jobUpdatedAtBefore],
                    @CancellationRequestLeaseOwner AS [leaseOwner],
                    @CancellationRequestFencingToken AS [fencingToken]
                FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES
            );
            SET @ExpectedCancellationRequestFingerprintSha256 = LOWER(CONVERT
            (
                char(64),
                HASHBYTES('SHA2_256', CONVERT(varbinary(max), @CancellationRequestCanonical)),
                2
            ));

            IF @CancellationRequestId IS NULL
               OR @CancellationRequestId = '00000000-0000-0000-0000-000000000000'
               OR @CancellationRequestSchemaVersion <> 1
               OR @CancellationRequestFromStatus NOT IN (0, 1, 2)
               OR (@JobStatus = 1 AND @CancellationRequestFromStatus <> 1)
               OR @CancellationRequestReasonCode COLLATE Latin1_General_100_BIN2 <> N'job.cancellation-requested'
               OR @CancellationRequestActor COLLATE Latin1_General_100_BIN2 <> N'system'
               OR @CancellationRequestRequestedAt <= @CancellationRequestJobUpdatedAtBefore
               OR @CancellationRequestRequestedAt > @JobUpdatedAt
               OR @CancellationRequestFencingToken < 0
               OR (@CancellationRequestFromStatus <> 1 AND @CancellationRequestLeaseOwner IS NOT NULL)
               OR @CancellationRequestFingerprintSha256 COLLATE Latin1_General_100_BIN2 <>
                    @ExpectedCancellationRequestFingerprintSha256 COLLATE Latin1_General_100_BIN2
                THROW 51274, 'Agent job cancellation request receipt is invalid or corrupted.', 1;
            IF @IdempotencyReplay = 1
               AND
               (
                   @LedgerCancellationRequestId IS NULL
                   OR @LedgerCancellationRequestId <> @CancellationRequestId
               )
                THROW 51281, 'Cancellation idempotency replay does not match the immutable request receipt.', 1;
        END;

        IF @JobStatus = 5
        BEGIN
            SELECT
                @PendingApprovalCount = COALESCE(SUM(CASE WHEN approval.Status = 0 THEN 1 ELSE 0 END), 0),
                @CancelledApprovalCount = COALESCE(SUM(CASE WHEN approval.Status = 5 THEN 1 ELSE 0 END), 0)
            FROM agent.AgentCommandApprovalRequests AS approval WITH (UPDLOCK, HOLDLOCK)
            WHERE approval.JobId = @JobId;

            IF @PendingApprovalCount <> 0 OR @CancelledApprovalCount > 1
                THROW 51272, 'Cancelled agent job has an invalid command-approval ownership state.', 1;

            IF @CancelledApprovalCount = 1
            BEGIN
                DECLARE @CancelledChains TABLE
                (
                    ApprovalId uniqueidentifier NOT NULL,
                    RunId uniqueidentifier NOT NULL,
                    RunAttemptId uniqueidentifier NOT NULL,
                    NodeExecutionId uniqueidentifier NOT NULL,
                    OperationId uniqueidentifier NOT NULL,
                    AttemptNo int NOT NULL,
                    ApprovalStatus tinyint NOT NULL,
                    RequestedAt datetimeoffset(7) NOT NULL,
                    ExpiresAt datetimeoffset(7) NOT NULL,
                    UpdatedAt datetimeoffset(7) NOT NULL,
                    DecisionAt datetimeoffset(7) NULL,
                    DecisionActor nvarchar(256) NULL,
                    DecisionReasonCode nvarchar(128) NULL,
                    DecisionTicketHash char(64) NULL,
                    DecisionIdempotencyKeyHash char(64) NULL,
                    ConsumedAt datetimeoffset(7) NULL,
                    ConsumedLeaseOwner nvarchar(200) NULL,
                    ConsumedFencingToken bigint NULL,
                    ConsumedDispatchCount int NULL,
                    RequestReasonCode nvarchar(128) NOT NULL,
                    OperationStatus tinyint NOT NULL,
                    OperationDispatchCount int NOT NULL,
                    OperationActionType nvarchar(128) NOT NULL
                );

                INSERT @CancelledChains
                SELECT
                    approval.ApprovalId,
                    approval.RunId,
                    approval.RunAttemptId,
                    approval.NodeExecutionId,
                    approval.OperationId,
                    attempt.AttemptNo,
                    approval.Status,
                    approval.RequestedAt,
                    approval.ExpiresAt,
                    approval.UpdatedAt,
                    approval.DecisionAt,
                    approval.DecisionActor,
                    approval.DecisionReasonCode,
                    approval.DecisionTicketHash,
                    approval.DecisionIdempotencyKeyHash,
                    approval.ConsumedAt,
                    approval.ConsumedLeaseOwner,
                    approval.ConsumedFencingToken,
                    approval.ConsumedDispatchCount,
                    approval.RequestReasonCode,
                    operation.Status,
                    operation.DispatchCount,
                    operation.ActionType
                FROM agent.AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)
                INNER JOIN agent.AgentRunAttempts AS attempt WITH (UPDLOCK, HOLDLOCK)
                    ON attempt.JobId = job.JobId
                INNER JOIN agent.AgentNodeExecutions AS node WITH (UPDLOCK, HOLDLOCK)
                    ON node.RunAttemptId = attempt.RunAttemptId
                INNER JOIN agent.AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)
                    ON operation.NodeExecutionId = node.NodeExecutionId
                INNER JOIN agent.AgentCommandApprovalRequests AS approval WITH (UPDLOCK, HOLDLOCK)
                    ON approval.OperationId = operation.OperationId
                   AND approval.RunAttemptId = attempt.RunAttemptId
                   AND approval.NodeExecutionId = node.NodeExecutionId
                   AND approval.JobId = job.JobId
                WHERE job.JobId = @JobId
                  AND approval.Status = 5
                OPTION (FORCE ORDER);

                DECLARE @CancelledChainCount int;
                SELECT @CancelledChainCount = COUNT(*) FROM @CancelledChains;

                SELECT
                    @ApprovalId = ApprovalId,
                    @ApprovalRunId = RunId,
                    @ApprovalRunAttemptId = RunAttemptId,
                    @ApprovalNodeExecutionId = NodeExecutionId,
                    @ApprovalOperationId = OperationId,
                    @ApprovalAttemptNo = AttemptNo,
                    @ApprovalStatus = ApprovalStatus,
                    @ApprovalRequestedAt = RequestedAt,
                    @ApprovalExpiresAt = ExpiresAt,
                    @ApprovalUpdatedAt = UpdatedAt,
                    @ApprovalDecisionAt = DecisionAt,
                    @ApprovalDecisionActor = DecisionActor,
                    @ApprovalDecisionReason = DecisionReasonCode,
                    @ApprovalDecisionTicketHash = DecisionTicketHash,
                    @ApprovalDecisionIdempotencyKeyHash = DecisionIdempotencyKeyHash,
                    @ApprovalConsumedAt = ConsumedAt,
                    @ApprovalConsumedLeaseOwner = ConsumedLeaseOwner,
                    @ApprovalConsumedFencingToken = ConsumedFencingToken,
                    @ApprovalConsumedDispatchCount = ConsumedDispatchCount,
                    @ApprovalRequestReasonCode = RequestReasonCode,
                    @OperationStatus = OperationStatus,
                    @OperationDispatchCount = OperationDispatchCount,
                    @OperationActionType = OperationActionType
                FROM @CancelledChains;

                IF @CancelledChainCount <> 1
                   OR @ApprovalStatus <> 5
                   OR @ApprovalDecisionAt IS NULL
                   OR @ApprovalDecisionAt < @ApprovalRequestedAt
                   OR @ApprovalDecisionActor COLLATE Latin1_General_100_BIN2 <> N'system'
                   OR @ApprovalDecisionReason COLLATE Latin1_General_100_BIN2 <> N'approval.job-cancelled'
                   OR @ApprovalDecisionTicketHash IS NOT NULL
                   OR @ApprovalDecisionIdempotencyKeyHash IS NOT NULL
                   OR @ApprovalConsumedAt IS NOT NULL
                   OR @ApprovalConsumedLeaseOwner IS NOT NULL
                   OR @ApprovalConsumedFencingToken IS NOT NULL
                   OR @ApprovalConsumedDispatchCount IS NOT NULL
                   OR @ApprovalUpdatedAt < @ApprovalDecisionAt
                   OR @OperationStatus <> 0
                   OR @OperationDispatchCount <> 0
                   OR @OperationActionType COLLATE Latin1_General_100_BIN2 <> N'process/command'
                   OR @ApprovalAttemptNo <> @PayloadAttempt
                    THROW 51272, 'Cancelled command approval has an invalid execution chain or terminal state.', 1;

                DECLARE @ReplayApprovalEventCount int;
                DECLARE @ReplayCreationReceiptCount int;
                DECLARE @ReplayCancellationReceiptCount int;
                SELECT
                    @ReplayApprovalEventCount = COUNT(*),
                    @ReplayCreationReceiptCount = COALESCE(SUM(CASE WHEN
                        ApprovalSequence = 1
                        AND EventType = N'Created'
                        AND FromStatus IS NULL
                        AND ToStatus = 0
                        AND ReasonCode = @ApprovalRequestReasonCode
                        AND Actor IS NOT NULL
                        AND DATALENGTH(Actor) = 128
                        AND Actor COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^0-9a-f]%'
                        AND DecisionTicketHash IS NOT NULL
                        AND DecisionTicketHash COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9a-f]%'
                        AND DecisionIdempotencyKeyHash IS NOT NULL
                        AND DecisionIdempotencyKeyHash COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9a-f]%'
                        AND LeaseOwner IS NOT NULL
                        AND FencingToken IS NOT NULL
                        AND FencingToken > 0
                        AND WorkerVersion IS NOT NULL
                        AND CreatedAt = @ApprovalRequestedAt
                        THEN 1 ELSE 0 END), 0),
                    @ReplayCancellationReceiptCount = COALESCE(SUM(CASE WHEN
                        ApprovalSequence = 2
                        AND EventType = N'Cancelled'
                        AND FromStatus = 0
                        AND ToStatus = 5
                        AND ReasonCode = N'approval.job-cancelled'
                        AND Actor = N'system'
                        AND DecisionTicketHash IS NULL
                        AND DecisionIdempotencyKeyHash IS NULL
                        AND LeaseOwner IS NULL
                        AND FencingToken IS NULL
                        AND WorkerVersion IS NULL
                        AND CreatedAt = @ApprovalDecisionAt
                        THEN 1 ELSE 0 END), 0)
                FROM agent.AgentCommandApprovalEvents WITH (UPDLOCK, HOLDLOCK)
                WHERE ApprovalId = @ApprovalId
                  AND JobId = @JobId
                  AND RunId = @ApprovalRunId
                  AND RunAttemptId = @ApprovalRunAttemptId
                  AND NodeExecutionId = @ApprovalNodeExecutionId
                  AND OperationId = @ApprovalOperationId;

                IF @ReplayApprovalEventCount <> 2
                   OR @ReplayCreationReceiptCount <> 1
                   OR @ReplayCancellationReceiptCount <> 1
                    THROW 51272, 'Cancelled command approval is missing its exact immutable receipts.', 1;
            END;
        END
        ELSE IF @JobStatus = 2
                AND @PayloadWaitKind COLLATE Latin1_General_100_BIN2 = N'CommandExecution'
        BEGIN
            DECLARE @PendingChains TABLE
            (
                ApprovalId uniqueidentifier NOT NULL,
                RunId uniqueidentifier NOT NULL,
                RunAttemptId uniqueidentifier NOT NULL,
                NodeExecutionId uniqueidentifier NOT NULL,
                OperationId uniqueidentifier NOT NULL,
                AttemptNo int NOT NULL,
                ApprovalStatus tinyint NOT NULL,
                RequestedAt datetimeoffset(7) NOT NULL,
                ExpiresAt datetimeoffset(7) NOT NULL,
                UpdatedAt datetimeoffset(7) NOT NULL,
                DecisionAt datetimeoffset(7) NULL,
                DecisionActor nvarchar(256) NULL,
                DecisionReasonCode nvarchar(128) NULL,
                DecisionTicketHash char(64) NULL,
                DecisionIdempotencyKeyHash char(64) NULL,
                ConsumedAt datetimeoffset(7) NULL,
                ConsumedLeaseOwner nvarchar(200) NULL,
                ConsumedFencingToken bigint NULL,
                ConsumedDispatchCount int NULL,
                RequestReasonCode nvarchar(128) NOT NULL,
                OperationStatus tinyint NOT NULL,
                OperationDispatchCount int NOT NULL,
                OperationActionType nvarchar(128) NOT NULL
            );

            INSERT @PendingChains
            SELECT
                approval.ApprovalId,
                approval.RunId,
                approval.RunAttemptId,
                approval.NodeExecutionId,
                approval.OperationId,
                attempt.AttemptNo,
                approval.Status,
                approval.RequestedAt,
                approval.ExpiresAt,
                approval.UpdatedAt,
                approval.DecisionAt,
                approval.DecisionActor,
                approval.DecisionReasonCode,
                approval.DecisionTicketHash,
                approval.DecisionIdempotencyKeyHash,
                approval.ConsumedAt,
                approval.ConsumedLeaseOwner,
                approval.ConsumedFencingToken,
                approval.ConsumedDispatchCount,
                approval.RequestReasonCode,
                operation.Status,
                operation.DispatchCount,
                operation.ActionType
            FROM agent.AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)
            INNER JOIN agent.AgentRunAttempts AS attempt WITH (UPDLOCK, HOLDLOCK)
                ON attempt.JobId = job.JobId
            INNER JOIN agent.AgentNodeExecutions AS node WITH (UPDLOCK, HOLDLOCK)
                ON node.RunAttemptId = attempt.RunAttemptId
            INNER JOIN agent.AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)
                ON operation.NodeExecutionId = node.NodeExecutionId
            INNER JOIN agent.AgentCommandApprovalRequests AS approval WITH (UPDLOCK, HOLDLOCK)
                ON approval.OperationId = operation.OperationId
               AND approval.RunAttemptId = attempt.RunAttemptId
               AND approval.NodeExecutionId = node.NodeExecutionId
               AND approval.JobId = job.JobId
            WHERE job.JobId = @JobId
              AND approval.Status = 0
            OPTION (FORCE ORDER);

            SELECT @PendingApprovalCount = COUNT(*) FROM @PendingChains;
            IF @PendingApprovalCount <> 1
                THROW 51272, 'Command-approval wait must own exactly one pending approval.', 1;

            SELECT
                @ApprovalId = ApprovalId,
                @ApprovalRunId = RunId,
                @ApprovalRunAttemptId = RunAttemptId,
                @ApprovalNodeExecutionId = NodeExecutionId,
                @ApprovalOperationId = OperationId,
                @ApprovalAttemptNo = AttemptNo,
                @ApprovalStatus = ApprovalStatus,
                @ApprovalRequestedAt = RequestedAt,
                @ApprovalExpiresAt = ExpiresAt,
                @ApprovalUpdatedAt = UpdatedAt,
                @ApprovalDecisionAt = DecisionAt,
                @ApprovalDecisionActor = DecisionActor,
                @ApprovalDecisionReason = DecisionReasonCode,
                @ApprovalDecisionTicketHash = DecisionTicketHash,
                @ApprovalDecisionIdempotencyKeyHash = DecisionIdempotencyKeyHash,
                @ApprovalConsumedAt = ConsumedAt,
                @ApprovalConsumedLeaseOwner = ConsumedLeaseOwner,
                @ApprovalConsumedFencingToken = ConsumedFencingToken,
                @ApprovalConsumedDispatchCount = ConsumedDispatchCount,
                @ApprovalRequestReasonCode = RequestReasonCode,
                @OperationStatus = OperationStatus,
                @OperationDispatchCount = OperationDispatchCount,
                @OperationActionType = OperationActionType
            FROM @PendingChains;

            IF @ApprovalStatus <> 0
               OR @ApprovalRequestedAt >= @ApprovalExpiresAt
               OR @ApprovalUpdatedAt < @ApprovalRequestedAt
               OR @ApprovalDecisionAt IS NOT NULL
               OR @ApprovalDecisionActor IS NOT NULL
               OR @ApprovalDecisionReason IS NOT NULL
               OR @ApprovalDecisionTicketHash IS NOT NULL
               OR @ApprovalDecisionIdempotencyKeyHash IS NOT NULL
               OR @ApprovalConsumedAt IS NOT NULL
               OR @ApprovalConsumedLeaseOwner IS NOT NULL
               OR @ApprovalConsumedFencingToken IS NOT NULL
               OR @ApprovalConsumedDispatchCount IS NOT NULL
               OR @OperationStatus <> 0
               OR @OperationDispatchCount <> 0
               OR @OperationActionType COLLATE Latin1_General_100_BIN2 <> N'process/command'
               OR @ApprovalAttemptNo <> @PayloadAttempt
                THROW 51272, 'Pending command approval has an invalid execution chain or lifecycle.', 1;

            DECLARE @CreationApprovalEventCount int;
            DECLARE @ExactCreationApprovalEventCount int;
            SELECT
                @CreationApprovalEventCount = COUNT(*),
                @ExactCreationApprovalEventCount = COALESCE(SUM(CASE WHEN
                    ApprovalSequence = 1
                    AND EventType = N'Created'
                    AND FromStatus IS NULL
                    AND ToStatus = 0
                    AND ReasonCode = @ApprovalRequestReasonCode
                    AND Actor IS NOT NULL
                    AND DATALENGTH(Actor) = 128
                    AND Actor COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^0-9a-f]%'
                    AND DecisionTicketHash IS NOT NULL
                    AND DecisionTicketHash COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9a-f]%'
                    AND DecisionIdempotencyKeyHash IS NOT NULL
                    AND DecisionIdempotencyKeyHash COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9a-f]%'
                    AND LeaseOwner IS NOT NULL
                    AND FencingToken IS NOT NULL
                    AND FencingToken > 0
                    AND WorkerVersion IS NOT NULL
                    AND CreatedAt = @ApprovalRequestedAt
                    THEN 1 ELSE 0 END), 0)
            FROM agent.AgentCommandApprovalEvents WITH (UPDLOCK, HOLDLOCK)
            WHERE ApprovalId = @ApprovalId
              AND JobId = @JobId
              AND RunId = @ApprovalRunId
              AND RunAttemptId = @ApprovalRunAttemptId
              AND NodeExecutionId = @ApprovalNodeExecutionId
              AND OperationId = @ApprovalOperationId;

            IF @CreationApprovalEventCount <> 1 OR @ExactCreationApprovalEventCount <> 1
                THROW 51272, 'Pending command approval is missing its exact immutable creation receipt.', 1;
        END
        ELSE
        BEGIN
            DECLARE @GrantedApprovalCount int;
            SELECT
                @PendingApprovalCount = COALESCE(SUM(CASE WHEN Status = 0 THEN 1 ELSE 0 END), 0),
                @GrantedApprovalCount = COALESCE(SUM(CASE WHEN Status = 1 THEN 1 ELSE 0 END), 0)
            FROM agent.AgentCommandApprovalRequests WITH (UPDLOCK, HOLDLOCK)
            WHERE JobId = @JobId;

            IF @PendingApprovalCount <> 0
                THROW 51272, 'Agent job cancellation found a pending approval outside a command-approval wait.', 1;

            IF @GrantedApprovalCount <> 0
                THROW 51272, 'Agent job cancellation cannot strand a granted command-approval capability.', 1;
        END;

        DECLARE @CurrentJobEventSequence bigint;
        SELECT @CurrentJobEventSequence = ISNULL(MAX(Sequence), 0)
        FROM agent.AgentJobEvents WITH (UPDLOCK, HOLDLOCK)
        WHERE JobId = @JobId;

        IF TRY_CONVERT(bigint, JSON_VALUE(@JobPayload, N'$.lastEventSequence')) <> @CurrentJobEventSequence
            THROW 51271, 'Agent job cancellation found payload/event sequence drift.', 1;

        DECLARE @CancellationRunId uniqueidentifier = @ApprovalRunId;
        IF @CancellationRunId IS NULL
        BEGIN
            SELECT TOP (1)
                @CancellationRunId = TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N'$.progress.runId'))
            FROM agent.AgentJobEvents WITH (UPDLOCK, HOLDLOCK)
            WHERE JobId = @JobId
              AND Sequence < CASE WHEN @JobStatus = 5 THEN @CurrentJobEventSequence ELSE 9223372036854775807 END
              AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N'$.progress.runId')) IS NOT NULL
            ORDER BY Sequence DESC;
        END;

        IF @JobStatus = 5
        BEGIN
            DECLARE @CancellationReceiptCount int;
            DECLARE @ExactCancellationReceiptCount int;
            SELECT
                @CancellationReceiptCount = COALESCE(SUM(CASE WHEN
                    JSON_VALUE(Payload, N'$.progress.eventType') = N'job.cancelled'
                    THEN 1 ELSE 0 END), 0),
                @ExactCancellationReceiptCount = COALESCE(SUM(CASE WHEN
                    ISJSON(Payload) = 1
                    AND Sequence = @CurrentJobEventSequence
                    AND TRY_CONVERT(bigint, JSON_VALUE(Payload, N'$.sequence')) = Sequence
                    AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N'$.jobId')) = @JobId
                    AND JSON_VALUE(Payload, N'$.progress.status') = N'Cancelled'
                    AND JSON_VALUE(Payload, N'$.progress.eventType') = N'job.cancelled'
                    AND JSON_VALUE(Payload, N'$.progress.message') = JSON_VALUE(@JobPayload, N'$.currentMessage')
                    AND
                    (
                        (@CancellationRunId IS NULL AND JSON_VALUE(Payload, N'$.progress.runId') IS NULL)
                        OR TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N'$.progress.runId')) = @CancellationRunId
                    )
                    AND
                    (
                        (@ApprovalId IS NULL AND JSON_VALUE(Payload, N'$.progress.workItemId') IS NULL)
                        OR TRY_CONVERT(uniqueidentifier, JSON_VALUE(Payload, N'$.progress.workItemId')) = @ApprovalId
                    )
                    AND JSON_VALUE(Payload, N'$.progress.role') IS NULL
                    AND JSON_VALUE(Payload, N'$.progress.attempt') IS NULL
                    AND JSON_VALUE(Payload, N'$.progress.approved') IS NULL
                    AND TRY_CONVERT(datetimeoffset(7), JSON_VALUE(Payload, N'$.progress.timestamp')) = CreatedAt
                    AND CreatedAt >= @CancellationRequestRequestedAt
                    THEN 1 ELSE 0 END), 0)
            FROM agent.AgentJobEvents WITH (UPDLOCK, HOLDLOCK)
            WHERE JobId = @JobId;

            IF @JobCancellationRequested <> 1
               OR @JobLeaseOwner IS NOT NULL
               OR @JobLeaseExpiresAt IS NOT NULL
               OR @PayloadStatus COLLATE Latin1_General_100_BIN2 <> N'Cancelled'
               OR @PayloadRunStatus COLLATE Latin1_General_100_BIN2 <> N'Cancelled'
               OR JSON_QUERY(@JobPayload, N'$.waitState') IS NOT NULL
               OR LOWER(COALESCE(JSON_VALUE(@JobPayload, N'$.cancellationRequested'), N'')) <> N'true'
               OR JSON_QUERY(@JobPayload, N'$.result') IS NOT NULL
               OR JSON_VALUE(@JobPayload, N'$.completedAt') IS NULL
               OR NULLIF(JSON_VALUE(@JobPayload, N'$.failureReason'), N'') IS NULL
               OR JSON_VALUE(@JobPayload, N'$.currentMessage') <> JSON_VALUE(@JobPayload, N'$.failureReason')
               OR @CancellationReceiptCount <> 1
               OR @ExactCancellationReceiptCount <> 1
                THROW 51273, 'Cancelled agent job is missing its exact immutable cancellation receipt.', 1;

            SET @ResultAccepted = 0;
            SET @ResultDisposition = CASE WHEN @IdempotencyReplay = 1 THEN 1 ELSE 3 END;
            SET @ResultRequestId = CASE WHEN @IdempotencyReplay = 1
                                        THEN @LedgerCancellationRequestId ELSE @CancellationRequestId END;
            SET @ResultJobStatus = 5;
            SET @ResultJobUpdatedAt = @JobUpdatedAt;
            IF @HasIdempotency = 1 AND @LedgerFound = 0
            BEGIN
                SET @LedgerInitialDispositionToPersist = 3;
                SET @LedgerCancellationRequestIdToPersist = @CancellationRequestId;
            END;
            GOTO FinalizeCancellation;
        END;

        IF @JobStatus = 1
        BEGIN
            DECLARE @IsCancelledRunFinalizationSnapshot bit = 0;
            DECLARE @CancelledFinalizationResultRunId uniqueidentifier =
                TRY_CONVERT(uniqueidentifier, JSON_VALUE(@JobPayload, N'$.result.runId'));
            DECLARE @ExactCancelledFinalizationEventCount int = 0;

            IF JSON_QUERY(@JobPayload, N'$.result') IS NOT NULL
            BEGIN
                SELECT @ExactCancelledFinalizationEventCount = COALESCE(SUM(CASE WHEN
                    ISJSON(finalizationEvent.Payload) = 1
                    AND finalizationEvent.Sequence = @CurrentJobEventSequence
                    AND TRY_CONVERT(bigint, JSON_VALUE(finalizationEvent.Payload, N'$.sequence')) =
                        finalizationEvent.Sequence
                    AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(finalizationEvent.Payload, N'$.jobId')) = @JobId
                    AND JSON_VALUE(finalizationEvent.Payload, N'$.progress.status')
                        COLLATE Latin1_General_100_BIN2 = N'Integrating'
                    AND JSON_VALUE(finalizationEvent.Payload, N'$.progress.eventType')
                        COLLATE Latin1_General_100_BIN2 IN
                        (N'job.run-finalization-started', N'job.run-finalization-recovery-scheduled')
                    AND TRY_CONVERT(uniqueidentifier,
                        JSON_VALUE(finalizationEvent.Payload, N'$.progress.runId')) =
                        @CancelledFinalizationResultRunId
                    THEN 1 ELSE 0 END), 0)
                FROM agent.AgentJobEvents AS finalizationEvent WITH (UPDLOCK, HOLDLOCK)
                WHERE finalizationEvent.JobId = @JobId;

                SET @IsCancelledRunFinalizationSnapshot = CASE WHEN
                    @PayloadRunStatus COLLATE Latin1_General_100_BIN2 = N'Integrating'
                    AND JSON_QUERY(@JobPayload, N'$.waitState') IS NULL
                    AND JSON_VALUE(@JobPayload, N'$.completedAt') IS NULL
                    AND JSON_VALUE(@JobPayload, N'$.result.status')
                        COLLATE Latin1_General_100_BIN2 = N'Cancelled'
                    AND @CancelledFinalizationResultRunId IS NOT NULL
                    AND @CancelledFinalizationResultRunId <> '00000000-0000-0000-0000-000000000000'
                    AND @ExactCancelledFinalizationEventCount = 1
                    THEN 1 ELSE 0 END;
            END;

            IF @PayloadStatus COLLATE Latin1_General_100_BIN2 <> N'Running'
               OR LOWER(COALESCE(JSON_VALUE(@JobPayload, N'$.cancellationRequested'), N'')) <>
                    CASE WHEN @JobCancellationRequested = 1 THEN N'true' ELSE N'false' END
               OR JSON_VALUE(@JobPayload, N'$.completedAt') IS NOT NULL
               OR
               (
                   JSON_QUERY(@JobPayload, N'$.result') IS NOT NULL
                   AND @IsCancelledRunFinalizationSnapshot <> 1
               )
                THROW 51271, 'Running agent job cancellation snapshot is invalid.', 1;

            IF @IdempotencyReplay = 1 AND @JobCancellationRequested = 0
                THROW 51281, 'Cancellation idempotency replay cannot reapply a missing durable cancellation.', 1;

            IF @JobCancellationRequested = 0
            BEGIN
                DECLARE @RequestedAt datetimeoffset(7) = @Now;
                IF @RequestedAt <= @JobUpdatedAt
                    SET @RequestedAt = DATEADD(NANOSECOND, 100, @JobUpdatedAt);

                DECLARE @RunningPayload nvarchar(max) =
                    JSON_MODIFY(@JobPayload, N'$.cancellationRequested', CAST(1 AS bit));

                SET @CancellationRequestId = NEWID();
                SET @CancellationRequestSchemaVersion = 1;
                SET @CancellationRequestFromStatus = 1;
                SET @CancellationRequestReasonCode = N'job.cancellation-requested';
                SET @CancellationRequestActor = N'system';
                SET @CancellationRequestRequestedAt = @RequestedAt;
                SET @CancellationRequestJobUpdatedAtBefore = @JobUpdatedAt;
                SET @CancellationRequestLeaseOwner = @JobLeaseOwner;
                SET @CancellationRequestFencingToken = @JobFencingToken;
                SET @CancellationRequestCanonical =
                (
                    SELECT
                        @CancellationRequestSchemaVersion AS [schemaVersion],
                        LOWER(CONVERT(nvarchar(36), @CancellationRequestId)) AS [requestId],
                        LOWER(CONVERT(nvarchar(36), @JobId)) AS [jobId],
                        @CancellationRequestFromStatus AS [fromStatus],
                        @CancellationRequestReasonCode AS [reasonCode],
                        @CancellationRequestActor AS [actor],
                        @CancellationRequestRequestedAt AS [requestedAt],
                        @CancellationRequestJobUpdatedAtBefore AS [jobUpdatedAtBefore],
                        @CancellationRequestLeaseOwner AS [leaseOwner],
                        @CancellationRequestFencingToken AS [fencingToken]
                    FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES
                );
                SET @CancellationRequestFingerprintSha256 = LOWER(CONVERT
                (
                    char(64),
                    HASHBYTES('SHA2_256', CONVERT(varbinary(max), @CancellationRequestCanonical)),
                    2
                ));

                INSERT agent.AgentJobCancellationRequests
                (
                    JobId, RequestId, SchemaVersion, FromStatus, ReasonCode, Actor,
                    RequestedAt, JobUpdatedAtBefore, LeaseOwner, FencingToken,
                    RequestFingerprintSha256
                )
                VALUES
                (
                    @JobId, @CancellationRequestId, @CancellationRequestSchemaVersion,
                    @CancellationRequestFromStatus, @CancellationRequestReasonCode,
                    @CancellationRequestActor, @CancellationRequestRequestedAt,
                    @CancellationRequestJobUpdatedAtBefore, @CancellationRequestLeaseOwner,
                    @CancellationRequestFencingToken, @CancellationRequestFingerprintSha256
                );

                IF @@ROWCOUNT <> 1
                    THROW 51274, 'Running agent job cancellation request receipt was not appended exactly once.', 1;

                IF ISJSON(@RunningPayload) <> 1
                   OR LOWER(COALESCE(JSON_VALUE(@RunningPayload, N'$.cancellationRequested'), N'')) <> N'true'
                   OR TRY_CONVERT(bigint, JSON_VALUE(@RunningPayload, N'$.lastEventSequence')) <> @CurrentJobEventSequence
                    THROW 51273, 'Running agent job cancellation payload could not be updated safely.', 1;

                UPDATE agent.AgentJobs
                SET Payload = @RunningPayload,
                    UpdatedAt = @RequestedAt,
                    CancellationRequested = 1
                WHERE JobId = @JobId
                  AND Status = 1
                  AND Payload = @JobPayload
                  AND UpdatedAt = @JobUpdatedAt
                  AND CancellationRequested = 0
                  AND ((LeaseOwner IS NULL AND @JobLeaseOwner IS NULL) OR LeaseOwner = @JobLeaseOwner)
                  AND ((LeaseExpiresAt IS NULL AND @JobLeaseExpiresAt IS NULL) OR LeaseExpiresAt = @JobLeaseExpiresAt);

                IF @@ROWCOUNT <> 1
                    THROW 51273, 'Running agent job cancellation request did not update exactly one row.', 1;

                SET @JobUpdatedAt = @RequestedAt;
                SET @AcceptedThisCall = 1;
            END;

            SET @ResultAccepted = CASE WHEN @AcceptedThisCall = 1 THEN 1 ELSE 0 END;
            SET @ResultDisposition = CASE
                WHEN @IdempotencyReplay = 1 THEN 1
                WHEN @AcceptedThisCall = 1 THEN 0
                WHEN @HasIdempotency = 1 THEN 3
                ELSE 0
            END;
            /* Preserve the legacy unkeyed bool contract for an already-requested running job. */
            IF @HasIdempotency = 0 AND @AcceptedThisCall = 0
                SET @ResultAccepted = 1;
            SET @ResultRequestId = CASE WHEN @IdempotencyReplay = 1
                                        THEN @LedgerCancellationRequestId ELSE @CancellationRequestId END;
            SET @ResultJobStatus = 1;
            SET @ResultJobUpdatedAt = @JobUpdatedAt;
            IF @HasIdempotency = 1 AND @LedgerFound = 0
            BEGIN
                SET @LedgerInitialDispositionToPersist = CASE WHEN @AcceptedThisCall = 1 THEN 0 ELSE 3 END;
                SET @LedgerCancellationRequestIdToPersist = @CancellationRequestId;
            END;
            GOTO FinalizeCancellation;
        END;

        IF @JobCancellationRequested <> 0
           OR @JobLeaseOwner IS NOT NULL
           OR @JobLeaseExpiresAt IS NOT NULL
           OR JSON_QUERY(@JobPayload, N'$.result') IS NOT NULL
           OR JSON_VALUE(@JobPayload, N'$.completedAt') IS NOT NULL
           OR JSON_VALUE(@JobPayload, N'$.failureReason') IS NOT NULL
           OR LOWER(COALESCE(JSON_VALUE(@JobPayload, N'$.cancellationRequested'), N'')) <> N'false'
            THROW 51271, 'Non-running agent job cancellation snapshot is invalid.', 1;

        IF (@JobStatus = 0 AND
            (
                @PayloadStatus COLLATE Latin1_General_100_BIN2 <> N'Queued'
                OR @PayloadRunStatus COLLATE Latin1_General_100_BIN2 <> N'Pending'
                OR JSON_QUERY(@JobPayload, N'$.waitState') IS NOT NULL
            ))
           OR (@JobStatus = 2 AND
            (
                @PayloadStatus COLLATE Latin1_General_100_BIN2 <> N'AwaitingApproval'
                OR @PayloadRunStatus COLLATE Latin1_General_100_BIN2 <> N'AwaitingApproval'
                OR @PayloadWaitKind NOT IN (N'SourceIntegration', N'CommandExecution')
            ))
            THROW 51271, 'Non-running agent job status and durable payload disagree.', 1;

        IF @CurrentJobEventSequence = 9223372036854775807
            THROW 51273, 'Agent job cancellation event sequence is exhausted.', 1;

        DECLARE @CancellationAt datetimeoffset(7) = @Now;
        IF @CancellationAt <= @JobUpdatedAt
            SET @CancellationAt = DATEADD(NANOSECOND, 100, @JobUpdatedAt);
        IF @ApprovalUpdatedAt IS NOT NULL AND @CancellationAt <= @ApprovalUpdatedAt
            SET @CancellationAt = DATEADD(NANOSECOND, 100, @ApprovalUpdatedAt);

        SET @CancellationRequestId = NEWID();
        SET @CancellationRequestSchemaVersion = 1;
        SET @CancellationRequestFromStatus = @JobStatus;
        SET @CancellationRequestReasonCode = N'job.cancellation-requested';
        SET @CancellationRequestActor = N'system';
        SET @CancellationRequestRequestedAt = @CancellationAt;
        SET @CancellationRequestJobUpdatedAtBefore = @JobUpdatedAt;
        SET @CancellationRequestLeaseOwner = @JobLeaseOwner;
        SET @CancellationRequestFencingToken = @JobFencingToken;
        SET @CancellationRequestCanonical =
        (
            SELECT
                @CancellationRequestSchemaVersion AS [schemaVersion],
                LOWER(CONVERT(nvarchar(36), @CancellationRequestId)) AS [requestId],
                LOWER(CONVERT(nvarchar(36), @JobId)) AS [jobId],
                @CancellationRequestFromStatus AS [fromStatus],
                @CancellationRequestReasonCode AS [reasonCode],
                @CancellationRequestActor AS [actor],
                @CancellationRequestRequestedAt AS [requestedAt],
                @CancellationRequestJobUpdatedAtBefore AS [jobUpdatedAtBefore],
                @CancellationRequestLeaseOwner AS [leaseOwner],
                @CancellationRequestFencingToken AS [fencingToken]
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES
        );
        SET @CancellationRequestFingerprintSha256 = LOWER(CONVERT
        (
            char(64),
            HASHBYTES('SHA2_256', CONVERT(varbinary(max), @CancellationRequestCanonical)),
            2
        ));

        INSERT agent.AgentJobCancellationRequests
        (
            JobId, RequestId, SchemaVersion, FromStatus, ReasonCode, Actor,
            RequestedAt, JobUpdatedAtBefore, LeaseOwner, FencingToken,
            RequestFingerprintSha256
        )
        VALUES
        (
            @JobId, @CancellationRequestId, @CancellationRequestSchemaVersion,
            @CancellationRequestFromStatus, @CancellationRequestReasonCode,
            @CancellationRequestActor, @CancellationRequestRequestedAt,
            @CancellationRequestJobUpdatedAtBefore, @CancellationRequestLeaseOwner,
            @CancellationRequestFencingToken, @CancellationRequestFingerprintSha256
        );

        IF @@ROWCOUNT <> 1
            THROW 51274, 'Agent job cancellation request receipt was not appended exactly once.', 1;

        IF @ApprovalId IS NOT NULL
        BEGIN
            UPDATE agent.AgentCommandApprovalRequests
            SET Status = 5,
                DecisionAt = @CancellationAt,
                DecisionActor = N'system',
                DecisionReasonCode = N'approval.job-cancelled',
                DecisionTicketHash = NULL,
                DecisionIdempotencyKeyHash = NULL,
                UpdatedAt = @CancellationAt
            WHERE ApprovalId = @ApprovalId
              AND JobId = @JobId
              AND RunId = @ApprovalRunId
              AND RunAttemptId = @ApprovalRunAttemptId
              AND NodeExecutionId = @ApprovalNodeExecutionId
              AND OperationId = @ApprovalOperationId
              AND Status = 0
              AND UpdatedAt = @ApprovalUpdatedAt;

            IF @@ROWCOUNT <> 1
                THROW 51273, 'Pending command approval was not cancelled exactly once.', 1;

            INSERT agent.AgentCommandApprovalEvents
            (
                ApprovalId, ApprovalSequence, JobId, RunId, RunAttemptId, NodeExecutionId, OperationId,
                EventType, FromStatus, ToStatus, ReasonCode, Actor,
                DecisionTicketHash, DecisionIdempotencyKeyHash,
                LeaseOwner, FencingToken, WorkerVersion, CreatedAt
            )
            VALUES
            (
                @ApprovalId, 2, @JobId, @ApprovalRunId, @ApprovalRunAttemptId,
                @ApprovalNodeExecutionId, @ApprovalOperationId,
                N'Cancelled', 0, 5, N'approval.job-cancelled', N'system',
                NULL, NULL, NULL, NULL, NULL, @CancellationAt
            );

            IF @@ROWCOUNT <> 1
                THROW 51273, 'Command approval cancellation receipt was not appended exactly once.', 1;

            DECLARE @FinalApprovalEventCount int;
            DECLARE @ExactFinalApprovalCancellationCount int;
            SELECT
                @FinalApprovalEventCount = COUNT(*),
                @ExactFinalApprovalCancellationCount = COALESCE(SUM(CASE WHEN
                    ApprovalSequence = 2
                    AND EventType = N'Cancelled'
                    AND FromStatus = 0
                    AND ToStatus = 5
                    AND ReasonCode = N'approval.job-cancelled'
                    AND Actor = N'system'
                    AND DecisionTicketHash IS NULL
                    AND DecisionIdempotencyKeyHash IS NULL
                    AND LeaseOwner IS NULL
                    AND FencingToken IS NULL
                    AND WorkerVersion IS NULL
                    AND CreatedAt = @CancellationAt
                    THEN 1 ELSE 0 END), 0)
            FROM agent.AgentCommandApprovalEvents WITH (UPDLOCK, HOLDLOCK)
            WHERE ApprovalId = @ApprovalId;

            IF @FinalApprovalEventCount <> 2 OR @ExactFinalApprovalCancellationCount <> 1
                THROW 51273, 'Command approval cancellation receipt is not exact.', 1;
        END;

        DECLARE @NextJobEventSequence bigint = @CurrentJobEventSequence + 1;
        DECLARE @CancellationMessage nvarchar(512) = N'Background job was cancelled.';
        DECLARE @UpdatedPayload nvarchar(max) = JSON_MODIFY(@JobPayload, N'$.status', N'Cancelled');
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.runStatus', N'Cancelled');
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.waitState', NULL);
        SET @UpdatedPayload = JSON_MODIFY
        (
            @UpdatedPayload,
            N'$.completedAt',
            CONVERT(nvarchar(48), @CancellationAt, 127)
        );
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.result', NULL);
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.failureReason', @CancellationMessage);
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.cancellationRequested', CAST(1 AS bit));
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.currentMessage', @CancellationMessage);
        SET @UpdatedPayload = JSON_MODIFY(@UpdatedPayload, N'$.lastEventSequence', @NextJobEventSequence);

        IF ISJSON(@UpdatedPayload) <> 1
           OR JSON_VALUE(@UpdatedPayload, N'$.status') <> N'Cancelled'
           OR JSON_VALUE(@UpdatedPayload, N'$.runStatus') <> N'Cancelled'
           OR JSON_QUERY(@UpdatedPayload, N'$.waitState') IS NOT NULL
           OR TRY_CONVERT(datetimeoffset(7), JSON_VALUE(@UpdatedPayload, N'$.completedAt')) <> @CancellationAt
           OR JSON_QUERY(@UpdatedPayload, N'$.result') IS NOT NULL
           OR JSON_VALUE(@UpdatedPayload, N'$.failureReason') <> @CancellationMessage
           OR LOWER(COALESCE(JSON_VALUE(@UpdatedPayload, N'$.cancellationRequested'), N'')) <> N'true'
           OR JSON_VALUE(@UpdatedPayload, N'$.currentMessage') <> @CancellationMessage
           OR TRY_CONVERT(bigint, JSON_VALUE(@UpdatedPayload, N'$.lastEventSequence')) <> @NextJobEventSequence
            THROW 51273, 'Agent job cancellation payload could not be materialized exactly.', 1;

        DECLARE @CancellationEventPayload nvarchar(max) =
        (
            SELECT
                @NextJobEventSequence AS [sequence],
                @JobId AS [jobId],
                JSON_QUERY
                (
                    (
                        SELECT
                            @CancellationRunId AS [runId],
                            N'Cancelled' AS [status],
                            N'job.cancelled' AS [eventType],
                            @CancellationMessage AS [message],
                            CASE WHEN @ApprovalId IS NULL THEN NULL ELSE LOWER(CONVERT(nvarchar(36), @ApprovalId)) END AS [workItemId],
                            CAST(NULL AS nvarchar(128)) AS [role],
                            CAST(NULL AS int) AS [attempt],
                            CAST(NULL AS bit) AS [approved],
                            @CancellationAt AS [timestamp]
                        FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES
                    )
                ) AS [progress]
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
        );

        IF ISJSON(@CancellationEventPayload) <> 1
            THROW 51273, 'Agent job cancellation receipt payload is invalid.', 1;

        INSERT agent.AgentJobEvents(JobId, Sequence, Payload, CreatedAt)
        VALUES(@JobId, @NextJobEventSequence, @CancellationEventPayload, @CancellationAt);

        IF @@ROWCOUNT <> 1
            THROW 51273, 'Agent job cancellation receipt was not appended exactly once.', 1;

        UPDATE agent.AgentJobs
        SET Status = 5,
            Payload = @UpdatedPayload,
            UpdatedAt = @CancellationAt,
            CancellationRequested = 1,
            LeaseOwner = NULL,
            LeaseExpiresAt = NULL
        WHERE JobId = @JobId
          AND Status = @JobStatus
          AND Payload = @JobPayload
          AND UpdatedAt = @JobUpdatedAt
          AND CancellationRequested = 0
          AND LeaseOwner IS NULL
          AND LeaseExpiresAt IS NULL;

        IF @@ROWCOUNT <> 1
            THROW 51273, 'Agent job cancellation did not update exactly one durable job row.', 1;

        DECLARE @FinalCancellationReceiptCount int;
        SELECT @FinalCancellationReceiptCount = COUNT(*)
        FROM agent.AgentJobEvents WITH (UPDLOCK, HOLDLOCK)
        WHERE JobId = @JobId
          AND Sequence = @NextJobEventSequence
          AND Payload = @CancellationEventPayload
          AND CreatedAt = @CancellationAt;

        IF @FinalCancellationReceiptCount <> 1
            THROW 51273, 'Agent job cancellation receipt is not exact after persistence.', 1;

        SET @ResultAccepted = 1;
        SET @ResultDisposition = 0;
        SET @ResultRequestId = @CancellationRequestId;
        SET @ResultJobStatus = 5;
        SET @ResultJobUpdatedAt = @CancellationAt;
        IF @HasIdempotency = 1 AND @LedgerFound = 0
        BEGIN
            SET @LedgerInitialDispositionToPersist = 0;
            SET @LedgerCancellationRequestIdToPersist = @CancellationRequestId;
        END;

FinalizeCancellation:
        IF @ResultDisposition IS NULL
           OR @ResultDisposition NOT IN (0, 1, 2, 3)
           OR @ResultAccepted <> CASE WHEN @ResultDisposition = 0 THEN 1 ELSE 0 END
           OR (@ResultDisposition = 0 AND @ResultRequestId IS NULL)
           OR (@ResultDisposition = 2 AND
               (@ResultRequestId IS NOT NULL OR @ResultJobStatus IS NOT NULL OR @ResultJobUpdatedAt IS NOT NULL))
            THROW 51281, 'Agent job cancellation produced an invalid structured result.', 1;

        IF @LedgerFound = 1 AND @ResultDisposition <> 1
            THROW 51281, 'Agent job cancellation idempotency replay did not converge to ExactReplay.', 1;

        IF @HasIdempotency = 1 AND @LedgerFound = 0
        BEGIN
            IF @LedgerInitialDispositionToPersist NOT IN (0, 2, 3)
               OR (@LedgerInitialDispositionToPersist = 0 AND
                   (@LedgerCancellationRequestIdToPersist IS NULL OR
                    @LedgerCancellationRequestIdToPersist = '00000000-0000-0000-0000-000000000000'))
               OR (@LedgerInitialDispositionToPersist = 2 AND
                   @LedgerCancellationRequestIdToPersist IS NOT NULL)
               OR (@LedgerInitialDispositionToPersist = 3 AND
                   @LedgerCancellationRequestIdToPersist = '00000000-0000-0000-0000-000000000000')
                THROW 51281, 'Agent job cancellation idempotency binding is invalid.', 1;

            SET @LedgerCreatedAt = @Now;
            SET @LedgerCanonical =
            (
                SELECT
                    CAST(1 AS smallint) AS [schemaVersion],
                    @IdempotencyKeySha256 AS [idempotencyKeySha256],
                    @RequestSha256 AS [requestSha256],
                    LOWER(CONVERT(nvarchar(36), @JobId)) AS [jobId],
                    @LedgerInitialDispositionToPersist AS [initialDisposition],
                    CASE WHEN @LedgerCancellationRequestIdToPersist IS NULL THEN NULL
                         ELSE LOWER(CONVERT(nvarchar(36), @LedgerCancellationRequestIdToPersist)) END
                        AS [cancellationRequestId],
                    @LedgerCreatedAt AS [createdAt]
                FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES
            );
            SET @LedgerRecordFingerprintSha256 = LOWER(CONVERT
            (
                char(64),
                HASHBYTES('SHA2_256', CONVERT(varbinary(max), @LedgerCanonical)),
                2
            ));

            INSERT agent.AgentJobCancellationIdempotency
            (
                IdempotencyKeySha256, RequestSha256, JobId, SchemaVersion,
                InitialDisposition, CancellationRequestId, CreatedAt,
                RecordFingerprintSha256
            )
            VALUES
            (
                @IdempotencyKeySha256, @RequestSha256, @JobId, 1,
                @LedgerInitialDispositionToPersist, @LedgerCancellationRequestIdToPersist,
                @LedgerCreatedAt, @LedgerRecordFingerprintSha256
            );

            IF @@ROWCOUNT <> 1
                THROW 51281, 'Agent job cancellation idempotency ledger was not appended exactly once.', 1;
        END;

        COMMIT TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
        SELECT
            @ResultAccepted AS Accepted,
            @ResultDisposition AS Disposition,
            @ResultRequestId AS RequestId,
            @ResultJobStatus AS JobStatus,
            @ResultJobUpdatedAt AS JobUpdatedAt;
        RETURN;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
        THROW;
    END CATCH;
END;
GO

/*
Worker-side acknowledgement for a cancellation request accepted while the job was Running.
The caller must already own an explicit transaction. HOLDLOCK keeps the Job-first ownership
lock and immutable request-receipt lock until the caller atomically updates AgentJobs and appends
its terminal job.cancelled event.
*/
CREATE OR ALTER PROCEDURE agent.AssertAgentJobCancellationAcknowledgement
    @JobId uniqueidentifier,
    @LeaseOwner nvarchar(200),
    @FencingToken bigint,
    @TerminalEventSequence bigint,
    @TerminalEventCreatedAt datetimeoffset(7)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @JobId IS NULL
       OR @JobId = '00000000-0000-0000-0000-000000000000'
       OR @LeaseOwner IS NULL
       OR LEN(@LeaseOwner) = 0
       OR LEN(@LeaseOwner) > 200
       OR @FencingToken <= 0
       OR @TerminalEventSequence <= 0
       OR @TerminalEventCreatedAt IS NULL
        THROW 51275, 'Agent job cancellation acknowledgement input is invalid.', 1;

    IF @@TRANCOUNT = 0
        THROW 51275, 'Agent job cancellation acknowledgement requires an active caller transaction.', 1;

    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
    DECLARE @JobFound bit = 0;
    DECLARE @JobStatus tinyint;
    DECLARE @JobPayload nvarchar(max);
    DECLARE @JobUpdatedAt datetimeoffset(7);
    DECLARE @JobCancellationRequested bit;
    DECLARE @JobLeaseOwner nvarchar(200);
    DECLARE @JobLeaseExpiresAt datetimeoffset(7);
    DECLARE @JobFencingToken bigint;

    /* Stable ownership root: lock the Job before its immutable cancellation request receipt. */
    SELECT
        @JobFound = 1,
        @JobStatus = job.Status,
        @JobPayload = job.Payload,
        @JobUpdatedAt = job.UpdatedAt,
        @JobCancellationRequested = job.CancellationRequested,
        @JobLeaseOwner = job.LeaseOwner,
        @JobLeaseExpiresAt = job.LeaseExpiresAt,
        @JobFencingToken = job.FencingToken
    FROM agent.AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)
    WHERE job.JobId = @JobId;

    IF @JobFound = 0
       OR @JobStatus <> 1
       OR @JobLeaseOwner IS NULL
       OR @JobLeaseOwner COLLATE Latin1_General_100_BIN2 <> @LeaseOwner COLLATE Latin1_General_100_BIN2
       OR @JobFencingToken <> @FencingToken
       OR @JobLeaseExpiresAt IS NULL
       OR @JobLeaseExpiresAt <= @Now
       OR @JobCancellationRequested <> 1
    BEGIN
        SELECT CAST(0 AS bit) AS CanAcknowledge;
        RETURN;
    END;

    IF ISJSON(@JobPayload) <> 1
       OR TRY_CONVERT(uniqueidentifier, JSON_VALUE(@JobPayload, N'$.jobId')) <> @JobId
       OR JSON_VALUE(@JobPayload, N'$.status') COLLATE Latin1_General_100_BIN2 <> N'Running'
       OR JSON_QUERY(@JobPayload, N'$.waitState') IS NOT NULL
       OR LOWER(COALESCE(JSON_VALUE(@JobPayload, N'$.cancellationRequested'), N'')) <> N'true'
       OR JSON_VALUE(@JobPayload, N'$.completedAt') IS NOT NULL
       OR JSON_QUERY(@JobPayload, N'$.result') IS NOT NULL
       OR TRY_CONVERT(bigint, JSON_VALUE(@JobPayload, N'$.lastEventSequence')) IS NULL
        THROW 51276, 'Running agent job cancellation acknowledgement found an invalid durable snapshot.', 1;

    DECLARE @CancellationRequestCount int = 0;
    DECLARE @CancellationRequestId uniqueidentifier;
    DECLARE @CancellationRequestSchemaVersion smallint;
    DECLARE @CancellationRequestFromStatus tinyint;
    DECLARE @CancellationRequestReasonCode nvarchar(128);
    DECLARE @CancellationRequestActor nvarchar(256);
    DECLARE @CancellationRequestRequestedAt datetimeoffset(7);
    DECLARE @CancellationRequestJobUpdatedAtBefore datetimeoffset(7);
    DECLARE @CancellationRequestLeaseOwner nvarchar(200);
    DECLARE @CancellationRequestFencingToken bigint;
    DECLARE @CancellationRequestFingerprintSha256 char(64);
    DECLARE @CancellationRequestCanonical nvarchar(max);
    DECLARE @ExpectedCancellationRequestFingerprintSha256 char(64);

    SELECT @CancellationRequestCount = COUNT(*)
    FROM agent.AgentJobCancellationRequests WITH (UPDLOCK, HOLDLOCK)
    WHERE JobId = @JobId;

    IF @CancellationRequestCount <> 1
        THROW 51274, 'Running agent job cancellation acknowledgement is missing its immutable request receipt.', 1;

    SELECT
        @CancellationRequestId = RequestId,
        @CancellationRequestSchemaVersion = SchemaVersion,
        @CancellationRequestFromStatus = FromStatus,
        @CancellationRequestReasonCode = ReasonCode,
        @CancellationRequestActor = Actor,
        @CancellationRequestRequestedAt = RequestedAt,
        @CancellationRequestJobUpdatedAtBefore = JobUpdatedAtBefore,
        @CancellationRequestLeaseOwner = LeaseOwner,
        @CancellationRequestFencingToken = FencingToken,
        @CancellationRequestFingerprintSha256 = RequestFingerprintSha256
    FROM agent.AgentJobCancellationRequests WITH (UPDLOCK, HOLDLOCK)
    WHERE JobId = @JobId;

    SET @CancellationRequestCanonical =
    (
        SELECT
            @CancellationRequestSchemaVersion AS [schemaVersion],
            LOWER(CONVERT(nvarchar(36), @CancellationRequestId)) AS [requestId],
            LOWER(CONVERT(nvarchar(36), @JobId)) AS [jobId],
            @CancellationRequestFromStatus AS [fromStatus],
            @CancellationRequestReasonCode AS [reasonCode],
            @CancellationRequestActor AS [actor],
            @CancellationRequestRequestedAt AS [requestedAt],
            @CancellationRequestJobUpdatedAtBefore AS [jobUpdatedAtBefore],
            @CancellationRequestLeaseOwner AS [leaseOwner],
            @CancellationRequestFencingToken AS [fencingToken]
        FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES
    );
    SET @ExpectedCancellationRequestFingerprintSha256 = LOWER(CONVERT
    (
        char(64),
        HASHBYTES('SHA2_256', CONVERT(varbinary(max), @CancellationRequestCanonical)),
        2
    ));

    IF @CancellationRequestId IS NULL
       OR @CancellationRequestId = '00000000-0000-0000-0000-000000000000'
       OR @CancellationRequestSchemaVersion <> 1
       OR @CancellationRequestFromStatus <> 1
       OR @CancellationRequestReasonCode COLLATE Latin1_General_100_BIN2 <> N'job.cancellation-requested'
       OR @CancellationRequestActor COLLATE Latin1_General_100_BIN2 <> N'system'
       OR @CancellationRequestRequestedAt <= @CancellationRequestJobUpdatedAtBefore
       OR @CancellationRequestRequestedAt > @JobUpdatedAt
       OR @CancellationRequestFencingToken < 0
       /*
       The receipt records the lease state that accepted cancellation, not necessarily the lease
       that settles it. A Running recovery snapshot may legitimately be lease-free, so its receipt
       can have a NULL owner. After expiry or Worker failure, a fresh owner with a newer fence must
       be able to acknowledge that immutable request without weakening stale-writer rejection.
       */
       OR @CancellationRequestFencingToken > @JobFencingToken
       OR @CancellationRequestFencingToken > @FencingToken
       OR @CancellationRequestFingerprintSha256 COLLATE Latin1_General_100_BIN2 <>
            @ExpectedCancellationRequestFingerprintSha256 COLLATE Latin1_General_100_BIN2
        THROW 51274, 'Agent job cancellation acknowledgement found an invalid or corrupted request receipt.', 1;

    DECLARE @CurrentJobEventSequence bigint;
    SELECT @CurrentJobEventSequence = ISNULL(MAX(Sequence), 0)
    FROM agent.AgentJobEvents WITH (UPDLOCK, HOLDLOCK)
    WHERE JobId = @JobId;

    IF TRY_CONVERT(bigint, JSON_VALUE(@JobPayload, N'$.lastEventSequence')) <> @CurrentJobEventSequence
       OR @TerminalEventSequence <= @CurrentJobEventSequence
       OR @TerminalEventCreatedAt < @CancellationRequestRequestedAt
        THROW 51276, 'Agent job cancellation acknowledgement terminal event is inconsistent with durable history.', 1;

    SELECT CAST(1 AS bit) AS CanAcknowledge;
END;
GO

CREATE OR ALTER PROCEDURE agent.ResolveAgentCommandApproval
    @JobId uniqueidentifier,
    @RunId uniqueidentifier,
    @RunAttemptId uniqueidentifier,
    @AttemptNo int,
    @OperationId uniqueidentifier,
    @LeaseOwner nvarchar(400),
    @FencingToken bigint
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @JobId IS NULL OR @RunId IS NULL OR @RunAttemptId IS NULL
       OR @AttemptNo IS NULL OR @AttemptNo <= 0 OR @OperationId IS NULL
       OR @LeaseOwner IS NULL OR DATALENGTH(@LeaseOwner) = 0 OR DATALENGTH(@LeaseOwner) > 800
       OR @FencingToken IS NULL OR @FencingToken <= 0
        THROW 51247, 'Command approval resolver input is invalid.', 1;

    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
    DECLARE @BoundOperationId uniqueidentifier;
    DECLARE @BoundNodeExecutionId uniqueidentifier;
    DECLARE @FrozenOperationInputHash char(64);
    DECLARE @OperationStatus tinyint;
    DECLARE @OperationDispatchCount int;
    DECLARE @OperationLastLeaseOwner nvarchar(200);
    DECLARE @OperationLastFencingToken bigint;
    DECLARE @DispatchLeaseOwner nvarchar(200);
    DECLARE @DispatchFencingToken bigint;
    DECLARE @ApprovalId uniqueidentifier;
    DECLARE @PersistedStatus tinyint;
    DECLARE @ConsumedLeaseOwner nvarchar(200);
    DECLARE @ConsumedFencingToken bigint;
    DECLARE @ConsumedDispatchCount int;
    DECLARE @Result TABLE
    (
        ApprovalId uniqueidentifier NOT NULL,
        JobId uniqueidentifier NOT NULL,
        RunId uniqueidentifier NOT NULL,
        RunAttemptId uniqueidentifier NOT NULL,
        NodeExecutionId uniqueidentifier NOT NULL,
        OperationId uniqueidentifier NOT NULL,
        OperationStatus tinyint NOT NULL,
        OperationDispatchCount int NOT NULL,
        OperationLastLeaseOwner nvarchar(200) NOT NULL,
        OperationLastFencingToken bigint NOT NULL,
        DispatchLeaseOwner nvarchar(200) NULL,
        DispatchFencingToken bigint NULL,
        ConsumedLeaseOwner nvarchar(200) NULL,
        ConsumedFencingToken bigint NULL,
        ConsumedDispatchCount int NULL,
        PersistedStatus tinyint NOT NULL,
        EffectiveStatus tinyint NOT NULL,
        RequestSchemaVersion smallint NOT NULL,
        CommandFingerprintSchemaVersion smallint NOT NULL,
        CommandFingerprintSha256 char(64) NOT NULL,
        WorkspaceFingerprintSchemaVersion smallint NOT NULL,
        WorkspaceFingerprintSha256 char(64) NOT NULL,
        HardPolicySchemaVersion smallint NOT NULL,
        HardPolicySha256 char(64) NOT NULL,
        AuthorizationPolicySchemaVersion smallint NOT NULL,
        AuthorizationPolicySha256 char(64) NOT NULL,
        ExecutionEnvironmentSchemaVersion smallint NOT NULL,
        ExecutionEnvironmentSha256 char(64) NOT NULL,
        TargetEnvironmentSchemaVersion smallint NOT NULL,
        TargetEnvironmentSha256 char(64) NOT NULL,
        ToolArtifactSchemaVersion smallint NOT NULL,
        ToolArtifactSha256 char(64) NOT NULL,
        OperationInputHash char(64) NOT NULL,
        FrozenOperationInputHash char(64) NOT NULL,
        ExpiresAt datetimeoffset(7) NOT NULL,
        UpdatedAt datetimeoffset(7) NOT NULL,
        SqlNow datetimeoffset(7) NOT NULL
    );

    BEGIN TRY
        BEGIN TRANSACTION;

        /* The Job row owns the current lease. RunAttempt and child rows retain last-writer
           provenance across takeover and are validated as one immutable execution chain. */
        SELECT
            @BoundOperationId = operation.OperationId,
            @BoundNodeExecutionId = node.NodeExecutionId,
            @FrozenOperationInputHash = operation.InputHash,
            @OperationStatus = operation.Status,
            @OperationDispatchCount = operation.DispatchCount,
            @OperationLastLeaseOwner = operation.LastLeaseOwner,
            @OperationLastFencingToken = operation.LastFencingToken
        FROM agent.AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)
        INNER JOIN agent.AgentRunAttempts AS attempt WITH (UPDLOCK, HOLDLOCK)
            ON attempt.JobId = job.JobId
           AND attempt.RunAttemptId = @RunAttemptId
           AND attempt.RunId = @RunId
           AND attempt.AttemptNo = @AttemptNo
        INNER JOIN agent.AgentNodeExecutions AS node WITH (UPDLOCK, HOLDLOCK)
            ON node.RunAttemptId = attempt.RunAttemptId
        INNER JOIN agent.AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)
            ON operation.NodeExecutionId = node.NodeExecutionId
           AND operation.OperationId = @OperationId
        WHERE job.JobId = @JobId
          AND job.Status = 1
          AND job.CancellationRequested = 0
          AND job.LeaseOwner = @LeaseOwner
          AND job.FencingToken = @FencingToken
          AND job.LeaseExpiresAt > @Now
          AND attempt.Status = 0
          AND operation.ActionType COLLATE Latin1_General_100_BIN2 = N'process/command';

        IF @BoundOperationId IS NULL OR @BoundNodeExecutionId IS NULL OR @FrozenOperationInputHash IS NULL
            THROW 51248, 'Command approval resolver does not match an operation in the active execution chain.', 1;

        IF NOT
        (
            (@OperationStatus = 0 AND @OperationDispatchCount = 0)
            OR
            (@OperationStatus BETWEEN 1 AND 5 AND @OperationDispatchCount = 1)
        )
            THROW 51249, 'Command approval resolver found an invalid operation lifecycle state.', 1;

        /* Lock order remains Job -> RunAttempt -> Node -> Operation -> Request -> approval event -> operation event. */
        INSERT @Result
        (
            ApprovalId, JobId, RunId, RunAttemptId, NodeExecutionId, OperationId,
            OperationStatus, OperationDispatchCount,
            OperationLastLeaseOwner, OperationLastFencingToken,
            DispatchLeaseOwner, DispatchFencingToken,
            ConsumedLeaseOwner, ConsumedFencingToken, ConsumedDispatchCount,
            PersistedStatus, EffectiveStatus,
            RequestSchemaVersion,
            CommandFingerprintSchemaVersion, CommandFingerprintSha256,
            WorkspaceFingerprintSchemaVersion, WorkspaceFingerprintSha256,
            HardPolicySchemaVersion, HardPolicySha256,
            AuthorizationPolicySchemaVersion, AuthorizationPolicySha256,
            ExecutionEnvironmentSchemaVersion, ExecutionEnvironmentSha256,
            TargetEnvironmentSchemaVersion, TargetEnvironmentSha256,
            ToolArtifactSchemaVersion, ToolArtifactSha256,
            OperationInputHash, FrozenOperationInputHash, ExpiresAt, UpdatedAt, SqlNow
        )
        SELECT
            approval.ApprovalId,
            approval.JobId,
            approval.RunId,
            approval.RunAttemptId,
            approval.NodeExecutionId,
            approval.OperationId,
            @OperationStatus,
            @OperationDispatchCount,
            @OperationLastLeaseOwner,
            @OperationLastFencingToken,
            NULL,
            NULL,
            approval.ConsumedLeaseOwner,
            approval.ConsumedFencingToken,
            approval.ConsumedDispatchCount,
            approval.Status,
            CASE
                WHEN approval.Status IN (0, 1) AND approval.ExpiresAt <= @Now THEN 3
                ELSE approval.Status
            END,
            approval.RequestSchemaVersion,
            approval.CommandFingerprintSchemaVersion,
            approval.CommandFingerprintSha256,
            approval.WorkspaceFingerprintSchemaVersion,
            approval.WorkspaceFingerprintSha256,
            approval.HardPolicySchemaVersion,
            approval.HardPolicySha256,
            approval.AuthorizationPolicySchemaVersion,
            approval.AuthorizationPolicySha256,
            approval.ExecutionEnvironmentSchemaVersion,
            approval.ExecutionEnvironmentSha256,
            approval.TargetEnvironmentSchemaVersion,
            approval.TargetEnvironmentSha256,
            approval.ToolArtifactSchemaVersion,
            approval.ToolArtifactSha256,
            approval.OperationInputHash,
            @FrozenOperationInputHash,
            approval.ExpiresAt,
            approval.UpdatedAt,
            @Now
        FROM agent.AgentCommandApprovalRequests AS approval WITH
            (UPDLOCK, HOLDLOCK, INDEX(UQ_AgentCommandApprovalRequests_Operation))
        WHERE approval.OperationId = @BoundOperationId
          AND approval.JobId = @JobId
          AND approval.RunId = @RunId
          AND approval.RunAttemptId = @RunAttemptId
          AND approval.NodeExecutionId = @BoundNodeExecutionId;

        IF @OperationStatus = 0
        BEGIN
            IF EXISTS
            (
                SELECT 1
                FROM @Result
                WHERE PersistedStatus = 4
                   OR ConsumedLeaseOwner IS NOT NULL
                   OR ConsumedFencingToken IS NOT NULL
                   OR ConsumedDispatchCount IS NOT NULL
            )
                THROW 51249, 'Prepared command operation owns consumed approval state.', 1;
        END
        ELSE
        BEGIN
            SELECT
                @ApprovalId = ApprovalId,
                @PersistedStatus = PersistedStatus,
                @ConsumedLeaseOwner = ConsumedLeaseOwner,
                @ConsumedFencingToken = ConsumedFencingToken,
                @ConsumedDispatchCount = ConsumedDispatchCount
            FROM @Result;

            IF @ApprovalId IS NULL OR @PersistedStatus <> 4
               OR @ConsumedLeaseOwner IS NULL OR @ConsumedFencingToken IS NULL
               OR @ConsumedDispatchCount <> 1
                THROW 51249, 'Post-dispatch command operation does not own one consumed approval capability.', 1;

            IF NOT EXISTS
            (
                SELECT 1
                FROM agent.AgentCommandApprovalEvents WITH (UPDLOCK, HOLDLOCK)
                WHERE ApprovalId = @ApprovalId
                  AND ApprovalSequence = 3
                  AND JobId = @JobId
                  AND RunId = @RunId
                  AND RunAttemptId = @RunAttemptId
                  AND NodeExecutionId = @BoundNodeExecutionId
                  AND OperationId = @BoundOperationId
                  AND EventType COLLATE Latin1_General_100_BIN2 = N'Consumed'
                  AND FromStatus = 1
                  AND ToStatus = 4
                  AND LeaseOwner = @ConsumedLeaseOwner
                  AND FencingToken = @ConsumedFencingToken
            )
                THROW 51249, 'Consumed command approval event does not match the persisted capability.', 1;

            SELECT
                @DispatchLeaseOwner = dispatchEvent.WorkerId,
                @DispatchFencingToken = dispatchEvent.FencingToken
            FROM agent.AgentActionOperationEvents AS dispatchEvent WITH (UPDLOCK, HOLDLOCK)
            WHERE dispatchEvent.OperationId = @BoundOperationId
              AND dispatchEvent.OperationSequence = 2
              AND dispatchEvent.JobId = @JobId
              AND dispatchEvent.RunAttemptId = @RunAttemptId
              AND dispatchEvent.NodeExecutionId = @BoundNodeExecutionId
              AND dispatchEvent.EventType COLLATE Latin1_General_100_BIN2 = N'Dispatched'
              AND dispatchEvent.FromStatus = 0
              AND dispatchEvent.ToStatus = 1;

            IF @DispatchLeaseOwner IS NULL OR @DispatchFencingToken IS NULL
               OR @ConsumedLeaseOwner <> @DispatchLeaseOwner
               OR @ConsumedFencingToken <> @DispatchFencingToken
                THROW 51249, 'Consumed approval identity does not match the immutable dispatch event.', 1;

            IF @OperationStatus = 1
               AND (@OperationLastLeaseOwner <> @DispatchLeaseOwner
                    OR @OperationLastFencingToken <> @DispatchFencingToken)
                THROW 51249, 'Dispatched operation last-writer identity does not match its dispatch event.', 1;

            UPDATE @Result
            SET DispatchLeaseOwner = @DispatchLeaseOwner,
                DispatchFencingToken = @DispatchFencingToken;
        END;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT
        ApprovalId, JobId, RunId, RunAttemptId, NodeExecutionId, OperationId,
        OperationStatus, OperationDispatchCount,
        OperationLastLeaseOwner, OperationLastFencingToken,
        DispatchLeaseOwner, DispatchFencingToken,
        ConsumedLeaseOwner, ConsumedFencingToken, ConsumedDispatchCount,
        PersistedStatus, EffectiveStatus,
        RequestSchemaVersion,
        CommandFingerprintSchemaVersion, CommandFingerprintSha256,
        WorkspaceFingerprintSchemaVersion, WorkspaceFingerprintSha256,
        HardPolicySchemaVersion, HardPolicySha256,
        AuthorizationPolicySchemaVersion, AuthorizationPolicySha256,
        ExecutionEnvironmentSchemaVersion, ExecutionEnvironmentSha256,
        TargetEnvironmentSchemaVersion, TargetEnvironmentSha256,
        ToolArtifactSchemaVersion, ToolArtifactSha256,
        OperationInputHash, FrozenOperationInputHash, ExpiresAt, UpdatedAt, SqlNow
    FROM @Result;
END;
GO
CREATE OR ALTER PROCEDURE agent.LoadAgentCommandApprovalForDispatch
    @JobId uniqueidentifier,
    @RunId uniqueidentifier,
    @RunAttemptId uniqueidentifier,
    @NodeExecutionId uniqueidentifier,
    @OperationId uniqueidentifier,
    @LeaseOwner nvarchar(400),
    @FencingToken bigint
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @@TRANCOUNT = 0
        THROW 51240, 'Command approval dispatch read must participate in the caller dispatch transaction.', 1;

    IF @JobId IS NULL OR @RunId IS NULL OR @RunAttemptId IS NULL
       OR @NodeExecutionId IS NULL OR @OperationId IS NULL
       OR @LeaseOwner IS NULL OR DATALENGTH(@LeaseOwner) = 0 OR DATALENGTH(@LeaseOwner) > 400
       OR @FencingToken IS NULL OR @FencingToken <= 0
        THROW 51241, 'Command approval dispatch read input is invalid.', 1;

    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
    DECLARE @BoundOperationId uniqueidentifier;

    /*
       Fixed lock order: Job -> RunAttempt -> Node -> Operation -> Request.
       The current Job lease is the fencing authority. Child writer fields are immutable/mutable
       provenance from earlier phases and are intentionally not rebound during takeover.
    */
    SELECT @BoundOperationId = operation.OperationId
    FROM agent.AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)
    INNER JOIN agent.AgentRunAttempts AS attempt WITH (UPDLOCK, HOLDLOCK)
        ON attempt.JobId = job.JobId
       AND attempt.RunAttemptId = @RunAttemptId
       AND attempt.RunId = @RunId
    INNER JOIN agent.AgentNodeExecutions AS node WITH (UPDLOCK, HOLDLOCK)
        ON node.RunAttemptId = attempt.RunAttemptId
       AND node.NodeExecutionId = @NodeExecutionId
    INNER JOIN agent.AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)
        ON operation.NodeExecutionId = node.NodeExecutionId
       AND operation.OperationId = @OperationId
    WHERE job.JobId = @JobId
      AND job.Status = 1
      AND job.CancellationRequested = 0
      AND job.LeaseOwner = @LeaseOwner
      AND job.FencingToken = @FencingToken
      AND job.LeaseExpiresAt > @Now
      AND attempt.Status = 0
      AND operation.Status = 0
      AND operation.DispatchCount = 0
      AND operation.ActionType COLLATE Latin1_General_100_BIN2 = N'process/command';

    IF @BoundOperationId IS NULL
        THROW 51242, 'Command approval dispatch read does not match a prepared operation under the current Job lease.', 1;

    SELECT
        ApprovalId, JobId, RunId, RunAttemptId, NodeExecutionId, OperationId, Status,
        RequestSchemaVersion,
        CommandFingerprintSchemaVersion, CommandFingerprintSha256,
        WorkspaceFingerprintSchemaVersion, WorkspaceFingerprintSha256,
        HardPolicySchemaVersion, HardPolicySha256,
        AuthorizationPolicySchemaVersion, AuthorizationPolicySha256,
        ExecutionEnvironmentSchemaVersion, ExecutionEnvironmentSha256,
        TargetEnvironmentSchemaVersion, TargetEnvironmentSha256,
        ToolArtifactSchemaVersion, ToolArtifactSha256,
        OperationInputHash, ExpiresAt, UpdatedAt, @Now AS SqlNow
    FROM agent.AgentCommandApprovalRequests WITH
        (UPDLOCK, HOLDLOCK, INDEX(UQ_AgentCommandApprovalRequests_Operation))
    WHERE OperationId = @OperationId
      AND JobId = @JobId
      AND RunId = @RunId
      AND RunAttemptId = @RunAttemptId
      AND NodeExecutionId = @NodeExecutionId;
END;
GO

CREATE OR ALTER PROCEDURE agent.AssertNoAgentCommandApprovalForDispatch
    @JobId uniqueidentifier,
    @RunId uniqueidentifier,
    @RunAttemptId uniqueidentifier,
    @NodeExecutionId uniqueidentifier,
    @OperationId uniqueidentifier,
    @LeaseOwner nvarchar(400),
    @FencingToken bigint
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @@TRANCOUNT = 0
        THROW 51243, 'No-approval dispatch assertion must participate in the caller dispatch transaction.', 1;

    IF @JobId IS NULL OR @RunId IS NULL OR @RunAttemptId IS NULL
       OR @NodeExecutionId IS NULL OR @OperationId IS NULL
       OR @LeaseOwner IS NULL OR DATALENGTH(@LeaseOwner) = 0 OR DATALENGTH(@LeaseOwner) > 400
       OR @FencingToken IS NULL OR @FencingToken <= 0
        THROW 51244, 'No-approval dispatch assertion input is invalid.', 1;

    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
    DECLARE @BoundOperationId uniqueidentifier;

    /*
       Fixed lock order: Job -> RunAttempt -> Node -> Operation -> Request.
       The current Job lease is the fencing authority. Child writer fields are immutable/mutable
       provenance from earlier phases and are intentionally not rebound during takeover.
    */
    SELECT @BoundOperationId = operation.OperationId
    FROM agent.AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)
    INNER JOIN agent.AgentRunAttempts AS attempt WITH (UPDLOCK, HOLDLOCK)
        ON attempt.JobId = job.JobId
       AND attempt.RunAttemptId = @RunAttemptId
       AND attempt.RunId = @RunId
    INNER JOIN agent.AgentNodeExecutions AS node WITH (UPDLOCK, HOLDLOCK)
        ON node.RunAttemptId = attempt.RunAttemptId
       AND node.NodeExecutionId = @NodeExecutionId
    INNER JOIN agent.AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)
        ON operation.NodeExecutionId = node.NodeExecutionId
       AND operation.OperationId = @OperationId
    WHERE job.JobId = @JobId
      AND job.Status = 1
      AND job.CancellationRequested = 0
      AND job.LeaseOwner = @LeaseOwner
      AND job.FencingToken = @FencingToken
      AND job.LeaseExpiresAt > @Now
      AND attempt.Status = 0
      AND operation.Status = 0
      AND operation.DispatchCount = 0
      AND operation.ActionType COLLATE Latin1_General_100_BIN2 = N'process/command';

    IF @BoundOperationId IS NULL
        THROW 51245, 'No-approval dispatch assertion does not match a prepared operation under the current Job lease.', 1;

    IF EXISTS
    (
        SELECT 1
        FROM agent.AgentCommandApprovalRequests WITH
            (UPDLOCK, HOLDLOCK, INDEX(UQ_AgentCommandApprovalRequests_Operation))
        WHERE OperationId = @OperationId
    )
        THROW 51246, 'Prepared operation has an approval request and requires exact approval proof.', 1;

    SELECT @OperationId AS OperationId, @Now AS CheckedAt;
END;
GO

CREATE OR ALTER PROCEDURE agent.ConsumeAgentCommandApprovalForDispatch
    @ApprovalId uniqueidentifier,
    @JobId uniqueidentifier,
    @RunId uniqueidentifier,
    @RunAttemptId uniqueidentifier,
    @NodeExecutionId uniqueidentifier,
    @OperationId uniqueidentifier,
    @ExpectedStatus tinyint,
    @ExpectedUpdatedAt datetimeoffset(7),
    @LeaseOwner nvarchar(400),
    @FencingToken bigint,
    @WorkerVersion nvarchar(128)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @@TRANCOUNT = 0
        THROW 51230, 'Command approval consume must participate in the caller dispatch transaction.', 1;

    IF @ApprovalId IS NULL OR @JobId IS NULL OR @RunId IS NULL OR @RunAttemptId IS NULL
       OR @NodeExecutionId IS NULL OR @OperationId IS NULL OR @ExpectedUpdatedAt IS NULL
       OR @ExpectedStatus <> 1
       OR @LeaseOwner IS NULL OR DATALENGTH(@LeaseOwner) = 0 OR DATALENGTH(@LeaseOwner) > 400
       OR @FencingToken IS NULL OR @FencingToken <= 0
       OR @WorkerVersion IS NULL OR DATALENGTH(@WorkerVersion) = 0 OR DATALENGTH(@WorkerVersion) > 128
        THROW 51231, 'Command approval consume input or expected transition is invalid.', 1;

    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
    DECLARE @BoundOperationId uniqueidentifier;

    /*
       Fixed lock order: Job -> RunAttempt -> Node -> Operation -> Request -> Event.
       The current Job lease is the fencing authority. Child writer fields remain provenance and
       must not be rewritten merely to transfer ownership after a crash or lease expiry.
    */
    SELECT @BoundOperationId = operation.OperationId
    FROM agent.AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)
    INNER JOIN agent.AgentRunAttempts AS attempt WITH (UPDLOCK, HOLDLOCK)
        ON attempt.JobId = job.JobId
       AND attempt.RunAttemptId = @RunAttemptId
       AND attempt.RunId = @RunId
    INNER JOIN agent.AgentNodeExecutions AS node WITH (UPDLOCK, HOLDLOCK)
        ON node.RunAttemptId = attempt.RunAttemptId
       AND node.NodeExecutionId = @NodeExecutionId
    INNER JOIN agent.AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)
        ON operation.NodeExecutionId = node.NodeExecutionId
       AND operation.OperationId = @OperationId
    WHERE job.JobId = @JobId
      AND job.Status = 1
      AND job.CancellationRequested = 0
      AND job.LeaseOwner = @LeaseOwner
      AND job.FencingToken = @FencingToken
      AND job.LeaseExpiresAt > @Now
      AND attempt.Status = 0
      AND operation.Status = 0
      AND operation.DispatchCount = 0
      AND operation.ActionType COLLATE Latin1_General_100_BIN2 = N'process/command';

    IF @BoundOperationId IS NULL
        THROW 51232, 'Command approval consume does not match a prepared operation under the current Job lease.', 1;

    DECLARE @CurrentStatus tinyint;
    DECLARE @CurrentUpdatedAt datetimeoffset(7);
    DECLARE @CurrentExpiresAt datetimeoffset(7);
    DECLARE @DecisionActor nvarchar(256);
    DECLARE @DecisionTicketHash char(64);
    DECLARE @DecisionIdempotencyKeyHash char(64);

    SELECT
        @CurrentStatus = Status,
        @CurrentUpdatedAt = UpdatedAt,
        @CurrentExpiresAt = ExpiresAt,
        @DecisionActor = DecisionActor,
        @DecisionTicketHash = DecisionTicketHash,
        @DecisionIdempotencyKeyHash = DecisionIdempotencyKeyHash
    FROM agent.AgentCommandApprovalRequests WITH (UPDLOCK, HOLDLOCK)
    WHERE ApprovalId = @ApprovalId
      AND JobId = @JobId
      AND RunId = @RunId
      AND RunAttemptId = @RunAttemptId
      AND NodeExecutionId = @NodeExecutionId
      AND OperationId = @OperationId;

    IF @CurrentStatus IS NULL
        THROW 51232, 'Command approval consume does not match one granted execution chain.', 1;

    IF @CurrentStatus <> @ExpectedStatus OR @CurrentUpdatedAt <> @ExpectedUpdatedAt
        THROW 51233, 'Command approval consume state token is stale or not granted.', 1;

    IF @Now >= @CurrentExpiresAt
        THROW 51234, 'Command approval grant has expired before dispatch consume.', 1;

    UPDATE agent.AgentCommandApprovalRequests
    SET Status = 4,
        ConsumedAt = @Now,
        ConsumedLeaseOwner = @LeaseOwner,
        ConsumedFencingToken = @FencingToken,
        ConsumedDispatchCount = 1,
        UpdatedAt = @Now
    WHERE ApprovalId = @ApprovalId
      AND JobId = @JobId
      AND RunId = @RunId
      AND RunAttemptId = @RunAttemptId
      AND NodeExecutionId = @NodeExecutionId
      AND OperationId = @OperationId
      AND Status = @ExpectedStatus
      AND UpdatedAt = @ExpectedUpdatedAt
      AND ExpiresAt > @Now;

    IF @@ROWCOUNT <> 1
        THROW 51233, 'Command approval consume state token is stale or not granted.', 1;

    DECLARE @NextApprovalSequence int;
    SELECT @NextApprovalSequence = ISNULL(MAX(ApprovalSequence), 0) + 1
    FROM agent.AgentCommandApprovalEvents WITH (UPDLOCK, HOLDLOCK)
    WHERE ApprovalId = @ApprovalId;

    IF @NextApprovalSequence <> 3
        THROW 51235, 'Command approval consume event sequence is not exactly three.', 1;

    INSERT agent.AgentCommandApprovalEvents
    (
        ApprovalId, ApprovalSequence, JobId, RunId, RunAttemptId, NodeExecutionId, OperationId,
        EventType, FromStatus, ToStatus, ReasonCode, Actor,
        DecisionTicketHash, DecisionIdempotencyKeyHash,
        LeaseOwner, FencingToken, WorkerVersion, CreatedAt
    )
    VALUES
    (
        @ApprovalId, @NextApprovalSequence, @JobId, @RunId, @RunAttemptId, @NodeExecutionId, @OperationId,
        N'Consumed', @ExpectedStatus, 4, N'approval.consumed', @DecisionActor,
        @DecisionTicketHash, @DecisionIdempotencyKeyHash,
        @LeaseOwner, @FencingToken, @WorkerVersion, @Now
    );

    IF @@ROWCOUNT <> 1
        THROW 51235, 'Command approval consume event was not appended exactly once.', 1;

    SELECT
        ApprovalId, OperationId, Status, ConsumedAt, UpdatedAt,
        CAST(0 AS bit) AS IdempotentReplay
    FROM agent.AgentCommandApprovalRequests
    WHERE ApprovalId = @ApprovalId;
END;
GO

CREATE OR ALTER PROCEDURE agent.SetAgentSubmissionAdmissionMode
    @ExpectedVersion bigint,
    @NewMode tinyint,
    @ChangeTicketSha256 varchar(128),
    @ActorSha256 varchar(128)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @ExpectedVersion IS NULL OR @ExpectedVersion <= 0
        THROW 51120, 'Expected submission admission version must be positive.', 1;

    IF @NewMode IS NULL OR @NewMode NOT IN (0, 1)
        THROW 51121, 'Submission admission mode is invalid.', 1;

    IF @ChangeTicketSha256 IS NULL
       OR DATALENGTH(@ChangeTicketSha256) <> 64
       OR @ChangeTicketSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
        THROW 51122, 'Change-ticket digest must be exactly 64 lowercase hexadecimal characters.', 1;

    IF @ActorSha256 IS NULL
       OR DATALENGTH(@ActorSha256) <> 64
       OR @ActorSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
        THROW 51123, 'Actor digest must be exactly 64 lowercase hexadecimal characters.', 1;

    BEGIN TRY
        BEGIN TRANSACTION;

        DECLARE @CurrentMode tinyint;
        DECLARE @CurrentVersion bigint;
        DECLARE @CurrentUpdatedAt datetimeoffset(7);

        SELECT
            @CurrentMode = Mode,
            @CurrentVersion = Version,
            @CurrentUpdatedAt = UpdatedAt
        FROM agent.AgentSubmissionAdmissionControl WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
        WHERE ControlId = 1;

        IF @CurrentVersion IS NULL
            THROW 51124, 'Submission admission control state is unavailable.', 1;

        IF @CurrentVersion <> @ExpectedVersion
            THROW 51125, 'Submission admission control version is stale.', 1;

        IF @CurrentMode = @NewMode
            THROW 51126, 'Submission admission mode change must not be a no-op.', 1;

        IF @CurrentVersion = 9223372036854775807
            THROW 51127, 'Submission admission control version is exhausted.', 1;

        DECLARE @NewVersion bigint = @CurrentVersion + 1;
        DECLARE @ChangedAt datetimeoffset(7) = SYSUTCDATETIME();
        IF @ChangedAt <= @CurrentUpdatedAt
            SET @ChangedAt = DATEADD(NANOSECOND, 100, @CurrentUpdatedAt);

        UPDATE agent.AgentSubmissionAdmissionControl
        SET Mode = @NewMode,
            Version = @NewVersion,
            UpdatedAt = @ChangedAt
        WHERE ControlId = 1
          AND Version = @ExpectedVersion;

        IF @@ROWCOUNT <> 1
            THROW 51125, 'Submission admission control version is stale.', 1;

        INSERT agent.AgentSubmissionAdmissionEvents
            (Version, Mode, ChangedAt, ChangeTicketSha256, ActorSha256)
        VALUES
            (@NewVersion, @NewMode, @ChangedAt, @ChangeTicketSha256, @ActorSha256);

        COMMIT TRANSACTION;

        SELECT
            @NewVersion AS Version,
            @NewMode AS Mode,
            @ChangedAt AS UpdatedAt;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO

/* Minimal runtime permissions: no DDL, ownership, impersonation, role management, or DELETE. */
/* Durable TTL ledger for Git branches retained by CommitOnly approvals. The ledger stores
   only stable identities and the exact ref/object compare-delete tuple; repository paths remain in
   the protected Job approval snapshot. */
IF OBJECT_ID(N'agent.AgentRetainedGitReferences', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentRetainedGitReferences
    (
        RetentionId uniqueidentifier NOT NULL,
        JobId uniqueidentifier NOT NULL,
        RunId uniqueidentifier NOT NULL,
        RunAttemptId uniqueidentifier NOT NULL,
        WorkspaceId uniqueidentifier NOT NULL,
        WorkspaceGeneration uniqueidentifier NOT NULL,
        RepositoryIdentity char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        SourceLockIdentity nvarchar(512) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ReferenceName nvarchar(768) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ExpectedObjectId varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ExpiresAt datetimeoffset(7) NOT NULL,
        Status tinyint NOT NULL,
        Revision bigint NOT NULL,
        AttemptCount int NOT NULL,
        NextAttemptAt datetimeoffset(7) NOT NULL,
        LastFailureCode nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        CreatedAt datetimeoffset(7) NOT NULL,
        UpdatedAt datetimeoffset(7) NOT NULL,
        DispatchedAt datetimeoffset(7) NULL,
        CompletedAt datetimeoffset(7) NULL,
        ManualRecoveryAt datetimeoffset(7) NULL,
        CONSTRAINT PK_AgentRetainedGitReferences PRIMARY KEY CLUSTERED (RetentionId),
        CONSTRAINT FK_AgentRetainedGitReferences_Job FOREIGN KEY (JobId)
            REFERENCES agent.AgentJobs(JobId),
        CONSTRAINT UQ_AgentRetainedGitReferences_WorkspaceGeneration
            UNIQUE NONCLUSTERED (WorkspaceId, WorkspaceGeneration),
        CONSTRAINT FK_AgentRetainedGitReferences_RunAttempt
            FOREIGN KEY (RunAttemptId, JobId, RunId)
            REFERENCES agent.AgentRunAttempts(RunAttemptId, JobId, RunId),
        CONSTRAINT FK_AgentRetainedGitReferences_Workspace FOREIGN KEY (WorkspaceId)
            REFERENCES agent.AgentWorkspaceCheckpoints(WorkspaceId),
        CONSTRAINT CK_AgentRetainedGitReferences_Identity CHECK
        (
            RetentionId <> '00000000-0000-0000-0000-000000000000' AND
            JobId <> '00000000-0000-0000-0000-000000000000' AND
            RunId <> '00000000-0000-0000-0000-000000000000' AND
            RunAttemptId <> '00000000-0000-0000-0000-000000000000' AND
            WorkspaceId <> '00000000-0000-0000-0000-000000000000' AND
            WorkspaceGeneration <> '00000000-0000-0000-0000-000000000000' AND
            RepositoryIdentity NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            NULLIF(LTRIM(RTRIM(SourceLockIdentity)), N'') IS NOT NULL AND
            PATINDEX(N'%[' + NCHAR(1) + N'-' + NCHAR(31) + NCHAR(127) + N']%',
                SourceLockIdentity COLLATE Latin1_General_100_BIN2) = 0
        ),
        CONSTRAINT CK_AgentRetainedGitReferences_Status CHECK (Status BETWEEN 0 AND 3),
        CONSTRAINT CK_AgentRetainedGitReferences_Revision CHECK (Revision >= 0),
        CONSTRAINT CK_AgentRetainedGitReferences_Attempts CHECK (AttemptCount >= 0),
        CONSTRAINT CK_AgentRetainedGitReferences_Reference CHECK
        (
            ReferenceName LIKE N'refs/heads/%' COLLATE Latin1_General_100_BIN2 AND
            LEN(ReferenceName) BETWEEN 12 AND 768 AND
            ReferenceName NOT LIKE N'%..%' COLLATE Latin1_General_100_BIN2 AND
            ReferenceName NOT LIKE N'%@{%' COLLATE Latin1_General_100_BIN2 AND
            ReferenceName NOT LIKE N'%//%' COLLATE Latin1_General_100_BIN2 AND
            ReferenceName NOT LIKE N'%/.%' COLLATE Latin1_General_100_BIN2 AND
            LOWER(ReferenceName) NOT LIKE N'%.lock/%' COLLATE Latin1_General_100_BIN2 AND
            LOWER(ReferenceName) NOT LIKE N'%.lock' COLLATE Latin1_General_100_BIN2 AND
            RIGHT(ReferenceName, 1) NOT IN (N'.', N'/') AND
            PATINDEX(N'%[' + NCHAR(1) + N'-' + NCHAR(32) + N']%',
                ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(NCHAR(127), ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(N'~', ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(N'^', ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(N':', ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(N'?', ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(N'*', ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(N'[', ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(N'\', ReferenceName COLLATE Latin1_General_100_BIN2) = 0
        ),
        CONSTRAINT CK_AgentRetainedGitReferences_ObjectId CHECK
        (
            LEN(ExpectedObjectId) IN (40, 64)
            AND ExpectedObjectId NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        ),
        CONSTRAINT CK_AgentRetainedGitReferences_Time CHECK
        (
            CreatedAt < ExpiresAt AND UpdatedAt >= CreatedAt AND NextAttemptAt >= CreatedAt
        ),
        CONSTRAINT CK_AgentRetainedGitReferences_Lifecycle CHECK
        (
            (Status = 0 AND DispatchedAt IS NULL AND CompletedAt IS NULL AND ManualRecoveryAt IS NULL)
            OR
            (Status = 1 AND DispatchedAt IS NOT NULL AND CompletedAt IS NULL AND ManualRecoveryAt IS NULL)
            OR
            (Status = 2 AND DispatchedAt IS NOT NULL AND CompletedAt IS NOT NULL AND ManualRecoveryAt IS NULL)
            OR
            (Status = 3 AND CompletedAt IS NULL AND ManualRecoveryAt IS NOT NULL AND LastFailureCode IS NOT NULL)
        )
    );
END
ELSE
BEGIN
    /* Existing durable ledgers are never reshaped implicitly. In particular, changing the
       failure-code collation can require a schema-modification lock and dependent-constraint
       review. Drain/fence Workers, back up the database, run the approved manual migration,
       and then rerun this deployment script. */
    IF NOT EXISTS
    (
        SELECT 1
        FROM sys.schemas AS s
        INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
        INNER JOIN sys.columns AS c ON c.object_id = t.object_id
        INNER JOIN sys.types AS ty ON ty.user_type_id = c.user_type_id
        WHERE s.name = N'agent'
          AND t.name = N'AgentRetainedGitReferences'
          AND c.name = N'LastFailureCode'
          AND ty.name = N'nvarchar'
          AND ty.is_user_defined = 0
          AND c.max_length = 256
          AND c.scale = 0
          AND c.is_nullable = 1
          AND c.is_computed = 0
          AND c.collation_name = N'Latin1_General_100_BIN2'
    )
        THROW 51420, 'AgentRetainedGitReferences.LastFailureCode schema drift requires an approved manual migration before deployment can continue.', 1;
END;
GO

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'agent.AgentRetainedGitReferences')
      AND name = N'IX_AgentRetainedGitReferences_Ready'
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_AgentRetainedGitReferences_Ready
        ON agent.AgentRetainedGitReferences(Status, NextAttemptAt, RetentionId)
        INCLUDE (Revision, AttemptCount, JobId, RunId, RunAttemptId, WorkspaceId,
                 WorkspaceGeneration, ExpiresAt, UpdatedAt);
END;
GO

CREATE OR ALTER PROCEDURE agent.RegisterRetainedGitReference
    @RetentionId uniqueidentifier,
    @JobId uniqueidentifier,
    @RunId uniqueidentifier,
    @RunAttemptId uniqueidentifier,
    @WorkspaceId uniqueidentifier,
    @WorkspaceGeneration uniqueidentifier,
    @RepositoryIdentity char(64),
    @SourceLockIdentity nvarchar(512),
    @ReferenceName nvarchar(768),
    @ExpectedObjectId varchar(64),
    @ExpiresAt datetimeoffset(7),
    @CreatedAt datetimeoffset(7)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF @RetentionId = '00000000-0000-0000-0000-000000000000'
       OR @JobId = '00000000-0000-0000-0000-000000000000'
       OR @RunId = '00000000-0000-0000-0000-000000000000'
       OR @RunAttemptId = '00000000-0000-0000-0000-000000000000'
       OR @WorkspaceId = '00000000-0000-0000-0000-000000000000'
       OR @WorkspaceGeneration = '00000000-0000-0000-0000-000000000000'
       OR @RepositoryIdentity LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
       OR NULLIF(LTRIM(RTRIM(@SourceLockIdentity)), N'') IS NULL
       OR PATINDEX(N'%[' + NCHAR(1) + N'-' + NCHAR(31) + NCHAR(127) + N']%',
            @SourceLockIdentity COLLATE Latin1_General_100_BIN2) <> 0
       OR @ReferenceName NOT LIKE N'refs/heads/%' COLLATE Latin1_General_100_BIN2
       OR LEN(@ReferenceName) NOT BETWEEN 12 AND 768
       OR @ReferenceName LIKE N'%..%' COLLATE Latin1_General_100_BIN2
       OR @ReferenceName LIKE N'%@{%' COLLATE Latin1_General_100_BIN2
       OR @ReferenceName LIKE N'%//%' COLLATE Latin1_General_100_BIN2
       OR @ReferenceName LIKE N'%/.%' COLLATE Latin1_General_100_BIN2
       OR LOWER(@ReferenceName) LIKE N'%.lock/%' COLLATE Latin1_General_100_BIN2
       OR LOWER(@ReferenceName) LIKE N'%.lock' COLLATE Latin1_General_100_BIN2
       OR RIGHT(@ReferenceName, 1) IN (N'.', N'/')
       OR PATINDEX(N'%[' + NCHAR(1) + N'-' + NCHAR(32) + N']%',
            @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0
       OR CHARINDEX(NCHAR(127), @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0
       OR CHARINDEX(N'~', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0
       OR CHARINDEX(N'^', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0
       OR CHARINDEX(N':', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0
       OR CHARINDEX(N'?', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0
       OR CHARINDEX(N'*', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0
       OR CHARINDEX(N'[', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0
       OR CHARINDEX(N'\', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0
       OR LEN(@ExpectedObjectId) NOT IN (40, 64)
       OR @ExpectedObjectId LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
       OR @ExpiresAt <= @CreatedAt
        THROW 51260, 'Retained Git reference registration contract is invalid.', 1;

    DECLARE @IdempotentReplay bit = 0;
    BEGIN TRANSACTION;

    IF NOT EXISTS
    (
        SELECT 1
        FROM agent.AgentWorkspaceCheckpoints WITH (UPDLOCK, HOLDLOCK)
        WHERE WorkspaceId = @WorkspaceId
          AND JobId = @JobId
          AND RunId = @RunId
          AND RunAttemptId = @RunAttemptId
          AND Generation = @WorkspaceGeneration
          AND RepositoryIdentity = @RepositoryIdentity COLLATE Latin1_General_100_BIN2
          AND N'refs/heads/' + TemporaryBranch = @ReferenceName COLLATE Latin1_General_100_BIN2
          AND CleanupMode = 1
          AND CleanupBranchHeadObjectId = @ExpectedObjectId COLLATE Latin1_General_100_BIN2
          AND State = 3
    )
        THROW 51261, 'Retained Git reference does not match a cleaned preserved workspace.', 1;

    IF EXISTS
    (
        SELECT 1 FROM agent.AgentRetainedGitReferences WITH (UPDLOCK, HOLDLOCK)
        WHERE RetentionId = @RetentionId
    )
    BEGIN
        IF NOT EXISTS
        (
            SELECT 1 FROM agent.AgentRetainedGitReferences
            WHERE RetentionId = @RetentionId
              AND JobId = @JobId AND RunId = @RunId AND RunAttemptId = @RunAttemptId
              AND WorkspaceId = @WorkspaceId AND WorkspaceGeneration = @WorkspaceGeneration
              AND RepositoryIdentity = @RepositoryIdentity COLLATE Latin1_General_100_BIN2
              AND SourceLockIdentity = @SourceLockIdentity COLLATE Latin1_General_100_BIN2
              AND ReferenceName = @ReferenceName COLLATE Latin1_General_100_BIN2
              AND ExpectedObjectId = @ExpectedObjectId COLLATE Latin1_General_100_BIN2
              AND ExpiresAt = @ExpiresAt AND CreatedAt = @CreatedAt
        )
            THROW 51262, 'Retained Git reference registration replay drifted.', 1;
        SET @IdempotentReplay = 1;
    END
    ELSE
    BEGIN
        INSERT agent.AgentRetainedGitReferences
        (
            RetentionId, JobId, RunId, RunAttemptId, WorkspaceId, WorkspaceGeneration,
            RepositoryIdentity, SourceLockIdentity, ReferenceName, ExpectedObjectId,
            ExpiresAt, Status, Revision, AttemptCount, NextAttemptAt, LastFailureCode,
            CreatedAt, UpdatedAt, DispatchedAt, CompletedAt, ManualRecoveryAt
        )
        VALUES
        (
            @RetentionId, @JobId, @RunId, @RunAttemptId, @WorkspaceId, @WorkspaceGeneration,
            @RepositoryIdentity, @SourceLockIdentity, @ReferenceName, @ExpectedObjectId,
            @ExpiresAt, 0, 0, 0, @ExpiresAt, NULL, @CreatedAt, @CreatedAt, NULL, NULL, NULL
        );
    END;

    SELECT RetentionId, JobId, RunId, RunAttemptId, WorkspaceId, WorkspaceGeneration,
           RepositoryIdentity, SourceLockIdentity, ReferenceName, ExpectedObjectId, ExpiresAt,
           CreatedAt, Status, Revision, AttemptCount, NextAttemptAt, LastFailureCode,
           UpdatedAt, DispatchedAt, CompletedAt, ManualRecoveryAt,
           @IdempotentReplay AS IdempotentReplay
    FROM agent.AgentRetainedGitReferences
    WHERE RetentionId = @RetentionId;
    COMMIT TRANSACTION;
END;
GO

CREATE OR ALTER PROCEDURE agent.ListReadyRetainedGitReferences
    @Now datetimeoffset(7),
    @AfterReadyAt datetimeoffset(7) = NULL,
    @AfterRetentionId uniqueidentifier = NULL,
    @PageSize int
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @DatabaseNow datetimeoffset(7) = SYSUTCDATETIME();
    IF @PageSize < 1 OR @PageSize > 500
       OR ((@AfterReadyAt IS NULL AND @AfterRetentionId IS NOT NULL)
           OR (@AfterReadyAt IS NOT NULL AND @AfterRetentionId IS NULL))
        THROW 51263, 'Retained Git reference list contract is invalid.', 1;

    SELECT TOP (@PageSize)
           RetentionId, JobId, RunId, RunAttemptId, WorkspaceId, WorkspaceGeneration,
           RepositoryIdentity, SourceLockIdentity, ReferenceName, ExpectedObjectId, ExpiresAt,
           CreatedAt, Status, Revision, AttemptCount, NextAttemptAt, LastFailureCode,
           UpdatedAt, DispatchedAt, CompletedAt, ManualRecoveryAt, @DatabaseNow AS ObservedAt
    FROM agent.AgentRetainedGitReferences WITH (READPAST)
    WHERE Status IN (0, 1)
      AND NextAttemptAt <= @DatabaseNow
      AND (@AfterReadyAt IS NULL OR NextAttemptAt > @AfterReadyAt
           OR (NextAttemptAt = @AfterReadyAt AND RetentionId > @AfterRetentionId))
    ORDER BY NextAttemptAt, RetentionId;
END;
GO

CREATE OR ALTER PROCEDURE agent.ClaimRetainedGitReferenceDeletion
    @RetentionId uniqueidentifier,
    @ExpectedRevision bigint,
    @Now datetimeoffset(7),
    @DispatchRecoveryAt datetimeoffset(7)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @DatabaseNow datetimeoffset(7) = SYSUTCDATETIME();
    DECLARE @RecoveryDelaySeconds bigint = DATEDIFF_BIG(SECOND, @Now, @DispatchRecoveryAt);
    IF @ExpectedRevision < 0 OR @RecoveryDelaySeconds < 1 OR @RecoveryDelaySeconds > 86400
        THROW 51264, 'Retained Git reference claim contract is invalid.', 1;
    DECLARE @DatabaseRecoveryAt datetimeoffset(7) =
        DATEADD(SECOND, CONVERT(int, @RecoveryDelaySeconds), @DatabaseNow);

    DECLARE @Claimed TABLE (RetentionId uniqueidentifier NOT NULL);
    UPDATE agent.AgentRetainedGitReferences WITH (UPDLOCK, ROWLOCK)
       SET Status = 1, Revision = Revision + 1, AttemptCount = AttemptCount + 1,
           NextAttemptAt = @DatabaseRecoveryAt, LastFailureCode = NULL,
           UpdatedAt = @DatabaseNow, DispatchedAt = @DatabaseNow
       OUTPUT inserted.RetentionId INTO @Claimed(RetentionId)
     WHERE RetentionId = @RetentionId
       AND Revision = @ExpectedRevision
       AND Status IN (0, 1)
       AND NextAttemptAt <= @DatabaseNow;

    SELECT r.RetentionId, r.JobId, r.RunId, r.RunAttemptId, r.WorkspaceId, r.WorkspaceGeneration,
           r.RepositoryIdentity, r.SourceLockIdentity, r.ReferenceName, r.ExpectedObjectId, r.ExpiresAt,
           r.CreatedAt, r.Status, r.Revision, r.AttemptCount, r.NextAttemptAt, r.LastFailureCode,
           r.UpdatedAt, r.DispatchedAt, r.CompletedAt, r.ManualRecoveryAt
    FROM agent.AgentRetainedGitReferences r
    INNER JOIN @Claimed c ON c.RetentionId = r.RetentionId;
END;
GO

CREATE OR ALTER PROCEDURE agent.ScheduleRetainedGitReferenceRetry
    @RetentionId uniqueidentifier,
    @ExpectedRevision bigint,
    @Now datetimeoffset(7),
    @Code nvarchar(128),
    @NextAttemptAt datetimeoffset(7)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @DatabaseNow datetimeoffset(7) = SYSUTCDATETIME();
    DECLARE @RetryDelaySeconds bigint = DATEDIFF_BIG(SECOND, @Now, @NextAttemptAt);
    IF @ExpectedRevision < 0 OR @RetryDelaySeconds < 1 OR @RetryDelaySeconds > 86400
       OR NULLIF(LTRIM(RTRIM(@Code)), N'') IS NULL
        THROW 51265, 'Retained Git reference retry contract is invalid.', 1;
    DECLARE @DatabaseNextAttemptAt datetimeoffset(7) =
        DATEADD(SECOND, CONVERT(int, @RetryDelaySeconds), @DatabaseNow);
    UPDATE agent.AgentRetainedGitReferences WITH (UPDLOCK, ROWLOCK)
       SET Revision = Revision + 1, NextAttemptAt = @DatabaseNextAttemptAt,
           LastFailureCode = @Code, UpdatedAt = @DatabaseNow
     WHERE RetentionId = @RetentionId AND Revision = @ExpectedRevision AND Status = 1;
    SELECT CONVERT(bit, CASE WHEN @@ROWCOUNT = 1 THEN 1 ELSE 0 END) AS Transitioned;
END;
GO

CREATE OR ALTER PROCEDURE agent.CompleteRetainedGitReferenceDeletion
    @RetentionId uniqueidentifier,
    @ExpectedRevision bigint,
    @Now datetimeoffset(7),
    @Code nvarchar(128)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @DatabaseNow datetimeoffset(7) = SYSUTCDATETIME();
    IF @ExpectedRevision < 0 OR NULLIF(LTRIM(RTRIM(@Code)), N'') IS NULL
        THROW 51266, 'Retained Git reference completion contract is invalid.', 1;
    UPDATE agent.AgentRetainedGitReferences WITH (UPDLOCK, ROWLOCK)
       SET Status = 2, Revision = Revision + 1, LastFailureCode = @Code,
           UpdatedAt = @DatabaseNow, CompletedAt = @DatabaseNow
     WHERE RetentionId = @RetentionId AND Revision = @ExpectedRevision AND Status = 1;
    SELECT CONVERT(bit, CASE WHEN @@ROWCOUNT = 1 THEN 1 ELSE 0 END) AS Transitioned;
END;
GO

CREATE OR ALTER PROCEDURE agent.MarkRetainedGitReferenceManualRecovery
    @RetentionId uniqueidentifier,
    @ExpectedRevision bigint,
    @Now datetimeoffset(7),
    @Code nvarchar(128)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @DatabaseNow datetimeoffset(7) = SYSUTCDATETIME();
    IF @ExpectedRevision < 0 OR NULLIF(LTRIM(RTRIM(@Code)), N'') IS NULL
        THROW 51267, 'Retained Git reference manual-recovery contract is invalid.', 1;
    UPDATE agent.AgentRetainedGitReferences WITH (UPDLOCK, ROWLOCK)
       SET Status = 3, Revision = Revision + 1, LastFailureCode = @Code,
           UpdatedAt = @DatabaseNow, ManualRecoveryAt = @DatabaseNow
     WHERE RetentionId = @RetentionId AND Revision = @ExpectedRevision AND Status IN (0, 1);
    SELECT CONVERT(bit, CASE WHEN @@ROWCOUNT = 1 THEN 1 ELSE 0 END) AS Transitioned;
END;
GO

CREATE OR ALTER PROCEDURE agent.GetRetainedGitReferenceHealth
    @Now datetimeoffset(7),
    @ReadyCountLimit int
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @DatabaseNow datetimeoffset(7) = SYSUTCDATETIME();
    IF @ReadyCountLimit < 1 OR @ReadyCountLimit > 1000001
        THROW 51268, 'Retained Git reference health contract is invalid.', 1;
    DECLARE @ReadyCount int =
    (
        SELECT COUNT(*) FROM
        (
            SELECT TOP (@ReadyCountLimit) RetentionId
            FROM agent.AgentRetainedGitReferences WITH (READPAST)
            WHERE Status IN (0, 1) AND NextAttemptAt <= @DatabaseNow
        ) ready
    );
    DECLARE @ManualRecoveryCount int =
    (
        SELECT COUNT(*) FROM
        (
            SELECT TOP (@ReadyCountLimit) RetentionId
            FROM agent.AgentRetainedGitReferences WITH (READPAST)
            WHERE Status = 3
        ) manual
    );
    DECLARE @OldestReadyAt datetimeoffset(7) =
    (
        SELECT MIN(NextAttemptAt)
        FROM agent.AgentRetainedGitReferences WITH (READPAST)
        WHERE Status IN (0, 1) AND NextAttemptAt <= @DatabaseNow
    );
    SELECT @ReadyCount AS ReadyCount, @ManualRecoveryCount AS ManualRecoveryCount,
           @OldestReadyAt AS OldestReadyAt, @DatabaseNow AS ObservedAt;
END;
GO

/* Append-only, operator-authenticated evidence for fenced CommitRetention ManualRecovery actions. */
IF OBJECT_ID(N'agent.AgentRetainedGitReferenceRecoveries', N'U') IS NULL
BEGIN
    CREATE TABLE agent.AgentRetainedGitReferenceRecoveries
    (
        RecoveryId uniqueidentifier NOT NULL,
        RetentionId uniqueidentifier NOT NULL,
        ApprovalEnvelopeSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ExpectedRevision bigint NOT NULL,
        JobId uniqueidentifier NOT NULL,
        RunId uniqueidentifier NOT NULL,
        RunAttemptId uniqueidentifier NOT NULL,
        WorkspaceId uniqueidentifier NOT NULL,
        WorkspaceGeneration uniqueidentifier NOT NULL,
        RepositoryIdentity char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        SourceLockIdentity nvarchar(512) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ReferenceName nvarchar(768) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ExpectedObjectId varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ExpectedAdmissionControlVersion bigint NOT NULL,
        RecoveryContractVersion smallint NOT NULL,
        TransportVersion varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        HandlerVersion varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ReplayManifestSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        AdmissionFreezeEvidenceSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        WorkerDrainEvidenceSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        WorkerFenceEvidenceSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ApprovalEvidenceSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ChangeTicketSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ActorSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        ApprovalIssuedAt datetimeoffset(7) NOT NULL,
        ApprovalExpiresAt datetimeoffset(7) NOT NULL,
        BeforeStatus tinyint NOT NULL,
        BeforeObjectId varchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        DeleteStatus tinyint NOT NULL,
        AfterStatus tinyint NOT NULL,
        AfterObjectId varchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        OutcomeCode nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        Completed bit NOT NULL,
        ResultingRevision bigint NOT NULL,
        ResultingStatus tinyint NOT NULL,
        RecordedAt datetimeoffset(7) NOT NULL,
        CONSTRAINT PK_AgentRetainedGitReferenceRecoveries PRIMARY KEY CLUSTERED (RecoveryId),
        CONSTRAINT UQ_AgentRetainedGitReferenceRecoveries_RetentionRevision
            UNIQUE NONCLUSTERED (RetentionId, ExpectedRevision),
        CONSTRAINT FK_AgentRetainedGitReferenceRecoveries_Retention FOREIGN KEY (RetentionId)
            REFERENCES agent.AgentRetainedGitReferences(RetentionId),
        CONSTRAINT CK_AgentRetainedGitReferenceRecoveries_Identity CHECK
        (
            RecoveryId <> '00000000-0000-0000-0000-000000000000' AND
            RetentionId <> '00000000-0000-0000-0000-000000000000' AND
            JobId <> '00000000-0000-0000-0000-000000000000' AND
            RunId <> '00000000-0000-0000-0000-000000000000' AND
            RunAttemptId <> '00000000-0000-0000-0000-000000000000' AND
            WorkspaceId <> '00000000-0000-0000-0000-000000000000' AND
            WorkspaceGeneration <> '00000000-0000-0000-000000000000' AND
            ExpectedRevision >= 0 AND ExpectedAdmissionControlVersion >= 1 AND
            RecoveryContractVersion = 1 AND
            NULLIF(LTRIM(RTRIM(SourceLockIdentity)), N'') IS NOT NULL AND
            PATINDEX(N'%[' + NCHAR(1) + N'-' + NCHAR(31) + NCHAR(127) + N']%',
                SourceLockIdentity COLLATE Latin1_General_100_BIN2) = 0
        ),
        CONSTRAINT CK_AgentRetainedGitReferenceRecoveries_Digests CHECK
        (
            RepositoryIdentity NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            ApprovalEnvelopeSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            ReplayManifestSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            AdmissionFreezeEvidenceSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            WorkerDrainEvidenceSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            WorkerFenceEvidenceSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            ApprovalEvidenceSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            ChangeTicketSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            ActorSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            LEN(ExpectedObjectId) IN (40, 64) AND
            ExpectedObjectId NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        ),
        CONSTRAINT CK_AgentRetainedGitReferenceRecoveries_Reference CHECK
        (
            ReferenceName LIKE N'refs/heads/%' COLLATE Latin1_General_100_BIN2 AND
            LEN(ReferenceName) BETWEEN 12 AND 768 AND
            ReferenceName NOT LIKE N'%..%' COLLATE Latin1_General_100_BIN2 AND
            ReferenceName NOT LIKE N'%@{%' COLLATE Latin1_General_100_BIN2 AND
            ReferenceName NOT LIKE N'%//%' COLLATE Latin1_General_100_BIN2 AND
            ReferenceName NOT LIKE N'%/.%' COLLATE Latin1_General_100_BIN2 AND
            LOWER(ReferenceName) NOT LIKE N'%.lock/%' COLLATE Latin1_General_100_BIN2 AND
            LOWER(ReferenceName) NOT LIKE N'%.lock' COLLATE Latin1_General_100_BIN2 AND
            RIGHT(ReferenceName, 1) NOT IN (N'.', N'/') AND
            PATINDEX(N'%[' + NCHAR(1) + N'-' + NCHAR(32) + N']%',
                ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(NCHAR(127), ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(N'~', ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(N'^', ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(N':', ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(N'?', ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(N'*', ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(N'[', ReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
            CHARINDEX(N'\', ReferenceName COLLATE Latin1_General_100_BIN2) = 0
        ),
        CONSTRAINT CK_AgentRetainedGitReferenceRecoveries_Observation CHECK
        (
            BeforeStatus BETWEEN 0 AND 3 AND AfterStatus BETWEEN 0 AND 3 AND
            DeleteStatus BETWEEN 0 AND 5 AND
            (BeforeStatus = 2 AND BeforeObjectId IS NOT NULL OR
                BeforeStatus <> 2 AND BeforeObjectId IS NULL) AND
            (AfterStatus = 2 AND AfterObjectId IS NOT NULL OR
                AfterStatus <> 2 AND AfterObjectId IS NULL) AND
            (BeforeObjectId IS NULL OR
                LEN(BeforeObjectId) IN (40, 64) AND
                BeforeObjectId NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (AfterObjectId IS NULL OR
                LEN(AfterObjectId) IN (40, 64) AND
                AfterObjectId NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)
        ),
        CONSTRAINT CK_AgentRetainedGitReferenceRecoveries_Outcome CHECK
        (
            OutcomeCode IN
            (
                N'reference-already-missing', N'reference-deleted', N'reference-moved',
                N'repository-safety-check-failed', N'reference-inspection-failed',
                N'delete-conflict', N'delete-command-failed',
                N'delete-outcome-indeterminate', N'delete-outcome-unverified'
            ) AND
            ResultingRevision = ExpectedRevision + 1 AND
            ((Completed = 1 AND ResultingStatus = 2 AND AfterStatus = 1 AND
                OutcomeCode IN (N'reference-already-missing', N'reference-deleted')) OR
             (Completed = 0 AND ResultingStatus = 3 AND
                OutcomeCode NOT IN (N'reference-already-missing', N'reference-deleted')))
        ),
        CONSTRAINT CK_AgentRetainedGitReferenceRecoveries_Time CHECK
        (
            ApprovalIssuedAt < ApprovalExpiresAt AND
            DATEDIFF_BIG(SECOND, ApprovalIssuedAt, ApprovalExpiresAt) BETWEEN 1 AND 86400 AND
            RecordedAt >= ApprovalIssuedAt
        )
    );
END;
GO

CREATE OR ALTER TRIGGER agent.TR_AgentRetainedGitReferenceRecoveries_Immutable
ON agent.AgentRetainedGitReferenceRecoveries
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 51430, 'Commit-retention recovery evidence is append-only.', 1;
END;
GO

CREATE OR ALTER PROCEDURE agent.GetRetainedGitReferenceForRecovery
    @RecoveryId uniqueidentifier,
    @RetentionId uniqueidentifier,
    @ExpectedRevision bigint,
    @JobId uniqueidentifier,
    @RunId uniqueidentifier,
    @RunAttemptId uniqueidentifier,
    @WorkspaceId uniqueidentifier,
    @WorkspaceGeneration uniqueidentifier,
    @RepositoryIdentity char(64),
    @SourceLockIdentity nvarchar(512),
    @ReferenceName nvarchar(768),
    @ExpectedObjectId varchar(64),
    @ExpectedAdmissionControlVersion bigint,
    @RecoveryContractVersion smallint,
    @TransportVersion varchar(64),
    @HandlerVersion varchar(64),
    @ReplayManifestSha256 char(64),
    @ApprovalEnvelopeSha256 char(64),
    @AdmissionFreezeEvidenceSha256 char(64),
    @WorkerDrainEvidenceSha256 char(64),
    @WorkerFenceEvidenceSha256 char(64),
    @ApprovalEvidenceSha256 char(64),
    @ChangeTicketSha256 char(64),
    @ActorSha256 char(64),
    @ApprovalIssuedAt datetimeoffset(7),
    @ApprovalExpiresAt datetimeoffset(7),
    @SourceLockResource nvarchar(255)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
    DECLARE @DatabaseNow datetimeoffset(7) = SYSUTCDATETIME();

    IF @RecoveryId IS NULL OR @RecoveryId = '00000000-0000-0000-0000-000000000000' OR
       @RetentionId IS NULL OR @RetentionId = '00000000-0000-0000-0000-000000000000' OR
       @JobId IS NULL OR @JobId = '00000000-0000-0000-0000-000000000000' OR
       @RunId IS NULL OR @RunId = '00000000-0000-0000-0000-000000000000' OR
       @RunAttemptId IS NULL OR @RunAttemptId = '00000000-0000-0000-0000-000000000000' OR
       @WorkspaceId IS NULL OR @WorkspaceId = '00000000-0000-0000-0000-000000000000' OR
       @WorkspaceGeneration IS NULL OR @WorkspaceGeneration = '00000000-0000-0000-0000-000000000000' OR
       @ExpectedRevision IS NULL OR @ExpectedRevision < 0 OR
       @ExpectedAdmissionControlVersion IS NULL OR @ExpectedAdmissionControlVersion < 1 OR
       @RecoveryContractVersion IS NULL OR @RecoveryContractVersion <> 1 OR
       @TransportVersion IS NULL OR @TransportVersion <> 'openai-transport/v8' OR
       @HandlerVersion IS NULL OR @HandlerVersion <> 'semantic-kernel-json/v10' OR
       @ReplayManifestSha256 IS NULL OR
       @ReplayManifestSha256 <> 'bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec' OR
       @RepositoryIdentity IS NULL OR
       @RepositoryIdentity LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @ApprovalEnvelopeSha256 IS NULL OR
       @ApprovalEnvelopeSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @AdmissionFreezeEvidenceSha256 IS NULL OR
       @AdmissionFreezeEvidenceSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @WorkerDrainEvidenceSha256 IS NULL OR
       @WorkerDrainEvidenceSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @WorkerFenceEvidenceSha256 IS NULL OR
       @WorkerFenceEvidenceSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @ApprovalEvidenceSha256 IS NULL OR
       @ApprovalEvidenceSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @ChangeTicketSha256 IS NULL OR
       @ChangeTicketSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @ActorSha256 IS NULL OR
       @ActorSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @ExpectedObjectId IS NULL OR LEN(@ExpectedObjectId) NOT IN (40, 64) OR
       @ExpectedObjectId LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       NULLIF(LTRIM(RTRIM(@SourceLockIdentity)), N'') IS NULL OR
       @SourceLockIdentity <> LTRIM(RTRIM(@SourceLockIdentity)) COLLATE Latin1_General_100_BIN2 OR
       PATINDEX(N'%[' + NCHAR(1) + N'-' + NCHAR(31) + NCHAR(127) + N']%',
           @SourceLockIdentity COLLATE Latin1_General_100_BIN2) <> 0 OR
       @ReferenceName IS NULL OR
       @ReferenceName NOT LIKE N'refs/heads/%' COLLATE Latin1_General_100_BIN2 OR
       LEN(@ReferenceName) NOT BETWEEN 12 AND 768 OR
       @ReferenceName LIKE N'%..%' COLLATE Latin1_General_100_BIN2 OR
       @ReferenceName LIKE N'%@{%' COLLATE Latin1_General_100_BIN2 OR
       @ReferenceName LIKE N'%//%' COLLATE Latin1_General_100_BIN2 OR
       @ReferenceName LIKE N'%/.%' COLLATE Latin1_General_100_BIN2 OR
       LOWER(@ReferenceName) LIKE N'%.lock/%' COLLATE Latin1_General_100_BIN2 OR
       LOWER(@ReferenceName) LIKE N'%.lock' COLLATE Latin1_General_100_BIN2 OR
       RIGHT(@ReferenceName, 1) IN (N'.', N'/') OR
       PATINDEX(N'%[' + NCHAR(1) + N'-' + NCHAR(32) + N']%',
           @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(NCHAR(127), @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(N'~', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(N'^', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(N':', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(N'?', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(N'*', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(N'[', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(N'\', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       @ApprovalIssuedAt IS NULL OR @ApprovalExpiresAt IS NULL OR
       @ApprovalIssuedAt >= @ApprovalExpiresAt OR
       DATEDIFF_BIG(SECOND, @ApprovalIssuedAt, @ApprovalExpiresAt) NOT BETWEEN 1 AND 86400 OR
       @ApprovalIssuedAt > @DatabaseNow OR @DatabaseNow >= @ApprovalExpiresAt
        THROW 51433, 'The commit-retention recovery approval contract is invalid or expired.', 1;

    IF @SourceLockResource IS NULL OR
       @SourceLockResource NOT LIKE N'coding-agent:source:v2:[0-9a-f][0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       LEN(@SourceLockResource) <> 87 OR
       SUBSTRING(@SourceLockResource, 24, 64) LIKE N'%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        THROW 51432, 'The source mutation application-lock resource is invalid.', 1;

    DECLARE @ExpectedSourceLockResource nvarchar(255) =
        N'coding-agent:source:v2:' +
        CONVERT(nvarchar(64), LOWER(CONVERT(varchar(64), HASHBYTES(
            'SHA2_256',
            CONVERT(varbinary(max), CONVERT(varchar(max),
                (N'explicit' + NCHAR(0) + @SourceLockIdentity)
                    COLLATE Latin1_General_100_BIN2_UTF8))), 2)));
    IF @SourceLockResource <> @ExpectedSourceLockResource COLLATE Latin1_General_100_BIN2
        THROW 51432, 'The source mutation application-lock resource is not bound to the approved source identity.', 1;
    IF APPLOCK_MODE(N'public', @SourceLockResource, N'Session') <> N'Exclusive'
        THROW 51431, 'The reviewed source mutation application lock is not held by this session.', 1;

    BEGIN TRANSACTION;
    BEGIN TRY
        DECLARE @AdmissionMode tinyint;
        DECLARE @AdmissionVersion bigint;
        DECLARE @AdmissionUpdatedAt datetimeoffset(7);
        SELECT @AdmissionMode = Mode, @AdmissionVersion = Version, @AdmissionUpdatedAt = UpdatedAt
        FROM agent.AgentSubmissionAdmissionControl WITH (UPDLOCK, HOLDLOCK)
        WHERE ControlId = 1;
        IF @AdmissionMode <> 1 OR @AdmissionVersion <> @ExpectedAdmissionControlVersion OR
           NOT EXISTS
           (
               SELECT 1 FROM agent.AgentSubmissionAdmissionEvents WITH (HOLDLOCK)
               WHERE Version = @AdmissionVersion AND Mode = @AdmissionMode
                 AND ChangedAt = @AdmissionUpdatedAt
           )
            THROW 51434, 'Submission admission is not frozen at the approved audited version.', 1;

        IF EXISTS (SELECT 1 FROM agent.AgentRetainedGitReferenceRecoveries WITH (UPDLOCK, HOLDLOCK)
                   WHERE RecoveryId = @RecoveryId)
        BEGIN
            IF NOT EXISTS
            (
                SELECT 1 FROM agent.AgentRetainedGitReferenceRecoveries
                WHERE RecoveryId = @RecoveryId AND RetentionId = @RetentionId
                  AND ApprovalEnvelopeSha256 = @ApprovalEnvelopeSha256
                  AND ExpectedRevision = @ExpectedRevision AND JobId = @JobId AND RunId = @RunId
                  AND RunAttemptId = @RunAttemptId AND WorkspaceId = @WorkspaceId
                  AND WorkspaceGeneration = @WorkspaceGeneration
                  AND RepositoryIdentity = @RepositoryIdentity
                  AND SourceLockIdentity = @SourceLockIdentity
                  AND ReferenceName = @ReferenceName AND ExpectedObjectId = @ExpectedObjectId
                  AND ExpectedAdmissionControlVersion = @ExpectedAdmissionControlVersion
                  AND RecoveryContractVersion = @RecoveryContractVersion
                  AND TransportVersion = @TransportVersion AND HandlerVersion = @HandlerVersion
                  AND ReplayManifestSha256 = @ReplayManifestSha256
                  AND AdmissionFreezeEvidenceSha256 = @AdmissionFreezeEvidenceSha256
                  AND WorkerDrainEvidenceSha256 = @WorkerDrainEvidenceSha256
                  AND WorkerFenceEvidenceSha256 = @WorkerFenceEvidenceSha256
                  AND ApprovalEvidenceSha256 = @ApprovalEvidenceSha256
                  AND ChangeTicketSha256 = @ChangeTicketSha256 AND ActorSha256 = @ActorSha256
                  AND ApprovalIssuedAt = @ApprovalIssuedAt AND ApprovalExpiresAt = @ApprovalExpiresAt
            )
                THROW 51440, 'RecoveryId replay does not match the append-only approval evidence.', 1;

            SELECT CONVERT(bit, 1) AS IsReplay, RecoveryId, RetentionId,
                   ExpectedRevision AS CurrentRevision, CONVERT(tinyint, 3) AS CurrentStatus,
                   JobId, RunId, RunAttemptId, WorkspaceId, WorkspaceGeneration,
                   RepositoryIdentity, SourceLockIdentity, ReferenceName, ExpectedObjectId,
                   ResultingRevision, ResultingStatus, RecordedAt, BeforeStatus, BeforeObjectId,
                   DeleteStatus, AfterStatus, AfterObjectId, OutcomeCode, Completed
            FROM agent.AgentRetainedGitReferenceRecoveries
            WHERE RecoveryId = @RecoveryId;
            COMMIT TRANSACTION;
            RETURN;
        END;

        IF EXISTS
        (
            SELECT 1 FROM agent.AgentRetainedGitReferenceRecoveries WITH (UPDLOCK, HOLDLOCK)
            WHERE RetentionId = @RetentionId AND ExpectedRevision = @ExpectedRevision
        )
            THROW 51441, 'A different RecoveryId already consumed this retained-reference revision.', 1;

        DECLARE @CurrentRevision bigint;
        DECLARE @CurrentStatus tinyint;
        SELECT @CurrentRevision = Revision, @CurrentStatus = Status
        FROM agent.AgentRetainedGitReferences WITH (UPDLOCK, HOLDLOCK)
        WHERE RetentionId = @RetentionId;
        IF @CurrentRevision IS NULL
            THROW 51442, 'The retained Git reference does not exist.', 1;
        IF @CurrentRevision <> @ExpectedRevision OR @CurrentStatus <> 3
            THROW 51443, 'The retained Git reference is not ManualRecovery at the approved revision.', 1;
        IF NOT EXISTS
        (
            SELECT 1 FROM agent.AgentRetainedGitReferences
            WHERE RetentionId = @RetentionId AND JobId = @JobId AND RunId = @RunId
              AND RunAttemptId = @RunAttemptId AND WorkspaceId = @WorkspaceId
              AND WorkspaceGeneration = @WorkspaceGeneration
              AND RepositoryIdentity = @RepositoryIdentity
              AND SourceLockIdentity = @SourceLockIdentity
              AND ReferenceName = @ReferenceName AND ExpectedObjectId = @ExpectedObjectId
        )
            THROW 51444, 'The retained Git reference identity tuple does not match the approval.', 1;

        SELECT CONVERT(bit, 0) AS IsReplay, @RecoveryId AS RecoveryId,
               RetentionId, Revision AS CurrentRevision, Status AS CurrentStatus,
               JobId, RunId, RunAttemptId, WorkspaceId, WorkspaceGeneration,
               RepositoryIdentity, SourceLockIdentity, ReferenceName, ExpectedObjectId,
               CONVERT(bigint, NULL) AS ResultingRevision,
               CONVERT(tinyint, NULL) AS ResultingStatus,
               CONVERT(datetimeoffset(7), NULL) AS RecordedAt,
               CONVERT(tinyint, NULL) AS BeforeStatus,
               CONVERT(varchar(64), NULL) AS BeforeObjectId,
               CONVERT(tinyint, NULL) AS DeleteStatus,
               CONVERT(tinyint, NULL) AS AfterStatus,
               CONVERT(varchar(64), NULL) AS AfterObjectId,
               CONVERT(nvarchar(64), NULL) AS OutcomeCode,
               CONVERT(bit, NULL) AS Completed
        FROM agent.AgentRetainedGitReferences
        WHERE RetentionId = @RetentionId;
        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO

CREATE OR ALTER PROCEDURE agent.RecordRetainedGitReferenceRecovery
    @RecoveryId uniqueidentifier,
    @RetentionId uniqueidentifier,
    @ExpectedRevision bigint,
    @JobId uniqueidentifier,
    @RunId uniqueidentifier,
    @RunAttemptId uniqueidentifier,
    @WorkspaceId uniqueidentifier,
    @WorkspaceGeneration uniqueidentifier,
    @RepositoryIdentity char(64),
    @SourceLockIdentity nvarchar(512),
    @ReferenceName nvarchar(768),
    @ExpectedObjectId varchar(64),
    @ExpectedAdmissionControlVersion bigint,
    @RecoveryContractVersion smallint,
    @TransportVersion varchar(64),
    @HandlerVersion varchar(64),
    @ReplayManifestSha256 char(64),
    @ApprovalEnvelopeSha256 char(64),
    @AdmissionFreezeEvidenceSha256 char(64),
    @WorkerDrainEvidenceSha256 char(64),
    @WorkerFenceEvidenceSha256 char(64),
    @ApprovalEvidenceSha256 char(64),
    @ChangeTicketSha256 char(64),
    @ActorSha256 char(64),
    @ApprovalIssuedAt datetimeoffset(7),
    @ApprovalExpiresAt datetimeoffset(7),
    @SourceLockResource nvarchar(255),
    @BeforeStatus tinyint,
    @BeforeObjectId varchar(64) = NULL,
    @DeleteStatus tinyint,
    @AfterStatus tinyint,
    @AfterObjectId varchar(64) = NULL,
    @OutcomeCode nvarchar(64),
    @Completed bit
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;
    DECLARE @DatabaseNow datetimeoffset(7) = SYSUTCDATETIME();

    IF @RecoveryId IS NULL OR @RecoveryId = '00000000-0000-0000-0000-000000000000' OR
       @RetentionId IS NULL OR @RetentionId = '00000000-0000-0000-0000-000000000000' OR
       @JobId IS NULL OR @JobId = '00000000-0000-0000-0000-000000000000' OR
       @RunId IS NULL OR @RunId = '00000000-0000-0000-0000-000000000000' OR
       @RunAttemptId IS NULL OR @RunAttemptId = '00000000-0000-0000-0000-000000000000' OR
       @WorkspaceId IS NULL OR @WorkspaceId = '00000000-0000-0000-0000-000000000000' OR
       @WorkspaceGeneration IS NULL OR @WorkspaceGeneration = '00000000-0000-0000-0000-000000000000' OR
       @ExpectedRevision IS NULL OR @ExpectedRevision < 0 OR
       @ExpectedAdmissionControlVersion IS NULL OR @ExpectedAdmissionControlVersion < 1 OR
       @RecoveryContractVersion IS NULL OR @RecoveryContractVersion <> 1 OR
       @TransportVersion IS NULL OR @TransportVersion <> 'openai-transport/v8' OR
       @HandlerVersion IS NULL OR @HandlerVersion <> 'semantic-kernel-json/v10' OR
       @ReplayManifestSha256 IS NULL OR
       @ReplayManifestSha256 <> 'bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec' OR
       @RepositoryIdentity IS NULL OR
       @RepositoryIdentity LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @ApprovalEnvelopeSha256 IS NULL OR
       @ApprovalEnvelopeSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @AdmissionFreezeEvidenceSha256 IS NULL OR
       @AdmissionFreezeEvidenceSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @WorkerDrainEvidenceSha256 IS NULL OR
       @WorkerDrainEvidenceSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @WorkerFenceEvidenceSha256 IS NULL OR
       @WorkerFenceEvidenceSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @ApprovalEvidenceSha256 IS NULL OR
       @ApprovalEvidenceSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @ChangeTicketSha256 IS NULL OR
       @ChangeTicketSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @ActorSha256 IS NULL OR
       @ActorSha256 LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       @ExpectedObjectId IS NULL OR LEN(@ExpectedObjectId) NOT IN (40, 64) OR
       @ExpectedObjectId LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       NULLIF(LTRIM(RTRIM(@SourceLockIdentity)), N'') IS NULL OR
       @SourceLockIdentity <> LTRIM(RTRIM(@SourceLockIdentity)) COLLATE Latin1_General_100_BIN2 OR
       PATINDEX(N'%[' + NCHAR(1) + N'-' + NCHAR(31) + NCHAR(127) + N']%',
           @SourceLockIdentity COLLATE Latin1_General_100_BIN2) <> 0 OR
       @ReferenceName IS NULL OR
       @ReferenceName NOT LIKE N'refs/heads/%' COLLATE Latin1_General_100_BIN2 OR
       LEN(@ReferenceName) NOT BETWEEN 12 AND 768 OR
       @ReferenceName LIKE N'%..%' COLLATE Latin1_General_100_BIN2 OR
       @ReferenceName LIKE N'%@{%' COLLATE Latin1_General_100_BIN2 OR
       @ReferenceName LIKE N'%//%' COLLATE Latin1_General_100_BIN2 OR
       @ReferenceName LIKE N'%/.%' COLLATE Latin1_General_100_BIN2 OR
       LOWER(@ReferenceName) LIKE N'%.lock/%' COLLATE Latin1_General_100_BIN2 OR
       LOWER(@ReferenceName) LIKE N'%.lock' COLLATE Latin1_General_100_BIN2 OR
       RIGHT(@ReferenceName, 1) IN (N'.', N'/') OR
       PATINDEX(N'%[' + NCHAR(1) + N'-' + NCHAR(32) + N']%',
           @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(NCHAR(127), @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(N'~', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(N'^', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(N':', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(N'?', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(N'*', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(N'[', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       CHARINDEX(N'\', @ReferenceName COLLATE Latin1_General_100_BIN2) <> 0 OR
       @ApprovalIssuedAt IS NULL OR @ApprovalExpiresAt IS NULL OR
       @ApprovalIssuedAt >= @ApprovalExpiresAt OR
       DATEDIFF_BIG(SECOND, @ApprovalIssuedAt, @ApprovalExpiresAt) NOT BETWEEN 1 AND 86400 OR
       @ApprovalIssuedAt > @DatabaseNow OR @DatabaseNow >= @ApprovalExpiresAt
        THROW 51433, 'The commit-retention recovery approval contract is invalid or expired.', 1;

    IF @SourceLockResource IS NULL OR
       @SourceLockResource NOT LIKE N'coding-agent:source:v2:[0-9a-f][0-9a-f]%' COLLATE Latin1_General_100_BIN2 OR
       LEN(@SourceLockResource) <> 87 OR
       SUBSTRING(@SourceLockResource, 24, 64) LIKE N'%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        THROW 51432, 'The source mutation application-lock resource is invalid.', 1;

    DECLARE @ExpectedSourceLockResource nvarchar(255) =
        N'coding-agent:source:v2:' +
        CONVERT(nvarchar(64), LOWER(CONVERT(varchar(64), HASHBYTES(
            'SHA2_256',
            CONVERT(varbinary(max), CONVERT(varchar(max),
                (N'explicit' + NCHAR(0) + @SourceLockIdentity)
                    COLLATE Latin1_General_100_BIN2_UTF8))), 2)));
    IF @SourceLockResource <> @ExpectedSourceLockResource COLLATE Latin1_General_100_BIN2
        THROW 51432, 'The source mutation application-lock resource is not bound to the approved source identity.', 1;
    IF APPLOCK_MODE(N'public', @SourceLockResource, N'Session') <> N'Exclusive'
        THROW 51431, 'The reviewed source mutation application lock is not held by this session.', 1;
    IF @BeforeStatus IS NULL OR @BeforeStatus NOT BETWEEN 0 AND 3 OR
       @AfterStatus IS NULL OR @AfterStatus NOT BETWEEN 0 AND 3 OR
       @DeleteStatus IS NULL OR @DeleteStatus NOT BETWEEN 0 AND 5 OR
       @OutcomeCode IS NULL OR @Completed IS NULL OR
       (@BeforeStatus = 2 AND @BeforeObjectId IS NULL) OR
       (@BeforeStatus <> 2 AND @BeforeObjectId IS NOT NULL) OR
       (@AfterStatus = 2 AND @AfterObjectId IS NULL) OR
       (@AfterStatus <> 2 AND @AfterObjectId IS NOT NULL) OR
       (@BeforeObjectId IS NOT NULL AND
           (LEN(@BeforeObjectId) NOT IN (40, 64) OR
            @BeforeObjectId LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)) OR
       (@AfterObjectId IS NOT NULL AND
           (LEN(@AfterObjectId) NOT IN (40, 64) OR
            @AfterObjectId LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)) OR
       @OutcomeCode NOT IN
       (
           N'reference-already-missing', N'reference-deleted', N'reference-moved',
           N'repository-safety-check-failed', N'reference-inspection-failed',
           N'delete-conflict', N'delete-command-failed',
           N'delete-outcome-indeterminate', N'delete-outcome-unverified'
       ) OR
       (@Completed = 1 AND
           (@AfterStatus <> 1 OR @OutcomeCode NOT IN
               (N'reference-already-missing', N'reference-deleted'))) OR
       (@Completed = 0 AND @OutcomeCode IN
           (N'reference-already-missing', N'reference-deleted'))
        THROW 51435, 'The Git before/delete/after recovery evidence is invalid.', 1;
    BEGIN TRANSACTION;
    BEGIN TRY
        DECLARE @AdmissionMode tinyint;
        DECLARE @AdmissionVersion bigint;
        DECLARE @AdmissionUpdatedAt datetimeoffset(7);
        SELECT @AdmissionMode = Mode, @AdmissionVersion = Version, @AdmissionUpdatedAt = UpdatedAt
        FROM agent.AgentSubmissionAdmissionControl WITH (UPDLOCK, HOLDLOCK)
        WHERE ControlId = 1;
        IF @AdmissionMode <> 1 OR @AdmissionVersion <> @ExpectedAdmissionControlVersion OR
           NOT EXISTS
           (
               SELECT 1 FROM agent.AgentSubmissionAdmissionEvents WITH (HOLDLOCK)
               WHERE Version = @AdmissionVersion AND Mode = @AdmissionMode
                 AND ChangedAt = @AdmissionUpdatedAt
           )
            THROW 51434, 'Submission admission is not frozen at the approved audited version.', 1;

        IF EXISTS (SELECT 1 FROM agent.AgentRetainedGitReferenceRecoveries WITH (UPDLOCK, HOLDLOCK)
                   WHERE RecoveryId = @RecoveryId)
        BEGIN
            IF NOT EXISTS
            (
                SELECT 1 FROM agent.AgentRetainedGitReferenceRecoveries
                WHERE RecoveryId = @RecoveryId AND RetentionId = @RetentionId
                  AND ApprovalEnvelopeSha256 = @ApprovalEnvelopeSha256
                  AND ExpectedRevision = @ExpectedRevision AND JobId = @JobId AND RunId = @RunId
                  AND RunAttemptId = @RunAttemptId AND WorkspaceId = @WorkspaceId
                  AND WorkspaceGeneration = @WorkspaceGeneration
                  AND RepositoryIdentity = @RepositoryIdentity
                  AND SourceLockIdentity = @SourceLockIdentity
                  AND ReferenceName = @ReferenceName AND ExpectedObjectId = @ExpectedObjectId
                  AND ExpectedAdmissionControlVersion = @ExpectedAdmissionControlVersion
                  AND RecoveryContractVersion = @RecoveryContractVersion
                  AND TransportVersion = @TransportVersion AND HandlerVersion = @HandlerVersion
                  AND ReplayManifestSha256 = @ReplayManifestSha256
                  AND AdmissionFreezeEvidenceSha256 = @AdmissionFreezeEvidenceSha256
                  AND WorkerDrainEvidenceSha256 = @WorkerDrainEvidenceSha256
                  AND WorkerFenceEvidenceSha256 = @WorkerFenceEvidenceSha256
                  AND ApprovalEvidenceSha256 = @ApprovalEvidenceSha256
                  AND ChangeTicketSha256 = @ChangeTicketSha256 AND ActorSha256 = @ActorSha256
                  AND ApprovalIssuedAt = @ApprovalIssuedAt AND ApprovalExpiresAt = @ApprovalExpiresAt
                  AND BeforeStatus = @BeforeStatus
                  AND ISNULL(BeforeObjectId, '') = ISNULL(@BeforeObjectId, '')
                  AND DeleteStatus = @DeleteStatus AND AfterStatus = @AfterStatus
                  AND ISNULL(AfterObjectId, '') = ISNULL(@AfterObjectId, '')
                  AND OutcomeCode = @OutcomeCode AND Completed = @Completed
            )
                THROW 51440, 'RecoveryId replay does not match the append-only recovery evidence.', 1;

            SELECT CONVERT(bit, 0) AS WasRecorded, RecoveryId, RetentionId,
                   ResultingRevision, ResultingStatus, RecordedAt, BeforeStatus, BeforeObjectId,
                   DeleteStatus, AfterStatus, AfterObjectId, OutcomeCode, Completed
            FROM agent.AgentRetainedGitReferenceRecoveries
            WHERE RecoveryId = @RecoveryId;
            COMMIT TRANSACTION;
            RETURN;
        END;

        IF EXISTS
        (
            SELECT 1 FROM agent.AgentRetainedGitReferenceRecoveries WITH (UPDLOCK, HOLDLOCK)
            WHERE RetentionId = @RetentionId AND ExpectedRevision = @ExpectedRevision
        )
            THROW 51441, 'A different RecoveryId already consumed this retained-reference revision.', 1;

        IF NOT EXISTS
        (
            SELECT 1 FROM agent.AgentRetainedGitReferences WITH (UPDLOCK, HOLDLOCK)
            WHERE RetentionId = @RetentionId AND Revision = @ExpectedRevision AND Status = 3
              AND JobId = @JobId AND RunId = @RunId AND RunAttemptId = @RunAttemptId
              AND WorkspaceId = @WorkspaceId AND WorkspaceGeneration = @WorkspaceGeneration
              AND RepositoryIdentity = @RepositoryIdentity
              AND SourceLockIdentity = @SourceLockIdentity
              AND ReferenceName = @ReferenceName AND ExpectedObjectId = @ExpectedObjectId
        )
            THROW 51445, 'The retained Git reference changed after reviewed recovery inspection.', 1;

        DECLARE @ResultingRevision bigint = @ExpectedRevision + 1;
        DECLARE @ResultingStatus tinyint = CASE WHEN @Completed = 1 THEN 2 ELSE 3 END;
        UPDATE agent.AgentRetainedGitReferences
           SET Status = @ResultingStatus,
               Revision = @ResultingRevision,
               LastFailureCode = @OutcomeCode,
               UpdatedAt = @DatabaseNow,
               DispatchedAt = CASE WHEN @Completed = 1 THEN ISNULL(DispatchedAt, @DatabaseNow)
                                   ELSE DispatchedAt END,
               CompletedAt = CASE WHEN @Completed = 1 THEN @DatabaseNow ELSE NULL END,
               ManualRecoveryAt = CASE WHEN @Completed = 1 THEN NULL
                                       ELSE ISNULL(ManualRecoveryAt, @DatabaseNow) END
         WHERE RetentionId = @RetentionId AND Revision = @ExpectedRevision AND Status = 3;
        IF @@ROWCOUNT <> 1
            THROW 51445, 'The retained Git reference changed before recovery evidence commit.', 1;

        INSERT agent.AgentRetainedGitReferenceRecoveries
        (
            RecoveryId, RetentionId, ApprovalEnvelopeSha256, ExpectedRevision,
            JobId, RunId, RunAttemptId, WorkspaceId, WorkspaceGeneration,
            RepositoryIdentity, SourceLockIdentity, ReferenceName, ExpectedObjectId,
            ExpectedAdmissionControlVersion, RecoveryContractVersion, TransportVersion,
            HandlerVersion, ReplayManifestSha256, AdmissionFreezeEvidenceSha256,
            WorkerDrainEvidenceSha256, WorkerFenceEvidenceSha256, ApprovalEvidenceSha256,
            ChangeTicketSha256, ActorSha256, ApprovalIssuedAt, ApprovalExpiresAt,
            BeforeStatus, BeforeObjectId, DeleteStatus, AfterStatus, AfterObjectId,
            OutcomeCode, Completed, ResultingRevision, ResultingStatus, RecordedAt
        )
        VALUES
        (
            @RecoveryId, @RetentionId, @ApprovalEnvelopeSha256, @ExpectedRevision,
            @JobId, @RunId, @RunAttemptId, @WorkspaceId, @WorkspaceGeneration,
            @RepositoryIdentity, @SourceLockIdentity, @ReferenceName, @ExpectedObjectId,
            @ExpectedAdmissionControlVersion, @RecoveryContractVersion, @TransportVersion,
            @HandlerVersion, @ReplayManifestSha256, @AdmissionFreezeEvidenceSha256,
            @WorkerDrainEvidenceSha256, @WorkerFenceEvidenceSha256, @ApprovalEvidenceSha256,
            @ChangeTicketSha256, @ActorSha256, @ApprovalIssuedAt, @ApprovalExpiresAt,
            @BeforeStatus, @BeforeObjectId, @DeleteStatus, @AfterStatus, @AfterObjectId,
            @OutcomeCode, @Completed, @ResultingRevision, @ResultingStatus, @DatabaseNow
        );

        SELECT CONVERT(bit, 1) AS WasRecorded, RecoveryId, RetentionId,
               ResultingRevision, ResultingStatus, RecordedAt, BeforeStatus, BeforeObjectId,
               DeleteStatus, AfterStatus, AfterObjectId, OutcomeCode, Completed
        FROM agent.AgentRetainedGitReferenceRecoveries
        WHERE RecoveryId = @RecoveryId;
        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO

IF DATABASE_PRINCIPAL_ID(N'coding_agent_runtime') IS NULL
    CREATE ROLE coding_agent_runtime AUTHORIZATION dbo;

IF DATABASE_PRINCIPAL_ID(N'coding_agent_submission_operator') IS NULL
    CREATE ROLE coding_agent_submission_operator AUTHORIZATION dbo;

IF DATABASE_PRINCIPAL_ID(N'coding_agent_command_approval_operator') IS NULL
    CREATE ROLE coding_agent_command_approval_operator AUTHORIZATION dbo;

IF DATABASE_PRINCIPAL_ID(N'coding_agent_command_approval_security_admin') IS NULL
    CREATE ROLE coding_agent_command_approval_security_admin AUTHORIZATION dbo;

IF DATABASE_PRINCIPAL_ID(N'coding_agent_llm_token_ledger_auditor') IS NULL
    CREATE ROLE coding_agent_llm_token_ledger_auditor AUTHORIZATION dbo;

IF DATABASE_PRINCIPAL_ID(N'coding_agent_llm_token_reservation_operator') IS NULL
    CREATE ROLE coding_agent_llm_token_reservation_operator AUTHORIZATION dbo;

IF DATABASE_PRINCIPAL_ID(N'coding_agent_commit_retention_operator') IS NULL
    CREATE ROLE coding_agent_commit_retention_operator AUTHORIZATION dbo;

IF DATABASE_PRINCIPAL_ID(N'coding_agent_commit_retention_auditor') IS NULL
    CREATE ROLE coding_agent_commit_retention_auditor AUTHORIZATION dbo;
GO

/* Recheck at this batch boundary before applying any role permissions. */
DECLARE @SchemaPermissionEngineEdition int = TRY_CONVERT(int, SERVERPROPERTY(N'EngineEdition'));
IF @SchemaPermissionEngineEdition IS NULL OR @SchemaPermissionEngineEdition NOT IN (1, 2, 3, 4, 5, 8)
    THROW 51510, 'Unsupported SQL engine edition for the reviewed schema permission contract.', 1;

GRANT EXECUTE ON OBJECT::agent.RegisterRetainedGitReference TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.ListReadyRetainedGitReferences TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.ClaimRetainedGitReferenceDeletion TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.ScheduleRetainedGitReferenceRetry TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.CompleteRetainedGitReferenceDeletion TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.MarkRetainedGitReferenceManualRecovery TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.GetRetainedGitReferenceHealth TO coding_agent_runtime;
/* CONTROL is intentionally not denied on runtime retention objects: an object-level
   CONTROL deny would suppress the schema VIEW DEFINITION grant used by fail-closed startup validation. */
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP
    ON OBJECT::agent.AgentRetainedGitReferences TO coding_agent_runtime;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentRetainedGitReferences TO coding_agent_command_approval_operator;

/* Runtime and unrelated approval operators cannot invoke or read ManualRecovery authority. */
DENY EXECUTE ON OBJECT::agent.GetRetainedGitReferenceForRecovery TO coding_agent_runtime;
DENY EXECUTE ON OBJECT::agent.RecordRetainedGitReferenceRecovery TO coding_agent_runtime;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP
    ON OBJECT::agent.AgentRetainedGitReferenceRecoveries TO coding_agent_runtime;
DENY EXECUTE ON OBJECT::agent.GetRetainedGitReferenceForRecovery
    TO coding_agent_command_approval_operator;
DENY EXECUTE ON OBJECT::agent.RecordRetainedGitReferenceRecovery
    TO coding_agent_command_approval_operator;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentRetainedGitReferenceRecoveries
    TO coding_agent_command_approval_operator;

/* Dedicated ManualRecovery operator: only the two reviewed procedures, never direct ledger access. */
GRANT EXECUTE ON OBJECT::agent.GetRetainedGitReferenceForRecovery
    TO coding_agent_commit_retention_operator;
GRANT EXECUTE ON OBJECT::agent.RecordRetainedGitReferenceRecovery
    TO coding_agent_commit_retention_operator;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentRetainedGitReferences TO coding_agent_commit_retention_operator;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentRetainedGitReferenceRecoveries TO coding_agent_commit_retention_operator;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentSubmissionAdmissionControl TO coding_agent_commit_retention_operator;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentSubmissionAdmissionEvents TO coding_agent_commit_retention_operator;
DENY EXECUTE ON OBJECT::agent.RegisterRetainedGitReference TO coding_agent_commit_retention_operator;
DENY EXECUTE ON OBJECT::agent.ListReadyRetainedGitReferences TO coding_agent_commit_retention_operator;
DENY EXECUTE ON OBJECT::agent.ClaimRetainedGitReferenceDeletion TO coding_agent_commit_retention_operator;
DENY EXECUTE ON OBJECT::agent.ScheduleRetainedGitReferenceRetry TO coding_agent_commit_retention_operator;
DENY EXECUTE ON OBJECT::agent.CompleteRetainedGitReferenceDeletion TO coding_agent_commit_retention_operator;
DENY EXECUTE ON OBJECT::agent.MarkRetainedGitReferenceManualRecovery TO coding_agent_commit_retention_operator;
DENY EXECUTE ON OBJECT::agent.GetRetainedGitReferenceHealth TO coding_agent_commit_retention_operator;
DENY ALTER ANY DATABASE AUDIT,
    ALTER ANY DATABASE SCOPED CONFIGURATION, ALTER ANY ROLE, ALTER ANY SCHEMA, ALTER ANY USER,
    CREATE PROCEDURE, CREATE ROLE, CREATE TABLE, CREATE USER
    TO coding_agent_commit_retention_operator;

/* Dedicated auditor: immutable recovery evidence only, with no procedure or mutation authority. */
GRANT SELECT ON OBJECT::agent.AgentRetainedGitReferenceRecoveries
    TO coding_agent_commit_retention_auditor;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentRetainedGitReferences TO coding_agent_commit_retention_auditor;
/* CONTROL is intentionally not denied here because it includes SELECT and would override
   the reviewed audit grant; effective extra authority remains fail-closed validated. */
DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP
    ON OBJECT::agent.AgentRetainedGitReferenceRecoveries TO coding_agent_commit_retention_auditor;
DENY EXECUTE ON OBJECT::agent.GetRetainedGitReferenceForRecovery
    TO coding_agent_commit_retention_auditor;
DENY EXECUTE ON OBJECT::agent.RecordRetainedGitReferenceRecovery
    TO coding_agent_commit_retention_auditor;
DENY EXECUTE ON OBJECT::agent.RegisterRetainedGitReference TO coding_agent_commit_retention_auditor;
DENY EXECUTE ON OBJECT::agent.ListReadyRetainedGitReferences TO coding_agent_commit_retention_auditor;
DENY EXECUTE ON OBJECT::agent.ClaimRetainedGitReferenceDeletion TO coding_agent_commit_retention_auditor;
DENY EXECUTE ON OBJECT::agent.ScheduleRetainedGitReferenceRetry TO coding_agent_commit_retention_auditor;
DENY EXECUTE ON OBJECT::agent.CompleteRetainedGitReferenceDeletion TO coding_agent_commit_retention_auditor;
DENY EXECUTE ON OBJECT::agent.MarkRetainedGitReferenceManualRecovery TO coding_agent_commit_retention_auditor;
DENY EXECUTE ON OBJECT::agent.GetRetainedGitReferenceHealth TO coding_agent_commit_retention_auditor;
DENY ALTER ANY DATABASE AUDIT,
    ALTER ANY DATABASE SCOPED CONFIGURATION, ALTER ANY ROLE, ALTER ANY SCHEMA, ALTER ANY USER,
    CREATE PROCEDURE, CREATE ROLE, CREATE TABLE, CREATE USER, DELETE, EXECUTE, INSERT, UPDATE
    TO coding_agent_commit_retention_auditor;

GRANT SELECT ON OBJECT::agent.AgentSubmissionAdmissionControl TO coding_agent_runtime;
DENY INSERT, UPDATE, DELETE ON OBJECT::agent.AgentSubmissionAdmissionControl TO coding_agent_runtime;
DENY SELECT, INSERT, UPDATE, DELETE ON OBJECT::agent.AgentSubmissionAdmissionEvents TO coding_agent_runtime;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentCommandApprovalRequests TO coding_agent_runtime;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentCommandApprovalEvents TO coding_agent_runtime;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentCommandApprovalOperatorCredentialRevocations TO coding_agent_runtime;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentJobCancellationRequests TO coding_agent_runtime;
DENY EXECUTE ON OBJECT::agent.CreateAgentCommandApprovalRequest TO coding_agent_runtime;
DENY EXECUTE ON OBJECT::agent.ListPendingAgentCommandApprovalsForOperator TO coding_agent_runtime;
DENY EXECUTE ON OBJECT::agent.GetAgentCommandApprovalForOperator TO coding_agent_runtime;
DENY EXECUTE ON OBJECT::agent.GetAgentCommandApprovalOperatorCredentialRevocations TO coding_agent_runtime;
DENY EXECUTE ON OBJECT::agent.RevokeAgentCommandApprovalOperatorCredential TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.SuspendAgentJobForCommandApproval TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.ListExpiredAgentCommandApprovalsForReaper TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.ExpireAgentCommandApprovalAndRequeueJob TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.RequestAgentJobCancellation TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.AssertAgentJobCancellationAcknowledgement TO coding_agent_runtime;
DENY EXECUTE ON OBJECT::agent.ExpireAgentCommandApprovalRequest TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.ResolveAgentCommandApproval TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.LoadAgentCommandApprovalForDispatch TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.AssertNoAgentCommandApprovalForDispatch TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.ConsumeAgentCommandApprovalForDispatch TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.FreezeAgentRunAttemptLlmBudget TO coding_agent_runtime;
DENY EXECUTE ON OBJECT::agent.ReleaseAgentLlmPreDispatchTokenReservation TO coding_agent_runtime;
DENY SELECT, INSERT, UPDATE, DELETE
    ON OBJECT::agent.AgentLlmTokenReservationRecoveries TO coding_agent_runtime;
DENY EXECUTE ON OBJECT::agent.DecideAgentCommandApprovalRequest TO coding_agent_runtime;
DENY EXECUTE ON OBJECT::agent.DecideAgentCommandApprovalAndRequeueJob TO coding_agent_runtime;

GRANT EXECUTE ON OBJECT::agent.ListPendingAgentCommandApprovalsForOperator TO coding_agent_command_approval_operator;
GRANT EXECUTE ON OBJECT::agent.GetAgentCommandApprovalForOperator TO coding_agent_command_approval_operator;
GRANT EXECUTE ON OBJECT::agent.GetAgentCommandApprovalOperatorCredentialRevocations TO coding_agent_command_approval_operator;
GRANT EXECUTE ON OBJECT::agent.DecideAgentCommandApprovalAndRequeueJob TO coding_agent_command_approval_operator;
DENY EXECUTE ON OBJECT::agent.RevokeAgentCommandApprovalOperatorCredential TO coding_agent_command_approval_operator;
DENY EXECUTE ON OBJECT::agent.DecideAgentCommandApprovalRequest TO coding_agent_command_approval_operator;
DENY EXECUTE ON OBJECT::agent.CreateAgentCommandApprovalRequest TO coding_agent_command_approval_operator;
DENY EXECUTE ON OBJECT::agent.SuspendAgentJobForCommandApproval TO coding_agent_command_approval_operator;
DENY EXECUTE ON OBJECT::agent.ListExpiredAgentCommandApprovalsForReaper TO coding_agent_command_approval_operator;
DENY EXECUTE ON OBJECT::agent.ExpireAgentCommandApprovalAndRequeueJob TO coding_agent_command_approval_operator;
DENY EXECUTE ON OBJECT::agent.ExpireAgentCommandApprovalRequest TO coding_agent_command_approval_operator;
DENY EXECUTE ON OBJECT::agent.RequestAgentJobCancellation TO coding_agent_command_approval_operator;
DENY EXECUTE ON OBJECT::agent.AssertAgentJobCancellationAcknowledgement TO coding_agent_command_approval_operator;
DENY EXECUTE ON OBJECT::agent.ResolveAgentCommandApproval TO coding_agent_command_approval_operator;
DENY EXECUTE ON OBJECT::agent.LoadAgentCommandApprovalForDispatch TO coding_agent_command_approval_operator;
DENY EXECUTE ON OBJECT::agent.AssertNoAgentCommandApprovalForDispatch TO coding_agent_command_approval_operator;
DENY EXECUTE ON OBJECT::agent.ConsumeAgentCommandApprovalForDispatch TO coding_agent_command_approval_operator;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentCommandApprovalRequests TO coding_agent_command_approval_operator;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentCommandApprovalEvents TO coding_agent_command_approval_operator;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentCommandApprovalOperatorCredentialRevocations
    TO coding_agent_command_approval_operator;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentJobs TO coding_agent_command_approval_operator;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentJobEvents TO coding_agent_command_approval_operator;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentJobCancellationRequests TO coding_agent_command_approval_operator;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentJobCancellationIdempotency TO coding_agent_command_approval_operator;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentJobDecisionIdempotencyLedger TO coding_agent_command_approval_operator;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentJobCancellationRequests TO coding_agent_runtime;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentJobCancellationIdempotency TO coding_agent_runtime;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentJobDecisionIdempotencyLedger TO coding_agent_runtime;
DENY TAKE OWNERSHIP ON SCHEMA::agent TO coding_agent_runtime;
DENY TAKE OWNERSHIP, ALTER ANY USER, ALTER ANY ROLE, CREATE USER, CREATE ROLE
    TO coding_agent_runtime;
/* SQL Server has no database-wide IMPERSONATE ANY USER permission. The runtime startup
   validator enumerates visible USER securables and rejects any effective IMPERSONATE grant. */
DENY EXECUTE ON OBJECT::agent.SetAgentSubmissionAdmissionMode TO coding_agent_runtime;

GRANT EXECUTE ON OBJECT::agent.RevokeAgentCommandApprovalOperatorCredential
    TO coding_agent_command_approval_security_admin;
DENY EXECUTE ON OBJECT::agent.GetAgentCommandApprovalOperatorCredentialRevocations
    TO coding_agent_command_approval_security_admin;
DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP
    ON OBJECT::agent.AgentCommandApprovalOperatorCredentialRevocations
    TO coding_agent_command_approval_security_admin;

EXEC(N'GRANT EXECUTE ON OBJECT::agent.SetAgentSubmissionAdmissionMode TO coding_agent_submission_operator;');
DENY SELECT, INSERT, UPDATE, DELETE ON OBJECT::agent.AgentSubmissionAdmissionControl TO coding_agent_submission_operator;
DENY SELECT, INSERT, UPDATE, DELETE ON OBJECT::agent.AgentSubmissionAdmissionEvents TO coding_agent_submission_operator;

GRANT SELECT, INSERT ON OBJECT::agent.AgentJobs TO coding_agent_runtime;
GRANT EXECUTE ON OBJECT::agent.SubmitAgentJobDecision TO coding_agent_runtime;
REVOKE UPDATE ON OBJECT::agent.AgentJobs FROM coding_agent_runtime;
GRANT UPDATE
(
    Status,
    Payload,
    UpdatedAt,
    CancellationRequested,
    NextAttemptAt,
    LeaseOwner,
    LeaseExpiresAt,
    FencingToken
)
ON OBJECT::agent.AgentJobs TO coding_agent_runtime;
GRANT SELECT, INSERT ON OBJECT::agent.AgentJobEvents TO coding_agent_runtime;
GRANT SELECT, INSERT ON OBJECT::agent.AgentConversationEntries TO coding_agent_runtime;
GRANT SELECT, INSERT ON OBJECT::agent.AgentRunAttempts TO coding_agent_runtime;
REVOKE UPDATE ON OBJECT::agent.AgentRunAttempts FROM coding_agent_runtime;
GRANT UPDATE
(
    Status,
    FinalizationTargetStatus,
    FinalizationStartedAt,
    WorkerVersion,
    LeaseOwner,
    LeaseExpiresAt,
    FencingToken,
    AuthorizedLlmDispatches,
    ReservedLlmInputTokens,
    ReservedLlmOutputTokens,
    ReservedLlmTotalTokens,
    ConsumedLlmInputTokens,
    ConsumedLlmOutputTokens,
    ConsumedLlmTotalTokens,
    UpdatedAt,
    CompletedAt
)
ON OBJECT::agent.AgentRunAttempts TO coding_agent_runtime;
GRANT SELECT, INSERT, UPDATE ON OBJECT::agent.AgentWorkspaceCheckpoints TO coding_agent_runtime;
GRANT SELECT, INSERT ON OBJECT::agent.AgentDeveloperSessionCheckpoints TO coding_agent_runtime;
GRANT SELECT, INSERT ON OBJECT::agent.AgentDeveloperSessionResults TO coding_agent_runtime;
GRANT SELECT, INSERT ON OBJECT::agent.AgentDeveloperSessionSteps TO coding_agent_runtime;
GRANT UPDATE
(
    State,
    ActionType,
    ActionPayload,
    ActionHash,
    ObservationPayload,
    ObservationHash,
    ActionCounted,
    LlmCalls,
    ReadFiles,
    Searches,
    Writes,
    Builds,
    Tests,
    TeamMessages,
    RepeatedActionCount,
    NoProgressCount,
    DiffInspected,
    HasChanges,
    LastLeaseOwner,
    LastFencingToken,
    UpdatedAt,
    CompletedAt
)
ON OBJECT::agent.AgentDeveloperSessionSteps TO coding_agent_runtime;
GRANT UPDATE
(
    State,
    FailureClass,
    ErrorCode,
    TerminationCode,
    LastLeaseOwner,
    LastFencingToken,
    UpdatedAt,
    MaterializedAt,
    CompletedAt,
    ManualRecoveryAt,
    AbortedAt
)
ON OBJECT::agent.AgentDeveloperSessionCheckpoints TO coding_agent_runtime;
GRANT SELECT, INSERT ON OBJECT::agent.AgentSourceIntegrations TO coding_agent_runtime;
GRANT UPDATE
(
    State,
    Revision,
    LastLeaseOwner,
    LastFencingToken,
    LastWorkerVersion,
    LastOrchestratorVersion,
    LastMaxLlmDispatches,
    LastExpectedState,
    LastTargetState,
    LastTransitionLeaseOwner,
    LastTransitionFencingToken,
    LastTransitionWorkerVersion,
    LastTransitionOrchestratorVersion,
    LastTransitionMaxLlmDispatches,
    LastObservedTreeHash,
    LastValidationHash,
    LastCommitSha,
    LastReasonCode,
    PatchAppliedTreeHash,
    ValidationHash,
    CommitSha,
    RollbackTreeHash,
    CompletionTreeHash,
    ManualRecoveryReason,
    ManualRecoveryObservedTreeHash,
    UpdatedAt
)
ON OBJECT::agent.AgentSourceIntegrations TO coding_agent_runtime;
GRANT SELECT, INSERT, UPDATE ON OBJECT::agent.AgentNodeExecutions TO coding_agent_runtime;
GRANT SELECT, INSERT, UPDATE ON OBJECT::agent.AgentActionOperations TO coding_agent_runtime;
GRANT SELECT, INSERT ON OBJECT::agent.AgentActionOperationEvents TO coding_agent_runtime;
GRANT SELECT, INSERT ON OBJECT::agent.AgentActionObservations TO coding_agent_runtime;
GRANT SELECT, INSERT, UPDATE ON OBJECT::agent.AgentLlmOperations TO coding_agent_runtime;
GRANT SELECT, INSERT ON OBJECT::agent.AgentLlmDispatchAttempts TO coding_agent_runtime;
REVOKE UPDATE ON OBJECT::agent.AgentLlmDispatchAttempts FROM coding_agent_runtime;
GRANT UPDATE
(
    Status,
    TokenAccountingState,
    InputTokens,
    OutputTokens,
    TotalTokens,
    TokenUsageSettledAt,
    RawResponse,
    RawResponseHash,
    FailureClass,
    ErrorCode,
    LastLeaseOwner,
    LastFencingToken,
    ObservedAt,
    CompletedAt
)
ON OBJECT::agent.AgentLlmDispatchAttempts TO coding_agent_runtime;
GRANT VIEW DEFINITION ON SCHEMA::agent TO coding_agent_runtime;

/* Independent recovery identity: execute one reviewed procedure, with no direct ledger access. */
GRANT EXECUTE ON OBJECT::agent.ReleaseAgentLlmPreDispatchTokenReservation
    TO coding_agent_llm_token_reservation_operator;
DENY SELECT, INSERT, UPDATE, DELETE
    ON OBJECT::agent.AgentRunAttempts TO coding_agent_llm_token_reservation_operator;
DENY SELECT, INSERT, UPDATE, DELETE
    ON OBJECT::agent.AgentLlmOperations TO coding_agent_llm_token_reservation_operator;
DENY SELECT, INSERT, UPDATE, DELETE
    ON OBJECT::agent.AgentLlmDispatchAttempts TO coding_agent_llm_token_reservation_operator;
DENY SELECT, INSERT, UPDATE, DELETE
    ON OBJECT::agent.AgentLlmTokenReservationRecoveries TO coding_agent_llm_token_reservation_operator;
DENY ALTER ANY ROLE, ALTER ANY SCHEMA, ALTER ANY USER, CREATE PROCEDURE, CREATE ROLE, CREATE TABLE,
    CREATE USER
    TO coding_agent_llm_token_reservation_operator;

/* Independent reconciliation identity: exact SELECT surface, with no runtime or mutation capability. */
/* Do not DENY CONTROL to this read-only role: CONTROL implies SELECT, so a CONTROL deny would
   override the four explicit SELECT grants. Mutation authority remains individually denied below,
   and the audit source rejects any additional effective permission before reading the ledger. */
GRANT SELECT ON OBJECT::agent.AgentRunAttempts TO coding_agent_llm_token_ledger_auditor;
GRANT SELECT ON OBJECT::agent.AgentLlmOperations TO coding_agent_llm_token_ledger_auditor;
GRANT SELECT ON OBJECT::agent.AgentLlmDispatchAttempts TO coding_agent_llm_token_ledger_auditor;
GRANT SELECT ON OBJECT::agent.AgentLlmTokenReservationRecoveries TO coding_agent_llm_token_ledger_auditor;
DENY ALTER, DELETE, INSERT, TAKE OWNERSHIP, UPDATE
    ON OBJECT::agent.AgentLlmTokenReservationRecoveries TO coding_agent_llm_token_ledger_auditor;
DENY ALTER, DELETE, INSERT, TAKE OWNERSHIP, UPDATE
    ON OBJECT::agent.AgentRunAttempts TO coding_agent_llm_token_ledger_auditor;
DENY ALTER, DELETE, INSERT, TAKE OWNERSHIP, UPDATE
    ON OBJECT::agent.AgentLlmOperations TO coding_agent_llm_token_ledger_auditor;
DENY ALTER, DELETE, INSERT, TAKE OWNERSHIP, UPDATE
    ON OBJECT::agent.AgentLlmDispatchAttempts TO coding_agent_llm_token_ledger_auditor;
DENY ALTER, DELETE, EXECUTE, INSERT, TAKE OWNERSHIP, UPDATE
    ON SCHEMA::agent TO coding_agent_llm_token_ledger_auditor;
DENY ALTER ANY DATABASE AUDIT,
    ALTER ANY DATABASE SCOPED CONFIGURATION, ALTER ANY ROLE, ALTER ANY SCHEMA, ALTER ANY USER,
    CREATE PROCEDURE, CREATE ROLE, CREATE TABLE, CREATE USER, DELETE, EXECUTE, INSERT, UPDATE
    TO coding_agent_llm_token_ledger_auditor;

/* Database-scoped event sessions exist on Azure SQL Database (5) and Managed Instance (8).
   SQL Server (1/2/3/4) has server-scoped sessions; do not change server/login permissions here.
   Dynamic literals avoid binding an unsupported database permission on SQL Server. */
IF @SchemaPermissionEngineEdition IN (5, 8)
BEGIN
    EXEC(N'DENY ALTER ANY DATABASE EVENT SESSION TO coding_agent_commit_retention_operator;');
    EXEC(N'DENY ALTER ANY DATABASE EVENT SESSION TO coding_agent_commit_retention_auditor;');
    EXEC(N'DENY ALTER ANY DATABASE EVENT SESSION TO coding_agent_llm_token_ledger_auditor;');
END;
GO

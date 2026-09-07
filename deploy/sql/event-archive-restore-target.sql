/*
    Provision an isolated SQL Server target for CodingAgent.EventArchiveRestore.

    Preconditions:
      1. Run docs/sql-server-schema.sql in a dedicated, empty, non-production database.
      2. Supply EventArchiveRestoreMarkerSha256 through SQLCMD or replace the token in a
         reviewed deployment pipeline. The marker is an operational secret and must not
         be committed to source control.
      3. Create a dedicated write-capable restore login/user separately and add only that
         database user to [coding_agent_event_archive_restore].
      4. Create a different evidence-recovery login/user and add only that database user to
         [coding_agent_event_archive_restore_recovery]. Do not add either identity to privileged roles.

    Example SQLCMD invocation:
      sqlcmd ... -v EventArchiveRestoreMarkerSha256="<64-uppercase-hex>" -i deploy/sql/event-archive-restore-target.sql
*/

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF DB_NAME() IN (N'master', N'model', N'msdb', N'tempdb')
    THROW 51220, 'A system database cannot be provisioned as an Event archive restore target.', 1;

IF SCHEMA_ID(N'agent') IS NULL OR
   OBJECT_ID(N'agent.AgentJobs', N'U') IS NULL OR
   OBJECT_ID(N'agent.AgentJobEvents', N'U') IS NULL
    THROW 51221, 'Apply the CodingAgent SQL schema before provisioning the restore target.', 1;

DECLARE @MarkerSha256 char(64) = '$(EventArchiveRestoreMarkerSha256)';
IF LEN(@MarkerSha256) <> 64 OR @MarkerSha256 LIKE '%[^0-9A-F]%' COLLATE Latin1_General_100_BIN2
    THROW 51222, 'EventArchiveRestoreMarkerSha256 must contain exactly 64 uppercase hexadecimal characters.', 1;

BEGIN TRANSACTION;

IF OBJECT_ID(N'agent.EventArchiveRestoreTarget', N'U') IS NULL
BEGIN
    CREATE TABLE agent.EventArchiveRestoreTarget
    (
        ControlId tinyint NOT NULL,
        MarkerSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        CreatedAt datetimeoffset(7) NOT NULL
            CONSTRAINT DF_EventArchiveRestoreTarget_CreatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_EventArchiveRestoreTarget PRIMARY KEY CLUSTERED (ControlId),
        CONSTRAINT CK_EventArchiveRestoreTarget_ControlId CHECK (ControlId = 1),
        CONSTRAINT CK_EventArchiveRestoreTarget_MarkerSha256 CHECK
        (
            LEN(MarkerSha256) = 64 AND
            MarkerSha256 NOT LIKE '%[^0-9A-F]%' COLLATE Latin1_General_100_BIN2
        )
    );
END;

IF EXISTS
(
    SELECT 1
    FROM agent.EventArchiveRestoreTarget WITH (UPDLOCK, HOLDLOCK)
    WHERE ControlId <> 1 OR MarkerSha256 <> @MarkerSha256
)
    THROW 51223, 'The existing restore target marker does not match the reviewed deployment marker.', 1;

IF NOT EXISTS
(
    SELECT 1
    FROM agent.EventArchiveRestoreTarget WITH (UPDLOCK, HOLDLOCK)
    WHERE ControlId = 1 AND MarkerSha256 = @MarkerSha256
)
BEGIN
    INSERT INTO agent.EventArchiveRestoreTarget(ControlId, MarkerSha256)
    VALUES(1, @MarkerSha256);
END;

IF DATABASE_PRINCIPAL_ID(N'coding_agent_event_archive_restore') IS NULL
    CREATE ROLE coding_agent_event_archive_restore AUTHORIZATION dbo;

GRANT SELECT ON OBJECT::agent.EventArchiveRestoreTarget TO coding_agent_event_archive_restore;
DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP
    ON OBJECT::agent.EventArchiveRestoreTarget TO coding_agent_event_archive_restore;

GRANT SELECT, INSERT ON OBJECT::agent.AgentJobs TO coding_agent_event_archive_restore;
DENY UPDATE, DELETE, ALTER, TAKE OWNERSHIP
    ON OBJECT::agent.AgentJobs TO coding_agent_event_archive_restore;

GRANT SELECT, INSERT ON OBJECT::agent.AgentJobEvents TO coding_agent_event_archive_restore;
DENY UPDATE, DELETE, ALTER, TAKE OWNERSHIP
    ON OBJECT::agent.AgentJobEvents TO coding_agent_event_archive_restore;

DENY ALTER, TAKE OWNERSHIP ON SCHEMA::agent TO coding_agent_event_archive_restore;
DENY ALTER, ALTER ANY SCHEMA, ALTER ANY USER, ALTER ANY ROLE, TAKE OWNERSHIP,
    CREATE TABLE, CREATE VIEW, CREATE PROCEDURE, CREATE FUNCTION,
    CREATE ROLE, CREATE USER, EXECUTE
    TO coding_agent_event_archive_restore;

IF DATABASE_PRINCIPAL_ID(N'coding_agent_event_archive_restore_recovery') IS NULL
    CREATE ROLE coding_agent_event_archive_restore_recovery AUTHORIZATION dbo;

GRANT SELECT ON OBJECT::agent.EventArchiveRestoreTarget
    TO coding_agent_event_archive_restore_recovery;
DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP
    ON OBJECT::agent.EventArchiveRestoreTarget
    TO coding_agent_event_archive_restore_recovery;

GRANT SELECT ON OBJECT::agent.AgentJobs TO coding_agent_event_archive_restore_recovery;
DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP
    ON OBJECT::agent.AgentJobs TO coding_agent_event_archive_restore_recovery;

GRANT SELECT ON OBJECT::agent.AgentJobEvents TO coding_agent_event_archive_restore_recovery;
DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP
    ON OBJECT::agent.AgentJobEvents TO coding_agent_event_archive_restore_recovery;

DENY ALTER, TAKE OWNERSHIP ON SCHEMA::agent TO coding_agent_event_archive_restore_recovery;
DENY ALTER, ALTER ANY SCHEMA, ALTER ANY USER, ALTER ANY ROLE, TAKE OWNERSHIP,
    CREATE TABLE, CREATE VIEW, CREATE PROCEDURE, CREATE FUNCTION,
    CREATE ROLE, CREATE USER, EXECUTE
    TO coding_agent_event_archive_restore_recovery;

COMMIT TRANSACTION;
/*
    CONTROL is intentionally not denied at an object, schema, database, or server
    parent scope: SQL Server covering-permission DENY rules would also deny the
    required child SELECT/INSERT grants. SQL Server has no database-wide blanket
    user-impersonation permission, so the restore executable enumerates effective
    USER::principal IMPERSONATE grants through the current user token and, where
    LOGIN securables exist, effective LOGIN impersonation. It also rejects
    database/schema covering permissions, agent procedure EXECUTE, extra database
    roles, and column-level mutation. Evidence recovery additionally requires a
    SELECT-only identity and rejects INSERT on the target tables.
*/

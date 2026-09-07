# CodingAgent.CommitRetentionRecovery

`CodingAgent.CommitRetentionRecovery` 是 CommitRetention `ManualRecovery` 的正式人工恢复边界。它只处理已经由 durable retention ledger 固定、且必须在 submission freeze、Worker drain/fence 和 source mutation lock 下对账的 retained Git branch。命令默认是 **dry-run**；只有显式 `--apply`、受信 protected-workflow publisher、专用 SQL operator 凭据和全套 evidence hash 同时成立时才会接触 SQL 与 Git。

本工具不是通用 Git 修复器、数据库编辑器或状态回填脚本。它不会信任本地 publisher，不会接受 Host 作为生产执行边界，不会删除未知或已经移动的 ref，也不会把 fake/local/static/skipped evidence 提升为生产验收。

当前成熟度固定为：`repository/local contract passed; live production acceptance pending`。

## 生产硬边界

- **Docker-only**：正式 apply 必须在一次性、digest-pinned、non-root、read-only-rootfs 的恢复容器中运行。Host 只允许本地开发和 dry-run，不构成生产证据。
- **禁止隐式重试**：Kubernetes Job 使用 `restartPolicy: Never`、`backoffLimit: 0`；由受保护工作流显式决定是否以同一 `RecoveryId` 重跑。
- **外层 hard deadline**：当前生产基线为 `activeDeadlineSeconds: 600`，同时配置工作流 job timeout。它必须短于 publisher attestation 的 900 秒最大窗口，并保留强制终止失控 Git/SQL/reader cleanup 的能力。只依赖进程内 cancellation 或 Git command timeout 不够。
- **最小挂载**：只把获批 repository 与全新的 evidence 输出目录挂为可写；approval、freeze/drain/fence evidence 和 publisher attestation 只读挂载。不得挂 Docker socket、宿主 HOME、通用 workspace root 或其他 repository。
- **最小网络**：只允许连接目标 SQL Server/Azure SQL 和必要的集群基础设施；删除本地 ref 不需要 Git remote 网络。
- **精确镜像**：恢复镜像、Git 和 .NET runtime 必须按 digest/SBOM/签名发布并记录。容器内 canonical repository mount path 必须与 approval 中 `repositoryIdentity` 对应；不能先在宿主路径签批、再换一个容器路径 apply。

建议的 Job 安全属性至少包括：`runAsNonRoot`、`allowPrivilegeEscalation: false`、`readOnlyRootFilesystem: true`、drop all capabilities、`seccompProfile: RuntimeDefault`、`automountServiceAccountToken: false`、`restartPolicy: Never`、`backoffLimit: 0` 和 `activeDeadlineSeconds: 600`。这只是部署合同，不代表仓库当前已经提供可直接套用的恢复 Job manifest。

## Usage

源码工作区的合同检查可以使用：

```text
dotnet run --project tools/CodingAgent.CommitRetentionRecovery -- \
  --repository-root <absolute-canonical-repository-root> \
  --approval-envelope <absolute-canonical-json-path> \
  --approval-envelope-sha256 <lowercase-sha256> \
  --admission-freeze-evidence <absolute-path> \
  --worker-drain-evidence <absolute-path> \
  --worker-fence-evidence <absolute-path> \
  [--publisher-attestation <absolute-canonical-json-path>]
```

正式容器应运行已发布 artifact，而不是在生产中执行 restore/build：

```text
<published-command> \
  --repository-root /recovery/repository \
  --approval-envelope /recovery/input/approval.json \
  --approval-envelope-sha256 <lowercase-sha256> \
  --admission-freeze-evidence /recovery/input/admission-freeze.evidence \
  --worker-drain-evidence /recovery/input/worker-drain.evidence \
  --worker-fence-evidence /recovery/input/worker-fence.evidence \
  --publisher-attestation /recovery/input/publisher-attestation.json \
  --apply \
  --evidence /recovery/output/recovery-<recovery-id>.json
```

Dry-run 会读取并验证 canonical approval、显式 approval SHA-256、freeze/drain/fence 文件 SHA-256、repository path identity 和可选 publisher policy；它不读取 SQL connection string，不运行任何 Git command，也不创建 evidence。输出必须包含 `databaseCalled:false` 和 `gitCalled:false`。Dry-run 成功只说明输入合同可解析，不是生产授权。

Apply 额外要求：

- `--publisher-attestation`；
- `--evidence` 指向父目录已存在、目标尚不存在的 canonical absolute path；
- 下述五个 dedicated environment variables；
- admission 仍冻结在 approval 指定的 exact audited version；
- 专用 operator 能执行两个 reviewed procedures，但不能直接读写 authority tables。

## 固定 replay tuple

- Transport: `openai-transport/v8`
- Handler: `semantic-kernel-json/v10`
- Replay manifest SHA-256: `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`
- Recovery contract: `1`
- Approval schema: `coding-agent.commit-retention-recovery-approval/v1`
- Publisher schema: `coding-agent.commit-retention-recovery-publisher-attestation/v1`
- Evidence schema: `coding-agent.commit-retention-recovery-evidence/v1`

任何 tuple 漂移都是新的 replay contract，必须重新冻结、drain、审批和发布；不能改 envelope 来适配当前 binary。

## Approval envelope 与 evidence hashes

Approval 是 strict canonical UTF-8 JSON：无 BOM、无空白、无结尾换行、无注释、无 trailing comma，属性必须精确且顺序固定，不允许重复、未知或重排字段。GUID 使用 lowercase `D` 格式；SHA-256 为 64 个 lowercase hex；Git object ID 只接受 40 或 64 个 lowercase hex；时间戳为 UTC 且恰好七位小数，例如 `2026-08-28T12:00:00.0000000Z`。Approval 生命周期必须为正且不超过 86,400 秒，CLI 和 SQL 边界都必须处于有效窗口。

属性顺序固定为：

```text
schemaVersion, recoveryContractVersion, transportVersion, handlerVersion,
replayManifestSha256, recoveryId, retentionId, expectedRevision, jobId,
runId, runAttemptId, workspaceId, workspaceGeneration, repositoryIdentity,
sourceLockIdentity, referenceName, expectedObjectId,
expectedAdmissionControlVersion, admissionFreezeEvidenceSha256,
workerDrainEvidenceSha256, workerFenceEvidenceSha256, approvalEvidenceSha256,
changeTicketSha256, actorSha256, approvalIssuedAt, approvalExpiresAt
```

其中：

- `repositoryIdentity` 绑定容器内 canonical repository root；
- `sourceLockIdentity` 必须与正常 runtime 使用的 canonical explicit source identity 完全一致；
- `referenceName` 只允许完整 `refs/heads/...`，不能使用 short branch name；
- `expectedObjectId` 是唯一允许 compare-delete 的 object；
- `expectedAdmissionControlVersion` 必须对应当前 frozen control row 和配套 admission event；
- CLI 会读取并重新计算 `admissionFreezeEvidenceSha256`、`workerDrainEvidenceSha256`、`workerFenceEvidenceSha256` 对应文件；
- `approvalEvidenceSha256`、`changeTicketSha256` 和 `actorSha256` 进入 canonical envelope 与 SQL append-only evidence，但其外部原件 custody 仍由 protected workflow/组织审批系统负责，不能因为 CLI 不接收这些文件路径就省略独立复核。

所有输入文件最大 64 KiB。Windows/Linux loader 使用 no-follow regular-file handle，拒绝 leaf 或 parent symlink、junction/reparse point、device、非 canonical path、identity drift 和同内容替换。非 Windows/Linux 平台 fail closed。

## Protected publisher 与 HMAC

`local/v1` 永远不受信；缺少 attestation 也视为 `LocalPublisherNotTrusted`。唯一允许 apply 的 publisher 是 `github-protected-workflow/v1`。Publisher attestation 绑定 repository、workflow ref、workflow commit SHA-256、GitHub run id/attempt、protected environment、approval envelope SHA-256、`RecoveryId` 和不超过 900 秒的 issuance window。

属性顺序固定为：

```text
schemaVersion, publisher, repository, workflowRef, workflowSha256, runId,
runAttempt, protectedEnvironment, approvalEnvelopeSha256, recoveryId,
issuedAt, expiresAt, macSha256
```

`macSha256` 是对省略最后 `macSha256` 属性后的 canonical claims object 计算的 lowercase HMAC-SHA-256。验证使用 fixed-time comparison。工具验证 HMAC 和受信 repository/workflow ref/environment；workflow commit 的发布与审查仍必须由 protected workflow、branch/environment protection 和镜像 provenance 共同证明，不能把一个格式正确的 SHA 当作独立信任根。

Apply 的 dedicated environment variables：

```text
CODING_AGENT_COMMIT_RETENTION_RECOVERY_CONNECTION_STRING
CODING_AGENT_COMMIT_RETENTION_RECOVERY_PUBLISHER_HMAC_KEY
CODING_AGENT_COMMIT_RETENTION_RECOVERY_TRUSTED_REPOSITORY
CODING_AGENT_COMMIT_RETENTION_RECOVERY_TRUSTED_WORKFLOW_REF
CODING_AGENT_COMMIT_RETENTION_RECOVERY_TRUSTED_ENVIRONMENT
```

HMAC key 是 base64 编码的 32-64 bytes protected-environment secret。Connection string、HMAC key 和原始 secret 不得进入参数、stdout/stderr、evidence、Pod spec、trace、metric label 或工单正文；容器结束后必须撤销或销毁短期凭据。不要复用 Agent runtime、migration、auditor 或 command-approval secret。

## SQL 身份与 append-only authority

正式环境必须分离四个 trust domain：

| 身份 | 允许 | 必须拒绝 |
| --- | --- | --- |
| `coding_agent_commit_retention_operator` | 仅执行 `agent.GetRetainedGitReferenceForRecovery` 与 `agent.RecordRetainedGitReferenceRecovery` | retained/recovery/admission tables 的 direct `SELECT`/DML/DDL、常规 retention procedures、broad role、impersonation |
| `coding_agent_commit_retention_auditor` | 仅 `SELECT agent.AgentRetainedGitReferenceRecoveries` | 两个 recovery procedures、任何 mutation、parent retention table 读取、impersonation |
| `coding_agent_runtime` | 常规 retention runtime procedures | 两个 ManualRecovery procedures 与 recovery evidence table |
| migration/DBA | 受审 schema deployment、backup/restore 与 forensic 操作 | 长期注入 Worker 或 recovery Job |

`CODING_AGENT_COMMIT_RETENTION_RECOVERY_CONNECTION_STRING` 必须映射到短期 dedicated operator principal。其 effective database-role token 必须精确为 `public` + `coding_agent_commit_retention_operator`；在支持 SERVER token scan 的 edition 上，effective server-role token 必须精确为 `public`。任何额外 built-in、自定义、嵌套或未来新增 role，即使当前未带来额外 permission，也必须 fail closed。不得用 `db_owner`、`sysadmin`、`securityadmin`、`serveradmin`、runtime user、auditor user 或 migration user“先跑通再收权”。

### Apply 连接后的 operator effective-permission Gate

Apply 创建 `Pooling=false` 的 SQL connection，并在 `SqlConnection.OpenAsync` 成功后、派生/获取 source `sp_getapplock` 之前自动调用 `SqlServerCommitRetentionRecoveryPermissionValidator`。验证未通过时不会进入 source-lock、`GetRetainedGitReferenceForRecovery` 或 ref inspect/compare-delete；不得通过关闭 validator、改用更高权限 principal 或先人工取得锁来绕过。

Validator 按当前 execution context 记录 original login、session login、database user、current user、`EngineEdition` 与 LOGIN-scan capability，并验证 effective permission，而不是只检查显式 `GRANT`：

- 只接受 `EngineEdition` `1/2/3/4/8` + LOGIN/SERVER scan capability `1`，或 Azure SQL Database `EngineEdition=5` + capability `0`；未知或不一致组合 fail closed。`EngineEdition=5` 不执行 SERVER/LOGIN securable query，只执行 database-scope contract；logical server login、`loginmanager`、Microsoft Entra/external administrator 与 IAM 必须由部署审计独立复核；
- `ORIGINAL_LOGIN()` 与 `SUSER_SNAME()` 必须非空且完全一致，`USER_NAME()` 与 `CURRENT_USER` 也必须非空且完全一致，拒绝 impersonated 或不确定 execution context；
- 枚举 `sys.user_token` 中 `type = 'DATABASE ROLE'` 的完整 effective token，要求结果精确为 `public` 与 `coding_agent_commit_retention_operator`；未知自定义 role、嵌套 role、其他 application role、`db_owner`、`db_securityadmin`、`db_ddladmin`、`db_datareader`、`db_datawriter` 或未来新增 role 一律拒绝，不能依赖维护禁止名单；
- 在支持 SERVER scan 的 edition 上，以动态 SQL 枚举 `sys.login_token` 中 `type = 'SERVER ROLE'` 的完整 effective token，要求结果精确为 `public`；`sysadmin`、`securityadmin`、`serveradmin`、user-defined/nested server role 或未来新增 role 一律拒绝。Azure SQL Database `EngineEdition=5` 不解析或执行该 SERVER-token 查询，并返回协议规定的空 result set；database/server 两组 token 行还必须具有非负、唯一且严格递增的 `principal_id`、非空唯一 role name、精确 `GRANT OR DENY` usage 与精确 row count，缺失、重复、乱序、未知或 malformed 行全部 fail closed；
- database scope 必须没有 `CONTROL`、`ALTER`、`TAKE OWNERSHIP`、`ALTER ANY USER`、`ALTER ANY ROLE`、`CREATE USER`、`CREATE ROLE`，`agent` schema 必须没有 `VIEW DEFINITION`、`ALTER`、`CONTROL`、`TAKE OWNERSHIP`；
- 在支持 SERVER scan 的 edition 上必须没有 `CONTROL SERVER`、`ALTER ANY LOGIN`、`IMPERSONATE ANY LOGIN`、broad server metadata visibility，且 `sys.fn_my_permissions(NULL, 'SERVER')` 不能返回 `ALTER*`、`CREATE*`、`EXECUTE*` 或其他高风险 server mutation capability；database scope 也不能具有 broad metadata visibility；
- 必须对 `agent.GetRetainedGitReferenceForRecovery`、`agent.RecordRetainedGitReferenceRecovery` 有 effective `EXECUTE`，并对七个普通 retention procedures 没有 effective `EXECUTE`；
- 对 `agent.AgentRetainedGitReferences`、`agent.AgentRetainedGitReferenceRecoveries`、`agent.AgentSubmissionAdmissionControl`、`agent.AgentSubmissionAdmissionEvents` 必须没有 effective `SELECT/INSERT/UPDATE/DELETE/ALTER/CONTROL/TAKE OWNERSHIP`；其中 `SELECT/INSERT/UPDATE` 同时枚举任一 column-level grant，防止 table deny 被列权限逃逸；
- 枚举每个可见 `USER::principal` 的 effective `IMPERSONATE`；在支持 LOGIN scan 的 edition 上还枚举每个可见 `LOGIN::principal`，包括 certificate/asymmetric-key mapped principal。任一路径都违反 operator 隔离合同。

完整验证后发现身份/角色/权限/impersonation 合同违反时，CLI 输出 `policy_error: OperatorPermissionContractViolation` 并返回 exit `5`；验证命令使用显式 60 秒 timeout，查询失败、列数/列名漂移、不可读字段类型或 SQL Server 状态导致无法确证时，输出 `database_error: OperatorPermissionValidationIndeterminate` 并返回 exit `6`。这两个精确 code 来自 source-lock 之前，因此本次 invocation 尚未进入 ref compare-delete；但不能把所有 exit `5/6` 都这样解释，因为后续 stored procedure/policy/database failure 仍可能发生在 Git 已运行之后。

当前仓库的 unit/source-contract 与 opt-in live integration matrix 只证明 exact role-token allowlist、规则集合、参数化验证 SQL、result-set shape、pre-lock 调用顺序、错误映射和测试入口存在；只有在目标 SQL Server/Azure SQL 上实际运行并保全 evidence，才能证明 minimal operator、direct/nested custom database role、user-defined server role、database/schema grant、column grant、specific USER/LOGIN impersonation、metadata visibility、server permissions 与 failover 行为。未运行或 skipped 的 case 不是生产验收。

权限 Gate 通过后，工具才以 `sourceLockIdentity` 派生与 runtime 相同的 source mutation resource，取得 SQL `sp_getapplock` 的 session-scoped exclusive lock，并保持同一 non-pooled SQL session 穿过：

1. `GetRetainedGitReferenceForRecovery` 的 admission/revision/identity/replay 检查；
2. repository safety、before inspect、compare-delete、after inspect；
3. `RecordRetainedGitReferenceRecovery` 的第二次 admission/revision/identity 检查与 evidence insert。

两个 procedure 都会验证 exact lock resource 和本 session 的 `Exclusive` lock。Admission 必须在两次检查中都保持 frozen；中途解冻会 fail closed，并使 Git 结果进入需要对账的未知边界。

`agent.AgentRetainedGitReferenceRecoveries` 是 36-column append-only authority，具有 exact PK、`(RetentionId, ExpectedRevision)` 唯一约束、FK、六个 checks 和 immutable `AFTER UPDATE, DELETE` trigger `TR_AgentRetainedGitReferenceRecoveries_Immutable`。Operator 只能经 reviewed procedures 插入；auditor 只读；runtime 无权访问。文件 evidence 是便于外部 custody 的 canonical publication copy，不能覆盖 SQL authority。

## 唯一允许的 Git mutation

恢复流程的 ref mutation 只能通过：

```text
IGitTool.InspectReferenceAsync
IGitTool.DeleteReferenceIfMatchesAsync
```

固定顺序是 safety check -> before inspect -> exact compare-delete -> after inspect。禁止在旁路 shell、运维终端或临时脚本中使用 `git branch -D`、无 expected OID 的 `git update-ref -d`、short branch name、observed new OID、目录删除或 remote API 删除来“帮工具完成”。

行为规则：

- before 已 missing：记录 `reference-already-missing`，完成；
- before OID 与 approval 不同：记录 `reference-moved`，保留 `ManualRecovery`；
- exact compare-delete 后 after missing：记录 `reference-deleted`，完成；
- after 出现不同 OID：记录 `reference-moved`，保留 `ManualRecovery`；
- inspection/command/conflict/indeterminate 无法证明最终缺失：记录对应 outcome，并保留 `ManualRecovery`。

“delete command 返回成功”不是永久证明；after inspect 是完成判定的一部分。外部重建或移动的 ref 永远不能被当作原 expected object 删除。

## Evidence publication 与重跑

Apply 在 SQL 前验证 evidence 目标不存在并绑定父目录 identity。SQL 返回 fresh result 或 exact replay 后，publisher 使用同目录 `CreateNew` 临时 regular file、write-through/durable flush 和 atomic no-overwrite move 发布 canonical JSON，并在 move 前后复验 parent、target、file identity 和 bytes。

重跑规则：

1. **SQL 已有同一 `RecoveryId` 且完整 envelope 完全相同**：返回既有 append-only result，不再调用 Git；必须使用新的、尚不存在的 evidence path。
2. **SQL commit 成功但文件发布失败（exit 7）**：只允许同一 `RecoveryId`、同一 canonical envelope、fresh protected attestation 重跑以重新发布；不要创建新 RecoveryId 或重复 Git mutation。
3. **数据库 timeout、容器 hard deadline 或进程终止，是否 commit 不明**：保持 admission frozen；先保全 Job/SQL/Git evidence，然后只用同一 RecoveryId/envelope 重跑。SQL 若已有记录会 replay；若没有记录，工具会在同一 source lock 下重新 inspect，再决定 already-missing、compare-delete 或 retained ManualRecovery。
4. **已记录 `Completed=false`**：同一 RecoveryId 只 replay，不会再次删除。只有在原因被独立解决、当前 resulting revision 被重新取证且新的 approval 获批后，才可以使用新 RecoveryId；`reference-moved` 时不得把新 OID 改写进旧 approval 后删除。
5. **approval 已过期**：不能为了 republish 或 retry 改时间戳、改 hash 或换 RecoveryId。使用 auditor 验证 SQL row，并进入独立、重新批准的 custody/recovery 流程。

## Exit codes 与处置

| Code | 类别 | 最低处置 |
| ---: | --- | --- |
| `0` | success | Dry-run 通过，或 apply + SQL evidence + file publication 完成；继续 auditor 与 post-check，不能自动解冻 |
| `2` | usage | 修复参数；不改变 envelope bytes 来迎合 parser |
| `3` | source/unverified | 可能是输入失败，也可能是已落 SQL 的非完成 Git outcome；检查是否生成 canonical evidence 和 stdout `status`，保持 freeze |
| `4` | conflict | source lock/SQL tuple/ref moved/delete conflict；禁止旁路删除，保全 evidence 并调查 owner/revision |
| `5` | policy | publisher/admission/procedure policy；apply 阶段仍按“Git 可能已经发生、SQL 未记录”处理，保持 freeze 并用同一 RecoveryId 对账 |
| `6` | database | SQL/result/cancellation unknown；不得换 RecoveryId 或直接改表，按 unknown commit 处理 |
| `7` | publication | SQL recovery evidence 已 durable；同一 RecoveryId 仅重发到新的 evidence path |

任何 apply 的非零退出都不得仅凭 exit code 推断“Git 未运行”或“SQL 未 commit”。`Get` 通过后 Git 可能已完成，而 `Record` 因 admission drift、SQL failover、timeout 或 hard deadline 未返回；这是必须由同一 RecoveryId replay 收敛的边界。

## 生产验收清单

上线前必须在目标环境保留至少以下 live evidence：

- target SQL Server 2022/Azure SQL 上的 exact schema/startup validator，以及 offline operator pre-lock Gate 的 required/forbidden role、required/forbidden procedure、四张 protected table（含 column-level `SELECT/INSERT/UPDATE` escape）、`USER::principal` impersonation、auditor/runtime effective-permission negative tests；
- protected environment reviewer/no-bypass、HMAC secret custody、workflow ref/commit、recovery image digest 与 Job spec；
- Docker-only normal path、source-lock contention、admission mid-run drift、Worker drain/fence、外部 ref move/recreate、same RecoveryId replay、different RecoveryId conflict；
- Git command timeout、kill-tree、stdout/stderr over-limit、container `activeDeadlineSeconds` 强杀、SQL timeout/deadlock/failover，以及每个边界后的 same-ID reconciliation；
- SQL commit 后 evidence publication failure、atomic no-overwrite publication、auditor readback、backup/restore 和 immutable trigger negative tests；
- 真实共享 RWX repository、至少两个 Worker、Kubernetes admission/shutdown 和恢复后受控 unfreeze。

本地 build/unit/source-contract、fake Git/SQL、未配置 SQL connection 导致的 skipped tests、静态 Kubernetes manifest 和 local publisher 都不能替代以上验收。

相关正式文档：

- `docs/production-deployment.md`
- `docs/operations-runbook.md`
- `docs/sql-server-schema.sql`
- `docs/github-agent-comparison.md`

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

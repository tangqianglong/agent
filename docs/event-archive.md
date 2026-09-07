# Event Archive v1：加密归档、只读验证与隔离恢复

- 文档审查日期：2026-08-25
- 当前工作区复验日期：2026-08-25

## 1. 目的与非目标

`CodingAgent.EventArchive` 将已经终态且早于批准 cutoff 的 Job/Event 快照复制为一个有界、加密、可独立验证的归档目录。archive manifest/record/verification schema 继续保持 v1；归档创建现在可依赖已经审查的 `coding-agent-event-retention-plan/v1` 或 `/v2`，并在发布后立即执行同一套只读 verifier。

v1 归档与配套工具已提供：

- File 与 SQL Server 两种只读 source；
- 每个 Job 一个 gzip + AES-256-GCM segment；
- segment plaintext/compressed HMAC、ciphertext SHA-256、manifest HMAC；
- source 候选和完整内容双遍读取、逐 Job 语义校验；
- retention plan v1 aggregate-only 兼容路径，以及 v2 keyed candidate-set commitment 验证；
- 有界 Job 数、分页、每 Job Event 数和 snapshot 字节数；
- staging 目录、manifest 最后写入、同父目录 `Directory.Move` 发布；
- 发布后立即执行的 read-only verifier；
- 独立 verify 可选生成 `coding-agent-event-archive-verification-evidence/v1` detached evidence；
- `verify-evidence` 可在不加载 archive encryption key、不解密 payload 的情况下，用认证 evidence 检查当前 encrypted copy bytes；默认只信任生成 evidence 的 exact current verifier artifact，也可使用 digest-pinned、限时、严格 JSON 的 reviewed verifier allowlist；
- `record-custody` / `verify-custody` 可把 authenticated evidence、当前 encrypted copy 与 digest-pinned 外部 storage observation 绑定为独立 HMAC custody receipt，并重复验证 receipt/evidence/observation/copy 的稳定性；
- 独立 `CodingAgent.EventArchiveRestore` 可把 File-provider archive 恢复到新目录，或把 SqlServer-provider archive 恢复到 marker-bound 空隔离库；archive 在 target mutation 前完成密码学 preflight，随后由独立 reader 再读，写目标时第三次完整读取，commit/publish 前做 semantic readback；
- restore 使用独立 HMAC evidence schema，archive key 与 restore-evidence key 的实际字节材料必须不同；
- 严格 JSON 合同：拒绝未知属性、重复属性、大小写错误、缺失必需值和数字 enum；
- reparse point/symbolic-link 防护与不覆盖已有归档、恢复目标或 evidence。

v1 与配套 restore **没有**：

- source `DELETE`、`UPDATE`、`TRUNCATE` 或文件删除路径；
- merge、overwrite、恢复到现有 File 目录/非空 SQL 库、连接生产 store、跨 provider 恢复或 schema migration；
- 自动 TTL/sweep；
- 离线 delete executor；
- KMS/HSM/secret-provider 直接集成；
- immutable object storage/WORM 复制或任何 cloud upload/API 查询；custody observation 必须由外部控制面提供，工具只验证其严格 schema 与 digest pin；
- detached evidence/verifier policy/custody/restore receipt 的公开签名、KMS/HSM 托管或 transparency log；
- v1 之外的 schema migration reader；当前 compatibility policy 只允许 reader 已实现的 schema，不能用 policy 绕过 unsupported version；
- transaction-wide source File/SQL snapshot；
- 生产 SQL 权限拓扑、failover/network partition、RTO/RPO、KMS/WORM、故障注入或生产删除批准。

因此，clean create/verify 只能证明归档在当前 reader 和密钥下可认证、可解密、可读取且满足 v1 语义完整性合同，**不能证明已经执行恢复，也不能授权删除 source 数据**。clean restore evidence 进一步证明一次空隔离目标恢复满足三遍 archive 读取、count/semantic HMAC 和声明的 runtime-policy byte binding 合同，但 runtime-policy 仍只是 operator/controller claim，不是实际执行环境测量；clean evidence 仍不是生产灾备验收或删除授权。

## 2. Schema 与目录结构

固定 schema：

```text
coding-agent-event-archive-manifest/v1
coding-agent-event-archive-record/v1
coding-agent-event-archive-verification/v1
coding-agent-event-archive-verification-evidence/v1
coding-agent-event-archive-verification-evidence-policy/v1
coding-agent-event-archive-verification-evidence-check/v2
coding-agent-event-archive-storage-observation/v1
coding-agent-event-archive-custody-receipt/v1
coding-agent-event-archive-custody-receipt-check/v1
coding-agent-event-archive-restore-runtime-policy/v1
coding-agent-event-archive-restore-runtime-observation/v1
coding-agent-event-archive-restore-runtime-observation-trust-bundle/v1
coding-agent-event-archive-restore-prepared-receipt/v3
coding-agent-event-archive-restore-evidence/v4
coding-agent-event-archive-restore-evidence-check/v4
```

legacy prepared receipt `/v1`、`/v2` 与 restore evidence `/v1`、`/v2`、`/v3` 只保留只读验证兼容；current writer 只生成 observation-bound receipt `/v3` 与 evidence/check `/v4`。只有 authenticated `/v3` receipt 可用于新的 evidence recovery；历史 receipt 不得用于 recovery、restore publication 或删除前 Gate。

归档目录结构：

```text
<archive-directory>/
├── manifest.json
└── segments/
    ├── 00000001.cae
    ├── 00000002.cae
    └── ...
```

约束：

1. `manifest.json` 必须是归档根目录中的唯一 manifest，segment 必须位于 `segments/`。
2. segment index 从 1 开始连续、唯一；文件名严格为八位十进制 index 加 `.cae`。
3. 每个 segment 包含一个完整 Job 的压缩后 ciphertext；v1 不分片一个超大 Job，也不截断 Event。
4. verifier 拒绝缺失 segment、额外文件/目录、reparse point、路径逃逸、非法 index、重复文件名和 aggregate 漂移。
5. create 不覆盖目标目录；目标已存在即失败。

### 2.1 Manifest 主要字段

| 字段 | 含义 |
|---|---|
| `schemaVersion` | manifest schema，固定为 v1 |
| `archiveId` | 本次归档唯一标识，也参与 key derivation/AAD |
| `createdAtUtc` | manifest 创建时间 |
| `provider` | `File` 或 `SqlServer` |
| `eligibilityTimestampSource` | File 为 `AgentRunJob.CompletedAt`；SQL 为更保守的 `agent.AgentJobs.UpdatedAt` |
| `sourceMutationEnabled` | v1 必须为 `false` |
| `restoreMutationEnabled` | v1 必须为 `false` |
| `window` | `fromUtc`、`cutoffUtc` 与批次上限 |
| `planEvidence` | retention plan v1/v2 schema、artifact SHA-256、生成时间、cutoff、clean 标记 |
| `encryption` | 算法、派生方式、压缩方式和非秘密 `keyId` |
| `content` | Job/Event/状态/字节 aggregate 与 source snapshot HMAC |
| `segments` | 每个 segment 的 index、文件、计数、长度、digest/HMAC、nonce/tag |
| `limitations` | source 与 v1 的已知限制 |
| `manifestAuthenticationHmacSha256` | 对 unsigned manifest 的派生 HMAC-SHA256 |

`keyId` 是 master key SHA-256 的前 16 字节十六进制表示，用于发现错 key/轮换关系；它不是密钥，也不能替代 secret inventory。

### 2.2 Detached verification evidence

独立 `verify` 在 clean 时可通过 `--evidence <new-file>` 写出归档树之外的版本化证据。主要字段：

| 字段 | 含义 |
|---|---|
| `schemaVersion` | 固定为 `coding-agent-event-archive-verification-evidence/v1` |
| `evidenceId` / `verifiedAtUtc` | 本次验证证据 ID 与完成读取的 UTC 时间 |
| `subject.archiveId` | 被验证 archive ID |
| `subject.manifestSha256` | verifier 本次实际读取的 `manifest.json` SHA-256 |
| `subject.archiveContentTreeSha256` | 对 `manifest.json` 与全部 segment 的相对路径 + 实际文件 SHA-256 做长度前缀、排序后的内容树承诺 |
| `subject.archiveContentTreeEntries` | 内容树条目数；clean v1 archive 为 manifest + segment 数 |
| `subject.archiveKeyId` | manifest 中非秘密 archive key ID |
| `verifier` | verification schema、assembly/version、实际 verifier artifact 文件名和 SHA-256 |
| `verification` | 完整 `coding-agent-event-archive-verification/v1` 结果和所有 failure counters |
| `authentication` | `none`，或使用独立 evidence key 的 labeled HMAC-SHA256、非秘密 keyId 和 HMAC |
| `limitations` | 单次读取证明、密钥托管、不可变存储、restore/semantic compare 等边界 |

证据只在完整 verification clean 时写出；dirty archive 不产生“成功证据”。输出使用同父目录临时文件、flush-to-disk 和无覆盖原子 rename，拒绝已有目标、archive tree 内部路径及 reparse/symbolic-link traversal。内容树绑定的是本次 verifier 实际读取的 archive bytes，不声明后续文件不会变化。

`--evidence-key-env` 是可选的；不提供时证据明确标记为未认证。提供时 key 必须是独立的 32-byte base64 key，代码会拒绝与 archive key 相同的 key material。当前 HMAC 不是公开签名，也没有内置 PKI transparency log；独立审计方若不能持有共享 HMAC key，应由外部签名/attestation 服务签署证据 digest。

`verify-evidence` 消费上述 detached artifact，输出 `coding-agent-event-archive-verification-evidence-check/v2`。它严格解析 evidence 和当前 manifest，要求 evidence 内嵌的是 clean/read-only verification report；生产 clean 结果还要求 evidence 本身为 HMAC-authenticated 且提供匹配的 `--evidence-key-env`。默认 compatibility trust root 只接受当前运行 verifier 的 exact artifact identity；也可显式提供 digest-pinned、限期、只列 reader-supported schema 的 reviewed verifier policy。随后它对当前 copy 的精确 `manifest.json + segments/` 集合执行两遍有界读取，重算 manifest SHA-256、content-tree digest 和 entry count，并核对 archive ID/keyId。两遍之间发生变化、额外 entry、reparse point、错 key、未认证 evidence、过期/漂移 policy、unknown schema、unlisted verifier 或任一 digest/identity mismatch 都返回 integrity failure。

该命令不接收 `--key-env`，不解密或解压 segment，也不重跑 Job/Event 语义验证。因此它适合无 archive key 的 custody/control-plane 对已验证 encrypted copy 做 drift 检查，但**不能替代** copy 上先执行的完整 `verify --key-env ... --evidence ...`，也不能证明检查结束后的不可变性。

### 2.3 Storage observation 与 custody receipt

`coding-agent-event-archive-storage-observation/v1` 是外部存储控制面生成、调用方提供并由命令行 SHA-256 pin 的严格 JSON。它必须绑定与 authenticated evidence 完全相同的 `EventArchiveVerificationSubject`，并包含：

- `observationId` 与 `observedAtUtc`；时间不得早于 evidence，也不得超过 `--max-observation-age-minutes`，未来偏差上限为 5 分钟；
- provider：`aws-s3` / `azure-blob` / `google-cloud-storage` / `custom-worm`；对应 object version kind 分别为 `s3-version-id` / `azure-version-id` / `gcs-generation` / `custom-immutable-version`；
- 仅以 SHA-256 表示的 locator、account identity 和 observer identity；禁止把原始 URI、bucket/container、account principal 写入 observation/receipt；
- object version、ETag、content length、object SHA-256 与 provider metadata SHA-256；
- retention mode 仅允许 `compliance` 或 `external-worm`，必须 `lockEnabled=true`，retain-until 必须晚于 observation 且不早于显式未来 retention floor；
- observer tool identity/version 与 `authenticatedProviderApi=true`；
- 有界 limitation 列表。

`record-custody` 重新验证 authenticated evidence 和当前 encrypted archive copy，再双读 evidence/observation 并由 evidence checker 双遍读取 current copy。成功后在 archive tree 外原子写入、不覆盖 `coding-agent-event-archive-custody-receipt/v1`。receipt 绑定 evidence artifact SHA-256/HMAC keyId/compatibility、storage observation artifact SHA-256、object identity、retention、observer、最低保留期、最大 observation age 和实际 recorder artifact identity，并使用与 evidence key **不同实际 key material** 的 labeled HMAC-SHA256。

`verify-custody` 输出 `coding-agent-event-archive-custody-receipt-check/v1`，再次执行上述 current-copy/evidence/observation 验证，并双读 receipt；运行期间任一 artifact 漂移、HMAC 错误、retention/freshness 不满足或 recorder identity 不匹配均不能 clean。当前 recorder compatibility 是 exact current artifact：mixed-version rolling overlap 会使旧 receipt fail closed；升级应冻结/排空并保持 record/verify 使用同一 artifact，或升级后写入新的 receipt 路径。

这个流程不调用云 API、不上传、不覆盖、不删除、不 restore、不 decrypt，也不证明 observation producer 真实读取了 provider API。observation SHA pin 和 receipt HMAC 不是公钥签名、DSSE、Sigstore/Rekor transparency 或 SLSA provenance；真实 object version、retention lock/WORM、权限与 API 行为仍必须在目标云环境独立验收。

### 2.4 Record envelope

解密并解压一个 segment 后得到：

```json
{
  "schemaVersion": "coding-agent-event-archive-record/v1",
  "eligibilityTimestampUtc": "...",
  "snapshot": {
    "job": {},
    "events": [],
    "idempotency": null
  }
}
```

它包含完整 Job snapshot，因此 ciphertext size、解密后的数据和 verifier 运行环境都按源码/Prompt/命令输出级别的敏感数据管理。

## 3. Retention plan 绑定规则

create 强制接收一个已审查的 `coding-agent-event-retention-plan/v1` 或 `/v2`。两个版本共同要求：

- `readOnly` 必须为 `true`；
- `destructiveActionsEnabled` 必须为 `false`；
- `integrity.isClean` 必须为 `true`；
- plan provider 必须匹配 source provider；
- CLI `--cutoff-utc` 必须与 plan cutoff 完全相同；
- plan eligibility timestamp source 必须与 archive source 一致；File plan 的 `job.completedAt` 只映射到 archive 的 `AgentRunJob.CompletedAt`，不会接受任意字符串；
- eligible statuses 必须是固定的 Succeeded/Failed/Cancelled 集合；
- plan 不能比 `--max-plan-age-hours` 更旧，默认 24 小时，最大 168 小时；
- plan 不能有超过 5 分钟的未来时间；
- minimum terminal age 至少 24 小时；
- plan 必须声明至少一个 eligible Job；
- 未设置 `--from-utc` 时，归档 discovery aggregate 必须与 plan 的 eligible Jobs/Events 完全一致。

### 3.1 v1 aggregate-only 兼容路径

v1 不含源 Job IDs 或 `membershipBinding`。manifest 绑定 plan artifact 的 SHA-256、provider、cutoff、时间和 aggregate，但不会把 plan-time Job ID 集合加密绑定到稍后执行的 archive batch。source 在 create 期间会双遍读取并比较，但 plan 生成到 archive create 之间仍可能发生同 aggregate 的成员替换。删除审批不得只依赖 v1 plan + archive clean 标记。

如果使用 `--from-utc` 做计划总窗口的有界子批次，v1 只要求该子批次 Job/Event aggregate 不超过 plan aggregate；审批系统必须另外维护批次覆盖、无重叠和最终总量对账。若操作员对 v1 plan 误传 `--binding-key-env`，create 会 fail closed，避免把 v1 误认为已经提供成员绑定。

### 3.2 v2 candidate-set commitment

v2 必须包含严格反序列化且合法的 `membershipBinding`：scheme 为 `hmac-sha256/candidate-set-v1`，candidate count 与 plan aggregate 一致，keyId 和 candidate-set HMAC 均为固定格式。create 还必须提供与生成 plan 时相同的独立 32-byte binding key：

- 只允许 `--binding-key-env <name>`；
- 环境变量值必须是 base64 编码、解码后恰好 32 bytes；
- keyId 必须匹配；
- archive discovery 重新计算的 candidate-set HMAC 必须 fixed-time 匹配；
- provider、cutoff、terminal status、eligibility timestamp、Event count、minimum/maximum sequence 和 `LastEventSequence` 都进入 commitment；
- aggregate 相同但 JobId 被替换会失败。

v2 当前只支持没有 `--from-utc` 的完整候选窗口。因为 plan 只有完整集合 root commitment，没有 lower-bound subset/Merkle proof，任何 v2 子批次都会 fail closed。

candidate-set commitment 不绑定 Job/Event payload bytes。归档 payload 的当前值由 create 两遍完整内容读取、plaintext digest、每 segment 认证和 source snapshot HMAC 保护；它仍不能替代数据库 snapshot，不能完全排除 plan/archive 间 ABA，也不能授权 source 删除。

## 4. 密码学合同与密钥保管

### 4.1 算法

- master key：base64 编码后由环境变量提供，解码后必须恰好 32 bytes；全零测试 key 被拒绝；
- 压缩：gzip，先压缩后加密；
- segment 加密：AES-256-GCM；
- nonce：每个 segment 随机 12 bytes；
- tag：16 bytes；
- key derivation：以 master key 为 HMAC-SHA256 key，对带版本的 label 派生用途隔离 key；
- AAD：manifest schema、archive ID、segment index、plaintext bytes、compressed bytes；
- manifest：使用独立 label 派生 key 后 HMAC-SHA256；
- source snapshot、segment plaintext 和 compressed payload：分别使用独立 label 派生 HMAC key；
- ciphertext：SHA-256；
- 固定长度整数在 source snapshot HMAC 中使用 big-endian 编码。

一个 archive 内每个 segment 的加密 key 都由 `archiveId + segmentIndex` 独立派生；nonce/tag/key 不写入命令行。manifest 会保存 nonce、tag、digest/HMAC 和非秘密 `keyId`，不会保存 master key。

### 4.2 密钥保管要求

当前实现只支持从环境变量读取 archive master key 和可选的 v2 membership binding key，不等于完成生产 secret management。两把 key 必须用途隔离，不得复用。生产运行至少应满足：

1. master key 由受控 secret provider 注入短生命周期进程环境，不写入脚本、命令行、日志、CI artifact、shell history 或 manifest；
2. archive creator、verifier 和未来 restore worker 使用独立服务身份，runtime API/Worker 不持有 archive key；
3. 分别记录 archive master key 与 membership binding key 的 `keyId -> KMS key/version/rotation/escrow` 外部 inventory；
4. key 轮换不能先销毁旧 key，必须完成旧归档抽样 verify/restore 和 retention 决策；
5. 密钥可用性、双人恢复审批、break-glass、撤销和审计需要外部 KMS/HSM 流程；
6. evidence HMAC key 与 archive encryption key、retention membership binding key 必须使用不同 key material、不同 secret inventory 项和独立轮换计划；
6. verifier 主机上的 page file、crash dump、诊断工具和内存采集按可能包含 plaintext 处理。

进程会尽力清零 master key、plaintext、compressed、ciphertext 临时数组和文件读取缓冲，但托管运行时、序列化器、数据库驱动和 OS 不提供“所有副本均可证明清零”的保证。

## 5. Source 读取与一致性

### 5.1 通用流程

create 执行：

1. 读取并验证 retention plan；
2. source permission/path preflight；
3. 第一次 discovery，按 eligibility timestamp + Job ID 稳定排序并限制 `--max-jobs`；
4. 对每个 candidate 加载完整 snapshot，校验终态、身份、Event sequence、count、`LastEventSequence`、时间顺序、Event JobId 和字节上限；
5. 每 Job 压缩、加密并写入 staging segment；
6. 第二次 discovery，要求候选集合与第一次完全一致；
7. 第二次逐 Job 加载完整 snapshot，要求 plaintext digest 与第一次完全一致；
8. 写 manifest，发布目录；
9. 对已发布目录立即运行 read-only verifier。

双遍读取能发现归档执行期间的大多数候选或内容变化，但它不是跨整个批次的数据库/文件系统事务快照。生产 source 必须 quiescent，或使用由平台提供且经过演练的 filesystem/database snapshot；否则中间发生变化后又恢复原值的 ABA 场景仍不能由双遍比较完全排除。

### 5.2 File provider

- source 是 File Job Store 目录；
- eligibility 使用 Job 的 `CompletedAt`；
- snapshot 文件按有界流式方式读取，不使用不受控 `ReadAllBytes`；
- source、plan、archive 三棵路径不能危险重叠；
- 读取路径及其现存祖先/leaf 不能是 reparse point；
- persisted filename、Job ID 和 payload 必须一致。

File provider 适合合同测试和受控离线数据，但普通目录双遍读取不等于 filesystem snapshot，也不能替代 SQL 生产验收。

### 5.3 SQL Server provider

- eligibility 使用 `agent.AgentJobs.UpdatedAt`，比 File `CompletedAt` 更保守；
- connection string 只能由 `--connection-string-env` 指定的环境变量读取；
- builder 强制 `ApplicationIntent=ReadOnly`，但这不是授权边界；
- `HAS_PERMS_BY_NAME` preflight 要求对 `agent.AgentJobs` 与 `agent.AgentJobEvents` 有 `SELECT`，并拒绝这两张表上的 `INSERT`、`UPDATE`、`DELETE`；
- discovery 与 Event 读取均有上限和 ordered paging；
- Job authoritative columns 与 JSON payload 必须一致。

权限 preflight 只是 runtime fail-closed 检查，不是完整的 least-privilege 证明。它没有证明该 identity 不具有 schema/database/server 级 DDL、`EXECUTE`、ownership chaining、impersonation、代理作业或其他可间接写入权限。生产上线仍需人工审计登录、用户、角色、显式/继承权限和可执行模块，并在真实 SQL Server 上保留审计证据。

当前 SQL 两遍读取使用独立连接/命令，不处于一个 snapshot transaction。必须在真实 SQL 上决定并演练：quiesce、数据库 snapshot、readable replica 一致性边界或显式 SNAPSHOT transaction；不能把 File 测试结果当 SQL 验收。

## 6. 有界资源控制

| 参数 | 范围 | 默认值 | 作用 |
|---|---:|---:|---|
| `--max-plan-age-hours` | 1–168 | 24 | plan 最大年龄 |
| `--max-jobs` | 1–100000 | 1000 | 单批 Job 上限，也是 verify manifest/segment 上限 |
| `--page-size` | 1–1000 | 250 | SQL Event page size |
| `--max-events-per-job` | 1–10000000 | 1000000 | 单 Job Event 上限 |
| `--max-snapshot-bytes` | 1 MiB–512 MiB | 64 MiB | 单 Job plaintext/compressed/ciphertext 与 verifier 解压上限 |
| `--timeout-seconds` | 1–600 | 30 | SQL command timeout |

每个 Job 当前会在某些阶段同时存在 plaintext、compressed、ciphertext、序列化对象和数据库字符串，因此最大内存峰值可能是 `--max-snapshot-bytes` 的数倍。512 MiB 是语法上限，不是推荐生产默认值。生产批次必须通过代表性数据测量 working set/GC/pagefile，并根据 Pod/VM limit 下调。

## 7. 命令

先构建：

```powershell
dotnet build F:\kakou\tools\CodingAgent.EventArchive\CodingAgent.EventArchive.csproj -c Release
```

生成用途隔离的 32-byte key 的一次性示例（生产应由 KMS/secret provider 生成和注入）：

```powershell
$archiveKey = [byte[]]::new(32)
[Security.Cryptography.RandomNumberGenerator]::Fill($archiveKey)
$env:CODING_AGENT_EVENT_ARCHIVE_KEY = [Convert]::ToBase64String($archiveKey)
[Security.Cryptography.CryptographicOperations]::ZeroMemory($archiveKey)

$bindingKey = [byte[]]::new(32)
[Security.Cryptography.RandomNumberGenerator]::Fill($bindingKey)
$env:CODING_AGENT_RETENTION_BINDING_KEY = [Convert]::ToBase64String($bindingKey)
[Security.Cryptography.CryptographicOperations]::ZeroMemory($bindingKey)

$evidenceKey = [byte[]]::new(32)
[Security.Cryptography.RandomNumberGenerator]::Fill($evidenceKey)
$env:CODING_AGENT_EVENT_ARCHIVE_EVIDENCE_KEY = [Convert]::ToBase64String($evidenceKey)
[Security.Cryptography.CryptographicOperations]::ZeroMemory($evidenceKey)
```

第二把 key 只在 plan 为 v2 时使用，必须与生成该 plan 的 binding key 相同，但不得与 archive master key 相同。第三把 evidence key 只用于 detached verification evidence HMAC，必须与前两把 key 用途隔离；不需要认证 evidence 时不要设置该环境变量。

### 7.1 File create

```powershell
dotnet run --project F:\kakou\tools\CodingAgent.EventArchive\CodingAgent.EventArchive.csproj `
  -c Release --no-build -- create `
  --provider file `
  --path F:\data\coding-agent-jobs `
  --plan F:\evidence\event-retention-plan.json `
  --cutoff-utc 2026-08-17T00:00:00Z `
  --archive F:\archives\coding-agent-events\batch-2026-08-17 `
  --key-env CODING_AGENT_EVENT_ARCHIVE_KEY `
  --binding-key-env CODING_AGENT_RETENTION_BINDING_KEY `
  --max-jobs 1000 `
  --page-size 250 `
  --max-events-per-job 1000000 `
  --max-snapshot-bytes 67108864 `
  --json
```

若 plan 为 v1，可增加 `--from-utc` 做子批次，但必须由外部审批/对账流程保证覆盖和无重叠。v2 plan 禁止 `--from-utc`。如果示例中的 plan 是 v1，应删除 `--binding-key-env`；如果是 v2，则必须保留并提供匹配 key。

### 7.2 SQL Server create

```powershell
$env:ConnectionStrings__CodingAgent = '<由 secret provider 注入的只读连接串>'

dotnet run --project F:\kakou\tools\CodingAgent.EventArchive\CodingAgent.EventArchive.csproj `
  -c Release --no-build -- create `
  --provider sqlserver `
  --connection-string-env ConnectionStrings__CodingAgent `
  --plan F:\evidence\event-retention-plan-sql.json `
  --cutoff-utc 2026-08-17T00:00:00Z `
  --archive F:\archives\coding-agent-events\sql-batch-2026-08-17 `
  --key-env CODING_AGENT_EVENT_ARCHIVE_KEY `
  --binding-key-env CODING_AGENT_RETENTION_BINDING_KEY `
  --timeout-seconds 30 `
  --json
```

命令拒绝 `--connection-string`、`--connection-string=<secret>`、`--key`、`--key=<secret>`、`--binding-key`、`--binding-key=<secret>`、`--evidence-key` 和 `--evidence-key=<secret>`，避免 secret 出现在 process arguments 或错误日志。verify 也拒绝 create-only 的 connection/binding/source/plan 参数，防止无效配置被静默接受。

### 7.3 只读 verify

```powershell
dotnet run --project F:\kakou\tools\CodingAgent.EventArchive\CodingAgent.EventArchive.csproj `
  -c Release --no-build -- verify `
  --archive F:\archives\coding-agent-events\batch-2026-08-17 `
  --key-env CODING_AGENT_EVENT_ARCHIVE_KEY `
  --evidence F:\evidence\archive-verification\batch-2026-08-17.json `
  --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_EVIDENCE_KEY `
  --max-jobs 1000 `
  --max-events-per-job 1000000 `
  --max-snapshot-bytes 67108864 `
  --json
```

verify 不需要 source/plan/connection string，也不会写 restore。它验证：

- manifest schema、严格 JSON、HMAC、provider、时间关系、v1/v2 plan evidence 和所有上限；
- archive tree 精确集合、路径安全、segment index/文件名；
- ciphertext SHA-256、AES-GCM tag、compressed/plaintext HMAC；
- record schema、终态 eligibility、Job/Event identity、sequence、count、`LastEventSequence`、时间单调性；
- 状态/字节/Event aggregate；
- source snapshot fingerprint。

若设置 `--evidence`，verify 仅在上述检查全部 clean 后写出 detached evidence；evidence 输出不得位于 archive tree 内，默认不覆盖，且 `--evidence-key-env` 只能与 `--evidence` 一起使用。`--json` 的 stdout 仍保持 verification report schema，证据写入单独文件，避免把历史消费者静默切换到包装 schema。

### 7.4 无 archive key 的 encrypted copy drift 检查

先在目标 copy 上执行上一节的完整 `verify` 并生成 authenticated evidence；`verify-evidence` 默认只接受 evidence 中与当前运行中 verifier assembly 的名称、informational version、artifact filename 和 SHA-256 全部完全匹配的 identity。若升级 reader 后仍需接受经过审查的旧 verifier，可创建外部 policy；policy 只能列出当前 reader 已实现的 evidence/manifest/verification schema，并且 verifier identity 必须逐字段精确匹配。示例 policy：

```json
{
  "schemaVersion": "coding-agent-event-archive-verification-evidence-policy/v1",
  "policyId": "11111111-1111-1111-1111-111111111111",
  "validFromUtc": "2026-08-18T00:00:00Z",
  "validUntilUtc": "2026-11-16T00:00:00Z",
  "requireAuthenticatedEvidence": true,
  "evidenceSchemaVersions": [
    "coding-agent-event-archive-verification-evidence/v1"
  ],
  "manifestSchemaVersions": [
    "coding-agent-event-archive-manifest/v1"
  ],
  "verificationSchemaVersions": [
    "coding-agent-event-archive-verification/v1"
  ],
  "allowedVerifiers": [
    {
      "verificationSchemaVersion": "coding-agent-event-archive-verification/v1",
      "assemblyName": "CodingAgent.EventArchive",
      "informationalVersion": "<从已审查 evidence 精确复制>",
      "artifactName": "CodingAgent.EventArchive.dll",
      "artifactSha256": "<从已审查 evidence 精确复制的 64 位大写十六进制>"
    }
  ],
  "limitations": [
    "This exact-artifact allowlist is not a public signature or transparency log."
  ]
}
```

policy 有效期必须为正且最长 366 天，`requireAuthenticatedEvidence` 必须为 `true`，unknown/duplicate 属性、重复 allowlist entry、未来/未知 schema、空 verifier 集合或越界文本均 fail closed。policy 本身必须位于 archive tree 外、不得与 evidence 是同一文件，并通过命令行中的 uppercase SHA-256 pin 绑定到外部审批记录；hash pin 不是签名，仍依赖调用方/流水线保护批准的 digest。

后续 custody/control-plane 可在不持有 archive key 时运行：

```powershell
$env:CODING_AGENT_EVENT_ARCHIVE_EVIDENCE_KEY = '<独立 32-byte base64 evidence key>'
$policySha256 = (Get-FileHash F:\evidence\archive-verifier-policy.json -Algorithm SHA256).Hash

dotnet run --project F:\kakou\tools\CodingAgent.EventArchive\CodingAgent.EventArchive.csproj `
  -c Release --no-build -- verify-evidence `
  --archive F:\immutable-copy\coding-agent-events\batch-2026-08-17 `
  --evidence F:\evidence\archive-verification\batch-2026-08-17.json `
  --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_EVIDENCE_KEY `
  --verifier-policy F:\evidence\archive-verifier-policy.json `
  --verifier-policy-sha256 $policySha256 `
  --max-jobs 1000 `
  --max-snapshot-bytes 67108864 `
  --json
```

上例中的 `$policySha256` 必须来自已批准 policy 文件的 `Get-FileHash -Algorithm SHA256` 结果；policy 文件修改后必须重新审批 digest。若不提供 policy，工具使用 built-in exact-current-artifact trust root。`verify-evidence` 拒绝 archive `--key-env`、provider/source/plan/connection/binding/cutoff 参数、verify 模式下的 policy 参数和 direct/inline evidence key。它只读 archive/evidence/policy，不写输出 artifact、restore 或 source；authenticated evidence 缺 key、错 key，evidence 本身未认证，policy 过期、digest 不符、schema unsupported 或 verifier 不在 exact allowlist 中时均不能得到 clean 结果。输出 schema 已升级为 `coding-agent-event-archive-verification-evidence-check/v2`，新增 compatibility/policy 结果；依赖 `/v1` check 输出的消费者必须在冻结提交和 drain 条件下升级，不能静默忽略新字段。把 JSON、退出码、evidence/policy SHA-256、object version/etag、retention lock 与检查时间写入外部审计系统。

### 7.5 External storage custody receipt（无 archive key）

```powershell
$env:CODING_AGENT_EVENT_ARCHIVE_EVIDENCE_KEY = '<32-byte base64 evidence key>'
$env:CODING_AGENT_EVENT_ARCHIVE_CUSTODY_KEY = '<different 32-byte base64 custody key>'
$observationSha256 = (Get-FileHash F:\evidence\storage-observation.json -Algorithm SHA256).Hash

dotnet run --project tools/CodingAgent.EventArchive/CodingAgent.EventArchive.csproj -c Release --no-build -- record-custody `
  --archive F:\archive-copy `
  --evidence F:\evidence\verification.json `
  --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_EVIDENCE_KEY `
  --storage-observation F:\evidence\storage-observation.json `
  --storage-observation-sha256 $observationSha256 `
  --custody-receipt F:\evidence\custody-receipt.json `
  --custody-key-env CODING_AGENT_EVENT_ARCHIVE_CUSTODY_KEY `
  --minimum-retention-until-utc 2027-08-01T00:00:00Z `
  --max-observation-age-minutes 60 `
  --json
```

同一组只读输入改用 `verify-custody` 即可复验 receipt。可选 verifier policy 的路径和 SHA-256 规则与 `verify-evidence` 相同。两个 custody 操作都明确拒绝 `--key-env`、provider/source/plan/connection/binding/cutoff/create bounds 和 direct `--custody-key`。receipt、observation、evidence、policy 必须彼此不同且都位于 archive tree 外；record 目标已存在时失败且不遗留 owned temporary file，verify 不写任何 artifact。



| 退出码 | 含义 | 运维动作 |
|---:|---|---|
| 0 | create 完成且发布后 verify clean、独立 full verify clean，或 authenticated `verify-evidence` 的 schema/verifier policy 与当前 copy bytes 全部匹配 | 仅允许进入下一审批阶段，不允许直接删除 source |
| 2 | 参数/用法错误 | 修正命令；不要重用不确定 artifact |
| 3 | 完整性、认证、计划或 eligibility 失败 | 隔离 artifact，调查 source/plan/key/篡改/并发变化；阻断删除 |
| 4 | 读取、写入、SQL、取消或运行时失败 | 保留日志和 staging 调查；确认没有把半成品当正式 archive |

任何非零退出码都必须阻断 restore/delete 审批。仅存在 `manifest.json` 或目标目录不代表 create 成功。

## 8. 独立恢复工具

### 8.1 身份与信任边界

`CodingAgent.EventArchive` 保持只读，不获得 restore mutation。恢复由独立 project `tools/CodingAgent.EventArchiveRestore` 执行，并应使用与 API、Worker、archive creator/verifier、custody control-plane 都不同的受控 operations runner 与凭据。恢复 project 只引用 `CodingAgent.Domain`、`CodingAgent.EventArchive.Core` 和其传递依赖 `CodingAgent.EventRetention.Core`；它不引用 `CodingAgent.Api`、Application、Infrastructure 或旧的 `CodingAgent.EventArchive` / `CodingAgent.EventRetention` executable。共享 archive/retention 格式与读取代码位于 Core project，CLI-only SQL source、custody 和命令入口不会进入 restore dependency closure。

Production CI 使用 framework-dependent、无 apphost 的发布方式，只把 reviewed DLL closure、published help 和 SQL provisioning script 放入 `event-archive-restore` artifact；主 API/Worker image 不包含该 executable。发布后必须运行 `tools/ci/validate_event_archive_restore_artifact.py`：它对文件树、regular-file/link 边界、文件数/总字节、允许的一方文件、deps graph、help contract、SQL script canonical checksum，以及 write-capable restore role 与 SELECT-only recovery role 的精确 GRANT/DENY 合同做 fail-closed 检查；role contract 必须包含有效的 `ALTER ANY USER`、`ALTER ANY ROLE`、`TAKE OWNERSHIP` 与 `EXECUTE` DENY，并拒绝不存在的 database-wide `IMPERSONATE ANY USER` token。validator 只在全部 clean 后原子写入 `validation-report.json`，report 预先存在时直接失败，避免复用 stale evidence。

### 8.1.1 Restore publication attestation 与消费验证

Production CI 的 durable 消费面是 `event-archive-restore-attested-<commit>-<run>-<attempt>` publication，而不是 build job 的 transient staging。staging 只在 default-branch `push` 且全部 build/test/security Gate 成功后产生，保留 1 天，并把 immutable artifact ID 和 digest 传给受 `production-artifact` environment 保护的独立 attestation job。后者按 ID 下载、要求 digest mismatch 为 error、重新验证 restore artifact，并把 source commit/ref、workflow ref/SHA、run identity、environment、source artifact ID/digest、validation report digest 与全部 payload subject 纳入 strict custom predicate。

Publication 包含：

- `event-archive-restore/`：经过再次验证的 restore payload；
- `subjects.sha256`：全部 payload regular file 的 canonical checksum manifest；
- `predicate.json`：`coding-agent-event-archive-restore-publication-predicate/v1` custom predicate；
- `attestation-bundle.json`：GitHub/Sigstore bundle；
- `publication.json`：attestation ID/URL、source artifact、subject、predicate 与本地结构校验结果。

`event_archive_restore_publication.py verify` 只对 JSON schema、duplicate member、path/file identity、canonical bytes、in-toto subject、predicate 与 publication metadata 做 fail-closed 内容校验，不实现公钥/证书/transparency-log 验证。因此 `publication.json.localChecks.signatureVerifiedByPublicationScript` 必须保持 `false`。CI 只有在随后 `gh attestation verify` 以 exact repository、signer workflow、signer digest、source digest/ref、custom predicate type 和 `--deny-self-hosted-runners` 成功后，才上传 durable publication。消费者必须重复同一密码学验证，并从受保护发布记录取得 expected identity；不得把 publication 自带字段同时当 observation 和 expectation。

Attestation 尝试完成后，独立 cleanup job 无 checkout、无 OIDC、无 attestation 权限，仅以 `actions: write` 按 immutable ID 删除 staging；HTTP `204` 或 artifact 已过期的 `404` 才通过。1-day retention 是取消/异常兜底，不是期望保留期，也不能把 staging 当作可恢复的正式发布物。

本地 synthetic bundle 和 workflow 合同测试只能证明 parser/绑定/静态编排；未在本机执行真实 GitHub OIDC、Fulcio/Rekor、GitHub artifact attestation 或 environment protection。真实 run 通过前，不能声称 restore publication provenance 已生产验收；即使真实 attestation 通过，也仍不证明 KMS/HSM/WORM、生产 SQL 权限/HA、恢复后应用兼容、RTO/RPO 或 source delete 已获授权。

所有敏感输入只能通过命名环境变量提供：archive key、restore-evidence key、SQL connection string 和 target marker 均拒绝 direct/inline value。archive key 与 evidence key 的实际 byte material 必须不同。目标路径、evidence 路径与 archive tree 必须隔离，且任何既有目标或 evidence 都不会被覆盖。

所有新 `restore` 和 `recover-evidence` 还必须提供 `--runtime-policy <strict-read-only-json>`。bundle schema 固定为 `coding-agent-event-archive-restore-runtime-policy/v1`：

```json
{
  "schemaVersion": "coding-agent-event-archive-restore-runtime-policy/v1",
  "imageDigestSha256": "<64 uppercase hex>",
  "toolArtifactSha256": "<64 uppercase hex>",
  "sandboxPolicySha256": "<64 uppercase hex>",
  "environmentPolicySha256": "<64 uppercase hex>",
  "egressPolicySha256": "<64 uppercase hex>",
  "workloadIdentitySha256": "<64 uppercase hex>",
  "policyAttestationSha256": "<64 uppercase hex>"
}
```

runtime-policy bundle 最大 64 KiB，必须是 detached regular non-reparse file，使用无 BOM/NUL/CR 的 UTF-8 并以 LF 结尾；duplicate、unknown、missing member、unsupported schema 或非 canonical 大写 SHA-256 都 fail closed。它不得与 archive、target、evidence 或 `<evidence>.prepared.json` 重叠。工具同时记录 raw bundle bytes SHA-256（`bundleSha256`）与 canonical claims SHA-256（`claimsSha256`），因此只改变 whitespace 或 member order 而 claims 不变也会触发 byte-drift 拒绝。

恢复固定执行三遍完整 archive read：

1. 正式 `EventArchiveVerifier` 做密码学 preflight；任何 manifest、segment、HMAC、AES-GCM、tree 或语义问题在 target 初始化前失败；
2. 独立 restore reader 完整读取并生成 expected semantic entries；
3. 同一 reader 在向 target 写入时重新完整读取，要求 manifest/content aggregate 与第二遍稳定一致。

第三遍写完后，target 必须在 commit/publish 前严格回读；Job count、Event count 和使用 restore-evidence key 计算的 semantic HMAC 都必须与 expected 值一致。archive 三遍任一漂移、目标回读不匹配、上限超出或取消都 fail closed。direct restore 对 runtime-policy 与 signed runtime-observation 各读取三次，并在 prepared receipt 前及 final evidence 前验证原始 bytes 稳定；recovery 对当前 publication policy/observation 各读取两次并要求稳定。

runtime-policy 是由 restore-evidence key 认证的 **operator/controller-supplied expectation**。它只证明本次命令读取到的 bundle bytes 稳定且 claims 被 receipt/evidence 绑定；工具没有独立证明实际运行了 `imageDigestSha256` 指向的镜像，也没有测量或强制 sandbox、read-only mount、secret stripping、deny-egress、workload identity，亦没有验证 `policyAttestationSha256` 所指对象的 OIDC/Fulcio/Rekor/KMS 签名链。生产消费端必须从外部受信控制面取得 expected subject digest、predicate/schema、issuer/workflow identity，不能让 bundle 自带值同时充当 expectation 与 observation。

所有新 `restore` / `recover-evidence` 还强制提供 detached `--runtime-observation` DSSE envelope、`--runtime-observation-trust-bundle`、受保护发布输入给出的 lowercase trust-bundle SHA-256，以及 observation/trust-bundle sequence floor。envelope 的 `payloadType` 固定为 `application/vnd.in-toto+json`，payload 为 in-toto Statement v1；statement 必须以 runtime-policy raw bundle SHA-256 为唯一 subject，predicate schema 固定为 `coding-agent-event-archive-restore-runtime-observation/v1`，签名算法固定为 ECDSA P-256/SHA-256 P1363。trust bundle 最多 256 KiB，使用 `coding-agent-event-archive-restore-runtime-observation-trust-bundle/v1`，其 raw bytes 必须匹配外部 pin；bundle/key validity、key revoke、observation ID revoke、bundle sequence 与 observation sequence floor 任一不满足都 fail closed。observation 最长有效 15 分钟，并要求以下十项结果全部为 true：image digest、tool artifact、sandbox policy、environment policy、egress policy、workload identity、policy attestation、read-only mount probe、sentinel-secret probe、deny-egress probe。

signed runtime-observation 证明的是“pinned organizational key 对 exact short-lived DSSE/in-toto statement 签名，且该 statement 声明十项检查成功并与 runtime-policy exact match”。restore verifier 不独立证明 observer 正确读取了 Kubernetes `Pod.status.containerStatuses[].imageID`、Bound ServiceAccount Token/TokenReview、admission 状态或网络/挂载实际行为，也不证明目标集群确实强制这些控制。历史 `verify-evidence` 只认证 evidence 内嵌的 policy/observation binding，不重新读取原 DSSE、trust bundle，也不查询当前 Kubernetes；它不能替代 Fulcio/Rekor、KMS/HSM/WORM 和真实 SQL/Kubernetes/HA/RTO/RPO 验收。

### 8.2 File 目标

File restore 只接受 File-provider archive。目标目录必须完全不存在；工具在同父目录创建自有 staging，逐 Job 写 strict JSON，拒绝额外 entry、reparse point、非法文件名、重复 Job、超大 snapshot 或不一致 Event sequence。全部回读 clean 后才用同卷 `Directory.Move` 原子发布。失败只清理本次创建且仍受 ownership 约束的 staging；既有目录绝不会被递归清理、merge 或替换。

### 8.3 SQL Server 目标

SQL restore 只接受 SqlServer-provider archive，并要求：

1. 专用、非系统、非生产、预先创建且 schema-compatible 的空数据库；
2. 先应用 `docs/sql-server-schema.sql`，再由 migration 身份以受保护的 64 位大写十六进制 marker 执行 `deploy/sql/event-archive-restore-target.sql`；
3. 写入恢复 login/user 只加入 `coding_agent_event_archive_restore`；该 role 只获得 marker table 的 `SELECT`，以及 `AgentJobs` / `AgentJobEvents` 的 `SELECT, INSERT`，并显式拒绝 target update/delete、schema ownership/DDL、user/role management 与 procedure execution；
4. evidence recovery 必须使用另一个 login/user，且只加入 `coding_agent_event_archive_restore_recovery`；该 role 对 marker、`AgentJobs`、`AgentJobEvents` 只有 `SELECT`，显式拒绝 target `INSERT/UPDATE/DELETE/ALTER/TAKE OWNERSHIP` 与 schema/database privilege-management 权限；两种身份都不得属于除 `public` 与当前 required role 外的额外 database role；
5. 写入恢复 connection string 的 Initial Catalog 必须与 `--expected-database` exact match，并使用 `ApplicationIntent=ReadWrite`；recovery 使用 `ApplicationIntent=ReadOnly`，但这只是路由意图，不是授权边界；两种操作的 marker 都必须与 `--target-marker-sha256-env` exact match；
6. runtime preflight 仅接受 EngineEdition `1/2/3/4/5/8`，拒绝 `ORIGINAL_LOGIN()` 与当前 server identity 不一致、required role 缺失、额外 database role、sysadmin/securityadmin/serveradmin、db_owner/db_securityadmin/db_ddladmin，以及不符合当前操作的 table/column DML、database/schema covering DML/DDL/CONTROL、agent object `EXECUTE` 与 privilege-management capability。SQL Server 不存在 database-wide `IMPERSONATE ANY USER`；因此工具使用 `sys.database_permissions`、`sys.user_token`、`sys.database_principals` 与 `HAS_PERMS_BY_NAME(..., USER, IMPERSONATE)` 枚举 direct、nested-role、`public` 等 effective user impersonation；target principal 集合包含 certificate-mapped `C` 与 asymmetric-key-mapped `K` database user，并在 EngineEdition `1/2/3/4/8` 对包括 certificate/asymmetric-key mapped login 在内的 LOGIN securable 枚举 specific impersonation；Azure SQL Database `EngineEdition=5` 不执行 SERVER/LOGIN securable query，只执行 database-scope contract；logical server login、`loginmanager`、Microsoft Entra/external administrator 与 IAM 必须由部署审计独立复核。recovery 若实际拥有任一 target mutation permission 会在读取前失败。该执行点检查不代替对 login/user/role、ownership chaining、module signing、外部管理员与 SQL Audit 的人工审计。

工具以 `Serializable` transaction 和 `TABLOCKX,HOLDLOCK` 锁定 `AgentJobs` / `AgentJobEvents` 空表，参数化写入 authoritative Job/Event rows。恢复后的 Job 保持 terminal state 和归档 payload/idempotency，lease/claim/route 均为空，fencing token 为 0，`NextAttemptAt` 为空，避免隔离库中的历史 Job 被误当作可执行 work。事务内完成严格 readback 与 semantic compare 后才 commit；任一 insert、trigger、readback、权限或 count 失败都会 rollback 整批。

SQL Server 的 covering-permission DENY 会压制必要的 child grant，因此 provisioning script 不在 object/schema/database/server 父层显式 `DENY CONTROL`。同样不要加入不存在的 database-wide `IMPERSONATE ANY USER` permission；保留最小 child grant 与 SQL Server 实际支持的 DENY，由 executable 对 effective CONTROL、user/login impersonation、column mutation、procedure execution 与角色漂移做 fail-closed preflight。

### 8.4 命令

先为目标 operations runner 生成并审批严格 runtime-policy、signed runtime-observation 与 pinned trust bundle；sequence floor 必须来自外部不可回滚状态，而不是从待验证 observation 自己读取：

```powershell
$runtimePolicy = 'F:\restore-drill\policy\restore-runtime-policy.json'
$runtimeObservation = 'F:\restore-drill\observation\restore-runtime-observation.dsse.json'
$runtimeObservationTrustBundle = 'F:\restore-drill\observation\trust-bundle.json'
$runtimeObservationTrustBundleSha256 = '<64 lowercase hex from protected release input>'
$runtimeObservationMinSequence = 1
$runtimeObservationMinTrustBundleSequence = 1

$recoveryRuntimePolicy = 'F:\restore-drill\policy\recovery-runtime-policy.json'
$recoveryRuntimeObservation = 'F:\restore-drill\observation\recovery-runtime-observation.dsse.json'
$recoveryRuntimeObservationTrustBundle = 'F:\restore-drill\observation\recovery-trust-bundle.json'
$recoveryRuntimeObservationTrustBundleSha256 = '<64 lowercase hex from protected release input>'
$recoveryRuntimeObservationMinSequence = 1
$recoveryRuntimeObservationMinTrustBundleSequence = 1
```

File restore：

```powershell
$env:CODING_AGENT_EVENT_ARCHIVE_KEY = '<由 secret provider 注入的 32-byte base64 archive key>'
$env:CODING_AGENT_EVENT_ARCHIVE_RESTORE_EVIDENCE_KEY = '<不同的 32-byte base64 evidence key>'
dotnet run --project F:\kakou\tools\CodingAgent.EventArchiveRestore\CodingAgent.EventArchiveRestore.csproj -c Release --no-build -- restore --archive F:\immutable-copy\archive --key-env CODING_AGENT_EVENT_ARCHIVE_KEY --target-provider file --target F:\restore-drill\jobs --evidence F:\restore-drill\evidence\restore.json --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_EVIDENCE_KEY --runtime-policy $runtimePolicy --runtime-observation $runtimeObservation --runtime-observation-trust-bundle $runtimeObservationTrustBundle --runtime-observation-trust-bundle-sha256 $runtimeObservationTrustBundleSha256 --runtime-observation-min-sequence $runtimeObservationMinSequence --runtime-observation-min-trust-bundle-sequence $runtimeObservationMinTrustBundleSequence --max-jobs 1000 --max-events-per-job 1000000 --max-snapshot-bytes 67108864 --timeout-seconds 600 --json
```

SQL restore：

```powershell
$env:CODING_AGENT_EVENT_ARCHIVE_RESTORE_SQL = '<由 secret provider 注入的最小权限连接串>'
$env:CODING_AGENT_EVENT_ARCHIVE_RESTORE_MARKER = '<与 marker table 相同的 64 位大写十六进制值>'
dotnet run --project F:\kakou\tools\CodingAgent.EventArchiveRestore\CodingAgent.EventArchiveRestore.csproj -c Release --no-build -- restore --archive F:\immutable-copy\sql-archive --key-env CODING_AGENT_EVENT_ARCHIVE_KEY --target-provider sqlserver --connection-string-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_SQL --expected-database CodingAgentEventRestoreDrill --target-marker-sha256-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_MARKER --evidence F:\restore-drill\evidence\sql-restore.json --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_EVIDENCE_KEY --runtime-policy $runtimePolicy --runtime-observation $runtimeObservation --runtime-observation-trust-bundle $runtimeObservationTrustBundle --runtime-observation-trust-bundle-sha256 $runtimeObservationTrustBundleSha256 --runtime-observation-min-sequence $runtimeObservationMinSequence --runtime-observation-min-trust-bundle-sequence $runtimeObservationMinTrustBundleSequence --timeout-seconds 600 --json
```

若 commit/publish 已发生但 final evidence 缺失，File 目标可只读恢复 evidence：

```powershell
dotnet run --project F:\kakou\tools\CodingAgent.EventArchiveRestore\CodingAgent.EventArchiveRestore.csproj -c Release --no-build -- recover-evidence --archive F:\immutable-copy\archive --key-env CODING_AGENT_EVENT_ARCHIVE_KEY --target-provider file --target F:\restore-drill\jobs --evidence F:\restore-drill\evidence\restore.json --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_EVIDENCE_KEY --runtime-policy $recoveryRuntimePolicy --runtime-observation $recoveryRuntimeObservation --runtime-observation-trust-bundle $recoveryRuntimeObservationTrustBundle --runtime-observation-trust-bundle-sha256 $recoveryRuntimeObservationTrustBundleSha256 --runtime-observation-min-sequence $recoveryRuntimeObservationMinSequence --runtime-observation-min-trust-bundle-sequence $recoveryRuntimeObservationMinTrustBundleSequence --timeout-seconds 600 --json
```

SQL recovery 必须切换到独立 SELECT-only identity：

```powershell
$env:CODING_AGENT_EVENT_ARCHIVE_RESTORE_RECOVERY_SQL = '<只属于 coding_agent_event_archive_restore_recovery 的连接串>'
dotnet run --project F:\kakou\tools\CodingAgent.EventArchiveRestore\CodingAgent.EventArchiveRestore.csproj -c Release --no-build -- recover-evidence --archive F:\immutable-copy\sql-archive --key-env CODING_AGENT_EVENT_ARCHIVE_KEY --target-provider sqlserver --connection-string-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_RECOVERY_SQL --expected-database CodingAgentEventRestoreDrill --target-marker-sha256-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_MARKER --evidence F:\restore-drill\evidence\sql-restore.json --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_EVIDENCE_KEY --runtime-policy $recoveryRuntimePolicy --runtime-observation $recoveryRuntimeObservation --runtime-observation-trust-bundle $recoveryRuntimeObservationTrustBundle --runtime-observation-trust-bundle-sha256 $recoveryRuntimeObservationTrustBundleSha256 --runtime-observation-min-sequence $recoveryRuntimeObservationMinSequence --runtime-observation-min-trust-bundle-sequence $recoveryRuntimeObservationMinTrustBundleSequence --timeout-seconds 600 --json
```

只读复验 restore evidence；current v4 evidence 必须同时验证 schema-matched sibling `<evidence>.prepared.json` v3 receipt。`verify-evidence` 不接收 runtime-policy/observation 参数，因为它只验证 evidence 中已经认证的历史 bindings，不重新查询 observer 或当前集群：

```powershell
dotnet run --project F:\kakou\tools\CodingAgent.EventArchiveRestore\CodingAgent.EventArchiveRestore.csproj -c Release --no-build -- verify-evidence --evidence F:\restore-drill\evidence\sql-restore.json --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_EVIDENCE_KEY --timeout-seconds 60 --json
```

退出码保持 `0/2/3/4`：成功、用法错误、完整性/认证失败、读写/运行时失败。任何非零都必须阻断删除审批，但必须先按下一节确认 target 是否已经 commit/publish。

### 8.5 Prepared receipt v3、evidence v4 与 commit 后恢复边界

正常 restore 在 pre-commit target readback clean 后、target commit/publish **之前**写出 `coding-agent-event-archive-restore-prepared-receipt/v3`，路径固定为 `<evidence>.prepared.json`。receipt 使用 restore-evidence key 认证 archive byte identity、target provider 的 HMAC identity/intent marker、三遍 archive read、pre-commit count/semantic HMAC、transactional/atomic-publish 属性、limitations、restore-time runtime-policy，以及 pinned signed runtime-observation identity。**prepared receipt 从来不是成功信号**：它只能证明准备阶段，不能证明后续 commit、committed-target readback 或 final evidence publication 成功。

commit/publish 后，direct restore 会重新打开 committed File directory 或 SQL target，执行独立严格 readback，并要求 count/semantic HMAC 与 archive 及 receipt exact match。只有这一步 clean、runtime-policy 第三次 byte-stability check 与 runtime-observation/trust-bundle 第三次完整 reparse/verification 都通过后，才发布 `coding-agent-event-archive-restore-evidence/v4`，`publication.mode=direct-post-commit-readback`，绑定 v3 receipt 原始文件 SHA-256，要求顶层 restore runtime bindings 与 `publication` runtime bindings exact match，并分别记录 policy/observation `ReadPasses=3`、`StableAcrossPasses=true`。

`verify-evidence` 输出 `coding-agent-event-archive-restore-evidence-check/v4`。兼容规则是：legacy evidence `/v1` 无 receipt/publication/runtime；post-commit evidence `/v2` 必须匹配 sibling receipt `/v1`，但没有 runtime binding；evidence `/v3` 必须匹配 sibling receipt `/v2`，只绑定 runtime-policy、不绑定 signed observation；current evidence `/v4` 必须匹配 sibling receipt `/v3`，并验证 restore/publication policy 与 observation binding。receipt `/v1`、`/v2` 和 evidence `/v1`、`/v2`、`/v3` 都仅保留只读历史验证，只有 observation-bound receipt `/v3` 可启动新的 evidence recovery；任何历史 artifact 都不会被原地升级或重签。

若 target 已 commit/publish、v3 receipt 存在，但 final evidence I/O 失败，命令返回 4。操作员不得向同一非空目标盲目重跑，也不得复用现有 receipt 发起新的 restore。`recover-evidence` 只允许 evidence 不存在时运行；它重新完整认证 archive 与 v3 receipt，核对 archive/target identity、原 restore policy/observation bindings，再只读扫描 committed target 并做 exact semantic compare。SQL recovery 必须使用独立 `coding_agent_event_archive_restore_recovery` SELECT-only login/user；`ApplicationIntent=ReadOnly` 只是路由意图，executable preflight 仍会拒绝 target mutation 或 privilege-management permission。

recovery 的当前 runtime-policy/observation 可以与原 restore bindings 不同。recovered v4 evidence 顶层 `runtimePolicy` / `runtimeObservation` 必须继续等于 v3 receipt 中的原 restore runtime；`publication.publicationRuntimePolicy` / `publication.publicationRuntimeObservation` 记录当前 recovery runner。policy 与 observation 都必须为 `ReadPasses=2`、`StableAcrossPasses=true`。这一区分防止恢复动作覆盖或冒充原始 restore runtime identity。

恢复 final evidence 的执行检查单：

1. 冻结并隔离 operations runner；确认 final evidence 路径不存在，禁止覆盖或手工创建占位文件；
2. 将 archive、target、`<evidence>.prepared.json`、recovery runtime-policy、DSSE envelope 和 trust bundle 作为独立受控对象保全，分别记录 hash/object version/数据库 snapshot identity；额外保存 pinned trust-bundle digest、observation ID/sequence、bundle sequence、signing key ID、validity/revocation state 与外部 sequence high-watermark；
3. 不复用 receipt 发起 `restore`，不手工删部分 rows，不 merge/repair target；需要重演时只可经审批销毁整个隔离目标并创建新目标、新 evidence 路径；
4. 对 SQL 设置新的 recovery connection，只属于 `coding_agent_event_archive_restore_recovery`；不得临时给写入恢复身份降权后复用；
5. 运行带 policy 与五个 observation 参数的 `recover-evidence`。任一 archive/receipt/target/policy/observation/trust-bundle drift、sequence rollback、身份、权限或 semantic mismatch 都必须失败且不发布 evidence；
6. recovery 前后再次核对 archive、target、receipt、policy、DSSE 与 trust-bundle raw bytes hash/row aggregate 不变，然后运行 `verify-evidence`，要求 receipt/evidence authentication、publication contract、`RuntimePolicyRequired=true`、`RuntimePolicyValid=true`、`RuntimeObservationRequired=true`、`RuntimeObservationValid=true`；
7. 受保护 CI 中 `EventArchiveRestoreSqlServerTests` 必须在 `CODING_AGENT_REQUIRE_SQL_TESTS=true` 下零 skip；本地无 SQL 配置的 skip 不能作为生产证据。

recovered evidence 的 `publication.mode=recovered-post-commit-readback`，只证明 **recovery readback 时**当前 authenticated archive、当前 authenticated v3 receipt、当前 target 与声明的 restore/publication policy/observation bindings exact match。它无法证明原始 commit 时间，无法证明 commit 到 recovery 之间没有发生再恢复的 mutation，无法把 receipt、commit、post-commit readback 与 evidence publication 变成单一原子事务，也不独立证明 observer 正确读取 Kubernetes、实际镜像、sandbox/read-only mount/secret stripping/deny-egress/workload identity、OIDC/Fulcio/Rekor/KMS/HSM、immutable WORM custody、生产 SQL permission topology、HA/failover/network partition、真实执行计划/日志预算、应用读兼容、RTO/RPO 或故障注入已验收。

## 9. 原子发布、ACL 与持久化边界

create 在目标父目录创建随机 `.coding-agent-event-archive-*` staging 目录，先写所有 segment，最后写 manifest，再执行同父目录 `Directory.Move` 到最终目标。失败清理由工具拥有的 staging 路径执行，并且不递归跟随 reparse point。

Unix 上 staging、segment 目录和文件会限制为 owner-only。Windows 上当前实现依赖部署环境对 archive 父目录的 ACL 继承，并没有在代码中建立和验证完整的专用 DACL。生产前必须：

- 预创建专用 archive 根目录；
- 只授予 archive service identity 写入，verifier/restore identity 只读；
- 禁止普通 runtime API/Worker、交互用户和备份外的服务访问；
- 验证继承、owner、审计 SACL 和备份 agent 行为；
- 将目标复制到 immutable/WORM storage 后再次 verify。

`Directory.Move` 缩小可见的半成品窗口，但当前没有父目录 fsync/flush-directory durability 证明；断电后 rename 的持久性依赖文件系统、OS 和存储栈。对象存储上传也不是本工具的原子发布语义。生产流程应在复制完成后校验 object count、etag/version、manifest HMAC 和完整 verify，再允许本地副本回收。

Detached evidence 使用目标父目录中的 `.coding-agent-event-archive-evidence-*.tmp`、`FileMode.CreateNew`、write-through/flush-to-disk 和无覆盖 `File.Move`；无论成功、失败或取消，只会清理由该 invocation 拥有且位于同父目录的临时文件。它同样没有父目录 fsync 的跨平台证明，因此生产流程仍应把 evidence 与 archive object version、retention lock 和外部审计日志一起持久化。

## 10. Metadata 泄漏

segment payload 是加密的，但 manifest 和目录结构会泄漏：

- archive 创建时间、provider、eligibility timestamp 来源；
- from/cutoff 窗口；
- segment/Job 数；
- Event 总量与每 Job Event count/last sequence；
- Succeeded/Failed/Cancelled 聚合；
- plaintext/compressed/ciphertext 大小与压缩率；
- plan artifact hash/时间；
- keyId 与 archive ID；
- 批次上限和 limitation 文本；
- detached evidence 还会泄漏 verifier assembly/version/artifact digest、manifest/content-tree digest、验证时间和 evidence keyId；外部 verifier policy 会额外泄漏批准的 artifact identity、有效期与 policy ID；
- custody receipt 还会泄漏 provider、object version kind/version、ETag、content length、object/provider metadata digest、retention mode/retain-until、observer tool/version 与 recorder digest；locator/account/observer identity 只允许 SHA-256，但小枚举空间仍可能被猜测。

因此 manifest 不是公开 artifact。它至少按内部运行元数据管理；在小租户、低流量或敏感时间窗口中，上述 aggregate 可能推断客户活动和任务结果。

## 11. 删除前的强制生产 Gate

archive v1 clean 后仍必须全部完成；v2 plan commitment 只关闭同 aggregate 成员替换这一项风险：

1. **真实 SQL 只读验收**：代表性数据量、索引/执行计划、logical reads、spill、锁等待、超时、日志和 readable replica 行为；
2. **权限审计**：证明 archive identity 除所需 `SELECT` 外不存在直接或间接 mutation/DDL/impersonation 权限；
3. **一致性策略**：quiescent source、filesystem/database snapshot 或明确的 snapshot transaction，并进行并发变化故障注入；
4. **独立复制与 custody**：将 archive 复制到不可变对象存储/WORM，在 copy 上用 archive key 重新 full verify 并生成 authenticated detached evidence；由独立控制面真实查询 provider object version/retention lock/ETag/checksum 后生成 digest-pinned storage observation，再用 `record-custody` 写 receipt、用 `verify-custody` 周期复验。built-in receipt 只绑定 caller-supplied observation，不替代真实 WORM/API 权限验收、公开签名或 transparency；
5. **隔离 restore 演练**：使用 production CI 发布且 digest 已审查的独立 `CodingAgent.EventArchiveRestore` artifact，只写新的 File 目录或 marker-bound 空 SQL 数据库，禁止连接生产 store；实际证明 archive identity 与 restore identity、evidence identity、runtime identity 分离；
6. **semantic compare、receipt、runtime policy/observation 与恢复证据**：commit 前写入绑定 restore-time expectation 与 pinned signed observation 的 authenticated `coding-agent-event-archive-restore-prepared-receipt/v3`；commit 后必须用 committed-target readback 生成 `coding-agent-event-archive-restore-evidence/v4` 并运行 `verify-evidence`。还必须演练 commit 成功但 final evidence publication 失败：使用独立 `coding_agent_event_archive_restore_recovery` SELECT-only identity、经审批的 recovery policy、DSSE/trust bundle pin 与外部 sequence floor 执行 `recover-evidence`，重新完整验证 archive、v3 receipt 和 committed target，发布 `recovered-post-commit-readback` v4 evidence，再次运行 `verify-evidence`；演练前后 archive、target、receipt、policy、DSSE 与 trust-bundle raw bytes hash 必须保持不变。policy 是 expectation，signed observation 是受信 key 对 statement 的签名，两者都不是 actual enforcement 的独立证明；prepared receipt 绝不是成功信号，禁止覆盖 evidence、复用 receipt 或对非空目标盲目重跑；
7. **抽样与全量策略**：定义每批全量密码学 verify、恢复抽样比例、随机选择方法和失败升级；
8. **审批与审计**：双人审批、plan/archive/restore evidence hash、change ticket、执行身份、时间窗口和不可篡改日志；
9. **离线 delete executor**：与 runtime、archive creator、verifier 分离；默认 dry-run；有 tenant/time/batch/lock/log budget；
10. **删除 precondition**：删除前重新发现并证明目标集合未变化，使用 fencing/乐观条件，禁止宽范围无条件删除；
11. **回滚方案**：删除后的恢复 RTO/RPO、key escrow、schema compatibility、应用降级和重新导入演练；
12. **故障注入**：进程终止、断网、SQL failover、`KILL SPID`、磁盘满、权限撤销、错 key、segment 丢失/篡改、对象存储部分复制；
13. **容量验收**：测量 creator/verifier working set、GC、I/O、归档窗口、对象存储成本和恢复时间；
14. **保留策略批准**：法律/合规/租户合同、legal hold、备份 retention 与 archive retention 一致。

archive manifest 中的 `sourceMutationEnabled=false` 和 `restoreMutationEnabled=false` 继续准确表示 `CodingAgent.EventArchive` 自身只读；独立 restore tool 不能改变或重签该历史事实。在上述 Gate 完成前，不得给 archive CLI 或 restore tool 增加 overwrite、merge、生产 store target、cross-schema migration 或 delete 选项，也不得仅凭 clean restore evidence 删除 source。

## 12. 当前测试证据与解释

仓库的 `EventArchiveCommandTests` 覆盖 create/verify 主路径、v1 兼容、v2 matching commitment、aggregate 相同但 Job 成员被替换、缺失/错误 binding key、ciphertext/manifest 篡改、unknown/duplicate JSON 属性、重签名后非法 segment index 和非法 AES-GCM nonce；也覆盖 detached evidence schema/HMAC、archive/content-tree/verifier digest、密钥用途隔离、不覆盖、archive-tree 路径隔离、dirty archive 不写 evidence、临时文件清理，以及 verify 对 create-only 参数 fail closed。`verify-evidence` 另覆盖原 archive/独立 copy clean、segment/manifest drift、缺失/错误 evidence key、未认证 evidence、subject/verifier/counter 篡改、严格 JSON、额外 entry/reparse、路径隔离、archive key/source 参数拒绝和 archive/evidence 只读不变。全量测试数字必须以当前 commit/工作区实际执行结果为准，不在本文硬编码历史通过数。

测试还覆盖 custody observation strict JSON/digest pin、provider/version kind、compliance/external-WORM retention floor、freshness/future skew、authenticated provider marker、evidence/custody 相同 key material、archive/source 参数隔离、receipt HMAC/漂移、receipt 双读稳定性、archive-tree 路径隔离、redacted locator/account identity、不覆盖与 temporary cleanup；receipt reader 还逐层验证 subject、evidence compatibility、storage/provider/version/retention、observer identity、issued/observed 时间和非空 limitations，malformed nested receipt 必须 fail closed，且 verify 不得重写 receipt。

`EventArchiveRestoreCommandTests` 覆盖 File archive 三遍完整读取、新目录 staging/readback/atomic publish、commit 前 authenticated v3 receipt、commit 后独立 readback、direct/recovered v4 evidence、schema-matched sibling receipt 认证、legacy receipt v1/v2 与 evidence v1/v2/v3 只读兼容、只有 v3 receipt 可 recovery、evidence-only recovery 不变性、Job/Event semantic equality、密钥用途隔离、archive/target/receipt/evidence/policy/observation/trust-bundle 路径隔离、不覆盖、篡改与 dirty archive fail-closed、strict runtime-policy JSON/uppercase digest/byte-stability，以及 signed DSSE/in-toto observation 的 trust digest pin、ECDSA P-256 signature、有效期、key/observation revoke、sequence anti-rollback、十项检查、policy mismatch、leaf/parent reparse 和 direct 三次/recovery 两次稳定读取。`EventArchiveRestoreSqlServerTests` 还包含 provisioning script 静态合同，以及写入 restore/recovery 独立身份、SELECT-only recovery、write-capable recovery identity 拒绝、recovery login 直接执行 marker/Jobs/Events `INSERT`/`UPDATE`/`DELETE`/`ALTER` 与 database `CREATE TABLE` 时必须由 SQL Server 原生拒绝且输入 hash 不变、authoritative rows/evidence/runtime fields、wrong marker、非空目标、trigger 写失败整批 rollback、privileged identity 写前拒绝等 SQL 场景。

artifact validator 的 Python 专项覆盖 clean artifact、API/runtime 内容注入、deps-only forbidden dependency、first-party closure 漂移、SQL checksum 漂移、SELECT-only recovery role/help mutation、stale report 与 symlink payload。发布复现仍必须以当前工作区重新生成的 file count、byte count、dependency count 与 SHA-256 为准；不得沿用本文历史数字。first-party library closure 必须严格只有 `CodingAgent.Domain`、`CodingAgent.EventRetention.Core`、`CodingAgent.EventArchive.Core` 和 `CodingAgent.EventArchiveRestore`。这是本地发布结构与依赖证据，不是 GitHub Actions provenance、签名或生产恢复证据。

本地主机未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 时，真实 SQL restore/recovery 场景会明确 skip，不能描述为 SQL 已本地验收。`production-ci.yml` 在 SQL Server 2022 service 下设置 `CODING_AGENT_REQUIRE_SQL_TESTS=true` 与 master connection，因此这些测试在受保护 CI 必须实际执行且零 skip；CI green 仍不能替代生产账号继承权限、ownership chaining、代表性数据量、failover/network partition、`KILL SPID`、log/lock budget 与恢复应用兼容性演练。

现有测试证明 File restore 与严格合同的代码级 fail-closed 行为，并为真实 SQL 路径提供 mandatory CI 场景；它们不证明 KMS、云 provider API、object version、retention lock/WORM、生产 SQL 权限拓扑、HA、真实 RTO/RPO、恢复后应用行为或删除流程已经通过生产验收。

## 13. Durable LLM token ledger 不在 Event Archive v1 范围内（2026-08-27）

Event Archive v1 的 record envelope、manifest、semantic HMAC、verify 与 restore 合同只覆盖 `AgentJobs` 和 `AgentJobEvents`。它不包含 RunAttempt、LLM operation、provider dispatch、frozen run maxima、reservation、consumed totals、provider usage 或 settlement state。Job/Event 中即使出现 token 相关进度消息，也只是投影/观察，不是可重建 ledger；不得从 Event 文本、telemetry 或 provider dashboard 推导 authoritative counters，更不得把 missing/unknown usage 回填为 `0`。

因此 token-accounted 生产灾备必须依赖包含完整 durable SQL 表和约束的 SQL Server backup/restore。恢复后、解除 submission freeze 或允许 Worker claim 前，必须验证：accounting version；正数且 checked 的 run maxima；reserved/consumed input-output-total 加法；每个 dispatch reservation 与 settlement state；未决 authorized/indeterminate outcome；以及与 provider 可认证账单/receipt 的对账结果。只恢复 Event Archive 的隔离库不得启动 Worker，也不能继续或 finalization 原有 RunAttempt。

migration/restore 时必须先冻结提交并 drain/fence 旧 Worker，避免旧 writer 在 backup、schema migration 或对账期间继续改变 token ledger。Event Archive 删除 Gate 也不能授权删除仍为 token accounting、人工恢复、财务审计或 SQL DR 所需的 RunAttempt/LLM ledger 数据；其保留与删除需独立策略和现场演练。

本节不改变 Event Archive v1 schema。它明确该 archive 的非目标和 DR 依赖；现场完整 SQL backup/restore、provider 对账与多副本恢复未验收前，结论只能是 `repository/local contract passed; live production acceptance pending`。

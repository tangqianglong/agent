# Event Retention 只读候选计划

- 文档审查日期：2026-08-17
- 当前工作区复验日期：2026-08-18
- Artifact 合同：`coding-agent-event-retention-plan/v1`、`coding-agent-event-retention-plan/v2`
- 工具：`tools/CodingAgent.EventRetention`

`CodingAgent.EventRetention` 为长期 append-only Job/Event 数据生成**只读、隐私保护、可审计、fail-closed** 的 retention candidate plan。v1 保持 aggregate-only；v2 在不公开 Job ID 的前提下增加 keyed candidate-set commitment，用于把 plan-time 候选成员集合绑定到后续 archive create。两种版本都不提供 archive、delete、truncate、update、restore 或后台 TTL 执行能力。

这一步把“缓存裁剪”和“持久层 retention”明确分开：`MaxEventsPerJob` 只限制启动投影和进程内 snapshot，不能减少 `agent.AgentJobEvents` 的持久数据量。任何物理归档或删除都必须在独立审批、备份、恢复抽样和审计链完成后，由另一套受控执行流程实施。

## 1. GitHub 同类设计参考

- [OpenHands software-agent-sdk](https://github.com/OpenHands/software-agent-sdk) 把 event persistence、replay 与 storage benchmark 分开验证；本项目同样不把“能读取历史”当成“历史可长期运营”，并使用正式分页路径做有限样本重放。
- [LangGraph TTL/cleanup](https://github.com/langchain-ai/langgraph) 将 TTL、read-refresh、sweep interval/limit 和保留最新版本等策略显式化；本项目先只生成 cutoff plan，并把候选集合绑定与破坏性执行分离，避免把隐式 TTL 或运行时自动删除直接接入生产数据面。
- [SWE-agent trajectories](https://github.com/SWE-agent/SWE-agent) 强调 trajectory/replay 对回归的重要性；本项目只在 retention plan 中记录聚合完整性结果，不复制 Prompt、源码、命令输出或原始 trajectory。

可借鉴的核心原则是：**策略显式、存储与重放分别测量、清理有界、删除与运行时权限隔离、恢复先于销毁**。当前实现仍不是 OpenHands/LangGraph 的兼容层，也不会照搬其存储格式。

## 2. 安全与权限边界

- v1/v2 报告都不包含 JobId、RunId、ConversationId、Task/Prompt/Message、路径、`sourceIdentity`、Event payload、源码/Patch、命令/stdout/stderr、失败文本、Commit SHA、SQL 连接串或 binding key。
- v1 只包含策略、数据集聚合、候选聚合、有限样本重放计数、完整性指标和已知限制；v2 额外包含非秘密 `membershipBinding`。
- `readOnly=true` 且 `destructiveActionsEnabled=false` 是两个版本的固定合同；工具中不存在 archive/delete/update/restore 命令。
- SQL 连接串只能从环境变量读取。命令行 `--connection-string` 会被拒绝，错误信息不回显 Secret。
- v2 binding key 只能通过 `--binding-key-env <name>` 指向环境变量；`--binding-key`、`--binding-key=<secret>` 和错误信息都不会接受或回显 key。
- SQL 连接设置 `ApplicationIntent=ReadOnly`，但它只是路由提示。临时数据库身份仍必须由 DBA 限定为所需对象的 `SELECT` 和 schema 可见性，不授予表级 `INSERT/UPDATE/DELETE`、DDL 或 `db_owner`。
- File provider 禁止把输出写入 Job Store 或其子目录，避免 plan JSON 被误识别为 Job snapshot。
- 默认拒绝覆盖已有计划；只有显式 `--overwrite` 才能替换。
- 输出使用同目录临时文件、write-through、flush-to-disk 和 rename；Unix 临时文件仅允许 owner read/write。目标目录 ACL、加密、备份和 artifact retention 仍由部署平台负责。
- `--json` 会把完整的聚合报告写入 stdout。报告本身不含上述敏感字段，但生产流水线仍应优先使用默认摘要，避免扩大日志数据面。

## 3. Eligibility 语义

只有以下状态可以成为候选：

```text
Succeeded
Failed
Cancelled
```

候选必须满足：

```text
eligibility timestamp < cutoffUtc
```

等于 cutoff 的记录不会入选。CLI 还要求 cutoff 至少早于当前时间 `minimumTerminalAgeHours`，默认 168 小时，避免刚完成或仍可能被运维修正的数据进入候选集合。

### File provider

- eligibility timestamp：`Job.CompletedAt`；
- 终态 Job 缺少 `CompletedAt` 时计入 `missingTimestampTerminalJobs`，不会成为候选；
- 全目录 fingerprint 包含规范文件名和原始 snapshot bytes；
- 要求文件名为 `{jobId:N}.json`，并检查重复/畸形 Job、Event Sequence、`LastEventSequence` 和 Event Job 归属。

### SQL Server provider

- eligibility timestamp：`agent.AgentJobs.UpdatedAt`；
- `UpdatedAt` 可能晚于业务 `CompletedAt`，因此 SQL 策略比 File 策略更保守，二者结果不能直接当作同一 retention 集合；
- 发现查询先按 `AgentJobEvents.JobId` 聚合，再连接 `AgentJobs`，不按大 `Payload` 分组；它仍会扫描代表性数据并读取终态 Job payload，必须在真实 SQL 上检查实际执行计划、logical reads、spill、锁等待和 timeout；
- 正式 `SqlServerAgentJobStore.LoadEventPageAsync` 用于样本分页验证；
- 两次 discovery 只能检测计划窗口内的可见变化。只有数据库 snapshot、只读副本或静止数据源才能提供事务级一致视图。

## 4. Artifact 版本与候选集合绑定

### 4.1 v1：aggregate-only

未设置 `--binding-key-env` 时生成 `coding-agent-event-retention-plan/v1`。该版本不含 `membershipBinding`，继续兼容已经审查和留存的旧 artifact。它可以证明 cutoff、策略、aggregate、有限样本 replay 和计划期间两次 discovery 一致，但**不能检测 aggregate 相同的 Job 成员替换**。

### 4.2 v2：keyed candidate-set commitment

设置 `--binding-key-env <name>` 时生成 `coding-agent-event-retention-plan/v2`，并增加：

```json
{
  "membershipBinding": {
    "scheme": "hmac-sha256/candidate-set-v1",
    "keyId": "<32 个大写十六进制字符>",
    "candidateSetHmacSha256": "<64 个大写十六进制字符>",
    "candidateCount": 123
  }
}
```

binding key 必须是独立于 archive master key 的随机 32-byte key，以 base64 形式由环境变量注入。artifact 只保存非秘密 keyId、HMAC 和候选数量；不保存 key 或 Job ID。keyId 用带版本 label 的 HMAC 派生，只用于识别 key/version，不是认证替代品。

candidate-set HMAC 的 canonical 输入固定包括：

1. 带版本的 domain-separation label；
2. provider；
3. cutoff UTC ticks；
4. 候选数量；
5. 按 JobId 稳定排序的每个候选：JobId、terminal status、eligibility timestamp UTC ticks、Event count、minimum/maximum sequence、`LastEventSequence`。

v2 能检测“eligible aggregate 相同但 Job 成员被替换”的具体风险。它**不绑定 Job/Event payload bytes**，也不是 source transaction snapshot：payload 的完整内容一致性仍由 archive create 双遍读取、plaintext digest 和 source snapshot HMAC 负责；plan 到 archive 之间的 ABA、数据库非快照读取、KMS custody 和 artifact/key 同时被替换等风险仍需外部控制。

当前 v2 只有完整候选集合的 root commitment，没有 subset/Merkle proof。因此 archive create 使用 v2 plan 时不得设置 `--from-utc`；需要 lower-bound 子批次的流程只能继续使用 v1 aggregate-only 计划并由外部审批系统维护覆盖、无重叠和总量对账，或等待后续版本化 subset-proof 设计。

## 5. 运行

先构建与目标部署相同 digest 的 Release 工具：

```powershell
dotnet build .\tools\CodingAgent.EventRetention\CodingAgent.EventRetention.csproj `
  -c Release `
  -warnaserror
```

### 5.1 File provider

```powershell
dotnet run --project .\tools\CodingAgent.EventRetention -c Release --no-build -- `
  --provider file `
  --path .\src\CodingAgent.Api\App_Data\jobs `
  --cutoff-utc 2026-08-01T00:00:00Z `
  --output .\artifacts\event-retention\file-plan-2026-08-17.json `
  --minimum-terminal-age-hours 168 `
  --sample-jobs 25 `
  --page-size 250 `
  --max-events-per-sample 100000
```

### 5.2 SQL Server provider

```powershell
$env:ConnectionStrings__CodingAgent = '<select-only-sql-connection-string>'

dotnet run --project .\tools\CodingAgent.EventRetention -c Release --no-build -- `
  --provider sqlserver `
  --connection-string-env ConnectionStrings__CodingAgent `
  --cutoff-utc 2026-08-01T00:00:00Z `
  --output .\artifacts\event-retention\sql-plan.json `
  --minimum-terminal-age-hours 168 `
  --sample-jobs 100 `
  --page-size 250 `
  --max-events-per-sample 100000 `
  --timeout-seconds 60
```

首次 SQL 计划应在批准的恢复库、只读副本或专用容量环境运行，不要在未知规模的生产主库上直接试跑。应先确认查询 timeout、资源组、最大运行窗口和终止责任人。

### 5.3 生成 v2 plan

```powershell
$bindingKey = [byte[]]::new(32)
[Security.Cryptography.RandomNumberGenerator]::Fill($bindingKey)
$env:CODING_AGENT_RETENTION_BINDING_KEY = [Convert]::ToBase64String($bindingKey)
[Security.Cryptography.CryptographicOperations]::ZeroMemory($bindingKey)

dotnet run --project .\tools\CodingAgent.EventRetention -c Release --no-build -- `
  --provider file `
  --path .\src\CodingAgent.Api\App_Data\jobs `
  --cutoff-utc 2026-08-01T00:00:00Z `
  --output .\artifacts\event-retention\file-plan-v2.json `
  --binding-key-env CODING_AGENT_RETENTION_BINDING_KEY
```

以上只演示本地生成随机 key。生产 key 必须由 KMS/HSM/secret provider 生成、注入、轮换和托管；不能把示例环境变量长期写入脚本、镜像或共享 runner。

### 5.4 参数

| 参数 | 默认 | 范围/含义 |
|---|---:|---|
| `--provider` | 无 | `file` 或 `sqlserver` |
| `--cutoff-utc` | 无 | ISO-8601 UTC cutoff |
| `--output` | 无 | Job Store 之外的 `.json` 计划路径 |
| `--path` | 无 | File provider Job Store |
| `--connection-string-env` | `ConnectionStrings__CodingAgent` | SQL 连接串环境变量名 |
| `--binding-key-env` | 无 | 设置后生成 v2；变量值必须是 base64 编码、解码后恰好 32 bytes 的独立 binding key |
| `--minimum-terminal-age-hours` | 168 | 24–87600，cutoff 必须至少早于当前时间该小时数 |
| `--sample-jobs` | 25 | 1–1000，按 Event 数倒序抽样 |
| `--page-size` | 250 | 1–1000，正式 store 分页大小 |
| `--max-events-per-sample` | 100000 | 1–1000000，达到上限后探测到更多 Event 即视为截断 |
| `--timeout-seconds` | 30 | 1–600，SQL discovery command timeout |
| `--overwrite` | false | 显式替换已有计划 |
| `--json` | false | 同时把聚合 JSON 写入 stdout |

### 5.5 退出码

- `0`：存在非空候选和非空样本，两个 discovery 稳定，分页重放未截断且全部完整性检查通过；
- `2`：参数、安全边界、输出位置、扩展名、cutoff/minimum age 或覆盖策略错误；
- `3`：空候选/空样本、源变化、截断、Sequence/cursor/count/Job 归属/时间顺序/metadata 完整性异常；
- `4`：文件、JSON、SQL、权限、schema、取消或原子写入失败。

退出码 3/4 都必须阻断后续归档审批；不能因为已有 JSON artifact 就继续执行删除。

## 6. 报告与完整性合同

### `dataset`

- Job 总数、活动/终态数；
- Event 总数和 payload bytes；
- `physicalSnapshotBytes` 仅 File provider 提供，包含完整 snapshot 文件大小，不能与 SQL table/index/log/backup 占用直接比较。

### `candidates`

- eligible Job/Event/bytes；
- Succeeded/Failed/Cancelled 分布；
- 太新和缺少 eligibility timestamp 的终态 Job 数量。

### `validation`

按 Event 数倒序、eligibility timestamp 和 JobId 稳定排序，最多选择 `sampleJobs` 个候选。每个样本先重读 Job metadata，再从 cursor 0 使用正式分页接口读取到空页，记录：

- sampled Jobs；
- expected/read Events；
- page reads。

### `integrity`

以下任一条件都会使 `isClean=false`：

- 重复、畸形或缺失样本 Job；
- discovery Sequence 汇总或 `LastEventSequence` 不一致；
- 样本变回非终态、变得不再 eligible 或 metadata digest 变化；
- Sequence 缺口、重复/逆序、Event Job 归属错误；
- Event 时间戳回退；
- Event count/最后 Sequence 不一致；
- 页面超过请求上限或 cursor 不前进；
- 样本达到上限后仍有更多 Event；
- 两次 discovery fingerprint/聚合变化；
- 无 eligible Job、无样本或没有读取到 Event。

## 7. 仓库 File 基线

固定样例：

```text
artifacts/event-retention/file-plan-2026-08-17.json
```

SHA-256：

```text
44514C093C5F6561348C83A86CF38211F05E88D082B94D0295E25E072BC9C5FB
```

结果：

```text
schema                  coding-agent-event-retention-plan/v1
readOnly                true
destructiveActions      false
dataset jobs/events     5 / 8
eligible jobs/events    3 / 6
sampled jobs/events     3 / 6
integrity.isClean       true
```

样例由合成 File Job Store 生成；原始 fixture 和一次性生成器已删除。独立扫描未发现源 Job 标识、敏感值或禁止的原始字段名。该样例只验证 File provider、CLI、原子报告、隐私与完整性合同，**不等于 SQL 查询计划、SQL 权限、锁/并发、归档、删除或恢复验收**。

该 2026-08-17 基线必须保持 v1 和原始字节不变。2026-08-18 复核其 SHA-256 仍为上述值；v2 是 opt-in，不会静默改写旧 artifact。

## 8. 生产证据包

每次批准的 SQL plan 至少关联：

1. 变更/工单编号与审批人；
2. 应用 image digest、工具 assembly digest 和实际使用的 retention plan schema（v1 或 v2）；
3. 数据快照/只读副本时间和 retention cutoff；
4. SQL Server 版本、规格、数据库兼容级别、schema migration 版本；
5. SELECT-only 临时身份、授权范围和撤销记录；
6. JSON artifact、SHA-256、退出码和敏感字段扫描结果；v2 还要记录外部 key/version inventory 和 custody evidence，不记录 key 本身；
7. 实际执行计划、logical reads、duration、spill、锁等待和 timeout 证据；
8. Event benchmark、trajectory export 与容量 SLO 的关联结果。

Artifact 本身不写入这些可能泄漏环境或数据身份的信息；由受控工单建立关联。

## 9. 开放归档/删除前仍需完成

v2 candidate-set commitment 落地后仍不得直接给 runtime 增加 DELETE 权限。下一阶段至少需要：

1. 版本化归档格式、schema evolution 和向后兼容读取器；
2. envelope encryption、Key rotation、最小权限对象存储和独立 checksum/manifest；
3. archive write 后逐对象校验，并按固定比例执行 restore sampling；
4. 有界 batch size、锁/日志/IO 预算、并发上限、pause/resume 和 kill switch；
5. v2 key 的 KMS/HSM custody、rotation、撤销和审批绑定；若需要子批次，设计版本化 subset/Merkle proof；
6. 二人审批、删除前 grace period、legal hold/tenant policy 和删除审计 Event；
7. 删除后的引用完整性、SSE/查询语义、指标与告警验证；
8. 失败批次重试、幂等、部分完成接管和回滚/重建方案；
9. 真实 SQL、多节点、备份恢复和故障注入演练。

在这些 Gate 完成前，本工具只是一份安全的 retention evidence generator。v2 关闭了 v1 的“相同 aggregate 成员替换”风险，但没有关闭 payload、snapshot/ABA、immutable copy、restore、semantic compare、delete executor 或真实 SQL Gate，也不能作为“完全生产就绪”的证明。
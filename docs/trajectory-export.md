# 脱敏 Trajectory 导出

- 文档审查日期：2026-08-17
- Artifact 合同：`coding-agent-trajectory/v1`
- 脱敏策略：`coding-agent-trajectory-redaction/v1`

`CodingAgent.TrajectoryExport` 把一个已终态 Job 的状态、聚合结果、验证摘要、相对时间线和完整性证据导出为可归档 JSON。它用于回归证据、变更审计和故障对比，不导出可恢复 Prompt、源码或命令输出的原始 replay。设计参考 SWE-agent 将 trajectory 作为正式执行产物的做法，但本项目默认选择 metadata-only、fail-closed 的安全合同，避免把模型输入、仓库内容和运行凭据复制到第二套高风险数据面。

## 1. 安全边界

- Artifact 不包含 JobId、RunId、ConversationId 或任何源数据标识；`exportId` 只是本次导出的随机标识，不能关联回源 Job。
- 不包含 Task、Prompt、模型回复、Conversation 文本、Event Message、WorkItemId、Role 或原始 EventType。
- 不包含项目、workspace、repository 路径、`sourceIdentity`、计划、Patch、Review、源码、命令文件名/参数/stdout/stderr、失败文本、Commit SHA、审批 branch/worktree 元数据。
- 只保留 Job/Run 状态、attempt、duration、审批/提交布尔配置、结果聚合计数、验证状态/退出码/时长/测试计数、Event Sequence/相对时间/状态和受控 category。
- 受控 Event category 只有 `Job`、`Approval`、`Planning`、`Development`、`Review`、`Validation`、`Integration`、`Selection`、`Other`；未知或敏感原始类型归入 `Other`，不会原样输出。
- SQL 模式拒绝命令行连接字符串，只从指定环境变量读取；连接使用 `ApplicationIntent=ReadOnly`，但这只是路由提示，不是权限边界。DBA 仍必须为临时身份只授予所需对象的 `SELECT`。
- File provider 禁止把 artifact 写入 Job Store 目录或其子目录，避免输出 JSON 被误识别为 Job snapshot。
- 默认不覆盖已有 artifact；经过审批确需替换时必须显式传入 `--overwrite`。
- 输出在目标目录创建临时文件，写穿并 flush 到磁盘后原子 rename；Unix 上临时文件限制为 owner read/write。目标目录的 ACL、加密、备份和保留期仍由部署平台负责。
- stdout 默认只输出聚合摘要。`--json` 会把完整但已脱敏的 artifact 输出到 stdout；生产流水线若日志保留边界更宽，应避免使用该选项。

## 2. 运行

先使用与目标部署相同 digest 的 Release 工具，并把输出写入 Job Store 之外的受控 artifact 目录。

### 2.1 File provider

```powershell
dotnet run --project .\tools\CodingAgent.TrajectoryExport -c Release --no-build -- `
  --provider file `
  --path .\src\CodingAgent.Api\App_Data\jobs `
  --job-id <terminal-job-guid> `
  --output .\artifacts\trajectories\file-sample-2026-08-17.json `
  --page-size 250 `
  --max-events 100000
```

本仓库样例位于 `artifacts/trajectories/file-sample-2026-08-17.json`，SHA-256 为：

```text
A49D01BFA7A622791EB59CFC5BE992555912B75AE7841F366F8009BAA232C031
```

该样例包含 6 个已终态 Event，`integrity.isClean=true`。它只验证 File provider、v1 JSON、脱敏与完整性合同，**不是 SQL Server、生产数据或多节点恢复验收**。

### 2.2 SQL Server provider

```powershell
$env:ConnectionStrings__CodingAgent = '<select-only-sql-connection-string>'

dotnet run --project .\tools\CodingAgent.TrajectoryExport -c Release --no-build -- `
  --provider sqlserver `
  --connection-string-env ConnectionStrings__CodingAgent `
  --job-id <terminal-job-guid> `
  --output .\artifacts\trajectories\sql-trajectory.json `
  --page-size 250 `
  --max-events 100000
```

应在批准的隔离恢复库、只读副本或受控生产读取窗口运行。临时 SQL 身份执行后立即撤销或轮换；连接串、JobId 和源数据关联只存在于 Secret/变更单，不写入 artifact 或普通流水线日志。

### 2.3 参数与退出码

| 参数 | 默认 | 范围/含义 |
|---|---:|---|
| `--provider` | 无 | `file` 或 `sqlserver` |
| `--job-id` | 无 | 要导出的源 Job；不会写入 artifact |
| `--output` | 无 | Job Store 之外的 JSON 路径 |
| `--path` | 无 | File provider 的 Job Store 目录 |
| `--connection-string-env` | `ConnectionStrings__CodingAgent` | SQL 连接串环境变量名 |
| `--page-size` | 250 | 1–1000，正式 store 分页大小 |
| `--max-events` | 100000 | 1–1000000；达到上限视为截断并失败 |
| `--overwrite` | false | 显式替换已有 artifact |
| `--json` | false | 同时把脱敏 JSON 写到 stdout |

退出码：

- `0`：terminal、stable、non-empty、未截断且完整性干净；
- `2`：参数或安全边界错误；
- `3`：非终态、空样本、截断、源格式异常、Sequence/cursor/count/Job 归属/时间线完整性异常；
- `4`：文件、JSON、SQL、权限、schema、取消、读取或写入失败。

退出码 3/4 都必须阻断上线和基线批准。失败时可能已经生成带完整性诊断的脱敏 JSON；它只能作为失败证据，不得标记为已批准 baseline。

## 3. 完整性合同

只有以下条件全部满足时 `integrity.isClean=true`：

- 源 Job 和 Run 都已终态，且 Event 非空；
- 导出前后 Job 的终态、`LastEventSequence` 和 Event count 未发生变化；
- Sequence 从 1 开始严格递增，没有缺口、重复或逆序；
- 每个 Event 属于目标 Job，时间戳不回退；
- 每页不超过 `page-size`，非空页必须推进 cursor；
- 最后观察到的 Sequence 与源 `LastEventSequence` 相同；
- 没有超过 `max-events`，没有 malformed result/validation；
- `nonTerminalSource=false`、`insufficientSample=false`、`truncated=false`。

Artifact 只保存相对时间，避免泄漏原始执行窗口；`generatedAtUtc` 是 artifact 生成时间，不是 Job 创建时间。

## 4. 生产基线与变更 Gate

1. 固定应用/工具镜像 digest、artifact schema 和 redaction policy；升级任一版本都重新做兼容与隐私审查。
2. 从批准的数据快照选择 terminal、成功/失败、审批/非审批、短/长 trajectory 样本；空样本或活动 Job 不能作为成功证据。
3. 保存 JSON、SHA-256、工具/应用 digest、schema 版本、数据快照时间和工单关联。敏感的 JobId、环境名和数据源映射只保存在权限更严格的变更系统中。
4. 要求 `schemaVersion=coding-agent-trajectory/v1`、`redactionPolicyVersion=coding-agent-trajectory-redaction/v1`、`integrity.isClean=true`、`insufficientSample=false`、`nonTerminalSource=false`、`truncated=false`。
5. 使用独立规则扫描 JSON，拒绝 identifier、Prompt/Task/Message、路径、源码/Patch、命令、输出、failure text、Commit SHA、连接串或 Secret。不要只依赖导出器自身声明。
6. 校验保存后的 SHA-256；缺失、哈希不符、退出码 3/4、完整性异常、未知 schema/redaction policy 或敏感扫描命中都阻断上线。
7. File provider 样例不能替代真实 SQL、索引/分页、权限、快照稳定性、多节点 lease/fencing 和故障注入验收。

建议在 CI/变更流水线执行独立扫描，例如：

```powershell
$artifact = '.\artifacts\trajectories\sql-trajectory.json'
Get-FileHash -Algorithm SHA256 $artifact

rg -n -i '"(jobId|runId|conversationId|sourceIdentity|projectPath|task|prompt|message|workItem|role|patch|sourceCode|fileName|arguments|standardOutput|standardError|failureReason|commitSha)"|[A-Z]:\\|/home/|/workspace/' $artifact
```

规则应由组织的数据分类策略补充 Secret/PII 模式；扫描工具本身不能把匹配内容复制到低权限日志。

## 5. 限制与后续工作

- v1 是 metadata-only 证据，不是可执行 replay，也不是 Job/Event 备份；它不能恢复 Prompt、源码、Patch、命令或模型响应。
- v1 不证明模型质量、任务正确性或可复现性；固定任务集、版本化评分 baseline 和安全 replay harness 仍需独立建设。
- 工具不会做 retention、archival、删除或恢复。Event 生命周期必须使用另一个有审批、dry-run、校验和、恢复抽样和删除审计的受控流程。
- 当前环境尚未完成真实 SQL trajectory 基线、SQL persist latency/写入竞争、reserved pages/index/log 增长、多节点 fencing、Docker/Kubernetes 和故障注入验收，因此不得据此宣称系统完全生产就绪。

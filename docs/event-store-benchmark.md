# Event Store 容量与恢复基准

- 文档审查日期：2026-08-26
- 报告合同：`coding-agent-event-benchmark/v2`
- Acceptance policy 合同：`coding-agent-event-benchmark-policy/v1`

`CodingAgent.EventBenchmarks` 是只读容量、稳定性与恢复完整性工具。它把 SQL Job Event 的启动投影、存储层分页重放、数据规模、序列一致性和经审批的 SLO 阈值变成可归档 JSON 证据。没有 acceptance policy 的运行始终是 advisory；只有 SQL Server provider、exact policy bytes 的 reviewed SHA-256、不可覆盖的输出文件和全部通过的固定检查，才能返回 production acceptance pass。

本设计借鉴 [Grafana k6 thresholds](https://github.com/grafana/k6/blob/master/docs/design/020-thresholds.md)“阈值失败必须产生非零退出状态”的原则，以及 [Temporal benchmark workers](https://github.com/temporalio/benchmark-workers) 显式固定 workload 参数、任务队列、速率和并发的做法；不声称兼容 k6/Temporal，也不把第三方 benchmark 结果当成本项目证据。

## 1. 安全与证据边界

- SQL 模式只执行 schema/permission 校验和 `SELECT`；`AgentJobs:ImportLegacyJsonOnEmpty=false`，不会导入文件状态，也不会创建、更新或删除 Job/Event。
- 不接受命令行明文连接字符串。默认从 `ConnectionStrings__CodingAgent` 读取，也可通过 `--connection-string-env` 指定合法环境变量名。
- JSON 报告只包含聚合数量、字节数、延迟分布、运行时环境、稳定性、acceptance 与完整性计数；不包含 JobId、cursor、Prompt、Task、路径、`sourceIdentity`、事件 Message、源码或 SQL 连接串。
- File provider 只能生成 advisory report，不能加载或评估 production acceptance policy。
- Production acceptance 必须同时提供 `--provider sqlserver`、`--acceptance-policy`、`--acceptance-policy-sha256` 和 `--output`；policy 模式禁止 `--replace-output`。
- 报告默认 no-replace。只有明确的 advisory 运行可使用 `--replace-output`；已存在的 production evidence 不能被静默覆盖。
- Policy 在 JSON 解析前绑定 exact raw bytes SHA-256；上限 16 KiB，拒绝 UTF-8 BOM、NUL、未知/缺失/重复属性、错误 schema、非法范围和非有限阈值。
- 空数据集或没有可重放事件时设置 `integrity.insufficientSample=true` 并返回退出码 3，不能以“无数据”获得假绿。
- 预估 workload 在任何 measured read 前检查总 Event/page-read 预算；运行过程中再次执行硬限制，防止异常短页、超页或数据漂移把进程拖入无界读取。

## 2. 运行

### 2.1 File provider：仅 advisory

```powershell
dotnet run --project .\tools\CodingAgent.EventBenchmarks -c Release --no-build -- `
  --provider file `
  --path .\src\CodingAgent.Api\App_Data\jobs `
  --trials 5 `
  --warmup-trials 1 `
  --page-size 250 `
  --job-limit 25 `
  --max-total-replay-events 10000000 `
  --max-total-page-reads 1000000 `
  --output .\artifacts\event-benchmarks\file-advisory-2026-08-26.json
```

File provider 结果只证明 CLI、聚合报告、分页和隐私合同可运行，不是 SQL、索引、网络、多副本、锁竞争或生产容量验收。

### 2.2 SQL Server：advisory 基线

```powershell
$env:ConnectionStrings__CodingAgent = '<runtime-sql-connection-string>'

dotnet run --project .\tools\CodingAgent.EventBenchmarks -c Release --no-build -- `
  --provider sqlserver `
  --trials 10 `
  --warmup-trials 3 `
  --page-size 250 `
  --job-limit 100 `
  --max-events-per-job 5000 `
  --max-total-replay-events 10000000 `
  --max-total-page-reads 1000000 `
  --timeout-seconds 60 `
  --output .\artifacts\event-benchmarks\sql-advisory.json
```

`--timeout-seconds` 约束 SQL 数据集聚合查询；startup projection 和 page read 使用正式 `SqlServerAgentJobStore` 路径。应在经批准的隔离恢复库、只读副本或专用 benchmark 数据库运行，并分别保存空载和受控并发负载结果。不要直接在未知容量的生产主库上进行首次基线采集。

### 2.3 SQL Server：digest-pinned production acceptance

先由容量/运维/变更审批方审查 exact policy bytes，把 lowercase SHA-256 固定到受保护的流水线变量或变更单；执行阶段不得从同一个可变 candidate policy 临时计算摘要后自我批准。

Policy 示例仅展示 schema，数值不是本项目预批准 SLO：

```json
{
  "schemaVersion": "coding-agent-event-benchmark-policy/v1",
  "minimumMeasuredTrials": 10,
  "minimumWarmupTrials": 3,
  "requiredPageSize": 250,
  "requiredMaxEventsPerJob": 5000,
  "minimumDatasetJobs": 10000,
  "minimumDatasetEvents": 1000000,
  "minimumSampledJobs": 100,
  "minimumPageReadSamples": 1000,
  "maximumStartupProjectionP95Milliseconds": 2000,
  "maximumPageReadP95Milliseconds": 100,
  "maximumPageReadP99Milliseconds": 250,
  "maximumFullReplayP95Milliseconds": 5000,
  "minimumEventsPerSecond": 1000
}
```

```powershell
$policy = '.\deploy\event-benchmark-policy.production.json'
$reviewedPolicySha256 = '<reviewed-64-lowercase-sha256>'

# 可在审批阶段核对；生产执行不得用该计算结果替代独立批准值。
(Get-FileHash -LiteralPath $policy -Algorithm SHA256).Hash.ToLowerInvariant()

dotnet run --project .\tools\CodingAgent.EventBenchmarks -c Release --no-build -- `
  --provider sqlserver `
  --trials 10 `
  --warmup-trials 3 `
  --page-size 250 `
  --job-limit 100 `
  --max-events-per-job 5000 `
  --max-total-replay-events 10000000 `
  --max-total-page-reads 1000000 `
  --timeout-seconds 60 `
  --acceptance-policy $policy `
  --acceptance-policy-sha256 $reviewedPolicySha256 `
  --output .\artifacts\event-benchmarks\sql-production-candidate.json
```

Production pass 要求进程返回 0，且报告同时满足：

```text
schemaVersion = coding-agent-event-benchmark/v2
provider = SqlServer
readOnly = true
integrity.isClean = true
stability.isStable = true
acceptance.evaluated = true
acceptance.passed = true
acceptance.policySha256 = reviewed digest
acceptance.failedChecks = []
```

只检查退出码或只检查 JSON 都不够；流水线还必须验证 evidence 文件存在、SHA-256 与 immutable artifact custody。

### 2.4 参数

| 参数 | 默认 | 范围/含义 |
|---|---:|---|
| `--trials` | 5 | 1–50，正式计时次数 |
| `--warmup-trials` | 1 | 0–10，启动投影预热次数 |
| `--page-size` | 250 | 1–5000，Event page size；production policy 可要求 exact value |
| `--job-limit` | 25 | 1–1000，按事件数从大到小抽样的 trajectory 数 |
| `--max-events-per-job` | 5000 | 100–100000，仅 SQL startup projection 上限；production policy 可要求 exact value |
| `--max-total-replay-events` | 10000000 | 1–100000000，所有 measured trial 的预估与运行时 Event 硬预算 |
| `--max-total-page-reads` | 1000000 | 100–10000000，所有 measured trial 的预估与运行时 page-read 硬预算 |
| `--timeout-seconds` | 30 | 1–600，SQL 聚合查询 timeout |
| `--output` | 无 | 原子发布版本化 JSON；默认拒绝覆盖 |
| `--replace-output` | false | 仅 advisory report 可显式覆盖；policy 模式禁止 |
| `--acceptance-policy` | 无 | strict production policy JSON；只允许 SQL provider |
| `--acceptance-policy-sha256` | 无 | exact policy bytes 的 64 位 lowercase SHA-256 |
| `--json` | false | 同时把 JSON 输出到 stdout |

退出码：

- `0`：advisory 报告完整性干净，或 production acceptance 全部通过；
- `2`：参数或 policy 合同错误；
- `3`：序列、计数、Job 归属、分页合同异常，或样本不足；该优先级高于 SLO failure；
- `4`：文件、JSON、SQL、权限、schema、取消、预算、查询或 evidence publication 失败；
- `5`：完整性干净，但 digest-pinned acceptance policy 的 workload、稳定性、样本或 SLO 检查失败。

## 3. `coding-agent-event-benchmark/v2` 报告

### `workload`

记录 trials、warmups、page size、job limit、startup projection cap、配置的总预算、根据 initial discovery 计算的预估总 Event/page read 和 sampled jobs。生产审阅必须把 workload 与 policy 一起看，不能通过增大 page size、降低 startup cap 或缩小样本制造假绿。

### `dataset`

- Job 总数、活动/终态数与 Event 总数；
- `eventPayloadBytes`：File provider 为 UTF-8 event envelope 字节，SQL 为 `DATALENGTH(Payload)` 的 NVARCHAR 字节，两者不能直接横向比较；
- `physicalSnapshotBytes`：仅 File provider 提供，包含完整 Job snapshot，不代表 SQL table/index/log/backup 占用。

### `startupProjection`

通过正式 store 的 `LoadStartupAsync` 重复测量：

- duration minimum/median/mean/p95/p99/maximum；
- 每次观察到的 Job/Event 数量范围。

SQL 模式应只观察非终态 Job 和每 Job最近 `MaxEventsPerJob` 条 Event。跨 measured trial 的 startup count 漂移会令 `stability.startupProjectionStable=false`。

### `replay`

对事件数最大的有限个 trajectory 使用正式 `LoadEventPageAsync` 从 cursor 0 分页读到空页：

- 每页 latency/page size 的 minimum/median/mean/p95/p99/maximum；
- 每个 trajectory 的完整分页重放时延；
- 预期每 trial Event、总 page read、总读取 Event 和客户端观察到的 events/s。

计时包含数据库/文件系统、网络、JSON 反序列化、进程调度和 harness 开销；它是端到端客户端指标，不是纯数据库执行时间。

### `integrity`

每个 measured trial 都检查以下合同，而不是只检查第一轮：

- Sequence 缺口；
- 重复或逆序 Event；
- Event 的 JobId 与 trajectory 不一致；
- 每个 trajectory 的 discovered Event count 与分页读取数量不一致；
- Job `LastEventSequence` 与最后读取 Sequence 不一致；
- store 返回超过 requested page size 的页面；
- 页面非空但 cursor 无法前进；
- 每个 trial 的总读取 Event 与 initial discovery 预期不一致；
- 没有足够样本。

任一非零都会使 `integrity.isClean=false`。资源预算超限会立即返回退出码 4，不会伪造一份完成的 benchmark 报告。

### `stability`

benchmark 前后各执行一次 discovery，并比较：

- dataset 聚合字段；
- sampled trajectory membership、Event count 和 expected last sequence；
- measured startup projection 的 Job/Event 范围。

报告只输出 aggregate delta 和 changed counts，不输出 JobId。Production policy 必须要求 `stability.isStable=true`；advisory report 即使输出成功也不能把 unstable dataset 当作容量基线。

### `acceptance`

无 policy 时：`evaluated=false`、`passed=null`。有 policy 时，按固定低基数检查名输出 `failedChecks`：

```text
provider-sqlserver
integrity-clean
dataset-stability
measured-trials
warmup-trials
page-size
max-events-per-job
dataset-jobs
dataset-events
sampled-jobs
page-read-samples
startup-projection-p95
page-read-p95
page-read-p99
full-replay-p95
events-per-second
```

不要根据自由文本错误做自动化判断；使用退出码、schema、policy digest、布尔字段和固定 check code。

## 4. 生产基线与 Gate 方法

1. 从批准备份恢复、只读副本或专用 benchmark 库准备代表性数据，覆盖活动 Job、短终态历史、长 trajectory 和接近容量上限的数据量。
2. 先建立并审批 workload/SLO policy；将 exact bytes digest 放入受保护配置。候选运行不能自行选择 page size、startup cap 或最小样本。
3. 为单次进程设置显式 Event/page-read 预算。预算是资源安全上限，不是性能 SLO；任何预估或运行时超限都以退出码 4 fail closed。
4. 记录数据快照时间、应用 digest、schema 版本、SQL Server 版本/规格、网络位置、并发负载、policy digest 和报告 SHA-256；报告本身不放入连接串或敏感部署标识，由变更单关联。
5. 先跑空载基线，再在批准的 API/SSE/Worker 并发下重复；每组至少 3 次独立进程运行，不能只依赖同进程 trial。
6. 流水线同时验证退出码、v2 schema、SQL provider、integrity、stability、acceptance、policy digest、evidence no-replace 和 artifact hash。退出码 2/3/4/5、报告缺失、哈希不符或未知字段处理失败都阻断上线。
7. 对比 startup p95、page-read p95/p99、full replay p95、events/s、Event 增长和 SQL 实际执行计划；阈值来自容量目标与历史趋势，不能照搬上方示例或 File provider 数字。
8. 当前工具不测写入持久化 latency、SQL reserved pages、索引/事务日志/备份增长、锁竞争、跨区域、多副本 failover 或未配对 ActionOperation；这些仍需独立 SQL benchmark、长时间 soak、故障注入、Action Journal recovery 与 retention/archive/restore 演练。

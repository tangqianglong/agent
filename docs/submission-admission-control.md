# Submission admission control 生产 runbook

本文说明 Production 环境如何安全地冻结、排空和重新开放 CodingAgent 的新提交。实现入口包括：

- SQL schema 与权限：[`sql-server-schema.sql`](sql-server-schema.sql)
- 手工 one-shot operation Job：[`submission-admission-control-job.yaml`](../deploy/kubernetes/operations/submission-admission-control-job.yaml)
- operator Secret 示例：[`secret.example.yaml`](../deploy/kubernetes/secret.example.yaml)

> **重要：** `Frozen` 是新提交的 admission barrier，不是全局停止、撤销或 kill-switch。它不会取消已经接受的 Job，也不能回收已经越过准入点的同步请求。冻结后仍必须执行 drain，并验证运行中工作已经完成、取消或进入明确的人工处置状态。

## 1. 生产不变量

Production API 的权威状态是 SQL Server 中唯一一行 SQL durable singleton control state，而不是单副本内存、环境变量或静态布尔值：

```text
agent.AgentSubmissionAdmissionControl
  ControlId = 1
  Mode      = 0 (Open) | 1 (Frozen)
  Version   = 正整数、每次有效切换递增 1
  UpdatedAt = 单调递增的 UTC 时间
```

所有 API 副本读取同一个 singleton。`agent.AgentSubmissionAdmissionEvents` 为每个版本保存一条审计事件；当前 control state 必须有匹配的 audit event。Production 配置必须使用 `AgentSubmissionAdmission:Provider=SqlServer`，同时把配置项 `Mode` 保持为 `Frozen`，作为 fail-closed 配置合同；实时 `Open/Frozen` 状态始终来自 SQL，配置中的 `Frozen` 不是数据库不可用时的 `Open` 回退。

状态读取或校验出现下列任一情况时，新提交统一按 `unavailable` 拒绝：SQL 不可达、超时、记录缺失、未知 mode、非法 version/timestamp、version 回退、同版本内容漂移或更高版本时间倒退。缓存到期后的刷新失败不得继续使用旧的 `Open`。

每个 API 进程只允许一个物理状态刷新，并让并发 caller 共享同一个 in-flight decision。caller cancellation 只结束该 caller 的等待，不能取消共享 SQL 读取；source 调用通过 `Task.Run` 隔离“返回 `Task` 前同步阻塞”的实现，确保 coordinator 仍能启动自己的 deadline。Production 的 hard deadline 为 5 秒，取消使用非阻塞 `CancelAsync` 信号，因此阻塞或抛异常的 cancellation callback、logger 和 in-process metrics observer 都不能阻止当前请求在 deadline 后 fail closed。

hard deadline 到达后，gate 立即发布并返回 `unavailable`。如果 source 忽略 cancellation，原物理 refresh 仍占有 single-flight slot，后续 caller 继续得到同一个 fail-closed decision，不会启动第二个 SQL 读取形成 abandoned-task storm；只有物理 refresh 真正 settlement 后才释放 slot。任何 deadline 后迟到的结果，包括 `Open`，都被丢弃，不进入 cache，也不更新最后接受的 version/timestamp。该 single-flight 是进程内保护，不是跨 Pod 分布式锁；多副本仍通过 SQL durable singleton 获得共同事实源。

Production 的唯一批准配置为：

```text
Provider: SqlServer
Mode: Frozen
CacheTtlMilliseconds: 2000
RefreshJitterRatio: 0.2
QueryTimeoutSeconds: 3
RefreshTimeoutSeconds: 5
RetryAfterSeconds: 30
MaxFutureClockSkewSeconds: 30
```

cache jitter 只允许缩短，不允许延长：2 秒最大 TTL 在默认 `0.2` 下每次发布独立采样为 1.6–2 秒，因此 2 秒仍是最大陈旧边界。配置校验要求 jitter 为有限的 `0..0.5`，refresh timeout 为 `1..60` 秒，并且 SQL Server 模式下 refresh hard deadline 不得短于 query timeout。Kubernetes production contract 要求这 8 项只出现在 API role ConfigMap，拒绝缺失、错误值、额外 `AgentSubmissionAdmission__*` 项，以及 shared/Worker ConfigMap、API/Worker/migration/submission-operation workload 的环境变量覆盖。

对于 durable job create，SQL store 会在 idempotency replay 查询和 Job INSERT 之前，以 `UPDLOCK, HOLDLOCK, ROWLOCK` 锁定 singleton control row；operator procedure 使用同一行作为 CAS 线性化点。因此 freeze/create 竞态和 idempotency replay 都不能绕过已经提交的 `Frozen`。这项保证不等同于取消先前已接受的工作。

## 2. `Open` 与 `Frozen` 的精确语义

| 操作 | `Open` | `Frozen` / unavailable | 运维含义 |
| --- | --- | --- | --- |
| `POST /api/jobs` | 接受新 durable Job | `503 Service Unavailable` | 冻结后不得创建或重放 idempotent submission |
| `POST /api/jobs/{jobId}/retry` | 接受新 retry submission | `503 Service Unavailable` | retry 是新工作，必须受准入控制 |
| `POST /api/agent/run` | 仍受同步运行策略约束 | `503 Service Unavailable` | 同步 run 同样是新工作；Production 通常应保持禁用 |
| `GET /api/jobs/{jobId}` | 可用 | 可用 | 观察 drain 状态 |
| `GET /api/jobs/{jobId}/events` | 可用 | 可用 | 读取实时/历史进度 |
| `POST /api/jobs/{jobId}/cancel` | 可用 | 可用 | 终止不应继续执行的既有 Job |
| `POST /api/jobs/{jobId}/approve` | 可用 | 可用 | 处置已经存在的审批检查点 |
| `POST /api/jobs/{jobId}/reject` | 可用 | 可用 | 拒绝并收敛已经存在的审批检查点 |

`Frozen` 不会删除队列、改变既有 Job 状态或自动取消 Worker 工作。GET/events/cancel/approve/reject 故意不受冻结影响，确保运维人员可以继续观察、决策和排空。

## 3. 初始 migration：必须从 `Frozen` 启动

`docs/sql-server-schema.sql` 必须由 deployment/migration principal 执行，不能由 API/Worker runtime identity 执行。首次创建 admission 表时，migration 写入：

```text
ControlId = 1
Mode      = Frozen
Version   = 1
```

同时写入 version `1` 的 bootstrap audit event；其中 change-ticket 和 actor digest 固定为全零，仅标识 fail-closed bootstrap。migration 完成不代表可以接收生产流量，也不得在 schema 脚本或部署启动脚本中自动改成 `Open`。

首次开放前必须完成真实环境验收，并通过独立 operator 身份执行一次显式 CAS 切换。若 control row、matching audit、权限或 procedure 不完整，应保持冻结并停止发布。

## 4. 身份、最小权限与 CAS

必须分离至少三类数据库身份：

1. **Deployment/migration identity**：执行 schema migration；不提供给 API、Worker 或日常 operation Job。
2. **Runtime identity / `coding_agent_runtime`**：只可读取 singleton control state；不能修改 control，不能读取或写入 audit，也不能执行 mode-change procedure。
3. **Submission operator identity / `coding_agent_submission_operator`**：只可执行 `agent.SetAgentSubmissionAdmissionMode`；不能直接 SELECT/INSERT/UPDATE/DELETE control 或 audit。

operator Secret 必须独立于 API、Worker、migration、Agent API key 和模型供应商凭据。应用 Pod 不应挂载 operator Secret，operator Job 也不应获得 Kubernetes service-account token。

状态切换只能调用：

```sql
EXEC agent.SetAgentSubmissionAdmissionMode
  @ExpectedVersion = <current-positive-version>,
  @NewMode = <0-for-Open-or-1-for-Frozen>,
  @ChangeTicketSha256 = '<64-lowercase-hex>',
  @ActorSha256 = '<64-lowercase-hex>';
```

procedure 在事务中锁定 singleton，检查 expected version，拒绝 stale CAS、未知 mode、no-op、非法/大写/过长 digest 和版本溢出；成功后将 version 加一，并追加 audit event。`ChangeTicketSha256` 与 `ActorSha256` 是外部变更单和操作者标识的规范化 SHA-256，不是凭据、签名或外部审计系统的替代品。

operator 角色故意没有 control 表的读取权限。当前 version 应通过独立、受审计的只读运维路径或 deployment workflow 获取，不能为了方便给 operator 增加表权限。每次操作应保存操作前 version、procedure 返回的新 version、UTC 时间、目标 mode、变更单、操作者、渲染后 manifest digest 和 SQL tooling image digest。

## 5. Operation Job 默认 fail closed

仓库中的 `deploy/kubernetes/operations/submission-admission-control-job.yaml` 是手工 one-shot 模板，故意不进入 base kustomization。它不能原样应用：

- `ADMISSION_MODE` 默认是 `Frozen`；
- `EXPECTED_VERSION` 是非法占位符；
- `CHANGE_TICKET_SHA256` 和 `ACTOR_SHA256` 是非法占位符；
- SQL egress CIDR 默认是 TEST-NET-1 `192.0.2.0/24`，不能连接真实 SQL Server；
- operator 用户名和密码必须来自独立 Secret；
- Job 使用固定 digest 镜像、non-root、read-only root filesystem、drop `ALL` capabilities、`RuntimeDefault` seccomp、无 service-account token，且 `backoffLimit=0`。

生产操作流程：

1. 将模板复制为本次变更专用的受评审 one-shot manifest；不要把真实凭据写入 Git。
2. 明确填写目标 `ADMISSION_MODE`、当前 `EXPECTED_VERSION`、两个 64 位小写 digest，并把 SQL CIDR/port 改为本环境的精确值。
3. 复核镜像 digest、namespace、Secret 引用、NetworkPolicy、SQL TLS/DNS 和变更单授权。
4. 保存渲染后 manifest 的 SHA-256，再手工应用。
5. 要求 Job 一次成功；失败时先调查，不得通过循环重试、放宽 CAS 或直接 UPDATE 表来“修复”。
6. 核对 procedure 返回的新 version、Job 终态和审计证据；随后删除不再需要的 Job/临时 NetworkPolicy，保留外部变更记录。

同名已完成 Job 会阻止再次创建。下一次操作应使用新的受控名称或在保留证据后显式清理旧 Job，不能复用旧 Pod 或偷偷修改运行中的 Job。

## 6. Rolling upgrade：freeze、drain、upgrade、reopen

### 6.1 冻结前

- 确认 SQL control/audit 一致，记录当前 mode、version 和 `UpdatedAt`。
- 确认所有 API 副本的 `/health/ready` 正常，且没有 `unavailable` admission 指标。
- 确认 operator Secret、SQL 网络路径和 one-shot manifest 已完成双人评审。
- 记录当前镜像 digest、部署 revision、Worker 数量、队列/运行中/等待审批 Job 数量和 RWX workspace/custody 状态。
- 对不兼容升级，先定义 drain 完成条件和回滚版本；不能把“Pod 已重启”当成排空。

### 6.2 Freeze

1. 使用当前 version 调用 CAS procedure，把 mode 从 `Open` 切为 `Frozen`。
2. 保存 procedure 返回的新 version 和 audit 证据。
3. 至少等待 `CacheTtlMilliseconds + RefreshTimeoutSeconds`，再加上环境网络与调度余量；当前批准值为 `2s + 5s`。durable create 的 SQL 行锁可封闭 freeze/create 竞态，但 API gate 存在有界缓存和 in-flight refresh，已经越过 gate 的请求尤其是同步 run 仍可能继续。
4. 对每个 API 副本验证 create、retry 和 sync run 均不再接受新工作；idempotency replay 也必须返回 `503`。不要只通过负载均衡器抽样一次。
5. 继续监控 admission 指标，确认没有意外 `open` decision；若 SQL 读取失败，应看到 `unavailable`，而不是继续接受提交。

### 6.3 Drain

- 使用 GET 与 events 观察所有已接受 Job。
- 允许可安全完成的 Job 收敛；对不应继续的 Job 调用 cancel。
- 对等待人工检查点的 Job 显式 approve 或 reject，不得让其无限悬挂。
- 确认 queue、running、approval、retry、workspace generation、cleanup custody 等与本次升级相关的活动状态达到预先定义的零值或允许列表。
- `Frozen` 本身不是 drain 完成证据；必须保存 Job/事件、Worker、SQL 与存储侧证据。

### 6.4 Upgrade / rollback

- 在保持 `Frozen` 时执行数据库、API、Worker 和 Kubernetes 变更。
- 先验证新副本 readiness、SQL runtime 权限、admission state 读取、镜像 digest、NetworkPolicy、PVC mount 和部署路由，再逐步替换旧副本。
- 涉及 workspace/custody schema、共享 PVC 或 Worker 恢复语义时，必须遵循相应升级/回滚 preflight；submission freeze 不能替代 RWX、cleanup 或 replay 合同。
- 发生回滚时继续保持 `Frozen`，直到旧版本兼容性、SQL schema、持久记录和共享存储都完成验证。

### 6.5 Reopen

1. 确认所有目标副本健康、版本一致，真实 smoke test 与故障注入结果符合变更计划。
2. 使用 `Frozen` 状态的当前 version，通过独立 operator CAS 切换为 `Open`。
3. 等待缓存窗口并逐副本验证新 create/retry；若同步 run 按生产策略禁用，应继续保持禁用，而不是为 smoke test 放宽策略。
4. 核对新 version、matching audit event、admission 指标和首批 Job 的持久化/领取行为。
5. 归档完整变更证据。任何异常都应再次 CAS 到 `Frozen`，随后 drain 和调查。

## 7. 低敏错误、健康检查与指标

### API 错误

`Frozen`、SQL unavailable 或状态无效都使用相同的低敏响应：

```text
503 Service Unavailable
Retry-After: <AgentSubmissionAdmission:RetryAfterSeconds>
Title:  Agent submissions are temporarily unavailable
Detail: New submissions are not being accepted. Retry later.
```

外部响应不得披露 mode、version、SQL Server、workspace、异常正文、冻结原因、操作者或变更单。调用方不能根据该响应区分计划冻结与控制面故障；内部值班人员应使用受控 SQL/audit、指标和日志进行判断。

### Health

API readiness 中的 `submission-admission` check 只表达控制面是否“可达且状态有效”：

- 合法 `Open`：healthy；
- 合法 `Frozen`：同样 healthy；
- SQL 不可达或状态缺失、损坏、回退：unhealthy。

`/health` 与 `/health/ready` 不应披露当前 mode、version 或操作原因。**不要使用 readiness 判断系统是否已开放提交**；应查询受控的 SQL control/audit 证据并执行端到端 submission 验证。

Production Kubernetes 对 API 与 Worker 的 readiness 都固定为 `/health/ready`、`periodSeconds=10`、`timeoutSeconds=7`、`failureThreshold=3`、`successThreshold=1`。submission/route/daemon dependency 或 admission check 的最大 hard deadline 为 5 秒；进程内 readiness aggregate 另由独立 coordinator 以 6 秒 hard deadline fail closed；kubelet 再以 7 秒限制单次 HTTP probe，period 保持 10 秒。因此必须维持 `5 < 6 < 7 < 10`。不要把 6 或 7 秒解释为 SQL query timeout，也不要为了掩盖不合作 check 继续扩大 aggregate/probe timeout。仓库 validator 只锁定清单合同，真实集群仍须测量 kubelet、CNI、Ingress、节点压力和 exporter 背压下的探针时延。

### Metrics

Meter 为 `CodingAgent.SubmissionAdmission`：

```text
coding_agent.submission_admission.decisions{outcome="open|frozen|unavailable"}
coding_agent.submission_admission.refresh_delay
coding_agent.submission_admission.refresh_abandonments
coding_agent.submission_admission.refreshes.active
coding_agent.submission_admission.refreshes.abandoned_retained
```

`decisions` 的 `outcome` 只能使用 `open`、`frozen`、`unavailable` 三个低基数值。`refresh_delay` 以毫秒记录实际 shortening-only cache lifetime；`refresh_abandonments` 在物理 refresh 超过 coordinator hard deadline 时每个 physical flight 增加一次。`refreshes.active` 与 `refreshes.abandoned_retained` 是无动态标签的 `ObservableUpDownCounter<long>` 当前态：物理 refresh 启动后 `active=1`；coordinator 已放弃并 fail closed、物理 task 尚未 settlement 时 `active=1` 且 `abandoned_retained=1`；settlement 后二者都回到 `0`。`abandoned_retained` 必须始终是 `active` 的子集。除 `decisions.outcome` 外，四项 refresh 指标都不带动态 tag；所有指标都不得加入 job ID、tenant、workspace、version、异常、SQL host、actor 或 ticket 等标签。

Meter 由每个 gate 实例持有并在 gate dispose 时注销 observable callbacks，避免 static callback 永久引用已经结束的 host/test gate。current-state 是每进程快照，跨 Pod 聚合时必须保留 OpenTelemetry `service.instance.id`；Pod 重启导致 series 消失或归零，不证明旧进程发出的远端 SQL 调用已经取消。

#### Readiness aggregate metrics

Meter `CodingAgent.Api.Readiness` 另外发布：

```text
coding_agent.readiness.executions{outcome="healthy|degraded|unhealthy|deadline|failure"}
coding_agent.readiness.duration
coding_agent.readiness.executions.active
coding_agent.readiness.executions.abandoned_retained
```

readiness coordinator 在每个 API/Worker 进程只允许一个 physical aggregate。正常执行为 `active=1, abandoned_retained=0`；6 秒 deadline 已发布固定脱敏 Unhealthy、但 physical aggregate 尚未 settlement 时为 `1/1`；settlement 后回到 `0/0`。后续 probe 在 retained 期间共享已经发布的 fail-closed report，不重新发起 SQL/route/daemon/cleanup check；deadline 后迟到的 Healthy 被丢弃。`executions.outcome` 只允许五个固定值，其他三个 instrument 无动态 tag。Healthy 映射 HTTP 200；Degraded、Unhealthy、deadline 和 failure 均映射 503，响应带 no-store/no-cache。

建议对 `unavailable` 立即告警；计划维护期的 `frozen` 应与变更窗口关联，但不能静默吞掉超出窗口的持续冻结。`refresh_abandonments` 持续增长表示 SQL、网络、连接池、线程池或 source cancellation/settlement 不健康；`refreshes.abandoned_retained=1` 持续超过一个已批准调查窗口表示当前副本仍被未结算物理调用占槽，应摘流、保全 `service.instance.id`/SQL/连接池/Pod timeline 证据，再决定有序重启。不得通过盲目增加 timeout、缩短 cache 后无限重发、接受迟到 `Open` 或绕过 SQL mode 来压制告警。`refresh_delay` 应落在当前批准的 1600–2000ms 范围；超出范围表示配置、部署合同或 telemetry pipeline 需要调查。 `coding_agent.readiness.executions{outcome=deadline|failure}` 增长或 `coding_agent.readiness.executions.abandoned_retained=1` 持续时，按具体 `service.instance.id` 摘流并保全各 physical health check、SQL session、trace、metric 与 probe event；一次只重启一个 Pod。不得通过增加 `AgentReadiness__HardDeadlineSeconds`、增加并发 probe 或缩短 probe period 来掩盖 retained aggregate。

## 8. 故障处置

| 现象 | 默认动作 | 禁止动作 |
| --- | --- | --- |
| SQL 不可达或 query timeout | 保持/视为 `Frozen`，调查 SQL、DNS、TLS、NetworkPolicy 与权限 | 使用旧缓存 `Open`、切换为配置型 `Open` |
| state 缺失、损坏或版本回退 | 停止发布并按数据库事件处理 | 直接重建 singleton、降低 version、删除 audit |
| CAS stale | 重新取得当前 version，调查是否有并发 operator | 猜测 version、绕过 procedure、直接 UPDATE |
| no-op 被拒绝 | 核对当前 mode 与变更意图 | 放宽 procedure 允许 no-op |
| operation Job 失败 | 保存日志/manifest digest，修正原因后以新受控 Job 重试 | 修改已运行 Pod、无限重试、扩大数据库权限 |
| 冻结后仍有既有工作 | 继续 drain，检查是否在 freeze 前已接受 | 把 Frozen 当作自动取消或 exactly-once 证明 |
| readiness healthy 但提交返回 503 | 检查合法 Frozen 与 change window，再检查端到端状态 | 仅凭 readiness 强制开放 |
| `refresh_abandonments` 增长或 `refreshes.abandoned_retained=1` 持续 | 关联 `service.instance.id`，检查 SQL query、连接池、线程池、网络与 cancellation callback；确认 `active=1`，保留 fail-closed 状态并在摘流/保存证据后有序重启问题副本 | 把 Pod 重启后的指标归零当作远端调用已取消、启动并行 refresh、使用迟到 `Open`、盲目调大 timeout |
| `refresh_delay` 不在 1600–2000ms | 检查 API role ConfigMap、环境变量注入和部署渲染 | 接受 role/workload 私有 override 或延长 2 秒最大 TTL |
| `coding_agent.readiness.executions.abandoned_retained=1` 持续 | 按 `service.instance.id` 摘流，保全每个 check、SQL/trace/metric/probe 证据；确认冗余后一次只重启一个 Pod，并继续追踪旧远端调用 settlement | 增大 6 秒 aggregate 或 7 秒 probe timeout、并发重发 probe、同时重启所有副本、把指标归零当作远端调用已结束 |

紧急情况下也不得让 API/Worker 获得 operator 凭据或把 runtime 角色提升为表写权限。若必须执行 break-glass，仍应通过受控 operator procedure、CAS 和外部审计完成。

## 9. 本地 Gate 与真实生产验收边界

仓库静态 Gate 用于发现合同缺失、危险默认值和 CI 接线回退，例如：

```powershell
python tools/ci/validate_submission_admission_control.py .
python -m unittest tools.ci.tests.test_submission_admission_control_contract
python tools/ci/validate_release_production_gate.py .github/workflows/release-image.yml
python tools/ci/validate_kubernetes_production_contract.py .
python -m unittest discover -s tools/ci/tests -p "test_*.py"
```

这些检查即使全部通过，也只证明仓库文本、mutation contract 和 workflow 接线满足预期；它们不能证明真实 SQL Server、Kubernetes admission/runtime、NetworkPolicy、Secret、镜像拉取、负载均衡、多副本缓存、共享存储或故障恢复行为。没有真实基础设施证据时，不得宣称“完全生产就绪”。

正式上线至少应补齐以下验收：

### 9.1 真实 SQL Server

- 在目标 SQL Server 版本上验证全新安装和从现有 schema 升级。
- 证明 bootstrap 为 `Frozen/version 1` 且 control 与 audit 匹配。
- 以真实 runtime/operator/migration identity 验证最小权限和权限漂移检测。
- 验证合法 CAS、stale/no-op/非法 digest、append-only audit 和 version/timestamp 单调性。
- 用两个独立事务复现 freeze/create 与 idempotency replay 竞态，证明 freeze commit 后 create 被拒绝。
- 验证 SQL failover、连接池、超时和恢复期间始终 fail closed。
- 在至少两个 API 副本注入同步阻塞 source、query timeout、忽略 cancellation、阻塞 cancellation callback 和迟到 `Open`；证明每副本只有一个物理 refresh、5 秒后 caller 返回 `unavailable`、迟到结果不发布、物理 settlement 前不重发，且恢复后可重新读取权威状态。
- 采集 `decisions`、`refresh_delay`、`refresh_abandonments`、`refreshes.active` 与 `refreshes.abandoned_retained`，确认 jitter 上界、零动态标签、`1/0 -> 1/1 -> 0/0` 生命周期、`service.instance.id`、告警和 collector 故障下的非干扰行为。

### 9.2 真实 Kubernetes

- 对最终 overlay 执行 render、schema validation、policy/lint 与 shell validation，而不是只检查源 YAML。
- 在目标集群验证 Pod security、无 service-account token、Secret 只挂载到 operation Job、固定 digest 镜像和 SQL-only egress。
- 实际运行一次 `Frozen` 和一次 `Open` CAS Job，验证失败占位符确实 fail closed、真实 NetworkPolicy 可连接 SQL、Job 结果可审计。
- 逐副本验证 readiness 与三个 submission 入口，确认 dependency/admission 5 秒、application aggregate 6 秒、kubelet timeout 7 秒、period 10 秒的分层预算，以及 3/1 failure/success threshold；注入不合作 check，证明 deadline 后 HTTP 503、retained slot 不重发、late Healthy 丢弃和 settlement 后恢复，再执行滚动升级、回滚、Pod eviction、节点重启和 SQL 短暂不可用测试。

### 9.3 多副本与 RWX/持久卷

- 在至少两个 API 和两个 Worker 副本下证明同一 SQL singleton 对所有副本一致生效，不依赖 sticky session。
- 在冻结、排空、滚动替换和 Worker 接管期间验证无重复执行、无漏领、无越权 retry。
- 在真实 RWX CSI/文件系统上验证 workspace、generation、cleanup custody、锁/rename/fsync/权限与故障恢复语义；本地磁盘或单节点模拟不能替代。
- 注入进程 kill、节点故障、网络分区、PVC remount 和 SQL failover，保存可复核证据。

### 9.4 发布证据

每次生产 freeze/reopen 至少归档：

- 变更前后 mode/version/UTC 与 matching audit event；
- change ticket、actor、审批记录和两个 canonical digest；
- 渲染后 operation manifest digest、tooling image digest、应用镜像 digest；
- Job 日志与终态、SQL/Kubernetes/RWX 验收结果；
- freeze 后逐副本 503 证据、drain 完成证据、reopen 后 smoke test；
- 任何异常、回滚和后续处置。

只有静态 Gate 与上述目标环境验收同时完成，才能对特定版本、特定集群和特定运行条件给出生产准入结论；该结论不自动延伸到其他 SQL 版本、Kubernetes 集群、CSI/RWX 实现或未来发布。

## 10. 第五十二轮增量：retained refresh 当前态与 readiness 预算（2026-08-22）

本轮把仅有累计 abandonment counter 的可观测性补成“累计事件 + 当前占槽状态”：`refresh_abandonments` 回答发生过多少次 deadline abandonment，`refreshes.active` / `refreshes.abandoned_retained` 回答当前副本是否仍有物理 refresh 占槽。两个问题不能互相替代；累计 counter 不会告诉值班人员问题是否已 settlement，而 current-state 在进程重启后会归零，不能替代历史与远端 SQL 证据。

Submission admission hard deadline 保持 5 秒；readiness aggregate 已增加独立 6 秒应用级 deadline；kubelet timeout 为 7 秒，period 为 10 秒。该分层不扩大 SQL query timeout、cache freshness 或 submission authorization 窗口。Python static contract 和 mutation tests 会拒绝 shared 6 秒配置缺失/漂移、role/workload override、timeout 不大于 aggregate deadline、timeout 不小于 period 与未审核值；真实 kubelet/CNI/Ingress/OTLP 背压和多 Pod kill/failover 仍是生产阻断项。

## 11. 第五十三轮增量：readiness aggregate single-flight 与 retained slot（2026-08-22）

`/health/ready` 与 `/health` 不再直接把 HTTP caller token 交给每次独立 aggregate。进程内 coordinator 让所有并发 probe 共享一个 physical aggregate，以 `Task.Run` 隔离返回 `Task` 前的同步阻塞，并用独立 6 秒 deadline 决定发布。caller disconnect 只取消自己的 waiter；deadline 通过非阻塞 `CancelAsync` 请求底层停止，但不依赖 check 合作才能返回。

deadline/failure 只发布固定低敏 `readiness-coordinator` entry；任何异常正文、SQL host、check 内部 data 与租户信息都不进入 synthetic payload。若 physical aggregate 忽略 cancellation，slot 在真实 settlement 前继续保留，后续 probe 共享已发布 503，不重发依赖调用；late Healthy 不会覆盖 fail-closed report。`/health/live` 继续独立，只证明进程和 HTTP 管道存活。

该实现参考 ASP.NET Core `DefaultHealthCheckService`/`HealthCheckMiddleware` 的 health check 聚合与 request-abort 边界、Kubernetes probe worker/HTTP prober 的 cadence 与 transport timeout，以及 Go `singleflight` 的重复抑制；但本项目额外要求 deadline publication、retained slot、late-result discard 和 current-state telemetry，未照搬其 API 或 wire format。

## 12. Round 233：Worker readiness 与最终 admission authority 对齐（2026-08-31）

Worker/Combined role 的 `worker-execution-admission` health check 必须调用 DI 中最终的 `IWorkerExecutionAdmissionGate`，并对返回 decision 再执行同一 fail-closed validation。只有合法 accepted decision 可令该 check Healthy；timeout、无效 decision、任意 denial 或 provider failure 均返回固定低敏 Unhealthy。caller cancellation 原样传播，API-only role 不注册该 check。值班人员因此可以把 `/health/ready` 解释为“本副本当前能够通过最终 Worker admission authority 接受一次新 execution”，但不能据此推断 SQL lease、Docker daemon 或目标集群长期健康。

## 13. Round 234：ApplicationStopping readiness fence（2026-08-31）

`.NET Host ApplicationStopping` 是 readiness 的最终发布 fence。信号一旦触发，本进程永久拒绝创建新的 readiness aggregate；已在等待 single-flight 的 HTTP caller 在发布前再次检查该 fence。在途 flight 立即得到固定 `readiness-coordinator` Unhealthy report，并向 physical aggregate 发出 cooperative cancellation。忽略 cancellation 的 check 必须继续占用唯一 slot 直到真实 settlement；后续 probe 共享 503，不得重发依赖调用。任何迟到 Healthy 都在同一 publication lock 下被停止状态覆盖。

停止响应固定为 `Application is stopping and readiness admission is closed.`，status 为 Unhealthy，HTTP 为 503，并继续携带 no-store/no-cache/no-transform；响应不携带异常、内部 data 或动态停机原因。caller cancellation 优先且仅取消该 waiter；`/health/live` 不被 readiness fence 改写。readiness execution metric 复用 outcome `unhealthy`，不得增加 `stopping` 标签值。rollout 现场必须验证 endpoint/LB 摘除、SIGTERM、正在执行的不合作 check、late completion、多 Pod probe cadence 和 termination grace period；仓库测试不能替代这些证据。

NuGet direct/transitive vulnerability audit、既有 fail-closed 合同与 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 保持不变。阶段结论仍为 **repository/local contract passed; live production acceptance pending**。
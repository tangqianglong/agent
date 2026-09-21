# Node/Action Checkpoint Journal 生产化设计（P0 实施稿）

- 文档状态：**P0 已部分实施；本文同时记录已落地边界与后续设计**
- 适用代码基线：`F:\kakou` 当前工作区（审查日期：2026-08-17）
- 目标：SQL Server 多 Worker 接管时，从稳定的 Node/Action checkpoint 恢复，而不是从整个 run 边界盲目重放。
- 已落地切片：**主要 Agent LLM call、Orchestrator/Developer 固定 dotnet command、Developer 候选逐文件 mutation，以及正式源码集成 `PatchApplier.ApplyPatchSetAsync` 的 durable patch-set apply/rollback**。

> 本设计吸收已有研究摘要中的 OpenHands action/observation、LangGraph checkpoint/pending writes、Temporal deterministic workflow/activity/worker versioning 模式，但 P0 不整体迁移外部框架。

## 1. 结论与保证边界

### 1.1 可以做到 exactly-once durable decision / recording

依靠 SQL Server 单事务、唯一键、条件更新和 fencing token，可以保证：

1. 同一逻辑位置只创建一个 `RunAttempt`、`NodeExecution`、`ActionOperation`。
2. 同一 `OperationId` 的状态转移、最终选定输出和 Node checkpoint 只提交一次。
3. 已持久化的 LLM raw/parsed response 在接管后只复用，不再调用 provider。
4. Planner 计划、候选选择、review 结论、是否进入下一轮等控制决定一旦 `Verified`，下游只读取该决定。
5. journal event、observation 及同事务 outbox 记录只追加一次。

这里的 exactly once **只描述数据库里的 durable decision/recording，不描述外部动作执行次数**。

### 1.2 只能做到 at-least-once + verification

以下不能在当前边界下宣称 exactly once：

- LLM provider 请求和计费；
- host/container 命令执行；
- 文件 create/update/delete；
- `git add`、commit、cherry-pick；
- workspace/worktree 创建和清理；
- SSE 网络投递。

这些动作只能是：

```text
at-least-once execution + verify-before-retry
```

无法可靠验证时必须进入 `ManualRecovery`，不能盲目重发。尤其是 provider 不支持幂等键/结果查询时，“provider 已接收，但响应未持久化”的窗口无法由本系统消除。

### 1.3 P0 核心策略

1. `AgentJobs` 继续作为 admission、Job 状态和 SQL lease 的唯一真相源。
2. lease 接管不创建新 `RunAttempt`；同一活动尝试的 `RunAttemptId`、`RunId` 稳定。
3. 外部动作先持久化 `Prepared`，再持久化 `Dispatched`，然后才调用外部系统。
4. 接管看到 `Dispatched` 时先 verify/reattach/query，严禁直接重发。
5. 原始结果先 durable 为 `Observed`，再独立验证为 `Verified`；只有 `Verified` 输出可被下游消费。
6. LLM 未知派发的 P0 默认策略是 `ManualRecovery`，优先防止自动重复计费和不同输出。
7. 命令 P0 只自动恢复固定的 `dotnet restore/build/test/quality gate`；任意 shell 默认不自动重放。

---

## 2. 当前实现审查与恢复缺口

> 下表保留最初 P0 设计时发现的缺口。自该设计形成后，schema 与 C# 已开始实施；当前事实以本段为准，不能再把整张表理解为“均未实现”。

### 2.0 已实施与未实施边界（2026-08-17）

已实施：

- SQL `RunAttempt`、`NodeExecution`、`ActionOperation`、LLM operation/dispatch attempt 与 command operation 存储、fencing、schema/permission startup validation；generic Action Journal 的 9 类 child mutation SQL 均要求 owning `RunAttempt=Running`、真实 entity→run→job 归属与当前 Job lease/fence/database-time；
- Planner、Developer patch、Developer session action、PatchJudge、Reviewer specialist fan-out 的稳定 `LlmOperationContext`；
- Prompt admission 已受进程级 weighted FIFO gate 约束：`MaxParallelism * MaxDeveloperCandidateCount <= 32`、`MaxParallelism * ReviewerFanOut <= 32`，effective holders × effective maximum prompt ≤ `64,000,000` characters；`MaxConversationPromptCharacters` 默认 `120000`，`MaxPatchJudgeInputCharacters` 默认 `500000`；
- command argument policy 在格式化、runner、durable identity/receipt 前强制最多 `256` 个参数、单参数 `4,096` characters、原始合计 `16,384` characters、格式化文本 `33,535` characters；`ProcessRunner` 每流读取硬上限为 retained cap 的 `8` 倍，越界记录 `output-read-limit-exceeded` 并 fail closed；
- SQL Conversation payload 默认 UTF-8 byte limits 为 `2,000,000/8,000,000/32,000,000`，可配置硬上限为 `8,000,000/32,000,000/64,000,000`；读取把 `DATALENGTH(Payload)` 放在 `Payload` 前，使用 `SequentialAccess | SingleResult`，并在 `GetString` 前检查单项与 batch cap；
- 已验证 LLM 结果复用、未知 dispatch fail closed/ManualRecovery 与 durable business identity 测试；
- Orchestrator 最终验证路径的固定 `dotnet restore/build/test/format/lint` durable command execution，包含 workspace incarnation、执行环境与结果 receipt 校验；
- Developer 临时候选会话的 restore/build/test durable command execution：候选 workspace incarnation 从父 workspace incarnation 与 Developer node key 稳定派生，每轮使用独立 command node；restore/build 为 `VerifyThenRetry`，test 为 `Never`；缺 fenced lease、workspace identity 或 command operation 时 fail closed；
- command execution environment fingerprint envelope schema `2`、descriptor contract `command-execution-environment/host/v5|docker/v11`、Docker lifecycle `command-execution/docker/v5`、capture schema `codingagent-command-capture/v1`、`dotnet-tool-command/v3`、durable command current schema `8` + target schema `6`/`command-target-environment/v6` 与 durable command node contract v5/schema 5：环境指纹使用稳定 logical working-directory identity。Host v5绑定 `ClearInheritedEnvironment`、effective timeout、per-stream output cap以及 logical executable name/canonical path/content SHA-256/length。Docker v11在 historical v10 的 stable instance、Engine ID、log/capture/settlement、Docker executable、explicit-mTLS client profile、CA unordered trust-set、leaf-first verified client chain、client leaf DER/SPKI与 immutable private snapshot之上，新增 expected daemon server leaf DER/SPKI双 pin；Worker在每次受保护 Docker CLI启动前执行 hostname/SAN、configured-CA custom-root chain、`serverAuth`、disabled certificate download和 fixed-time双 pin TLS probe，失败时 CLI invocation为零。probe与 Docker CLI使用独立 TLS连接，仍存在有限 TOCTOU，尚未在同一连接原子绑定 pin与 API请求。target v6把该 tuple与 required Host executable identities纳入 deployment target。durable schema `7` + Docker v10 + target schema `5`/`command-target-environment/v5`，durable schema `6` + Docker v9 + target schema `4`/`command-target-environment/v4`，以及更早 tuple全部仅允许 terminal historical/read-only；不回填、不按 current配置重解释，active historical command fail closed。`git-hardened/v1`先清空继承环境再应用 exact reviewed dictionary；lifecycle v5冻结 container/cache/result-volume identity、supervisor command、required labels与 reconciliation边界；
- Developer 候选逐文件 create/update/delete 使用 `file.result` immutable receipt、before/after byte digest、跨物理副本 Verified 重物化和 ambiguous-state fail closed；
- 正式源码集成 `PatchApplier.ApplyPatchSetAsync` 使用合并 patch-set 的逐文件 manifest、第一次写入前全 affected-set preflight、comparison-aware schema/receipt v2、BOM-aware apply/rollback 比较、部分 apply/rollback 接管，以及 Verified 文件跨 coordinator/物理项目路径重物化；
- 2026-08-18 增量：Developer logical session 已冻结 baseline/materialization/completion/abort 终态；`Completed` 同时保存独立 canonical JSON + SHA-256 的 immutable patch result，恢复时在物理 materialization 前验证并直接 replay；`Aborted`/`ManualRecovery` fail closed。固定低敏 termination code、异常保真及随机 physical copy 的 cleanup custody 已落地。
- 2026-08-18 增量：fenced `AgentDeveloperSessionSteps` 已在 LLM dispatch 前冻结 exact prompt，并在 round 完成后 first-write-wins 保存 action、accepted observation、hash、cursor/budget 与 no-progress/repeated 状态；takeover 完整校验连续性并恢复 history，`ApplyTextEdits` 通过 durable file receipt 重物化。
- 2026-08-19 增量：审批 `CherryPick` 已纳入稳定 ActionOperation 和 canonical receipt；Verified receipt 后 Job checkpoint 写失败由 takeover Worker 对账而不 redispatch，post-verification Git evidence drift 可从 `Verified` 单向升级为 `ManualRecovery`。

仍未完整实施：

- 旧 `PatchApplier.ApplyAsync/RollbackAsync` 兼容入口仍非 durable；候选 Git commit 创建、worktree/resource cleanup、Host process reconciliation、任意 Docker lifecycle、容器证据丢失后的自动判定与部分 workspace lifecycle 仍未完整覆盖；审批 cherry-pick 已覆盖稳定 receipt/verify-before-retry/证据漂移升级，但还没有经过真实 SQL + Git + 多 Worker 故障注入；Developer round journal、Completed immutable patch result 和 Docker-backed fixed dotnet command reconciliation 已持久化，但这不等于外部副作用 exactly-once；
- 全部控制流 Node checkpoint。虽然主要 LLM 决定已 durable，但接管仍可能从较粗粒度的编排边界重建非副作用状态；
- 真实 SQL Server 多节点、`KILL SPID`、Docker daemon 与 Kubernetes SIGTERM/故障注入验收；2026-08-19 最近已记录 Integration 的 `127 skipped` 仅表示真实依赖未提供，不能计为生产验收。

| 边界 | 当前文件/类/方法 | 当前行为 | journal 必须解决的问题 |
|---|---|---|---|
| Job 接管 | `src/CodingAgent.Api/Jobs/AgentJobManager.cs` / `ExecuteManagedJobAsync` | 过期 SQL lease 被接管后明确从 run 边界重放，并清空 `Result` | 查找稳定 `RunAttempt`，从首个未完成 Node/Action 恢复 |
| 租约心跳 | 同文件 / `RunDurableWorkerAsync`、`RunLeaseHeartbeatAsync`、`PersistAsync` | `SaveLeasedAsync` 使用 `LeaseOwner + FencingToken` 保护 Job snapshot/event 写入 | fencing 覆盖所有 journal 状态转移；承认它不能撤销已发出的外部副作用 |
| 编排 | `src/CodingAgent.Application/Orchestration/AgentOrchestrator.cs` / `RunAsync`、`ExecuteWorkItemAsync`、`CreateAndSelectPatchAsync`、`GenerateCandidateAsync`、`ValidateAsync` | 计划、循环、候选、review、rollback token 主要在内存 | 为逻辑位置生成稳定 NodeKey，checkpoint 决定和输出 |
| LLM | `src/CodingAgent.Infrastructure/Agents/SemanticKernelJsonClient.cs` / `CompleteAsync<T>` | 动态路由、预算扣减、HTTP retry、模型切换、JSON correction 都在一次内存调用内 | 持久化 pinned route、provider dispatch attempt、raw response、parsed result；接管先查 cache |
| LLM 路由 | `AgentChatCompletionProvider.cs` / `GetAsync` | 每次可重新计算模型路由 | `Prepared` 时冻结模型、route fingerprint、handler version |
| 多轮开发 | `DeveloperAgent.cs` / `RunSessionAsync` | round prompt 在 dispatch 前写入 fenced step journal；完成后 first-write-wins 保存 action、accepted observation、cursor/budget 与进度计数。未完成 session 恢复 history；`ApplyTextEdits` 由 file receipt 重物化。Completed session 直接返回独立 immutable patch result，不加载 steps、不调用模型、不创建物理 workspace | 继续补完整 Node/graph checkpoint 与真实 SQL 多 Worker takeover/failpoint 验收；不能把 result replay 或 accepted observation 恢复宣传成外部副作用 exactly-once |
| 文件写入 | `DeveloperToolExecutor.cs` / `ApplyEditsAsync`、`ApplyFileEditsAsync`；`PatchApplier.cs` / `ApplyPatchSetAsync`、legacy `ApplyAsync/RollbackAsync` | Developer 与正式 patch-set 已按每文件 operation 持久化；正式 patch-set 使用 comparison-aware v2、全 affected-set preflight、部分 apply/rollback 接管。旧兼容入口仍非 durable | 继续收敛 legacy 入口；lease/fence 检查与 OS rename/delete 非同一事务，依靠单写 ownership、内容验证和 ManualRecovery 缩小竞态 |
| 命令 | `ProcessRunner.cs` / `RunAsync`；`ShellTool.cs` / `ExecuteAsync`；`DotnetTool.cs` / `RestoreAsync`、`BuildAsync`、`TestAsync`、`RunConfiguredQualityGatesAsync` | `Process.Start` 到结果持久化间有 crash gap；host process 无 durable identity | 只允许声明 replay-safe 的验证命令自动重跑；其他未知命令人工恢复 |
| Docker | `DockerCommandExecutionBackend.cs` / `ExecuteAsync`、`ReconcileAsync`、`CleanupExternalExecutionAsync` | fixed dotnet command 已使用 lifecycle v5 deterministic container/cache/result volume；root capture supervisor以 bounded/atomic/fsync artifact保存 manifest/stdout/stderr，Exited/dead 通过 schema/operation/command/stream hash/exit-code验证形成 Completed logical result；exact mount/environment/network/container identity fail closed，daemon logs 永不作为 authoritative receipt | capture supervisor failure、artifact缺失/篡改/不可读返回 Unavailable并进入人工恢复；仍需真实 daemon/mTLS、多 Worker、restart/image prune、权限/orphan cleanup、rootless/SELinux/AppArmor故障注入，Host与通用 container lifecycle继续 fail closed |
| Git | `GitTool.cs` / `CommitAsync`、`CherryPickAsync`、`AbortCherryPickAsync`、`GetHeadShaAsync`、`GetTreeShaAsync`、`IsAncestorAsync` | commit 是 `git add` + `git commit`；审批 cherry-pick 已有 tree SHA 粗粒度恢复 | commit trailer + tree/base 验证；staged 状态不明时人工恢复 |
| Workspace | `WorkspaceManager.cs` / `AcquireIsolatedWorkspaceAsync`、`DeleteWorkspaceAsync` | durable checkpoint 已冻结 workspace/generation/root/source/repository/temporary branch/base HEAD；`worktree add` 已成功但 marker 未写时，仅在原仓库 registration、worktree/ref/HEAD/branch ref 与 clean status 全部一致时补写 marker 并激活 | 继续为 Git cleanup/branch removal 建立 side-effect receipt；任一证明缺失、独立 clone、dirty tree 或 malformed porcelain 均进入 `ManualRecovery`，不能外推为完整 workspace lifecycle physical exactly-once |
| 当前事件 | `AgentJobManager.AppendProgressAsync`、`AppendProgressInMemory`、`TrimEvents` | 内存 snapshot 仍递增 `LastEventSequence` 并按 `MaxEventsPerJob` 裁剪；SQL 启动投影只加载非终态 Job/最近事件。缓存裁剪不是 durable retention | operation journal 独立 append-only；公共 SSE 只是脱敏投影 |
| SQL 事件 | `SqlServerAgentJobStore.SaveLeasedAsync`、`InsertNewEventsAsync`、`LoadStartupAsync`、`LoadEventPageAsync` | Job snapshot 与新增 `AgentJobEvents` 同事务；Event append-only；启动/按 Job 物化最近事件，SSE 在 SQL 端有界有序分页；retention plan v1/v2、archive/read-only verifier、独立 File/marker-bound 空 SQL restore、semantic compare 与最小发布依赖闭包已落地 | 仍需统一 per-job sequence allocator/outbox，完成真实 SQL snapshot、KMS custody、immutable copy、生产权限/HA/RTO/RPO 恢复验收与身份隔离的离线 delete executor |
| SSE | `AgentJobsController.Events` | 支持 `after` 和标准 `Last-Event-ID`；已有页连续排空，无重复 look-ahead；空页 300ms poll、10s heartbeat；终态空页关闭 | 保持 API 兼容；journal 事件安全投影进入同一序列；网络仍至少一次 |
| DI | `src/CodingAgent.Api/Program.cs`、`src/CodingAgent.Infrastructure/DependencyInjection/ServiceCollectionExtensions.cs` | Job store 在 API 层选择；LLM/工具多为 singleton，orchestrator transient | journal/runner 显式依赖；并发候选不能依赖全局可变 current operation |

### 2.1 当前 fencing 的准确边界

`SqlServerAgentJobStore.SaveLeasedAsync` 已检查 `JobId + execution status + LeaseOwner + FencingToken + LeaseExpiresAt > database now`。因此旧 Worker 失去 lease 后不能再覆盖 `AgentJobs` 和同事务事件；但它已经发给 provider、OS、文件系统或 Git 的动作不会被数据库撤销。journal 的职责是让新 Worker识别、验证并收敛这些动作，而不是把数据库 fencing 错当成外部事务。

### 2.2 已知模式在本项目中的落点

| 已知模式 | 本设计采用方式 | 不照搬的部分 |
|---|---|---|
| OpenHands action/observation | 每个 action 先有 durable 记录，再追加 observation；未配对 action 在恢复时生成 query/verify/recovery observation | 不把内存 event stream 当持久化真相源 |
| LangGraph checkpoint + pending writes | Node output 是 checkpoint；`Prepared/Dispatched/Observed` 相当于尚未提交给下游的 pending writes | 不引入新的 Python graph runtime；由现有 C# orchestrator 显式声明 NodeKey |
| Temporal workflow/activity | 编排决定确定化；外部 action 按 activity 对待；使用 lease heartbeat、fencing、worker/handler version gating | 不宣称普通 HTTP/process/file activity exactly once，也不在 P0 替换现有队列 |

---

## 3. 数据模型：Job → RunAttempt → NodeExecution → ActionOperation

```text
AgentJob（现有）
└── RunAttempt：一次稳定、可被多个 Worker 接管的编排尝试
    └── NodeExecution：编排图中的稳定逻辑节点或控制流决定
        └── ActionOperation：一个外部动作或可验证副作用
            ├── ActionOperationEvent：不可变状态转移事件
            └── ActionObservation：不可变外部观察
```

### 3.1 RunAttempt

- 接管不是 retry：lease owner/fencing token 可改变，但 `RunAttemptId`、`RunId`、`AttemptNo` 不变。
- 只有显式新编排尝试才增加 `AttemptNo`。当前 `RetryAsync` 创建新 Job，通常每个 Job 只有 `AttemptNo=1`。
- `RunId` 必须在 `AgentOrchestrator.RunAsync` 之前创建并持久化，workspace path/branch 只能使用这个稳定值。
- 保存 orchestrator/worker/journal 版本，用于 mixed-version claim gating。

### 3.2 NodeExecution

Node 是可 checkpoint 的 durable decision，不一定有外部副作用。建议 NodeKey：

```text
planning/create-plan
work-item/{stepId}/review-attempt/{n}/candidate/{candidateIndex}/generate
work-item/{stepId}/review-attempt/{n}/select-candidate
work-item/{stepId}/review-attempt/{n}/review/{specialist}
work-item/{stepId}/review-attempt/{n}/decision
validation/{phase}/{iteration}
integration/source-validation
workspace/cleanup
```

并行候选使用稳定 `candidateIndex` 或持久化 candidate ID，禁止使用任务完成顺序、线程 ID 或调度顺序。Node 输出包含计划、选中候选、review 结论、validation summary、下一轮编号等；输出 `Verified` 后接管直接读取，不重新做决定。

### 3.3 ActionOperation

ActionKey 示例：

```text
llm/complete
command/dotnet-restore
command/dotnet-build
command/dotnet-test/{projectKey}
file/apply/{normalizedRelativePath}
git/commit
workspace/create
workspace/delete
```

`(NodeExecutionId, ActionKeyHash)` 唯一。相同 ActionKey 再次出现但 `InputHash` 不同，属于 **determinism violation**，不能静默覆盖或创建第二个结果。

---

## 4. Stable OperationId、InputHash、OutputHash、OutputRef

### 4.1 CanonicalJsonV1

1. UTF-8 无 BOM；对象属性按 ordinal 排序；数组保留语义顺序。
2. GUID 用小写 `D` 格式；时间用 UTC ISO-8601，只有时间本身属于语义输入时才允许出现。
3. 路径用 `/`，移除 `.`，禁止 `..`，优先 workspace/repository-relative；Windows 比较策略显式为 case-insensitive。
4. 字符串 Unicode NFC，换行统一 `\n`。
5. 数值 invariant；枚举使用固定协议值。
6. 无语义集合排序；命令参数、消息、patch 等有语义顺序的数组不得重排。
7. 不放 API key、authorization header、lease owner、fencing token、trace ID、当前时间、机器绝对临时路径。
8. 影响结果的版本必须进入输入：prompt template、response schema、handler、模型参数、command backend/image digest、repository/base/tree hash。

### 4.2 确定性 ID

```text
NodeExecutionId = UUIDv5(
  namespace = 8dd3d76d-4a4d-5f31-91d0-63a5f01acb33,
  name = "node/v1\n" + RunAttemptId + "\n" + NodeKey
)

InputHash = hex-lower(SHA-256(CanonicalJsonV1(inputEnvelope)))

OperationId = UUIDv5(
  namespace = f6223ea3-37f7-56a6-916e-bf0a95a7713a,
  name = "operation/v1\n"
       + RunAttemptId + "\n"
       + NodeKey + "\n"
       + ActionKey + "\n"
       + ActionType + "\n"
       + InputHash
)
```

禁止把 WorkerId、lease、fencing token、时间戳、随机 retry ID、物理执行顺序放入 ID。已终止动作如需新逻辑尝试，必须显式改变逻辑位置，例如 `review-attempt/2` 或 `llm/complete/recovery-attempt/2`。

### 4.3 InputHash envelope

```json
{
  "canonicalVersion": 1,
  "actionType": "llm.complete",
  "handlerVersion": "llm.complete/v1",
  "semanticInput": {},
  "environmentFingerprint": {},
  "verificationContract": {}
}
```

- LLM：system/user/message hash、response type/schema hash、pinned model、temperature/seed、工具定义、route fingerprint、correction policy。
- command：executable、参数、相对 cwd、允许环境变量值 hash、timeout、backend、image digest、输入 tree hash、replay class。物理 cwd 不得进入 envelope；使用由编排器提供的稳定 `WorkingDirectoryIdentity`。
- file：相对路径、操作类型、expected before/after hash、编码和换行策略。
- Git commit：repository identity、expected base HEAD、ordered paths、每文件 expected hash、expected tree、message hash。

### 4.4 Developer 候选 workspace 与 command key

Developer 候选副本的磁盘路径每次 session 都可能重新创建，因此它只能是执行位置，不能是 durable business identity。当前合同为：

```text
candidateWorkspaceId = UUIDv5(
  developer-workspace-id-namespace,
  "developer-command-workspace/v1\n" + parentWorkspaceId + "\n" + developerNodeKey)

candidateGeneration = UUIDv5(
  developer-workspace-generation-namespace,
  "developer-command-workspace-generation/v1\n" + parentWorkspaceGeneration + "\n" + developerNodeKey)

workingDirectoryIdentity = "developer-session/" + candidateWorkspaceId(N)
commandNodeKey = developerNodeKey + "/session/command/" + round(D4)
```

- `runId`、WorkerId、随机 session 目录、节点 mount path 和物理绝对 cwd 均不得进入上述 identity。
- Build round 的父 action key 为 `execute`，restore/build 子 key 分别为 `execute/restore`、`execute/build`。
- Test round 使用 `execute/test`；多 test project 再按规范化相对项目路径的稳定 hash 派生 child key，禁止按枚举/调度顺序编号。
- 每一轮使用独立 NodeKey，允许源码在上一轮编辑后产生新的 input fingerprint，同时仍能在同一逻辑轮次的接管中复用 receipt。
- durable store 启用时，fenced lease、workspace incarnation 或 command operation 任一缺失/漂移都必须拒绝执行，不得降级到非 durable overload。

这些字符串、namespace、schema 版本和派生规则属于 replay contract；修改必须按第 13 节执行 drain/mixed-version gate。

### 4.5 OutputHash / OutputRef

- `OutputHash = SHA-256(CanonicalJsonV1(verifiedOutputEnvelope))`。
- 主表只存小型、无敏感信息的标量与 hash/ref。
- prompt、LLM raw/parsed response、stdout/stderr、diff、源码、rollback manifest 放加密 payload store。
- `OutputRef` 是不可变引用，如 `sqlpayload://{PayloadId}` 或 versioned object ref。
- 先 durable 写 payload，再写 `Observed`；孤儿 payload 经过 grace period 后 GC。
- `VerificationHash/VerificationRef` 单独保存验证证据，不能用“动作返回成功”替代验证。

---

## 5. SQL Server DDL 草案

> 以下是下一阶段 schema 草案，本任务不执行。状态值必须在 C# 协议枚举中固定，禁止依赖枚举声明顺序。

```sql
/* RunAttempt: 0 Running, 1 Succeeded, 2 Failed, 3 ManualRecovery, 4 Cancelled */
/* Node:       0 Prepared, 1 Running, 2 Verified, 3 Failed, 4 ManualRecovery, 5 Cancelled */
/* Operation:  0 Prepared, 1 Dispatched, 2 Observed, 3 Verified, 4 Failed, 5 ManualRecovery */
/* ReplayClass: 0 Never, 1 VerifyThenRetry, 2 ReplaySafe */

CREATE TABLE agent.AgentRunAttempts
(
    RunAttemptId uniqueidentifier NOT NULL,
    JobId uniqueidentifier NOT NULL,
    AttemptNo int NOT NULL,
    RunId uniqueidentifier NOT NULL,
    JournalMode tinyint NOT NULL CONSTRAINT DF_AgentRunAttempts_JournalMode DEFAULT (1),
    Status tinyint NOT NULL,
    OrchestratorVersion nvarchar(64) NOT NULL,
    MinimumWorkerVersion nvarchar(64) NOT NULL,
    WorkerVersion nvarchar(64) NOT NULL,
    JournalSchemaVersion smallint NOT NULL,
    LeaseOwner nvarchar(200) NULL,
    LeaseExpiresAt datetimeoffset(7) NULL,
    FencingToken bigint NOT NULL,
    StartedAt datetimeoffset(7) NOT NULL,
    UpdatedAt datetimeoffset(7) NOT NULL,
    CompletedAt datetimeoffset(7) NULL,
    RowVersion rowversion NOT NULL,
    CONSTRAINT PK_AgentRunAttempts PRIMARY KEY (RunAttemptId),
    CONSTRAINT FK_AgentRunAttempts_AgentJobs FOREIGN KEY (JobId) REFERENCES agent.AgentJobs(JobId),
    CONSTRAINT UQ_AgentRunAttempts_JobAttempt UNIQUE (JobId, AttemptNo),
    CONSTRAINT UQ_AgentRunAttempts_JobRun UNIQUE (JobId, RunId),
    CONSTRAINT CK_AgentRunAttempts_AttemptNo CHECK (AttemptNo > 0),
    CONSTRAINT CK_AgentRunAttempts_Status CHECK (Status BETWEEN 0 AND 4),
    CONSTRAINT CK_AgentRunAttempts_Fencing CHECK (FencingToken >= 0),
    CONSTRAINT CK_AgentRunAttempts_LeasePair CHECK
    (
        (LeaseOwner IS NULL AND LeaseExpiresAt IS NULL) OR
        (LeaseOwner IS NOT NULL AND LeaseExpiresAt IS NOT NULL)
    )
);

CREATE INDEX IX_AgentRunAttempts_JobStatus
    ON agent.AgentRunAttempts(JobId, Status, AttemptNo DESC);

CREATE TABLE agent.AgentNodeExecutions
(
    NodeExecutionId uniqueidentifier NOT NULL,
    RunAttemptId uniqueidentifier NOT NULL,
    ParentNodeExecutionId uniqueidentifier NULL,
    NodeKey nvarchar(1024) NOT NULL,
    NodeKeyHash char(64) NOT NULL,
    NodeType nvarchar(100) NOT NULL,
    NodeAttemptNo int NOT NULL CONSTRAINT DF_AgentNodeExecutions_NodeAttempt DEFAULT (1),
    Status tinyint NOT NULL,
    InputHash char(64) NOT NULL,
    InputRef nvarchar(1024) NULL,
    OutputHash char(64) NULL,
    OutputRef nvarchar(1024) NULL,
    DecisionKind nvarchar(100) NULL,
    HandlerVersion nvarchar(64) NOT NULL,
    SchemaVersion smallint NOT NULL,
    LastFencingToken bigint NOT NULL,
    PreparedAt datetimeoffset(7) NOT NULL,
    StartedAt datetimeoffset(7) NULL,
    VerifiedAt datetimeoffset(7) NULL,
    FailedAt datetimeoffset(7) NULL,
    RowVersion rowversion NOT NULL,
    CONSTRAINT PK_AgentNodeExecutions PRIMARY KEY (NodeExecutionId),
    CONSTRAINT FK_AgentNodeExecutions_RunAttempt FOREIGN KEY (RunAttemptId) REFERENCES agent.AgentRunAttempts(RunAttemptId),
    CONSTRAINT FK_AgentNodeExecutions_Parent FOREIGN KEY (ParentNodeExecutionId) REFERENCES agent.AgentNodeExecutions(NodeExecutionId),
    CONSTRAINT UQ_AgentNodeExecutions_KeyHash UNIQUE (RunAttemptId, NodeKeyHash),
    CONSTRAINT CK_AgentNodeExecutions_Status CHECK (Status BETWEEN 0 AND 5),
    CONSTRAINT CK_AgentNodeExecutions_Attempt CHECK (NodeAttemptNo > 0),
    CONSTRAINT CK_AgentNodeExecutions_Output CHECK (Status <> 2 OR OutputHash IS NOT NULL)
);

CREATE INDEX IX_AgentNodeExecutions_Resume
    ON agent.AgentNodeExecutions(RunAttemptId, Status, PreparedAt)
    INCLUDE (NodeKeyHash, NodeType, OutputHash, OutputRef);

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
    DispatchCount int NOT NULL CONSTRAINT DF_AgentActionOperations_DispatchCount DEFAULT (0),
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
    LastLeaseOwner nvarchar(200) NOT NULL,
    LastFencingToken bigint NOT NULL,
    PreparedAt datetimeoffset(7) NOT NULL,
    DispatchedAt datetimeoffset(7) NULL,
    ObservedAt datetimeoffset(7) NULL,
    VerifiedAt datetimeoffset(7) NULL,
    FailedAt datetimeoffset(7) NULL,
    RowVersion rowversion NOT NULL,
    CONSTRAINT PK_AgentActionOperations PRIMARY KEY (OperationId),
    CONSTRAINT FK_AgentActionOperations_NodeExecution FOREIGN KEY (NodeExecutionId) REFERENCES agent.AgentNodeExecutions(NodeExecutionId),
    CONSTRAINT UQ_AgentActionOperations_ActionKey UNIQUE (NodeExecutionId, ActionKeyHash),
    CONSTRAINT CK_AgentActionOperations_Status CHECK (Status BETWEEN 0 AND 5),
    CONSTRAINT CK_AgentActionOperations_ReplayClass CHECK (ReplayClass BETWEEN 0 AND 2),
    CONSTRAINT CK_AgentActionOperations_DispatchCount CHECK (DispatchCount >= 0),
    CONSTRAINT CK_AgentActionOperations_VerifiedOutput CHECK
    (
        Status <> 3 OR (OutputHash IS NOT NULL AND VerificationHash IS NOT NULL)
    )
);

CREATE INDEX IX_AgentActionOperations_Resume
    ON agent.AgentActionOperations(Status, DispatchedAt, PreparedAt)
    INCLUDE (NodeExecutionId, ActionType, ReplayClass, InputHash, ExternalIdentity, LastFencingToken);

/* append-only observation；runtime role 禁止 UPDATE/DELETE。 */
CREATE TABLE agent.AgentActionObservations
(
    ObservationId bigint IDENTITY(1,1) NOT NULL,
    OperationId uniqueidentifier NOT NULL,
    DispatchNo int NOT NULL,
    ObservationKind nvarchar(64) NOT NULL,
    ObservationHash char(64) NOT NULL,
    ObservationRef nvarchar(1024) NULL,
    ExternalRequestId nvarchar(512) NULL,
    ExitCode int NULL,
    IsTerminal bit NOT NULL,
    ObservedAt datetimeoffset(7) NOT NULL,
    WorkerVersion nvarchar(64) NOT NULL,
    FencingToken bigint NOT NULL,
    CONSTRAINT PK_AgentActionObservations PRIMARY KEY (ObservationId),
    CONSTRAINT FK_AgentActionObservations_Operation FOREIGN KEY (OperationId) REFERENCES agent.AgentActionOperations(OperationId),
    CONSTRAINT UQ_AgentActionObservations_Dedup UNIQUE (OperationId, DispatchNo, ObservationKind, ObservationHash),
    CONSTRAINT CK_AgentActionObservations_DispatchNo CHECK (DispatchNo > 0)
);

/* append-only 状态/审计事件。 */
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
    ToStatus tinyint NULL,
    PublicSummary nvarchar(1000) NULL,
    PayloadHash char(64) NULL,
    PayloadRef nvarchar(1024) NULL,
    WorkerId nvarchar(200) NOT NULL,
    WorkerVersion nvarchar(64) NOT NULL,
    FencingToken bigint NOT NULL,
    CreatedAt datetimeoffset(7) NOT NULL CONSTRAINT DF_AgentActionOperationEvents_CreatedAt DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_AgentActionOperationEvents PRIMARY KEY (JournalEventId),
    CONSTRAINT FK_AgentActionOperationEvents_Operation FOREIGN KEY (OperationId) REFERENCES agent.AgentActionOperations(OperationId),
    CONSTRAINT UQ_AgentActionOperationEvents_OperationSequence UNIQUE (OperationId, OperationSequence)
);

CREATE INDEX IX_AgentActionOperationEvents_JobResume
    ON agent.AgentActionOperationEvents(JobId, JournalEventId)
    INCLUDE (OperationId, EventType, ToStatus, CreatedAt);

/* 敏感 payload；也可以只存 versioned object storage ref。 */
CREATE TABLE agent.AgentJournalPayloads
(
    PayloadId uniqueidentifier NOT NULL,
    PayloadKind nvarchar(64) NOT NULL,
    ContentHash char(64) NOT NULL,
    ContentLength bigint NOT NULL,
    Compression nvarchar(32) NULL,
    EncryptionKeyId nvarchar(256) NULL,
    Ciphertext varbinary(max) NULL,
    StorageRef nvarchar(2048) NULL,
    RetainUntil datetimeoffset(7) NULL,
    CreatedAt datetimeoffset(7) NOT NULL,
    PurgedAt datetimeoffset(7) NULL,
    CONSTRAINT PK_AgentJournalPayloads PRIMARY KEY (PayloadId),
    CONSTRAINT CK_AgentJournalPayloads_Location CHECK
    (
        (Ciphertext IS NOT NULL AND StorageRef IS NULL) OR
        (Ciphertext IS NULL AND StorageRef IS NOT NULL) OR
        (PurgedAt IS NOT NULL AND Ciphertext IS NULL)
    ),
    CONSTRAINT CK_AgentJournalPayloads_Length CHECK (ContentLength >= 0)
);

/* P0 只在同 Operation 内 takeover reuse，不跨 Job 共享 prompt/response。 */
CREATE TABLE agent.AgentLlmResponseCache
(
    OperationId uniqueidentifier NOT NULL,
    CacheStatus tinyint NOT NULL, /* 0 Reserved, 1 Dispatched, 2 RawObserved, 3 Verified, 4 Indeterminate, 5 Failed */
    RequestHash char(64) NOT NULL,
    RouteFingerprint char(64) NOT NULL,
    ModelId nvarchar(256) NOT NULL,
    ProviderName nvarchar(128) NOT NULL,
    ProviderIdempotencyKey nvarchar(256) NULL,
    ProviderRequestId nvarchar(512) NULL,
    RawResponseHash char(64) NULL,
    RawResponseRef nvarchar(1024) NULL,
    ParsedOutputHash char(64) NULL,
    ParsedOutputRef nvarchar(1024) NULL,
    UsageRef nvarchar(1024) NULL,
    DispatchCount int NOT NULL,
    HandlerVersion nvarchar(64) NOT NULL,
    ResponseSchemaVersion smallint NOT NULL,
    CreatedAt datetimeoffset(7) NOT NULL,
    UpdatedAt datetimeoffset(7) NOT NULL,
    VerifiedAt datetimeoffset(7) NULL,
    RowVersion rowversion NOT NULL,
    CONSTRAINT PK_AgentLlmResponseCache PRIMARY KEY (OperationId),
    CONSTRAINT FK_AgentLlmResponseCache_Operation FOREIGN KEY (OperationId) REFERENCES agent.AgentActionOperations(OperationId),
    CONSTRAINT CK_AgentLlmResponseCache_Status CHECK (CacheStatus BETWEEN 0 AND 5),
    CONSTRAINT CK_AgentLlmResponseCache_Dispatch CHECK (DispatchCount >= 0),
    CONSTRAINT CK_AgentLlmResponseCache_Verified CHECK
    (
        CacheStatus <> 3 OR (RawResponseHash IS NOT NULL AND ParsedOutputHash IS NOT NULL)
    )
);

/* journal event 到公共 AgentJobEvent/SSE 的事务 outbox。 */
CREATE TABLE agent.AgentJournalOutbox
(
    OutboxId bigint IDENTITY(1,1) NOT NULL,
    JournalEventId bigint NOT NULL,
    JobId uniqueidentifier NOT NULL,
    PublicEventType nvarchar(100) NOT NULL,
    PublicPayload nvarchar(max) NOT NULL,
    ProjectedSequence bigint NULL,
    CreatedAt datetimeoffset(7) NOT NULL,
    ProjectedAt datetimeoffset(7) NULL,
    RowVersion rowversion NOT NULL,
    CONSTRAINT PK_AgentJournalOutbox PRIMARY KEY (OutboxId),
    CONSTRAINT FK_AgentJournalOutbox_JournalEvent FOREIGN KEY (JournalEventId) REFERENCES agent.AgentActionOperationEvents(JournalEventId),
    CONSTRAINT UQ_AgentJournalOutbox_JournalEvent UNIQUE (JournalEventId)
);

CREATE INDEX IX_AgentJournalOutbox_Pending
    ON agent.AgentJournalOutbox(ProjectedAt, OutboxId)
    INCLUDE (JobId, JournalEventId);

/* 新旧公共事件最终都通过此 cursor 分配 sequence。 */
CREATE TABLE agent.AgentJobEventSequences
(
    JobId uniqueidentifier NOT NULL,
    LastSequence bigint NOT NULL,
    RowVersion rowversion NOT NULL,
    CONSTRAINT PK_AgentJobEventSequences PRIMARY KEY (JobId),
    CONSTRAINT FK_AgentJobEventSequences_Job FOREIGN KEY (JobId) REFERENCES agent.AgentJobs(JobId),
    CONSTRAINT CK_AgentJobEventSequences_NonNegative CHECK (LastSequence >= 0)
);
```

### 5.1 索引、权限和碰撞处理

- SQL Server 索引 key 不直接使用 `nvarchar(1024)`，唯一键使用 `NodeKeyHash`/`ActionKeyHash`。
- 插入或读取后必须比较完整 key；SHA-256 碰撞作为 fatal integrity error。
- 所有 hash 为 64 位小写十六进制，并在应用层验证。
- runtime 对 event/observation 表只授予 `SELECT, INSERT`；current 表最好通过存储过程收窄 `UPDATE` 权限。

### 5.2 代表性 fenced 状态转移

每次转移同时校验 operation 当前状态、`AgentJobs` 当前 lease/fencing/database time、真实 entity→RunAttempt→Job 归属、`RunAttempt.Status=Running`、handler/schema compatibility，可选 rowversion。父运行终态后，任何 child prepare/transition/event append 都必须返回无授权结果；新的合法 Job fence 也不能重新打开历史 operation。

```sql
DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();

UPDATE o WITH (UPDLOCK, ROWLOCK)
SET Status = 1,
    DispatchCount = DispatchCount + 1,
    DispatchedAt = @Now,
    LastLeaseOwner = @LeaseOwner,
    LastFencingToken = @FencingToken
FROM agent.AgentActionOperations o
JOIN agent.AgentNodeExecutions n ON n.NodeExecutionId = o.NodeExecutionId
JOIN agent.AgentRunAttempts r ON r.RunAttemptId = n.RunAttemptId
JOIN agent.AgentJobs j ON j.JobId = r.JobId
WHERE o.OperationId = @OperationId
  AND o.Status = 0
  AND j.LeaseOwner = @LeaseOwner
  AND j.FencingToken = @FencingToken
  AND j.LeaseExpiresAt > @Now
  AND r.JournalSchemaVersion BETWEEN @MinReadableSchema AND @MaxReadableSchema;

IF @@ROWCOUNT <> 1
    THROW 51100, 'Operation transition rejected by state or fencing.', 1;

/* 同一事务 INSERT AgentActionOperationEvents 与 AgentJournalOutbox。 */
```

`Observed -> Verified` 还必须检查 output 和 verification hash/ref 已存在。Node 只有全部必需 action `Verified` 后才能提交 output checkpoint。

---

## 6. Prepared → Dispatched → Observed → Verified / Failed / ManualRecovery

```mermaid
stateDiagram-v2
    [*] --> Prepared
    Prepared --> Dispatched: durable dispatch authorization
    Prepared --> Failed: known pre-dispatch failure
    Prepared --> ManualRecovery: invariant/version conflict
    Dispatched --> Observed: durable observation captured
    Dispatched --> Failed: externally confirmed terminal failure
    Dispatched --> ManualRecovery: indeterminate and unsafe to retry
    Observed --> Verified: verifier accepted evidence
    Observed --> Failed: verifier proves failure/conflict
    Observed --> ManualRecovery: insufficient/conflicting evidence
    Verified --> [*]
    Failed --> [*]
    ManualRecovery --> [*]
```

- **Prepared**：WAL 已存在，语义输入和 verify contract 已冻结。
- **Dispatched**：数据库已授权一次 dispatch；不是外部系统一定收到的证明。
- **Observed**：原始返回、外部状态或可重建证据已 durable 保存，尚不能供下游使用。
- **Verified**：独立 verifier 确认输入前置条件、结果及后置条件。
- **Failed**：已知终态失败，不表示“可以随便重试”。
- **ManualRecovery**：结果不确定、环境冲突或版本不兼容，自动调度停止。

建议 `FailureClass`：`PreDispatch`、`RetryableKnown`、`Permanent`、`Conflict`、`Indeterminate`、`LeaseLost`、`VersionMismatch`。建议 `RetryDisposition`：`None`、`RetryNewNodeAttempt`、`RetryNewActionAttempt`、`ManualRecovery`。失败后的 retry 创建显式新逻辑 attempt，不把 terminal operation 改回 Prepared。

### 6.1 takeover 算法

```text
1. 通过现有 AgentJobs lease claim 获得 LeaseOwner/FencingToken。
2. fenced attach：找到 Job 当前非终态 RunAttempt；没有才创建；接管只更新 lease/WorkerVersion，不改 RunAttemptId/RunId。
3. 读取 NodeExecution，找到首个非 Verified Node。
4. 处理 Node 内 action：
   Verified       => 直接复用 OutputRef。
   Observed       => 只运行 verifier，不重新 dispatch。
   Dispatched     => query/inspect/content-check/reattach，禁止盲重发。
   Prepared       => 当前 fence 下转 Dispatched，再调用。
   Failed         => 按 RetryDisposition 创建显式新 attempt 或结束 Node。
   ManualRecovery => 停止自动执行。
5. 所有 action Verified 后，事务提交 Node output + event/outbox。
6. 下游只从 Verified Node output 恢复控制流。
```

### 6.2 dispatch gap

`Dispatched` 提交后、外部调用前崩溃，与“外部已接受但本地未记录”都可能表现为 `Dispatched`。增加 `DispatchStarted` 状态也不能消除双写间隙。只有以下手段可收敛：外部原生 idempotency key、稳定 external identity 可查询、动作可验证且安全重放，或者 `ManualRecovery`。

---

## 7. 每种副作用的 verify-before-retry

| ActionType | Prepared 的关键输入 | `Dispatched` 接管时先验证 | 自动重试条件 | 无法验证时 | 保证级别 |
|---|---|---|---|---|---|
| `llm.complete` | prompt/schema hash、pinned model/route、参数、provider idempotency key、handler version | 查 LLM cache；若 provider 支持则按 request ID 查询 | `Prepared`；或 provider 明确请求不存在；或原生幂等键可靠复用 | **P0 默认 ManualRecovery** | cache winner/复用是 exactly-once durable decision；provider 请求/计费不是 |
| `command.dotnet.restore/build/test/gate` | executable/args、逻辑 cwd identity、workspace incarnation、env hash、timeout、backend/image digest、input tree hash | 优先 inspect 稳定 container；当前 host 检查 durable observation、workspace incarnation 和输入是否变化 | restore/build 仅在固定 allowlist、`ReplayClass=VerifyThenRetry` 且合同完全相同时；test/gate 为 `Never` | test/gate unknown dispatch 进入 ManualRecovery；其他不安全情况显式新 attempt | at-least-once + result verification；test 不自动二次执行 |
| 任意 `shell` | 完整命令合同和副作用分类 | 查稳定 external identity；不得从“没有本地输出”推断未执行 | handler 明确声明并测试 ReplaySafe | ManualRecovery | 默认不可自动 retry |
| file create | path、`before=missing`、after hash | 不存在=未完成；存在且 hash=after=已成功；其他=冲突 | 目标不存在且目录/marker 合法 | ManualRecovery | at-least-once + content verification |
| file update | path、before hash、after hash | 当前=after 已成功；当前=before 未执行；其他并发修改 | 仅当前=before | ManualRecovery | at-least-once + content verification |
| file delete | path、before hash、`after=missing` | 不存在已成功；当前=before 未执行；其他冲突 | 仅当前=before | ManualRecovery | at-least-once + absence verification |
| multi-file patch | 有序 per-file operation | 每文件独立验证，不把部分成功当整体成功 | 只补仍处 before 状态的文件 | 任一冲突则父 Node ManualRecovery；rollback manifest 必须 durable | 每文件 at-least-once；父 Node completion decision exactly once |
| Git commit | repo identity、expected base、paths、expected tree、message hash、OperationId trailer | 在 HEAD/可达历史查 trailer，并验证 tree；再检查 base/index/worktree | trailer 不存在且全部冻结前置条件满足 | staged/history 不明确则 ManualRecovery | at-least-once + repository verification |
| cherry-pick | source commit、target base/tree、expected target tree | 查 target history/ancestor/tree，复用现有审批 tree SHA 思路 | 明确未应用且 repo clean/base 匹配 | 冲突状态不明则 abort 或 ManualRecovery | at-least-once + repository verification |
| workspace create | stable RunId、source/base、path、branch、marker | path 已存在且 marker/branch/base/OperationId 全匹配则成功 | 目标完全不存在 | 不匹配 ManualRecovery | at-least-once + ownership verification |
| workspace delete | marker、允许删除根、branch/worktree/container identity | 全不存在则成功；部分存在继续清理 | 只清理 marker 证明归本 operation 所有的资源 | registry/磁盘冲突或路径越界 ManualRecovery | at-least-once + absence verification |
| memory append | entry semantic hash、OperationId | 按 OperationId/唯一键查询 | store 支持唯一 OperationId | 当前接口不支持时保留 legacy 或 ManualRecovery | 有唯一键才可 exactly-once append |

### 7.1 命令 verifier 不只看 exit code

verified output 至少包含：

```json
{
  "exitCode": 0,
  "timedOut": false,
  "cancelled": false,
  "stdoutHash": "...",
  "stderrHash": "...",
  "backend": "host|docker",
  "commandInputHash": "...",
  "workspaceTreeHashBefore": "...",
  "workspaceTreeHashAfter": "...",
  "testDiscoverySummary": {},
  "qualityGateSummary": {}
}
```

P0 的 `dotnet test` 仍执行当前 `DotnetTool.EnsureTestsWereDiscovered` 等语义校验；exit code 0 不能跳过测试发现约束。当前 test replay class 为 `Never`：若 operation 停在未知 `Dispatched`，即使重建出了新的物理候选目录也不得重新执行，必须进入 `ManualRecovery`。restore/build 只有在逻辑 working-directory identity、workspace incarnation、command/environment/input fingerprint 全部相同时才允许 verify-then-retry。

### 7.2 Git 与 workspace verifier

commit message 建议追加：

```text
Coding-Agent-Operation: <OperationId>
Coding-Agent-Input: <InputHash>
```

必须同时匹配 trailer 和 expected tree；仅找到 trailer 但 tree 不同是 integrity failure。

workspace 根写系统管理 marker `.coding-agent-workspace.json`，当前绑定 `schemaVersion/runId/runAttemptId/workspaceId/generation/canonicalRoot/sourceIdentity/kind/projectRelativePath/repositoryIdentity/temporaryBranch/baseHead/sourceBranch`。删除前必须匹配 marker，且解析后的绝对路径仍在配置 `WorkspaceRoot` 下；否则拒绝递归删除。该名称是仓库根保留名：安全预检同时检查工作树与 HEAD，Git status/diff/changed-file discovery 用 top-level exclude pathspec 排除 marker，commit path normalization 也拒绝显式提交 marker。

Git worktree 创建恢复只关闭一个明确窗口：checkpoint 为 `Creating`、目标目录存在且 marker 不存在。接管方必须从原仓库 `git worktree list --porcelain -z` 解析出 exact path、`refs/heads/{TemporaryBranch}` 和 `BaseHeadSha`，再核对 worktree top-level/symbolic ref/HEAD、原仓库 branch ref、clean status 和 project path；证明成立后才原子写 marker 并转 `Active`。unknown field、重复字段、独立 clone、detached/bare/prunable、HEAD/ref 漂移或 dirty tree 都 fail closed 为 `git-worktree-creation-unverified`。这不是 Git commit/cherry-pick/cleanup 的 physical exactly-once，也不是整条 run 任意点恢复。

---

## 8. LLM response cache：防止接管后重复计费和不同输出

### 8.1 logical operation 与 provider attempt 分层

1. **logical LLM operation**：由 NodeKey/ActionKey/InputHash 决定，只有一个 durable winner。
2. **provider dispatch attempt**：超时、JSON correction、structured-output compatibility fallback、模型切换等物理请求，按 `DispatchNo` 写 event/observation。

当前 `SemanticKernelJsonClient.CompleteAsync<T>` 的 retry 会改变 correction prompt、excluded models 和模型。如果不持久化 dispatch plan，接管会重新路由并可能得到不同输出。因此：

- 第一次 `Prepared` 保存完整 `LlmDispatchPlanV1`；
- 每个 attempt 保存 request hash、model、原因、provider request ID、开始/结束状态；
- 接管从下一未完成的持久化 attempt 继续，不能重新计算路由；
- route/handler/schema 变化必须触发 determinism violation 或显式新 Node attempt。
- 当前 durable handler 为 `semantic-kernel-json/v10`；`MaxOperationDispatches = JsonRetryCount + 1` 在客户端构造时冻结并进入 input hash。operation input 绑定 `openai-endpoint/v2` 与 `openai-transport/v8`；transport identity 覆盖 canonical proxy/direct、single explicit CONNECT、no ambient retry/proxy/redirect/cookies/credentials/decompression、连接生命周期、request/response 各 16 MiB hard limit、process-shared 64 MiB request-buffer budget（64 waiter、5 秒 weighted FIFO、fail-fast transient-allocation-accounted growth、retained-until-content-disposal lease）以及 process-shared 64 MiB response-buffer budget（64 waiter、5 秒 strict FIFO、每个响应完整预留 16 MiB、正常 retained-until-content-disposal、读取失败立即释放）。两侧 64 MiB 都只是保守 reservation，不约束 Prompt、SDK object、其他 response object、GC/数组元数据、RSS 或 cgroup。request-body 超限写入 `local_request_body_limit` / `request_body_too_large`；网络前 request queue-full/capacity-timeout/capacity-growth 写入 `local_request_buffer_admission` / `request_buffer_unavailable`；provider headers 后 response queue-full/capacity-timeout 写入 `local_response_buffer_admission` / `response_buffer_unavailable`；response-body 超限写入 `local_response_body_limit` / `raw_response_too_large`；provider 返回完整内容但包含 malformed UTF-16 时写入 `local_response_encoding` / `raw_response_malformed_utf16`，不持久化 raw payload/hash，并使用已提取的 provider usage 完成结算。provider headers 后的 response-buffer/body 拒绝不能据此断言 provider 未执行或未计费；encoding 拒绝明确发生在响应及 usage 已返回之后。上述 definitive checkpoint 成功后都不自动重发且不进入 ManualRecovery；checkpoint 失败仍升级 unknown dispatch。v10 rollout 必须冻结提交、Worker=0、处置全部非终态 v9 LLM operation；禁止 v9/v10 混跑、relabel row 或把 v7 transport input 伪 backfill 为 v8。
- durable replay identity 不是只有 handler：每条 operation 还冻结 `ResponseContractId`、`ResponseContractVersion`、`ParserVersion` 与 `ValidatorVersion`。production manifest v2 对 `task-plan`、`code-patch`、`developer-action`、`patch-judge-decision`、`review-result` 五类响应执行六元组 exact match；历史 row 不得被 relabel 成新 parser/validator。
- `strict-json-single-object/v1` 固定只接受一个根对象，拒绝 duplicate/unknown/case-variant property、非 canonical enum、comment、trailing comma、Markdown/prose envelope、nullable/required-constructor 违规，并把文档与 serializer 最大深度固定为 `64`。任何语义变化都需要新 parser identity，而不是在 v1 名称下静默改变。
- `Prepared`、`Dispatched`、`RawObserved` 与 `Verified` 都是 replay-sensitive 状态。`Verified` cache hit 会重新反序列化 durable canonical response并复算 canonical bytes/hash，所以不能因 provider 已调用完成就忽略 response/parser compatibility。
- handler/response/parser/validator rollout 必须冻结入口、停止新 claim、由旧 Worker drain 或用受 fencing 保护的审批流程隔离，再运行 manifest/report schema v2 preflight并一次性部署单一版本；不得直接 UPDATE durable identity columns。

### 8.2 正常路径

```text
A. 插入 ActionOperation(Prepared) + LlmCache(Reserved)，OperationId 唯一。
B. 冻结 model/endpoint/parameters/response schema/correction policy。
C. fenced transaction: Prepared -> Dispatched，Cache -> Dispatched，DispatchCount++。
D. provider 支持时发送 OperationId 作为 idempotency key。
E. 收到响应后先把 raw response 加密写 payload store。
F. transaction: 插 observation，Operation -> Observed，Cache -> RawObserved。
G. 从 durable raw response 解析、schema validate、业务 validate。
H. transaction: 写 parsed payload/hash，Operation/Cache -> Verified，写 event/outbox。
I. Node 只读取 cache 的 verified parsed output。
```

### 8.3 接管决策

| cache/operation 状态 | 行为 |
|---|---|
| `Verified` | 直接返回 `ParsedOutputRef`；不扣新 LLM budget，不调用 provider |
| `RawObserved` / `Observed` | 从 raw payload 重新解析和验证；不调用 provider |
| `Reserved` / `Prepared` | 当前 fence 下授权第一次 dispatch |
| `Dispatched` 且可按 request ID 查询 | 查询 provider，取回完成结果后写 observation |
| `Dispatched` 且 provider 有可靠幂等键 | 可按相同 key 查询/重提交，保证级别以 provider 合同为准 |
| `Dispatched` 且无查询/幂等能力 | **P0 进入 ManualRecovery，禁止自动重发** |
| `Indeterminate` | 运维选择等待/查询、接受已记录结果，或创建显式 recovery attempt |

该默认策略能阻止接管自动产生第二笔费用和第二个下游输出，但不能判断原未知请求是否已计费。若运维选择重派，必须记录 `duplicateBillingPossible=true` 并创建新逻辑 attempt；第一个已提交的 verified winner 不得被晚到响应覆盖。

### 8.4 防止不同输出

1. `OperationId` 与 cache reservation 唯一。
2. 模型、endpoint、参数在 Prepared 冻结，接管禁止重新路由。
3. raw response 先 durable；解析器升级从同一 raw response 重放验证。
4. 条件 update 选择唯一 winner；晚到响应只追加 `late_response` observation。
5. 下游只读取 `Verified ParsedOutputHash`，不能直接使用 HTTP 内存返回值。
6. LLM budget 基于 durable dispatch attempt，Worker 重启不能归零。
7. P0 只在同一 `OperationId` 内复用，不跨 Job/租户共享 prompt cache，避免信息侧信道和版本误命中。

---

## 9. lease、fencing、Worker version、schema version

### 9.1 单一租约真相源

- `agent.AgentJobs` 的现有 lease 是唯一 claim authority。
- `AgentRunAttempts.LeaseOwner/FencingToken` 只是当前 claim 的审计快照，不独立续租。
- 每次 operation/node transition join/check `AgentJobs` 的当前 lease 与数据库时间。
- heartbeat 失败后保留当前本地 cancellation；即使外部调用忽略取消，后续 journal 写也会被 fence 拒绝。

### 9.2 claim/takeover attach

`TryClaimNextAsync` 成功后、开始编排前：

```text
- 活动 RunAttempt 不存在：创建 AttemptNo=1 与稳定 RunId。
- 活动 RunAttempt 存在：更新 WorkerVersion/lease snapshot，不改 ID。
- RunAttempt 为 ManualRecovery 或 worker 不兼容：停止，不运行。
```

不能再在 `AgentOrchestrator.RunAsync` 内无条件 `Guid.NewGuid()` 作为恢复身份。

### 9.3 版本含义与 mixed-version 规则

- `JournalSchemaVersion`：journal envelope/数据库语义协议版本。
- `HandlerVersion`：canonicalization、dispatch、verifier 合同，如 `llm.complete/v1`、`command.dotnet/v1`。
- `OrchestratorVersion`：NodeKey/control-flow 定义版本。
- `WorkerVersion`：部署 build，用于兼容判断和审计，不进入 OperationId。
- `MinimumWorkerVersion`：允许 claim 此 RunAttempt 的最低 worker line。

规则：

1. Worker 只 claim 自己能读取 schema、执行 handler、理解 orchestrator graph 的 RunAttempt。
2. 版本变化影响语义时必须进入 InputHash；同 NodeKey hash 不同即 determinism violation。
3. 新 Worker 可读取旧 verified output；只有显式 upgrader 才能验证旧 Observed。
4. 旧 Worker 不得 claim journal Job。启用前通过 feature flag + deployment drain 让旧 Worker 下线。
5. 在途 RunAttempt 固定 compatibility set，新 Job 才切到新版本，采用类似 Temporal worker versioning 的做法。

---

## 10. append-only journal 与现有 AgentJobEvent/SSE 对齐

### 10.1 职责分层

- `AgentActionOperationEvents` / `AgentActionObservations`：恢复与审计真相源，不裁剪、不原地修改。
- `AgentJobEvents`：公共进度/SSE 投影，可脱敏和归档，不参与 action 恢复判断。

当前 `AgentJobManager.TrimEvents` 会删除内存旧事件，因此 `ManagedJob.Events` 绝不能承担 journal 语义。

### 10.2 同事务写入

每次 operation transition 在一个 SQL transaction 中：

1. 条件更新 `AgentActionOperations` current row；
2. 插入 `AgentActionOperationEvents`；
3. 必要时插入 `AgentActionObservations`；
4. 插入唯一 `AgentJournalOutbox` 公共投影。

这能保证 journal + outbox durable recording exactly once。outbox 到 `AgentJobEvents` 的投影可以重试。

### 10.3 统一公共事件 Sequence

当前代码执行 `++AgentRunJob.LastEventSequence`，SQL 再按 `MAX(Sequence)` 插入，不能与独立 journal writer 并发共存。必须：

1. 建 `AgentJobEventSequences`，初始化为每个 Job 的 `MAX(AgentJobEvents.Sequence)`。
2. 新增统一 `AppendPublicEventAsync`：同一事务锁 cursor、`LastSequence += 1`、插入 `AgentJobEvents`；outbox projector 还必须在该事务内更新 `ProjectedSequence/ProjectedAt`。
3. `AgentJobManager.AppendProgressAsync` 与 journal outbox projector 都调用该 allocator。
4. `AgentRunJob.LastEventSequence` 降为快照/显示字段，不能再作为分配真相源。
5. mixed-version 阶段保持 `Journal:SseProjectionEnabled=false`；旧 Worker 全下线后再启用，避免 sequence 冲突。

### 10.4 SSE 兼容和投影安全

`AgentJobsController.Events` 的 URL、`after`、`id:`、`event: progress` 可保持不变。journal 投影成现有 `AgentJobEvent/AgentRunProgress`，`EventType` 使用 `operation.prepared/dispatched/observed/verified/manual_recovery`。

公共 payload 只允许 Job/Run/Node/Operation 短 ID、状态、动作类型、时间、脱敏摘要、exit category。禁止 prompt、response、源码、diff、stdout/stderr 全文、绝对路径、环境变量、provider headers/密钥。

SSE 网络仍至少一次。客户端用 `(JobId, Sequence)` 或 `Last-Event-ID/after` 去重续传。

---

## 11. 具体到当前文件/类/方法的分阶段改造清单

> 下列清单同时保留原始设计目标与当前落地状态；“具体改造”不能再被理解为全部尚未实现。

### P0a：journal 基础设施 + LLM cache

| 路径 | 类/方法 | 具体改造 |
|---|---|---|
| `docs/sql-server-schema.sql` | schema migration | expand-only 创建本文表、索引、权限和 cursor 初始化；不先删除/改变现有列 |
| `src/CodingAgent.Domain/Models/AgentJournal.cs`（新增） | status enum、journal records | 固定协议数值；定义 public-safe event 与 manual recovery reason |
| `src/CodingAgent.Application/Abstractions/AgentOperationAbstractions.cs`（新增） | `IAgentOperationJournal`、`IAgentNodeRunner`、`IAgentActionRunner`、`OperationContext` | 暴露 prepare/dispatch/observe/verify/fail/manual API；显式携带 Job/RunAttempt/Node context |
| `src/CodingAgent.Api/Jobs/SqlServerAgentOperationJournal.cs`（新增） | journal repository | 条件状态转移、payload ref、LLM cache、event/observation/outbox；所有 mutation 检查现有 Job lease fence |
| `src/CodingAgent.Api/Jobs/IAgentJobStore.cs` | store contract | 增加 stable RunAttempt attach/load、统一 public event append/cursor；File provider 明确 `SupportsOperationJournal=false` |
| `src/CodingAgent.Api/Jobs/SqlServerAgentJobStore.cs` | `TryClaimNextAsync`、`RenewLeaseAsync`、`SaveLeasedAsync`、`InsertNewEventsAsync`、`LoadEventsAsync`、`ValidateSchemaAsync` | claim 后 attach RunAttempt；event 写迁入统一 sequence allocator；启动校验新 schema；保留 Job snapshot 兼容 |
| `src/CodingAgent.Api/Jobs/AgentJobManager.cs` | `CreateManagedJob`、`ExecuteManagedJobAsync`、`RunDurableWorkerAsync`、`RunLeaseHeartbeatAsync`、`PersistAsync`、`AppendProgressAsync`、`AppendProgressInMemory` | managed context 持有稳定 RunAttemptId/RunId；移除接管时清 Result 并从 run boundary 重放；从 journal resume；公共 sequence 不再由内存自增分配 |
| `src/CodingAgent.Api/Program.cs` | service registration | 注册 SQL journal、payload store、outbox projector、version options；生产 `Journal:Required=true` 时禁止 File Job provider |
| `src/CodingAgent.Infrastructure/DependencyInjection/ServiceCollectionExtensions.cs` | `AddCodingAgent` | 注册 node/action runner；singleton 服务不得保存跨并发请求的可变 operation 状态 |
| `src/CodingAgent.Application/Abstractions/AgentAbstractions.cs` | `PlannerContext`、`DeveloperContext`、`PatchJudgeContext`、`ReviewerContext` | 增加 immutable `OperationScope`/logical position；不要用全局 current operation |
| `src/CodingAgent.Application/Orchestration/AgentOrchestrator.cs` | `RunAsync` | 接收稳定 RunAttempt/RunId；plan 和控制流选择 checkpoint；恢复跳过 Verified Node |
| 同文件 | `ExecuteWorkItemAsync`、`CreateAndSelectPatchAsync`、`GenerateCandidateAsync`、`ValidateAsync` | 生成稳定 NodeKey；candidate 使用稳定 index；review iteration 入 key；先持久化选择/循环决定再进入下游 |
| `src/CodingAgent.Infrastructure/Agents/AgentJsonClient.cs` | `IAgentJsonClient.CompleteAsync<T>` | 增加接受 `LlmOperationContext` 的 overload；旧 overload 仅 legacy mode |
| `src/CodingAgent.Infrastructure/Agents/SemanticKernelJsonClient.cs` | `CompleteAsync<T>`、`DeserializeJsonResponse<T>` | cache-first；冻结 dispatch plan；provider retry 写 dispatch event；raw durable 后再解析；cache hit 不再调用/扣预算 |
| `src/CodingAgent.Infrastructure/Agents/AgentChatCompletionProvider.cs` | `GetAsync` | 产出 route fingerprint；接管使用 pinned route，不重新自主选模 |
| `src/CodingAgent.Infrastructure/Agents/PlannerAgent.cs` | `CreatePlanAsync` | 传 `planning/create-plan` scope |
| `src/CodingAgent.Infrastructure/Agents/DeveloperAgent.cs` | `CreatePatchAsync`、`RunSessionAsync` | P0a journal 所有 LLM completion；round key 含 work item/review attempt/candidate/round |
| `src/CodingAgent.Infrastructure/Agents/PatchJudgeAgent.cs` | `SelectBestAsync` | stable selection Node；选中候选成为 exactly-once durable decision |
| `src/CodingAgent.Infrastructure/Agents/ReviewerAgent.cs` | `ReviewAsync`、`ReviewWithSpecialistAsync` | specialist 入稳定 NodeKey；merge result checkpoint |
| `tests/...` | SQL integration/failpoint tests | 覆盖 stable ID、fencing、cache takeover、late response、mixed-version refusal、outbox dedup |

### P0b：固定 dotnet command journal

| 路径 | 类/方法 | 具体改造 |
|---|---|---|
| `src/CodingAgent.Application/Abstractions/ToolAbstractions.cs` | `IDotnetTool`、`IShellTool`、command contracts | 增加 `CommandOperationContext`、`ReplayClass`、canonical command envelope |
| `src/CodingAgent.Infrastructure/Tools/DotnetTool.cs` | `RestoreAsync`、`BuildAsync`、`TestAsync`、`RunConfiguredQualityGatesAsync`、`ExecuteConfiguredOrDefaultAsync` | 每个固定 gate 稳定 ActionKey；cache/observe/verify；保留 test discovery/quality config 验证 |
| `src/CodingAgent.Infrastructure/Tools/ShellTool.cs` | `ExecuteAsync` | 自动恢复调用必须带显式 context；任意 shell 默认 `ReplayClass=Never` |
| `src/CodingAgent.Infrastructure/Execution/ProcessRunner.cs` | `RunAsync` | process start/exit/stdout/stderr 转 observations；每流读取最多 retained cap 的 `8` 倍，超过记录 `output-read-limit-exceeded` 并终止；命令参数在更早边界受 `256/4,096/16,384/33,535` 硬上限；先写 output payload，再 Observed；host unknown 按策略处理 |
| `src/CodingAgent.Infrastructure/Execution/HostCommandExecutionBackend.cs` | `ExecuteAsync` | 标记无 durable reattach；仅 allowlisted replay-safe command 可自动重跑 |
| `src/CodingAgent.Infrastructure/Execution/DockerCommandExecutionBackend.cs` | `ExecuteAsync`、`ReconcileAsync`、`CleanupExternalExecutionAsync`、`CleanupWorkspaceAsync` | 已用 OperationId 派生 deterministic container/cache/result-volume identity，durable path 禁止 `--rm`；ps/inspect核对 exact image/supervisor/labels/mount/environment/network/isolation/log policy，Running有界轮询；Exited/dead只读取 verified capture artifact，逻辑非零 exit保存为 Failed result；capture-supervisor与artifact异常 fail closed；Verified后精确删除 container/result volume，workspace cleanup验证并删除同 instance/workspace orphan volumes。daemon logs只供诊断 | 真实 remote daemon、mTLS、多 Worker、daemon restart/image prune、result-volume权限与 orphan cleanup、rootless/SELinux/AppArmor和Kubernetes takeover仍待零 skip验收 |
| `src/CodingAgent.Infrastructure/Execution/RoutedCommandExecutionBackend.cs` | `ExecuteAsync` | actual backend/image digest 入 InputHash；恢复不得静默从 Docker 切 Host |
| `src/CodingAgent.Application/Orchestration/AgentOrchestrator.cs` | `ValidateAsync`、`ReportCommandAsync` | command Node 读取 Verified result；progress 由 journal/outbox 投影 |

### P1：Developer action/observation + 文件 patch

- `DeveloperAgent.RunSessionAsync`：LLM action 已按稳定 round identity durable；fenced step journal 在 dispatch 前冻结 exact prompt，round 完成后 first-write-wins 保存 action、accepted observation、完整 cursor/budget 与进度计数，并在 takeover 时重建 history。build/test 与 read-only action 不重放，只恢复 accepted observation；`ApplyTextEdits` 继续由通用 `IDurableOperationStore` 的 file receipt 重物化。
- `DeveloperToolExecutor.ApplyEditsAsync/ApplyFileEditsAsync`：每轮 file node + 每文件 relative-path SHA-256 ActionKey 已实现；create/update/delete 使用 `file.result` immutable receipt、before/after byte digest、workspace incarnation 与 `VerifyThenRetry`。Verified operation 可在新的随机物理候选副本中重物化；Dispatched 且 neither-before-nor-after 进入 `ManualRecovery`，Observed/Verified 冲突 fail closed。journal 不保存源码、明文路径或物理 workspace path。
- `DeveloperToolExecutor.OpenAsync/CreatePatchAsync`：logical session 使用 `AgentDeveloperSessionCheckpoints` 冻结 parent workspace incarnation、node key、baseline fingerprint 与 session generation；完成时把 canonical `CodePatch`、schema version 与 SHA-256 作为 first-write-wins artifact 持久化到 `AgentDeveloperSessionResults`，并在同一 fenced SQL Serializable transaction 内转为 `Completed`。Completed reopen 先校验 checkpoint/result coupling、artifact schema/hash、work-item identity 与规范相对路径，随后返回无物理 workspace 的 recovered session；不计算 baseline、不加载 step journal、不调用模型。`Aborted`/`ManualRecovery` 仍 fail closed。physical cleanup custody 与 SQL logical/result lifecycle 刻意分层。
- `PatchApplier.ApplyPatchSetAsync`：正式路径已实现合并逐文件 manifest、comparison-aware v2、全 affected-set preflight、部分 apply/rollback 接管和父 patch completion barrier；legacy `ApplyAsync/RollbackAsync` 仍非 durable，后续应删除、封装或明确限制为兼容路径。
- `FileConversationMemory.AddAsync`、`SqlServerConversationMemory.AddAsync`：允许传 OperationId 并建立唯一写入键。SQL provider 另外使用 `2M/8M/32M` 默认与 `8M/32M/64M` 硬上限的 UTF-8 byte budget；SELECT 顺序为 `DATALENGTH(Payload), Payload`，使用 `SequentialAccess | SingleResult`，在 `GetString` 前先拒绝单项或累计 batch 越界。

### P2：Git、workspace、审批统一

- `GitTool.CommitAsync`：operation trailer + base/tree/index verify。
- `GitTool.CherryPickAsync/AbortCherryPickAsync`：把审批 `DecisionOperationId/DecisionPhase/tree SHA` 粗粒度 journal 迁入统一 action journal。
- `WorkspaceManager.AcquireIsolatedWorkspaceAsync/DeleteWorkspaceAsync`：durable checkpoint/marker、stable RunId/workspace generation、markerless created-worktree verify-before-adopt 已完成；Git cleanup/branch removal 仍需 side-effect receipt 与 takeover verifier。
- `AgentJobManager.SubmitDecisionIntentAsync`、`MarkDecisionExecutionStartedAsync`、`ProcessDecisionAsync`、`ProcessApprovalIntegrationAsync`、`ProcessRejectionAsync`：迁移后保留旧字段只读兼容至少一个发布周期。

---

## 12. Failpoint 矩阵

| 编号 | Failpoint | 重启后可见状态 | 必须行为 | 不变量 |
|---|---|---|---|---|
| F01 | Prepared 事务前崩溃 | 无 operation | 重算相同 ID 并 prepare | I01/I02 |
| F02 | Prepared 后、Dispatched 前 | Prepared | 当前 fence 下 dispatch | I03/I06 |
| F03 | Dispatched 后、外部调用前 | Dispatched | 先 verify，不假定未执行 | I07 |
| F04 | 外部接受后、响应前 | Dispatched | LLM 无查询/幂等则 ManualRecovery；command 按 replay class | I07/I11 |
| F05 | 外部返回后、payload 写前 | Dispatched | 按 external identity 查询；否则同 F04 | I07 |
| F06 | payload 写完、Observed 前 | Dispatched + orphan payload | verify/query；GC 不得立即删除 | I05/I14 |
| F07 | observation 插入后、current row Observed 前 | 事务设计应不可能 | observation/current/event 必须同事务 | I12 |
| F08 | Observed 后、Verified 前 | Observed | 只运行 verifier，不重发 | I05/I07 |
| F09 | action Verified 后、Node checkpoint 前 | action Verified | 复用输出并提交 Node | I08/I09 |
| F10 | Node Verified 后、下游前 | Node Verified | 从 output 恢复控制流 | I04/I09 |
| F11 | lease 在外部调用中失效 | 新 Worker + 旧调用 | 旧写被 fence；新 Worker verify；late response 只追加 | I10/I11 |
| F12 | 新 Worker 已选 winner，旧 LLM 响应返回 | cache Verified | late response 不覆盖 winner | I08 |
| F13 | raw response 已保存，parsed 未保存 | Cache RawObserved | 从同一 raw payload 重解析 | I08 |
| F14 | JSON correction/model switch 后崩溃 | persisted dispatch plan | 从下一持久化 attempt 继续，不重新路由 | I03/I08 |
| F15 | host command 已启动，PID 不可恢复 | Dispatched | 固定验证命令输入未变可重跑；其他 ManualRecovery | I07/I11 |
| F16 | Docker command 退出，observation 未写 | Dispatched + stable container | inspect exit/logs，不新建容器 | I07 |
| F17 | 多文件 patch 在第 N 文件崩溃 | 部分 Verified | 逐文件 hash 验证，只补未完成文件 | I09/I11 |
| F18 | `git commit` 成功后崩溃 | Dispatched | trailer + expected tree 查 commit | I07/I11 |
| F19 | workspace 创建成功后崩溃 | Dispatched | marker/branch/base 匹配则 Verified | I07/I15 |
| F20 | cleanup 删除一半 | Dispatched/Observed | 继续清理自有资源并验证全不存在 | I11/I15 |
| F21 | journal event 提交，SSE 未投影 | outbox pending | projector 按 JournalEventId 唯一重试 | I12/I13 |
| F22 | 公共事件 projection 事务提交前/后崩溃 | 要么 cursor/event/outbox 全部未提交，要么全部已提交 | 三者必须同事务；重试只处理仍 pending 的 outbox | I13 |
| F23 | SSE 发送后客户端断线 | event 已持久化 | after/Last-Event-ID 重取并去重 | I13 |
| F24 | Worker 不支持 handler/schema | 非终态 operation | 不 claim/不 verify，转兼容 Worker 或 ManualRecovery | I16 |
| F25 | 相同 NodeKey 出现不同 InputHash | 已有 Node | determinism violation，停止自动执行 | I01/I03 |

### 12.1 必须持续成立的不变量

- **I01 Stable identity**：同 RunAttempt + NodeKey 只有一个 Node；同 Node + ActionKey 只有一个 action。
- **I02 Deterministic ID**：相同 canonical input 在任何 Worker 生成相同 ID。
- **I03 Immutable input**：Prepared 后 key、InputHash、handler/schema 不可变。
- **I04 Durable control decision**：计划、候选选择、review/loop 分支 Verified 后不得重算覆盖。
- **I05 Durable evidence first**：无 durable observation/output 和 verification evidence 不得 Verified。
- **I06 Dispatch authorization**：外部调用前已有当前 fence 下的 Dispatched。
- **I07 No blind redispatch**：接管 Dispatched/Observed 必须先验证。
- **I08 One LLM winner**：每 logical LLM operation 最多一个 verified parsed output；late response 不覆盖。
- **I09 Verified-only consumption**：下游不得消费未 Verified 输出。
- **I10 Fenced mutation**：current/event/outbox 写检查当前 Job fencing token。
- **I11 Honest semantics**：外部动作只能 at-least-once + verification 或 ManualRecovery。
- **I12 Append-only journal**：event/observation 不更新；修正通过追加 compensating event。
- **I13 SSE is projection**：SSE 可重复/延迟，按 `(JobId, Sequence)` 去重，不作恢复真相源。
- **I14 Sensitive payload isolation**：prompt/code/log 不进 current/event/public payload 主列。
- **I15 Ownership-safe cleanup**：无匹配 marker 或路径越界时绝不递归删除。
- **I16 Version safety**：不兼容 Worker 不执行/验证未知 handler/schema。

---

## 13. 向后兼容、迁移与回滚

### 13.1 Expand/contract 上线

**Expand 1：建表但关闭功能**

- 只新增表、索引、role 权限和 reader，不改变现有 `AgentJobs/AgentJobEvents` 语义。
- feature flags 默认关闭：`Journal:Enabled`、`Journal:LlmEnabled`、`Journal:CommandEnabled`、`Journal:SseProjectionEnabled`；`Journal:ManualRecoveryOnUnknownLlm=true`。

**Expand 2：新 Job opt-in**

- 仅 SQL Server provider 可开启生产 journal。
- 在途 legacy Job 继续旧路径；新 Job 创建 `RunAttempt.JournalMode=1`。
- File provider 保留开发兼容，但 `Journal:Required=true` 时启动失败，避免误当生产 durable store。

**Expand 3：先 LLM，再 command**

- 先启用 central LLM cache；观察 ManualRecovery 率、unknown dispatch、late response、重复计费告警。
- 再启用 allowlisted dotnet command。Developer 候选 restore/build/test 与 Orchestrator validation 必须使用同一 durable command contract，不允许生产路径悄然调用无 context overload。
- journal SSE projection 在统一 sequence allocator 且旧 Worker 全部下线后启用。

**Contract（后续）**

- 至少一个稳定发布周期后，才考虑停用 run-boundary replay 和审批专用 decision journal 字段。
- P0/P1 不删除旧列、旧事件或旧 JSON payload 字段。

### 13.2 旧 Job 与 mixed deployment

- 不为历史完成 Job 伪造 action journal。
- legacy 在途 Job 不自动中途切换，因为缺少稳定 Node/action 输入和已发生副作用证据。
- 可 drain 完成、取消后创建 retry Job，或继续 legacy 到终态。
- claim 查询必须包含 JournalMode/MinimumWorkerVersion compatibility predicate。
- 如果不能保证实例同步升级，宁可让 Job 排队，也不能让旧 Worker 从 run 边界重放 journal Job。
- `command-execution-environment/host/v5|docker/v11`、environment fingerprint schema `2`、`command-execution/docker/v5`、`codingagent-command-capture/v1`、`dotnet-tool-command/v3`、durable command schema `8` + target schema `6`/`command-target-environment/v6` 与 durable command node contract `v5`/schema `5` 是当前 replay contract。Host v5将 `ClearInheritedEnvironment` 与 logical executable name、canonical path/content SHA-256、byte length纳入 fingerprint，Git hardened command以 exact reviewed dictionary作为完整子进程环境。Docker v11在 v10 client-material合同上增加两个 required server pin：daemon leaf DER SHA-256和 leaf public-key SPKI SHA-256；client chain仅信任 configured CA custom roots，要求 `clientAuth` 并禁用下载，缺 intermediate、不可信 issuer、同 subject错 key/signature或多余未参与 verified chain证书均 fail closed。启动 Docker CLI前的有界 TLS probe保留 hostname/SAN，要求 `serverAuth`，以 fixed verification time构建 custom-root chain并 fixed-time同时比较双 pin；任一失败时不得启动 CLI。同 key续签导致 leaf DER变化同样失败。target v6绑定完整 client/server TLS tuple和实际宿主 `git` identity。Docker executable identity验证 path/content/length但不证明 publisher/signature/supply-chain provenance。lifecycle v5定义 instance-scoped container/cache/result-volume name、command hash/capture labels、supervisor与 reconciliation。durable schema `7` + Docker v10 + target schema `5`/v5、durable schema `6` + Docker v9 + target schema `4`/v4以及更早 tuple都是 terminal historical/read-only。升级 descriptor/target/execution/lifecycle/capture，修改 Docker client profile、TLS public material、server双 pin、application/sandbox image、timeout/output、instance/Engine ID、network/resource/log/capture policy前必须冻结提交并 drain Worker到0，确认没有 durable command schema `1`–`7` 的 Prepared/Dispatched/Observed operation在途；旧新 Worker不得混跑。TLS probe与 Docker CLI各自建立连接，当前仍没有把 pin验证和 Docker API请求在同一 TLS连接原子绑定。

### 13.3 回滚

- 软件回滚只能关闭“创建/执行新 journal Job”，不能删除新表或忽略在途 journal Job。
- 回滚前 drain journal Worker，确认无 `Prepared/Dispatched/Observed` operation；否则保留兼容 recovery worker。
- `Dispatched` unknown operation 不能因回滚被标 Failed 或重新发起，必须保留恢复状态。
- schema expand-only；数据库回滚以停用 feature 为主，不做破坏性 downgrade。

---

## 14. 数据保留与敏感信息

### 14.1 建议默认保留期

| 数据 | 建议默认 | 说明 |
|---|---:|---|
| Run/Node/Operation current metadata、hash | 180 天 | 故障分析和幂等证明，按合规调整 |
| operation events/observations metadata | 180 天 | 可归档冷存储 |
| ManualRecovery/安全事件 metadata | 365 天 | 不代表 payload 同期保留 |
| LLM prompt/raw/parsed payload | 30 天或更短 | 高敏感；至少覆盖恢复窗口 |
| command stdout/stderr | 30 天 | 主表长期只保留 hash/exit summary |
| diff/source/rollback manifest | 30 天或 Job 完成后 7 天 | 可按 Git tree 证明缩短 |
| public AgentJobEvents | 30–90 天 | SSE 产品数据，不是 journal 真相源 |
| orphan payload | 24 小时 grace 后 GC | 避免刚写完但未关联的 payload 被过早删 |

### 14.2 安全要求

1. payload 使用 envelope encryption，key ID 与 ciphertext 分离，密钥不进数据库日志。
2. object store 必须 versioned、私有、短期签名访问；`OutputRef` 不携带长期 credential。
3. prompt、response、代码、diff、stdout/stderr、环境变量按 source-code secret 级别处理。
4. 写入前做 token/API key/connection string 常见模式脱敏；脱敏不替代访问控制。
5. 公共 SSE/`PublicSummary` 使用白名单字段，禁止先存全文再黑名单删除。
6. 绝对路径转 workspace-relative；provider headers、Authorization、完整 env 永不写 journal。
7. 人工恢复读取敏感 payload 需要单独权限和审计。
8. 到期可清空 ciphertext/ref 并标 `PurgedAt`；operation/event 可保留 hash 与“payload 已清除”状态。
9. journal 逻辑 append-only；物理 retention 删除由受控离线任务执行，不给 runtime DELETE。

---

## 15. 建议最小可交付切片与当前扩展范围

### 15.1 范围

**P0-MVP 只做：**

1. SQL Server `RunAttempt/NodeExecution/ActionOperation/Event/Observation/Payload/LlmCache/Outbox`。
2. stable RunAttemptId/RunId 与 fenced takeover。
3. 所有通过 `SemanticKernelJsonClient.CompleteAsync<T>` 的 LLM completion：cache-first、pinned route、raw-before-parse、unknown dispatch 默认 ManualRecovery。
4. `DotnetTool` 的 restore/build/test/configured quality gates；只允许这些声明 replay-safe。
5. Verified Node output 恢复；公共 SSE 安全投影作为后半段开关启用。

**P0-MVP 暂不自动恢复：**

- 任意 developer shell；
- legacy `PatchApplier.ApplyAsync/RollbackAsync` 兼容入口（正式 source integration 已改用 durable `ApplyPatchSetAsync`）；
- Git commit/cherry-pick；
- workspace create/delete 完整生命周期；当前仅关闭 Git `worktree add` 成功到 marker 写入之间的特定窗口，cleanup/branch removal 仍未 journal 化；
- project memory append；
- 缺少稳定业务事件 ID 的任意外部 conversation append。

编排器自身的 requirement/plan/development/review/integration/terminal conversation event 已使用基于 `(RunId, semantic event key)` 的稳定 UUIDv5；InMemory/File/SQL provider 对相同 `(ConversationId, EntryId)` 同内容重放返回原记录，内容漂移 fail closed。该能力只解决 append 幂等，不等于整个上游副作用已 journal 化。

上述边界仍预留本文 ID/hash/verify contract。MVP 中若 takeover 落在尚未 journal 化的副作用边界，不能声称整条 run 已可安全续跑；应根据 capability marker 进入 ManualRecovery，而不是回到 run boundary 重放。

### 15.2 当前实现状态（2026-08-19）

已完成的首个生产切片：

1. SQL Server RunAttempt/Node/Action 基础 journal、Job lease/fencing、schema/权限启动校验和过期接管边界；
2. Planner `planning/create-plan` 的 durable LLM logical operation：logical-key pre-route lookup、冻结 route/prompt/contract hash、SQL budget/dispatch authorization 原子事务；
3. provider response `raw-before-parse`，`Verified`/`RawObserved` 无需再次读取 API Key 或重新发现 route 即可恢复；
4. `Authorized`/`Indeterminate` 或 provider 返回后 raw checkpoint 失败均进入 `ManualRecovery`，禁止自动二次派发；
5. current RunId 的 conversation event 不再回流到 Planner 历史，避免 takeover 时同一 logical key 的 prompt/input hash 漂移；
6. 稳定 conversation EntryId 与跨进程幂等 append；相同 ID 内容漂移按完整性事故拒绝；
7. failpoint/单元测试覆盖 provider 已返回但 raw checkpoint 失败、Verified/RawObserved 恢复、unknown dispatch 和 logical contract drift；
8. Orchestrator 与 Developer 候选的固定 dotnet command 已接入 `command.result`，按 replay class 区分可验证重试与 `Never`；
9. Developer 候选逐文件 create/update/delete 已接入 `file.result`：稳定 path digest identity、before/after byte digest、跨物理副本重物化、multi-file 中断恢复和 ambiguous-state fail closed；
10. SQL store 已按 action type 注册 `process/command -> command.result` 与 `file/* -> file.result`，错误 observation type 和持久化 type drift 拒绝。真实 SQL Server 场景测试已补齐，但当前环境尚未实际执行；
11. 正式源码集成 `PatchApplier.ApplyPatchSetAsync` 已使用合并 patch-set 的逐文件 manifest、全 affected-set preflight、comparison-aware schema/receipt v2、BOM-aware apply/rollback 比较、部分 apply/rollback 接管和 Verified 跨物理项目路径重物化；
12. SQL Job Store 启动投影只加载非终态 Job/最近事件；SSE 通过存储层有界分页连续排空，并支持 `Last-Event-ID`。`MaxEventsPerJob` 仅限制缓存/投影，不是 SQL Event retention。
13. metadata-only coding-agent-trajectory/v1 导出已落地：terminal/stable/non-empty/complete fail-closed，SQL 只读、敏感字段排除、输出路径/覆盖保护和原子写入合同均有测试；真实 SQL baseline 与安全 replay 仍待验收；
14. coding-agent-event-retention-plan/v1/v2 只读候选计划已落地：v1 保持 aggregate-only；v2 用独立 32-byte keyed HMAC 绑定完整 candidate set 且不公开 Job ID；终态/cutoff 策略、双 discovery、有限样本分页 replay、source fingerprint、完整性与隐私合同均 fail closed；计划器没有 archive/delete/update/restore 权限；
15. coding-agent-event-archive-manifest/record/verification v1 已落地：retention plan v1/v2 evidence、v2 candidate-set HMAC、clean plan/cutoff、双遍完整 source、每 Job gzip + AES-256-GCM、用途隔离 HMAC/SHA-256、staging 发布和 read-only semantic verifier 均 fail closed；独立 File/SQL 空目标 restore writer、事务内 semantic compare 与用途隔离的 restore evidence verifier 已落地。v2 仍不绑定 payload bytes、没有 subset proof；真实 SQL 权限拓扑/HA/failover、KMS/HSM/WORM、恢复故障注入、RTO/RPO、应用读兼容和离线 delete executor 仍未验收或实现。
16. durable Git workspace 已覆盖 `worktree add` 成功后 marker 尚未写入的接管：严格解析 NUL-delimited registration，核对 exact path/branch/base HEAD/worktree ref/原仓库 branch ref/clean status 后才补写 marker；独立 clone、dirty tree 和 malformed registration 进入 `ManualRecovery`。marker 是保留文件名，不进入 Git status/diff/changed-file/commit candidate。
17. Developer logical session 已冻结 parent baseline、session/workspace incarnation 并记录 Prepared/Materialized/Completed/ManualRecovery/Aborted；确定性终止使用固定低敏 reason code。Completed reopen 必须完整反序列化并校验 generation-coupled immutable result、artifact schema/hash/canonical bytes、operation/content state、original-content hash、work-item identity 与 portable 规范相对路径后直接 replay，Aborted/ManualRecovery reopen fail closed；主异常、abort checkpoint 与 cleanup failure 都被保留。physical session cleanup 另以本地原子 custody 管理 immediate retry、quarantine、multi-process reaper、stale claim、非法 path/leaf/reparse fail closed 和 readiness。二者刻意分层：local custody 不保存源码/命令/明文路径，也不是 SQL workflow checkpoint 或 filesystem exactly-once。
18. `AgentDeveloperSessionSteps` 已把 exact prompt、action、accepted observation、hash、cursor/budget 与进度计数纳入 fenced round journal；未完成 session 恢复会校验连续性并由 durable file receipt 重物化 `ApplyTextEdits`。read-only action 与 build/test 不重放。
19. `AgentDeveloperSessionResults` 以 `(SessionId PK, SessionGeneration FK)` 保存 append-only completion artifact；runtime 仅有 SELECT/INSERT，无 UPDATE/DELETE。当前 writer 为 schema v2 lossless canonical JSON，固定 ordinal property order、camel-case member、strict string enum 与 encoder并保留源码 CR/LF/Unicode；schema v1 只作 legacy normalized read compatibility。MarkCompleted 在进入 store mutation/SQL transaction 前做完整协议与语义校验，再在一个 fenced Serializable transaction 内 insert result + update checkpoint；同值 retry 幂等，冲突、缺失、非 Completed 意外结果和 generation mismatch fail closed。
20. `CodingAgent.DeveloperSessionResultPreflight` 为 completion-result reader/writer/canonical/semantic 合同升级提供冻结式全量 Gate：Worker=0 后以 SELECT-only identity 在单个 Serializable transaction 中流式 FULL OUTER JOIN checkpoint/result，验证 coupling、schema/canonical/hash/semantic/path；输出 aggregate-only，超过 4,000,000 SQL bytes 的 payload 不物化。query-shape 合同禁止 mutation/DDL，真实 SQL clean/orphan/oversized/schema-failure 测试由 mandatory-SQL CI 零 skip 执行。
21. Docker-backed fixed dotnet command使用 deterministic `command://{OperationId}` external identity、`command-execution/docker/v5` lifecycle和 current `command-execution-environment/docker/v11` descriptor。Docker v9只随 durable schema `6` + target schema `4`/v4保留，Docker v10只随 durable schema `7` + target schema `5`/v5保留；两者均 terminal historical/read-only。v10加入 Docker executable identity、explicit-mTLS tuple、CA unordered trust set、leaf-first verified client chain、client leaf DER/SPKI和进程私有 immutable TLS snapshot；v11再加入 expected daemon server leaf DER/SPKI双 pin和启动 CLI前的强制 TLS peer probe。probe执行 hostname/SAN、configured-CA custom-root chain、`serverAuth`、disabled certificate download及 fixed-time双 pin比较，失败时 invocation为零；probe与 CLI分离连接形成有限 TOCTOU。稳定 instance token隔离 `codingagent-op-*` container、`codingagent-cache-*` cache volume与 per-operation `codingagent-result-*` volume；application image与 sandbox image是独立 digest-pinned供应链对象，command只运行 sandbox image。dispatch创建并验证 result volume，container以 root capture supervisor执行 workload，在 `/run/codingagent-result/artifact` 原子写 `codingagent-command-capture/v1` manifest/stdout/stderr。takeover严格核对 exact name/image/supervisor、required labels、workspace/cache/result mounts、tmpfs、immutable image env + Agent overrides、唯一 expected network、rootfs/caps/security namespace/device/port/restart/resource/log policy；额外 mount/env/network fail closed。Running有界轮询；Exited/dead只在 manifest identity、stream metadata/hash、timestamps与 container exit code全部匹配时返回 Completed，非零逻辑 exit为 verified Failed result。capture supervisor failure返回 `Unavailable`/`capture-supervisor-*`/`Result=null`并进入人工恢复；daemon logs永不作为 authoritative receipt。Verified后精确清理 container/result volume，workspace cleanup验证并清理同 instance/workspace orphan result volumes；本地 fake runner或无 daemon skip不构成生产验收。
22. Docker daemon identity 与 controller ownership identity 已显式分层：`DockerExpectedDaemonId` 是通过 mTLS endpoint 预置的 opaque ordinal-exact data-root pin，`DockerInstanceId` 是 journal/controller resource namespace。Production Docker Worker startup 强制 daemon pin；readiness 对 mismatch/timeout/unavailable/invalid fail closed，liveness 不受影响。由于 Kubernetes readiness 不停止主动 SQL poll，run/decision claim 前有 5 秒 monotonic single-flight claim gate；Docker backend 在实际 CLI 前还有 operation gate：dispatch/破坏性 cleanup 使用 Fresh，read-only reconciliation 使用 1 秒 cache，并发 Fresh single-flight、顺序 Fresh re-probe。拒绝计数分别只带 bounded worker-kind/reason 和 operation/reason，且 runner invocation 为 0。两层 gate 都不撤销 lease、不自动取消 in-flight container，也不是 fencing或 Docker API 原子事务；probe 后及 `docker run` 多请求期间的漂移、复制 data-root、真实 remote mTLS 与 daemon restart 仍需故障注入。

当前承诺是 **at-most-one automatic dispatch per durable authorization + exactly-once durable accepted observation recording + first-write-wins Completed result recording**。Docker fixed-command reconciliation可凭 exact lifecycle v5 identity与 verified result-volume artifact恢复已退出命令的逻辑结果，但这不等于 Docker/host filesystem physical exactly-once：container或artifact NotFound、identity conflict、capture supervisor failure、通用 Docker lifecycle与 Host process仍需人工恢复，daemon logs不能补造 receipt。Completed result replay只证明 Agent最终结构化结果被独立保存并校验，不证明产生它之前的所有外部副作用只发生一次。Git commit/cherry-pick/cleanup、Host process、通用 Docker lifecycle、legacy PatchApplier入口和全部 Node durable decision仍未完整纳入。

### 15.3 推荐实施顺序

已落地的基础顺序是 DDL/RunAttempt → LLM raw-before-parse → stable conversation append → fixed command journal → Developer candidate file journal → 正式 durable patch-set apply/rollback → SQL startup projection/SSE storage paging → metadata-only trajectory artifact → 只读 retention candidate plan → 加密 archive manifest/read-only verifier。下一步按以下顺序推进：

1. **P0c-1**：在真实 SQL Server 上执行 command/file/patch-set observation contract、lease takeover、`KILL SPID`、事件分页/启动投影、索引执行计划与权限漂移故障注入；
2. **P0c-2**：在已完成 Git worktree create-to-marker verifier 的基础上，为 commit/cherry-pick/cleanup 建立 stable external identity、tree/ref verification 与 ManualRecovery，并在真实多 Worker/RWX mount 上注入 create/marker/activation/cleanup failpoint；
3. **P0c-3**：Docker-backed fixed dotnet command 的 lifecycle v5、environment v7、deterministic result volume、bounded atomic capture artifact、strict container/mount/environment/network identity、Verified cleanup与 orphan result-volume cleanup代码切片已完成；daemon logs永久排除在 receipt边界之外，capture supervisor failure进入人工恢复。下一步是对分别发布的 application/sandbox image取得 exact pushed sandbox digest，在真实 remote daemon/mTLS、多 Worker/RWX下零 skip验收 controller instance一致性、Engine ID drift、client crash、daemon restart/image prune、running/exited/dead、artifact tamper/reader failure、result-volume权限/expiry/orphan cleanup、rootless/SELinux/AppArmor、timeout/cancellation，并扩展到 Host与剩余 Docker lifecycle；
4. **P0c-4**：Developer physical cleanup custody、deterministic abort、round prompt/action/accepted observation/cursor/budget journal 与独立 Completed patch result 已关闭；继续收敛 legacy PatchApplier 入口与剩余 Node durable decision，并在真实 SQL/RWX 多 Worker 上验收 step/result 并发、事务回滚与 takeover；
5. **P0c-5**：统一 outbox/SSE sequence allocator；在真实 SQL snapshot 上批准 archive baseline/immutable copy，建设只写空隔离库的 restore writer、schema compatibility reader 与 semantic compare，再实现与 runtime/archive/restore 身份隔离的离线 delete executor；完成真实 SQL trajectory baseline 与安全 replay/storage benchmark；
6. **P0c-6**：mixed-version production gate、恢复 API、真实多节点/Kubernetes/Docker 演练与发布验收。

### 15.4 MVP 验收标准

- F01–F16 注入进程终止，重启后不从 run boundary 重放已 Verified LLM/command Node。
- 同一 logical LLM operation 在 Prepared/Observed/Verified 恢复路径中不会增加 provider 自动 dispatch 次数。
- LLM `Dispatched` unknown 且无 provider 幂等/查询能力时，Job 明确进入 ManualRecovery，不自动消费第二次。
- 失去 lease 的旧 Worker 无法更新 operation/cache/node/event/outbox；晚到响应不覆盖 winner。
- 相同 NodeKey/ActionKey 不同 InputHash 被拒绝并产生 determinism violation event。
- dotnet 重跑前证明 command input/workspace tree contract 未变化。
- SSE 可重复但 `(JobId, Sequence)` 唯一有序；journal 不因 `MaxEventsPerJob` 裁剪丢失。
- current/event/SSE 主列不存在 prompt、源码、diff、stdout 全文、API key 或敏感绝对路径。

---

## 16. 最关键的生产决策

1. **稳定恢复单位是 RunAttempt/Node/Action，不是 Worker 或一次进程调用。**
2. **exactly-once 只用于 durable decision；外部副作用如实标为 at-least-once + verification。**
3. **LLM unknown dispatch 默认 ManualRecovery。** 这是防止接管自动重复计费和不同输出的关键取舍。
4. **Verified 是唯一可供下游消费的状态，但不是对可变外部世界的永久声明。** HTTP 返回、process exit、文件存在都只是 observation；若后续 verifier 发现外部证据失效，必须保留历史 receipt 并单向升级到 `ManualRecovery`。
5. **Job lease 是唯一租约真相源，所有 journal mutation 使用相同 fencing token。**
6. **模型路由、handler/schema、控制流必须版本化，并在 Prepared 时冻结。**
7. **journal 与 SSE 分层。** journal append-only；SSE 是安全、至少一次的公共投影。
8. **已扩展到受限文件、正式 patch-set、审批 cherry-pick 和 Docker-backed fixed dotnet command 的可验证恢复，但不把 legacy 入口、候选 commit/worktree cleanup、任意 shell、Host process、任意 Docker lifecycle、证据缺失场景或其余 workspace lifecycle 假装成已可安全恢复。**


---

## 17. 2026-08-18 Developer round step journal 增量

### 17.1 Durable round contract

1. `PrepareStepAsync` 必须在 LLM dispatch 前写入 exact prompt、prompt hash、session generation、round number 与当前 Job lease/fencing identity；相同 round 同内容可接管，不同内容 fail closed。
2. `CompleteStepAsync` first-write-wins 保存 action type/payload/hash、accepted observation/hash、post-round cursor/budget、repeated/no-progress 状态与 workspace progress flags；重复完成只允许完全相同内容。
3. round 必须从 1 连续递增，最多只有 tail round 为 `Prepared`；step generation、schema、state、hash、timestamp 与 cursor progression 任一冲突均按 durable integrity failure 处理。
4. logical step journal 位于 SQL；Worker-local physical cleanup custody 只管理随机物理副本删除，不拥有 round cursor，也不能替代 SQL checkpoint。

### 17.2 恢复与 replay 边界

- `GetStepsAsync` 在恢复入口加载完整历史并逐项校验，再由 `DeveloperAgent` 重建 prompt/action/observation history 与预算计数。
- `ApplyTextEdits` 依赖逐文件 durable receipt 在新的物理候选 workspace 中验证并重物化；多文件 action 仍不是一个跨文件原子事务。
- read-only action、build/test 不在 takeover 时重新派发，只消费已持久化的 accepted observation。因此恢复的是确定性 Agent history，不是对 provider、进程或文件系统副作用的通用 replay。
- Finish 首次完成仍从当前已验证 workspace 生成 patch，但 patch 会作为独立 first-write-wins completion artifact 持久化。schema v2 不复用会归一化字符串的 `CanonicalJsonV1`，因此 exact CR/LF 与 Unicode code point 可与 `OriginalContentHash` 一致恢复；legacy v1 若归一化后已与 hash 冲突则必须 fail closed，禁止自动重写 append-only result。Completed takeover 直接读取并校验该 artifact，不再依赖 step journal、源 workspace 或再次调用 `CreatePatchAsync`。

### 17.3 SQL 热路径、监控与数据安全

- `Prepare/Complete` 在 Serializable 事务内使用 session-range aggregate summary，只读取 count/min/max/prepared/state/generation/schema 元数据；目标 round 与前一 round 仍加载完整对象校验。summary 查询固定使用 `(SessionId, RoundNo)` 聚集主键、`UPDLOCK/HOLDLOCK/FORCESEEK` 与 `MAXDOP 1`，避免每轮重复读取全部历史 `nvarchar(max)` payload。
- `GetStepsAsync` 仍是显式恢复冷路径，允许读取完整 payload 并做端到端验证；不得把 aggregate 热路径简化误报成恢复完整性降低。
- `coding_agent.developer_step_store.operations/errors/duration/journal_rounds` 只使用固定低基数 `operation`/`outcome` 标签。JobId、SessionId、Prompt、路径、源码、diff、命令输出和异常文本不得进入 metrics、logs、公共 Event、SSE 或 trajectory。
- step payload 按高敏 source-code recovery data 管理：生产库启用 TDE、备份加密、最小对象/列权限、数据库审计和 KMS/HSM 密钥生命周期；容量治理监控表/LOB/聚集索引、data/log I/O、延迟、lock wait、deadlock、blocked session 与执行计划。
- 当前环境没有真实 SQL Server。`FORCESEEK/MAXDOP 1` 语法、PK range seek、key-range lock、Prepare/Complete 并发、lease takeover、deadlock/blocked-session 阈值和权限行为都仍是生产上线 Gate；依赖 SQL 的 skipped tests 不能作为验收证据。

---

## 18. 2026-08-19 审批 Git receipt 与 post-verification drift

### 18.1 状态与证据语义

1. `Prepared` 冻结 OperationId、候选 commit/base HEAD、目标 source identity、handler/schema/verification contract；同 logical key 不同 input/environment hash 必须作为 determinism violation 拒绝。
2. `Dispatched` 只记录已经跨过外部 Git dispatch 边界；接管不能仅凭异常或 Job checkpoint 缺失判断 cherry-pick 未发生。
3. `Observed` 保存 canonical integration receipt 的 output hash/ref；`Verified` 保存独立 verification hash/ref，并要求 parent/tree/message/identity 与 frozen contract 一致。
4. `Verified` 后 Job snapshot/checkpoint 持久化失败属于“已知副作用 + 未完成控制面投影”：恢复 Worker读取 Verified receipt、重新验证 Git，再补 `RepositoryIntegrated` checkpoint；不得把它降级成未知副作用或重复 dispatch。
5. Git 仓库是可变外部系统。若 Verified 后发生 reset、force update、人工改写或 receipt 证据冲突，允许且只允许 `Verified -> ManualRecovery`。这是证据失效升级，不是回滚历史，也不是重新打开 dispatch。

### 18.2 必须保持的不变量

- `OperationId`、ActionKey、semantic input hash、environment fingerprint 和 verification contract 在所有 Worker 间稳定；
- `DispatchCount` 在 Verified 恢复和 evidence-drift 路径中保持不变；`ManualRecovery` 后禁止 `Dispatched`；
- output/verification hash 与 append-only event 不因升级为 `ManualRecovery` 被擦除，`GetVerifiedOutput` 只对当前仍为 Verified 的 operation 返回值；
- 所有转移受同一 Job lease/fencing token 保护，旧 Worker 不能补写 observation、verification 或 recovery 状态；
- verify-before-retry 只有在“可证明未发生”时允许受控重试；无法证明已发生或未发生时 fail closed；
- Job checkpoint 与 ActionOperation 不得被描述为与 Git 同一原子事务：SQL commit、Git mutation 和后续 SQL commit 之间均可能崩溃。

### 18.3 生产验收

真实 SQL Server + 真实 Git 仓库 + 至少两个 Worker 必须覆盖：dispatch 前/后 kill、Git 成功后 SQL observation/verification/checkpoint 写失败、lease takeover、stale fence、外部 reset、parent/tree/message/identity drift、receipt mismatch、重复恢复，以及 `Verified -> ManualRecovery` 后 redispatch 被拒绝。SQL 测试在无数据库环境 skip 只能证明测试可发现依赖缺失，不能作为发布证据。

---

## 19. 2026-08-19 SourceIntegration terminal receipt invalidation

### 19.1 状态与外部证据

正式源码集成独立于审批 ActionOperation。其原子 Git publication 路径为：

```text
Validated
  -> CommitObjectCreating
  -> RefUpdatePending      (candidate CommitSha 已持久化)
  -> Committed             (target ref CAS 与 tree evidence 已验证)
```

`Committed`、无 commit 的 `Completed`、失败补偿后的 `RolledBack` 都是“在 transition 时通过验证”的 durable receipt。Git ref、HEAD 和工作树仍是可变外部状态，因此终态 replay 必须重新观察相关证据。

### 19.2 单向 quarantine

允许且只允许以下 post-terminal edge：

```text
Committed  -> ManualRecovery
Completed  -> ManualRecovery
RolledBack -> ManualRecovery
```

对应固定低敏 reason：

- `terminal-commit-reference-drift`：当前 target ref/HEAD 不再指向 durable `CommitSha`；
- `terminal-tree-evidence-drift`：Committed/Completed 当前 affected-path tree 不再等于 frozen post-tree；
- `terminal-rollback-tree-drift`：RolledBack 当前 affected-path tree 不再等于 frozen pre-tree。

该 edge 是 receipt invalidation，不是删除历史、回滚 SQL 或重新开放执行。transition 必须保留 `CommitSha`、`ValidationHash`、`PatchAppliedTreeHash`、`CompletionTreeHash` 与 `RollbackTreeHash`，只新增 recovery reason 和当前 observed tree。`ManualRecovery` 后禁止进入 patch/validation/commit/ref-update/rollback 状态。

### 19.3 并发、取消与 SQL schema

- quarantine 写入继续受 current Job lease、exact lease payload 与 fencing token 保护；stale Worker 不能把终态升级或覆盖新 owner；
- exact transition retry 幂等，不同 reason/evidence 的同状态 retry 作为 determinism violation 拒绝；
- `OperationCanceledException` 与 fencing/concurrency failure 原样传播，不能包装成“证据已成功隔离”；
- SQL `TransitionEdge` constraint 显式允许 last expected state `6/8/10` 到 `9`；`AggregateEvidence` constraint 在 ManualRecovery 的 last expected state 为 `6/12`、`8`、`10` 时分别要求保留 commit、rollback、completion receipt；
- Git mutation 与 SQL transition 仍无分布式事务。恢复只能 verify/reconcile/fail closed，不能宣称 physical exactly-once。

### 19.4 验收要求

本地 journal 与 fake Git 单元测试只能证明状态机和协调器语义。发布前必须使用真实 SQL Server、真实 Git 仓库、共享 RWX 路径和至少两个 Worker，注入 candidate 创建/CAS/terminal checkpoint 前后 kill、外部 ref reset、tree mutation、lease takeover、stale fence、cancellation 和重复 replay，并证明：receipt 保留、side effect 不重发、ManualRecovery 后不能恢复 forward progress。当前无 SQL 环境中的 skipped test 不构成生产验收。

---

## 20. 2026-08-19 Detached HEAD publication admission

### 20.1 Frozen target contract

带原子 reference update 的 durable source integration definition 只允许 canonical `refs/heads/*`。`HEAD` 不再是合法 `TargetReferenceName`；workspace checkpoint 的 `SourceBranch == ""` 明确表示 detached HEAD，并在创建 SourceIntegration definition 之前拒绝。

该边界不是字符串清理而是恢复合同：candidate commit object 的 parent OID、目标 branch ref 和 expected old OID 必须在 checkpoint 时共同冻结。若只冻结 OID 而允许 `HEAD`，外部 checkout 可改变 HEAD 的 symbolic/direct 模式；Git 没有提供本项目可依赖的 porcelain 事务，把“仍为 direct HEAD”与 OID CAS 绑定成同一个不可分割条件。

### 20.2 三层 fail-closed 与副作用边界

```text
AgentOrchestrator
  -> require non-empty checkpoint SourceBranch
  -> SourceIntegrationCoordinator validates refs/heads/* definition
  -> GitTool CAS validates refs/heads/* before lease check/shell dispatch
```

拒绝必须发生在正式 source patch、journal create/transition、commit-object creation 与 reference CAS 之前。它不会自动 checkout、创建 branch、改写 HEAD、移动当前 branch 或把旧 attempt 重定向到新 target。

### 20.3 Active worktree branch invariant

冻结 `TargetReferenceName` 与 base OID 仍不足以证明工作树语义未漂移：`refs/heads/main` 与 `refs/heads/feature` 可以暂时指向同一 OID，外部 `checkout feature` 后 target ref 的 base 检查仍会成功，但 patch/validation 作用于 feature 工作树，candidate/CAS 却准备发布到 main。

因此带 atomic target 的所有非终态必须维持：

```text
git symbolic-ref -q HEAD == frozen TargetReferenceName
```

协调器在 `Prepared -> PatchApplying`、`PatchApplying` takeover/patch dispatch 前后、`PatchApplied`、`Validating`、rollback dispatch 前后、commit-object creation、`RefUpdatePending` 对账/CAS 前，以及 CAS 成功后写入 `Committed` 前复核该条件。任何 detached/其他 branch/无法读取的结果都以固定低敏 reason `target-worktree-reference-drift` 进入 `ManualRecovery`；系统不自动 checkout、不猜 branch，也不在漂移后盲目 apply、rollback、创建 candidate 或 CAS。若漂移发生在 CAS 后，target ref 可能已经指向 candidate，ManualRecovery 必须保留 `CommitSha` 与 ref evidence，禁止把异常当作“未发布”后重试。

这些应用层 barrier 不能与外部 Git process 组成文件系统/Git 原子事务；检查后仍存在外部 checkout 与下一次文件写入/CAS 之间的窄竞态。Production 必须保证 source ownership：同一 source identity 的 mutation 仅由持 lease 的 Worker 执行，并在运行期间禁止人工 IDE、hook、同步器或其他自动化 checkout/reset/ref mutation。

### 20.4 恢复与验收

detached HEAD 是 admission failure，不是可重放的 publication state。运维必须冻结 source，checkout 经批准的显式 branch，重新采集 base/ref/worktree checkpoint，并以新的 run attempt/source generation 重试；禁止修改旧 journal definition 或复用旧 candidate intent。

本地真实 Git 测试覆盖两类拒绝：`HEAD` admission 不改变 detached HEAD/显式 branch；以及 main/feature 同 OID、checkpoint 后 checkout feature 时，在 patch、candidate 与 CAS 前进入 `ManualRecovery`。生产 Gate 仍须在真实 SQL + Git + RWX + 至少两个 Worker 下覆盖各活动状态后的外部 checkout/ref update、partial apply/rollback、CAS 前后 kill、lease takeover 和 stale fence；无法证明 target/worktree contract 未漂移时必须 fail closed/ManualRecovery，不得降级为 best-effort checkout 或 publication。

---

## 21. 2026-08-19 Git-native worktree custody

### 21.1 适用范围与 acquisition barrier

`RequireGitWorktreeCustody=true` 只保护请求 commit、具有 frozen canonical `refs/heads/*` target、且状态为 `Prepared/PatchApplying/PatchApplied/Validating/Validated/CommitObjectCreating/RefUpdatePending/RollingBack` 的 durable SourceIntegration。它建立在 source mutation SQL lease/fencing 之上，不能替代该 lease。Production Worker 必须启用该门禁，acquire timeout 必须为 `1..300` 秒。

`Prepared` 路径先完成定义/admission，再获取 custody；成功后必须在 guard 内重新验证 frozen pre-tree、target branch symbolic ref 与 base reference，之后才允许 `Prepared -> PatchApplying` 和 patch dispatch。首次 acquisition 被现有 lock、超时、Git 不支持或 guard 启动失败阻断时，不写永久隔离状态，保持 `Prepared` 且 patch 调用数为零。对 `PatchApplying` 及之后活动状态的 takeover，无法重新建立 custody 说明外部状态不可证明，必须以 `source-worktree-custody-unavailable` 持久化 `ManualRecovery`。

### 21.2 两个 Git-native guard

custody 使用 Git 自己的 transaction/lock protocol，而不是应用创建同名文件：

```text
index guard:
  git update-index --index-info
  -> 保持 stdin 打开并长期持有 <git-dir>/index.lock

HEAD guard:
  git update-ref --stdin
  start
  option no-deref
  symref-verify HEAD <frozen TargetReferenceName>
  prepare
  -> 保持 prepared transaction 并长期持有 <git-dir>/HEAD.lock
```

两个 guard process 必须都存活，lock 文件必须持续存在，且 source mutation lease 必须仍有效。正常释放通过终止/abort Git transaction 让 Git 清理自己拥有的 lock；实现不得把“路径存在”当作 ownership 证明，也不得在 acquisition 或 dispose 中盲删未知 `HEAD.lock`/`index.lock`。

### 21.3 patch、validation、commit-object 与 CAS 生命周期

```text
acquire source lease
  -> acquire index.lock guard
  -> acquire + verify HEAD.lock guard
  -> recheck pre-tree / base ref / symbolic target
  -> patch apply or takeover reconciliation
  -> validation
  -> optional rollback on validation failure
  -> commit-object creation
  -> persist candidate CommitSha as RefUpdatePending
  -> verify both guards active
  -> release HEAD.lock guard only
  -> target reference compare-and-swap
  -> reacquire HEAD.lock guard and symref-verify frozen target
  -> verify custody active
  -> persist Committed
  -> dispose guards
```

patch/validation/rollback/commit-object 期间 `index.lock` 与 `HEAD.lock` 都持续持有，并在副作用边界前后调用 active check。CAS 必须是唯一短暂释放 HEAD guard 的窗口，因为 target publication 需要 Git 自己取得 reference lock；`index.lock` 在整个窗口持续保持，阻止普通 checkout/reset/merge 等索引 mutation。CAS 的 `finally` 路径必须立即按 frozen target 重获 HEAD guard；只有重获、`symref-verify` 和 active check 全部成功，才可把 durable checkpoint 写为 `Committed`。

### 21.4 failure reason 与 fail-closed 结果

- `source-worktree-custody-unavailable`：活动状态 takeover 无法取得两个 guard，或配置/工具不支持要求的 custody。不得继续 patch、validation、rollback、candidate creation 或 CAS。首次 `Prepared` acquisition failure 仍保持 `Prepared`，异常本身用于重试调度，不伪造 ManualRecovery evidence。
- `source-worktree-custody-lost`：取得 custody 后 guard process 退出、lock 消失、ownership 无法证明，或 CAS 后 HEAD guard 无法重获/验证。lost token 会取消在途协调，随后使用有界独立 timeout 尝试把当前活动 snapshot 隔离到 `ManualRecovery`；隔离写失败必须作为控制面事故上抛，不能声称已安全恢复。
- custody loss 后禁止补偿 rollback 和 reference CAS，因为这两者本身也是 mutation，且旧 ownership 已不可证明。若 loss 发生在 CAS 返回后，`RefUpdatePending` 中的 candidate `CommitSha` 与 target/ref evidence 必须保留；恢复先判断 publication 是否已发生，不得再次 CAS。
- `ProjectLockLeaseLostException`、cancellation 与 stale fence 保持各自优先语义，不能被重写成 custody reason，也不能使用未知 lock 文件作为自动接管许可。

### 21.5 残留 lock、隔离边界与生产 Gate

Pod/节点 SIGKILL 可能来不及让 Git guard 正常 abort，从而残留 `HEAD.lock`/`index.lock`。人工处置必须严格按顺序：

1. 冻结该 source identity，确认原 Worker、guard process 及其他相关 Git process 均不存活；
2. 从 SQL 证明没有活动 source mutation lease/owner，并等待旧 fencing authority 失效；
3. 检查 SourceIntegration journal 状态、last transition、candidate `CommitSha`、target ref/reflog、index/worktree tree evidence，先判定 patch/CAS 是否可能发生；
4. 只有以上证据完整且经代码所有者批准，才处理被明确认定为 stale 的 lock；任何不确定性都保持冻结并进入人工恢复。

custody 只约束遵守 Git lock protocol 的普通 Git 命令。恶意同 UID 进程可以直接写文件或攻击 lock 路径，非 Git 进程可以直接修改工作树/`.git`，底层共享 RWX 存储也可能绕过本节点进程边界；因此生产仍需独占 source mount、单写 ownership、进程/UID 隔离和禁止 sidecar/IDE/hook/同步器写入。该设计不提供 SQL + Git + filesystem 原子事务，也不构成 physical exactly-once。

当前真实 Git 单机测试和 fake coordinator 测试只证明本地 guard/状态机语义。真实 SQL Server + 真实 Git + 至少两个 Worker + 共享 RWX/mount 的 kill gate 尚未完成；必须覆盖 acquisition 冲突、guard process kill、patch/validation/commit-object 中断、CAS 窗口、post-CAS reacquire failure、lease takeover、stale fence、Pod/节点硬杀和残留 lock runbook。完成前不得宣称完全生产就绪，skipped SQL/Docker 测试不计入验收。

## 22. 2026-08-27 Durable LLM token reservation 与 settlement

### 22.1 RunAttempt 冻结合同

每个新 RunAttempt 先以 clean `LlmTokenAccountingVersion=0` 创建；首次 durable LLM dispatch authorization 在同一 SQL 事务中升级为 version 1，并冻结 `MaxLlmInputTokens`、`MaxLlmOutputTokens`、`MaxLlmTotalTokens`。冻结值必须满足：三者为正；input+output 使用 checked signed 64-bit arithmetic；total 不大于 input+output。`RunAttemptHandle` attach 到 version-1 attempt 时返回 SQL authority 的冻结 maxima，job host 在 execution、takeover、workspace finalization 和 quarantine lease 中显式传播它们。新 Worker 的 `AgentOptions` 只为 clean version-0 attempt 的首次冻结授权提供 requested maxima；attach 已存在 version-1 attempt 时不得按当前配置比较后重写，也不得静默回退到 lease 默认值。

per-call ceilings `OpenAIOptions.MaxInputTokensPerCall` 与 `MaxOutputTokensPerCall` 既是 provider request 边界，也是最坏情况 reservation。DI、health 和 deployment contract 要求 input、output 及两者 total 分别放得进 per-run ceiling。只用于确定性清理且没有任何 LLM dispatch 能力的特殊 lease 可以携带保守正值；真实 orchestration/finalization lease 一律使用冻结 run maxima。

### 22.2 Dispatch reservation

在物理 provider dispatch 之前，store 必须在当前 job lease/fencing、Running RunAttempt 与 operation contract 的同一 serializable boundary 中：

1. 验证 run token-accounting version 和冻结 maxima；
2. 以本次 `ReservedInputTokens`、`ReservedOutputTokens` 和 exact additive total 检查剩余预算；
3. 原子增加 run reserved counters 并创建 authorized dispatch；
4. reservation 成功后才允许跨越网络副作用边界。

任何 input/output/total ceiling 不足都拒绝 dispatch，并只按 `budget.type=input|output|total` 记录低基数 exhaustion。不能先调用 provider 再补 reservation，也不能依靠进程内 counter 防止跨副本超卖。

### 22.3 Raw response + usage settlement

provider 返回 definitive response 后，raw response observation 与 provider usage 必须绑定到同一个 durable dispatch settlement。usage 必须存在、非负、可在 signed 64-bit 内精确相加、`input + output = total`，且每个维度都不超过该 dispatch reservation。成功 settlement 原子执行：记录 usage/hash 与 settlement state；把实际 usage 加入 run consumed；从 reserved 中释放该 dispatch 的完整 reservation；保留 consumed 作为不可逆 accounting fact。重复 identical settlement 可以按明确定义的 idempotency 返回同一结果；任何不同 usage/raw binding 都是 conflict，不能 last-write-wins。

如果 provider usage missing/invalid、usage 超 reservation、数据库 settlement error/conflict，或网络结果未知，则不释放 reservation、不把 usage 写为 `0`、不自动重发物理请求，并升级为 ManualRecovery/indeterminate。未知 provider outcome 即使本地没有 raw response，也可能已执行和计费；必须按最坏情况保留预算，等待受审批的外部 receipt/账单恢复流程。历史 unknown usage 同样禁止零值 backfill。

### 22.4 Finalization、takeover 与 migration

RunAttempt finalization 必须先收敛全部 LLM operation/dispatch 和 token settlement。存在 authorized/indeterminate、missing/invalid usage、settlement conflict/error 或 ledger invariant 失败时不能伪装 terminal success；workspace quarantine 也必须使用同一冻结 maxima。takeover 从 SQL handle 取得 maxima，不按部署后的新配置重算。

mixed-version 迁移必须冻结提交并 drain/fence 旧 Worker，处置所有非终态 provider dispatch，完成 SQL backup，再应用 expand/validate 和单一 writer 版本。禁止旧/新 token-accounting writer 混跑，禁止直接 UPDATE frozen maxima/counters，禁止将 legacy unknown usage 填为 `0`。不理解新 ledger 的回滚版本不得重新领取。

### 22.5 Observability 与灾备边界

`coding_agent.llm_tokens.settled{token.type=input|output|total}`、`coding_agent.llm_token_budget.exhaustions{budget.type=input|output|total}`、usage missing/invalid 和 settlement conflict/error 都已接入 production provider durable path。SQL authorization 返回固定 denial flags；input/output/total exhaustion 只按命中维度发射，`DispatchLimit` 不计作 token exhaustion。两个 usage-settling store 方法返回显式 `LlmOperationSettlementResult`：只有 authority 完成 held-to-settled transition 时 `WasNewlySettled=true` 并允许发射 settled 增量；相同 durable fact 的幂等重复写返回 false。verified snapshot replay/recovery 只读已结算事实，不补发。settlement conflict/error 必须 fail closed 且不发 settled。禁止添加 job/run/operation/dispatch/request/provider ID、model、endpoint、prompt、response 或异常正文标签。SQL ledger 始终是 authority；commit 后进程崩溃可能造成观察欠计，这个可接受的 telemetry 缺口不得通过 replay 补计，否则会重新引入双计风险。

Event Archive v1 仅包含 Job/Event，不包含 RunAttempt、LLM operation/dispatch 或 token ledger。token accounting 的 DR 必须恢复完整 SQL backup，并在恢复领取前对 maxima、reservation、consumed、settlement state 与 provider 账单做对账。当前结论是 `repository/local contract passed; live production acceptance pending`。

Replay tuple 继续冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-27 Durable LLM token ledger reconciliation contract

### Authority 与 snapshot 边界

SQL ledger 继续是 token accounting 的唯一 authority。`CodingAgent.LlmTokenLedgerAudit` 当前 evidence/dataset schema 为 `coding-agent-llm-token-ledger-audit/v2` 与 `coding-agent-llm-token-ledger-dataset/v2`。它不从 OpenTelemetry、应用日志、Event Archive、provider dashboard 或内存 stats 重建 ledger；只读取 `agent.AgentRunAttempts`、`agent.AgentLlmOperations`、`agent.AgentLlmDispatchAttempts`、`agent.AgentLlmTokenReservationRecoveries` 四张 authority 表，并强制 `ALLOW_SNAPSHOT_ISOLATION` 已启用后在单个 SQL `SNAPSHOT` transaction 中采集 `capturedAt`、RunAttempt、operation、dispatch 与 recovery evidence。每个结果集执行 `TOP(maxRows + 1)`，使用持久键顺序读取；第 `maxRows + 1` 行触发独立 limit failure，不能把截断数据集签成通过。permission set 在数据读取前后分别采集并规范排序；变化时整个读取失败。

`ApplicationIntent=ReadOnly` 仅用于可用组/服务端路由提示。真正的权限边界是独立 login/user、只加入 `coding_agent_llm_token_ledger_auditor`、四张表的精确 `SELECT`、显式 schema/database DML/DDL/`EXECUTE`/impersonation deny，以及工具对有效 object/schema/database/server mutation、execute 和 impersonation 权限的自检；database-user target 枚举包含 certificate-mapped `C` 与 asymmetric-key-mapped `K` principal。runtime、`coding_agent_llm_token_reservation_operator`、auditor 与 migration/restore writer 不得共享 principal 或 secret。SQL Server/Managed Instance `EngineEdition` `1/2/3/4/8` 还必须扫描 specific LOGIN impersonation，target 集合包含 certificate-mapped `C` 与 asymmetric-key-mapped `K` login，命中时只形成固定分类 `server:IMPERSONATE LOGIN`；Azure SQL Database `EngineEdition=5` 不执行 SERVER/LOGIN securable query，只执行 database-scope contract；logical server login、`loginmanager`、Microsoft Entra/external administrator 与 IAM 必须由部署审计独立复核。未知 edition 以 source exit `4` fail closed。数据库 role 无法约束 server login role、sysadmin、database ownership 或外部管理员，因此部署审计必须独立复核这些身份属性；工具发现提升权限时使用 exit code `7`，不能把 reconciliation 结果解释为受信证据。

### Reconciliation invariants

独立 scanner 至少验证：

1. 每个 RunAttempt、operation 与 `(OperationId, DispatchNo)` 唯一；关系不存在时报告 orphan。
2. RunAttempt `AuthorizedLlmDispatches` 同时等于 operation `AuthorizedDispatches` 聚合和实际 dispatch row 数。
3. operation authorization 等于 dispatch 数；dispatch 编号从 `1` 连续；winner 必须指向已存在且已授权 dispatch。
4. run 与 dispatch 的 accounting version 一致；version 0 不允许伪造 reservation/usage，version 1 的 reservation 三元组必须非负、exact-total 且 total 为正。
5. Held row 只能处于允许的未结算状态且没有 usage/settled timestamp；只有 Held reservation 进入 run reserved aggregate 与 unresolved exposure。
6. Settled row 的 usage 必须非负、exact-total、不超过 reservation 且有 settled timestamp；run consumed counters 精确等于 Settled usage 聚合。
7. Released row 必须是 definitive-failure dispatch、没有 usage/settled timestamp、使用 recovery handler `semantic-kernel-json/v10`，并与 operation/run/fencing/hash/failure pair 保持一致；Released 不计入 Held exposure，也不计入 run reserved aggregate。
8. 每条 Released dispatch 必须有且仅有一条 immutable `AgentLlmTokenReservationRecoveries` evidence；每条 recovery 也必须指向唯一 Released dispatch。duplicate、orphan、missing、mismatch 或非法 approval window/hash/arithmetic 都是 reconciliation error。
9. 同一 RunAttempt 上所有 recovery 的 before/after reservation 三元组必须形成唯一、按 `AppliedAt` 可还原的 chain，并最终连接当前 run reserved counters；run reserved counters 仍精确等于 Held reservations，run consumed counters仍精确等于 Settled usage。
10. run maxima、reserved、consumed 与 dispatch/status 枚举保持 schema-level arithmetic；legacy、ManualRecovery、expired Running hold 和 terminal-attempt hold 进入 bounded exposure statistics。`online` 仅把 unresolved Held 作为 exposure；`quiescent` 对任何 Running RunAttempt 或 Held reservation fail closed，但允许完全符合上述证据不变量的 Released reservation。

输出使用 canonical JSON 和 dataset SHA-256。数据库名称与 issue entity identity 不以明文写入 evidence；issue examples 同时受全局和 per-code 上限约束。evidence 只发布到新文件，不覆盖、不追加、不在跨目录复制后冒充原子提交。

### 明确不做的事情

auditor 不会退款、释放或 settle Held reservation，不会把 unknown/missing usage 改为 `0`，不会选择 winner，不会自动结束 RunAttempt，也不会依据 provider dashboard 修复 SQL。唯一已版本化的补偿边界是独立 `CodingAgent.LlmTokenReservationRecovery`：它只允许两个精确且可证明 pre-dispatch 的 failure pair 将 `Held -> Released`，并生成 immutable SQL recovery fact；auditor 只验证该事实，不执行它。其他 repair 仍必须由独立、审批、版本化的工具消费可认证 provider 证据。legacy Held 不自动迁移，不能由 auditor 静默解释或修复。

Event Archive v1 仍不包含 RunAttempt/operation/dispatch/recovery token ledger，因此 restore 后必须使用包含四张 authority 表及相关 durable authority 的完整 SQL backup，先运行此工具，再完成 provider-side reconciliation，才可解除 submission freeze。权限集合在 ledger 读取前后各采样一次并要求一致，但完全落在两次采样之间的 grant/revoke 可能不可观察，必须用 SQL Audit/等价数据库审计、IAM 与变更记录补全时间线。真实 SQL/Azure SQL 方言、只读副本 routing、权限传播、并发 grant/revoke、backup/restore、multi-replica/failover 与 soak 尚需现场验收。成熟度结论只能是 `repository/local contract passed; live production acceptance pending`。

Replay tuple 不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 23. 2026-08-27 Durable LLM token reservation recovery 合同

### 23.1 受限状态转移

`Held -> Released` 只表示“已证明物理 provider dispatch 未发生，因此释放保守 reservation”，不表示 provider usage settlement、退款或未知结果推断。允许的 failure pair 固定为：

```text
local_request_buffer_admission / request_buffer_unavailable
local_request_body_limit       / request_body_too_large
```

operation 与 dispatch 必须同时处于 definitive failure，绑定同一 failure pair、fencing token、operation input hash 与 request hash，并由冻结 run reservation before/after arithmetic 证明 exact decrement。unknown network/provider outcome、missing/invalid usage、其他 failure code、legacy accounting 与 legacy Held 都不能进入该 transition；legacy row 不做自动 migration/backfill。

### 23.2 权限与审批

runtime、recovery operator、auditor 和 migration/restore writer 是四个不同 trust domain。runtime 对 recovery procedure 与 evidence table 均为 DENY；operator 只有 `agent.ReleaseAgentLlmPreDispatchTokenReservation` 的 `EXECUTE`，对 run/operation/dispatch/recovery 表没有 direct SELECT/DML；auditor 只有四表 SELECT 且不得 EXECUTE；deployment principal 不用于日常运行。local publisher 永不受信，apply 必须携带由 protected workflow/environment 生成的 canonical publisher attestation，绑定 exact repository/workflow commit/run/environment、approval hash、RecoveryId 与短时 HMAC window。

approval envelope 冻结 replay tuple、logical identities、fencing、hash、reservation chain、failure pair、approval/change-ticket/actor digest 和绝对有效期。CLI 默认 dry-run；dry-run 不读取 connection string、不创建数据库 command、不发布 evidence。只有显式 `--apply`、publisher policy 通过、独立 recovery connection-string secret 存在且 evidence target preflight 完成后，才允许创建数据库 client。

### 23.3 文件身份与证据发布

approval/attestation 输入必须是 canonical absolute path 上的 stable regular file。Windows/Linux 实现 no-follow open，拒绝 leaf/parent symlink、junction/reparse point、device 与非 canonical handle path；读取前后检查 handle identity、length、mtime/ctime，同一 handle 读取两个相等快照，再用第二确认 handle 复核 path identity 与 bytes。文件即使被等内容替换，也会因 identity 变化而拒绝。未支持平台 fail closed。

apply 在数据库调用前把 evidence canonical path 与父目录 handle identity 绑定。publisher 在创建同目录 `CreateNew` 临时 regular file 后复验父目录与目标，写入 canonical evidence、异步 flush + `flushToDisk`，在 no-overwrite atomic move 前后再次复验，并证明 published file identity 是原临时 identity且 bytes 完全一致。清理临时文件前也验证 ownership identity，避免删除攻击者替换的路径。该协议缩小本地 TOCTOU，但仍必须在目标 Kubernetes volume、Linux filesystem、CSI/backup/sidecar 环境做现场竞态测试。

### 23.4 SQL 原子性、idempotency 与错误分类

procedure 在 `SERIALIZABLE` transaction 中以 `UPDLOCK/HOLDLOCK` 锁定 run 和 recovery identity，复验 run/operation/dispatch/fencing/hash/failure/reservation 状态。fresh apply 在锁后重新读取数据库时间并检查 approval 仍有效；然后原子减少 run reserved counters、把 dispatch token state 从 Held 改为 Released，并 insert immutable recovery evidence。trigger 拒绝越权 Released mutation、Released 后 operation/dispatch drift 以及 recovery UPDATE/DELETE。任何步骤失败必须整体 rollback。

同一 `RecoveryId` 的 exact envelope replay 在发现既有 recovery 后直接返回原 `AppliedAt`/`WasApplied=false`；该查询位于 fresh expiry 检查之前，所以 approval 后续过期不改变已提交事实，也不会重做 mutation。不同 envelope 重用 RecoveryId、另一个 RecoveryId 指向同一 dispatch、fencing/state/aggregate drift 都 conflict。fresh apply 在锁等待期间过期必须返回 `51360`。

错误合同固定为：SQL `51356..51360` 是 policy（CLI exit `5`）；`51361..51368` 是 conflict（exit `4`）；其他 SQL、result contract failure 或 cancellation unknown outcome 是 database（exit `6`）。evidence preflight 失败发生在 DB 前；DB 成功而 evidence publication 失败使用 exit `7` 并进入人工 reconciliation，禁止盲目重做数据库 mutation。

### 23.5 生产验收边界

仓库测试覆盖 schema/permission contract、exact/idempotent replay、fresh expiry、recovery chain、Released/evidence 一一对应、Windows/Linux 路径安全抽象与 publication race。它不能替代真实 procedure 编译、ownership chaining/trigger caller identity、operator direct-table DENY + EXECUTE、auditor four-table SELECT-only、same/different RecoveryId 并发、faulted evidence insert rollback、锁等待 expiry、deadlock/retry、backup/restore、provider reconciliation、protected GitHub environment、Linux/Kubernetes/CSI 和 external evidence custody。完成前状态只能是 `repository/local contract passed; live production acceptance pending`。

Replay tuple 不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 24. Durable LLM control-text UTF-16 scalar integrity

Durable LLM payload text and durable control text share one encoding boundary: every accepted .NET string must be a well-formed UTF-16 scalar sequence. A lone high surrogate or lone low surrogate is not a distinct durable value and must be rejected before hashing, deterministic identity comparison, SQL connection creation, provider/recovery transition, or retry classification. This requirement applies to `NodeKey`, `ActionKey`, `ActionType`, handler/response-contract/parser/validator versions, route and dispatch model IDs, execution/finalization lease owner and versions, failure class, error code, and manual-recovery reason. It does not reject the legal replacement character `U+FFFD` or a well-formed astral surrogate pair.

Write-side validation is fail-fast and does not repair or normalize malformed text. Identity fields still require the existing NFC/no-line-break contract after scalar validation. `DurableLlmControlTextContract` is the single write/read validator so persisted reconstruction cannot drift from admission. Read-side operation integrity independently revalidates frozen operation and dispatch control text. A malformed, blank, oversized, or otherwise invalid persisted value is a durable integrity fault (`DurableOperationIntegrityException`), not a provider failure and not a retry signal; the exception identifies only the opaque operation ID and field name while retaining the validation cause, never the field value. Operators must quarantine and investigate the row rather than editing it in place or resending the dispatch. Optional failure/error/recovery values may be SQL `NULL`, but any non-null value must satisfy the same scalar and length contract.

The deterministic operation identity inputs and Replay tuple are unchanged. Current tuple: Transport `openai-transport/v8`, Handler `semantic-kernel-json/v10`, SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. Repository/local regression proves local pre-connection rejection and source-level read validation; production acceptance still requires real SQL tamper/corruption fixtures, backup/restore evidence, operator alerting, and recovery runbook execution. **repository/local contract passed; live production acceptance pending**.

## 25. Generic action-journal durable text and stable-key encoding integrity

The SQL action journal applies the same scalar-value boundary to every non-null durable identity or control string before opening SQL. This covers execution lease owner/worker/orchestrator versions, run-attempt orchestrator/minimum-worker versions, node key/type/handler, action key/type/input reference/handler, and transition external identity, output/verification references, failure class, retry disposition, error code/reference, public summary, and payload reference. A lone high or low surrogate is rejected without repair or normalization; valid `U+FFFD` and well-formed astral pairs remain legal.

`NodeKeyHash` and `ActionKeyHash` now use strict UTF-8 encoding with encoder fallback disabled. Validation normally rejects malformed UTF-16 first, while the strict encoder remains a defense-in-depth boundary so no future direct hash call can collapse a malformed string onto the legal replacement character. Existing maximum lengths, required/optional semantics, SQL collation, fencing, idempotency, first-write-wins, and replay identity are unchanged.

Repository regression source adds 42 pre-connection malformed cases across the 21 fields above and two legal-scalar controls. A zero-disk in-memory probe compiled the current shared scalar helper plus production-extracted validation/hash members and proved high/low rejection, optional `NULL` acceptance, valid replacement/astral acceptance, strict hash fallback failure, and distinct legal hashes. Formal project xUnit, real SQL persistence/tamper, restart/restore, and operator evidence remain pending behind the recorded local resource/live-environment gates. Replay tuple remains Transport `openai-transport/v8`, Handler `semantic-kernel-json/v10`, SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**.

## 26. Persisted action-journal reconstruction integrity

Write-time admission is not sufficient when an existing SQL row may have been produced by an older writer, restored from damaged media, or modified outside the repository contract. Every string reconstructed by the action-journal run-attempt, node, prepared-action, transition-state, verified-output, and event readers must therefore be revalidated before it participates in deterministic comparison, compatibility checks, retry classification, output verification, or event delivery. Required/optional length and null semantics remain unchanged; hash columns must be exactly 64 lowercase hexadecimal characters; all non-null strings must be well-formed UTF-16 scalar sequences.

A violation is an `ActionJournalIntegrityException`, not a transition conflict, provider failure, or retry signal. The exception retains the local validation exception for diagnosis but exposes only the opaque durable entity identifier and field name. It must not include, normalize, log, repair, or write back the rejected value. The worker must fail closed and leave the row unchanged for reviewed operator investigation. SQL reader projections and ordinals remain unchanged by this boundary.

Repository regression and zero-disk production-member probes cover malformed high/low surrogates, required/optional semantics, legal replacement and astral scalars, canonical and noncanonical hashes, inner-cause preservation, and value non-disclosure. Live acceptance still requires real SQL tamper/corruption fixtures across each reader family, proof of no action/provider redispatch, restart and backup/restore evidence, alerting, and runbook execution. Replay tuple remains Transport `openai-transport/v8`, Handler `semantic-kernel-json/v10`, SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**.

## 27. Persisted action-journal enum and finalization reconstruction integrity

SQL `tinyint` values are not trusted merely because they can be cast to a CLR enum. Every action-journal enum reconstructed from a SQL reader or `INSERT`/`UPDATE OUTPUT` row must pass `Enum.IsDefined` before it enters a run, node, action, replay, event, or finalization domain object. This covers run-attempt status and finalization target, node status, action status, replay class, event from/to status, transition output, and finalization convergence. An unknown byte is an `ActionJournalIntegrityException`; it is not a new forward-compatible state, transition conflict, provider failure, or retry signal.

The exception identifies only the opaque durable entity and field. It must not include the rejected numeric value, mutate the row, normalize the state, or continue into a default switch branch. Existing SQL projection order is unchanged. The finalization-convergence reader also reapplies the established optional text bounds to `FailureClass` (64) and `ErrorCode` (128) before deciding whether a physical action can be terminalized.

Repository evidence includes direct defined/undefined enum regressions for all four durable enum types, finalization text-bound regressions, a zero-disk current-production-member behavior probe, and an AST proof that all 18 SQL enum casts are wrapped while the 12 affected reader/output ordinal traces remain unchanged. Formal project xUnit and controlled live SQL corruption remain pending behind their recorded gates. Live acceptance must corrupt each durable enum family and the two finalization text fields, prove fail-closed reconstruction without provider/command redispatch or row mutation, and capture restart, alert-redaction, backup/restore, and reviewed operator-recovery evidence. Replay tuple remains Transport `openai-transport/v8`, Handler `semantic-kernel-json/v10`, SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**.

## 28. Persisted action-journal counter reconstruction integrity

SQL `int` conversion is not sufficient validation for durable control counters. Every reconstructed action-operation `DispatchCount` must be either `0` (not physically dispatched) or `1` (dispatch recorded exactly once). Every reconstructed `EventSequence` and action-event `OperationSequence` must be in `1..int.MaxValue`. These checks apply to ordinary SELECT readers, finalization convergence, and rows returned from `INSERT`/`UPDATE OUTPUT` before the value participates in writer-artifact compatibility, idempotency, state transition, event append/delivery, retry classification, or any physical action decision.

An out-of-range value is durable corruption and raises `ActionJournalIntegrityException` with only the opaque entity identity and field name. It is not clamped, reset, inferred from status, treated as a transient SQL/provider error, or written back. The rejected integer is omitted and there is no nested exception containing it. Existing SQL projections, reader ordinals, schema, transition rules, first-write-wins behavior, fencing, and Replay identity remain unchanged.

Repository regression source covers `DispatchCount=-1/2`, `EventSequence=0`, legal dispatch boundaries `0/1`, and legal sequence boundaries `1/int.MaxValue`. Zero-disk current-member probes and AST/ordinal comparison are focused repository evidence only. Production acceptance still requires controlled live SQL corruption across prepare/select/transition/finalization/event readers, negative proof of provider or command redispatch and row mutation, restart and backup/restore behavior, redacted alerting, and reviewed operator recovery. Replay tuple remains Transport `openai-transport/v8`, Handler `semantic-kernel-json/v10`, SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**.

## 29. Action-event sequence capacity exhaustion

`EventSequence=int.MaxValue` is a valid persisted value for reconstruction, evidence inspection, and terminal/idempotent reads, but it has no representable successor. Any operation that needs to append another durable action event must therefore fail before row mutation instead of relying on CLR checked overflow or SQL integer arithmetic. Exhaustion is a durable integrity/capacity incident, not a transient database/provider failure and not permission to reset, wrap, clamp, renumber, or redispatch the action.

Both advancing paths use the same `AdvancePersistedEventSequence` boundary. Ordinary transition evaluates it after idempotent and allowed-transition checks but before creating the SQL mutation command, then supplies the validated successor as `@NextEventSequence`; transition SQL does not calculate `o.EventSequence + 1`. Run-finalization evaluates the same boundary before creating its update command. `int.MaxValue - 1` advances to `int.MaxValue`; a later advancing transition raises `ActionJournalIntegrityException` containing only the opaque operation identity and `EventSequence`, with no rejected integer and no inner exception. The surrounding serializable transaction must leave all operation, event, run-attempt, writer-artifact, lease, and fencing facts unchanged.

Repository regression source covers the exact helper boundary plus ordinary transition and finalization-convergence no-mutation fixtures. Focused zero-disk compilation and behavior evidence is not formal project xUnit or live SQL acceptance. Production acceptance must execute both SQL fixtures, include a multi-operation finalization rollback case, prove no physical provider/command dispatch or event append, verify restart and backup/restore behavior, and retain redacted alert and reviewed operator-recovery evidence. The separate durable-operation store advancement paths are not covered by this action-journal closure and require their own bounded assessment. Replay tuple remains Transport `openai-transport/v8`, Handler `semantic-kernel-json/v10`, SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**.

## 30. Durable-operation lifecycle sequence capacity exhaustion

`agent.AgentActionOperations.EventSequence=int.MaxValue` remains a valid durable fact for reconstruction, idempotent replay, evidence inspection, and terminal reads, but no state-changing lifecycle operation may derive a successor from it. The prepared-to-dispatched, dispatched-to-observed, observed-to-verified, and dispatched-to-manual-recovery paths share `AdvancePersistedEventSequence`; the store does not use unchecked integer wraparound, SQL arithmetic, reset, clamp, renumbering, or best-effort repair.

The guard runs only after the caller's lease, operation state, frozen contract, and idempotency conditions are validated, but before the first side-effect boundary. Dispatch authorization checks capacity before approval consumption and before constructing its operation mutation command. Observe checks before inserting the immutable receipt, verify checks before writing verification facts, and manual recovery checks before writing quarantine metadata. Exhaustion raises `DurableOperationIntegrityException` containing the opaque operation identity and `EventSequence`, without the rejected integer or an inner overflow exception. The serializable transaction must leave status, dispatch count, external identity, receipt/observation, verification, recovery metadata, writer artifacts, lease/fencing facts, and event rows unchanged.

Repository regression source covers the legal last advance and each of the four no-mutation exhaustion paths. Current zero-output evidence proves syntax, unchanged production SQL/raw-string blocks, unchanged reader calls, and guard ordering, but it is not formal project xUnit or controlled SQL execution. Local production acceptance must execute every fixture, prove no command/provider dispatch or approval consumption, repeat after restart and backup/restore, and exercise redacted alerting and reviewed recovery. Replay tuple remains Transport `openai-transport/v8`, Handler `semantic-kernel-json/v10`, SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**.

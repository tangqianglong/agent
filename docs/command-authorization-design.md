# 生产级命令三态授权设计

## 1. 文档状态与决策摘要

- 文档状态：**核心代码与 SQL 合同已落地，当前是生产候选；真实基础设施验收尚未完成**。
- 适用范围：`F:\kakou` 的 headless、可接管、SQL durable Worker 命令执行路径。
- `Hard Policy = Pass | Deny`。
- `Authorization Policy = Allow | Deny | RequireApproval`。
- hard-policy `Deny` 永远优先，任何授权策略或 grant 都不能覆盖。
- `AgentCommandAuthorization` 使用 exact executable + first verb 分类；Production Worker 必须显式提供完整 dotnet/git 分类并以 `Deny` 作为 fallback。
- `AwaitingApproval` 区分 `SourceIntegration` 与 `CommandExecution`。
- 命令审批使用独立模型、SQL 表、API、专用 Header、凭据和数据库权限，不复用源码集成 `/approve`、`/reject`；operator credential 是完整 `{ApiKey, CredentialIdSha256, ActorSha256, Role, ProjectScopeSha256, NotBeforeUtc, ExpiresAtUtc, RevokedAtUtc?}` 配置，其中认证因子、credential instance、principal 与 authorization binding 分离，不是无 scope 的共享 Key，也不从 API key 推导 actor 或 credential ID。
- grant 是 one-shot exact capability，只授权一个确定的 operation 和一个确定的 canonical command/environment。
- grant 消费与 `AgentActionOperations` 的 `Prepared -> Dispatched`、`DispatchCount 0 -> 1` 在同一个 SQL `SERIALIZABLE` 事务中完成。
- 非 SQL durable 路径没有命令审批的 permissive fallback；resolver 默认 fail closed。
- 本项目不使用 stdin 或当前进程内存中的交互确认作为生产审批机制。

本文中的“已落地”只表示源码、migration、静态合同以及本地可运行测试已存在；不表示真实 SQL Server、多 Worker、Docker/Kubernetes 或网络分区验收已经通过。本文中的“必须”是生产安全不变量；偏离必须项需要新的威胁分析、迁移方案和负向测试。

## 2. 当前实现边界

### 2.1 已落地

1. `ICommandHardPolicyEvaluator` 与 `CommandHardPolicyDisposition.Pass/Deny`；`ShellTool` 在 execute、reconcile、cleanup 到达 backend 前重新检查 hard policy。
2. `AgentCommandAuthorization` 配置化 exact-verb policy：`Allow/Deny/RequireApproval` 三态、default-deny fallback、规则重叠拒绝、稳定 canonical SHA-256 policy identity。
3. `AddCodingAgent()`、API/Worker 正式宿主和 `DurableCommandExecutor` 兼容构造路径均不再注册 allow-all 默认策略；未知 executable/verb 默认拒绝。
4. Production Worker 启动时要求显式 `AgentCommandAuthorization` section、精确两条 dotnet/git rule、每个 canonical verb 恰好分类一次，并拒绝非 `Deny` fallback。
5. authorization policy 在 hard policy 之后求值；hard deny 不可被 approval 覆盖。完整 authorization policy digest、hard policy digest、command/workspace/execution/target/tool identity 与 operation input hash 一起冻结进 approval binding。
6. `AgentJobWaitKind.SourceIntegration/CommandExecution` 与 durable `AgentJobWaitState` 已接入 Job 挂起、序列化、恢复和 API 隔离；legacy source wait 继续按明确兼容规则读取。
7. `RequireApproval` 会在 fenced Worker 路径创建 deterministic approval identity，原子持久化 Pending request、`AwaitingApproval(CommandExecution)`、事件与 lease release；operation 保持 `Prepared/0`。
8. `SqlServerDurableCommandApprovalResolver` 通过存储过程读取并校验完整 execution chain、binding、SQL-clock effective status 与 operation/approval 配对状态。
9. `SqlServerDurableOperationStore.AuthorizeDispatchAsync()` 通过受限存储过程完成 exact approval proof 校验、one-shot `Granted -> Consumed` 与 `Prepared/0 -> Dispatched/1` 的同事务消费；runtime store 不直接 DML approval 表。
10. 独立 operator API 已落地：pending list、detail、grant、deny；每个 credential 同时冻结独立 API key、Reader/Denier/Approver role 与 exact project scope，使用 Idempotency-Key、可选 ticket、expected execution scope 与 `ExpectedUpdatedAt` CAS，不接受客户端改写 actor、role、scope、binding 或 expiry。
11. grant/deny 与 Job requeue、Job/approval events 在 SQL 事务中收敛；源码审批 API 与命令审批 wait-kind 交叉调用保持隔离并 fail closed。
12. expiry reaper 已落地 bounded keyset pagination 和原子 `Expired + Job requeue` wrapper；使用 SQL 时间，不由 API/Worker 本地时钟决定 expiry。
13. Job cancellation 已扩展 `Cancelled` approval 终态，并有 cancellation/decision/expiry 竞争合同；终态不能复活。
14. SQL schema validator、runtime permission validator、operator permission validator覆盖 approval request/event 表、procedure、索引、约束、ownership chain、GRANT/DENY 与禁止直接 DML。
15. authorization/approval reason code、状态、等待时长、resolver/dispatch/reaper outcome 已进入结构化日志、指标或 durable event 合同；输出不依赖 raw argv/env/path。
16. 单元和进程内集成测试已覆盖 policy canonicalization、default deny、overlap/missing verb、hard-deny precedence、approval binding mutation、挂起/恢复、operator 安全、expiry/cancellation race 与生产宿主启动合同。

### 2.2 尚未完成的生产验收

以下不得因本地构建或 skipped external tests 而宣称已具备：

- 真实 SQL Server 上 request/decision/consume/expiry/cancel 的故障原子性、锁计划、死锁行为与 failover 结果；
- 多 Worker lease takeover、fencing、网络分区、进程崩溃和 mixed-version rollout；
- 真实 Docker daemon/mTLS backend 证明 denied/expired/mismatch 时 invocation=0；
- Kubernetes CNI/CSI/Ingress/kubelet、Pod eviction、Secret rotation 与 OTLP backpressure；
- operator API 的企业身份、OIDC/mTLS、细粒度 RBAC、双人复核、工单/PAM 与 break-glass 集成；
- 高并发审批队列容量、长期 soak、归档/恢复、防篡改审计和灾备演练；
- 复杂 shell、间接脚本、构建插件、下载后执行及数据外泄内容检测；
- 真实 GitHub Actions/OIDC/GHCR 发布链和受信 publisher/provenance 验收。

## 3. GitHub 官方项目参考与采用边界

这些项目只作设计输入，不形成兼容承诺，也不替代本项目的 SQL durable、lease/fencing、replay 和 headless 约束。

### 3.1 OpenHands confirmation modes

OpenHands Software Agent SDK 提供 confirmation policy 抽象，包括始终确认、从不确认以及按风险分析决定是否确认的模式，并通过等待确认事件暂停 agent loop：

- [Confirmation Policies](https://docs.openhands.dev/sdk/api-reference/policies)
- [Add Confirmation to Your Agent](https://docs.openhands.dev/sdk/guides/agent-contextualization/confirmation)
- [官方源码：confirmation_policy.py](https://github.com/OpenHands/software-agent-sdk/blob/main/openhands/sdk/security/confirmation_policy.py)

采用：执行前独立策略判定、显式等待状态、Allow/RequireApproval 与 hard deny 分层。

不采用：同进程 confirmation event、stdin/终端 UI、内存等待、跨 Job/RunAttempt/Operation 复用确认结果。

### 3.2 Block Goose permissions

Goose 官方资料描述工具级 `Always Allow`、`Ask Before`、`Never Allow` 等权限层级，并强调更严格规则优先：

- [官方源码文档：Developer MCP / Tool Permission Levels](https://github.com/aaif-goose/goose/blob/main/documentation/docs/mcp/developer-mcp.md)
- [官方配置文档](https://github.com/aaif-goose/goose/blob/main/documentation/docs/guides/config-files.md)

采用：allow/ask/deny 三态、deny 优先、稳定 reason code 与可审计规则来源。

不采用：会话级 always allow、仅按工具名或命令前缀授权、用 glob/regex/prefix 产生可跨操作 grant。

### 3.3 Cline auto-approve

Cline 官方文档按操作类别控制 auto-approve，并对 execute commands 等高风险能力提供额外边界：

- [Auto Approve](https://docs.cline.bot/features/auto-approve)

采用：命令执行独立开关与审计、自动授权仍受 hard policy 和风险上限约束、用户可见摘要不等于实际 dispatch 输入。

不采用：session-wide auto-approve、通配符/前缀 grant、把 UI 点击授权给后来发生变化的命令。

### 3.4 GitHub gh-aw security

GitHub Agentic Workflows 官方资料强调 staged execution、最小权限、受控网络、safe outputs 和不可信输入隔离：

- [Security Architecture](https://github.github.com/gh-aw/reference/security/)
- [Safe Outputs](https://github.github.com/gh-aw/reference/safe-outputs/)
- [Threat Model](https://github.github.com/gh-aw/reference/threat-model/)
- [官方仓库](https://github.com/github/gh-aw)

采用：分析与副作用分阶段、API/Worker/backend 最小权限、不可信模型输出不能自行取得高权限、日志与审批摘要必须 safe-output。

不采用：不宣称兼容 gh-aw workflow/safe-output 格式；其边界不能替代实际命令执行点的 hard policy 与 backend isolation。

### 3.5 Open SWE repository authorization

Open SWE 的官方仓库把可接受的 GitHub organization/repository 与受信 actor/custom authorization 放在入口控制面显式配置，而不是把任意仓库字符串直接视为授权：

- [官方仓库](https://github.com/langchain-ai/open-swe)

采用：repository/project scope 必须成为认证主体的一部分，并在 list、detail、decision 和持久化层重复执行 exact 隔离。

不采用：不把 GitHub actor、repository 名称或 webhook 入口检查自动等同于本项目的 durable SQL authorization；外部身份到稳定 `SourceIdentity` 的映射仍必须由受信控制面签发和审计。

### 3.6 Kubernetes Agent Sandbox

Kubernetes Agent Sandbox 的官方 threat model 把共享控制面中的认证、Kubernetes RBAC、跨租户隔离以及 Agent workload 的不可信执行面作为独立边界：

- [官方仓库](https://github.com/kubernetes-sigs/agent-sandbox)
- [官方 Threat Model](https://github.com/kubernetes-sigs/agent-sandbox/blob/main/docs/security/threat_model.md)

采用：API/operator 控制面与 Worker sandbox 分离；tenant/repository scope 不能只靠 NetworkPolicy 或 Pod 边界，必须同时由认证层和 SQL 查询/事务谓词约束。

不采用：不把 namespace、Pod label、sandbox runtime 或 Kubernetes RBAC 单独解释为 command-approval tenant authorization，也不把 runtime isolation 解释为 one-shot/exactly-once 保证。

### 3.7 SWE-ReX runtime boundary

SWE-ReX 官方仓库把 execution runtime 作为容器或远程部署边界来管理：

- [官方仓库](https://github.com/SWE-agent/SWE-ReX)

采用：把执行后端视为独立不可信副作用面，继续保留 point-of-use hard-policy、immutable execution identity 和 backend invocation 证据。

不采用：runtime sandbox 不能替代 durable authorization、project-scope RBAC、SQL one-shot consumption、lease/fencing 或企业身份治理。

## 4. 安全不变量

1. **Hard deny precedence**：hard policy 返回 `Deny` 时，不查询、不消费、不接受 grant，不调用 backend。
2. **Point-of-use re-evaluation**：Worker 重新 claim 后必须重新求值 hard policy；`ShellTool` 到 backend 前仍再次求值。
3. **No implicit approval**：超时、SQL/API/身份失败、未知枚举/schema、fingerprint 缺失、反序列化失败都不能退化为 `Allow`。
4. **Exact binding**：grant 只绑定一个 Job/Run/RunAttempt/Operation 和一个规范化命令环境。
5. **One shot**：grant 最多成功消费一次，且不能出现“operation 已 dispatch、grant 未消费”或相反状态。
6. **No old-worker bypass**：不了解授权 schema 的旧 Worker 不得 claim/dispatch 需要授权的 Job。
7. **Lease/fencing required**：只有持有当前 lease/fencing token 的 SQL durable Worker 能消费 grant 并 dispatch。
8. **API cannot dispatch**：API 只记录人类决定并重新排队，不能修改 operation 为 Dispatched 或调用 backend。
9. **Worker cannot forge actor**：actor 来自认证上下文，不能由请求 body 自报，Worker 不能伪造 Granted。
10. **Source/command isolation**：源码 approve/reject 不能处理 CommandExecution；命令 grant/deny 不能处理 SourceIntegration。
11. **No sensitive persistence**：不存 raw argv、环境值、凭据、绝对路径或源码内容。
12. **No wildcard capability**：不支持 glob、regex、prefix、session-wide、permanent、repository-wide 或 user-wide grant。
13. **Database time**：expiry/decision/consumption 使用 SQL 时间，不信任 API/Worker 主机时钟。
14. **Stable comparison**：schema、hash、contract ID、fingerprint 使用 ordinal、固定长度、规范化后的精确比较。
15. **Approval stickiness**：operation 进入审批等待后，policy 后来变为 Allow 也不能静默绕过；必须消费精确 grant 或显式、可审计地 supersede。
16. **Scoped operator principal**：operator 身份是 `{ActorSha256, Role, ProjectScopeSha256}`；任一分量变化都会改变 authorization digest，不能只校验 API key。
17. **Storage-enforced scope**：pending list、detail 和 decision procedure 都必须按 `ProjectScopeSha256` exact 过滤；跨 scope UUID 对 detail/decision 表现为 not found，禁止凭 UUID 枚举。
18. **Stable non-sensitive source identity**：project scope 只能由受信控制面提供的稳定 `SourceIdentity` 派生，不能使用 `ProjectPath`、Pod mount path 或 Worker 本地路径；原始 identity 不得包含凭据、连接串或个人信息。
19. **Bounded credential continuity and revocation**：operator credential 的基础窗口是 UTC 半开区间 `[NotBeforeUtc, ExpiresAtUtc)`，单个窗口为 15 分钟至 24 小时；可选 `RevokedAtUtc` 将有效终点缩短为 `min(ExpiresAtUtc, RevokedAtUtc)`。同一 Actor 可以持有多个 role/scope binding；只有同一 authorization binding 的 current/next credential 必须保持 exact actor/role/scope 并使用不同 credential ID。每个配置 scope 必须由 active Approver 连续覆盖启动 warning horizon，运行时 effective coverage 不足先令 readiness `Degraded`/`503` 排空，覆盖归零则 `Unhealthy`/`503`。

## 5. 威胁模型

### 5.1 资产

- Worker 宿主机、容器、Docker daemon、Kubernetes API 与 execution target；
- 工作区、worktree、源码、产物与凭据；
- command environment、TLS key、token、cloud credential；
- SQL journal、approval audit、lease/fencing 单调性；
- 审批身份、工单关联与外部副作用恢复正确性。

### 5.2 攻击者与故障来源

- prompt injection、恶意仓库内容或工具输出诱导的模型；
- 恶意任务提交者或无权审批者；
- 被攻陷/版本过旧的 API 或 Worker；
- 并发 Worker、陈旧 lease owner、重放请求；
- SQL 超时、死锁、failover、网络分区和进程崩溃；
- 审批展示与执行输入之间的 TOCTOU；
- 可变 symlink/reparse point、workspace incarnation、environment、target 或 tool artifact；
- 日志/错误/metric label 的秘密与高基数泄漏。

### 5.3 必须阻断

| 场景 | 必须结果 |
|---|---|
| 模型把危险命令伪装成普通命令 | hard/auth policy 拒绝或要求审批；模型文本不能授权 |
| 批准后 argv/cwd/env/inheritance 改变 | binding mismatch，grant 不可消费 |
| 批准后 hard policy 收紧 | hard deny；不查询/消费 grant；backend invocation=0 |
| target/tool/environment 漂移 | fingerprint mismatch；旧 grant 作废，不 dispatch |
| 两个 approver 同时 grant/deny | expected Status/UpdatedAt + idempotency CAS 仅一个决定获胜 |
| 两个 Worker 同时消费 | lease/fencing + serializable CAS 仅一个成功 |
| API 在 grant 与 requeue 之间崩溃 | 同事务，不产生分裂状态 |
| Worker 在 consume 与 dispatch 之间崩溃 | 同事务，不产生半消费 |
| dispatch commit 后、backend 前崩溃 | 按 durable reconcile 合同处理，不盲目重发 |
| 旧 Worker claim 新授权 Job | route/contract admission 拒绝 |
| source `/approve` 处理 command wait | 409，且无 Git/worktree/cleanup 副作用 |
| grant 到期瞬间并发消费 | 锁内 SQL 时间决定；过期不消费 |
| API 重放 | idempotency + actor/action scope 返回幂等结果或冲突 |

### 5.4 剩余风险

- SQL commit 到 `Process.Start` 的窄 TOCTOU；
- 外部进程已启动但 receipt 未持久化的未知结果窗口；
- 审批人误判或被社会工程欺骗；
- backend、内核、容器运行时、Docker/Kubernetes 自身漏洞；
- 身份提供方或工单系统被攻陷。

## 6. 两层策略模型

### 6.1 Hard Policy

输出仅允许：

```text
Pass(normalizedCommand, schemaVersion, reasonCode, fingerprint)
Deny(schemaVersion, reasonCode, safeMessage)
```

职责包括参数限制、executable/capability、backend isolation、denied argument prefix、environment、workspace/path/link/cwd containment，以及 execute/reconcile/cleanup point-of-use 复核。

`Pass` 必须有 normalized command 且 schema 匹配；缺失/未知按 Deny。fingerprint 绑定规则集、配置摘要、evaluator schema 和必要 artifact identity，但不得包含 raw secret。

### 6.2 Authorization Policy

仅在 hard policy Pass 后调用：

```text
Allow(schemaVersion, reasonCode, policyFingerprint)
Deny(schemaVersion, reasonCode, policyFingerprint)
RequireApproval(schemaVersion, reasonCode, policyFingerprint, expiryPolicy)
```

它负责风险/capability/target/tenant 规则、稳定 reason code、policy fingerprint 和服务端最大 TTL；不能放宽 hard policy、修改 normalized command、接受用户传入 always-allow 或产生跨 operation capability。

### 6.3 决策顺序

```text
Hard Policy
  Deny -> 拒绝，不读取 grant，不调用 backend
  Pass -> Authorization Policy
            Deny            -> 拒绝
            Allow           -> 普通 durable dispatch
            RequireApproval -> 持久化等待并释放 lease
```

重新 claim 后必须重复。grant 只是 RequireApproval 分支的附加条件，不是第四种 hard-policy 结果。

## 7. Canonical command 与 exact binding

### 7.1 必须绑定

- `JobId`、`RunId`、`RunAttemptId`、`OperationId`；
- canonical command hash：executable identity、ordered argv、canonical cwd/workspace incarnation、effective environment identity、inheritance mode；
- hard-policy schema/contract/fingerprint；
- authorization-policy schema/contract/fingerprint；
- execution-environment schema/contract/fingerprint；
- target-environment schema/contract/fingerprint；
- tool artifact schema/contract/fingerprint；
- operation `InputHash`；
- expiry、actor、idempotency；
- approval request schema 与 binding schema。

任一项缺失、未知或不匹配都 fail closed。

### 7.2 Canonical encoding

推荐版本合同 `command-approval-binding/v1`：

1. UTF-8 无 BOM 的确定性编码；
2. 长度前缀或 canonical JSON，不依赖区域设置、属性枚举顺序或平台默认路径比较；
3. argv 保留顺序、空字符串和参数边界，禁止简单空格拼接；
4. environment key 按 ordinal 排序，明确 `ClearAndExplicit`/`AllowlistedInheritance`，其他模式拒绝；
5. raw env value 可参与瞬时 hash，但不得持久化或输出；
6. cwd 绑定 workspace-relative identity、workspace incarnation 与 no-follow/canonicalization 结果；
7. executable 绑定 logical name 与 artifact identity，raw host path 只在执行点使用；
8. SHA-256 保存为 64 位小写十六进制，binary collation 精确比较；
9. schema 升级不原地重解释旧 grant。

```text
CanonicalCommandHash = SHA256(canonical command envelope)
ApprovalBindingHash   = SHA256(
  binding schema + Job/Run/RunAttempt/Operation
  + CanonicalCommandHash + policy fingerprints
  + execution/target/tool fingerprints
  + OperationInputHash + ExpiresAt)
```

actor 与 idempotency用于审计和重放防护，不改变命令本体，但必须持久化并参与决定/消费条件。

### 7.3 禁止的 grant

不支持 executable/verb/argv/cwd/env glob、regex、prefix、“本 Job 后续全部命令”、session-wide、permanent、repository/tenant/user-wide、跨 Operation 复制或延长 expiry 复活。策略可用规则分类，最终 grant 必须 one-shot exact binding。
## 8. 状态机

### 8.1 Job 等待类别

`AgentJobStatus.AwaitingApproval` 必须配合：

```text
AgentJobWaitState.Kind = SourceIntegration | CommandExecution
```

兼容规则：

- `AwaitingApproval + WaitState=null + Result.Approval!=null` 仅按 legacy SourceIntegration 解释；
- 新源码等待显式写 SourceIntegration；新命令等待显式写 CommandExecution；
- `AwaitingApproval + WaitState=null` 且无 legacy source checkpoint 是损坏状态，不能猜测或批准。

### 8.2 Approval request 状态

| 状态 | 含义 | 可转移到 |
|---|---|---|
| `Pending` | 等待命令审批 | Granted、Denied、Expired、Cancelled |
| `Granted` | 已批准、未消费 | Consumed、Expired |
| `Denied` | 人工拒绝，backend 未调用 | 终态 |
| `Expired` | SQL 时间达到或超过 expiry | 终态 |
| `Consumed` | 已与 dispatch 原子消费 | 终态 |
| `Cancelled` | Job 取消时原子退休仍 Pending 的 request | 终态 |

禁止终态复活，禁止 `Consumed/Denied/Expired/Cancelled -> *`，禁止把终态重置为 Pending。当前六态尚不表达 Superseded；策略/binding 漂移不能通过原地改写 request 解决，只能 fail closed 或使用新的 operation identity。

### 8.3 RequireApproval 等待

```text
Worker 持有 lease/fence
  -> operation = Prepared / DispatchCount=0
  -> hard policy Pass
  -> authorization policy RequireApproval
  -> SQL SERIALIZABLE:
       校验 Job/RunAttempt/Operation/lease/fence
       插入或幂等读取 Pending approval request
       Job -> AwaitingApproval(CommandExecution)
       清除 Job lease owner/expiry，保持 fencing 单调
       写 audit/outbox
  -> commit
  -> Worker 停止该 Job，不保持 heartbeat，不占执行槽
```

request、Job wait state、lease release 必须同事务。等待期间 operation 必须保持：

```text
Status = Prepared
DispatchCount = 0
ExternalIdentity = NULL
DispatchedAt = NULL
```

### 8.4 Grant

```text
Authenticated command approver
  -> POST .../command-approvals/{approvalId}/grant
  -> SQL SERIALIZABLE:
       校验权限、idempotency、expected Status/UpdatedAt、expiry
       request 必须 Pending
       Job 必须 AwaitingApproval(CommandExecution)
       Pending -> Granted
       Job -> Queued，清理 WaitState
       写 audit/outbox
  -> commit
```

这里仅记录 grant 并重新排队，**不消费 grant、不 dispatch、不调用 backend**。

### 8.5 重新 claim 与原子消费

```text
SQL durable Worker 重新 claim
  -> 校验 route/schema
  -> 重建 normalized command 与 fingerprints
  -> 重新求值 hard policy
       Deny -> 不查询 grant；backend=0
  -> 重新求值 authorization policy
       Deny -> 不消费 grant；backend=0
       RequireApproval -> 查找 exact Granted request
       Allow + 历史 request -> 不静默绕过，走显式 supersede
  -> AuthorizeDispatchAsync(proof)
       同一个 SQL SERIALIZABLE 事务：
         锁定并校验 Job/RunAttempt/Operation/request
         exact compare binding/fingerprint/expiry
         Granted -> Consumed
         Prepared -> Dispatched
         DispatchCount 0 -> 1
         写 operation event + authorization audit
  -> commit
  -> ShellTool 在 backend 前再次 hard-evaluate
  -> 再次 Pass 才调用 backend
```

### 8.6 Deny、过期、取消与漂移

推荐 v1 deny 语义：

1. deny API 原子执行 `Pending -> Denied` 与 `AwaitingApproval(CommandExecution) -> Queued`，不直接修改 operation journal。
2. Worker 重新 claim 后，持有 lease/fence 将仍为 Prepared/0 的 operation 收敛为稳定授权拒绝失败，`DispatchCount=0`、backend invocation=0。
3. orchestrator 可按现有工具失败合同选择替代命令；不能把 deny 伪装为命令成功。
4. 首个切片若不支持继续规划，可以 fail 当前 Job，但错误分类必须为 `command-authorization-denied`，不能执行命令。

Pending/Granted expiry 必须使用 SQL 时间。Job cancellation 已能把仍 Pending 的 request 与 Job 终态原子收敛为 `Cancelled`；decision、expiry 与 cancellation 竞争只能产生一个合法终态。Granted request 不得在无法证明未被消费时被 cancellation 伪造为未执行。Superseded 仍未建模：operation 已非 Prepared、policy/binding 漂移或 route 不兼容时，不得改写原 request 的 binding/hash、重置状态或复用原 actor 决定；hard Deny 直接拒绝，其他情况 fail closed，并由新的 operation identity 或未来 expand-only 状态迁移承载再次审批。

## 9. 数据库合同与已落地实现

### 9.1 已落地审批表 `agent.AgentCommandApprovalRequests`

该表是 expand-only 的生效存储合同。runtime 角色保持无直接 DML 权限，只能通过已签名、启动期校验的存储过程完成 request、decision、expiry、consume 与 cancellation 状态迁移；operator 使用独立连接和最小权限过程。

| 字段 | 已落地类型 | 约束/用途 |
|---|---|---|
| `ApprovalId` | `uniqueidentifier` | clustered PK |
| `JobId` | `uniqueidentifier` | FK AgentJobs |
| `RunId` | `uniqueidentifier` | exact binding；当前无独立父表 FK |
| `RunAttemptId` | `uniqueidentifier` | FK AgentRunAttempts；与 JobId/RunId 组成 exact run scope |
| `NodeExecutionId` | `uniqueidentifier` | FK AgentNodeExecutions；与 RunAttemptId 组成 exact node scope |
| `OperationId` | `uniqueidentifier` | FK AgentActionOperations；与 NodeExecutionId 组成 exact operation scope，且全表唯一 |
| `ProjectScopeSchemaVersion` | `smallint` | 固定为 1；标识 scope derivation contract |
| `ProjectScopeSha256` | `char(64)` BIN2 | `SHA256(UTF8("explicit" + NUL + SourceIdentity))` 的 canonical lowercase digest；list/get/decision exact tenant/repository boundary |
| `Status` | `tinyint` | 0 Pending、1 Granted、2 Denied、3 Expired、4 Consumed、5 Cancelled |
| `RequestSchemaVersion` | `smallint` | 固定为 1 |
| `CommandFingerprintSchemaVersion` | `smallint` | `> 0` |
| `CommandFingerprintSha256` | `char(64)` BIN2 | canonical command exact digest |
| `WorkspaceFingerprintSchemaVersion` | `smallint` | `> 0` |
| `WorkspaceFingerprintSha256` | `char(64)` BIN2 | workspace/source exact digest |
| `HardPolicySchemaVersion` | `smallint` | `> 0` |
| `HardPolicySha256` | `char(64)` BIN2 | hard-policy exact digest |
| `AuthorizationPolicySchemaVersion` | `smallint` | `> 0` |
| `AuthorizationPolicySha256` | `char(64)` BIN2 | authorization-policy exact digest |
| `ExecutionEnvironmentSchemaVersion` | `smallint` | `> 0` |
| `ExecutionEnvironmentSha256` | `char(64)` BIN2 | execution environment exact digest |
| `TargetEnvironmentSchemaVersion` | `smallint` | `> 0` |
| `TargetEnvironmentSha256` | `char(64)` BIN2 | target environment exact digest |
| `ToolArtifactSchemaVersion` | `smallint` | `> 0` |
| `ToolArtifactSha256` | `char(64)` BIN2 | tool artifact exact digest |
| `OperationInputHash` | `char(64)` BIN2 | 必须与 operation InputHash exact compare |
| `RequestReasonCode` | `nvarchar(128)` BIN2 | 非空稳定 reason code |
| `RequestedAt` | `datetimeoffset(7)` | SQL request time |
| `ExpiresAt` | `datetimeoffset(7)` | 必须晚于 RequestedAt |
| `DecisionAt` | `datetimeoffset(7)` nullable | SQL decision/expiry time |
| `DecisionActor` | `nvarchar(256)` BIN2 nullable | 配置提供的稳定 canonical `ActorSha256`；API key 只是认证因子，禁止 token/claims dump |
| `DecisionAuthorizationSha256` | `char(64)` BIN2 nullable | `ActorSha256 + role + ProjectScopeSha256` 的 domain-separated authorization digest；终态授权证据 |
| `DecisionReasonCode` | `nvarchar(128)` BIN2 nullable | 稳定 decision reason |
| `DecisionTicketHash` | `char(64)` BIN2 nullable | 工单引用摘要 |
| `DecisionIdempotencyKeyHash` | `char(64)` BIN2 nullable | decision CAS/idempotency scope |
| `ConsumedAt` | `datetimeoffset(7)` nullable | 与 dispatch 同事务写入 |
| `ConsumedLeaseOwner` | `nvarchar(200)` BIN2 nullable | 消费审计，不是 approver actor |
| `ConsumedFencingToken` | `bigint` nullable | Consumed 时必须 `> 0` |
| `ConsumedDispatchCount` | `int` nullable | Consumed 时固定为 1 |
| `UpdatedAt` | `datetimeoffset(7)` | 单调状态更新时间下界 |

六态是当前冻结合同，包含 `Cancelled`，仍不包含 `Superseded`，也不允许把 Denied/Expired/Cancelled 重置为 Pending。每个 Operation 只允许一个 request；需要再次审批时必须使用新的 operation identity，不能原地复活旧 capability。

### 9.2 已落地约束、索引与仍需事务证明的关系

已落地：

1. `PK_AgentCommandApprovalRequests(ApprovalId)`。
2. `UQ_AgentCommandApprovalRequests_Operation(OperationId)`，确保 one-shot request scope。
3. `IX_AgentCommandApprovalRequests_OperatorPending(ProjectScopeSha256, Status, RequestedAt, ApprovalId)`，使 operator pending 查询从索引首列执行 scope 隔离。
4. `IX_AgentCommandApprovalRequests_JobStatus(JobId, Status, RequestedAt) INCLUDE (RunAttemptId, OperationId, ExpiresAt)`。
5. `IX_AgentCommandApprovalRequests_StatusExpiry(Status, ExpiresAt, RequestedAt) INCLUDE (JobId, OperationId)`。
6. CHECK 强制状态范围、schema version、canonical lowercase hash、reason code、request window、authorization evidence 与完整 lifecycle。
7. Pending 无 decision/consumption；Granted/Denied 必须有非空 actor、authorization digest、reason、decision time 与 idempotency hash；Expired 固定 `system`/`approval.expired`；Cancelled 固定 `system`/`approval.job-cancelled`；两者都不能伪造工单、idempotency、authorization 或 consumption；Consumed 必须来自有效 grant，`ConsumedAt <= ExpiresAt`、fence `> 0`、dispatch count `= 1`。
8. 三个原始父对象 FK（Job、RunAttempt、Operation）与三个 composite scope FK（RunAttempt+Job+Run、Node+RunAttempt、Operation+Node）共同闭合 `Job -> RunAttempt -> Node -> Operation` 执行链，均禁止 cascade delete；三个父表 candidate key 被启动 schema validator 固定。
9. 旧暗表升级先从 Operation 回填 `NodeExecutionId`，并由 Job payload 中 explicit `SourceIdentity` 派生 project scope；缺失、legacy path identity、执行链不匹配或非法 digest 都阻断迁移，不允许用 Worker 当前路径猜测或回填。
10. runtime 角色对暗表显式拒绝 SELECT/INSERT/UPDATE/DELETE/TAKE OWNERSHIP，并拒绝 schema/database/server 关键提权权限；启动权限 validator 还会逐个检查可见数据库 USER securable 上的有效 `IMPERSONATE`，验证实际执行身份同样无这些能力。

复合 FK 证明审批行中的父标识属于同一条执行链；已落地的 request+wait+lease release、decision+requeue、expiry+requeue、grant consume+dispatch 和 job cancellation 过程使用固定锁顺序、CAS/expected-state、完整 binding exact compare 与严格影响行数检查。每次迁移还写入 `AgentCommandApprovalEvents` 审计事件；任一未知状态、过期、fencing 不一致或影响行数异常都会 rollback/fail closed。当前环境尚未对这些锁与原子性合同完成真实 SQL Server 多 Worker、deadlock、failover 和 network partition 故障注入。

当前 operator principal 来自 scoped credential 中显式配置的稳定 `ActorSha256`；API key 只参与 constant-time 认证匹配，不参与 principal 派生，独立 `CredentialIdSha256` 标识 credential instance。actor、role 与 exact `ProjectScopeSha256` 共同进入 `command-approval-operator-authorization/v1` digest，SQL 会重新计算并验证该 digest，list/get/decision 都带 exact scope predicate，跨 scope UUID 返回 not found。凭据的有效终点是 `min(ExpiresAtUtc, RevokedAtUtc)`；同一 Actor 可以持有多个 role/scope binding，而同一 binding 的 current/next Key 使用不同 credential ID 并保持 actor/role/scope，因此 authorization digest 与 rate-limit partition 在轮换期间稳定。operator 只接受专用 Header，任何 ambient `Authorization` Header 都 fail closed。decision ticket/idempotency 只持久化摘要；请求 TTL、查询分页、锁顺序和 deadlock retry 均有源码边界。central revocation、企业 OIDC/mTLS/PAM、双人复核、真实高并发查询计划与容量、长期 retention/归档及数据库故障演练仍未完成，不能仅凭本地 migration 和进程内测试宣称生产审批已经验收。

### 9.3 Operation 与审批审计边界

当前 `AgentActionOperations` 没有新增一组命令授权专用列。operation 继续冻结 `InputHash`、状态、dispatch count、external identity、lease/fence 与 writer artifact；RequireApproval 的 exact capability、hard/auth policy digest、ApprovalId、decision 和 consume 审计冻结在 `AgentCommandApprovalRequests` 与 append-only `AgentCommandApprovalEvents`，并在 `AuthorizeDispatchAsync()` 的同一 SQL 事务中逐字段比对后消费。

这避免在没有迁移必要时复制两套容易漂移的授权真相。若未来为了离线查询把 authorization disposition 或 policy digest 投影到 `AgentActionOperations`，只能采用 expand/backfill/validate 的可空列迁移，且必须证明它们是审批表/事件的不可变派生值；不得让投影列成为绕过 approval binding 的第二授权源。

### 9.4 Job wait state 持久化

上线前必须验证 SQL `Status`、payload 内 `Status/WaitState`、approval row 同事务一致；clone/序列化/恢复/mixed-version 不丢字段；unknown WaitKind fail closed；API list/get 不暴露 raw command。若未来把 WaitKind 提升为独立列，需 expand/backfill/dual-read/dual-write，不能直接改变现有状态数字。

## 10. 原子事务与锁顺序

### 10.1 唯一消费边界

扩展后的 `AuthorizeDispatchAsync()` 接收不可变 `CommandDispatchAuthorizationProof`，至少含当前 command/workspace hash、hard Pass schema/fingerprint、authorization disposition/schema/fingerprint、execution/target/tool fingerprints 与 InputHash；需要审批时还含 ApprovalId、expected Status/UpdatedAt 和服务端 ETag。SQL 事务必须逐字段 exact compare，不能只信客户端或单一汇总 hash。

```text
BEGIN TRANSACTION ISOLATION LEVEL SERIALIZABLE
lock Job -> RunAttempt -> NodeExecution -> ActionOperation -> ApprovalRequest
validate lease/fence/expiry and RunAttempt=Running
validate operation=Prepared and DispatchCount=0
validate ownership/InputHash/current frozen contracts
if hard policy != Pass: fail before grant lookup
if RequireApproval:
  require exact Granted row and SQLNow < ExpiresAt
  exact compare all identities/hashes
  CAS Granted -> Consumed，写 consumed time/lease/fence/artifact
CAS operation Prepared/0 -> Dispatched/1
write authorization audit + operation event/outbox
COMMIT
```

任何 UPDATE 影响行数不是精确 1 都 rollback，并返回可分类的 conflict/integrity/lease-rejected。

### 10.2 锁顺序与 hard deny 三道防线

统一锁顺序：

```text
AgentJobs -> AgentRunAttempts -> AgentNodeExecutions
-> AgentActionOperations -> AgentCommandApprovalRequests -> event/outbox
```

grant/deny API 即使以 ApprovalId 为入口也按此逻辑顺序取得 `UPDLOCK/HOLDLOCK`。死锁重试不得把未知 commit 结果当作未提交重新决定。

hard deny 三道防线：

1. claim 后、grant lookup 前 hard-evaluate；Deny 不读取 capability。
2. SQL 消费事务比较当前 Pass proof 与 grant fingerprint。
3. `ShellTool` backend point-of-use 再次 hard-evaluate；Deny 时 invocation=0，并收敛为安全失败/人工恢复。

若第三道检查在 operation 已记 Dispatched 后拒绝，必须记录稳定事件和“backend 未调用”证据；不能解释为命令已运行或无条件重发。

## 11. API 设计

### 11.1 独立路由

```http
POST /api/jobs/{jobId}/approve
POST /api/jobs/{jobId}/reject

GET  /api/operator/command-approvals
GET  /api/operator/command-approvals/{approvalId}
POST /api/operator/command-approvals/{approvalId}/grant
POST /api/operator/command-approvals/{approvalId}/deny
```

source approval 与 command operator 使用不同路由、credential resolver、rate-limit partition 和数据库连接/权限。禁止增加按 WaitKind 猜副作用的通用 `/approve`。

### 11.2 GET 安全投影

只返回 request/Job/Run/Operation ID、状态与时间、executable logical name、verb/capability、安全参数摘要、workspace-relative cwd 摘要、environment key/inheritance 摘要、reason/risk、fingerprint、ETag 和安全 source/workspace identity。不返回 raw argv、env value、凭据、绝对路径、源码。UI 摘要只帮助人类判断；服务器以 exact binding 为准，不能根据客户端回传摘要重建授权。

### 11.3 grant/deny 请求与响应

当前实现边界：

- operator credential 必须是完整 `{ApiKey, CredentialIdSha256, ActorSha256, Role, ProjectScopeSha256, NotBeforeUtc, ExpiresAtUtc, RevokedAtUtc?}` 元组；legacy `ApiKey`/`ApiKeys` 在 enabled deployment 中显式 fail startup，不能继续作为无 scope shared credential；
- `ApiKey` 是 authentication factor；`CredentialIdSha256` 是独立生成、canonical lowercase 且全配置唯一的 credential instance ID，禁止由 API key 派生；`ActorSha256` 是稳定 principal，必须来自企业 identity subject 的 canonical 映射，不能由 API key、token、display name 或可变 claims dump 派生；
- `DecisionAuthorizationSha256`/`AuthorizationSha256` 绑定 `{ActorSha256, Role, ProjectScopeSha256}`。同一 Actor 可以同时持有多个 role/scope binding；同一 binding 的 current/next credential 必须使用不同 credential ID 并保持 actor/role/scope 不变，因此 authorization digest 与限流 partition 在轮换期间不漂移；
- operator 认证只接受配置的专用 Header；请求只要出现 ambient `Authorization` Header 就 fail closed，不能把普通 Agent Bearer credential 带入 operator 控制面；
- 每个 credential 的基础窗口为 UTC `[NotBeforeUtc, ExpiresAtUtc)`、生命周期 900–86400 秒；可选 `RevokedAtUtc` 必须是 UTC、晚于 `NotBeforeUtc` 且不晚于 `ExpiresAtUtc`，有效终点为 `min(ExpiresAtUtc, RevokedAtUtc)`，请求缓存命中也必须在该终点重新判 invalid；
- 每个配置 project scope 在启动时都必须有 active Approver 连续覆盖 `CredentialExpiryWarningSeconds`；Production 固定 900 秒。coverage 按有效终点计算，进入 warning horizon 时 readiness 为 `Degraded`，归零时为 `Unhealthy`，两者都通过 `/health/ready` 返回 `503`；health data 额外报告 scheduled/revoked credential count；
- `ProjectScopeSha256` 来自稳定、非敏感 `SourceIdentity` 的 v1 digest，不能来自 `ProjectPath`、Pod mount path 或 Worker 当前路径；
- list/get/decision 只访问 credential exact scope；跨 scope detail 与 decision 返回 `404`，不暴露目标 UUID 是否存在；
- `Idempotency-Key` 必须是单值 canonical header，SQL 只持久化受约束 identity/hash；可选 ticket 使用独立 header；
- body 必须携带 exact Job/Run/RunAttempt/Node/Operation scope、`ExpectedUpdatedAt` 和有限 reason code，事务以 expected status/time/scope 做 CAS；
- 客户端不能修改 expiry、binding、fingerprint、command、policy digest 或 actor；
- detail/list 只返回 ID、状态、时间和不可逆 digest，不返回 raw argv、env value、绝对路径或源码。

| 状态码 | 语义 |
|---|---|
| `200` | 决定已 durable，或同 actor/action/idempotency 的幂等重放 |
| `400` | body/header/page/cursor/reason 格式错误 |
| `401` | operator credential 缺失或无效 |
| `403` | credential 已认证，但 role 不允许该 grant/deny action |
| `404` | approval 或 exact execution scope 不存在（包括跨 project scope UUID） |
| `409` | wrong wait kind、状态/时间竞争、相反决定、Job/binding 冲突 |
| `429` | 独立 operator rate limit；不改变决定 |
| `503` | durable SQL、schema 或权限验证不可用，fail closed |

### 11.4 源码审批隔离

source `/approve`、`/reject` 遇到 `AwaitingApproval(CommandExecution)` 必须 409，且不创建 source decision operation、不进入 Git/worktree integrate/reject/cleanup、不清理 command request、不修改 lease/fencing/RunAttempt/operation。command API 处理 SourceIntegration 同样 409、零副作用。
## 12. 权限隔离

### 12.1 应用角色

当前 scoped credential role matrix：

| Role | pending list | detail | grant | deny |
|---|---:|---:|---:|---:|
| `Reader` (`1`) | 是 | 是 | 否 | 否 |
| `Denier` (`2`) | 是 | 是 | 否 | 是 |
| `Approver` (`3`) | 是 | 是 | 是 | 是 |

无论 role 是什么，所有操作都只能访问 credential 绑定的 exact `ProjectScopeSha256`。role/scope 由服务端冻结，body、query、header 不能覆盖；无 grant 权限的 authenticated credential 返回 `403`，跨 scope UUID 返回 `404`。

逻辑职责至少分离：

- `job.submitter`：提交/读取自身 Job；
- `source.approver`：源码集成 approve/reject；
- `command.approval.reader`：读取安全命令摘要；
- `command.approver`：grant；
- `command.denier`：deny，可按组织策略与 grant 合并或分离；
- `command.approval.auditor`：只读审计；
- `worker.command.executor`：创建请求、消费 grant、写 operation journal，但不能伪造 actor；
- `platform.authorization.admin`：策略/rollout 管理，默认不能替代业务 approver。

高风险 target 可增加双人复核或 separation-of-duties，但不属于 v1 基础 wire contract。

### 12.2 数据库权限

推荐存储过程或最小表权限：

- API principal 可读受限 projection，可执行 grant/deny CAS 与 Job requeue；不可把 operation 改为 Dispatched，不可写 consumed 字段。
- Worker principal 可创建 Pending、在 lease/fence 下消费 Granted 并更新 operation；不可把 Pending 改为 Granted，不可伪造 decision actor。
- Auditor principal 只读审计 projection；数据库本身不应存在 raw secret。

### 12.3 防 confused deputy

- API 校验 path `jobId`、`approvalId` 与 row 内 JobId 一致；
- actor tenant/project scope 必须覆盖 Job source identity；
- 知道 UUID 不等于有权限；
- idempotency key 绑定 actor、approvalId、grant/deny action；
- service token audience 区分 source 与 command approval；
- break-glass 使用独立 role、短 TTL、强审计和告警，不能生成 permanent grant。

## 13. 启用条件、路由与兼容

### 13.1 配置化 enforcement

当前没有一个可把危险路径整体切回 Allow 的全局 feature flag。命令授权始终执行：

```text
AgentCommandAuthorization.DefaultDisposition = Deny
AgentCommandAuthorization.Rules.<executable>.AllowVerbs
AgentCommandAuthorization.Rules.<executable>.RequireApprovalVerbs
AgentCommandAuthorization.Rules.<executable>.DenyVerbs
```

Production Worker 必须显式提供 section，并对 canonical dotnet/git verbs 完整、无重叠分类。把某个 verb 从 `Allow` 切到 `RequireApproval` 会改变完整 policy digest，旧 grant 因 digest 不匹配不能被复用；改为 `Deny` 时 hard/auth policy 在 grant lookup 和 backend 前阻断执行。

生产 command approval 还要求：

- `AgentJobs:Provider=SqlServer`、`AgentJournal:Provider=SqlServer` 和 runtime connection；
- API Pod 启用独立 `AgentCommandApprovalOperator`、至少一个完整 `{ApiKey, CredentialIdSha256, ActorSha256, Role, ProjectScopeSha256, NotBeforeUtc, ExpiresAtUtc, RevokedAtUtc?}` credential 和 `CodingAgentCommandApprovalOperator` connection；legacy `ApiKey`/`ApiKeys`、重复 Key/credential ID、未知 role、非 canonical actor/scope、非 UTC/越界撤销、专用 Header 冲突或任一 scope 缺少 warning horizon 内的连续 Approver coverage 都必须 fail startup；同一 Actor 的多个授权 binding 是合法 RBAC，不得错误拒绝；
- Worker Pod 启用 `AgentCommandApprovalExpiry`；
- schema/index/constraint/runtime/operator permission validator 通过；
- signed deployment route、writer artifact compatibility 与当前 approval binding schema 兼容。

File/Disabled journal 只保留 fail-closed resolver，不是可生产审批模式。任何 unknown policy schema、unknown wait kind、缺失 SQL proof 或权限漂移都不能降级为 Allow。

### 13.2 路由隔离

- deployment route identity 纳入 Worker admission 和 durable execution chain；
- 新 Worker 只能 claim 其 signed route 与 writer artifact policy允许的任务；
- 旧/不兼容 Worker 不能消费当前 approval binding 或写入当前 operation contract；
- active operation 不能被不理解 request/event/procedure 合同的 Worker 接管；
- mixed-version 中 reader compatibility 不等于 writer compatibility；
- unknown schema 进入 fail-closed/manual recovery，不能降级为 Allow。

### 13.3 已落地 vertical slice

- exact executable + first verb 三态分类与 default deny；
- one-shot exact grant；
- operation 等待时保持 Prepared/0；
- 独立 list/detail/grant/deny operator API；
- request + wait + lease release、decision + requeue、expiry + requeue 的 SQL 原子 wrapper；
- grant consume 与 `Prepared -> Dispatched` 同事务；
- cancellation 终态与 decision/expiry 竞争合同；
- route/writer/schema/permission startup Gate；
- 不支持规则编辑 UI、session allow、glob/regex/prefix/permanent allow。

## 14. Rollout

### 14.1 阶段 0：合同冻结（源码已完成）

hard-policy、三态 authorization、WaitKind 隔离、exact binding、reason code 和 schema/version 已冻结并进入测试基线。

### 14.2 阶段 1：expand-only schema（源码/migration 已完成）

approval request/event、索引、约束、procedure、validator、permission contract 和 operation authorization audit 已落地。生产数据库仍必须先做 reviewed migration、备份、restore rehearsal 与权限差异检查。

### 14.3 阶段 2：策略观测（本地合同已完成）

policy disposition/fingerprint 和低基数 outcome 已可观测；default-deny 与 hard deny 不允许 shadow 旁路。真实 telemetry backend 的 cardinality、丢包和 backpressure 仍需 staging 验证。

### 14.4 阶段 3：真实 canary enforcement（尚未执行）

只选定 tenant/repository/capability，只处理新 Job，限制 TTL/队列规模；在真实 SQL/Docker/Kubernetes 上验证 lease release、requeue、consume、expiry、deny、cancel、takeover、old-worker、SQL failover、API 重放和 backend invocation=0。

### 14.5 阶段 4/5：扩大与运营

按 capability/target 分批扩大；高风险 target 保持 RequireApproval。持续审查 deny/expiry/supersede 率、等待时长、人工负载；定期 policy 变更审查、权限 recertification、归档、mixed-version/SQL failover/Worker crash 演练，防止演进出 wildcard/permanent grant。

## 15. Rollback

### 15.1 原则

- 回滚不能把 RequireApproval 当 Allow。
- 先停止新 request admission，再处理 active Pending/Granted。
- schema/table/列 expand-only，紧急回滚不 DROP。
- 授权 Job drain/终止前，旧 Worker 不得加入对应 route。
- 无法证明安全恢复的 active operation 进入 ManualRecovery，不绕过审批。

### 15.2 步骤

1. 冻结 rollout scope，阻止新的 command authorization Job。
2. 保持新 Worker 处理已消费/dispatch operation 的 reconcile/cleanup。
3. Pending/Granted 只允许按已实现事务正常决定、消费、Expired 或在 Job 取消时收敛为 Cancelled；Superseded/policy drift 仍 fail closed 并 drain，禁止批量转 Allow、原地重置或伪造终态。
4. 确认无 CommandExecution wait、Granted 未消费或 route-incompatible active RunAttempt。
5. 才回滚二进制；schema 保留。
6. 验证 source approval、legacy Job、ordinary Allow 与 hard deny 无回归。

emergency-off 只能阻止新 RequireApproval admission并对新 operation fail closed；必须保持 active request 可读/可审计/不可被旧 Worker 绕过，禁止实现为“自动 Allow”。

## 16. 可观测性与审计

### 16.1 低基数指标

```text
coding_agent.command_authorization.evaluations_total
  hard_disposition, authorization_disposition, reason_code, schema
coding_agent.command_approval.requests_total
  outcome, reason_code, schema
coding_agent.command_approval.pending
  route, risk_class
coding_agent.command_approval.wait_duration_seconds
  outcome, risk_class
coding_agent.command_approval.decisions_total
  decision, actor_type, reason_code
coding_agent.command_approval.consumptions_total
  outcome, reason_code
coding_agent.command_authorization.binding_mismatches_total
  mismatch_class
coding_agent.command_authorization.backend_blocked_total
  stage, reason_code
```

JobId、RunId、OperationId、ApprovalId、actor ID、hash、executable、argv、cwd、repo、env key/value 禁止作为 metric label。

### 16.2 结构化事件

事件关联 Job/Run/RunAttempt/Operation/Approval ID、状态迁移、safe reason、schema、lease/fence、Worker route/artifact、actor type/hash、SQL time、idempotency replay、backend invocation。普通日志不含 raw argv、env value、secret、绝对路径、source、token claims dump；完整 hash 只进受限审计。

建议事件：

```text
command.authorization.evaluated
command.approval.requested
command.approval.granted
command.approval.denied
command.approval.expired
command.approval.superseded
command.approval.cancelled
command.approval.consumed
command.authorization.binding_mismatch
command.authorization.hard_denied
command.authorization.dispatch_authorized
command.authorization.backend_blocked
```

### 16.3 告警

- Pending/等待 p95/p99 超阈值；Granted 长时间未消费；
- binding mismatch/supersede 激增；
- hard deny 后出现 grant lookup/consume/backend invocation；
- 同一 grant 多次消费；old-worker route rejection；
- CommandExecution wait 无 active request，或相反；
- API grant 成功但 Job 未 Queued；
- operation Dispatched 但 request 未 Consumed；
- unknown schema/reason/state；
- SQL deadlock/timeout/failover 后未知决定；
- 审批权限异常增长或 break-glass 使用。

## 17. 测试矩阵

### 17.1 单元测试

| 类别 | 必测项 |
|---|---|
| hard policy | Pass/Deny、unknown schema、normalized command 缺失、错误不泄漏 argv/env/path |
| authorization | 三态 deterministic、reason code、fingerprint 变化 |
| canonicalization | argv 顺序/空参数、cwd、env 排序、inheritance、跨区域设置/平台稳定 |
| exact binding | 每个绑定字段单独 mutation 都失效 |
| state machine | 非法转移拒绝，终态不可复活 |
| API DTO | 客户端不能注入 actor/expiry/binding，未知枚举 fail closed |
| legacy wait | legacy source 可用，损坏 null wait 不猜测 |
| safe output | 日志/API/problem details 无 raw argv/env/path/secret |

### 17.2 SQL 集成测试

- request 创建 + Job wait + lease release 同事务；
- grant/deny + Job requeue 同事务；
- grant consume + Prepared->Dispatched + 0->1 同事务；
- rollback 无部分提交；SQL time expiry 边界；
- filtered unique 阻止多个 active request；
- Job/RunAttempt/Operation ownership、lease/fence/expiry、RunAttempt=Running；
- expected Status/UpdatedAt ETag、idempotency、相反决定竞争；
- deadlock/timeout/failover 后读取最终状态，不盲目重放；
- validator 覆盖列、类型、长度、collation、NULL、约束、索引、权限；
- API principal 不能 dispatch，Worker principal 不能 grant。

### 17.3 并发与接管

- approver grant/grant、grant/deny、deny/deny；
- 两 Worker claim/consume；grant 与 expiry/cancel/policy update 竞争；
- Worker 在 request insert 前后崩溃；
- API 在 decision/requeue 之间崩溃；
- Worker 在 consume/dispatch 之间或 dispatch commit/backend 前崩溃；
- lease expiry/fencing takeover；mixed-version；SQL failover 未知结果。

### 17.4 API 与权限

- source API 对 CommandExecution 409 且零副作用；command API 对 SourceIntegration 同样；
- 401/403/404 防枚举；actor 不可从 body 注入；
- idempotency 绑定 actor+approval+action；
- 无权 actor 知道 UUID 也不能读；
- stale ETag 409；expired 410；
- rate limit/SQL unavailable fail closed；problem details 不泄漏命令。

### 17.5 hard-deny precedence mutation

以下均需 backend invocation=0：

- grant 存在但 hard Deny；
- unknown hard schema 或 normalized command 缺失；
- grant 后 executable/path/capability/argument/environment/workspace/link 变化；
- hard fingerprint 改变；
- ShellTool point-of-use Deny；
- reconcile/cleanup 也重新 hard-evaluate，不能因 grant 绕过。

### 17.6 exact binding mutation

逐项只改变一个字段并证明 grant 不可消费：JobId、RunId、RunAttemptId、OperationId、executable、argv 内容/顺序/空参数、cwd、workspace incarnation、environment key/value identity、inheritance、hard/auth fingerprints、execution/target/tool fingerprints、InputHash、expiry、binding/schema、Worker route/artifact。

### 17.7 端到端验收

在真实 SQL Server、至少两个 Worker 与真实受控 backend 验证：

1. RequireApproval 后 operation=Prepared/0，lease/执行槽释放。
2. grant 后 Job Queued，重新 claim 后只消费一次。
3. backend 仅在 SQL commit 后且 point-of-use Pass 时调用。
4. kill API/Worker、SQL failover、网络分区、Pod eviction 后可恢复。
5. stale/old/wrong-route Worker 无法 dispatch。
6. deny/expiry/cancel/supersede 无 backend 副作用。
7. metrics/log/trace/API/audit 无 raw secret/argv/path。
8. replay/reconcile 不把“已授权”误解为“命令一定执行过”。

fake store、mock clock、单 Worker happy-path 不能替代上述验收。
## 18. 生产验收 Gate

启用 enforcement 前必须全部满足：

- [ ] schema、索引、约束、collation、权限 validator 通过；
- [ ] flag 默认关闭，非 SQL durable 启用时 fail closed；
- [ ] old-worker route bypass 测试通过；
- [ ] source/command API 交叉调用 409 且零副作用；
- [ ] hard deny 全路径 mutation 测试通过；
- [ ] exact binding 每字段 mutation 测试通过；
- [ ] grant + Job requeue 原子性通过真实 SQL 故障注入；
- [ ] grant consume + operation dispatch 原子性通过真实 SQL 故障注入；
- [ ] lease/fencing/takeover、多 Worker 竞争通过；
- [ ] expiry 使用 SQL time，边界竞争通过；
- [ ] deny/cancel/supersede/rollback 演练通过；
- [ ] 指标低基数，日志/API 无敏感输入；
- [ ] 真实 backend 证明 denied/expired/mismatch 时 invocation=0；
- [ ] staged rollout、emergency-off、rollback 不退化为 Allow；
- [ ] 审批角色、break-glass、audit retention 完成安全评审。

## 19. 明确非目标

v1 不提供：

- stdin/terminal/UI 进程内等待作为生产授权；
- glob、regex、prefix、session-wide、permanent 或跨 operation grant；
- 自然语言审批直接变成 shell command；
- 自动修改 hard/authorization policy；
- 基于 LLM 自评“安全”绕过审批；
- 双人复核、法务签名、硬件密钥或完整 PAM 产品；
- 命令语义证明、恶意软件检测、数据外泄内容检测；
- Docker/Kubernetes/host backend 的完整 sandbox 或远端身份保证；
- 外部命令 exactly-once；
- 把旧 grant 原地迁移到新 binding schema；
- 把审批系统作为 secret store；
- 允许 API 直接 dispatch 或操作 worktree/source integration。

## 20. 未验证能力与禁止夸大

在完成第 17、18 节验收前，必须明确以下未验证：

1. 真实 SQL `SERIALIZABLE` 下 grant consume 与 operation dispatch 的故障原子性。
2. 多 Worker、lease takeover、fencing、SQL failover 下 one-shot 保证。
3. mixed-version rollout 中旧 Worker 不绕过授权。
4. 身份提供方、API gateway、数据库角色、工单系统的端到端隔离。
5. 真实 backend 的 point-of-use hard deny 与 invocation-count 证据。
6. 高并发审批队列的锁范围、死锁、索引计划和容量。
7. 审计 retention、归档、恢复和防篡改能力。
8. Kubernetes 网络、Pod eviction、Secret rotation、OTLP backpressure 下的恢复。
9. 审批 UI 准确、安全展示 canonical command 摘要。
10. 复杂 shell、间接脚本、解释器、构建插件、下载后执行的风险识别覆盖率。

本文是实施与验收合同，不是已经获得这些保证的声明。

## 21. 实施与验收顺序

禁止跳过原子消费，直接在 dispatch 前做一次普通 grant 查询。当前源码状态：

1. [x] 冻结 request schema、六态与 exact binding 字段。
2. [x] expand-only request/event 表、索引、约束、schema/permission validator。
3. [x] operation authorization audit 与 immutable dispatch identity。
4. [x] canonical command/workspace/policy/execution/target/tool fingerprint 与 mutation tests。
5. [x] command approval safe read model 与独立 operator list/detail API。
6. [x] request 创建 + Job wait + lease release 同事务。
7. [x] grant/deny + Job requeue 同事务与 API/数据库权限隔离。
8. [x] `AuthorizeDispatchAsync()` 内 grant consume + operation dispatch 同事务。
9. [x] signed deployment route、writer artifact compatibility 与 old-worker rejection Gate。
10. [x] deny、expiry、cancel 与 binding/policy drift fail-closed 收敛；Superseded 仍明确不支持。
11. [x] 低基数 observability、安全输出、permission/runbook 文档。
12. [ ] 在真实 SQL Server、多 Worker、真实 Docker backend 上做 crash/failover/network-partition 故障注入。
13. [ ] 在真实 Kubernetes staging 做 canary、容量、恢复、回滚和灾备演练，再分批 enforcement。
14. [ ] 接入企业 OIDC/mTLS/RBAC/PAM/工单与定期权限 recertification。

任何“先查 `Granted`，提交后再调用现有 `AuthorizeDispatchAsync()`”的实现都存在 race，违反核心不变量，禁止合并。源码完成项不等于第 12–14 项已经验收。

## 22. 最终合同摘要

```text
Hard Policy: Pass | Deny
Authorization Policy: Allow | Deny | RequireApproval

Deny(hard) > everything
Deny(auth) > grant
RequireApproval + exact unexpired one-shot grant + current fingerprints
  -> consume grant and dispatch in one SQL serializable transaction

AwaitingApproval:
  SourceIntegration -> existing source approval API
  CommandExecution  -> independent command approval API

operator credential:
  authentication factor = ApiKey in dedicated operator header only
  ambient Authorization header = invalid
  credential instance = unique CredentialIdSha256; never API-key-derived
  principal = ActorSha256 from stable canonical enterprise-subject mapping
  authorization binding = AuthorizationSha256(actor, role, project scope)
  same Actor may hold multiple role/scope bindings
  effective window = [NotBeforeUtc, min(ExpiresAtUtc, RevokedAtUtc))
  base lifetime = 900..86400 seconds
  same-binding rotation = new credential ID + same actor/role/scope
  per-scope Approver coverage >= CredentialExpiryWarningSeconds
  warning coverage -> readiness Degraded/503; zero coverage -> Unhealthy/503
  scope = SHA256(UTF8("explicit" + NUL + stable SourceIdentity))
  list/get/decision = exact scope predicate
  cross-scope UUID = not found
  legacy ApiKey/ApiKeys = startup failure when enabled

waiting:
  operation = Prepared
  DispatchCount = 0
  Job = AwaitingApproval(CommandExecution)
  Worker lease released

granted:
  Job = Queued
  new Worker claim
  hard policy re-evaluated
  exact grant consumed atomically with Prepared -> Dispatched

unsupported:
  glob / regex / prefix / session-wide / permanent grants
  stdin interactive approval
  non-SQL durable enablement
  old-worker bypass
```

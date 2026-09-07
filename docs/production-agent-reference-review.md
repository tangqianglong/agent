# Production agent reference review

容量控制新增 API-only `autoscaling/v2` HPA：2–8 副本、CPU 65%、受限 scale-up 与 600 秒 scale-down 稳定窗口。API Deployment 放弃静态 `spec.replicas` 所有权；Worker 因 RWOP 与 Worker-local cleanup custody 明确禁止 HPA。该合同提高突发负载韧性，但在真实 metrics-server/云指标适配器和 Kubernetes 控制面验收完成前仍只属于 repository/local contract。

# 生产级 Coding Agent 参考项目差距审查

- 审查基线日期：2026-08-17
- 增量复核日期：2026-08-26
- 范围：`F:\kakou`
- 原则：只提取可验证的工程模式，不按框架名称“照搬架构”，也不把尚未在本环境完成的 SQL/Docker/Kubernetes 验收写成已完成。

## 1. 官方参考

| 参考 | 可复用模式 | 本项目现状 | 后续动作 |
|---|---|---|---|
| OpenAI Codex sandbox + approval protocol | sandbox policy 与 approval policy 分离；workspace/read-only/external/full-access 等边界不与“是否请求批准”混成一个布尔值 | command capability 已把 isolation requirement 与 runtime authorization 分开；Production dotnet 必须 isolated，Git Host 执行仍是明确例外 | 继续让审批 grant 绑定 exact capability/参数/路径/expiry，而不是用人工批准绕过 sandbox；不把 Codex 本地 policy 外推为 durable fencing |
| OpenHands software-agent-sdk security analyzer + confirmation policy | action risk、confirmation 与 runtime/workspace 分层；analyzer 异常默认 `HIGH`，而不是默认放行 | 本项目硬授权由 deterministic capability/schema/path/environment contract 决定，没有把 LLM risk score 放在不可绕过边界 | 若未来增加风险分析，只能作为 deny/ask 升级信号；analyzer failure/unknown 必须 fail closed，不能降级硬策略 |
| Gemini CLI policy engine | `allow/deny/ask_user`、priority precedence、headless `ask_user -> deny`，checker 异常 deny；MCP tool 可按 server/name 匹配 | 当前 capability 为 executable 级 exact production contract，尚无 role/project/remote-tool precedence 或 one-time grant | 扩展 policy identity 与 precedence；非交互 Worker 不得停在“等待用户”，必须 durable pending approval 或 deny；接 MCP 前完成 authenticated server/tool/session identity |
| OpenTelemetry .NET 1.17 `OtlpExporterOptionsExtensions` + `OtlpCertificateManager` + `OtlpSecureHttpClientFactory` | 标准 certificate/client-certificate/client-key 配置先形成 SDK `MtlsOptions`，再由默认 secure factory 装载；官方 CA loader 使用 `CreateFromPemFile`，会尝试寻找匹配私钥 | 本项目不把 CA private key 放入生产 Secret，也不把三个 authoritative 应用路径复制为标准 SDK alias；覆盖公开 `OtlpExporterOptions.HttpClientFactory`，使 CA-only `CustomRootTrust`、leaf-first client chain、独立 key 和 offline certificate context 成为 HTTP/protobuf 与 gRPC 的唯一 TLS material 路径 | 保持 SDK 版本 pin；升级时重跑 alias-isolation、strict PEM、Windows Schannel、真实 TLS wire 与 Collector compatibility Gate，不能静默恢复 alias/default-loader 双路径或系统 trust |
| Kubernetes client-go workqueue rate limiter | 每个工作项记录失败次数；`baseDelay * 2^failures`；上限；成功后 `Forget`；可叠加全局 token bucket | durable run/decision claim 已采用每 Worker 连续失败状态、指数上限、成功复位，并额外加 jitter；还没有跨进程全局 claim QPS 配额 | 先用 SQL 端容量与指标验证；只有出现“数据库健康但副本总 QPS 过高”时再加全局/每节点 token bucket，避免无依据限流 |
| .NET Runtime strict JSON + Kubernetes kubelet filestore/checkpoint | strict serializer 默认拒绝 duplicate/unmapped 字段并保持大小写与 number/null/required-member 严格；kubelet filestore 先把对象序列化为 bytes，再用临时文件、sync 与 atomic rename 发布，checkpoint manager 另做 checksum 校验 | cleanup custody 已采用 strict camel-case、`16 KiB + 1` 有界读取、write-through atomic publish，以及 schema v2 canonical semantic SHA-256；v1 双读/v2 单写，fixed-time compare，corrupt marker 持续占有 orphan | 保留 `Recreate`，升级/回滚前 drain active custody；在真实 RWX corruption 证据和密钥托管条件支持后评估 MAC/KMS，不能把无密钥 checksum 当恶意篡改防护 |
| .NET Host + Temporal .NET activity shutdown | Host 在任何 hosted-service `StopAsync` 前触发 `ApplicationStopping`；Worker shutdown token 先停止接新工作/开始收尾，grace period 后才取消 activity token，活动心跳承担取消与恢复进度 | 已把 `ApplicationStopping` 作为全局线性化点，分离 claim/admission、execution、finalization deadline；active run/decision/inline decision 保持 heartbeat，唯一 coordinator 从信号起算预算，deadline 后 fenced requeue/recovery | 在真实 Kubernetes + SQL Server 下验证 SIGTERM、节点驱逐、hosted-service 阻塞、hard deadline、telemetry reserve 和 lease takeover；应用级顺序已有进程内/Generic Host 证据，但不替代真实集群 |
| Moby Engine ID + Kubernetes readiness + Temporal Worker Controller | daemon ID 是 data-root 中持久化的不透明字符串；readiness 只从 Service endpoint 摘除 Pod，不停止主动队列 poll；worker 版本/路由身份与 runtime endpoint identity 必须分层 | 已增加 opaque exact `DockerExpectedDaemonId`、readiness、claim admission 和 operation-time admission；与 controller `DockerInstanceId`、mTLS、SQL fencing 分离。claim gate 使用 5 秒 cache，operation gate 对 dispatch/破坏性 cleanup 使用 Fresh、只读 reconciliation 使用 1 秒 cache | 在真实 remote mTLS daemon、endpoint drift、多 Worker、daemon restart、CLI 多请求和 in-flight execution 下验收；不得把 Engine ID/readiness/operation probe 宣称为认证、原子事务或 fencing |
| LangGraph durable execution | 用稳定 thread/checkpoint 位置恢复图执行；已完成结果直接 replay，未完成步骤 resume；副作用与非确定性结果必须单独持久化 | 本项目已用 RunAttempt/Node/Action identity 与 LLM/command/file receipt 覆盖纵向切片；Developer Completed patch 已作为独立 immutable result，未完成 round 仍由 step journal 恢复；审批 cherry-pick 也已把外部 receipt 与 Job checkpoint 分离；尚未做到全图 checkpoint | 继续补全候选 commit、worktree/resource cleanup、Host process reconciliation、任意 Docker lifecycle 与剩余 Node decision；现有 approval Git/Docker reconciliation 不能被外推为所有外部副作用 exactly-once |
| Microsoft Agent Framework workflow checkpoint | workflow state、executor output 与恢复位置显式序列化，版本/handler 变化需要兼容策略 | 本项目已有稳定 logical key、handler/schema hash、mixed-version fail closed；Developer command replay contract 已版本化 | 为剩余 Node checkpoint 和 schema evolution 增加兼容矩阵、升级 gate 与恢复测试 |
| OpenHands Runtime / EventStream / SDK benchmark | Agent 产生 Action，Runtime 在隔离环境执行并返回 Observation；conversation persistence 与 owner/generation lease 将持久状态、单写 ownership 和 takeover 分层；SDK 单独测 persist/replay/storage/crash recovery | 本项目有强类型 action/observation、SQL fencing、Docker backend、API/Worker 分离；Developer logical session checkpoint 与 physical cleanup custody 分层，Developer/file observation 已 durable | 在代表性真实 SQL/RWX PVC 上验证 session takeover、persist latency、写入竞争、unmatched action 和 Git/worktree/容器生命周期；不能把 local cleanup custody 当成 SQL workflow checkpoint |
| OpenAI Codex thread/worktree/sandbox boundary | thread/turn/item 状态、resume/fork/archive 与 Git worktree 隔离把 logical conversation、完成输出和物理工作副本分开；sandbox/approval 仍是独立边界 | 本项目区分 logical Developer session、immutable completion result、parent workspace incarnation、physical session copy 与 fencing token | 继续补真实 Docker daemon/mTLS、逃逸和 approval bypass；结果 replay 不能作为所有外部副作用统一 fencing 的证明 |
| Git cherry-pick provenance | `cherry-pick -x` 可在无冲突时把来源 commit 追加到提交消息，适合人工追溯；它不提供跨 SQL/Git 原子性、幂等键、lease fencing 或当前 HEAD/tree 证明 | 审批集成使用独立 canonical receipt 绑定 candidate/integration/parent/tree/message/identity，并以稳定 OperationId 驱动 verify-before-retry；不依赖 `-x` 文本作为唯一证据 | 可保留 `-x` 作为人类可读 provenance，但机器恢复仍以 frozen contract、Git object evidence 与 append-only journal 为准 |
| block/goose extension/runtime model | 工具扩展以显式能力暴露，recipe/session 状态与执行工具分层；扩展面越大，权限与审计边界越重要 | 当前工具集合刻意受限，逐文件与命令副作用通过 frozen contract 执行；尚未开放任意 MCP/extension 执行 | 若引入 MCP/extension，必须先增加 capability manifest、租户 allowlist、approval class、network/filesystem policy 和 durable observation contract |
| block/goose provider timeout boundary（pinned `9f941fbfc5f479d26747d13147457138163ab94e`） | `crates/goose-sdk/src/bindings.rs` 对 provider future 使用 `tokio::time::timeout(Duration::from_millis(timeout_ms), future)` 并映射为 timeout；`crates/goose-providers/src/openai.rs` 同样用外层 timeout 防止上下文探测被挂起 endpoint 永久阻塞 | `SemanticKernelJsonClient` 采用独立 provider CTS、非阻塞 `CancelAsync` soft cancellation、外层 hard deadline + 1 秒 grace、`Task.Run` 隔离同步阻塞，并让未结算请求保留 LLM concurrency slot；durable unknown dispatch 进入人工恢复，legacy pre-response unknown outcome 停止 retry | 在真实 SDK/endpoint 故障注入中验证忽略 token、同步阻塞、连接池耗尽和 Pod 重启；不得把 timeout wrapper 宣称为能够强杀 callback 或证明远端请求未执行 |
| SWE-agent / SWE-ReX container deployment | 每个任务在受控 deployment 中执行；SWE-ReX 把 local/Docker/Kubernetes deployment 与可扩展 runtime server、任务并行和 server-side timeout 分层，强调 execution environment lifecycle 是独立生产边界 | Worktree + Docker sandbox 配置已存在；已新增 metadata-only `coding-agent-trajectory/v1` 脱敏导出、durable command reconciliation 与 fail-closed 完整性合同 | 增加 sandbox image provenance/SBOM、容器残留清理验证、真实 SQL trajectory 基线、安全 replay 工具、Kubernetes runtime 验收与固定任务评测门禁；本地 fake runner 不替代真实 deployment |
| in-toto Attestation / SLSA verifier | 证据类型和版本必须显式；验证方以受支持 schema/predicate 与 exact trusted identity/policy 决定是否接受，不能因能解析 JSON 就默认信任 | detached archive evidence 已绑定 verifier artifact identity；`verify-evidence` 有 built-in exact-current-artifact trust 与 digest-pinned、限时、reader-supported-schema allowlist；custody receipt 进一步绑定 evidence/current copy 与外部 storage observation，unsupported version fail closed | 后续把共享 HMAC/CLI digest pin 升级为 KMS/HSM 公钥签名与外部 transparency；不要宣称当前等价于 in-toto/DSSE/Sigstore/Rekor/SLSA provenance |
| OCI Distribution manifest API / GitHub Container registry | tag 是可变 name，manifest digest 才是内容 identity；authenticated `HEAD` 可读取 `Docker-Content-Digest`，但普通 read-before-write 不是原子 compare-and-swap | release promotion 对四个 tag 先做 pull-scope authenticated HEAD，只接受 absent 404 或 same-digest 200；再创建 tag并 post-verify exact digest | 在真实 GHCR 验证 token scope、404/401/403/429/5xx、并发 writer 与权限 drift；优先使用 provider 服务端 immutable-tag policy，部署始终 pin digest |

官方链接：

- Kubernetes client-go: <https://github.com/kubernetes/client-go/blob/master/util/workqueue/default_rate_limiters.go>；readiness/liveness: <https://kubernetes.io/docs/concepts/workloads/pods/pod-lifecycle/>
- .NET Runtime strict JSON defaults: <https://github.com/dotnet/runtime/blob/main/src/libraries/System.Text.Json/src/System/Text/Json/Serialization/JsonSerializerOptions.cs>；Kubernetes kubelet filestore/checkpoint: <https://github.com/kubernetes/kubernetes/blob/master/pkg/kubelet/util/store/filestore.go>、<https://github.com/kubernetes/kubernetes/blob/master/pkg/kubelet/checkpointmanager/checkpoint_manager.go>
- Temporal .NET SDK: <https://github.com/temporalio/sdk-dotnet>；durable execution/activity guidance: <https://docs.temporal.io/activity-definition>；Worker Controller concepts: <https://github.com/temporalio/temporal-worker-controller/blob/main/docs/concepts.md>
- LangGraph: <https://github.com/langchain-ai/langgraph>；durable execution: <https://docs.langchain.com/oss/python/langgraph/durable-execution>
- Microsoft Agent Framework: <https://github.com/microsoft/agent-framework>
- OpenHands: <https://github.com/OpenHands/OpenHands>；Software Agent SDK: <https://github.com/OpenHands/software-agent-sdk>；conversation persistence: <https://docs.openhands.dev/sdk/guides/convo-persistence>；lease implementation: <https://github.com/OpenHands/software-agent-sdk/blob/main/openhands-agent-server/openhands/agent_server/conversation_lease.py>
- goose: <https://github.com/block/goose>；本轮 provider timeout 审计固定 commit `9f941fbfc5f479d26747d13147457138163ab94e`：`crates/goose-sdk/src/bindings.rs` <https://github.com/block/goose/blob/9f941fbfc5f479d26747d13147457138163ab94e/crates/goose-sdk/src/bindings.rs>，`crates/goose-providers/src/openai.rs` <https://github.com/block/goose/blob/9f941fbfc5f479d26747d13147457138163ab94e/crates/goose-providers/src/openai.rs>
- OpenAI Codex: <https://github.com/openai/codex>；app-server thread API: <https://github.com/openai/codex/blob/main/codex-rs/app-server/README.md>；worktrees: <https://developers.openai.com/codex/app/worktrees>；approvals/security: <https://developers.openai.com/codex/agent-approvals-security>
- Git cherry-pick: <https://git-scm.com/docs/git-cherry-pick>
- SWE-agent: <https://github.com/SWE-agent/SWE-agent>；SWE-ReX: <https://github.com/SWE-agent/SWE-ReX>
- in-toto Attestation: <https://github.com/in-toto/attestation>
- SLSA verifier: <https://github.com/slsa-framework/slsa-verifier>
- Sigstore Cosign: <https://github.com/sigstore/cosign>
- Sigstore Rekor: <https://github.com/sigstore/rekor>
- OCI Distribution Spec: <https://github.com/opencontainers/distribution-spec/blob/main/spec.md>；Docker Registry HTTP API V2: <https://github.com/distribution/distribution/blob/main/docs/content/spec/api.md>；GitHub Container registry: <https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-container-registry>
- Moby daemon ID: <https://github.com/moby/moby/blob/master/daemon/id.go>；Docker CLI info: <https://github.com/docker/cli/blob/master/cli/command/system/info.go>；Docker mTLS: <https://docs.docker.com/engine/security/protect-access/>

## 2. 已落地的本轮差距修复

### 2.1 SQL claim 故障退避

已实现：

- `AgentJobs:DurablePollMaxBackoffSeconds`，默认 30 秒；
- `AgentJobs:DurablePollJitterRatio`，默认 0.2，合法范围 0 到 0.5；
- run claim 与 approval-decision claim 分别维护连续失败数；
- 抛错后 `poll * 2^(n-1)`，到上限后不再增长；
- 任一成功 SQL claim 查询（含空结果）复位；
- 空队列只按普通 poll cadence + jitter 等待，不累计错误；
- 指标 `coding_agent.durable_claim.errors`、`coding_agent.durable_claim.backoff`；
- shutdown cancellation 可立即中断长 backoff；
- Kubernetes ConfigMap、默认配置、生产配置与 startup validation 同步。

该实现对应 client-go 的“失败计数 + capped exponential + success forget”模式，但没有直接复制 per-item API；本项目的状态粒度是每个 durable claim loop，因为故障对象是共享 SQL 依赖而不是某个 Job payload。

### 2.2 Developer 候选 command/file durable 化

代码与测试已实现：

- durable LLM identity 覆盖 Planner、Developer patch、Developer session action、PatchJudge、Reviewer fan-out；
- Orchestrator 最终验证和 Developer 临时候选会话的固定 dotnet command 均通过 `DurableCommandExecutor`；
- 候选 workspace ID/generation 从父 workspace incarnation 与 Developer node key 通过 UUIDv5 稳定派生，不包含 runId、WorkerId、随机 session path 或节点 mount path；
- 每个 Developer round 使用 `{developerNodeKey}/session/command/{round:D4}`；build 下的 restore/build 为 `VerifyThenRetry`，test 为 `Never`，多测试项目按稳定相对路径 hash 派生 child key；
- durable store 启用时，缺 fenced lease、workspace identity 或 command operation 都 fail closed，`DurableCommandException` 不会被当作普通模型可修复工具错误吞掉；
- command environment fingerprint envelope schema 为 `2`，当前 descriptor contract 为 `command-execution-environment/host/v5|docker/v9`，Docker lifecycle 为 `command-execution/docker/v5`，capture schema 为 `codingagent-command-capture/v1`，durable command current schema 为 `6`、target schema 为 `4`/`command-target-environment/v6`，durable command node contract 为 v5/schema 5；Docker v11 绑定稳定 controller instance、exact daemon pin SHA-256、effective timeout、每流 output cap、exact log policy、capture schema/artifact directory，以及 explicit-mTLS profile mode、Docker executable logical name、canonical path SHA-256、content SHA-256 与 byte length，endpoint、CA/client-cert/client-key 路径和固定 CLI config directory 的 digest 与 TLS/clear-environment flags，所有 Docker CLI 调用使用显式全局参数和空进程环境。target v6 还绑定 required Host executable identities 与 Docker client-profile tuple；Docker executable identity 验证 logical name、canonical path SHA-256、content SHA-256 与 byte length，但不证明 publisher/signature/supply-chain provenance；endpoint/certificate/config path digest 只绑定配置值或路径，不证明证书内容、client certificate SAN、CA provenance 或远端 daemon certificate provenance，client private-key 内容不得做摘要。Host v5 绑定 `ClearInheritedEnvironment`，`git-hardened/v1` 以清空继承环境后的 exact reviewed dictionary 执行；lifecycle v5 绑定 deterministic container/cache/result-volume identity 与 reconciliation；Docker v7 + durable schema `4` + target v2、Docker v8 + durable schema `5` + target v3 仅保留 terminal historical/read-only；
- unknown test dispatch 不重新执行 shell，进入 `ManualRecovery`；
- 每轮 `ApplyTextEdits` 使用 `{developerNodeKey}/session/file/{round:D4}`，每个文件按 canonical relative-path SHA-256 派生 child ActionKey；
- create/update/delete 冻结 workspace incarnation、filesystem backend、mutation kind 与 before/after byte digest，写入 `file.result` receipt；receipt 不包含源码、明文相对路径、物理 workspace path 或临时文件名；
- Verified 文件 operation 可在新随机物理 session 中从 before 状态重物化 after；Dispatched 且 neither-before-nor-after 进入 `ManualRecovery`，Observed/Verified 冲突 fail closed；
- 多文件测试覆盖第一文件 Verified 后退出、新物理 session 重放、已完成文件重物化、后续文件继续和 `session.Changes` 重建；
- 正式源码集成 `PatchApplier.ApplyPatchSetAsync` 已接入逐文件 durable mutation：合并 patch-set manifest、全 affected-set preflight、comparison-aware v2、BOM-aware apply-before/exact-byte apply-after、反向 rollback 比较，以及部分 apply/rollback 接管；
- 真实组件组合测试覆盖新 coordinator、新物理项目路径、第一文件 Verified 后退出、重物化并继续 apply，以及 rollback 中断后继续完成；
- SQL store 已注册 `process/command -> command.result` 与 `file/create|update|delete -> file.result`，并拒绝调用时 observation type 错配和持久化 type drift。真实 SQL Server 当前不可用，因此这些 SQL 场景仍未完成环境验收。

仍未完整 journal/verify 的边界包括 Git commit/cleanup、Host process、通用 Docker lifecycle、tool session、剩余 workspace lifecycle和部分 Node decision；Docker-backed fixed dotnet command 的 bounded result-volume capture artifact 已实现，但尚未完成真实 remote daemon/mTLS、多 Worker、restart/image prune、权限/orphan cleanup、rootless/SELinux/AppArmor验收，不能外推为整条 run任意点可恢复。`git worktree add`到 marker写入之间的特定创建窗口已单独关闭；host文件写使用 flush + same-volume rename/delete缩小故障窗口，但不宣称通用事务文件系统或 physical exactly-once。

### 2.3 Action Journal 文档与升级合同

README、journal 设计、部署指南和运维手册已同步当前事实。environment fingerprint envelope schema `2`、`command-execution-environment/host/v5|docker/v9`、Docker lifecycle `command-execution/docker/v5`、capture `codingagent-command-capture/v1`、`dotnet-tool-command/v3`、durable command schema `8` + target schema `6`/`command-target-environment/v6` 与 command node v5/schema 5 属于当前 replay contract：从旧版本升级，或修改 Docker client profile、application/sandbox image、timeout/output、instance/daemon pin、network/resource/log/capture policy前，必须冻结提交、drain Worker 到 0 并确认无旧 command operation 在途；禁止旧新 Worker 混跑。Docker v11/target-v6 绑定 explicit-mTLS client-profile digest/flag tuple；Docker executable content digest 不等价于 publisher/signature/supply-chain provenance，endpoint/certificate/config path digest 也不等价于 PKI provenance。Docker v7 + durable schema `4` + target v2、Docker v8 + durable schema `5` + target v3、schema `1`–`3` 与 Host v3/v4 仅保留 terminal historical/read-only，active legacy fail closed；旧 operation 因 contract/input drift fail closed 时必须进入受审恢复流程，不能绕过 hash。

### 2.4 应用级 Worker shutdown drain

已实现：

- `ApplicationStopping` 是全局 shutdown 线性化点；它在任何 hosted-service `StopAsync` 前关闭 execution admission 并取消 claim I/O，预算从该信号起算；
- `AgentJobs:ShutdownDrainSeconds` 默认 120 秒、启动校验 1 到 3600 秒；`AgentJobs:ShutdownFinalizationReserveSeconds` 默认 30 秒、启动校验 1 到 600 秒；
- claim/admission、admitted execution、finalization hard deadline 三个 cancellation domain 分离；同一 admission lock 原子化“开始执行”与“开始 drain”，Combined inline decision 也进入 active-execution barrier；
- drain 期间 run/decision lease heartbeat 继续；deadline 后普通 run fenced requeue 为 `Queued/Pending` 并记录 `job.interrupted`，审批 decision 保留 `ApprovalIntegrating/Rejecting`、记录 `approval.recovery-scheduled` 并由 recovery Worker 接管；
- drain 开始后才返回的 run/decision claim 在副作用前释放，run 记录 `job.claim-released`；
- concurrent/caller-cancelled `StopAsync` 只 join 唯一 coordinator，不重置或 disarm signal-based budget；hard deadline 后停止无限等待，依赖 lease expiry + fencing takeover；
- `Dispose` 对活跃 coordinator 释放 deadline wait，对已完成 coordinator 只 disarm timer，不制造假 deadline expiry；延迟 coordinator fault 始终被观察；
- `coding_agent.worker.active_jobs{worker.kind=run|decision}` 与 `coding_agent.worker.draining` 均为 `ObservableGauge<long>`；`worker.kind` 只允许固定低基数值 `run|decision`；
- `coding_agent.worker.drain.forced` counter、`coding_agent.worker.drain.duration` histogram 和相关日志均为 best-effort telemetry，listener/exporter/记录/日志失败不会改变 admission、active execution ownership、forced cancellation 或 drain；
- 两项 current gauge 按进程实例重建并在重启后归零；聚合必须保留资源属性 `service.instance.id`，不能把归零解释为自然排空或远端副作用已停止；
- `HostOptions.ShutdownTimeout >= ShutdownDrainSeconds + ShutdownFinalizationReserveSeconds`；Worker 清单拒绝被动 `preStop`，默认 Kubernetes 预算验证 `120s drain + 30s reserve < 180s grace`；
- 集成测试覆盖 signal-only deadline、真实 Generic Host stop order、caller cancellation、deadline 内完成、hard finalization deadline、heartbeat、late claim、审批恢复接管、stale fenced write 拒绝、Dispose 竞态，以及 hostile `MeterListener`/telemetry 失败不干扰 cancellation、ownership 与最终 current gauge 归零。

这些是本地代码与集成测试边界，不是完整生产验收。真实 SQL Server/Kubernetes 环境中的 SIGTERM、SIGKILL、节点驱逐、网络分区、Collector/exporter 故障和 OTLP flush 仍未验收。

### 2.5 SQL 启动恢复投影与事件分页

已实现：

- `IAgentJobStore.LoadStartupAsync` 将进程启动恢复与完整历史读取分开；SQL provider 只加载非终态 Job；
- 活动 Job、单 Job 查询和 claim snapshot 只装载最近 `MaxEventsPerJob` 条事件，避免历史线性放大启动内存；
- `LoadEventPageAsync` 在 SQL 端使用有序 `TOP (@MaxCount)`；`AgentJobs:EventReadBatchSize` 默认 250，启动校验范围 1 到 5000；
- SSE 连续排空已有页面，不做重复 look-ahead 查询；支持 query `after` 和标准 `Last-Event-ID`，非法 cursor 在访问存储前返回 400；
- 默认 store 分页合同也保证按 sequence 排序、截断和拒绝非正页大小；
- 增加 startup projection 的 duration/jobs/events/errors 指标和一次低基数 Activity，并增加 event page read 的 duration/size/errors 聚合指标；事件页不创建逐轮询 span，metric 标签只允许 `outcome`，测试验证不泄漏 Job 标识。

`MaxEventsPerJob` 只是进程缓存/恢复投影上限，不会删除 `agent.AgentJobEvents`。SQL 历史仍 append-only；只读 retention candidate plan 与版本化加密 archive/checksum/read-only verifier v1 已落地，但隔离 restore writer/semantic compare、离线 delete executor、安全 replay/storage-growth benchmark 和真实索引/执行计划验收仍未完成。metadata-only trajectory 导出合同已经落地，但真实 SQL 样本尚未批准。

### 2.6 只读 Event Store benchmark 合同

`tools/CodingAgent.EventBenchmarks` 当前合同为：

- File 与 SQL Server provider 都调用正式 `IAgentJobStore.LoadStartupAsync` / `LoadEventPageAsync`；报告为 `coding-agent-event-benchmark/v2`，无 policy 时始终是 advisory；
- production acceptance 只允许 SQL provider，并要求 strict `coding-agent-event-benchmark-policy/v1` exact bytes、reviewed lowercase SHA-256 与 no-replace `--output`；
- policy 固定 measured/warmup trials、page size、startup projection cap、最小 dataset/sample、startup/page p95/p99、full replay p95 和 events/s，避免通过改变 workload 制造假绿；
- benchmark 前后 discovery 比较 dataset 与 sampled trajectory metadata，measured startup count 也必须稳定；每个 measured trial 都检查 Sequence、JobId、count、`LastEventSequence`、超页和 cursor；
- 预估与运行时 Event/page-read 硬预算防止非标准分页或漂移形成无界读取；完整性失败返回 3，读取/预算/publication 失败返回 4，policy/SLO 失败返回 5；
- 报告只包含聚合规模、latency/throughput、稳定性、policy digest 和固定低基数 check code，不包含 JobId、Task、Message、路径、`sourceIdentity`、连接串或 Event payload。

详细口径见 [`event-store-benchmark.md`](event-store-benchmark.md)。仍未执行的是代表性真实 SQL digest-pinned acceptance、persist latency/写入锁竞争、SQL reserved pages/index/log 增长、多副本/故障注入与长时间容量 soak；File advisory 不能替代这些验收。
### 2.7 脱敏 Trajectory 导出合同

已新增 `tools/CodingAgent.TrajectoryExport`：

- File/SQL provider 对指定 Job 使用正式分页读取路径；SQL 拒绝命令行连接串，关闭 legacy import，并要求外部 SELECT-only 身份；
- artifact 固定为 `coding-agent-trajectory/v1` + `coding-agent-trajectory-redaction/v1`，只保留状态、聚合结果、验证摘要、Sequence/相对时间和受控 Event category；
- 永不导出 Job/Run/Conversation/source 标识、Task/Prompt/Message、路径/sourceIdentity、计划/Patch/源码、命令/输出、失败文本、Commit SHA 或审批 worktree 元数据；
- non-terminal、空样本、截断、源变化、Sequence gap/重复、JobId mismatch、timestamp regression、oversized/non-advancing page、`LastEventSequence` mismatch 或 malformed result 以退出码 3 fail closed；读取/写入失败返回 4；
- File provider 阻止把 artifact 写入 Job Store，默认保护已有文件；同目录 write-through/flush 后原子 rename；
- 本地样例为 6 Events，完整性和独立敏感扫描干净，SHA-256 为 `A49D01BFA7A622791EB59CFC5BE992555912B75AE7841F366F8009BAA232C031`。

详细合同见 [`trajectory-export.md`](trajectory-export.md)。artifact 不是可执行 replay 或恢复备份；真实 SQL trajectory 基线、固定 benchmark task、可重复 replay harness 和数据生命周期治理仍未完成。

### 2.8 Event Retention 只读候选计划

已新增 `tools/CodingAgent.EventRetention`：

- File/SQL provider 只发现 cutoff 之前的终态 Job，并执行两次 discovery 与有限样本分页重放；SQL 模式只接受环境变量连接串并要求 SELECT-only 身份；
- artifact 支持 aggregate-only `coding-agent-event-retention-plan/v1` 与 opt-in `/v2`；v2 用独立 32-byte keyed HMAC 绑定完整 candidate set，只增加 scheme、非秘密 keyId、candidate count 和 commitment，不输出 Job/Run/Conversation/source 标识、Prompt、路径、Payload、命令或 Secret；
- Sequence gap/重复、count/`LastEventSequence`/cursor/metadata 错配、样本截断、源变化、候选或样本为空均以退出码 3 fail closed；读取/写入失败返回 4；
- File provider 阻止输出到 Job Store，默认保护已有计划；同目录 write-through/flush 后原子 rename；
- 本地 File 基线为 5 Jobs / 8 Events，3 个候选 / 6 个候选事件，样本完整性干净；SHA-256 为 `44514C093C5F6561348C83A86CF38211F05E88D082B94D0295E25E072BC9C5FB`。

详细合同见 [`event-retention-plan.md`](event-retention-plan.md)。plan 工具自身没有 archive/delete/update/restore 代码；clean plan 不能替代真实 SQL 查询计划或后续归档/恢复/删除审批。

### 2.9 Event Archive 加密归档与只读 verifier

已新增 `tools/CodingAgent.EventArchive`：

- 固定 `coding-agent-event-archive-manifest/v1`、`coding-agent-event-archive-record/v1`、`coding-agent-event-archive-verification/v1`，并新增 `coding-agent-event-archive-verification-evidence/v1` 与 `coding-agent-event-archive-verification-evidence-check/v2`；
- create 强制绑定近期 clean retention plan、provider 和完全相同的 cutoff；plan SHA-256 进入 manifest evidence；v1 保持 aggregate-only 兼容，v2 必须提供匹配的独立 binding key 并重新验证 candidate-set commitment；
- 每个完整 Job snapshot 先 gzip，再使用独立派生 key 与随机 nonce 做 AES-256-GCM；manifest、source snapshot、plaintext/compressed segment 使用用途隔离 HMAC，ciphertext 使用 SHA-256；
- source 候选和完整内容读取两遍并精确比较；所有批次、page、Event 数和 snapshot 字节数有上限，超大 Job fail closed；
- staging 中先写 segment、最后写 manifest，再同父目录发布，且发布后立即运行 read-only verifier；严格拒绝 unknown/duplicate JSON 属性、非法 index/文件名、额外 entry、reparse point、nonce/tag/hash/HMAC/aggregate/sequence/time drift；clean 独立 verify 可写 detached evidence，绑定实际 manifest/content-tree、完整 counters 与 verifier artifact digest；
- 新增无 archive key 的 `verify-evidence` reader：要求 authenticated evidence 和 clean/read-only embedded report，对当前 encrypted copy 的精确 manifest + segment 集合执行双遍有界 content-tree 读取并核对 entry count/archive ID/keyId；任一 drift、错/缺 key、未认证 evidence、额外 entry/reparse 都非 clean；它拒绝 archive key/create-only 参数且不修改 archive/evidence；
- SQL create 拒绝 direct/inline 命令行连接串、archive key 和 binding key；evidence key 同样只能从环境变量注入，必须与 archive key material 不同；verify 拒绝 create-only 参数；SQL identity 要求目标表 SELECT 且无 INSERT/UPDATE/DELETE；该 preflight 不证明没有 DDL、EXECUTE 或 impersonation，真实权限清单仍需审计；
- `sourceMutationEnabled=false`、`restoreMutationEnabled=false`，没有 overwrite、source delete/update/truncate、restore writer 或离线 delete executor。

v1 plan 继续只提供 aggregate evidence；v2 candidate-set commitment 可检测 aggregate 相同的 Job 成员替换，但不绑定 payload bytes，且当前没有 `--from-utc` subset proof。File/SQL 双遍读取也不是 transaction-wide snapshot。clean full verifier 是可认证、可解密、可读取和语义完整性证明，不是 production restore。`verify-evidence` 只证明 authenticated evidence 与当前 encrypted bytes 一致，不解密 payload、不是 full verify。Detached evidence/check 也不证明 archive 后续不可变；共享 HMAC 与 policy SHA-256 pin 不是公开签名。`verify-evidence` 现在默认只接受 exact current verifier artifact，也可接受 digest-pinned、最长 366 天、只含 reader-supported schema 的 reviewed exact-identity allowlist；check schema 因新增 compatibility 结果升级为 `/v2`，unknown/future schema、过期 policy、digest 漂移和 unlisted verifier 都 fail closed。完整合同、metadata 泄漏、Windows ACL/父目录 fsync/内存峰值限制和 delete 前 Gate 见 [`event-archive.md`](event-archive.md)。

### 2.10 本地严格回归

审查基线日期保留为 2026-08-17；2026-08-18 对当前工作区复验：

- locked restore 使用已缓存且受 lock file 约束的依赖完成；当前环境无法访问 `api.nuget.org`，本次显式关闭 NuGet audit，因此离线 restore/build 不能替代 CI 漏洞审计；
- `dotnet format CodingAgent.slnx --verify-no-changes --no-restore` 通过；
- Release `-warnaserror` 构建通过，0 warning / 0 error；
- Unit：531 passed / 0 failed / 0 skipped；
- Integration：322 passed / 0 failed / 113 skipped；Completed immutable result、Developer completion-result preflight、EventRetention/EventArchive 与 production workflow 合同均包含在完整回归中。

113 个 skipped 项均要求真实 SQL Server，包括新增的 4 个 completion-result preflight clean/FULL OUTER JOIN/oversized/schema-failure 门禁，以及 action/source/workspace/session/result journal、runtime permission、Job startup projection/event paging 和跨 provider lease/`KILL SPID` 场景；它们不是通过，也不能替代真实多节点与故障注入验收。

### 2.11 Git worktree 创建崩溃接管增量（2026-08-18）

参考 Git 官方 `git worktree list --porcelain -z` 的稳定机器格式、LangGraph 对 durable side effect 的幂等/持久化要求，以及 Temporal 的“未知 Activity 结果必须先验证再重试”原则，本轮关闭了 `git worktree add` 已成功但 `.coding-agent-workspace.json` 尚未写入时的特定崩溃窗口：

- 严格解析 NUL-delimited worktree registration；unknown field、duplicate field、malformed record 均 fail closed；
- 只有原仓库登记的 exact worktree path、exact temporary branch ref、registration/worktree/branch 三方 HEAD 均等于 checkpoint `BaseHeadSha`、worktree clean、项目相对路径存在，且记录不是 bare/detached/prunable 时才允许补写 marker 并从 `Creating` 激活；
- 独立 clone 即使 branch/HEAD 相同也不能冒充 registered worktree；dirty tree、ref/HEAD 漂移或无法证明的物理状态进入 `ManualRecovery`，reason 为 `git-worktree-creation-unverified`；取消不会被误记为人工恢复；
- `.coding-agent-workspace.json` 现在是仓库根保留名：安全预检同时拒绝工作树或 HEAD 中已有该路径；status/diff/changed-file/commit candidate 使用 top-level literal exclude，显式提交 marker 被拒绝；
- 真实 Git 测试走 `GitTool -> ShellTool -> ProcessRunner`，证明实际 NUL 输出未在进程边界丢失。

该实现不覆盖 marker 写入后到 checkpoint activation、Git commit/cherry-pick、worktree cleanup/temporary branch removal、Docker lifecycle 或任意时点的全 run 恢复；也不构成真实 SQL、多 Worker、RWX PVC 故障注入验收，更不提供 Git 物理副作用 exactly-once。

### Archive custody receipt 增量（2026-08-18）

本轮把官方 attestation/transparency 项目的“显式 type/version、独立验证策略、不可把可解析 JSON 当可信证据”原则落到 archive custody 边界：新增 storage observation `/v1`、custody receipt `/v1` 与 check `/v1`；receipt 绑定 authenticated evidence artifact digest、current encrypted content-tree subject、provider/object version/ETag/checksum、retention lock/window、redacted identities、recorder artifact 与独立 HMAC key。输入严格 JSON、SHA-256 pinned、双读稳定、原子不覆盖，并拒绝 archive/source/direct-secret 参数。receipt reader 现在对嵌套 subject、evidence compatibility、storage/provider/version/retention、observer identity、时间窗口和非空 limitations 做完整 shape 校验；malformed nested receipt fail closed，verify 不重写 artifact。

这仍不是云 API 集成：observation 由 caller 提供，工具不上传、不查询 provider、不证明 WORM 持续有效；HMAC/digest pin 也不是 DSSE、公钥签名、Rekor transparency 或 SLSA provenance。真实 SQL、KMS/HSM、immutable storage/object lock、隔离恢复与 semantic compare 仍是上线 Gate。当前 receipt recorder 只接受 exact current artifact，mixed-version deployment 必须 freeze/drain。

### Developer 物理会话清理 custody 增量（2026-08-18；2026-08-22 fencing + identity hardening）

参考 OpenHands 把 conversation ownership/generation 与持久状态分层、LangGraph 把 deterministic replay 与外部副作用幂等分开、Codex 把 thread 与 worktree 隔离的共同边界，本轮没有把随机物理目录升级成 durable identity，而是补了独立的 Worker-local cleanup custody：

- `OpenAsync` materialization 失败与 `CloseAsync` 都统一进入有界即时 delete retry；删除失败后优先同卷 quarantine rename，避免继续占用活动 session namespace；
- 原子 JSON custody 使用 `pending/processing/settling/exhausted`；新 claim 始终使用唯一 `{orphanId}.{claimId}.json` incarnation，heartbeat 刷新活动 processing mtime，stale recovery 同时处理 processing/settling，并仅为升级恢复兼容 canonical legacy `{orphanId}.json` claim；
- heartbeat 只降低健康 owner 被误判 stale 的概率，不作为 fencing token。owner 必须先把自己的 processing incarnation 原子 move 到 settling 证明仍持有 custody，随后才能发布 fsync 后的 retry/exhausted record 或完成删除；source 已被 takeover 时旧 owner 不能触碰 replacement claim；
- processing→settling 后崩溃会由 stale settling recovery 返回 pending；destination 已发布但 settling 未删除时按重复 custody 回收，stale `.prepared` 文件也会清理；
- active custody filename、payload 与 tracked path leaf 共同构成授权边界：pending 只接受 canonical `{orphanId}.json`；新 processing/settling claim 使用 `{orphanId}.{claimId}.json`，stale recovery 兼容 canonical legacy orphan-only claim。读取时 filename orphan identity、payload `OrphanId` 与 canonical `RelativePath` safe leaf 的稳定派生 identity 必须一致，pending delete 与 stale republish 之前均验证，错配或损坏不调用 delete；只有 corrupt move 成功才计入 exhausted，source-missing 视为并发竞态，IO/权限失败则保留 active custody、readiness 继续报告 corrupt，并记录 `corrupt-move-failed`；
- retry/exhausted destination collision 只有在同一 custody lineage、attempt 不倒退且 published record 没有 active claim owner 时才可视为 equivalent/newer；无效或冲突 destination 保留 owned settling claim，记录低基数 `settlement-conflict`，等待后续隔离与恢复；
- pending reaper 采用原子持久化 cursor 的有界 round-robin：最多扫描 `4 × batch`，仅成功 claim 计入 batch，因而 corrupt move failure、future-due retry 与 claim race 不再固定占住 filename 前缀；cursor 只含 canonical filename，跨 restart 恢复，读写失败使用固定低基数 outcome 并退化为进程内游标；
- 非法 custody path、managed-root 外路径、第三层路径、中间目录 reparse point 与非法 quarantine leaf 全部 fail closed；非法 leaf 只生成 deterministic、payload-free corrupt marker，不删除目录，也不阻塞其他合法 orphan；
- Worker reaper 启动即 sweep；readiness 对 backlog degraded，对 exhausted/corrupt/过龄 orphan unhealthy；metrics 只使用 `outcome/renamed` 低基数标签，不记录源码、路径、session ID 或异常文本；
- readiness inspection 不再 `ToArray` 并解析无界目录：active 最多读取 `min(threshold + 1, 10,000)` 个 JSON，exhausted 最多查看 `10,001` 个 filename；超限通过 additive `InspectionTruncated` 返回 lower-bound counts 并 fail closed unhealthy，防止大 backlog 把 probe 和 cleanup gate 一起拖死；
- Production Worker 强制 `DeveloperSessionCleanup:Enabled=true`。

该 custody 只负责 `/workspace/.coding-agent/workspaces/developer-sessions` 下的物理 Developer copy。设计复核参考 Kubernetes client-go [`leaderelection`](https://github.com/kubernetes/client-go/blob/master/tools/leaderelection/leaderelection.go) 对“lease 不自动提供 fencing”的明确限制、[`LeaseLock`](https://github.com/kubernetes/client-go/blob/master/tools/leaderelection/resourcelock/leaselock.go) 的 owner/renew coordination，以及 etcd [`concurrency.Mutex`](https://github.com/etcd-io/etcd/blob/main/client/v3/concurrency/mutex.go) 的 revision-based ownership 思路，以及 client-go [`workqueue`](https://github.com/kubernetes/client-go/blob/master/util/workqueue/queue.go) 把 dirty item 与 processing set 分离、完成后再重排队的公平处理思路；本实现没有声称与它们 wire/protocol compatible。logical checkpoint、round step journal 与 immutable Completed patch result 位于独立持久化层；local rename/delete 不是 physical exactly-once，真实 RWX 仍需验证 atomic rename 与跨节点 mtime coherence。

### Developer logical-session 终态增量（2026-08-18）

参考 LangGraph checkpoint/pending-write 把恢复游标与副作用结果分开、Temporal 把 Activity 结果未知与工作流确定性终止分开的原则，本轮先关闭 logical Developer session 的确定性终止重入窗口，而没有把它夸大成完整 replay：

- checkpoint 新增 fenced `Aborted` 终态，仅允许 `Materialized -> Aborted`；重复提交幂等并保留首次固定 reason code，takeover 可以更新 owner/fence 但不能改变终态；
- `agent-abort`、round/LLM/repeated-action/no-progress/prompt-budget limit 只写固定低敏 code，不持久化模型输出、用户文本、异常消息或路径；transient provider/store failure、durable integrity failure 与 cancellation 不会被错误冻结为 `Aborted`；
- `OpenAsync` 在创建随机物理目录前拒绝 `Aborted` 与 `ManualRecovery`；`Completed` 则校验并直接 replay immutable result，防止重复进入模型循环；
- 原始执行异常始终优先保留；abort checkpoint 与 physical cleanup 同时失败时使用有序 `AggregateException` 保留全部证据，cleanup 不再覆盖真实根因；
- SQL schema 增加 `TerminationCode/AbortedAt`、状态/终态/lifecycle CHECK 和最小列级 UPDATE 权限，旧表使用幂等增量迁移。

本小节描述的 terminal checkpoint 本身不提供 round resume；`AgentDeveloperSessionSteps` 负责未完成 round history，`AgentDeveloperSessionResults` 负责 Completed patch。read-only action、build/test 不重放，只消费 accepted observation；result replay 也不能宣传成所有外部副作用 replay。

### Release supply-chain gate 增量（2026-08-18）

`production-ci.yml` 与 tag/manual `release-image.yml` 均已配置 restore、NuGet direct/transitive vulnerability audit、format verify、Release warnings-as-errors build 和 `CODING_AGENT_REQUIRE_SQL_TESTS=true` 的 SQL-backed tests。13 个 solution project 均提交 `packages.lock.json`；`Directory.Build.props` 开启 lock file，CI/release/Docker restore 使用 `--locked-mode`。quality gate 在 checkout/执行仓库代码前要求受保护的 `vMAJOR.MINOR.PATCH[-prerelease]` SemVer tag，并拒绝 build metadata 与超过 OCI 128 字符上限的版本。release workflow 现固定为 `quality-gate -> untagged publish-by-digest -> exact pushed sandbox gate -> sign -> promote`：publish 只有 registry write、没有 OIDC，不暴露正式 tag；参考 [BuildKit reproducible builds](https://github.com/moby/buildkit/blob/v0.32.2/docs/build-repro.md) 与 [docker/setup-buildx-action](https://github.com/docker/setup-buildx-action)，Buildx 固定为 `v0.36.1`，BuildKit 固定为 `moby/buildkit:v0.32.2@sha256:28a898719c18a33f4e8000685287fa36fd0dd9560c6440227d3a732d79bb41d8`，并要求 checkout commit 等于 `GITHUB_SHA`、从 commit time 派生 `SOURCE_DATE_EPOCH`/created、启用 `rewrite-timestamp`、OCI media types 与 compatibility version `30`；published-image evidence 升级为 v2；pushed gate 对 exact registry digest 运行 mandatory Docker lifecycle；sign 不 checkout repository，唯一拥有 OIDC/attestation 权限，用 SHA-256 固定的 GitHub CLI `2.97.0` 对 app/sandbox 的 SLSA provenance 与 CycloneDX SBOM同时验证当前 bundle 和 registry OCI bundle，并绑定 workflow/ref/commit、拒绝 self-hosted signer，再通过固定 action commit且显式选择 Cosign `v3.1.3` 的 installer 完成签名与 identity verify；promote 只有 registry write，在 sign 成功后从 exact digest 创建 SemVer/SHA tag。写入前它用 pull-only bearer token对四个目标 tag 做 authenticated manifest HEAD：仅 `404` 表示不存在；已有 tag 只有在唯一 `Docker-Content-Digest` 与 gated digest 完全相同才允许幂等重跑；different digest、401/403、429/5xx、transport 或 response-shape drift 均 fail closed。全部 preflight 先于第一次 write，写后仍逐 tag 验证 digest，并生成 `coding-agent-release-tag-promotion/v2` evidence。部署仍按 digest。Python mutation tests 与 repository contract tests锁定 dependency graph、release-ref、mandatory Gate、job 集合、最小权限、验证/签名/提升顺序、防覆盖 preflight，并要求第三方 Action 使用 40 位 commit SHA。

这些是仓库配置与本地合同证据，不是 GitHub 托管环境的发布验收。branch/tag protection、environment approval、GHCR untagged push-by-digest/package permission、digest-pinned BuildKit pull、已配置的 clean-builder/no-cache 双构建 digest equality 在真实 runner/GHCR 上的执行结果、Buildx output digest、OIDC claim、GitHub attestation 当前/OCI bundle 验证、Rekor 可用性、Cosign identity policy、post-sign tag promotion、四类 tag preflight 分支、并发 TOCTOU、tag digest equality 和回滚仍须在真实仓库/registry/runners 上演练。固定 BuildKit、commit timestamp 与 exporter policy 之外，两个 Dockerfile 现已固定 Ubuntu Snapshot `20260819T000000Z`、原始 source SHA-256 和精确包版本，并从 exact pushed digest 验证完整 dpkg manifest；但真实 runner 上的 snapshot 网络构建、fresh-builder digest equality、GHCR pull/extract 仍未验收，因此仍不能声称完整 bit-for-bit 可复现。preflight 不是原子 compare-and-swap，也不能替代 registry 服务端 immutable-tag policy；若 provider 支持该 policy，生产环境必须另行启用和审计。

### 2.12 Developer round journal 与 SQL 可运营性增量（2026-08-18）

参考 OpenHands 的 event/state 分层、mini-SWE-agent 的线性 trajectory、LangGraph 的 durable execution 约束，以及 Microsoft Agent Framework DurableTask 的持久状态/确定性 replay 边界，本项目新增 `AgentDeveloperSessionSteps`：

- LLM dispatch 前冻结 exact prompt，完成后 first-write-wins 保存 action、accepted observation 及 cursor/budget；step 由 session generation、当前 Job lease 与 fencing token 保护。
- 恢复时完整校验 round 连续性、payload hash、schema、generation、timestamp 与 cursor；`ApplyTextEdits` 使用 durable file receipt 重物化。read-only action 与 build/test 不重放，只恢复 accepted observation。
- SQL `Prepare/Complete` 热路径改为 Serializable 下的 session-range aggregate summary，使用聚集主键 `(SessionId, RoundNo)`、`UPDLOCK/HOLDLOCK/FORCESEEK` 与 `MAXDOP 1`，避免每轮 O(n²) 重读历史 `nvarchar(max)` payload；目标 step 和前一 step 仍做完整对象校验。
- 暴露 payload-free `developer_step_store` operation/error/duration/journal-round metrics；生产仍须叠加 SQL 原生的表/索引容量、data/log I/O、lock wait、deadlock 与执行计划监控。

step payload 是高敏私有恢复数据，可能含用户 Prompt、源码、diff、命令输出和内部路径。生产必须启用 SQL TDE、加密备份、最小对象/列权限、数据库审计和 KMS/HSM 管理的密钥轮换；这些 payload 不得投影到 telemetry、公共 Event、SSE 或 metadata-only trajectory。当前没有真实 SQL Server，SQL 语法、执行计划、key-range lock、并发 takeover 和权限均未完成生产验收。

Finish 首次完成会把 patch 提交为独立 immutable result；Completed takeover 不再依赖已完成 step 或文件重物化。`ApplyTextEdits` 多文件 action 仍不是整体原子；read-only dispatch 到 step completion 之间仍有重新读取窗口；team message 依赖稳定 EntryId。以上均不得宣传为外部 exactly-once。

### 2.13 Completed patch 独立结果增量（2026-08-18）

对照 LangGraph 的 durable result replay 与 OpenHands 的 conversation persistence/runtime 分层，本项目新增独立 completion artifact：

- 当前 writer 使用 schema v2 lossless canonical `CodePatch` JSON + SHA-256：固定 ordinal property order、camel-case member、strict string enum 与 encoder，精确保留源码 CR/LF/Unicode；reader 仅兼容 legacy normalized v1/v2，并严格拒绝 unknown member、numeric enum、非规范 JSON、错误 envelope/original-content hash、过大 payload、operation/content-state、identity/path drift。
- SQL `AgentDeveloperSessionResults` append-only、first-write-wins，并通过复合 FK 绑定 checkpoint generation；runtime 无 UPDATE/DELETE。
- completion result insert 与 checkpoint `Materialized -> Completed` 位于同一 fenced Serializable transaction；同值 retry 幂等，冲突结果和损坏 coupling fail closed。
- Completed recovery 不调用模型、不加载 step journal、不访问源 workspace，也不创建 physical session。
- `CodingAgent.DeveloperSessionResultPreflight` 已作为独立生产 artifact/镜像工具落地：冻结提交并 drain Worker=0 后，用临时 SELECT-only identity 在一个 Serializable transaction 中流式全量校验 checkpoint/result coupling、schema/canonical/hash/semantic/path；输出不包含 row identity、路径、源码或 payload，超大 payload 不物化。单元测试锁定 aggregate/脱敏/连接安全/query shape，4 个真实 SQL 集成测试由 mandatory-SQL CI 负责零 skip 执行。

这关闭的是“已完成 Agent 结果依赖 ephemeral workspace 才能恢复”和“schema rollout 没有自动全量兼容性 Gate”的代码窗口。它本身不关闭 provider dispatch、Git、进程、Docker 或文件系统副作用的 crash gap；后续 2.14 只单独关闭 Docker-backed fixed dotnet command 在受信容器证据仍存在时的特定窗口。当前开发环境没有真实 SQL Server，预检工具和 skipped SQL 测试不能替代执行计划、Serializable 锁、断连、权限与故障注入验收。

### 2.14 Docker-backed durable command reconciliation 增量（2026-08-18）

对照 LangGraph 对副作用隔离/持久结果 replay 的约束、OpenHands runtime/container 分层，以及 Temporal “外部 Activity 必须幂等或可验证”的原则，本项目为受限 Docker-backed fixed dotnet command 增加外部执行对账：

- SQL已授权的 command operation使用稳定 `command://{OperationId:N}`；`command-execution/docker/v5`先由 stable instance/workspace/operation派生 `codingagent-op-*` container、`codingagent-cache-*` cache volume与 `codingagent-result-*` result volume，并在 container/volume上绑定 managed/instance/contract/workspace/operation/command-sha256/result-volume/capture-contract identity。durable路径禁止 `--rm`；root capture supervisor将 bounded manifest/stdout/stderr原子持久化到 result volume，使 Worker在 journal receipt写入前崩溃后仍可对账。
- takeover通过 `docker ps --all`与 container/image/volume `inspect`核对 exact name/image/supervisor、required labels、workspace/cache/result mounts、tmpfs、immutable image env + Agent overrides、唯一 expected network、isolation/resource/log policy。Running有界轮询；Exited/dead只读取 verified result-volume artifact并校验 schema、OperationId、command hash、stream metadata/content hash、timestamps与 exit code。逻辑非零 exit形成 verified Failed result；capture supervisor failure返回 `Unavailable`/`capture-supervisor-*`/`Result=null`并进入人工恢复。daemon logs永远只是有界诊断，不是 authoritative receipt。
- client crash/disconnect、timeout/cancellation、缺失 exit code，以及 Docker CLI 125/126/127 都被视为 transport/launch 模糊结果，不能直接记录为逻辑 command failure，必须进入 reconciliation。Unavailable 最多重试三次；Unsupported、NotFound、IdentityConflict、持续 Unavailable 或非法 evidence 均进入 `ManualRecovery`。**NotFound 不能证明命令未执行，因此绝不自动 redispatch。**
- container 只在 receipt 已 Verified 后进行 exact-match best-effort cleanup；cleanup 现在使用 20 秒 token、外层 20 秒 deadline 和 `Task.Run` 同步阻塞隔离，忽略 cancellation、永不完成或同步阻塞都不能卡住权威 receipt replay。failure/timeout 不隐藏 receipt，也不触发 redispatch；`coding_agent.command_external_cleanup.attempts{outcome=completed|failure|timeout}` 与 reconciliation 指标不包含 OperationId、container ID、workspace 或错误文本。
- mixed-version contract 当前已推进到 fingerprint envelope schema `2`、`command-execution-environment/host/v5|docker/v9`、`command-execution/docker/v5`、`codingagent-command-capture/v1`、`dotnet-tool-command/v3`、durable command schema `8` + target schema `6`/`command-target-environment/v6`、`durable-command-node/v5` 与 node schema 5；Host v5 绑定 `ClearInheritedEnvironment`，Docker v11 绑定 settlement/log/capture identity 和 explicit-mTLS client-profile digest/flag tuple，target v6 将该 tuple 与 required Host executable identities 纳入 deployment target，lifecycle v5 绑定 container/cache/result-volume identity 与 reconciliation。Docker executable logical name/path/content/length identity 验证实际 CLI bytes，但不证明 publisher/signature/supply-chain provenance；endpoint/certificate/config path digest 只绑定配置值或路径，不证明证书 SAN、CA 或远端 daemon certificate provenance；client private-key 内容不做摘要。Docker v7 + durable schema `4` + target v2、Docker v8 + durable schema `5` + target v3 只允许 terminal historical/read-only。发布必须 drain 旧 Worker，并用 `Recreate` 禁止旧 descriptor/lifecycle/target/node contract 与当前版本混跑。

这一增量只适用于当前路由到 Docker的固定 dotnet command。它已覆盖 bounded result-volume artifact恢复，但 Host backend、任意 shell/Git command、通用 container lifecycle、外部删除/过期的 container/result volume、identity conflict与 capture supervisor failure仍没有自动完成证明，必须 fail closed或进入人工恢复。fake `IProcessRunner`单元测试只锁定协议与命令构造，不等于真实 daemon、mTLS、网络、重启/image prune、多 Worker、result-volume权限/orphan cleanup、rootless/SELinux/AppArmor验收，也不构成 physical exactly-once。

### 2.15 真实 Docker daemon CI 验收增量（2026-08-19）

- 新增 opt-in `DockerConfiguredFact` 与 fail-closed `CODING_AGENT_REQUIRE_DOCKER_TESTS` 合同；普通无 Docker 环境明确 skip，production/release mandatory 模式缺任一配置就执行并失败。
- mandatory manifest 现有 6 个真实 daemon lifecycle 测试：durable dispatch/Exited recovery/exact identity/Verified cleanup、Running observation、冲突 label 拒绝、NotFound 不重发，以及不同 `DockerInstanceId` 间不可观察/不可清理；每例 finally 只按当前 instance + 随机 OperationId 清理 container/volume/workspace。
- production CI 与 release quality-gate 依赖 `Dockerfile.sandbox` 中 literal、tag-and-digest-pinned SDK `FROM` identity，执行 filtered mandatory suite，并上传 daemon version、image inspect 与 TRX。仓库合同测试锁定 literal identity、禁止 image ARG/variable FROM、门禁顺序、release publish dependency、evidence 路径和 immutable Action SHA。
- 该增量把 fake runner 与真实 daemon 之间的第一层空白关闭，并静态锁定共享 daemon 上的 instance ownership 隔离；但 GitHub runner 本地 socket 仍不是 remote mTLS、daemon identity/readiness、多 Worker、RWX、daemon restart、GC/log truncation 或 Kubernetes failure injection 的证据。

### 2.16 Docker daemon identity readiness、claim admission 与 operation admission（2026-08-19）

- Moby `daemon/id.go` 显示 Engine ID 位于 data-root 的 `engine-id`，新建值当前是 UUID，但已有文件按原始字符串读取；因此 `DockerExpectedDaemonId` 只做非空、最多 256 字符、无控制字符校验，并使用 ordinal exact match，不 trim/lowercase/parse UUID。
- `DockerDaemonProbe` 以 argv 执行 `docker info --format {{json .ID}}`，严格要求成功退出、空 stderr、有界 stdout、完整 JSON string、合法非空 ID；exit 0 + stderr、empty/malformed/control/oversized response 全部 fail closed。probe result、health response 和普通错误日志都不携带 expected/actual ID、stderr、endpoint 或证书路径。
- Production Docker Worker 强制配置 daemon pin；API-only 不注册 probe，也不需要 Docker 配置。API-only 与 Host backend 只注册 allow-all operation gate 以满足后端依赖；readiness 中 `docker-daemon` 只标记 `ready`，mismatch 不进入 liveness。
- 由于 Kubernetes readiness 不会停止 Worker 主动轮询 SQL，`AgentJobManager` 在 run claim、approval-decision claim、local run 和 local decision recovery 前增加 `IWorkerExecutionAdmissionGate`。mismatch/timeout/unavailable/invalid 会拒绝新工作；非 Production unpinned 兼容模式仅 warning 后放行。
- claim gate 用 5 秒 monotonic cache 和 process-wide physical task single-flight，避免 `MaxConcurrentJobs + decision loop` 在每次 poll 都各启动 Docker CLI；拒绝计数使用 `coding_agent.worker.runtime_admission.denied{worker.kind,reason}` 固定低基数标签。StopAsync 能取消长 retry delay。
- `DockerCommandExecutionBackend` 另接入 `IDockerRuntimeOperationAdmissionGate`，在真正发出 CLI 前再次 probe。command dispatch、timeout reconciliation cleanup、external/ephemeral/workspace destructive cleanup 使用 Fresh；read-only reconciliation/observation 使用 1 秒 monotonic cache。并发 Fresh 可共享请求开始后完成的 single-flight probe，顺序 Fresh 必须重新 probe；拒绝时 runner invocation 为 0，metric 为 `coding_agent.docker.runtime_operation_admission.denied{operation,reason}`，operation/reason 均固定低基数。
- production/release mandatory Docker tests 现在要求 `CODING_AGENT_DOCKER_TEST_DAEMON_ID`，workflow 从 CI daemon 读取、严格校验并只写入 `GITHUB_ENV`，不打印或上传该 ID；测试 backend 使用生产同款 probe/gate。这是 ephemeral CI acceptance，不是 Production TOFU。
- 两层 gate 分别关闭“readiness 正常但 Worker 仍继续 claim”和“claim 后到实际 Docker CLI 完全没有复核”的代码缺口。它们不撤销 lease、不自动终止 in-flight container，也不形成 Docker API 原子事务：probe 后、`docker run` 的 create/start/attach 多请求期间仍可能漂移，data-root/Engine ID 仍可被复制。remote mTLS、operation journal、SQL fencing 和真实 endpoint drift/daemon restart/Kubernetes 故障注入仍是上线 Gate。

### 2.17 审批 Git durable receipt 与恢复语义（2026-08-19）

- 审批 `CherryPick` 不再只依赖 Job decision phase：ActionOperation 冻结 candidate/base/source/contract，依次记录 dispatch、canonical observation 和 independent verification；external identity 不包含物理路径或 source identity。
- 参考 LangGraph/Temporal 的共同模式，把“外部副作用 receipt”和“工作流 checkpoint”分开处理：Git 已成功且 receipt 已 Verified 后，若 `RepositoryIntegrated` Job checkpoint 写失败，takeover Worker 先消费并复验 receipt，再补 checkpoint，禁止因为控制面投影缺失而重复 cherry-pick。
- 参考 OpenHands 的 Action/Observation 分离，Git process return 仅是 observation，只有 parent/tree/message/identity verifier 通过才可进入 Verified；参考 Codex 的 worktree/sandbox 边界，不把物理工作区存在与否当成仓库集成真相源。
- Git `cherry-pick -x` 可辅助人工 provenance，但不能替代稳定 OperationId、fencing、canonical hash 和当前仓库证据。SQL 与 Git 仍无跨系统原子事务。
- `Verified` 是可消费状态而不是永久事实：后续 reset/force update/receipt drift 触发 `Verified -> ManualRecovery`，保留原 hash/event，禁止回到 `Dispatched`。真实 SQL 测试已添加，但当前机器无 SQL Server，因此该用例 skip；发布 Gate 必须在 staging 零 skip 执行。

### 2.18 SourceIntegration terminal receipt invalidation（2026-08-19）

- 参考 Temporal/LangGraph 的 durable checkpoint + external reconciliation 模式，源码集成的 commit object、reference publication 和 terminal verification 分开持久化；candidate SHA 在 CAS 前冻结，恢复按 commit/ref/tree evidence 决定继续、完成或隔离。
- `Committed/Completed/RolledBack` 的历史 receipt 在外部 Git/ref/worktree 漂移后不再保持可消费语义，状态机允许它们单向升级为 `ManualRecovery`，同时保留 commit、validation、completion/rollback tree evidence。该升级不撤销历史，也不重新开放 side effect dispatch。
- Local 与 SQL journal、SQL transition/aggregate constraints 及协调器测试已覆盖固定 reason、幂等、receipt 保留、stale-fence 拒绝和 ManualRecovery 禁止重入；真实 SQL 测试在当前机器仍 skip，真实多 Worker Git/RWX failpoint 是发布阻断项。

### 2.19 Detached HEAD durable publication admission（2026-08-19）

本轮使用本机 Git 2.53.0 做真实临时仓库实验，并对照 OpenHands（`49812ee20d5f0c2a3cc3faa416e798fd89c7e5d0`）、SWE-agent（`3ea751c087f32b16e039a2233dd6eefecef325d5`）、aider（`5dc9490bb35f9729ef2c95d00a19ccd30c26339c`）和 goose（`9f941fbfc5f479d26747d13147457138163ab94e`）的 worktree/session/state-machine 边界，结论不是“HEAD 无法读取”，而是 publication target 的引用模式必须被冻结并可验证：

- `git show-ref --verify --hash HEAD` 在 attached/detached HEAD 下都能读取 OID；真正风险是 checkpoint 后 HEAD 从 direct ref 漂移为 symbolic branch，普通 `git update-ref HEAD new old` 会移动当前 branch，而 `--no-deref` 会把 symbolic HEAD 覆写成 direct ref。Git porcelain 没有把“HEAD 仍是 direct ref”与 OID CAS 作为一个受支持的原子前置条件。
- 因此 production durable auto-commit 采用 fail-closed admission：只允许 workspace checkpoint 冻结的 canonical `refs/heads/*`，不把 `HEAD` 作为 publication target。`AgentOrchestrator` 在正式 source patch 前拒绝空 `SourceBranch`，`SourceIntegrationCoordinator` 拒绝非 canonical branch definition，`GitTool` 在 shell dispatch 和 mutation-lease touch 前拒绝 `HEAD`。
- 单元测试覆盖三层拒绝、journal/patch/commit-object/CAS 零副作用；真实 Git 测试证明 detached HEAD、显式 branch ref 与 OID 都保持不变。该证据是本地单进程 Git 语义回归，不是共享 RWX、多 Worker、外部 ref mutation 或 SQL/Git 故障注入验收。
- 运维处置不是“恢复 detached HEAD 自动提交”：应冻结该 source，checkout 经批准的显式 branch，重新建立 workspace checkpoint，并创建新的 run attempt；旧 attempt 不得手工改写 target ref 后继续。

### 2.20 Frozen target 与 active worktree branch 绑定（2026-08-19）

继续沿用 OpenHands、SWE-agent、aider 与 goose 的 worktree/session 隔离对照，本轮补充验证了一个仅冻结 target ref/OID 仍会遗漏的边界：`main` 与 `feature` 可同时指向同一 base OID；checkpoint 后外部 checkout `feature` 不改变 `refs/heads/main`，所以原 base-reference check 通过，但 source patch/validation 会落在 feature 工作树，candidate/CAS 却仍发布到 frozen main。

- `SourceIntegrationCoordinator` 新增 exact current symbolic-ref invariant，并覆盖 `Prepared`、`PatchApplying` 首次/接管与 dispatch 前后、`PatchApplied/Validating`、rollback dispatch 前后、candidate creation、`RefUpdatePending` reconcile/CAS 前以及 CAS 后写 `Committed` 前。任何 detached/其他 branch/不可观测结果都以固定 reason `target-worktree-reference-drift` 进入 `ManualRecovery`。
- 若 CAS 前发现漂移，patch/candidate/CAS 按对应 barrier 停止；若 CAS 已成功而终态 checkpoint 前发现漂移，target 可能已发布 candidate，journal 保留 `CommitSha` 并隔离，禁止将其误判为“未发布”后重试。
- 新增 fake-Git 时序测试覆盖 takeover、apply/rollback dispatch 窄窗口、candidate/CAS 与 post-CAS 漂移；真实 Git 回归构造 main/feature 同 OID 后 checkout feature，证明协调器在 source patch、commit object 和 CAS 均为零时拒绝，两个 branch OID 与文件内容不变。
- 这些 barrier 不与外部 `git checkout/reset` 形成原子事务。受控 source ownership、共享 RWX 多 Worker fencing、真实 SQL/Git kill/failpoint 与外部 Git mutation 注入仍是 production Gate，不能因本地测试通过宣称完全生产就绪。

### 2.21 Git-native worktree custody（2026-08-19）

本增量继续使用已固定的对照版本，不浮动到 GitHub 默认分支：OpenHands `49812ee20d5f0c2a3cc3faa416e798fd89c7e5d0`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5`、aider `5dc9490bb35f9729ef2c95d00a19ccd30c26339c`、goose `9f941fbfc5f479d26747d13147457138163ab94e`。这些项目提供 worktree/session/sandbox/state-machine 对照，但本项目的 Git-native custody、reason code 与 SQL fenced journal 结论以当前实现和真实 Git 实验为准，不把参考项目行为直接当作本项目保证。

- 新增长生命周期 index guard：保持 `git update-index --index-info` transaction 存活并占有 `index.lock`；新增 prepared HEAD guard：`git update-ref --stdin` 执行 `start`、`option no-deref`、`symref-verify HEAD <frozen target>`、`prepare` 后占有 `HEAD.lock`。两者建立后在 guard 内重查 pre-tree/base ref/active branch。
- patch apply/takeover、validation、rollback 与 commit-object creation 全程维持两个 guard。candidate SHA 先持久化为 `RefUpdatePending`；CAS 前只释放 HEAD guard，index guard 持续，CAS 后立即重获并验证 HEAD guard，之后才能写 `Committed`。这把普通 checkout/reset 等 Git porcelain mutation 的检查后竞态缩小到明确的 publication 窗口，但不创造 SQL/Git/filesystem 原子事务。
- 首次 `Prepared` acquisition failure 保持 Prepared 且不 dispatch；活动 takeover acquisition failure 以 `source-worktree-custody-unavailable` 隔离。guard process/lock 消失或 post-CAS HEAD reacquire/verify 失败以 `source-worktree-custody-lost` 隔离，禁止自动 rollback/再次 CAS，并保留 `CommitSha` 和 ref evidence。未知 `HEAD.lock`/`index.lock` 不自动删除。
- Pod/节点硬杀残留 lock 的人工顺序固定为：确认无存活 Git process，确认无活动 source mutation lease/owner，检查 SourceIntegration journal/candidate/ref/reflog/tree evidence，然后才可经批准处理明确 stale lock。该设计不能防恶意同 UID 进程、直接文件写或底层 RWX mutation，生产仍需独占 source mount 与进程/UID 隔离。
- 本地真实 Git guard 测试不是 production acceptance。真实 SQL Server + Git + 至少两个 Worker + RWX/mount kill gate 尚未完成，因此仍不得宣称完全生产就绪。

### 2.22 Command subprocess 有界结算（2026-08-19）

在 pinned goose `9f941fbfc5f479d26747d13147457138163ab94e` 的 review orchestrator 中，异步 child command 显式启用 `kill_on_drop(true)`，其注释把“future 被丢弃后子进程继续在后台运行”视为必须封闭的资源/费用风险。本项目没有把 Rust/Tokio 的 drop 语义直接当作 .NET 保证，而是据此重新审计 `ProcessRunner` 的 timeout/cancellation 路径，发现原实现只调用 `Kill(entireProcessTree: true)`，没有等待退出；stdout/stderr observation 与 cleanup callback 也都可能无期限等待。

本轮已落地：

- timeout、外部取消和受控 backend exception 后，先 kill tree，再用独立 5 秒 deadline 等待并复核主进程退出；无法确认时返回稳定 `Failed`，记录 `termination-unconfirmed`，且不运行可能与存活进程竞态的 cleanup；
- 正常退出与异常终止都给 stdout/stderr 5 秒 bounded drain；timeout/failure 关闭本地 reader、观察后台 task，并 fail closed，不把缺失输出解释成普通 command exit；
- cleanup 仅在退出已确认后运行，既传入 20 秒 token，又通过 `Task.Run` + 外层 `WaitAsync` 防止 callback 忽略 token、永不完成或在返回 Task 前同步阻塞；failure/timeout 保留原始 timeout/cancel 语义并追加固定诊断；
- 新增 payload-free counter `coding_agent.command_process_settlement.attempts`，outcome 固定为 `terminated`、`termination-unconfirmed`、`output-read-limit-exceeded`、`output-drain-timeout`、`output-drain-failed`、`cleanup-completed`、`cleanup-failed`、`cleanup-timeout`；每流实际读取硬上限为 retained cap 的 `8` 倍，不含 PID、命令、参数、路径、container identity 或异常文本；
- 新增 7 个真实子进程单元测试，覆盖非零正常完成的 stdout/stderr/exit code、timeout 后确认退出再 cleanup、外部取消、忽略 cancellation 的永不完成 cleanup、同步阻塞 cleanup、cleanup exception 与 start 前取消。测试代码按 Windows PowerShell 和 `/bin/sh` 分支实现；本次 Windows 本地执行全部通过。
- 2026-09-01 的后续审计将 counter 设为私有，并把全部 11 个 publication site 收敛到固定 outcome allowlist 的非抛出 wrapper；新增 hostile 同步 `MeterListener` 回归证明 termination observation 抛错后仍执行 cleanup、保留固定 timeout result，并继续发布后续 settlement observation。`deploy/observability/command-process-settlement-alert-policy.json` 与 mutation validator 固定 instrument、维度、告警等级/窗口、60 秒 cumulative export 和 180 秒 silence=`not-healthy`。这仍只是 repository/local contract，live production acceptance pending。

2026-08-19 本轮完整本地门禁：format clean；Release `-warnaserror` 0 warning / 0 error；Unit 691 passed / 0 skipped / 0 failed；Integration 412 passed / 122 skipped / 0 failed。122 个 skipped 仍主要要求真实 SQL Server/Docker，因此不是生产验收。

Durable Verified external cleanup 同轮补充了 2 个确定性测试：callback 永不完成/忽略 token，以及在返回 `Task` 前同步阻塞；二者均在注入 deadline 内返回已验证 receipt，并记录 `outcome=timeout`。这不代表 orphan container 已被删除，仍须依靠 instance-scoped reconciliation/reaper。

该改进只封闭 Worker 内单次 CLI 生命周期。它不提供 Host process durable identity/receipt/reconciliation，也不能由主进程退出推出 remote Docker container 已停止；真实 daemon client disconnect/restart、后代逃逸、PID namespace、Kubernetes SIGKILL 和 orphan cleanup 仍须在生产 Gate 注入验证。Production Worker 继续强制 Docker，durable command 的模糊 transport 结果继续通过 SQL journal + exact container evidence 对账，不能因本轮本地测试而宣称 process 或 container exactly-once。

参考：<https://github.com/block/goose/blob/9f941fbfc5f479d26747d13147457138163ab94e/crates/goose-cli/src/commands/review/orchestrator.rs>

### 2.23 SemanticKernel provider request 有界等待（2026-08-19）

参考审计固定使用 block/goose commit `9f941fbfc5f479d26747d13147457138163ab94e`。其中 `crates/goose-sdk/src/bindings.rs` 直接以 `tokio::time::timeout` 包裹 provider future 并把 elapsed 映射为 timeout；`crates/goose-providers/src/openai.rs` 对 OpenAI 上下文探测使用同类外层 timeout，目标都是避免不合作 endpoint 让调用方永久挂起。本项目只复用了“provider future 之外必须有独立 hard deadline”这一工程模式，没有把 Rust/Tokio 的 future drop 或取消语义当作 .NET/Semantic Kernel 保证。

当前 `SemanticKernelJsonClient` 为 provider 创建独立 cancellation source，先按 `OpenAI:RequestTimeoutSeconds` 通过非阻塞 `CancelAsync` 发出合作式 soft cancellation，再等待固定 1 秒 grace；外层 hard deadline 到达后调用方返回。provider token 在 `Task.Run` 排队前捕获，CTS 生命周期跟随物理 request settlement；provider CTS 不与 caller token 直接 linked，因此阻塞或抛异常的取消回调不会同步卡住 caller 的取消线程。provider request callback 由 `Task.Run` 隔离，覆盖 durable 授权后的 pinned context 获取和 chat completion，并覆盖 legacy chat completion，因此 callback 在返回 `Task` 前同步阻塞不会永久占住调用线程。

若 hard deadline 或 caller cancellation 时 request task 仍未结算，`coding_agent.llm_provider_request.abandonments` 增长，标签仅为 `mode=durable|legacy`、`reason=hard-deadline|caller-cancelled`。对应 `_llmConcurrency` lease 不立即释放，而是在后台 task 真正完成时由 continuation 释放；永不完成的请求最多耗尽 `MaxConcurrentLlmCalls`，随后 fail closed，限制未知请求与潜在计费的无限堆积。

durable dispatch 一旦授权，timeout/cancellation 等模糊结果统一记录 `Indeterminate` 并隔离到 `ManualRecovery`，错误明确禁止 automatic resend。legacy 在完整响应被观察前遇到 hard timeout、cooperative soft timeout、429/5xx、transport、SDK 或 generic provider exception 时同样以固定错误终止 retry loop；物理 task 已结算并不能证明远端未执行。只有完整 provider response 已观察后的本地 JSON/schema 校验失败可按 durable 规则重新授权；明确的 structured-output 拒绝只记录为显式应用层兼容决策，本身不触发 durable 重新授权。

局限必须保留：`Task.Run + timeout` 不能杀死恶意 callback、无限阻塞线程或远端已接收的请求；永久 request task 会永久占用本进程的 slot，Pod 重启也只能恢复本地容量，不能证明 provider 未执行、未计费或允许 durable resend。真实 provider SDK、代理、连接池和 endpoint fault injection 尚未在本环境完成，因此这一增量是代码边界与运维合同，不是生产验收完成证明。

参考：

- <https://github.com/block/goose/blob/9f941fbfc5f479d26747d13147457138163ab94e/crates/goose-sdk/src/bindings.rs>
- <https://github.com/block/goose/blob/9f941fbfc5f479d26747d13147457138163ab94e/crates/goose-providers/src/openai.rs>

### 2.24 OpenAI 配置、模型目录单飞与槽位 current metrics（2026-08-19）

源码复核确认 `OpenAIOptions.ValidateProductionRanges()` 对 `RequestTimeoutSeconds=1..3600`、`JsonRetryCount=0..5`、`RetryBaseDelayMilliseconds=0..60000`、`RetryMaxDelaySeconds=1..300`、`ModelCatalogCacheSeconds=1..86400` 做闭区间校验，并要求 `RetryMaxDelaySeconds * 1000 >= RetryBaseDelayMilliseconds`。`AddCodingAgent` 在服务注册前调用该校验，model-catalog/provider 的内部构造路径也复核，避免非法整数延迟到 `Task.Delay`、timeout 或 cache expiry 计算才失败。

`AgentKernelFactory` 对默认 OpenAI endpoint 与自定义兼容 endpoint 都显式构造受控 `OpenAIClient`：`RetryPolicy=0`，`HttpClient.Timeout=Timeout.InfiniteTimeSpan`，`ClientPipelineOptions.NetworkTimeout=Timeout.InfiniteTimeSpan`。这两项 infinite 只移除 SDK/HTTP transport 的竞争 timeout，逻辑期限仍由 `SemanticKernelJsonClient` 的 provider soft timeout + outer hard deadline 管理。500、429 与 transport ambiguity 不再由 SDK 隐藏重发，因此一次 durable 授权不会因 SDK retry 自动扩展为多个 chat POST transport attempt。

应用层只有在完整 provider response 已观察后发生本地 JSON/schema 校验失败，才可按 durable 规则重新授权受控尝试；structured-output 拒绝本身不是 transport retry。fake handler 之外，现已用真实 OS loopback socket、生产 `AgentKernelFactory`、OpenAI SDK 2.10.0 与 Semantic Kernel 1.79.0 覆盖首个 500/429、完整 POST 后 peer drop、307/308、CONNECT 502/无响应、IPv6 authority、畸形/超大 CONNECT response、取消清理和不受信 HTTPS proxy TLS；每个场景固定单次 POST 或 CONNECT。`/models` 仍是独立 GET、single-flight 与目录 deadline 边界。

作为独立边界，`OpenAIModelCatalogService` 的 `_refreshOperation` 是进程内物理 single-flight：缓存缺失或过期时并发 caller 共享一个 `Task.Run(() => RefreshCoreAsync(...))`，从该物理 operation 创建时同时启动 soft deadline 和“timeout + 固定 1 秒 grace”的 hard deadline。caller cancellation 仅取消自己的 `WaitAsync`，不取消共享 refresh；hard deadline 返回后，未 settlement 的 `_refreshOperation` 仍保留，后续 caller 不会无限新建 `/models` 请求。只有物理 task settlement 后才清理 timer/CTS 并清除 single-flight。configured `ModelId` 可以在目录 `TimeoutException` 时使用 `catalog-unavailable-configured-fallback`，但这不是目录 endpoint 健康证明。

新增指标合同与 ownership 一致：`coding_agent.llm_provider_slots.in_use{mode=durable|legacy}` 是当前已取得 slot；`coding_agent.llm_provider_slots.abandoned_retained{mode=durable|legacy,reason=hard-deadline|caller-cancelled}` 是调用方离开后仍保留到物理 settlement 的 current subset；`coding_agent.llm_provider_request.abandonments` 使用同一 `mode/reason` 记录累计离开事件。两项 current instrument 均为 `ObservableGauge<long>`，从进程内固定标签组合的原子状态生成完整 snapshot；listener/exporter 一次 collection 失败不会因丢失历史 delta 而永久污染后续 current value。它们仍按进程实例从 0 构建并在重启后归零；不能据此推断远端请求已取消或未计费。Kubernetes 的 `OpenTelemetry:ServiceInstanceId` 只提供最多 222 字符的 Pod UID prefix，应用在每次进程启动时追加 32 字符 UUID，最终 `service.instance.id` 最多 255 字符；该值保留为资源属性而不复制为 measurement tag。运维应保留实例维度，并对 retained 持续大于 0、`in_use` 接近/达到 `Agent:MaxConcurrentLlmCalls` 和 abandonment 持续增长告警，禁止靠盲目提高并发掩盖非合作 provider。

这些改动封闭配置溢出、chat transport 隐藏 retry、并发模型目录风暴和 provider slot ownership 的本地代码边界，并把旧 `WebProxy` dropped-CONNECT 的一次 SDK 调用 16 次 CONNECT 缩减为 single explicit tunnel。当前 `openai-transport/v5` 还把 connect、pooled lifetime、idle、response drain、provider response header 与 SDK 缓冲前 16 MiB response body 设为有限、可指纹化边界。仍未完成真实 provider、企业代理、受信 TLS peer、CNI/NetworkPolicy、计费审计、proxy/DNS failover、跨分钟连接轮换、Pod restart 与模型目录长期不 settlement 的生产故障注入；configured fallback、current metric 归零、fake handler 或 loopback green 都不能替代该验收。

### 2.25 OpenAI endpoint durable identity 与诊断脱敏（2026-08-19）

新增集中 `OpenAIEndpointPolicy` 与启动期冻结的 `OpenAIEndpointDescriptor`，默认/自定义 endpoint 不再由 chat client、模型目录、health、kernel factory、provider/cache 和 durable input fingerprint 各自读取可变 options 或重复解析 URL。`AddCodingAgent` 只解析一次，所有消费者共享同一 canonical endpoint、models endpoint、compatibility-handler 决策和 `EndpointFingerprint`；运行期修改 `OpenAIOptions.Endpoint` 不会改变实际网络目标或 durable identity，避免 TOCTOU 和同进程 wiring 分叉。`openai-endpoint/v2` 只接受绝对 HTTPS 或 loopback HTTP，拒绝有值或空 userinfo、query、fragment；scheme、IDN host、IPv6、默认端口和末尾 `/` 规范化，percent escape 的十六进制字母统一为大写，但不解码保留字符且保留普通 path 大小写。`/v1/` 与 `/v1`、`%2f` 与 `%2F` 得到相同 identity；encoded slash 与普通 `/`、`/TenantA` 与 `/tenanta` 得到不同 identity。恢复时 endpoint identity drift 会改变 frozen input，并在任何新授权、pinned provider 或物理 dispatch 前 fail closed。

该 fingerprint 合同升级以及任何 endpoint/path identity 变更都要求发布前 freeze admission、drain Worker=0 并处理全部未终态 LLM operation，再通过新进程切换；禁止旧新 Worker 混跑，也不能依赖运行期 options reload。合同测试覆盖 null/空白/显式默认 endpoint、IDN/punycode、IPv6 展开/压缩、默认/非默认端口、percent-escape hex case、encoded slash、普通 path case，以及 query/userinfo/fragment 和非 loopback HTTP 拒绝；还直接捕获 OpenAI SDK 实际 chat request URI 与 `/models` URI，并验证 options mutation 后 health/catalog/chat/durable fingerprint 都保持启动期 identity。durability 测试覆盖 Verified、Prepared、Rejected 与 structured-output fallback checkpoint 上的 endpoint drift，确认不会新增授权或物理 dispatch。health/readiness 错误不回显 secret-bearing endpoint。

`OpenAICompatibilityHandler` 不再预读请求 JSON、枚举 header value 或读取错误正文；只记录 method、安全 URI 的 scheme/host/非默认 port/path 和失败 status code。throwing logger、single-use request content 与不可读 response content 不会因诊断路径改变 transport 结果。该加固不能证明代理、Collector、日志 backend 或 provider 不记录 payload，真实链路仍需独立审计。

### 2.26 Worker current gauge 与停机 telemetry 非干扰（2026-08-19）

`coding_agent.worker.active_jobs{worker.kind=run|decision}` 和 `coding_agent.worker.draining` 已从 delta 型 instrument 收敛为 `ObservableGauge<long>`。前者只从固定 `run`、`decision` 两个原子状态生成 snapshot，后者只报告当前进程 drain 状态；没有 JobId、WorkerId、异常、路径或其他动态标签。

worker current gauge collection、`coding_agent.worker.drain.forced` counter、`coding_agent.worker.drain.duration` histogram 与 shutdown 日志都通过 best-effort/no-throw 边界记录。hostile listener/exporter 或 logger 失败不能打断 worker admission、泄漏 active execution ownership、阻止 deadline 后 cancellation，或令 `StopAsync`/drain 因 telemetry 失败而中断。current gauge 仍按进程实例重建并在重启后归零；看板必须保留资源属性 `service.instance.id`，不能把新实例的 0 当作旧实例已正常 settlement。

新增 hostile `MeterListener` 集成测试验证 forced drain 后 `active_jobs{run}` 和 `worker.draining` 最终回到 0，但这只证明进程内代码非干扰合同；真实 Kubernetes SIGTERM/SIGKILL、SQL fencing、Collector/exporter 故障和滚动升级仍属于上线前验收。

### 2.27 Production API authentication fail-closed（2026-08-19）

- Production API 现在把 `AgentApi:RequireApiKey=true` 作为启动期硬门禁；配置关闭认证时，`ValidateOnStart` 在监听业务流量前失败，不再只依赖 readiness 报警。
- `ApiKeyCredentialResolver` 在构造时冻结启用状态、header 名与 current/next Key 预哈希材料；Key 必须是 32–4096 UTF-8 bytes 的单一 header value，自定义 header 不能命名为 `Authorization`。重复自定义 header、重复 Bearer、逗号合并值或同时提供两种来源都 fail closed。即使测试宿主或未来 wiring 绕过启动验证，Production `/api` 也返回 `503 application/problem+json`，不会进入 Controller。
- limiter 保持在认证拒绝之前，但只给通过 fixed-time comparison 的已配置 Key 分配稳定、非明文 credential partition；缺失/无效 Key 按直接 remote endpoint 进入 fallback，攻击者不能用随机 Key 制造无界 partition，也不能消耗合法 Key partition。解析结果缓存在 request items，limiter 与认证复用同一冻结判定。
- `/health/*` 继续不认证，并显式挂载 `DisableRateLimiting` metadata；ASP.NET Core 官方 middleware 会在获取 global/endpoint lease 前跳过该 endpoint，避免业务 quota 或攻击流量把探针变成 `429`。这一行为通过连续 probe 集成测试验证。
- 运行期 `IOptions` 或 request header mutation 不能关闭已冻结边界或让同一请求跨 partition，策略切换要求重启。此处记录的是 2.27 当时的历史边界：当时的 fixed-window limiter 是每进程/副本内状态，Key 仍只是 deployment-wide shared secret，尚不提供 tenant/resource 级 RBAC。Round 163 已用完整 scoped credential tuple、稳定 tenant/principal owner、对象级授权与 owner-stable quota partition supersede 该授权缺口；limiter 仍是每进程状态，不能描述为 distributed rate limiting。

### 2.28 Docker durable environment identity v4 历史增量（2026-08-19）

- v4 首次在稳定 `DockerInstanceId` 外把 exact `DockerExpectedDaemonId` 的 SHA-256 纳入 durable identity；原始 Engine ID 只在内存中参与哈希，不写入 durable payload、错误或日志。daemon/data-root pin 变化因此会在旧 operation 获得新 dispatch 前 fail closed。
- container/cache/result-volume name、required labels与 reconciliation由独立 `command-execution/docker/v5` lifecycle contract定义。`AgentExecutionOptions`是启动期 snapshot，不支持运行期热改 backend、application/sandbox image、instance、daemon pin、network、resource、log或 capture policy。
- 该历史 v4 transition已由当前 Docker v11 supersede；当前 descriptor进一步绑定 exact Docker log policy、capture schema与 artifact directory。历史 rollout仍要求冻结提交、Worker=0，并处置旧 `Prepared/Dispatched/Observed` command operation。本地 fake runner/fingerprint tests不替代 remote mTLS、daemon restart、真实 data-root drift与多 Worker故障注入。

### 2.29 Durable JSON retry-policy identity v3（2026-08-19）

- `SemanticKernelJsonClient` durable handler 从 `semantic-kernel-json/v2` 升级为 `semantic-kernel-json/v3`。构造时冻结 `MaxOperationDispatches = JsonRetryCount + 1`，并把该值写入 `OperationInputEnvelope`/`InputHash`。
- 已处于 `Rejected` 的 operation 在 Worker 重启后若遇到不同 retry policy，会在新的 authorization、route pin 和 provider request 前因 integrity drift fail closed，不能静默获得额外付费 dispatch。legacy 非 durable 路径保留原重试行为。
- 发布 v3 前必须冻结提交、Worker=0，并处置或隔离所有非终态 handler v2 LLM operation；本地 fake provider 回归不能替代真实 provider request/billing audit、429/5xx/断连和代理故障注入。

### 2.30 Terminal RunAttempt child-mutation seal（2026-08-19）

- generic `SqlServerActionJournalRepository` 的 9 类 child prepare/transition/event SQL 已集中成可枚举合同；每条都沿真实 entity→RunAttempt→Job 归属链，在同一 `UPDLOCK/HOLDLOCK` 边界验证 `r.Status=@Running`、JobId、lease owner、fencing token 和数据库时间 lease。
- 两个 by-ID 查询不再使用与实体无关的 `leaseJob ON leaseJob.JobId=@JobId`。父 RunAttempt 一旦进入 `Succeeded/Failed/ManualRecovery/Cancelled`，即使新 Worker 拿到合法更高 fence，也不能重开历史 child operation 或追加矛盾 event。
- 不依赖 SQL 的静态合同测试锁定 9 条命令、参数绑定与归属链；真实 SQL 终态矩阵测试已写入但当前环境因无 SQL Server 跳过。锁竞争、执行计划、`KILL SPID`、lease takeover 和多 Worker 仍是生产 Gate。

### 2.31 Ephemeral Docker cleanup failure propagation（2026-08-19）

- 非 durable Docker timeout/cancel/error 的 ephemeral cleanup 不再丢弃 `RunDockerMaintenanceAsync` 结果。Fresh admission 拒绝、`docker rm --force` 非零退出、timeout 或 cancellation 会传播给 `ProcessRunner`，记录 `cleanup-failed|cleanup-timeout` 并附加低敏残留资源诊断，而不是误报 `cleanup-completed`。
- 原始 command 的 timeout/cancel 状态不会被 cleanup 覆盖；异常 payload 不进入 result/metric。admission 拒绝时 runner invocation 保持为 0。
- 该修复只纠正 callback/telemetry 和 fail-closed 语义，不能证明 remote container 已停止。remote mTLS daemon、断连、daemon restart、孤儿容器和 workspace 并发写仍需真实故障注入与外部回收策略。


### 2.32 Agent startup validation 与 command settlement identity v3/v7（2026-08-19）

- `AgentOptions.ValidateProductionRanges()` 现在在 `AddCodingAgent` 注册任何服务前覆盖全部数值型 Agent resource limit，并验证 `WorkspaceRoot`。反射回归逐项把每个 numeric property 设为负值，确保后续新增字段若忘记接入验证会使测试失败；只有具有明确关闭语义的 build-fix、planner file listing 和 semantic collection caps 允许为 `0`。
- 对运行时原本会 `Math.Max`/clamp 的配置改为启动期 fail closed：Reviewer fan-out 必须 `1..4`，repeated patch threshold 至少 `2`，conversation message 至少 `200`，Developer observation/prompt 至少 `1000/4000`。这避免操作员看到的配置与实际执行 policy 不一致。
- `Agent:CommandTimeoutSeconds` 限制为 `1..3600`；`Agent:MaxCommandOutputLength` 限制为每流 `1..150000`。150000 由 stdout/stderr 两流在最坏 JSON escaping 下仍给 2000000-character durable receipt 留出 metadata headroom 推导，不是任意 UI 截断值。
- Host descriptor 当前为 `command-execution-environment/host/v5`，Docker descriptor 当前为 `command-execution-environment/docker/v11`；二者都绑定 `EffectiveTimeoutTicks` 与 `MaxOutputCharactersPerStream`，Host v5 还绑定 `ClearInheritedEnvironment` 与 working-directory identity，Docker v11 还绑定 stable instance、daemon pin hash、exact log policy、`codingagent-command-capture/v1`、`/run/codingagent-result/artifact`，以及 explicit-mTLS profile mode、Docker executable logical name/path/content/length identity 与 endpoint/CA/client-cert/client-key/config-directory digest 与 TLS/clear-environment flags。所有 Docker CLI 调用使用显式全局参数和空进程环境；Docker executable identity 验证 logical name、canonical path SHA-256、content SHA-256 与 byte length，但不证明 publisher/signature/supply-chain provenance；endpoint/certificate/config path digest 只绑定配置值或路径，不证明证书内容、client certificate SAN、CA provenance 或远端 daemon certificate provenance，`DockerExpectedDaemonId` 也不是 mTLS peer identity。target schema `6`/`command-target-environment/v6` 将 Docker client-profile tuple 与 required Host executable identities 纳入 signed deployment target；Docker v7 + durable schema `4` + target v2、Docker v8 + durable schema `5` + target v3 只保留 terminal historical/read-only。`git-hardened/v1` 在普通进程与 Git custody guard 两条路径都先清空 Worker 继承环境，再应用 exact reviewed dictionary；Host v3/v4 仅为 terminal historical/read-only。显式 timeout 只绑定显式 effective value；默认 timeout 仅在 command 未指定 timeout 时进入 identity。
- fingerprint provider、`ProcessRunner` 和 `DeveloperToolExecutor` 构造时冻结 settlement policy。真实 DI 回归使用两个不同默认 timeout 的完整 `AddCodingAgent` provider 对同一 logical command 重放，确认在 journal/dispatch 前产生 determinism conflict，证明 Microsoft DI 选择携带 `AgentOptions` 的四参数 `DurableCommandExecutor` 构造函数。
- 这些模式与 LangGraph/Temporal的 durable execution原则一致：任何会改变 side-effect deadline、可观察结果或 receipt的 policy都必须在副作用前冻结并版本化。发布 host v3/Docker v11/lifecycle v5/capture v1，或修改 image、timeout/output、network/resource/log/capture policy前必须 freeze admission、drain Worker=0并处置旧未终态 operation。
- 该阶段本地 Gate 曾为 Release build 0 warning/error、Unit `791/0/0`、Integration `429/0/123 skipped`；后续 Docker canonical-config 与 bounded aggregation 增量见 2.33。任何本地结果都不替代真实 SQL、remote Docker mTLS、Kubernetes、provider 计费审计或 GHCR/OIDC 验收。

### 2.33 Canonical Docker configuration 与多项目测试输出有界化（2026-08-19）

- `AgentExecutionOptions` 新增共享 canonical 校验：Docker image 只要包含 `@` 就必须是唯一的 `@sha256:` 加恰好 64 个小写 hex；PullPolicy 只接受 exact lowercase `never|missing|always`。startup、`AddCodingAgent`、readiness、fingerprint 和 Docker backend 使用同一合同，`Never`/`NEVER` 与 malformed digest 均在物理 runner 调用前 fail closed。
- Production Worker 仍额外要求 digest-pinned image、`PullPolicy=never` 与 read-only rootfs。纯 API role 不拥有 Docker execution，不因 Production overlay 中空 Worker image/instance 配置被错误阻断，也不注册 daemon readiness 或 Worker admission gate。
- `DotnetTool` 多测试项目执行改为增量 `TestResultAccumulator`；stdout/stderr 分别进入构造时冻结容量的 `BoundedTextBuffer`，不再保留 `List<CommandResult>` 后 `string.Join`。多项目聚合、mutable options 变更和零测试 synthetic diagnostic 均有上界测试。
- fail-closed 回归覆盖 startup/health、fingerprint 与 backend；后两者明确断言 non-canonical PullPolicy 或 malformed digest 不进入物理 runner。
- 2026-08-22 该阶段本地 Gate：format verify 与 Release warnings-as-errors build `0 warning / 0 error`；Unit `1162 passed / 0 failed / 0 skipped`；Integration `543 passed / 0 failed / 193 skipped`；255 个 Python validator/mutation tests 全部通过；cleanup custody integrity 定点 `55 passed / 0 failed`。`193 skipped` 仍对应缺少真实 SQL Server/real Docker 等外部依赖，不能作为生产验收通过。本轮 Worker manifest 输入删除了被动 `preStop` 并加入 `ShutdownFinalizationReserveSeconds=30`，Python 静态 Kubernetes contract 通过，rendered/validation input 与 SHA-256 证据已同步；但本机没有 `bash`，因此没有执行 `validate_kubernetes_manifests.sh` 与 `lint_shell_scripts.sh`，不能宣称当前输入已完成 kustomize/kubeconform/kube-linter 或 ShellCheck 全 Gate。

### 2.34 当前生产资源与 receipt 硬边界（2026-08-19）

- Docker environment descriptor 为 `command-execution-environment/docker/v11`，container/result-volume lifecycle contract 为 `command-execution/docker/v5`，capture schema 为 `codingagent-command-capture/v1`。Docker v11/target-v6 绑定 explicit-mTLS client profile、Docker executable logical name、canonical path SHA-256、content SHA-256 与 byte length，endpoint、CA/client-cert/client-key 路径和固定 CLI config directory 的 digest 与 TLS/clear-environment flags；每次 Docker 调用使用显式全局参数和空进程环境。Docker executable identity 验证 logical name、canonical path SHA-256、content SHA-256 与 byte length，但不证明 publisher/signature/supply-chain provenance；endpoint/certificate/config path digest 只绑定配置值或路径，不证明证书内容、client certificate SAN、CA provenance 或远端 daemon certificate provenance，client private-key 内容不得做摘要；`DockerExpectedDaemonId` 不是 mTLS peer identity。Production application image 与 sandbox image 必须分别构建、扫描、签名和 digest pin；`AgentExecution__DockerImage` 只能指向 sandbox image。daemon logs 仅为有界运维诊断，永远不是 authoritative receipt。
- Exited/dead takeover在 verified result-volume artifact完整时恢复 Completed logical result；非零 workload exit保留为 verified Failed result。capture supervisor failure保持 `Status=Unavailable`、`ErrorCode=capture-supervisor-*`、`Result=null`并进入人工恢复；artifact缺失/篡改/reader failure、container/result-volume identity drift与 NotFound同样 fail closed，禁止从 `docker logs`补造 receipt。
- 命令参数硬上限为 `256` 个、单参数 `4,096` characters、原始合计 `16,384` characters、格式化文本 `17,151` characters；`ProcessRunner` 每流读取硬上限为 retained cap 的 `8` 倍，越界 outcome 为 `output-read-limit-exceeded`。
- Prompt 并发 envelope 要求 Developer 与 Reviewer fan-out product 各不超过 `32`，effective holders × effective maximum prompt 不超过 `64,000,000` characters，并通过进程级 weighted FIFO gate 执行。
- SQL Conversation 默认 UTF-8 byte limits 为 `2M/8M/32M`，可配置硬上限为 `8M/32M/64M`；读取必须 `DATALENGTH(Payload)` 在前、`SequentialAccess | SingleResult`，并在 `GetString` 前检查单项与 batch cap。

### 2.35 Ubuntu Snapshot 与生产 Shell 质量门禁（2026-08-21）

- application/sandbox Dockerfile 固定 Ubuntu Snapshot `20260819T000000Z`、digest-pinned base image 原始 `ubuntu.sources` SHA-256，以及 `ca-certificates`、`git`、`util-linux` 精确版本；安装器只启用 `noble`、`noble-updates`、`noble-security` 的 `main`，保留 archive signing、date 与 `Valid-Until` 检查。
- 安装后镜像写入 `coding-agent-ubuntu-package-manifest/v1`，包含 snapshot/source/source hash/signing policy、精确 requested packages 与排序后的完整 dpkg inventory；release publish 在 registry identity 通过后、Trivy 前，从 app/sandbox exact pushed digest 提取并分别校验该 manifest。reproducibility evidence 已升级到 v2，published-subject evidence 已升级到 v4。
- `.gitattributes` 强制 `*.sh` 使用 LF；`tools/ci/lint_shell_scripts.sh` 固定 ShellCheck `0.11.0` Linux x86_64 archive SHA-256，强制 HTTPS/TLS、checksum verify、CR-byte rejection、`bash -n` 和 warning 级 ShellCheck。production/release quality job 均在 snapshot contract 前运行它，静态合同和 mutation tests 拒绝 checksum、EOL、workflow gate 漂移。
- 本地 ShellCheck 首次发现 installer 尾部 literal CR，已转换为 LF-only；2026-08-21 的 Windows ShellCheck 与 Git Bash syntax 验证已通过。由于本机没有 Linux container runtime，checksum-pinned Linux bootstrap、真实 snapshot APT 网络安装和镜像内 manifest 提取仍须由 GitHub Ubuntu runner/GHCR Gate 验收，不能由本地扫描替代。

### 2.36 Kubernetes 固定 schema、安全身份与静态 admission contract（2026-08-21）

- OpenAI Codex 当前权限模型把 filesystem writable roots、network access 与 sandbox enforcement 分开表达；OpenHands Cloud 的 Helm values 也建议把不受信 sandbox workload 放进独立 namespace，并配置 non-root security context。这里不照搬其控制面，而是采用同一生产原则：执行身份、可写面和网络面必须显式、可审计、默认拒绝。
- API、Worker、migration 从共享 `coding-agent` ServiceAccount 拆分为三个禁止自动 token 的身份；Namespace Restricted Pod Security 的 `enforce/audit/warn` 版本固定到 `v1.36`。静态合同拒绝 role secret 交叉、共享 ServiceAccount、`latest` enforcement、mutable image、writable rootfs、privilege/host namespace/hostPath、API Docker/公网模型 egress 和 Worker 私网排除缺失。
- `validate_kubernetes_manifests.sh`/`.ps1` SHA-256 固定 Kustomize `5.8.1`、kubeconform `0.8.0`、kube-linter `0.8.3`；十三个 Kubernetes `1.36.0` strict schema 从 `kubernetes-json-schema` commit `c8f4e61c63bc529749125ac566bccc6986e08d45` vendoring 到仓库，manifest SHA-256 固定为 `550b7bae217330e93e0398fc9ca452b200d3aa906b69038ac005a55256e0eba2`。verifier 对 exact entry、README/license/schema identity、strict JSON/UTF-8、symlink/reparse 和 deterministic evidence fail closed；kubeconform 只使用本地 `{{.ResourceKind}}{{.KindSuffix}}.json`，repository contract 拒绝远程 schema fallback。production/release 均在 ShellCheck 后运行 render、strict schema、显式 security lint，并上传 `artifacts/kubernetes/`。仓库同时固定两个 cluster-scoped、`globalDefault: false`、`preemptionPolicy: Never` 的 PriorityClass，分别供 API（`100000`）与 Worker（`90000`）精确引用，避免优先级提升演变为跨工作负载抢占。
- 2026-08-24 完整 Windows Kubernetes Gate已通过：root-only render、repository contract、九文件 schema bundle verifier、strict kubeconform `22 valid / 0 invalid / 0 errors / 0 skipped` 与 security lint全部成功；vendored schema 消除了远程 GitHub schema availability 对该阶段的依赖。local JSON Schema validation仍不等于 API Server defaulting/admission；目标 apiserver server-side dry-run、Pod Security/Admission webhook、CNI/Secret Store/RWX和真实 rollout仍是独立发布条件，因此不能宣称 Kubernetes已生产通过。

### 2.36.1 GitHub Actions artifact lifecycle与同类Agent证据边界（2026-08-24）

- GitHub官方`actions/upload-artifact`自v4起把同名artifact写入改为immutable对象；hidden files默认不上传，并输出上传归档的SHA-256。2026-08-24复核时最新release为v7.0.1，仓库已把所有upload step从v4.6.2完整SHA升级到v7.0.1 commit `043fb46d1a93c77aae656e7c1c64a875d1fc6a0a`。workflow使用GitHub-hosted`ubuntu-24.04`，满足v7的Node 24执行环境；未来若迁移到self-hosted runner，必须先验证runner版本与网络端点。
- GitHub对self-hosted runner的安全文档明确指出其环境可能被不受信workflow持久化破坏；即使当前job使用hosted runner，也不能把workspace天然干净当成artifact custody证明。因此每次Gate先由`prepare`核对physical parent/directory并只删除reviewed stale layout，任何symlink/reparse、hardlink、未知entry或临时publication都fail closed。
- OpenHands生态把events/run history作为Agent运行观察面，SWE-agent把trajectory作为调试与复现实验的重要输出；这些做法说明失败路径也需要保留证据。但“有日志/trajectory”不自动证明证据属于当前attempt、已经terminal或上传前未被替换。本项目在此基础上增加`coding-agent-kubernetes-gate-artifacts/v1`：attempt绑定`run_id/run_attempt/job`，状态固定`running|failed|passed`，terminal状态逐文件绑定length/SHA-256，失败可以保留安全partial evidence，running/stale/unbound/unsafe evidence不得上传。
- GitHub的artifact digest绑定的是上传归档，不是仓库内各文件的语义清单；它也不证明Kubernetes目标环境。因此workflow必须先在独立`if: always()` finalizer中把running转成`workflow-finalization` failed并执行本地verify，再以step outcome gate upload。manifest evidence green仍不能替代kind API Server、目标集群admission/CNI/CSI/RWX/rollout、release OIDC/provenance或真实故障注入。
- 同一合同现已独立扩展到kind cluster admission：`coding-agent-kubernetes-cluster-admission-artifacts/v1`把 `run_id/run_attempt/job-cluster-admission`、terminal state、完整reviewed顶层集合、递归`kind-logs/`、逐文件length/SHA-256和cleanup evidence绑定在一起。`admission-evidence.json`升级为`coding-agent-kubernetes-cluster-admission/v3`；Gate主体成功但cluster/temp cleanup失败仍生成failed evidence。OpenHands run history与SWE-agent/SWE-ReX trajectory/deployment说明失败执行需要可调查输出，但这些项目的日志语义本身不能替代本项目的attempt、terminal与内容稳定性证明。

参考：Codex permissions/sandbox protocol <https://github.com/openai/codex/blob/main/codex-rs/app-server-protocol/src/protocol/v2/permissions.rs>；OpenHands Cloud Helm sandbox namespace/security context <https://github.com/OpenHands/OpenHands-Cloud/blob/main/charts/openhands/values.yaml>；OpenHands automation/run history <https://github.com/OpenHands/automation>；SWE-agent <https://github.com/SWE-agent/SWE-agent>；GitHub upload-artifact <https://github.com/actions/upload-artifact>；GitHub self-hosted runner security <https://docs.github.com/en/actions/reference/runners/self-hosted-runners>；Kubernetes Pod Security Standards <https://kubernetes.io/docs/concepts/security/pod-security-standards/>。

### 2.37 版本化固定任务 Evaluation Gate（2026-08-21；2026-08-24 fixture 强化；2026-08-27 suite/Job 稳定读取强化）

- `CodingAgent.Evaluation gate` 现使用 `coding-agent-evaluation-suite/v1`、`coding-agent-evaluation-fixture-registry/v1`、domain-separated `coding-agent-evaluation-fixture-set/v1` 与 `coding-agent-evaluation-evidence/v2`。Suite 冻结 exact `requestTask`/SHA-256、suite/task/version、fixture-set commitment 和成功率、验证率、P95、LLM、Review、BuildFix、fallback 阈值；registry 逐文件绑定 strictly sorted canonical path、kind、length 和 SHA-256；evidence publisher 要求 attempt-unique canonical non-link parent，以 `CreateNew`/durable flush/no-replace/stable reread 实现 never-overwrite，已有或竞态目标不被替换。
- 输入不再允许事后挑选：每个 task 必须恰好一个 Job；missing、unknown、duplicate、额外 Job、非终态、缺 result/timestamp、terminal status 漂移、负计数、SourceIdentity 未绑定 `suite/version/task/fixture` 均 fail closed。Registry 还必须与 suite id/version/digest 一致，并通过 strict UTF-8/LF/no-BOM、no-NUL、no duplicate/unknown JSON property、数量/容量和 aggregate commitment 检查。
- Windows/Linux fixture verifier 对 registry 和 fixture files 使用 no-follow native handle、canonical handle path、hardlink count、native identity/version、稳定双读、最终内容 pass 与末尾 exact-set 复查；拒绝 hidden、symlink/reparse、special file、未知/缺失文件、长度/SHA-256 漂移和验证期间新增/替换。macOS 当前明确 fail closed；Linux `statx` 分支尚未在本机执行，必须进入受保护 Linux CI。
- Fixture verifier 在 registry 读取前固定 canonical non-link 的 Fixture-root native identity，并在 registry、递归枚举、逐文件稳定读、最终复读和终末枚举前后重新检查；root rename/replacement 即使保留同名同 bytes 文件也 fail closed。Reviewed suite 与 Job artifact loader 现复用 fixture verifier 的 Windows/Linux native no-follow reader，拒绝 hardlink，并对 identity、length、version metadata 与 SHA-256 做稳定双读。Job root 在首次枚举前固定 canonical non-link 的 Job-root native identity，并在枚举、每文件稳定读、最终复读和终末枚举前后重新检查；目录被 rename/replaced 时即使文件名与 bytes 相同也 fail closed。Job loader 在全部文件首轮验证后重新枚举 exact set、逐文件最终读取并再次枚举；suite 在 fixture/Job 完成后最终重读。它继续拒绝 symlink/reparse、目录/非 JSON/临时文件、非 canonical `<jobId:N>.json`、文件大小/总量超限、未知 snapshot root 属性和任意层级 duplicate JSON property。Evidence v2 提交 suite、registry raw bytes、verified fixture set 与完整 Job set commitment，以及 registry id/version、fixture file/byte count；不复制 Prompt、ProjectPath、SourceIdentity、fixture 内容、patch、事件或命令输出。
- CLI 强制 `--jobs/--suite/--fixture-root/--fixture-registry/--output`、拒绝重复 option，并要求 suite/registry 位于 fixture root 外、Job/fixture roots 不重叠、evidence 不覆盖输入。退出码固定为 `0` pass、`2` usage、`3` invalid/cherry-picked input、`4` threshold regression、`5` read/write/platform/runtime failure；`2/3/4/5` 都必须阻断发布。旧 summary 模式保留兼容，但明确不是生产 Gate。
- 这一增量参考 OpenHands automation 的 run history/events、SWE-agent/SWE-ReX 的隔离 deployment/trajectory、SWE-bench 固定实例和 OpenAI Evals 的版本化定义；没有把这些项目的 dataset/trajectory 语义冒充本项目 provenance。Registry/evidence/`SourceIdentity` 都不是签名、OIDC、in-toto/SLSA provenance，也不能单独证明 Agent 真正使用了这些 bytes。真实受信 fixture publisher、只读 mount、固定模型/provider runner、runner/workload identity、批准 baseline 与故障注入尚未完成，不得把手工 registry/Job JSON 当作质量证据。
### 2.38 Signal-anchored Worker shutdown coordinator（2026-08-22）

- 复核 .NET runtime `Host.cs` 后确认：`ApplicationStopping` 在任何 hosted service 的 `StopAsync` 前触发，因此它必须是进程级 shutdown 线性化点，不能把 `AgentJobManager.StopAsync` 被调用的时刻当作新 T0。真实 Generic Host 逆序停止测试已覆盖“后注册服务先阻塞、manager 尚未进入 `StopAsync`”的顺序，claim admission 仍立即关闭且 signal-based deadline 正常推进。
- Worker 现在有三个独立 cancellation domain：claim I/O / execution admission、admitted execution、finalization hard deadline。Combined inline decision 也计入 active-execution barrier。忽略 cancellation 的 late SQL claim 在副作用前由第二道 gate 释放；drain deadline 后取消 execution，reserve 结束后停止无限等待并依靠 lease expiry + fencing takeover。
- 并发和 caller-cancelled `StopAsync` 只 join 唯一 coordinator；caller token 只取消自己的 wait，不会 disarm 或重置进程预算。admission flag 使用 volatile publication，`worker.draining` 激活和 deadline arm 与 admission close 共用同一线性化锁，防止 concurrent `ApplicationStopping`/`StopAsync` 让已完成 coordinator 的 timer 被事后重新武装，或把 draining gauge 在清理后迟到置 1。故障注入回归在 deadline scheduling 同步失败路径阻塞 cancellation callback，证明 contender 无法提前越过临界区。API-only manager 的 `Dispose` 直接走基础生命周期，不进入 Worker admission、deadline 或 draining 指标状态。`Dispose` 只在 Worker coordinator 活跃时取消 deadline token 释放等待，完成后的 timer 仅 disarm，避免伪造 deadline expiry；延迟 coordinator fault 有独立 observer，避免 caller 已离开时形成 unobserved task。
- 生产默认 `ShutdownDrainSeconds=120`、`ShutdownFinalizationReserveSeconds=30`，`HostOptions.ShutdownTimeout >= 150s`，Kubernetes `terminationGracePeriodSeconds=180`，且 Worker 不配置被动 `preStop`。hard deadline 回归证明：不合作旧执行恢复后，其 stale fenced write 不能覆盖 replacement Worker 的成功结果。
- 当前证据仍是 in-memory durable store、进程内 Generic Host 与静态 Kubernetes contract。真实 SQL transaction、kubelet TERM/KILL、CNI/sidecar/webhook、OTLP exporter、节点驱逐和 lease expiry timing 尚未验收，不能把本节写成“已生产验证”。

### 2.39 Developer cleanup claim transition fault containment（2026-08-22）

- pending→processing claim 不再把权限错误升级为整轮 reaper 失败：`FileNotFoundException`/source-missing race 使用固定低基数 `claim-race`；source 仍存在的 `IOException`/`UnauthorizedAccessException` 使用 `claim-move-failed` 并保留 pending custody。
- processing→settling ownership move 与 recovery mtime refresh 已拆成两个状态转换。move 失败且 source 仍存在时使用 `settlement-move-failed` 并保留 processing custody；move 成功后 timestamp refresh 失败使用 `settlement-timestamp-refresh-failed`，继续 owned settlement，不把已 fenced claim 误报为 takeover。
- 三个故障注入回归覆盖 pending claim ACL denial、workspace 已删除后的 settlement move denial，以及 settlement timestamp denial。该改进只提供单记录故障隔离和状态/指标诚实性；真实 RWX rename/mtime coherence、ACL 漂移、多 Worker、SIGKILL 仍必须在目标存储上验收。

### 2.40 Developer cleanup stale recovery fault containment（2026-08-22）

- stale processing/settling claim 的 last-write timestamp 无法读取时，不再中断 sweep 或把权限故障误分类为 corrupt；固定低基数 `stale-recovery-metadata-failed` 保留 active custody。
- stale claim move/delete 的 source-missing race 使用 `stale-claim-race`；source 仍存在的 IO/ACL 阻断使用 `stale-claim-transition-failed`。stale prepared 删除失败使用 `stale-prepared-delete-failed`，artifact 留待后续 sweep。
- 三个故障注入回归证明单条 mtime read denial、recovery move denial 与 prepared delete denial 不再阻塞其他 cleanup 阶段。该证明仍来自本地 filesystem/fake injection，不替代真实 RWX、多 Worker、权限漂移、断连和原子 rename/mtime coherence 验收。

### 2.41 Developer cleanup record-read 与 settlement publish fault containment（2026-08-22）

- pending record 与 stale canonical destination 的 source-missing race 分别使用固定低基数 `pending-record-read-race` / `stale-destination-read-race`；IO/ACL denial 使用 `pending-record-read-failed` / `stale-destination-read-failed` 并保留 active custody，一个不可读记录不再终止 sweep。
- processing owner 写出 fsync prepared record 并进入 fenced settling 后，publish 的 `UnauthorizedAccessException` 使用 `settlement-publish-failed` 保留 settling claim。`IOException` 被视为 outcome unknown：只有重新读取 canonical destination、验证 filename/orphan identity 和同一或更新 custody lineage 后，才按幂等成功继续；destination 缺失、不可读、invalid 或 conflicting 时保留 owned settling claim，禁止删除未知 ownership 的证据。
- 新增 pending record read denial、settlement publish denial、publish-after-move outcome unknown 与 destination read denial 回归。该合同只封闭本地 record/publish 异常边界，不把两个 filesystem rename/write 宣称为事务或 exactly-once。

### 2.42 Developer cleanup bounded administrative scan cursors（2026-08-22）

- stale processing、stale settling、stale `.prepared` 与 untracked quarantine reconciliation 分别增加 `processing-scan.cursor`、`settling-scan.cursor`、`prepared-scan.cursor`、`quarantine-scan.cursor`；每类每轮只选择 `ReaperBatchSize × 4` 个 filename-ordered 候选，并把 cursor 原子持久化，进程重启后继续 round-robin。administrative cursor 读写故障分别记录固定低基数 `administrative-scan-cursor-read-failed` / `administrative-scan-cursor-write-failed`，不参与 custody identity 或删除授权。
- 候选选择使用 cursor 后与 wrap-around 两个 O(batch) `SortedSet<string>`，避免在内存中 materialize/sort 全目录。回归证明 `ReaperBatchSize=1` 时 stale corrupt prefix 和 invalid quarantine prefix 跨新 SUT/restart 不会永久饿死后续合法 artifact，并锁定 administrative stale scan 最多读取四条 record。
- 当前算法仍完整枚举目录来选择有界窗口，因此 record 读取与候选内存是 O(batch)，目录枚举 CPU 仍是 O(n)。真实超大 RWX backlog 必须测量 probe/reaper latency；后续若容量证据需要，应迁移到 prefix-sharded custody 或有索引 durable queue，不能把这一轮写成规模问题已彻底解决。

### 2.43 Developer quarantine reconciliation fault containment（2026-08-22）

- untracked quarantine registration 现在按目录捕获 `IOException` 与 `UnauthorizedAccessException`。故障目录保留不删，记录固定低基数 `quarantine-reconcile-failed`，同轮继续处理后续 quarantine；不会因为一个 ACL/IO 异常让全部未登记物理 workspace 永久停止进入 custody。
- 回归证明第一个 quarantine 登记拒绝时，该目录和内容保持，第二个合法 quarantine 仍完成登记、claim 与删除。该轮本地 cleanup 定点为 `52 passed / 0 failed`，Unit 为 `1159 passed / 0 failed / 0 skipped`；真实 RWX ACL 漂移、跨节点 rename/mtime coherence、多 Worker 竞争和 Pod kill 仍未验收。

### 2.44 Developer cleanup scan enumeration fault containment（2026-08-22）

- pending、processing、settling、prepared 与 quarantine scan 的 enumerable factory 和 lazy iterator advancement 都处于同一 root-scoped fault boundary。`IOException`/`UnauthorizedAccessException` 不再让一个 custody root 中断其他 root；pending 使用 `pending-scan-enumeration-failed`，其余 administrative roots 使用 `administrative-scan-enumeration-failed`。
- 故障 root 本轮返回空窗口，已部分枚举的候选全部丢弃，cursor 不推进；因此不会把不完整目录视图变成处理或删除授权。没有启用 `IgnoreInaccessible`，因为 custody 无法证明可见时必须保留并使 readiness/告警继续失败。cancellation 与未知异常仍传播。
- 三个 lazy iterator 故障注入回归分别覆盖 processing、quarantine 与 pending，并证明其他独立 root 继续、pending 部分窗口不被处理。该轮本地 cleanup 定点为 `55 passed / 0 failed`，Unit 为 `1162 passed / 0 failed / 0 skipped`；真实 RWX ACL 漂移、跨节点 enumeration/rename/mtime coherence、多 Worker 与 Pod kill 仍未验收。

### 2.45 Developer cleanup attempt/settlement 时间语义（2026-08-22）

- 旧 reaper 在整个 sweep 只读取一次 wall clock，后续所有 record 的 due 判断、claim timestamp、orphan age 与 retry backoff 都复用该值。长 delete 会让后续 record 使用陈旧 due 时间，并让失败 record 的 backoff 从实际操作开始前计算；删除耗时超过 backoff 时，重新发布的 pending record 已经到期，可在下一 sweep 立即 hot retry。
- 现在每条 record 在读取后取得 fresh `attemptStartedAt` 判断 due，并用它记录 claim；删除和 heartbeat 停止后取得不早于 attempt start 的 `settledAt`。retry/exhaustion 的 age、`LastAttemptAt`、`UpdatedAt` 和 `NextAttemptAt` 均从 settlement 计算，取消 republish 也只刷新 settlement `UpdatedAt` 而不增加 attempt。
- 该语义参考 Kubernetes 官方 [`client-go` rate-limiting workqueue](https://github.com/kubernetes/client-go/blob/master/util/workqueue/rate_limiting_queue.go)：controller 在 handler 返回错误后才调用 `AddRateLimited`，延迟从完成本次处理后进入 requeue 时开始。这里仍保留 filesystem durable custody、absolute `DateTimeOffset` 与 fail-closed fencing，没有把进程内 workqueue 直接当成跨节点 exactly-once 队列。
- 新增四条回归：长失败操作后的 `LastAttemptAt/UpdatedAt/NextAttemptAt` 精确绑定 settlement 且 backoff 到期前不得重试；batch 第二条在第一条长操作期间变为 due 时同轮可 claim；invalid-custody settlement 使用实际完成时间；attempt 内 wall clock 回拨时 settlement/backoff 不早于 attempt start。该轮 cleanup 定点 `59 passed / 0 failed`，Unit `1166 passed / 0 failed / 0 skipped`；单 attempt 回拨钳制不替代跨节点时钟、真实 RWX、多 Worker 或 Pod kill 验收。

### 2.46 Developer cleanup durable-record 不变量与计数饱和（2026-08-22）

- custody schema 现在把 immediate/reaper attempt 分别限制为 `0..10` / `0..1000`，并约束 failure code、claim owner 长度、`CreatedAt <= UpdatedAt`、`NextAttemptAt >= CreatedAt`、`LastAttemptAt/ClaimedAt` 位于 record timeline 内，以及 `ClaimOwner/ClaimedAt` 成对出现。任何违反项在 workspace path 解析和 delete 前作为 corrupt record fail closed。
- reaper attempt 在最大可持久化值使用饱和递增，持久化 `int.MaxValue` 等损坏计数不会再在 `checked(count + 1)` 处触发 `OverflowException` 并终止整个 sweep。故障注入证明损坏 record 不调用 delete、成功移到 exhausted corrupt custody，同时同轮后续合法 workspace 继续删除；最大合法 `1000` 失败后仍能形成 canonical exhausted record。
- 该做法参考 Kubernetes client-go 对 rate-limiter delay 的显式上界和 controller 侧 bounded retry policy，但 durable filesystem record 有独立 schema/fencing，不能把进程内 workqueue 的计数语义当成跨节点 exactly-once 证明。

### 2.47 Developer cleanup custody record 解析大小上限（2026-08-22）

- `ReadRecordAsync` 在 JSON 反序列化前拒绝空文件和超过 `16 KiB` 的 custody record，避免单个受损/恶意超大 record 造成无界字符串分配和 sweep 解析放大。超限 record 复用现有 corrupt move，workspace 保留不删；同轮后续合法 custody 继续处理。
- 该轮本地 Gate：cleanup 定点 `69 passed / 0 failed`；Unit `1176 passed / 0 failed / 0 skipped`；Integration `543 passed / 0 failed / 193 skipped`；Python validator/mutation `255 passed`；Release `0 warnings / 0 errors`；四项 production contract validators 通过。

### 2.48 Developer cleanup strict schema 与读写对称边界（2026-08-22）

- custody serializer 从宽松 Web reader 改为 .NET 10 `JsonSerializerDefaults.Strict`，仅额外固定 camel-case 输出与 `MaxDepth=4`。exact duplicate property、未知字段、仅大小写不同的 alias、宽松 number/null/required-member 语义均作为 corrupt record fail closed；这消除了“后出现字段覆盖前字段”或“新语义被旧 reader 静默忽略”的歧义。相应代价是 schema 扩展必须显式版本化并先 drain/migrate Worker，不能依赖 mixed-version 滚动时的 best-effort 解析。
- 读取改为固定 `16 KiB + 1 byte` 缓冲区循环到 EOF：无需先读取可能失败或在共享文件系统上变化的 `FileStream.Length`，第 `16 KiB + 1` 个 byte 即拒绝，反序列化只面对已捕获的有界 byte snapshot。写入端先 `SerializeToUtf8Bytes`，验证非空且不超过同一上限，再进入既有 write-through、flush-to-disk、temporary + atomic move，因此 reader/writer 不再有大小合同偏差。
- 新增 7 个回归实例：pending duplicate/unknown/case-alias 三类歧义；processing 与 settling oversized stale claim 的 corrupt move 成功路径；两类 root 的 corrupt move ACL 失败路径。所有路径都证明 corrupt workspace 不删除、stale claim 不 republish、合法 pending cleanup 继续；move 失败时 active custody 原位保留。
- 该模式参考 .NET runtime strict serializer 与 Kubernetes kubelet filestore 的“先序列化 bytes 再原子发布”；Kubernetes checkpoint manager 还会验证 checksum。本项目本轮没有引入 checksum/MAC，因此只能防解析歧义、大小放大和部分结构损坏，不能声称检测所有 bit rot 或抵抗能重写 PVC 的攻击者。
- 该阶段完整本地 Gate：cleanup 定点 `76 passed / 0 failed`；Unit `1183 passed / 0 failed / 0 skipped`；Integration `543 passed / 0 failed / 193 skipped`；Python validator/mutation `255 passed`；Release `0 warnings / 0 errors`；四项 production contract validators 通过。`193 skipped`、真实 RWX/多 Worker/Pod kill/NTP 漂移与无 `bash` 的完整 Kubernetes/ShellCheck Gate 仍是明确未完成边界。

### 2.49 Developer cleanup schema-v2 content integrity 与 corrupt-marker continuity（2026-08-22）

- cleanup custody 采用 schema `1`/`2` 双读、schema `2` 单写。v1 只在没有 checksum 时读取；新 record 与任何 retry/stale/settlement 重写都升级到 v2。v2 的 canonical lowercase SHA-256 覆盖固定顺序的 schema、orphan/path、timeline、attempt、failure 与 claim 字段，排除 checksum 自身，并用 `CryptographicOperations.FixedTimeEquals` 比较。
- 缺失/非 canonical/checksum drift、任一受覆盖字段 drift、携带 checksum 的 schema downgrade 和 future schema 都在 workspace delete、stale republish 或 settlement reconcile 前 fail closed。v1 owned claim 与等价 v2 destination 可在 publish-outcome-unknown 后幂等收敛；prepared-write 失败保留 owned processing/settling custody。
- stale corrupt claim 成功移到 exhausted 后，canonical corrupt filename 继续充当该 orphan 的 custody marker，阻止 untracked quarantine reconciliation 重新登记并删除 workspace；malformed/lookalike marker 不被接受。这一修复来自 checksum stale-claim 回归暴露的真实授权绕过，而不是单纯格式增强。
- 新的低基数 `coding_agent.developer_session_cleanup.custody_integrity{outcome}` 仅允许 `legacy-read`、`checksum-invalid`、`unsupported-schema`；health 同时报告 legacy/protected active counts。Kubernetes Worker Pod template 固定 custody schema annotation `"2"`，并继续使用 `Recreate`。
- 安全边界：SHA-256 是无密钥的 canonical semantic integrity check，不是 MAC/签名。能写 PVC 的攻击者可以重算 digest，legacy v1 窗口还允许 downgrade；因此本轮只能声称检测 bit rot/不同步修改并 fail closed，不能声称抵抗恶意共享卷写入。真实 RWX corruption、跨节点 rename/mtime、Pod kill、storage cache 与 v2→旧 Worker rollback drain 尚未验收。

### 2.50 Durable Job create/claim cache race（2026-08-22）

- 完整 Integration Gate 暴露了真实并发缺陷：durable store 已创建 Job row 后，Worker 能在 `TryCreateIdempotentAsync` 返回 submission continuation 前 claim Job 并先写 `_jobs`；旧代码把随后 `TryAdd=false` 错判为 GUID/JobId collision，向 API 抛出“无法创建唯一的后台任务标识”，尽管权威持久化和执行已经发生。
- 修复后 durable store 的 `Created` disposition 是 identity/uniqueness authority，进程 `_jobs` 只是不具备回滚权的 cache。durable create 允许 claim state 抢先占位；local/idempotent local queue 仍要求本 submission 成功插入。catch 只通过 exact `KeyValuePair<Guid, ManagedJob>` 删除自己插入的 state，避免删除 Worker 已替换的更新 fenced state。
- 确定性回归在 in-memory durable store 完成持久化后阻塞 create return，以 orchestrator started 作为 release gate，强制 claim/cache update 先于 submission continuation；测试证明 create 成功、Job 终态可读且 orchestrator 只调用一次。原随机暴露测试与新定点测试 `2/2` 通过。
- 该阶段本地 Gate：cleanup 定点 `91 passed / 0 failed`；Unit `1198 passed / 0 failed / 0 skipped`；Integration `544 passed / 0 failed / 193 skipped`；Python validator/mutation `256 passed`；Release `0 warnings / 0 errors`；四项 production contract validators 通过。`193 skipped`、真实 SQL/Docker/Kubernetes/RWX、多 Worker/Pod kill/NTP 漂移、GHCR/OIDC 与无 `bash` 的完整 Kubernetes/ShellCheck Gate 仍是明确未完成边界。

### 2.51 Cleanup schema-v2 回滚只读 preflight（2026-08-22）

- 新增独立、无第三方 package 的 `CodingAgent.DeveloperSessionCleanupPreflight`。它要求 absolute workspace root，不创建缺失目录，不解析或信任 custody payload；任何已知 active/quarantine/custody artifact、损坏或 future-schema JSON、未知管理文件/目录都按“存在即阻断”处理，避免旧 reader 在回滚窗口静默重新解释新状态。
- 授权扫描执行两遍顶层、有界枚举并等待稳定间隔，对 canonical descriptor 做 SHA-256 与 fixed-time compare。root/管理树 reparse、unsafe layout、ACL/IO、严格 UTF-8 cursor、safe-leaf/canonical pending filename、entry limit 和两遍漂移全部 fail closed；输出只包含固定 schema、计数、issue/failure code，不回显 workspace path、artifact/session/orphan identity 或异常正文。
- CLI exit `0/2/3/4` 分别表示 cleanup 状态稳定清空、usage error、已知 blocker、扫描不完整/不稳定。exit `0` 不是整体 rollback approval；它必须位于 freeze submission、Worker/reaper 全 drain 之后，并与 SQL/Replay/signed-route/image 等独立 Gate 共同使用。
- production image 已携带该工具；production CI 对发布目录与 exact production image 内 DLL 分别执行 `--help` smoke，并上传证据。手工 Kubernetes Job 使用 exact digest 零值 placeholder、只读 PVC、安全上下文、`backoffLimit: 0`，且故意不进入 base kustomization；通用 Kubernetes 静态安全扫描由 `glob` 扩展为递归 `rglob`，不会漏掉 `operations/` 下的清单。
- 新 validator 及 13 个 mutation tests 锁定双遍/只读/脱敏、Docker/CI packaging、digest-only Job、只读 PVC、非 base deployment 与 Linux/Windows schema/lint 输入；scanner/CLI 定点 `46 passed / 0 failed`。
- 本轮完整本地 Gate：Unit `1244 passed / 0 failed / 0 skipped`；Integration `544 passed / 0 failed / 193 skipped`；Python validator/mutation `270 passed`；Release `0 warnings / 0 errors`；Replay、cleanup rollback、release pushed-digest、Kubernetes security/deployment 与 immutable Ubuntu snapshot 五项 production contract validators 通过。`193 skipped`、真实 SQL/Docker/Kubernetes/RWX、多 Worker/Pod kill、GHCR/OIDC 与无 `bash` 的完整 Kubernetes/ShellCheck Gate 仍未完成，因此不能宣称“完全生产就绪”。

### 2.52 Worker command capability 与 Git environment profile（2026-08-22）

- `AgentSecurityOptions.AllowedExecutables` 默认改为空列表，避免 .NET `ConfigurationBinder` 向预初始化 List 追加配置后生成大小写不敏感重复项。应用/test host 必须显式提供 executable；缺失配置 fail closed。
- `CommandCapabilities` 是 runtime authorization source；coarse executable list、capability、verb、backend isolation、workspace/argument containment、environment profile 必须全部通过后才 dispatch。Production Worker exact pin `dotnet/git`，dotnet `RequireIsolation=true`，Git `RequireWorkspaceContainment=true`。
- 原 `AllowEnvironmentVariables=true` 已删除，替换为 reviewed profile `none` 与 `git-hardened/v1`。Git profile 固定 HOME/XDG/global config/attributes/hooks、清空 repository/config/trace override、限制 canonical 私有 index path，并只允许固定 commit identity；额外变量、值漂移、profile 文件污染、symlink/reparse traversal 均 fail closed。进一步 hardening 后，root 只允许 exact 固定条目、HOME/hooks 必须为空、index 目录只允许 canonical `.index`/`.index.lock` regular artifact；Unix 目录/固定文件在每次 dispatch 分别重验 exact `0700/0600`，Windows 对 profile 目录/固定文件重验创建身份 owner 与仅含该身份、SYSTEM、Administrators FullControl 的 protected DACL，并通过已打开句柄重验本次选中的现存 index artifact。其他 canonical index 的全目录扫描只验证名称、containment 与 regular/non-reparse 形状，使并发 Git 原子 rename/delete 不会造成无关命令拒绝。
- Windows containment 先 exact 比较 filesystem root/volume，再计算 relative path，修复不同 drive 可能被错误接受的边界。
- Kubernetes validator exact 校验 Worker executable/capability、verb、isolation、workspace、environment profile 与 required deny set；45 个 contract/mutation tests 覆盖关闭 dotnet isolation、新增 publish、删除 Git deny、关闭 containment、未知 profile、新增 Python capability/executable 等 drift。
- 官方对照只借鉴模式：Codex 的 sandbox/approval 正交；OpenHands 的 risk/confirmation 分层与 analyzer error -> HIGH；Gemini CLI 的 priority rule、headless ask -> deny 与 checker failure -> deny。未声称本项目等价实现三者的完整 policy engine。
- 正常进程退出现在只在 profile 结构与权限重验通过后 best-effort 非递归删除 root，避免对已污染树执行不受控删除；本地 Windows profile/选中-index ACL 漂移、并发 canonical index turnover 与进程退出无残留回归已通过，Linux mode/reparse 回归由 Ubuntu CI 执行。

### 2.53 Git profile 崩溃残留启动 reaper（2026-08-22）

- 当前版本把 namespace 固定为私有 `$TMPDIR/coding-agent-v3/git-environment`，namespace、parent 与 process root 均执行 exact Unix `0700` 或 Windows owner/protected-DACL 校验。process root 名称绑定 canonical PID、16 位 lowercase process-start UTC ticks 和 32 位 lowercase GUID，避免仅按 PID 清理时误删 PID-reuse 后的新进程 root。
- 启动时最多枚举 256 个 canonical root；PID/start-time exact 的 live root 保留，PID 不存在或 start-time 不同才视为 stale，process metadata 因权限/平台不可读则归类 unknown 并保留。只接受审核过的完整结构或创建中断的已知子集；unexpected entry、非空固定文件、reparse/type、mode/owner/DACL/index drift、malformed name、root cap 与 ambiguous I/O 均保留并 fail closed。
- cleanup 完全非递归，并且只有明确 not-found 才算成功；`Directory.Exists/File.Exists` 的 access-denied 模糊结果不再被误判为“已删除”。并发 reaper 在 Windows sharing/delete race 下做有界重试，parent 会重新验证；50 轮四路并发压力回归全部通过。
- 本轮完整本地 Gate：Python validator/mutation `313 passed`；Kubernetes production contract 通过；Git profile/reaper 定点 `25 passed / 0 failed / 4 skipped`；Unit `1284 passed / 0 failed / 4 skipped`；Integration `583 passed / 0 failed / 199 skipped`；Build `0 warnings / 0 errors`。4 个 Unit skip 是 Windows 上不适用的 Unix mode/reparse 用例，`199 skipped` 仍主要是真实 SQL/Docker Gate，不能作为生产验收。
- 剩余边界：reaper 只在下一次同身份 Worker 启动时运行，不是独立持续 custody 服务；旧版本 namespace 不自动跨版本清理；无法读取 process identity/start time 时保留；同一 OS 身份或管理员级对手不由 mode/DACL 构成独立安全边界；profile path 检查与 Git 打开之间仍有 TOCTOU；真实 SIGKILL/节点断电/temp volume 丢失/Kubernetes restart 尚未验收；Host Git 仍未迁入 sandbox，不可信 MSBuild 的真实 Docker/rootless/seccomp/AppArmor/network/resource fault-injection 仍未完成。


### 2.54 Runtime admission 恢复抖动与多副本 claim 节流（2026-08-22）

- 参考 Kubernetes apimachinery `wait.Backoff` 的正向 jitter 语义：保留基础 duration，并只增加 `0..jitter*duration`，避免早于依赖方给出的重试下界；同时对照 client-go `DefaultTypedControllerRateLimiter` 的 per-item exponential 与全局 token bucket，以及 Argo Workflows 对不同队列选择不同 limiter 的做法。
- 本项目 admission 是 Pod 级共享 runtime 身份状态，不是按 Job key 的业务失败；因此没有照搬 per-item 指数退避。run/decision claim loop 将 gate `RetryAfter` 作为最短等待，按 `AgentJobs:WorkerAdmissionRetryJitterRatio` 独立增加均匀正向 jitter，默认 0.2。当前 5 秒 route/daemon denial 实际为 5–6 秒，既不提前撞击 5 秒 gate cache，也把多 Pod 恢复探测和随后 SQL claim 打散。
- Kubernetes production contract 将共享 ConfigMap 中的 jitter ratio 锁定为经过审查的精确值 `0.2`，并拒绝 API/Worker role ConfigMap、API/Worker Deployment 与 migration Job 通过环境变量覆盖该值，避免不同角色或副本悄然恢复为同相重试。
- 新增 `coding_agent.worker.runtime_admission.retry_delay{worker.kind,reason}` histogram；reason 仍经过固定 allow-list 归一化。denied counter、retry histogram 或 logger 的 in-process callback 抛错均由 observer boundary 隔离，不能跳过 delay、终止 claim loop 或放行。
- 该机制只降低同相重试概率，不是全局 distributed rate limiter，也不保证随机样本绝不碰撞。目标集群仍须用多副本、真实 SQL、route/daemon 故障与恢复注入验证 fingerprint/probe QPS、claim 峰值和恢复延迟；本地 deterministic jitter 与 hostile-listener 测试不能替代该 Gate。

### 2.55 Runtime admission cache phase jitter 与 readiness single-flight（2026-08-22）

- Kubernetes kubelet probe worker 只在 kubelet 刚启动且 probe period 大于启动时长时随机等待一个 period 内的区间，随后仍使用固定 ticker；这能抑制 kubelet restart 瞬间的探测突发，但不能覆盖长时间运行节点上的应用滚动发布与本项目 Pod 级 admission cache 相位同步。参考：<https://github.com/kubernetes/kubernetes/blob/master/pkg/kubelet/prober/worker.go>。
- route 与 Docker admission gate 现在在每次 cache publication 时独立采样 shortening-only jitter：effective refresh 为 `maximumDelay - 0..ratio×maximumDelay`。默认 `AgentJobs:WorkerAdmissionRefreshJitterRatio=0.2`，因此原 5 秒 freshness maximum 实际分散在 4–5 秒；该设计只提前刷新，绝不把既有 5 秒 route/daemon drift-detection 上界延长。
- Docker readiness 不再绕过 Worker gate 直接调用 daemon probe，而是复用 concrete `DockerWorkerExecutionAdmissionGate` 的 authoritative single-flight/cache；readiness 与 claim loop 在同一进程内不会为同一 freshness window 重复打 daemon probe，同时保留 verified/degraded/mismatch/timeout 等 health mapping。
- 新增 `coding_agent.worker.runtime_admission.refresh_delay{gate}` histogram，单位 milliseconds，`gate` 仅允许 `deployment-route` 与 `docker-daemon`；observer callback 异常继续被隔离，不能破坏 admission 决策或 cache publication。Kubernetes production contract 将 refresh jitter ratio 锁定为精确 `0.2`，并拒绝 API/Worker role ConfigMap 及所有 workload 环境变量覆盖。
- 该机制是进程内 single-flight 加概率性 phase spreading，不是 distributed rate limiter，也不保证不同 Pod 样本不碰撞。正式验收仍须在真实多 Pod、SQL、route、Docker daemon 与 collector 上测量 probe/fingerprint QPS、cache age、claim 峰值、恢复延迟及 metrics cardinality；本地 deterministic RNG、fake probe 与静态 Kubernetes mutation tests 不能替代该 Gate。

### 2.56 Submission admission physical refresh 可靠性边界（2026-08-22）

- 本轮对照 Go 官方 [`singleflight`](https://github.com/golang/sync/blob/master/singleflight/singleflight.go) 的“同 key 共享一个 in-flight call”、ASP.NET Core 官方 [`DefaultHealthCheckService`](https://github.com/dotnet/aspnetcore/blob/main/src/HealthChecks/HealthChecks/src/DefaultHealthCheckService.cs) 的 caller cancellation/health observer 边界，以及 Kubernetes kubelet [`probe worker`](https://github.com/kubernetes/kubernetes/blob/master/pkg/kubelet/prober/worker.go) 的有界 probe cadence。这里借鉴的是 ownership、bounded wait 与 herd-control 原则，不声称 wire/API compatibility。
- `AgentSubmissionAdmissionGate` 现在以进程内 physical single-flight 协调 SQL 状态刷新。caller cancellation 只取消自身 wait；source 调用经 `Task.Run` 隔离返回 `Task` 前的同步阻塞；5 秒 coordinator hard deadline 独立于 caller token，并通过 `CancelAsync` 非阻塞发送 source cancellation，阻塞或抛异常的 callback、logger、MeterListener 不得推迟 fail-closed decision。
- deadline 后立即发布 `Unavailable`，但忽略 cancellation 的 source 继续占有原 slot，直到物理 task settlement 才允许下一次读取。后续 caller 共享已经完成的 fail-closed decision，不能形成 abandoned refresh storm；迟到 `Open` 或其他结果全部丢弃，不进入 cache，也不推进 `_lastAcceptedState`。coordinator 创建、deadline source、cache publication 与 disposal 相关异常路径均保证 waiter 收敛，in-flight dispose 不取消已拥有的物理读取。
- cache freshness 改为 shortening-only jitter。Production `CacheTtlMilliseconds=2000`、`RefreshJitterRatio=0.2`，实际每次为 1600–2000ms，永不延长原 2 秒最大陈旧边界。新增无动态 tag 的 `coding_agent.submission_admission.refresh_delay` 与 `coding_agent.submission_admission.refresh_abandonments`，保留 `decisions{outcome=open|frozen|unavailable}` 三值低基数合同。
- Kubernetes validator 将 API role 的 8 个 submission-admission 配置锁为精确值，并拒绝额外前缀项、shared/Worker role 配置以及 API、Worker、migration、submission operation workload env override。mutation 覆盖缺失、错误、额外项与跨 role/workload override；当前 `AgentSubmissionAdmissionGateTests` 定向回归 `28 passed / 0 failed`，Kubernetes contract 定向回归 `65 passed`。最终严格串行本地 Gate 为 format clean、Build `0 warnings / 0 errors`、Unit `1322 passed / 0 failed / 4 skipped`、Integration `659 passed / 0 failed / 200 skipped`、完整 Python discovery `334 passed`，且 `validate_kubernetes_production_contract.py` 通过。4 个 Unit skip 是当前 Windows 环境不适用的 Unix mode/reparse 用例；200 个 Integration skip 主要依赖真实 SQL Server 或 Docker daemon，不能计为生产验收。
- 仍未完成真实 SQL Server、多 API 副本、连接池/线程池耗尽、SQL failover、真实阻塞 driver callback、OTLP exporter 背压与 Kubernetes Pod kill 故障注入。进程内 single-flight 不是跨 Pod 分布式锁，静态合同和 fake source 测试不能作为生产验收。

### 2.57 Submission admission current-state telemetry 与 readiness deadline budget（2026-08-22）

- 对照 OpenTelemetry Metrics API 的 `Asynchronous UpDownCounter`：它用于可加和、非单调的当前绝对值；本项目因此新增无动态 tag 的 `coding_agent.submission_admission.refreshes.active` 与 `coding_agent.submission_admission.refreshes.abandoned_retained`。单 gate 生命周期必须呈现 `1/0 -> 1/1 -> 0/0`，其中 `1/0` 是物理 refresh 运行、`1/1` 是 coordinator 已 fail closed 但物理 task retained、`0/0` 是 settlement；`0/1` 不合法。
- 对照 .NET runtime `Meter.Dispose()` 会 disable 该 Meter 创建的 instruments：submission gate 改为实例持有 Meter、counter、histogram 和 observable instruments，并在 gate dispose 时注销 callback，避免 static Meter callback 长期引用已结束 gate/test host。测试只通过 internal `TelemetryMeter` 锁定具体 gate 实例，避免并行同名 Meter 干扰；hostile observable listener collection failure仍不能改变 current state或 `Open` decision。
- OTLP resource 必须保留 `service.instance.id`。两个 current-state instrument故意无 Pod/name等动态 tag；跨 Pod 汇总可用于容量视图，但事故定位必须按 resource identity拆分。Pod 重启后实例 Meter 消失或读数归零，只代表进程内 ownership结束，不证明不合作的远端 SQL调用已取消。
- 对照 Kubernetes kubelet probe worker按 `periodSeconds` ticker调度、HTTP prober用 client timeout限制单次请求，API/Worker readiness exact固定为 `/health/ready`、`periodSeconds=10`、`timeoutSeconds=7`、`failureThreshold=3`、`successThreshold=1`。submission/route/daemon dependency deadline 为5秒，应用 readiness aggregate deadline 为6秒，kubelet timeout为7秒，cadence为10秒，即 `5 < 6 < 7 < 10`。
- Kubernetes mutation tests拒绝 shared 6秒配置缺失/错误、role/workload override、timeout不大于6秒、timeout达到period 10、字段缺失和未审核值；这只证明仓库静态合同，不证明真实 kubelet、CNI、Ingress、节点压力、OTLP collector背压或多 Pod事故流程。正式验收仍须测 probe p95/p99、`service.instance.id` 维度的 admission/readiness retained生命周期、SQL session settlement、Pod kill/failover与有序摘流/重启。

### 2.58 Readiness aggregate coordinator 与 kubelet 外部边界（2026-08-22）

- 本轮直接复核 ASP.NET Core [`DefaultHealthCheckService`](https://github.com/dotnet/aspnetcore/blob/main/src/HealthChecks/HealthChecks/src/DefaultHealthCheckService.cs) 与 [`HealthCheckMiddleware`](https://github.com/dotnet/aspnetcore/blob/main/src/Middleware/HealthChecks/src/HealthCheckMiddleware.cs)：默认 service 会并发运行匹配 checks 并等待 `Task.WhenAll`，middleware 将 `RequestAborted` 传入 aggregate。它们提供聚合、per-registration timeout 和 request cancellation 基础，但没有本项目要求的“应用 deadline 已发布后继续保留不合作 physical aggregate slot、后续 probe 复用 fail-closed result、late Healthy 丢弃”语义。
- Kubernetes [`probe worker`](https://github.com/kubernetes/kubernetes/blob/master/pkg/kubelet/prober/worker.go) 以 `periodSeconds` ticker 调度；[`HTTP prober`](https://github.com/kubernetes/kubernetes/blob/master/pkg/probe/http/http.go) 把 timeout 设置为单次 `http.Client.Timeout`。这只是 kubelet 到应用的 transport/probe 边界，不能证明应用内部 SQL、route、daemon 或 cleanup work 已取消或 settlement。
- Go [`singleflight`](https://github.com/golang/sync/blob/master/singleflight/singleflight.go) 证明同 key duplicate caller 可共享一个 in-flight execution；本项目额外要求 6 秒 fail-closed publication、retained slot、caller-only cancellation、late-result discard、固定脱敏 synthetic report、Degraded=503 与 current-state telemetry，故没有直接复用其 API。
- `AgentReadinessCoordinator` 每进程只允许一个 aggregate，以 `Task.Run` 隔离同步启动阻塞；deadline 后非阻塞 `CancelAsync`，`/health/ready` 与 `/health` 共享已发布 503，`/health/live` 保持独立。新增 `coding_agent.readiness.executions{outcome}`、`duration`、`executions.active`、`executions.abandoned_retained`，后两项生命周期为 `1/0 -> 1/1 -> 0/0`。
- shared production config exact固定 `AgentReadiness__HardDeadlineSeconds=6`，禁止 role/workload override；validator 静态锁定 `5 < 6 < 7 < 10`。本轮最终严格串行Gate为format clean、format verify clean、Build `0 warnings / 0 errors`、Unit `1322 passed / 0 failed / 4 skipped`、Integration `676 passed / 0 failed / 200 skipped`、Python discovery `339 passed`，且Kubernetes production contract validator通过。本地并发、同步阻塞、不合作 aggregate、caller cancellation、late Healthy、hostile logger/listener 与 endpoint tests 不能替代真实 kubelet/CNI/Ingress、节点压力、OTLP 背压和 SQL/daemon settlement 验收。

### 2.59 Target Kubernetes read-only acceptance Gate（2026-08-22）

- 本轮扩展复核 Kubernetes 官方 [authentication](https://kubernetes.io/docs/reference/access-authn-authz/authentication/)、[`kubectl config view`](https://kubernetes.io/docs/reference/kubectl/generated/kubectl_config/kubectl_config_view/)、[`kuberc` 用户偏好](https://kubernetes.io/docs/reference/kubectl/kuberc/) 与 [`kubectl auth whoami`](https://kubernetes.io/docs/reference/kubectl/generated/kubectl_auth/kubectl_auth_whoami/)，并对照 client-go 的 [internal kubeconfig types](https://github.com/kubernetes/client-go/blob/master/tools/clientcmd/api/types.go) 与 [v1 kubeconfig types](https://github.com/kubernetes/client-go/blob/master/tools/clientcmd/api/v1/types.go)，以及 Argo CD 的 [cluster REST/TLS/exec configuration types](https://github.com/argoproj/argo-cd/blob/master/pkg/apis/application/v1alpha1/types.go)。这些通用模型允许多种 credential、TLS、proxy 与 exec/provider 形态；本项目的 release-runner 边界更窄，故当前 v6 继承该窄边界，不是依赖 provider allowlist，而是只接受 exact inline CA + static JWT shape。
- `deploy/kubernetes/operations/target-acceptance-rbac.yaml` 定义专用 `coding-agent-target-acceptance` ServiceAccount 和最小 Role/ClusterRoleBinding，故意不进入 base kustomization。runner 只接受短期、非 Pod-bound TokenRequest，并要求受保护的 `--expected-token-audience`。schema 已升级为 `coding-agent-kubernetes-target-acceptance/v10`；首次 API 请求前会审计 canonical JWT、Kubernetes v1.36 internal/external signer header shape、`RS256/ES256/ES384/ES512`、exact claims、最长 1 小时 lifetime、最多 5 分钟 age、至少 40 分钟剩余、unbound ServiceAccount private claims与 canonical JTI；随后 `SelfSubjectReview` 锁定 exact username、三个 canonical ServiceAccount groups 与唯一 `authentication.kubernetes.io/credential-id=JTI=<lowercase UUID>`，并把该 credential ID 与已审计 JTI exact cross-bind。多余 group/extra、Pod-bound identity attributes、错误主体或长期共享凭据全部 fail closed。
- 身份生命周期新增 `manage_kubernetes_target_acceptance_identity.py`：外部控制面先持久化不可复用 run-id，bootstrap 以 pinned privileged kubeconfig dry-run 并创建 run-annotated exact 五对象，把实际 UID receipt 持久化在 TokenRequest 之前，再签发 `1h` token和 `0600` 最小 acceptance kubeconfig；独立 finally/post-job cleanup 以 UID precondition、run annotation 和 ServiceAccount-first 顺序删除，仅在 cluster/local cleanup 全部确认后删除 receipt。该结构参考 Kubernetes TokenRequest/ServiceAccount UID binding，并借鉴 Argo Workflows exit handler 的“终态 cleanup”模式，但不把同一 workflow 的 handler 当作 SIGKILL/runner-loss 最终保证：ServiceAccount/RBAC 的最终 cleanup 仍依赖持有分离 privileged bootstrap kubeconfig 的外部 release orchestrator。receipt 不含 token；删除 kubeconfig不是 revoke，ServiceAccount 删除是 eventual invalidation；manager 不具备 promotion/rollback/业务 mutation 权限。本地 stale-runtime reaper 只负责 dedicated Linux runner 私有 runtime。
- v6 继承 v5 并继续要求受保护 `--expected-api-server` 与 `--expected-cluster-ca-sha256`：API Server 必须是 canonical HTTPS origin，CA expectation 是解码后 inline CA bytes 的 SHA-256。两项都必须来自本次 kubeconfig/live target 之外的 approved release control plane，不能根据 `kubectl config view` 或 API response 回填；v6 继续要求 `--expected-network-policy-specs-sha256` 来自受保护 release-rendered strict `v1/List` JSON，禁止从 live cluster 反算。否则 target 同时提供“事实”和“期望”，属于循环自证。
- kubectl 与 kubeconfig 先经 absolute/canonical/non-reparse 检查、bounded stable read 和完整 identity drift 比较，再复制到 evidence parent 下随机 `0700` private runtime；kubectl 副本为 `0700`、kubeconfig 副本为 `0600`。正式入口只允许 dedicated Linux runner，并长期打开 runtime、kubectl、kubeconfig、cache 的 no-follow handles；kubectl executable、`--kubeconfig`、`--cache-dir`、HOME 与临时目录均通过 `/proc/self/fd/<fd>` 绑定，子进程以 `close_fds=True` 和 exact `pass_fds` 执行，每次调用前后重验 handle/path identity。首次网络请求前以 `config view --raw --minify --output=json` 审计 exact 单 cluster/context/user `v1 Config`：cluster 只允许 approved `server`/inline `certificate-authority-data`，context 只允许 exact cluster/user/namespace，user 只允许 bounded 三段式 static JWT。`exec`、`auth-provider`、`tokenFile`、client certificate/key、username/password、proxy、insecure TLS、CA path、TLS/compression override、duplicate JSON 或任意额外字段全部 fail closed，错误不回显 raw token/stdout/stderr。
- kubectl child environment 从空字典构造，只保留固定 locale/color、`KUBECTL_KUBERC=false`、`KUBERC=off` 与绑定私有 handle 的 `HOME`、`USERPROFILE`、`XDG_CACHE_HOME`、`TMP`、`TEMP`、`TMPDIR`。CI/cloud secret、proxy、dynamic loader、profile、kubeconfig 与父进程 temp override 不会继承；静态合同和 mutation tests 同时锁定 strict allowlist、explicit `env`、`close_fds`、`pass_fds`、procfs binding 与 runtime identity recheck。Windows 生产入口当前直接 fail closed，而不是在 ACL 未验证时继续执行。
- required reads 只覆盖 exact `kube-system`/`coding-agent-system` Namespace、目标 Deployments/ReplicaSets/Pods/Services/EndpointSlices/PDB/NetworkPolicy/Event/三个 ConfigMap 与 Pod proxy health；forbidden matrix 显式拒绝 Secret read/list/watch、业务资源 mutation、Namespace mutation、ServiceAccount/TokenRequest、RBAC bind/escalate、Pod exec/attach/portforward/eviction/log、Deployment scale 与 user/group/serviceaccount impersonation。仅证明当前 effective authorization snapshot，不把 RBAC YAML 文本等同于 apiserver 实际授权。
- `calculate_kubernetes_target_config_digests.py` 对受保护 release-rendered 的三个 strict UTF-8 ConfigMap JSON 计算 domain-separated、name-bound、canonical complete `data` map SHA-256；`calculate_kubernetes_target_network_policy_digest.py` 对 absolute、普通、非 symlink、单 hardlink的 strict UTF-8 Kubernetes `v1/List` JSON 计算 domain-separated `coding-agent-kubernetes-network-policy-specs/v1` digest。该 List 必须只含目标 Namespace 的 exact 六个 `networking.k8s.io/v1` NetworkPolicy，并要求 exact `name`/`namespace` metadata shape。BOM、duplicate property、symlink/relative path、错误 identity/metadata、缺失或额外策略、`binaryData`、非字符串配置值与任意未审核 key 均拒绝。runner 还绑定 exact context、两个 Namespace UID、application/sandbox OCI digest、versioned route Secret、source commit/change ID、replicas、kubectl hash/client/server version，并验证 rollout settlement、active ReplicaSet、Pod identity/security/config、EndpointSlice targetRef、PDB、当前 Pod Warning Event及经 API Server Pod proxy 的低敏 health。
- v8 evidence binding 与 cluster evidence 包含 API Server domain-separated pseudonym、CA digest、`kubeconfigStaticTokenVerified=true` 和 NetworkPolicy `specsSha256`；evidence 不携带完整 NetworkPolicy spec 或 SQL CIDR，digest 只做内容绑定，不是签名、认证或 provenance；validator 对 evidence duplicate property fail closed。private runtime 顶层 exact 四项为 `owner.json`、pinned kubectl、`kubeconfig` 与 `cache/`。runner 新建目录后获取 exclusive `flock`，并在 token-bearing/executable snapshot 之前，以 file/directory `fsync` 持久化 schema `coding-agent-target-acceptance-runtime-owner/v1` marker；owner identity 绑定 runtime UUID、PID、PID start ticks、Linux boot ID、UID、创建时间与 kubectl name。reaper 以 boot ID + PID + start ticks 防 reboot/PID reuse，runner 创建新 runtime 前自动调用，独立入口是 `python tools/ci/reap_kubernetes_target_acceptance_runtimes.py`。active/too-young 保留但不单独失败；owner/inode identity timestamp 比 captured wall clock 超前最多容忍 5 分钟，超过界限按 `runtime-owner-clock-invalid` retained candidate 保留并非零退出，避免时钟回拨或 future timestamp 被静默降级为 too-young；malformed、permission/UID drift、unknown entry、live owner + released lock 等 retained candidate 同样保留并非零退出。cleanup 结构参考 Python 官方 [`dir_fd`/fd-based `scandir`](https://docs.python.org/3/library/os.html)、CPython [`shutil._rmtree_safe_fd_step`](https://github.com/python/cpython/blob/main/Lib/shutil.py) 与 advisory `flock`：固定 parent/runtime/cache dirfd、bounded no-delete preflight、relative unlink/rmdir、open-handle `st_nlink == 0`、parent `fsync`，并把 owner marker 最后删除。old/pre-marker tree 与空 markerless crash residue 均保留，禁止盲目递归删除。
- promotion/provenance 边界继续参考 [Argo Rollouts](https://github.com/argoproj/argo-rollouts)、[Flagger](https://github.com/fluxcd/flagger) 与 [Tekton Chains](https://github.com/tektoncd/chains)：只读 analysis 与 promotion 权限分离，runtime snapshot 与签名/provenance 分离。SHA sidecar不是签名、认证或 provenance，正式 evidence仍须进入受保护 artifact/OIDC provenance。本机未执行真实目标集群验收，Linux-only handle/publication/dirfd/flock/reaper tests 在本 Windows 主机跳过；本地 contract/mutation/static validator 不能证明 kubelet probe、external Ingress/LB、CNI/CSI/RWX、节点压力/eviction 或真实 release runner 已通过。dirfd/no-follow/handle postcondition 已显著缩小 POSIX path substitution 窗口，但 `stat/open -> unlinkat/rmdirat` 仍不是 kernel-level conditional delete；advisory `flock` 只适用于 dedicated、同 UID、私有本地 runner volume，same-UID hostile process 不在当前保证内。JWT audience/freshness/lifetime/private-claim/JTI cross-binding 已实现；目标发行版真实 signer header shape和 ServiceAccount/RBAC 外部 cleanup 最终保证仍是边界。本地 reaper 已实现，但真实 SIGKILL、断电、reboot、共享 volume、跨版本运维尚未验收，不能据此宣称完全生产就绪。


### 2.60 显式模型出口代理与 Kubernetes L3/L4 收敛

- 本轮复核 .NET runtime v10.0.11 的 `SocketsHttpHandler`/`HttpConnectionPool` 与 proxy tunnel retry 路径：默认 `WebProxy` 路径除了 SDK retry 外还存在 handler 内部 connection/proxy retry；真实 dropped-CONNECT 注入观测到一次 SDK 调用产生 16 次 CONNECT。项目因此发布 `openai-transport/v3`：所有模型客户端使用 `SocketsHttpHandler`、`UseProxy=false`，有代理时由自定义 `ConnectCallback` 建立单次显式 HTTP/1.1 CONNECT；HTTP(S) proxy、系统 TLS trust、ALPN HTTP/1.1、32 KiB response header 上限、严格 ASCII/token/no-body 校验都进入冻结 fingerprint。未配置代理时 direct sockets；两种路径继续关闭 redirect、cookie、default credentials、pre-authentication 与 automatic decompression。
- 对照 Kubernetes 官方 [`NetworkPolicy`](https://kubernetes.io/docs/concepts/services-networking/network-policies/) 语义，同一 peer 内 `namespaceSelector + podSelector` 是 AND，拆成两个 peer 则是 OR。`allow-api-ingress` 已收紧为 exact `ingress-nginx` Namespace + controller labels + `8080/TCP`；Worker 模型出口已收紧为 exact `coding-agent-egress` Namespace + proxy labels + `3128/TCP`，并拒绝 provider `443`、`0.0.0.0/0` 与 `::/0`。静态 validator 与 mutation tests 锁定 selector 组合、端口、peer 数量和 fail-closed ConfigMap。
- `/models` 现在按不可信控制面输入处理：JSON 禁止 duplicate property、最大深度 8，原始 `data` 最多 1024 个条目，model ID 最长 256 字符且不得含控制字符。按 endpoint + case-insensitive model ID 创建的进程级 client/Kernel cache 默认最多 32 个、合法范围 1..128；达到上限后已有模型仍可复用，但新 transport fail closed，provider shutdown 主动 dispose 每个 HttpClient。Kubernetes production contract exact 固定 Worker `OpenAI__MaxCachedModelClients=32` 并拒绝 shared/API override。该 cap 是 churn/resource protection，不是 provider allowlist，也不证明代理/CNI 已执行。
- 对照 [OpenHands](https://github.com/OpenHands/OpenHands) 的 agent runtime/sandbox 分层与 [kubernetes-sigs/agent-sandbox](https://github.com/kubernetes-sigs/agent-sandbox) 的 Kubernetes sandbox control-plane 方向，本项目没有把“运行在容器/集群里”误写成已完成 provider egress 治理。base 故意不交付 proxy workload；平台必须独立提供 HA、认证、provider hostname/SNI/CONNECT allowlist、审计、容量与 incident ownership，并以独立 RBAC/admission 管理 proxy Namespace。
- target acceptance 现在会逐对象读取并规范化比较 live NetworkPolicy spec：要求目标 Namespace 中 exact 六对象且拒绝额外 additive policy，严格锁定 API identity、Namespace/lifecycle、default-deny、API ingress exact Namespace+Pod selector 与 `8080/TCP`、Worker exact proxy peer 与 `3128/TCP`、selector/peer/port shape，并要求 API、Worker、migration 各自唯一且共同使用同一个 canonical bounded SQL CIDR；规则、peer 与 port 的纯顺序重排保持等价。规范化结果必须与独立发布期 NetworkPolicy digest expectation exact 相等；三个 SQL CIDR 同时改成另一个 bounded 值仍会 digest mismatch 并 fail closed。schema v8 evidence 保存低敏 `requiredPresent`/`observedCount`/`specsSha256`，不携带完整 spec 或 SQL CIDR。该 digest 不是签名、认证或 provenance。当前证据仍有明确边界：Pod label 不是密码学身份；NetworkPolicy 只做 L3/L4 且 enforcement 依赖 CNI，不验证 proxy CONNECT target、provider FQDN、SNI 或 TLS certificate；Ingress source 可能受 SNAT、`hostNetwork`、service mesh 与 CNI 行为影响；真实 proxy/CNI/Ingress/provider TLS 端到端验收尚未执行。因此不能把静态 contract green、target snapshot 或 readiness green 写成完整生产验收。
- 对照 [sigstore/policy-controller](https://github.com/sigstore/policy-controller)、[fluxcd/source-controller](https://github.com/fluxcd/source-controller) 与 [Kyverno](https://github.com/kyverno/kyverno)，本项目借鉴的是“由受保护发布输入形成不可变 digest，再由策略执行面核对”的分层，而没有复制控制器代码。SHA-256 内容绑定与 artifact/OIDC/source approval provenance 必须分层：live target 不能反算 expectation，digest 本身也不证明签名者或来源。

### 2.61 Durable provider transport identity binding（2026-08-25）

- 本轮继续对照 open-swe 的高权限 Git push guard：其 [`workflow_push_guard.py`](https://github.com/langchain-ai/open-swe/blob/daab5de0baf2d8b16a7e2ae3fadbcb632bace8cc/agent/middleware/workflow_push_guard.py#L257-L259) 对 canonical JSON 做 SHA-256，并在 [`L372-L383`](https://github.com/langchain-ai/open-swe/blob/daab5de0baf2d8b16a7e2ae3fadbcb632bace8cc/agent/middleware/workflow_push_guard.py#L372-L383) 把 repository、branch、base/head SHA、exact files/diff、remote/local ref 与 fixed refspec 绑定为一次批准 identity；[`workflow_approval_api.py`](https://github.com/langchain-ai/open-swe/blob/daab5de0baf2d8b16a7e2ae3fadbcb632bace8cc/agent/dashboard/workflow_approval_api.py#L40-L73) 还同时核对 thread ownership 与 exact fingerprint。本项目借鉴的是“高权限授权/恢复必须绑定实际执行上下文，而不只是逻辑动作名称”的原则，没有复制其 Git push 实现。
- `IAgentKernelFactory`、`IAgentChatCompletionProvider` 与 `SemanticKernelJsonClient` 现在贯通并冻结同一个 `OpenAITransportDescriptor`；provider 构造期同时核对 endpoint 与 transport fingerprint，拒绝 factory/descriptor mismatch。运行期 `OpenAIOptions` 或环境变量 mutation 不能改变已经创建的真实 transport identity。
- durable handler 升级为 `semantic-kernel-json/v5`。每个 LLM operation input 分别绑定 `openai-endpoint/v2` endpoint fingerprint 与 `openai-transport/v3` transport fingerprint；后者覆盖 canonical proxy/direct、single explicit CONNECT、no ambient proxy/retry/redirect/cookies/default credentials/pre-authentication/decompression，以及 HTTPS proxy TLS policy。verified/prepared/rejected operation 在 proxy 或 handler policy drift 时均会在新 authorization、route pin 与 provider dispatch 前 fail closed；等价 proxy normalization 仍可恢复。
- production replay manifest、preflight、Kubernetes digest pin 与测试已同步到 handler v5。v4 → v5 必须冻结提交、把 Worker 缩到 0，并完成、处置或隔离所有非终态 v4 LLM operation；禁止 v4/v5 Worker 混跑、直接 relabel durable row，或把 `openai-transport/v2` input 伪 backfill 为 v3。fingerprint 和 loopback integration 只证明本地实现合同，不证明真实代理/CNI enforcement、受信 TLS peer、authenticated provider session、计费或端到端出口。

### 2.62 Bounded provider connection-pool lifecycle（2026-08-25）

- 对照 .NET `HttpClient`/`SocketsHttpHandler` 的 DNS 与连接池生命周期边界，发布 `openai-transport/v4`：connect timeout 固定 15 秒，pooled connection lifetime 固定 2 分钟，idle timeout 固定 1 分钟，response drain 固定 5 秒且最多 64 KiB，provider response header 上限固定 64 KiB；全部值进入 transport fingerprint，不能热改或脱离 replay identity。
- direct 与 explicit proxy tunnel 共用这些上限；connect timeout 的 cancellation token 会收敛 DNS/TCP、HTTPS proxy TLS 与 pending CONNECT。pool lifetime 只限制复用寿命，不会中断正在进行的请求；idle/drain 上限用于回收不再安全复用的连接，而不是新增 provider retry。
- durable handler 升级为 `semantic-kernel-json/v6`，reviewed manifest SHA-256 固定为 `7c7dab19d4be17be361c628cc756e65ef05ad86be6f0379db1ebdb31c25fe19e`。v5 → v6 rollout 必须冻结提交、Worker=0，并完成、处置或隔离全部非终态 v5 LLM operation；禁止 v5/v6 混跑、relabel row，或把 v2/v3 transport input 伪 backfill 为 v4。
- 16 个 transport policy unit case 与 21 个真实 loopback socket case 已通过。它们验证本地配置和故障合同，不证明真实企业 DNS TTL、代理 HA、长连接切换、provider TLS/计费或目标集群 CNI；这些仍保留为现场 Gate。

### 2.63 Provider response body pre-buffer hard limit（2026-08-25）

- 对照 OpenAI Codex [`max_response_size`](https://github.com/openai/codex/issues/37080) 需求、OpenAI Agents SDK [Codex stream byte limit](https://openai.github.io/openai-agents-python/ref/extensions/codex/)，以及 .NET [`ResponseHeadersRead`](https://learn.microsoft.com/dotnet/api/system.net.http.httpcompletionoption) 不会自动限制正文缓冲的语义，发布 `openai-transport/v5`。所有 chat transport 在 SDK 缓冲前固定 16 MiB response-body hard limit；声明超大 `Content-Length` 的响应读取前即 dispose/reject，unknown/chunked 正文以 bounded copy 最多读取 `limit + 1` 字节。
- transport 继续固定 `AutomaticDecompression=None`，不把压缩炸弹自动展开引入该边界。原 content headers 被保留；`maximum-response-body-bytes=16777216` 与 `response-body-limit=content-length-and-bounded-copy` 进入 transport fingerprint，运行期不得热改。
- `SemanticKernelJsonClient` 递归识别 SDK 包装的 body-limit exception，并将其 checkpoint 为终态 definitive local failure：`FailureClass=local_response_body_limit`、`ErrorCode=raw_response_too_large`；不保存超限 payload、不自动 resend 且不进入 ManualRecovery。若 definitive checkpoint 自身失败，仍按 unknown dispatch 升级并禁止自动重发。
- durable handler 升级为 `semantic-kernel-json/v7`，reviewed manifest SHA-256 固定为 `38cd0c3ebd4524594823a381a1a05506b1ce261094da881a6a7300b36eb33fae`。v6 → v7 rollout 必须冻结提交、Worker=0，并完成、处置或隔离全部非终态 v6 LLM operation；禁止 v6/v7 混跑、relabel durable row，或把 v4 transport input 伪 backfill 为 v5。
- 定向验证覆盖 `Content-Length` pre-read rejection、unknown-length exact/overflow、header preservation、durable definitive checkpoint 与真实 loopback 16 MiB+1 response。它只证明本地 SDK 前置边界与单 POST/no retry，不证明真实 provider/企业代理会遵守 header/framing、真实计费、CNI、Pod 内存压力或长时间流式行为。

### 2.64 Provider body-limit cleanup and telemetry isolation（2026-08-25）

- 在 `openai-transport/v5` 的既有 16 MiB hard limit 上补齐失败终态资源回收：声明长度超限会先固定本地拒绝，再 best-effort dispose 整个 response；unknown/chunked bounded-copy 在超限、source/read exception、取消或 destination write failure 时立即 dispose source stream 与 inner content，并禁止失败正文被再次读取。hostile content 的 `Dispose()` 异常不能掩盖 body-limit exception。
- 新增 `coding_agent.openai_response_body_limit.rejections{detection=content-length|bounded-copy}`。同一包装正文通过原子门只记录一次；只有 `detection` 一个动态低基数标签，禁止 model、endpoint、operation、Prompt、payload、异常或 request identity。`MeterListener`/exporter callback 抛错被隔离，不能改变 transport rejection 或 cleanup。现有 `AgentDiagnostics` Meter 已由 OTel 注册，无需新增 Meter 名称。
- legacy `SemanticKernelJsonClient` 对 body-limit exception 使用专用 failure，明确停止自动 retry；durable 路径仍保持 `local_response_body_limit` / `raw_response_too_large` 终态合同。该增量不改变 durable input/outcome/replay identity，因此 transport/handler 仍为 `openai-transport/v5` / `semantic-kernel-json/v7`，reviewed manifest 预期保持不变并由 preflight validator 复核。
- 定向测试覆盖 hostile dispose、unknown-length overflow/read failure 的立即回收、exact-limit/header preservation、每 response 单次固定 detection metric、hostile listener 隔离和 legacy `JsonRetryCount=3` 仍只调用 provider 一次。它们是本地代码边界；真实 provider、企业代理、连接池观察、计费 audit、CNI 与长时间内存/连接压力仍需目标环境验收。

### 2.65 Provider request body pre-dispatch hard limit（2026-08-25）

- 本轮继续对照 GitHub 同类 durable agent 的边界：Microsoft Agent Framework 的 [`DurableAgent`](https://github.com/microsoft/agent-framework/tree/main/dotnet/src/Microsoft.Agents.AI.DurableTask) 与 LangGraph 的 [durable execution](https://github.com/langchain-ai/langgraph/blob/main/docs/docs/concepts/durable_execution.md) 都强调 checkpoint、deterministic resume、幂等副作用与可恢复执行；这些能力不能替代一次 provider dispatch 之前的请求体资源上限。本项目没有引入新的 orchestration framework，而是在现有 Semantic Kernel/OpenAI transport 信任边界补齐独立的发送前 hard limit。
- 发布 `openai-transport/v6`：所有 chat request 在物理 handler 前固定 16 MiB 上限。声明 `Content-Length` 超限时不调用序列化器；其余 content 全量写入 bounded stream，未知长度、虚报较小长度或恶意捕获超限异常都不能发送截断正文。成功路径替换为 exact-length `ByteArrayContent`、固定准确 `Content-Length` 并清除全部 `Transfer-Encoding`。MemoryStream dispose 后 replacement 继续持有 backing array；不会悬空，也不再进行第二份正文复制。
- 源 content 在成功、声明超限、有界复制超限、序列化失败、序列化中取消以及 pre-cancelled token 时 best-effort dispose；hostile `Dispose()` 与 `MeterListener` 不能掩盖原始成功/超限/取消决定。新增 `coding_agent.openai_request_body_limit.rejections{detection=content-length|buffered-copy}`，禁止 model、endpoint、operation、Prompt、payload、异常或 request identity。
- durable handler 升级为 `semantic-kernel-json/v8`。request 超限是任何网络派发前的 definitive local failure：`FailureClass=local_request_body_limit`、`ErrorCode=request_body_too_large`；legacy 即使 `JsonRetryCount=3` 也只执行一次逻辑调用。definitive checkpoint 自身失败时仍保留 Authorized 并升级 unknown dispatch，接管后 fail closed 进入 ManualRecovery，禁止 provider resend。reviewed manifest SHA-256 更新为 `703706192552a8d5d6d8edd748515b82b3b5f97da2a7ae50355f259b9f015d6e`。v7 → v8 rollout 必须冻结提交、Worker=0，并完成、处置或隔离全部非终态 v7 LLM operation；禁止 v7/v8 混跑、relabel durable row，或把 v5 transport input 伪 backfill 为 v6。
- OpenAI SDK 2.10.0 / Semantic Kernel 1.79.0 真实请求捕获确认当前 chat request 带准确 `Content-Length` 且无 chunked transfer；loopback socket 覆盖超大 Prompt 在打开 provider connection 前拒绝和 exact 16 MiB 单次发送。该证据只证明 unit/fake handler、本地 SDK baseline 与 loopback socket 合同；真实 provider、企业代理、request/billing audit、CNI/NetworkPolicy、Pod 内存压力和长时间连接池仍须目标环境 Gate。

### 2.66 Process-wide OpenAI request-buffer admission（2026-08-25）

- 当前对标采用官方 GitHub 主线：Temporal SDK Core 与 resource-based tuner 展示了按 CPU/内存调节 worker slot、并讨论同进程多个 Worker 共享 resource controller；OpenHands 的全局并发缺口说明 session/agent 内部并发并不自动形成进程总上限；Microsoft `agent-framework-durable-extension` 与 LangGraph checkpointer/durable-execution 继续提供 checkpoint、恢复和幂等边界。结论是：durable checkpoint 或 workflow slot 不能替代 HTTP request serialization 的 byte-weighted admission。参考：[`temporalio/sdk-core`](https://github.com/temporalio/sdk-core)、[Temporal shared controller issue](https://github.com/temporalio/sdk-typescript/issues/2159)、[`OpenHands/software-agent-sdk#4063`](https://github.com/OpenHands/software-agent-sdk/issues/4063)、[`microsoft/agent-framework-durable-extension`](https://github.com/microsoft/agent-framework-durable-extension/blob/main/docs/features/durable-agents/README.md)、[LangGraph checkpointers](https://github.com/langchain-ai/docs/blob/main/src/oss/langgraph/checkpointers.mdx) 与 [durable execution](https://github.com/langchain-ai/docs/blob/main/src/oss/langgraph/durable-execution.mdx)。
- 发布 `openai-transport/v7`：同一 transport descriptor 下所有模型 client 共享 64 MiB weighted byte budget；initial admission 最多 64 waiter、最长 5 秒并严格 FIFO，尾部小请求不能绕过队首。每请求仍受 16 MiB hard limit。64 MiB 只表示 request backing-buffer reservation，不是 RSS/Pod memory 上限；Prompt、SDK object、response buffer、GC 和数组元数据必须单独容量规划。
- `MemoryStream` growth 先为完整新数组预留预算，再分配/复制，最后释放旧数组 reservation，覆盖瞬时双数组峰值；growth 无可用容量时 fail-fast，避免多个 partial reservation 相互等待而死锁。successful lease 保留到 replacement content dispose；setup/cancellation/grant 竞态使用 exact-once release。
- durable handler 升级为 `semantic-kernel-json/v9`。queue-full、capacity-timeout 与 capacity-growth 都是物理网络调用前的 definitive `local_request_buffer_admission` / `request_buffer_unavailable`；legacy 即使配置 retry 也只调用一次。definitive checkpoint 失败仍升级 unknown dispatch，接管后进入 ManualRecovery，禁止 resend。response-body rejection 仍不能证明 provider 未执行或未计费。
- 低基数指标为 `coding_agent.openai_request_buffer.bytes_reserved` 与 `coding_agent.openai_request_buffer.admission_rejections{reason=queue-full|capacity-timeout|capacity-growth|cancelled}`。reviewed manifest SHA-256 为 `45fa1a413c90546069bf03e07acd55a5e14b7e4511a276a0b25ee6e8bf9fd5ec`。v8 → v9 rollout 必须冻结提交、Worker=0、处置全部非终态 v8 operation；禁止 v8/v9 混跑、relabel durable row 或把 v6 transport input 伪 backfill 为 v7。
- 本地 unit/stress/fake/loopback 只能验证代码合同；真实 provider/企业代理与 request/billing audit、SQL Server failover、Docker mTLS、Kubernetes/CNI/NetworkPolicy、长时间 DNS/连接池、Pod memory pressure/GC/cgroup/OOM 仍是独立生产 Gate。

### 2.67 Process-wide OpenAI response-buffer admission（2026-08-25）

- 本轮延续 GitHub 官方实现对标后的分层结论：durable checkpoint、workflow/agent slot 与 request serialization budget 都不会自动约束 provider response 在 SDK 缓冲阶段占用的进程内字节。当前改进不迁移 orchestration framework，而是在既有受审 OpenAI transport 中增加独立、进程共享、有限排队、可观测且具有 durable failure 语义的 response-buffer admission。
- 发布 `openai-transport/v8`：单响应 hard limit仍为 16 MiB；同一 transport descriptor 下所有模型 client共享 64 MiB response-buffer budget，最多 64 waiter、最长等待 5 秒并严格 FIFO。admission 位于 provider response headers 已返回之后、SDK body buffering 之前。由于 `Content-Length` 可能缺失或虚报较小，每个已接收响应都保守预留完整 16 MiB；因此该预算最多同时容纳四个 full-limit reservation，但不能被解释为 RSS、Pod memory 或 cgroup 总上限。
- 正常读取完成后，reservation继续由包装 content持有，直到 response/content dispose才释放；读取异常、正文超限或取消时立即释放。queue-full、capacity-timeout、cancel/grant 与 timeout/grant竞态均要求 exact-once settlement；hostile response/content `Dispose()`不能泄漏 lease，也不能掩盖已经确定的 admission/body-limit failure。
- durable handler升级为 `semantic-kernel-json/v10`。queue-full与capacity-timeout形成 `FailureClass=local_response_buffer_admission`、`ErrorCode=response_buffer_unavailable`；legacy不自动 retry。definitive checkpoint成功后终态失败且不进入 ManualRecovery；checkpoint失败时升级 unknown dispatch，接管后 fail closed并禁止 resend。因为 admission发生在provider headers之后，任何拒绝都不能证明远端未执行或未计费。
- 低基数指标为 `coding_agent.openai_response_buffer.bytes_reserved`、`coding_agent.openai_response_buffer.waiters` 与 `coding_agent.openai_response_buffer.admission_rejections{reason=queue-full|capacity-timeout|cancelled}`。reviewed manifest SHA-256为 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。v9 → v10 rollout必须冻结提交、Worker=0、处置全部非终态v9 LLM operation；禁止v9/v10混跑、relabel durable row，或把v7 transport input伪backfill为v8。
- 本地 unit/stress/fake/loopback只验证仓库内实现合同。真实 provider与企业代理/request/billing audit、SQL Server durability/failover、Docker mTLS、Kubernetes admission/CNI/NetworkPolicy、长时间DNS/连接池故障，以及Pod memory pressure、GC、cgroup/OOM仍是独立生产Gate；完成前不得宣称系统完全生产就绪。

### 2.68 Request/response admission queue-depth observability（2026-08-25）

- 本轮继续核对官方 GitHub 实现：.NET `System.Threading.RateLimiting` 的 [`RateLimiterStatistics.CurrentQueuedCount`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Threading.RateLimiting/src/System/Threading/RateLimiting/RateLimiterStatistics.cs) 把当前排队量作为独立统计面；Temporal .NET SDK 的 [OpenTelemetry metrics extension](https://github.com/temporalio/sdk-dotnet/tree/main/src/Temporalio.Extensions.DiagnosticSource) 也将 Worker/runtime 饱和度暴露为持续指标，而不是只等待终态失败。对本项目的直接结论是：`admission_rejections` 只能说明已经拒绝，无法在 5 秒 timeout 或 64-waiter queue-full 前揭示持续排队。
- 新增无动态标签、process-local 的 `coding_agent.openai_request_buffer.waiters` 与 `coding_agent.openai_response_buffer.waiters` `ObservableGauge<long>`。它们分别统计实际仍位于 process-shared admission linked list 的 waiter 数，不统计立即获批、pre-cancelled、zero-byte 或 queue-full 后从未入队的请求；运维应与 `bytes_reserved`、rejection counter、provider latency 和 `service.instance.id` 联合观察。
- waiter 在 linked-list 插入成功后才 `+1`；grant、caller cancellation、capacity timeout、registration setup failure 和防御性 completed-node cleanup 全部通过同一 `RemoveWaiterLocked` 路径 `-1`。每个 waiter 保存一次性 telemetry ownership，防止 cancel/grant、timeout/grant 与 cleanup 竞态重复扣减；non-negative CAS 和 hostile listener 隔离保证指标失败不能改变 FIFO、lease 或 durable decision。
- 定向 29/29 unit case 已覆盖 request/response queue-full 保持、cancel/timeout 归零、grant 归零、各 100/250 次竞态归零，以及 hostile observable listener 失败后的下一次健康快照。该增量只增加诊断面，不改变 endpoint、transport dispatch、buffer lease、durable input/outcome 或 replay compatibility，因此继续使用 `openai-transport/v8`、`semantic-kernel-json/v10` 与 reviewed manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`；不得为此 relabel durable row。
- 这些 gauge 只是提前暴露本进程排队，不能证明 provider、代理、DNS、CNI、SQL、Pod memory、GC 或 cgroup 健康。真实告警阈值仍须由目标环境负载、p95/p99、RSS/OOM 与 request/billing audit 校准；本地 fake/loopback/stress 不能替代。

### 2.69 Request/response admission wait latency observability（2026-08-25）

- 在 `CurrentQueuedCount`/waiter depth 之外继续吸收生产限流器的分层统计做法：当前队列深度说明“现在有多少等待”，但不能回答已完成 waiter 的排队尾延迟、取消比例或 5 秒 timeout 前的等待分布。因此新增秒单位 `coding_agent.openai_request_buffer.admission_wait` 与 `coding_agent.openai_response_buffer.admission_wait` 两个 `Histogram<double>`；唯一标签是固定低基数 `outcome=granted|cancelled|capacity-timeout|setup-failure|completed-cleanup`。
- 计时点位于 waiter 已插入对应 linked list 之后；立即 grant、zero-byte、pre-cancelled 和 queue-full 从未入队，因此不产生样本。所有实际移除仍统一经过 `RemoveWaiterLocked`，移除时只捕获 monotonic timestamp/outcome，真正 `Histogram.Record` 在 admission lock 外执行，避免 exporter/listener callback 扩大关键区；grant/cancel、timeout/grant、registration setup failure 与防御性 completed-node cleanup 均只记录一次。
- hostile `MeterListener` 抛错被 telemetry wrapper 隔离，不能改变 FIFO、lease、capacity、异常分类或 durable decision。定向 33/33 unit case 覆盖两个 histogram 的 fast-path/queue-full 不记录、grant/cancel/timeout/setup-failure 固定 outcome、request 250 次与 response 100 次 cancel/grant 竞态、两侧各 100 次 timeout/grant 竞态、exact sample count、固定单标签和 hostile-listener 后健康 listener 继续工作。
- 运维必须按 `service.instance.id` 联合观察 waiter gauge、bytes reserved、rejection counter 与 histogram p50/p95/p99；`setup-failure` 或 `completed-cleanup` 非零应视为内部资源/注册/竞态异常，而不是普通 provider 慢。该增量只增加观测面，不改变 POST/CONNECT、buffer lease、durable input/outcome 或 replay compatibility，因此继续使用 `openai-transport/v8`、`semantic-kernel-json/v10` 与 reviewed manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
- 这些本地 histogram 不构成生产阈值验收。真实 provider、企业代理、DNS/CNI、连接池、Pod memory/GC/cgroup/OOM 与 request/billing audit 下仍须校准 bucket、告警持续时间和多副本聚合；进程重启造成 cumulative series 重置不能被解释为恢复。

### 2.70 Weighted queued-byte pressure and production histogram buckets（2026-08-25）

- 本轮继续对照 .NET Runtime [`ConcurrencyLimiter`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Threading.RateLimiting/src/System/Threading/RateLimiting/ConcurrencyLimiter.cs)：其 `_queueCount` 在入队时累加 `permitCount`、在 grant/cancel 时扣减同一权重，并通过 `CurrentQueuedCount` 暴露资源需求而不只是等待节点数。项目的 request admission 是 byte-weighted FIFO，因此除 waiter depth 外还必须观测排队字节需求。
- 新增无动态标签、单位 `By` 的 `coding_agent.openai_request_buffer.bytes_queued` `ObservableGauge<long>`，只表示当前真实位于 request linked list 中的 `RequestedBytes` 总和，不是已分配内存、RSS 或 cgroup memory。真正入队后才增加；grant、cancel、capacity-timeout、registration setup failure 与 defensive completed cleanup 统一通过 `RemoveWaiterLocked` exact-once 扣减；fast path、zero-byte、pre-cancelled 与 queue-full 不改变该值。
- 运维必须把 `bytes_queued` 与 `waiters`、`bytes_reserved`、rejection、provider latency 和 `service.instance.id` 联合解释：高 waiter/低 queued bytes 通常表示大量小请求，低 waiter/高 queued bytes 表示少量大请求或 weighted head-of-line pressure；`bytes_reserved + bytes_queued` 可以超过 64 MiB，不能当作已分配内存或 RSS。
- 对照 OpenTelemetry .NET [metrics customization](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/docs/metrics/customizing-the-sdk/README.md)，通用 histogram 默认边界不适合秒单位、5 秒 admission timeout。两个 admission histogram 现在通过 `InstrumentAdvice<double>` 声明 `[0, 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10]`；官方合同中显式 SDK View 优先于 Advice，因此部署方可覆盖，但必须保留 5 秒附近的可用分辨率。integration exporter 已读取实际 `MetricPoint` buckets，而不是只检查静态属性。
- request/response budget 定向回归 35/35、Observability 定向回归 12/12 均通过，覆盖 weighted 7+2 byte demand、queue-full、grant/cancel/timeout/setup-failure、cancel/grant 与 timeout/grant exact settlement，以及真实 SDK bucket 应用。该变更不改变 transport/handler/replay identity，仍为 `openai-transport/v8`、`semantic-kernel-json/v10` 与 reviewed manifest `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`；本地 metric/exporter green 仍不能替代真实 provider、企业代理、OTel Collector/backend temporality、Pod memory/GC/cgroup/OOM 或 billing audit。

### 2.71 Explicit OTLP metric temporality contract（2026-08-25）

- 本轮对照 OpenTelemetry .NET 官方 [metrics README](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/docs/metrics/README.md) 与 [`MetricReaderTemporalityPreference`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/src/OpenTelemetry/Metrics/MetricReaderTemporalityPreference.cs)。当前 SDK 提供 `Cumulative`、`Delta`、`LowMemory` 三种 reader preference；temporality 是 reader/export pipeline 合同，不能由 histogram `InstrumentAdvice` 或 View bucket 配置替代。
- 新增 `OpenTelemetry:Otlp:MetricTemporalityPreference`，启动时严格解析三种受支持值，并把结果显式映射到真正的 `MetricReaderOptions.TemporalityPreference`。Production 且 `RequireExporterInProduction=true` 时只允许 `Cumulative`；非生产可显式使用 `Delta`/`LowMemory`，Production opt-out 只有在明确关闭 required-exporter 策略并接受风险后才允许。
- 应用配置是 authoritative source。若存在 `OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE`，它必须可解析且与应用配置一致，否则 startup validation fail closed，错误信息不回显实际环境值。Kubernetes shared ConfigMap 精确固定 `Cumulative`，role/workload override 与标准 OTEL 环境变量被 production contract、reviewed manifest integration 和 target-acceptance exact setting 检查拒绝。
- integration 覆盖三种 SDK reader 映射、interval/timeout、Production enforcement、显式 opt-out、相同/冲突/未知标准环境变量；Python mutation 覆盖缺失、`Delta`、workload env override，并证明即使重算 reviewed digest，live `Delta` 仍由 exact production setting 拒绝。该轮不改变 POST/CONNECT、durable operation input/outcome、`openai-transport/v8`、`semantic-kernel-json/v10` 或 reviewed manifest `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
- `Cumulative` 仍按 SDK 进程实例累计；Pod/process restart 与新的 `service.instance.id` 会产生 reset。上线必须在真实 Collector/backend 验证 counter/histogram 接受、Collector restart、queue/retry/backpressure、staleness、丢数以及 `rate`/`increase` reset 处理。View 可覆盖 histogram Advice，但不能改变 reader temporality。本地 exporter/validator/static/fake/loopback green 不能替代该生产 Gate。

### 2.72 Explicit default histogram aggregation contract（2026-08-25）

- 继续对照 OpenTelemetry .NET 1.17.0 官方 [`OtlpServiceCollectionExtensions`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/OtlpServiceCollectionExtensions.cs)、[OTLP exporter README](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/README.md) 与 [metric customization guide](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/docs/metrics/customizing-the-sdk/README.md)：OTLP default histogram aggregation 支持 `explicit_bucket_histogram` 与 `base2_exponential_bucket_histogram`，默认 explicit；显式 View 优先于 default aggregation，View 的 explicit boundaries 又优先于 Advice。
- 新增 authoritative `OpenTelemetry:Otlp:MetricDefaultHistogramAggregation`，应用值支持 `ExplicitBucketHistogram`、`Base2ExponentialBucketHistogram` 及标准 snake_case alias。Production required-exporter 模式固定 `ExplicitBucketHistogram`；指数直方图属于不同后端能力、查询和容量合同，只允许非生产，或生产方显式关闭 required-exporter 策略并记录风险。
- 固定 SDK 版本未公开 `MetricReaderOptions.DefaultHistogramAggregation` setter；生产代码不反射私有 API。应用先捕获外部 `OTEL_EXPORTER_OTLP_METRICS_DEFAULT_HISTOGRAM_AGGREGATION`，严格按标准 snake_case 解析并与应用值比较，再把受审应用值规范化为进程内 `IConfiguration` alias 供官方 OTLP adapter 消费。冲突、未知值或 PascalCase 环境值均在 startup validation fail closed，错误不回显输入。
- Kubernetes 仅允许 shared ConfigMap exact 设置 `OpenTelemetry__Otlp__MetricDefaultHistogramAggregation=ExplicitBucketHistogram`；API/Worker role ConfigMap、API/Worker/migration/submission-operation workload 禁止 override，全部 ConfigMap/workload 禁止标准变量。静态 contract、reviewed manifest integration 与 live target acceptance 均覆盖缺失、exponential、role/workload override、标准变量和 reviewed-digest 重算后的 live drift。
- admission wait histogram 依赖 `InstrumentAdvice` 提供 5 秒 timeout 附近的有限 explicit boundaries。production explicit default 使该 Advice 在无显式 View 时继续生效；切换 exponential 会放弃这组显式边界语义。真实 Collector、转换器、backend、dashboard、告警与存储成本仍需现场验收，本地 SDK options/exporter/validator/mutation green 不能证明 production backend 支持。该轮不改变副作用、durable identity、`openai-transport/v8`、`semantic-kernel-json/v10` 或 reviewed replay manifest `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.73 OTLP HTTPS fail-closed transport contract（2026-08-25）

- 对照 OpenTelemetry .NET 1.17.0 官方 [OTLP exporter README](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/README.md) 与 OpenTelemetry Collector [TLS configuration](https://github.com/open-telemetry/opentelemetry-collector/blob/main/config/configtls/README.md)：exporter 支持 HTTP/HTTPS，但 transport security 必须由部署合同显式决定，不能因为 Kubernetes 当前碰巧使用 HTTPS 就让应用 validator 接受生产明文。
- 新增 `OpenTelemetry:Otlp:AllowInsecureEndpoint`，默认 `false`。Production 且 `RequireExporterInProduction=true` 时 endpoint 必须是 HTTPS 且 insecure flag 必须为 `false`；该模式没有 HTTP 例外。非生产或显式 opt-out 时，HTTP 只有配 `true` 才允许，HTTPS 反而拒绝遗留的 `true`，避免 endpoint 漂移时旧风险接受静默放开明文。exporter disabled 时 endpoint/header/insecure flag 均不得残留。
- `AllowInsecureEndpoint` 不是 certificate-validation bypass：它不信任任意证书、不跳过 hostname/SAN、不提供 pinning、revocation 或 mTLS。Kubernetes shared ConfigMap exact 固定受审 Collector HTTPS endpoint 与 `false`，role/workload override 被拒绝；static production contract 与 live target acceptance 都独立检查 exact 值，即使重算 reviewed ConfigMap digest，HTTP 或 `true` 仍返回 `configuration-invalid`。
- integration 覆盖 HTTP opt-in、HTTPS stale opt-in、Production required HTTPS enforcement 和 opt-out；Python mutation 覆盖缺失/HTTP/`true`/role/workload override，以及重算 digest 后的 live drift。当前本地证据不包含真实 Collector TLS handshake、企业 CA、证书链/SAN/过期/轮换/吊销、mTLS、Collector queue/retry/backpressure 或 backend ingest；这些仍是上线阻断项。
- 本轮只收紧 telemetry exporter transport configuration，不改变模型 POST/CONNECT、durable operation input/outcome、`openai-transport/v8`、`semantic-kernel-json/v10` 或 reviewed replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.74 Explicit OTLP compression and transport identity contract（2026-08-25）

- 继续对照 OpenTelemetry .NET 1.17.0 官方 [OTLP exporter README](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/README.md) 与 [`OtlpExporterOptions`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/OtlpExporterOptions.cs)：`OTEL_EXPORTER_OTLP_COMPRESSION` 支持 `none`/`gzip`，真实 exporter option 也公开 compression；成熟生产 agent 不应让未受审进程环境静默覆盖 payload/CPU/latency 合同。
- 新增 authoritative `OpenTelemetry:Otlp:Compression`，支持 `None`/`Gzip` 并显式映射 `OtlpExportCompression.None/GZip`。通用标准变量若存在，必须是受支持值并与应用值一致；冲突或未知值 startup fail closed，错误故意不回显环境值。exporter disabled 时 non-default compression 与 endpoint/header/insecure flag 一样被视为残留传输配置。
- Kubernetes shared ConfigMap exact 固定 `OpenTelemetry__Otlp__Compression=None`。role/workload override、通用和 traces/metrics/logs per-signal compression 变量全部禁止；static contract 与 target acceptance 独立检查 live exact value，即使攻击者重算 reviewed ConfigMap digest，compression drift 仍为 `configuration-invalid`。`Gzip` 是应用支持但当前生产基线未批准的配置迁移，必须重新完成 CPU、latency、payload、Collector capacity/backpressure 与三类 signal 兼容性验收。
- 对照 Collector TLS 配置边界，应用继续拒绝通用/per-signal `CERTIFICATE`、`CLIENT_CERTIFICATE`、`CLIENT_KEY` shadow 环境变量，只列变量名、不回显路径或密钥值。受审入口改为三个应用路径键和自有 `OtlpExporterOptions.HttpClientFactory`：CA-only certificate bundle 进入 `CustomRootTrust`，client leaf-first chain 与独立 private key 匹配，offline context 禁止在线补链；CA private key、重复证书、多私钥、非 PEM、超限输入与 key smuggling 都 fail closed。Kubernetes 已分别 materialize API/Worker OTLP Secret，角色 identity 禁止复用。
- Observability 定向回归当前为 28/28；Python Kubernetes production contract 为 265/265；target acceptance contract 为 52 passed / 5 skipped / 0 failed，新增 reviewed-digest 重算后的 compression drift、role ConfigMap client certificate 和 Worker client key mutation。它们仍不包含真实 Collector TLS handshake、企业 CA、证书轮换/过期/吊销、mTLS、wire compression、queue/retry/backpressure 或 backend ingest。该轮不改变物理模型 POST/CONNECT、durable identity、`openai-transport/v8`、`semantic-kernel-json/v10` 或 reviewed replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.75 OTLP header parsing and shadow configuration contract（2026-08-25）

- 继续对照 OpenTelemetry .NET 1.17.0 官方 [`OtlpExporterOptionsExtensions.GetHeaders`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/OtlpExporterOptionsExtensions.cs) 与 [OTLP exporter specification](https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/protocol/exporter.md)。官方实现先对完整 headers 字符串执行 `Uri.UnescapeDataString`，再按逗号和每项首个等号解析；成熟生产 agent 的 startup acceptance 必须验证 exporter 实际会消费的同一语义表示，不能只检查编码前文本。
- `OpenTelemetry:Otlp:Headers` 成为唯一 authoritative 应用配置，Kubernetes API/Worker 仍只从各自 Secret 的 `otlp-headers` key 注入 `OpenTelemetry__Otlp__Headers`。新增编码前/解码后 16,384 字符、32 项、name 128/value 4,096 限额，拒绝空 entry、缺少等号、非法或大小写重复 name、C0/C1/DEL、surrogate、Unicode line/paragraph separator。空 value 与常见 `Authorization` 允许；所有失败信息只描述规则，不回显 credential/value。
- 为防止 decode 改变 entry/name-value 结构，本项目有意拒绝 percent-encoded comma/equals（`%2C`/`%3D`）。这是 defense-in-depth，接受集比官方 SDK 更严格，不应误写成完全复刻官方宽松行为。transport framing/connection headers、`User-Agent`、`traceparent`/`tracestate`/`baggage` 与所有 `grpc-` 前缀也禁止由配置覆盖。
- 应用启动新增 35 项 shadow transport 环境变量 fail-closed：通用 endpoint/headers/protocol/timeout/insecure/certificate/client-certificate/client-key，以及 traces/metrics/logs 对应变量和 per-signal compression。通用 `OTEL_EXPORTER_OTLP_COMPRESSION` 保留既有“受支持且与应用值一致”合同；Kubernetes 正式基线则禁止包括它和两项 metric reader 变量在内的 38 项标准 OTEL 旁路。target acceptance 即使面对 live ConfigMap 修改后重算 reviewed digest，也独立以 `configuration-invalid` 拒绝 headers/timeout/protocol 等旁路。
- 严格串行回归实际得到 Observability `41/41`、Observability + Kubernetes secret isolation `46/46`、Integration `1008 passed / 357 skipped / 0 failed`、Python discovery `716 passed / 27 skipped / 0 failed`、Kubernetes production contract `268/268`、target acceptance `56 passed / 5 skipped / 0 failed`；attempt-bound artifact `aae28051607b42bca995d4da2f7cb29f` 离线验证为 terminal `passed`。这些 reflection/options/integration 与 Python mutation 证据只证明官方 parser compatibility、startup fail-closed、Kubernetes secret isolation 和 live configuration boundary；它们不证明真实 Collector 收到正确 auth header，也不证明 header rotation/revocation、TLS/mTLS、wire compression、queue/retry/backpressure 或 backend ingest。本轮不改变物理模型 POST/CONNECT、durable identity、`openai-transport/v8`、`semantic-kernel-json/v10` 或 reviewed replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


### 2.76 OTLP loopback wire contract（2026-08-25）

- 继续对照 OpenTelemetry .NET 1.17.0 官方 [`OtlpGrpcExportClientTests`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/test/OpenTelemetry.Exporter.OpenTelemetryProtocol.Tests/OtlpGrpcExportClientTests.cs)、[`OtlpExporterOptionsExtensions`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/OtlpExporterOptionsExtensions.cs) 与 [OTLP exporter specification](https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/protocol/exporter.md)。官方测试捕获真实 headers/body 并以 `grpc-status: 0` 完成成功响应；本项目将该模式扩展为真实 Kestrel TCP loopback、HTTP/1.1 protobuf 与明文 HTTP/2 gRPC 双协议。
- 新测试不替换生产代码或注入 fake exporter，而是直接调用生产 `services.AddAgentObservability(configuration, environment)`，解析真实 `TracerProvider`/`MeterProvider`，创建 Activity/measurement 并执行 `ForceFlush`。这避开 `WebApplicationFactory.WithWebHostBuilder` 在服务注册条件分支之后覆盖配置造成的假阴性，同时仍验证正式 DI/exporter wiring。
- HTTP/protobuf 同时验证 trace `/v1/traces` 与 metric `/v1/metrics`、HTTP/1.1、`application/x-protobuf`、非空 body、URI-decoded `Authorization` 与 tenant header；gRPC 同时验证两个标准 `Export` method path、h2c HTTP/2、`application/grpc`、5-byte frame header 与 big-endian payload length。两种协议都断言 credential 不出现在 protobuf payload。
- unauthenticated gRPC loopback 返回 `grpc-status=16`，测试监听官方 `OpenTelemetry-Exporter-OpenTelemetryProtocol` EventSource，要求 EventId 23 error 出现且诊断 payload 不含配置的 credential value。这证明当前错误诊断边界，不代表所有外部代理、Collector 或日志 sink 都已脱敏。
- 严格串行门禁得到 Observability `44/44`、Integration `1011 passed / 357 skipped / 0 failed`、Unit `1675 passed / 4 skipped / 0 failed`、Python discovery `716 passed / 27 skipped / 0 failed`；Windows Kubernetes Gate 为 kubeconform `22 valid / 0 invalid / 0 errors / 0 skipped`、KubeLinter passed，attempt `41c0d8fea563446e80ab0571620a9771` artifact 为 terminal `passed`。本轮只证明本地 SDK exporter 的真实 socket/wire header、path、payload/frame 与 unauthenticated 诊断脱敏；真实 Collector policy、credential rotation/revocation、TLS/企业 CA/SAN/证书生命周期、mTLS、wire compression、queue/retry/backpressure 与 backend ingest 仍是生产阻断项。本轮不改变 `openai-transport/v8`、`semantic-kernel-json/v10` 或 replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


### 2.77 OTLP Gzip wire contract（2026-08-25）

- 继续对照 OpenTelemetry .NET 1.17.0 官方 [`GZipHttpContent`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/GZipHttpContent.cs)、[`OtlpGrpcExportClient`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/ExportClient/OtlpGrpcExportClient.cs)、[`OtlpGrpcExportClientTests`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/test/OpenTelemetry.Exporter.OpenTelemetryProtocol.Tests/OtlpGrpcExportClientTests.cs) 与 [OTLP exporter specification](https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/protocol/exporter.md)。测试仍通过生产 `services.AddAgentObservability(configuration, environment)` 创建真实 SDK exporter，并在 Kestrel TCP loopback 上执行 trace/metric `ForceFlush`，未替换 fake exporter。
- HTTP/protobuf Gzip 同时覆盖 traces 与 metrics：要求 `Content-Encoding: gzip`、wire body 以 Gzip magic `1f 8b` 开始、解压后的 protobuf 非空，并确认配置的 credential 不进入解压后 payload。
- gRPC Gzip 同时覆盖 traces 与 metrics：要求 `grpc-encoding: gzip`、5-byte frame 的 compressed flag 为 `1`、bytes 1–4 是 compressed payload 的 big-endian 长度、frame body 可 Gzip 解压为非空 protobuf，并确认 credential 不进入解压后 payload。
- Observability 定向回归为 `46/46 passed`。该结果证明当前 OpenTelemetry .NET SDK exporter 在本机真实 TCP wire 上生成了预期 HTTP/protobuf 与 gRPC Gzip framing；它不证明真实 Collector 的 decompression/compatibility，也不证明 CPU、export latency、容量、queue/retry/backpressure、重启或丢数满足生产 SLO。

### 2.78 Durable terminal snapshot authority（2026-08-25）

- 完整 Integration Gate 暴露了 durable Job 读取的真实 TOCTOU：`GetStateAsync` 在锁内看到 `Running` 后返回可变 `ManagedJob`，释放锁到 `Snapshot` 之间本地 fenced-out loser 可能变成 terminal，使 API 暂时暴露尚未通过 `SaveLeasedAsync` 提交的终态。
- durable active lease 的 `GetAsync` 现在在 `SyncRoot` 内 clone `AgentRunJob`，并对同一个 immutable clone 判断 terminal；non-terminal clone 可直接返回，terminal leased projection 则通过 `LoadAuthoritativeTerminalStateAsync` 重读 durable store。store 仍为 `Running` 时隐藏未提交本地终态；store 已有 winner terminal 时标记 lease loss、清除本地 lease、取消 loser 并以 winner snapshot 替换缓存。
- `GetStateAsync` 的 terminal 分支复用同一 authoritative helper；durable `GetEventsAsync` 原本就直接调用 store 的 `LoadEventPageAsync`，不存在同类内存 clone 窗口。
- 后续 `Idempotency-Key` 回归发现第二条 authority 绕路：`TryCreateIdempotentAsync` 已在持久化事务中返回权威 store snapshot，但 `CacheReplayedSubmission` 的 freshness 选择可能用带 lease 的本地 cache 替换 replay response；若 loser 已在 fenced persistence 前形成 terminal，重复 POST 会泄漏未提交终态。durable replay 现在始终返回事务 snapshot，同时允许 process cache 保留正在执行的 leased projection；local/non-durable 行为不变。
- 修复前新测试真实失败为 `Expected Running / Actual Succeeded`。authority 相邻定向 `3/3 passed`，新 replay 竞态独立压力重复 `25/25 passed`；完整 Integration 为 `1024 passed / 357 skipped / 0 failed`（1381 total），Unit 为 `1675 passed / 4 skipped / 0 failed`。这些证据不等于真实 SQL Server、多 Worker、网络分区、HA/failover 或 exactly-once 外部副作用验收；生产 Gate 仍必须在真实 durable store 上注入 lease loss、winner/loser 交错、幂等 replay 与进程故障。

### 2.79 Authority-only Job read surface（2026-08-25）

- 调用面审计确认生产 `AgentJobsController` 的查询、SSE 预检/轮询和事件分页均使用 `GetAsync`/`GetEventsAsync`；公开同步 `Get`/`GetEvents` 只被测试调用。
- 这两个同步入口只读取 `_jobs` process-local cache。在 durable 模式下，它们不会执行 SQL reload、leased terminal authority 检查或 store event paging，因此即使当前 Controller 没有误用，未来同程序集或外部调用者也可能重新暴露未提交/stale projection。
- 本轮先增加 public API-surface 反射回归；修复前真实失败并列出 `Get` 与 `GetEvents`。随后移除公开同步入口，将 local snapshot/event 读取收窄为 `private GetLocalSnapshot`/`GetLocalEvents`，non-durable 的异步 API 仍复用这些 helper，durable 调用面只能选择 authority-aware async API。
- 定向结果为 surface `1/1 passed`、`AgentJobStoreTests 14/14 passed`、`DurableAgentJobManagerTests 78/78 passed`；完整 Integration 为 `1024 passed / 357 skipped / 0 failed`（1381 total），Release build `0 warnings / 0 errors`。这证明 API surface 与本地回归，不替代真实 SQL、多进程、网络分区或 failover 验收。

### 2.80 Retry submission idempotency（2026-08-25）

- 继续对照 [LangGraph durable execution](https://docs.langchain.com/oss/python/langgraph/durable-execution)、[LangGraph checkpoint](https://github.com/langchain-ai/langgraph-checkpoint)、[Temporal durable execution](https://docs.temporal.io/) 与 [Temporal .NET SDK](https://github.com/temporalio/sdk-dotnet)：可恢复 workflow 必须使用稳定 operation identity，重试时把确定性决策与外部副作用分开，并把未知结果视为需要查询/对账的 at-least-once 边界。这里只借鉴 identity、durability 与 idempotency 原则，不声明 API、状态机、history 或 wire compatibility。
- `POST /api/jobs/{jobId}/retry` 现在接受可选 `Idempotency-Key`，以 `parentJobId + semantic AgentRunRequest` 生成 fingerprint。服务端只持久化 SHA-256 digest；相同 key/父 Job/请求返回同一个 child Job，并用 `Idempotency-Replayed: false|true` 区分首次提交与重放。相同 key 绑定不同 parent/request 返回 `409`，非法或多值 header 返回 `400`，queue full 精确返回 `429 + Retry-After: 30`，admission unavailable 返回 `503`；无 key 的兼容行为不变。
- local/file 模式用 `_submissionLock` 线性化 key ledger 与 child create；durable 模式继续以 `TryCreateIdempotentAsync` 的 SQL 事务作为跨实例唯一 authority。store/admission/queue failure 不得留下伪 ledger 或 child cache，durable replay 只返回事务 snapshot，不允许 process cache 提升为未 fenced 持久化的状态。
- endpoint/file 回归覆盖同父并发等价请求、跨父冲突、非法/多值 header、file restart 重放、raw key 不落盘与真实 queue-full HTTP 映射；durable 回归覆盖跨 Manager 并发、跨父原子冲突、create commit 前故障与 admission failure 无残留。定向结果为 endpoint `46/46 passed`、durable/lifecycle `109/109 passed`；完整 Integration 为 `1024 passed / 357 skipped / 0 failed`（1381 total），Unit 为 `1675 passed / 4 skipped / 0 failed`，Release build `0 warnings / 0 errors`。
- 该合同只提供 retry submission 的稳定 child identity，不提供模型/Git/process/container 外部副作用 exactly-once。生产仍必须在真实 SQL Server、至少两个 API/Worker 实例、网络断连、响应丢失、`KILL SPID`、failover 与 queue saturation 下证明一个 child、一个 `false`、其余 `true`，并证明 conflict/admission/store failure 不产生 ledger；本地 in-memory/file/fake 回归不能替代。

### 2.81 Retry submission rate-limit parity（2026-08-25）

- 继续对照 ASP.NET Core 官方 [rate limiting 文档](https://github.com/dotnet/AspNetCore.Docs/blob/main/aspnetcore/performance/rate-limit.md) 与 [`EnableRateLimitingAttribute`](https://github.com/dotnet/aspnetcore/tree/main/src/Middleware/RateLimiting)：named policy 只有显式应用到 endpoint 才生效，global limiter 与 endpoint policy 是不同边界。成熟生产 agent 必须按“会创建新 durable work”的语义统一保护入口，而不能只保护 URL 名称看起来像 create 的 endpoint。
- 审计发现 `POST /api/jobs` 已启用 `job-submission`，但同样创建新 child Job 的 `POST /api/jobs/{jobId}/retry` 原先只受 global limiter 保护。调用者可对终态 parent 使用不同 idempotency key 持续 retry，绕过专用 `JobSubmissionPermitLimit`，给 admission、SQL ledger、队列和 Worker 容量施压。
- retry endpoint 现在显式使用同一个 `[EnableRateLimiting("job-submission")]`。两条 endpoint 复用既有 credential resolver/partition：current credential 在 create 消耗 permit 后 retry 返回 `429 + Retry-After`；next credential 的 retry 仍进入 Controller并对随机 Job 返回 `404`，证明 policy 共享而 credential quota 隔离。定向 `ApiSecurityEndpointTests` 为 `7/7 passed`；严格串行完整回归为 Unit `1675 passed / 4 skipped / 0 failed`（1679 total）、Integration `1025 passed / 357 skipped / 0 failed`（1382 total），Release build `0 warnings / 0 errors`。
- 该回归只证明单进程 ASP.NET Core middleware wiring，不证明 Ingress/API gateway 或多副本具有 distributed quota。上线仍必须从集群外测量 create/retry 合并吞吐、per-process 线性扩容、Pod 重启窗口与代理 source identity；需要 deployment-wide/tenant quota 时必须使用受信 principal 和外部分布式 limiter。本轮不改变 retry fingerprint/SQL transaction、`openai-transport/v8`、`semantic-kernel-json/v10` 或 replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.83 Workspace physical side-effect durable dispatch（2026-08-25）

- 对照 OpenAI Codex 的 [sandbox](https://github.com/openai/codex/blob/main/docs/sandbox.md) / [exec policy](https://github.com/openai/codex/blob/main/codex-rs/execpolicy/README.md)、Gemini CLI 的 [checkpointing](https://geminicli.com/docs/cli/checkpointing/) / [sandbox](https://github.com/google-gemini/gemini-cli/blob/main/docs/sandbox.md)、[SWE-agent trajectory](https://swe-agent.com/latest/usage/trajectories/) 与 [OpenHands runtime security](https://docs.openhands.dev/modules/usage/runtimes/security)：生产 Agent 必须把执行前授权、runtime 隔离、durable recovery state、物理副作用证据和审计轨迹分层；任一单层都不能宣称 exactly-once。
- Git workspace create/remove/branch delete 现在各有独立 dispatched checkpoint。dispatch 发生后禁止盲重试；takeover 只能读取 worktree registration、repository/root、branch ref、HEAD、status 和 frozen branch object ID，再进行 fenced state convergence。branch delete 使用 compare-delete，不按名称无条件删除。
- 物理 create 成功但 marker 写入取消时保留 `GitWorktreeCreateDispatched`，由 exact clean Git evidence 恢复；Restricted-copy markerless incomplete creation仍进入人工恢复。新增 fake fault injection 与真实 Git CLI cancellation 回归，均断言不发生第二次 create，且 marker temp 不残留。
- SQL schema 将 workspace state 扩展为 `0..8`，并以 `WITH CHECK` 重建/信任 `State`、`MarkerState`、`Lifecycle`、`CleanupIntent` 四个约束。legacy Git cleanup 没有 frozen branch object ID 时以 `51031` fail closed 并依赖外层 transaction 回滚；不得用 `BaseHeadSha` 补造清理 generation。
- `ManualRecovery` reason 至少覆盖 `git-worktree-creation-outcome-unverified`、`git-worktree-creation-command-failed`、`git-worktree-creation-unverified`、`git-worktree-removal-outcome-unverified`、`git-worktree-removal-command-failed`、`git-branch-deletion-outcome-unverified`、`git-branch-deletion-command-failed`。Worker 不得自动清除或回退状态；人工处置必须保留 SQL row、marker、worktree registration、branch ref/object 与日志。
- 本地 Git CLI/fake/static/configured tests 只证明确定性代码路径；未配置真实 SQL Server 的 configured tests 会 skip。上线前仍需真实 SQL + 两个以上 Worker + RWX/CSI 下强杀 Worker/Pod/节点，覆盖 dispatched 前后、marker rename、worktree removal、branch compare-delete、lease takeover、schema migration crash/rollback 与旧/新 binary 禁止混跑。

### 2.84 Docker mTLS snapshot v3 custody/reaper（2026-08-26）

- 继续对照 OpenAI Codex 当前 [`arg0` janitor](https://github.com/openai/codex/blob/main/codex-rs/arg0/src/lib.rs)、Docker 官方 [mTLS 保护建议](https://docs.docker.com/engine/security/https/)、.NET runtime 的 [Unix `FileStream` 实现](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/IO/Strategies/FileStreamHelpers.Unix.cs) 与 [`FileShare`/Unix advisory-lock 边界讨论](https://github.com/dotnet/runtime/issues/52700)：成熟 Agent 的 crash-residue cleanup 不能只按目录年龄递归删除，必须由进程生命周期 lease、可验证 owner incarnation、有界枚举与 fail-closed layout 共同授权。Codex janitor 的核心是只有在取得 wrapper lock 后才删除；本项目因目录包含 mTLS private key，额外加入 root coordinator、PID/start-time/session marker、严格权限和 operator-visible quarantine 语义。
- namespace升级为`docker-tls-snapshots-v3`，避免reaper自动采用或删除旧v2目录。root exact控制文件为`.custody.lock`；实例名为`tls-v1-{pid}-{processStartUtcTicks:x16}-{64 lowercase hex nonce}`，exact布局为`owner.lock`、`ca.pem`、`cert.pem`、`key.pem`。`owner.lock`冻结protocol、PID、进程启动ticks、session ID、nonce与created ticks，并以`FileShare.None`持有到Dispose或进程退出。
- `.custody.lock`串行化枚举、reap与create。root最多保留256个snapshot实例，且容量检查在新建前预留一个slot；reaper仅处理至少5分钟的目录，先以PID+启动时间（Windows可用时再比对session ID）抵抗PID reuse，再要求owner独占custody。live、too-young或仍持锁目录保留；安全partial creation residue可以删除；future timestamp、malformed/unknown owner metadata、ACL/mode drift、额外entry、oversized文件、link/reparse或root容量漂移全部保留并阻断创建。
- Unix root/实例目录严格`0700`，PEM/`owner.lock`严格`0400`，`.custody.lock`严格`0600`。Windows root/实例目录仍为current SID owner与protected exact DACL；PEM/`owner.lock`对普通owner仅`Read|Synchronize`，`.custody.lock`给owner full control，SYSTEM/Administrators保留`FullControl`。`ResolveSnapshotAndVerify()`每次重复验证root、custody、owner lease、exact四项布局和证书/私钥identity；Dispose与首次lazy Resolve由同一实例锁串行化，避免初始化/清理竞态遗留目录。
- 定向回归现为`45/45 passed`，覆盖真实Windows child PowerShell持有lease后被强杀、active lease保留/释放后删除、PID reuse、live incarnation、partial residue、malformed metadata、权限与root custody漂移、future/too-young时间、oversized owner、unexpected entry、并发reaper、256目录容量、v2不采用，以及Dispose/首次Resolve竞态。容量测试同时发现并修复了原实现“已有256个目录时仍可创建第257个”的slot预留缺陷。
- 必须保留边界：same service SID/admin仍可修改parent或替换文件；Unix advisory/file-share lock不抵御同UID恶意非协作进程；malformed/unknown residue会按设计保留并阻断新snapshot，需要operator在停机并证明ownership后精确处置；5分钟门槛意味着crash后不会立即清理；Dispose cleanup仍是best-effort；TLS probe与Docker CLI仍为两条连接；真实Windows服务SID、remote mTLS daemon、EDR/杀软、SID轮换和主机崩溃现场Gate尚未完成。本轮不改变`openai-transport/v8`、`semantic-kernel-json/v10`或replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
- 2026-08-26严格串行完整Gate：Release build `0 warnings / 0 errors`；Docker TLS provider定向`45 passed / 0 failed / 0 skipped`；Unit `1713 passed / 4 skipped / 0 failed`（1717 total）；Integration `1035 passed / 368 skipped / 0 failed`（1403 total）；repository text hygiene `683 files`、`dotnet format --verify-no-changes`（583 files、0 changed）、Replay preflight与manifest hash复核、Kubernetes render/strict schema/security lint、Kubernetes production contract及release pushed-digest contract全部通过。Kubernetes attempt为`1a07825deef642a08409df3c21c1583a`，6-file artifact为terminal `passed`。这些结果证明本地仓库合同回归为green；368个Integration skip仍包含未配置的真实SQL/Docker或平台现场Gate，不能计为生产验收。

### 2.87 Docker sandbox effective-runtime evidence（2026-08-26）

- 官方参考只用于提炼边界，不构成兼容声明。OpenAI Codex Linux sandbox 在启动时探测 enforcement capability，并区分可用/不可用的 sandbox feature；Gemini CLI 把 Seatbelt、Docker/Podman 等隔离实现与 approval 分开；OpenHands Runtime 与 SWE-agent 都把代码执行放入独立 Docker runtime。对本项目的生产结论是：配置、inspect 和命令行参数只能证明意图，必须让被限制的 child 自行读取真实进程、mount、cgroup、network 与文件权限状态，并把失败映射为非零退出。
- 新增 `CodingAgent.CommandCapture sandbox-probe`，schema 为 `coding-agent-sandbox-runtime-probe/v1`。它对 `/proc/self/status`、`/proc/self/mountinfo`、`/proc/self/cgroup` 与 cgroup v2 文件执行 bounded strict-UTF-8 读取，拒绝 NUL、重复/畸形键和越界 cgroup path；输出只含固定结构与低基数 `failedChecks`。
- probe exact 验证 UID/EUID/GID/EGID=`1654`、`NoNewPrivs=1`、seccomp mode 2、四组 capability 全零、只读根、128 MiB `rw,nosuid,nodev,noexec` tmpfs、1 GiB memory、swap 0、128 PIDs、1000 millicores、loopback-only、`/workspace`/`/tmp` 可写，以及 capture artifact enumeration/result-root write 均被拒绝。
- mandatory Docker acceptance 增加第 7 个测试 `SandboxRuntimeProbe_EnforcesEffectiveChildBoundary`。测试经 production Docker backend dispatch并durable reconcile，在 probe 成功后生成no-replace `coding-agent-docker-sandbox-runtime-evidence/v1`，随后仍必须完成 container/result/cache volume cleanup；只有整项TRX成功才允许最终acceptance通过。evidence绑定instance/resource token、daemon ID、exact image reference/local image ID、`command-execution/docker/v5`、`codingagent-command-capture/v1`与probe。
- `validate_docker_acceptance.py` 升级为 `coding-agent-docker-acceptance-evidence/v4`，对 expected-test manifest、TRX、image inspect、runtime evidence 实施 bounded/no-symlink/no-BOM/no-NUL/strict-UTF-8/duplicate-property/unknown-property校验，并把四项输入的byte length与SHA-256写入最终报告。release static validator现在还强制runtime output path、image/daemon绑定、container user与全部resource参数；mutation tests证明删除或漂移任一值都会失败。
- 这轮参考 [OpenAI Codex Linux sandbox](https://github.com/openai/codex/blob/main/codex-rs/linux-sandbox/README.md)、[Gemini CLI sandbox](https://github.com/google-gemini/gemini-cli/blob/main/docs/cli/sandbox.md)、[OpenHands Runtime](https://github.com/OpenHands/OpenHands/blob/main/openhands/runtime/README.md) 与 [SWE-agent Docker](https://github.com/SWE-agent/SWE-agent/blob/main/docs/installation/docker.md)。本项目没有采用它们的 policy wire format，也没有宣称 runtime、approval 或 protocol 兼容。
- 2026-08-26 本地完整复核：Release build `0 warnings / 0 errors`；Unit `1714 passed / 4 skipped / 0 failed`（1718 total）；Integration `1064 passed / 369 skipped / 0 failed`（1433 total）；Python discovery `727 passed / 27 skipped / 0 failed`（754 total）；format verify、Replay production contract、release pushed-digest validator、replay manifest hash与repository text hygiene `687 files`通过。当前Windows主机没有Docker CLI/daemon，也没有Bash或可用WSL distribution，所以7个真实Docker测试为skip，actionlint/ShellCheck本轮未重跑；不得描述成runtime Gate green。
- 当前强依赖GitHub `ubuntu-24.04`/Linux cgroup v2的首次真实证据。remote mTLS Docker、目标Worker、rootless daemon、SELinux/AppArmor、daemon restart/image prune、生产CNI/volume、SIGKILL/断连和长时间容量仍是P0/P1现场验收；在这些完成前继续保留“尚未完全生产就绪”的结论。

### 2.88 OTLP CA-only mTLS、角色身份隔离与 target init runtime evidence v6（2026-08-26）

- 本轮直接对照 OpenTelemetry .NET 1.17.0 官方 [`OtlpCertificateManager`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/OtlpCertificateManager.cs) 与 [`OtlpSecureHttpClientFactory`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/OtlpSecureHttpClientFactory.cs)。官方 CA path loader 使用 `X509Certificate2.CreateFromPemFile`，会尝试寻找匹配 private key；这不适合生产中正常的公开 CA-only PEM。结论不是把 CA private key 塞进 Secret，而是由应用覆盖 exporter `HttpClientFactory` 并显式建立 custom trust。
- 自有 secure factory 对 CA/client/key 做 strict UTF-8 与有界读取；CA bundle 只允许唯一公开 certificate，client bundle 最多 16 张且必须 leaf-first，key 文件只能有一个受支持 private-key PEM block，leaf/key 必须匹配。server validation 使用 `CustomRootTrust`、禁用 certificate downloads、要求 server-auth EKU 与 hostname/SAN；client intermediate 通过 `SslStreamCertificateContext.Create(..., offline: true)` 装载。handler 关闭 redirect、cookie、proxy、default credentials、pre-auth、自动解压，只允许 TLS 1.2/1.3，并随 HttpClient 释放证书。初始化异常不回显路径或 secret。
- 真实 Kestrel socket/TLS integration 同时覆盖 HTTP/protobuf + HTTPS HTTP/1.1 与 gRPC + TLS HTTP/2。无 client certificate 时握手失败；正确 CA、leaf-first intermediate chain、client key、custom header 与 `ForceFlush` 时 Collector 端观察到 client identity 和非空 protobuf。该证据不是 fake handler，但仍是本地临时 PKI/test server，不代表目标 Collector、企业 CA、吊销/轮换、CNI、queue/retry/backpressure 或 backend ingest 已验收。
- Kubernetes 现在使用三套 versioned immutable Secret：Docker Worker TLS、API OTLP TLS、Worker OTLP TLS。source 只挂给 UID:GID `1654:1654` 的 initContainer；应用只读挂载 `medium: Memory` snapshot，三个文件必须 regular non-link、owner `1654:1654`、mode `0400`。API/Worker OTLP identity 不得复用，CA PEM 不得含 private key，轮换必须新建 versioned object 并 rollout。
- target acceptance 升级为 `coding-agent-kubernetes-target-acceptance/v10`：除 exact 绑定三个 TLS Secret 外，还逐 Pod 核对所有 materializer 的 `initContainerStatuses` 数量/顺序/名称、`restartCount=0`、空 `lastState`、唯一 `terminated`、`exitCode=0`、`reason=Completed`、`signal=0`、批准 application digest 与 SHA-256 runtime `imageID`。waiting/running/ambiguous/extra/missing/drift 全部 fail closed。它仍是只读 snapshot，不验证 source Secret 内容、真实 CNI/CSI、Collector 服务端策略或长期轮换。

## 3. 上线前 P0 阻断项

1. **真实 SQL 故障注入**：至少覆盖多 Worker 原子 claim、`KILL SPID`、lease expiry/takeover、fencing 拒绝旧 Worker、schema/permission 漂移，以及 drain 后 requeue/recovery 的真实事务结果。
2. **Git/Docker/workspace副作用 journal**：正式源码 patch-set、Developer journal/result、cleanup custody、worktree verifier、审批 cherry-pick与 Docker fixed-command lifecycle v5/capture v1已覆盖各自代码切片；Docker现有切片包含 exact mount/environment/network/container identity、verified result-volume receipt与 orphan volume cleanup，但通用 Docker lifecycle、Host process、证据已丢失资源和剩余 workspace lifecycle仍缺完整 receipt/verify。真实 SQL + Git + Docker daemon +多 Worker + RWX上仍须注入 guard loss、client crash、daemon restart/image prune、artifact tamper、result-volume权限/expiry/orphan cleanup与 cleanup中断；Git profile 还须在目标 OS/temp volume 注入 root 创建各阶段 SIGKILL、并发 reaper、PID reuse、节点断电与跨版本 namespace 运维；无法证明已执行或未执行时进入 ManualRecovery。
3. **真实 sandbox验收**：Production 配置已强制 dotnet 使用 isolated backend，但这只是 admission contract。application/sandbox双镜像仍须分别 publish/scan/sign，对 exact pushed sandbox digest在真实 mTLS daemon验证 Engine ID drift、exact mount/environment/network/container identity、read-only rootfs与 resource limits、client crash/disconnect、daemon restart/image prune、running/exited/dead、capture supervisor failure、artifact tamper/reader failure、result-volume权限/expiry/orphan cleanup、rootless/SELinux/AppArmor、timeout/cancellation与 Kubernetes takeover。必须证明 Running不重发、Exited/dead只凭 verified artifact恢复、daemon logs永不作为 receipt、capture supervisor与identity冲突进入人工恢复。当前环境尚未完成这些真实验收，不能由 fake runner、skipped test或静态配置代替。
4. **Kubernetes 验收**：仓库内固定版本的 render/strict schema/security lint、kind API Server admission 与 schema v8 target-cluster read-only acceptance tooling 已落地，包含 protected API Server/CA/NetworkPolicy digest expectation、strict static-JWT kubeconfig audit、stable private input snapshot、dedicated-Linux/procfs handle binding、empty-based child environment allowlist、effective subject/JTI、required/forbidden RBAC、Namespace UID、OCI/route/config digest、rollout/EndpointSlice/PDB/Event/health snapshot、owner marker + exclusive flock + PID/start-ticks/boot-ID stale-runtime reaper、dirfd/no-follow/handle-postcondition cleanup-before-pass、owner-marker-last、atomic no-replace evidence publication、raw-path validation、post-semantic stable reread 与 duplicate-evidence rejection；Windows 生产入口 fail closed。但本机未执行真实 target acceptance，Linux-only handle/publication/dirfd/flock/reaper tests也未在此环境真实运行。还须处理目标 signer header 实机兼容、`stat/open -> unlinkat/rmdirat` 非 conditional-delete、same-UID hostile process、外部 ServiceAccount/RBAC cleanup 最终保证，并在目标 runner 完成真实 SIGKILL、断电、reboot、共享 volume、跨版本演练，在目标集群完成 server-side dry-run、Pod Security/admission webhook/CNI/RBAC/Secret Store 负向测试、external Ingress/LB 与真实 kubelet probe、SQL failover、OTLP backpressure、Pod kill/eviction/node failure、SIGTERM/SIGKILL drain、mixed-version rollout、PDB/termination、Secret 轮换、NetworkPolicy、RWX/CSI takeover；只读 snapshot、kind 或 skipped test都不能替代。
5. **事件生命周期与容量**：只读 retention candidate plan 与加密 archive/read-only verifier v1 已落地；仍须在真实数据量下验证启动投影、SSE page latency、索引/执行计划、storage growth、真实 SQL trajectory/archive baseline，并完成 snapshot 一致性、immutable copy、隔离 restore writer/semantic compare、离线 delete 审批/审计和回滚。
6. **供应链**：仓库已配置 dependency/format/build/mandatory-SQL/mandatory-real-Docker-lifecycle Gate、checksum-pinned ShellCheck、Ubuntu Snapshot 与 exact pushed-digest package manifest Gate、SBOM/provenance、digest scan、OIDC Cosign sign/verify 和不可变 Action pin；仍须在真实 GitHub/GHCR 环境验收 snapshot 网络安装、两个 fresh builder 的 digest equality、exact-digest manifest 提取、branch/tag protection、environment approval、OIDC identity、attestation/transparency、签名策略与回滚演练。
7. **LLM provider、企业代理与模型目录生产故障注入**：本地真实 socket/OpenAI SDK/Semantic Kernel 已覆盖 500、429、完整 POST 后断连、redirect、dropped CONNECT、畸形 response、发送前 request-body hard limit、process-shared request-buffer admission/growth、SDK 缓冲前 response-body hard limit、取消和不受信 HTTPS proxy，并证明受控单次物理 POST/CONNECT；下一步必须在目标环境覆盖真实 provider request/billing audit、受信企业 TLS proxy、proxy failover、DNS/TLS/CNI/NetworkPolicy、长时间连接池、Pod restart，以及 Prompt/SDK/response/GC/cgroup/OOM 的真实容量压力。验证 process-shared request/response admission 的 `coding_agent.openai_request_buffer.bytes_reserved`、`coding_agent.openai_request_buffer.bytes_queued`、`coding_agent.openai_request_buffer.waiters`、`coding_agent.openai_request_buffer.admission_rejections`、`coding_agent.openai_request_buffer.admission_wait`、`coding_agent.openai_response_buffer.bytes_reserved`、`coding_agent.openai_response_buffer.waiters`、`coding_agent.openai_response_buffer.admission_rejections`、`coding_agent.openai_response_buffer.admission_wait`，以及 request/response body-limit 指标、LLM slots、request abandonments 与 durable `Indeterminate/ManualRecovery` 禁止 resend；loopback/fake/static/synthetic 不得替代该 Gate。
8. **Submission admission 与 readiness aggregate 真实多副本验收**：在真实 SQL Server 与至少两个 API Pod 注入 query timeout、`KILL SPID`、连接池/线程池耗尽、同步阻塞 source/check、忽略 cancellation、阻塞 callback、迟到 `Open`/Healthy、SQL failover、OTLP 背压与 Pod kill；证明 admission 每副本5秒 fail closed、readiness aggregate每副本6秒发布503、kubelet 7秒 transport timeout与10秒cadence分层，每进程各自只保留一个物理 refresh/aggregate、settlement前不重发、迟到结果不发布、恢复后状态单调。核对 admission五项和 readiness四项低基数指标，按 `service.instance.id` 验证各自 current-state 生命周期、逐副本冻结/重开、摘流、一次只重启一个Pod及旧远端调用 settlement；同时在真实 kubelet/CNI/Ingress 下验证 `/health/ready` 10/7/3/1 的 p95/p99 与 timeout 分布。静态 Kubernetes contract、in-memory source 和本地 timing test 不得替代。

## 4. 不能宣称的事项

在真实依赖与故障注入完成前，不得宣称：

- provider 调用、命令、文件、Git 或 Docker 副作用 exactly once；
- SQL 多节点接管已验证；
- Docker/Kubernetes 部署已验证；
- Host Git 已获得与独立 sandbox 等价的隔离，或 `git-hardened/v1` 能替代 OS/container sandbox；
- Exited/dead container 可从 daemon logs 自动恢复为 Completed，或 daemon logs 是 authoritative receipt；
- 当前系统“完全生产就绪”；尤其不能把本地 Git guard 测试、fake coordinator 测试或 `200 skipped` SQL/Docker 测试当作真实 SQL + Git + 多 Worker/RWX kill gate 已通过。

## Current replay tuple 与运行时 TLS 边界

- 当前 replay tuple固定为 durable command schema `8`、environment schema `2`、Docker descriptor `command-execution-environment/docker/v11`、target schema `6`与 `command-target-environment/v6`。reviewed manifest raw bytes的 SHA-256固定为 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。durable schema `7` + Docker v10 + target schema `5`/`command-target-environment/v5`以及 durable schema `6` + Docker v9 + target schema `4`/`command-target-environment/v4`仅允许 terminal historical/read-only；current Worker不得领取或接管使用任何 historical tuple的 active operation。
- Docker v11把 CA bundle解释为 unordered trust-set，把 client certificate chain解释为 ordered leaf-first verified chain；第一个 client certificate必须与 private key匹配，并绑定 client leaf DER与 public-key SPKI digest。private-key bytes不进入 durable hash，Docker CLI只消费进程生命周期内创建的 private read-only regular-file snapshot。snapshot root固定为版本化 `docker-tls-snapshots-v3`：root只允许`.custody.lock`与最多256个`tls-v1-{pid}-{processStartUtcTicks:x16}-{64-lowercase-hex nonce}`实例目录；实例exact布局为`owner.lock`、`ca.pem`、`cert.pem`、`key.pem`。`.custody.lock`以排他lease串行化reap/create，`owner.lock`以`FileShare.None`持有到provider Dispose/进程退出；reaper只在目录至少5分钟、PID+精确进程启动时间（Windows可用时再比对session ID）证明incarnation已失效、且能取得owner独占custody后删除，也可清理满足安全partial布局且无owner marker的中断创建；live、too-young或仍持锁目录保留，future timestamp、malformed/unknown metadata、权限/布局/容量漂移全部fail closed。v2 namespace不被v3自动采用或删除。Unix root/实例目录为`0700`、PEM/`owner.lock`为`0400`、`.custody.lock`为`0600`；Windows root/实例目录使用owner=current SID的protected exact DACL，PEM/`owner.lock`只给普通owner `Read|Synchronize`，`.custody.lock`给owner full control，SYSTEM/Administrators保留`FullControl`。每次解析在读取前后重新验证权限、regular non-reparse exact布局、证书/私钥语义与identity。v11还要求daemon server leaf DER SHA-256与server public-key SPKI SHA-256双pin；TLS probe失败时Docker CLI invocation为零。当前限制必须保留：同一服务SID/admin仍是信任边界；Unix advisory/file-share lock不能抵御同UID恶意非协作进程；未知或畸形residue会保留并阻断新snapshot，需operator处置；5分钟门槛意味着crash后不会立即回收；Dispose cleanup仍为best-effort；probe与Docker CLI仍是两条TLS连接；真实Windows服务SID+remote mTLS daemon现场验收仍未完成。
- Kubernetes TLS 输入必须来自三套角色隔离的 versioned immutable Secret：Docker Worker、API OTLP 与 Worker OTLP。API/Worker OTLP identity 不得复用，CA PEM 只能含公开 certificate。source 只挂给 non-root initContainer；materializer 以 UID:GID `1654:1654` 写入 `medium: Memory` snapshot，并验证 `ca.pem`、`cert.pem`、`key.pem` 为 `1654:1654`、mode `0400` 的 regular non-link files。应用只读挂载 materialized 目录，不直接挂载 source Secret；轮换必须创建新版本对象并 rollout。
- target-cluster read-only acceptance schema `coding-agent-kubernetes-target-acceptance/v10` exact 绑定 Docker/API OTLP/Worker OTLP 三个 Secret expectation，并验证 materializer init runtime terminal status、批准 image 与 SHA-256 imageID；这只能证明 snapshot 时已运行成功，不能证明 Secret 内容、Collector auth/revocation、CNI/CSI 或长期稳定性。
- real cluster gate 除四个 server-side dry-run admission 输入外，还必须在 kind 的真实 kubelet 上运行隔离 TLS materialization probe；evidence schema 为 `coding-agent-kubernetes-cluster-admission/v3`，且 `runtimeTlsMaterializationProbe=true`。独立artifact lifecycle使用 `coding-agent-kubernetes-cluster-admission-artifacts/v1`，并要求attempt-bound terminal state、逐文件length/SHA-256、递归kind log安全扫描、cleanup evidence、workflow finalizer与fail-closed专用upload。该 probe 不启动 production Worker，不验证证书语义，也不验证 production CNI/CSI；因此不能替代真实生产集群或真实远程 Docker mTLS 验收。

### 2.82 Durable run-attempt absolute deadline（2026-08-25）

- 本轮继续对照生产级 durable agent/workflow 的官方实现与文档：Temporal 将 `Schedule-To-Close Timeout` 定义为覆盖一次 Activity execution（包括 retries）的总时限，而 `Start-To-Close Timeout` 只约束单次 attempt；OpenAI Agents Python 的 [`RunState`](https://github.com/openai/openai-agents-python) 用于暂停/恢复 run state，恢复不能凭空赠送新 turn/run budget；LangGraph 的 [durable execution](https://github.com/langchain-ai/langgraph) 通过 checkpoint/resume 重放工作流，但普通进程 timeout 本身不等于跨 Worker takeover 的数据库权威绝对期限。对本项目的结论是：本地 `CancellationToken`/timer 只能尽快停止当前进程，不能成为 durable deadline 的唯一授权者。
- `AgentRunAttempts` 在首次 prepare 的同一 SQL statement 中使用一次冻结的 `SYSUTCDATETIME()` 生成 `StartedAt` 与 `DeadlineAt`，并持久化 `MaxRunDurationSeconds`。后续 attach、lease takeover、Worker restart 或配置增大只读取该值，不能延长整次 attempt。其语义对应跨 retries/takeover 的 total execution budget，而不是每次物理调用重新计时。
- Action dispatch 的最后授权位于 `Prepared -> Dispatched` SQL transition：有效 lease/fence/running attempt 仍需满足 `DeadlineAt > @Now`；SQL error `51046` 映射为 `ActionJournalDeadlineExceededException`。LLM authorization 由 `TR_AgentRunAttempts_EnforceLlmDispatchDeadline` 在 `AuthorizedLlmDispatches` 增量时检查 `DeadlineAt <= SYSUTCDATETIME()`，SQL error `51045` 映射为 `DurableOperationDeadlineExceededException`。Orchestrator 将明确的 pre-dispatch rejection 收敛为 `TimedOut`，而不是 lease loss、未知副作用或可重试 provider failure。
- deadline 只禁止新的 physical dispatch。已经 dispatch 的 raw observation、verification、reconciliation，以及 run finalization、workspace/source cleanup 和 retention 必须继续允许，以免 timeout 反而制造永久悬挂；已授权但结果未知的外部副作用仍走 `Indeterminate`/`ManualRecovery`，严禁因为 timeout resend。
- 进一步审计发现原 schema 曾先 `COMMIT TRANSACTION`、再 `CREATE OR ALTER TRIGGER`，在线升级存在列/预算已发布而 LLM deadline trigger 尚未可用的短窗。现在 trigger 与 `DeadlineAt`/budget 变更位于同一显式 transaction，利用同一 `sqlcmd` session 跨 `GO` 保持 transaction，并在 trigger batch 后 commit。Microsoft SQL Server 要求 `CREATE TRIGGER` 位于 batch 首语句；`GO` 是客户端 batch separator，不是 T-SQL transaction boundary。静态合同锁定 `BEGIN TRANSACTION < trigger < COMMIT TRANSACTION`，防止未来重排重新引入窗口。
- 新增真实 SQL configured migration regression：先在当前 schema 中准备逾期 attempt、移除 trigger，再逐 batch 重放 reviewed migration 到“trigger 已创建、尚未 commit”；第二 session 的旧式 counter update 必须因 schema lock 得到 `1222`，commit 后同一 update 必须由 `51045` 回滚且 authorized count 保持零。当前主机没有真实 SQL Server，因此该 case 与其他 configured SQL case 均为 skipped；只有静态顺序合同实际执行，不能宣称多 Worker 在线 migration、`KILL SPID`、network partition、Always On/failover 或 rollback Gate 已完成。
- 本轮不改变 endpoint、durable payload、operation identity、replay tuple 或 transport/handler：继续使用 `openai-transport/v8`、`semantic-kernel-json/v10`，reviewed replay manifest SHA-256 仍为 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。deadline 与 migration 原子性是授权边界强化，不得通过 relabel 旧 durable row 或重发外部副作用实现。
- 2026-08-25 本轮严格串行验证：Release build `0 warnings / 0 errors`；Unit `1678 passed / 4 skipped / 0 failed`（1682 total）；Integration `1027 passed / 361 skipped / 0 failed`（1388 total）；repository text hygiene `683 files`、`dotnet format --verify-no-changes` 与 Kubernetes attempt `41c0d8fea563446e80ab0571620a9771` 的 6-file terminal artifact contract 均通过。361 个 Integration skips 中包含本轮新增的真实 SQL migration concurrency case；它们不属于已通过的生产验收。

### 2.85 Durable terminal projection boundedness 与 rejected-fence authority（2026-08-26）

- 继续对照 ASP.NET Core 官方 [in-memory caching 指南](https://github.com/dotnet/AspNetCore.Docs/blob/main/aspnetcore/performance/caching/memory.md) 与 Temporal .NET Worker 的 [`MaxCachedWorkflows`](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Worker/TemporalWorkerOptions.cs)：进程内 cache/projection 必须有明确容量边界，durable history 不能因为被读取过就永久常驻 Worker。这里只采用“durable store 是历史 authority、process projection 必须可回收”的工程原则，不声明与 Temporal workflow cache、history replay、API 或状态机兼容。
- SQL durable `_jobs` 现在只长期保留需要本进程继续执行/协调的状态。startup projection、历史 `LoadJobAsync`、durable idempotent replay、decision/cancellation/authority reconcile，以及成功 fenced commit 并释放 lease 的终态 state，都会在确认 `terminal && Lease is null` 后使用 exact `KeyValuePair<JobId, ManagedJob>` compare-remove；并发 claim 已发布的不同实例不会被旧读路径误删。File/local provider 不采用此驱逐，继续维持原有进程内 authority/idempotency 行为。
- 审计进一步发现 rejected fence 的 authority 缺口：`SaveLeasedAsync=false` 先前会清空 lease 却留下 loser projection；若其本地 sequence 高于 durable winner，后续 freshness 选择可能再次返回未提交 state。现在明确的 fence rejection 会先精确移除任何该实例，再清 lease/cancel；`SelectFresherState` 遇到 `LeaseLost` 必须无条件选择 durable refresh。网络异常、取消或 commit 结果未知不走该路径，仍保留带 lease projection 以便通过 durable read 对账，禁止把未知结果当作安全重试。
- 新增低基数 counter `coding_agent.job_cache.terminal_evictions{reason}`；reason 固定为 `persisted|store-read|replay|startup-projection|decision-reconcile|cancellation-reconcile|authority-reconcile|lease-rejected`，不包含 JobId、路径、Prompt、cursor 或请求内容。`store-read` 增长通常只是历史 GET 后立即回收；`lease-rejected` 则应与 `coding_agent.leases.lost` 和 SQL fencing 证据关联。counter 不是 current cache gauge，不能仅凭非零/归零判断内存健康。
- 本轮确定性回归覆盖批量终态读取不积累、活动态转终态、startup local/durable 差异、leased terminal 未收敛保留、winner 替换、成功 fenced commit 驱逐、固定 metric 标签，以及 rejected-fence loser 即使拥有更高 sequence 也不能覆盖 durable Running。真实 SQL Server、多 API/Worker、HA/failover、大历史轮询和数小时 working-set/GC/SQL-QPS soak 尚未现场执行，不得把本地 fake store/反射测试写成生产容量验收。
- 本轮不改变 replay tuple：transport 仍为 `openai-transport/v8`，handler 仍为 `semantic-kernel-json/v10`，reviewed manifest SHA-256 仍为 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

- 2026-08-26 本轮严格串行完整 Gate：Release build `0 warnings / 0 errors`；Unit `1713 passed / 4 skipped / 0 failed`（1717 total）；Integration `1043 passed / 368 skipped / 0 failed`（1411 total）；Python CI contracts `743 ran / 27 skipped / 0 failed`；repository text hygiene `683 files`。`dotnet format --verify-no-changes --no-restore`、Replay/Cleanup rollback/Submission admission/Release pushed-digest preflight 均通过，replay manifest SHA-256 复核为 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。Kubernetes `1.36.0` Windows render、9-schema strict validation、security lint、repository production contract 与 6-file artifact lifecycle 全部通过，terminal attempt 为 `local-20260826-381bada8cb4a4439ad7416bf73b71e5d`。368 个 Integration skip 与 27 个 Python skip 仍是未配置真实 SQL/Docker/平台能力或条件性现场 Gate，不能计为已通过的生产验收。

### 2.86 Digest-pinned SQL Event benchmark production Gate（2026-08-26）

- 本轮核对 [Grafana k6 thresholds 设计](https://github.com/grafana/k6/blob/master/docs/design/020-thresholds.md)：threshold 是 pass/fail 标准，失败必须让进程以非零状态结束，而不是只在描述性报告里标红。也核对 [Temporal benchmark workers](https://github.com/temporalio/benchmark-workers) 对 task queue、iterations、rate、concurrency 等 workload 参数的显式固定；旧 [Temporal benchmark-latency](https://github.com/temporalio/benchmark-latency) 已归档，README 也明确其 harness 仅覆盖特定 latency 场景。对本项目的结论不是宣称兼容，而是把“明确 workload + 审批阈值 + 非零退出”落实到本地 SQL Event Gate。
- 报告升级为 `coding-agent-event-benchmark/v2`；新增 strict `coding-agent-event-benchmark-policy/v1`。Policy raw bytes 上限 16 KiB，在解析前校验 reviewed lowercase SHA-256，并拒绝 BOM、NUL、未知/缺失/重复属性、错误 schema、非法范围和非有限数字。Production policy 只允许 SQL provider，必须有 no-replace evidence output，禁止 `--replace-output`；File provider 永远只是 advisory。
- Policy 同时固定最低 measured/warmup trials、exact page size、exact `MaxEventsPerJob` startup cap、最低 dataset/jobs/events/page samples，以及 startup p95、page p95/p99、full replay p95 和最低 events/s。`acceptance.failedChecks` 只使用固定低基数代码；完整性异常保持退出码 3 优先，读取/预算/publication 为 4，完整性干净但 policy/SLO 不通过为 5。
- 新增 benchmark 前后 discovery 稳定性比较，覆盖 dataset aggregate、sampled trajectory membership/count/last sequence 与 measured startup count 范围；报告只输出 aggregate delta，不泄漏 JobId。完整性检查由“首轮检查”提升为“所有 measured trial 检查”，避免后续非确定性分页、Sequence、count、cursor 或超页漂移在总量恰好抵消时假绿。
- 新增 `--max-total-replay-events` 与 `--max-total-page-reads`。工具先根据 initial discovery、page size 和 trials 计算 expected workload，超过预算时在 startup/page measured read 前失败；运行时再次硬限制异常短页、超页或 over-read。报告记录 configured/expected budgets，policy 额外固定 page size 和 startup cap，避免操作者通过改变 workload 人为压低 latency。
- 当前定向 `EventBenchmarkCommandTests` 为 22/22 passed，覆盖 strict digest、重复属性、SQL-only policy、no-replace evidence、显式 pass、dataset mutation、预估 Event/page budget、运行时 over-read/short-page budget、workload shape drift 与后续 trial replay count 漂移。这里仍是本地 deterministic contract 验证，不是代表性真实 SQL、网络、执行计划、多副本、failover 或长时间 soak；正式上线仍须用 approved policy/digest 在目标候选环境生成 immutable v2 evidence。
- 该切片不改变 durable OpenAI replay transport/handler 或 manifest，仍为 `openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


- 2026-08-26 完整 Gate 复核：Release build `0 warnings / 0 errors`；Unit `1713 passed / 4 skipped / 0 failed`（1717 total）；Integration `1059 passed / 368 skipped / 0 failed`（1427 total）；Python CI contracts `743 ran / 27 skipped / 0 failed`；`dotnet format --verify-no-changes --no-restore`、Replay production contract 与 replay manifest SHA-256 复核均通过。Kubernetes `1.36.0` Windows render、9-schema strict validation、security lint、repository production contract 与 6-file terminal artifact lifecycle 使用全新 attempt `local-20260826-e2e37772913e428aa3acf1bebcd851fc` 通过；最终 repository text hygiene 验证 `685 files`。所有 skip 继续按未验收处理，不能替代真实 SQL Server、Docker daemon、目标 Kubernetes、平台能力或长时间容量 soak。
### 2.89 OTLP TLS SDK alias isolation（2026-08-26）

- 对照 OpenTelemetry .NET `core-1.17.0` 的 `OtlpExporterOptionsExtensions`、`OtlpCertificateManager` 与 `OtlpSecureHttpClientFactory` 后，TLS 配置边界进一步收窄：标准 `OTEL_EXPORTER_OTLP_CERTIFICATE`、`OTEL_EXPORTER_OTLP_CLIENT_CERTIFICATE`、`OTEL_EXPORTER_OTLP_CLIENT_KEY` 会建立 SDK 内部 `MtlsOptions`，由默认 secure factory 消费；本项目已经覆盖公开 `OtlpExporterOptions.HttpClientFactory`，因此再把应用路径写入这些 alias 没有必要，并会留下官方 loader 被重复解释或未来误启用的第二入口。
- 当前三个 authoritative 应用路径只由 `AgentOtlpSecureHttpClientFactory` 消费；应用不再向 `IConfiguration` 填充三个标准 TLS alias。新增回归会构造真实 `TracerProvider` 后检查 alias 仍为 `null`，避免“注册阶段为空、SDK options materialize 后又出现”的假绿。所有通用/per-signal 标准 certificate/client-certificate/client-key 外部变量继续在启动验证中 fail closed。
- `OTEL_EXPORTER_OTLP_METRICS_DEFAULT_HISTOGRAM_AGGREGATION` 是刻意保留的唯一同类进程内 SDK alias：OpenTelemetry .NET 1.17.0 没有公开 `MetricReaderOptions.DefaultHistogramAggregation` setter，应用先捕获并校验外部值，再把 authoritative 应用配置规范化后交给官方 adapter。该例外与 TLS material 隔离，不得扩展成通用 alias 注入机制。
- 本轮定向证据为 alias-isolation、HTTP/protobuf mTLS real-wire、gRPC mTLS real-wire `3 passed / 0 skipped / 0 failed`。本地 Kestrel socket/TLS 证明当前 factory 与 SDK wiring 生效，但不替代目标 Collector、企业 PKI、吊销/轮换、CNI、backend ingest 或长期容量验收。

### 2.90 OTLP private-key plaintext buffer lifetime（2026-08-26）

- 对照 .NET 10 `X509Certificate2.CreateFromPem(ReadOnlySpan<char>, ReadOnlySpan<char>)` 与 `CryptographicOperations.ZeroMemory` 后，移除了 OTLP client private-key 的 immutable managed `string` 中间态。原实现会先把 bounded UTF-8 bytes 解码成 `string`，虽然 byte[] 已清零，但 private-key plaintext 仍只能等待 GC；这不符合生产 secret 最短生命周期原则。
- 当前 dedicated secret reader 使用 `GC.AllocateUninitializedArray(..., pinned: true)` 分配 byte[] 和 char[]；UTF-8 decode、PEM 单 key 验证和 `CreateFromPem` 全部走 span。原始 bytes 在 reader `finally` 中清零，chars 在 validator/factory 的 `finally` 中清零，decode、parse、key mismatch 或 certificate import 异常同样进入清理路径。普通 CA/client certificate bundle 仍可使用 `string`，因为它们是公开证书 material。
- 该改进只消除应用自己额外保留的 immutable plaintext 副本；导入后的 TLS private-key handle 必须继续存在到 exporter `HttpClient` dispose，OS/crypto provider、crash dump、管理员权限、同 UID/SID 恶意进程和宿主内存取证仍属于独立威胁模型。Kubernetes read-only memory volume、non-root UID、文件 mode、Secret rotation/rollout 与 dump policy 仍不可省略。
- 新增 zeroization 回归，并重跑完整 `ObservabilityTests`：`55 passed / 0 skipped / 0 failed`，其中 HTTP/protobuf 与 gRPC mTLS 仍走真实 Kestrel socket/TLS。该本地结果不替代目标 Collector、企业 PKI、吊销/轮换或生产节点内存与 dump policy 验收。


### 2.91 OTLP TLS stable regular-file snapshot 与 ABI 复核（2026-08-26）

- 对照 Linux `v6.14` UAPI `struct statx` 后修正了 interop 字段语义：`stx_ctime` 位于 `0x60`、`stx_mtime` 位于 `0x70`。原实现把两个字段名写反；虽然两组秒/纳秒都参与 state equality，没有因此漏掉其中一个时间字段，但 ABI 命名错误会误导后续维护。现在同时要求 kernel result mask 明确返回 `TYPE|MTIME|CTIME|INO|SIZE` 后才使用这些字段；mount ID 只在 `STATX_MNT_ID` 实际返回时纳入 identity 和 capability state，不能把未返回的零值伪装成有效 mount identity。
- 新增 `AgentOtlpTlsMaterialFileReader` 作为 CA、client certificate 与 private key 的共同 bounded reader。Windows 最终组件使用 `CreateFileW(FILE_FLAG_OPEN_REPARSE_POINT)`，只允许 `FILE_SHARE_READ`，拒绝 directory/device/reparse，并比较 `FILE_ID_INFO` 的 volume serial + 128-bit file ID、长度与 `FILE_BASIC_INFO` 的 last-write/change time；Linux 使用 `open(O_NOFOLLOW|O_CLOEXEC|O_NONBLOCK)`，拒绝非 regular file，并比较 device/inode、可用 mount ID、长度、mtime/ctime 与 capability mask。其他平台在配置 OTLP mTLS 时 fail closed。
- reader 在同一 primary handle 上读取两遍并用 `CryptographicOperations.FixedTimeEquals` 比较，随后保持 primary handle 打开，重新 no-follow 打开 path，比较文件 identity/state 并再次读取比较。Windows 的 share mode 通常直接阻止并发 writer/path replacement；Linux 没有对应强制 share lock，因此通过同 handle 重读、`statx` state 与第二 handle identity/content 检测。private-key 临时 byte/char buffer 的 pinned + zeroization 合同保持不变。
- startup validator 成功不是永久授权。新增回归先用真实 CA/client chain/key 通过 options validation，再把 key path 换成 symlink/reparse endpoint；之后 exporter `CreateFactory` 自主重读必须以通用错误失败，且不得回显 live path、原 path 或 private-key 内容。same-length mutation、same-content replacement 与 final symlink/reparse 的确定阶段 mutation tests 也继续覆盖 Windows“阻止”或 Linux“检测”两种结果。
- 明确不保证项：只 no-follow 最终 path component，parent-directory symlink 刻意允许以兼容 `/var/run -> /run`；函数只返回当次稳定 snapshot，不保证返回后 path 永久不变；三个 material 文件之间没有通用跨文件事务；同 Pod/UID、目录 custody、root/kernel 或 crash-dump 已失陷不由该 reader 单独抵御。Kubernetes 继续要求 versioned immutable Secret 由 initContainer 复制到只读 memory `emptyDir`，因为 upstream AtomicWriter 的用户可见 projected files 是指向 `..data` 的 symlink。
- Windows 本地定向 `4 passed / 0 skipped / 0 failed`，完整 `ObservabilityTests` 为 `59 passed / 0 skipped / 0 failed`，Release API build 为 `0 warnings / 0 errors`。Linux `statx`/`O_NOFOLLOW` 分支会由 Ubuntu 24.04 CI 的同组测试执行，但本机没有 WSL/Linux runtime，因此本轮不能把 Windows 结果描述成 Linux 或真实容器现场验收；真实 Collector、企业 PKI、轮换/吊销、CNI/CSI 和 backend ingest 仍是外部 Gate。
- replay 合同不变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
- 本轮完整严格串行 Gate：locked restore、format verify、Release build `0 warnings / 0 errors`；Unit `1714 passed / 4 skipped / 0 failed`（1718 total）；Integration `1078 passed / 369 skipped / 0 failed`（1447 total）；Python `773 tests ran / 27 skipped / 0 failed`；repository text hygiene `689 files`；Replay、cleanup rollback、submission admission、release pushed-digest、Kubernetes production contracts、production workflow `10/10`、NuGet direct/transitive vulnerability audit全部通过。Kubernetes target-acceptance合同定向为 `99 tests ran / 11 skipped / 0 failed`。新attempt `local-20260826-otlp-stable-snapshot-01` 的Kubernetes `1.36.0` Windows render、9-schema strict validation、KubeLinter和6-file artifact lifecycle为terminal `passed`，kubeconform `22 valid / 0 invalid / 0 errors / 0 skipped`。checksum-pinned actionlint `1.7.12` Windows资产对2个workflow通过等价静态检查，checksum-pinned ShellCheck `0.11.0` 对5个生产脚本通过warning-level lint；本机没有Bash/可用WSL distribution，故wrapper中的 `bash -n` 未执行。上述结果仍不替代Linux `statx` 运行、真实SQL/Docker/目标Kubernetes/Collector/企业PKI/CNI/CSI/HA与故障注入现场Gate。


### 2.92 OTLP startup/factory 共享证书语义策略（2026-08-26）

- 继续对照 .NET Runtime `v10.0.0` 的 `SslStreamCertificateContext` 与 OpenTelemetry .NET `core-1.17.0` secure factory。`SslStreamCertificateContext.Create` 负责构造发送所需的 certificate context，并不会替代应用在 startup 之后对新文件 snapshot 执行授权语义；因此 exporter factory 每次调用都必须重新校验，而不是只依赖 options validator 的一次结果。
- `AgentOtlpTlsMaterial.ValidateCaCertificateBundleSemantics` 与 `ValidateClientCertificateBundleSemantics` 现在由 startup validator 和 exporter factory 共同调用。共享合同要求所有 CA 当前有效并声明 CA BasicConstraints；client leaf 当前有效，存在 EKU 时必须包含 clientAuth；leaf 后的 chain entries 当前有效且声明 CA。factory 语义失败仍只抛出 `Failed to initialize the configured OTLP mutual TLS transport.`，不保留 inner exception，也不回显 path、certificate PEM 或 private key。
- stable ordinary-file replacement 回归覆盖五类启动后漂移：expired client leaf、wrong clientAuth EKU、non-CA client intermediate、expired CA、non-CA trust certificate。新增兼容回归证明缺失 EKU 的 client certificate 仍同时被 startup 和 factory 接受，符合“未出现 EKU 扩展时不施加该扩展的用途限制”的既有边界。
- 本批次刻意没有新增 client leaf BasicConstraints、KeyUsage、CA KeyCertSign、完整 client-chain-to-configured-CA 或 revocation 强制策略；这些变化可能破坏企业 PKI，必须先建立独立兼容性、mutation 与真实 Collector/PKI Gate。
- 本次真实定向结果为 `ObservabilityTests` `65 passed / 0 skipped / 0 failed`。严格串行代码 Gate 为 locked restore、format verify、Release build `0 warnings / 0 errors`、Unit `1714 passed / 4 skipped / 0 failed`（1718 total）、Integration `1084 passed / 369 skipped / 0 failed`（1453 total）、Python `773 tests ran / 27 skipped / 0 failed`、NuGet direct/transitive vulnerability audit与repository text hygiene `689 files`。本批次没有重跑 actionlint、ShellCheck、独立 `bash -n`、Kubernetes render/artifact、target acceptance 或 direct Replay/cleanup/submission/release preflight；同日较早的 `local-20260826-otlp-stable-snapshot-01` terminal `passed` 与 kubeconform `22/0/0/0` 只能作为保留的历史静态证据。
- replay 合同保持不变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。真实 Collector、企业 PKI、吊销/长期轮换、Linux runtime、CNI/CSI、backend ingest、HA/failover 与故障注入继续是现场 Gate。


### 2.93 OTLP runtime material identity 与 expiration readiness（2026-08-26）

- OpenTelemetry .NET `core-1.17.0` 的 `OtlpExporterOptionsExtensions.GetExportClient` 在 exporter export client 构建时调用一次 `HttpClientFactory`；它不是证书文件 watcher。API/Worker 的 trace 与 metric exporter 现在共享 `AgentOtlpTlsMaterialRuntimeState`：第一次成功初始化冻结 CA bundle + ordered client chain DER identity，并记录所有 CA/client chain certificate 的最早 `NotAfter`；第二个 exporter 和任何后续初始化只能接受相同 identity。
- 新的 `otlp-tls-material` ready check 重新读取 authoritative paths，重跑 stable-snapshot、strict PEM、leaf/private-key match 与共享 certificate semantics，再与 active baseline fixed-time 比较。baseline 尚未建立、文件不可读/非法、identity 被替换或已到期均 `Unhealthy`；距离最早到期 `<= 15 minutes` 为 `Degraded`。全局 readiness coordinator 对 `Degraded`/`Unhealthy` 都发布 503，诊断不含 path、PEM、private key、fingerprint 或 inner exception。
- 当前有意不支持 hot reload。ordinary-file/Secret material 替换后，已建立 exporter 仍持有旧 TLS handles，而 readiness 503 要求 operator 使用 immutable/versioned Secret rollout/restart；不能把 readiness 重新读取误报为 exporter 已自动换证。client leaf BasicConstraints/KeyUsage、CA KeyCertSign、完整 chain-to-configured-CA 与 revocation 策略仍未扩张。
- Windows runtime 源码显示 `SslStreamCertificateContext` 链准备会与 `CurrentUser` certificate store 交互。此前测试 helper 没有回收每轮新生成的 intermediate，导致 `CurrentUser\CA` 累积 1,443 张本项目测试证书并触发 `unknown chain building error`。本轮先完整导出备份，再只删除已确认的项目 test markers；测试 helper 现在保存并按 exact thumbprint best-effort 清理自己的 root/intermediate。Observability、Docker TLS probe、Unit 和完整 Integration 后 store 均保持 `28 -> 28`。该测试卫生不等于生产自动清理；Windows 服务账户的 store 生命周期仍是现场 Gate。

### 2.94 Docker runtime cached probe 的 request-time single-flight（2026-08-26）

- 完整 Unit 在与 Python mutation suite 并行的真实重负载下首次暴露 `CachedChecks_AreSingleFlightAndReuseShortMonotonicCache`: expected probe count `1`, actual `5`。根因不是 probe lock 缺失，而是等待者取得 lock 后用“当前时间”判断 1 秒 cache；同一并发 wave 在 scheduler delay 后会把刚完成的 shared result 判为过期并串行重探测，造成 Docker CLI/process storm 风险。
- cached validity 现在绑定每个 `CheckAsync` 开始时捕获的 monotonic `requestedAtTimestamp`。调用开始时仍在有效窗口内，或在该调用等待期间由同一 physical probe 完成的新 snapshot，都可复用；边界 `requestedAt == expiresAt` 明确过期。`Fresh` 仍只接受 `completedAt >= requestedAt`，因此 dispatch/destructive cleanup 的 fresh contract 不被缓存放宽。
- 新增直接 timestamp semantics 回归；`DockerRuntimeOperationAdmissionGateTests` `14/14`、完整 Unit `1715 passed / 4 skipped / 0 failed`、完整 Integration `1092 passed / 369 skipped / 0 failed`。该修复减少同一进程内 probe storm，但不替代真实 remote Docker daemon、daemon restart、network partition、多个 Worker/Pod 或长期 latency/capacity 验收。
- 本批次其余真实 Gate：Release build `0 warnings / 0 errors`；`ObservabilityTests` `73/73`；Docker daemon TLS probe `12/12`；Python `773 tests ran / 27 skipped / 0 failed`；repository text hygiene `691 files`；format verify、Replay/cleanup rollback/submission admission/release pushed-digest direct validators及 NuGet direct/transitive vulnerability audit通过。未重跑 actionlint、ShellCheck、独立 `bash -n`、Kubernetes render/artifact、target live acceptance、mandatory SQL 或真实 Docker lifecycle。
- replay 合同保持 `openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.95 Runtime admission caller-independent physical single-flight（2026-08-26）

- 继续借鉴 Go `x/sync/singleflight` 与 .NET HybridCache stampede protection 的共同原则：同一进程内的 concurrent wave 共享一个 physical operation；但本项目不声明 API、keying、缓存或错误语义与任一实现兼容，也没有把它扩张成跨 Pod distributed single-flight。
- 进一步审查发现 operation Docker gate、Worker Docker claim/readiness gate 与 signed deployment-route gate 都把共享 physical operation 绑定到某个 caller token。leader caller 取消时会中止共享 probe/verification，存活 waiter 随后重新发起物理工作；旧实现定向回归真实得到 operation gate `2` 次 probe、Worker gate `3` 次 probe、route gate `2` 次 target compute，证明 cancellation burst 可能放大 Docker CLI/process 与 fingerprint 计算。
- 三个 gate 现在都发布 process-wide `TaskCompletionSource` flight：caller token 只取消该 caller 的 `WaitAsync`；physical probe/target verification 使用独立生命周期，完成后先发布 authoritative cache/decision，再唤醒所有存活 waiter。取消 caller 不会丢弃共享结果，也不会触发下一次 physical operation；observer/internal failure 仍 fail closed，并保证 flight 终结而不是永久挂起。
- 同步阻塞的 `ProbeAsync`/fingerprint 启动段通过 `Task.Run` 与 caller 隔离。Docker physical operation 仍由 `DockerDaemonProbe` 配置 timeout 约束；operation gate 的 request-time 合同保持不变：`Fresh` 只接受 `completedAt >= requestedAt`，顺序 `Fresh` 调用仍重新 probe，cached validity 仍按各 caller 的 `requestedAt < expiresAt` 判断。
- 新增/强化回归覆盖 caller cancellation 不取消共享 probe、不造成 reprobe、同步启动段隔离和 route target revalidation 不被取消 caller 丢弃。定向结果为 `DockerRuntimeOperationAdmissionGateTests` `15/15`，Worker/route/Docker health Integration filter `59/59`；完整 Unit `1716 passed / 4 skipped / 0 failed`（1720 total）、完整 Integration `1094 passed / 369 skipped / 0 failed`（1463 total），TRX/console 与证书库证据保存在 `artifacts/test-results/runtime-admission-cancellation-singleflight`，两个完整 suite 的 `CurrentUser\CA` 均为 `28 -> 28`。
- 本轮没有执行 mandatory 真实 SQL、真实 Docker daemon、remote Docker mTLS、真实 cancellation storm 下的 Docker CLI/process 计数、network partition、多 Worker/Pod、Linux cgroup v2/statx/O_NOFOLLOW、Kubernetes live acceptance、Collector/backend ingest、企业 PKI、CNI/CSI、HA/failover 或长期压力/故障注入。本轮也未重跑 Python `773/27`、Observability `73/73`、Docker TLS probe `12/12`、actionlint、ShellCheck 与独立 `bash -n`；这些只能作为此前同日保留证据，不能冒充本轮执行。
- replay 合同保持 `openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.96 Prompt memory waiter cancellation-registration lifecycle（2026-08-26）

- 对照 .NET `CancellationTokenRegistration.Dispose` 的官方合同与 runtime `Task.UnregisterCancellationCallback` 模式继续审查进程级资源门禁：registration 在 operation 终态后已无用途时必须注销，不能依赖 token source 最终取消或 dispose 才释放 callback graph。
- `AgentPromptMemoryGate` 原先为排队 waiter 调用 `CancellationToken.Register`，但成功获批后没有 dispose registration。Production 中该 gate 是 singleton；若 caller 使用长生命周期 host/request token，token source 会持续强引用 callback state，进而保留已完成 waiter、gate 与捕获的 `ExecutionContext`，内存保留按历史排队次数增长，而不是按当前 queue depth 收敛。
- 新增 GC 回归在旧实现上真实失败：waiter 已获批、lease 已释放且只保留长生命周期 `CancellationTokenSource` 后，连续强制 GC 仍观察到 gate `WeakReference.IsAlive == true`。修复后所有 queued completion 通过统一 await/`finally` dispose registration，覆盖成功、取消与异常；注册改用 `UnsafeRegister`，避免把不需要的调用方 `ExecutionContext` 附着到 token callback。
- FIFO、weighted capacity、取消队首后 follower dispatch 和 idempotent lease release 合同不变。定向 `AgentPromptMemoryGateTests` `5/5`；完整 Unit `1717 passed / 4 skipped / 0 failed`（1721 total）、Integration `1094 passed / 369 skipped / 0 failed`（1463 total），TRX/console 与证书库证据保存在 `artifacts/test-results/prompt-memory-registration-lifecycle`，两个完整 suite 的 `CurrentUser\CA` 均为 `28 -> 28`。
- 该修复证明的是 callback graph 可回收，不是 Pod/RSS/cgroup 总内存上限、GC pause、queue latency 或长期容量验收。本轮未执行真实长时间 Prompt 并发、OOM/cgroup、shutdown cancellation storm、mandatory SQL、真实 Docker/Kubernetes/Collector；Python `773/27`、Observability `73/73`、Docker TLS probe `12/12` 仍只是此前同日保留证据。
- replay 合同保持 `openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
### 2.97 Prompt memory bounded admission、稳定拒绝与低基数观测（2026-08-26）

- 对照 .NET runtime 官方 [`ConcurrencyLimiter`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Threading.RateLimiting/src/System/Threading/RateLimiting/ConcurrencyLimiter.cs)：官方实现显式冻结 `QueueLimit`，无排队空间时返回 failed lease，`OldestFirst` 保持队首公平，queued cancellation 会移除 request，并在 completion 后 dispose cancellation registration。本项目采用这些“队列必须有界、满队列立即拒绝、终态必须清理”的原则，但没有复制 runtime limiter；Prompt reservation 是加权 character capacity，并额外冻结 5 秒等待期限和 Prompt-specific telemetry。
- 旧实现只有 64,000,000 characters capacity，没有 queue depth 或 wait duration 上限。第 65 个 waiter 回归先在旧代码真实失败：预期立即 `InvalidOperationException`，实际继续排队直到测试外层得到 `TimeoutException`；证据为 `artifacts/test-results/prompt-memory-bounded-admission-old-failure/old-unbounded-queue.trx`。
- 生产 gate 现在冻结 `MaximumPromptMemoryWaiters=64` 与 `PromptMemoryAdmissionTimeoutSeconds=5`。queue full 与 capacity timeout 分别产生稳定 `AgentPromptMemoryAdmissionFailure.QueueFull|CapacityTimeout`，异常只含 requested/capacity 数值，不含 Prompt、源码、路径、Job/operation identity 或异常 payload。weighted FIFO 不允许小 tail 绕过大 head；head cancel/timeout 会推进 follower。
- setup/grant/cancel/timeout 竞态统一收敛：caller cancellation 若在 grant 后胜出会立即释放 lease；registration setup failure 会从队列移除 waiter，若并发 grant 已发生则回收 orphaned lease；caller/timeout registration 与 timeout source 在 `finally` 中释放。queue-full counter 的 `MeterListener` callback 移到 admission lock 外，阻塞或抛错 observer 不得持有 gate ownership。
- 新指标固定为 `coding_agent.prompt_memory.characters_reserved|characters_queued|waiters`、`coding_agent.prompt_memory.admission_rejections{reason=queue-full|capacity-timeout|cancelled}` 与 `coding_agent.prompt_memory.admission_wait{outcome=granted|cancelled|capacity-timeout|setup-failure|completed-cleanup}`。四类生产 Agent 回归证明 queue-full 在 Prompt materialization/provider dispatch 前直接传播，`IAgentJsonClient` call count 为 0。Durable Job 不自动 retry、不进入 ManualRecovery；同步入口仍须由 API policy 映射 overload。
- 本轮定向 `27/27`；完整 Unit `1734 passed / 4 skipped / 0 failed`（1738 total）、Integration `1094 passed / 369 skipped / 0 failed`（1463 total）、Python `773 ran / 27 skipped / 0 failed`、Release build `0 warnings / 0 errors`、repository text hygiene `691 files`、locked restore、format、NuGet vulnerability audit 与五个 direct production validators 通过。Windows `CurrentUser\CA` 在 Unit/Integration 均为 `28 -> 28`；证据目录为 `artifacts/test-results/prompt-memory-bounded-admission`。
- 该证据不证明真实 SQL、多 Worker/Pod、Docker daemon/remote mTLS、Linux cgroup、目标 Kubernetes/Collector、长时间 Prompt/GC/RSS/OOM、HA/failover 或 network partition。Gate 和 current gauges 都是 per-process，不是 distributed admission。本批次未运行 actionlint、ShellCheck、独立 `bash -n`、Observability `73/73` 或 Docker TLS probe `12/12`，不得把此前同日证据冒充本轮执行。
- replay 合同保持 `openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.98 Prompt-memory overload 的同步/durable 稳定投影（2026-08-26）

- 对照 .NET runtime 官方 [`ConcurrencyLimiter`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Threading.RateLimiting/src/System/Threading/RateLimiting/ConcurrencyLimiter.cs) 的 bounded queue、failed lease 与 FIFO/cancellation cleanup 原则；同时核对 ASP.NET Core 官方 [`RateLimitingMiddleware`](https://github.com/dotnet/aspnetcore/blob/main/src/Middleware/RateLimiting/src/RateLimitingMiddleware.cs)、[`ProblemDetailsService`](https://github.com/dotnet/aspnetcore/blob/main/src/Http/Http.Extensions/src/ProblemDetailsService.cs) 以及 expected-control-flow 讨论 [dotnet/aspnetcore#51888](https://github.com/dotnet/aspnetcore/issues/51888)。本项目没有直接复用通用 permit limiter，因为 Prompt admission 是 weighted character capacity；也没有把服务进程容量压力误写成调用方配额。
- 同步 `/api/agent/run` 现在对 `QueueFull|CapacityTimeout` 精确返回 `503 + Retry-After: 5`。ProblemDetails 固定 `type=urn:coding-agent:problem:execution-capacity-unavailable`、`retryable=true`、`correlationId` 和稳定 code `agent_prompt_memory_queue_full|agent_prompt_memory_capacity_timeout`；`429` 继续只用于 submission/rate-limit 语义。
- 旧 Orchestrator 会把 admission exception 吞成普通失败结果，API 因而无法形成 transport-level overload 合同；旧 endpoint 也没有稳定 503/机器字段。两项旧行为均先用真实 failing TRX 固化在 `artifacts/test-results/prompt-memory-overload-projection-old-failure`，修复后 Orchestrator 在 workspace/lease cleanup 后使用原异常 `throw;`，同步 Controller 才能精确投影。
- Durable Job 现在把脱敏 `FailureReason`、`FailureCode` 与 `RetryAfterSeconds=5` 同时保存到 Job 顶层、Result 和 SSE terminal progress。该 definitive local rejection 不进入 `ManualRecovery`、不触发自动 retry；restart terminal reconciliation 保留 Failed overload 字段，而 success/cancel/approval/manual-recovery 等非 overload 终态清除旧字段。
- 公共 Application 合同 `AgentPromptMemoryAdmissionRejectedException` 冻结 public message/problem detail、failure code、telemetry reason 和 retry metadata；requested/capacity 只供受信内部诊断，禁止进入 ProblemDetails、durable failure 或 SSE。新增 `coding_agent.run_overload.projections{surface=synchronous|durable,reason=queue-full|capacity-timeout}`，固定标签且 hostile observer 不改变业务投影。
- 本轮 green 证据为定向 Unit `70/70`、定向 Integration `75/75`、完整 Unit `1735 passed / 4 skipped / 0 failed`、完整 Integration `1096 passed / 369 skipped / 0 failed`、Python `773 ran / 27 skipped / 0 failed`、Release build `0 warnings / 0 errors`；locked restore、format、NuGet direct/transitive audit、text hygiene 和 Replay/cleanup rollback/submission admission/release pushed-digest direct validators 通过。369 个 Integration skip 仍包含真实 SQL/Docker/平台 Gate；没有运行真实多 Worker、目标 Kubernetes/Collector、Linux cgroup/长期容量 soak、actionlint、ShellCheck 或 Windows `CurrentUser\CA` 前后计数。
- Gate/metric 都是 per-process，不是 distributed quota；`503` 只承诺当前服务实例暂时不能接纳执行，不承诺全局公平或集群剩余容量。Replay tuple 未变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.99 Durable overload retry-not-before（2026-08-26）

- 继续对照工作流控制器的 server-enforced backoff，而不是把 retry delay 仅作为客户端提示。Argo Workflows 官方 [`processNodeRetries`](https://github.com/argoproj/argo-workflows/blob/main/workflow/controller/operator.go#L1077-L1144) 从上一 child 的 `FinishedAt` 计算 waiting deadline；deadline 未到时重新排队并保持父节点运行，不启动下一 retry。项目采用同一核心原则：对两个稳定 Prompt-memory overload code，以持久化 `CompletedAt + 5s` 冻结 retry-not-before，deadline 前 `/retry` 只能得到 503，不能创建 child。
- 新增 `AgentJobRetryDeferredException` 稳定合同：`agent_job_retry_deferred`、固定脱敏 detail、原始稳定 `causeCode`、剩余 `RetryAfter` 与 ceil 秒数。Controller 输出 `urn:coding-agent:problem:retry-deferred`、`Retry-After`、`retryable=true` 和 correlation ID；不公开 Prompt、requested/capacity、异常类型或 durable payload。
- manager 在 job lock 内核对 Job/Result/terminal timestamp/failure code/retry seconds 的一致形状并计算 deadline；metric callback 和异常抛出位于锁外。损坏 overload snapshot fail closed 为 `ActionJournalIntegrityException`，普通非 overload retry 不受影响。到期后仍复用既有 idempotency 路径创建 `attempt=2`。
- 新增 `coding_agent.job_retry.deferrals{reason=queue-full|capacity-timeout}`，标签固定。双原因 endpoint 回归和 hostile `MeterListener` 回归证明 observer 抛错不会把 503 改成 500/202，也不会创建 child。
- 真实 red 证明旧实现会在父任务刚完成时立即接受 retry：`artifacts/test-results/prompt-memory-retry-cooldown-old-failure/old-immediate-retry-accepted.trx`。green：cooldown 定向 `6/6`、retry/idempotency/lifecycle `157/157`、Unit `1735 passed / 4 skipped / 0 failed`、Integration `1100 passed / 369 skipped / 0 failed`、Python `773/27 skipped`、Release build `0 warnings / 0 errors`。
- 该切片只解决 advertised delay 被服务端绕过的问题；尚未证明真实 SQL 多 API 实例的时钟/并发/failover，也未阻止 deadline 后不同调用方使用不同 key 形成多个 successor。后者必须继续作为独立生产风险处理，不能把 idempotency 建议当作 lineage 单一性的服务端保证。
- Replay tuple 不变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.100 Durable retry single-successor（2026-08-26）

- Argo Workflows 的 retry controller 会识别已有 retry child 并围绕服务端维护的 node lineage 收敛；Kubernetes controller-runtime 采用 reconciliation 模型，让重复事件持续收敛到同一期望状态；Temporal 也把 Workflow ID/Run lineage 作为服务端 durable identity。共同启示是：客户端 idempotency key 可以帮助重放 HTTP submission，但不能单独承担执行 lineage 的唯一性。
- 本项目把 “一个 terminal parent 最多一个直接 successor” 提升为 store invariant。首次 retry 返回 202；相同 key 且相同请求优先 exact replay 并返回原 child；不同 key 或无 key 的后续 retry 返回稳定 `409 agent_job_retry_successor_exists`，不创建第二个 child。child 自身仍可创建 grandchild。
- 判定顺序冻结为 `submission admission → same-key replay/conflict → same-parent successor uniqueness → global capacity → insert`。该顺序既避免 exact replay 被 successor check/当前容量错误覆盖，也避免 capacity rejection 泄漏或替代已有 lineage 事实。
- File store 在单一锁内原子完成检查与创建；SQL Server 使用结构化 `ParentJobId`、filtered unique index `UX_AgentJobs_ParentJobId` 和 `CK_AgentJobs_RetryLineage`。数据库唯一索引是多 API 副本下的最终仲裁，manager/store 预检只用于稳定错误投影。save、lease、decision 路径拒绝 lineage mutation；默认 store interface 对不支持原子语义的实现 fail closed。
- Migration 对非法 JSON/parent/inconsistent/self-parent 抛 `51018`，对历史 duplicate direct successors 抛 `51019`。正确处置是冻结 submission、drain Worker、人工审计并显式修复；禁止 migration 自动删除、任选 winner 或猜测外部副作用。Production startup validator 还会拒绝 disabled/untrusted constraint、错误 filter/include/key 或其他 schema drift。
- 真实 red 为 `artifacts/test-results/durable-retry-single-successor-old-failure/old-duplicate-successors.trx`。green 为定向 `202/55 skipped`、fake-store `123/123`、Unit `1735/4 skipped`、Integration `1106/379 skipped`、Python `773/27 skipped` 与 Release build `0 warnings / 0 errors`。真实 SQL configured tests、多副本 API/Worker、failover 与 clock skew 仍未执行，不能用本地 File/fake-store 结果替代。
- single-successor 只约束 durable submission identity，不宣称模型、Git、容器、远程工具或其他外部副作用 exactly-once。Replay tuple 未变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.101 Durable retry lineage topology 与 fail-closed recovery（2026-08-26）

- 继续对照 [Argo Workflows retry controller](https://github.com/argoproj/argo-workflows/blob/main/workflow/controller/operator.go#L1077-L1144)、[Kubernetes controller-runtime](https://github.com/kubernetes-sigs/controller-runtime)、[Temporal Server](https://github.com/temporalio/temporal) / [.NET SDK](https://github.com/temporalio/sdk-dotnet) 与 [Dapr Durable Task](https://github.com/dapr/durabletask-go)。共同原则不是只保证“本次 insert 唯一”，而是让恢复后的 durable graph 仍可被服务端确定性解释；缺 parent、非终态 parent、attempt gap 或分叉都必须作为状态损坏处理。
- File store 不再把 malformed JSON、IO/ACL 错误或非 canonical 文件静默当作“没有任务”。初始化会审计 canonical filename、JobId、idempotency digest 和完整 lineage；`SaveAsync` 对替换后的全量集合重新审计，因此不能通过 update 制造 orphan、回退 root attempt、改变 parent/attempt 或让有 child 的 parent 回退到 nonterminal。
- SQL schema 增加并验证 self-FK `FK_AgentJobs_ParentJob`，要求 enabled、trusted、精确映射 `ParentJobId → agent.AgentJobs.JobId` 且 update/delete 均为 `NO ACTION`。startup validator 同时扫描 root attempt、orphan parent、terminal parent 与 contiguous attempt；`CK_AgentJobs_RetryLineage` 的定义、信任状态及 structured/payload identity 继续 fail closed。
- Runtime 创建顺序冻结为 `submission admission → same-key replay/conflict → parent topology → same-parent successor uniqueness → global capacity → insert`。exact replay 先返回已有 child；只有新建请求才锁定 parent 并要求 parent terminal、`child.Attempt = parent.Attempt + 1`。save 路径还会阻止有 successor 的 parent 回退为 nonterminal。
- Migration 先为 legacy root materialize omitted `attempt=1`，随后以 `51020` 拒绝 root attempt drift、orphan、nonterminal parent 或 attempt gap，再创建/信任约束和 self-FK。Operator 必须冻结 submission、drain Worker、备份并人工审计；禁止自动重挂 parent、递增 attempt 或删除任一执行事实。
- 修复了 legacy JSON → SQL 导入的额外恢复缺口：canonical filename 排序不保证 parent-first，逐条事务还会在中途失败后留下部分 SQL 数据。现在按 `Attempt → CreatedAt → JobId` 排序，并在单个 `Serializable`、`TABLOCKX/HOLDLOCK` 事务中重新确认空库后整批写入；任一失败整批 rollback，deadlock retry 重启完整批次。
- 证据：旧 File store 对新增 topology 测试为 `8 failed / 7 passed`，修复后 `15/15 passed`；retry/File/SQL 配置型定向 `83 passed / 21 skipped`；Unit `1735 passed / 4 skipped`；Integration `1113 passed / 386 skipped`；Release build `0 warnings / 0 errors`，format、Replay validators 与 manifest SHA-256 均通过。SQL configured tests 因本机没有 SQL Server 而 skip，不能宣称 self-FK、动态 migration SQL、锁行为或 rollback 已经在真实 SQL 引擎验收。
- Replay tuple 保持 `openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.102 Coordinated File admission 与 bounded retry lineage（2026-08-26）

- 继续对照 [Temporal .NET `RetryPolicy.MaximumAttempts`](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Common/RetryPolicy.cs)、[Microsoft Durable Task .NET](https://github.com/microsoft/durabletask-dotnet) 与 [Argo Workflows retry strategy](https://github.com/argoproj/argo-workflows)。成熟 durable runtime 的共同点是服务端拥有有界 retry policy，并在恢复后依据持久化 execution/attempt 身份继续仲裁；本项目明确采用“总 attempt 包含 root”的语义，而不是 Argo 常见的“额外 retry 次数”表述。
- 第一处缺陷是 local admission 的事实优先级：旧 manager 先抢进程 semaphore，导致 parent 已有 successor 且容量已满时返回 `429`，掩盖 durable `409 agent_job_retry_successor_exists`。第二处缺陷是 persisted-before-slot：一次原子 File create 可先写 durable JSON，再发现 manager semaphore 不可用，从而留下 queued orphan。现在 retry/idempotent create 通过 `TryCreateIdempotentWithAdmissionAsync` 协调 store 与 manager；File store 在同一锁内完成所有稳定仲裁，再调用 one-shot reservation，reservation 成功后才持久化，写入失败必须释放，`Created` 返回时必须仍持有。
- Coordinated File create 全序冻结为 `submission admission → exact same-key replay/conflict → parent topology → existing direct successor → retry attempt budget → persisted active capacity → process-local admission reservation → durable file write → process cache → local FIFO`。reservation 不可用返回 `LocalAdmissionUnavailable` 并稳定映射为外部 `429`；replay/conflict/successor/attempt-limit/capacity 均不触碰未持有 slot。普通无 key root 仍在持久化前直接保留本地 slot；SQL durable lease 路径继续由 `Serializable` transaction、数据库 active capacity 与 Worker claim 仲裁，不调用 local reservation。
- 新增 `AgentJobs:MaxAttemptsPerLineage`：默认/Production/Kubernetes 为 `10`，合法范围 `1..100`，包含 root。历史 attempt 可以高于新下调值而继续保持可读、可执行和可审计；只禁止创建超出当前策略的新 successor。下调后 exact replay 仍成功，已有 successor 仍返回 successor conflict，attempt-limit 仍先于 capacity。
- 超限稳定投影为 `409 urn:coding-agent:problem:retry-attempt-limit`、`agent_job_retry_attempt_limit_reached`、`retryable=false` 和 effective `maxAttemptsPerLineage`；counter 为 `coding_agent.job_retry.attempt_limit_rejections`。新增 `coding_agent.job_submission.local_admission_unavailable` 记录 coordinated File create 在 durable 仲裁通过后未能领取本地 reservation；两个指标都只是低基数观察面，listener/exporter 异常不能改变 authoritative result。
- 真实旧行为证据为 `retry-admission-order-old-failure` 与 `local-create-admission-old-failure`；green 为 `retry-admission-order-green`、`retry-admission-order-regression`、`retry-attempt-budget-targeted`、`retry-attempt-budget-api-metric`、`local-create-admission-green`、`local-create-admission-store-regression` 与 `local-create-admission-regression`。默认 store interface 对没有 policy-aware/coordinated atomic create 的实现 fail closed；生产自定义 non-durable provider 必须实现同等 reservation 语义。

### 2.103 Removable local FIFO 与 cancellation signal 一致性（2026-08-26）

- 继续对照 [Hangfire `SqlServerWriteOnlyTransaction`](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.SqlServer/SqlServerWriteOnlyTransaction.cs) 与 [Kubernetes client-go workqueue](https://github.com/kubernetes/client-go/blob/master/util/workqueue/queue.go)。Hangfire 的参考价值是把 durable job/queue write 置于同一 transaction batch；client-go 的参考价值是 queue、dirty、processing 由同一同步边界维护。这里只做架构对照：本项目 File store 与进程内 FIFO 不是跨进程数据库事务，也没有宣称实现 Kubernetes controller/workqueue 的完整语义。
- 旧 bounded `Channel<Guid>` 存在双状态窗口：A 已 queued 且 channel 满；A 在 Worker 消费 signal 前取消并释放 admission；B 随后取得 slot 并成功持久化；但 A 的 stale signal 仍占 channel，B `TryWrite` 失败，留下 persisted unsignaled job。简单改成 unbounded channel 也不安全，连续“创建→取消”会无限累积 stale signals并形成内存 DoS 面。
- 最终实现使用 manager 私有 `LocalJobQueue`：`LinkedList<Guid>` 提供 FIFO，`Dictionary<Guid, LinkedListNode<Guid>>` 按 JobId O(1) 删除，`SemaphoreSlim` 提供异步 item availability。queued cancellation 先 `TryRemove` FIFO entry，再释放 admission slot；Worker 使用 `DequeueAsync`，startup recovery 使用同一 `Enqueue`。worker-token/remove 竞态把 wake-up token 视为 fungible availability，不让旧 Job signal成为独立 durable/capacity authority。
- 队列条目最多对应当前 admitted queued jobs；process-local admission semaphore 仍是唯一 local capacity authority。persistence commit 后仍需更新 process cache 和 FIFO，进程 crash 依赖 File startup recovery，不能声称磁盘与内存跨进程原子。File/local 只适合单进程开发/测试；Production 横向扩展必须使用 SQL durable leases。
- 新 Theory `Manager_LocalCreate_AfterQueuedCancellation_DoesNotLeavePersistedUnsignaledJob` 同时覆盖无 key replacement 与 idempotent replacement。旧实现 `2/2` 均以“后台任务队列暂时不可写入”失败，证据为 `artifacts/test-results/local-queue-signal-old-failure/old-local-queue-signal.trx`；removable FIFO green 为 `local-queue-signal-green/local-queue-signal-removable-green.trx`，`2 passed / 0 failed`。相关精确回归为 `AgentJobStoreTests 40 passed / 0 skipped / 0 failed`、`AgentJobsEndpointTests 50 passed / 0 skipped / 0 failed`。
- 完整本地 Gate 位于 `artifacts/test-results/local-admission-queue-full-gate`：Release `0 warnings / 0 errors`，Unit `1735 passed / 4 skipped / 0 failed`，Integration `1124 passed / 388 skipped / 0 failed`，Python `773 ran / 27 skipped / 0 failed`。locked restore、format、NuGet audit、694-file text hygiene、Replay/cleanup/submission/release validators、actionlint `1.7.12`、ShellCheck `0.11.0` 与 Kubernetes `1.36.0` static manifest/artifact Gate 通过。Windows 主机没有 Bash，未独立执行 `bash -n`；真实 SQL、Docker、API-server admission、live Kubernetes、多副本、failover 与长期 soak 未执行，不能把 skip/static Gate描述为现场验收。
- Replay tuple 保持 `openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.104 queued cancellation persistence barrier（2026-08-26）

- 继续对照 [Hangfire `SqlServerWriteOnlyTransaction`](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.SqlServer/SqlServerWriteOnlyTransaction.cs)、[Kubernetes client-go workqueue](https://github.com/kubernetes/client-go/blob/master/util/workqueue/queue.go) 与 [Microsoft Durable Task .NET](https://github.com/microsoft/durabletask-dotnet)。共同启示是：durable state、可运行 identity 与容量释放必须有明确的提交边界；进程内 signal、cache 或 semaphore 不能先于 authoritative state宣布资源可复用。本项目只采用该原则，没有宣称 File/local 提供数据库 transaction 或 durable orchestration backend。
- queued cancellation 的冻结顺序为 `mark terminal/pending → remove FIFO → retain admission slot → persist terminal snapshot → clear pending → release slot`。旧 JobId 先从 runnable FIFO 消失，避免 Worker继续领取；但 admission slot 在 terminal snapshot durable 前一直保留，replacement 因而 fail closed。持久化失败后 pending 保持，重试 cancellation 会持久化同一 terminal state，成功后才释放。
- Worker 已取得 fungible availability token 但尚未开始 Job时，会检查 `LocalQueuedCancellationPersistencePending`；pending 为 `1` 时禁止 unstarted path提前释放 slot。该标志只协调本进程中的 File/local manager，不是跨进程 lease、数据库 fence 或 durable cancellation intent。
- 若 terminal persistence失败后进程立即 crash，旧 durable snapshot仍可能是 `Queued`，startup recovery会按磁盘事实恢复。此时失败的 HTTP/API调用没有 durable acknowledgement，不能根据内存中曾标记 terminal推断取消已提交。正式多副本路径必须继续使用 SQL durable cancellation/lease/fencing语义。
- red/green/regression证据位于 `artifacts/test-results/local-cancellation-persistence-old-failure`、`local-cancellation-persistence-green` 与 `local-cancellation-persistence-regression`；更新后的精确回归为 `AgentJobStoreTests 41/41`、`AgentJobsEndpointTests 50/50`。

### 2.105 local cleanup reaper lease 与非分布式边界（2026-08-26）

- 完整 Unit Gate 暴露 `DeveloperSessionWorkspaceCleanupTests.ReapAsync_ConcurrentProcesses_ClaimAndDeleteOnlyOnce` 的真实失败：`Expected 1 / Actual 2`。本机探针进一步证明当前 `F:` 文件系统上的两个并发 `File.Move(sameSource, differentDestination, overwrite: false)` 都可能成功，因此 rename 不能单独充当跨进程排他 claim。
- 当前实现先验证 `developer-session-cleanup/reaper.lease` 不是 directory/reparse point，再以 `FileMode.OpenOrCreate`、`FileAccess.ReadWrite`、`FileShare.None`、`FileOptions.WriteThrough` 持有整个 local sweep。竞争者无法取得 lease时返回零 sweep结果，记录固定 outcome `reaper-lease-unavailable`，不尝试部分 reconciliation/claim/delete。
- untracked quarantine scan在 `RecordExists` 之后重新读取目录 attributes；目录若已因 stale enumeration 消失，只记录 `quarantine-disappeared`，不得重新创建 custody record。进程退出或崩溃会由 OS 释放 handle；lease文件可以保留，后续 reaper重新取得独占 handle后继续既有 stale-claim recovery。
- 这里的 filesystem share lease只串行化协作的 local reaper。它没有租约 epoch、数据库 fencing token、quorum或跨节点一致性，不能替代 [Kubernetes client-go leader election](https://github.com/kubernetes/client-go/tree/master/tools/leaderelection)、[etcd concurrency](https://github.com/etcd-io/etcd/tree/main/client/v3/concurrency) 或本项目 SQL durable lease。File/local provider仍不得用于多 Pod/RWX/多副本生产队列。
- local reaper lease 的历史定向证据保留在 `artifacts/test-results/workspace-cleanup-reaper-lease`。本轮 exclusive workspace custody 的 red evidence 位于 `artifacts/test-results/kubernetes-exclusive-workspace-custody-red`，green/full Gate 位于 `artifacts/test-results/kubernetes-exclusive-workspace-custody-green-20260826`：静态 Kubernetes 合同 `290/290`，target acceptance `69/69`（`5` skipped），Release `0 warnings / 0 errors`、Unit `1736 passed / 4 skipped / 0 failed`、Integration `1125 passed / 388 skipped / 0 failed`、Python `784 ran / 27 skipped / 0 failed`。Windows 主机没有 Bash，未独立执行 `bash -n`；真实 SQL、Docker、API-server admission、live Kubernetes/CSI、多副本/failover和长期负载仍未验收。
- Replay tuple保持 `openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## Kubernetes Worker workspace custody（生产边界）

- 选型依据对照 Kubernetes 官方 [Persistent Volumes access modes](https://kubernetes.io/docs/concepts/storage/persistent-volumes/#access-modes)、[Deployment strategy](https://kubernetes.io/docs/concepts/workloads/controllers/deployment/#strategy) 与 [`client-go/tools/leaderelection`](https://github.com/kubernetes/client-go/tree/master/tools/leaderelection)。`ReadWriteOncePod` 是 CSI 层的单 Pod 访问约束；`Recreate` 只约束 Deployment replacement；两者都不产生 cleanup owner generation 或数据库 fencing authority。
- 当前正式支持拓扑固定为 `Worker replicas = 1`、Deployment strategy `Recreate`，
  且 `coding-agent-workspace` PVC 必须是 `ReadWriteOncePod` + `Filesystem`。
- 本地 `reaper.lease`（包括 `FileShare.None`）只属于 Worker-local 协调，
  不是 distributed authority，不能作为跨节点 cleanup ownership 或 fencing。
- cleanup rollback Job 前必须冻结新提交、排空活动会话、将 Worker 缩容至 `0`，
  等待旧 Pod 终止和卷释放后再执行。mount conflict 必须 fail closed，
  不得降级为 `ReadWriteOnce` 或 `ReadWriteMany` 来绕过。
- PVC 显式固定 `storageClassName: coding-agent-workspace-rwop`；仓库故意不创建或修改
  cluster-scoped StorageClass。平台缺少该类时 PVC 必须保持 `Pending` 并阻断发布，
  不得退回会随集群配置变化的 default StorageClass。
- 平台提供的 `coding-agent-workspace-rwop` 必须是受审 CSI driver，且 live StorageClass
  必须为 `volumeBindingMode=WaitForFirstConsumer`、`reclaimPolicy=Retain`、
  `allowVolumeExpansion=true`。target acceptance schema v8 只获得该 named StorageClass 的
  cluster-scoped `get`，拒绝 generic `get/list/watch` 和全部 mutation，并用受保护发布输入
  `--expected-workspace-csi-provisioner` exact 比较 provisioner，并用每目标集群受保护的 `--expected-workspace-storage-class-uid` exact 比较 live `metadata.uid`；同名删除重建必须更新批准输入，不能凭名称继续通过。该 UID 必须在 StorageClass bootstrap/变更审批阶段写入受保护的每集群 inventory；Gate 不得先读取 live UID 再回填参数。
- StorageClass/CSI driver 仍必须在目标集群现场验证 `ReadWriteOncePod`、拓扑调度、attach、
  detach/reattach、节点故障与恢复；static/fake evidence 和 API snapshot 只证明对象合同，
  不证明真实 CSI enforcement 或 failover。
- 多 Worker 只有在实现 SQL durable cleanup claim、owner、generation/fencing token、
  heartbeat/expiry、settlement CAS、idempotent physical delete，
  以及 unknown-side-effect/manual-recovery 后才可启用；在此之前 `replicas > 1` 不受支持。

## Live workspace CSI lifecycle acceptance（生产发布阻断 Gate）

- 正式发布前必须在与生产同构的隔离 staging 集群执行 **workspace CSI lifecycle acceptance**；它必须使用一次性 `1Gi`、`ReadWriteOncePod`、`Filesystem` PVC 和 digest-pinned/non-root Probe，绝不能读取、挂载、修改或删除任何 production PVC。
- Gate 绑定 StorageClass、CSIDriver、namespace、source/target Node 的受保护 UID，以及 kubectl、API server、CA、Probe image digest、change ID 和 attempt ID。所有受保护 UID 必须来自独立 inventory/change-control 记录；禁止先读取本次 live 对象的 UID，再把该值回填为“预期值”进行自证。
- 正式 Probe 只允许来自 `.github/workflows/release-csi-probe-image.yml` 生成的 `csi-probe-release-inventory.json`；release 仅发布 `repository@sha256:...`，不发布 mutable tag，`latest`、SemVer tag 或 source-SHA tag 都不得作为 Gate 输入。
- release inventory 必须连同 provenance/SBOM attestation bundle、CycloneDX SBOM、HIGH/CRITICAL vulnerability report、verification JSON 和 `SHA256SUMS` 一并归档；经独立 change-control/cluster inventory 批准后，inventory 中的 exact `imageReference` 才可传给 `--expected-probe-image`。
- 禁止从 live Pod 的 `imageID` 反推预期 Probe digest，也禁止先读取本次运行的镜像 digest 再回填参数自证；runner 观测到的 runtime `imageID` 只能与事先批准的 `--expected-probe-image` 做 exact equality。
- 通过标准是：source 写入并 durable flush、source VolumeAttachment 可观测、target contender 至少 30 秒不能抢占 RWOP、source Pod 删除且原 attachment UID 完全消失、不同 target Node 生成新的 attachment UID、target 读取的 canary SHA-256 与 source 完全一致、target 再次 detach。
- 测试 PVC/PV 使用 `Retain`。无论成功还是 PVC 创建后的失败，runner 都不自动删除 PVC/PV；证据必须明确移交给独立的 operator cleanup workflow，并由操作者按 custody token、change ID 和审批记录完成清理。Probe Pod 可以 best-effort 清理，但不得把 Pod 清理扩展为存储清理。
- 该 Gate 只证明受控的 orderly detach/reattach 和持久数据恢复；它**不是** **non-graceful node failure** 验收，也不证明断电、kubelet 永久失联、out-of-service taint、控制面/网络分区、跨可用区灾备或底层存储故障恢复。上述场景必须使用独立的破坏性演练、隔离授权和证据合同。
- Windows 本机执行的 static contract、fake client、manifest 检查、unit/integration test 或 skipped Gate 均不构成 live CSI 结果；只有在真实 Linux/Kubernetes/CSI 环境生成、通过 validator 校验并带 SHA-256 sidecar 的 evidence 才能计入发布审批。


### 2.104 Developer finish 的 latest-mutation verification generation（2026-08-26）

- Prompt 中“请先测试再结束”不是生产边界：模型可能在测试后继续改代码，也可能先修改再完整回滚，或在 durable takeover 后错误复用旧成功结果。终止资格因此由宿主状态机维护。成功且含实际 edit 的 `applyTextEdits` 才递增 `WorkspaceMutationGeneration`，并同时清空 command 与 final-patch freshness。
- 默认 `finish` 不再只检查 `HasChanges`。新 durable round 使用 `DeveloperFinishVerificationPolicy=bound-command-and-patch-receipts-after-latest-mutation/v4`，要求最新 generation 同时拥有 exact bound build receipt、exact bound test receipt，以及 `ChangeCount > 0` 的 exact final patch receipt。完整回滚到 baseline 后，真实 Tool Executor 会清空 `session.Changes`，`getDiff` 返回失败；即使生成 `ChangeCount=0` 的审计 receipt，也不能推进完成资格。
- `developer-command-verification-receipt/v1` 继续把 build/test 绑定到当前 tool-session identity、workspace incarnation、deterministic round/action operation 与 terminal `CommandResult`。`developer-final-patch-verification-receipt/v1` 则把 `getDiff` 绑定到当前 tool-session identity、workspace ID/generation、deterministic inspection operation 和 order-independent canonical patch-set digest。路径、文件集合、patch operation、原/新内容、unified diff、reason、session、round/operation 或 workspace generation 漂移都 fail closed；raw source/diff 只进入 SHA-256，不进入 receipt payload。
- Durable 语义继续以 frozen prompt 为版本载体。live round 与 takeover 都按 accepted action/observation 顺序重建 expectation；已 prepared 的 v3 round 仍只要求 bound command receipts，v2、`build-test-after-latest-mutation/v1` 和无 marker round 分别保持 command-backed、成功-observation 与 legacy 合同，防止新二进制在 crash recovery 中追溯改变已有决策。没有 durable identity 的 session 继续使用 v2。
- `Agent:RequireFreshDeveloperVerificationBeforeFinish` 默认开启，并在 base、Production 与 Kubernetes 配置显式锁定为 `true`。Production Worker 若显式关闭会在依赖注册阶段失败；该开关只为非生产 legacy/compatibility 测试保留，不能成为生产降级开关。
- 这项改进遵循 Gemini CLI、Codex、OpenHands 与 SWE-agent 体现的共同原则：策略和 completion authority 必须位于宿主边界，trajectory/event history 必须可恢复，最终 artifact 必须可独立核对。这里新增的是项目自身的 deterministic command-and-patch completion invariant；它不能证明命令覆盖充分，也不替代隔离 runtime、orchestrator validation、真实 SQL/Docker/Kubernetes/CSI、供应链发布或长期故障演练。
- 冻结 Replay tuple 未改变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.106 Developer receipt capability readiness（2026-08-26）

- 原 ECDSA Developer receipt authenticator 只在真正 `Sign`/`Verify` 时检查 trust bundle 到期和 signing-key revocation。Worker readiness 不知道该能力已经失效，可能继续领取 Developer 工作，直到 `finish` 阶段才失败；生产边界因此必须在任务外暴露当前 signer capability，而不是把首个业务失败当探针。
- 新增低敏感度 `DeveloperReceiptAuthenticationRuntimeStatus`。状态只表达 `Disabled`、`Ready`、`TrustBundleNotYetValid`、`TrustBundleExpired`、`SigningKeyInactive`、`Unavailable`，以及 enabled/can-sign、bundle 当前有效、key active、bundle sequence、bundle expiry、计划撤销 UTC；不包含 key ID、文件路径、digest、PEM、签名或异常正文。ECDSA 实现在锁内按共享 `TimeProvider` 动态计算状态，disposed 和状态读取异常都 fail closed。
- `developer-receipt-authentication` health check 仅注册到 Worker 的 `ready` tag。Production finish policy 必须要求 authenticated receipt，因此 disabled/unavailable、尚未生效、已到期和 inactive/revoked 都为 `Unhealthy`；距离最早 signing capability deadline 小于等于 `604800` 秒为 `Degraded`。现有 readiness writer 对 `Degraded` 与 `Unhealthy` 都返回 HTTP `503`。API-only host 不加载私钥也不注册该检查；非生产 Worker 若 finish policy 不要求认证 receipt，则不会因为认证关闭而错误变成 unready。
- `ExpirationWarningSeconds` 合法范围为 300–2592000 秒，Production exact 锁定 `604800` 秒。base Production JSON、Worker-only Kubernetes ConfigMap、启动校验、单元/集成测试和 Kubernetes mutation contract 共同阻止缺失或漂移。probe 不执行虚假签名、不写 journal，并在预先取消时先传播 cancellation。
- 运维轮换使用新的 `coding-agent-developer-receipt-signing-vNNNN` 与 `coding-agent-developer-receipt-trust-vNNNN` immutable Secret，更新 `TrustBundleSha256`、`MinimumTrustBundleSequence` 和 Deployment Secret 引用后 rollout/restart Worker。当前 signer 不热加载；覆盖旧 Secret、只修改 projected volume 或关闭 authenticated/fresh finish policy都不是恢复方案。
- 该 readiness 只证明当前 Worker 进程已加载材料的时间/revocation 状态；代码级 SQL/local claim admission 已在 2.107 落地。它仍不证明 HSM/KMS、external signer、真实私钥 custody、跨副本 sequence 一致、Kubernetes rollout、active execution drain、长时 soak、HA/灾备或证书/Secret 轮换已经现场通过。
- 冻结 Replay tuple 未改变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.107 Developer receipt pre-claim admission（2026-08-26）

- Kubernetes readiness 不会停止没有业务 Service 的 Worker 后台 SQL poll。为避免 signer 已进入 `Degraded`/`Unhealthy` 而进程继续领取工作，readiness 与 runtime admission 现在共同依赖 `DeveloperReceiptAuthenticationCapabilityEvaluator`；两条路径不会分别实现时间、revocation 或异常语义。
- `DeveloperReceiptAuthenticationWorkerExecutionAdmissionGate` 已加入现有 composite gate，顺序为 deployment-route → Developer receipt → Docker。它在 durable/local run 与 decision-recovery claim 前执行；receipt deny 会 short-circuit 后续 Docker probe。`NotRequired` 与 `Ready` 允许，`Expiring`、not-yet-valid、expired、inactive/revoked 和 unavailable 全部拒绝，retry 为固定 30 秒。
- 到达 Production 七天 warning horizon 的精确边界就停止新 claim，以便先 drain 再 rollout versioned immutable Secret。gate 每次读取进程本地 runtime status，不执行签名、不访问私钥正文、不保留长期 capability cache；异常统一成为固定 `developer-receipt-authentication-unavailable`，不会把 key ID、路径、digest、PEM、签名或异常正文写入 decision/metric。
- claim 前没有可信任务类型，因此当前策略是 Worker 级 global fail-closed：签名能力异常会同时阻断 Developer、非 Developer、run 与 decision recovery 的新 claim。这比只按任务类型局部拒绝更保守，但会扩大轮换事故的可用性影响；运维必须在七天窗口前完成 rollout。
- gate 不撤销已经领取的 execution，也不把 readiness 503 当作 active-task cancellation。当前进程中的 active run/decision 继续受 lease、heartbeat、finish/recovery 和 shutdown deadline 约束；signer 在 execution 中途失效时的最终 drain/finish 行为仍需下一轮专门审计。
- Production host contract 测试证明 Worker 注册 evaluator、receipt gate 与 composite gate，API-only 均不注册；专项测试覆盖 warning 边界、全部状态映射、异常去敏、pre-cancel、短路和有限 reason allowlist。既有 manager-level 测试已证明任意 deny gate 会使 run/decision claim 计数保持为零并在 gate 恢复后重新开始领取。
- 冻结 Replay tuple 未改变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.108 Active execution Developer receipt signer recovery（2026-08-26）

- pre-claim admission 只能阻止新任务，不能消除 active execution 中 `CanSign` 与真实 `Sign()` 之间的 TOCTOU。authenticated durable build/test 与 final patch receipt 现在对 `CanSign=false`、capability 读取异常和真实签名运行时失败统一 fail closed；禁止 unsigned downgrade。
- 新增固定低敏感度 `DeveloperReceiptSigningUnavailableException`。它不继承 `InvalidOperationException`、不保留 inner exception，外部只能看到固定 public message、`developer_receipt_signing_unavailable` 与 30 秒 retry contract；底层 key/material/路径/异常正文不会进入 Job、observation 或日志。
- `DeveloperAgent` prompt 前置检查与 `DeveloperToolExecutor` receipt materialization 使用同一异常边界。signer 故障不会生成 rejected tool completion；durable Developer step 保持 `Prepared`，已完成 command operation 保持 `Verified`。
- durable `AgentJobManager` 捕获专用异常后保留 `Running/Planning`、RunId、RunAttemptId、attempt number 与冻结 deadline，持久化 `NextAttemptAt=now+30s` 和 `job.developer-receipt-signing-recovery-scheduled`，然后释放当前 Job lease。后续 takeover 必须使用更高 fencing token。
- 恢复路径先读取 durable command/step journal：已验证的 restore/build/test 不得重复物理 dispatch，只补缺失的 authenticated receipt/observation。RunAttempt 只有在正常成功、失败、取消或既有 manual-recovery 合同下才终态化。
- 新增 recovery count/delay telemetry；Integration 证明第一次 signer 故障后 lease 已释放、RunAttempt 仍为 `Running`、没有 terminal/manual-recovery 事件，测试推进 not-before 后第二次执行沿用同一 RunAttempt并成功。
- 该实现仍是进程内 ECDSA capability 的恢复合同，不等同于 external signer/HSM/KMS 的 production SLA。真实故障注入必须覆盖 timeout、rate limit、partial outage、mixed bundle sequence、rollout/rollback、长时 outage、deadline/cancellation 竞争与多 Worker failover。
- 冻结 Replay tuple 未改变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.109 Cancellation-aware external signer provider boundary（2026-08-26）

- AWS KMS、Azure Key Vault/Managed HSM 与 Google Cloud KMS 的官方 .NET 客户端都提供异步签名和 cancellation/deadline surface。为避免 remote signer 通过同步阻塞占用 Worker thread，receipt authenticator 现在提供 `SignAsync(string, ReadOnlyMemory<byte>, CancellationToken)`；本地 ECDSA 使用默认兼容路径，remote adapter 必须 override。
- command 与 patch receipt protocol 增加 cancellation-aware v3 materialization，并保持既有 authentication domain、subject、binding、schema 与 verification合同不变。build、test、final patch 均从 `DeveloperToolExecutor` await async signer；没有 unsigned fallback。
- 新增 provider-level `DeveloperReceiptAuthenticationProviderUnavailableException`。该类型只表示 adapter 已确认的 transient provider failure，正文固定、无 inner exception；workflow boundary 再将其转换为既有 `DeveloperReceiptSigningUnavailableException`，所以 Job/event/observation 不保存 provider endpoint、request ID、key path、SDK body 或异常正文。
- adapter 分类规则是 allowlist，不是 `catch (Exception)`：用户/host cancellation 直接传播；`ArgumentException`、输入 canonicalization、配置错误、程序 bug 和未知 provider exception不得转换为 transient recovery；timeout、429/throttle、503/unavailable、明确 HSM session loss 只有在 provider 语义确认可重试且 caller token 未取消时才允许转换。
- durable recovery not-before 测试现在先证明 `NextAttemptAt` 仍在 20 秒以上且 250 ms 内没有第二次 orchestrator invocation，再推进 fake store due time；这固定了“持久化 30 秒延迟，而不是立即 hot loop”的合同。
- 代码级 async/typed 边界不是 external KMS/HSM 验收。当前仍只有进程内 ECDSA 实现；vendor adapter、bounded per-call deadline、SDK retry budget、circuit breaker、workload identity、真实签名/验证 wire test、secret-free telemetry、mixed sequence rollout与长期 outage均未落地。
- 官方参考：[Azure SDK for .NET](https://github.com/Azure/azure-sdk-for-net)、[AWS SDK for .NET](https://github.com/aws/aws-sdk-net)、[Google Cloud .NET](https://github.com/googleapis/google-cloud-dotnet)、[Temporal .NET SDK](https://github.com/temporalio/sdk-dotnet)。
- 冻结 Replay tuple 未改变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.110 Developer receipt signer durable recovery budget（2026-08-26）

- external signer transient outage 原先只有固定 30 秒 not-before，但没有 durable attempt ceiling；长期 outage 会无限重放同一 RunAttempt。现在 `DeveloperReceiptSigningRecoveryCount` 随 Job snapshot 持久化，历史缺失字段按 `0` 兼容，负数 durable state fail closed。
- 独立 backoff 使用指数 base delay与仅正向 jitter，默认 `30s -> 60s -> 120s -> 240s -> 300s cap`，jitter ratio `0.2` 只允许延后。initial startup validation 下限固定 30 秒，防止配置产生 hot loop；max 必须不短于 initial。
- 默认自动恢复上限为 5。每次 scheduled event携带 durable attempt；超过上限时清空 `NextAttemptAt`，记录 `job.developer-receipt-signing-recovery-exhausted` 和 `coding_agent.developer_receipt_signing.recovery_exhausted`，再通过既有 fenced finalization使同一 RunAttempt进入 `ManualRecovery`。poller 不得继续自动调用 orchestrator。
- `MaxAttempts=0` 是显式 fail-closed 配置：第一次 typed transient failure直接耗尽并进入 manual recovery，而不是绕过签名或无限 retry。caller cancellation、`ArgumentException` 和未知异常继续不消费该预算。
- 故障注入证明两次 outage持久化 30/60 秒 base delay、due time推进后 same-attempt takeover、耗尽后恰好一次 manual recovery、随后 1.2 秒无额外 claim；backoff单测固定正向 jitter、cap与非法 attempt，options测试固定所有范围和 max/initial关系。
- 完整验证为 Release build `0 warnings / 0 errors`、Unit `1844 passed / 4 skipped / 0 failed`、Integration `1163 passed / 388 skipped / 0 failed`、Python `860 ran / 27 skipped / 0 failed`、format、736-file text hygiene、Replay preflight与 Kubernetes `1.36.0` static Gate attempt `local-20260826-signer-recovery-budget`。static/skipped evidence不替代真实 SQL/Docker/API-server/CSI/KMS/HSM现场验收。
- 对照 Google Cloud KMS generated settings 的 bounded timeout/retry与 Temporal attempt/cancellation分离原则，本轮只完成 workflow durable budget。具体 provider adapter仍必须增加 per-call deadline、比 workflow budget更小的 SDK retry budget、非合作调用隔离、429/503/session-loss fault injection、workload identity和真实 staging evidence。
- 冻结 Replay tuple 未改变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.111 External signer bounded execution/quarantine（2026-08-26，星期三）

- 上一轮只为 workflow durable recovery建立 attempt ceiling，仍缺少 provider调用本身的进程内物理并发上限。当前 `BoundedDeveloperReceiptAuthenticator`补上 soft timeout、cancellation grace、fail-fast admission与 settlement retention；默认 `10s + 2s grace`、每 Worker最多 `2` 个 signing operation。该能力是**process-local bounded execution/quarantine**，不是跨 Pod/Worker共享的 durable control plane。
- provider adapter在返回 `ValueTask` 前的同步阻塞现在由 `Task.Run`隔离。此隔离只保护 executor线程和并发上限，不认可同步 SDK/network I/O作为正式实现；兼容性的同步 `Sign`也会阻塞等待同一 bounded `SignAsync`路径，不再直接绕过 semaphore/deadline，正式 `DeveloperToolExecutor`仍继续 await cancellation-aware async入口。
- logical caller与物理 provider operation不再共享同一释放时点。hard deadline、caller cancellation或 deadline/control boundary failure可以先结束 caller，但 slot仍由 settlement continuation持有；slot必须覆盖 **provider task settlement、`CancellationToken` callback drain、CTS dispose**，三者全部完成后才归还。
- 单独处理 `CancellationTokenSource.CancelAsync()` callback drain：如果 provider task已经 settlement而 callback仍阻塞，lease转为 `reason=cancellation-drain`。这避免失控 SDK把 callback work留在后台，同时又立即接纳下一批调用。provider task与 deadline同时完成时，CAS ownership保证只释放一次。
- saturation不建立无界 waiter，立即抛固定低敏感度的 `DeveloperReceiptAuthenticationProviderUnavailableException`；未知 provider异常、配置/程序错误继续原样传播，不能因 boundary存在而被误分类为 durable transient recovery。
- host dispose后拒绝新的 sign/status/verify调用；inner provider延迟到所有物理 operation、cancellation drain和已进入 inner的非签名调用全部归零后才 dispose。late settlement continuation仍可能拥有 slot，因此 semaphore不会在 host dispose时提前销毁。
- `AddCodingAgent`现在自行注册 mandatory hosted startup validator，composition root无需第二次注册。validator直接解析最终 options与最终 authenticator并调用 static guard，不能再通过替换 guard service伪造检查对象；enabled配置必须解析为 `BoundedDeveloperReceiptAuthenticator`，disabled配置必须精确解析为 `DisabledDeveloperReceiptAuthenticator.Instance`。未来 adapter只能装入 boundary内部，正式 host不得移除 mandatory hosted services。
- 观测面新增 provider deadlines/abandonments/admission rejections与 in-use/abandoned-retained gauges，固定低基数 reason覆盖 `hard-deadline`、`caller-cancelled`、`boundary-failure`、`cancellation-drain`和 `concurrency-saturated`。测试还证明 hostile meter listener不能破坏 lease ownership。
- 定向测试已经覆盖正常完成、非合作 provider、caller cancellation、soft cancellation、同步入口重入 boundary、setup取消不启动 provider、无关 cancellation不误分类、deadline竞态/control fault、callback drain、status/verify dispose lease、指标和 final DI replacement startup拒绝；这些是进程内 deterministic evidence，不是外部 service验收。
- 官方 GitHub参考：
  - [Azure Key Vault `CryptographyClient`](https://github.com/Azure/azure-sdk-for-net/blob/main/sdk/keyvault/Azure.Security.KeyVault.Keys/src/Cryptography/CryptographyClient.cs)
  - [AWS KMS `IAmazonKeyManagementService`](https://github.com/aws/aws-sdk-net/blob/master/sdk/src/Services/KeyManagementService/Generated/IAmazonKeyManagementService.cs)
  - [Google Cloud KMS generated client](https://github.com/googleapis/google-cloud-dotnet/blob/main/apis/Google.Cloud.Kms.V1/Google.Cloud.Kms.V1/KeyManagementServiceClient.g.cs)
  - [Temporal .NET `ActivityExecutionContext`](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Activities/ActivityExecutionContext.cs)
- 与这些官方 surface对照后的结论仍是：当前仓库**没有真实 AWS/Azure/GCP/HSM adapter**，没有 vendor SDK timeout/retry/credential集成和 wire-level sign/verify evidence，也**没有跨 Worker durable operation fencing**。process-local slot不能阻止进程崩溃、替换 Pod或第二个 Worker再次发起语义相同的远端签名。
- static/skipped Gate不等于真实 KMS/HSM、SQL Server、Docker、目标 Kubernetes、多副本/failover或长期故障注入验收。整体生产化仍未完成，不能把“边界代码已存在”写成 external signer已经 production ready。
- Replay tuple冻结不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.112 Retained signing capacity readiness与恢复迟滞（2026-08-26，星期三）

- 外部 KMS/HSM的异步/cancellation surface并不自动提供本系统所需的并发上限、hard deadline、orphan settlement与准入语义。Azure Key Vault `CryptographyClient.SignAsync`和Google Cloud KMS generated `AsymmetricSign` settings继续作为adapter设计参考；vendor SDK timeout/retry必须被纳入外层预算，不能与外层 recovery叠加成无界 attempts。
- 本轮把 capacity故障定义为**所有 signing slots均由 retained/abandoned physical operations占用**。普通合作性签名暂时使用全部 semaphore slots时，额外调用仍按 `concurrency-saturated` fail fast，但 runtime capability保持 Ready，避免正常突发流量造成 Kubernetes readiness抖动。
- retained full saturation产生 `SigningCapacitySaturated`：`CanSign=false`，health为 Unhealthy，pre-claim gate停止新的 durable/local run与decision-recovery claim。trust bundle、key active/revocation与material字段仍按真实状态报告，不能把容量故障误写成key失效。
- 任一 retained operation完成后，释放顺序固定为 physical semaphore slot先归还，再减少 retained计数。随后进入 `SigningCapacityRecovering`：`CanSign=true`允许已领取工作完成 authenticated receipt，但 readiness与new-work admission继续保持 drained。existing-work completion与new-work intake由此明确分离。
- recovery stability默认30秒，允许范围1至300秒，使用`TimeProvider`单调timestamp而非UTC墙钟；Recovering期间再次达到retained full saturation会回到Saturated并重新开始窗口。只有窗口完整通过后才转回Ready。
- 新counter `coding_agent.developer_receipt_signing.provider_capacity_transitions`只允许单一低基数tag `state=ready|saturated|recovering`并仅在transition写入。应结合`provider_slots.in_use`、`provider_slots.abandoned_retained`、deadlines、abandonments和admission rejections判断故障，而不是按health probe频率计数。
- Kubernetes生产合同固定`DeveloperReceiptAuthentication__SignCapacityRecoveryStabilitySeconds=30`并拒绝缺失或漂移。`SigningCapacitySaturated`和`SigningCapacityRecovering`均映射readiness 503与固定30秒admission retry；readiness失败只停止新流量/新claim，不终止容器或取消active execution。
- 完整验证通过：locked restore、format、Release build `0 warnings / 0 errors`、Unit `1885 passed / 4 skipped / 0 failed`、Integration `1167 passed / 388 skipped / 0 failed`、Python `866 ran / 27 skipped / 0 failed`、742-file text hygiene、Replay preflight与Kubernetes `1.36.0` Windows Gate attempt `local-20260826-signer-capacity-readiness`。deterministic tests覆盖普通并发不误报、full retained saturation、release后Recovering、existing-work在Recovering继续签名、单调窗口、再次饱和重置、transition metric低基数，以及health/admission投影；这些证据仍不是vendor wire-level或现场Kubernetes验收。
- capacity状态是进程本地的。每个Worker各自拥有`MaxConcurrentSignOperations`，扩容会线性增加总物理并发；当前没有跨Worker durable provider-operation identity/fencing，也无法在进程崩溃后确认远端sign operation最终状态。
- 当前仓库没有真实AWS/Azure/GCP/HSM adapter、credential federation、provider audit reconciliation或长期故障注入证据。真实KMS/HSM、SQL Server、Docker、目标Kubernetes、多副本/failover和outage/soak仍未验收，整体生产化不能宣称完成。
- Replay tuple冻结不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.113 Signing slot release invariant fail-closed（2026-08-26，星期三）

- .NET runtime的`SemaphoreSlim.Release`会在count超过maximum时抛`SemaphoreFullException`；因此release返回前不能把capacity视为已归还。旧boundary catch后仍减少retained状态，存在从损坏bookkeeping错误进入Recovering/Ready的风险。
- 当前settlement顺序固定为：尝试physical semaphore release；仅在成功后减少`provider_slots.in_use`与对应retained reason；再允许`SigningCapacitySaturated → SigningCapacityRecovering`。release失败时gauges与retained ownership保持占用，避免telemetry和readiness伪造恢复。
- release异常锁存process-local capacity fault。runtime保持`SigningCapacitySaturated`，`CanSign=false`，health/pre-claim继续drain；`SignAsync`在接触provider前以固定`capacity-invariant-failure`拒绝。单调30秒恢复窗口不能清除此状态。
- 新counter `coding_agent.developer_receipt_signing.provider_capacity_invariant_failures`只允许`reason=slot-release-failed`；它与`provider_admission_rejections{reason=capacity-invariant-failure}`共同构成P0信号。禁止输出exception正文或material identity。
- deterministic injection把semaphore提前填到maximum，使late settlement稳定触发release failure；测试固定Saturated latch、direct sign fail-closed、provider call count不增加与metric单tag。
- 完整验证为locked restore、format、Release build `0 warnings / 0 errors`、Unit `1886 passed / 4 skipped / 0 failed`、Integration串行复验`1167 passed / 388 skipped / 0 failed`、Python `866 ran / 27 skipped / 0 failed`、742-file text hygiene、Replay preflight与Kubernetes `1.36.0` Windows Gate attempt `local-20260826-signer-slot-release-invariant`。首次把Integration与Kubernetes render并行会在artifact重建窗口产生7个`rendered-base.yaml`不存在的编排失败；Gate完成后未改代码重跑全部通过。
- process replacement是本地capacity latch的唯一恢复方式，但replacement前仍必须通过provider-side audit仲裁旧请求；当前没有跨Worker durable remote-operation fencing，restart不能证明远端sign operation最终状态。
- 当前没有真实AWS/Azure/GCP/HSM adapter或live provider证据。该修复只收紧本地lease accounting invariant，不等于external signer已经production ready。
- Replay tuple冻结不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.114 Attempt-bound Kubernetes artifact read barrier（2026-08-26，星期三）

GitHub `actions/upload-artifact`自v4起用immutable artifact与唯一名称避免多个job静默修改同一产物；其覆盖语义是删除旧代际再创建新代际。仓库内的Kubernetes Gate虽然必须复用固定本地目录，但消费者现在采用同等的代际绑定，而不是读取“碰巧存在”的rendered文件。

1. `KubernetesSecretIsolationTests`的两个generated YAML入口统一改为`ReadVerifiedKubernetesArtifact`。helper只允许固定文件名，并把`gate-status.json`的schema、attempt ID、terminal state、length与lowercase SHA-256当作发布边界。
2. `state=running`最多等待60秒；prepare/rebuild期间的文件缺失、I/O和JSON半写只作为短暂未发布处理。`failed`、未知state、非canonical schema、重复/缺失binding、非法length/hash以及payload mismatch全部立即fail closed。
3. helper读取status bytes、读取payload、再读取status bytes；只有两次status完全相同且payload的长度/摘要匹配时才用strict UTF-8解码。该seqlock式读取阻止旧status与新payload、旧payload与新status或两个attempt之间的混合快照。
4. 并行复验中，Kubernetes定向attempt `local-20260826-kubernetes-artifact-read-barrier`和全量attempt `local-20260826-kubernetes-artifact-read-barrier-full`均与Integration `1167 passed / 388 skipped / 0 failed`同时通过，未再出现上一轮7个render artifact瞬时缺失。全量门禁另通过locked restore、format、Release build `0 warnings / 0 errors`、Unit `1886/4 skipped`、Python `866/27 skipped`、742-file text hygiene与Replay preflight。
5. 上一轮的串行执行建议只是一项临时规避，现已由verified read合同取代。Integration与manifest Gate可以并行，但新增测试不得直接读取mutable generated artifact；若不能经attempt/length/hash绑定，则必须视为无可信发布代际。
6. 该屏障不证明远端CI artifact custody、GitHub Actions真实上传/下载、target cluster或其他生产依赖已验收，整体生产化仍未完成。

官方参考：

- [GitHub `actions/upload-artifact`](https://github.com/actions/upload-artifact)
- [GitHub artifact v4 migration](https://github.com/actions/upload-artifact/blob/main/docs/MIGRATION.md)
- [Kubernetes readiness/startup probes](https://kubernetes.io/docs/concepts/configuration/liveness-readiness-startup-probes/)

Replay tuple不得修改：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.115 Azure Key Vault provider possession、egress与恢复边界（2026-08-26，星期三）

本轮把此前仅有的remote-signer bounded contract接到一个实际Azure Key Vault adapter，但不把“存在adapter”误报为live production acceptance。

1. provider选择在startup配置阶段完成：`local-pem`加载PKCS#8 private key；`azure-key-vault`只加载public trust bundle、显式Workload Identity参数和versioned Key URI。两类配置不能混用，API-only host仍禁止加载任何signing配置。
2. Azure路径不接收receipt原文，只接收canonical input的32-byte SHA-256 digest。REST request固定`alg=ES256`和Key Vault API `2025-07-01`；返回必须是exact configured `kid`、canonical base64url与64-byte P1363。
3. remote provider不是trust root。每个provider签名必须先由digest-pinned local trust bundle验签，成功后才构造可发布receipt；错误key/version/algorithm/signature是permanent fail-closed，不进入无限recovery。
4. Workload Identity不用`DefaultAzureCredential`。tenant、client和federated token path显式配置，token获取和Key Vault调用都使用同一显式CONNECT proxy；handler关闭redirect、cookie和automatic decompression，并限制connection count/lifetime、per-attempt timeout和response size。
5. startup possession probe走最终bounded DI boundary，证明credential、network、RBAC、key possession和local trust binding在同一条生产调用链上成立。transient provider outage不杀死host，但readiness与pre-claim admission保持drain；permanent failure停止startup。
6. recovery service只处理transient state。provider一旦返回permanent metadata/signature/config/trust失败，`RequiresProviderRecoveryProbe=false`，不会每30秒制造无限失败流量。availability transition metric只有`state=available|unavailable`。
7. GitHub对照仍支持现有总体方向：LangGraph强调durable resume；Microsoft Agent Framework把checkpoint和OpenTelemetry作为workflow能力；OpenAI Agents SDK区分sandbox、sessions、guardrails和tracing；OpenHands明确sandbox/backend隔离。这些框架都不能替代本项目对command journal、fencing、secret isolation、receipt trust和provider physical settlement的专用合同。
8. 当前REST adapter与`Azure.Identity 1.14.2`是受网络恢复失败约束的暂行locked实现，不是长期依赖终点。迁移到官方`CryptographyClient`前必须维持完全相同的digest-only、exact-kid、P1363、bounded retry、explicit proxy、local reverify和redaction语义。
9. 定向54项测试通过；完整仓库Gate和live Azure证据尚未完成。本节只记录代码级生产边界，不构成正式生产签字。

官方/GitHub参考：

- [Azure Key Vault REST Sign 2025-07-01](https://learn.microsoft.com/rest/api/keyvault/keys/sign/sign?view=rest-keyvault-keys-2025-07-01)
- [Azure WorkloadIdentityCredential](https://learn.microsoft.com/dotnet/api/azure.identity.workloadidentitycredential)
- [Azure Key Vault RBAC guide](https://learn.microsoft.com/azure/key-vault/general/rbac-guide)
- [OpenHands](https://github.com/OpenHands/OpenHands)
- [LangGraph](https://github.com/langchain-ai/langgraph)
- [Microsoft Agent Framework](https://github.com/microsoft/agent-framework)
- [OpenAI Agents SDK](https://github.com/openai/openai-agents-python)

Replay tuple冻结不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


### 2.116 Azure Key Vault overlay 的 source/rendered 双重准入与发布代际证据（2026-08-26，星期三）

本节在 2.115 的 provider runtime 合同之上补齐 Kubernetes 部署层，不把“adapter 已存在”或“Kustomize 能渲染”误写成可生产部署。

1. **原子 provider switch**：Azure overlay 的 ConfigMap patch 必须一次性选择 `azure-key-vault`、用 YAML `null` 删除 local `SigningKeyPath`，并提供完整 versioned Key URI、signing key ID、tenant/client、federated token path、显式 CONNECT proxy 和 bounded retry。source validator 检查 exact key set；rendered validator 要求 `SigningKeyPath` 不再出现，防止 merge 后同时保留 local 与 remote provider 输入。
2. **secretless workload identity**：ServiceAccount annotation 与 ConfigMap tenant/client exact 相等；Pod 继续 `automountServiceAccountToken: false`，仅显式投射 audience `api://AzureADTokenExchange`、3600 秒、命名路径的短期 token。Azure client secret、ambient proxy 环境变量和直接 public egress 均不属于授权合同。
3. **私钥物理移除**：rendered Worker 不得包含 `materialize-developer-receipt-signing` init container、local signing source/material volumes、private-key Secret 名称或 `/opt/coding-agent/developer-receipt-signing` mount。public trust Secret、path、digest、minimum sequence、read-only subPath mount 必须保留，以继续执行本地 P-256 验签。
4. **Kustomize merge-key 回归**：Kubernetes `volumeMounts` 的 strategic-merge key 是 `mountPath`。此前 patch 用 `name` 删除 private-key mount，实际渲染会替换完整 mount list，导致 workspace、deployment route、Docker TLS、OTLP TLS 和 trust bundle 同时消失。现已改为按 private-key `mountPath` 删除；mutation test 会把该 patch 改回按 `name` 并要求 validator fail closed。
5. **双层 validator**：`validate_azure_key_vault_overlay.py` 先验证 overlay exact file set、Kustomization 和 source patch，再验证真实 Kustomize 输出。它不依赖“grep 到某个字段就算通过”，而是同时检查禁止项、保留项、identity cross-binding、token projection、proxy、Key URI、SHA-256、strict UTF-8/LF/final-LF 和关键 mount 集合。
6. **mutation evidence**：`test_azure_key_vault_overlay.py` 的 18 项变异覆盖 incomplete switch、错误 merge key、tenant/client drift、local material 残留、错误 audience/path/expiration、ambient proxy、client secret、public trust mount 丢失、`automountServiceAccountToken` 恢复和 unversioned Key URI。本轮定向结果 `18 passed / 0 failed`，完整 Python discovery 为 `888 ran / 27 skipped / 0 failed`。
7. **artifact custody**：Kubernetes manifest artifact contract 从 6-file 扩展为 7-file，新增 `rendered-azure-key-vault-overlay.yaml`。Windows/Linux Gate 都先生成 base 与 overlay，再对二者执行 strict kubeconform 与 kube-linter，最后把 exact 文件集合、长度和 SHA-256 绑定到 attempt terminal status，拒绝 partial/mixed generation。
8. **参考项目差距**：[Flux source-controller](https://github.com/fluxcd/source-controller) 强调 revision/digest-bound artifact；[Sigstore policy-controller](https://github.com/sigstore/policy-controller) 与 [Kyverno](https://github.com/kyverno/kyverno) 把签名/attestation policy 放到 admission；[Argo Rollouts](https://github.com/argoproj/argo-rollouts) 将 canary analysis 与 abort/rollback 作为控制面；[OpenHands](https://github.com/OpenHands/OpenHands) 与 [SWE-agent](https://github.com/SWE-agent/SWE-agent) 的 runtime/backend 分离再次说明 Agent trajectory 不应承载执行秘密。本项目已补 artifact 与 static policy，但 target-cluster admission、自动 progressive delivery 和 live cloud acceptance 仍是明确差距。
9. **完整本地证据**：locked restore、format verify、Release build `0 warnings / 0 errors`、Unit `1930/4 skipped`、Integration `1167/388 skipped`、Python `888/27 skipped`、755-file text hygiene、Replay/cleanup/submission/release preflight 与 Windows Kubernetes attempt `local-full-gate-20260827-1` 均通过。Windows Gate 报告 Kubernetes `v1.36.0`、9-schema fixed bundle、Azure source/rendered contract、strict schema/security lint 和 7-file terminal artifact 全部成功。
10. **不能越界的结论**：overlay 仍含 placeholder，不能原样部署；本机 NuGet TLS EOF 使本轮 restore 使用 `--ignore-failed-sources -p:NuGetAudit=false`，但 CI NuGet vulnerability audit 保持强制；Linux Gate 尚未在本机执行；真实 Entra federation、sign-only key-scope RBAC、approved CONNECT proxy、Key Vault audit/故障注入、multi-node rollout 与 soak 均未完成。因此只能声明本地静态/合同 Gate 通过，不能声明 Agent 已完成生产验收。

Replay tuple 冻结不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.117 环境绑定 Azure release expectation 与外部批准绑定（2026-08-27，星期四）

2.116 的双重准入仍只能证明仓库 placeholder overlay 的结构正确。本轮新增 `validate_azure_key_vault_release_manifest.py`，把最终 release-rendered bytes 与环境批准值机器绑定，避免“示例静态 Gate green，但发布时手工替换值未被任何受保护 expectation 约束”的缺口。

1. **外部批准根**：strict `coding-agent-azure-key-vault-release-expectations/v1` JSON 本身必须由外部 SHA-256 pin；source commit 与 change ID 也由 CLI 独立注入并与 JSON exact 比较，禁止只相信文件自述。
2. **环境 exact binding**：expectation 同时绑定 manifest SHA-256、Namespace、Worker Deployment/ServiceAccount、federated subject、tenant/client UUID、versioned Key Vault URI、signing-key ID、token audience/path/expiration、显式 CONNECT proxy 和 versioned trust Secret/digest/sequence。
3. **placeholder 与注入 fail closed**：拒绝示例 tenant/client、`replacevault`、unversioned/all-zero key version、全零 signing/trust digest、`v0000` trust Secret、all-zero source commit、proxy credentials、额外 Developer receipt config、ambient proxy/client secret，以及 manifest 任意位置的 local private-key material。
4. **文件 custody**：expectations 与 manifest 都要求 regular single-link file、strict UTF-8、LF-only、final LF、无 BOM/NUL；验证前后比较 identity 与 bytes，拒绝 symlink/reparse/hardlink、digest drift 和 semantic validation 后替换。
5. **Kubernetes cross-binding**：最终 ConfigMap 必须具有 exact Developer receipt key set和值；ServiceAccount annotation exact 对齐 tenant/client；Deployment 保持 `automountServiceAccountToken: false`，token projected volume必须固定 `defaultMode=292`、audience/path/expiration，local signer物理消失，public trust mount 与 versioned Secret exact 保留。
6. **mutation evidence**：`test_azure_key_vault_release_manifest.py` 当前 50 项测试覆盖 valid case、expectations/rendered/toolchain digest、duplicate/extra JSON、placeholder、external commit/change drift、validator/helper path 与 digest drift、ConfigMap/ServiceAccount/token/trust drift、全局 private-key/client-secret/ambient-proxy 注入、文本格式、symlink 和 post-validation replacement；定向结果 `50 ran / 2 skipped / 0 failed`（即 `48 passed`）。production Kubernetes contract 同时静态固定 validator 与关键 mutation 名称，删除文件或安全片段会 fail closed。
7. **参考模式**：该设计继续采用 Flux 的 revision/digest-bound artifact、Sigstore/Kyverno 的 policy-as-code 和 Argo Rollouts 的 promotion-before-apply 思路，但没有声称仓库内 validator 等同于 admission controller 或 progressive-delivery control plane。
8. **仍然不覆盖**：Azure release validator 不验证 application/sandbox image、deployment-route signature、TLS Secret、SQL、NetworkPolicy、storage class、真实 Entra federation/RBAC/proxy/Key Vault 行为，也不替代 target-cluster acceptance。仓库示例 artifact 仍含 placeholder，不能发布。

本节只记录新增 release-boundary contract。完整 Python/Kubernetes Gate、Linux runner、真实 Azure staging、multi-node rollout 和 soak 仍需单独证据，不能据此宣称整体 Agent 已正式 production accepted。

Replay tuple 冻结不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


### 2.118 Azure release verifier toolchain provenance 绑定（2026-08-27，星期四）

2.117 的 source commit 之前只在外部 CLI 与 expectations JSON 间做 exact compare；实际运行的 validator 与动态加载 helper bytes 未进入 release approval。这会留下“批准的是 commit A，但 runner 上执行的是漂移脚本”的供应链缺口。本轮引入外部 SHA-256 固定的 `coding-agent-azure-key-vault-release-toolchain/v1`：

1. **toolchain exact subject**：manifest 只允许 schema、source commit、release-expectations schema、validator path/SHA-256、overlay helper path/SHA-256 七个字段，拒绝 duplicate/extra key、全零 digest、路径漂移和 schema 漂移。
2. **同一 revision 交叉绑定**：toolchain 与 expectations 必须同时匹配受保护 CLI 注入的 source commit；toolchain manifest 自身 exact bytes 由独立 `--expected-toolchain-manifest-sha256` 固定，不能自我批准。
3. **执行字节绑定**：validator 对 `__file__` 与固定相邻 helper 做 stable regular-file snapshot/hash；helper 不再由 importlib 按路径二次读取，而是直接从已通过 digest 检查的 snapshot bytes `compile`/`exec`，收口 helper 校验与执行间的路径 TOCTOU。
4. **末端 custody**：semantic manifest validation 后重新读取 toolchain manifest、validator source、helper source、expectations 与 rendered manifest；identity 或 bytes 变化全部 fail closed。
5. **mutation evidence**：新增 toolchain external digest、zero digest、duplicate/extra key、schema/source/schema-binding/path/digest drift、CRLF/final-LF、symlink 与 post-validation replacement tests；当前该测试模块 `50 ran / 2 skipped / 0 failed`，两个 skip 都是本机无 symlink privilege。
6. **外部信任根边界**：进程内 self-hash 只能作为 defense in depth；被完全替换的恶意 validator 可以删除自己的检查。因此 release control plane 仍必须用受保护 launcher、固定 verifier image、签名 attestation 或等价机制，在执行 repository Python 之前固定 entrypoint/toolchain identity。禁止把任意 workspace 代码打印的 `passed` 当成 provenance。
7. **参考模式**：设计对应 Flux artifact 的 revision/digest 双绑定，以及 SLSA/in-toto 对 subject/material digest 与 external provenance trust root 的分层；本地 JSON 不是签名 attestation，也不替代 admission policy、透明日志或 target-cluster acceptance。
8. **本轮完整回归证据**：Python discovery `944 ran / 29 skipped / 0 failed`（`915 passed`）；repository text hygiene `757 files`；Replay contract preflight passed，reviewed manifest SHA-256 仍为 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`；Windows Kubernetes Gate attempt `local-release-toolchain-gate-20260827-1` 为 `state=passed`、`files=7`，rendered Azure Key Vault overlay SHA-256 为 `57d00219dfd073c0d747eb4b810d8885baff356c0db59a14e18c6cea7ef9d873`。这些是本地静态/渲染 Gate 证据，不是目标环境验收。

仍未完成真实受保护 launcher/verifier image 的现场接线、签名 provenance 验证、Linux runner、真实 Azure/Key Vault/proxy 故障注入与 rollout。故本节只证明 repository contract 强化，不能宣称 production accepted。

Replay tuple 冻结不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
### 2.119 Protected Azure verifier OCI trust root（2026-08-27，星期四）

2.118 已把 validator/helper bytes 绑定到外部 toolchain digest，但最终仍由 repository Python 自己证明 repository Python。本轮新增 checkout-independent OCI verifier，把信任根移到 protected GitHub environment、exact GHCR digest、GitHub OCI attestation 与 Cosign identity 的组合边界：

1. **最小固定镜像**：`Dockerfile.azure-key-vault-release-verifier` 固定 Python 3.12.11 Debian base digest，只 COPY validator、overlay helper 和固定 entrypoint，不执行 apt/pip/curl，不复制整个仓库；文件 root-owned/0444、目录 0555，runtime 为 `65532:65532` 和固定 `python3 -I -B` entrypoint。
2. **固定 launcher**：`azure_key_vault_release_verifier_entrypoint.py` 不接受任意路径，只读取 `/inputs` 下三个固定 regular file；拒绝 extra、symlink、hardlink、empty 与 writable input，只接收四个外部批准值，清除继承环境并通过 `os.execve` 启动镜像内 validator。
3. **受保护发布与独立 runner**：`release-azure-key-vault-verifier-image.yml` 只接受 protected `azure-verifier-v*` tag，并固定为 `source_contract -> build_primary/build_verification -> compare_scan -> attest_sign` 五作业拓扑。两次 no-cache rebuild 分别在两个独立 GitHub-hosted Ubuntu job/runner 上执行，各自 checkout exact source commit、使用 pinned Buildx/BuildKit、digest-only push，并上传带 SHA-256 的 immutable `build-evidence.json`；两个 build job 都无 OIDC/attestation 权限。
4. **协调、独立 custody 复核与多重 provenance**：`compare_scan` 不 checkout source，只有 artifact/package read 权限；它按 immutable artifact ID 下载两份 build evidence，重新验证 bytes/schema/source/runner boundary，要求 digest exact 相等，执行 Trivy HIGH/CRITICAL fail-closed 与 CycloneDX 生成，并发布 `reproducibility.json`。`attest_sign` 除下载 coordinator candidate 外，还会按原始 artifact ID 重新下载 primary/verification build artifacts，让 `download-artifact` 复核 archive digest，再校验各自 `SHA256SUMS`、build evidence schema/runner/source/digest，并要求 candidate 内两份 copy 与原始 artifact bytes 完全一致。签名前它还使用 job token 调用 canonical GitHub Artifact REST endpoint。联网前重新核对 explicit `GET`、无 request body 和 exact 四项 header 集合（`Accept`、`Authorization: Bearer <job token>`、固定 `User-Agent`、`X-GitHub-Api-Version`）；请求通过空 `ProxyHandler` 禁用 ambient proxy，自定义 redirect handler 拒绝所有重定向，最终 response URL 必须与 canonical endpoint exact 相等。TLS context 创建前拒绝 `SSLKEYLOGFILE` 以及 OpenSSL CA file/path 环境覆写，随后固定 TLS 1.2 minimum、`CERT_REQUIRED`、hostname verification、无 key log 与非空 CA store。HTTP 200 response 还必须只有一个受支持的 JSON `Content-Type`，charset 只能 absent 或 UTF-8，`Content-Encoding` 只能 absent 或 `identity`；`Content-Length`/`Transfer-Encoding` 不得重复或共存，transfer encoding 若存在只能是 `chunked`，canonical decimal content length 必须不超过 65536 且与实际 bounded body exact 相等。服务端返回的 artifact ID、archive digest、exact name、未过期状态、正整数 size、canonical API/archive URL、workflow run ID、head SHA 与 repository IDs 还必须同 protected job outputs exact 比较；结果写入 `artifact-metadata.json` 并由最终 inventory 哈希收录。只有三组 artifact ID/digest、exact image digest、reproducibility 与服务端 metadata 全部一致后，才可发布 SLSA、CycloneDX 与 image Cosign signature。最终 `release-inventory.json` 还必须通过同一 protected workflow identity 执行 keyless `cosign sign-blob`，立即用 exact GitHub OIDC issuer/identity `verify-blob`，并将 bundle、signature 与 verification record 一并上传。
5. **checkout-independent runtime**：`verify-azure-key-vault-release.yml` 从 protected environment 读取 exact image digest、certificate identity、verifier source commit/ref，不 checkout workspace且无 OIDC/write 权限。release evidence 只允许使用审核后的 `evidence_run_id` + immutable numeric `evidence_artifact_id`，通过 `artifact-ids`、exact repository/run、`merge-multiple: false`、`digest-mismatch: error` 下载；artifact name/pattern 选择会被静态合同拒绝。它验证 Cosign exact identity/issuer与 GitHub registry SLSA/SBOM attestation后才 pull digest。
6. **容器隔离**：runtime 检查 image ID、non-root user和固定 entrypoint，以 `--pull=never --network none --read-only --cap-drop ALL --security-opt no-new-privileges:true`、PID/memory/CPU limit运行，只挂载 exact three-file input directory，禁止 workspace/Docker socket mount。
   The runtime inspection now also requires exactly `linux/amd64`, a one-element `RepoDigests` list equal to the configured digest reference, fixed non-root user and exec-form entrypoint, no declared image volumes, no shell-form CMD, and exact OCI `source`/`revision`/`version` label binding. The normalized values are written to `verifier-image-metadata.json` and embedded in schema `coding-agent-azure-key-vault-release-verifier-runtime/v2` `runtime-evidence.json`; that evidence binds `evidenceRunId` and `evidenceArtifactId` and intentionally removes the mutable `evidenceArtifactName` field. Executable synthetic-inspection tests and mutation tests fail closed on each drift.
7. **四方绑定**：certificate identity 必须精确包含 protected verifier source ref；GitHub attestation同时绑定 signer workflow、source ref与source digest；release 三文件再由 expectations/toolchain SHA-256、application source commit和change ID四个独立批准值绑定。任何一边变化都不能沿用旧 approval。
8. **fail-closed static enforcement**：`validate_azure_key_vault_verifier_runtime_contract.py` 已接入 `production-ci.yml`；除既有镜像/runtime/provenance mutation 外，现在还固定 exact 五作业拓扑、两个独立 GitHub-hosted build job、coordinator 最小权限、immutable artifact-ID 下载、build evidence runner boundary、attestation 只依赖 `compare_scan`，以及 attestation 对原始 build artifact 再下载、archive/SHA-256、candidate-copy byte equality、三组 upstream artifact ID/digest、`digestsEqual=true` 和 `runnerBoundary=distinct-github-hosted-jobs` 的二次语义复核。新增合同和 executable fixtures 还固定 GitHub API canonical HTTPS endpoint、API version `2026-03-10`、explicit `GET`、absent request body、exact `Accept`/Bearer `Authorization`/fixed `User-Agent`/`X-GitHub-Api-Version` header set，并在 network I/O 前再次 fail-closed 核对 request shape、job token、禁用 ambient proxy、拒绝 redirect、final response URL exact binding、禁止 TLS trust/keylog 环境覆写、TLS 1.2 minimum、证书与 hostname verification、唯一 JSON media type/UTF-8 charset、禁用 compression、无歧义 response framing、bounded body 与 declared-length equality、duplicate-key-safe JSON、服务端 digest/name/URL/expiry/size/run/source/repository binding、`artifact-metadata.json` 与其必须发生在 attestation 之前的顺序；同时固定 release inventory 的 keyless blob signature、exact issuer/identity、签名前后 SHA-256 复核和“先生成 inventory、再签名验证、最后上传”的顺序。五个受保护 evidence upload（release 四个、runtime 一个）还必须统一使用 `if-no-files-found: error`、`include-hidden-files: false`、`overwrite: false` 与 `retention-days: 90`；静态合同拒绝 missing evidence、hidden-file inclusion、delete-and-recreate overwrite 或 90 天以下 retention。verifier runtime contract 模块为 `130 ran / 1 skipped / 0 failed`；最新 Azure 定向组合为 `180 ran / 3 skipped / 0 failed`。
9. **Latest local regression evidence**: the combined Azure release-manifest/verifier suite is `180 ran / 3 skipped / 0 failed`; full Python discovery is `1074 ran / 30 skipped / 0 failed` (`1044 passed`); repository text hygiene validated `763 files`; Replay contract preflight, Kubernetes production contract, Kubernetes target acceptance/evidence, and actionlint across every workflow all passed. The target-acceptance/evidence result came from its hermetic test fixture; the GitHub Artifact REST request-shape, response media/framing, transport, TLS-context and metadata checks came from mocked fail-closed service fixtures plus local runtime introspection, not a live GitHub run. These are local repository/static-contract results only, not live GHCR, protected-environment, Linux, Azure or Kubernetes rollout acceptance.
10. **证据边界**：当前本机无 Docker，尚未实际 build/push/pull verifier image；五作业工作流、两个独立 GitHub-hosted runner 和 Artifact REST metadata/TLS 第二信任链目前仅由静态合同、mutation tests、synthetic HTTP fixtures 与本机 SSL context 检查证明，尚未在 GitHub protected environments 中完成真实双 runner digest equality、artifact service metadata comparison、proxy/redirect/TLS negative injection、artifact custody、GHCR attestation、image/inventory Cosign transparency-log verification或 hardened container execution。当前结果不是 live release acceptance。

必须在真实 GitHub/GHCR/Linux runner上完成 verifier image release、environment approval、registry attestation retrieval与checkout-independent verification，再继续真实 Azure/Key Vault/proxy、Kubernetes target admission、rollout/rollback和soak。完成这些现场 Gate 前仍不得宣称 production accepted。

Replay tuple 冻结不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


## 2026-08-27 Evaluation fixture registry publisher 安全评审结论

本轮把“生成 registry”拆成 deterministic tool、受保护 publisher workflow 和后续 benchmark runner 三个独立边界：

1. `publish-registry` 冻结 Fixture-root native identity，拒绝 symlink/reparse/hardlink/hidden/special entry，执行稳定双读、exact-set 复核、最终逐文件复读和 no-replace durable publication；它解决内容承诺的确定性与 TOCTOU 收口，但不产生生产身份。
2. preflight 在 GitHub-hosted `ubuntu-24.04` 上 locked restore、执行未削弱的 NuGet vulnerability audit、Python archive extraction policy/mutation suite、Release build 和 exact `EvaluationCommandTests`，再发布带 canonical manifest 的 attempt-bound publisher bundle；测试 evidence 不成为 publisher executable input。
3. protected publish job 只在 environment `production-evaluation-registry-publisher` 获得 OIDC/attestation write，先验证 publisher bundle，再把 source artifact ID/`source_artifact_name`/digest、run ID/`source_run_attempt`、SHA、`source_workflow_path`/`source_workflow_sha256`、canonical run URL、retention timestamps、repository/default branch/non-fork 状态与 GitHub REST metadata exact 绑定；workflow file 从 exact source commit 通过 Contents REST raw media type 重新读取。通过 provenance Gate 后才使用 `skip-decompress: true` 将 raw archive 下载到 quarantine；安全提取器复核唯一 regular/non-symlink/non-hardlink archive 的 size/digest，拒绝 traversal、非 ASCII、重复/大小写碰撞、special/encrypted entry、非 stored/deflate 压缩及 zip bomb bounds。生产调用固定 `ubuntu-24.04` 并强制 `--require-fd-relative`，逐层实施 dirfd + no-follow handle binding 与 exclusive create，不允许 path-based fallback；exact inventory terminal rescan 和逐文件 SHA-256 terminal rehash 必须匹配初次写入。失败时 fd-relative partial destination cleanup 只能删除已验证子集；未知节点、identity replacement 或 cleanup 异常必须保留现场并 fail closed。Windows fallback 仅用于本地 contract/mutation tests，随后 C# publisher 仍独立执行 no-follow、hardlink、native identity、stable reread 和 exact inventory。
4. registry 名称和 predicate 同时绑定 protected commit、workflow SHA/ref、run/attempt、environment、GitHub-hosted Linux X64 runner、source receipt、publisher manifest，以及 `source-extraction.json`。extraction receipt 必须以 `sourceReceiptSha256` exact 绑定 `source-artifact.json`，其 `fixtureDigest` 必须与 registry 对完整 canonical `(path, length, SHA-256)` 文件集合的 commitment exact 相等；receipt digest、artifact identity、required fd-relative、terminal rehash evidence 和该 `fixtureDigest` 必须进入 `coding-agent-evaluation-fixture-registry-publication-predicate/v5`。只有 `publish-registry` exit `0` 后才可 attest；finalize、结构验证与 exact `gh attestation verify` 后才可上传。
5. final publication exact inventory 排除 fixture bytes 和 publisher executable，降低敏感 fixture 扩散；它保留 registry、source/publisher commitments、predicate、bundle 和 publication metadata用于独立复核。

source provenance receipt 已升为 `coding-agent-evaluation-fixture-source/v3`。`workflowRun.actionDependencies` 使用 `coding-agent-evaluation-fixture-source-workflow-action-dependencies/v1`，digest 绑定 exact source workflow digest 与严格按 source line 排序的 `(line, reference, repository, actionPath, commitSha)` 记录；external `uses:` 只接受完整小写 40-character commit SHA。mutable/expression/local/`docker://` action、local/remote reusable workflow、quoted/explicit mapping key、flow mapping concealment 以及 YAML anchor/alias/merge 全部 fail closed，且 REST `referenced_workflows` 必须精确为空。该 evidence 随 source receipt 被 `coding-agent-evaluation-fixture-registry-publication-predicate/v5` 覆盖。mutation tests 特别覆盖 block-scalar sibling、flow-sequence mapping、escaped quoted key、扩展 anchor name、缺失 REST evidence、短/大写 SHA 和 receipt reorder/duplicate；这关闭了仅扫描普通 block-style `uses:` 的绕过。

残余风险必须保持显式：

- `source_workflow_path` 与 `source_workflow_sha256` 是 protected approval 输入，不是自动内容审查 allowlist；digest 只证明 reviewer 与 publisher 绑定同一 workflow bytes。reviewer 若批准恶意 source workflow，same-repository/default-branch/exact-attempt binding 仍不能证明 fixture 合法。
- `source_run_attempt` 和 `source_artifact_name` 关闭了同一 run 的 rerun/name substitution 窗口，但批准者仍必须从独立变更单取得这些值；从待批准 artifact 自述内容回填会让审批退化为自证。
- GitHub artifact digest 绑定 archive custody，但 artifact 可过期、删除，retention 与 attestation 不是 WORM/object lock；组织仍需不可变归档、删除审计和恢复演练。
- protected environment 的 required reviewers、prevent self-review、branch policy 和 bypass 配置位于 GitHub control plane，仓库静态测试无法证明其真实存在。
- 下载 action 和 Artifact REST 的 live service metadata、cross-run token权限、Sigstore signing/verification、GitHub-hosted runner boundary，以及 Linux fd-relative branch 的真实 syscall/cleanup 行为仍需 protected workflow live run 验收。
- registry provenance 不证明 Agent 运行时挂载了相同 bytes，不证明 provider/model、Prompt、image、network、tool policy 或 Job set 未漂移，也不证明质量阈值通过。
- post-publication fixture drift 可能留下 attempt-local registry 文件；工作流依赖 nonzero shell fail-fast 阻止后续 attest/upload，运维必须隔离失败 workspace，不能手工复用该文件。

因此本轮结论是：仓库已有可审查的 trusted-publisher contract 和本地 executable tests，但尚未完成真实 GitHub protected environment、Linux/Docker、GHCR、Azure、Kubernetes rollout/rollback、SQL、多节点、不可变归档和 soak acceptance。不得将新增 workflow 或本地 green 表述为 production accepted。

### 2.120 Protected workflow 自一致性与 zizmor Gate（2026-08-27，星期四）

本轮继续对照GitHub Actions security hardening、zizmor与OpenSSF Scorecard的immutable dependency原则，关闭了两个repository contract缺口：

1. source dependency scanner刻意拒绝flow-style mapping，但真实`.github/workflows/publish-evaluation-fixture-registry.yml`此前仍使用`permissions: {}`。这会使mutation fixture全绿却让protected workflow在生成source receipt时现场fail closed。现改为等价的canonical block mapping `permissions:\n  contents: none`，不扩大token权限。
2. 新增`test_protected_publisher_workflow_satisfies_action_dependency_policy`，直接读取真实workflow bytes、复算digest并运行生产scanner；当前精确捕获10条external action reference，全部为完整小写40-character commit SHA。C# protected-workflow contract同步拒绝恢复flow-style权限基线。
3. `tools/ci/lint_github_actions.sh`从单一actionlint扩展为双层Gate：checksum-pinned `actionlint 1.7.12`负责语法，checksum-pinned `zizmor 1.29.0`负责GitHub Actions安全审计。Linux/Windows x86_64 archive分别固定SHA-256。
4. zizmor执行参数固定为offline、no-config、no-ignores、workflow-only strict collection、auditor persona、low minimum severity与high minimum confidence（该阈值于 Round 258 提升）；这阻止runner token、网络、仓库配置和ignore规则静默改变blocking policy。Ubuntu snapshot contract和mutation tests固定版本、四个archive digest、下载地址与关键flags。
5. 2026-08-27本地实跑actionlint覆盖6个workflow；zizmor对同一exact文件集合没有达到blocking threshold的finding；checksum-pinned ShellCheck通过。publisher实际workflow regression、Ubuntu snapshot mutation tests和两个C# contract tests均通过。
6. 边界保持不变：zizmor offline模式不执行online audits；Round 258 起 low-or-higher/high-confidence finding 均阻断，informational 或 low-confidence finding 仍不在该 Gate 范围；任何静态scanner都不证明`run:`脚本无动态下载/间接执行，也不证明GitHub protected environment、OIDC/Sigstore、GHCR、Linux/Docker、Azure、Kubernetes、SQL、多节点、不可变归档或soak已现场验收。

阶段结论只能是repository/local contract passed; live production acceptance pending。不得描述为production accepted。

Replay tuple冻结不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.121 GitHub attestation verifier executable 与完整 step 评审（2026-08-27，星期四）

对照 GitHub CLI、artifact attestations、`actions/attest`、runner-images 和 GitHub Actions security hardening 后，本轮确认 runner ambient `gh` 不是可接受的生产信任根。六个受保护/发布 workflow 已统一固定 GitHub CLI `2.97.0` Linux amd64 archive SHA-256 `a2c9b8497e1f85b1ad0dfcb78b5a622e098801b8e461e459e88e1ee12f018112` 与 extracted binary SHA-256 `141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409`。canonical installer 要求 HTTPS-only redirect、TLS 1.2+，并依次校验 archive、extracted binary、installed binary；安装结果必须是 `/usr/local/bin/gh`、metadata `0:0:755:regular file`、exact version `2.97.0`。所有九次 attestation verification 都直接执行该绝对路径；`GITHUB_PATH` 只提供防御性兼容，不能影响 verifier executable selection。

局部命令计数不足以证明 verifier 会运行或执行时 binary 仍可信。新合同把 YAML 任意六空格 list item 识别为 step 边界，要求 installer 与 verifier 立即相邻，named/unnamed interposition 都 fail closed；verifier 入口还再次校验 installed binary digest、metadata 和 version。六个 verifier step 的 exact name 与 SHA-256 覆盖实际函数调用、subject/identity flags、变量、控制流和错误传播。

审核边界进一步扩展到六个完整 verifier job SHA-256：所有 job 必须使用 `runs-on: ubuntu-24.04`，禁止 job-level `continue-on-error`、`strategy`、`container`、`services`，并把 `if`、`needs`、`env`、`permissions`、`environment`、step 顺序及其余 envelope bytes 纳入 digest。mutation suite 覆盖 binary/entry digest drift、named/unnamed 插入、self-hosted runner、false/dynamic job `if` 和 envelope 漂移；C# workflow contract 独立复算并固定 verifier-step 与 full-job digest，减少单一 validator 的无意漂移风险。

Git Bash 下的 Actions lint 还修复了 WindowsApps alias 选择问题：候选 `python3`/`python` 必须实际执行并返回 Python major version 3，不能只因 `type -P` 有结果而被接受。

残余风险：固定 release archive digest 仍依赖上游发布与 GitHub 下载基础设施；仓库内 verifier step hash 不证明 protected environment 配置、OIDC token、Fulcio/Rekor transparency service、GHCR bundle、Linux runner 或实际 subject bytes。CLI 升级必须经过新 digest、六 workflow installer、Python/C# manifest 和 live protected-run 的完整迁移，不能追随 `latest`。因此阶段结论仍为 `repository/local contract passed; live production acceptance pending`。

Replay tuple 冻结不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2.122 SQL project-lock callback isolation 与 cleanup custody（2026-08-29，星期六）

固定评审源为 dotnet/runtime `d2ea726dd3d8faad797755c9fbb1ff15226e25f0`、temporalio/sdk-dotnet `e1d3e42f5ccc5a934bc76a9d3ece0713b89aabcd` 和 dotnet/aspnetcore `8c1a406592b06b954acac509fa4725ca560b2e53`。runtime 明确区分 synchronous `Cancel()` 与 state-immediate/callback-asynchronous `CancelAsync()`；Temporal bridge 展示单向 cancellation ownership 和 ordered registration cleanup；ASP.NET Core lifetime 则作为反例，明确把等待公共 callback 作为 host lifecycle 合同。

SQL source-mutation lock 不能采用 host-lifetime 的阻塞语义。Round 172 将 internal operational lifetime 与 public `LeaseLostToken` 分离：内部 probe/monitor/command gate 先 fail closed，公共 callback 由 `CancelAsync()` 发布且不被 cleanup await；callback fault 被观察，notification CTS 仅在 callback settlement 后释放。旧 baseline 的 connection-loss dispatch 在 blocking callback 下于 `500ms` 超时，修复后包含 late-throw 与并发竞态的 `13` 个 lease tests 全部通过。

这解决的是 repository 内 cleanup custody，不是 live SQL acceptance。真实 SQL driver cancellation、session kill、网络分区、thread-pool pressure、application-lock takeover、Docker/Kubernetes rollout 与 soak 仍需目标环境证据。结论保持 `repository/local contract passed; live production acceptance pending`。


### Round 172 证据闭环
权威复跑结果：targeted SQL project-lock `84 passed / 4 skipped / 0 failed`；Unit `2179 passed / 4 skipped / 0 failed`；Integration `1739 passed / 504 skipped / 0 failed`；Python CI `1358 ran / 32 skipped / 0 failed`；browser JavaScript 为 `2` 个 `node --check` 文件和 `20 passed / 0 failed`。NuGet direct/transitive audit 覆盖 `23` 个 project report、`0` 个 vulnerability finding；`8/8` production validators、actionlint `1.7.12`、zizmor `1.29.0`（`0` finding，`44` reviewed ignores）和 ShellCheck `0.11.0`（`5` 个 Bash、`1` 个 POSIX sh）通过。Windows Kubernetes static attempt `round172-20260829-534e703f08c042a9992eb6593cfa1233` 为 `passed`，复制 `7` 个 declared payload 加 `gate-status.json` 共 `8` 个文件并逐个复核 SHA-256；Round 160–171 共十二轮 sealed inventory 完整性通过。最终 `dotnet format --verify-no-changes` 和 Release build `0 warnings / 0 errors` 通过；repository text hygiene 为 `879 files passed`。

上述结果证明 repository/local contracts，不替代 live SQL、Docker、原生 Bash、目标 Kubernetes、受保护 GitHub environment 和长时间负载/故障注入验收。实现方式固定为“独立实现、语义对标”，成熟度保持 `repository/local contract passed; live production acceptance pending`。

### 2.123 SQL project-lock bounded cleanup 与 public-abort boundary（2026-08-29，星期六）

固定评审源为 dotnet/SqlClient `22158732ffaa84fd52083ef7cd1f548332db245d`、dotnet/runtime `d2ea726dd3d8faad797755c9fbb1ff15226e25f0` 和 madelson/DistributedLock `8007a8686909be235dc339564adca4a0673843bb`。runtime 的 `Task.WaitAsync` 说明 timeout 只约束 waiter；`DbConnection` 基类说明 async disposal invocation 本身仍可能同步阻塞；SqlClient 的 public close path 可能进入不可取消 busy wait，而 internal abort 不是可依赖的公共合同。DistributedLock 提供 monitor-stop、release、owned connection disposal 的 ordering 参考，但没有替代本仓库 hard custody deadline。

Round 173 因此引入单一 `SqlCleanupTimeoutSeconds` 总窗口，不为 monitor/gate/release/dispose 各给一份完整 budget。`DisposeAsync` coordinator 与 provider invocation 都通过 dedicated long-running scheduler 离开 caller thread，且不依赖 ThreadPool worker 可用性；provider invocation 同时由共享 64 路 non-waiting admission gate 限制并发，饱和时不排队、不创建额外线程，而是以 phase-aware `SqlServerProjectLockCleanupDispatchUnavailableException` 立即 fail closed 并继续后续 session disposal。timeout 后 lease 永久 fail closed，abandoned task late fault 被观察，terminal close/dispose 只做 best effort，并用专用 phase exception 明确“server-side release is unconfirmed”。acquisition verification 的原始 exception 不被 cleanup timeout 覆盖。实现是“独立实现、语义对标”，不反射 SqlClient internal abort、不复制上游代码。

仓库内 fake session 可以证明 bounded caller custody、single abort dispatch、stable concurrent disposal result 和配置 fail-closed，但不能证明真实 SQL session 已释放。目标 SQL/Azure SQL 的 busy command、断网、failover、KILL、lock takeover、Docker/Kubernetes 和 soak 仍是 production acceptance 必需项。结论保持 `repository/local contract passed; live production acceptance pending`。

Round 173 权威门禁为：targeted `195 passed / 4 skipped / 0 failed`，lease lifecycle `23/23` 且十轮连续压力复跑 `230/230`；Unit `2179/4 skipped`；Integration `1756/504 skipped`；Python `1360/32 skipped`；browser JavaScript `20/20`；NuGet `23` 个 project report、`0` finding；`8/8` production validators；actionlint `1.7.12`、zizmor `1.29.0`（`0` finding，`44` reviewed ignores）、ShellCheck `0.11.0`；Kubernetes `1.36.0` Windows static attempt `round173-20260829-0be52a5486e4421b92403bd045dee0b3` passed；Round 160–172 十三轮 seal 完整性通过；最终 format、Release `0 warnings / 0 errors` 与 text hygiene 通过。一次 CRLF 与一次手工 SHA pin 抄录错误均被保留为编排纠错 evidence，权威复跑没有实现失败。上述结果仍不替代 live SQL/Azure SQL、Docker、原生 Bash、目标 Kubernetes、多 Worker takeover 和长期 fault/soak acceptance。

### 2.124 SQL cleanup dispatcher 运行压力指标（Round 223，2026-08-31，星期一）

依据 .NET `System.Diagnostics.Metrics` 对 observable current-state instrument 与 additive counter 的语义，以及 OpenTelemetry 对稳定 instrument identity、低基数 attributes 和非业务权威 telemetry 的约束，本轮为 Round 222 的进程级 64 路 cleanup provider dispatcher 补齐两个运行信号：`coding_agent.sql_project_lock.cleanup_dispatch.in_use` 是无标签 `ObservableGauge<long>`，表示当前已取得 admission 且尚未结算的 provider operation；`coding_agent.sql_project_lock.cleanup_dispatch.rejections` 是 monotonic `Counter<long>`，仅允许固定 `phase=release|session-dispose`。resource、project path、连接资料、correlation ID 和 exception message 都不得进入 metric attributes。

admission 成功后先登记 gauge custody；operation 成功、同步抛错、异步抛错或 task-start 失败都在释放 semaphore 前配对撤销，且非负 CAS 防止 underflow。饱和拒绝仍返回原 phase-aware `SqlServerProjectLockCleanupDispatchUnavailableException`；counter observer 的同步异常被 no-throw wrapper 隔离，observable collection 上的 hostile listener 只能使自己的 scrape 失败，不能改变 dispatcher admission、session disposal ordering、exception identity 或恢复后的再次 admission。集成测试同时覆盖 1→0 current-state、固定 phase rejection、同步/异步 provider fault settlement 和敌意 `MeterListener`。

运维上，任何 rejection 都代表 release 或 session cleanup completion 未确认，应立即告警；in-use 持续达到默认容量 80%（52/64）应预警，达到 64/64 应严重告警并采集 SQL 阻塞、网络、session close 与进程 thread dump 证据。metric 不是 SQL Server release receipt，也不能证明旧 session/lock 已消失。真实 Azure SQL/SQL Server、OTLP collector/exporter、Kubernetes 多副本、网络分区和长时间压力验收仍未完成，因此结论保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 冻结不变：`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


### 2.156 不可由 build caller 覆盖的生产基础镜像边界（Round 206，2026-08-31）

Docker 官方语义允许在首个 `FROM` 前声明 `ARG` 并在 `FROM` 中展开，且 build argument 是调用者可提供的构建输入。因此“默认值带 digest”仍允许 hostile/误配置的 `--build-arg` 改写基础镜像，不等价于 repository-owned immutable identity。Round 206 将四个生产 Dockerfile 的 SDK、ASP.NET runtime、Docker CLI 与 Python verifier 共八个 stage 全部改为 literal `FROM <tag>@sha256:<digest> AS <stage>`，删除 image selector ARG；source/version/snapshot 等非镜像 provenance 参数不受影响。

新的 fail-closed inventory 同时锁定 Dockerfile 集合、FROM 顺序、stage name、tag、digest 与数量，并拒绝 image ARG 回归、variable-expanded FROM、额外 stage 和 workflow image build-arg override。`validate_kubernetes_production_contract.py` 与 `validate_azure_key_vault_verifier_runtime_contract.py` 保留独立交叉断言，mutation tests 覆盖 SDK/runtime/CLI/Python drift 与 indirection reintroduction。实现为基于 Docker 官方合同的独立仓库策略，不复制第三方实现。

本轮静态和本地 Gate 不证明 registry 当前内容、manifest platform、原生 BuildKit 解析、真实 GitHub runner hostile input、签名/attestation 或目标集群拉取结果。Replay tuple 不变，NuGet direct/transitive audit 继续强制。结论保持 **repository/local contract passed; live production acceptance pending**。

### 2.157 Dockerfile external frontend 的不可变身份边界（Round 207，2026-08-31）

Docker 官方 Dockerfile reference 将 `# syntax` 定义为选择 external Dockerfile frontend 的 parser directive，并记录预定义 `BUILDKIT_SYNTAX` build argument 可以覆盖 Dockerfile 中的 syntax 引用。此前四个生产 Dockerfile 使用 `docker/dockerfile:1.7`，该 minor tag 当前由 Docker registry 解析到 1.7.1 OCI index，但标签自身仍可移动，且未把解析器供应链身份纳入仓库 fail-closed inventory。

Round 207 改为 `# syntax=docker/dockerfile:1.7.1@sha256:a57df69d0ea827fb7266491f2813635de6f17269be881f696fbfdf2d83dda33e`，并在中央 SDK/image validator、Kubernetes CSI validator、Azure verifier validator 与 C# workflow contract 中独立锁定：第一行位置、唯一 directive、精确 patch tag、精确 digest，以及 Dockerfile/workflow 中不存在 `BUILDKIT_SYNTAX` override。mutation tests 覆盖 moving minor tag、patch/tag/digest drift、去除 digest、directive 后置/重复、Dockerfile ARG 与 workflow build-arg 注入。实现依据 Docker 官方合同与官方 registry 响应独立完成，不复制第三方代码。

仓库合同仍不能证明目标 BuildKit 实际拉取并执行该 digest，也不能阻止完全绕过受审 workflow 的外部命令主动设置预定义参数。Docker CLI/BuildKit、registry、真实 GitHub runner、签名/attestation、目标 Kubernetes 与长期 soak 均需现场验收；Replay tuple 不变，NuGet direct/transitive audit 不得削弱。结论保持 **repository/local contract passed; live production acceptance pending**。

### 2.158 post-restore Docker build 的无网络执行边界（Round 208，2026-08-31）

Round 208 将三个 .NET 镜像的 publish 指令从普通 `RUN dotnet publish --no-restore` 收紧为 `RUN --network=none dotnet publish --no-restore`，并对 checkout-independent Azure Key Vault release verifier 的本地参数校验/权限收敛步骤使用同一网络隔离。`--no-restore` 只约束 NuGet restore 行为，不能阻止 compromised MSBuild target、analyzer 或 task 在 compile/publish 阶段建立外部连接；BuildKit 的逐指令 network namespace 才形成可执行的 egress fail-closed 边界。

该设计刻意不隔离 locked restore：依赖下载、NuGet signature、在线证书吊销和 vulnerability audit 需要网络，中央 validator 明确拒绝把 `--network=none` 移到 restore，拒绝 restore/publish 合并，并要求每个 publish 子命令继续携带 `--no-restore`。Docker 官方 reference 记录 `RUN --network` 的最低 Dockerfile version 为 1.3，且 `none` 仅保留隔离 loopback；当前精确固定的 1.7.1 frontend 满足语法版本。中央 validator、CSI/Azure 专项 validator、mutation tests 和 C# workflow contract 形成交叉反降级合同。

本地没有 Docker CLI，因此尚未运行 pinned frontend 拉取、原生 parser/build、MSBuild egress canary、loopback 行为或真实镜像启动测试；任意绕过受审 Dockerfile/workflow 的外部构建调用也不在 repository contract 内。NuGet direct/transitive audit、既有 fail-closed 合同与 Replay tuple 均保持不变。真实 GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR 与长期故障注入未完成前，结论仍为 **repository/local contract passed; live production acceptance pending**。

### 2.159 Docker 本地收敛步骤的无网络执行边界（Round 209，2026-08-31）

Round 208 已隔离 publish 与 Azure verifier 本地参数校验，但三个 .NET 镜像仍各有一个只进行权限、目录或文件模式收敛的最终 `RUN` 使用隐式默认网络。Round 209 将主镜像的 operator TLS materializer 权限/运行目录收敛、sandbox 的 workspace/result 目录与只读工具树收敛、CSI probe 的 `/app` 只读权限收敛全部改为 `RUN --network=none`。这些步骤不下载依赖、不访问 snapshot repository，也不需要远端服务，因此不应保留外部网络能力。

中央 SDK/Docker identity validator 现在以精确 marker 要求 7 个 reviewed local-only RUN 唯一且各自仅有一个 `--network=none`；Kubernetes validator 独立要求 CSI finalization 与 operator TLS materializer finalization 的隔离，C# workflow contract 再独立固定四份 Dockerfile 的 2/2/2/1 离线 RUN 计数。mutation tests 覆盖删除隔离、改成 `default`/`host`、重复 network mode 与把隔离移动到 restore。locked restore 和 Ubuntu snapshot package installation 继续保留网络，restore/publish 继续分离且 publish 保持 `--no-restore`。

依据 Docker 官方 Dockerfile reference 与 Moby BuildKit 上游 reference，`RUN --network=none` 对单条 RUN 指令使用隔离网络环境，仅保留 loopback。仓库 Gate 只能证明文本、解析和 mutation 合同；本机缺失 Docker CLI，尚未执行原生 BuildKit parser、network namespace、DNS/TCP/HTTP hostile egress、镜像启动或 registry admission。Replay tuple 保持 `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`，阶段结论仍为 **repository/local contract passed; live production acceptance pending**。

### 2.160 Release artifact aggregate read budget（Round 214，2026-08-31）

Round 213 已把 upload 后 immutable artifact ID 回下载入 canonical manifest 复核，但原实现的 512 MiB aggregate ceiling 仍是所有 22 个成员完成 stable hash 后的事后求和。单文件 ceiling 为 128 MiB，因此恶意或损坏集合可迫使 finalize/verify 在最终拒绝前顺序读取最多 2.75 GiB；下载 manifest 自报总量合法并不能限制实际 pathname bytes 的预拒绝资源消耗。

Round 214 将 aggregate ceiling 改为逐文件消耗的读取预算。`hash_contract_files` 按固定 contract 顺序维护 `total`，每次调用 `hash_stable_file` 都传入 `MAX_TOTAL_BYTES - total`；open/fstat 后若初始长度超过剩余预算，在第一次 `read` 前 fail closed。读取使用 `min(1 MiB, read_limit + 1 - total)`，因此并发增长越过剩余总量或单文件上限时只额外读取一个检测字节。finalize 与 download verify 两条路径都必须经过同一 helper，静态 validator 要求两个精确 use site，Python mutation 和 C# workflow contract 固定 pre-read、bounded-read 与 decreasing-budget 片段。

固定 SHA `actions/download-artifact@3e5f45b2cfb9172054b4087a40e8e0b5a5461e7c` 的 upstream `action.yml` 已复核，确实声明 `digest-mismatch` 且允许 `ignore|info|warn|error`、默认值为 `error`；既有 `digest-mismatch: error` 合同有效。此核验和本地预算测试仍不等于真实 GitHub Artifact service、hosted runner、GHCR、OIDC/Sigstore 或 Kubernetes 验收。NuGet direct/transitive vulnerability audit、fail-closed 语义与 Replay tuple 均保持不变；阶段结论继续为 **repository/local contract passed; live production acceptance pending**。



### 2.161 Release artifact directory-lock terminal reconciliation（Round 215，2026-08-31）

Round 214 的递减 aggregate read budget 限制了单次 hash pass 的资源消耗，但 finalize 在依次 hash 成员、写 manifest、核对名称集合后才把目录降为 `0500`，随后立即返回。早期成员可在后续成员或 manifest 处理期间发生 pathname replacement；manifest 也可在最后一次 pathname identity check 与目录锁定之间被替换。名称集合复核不能证明最终 inode 或 bytes，最初从 `/` 打开的 evidence path 也没有在返回前 fresh reopen，因此 helper 成功尚未证明目录锁定后的最终 pathname 状态与 canonical manifest 一致。download verify 存在相同的末端窗口。

Round 215 在 finalize 与 verify 两条路径中都增加 directory-lock 后 terminal reconciliation：目录 `fchmod(0500)`、权限复核和 `fsync` 必须先完成；随后重新以 no-follow stable descriptor 读取 manifest，验证 strict/canonical/context-bound payload，并以新的 `MAX_TOTAL_BYTES` 递减预算完整 rehash 22 个 contract members。finalize 要求原始 rows、terminal manifest rows 和 terminal rows exact 相等；verify 要求初始 manifest/rehash 与 terminal manifest/rehash exact 相等。两条路径随后再次核对 exact membership，并从 filesystem root fresh reopen workspace/evidence path，要求 fresh fd 与原 directory fd 的 `(st_dev, st_ino)` 相同。Python 行为测试覆盖 manifest/member drift、fresh path replacement、两次预算重置与执行顺序；release static validator 的 mutation contract 和 C# workflow contract 固定 terminal reread、rehash、identity comparison 及 lock-before-reconcile 顺序。

这一改进不把 Unix 权限位夸大为恶意同 UID/root 隔离：文件所有者仍可重新 chmod，helper 返回到 `upload-artifact` pathname 读取之间也仍有 residual TOCTOU。固定 immutable artifact ID 的 post-upload download、`digest-mismatch: error` 与下载副本 custody verify 继续作为最终 fail-closed authority。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同和 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 均保持不变；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。

### 2.162 GitHub Actions immutable artifact rerun isolation（Round 216，2026-08-31）

GitHub 官方 contexts 合同区分 `github.run_id` 与 `github.run_attempt`：同一次 workflow run 的 rerun 保持 run ID、递增 attempt。`actions/upload-artifact` v4+ 使用 immutable artifact archive；若名称只绑定 run ID，rerun 会重用旧名称并产生冲突，若允许 overwrite 则又会破坏证据的 attempt 级不可变边界。Round 216 因此把所有 6 个 workflow、25 个 upload step 的名称统一绑定 run ID 与 run attempt，并显式固定 `if-no-files-found: error`、`include-hidden-files: false`、`overwrite: false`；原先只绑定 run ID 的 production/release evidence 名称已收紧，partial evidence 不再以 `warn` 继续。

新增 repository-wide validator 以 strict UTF-8/LF、regular non-link workflow、canonical named step、lower-case 40 字符 action SHA、exact-once run identity、workflow-local name uniqueness 和显式 upload policy fail closed。`lint_github_actions.sh` 在 actionlint/zizmor 前执行该 validator；Python mutation tests 覆盖 mutable ref、缺失 run ID/attempt、warn、hidden files、overwrite、缺键、非 canonical step、重复名、非 canonical bytes 与 symlink，C# workflow contract 固定 validator 片段、调用顺序和 6/25 inventory。

该 repository/local 合同没有执行真实 GitHub rerun，也不能证明 Artifact service 的并发、retention、immutable ID、下载 digest 或权限行为。真实 GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR 与长期故障注入仍须现场验收。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同和 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 均保持不变；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。

### 2.163 GitHub Actions exact artifact download isolation（Round 217，2026-08-31）

Round 216 固定了上传 artifact 的 attempt 级不可变名称，但 repository 还没有统一拒绝下载侧的 pattern、多 artifact 合并、宽松 digest 策略、目标目录冲突或不完整 cross-run identity。单个 workflow 的局部字符串合同不能证明新增 download step 继承同样边界；尤其 `merge-multiple`、name/pattern selection 和 cross-run repository/run tuple 漂移可能把多个来源写入同一目录，破坏后续 manifest 与 provenance 检查的前提。

Round 217 新增 `validate_github_artifact_download_contract.py`，对 6 个 workflow 的 12 个 download step 建立 repository-wide fail-closed inventory。每个 step 必须使用 lower-case 40 字符 action SHA，只能通过一个 `artifact-ids` 或 `name` selector 取单件，禁止 pattern 和多 ID，显式固定 `digest-mismatch: error`、`merge-multiple: false`，并使用 workflow 内唯一且受限于 `artifacts/...` 或 `${{ runner.temp }}/...` 的无 traversal/glob destination。出现 `github-token`、`repository`、`run-id` 任一 cross-run 字段时必须三者齐全，token/repository 只能是当前 workflow token/current repository。validator 还拒绝非 canonical bytes、symlink/junction、匿名或隐藏的非 canonical `uses`、重复 with key 和 raw/parsed count 不一致。

该 validator 在 actionlint/zizmor 前运行；23 个 Python tests（1 个平台相关 symlink skip）覆盖正常 same-run ID、reviewed cross-run name 和主要 mutation，C# workflow contract 独立固定 6/12 inventory、selector 数量、禁止 pattern、digest/merge policy、destination uniqueness、validator 片段和 Gate 顺序。所有既有下载已显式补齐 `merge-multiple: false`，reviewed Azure release evidence 下载也补齐 `digest-mismatch: error`；attestation verifier full-job SHA manifest 随受审 workflow bytes 同步更新，而 verifier command step digest 不变。

这仍是 repository/local 合同，不证明真实 Artifact service 返回值、archive digest、权限、retention、跨 run API、hosted runner filesystem 或并发行为。真实 GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR 与长期故障注入仍须现场验收。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同和 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 均保持不变；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。
### 2.164 GitHub Actions 显式 artifact retention 边界（Round 218，2026-08-31）

Round 216 已固定 attempt-bound 上传名称，但 upload validator 尚未把 `retention-days` 作为 repository-wide 必需策略；虽然当前 25 个上传恰好都显式配置，未来新增 step 仍可能省略该键、使用 `0` 回退到 repository default，或用表达式/任意期限让证据生命周期随外部设置漂移。对于包含 scan、SBOM、attestation、runtime evidence 和 protected release receipt 的 production artifacts，这会同时影响取证窗口、敏感数据暴露期、删除责任和成本边界。

Round 218 在 `validate_github_artifact_upload_contract.py` 增加 `APPROVED_RETENTION_DAYS = {1,14,30,90}` 的 canonical scalar allowlist，并把解析后的 retention 纳入 upload step 模型。缺失、`0`、表达式、前导零及未评审 tier 一律拒绝。Python mutation tests 新增 missing/default-zero/unreviewed-tier 三类负向用例；独立 C# workflow contract 对全部 25 个 upload 要求唯一 retention key并验证允许集合，同时固定 validator 常量与 mutation inventory。此改动不改变任何 workflow bytes，因此既有 GitHub attestation verifier full-job SHA 不需要刷新。

本地合同只能证明 repository 声明和 validator fail-closed 行为，不能证明 GitHub Artifact service 的实际到期删除、组织级上限、legal hold、访问日志、备份/导出或故障恢复。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同和 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 均保持不变；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。

### 2.165 GitHub Actions artifact upload 最小路径边界（Round 219，2026-08-31）

Round 218 固定了 retention tier，但 upload validator 对 `path` 仍只检查键存在。由于官方 `upload-artifact` 支持相对/绝对路径、glob 和多行 pattern，未来一个看似小的 workflow 修改仍可能上传 repository root、runner temp 根、父目录、隐藏/敏感集合，或通过多路径的共同祖先扩大归档范围。`include-hidden-files: false` 不能替代明确的最小路径 allowlist，也不能证明 symlink、权限和运行时 glob 展开的最终成员。

Round 219 增加原始行级 `path` parser：只接受 `artifacts/<bounded-child>` 与 `${{ runner.temp }}/<bounded-child>`，多值只允许 canonical `|`，固定 16 项和 240 字符上限，禁止混合根、重复、祖先/后代重叠、root-only、绝对路径、反斜杠、`..`、glob、隐藏 segment、未批准 expression、folded/chomped block、非规范空白和缩进。解析结果写入 immutable `ArtifactUploadStep.artifact_paths`。新增 20 个左右的正/负向 path mutation 场景，独立 C# 合同从 6 个 workflow 的 25 个 upload 重新解析 scalar/literal block 并验证相同根、segment、数量、长度和重叠规则。

该改动不修改 workflow bytes，因此既有 GitHub attestation verifier full-job SHA 无需刷新。真实 GitHub hosted-runner 归档成员、symlink 行为、敏感数据扫描、服务端压缩、下载后内容和访问审计仍未由本地合同证明。NuGet direct/transitive vulnerability audit、Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 和既有 fail-closed 边界保持不变；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。

### 2.166 GitHub Actions artifact upload 语义路径身份碰撞边界（Round 220，2026-08-31）

Round 219 对 raw path 字符串去重，但允许 `artifacts/evidence` 与 `artifacts/evidence/` 同时出现；两项在既有 trailing-slash 规则下具有相同规范化身份，既不会命中 raw duplicate，也不会命中只判断严格祖先的重叠条件。Round 220 在路径验证后建立 ordinal normalized identity set，去除单个允许的尾斜杠后若重复即 fail closed，再继续祖先/后代检查。Python 新增针对该真实绕过的 mutation test，独立 C# workflow contract 使用单独 normalized set 并固定错误合同和测试清单。

本轮不改变 workflow bytes，因此 GitHub attestation verifier full-job SHA 无需刷新。真实 GitHub Artifact service 的 runner 路径解析、symlink、归档成员、权限和服务端打包仍未由本地合同证明。NuGet direct/transitive audit、既有 fail-closed 边界及 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 保持不变；结论仍为 **repository/local contract passed; live production acceptance pending**。

### 2.167 Application runtime-state repository/build/publish/container exclusion boundary（Round 221，2026-08-31）

审查发现 `src/CodingAgent.Api/App_Data` 残留 3 个 conversation/job JSON，且 `dotnet publish` 的 pre-fix 复现确实把它们复制到发布目录。这不是单纯 repository hygiene：Web SDK 的默认内容项会让本地运行状态成为 package/image 输入，导致历史 prompt、异常、路径或操作记录泄漏，并使同一 source revision 的发布产物受工作区残留状态影响。

Round 221 建立四层 fail-closed 边界：`.gitignore` 最终有效规则覆盖全部 `App_Data`；`.dockerignore` 最终两个有效规则同时覆盖目录和递归内容；API project 对 `Content`/`None` 的 `App_Data\**\*` 明确禁止 build/publish copy；source runtime tree 不允许任何 payload、symlink、junction 或特殊文件。新 Python validator 还固定 UTF-8/LF、regular non-link contract input 与 read-time identity stability，并接入 authoritative lint gate。NuGet restore validator 同步从“必须是最终两项”收紧为更准确的组合合同：fresh-cache 两项必须相邻、其后不得有 negation，但可追加纯排除规则；对应 217 个 NuGet validator tests 全部通过。13 个 targeted mutation tests（受限 Windows 账户的真实 symlink case 跳过）和独立 C# contract 固定所有声明及绕过清单；post-fix Release build/publish canary 的 runtime-state entry count 均为 `0`。

这项控制减少 repository/package/image 泄漏和非确定性，但不等价于生产运行时状态设计完成。真实 Docker/BuildKit context 与 layers、Kubernetes writable volume、principal/tenant isolation、encryption、backup/restore、retention、capacity 和 multi-replica consistency 仍需现场验收。NuGet direct/transitive vulnerability audit、既有 fail-closed 边界及 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 保持不变；结论仍为 **repository/local contract passed; live production acceptance pending**。

### 2.180 Final Worker admission authority readiness parity（Round 233，2026-08-31）

对照 Kubernetes readiness 的“停止向暂时不能承载流量的 Pod 发送新流量”语义和 ASP.NET Core health-check aggregation，本轮把 Worker readiness 从部分依赖重算改为最终 authority 查询。`WorkerExecutionAdmissionHealthCheck` 只依赖 `IWorkerExecutionAdmissionGate`，再次执行 decision fail-closed validation，并只允许合法 accepted decision 返回 Healthy；其余路径均固定低敏 Unhealthy。Program 仅在 Worker/Combined role 注册该 check，避免 API-only role 宣称 Worker 能执行。

这是 repository composition/readiness 合同，不证明真实 SQL lease、Docker daemon、Kubernetes scheduling、网络分区或多副本接管。Round 233 sealed evidence aggregate 为 `c1e09226572e4c371e61345a923a7a867d235c681252d0d3281a1fcdc33f7496`；成熟度保持 **repository/local contract passed; live production acceptance pending**。

### 2.181 Host shutdown readiness publication fence（Round 234，2026-08-31）

Kubernetes terminating endpoint 可能在应用仍可响应 HTTP 的窗口内继续收到 probe；仅关闭 Worker claim admission 不足以保证 `/health/ready` 立即变为 503。本轮把 `IHostApplicationLifetime.ApplicationStopping` 绑定到 `AgentReadinessCoordinator`，并在 new-flight admission、queued physical start、shared-flight await 返回和最终 result publication 四处建立永久 fence。停止信号完成在途 flight 为固定 Unhealthy、请求 cancellation，并保留不合作 physical aggregate 的 single-flight slot 到真实 settlement。最终 publication 在 `_flightSync` 下覆盖 late Healthy，避免 termination 窗口内 readiness 复活。

实现保留 caller cancellation、6 秒 monotonic deadline、retained-slot telemetry、低敏 synthetic payload 和独立 liveness 合同；metrics 继续使用既有 `unhealthy` outcome，防止 shutdown reason 扩大标签域。静态 validator 与 negative mutations 固定 Host token 接线、registration、pre/post fences、locked override、cancellation signal 和 lifecycle registration disposal。

本地合同不能证明真实 kubelet endpoint propagation、Ingress/LB draining、SIGTERM delivery、termination grace、CNI 延迟或多副本 rollout。NuGet direct/transitive audit、Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 与既有 fail-closed 边界不变；结论仍为 **repository/local contract passed; live production acceptance pending**。

### 2.235 Bounded readiness waiter admission (2026-08-31)

A single-flight physical readiness aggregate alone does not bound the number of HTTP request tasks waiting on that aggregate. Round 235 therefore adds a race-safe compare/exchange admission cap around callers: Production fixes 64 admitted waiters, rejects the 65th immediately with a synthetic low-sensitivity unhealthy report, and releases admission in `finally` for success, failure, deadline, shutdown, and caller cancellation. Rejection never starts a second physical aggregate and does not alter retained-slot settlement.

Current-state and rejection telemetry use `coding_agent.readiness.waiters.active` and `coding_agent.readiness.waiters.rejected` without high-cardinality labels. Kubernetes static validation requires exactly the reviewed shared setting and forbids role/workload override; target acceptance expects the same live ConfigMap value. Integration tests cover concurrent overflow, replacement after caller cancellation, unchanged physical cancellation semantics, fixed 503 payload hygiene, and option validation. The dedicated non-public management listener remains a separate unresolved production hardening item.

**repository/local contract passed; live production acceptance pending**


## Round 239：API failure-domain availability contract（2026-09-01）

参考 Kubernetes HPA、scheduler topology spread 与 PodDisruptionBudget 的职责分界，API 副本现在由唯一的 `autoscaling/v2` HPA 管理 2–8 个副本，Deployment 省略 `spec.replicas`，同时把至少两个 API Pod 从 best-effort spread 提升为 zone + hostname 双重 hard spread：`maxSkew=1`、`minDomains=2`、`DoNotSchedule`。这避免 declarative re-apply 重置 HPA scale subresource，也避免 scheduler 在 zone/node 缩容或标签漂移时把全部 public/operator endpoint 共置到单一故障域。RollingUpdate 与 PDB 保持独立：`maxUnavailable=0` 约束 Deployment rollout，`minAvailable=1` 只约束 voluntary eviction，二者都不能证明 involuntary failure survival。

升级后的 v2 policy/validator/mutation suite 同时冻结 HPA target/min/max、Deployment replica ownership、manifest、PDB、live scenario/evidence schema、文档和两个 workflow gate。真实两 zone/两 node placement、rollout、Pod/node/zone failure、EndpointSlice 与 LB propagation、剩余副本容量仍未现场验收，因此结论保持 **repository/local contract passed; live production acceptance pending**。

### 2.240 Namespace resource governance（Round 240，2026-09-01，星期二）

生产 namespace 现在由单一 canonical `ResourceQuota` 与单一 `LimitRange` 约束。ResourceQuota 对 requests/limits、PVC storage、Pod 与 namespaced controller/object 数量设置有界预算，并以 `services.nodeports=0`、`services.loadbalancers=0` 阻断未审查的直接暴露。容量模型按 native sidecar/init/application container 的有效资源计算 API 三 Pod surge、单 Worker、单 migration，并保留至少 10% aggregate headroom、三个 Pod 槽位与两份 200Gi workspace claim。

LimitRange 的 defaults/min/max/ratio 仅是 admission safety net；API、Worker、Migration 的每个 init/app container 仍必须显式声明正值 requests/limits。Quota exhaustion、第二 PVC 不可容纳、对象泄漏或 injected ResourceQuota/LimitRange 冲突均必须 fail closed，不能通过临时删除/抬高 quota 或放开 NodePort/LoadBalancer 绕过。Kubernetes API-server admission、ReplicaSet surge、scheduler/node/CSI 容量、Secret 双版本轮换、真实 denied-service 响应仍需现场绑定 cluster/namespace/object identity 验收。**repository/local contract passed; live production acceptance pending**.

### 2.241 Namespace quota saturation and drift alerting（Round 241，2026-09-01，星期二）

Round 240 的 admission budget 现在增加 vendor-neutral operational alert contract。它采用 kube-state-metrics stable `kube_resourcequota` hard/used series，绑定 canonical namespace/quota/resource identity，并要求 duplicate scrape reduction、80%/90%/full/exceeded 多窗口告警、canonical hard drift、zero-hard 与 singleton object protected-state exact check，以及 180 秒 missing telemetry critical。该设计参考 [Kubernetes ResourceQuota](https://kubernetes.io/docs/concepts/policy/resource-quotas/) 的 `status.hard/status.used` 语义、[kube-state-metrics ResourceQuota stable metric contract](https://github.com/kubernetes/kube-state-metrics/blob/main/docs/metrics/workload/resources/resourcequota-metrics.md)，以及 [kube-prometheus `KubeQuotaAlmostFull` rules](https://github.com/prometheus-operator/kube-prometheus/blob/main/manifests/kubernetesControlPlane-prometheusRule.yaml) 的 quota almost-full 告警实践，但不把某个 Prometheus Operator CRD 放入 repository base。

Adapter 必须固定 kube-state-metrics image/config、资源 quantity/name normalization、exact backend queries、alert-engine self-monitoring、independent notification route 和 synthetic fault evidence。`status.used` 不是 API-server rejection receipt，也不能证明 node/scheduler/storage/network/SQL capacity；告警更不能自动修改 ResourceQuota/LimitRange。真实 backend rule、cluster identity、故障注入和通知时间线未完成前，missing telemetry 必须 fail closed。**repository/local contract passed; live production acceptance pending**

### 2.242 Namespace governance live acceptance evidence contract（Round 242，2026-09-01，星期二）

The repository now converts the Round 240 admission policy and Round 241 alert policy into one externally bound live-evidence contract. The design follows the production pattern of separating repository schema validation from protected-environment execution: the API-server and object identities are external expectations, evidence is low sensitivity and checksum bound, producer and approver identities are independent digests, and repository fixtures are explicitly non-authoritative.

Acceptance requires all eight governance scenarios and eleven synthetic alert scenarios, exact canonical ResourceQuota/LimitRange state, before/after object integrity, API-server/event/object receipt digests, cleanup proof, digest-pinned kube-state-metrics, alert-engine self-monitoring, and an independent notification path. Missing or mutated evidence fails closed and cannot be repaired by raising quota. This closes the repository-side evidence-schema gap but does not perform real Kubernetes or backend validation. **repository/local contract passed; live production acceptance pending**

The protected verifier consumes `namespace-resource-governance-live-evidence.json` with external expectations for API-server identity and every synthetic alert receipt.


### 2.243 Egress proxy live acceptance evidence contract（Round 243，2026-09-01，星期二）

The repository now separates proxy repository policy from protected-environment proof. `egress-proxy-live-evidence.json` binds externally pinned cluster and proxy object identities, provider allowlist, workload identity policy, configuration/capacity policy, source and change. Exact schema keys, duplicate-property rejection, bounded stable-file reads, an exact LF SHA-256 sidecar, low-sensitivity digests, independent producer/approver custody and a repository-fixture prohibition make the handoff fail closed.

The contract covers a high-availability restricted proxy, EndpointSlice/PDB state, real CNI enforcement, transparent platform mTLS workload identity, explicit CONNECT and provider TLS behavior, SSRF and protocol denials, no credential injection or direct fallback, bounded failure/recovery and self-monitored independent alert delivery. It deliberately remains backend neutral and does not add Envoy, Istio or Squid resources to the base. NetworkPolicy snapshots, repository fixtures and local mutation tests cannot establish production acceptance. **repository/local contract passed; live production acceptance pending**

### Round 244 — API failure-domain live acceptance evidence contract

Round 239 established hard two-zone/two-node scheduling intent, but static manifests could not prove real placement, endpoint convergence, request continuity, voluntary-drain behavior, or recovery. Round 244 adds a separate live-evidence policy and fail-closed verifier modeled on production systems that separate declarative desired state from protected-environment acceptance evidence.

The contract binds cluster and workload UIDs, source/change, manifest bundle and traffic-entrypoint policy externally; requires two-zone/two-node steady state, both Service EndpointSlices, PDB state and one digest-pinned image; and checks eight availability scenarios plus six alert-delivery faults. Evidence custody rejects repository fixtures, mutable/extra files, duplicate JSON properties, stale timestamps, raw sensitive fields, a non-exact sidecar and non-independent approval. This is intentionally backend-neutral and does not claim that a local schema validator exercised a provider load balancer or alert manager.

The approach follows Kubernetes' official distinctions: hard topology spread is scheduler behavior, PDB protects voluntary eviction rather than involuntary failures, EndpointSlice conditions are the service-routing observation surface, and node shutdown requires independent resilience validation. Remaining live work includes protected execution on the production-shaped cluster, provider/CNI/Ingress/LB receipts, and independent alert-route approval. **repository/local contract passed; live production acceptance pending**

## Round 245 reference review — SQL HA/DR live acceptance

The contract follows Microsoft primary guidance on Always On failover modes, high-availability client connectivity, recovery models, point-in-time restore, backup checksums, `RESTORE VERIFYONLY`, and `DBCC CHECKDB`. The repository deliberately does not force connection-string retry or `MultiSubnetFailover` changes: this agent has session/application-lock and unknown-commit-outcome boundaries that require separate runtime analysis. Instead, the live contract verifies the resulting connection and pool behavior and rejects automatic replay after an ambiguous commit.

The provider abstraction permits self-managed availability groups and managed zone-redundant SQL only when they prove the same observable invariants. Configuration intent, a provider SLA, backup existence, or `RESTORE VERIFYONLY` is not recovery proof; actual isolated full/PITR restoration, integrity checking, encryption recovery, application invariants, alert delivery, and independent custody are mandatory. Current result: **repository/local contract passed; live production acceptance pending**.

## Round 246 reference review — explicit production SqlClient semantics

The runtime review closed the connection-string-default gap left intentionally open in Round 245.
Microsoft.Data.SqlClient 7.0.2 defaults idle reconnect to a non-zero value (endpoint-dependent), and
pooling defaults do not bound connection lifetime. For this agent, transparent session replacement is
not allowed to blur session application-lock ownership, explicit transaction lifetime, or ambiguous
commit classification. Production startup therefore requires explicit `Connect Retry Count=0` and
explicit bounded pooling/lifetime, while preserving `MultiSubnetFailover=True` for HA listener
connection establishment. The source lock's derived non-pooled connection independently forces retry
zero.

The reviewed contract also pins encrypted certificate-validated transport, exact role-specific
`Application Name`, read-write intent, MARS off, ambient enlistment off, and security-info persistence
off. It rejects local attach/user-instance/database-mirroring modes and emits no connection material in
validation errors. Focused tests cover valid API/Worker/operator profiles, every unsafe property,
missing explicit fields, malformed-secret redaction, startup wiring, and source-lock derivation.

This is a repository/runtime contract, not evidence that an external listener, pool, SQL identity,
certificate, or failover path behaves correctly. Status remains **repository/local contract passed;
live production acceptance pending**.

## Round 247 delta — SQL deadlock telemetry failure isolation (2026-09-01)

The SQL Server 1205 retry boundary now maps every fixed runtime component, including `commit-retention-reaper`, and records retry count, completed retry delay, and terminal exhaustion through validated low-cardinality helpers. Hostile in-process `MeterListener` callbacks are contained so telemetry cannot interrupt a retry or replace the authoritative terminal deadlock exception. The backend-neutral production alert contract is `deploy/observability/sql-deadlock-retry-alert-policy.json`; it treats any exhaustion as critical and silence as `not-healthy`. No metric is a safe-replay receipt, and an unknown commit outcome still requires authoritative reconciliation. **repository/local contract passed; live production acceptance pending**.

## Round 253 reference review — durable lease-loss telemetry isolation (2026-09-01)

The design was checked against .NET runtime commit `eaf33d448f75e519da20083ac9392098964d7c74`, where `System.Diagnostics.Metrics.MeterListener` measurement callbacks are invoked on the recording path, and OpenTelemetry specification commit `eec6fadba46a5002f55ff88ce4405d58a1aa4aec`, whose error-handling guidance requires telemetry internals not to leak failures into application work and explicitly treats external callbacks as throwable. Those pinned primary sources justify an application-owned exception boundary; they do not replace runtime tests or environment evidence.

The resulting `deploy/observability/durable-lease-loss-alert-policy.json` keeps the metric attribute-free and observational. Durable store state, owner boundaries, cancellation, exact lease clearing, fencing tokens, and cache CAS convergence remain authoritative. The repository regression injects a synchronous hostile listener during cancellation reconciliation and proves the durable generation still wins. Real SQL, Kubernetes, backend OTLP mapping, failover and alert delivery are still pending. **repository/local contract passed; live production acceptance pending**

## Round 254 reference review — terminal job-run observer isolation (2026-09-01)

The job-run settlement boundary applies the same pinned .NET `MeterListener` synchronous-callback and OpenTelemetry error-containment findings reviewed in Round 253. `deploy/observability/job-run-completion-alert-policy.json` therefore keeps both instruments private, constrains status to the domain enum, rejects non-finite/negative durations, and requires admission capacity to be released before observer-facing Activity or metric calls. Separate catches ensure one hostile instrument callback cannot suppress the sibling attempt. This repository proof does not replace live Worker concurrency, Kubernetes, SQL, Collector/backend, or notification-route acceptance. **repository/local contract passed; live production acceptance pending**.

## Round 255 reference review — queue-wait observer isolation (2026-09-01)

The queue-wait boundary applies the pinned .NET runtime finding already reviewed for Round 253/254: `MeterListener` measurement callbacks execute synchronously on the recording path and therefore must be treated as untrusted in-process code. The pinned OpenTelemetry specification review also keeps instrument identity, cumulative temporality, unit, attribute domain, and missing-data behavior explicit. `deploy/observability/queue-wait-alert-policy.json` consequently makes the histogram private, accepts only finite non-negative values, permits only a boolean `lease` attribute, and requires observer failures to be contained before managed execution settlement. The regression exercises the actual terminal-claim branch and proves admission capacity returns. This repository proof does not replace live Worker concurrency, Kubernetes, SQL, Collector/backend, or notification-route acceptance. **repository/local contract passed; live production acceptance pending**.

## Round 256 reference review — job-submission observer isolation (2026-09-01)

Round 256 applies the pinned .NET runtime finding from Rounds 253–255: `MeterListener` measurement callbacks execute synchronously on the producer path and untrusted callbacks can throw. The OpenTelemetry error-handling guidance likewise requires telemetry failures not to escape into application work. `deploy/observability/job-submission-alert-policy.json` therefore keeps both counters private, validates only `storage=durable|local`, keeps the divergence metric attribute-free, and contains callback exceptions after committed cache/queue publication or before the stable rejection is returned.

The repository regressions exercise durable commit visibility, local admission-slot retention, local queue-signal retention, stable queue-full behavior, no-orphan divergence, and unknown-storage rejection. These primary-source findings and local tests do not prove live Kubernetes, SQL, Collector/backend, GitHub/Azure, OIDC, Sigstore, GHCR, or notification-route behavior. **repository/local contract passed; live production acceptance pending**.

## Round 257 reference review — run-recovery observer isolation (2026-09-01)

The previously pinned .NET runtime source (`eaf33d448f75e519da20083ac9392098964d7c74`) shows `MeterListener` callbacks execute synchronously on the producer recording path; the pinned OpenTelemetry specification review (`eec6fadba46a5002f55ff88ce4405d58a1aa4aec`) requires telemetry errors to be contained rather than escape into application work. The audit found run-finalization recovery, terminal reconciliation, and snapshot-persistence failure calls exposed public instruments before authoritative writes or stable typed exceptions. Round 257 makes those counters private, validates closed status/stage/reason domains, publishes success observations only after committed snapshots, and independently contains sibling failure/recovery callbacks.

`deploy/observability/run-recovery-alert-policy.json` and its validator/mutation suite pin the instrument identities, units, Worker-only role, cumulative OTLP mTLS export, silence behavior, and critical recovery signals. Hostile-listener lifecycle tests prove recovery snapshots and takeover continue without Orchestrator replay and terminal reconciliation still commits. This does not replace live Worker concurrency, Kubernetes, SQL/fencing, Collector/backend, or notification-route acceptance. **repository/local contract passed; live production acceptance pending**.
## Round 258 reference review — GitHub Actions low/high supply-chain gate (2026-09-01)

Round 258 closes the remaining high-confidence GitHub Actions scanner gap. The checksum-pinned zizmor 1.29.0 policy now runs offline, without repository config or ignores, with strict workflow collection, auditor persona, low minimum severity and high minimum confidence. Repository config, ignore annotations, network metadata, or runner tokens cannot lower the blocking threshold. All low-or-higher/high-confidence findings block the Gate; informational, low-confidence, and online-only audits remain outside this specific threshold.

All reported template-injection paths now bind GitHub context values through step-scoped environment entries before shell execution. Remote BuildKit start, capture, and cleanup operations pass only quoted shell variables for exact container and builder identities. The pushed-candidate custody finalizer follows the same rule for artifact name, source commit, run ID, and run attempt. Explicit job permissions retain least privilege and carry auditable inline rationale; Python validators preserve exact permission-map equality, and mutation tests reject malformed rationale, extra privilege, or restored direct expression interpolation.

The authoritative local scan covers the exact six protected/release workflows with actionlint and reports no low-or-higher/high-confidence zizmor finding; zizmor reports 38 built-in ignored items outside the selected blocking persona/confidence scope. Verifier job-envelope hashes, C# mirror contracts, release/Azure/CSI validators, and documentation are synchronized. This repository result does not execute GitHub protected environments, OIDC/Sigstore, GHCR, Azure, Kubernetes, SQL, Linux/Docker, multi-node failure recovery, immutable external archives, or soak acceptance. **repository/local contract passed; live production acceptance pending**.
## GitHub Dependency Review comparison update (2026-09-01, Round 259)

The repository now adopts the production pattern of reviewing dependency-graph deltas before merge rather than relying only on post-merge package audits. Its contract is stricter than a default sample: the action commit, PR-only event, exact read permission, timeout, all vulnerability scopes, `low` threshold, no warning-only mode, no snapshot-warning retry, no PR comment permission, no exception inputs, and absence of PR checkout/execution are independently mutation-tested. Existing NuGet direct/transitive audit remains mandatory after merge, so the controls are complementary rather than substitutes.

A production-grade license policy still requires organization/legal ownership and exact approved rules; this round intentionally does not invent one. Real GitHub ruleset, Dependency Graph, hosted-runner, fork-PR, API-failure, and negative-canary behavior remain unverified locally.

Status: **repository/local contract passed; live production acceptance pending**

## GitHub Merge Queue aggregate-check comparison update (2026-09-01, Round 261)

GitHub documents that a required merge-queue workflow must listen for `merge_group`, and that jobs depending on a failed or skipped prerequisite need an explicit status condition to report their own conclusion. The production workflow now separates the 75-minute `Repository production validation` job from the stable five-minute `Repository production gate` aggregate. The aggregate uses `always()` only for a bounded local shell result check, has empty permissions, performs no checkout/action/network work, and fails unless repository validation succeeds. It additionally requires Dependency Review success on pull requests and exact `skipped` on every supported non-PR event. This avoids separately requiring a PR-only check that cannot run for merge-group commits while ensuring its PR failure is reflected in the one stable required check.

A fail-closed validator pins the result matrix and rejects unknown events/results, cancellation/skip weakening, changed dependencies, non-empty permissions, checkout/action/network additions, and name duplication. Mutation tests, lint/release bridges, and the C# hash-backed mirror contract independently preserve the boundary; NuGet direct/transitive audit and Replay tuple remain unchanged. This comparison does not prove a real GitHub ruleset, GitHub App status identity, merge-group delivery, queue admission, base-update requeue, cancellation behavior, bypass policy, or negative canary. **repository/local contract passed; live production acceptance pending**.

## GitHub required-check naming comparison update (Round 262)

Production GitHub repositories must avoid reusing a required job/check display name across workflows because ruleset matching can become ambiguous or depend on multiple producers. The repository validator therefore scans all six workflow files and all 22 jobs, decodes supported quoted literals, falls back to job IDs only when `name` is absent, and accepts exactly one owner of `Repository production gate`. It rejects dynamic expressions, ambiguous YAML forms, duplicate job-level names, symlinked authorities, and quoted/Unicode-escaped collisions; a C# mirror and Python mutation suite independently enforce the inventory and parser boundary.

This is stricter than workflow-local duplicate counting, but remains repository evidence only. It does not establish which GitHub App emitted the live check, which check the ruleset selected, or whether queue admission and negative canaries behave correctly. NuGet direct/transitive audit, fail-closed aggregation, and the Replay tuple remain unchanged. **repository/local contract passed; live production acceptance pending**.

## GitHub workflow-tool archive extraction comparison update (Round 263)

Production CI bootstrap must treat a checksum-valid archive as untrusted structured input rather than granting the archive utility unrestricted filesystem semantics. Round 263 adds explicit HTTPS-only redirect policy and replaces direct actionlint/zizmor `tar`/`unzip` extraction with a bounded Python extractor that validates the full member table before creating files. It rejects traversal, absolute/platform-specific/non-portable names, case-fold collisions, duplicate expected binaries, links, devices/FIFOs, encrypted ZIP entries, hardlinked input archives, pre-existing output, and bounded expansion violations; regular files are created exclusively with sanitized modes and partial output is removed on failure.

The extractor has a fixed source digest in the static Ubuntu/toolchain validator, functional tar/ZIP adversarial tests, mutation coverage for wiring and redirect regressions, and an independent C# digest/semantic mirror. The real pinned Windows actionlint 1.7.12 and zizmor 1.29.0 archives pass this path. This is stronger than checksum-plus-`extractall`, but it does not prove upstream publisher custody, GitHub release storage, DNS/TLS trust, proxy behavior, runner-image integrity, protected environments, OIDC/Sigstore, or GHCR. NuGet direct/transitive audit, the existing fail-closed authority boundaries, and Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` remain unchanged. **repository/local contract passed; live production acceptance pending**.

## ShellCheck archive extraction comparison update (Round 264)

Round 264 extends the checksum-valid-but-untrusted archive model from actionlint/zizmor to ShellCheck. The shared extractor now opens XZ-compressed tar archives with an explicit `r:xz` mode while retaining full-table validation, exclusive regular-file creation, sanitized permissions, exact-member binding, bounded expansion, and cleanup on every failure. The Linux contract binds `shellcheck-v0.11.0/shellcheck`; the Windows contract binds `shellcheck.exe`. The bootstrap also verifies the extractor source digest before execution and constrains curl redirects to HTTPS, eliminating the remaining direct `tar`/`unzip` path in the shell quality Gate.

Functional XZ tests cover a valid release-shaped archive plus traversal, links, case collisions, and missing expected members. Python mutations reject extractor-hash, wiring, expected-member, redirect, raw-extraction, and Python-major regressions; the C# mirror pins the extractor digest and XZ semantics independently. This does not prove upstream publisher custody, GitHub release storage, DNS/TLS/proxy behavior, runner-image integrity, protected environments, OIDC/Sigstore, or GHCR. NuGet direct/transitive audit, fail-closed authority boundaries, and Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` remain unchanged. **repository/local contract passed; live production acceptance pending**.
## Trivy archive extraction and no-checkout handoff comparison update (Round 265)

Production CI should not treat a matching compressed-archive checksum as permission for an unrestricted archive utility to write into the runner filesystem. Round 265 routes all five Trivy 0.72.0 consumers through the previously reviewed extractor, pins both archive and extracted-binary identities, and adds exact-size admission for the 168,431,778-byte binary without widening the extractor's 128 MiB default. The explicit expected member is limited by a separate 256 MiB ceiling and exact equality; every other member retains the lower default. Download redirects are HTTPS-only, execution is bounded, the installed binary remains within a run/attempt-specific temporary directory, and no raw Trivy `tar`/`unzip` or privileged global installation remains.

For the two jobs that deliberately do not checkout repository bytes, the implementation uses a minimal immutable artifact rather than weakening isolation. The upstream job packages only the hash-pinned installer and extractor; the downstream job selects the action-returned artifact ID, requires digest equality, downloads under `${RUNNER_TEMP}`, validates an exact two-file regular/single-link layout and size ceiling, and only then executes the installer. A dedicated fail-closed validator, adversarial mutations, workflow-local invocation, generic artifact validators, and an independent C# digest/semantic mirror reduce single-validator drift.

This is stronger than checksum-plus-`tar` and stronger than adding checkout to a signing/verification job, but it cannot prove the upstream Trivy publisher, GitHub release storage, Artifact service, runner-image custody, DNS/TLS/proxy path, protected environment, OIDC/Sigstore, GHCR, Azure, Kubernetes, or SQL behavior. NuGet direct/transitive vulnerability audit, existing fail-closed boundaries, and Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` remain unchanged. **repository/local contract passed; live production acceptance pending**.

### Round 267 — HPA-aware API failure-domain live acceptance convergence

Round 266 made the API HPA the sole replica owner across a reviewed 2-8 range, exposing an inconsistency in the older live evidence contract: it still required exactly two ready Pods, endpoints, PDB expected Pods, and scenario baselines. The v2 live policy removes that fixed fixture and externally binds the HPA UID. Evidence now proves one current, converged replica count across HPA status and conditions, Deployment scale/status, unique ready Pods, both Service EndpointSlices, PDB generation/status, and scenario before/after state.

The mutation suite uses four replicas by default and independently accepts the two- and eight-replica boundaries. It rejects out-of-range or unconverged HPA state, stale HPA/Deployment/PDB observations, controller/Pod/endpoint/PDB count disagreement, HPA identity drift, scenario-baseline drift, a zero continuity minimum, and loss of two-node/two-zone coverage. It allows more than two Pods on the two eligible domains, matching hard-spread semantics without falsely requiring one domain per Pod. The existing fail-closed continuity, no-colocation, custody, low-sensitivity, alerting, and exact-sidecar rules remain intact.

This closes a repository/local contradiction; it does not exercise a real metrics adapter, scheduler, CNI, ingress/load balancer, disruption controller, SQL dependency, or alert route. **repository/local contract passed; live production acceptance pending**

### Round 268 — protected HPA elasticity acceptance

Round 268 closes the static-snapshot gap in the HPA failure-domain contract. It adds a fail-closed live evidence schema for an externally driven, digest-pinned CPU load, a bound Metrics API identity, and three fully converged phases. The accepted transition starts at two through six replicas, crosses the 65% target, scales up by at least one but never beyond seven within 600 seconds, then returns to the exact baseline no sooner than the 600-second stabilization floor and no later than 1,200 seconds after load removal. HPA generation/status, Deployment, public and operator endpoints, PDB health, fresh complete metrics, non-limited conditions, request continuity, and receipts must agree at every phase.

This is stronger than a manifest inspection or one steady-state snapshot: it rejects max-bound `ScalingLimited` as success, stale/missing metrics, count disagreement, early or late scale-down, failed requests, zero endpoints, unpinned tooling, and incomplete cleanup/custody. Repository fixtures prove validator behavior only and cannot be promoted to production acceptance. It still does not prove sustained capacity, real traffic distributions, metrics-backend durability, cloud-provider scheduling/CNI, ingress/load-balancer convergence, SQL availability, notification delivery, or protected GitHub/Azure/Kubernetes/OIDC/Sigstore/GHCR custody. The Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

### Round 269 — protected HPA Metrics API outage acceptance

Kubernetes documents a conservative HPA algorithm for missing metrics and skipped downscaling when metric evaluation cannot support a safe reduction; controller status exposes metric failures through `ScalingActive=False` reasons such as `FailedGetResourceMetric`. Round 269 turns that behavior into a protected evidence boundary rather than assuming it from the manifest. The v4 policy requires a post-scale-up, post-load-removal outage long enough to exceed the ordinary 600-second downscale stabilization window while holding the scaled HPA, Deployment, Service endpoint, and PDB counts with continuous traffic.

The validator distinguishes an absent metric from a stale one, pins HPA UID/generation and Metrics API identity, requires the exact scaling-failure reason, bounds outage and recovery, restarts the stabilization clock only after a fresh recovered sample, and binds backend plus independent notification receipts for a new critical alert fault. Outage-wide minima separately cover HPA current/desired replicas, Deployment spec/ready replicas, and public/operator ready endpoints, preventing a final recovered snapshot from hiding a transient drop. Mutations reject shorter/longer outages, any replica or endpoint decrease, identity drift, stale metrics, incorrect conditions, delayed recovery, early scale-down, traffic failures, and missing receipts.

This is repository/local enforcement of evidence shape, not proof that a live Metrics API or production controller behaves as modeled. Provider, alert backend, notification route, traffic path, SQL dependency, and protected GitHub/Azure/Kubernetes/OIDC/Sigstore/GHCR custody remain external acceptance work. Replay remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**
### Round 270 — API-server-observed HPA spec binding

Kubernetes admission and reconciliation operate on the API-server object, so repository intent and a rendered-manifest digest cannot by themselves prove the HPA spec that the controller consumes. Round 270 upgrades both API failure-domain policies and protected evidence to v5. The contract carries the exact approved autoscaling/v2 projection, requires a field-level server observation, recomputes a deterministic SHA-256 digest, compares an independently supplied expectation, and binds the result to one HPA UID, generation, observation timestamp, and protected API receipt.

This is intentionally stricter than recording only `minReplicas` and `maxReplicas`: mutations to `scaleTargetRef`, CPU target, scale-up policy, scale-down policy, or the 600-second stabilization window are acceptance failures. The field-level projection prevents a collector from presenting an opaque digest whose content cannot be independently reviewed, while exact-key validation keeps defaulted or unreviewed behavior from silently entering the acceptance surface.

The repository and mutation gates establish only the local contract. The true Kubernetes API read and protected custody chain remain external: repository/local contract passed; live production acceptance pending.

### Round 271 — topology-spread eligible-domain and rollout-revision isolation

Kubernetes topology-spread accounting has two eligibility switches with materially different defaults: node affinity is honored by default, while node taints are ignored unless requested. The repository now states both decisions explicitly as `Honor`, avoiding a configuration whose apparent two-domain capacity includes nodes that the API Pod cannot tolerate. It also adopts the documented Deployment pattern `matchLabelKeys: [pod-template-hash]` so each rolling-update revision is spread against its own peers.

This is a configuration and local contract improvement, not a provider claim. A real cluster can still have incorrect/missing zone labels, admission mutation, incompatible API support, taint/toleration drift, insufficient capacity, or scheduler behavior not represented by a source manifest. The production acceptance boundary therefore still requires API-server-observed fields and live rollout/domain-loss evidence: **repository/local contract passed; live production acceptance pending**


## GitHub Dependency Review license-admission comparison update (2026-09-02, Round 272)

The pinned `actions/dependency-review-action` v5 implementation emits `invalid-license-changes` with `unlicensed`, `unresolved`, and `forbidden` arrays when license checking is enabled. Its native failure path blocks forbidden and unresolved licenses, but missing/`NOASSERTION` metadata is reported without setting failure. The production workflow therefore combines the immutable action with an exact `Apache-2.0, MIT` technical allowlist and a trusted post-action guard that rejects every non-empty category plus absent, malformed, oversized, or schema-drifted output. The output is transferred as an environment value rather than embedded in shell source, and no PR-controlled file is checked out or executed. This closes a fail-open unknown-license edge while preserving the PR-only token/event boundary and aggregate merge-queue check identity. Legal approval, existing-inventory disposition, real GitHub Dependency Graph behavior, and live canaries remain external acceptance. **repository/local contract passed; live production acceptance pending**.

### Round 273 — duplicate JSON member rejection in dependency admission

RFC 8259 calls for unique object member names because duplicate handling is not interoperable. The production Dependency Review guard now consumes member pairs explicitly and fails before schema evaluation when any object repeats a name. This independently implemented boundary prevents ordinary last-value-wins decoding from erasing an earlier populated rejection category. The error is intentionally generic, and executable tests verify both rejection and non-disclosure.

This strengthens the local workflow/parser contract only; real GitHub action output, repository rulesets, legal governance, and negative canaries remain live acceptance work. **repository/local contract passed; live production acceptance pending**

### Round 274 — Dependency Review consumer trust-domain isolation

GitHub job command files can mutate later steps in the same job, so an immutable third-party action and its parser were not independent merely because they were separate steps. The workflow now transfers one declared job output into a fresh empty-permission consumer with no action, checkout, or token. Absolute tools, disabled Bash startup files, and Python isolated/no-site mode narrow ambient execution influence. Exact workflow hashes and negative tests bind the separation and aggregate result matrix.

This is repository/local trust-domain hardening; real GitHub job isolation and ruleset behavior remain external acceptance. **repository/local contract passed; live production acceptance pending**

### Round 275 — Dependabot configuration as reviewed policy, not mutable automation

Automated dependency discovery is useful only when the automation's own scope is constrained. The repository now admits exactly three dependency ecosystems and exact weekly windows, labels, and pull-request limits. A bounded non-link reader plus a deliberately narrow parser and final byte-for-byte canonical comparison reject duplicate keys, YAML aliases/anchors/tags, expressions, comments, implicit defaults, and unreviewed filtering, grouping, registry, target-branch, vendoring, or insecure-execution controls. Workflow lint, release validation, Python mutation tests, and a C# digest mirror form independent enforcement paths.

This hardening does not make Dependabot updates self-approving: immutable GitHub Action SHAs and exact workflow contracts continue to require explicit review. Nor does repository code prove GitHub-hosted scheduler, token, label, ruleset, or private-registry behavior. The production boundary remains **repository/local contract passed; live production acceptance pending**.
### Round 276 — Dependabot rebase behavior is explicit policy, not a GitHub default

GitHub's current Dependabot options reference describes automatic rebasing as the default and `rebase-strategy: disabled` as the supported opt-out. The repository now requires that value independently in all three admitted update ecosystems and mirrors the exact 803-byte canonical file by SHA-256 in C#. Negative tests cover missing, `auto`, duplicate, order-drift, and every-ecosystem coverage, while the existing workflow lint and release bridge preserve transitive enforcement.

The control is intentionally scoped: it limits routine bot-initiated rebasing but cannot prove GitHub-hosted rulesets, approval invalidation, command authorization, or branch-write behavior. GitHub also documents that already-open pull requests can continue rebasing until 30 days after opening. Exact reviewed-head admission and live changed-head canaries remain deployment prerequisites. **repository/local contract passed; live production acceptance pending**
## Round 277 reference review: Dependabot cooldown as explicit supply-chain authority (2026-09-02)

GitHub's [official Dependabot options reference](https://docs.github.com/en/code-security/reference/supply-chain-security/dependabot-options-reference#cooldown) defines `cooldown` as a configurable delay for newly released versions and permits `default-days` from 0 through 90. GitHub's [July 14, 2026 default-cooldown change](https://github.blog/changelog/2026-07-14-dependabot-version-updates-introduce-default-package-cooldown/) also demonstrates that the default can change independently of this repository. Relying on omission is therefore not a stable production policy. The repository now pins seven days for NuGet, GitHub Actions, and Docker, rejects narrower defaults and unreviewed semver/exclusion surfaces, and preserves immediate security updates because GitHub states that cooldown does not affect them.

This is a repository/local contract, not proof of upstream trust or live scheduler behavior. A seven-day observation window can reduce exposure to immediately discovered malicious or broken releases but cannot establish package safety, and weekly cadence may extend total latency. Production acceptance still requires controlled young/old/security fixtures and independently retained GitHub evidence. **repository/local contract passed; live production acceptance pending**

## Dependabot cross-ecosystem security routing review (2026-09-02, Round 278)

Production dependency automation should route action and container updates through the same security review surface as application packages. GitHub's [official labels semantics](https://docs.github.com/en/code-security/reference/supply-chain-security/dependabot-options-reference#labels--) make custom labels package-manager-wide, replace default labels, and ignore undefined names. The repository now requires `security-review` exactly once for NuGet, GitHub Actions, and Docker, retains `ci`/`container` classification, and rejects asymmetric, duplicate, reordered, or case-drifted variants through mutations, exact bytes, release bridging, and the C# mirror.

This is stricter repository routing policy, not proof of live GitHub behavior. The target repository must demonstrate label existence and one Dependabot PR per ecosystem; reviewers must still rely on protected rulesets, CODEOWNERS, required checks, exact reviewed heads, and merge-queue results rather than label presence. **repository/local contract passed; live production acceptance pending**

## Repository warning authority review (2026-09-02, Round 279)

Production-grade .NET agents should not rely on a single CI command-line flag to make warnings fatal. This repository now combines compiler-level `TreatWarningsAsErrors=true` with task-level `MSBuildTreatWarningsAsErrors=true` in the inherited root properties, while preserving explicit NuGet audit warning codes. A fail-closed validator rejects conditional or duplicate authority, project-local shadowing, and standard warning-demotion properties under all first-party source, test, and tool projects. Mutation tests and a switch-free CS0219 build/publish canary verify the negative path.

The review result is limited to repository semantics and local toolchain behavior. Live production acceptance still requires the exact GitHub, container, registry, signing, deployment, SQL, and runtime evidence specified elsewhere.  The warning authority validator additionally uses case-insensitive XML local-name matching and rejects command-line property/switch downgrades on all statically discovered restore-capable `dotnet` commands. **repository/local contract passed; live production acceptance pending**

## Repository-wide NuGet locked-restore authority (2026-09-02, Round 280)

`Directory.Build.props` now unconditionally fixes both `RestorePackagesWithLockFile=true` and `RestoreLockedMode=true`. Explicit CI, release, and Docker restores retain `--locked-mode` as defense in depth, while IDE restores, implicit restores, and plain `dotnet restore` invocations now fail instead of silently re-resolving a dependency graph that disagrees with a committed `packages.lock.json`. A .NET SDK 10.0.302 negative canary created a consistent lock file, changed a direct package version, omitted `--locked-mode`, and confirmed that the repository authority rejected the drift with `NU1004`.

The fail-closed restore-boundary validator requires each lock authority once, with canonical casing, an unconditional `PropertyGroup`, an unconditional property node, and value `true`. It rejects any redeclaration in first-party `.csproj`, `.props`, or `.targets` files under `src/`, `tests/`, or `tools/`. It also rejects `/p:`, `-p:`, and `--property:` overrides of either property in every scanned `dotnet restore/build/test/publish/pack/run/format/msbuild` command, including same-value overrides, so invocation sites cannot become competing authorities. Dependency updates must continue to submit reviewed project changes and all affected committed lock files together; force evaluation is not a production release path. This repository contract does not prove live GitHub runner behavior, NuGet availability, malicious-source resistance, signer-certificate rotation, or published-image execution. The Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## NuGet declaration/lock reference review (2026-09-02, Round 281)

Production-grade .NET repositories commonly centralize package versions, but the safety property needed here is not the presence of Directory.Packages.props; it is a single reviewed declaration authority whose evaluated direct requests agree with an immutable lock graph. A repository-external SDK 10.0.302 Central Package Management experiment showed that moving the current 21 unique versions into central management causes locked restore NU1004 classification drift. Because the standing contract requires byte continuity for all 23 packages.lock.json files, the migration was rejected rather than force-evaluated.

The implemented boundary instead validates 32 current direct declarations end to end: canonical PackageReference, literal stable numeric version, no conditions or MSBuild indirection, no alternate version/item authority, case-insensitive project uniqueness, exact direct-set parity per lock framework, canonical NuGet bare-version `requested` range, and declared/resolved equality. Fifteen Python mutations cover declaration and lock drift, while a C# repository mirror independently checks declaration/direct-lock counts and required mutation coverage. This is repository admission evidence only; live NuGet, GitHub, registry, Kubernetes, SQL, OIDC, Sigstore, and Azure acceptance remain outstanding. Replay tuple: `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## Repository text-integrity reference review (2026-09-02, Round 282)

The pre-commit-hooks project separates BOM and mixed-line-ending checks, while OpenTelemetry Collector treats Markdown lint and spelling as repository-wide default validation rather than optional prose review. The applicable production lesson is that release documentation is executable governance input: it needs deterministic byte validation plus semantic sentinels, not visual inspection alone.

Round 282 applies that lesson without adding a mutable formatter or network dependency. The existing bounded stable-file reader now rejects hidden TABs, other non-newline ASCII controls, and the known unresolved replay-template sentinel. Focused mutations exercise each case, and a C# mirror binds the five production documents to the exact Replay tuple. These upstream practices inform repository validation only and cannot replace live protected-environment or runtime evidence. Replay tuple: `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## Round 288: bounded inbound HTTP header envelope (2026-09-03)

The production transport contract now pins the HTTP/1 request line to 8 KiB, aggregate request headers to 16 KiB and 64 fields, and the HTTP/2 decoded header field block to 16 KiB. These limits are configured directly on Kestrel before listener startup, validated as bounded options, repeated in both application configuration authorities, and frozen in the shared Kubernetes ConfigMap and target-acceptance reader. Public, management, and operator listeners therefore share one process-wide parser envelope while retaining independent connection admission budgets.

Real Kestrel socket tests prove HTTP/1 over-limit request lines and header count/bytes fail before endpoint execution. Range tests reject zero/oversized values, Production rejects any drift from the reviewed constants, and Kubernetes mutations reject missing, reordered, overridden, or changed values. An ingress or gateway must enforce compatible or stricter limits and must not translate an over-limit request into a larger downstream envelope.

This repository proof does not establish live ingress behavior, HTTP/2 peer interoperability, managed load-balancer limits, or attack-traffic capacity. Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## Round 289: bounded HTTP/2 flow-control receive windows (2026-09-03)

Kestrel's HTTP/2 receive credit is now part of the reviewed production transport contract rather than an inherited framework default. The initial connection window is fixed at 262144 bytes and the initial stream window at 131072 bytes. The stream window equals the maximum encoded request body, while the connection window admits at most two maximum-sized bodies before application consumption must return connection-level credit. Supported configuration is bounded to 65535 through 16777216 bytes and requires the stream window not to exceed the connection window; invalid configuration fails closed before traffic is served.

A real cleartext HTTP/2 socket test sends the client preface and SETTINGS frame, then parses Kestrel's server SETTINGS and connection WINDOW_UPDATE frames. It proves the advertised SETTINGS_INITIAL_WINDOW_SIZE, MAX_CONCURRENT_STREAMS, and connection-level credit match the runtime contract instead of merely reflecting configured option objects. Shared Kubernetes configuration, repository validation, target acceptance, startup drift tests, top-level documentation, and the operations runbook carry the same sixteen-setting authority.

These windows bound Kestrel-side receive credit; they do not prove ingress, service-mesh, load-balancer, client, or kernel buffering, nor do they establish attack-traffic capacity. Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## 2026-09-03 Round 290：显式 HTTP/2 keep-alive PING 合同

Microsoft 的 ASP.NET Core Kestrel 安全指导要求评估 `Http2.KeepAlivePingDelay` 与 `Http2.KeepAlivePingTimeout`，避免长期 frame-silent 连接仅依赖框架默认值。Kestrel API 语义是：在 delay 内未收到任何 frame 后发送 PING；timeout 内未收到 ACK 则关闭连接。参考：

- https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/options
- https://learn.microsoft.com/aspnet/core/security/dos
- https://learn.microsoft.com/dotnet/api/microsoft.aspnetcore.server.kestrel.core.http2limits.keepalivepingdelay
- https://learn.microsoft.com/dotnet/api/microsoft.aspnetcore.server.kestrel.core.http2limits.keepalivepingtimeout

本仓库把 production delay/timeout 固定为 `30s/20s`：对已建立但停止产生 frame 的 HTTP/2 peer，最迟约 50 秒进入连接关闭路径；request-free HTTP/1.1/HTTP/2 idle keep-alive ceiling 仍为 75 秒。配置范围分别为 `1..300s` 与 `1..60s`，Production 任何漂移都在启动时 fail closed。Kubernetes ConfigMap、repository validator、target acceptance、mutation tests 和 C# mirror 必须同时出现精确值；真实 h2c wire test 必须观察 non-ACK PING 并证明不回 ACK 时连接被关闭。

这不替代入口代理的连接洪水、per-client fairness、HTTP/2 rapid reset 或目标集群网络故障演练；也不声称真实负载均衡器会透明传播 PING。Replay tuple 沿用既有受审值且未改变。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**

## 2026-09-03 Round 291：HTTP/2 decoder memory envelope

Kestrel exposes `Http2Limits.HeaderTableSize` and `Http2Limits.MaxFrameSize` as the remaining peer-facing HTTP/2 decoder limits. The production contract now fixes the inbound HPACK dynamic table to `0` and the maximum frame payload to the protocol minimum `16384` bytes. This avoids inheriting future framework defaults, removes peer-controlled dynamic-table state, and caps each decoded frame allocation before stream processing. Supported configuration is bounded to header table `0..65536` and frame payload `16384..16777215`; Production rejects any drift before listeners serve traffic.

The shared Kubernetes ConfigMap, repository validator, target acceptance runner, default/Production application settings, C# option mirror, and mutation tests all carry the same ordered twenty-two-setting authority. A real h2c test observes `SETTINGS_HEADER_TABLE_SIZE=0`; another sends a 16385-byte frame header and requires a connection `GOAWAY` with `FRAME_SIZE_ERROR`.

This bounds Kestrel-side request-header compression state and frame payloads only. It does not prove ingress, service-mesh, load-balancer or client enforcement, kernel/socket buffering, rapid-reset capacity, or live attack resistance. The Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**

## 2026-09-03 Round 292: explicit Kestrel request/response pipe buffers

ASP.NET Core exposes `KestrelServerLimits.MaxRequestBufferSize` and `MaxResponseBufferSize` as application-pipe backpressure thresholds. The framework defaults are currently 1048576 and 65536 bytes respectively, but relying on defaults leaves the memory envelope vulnerable to framework drift. The production contract therefore fixes request buffering to 131072 bytes and response buffering to 65536 bytes, validates bounded ranges, and requires the request threshold to cover both accepted request-line and aggregate-header limits. A request buffer smaller than the maximum body remains valid because request bodies are streamed.

References: `https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/options`, `https://learn.microsoft.com/dotnet/api/microsoft.aspnetcore.server.kestrel.core.kestrelserverlimits.maxrequestbuffersize`, `https://learn.microsoft.com/dotnet/api/microsoft.aspnetcore.server.kestrel.core.kestrelserverlimits.maxresponsebuffersize`, and `https://github.com/dotnet/aspnetcore/blob/main/src/Servers/Kestrel/Core/src/KestrelServerLimits.cs`.

This is a repository and Kestrel application-pipe contract. It does not prove socket, proxy, ingress, load-balancer, service-mesh, client, or downstream response buffering, and it is not an attack-capacity result. Replay tuple is unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**

## 2026-09-03 Round 293: explicit Kestrel minimum response data rate

ASP.NET Core 10.0.10 的 `KestrelServerLimits.MinResponseDataRate` 默认值仍是 240 bytes/s、5 秒 grace；依赖框架默认会让 slow-reader 边界随 runtime 漂移。Kestrel `TimeoutControl` 按 pending write 计时并给予 `max(grace, bytes/rate)`，HTTP/2 frame writer 在 connection 或 stream flow control 阻塞时同样启动计时。项目因此固定为 1024 bytes/s、10 秒 grace，与 request-body rate 合同对齐，并通过 typed options、Kestrel options、shared ConfigMap、role/workload shadow rejection、target acceptance 与 mutation tests 建立单一 authority。

项目 SSE endpoint 在有事件或 heartbeat 时立即 flush；空闲而没有 pending write 的时间不计入 response rate，因此没有添加 `IHttpMinResponseDataRateFeature` 例外。该实现借鉴的是 dotnet/aspnetcore v10.0.10 `KestrelServerLimits`、`TimeoutControl`、`Http2Connection` 和 `Http2FrameWriter` 的真实语义，不把配置映射误称为真实 edge 或端到端 slow-reader 验收。真实 Ingress/LB/service mesh、TLS/ALPN、kernel buffer、客户端停止读取和跨 Pod reconnect 仍待现场验证；`productionAccepted=false`，`repository/local contract passed; live production acceptance pending`。

## 2026-09-03 Round 294: explicit operator mTLS handshake deadline and live configuration acceptance

ASP.NET Core 10.0.10 的 `TlsHandshakeCallbackOptions.HandshakeTimeout` 当前默认是 10 秒；依赖默认会让慢速或永不完成 TLS ClientHello/mTLS 的连接占用 operator listener 槽位，并允许 runtime 升级改变边界。Production 现在把 `AgentOperatorListener:TlsHandshakeTimeoutSeconds` exact 固定为 5 秒，支持范围限制为 1..30 秒，并直接映射到 Kestrel callback HTTPS listener。真实本地 TCP wire test 建立到 `8443` 的连接但不发送 TLS bytes，要求连接在配置 deadline 附近被关闭。

Kubernetes API ConfigMap 是 operator listener 配置的唯一 authority。repository validator、C# manifest mirror、Python mutation tests 和 target-cluster acceptance 现在都检查完整 operator listener tuple（端口、TLS deadline、材料路径、DNS SAN 与 rotation policy）；即使攻击者同步重算 reviewed ConfigMap digest，缺失、漂移、放入 shared/Worker ConfigMap 或 workload env shadow 仍以 `configuration-invalid` fail closed。该合同只证明 repository、Kestrel 与只读 live configuration snapshot，不证明 Ingress、load balancer、service mesh、kernel backlog、真实 PKI handshake latency 或攻击容量。Replay tuple 未改变。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**

## Kestrel socket transport resource envelope (2026-09-03, Round 295)

Production fixes the socket transport below Kestrel's HTTP protocol pipes: `AgentHttpTransport__SocketBacklog=128`, `SocketMaxReadBufferBytes=131072`, `SocketMaxWriteBufferBytes=65536`, `SocketWaitForDataBeforeAllocatingBuffer=true`, `SocketNoDelay=true`, and `SocketUnsafePreferInlineScheduling=false`. Supported numeric ranges are backlog `1..4096` and each socket pipe threshold `4096..1048576`; the read threshold must also cover `MaxRequestHeadersTotalSize`. Startup range validation and the exact Production contract run before serving traffic.

The shared ConfigMap is the only Kubernetes authority. Repository validation requires the complete ordered thirty-setting `AgentHttpTransport__*` tuple and rejects missing, reordered, additional, drifted, role-shadowed, or workload-shadowed values. Target-cluster acceptance repeats the semantic check after binding the reviewed ConfigMap digest, so recomputing a digest for a modified ConfigMap does not authorize changed transport semantics.

`SocketTransportOptions.Backlog` bounds the pending connection queue exposed to the sockets transport; it is not the already-admitted active connection budget. Socket `MaxReadBufferSize`/`MaxWriteBufferSize` are transport-pipe backpressure thresholds and are distinct from `KestrelServerLimits.MaxRequestBufferSize`/`MaxResponseBufferSize`. Lazy allocation stays enabled so idle accepted sockets do not eagerly allocate read buffers, and unsafe inline continuation scheduling stays disabled. References: `https://github.com/dotnet/aspnetcore/blob/v10.0.10/src/Servers/Kestrel/Transport.Sockets/src/SocketTransportOptions.cs`, `https://github.com/dotnet/aspnetcore/blob/v10.0.10/src/Servers/Kestrel/Transport.Sockets/src/WebHostBuilderSocketExtensions.cs`, and `https://learn.microsoft.com/dotnet/api/microsoft.aspnetcore.server.kestrel.transport.sockets.sockettransportoptions`.

Repository configuration and option tests do not prove the effective kernel listen/SYN queues, Ingress/LB queueing, CNI/service-mesh behavior, SYN-flood resistance, or hostile-traffic capacity. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**

## 2026-09-03 Round 296：Kestrel 安全敏感默认值显式化

ASP.NET Core 的 `KestrelServerOptions` 暴露 `AllowResponseHeaderCompression`、`AllowSynchronousIO`、`AllowHostHeaderOverride` 与 `AllowAlternateSchemes`。生产控制面现在不再依赖 runtime 默认，而是通过 `AgentHttpTransportOptions` 固定四项为 `false` 并在 listener bind 前映射。Production exact-contract validation 拒绝任一 `true`；集成测试从 DI 读取实际 `KestrelServerOptions`，部署 mirror 与 Python mutation suite 覆盖缺失、漂移、role/workload shadow。

该选择遵循 Microsoft 对动态响应头压缩侧信道的安全说明，并保留 ASP.NET Core 默认禁止同步 I/O、Host override 与 alternate schemes 的严格语义。参考：[Kestrel options](https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/options?view=aspnetcore-10.0)、[HTTP/2 security considerations](https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/http2?view=aspnetcore-10.0)、[`KestrelServerOptions` API](https://learn.microsoft.com/dotnet/api/microsoft.aspnetcore.server.kestrel.core.kestrelserveroptions?view=aspnetcore-10.0) 和 [dotnet/aspnetcore source](https://github.com/dotnet/aspnetcore/blob/main/src/Servers/Kestrel/Core/src/KestrelServerOptions.cs)。

这是 repository、configuration 与本地 Kestrel options 合同，不证明 edge 未压缩或重写，也不证明真实 HTTP/3、企业代理、Ingress/LB/service mesh、目标 Kubernetes 或 hostile-traffic capacity。Replay tuple 保持不变。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**。

## Round 297 - strict HTTP/1 CRLF parsing (2026-09-03)

The .NET 10 Kestrel source pinned for this review is [`KestrelServerOptions.cs`](https://github.com/dotnet/aspnetcore/blob/81a1db8ff7c41e0f16c1a28e8e2b46978c77a4ea/src/Servers/Kestrel/Core/src/KestrelServerOptions.cs#L243-L261). It documents that bare LF request-line, header, and trailer terminators are accepted by default for compatibility and that `Microsoft.AspNetCore.Server.Kestrel.DisableHttp1LineFeedTerminators=true` requires CRLF. The installed ASP.NET Core runtime 10.0.11 binary was also checked for the exact switch identity before implementation.

The Agent now applies the switch before host-builder creation, verifies the process value, embeds the same value in the API runtime configuration, and exercises real Kestrel sockets with a valid CRLF control plus malformed request-line and header cases. This narrows parser differential risk but does not establish ingress-to-Pod parser equivalence or live resistance to request smuggling. Those claims require protected target wire tests across every HTTP hop. The Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 298 reference review: Kestrel request-string isolation and proxy trust (2026-09-03)

ASP.NET Core `v10.0.11` exposes `KestrelServerOptions.DisableStringReuse`; enabling it forces materialized request strings to be reallocated instead of reused across requests. The framework's `ForwardedHeadersOptionsSetup` separately treats case-insensitive `ForwardedHeaders_Enabled=true` as a compatibility switch, enables forwarded-for/proto processing, and clears the default known-network/proxy restrictions. Microsoft security guidance identifies the corresponding ASP.NET Core and .NET environment aliases. For this privileged Agent, ambient activation is therefore the wrong trust model.

The repository now fixes string reuse off and fails closed on all ambient aliases before traffic can be served. Kubernetes mutation tests also prove the aliases cannot be introduced through reviewed manifests. This is defense in depth, not proof of target proxy correctness or side-channel elimination; live edge trust, hop topology and spoofing tests remain pending. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 299 reference review: ASP.NET Core Host filtering semantics (2026-09-03)

ASP.NET Core `v10.0.11` reads `AllowedHosts` as a semicolon-delimited list. Its Host Filtering configuration manager falls back to `*` when the setting has no entries, and treats `*`, `0.0.0.0`, and `[::]` as top-level wildcards that disable host filtering. The framework also rebuilds Host filtering options on configuration change. Those defaults are convenient for general hosting but are not an acceptable mutable authority boundary for this privileged Agent.

The repository now validates Production input before `builder.Build()`, rejects every framework top-level wildcard with a fixed non-secret-bearing error, and installs a trimmed read-only post-configuration snapshot for every options reconstruction. The health check and Kubernetes contract reuse the same semantics. Primary sources: Microsoft [Host filtering documentation](https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/host-filtering?view=aspnetcore-10.0) and ASP.NET Core `v10.0.11` [`MiddlewareConfigurationManager`](https://github.com/dotnet/aspnetcore/blob/v10.0.11/src/Middleware/HostFiltering/src/MiddlewareConfigurationManager.cs). Live edge behavior remains unproven. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 300 reference review: HostFiltering empty-host and failure-body defaults (2026-09-03)

ASP.NET Core `v10.0.11` initializes `HostFilteringOptions.AllowEmptyHosts=true` and `IncludeFailureMessage=true`. The official middleware treats a missing/empty Host as allowed when the first value remains true, and writes its framework failure text when the second remains true. Those compatibility defaults are inappropriate at the unauthenticated authority boundary of a privileged production Agent even when `AllowedHosts` itself is explicit.

The repository now post-configures the reviewed immutable allowlist together with `AllowEmptyHosts=false` and `IncludeFailureMessage=false` on every options reconstruction. Framework-level tests prove missing and unapproved hosts stop with an empty `400` response, while Development retains caller configuration. Primary sources: ASP.NET Core `v10.0.11` [`HostFilteringOptions`](https://github.com/dotnet/aspnetcore/blob/v10.0.11/src/Middleware/HostFiltering/src/HostFilteringOptions.cs), [`HostFilteringMiddleware`](https://github.com/dotnet/aspnetcore/blob/v10.0.11/src/Middleware/HostFiltering/src/HostFilteringMiddleware.cs), and Microsoft [`AllowEmptyHosts`](https://learn.microsoft.com/dotnet/api/microsoft.aspnetcore.hostfiltering.hostfilteringoptions.allowemptyhosts?view=aspnetcore-10.0) / [`IncludeFailureMessage`](https://learn.microsoft.com/dotnet/api/microsoft.aspnetcore.hostfiltering.hostfilteringoptions.includefailuremessage?view=aspnetcore-10.0) API documentation. Live edge behavior remains unproven. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 301 reference delta：operator ClientHello SNI fail closed（2026-09-03）

参考 .NET/Kestrel 的 TLS handshake callback 模型后，专用 operator listener 现在从 `ClientHelloInfo.ServerName` 读取 SNI，并以不区分大小写的精确 DNS identity 与 `AgentOperatorListener:ServerCertificateDnsName` 比较。缺失或不匹配的 SNI 使用固定 `AuthenticationException` 在 `AcquireRequiredMaterial` 之前拒绝；不可信名称不会进入异常文本，错误连接也不会持有 operator TLS material lease。

此改进补上 application-owned TLS identity boundary，但并未把 SNI 与 HTTP Host Filtering 合并：两项检查覆盖不同协议阶段，均需保留。repository/local helper 与真实 socket tests 已覆盖正确、大小写、缺失、错误及后缀欺骗路径；真实 ingress/LB、证书/DNS 生命周期与握手可观测性仍未验收。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**。

## 2026-09-03 Round 302：operator 拒绝指标的固定基数边界

本轮沿用 .NET `System.Diagnostics.Metrics` counter 与现有 OpenTelemetry meter subscription，不引入新 package。`coding_agent.operator_listener.security_rejection` 只产生三个编译期枚举映射值：`connection_limit`、`server_name`、`client_certificate`。这与 Kestrel 自带 connection/TLS metrics 互补：项目指标表达本应用的 operator authority stage，而不是复制原始 SNI、证书或 socket identity。OpenTelemetry 对每个 attribute combination 保留聚合状态，因此原始请求或身份数据不能成为 metric attributes。

Telemetry observer 被明确视为非权威依赖；measurement callback 抛错被吞掉，连接 admission 和 TLS rejection 仍按原规则执行。真实 exporter cardinality、backend retention、alert routing、Ingress/LB 和 PKI 行为没有由仓库测试证明。Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 303 reference review: sparse cumulative rejection alerting（2026-09-03）

The vendor-neutral listener alert policy now covers the dedicated operator security-rejection counter instead of relying on documentation alone. It fixes the metric unit, sole `reason` attribute, three finite values, cumulative increase/rate queries, three immediate reason-specific critical alerts, synthetic faults and backend evidence fields. The existing operator admission alert remains the capacity boundary; the new alerts classify the fail-closed operator security stage without adding SNI, certificate or client identity dimensions.

OpenTelemetry cumulative monotonic sums require the backend to derive change over a window rather than compare process-lifetime totals. Event counters may legitimately have no exported series before the first event, so the contract deliberately uses the always-observed active gauge for telemetry silence instead of inventing a stale alert for the sparse counter. The metric is observational and cannot become connection authority or attack attribution. Live Collector/backend/notification acceptance remains pending. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 304 notification-delivery review（2026-09-03）

Prometheus Alertmanager's routing model provides the portable reference semantics used here: `group_by` defines aggregation identity, `group_wait` delays the first notification, `group_interval` bounds additions to an existing group, `repeat_interval` bounds repeated notifications, and receivers choose whether resolved events are sent. The production contract remains backend-neutral but fixes equivalent values and requires `repeatIntervalSeconds` to be a multiple of `groupIntervalSeconds`, matching Alertmanager's documented interval relationship. Primary references reviewed: `https://prometheus.io/docs/alerting/latest/configuration/` and `https://github.com/prometheus/alertmanager/blob/main/docs/configuration.md`.

OpenTelemetry guidance treats telemetry as a potential sensitive-data path and recommends data minimization and controls before collection/export. Notification identity therefore excludes Pod/instance churn and all SNI, IP, tenant, credential, certificate identity/fingerprint, connection ID, exception, message, and free-form inputs. Reference: `https://opentelemetry.io/docs/security/handling-sensitive-data/`.

The resulting repository contract fixes stable environment/workload identity, includes `alert_id` so the three operator security reasons remain distinct, requires cross-alert-engine-replica deduplication, preserves incident identity across engine and route failover, mandates initial firing and resolved delivery, and prohibits aggregate/reason inhibition. This is a local contract review, not evidence that a real Alertmanager or other backend, receiver, credentials, HA state, route failover, escalation policy, or target cluster has passed acceptance. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 305 notification-route security review（2026-09-03）

Prometheus Alertmanager exposes receiver HTTP client controls for authorization credentials, TLS configuration, redirect behavior, proxy selection, and request timeout. The repository contract uses those controls only as a portable reference and remains backend-neutral: a production adapter must pin an allowlisted receiver destination, validate TLS certificates, forbid insecure skip-verify, ambient proxy inheritance and cross-origin redirects, reference authentication secrets externally, and prove redaction. Primary references reviewed: `https://prometheus.io/docs/alerting/latest/configuration/` and `https://prometheus.io/docs/operating/security/`.

The route contract also treats ambiguous acknowledgement loss as potentially duplicated delivery: retries stay bounded and preserve the incident identity, while the receiver must tolerate a duplicate. Candidate configuration is validated offline and failed reload retains the last-known-good route. This repository evidence does not prove a deployed Alertmanager/backend, receiver implementation, PKI, egress policy, secret store, rotation, retry, or reload behavior. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 306 notification DNS and resolved-address security review（2026-09-03）

Round 306 reviewed Prometheus Alertmanager receiver configuration and source, the .NET `SocketsHttpHandler.ConnectCallback` transport seam, OWASP SSRF prevention guidance, RFC 6890 special-purpose address registries, Azure IMDS documentation, and Kubernetes NetworkPolicy semantics. The production gap was that scheme/host/port allowlisting and TLS validation do not prove which address the socket ultimately reached.

The repository contract now requires per-new-connection resolution through a reviewed resolver, complete IPv4/IPv6 answer-set allowlisting, whole-set rejection on any unapproved answer, exact validated-address dialing without a second resolution, connected-peer verification, and checked pooled connection reuse. It also forbids DNS rebinding, stale DNS, direct-IP and ambient-proxy fallback; preserves the reviewed hostname for SNI/Host/certificate validation; and repeats validation for redirects that open a new connection.

Primary references:
- https://github.com/prometheus/alertmanager/blob/main/docs/configuration.md
- https://prometheus.io/docs/alerting/latest/configuration/
- https://github.com/dotnet/runtime/blob/main/src/libraries/System.Net.Http/src/System/Net/Http/SocketsHttpHandler/SocketsHttpHandler.cs
- https://learn.microsoft.com/dotnet/api/system.net.http.socketshttphandler.connectcallback?view=net-10.0
- https://cheatsheetseries.owasp.org/cheatsheets/Server_Side_Request_Forgery_Prevention_Cheat_Sheet.html
- https://www.rfc-editor.org/rfc/rfc6890
- https://learn.microsoft.com/azure/virtual-machines/instance-metadata-service
- https://kubernetes.io/docs/concepts/services-networking/network-policies/

This remains a backend-neutral repository contract, not fabricated live runtime evidence. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 307 notification message authenticity and replay review（2026-09-04）

Round 305 constrained notification transport, credentials, payload fields, retries, and reload; Round 306 bound DNS answers to the connected peer. The remaining high-value boundary was message authenticity after a connection reached the reviewed receiver. TLS authenticates the channel endpoint, but repository policy did not prove that a receiver verified the exact HTTP method/authority/path/query/body, rejected a captured delivery, or distinguished a legitimate ambiguous retry from a conflicting reuse of the same delivery identity.

The reviewed profile uses RFC 9421 HTTP Message Signatures and RFC 9530 Content-Digest. It fixes HMAC-SHA-256, an application tag, key ID, exact covered components, bounded `created`/`expires`, a per-attempt nonce, constant-time comparison, and verification of exact body bytes before parsing. GitHub's webhook guidance provides a comparable production practice: use a high-entropy secret, HMAC-SHA-256 over the received payload, constant-time comparison, HTTPS, and a unique delivery identifier to detect replay. Prometheus Alertmanager remains the routing/timing reference, but a backend-specific adapter or reviewed egress gateway is required to satisfy this stricter signature profile.

Primary references:
- https://www.rfc-editor.org/rfc/rfc9421
- https://www.rfc-editor.org/rfc/rfc9530
- https://docs.github.com/en/webhooks/using-webhooks/validating-webhook-deliveries
- https://docs.github.com/en/webhooks/using-webhooks/best-practices-for-using-webhooks
- https://github.com/prometheus/alertmanager/blob/main/docs/configuration.md
- https://prometheus.io/docs/alerting/latest/configuration/

The retry model intentionally separates replay and idempotency. Every HTTP attempt uses a fresh signature nonce, while the opaque delivery ID remains stable for the logical notification. A same-ID/same-digest retry is acknowledged without reprocessing; same ID with a different digest is rejected. Replay cache retention covers signature age plus both skew margins, and idempotency retention exceeds the notification repeat interval. Missing verifier dependencies remain `not-healthy`.

This is a strict repository/local contract, not evidence that real Alertmanager adapters, gateways, secret stores, clocks, replay caches, idempotency stores, replicas, or notification receivers passed tamper/replay/failover acceptance. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 308 notification signing-key lifecycle review（2026-09-04）

Round 307 required RFC 9421 HMAC signatures but did not fully constrain how a key ID maps to an immutable secret version, how a normal rotation differs from compromise revocation, or what happens when key/revocation state cannot be trusted. Round 308 closes that gap with one active signer, at most one bounded retiring verifier, exact key-ID-to-secret-version binding, static algorithm mapping, rollback rejection, request-driven discovery prohibition, and separate fail-closed reload semantics.

RFC 9421 defines signature parameters such as `keyid`, `alg`, `created`, and `expires` but deliberately leaves key discovery and trust policy to applications. GitHub webhook guidance is a comparable deployed practice for high-entropy secrets, payload HMAC verification, constant-time comparison, HTTPS, unique delivery identity, replay awareness, and secret rotation. NIST SP 800-57 Part 1 Rev. 5 supplies general cryptoperiod, compromise, transition, and key-management principles. Kubernetes Secrets good practices emphasize least privilege, encryption at rest, short-lived access, external secret stores, and rotation. The Standard Webhooks project is an additional same-domain implementation reference for interoperable signed webhook messages.

Primary and same-domain references:
- https://www.rfc-editor.org/rfc/rfc9421
- https://docs.github.com/en/webhooks/using-webhooks/best-practices-for-using-webhooks
- https://docs.github.com/en/webhooks/using-webhooks/validating-webhook-deliveries
- https://csrc.nist.gov/pubs/sp/800/57/pt1/r5/final
- https://kubernetes.io/docs/concepts/security/secrets-good-practices/
- https://github.com/standard-webhooks/standard-webhooks

These sources do not directly prescribe this repository's exact 360-second overlap, two-key maximum, or revocation reload disposition. Those are the repository's fail-closed profile derived from the existing 300-second signature age, two 30-second skew margins, 360-second replay retention, single-signature ambiguity rule, and privileged-agent threat model. No live secret-store, signer, receiver, Kubernetes, alert backend, or revocation propagation was exercised by this review. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
### Round 309 notification signing-key custody and runtime exposure review（2026-09-04）

Round 308 constrained key identity, rotation, and revocation but did not prove who could fetch the HMAC secret or where plaintext key material could persist. Round 309 closes that repository-level gap with a strict `signingKeyCustodyPolicy`: external-store exact-version reads, statically bound workload identity, get-only authorization, denial of list/watch/enumeration and unrelated-secret access, and separation of signer, receiver, and transport-credential identities.

The contract forbids key material in environment variables, command lines, ConfigMaps, repositories, images, persistent caches, diagnostics, core/crash dumps, plaintext swap/pagefiles, backups, and exports outside the approved secret-store policy. Material may exist only in signer process memory for at most 300 seconds and becomes unusable after lease expiry, rotation, revocation, or shutdown. Audit metadata is restricted to key ID, exact version, operation, result, and bounded reason code.

The bounded last-known-good rule preserves Round 308 semantics: a non-revocation store read failure can use only an unexpired known-non-revoked lease while reporting not-healthy; revocation, identity, or authorization uncertainty stops signing. The repository cannot prove real cloud RBAC, workload federation, node dump/swap controls, or memory disposal. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 310 notification signing-key generation and strength review (2026-09-04)

Round 307 selected HMAC-SHA256, Round 308 bound immutable key versions and rotation/revocation, and Round 309 constrained custody and least-privilege runtime exposure. The remaining repository-level gap was key quality: an exact secret version can still contain a short, human-chosen, normalized, reused, or otherwise weak value. Round 310 adds `signingKeyStrengthPolicy` so algorithm, key generation, decoded length, storage encoding, independent version generation, purpose separation, provenance, and failure disposition are one closed contract.

The reviewed profile requires 256 independently generated random bits, represented as canonical padded RFC 4648 Base64 and decoding to exactly 32 bytes. This aligns the HMAC-SHA256 profile with the 256-bit key size specified for HMAC-SHA-256 in [RFC 4868](https://www.rfc-editor.org/rfc/rfc4868), uses the canonical encoding requirements and rejection considerations in [RFC 4648](https://www.rfc-editor.org/rfc/rfc4648), and keeps generated key strength/provenance explicit as required by the HMAC key-management analysis in [NIST SP 800-107 Rev. 1](https://csrc.nist.gov/pubs/sp/800/107/r1/final). These references do not replace environment-specific cryptographic-module validation or entropy-source health evidence.

The policy forbids human/dictionary material, arbitrary caller text, low-entropy/public-input derivation, derivation from the prior key, silent decoding repair, and reuse across versions, environments, tenants, purposes, or transport credentials. Evidence may identify the key/version, algorithm, decoded bit count, generator class, result, and bounded reason code, but not values, ciphertext, hashes, fingerprints, check values, or derived authenticators. Weak, reused, or unverifiable state is rejected and not healthy.

This is still repository/local evidence. A production acceptance must bind the deployed generator/DRBG or cryptographic module, secret-store write path, entropy-source and health state, protected generation/non-reuse registry, independent approval, exact secret version, strict decoder, signer health transition, receiver behavior, and injected failure/recovery evidence. NuGet direct/transitive vulnerability audit, existing fail-closed contracts, and the repository-pinned Replay tuple remain unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 311 notification signature-base canonicalization and intermediary review

Primary references:

- https://www.rfc-editor.org/rfc/rfc9421
- https://www.rfc-editor.org/rfc/rfc9651
- https://www.rfc-editor.org/rfc/rfc9530
- https://www.rfc-editor.org/rfc/rfc9110

The reviewed gap was not cryptographic primitive selection; that was already fixed. The gap was deterministic construction and verification of the RFC 9421 signature base across parser behavior and HTTP intermediaries. RFC 9421 defines the ordered covered-component lines plus a final `@signature-params` line, while Structured Fields parsing can otherwise normalize repeated dictionary keys or parameters. The repository profile therefore rejects raw duplicates before normalization, fixes one dictionary label and exact member types, closes component and parameter order, and treats unresolved or ambiguous input as unhealthy rejection.

The same boundary prevents a proxy or gateway from silently rewriting signed authority/path/query/header material. The signer runs after final route and header materialization. A rewriting intermediary must verify and re-sign with a distinct key identity, so the receiver never treats a transformed request as if the original signer authenticated those transformed bytes. This is a repository/local contract only; live gateway and receiver acceptance remains pending.

## Round 312 notification Content-Digest and bounded-body review

RFC 9530 defines `Content-Digest` as a Structured Fields dictionary over representation data, while RFC 9651 defines dictionary and byte-sequence parsing. The local strict profile admits exactly one parameter-free `sha-256` member with canonical serialization and 32 decoded bytes, rejects raw duplicate keys/parameters before parser normalization, and consumes the whole field value.

To remove intermediary and decoder ambiguity, the profile requires one header occurrence, forbids trailer `Content-Digest` and `Content-Encoding`, and hashes exact representation data after transfer-coding removal and before any content decoding. The 65536-byte limit applies to known, chunked, and unknown lengths through bounded streaming or buffering. The HTTP Working Group examples are useful interoperability references, but whole-body example buffering is not production evidence; live receiver memory-pressure and fault acceptance remain pending.

## Round 313 notification JSON/media-type/envelope review（2026-09-04）

RFC 8259 requires interoperable JSON exchange to use UTF-8, forbids a network BOM, excludes NaN/Infinity and non-grammar number forms, warns that duplicate object names produce unpredictable cross-parser behavior, and permits implementation limits on size, depth, numbers, and strings. RFC 9110 defines Content-Type as a singleton representation metadata field and warns that content sniffing can create security risk. Primary references reviewed: `https://www.rfc-editor.org/rfc/rfc8259.html` and `https://datatracker.ietf.org/doc/html/rfc9110#section-8.3`.

The Prometheus Alertmanager webhook implementation embeds template data and adds `version`, `groupKey`, and `truncatedAlerts`; its documented body also contains nested group/common labels, annotations, and an alerts array. Therefore the native Alertmanager webhook is not the receiver schema already fixed by this repository's 11-field sensitive-data-minimized allowlist. Primary references reviewed: `https://github.com/prometheus/alertmanager/blob/main/notify/webhook/webhook.go` and `https://prometheus.io/docs/alerting/latest/configuration/#webhook_config`.

Round 313 makes that trust boundary explicit: a reviewed adapter or egress gateway validates native Alertmanager input, projects it into `coding-agent-notification-envelope-json/v1`, and only then digests and signs the exact bytes. The receiver rejects direct native payloads and applies strict Content-Type, UTF-8, JSON grammar, duplicate-name, schema, and resource validation after authenticity succeeds but before acknowledgement, processing, or replay/idempotency mutation. Repository fixtures do not prove a deployed adapter, parser, ingress chain, bounded allocator, or live fault response. Replay tuple remains unchanged; `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Restricted-workspace materialization alerting reference review（2026-09-04）

Round 320 adds `deploy/observability/restricted-workspace-materialization-alert-policy.json` and a fail-closed repository validator. The design is aligned with the OpenTelemetry Metrics SDK requirement that aggregation configuration and explicit histogram boundaries are part of the metric stream contract, while alert delivery remains a separate backend concern. Reference: `https://opentelemetry.io/docs/specs/otel/metrics/sdk/`.

The local contract therefore freezes instrument identity, cumulative temporality, allowed dimensions, valid outcome/reason tuples, and every advised boundary, then requires missing-data correlation with pipeline self-observability and an independent notification route. It does not claim that a real collector, Prometheus-compatible backend, managed metrics service, or notification system preserves those semantics until live evidence is retained. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## 2026-09-04 Round 321: Restricted-workspace materialization live acceptance evidence contract

Round 320 froze a backend-neutral materialization alert policy but deliberately did not prove Collector mapping, backend rule execution, missing-data behavior, or notification delivery. Round 321 adds `restricted-workspace-materialization-live-evidence.json` as a strict external artifact contract with byte-exact sidecar, independent external expectations, immutable policy/configuration/rule/route bindings, exact five-family mapping receipts, seven synthetic scenarios, low-sensitivity custody, and independent approval.

The design follows the OpenTelemetry Collector distinction between internal telemetry and downstream delivery, and Prometheus guidance that alert rules require explicit rule testing; repository mutation tests remain synthetic and are not substituted for the real collector/backend path. Primary references: `https://opentelemetry.io/docs/collector/internal-telemetry/`, `https://opentelemetry.io/docs/collector/resiliency/`, and `https://prometheus.io/docs/prometheus/latest/configuration/unit_testing_rules/`.

The validator rejects duplicate JSON members, source-policy drift, unbound target identity, missing external expectations, altered units/temporality/attributes/buckets, missing or duplicate backend mappings, incomplete synthetic alerts, healthy-by-silence claims, alert-route self-dependence, authoritative workspace mutation, self-approval, repository fixtures, symlinks, extra files, sidecar mismatch, and sensitive material. It validates a contract and, when separately supplied, a bounded evidence artifact; it does not itself operate GitHub, Azure, Kubernetes, SQL, OIDC, Sigstore, GHCR, Collector, backend, or notification infrastructure. repository/local contract passed; live production acceptance pending.

## Restricted-workspace materialization live-evidence attestation provenance (Round 322)

Live materialization evidence is no longer accepted from a JSON file plus a local SHA-256 sidecar alone. The repository contract in `deploy/observability/restricted-workspace-materialization-live-attestation-policy.json` pins GitHub CLI 2.97.0 and its Linux AMD64 binary digest, requires a local Sigstore bundle, and binds the evidence subject digest to the expected repository, signer workflow, signer/source commit, source ref, predicate type, GitHub OIDC issuer, GitHub-hosted runner, and verified timestamp. The protected signer is `.github/workflows/attest-restricted-workspace-materialization-live-evidence.yml`; its only OIDC/attestation-writing job is bound to the `production-restricted-workspace-materialization-live-evidence` environment and immutable action commits.

Repository mode validates only this fail-closed contract. Live mode must supply exactly the evidence JSON, its exact-byte SHA-256 sidecar, and `restricted-workspace-materialization-live-evidence.attestation-bundle.json`; it executes the root-owned mode-0755 `/usr/local/bin/gh` through a checked file descriptor and rejects missing bundles, verifier drift, self-hosted provenance, identity/ref/digest drift, ambiguous results, malformed output, missing verified timestamps, warnings, or timeouts. Workflow-controlled predicate fields are not treated as independent identity evidence. The attested GitHub artifact is staging only and must be copied to approved immutable external retention for at least 365 days.

`productionAccepted=false`; repository/local contract passed; live production acceptance pending.

## 2026-09-04 Round 326: metadata-bound destructive GitHub artifact cleanup

The GitHub REST Actions Artifacts API exposes a single-artifact metadata resource and a separate delete operation for the same immutable artifact ID. GitHub also documents that deleting artifacts requires repository Actions write permission. The prior local workflow correctly isolated that permission but accepted any positive decimal job output before DELETE; a poisoned output could therefore target another artifact in the same repository. Official references: `https://docs.github.com/en/rest/actions/artifacts#get-an-artifact`, `https://docs.github.com/en/rest/actions/artifacts#delete-an-artifact`, and `https://docs.github.com/en/actions/security-for-github-actions/security-guides/automatic-token-authentication`.

Round 326 keeps the two destructive jobs checkout-free and grants only `actions: write`, but changes authorization from numeric shape alone to exact service metadata identity. Before DELETE, isolated Python disables proxy inheritance and TLS trust overrides, rejects redirects, bounds the JSON response, rejects duplicate members, and requires exact artifact ID/name/digest/API URLs, live state, size, workflow run, head SHA, repository ID, and head repository ID. The same immutable endpoint is then deleted; no broad list/name/pattern selector is used. A repository-wide validator freezes both complete job byte sequences by SHA-256 and rejects any additional Actions write permission or DELETE path. This is a local contract and does not prove GitHub service behavior, organization authorization, retention enforcement, deletion audit delivery, or legal-hold policy; **repository/local contract passed; live production acceptance pending**.
## Round 327 required CodeQL SAST reference review（2026-09-04）

The repository previously had dependency, workflow, image, and release supply-chain gates but no mandatory source-code SAST job. Round 327 adds a dedicated C# CodeQL job to `production-ci.yml` and makes the repository-wide aggregate required check depend on its strict `success` result. The job uses least privilege (`actions: read`, `contents: read`, `security-events: write`), immutable checkout/setup-dotnet/CodeQL action commits, manual C# compilation, `security-extended`, a fresh run/attempt/job-scoped NuGet cache, locked restore, and a no-restore build. Autobuild and error suppression are rejected.

The reviewed `github/codeql-action` v4.37.9 annotated tag peels to `cdf488f595d80d6e07e03d4674febd5ab45fa938`; on 2026-09-04 the same commit was the `releases/v4` head and v4.37.9 was the highest published v4 tag returned by `git ls-remote`. Primary references: `https://github.com/github/codeql-action/releases/tag/v4.37.9`, `https://docs.github.com/en/code-security/code-scanning/creating-an-advanced-setup-for-code-scanning`, `https://docs.github.com/en/code-security/code-scanning/creating-an-advanced-setup-for-code-scanning/codeql-code-scanning-for-compiled-languages`, and `https://docs.github.com/en/code-security/code-scanning/managing-code-scanning-alerts/about-code-scanning-alerts`.

The validator and mutation suite prove only repository structure and fail-closed drift detection. They do not prove that GitHub Advanced Security/Code Security is licensed and enabled, the query database is successfully produced on a hosted runner, SARIF reaches the service and is visible in the Security UI, required-check policy cannot be bypassed, fork/token policy behaves as intended, or alerts are triaged and retained. Those live GitHub controls remain independent acceptance evidence: `productionAccepted=false`; `repository/local contract passed; live production acceptance pending`.

## 2026-09-04 Round 330 reference delta: CodeQL Bash startup boundary

GitHub Actions permits a job-level custom shell template under `jobs.<job_id>.defaults.run.shell`; Bash itself can source non-interactive startup content through `BASH_ENV`, while POSIX-mode shells can consult `ENV`. The CodeQL high-permission job therefore now pins `/usr/bin/bash --noprofile --norc -euo pipefail {0}`, clears both variables, and rejects step-level overrides through an exact-byte validator plus mutation coverage. This is defense in depth around repository-controlled commands and does not expand the CodeQL token permissions. Primary references: `https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-syntax#jobsjob_iddefaultsrun`, `https://docs.github.com/en/code-security/how-tos/find-and-fix-code-vulnerabilities/configure-code-scanning/configuring-advanced-setup-for-code-scanning`, and `https://www.gnu.org/software/bash/manual/html_node/Bash-Startup-Files.html`.

The repository contract does not establish the behavior of the live hosted-runner image, GitHub Advanced Security entitlement, SARIF service processing, branch/ruleset enforcement, or operational alert response. Replay tuple is unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 331 reference application: privileged attestation shell startup

Applied the GitHub Actions job-default shell boundary and GNU Bash non-interactive startup model to the restricted-workspace live-evidence signer: the OIDC/attestation-writing job uses `/usr/bin/bash --noprofile --norc -euo pipefail {0}`, clears `BASH_ENV` and `ENV`, and forbids step-local shell overrides. The signed policy digest and mutation suite make drift fail closed rather than relying on reviewer convention. This is repository evidence only; protected-environment, OIDC, Sigstore/GitHub attestation, artifact custody, and external-retention acceptance remain live obligations. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## 2026-09-04 Round 332: high-permission artifact-attestation Bash startup boundary

The two `production-ci.yml` jobs that mint OIDC identities and publish the Event archive restore and LLM token-reservation recovery attestations now use one exact job-level shell: `/usr/bin/bash --noprofile --norc -euo pipefail {0}`. Both clear `BASH_ENV` and `ENV`, and all eight former step-level `shell: bash` declarations are removed so no individual run step can re-enable profile or environment startup-file loading. The attestation CLI validator enforces the exact boundary before its reviewed full-job SHA-256 check, while mutation tests cover missing or weakened shell policy, missing or polluted startup variables, duplicate defaults/environment mappings, and step-level overrides. The C# workflow contract mirrors the same invariant. Replay tuple is unchanged. Live GitHub OIDC, environment protection, artifact custody, and attestation verification remain external acceptance work. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## 2026-09-04 Round 333: production validation artifact-producer Bash startup boundary

The `test-build-scan` job is the reviewed producer of build, test, SBOM, Kubernetes, Docker-acceptance, Event archive restore, and LLM token reservation recovery evidence consumed by later upload and attestation jobs. Its repository-controlled `run:` steps now inherit the exact job default `/usr/bin/bash --noprofile --norc -euo pipefail {0}`. Job-level `BASH_ENV` and `ENV` are fixed to empty strings, and all former step-level `shell: bash` overrides are forbidden. This prevents ambient Bash/POSIX startup files from changing validation commands or staged artifact bytes before provenance publication.

A dedicated canonical-byte validator, mutation suite, GitHub Actions lint integration, release-gate integration, NuGet boundary compatibility check, and .NET mirror reject shell weakening, startup-variable reintroduction, step overrides, runner/permission/timeout drift, integration bypass, malformed workflow bytes, and symlink substitution. Primary references: GitHub Actions workflow syntax for `jobs.<job_id>.defaults.run` and the GNU Bash non-interactive startup-file behavior for `BASH_ENV`. Repository evidence does not prove the GitHub-hosted runner image, service containers, artifact service, OIDC issuer, protected environment, or attestation backend. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## 2026-09-04 Round 334: release workflow Bash startup trust boundary

The five production release jobs in `.github/workflows/release-image.yml` now share one explicit execution boundary: `/usr/bin/bash --noprofile --norc -euo pipefail {0}` at `defaults.run.shell`, with job-level `BASH_ENV` and `ENV` fixed to empty strings. Step-level shell overrides and `continue-on-error` are rejected. This covers the quality gate, candidate publication, pushed-sandbox runtime gate, keyless signing/attestation, and immutable tag promotion, so ambient Bash or POSIX startup files cannot silently alter repository-controlled release commands.

`validate_release_workflow_shell_contract.py` binds the exact five jobs, runner, timeout, shell, startup variables, reviewed run-step counts, and fail-closed integration into both GitHub Actions lint and the release production Gate. Its mutation suite and the C# workflow mirror reject missing or duplicated jobs, weakened startup controls, noncanonical bytes, symlinks, and integration drift. This follows the GitHub Actions `jobs.<job_id>.defaults.run` contract and Bash non-interactive startup-file behavior; it does not prove protected-tag policy, runner-image integrity, GHCR authorization/custody, OIDC token issuance, Sigstore transparency, or live digest promotion. Replay tuple is unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 335 reference application: restart-safe workspace tree deletion

Microsoft documents `Directory.Delete` as a namespace operation with platform-specific failure modes and exposes streaming `Directory.EnumerateFileSystemEntries` for controlled traversal. The dotnet/runtime Windows deletion report demonstrates that directory removal can be observably delayed after an API call returns. Applied production rule: an Agent cleanup operation must not equate "delete call returned" with durable completion. The implementation therefore uses explicit directory frames rather than managed recursion, preserves the no-reparse traversal boundary, and requires a bounded monotonic postcondition proving root absence before custody settlement. Indeterminate probes fail closed into the existing durable retry/exhaustion state machine.

This repository evidence covers algorithm, cancellation, resource release, timeout, retry handoff, and documentation contracts. It does not prove behavior of the target Windows filesystem, CSI/NFS/cloud volume driver, antivirus/EDR, container runtime, or Pod lifecycle. Those require live fault injection with open-handle contention, delayed namespace removal, worker restart, lease handoff, and multi-replica reaping. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 336 reference application: restricted-copy cleanup settlement boundary

Round 335 established a reusable filesystem rule: a successful delete call is not durable evidence that a workspace namespace is absent. Round 336 applies that rule to `WorkspaceManager` instead of leaving restricted-copy cleanup on `Directory.Delete(..., recursive: true)`. Durable cleanup, legacy release, and incomplete legacy materialization cleanup now share the explicit-frame, no-reparse-traversal deletion path and its bounded monotonic absence proof. This removes a split-brain contract in which developer-session custody required a postcondition while the primary restricted-copy workspace checkpoint could settle immediately after a recursive API returned.

For checkpoint-managed workspaces, any deletion exception or cancellation occurs before `CompleteCleanupAsync`; the frozen delete intent remains `CleanupPending` and can be resumed only under the existing lease/fencing checks. Tests inject an absence-proof failure and cancellation at the tree-deletion boundary, prove physical state and custody remain unsettled, and then prove a valid retry completes. Microsoft API documentation and dotnet/runtime issue 29973 remain the primary implementation references. Repository evidence does not establish target storage-driver, kernel, antivirus/EDR, container-runtime, or multi-replica behavior. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 337 reference application: fail-closed verified-tool archive cleanup（2026-09-05）

Python 官方 `shutil.rmtree` 合同明确区分默认异常传播与 `ignore_errors=True` 的错误忽略语义，并提供 `onexc` 给调用方处理清理失败；`os.lstat` 可检查路径本身（包括 symlink），且允许调用方只把精确 `FileNotFoundError` 解释为缺失，其他探测错误继续 fail closed。GitHub Actions runner 的官方 `IOUtil.DeleteDirectory` 默认传播内容删除错误，只在调用方显式选择 continue-on-content-delete-error 时聚合后继续；其 ToolCache 还使用临时目录并在复制完成后发布 `.complete` marker。这里采用更窄且可验证的失败路径：归档校验/解包错误发生后，必须删除新建 destination 并验证根路径缺失，不能依赖“删除 API 已返回”或忽略错误来结算安全状态。

实现保留原始 extraction error，并在 cleanup 报错、namespace probe 不可判定或根缺失后置条件失败时抛出包含双重因果的 `ArchiveCleanupError`。并发方已移除根目录时，只有重新探测确认精确缺失才接受顶层 `FileNotFoundError`；否则异常继续传播。测试证明损坏归档正常清理后可重试、删除权限失败保持 destination 与非零结果、空操作删除被后置条件拒绝、不可判定 probe 保持失败、并发根消失不遮蔽原始归档错误。所有直接 extractor digest consumer 及 Trivy installer/validator 的级联 digest 都同步固定。

Primary references:

- https://docs.python.org/3/library/shutil.html#shutil.rmtree
- https://docs.python.org/3/library/os.html#os.lstat
- https://github.com/actions/runner/blob/main/src/Runner.Sdk/Util/IOUtil.cs
- https://github.com/actions/runner/blob/main/src/Runner.Sdk/Util/ToolUtil.cs

仓库证据不证明 GitHub-hosted runner、目标 Linux/Windows 文件系统、EDR/antivirus、容器卷或真实并发故障下的删除时序，也不证明 protected environment、OIDC、Sigstore、GHCR 或发布权限。Replay tuple byte-for-byte 不变。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**。

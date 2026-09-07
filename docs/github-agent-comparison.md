# GitHub agent comparison

Kubernetes 容量基线现在包含 API-only `autoscaling/v2` HPA（2–8、CPU 65%、受限扩容、600 秒缩容稳定窗口），同时通过移除 API Deployment 静态 replicas 所有权避免 GitOps/HPA 争用。Worker 仍单副本并禁止 HPA，直到 cleanup custody 与 RWOP 约束被重新设计并完成现场验收。

# GitHub Coding Agent 对比与优化记录

> 调研快照：2026-08-17；2026-08-18 复核并补充 detached verification evidence、custody receipt、release supply-chain gate、Git worktree creation crash recovery、Developer physical-session cleanup custody、logical-session terminal lifecycle、Developer round step journal 与 immutable Completed patch result；2026-08-21 继续复核 Ubuntu Snapshot、BuildKit reproducibility、生产 Shell lint 供应链、Codex/OpenHands/Kubernetes 的显式权限与 runtime isolation 边界，以及 Temporal Worker Versioning、LangGraph durable execution、OpenHands runtime、AutoGen runtime 对版本路由/checkpoint/隔离边界的启示，并落地四阶段 writer-artifact provenance、结构化 compatibility evaluator 与 deployment admission；2026-08-22 复核 Temporal deployment/version routing、Kubernetes Secret/ConfigMap `subPath` 更新限制、Pod/ContainerStatus 身份边界与 SPIFFE workload identity，并落地 signed deployment-route mount/claim isolation；同日继续复核 Kubernetes termination hook 与 Temporal .NET Worker graceful shutdown 语义，修复 Worker 被动 preStop 延迟和宿主配置实例分裂；随后复核 .NET Host `ApplicationStopping`/`StopAsync` 顺序、Hangfire/Temporal 的有界停止模式，并落地 signal-anchored 唯一 shutdown coordinator、hard finalization deadline 与 Dispose 竞态回归；同日复核 Kubernetes client-go leader election 与 etcd concurrency ownership 语义，补齐 Developer cleanup 的 unique claim incarnation、heartbeat、fenced settling 与 crash recovery。随后继续复核 client-go workqueue 的 dirty/processing 重排队语义，补齐 pending custody 的有界 round-robin 与跨重启公平游标。同轮继续收紧 readiness 的大 backlog 扫描上界与截断 fail-closed 语义；随后依据 kind/Kubernetes 官方发布与 admission 语义，落地 checksum/digest-pinned 的真实 API Server server-side admission Gate；随后复核 OpenAI Codex 的受控 shell environment 构造与 `env_clear()` 启动路径，关闭 hardened Git 继承 Worker 注入环境的缺口；2026-08-24 继续复核 GitHub Artifact v7、OpenHands run history/runtime 与 SWE-agent/SWE-ReX deployment/trajectory 边界，落地 manifest 与 kind cluster admission 两套独立 attempt-bound terminal evidence custody；2026-08-25 继续复核 Litestream、restic、WAL-G、pgBackRest 的恢复目标/验证/显式危险模式，以及 Codex、OpenHands、SWE-agent 的高权限执行隔离，落地独立 Event Archive Restore、marker-bound 空 SQL 目标、三遍读取、semantic readback 与 HMAC restore evidence；随后复核 Codex exec/sandbox policy、OpenHands/SWE-ReX runtime 分离、in-toto/Sigstore/SLSA/GitHub attestation 的 subject/predicate/issuer identity 边界，先落地 strict runtime-policy expectation；同日继续对照 OpenHands、SWE-agent、open-swe、Sigstore policy-controller、in-toto Statement、DSSE、Step Security harden-runner 与 SLSA GitHub Generator，落地 pinned organizational-key-signed runtime observation、trust-bundle digest pin、revocation/expiry、sequence anti-rollback，以及 prepared receipt v3 / evidence-check v4。2026-08-26继续复核OpenAI Codex Windows sandbox入口、Docker mTLS证书目录保护与.NET protected DACL API，落地Windows Docker TLS snapshot ACL/owner/layout/content漂移防护；同日继续复核Kubernetes readiness、OpenHands Helm health probe与ASP.NET Core health-check聚合边界，落地Worker-only的Developer receipt签名能力readiness；随后把同一 capability evaluator 接入 Worker pre-claim admission，直接阻断 signer 不可用或进入七天预警窗口后的新 run/decision claim；继续审计 active execution 中途失去 signer 的 TOCTOU 窗口，落地 authenticated receipt fail-closed、同一 RunAttempt 的 30 秒 delayed fenced recovery，以及 verified command 不重放合同；随后对照 AWS/Azure/GCP 官方 KMS SDK 的异步取消入口，增加 external signer 的 cancellation-aware 签名合同和 typed transient provider failure 边界。只引用官方 GitHub 仓库或官方文档。

> 当前实现边界：Host environment descriptor 为 `command-execution-environment/host/v5`，绑定 `ClearInheritedEnvironment`、working-directory identity、command settlement policy，以及 logical executable name、canonical path/content SHA-256 与 byte length；Host v3/v4 仅为 terminal historical/read-only，active v3/v4 replay fail closed。`git-hardened/v1` 的 exact reviewed dictionary 是完整子进程环境，普通进程和 Git custody guard 都先清空 Worker 继承环境。Docker environment descriptor 为 `command-execution-environment/docker/v11`，lifecycle contract 为 `command-execution/docker/v5`，capture schema 为 `codingagent-command-capture/v1`。Docker v11 还绑定 explicit-mTLS client profile mode、Docker executable logical name、canonical path SHA-256、content SHA-256 与 byte length，endpoint、CA/client-cert/client-key 路径和固定 CLI config directory 的 SHA-256，以及 TLS/clear-environment flags；每次 Docker CLI 调用使用显式全局参数与空进程环境。Docker executable identity 验证 logical name、canonical path SHA-256、content SHA-256 与 byte length，但不证明 publisher/signature/supply-chain provenance；endpoint/certificate/config path digest 只绑定配置值或路径，不证明证书内容、client certificate SAN、CA provenance 或远端 daemon certificate provenance，也不对 client private-key 内容做摘要；`DockerExpectedDaemonId` 不是 mTLS peer identity。fixed dotnet command 使用 deterministic container/cache/result volume、root-owned bounded atomic artifact 和 strict mount/environment/network/container identity；Exited/dead 仅凭 verified manifest/stdout/stderr 恢复 logical result，capture supervisor failure 进入人工恢复。Docker daemon logs 永远只是有界运维诊断，不是 authoritative receipt。API/Worker application image 与 sandbox image 必须独立构建、扫描、签名、digest pin，并对 exact pushed sandbox digest 运行真实 acceptance。process/command current schema `8` execution envelope、独立签名 schema-2 target-environment admission、target schema `6`/`command-target-environment/v6` executable/client-profile binding、exact target-writer tool artifact identity、in-process Developer tool-session identity 与 deployment-level signed route 已落地；Docker v7 + durable schema `4` + target v2、Docker v8 + durable schema `5` + target v3 以及 schema `1`–`3` 只保留为 terminal historical/read-only，历史 route 双 `NULL` 保持 unknown/no-backfill。API 创建 Job 时冻结 signed attestation raw bytes digest，Worker 重算本地 target 并只领取 exact route 相同的 Job；Host executable 或 Docker client-profile tuple 漂移在 claim 前 fail closed。这不等于具体 Kubernetes workload/Pod/container instance identity。remote MCP/authenticated provider server/session identity、具体 Pod/container lifecycle/capture runtime evidence、远端 daemon certificate provenance 与独立 durable anti-rollback 仍未闭环。仓库已增加 GitHub Linux runner 上的一次性 kind API Server admission Gate，但当前 Windows 环境没有 Docker CLI/daemon 或可用 WSL distribution，虽然 checksum-pinned ShellCheck 已通过 Git Bash，kind Gate 仍未实际执行；它也不替代目标生产集群、真实 Docker 工作负载、GHCR/OIDC、CNI/CSI/Ingress、rollout 或故障注入验收。代码/合同测试、离线 lint 或 skipped 结果不能计为这些生产验收。命令参数 `256/4,096/16,384/17,151`、每流读取 retained cap × `8`、Prompt `32/32/64,000,000` weighted FIFO envelope，以及 SQL Conversation UTF-8 `2M/8M/32M` 默认、`8M/32M/64M` 硬上限均按当前代码约束理解。

## 2026-08-22 官方同类 Agent 生产实践复核

> 访问日期：2026-08-22。下表与逐项结论只采用项目主仓库和官方文档；没有把 README 定位、概念图、示例代码、实验性组件或第三方运行时能力自动升级为本项目可依赖的生产保证。本节是针对 durable execution、身份、隔离、审批、可观测、恢复和部署准入的严格证据快照；若与下方旧“扩展对比矩阵”的宽泛描述冲突，以本节的限制性结论为准。

### 本轮新增：hardened 子进程环境从“覆盖变量”升级为“完整环境”

- OpenAI Codex 官方 [`spawn.rs`](https://github.com/openai/codex/blob/main/codex-rs/core/src/spawn.rs) 在准备好受控环境字典后显式调用 `env_clear()`，再通过 `envs(...)` 应用字典；其 [`shell_environment.rs`](https://github.com/openai/codex/blob/main/codex-rs/protocol/src/shell_environment.rs) 还把 `inherit=all|core|none`、默认 secret/token/key 排除、custom exclude/include-only 与不可继承 launch-context 变量作为独立策略处理。
- 本项目不直接照搬 Codex 的通用 shell policy，而是对 `git-hardened/v1` 采用更窄的 exact profile：`ShellCommand.ClearInheritedEnvironment=true` 与 exact reviewed dictionary 必须同时成立，`none` profile 则必须二者都为空/false；任意联合状态漂移由 capability gate fail closed。
- `ProcessRunner` 与长驻 Git custody guard 共用 `ProcessEnvironmentPolicy`，先清空继承环境，再应用 reviewed entries；因此 `LD_PRELOAD`、`DYLD_*`、`GIT_ASKPASS`、`SSH_ASKPASS`、`GIT_SSH_COMMAND` 和未审核 `GIT_*` 不会再从 Worker 注入 hardened Git 子进程。
- 该执行语义进入 durable command semantic input 与 Host descriptor `command-execution-environment/host/v5`。SQL trusted CHECK 同时接受 host/v3/v4/v5 仅是为了保留 terminal history；`IsCurrent`只接受 v5，active v3/v4不能由当前 Worker接管。该改动仍不是通用 Host sandbox，也不证明 Docker/Kubernetes runtime isolation 已验收。

### 本轮新增：Host executable identity 与 PATH/cwd 劫持边界

- .NET runtime 的 [`ProcessUtils.Unix.cs`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/ProcessUtils.Unix.cs) 与 [`ProcessUtils.cs`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/ProcessUtils.cs) 将“传入路径”和“按平台搜索 executable”作为不同分支；因此仅清空子进程 environment 并不能约束父 Worker 在 `Process.Start` 前如何把 basename 解析成具体文件。
- OpenAI Codex [`spawn.rs`](https://github.com/openai/codex/blob/main/codex-rs/core/src/spawn.rs) 的 `env_clear()` 解决的是 child environment inheritance；Azure Pipelines Agent [`WhichUtil.cs`](https://github.com/microsoft/azure-pipelines-agent/blob/master/src/Agent.Sdk/Util/WhichUtil.cs) 展示了先解析工具路径再启动的独立边界。两类措施不能互相替代：环境字典可信不代表 executable identity 可信。
- 本项目新增共享 `IHostExecutableIdentityProvider`：Production 明确配置 `git=/usr/bin/git`；本地开发 fallback 只检查 absolute `PATH` entry并在首次解析后冻结，不搜索 command cwd、不接受 relative/empty PATH entry。Host backend 不再把 `git` basename交给 `Process.Start`，而只 dispatch 已验证的 canonical absolute path。
- identity 使用 no-follow 句柄读取并双次计算 SHA-256，绑定 logical name、path digest、content digest与 length；startup readiness、durable host/v5 fingerprint和实际 dispatch共用同一缓存 provider。内容、路径或长度漂移全部 fail closed，durable descriptor与错误不保存/输出原始绝对路径。
- 该双读验证仍无法单独消除“最后一次 hash完成到操作系统创建进程”之间的全部 TOCTOU。正式生产仍必须使用 digest-pinned application image、read-only rootfs、non-root Worker、root-owned且不可写的 `/usr/bin/git`，并把应用镜像签名/扫描和目标节点 runtime admission 作为剩余竞态边界；可写二进制目录下的通过测试不能计为生产验收。

### 本轮新增：真实 Kubernetes API Server admission Gate

- kind 官方 `v0.32.0` release 提供 Kubernetes `v1.36.1` node image 及 immutable digest；本项目同时固定 kind Linux binary SHA-256、kubectl `v1.36.1` binary SHA-256 和 `kindest/node:v1.36.1` digest，拒绝把 mutable tag 或 runner 预装版本当成工具链身份：[kubernetes-sigs/kind v0.32.0](https://github.com/kubernetes-sigs/kind/releases/tag/v0.32.0)。
- Kubernetes 官方 Pod Security Admission 由 Namespace labels 决定 enforce/audit/warn profile 与 version。为避免“Namespace 与 workload 同时 dry-run”导致标签尚未成为集群状态，本 Gate 先真实 apply `namespace.yaml`，读取并 exact 验证六个 `restricted:v1.36` label，再提交 Deployment/Job server-side dry-run：[Pod Security Admission](https://kubernetes.io/docs/concepts/security/pod-security-admission/)。
- server-side apply/dry-run 让请求经过真实 API Server 的 defaulting、validation 与 admission 链；因此它比仅 Kubeconform/KubeLinter 更接近发布边界，但单节点 kind 仍不证明 production webhook、CNI、CSI/RWX、Ingress、Secret Store、镜像拉取、调度或 Pod 生命周期：[Server-Side Apply](https://kubernetes.io/docs/reference/using-api/server-side-apply/)。
- `production-ci.yml` 与 `release-image.yml` 均强制“ShellCheck → 静态 manifest Gate → kind cluster admission Gate”的唯一顺序，并上传独立 evidence。Python production contract 与 mutation tests拒绝 checksum/digest 漂移、client dry-run、`--validate=false`、Namespace 顺序倒置、workflow 遗漏、ShellCheck 漏检和 evidence 未上传。

这项改进解决的是“仓库清单能否被固定版本真实 API Server 与 Pod Security admission 接受”，不是“Agent 已可在任意生产集群安全运行”。目标集群验收、真实镜像启动、workload identity、runtime receipt、网络/存储故障和多节点驱逐仍是后续 P0/P1 工作。


### 本轮新增：声明式命令 capability 与 reviewed environment profile

本轮重新核对了三个官方主仓库的当前安全原语，并只借鉴可验证的模式：

- OpenAI Codex 在 commit [`343074d`](https://github.com/openai/codex/tree/343074d4207d572809bd8cea15f4be1d09d98e0b) 的 protocol 中将 sandbox policy 与 approval policy 分开表示；sandbox 至少区分 `readOnly`、`workspaceWrite`、`externalSandbox` 与 `dangerFullAccess`，approval 至少区分 `untrusted`、`on-request`、granular 与 `never`。本项目借鉴“隔离边界与审批决策是正交输入”，没有把 Codex 的本地 policy 外推为分布式 lease、durable receipt 或容器供应链保证。
- OpenHands software-agent-sdk 在 commit [`611629e`](https://github.com/OpenHands/software-agent-sdk/tree/611629e6999ad398dc49c761721eefe18d5e6bd9) 将 action security risk、confirmation policy 与 workspace/runtime 分层；analyzer 异常默认把 action 评为 `HIGH`，而不是放行。本项目借鉴“分析失败升级风险/fail closed”，但未引入基于 LLM 的安全分析作为硬授权边界。
- Gemini CLI 在 commit [`5411f11`](https://github.com/google-gemini/gemini-cli/tree/5411f113cafae26161b4969b0237b8e1e024e2c2) 的 policy engine 中使用 `allow/deny/ask_user`、规则优先级和 non-interactive `ask_user -> deny`；安全 checker 异常也返回 deny。本项目借鉴显式 precedence、headless fail closed 与 future MCP FQN/capability identity，而没有照搬可由 workspace 文件任意扩展的客户端策略层。

本项目已落地的生产命令合同：

- `CommandCapabilities` 成为 runtime authorization source，`AllowedExecutables` 只保留 coarse kill switch；两层必须同时允许；
- Production Worker exact pin `dotnet/git`，trusted root exact pin `/workspace`；Kubernetes Python contract 拒绝新增 executable/capability、verb、environment profile、isolation 或 containment drift；
- `dotnet` 必须由 isolated backend 执行；`git` 仍由 Host 执行，但 working directory/path argument 必须被 trusted workspace containment 接受；
- `git-hardened/v1` 固定完整环境字典、exact profile tree、空 HOME/hooks/config/attributes、私有 canonical index/index-lock 与 commit identity；Unix exact `0700/0600`、Windows profile owner/protected DACL、选中 index 的 handle-based owner/DACL、regular/non-reparse 形状与额外目录项均 fail closed，同时允许其他 canonical index 的并发原子 turnover。正常进程退出只在重验通过后 best-effort 非递归清理；当前版本使用私有 `coding-agent-v3/git-environment` namespace，启动 reaper 以 PID+start-time 绑定进程 incarnation，最多扫描 256 个 canonical root，只删除权限和结构 exact-safe 的明确 stale 完整/partial tree，并对 concurrent reaper sharing race 有界重试；unknown/drift/malformed/type/reparse/limit/ambiguous I/O 均保留并拒绝启动；
- Windows candidate/root 跨 volume containment 已 fail closed。

边界必须保持克制：dangerous argument prefix 不是完整 parser/sandbox；Host Git 仍未隔离，profile 校验与 Git 打开之间仍存在 TOCTOU；崩溃残留只由下一次同身份 Worker 启动时的 fail-closed reaper 处理，不是持续 custody 服务，真实 SIGKILL、节点断电、temp volume 丢失与 Kubernetes restart 仍须验收；不可信 MSBuild 仍需真实 Docker network/filesystem/process/resource 限制、exact pushed image 与故障注入验收。当前 Windows 环境没有 Docker CLI/daemon 或可用 WSL distribution；Git Bash ShellCheck 与 Python contract green 不能写成真实 Docker、kind 或生产集群已验收。

### 证据等级与判定口径
| 等级 | 本节含义 | 不代表什么 |
|---|---|---|
| A | 官方文档明确、非实验的核心原语，且语义和限制可核对 | 不自动代表部署、存储、外部副作用和运维链路都已生产化 |
| B | 正式集成或托管平台能力，但生产保证依赖指定持久层、外部编排器、Exporter、数据库或云运行时 | 不可脱离这些依赖声称框架单独提供同等保证 |
| C | 实验性、0.x、示例、研究/评测导向、maintenance 模式，或只有应用级保存/回放 | 不应作为故障一致性、安全边界或 SLO 的承诺 |
| D | 本次核对的官方资料中未发现对应生产保证 | 不是证明项目永远没有该能力，只表示不能据现有官方证据作肯定声明 |

本节采用以下严格区分：**resume/save/load/replay/trajectory 不等于 exactly-once**；“能启动 Docker 或远程 sandbox”不等于“具备 lease、generation fencing、孤儿清理 custody、镜像身份和供应链 admission”；“能发 OpenTelemetry span”不等于“已有生产 trace 存储、采样、脱敏、SLO、告警和 retention”；“允许人批准工具调用”也不自动等于服务端授权、跨 Worker fencing 或不可绕过的 policy enforcement。

### 七维官方证据总表

| 项目 | durable checkpoint / state machine | tool / session identity | sandbox / container lifecycle | approval / fencing | tracing / observability | resumability / idempotency | deployment admission |
|---|---|---|---|---|---|---|---|
| [OpenAI Codex](https://github.com/openai/codex) | **C/A（会话原语）**：CLI 可持久化并恢复 thread/session，但官方证据不是跨部署、crash-consistent 的工作流状态机。 | **A（逻辑会话）**：有 thread、turn、resume、fork 等逻辑身份；未发现 handler binary、tool implementation、sandbox generation 与完成证据的统一不可变身份保证。 | **A（本地安全边界）**：官方提供 OS sandbox、workspace-write/read-only/danger-full-access 与网络限制；这不是容器 lease、daemon failover 或 crash-safe cleanup 证明。 | **A（交互策略）**：approval policy 与 sandbox policy 联合限制命令；未发现跨 Worker fencing token 或外部副作用 ownership 保证。 | **B**：可配置 OpenTelemetry 导出，默认关闭；Exporter 后端、脱敏、SLO、告警与 retention 仍由部署方负责。 | **C/A（会话恢复）**：resume/fork 可继续本地会话；官方资料未把它定义为图级 replay、幂等 side effect 或 exactly-once。 | **D**：未发现镜像签名、SBOM/provenance、digest pin 与 exact accepted digest 的部署准入保证。 |
| [LangGraph](https://github.com/langchain-ai/langgraph) | **A/B**：checkpointer 按 thread_id 保存 checkpoint，interrupt 与 durable execution 可恢复；实际 durability 取决于所选持久化 checkpointer/平台。 | **A（thread）/D（执行二进制）**：thread_id 标识状态流；未发现 checkpoint 强绑定 immutable handler/binary/image identity。 | **D（开源库）/B（平台依赖）**：核心库不是 sandbox/container manager；LangSmith 部署能力不能反推每次工具执行都有隔离生命周期 receipt。 | **A（interrupt）/D（fencing）**：interrupt 可暂停并等待人类输入；不是分布式 lease fencing，也不等于服务端 ACL。 | **B**：LangSmith 提供 traces、dashboard、alert、feedback；需明确这是独立托管/自托管平台能力，不是开源库零配置保证。 | **A（replay 语义）**：恢复会从合适节点 replay；官方要求副作用/非确定性操作放入 task，并使副作用幂等。interrupt 前代码可能重跑，因此没有通用 exactly-once。 | **D/B**：有部署平台和版本/兼容指引，但未发现对镜像签名、SBOM/provenance、exact digest 的加密 admission 保证。 |
| [Microsoft AutoGen](https://github.com/microsoft/autogen) | **C/A（应用状态）**：Agent/Team 可 save_state/load_state；官方没有把它定义为 crash-consistent 的分布式 workflow checkpoint。 | **A（runtime 路由）**：Core 有 AgentId/agent type/runtime routing；这不证明工具实现、镜像、worker generation 与结果证据被不可变绑定。 | **B/C**：DockerCommandLineCodeExecutor 可创建容器并由 context manager 结束；这是 executor 生命周期原语，不是跨进程 lease、孤儿回收或 daemon failover 保证。 | **A/C**：InterventionHandler 可拦截消息或工具执行以实现审批/policy；不能据此声称有跨 Worker fencing。 | **A/B**：Core 使用 OpenTelemetry；生产后端、采样、告警、脱敏和留存由部署方补齐。 | **C**：save/load state 支持应用恢复，但未提供通用副作用幂等或 exactly-once；distributed runtime 官方标为 experimental。 | **D**：未发现签名镜像、digest、SBOM/provenance 的部署 admission gate；且主仓库已进入 maintenance mode。 |
| [Pydantic AI](https://github.com/pydantic/pydantic-ai) | **B**：durable execution 通过 Temporal、DBOS、Prefect 等外部运行时获得持久化、重试与恢复；不能写成 Core 自身独立提供完整 durable scheduler。 | **A（逻辑关联）/D（执行实体）**：deferred continuation 用 conversation_id 跨 run 关联、tool_call_id 关联工具调用，而每次 follow-up 有新的 run_id；未发现强绑定 tool binary、sandbox generation、deployment digest 的不可变执行身份。 | **C/B**：Harness 可本地 shell、filesystem 或 Modal sandbox；Modal 有 fresh/attached session 与 best-effort shutdown，但 Harness 为 0.x，shell allowlist 不是强安全边界。 | **A（流程）/明确非安全边界**：deferred tools 支持批准/拒绝；官方明确 ToolApproved 不是服务端授权，ACL 必须另做。未发现分布式 fencing。 | **A/B**：Logfire/OpenTelemetry 可观测 agent、模型与工具调用；生产存储、脱敏、告警和 retention 取决于外部配置。 | **B/C**：外部 durable runtime 可重试恢复；Temporal workflow 要确定性，副作用放 Activity 并按幂等设计。Harness StepPersistence 记录 append-only event、settled-node continuation snapshot 和 tool-effect ledger，但明确不是完整 graph-state checkpoint，也不自动去重副作用。 | **D**：未发现对 Agent/工具镜像的签名、digest pin、SBOM/provenance acceptance gate。 |
| [SWE-agent](https://github.com/SWE-agent/SWE-agent) | **C**：trajectory 保存历史并可 inspect/replay；RunBatchConfig 在 redo_existing=false 时可跳过已有 trajectory，但两者都不是 crash-consistent 状态机 checkpoint。 | **C/A（任务/轨迹）**：instance、trajectory、environment/deployment 可关联一次任务；未发现跨 takeover 的不可变 tool/worker generation identity。 | **C/B**：SWEEnv 通过 Deployment/SWE-ReX 使用 Docker 等环境，支持生命周期 timeout；未发现容器 lease fencing、孤儿 custody、daemon 故障恢复保证。 | **D/C**：动作接口可受约束，但官方资料中未发现面向生产的不可绕过审批服务或跨 Worker fencing。 | **C**：trajectory 与 agent/env hooks 可记录或扩展事件；不能等同完整 distributed tracing、SLO 和告警平台，且 trajectory 可能含敏感内容。 | **C**：trajectory replay 用于检查、重放和 demonstration；已有 trajectory 跳过只是一种批处理断点，不保证外部副作用幂等或 exactly-once。 | **D**：未发现生产 deployment admission、签名镜像、SBOM/provenance 或 exact digest acceptance；主项目定位仍偏研究/评测，README 已引导关注 SWE-agent-mini。 |

### 1. OpenAI Codex

**官方证据（访问日期：2026-08-22）**

- 主仓库：[openai/codex](https://github.com/openai/codex)。
- 安全、sandbox 与审批：[Agent approvals & security](https://developers.openai.com/codex/agent-approvals-security/)。官方将 sandbox mode 与 approval policy 分开配置；典型默认组合限制写入工作区并在需要时请求批准，网络访问也由 sandbox/config 控制。
- 会话入口与恢复：[CLI reference](https://developers.openai.com/codex/cli/reference/) 和 [CLI features](https://developers.openai.com/codex/cli/features/)。官方提供 resume、fork 等会话操作，但其语义是继续/复制 Codex session，而不是 durable graph checkpoint。
- 遥测配置：[Advanced configuration](https://developers.openai.com/codex/config-advanced/)。Codex 可配置 OpenTelemetry 日志/事件导出，但默认关闭，生产接收端与治理不由 CLI 自动提供。

**必须保留的边界**

- sandbox + approval 是本地命令执行的风险收敛机制，不能据此声称容器有 lease/generation、跨 Worker ownership、崩溃后 teardown receipt 或镜像供应链准入。
- session resume/fork 不是从任意失败指令处进行 crash-consistent replay，也没有证明 provider、Git、进程或网络副作用 exactly-once。
- 本次官方材料中未发现将 thread、具体 tool handler 版本、sandbox image digest、worker generation 和 immutable completion evidence 绑定为一个可验收执行身份的保证。

**可借鉴项**

- 继续保持“逻辑 session/thread、turn、物理 workspace/sandbox、最终结果”分层，不复用一个 ID 承担全部语义。
- 把 sandbox mode 与 approval policy 作为两个独立、默认 fail-closed 的决策输入，并让每次越权升级留下结构化审计事件。
- 采用可选 OTel 导出，但本项目还应固定 run/session/round/action/container/evidence correlation keys。

**本项目仍有差距**

- 虽已有 logical session、round journal、SQL lease/fencing 与 immutable completion result 设计，仍缺真实 SQL 多 Worker takeover、进程中止和锁竞争下的故障注入验收。
- 当前没有真实容器生命周期和 OS sandbox 的端到端 acceptance，不能以 descriptor/contract 或静态测试替代隔离、资源限制、孤儿清理与 daemon failover 证据。
- 尚未完成 OTel 后端、脱敏、采样、SLO、告警、审计 retention 以及部署 digest/signature/provenance 准入闭环。

### 2. LangGraph

**官方证据（访问日期：2026-08-22）**

- 主仓库：[langchain-ai/langgraph](https://github.com/langchain-ai/langgraph)。
- 持久化：[Persistence](https://docs.langchain.com/oss/python/langgraph/persistence)。checkpointer 按 thread_id 保存 graph state/checkpoint；生产 durability 取决于实际采用的数据库型 checkpointer 或 LangSmith 平台，而不是仅创建内存 checkpointer。
- durable replay：[Durable execution](https://docs.langchain.com/oss/python/langgraph/durable-execution)。官方要求把副作用和非确定性操作封装到 task，并明确副作用需幂等；恢复是 replay，不是从任意代码行续跑。
- 人工中断：[Interrupts](https://docs.langchain.com/oss/python/langgraph/interrupts)。恢复后节点会从开头重新执行，interrupt 前的代码和副作用可能重复。
- 可观测：[LangSmith observability](https://docs.langchain.com/langsmith/observability)。traces、dashboard、alerts、feedback 属于 LangSmith 能力，不能把它们无条件归给开源 LangGraph 库。
- 部署与兼容：[Deployment foundations](https://docs.langchain.com/langsmith/deployment) 与 [Backward compatibility](https://docs.langchain.com/oss/python/langgraph/backward-compatibility)。部署能力存在，但运行中 workflow 的恢复仍可能受新代码行为影响；文档未提供 immutable handler identity 或加密供应链 admission 的通用保证。

**必须保留的边界**

- checkpoint 保证的是已选择持久层中的 graph state；对数据库外的 provider、Git、shell 和网络 side effect，仍需 stable operation key、结果查询、幂等 API 或人工恢复。
- interrupt 是 durable human-in-the-loop 原语，不是安全授权服务，也不能替代 lease/generation fencing。
- 新部署代码参与旧 thread replay 时，代码兼容和确定性是应用责任；不能只凭 thread_id 证明恢复执行了原始 handler/image。

**可借鉴项**

- 把每个可恢复步骤建模成显式 state machine transition，checkpoint 同时记录 schema version、node/step identity、input/output digest 与下一步。
- 对非确定性和外部副作用建立 task 边界，严格区分“决策可 replay”和“副作用必须 query/idempotent/reconciled”。
- 将 interrupt/approval 保存成持久状态，并使恢复命令携带审批主体、策略版本和一次性决议身份。

**本项目仍有差距**

- 目前 Developer round step journal 和 immutable Completed result 已覆盖局部恢复，但还没有完整 agent graph 的统一 checkpoint/state migration/旧版本 replay 验收。
- Git、provider、process、Docker 等外部操作还没有全面实现 stable operation key、query-before-retry、duplicate reconciliation 与人工恢复队列。
- 缺少“旧 checkpoint + 新部署代码”的兼容矩阵、回放基准和 admission fail-closed 规则。

### 3. Microsoft AutoGen

**官方证据（访问日期：2026-08-22）**

- 主仓库：[microsoft/autogen](https://github.com/microsoft/autogen)。README 已说明 AutoGen 进入 maintenance mode，并将新用户引导到 Microsoft Agent Framework；这会直接影响新增生产依赖的生命周期判断。
- Agent/runtime identity：[Agent and Agent Runtime](https://microsoft.github.io/autogen/stable/user-guide/core-user-guide/framework/agent-and-agent-runtime.html)。Core runtime 提供 AgentId、注册与消息路由，但不是执行镜像或二进制 provenance 证明。
- 应用状态：[Managing State](https://microsoft.github.io/autogen/stable/user-guide/agentchat-user-guide/tutorial/state.html)。Agent 与 Team 可 save_state/load_state；这是序列化恢复接口，不是分布式事务 checkpoint。
- 遥测：[Tracing](https://microsoft.github.io/autogen/stable/user-guide/agentchat-user-guide/tracing.html)。Core 通过 OpenTelemetry 记录消息和工具相关 span，生产 Exporter、数据治理与告警仍需外部系统。
- 干预策略：[Intervention Handler](https://microsoft.github.io/autogen/stable/user-guide/core-user-guide/cookbook/tool-use-with-intervention.html)。可拦截、丢弃或修改消息，也可用于工具审批；官方机制本身不提供跨 Worker fencing token。
- 分布式运行时：[Distributed Agent Runtime](https://microsoft.github.io/autogen/stable/user-guide/core-user-guide/framework/distributed-agent-runtime.html) 明确标为 experimental；不能写成稳定生产保证。Single-threaded runtime 也不面向高吞吐、低延迟或分布式部署。
- 隔离执行：[Command Line Code Executors](https://microsoft.github.io/autogen/stable/user-guide/core-user-guide/components/command-line-code-executors.html)。DockerCommandLineCodeExecutor 会创建容器，官方示例用 async context manager 管理启动/停止；这仍不是 crash 后孤儿回收和分布式 ownership 证明。

**必须保留的边界**

- save/load state 没有自动捕获外部副作用提交状态，也没有提供 exactly-once。
- Docker executor 的正常 context-manager teardown 不能代表进程被杀、Docker daemon 重启或 Worker takeover 时一定清理且有 authoritative receipt。
- maintenance mode 与 experimental distributed runtime 必须写入技术选型风险，不能只摘录“支持多 Agent/分布式”。

**可借鉴项**

- AgentId 与 runtime routing 可用于分离逻辑 agent identity 和物理 worker placement。
- InterventionHandler 的中间件形态适合承载统一 policy/approval hook，但审批决议必须由服务端签发并在执行点重验。
- Code executor 接口可借鉴为可替换 sandbox provider；每个 provider 需返回 generation、image digest、start/stop receipt 和 cleanup custody。

**本项目仍有差距**

- 仍缺多 Worker 下 handler 唯一所有权、消息重复投递、执行中断、Worker 重启和 takeover 的系统故障注入。
- 仍缺审批后到执行前的 TOCTOU 防护：审批必须绑定参数 digest、workspace incarnation、tool version 和 fencing token。
- 容器管理目前未在真实 Docker 上验证 stop/kill/remove、超时、资源上限、网络策略、孤儿扫描及 daemon 恢复。

### 4. Pydantic AI

**官方证据（访问日期：2026-08-22）**

- 主仓库：[pydantic/pydantic-ai](https://github.com/pydantic/pydantic-ai)。应区分 Pydantic AI Core 与 0.x Harness：Harness 版本策略明确 0.x API 仍可能变化，同时说明各项能力经过端到端测试并面向生产使用；因此应按具体 surface 和外部依赖评估，不能把示例或整个 0.x API 面一概写成稳定安全保证。
- durable execution：[Overview](https://pydantic.dev/docs/ai/capabilities/durable_execution/overview/) 和 [Temporal integration](https://pydantic.dev/docs/ai/capabilities/durable_execution/temporal/)。Temporal、DBOS、Prefect 等外部运行时负责持久化、重试与恢复；Temporal workflow 要保持确定性，模型调用/副作用等工作应进入 activity。
- 延迟工具、身份和审批：[Deferred tools](https://pydantic.dev/docs/ai/tools-toolsets/deferred-tools/)。DeferredToolRequests/DeferredToolResults 可暂停并回传批准或拒绝；continuation 会创建新的 run_id，官方建议用 conversation_id 跨运行关联，并由唯一 tool_call_id 对应工具调用。ToolApproved 只允许 Agent 继续调用工具，不是安全授权边界，服务端必须独立做 ACL/授权。
- 可观测：[Instrumentation and observability](https://pydantic.dev/docs/ai/capabilities/instrumentation/)。可将 Agent run、模型调用和工具调用发送到 Logfire/OpenTelemetry；生产数据治理仍由部署方负责。
- shell 边界：[Harness shell](https://pydantic.dev/docs/ai/harness/shell/)。默认本地执行且 default_allowlist 较宽；allowlist 用于表达意图和减少误操作，不是对不可信命令的强隔离，生产场景应使用 sandbox。
- 远程 sandbox：[Modal sandbox](https://pydantic.dev/docs/ai/harness/modal-sandbox/)。默认每次 run 创建 fresh sandbox；正常或超时结束时会请求 terminate 并等待有界确认，Modal 另有服务端生命周期上限作为 backstop。attached/reused sandbox 默认留存，等待中取消不会自动终止远端调用，也没有按单条命令 kill 的强保证。
- Harness 持久化：[Step persistence](https://pydantic.dev/docs/ai/harness/step-persistence/)。它以 append-only event、settled node boundary 的 continuation snapshot 和 tool-effect ledger 支持续跑，并提供 file、SQLite、MongoDB 后端；官方明确这不是完整 graph-state checkpoint，不恢复任意 graph node/capability/workspace 状态，也不会自动去重 provider/Git/进程等副作用。崩溃前只有 started、没有 terminal effect 的调用必须标为 unknown_after_crash，并由 operator 查外部系统后显式 resolve。

**必须保留的边界**

- Pydantic AI durable integration 的保证来源必须写成“Pydantic AI + 指定 durable runtime”，不能偷换成 Core 单独提供 scheduler、history store 和 exactly-once。
- ToolApproved 不具备安全授权语义；审批 UI、模型输出或 agent state 都不能替代执行服务端 ACL、参数约束和 credential scope。
- Harness 本地 shell allowlist 不是 sandbox；ModalSandbox 的 best-effort shutdown 也不证明本项目拥有跨 Worker cleanup custody 或本地容器供应链 gate。
- StepPersistence 不是任意图状态快照；tool-effect ledger 能标记 completed/failed/unknown_after_crash，但不会替应用完成外部副作用查证或 deduplication。

**可借鉴项**

- 让 tool input/output 和 approval payload 保持强类型、版本化、可序列化；用 conversation_id/run_id/tool_call_id 分层，并将批准绑定到 exact tool call digest。
- durable runtime 只负责 workflow 决策和重试；有副作用的操作进入 activity/action handler，并实现 operation key、query/reconcile 和幂等。
- 只在 settled node boundary 生成 continuation；对 started-without-terminal action 一律进入 unknown 状态和人工/自动 reconcile，禁止盲目重试。

**本项目仍有差距**

- in-process Developer tool-session 已有 schema/protocol/provider/catalog-digest exact contract，但尚未把 remote MCP/authenticated provider 的 server/session identity、认证主体、capability snapshot、审批、执行身份和持久化 receipt 统一成可校验 schema，也未在真实旧 SQL 数据上完成 migration/recovery 验收。
- 当前隔离执行尚未在远程/本地 sandbox provider 上完成资源限制、credential 隔离、网络策略、timeout、强制停止和 orphan reaper 验收。
- 可观测链路缺少敏感 prompt/tool output 的分级脱敏、访问控制、retention 和删除策略。

### 5. SWE-agent

**官方证据（访问日期：2026-08-22）**

- 主仓库：[SWE-agent/SWE-agent](https://github.com/SWE-agent/SWE-agent)。项目 README 仍以软件工程研究/评测与 Agent-Computer Interface 为核心，并提示该仓库已被 SWE-agent-mini supersede；不能据此宣称其提供完整生产控制面。
- 轨迹：[Trajectories](https://swe-agent.com/latest/usage/trajectories/)。trajectory 保存 LLM history，可检查、重放或作为 demonstration；官方同时提醒其中可能包含问题描述、模型思考和工具输出，存在隐私风险。
- CLI 与批处理：[CLI](https://swe-agent.com/latest/usage/cli/) 和 [Run batch configuration](https://swe-agent.com/latest/reference/run_batch_config/)。RunBatchConfig 在 redo_existing=false 时跳过已有 trajectory；这是批处理断点/去重便利，不是已执行副作用的幂等事务。
- 环境与部署：[Environments](https://swe-agent.com/latest/config/environments/)、[Environment reference](https://swe-agent.com/latest/reference/env/) 和 [Hello world](https://swe-agent.com/latest/usage/hello_world/)。当前 SWE-agent 通过 SWE-ReX deployment 与环境交互，可使用 Docker 等运行环境并配置生命周期 timeout；官方材料未给出容器 lease/fencing、孤儿 cleanup custody 或 daemon failover 保证。
- 扩展观测：[Agent API](https://swe-agent.com/latest/reference/agent/) 和 [Environment API](https://swe-agent.com/latest/reference/env/)。agent/env hooks 能观察或扩展事件，但不是自动具备跨服务 trace correlation、指标、告警和 SLO 的证据。

**必须保留的边界**

- trajectory replay 是研究、调试和示范资产，不是 durable state machine checkpoint；它也不能确定 shell/Git/provider 副作用是否提交。
- redo_existing=false 遇到已有 trajectory 即跳过，不能代替 stable side-effect key、结果验证或 duplicate reconciliation。
- lifecycle timeout 只是运行配置，不证明 timeout 后一定完成 stop/remove、孤儿接管和 authoritative cleanup receipt。

**可借鉴项**

- 保留窄而可验证的 Agent-Computer Interface；工具动作应结构化、路径受限、结果有明确 observation schema。
- trajectory 作为受控评测产物时，必须做字段级脱敏、加密、访问控制、retention 和删除；默认不保存完整 chain-of-thought。
- batch evaluation 可借鉴固定 instance identity、fixture digest、agent/model/config digest 与 immutable result，失败/跳过原因要结构化。

**本项目仍有差距**

- metadata-only trajectory 已有设计，但还需真实受控 fixture runner、安全 replay、隐私审计和 retention 验收。
- 仍缺对每次 Git、build/test、provider 和 sandbox action 的 durable status query，无法仅依赖 trajectory 判断可否安全重试。
- 尚未形成签名发布物、sandbox image digest、SBOM/provenance 与部署 admission receipt 的统一验收链。

### 横向结论：应借鉴什么，不应误写什么

1. **LangGraph 的强项是 checkpoint/replay 语义，而不是外部副作用 exactly-once。** 本项目应借鉴显式 state machine、持久 interrupt 和 task 边界，同时为 Git/provider/process/container 单独实现幂等或 reconcile。
2. **Pydantic AI 的 durable 能力来自外部 durable runtime，审批文档则明确揭示了授权边界。** ToolApproved、UI 点击或模型判断均不能替代执行服务端 ACL 和 exact-call authorization。
3. **Codex 的 sandbox/approval 是当前五者中最清晰的本地执行安全组合之一，但不是容器编排控制面。** 本项目仍需自证 lease/generation、资源限制、cleanup custody、daemon 故障恢复与供应链身份。
4. **AutoGen 的 save/load、InterventionHandler 和 Docker executor 都是可借鉴原语，但 maintenance mode 与 experimental distributed runtime 阻止我们把它写成稳定分布式生产保证。**
5. **SWE-agent 的 trajectory、ACI 和批量评测适合质量与回放研究，不适合作为 durable execution、幂等或 deployment admission 的替代品。**
6. **OpenTelemetry 只是遥测出口，不是生产 observability 的完成态。** 五个项目的相关能力都仍需部署方补齐 correlation、Exporter、存储、采样、脱敏、SLO、告警和 retention。
7. **本次核对未发现五个项目对本项目目标中的发布供应链准入给出通用生产保证。** 不能把“能部署/能启动容器”写成 image signature verification、digest pin、SBOM/provenance policy 或 exact accepted digest evidence。

### 本项目生产化差距与实施优先级

| 优先级 | 必须补齐的生产验收 | 最低可接受证据 |
|---|---|---|
| P0 | 真实 SQL/RWX 多 Worker lease takeover、fencing 与状态机故障注入 | kill -9、超时、重复消息、锁竞争、旧 Worker 迟到写入均有可重复测试；旧 token 写入被拒；checkpoint/state migration 可回放 |
| P0 | 外部副作用幂等与恢复 | 每个 provider/Git/process/container action 有 stable operation key、query-before-retry、结果 digest、duplicate reconciliation 和人工恢复状态；不声称通用 exactly-once |
| P0 | sandbox/container 全生命周期 | create/start/exec/timeout/kill/stop/remove/orphan-reap/daemon-restart 全链路 receipt；绑定 workspace incarnation、worker generation、image digest 与 fencing token |
| P1 | approval 与执行 fencing | 决议绑定 actor、policy version、tool、规范化参数 digest、credential scope、workspace incarnation、expiry、one-time nonce；执行点重新校验，TOCTOU fail closed |
| P1 | 生产 tracing/observability | run/session/round/action/container/evidence 全链 correlation；trace/metric/log 后端、采样、脱敏、SLO、告警、审计 retention 与访问控制通过验收 |
| P1 | deployment admission | 对 API/Worker 与 sandbox image 分别执行 digest pin、签名验证、漏洞策略、SBOM/provenance policy，并只接受 registry 中 exact pushed digest；Kubernetes admission 真实拒绝反例 |
| P2 | 版本兼容与恢复演练 | 旧 checkpoint/旧 schema/旧 tool contract 在新部署上的 migration、replay、rollback 与隔离队列；不兼容时明确阻止自动恢复 |

在上述 P0/P1 真实环境验收完成前，本项目现有 SQL lease/fencing、logical session/round journal、immutable completion result、command capture contract、artifact/provenance schema、compatibility evaluator 和 deployment admission 仍应表述为“已设计/已实现但尚未完成生产验收”，不能因单元测试、静态检查或 skipped 集成测试而升级为生产保证。

## 扩展对比矩阵

| 项目 | 官方实现重点 | 可借鉴机制 | 本项目处理 |
|---|---|---|---|
| [OpenHands](https://github.com/OpenHands/OpenHands) / [Software Agent SDK](https://github.com/OpenHands/software-agent-sdk) | Agent runtime、事件流、隔离执行、conversation persistence；server lease 显式区分 owner、generation、TTL 与 takeover | logical identity、持久状态、单写 ownership、完成结果和物理 runtime 不能混成一个 ID；crash recovery 需要单独 benchmark | 已有 SQL lease/fencing、logical session/round journal、append-only completion result 与 Worker-local cleanup custody；仍需真实 SQL/RWX 多 Worker takeover、persist latency、锁竞争和 failpoint 验收 |
| [SWE-agent](https://github.com/SWE-agent/SWE-agent) / [SWE-ReX](https://github.com/SWE-agent/SWE-ReX) / [SWE-bench](https://github.com/SWE-bench/SWE-bench) | Agent-Computer Interface、受约束动作空间、隔离 task deployment、trajectory 与固定实例评测 | 缩小动作空间；让工具接口可验证；把执行环境、轨迹和固定任务集作为独立 artifact，而不是从历史运行挑选结果 | 保持结构化 `CodePatch`、受控 `dotnet/git` 和 durable events；已落地 metadata-only trajectory、内容寻址 fixture registry、现场 exact-byte 验证、exact Job set、`coding-agent-evaluation-evidence/v2` 与 attempt-unique/never-overwrite evidence publication；真实受信 publisher/provider runner、只读 mount、WORM backend 与批准 baseline 仍待建立 |
| [Aider](https://github.com/Aider-AI/aider) | Repository map、token budget、代码关系排名、lint/test 闭环、Git 集成 | 上下文不是全仓拼接；预算内优先保留结构与相关文件；验证结果要回流 | Roslyn 语义图与 Developer 上下文排序已覆盖；新增索引源文件大小、验证反馈总预算和输出首尾保留 |
| [Cline](https://github.com/cline/cline) | Human-in-the-loop、终端/浏览器工具、任务 checkpoints、恢复与差异比较 | 高风险动作要可见、可批准、可恢复；checkpoint 要保存足够状态 | 当前审批字段 fail closed；尚未实现可暂停/恢复审批 checkpoint，不伪装成已支持 |
| [Roo Code](https://github.com/RooCodeInc/Roo-Code) | 模式化角色、Boomerang 子任务、工具权限、checkpoints；仓库已于 2026-05-15 归档 | 角色/模式要有独立工具边界；子任务委派不能共享冲突写集 | 已有角色分工；新增 Planner 目标文件唯一所有权和路径预检，避免并行补丁冲突 |
| [Continue](https://github.com/continuedev/continue) | CLI/TUI Agent、模型/规则/工具配置、代码库上下文与可扩展工作流 | 上下文、规则和工具策略应配置化；CLI 结果要可复现 | 预算和安全选项集中在 `AgentOptions`；仍缺统一规则文件与可版本化 benchmark 配置 |
| [OpenAI Codex](https://github.com/openai/codex) | Rust CLI/app-server、thread/turn/item、resume/fork/archive、sandbox/approval 与 Git worktree 隔离 | logical thread、完成输出与物理 worktree 分层；Shell 执行仍需要 OS 级边界 | 本项目区分 logical Developer session、immutable completion result、parent workspace incarnation、physical copy 与 fencing token；完整图 checkpoint 和 OS/容器 sandbox 仍是 Gate |
| [goose](https://github.com/block/goose) | 可扩展工具包、MCP、recipe、subagent、context management/compaction | 工具生态需要能力声明；长会话要压缩；委派要有预算 | 当前工具面刻意很小；已做 Prompt/上下文/反馈预算，未来若接 MCP 必须加入能力与审批策略 |
| [Gemini CLI](https://github.com/google-gemini/gemini-cli) | Trusted Folders、sandboxing、checkpointing、headless/CI | 工作区信任不能只靠字符串路径；不可信目录必须限制工具和配置加载 | 已有 AllowedWorkspaceRoots；本轮补链接/目录连接点拒绝、索引越界防护与工作区复制限额 |
| [OpenCode](https://github.com/anomalyco/opencode) | Plan/Build 双 Agent、细粒度工具权限、LSP、多会话/客户端 | 规划阶段应只读；权限按工具、verb 和路径分层；会话状态应独立于 UI | Planner/Reviewer 无写权限；Developer 只返回 Patch；`AgentCommandAuthorization` 与 `AgentCommandCapabilityPolicy` 已提供 deny-by-default 的 executable/verb/path/environment 分层，Production 配置会在启动时验证完整分类 |
| [AutoGen](https://github.com/microsoft/autogen) | 多 Agent 编排、并发消息、终止条件、代码执行器 | fan-out 必须有调用量、并发和终止条件 | 已有并行候选/审核，并增加全运行 LLM 调用预算、并发上限、墙钟时限和 stuck 终止 |
| [Microsoft Agent Framework](https://github.com/microsoft/agent-framework) | .NET/Python workflow、状态化编排、中间件、checkpoint 方向 | 策略、状态、telemetry 应是可替换服务 | 已抽象预算、Action Journal、审批恢复、durable command/file executor 与 workspace checkpoint；特定 markerless worktree creation 可接管，剩余 Node/workspace lifecycle 和版本兼容矩阵仍未补齐 |
| [LangGraph](https://github.com/langchain-ai/langgraph) | Durable execution、persistence、interrupt、human-in-the-loop；replay 要求确定性，副作用需幂等或单独持久化 | checkpoint 恢复不等于外部副作用 exactly-once；已完成结果应与未完成步骤分离 | Developer 未完成 round 从 step journal 恢复，Completed session 从独立 immutable result replay；build/test 只恢复 accepted observation，Git/Docker 与剩余图 checkpoint 仍不自动续接 |
| [Temporal](https://github.com/temporalio/temporal) / [.NET SDK](https://github.com/temporalio/sdk-dotnet) | Durable workflow、Activity retry、heartbeat、worker versioning | durable decision 与外部副作用分层；Activity 必须幂等或可验证；未知派发不能伪装成 exactly-once | 采用 SQL lease/fencing + Action Journal，不整体引入 workflow engine；外部副作用按 at-least-once + verification 处理 |
| [in-toto Attestation](https://github.com/in-toto/attestation) / [Sigstore Cosign](https://github.com/sigstore/cosign) | subject digest、版本化 statement/predicate 与 detached attestation/verification | 验证结果要绑定明确 subject digest、verifier identity 和版本化 schema；证据与被验证对象分离；签名/密钥托管边界必须显式 | 新增 archive verification evidence v1，绑定 manifest/content-tree/verifier digest、完整 counters 并原子不覆盖写出；当前仅支持可选独立 HMAC，不声称等价于公钥签名、transparency log 或 SLSA provenance |
| [OCI Distribution Spec](https://github.com/opencontainers/distribution-spec/blob/main/spec.md) / [GitHub Container registry](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-container-registry) | digest 是内容 identity；manifest HEAD 可做轻量存在性与 digest 查询；read-before-write 不等于原子不可变标签 | release promotion 先 authenticated HEAD 全部四个目标 tag，仅 absent 404 或 same-digest 200 可继续，写后再 exact digest verify | 真实 GHCR 还需验证 scope、错误分支、并发 TOCTOU、package permission 与 provider immutable-tag policy；生产部署继续使用 digest |

## 第二轮发现与已落地优化

### 1. 无进展和重复动作检测

- 对被选中的 Patch 按路径、操作、原始哈希和新内容计算 SHA-256 指纹。
- 连续选择完全相同 Patch 达到 `MaxRepeatedPatchSelections` 时发送 `work-item.stuck` 并提前结束。
- 避免 Reviewer 已指出问题但 Developer 原样重放时继续消耗模型、审核和构建次数。

### 2. Planner 目标所有权与路径预检

- `AllowedPaths` 拒绝绝对路径、`.`、`..`、空片段和带冒号路径。
- `TargetFiles` 必须是具体相对文件，不能使用 glob，并且必须落入 `AllowedPaths`。
- 不同工作项不能声明同一目标文件；在调用 Developer 前就拒绝冲突计划。
- `MaxTargetFilesPerStep` 对单步骤目标规模设置硬上限。

### 3. 工具输出与验证反馈预算

- `ShellTool` 不再 `ReadToEndAsync` 后截断，而是并行流式消费 stdout/stderr。
- 每条输出只保存受限首部和尾部，中间插入 truncation marker；既控制内存，又保留编译/测试末尾错误。
- restore/build/test 汇总反馈再受 `MaxValidationFeedbackCharacters` 总预算约束，避免三段合法大输出合并后撑爆 Prompt。

### 4. Git 隐式执行面收缩

- `git diff` 使用 `--no-ext-diff --no-textconv`。
- 每条 Git 命令通过环境配置关闭仓库 hooks、fsmonitor 和 commit GPG signing，并固定 pager/editor。
- Commit 前使用 NUL 分隔的 `git check-attr -z filter` 检查每个 literal pathspec。
- 发现任何已配置 Git filter 时在 `git add` 前 fail closed。
- 临时真实仓库验证：恶意 pre-commit hook 未执行；只提交 Agent 文件；用户原有 staged 文件保留；filter 文件未进入 index。

### 5. 工作区信任、链接和容量边界

- 项目索引和文件枚举跳过文件/目录符号链接及目录连接点，避免从受信项目路径越界读取外部内容。
- `ProjectPathValidator` 对已存在的链接路径 fail closed，保护精确读取、哈希和 Patch 写入。
- `MaxIndexFileBytes` 不仅在读取前跳过异常大的候选源文件，还在句柄消费阶段按“剩余额度 + 1 byte”硬限制真实读取量，避免 metadata 检查后文件增长导致“读取完整文件后再截断”的内存峰值。
- 隔离工作区增加 `MaxWorkspaceFiles`、`MaxWorkspaceBytes`、`MaxWorkspaceFileBytes`，超限时删除部分副本并失败。
- 同一 run id 的工作区目录已存在时拒绝复用，避免陈旧文件污染新运行。


## 第三轮：持久化顺序与未知派发

2026-08-17 对 LangGraph、Temporal、OpenHands 的生产恢复机制再次核对后，新增以下约束：

1. **先持久化 intent，再执行副作用**：`Prepared` 必须先提交；外部调用或命令真正派发后立即冻结 `ExternalIdentity`，不能等 observation 才补写。
2. **当前状态与 append-only Event 同事务**：不能先让运行时看到新 checkpoint，再异步保存其事件；否则 crash/takeover 会出现“内存已前进、持久层仍在旧状态”的窗口。LangGraph 2026-08-10 的公开 issue #6851 也说明 delayed saver 顺序会破坏 restart resume 语义，因此本项目将此作为必须故障注入验证的独立契约，而不是依赖框架宣传。
3. **durable decision 不等于外部 exactly-once**：Temporal 的 Activity 模型要求副作用幂等或可验证；数据库 fencing 只能拒绝旧 Worker 写本系统，不能回滚已发给模型 provider、Git 或进程的副作用。
4. **unknown dispatch fail closed**：若已经 `Dispatched`，但没有 durable response/observation，且 provider 不支持可靠查询或幂等键，则进入 `ManualRecovery`，禁止自动重发。
5. **Action/Observation 成对审计**：借鉴 OpenHands event stream，ActionOperation 的状态变化都追加 Event；只有 `Verified` 输出可被下游读取，未配对 action 必须走 verifier 或人工恢复。
6. **版本也是 frozen contract**：stable key 相同但输入哈希、handler/schema/orchestrator 版本不同，视为 determinism/integrity violation，不能静默接管。

对应实现位于 `docs/action-operation-journal-design.md`、`src/CodingAgent.Api/Journal/`、`src/CodingAgent.Application/ActionJournal/` 和 SQL migration。Developer 候选 `ApplyTextEdits` 与正式源码集成 `PatchApplier.ApplyPatchSetAsync` 都已使用逐文件 `file.result` contract；后者增加全 affected-set preflight、comparison-aware v2、部分 apply/rollback 接管和跨物理路径 Verified 重物化。当前仍不宣称任意 Shell、Git、Docker 或无幂等能力的 LLM provider 可以自动安全恢复；lease 检查和 OS 原子移动也不构成同一事务。

## 第四轮：事件重放规模与 SSE 恢复

OpenHands SDK 的 event sourcing benchmark 与 SWE-agent trajectory/replay 再次暴露了“功能正确但历史增长后不可运营”的风险。本轮已落地：

1. SQL Job Store 启动只加载非终态任务，不再物化全部终态历史；每个活动任务只保留最近 `MaxEventsPerJob` 条进程内事件。
2. 单 Job 查询和 run/decision claim snapshot 只装载最近事件；完整 SQL Event 仍 append-only，不把缓存裁剪误称为 retention。
3. SSE 使用 `EventReadBatchSize` 在存储层执行 `TOP (@MaxCount)` 分页，连续排空多页而不做重复 look-ahead 查询。
4. 标准 `Last-Event-ID` 与 query `after` 都可续传；非法或负 cursor 在读取 Job/事件前返回 400。
5. 测试覆盖默认 store 排序/截断、非法页大小、终态多页严格顺序、标准重连头，以及 SQL 启动投影/最近事件/服务端分页合同；真实 SQL 场景在当前环境明确跳过。
6. 增加 startup projection duration/jobs/events/errors 与 event page read duration/size/errors 指标；只使用 `outcome` 低基数标签并测试无 Job 标识泄漏，事件页不为 SSE 空轮询制造逐页 trace span。
7. 只读 `CodingAgent.EventBenchmarks` 的当前报告为 `coding-agent-event-benchmark/v2`：File/SQL provider 复用正式 startup/page-read 路径；Sequence/cursor/count/样本不足等完整性异常以退出码 3 fail closed，读取/预算/publication 失败以退出码 4 失败，报告禁止输出 JobId、Task、Message、路径、sourceIdentity、连接串或 payload。Production acceptance 另要求 SQL-only strict policy、reviewed digest、稳定数据集、固定 workload 与 no-replace evidence，失败返回 5。

Event benchmark 合同已经落地，但代表性真实 SQL digest-pinned acceptance 尚未执行；persist latency、写入竞争、SQL reserved pages/index/log 增长、真实 SQL archive/snapshot、production restore、长时间 soak 和计划/索引验证仍未完成。这些是上线容量 Gate，不能用本地 File advisory、read-only archive verifier 或进程内 `MaxEventsPerJob` 替代。
## 第五轮：metadata-only Trajectory 证据

SWE-agent 的 trajectory 文档表明 response、thought、action、observation 和 query 对调试/回归很有价值，但直接复制到长期 artifact 会扩大 Prompt、源码、路径、命令输出和凭据的数据面。本项目因此没有照搬 raw trajectory，而是落地了安全收缩版本：

1. `CodingAgent.TrajectoryExport` 生成 `coding-agent-trajectory/v1`，脱敏策略固定为 `coding-agent-trajectory-redaction/v1`；
2. 只保留 Job/Run 状态、聚合结果、验证摘要、Event Sequence/相对时间/状态和九种受控 category；
3. Job/Run/Conversation/source identifiers、Task/Prompt/Message、路径/sourceIdentity、计划/Patch/源码、命令/输出、failure text 与 Commit SHA 永不进入 artifact；
4. terminal/stable/non-empty/complete 是成功前提；Sequence、分页、时间线、源变化、截断和 malformed result 任一异常都以退出码 3 fail closed；
5. SQL 连接串只从环境变量读取，File artifact 禁止写进 Job Store，已有产物默认不覆盖，输出 write-through/flush 后原子替换；
6. 本地 6-Event 样例完整性与独立敏感扫描通过，SHA-256 为 `A49D01BFA7A622791EB59CFC5BE992555912B75AE7841F366F8009BAA232C031`。

该 artifact 是变更/审计证据，不是 raw replay 或备份。真实 SQL trajectory baseline、固定任务评分、安全 replay harness、retention/archival 与恢复抽样仍是后续 Gate。

## 第六轮：Event Retention 只读候选计划

OpenHands SDK 将事件持久化、重放与存储增长拆开测量，LangGraph 的 TTL/cleanup 也把保留策略、刷新语义和 sweep 上限显式化。当前项目没有直接启用自动 TTL，而是先落地不具备销毁权限的候选计划：

1. `CodingAgent.EventRetention` 支持 aggregate-only `coding-agent-event-retention-plan/v1` 与 opt-in `/v2`，两者固定 `readOnly=true`、`destructiveActionsEnabled=false`；
2. 只选择 cutoff 之前的 Succeeded/Failed/Cancelled Job，执行两次 discovery 与有限样本分页 replay；
3. Sequence、count、`LastEventSequence`、cursor、时间顺序、截断或 source fingerprint 任一异常均 fail closed；
4. v1 artifact 只包含聚合计数、时间边界和完整性代码；v2 额外包含 keyed candidate-set commitment、非秘密 keyId 和 candidate count；两者都不包含 Job/Run/Conversation/source 标识、Prompt、路径、Payload、命令或 Secret；
5. SQL 连接串和 v2 binding key 只从环境变量读取；SQL 要求 SELECT-only 身份，binding key 必须独立且恰好 32 bytes；File 输出不得位于 Job Store，已有计划默认不覆盖；
6. 本地 File 基线为 5 Jobs / 8 Events、3 个候选 / 6 个候选事件，完整性与独立敏感扫描干净，SHA-256 为 `44514C093C5F6561348C83A86CF38211F05E88D082B94D0295E25E072BC9C5FB`。

这一步只建立“发现与证明”能力。v1 aggregate evidence 未绑定 plan-time Job IDs；v2 可检测同 aggregate 的成员替换，但不绑定 payload bytes、不是 snapshot，也没有 lower-bound subset/Merkle proof。clean plan 绝不等于已批准归档或删除。

## 第七轮：加密 Event Archive 与只读语义验证

参考 OpenHands 将 persist/replay/storage 分开验证、LangGraph 将 retention 策略和 sweep 显式化、SWE-agent 将 trajectory 作为可检查产物的做法，本项目继续保持 archive、restore、delete 三个权限面分离：

1. `CodingAgent.EventArchive` 生成 `coding-agent-event-archive-manifest/v1`，每个 Job 一个 gzip + AES-256-GCM segment；
2. master key 只从环境变量读取，按 archive/segment/用途派生不同 key；manifest/source snapshot/plaintext/compressed 使用 HMAC，ciphertext 使用 SHA-256；
3. create 必须绑定 clean retention plan 和相同 cutoff；v1 保持 aggregate-only 兼容，v2 要求匹配 binding key、完整窗口并重算 candidate-set HMAC；随后执行 source 双 discovery + 双完整内容读取，并有 Job/page/Event/bytes 上限；
4. staging 中先写 segment、最后写 manifest，不覆盖目标；发布后立即执行 read-only verifier；
5. verifier 严格检查 archive tree、JSON schema、HMAC/AES-GCM/hash、segment index、Job/Event sequence/time/status/count/aggregate/source fingerprint；
6. SQL identity preflight 要求目标表 SELECT 且无 INSERT/UPDATE/DELETE，但完整 DDL/EXECUTE/impersonation 权限仍需外部审计；
7. archive schema v1 没有 source mutation、restore writer、自动 TTL 或 delete executor；retention plan v2 只关闭同 aggregate 成员替换风险，clean verify 仍不能授权删除。

该实现解决了“版本化 archive manifest + 加密/checksum + 可独立读取验证”和“隐私保护的 plan-time candidate-set binding”代码缺口，但没有解决 payload commitment、v2 subset proof、真实 SQL transaction-wide snapshot、KMS/HSM、immutable/WORM copy、Windows ACL、父目录 fsync、schema migration reader、隔离恢复和删除执行。完整边界见 [`event-archive.md`](event-archive.md)。

## 第八轮：Detached Archive Verification Evidence

2026-08-18 复核官方 [in-toto Attestation](https://github.com/in-toto/attestation) 的 subject/digest + versioned predicate 结构和 [Sigstore Cosign](https://github.com/sigstore/cosign) 的 detached verification 工作流后，当前项目没有直接引入供应链框架，而是把其中可验证的最小模式移植到 archive verifier：

1. 新增 `coding-agent-event-archive-verification-evidence/v1`，subject 同时绑定 archive ID、manifest SHA-256、按相对路径排序并长度前缀编码的 archive content-tree SHA-256、entry count 与 archive keyId；
2. evidence 记录完整 verification report/counters、完成读取的 UTC 时间、verifier schema、assembly/informational version、实际 verifier artifact 文件名和 SHA-256；
3. evidence 只在 clean 验证后生成，位于 archive tree 外，使用同父目录临时文件、write-through/flush 和无覆盖 rename；dirty archive、已有输出、reparse/path overlap 都 fail closed；
4. evidence 可由第三把 32-byte HMAC key 认证；代码比较实际 key material 并拒绝与 archive encryption key 复用，direct/inline evidence key 不进入 process arguments 或错误回显；
5. stdout `--json` 继续保持 `coding-agent-event-archive-verification/v1`，detached evidence 单独落盘，避免破坏现有消费者；verify 同时收紧为拒绝 connection/binding/source/plan 等 create-only 参数；
6. 新增 `verify-evidence` 与 `coding-agent-event-archive-verification-evidence-check/v2`：在不持有 archive key 时严格验证 evidence HMAC/clean report，并对当前 encrypted copy 的 manifest + segment 精确集合进行双遍有界 content-tree/identity 核对；默认只信任 exact current verifier artifact，也可使用 digest-pinned、限期且只含 reader-supported schema 的 reviewed exact-identity allowlist；该 reader 不解密 payload、不修改 artifact，未认证 evidence、policy 漂移/过期、unknown schema 或 unlisted verifier 均不能得到 clean；
7. 该实现不是 in-toto Statement、DSSE、Sigstore 签名、transparency log 或 SLSA provenance；共享 HMAC 无法给不持有 key 的独立第三方提供公开可验证性，也不能证明 archive 后续不可变。

当前已具备 exact-artifact compatibility policy，但仍只有当前 evidence/manifest/verification schema reader；下一步仍是在真实 immutable copy/custody 流程中验收 object version/retention lock，并增加历史 schema migration reader 与公钥签名适配。在此之前仍必须依赖外部 KMS/HSM、WORM/object version、isolated restore 和 semantic compare。

## 第九轮：Immutable storage custody receipt

参考 in-toto attestation、SLSA verifier、Sigstore cosign 与 Rekor 的官方仓库后，本轮继续采用“版本化 evidence、明确 subject、独立 trust policy、fail-closed 验证、不可把普通 JSON/hash 当公开可验证 provenance”的工程模式，但没有复制其 envelope/protocol：

1. 新增 `coding-agent-event-archive-storage-observation/v1`，由外部 authenticated storage control-plane 提供，CLI 只接受 digest-pinned 严格 JSON；
2. observation 绑定 evidence subject、provider/object version/ETag/object digest/length/provider metadata digest、compliance/external-WORM retention 与 redacted locator/account/observer identity；
3. `record-custody` 重新验证 authenticated evidence 与当前 encrypted copy，双读 evidence/observation，使用独立 custody key 写原子、不覆盖 receipt；
4. `verify-custody` 再次验证 receipt/evidence/observation/copy，并双读 receipt 检测运行期间漂移；同时完整校验嵌套 subject、evidence compatibility、storage/provider/version/retention、observer identity、时间窗口和非空 limitations；错 pin、stale/future observation、malformed nested receipt、保留期不足、相同 key material、路径重叠、source/archive 参数、receipt/observation drift 均 fail closed，且 verify 不重写 receipt；
5. 当前 recorder compatibility 是 exact current artifact，升级必须 freeze/drain；未来可增加受审 recorder compatibility policy，但不能默认接受“任何能解析 receipt 的版本”；
6. 工具没有 cloud API/upload/overwrite/delete/restore/decrypt 路径。caller-supplied observation + SHA pin + HMAC 不等于真实 WORM/object-lock 验收、公钥签名、DSSE、Sigstore/Rekor transparency 或 SLSA provenance。

因此本轮关闭的是“把外部 object/version/retention observation 与已认证 archive byte identity 形成可重复检查 receipt”的代码缺口，不是 immutable storage 生产验收。真实 provider API、权限、object-lock/WORM、KMS/HSM、公开签名/transparency、历史 reader、isolated restore 与 semantic compare 仍保持开放。

## 第十轮：Release supply-chain gate

参考 Sigstore Cosign、SLSA provenance 与 GitHub Actions 的不可变依赖模式，本轮把 tag/manual release 自身收紧为独立 fail-closed 发布路径，而不是假设分支 CI 一定已经运行：

1. 13 个 solution project 均提交 `packages.lock.json`，CI/release/Docker restore 使用 `--locked-mode`；`production-ci.yml` 和 `release-image.yml` 都执行 NuGet direct/transitive vulnerability audit、format verify、Release `-warnaserror` build，以及 `CODING_AGENT_REQUIRE_SQL_TESTS=true` 的完整 SQL-backed tests；release quality gate 还会在 checkout 前拒绝非 SemVer tag 或 `github.ref_protected != true` 的 ref，避免依赖图漂移或普通 branch manual dispatch 进入生产签名链；
2. release workflow 固定为 `quality-gate -> untagged publish-by-digest -> exact pushed sandbox production gate -> sign -> post-sign promote`。quality job 只有 `contents: read`；publish 只有 `packages: write`、没有 OIDC；参考 BuildKit 官方 reproducibility contract 与 setup-buildx 的 driver options，Buildx 固定为 `v0.36.1`，BuildKit 固定到 `moby/buildkit:v0.32.2` OCI index digest，source commit 必须等于 `GITHUB_SHA`，其 commit time 驱动 `SOURCE_DATE_EPOCH`/created，并通过 `rewrite-timestamp=true,oci-mediatypes=true,compatibility-version=30` 推送未打正式 tag、未 attestation 的 app/sandbox candidate；第二个名称隔离、pin 相同的 builder 再以完全相同 inputs 和 `no-cache: true` 重建两张镜像，只有 primary/rebuild digest 分别相等才写入 `coding-agent-build-reproducibility/v2`/`coding-agent-published-image-subjects/v4` 通过证据并扫描 exact registry digest；两个 Dockerfile 同时固定 Ubuntu Snapshot `20260819T000000Z`、基础镜像原始 `ubuntu.sources` SHA-256 和 `ca-certificates`/`git`/`util-linux` 精确版本，保留签名、日期和 `Valid-Until` 校验，写入完整 dpkg inventory，并在 pushed digest 内容 Gate 中提取、校验 app/sandbox manifest；pushed gate 以只读权限拉取 exact sandbox digest，移除 registry credential 后运行 mandatory lifecycle；
3. sign job 不 checkout repository，是唯一拥有 `id-token: write`/`attestations: write` 的 job。它为 app/sandbox 生成 SLSA provenance 与 CycloneDX SBOM，使用 SHA-256 固定的 GitHub CLI `2.97.0` 分别验证 action 当前 bundle 与 registry OCI bundle，绑定 signer workflow、protected tag ref、source commit并拒绝 self-hosted signer，再通过固定 action commit且显式选择 Cosign `v3.1.3` 的 installer 对 exact digest 做 GitHub OIDC 签名并即时验证 certificate issuer/identity；
4. promote job 只有 `packages: write`，必须依赖 sign。从 `image@digest` 创建 SemVer/SHA tag 前，用 pull-only bearer token 对四个目标 tag 做 authenticated OCI manifest HEAD：仅 404 视为 absent；200 必须携带唯一 canonical digest 且与 gated digest 相同；different digest、auth/rate-limit/service/transport/shape failure 均有界重试后阻断。四项检查先于首次 write，promotion 后仍核对 tag manifest digest；部署仍按 digest。该模式参考 OCI Distribution 的 manifest digest 合同，但它不是原子 CAS，不能替代 provider 的 server-side immutable-tag policy。release ref 同时拒绝 build metadata 与超过 OCI tag 128 字符上限的版本；
5. 所有第三方 Action 和 SQL Server service image固定到 immutable digest/commit；新增 `.gitattributes` 强制 Shell LF，两个 quality job 在 Ubuntu snapshot 静态合同前执行 checksum-pinned ShellCheck `0.11.0`、CR-byte 拒绝和 `bash -n`；C# 合同与 62 项 Python validator 回归（含安全变异）防止恢复 pre-gate tag、绕过 exact pushed Gate/签名、删除 attestation source/OCI 验证、放宽权限、跳过 tag 防覆盖 preflight、把非 404 错误当 absent、产生新 index digest，或退回 mutable/无 digest BuildKit、移除 `SOURCE_DATE_EPOCH`/timestamp rewrite、漂移 exporter compatibility。当前机器没有 Docker、真实 SQL Server、GitHub OIDC/GHCR/Cosign/Rekor；Ubuntu APT 合同虽已快照化，但 snapshot 网络可用性、两台 fresh builder 的 digest equality、GHCR exact-digest manifest 提取、OIDC 签名与 promotion 仍未在托管 runner 实测，因此这些仍只是仓库合同，不能宣称 bit-for-bit reproducibility 或生产发布验收已通过。

archive custody HMAC receipt 与镜像 Cosign release 是两个独立边界：前者仍不是 DSSE/transparency/SLSA provenance，后者也不替代真实 WORM/object-lock 与 archive restore 验收。

## 第十一轮：Git worktree creation crash recovery

本轮继续采用 LangGraph durable execution、Temporal verification-before-retry、OpenHands crash-recovery 测试与 Git 官方 machine-readable worktree registration 的共同工程原则，但只关闭一个可精确证明的副作用窗口：

1. 当 checkpoint 仍为 `Creating`、目标目录存在且 marker 缺失时，不再盲目重跑 `git worktree add`；先读取原仓库 `git worktree list --porcelain -z`，严格拒绝 unknown/duplicate/malformed 字段；
2. 只有 exact registered path、`refs/heads/{TemporaryBranch}`、registration/worktree/branch HEAD 均为 checkpoint `BaseHeadSha`、worktree clean、project relative path 存在且记录非 bare/detached/prunable 时才补写 marker 并激活；
3. 独立 clone、dirty worktree、branch/ref/HEAD drift 或任何不确定状态均 fail closed 到 `git-worktree-creation-unverified`；取消保持取消语义；
4. workspace marker 被提升为仓库根保留名，安全预检拒绝工作树或 HEAD 中预占该名字，Git status/diff/changed-file/commit candidate 均显式排除它，避免 agent 自己的 durable metadata 污染代码变更；
5. 真实 Git 测试覆盖进程级 NUL 输出、成功接管、伪造 clone 和 dirty tree，但它们是本机单进程证据，不是 SQL 多 Worker/RWX PVC 的生产故障注入。

因此不能把该修复写成 Git lifecycle exactly-once 或完整 workflow resume。Git commit/cherry-pick、worktree cleanup/temporary branch removal、marker-write-to-activation 窗口、Docker/tool session 和真实多节点共享挂载仍是开放 Gate。

## 第十二轮：Developer physical-session cleanup custody

本轮复核了 OpenHands conversation persistence/lease、LangGraph durable execution 与 Codex app-server/worktree 的官方实现边界，采用的是“logical state、ownership generation、physical incarnation 分离”，而不是复制框架：

1. logical Developer session identity、parent workspace incarnation、随机 physical session copy 和 takeover fencing token 保持四个不同概念；physical directory name 不进入 SQL durable identity；
2. `OpenAsync` materialization 与 `CloseAsync` 的删除失败不再 best-effort 吞掉，而是 bounded retry → same-volume quarantine → atomic local custody；
3. custody reaper 使用 `pending/processing/exhausted`、原子 move claim、stale-claim recovery、指数退避、最大次数/年龄和 orphan reconciliation，允许多个 Worker 进程在同一受管卷上竞争而不重复 claim；
4. managed root/每级管理目录、direct-child、relative custody path 与 reparse point 均 fail closed；非法 quarantine leaf 不删除，只写 deterministic、payload-free corrupt marker，并继续处理其他合法 orphan；
5. readiness 与低基数 metrics 暴露 backlog、过龄、exhausted/corrupt，但不记录源码、路径、session ID 或异常文本。

这关闭的是 Worker-local physical copy cleanup custody，不是完整 tool-session workflow。该轮之后已补上 SQL terminal lifecycle 与 round step journal；但本地 cleanup custody 本身仍不保存 cursor/observation，filesystem delete 也不承诺 exactly-once。

官方参考：

- <https://docs.openhands.dev/sdk/guides/convo-persistence>
- <https://github.com/OpenHands/software-agent-sdk/blob/main/openhands-agent-server/openhands/agent_server/conversation_lease.py>
- <https://docs.langchain.com/oss/python/langgraph/durable-execution>
- <https://github.com/openai/codex/blob/main/codex-rs/app-server/README.md>
- <https://developers.openai.com/codex/app/worktrees>

## 第十三轮：Developer logical-session terminal lifecycle

本轮继续参考官方 [LangGraph checkpoint](https://github.com/langchain-ai/langgraph-checkpoint) 对 durable state/pending writes 的分层，以及 [Temporal .NET SDK](https://github.com/temporalio/sdk-dotnet) 对确定性 workflow state 与 Activity failure/retry 的边界，只实现当前代码可以证明的终态合同：

1. `Aborted` 成为 fenced logical terminal state，仅能从 `Materialized` 进入；首次低敏 reason code first-write-wins，重复提交与高 fencing takeover 都不能把终态改回可执行状态；
2. 主动 abort 与 round、LLM call、repeated action、no-progress、prompt budget 等确定性限制映射为固定 code；transient/cancellation/integrity failure 不做 terminal freeze；
3. 当时 `Completed` 与 `Aborted` reopen 均在 physical materialization 前 fail closed，避免 takeover 重放模型循环；该 Completed 行为已在第十五轮升级为校验后直接 result replay；
4. session abort checkpoint、physical cleanup 和主异常是三个不同证据边界，聚合时主异常保持第一位，避免 finally 覆盖根因；
5. SQL 只增加 `TerminationCode/AbortedAt` 与对应 CHECK/列级权限，不写原始模型文本、源码、路径或异常消息。

该终态模式比“整个 DeveloperAgent 从头重跑”更保守；第十五轮进一步把 `Completed` patch 从 Finish step/文件重物化中拆出为独立 immutable artifact。它仍不提供 provider、进程或 filesystem exactly-once。

## 第十四轮：Developer round step journal 与 SQL 热路径（2026-08-18）

本轮重新核对官方 [OpenHands Software Agent SDK](https://github.com/OpenHands/software-agent-sdk)、[OpenHands Agent Server](https://github.com/OpenHands/agent-server)、[mini-SWE-agent](https://github.com/SWE-agent/mini-swe-agent)、[LangGraph](https://github.com/langchain-ai/langgraph) 与 [Microsoft Agent Framework DurableTask](https://github.com/microsoft/agent-framework/tree/main/dotnet/src/Microsoft.Agents.AI.DurableTask)。这里只吸收 event/state separation、线性 trajectory、durable checkpoint、deterministic replay 与外部 side effect 隔离原则，不声称已经具备这些项目的全部 runtime、生态或运维能力。

已落地：

1. 每轮在 LLM dispatch 前冻结 exact prompt；完成后 first-write-wins 保存 action、accepted observation、hash、budget cursor、repeated/no-progress、diff-inspected 与 has-changes；generation、lease owner 和 fencing token 全程校验。
2. takeover 完整读取 step 序列，验证 round 连续性、schema/generation、hash、timestamp 和 cursor；`ApplyTextEdits` 通过既有 durable file receipt 在新物理副本重物化并核对 observation。
3. `Prepare/Complete` 的常规热路径不再反复读取所有历史 `nvarchar(max)` payload，而是在 Serializable transaction 中用 `(SessionId, RoundNo)` 聚集主键的 `UPDLOCK + HOLDLOCK + FORCESEEK` 聚合 summary，只读取目标 step/前一 step；`MAXDOP 1` 保持短事务锁获取可预测。
4. 新增 payload-free 指标：`coding_agent.developer_step_store.operations/errors/duration/journal_rounds`，标签仅为固定 `operation/outcome`，不包含 Job、Session、Prompt、路径、源码或命令输出。

准确边界：

- read-only action、build/test 在 step 完成后只恢复已经接受的 observation，不重新执行；build/test 不是 replay verifier。
- read-only action dispatch 后、step completion 前崩溃，仍可能重新读取并接受新的结果。
- `ApplyTextEdits` 的单个多文件 action 不是整个 action 的文件系统事务；逐文件 durable receipt 可以继续/重物化，但无法把外部文件系统改写成通用 exactly-once。
- Finish 首次完成通过已验证 workspace 生成 patch，并原子提交独立 first-write-wins artifact；Completed takeover 不再加载 step 或重物化文件。
- team message 仍依赖稳定 EntryId 幂等；任意 provider、进程、Git、Docker 或 host filesystem 副作用都不具备通用 exactly-once。
- step payload 含 Prompt、源码片段、diff、action JSON 与命令输出，是高敏私有恢复数据；不得进入 telemetry、公共 Job Event、SSE 或 trajectory export。生产 SQL 必须使用 TDE、备份加密、最小权限、数据库审计与受控密钥管理，并监控表容量、数据/日志 I/O、查询时延、锁等待和 deadlock。当前环境没有真实 SQL Server，相关集成测试仍 skip，不能把编译、静态 query-shape 测试或内存测试当作生产 SQL 验收。

## 第十五轮：Completed patch 独立结果（2026-08-18）

本轮继续采用 LangGraph durable execution 的“已完成结果直接 replay、未完成步骤继续 resume”和 OpenHands persistence 的“持久状态与物理 runtime 分层”原则：

1. `DeveloperSessionCompletionArtifact` 当前 writer 为 schema v2：使用 lossless canonical JSON，锁定 ordinal property order、camel-case member、strict string enum 与 encoder，保留源码 CR/LF 和 Unicode code point；SHA-256 使用小写十六进制，payload 上限 2,000,000 字符。schema v1 仅作 legacy normalized read compatibility；unknown member、numeric enum、非规范 JSON、unsupported schema、错误 envelope/original-content hash 全部拒绝。
2. Local store first-write-wins；SQL store 使用 append-only `AgentDeveloperSessionResults`，以 `SessionId` 为 PK，并通过 `(SessionId, SessionGeneration)` 复合 FK 绑定 checkpoint generation。runtime 只有 SELECT/INSERT。
3. SQL `MarkCompletedAsync` 在一个 fenced Serializable transaction 中验证 lease/fence、插入 result、把 checkpoint 转为 Completed；checkpoint 更新失败时 result insert 回滚。
4. Completed takeover 直接验证并返回 persisted patch；不计算 parent baseline、不读取源工作区、不创建物理 session、不加载 durable steps、不调用 LLM。
5. result identity、null/非法集合或 entry、operation/content-state drift、非规范/绝对/穿越/反斜杠/超长/drive-qualified/ADS/大小写重复文件路径均在 store mutation 或 replay materialization 前 fail closed。
6. 新增 `CodingAgent.DeveloperSessionResultPreflight`：在冻结提交、Worker=0 条件下，以临时 SELECT-only identity 在单个 Serializable transaction 中流式 FULL OUTER JOIN 全量扫描 checkpoint/result；只输出 aggregate/schema/固定 issue code，超过 4,000,000 SQL bytes 的 payload 不物化。静态合同锁定单条 SELECT、bounded `DATALENGTH` 与无 mutation/DDL token，4 个真实 SQL 集成门禁由 mandatory-SQL CI 执行。

该机制把“Agent 已完成的结构化结果”从 workspace 和 round history 中独立出来，但不会把 Git、进程、容器、多文件 mutation 或 host filesystem 副作用变成 exactly-once。当前环境没有真实 SQL Server，因此预检实现、fake-source/query-shape 测试和本地 skipped SQL 门禁都不能替代真实并发、deadlock、断连、权限、锁与执行计划零 skip 验收。

## 第十六轮：Kubernetes 固定准入、安全身份与角色网络隔离（2026-08-21）

参考 GitHub 当前实现，Codex 把 filesystem writable roots、network access 和 sandbox enforcement 分开建模；OpenHands Cloud Helm 把 sandbox namespace 与控制面 namespace 分离作为显式部署选项。仓库已有 Docker runtime identity 和 NetworkPolicy，但缺少能阻止 Kubernetes 清单安全字段被静默删改的固定版本 Gate。

本轮落地：

- API、Worker、migration 分别使用 `coding-agent-api`、`coding-agent-worker`、`coding-agent-migration` ServiceAccount，均禁止自动 token；Secret 引用继续按角色分离；
- Restricted Pod Security 的 enforce/audit/warn 版本从 `latest` 固定到 `v1.36`，Kubernetes schema 目标固定为 `1.36.0`；
- 新增 checksum-pinned Kustomize `5.8.1`、kubeconform `0.8.0`、kube-linter `0.8.3` Gate；十三个 Kubernetes `1.36.0` strict schema 从 immutable `kubernetes-json-schema` commit `c8f4e61c63bc529749125ac566bccc6986e08d45` vendoring 到仓库，manifest SHA-256 固定为 `550b7bae217330e93e0398fc9ca452b200d3aa906b69038ac005a55256e0eba2`。两条平台入口先 fail-closed 校验 bundle，再以 group/version-aware 的本地 `{{.ResourceKind}}{{.KindSuffix}}.json` 运行 kubeconform，禁止远程 fallback；生产 CI 与 release quality 都在 ShellCheck 后 render、strict validate、显式 lint；
- base 另固定 API=`100000`、Worker=`90000` 的非抢占式 PriorityClass；两者均为 cluster-scoped、`globalDefault: false`、`preemptionPolicy: Never`，repository contract 同时锁定 Deployment 精确引用和 API 高于 Worker 的相对顺序；
- 新增 Python mutation contract 与 C# workflow contract，覆盖共享 ServiceAccount、Pod Security 漂移、只读根文件系统、mutable image、跨角色 Secret、API 模型 egress、Worker 私网 exclusion、checksum、ShellCheck coverage、workflow gate 与 LF 漂移；
- evidence 固定上传到 `artifacts/kubernetes/`，新增 `coding-agent-kubernetes-json-schema-bundle-verification/v1` 绑定 source commit、Kubernetes 版本、manifest 与各 schema identity。2026-08-24 完整 Windows Gate已通过，validation input 的 strict kubeconform结果为 `22 valid / 0 invalid / 0 errors / 0 skipped`，security lint无阻断结果；该结果仍不能冒充目标集群 server-side admission 或 rollout验收。

参考：<https://github.com/openai/codex/blob/main/codex-rs/app-server-protocol/src/protocol/v2/permissions.rs>、<https://github.com/OpenHands/OpenHands-Cloud/blob/main/charts/openhands/values.yaml>、<https://github.com/stackrox/kube-linter>、<https://github.com/yannh/kubeconform>、<https://github.com/kubernetes-sigs/kustomize>。

## 第十七轮：Durable replay contract production gate（2026-08-21）

本轮重新核对 [Temporal Worker Versioning](https://github.com/temporalio/documentation/blob/main/docs/production-deployment/worker-deployments/worker-versioning.mdx)、[LangGraph durable execution](https://github.com/langchain-ai/langgraph/blob/main/docs/docs/concepts/durable_execution.md)、[OpenHands](https://github.com/All-Hands-AI/OpenHands)、[Microsoft AutoGen](https://github.com/microsoft/autogen) 与 [Microsoft Agent Framework](https://github.com/microsoft/agent-framework)。共同可借鉴点是：deployment/version 必须成为显式 routing/evidence，checkpoint replay 需要确定性边界，外部副作用需要幂等或独立持久化，physical runtime 与 durable logical state 不能混为一谈。

本仓库没有照抄框架，而是落地一个更保守、可证明的 Gate：

1. 新增 `CodingAgent.ReplayContractPreflight` 和 reviewed immutable manifest，锁定 orchestrator/Worker/journal/node/action/observation exact tuple；当前 manifest raw SHA-256 已更新为 `38cd0c3ebd4524594823a381a1a05506b1ce261094da881a6a7300b36eb33fae`。
2. SQL source 当前只聚合读取 `AgentJobs`、`AgentRunAttempts`、`AgentNodeExecutions`、`AgentActionOperations`、`AgentActionObservations`、`AgentLlmOperations` 与 `AgentDeveloperSessionCheckpoints` 七表；使用 Serializable、`LEFT JOIN`/`OUTER APPLY`、unknown-status 分支与不截断 `COUNT_BIG`，不输出 durable ID、route digest、key、path、command、payload、receipt、hash、lease、连接串或异常正文。
3. durable replay schema v2 已把 nullable `ExpectedReceiptSchemaVersion` 写入 action operation：新 operation 写正值并冻结，resume exact 比较，accepted observation actual schema 必须匹配 frozen expected；legacy `NULL` 不做推断或 backfill。writer artifact identity schema v1 先把新 run 的 `AppContext.BaseDirectory` 部署 bytes 固定为内容寻址 digest，legacy 双 `NULL` 保留未知，partial/invalid/unsupported identity fail closed；第十九轮进一步覆盖 prepare/dispatch/observation provenance、target-bound reviewed grant 与 deployment admission。process/command current schema `8` execution envelope 已把 target schema `6`/`command-target-environment/v6`、Host-route `dotnet`+`git` 或 Docker-route Host `git` executable identity、Docker v11 explicit-mTLS client-profile digest/flag tuple，以及 exact tool artifact schema/digest 纳入 immutable operation evidence；raw executable/endpoint/certificate path 不持久化，tool protocol ID 不再被当作 implementation identity，persisted artifact 必须与 admitted target writer artifact exact 相等。Docker executable logical name/path/content/length identity 验证实际 CLI bytes，但不证明 publisher/signature/supply-chain provenance；endpoint/certificate/config path digest 只绑定配置值或路径，不证明证书内容、client certificate SAN、CA provenance 或远端 daemon certificate provenance。detached ECDSA signature、pinned SPKI trust bundle、key/policy revocation与 sequence floors 也已补齐。schema `1`–`5` 只允许 terminal historical/read-only，其中 schema `4` + target v2 + Docker v7 是较早完整 envelope，schema `5` + target v3 + Docker v8 是上一代完整 envelope；Worker 本地 target 与 signed route 不一致、Host executable path/content/length 漂移或 Docker client-profile tuple 漂移时 claim fail closed。in-process Developer tool-session identity、独立签名 deployment-level target attestation 与 exact Job freeze/Worker route claim 已落地，但 remote MCP/authenticated provider server/session identity、具体 Pod/container instance lifecycle/capture runtime evidence、远端 daemon certificate provenance 与 durable anti-rollback 仍缺，所以所有 active run/node/action 继续返回 `ActiveRunCompatibilityUnprovable`；`InputHash`、tag、protocol string 或单独的 digest pin 不被伪装成完整兼容证明。升级必须冻结提交并让旧 Worker drain 到零。
4. CLI 使用固定 `0/2/3/4` exit contract，重复敏感 option fail closed；扫描不完整永远返回 `4`。
5. production CI 发布工具/manifest/hash artifact，真实 SQL tests 通过 `CODING_AGENT_REQUIRE_SQL_TESTS=true` 强制零 skip；production image 使用 `--network none --read-only` 做镜像内 smoke，并 exact 比较镜像 manifest bytes。
6. 新增静态 production validator 与 mutation tests，锁定 locked restore/publish、Docker runtime copy、CI artifact/image smoke、SQL aggregate-only shape、active-run blocker 与 incomplete-scan exit。
7. 运维流程要求一次性七表 SELECT-only identity、保存 manifest raw bytes/hash、目标 image digest、完整报告/exit code、workflow/runner/OIDC provenance；失败重跑保留所有 attempt，禁止只上传最好的一次。

与 [Temporal Worker Versioning](https://github.com/temporalio/documentation/blob/main/docs/production-deployment/worker-deployments/worker-versioning.mdx) 的显式 deployment/version routing相比，当前项目已有 target-bound compatibility policy、target-byte deployment admission、两条独立 detached ECDSA/SPKI trust chain、key/policy/attestation revocation、sequence floors，以及由 signed attestation raw bytes digest驱动的 Job freeze/Worker exact-route claim；但仍缺具体 workload/container instance identity、独立 durable anti-rollback和完整 durable execution contract，所以不能宣称 active cross-version handoff。[LangGraph durable execution](https://docs.langchain.com/oss/python/langgraph/durable-execution) 强调 checkpoint/resume 仍要为非确定性和副作用设置 task/持久化边界；[OpenHands runtime](https://docs.openhands.dev/openhands/usage/architecture/runtime) 展示 logical event state 与 sandbox runtime 的分层；[AutoGen Core](https://microsoft.github.io/autogen/stable/user-guide/core-user-guide/framework/distributed-agent-runtime.html) 提供 event-driven/distributed runtime 抽象，但其 distributed runtime 仍标注 experimental。本项目只借鉴这些边界，不把容器、Git、进程或 host filesystem 副作用宣传成 physical exactly-once，也不把这些项目视为本仓库的生产认证。详细合同见 `docs/replay-contract-preflight.md`。

## 第十八轮：Run-level immutable writer artifact identity（2026-08-21）

1. identity schema v1 明确定位为 durable replay schema v2 的首个 run-level 切片，而不是完整跨 build compatibility 协议。它对 `AppContext.BaseDirectory` 实际部署文件做内容寻址，绑定 canonical relative path、length、逐文件 SHA-256、file count 与 total bytes；拒绝 symlink/reparse point、device、非 canonical path 与扫描期间 tree drift。`coding-agent-writer-artifact/v1` 只做域分隔，环境变量、mutable tag、release label 和 protocol string 均不能提供 identity。
2. SQL 在 `AgentRunAttempts` 以无 default 的 nullable `WriterArtifactSchemaVersion`/`WriterArtifactSha256` pair 保存；legacy 双 `NULL` 不伪 backfill。新 run 强制 schema `1` + 64 位 lowercase hex，stable attach exact 比较。migration 显式拒绝 partial/invalid row，CHECK 完整分支同时要求两列 `IS NOT NULL`，封闭 SQL Server `CHECK UNKNOWN` 对 partial pair 的漏洞，并重绑 trusted constraint。
3. Replay Preflight 的 run/node/action aggregate 全部携带该 pair。missing、partial/invalid、unsupported schema 分别以 `MissingWriterArtifactIdentity`、`InvalidWriterArtifactIdentity`、`UnsupportedWriterArtifactIdentitySchema` 阻断；报告只包含固定 issue/count，不输出实际 digest。
4. 有效 source-run digest 单独不足以开放 active cross-build handoff；target/source signed reviewed grant、operation prepare/dispatch/observation provenance、public-key trust、key/policy revocation 与 sequence floors 已补齐，但完整 handler/environment/tool/MCP/Host-Docker/lifecycle/capture binding、具体 workload/container instance routing evidence与独立 durable anti-rollback仍缺；deployment-level exact route已闭合。因此 `ActiveRunCompatibilityUnprovable` 继续作为 drain-only 安全边界。
5. 本地 provider/unit/query-shape 与因无 SQL Server/Docker 而 skipped 的测试不构成生产验收；只有 `.github/workflows/production-ci.yml` 在真实服务上让所有强制测试零 skip 通过，才可计入生产证据。

## 第十九轮：Structured writer-artifact compatibility 与 deployment admission（2026-08-21）

1. runtime 与 Replay Preflight 共用 `CompatibilityEvaluationContext`、`CompatibilityDecision`、`CompatibilityDecisionCode`；`IsCompatible` 只能由 `ExactIdentity`/`ReviewedGrant` 推导，避免 boolean 与 reason code 漂移。stable denial codes 覆盖 invalid source/target/phase/time、policy required/target mismatch/not-yet-valid/expired 与 grant not found。
2. `coding-agent-writer-artifact-compatibility-policy/v1` 只允许 directional、phase-scoped、target-bound、UTC time-bounded grant；最长 31 天、最多 256 grant，strict JSON 拒绝 unknown/duplicate property、wildcard、source=target、duplicate grant 与非当前 target。exact identity 不依赖 policy。
3. SQL/runtime provenance 已覆盖 run-attempt、operation prepare、dispatch 与 observation；四条 runtime path 都调用同一 evaluator，异常只输出 stable decision code，不输出 writer/policy digest 或 path。
4. Replay CLI 强制 `--target-artifact-root`，在 manifest load 后、SQL source creation/read 前从目标 bytes 重新计算 identity。跨 artifact 时 policy/signature/trust-bundle paths、policy/trust-bundle digest pins 与两个 positive sequence floors 七项必须一起提供；bounded double read、strict lowercase SHA-256、reparse-point 和 same-length read-drift rejection 全部 fail closed。
5. policy raw bytes 由 SHA-256 pin 与 detached `ecdsa-p256-sha256-p1363` signature 双重绑定；SHA-256 pinned trust bundle 仅含 SPKI public keys，并执行 bundle/key validity、key/policy revocation、policy/trust-bundle sequence floors。runtime 没有 private-key import/signing path；自定义 length-prefixed domain separation 不是 DSSE wire-compatible。若发布控制面与 floors 可整体回滚，仍不能宣称独立 durable anti-rollback；scanner 继续无条件保留 `ActiveRunCompatibilityUnprovable`。
6. 该设计借鉴 Temporal 对 deployment/version routing 的显式治理，以及 in-toto/SLSA 对 typed evidence、trusted identity 与 policy verification 的边界，但未宣称 wire compatibility、SLSA provenance、transparency log 或 production certification。

## 第二十轮：Durable command execution envelope（2026-08-21）

1. `process/command` execution evidence 已与 semantic `InputHash` 分离；prepare 冻结 actual environment schema/digest、Host/Docker backend 与 descriptor/backend/lifecycle/capture/routing/tool contract IDs，resume/dispatch/reconcile ordinal exact compare。
2. 本轮当时把原 schema `1` 限定为 terminal historical/read-only base envelope，并把 active current handoff提升到 schema `2`。SQL 当时使用 13 个 nullable 列和 trusted CHECK 保留 legacy all-`NULL` unknown；partial/invalid/non-command envelope fail closed，不设置 default，也不从当前配置、manifest 或 evidence 回填。production manifest 只接受 exact Docker tuple。
3. Replay aggregate SQL 不投影或分组 action-specific environment digest，报告只输出固定 issue/count；target admission 在第二十二轮补齐。

## 第二十一轮：Durable in-process Developer tool-session contract（2026-08-21）

1. `AgentDeveloperSessionCheckpoints` 已持久化 nullable schema/protocol/provider/catalog-SHA-256 四元组；current contract 固定 schema `1`、`codingagent-tool-session/v1`、`codingagent-developer-tools/in-process/v1` 与 exact canonical catalog digest。
2. logical identity 绑定 session ID、generation 与 exact contract，可派生稳定 SHA-256；不把路径、endpoint、凭据、物理 workspace 或 process/container instance误当成 durable identity。
3. 新 checkpoint 必须写 current exact contract；legacy 全 `NULL` 不 backfill，active legacy 不执行工具，partial/invalid/unsupported fail closed；Completed legacy patch 只读恢复且不重放工具。SQL migration 使用 trusted CHECK 并把四列纳入 runtime immutable permission contract。
4. Replay 的 DeveloperSession aggregate-only结果集使用四类固定 issue：`MissingDeveloperToolSessionContract`、`PartialDeveloperToolSessionContract`、`InvalidDeveloperToolSessionContract`、`UnsupportedDeveloperToolSessionContract`；连同 `AgentJobs` route结果集，当前最小权限覆盖七张 durable表（含 `AgentLlmOperations`）。报告不暴露 catalog digest、SessionId、路径或 endpoint。
5. 该切片只证明 in-process Developer provider；remote MCP/authenticated provider 的 server identity、认证主体、capability snapshot、session binding 与真实 SQL migration/permission/failure acceptance 仍未闭环，所以不开放 active cross-build handoff。

## 第二十二轮：Exact target-environment digest admission（2026-08-21，随后由第二十三轮签名化）

本轮继续核对 [OpenHands](https://github.com/All-Hands-AI/OpenHands) 与 [SWE-agent](https://github.com/SWE-agent/SWE-agent) 对隔离 runtime/容器执行边界的处理，以及 [Sigstore policy-controller](https://github.com/sigstore/policy-controller) 与 [in-toto Attestation](https://github.com/in-toto/attestation) 对 digest/subject-bound admission evidence 的边界。借鉴的是“目标必须由不可变 digest 与受评审 evidence 绑定”；本轮先完成 raw-byte digest admission，第二十三轮再增加独立公钥签名。两个阶段都不宣称 Sigstore/in-toto wire format或 transparency log。

1. 本轮当时将 `DurableCommandExecutionContract` current schema升级为 `2`；schema `1` 仅允许 terminal historical/read-only，active schema-1 command 拒绝接管。schema-2 在原 base envelope 之外冻结 target schema `1`、`command-target-environment/v1` 与 target SHA-256。
2. deployment-level `CommandTargetEnvironmentDescriptor` 覆盖 configured backend、routing、default timeout、output cap，以及 Host runtime/hashed environment 或 Docker executable/image/instance/daemon pin/mount/network/resource/log/capture tuple；canonical bytes 产生独立于 per-command fingerprint 的 target digest。
3. Replay CLI 强制 absolute `--target-environment-evidence` 与 lowercase raw-byte SHA-256 pin。loader 在 SQL source 之前 bounded double-read，拒绝 reparse point、read drift、duplicate/unknown JSON property 与非 canonical descriptor，并绑定 reviewed manifest SHA-256、target writer artifact identity 和 descriptor。
4. 本轮当时将 SQL扩展为 13 个 nullable command fields；migration 禁止 default、`WITH VALUES` 或根据 current config/manifest/evidence backfill。aggregate source 精确分类 missing/partial/invalid/mismatch，并将 persisted target digest 与 admitted target fingerprint exact 比较。
5. action-specific `CommandEnvironmentSha256` 与 deployment-level `CommandTargetEnvironmentSha256` 保持分离；两个 digest 均不 SELECT、不 GROUP BY、不进入 JSON/human report、issue description 或 remediation。本轮结束时 target evidence 仍只是 raw-byte digest pin；第二十三轮已经将其升级为强制 schema-2 signed attestation，旧 unsigned 路径不再接受。
6. `ActiveRunCompatibilityUnprovable` 继续保留，因为虽然 deployment-level exact route 已闭合，但具体 Pod/container instance lifecycle、runtime capture artifact、remote MCP/provider identity 与独立 durable anti-rollback仍未形成；本地 fake/静态或 SQL/Docker skipped 结果不构成生产验收。

## 第二十三轮：Independent signed target-environment attestation（2026-08-21）

本轮继续对照 [Sigstore policy-controller](https://github.com/sigstore/policy-controller) 的 image-policy admission、[in-toto Attestation](https://github.com/in-toto/attestation) 的 subject digest 思路、[DSSE](https://github.com/secure-systems-lab/dsse) 的 pre-auth encoding，以及 [The Update Framework specification](https://github.com/theupdateframework/specification) 的 key/metadata validity、revocation 和 rollback/freeze 防护。实现只借鉴显式 subject/digest、public trust material、domain separation、version/expiry/revocation/floor；没有实现 Fulcio/Rekor、TUF repository workflow、DSSE envelope、in-toto Statement 或 SLSA provenance。

1. 新增 target 专属 schema：attestation `2`、signature envelope `coding-agent-command-target-environment-signature/v1`、trust bundle `coding-agent-command-target-environment-trust-bundle/v1` 与 domain `CODING-AGENT-COMMAND-TARGET-ENVIRONMENT-SIGNATURE-V1`。schema `1` 与 unsigned fallback 明确拒绝。
2. detached ECDSA P-256/SHA-256 IEEE-P1363 signature 精确覆盖 raw attestation bytes；`SHA-256(SPKI)` key ID、canonical P-256 SPKI re-export、raw-byte trust-bundle SHA-256 pin、bundle/key validity、key revocation与独立 `revokedAttestationIds` 全部 fail closed。
3. attestation 绑定 exact `sha256:` target image digest、reviewed manifest SHA-256、target writer artifact identity 与 canonical descriptor；同时要求 external image、signed image 与 descriptor Docker image digest 三方 exact 相等。attestation lifecycle 最长 7 天。
4. bundle 内 `minimumAttestationSequence` 与外部 minimum attestation/trust-bundle sequence floors共同阻止低序列输入；floors 仍必须由待验证发布物之外的受保护控制面保管。若 floors、attestation、signature 与 bundle 可整体回滚，不能宣称独立 durable/hardware anti-rollback。
5. evidence、signature、trust bundle 分别执行 absolute-path、bounded double-read、SHA-256 drift compare与 reparse-point rejection；读取失败、stable drift、trust rejection 仅输出稳定 code，不回显 path、digest、image、signature、公钥、key/attestation ID 或 floors。
6. Replay CLI 现在强制完整八项 target-environment inputs，且在 manifest load 后、SQL source creation/read 前完成 admission。deployment-level exact route 已由第二十五轮闭合，但当前仍不证明具体 Pod/container instance lifecycle、runtime capture artifact或 remote MCP/provider session identity，因此 `ActiveRunCompatibilityUnprovable` 保留。

## 第二十四轮：Exact command tool implementation artifact identity（2026-08-21）

1. `DurableCommandExecutionContract` current schema升级为 `3`。schema `1`是 base-only historical envelope，schema `2`增加 target-environment但仍没有 exact tool bytes；二者仅 terminal historical/read-only，active current command必须使用 schema `3`。
2. schema `3`新增 `CommandToolArtifactSchemaVersion=1` 与 canonical lowercase `CommandToolArtifactSha256`。prepare从启动期只读 deployment bytes得到 `AgentWriterArtifactIdentity` 并冻结；resume/dispatch/reconcile与 persisted envelope exact compare，旧 schema fallback已删除。
3. reviewed manifest新增 `toolArtifactSchemaVersion: 1` 与 `toolArtifactBinding: target-writer-artifact/v1`。`dotnet-tool-command/v3`仍是 protocol/tool contract ID，不能证明实现 bytes；Replay scanner把 persisted tool artifact与从 `--target-artifact-root`重算、且已进入 signed target-environment admission的 target writer artifact exact比较。
4. SQL command envelope从 13列扩展为15列；legacy全 `NULL`保持 unknown，schema `1`/`2` artifact pair必须全 `NULL`，schema `3` pair必须全存在且 canonical。partial/unsupported/noncanonical rows fail closed，不设 default，不依据环境变量、路径、assembly version、image tag、manifest或当前目录 backfill。
5. aggregate SQL必须投影/分组 tool artifact identity才能逐组验证，但 report、issue与 remediation不输出 digest。固定 issue为 `MissingCommandToolArtifactIdentity`、`PartialCommandToolArtifactIdentity`、`InvalidCommandToolArtifactIdentity`、`CommandToolArtifactMismatch`。
6. 该绑定只证明当前 in-process command tool实现属于 admitted target writer artifact；不证明 remote MCP/server capability/session、Kubernetes workload/Pod/container instance routing、runtime capture或独立 anti-rollback。实现是项目专用 schema，不是 in-toto Statement、SLSA provenance、Sigstore/DSSE/TUF兼容或 transparency-log verification。

## 第二十五轮：Kubernetes signed deployment-route mount/claim isolation（2026-08-22）

本轮继续核对 [Temporal Worker Versioning](https://github.com/temporalio/documentation/blob/main/docs/production-deployment/worker-deployments/worker-versioning.mdx)、[Kubernetes Secret](https://kubernetes.io/docs/concepts/configuration/secret/)、[ConfigMap `subPath`](https://kubernetes.io/docs/tasks/configure-pod-container/configure-pod-configmap/)、[Pod lifecycle/UID](https://kubernetes.io/docs/concepts/workloads/pods/pod-lifecycle/)、[ContainerStatus `imageID`/`containerID`](https://kubernetes.io/docs/reference/kubernetes-api/workload-resources/pod-v1/)、[projected ServiceAccount token](https://kubernetes.io/docs/tasks/configure-pod-container/configure-service-account/)、[TokenReview/service-account authentication](https://kubernetes.io/docs/reference/access-authn-authz/authentication/#service-account-tokens)、[SPIFFE/SPIRE workload identity](https://spiffe.io/docs/latest/spiffe-about/spiffe-concepts/) 与 [OpenHands runtime separation](https://docs.openhands.dev/openhands/usage/architecture/runtime)。借鉴这些项目或平台的显式 version routing、workload identity和 sandbox/runtime分层，不等于本项目已经获得对应生产证明。

1. route schema固定为 `AgentDeploymentRouteIdentity(schemaVersion: 1, sha256: ...)`，digest是通过 admission的 signed target-environment attestation **原始字节** SHA-256，不从 Pod name、Deployment name、image tag、环境变量或协议字符串推导。API创建 SQL Job时冻结 route；Worker claim SQL要求 route exact相同。
2. `AgentJobs` 增加无 default、无 backfill的 nullable schema/digest pair、canonical lowercase SHA-256 trusted CHECK，以及以 route identity开头的 claim/recovery索引。历史双 `NULL`保持 unknown且不可领取；partial/invalid/mismatch由 Replay分别报告 `MissingDeploymentRouteIdentity`、`PartialDeploymentRouteIdentity`、`InvalidDeploymentRouteIdentity`、`DeploymentRouteMismatch`，报告不输出 digest。
3. API与Worker从同一个 external `coding-agent-deployment-route-v0000`对象读取 `evidence.json`、`signature.json`、`trust-bundle.json`、`replay-manifest.json`。四个文件逐个使用 `subPath`和`readOnly: true`；Secret只保存公开验证材料，签名私钥不得进入集群对象或runtime。
4. Kubernetes官方文档明确Secret/ConfigMap的 `subPath`挂载不会自动接收更新，因此每次route变更必须创建新的 `immutable: true` versioned Secret，同步修改API/Worker Pod template并rollout两侧；Worker保持 `strategy.type: Recreate`，防止不同route版本并行领取。
5. route admission会对evidence、signature、trust bundle和reviewed replay manifest做absolute-path/reparse-point拒绝、有界双读、raw-byte digest pin与cross-binding检查。Kustomize、kubeconform、kube-linter和仓库静态validator只证明模板合同；base中的zero digest、`registry.example.invalid`、`v0000`及缺失外部Secret是故意的fail-closed placeholder，不是可部署默认值。
6. 该切片证明的是**deployment-level routing**，不是concrete Pod/container identity。Kubernetes Pod UID只标识一次Pod实例，`ContainerStatus.imageID`/`containerID`属于运行时状态；本项目尚未持久化并独立验证这些值，也未完成projected ServiceAccount token + TokenReview或SPIFFE/SPIRE workload attestation、container lifecycle/capture custody。因此不得把当前route宣传成具体workload、Pod或container instance证明。


## 第二十六轮：Worker termination admission 与配置单一来源（2026-08-22）

本轮继续核对 [Kubernetes Container Lifecycle Hooks](https://kubernetes.io/docs/concepts/containers/container-lifecycle-hooks/) 与 [Temporal .NET Worker graceful shutdown](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Worker/TemporalWorker.cs)。两者都要求严格区分“停止领取新工作”和“等待已接纳工作收敛”；框架或编排器提供 shutdown 原语，不自动证明外部副作用 exactly-once、SQL fencing 或 Pod 被 SIGKILL 后的最终状态。

1. Kubernetes termination grace 在 `preStop` 执行前已经开始计时，而 TERM 要到 hook 完成后才发送。旧 Worker 清单的纯 `sleep 20` 因此会让 durable claim loop 继续领取任务并消耗 20 秒终止预算；Worker 没有 Service 流量需要先摘除，该 hook 已删除，Pod termination 现在立即触发宿主停止和 claim drain。
2. 仓库静态 Kubernetes contract 新增 mutation gate：任何 Worker `preStop` 都阻断，除非未来先设计并证明 application-aware hook 能在等待前原子阻断 claim。终止预算改为 `120s drain + 30s finalization < 180s grace`；source、rendered 与 all-in-one manifest 都由集成测试检查没有 Worker `preStop`。
3. `AgentExecutionOptions` 现在只有一个运行时来源：`AddCodingAgent` 后的直接单例被替换为宿主 `IOptions<AgentExecutionOptions>.Value`。Docker admission、backend、health 与 signed route context 不再可能读取一份绕过 Production validators 的分裂实例。
4. deployment-route startup validator 不在 hosted-service 构造阶段提前物化 admission context，而在 `StartAsync` 中解析；这样 options validation、Docker daemon identity pin 和 route admission 按可诊断的启动顺序 fail closed，同时 SQL/Production 仍必须使用完整 signed route，`DevelopmentRouteSha256` 没有被放宽。
5. 本轮只证明进程内 drain、配置 composition root 与静态清单合同。真实 kubelet hook/TERM/SIGKILL 顺序、SQL lease/fencing、OTLP flush 和 overlay/webhook 对清单的变更仍需目标集群验收；本地移除 hook 不能替代该验收。

## 第二十七轮：Signal-anchored shutdown 与有界 coordinator（2026-08-22）

本轮继续核对 [.NET Host.cs](https://github.com/dotnet/runtime/blob/main/src/libraries/Microsoft.Extensions.Hosting/src/Internal/Host.cs)、[TemporalWorker.cs](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Worker/TemporalWorker.cs) 与 [Hangfire BackgroundProcessingServer.cs](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.Core/Server/BackgroundProcessingServer.cs)。共同可复用的生产原则是：先关闭新工作入口，再给已接纳工作有界收敛窗口；单个 caller 的取消不能破坏进程级 shutdown；超过 hard deadline 后必须把恢复交给 durable ownership/fencing，而不是无限续租。

1. .NET Host 在任何 hosted service `StopAsync` 前触发 `ApplicationStopping`。本实现把它作为唯一 T0，立即关闭 run/decision admission 并取消 claim I/O；即使逆序停止中的其他 hosted service 先阻塞，drain/finalization 预算仍从 T0 推进。
2. cancellation 被拆成 claim/admission、admitted execution、finalization hard deadline 三域。run、Worker decision 和 Combined inline decision 共用 active-execution barrier；late claim 第二道 gate 保证 Git/Docker/workspace 副作用不会在 shutdown admission 关闭后启动。
3. 所有并发或 caller-cancelled `StopAsync` join 同一个 coordinator。caller 放弃等待不再能 disarm deadline；coordinator 在 `ShutdownDrainSeconds` 后取消 execution，并只用 `ShutdownFinalizationReserveSeconds` 完成 fenced recovery/telemetry。
4. hard deadline 后 heartbeat 停止并依赖 lease expiry + fencing takeover。不合作旧执行恢复后的 stale write 被拒绝，replacement Worker 的终态不被覆盖；这比为了等待进程内 task 永久续租更符合 durable Worker ownership。
5. `Dispose` 竞态进一步收紧：只在 coordinator 仍活跃时取消 deadline token 释放 wait；已完成 coordinator 仅 disarm timer，不制造假 `drain/finalization deadline expired`。coordinator fault 始终被观察并记录，即使先前 caller 已取消等待。
6. admission flag、`worker.draining` 激活和 deadline arm 现在在同一线性化锁内完成；并发 `ApplicationStopping`/`StopAsync` 不能让快速完成的 coordinator 先 disarm，再由信号线程事后重武装 timer，也不能留下迟到的 draining gauge。同步 scheduling-failure 故障注入回归证明 contender 在 preparation 完成前无法越过该锁；API-only manager 的 `Dispose` 不再短暂进入 Worker shutdown 状态。
7. 以上已有 signal-only、caller cancellation、真实 Generic Host stop order、hard deadline、late claim、deadline/metric linearization 和 Dispose 回归；真实 Kubernetes + SQL Server 的 TERM/KILL、lease expiry、OTLP flush 和 admission/webhook 行为仍是上线阻断项。

## 第二十八轮：Developer cleanup claim heartbeat 与 stale-owner fencing（2026-08-22）

本轮继续核对 Kubernetes client-go [leader election](https://github.com/kubernetes/client-go/blob/master/tools/leaderelection/leaderelection.go)、[LeaseLock](https://github.com/kubernetes/client-go/blob/master/tools/leaderelection/resourcelock/leaselock.go) 与 etcd [concurrency.Mutex](https://github.com/etcd-io/etcd/blob/main/client/v3/concurrency/mutex.go)。client-go 明确说明 leader-election record 只协调 owner，不自动保证 fencing；因此“定期续约/mtime heartbeat”不能单独阻止 stale owner 在恢复后写入。

1. 旧 cleanup reaper 使用固定 `processing/{orphanId}.json`。stale takeover 后 replacement owner 会复用同一路径，旧 owner 返回时可能删除或覆盖 replacement custody；长时间目录删除又没有 heartbeat，健康 claim 也可能被错误接管。
2. 新 claim 路径为唯一 `processing/{orphanId}.{claimId}.json`；heartbeat 默认按 `ProcessingClaimTimeoutSeconds/3` 派生并限制在 1..30 秒。claim 文件消失或刷新失败会取消 linked delete token，并以固定低基数 `claim-lost` 结束旧 owner。
3. retry/exhausted 发布先写入 fsync 后的唯一 `.prepared`，再将自己的 processing incarnation 原子 move 到同名 `settling`。只有 move 成功才可发布 destination；若 stale recovery 已移动 source，旧 owner不能发布、删除或覆盖 replacement claim。destination 已存在不能单凭 `File.Exists` 视为重复 custody：published record 必须通过 filename/payload/path identity、同一 lineage、attempt non-regression 与无 active claim owner 校验，否则保留 owned settling claim并记录 `settlement-conflict`。
4. 删除成功也先执行 processing→settling ownership proof，再删除 settling。进程在 move 后崩溃时，stale settling 会返回 pending；destination 已发布但 settling 未删除时，重复 record 会被回收。readiness 把 processing 与 settling 都计入 active custody，损坏 stale claim 进入 exhausted corrupt marker 并 fail closed。
5. 该协议把 heartbeat 与 fencing 分开：heartbeat 减少不必要 takeover，唯一 incarnation + 原子 settlement move 防止旧 owner 操作新 owner 路径。它仍不把目录删除与 custody record 组成跨文件系统事务，不承诺 physical delete exactly-once；真实生产还必须在目标 RWX 后端验证原子 rename、mtime coherence、Pod kill 和双 Worker 故障窗口。
6. 新增 stale takeover、heartbeat、settling crash recovery、settling readiness、corrupt processing fail-closed 等回归；Developer cleanup 定点 23/23 通过。

## 第二十九轮：Developer cleanup custody filename/payload identity binding（2026-08-22）

1. 审计发现旧 custody reader 只校验 JSON payload，自身没有把文件名中的 orphan identity 与 payload `OrphanId` 绑定。若一个结构合法的 record 被错误命名，reaper 可能按 payload 指向的另一个 managed session 执行删除。
2. active custody 现在要求 canonical filename：pending 为 `{orphanId}.json`；新 processing/settling claim 为 `{orphanId}.{claimId}.json`，其中 orphan/claim 都必须是非空 N-format GUID。为升级恢复，stale processing/settling 仍接受 canonical legacy `{orphanId}.json`，但新 claim 不再生成该旧格式；pending 不接受 claim suffix。
3. 所有 active record read 都携带 filename 解析出的 expected orphan identity，并要求与 payload exact match。正常 pending 在 claim/delete 前验证；stale processing/settling 在重新发布 pending 前重新验证，防止错配 claim 被恢复成另一个 orphan 的权威记录。
4. 非法 filename、损坏 payload 或 identity mismatch 不调用 delete；当轮实现会尝试移动到 exhausted corrupt 并记录 `corrupt/corrupt-claim`。第三十一轮又把 move 的持久化结果显式化，避免 move 失败时误报 exhausted。
5. 新增 pending mismatch 与 stale-processing mismatch 定点回归，并保留 corrupt stale claim fail-closed 覆盖；Developer cleanup 当轮定点 25/25 通过。该绑定只封闭本地 custody confused-deputy 窗口，不把文件系统状态机提升为跨存储事务或 exactly-once delete。

## 第三十轮：Developer cleanup path identity 与 settlement collision integrity（2026-08-22）

1. 继续审计发现，filename 与 payload `OrphanId` 一致仍不足以授权删除：恶意或损坏 payload 可以把 `RelativePath` 指向另一个受管 session。现在只接受 `developer-sessions/<safe-leaf>` 或 `developer-session-quarantine/<safe-leaf>` canonical direct-child path，并要求 `CreateStableOrphanId(leaf)` 与 record `OrphanId` exact match。
2. 该 path binding 在 pending delete 和 stale processing/settling republish 前执行；mismatch 作为 corrupt fail closed，不调用 delete，也不会把错配 claim 发布成另一个 workspace 的权威 pending record。
3. settlement destination collision 不再以“文件存在”推定等价。published custody 必须与 owned claim 具有相同 schema/orphan/path/created-at/immediate-attempt lineage，`ReaperAttemptCount` 不得倒退，且不能携带 active `ClaimOwner`/`ClaimedAt`。
4. destination 无效或 lineage 冲突时，owner 保留已经 fenced 的 settling claim，记录低基数 `settlement-conflict`；stale recovery 同样保留 claim。后续 sweep 可先隔离 corrupt destination，再恢复仍在 custody 下的 stale claim，避免 destination 冲突导致 custody 丢失。
5. 新增 pending/stale path mismatch 与 owned/stale settlement destination conflict 回归；Developer cleanup 定点 29/29 通过。该机制提供 fail-closed custody fencing，但目录删除和 custody record 仍不是跨文件系统事务，不承诺 filesystem exactly-once。

## 第三十一轮：Developer cleanup corrupt quarantine outcome integrity（2026-08-22）

1. 继续审计发现，旧 `MoveCorruptRecord` 吞掉 `IOException` 且不返回结果；pending/stale 调用方无论 move 是否真正成功，都会记录“已移入 exhausted”并增加 `ExhaustedRecords`，导致 sweep result、日志与持久 custody 状态不一致。
2. 参考 .NET runtime 官方 [`File`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/IO/File.cs) / filesystem exception 边界，corrupt move 现在返回 `Moved`、`SourceMissing`、`Failed` 三态：只有 `Moved` 才记录 `corrupt`/`corrupt-claim` 并增加 exhausted；source 已消失按并发 reaper 竞态结束；IO/权限失败不伪装成功。
3. `Failed` 会保留原 active custody，使用固定低基数 `corrupt-move-failed` 并让 readiness 继续报告 corrupt；后续 sweep 可再次隔离。删除 delegate 仍不会被调用，因此 move 故障不会把损坏 payload 提升为删除授权。
4. 新增 corrupt pending move failure、corrupt stale claim move failure 与 source-missing race 回归；Developer cleanup 定点 32/32 通过。该改进只保证状态/结果诚实与 fail-closed custody，不提供跨进程 exactly-once quarantine。

## 第三十二轮：Developer cleanup bounded fair scan（2026-08-22）

1. 继续审计发现，旧 pending loop 对全目录按 filename 排序后直接 `.Take(ReaperBatchSize)`。如果字典序前缀长期是 corrupt 且 exhausted move 被权限/IO 阻断，或一直尚未到 `NextAttemptAt`，这些记录会在每个 sweep 重复占满 batch，后续合法 custody 永久饥饿。
2. 参考 Kubernetes client-go 官方 [workqueue](https://github.com/kubernetes/client-go/blob/master/util/workqueue/queue.go) 将 dirty item 与 processing set 分离、`Done` 后需要时重新入队的公平处理原则，本实现没有照搬内存队列 API，而是在 filesystem custody 上增加 advisory `pending-scan.cursor`：按 canonical filename round-robin，cursor 经 write-through temporary + atomic replace 持久化，进程重启后继续。
3. 每轮 scan window 严格限制为 `4 × ReaperBatchSize`，避免为了绕过坏记录而无界解析/隔离；只有 pending→unique processing claim 的原子 move 成功才消耗 claim batch。corrupt move failure、future-due retry 和并发 claim loser 会推进 scan cursor，但不占用 claim capacity。
4. cursor 只包含 canonical lowercase `{orphanId}.json`，最多读取 128 bytes，不参与 payload/path identity、claim ownership 或删除授权。cursor read/write 失败分别记录固定低基数 `scan-cursor-read-failed` / `scan-cursor-write-failed`，当前进程保留内存进度；该 advisory checkpoint 不把 filesystem 协议提升为 exactly-once。
5. 新增 `ReaperBatchSize=1` 下四个永久 corrupt-prefix 跨新实例/restart 后仍处理后续合法 record 的回归，并锁定 4× scan window 不得突破 claim batch；Developer cleanup 定点 34/34 通过。

## 第三十三轮：Developer cleanup bounded readiness inspection（2026-08-22）

1. 继续审计发现，旧 `InspectAsync` 会把 pending/processing/settling/exhausted 全部 `.ToArray()`，再逐条打开并反序列化所有 active JSON。默认 backlog threshold 虽为 100，但异常目录可远大于阈值，readiness probe 会长时间持有同一个 cleanup gate，反过来阻塞 reaper 与新 custody registration。
2. active inspection 现在最多读取 `min(HealthMaxPendingRecords + 1, 10,000)` 个 JSON；超过界限只再观察一个 filename 后停止。这样在默认 threshold 100 下，101 条仍能给出 exact backlog degraded 结论，第 102 条开始返回 bounded lower bounds。
3. exhausted 目录无需读取 payload，只按 filename 分类；同样限制为最多观察 `10,001` 条。任一目录超限都会设置 additive `DeveloperSessionCleanupStatus.InspectionTruncated=true`，counts 明确是已观察 lower bounds。
4. health check 将 `InspectionTruncated` 视为 unhealthy，而不是把未检查尾部当作 clean；响应 data 暴露固定布尔字段，不包含路径、orphan 或异常文本。该选择优先保证 readiness fail closed 和 gate 可用性，不把 probe 结果宣传为完整 inventory。
5. 新增 4 条 corrupt pending、threshold=1 时只读取 2 条 active JSON、观察第 3 条即截断的回归，以及 truncated status 必须 unhealthy 的 health 回归；Developer cleanup 定点 35/35 通过。

## 第三十四轮：Developer cleanup claim transition fault containment（2026-08-22）

1. 继续审计发现，pending→processing 只捕获 `IOException`，Windows ACL/只读挂载等路径上的 `UnauthorizedAccessException` 会中断整个 sweep；processing→settling 又把 ownership move 与 mtime refresh 放在同一个 try 中，导致 move 已成功但 timestamp refresh 失败时被误判为 claim takeover。
2. 参考 .NET runtime 官方 [`File.Move`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/IO/File.cs) 公开的异常边界，以及 Windows/Unix filesystem 实现对 rename/move 错误的分别映射，本实现把 pending claim 显式分类为 `Claimed`、`SourceMissing`、`Failed`：source-missing 只记录固定低基数 `claim-race`；IO/权限失败记录 `claim-move-failed` 并保留 pending custody，不再让单条记录终止整轮。
3. processing→settling 现在把 ownership move 与 timestamp refresh 分开：move 失败且 source 仍存在时记录 `settlement-move-failed`、保留 processing custody等待 stale recovery；source 已消失才视为 `ClaimLost`。move 成功后 mtime refresh 的 IO/权限失败记录 `settlement-timestamp-refresh-failed`，但继续使用已经 fenced 的 owned settling claim，不再误报 takeover。
4. 这些分支只改变错误分类与单记录故障隔离，不放宽 filename/payload/path identity、destination lineage、unique claim incarnation 或 processing→settling ownership proof；失败路径仍不允许删除 replacement claim，也不把 local filesystem 状态机宣传为 exactly-once。
5. 新增 pending claim move denied、workspace 删除后 settlement move denied、settlement timestamp refresh denied 三个故障注入回归；Developer cleanup 定点 38/38 通过。

## 第三十五轮：Developer cleanup stale recovery fault containment（2026-08-22）

1. 继续审计发现，stale processing/settling recovery 在读取 mtime、move claim 回 pending、删除等价 duplicate claim 时仍可能因单条 `UnauthorizedAccessException` 中断整个 sweep；stale `.prepared` 删除虽然吞掉异常，但没有 outcome，运维无法区分竞态与持续权限故障。
2. stale recovery 现在通过受控 last-write reader 先分类 metadata：source 已消失按并发竞态结束；IO/权限失败记录固定低基数 `stale-recovery-metadata-failed`、保留 active custody，不把无法读取时间戳的 claim 当作 stale 或 corrupt。
3. stale claim move/delete 转换捕获 `IOException` 与 `UnauthorizedAccessException`：source 已消失记录 `stale-claim-race`；source 仍存在记录 `stale-claim-transition-failed` 并保留 claim。stale prepared 删除失败记录 `stale-prepared-delete-failed` 并留待后续 sweep。
4. 新增 stale claim mtime read denied、stale claim move denied、stale prepared delete denied 三个故障注入回归；Developer cleanup 定点 41/41 通过。该加固只提供单 artifact 故障隔离与低基数可观测性，目录枚举规模、真实 RWX rename/mtime coherence 和多 Worker 故障仍需目标存储验收。

## 第三十六轮：Developer cleanup record-read 与 settlement publish fault containment（2026-08-22）

1. pending record 和 stale canonical destination 的读取现在区分 source-missing race 与 IO/ACL denial；故障只保留对应 active custody 并记录固定低基数 outcome，不再中断整轮 reaper。
2. fenced settlement publish 遇到权限拒绝会保留 owned settling claim。`IOException` 的 publish outcome unknown 只在重新读取 canonical destination、验证 exact identity 与同一或更新 lineage 后才按幂等成功收敛；destination 缺失、不可读、invalid 或 conflicting 时禁止删除 settling custody。
3. 这对齐 .NET filesystem API 的“异常不能证明操作未发生”边界：调用方必须先对账已发布目标，不能把 rename/move 后的 transport/IO 异常直接当成安全重试许可。
4. 新增 pending read denial、publish denial、publish-after-move unknown outcome 与 destination read denial 回归；它仍不是跨文件事务或 filesystem exactly-once。

## 第三十七轮：Developer cleanup bounded administrative scan cursors（2026-08-22）

1. stale processing、stale settling、stale `.prepared` 与 untracked quarantine reconciliation 分别使用 `processing-scan.cursor`、`settling-scan.cursor`、`prepared-scan.cursor`、`quarantine-scan.cursor`，把 pending cursor 的跨 sweep/restart fairness 扩展到全部 administrative backlog。
2. 每类每轮最多选择 `ReaperBatchSize × 4` 个候选；两个有界 `SortedSet<string>` 只保留 cursor 后和 wrap-around 候选，内存与 record read 为 O(batch)。`ReaperBatchSize=1` 回归证明 stale corrupt prefix 和 invalid quarantine prefix 跨重启不会永久饿死后续合法 artifact，并锁定 stale scan 最多读取四条 record。
3. 当前仍需完整枚举目录才能选择窗口，CPU 是 O(n)。这轮解决的是有界解析/内存和跨重启公平性，不是超大目录的最终扩展性；真实容量 Gate 应测量 RWX 枚举延迟，必要时改为 prefix-sharded custody 或 indexed durable queue。
4. 该设计继续参考 Kubernetes client-go workqueue 的公平重排原则；administrative cursor 读写失败分别使用固定低基数 `administrative-scan-cursor-read-failed` / `administrative-scan-cursor-write-failed`，但没有把进程内 workqueue 语义直接外推到 filesystem custody，也不新增删除授权。

## 第三十八轮：Developer quarantine reconciliation fault containment（2026-08-22）

1. untracked quarantine registration 现在逐目录隔离 `IOException` / `UnauthorizedAccessException`；故障目录原样保留并记录 `quarantine-reconcile-failed`，同轮继续登记和清理后续合法目录。
2. 新增 fault injection 证明第一个目录登记被拒绝时内容不丢失，第二个目录仍完成 custody 与删除；单个 ACL/IO 坏点不再形成全局 reconciliation stop-the-world。
3. 该轮 cleanup 定点为 52/52；该证据仍是本地 filesystem/fake injection，不替代真实 RWX、跨节点权限漂移、多 Worker 与 Pod kill 验收。

## 第三十九轮：Developer cleanup scan enumeration fault containment（2026-08-22）

1. 继续审计发现，有界 scan window 虽限制候选内存与 record read，但 `Directory.EnumerateFiles/EnumerateDirectories` 的 filesystem access 会延迟到 enumerable factory 或 lazy iterator advancement；任一 IO/ACL 异常仍可能终止整个 sweep，让其他独立 custody root 一起停摆。
2. pending 与 processing/settling/prepared/quarantine administrative scan 现在共享 root-scoped enumeration fault boundary：分别记录 `pending-scan-enumeration-failed` 与 `administrative-scan-enumeration-failed`，故障 root 返回空窗口、丢弃部分候选且不推进 cursor，其他 root 继续。cancellation 和未知异常不被吞掉。
3. 这里明确不使用 `IgnoreInaccessible`：custody 目录不可见不能被当作不存在或已处理，readiness 与运维告警必须继续暴露该故障。该边界参考 .NET runtime 官方 [`FileSystemEnumerable`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/IO/Enumeration/FileSystemEnumerable.cs) 的 lazy filesystem enumeration 行为与 Kubernetes 官方 [`client-go` workqueue](https://github.com/kubernetes/client-go/blob/master/util/workqueue/queue.go) 的独立 reconcile/failure isolation，但没有把队列语义外推成删除授权。
4. 新增三个先 yield 一个候选、再抛 `UnauthorizedAccessException` 的 lazy iterator 回归，覆盖真实 `MoveNext` 故障而不只是工厂同步失败；该轮 cleanup 定点为 55/55、Unit 为 1162/0/0。目录选择仍完整枚举，CPU 仍为 O(n)，真实 RWX、跨节点 ACL/rename/mtime coherence、多 Worker 与 Pod kill 仍待验收。

## 第四十轮：Developer cleanup settlement-time backoff（2026-08-22）

1. 审计发现 reaper 原先在 sweep 开始只读取一次 `now`，因此长 delete 会让后续 pending record 继续用旧时间判断 `NextAttemptAt`，并把 retry delay 从操作开始前而非失败 settlement 计算。若操作时间超过 delay，新 pending custody 发布时已经到期，下一 sweep 可以立即重新 claim。
2. 现在每条 record 读取后获取 fresh `attemptStartedAt`；due 判断与 `ClaimedAt/UpdatedAt` 使用该时间。delete 和 heartbeat 停止后再取得 `settledAt`，并保证不早于 attempt start；retry/exhausted 的 age、`LastAttemptAt`、`UpdatedAt` 和 `NextAttemptAt = settledAt + delay` 都使用 settlement 时间，取消 republish 也记录真实 settlement `UpdatedAt`。
3. 该改进参考 Kubernetes 官方 [`client-go` rate-limiting queue](https://github.com/kubernetes/client-go/blob/master/util/workqueue/rate_limiting_queue.go) 在 handler 返回错误后调用 `AddRateLimited` 的顺序：backoff 从本次处理完成并重新排队时开始。项目没有照搬其进程内队列，也不因此宣称 filesystem custody 或 delete exactly-once。
4. 新增四个回归，分别锁定长失败后的精确 settlement timestamp/backoff 与到期边界、同一 batch 后续 record 在前序长操作期间变为 due、invalid custody 的实际 settlement 时间，以及 attempt 内 clock regression 的非倒退钳制。该轮 cleanup 定点为 59/59、Unit 为 1166/0/0。单 attempt 的 clock-regression clamp 不替代真实节点时钟、RWX、多 Worker 和 Pod kill 验收。

## 第四十一轮：Developer cleanup durable-record invariant hardening（2026-08-22）

1. 持久 custody record 新增 schema 级 attempt/字段长度/时间线/claim 配对不变量；`int.MaxValue` reaper count、倒退 timestamp 或 owner/claimed mismatch 会在任何 workspace delete 前 fail closed 移入 corrupt exhausted custody。
2. 最大合法 reaper count 使用饱和递增，不再允许持久边界值通过 `checked(count + 1)` 形成全 sweep `OverflowException`。回归锁定：损坏 record 不调用 delete、同轮后续合法 custody 继续、`1000` 边界失败能稳定收敛到 canonical exhausted record。
3. 这与 Kubernetes 官方 [`client-go` default rate limiters](https://github.com/kubernetes/client-go/blob/master/util/workqueue/default_rate_limiters.go) 的 bounded delay 思路一致，但本项目额外承担跨重启 filesystem record validation/fencing，未照搬其进程内 queue，也不声称 exactly-once。

## 第四十二轮：Developer cleanup bounded custody-record parsing（2026-08-22）

1. custody JSON 在反序列化前必须非空且不超过 `16 KiB`；超限 record 走既有 corrupt isolation，避免单 artifact 对内存与解析时间造成无界放大。
2. 故障注入证明 oversized record 保留对应 workspace、不触发 delete、成功移到 exhausted corrupt custody，并且同轮后续合法 record 仍被删除。
3. 该轮 cleanup 定点为 69/69、Unit 为 1176/0/0、Integration 为 543/0/193 skipped、Python 为 255、Release build 为 0 warnings/0 errors；四项 production contract validators 通过。

## 第四十三轮：Developer cleanup strict schema 与 bounded read/write symmetry（2026-08-22）

1. 继续对照 .NET runtime 官方 [`JsonSerializerOptions`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Text.Json/src/System/Text/Json/Serialization/JsonSerializerOptions.cs)：custody reader 改用 .NET 10 strict defaults 并固定 camel-case，duplicate property、未知字段、大小写 alias、宽松 number/null/required-member 语义全部 fail closed。schema 扩展因此必须显式版本化并先 drain/migrate Worker，不能让旧 reader 静默忽略新字段。
2. 参考 Kubernetes kubelet [`filestore`](https://github.com/kubernetes/kubernetes/blob/master/pkg/kubelet/util/store/filestore.go) 的“先序列化 bytes，再 temporary + sync + rename”模式，写入端先生成 UTF-8 bytes 并校验 `16 KiB`；读取端用固定 `16 KiB + 1 byte` 缓冲循环到 EOF，不依赖 `FileStream.Length`，只解析捕获后的有界快照。Kubernetes [`checkpoint manager`](https://github.com/kubernetes/kubernetes/blob/master/pkg/kubelet/checkpointmanager/checkpoint_manager.go) 还验证 checksum；本项目尚未增加 checksum/MAC，不能把 strict parser 宣称为完整 bit-rot 或恶意篡改防护。
3. 新增 7 个回归实例覆盖 pending duplicate/unknown/case-alias，以及 processing/settling oversized stale claim 在 corrupt move 成功/ACL 失败时的故障隔离。损坏 workspace 不删除，stale claim 不 republish，move 失败时 active custody 保留，同轮合法 pending cleanup 继续。
4. 该阶段 cleanup 定点为 76/76、Unit 为 1183/0/0、Integration 为 543/0/193 skipped、Python 为 255、Release build 为 0 warnings/0 errors；四项 production contract validators 通过。真实 SQL/Docker/Kubernetes/RWX、多 Worker、时钟漂移、Pod kill 与完整 bash Gate 仍未完成。

## 第四十四轮：Developer cleanup custody checksum 与 corrupt-marker continuity（2026-08-22）

1. 继续对照 .NET runtime strict JSON、Kubernetes kubelet filestore 与 checkpoint manager：cleanup custody 引入 schema `2` canonical semantic SHA-256。reader 双读 v1/v2，writer 只写 v2；v1 retry/stale/settlement 会自动升级，避免把未知字段塞进 strict schema v1 造成旧 reader 无法安全回滚。
2. checksum 输入用 `Utf8JsonWriter` 固定字段顺序，覆盖 schema、orphan/path、timeline、attempt、failure 与 claim 语义，排除 checksum 自身；只接受 lowercase 64-hex，并用 fixed-time bytes comparison。字段 drift、checksum drift/缺失/非 canonical、带 checksum 的 schema downgrade 与 future schema 都在删除或 republish 前 fail closed。
3. v1→v2 publish outcome unknown 允许语义等价的新 destination 幂等收敛；prepared-write failure 保留 processing custody。stale claim 测试还暴露了更深的 fail-closed 绕过：corrupt claim 移入 exhausted 后，quarantine reconciliation 会把原 workspace 当 untracked 再次登记并删除。现在 canonical corrupt marker 持续占有 orphan，阻止该重新授权；lookalike marker 不生效。
4. 增加低基数 `coding_agent.developer_session_cleanup.custody_integrity{outcome=legacy-read|checksum-invalid|unsupported-schema}`、health 的 legacy/protected active counts，以及 Worker Pod-template schema annotation `"2"`；Kubernetes 静态合同 mutation test 会拒绝 annotation 缺失，Deployment 继续使用 `Recreate`。
5. SHA-256 不是 MAC、签名或 PVC 权限边界。能写共享卷的主体可以重算 checksum，legacy v1 窗口还允许 downgrade；回滚至旧 Worker 前必须冻结提交、排空 Worker，并证明 active custody 为零。真实 RWX corruption、多节点 mtime/rename、Pod kill、storage cache 与 v2→旧版本回滚仍是未完成生产 Gate。
6. 本轮新增测试覆盖新写 v2、v1 自动升级、pending/processing/settling tamper、schema downgrade/future schema、destination tamper、publish outcome unknown、prepared-write failure 与跨 sweep corrupt-marker continuity；cleanup 定点为 `91 passed / 0 failed`。
7. 完整 Integration 首次运行还暴露 durable create/claim cache race：store 已持久化 `Created`，Worker 在 create return 前 claim 并先把 fenced state 放入 `_jobs`，submission continuation 随后的 `TryAdd=false` 被旧代码错误解释为 JobId collision。修复后 store 是 durable identity authority，进程 cache 可以被 claim 抢先填充；local queue 的 collision 规则不放宽，catch 也只移除本 submission 插入的 exact state。
8. 新的确定性测试在 store persistence 后阻塞 create return，等待 orchestrator 已启动再释放，强制该时序并证明只执行一次；与原失败测试组成 race 定点 `2/2`。最终 Gate：Unit `1198/0/0`、Integration `544/0/193 skipped`、Python `256`、Release `0 warnings/0 errors`、四项 production contract validators 全部通过。真实 SQL/Docker/Kubernetes/RWX、多 Worker、时钟漂移、Pod kill、GHCR/OIDC 与完整 bash Gate 仍未完成。
## 第四十六轮：Hybrid route Host executable identity binding（2026-08-22）

1. 继续审计 signed deployment route 发现，旧 `command-target-environment/v1` 只绑定 Docker descriptor；Docker 混合路由中的 Git 实际仍在宿主执行，但 target evidence 没有绑定宿主 Git executable identity，PATH/path/content漂移可能绕过原 descriptor 边界。
2. `command-target-environment` 升级到 schema `2`/`command-target-environment/v2`：Host backend按序绑定宿主 `dotnet`、`git`，Docker backend绑定实际宿主 `git`并保留 Docker descriptor。每项只持久化 logical name、canonical path SHA-256、content SHA-256与 length；raw absolute path仅供 dispatch，禁止进入 attestation、SQL、日志、报告或 remediation。
3. `DurableCommandExecutionContract` current schema同步升级为 `4`，并强制 target schema `2`/v2 + tool artifact；schema `1`（base-only）、schema `2`（target v1、无 artifact）和 schema `3`（target v1 + artifact）只允许 terminal historical/read-only，active legacy envelope、伪装 current 的 target v1或partial tuple全部 fail closed。SQL trusted CHECK、runtime resume/dispatch/reconcile、Replay aggregate scanner、reviewed manifest与Python mutation validator同步升级。
4. API/Worker共享的 signed attestation继续绑定 exact image、reviewed manifest、target writer artifact与 canonical descriptor；Worker deployment-route admission会重算本地 target并 exact compare。宿主 Git（Host route还包括 dotnet）解析失败，或 path/content/length在进程生命周期内漂移，都在 Job claim/command dispatch前拒绝，且稳定错误不泄露 raw path或digest。
5. 本轮只建立 deployment-level executable-byte binding，不证明具体 Pod/node/process instance、remote MCP/provider server/session、runtime capture或独立 durable anti-rollback，也不声称 Sigstore/in-toto/TUF wire compatibility。schema 1–3升级期间必须先冻结入口、让旧 Worker drain active records到零，再放行schema4 Worker；不得从当前 PATH、配置或签名 evidence反向 backfill历史 SQL。
6. current reviewed manifest raw SHA-256为 `38cd0c3ebd4524594823a381a1a05506b1ce261094da881a6a7300b36eb33fae`；定向路由准入、durable schema边界、Replay validator与SQL fixture均已有回归，完整本地Gate结果以本轮验证快照为准。

## 第四十七轮：Runtime deployment-route drift admission（2026-08-22）

1. 第四十六轮的 signed route只在Worker启动时重算本地target；审计发现进程启动后宿主 executable/config仍可能漂移，直到具体command fingerprint/dispatch才暴露。参考Kubernetes kubelet官方 [`prober/worker.go`](https://github.com/kubernetes/kubernetes/blob/master/pkg/kubelet/prober/worker.go) 对readiness/liveness的职责分离，以及Kubernetes官方 [Production Readiness Review](https://github.com/kubernetes/community/blob/main/sig-architecture/production-readiness.md) 对可观测、可回滚、fail-safe与metrics的要求，本轮把route漂移作为“停止接收新工作”的readiness/claim条件，而不是liveness失败；持续漂移不会靠无限重启伪装成恢复。
2. 所有Worker新增 `DeploymentRouteWorkerExecutionAdmissionGate`：signed target每5秒monotonic single-flight重算，schema/descriptor ordinal exact、digest fixed-time exact；development unsigned route稳定返回not-required。mismatch和provider unavailable只产生固定低敏reason，transition日志只记录状态枚举，不输出path、digest、key、attestation ID或异常payload。
3. `CompositeWorkerExecutionAdmissionGate`固定先route、后可选Docker daemon。route拒绝即短路，SQL run/decision claim前不再调用Docker probe；route通过后daemon拒绝仍fail closed。dispatch保留逐次Host executable identity复验，因此形成claim前周期检查与副作用前逐次检查，而不是把5秒缓存误称为原子TOCTOU消除。
4. Worker `/health/ready` 新增 `deployment-route` check；verified/not-required healthy，mismatch/unavailable unhealthy，`/health/live`不变。新增低基数 `coding_agent.worker.deployment_route_admission.checks{outcome}` 与duration histogram，outcome仅 `verified|not-required|mismatch|unavailable`；既有denial metric只允许两个route reason。
5. 该point-of-use revalidation也参考Sigstore官方 [`policy-controller`](https://github.com/sigstore/policy-controller) 在使用点基于可验证供应链metadata执行policy并避免mutable tag漂移的边界，但本项目验证的是自定义signed target descriptor与本地runtime target，不使用cosign policy API，也不宣称Sigstore/Kubernetes admission wire compatibility。
6. 新增exact/mismatch/schema/descriptor/digest、provider异常脱敏、5秒cache后漂移、32路single-flight、composite短路、readiness转换、DI与metrics cardinality回归。真实只读镜像、root-owned executable、节点文件系统漂移和Kubernetes claim/readiness联动仍必须在目标集群验收；本地fake provider不能替代。

## 第四十八轮：Admission observer failure isolation（2026-08-22）

1. 审计发现运行期route/daemon gate虽然业务判定fail closed，但指标与日志调用位于cache发布或retry/backoff之前；.NET的in-process `MeterListener`/自定义`ILogger`若抛错，可能把“observer故障”错误升级为claim loop退出、重复fingerprint/probe或跳过durable claim backoff。参考OpenTelemetry官方 [Error handling specification](https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/error-handling.md) 对telemetry错误内部处理、不传播给应用的要求，以及GitHub Actions Runner官方 [`Runner.cs`](https://github.com/actions/runner/blob/main/src/Runner.Listener/Runner.cs) 对辅助清理异常与核心消息循环的隔离，本轮明确observer不得成为授权或worker生命周期控制面。
2. `DeploymentRouteWorkerExecutionAdmissionGate`现在先发布authoritative decision/cache，再best-effort记录bounded outcome metric与transition日志；metric callback或logger异常被隔离，可记录时只输出异常类型。verified/mismatch/unavailable语义、5秒检测窗口、fixed-time digest比较和provider失败的fail-closed行为均不变。
3. `DockerWorkerExecutionAdmissionGate`同样先发布cache再记录transition，并隔离probe异常日志与transition logger异常；observer失败不能把verified改成deny，也不能让unavailable绕过原有稳定reason。
4. `AgentJobManager`把runtime-admission denial、durable claim error/backoff指标纳入既有safe-record边界；gate异常日志、claim失败日志和telemetry-rejection日志都不再有权终止run/decision loop或阻止退避。telemetry-rejection只记录instrument与异常类型，不记录异常payload。
5. 新增hostile `MeterListener`/`ILogger`回归：route verified/mismatch decision与cache不变、Docker unavailable decision与cache不变、admission denial后仍可恢复claim、durable claim metric callback抛错后仍执行backoff并重试。相关定向回归在本轮本地Gate中执行。
6. 该边界只隔离同步observer exception，不声称可中断无限阻塞的第三方callback，也不把本地listener测试视为真实OTLP collector故障验收。Production仍必须验证collector超时/断连、日志sink背压与进程资源隔离；telemetry缺失不是route/daemon身份通过的证据。

## 配置增量

```json
{
  "Agent": {
    "MaxTargetFilesPerStep": 64,
    "MaxRepeatedPatchSelections": 3,
    "MaxCommandOutputLength": 100000,
    "MaxValidationFeedbackCharacters": 120000,
    "MaxIndexFileBytes": 2000000,
    "MaxWorkspaceFiles": 100000,
    "MaxWorkspaceTreeEntries": 250000,
    "MaxWorkspaceBytes": 5000000000,
    "MaxWorkspaceFileBytes": 512000000
  }
}
```


## 第四十九轮：Runtime admission recovery jitter（2026-08-22）

1. 审计发现 route/daemon admission denial 固定每 5 秒重试；虽然单 Pod 内 gate 已 single-flight，但同批 rollout 的多个 Pod 以及每 Pod 的 run/decision loop 仍可能同相恢复，在 route/daemon 恢复瞬间同时执行 fingerprint/probe 并立即冲击 SQL claim。
2. 参考 Kubernetes 官方 [`wait.Backoff`](https://github.com/kubernetes/apimachinery/blob/master/pkg/util/wait/backoff.go) 的正向 jitter 合同（基础 duration 加 `0..jitter*duration`），以及 client-go [`DefaultTypedControllerRateLimiter`](https://github.com/kubernetes/client-go/blob/master/util/workqueue/default_rate_limiters.go) 的 per-item exponential + global token bucket组合；同时核对 Argo Workflows [`workflow/controller/controller.go`](https://github.com/argoproj/argo-workflows/blob/main/workflow/controller/controller.go) 对 workflow/archive queue 使用不同 limiter 的实践。本项目 admission 是 Pod 级共享 runtime 状态而非 Job-key failure，故采用保留最短 delay 的正向 jitter，没有照搬 per-item 指数退避。
3. 新增 `AgentJobs:WorkerAdmissionRetryJitterRatio`，合法范围 0–0.5，默认和 Kubernetes ConfigMap 都为 0.2。claim loop 对 gate `RetryAfter` 只增加均匀正向 jitter；当前 5 秒 denial 实际等待 5–6 秒，不会提前撞击仍 fresh 的 gate cache，denial 期间仍 fail closed。
4. 新增 `coding_agent.worker.runtime_admission.retry_delay{worker.kind,reason}` histogram；reason 复用 bounded normalization。metric/listener/logger 仍是 observer，callback exception 不得改变 delay、claim 或 allow/deny。
5. 新增 deterministic boundary tests 覆盖 0/中点/上界、NaN/Infinity/out-of-range sample、zero-jitter 不调用 RNG、非法配置 fail-fast，并扩展 hostile listener recovery 回归覆盖 retry histogram。该实现不是跨 Pod token bucket；真实多副本 route/daemon 恢复、SQL claim 峰值与 Collector 背压仍属于目标集群 Gate。

## 第五十轮：Runtime admission cache phase jitter 与 readiness single-flight（2026-08-22）

1. 审计发现第 49 轮只打散 denial 后的 claim-loop retry，尚未改变 authoritative gate 的固定 5 秒 cache freshness。`deployment-route` readiness 与 claim loop 共用该缓存，Pod 同批启动时仍可能同相刷新；Docker readiness 更直接绕过 worker gate/cache 调用 probe，形成独立的 10 秒健康检查 probe 流。
2. 对照 Kubernetes kubelet 官方 [`pkg/kubelet/prober/worker.go`](https://github.com/kubernetes/kubernetes/blob/master/pkg/kubelet/prober/worker.go)：kubelet 在自身刚重启且 `initialDelaySeconds=0` 时会随机等待最多一个 `periodSeconds`，避免大量 probe 同时启动，随后仍使用固定 ticker。该保护有明确触发条件，不能覆盖长时间运行节点上的应用 rollout，也不能替代进程内共享 gate 的 phase spreading。
3. 新增 `AgentJobs:WorkerAdmissionRefreshJitterRatio` 与 `WorkerAdmissionRefreshDelay`。每次 route/daemon cache publication 独立采样并只减去 `0..ratio×maximumDelay`；默认 0.2 将 5 秒最大 freshness 变为 4–5 秒，绝不延长漂移检测上界。NaN/Infinity/out-of-range RNG sample被有界处理，ratio=0 不调用 RNG，非法 ratio和非正 delay fail fast。
4. Docker readiness 现在依赖 `DockerWorkerExecutionAdmissionGate` 的 authoritative decision，不再直接调用 `IDockerDaemonProbe`；readiness、run claim 与 decision claim 因而复用同一 per-process single-flight/cache。route denial仍先于 daemon gate短路，liveness与 in-flight lease语义不变。
5. 新增 `coding_agent.worker.runtime_admission.refresh_delay{gate=deployment-route|docker-daemon}` histogram；cache/decision 先发布，metric/logger继续只是 observer。hostile listener不能反转 decision或破坏缓存。Kubernetes production contract 将 retry/refresh 两个 ratio都锁定为共享 ConfigMap精确值0.2，并拒绝 role ConfigMap和所有 workload environment override。
6. 该改动降低 readiness、run/decision loop 与多 Pod 的同相 fingerprint/daemon probe概率，但不是分布式 rate limiter，也不证明真实 kubelet、SQL、Docker daemon或 Collector 下的峰值。上线前仍须在至少两个 Worker Pod注入 route/daemon drift与恢复，采集每 Pod refresh delay、实际 fingerprint/probe QPS、SQL claim峰值和恢复延迟。

## 第五十一轮：Submission admission physical single-flight 与 hard deadline（2026-08-22）

1. 对照 Go 官方 [`singleflight`](https://github.com/golang/sync/blob/master/singleflight/singleflight.go)，并发 caller 现在共享一个进程内物理 SQL refresh；与简单“leader 拥有 request token”不同，任何 caller cancellation 都只结束自己的 wait，不会取消共享 refresh或让 follower 重新读取。
2. source 调用通过 `Task.Run` 隔离返回 `Task` 前的同步阻塞。coordinator 从物理 refresh 创建时开始计算 5 秒 hard deadline，并用 `CancellationTokenSource.CancelAsync` 非阻塞发送取消；阻塞/抛异常 cancellation callback、logger 与 `MeterListener` 不能让 caller 越过 deadline 或改变 decision/cache。该处理与 ASP.NET Core health service 的 caller cancellation 边界、Kubernetes kubelet probe worker 的 bounded cadence/herd control 原则一致，但没有照搬其 API。
3. deadline 后 gate 立即 fail closed 为 `Unavailable`。若 source 忽略 cancellation，原 refresh 保留 single-flight slot，后续 caller 复用已经完成的 fail-closed decision，物理 task settlement 前禁止启动第二次读取；任何迟到结果，尤其 `Open`，都不进入 cache，也不更新最后接受的 version/timestamp。dispose 只拒绝新 caller，不取消已经拥有的 refresh。
4. submission cache 引入 shortening-only jitter：Production `2000ms × (1 - 0..0.2)`，实际 1600–2000ms，永不延长原 2 秒最大陈旧边界。新增 `coding_agent.submission_admission.refresh_delay` histogram 与 `coding_agent.submission_admission.refresh_abandonments` counter，二者零动态 tag；原 `decisions{outcome}` 仍只允许 `open|frozen|unavailable`。
5. Production 配置固定为 `SqlServer/Frozen/2000ms/0.2/3s query/5s refresh/30s retry/30s future skew`。Kubernetes contract 要求 8 项只存在于 API role ConfigMap，拒绝任何额外 `AgentSubmissionAdmission__*`、shared/Worker role 或 workload env override；6 类 mutation 覆盖缺失、错误值、额外项和跨 role/workload 漂移。
6. 定向 submission-admission 回归为 `46 passed`，Kubernetes contract 为 `61 passed`，完整 Python discovery 为 `330 passed`。这些结果覆盖同步阻塞 source、32 caller single-flight、leader cancellation、blocking cancellation callback、hard deadline、non-cooperative retained slot、late-open discard、coordinator failure、dispose、hostile RNG/logger/listener 与 metrics；仍不能替代真实 SQL、多 API Pod、连接池/线程池耗尽、failover、OTLP 背压和 Kubernetes kill 验收。

## 第五十二轮：Submission admission retained-refresh 当前态与 readiness budget（2026-08-22）

1. 第五十一轮已有 abandonment counter，但 counter只能说明事件发生过，不能回答“现在哪个 API进程仍占有物理 refresh slot”。本轮新增 `coding_agent.submission_admission.refreshes.active` 与 `coding_agent.submission_admission.refreshes.abandoned_retained` 两个无动态 tag 的 `ObservableUpDownCounter<long>`，当前态为正常 in-flight `1/0`、deadline后 retained `1/1`、settlement `0/0`；`0/1` 不允许。
2. 参考 OpenTelemetry 官方 Metrics API 对 Asynchronous UpDownCounter“报告可加和当前绝对值”的定义，以及 .NET runtime `Meter.Dispose()` disable其 instruments的实现。项目没有照搬任何 exporter/wire format；它把 Meter改为 gate实例所有并随 gate dispose，避免 static observable callback长期引用旧 gate/test host。hostile listener在 collection时抛异常仍不能影响 decision、cache或 current state。
3. 由于 instrument无动态 tag，collector必须保留 `service.instance.id` resource identity。这样可按实例识别哪个 API Pod为 `1/1`；Pod restart后读数归零只表示本进程 Meter/slot消失，不代表远端 SQL请求已取消或已 settlement，事故流程仍需跟踪 SQL session。
4. 参考 Kubernetes kubelet probe worker以 `periodSeconds` ticker运行，以及 HTTP prober把传入 timeout设为单次 `http.Client.Timeout`。本项目 API/Worker readiness exact固定为 `/health/ready`、`periodSeconds=10`、`timeoutSeconds=7`、`failureThreshold=3`、`successThreshold=1`；submission/route/daemon dependency deadline为5秒，应用 aggregate deadline为6秒，形成 `5 < 6 < 7 < 10` 分层。
5. Validator与mutation tests拒绝 shared 6秒配置缺失/错误、role/workload override、timeout不大于6、达到period 10、字段缺失或未审核值，并要求 exactly one readiness probe；这些检查只锁定仓库 YAML，不等价于真实 kubelet/CNI/Ingress、节点压力、OTLP collector背压或多 Pod failover验收。正式环境仍须采集 probe p95/p99、逐 `service.instance.id` current-state生命周期，并演练摘流、SQL证据保全、单 Pod有序重启与旧远端调用 settlement。
6. 当前定向回归为 `AgentSubmissionAdmissionGateTests 28 passed / 0 failed`、Kubernetes contract `65 passed`；最终严格串行 Gate 为 format clean、Build `0 warnings / 0 errors`、Unit `1322 passed / 0 failed / 4 skipped`、Integration `659 passed / 0 failed / 200 skipped`、Python discovery `334 passed`，且 production contract validator通过。skipped外部依赖测试仍不计入生产验收。

## 第五十三轮：Readiness aggregate single-flight 与 retained slot（2026-08-22）

1. 直接复核 ASP.NET Core 官方 [`DefaultHealthCheckService`](https://github.com/dotnet/aspnetcore/blob/main/src/HealthChecks/HealthChecks/src/DefaultHealthCheckService.cs) 与 [`HealthCheckMiddleware`](https://github.com/dotnet/aspnetcore/blob/main/src/Middleware/HealthChecks/src/HealthCheckMiddleware.cs)：默认实现并发执行匹配 checks、等待 `Task.WhenAll`，middleware 把 `RequestAborted` 传入 aggregate。它没有提供本项目需要的“应用 deadline 发布后保留不合作 physical aggregate slot、后续 probe 复用 fail-closed report、late Healthy 丢弃”合同。
2. 复核 Kubernetes 官方 [`probe worker`](https://github.com/kubernetes/kubernetes/blob/master/pkg/kubelet/prober/worker.go) 与 [`HTTP prober`](https://github.com/kubernetes/kubernetes/blob/master/pkg/probe/http/http.go)：前者按 period ticker 调度，后者将 timeout用于单次 `http.Client.Timeout`。这只是 kubelet transport/probe 边界，不能证明应用内 SQL/route/daemon/cleanup check 已停止。
3. Go 官方 [`singleflight`](https://github.com/golang/sync/blob/master/singleflight/singleflight.go) 提供 duplicate suppression启示；本实现额外要求 caller-only cancellation、6秒 fail-closed publication、retained slot、late-result discard、固定脱敏 synthetic report、Degraded=503以及 current-state telemetry，因此没有直接照搬API。
4. `/health/ready` 与 `/health` 现由 `AgentReadinessCoordinator` 协调：每进程一个 physical aggregate，health runner同步启动段经 `Task.Run` 隔离；6秒后非阻塞 `CancelAsync`并发布503。不合作 aggregate settlement前继续占slot，后续probe共享已完成的fail-closed report，不重发；`/health/live`保持独立。
5. 新增 `coding_agent.readiness.executions{outcome=healthy|degraded|unhealthy|deadline|failure}`、`coding_agent.readiness.duration`、`coding_agent.readiness.executions.active`与`coding_agent.readiness.executions.abandoned_retained`。后两项无动态tag，正常/retained/settlement生命周期为`1/0 -> 1/1 -> 0/0`，OTLP必须保留`service.instance.id`。
6. shared ConfigMap精确固定`AgentReadiness__HardDeadlineSeconds=6`，API/Worker role ConfigMap与API/Worker/migration/submission-operation workload不得override；静态合同证明`5 < 6 < 7 < 10`。定向 readiness/Production/observability回归为`18 passed`，Kubernetes contract定向回归为`70 passed`；本轮最终严格串行Gate为format clean、format verify clean、Build `0 warnings / 0 errors`、Unit `1322 passed / 0 failed / 4 skipped`、Integration `676 passed / 0 failed / 200 skipped`、Python discovery `339 passed`，且Kubernetes production contract validator通过。真实kubelet/CNI/Ingress、节点压力、OTLP背压、SQL/daemon不合作调用、Pod kill与多副本有序重启仍未验收。

## 第五十四轮：Target-cluster read-only acceptance 与 promotion provenance 边界（2026-08-22）

1. 复核 [Argo Rollouts](https://github.com/argoproj/argo-rollouts) 的 AnalysisRun/AnalysisTemplate 与 promotion 前分析模式，以及 [Flagger](https://github.com/fluxcd/flagger) 基于 metrics/webhooks 的 progressive delivery 分析：共同启示是“先取得机器可验证 analysis，再允许 promotion”，而不是 rollout 已完成后仅靠人工截图追认。
2. 同时复核 Kubernetes 官方 [authentication](https://kubernetes.io/docs/reference/access-authn-authz/authentication/)、[`kubectl config view`](https://kubernetes.io/docs/reference/kubectl/generated/kubectl_config/kubectl_config_view/) 与 [`kuberc` 用户偏好](https://kubernetes.io/docs/reference/kubectl/kuberc/)，client-go 的 [internal kubeconfig types](https://github.com/kubernetes/client-go/blob/master/tools/clientcmd/api/types.go) 和 [v1 kubeconfig types](https://github.com/kubernetes/client-go/blob/master/tools/clientcmd/api/v1/types.go)，以及 Argo CD 的 [cluster REST/TLS/exec configuration types](https://github.com/argoproj/argo-cd/blob/master/pkg/apis/application/v1alpha1/types.go)。这些实现说明通用 kubeconfig/cluster client 可以承载 exec/provider、token file、client certificate、proxy 与 TLS override；本项目因 release-runner trust boundary 更窄，v3 故意不复用这种开放形态或 provider allowlist。
3. 本项目没有引入 cluster-resident progressive-delivery controller，也不让 acceptance 身份自动 promote、patch、rollback 或读取 Secret。`run_kubernetes_target_acceptance.py` 固定为独立、短期、只读、fail-closed target snapshot；`validate_kubernetes_target_acceptance.py` 只验证 schema `coding-agent-kubernetes-target-acceptance/v10` evidence。promotion/release approval 仍由外部受保护控制面完成，避免 analysis tool 同时拥有观察与变更权限。
4. v4 继续把 `--expected-api-server` 与 `--expected-cluster-ca-sha256` 纳入受保护 expectation，并新增 `--expected-network-policy-specs-sha256`：API Server 是 canonical HTTPS origin，CA digest 对 inline CA 解码 bytes 计算，NetworkPolicy digest 则由受保护 release renderer 产出的 absolute strict Kubernetes `v1/List` JSON 计算。该 List 只能含目标 Namespace 的 exact 六个 `networking.k8s.io/v1` NetworkPolicy，并要求 exact `name`/`namespace` metadata shape。它们与 context、UID、镜像、route、source/change 和 ConfigMap digest 一样，不能从本次 kubeconfig、`config view` 或 live target 反算；target 不得同时提供 observation 与 expected value。
5. runner 对 absolute canonical kubectl/kubeconfig 做 bounded stable read 与 identity drift 检查，在 evidence parent 下创建随机私有 runtime，子进程只使用 `0700` kubectl 和 `0600` kubeconfig 副本。正式入口只允许 dedicated Linux runner；runtime、kubectl、kubeconfig、cache 均保持 no-follow open handles，kubectl executable、kubeconfig、cache、HOME 与 temp 通过 `/proc/self/fd/<fd>` 绑定，命令使用 exact `pass_fds` 并在前后重验 identity。首次网络请求前，`config view --raw --minify --output=json` 的 strict parser 只接受一个 cluster/context/user、approved server/inline CA、exact namespace 与 bounded 三段式 static JWT；`exec`、`auth-provider`、`tokenFile`、client cert/key、username/password、proxy、insecure TLS、CA path、transport override、duplicate JSON 和额外字段均 fail closed。
6. kubectl 子进程环境不再复制父环境，而是从空字典构造 exact allowlist：固定 locale/color、`KUBECTL_KUBERC=false`、`KUBERC=off`，以及绑定私有 handles 的 `HOME`、`USERPROFILE`、`XDG_CACHE_HOME`、`TMP`、`TEMP`、`TMPDIR`。CI/cloud secret、proxy、loader、profile、kubeconfig 和外部 temp override 不会继承；静态合同与 mutation tests 锁定 explicit `env`、`close_fds`、`pass_fds`、procfs binding 与 runtime recheck。Windows production entry 直接 fail closed，不再把未验证 ACL 的 Windows 执行列为可接受路径。
7. schema 已升级为 v4。runner 继续要求受保护 `--expected-token-audience`，并在首次 API 请求前审计实际 JWT 的 canonical encoding、Kubernetes v1.36 internal/external signer header shape、`RS256/ES256/ES384/ES512`、exact claims、单 audience、最长 1 小时 lifetime、最多 5 分钟 age、至少 40 分钟剩余、unbound ServiceAccount private claims 与 canonical JTI；payload decode 不冒充签名验证。随后 `kubectl auth whoami` 锁定专用 ServiceAccount、exact groups 与唯一 canonical JTI extra，并把 API Server credential ID 与审计 JTI exact cross-bind，再逐项检查 required reads 与 Secret/RBAC/Namespace mutation/TokenRequest/Pod subresource/scale/impersonation deny；不再用管理员 kubeconfig或 `--as` 结果代替 effective subject 证据。三个 ConfigMap 以 domain-separated、object-name-bound、canonical complete `data` digest 绑定 reviewed release input；live target 出现额外 key、`binaryData` 或值漂移都会失败。
8. target snapshot 同时绑定 context、API Server pseudonym、CA digest、Namespace UID、application/sandbox OCI digest、versioned route Secret、source/change、replicas、kubectl hash/version、settled rollout/ReplicaSet/Pod、EndpointSlice、PDB、Warning Event 与 Pod-proxy health；evidence duplicate property fail closed。private runtime 顶层 exact 四项为 `owner.json`、pinned kubectl、`kubeconfig` 与 `cache/`。runner 新建目录后获取 exclusive `flock`，并在任何 token-bearing/executable snapshot 之前，以 file/directory `fsync` 持久化 `coding-agent-target-acceptance-runtime-owner/v1` marker；marker 绑定 runtime UUID、PID、PID start ticks、Linux boot ID、UID、创建时间与 kubectl name。reaper 以 boot ID + PID + start ticks 防止 reboot/PID reuse，runner 每次创建新 runtime 前自动调用；独立 CLI `python tools/ci/reap_kubernetes_target_acceptance_runtimes.py` 对 retained candidate 非零退出。active/too-young 仅保留；owner/inode identity timestamp 比 captured wall clock 超前最多容忍 5 分钟，超过界限按 `runtime-owner-clock-invalid` retained candidate fail closed，而不是静默归入 too-young；old/pre-marker、malformed、mode/UID drift、unknown entry、live owner + released lock 均 fail closed 保留。实现对照 systemd tmpfiles 的 age/active-use 思路、Python `fcntl.flock` 与 CPython [`shutil._rmtree_safe_fd_step`](https://github.com/python/cpython/blob/main/Lib/shutil.py) 的 fd-safe pattern，但不把这些上游机制当作本项目 owner identity 验证的替代。cleanup 保持 bounded allowlist/no-delete preflight、fixed verified dirfd、open-handle `st_nlink == 0`、parent `fsync`，并把 owner marker 最后删除；marker-last 到 root `rmdir` 的 hard-kill 空窗会留下空 markerless root，由人工 incident 流程处理。
9. 参考 [Argo Workflows exit handlers](https://github.com/argoproj/argo-workflows/blob/main/docs/walk-through/exit-handlers.md) 的 `onExit` 终态 cleanup 设计，同时注意其文档明确区分 stop 与 terminate：同一 workflow 的 exit handler 不能承担 runner/process hard-kill 后的唯一最终保证。本项目因此把 `manage_kubernetes_target_acceptance_identity.py cleanup` 规定为外部 release orchestrator 的独立 finally/post-job：orchestrator 在 dispatch 前持久化不可复用 run-id，bootstrap 先写不含 token 的 UID receipt，再请求短期 token；cleanup 以 run annotation + UID precondition 只删除本次 exact 五对象并清理最小 kubeconfig/receipt。privileged bootstrap 与 acceptance kubeconfig 分离；manager 不执行 promotion/rollback/业务 mutation。删除本地 kubeconfig不是 token revoke，ServiceAccount 删除只是 eventual invalidation；ServiceAccount/RBAC 的最终 cleanup 仍依赖外部 release orchestrator。本地 stale-runtime reaper 已实现，但只解决 runner 私有文件残留。
10. 参考 [Tekton Chains](https://github.com/tektoncd/chains) 对 build/task result、签名与供应链 provenance 的分层，本项目把 runtime snapshot 与 evidence custody 分开：JSON/sidecar只描述并校验当前 target observation，受保护 CI artifact、OIDC identity、source/change approval和输入摘要才构成外部 provenance链。SHA-256 sidecar不含密钥、签名者或 transparency log，不能冒充签名、认证或 SLSA/in-toto provenance。本机未执行真实 target-cluster acceptance，Linux-only handle/publication/dirfd/flock/reaper tests在本 Windows 主机跳过；本地 contract/mutation/static validator 不证明 kubelet/CNI/Ingress/CSI/RWX、SQL failover、OTLP backpressure、Pod kill/eviction/node failure或真实 promotion 链已验收。dirfd/no-follow/handle postcondition 已显著缩小 POSIX path substitution 窗口，但 `stat/open -> unlinkat/rmdirat` 仍不是 kernel-level conditional delete；advisory `flock` 只适用于 dedicated、同 UID、私有本地 runner volume，same-UID hostile process 不在当前保证内。TokenRequest 没有普通单 token revoke API，目标 signer header shape 仍须实机验证；本地 reaper 尚未在目标 Linux runner完成真实 SIGKILL、断电、reboot、共享 volume、跨版本演练，独立 ServiceAccount/RBAC cleanup 最终保证仍是外部运维边界，不能据此宣称完全生产就绪。


## 第五十五轮：显式 provider egress 与代理身份边界

- .NET runtime 的 [`HttpEnvironmentProxy`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Net.Http/src/System/Net/Http/SocketsHttpHandler/HttpEnvironmentProxy.cs) 说明默认 handler 会受 `HTTP_PROXY`/`HTTPS_PROXY` 等进程环境影响。本项目改为单一冻结的 `OpenAITransportDescriptor`：无代理时 `UseProxy=false`，有代理时只接受 canonical HTTP(S) authority，并禁止 URI credentials/path/query/fragment；启动、readiness、catalog 与 provider client 共享该证据。
- Kubernetes 官方 [`NetworkPolicy`](https://kubernetes.io/docs/concepts/services-networking/network-policies/) 明确同一 peer 中 namespace 与 Pod selector 取交集。仓库已把 API ingress 固定为 exact ingress controller peer，把 Worker 模型出口固定为 exact egress-proxy peer `3128/TCP`，并删除公网 `443` 与 wildcard CIDR。validator/mutation tests 防止 selector 被拆成 OR、端口被放宽或 ConfigMap 关闭强制代理。
- [OpenHands](https://github.com/OpenHands/OpenHands) 与 [kubernetes-sigs/agent-sandbox](https://github.com/kubernetes-sigs/agent-sandbox) 提供 runtime/sandbox 与 Kubernetes control-plane 的重要参考，但不能替代本项目的 provider egress admission。当前 base 故意不部署 proxy；正式环境必须由独立平台边界提供 HA、认证、provider hostname/SNI/CONNECT allowlist、审计、容量和告警，并控制 proxy Namespace 的 RBAC/admission。保留的差距是 label 不是密码学 workload identity，NetworkPolicy 只约束 L3/L4 且依赖 CNI，也不验证 TLS certificate、provider FQDN/SNI 或 CONNECT target；真实 Ingress/CNI/SNAT/`hostNetwork`/proxy/provider TLS 负向与故障切换验收仍未执行。
- target acceptance 已从名称/数量检查收紧为 live spec admission：读取目标 Namespace 的全部六个 live NetworkPolicy，拒绝额外 additive policy，严格锁定 API identity、Namespace/lifecycle、default-deny、API ingress `8080/TCP`、Worker exact proxy peer `3128/TCP`、selector/peer/port shape，并要求 API/Worker/migration 使用同一个 canonical bounded SQL CIDR；纯规则顺序漂移会先规范化。v4 还用 domain-separated `coding-agent-kubernetes-network-policy-specs/v1` canonical SHA-256 把 exact Namespace、exact 六个名称和 normalized specs 绑定到独立发布期 NetworkPolicy digest expectation。三个 SQL CIDR 即使同时改成另一个 bounded 值，也会因 live digest 与受保护 release-rendered expectation 不同而 fail closed。evidence 写入低敏 `requiredPresent`/`observedCount`/`specsSha256`，不暴露完整 spec 或 SQL CIDR；digest 不是签名、认证或 provenance。
- 本轮额外对照 [sigstore/policy-controller](https://github.com/sigstore/policy-controller)、[fluxcd/source-controller](https://github.com/fluxcd/source-controller) 与 [Kyverno](https://github.com/kyverno/kyverno)。借鉴点是不可变 digest、独立发布期 expectation、策略执行与 provenance 分层，而不是复制实现：live cluster 只提供 observation，不能生成自己的 expected digest；SHA-256 内容绑定必须由受保护 artifact custody、OIDC identity、source/change approval 才能形成外部 provenance。
- 该 snapshot 仍不证明 CNI enforcement、Ingress source identity、proxy CONNECT target、provider FQDN/SNI/TLS、SNAT、`hostNetwork` 或 service mesh 行为；真实 proxy/CNI/Ingress/provider TLS 端到端验收尚未执行。

## 第五十六轮：Credential-aware API rate limiting

1. 直接复核 ASP.NET Core 官方 [`RateLimitingMiddleware`](https://github.com/dotnet/aspnetcore/blob/main/src/Middleware/RateLimiting/src/RateLimitingMiddleware.cs) 与 [`RateLimiterOptions`](https://github.com/dotnet/aspnetcore/blob/main/src/Middleware/RateLimiting/src/RateLimiterOptions.cs)：global limiter 在 endpoint limiter 前获取 lease，`DisableRateLimiting` metadata 会在两者之前短路。项目保留 limiter 位于认证拒绝之前的顺序，确保缺失/错误凭据也被节流；同时由冻结 resolver 先做 exact source parse 与 fixed-time configured-key comparison。
2. 合法 current/next Key 使用稳定且非明文的 SHA-256 credential partition；缺失、格式错误和未配置 Key 只使用直接 remote endpoint fallback。这样 Ingress 后的无效流量不能耗尽合法调用方 quota，随机 Key 也不能制造无限 limiter 实例。resolver 结果按请求缓存，认证 middleware 不会重复解析或观察到另一个 header 状态。
3. API Key 强度合同增加 4096 UTF-8 byte 上限和单 header value 约束；重复 header、逗号合并值、Bearer/custom 混用与 `ApiKeyHeaderName=Authorization` 全部 fail closed。`/health/*` 显式绕过 global/endpoint limiter，避免 kubelet/负载均衡探针受到业务配额影响。
4. 该改进只解决单副本内合法凭据与未认证流量的 quota 隔离。deployment-wide shared Key 不是 tenant principal，fixed-window partition 不是跨 Pod distributed quota；真实 Ingress、多 API Pod、滚动发布与攻击流量下的总吞吐仍需外部验收。若要求 tenant fairness、计费或全局上限，必须引入受信授权主体与外部分布式 limiter。

## 第五十七轮：Attempt-bound Kubernetes CI evidence与GitHub Artifact custody（2026-08-24）

1. 复核GitHub官方[`actions/upload-artifact`](https://github.com/actions/upload-artifact)：v4及以上artifact不可变、hidden files默认排除、缺文件行为可配置，并返回上传归档的SHA-256；v7.0.1切换到Node 24并新增可选非归档单文件上传。仓库所有upload step已从v4.6.2 commit `ea165f8d65b6e75b540449e92b4886f43607fa02`升级到v7.0.1 commit `043fb46d1a93c77aae656e7c1c64a875d1fc6a0a`，继续使用完整SHA而不是mutable tag。
2. 对照[OpenHands automation](https://github.com/OpenHands/automation)的run history/events与[SWE-agent](https://github.com/SWE-agent/SWE-agent)的trajectory/debugging工作流：同类Agent普遍承认失败执行也需要可调查输出，但通用日志目录并不提供当前attempt、terminal state、exact file set或upload前内容稳定性的证明。本项目没有把“上传了日志”当成审计合同。
3. 新增`kubernetes_artifact_contract.py`及mutation/C# workflow contract：每次Gate先安全清理reviewed stale layout，attempt ID exact绑定`run_id/run_attempt/job`；`gate-status.json`只允许`running|failed|passed`，passed绑定完整六文件，failed绑定合法partial文件，全部terminal record包含byte length与SHA-256。symlink/reparse、hardlink、unknown entry、临时status、stale attempt、目录/status/content漂移或未绑定partial evidence全部fail closed。
4. kind cluster admission不再混入通用artifact目录：新增`kubernetes_cluster_admission_artifact_contract.py`，以独立 `coding-agent-kubernetes-cluster-admission-artifacts/v1`绑定`run_id/run_attempt/job-cluster-admission`。passed要求完整reviewed顶层evidence与至少一份递归 `kind-logs/`；failed只保留安全partial。扫描拒绝hidden path、symlink/reparse、hardlink、特殊文件和路径/深度/数量/容量越界，并逐文件绑定length/SHA-256。`admission-evidence.json`升级为`coding-agent-kubernetes-cluster-admission/v3`，新增artifact attempt、GitHub job与pre/post cleanup证据。
5. 两套workflow finalizer分别位于对应Gate之后和专用upload之前；它在`if: always()`路径把残留running转为`reason=workflow-finalization`的failed并verify。upload只在finalizer outcome success时运行，missing files为error、hidden files关闭、artifact name包含`run_id/run_attempt`。GitHub archive digest是额外传输层信号，不能替代逐文件status binding。
6. 2026-08-24 Windows manifest Gate以attempt `local-20260824-094302-8885477c`完成passed终态，离线verify与六文件length/SHA-256 audit通过；这只验证本地Windows render/schema/lint与evidence custody。checksum-pinned ShellCheck 0.11.0 后续已在 Git Bash 实际通过；Ubuntu-hosted Bash trap、GitHub upload服务、kind、目标apiserver、CNI、CSI/RWX和rollout仍需各自真实Gate，不得用本地green或skipped test替代。

## 第五十八轮：可恢复的多周期 Action–Observation 循环检测（2026-08-24）

1. 复核 Gemini CLI 固定 commit [`5411f11`](https://github.com/google-gemini/gemini-cli/blob/5411f113cafae26161b4969b0237b8e1e024e2c2/packages/core/src/services/loopDetectionService.ts) 的 deterministic loop detector：不仅检查连续相同调用，也检查周期性历史模式；本项目采用“确定性、本地、有界、无需额外 LLM 调用”的方向，但不复制其文本 chunk/LLM 辅助策略。
2. 复核 OpenHands software-agent-sdk 固定 commit [`6d38810`](https://github.com/OpenHands/software-agent-sdk/blob/6d38810359827823e62a5e1043d0d78d0bafb6de/openhands-sdk/openhands/sdk/conversation/stuck_detector.py) 的 stuck detector，以及 SWE-agent 固定 commit [`3ea751c`](https://github.com/SWE-agent/SWE-agent/blob/3ea751c087f32b16e039a2233dd6eefecef325d5/sweagent/agent/agents.py) 的 history/budget termination：共同启示是循环必须由控制面确定性终止，而不能只依赖模型自行醒悟。
3. 本项目新增 exact `ActionHash + ObservationHash` 周期检测，默认 period `2..5`、4 个完整重复，period `1` 仍由原连续重复动作 detector 处理。只有 action 相同而 observation 变化不会命中，降低合法轮询误报；成功 `ApplyTextEdits` 推进 mutation epoch，禁止跨真实源码进展拼接旧周期。
4. 每个 completed step 必须先 durable commit 再运行 detector；takeover 会从有界 step journal 重建同一窗口，并在任何新 LLM 调用或工具派发前终止以周期结尾的 session。检测事件只含固定 reason 与 period/repeat，不暴露 action、observation、secret 或文件路径。
5. 当前使用 exact durable hash，刻意不做语义归一化；因此近义改写、时间戳/随机字段变化可能漏报，但不会用激进 fuzzy matching 误杀合法进展。该能力提升的是单会话停滞恢复与预算安全，不等于真实 provider、SQL 多 Worker、容器或 Kubernetes 故障注入已经验收。
6. 同轮恢复审计修复了 step replay 的授权边界：旧逻辑会按 action 类型重放所有 completed `ApplyTextEdits`，包括 validator 在工具派发前拒绝并以 `ActionCounted=false` 记录的动作；takeover 现只重放 counted mutation，并拒绝“uncounted 但 observation 声称成功”的不一致 journal。`ActionCounted` 的合同仍严格是 budget-counter delta，不是通用 dispatched marker；这里只因通过验证的 `ApplyTextEdits` 必然推进 Writes，才可将它用于 mutation 恢复授权。`GetDiff` 已派发但不消耗任何 budget counter，因此必须持久化为 `false`。
7. 恢复层不再逐轮边校验边重放文件副作用，而是先完整预校验全部 durable rounds：action/observation 必须是当前 schema 的 canonical payload，workspace incarnation、prompt hash、validator 结果、ActionCounted、所有 budget counter、repeated/no-progress、DiffInspected/HasChanges 都从 action+observation 确定性重建并与 completion exact compare；Finish/Abort 还要求 exact internal control observation，任何 terminal round 后存在后续 completed/prepared step 都视为 journal corruption。只有整本 journal 通过后才重物化 counted file mutation，避免先执行早期副作用、再从尾部发现伪造 cursor 或控制终态。

## 第五十九轮：顶层 Reason 不再绕过停滞检测（2026-08-24）

1. 复核 Gemini CLI [`loopDetectionService.ts`](https://github.com/google-gemini/gemini-cli/blob/5411f113cafae26161b4969b0237b8e1e024e2c2/packages/core/src/services/loopDetectionService.ts)：其 deterministic tool-call key 由 tool name 与 JSON arguments 组成，不把模型叙述文本当作执行身份；同时对照 OpenHands [`stuck_detector.py`](https://github.com/OpenHands/software-agent-sdk/blob/6d38810359827823e62a5e1043d0d78d0bafb6de/openhands-sdk/openhands/sdk/conversation/stuck_detector.py) 的 repeating/alternating action-observation 检测。本项目不照搬 OpenHands 将 `thought` 纳入 action equality 的做法，因为当前顶层 `DeveloperAction.Reason` 不参与 validator、工具参数或执行结果，纳入它反而允许模型只改理由文本来规避终止门禁。
2. 新增独立 execution fingerprint：先要求 action payload 是当前 `JsonSerializer` 可往返的 canonical polymorphic JSON，再只删除根对象的 `Reason` 并计算 SHA-256。action discriminator和全部实际参数仍保留；嵌套 `TextEdit.Reason` 明确保留，因为 `DeveloperToolExecutor` 会把它汇总进最终 change metadata，属于可观察执行语义。未知字段、额外空白、非规范属性顺序或非法 JSON 都 fail closed。
3. 持久化合同保持兼容：`DeveloperSessionStepCompletion.ActionPayload/ActionHash` 与 SQL/Local store 的 `RepeatedActionCount` 继续使用完整 payload identity，不修改 schema，也不把 execution hash伪装成 durable content hash。运行时另外维护 reason-insensitive execution cursor；连续重复达到上限时仍在 validator/tool dispatch和step completion之前终止。
4. `DeveloperActionCycleDetector` 升级为 detector schema `2`。input 现在同时携带并验证 `ActionPayloadHash` 与 `ExecutionActionHash`：前者证明 durable canonical bytes 完整，后者必须从同一 payload 确定性派生；cycle identity 使用 execution hash + exact observation hash + mutation epoch。只改顶层 Reason 不会打断周期，但 observation变化或真正工具参数变化仍不会被误判为同一周期。
5. takeover 会从每个 durable canonical action重新构建完整 payload repeated cursor和 execution repeated cursor，并重建 schema-2 cycle window。若 historical journal 在当前预算下已经越过 reason-insensitive repeated limit，整本 journal 会在任何 LLM调用、工具派发和 counted mutation重物化前拒绝；恢复不能借完整 payload不同而放行。
6. 新增回归覆盖：顶层 Reason变化仍命中连续重复上限；durable `RepeatedActionCount` 仍保持 full-payload语义；交替周期在每轮 Reason不同的情况下仍于边界终止；takeover从八个 completed rounds重建周期且不再调用模型；超出 execution repeated limit的尾部journal在早期文件 mutation replay前fail closed；execution fingerprint保留 `TextEdit.Reason` 并拒绝non-canonical/unknown payload。2026-08-24本地结果：format verify通过；Debug/Release均 `0 warning / 0 error`；Unit `1549 passed / 4 skipped`；Integration `848 passed / 334 skipped`；Python `612 passed / 22 skipped / 0 failed`（634 total）；六项生产合同validator通过。真实 SQL Server多节点、Docker/mTLS、Kubernetes、GitHub Actions/OIDC/GHCR、Linux权限语义与长时间故障注入仍未在本机完成，不能据此宣称完全生产就绪。

## 第六十轮：Durable LLM replay identity 与 strict canonical response（2026-08-24）

1. reviewed manifest/report 升级为 `coding-agent-replay-contract-manifest/v2` 与 `coding-agent-replay-contract-preflight/v2`，manifest raw SHA-256 为 `38cd0c3ebd4524594823a381a1a05506b1ce261094da881a6a7300b36eb33fae`。五个 production response contract 对 action type、handler、response ID/version、parser、validator 做 exact match，不提供 wildcard 或 compatibility alias。
2. SQL preflight 新增 `AgentLlmOperations` aggregate result set，扫描 `Prepared(0)`、`Dispatched(1)`、`RawObserved(2)`、`Verified(3)` 与非法状态；`Verified` 仍需 compatibility，因为 durable cache hit 会重新解析并复核 canonical response。最小只读身份因此从六表扩展为七表。
3. `strict-json-single-object/v1` 显式固定最大深度 `64`，并以 TaskPlan、CodePatch、DeveloperAction、PatchJudgeDecision、ReviewResult canonical round-trip 测试冻结 polymorphism、enum、nullable/required-constructor 与 unknown/duplicate property 语义。
4. rollout 规则保持保守：parser/validator/response schema change 必须冻结入口、旧 Worker drain、active LLM operation 归零或受 fencing 保护地隔离，再一次性部署；禁止 relabel 历史 operation。报告只给 aggregate counters 与固定 issue/count，不暴露 prompt、key、raw/parsed response、model route或具体 incompatible tuple。
5. 该切片借鉴 Temporal/LangGraph 对 durable replay/version boundary 的原则，但只证明仓库内 LLM response replay contract；它不证明 provider exactly-once、计费 exactly-once、remote provider session identity，也不替代真实 SQL Server 多 Worker、断连和故障注入验收。

## 第六十一轮：Scoped command-approval principal 与存储层租户隔离（2026-08-24）

1. 复核 [Open SWE](https://github.com/langchain-ai/open-swe) 后采用“allowed organization/repository 与 trusted actor/custom authorization 必须显式配置”的控制面原则，但不把 webhook/GitHub actor 检查当成 durable SQL authorization。第六十一轮先把 operator credential 从无 scope shared key 升级为 `{ApiKey, Role, ProjectScopeSha256}`；当时 actor 仍由 API key digest 派生，这个轮换耦合已在第六十二轮消除。
2. 复核 [Kubernetes Agent Sandbox](https://github.com/kubernetes-sigs/agent-sandbox) 的 [Threat Model](https://github.com/kubernetes-sigs/agent-sandbox/blob/main/docs/security/threat_model.md) 后继续把 API/operator 控制面与 Worker sandbox 分离，并明确 namespace、NetworkPolicy、Pod label 或 sandbox runtime 不能单独承担 tenant authorization。pending list、detail 和 decision procedure 都在 SQL 使用 exact `ProjectScopeSha256` predicate；跨 scope UUID 对 detail/decision 表现为 not found，避免存在性枚举。
3. 继续采用 [OpenHands Software Agent SDK](https://github.com/OpenHands/software-agent-sdk) 的 confirmation policy/security analyzer 与 runtime isolation 分层思想：审批失败、analyzer 异常或身份不完整都不得降级为 Allow。但本项目不允许 LLM 风险分类覆盖 hard deny，也不采用进程内 confirmation event 作为生产 durable grant。
4. 复核 [SWE-ReX](https://github.com/SWE-agent/SWE-ReX) 的容器/远程 runtime 边界后保留结论：runtime sandbox 只约束执行面，不能替代 project-scoped RBAC、SQL one-shot consumption、lease/fencing、持久审计或外部副作用 exactly-once 证明。
5. 本轮已落地 Reader/Denier/Approver 矩阵：Reader=list/get，Denier=list/get/deny，Approver=list/get/grant/deny。actor、role 或 scope 任一变化都会改变 authorization digest；SQL 重新计算并验证 digest，终态 row 必须携带匹配 evidence。legacy `ApiKey`/`ApiKeys`、重复 Key、未知 role、uppercase/非法 scope 与运行期 options mutation 均 fail closed。
6. Kubernetes 只在 API role 注入 operator API key；role/scope 位于 API ConfigMap 作为可审查策略，Worker/shared 配置与 Worker Secret 禁止出现 operator credential。base scope placeholder 故意非法，发布 overlay 必须以 exact stable `AgentRunRequest.SourceIdentity` 计算的 canonical lowercase digest 替换；禁止使用 ProjectPath、Pod mount path 或 Worker 本地路径。
7. 第六十一轮结束时仍缺稳定独立 Actor、bounded credential window、expiry readiness drain、企业 OIDC/mTLS/PAM、双人复核、break-glass、真实 SQL Server 多租户并发/故障注入和真实集群 Secret rotation。前四项中的本地 credential 基线已在下一轮补强，但不得倒推为本轮已经具备。

## 第六十二轮：稳定 operator identity、短期窗口与到期前排空（2026-08-24）

1. 再次复核 [Open SWE](https://github.com/langchain-ai/open-swe) 当前控制面：thread 管理从 trusted run configuration 和应用生成的 follow-up attribution 获取 actor，并重新检查 allowed-organization membership，而不是从一个可轮换 secret 推断人类身份。本项目据此把 API key 降为 authentication factor，改用显式 canonical `ActorSha256`；稳定授权 principal 固定为 `{ActorSha256, Role, ProjectScopeSha256}`。
2. [OpenHands Software Agent SDK reference-only credential design](https://github.com/OpenHands/software-agent-sdk/issues/4288) 强调 durable 状态只保存 credential reference，运行时明文副本必须有边界且不是权威真相。本项目本轮没有声称实现 credential service/reference-only delivery，但先把 operator API key 限制在 UTC `[NotBeforeUtc, ExpiresAtUtc)`，生命周期 15 分钟至 24 小时，并在请求缓存命中时重新检查 expiry，避免长请求继续使用过期凭据。
3. [Kubernetes Agent Sandbox Threat Model](https://github.com/kubernetes-sigs/agent-sandbox/blob/main/docs/security/threat_model.md) 把认证授权的用户/控制面、受信 controller/router 与不受信 sandbox workload 分成独立边界。本项目继续只向 API role 注入 operator credential，Worker/shared/migration 禁止出现 operator 配置；namespace、NetworkPolicy、Pod label 或 sandbox runtime 不能替代 project-scoped SQL authorization。
4. 同一 Actor 的 rotation credential 必须保持 exact role/scope；current/next Key 共存时 actor、`command-approval-operator-authorization/v1` digest 与 rate-limit partition 保持稳定，审计主体不再随 secret rotation 漂移。该轮的启动校验当时还会把同一 Actor 的新 role/scope binding 错判成 rotation drift；这个过度限制已在第六十三轮移除。非 canonical Actor、重复 Key、非 UTC窗口、900 秒以下或 86400 秒以上生命周期、未生效/已过期凭据均拒绝。
5. 每个配置 project scope 必须有 active `Approver` 连续覆盖 `CredentialExpiryWarningSeconds`；Production/Kubernetes 固定 900 秒。运行中最短 coverage 进入 warning horizon 时 readiness 为 `Degraded`，归零或无 active credential 时为 `Unhealthy`；聚合 `/health/ready` 对两者都返回 `503`，使 API Pod 在真正失去审批能力前先 drain。overlapping next credential 可把 coverage 连续延长并维持 `Healthy`。
6. Kubernetes base 在该轮把 credential `0` 的 `ApiKey`、`ActorSha256`、`NotBeforeUtc`、`ExpiresAtUtc` 分别从 API Secret 注入，role/scope 继续作为可审查 ConfigMap policy；production validator 当时 exact 检查四个 env/Secret key、900 秒 warning、API-only placement 与 legacy setting rejection，并新增删除/错绑/Worker 注入 mutation tests。第六十三轮已把当前合同扩展为五个 required Secret 字段和一个 optional revocation 字段。
7. 当前仍未完成企业 OIDC/mTLS/PAM、runtime-minted token、reference-only secret service、自动撤销、双人审批、break-glass、真实 Secret-store/Kubernetes rotation、真实 SQL Server 并发/failover/network partition。bounded API-key window 是生产基线，不是企业身份集成已经完成的证明。

## 第六十三轮：显式 credential instance、rollout revocation 与多授权绑定（2026-08-24）

1. 本轮把 GitHub 对照固定到 Open SWE commit [`7d534ce1899733ffa67f073d04eff1c9e4df54db`](https://github.com/langchain-ai/open-swe/tree/7d534ce1899733ffa67f073d04eff1c9e4df54db)。其 [`github_token.py`](https://github.com/langchain-ai/open-swe/blob/7d534ce1899733ffa67f073d04eff1c9e4df54db/agent/utils/github_token.py) 将用户 token cache 隔离为 `(thread_id, principal)`，设置 60 秒 expiry skew 与 24 小时进程内 cache cap；[`github_app.py`](https://github.com/langchain-ai/open-swe/blob/7d534ce1899733ffa67f073d04eff1c9e4df54db/agent/utils/github_app.py) 又按 installation/repository/permission scope 缓存短期 GitHub App token，并在上游 expiry 前 10 分钟停止复用。这里采用的是“credential instance、principal、authorization scope 与有效期必须分别建模”的原则，不照搬其 Python 进程内 cache。
2. 同一固定 commit 的 GitHub 调用路径把 `401` 视为 stale/revoked token 信号：缓存会失效并重新解析，或明确要求重新认证，而不是继续复用已缓存 secret。workflow push approval API 还同时绑定 authenticated session subject、thread ownership 与 exact workflow fingerprint。这个参考加强了本项目的 fail-closed 方向，但不代表 Open SWE 或本项目已经对所有外部副作用提供透明重试、exactly-once 或 central revocation。
3. Kubernetes Agent Sandbox 对照固定到 commit [`2fd412d55ecae90861a101a5424a75473de97c36`](https://github.com/kubernetes-sigs/agent-sandbox/tree/2fd412d55ecae90861a101a5424a75473de97c36)。其 [`Threat Model`](https://github.com/kubernetes-sigs/agent-sandbox/blob/2fd412d55ecae90861a101a5424a75473de97c36/docs/security/threat_model.md) 明确 trusted controller/router 与 untrusted workload 的边界，workload 默认不得访问 Kubernetes API，并过滤系统保留 metadata 防止租户伪造。本项目继续只向 API role 注入 operator credential；Worker、shared config、migration 与 workload 不能获得 operator secret，也不能用 namespace、NetworkPolicy、Pod label 或 sandbox runtime 代替 SQL exact-scope authorization。
4. 当前 operator 身份合同被拆成四层：`ApiKey` 是 authentication factor；独立生成且全配置唯一的 canonical `CredentialIdSha256` 是 credential instance；`ActorSha256` 是稳定 principal；`AuthorizationSha256(actor, role, scope)` 是 authorization binding。credential ID 明确禁止从 API key 派生。相同 actor/role/scope 的 current/next 轮换 credential 使用不同 credential ID，但 authorization digest 与 rate-limit partition 保持稳定。
5. 删除了“同一 Actor 只能有一个 role/scope”的错误限制。同一企业主体现在可以合法持有多个 Reader/Denier/Approver 与 project-scope binding；只有声称属于同一 authorization binding 的 credential rotation 才必须保持 exact actor/role/scope。重复 API key、重复 credential ID、非法 digest、未知 role 或不完整 tuple 仍在启动时 fail closed。
6. 新增 optional `RevokedAtUtc`，credential 有效终点统一为 `min(ExpiresAtUtc, RevokedAtUtc)`。撤销时刻必须是 UTC、晚于 `NotBeforeUtc` 且不晚于 expiry；请求即使已命中 credential cache，到撤销时刻也会重新 fail closed。Approver coverage/readiness 使用同一 effective end：scheduled revocation 会提前缩短 coverage 并触发 drain，已撤销 credential 不计 active coverage。health data 暴露 revoked 与 scheduled-revocation 低基数计数。
7. operator API 只接受专用 `X-Agent-Command-Approval-Operator-Key` Header；请求只要出现任何 `Authorization` Header 就判 invalid，即使 Bearer 中恰好放入合法 operator key 也不接受，避免 ambient proxy/middleware credential 与高权限审批面混用。
8. Kubernetes 当前合同是五个 required Secret 字段（`ApiKey`、`CredentialIdSha256`、`ActorSha256`、`NotBeforeUtc`、`ExpiresAtUtc`）加一个 optional `RevokedAtUtc`，role/scope 仍位于可审查 ConfigMap policy。紧急撤销通过新 immutable/versioned Secret 与 rollout 完成；active Secret 不创建 revocation key。validator/mutation 覆盖 required/optional 错绑、`optional: false`、Worker 泄露与 occurrence 漂移。
9. 这一轮准确边界是 rollout-based explicit credential-instance revocation baseline，加上 revocation-aware readiness drain、enterprise-compatible multi-binding principal model 与 dedicated-header-only authentication。仍未完成 central/dynamic revocation introspection、企业 OIDC/mTLS/PAM、runtime-minted token、双人审批、break-glass、真实 Secret-store/Kubernetes rollout，以及真实 SQL Server 并发、failover 与 network partition 验收。

## 第六十四轮：模型目录共享刷新 deadline 归一化（2026-08-24）

1. 最终 Release Unit Gate 暴露了一个只在同步阻塞 `/models` refresh 与晚加入 caller 竞态下出现的问题：共享 refresh 已由内部 hard deadline 取消，但完成路径可能把内部 `TaskCanceledException`/`OperationCanceledException` 直接泄漏给 caller，而公开模型目录合同要求依赖超时统一表现为 `TimeoutException`，以便 configured-model fallback 保持确定性。
2. `OpenAIModelCatalogService` 现在区分 caller cancellation 与共享 refresh 的内部 deadline cancellation。只有调用方自己的 token 被取消时才保留 `OperationCanceledException`；共享 refresh controller 已发出 deadline cancellation 时，所有观察者都收到带 inner exception 的统一 `TimeoutException`。这不会释放仍未物理 settlement 的 provider work，也不会把 caller-only cancellation 错判为依赖超时。
3. timeout 构造集中到单一 helper，`RefreshCancellationController` 显式暴露内部 cancellation 状态，避免 soft-timeout publication、bounded read 与 late joiner 使用不同异常语义。目标竞态测试连续执行 25 次均通过；随后修复后的完整 Unit 为 `1576 passed / 4 skipped / 0 failed`。
4. 本轮只证明进程内 shared-refresh、hard-deadline、single-flight 与 fallback 异常合同；没有模拟真实 OpenAI endpoint、代理半开连接、DNS/TLS 故障、跨 Pod cache 协调或长时间线程池耗尽，不能把本地 fake handler 回归描述成外部模型服务生产验收。

## Evidence compatibility / provenance 参考补充

archive evidence 继续参考官方 [in-toto Attestation](https://github.com/in-toto/attestation) 与 [SLSA verifier](https://github.com/slsa-framework/slsa-verifier) 的显式 evidence type/version、trusted identity 与 policy-driven verification；共享 HMAC 与 policy hash pin 仍不等于公开签名、transparency log 或 SLSA provenance。

writer-artifact compatibility admission 进一步参考：

- [The Update Framework specification](https://github.com/theupdateframework/specification)：key/metadata validity、expiry、revocation 与 rollback/freeze resistance；
- [DSSE](https://github.com/secure-systems-lab/dsse)：pre-auth encoding/domain separation；
- [Sigstore protobuf specifications](https://github.com/sigstore/protobuf-specs) 与 [root-signing](https://github.com/sigstore/root-signing)：public trust material、trusted-root rotation 与 offline signing boundary；
- [in-toto Attestation](https://github.com/in-toto/attestation) 与 [SLSA verifier](https://github.com/slsa-framework/slsa-verifier)：typed statement、trusted identity 与 policy-driven verification。

本项目没有照搬上述 wire format，也不声称 TUF/DSSE/Sigstore/in-toto/SLSA compatibility。writer compatibility policy 与 target-environment attestation 使用彼此独立的自定义 schema/domain，均采用 detached ECDSA P-256/SHA-256 IEEE-P1363 signature、SHA-256 pinned SPKI trust bundle 与 `SHA-256(SPKI)` key ID；前者执行 key/policy revocation和 policy/trust-bundle floors，后者执行 key/attestation revocation、最长 7 天生命周期、bundle 内 minimum attestation sequence 与 external attestation/trust-bundle floors。签名输入是自定义 length-prefixed domain-separated encoding，不是 DSSE/in-toto wire format。runtime 只持 public SPKI，private key 留在 offline/release signing boundary。若受保护控制面不能独立保管 minimum sequence floors，整套发布物仍可能被整体回滚，因此不能宣称硬件级或独立 durable anti-rollback。

## 第六十五轮：SQL-backed request-time operator credential revocation（2026-08-24）

1. 再次用远端 HEAD 复核 GitHub 参考：Open SWE 仍为 `7d534ce1899733ffa67f073d04eff1c9e4df54db`，Kubernetes Agent Sandbox 仍为 `2fd412d55ecae90861a101a5424a75473de97c36`，与第六十三轮固定 pin 一致。继续采用其“credential/principal/scope 分离”和“trusted control plane 与 untrusted workload 分层”的原则，但撤销权威与审计仍由本项目 SQL 合同承担。
2. 新增 append-only `agent.AgentCommandApprovalOperatorCredentialRevocations` ledger、bounded query procedure 与 idempotent revoke procedure。query 输入只接受 1–100 个唯一 canonical credential ID；revoke receipt 由 credential ID、reason code 与 revoking actor 构成，SQL 生成 sequence/time。exact replay 返回 `AlreadyRevoked=1`，不同 immutable receipt 以 SQL `51302` fail closed。
3. 权限边界拆成三类：`coding_agent_command_approval_operator` 只能 query；`coding_agent_command_approval_security_admin` 只能 revoke；`coding_agent_runtime` 两者都不能执行；三类身份都不能直接读写 ledger。API/Worker 不获得 security-admin 凭据，Worker 也不获得 operator revocation 配置或连接。
4. Production enabled operator 强制 `CredentialRevocationMode=SqlServer`；`ConfigurationOnly` 仅允许非 Production。每个 operator HTTP 请求在认证阶段读取 central ledger，同一请求共享查询 Task、不跨请求缓存。centrally revoked credential 立即成为 `401`；SQL timeout/unavailable、严格双结果集协议漂移或 process-local high-watermark 回退统一为 `503`，startup validator 与 readiness 同步 fail closed。
5. high-watermark 能发现一个存活 API 进程观察到的 ledger 回退，但它不是硬件、HSM、WORM 或外部受信 monotonic state；重启进程会丢失该本地基线。因此 runbook 明确禁止以自动清零或重启规避告警，并把外部不可回滚 custody 与真实 restore 演练保留为未完成项。
6. 本地 command-approval 定向回归为 65 passed / 13 skipped；SQL source 合同为 10 passed / 1 skipped，权限合同为 7 passed / 8 skipped，schema 合同为 1 passed / 6 skipped。skip 全部对应当前环境没有真实 SQL Server 的行为/mutation 验收，不能描述为真实 SQL failover、network partition 或 role enforcement 已通过。
7. 第六十三轮“仍缺 central revocation”的结论已由本轮 supersede。仍未完成企业 OIDC/mTLS/PAM、自动签发、双人审批、break-glass、硬件/外部可信 anti-rollback、真实 SQL Server failover/network partition、多 API Pod 即时撤销，以及真实 Kubernetes Secret rollout/Ingress/GitHub Actions 验收。

## 第六十六轮：Replay preflight 依赖绑定去全局计数（2026-08-24）

1. SQL-backed operator revocation 为 `Program.cs` 增加了两个与 replay writer compatibility 无关的 `TimeProvider` 注入点，暴露出 Replay preflight 旧合同把整个文件中的 `sp.GetRequiredService<TimeProvider>()` 固定为 4 次。该全局计数会因无关安全功能扩展而误报，并让 101 个 mutation 用例先撞到同一个错误，掩盖各自应验证的 fail-closed 分支。
2. 本轮移除这个全文件 TimeProvider 次数假设，改为分别绑定 `SqlServerActionJournalRepository` 与 `SqlServerDurableOperationStore` 注册尾部的 exact dependency sequence：`AgentWriterArtifactCompatibilityPolicy -> TimeProvider`，同时保留 writer identity 与 compatibility policy 的既有数量合同。无关 DI 扩展不再改变 replay 合同，两个 durable store 任一改回 `TimeProvider.System` 或漏注入仍会 fail closed。
3. 新增 repository/store 两个定向 mutation 测试；最终 Python discovery 为 643 passed / 0 failed / 22 skipped（665 total）。Windows Kubernetes Gate 同轮重新生成 attempt-bound artifact `d74dc777eaa44f858dbf9088c40aaeef`，kubeconform 22 valid / 0 invalid / 0 errors / 0 skipped，KubeLinter passed。
4. 这项修复提高的是静态生产门禁的抗无关代码漂移能力，不是 SQL Server、Docker、目标 Kubernetes、GitHub Actions/OIDC 或外部 anti-rollback 的真实运行时验收。

## 第六十七轮：Repository text hygiene / NUL fail-closed Gate（2026-08-25）

1. 2026-08-25 复核同类 GitHub Coding Agent 的仓库门禁：SWE-agent 的 [pre-commit 配置](https://github.com/SWE-agent/SWE-agent/blob/main/.pre-commit-config.yaml)启用 `mixed-line-ending`、`check-symlinks`、large-file 与 merge-conflict 检查；Aider 的 [pre-commit workflow](https://github.com/Aider-AI/aider/blob/main/.github/workflows/pre-commit.yml)对 all files 运行其 [hook 集合](https://github.com/Aider-AI/aider/blob/main/.pre-commit-config.yaml)；OpenHands 的 [CI workflow](https://github.com/OpenHands/OpenHands/blob/main/.github/workflows/ci.yml)采用只读默认权限、明确并发语义与分层测试矩阵。本项目吸收“文本/链接问题必须在完整构建前确定性失败”和“发布只能依赖 quality gate”的原则，但没有照搬外部 hook runtime：新增 Gate 只用 Python 标准库，避免 restore 前再引入网络和插件供应链。
2. 审计发现 `CommandApprovalOperatorCredentialResolver.cs` 的 authorization-hash domain separator 在源码中含 3 个真实 NUL byte。运行时意图本来就是 NUL 分隔，本轮改成可审查的 C# `\0` escape；编译后的 preimage 语义不变，但源码不再被 Git/编辑器误判为 binary，也不会绕过普通文本 diff。`.codex-cleanup-targets.txt` 同时正规化为 LF。
3. 新增 `validate_repository_text_hygiene.py`：按稳定顺序且不跟随链接遍历第一方文本，拒绝 UTF-8 BOM、NUL、CR/CRLF、invalid UTF-8、候选 symlink/junction、遍历目录 symlink/junction、非 regular file 与大于 16 MiB 的候选；明确剪枝 generated/cache 目录。稳定 read 绑定 lstat/open/fstat/post-lstat identity，避免把扫描期间替换的文件当作已验证输入。
4. Production CI 与 release quality-gate 都在 checkout 后、SDK 安装和 restore 前运行 exact command。C# workflow contract 固定 command 唯一性和顺序；release validator 与 mutation tests 拒绝删除 Gate 或把它移到 restore 之后。定向 Python 测试覆盖 BOM、NUL、CRLF/lone CR、invalid UTF-8、ignored directories、Dockerfile/dotfile、symlink，以及“历史缺 final LF 当前允许”的显式兼容边界。
5. 本轮故意没有批量给所有历史文件补 final LF：vendored Kubernetes schema、lock/runtime snapshot 和部分受摘要固定资产需要独立内容升级与 digest review。新增 Gate 先封死最危险且不改变既有受固定字节资产的四类问题：non-UTF-8、BOM、NUL 和 CR；所有本轮修改文件仍满足 UTF-8 no-BOM、LF-only、no-NUL、final LF。
6. 这项 Gate 提高的是仓库输入完整性、review 可见性和 CI fail-fast，不是生产基础设施验收。真实 SQL Server role/failover/network partition、外部不可回滚 high-watermark custody、Docker lifecycle/mTLS、目标 Kubernetes CNI/CSI/RWX/Secret rollout、GitHub Actions/OIDC/GHCR 仍必须以独立真实证据完成。

## 第六十八轮：Event Archive 空目标恢复与独立运维身份（2026-08-25）

1. 继续对照官方 GitHub 项目： [Litestream](https://github.com/benbjohnson/litestream) 把自身定位为独立 SQLite disaster-recovery 工具并保留 restore fuzz tests；[restic](https://github.com/restic/restic) 明确把 restore 指向独立 target，并将 repository `check`、data verification 与 restore 后 `--verify` 分开；[WAL-G PostgreSQL 文档](https://github.com/wal-g/wal-g/blob/master/docs/PostgreSQL.md) 的 `backup-fetch` 要求目标目录路径，删除默认 dry-run、必须显式 `--confirm`；[pgBackRest](https://github.com/pgbackrest/pgbackrest) 把 delta/force 作为显式危险恢复模式并对 destination identity 做额外约束。本项目吸收“恢复是独立操作、目标和危险模式必须显式、恢复后要验证、删除不能因备份存在而自动授权”的原则，但没有声称与这些数据库工具的 WAL/PITR/增量语义等价。
2. Agent 侧继续参考 [OpenAI Codex](https://github.com/openai/codex) 的 sandbox/approval 边界、[OpenHands](https://github.com/OpenHands/OpenHands) 的 runtime 隔离和 [SWE-agent](https://github.com/SWE-agent/SWE-agent) 的容器化执行环境：高权限 restore executable 不进入 API/Worker runtime image，只由 production CI 发布到独立 operations artifact，并使用独立身份和 secret 注入。
3. 新增 `CodingAgent.EventArchiveRestore`。`CodingAgent.EventArchive` 本身继续只读；restore 只接受 File-provider archive -> 新 File 目录，或 SqlServer-provider archive -> marker-bound 空隔离数据库。工具拒绝 target/evidence overwrite、路径 overlap、direct key/connection/marker、archive/evidence 相同 key material、跨 provider、系统库、数据库名漂移、非空表和高权限 SQL identity。
4. target mutation 前先运行正式 archive verifier；随后独立 reader 完整读取一遍，写 target 时第三次完整读取。File 在 staging 中 strict readback 后同父目录原子 publish；SQL 使用 `Serializable` transaction、`TABLOCKX,HOLDLOCK` 空表锁、参数化 insert，并在事务内 strict readback/semantic compare 后 commit。Job/Event count 与 keyed semantic aggregate 任一漂移都 fail closed。
5. 新增 `deploy/sql/event-archive-restore-target.sql`：专用 marker table 与 `coding_agent_event_archive_restore` role 只获得 marker SELECT、Jobs/Events SELECT/INSERT，并显式拒绝 UPDATE/DELETE/ALTER/ownership/schema/database DDL。脚本故意不在父层 `DENY CONTROL`，因为 SQL Server covering-permission DENY 会压制必要 child grant；也不再使用 SQL Server 不存在的 database-wide `IMPERSONATE ANY USER`。executable 使用 current user token、`HAS_PERMS_BY_NAME`、EngineEdition-aware LOGIN scan、table/column/database/schema/object permission checks 与 exact role membership，拒绝实际拥有 CONTROL/ALTER/EXECUTE/user-or-login impersonation、column mutation、extra role 或 privileged role 的身份。该 runtime check 不替代生产权限继承、module signing、ownership 与 SQL Audit。
6. 初版在 commit 前写用途隔离 HMAC receipt、commit 后独立读取 committed target并绑定 sibling receipt 原始 SHA-256；第七十二轮先升级为 policy-bound receipt v2/evidence v3，第七十四轮再升级为 `coding-agent-event-archive-restore-prepared-receipt/v3`、`coding-agent-event-archive-restore-evidence/v4` 与 checker `/v4`，同时绑定 strict runtime-policy expectation 与 pinned signed runtime-observation。legacy receipt v1/v2、evidence v1/v2/v3 只保留只读验证，prepared receipt 仍只证明 commit 前计划，不是 restore 成功信号。
7. target commit/publish 与 final evidence publication 仍非原子。`recover-evidence` 只在 final evidence 不存在时，用独立 `coding_agent_event_archive_restore_recovery` SELECT-only SQL identity 重新完整验证 archive、认证 current v3 receipt、只读扫描 committed target 并 exact compare，随后发布 `recovered-post-commit-readback` v4 evidence。恢复前后 archive、target、receipt、current recovery policy、DSSE 与 trust-bundle raw hash 必须不变；禁止覆盖 evidence、复用 receipt 或向非空目标盲目重跑。该证据不证明原始 commit 时间、期间无篡改、单一原子事务、observer 正确性、实际 runtime enforcement、KMS/WORM、HA 或 RTO/RPO。
8. File 与 SQL integration tests 后续持续扩展；当前准确数字以本文“验证快照”和实际命令输出为准，不沿用本轮早期历史计数。production CI 已设置 mandatory SQL Server 2022 service，因此必须查看具体 CI run 的零 skip 结果；本地静态脚本合同和 compile green 不等于生产 SQL role/failover/network-partition/KMS/WORM/RTO/RPO 验收。

## 第六十九轮：Restore artifact 最小依赖闭包与发布验证（2026-08-25）

1. 复查 production publish 发现，原 restore project 直接引用 archive executable，而 archive executable 又引用 API executable；因此“未复制进 API/Worker Docker image”并不足以证明独立 restore artifact，实际 publish 会携带 `CodingAgent.Api`、`appsettings*`、`App_Data`、static web assets、Application/Infrastructure、OpenTelemetry、Semantic Kernel/OpenAI 等整套 runtime surface。
2. 继续借鉴 [restic](https://github.com/restic/restic) 的 `cmd/restic` 与内部 repository/restore package 分层、[Litestream](https://github.com/benbjohnson/litestream) 的独立 CLI/restore 组件边界，以及 [WAL-G](https://github.com/wal-g/wal-g) 把命令入口与 backup/restore 实现分层的做法；本项目只吸收“薄 CLI + 可复用核心库 + 独立发布面”的工程原则，不声称与其存储格式、WAL/PITR 或恢复语义等价。
3. 新增 `CodingAgent.EventRetention.Core` 与 `CodingAgent.EventArchive.Core`，把 retention/archive format、membership、planner、creator、crypto、verifier 和 File source 等共享逻辑从 CLI-only Program/Command/SQL/custody 层分开。`AgentJobSnapshot` / idempotency 持久化合同下沉到 Domain。restore 现在只引用 Domain、Archive.Core 和 SqlClient，传递闭包只再包含 Retention.Core，不再引用 API 或旧 archive executable。
4. 新增 fail-closed `validate_event_archive_restore_artifact.py`：拒绝 root/payload link、非 regular file、超过 4096 files 或 512 MiB、`.exe`、`appsettings*`、`App_Data`、static web assets、sibling deps/runtimeconfig、未审查的一方文件，以及 API/Application/Infrastructure、旧 archive/retention CLI、ASP.NET、Semantic Kernel/OpenAI/OpenTelemetry deps。它还验证 published help、SQL provisioning role 和 canonical filename-only SHA-256，并在 report 不存在且全部 clean 后原子写 `validation-report.json`。
5. Production CI 已把 validator 放在 restore publish 后、mandatory SQL tests 前。C# workflow contract 固定 publish/validator/SQL-test 顺序、canonical checksum、Core/restore project 引用边界与 runtime Dockerfile exclusion；Python mutation tests覆盖 API/runtime 注入、deps-only forbidden dependency、first-party drift、SQL drift、stale report 与 symlink。
6. 2026-08-25 全新本地 publish 复现为 56 files / 27 libraries / 13,478,811 bytes，first-party libraries 只有 `CodingAgent.Domain`、`CodingAgent.EventRetention.Core`、`CodingAgent.EventArchive.Core`、`CodingAgent.EventArchiveRestore`。该结果证明本地发布文件树和 deps closure 不再被 API/runtime 污染；`validation-report.json` 仍不是 provenance、签名、KMS/WORM、真实 SQL 权限/HA、RTO/RPO 或灾备验收。

## 第七十轮：Restore artifact 隔离证明发布与 transient custody（2026-08-25）

1. 继续复核 GitHub 官方 [`actions/attest`](https://github.com/actions/attest) 与 [`gh attestation verify`](https://github.com/cli/cli/tree/trunk/pkg/cmd/attestation/verify) 的实现边界：custom predicate 必须在生成和验证两端显式使用同一 predicate type；GitHub CLI 默认 provenance 验证不能替代本项目的 custom predicate identity。固定的 `actions/attest` v4 source 还确认 checksum manifest 的 512 KiB 上限和 bundle output，本项目把这些约束写进 fail-closed publication parser，而不是依赖 action 隐式行为。
2. build/test job 不再持有 OIDC/attestation 权限。它只在 default-branch `push` 且全部 Gate 成功后上传 1-day staging，并输出 immutable artifact ID/digest；受保护 `production-artifact` environment 的独立 job 才拥有 `id-token: write` 与 `attestations: write`，按 ID 下载且 digest mismatch 为 error。
3. 新增 `event_archive_restore_publication.py`：两阶段 prepare/finalize/verify 绑定 exact repository、source commit/ref、workflow ref/SHA、run ID/attempt、environment、source artifact ID/digest、restore validation report 与全部 payload subjects。strict JSON 拒绝 duplicate/extra/missing member，文件扫描拒绝 symlink/reparse/hardlink/special file 和静默 traversal failure，bundle 要求 LF-only、final LF、无 BOM/NUL/CR、单 DSSE signature。
4. `actions/attest` 使用 repository-scoped custom predicate URL和 canonical `subjects.sha256`。生成后先由仓库脚本复核 statement/predicate/subject/metadata，再由 `gh attestation verify` 绑定 repository、signer workflow/digest、source digest/ref、custom predicate type并拒绝 self-hosted signer；只有密码学校验成功才上传 durable publication。`publication.json` 明确保留 `signatureVerifiedByPublicationScript=false`，避免把结构校验误报为签名验证。
5. 独立 cleanup job 只有 `actions: write`、无 checkout，attestation 成功或失败后都按 immutable ID 删除 staging；仅 `204/404` 通过，1-day retention 作为取消/平台异常兜底。Kubernetes production validator 同时从“整个 workflow 的 upload 次数”改为 job/step scoped contract，并对全部 `actions/upload-artifact` reference 做统一 immutable pin 校验，避免无关 restore upload 再次掩盖 Kubernetes mutation 的目标错误。
6. 本地专项验证覆盖 synthetic bundle、duplicate JSON、identity/subject/predicate drift、symlink/reparse 边界和 workflow permission/order；actionlint 与 C# contract 固定 custom predicate、最小权限、crypto verify-before-upload 和 cleanup。当前仍没有真实 GitHub-hosted OIDC/attestation run，因此本轮只证明仓库内 publication 与静态编排 fail closed，不证明 GitHub environment protection、Fulcio/Rekor、artifact API 删除、KMS/HSM/WORM 或生产 restore 已验收。

## 第七十一轮：官方 Agent runtime/durable execution 复核与 SQL 原生权限验收（2026-08-25）

1. 继续复核官方 [OpenAI Codex](https://github.com/openai/codex) 的 sandbox、approval 与 `shell_environment_policy`：文件系统/网络隔离、命令批准和环境继承是相互独立的控制面，生产运行不能把 `danger-full-access`、`approval_policy=never` 或默认继承环境当作安全边界。当前 restore evidence 证明 committed target 语义，不证明实际 sandbox mode、approval policy、环境 allowlist、setup-only secret 清除、只读 mount、egress policy、runtime image 或二进制 digest。
2. 官方 [OpenHands](https://github.com/OpenHands/OpenHands) run history、[SWE-agent](https://github.com/SWE-agent/SWE-agent) trajectory 与 [SWE-ReX](https://github.com/SWE-agent/SWE-ReX) runtime separation 可补充运行历史、调试/replay 和 agent/runtime 分离；官方 [LangGraph](https://github.com/langchain-ai/langgraph) durable execution 强调 stable thread/checkpoint 与副作用幂等。它们都不能替代 prepared receipt、commit 后 committed-target readback 和 authenticated evidence，也不能把文件 receipt、SQL/file commit 与 evidence publication 变成跨系统原子事务。本文不据此承诺任何 wire-format、checkpoint、trajectory、runtime API 或 deployment 兼容性。
3. 官方 [Kubernetes Agent Sandbox](https://github.com/kubernetes-sigs/agent-sandbox) 提供 `Sandbox`、`SandboxTemplate`、`SandboxClaim`、池化和 `RuntimeClass` 集成方向，但官方仍把 API 标为早期阶段。当前不直接引入其 CRD；先保留本项目已审查的 Kubernetes 合同，并把 Sandbox UID/Pod UID、ServiceAccount、RuntimeClass、image digest、NetworkPolicy/Pod Security/resource limit 与持久卷/object generation 作为未来 machine-verifiable runtime identity 输入。
4. 本轮先落地最小且可验收的权限改进：`EventArchiveRestoreSqlServerTests.SqlRecoveryIdentity_NativeSqlPermissionsRejectMutationAndDdlWithoutChangingInputs` 使用真正的 recovery login，直接向 marker、`AgentJobs`、`AgentJobEvents` 发起 `INSERT`/`UPDATE`/`DELETE`/`ALTER`，并尝试 database `CREATE TABLE`；测试要求 SQL Server 原生返回 permission-denied error，并核对 archive、数据库 semantic hash、prepared receipt 与 final evidence hash 不变。`ProductionWorkflowContractTests` 固定该测试必须留在 mandatory SQL、零 filter、`CODING_AGENT_REQUIRE_SQL_TESTS=true` 的生产 Gate 中。当前主机无 SQL master connection，因此这里只证明测试和 CI 合同已落地，尚未取得真实 SQL 执行通过证据。
5. 本轮提出的第一项下一优先级——把 runtime/image/sandbox/environment/egress policy digest 绑定到 prepared receipt 和 final evidence——已由第七十二轮完成代码级绑定；sentinel secret、只读 mount、deny-by-default egress、可信 workload identity/attestation 验证仍未现场完成。第二项仍是在目标 Kubernetes/SQL 环境执行 Pod kill、node drain、controller restart、commit acknowledgement 丢失、并发 recovery、旧 worker fencing、Always On read-only routing/failover 与 PVC/object-store 暂时不可用的 crash matrix。trajectory、checkpoint、静态 manifest、operator-supplied digest 或 synthetic evidence 都不能替代这些真实基础设施结果。

## 第七十二轮：Restore runtime-policy 绑定与可信 attestation 边界（2026-08-25）

1. 继续复核官方 [OpenAI Codex exec policy](https://github.com/openai/codex/tree/main/codex-rs/execpolicy) 与 [Linux sandbox](https://github.com/openai/codex/tree/main/codex-rs/linux-sandbox)：命令批准、文件系统 sandbox、网络策略和 shell environment 是独立控制面；只在 evidence 中写入一个“sandbox digest”不能证明这些控制实际生效。官方 [OpenHands self-hosting](https://github.com/OpenHands/OpenHands/blob/main/docs/SELF_HOSTING.md) 与 [SWE-ReX](https://github.com/SWE-agent/SWE-ReX) 进一步支持把 agent logic、runtime/backend 与 operations deployment 分开。本项目因此不把 restore evidence 扩展成自称“测量了 runtime”的伪 attestation，而是明确记录其来源是 operator/controller claim。
2. 供应链侧复核 [in-toto Statement v1](https://github.com/in-toto/attestation/blob/main/spec/v1/statement.md)、[Sigstore Cosign verify-attestation](https://github.com/sigstore/cosign/blob/main/doc/cosign_verify-attestation.md)、[SLSA verifier](https://github.com/slsa-framework/slsa-verifier)、[GitHub actions/attest](https://github.com/actions/attest) 与 [OCI Image Spec descriptor](https://github.com/opencontainers/image-spec/blob/main/descriptor.md)。吸收的核心不是“多存几个 hash”，而是把 subject digest、predicate/schema、certificate/OIDC issuer、workflow/source/builder identity 与外部 expected value 分开验证；operator-supplied digest claim 不等于 signed provenance，更不等于目标 runtime measurement。
3. 新增 strict detached `coding-agent-event-archive-restore-runtime-policy/v1`：绑定 image、tool artifact、sandbox、environment、egress、workload identity、policy attestation 七个 canonical uppercase SHA-256，限制 64 KiB、UTF-8/LF、无 BOM/NUL/CR，duplicate/unknown/missing member 与非 regular/reparse/overlap path 全部 fail closed。evidence 同时记录 raw bundle SHA-256 与 canonical claims SHA-256，防止相同 claims 下的 byte-level replacement 被忽略。
4. 本轮当时先完成 policy-only 合同：所有新 `restore` / `recover-evidence` 强制 `--runtime-policy`，direct 三次、recovery 两次 byte-stability；prepared receipt `/v2`、evidence/check `/v3` 现已成为历史只读 schema。第七十四轮把 current writer/recovery 升级为 observation-bound receipt `/v3` 与 evidence/check `/v4`；只有 receipt `/v3` 可启动新的 evidence recovery。
5. `EventArchiveRestoreCommandTests` 当时新增 malformed/missing/unknown/duplicate/lowercase bundle、same-claims raw byte drift、evidence runtime field tamper、direct/recovery pass count、不同 recovery runtime、legacy compatibility 与 exact sibling schema tests；第七十四轮继续补 signed observation、trust pin、revocation/expiry、sequence anti-rollback、policy mismatch 与 reparse tests。SQL integration 合同同步传入 policy/observation，并继续要求真实 SQL identity/permission 行为。当前本机无 SQL master connection，因此任何 skipped SQL case 仍不能算 runtime、permission、HA 或 recovery 生产验收。
6. 本轮确认的边界仍保留：policy bundle 只是 expectation，不证明指定 OCI image 实际被 admission、sandbox/read-only mount/secret stripping/deny-egress 生效、workload identity 可信或 `policyAttestationSha256` 已由受信链验证。第七十四轮加入 signed observation 后，只把“自声明 digest”提升为“pinned organizational key 对 short-lived statement 的签名”；真实 observer 正确性、目标集群 enforcement 与 negative tests 仍需独立验收。

## 第七十三轮：CI-native checksum-pinned actionlint Gate（2026-08-25）

1. 参考官方 [rhysd/actionlint](https://github.com/rhysd/actionlint)，新增 `tools/ci/lint_github_actions.sh`，并把它接入 production CI 与 release 的 quality job；workflow lint 不再只是本地手工检查结果，而是两条生产发布路径的强制门禁。
2. Gate 固定 actionlint `1.7.12`，Linux amd64 SHA-256 为 `8aca8db96f1b94770f1b0d72b6dddcb1ebb8123cb3712530b08cc387b349a3d8`，Windows amd64 SHA-256 为 `6e7241b51e6817ea6a047693d8e6fed13b31819c9a0dd6c5a726e1592d22f6e9`；下载要求 HTTPS/TLS 1.2、临时目录和 checksum verify，Linux runner 与 Windows Git Bash 使用同一脚本合同。
3. workflow 输入面按确定顺序枚举且 fail closed：拒绝 `.github/workflows` symlink、未知非 YAML entry、空文件、CR bytes 和仓库本地 `.github/actionlint.yaml`/`.github/actionlint.yml`；显式 `-shellcheck=`、`-pyflakes=`，不允许 runner 上偶然存在的可执行文件改变 lint 语义。ShellCheck 仍由独立 checksum-pinned `0.11.0` Gate 执行。
4. `validate_ubuntu_snapshot_contract.py` mutation tests 与 `ProductionWorkflowContractTests` 固定两个 quality job 的 exact command 和 actionlint -> ShellCheck -> Kubernetes Gate 顺序，并固定版本、双平台 checksum、下载 URL、TLS/checksum、输入枚举与 ambient integration 禁用合同。
5. 本地 actionlint 已对 2 个 workflow 实际通过；该静态结果仍不替代 GitHub-hosted runner、environment protection、OIDC、GitHub attestation/artifact API、GHCR 权限或真实发布链验收。

## 第七十四轮：Signed runtime observation 与 anti-rollback trust boundary（2026-08-25）

1. 继续对照官方 agent/runtime 项目：[OpenHands](https://github.com/All-Hands-AI/OpenHands) 把软件 agent、workspace/runtime 与事件/服务接口分层；[SWE-agent](https://github.com/SWE-agent/SWE-agent) 将 agent-computer interface、environment 与 trajectory 分开；[open-swe](https://github.com/langchain-ai/open-swe) 也把异步 agent orchestration、sandbox/runtime 与产品控制面区分。本项目吸收“agent logic 不能同时充当其高权限执行环境的观察者和证明者”的原则：runtime observation 的签名 key、source document 与 sequence custody 必须独立于 restore writer/API/Worker/SQL identity。
2. 供应链与 admission 侧对照 [Sigstore policy-controller](https://github.com/sigstore/policy-controller)、[in-toto Statement v1](https://github.com/in-toto/attestation/blob/main/spec/v1/statement.md)、[DSSE protocol](https://github.com/secure-systems-lab/dsse/blob/master/protocol.md)、[Step Security harden-runner](https://github.com/step-security/harden-runner) 与 [SLSA GitHub Generator](https://github.com/slsa-framework/slsa-github-generator)。共同启示是：subject/predicate、签名 identity、外部 expected policy、provenance/egress evidence 与实际 enforcement 必须分层；一份 signed statement、egress audit 或 provenance 不能自动证明 deny-enforcement、observer 实现正确或当前 cluster state。
3. 新增 strict `coding-agent-event-archive-restore-runtime-observation/v1`：DSSE `payloadType=application/vnd.in-toto+json`，payload 为 in-toto Statement v1，subject 精确绑定 runtime-policy raw bundle SHA-256，predicate 绑定 policy claims 与 image/tool/sandbox/environment/egress/workload-identity/policy-attestation digests，并要求 image/tool/sandbox/environment/egress/workload identity/policy attestation/read-only mount/sentinel secret/deny-egress 十项结果全部为 true。
4. 新增 `coding-agent-event-archive-restore-runtime-observation-trust-bundle/v1`：外部 lowercase raw SHA-256 pin、bundle sequence floor、minimum observation sequence、bundle/key validity、key revoke 与 observation-ID revoke全部 fail closed；签名只接受 ECDSA P-256/SHA-256 P1363，key ID 绑定 SubjectPublicKeyInfo SHA-256。observation 生命周期最多 15 分钟；envelope/trust bundle leaf 或 parent reparse、strict JSON/encoding、duplicate/unknown member、policy mismatch、stale/revoked/rollback 任一失败都在 target mutation 前拒绝。
5. current schemas 升级为 prepared receipt `/v3`、evidence `/v4`、check `/v4`。direct restore 对 policy 与 observation 各完整读取三次；recovery 各两次，并重新 parse、验证 trust pin/signature/validity/revocation/sequence，而不是只比较第一次解析后的对象。legacy receipt v1/v2 与 evidence v1/v2/v3 只读兼容；v3 evidence + v2 receipt 可以历史 verify，但不能启动 recovery；只有 observation-bound v3 receipt 可 recovery。
6. evidence limitations 明确三层边界：runtime-policy 是 controller/operator expectation；signed observation 只证明 pinned organizational key 对 exact short-lived statement 签名并声明十项检查成功；actual Kubernetes/image/mount/secret/egress/workload-identity enforcement 仍需真实 observer与目标集群负测。历史 `verify-evidence` 不重新读取 DSSE/trust bundle或查询当前 cluster，因此不能用历史 clean check 断言当前环境仍满足策略。
7. 本轮专项实际通过 Release build `0 warnings / 0 errors` 与 restore/runtime-observation integration `67/67 passed`。这仍是代码级/本机文件系统证据：当前主机没有真实 SQL master connection、Docker daemon、目标 Kubernetes 凭据或独立 observer/KMS/WORM custody，不能把 synthetic signed material、静态 workflow 或本地 reparse 支持情况误报为生产基础设施验收。

## 第七十五轮：OpenAI outbound transport v2 与有界模型 client 生命周期（2026-08-25）

1. 远端 HEAD 复核刷新为 .NET runtime `c4f641ca9b8b01b8e369e8ed1e1a2931bd6384d8`、OpenHands `150e76046db026dd944df0506642dc9b7b99391e`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5`、open-swe `daab5de0baf2d8b16a7e2ae3fadbcb632bace8cc`、Kubernetes Agent Sandbox `3d3bb5049a30abddf30f06cbb6163e1adf70cdf3`；下一项对 handler defaults 的源码审查仍固定到已复核 commit `37e5d8e89c3cf3edbf1ce897e56c484b7365f7a8`。同类项目继续体现 agent logic、trusted control plane、runtime/sandbox 与网络策略分层；本项目没有复制其实现，也没有把容器或 NetworkPolicy 等同于 provider allowlist/enforcement。
2. .NET runtime 固定 commit 的 [`HttpHandlerDefaults`](https://github.com/dotnet/runtime/blob/37e5d8e89c3cf3edbf1ce897e56c484b7365f7a8/src/libraries/Common/src/System/Net/Http/HttpHandlerDefaults.cs) 明确 `DefaultAutomaticRedirection=true`、`DefaultUseCookies=true`。`OpenAITransportPolicy` 因此升级为 `openai-transport/v2`，显式 `AllowAutoRedirect=false`、`UseCookies=false`、`UseDefaultCredentials=false`、`Credentials=null`、`PreAuthenticate=false`、`AutomaticDecompression=None`，并把这些语义与 proxy identity 一起纳入 fingerprint。provider 3xx 不再可能携带 Authorization 跨 authority 自动跟随；运行期 options/env mutation仍不能改变冻结 transport。
3. `/models` 不再只受 raw response character limit 保护。strict JSON 禁止 duplicate property、`MaxDepth=8`；原始 `data` 最多 1024 个条目，每个 model ID 最长 256 字符并拒绝控制字符。边界测试覆盖 1024 接受、1025 拒绝、过长/控制字符 ID、duplicate property 与深度超限；这些都是本地 parser contract，不证明真实 provider 会稳定遵守目录协议。
4. `AgentChatCompletionProvider` 的 endpoint+model client/Kernel cache 从无界进程生命周期改为 `MaxCachedModelClients` 有界字典，默认 32、合法范围 1..128。达到上限后已缓存模型可继续复用，但任何新 model transport fail closed；factory 创建失败不消耗 slot，并发不同 model 不能突破 cap。model ID 与 selection reason 在 factory/HttpClient 创建前做 256 字符与控制字符校验。
5. provider 现在实现 `IDisposable`，Worker 容器关闭时对每个已创建 HttpClient transport 恰好释放一次；dispose 后继续取 client 会抛 `ObjectDisposedException`，单个 transport cleanup/logger failure 不阻止剩余资源释放。Kubernetes Worker ConfigMap exact 固定 `OpenAI__MaxCachedModelClients=32`，production validator 与四个 mutation tests拒绝 128、0、API/shared 注入；appsettings 也显式固定 32。
6. 升级要求滚动重启：旧 `openai-transport/v1` 与 v2 fingerprint/evidence 不能混用；扩大 model routing 或提高 cap 必须先审查 provider目录、代理 allowlist、容量与事故归属，再 drain/rollout。cap 不是模型授权名单，static/fake tests 也没有验证真实 3xx、cookie challenge、代理 CONNECT、DNS/TLS、连接复用、provider计费或目标 CNI enforcement。

## 第七十六轮：Durable provider transport identity 与 handler v4（2026-08-25）

1. 本轮重新核对远端 HEAD：OpenHands `150e76046db026dd944df0506642dc9b7b99391e`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5`、open-swe `daab5de0baf2d8b16a7e2ae3fadbcb632bace8cc`、.NET runtime `c4f641ca9b8b01b8e369e8ed1e1a2931bd6384d8`。前一轮引用的 .NET handler-defaults 证据继续固定到 exact reviewed commit `37e5d8e89c3cf3edbf1ce897e56c484b7365f7a8`，避免把移动的 `main` 当作可重放证据。
2. open-swe 的 [`workflow_push_guard.py`](https://github.com/langchain-ai/open-swe/blob/daab5de0baf2d8b16a7e2ae3fadbcb632bace8cc/agent/middleware/workflow_push_guard.py#L257-L259) 使用 canonical JSON + SHA-256 生成 fingerprint；[`L372-L383`](https://github.com/langchain-ai/open-swe/blob/daab5de0baf2d8b16a7e2ae3fadbcb632bace8cc/agent/middleware/workflow_push_guard.py#L372-L383) 将 repository、branch、base/head SHA、exact files/diff、remote/local ref 与 fixed refspec 纳入该 identity。其 [`workflow_approval_api.py`](https://github.com/langchain-ai/open-swe/blob/daab5de0baf2d8b16a7e2ae3fadbcb632bace8cc/agent/dashboard/workflow_approval_api.py#L40-L73) 同时核对 thread ownership 和 exact fingerprint，说明高权限批准不能只绑定“执行 push”这一逻辑名称。
3. 对标结论是：高权限授权、重启恢复和副作用 replay 都必须绑定实际执行上下文 identity。本项目把该原则用于 LLM provider transport，而不是复制 Git push guard：`IAgentKernelFactory`、`IAgentChatCompletionProvider` 和 `SemanticKernelJsonClient` 共享冻结的 `OpenAITransportDescriptor`，构造期拒绝 endpoint/transport mismatch。
4. durable handler 升级为 `semantic-kernel-json/v4`。operation input 分别绑定冻结的 `openai-endpoint/v2` endpoint fingerprint 与 `openai-transport/v2` transport fingerprint；transport identity 覆盖 canonical proxy/direct 与 no redirect、no cookies、no default credentials、no pre-authentication、no automatic decompression。相同 endpoint/model/prompt 下，proxy 或 handler policy drift 会在新 authorization、route pin 与 provider dispatch 前 fail closed；等价 proxy normalization、options mutation 后的 descriptor freeze、verified/prepared/rejected drift 和 provider-chain mismatch 均有回归覆盖。
5. replay manifest/current tuple、preflight、Kubernetes digest pin 和文档同步到 v4。v3 → v4 必须冻结提交、drain Worker=0，并处置或隔离全部非终态 v3 LLM operation；禁止混跑或 relabel。fingerprint 不是代理实现、CNI/NetworkPolicy enforcement、TLS peer identity、authenticated provider session、真实 CONNECT 或计费证明；本机 fake/static/synthetic green 不能替代真实 provider/代理/集群故障注入。

## 第七十七轮：真实 socket 故障注入、single CONNECT transport v3 与 handler v5（2026-08-25）

1. 本轮把移动分支证据固定到 exact source commits：.NET runtime v10.0.11 commit [`79d0c463f1b55624c874a11585f7e47731e8d675`](https://github.com/dotnet/runtime/tree/79d0c463f1b55624c874a11585f7e47731e8d675)、OpenAI .NET 2.10.0 commit [`edc1b51f9138375a16fc078b9ce175de76529136`](https://github.com/openai/openai-dotnet/tree/edc1b51f9138375a16fc078b9ce175de76529136) 与 System.ClientModel 1.10.0 commit [`6b41983be6c45a7439db0b25f0c0874d7c867ed9`](https://github.com/Azure/azure-sdk-for-net/tree/6b41983be6c45a7439db0b25f0c0874d7c867ed9)。审查重点不是复制同类 agent，而是确认 SDK retry、HTTP handler retry 与 durable side-effect authorization 必须分层建模。
2. 新增真实 OS loopback socket + 生产 `AgentKernelFactory` + OpenAI SDK 2.10.0 + Semantic Kernel 1.79.0 故障注入。首次 dropped-CONNECT 测试发现：即使 `ClientRetryPolicy(0)`，旧 `HttpClientHandler/WebProxy` 路径仍会在一次 SDK 调用内发送 **16 次** `CONNECT provider.invalid:443`。固定 runtime 源码显示 `HttpConnectionPool` 会处理 `RetryOnConnectionFailure`，proxy tunnel 的 `RetryOnNextProxy` 又与外层连接池组合；SDK zero retry 并不等于底层物理副作用只发生一次。
3. `OpenAITransportPolicy` 升级为 `openai-transport/v3`。所有客户端使用 `SocketsHttpHandler` 且 `UseProxy=false`；配置代理时由自定义 `ConnectCallback` 对 HTTP(S) proxy 建立单个 socket/TLS 连接并发送一次 HTTP/1.1 CONNECT。CONNECT response 最大 32 KiB，只接受 HTTP/1.0/1.1 最终 2xx、严格 ASCII octet 与 RFC token header name，拒绝 obs-fold、`Transfer-Encoding`、非零/重复 `Content-Length` 与响应体；IPv6 authority 规范为 `[::1]:port`，DNS/IDN authority 转为 ASCII。取消或任何失败都会释放 socket/stream，connector 内不 retry。
4. 专项测试现覆盖 500、429、完整 POST 后 peer drop、307/308、CONNECT 502/无响应、IPv6 authority、九类畸形/非最终 CONNECT response、超大 response header、pending CONNECT cancellation cleanup 与不受信 HTTPS proxy TLS。21 个真实-socket case 全部通过；旧 dropped-CONNECT 的 16 次已固定为 1 次，自签 HTTPS proxy TLS failure 也只建立 1 次连接。
5. 物理 dispatch 语义改变后，durable handler 同步升级为 `semantic-kernel-json/v5`，reviewed manifest/Kubernetes/preflight digest 固定为 `578828c266afe692138cd4c70ee99f93ae759be59d5c1d1f84e2619d239bdd49`。v4 → v5 必须冻结提交、Worker=0，并完成、处置或隔离全部非终态 v4 LLM operation；禁止 v4/v5 混跑、relabel durable row，或把 `openai-transport/v2` input 伪 backfill 为 v3。
6. 边界保持保守：本轮使用 loopback 和自签 test certificate，不是真实 provider、企业代理、受信 TLS peer、CNI/NetworkPolicy、长时间连接池、provider request/billing audit 或 proxy failover。HTTPS proxy revocation 当前冻结为 `NoCheck`、client certificate 为 none；若生产要求企业 mTLS/OCSP/CRL，必须发布新的 transport identity 与 replay migration，而不是热改。

## 第七十八轮：有界 provider connection lifecycle 与 handler v6（2026-08-25）

1. 继续参考 .NET 官方 `HttpClient` DNS/连接池生命周期指南：长期复用的 `HttpClient` 需要通过 `SocketsHttpHandler.PooledConnectionLifetime` 主动限制连接寿命，避免只在首次建立连接时解析 DNS 后长期固守旧连接。项目不复制任意示例值，而是为当前 Worker/企业代理故障域固定并审查自己的边界。
2. `OpenAITransportPolicy` 升级为 `openai-transport/v4`。所有模型 transport 现在固定 15 秒 `ConnectTimeout`、2 分钟 `PooledConnectionLifetime`、1 分钟 `PooledConnectionIdleTimeout`、5 秒 `ResponseDrainTimeout`、64 KiB `MaxResponseDrainSize` 与 64 KiB `MaxResponseHeadersLength`；这些值与 v3 的 canonical proxy/direct、single CONNECT、strict response parser 和 no ambient retry 一起进入 SHA-256 fingerprint。
3. 这些限制同时覆盖 direct 与 explicit proxy tunnel。connect timeout 通过 handler 提供的 cancellation token 收敛 DNS/TCP、HTTPS proxy TLS 和 pending CONNECT；pool lifetime 只阻止过期连接被下一请求继续复用，不中断正在执行的 provider 请求；drain 限制只决定取消/未消费响应后能否安全复用连接，不会产生新的 POST 或 CONNECT retry。
4. durable handler 同步升级为 `semantic-kernel-json/v6`，reviewed manifest/Kubernetes/preflight digest 固定为 `7c7dab19d4be17be361c628cc756e65ef05ad86be6f0379db1ebdb31c25fe19e`。v5 → v6 上线必须冻结提交、Worker=0，并完成、处置或隔离所有非终态 v5 LLM operation；禁止 v5/v6 混跑、relabel durable row，或把 `openai-transport/v2`/`v3` input 伪 backfill 为 v4。
5. 定向验证为 transport policy unit 16/16、真实 loopback socket 21/21、Replay unit 129/129，并完成 Replay/Socket 组合 integration 22 passed / 26 skipped / 0 failed；skip 仍是本机无真实 SQL Server 的原生 SQL 用例，不能计作生产通过。
6. 本轮建立的是代码与 replay identity 的有界连接生命周期，不是现场 failover 证据。真实 provider、受信企业 TLS proxy、DNS TTL/切换、proxy HA、跨分钟连接复用、计费审计、CNI/NetworkPolicy 与 Pod restart 仍必须在目标环境验收；HTTPS proxy revocation 仍固定 `NoCheck`、client certificate 仍为 none。

## 第七十九轮：SDK 缓冲前 provider response body hard limit 与 handler v7（2026-08-25）

1. 对照 OpenAI Codex [`max_response_size`](https://github.com/openai/codex/issues/37080) 需求、OpenAI Agents SDK [Codex subprocess stream byte limit](https://openai.github.io/openai-agents-python/ref/extensions/codex/) 与 .NET [`HttpCompletionOption.ResponseHeadersRead`](https://learn.microsoft.com/dotnet/api/system.net.http.httpcompletionoption) 的边界：只提前返回 response headers 并不会自动限制后续 SDK 对正文的缓冲。因此不能只依赖应用层 `MaxResponseCharacters`、`MaxResponseHeadersLength` 或取消后的 `MaxResponseDrainSize`。
2. `OpenAITransportPolicy` 升级为 `openai-transport/v5`，固定 `MaximumResponseBodyBytes=16777216`。超大 `Content-Length` 在正文读取前立即 dispose/reject；unknown/chunked 正文通过 bounded copy 最多读取 `limit + 1` 字节，超过即抛出专用 `OpenAIResponseBodyLimitExceededException`。transport 保持 `AutomaticDecompression=None`，并保留原 content headers。
3. fingerprint 新增 `maximum-response-body-bytes=16777216` 与 `response-body-limit=content-length-and-bounded-copy`，因此正文策略不能脱离 replay identity 热改。该限制位于 OpenAI/Semantic Kernel SDK 缓冲之前，而原 `MaxResponseCharacters` 继续作为完整响应后的 JSON 字符级应用边界。
4. `SemanticKernelJsonClient` 递归识别被 SDK 包装的 body-limit exception。超限 operation 记录为终态 definitive local failure：`FailureClass=local_response_body_limit`、`ErrorCode=raw_response_too_large`，不持久化超限 payload、不自动重发且不进入 ManualRecovery；如果 definitive checkpoint 自身失败，仍升级为 unknown dispatch 并禁止自动重发。
5. durable handler 升级为 `semantic-kernel-json/v7`，reviewed manifest/Kubernetes/preflight digest 固定为 `38cd0c3ebd4524594823a381a1a05506b1ce261094da881a6a7300b36eb33fae`。v6 → v7 上线必须冻结提交、Worker=0，并完成、处置或隔离全部非终态 v6 LLM operation；禁止 v6/v7 Worker 混跑、relabel durable row，或把 `openai-transport/v4` input 伪 backfill 为 v5。
6. 定向验证为 transport/options/body-limit unit 58/58、Replay+transport unit 149/149、真实 loopback socket 22/22，以及 Replay+socket integration 23 passed / 26 skipped / 0 failed。新增真实 socket case 让 production OpenAI/Semantic Kernel transport 接收 `Content-Length=16 MiB+1`，验证读取前失败、只产生一次 POST 且不自动 retry；skip 仍主要是本机无真实 SQL Server，不能计作生产通过。
7. 本轮不是 provider 现场验收：真实 provider、企业代理、HTTP framing 差异、长时间流式响应、Pod memory/cgroup 压力、真实计费审计、CNI/NetworkPolicy 与 failover 仍需独立 Gate。

## 第八十轮：provider body-limit 主动回收与低基数拒绝指标（2026-08-25）

1. 延续上一轮对 OpenAI Codex `max_response_size`、OpenAI Agents SDK stream byte limit 与 .NET `ResponseHeadersRead` 的对照，本轮补齐“拒绝后立即终止上游资源”的生产边界：`Content-Length` 超限时先固定拒绝再 best-effort dispose response；unknown/chunked bounded-copy 在超限、读取异常、取消或目标写入失败时立即 dispose source stream 与 inner content，不再依赖 SDK/调用方稍后回收。
2. hostile content 的 `Dispose()`、hostile `MeterListener` 或 exporter callback 异常均被隔离，不能掩盖 `OpenAIResponseBodyLimitExceededException`、改变 cleanup，或把本地 body-limit 决策误变为其他 transport failure。失败正文通过原子状态禁止二次读取。
3. 新增 `coding_agent.openai_response_body_limit.rejections{detection=content-length|bounded-copy}`；同一包装正文最多记录一次，且只允许固定低基数 detection。指标禁止包含 model、endpoint、operation、Prompt、payload、异常或 request identity；它是本地拒绝信号，不证明 provider 未执行或未计费。
4. legacy `SemanticKernelJsonClient` 新增正文上限专用 no-retry 诊断；即使 `JsonRetryCount=3`，同一 provider 调用仍只发生一次。durable 终态合同保持 `local_response_body_limit` / `raw_response_too_large`，因此本轮不改变 `openai-transport/v5`、`semantic-kernel-json/v7` 或 replay identity。
5. 新增/扩展 unit case 已定向通过：`OpenAIResponseBodyLimitHandlerTests` 7/7，handler + `SemanticKernelJsonClientTests` 34/34。随后严格串行全量回归通过：Release/Debug 均 0 warnings / 0 errors，Unit 1617 passed / 4 skipped，Integration 975 passed / 357 skipped，Python 681 passed / 27 skipped；format verify、Replay/Kubernetes production contract 与 text hygiene 均通过，reviewed manifest SHA-256 仍为 `38cd0c3ebd4524594823a381a1a05506b1ce261094da881a6a7300b36eb33fae`。定向 fake/loopback 与本地 skipped 结果不能替代真实 provider、企业代理、计费、CNI 或目标集群验收。

## 第八十一轮：provider request body 发送前硬上限与 handler v8（2026-08-25）

1. 本轮再次对照 Microsoft Agent Framework [`DurableAgent`](https://github.com/microsoft/agent-framework/tree/main/dotnet/src/Microsoft.Agents.AI.DurableTask) 和 LangGraph [durable execution](https://github.com/langchain-ai/langgraph/blob/main/docs/docs/concepts/durable_execution.md)：同类项目把 checkpoint/replay、幂等副作用和可恢复 workflow 作为生产边界，但这不等价于 provider transport 的请求体资源治理。本项目继续保留自研 durable journal/replay identity，只在 OpenAI transport 增加发送前硬上限，避免为单点问题迁移整个 orchestration stack。
2. `OpenAITransportPolicy` 升级为 `openai-transport/v6`，固定 `MaximumRequestBodyBytes=16777216`。声明长度超限时不序列化、不调用 inner handler；其余 content 经 bounded stream 完整 materialize，未知长度、虚报较小 `Content-Length` 和 content 捕获超限异常都不能发送截断正文。成功后使用 exact-length `ByteArrayContent`、准确 `Content-Length` 并清除全部 `Transfer-Encoding`；existing response-body v5 hard limit 保持不变。
3. 成功、超限、序列化失败、序列化中取消和 pre-cancelled token 都会 best-effort dispose 原 content；hostile `Dispose()`/`MeterListener` 不能改变原始结果。新增低基数 `coding_agent.openai_request_body_limit.rejections{detection=content-length|buffered-copy}`，禁止 model、endpoint、operation、Prompt、payload、异常或 request identity。
4. durable handler 升级为 `semantic-kernel-json/v8`。request-body 本地拒绝在任何网络派发前形成 `local_request_body_limit` / `request_body_too_large` definitive failure；legacy `JsonRetryCount=3` 仍只进行一次逻辑调用。definitive checkpoint 失败继续走 unknown-dispatch fail-closed/manual-recovery，不允许自动 resend。reviewed manifest/Kubernetes/preflight digest 更新为 `703706192552a8d5d6d8edd748515b82b3b5f97da2a7ae50355f259b9f015d6e`；v7 → v8 rollout 必须冻结提交、Worker=0、处置全部非终态 v7 operation，禁止 v7/v8 混跑、relabel row 或把 v5 transport input 伪 backfill 为 v6。
5. 真实 OpenAI SDK 2.10.0 / Semantic Kernel 1.79.0 request capture 确认 chat request 带准确 `Content-Length` 且无 chunked；loopback socket 证明超大 Prompt 在 provider connection 前零派发，exact 16 MiB 仅发送一次且 framing exact。定向 handler/transport/SDK、durable/legacy、socket 和 replay tests 已通过；完整本地 Gate 结果以下方当前验证快照为准。fake/loopback/static 不能替代真实 provider、企业代理、计费、SQL Server、CNI 或目标 Kubernetes 验收。

## 第八十二轮：进程级 request-buffer admission 与 handler v9（2026-08-25）

1. 官方项目对标进一步区分了两层资源治理：Temporal resource-based tuner 以 CPU/内存目标控制 worker slot，并出现同进程多个 Worker 共享 controller 的需求；OpenHands 的 native async conversation 缺口说明局部并发配置不等于进程全局 admission；Microsoft durable extension 与 LangGraph checkpointer 解决 checkpoint/resume/replay，却不约束 HTTP serialization bytes。对应官方入口：[`temporalio/sdk-core`](https://github.com/temporalio/sdk-core)、[Temporal shared controller issue](https://github.com/temporalio/sdk-typescript/issues/2159)、[`OpenHands/software-agent-sdk#4063`](https://github.com/OpenHands/software-agent-sdk/issues/4063)、[`microsoft/agent-framework-durable-extension`](https://github.com/microsoft/agent-framework-durable-extension/blob/main/docs/features/durable-agents/README.md)、[LangGraph checkpointers](https://github.com/langchain-ai/docs/blob/main/src/oss/langgraph/checkpointers.mdx) 与 [durable execution](https://github.com/langchain-ai/docs/blob/main/src/oss/langgraph/durable-execution.mdx)。
2. `openai-transport/v7` 在 16 MiB per-request hard limit 之外新增 64 MiB process-shared weighted byte budget。initial admission 为 strict FIFO、最多 64 waiter、最长 5 秒；64 MiB 仅覆盖 request backing-buffer reservation，不能替代 Prompt、SDK object、response buffer、GC/array overhead 与 Pod RSS/cgroup 容量规划。
3. buffer growth 采用 fail-fast：先 reserve 完整新 capacity，覆盖旧/新 backing array 瞬时共存，再分配/复制并释放旧 reservation；这避免多个请求各持有 partial lease 后相互等待扩容形成死锁。replacement content 持有 lease 到 dispose；registration setup、cancellation/grant 与 dispose race 均要求 exact-once release。
4. `semantic-kernel-json/v9` 将 queue-full、capacity-timeout、capacity-growth 统一为网络派发前的 `local_request_buffer_admission` / `request_buffer_unavailable` definitive failure；legacy 不重试，durable checkpoint 成功后终态失败且不进入 ManualRecovery，checkpoint 失败则升级 unknown dispatch。response-body rejection 仍不能证明 provider 未执行或未计费。
5. 指标固定为 `coding_agent.openai_request_buffer.bytes_reserved` 与 `coding_agent.openai_request_buffer.admission_rejections{reason=queue-full|capacity-timeout|capacity-growth|cancelled}`。reviewed manifest/Kubernetes/preflight digest 更新为 `45fa1a413c90546069bf03e07acd55a5e14b7e4511a276a0b25ee6e8bf9fd5ec`；rollout 必须冻结提交、Worker=0、处置全部非终态 v8 LLM operation，禁止 v8/v9 混跑、relabel row 或把 v6 transport input 伪 backfill 为 v7。fake/loopback/static/stress 只验证本地合同，不能替代真实 provider、计费、SQL、Docker、Kubernetes 或 OOM Gate。

## 第八十三轮：进程级 response-buffer admission 与 handler v10（2026-08-25）

1. 本轮延续前一轮对 Temporal resource controller、OpenHands全局并发、Microsoft durable extension与LangGraph checkpoint边界的结论，并复核官方 [`openai/openai-dotnet`](https://github.com/openai/openai-dotnet) 与 [`microsoft/semantic-kernel`](https://github.com/microsoft/semantic-kernel) transport集成面：durable workflow、agent slot和request-buffer admission都不会自动形成SDK响应缓冲的进程级字节上限，因此需要独立response admission，而不是把并发数或checkpoint误当成内存证明。
2. `openai-transport/v8` 保留16 MiB per-response hard limit，并新增64 MiB process-shared response-buffer budget。admission发生在provider headers返回后、SDK body buffering前；每个响应都按完整16 MiB reservation，不信任缺失或偏小的`Content-Length`。队列strict FIFO、最多64 waiter、最长5秒；64 MiB只约束保守response reservation，不是Prompt、SDK object、GC、RSS、Pod或cgroup总内存上限。
3. 正常读取后lease保留到response content dispose；读取失败、body-limit超限或取消立即释放。queue-full、capacity-timeout、cancel/grant、timeout/grant和dispose竞态要求exact-once release；hostile content/response `Dispose()`不能泄漏reservation或掩盖已经确定的admission/body-limit结果。
4. `semantic-kernel-json/v10` 将queue-full/capacity-timeout记录为`local_response_buffer_admission` / `response_buffer_unavailable`。legacy停止自动retry；durable definitive checkpoint成功后终态失败且不进入ManualRecovery，checkpoint失败则升级unknown dispatch并禁止resend。该admission位于provider headers之后，所以不能证明provider未执行或未计费。
5. 指标固定为`coding_agent.openai_response_buffer.bytes_reserved`与`coding_agent.openai_response_buffer.admission_rejections{reason=queue-full|capacity-timeout|cancelled}`。reviewed manifest/Kubernetes/preflight digest更新为`bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`；v9 → v10 rollout必须冻结提交、Worker=0、处置全部非终态v9 LLM operation，禁止v9/v10混跑、relabel row或把v7 transport input伪backfill为v8。fake/loopback/static/stress只能验证本地合同，不能替代真实provider、计费、SQL、Docker、Kubernetes、连接池故障或Pod OOM Gate。

## 第八十四轮：request/response admission 排队深度与提前饱和信号（2026-08-25）

1. 对照 .NET runtime 的 [`RateLimiterStatistics.CurrentQueuedCount`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Threading.RateLimiting/src/System/Threading/RateLimiting/RateLimiterStatistics.cs) 与 Temporal .NET SDK 的 [OpenTelemetry metrics extension](https://github.com/temporalio/sdk-dotnet/tree/main/src/Temporalio.Extensions.DiagnosticSource)：生产限流/Worker runtime 不应只在 queue-full 或 timeout 后记录失败，还应公开当前排队量，让容量与尾延迟在拒绝前可见。本项目不直接换用通用 RateLimiter，因为 request admission 是 byte-weighted FIFO 且 growth 有瞬时双数组 accounting，response admission又必须在 provider headers 后按 full-limit reservation 执行；只吸收其独立 queue statistics 做法。
2. 新增 `coding_agent.openai_request_buffer.waiters` 与 `coding_agent.openai_response_buffer.waiters` 两个无动态标签 `ObservableGauge<long>`。指标只统计仍在对应 process-shared linked list 中的 waiter；queue-full、zero-byte、立即 grant 和 pre-cancelled 调用不进入 gauge。运维须与 `bytes_reserved`、`admission_rejections`、provider latency、RSS/OOM 及 `service.instance.id` 联合观察，Pod 重启归零不是上游恢复证明。
3. 两个 budget 统一使用 `RemoveWaiterLocked` 完成 grant/cancel/timeout/setup-failure/defensive-cleanup 的 exact-once 移除和 gauge `-1`；入队后才 `+1`，每 waiter 持有一次性 telemetry ownership。cancel/grant 与 timeout/grant 竞态、hostile `MeterListener`、重复 cleanup 都不能造成负值、泄漏、重复扣减或改变 FIFO/lease/durable decision。
4. request/response budget 定向测试 33/33 通过，覆盖 fast path/zero-byte/pre-cancelled/queue-full 不产生 wait 样本，grant/cancel/timeout/setup-failure 固定终态、250/100 次 cancellation race、各 100 次 timeout race及 hostile histogram listener。该改动仅增加观测面，不改变物理 POST/CONNECT、失败分类、operation input/outcome 或 replay identity，当前合同仍为 `openai-transport/v8`、`semantic-kernel-json/v10`、reviewed manifest `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
5. 本轮仍不是生产现场验收：真实 provider/企业代理、request/billing audit、长连接/DNS/CNI、SQL、Pod memory/GC/cgroup/OOM 下的阈值、告警与多副本聚合必须在目标环境校准；fake、loopback、static 或 synthetic gauge 不能替代。

## 第八十五轮：request/response admission 等待时延与终态分布（2026-08-25）

1. 延续上一轮对 .NET runtime `RateLimiterStatistics.CurrentQueuedCount` 与 Temporal OpenTelemetry extension 的对标：queue depth 是当前态，不能替代已完成 waiter 的排队时延分布。生产 admission 需要同时看到“现在排了多少”和“最终等了多久/为什么结束”，才能在 5 秒 capacity timeout 与 64-waiter queue-full 前识别尾延迟恶化。
2. 新增秒单位 `coding_agent.openai_request_buffer.admission_wait{outcome=granted|cancelled|capacity-timeout|setup-failure|completed-cleanup}` 与 `coding_agent.openai_response_buffer.admission_wait{outcome=granted|cancelled|capacity-timeout|setup-failure|completed-cleanup}` 两个低基数 histogram。只有真正插入 linked list 的 waiter 才开始 monotonic 计时；立即 grant、zero-byte、pre-cancelled 和 queue-full 不记录。
3. 所有实际移除继续统一经过 `RemoveWaiterLocked`。该路径在 admission lock 内只移除、扣减 waiter gauge并捕获 timestamp/outcome，`Histogram.Record` 在 lock 外执行；grant/cancel、timeout/grant、registration setup failure和 defensive completed-node cleanup都 exact-once。hostile listener异常被隔离，不能改变 FIFO、capacity、lease、异常或 durable decision。
4. request/response budget 定向回归现为 33/33，通过 fixed outcome/tag、fast-path/queue-full无样本、cancel/timeout/grant/setup-failure、hostile listener与健康 listener恢复，以及 request 250次/response 100次 cancellation race和两侧各100次 timeout race的 exact sample count。该观测增量不改变 transport/handler/replay identity，仍为 `openai-transport/v8`、`semantic-kernel-json/v10` 与 reviewed manifest `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
5. 本地 histogram 仍不是生产 SLO 证据。目标环境必须按 `service.instance.id` 联合校准 waiter depth、bytes reserved、rejections、admission wait p95/p99、provider latency、RSS/OOM 与 billing audit；Pod 重启造成 cumulative series 重置不能冒充恢复，fake/loopback/static/synthetic 也不能替代真实 provider、企业代理、SQL、Docker、Kubernetes 或 cgroup/OOM Gate。

## 第八十六轮：weighted queue demand 与 admission histogram 生产桶（2026-08-25）

1. 继续核对 .NET Runtime [`ConcurrencyLimiter`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Threading.RateLimiting/src/System/Threading/RateLimiting/ConcurrencyLimiter.cs)：其 queue statistic 按每个请求的 `permitCount` 加减，而不是只数等待节点。对应到本项目的 byte-weighted request FIFO，仅有 `waiters` 会把 1 byte 与 16 MiB waiter 看成相同，无法表达 weighted head-of-line pressure。
2. 新增 `coding_agent.openai_request_buffer.bytes_queued` 无动态标签 `ObservableGauge<long>`，精确表示真实 request admission linked list 中所有 `RequestedBytes` 的和。入队后才取得 telemetry ownership；grant/cancel/timeout/setup-failure/completed-cleanup 在 `RemoveWaiterLocked` exact-once 释放。queue-full、fast path、zero-byte 与 pre-cancelled 不增加；telemetry 失败不改变 FIFO、lease、capacity 或 durable decision。
3. 对照 OpenTelemetry .NET [customizing the SDK](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/docs/metrics/customizing-the-sdk/README.md)，两个秒单位 admission histogram 通过 `InstrumentAdvice<double>` 声明边界 `[0, 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10]`，覆盖 5 秒 timeout 的关键分辨率。显式 View 仍优先于 Advice；新增 integration exporter 从实际 `MetricPoint.GetHistogramBuckets()` 验证 SDK 使用了这些有限边界。
4. 定向验证实际通过：request/response budget 35/35，Observability 12/12；覆盖 7+2 weighted demand、queue-full 不计数、grant/cancel/timeout/setup-failure 归零、250 次 cancel/grant 与 100 次 timeout/grant exact settlement，以及自定义 process metric 的实际导出。该轮不改变物理 POST/CONNECT、operation input/outcome、transport/handler/replay identity，仍为 `openai-transport/v8`、`semantic-kernel-json/v10`、reviewed manifest `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
5. `bytes_reserved` 是当前 reservation，`bytes_queued` 是等待 demand；二者之和可以超过 64 MiB，均不能替代 RSS/cgroup memory。该本地 metric、unit 与 exporter green 不代表真实 provider/企业代理/request-billing、Collector temporality/View override、Pod memory/GC/OOM、SQL、Docker 或 Kubernetes 生产 Gate 已通过。

## 第八十七轮：显式 OTLP metric temporality 与单一生产配置源（2026-08-25）

1. 对照 OpenTelemetry .NET 官方 [metrics README](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/docs/metrics/README.md) 与 [`MetricReaderTemporalityPreference`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/src/OpenTelemetry/Metrics/MetricReaderTemporalityPreference.cs)：SDK 明确区分 `Cumulative`、`Delta`、`LowMemory`。成熟 agent/runtime 不应依赖 exporter 或 Collector 的隐式默认值，因为 counter/histogram reset、backend 查询与内存策略会随 reader preference 改变；View/Advice 只控制聚合或 bucket，不能代替 reader temporality。
2. 新增 `OpenTelemetry:Otlp:MetricTemporalityPreference` 并显式映射到 `MetricReaderOptions.TemporalityPreference`，同时继续设置 interval/timeout。Production required-exporter 模式强制 `Cumulative`；`Delta`/`LowMemory` 只允许显式非生产选择，或 Production 先关闭 `RequireExporterInProduction` 并记录接受观测语义偏离/丢失风险。
3. 应用配置成为 authoritative source。标准 `OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE` 若存在，必须是受支持值且与应用配置一致，否则启动 fail closed。Kubernetes 只在 shared ConfigMap 精确设置 `OpenTelemetry__Otlp__MetricTemporalityPreference=Cumulative`，禁止 role/workload override 与标准环境变量双重配置；target acceptance 也验证 live exact value，而不是只信 reviewed digest。
4. 定向验证已覆盖三种 SDK reader 映射、export interval/timeout、Production enforcement/opt-out、环境变量一致/冲突/未知值，以及 Kubernetes 缺失、`Delta`、workload override mutation。该观测配置不改变物理 POST/CONNECT、operation input/outcome、transport/handler/replay identity，仍为 `openai-transport/v8`、`semantic-kernel-json/v10` 与 reviewed manifest `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
5. `Cumulative` 不等于跨进程永久单调。进程/Pod restart 与新 `service.instance.id` 会重置累计 series；上线仍须在真实 Collector/backend 验证 queue/retry/backpressure、Collector restart、counter/histogram 接受、staleness/reset、丢数和 `rate`/`increase` 查询。View 可以覆盖 admission histogram Advice，但不能改变 reader temporality；本地 exporter、validator、fake/loopback/static/mutation green 不是现场生产验收。

## 第八十八轮：显式默认 histogram aggregation 与 Advice 生产语义（2026-08-25）

1. 对照 OpenTelemetry .NET 1.17.0 官方 [`OtlpServiceCollectionExtensions`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/OtlpServiceCollectionExtensions.cs)、[OTLP exporter README](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/README.md) 与 [customizing the SDK](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/docs/metrics/customizing-the-sdk/README.md)：SDK 默认使用 explicit bucket，也支持 base2 exponential；显式 View 优先于 default aggregation，explicit View boundaries 又优先于 InstrumentAdvice。生产 agent 不应把这一语义留给 SDK 隐式默认或未受审环境变量。
2. 新增 `OpenTelemetry:Otlp:MetricDefaultHistogramAggregation`，Production required-exporter 模式固定 `ExplicitBucketHistogram`。固定 SDK 没有公开对应 setter，因此不采用反射；应用捕获外部标准变量后，将受审应用值规范化为进程内 snake_case `IConfiguration` alias，交给官方 OTLP adapter 设置内部 reader option。外部变量必须是标准 snake_case 且与应用值一致，冲突、未知值或 PascalCase 环境值均 fail closed。
3. Kubernetes shared ConfigMap exact 固定 explicit；role/workload app override 和标准变量全部禁止，target acceptance 对 live exact value独立检查，即使攻击者重算 reviewed ConfigMap digest 也会得到 `configuration-invalid`。SDK mapping test 从真实 1.17.0 `MetricReaderOptions` 内部状态验证两种配置映射；负向测试覆盖 Production exponential、opt-out、缺失、role/workload override 与环境冲突。
4. 两个 admission wait histogram 的 5 秒 timeout 分辨率依赖 Advice explicit boundaries。生产固定 explicit 后，无显式 View 时 Advice 继续决定 bucket；显式 View仍可覆盖，因此任何平台 View都必须重新验收。base2 exponential 本身不是错误，但会形成不同 bucket/query/storage合同，不能无审批替换。
5. 本轮只改变 telemetry reader/configuration合同，不改变物理 POST/CONNECT、operation input/outcome、transport/handler/replay identity，仍为 `openai-transport/v8`、`semantic-kernel-json/v10` 与 reviewed manifest `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。本地 SDK/exporter/validator/static/mutation green 不代表真实 Collector/backend 已接受 exponential或保留 bucket、exemplar、staleness、查询与存储语义。

## 第八十九轮：OTLP HTTPS fail-closed 与明文风险显式化（2026-08-25）

1. 继续对照 OpenTelemetry .NET 1.17.0 官方 [OTLP exporter README](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/README.md) 和 OpenTelemetry Collector [TLS configuration](https://github.com/open-telemetry/opentelemetry-collector/blob/main/config/configtls/README.md)。成熟生产 agent 不能只在清单里碰巧写 HTTPS，而让应用 startup validator 继续接受 required telemetry 通过 HTTP 明文发送。
2. 新增 `OpenTelemetry:Otlp:AllowInsecureEndpoint=false`。Production required-exporter 模式强制 HTTPS 并完全拒绝 insecure flag；非生产或显式 opt-out 场景中，HTTP 必须同时显式 opt-in，HTTPS 必须移除 opt-in。这样风险接受与 endpoint scheme 双向绑定，避免遗留开关在后续 endpoint drift 时静默放开明文。
3. 该开关只表示接受 HTTP plaintext，不是 TLS certificate-validation bypass。它不关闭系统信任、证书链或 hostname/SAN 检查，也不等于 pinning、revocation 或 mTLS。真实生产仍须验证企业 CA、Collector 证书 SAN/有效期/轮换/吊销策略、Collector TLS listener、queue/retry/backpressure 与 backend ingest。
4. Kubernetes shared ConfigMap exact 固定 `https://otel-collector.observability.svc.cluster.local:4317` 与 `false`；role/workload override 被静态 contract 拒绝，target acceptance 独立检查 live exact 值。mutation 还覆盖攻击者修改 live value并重算 reviewed digest 的场景，仍以 `configuration-invalid` fail closed。Observability integration 覆盖 HTTP opt-in、HTTPS stale opt-in、Production required enforcement 与显式 opt-out。
5. 本轮不改变物理模型 POST/CONNECT、operation input/outcome、transport/handler/replay identity，仍为 `openai-transport/v8`、`semantic-kernel-json/v10` 与 reviewed manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。本地 validator、HTTP loopback、static/mutation green 不代表真实 Collector TLS handshake、证书轮换、mTLS 或 backend 已验收。

## 第九十轮：OTLP compression 显式映射与隐藏 TLS/mTLS 配置 fail-closed（2026-08-25）

1. 继续对照 OpenTelemetry .NET 1.17.0 官方 [OTLP exporter README](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/README.md)、[`OtlpExporterOptions`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/OtlpExporterOptions.cs) 和 Collector [TLS configuration](https://github.com/open-telemetry/opentelemetry-collector/blob/main/config/configtls/README.md)。成熟 agent 必须把 compression、CA 和 mTLS identity 纳入受审部署合同，不能让 SDK 环境变量在应用 validator 之外悄然改变传输。
2. 新增 `OpenTelemetry:Otlp:Compression`，`None`/`Gzip` 显式映射真实 exporter option。应用配置 authoritative；通用 `OTEL_EXPORTER_OTLP_COMPRESSION` 只有取受支持值且与应用值一致才可启动，冲突/未知时 fail closed 且不回显值。exporter disabled 时 non-default compression 也属于非法残留配置。
3. Kubernetes shared ConfigMap exact 固定 `Compression=None`，role/workload override 与通用/per-signal compression 环境变量全部禁止。target acceptance 不只相信 reviewed digest：攻击者修改 live compression 后即使重算 digest仍得到 `configuration-invalid`。`Gzip` 不是当前生产等价配置，启用前必须对三类 signal 的 CPU、latency、payload、Collector decompression/backpressure 与丢数重新验收。
4. 应用、Kubernetes 静态合同和 target acceptance 还拒绝通用/per-signal certificate、client-certificate、client-key 环境变量，只报告变量名。当前 custom CA 进入系统 trust store；mTLS 需要另行实现受审 secret materialization、权限、轮换和 exporter wiring，不能靠隐藏环境变量绕过。
5. Observability 定向 28/28、Kubernetes production contract 265/265、target acceptance contract 52 passed / 5 skipped / 0 failed。新增 mutation 覆盖 compression drift + reviewed digest 重算、API role client certificate + digest 重算和 Worker client key 注入。它们仍不是 wire compression、真实 Collector TLS/mTLS、企业 CA、证书生命周期、queue/retry/backpressure 或 backend ingest 验收。本轮不改变 `openai-transport/v8`、`semantic-kernel-json/v10` 或 replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第九十一轮：OTLP headers 解析硬化与标准环境旁路封堵（2026-08-25）

1. 继续对照 OpenTelemetry .NET 1.17.0 官方 [`OtlpExporterOptionsExtensions.GetHeaders`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/OtlpExporterOptionsExtensions.cs) 与 [OTLP exporter specification](https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/protocol/exporter.md)。官方 parser 对整段先 URI decode，再按逗号和首个等号切分；本轮让 startup validator 检查 exporter 真正消费的同一语义表示。
2. `OpenTelemetry:Otlp:Headers` 是唯一 authoritative 应用配置，Kubernetes API/Worker 仅从各自 Secret 注入 `OpenTelemetry__Otlp__Headers`。新增 16,384 字符、32 项、name 128/value 4,096 限额，并拒绝空 entry、非法/重复 name、控制/换行字符、transport/propagation/grpc 保留头；错误不回显 value。空 value 和常见 `Authorization` 仍允许。
3. 本项目有意拒绝 `%2C`/`%3D`，避免 URI decode 新建 entry 或改变 name/value 分隔。这是比官方 SDK 更严格的 defense-in-depth，不宣称完全复制官方宽松接受集。reflection 测试仍直接调用固定 1.17.0 官方 `GetHeaders`，证明受支持配置会产生预期 metadata。
4. 应用 fail closed 封堵 35 项 endpoint/headers/protocol/timeout/insecure/certificate/client-certificate/client-key 与 per-signal compression shadow 变量；通用 compression 保留已有一致性合同。Kubernetes 静态合同/target acceptance 禁止包括通用 compression 和两项 metric reader 变量在内的 38 项标准 OTEL 旁路；攻击者修改 live ConfigMap 后重算 reviewed digest，headers/timeout/protocol mutation 仍以 `configuration-invalid` 被拒绝。
5. 严格串行完整门禁实际得到 Unit 1675 passed / 4 skipped、Integration 1008 passed / 357 skipped、Python discovery 716 passed / 27 skipped；定向 Observability 41/41、Observability + Kubernetes secret isolation 46/46、Kubernetes production contract 268/268、target acceptance 56 passed / 5 skipped。attempt-bound artifact `aae28051607b42bca995d4da2f7cb29f` 离线验证为 terminal `passed`。这些证据仍不是 Collector auth header 上 wire、rotation/revocation、TLS/mTLS、wire behavior、queue/retry/backpressure 或 backend ingest 验收。本轮不改变 `openai-transport/v8`、`semantic-kernel-json/v10` 或 replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


## 第九十二轮：OTLP HTTP/protobuf 与 h2c gRPC 真实 loopback wire（2026-08-25）

1. 继续参考 OpenTelemetry .NET 1.17.0 官方 [`OtlpGrpcExportClientTests`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/test/OpenTelemetry.Exporter.OpenTelemetryProtocol.Tests/OtlpGrpcExportClientTests.cs) 和 [OTLP exporter specification](https://github.com/open-telemetry/opentelemetry-specification/blob/main/specification/protocol/exporter.md)。官方模式是在真实 export client 边界捕获 headers/body 与 gRPC status；本轮用 Kestrel 分别提供真实 HTTP/1.1 protobuf 和 h2c HTTP/2 gRPC loopback，而不是 reflection-only、fake exporter 或静态清单断言。
2. 测试直接调用生产 `AddAgentObservability` composition root，解析真实 `TracerProvider`/`MeterProvider`，生成 trace/metric 并 `ForceFlush`。HTTP/protobuf 核对 `/v1/traces`、`/v1/metrics`、`application/x-protobuf` 与非空 body；gRPC 核对 TraceService/MetricsService `Export` path、HTTP/2、`application/grpc`、5-byte frame header 与 big-endian payload length。
3. 两种协议都证明 URI-decoded `Authorization` 和 tenant header 到达真实 TCP server，并断言 credential bytes 不进入 protobuf payload。gRPC unauthenticated 场景返回 status 16，捕获官方 `OpenTelemetry-Exporter-OpenTelemetryProtocol` EventSource EventId 23，确认 error payload 不包含配置的 header value。
4. 严格串行结果为 Observability 44/44、Unit 1675 passed / 4 skipped、Integration 1011 passed / 357 skipped、Python discovery 716 passed / 27 skipped；Windows Kubernetes render/schema/lint 为 22 valid、0 invalid、0 errors、0 skipped，KubeLinter passed，attempt `41c0d8fea563446e80ab0571620a9771` artifact terminal `passed`。
5. loopback Collector 只模拟 OTLP 成功/unauthenticated wire response，不是生产 Collector/backend。auth policy、credential overlap/rotation/revocation、TLS/企业 CA/SAN/证书生命周期、mTLS、wire compression、retry/queue/backpressure、跨网络故障和 backend histogram/temporality 仍未验收；本轮不改变 `openai-transport/v8`、`semantic-kernel-json/v10` 或 replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


## 第九十三轮：OTLP Gzip 真实 wire 与 durable terminal authority（2026-08-25）

1. OpenTelemetry 侧继续对照官方 `GZipHttpContent`、`OtlpGrpcExportClient`、`OtlpGrpcExportClientTests` 与 OTLP exporter specification。生产 `AddAgentObservability` wiring 在真实 Kestrel TCP loopback 上新增 HTTP/protobuf 与 gRPC Gzip traces/metrics 合同：前者核对 `Content-Encoding: gzip`、Gzip magic 与解压后 protobuf；后者核对 `grpc-encoding: gzip`、compressed frame flag、big-endian compressed length 与解压后 protobuf。两条路径都确认 credential 不进入解压后的 payload。
2. durable execution 侧对照 [LangGraph durable execution](https://docs.langchain.com/oss/python/langgraph/durable-execution) 的同步 durability 原则：下一步或可观察状态不能先于 durable checkpoint。完整 Integration 暴露本项目 `GetAsync` 的 check-then-clone TOCTOU 后，改为锁内 clone 并对同一 clone 判断 terminal；任何 leased terminal projection 都必须重读 durable authority，未通过 fenced persistence 的 loser terminal 不再可见。该对照仅用于 checkpoint/可见性设计原则，不声明 LangGraph API、状态机或 wire compatibility。
3. durable events 已直接从 store 分页读取，不存在相同的内存 projection 窗口。winner terminal 与本地 loser 分歧时，Manager 标记 lease loss、清除 lease、取消 loser 并刷新 winner snapshot。继续审计发现 `Idempotency-Key` replay 也可能经 cache freshness 选择泄漏 fenced persistence 前的本地 loser terminal；durable replay 现直接使用幂等事务返回的 store authority snapshot，cache 仅保留给本地 leased execution。修复前真实回归为 `Expected Running / Actual Succeeded`。
4. 严格串行结果为 Observability `46/46`、durable authority 相邻定向 `3/3`、新 replay 竞态压力 `25/25`、Unit `1675 passed / 4 skipped`、Integration `1024 passed / 357 skipped`；Release build 为 `0 warnings / 0 errors`。本地 SDK exporter 的 Gzip wire framing/decompression 已验证，但真实 Collector compatibility、CPU/延迟/容量/queue/backpressure/丢数仍未验证；durable 回归也不替代真实 SQL、多 Worker、网络分区、HA/failover 或 exactly-once 副作用验收。
5. 本轮不改变 `openai-transport/v8`、`semantic-kernel-json/v10` 或 replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第九十四轮：durable authority-only read surface（2026-08-25）

1. 继续按 durable execution 的 authority-first 原则审计公开 API：生产 `AgentJobsController` 已只调用 `GetAsync`/`GetEventsAsync`，但 `AgentJobManager` 仍公开同步 `Get`/`GetEvents`，后两者只读 process-local cache，会绕过 durable SQL reload、leased terminal authority 检查和 store event paging。
2. 先添加 public reflection regression；修复前真实失败并列出两个同步方法。随后删除公开同步 surface，将 local-only 实现收窄为私有 `GetLocalSnapshot`/`GetLocalEvents`，local 模式仍经异步入口复用，durable 模式不再有可误选的同步读取 API。
3. 严格串行定向结果为 surface `1/1`、`AgentJobStoreTests 14/14`、`DurableAgentJobManagerTests 78/78`；完整 Unit `1675 passed / 4 skipped`、Integration `1024 passed / 357 skipped`，Release build `0 warnings / 0 errors`。这属于 API-surface 与本地并发回归，不声明真实 SQL、多 Worker、network partition、HA/failover 或 exactly-once 已验收。
4. 本轮不改变 `openai-transport/v8`、`semantic-kernel-json/v10` 或 replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第九十五轮：Retry submission idempotency（2026-08-25）

1. 继续对照 [LangGraph](https://github.com/langchain-ai/langgraph)、[LangGraph checkpoint](https://github.com/langchain-ai/langgraph-checkpoint)、[LangGraph durable execution](https://docs.langchain.com/oss/python/langgraph/durable-execution)、[Temporal](https://github.com/temporalio/temporal) 与 [Temporal .NET SDK](https://github.com/temporalio/sdk-dotnet)。共同可借鉴的原则是：恢复/重试使用稳定业务 operation identity，确定性 workflow 状态与有副作用 activity 分层，未知派发先查询/对账而不是盲目重发。这里只做原则对照，不声明与任何项目的 API、状态机、history、checkpoint 或 wire protocol 兼容。
2. 本项目的 retry endpoint 过去每次调用都会创建新的 child Job；客户端在 timeout、断连或响应丢失后无法安全判断第一次提交是否成功。现在 `POST /api/jobs/{jobId}/retry` 支持可选稳定 `Idempotency-Key`，fingerprint 绑定 parent Job 与语义 `AgentRunRequest`，raw key 只保存 SHA-256 digest。等价重放返回同一 child 与 `Idempotency-Replayed: true`，首次为 `false`；冲突为 `409`，非法/多值为 `400`，queue full 为 `429 + Retry-After: 30`，admission unavailable 为 `503`。
3. local/file 通过 submission lock 线性化，durable 通过 `TryCreateIdempotentAsync` SQL transaction 提供跨实例 authority；失败补偿不允许留下 replay ledger 或 child cache。新增 endpoint/file 与 durable 多 Manager 竞态、跨 parent conflict、restart、queue saturation、admission/store failure 回归，定向分别为 `46/46` 与 `109/109`。
4. 严格串行完整结果为 Unit `1675 passed / 4 skipped / 0 failed`、Integration `1024 passed / 357 skipped / 0 failed`，Release build `0 warnings / 0 errors`。这些测试证明代码和本地 store 合同，不证明真实 SQL、多 API/Worker、network partition、`KILL SPID`、HA/failover 或外部副作用 exactly-once；上线前仍需现场验证一个 child、一个 replay=false、其余 replay=true，并确认 conflict/admission/store failure 不产生伪 ledger。
5. 本轮不改变 `openai-transport/v8`、`semantic-kernel-json/v10` 或 replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第九十六轮：Retry submission rate-limit parity（2026-08-25）

1. 对照 ASP.NET Core 官方 [rate limiting 文档](https://github.com/dotnet/AspNetCore.Docs/blob/main/aspnetcore/performance/rate-limit.md) 与 `dotnet/aspnetcore` 的 endpoint-aware named-policy 设计：named policy 必须显式挂到每个受保护 endpoint；global limiter 不等价于“新 durable work”专用配额。生产 agent 应按资源消耗语义统一保护 create、retry、resume 等入口。
2. 本项目审计发现 `POST /api/jobs` 有 `job-submission` policy，而同样创建新 child Job 的 `POST /api/jobs/{jobId}/retry` 原先没有。攻击者可对终态 parent 轮换 idempotency key，绕过 `JobSubmissionPermitLimit` 并持续触发 admission、SQL transaction 与 queue pressure。
3. retry 现显式启用同一个 `[EnableRateLimiting("job-submission")]`。新增 HTTP 回归把 permit limit 设为 1：current credential 先 create 后 retry 得到 `429 + Retry-After: 3600`；next credential 对随机 parent retry 得到 `404`，证明 create/retry 共用 named policy但仍按 credential partition 隔离。定向 `ApiSecurityEndpointTests` 为 `7/7 passed`；严格串行完整回归为 Unit `1675 passed / 4 skipped / 0 failed`（1679 total）、Integration `1025 passed / 357 skipped / 0 failed`（1382 total），Release build `0 warnings / 0 errors`。
4. 本地回归不证明跨 API Pod、Ingress/API gateway 或 tenant-wide distributed quota。生产仍需从集群外执行 create→retry、retry→create、不同 credential、Pod rollout/restart 和并发 burst，记录 deployment 总吞吐与 permit reset；若 SLO 要求全局公平性，必须接入受信 principal 和分布式 limiter。本轮不改变 retry idempotency/SQL authority、`openai-transport/v8`、`semantic-kernel-json/v10` 或 replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 验证快照

2026-08-25 对当前工作区执行严格本地回归：

- `dotnet restore CodingAgent.slnx --locked-mode`、`python tools/ci/validate_repository_text_hygiene.py .`（683 files）与 `dotnet format CodingAgent.slnx --verify-no-changes` 通过；Release 与 Debug build 均为 0 warnings / 0 errors；
- Unit：1675 passed / 0 failed / 4 skipped（1679 total）。4 个 skip 是当前 Windows 环境不适用的 Unix file-mode/reparse 用例；
- request/response buffer budget 定向回归：35 passed / 0 failed / 0 skipped；覆盖 weighted/strict FIFO、queue-full 保持、cancel/timeout/grant 后 waiter 与 request queued-byte gauge 归零、request cancellation/grant 250 次和 response cancellation/grant 100 次竞态、两侧各 100 次 timeout/grant 竞态、hostile observable listener 隔离、admission wait fast-path/queue-full 无样本、固定 outcome、setup-failure、exact sample count，以及 `InstrumentAdvice` short-second buckets。当前 OTLP/Observability 定向回归为 46 passed / 0 failed / 0 skipped，并从官方 1.17.0 header parser reflection、真实 exporter options/metric points 验证 headers、shadow environment fail-closed、compression、bucket、queued-byte、三种 reader temporality、两种 default histogram aggregation、Production HTTPS/`AllowInsecureEndpoint=false`、`Cumulative` 与 explicit bucket enforcement。其中原有 3 项与新增 2 项 Gzip 测试合计 5 项，均为生产 exporter wiring 的真实 Kestrel TCP loopback wire 合同；本地 SDK exporter 的 HTTP/protobuf 与 gRPC Gzip framing/decompression 已验证，但该结果仍不是外部 Collector auth policy、rotation/revocation、Collector decompression/compatibility、CPU/延迟/容量/queue/backpressure/丢数、provider、计费、Collector TLS/mTLS/backend 或 Pod memory/OOM 验收；
- Integration：1025 passed / 0 failed / 357 skipped（1382 total）。Restore/runtime-observation 专项 `67/67 passed`；SQL restore 专项 `1 passed / 9 skipped`，9 个真实 SQL 用例因本地主机没有 master connection 而未执行；其余 skipped 项也包含真实 SQL Server、真实 Docker daemon 与平台特定用例，不能计为生产验收；
- Python CI validator/mutation：716 passed / 0 failed / 27 skipped（743 total）；Kubernetes production contract `268/268 passed`，target acceptance contract `56 passed / 0 failed / 5 skipped`，Production workflow contract 专项 `10/10 passed`；Replay、cleanup rollback、submission admission、release pushed-digest、repository text hygiene 与 Kubernetes production contract validator 均实际通过；27 个 skip 主要是当前 Windows 权限下不可创建 symlink 或仅适用于 POSIX/Linux 的安全语义；
- 独立 restore artifact 重新发布并通过 fail-closed isolation validator：56 files、27 dependency libraries、13,641,163 bytes；first-party closure 仅含 Domain、EventRetention.Core、EventArchive.Core 与 EventArchiveRestore，entrypoint SHA-256 为 `35d6b4e99412b38d1a676f34986bcf455a34dd8d220100f4dbc8abaa13344c00`，dependency manifest SHA-256 为 `01efe4185476ba2d951d58feba943fa3d2ed1f34d4d0bb5f8870a275d08a15dc`，SQL SHA-256 为 `c807f9733938a6376e161f022e2b9b3168fd07ff90a61a6f54ad6aa5f441700b`；
- NuGet direct/transitive vulnerability audit 未发现漏洞；actionlint 1.7.12 与 checksum-pinned ShellCheck 0.11.0 通过；
- Windows Kubernetes render/strict-schema/security-lint 静态 Gate 实际通过：kubeconform 22 valid / 0 invalid / 0 errors / 0 skipped，KubeLinter passed，attempt-bound artifact `41c0d8fea563446e80ab0571620a9771` 验证为 terminal `passed`；这不是目标 Kubernetes admission 或独立 observer 的现场验收；
- 当前主机仍没有 Docker CLI/daemon、可用 WSL distribution、真实 SQL Server 或目标 Kubernetes 凭据，因此没有执行 mandatory SQL runtime、真实 Docker lifecycle/mTLS、kind cluster admission、target-cluster acceptance、独立 observer 的真实 Kubernetes 读取、GitHub Actions/OIDC/Fulcio/Rekor/GHCR 发布链、KMS/HSM/WORM custody、HA/failover、network partition 或 RTO/RPO；PowerShell manifest Gate、Git Bash ShellCheck、synthetic DSSE 与静态/mutation 合同不能替代这些真实基础设施 Gate；
- 本地结果证明仓库内合同、publish surface、fake/in-memory 与真实 loopback socket integration；loopback 结果没有替代真实 provider、企业代理、SQL Server、Docker、Kubernetes、权限、跨网络断连、并发、failover 和生产故障注入验收。

## 当前相对优势

1. **写权限集中**：模型不直接写盘，只有 `PatchApplier` 执行经过路径、哈希、操作和大小校验的 Patch。
2. **候选与审核可并行，集成保持确定性**：减少延迟但不把并行冲突带入真实项目。
3. **上下文有结构和预算**：Roslyn 图、目标优先排序、分层字符预算和源文件字节上限共同控制输入。
4. **真实项目集成可回滚**：隔离验证后才写真实项目，最终验证失败恢复快照。
5. **Git 提交比通用 Agent 更保守**：精确 pathspec，并主动禁用/拒绝多个隐式外部执行点。
6. **回滚授权工具与执行面分离**：cleanup rollback preflight 从 exact production image 以只读 PVC、稳定双遍和固定脱敏结果运行，不把 health green、损坏 JSON 忽略或单次目录遍历当作回滚授权。
7. **高权限审批凭据分层、可中央撤销且可排空**：authentication factor、credential instance、principal 与 authorization binding 分离；同一 Actor 支持多 binding，专用 Header、SQL-backed request-time central revocation 与 rollout defense-in-depth 均 fail closed，readiness 会在撤销源不可验证或有效 coverage 不足时排空。

## 仍未解决的高优先级风险

| 优先级 | 风险 | 下一步 |
|---|---|---|
| P0 | Production 已强制 `dotnet restore/build/test/format` 经过 isolated backend，但不可信 MSBuild target、analyzer、NuGet/build script 的真实 Docker 边界尚未验收 | 在 remote mTLS Docker/目标 Worker 上验证 exact pushed image、rootless/低权限用户、read-only rootfs、mount/network/process/resource limits、daemon/image drift、timeout/kill/reconcile 与故障注入；在此之前不得把配置中的 `RequireIsolation=true` 写成 sandbox 已验收 |
| P1 | approval、Developer baseline/materialization/completion/abort 终态、round prompt/action/observation/cursor/budget、Completed immutable result 与 workspace creation 的一个 markerless 窗口已可恢复，physical session cleanup 也有 custody；replay schema v2 已冻结 expected receipt，并覆盖 run-attempt/prepare/dispatch/observation writer provenance、structured compatibility decision、target-byte admission 与 detached public-key trust chain，但 plan/work-item、Git cleanup/commit/cherry-pick、Docker 与完整图 checkpoint 仍不齐；sequence floors 仍依赖外部受保护控制面，尚无独立 durable anti-rollback | 保留 legacy `ExpectedReceiptSchemaVersion=NULL` 与 writer identity 双 `NULL` 的未知语义，禁止伪 backfill；独立签名 target-environment attestation与 in-process command exact tool artifact binding已落地；保持 deployment-level signed route 的 Job freeze/Worker exact-claim语义；继续建立 expected-to-handler/writer binding、remote MCP/authenticated provider session identity、external/remote tool server artifact/capability/session identity、具体 Host/Docker/Kubernetes workload/container lifecycle/capture identity、必要的 node identity，以及 sequence-floor 的外部不可回滚 custody。在此之前保留 `ActiveRunCompatibilityUnprovable`，不能把 protocol 字符串、tag、InputHash、expected/actual receipt 相等、signed grant、result replay、本地 cleanup custody 或重跑整个 Orchestrator 当作跨 build/所有副作用兼容证明 |
| P1 | 固定任务 Evaluation Gate 已加入内容寻址 fixture registry、suite/registry/fixture/Job 的 Windows/Linux native no-follow/hardlink/stable-read 检查、跨 registry/递归枚举/逐文件验证周期冻结 canonical non-link 的 Fixture-root native identity、跨枚举与逐文件验证周期冻结 canonical non-link 的 Job-root native identity、Job 终末 exact-set 与逐文件复读、registry raw-byte digest、文件漂移检测、evidence v2，以及 attempt-unique canonical output、`CreateNew`/durable flush/no-replace/stable reread 的 never-overwrite publication，并能拒绝 missing/unknown/duplicate/cherry-picked Job 与已有/竞态 evidence；但 registry/`SourceIdentity` 仍不能证明 Agent 实际使用这些 bytes，且尚无受信 publisher/provider runner、Linux 实机矩阵、WORM backend 和经审核生产 baseline | 在受保护 CI 建立 reviewed fixture publisher、不可变 bundle/object version、只读 mount、固定模型/参数 runner、runner/workload identity 与 OIDC/in-toto/SLSA-style provenance 绑定；每个 run/attempt 使用独立输出目录并立即发布到 immutable backend，保留全部 attempts，不能用手工 registry/Job JSON 或任意历史目录生成 baseline |
| P1 | 声明式 executable capability、workspace/argument containment、isolation requirement、reviewed environment profile，以及 command approval 的 factor/credential-instance/principal/multi-binding RBAC、dedicated Header、SQL-backed request-time central revocation、rollout defense-in-depth、readiness drain 与 SQL one-shot authorization 已落地；仍缺企业 OIDC/mTLS/PAM、自动签发、双人复核、外部可信 anti-rollback、remote MCP/provider capability 与 authenticated session identity | 在真实 SQL/集群验证多 scope 隔离、同 binding 轮换、跨 binding 授权、跨 API Pod 即时 revoke、SQL failover/network partition、ledger rollback 和 Secret rollout；建立外部不可回滚 high-watermark custody；接入 MCP/remote provider 前定义 server/tool/artifact/session identity、headless deny 和执行点重校验；保留 Host Git 未隔离的风险 |
| P1 | SQL Job/Event 仍持续 append；已有只读 retention/archive/custody 与独立 File/marker-bound 空 SQL restore、三遍 archive 读取、policy/observation direct 各三次/recovery 各两次稳定验证、v3 prepared receipt、commit 后 committed-target readback、v4 direct/recovered authenticated evidence、SELECT-only recovery identity、最小 restore dependency closure 和 publish-time fail-closed artifact validator；SQL 原生 DML/DDL permission-denial 测试也已固定进 mandatory Gate，但本机未真实执行。signed observation 只证明 pinned organizational key 对 short-lived statement 签名，真实 observer 正确性、image/sandbox/egress/workload identity enforcement、SQL 权限拓扑、Always On/failover/network partition、KMS/WORM、应用读兼容、RTO/RPO、离线 delete executor 和容量 SLO 未验收 | 在受保护 CI 确认真实 SQL restore/recovery tests 零 skip，并记录原生错误码与 archive/target/receipt/evidence/policy/DSSE/trust-bundle hash 不变；在目标 Kubernetes/operations runner 用独立 observer 执行 image mismatch、sentinel secret、writable mount、egress escape、stale/revoked key、sequence rollback 与 workload identity negative tests；在真实 SQL snapshot/immutable copy 上用分离的 restore/recovery operations identity 演练 commit acknowledgement 丢失、evidence publication failure、权限撤销、KILL SPID、read-only routing/failover 与应用读验证，再建设批次/锁/log 预算、审批/审计完备的 delete executor；在这些证据完成前不删除 source |
| P2 | 完整文件 Patch 对大文件仍昂贵 | 为 C# 引入 Roslyn `SyntaxEditor` 或结构化区块 Patch，并保留原始节点哈希 |

## 明确不采用

1. 不把任意 Shell 暴露给模型。
2. 不让 Planner、Reviewer 直接写文件。
3. 不在缺少幂等 checkpoint 和冲突证明时自动续接真实项目写事务。
4. 不为了“看起来像多 Agent”而默认增加角色；优先优化上下文、策略、预算、评测和确定性门禁。
5. 不把 Git 安全配置宣传为完整沙箱；它只缩小 Git 自身的隐式执行面。

## Current replay tuple 与运行时 TLS 边界

- 当前 replay tuple 固定为 durable command schema `8`、Docker descriptor `command-execution-environment/docker/v11`、target schema `6` 与 `command-target-environment/v6`。reviewed manifest raw bytes 的 SHA-256 固定为 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。durable schema `6`、Docker v9、target schema `4` 与 `command-target-environment/v4` 仅允许 terminal historical/read-only；current Worker 不得领取或接管使用该 historical tuple 的 active operation。
- Docker v11把 CA bundle解释为 unordered trust-set，把 client certificate chain解释为 ordered leaf-first verified chain；第一个 client certificate必须与 private key匹配，并绑定 client leaf DER与 public-key SPKI digest。private-key bytes不进入 durable hash，Docker CLI只消费进程生命周期内创建的 private read-only regular-file snapshot。snapshot root固定为版本化 `docker-tls-snapshots-v3`：root只允许`.custody.lock`与最多256个`tls-v1-{pid}-{processStartUtcTicks:x16}-{64-lowercase-hex nonce}`实例目录；实例exact布局为`owner.lock`、`ca.pem`、`cert.pem`、`key.pem`。`.custody.lock`以排他lease串行化reap/create，`owner.lock`以`FileShare.None`持有到provider Dispose/进程退出；reaper只在目录至少5分钟、PID+精确进程启动时间（Windows可用时再比对session ID）证明incarnation已失效、且能取得owner独占custody后删除，也可清理满足安全partial布局且无owner marker的中断创建；live、too-young或仍持锁目录保留，future timestamp、malformed/unknown metadata、权限/布局/容量漂移全部fail closed。v2 namespace不被v3自动采用或删除。Unix root/实例目录为`0700`、PEM/`owner.lock`为`0400`、`.custody.lock`为`0600`；Windows root/实例目录使用owner=current SID的protected exact DACL，PEM/`owner.lock`只给普通owner `Read|Synchronize`，`.custody.lock`给owner full control，SYSTEM/Administrators保留`FullControl`。每次解析在读取前后重新验证权限、regular non-reparse exact布局、证书/私钥语义与identity。v11还要求daemon server leaf DER SHA-256与server public-key SPKI SHA-256双pin；TLS probe失败时Docker CLI invocation为零。当前限制必须保留：同一服务SID/admin仍是信任边界；Unix advisory/file-share lock不能抵御同UID恶意非协作进程；未知或畸形residue会保留并阻断新snapshot，需operator处置；5分钟门槛意味着crash后不会立即回收；Dispose cleanup仍为best-effort；probe与Docker CLI仍是两条TLS连接；真实Windows服务SID+remote mTLS daemon现场验收仍未完成。
- Kubernetes TLS 输入必须来自 versioned immutable Secret（例如 `coding-agent-docker-client-tls-v0000`）。projected source 只挂载给 non-root initContainer；该 initContainer 以 UID:GID `1654:1654` 将 `ca.pem`、`cert.pem`、`key.pem` 复制到 `medium: Memory` 的 `emptyDir`，并验证输出为 UID:GID `1654:1654`、mode `0400` 的 regular non-link files。Worker 只读挂载 materialized 目录，不直接挂载 source Secret。
- real cluster gate 除四个 server-side dry-run admission 输入外，还必须在 kind 的真实 kubelet 上运行隔离 TLS materialization probe；evidence schema 为 `coding-agent-kubernetes-cluster-admission/v3`，且 `runtimeTlsMaterializationProbe=true`。独立artifact lifecycle schema为 `coding-agent-kubernetes-cluster-admission-artifacts/v1`，要求attempt-bound terminal state、逐文件length/SHA-256、递归kind diagnostics安全扫描、cleanup evidence、workflow finalizer和fail-closed专用upload。该 probe 不启动 production Worker，不验证证书语义，也不验证 production CNI/CSI；因此不能替代真实生产集群或真实远程 Docker mTLS 验收。


## 第九十七轮：Durable run-attempt absolute deadline（2026-08-25）

| 对象 | 官方能力/实现 | 对本项目的生产结论 |
|---|---|---|
| [Temporal .NET SDK](https://github.com/temporalio/sdk-dotnet) / Activity timeout model | `Schedule-To-Close` 覆盖一次 Activity execution 的 retries，总预算与单次 `Start-To-Close` 分离；timeout/history 由 durable service 决定，而不是某个 Worker 的 wall clock 单独决定。 | run-attempt deadline 必须覆盖 Worker restart、lease takeover 与 retry；每次接管重新启动本地 timer 会赠送预算，不能接受。 |
| [OpenAI Agents Python](https://github.com/openai/openai-agents-python) | `RunState` 支持暂停、序列化和恢复 agent run；恢复的是已有 run state，而不是新建一次不相关执行。 | durable resume 必须保留已冻结的 total duration 与 LLM dispatch budget；不能因 approval resume/takeover 重置。 |
| [LangGraph](https://github.com/langchain-ai/langgraph) durable execution | checkpoint/persistence 支持中断后继续和重放；side effect 仍需 deterministic/idempotent handling。 | checkpoint 解决“从哪里继续”，不自动解决“还能否派发”。最后授权必须由 SQL deadline/fence/budget 共同决定。 |
| 本项目 | `AgentRunAttempts.DeadlineAt` 在首次 prepare 时由 SQL `SYSUTCDATETIME()` 冻结；Action `51046` 与 LLM `51045` 在最后 dispatch authorization 拒绝逾期新副作用，已 dispatch 的 observation/verification/finalization/cleanup 继续收敛。 | 语义接近 total execution timeout，并额外与 durable side-effect journal、lease fence 和 manual recovery 结合；本地 cancellation 只是优化，不是 authority。 |

本轮还修复了 deployment-only 风险：旧脚本在 deadline/budget transaction commit 后才创建 LLM deadline trigger，存在在线升级空窗。现在 `CREATE OR ALTER TRIGGER agent.TR_AgentRunAttempts_EnforceLlmDispatchDeadline` 位于同一显式 transaction，独立 batch 满足 SQL Server 的 trigger DDL 规则，`COMMIT TRANSACTION` 位于 trigger 成功之后。静态回归锁定顺序；真实 SQL configured 回归设计为在 commit 前从第二 session 发起 update，必须先被 schema lock 阻塞，commit 后再由 `51045` 拒绝。

差距仍需明确：本机无真实 SQL Server，新增 migration concurrency case 被 skipped；因此尚未完成真实旧/新 Worker 混跑、migration session crash/rollback、`KILL SPID`、网络分区、SQL 时钟边界、Always On/failover 和 deadline 附近外部副作用 exactly-once 验收。生产发布仍要求 submission freeze、Worker drain、备份、schema/readiness/permission preflight 和 rollback drill；原子 DDL 不能替代这些门禁。

本轮严格串行本地证据为 Release build `0 warnings / 0 errors`、Unit `1678 passed / 4 skipped / 0 failed`、Integration `1027 passed / 361 skipped / 0 failed`、text hygiene `683 files`、format verify 通过，以及 Kubernetes attempt `41c0d8fea563446e80ab0571620a9771` 的 6-file artifact contract 通过。真实 SQL case 计入 skipped，不计入通过。


## 第九十八轮：Workspace physical side-effect durable dispatch（2026-08-25）

| 对象 | 官方能力/实现 | 对本项目的生产结论 |
|---|---|---|
| [OpenAI Codex sandbox](https://github.com/openai/codex/blob/main/docs/sandbox.md) 与 [exec policy](https://github.com/openai/codex/blob/main/codex-rs/execpolicy/README.md) | sandbox、网络/文件系统边界、命令策略与审批是不同层；policy 可以在执行前拒绝或要求升级权限。 | workspace custody 不能只靠 shell 字符串、目录命名或一次审批。执行前 policy、物理隔离、durable checkpoint、lease fencing 和执行后证据必须同时成立。 |
| [Gemini CLI checkpointing](https://geminicli.com/docs/cli/checkpointing/) 与 [sandbox](https://github.com/google-gemini/gemini-cli/blob/main/docs/sandbox.md) | checkpoint 保存可恢复的项目状态，sandbox 限制工具执行环境。 | checkpoint 解决“恢复什么”，不把已经发出的 `git worktree add/remove/update-ref` 自动变成 exactly-once；恢复必须读取 durable dispatch state 和物理 Git 证据，不能重新派发。 |
| [SWE-agent trajectories](https://swe-agent.com/latest/usage/trajectories/) | trajectory 保存 action、observation 与运行轨迹，便于审计、调试和评估。 | trajectory 是审计证据，不是执行点授权，也不能替代 SQL fencing、Git registration/reference 检查或 compare-and-delete。 |
| [OpenHands runtime security](https://docs.openhands.dev/modules/usage/runtimes/security) | runtime sandbox、网络风险与 confirmation policy 分层处理；容器隔离本身也不是绝对安全边界。 | 高风险 workspace/Git 副作用必须同时有 runtime isolation、显式 policy、durable dispatch checkpoint 和人工恢复边界；confirmation 不能代替 sandbox，sandbox 也不能代替副作用 journal。 |

本轮把 Git workspace 的每个不可逆物理调用拆成 durable dispatch 和证据收敛：`Creating -> GitWorktreeCreateDispatched -> physical create -> marker -> Active`；清理为 `Active -> CleanupPending -> GitWorktreeRemovalDispatched -> physical removal -> GitWorktreeRemoved -> GitBranchDeletionDispatched -> compare-delete -> Cleaned`。`Delete` 模式冻结 exact branch object ID；`PreserveGitBranch` 在 worktree removal 后验证同一 branch generation。所有 transition 都要求当前 lease owner 与 fencing token，旧 Worker 不能推进状态。

修复了真实中断窗口：物理 worktree 已创建成功、但 marker atomic write 因 cancellation/IO 中断时，Git checkpoint 保持 `GitWorktreeCreateDispatched`，下次只允许验证 exact registered、non-bare、non-detached、non-prunable、同 branch/ref/HEAD、clean status 与 project root 后补 marker 并激活；不得再次执行 `git worktree add`。marker 临时文件必须由 `finally` 清理。Restricted-copy 没有等价 Git registration 证据，因此 markerless incomplete creation 仍进入 `workspace-creation-incomplete` 人工恢复。

已派发状态统一 fail closed：不确定的 create/remove/branch-delete 结果分别使用 `git-worktree-creation-outcome-unverified`、`git-worktree-removal-outcome-unverified`、`git-branch-deletion-outcome-unverified`；命令明确失败使用对应 `*-command-failed`；创建结果存在但 registration/HEAD/cleanliness 不符合 durable identity 时使用 `git-worktree-creation-unverified`。进入 `ManualRecovery` 后 Worker 不会自动清除，也不会把状态倒回 dispatched 后重试。

SQL migration 继续在 schema 文件开头的显式 transaction 内跨 `GO` 执行。`State`、`MarkerState`、`Lifecycle` 和 `CleanupIntent` 四个 workspace CHECK constraint 都由 deployment principal 以 `WITH CHECK` 重建并重新信任；Restricted-copy legacy cleanup 可安全补 `CleanupMode=Delete`，但 Git cleanup 若缺冻结 branch object ID 必须以 `51031` 中止并回滚，禁止从可能已经前进的 `BaseHeadSha` 猜测。新增 configured SQL 回归会把四个 constraint 置为 `NOCHECK` 后重跑 schema，要求全部恢复为 enabled/trusted；当前没有配置真实 SQL Server，因此该用例是 skipped，不算生产数据库验收。

本地证据新增两层：fake process fault injection 覆盖 create marker cancellation、branch-delete indeterminate 和 stale fencing；真实本机 Git CLI 覆盖物理 `worktree add` 成功后取消、marker/temp 不存在、下一次 evidence-only recovery 且 create count 不增长。它们仍不能替代真实 SQL Server、至少两个 Worker、共享 RWX/CSI、Pod/节点强杀、Git 版本差异、网络文件系统 rename/delete 竞态和生产备份/回滚演练。本轮不改变 `openai-transport/v8`、`semantic-kernel-json/v10` 或 replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百轮：Docker mTLS snapshot v3 crash-residue custody/reaper（2026-08-26）

| 对象 | 官方能力/实现 | 对本项目的生产结论 |
|---|---|---|
| [OpenAI Codex `arg0` janitor](https://github.com/openai/codex/blob/main/codex-rs/arg0/src/lib.rs) | wrapper持有进程生命周期lock；janitor有界扫描，只在成功取得lock后清理，无法取得lock时视为active。 | secret snapshot cleanup同样必须以custody证明而非仅凭mtime/PID；本项目再增加root协调锁、PID+启动时间+session marker、5分钟门槛和fail-closed unknown状态。 |
| [Docker Engine TLS文档](https://docs.docker.com/engine/security/https/) | mTLS client key等价于远程daemon控制凭据，必须限制读取、分发和残留。 | snapshot namespace必须版本化、exact布局、有界，PEM只读且不进入日志/receipt；未知残留宁可阻断新执行也不得宽松递归删除。 |
| [.NET Unix `FileStream`实现](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/IO/Strategies/FileStreamHelpers.Unix.cs) 与 [Unix `FileShare`边界讨论](https://github.com/dotnet/runtime/issues/52700) | `FileShare`可用于协作进程的打开/共享约束，但Unix锁是advisory边界，不能假定能阻止同UID恶意非协作进程。 | `owner.lock`/`.custody.lock`用于同服务实例间协调和crash detection，不宣传为对same-UID攻击的sandbox；same SID/admin仍属于部署信任边界。 |
| [.NET protected DACL API](https://learn.microsoft.com/en-us/dotnet/api/system.security.accesscontrol.objectsecurity.setaccessruleprotection?view=net-10.0) | Windows可关闭继承、固定owner并比较exact ACE。 | root/实例、PEM/owner lease与root custody文件必须使用不同的exact rights，并在每次使用前复验。 |

本轮把namespace升级为`docker-tls-snapshots-v3`。root由`.custody.lock`串行化reap/create；实例名绑定PID、精确进程启动ticks和256-bit nonce，`owner.lock`再冻结session ID与created time并以`FileShare.None`持有。reaper只删除至少5分钟、进程incarnation已证明stale且owner独占lease可获得的exact managed布局；live、too-young或locked目录保留，malformed/unknown/ACL drift/future timestamp/额外entry/oversized/link或容量异常全部fail closed。v2 namespace不会被v3自动采用。

root创建上限为256个实例，并在新建前要求至少一个可用slot。此检查由新增容量测试发现并修复了第257个目录可短暂创建的问题。Dispose与首次lazy Resolve也由同一实例锁串行化。定向`DockerClientTlsMaterialIdentityProviderTests`当前为`45/45 passed`，包含真实Windows child process强杀后的lease释放与回收、并发reaper、PID reuse、partial residue、root custody drift、age/future-time、capacity和Dispose race。

保留边界：same service SID/admin仍可处置parent；Unix advisory锁不能抵御同UID恶意非协作进程；未知残留会保留并阻断新snapshot；5分钟年龄门槛不是即时回收；Dispose cleanup仍是best-effort；TLS probe与Docker CLI仍为独立连接；真实Windows服务SID+remote mTLS Docker daemon、EDR/杀软、SID轮换与主机崩溃现场验收未完成。本轮不改变`openai-transport/v8`、`semantic-kernel-json/v10`或replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

2026-08-26严格串行完整Gate：Release build `0 warnings / 0 errors`；Docker TLS provider定向`45 passed / 0 failed / 0 skipped`；Unit `1713 passed / 4 skipped / 0 failed`（1717 total）；Integration `1035 passed / 368 skipped / 0 failed`（1403 total）；repository text hygiene `683 files`、`dotnet format --verify-no-changes`（583 files、0 changed）、Replay preflight与manifest hash复核、Kubernetes render/strict schema/security lint、Kubernetes production contract及release pushed-digest contract全部通过。Kubernetes attempt为`1a07825deef642a08409df3c21c1583a`，6-file artifact为terminal `passed`。这些结果证明本地仓库合同回归为green；368个Integration skip仍包含未配置的真实SQL/Docker或平台现场Gate，不能计为生产验收。

## 第一百零一轮：durable terminal projection 有界化与 fence-rejection 收敛（2026-08-26）

| 对象 | 官方能力/实现 | 对本项目的生产结论 |
|---|---|---|
| [ASP.NET Core in-memory cache 指南](https://github.com/dotnet/AspNetCore.Docs/blob/main/aspnetcore/performance/caching/memory.md) | 应用必须限制 cache growth，并按容量/过期策略管理进程内对象；进程内 cache 不是 durable history。 | SQL Job history 不能因一次 GET/replay 永久进入 `_jobs`；终态读取 projection 应在返回 snapshot 后精确回收。 |
| [Temporal .NET `TemporalWorkerOptions.MaxCachedWorkflows`](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Worker/TemporalWorkerOptions.cs) | Worker workflow cache 有显式最大 cached workflow 数，用于约束 sticky execution 的进程内占用。 | 借鉴“执行 cache 必须有界、durable backend 承担历史 authority”的原则；不复刻 Temporal replay/cache eviction API，也不声称状态机兼容。 |

本轮把 SQL durable `_jobs` 从“读过即长期保留”收窄为活动执行/短期 projection。无 lease 终态在 startup、store read、replay、decision/cancellation/authority reconcile 和成功终态 commit 后通过 exact instance remove 驱逐；并发 claim 替换后的新 fenced state 不受影响。Local/File provider 行为不变，带 lease 且 commit 结果未知的 terminal 也继续保留并强制 durable authority read。

额外竞态审计发现，明确 `SaveLeasedAsync=false` 后保留 loser 会让较高本地 sequence 干扰 freshness。现在 rejected fence 在清 lease 前精确移除任何 loser projection，且 `LeaseLost` state 后续即使被 stale reference 重新发布，也必须让 durable refresh 获胜。新增 `coding_agent.job_cache.terminal_evictions{reason}`，其中 `lease-rejected` 是需要关联 lease-loss/fencing 调查的异常信号，普通 `store-read` 则是受控回收。

这些改动和 fake-store deterministic tests 不能替代真实 SQL、多 API/Worker、轮询放大、故障转移或长时间内存 soak。生产候选环境仍须记录 working set、GC heap/pause、SQL QPS、GET p95/p99，并验证 fence rejection、winner/loser 和 Pod 强杀。Replay transport/handler 与 manifest hash保持 `openai-transport/v8`、`semantic-kernel-json/v10`、`bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

2026-08-26 本轮严格串行完整 Gate：Release build `0 warnings / 0 errors`；Unit `1713 passed / 4 skipped / 0 failed`（1717 total）；Integration `1043 passed / 368 skipped / 0 failed`（1411 total）；Python CI contracts `743 ran / 27 skipped / 0 failed`；repository text hygiene `683 files`。`dotnet format --verify-no-changes --no-restore`、Replay/Cleanup rollback/Submission admission/Release pushed-digest preflight 与 replay manifest SHA-256 复核均通过。Kubernetes `1.36.0` Windows render、9-schema strict validation、security lint、repository production contract 与 6-file terminal artifact lifecycle 通过，attempt 为 `local-20260826-381bada8cb4a4439ad7416bf73b71e5d`。所有 skip 仍按未验收处理，不能替代真实 SQL、多 Worker、真实 Docker/Kubernetes 和长时间容量 soak。

## 第一百零二轮：digest-pinned SQL Event benchmark production Gate（2026-08-26）

| 对象 | 官方能力/实现 | 对本项目的生产结论 |
|---|---|---|
| [Grafana k6 thresholds](https://github.com/grafana/k6/blob/master/docs/design/020-thresholds.md) | threshold 是明确的 pass/fail 条件；失败让进程以非零状态结束，且可选择 abortOnFail。 | 描述性 latency JSON 不能充当上线 Gate；本工具必须把 approved SLO failure 映射为稳定退出码和固定 check code。 |
| [Temporal benchmark workers](https://github.com/temporalio/benchmark-workers) | benchmark workflow/activities 显式暴露 task queue、iterations、rate、concurrency 等 workload 参数。 | 容量证据必须固定 workload shape，而不是让候选执行者临时改变 page size、startup cap、trial 或样本获得更好数字。 |
| [Temporal benchmark-latency（archived）](https://github.com/temporalio/benchmark-latency) | 独立 harness 明确其 latency workload、依赖环境与结果收集边界；仓库当前已归档。 | 独立 benchmark artifact 有价值，但归档项目或特定场景结果不能自动成为本 Agent 的生产保证；只借鉴边界清晰和独立证据原则。 |

本轮将 `CodingAgent.EventBenchmarks` 从 advisory-only v1 升级为 v2 production Gate：

1. 新增 strict `coding-agent-event-benchmark-policy/v1`，exact raw bytes 在 JSON 解析前绑定 reviewed lowercase SHA-256；16 KiB 上限，拒绝 BOM/NUL、未知/缺失/重复属性、错误 schema、非法范围和非有限阈值。
2. Production policy 只允许 SQL provider，且必须生成 no-replace `--output`；`--replace-output` 仅允许 advisory。File provider 永远不产生 production acceptance pass。
3. Policy 固定 measured/warmup trials、page size、startup projection `MaxEventsPerJob` cap、最低 dataset/sample，以及 startup p95、page p95/p99、full replay p95 和 events/s。固定 `failedChecks` 避免解析自由文本。
4. 初始/最终 discovery 比较 dataset aggregate 与 sampled trajectory metadata，measured startup count 也必须稳定；报告只输出 aggregate delta，不输出 JobId。
5. 每个 measured replay trial 都检查 Sequence、JobId、count、`LastEventSequence`、超页和 cursor，不再只验证第一轮；per-trial total replay mismatch 进入 integrity，防止后续非确定性读取或相互抵消的 trajectory 漂移假绿。
6. 新增总 Event/page-read 预算：运行前按 initial discovery 计算 expected workload，超限时在 measured read 前失败；运行时再次限制异常短页、超页和 over-read。configured/expected budget 都进入报告。
7. 退出码保持分层：3=完整性/样本，4=读取/预算/publication，5=完整性干净但 policy/workload/stability/SLO 失败；integrity 优先于 acceptance。

定向 `EventBenchmarkCommandTests` 当前 22/22 passed。该结果只证明本地 deterministic CLI/policy/budget/integrity 合同；代表性 SQL Server、真实网络/执行计划、多 API/Worker 并发、failover、锁竞争和长时间容量 soak 尚未执行，不能宣称生产验收完成。Replay transport/handler/manifest 保持 `openai-transport/v8`、`semantic-kernel-json/v10`、`bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


2026-08-26 完整 Gate 复核：Release build `0 warnings / 0 errors`；Unit `1713 passed / 4 skipped / 0 failed`（1717 total）；Integration `1059 passed / 368 skipped / 0 failed`（1427 total）；Python CI contracts `743 ran / 27 skipped / 0 failed`；`dotnet format --verify-no-changes --no-restore`、Replay production contract与 replay manifest SHA-256 复核均通过。Kubernetes `1.36.0` Windows render、9-schema strict validation、security lint、repository production contract 与 6-file terminal artifact lifecycle 使用全新 attempt `local-20260826-e2e37772913e428aa3acf1bebcd851fc` 通过；最终 repository text hygiene 验证 `685 files`。所有 skip 仍是未配置或条件性现场 Gate，不能视为真实 SQL、多 Worker、Docker/Kubernetes 或长时间容量验收。

## 第一百零三轮：effective sandbox runtime probe 与 pushed-digest evidence v4（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与不采用 |
|---|---|---|
| [OpenAI Codex Linux sandbox](https://github.com/openai/codex/blob/main/codex-rs/linux-sandbox/README.md) | Linux sandbox把Landlock/seccomp等执行层能力作为可探测feature，并通过实际行为测试决定是否可安全启用。 | 采用“不要只信配置，探测实际 enforcement capability并fail closed”；不采用Codex policy/wire format，也不把本项目Docker证据描述为Codex兼容。 |
| [Gemini CLI sandbox](https://github.com/google-gemini/gemini-cli/blob/main/docs/cli/sandbox.md) | 将Seatbelt、Docker/Podman等sandbox实现作为执行隔离层，并与工具确认/策略分开。 | 采用审批与执行隔离正交、容器是受限执行边界的原则；不复制其客户端配置或用户交互模型。 |
| [OpenHands Runtime](https://github.com/OpenHands/OpenHands/blob/main/openhands/runtime/README.md) | Runtime把agent action放到独立Docker execution server/environment，支持local/remote runtime边界。 | 采用控制面与代码执行runtime分离；本项目仍使用自己的durable journal、daemon identity、capture artifact与cleanup合同。 |
| [SWE-agent Docker](https://github.com/SWE-agent/SWE-agent/blob/main/docs/installation/docker.md) | Docker是执行不可信仓库任务的标准隔离依赖。 | 采用真实Docker作为生产测试必要条件；不把“能启动容器”当作read-only rootfs、capability、cgroup、network和artifact isolation已成立。 |

本轮落地差异：

1. 新增 `sandbox-probe`，由真实sandbox child观测UID/GID、`NoNewPrivs`、seccomp、capability sets、root/tmp mounts、cgroup v2 memory/swap/PIDs/CPU、network interfaces以及workspace/tmp/result目录权限；schema为`coding-agent-sandbox-runtime-probe/v1`，失败返回固定check code和非零exit。
2. mandatory Docker manifest从6项扩展为7项；新增测试经production `DockerCommandExecutionBackend`执行与reconcile，在probe成功后生成绑定instance/resource token、daemon、exact image reference/local image ID、command/capture contracts与probe的`coding-agent-docker-sandbox-runtime-evidence/v1`，随后继续断言container/result/cache volume cleanup；最终acceptance仍要求整项TRX通过。
3. Docker acceptance validator升级到`coding-agent-docker-acceptance-evidence/v4`：严格验证TRX exact set、pushed `RepoDigest`、runtime identity与每一项effective boundary，并把expected-tests/TRX/image-inspect/runtime-probe的length/SHA-256写入报告。leak audit同步接受v4并复验instance/resource token。
4. production/release workflow传入固定probe路径、`1654:1654`、1 GiB、128 PIDs、1000 millicores、128 MiB tmpfs和exact image/daemon。release production-gate validator与mutation tests会拒绝缺失或漂移任何值，避免静态workflow被后续改回fail-open。
5. 2026-08-26 严格串行本地结果：Release build `0 warnings / 0 errors`；Unit `1714 passed / 4 skipped / 0 failed`（1718 total）；Integration `1064 passed / 369 skipped / 0 failed`（1433 total）；Python `727 passed / 27 skipped / 0 failed`（754 total）；format、Replay contract/hash、release validator与repository text hygiene `687 files`通过。
6. 本机没有Docker CLI/daemon，因此7个mandatory Docker tests均为skip；没有Bash或可用WSL distribution，因此本轮未重跑actionlint/ShellCheck。只有GitHub `ubuntu-24.04` real-Docker runner能生成首次runtime evidence，且当前probe明确依赖Linux cgroup v2。remote mTLS、目标Worker、rootless、SELinux/AppArmor、daemon restart/image prune、生产网络/卷和真实故障注入仍未验收。

结论：相较只核对Docker CLI参数或inspect，本项目现在会验证sandbox child的effective runtime state，并把它绑定到exact pushed digest与durable lifecycle证据；但在GitHub runner和目标生产环境真实执行前，这仍是“实现与静态/本地合同已完成、现场Gate待执行”，不是Agent已经完全生产就绪。


## 第一百零四轮：OTLP CA-only mTLS、角色身份隔离与 init runtime evidence v6（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与不采用 |
|---|---|---|
| [OpenTelemetry .NET `OtlpCertificateManager`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/OtlpCertificateManager.cs) | 官方 CA path loader 使用 `X509Certificate2.CreateFromPemFile`，会尝试寻找匹配 private key；client certificate/key 另有装载路径。 | 不把 CA private key 放进生产 Secret；采用应用自有 CA-only loader 与 `CustomRootTrust`。保留 SDK exporter/protocol，不复制内部实现或依赖私有 API。 |
| [OpenTelemetry .NET `OtlpSecureHttpClientFactory`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/OtlpSecureHttpClientFactory.cs) | exporter 通过 HttpClient factory 接入 custom trust/client credential。 | 覆盖公开 `OtlpExporterOptions.HttpClientFactory`，统一 HTTP/protobuf 与 gRPC；额外关闭 redirect/cookie/proxy/default credentials/certificate download，并对 PEM、chain、key 与生命周期执行 fail-closed 约束。 |
| [OpenAI Codex Linux sandbox](https://github.com/openai/codex/blob/main/codex-rs/linux-sandbox/README.md)、[OpenHands Runtime](https://github.com/OpenHands/OpenHands/blob/main/openhands/runtime/README.md)、[Gemini CLI sandbox](https://github.com/google-gemini/gemini-cli/blob/main/docs/cli/sandbox.md)、[SWE-agent Docker](https://github.com/SWE-agent/SWE-agent/blob/main/docs/installation/docker.md) | 同类 agent 把控制面与执行 runtime 分开，并把 sandbox 的实际 enforcement 作为独立能力验证。 | 延续“配置声明不等于 runtime evidence”：Kubernetes 不只审 Deployment spec，还检查 TLS materializer 的真实 init terminal status；但不把这些项目的 policy/wire format 当作本项目兼容合同。 |

本轮落地：

1. OTLP mTLS 使用三个 authoritative 应用路径与自有 secure factory。CA PEM 只能含公开 certificate；CA/client bundle 均 strict UTF-8、有界、去重，client bundle 必须 leaf-first，独立 key 必须唯一且匹配 leaf。server chain 使用 `CustomRootTrust`，client intermediate 使用 offline `SslStreamCertificateContext`；TLS 只允许 1.2/1.3，初始化错误不回显路径或 secret。
2. 本地真实 Kestrel socket/TLS 覆盖 HTTP/protobuf + HTTPS HTTP/1.1、gRPC + TLS HTTP/2、客户端证书认证、无证书握手失败、custom headers、`ForceFlush`、非空 protobuf 与 client intermediate chain。该结果证明当前 SDK/factory 的真实 wire，不代表目标 Collector、企业 PKI、CNI、吊销/轮换、queue/backpressure 或 backend ingest 已验收。
3. Kubernetes 将 Docker Worker、API OTLP、Worker OTLP TLS 拆成三套 versioned immutable Secret。source 只挂给 non-root materializer；应用只读挂载 `medium: Memory` snapshot，文件必须 UID:GID `1654:1654`、mode `0400`、regular non-link。API/Worker client identity 禁止复用，轮换必须创建新版本对象并 rollout。
4. target acceptance 升级到 `coding-agent-kubernetes-target-acceptance/v6`，新增三个 mandatory Secret expectation，并逐 Pod 验证 materializer `initContainerStatuses` 的 exact 数量/顺序/名称、零 restart、空 lastState、唯一成功 terminated 状态、批准 application digest 与 SHA-256 runtime `imageID`；waiting/running/ambiguous/extra/missing/drift 全部 fail closed。
5. 本轮仍不能宣称 Agent “完全生产就绪”。target cluster、真实 Collector/企业 CA、证书吊销与轮换、真实 CNI/CSI、SQL failover、远程 Docker mTLS、长期容量与故障注入仍是现场 Gate；skipped/static/loopback evidence 不得冒充这些验收。
## 第一百零五轮：OTLP TLS SDK alias isolation（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与不采用 |
|---|---|---|
| [OpenTelemetry .NET `OtlpExporterOptionsExtensions`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/OtlpExporterOptionsExtensions.cs) | 标准 CA/client certificate/client key 配置会形成内部 `MtlsOptions`；SDK 默认 `HttpClientFactory` 才使用这组 material。 | 三个应用 TLS 路径保持 authoritative，但不再写入标准 SDK alias；外部通用/per-signal TLS alias 一律 fail closed。 |
| [OpenTelemetry .NET `OtlpCertificateManager`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/OtlpCertificateManager.cs) 与 [`OtlpSecureHttpClientFactory`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/OtlpSecureHttpClientFactory.cs) | 默认 factory 根据 `MtlsOptions` 装载 CA/client identity；官方 CA file loader 与项目的 CA-only strict bundle 语义不同。 | 继续使用公开 exporter protocol/options，但覆盖 `OtlpExporterOptions.HttpClientFactory`；自有 factory 是 CA-only `CustomRootTrust`、client chain 与 private key 的唯一消费入口，不复制 SDK 私有实现。 |
| [OpenTelemetry .NET OTLP `MetricReaderOptions` 文档](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/README.md#metricreaderoptions) | 1.17.0 的 `DefaultHistogramAggregation` setter 不是公开 API，官方 OTLP adapter 通过标准键配置。 | 仅为 default histogram aggregation 保留受审、规范化的进程内 SDK alias；它不包含 TLS material，也不能成为第二套运维配置源。 |

本轮落地：

1. 删除把 `TlsCaCertificatePath`、`TlsClientCertificatePath`、`TlsClientKeyPath` 复制到 `OTEL_EXPORTER_OTLP_CERTIFICATE`、`OTEL_EXPORTER_OTLP_CLIENT_CERTIFICATE`、`OTEL_EXPORTER_OTLP_CLIENT_KEY` 的冗余逻辑。TLS material 现在只有“应用配置 -> 自有 `HttpClientFactory`”一条路径。
2. 新增 provider-materialization 回归：解析真实 `TracerProvider` 后，三个标准 TLS alias 仍必须为 `null`；这样可以发现 SDK options 构造阶段重新注入 alias 的回归。
3. 保留所有标准 TLS shadow 环境变量的启动 fail-closed 合同；错误只报告变量名，不回显路径、certificate 或 private key。
4. 定向回归为 alias isolation、HTTP/protobuf mTLS real-wire、gRPC mTLS real-wire `3 passed / 0 skipped / 0 failed`。本地真实 socket/TLS 不是目标 Collector/企业 PKI、证书吊销与轮换、CNI/CSI、backend ingest、跨网络故障或长期容量验收。
5. 本切片不改变 replay 合同：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百零六轮：OTLP private-key plaintext buffer lifetime（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与不采用 |
|---|---|---|
| [.NET 10 `X509Certificate2.CreateFromPem`](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Security.Cryptography/src/System/Security/Cryptography/X509Certificates/X509Certificate2.cs) | 提供 `ReadOnlySpan<char>` certificate/key 输入，不要求调用方创建 immutable key string。 | client certificate 可继续是公开 string；private key 使用 pinned char[] span 导入，不再生成额外 immutable plaintext string。 |
| [.NET `CryptographicOperations.ZeroMemory`](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Security.Cryptography/src/System/Security/Cryptography/CryptographicOperations.cs) | 明确提供敏感 buffer 的不可优化移除清零原语。 | reader 的 pinned byte[] 与调用方的 pinned char[] 都在 `finally` 中 zeroize；所有 decode/parse/import 失败路径同样清理。 |
| [OpenTelemetry .NET OTLP secure factory](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/OtlpSecureHttpClientFactory.cs) | exporter 需要让 client certificate/private-key identity 持续到 transport 生命周期结束。 | 不宣称所有 key material 立即消失；只消除额外 plaintext input copy，已导入 key handle 由 certificate lease 随 `HttpClient` dispose。 |

本轮落地：

1. 新增 `ReadBoundedUtf8SecretFile`：bounded strict UTF-8、pinned byte[]/char[]，读取后立即清零 bytes；返回的 char[] 必须由调用方 `finally` 清零。
2. `ValidateSinglePrivateKeyPem` 与 `LoadSslClientCertificate` 改为 `ReadOnlySpan<char>`；startup validator 和真实 exporter factory 都不再把 private-key 文件内容物化为 managed `string`。
3. Windows PKCS#12 中间 byte[] 原有 zeroization 继续保留；CA/client certificate bundle 作为公开 material 不套用 private-key secret 生命周期语义。
4. 新增 buffer zeroization 回归，完整 `ObservabilityTests` 为 `55 passed / 0 skipped / 0 failed`；Release build 仍为 `0 warnings / 0 errors`。
5. 限制保持明确：导入后的 private-key handle、OS crypto provider、crash dump、管理员/同身份进程和目标节点 Secret 保护不由 input-buffer zeroization 单独解决；仍需目标环境现场 Gate。
6. replay 合同不变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


## 第一百零七轮：OTLP TLS stable snapshot 与 projected Secret symlink 边界（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与不采用 |
|---|---|---|
| [Linux `struct statx` UAPI](https://github.com/torvalds/linux/blob/v6.14/include/uapi/linux/stat.h) | `stx_ctime`/`stx_mtime` 有固定 ABI offset；调用方必须检查 `stx_mask`，`STATX_MNT_ID` 只有返回时才有效。 | 修正 ctime/mtime 字段映射；强制 `TYPE|MTIME|CTIME|INO|SIZE` result bits，mount ID 按 capability 使用并纳入 state，不把未返回字段当有效证据。 |
| [Microsoft `CreateFileW`](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew) 与 [`FILE_ID_INFO`](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_id_info) | `FILE_FLAG_OPEN_REPARSE_POINT` 控制最终 reparse point 打开语义；share mode 与已打开 handle 的访问/删除兼容性由内核检查；file ID + volume serial 提供 handle identity。 | 最终组件 no-follow，share 仅 read，拒绝 directory/device/reparse；用 128-bit file ID、volume、长度和 write/change time 进行两 handle state equality。unsupported filesystem/identity query fail closed，不降级为 path-only 检查。 |
| [Kubernetes `AtomicWriter`](https://github.com/kubernetes/kubernetes/blob/v1.36.0/pkg/volume/util/atomic_writer.go) | 用户可见 projected volume 文件是指向 `..data` 的 symlink；更新通过原子切换 data-directory symlink 发布。 | 应用不直接消费 projected Secret path；non-root initContainer 把 versioned immutable Secret 复制成 memory `emptyDir` 内的 `0400` regular files。该 materialization 同时避免 final-component no-follow 与 Kubernetes 正常投影语义冲突。 |
| [OpenTelemetry .NET 1.17 `OtlpCertificateManager`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/OtlpCertificateManager.cs) 与 [`OtlpSecureHttpClientFactory`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/OtlpSecureHttpClientFactory.cs) | SDK 默认 loader 面向通用路径装载与 transport lifetime，不提供本项目所需的 bounded/no-follow/identity snapshot 和无路径诊断合同。 | 继续使用公开 exporter API，但 authoritative paths 只由自有 factory 消费；每次 factory invocation 独立重读、strict PEM/chain/key 校验，失败外层不回显 path/key。不要复制 SDK 私有实现或启用 alias 双路径。 |

本轮落地：

1. 新增 Windows/Linux stable regular-file reader：同一 handle 双遍 fixed-time 内容比较，保持 primary handle 后二次 no-follow open，再比较 identity、长度、mtime/ctime/capability 与内容；所有临时 byte buffer 在失败和成功路径清零。
2. Windows 使用 `CreateFileW(FILE_FLAG_OPEN_REPARSE_POINT)` + read-only share + `FILE_ID_INFO`；Linux 使用 `open(O_NOFOLLOW|O_CLOEXEC|O_NONBLOCK)` + `statx(AT_EMPTY_PATH)`。非 Windows/Linux 在配置该 TLS 路径时 fail closed。
3. ABI 复核发现并修正 Linux `statx` ctime/mtime 命名反置，同时把 mtime/ctime result bits 加入 required mask。mount ID 是可选增强，只有 kernel 实际返回时才使用；device + inode 在 primary handle 保持打开期间仍是 replacement identity 基线。
4. 新增 final symlink/reparse、same-length mutation、same-content replacement、startup validation 后 key path 被替换四类回归。Windows 本地 `4/4`，完整 Observability `59/59`；Linux 分支需 Ubuntu CI/真实容器运行证据，不能由本机静态 ABI 复核代替。
5. 保持边界诚实：不拒绝 parent-directory links，不提供三个文件的跨文件原子事务，不保证函数返回后 path 不变，也不对已控制同 Pod/UID/root/kernel 的攻击者作保证。Kubernetes versioned immutable Secret + initContainer materialization + rollout 仍是跨文件版本/目录 custody 基线。
6. replay tuple 与摘要不变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
7. 本轮严格串行复核为Unit `1714 passed / 4 skipped / 0 failed`、Integration `1078 passed / 369 skipped / 0 failed`、Python `773 tests ran / 27 skipped / 0 failed`、Release build `0 warnings / 0 errors`、text hygiene `689 files`；Replay/cleanup rollback/submission admission/release pushed-digest/Kubernetes contracts、production workflow `10/10`与NuGet漏洞审计通过。Kubernetes `1.36.0` Windows静态Gate使用全新attempt `local-20260826-otlp-stable-snapshot-01`，6-file artifact terminal `passed`，kubeconform `22/0/0/0`。checksum-pinned actionlint `1.7.12` 对2个workflow与ShellCheck `0.11.0` 对5个脚本通过；由于没有Bash，wrapper独立 `bash -n` 仍未运行。target acceptance只完成 `99 tests ran / 11 skipped / 0 failed` 的合同测试，没有目标集群凭据或live snapshot。


## 第一百零八轮：OTLP startup/factory 证书语义策略一致性（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与不采用 |
|---|---|---|
| [.NET Runtime `SslStreamCertificateContext` v10.0.0](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Net.Security/src/System/Net/Security/SslStreamCertificateContext.cs) | `Create` 建立 TLS client/server 发送 certificate 所需 context，但不是应用的证书授权策略引擎。 | factory 在构造 context 前对每次新 snapshot 重跑与 startup 相同的有效期、CA BasicConstraints、clientAuth EKU 与 intermediate CA 策略；不把 context 构造成功等同于 material 已获授权。 |
| [OpenTelemetry .NET 1.17 `OtlpCertificateManager`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/OtlpCertificateManager.cs) 与 [`OtlpSecureHttpClientFactory`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/Implementation/OtlpSecureHttpClientFactory.cs) | SDK loader/factory 面向通用配置和 transport lifetime，不表达本项目 startup validator 的完整语义策略。 | 继续只使用公开 `HttpClientFactory` 扩展点，不复制私有实现；共享 semantic helper 同时供 validator 与每次 factory invocation 调用，避免启动后 ordinary-file replacement 绕过授权策略。 |
| [RFC 5280 §4.2.1.12 Extended Key Usage](https://www.rfc-editor.org/rfc/rfc5280#section-4.2.1.12) | EKU 扩展出现时限制 key 用途；扩展缺失不等同于显式禁止 client authentication。 | client leaf 有 EKU 时必须包含 clientAuth；无 EKU 继续允许。没有顺便增加 leaf BasicConstraints、KeyUsage、CA KeyCertSign、完整 chain-to-configured-CA 或 revocation 策略。 |

本轮落地：

1. 抽取 `ValidateCaCertificateBundleSemantics` 与 `ValidateClientCertificateBundleSemantics`，消除 startup validator 与 exporter factory 的 policy drift。
2. 每次 factory invocation 在重新读取 CA/client/key、匹配 leaf/key 后，再检查 CA 当前有效且为 CA、client leaf 当前有效、显式 EKU 包含 clientAuth，以及 leaf 后 intermediate 当前有效且为 CA；失败保持无 path/PEM/key/inner exception 的稳定外层错误。
3. ordinary regular-file replacement 回归覆盖 expired client leaf、wrong clientAuth EKU、non-CA client intermediate、expired CA 与 non-CA trust certificate；另有 no-EKU positive regression 锁定企业 PKI 兼容边界。
4. 最新 Windows 本地完整 `ObservabilityTests` 为 `65/65`。严格串行代码 Gate 为 Unit `1714 passed / 4 skipped / 0 failed`、Integration `1084 passed / 369 skipped / 0 failed`、Python `773 tests ran / 27 skipped / 0 failed`、Release build `0 warnings / 0 errors`、locked restore、format verify、NuGet direct/transitive vulnerability audit与 text hygiene `689 files`。
5. 本批次没有重新执行 actionlint、ShellCheck、独立 `bash -n`、Kubernetes render/artifact、target acceptance 或 direct Replay/cleanup/submission/release preflight；同日较早 `local-20260826-otlp-stable-snapshot-01` terminal `passed`、kubeconform `22/0/0/0` 只作为保留证据，不冒充本轮重跑。
6. replay tuple 与摘要不变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。真实 Collector、企业 PKI、吊销/长期轮换、Linux runtime、CNI/CSI、backend ingest、HA/failover 与故障注入仍未由本地 Gate 证明。


## 第一百零九轮：OTLP runtime identity、expiration readiness 与 Windows chain-store 边界（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与不采用 |
|---|---|---|
| [OpenTelemetry .NET 1.17 `OtlpExporterOptionsExtensions.GetExportClient`](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.17.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/OtlpExporterOptionsExtensions.cs) | export client 构造时调用配置的 `HttpClientFactory`; 没有为应用提供 authoritative TLS files 的持续 watcher/热加载合同。 | trace/metric exporter 共享 runtime baseline；第一次 factory 初始化冻结 CA + ordered client chain identity，后续初始化必须相同。readiness 独立重读 material，但明确不把它描述为 transport 热加载。 |
| [.NET Runtime `SslStreamCertificateContext.Windows`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Net.Security/src/System/Net/Security/SslStreamCertificateContext.Windows.cs) | Windows 为 native TLS context 准备链时会与 CurrentUser certificate stores 交互并加入链证书。 | 测试 helper 按本轮生成证书的 exact thumbprint 自清理，禁止 subject-wide 删除；生产不自动删除系统 store，要求专用服务账户和受审 store lifecycle。 |
| Kubernetes immutable Secret + rollout 模式 | projected Secret 更新与进程内 TLS handler lifetime 不是同一个原子热加载机制。 | 继续使用 versioned immutable Secret + initContainer regular-file materialization + rollout。identity 漂移、到期或 `<=15m` warning 均由 readiness 503 阻断，而不是静默切换。 |

本轮落地：

1. 新增共享 `AgentOtlpTlsMaterialRuntimeState` 和 `AgentOtlpTlsMaterialHealthCheck`；baseline 只含公开 certificate DER identity/fingerprint 与最早到期时间，不保存 private-key bytes。
2. baseline missing/invalid/changed/expired 为 `Unhealthy`; `<= 15 minutes` 为 `Degraded`; 聚合 readiness 对两者返回 503。所有 description 固定脱敏。
3. 真实根因诊断证明此前 15 个 Integration failure 来自测试把 1,443 张短生命周期 chain certificate 留在 `CurrentUser\CA`，而不是 stable reader 或 PEM/key match。清理后无 static lock 的真正 12 路并发 factory 构造连续 10 轮通过，因此未引入进程级 Windows lock，也未扩张 custom trust 策略。
4. 测试生成证书现在按 exact thumbprint best-effort cleanup；`CurrentUser\CA` 在定向、Unit 和完整 Integration 前后均为 `28 -> 28`。生产服务账户 store 的长期轮换、EDR/策略与退役仍是现场 Gate。

## 第一百一十轮：Docker cached admission request-time coalescing（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与不采用 |
|---|---|---|
| [Go `x/sync/singleflight`](https://github.com/golang/sync/blob/master/singleflight/singleflight.go) | 对同一进行中的 key 共享一次 physical call 和结果，避免 duplicate work。 | Docker admission 保持单 physical probe；等待者复用在自己请求期间完成的结果，不因 scheduler delay 越过短 TTL 而把同一 wave 拆成多次 probe。 |
| Docker operation-time daemon admission | destructive/dispatch path 需要 fresh identity，read-only reconciliation 可使用短 monotonic cache。 | `Fresh` 继续要求 `completedAt >= requestedAt`; `Cached` 改为按 `requestedAt < expiresAt` 判断。没有把 fresh operation 降级为普通 TTL cache。 |

本轮落地：

1. 首次完整 Unit 在并行系统负载下真实得到 `Expected 1 / Actual 5`，证明原实现的“lock 后按当前时间重判 TTL”会产生串行 re-probe storm。
2. `CanUse` 现在显式接收 request/completion/expiry monotonic timestamps，并新增到期边界 direct regression；同一 concurrent wave 不再受线程调度延迟影响。
3. 修复后 `DockerRuntimeOperationAdmissionGateTests` `14/14`；完整 Unit `1715 passed / 4 skipped / 0 failed`、Integration `1092 passed / 369 skipped / 0 failed`、Python `773 tests ran / 27 skipped / 0 failed`、Release build `0 warnings / 0 errors`、text hygiene `691 files`、format、四个 direct production validators与 NuGet audit 通过。`ObservabilityTests` `73/73`、Docker TLS probe `12/12`，Windows CA store 保持 `28 -> 28`。
4. 本批次没有执行 mandatory SQL、真实 Docker daemon、Kubernetes live acceptance、Collector/backend、企业 PKI、HA/failover 或 network partition；这些仍不能由本地 green 替代。
5. replay tuple 与摘要不变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百一十一轮：Runtime admission cancellation-isolated physical single-flight（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与不采用 |
|---|---|---|
| [Go `x/sync/singleflight`](https://github.com/golang/sync/blob/master/singleflight/singleflight.go) | 同一 key 的 concurrent caller 共享一次正在进行的 call/result，避免 duplicate work。 | operation Docker、Worker Docker 与 deployment-route gate 在单进程内共享一个 physical flight；caller cancellation 只结束自身 wait，不取消共享 operation。不复刻 Go API、`Forget`、keying 或错误语义。 |
| [.NET HybridCache stampede protection](https://learn.microsoft.com/aspnet/core/performance/caching/hybrid) | concurrent cache miss 会被合并，使一个 caller 生成值、其他 caller 等待同一结果。 | 借鉴 stampede protection 的 ownership 分离；authoritative decision/cache 由 physical flight 完成后统一发布。没有把进程内 gate 描述为 durable cache 或跨 Pod coordination。 |
| Docker/target operation timeout 与 request-time freshness | caller lifetime、physical operation lifetime 与 cache freshness 是三个不同维度。 | caller token 仅传给 `WaitAsync`；physical Docker probe 使用自身 timeout，target verification 完整结束；`Fresh` 仍要求 `completedAt >= requestedAt`，顺序 Fresh 不复用旧结果。 |

本轮落地：

1. 旧实现把共享 physical work 绑定到 leader token；取消回归真实观察到 operation Docker gate `2` 次、Worker Docker gate `3` 次、deployment-route gate `2` 次 physical operation，而期望均为 `1`。
2. 三个 gate 改为 process-wide `TaskCompletionSource` flight，physical work 使用独立生命周期；caller cancellation 只取消自身 `WaitAsync`。取消 caller 不丢弃结果、不触发存活 waiter reprobe，observer/internal failure仍 fail closed并终结 flight。
3. `ProbeAsync`/target fingerprint 的同步启动段由 `Task.Run` 隔离，避免 `CheckAsync` 在返回 `Task` 前被同步阻塞。Docker probe timeout 与 operation `Fresh` request-time semantics 不变。
4. 定向结果：`DockerRuntimeOperationAdmissionGateTests` `15/15`；Worker/route/Docker health Integration filter `59/59`。完整 Unit `1716 passed / 4 skipped / 0 failed`（1720 total）、Integration `1094 passed / 369 skipped / 0 failed`（1463 total），Windows `CurrentUser\CA` 均为 `28 -> 28`；证据目录为 `artifacts/test-results/runtime-admission-cancellation-singleflight`。
5. Python `773/27`、Observability `73/73`、Docker TLS probe `12/12` 与 direct validators 是此前同日保留证据，本轮未重跑。mandatory SQL、真实/remote Docker、cancellation storm 下实际 CLI/process 数量、network partition、多 Worker/Pod、Kubernetes live acceptance、Collector/backend、企业 PKI、HA/failover 与长期故障注入仍是目标环境 Gate。
6. replay tuple 不变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百一十二轮：Prompt memory waiter registration reclamation（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与不采用 |
|---|---|---|
| [.NET `CancellationTokenRegistration.Dispose`](https://learn.microsoft.com/dotnet/api/system.threading.cancellationtokenregistration.dispose?view=net-10.0) | operation 不再需要 callback 时，dispose 会从关联 token 注销 callback，并等待正在执行的 callback 结束（自注销特例除外）。 | queued Prompt waiter 无论成功、取消或异常 completion 都在统一 `finally` 注销 registration；不等待长生命周期 token source shutdown 才回收 callback graph。 |
| [.NET runtime `Task.UnregisterCancellationCallback`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/Threading/Tasks/Task.cs) | Task 进入成功或异常终态后会显式 dispose 已无用途的 cancellation registration，并清空引用。 | 借鉴“终态立即 unregister”原则；不复刻 Task 内部状态机、异常压制或 cancellation 语义。 |
| `CancellationToken.UnsafeRegister` | 不捕获调用方 `ExecutionContext`，适合只依赖显式 state 的低层 callback。 | Prompt gate callback 只使用显式 gate/waiter state，因此改用 `UnsafeRegister`；不在 callback 中执行用户代码或异步工作。 |

本轮落地：

1. 审查发现 singleton `AgentPromptMemoryGate` 的成功 waiter 没有 dispose caller registration；长生命周期 host/request token 会按历史 queue completions 持有 waiter、gate 与 `ExecutionContext`，导致 current queue 已归零后 retained graph 仍增长。
2. 新 GC 回归先在旧实现上真实失败：waiter 已获批并释放 lease 后，只保留 `CancellationTokenSource`，连续 GC 仍得到 gate `WeakReference.IsAlive == true`。
3. queued completion 现在统一经 await/`finally` dispose registration，并使用 `UnsafeRegister`。weighted FIFO、取消队首推进 follower、capacity accounting 与 lease idempotency 不变；修复后定向 `AgentPromptMemoryGateTests` `5/5`。
4. 完整 Unit `1717 passed / 4 skipped / 0 failed`（1721 total）、Integration `1094 passed / 369 skipped / 0 failed`（1463 total），Windows `CurrentUser\CA` 均为 `28 -> 28`；证据目录为 `artifacts/test-results/prompt-memory-registration-lifecycle`。
5. 本地 WeakReference 回归只证明 registration graph 可回收，不证明真实 Pod 的 GC/RSS/cgroup、长期排队、OOM、shutdown cancellation storm 或容量 SLO。Python `773/27`、Observability `73/73`、Docker TLS probe `12/12` 是此前保留证据，本轮未重跑；mandatory SQL、真实 Docker/Kubernetes/Collector 与 HA/failure injection 仍是现场 Gate。
6. replay tuple 不变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
## 第一百一十三轮：Prompt memory bounded admission 与 overload observability（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与不采用 |
|---|---|---|
| [.NET runtime `ConcurrencyLimiter`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Threading.RateLimiting/src/System/Threading/RateLimiting/ConcurrencyLimiter.cs) | 显式 `QueueLimit`；无排队空间时立即返回 failed lease；`OldestFirst` 保持队首公平；queued cancellation 会移除 request，completion 后 dispose registration。 | 采用有界队列、满队列立即拒绝、FIFO 与终态清理原则；没有复用 permit limiter，而是保留 weighted character accounting，并冻结 5 秒 wait timeout。 |
| OpenTelemetry low-cardinality metric contract | current pressure、rejection reason 与 wait outcome 应可分开观察，标签集合必须固定，不能携带 payload identity。 | 新增 reserved/queued characters、waiters、rejection counter 与 wait histogram；只允许固定 `reason`/`outcome`，禁止 Prompt、源码、路径、Job/operation identity 和异常文本。 |
| Durable overload semantics | definitive local capacity rejection 不应被误判成 unknown remote dispatch，也不应触发自动重放风暴。 | queue-full/timeout 都发生在 Prompt materialization 与 provider dispatch 前；durable Job 形成普通终态，只有显式 retry 创建新 attempt，不进入 ManualRecovery。 |

本轮落地：

1. 旧 gate 只有 64,000,000-character capacity，没有 queue limit/timeout。第 65 个 waiter 的失败回归在旧实现真实得到 `TimeoutException`，而不是期望的立即 `InvalidOperationException`；旧失败 TRX 保存在 `artifacts/test-results/prompt-memory-bounded-admission-old-failure/old-unbounded-queue.trx`。
2. 冻结 `MaximumPromptMemoryWaiters=64`、`PromptMemoryAdmissionTimeoutSeconds=5`，新增稳定 `QueueFull|CapacityTimeout` failure。weighted FIFO、队首公平、lease 幂等保持；head cancel/timeout 会推进 follower。
3. setup/grant/cancel/timeout race 全部回收 registration、timeout source 和可能已授予/orphaned lease；queue-full `MeterListener` callback 移到 admission lock 外。阻塞 observer 回归证明 callback 未释放前 holder 仍可 release 并向既有 waiter grant。
4. Planner、Developer、PatchJudge、Reviewer 使用真实满队列 Gate 的回归均证明 provider dispatch 为 0。新增五项 Prompt memory metric，rejection/wait 只有固定低基数标签，histogram 保留 5 秒 timeout 附近边界。
5. 定向 `27/27`；完整 Unit `1734 passed / 4 skipped / 0 failed`（1738 total）、Integration `1094 passed / 369 skipped / 0 failed`（1463 total）、Python `773 ran / 27 skipped / 0 failed`、Release build `0 warnings / 0 errors`、text hygiene `691 files`、locked restore、format、NuGet direct/transitive audit 与 Replay/cleanup rollback/submission admission/release pushed-digest/Kubernetes production direct validators 通过。两个完整 .NET suite 的 `CurrentUser\CA` 均为 `28 -> 28`；证据目录为 `artifacts/test-results/prompt-memory-bounded-admission`。
6. 当前 Gate 是 per-process，不是跨 Pod distributed quota；64,000,000 characters 不是 RSS/GC/cgroup/Pod memory limit。本轮没有真实 SQL/Docker/Kubernetes/Collector、Linux cgroup、长时间 Prompt/OOM、HA/failover/network partition、actionlint、ShellCheck 或独立 `bash -n`；Observability `73/73` 与 Docker TLS probe `12/12` 也未重跑。
7. replay tuple 不变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百一十四轮：Prompt-memory overload 的 HTTP 与 durable 生产投影（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与不采用 |
|---|---|---|
| [.NET runtime `ConcurrencyLimiter`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Threading.RateLimiting/src/System/Threading/RateLimiting/ConcurrencyLimiter.cs) | bounded queue、无空间时 failed lease、`OldestFirst` 公平和 queued cancellation cleanup。 | 延续有界/FIFO/cleanup 原则；不直接复用 permit limiter，因为本项目按 Prompt characters 做 weighted reservation。 |
| [ASP.NET Core rate-limiting middleware](https://github.com/dotnet/aspnetcore/blob/main/src/Middleware/RateLimiting/src/RateLimitingMiddleware.cs) | rate-limit rejection 可携带 retry metadata，并面向调用方请求配额/速率语义。 | `429` 继续保留给 submission/rate limit；Prompt-memory 是服务自身暂时无执行容量，使用 `503 + Retry-After: 5`，避免运维和客户端误分类。 |
| [ASP.NET Core `ProblemDetailsService`](https://github.com/dotnet/aspnetcore/blob/main/src/Http/Http.Extensions/src/ProblemDetailsService.cs) | 标准化错误 envelope，并由受控 writer 输出。 | 同步入口固定 ProblemDetails type/title/status/detail/code/retryable/correlationId，只公开脱敏稳定字段。 |
| [ASP.NET Core expected-control-flow 讨论 #51888](https://github.com/dotnet/aspnetcore/issues/51888) | 可预期异常需要精确分类和一致 transport policy，不能被宽泛 catch 混入普通 500/业务结果。 | Orchestrator 只精确捕获 Prompt admission rejection 做 rollback/cleanup 后原样抛出；Controller 和 durable manager 分别形成同步/异步稳定投影。 |

本轮落地：

1. 冻结公开 Application 合同与两个机器码：`agent_prompt_memory_queue_full`、`agent_prompt_memory_capacity_timeout`；两者 `RetryAfterSeconds=5`，公共消息不含 Prompt、requested/capacity、异常类型或内部 payload。
2. `/api/agent/run` 对 overload 返回 `503 Service Unavailable`、`Retry-After: 5` 与 `urn:coding-agent:problem:execution-capacity-unavailable` ProblemDetails；`429` 不被复用，因为它在本系统中属于调用方 submission/rate-limit 层。
3. Durable Job/Result/SSE terminal progress 同步投影 failure code 和 retry seconds；普通 overload 不进入 `ManualRecovery`、不自动 retry，只有显式 `/retry` 创建新 attempt。restart reconciliation 保留 Failed overload，同时清除 success/cancel/approval/manual-recovery 的陈旧 retry metadata。
4. 新增 `coding_agent.run_overload.projections{surface=synchronous|durable,reason=queue-full|capacity-timeout}`。标签集合固定，observer callback 被隔离；该 counter 和 Gate 都是 per-process，不是跨 Pod distributed quota。
5. 旧 Orchestrator swallow 与旧 endpoint projection 的真实 red TRX 位于 `artifacts/test-results/prompt-memory-overload-projection-old-failure`；green TRX 位于 `artifacts/test-results/prompt-memory-overload-projection`。定向 Unit `70/70`、定向 Integration `75/75`、完整 Unit `1735 passed / 4 skipped / 0 failed`、完整 Integration `1096 passed / 369 skipped / 0 failed`、Python `773 ran / 27 skipped / 0 failed`、Release build `0 warnings / 0 errors`，其余本地 direct validators 通过。
6. 369 个 Integration skip 仍包括未配置真实 SQL/Docker/平台 Gate；本轮未运行真实多 Worker、目标 Kubernetes/Collector、Linux cgroup/长期容量 soak、actionlint、ShellCheck，也未记录 Windows `CurrentUser\CA` 前后计数。不得把这些未执行项写成已验收。
7. Replay tuple 不变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百一十五轮：Durable overload retry cooldown（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [Argo Workflows `processNodeRetries`](https://github.com/argoproj/argo-workflows/blob/main/workflow/controller/operator.go#L1077-L1144) | controller 依据上一 child `FinishedAt`、backoff duration/factor/cap 计算 waiting deadline；未到 deadline 时 requeue，且不启动下一 child。 | 采用 server-enforced waiting deadline：Prompt overload 父任务以持久化 `CompletedAt + 5s` 计算 retry-not-before，deadline 前显式 `/retry` 返回 503 且不创建 child。当前仅为固定 5 秒，不引入通用指数策略。 |
| [ASP.NET Core rate-limiting middleware](https://github.com/dotnet/aspnetcore/blob/main/src/Middleware/RateLimiting/src/RateLimitingMiddleware.cs) | rejection metadata 可投影为调用方可解释的 retry information；业务拒绝不应依赖异常正文。 | 返回 `Retry-After` 与固定 ProblemDetails machine fields；保留 `429` 给调用方 rate limit，本场景继续使用代表服务容量的 `503`。 |
| 本项目 persisted overload contract | Job、Result 与 terminal time 共同形成 durable retry authority；任何形状漂移都可能导致绕过或错误等待。 | 只有 Job/Result 的 Failed、failure code、retry seconds、CompletedAt 全部一致时执行 cooldown；不一致 fail closed。普通 failure retry 保持兼容。 |

本轮落地：

1. 冻结 `DefaultRetryAfterSeconds=5`，避免同步投影、durable 终态和 retry gate 各自复制 magic number。
2. 新增 `agent_job_retry_deferred`：截止时间前返回 `503`、`Retry-After=<remaining ceil>`、原始 `causeCode`、`retryable=true` 和 correlation ID；没有 child、没有 attempt increment、没有幂等 replay header。
3. 双原因测试覆盖 queue-full/capacity-timeout；advance 5 秒后同一幂等键返回 202、`parentJobId` 正确、`attempt=2`。hostile metric observer 回归覆盖 telemetry callback 抛错仍保持 503/no-child。
4. 新指标 `coding_agent.job_retry.deferrals{reason=queue-full|capacity-timeout}` 只使用固定单标签，callback 在锁外且受异常隔离。
5. 旧行为 red：`artifacts/test-results/prompt-memory-retry-cooldown-old-failure`；green：`artifacts/test-results/prompt-memory-retry-cooldown` 与 `prompt-memory-retry-cooldown-full`。结果为定向 `6/6`、retry 回归 `157/157`、Unit `1735/4 skipped`、Integration `1100/369 skipped`、Python `773/27 skipped`、build `0 warnings / 0 errors`。
6. 明确保留差距：本保护只封住 deadline 前的 retry storm。deadline 后不同 idempotency key 或无 key 的并发请求仍可能形成多个 successor；真实 SQL 多 API instance、clock skew、lease/failover 与该分叉风险尚未完成生产验收，是下一轮优先项。
7. Replay tuple 未变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百一十六轮：Durable retry single-successor（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [Argo Workflows retry controller](https://github.com/argoproj/argo-workflows/blob/main/workflow/controller/operator.go#L1077-L1144) | Controller 基于服务端 node status、既有 retry child 与 backoff 状态推进，不把重复调度的唯一性只交给客户端请求。 | 将 parent-child retry lineage 提升为持久化 store invariant；同 parent 的直接 child 不允许分叉。当前没有采用 Argo 的完整指数 backoff/retry strategy。 |
| [Kubernetes controller-runtime](https://github.com/kubernetes-sigs/controller-runtime) | Reconcile 循环面向期望状态；重复事件和重试应幂等收敛，而不是每次创建新的独立事实。 | same-key replay 收敛到原 child，不同/无 key 也由 parent 唯一性收敛为稳定 409；数据库索引是最终仲裁。项目不是通用 Kubernetes controller，仍使用 HTTP + SQL/File job control plane。 |
| [Temporal Server](https://github.com/temporalio/temporal) 与 [.NET SDK](https://github.com/temporalio/sdk-dotnet) | Workflow ID、Run 与 history 由服务端 durable state 管理；客户端 retry policy 不替代服务端执行身份和历史的一致性。 | 使用结构化 `ParentJobId`、immutable lineage 和唯一索引维护 attempt tree；不引入 Temporal 服务，也不宣称完整 workflow history/replay 或 exactly-once activity。 |
| [Dapr Durable Task](https://github.com/dapr/durabletask-go) | Orchestration identity 和 durable state 由 backend/runtime 维护，重复启动/恢复需要由 durable control plane 仲裁。 | 保持现有轻量 job store，但要求所有 store 对 retry successor 原子创建；未实现者 fail closed。 |

本轮落地：

1. 冻结一个 terminal parent 最多一个直接 successor；parent → child → grandchild 合法，parent → child-A/child-B 非法。
2. 首次 retry 为 202；same-key exact replay 为 `202 + Idempotency-Replayed=true`；不同 key 或无 key 的后续 retry 为 `409 agent_job_retry_successor_exists`，不创建第二个 child。
3. 冻结判定优先级 `submission admission → same-key replay/conflict → same-parent successor uniqueness → global capacity → insert`；客户端不得通过换 key 绕过 409。
4. File store 在锁内原子执行；SQL 使用结构化 `ParentJobId`、`UX_AgentJobs_ParentJobId` filtered unique index 和 `CK_AgentJobs_RetryLineage`，并拒绝后续 lineage mutation。
5. Migration 用 `51018` 拒绝非法/inconsistent/self-parent，用 `51019` 拒绝遗留 duplicate direct successors；Production startup validator 拒绝约束/索引 drift。遗留冲突只能在冻结提交、drain Worker 后人工审计修复，禁止自动删选。
6. 旧行为 red 为 `artifacts/test-results/durable-retry-single-successor-old-failure/old-duplicate-successors.trx`；green 为定向 `202/55 skipped`、fake-store `123/123`、完整 Unit `1735/4 skipped`、Integration `1106/379 skipped`、Python `773/27 skipped`、build `0 warnings / 0 errors`。
7. 明确保留差距：真实 SQL Server configured tests、多 API/Worker 并发、failover、clock skew、Linux/Docker/Kubernetes 目标环境与长期故障注入尚未执行；single-successor 不等于外部副作用 exactly-once。
8. Replay tuple 未变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百一十七轮：Durable retry lineage topology 与原子 legacy 恢复（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [Argo Workflows retry controller](https://github.com/argoproj/argo-workflows/blob/main/workflow/controller/operator.go#L1077-L1144) | Retry child、finished state 与 backoff 都来自持久化 node graph；controller 只在合法父状态上推进。 | 将 root、terminal parent、contiguous attempt 与 single-successor 作为 store topology；没有采用 Argo 的完整 retry strategy/CRD。 |
| [Kubernetes controller-runtime](https://github.com/kubernetes-sigs/controller-runtime) | Reconcile 必须在重复事件和进程重启后从持久化 observed state 收敛，损坏对象不能被静默当作 absent。 | File/SQL 初始化对全量 lineage fail closed；exact replay 仍先于新建 topology 检查。项目不是 Kubernetes controller，仍使用自己的 HTTP/SQL control plane。 |
| [Temporal Server](https://github.com/temporalio/temporal) 与 [.NET SDK](https://github.com/temporalio/sdk-dotnet) | Workflow execution/history identity 由服务端维护，恢复依赖完整且可解释的 durable history。 | 采用 immutable parent/attempt lineage、self-FK、startup audit 和原子迁移；不宣称 Temporal-style full history replay 或 activity exactly-once。 |
| [Dapr Durable Task](https://github.com/dapr/durabletask-go) | Orchestration backend 对 instance graph、状态与恢复提供一致性边界。 | legacy File → SQL 导入改为 parent-first 整批原子事务；仍未在真实 SQL failover/多副本环境完成验证。 |

本轮落地：

1. 冻结完整 retry topology：root `attempt=1`、parent 存在且 terminal、child attempt 连续、无 direct successor 分叉；损坏状态 fail closed。
2. File store 只加载 canonical `{JobId:N}.json`，不再忽略 malformed/ACL/IO/foreign-file 问题；初始化和保存均审计全量集合。
3. SQL 增加并验证 `FK_AgentJobs_ParentJob`，startup data audit 覆盖 root/orphan/nonterminal/gap；migration 以 `51020` 阻断不合法历史。
4. 创建优先级扩展并冻结为 `submission admission → same-key replay/conflict → parent topology → same-parent successor uniqueness → global capacity → insert`，保证 exact replay 不被后续 drift/capacity 分支错误覆盖。
5. legacy 导入按 `Attempt → CreatedAt → JobId` parent-first，并在一个 `Serializable + TABLOCKX/HOLDLOCK` 事务中整批写入；失败 rollback 全批，deadlock retry 重启全批。
6. 当前本地结果为 File topology `15/15`、定向 `83 passed / 21 skipped`、Unit `1735/4 skipped`、Integration `1113/386 skipped`、Release build `0 warnings / 0 errors`。真实 SQL Server、Docker/Kubernetes、多 API/Worker、failover 和长期故障注入仍未执行。
7. Replay tuple 未变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百一十八轮：Coordinated File admission 与 bounded retry lineage（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [Temporal .NET `RetryPolicy`](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Common/RetryPolicy.cs) | `MaximumAttempts` 表达一次 execution 的总 attempt 上限；attempt policy 由 durable runtime 执行。 | `MaxAttemptsPerLineage` 同样包含 root，默认 `10`、范围 `1..100`；没有采用 Temporal 完整 workflow history/activity retry model。 |
| [Microsoft Durable Task .NET](https://github.com/microsoft/durabletask-dotnet) | orchestration/activity retry policy 使用服务端可恢复状态和有界最大尝试数，进程重启不应让 retry budget 失忆。 | attempt 由 immutable parent/attempt lineage 表达，File/SQL 原子检查；仍不是完整 Durable Task backend，真实 SQL HA 尚未验收。 |
| [Argo Workflows](https://github.com/argoproj/argo-workflows) | retry strategy 在持久化 workflow/node graph 上限制重试并结合 backoff/policy 推进。 | 采用持久化 topology、single-successor 与 bounded budget；本项目 limit 是包含 root 的总 attempt，不复用 Argo CRD，也未实现其全部表达式/policy。 |
| [Kubernetes controller-runtime](https://github.com/kubernetes-sigs/controller-runtime) | controller 需要让 observed durable state 的事实优先于瞬时 worker/process capacity，并在重复 reconcile 下返回一致结果。 | 修复 local semaphore 抢占 durable successor 事实的问题；项目仍是 HTTP/SQL job control plane，不宣称 Kubernetes reconciliation 语义等价。 |

本轮落地：

1. 旧 local manager 在 File capacity full 时先失败，掩盖已有 retry successor；真实 red 为 `Expected Conflict / Actual TooManyRequests`。另一个窗口是 File store 可先持久化、manager 随后才领取 slot，容量漂移会留下 queued orphan。
2. 所有 local submission 共享 submission lock。普通无 key root 在任何 durable write 前直接保留 process slot；retry/idempotent File create 则在同一 store 锁内先完成 replay/conflict/topology/successor/attempt-budget/persisted-capacity 仲裁，再领取 one-shot process reservation，成功后才写 durable file。`Created` 返回时 reservation 必须仍持有，persistence failure 必须释放。
3. 冻结 coordinated File 全序：`submission admission → exact replay/conflict → parent topology → existing successor → retry attempt budget → persisted active capacity → process-local admission reservation → durable file write → process cache → local FIFO`。reservation unavailable 稳定映射 `429`，不产生文件/cache/FIFO。
4. 新增 `AgentJobs:MaxAttemptsPerLineage`，包含 root，默认/Production/Kubernetes=`10`，启动范围 `1..100`；策略下调只影响未来 successor，不把历史 lineage 判坏。
5. 超限固定为非重试 `409 agent_job_retry_attempt_limit_reached`，公开 effective limit；新增 `coding_agent.job_retry.attempt_limit_rejections`。coordinated reservation 不可用记录 `coding_agent.job_submission.local_admission_unavailable`；telemetry observer 均被隔离。
6. File provider 实现 policy-aware coordinated atomic create；默认 interface fail closed。SQL provider 保持原 `Serializable` admission/successor range-lock 与 durable lease 路径，不接入 process-local reservation，也不新增冗余计数列。
7. red/green 与回归证据位于 `retry-admission-order-*`、`local-create-admission-*`；完整最新 Gate 计数和 cancellation queue 修复见下一轮。

## 第一百一十九轮：Removable local FIFO 与 queue signal 一致性（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [Hangfire `SqlServerWriteOnlyTransaction`](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.SqlServer/SqlServerWriteOnlyTransaction.cs) | SQL job commands 与 queue commands 被收集到同一 write transaction batch 后提交，避免“job durable、queue signal 丢失”的独立提交窗口。 | SQL durable provider本来就以数据库 row/lease 为 authority；File/local 无法复制跨介质 SQL transaction，改用 coordinated reservation + crash recovery，并明确不宣称跨进程原子。 |
| [Kubernetes client-go workqueue](https://github.com/kubernetes/client-go/blob/master/util/workqueue/queue.go) | queue、dirty、processing 集合在统一锁边界内维护；瞬时 wake-up 不是独立 durable truth。 | `LocalJobQueue` 在单锁内维护 FIFO/index，并把 semaphore token视为 fungible availability；未采用 client-go 的完整 dirty/processing/requeue API。 |
| [Microsoft Durable Task .NET](https://github.com/microsoft/durabletask-dotnet) | durable orchestration backend 让恢复依据持久化状态，而不是依赖进程内 signal 永不丢失。 | File crash 后从 canonical snapshot重建 local FIFO；Production多副本仍必须使用 SQL durable leases。 |

本轮落地：

1. 真实竞态：A queued 且 bounded channel 满；A 在 Worker 消费前取消并释放 slot；B 领取 slot并持久化；A 的 stale channel signal 仍占容量，B `TryWrite` 失败，形成 persisted unsignaled job。该问题同时覆盖无 key root replacement 与 retry/idempotent replacement。
2. 没有采用 unbounded channel，因为反复“创建→取消”会让不可删除 signal 无限增长。最终以 `LinkedList<Guid>` + `Dictionary<Guid, LinkedListNode<Guid>>` + `SemaphoreSlim` 实现可移除 FIFO；queued cancellation 先删除 entry，再释放 admission slot；Worker/startup recovery 统一使用 `DequeueAsync`/`Enqueue`。
3. local admission semaphore仍是唯一 process capacity authority；FIFO 条目最多对应当前 admitted queued jobs。worker 已取 token 与 cancellation remove 的竞态通过 fungible token处理，不让 signal 独立决定持久化或容量。
4. 对外 queue-full 仍为稳定 `429`；`coding_agent.job_submission.local_admission_unavailable` 仅观测 coordinated store/manager capacity 漂移，不是 distributed control plane。File/local 仍明确限制为单进程；SQL durable lease path未改。
5. 新 Theory `Manager_LocalCreate_AfterQueuedCancellation_DoesNotLeavePersistedUnsignaledJob` 的旧实现两例均失败；green 为 `2 passed / 0 failed`。精确类回归：`AgentJobStoreTests 40/40`、`AgentJobsEndpointTests 50/50`。
6. 完整本地 Gate：Release build `0 warnings / 0 errors`、Unit `1735 passed / 4 skipped / 0 failed`、Integration `1124 passed / 388 skipped / 0 failed`、Python `773 ran / 27 skipped / 0 failed`；locked restore、format、NuGet audit、694-file text hygiene、Replay/cleanup/submission/release validators、actionlint `1.7.12`、ShellCheck `0.11.0`、Kubernetes `1.36.0` static render/schema/security/artifact Gate 通过。主机没有 Bash，因此未独立执行 `bash -n`；真实 SQL、Docker、API server admission、live Kubernetes、多副本/failover 与长期负载仍未执行。
7. Replay tuple 未变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百二十轮：queued cancellation durable barrier（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [Hangfire `SqlServerWriteOnlyTransaction`](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.SqlServer/SqlServerWriteOnlyTransaction.cs) | durable job与queue命令在同一 SQL write transaction batch提交，资源/信号不会先于事务事实独立完成。 | File/local无法复制 SQL transaction，采用“保留slot直到terminal snapshot持久化”的进程内屏障；SQL provider继续使用自身事务与durable lease。 |
| [Kubernetes client-go workqueue](https://github.com/kubernetes/client-go/blob/master/util/workqueue/queue.go) | queue/dirty/processing在统一同步边界维护，瞬时通知不是独立authority。 | FIFO先移除取消Job；Worker已取availability token时仍检查persistence-pending，禁止token竞态提前释放capacity。 |
| [Microsoft Durable Task .NET](https://github.com/microsoft/durabletask-dotnet) | 恢复以durable backend state为准，而不是以某次进程内回调或内存终态为准。 | crash后仍按File snapshot恢复；若取消持久化失败，旧Queued可能恢复，失败请求不视为durably acknowledged。 |

本轮落地：

1. 冻结顺序为 `mark terminal/pending → remove FIFO → retain admission slot → persist terminal snapshot → clear pending → release slot`。replacement只有在旧取消状态durable后才能取得capacity。
2. persistence failure保留pending和slot；再次cancel会重试同一terminal snapshot。Worker token/remove竞态不得通过unstarted path释放slot。
3. 该协议仅修复单进程File/local的persist/release窗口，不提供跨进程transaction、distributed cancellation intent或external-side-effect exactly-once；正式多副本继续要求SQL durable leases/fencing。
4. 证据为 `local-cancellation-persistence-old-failure`、`local-cancellation-persistence-green`、`local-cancellation-persistence-regression`；精确回归 `AgentJobStoreTests 41/41`、`AgentJobsEndpointTests 50/50`。

## 第一百二十一轮：cleanup reaper local filesystem lease（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [.NET Runtime `FileStream`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/IO/FileStream.cs) | file-share mode由OS handle语义执行；handle关闭后share约束释放。 | `reaper.lease`使用`FileShare.None`持有整个local sweep；进程退出/崩溃后OS关闭handle，保留文件不等于保留ownership。 |
| [Kubernetes client-go leader election](https://github.com/kubernetes/client-go/tree/master/tools/leaderelection) | 分布式leader election需要共享resource lock、renew/deadline/identity等明确协议。 | 没有把local file-share lease包装成leader election；它只串行化同一filesystem上的协作reaper。 |
| [etcd concurrency](https://github.com/etcd-io/etcd/tree/main/client/v3/concurrency) | session/lease与服务端一致性用于跨进程、跨节点互斥和失效恢复。 | File/local没有quorum、lease epoch或distributed fencing；生产多Pod仍使用SQL durable lease路径。 |

本轮落地：

1. 完整Unit Gate真实发现并发reaper重复领取：`Expected 1 / Actual 2`。当前`F:`文件系统允许两个并发rename同一source到不同destination都成功，因此rename claim不足以排他。
2. `developer-session-cleanup/reaper.lease`以`OpenOrCreate + ReadWrite + FileShare.None + WriteThrough`包围整个sweep；竞争loser返回零结果并记录`reaper-lease-unavailable`。lease path为directory/reparse point时fail closed。
3. stale quarantine enumeration在创建custody前重新确认目录存在；消失时记录`quarantine-disappeared`。owner crash后后续sweep重新取得handle，再由既有stale-claim recovery收敛。
4. 定向cleanup `92/92`、并发回归连续`25/25`。最新完整Gate：Release `0 warnings / 0 errors`、Unit `1736/4 skipped`、Integration `1125/388 skipped`、Python `773/27 skipped`。真实SQL/Docker/live Kubernetes、多副本/failover/RWX/长期soak仍未执行；主机无Bash，未独立运行`bash -n`。
5. Replay tuple未变：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## Kubernetes Worker workspace custody（生产边界）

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


## 第一百二十二轮：Developer latest-mutation verification Gate（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [Gemini CLI policy engine](https://github.com/google-gemini/gemini-cli/blob/main/docs/reference/policy-engine.md) | 工具调用由独立 policy engine 做 `allow`/`deny`/`ask_user`，并按 mode 与 priority 解析，而不是只依赖模型遵守提示。 | 将 Developer `finish` 资格从 Prompt 建议下沉为宿主状态机；本轮没有复制其通用策略语言或交互审批层。 |
| [OpenAI Codex exec policy](https://github.com/openai/codex/blob/main/codex-rs/core/src/exec_policy.rs) | sandbox policy、危险命令识别与 approval decision 分层，宿主在执行边界作最终决定。 | completion gate 与命令授权、sandbox identity 保持分离；fresh build/test 不能扩大工具权限，也不能绕过现有 command policy。 |
| [OpenHands runtime architecture](https://github.com/OpenHands/docs/blob/main/openhands/usage/architecture/runtime.mdx) 与 [persistent event log](https://github.com/OpenHands/software-agent-sdk/blob/main/openhands-sdk/openhands/sdk/conversation/event_store.py) | action/observation 通过隔离 runtime 执行，conversation/event 状态可以持久化并恢复。 | durable takeover 从 frozen Prompt 和 accepted action/observation 重建 verification generation；当前 Windows 本机仍没有真实 Docker runtime，因此只计合同测试，不计隔离验收。 |
| [SWE-agent trajectories](https://github.com/SWE-agent/SWE-agent/blob/main/docs/usage/trajectories.md) 与 [container environment](https://github.com/SWE-agent/SWE-agent/blob/main/docs/usage/cl_tutorial.md) | action/observation trajectory 可审计，补丁在明确 environment 中生成并可独立检查/应用。 | 保留 action journal、diff inspection 与后续 orchestrator validation；本轮只强化 Developer 内部 finish invariant，不把一次 tool success 等同于 merge-ready。 |

本轮落地：

1. 每个成功且实际写入的 `applyTextEdits` 递增 `WorkspaceMutationGeneration`，并使旧 build、test、diff 与 patch-receipt freshness 失效。
2. 拥有 durable tool-session identity 的新 production round 使用 `DeveloperFinishVerificationPolicy=bound-command-and-patch-receipts-after-latest-mutation/v4`。完成资格由宿主状态机决定，不由 Prompt 或模型的 `Success=true` 声明决定。
3. `developer-command-verification-receipt/v1` 继续将 build/test 绑定到 exact session identity、workspace incarnation、deterministic round/action operation 与 terminal command result；跨 action/round/session/workspace 复用、伪造 v2 字段或签发后 command drift 均不计。
4. 新增 `developer-final-patch-verification-receipt/v1`，将 final `getDiff` 绑定到 exact session、workspace ID/generation、deterministic inspection/getdiff operation 和 order-independent canonical patch set。空补丁、完整回滚、跨 round/session/workspace receipt、文件/内容/diff/reason 漂移都不能授权 finish；raw source/diff 只参与 SHA-256。
5. non-durable round 继续使用 v2；durable recovery 按每轮 frozen Prompt 与 accepted action/observation 重建。已 prepared v3、v2、v1 与无 marker Prompt 分别保持历史 bound-command、command-backed、成功-observation 与 legacy 语义，升级不追溯改写完成合同。
6. Production Worker 不允许关闭 `Agent:RequireFreshDeveloperVerificationBeforeFinish`；base、Production 和 Kubernetes reviewed config 均显式为 `true`。
7. 该 Gate 不替代真实 SQL Server、Docker sandbox、Kubernetes/CSI、发布 attestation、长期 load/soak 或独立人工审批；环境 skip 和 static/fake 结果继续不算 live evidence。
8. Replay tuple 保持 `openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百二十三轮：Developer receipt signing readiness（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [Kubernetes readiness probe](https://kubernetes.io/docs/concepts/configuration/liveness-readiness-startup-probes/) | readiness 失败会让 Pod 从匹配 Service 的就绪端点中移除；它与 liveness/startup 分工明确，但不会自动停止容器内后台取件循环。 | API-only 不注册签名检查或 receipt gate；Worker 将 receipt signer 当前能力加入 `ready` 聚合。`Degraded` 与 `Unhealthy` 都经现有 endpoint 映射为 HTTP `503`，并由同一 capability evaluator 的 pre-claim gate 停止新 run/decision claim。 |
| [OpenHands infrastructure Helm chart](https://github.com/OpenHands/OpenHands-Cloud/blob/main/charts/openhands/templates/deployment.yaml) | 部署层把 startup/readiness/liveness probe 作为独立运行门禁，而不是等第一次真实任务失败才暴露配置问题。 | Kubernetes readiness 负责部署/流量信号，进程内 pre-claim gate 负责后台 Worker poll；两者共享同一判断但保持职责分离，不把虚假签名写入审计链，也不把 health probe 当作真实任务或外部 signer 事务。 |
| [ASP.NET Core health checks](https://learn.microsoft.com/aspnet/core/host-and-deploy/health-checks) | health checks 可按 tag 聚合并把健康状态投影为 HTTP 响应。 | 新检查仅使用低敏感度状态：enabled、can-sign、bundle 当前有效、key active 与 bundle sequence；不输出 key ID、路径、digest、PEM、签名或异常正文。 |
| [Temporal production deployment guidance](https://docs.temporal.io/production-deployment) | 生产 Worker 的部署、可观测性和安全配置应在任务执行之外形成独立运维边界。 | 把签名材料有效期/计划撤销纳入 Worker rollout 预警；当前仍是本进程内 ECDSA signer，不等同于 HSM/KMS、跨副本一致性或灾备验收。 |

本轮落地：

1. `IDeveloperReceiptAuthenticator.GetRuntimeStatus()` 提供低敏感度、进程本地的签名能力状态；ECDSA 实现按当前 `TimeProvider` 动态检查 trust bundle 生效/到期和 signing key active/revoked 状态，`CanSign` 不再是启动时常量。
2. Production Worker 必须保持 authenticated Developer receipt finish policy，且 `DeveloperReceiptAuthentication:ExpirationWarningSeconds=604800`。配置漂移、认证关闭、材料不可用、bundle 尚未生效/已到期或 key inactive/revoked 均 fail closed。
3. 距 `min(trust-bundle valid-until, signing-key revoked-at)` 小于等于七天时返回 `Degraded`，已失效返回 `Unhealthy`；两者都使 `/health/ready` 返回 `503`。非生产 Worker 若 active finish policy 不要求 authenticated receipt，则检查返回 `Healthy`；API-only host 不注册该检查。
4. probe 不执行虚假签名，不持久化 receipt，不读取或返回私钥内容；预先取消会传播 cancellation，状态读取异常统一投影为固定低敏感度描述。
5. signer/trust 材料不支持热加载。轮换必须创建新的 versioned immutable signing/trust Secret，更新 trust digest、minimum sequence 和 Deployment Secret 引用，再 rollout/restart Worker；禁止覆盖旧 Secret 后期待进程自动刷新。
6. readiness 只证明当前进程已加载 signer 的时间与 revocation 状态，不证明真实 HSM/KMS、外部签名服务超时/熔断、长期 soak、集群 rollout、跨副本 bundle sequence 一致性或灾备。
7. Replay tuple 保持冻结：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百二十四轮：Developer receipt pre-claim admission（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [Kubernetes readiness probe](https://kubernetes.io/docs/concepts/configuration/liveness-readiness-startup-probes/) | unready Pod 会从 Service 就绪端点移除，但 kubelet 不会替应用停止后台队列 poll。 | Worker 现在同时拥有 readiness 与代码级 pre-claim admission；两者复用同一个低敏感度 capability evaluator，避免“健康检查已拒绝、后台仍继续 claim”的语义分裂。 |
| [Temporal production deployment guidance](https://docs.temporal.io/production-deployment) | 生产 Worker 的部署与运行期任务接纳需要有明确边界；停止接新工作和处理已在执行的工作是不同生命周期。 | receipt gate 只阻断新的 durable/local run 与 decision-recovery claim，不取消 active execution。进入七天 warning horizon 会提前停止新 claim，为 versioned Secret rollout 留出 drain 窗口。 |
| [OpenHands infrastructure Helm chart](https://github.com/OpenHands/OpenHands-Cloud/blob/main/charts/openhands/templates/deployment.yaml) | probe 是部署门禁，但不能代替应用内部 scheduler/runtime admission。 | composite gate 顺序固定为 deployment-route → Developer receipt → Docker；receipt deny 会 short-circuit 后续 Docker probe，避免无意义 runtime 请求。 |
| [ASP.NET Core health checks](https://learn.microsoft.com/aspnet/core/host-and-deploy/health-checks) | 同一底层状态可投影为部署健康信号，但响应数据必须受控。 | readiness 保留固定描述与低敏感度 data；claim decision 只输出有限 reason code 和固定 30 秒 retry，不传播 authenticator 异常、key ID、路径、digest、PEM 或签名。 |

本轮落地：

1. 新增共享 `DeveloperReceiptAuthenticationCapabilityEvaluator`。active finish policy 不要求认证时不读取 authenticator；要求认证时，每次 readiness/admission 检查都读取进程内当前状态，不做虚假签名，也不长期缓存 signer capability。
2. `NotRequired`/`Ready` 才允许新 claim；`Expiring`、bundle 尚未生效/已到期、key inactive/revoked、disabled/unavailable 和状态读取异常全部 fail closed。到达 `604800` 秒边界的瞬间即拒绝，而不是等真正过期。
3. gate 接入既有 `IWorkerExecutionAdmissionGate`，因此 durable run、durable decision recovery、local run 与 local decision recovery 都在 claim 前受控；deny 使用固定 30 秒 retry，并通过有限 allowlist 进入低基数 telemetry。
4. 由于 claim 前没有可靠的任务类型，本轮采用保守的 global fail-closed：receipt capability 不可用时阻断该 Worker 的所有新 run/decision claim，不仅是 Developer 工作。API-only host 不注册 evaluator 或 gate。
5. 该 gate 不取消已经执行中的任务。已在 signer 恶化前领取的执行仍按现有 heartbeat、finish/recovery 与 shutdown 合同处理；因此 active execution drain、外部 signer/HSM/KMS 故障注入、多副本 mixed sequence 和真实 staging rollout 仍需独立验收。
6. Production DI 测试证明 Worker 注册 shared evaluator、receipt gate 与 composite gate，API-only 均不注册；专项测试覆盖七天精确边界、异常低敏感度、预取消、reason normalization 和 receipt deny 对后续 runtime gate 的 short-circuit。
7. Replay tuple 保持冻结：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百二十五轮：Active execution Developer receipt signer recovery（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [Temporal .NET Activity heartbeat](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Activities/ActivityExecutionContext.cs) | Activity heartbeat details 由 durable service 保存，可在超时、取消或 retry 后用于继续；恢复不能只依赖原 Worker 进程内状态。 | receipt signer 暂时不可用不再把 durable RunAttempt 终态化；Job 持久化 `NextAttemptAt=now+30s`、释放租约，后续持有新 fencing token 的 Worker 沿用同一 RunId/RunAttemptId 继续。 |
| [Temporal .NET samples](https://github.com/temporalio/samples-dotnet) | retry/heartbeat 示例把业务副作用进度与 Worker 进程生命周期分离，恢复路径应读取 durable progress。 | 已 `Verified` 的 restore/build/test command operation 仍是 authoritative progress；signer 恢复后只补 authenticated receipt，不重复物理 command dispatch。 |
| [LangGraph durable execution](https://docs.langchain.com/oss/python/langgraph/durable-execution) | durable execution 依赖 checkpoint/pending writes；带副作用的 task 必须尽量 deterministic、idempotent，恢复时复用已提交结果。 | Developer step 在 signer 故障时保持 `Prepared`，不写 rejected completion；tool side effect 与 workflow observation/receipt 分离，takeover 对账既有 command journal。 |
| [Kubernetes readiness probe](https://kubernetes.io/docs/concepts/configuration/liveness-readiness-startup-probes/) | readiness 失败控制新流量/端点，不会取消已经运行的容器逻辑或替应用完成 durable recovery。 | readiness/pre-claim gate 继续只阻断新 claim；active execution 如果在 `CanSign` 检查或真实 `Sign()` 间失去能力，则转入应用级 delayed recovery，而不是 unsigned downgrade、强杀或 terminal failure。 |

本轮落地：

1. 新增固定低敏感度 `DeveloperReceiptSigningUnavailableException`：公开正文、failure code 与 30 秒 retry 固定，不携带 inner exception、key ID、路径、digest、PEM、签名或底层 signer 错误。
2. authenticated durable build/test 与 final patch receipt 同时 fail closed。`CanSign=false`、读取 `CanSign` 抛运行时异常，以及 `CanSign=true` 后 `Sign()` 失败的 TOCTOU 都不再降级为 unsigned receipt；legacy/non-authenticated 模式仍保持兼容。
3. `DeveloperAgent` 的 tool prompt 前置能力检查使用同一专用异常；该异常不会被 recoverable-tool-error 逻辑转换为 rejected observation，因此 durable Developer step 保持 `Prepared`。
4. `AgentJobManager` 在 durable identity 下捕获该异常，把 Job 保持为 `Running/Planning`，清空 terminal failure 字段，写入 `job.developer-receipt-signing-recovery-scheduled`，设置 `NextAttemptAt` 并 fenced release lease；RunAttempt 不终态化。
5. takeover 复用同一 RunId、RunAttemptId、attempt number 与冻结 deadline，并取得更高 fencing token。command journal 中已经 `Verified` 的副作用不重放；签名能力恢复后补 authenticated receipt并正常完成。
6. 新增 `coding_agent.developer_receipt_signing.recoveries` 与 `coding_agent.developer_receipt_signing.recovery_delay`。专项证据为 Unit `110/110`、durable manager Integration `1/1`；完整 Gate 为 Unit `1839 passed / 4 skipped / 0 failed`、Integration `1150 passed / 388 skipped / 0 failed`、Python `860 ran / 27 skipped / 0 failed`、Release build `0 warnings / 0 errors`、format、Replay contract、733-file text hygiene 与 Kubernetes 1.36.0 static render/schema/security/artifact Gate 通过。所有 skip 与 static Gate 均不计为真实 SQL/Docker/Kubernetes/HSM 现场验收。
7. 当前仍未证明 external signer/HSM/KMS 的真实超时、熔断、限流、密钥服务网络分区、多副本 mixed trust-bundle sequence、长期 outage/soak 与现场 rollout；这些必须继续做 staging fault injection。
8. Replay tuple 保持冻结：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百二十六轮：Cancellation-aware external receipt signer boundary（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [Azure SDK for .NET Key Vault Cryptography](https://github.com/Azure/azure-sdk-for-net/blob/main/sdk/keyvault/Azure.Security.KeyVault.Keys/src/Cryptography/CryptographyClient.cs) | remote cryptography operation 提供 `SignAsync(..., CancellationToken)`；网络签名不是应在 Worker 线程上同步阻塞的本地函数。 | `IDeveloperReceiptAuthenticator` 新增 `SignAsync(..., CancellationToken)`；process-local ECDSA 继承同步兼容实现，remote KMS/HSM adapter 必须 override，禁止 sync-over-async。 |
| [AWS SDK for .NET KMS](https://github.com/aws/aws-sdk-net/blob/master/sdk/src/Services/KeyManagementService/Generated/IAmazonKeyManagementService.cs) | KMS `SignAsync` 接收 cancellation token，并公开 provider-specific service exception；retryability 必须由 SDK/provider 语义分类，而不是业务层捕获所有异常。 | 新增 `DeveloperReceiptAuthenticationProviderUnavailableException`。adapter 只把已分类的 timeout、throttle、503、HSM session unavailable 等 transient 故障转换为该固定低敏感度类型；不透传 provider 文本/inner exception。 |
| [Google Cloud .NET KMS](https://github.com/googleapis/google-cloud-dotnet/blob/main/apis/Google.Cloud.Kms.V1/Google.Cloud.Kms.V1/KeyManagementServiceClient.g.cs) | generated async client 将 cancellation/deadline 与 RPC failure 分开暴露；调用方需要保留用户取消语义。 | `OperationCanceledException` 不会被 signer recovery classifier 包装；caller cancellation 直接传播，避免用户取消被错误转换为无限 30 秒 durable retry。 |
| [Temporal .NET ActivityExecutionContext](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Activities/ActivityExecutionContext.cs) | cancellation token 与 durable retry/heartbeat 是不同控制信号；业务代码必须区分 caller cancellation 和可重试依赖故障。 | `ArgumentException`/编程错误也不进入 transient recovery；只有本地既有 signer runtime failure 或明确 typed provider-unavailable 才映射为 `DeveloperReceiptSigningUnavailableException`。 |

本轮落地：

1. `IDeveloperReceiptAuthenticator.SignAsync` 使用 `ReadOnlyMemory<byte>` 与 caller cancellation token；默认实现保持现有 ECDSA/test double 的 source compatibility，remote adapter 必须 override。
2. command/patch receipt protocol 新增 `CreateAuthenticatedAsync`，继续生成 exact v3 authentication subject、binding 与 serialized receipt contract；`DeveloperToolExecutor` 的 build/test/final patch 三条生产路径全部改用该入口。同步 `CreateAuthenticated` 只作为现有本地调用兼容面保留。
3. provider-level `DeveloperReceiptAuthenticationProviderUnavailableException` 是无 inner exception、固定正文的 transient classification token。它与 workflow-level `DeveloperReceiptSigningUnavailableException` 分层：provider adapter 不得把 key ID、endpoint、request ID、PEM、digest、签名、HTTP/RPC body 或 SDK exception 正文带入 durable workflow。
4. raw `TimeoutException`、`HttpRequestException`、RPC/provider exception 不在 executor 中宽泛捕获。正式 adapter 必须依据 vendor status/error code、调用阶段和 cancellation state进行显式分类；未知错误、`ArgumentException`、配置/编程错误必须终止或进入已有 terminal/manual-recovery合同，不能无限 retry。
5. caller cancellation 在远端签名正在等待时直接传播；不会生成 unsigned receipt，也不会被误映射为 signer-recovery。active execution 只有收到明确 transient provider classification时才继续走既有 30 秒 delayed fenced recovery。
6. durable recovery Integration 在强制推进测试时钟前新增 not-before 断言：`NextAttemptAt` 必须至少仍在当前 UTC 之后 20 秒，等待 250 ms 后 orchestrator call count 仍为 1；随后才推进 due time并验证同一 RunAttempt takeover。
7. 新测试覆盖 provider timeout 经 adapter typed classification后的去敏映射、async path 不回落同步签名、signing wait cancellation、`ArgumentException` 不误分类、prompt 前 provider availability failure，以及 recovery not-before 不提前 replay。
8. 当前没有提交 AWS/Azure/GCP/HSM 的具体 adapter、provider deadline/options、熔断器、credential workload identity 或真实 wire test；因此不能把本轮写成 external signer 已可部署。下一步必须为选定 provider 增加 adapter、bounded timeout/retry、SDK telemetry、credential least privilege、真实 service emulator/staging fault injection 与多副本 rollout。
9. Replay tuple 保持冻结：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百二十七轮：Developer receipt signer durable recovery budget（2026-08-26）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [Google Cloud KMS .NET generated client](https://github.com/googleapis/google-cloud-dotnet/blob/main/apis/Google.Cloud.Kms.V1/Google.Cloud.Kms.V1/KeyManagementServiceClient.g.cs) | `AsymmetricSign` 的 SDK settings 显式固定 timeout、最大 attempts、可重试 status 与指数退避；远端签名 retry 必须有上限。 | workflow 侧不再把 typed transient signer outage 无限 durable 重放：持久化 recovery count，默认最多 5 次自动恢复，随后 fail closed 到 `ManualRecovery`。未来具体 provider adapter 的 SDK retry budget 仍必须更短，并计入同一次调用 deadline。 |
| [Azure Key Vault CryptographyClient](https://github.com/Azure/azure-sdk-for-net/blob/main/sdk/keyvault/Azure.Security.KeyVault.Keys/src/Cryptography/CryptographyClient.cs) | `SignAsync` 接收 cancellation token，remote/provider failure 由 SDK exception surface 暴露；调用方不能把任意 exception 当作永久可重试。 | 只有既有 `DeveloperReceiptSigningUnavailableException` 才消耗 durable recovery budget。caller cancellation、`ArgumentException` 与未知异常不进入该计数器。 |
| [Temporal .NET ActivityExecutionContext](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Activities/ActivityExecutionContext.cs) | activity cancellation、worker shutdown、heartbeat 与 durable attempt state 是不同信号；长任务必须显式维持 attempt lifecycle。 | `DeveloperReceiptSigningRecoveryCount` 成为 Job durable state；scheduled event 带本次 attempt，same RunAttempt 通过新 fencing token继续，耗尽时只产生一次 manual-recovery terminalization。 |

本轮落地：

1. `AgentRunJob.DeveloperReceiptSigningRecoveryCount` 随 File/SQL snapshot 持久化。历史 JSON 缺失字段按 `0` 兼容；负数 snapshot 被 SQL materialization 与 manager integrity boundary 拒绝，防止损坏状态绕过预算。
2. 新增独立 `DeveloperReceiptSigningRecoveryBackoff`，使用指数退避与仅正向 jitter。默认 base delay 为 `30s, 60s, 120s, 240s, 300s cap`；jitter 只延后、不提前，任何自动恢复都不会早于配置 base delay。
3. 配置默认值固定为 `InitialBackoffSeconds=30`、`MaxBackoffSeconds=300`、`MaxAttempts=5`、`JitterRatio=0.2`。startup validation 要求 initial 为 `30..3600` 秒、max 为 `1..86400` 秒且不短于 initial、attempts 为 `0..100`、jitter 为有限 `0..0.5`；禁止把初始值调成 hot loop。
4. 每次已分类 transient signing failure 先原子推进 durable count、清空旧 `NextAttemptAt`，再持久化新的 due time与 `job.developer-receipt-signing-recovery-scheduled`；event 的 `Attempt` 与日志中的 attempt/max 保持一致。
5. 当观察到的 failure 次数大于 `MaxAttempts` 时，manager 不再写下一次 due time，记录 `job.developer-receipt-signing-recovery-exhausted` 与 `coding_agent.developer_receipt_signing.recovery_exhausted`，并通过既有 fenced finalization 将同一 RunAttempt转为 `ManualRecovery`。后续 poll 不得再次 claim/orchestrate该 Job。
6. 故障注入覆盖两次 transient failure 的 `30s/60s` persisted backoff、强制推进 due time 后复用同一 RunAttempt、超过上限后恰好一次 `ManualRecovery`、随后 `1.2s` 无额外 orchestrator claim，以及配置边界、正向 jitter、cap与非法 attempt。
7. 本轮验证：Release build `0 warnings / 0 errors`；signer-focused Integration `37 passed / 0 skipped / 0 failed`；manager/options/store相关回归 `126 passed / 64 skipped / 0 failed`；完整 Unit `1844 passed / 4 skipped / 0 failed`；完整 Integration `1163 passed / 388 skipped / 0 failed`；Python `860 ran / 27 skipped / 0 failed`。format、736-file text hygiene、Replay preflight与 Kubernetes `1.36.0` Windows static render/schema/security/artifact Gate 均通过，Kubernetes attempt 为 `local-20260826-signer-recovery-budget`。
8. static/skipped 结果不等于真实 SQL Server、Docker daemon、API Server、CSI、external KMS/HSM、多副本/failover或长期 outage soak。当前仍没有 vendor adapter、provider per-call timeout、SDK retry budget、credential workload identity、真实 429/503/session-loss fault injection 与 mixed trust-bundle rollout evidence。
9. Replay tuple 保持冻结：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百二十八轮：External signer 进程内有界执行与隔离边界（2026-08-26，星期三）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [Azure Key Vault `CryptographyClient`](https://github.com/Azure/azure-sdk-for-net/blob/main/sdk/keyvault/Azure.Security.KeyVault.Keys/src/Cryptography/CryptographyClient.cs) | 远端签名提供 async API 与 cancellation surface；客户端必须把请求取消、SDK 调用完成和本地资源生命周期作为显式边界。 | `DeveloperToolExecutor` 只走 `SignAsync`，外层增加 soft timeout、cancellation grace 与物理 settlement retention；当前没有 Azure Key Vault/Managed HSM adapter，也没有真实 wire evidence。 |
| [AWS KMS `IAmazonKeyManagementService`](https://github.com/aws/aws-sdk-net/blob/master/sdk/src/Services/KeyManagementService/Generated/IAmazonKeyManagementService.cs) | KMS client接口提供异步调用与 cancellation token；调用方仍需限制并发、deadline 和 retry 叠加，不能把 logical cancellation等同于远端操作已结束。 | hard deadline或 caller cancellation返回后，非合作 provider仍占用原 process-local slot，直到物理 task settlement、cancellation callback drain与 CTS dispose完成；当前没有 AWS KMS adapter。 |
| [Google Cloud KMS generated client](https://github.com/googleapis/google-cloud-dotnet/blob/main/apis/Google.Cloud.Kms.V1/Google.Cloud.Kms.V1/KeyManagementServiceClient.g.cs) | generated client/settings暴露异步 RPC、timeout/retry等调用面，provider SDK budget必须受调用方总 deadline约束。 | 本轮固定 boundary默认 `10s` soft timeout、`2s` cancellation grace、每进程最多 `2` 个物理 signing operation；具体 GCP SDK retry settings、credential和真实 429/503测试尚未接入。 |
| [Temporal .NET `ActivityExecutionContext`](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Activities/ActivityExecutionContext.cs) | activity cancellation、worker shutdown和 durable attempt lifecycle是不同事实；logical caller离开不证明底层副作用已经 settlement。 | 将 logical caller completion与 provider physical settlement分离，并保留既有 Job durable recovery budget；但尚无跨 Worker durable provider-operation fencing，不宣称 exactly-once remote sign。 |

本轮落地：

1. `BoundedDeveloperReceiptAuthenticator` 在公开 authenticator外建立**进程内**有界执行/隔离边界。默认 `SignTimeoutSeconds=10`、`SignCancellationGraceSeconds=2`、`MaxConcurrentSignOperations=2`；它限制单个 Worker进程内的物理调用，不是集群级 semaphore、distributed circuit breaker或 durable operation registry。
2. adapter在返回 `ValueTask` 前发生的同步阻塞由 `Task.Run` 隔离，避免直接占住 executor调用线程；这只是 bounded quarantine，不是允许 vendor adapter用同步网络 I/O伪装异步。兼容性的同步 `Sign(...)` 现在也会阻塞等待同一个 `SignAsync(...)` boundary，不再直接委托 inner provider；正式 `DeveloperToolExecutor` 仍必须 await async入口，避免占用 Worker线程。
3. soft deadline先 signal provider cancellation；soft timeout加 grace后的 hard deadline才向 logical caller fail closed。hard deadline、caller cancellation或 boundary control failure后，只转移 slot ownership，不提前释放。
4. slot生命周期明确覆盖三段：**provider task settlement、`CancellationToken` callback drain、对应 CTS dispose**。即使 provider task已经完成，只要 `CancelAsync()` callback仍阻塞，slot继续以 `reason=cancellation-drain`保留，防止恶意或失控 SDK callback在后台无界积累。
5. slot饱和立即 fail fast为 `DeveloperReceiptAuthenticationProviderUnavailableException`，不排无界 waiter；deadline/control task同步失败也不会在 provider启动后留下无主调用。lease CAS保证 provider completion与 deadline/cancellation竞争时最多释放一次。
6. host dispose后拒绝新的 sign/status/verify入口，但不会在仍有物理 operation、cancellation drain或已进入 inner的 status/verify调用时立即 dispose provider；全部生命周期 lease settlement后才 dispose。semaphore刻意保留到进程退出，保证晚到 continuation仍可安全释放。
7. mandatory hosted startup validator现在由 `AddCodingAgent`在 Infrastructure层注册，不再要求每个 API/Worker组合根额外记住注册；validator直接注入最终 options与最终 `IDeveloperReceiptAuthenticator`并调用不可作为 DI service替换的 static guard。enabled时必须解析为 bounded wrapper，disabled时必须精确解析为 `DisabledDeveloperReceiptAuthenticator.Instance`；未来 vendor adapter只能替换 boundary内部 provider。
8. 新增低基数观测：`coding_agent.developer_receipt_signing.provider_deadlines`、`provider_abandonments`、`provider_admission_rejections`、`provider_slots.in_use`、`provider_slots.abandoned_retained`；固定 outcome/reason包括 `settled-after-cancellation`、`abandoned-retained`、`hard-deadline`、`caller-cancelled`、`concurrency-saturated`、`boundary-failure`与 `cancellation-drain`。telemetry/listener异常不得改变 slot ownership。
9. 定向测试覆盖正常 settlement、非合作 provider hard deadline/caller cancellation retention、soft cancellation、同步 `Sign`重新进入 bounded async boundary、同步阻塞 quarantine、setup阶段 caller cancellation不启动 provider、无关 `OperationCanceledException`不误分类、gauge生命周期、饱和、deadline factory/control failure、hostile listener、callback drain、status/verify dispose lease和 final DI替换 startup拒绝。
10. 当前**没有真实 AWS/Azure/GCP/HSM adapter**，也**没有跨 Worker durable provider-operation fencing**。现有 Job lease/fencing和 durable recovery count不能证明远端签名调用自身的唯一性；进程崩溃、Pod替换或网络不确定性后仍需 provider request identity/audit与人工仲裁设计。
11. static/skipped Gate只证明代码、配置和静态合同；不等于真实 KMS/HSM、SQL Server、Docker daemon、目标 Kubernetes、多副本/failover、credential/key状态、429/503/session loss或长期 outage/soak验收。整体生产化仍未完成，external signer不得标记为 production accepted。
12. Replay tuple继续冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百二十九轮：Retained signer capacity readiness 与单调恢复迟滞（2026-08-26，星期三）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [Azure Key Vault `CryptographyClient.SignAsync`](https://github.com/Azure/azure-sdk-for-net/blob/main/sdk/keyvault/Azure.Security.KeyVault.Keys/src/Cryptography/CryptographyClient.cs) | vendor client公开异步签名与 cancellation token；调用方仍需明确自己的并发、deadline、retry与非合作调用边界。 | bounded wrapper继续把 provider task settlement与 logical caller返回分离；本轮只把**全部 retained slots**占满识别为容量故障，不把普通短时并发占满误报为 readiness故障。 |
| [Google Cloud KMS generated client](https://github.com/googleapis/google-cloud-dotnet/blob/main/apis/Google.Cloud.Kms.V1/Google.Cloud.Kms.V1/KeyManagementServiceClient.g.cs) | generated settings显式包含 timeout/retry；外层系统不能假定 SDK默认值天然符合自己的故障预算。 | 生产配置固定 `SignTimeoutSeconds=10`、`SignCancellationGraceSeconds=2`、`MaxConcurrentSignOperations=2`与 `SignCapacityRecoveryStabilitySeconds=30`；vendor adapter仍必须证明其内部 attempts不会越过外层边界。 |
| [Kubernetes readiness probe](https://kubernetes.io/docs/concepts/configuration/liveness-readiness-startup-probes/) | readiness失败会把 Pod从服务端点移除，但容器继续运行并继续接受探测；它适合停止新流量，不等同于 liveness kill。 | `SigningCapacitySaturated`与 `SigningCapacityRecovering`都排空 readiness和 pre-claim admission；已经领取的工作不被取消，并可在物理 slot恢复后继续签名。 |
| [Temporal .NET `ActivityExecutionContext`](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Activities/ActivityExecutionContext.cs) | durable activity以 heartbeat/progress与 retry机制跨越 Worker进程生命周期；进程内资源状态不能替代 durable progress。 | signer capacity仍是进程本地准入信号；workflow recovery继续依赖 durable Job/RunAttempt、command journal和 fencing，而不是把 capacity状态当作远端 operation settlement证明。 |

本轮落地：

1. `BoundedDeveloperReceiptAuthenticator`新增 retained-capacity状态机：`Ready → SigningCapacitySaturated → SigningCapacityRecovering → Ready`。只有 `_retainedOperations == MaxConcurrentSignOperations`才进入 Saturated；普通合作性签名即使暂时占满 semaphore，也只对额外调用 fail fast，不排空 readiness。
2. Saturated时 `CanSign=false`，runtime condition为 `SigningCapacitySaturated`，readiness unhealthy，pre-claim gate使用固定低基数 reason `developer-receipt-authentication-signing-capacity-saturated`拒绝新 run/decision claim。
3. 任一 retained physical operation完成时先释放 semaphore slot，再减少 retained计数并进入 Recovering。此时 `CanSign=true`，因此已领取工作可以使用恢复的容量完成 authenticated receipt；但 readiness与新工作 admission继续排空，reason为 `developer-receipt-authentication-signing-capacity-recovering`。
4. Recovering使用 `TimeProvider.GetTimestamp()`与 `GetElapsedTime(...)`执行单调恢复迟滞，默认30秒，配置范围1至300秒。墙钟跳变不会提前结束窗口；窗口内再次达到 retained full saturation会回到 Saturated并重置恢复起点。
5. 新增 `coding_agent.developer_receipt_signing.provider_capacity_transitions` counter，只在状态转换时记录 `state=ready|saturated|recovering`，不在每次 health probe中放大；持续 saturated/recovering或高频抖动应阻断放量并触发 provider调查。
6. appsettings、Production appsettings、Kubernetes ConfigMap和生产合同 validator全部固定 `DeveloperReceiptAuthentication__SignCapacityRecoveryStabilitySeconds: "30"`；mutation tests覆盖漂移与缺失。
7. 完整验证通过：locked restore；format；Release build `0 warnings / 0 errors`；Unit `1885 passed / 4 skipped / 0 failed`；Integration `1167 passed / 388 skipped / 0 failed`；Python `866 ran / 27 skipped / 0 failed`；742-file text hygiene；Replay preflight；Kubernetes `1.36.0` Windows render/schema/security/artifact Gate，attempt为 `local-20260826-signer-capacity-readiness`。专项覆盖普通并发不误排空、retained full saturation、物理 slot释放后的 Recovering、existing-work签名、30秒单调窗口、再次饱和重置窗口、低基数 transition metric、health描述与 admission reason。
8. 该状态仍是**每进程**容量准入，不是跨 Worker semaphore、provider circuit breaker、durable remote-operation fencing或远端 settlement reconciliation。水平扩容会近似线性增加 provider总并发，必须按 `replicas × MaxConcurrentSignOperations × SDK internal attempts`重新核算 quota和故障预算。
9. 当前仓库仍没有真实 AWS/Azure/GCP/HSM adapter；进程崩溃后无法仅凭本地状态确认远端 sign request是否接收、完成或产生语义副作用。真实 credential、key lifecycle、429/503、网络分区、多副本、rolling replacement与长期 outage/soak仍是发布阻断项，整体生产验收未完成。
10. Replay tuple保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百三十轮：Signer slot release invariant fail-closed（2026-08-26，星期三）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [.NET `SemaphoreSlim.Release`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/Threading/SemaphoreSlim.cs) | release在超过maximum count时抛`SemaphoreFullException`，并且dispose不能与其他成员并发；调用方不能把release异常当作“容量已经归还”。 | signer boundary现在只有在`Release()`真实成功后才减少in-use/retained gauges并推进Recovering；任何release异常都会永久锁存本进程capacity unavailable。 |
| [Kubernetes readiness probe](https://kubernetes.io/docs/concepts/configuration/liveness-readiness-startup-probes/) | readiness适合把异常实例从新流量中摘除，不会修复进程内损坏或替代liveness/人工处置。 | release invariant failure保持`SigningCapacitySaturated`、readiness 503与pre-claim drain；直接sign调用也fail closed，直到受控process replacement。 |
| [Temporal .NET `ActivityExecutionContext`](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Activities/ActivityExecutionContext.cs) | Worker进程故障与durable activity progress是不同层面；替换进程前后仍需基于持久状态恢复。 | replacement不能凭capacity reset重发已经Verified的command或假定远端sign未完成；仍需保留Job/RunAttempt、fencing与provider audit证据。 |

本轮落地：

1. 修复了一个极端但关键的fail-open边界：旧实现即使`SemaphoreSlim.Release()`抛异常，也会继续减少`provider_slots.in_use`、retained gauge与retained状态，从而可能错误进入Recovering并在30秒后宣称Ready。
2. `MarkSlotSettled`现在先确认physical slot release成功。只有成功后才减少in-use gauge、按reason减少retained gauge并允许状态机进入Recovering；失败时所有capacity ownership信号保持占用，不伪造资源归还。
3. release失败会锁存`_capacityReleaseFaulted`，把capacity固定为Saturated并禁止未来`SignAsync`进入provider。该锁存不会通过health probe、计时窗口或其他retained settlement自动清除，只能通过受控process replacement恢复。
4. 新增低基数counter `coding_agent.developer_receipt_signing.provider_capacity_invariant_failures{reason=slot-release-failed}`；直接sign拒绝记录既有admission counter的`reason=capacity-invariant-failure`。两者均不得附加exception、key、endpoint或receipt标签。
5. 故障注入通过reflection把semaphore预置到maximum，稳定触发settlement release failure；测试证明状态保持`SigningCapacitySaturated`、`CanSign=false`、新sign被拒绝、inner provider不再被调用，且两个新reason各只有一个tag。
6. 该异常按P0处理。operator必须停止放量、保存provider audit与durable fencing证据后执行受控replacement；不得人工调整gauge、通过HPA扩容绕过或把restart解释为旧远端operation已settlement。
7. 完整验证通过：locked restore；format；Release build `0 warnings / 0 errors`；Unit `1886 passed / 4 skipped / 0 failed`；Integration在Kubernetes render完成后串行重跑为`1167 passed / 388 skipped / 0 failed`；Python `866 ran / 27 skipped / 0 failed`；742-file text hygiene；Replay preflight；Kubernetes `1.36.0` Windows render/schema/security/artifact Gate，attempt为`local-20260826-signer-slot-release-invariant`。首次并行执行Integration与Kubernetes Gate时，render artifact重建窗口导致7个仅依赖`artifacts/kubernetes/rendered-base.yaml`的测试瞬时找不到文件；Gate完成后未改代码的串行重跑全部通过，因此不把该并发编排竞态记为产品逻辑通过证据。
8. 本轮仍没有真实AWS/Azure/GCP/HSM adapter、跨Worker durable provider-operation fencing或crash后settlement reconciliation；它只确保本地semaphore bookkeeping损坏不会错误恢复流量，整体生产验收仍未完成。
9. Replay tuple保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百三十一轮：Attempt-bound Kubernetes artifact read barrier（2026-08-26，星期三）

| 对象 | 官方实现/原则 | 本项目采用与保留差距 |
|---|---|---|
| [GitHub `actions/upload-artifact`](https://github.com/actions/upload-artifact) | v4及后续artifact以一次创建、不可变内容和唯一名称消除并发job对同一artifact的静默拼接/覆盖；消费者必须绑定明确产物，而不是猜测共享目录当前内容。 | 本地manifest Gate仍需在固定`artifacts/kubernetes`目录原子重建，因此Integration消费者不再把rendered YAML当作无版本普通文件读取，而是经`gate-status.json`绑定attempt、状态、length和SHA-256。 |
| [GitHub `upload-artifact` migration contract](https://github.com/actions/upload-artifact/blob/main/docs/MIGRATION.md) | 覆盖意味着删除旧artifact并创建新artifact，不是对旧内容就地变更；删除/创建窗口需要显式代际边界。 | `ReadVerifiedKubernetesArtifact`把`running`视为尚未发布并最多等待60秒；`failed`、非canonical schema、重复/缺失binding、长度或摘要漂移立即fail closed。 |
| [Kubernetes readiness/startup probes](https://kubernetes.io/docs/concepts/configuration/liveness-readiness-startup-probes/) | 尚未完成初始化与明确失败是两种不同状态；调用方不能把短暂未就绪当成通过，也不能把失败无限等待成成功。 | helper只对prepare/rebuild期间的文件缺失、I/O和JSON瞬态重试；读取payload前后要求status bytes完全一致，形成轻量seqlock，阻止跨attempt拼接。 |

本轮落地：

1. `tests/CodingAgent.IntegrationTests/KubernetesSecretIsolationTests.cs`中所有`rendered-base.yaml`与`validation-input.yaml`读取统一经过`ReadVerifiedKubernetesArtifact`；新增文件名allowlist，禁止测试绕过verified read读取任意generated artifact。
2. helper只接受`coding-agent-kubernetes-gate-artifacts/v1`、非空attempt ID与`state=passed`；每个目标文件必须恰有一个positive length与64位lowercase SHA-256 binding。
3. payload读取前后重新读取`gate-status.json`并比较exact bytes；attempt/status切换则重新等待，稳定后再验证实际长度、摘要和strict UTF-8。`running`只表示等待，`failed`或binding drift不会被误判为瞬态。
4. 故意并行运行Integration与会删除、重建artifact目录的Kubernetes Gate，定向attempt `local-20260826-kubernetes-artifact-read-barrier`与全量attempt `local-20260826-kubernetes-artifact-read-barrier-full`均通过；全量Integration同时为`1167 passed / 388 skipped / 0 failed`，上一轮首次并行出现的7个`FileNotFoundException`没有复现。完整门禁同时通过locked restore、format、Release build `0 warnings / 0 errors`、Unit `1886 passed / 4 skipped / 0 failed`、Python `866 ran / 27 skipped / 0 failed`、742-file text hygiene与Replay preflight。
5. 因此上一轮“Integration不得与manifest Gate并行”的临时编排规避已被本轮verified read合同取代：现在允许两者并行，但任何读取generated Kubernetes artifact的测试必须经过attempt/length/hash屏障；直接`File.ReadAll*`仍属发布合同违规。
6. 本轮只解决同一workspace内manifest producer/consumer的代际竞态；尚未证明GitHub artifact service、跨runner custody、target-cluster admission、rollout、真实SQL/Docker/KMS/HSM、HA/failover或长期outage/soak，整体生产验收仍未完成。

Replay tuple保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百三十二轮：Azure Key Vault remote receipt signer 与生产 Agent 对照（2026-08-26，星期三）

| GitHub/官方实现 | 可复用生产原则 | 本项目本轮落地与边界 |
|---|---|---|
| [OpenHands](https://github.com/OpenHands/OpenHands) | Agent Server、automation、workspace/event职责分离；直接在宿主运行会拥有完整文件系统权限，因此正式执行面应使用隔离 sandbox/backend。 | 本项目继续保持 API、Worker、Docker sandbox、durable journal 与 release/cleanup control plane 分离；receipt 私钥不进入 sandbox、API、journal 或 replay。Azure provider下 Worker也不再需要本地私钥文件。 |
| [LangGraph](https://github.com/langchain-ai/langgraph) | 长运行、stateful Agent需要 durable execution、失败后从持久状态恢复，而不是依赖一个对话或进程一直存活。 | provider outage只关闭ready/pre-claim admission；active durable run按既有30秒recovery lineage恢复，已Verified命令不重放。remote signer状态仍是process-local，不能替代durable job fencing。 |
| [Microsoft Agent Framework](https://github.com/microsoft/agent-framework) | workflow checkpointing、human-in-the-loop与OpenTelemetry是一等能力；生产认证应使用具体credential，避免`DefaultAzureCredential`的隐式fallback。 | signer显式构造`WorkloadIdentityCredential`，固定tenant/client/token path；provider状态只输出`available/unavailable`低基数transition metric，并通过startup possession probe和后台bounded recovery probe控制admission。 |
| [OpenAI Agents SDK](https://github.com/openai/openai-agents-python) | sandbox、guardrail、session和tracing属于不同边界；长任务workspace state不能被误当成认证或执行授权。 | 本项目的digest-pinned public trust bundle是独立验签边界；远端签名返回只有在本地P-256 trust-bundle reverify成功后才发布receipt。 |
| [Azure Key Vault REST Sign](https://learn.microsoft.com/rest/api/keyvault/keys/sign/sign?view=rest-keyvault-keys-2025-07-01) | Sign API接收digest和明确algorithm/key version；调用方应固定version并最小授权。 | 新adapter只发送SHA-256 digest和`ES256`，要求response `kid`精确等于配置的versioned URI，并拒绝redirect、cookie、decompression、超16 KiB响应、非canonical JSON/base64url和非64-byte P1363签名。 |

本轮生产化改动：

1. `DeveloperReceiptAuthentication:Provider`支持`local-pem`与`azure-key-vault`，两者共享同一digest-pinned public trust bundle。Azure配置与本地`SigningKeyPath`严格互斥，未知provider fail closed。
2. Key Vault URI只接受public Azure `https://{vault}.vault.azure.net/keys/{name}/{32-hex-version}`；vault name固定3–24位lowercase alphanumeric/hyphen，禁止多级前缀、首尾hyphen与连续hyphen，禁止`latest`、query、fragment、userinfo、non-default port和非canonical编码。
3. Entra token acquisition与Key Vault Sign共用同一显式HTTP CONNECT proxy transport。`AzureEgressProxyEndpoint`只接受lowercase DNS、无credential/path/query/fragment的canonical `http://host:non-default-port`；不读取系统默认proxy或`NO_PROXY`作为授权来源。
4. 每次签名保持`canonical receipt input → SHA-256 digest → remote ES256 → exact key/result validation → local trust-bundle Verify → publish`。digest、signature、token path、URI、request ID、raw SDK/HTTP正文均不得进入异常、日志、journal或metrics。
5. startup通过最终`BoundedDeveloperReceiptAuthenticator`对随机32-byte challenge执行possession proof。transient outage允许host启动但ready与claim保持drain；permanent result/config/trust failure阻止启动。
6. background recovery只在Azure provider处于transient `Unavailable`且`RequiresProviderRecoveryProbe=true`时按固定有界间隔重试。permanent failure关闭后续probe，active work仍受原有concurrency、soft deadline、cancellation grace、retained-slot与capacity recovery稳定窗口约束。
7. 新增/扩展测试覆盖startup transient/permanent、transient→success recovery、permanent no-reprobe、真实在途caller cancellation、DI provider选择、三个mandatory hosted service、availability tag、严格vault hostname和显式proxy wiring。本轮定向结果为`54 passed / 0 failed`；完整Unit/Integration/Python/Kubernetes/Replay Gate尚待本轮重跑。
8. 依赖差距保持显式：当前由于NuGet通道持续TLS EOF，locked implementation使用本机缓存`Azure.Identity 1.14.2`和Key Vault REST `2025-07-01` adapter；没有把Visual Studio内置旧DLL vendor进仓库。NuGet恢复后必须评估迁移到受支持的最新`Azure.Identity`及官方`Azure.Security.KeyVault.Keys.CryptographyClient`，并通过wire-compat、retry、proxy、cancellation、exception-redaction和rotation回归后才能替换。
9. 尚未完成live Entra federation、只含`Microsoft.KeyVault/vaults/keys/sign/action`的key-scope RBAC、private endpoint/approved CONNECT proxy、真实429/5xx/timeout、key disable/revoke、multi-Pod rollout、长期outage/soak或Azure audit log验收。因此本轮仍不能宣称整体Agent已完成正式生产验收。

Replay tuple继续冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


### 2026-08-26 Azure Key Vault Kubernetes overlay：从“代码支持”推进到可审查部署合同

本轮继续只采用官方仓库或官方文档作为对照，不把通用 Agent 框架的功能表当成生产安全证明。

| 官方参考 | 可复用生产模式 | 本项目本轮落地/仍有差距 |
|---|---|---|
| [OpenHands](https://github.com/OpenHands/OpenHands) | Agent 逻辑、runtime/sandbox 与部署配置分离；高权限执行不能因“Agent 能工作”就默认可信。 | Azure signer 变更只发生在 Worker 身份与签名边界；API、Docker sandbox、workspace 与公共验签 bundle 的既有挂载必须保持不变。渲染 validator 现在会阻止 overlay 意外删除这些挂载。 |
| [SWE-agent](https://github.com/SWE-agent/SWE-agent) 与 [SWE-ReX](https://github.com/SWE-agent/SWE-ReX) | Agent/trajectory 与执行环境解耦，执行 backend 是独立安全边界。 | receipt 私钥不进入 Agent trajectory、workspace 或 sandbox；Azure 路径完全移除本地私钥 init container、source/material volume 与应用 private-key mount，只保留本地 public trust bundle 验签。 |
| [Flux source-controller](https://github.com/fluxcd/source-controller) | 获取的 artifact 用 revision/digest 表示，不把可变目录当成可信发布代际。 | Kubernetes Gate 将 Azure 渲染结果纳入 attempt-bound artifact contract；受审文件从 6 个扩展为 7 个，新增 `rendered-azure-key-vault-overlay.yaml`，terminal status 绑定长度与 SHA-256。 |
| [Sigstore policy-controller](https://github.com/sigstore/policy-controller) 与 [Kyverno](https://github.com/kyverno/kyverno) | 在 admission/policy 层验证签名、attestation、identity 和规则，而不是仅依赖构建成功。 | 本项目当前在仓库 Gate 中对 source/rendered overlay 做 fail-closed 合同验证；尚未把 receipt signer overlay 变成目标集群 admission policy，也尚未完成真实 Azure identity/RBAC/audit acceptance。 |
| [Argo Rollouts](https://github.com/argoproj/argo-rollouts) | canary、analysis、abort/rollback 是独立控制面，发布不应等价于一次性替换 Deployment。 | 运维文档要求单 Worker canary、possession proof、本地验签与 drain 后 rollout；当前 base 仍是标准 Deployment，尚未引入 Argo Rollouts 或等价自动化 progressive-delivery controller。 |
| [Kubernetes `VolumeMount`](https://github.com/kubernetes/kubernetes/blob/master/staging/src/k8s.io/api/core/v1/types.go) | `volumeMounts` 的 strategic-merge key 是 `mountPath`。 | 本轮发现真实缺陷：按 `name` 写 `$patch: delete` 会让 Kustomize 替换整个应用 mount 列表，静默丢失 workspace、deployment route、Docker TLS、OTLP TLS 与 public trust bundle。patch 已改为按 `/opt/coding-agent/developer-receipt-signing` 的 `mountPath` 删除，并加入 mutation regression。 |

本轮部署合同收紧如下：

1. `configmap.patch.yaml` 在同一个对象中原子切换 `Provider=azure-key-vault`、以 YAML `null` 删除 `SigningKeyPath`，并同时固定 versioned HTTPS Key Vault URI、lowercase signing-key SHA-256、tenant/client UUID、federated-token path、显式 CONNECT proxy 与有界 retry/timeout。渲染结果中 `SigningKeyPath` 必须完全消失。
2. Worker ServiceAccount annotation 与应用 tenant/client 配置必须一致；Pod 继续保持 `automountServiceAccountToken: false`，只投射 audience 为 `api://AzureADTokenExchange`、`expirationSeconds=3600` 的命名 token 到 `/var/run/secrets/azure/tokens/azure-identity-token`。
3. Azure rollout 中禁止 ambient `HTTP_PROXY`、`HTTPS_PROXY`、`ALL_PROXY`、`NO_PROXY` 和任何 Azure client secret；唯一授权出口是 `http://coding-agent-egress-proxy.coding-agent-egress.svc.cluster.local:3128`。
4. `tools/ci/validate_azure_key_vault_overlay.py` 同时验证 exact source file set、Kustomization target、原子 provider switch、identity/token/proxy、local private-key material 完全消失、public trust bundle 仍存在、既有关键 mounts 未丢失，以及 strict UTF-8/LF/final-LF。18 个 mutation tests 覆盖错误 merge key、配置漂移、token 漂移、ambient proxy、client secret、未版本化 Key URI、trust mount 丢失等回归。
5. Windows/Linux Kubernetes Gate 都已接入 base 与 Azure overlay 的 Kustomize render、strict kubeconform、kube-linter、source/rendered validator 和 7-file artifact custody。2026-08-26 本地 Windows 完整 attempt `local-full-gate-20260827-1` 通过；Linux shell 入口已接线但本 Windows 环境没有 `bash.exe`，仍必须由 Ubuntu CI 实跑。

本轮完整本地静态/合同证据为：locked restore 通过；format verify 通过；Release build `0 warnings / 0 errors`；Unit `1930 passed / 4 skipped / 0 failed`；Integration `1167 passed / 388 skipped / 0 failed`；Python `888 ran / 27 skipped / 0 failed`；Azure overlay mutation `18 passed / 0 failed`；repository text hygiene `755 files`；Replay、cleanup rollback、submission admission、release pushed-digest 与 Windows Kubernetes Gate 全部通过。

限制必须继续显式：overlay 内仍是 vault、tenant、client、key ID、trust digest/sequence 等 placeholder，禁止原样 apply；本机 NuGet feed 仍可能出现 TLS EOF，因此本地 locked restore 使用 `--ignore-failed-sources -p:NuGetAudit=false`，CI 独立 vulnerability audit 没有删除或弱化；真实 Entra federation、key-scope sign-only RBAC、approved proxy、Key Vault 429/5xx/disable/revoke、multi-Pod rollout、长期 outage/soak 和 Azure audit log 尚未验收。以上只证明本地静态/合同 Gate，不构成正式生产验收。

Replay tuple 继续冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


## 2026-08-27 同类项目对 evaluation/runtime 分层的继续吸收

| 上游项目/官方机制 | 可复用模式 | 本项目本轮落地 | 仍未宣称的能力 |
|---|---|---|---|
| [OpenHands benchmarks](https://github.com/OpenHands/benchmarks) | benchmark harness 与 Docker/remote workspace 分离；remote evaluation 使用与 SDK revision 绑定的预构建镜像并按实例隔离运行。 | fixture registry publisher 与真正的 benchmark runner 分离；registry publication 只承诺 fixture bytes，不把 publisher job 冒充 Agent execution。 | 尚无 OpenHands 式真实远端大规模 benchmark、真实 provider/model 或完整并行实例 acceptance。 |
| [SWE-bench evaluation harness](https://github.com/SWE-bench/SWE-bench/blob/main/docs/guides/evaluation.md) | 固定实例、容器化执行、每实例结果和完整日志分开保存，避免只看聚合成功率。 | suite/registry/exact Job set/evidence 分层；final registry publication 不携带 fixture bytes，quality evidence 由后续 gate 单独生成。 | registry attestation 不是 patch correctness、held-out test 或不可挑选 benchmark execution 证明。 |
| [SWE-ReX](https://github.com/SWE-agent/SWE-ReX) | agent logic 与 sandbox/runtime deployment 解耦，同一 agent 可运行于不同隔离后端。 | publisher tool、GitHub protected publisher 和 benchmark runner 明确成为三个安全边界；本地工具不因功能相同而获得生产身份。 | 尚未完成多 backend runtime 一致性、Linux/Docker/Kubernetes live isolation 与多节点 soak。 |
| [GitHub environments](https://docs.github.com/en/actions/reference/workflows-and-actions/deployments-and-environments) | required reviewers、prevent self-review、deployment branch policy 在 job 启动及 secret/OIDC 使用前形成审批边界。 | 唯一受信入口固定 environment `production-evaluation-registry-publisher`，OIDC/attestation 权限只在 protected publish job。 | workflow YAML 不能证明仓库真实配置了 reviewers、branch policy 或 no-bypass；必须现场验收。 |
| [actions/attest](https://github.com/actions/attest) | subject digest/checksum 与 custom predicate 通过 in-toto/Sigstore attestation 绑定，并由 `gh attestation verify` 检查 signer identity。 | registry subject、source artifact receipt、publisher manifest、run/attempt/workflow/environment context进入 custom predicate；final upload 前进行结构与密码学身份双重验证。 | GitHub retention/attestation 不是 WORM/object lock，也不替代 fixture source 审核或 benchmark quality evidence。 |
| [GitHub Actions security hardening](https://docs.github.com/en/actions/how-tos/security-for-github-actions/security-guides/security-hardening-for-github-actions) + [Workflow Runs REST](https://docs.github.com/en/rest/actions/workflow-runs) | external action 应使用完整 commit SHA；run metadata 暴露 `referenced_workflows`，可辅助约束 reusable workflow closure。 | source receipt 升至 `coding-agent-evaluation-fixture-source/v3`；只接受完整小写 40-character SHA 的 external `uses:`，拒绝 mutable/expression/local/`docker://`/reusable/anchor/flow indirection，要求 `referenced_workflows=[]`，并用 `coding-agent-evaluation-fixture-source-workflow-action-dependencies/v1` 的 `actionDependencies` digest 绑定 workflow digest 与 ordered exact references，最终进入 publication predicate v5。 | 该 scanner 只约束声明式 `uses`，不证明 `run:` 内没有 `curl`、包管理器、动态下载或其他间接执行；仍需审核 exact source commit。 |

本轮新增 `.github/workflows/publish-evaluation-fixture-registry.yml`、`evaluation_fixture_registry_publication.py` 及静态/mutation tests。source artifact 只接受 same-repository、non-fork、successful default-branch exact run attempt，并要求 `source_run_attempt`、`source_artifact_name`、artifact digest、canonical run URL 和 retention timestamp window 与审批值一致；protected reviewer 还必须独立核对 `source_workflow_path` 与 `source_workflow_sha256`，publisher 会从 exact source commit 通过 Contents REST raw media type 复取文件并复算 digest。publisher bundle 和 registry output 都绑定 immutable ID/digest 与 run attempt；`publish-registry` 非零后不能继续 attest/upload。source artifact 的处理进一步采用 `actions/download-artifact` v8 `skip-decompress: true`：先验证 REST provenance，再把 raw archive 放入 quarantine。GitHub-hosted `ubuntu-24.04` preflight 直接执行 Python extraction policy/mutation suite；protected job 强制 `--require-fd-relative`，不允许 production path-based fallback。仓库内提取器限制 canonical ASCII path、entry type、compression、file/count/total bounds，逐层执行 dirfd + no-follow handle binding 与 exclusive create，并以 exact inventory terminal rescan、逐文件 SHA-256 terminal rehash 收口；失败时仅对已验证子集执行 fd-relative partial destination cleanup，未知节点或 identity/cleanup 异常保留现场并 fail closed。Windows fallback 只用于本地 contract/mutation tests，随后 C# publisher 仍独立进行 no-follow、hardlink、native identity、stable reread 和 exact inventory 复核。提取结果的 `source-extraction.json` 不再是 attempt-local 临时日志：它以 `sourceReceiptSha256` exact 绑定 `source-artifact.json`，复制进 final publication，其 `fixtureDigest` 还必须与 registry 对完整 canonical `(path, length, SHA-256)` 文件集合的 commitment exact 相等；receipt digest、artifact identity、required fd-relative、terminal rehash checks 和该 `fixtureDigest` 全部进入 `coding-agent-evaluation-fixture-registry-publication-predicate/v5` 并由 attestation 覆盖。这一顺序吸收了上游 artifact custody 与隔离 runtime 的设计，同时避免让通用 download action 在 provenance Gate 前直接展开 fixture bytes；但本地 green、workflow digest 或 registry signature 仍不等于正式生产 Agent 验收。

仍需真实 GitHub protected environment、Linux artifact custody、OIDC/Sigstore verify、不可变归档、真实 provider/model、完整 Job set、Docker/Kubernetes rollout/rollback、SQL、多节点和 soak evidence。在这些 Gate 完成前，整体状态仍不是 production accepted。

## 第一百三十三轮：GitHub Actions 双层静态安全门禁（2026-08-27，星期四）

| GitHub/同类实现 | 可复用生产原则 | 本项目落地 | 仍未覆盖 |
|---|---|---|---|
| [GitHub Actions security hardening](https://docs.github.com/en/actions/how-tos/security-for-github-actions/security-guides/security-hardening-for-github-actions) | 外部 action固定完整commit SHA、最小化`GITHUB_TOKEN`权限，并把workflow视为高权限供应链代码。 | 现有完整SHA contract之外，真实protected publisher workflow必须通过自身dependency scanner；顶层零权限改为canonical block-style `contents: none`，避免被flow mapping拒绝后只能在现场失败。 | 仓库workflow不能证明environment reviewers、prevent self-review、branch policy或bypass真实配置。 |
| [zizmor](https://github.com/zizmorcore/zizmor) | 在actionlint语法检查之外对危险表达式、权限、触发器和action引用执行GitHub Actions专用安全审计。 | checksum-pinned `zizmor 1.29.0` 与 actionlint `1.7.12` 同时运行；offline/no-config/no-ignores/strict collection/auditor persona固定，阻断low-or-higher且high-confidence finding，并要求 shell 数据先经 step `env:` 边界绑定、显式 job permission 带 rationale。 | offline规则集不执行需要GitHub API的online audits；informational 或 low-confidence finding 不在 blocking threshold 内。 |
| [OpenSSF Scorecard PinDependencies](https://github.com/ossf/scorecard/blob/main/docs/checks.md#pinned-dependencies) | 供应链依赖应绑定不可变版本，并由自动Gate防止回退。 | Linux/Windows linter release archive也各自绑定SHA-256；mutation tests删除或漂移zizmor checksum、offline/no-config policy时必须失败。 | 固定二进制摘要不等于上游项目治理、构建可复现性或组织级artifact镜像。 |

本轮直接关闭一个真实部署前缺口：source scanner会拒绝flow-style mapping，但实际publisher此前包含`permissions: {}`，mutation fixture并未覆盖真实workflow bytes。现在仓库测试直接扫描实际workflow并固定其10条external action记录；actionlint与zizmor也对同一6-file集合通过。本地结果仍只是repository/static contract，不是live production acceptance。

Replay tuple保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百三十四轮：固定 GitHub CLI 与 verifier step 完整性（2026-08-27，星期四）

| GitHub/同类实现 | 可复用生产原则 | 本项目落地 | 仍未覆盖 |
|---|---|---|---|
| [GitHub CLI](https://github.com/cli/cli) / [v2.97.0](https://github.com/cli/cli/releases/tag/v2.97.0) | runner image 中存在某个 CLI 不等于发布流程审核了该 binary；关键 verifier 应固定版本、资产摘要、安装后 metadata 与执行路径。 | 六个 workflow 同时固定 archive SHA-256 `a2c9…8112` 和 binary SHA-256 `1415…c409`，限制 HTTPS redirect/TLS 1.2+；archive、extracted binary、installed binary 三次校验后，要求 `/usr/local/bin/gh` 为 `0:0:755:regular file` 且 exact version 为 `2.97.0`。 | 尚未在真实 GitHub-hosted runner 上验证下载端点、archive/binary bytes、网络策略和 runner image 交互。 |
| [GitHub artifact attestations](https://docs.github.com/en/actions/security-for-github-actions/using-artifact-attestations) / [`actions/attest`](https://github.com/actions/attest) | verifier 必须同时执行并绑定 subject、repository、signer workflow、source ref/digest 和 predicate；安装时可信不代表执行前仍是同一 binary。 | installer 紧邻 verifier；verifier 入口重验 binary digest、metadata、version。`(workflow, job)` 还固定 exact verifier step name 与 SHA-256，覆盖函数调用、flags、控制流和退出码。 | 本地 hash/测试不能证明真实 OIDC、Fulcio/Rekor、OCI bundle publication 或在线 verification。 |
| [GitHub Actions security hardening](https://docs.github.com/en/actions/security-for-github-actions/security-guides/security-hardening-for-github-actions) | workflow 是高权限供应链代码；不可只匹配局部字符串，必须控制 step 与 job envelope、条件、错误传播和依赖解析。 | parser 识别所有 `^      -` 边界并拒绝 named/unnamed interposition；六个 full-job SHA-256 绑定 `if`、`needs`、`env`、`permissions`、`environment` 和 step 顺序，禁止 job-level `continue-on-error`、`strategy`、`container`、`services`。 | 代码库合同不能读取或强制 GitHub environment reviewer、prevent self-review、branch restriction、admin bypass。 |
| [GitHub runner-images](https://github.com/actions/runner-images) | hosted image 软件会演进；生产流程不应把 ambient 工具版本或 runner label 当作稳定 API。 | 六个 verifier job 都固定 `runs-on: ubuntu-24.04`；`/usr/local/bin/gh` 是唯一 verifier executable，九次调用不依赖 PATH。C# 独立复算 verifier-step 与 full-job digest。 | 仍需 runner image 更新演练和真实 Linux 执行证据。 |

这轮关闭的是 ambient `gh` 信任、named-step-only 解析、函数未调用和退出码吞噬四类 repository bypass。它不等于 Agent 已完成真实生产验收；GitHub protected environment、OIDC/Sigstore、GHCR、Linux/Docker、Azure、Kubernetes、SQL、多节点、不可变归档和 soak 仍需现场 evidence。阶段结论只能是 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百三十五轮：Replay-safe durable LLM token telemetry（2026-08-27，星期四）

| GitHub/同类实现 | 可复用生产原则 | 本项目落地 | 仍未覆盖 |
|---|---|---|---|
| [OpenAI Codex usage 双计问题 #14489](https://github.com/openai/codex/issues/14489) | 重复或陈旧 usage 事件会污染累计值；token telemetry 必须具有清晰的新鲜事件边界，不能把 replay 当成再次结算。 | SQL ledger 保持唯一 accounting authority；usage-settling store 方法返回 `LlmOperationSettlementResult`，`coding_agent.llm_tokens.settled` 只在 authority 返回 `WasNewlySettled=true` 时发射。相同 durable fact 的幂等重复写和 verified snapshot replay/recovery 都不补发。 | repository tests 已覆盖 raw-response 与 oversized-response 两条 client 路径在 `WasNewlySettled=false` 时不发指标，也覆盖 SQL first write=true、identical replay=false；真实 SQL commit-ack 丢失与跨进程重试仍待现场故障注入。 |
| [LangGraph durable execution](https://github.com/langchain-ai/langgraph/blob/main/docs/docs/concepts/durable_execution.md) | 可恢复执行中的外部副作用必须放在 deterministic/idempotent 边界内；恢复读取不能重复副作用。 | raw response 与 provider usage 在同一 durable settlement 边界绑定；settlement conflict/error fail closed 且不发 settled，snapshot recovery 只读取 durable fact。允许 commit 后进程崩溃造成观察欠计，禁止 replay 补计造成双计。 | 尚未完成真实 SQL 断连、commit-ack 丢失、进程 kill 与 Kubernetes takeover 故障注入。 |
| [SWE-agent cost limits](https://github.com/SWE-agent/SWE-agent/blob/main/docs/config/config.md) | 应同时提供 per-instance 与 total cost/usage ceiling，并在调用前阻止继续消费。 | RunAttempt 冻结 input/output/total maxima；每次调用先做 input/output/total reservation。SQL authorization 返回固定 denial flags，多个 exhausted 维度可组合，telemetry 只使用三个固定低基数 budget labels。 | 当前按 provider token usage 执行预算，不含实时价格表、货币成本预算或多模型价格折算；真实 provider 账单对账仍待现场验收。 |

本轮关闭了“指标仅注册、生产调用点未落地”以及“幂等 store write 缺少显式 transition outcome”两个 repository 缺口：missing/invalid usage、精确 token-budget denial、fresh durable settlement、settlement conflict/error 都有明确发射点和 fail-closed 测试；纯 dispatch-count denial 不会误报为 token exhaustion，重复 durable settlement 也不会再次累计 settled tokens。指标不含 job/run/operation/dispatch/request/provider ID、model、endpoint、prompt、response 或异常正文。SQL integration tests 在未设置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 的本机环境会 skip，因此不能据此声明真实 SQL 已验收。阶段结论只能是 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-27 token budget / checkpoint conformance 增量对标

本轮固定浅克隆快照，避免把滚动 `main` 当作可重复证据：

| 项目 | reviewed commit | 本轮直接检查的实现面 | 吸收与边界 |
| --- | --- | --- | --- |
| [SWE-agent](https://github.com/SWE-agent/SWE-agent) | `3ea751c087f32b16e039a2233dd6eefecef325d5` | `sweagent/agent/models.py` 的 per-instance/total cost limit、call limit、input/output token 统计与 limit exception | 借鉴 task/call 级资源可见性和显式拒绝；不照搬进程内 stats 作为 authority。本项目仍要求网络调用前 SQL reservation、provider response 后 durable settlement、unknown outcome 不退款。 |
| [OpenHands](https://github.com/All-Hands-AI/OpenHands) | `1a7130ce96331a4c645b36e42c25b7e92af555fa` | Agent Server adapter/metrics contract 中的 `accumulated_cost`、`max_budget_per_task`、`accumulated_token_usage` 与 usage entries | 借鉴累计 usage、task budget 和 usage identity 的产品可见性；UI/API metrics 只做 observation，不得覆盖本项目 SQL ledger。 |
| [LangGraph](https://github.com/langchain-ai/langgraph) | `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5` | `libs/checkpoint-conformance` 把存储合同抽成独立可复用 conformance suite，覆盖 put/get/list/delete、namespace、metadata 与增量更新 | 借鉴“authority store 之外必须有独立 contract scanner/test suite”；本轮据此增加 `CodingAgent.LlmTokenLedgerAudit`，但不声称其 wire format 或 checkpoint semantics 与 LangGraph 兼容。 |

落地结果是独立、只读、SQL `SNAPSHOT` 的 token ledger reconciliation 工具，而不是再增加一个 Worker 内部计数器。它对 RunAttempt/operation/dispatch 的 authorization、sequence、winner、accounting version、Held/Settled arithmetic、reserved/consumed aggregate、orphan/duplicate 与 quiescent 条件做 bounded scan；输出 canonical JSON、dataset SHA-256 和 hashed issue examples，并使用独立 exit code 区分 reconciliation、source/snapshot、row limit、evidence publication 与 privileged identity。

OpenHands/SWE-agent 的 usage/cost 表示方式不能证明 provider 调用已和 durable settlement 在同一 authority boundary 中提交；LangGraph checkpoint conformance 也不能替代外部 provider side-effect reconciliation。本项目因此继续坚持：SQL ledger 是 authority；telemetry/UI/provider dashboard 只是旁证；Event Archive 不包含 token ledger；unknown/missing usage 不回填为 `0`；auditor 不自动退款或 repair。

本轮本地克隆与 repository tests 只证明可复核实现合同，不证明真实 SQL Server/Azure SQL dialect、read replica、provider、Kubernetes multi-replica、failover、backup/restore 或 soak。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-27 HTTP correlation trust-boundary 增量复核

本轮对照本地固定快照时先纠正旧审计结论：命令 capability/authorization、Job 创建/取消/审批幂等已在当前仓库实现，因此没有重复增加第二套权限或幂等框架。对 OpenHands、SWE-agent 与 LangGraph 固定快照的源码搜索也没有发现可直接移植、同时满足本项目 ASP.NET Core ProblemDetails/health/OTel 合同的 correlation middleware；本轮因此只吸收共同的生产原则——外部 metadata 必须经过边界验证、执行 authority 与 observability metadata 分离、恢复/副作用不能依赖客户端相关键——并在本项目 HTTP 栈中实现可验证合同。

落地结果：`X-Correlation-ID` 仅接受 exactly one 非零 UUID `N`/`D`，统一为 lowercase `N`；缺失、非法、超长、多值全部生成新值且不回显原始 header。canonical 值通过 request-local helper 统一投影到 response header、ProblemDetails 和 health，服务器 `TraceIdentifier` 保持独立。低基数 counter 只允许 `accepted|generated_missing|generated_invalid|generated_multiple`，不含任何 request identity 或原始值。真实 Ingress/WAF/service mesh 与 OTLP backend 仍需现场验证，因此成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百三十六轮：Inbound HTTP transport resource boundary（2026-08-27，星期四）

本轮继续只看官方文档和官方 GitHub 仓库。ASP.NET Core/Kestrel 提供 request-header timeout、minimum request-body data rate、keep-alive、physical/upgraded connection 和 HTTP/2 stream limits，并通过 `Microsoft.AspNetCore.Server.Kestrel` meter 暴露连接拒绝等运行指标。ingress-nginx 和 Dify 的 NGINX 配置说明同类 Agent/LLM 平台必须在 edge 显式治理 body、timeout、buffering 和 connection reuse；但 Dify 面向通用平台的宽松上传与 timeout 数值不适合本项目高权限控制面，不能照抄。

本项目据此把原先单一 request-body ceiling 扩展为八项冻结合同：

1. 128 KiB encoded payload ceiling；Kestrel/IIS/HTTP.sys、multipart 与应用计数器同值；
2. 完整 headers 15 秒 deadline，slowloris partial headers 由真实 socket test 验证会被终止；
3. request body 在 10 秒 grace 后至少 1 KiB/s；Kestrel 408 被映射为脱敏 canonical ProblemDetails，而不是落入全局异常处理器变成 500；
4. Kestrel keep-alive 75 秒，要求 edge upstream idle timeout 更短，减少 stale pooled connection；
5. 每进程/Pod最多 256 physical connections；达到 ceiling 时第二连接被拒绝，释放第一连接后服务可恢复；
6. 应用无 WebSocket/upgrade surface，upgraded connection ceiling 固定为 0；
7. 每 HTTP/2 connection 最多 32 concurrent streams；connection/stream ceiling 都不是集群级配额；
8. `Content-Length`、chunked/no-length、unsupported encoding 与普通 disconnect 保持不同语义，明确区分 `408/413/415`；
9. 应用 metric reason 扩展为 `request-body-rate-timeout`，并显式订阅/验证 `kestrel.rejected_connections`；
10. Kubernetes shared ConfigMap、repository validator、target acceptance 和 mutation tests 锁定全部八项，拒绝 role/workload shadow；即使重算 reviewed digest，语义漂移仍失败。

与同类项目的关键差异不是“把 timeout 调得更大”，而是建立端到端一致合同：edge 必须配置兼容或更严格的 client-header deadline、body timeout/minimum upload behavior、body limit、upstream connection ceiling、HTTP/2 stream ceiling和 idle reuse；应用则保留严格、低基数、可观测的失败语义。容量扩展通过经验收的副本数、入口排队/公平性和依赖预算完成，不通过无限连接或禁用慢请求防护完成。

仓库真实 Kestrel socket tests 已覆盖 partial headers、minimum-rate 408、connection rejection、释放后恢复和 `kestrel.rejected_connections` export。仍未宣称完成的现场证据包括：真实 HTTP/2 stream saturation、Ingress/WAF/LB、slow-upload 网络特征、连接洪水、多副本总连接、stale upstream reuse、node disk pressure/Pod eviction 与 rolling mixed-version。成熟度保持 `repository/local contract passed; live production acceptance pending`。

官方参考：

- [ASP.NET Core Kestrel options](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/options?view=aspnetcore-10.0)
- [ASP.NET Core Kestrel security considerations](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/security-considerations?view=aspnetcore-10.0)
- [ASP.NET Core built-in metrics](https://learn.microsoft.com/en-us/aspnet/core/log-mon/metrics/metrics?view=aspnetcore-10.0)
- [Kestrel `KestrelServerLimits` source](https://github.com/dotnet/aspnetcore/blob/main/src/Servers/Kestrel/Core/src/KestrelServerLimits.cs)
- [ingress-nginx configuration](https://kubernetes.github.io/ingress-nginx/user-guide/nginx-configuration/configmap/)
- [Dify official Docker NGINX configuration](https://github.com/langgenius/dify/tree/main/docker/nginx)

## 第一百三十七轮：HTTP control-plane namespace 与 browser isolation（2026-08-27，星期四）

本轮继续复核官方 GitHub 源码。OpenHands 的前端将 UI route 明确登记在 React Router route tree 中，开发态通过 Vite 的同源代理连接后端；这说明同源控制台仍必须把“客户端页面路由”和“后端 API namespace”当作两类不同资源，而不能让任意未知 API 被 HTML fallback 吞掉。SWE-agent 仍把单命令 timeout、总执行 timeout、连续 timeout 上限、单实例与总成本预算分开；LangGraph 的 checkpoint conformance 则继续验证 namespace isolation、metadata preservation、incremental/pending writes 等持久化合同。后两者再次支持本项目已有的分层 deadline/budget 与 durable replay 方向，本轮不复制其具体宽松默认值，也不修改冻结 Replay tuple。

本项目发现并修复了控制面保留 namespace 的同类语义风险：代码审查先确认未知 `/api/**` 可能落入 SPA fallback，真实 Kestrel/curl 与浏览器 smoke 随后又发现未知 `/health/**` 同样可能返回 `200 index.html`。这会让客户端、探针、缓存、WAF 和告警把不存在的控制面端点误判为成功。现在的合同为：

1. `/api` 与 `/api/{**path}` 的未知端点在全局 rate limit、operator authentication 与 API Key authentication 之后返回 canonical `404 application/problem+json`，title 固定为 `API endpoint not found`，并携带 canonical correlation ID；framework-owned trace ID 保持独立且不能被客户端 header 覆盖；
2. 未知 `/health/{**path}` 返回 title 为 `Health endpoint not found` 的 canonical 404；只有非 `/api`、非 `/health` 的客户端页面路由才回退到 `index.html`，保持同源控制台可用；
3. `/api` 与 `/health` 的成功和失败响应统一 `Cache-Control: no-store, no-cache`、`Pragma: no-cache`、`Expires: 0`；
4. 全部响应统一设置严格 CSP、`nosniff`、frame deny、no-referrer、Permissions Policy、COOP/CORP 与 cross-domain policy；当前前端不使用 inline script/style 或外部 CDN，所有 API 与事件流都使用同源 authenticated `fetch`，SSE 由 `ReadableStream` 解析；
5. Kestrel 禁止发送 `Server`；但 edge/proxy 仍可能自行添加，必须在真实外部链路检查；
6. edge 不得删除/弱化安全头或叠加冲突 CSP；不能通过 `'unsafe-inline'`、`'unsafe-eval'` 或宽泛外域来掩盖部署配置错误。

新增 integration contract 覆盖 `/api`、未知 API 与未知 health namespace（含扩展名路径）、canonical ProblemDetails/correlation ID、认证仍生效、SPA fallback、API/health no-store/no-cache、全部安全头，以及真实 loopback Kestrel 不暴露 `Server`。这些测试证明 repository/local HTTP 语义，没有证明真实浏览器、Ingress、CDN/WAF、service mesh、企业代理或目标 Kubernetes 的最终行为。成熟度保持 `repository/local contract passed; live production acceptance pending`。

本轮复核快照：OpenHands `origin/main` = `89dc8bd4467bad0dab4096b36d9f219bcca5d583`；SWE-agent `origin/main` = `3ea751c087f32b16e039a2233dd6eefecef325d5`；LangGraph `origin/main` = `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`。OpenHands 快照来自当前远端主线；SWE-agent 与 LangGraph 在复核时未发生主线漂移。

参考：

- [OpenHands frontend routes](https://github.com/All-Hands-AI/OpenHands/blob/main/src/routes.ts)
- [OpenHands Vite configuration](https://github.com/All-Hands-AI/OpenHands/blob/main/vite.config.ts)
- [SWE-agent timeout and budget configuration](https://github.com/SWE-agent/SWE-agent/blob/main/sweagent/tools/tools.py)
- [LangGraph checkpoint conformance](https://github.com/langchain-ai/langgraph/tree/main/libs/checkpoint-conformance)
- [ASP.NET Core security considerations](https://learn.microsoft.com/en-us/aspnet/core/security/)

Replay tuple 保持不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百三十八轮：Memory-only browser credential 与 authenticated fetch-SSE（2026-08-27，星期四）

本轮继续对照 OpenHands、SWE-agent 与 LangGraph 主线。OpenHands 把后端认证 header 集中到 `buildAuthHeaders()`，Cloud API Key 使用 Bearer；其 backend storage 也展示了常见 Web 控制台会把 backend 对象写入 `localStorage` 的便利方案。本项目只采用“集中构造认证 header”的原则，明确不复制 API Key 持久化：生产 operator Key 仅存在当前页面内存，刷新后必须重新认证。OpenHands 的 active backend selection 使用 tab-scoped `sessionStorage` 并带 localStorage fallback；本项目更窄，只在 sessionStorage 保存非敏感 Conversation/Job ID，不保存完整结果或 credential，也不提供 localStorage fallback。

SWE-agent 当前仍区分单命令 timeout、安装 timeout、总执行 timeout和连续 timeout 上限；LangGraph checkpoint conformance 继续覆盖 checkpoint namespace、metadata 和 pending writes。这些实现再次支持本项目“浏览器连接不是 durable authority、后台 Job 与 UI transport 生命周期分离、恢复必须依赖服务端持久状态与 event cursor”的方向。

本轮落地：

1. 控制台新增 production Bearer credential 输入、连接和清除状态。输入值通过 32–4096 UTF-8 byte、空白、逗号与控制字符检查，验证请求发出后输入框立即清空；Key 不进入 localStorage、sessionStorage、URL、Job、Conversation、结果或日志。
2. 所有 API 请求集中经过 same-origin `apiFetch()`；它附加 Bearer header、`credentials: same-origin` 和 `cache: no-store`。原生 `EventSource` 被 authenticated `fetch()` + `ReadableStream` + `TextDecoder` 取代，使 SSE 能使用同一认证边界而不把 token 放入 query string。
3. 引入 credential generation 与 response `WeakMap` binding。只有当前 generation 的 `401` 可以清除凭据；旧模型目录/Job 请求的迟到失败不能破坏后来建立的新认证状态。
4. 凭据失效或主动清除立即 abort 浏览器 SSE，但不取消后台 Job。新 Key 验证后从 `lastEventSequence` 恢复；cancel `401` 明确提示后台 Job 未取消。终态查询的瞬时网络/服务错误继续重试，不把后台执行误判为失败。
5. SSE parser 校验 `text/event-stream`，支持 CRLF/LF/CR，限制单事件和残留 buffer 为 1 MiB，并在 parser 失败时 cancel reader。带合法正整数 ID 的损坏 JSON 推进 cursor 后跳过，避免 poison event 永久重放；无合法 ID 时 fail closed。重连保持 500 ms–10 s 指数退避，并加入 0.8–1.2 jitter。
6. 新增 browser control-plane static contracts，锁定 memory-only、same-origin Bearer、authenticated SSE、stale-401 generation、后台 Job preservation、Content-Type、parser ceiling、poison event 与 jitter。定向 Browser/HTTP hardening integration 为 `14 passed / 0 failed / 0 skipped`，Release build 为 `0 warnings / 0 errors`，`node --check` 通过。
7. 真实 Kestrel + Chromium smoke 验证首次加载要求 Key、连接后输入框清空、清除后恢复 `API KEY REQUIRED`、刷新不恢复 Key、localStorage 为空、浏览器 console/page error 为空。该 smoke 没有创建 Job，因此不把它解释为真实长连接、多副本、断线恢复或 edge 验收。
8. 部署与运行手册新增 Authorization header、禁用 buffering/transform、cursor、jitter、credential rotation、终态重试和事故处置合同。真实企业 IdP、API Key 签发/轮换/吊销、CDN/WAF/企业代理、HTTP/2、多副本、Pod eviction 和长期连接容量仍未验收。

本轮复核快照：OpenHands `origin/main` = `b50c60c6728e2ce123ccb6e125bee3eb88ac87d1`；SWE-agent `origin/main` = `3ea751c087f32b16e039a2233dd6eefecef325d5`；LangGraph `origin/main` = `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`。

参考：

- [OpenHands centralized auth headers](https://github.com/OpenHands/OpenHands/blob/main/src/api/backend-registry/auth.ts)
- [OpenHands backend storage](https://github.com/OpenHands/OpenHands/blob/main/src/api/backend-registry/storage.ts)
- [SWE-agent timeout controls](https://github.com/SWE-agent/SWE-agent/blob/main/sweagent/tools/tools.py)
- [LangGraph checkpoint conformance](https://github.com/langchain-ai/langgraph/tree/main/libs/checkpoint-conformance)

成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百三十九轮：Replica-wide SSE admission budget（2026-08-27，星期四）

本轮继续复核 OpenHands、SWE-agent 与 LangGraph。OpenHands 的 WebSocket 测试覆盖指数退避，并明确验证 reconnect replay 不能重复执行非幂等 UI side effect；LangGraph SDK 的 reconnect/streaming tests 通过 `since=<cursor>` 恢复，并在 fake server 中直接统计当前与峰值 open event streams。它们证明 replay、去重和连接生命周期必须测试，但都不意味着应用可以让每个认证主体无限占用长连接。ASP.NET Core named concurrency limiter 提供更窄的 admission primitive：限制当前 permit、拒绝额外请求且不必为长连接建立等待队列。

本项目采用并收紧为以下生产合同：

1. 新增 `AgentJobs:MaxConcurrentEventStreams`（默认 64，范围 1–4096）与 `AgentJobs:EventStreamRetryAfterSeconds`（默认 1，范围 1–60），Production JSON、API role ConfigMap 与 Kubernetes target-acceptance exact configuration 同步锁定。
2. `/api/jobs/{jobId}/events` 使用独立 named policy `job-events` 和 `ConcurrencyLimiter`；`QueueLimit=0`。partition 不使用 API Key，因此 current/next Key、不同租户 Key 或 credential rotation 都共享同一 API 进程预算，普通 API 不占该预算。
3. stream capacity exhaustion 返回 `429`、短 `Retry-After` 和固定 title `Job event stream capacity exhausted`。OnRejected 同时检查 endpoint policy 与 lease 的 `RetryAfter` metadata，确保 global/Operator fixed-window rejection 继续返回原窗口和 `Request rate limit exceeded`，不被误记为 SSE capacity。
4. 新增无动态标签的 `coding_agent.job_events.streams.active` observable gauge 与 `.rejected` counter；不包含 JobId、API Key、cursor、路径、sourceIdentity、Prompt 或异常。Controller 只在真正进入 stream 后增加 active，并在断开、取消、终态或异常路径的 `finally` 中释放。
5. 真实 `WebApplicationFactory` 回归使用合法 `Combined + File` 启动合同和受控 durable fake store，不放宽 `Api/Worker => SqlServer`。测试证明不同 Key 共享一个 permit、普通 GET 不占 permit、拒绝响应与 telemetry 正确、连接释放后可再进入，以及 global 3600 秒窗口不会被 SSE 1 秒重试值覆盖。
6. 本轮定向验证通过：format；Release build `0 warnings / 0 errors`；相关 Integration `45 passed / 0 failed / 0 skipped`；Kubernetes production validator；Kubernetes contract `360 passed`；target-acceptance contract `83 ran / 5 skipped / 0 failed`。随后全量本地门禁通过：Unit `2078 passed / 4 skipped / 0 failed`，Integration `1278 passed / 403 skipped / 0 failed`，Python `1218 ran / 30 skipped / 0 failed`，browser SSE contract `5 passed / 0 failed`，repository text hygiene `808 files`，replay、cleanup rollback、submission admission、release pushed-digest、Azure verifier、actionlint `1.7.12`、zizmor `1.29.0` 与 ShellCheck `0.11.0` 合同全部通过。跳过项不冒充通过；这些仍是 repository/local 合同，不是生产 Ingress、HTTP/2、多副本、真实 SQL/Docker/Linux/Kubernetes API server、Azure/OIDC、Sigstore 或 GHCR soak 证据。
7. 该 limiter 是 per-replica，不是 distributed semaphore。集群理论预算约为 `API replicas × MaxConcurrentEventStreams`；负载不均、HTTP/2 multiplexing、Kestrel connection limit、edge reconnect storm、Pod drain 和 SQL 空轮询可能先于 nominal limit 饱和。不得通过轮换 Key、打开等待队列、无限 timeout 或未压测的 HPA 扩容绕过现场容量验收。

本轮复核快照：OpenHands `origin/main` = `b50c60c6728e2ce123ccb6e125bee3eb88ac87d1`；SWE-agent `origin/main` = `3ea751c087f32b16e039a2233dd6eefecef325d5`；LangGraph `origin/main` = `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`。

参考：

- [OpenHands WebSocket reconnect/backoff tests](https://github.com/OpenHands/OpenHands/blob/main/__tests__/hooks/use-websocket.test.ts)
- [OpenHands reconnect replay side-effect tests](https://github.com/OpenHands/OpenHands/blob/main/__tests__/contexts/conversation-websocket-context.test.tsx)
- [LangGraph reconnect integration tests](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/tests/integration/test_reconnect.py)
- [LangGraph streaming fake server open-stream accounting](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/tests/streaming/_fake_server.py)
- [ASP.NET Core rate limiting middleware](https://learn.microsoft.com/en-us/aspnet/core/performance/rate-limit)

成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百四十轮：SSE drain lifecycle 与 reconnect storm containment（2026-08-27，星期四）

本轮继续沿用 OpenHands WebSocket backoff/side-effect replay 与 LangGraph cursor reconnect/open-stream accounting 的设计证据，并补齐此前 admission-only 方案没有封闭的生命周期边界：长连接必须在副本停机时可主动排空，权威 Job 已消失时不能永久轮询，客户端必须尊重服务端过载/停机节奏而不能形成同相重连风暴。

本项目采用并收紧为以下生产合同：

1. `/api/jobs/{jobId}/events` 将 request abort 与 `IHostApplicationLifetime.ApplicationStopping` 联合为唯一 stream token；durable event page、Job snapshot、response write/flush 与 300ms poll delay 全部使用该 token。SIGTERM 后不再等待 heartbeat 周期或下一次 SQL poll 才发现停机。
2. ApplicationStopping 到达且响应尚未开始时，best-effort 返回 `503`、configured `Retry-After`、`urn:coding-agent:problem:event-stream-stopping`、title `Agent event stream service is stopping`、code `event_stream_stopping` 与 `retryable=true`。客户端若在 `HasStarted` 检查后并发断开，预期的 cancellation、`IOException` 或 disposed response stream 被收敛，不制造 drain 期间的未处理请求噪声；其他异常仍 fail loud。
3. 已开始的 SSE 不尝试在 event-stream 中混入 JSON ProblemDetails，而是直接结束连接；浏览器从最后通过 ID/payload/job identity 校验的 cursor 恢复。已准入 Job 若从权威存储消失，空 event page 后只做一次 snapshot read 即以 `job_missing` 关闭，不继续 heartbeat 或无限 poll。
4. 新增 `coding_agent.job_events.streams.closed{outcome}` counter，outcome 固定为 `application_stopping|client_cancelled|error|job_missing|terminal`。标签不包含 JobId、API Key、cursor、路径、sourceIdentity、Prompt 或异常；active permit 和 close telemetry 都在统一 `finally` 收敛。
5. 浏览器 `Retry-After` 只接受 canonical 正整数 delta-seconds `1..3600`。有效值是不可提前的 server floor，floor 后只增加 1–30 秒正向 jitter；无 server floor 的普通网络重连保留 0.8–1.2 jitter。SSE 或恢复 GET 返回 `404` 时清除 tab-local active Job 并停止无限恢复，不把 transport 当作 durable authority。
6. Kubernetes API Deployment 当前使用 `preStop sleep 15` 与 `terminationGracePeriodSeconds=120`：endpoint removal/preStop 先发生，hook 完成后 SIGTERM 触发 ApplicationStopping 并主动关闭 SSE。该时序会消耗 termination grace，仍必须在真实 Ingress/LB/Kubernetes rollout 中验证 endpoint propagation、header 保留、跨 Pod cursor 恢复和 reconnect storm；direct-controller/TestServer 结果不能冒充现场验收。
7. 本轮定向验证通过：Node browser SSE contract `8 passed / 0 failed`；format；Release build `0 warnings / 0 errors`；SSE lifecycle/concurrency/paging/browser Integration `17 passed / 0 failed / 0 skipped`。随后全量本地门禁串行通过：Unit `2078 passed / 4 skipped / 0 failed`；Integration `1282 passed / 403 skipped / 0 failed`；Python `1218 ran / 30 skipped / 0 failed`；repository text hygiene `809 files`；replay、cleanup rollback、submission admission、release pushed-digest、Azure verifier、Kubernetes production/schema/render/security artifact、actionlint `1.7.12`、zizmor `1.29.0` 与 ShellCheck `0.11.0` 合同全部通过。skip、Windows/static、direct-controller 与 synthetic 结果不冒充真实 SQL/Docker/Linux/Kubernetes API server/Ingress/LB/Azure/OIDC/Sigstore/GHCR 或长期 soak 证据。

本轮复核快照继续固定：OpenHands `origin/main` = `b50c60c6728e2ce123ccb6e125bee3eb88ac87d1`；SWE-agent `origin/main` = `3ea751c087f32b16e039a2233dd6eefecef325d5`；LangGraph `origin/main` = `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`。

参考：

- [OpenHands WebSocket reconnect/backoff tests](https://github.com/OpenHands/OpenHands/blob/main/__tests__/hooks/use-websocket.test.ts)
- [OpenHands reconnect replay side-effect tests](https://github.com/OpenHands/OpenHands/blob/main/__tests__/contexts/conversation-websocket-context.test.tsx)
- [LangGraph reconnect integration tests](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/tests/integration/test_reconnect.py)
- [LangGraph streaming fake server open-stream accounting](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/tests/streaming/_fake_server.py)
- [ASP.NET Core host lifetime](https://learn.microsoft.com/en-us/dotnet/core/extensions/generic-host)

成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百四十一轮：Browser SSE connect/inactivity watchdog 与半开连接恢复（2026-08-27，星期四）

本轮继续使用固定 GitHub 快照复核 OpenHands 的 WebSocket handshake watchdog、指数退避与 stale socket fencing，并将此前只覆盖 admission、drain 和服务端 `Retry-After` 的 SSE 生命周期补齐到浏览器半开连接探测。目标不是让浏览器成为 Job authority，而是在 DNS/TLS/edge blackhole、headers 后无字节、代理吞 heartbeat 或连接没有 close/error 的情况下，有界释放旧 transport 并从 durable cursor 恢复。

本项目采用并收紧为以下生产合同：

1. 新增可独立测试的 `createEventStreamWatchdog()`：timeout 必须是安全整数 `1..120000 ms`，callback/scheduler/canceller 必须为函数；每次 `arm()` 先取消旧 timer，并以 generation fencing 忽略已经取消但迟到执行的 stale callback，`disarm()` 同时失效当前 generation。该 utility 不接受无限或隐式 coercion 的时间值。
2. 每轮 authenticated SSE fetch 在响应头到达前启用固定 15 秒 connect watchdog；收到 headers 后立即解除 connect timer 并切换为 30 秒 inactivity watchdog。非 `2xx` response body 读取同样受 headers 后的有界 timeout 保护，避免错误响应体永久挂起。
3. SSE reader 每收到任意非空 byte chunk 就重新 arm inactivity timer；heartbeat/comment 因此与业务 progress 一样证明 transport 仍有字节活动。只发送 partial bytes 的异常链路仍受 1 MiB event/buffer ceiling 约束，watchdog 不替代 parser safety contract。
4. watchdog timeout 只 abort 当前 `fetch()`，不会调用 cancel API，也不会把 transport failure 写成 durable terminal state。客户端继续使用最后通过 event ID、payload sequence 与 Job identity 校验的 cursor，沿用 500 ms–10 s 指数退避、普通 0.8–1.2 jitter 和服务端 `Retry-After` floor 后正向 jitter；generation 变化或人工 abort 立即退出，不显示 timeout 错误或启动旧连接的重连。
5. connect/inactivity watchdog 与上一轮 admission/drain 共同形成长连接闭环：准入限制同时在线数量，connect timeout 限制未完成握手，inactivity timeout 探测半开流，ApplicationStopping 排空已准入流，`404`/`job_missing` 停止不存在 Job 的永久恢复。transport 始终不是 durable authority。
6. 现场边界保持严格：浏览器后台 tab 可能节流 `setTimeout`，实际触发可以晚于 15/30 秒；真实 DNS/TLS、企业代理、Ingress/LB buffering、headers 后半开、heartbeat 丢失、多副本 cursor 恢复和 reconnect storm 仍需前台/后台真实浏览器验收。不得把静态字符串测试、Node fake scheduler 或 TestServer 冒充完整 edge acceptance。
7. 首次全量 Unit 门禁在高调度负载下暴露一个既有测试毛刺：`ThrowingProviderCancellationCallback_DoesNotCauseRetryOrLeaseCorruption` 的 150 ms soft timeout 与 250 ms grace 偶发先进入 hard-deadline 分类。该测试目标是 cancellation callback failure 而非 hard-deadline，因此将 grace 明确扩大到 5 秒并写入意图注释；正常路径仍约 190 ms，重建后全量稳定通过，没有修改生产 timeout 或削弱 hard-deadline 合同。
8. 本轮独立验证通过：JavaScript syntax；Node browser SSE contract `10 passed / 0 failed`；format；Release build `0 warnings / 0 errors`；SSE lifecycle/concurrency/paging/browser 定向 Integration `17 passed / 0 failed / 0 skipped`；Unit `2078 passed / 4 skipped / 0 failed`；Integration `1282 passed / 403 skipped / 0 failed`；Python `1218 ran / 30 skipped / 0 failed`；repository text hygiene `809 files`；NuGet direct/transitive vulnerability audit 无发现；replay、cleanup rollback、submission admission、release pushed-digest、Azure verifier runtime、Kubernetes v1.36 production/schema/render/security artifact、actionlint `1.7.12`、zizmor `1.29.0` 与 ShellCheck `0.11.0` 合同通过。Kubernetes evidence attempt 为 `watchdog-20260827-39689c9509db4fee936177d3f53af262`、`state=passed`、`files=7`。skip、Windows/static、fake timer、direct-controller 与 synthetic 证据不冒充真实 SQL/Docker/Linux/Kubernetes API server/Ingress/LB/Azure/OIDC/Sigstore/GHCR 或长期 soak。

本轮复核快照继续固定：OpenHands `origin/main` = `b50c60c6728e2ce123ccb6e125bee3eb88ac87d1`；SWE-agent `origin/main` = `3ea751c087f32b16e039a2233dd6eefecef325d5`；LangGraph `origin/main` = `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`。

参考：

- [OpenHands WebSocket handshake watchdog 与 reconnect backoff tests](https://github.com/OpenHands/OpenHands/blob/main/__tests__/hooks/use-websocket.test.ts)
- [OpenHands reconnect replay side-effect tests](https://github.com/OpenHands/OpenHands/blob/main/__tests__/contexts/conversation-websocket-context.test.tsx)
- [LangGraph reconnect integration tests](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/tests/integration/test_reconnect.py)
- [LangGraph streaming fake server open-stream accounting](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/tests/streaming/_fake_server.py)

成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百四十二轮：可取消 SSE reconnect wait 与 stale generation 回收（2026-08-27，星期四）

本轮继续复核 OpenHands WebSocket reconnect tests 与 LangGraph cursor reconnect/stream accounting。两者共同强调：连接退避必须可以被新 lifecycle 接管，已经失效的 socket/timer callback 不能重放连接或业务副作用，恢复位置来自权威 cursor 而不是旧 transport 的局部状态。本项目上一轮已具备 connect/inactivity watchdog、cursor fencing 与服务端 `Retry-After` floor，但重连 delay 仍是不可取消的裸 `setTimeout` Promise；当服务端返回 `Retry-After: 3600` 且叠加最大 30 秒正向 jitter 时，凭据轮换、任务切换或 Job 已终态后，旧 generation 最长仍可能保留 60.5 分钟的 timer 和闭包。

本轮采用并收紧为以下生产合同：

1. 通用 generation timer utility 新增 `createEventStreamReconnectTimer()`，复用安全整数、最大值、arm/disarm 和 stale callback fencing。重连等待上限严格等于 `3600 * 1000 + 30000 = 3630000 ms`；超过上限、非正整数或非法 callback/scheduler/canceller 均 fail closed。
2. 浏览器全局只允许一个 active reconnect wait。创建新 wait 前取消旧 wait；取消路径先清除全局 identity，再 disarm timer，并以本地 `settled` fence 保证 timeout、人工 stop 和迟到 callback 最多 resolve 一次。
3. `stopJobEvents()` 继续先推进 event-stream generation，并同时 abort 当前 fetch 与取消 reconnect wait。凭据清除/轮换、Job terminal、任务切换和页面卸载因此可以立即让旧 await 返回 false；取消的是浏览器 transport wait，不是 durable Job，也不会调用 cancel API。
4. timer callback 只有在自身 wait identity 和 generation 仍有效时才能返回“继续重连”；await 之后再次校验 generation，确保 timer 到点与 stop 紧邻发生时，旧 continuation 也不能创建新 fetch、显示旧错误或触发非幂等副作用。
5. 该取消能力不削弱服务端拥塞信号。没有 lifecycle interrupt 时，canonical `Retry-After` 仍是不可提前的 floor，最大值仍完整等待 3600 秒并只增加最多 30 秒正向 jitter；本地 500 ms–10 s 指数 backoff 不能覆盖或缩短服务端 floor。
6. Node fake-scheduler contract 新增最大 3630000 ms、人工取消、stale callback、同步 scheduler 和单次触发覆盖；静态 Integration 锁定单活动 wait 清理、generation-bound resolve、post-await fence，并禁止退回不可取消的裸 Promise timeout。fake timer 与静态字符串只证明仓库合同，不能冒充真实前后台浏览器 timer throttling、Ingress reconnect storm、多副本 cursor 或长期 soak。
7. 初次完整 Integration 暴露三个 `ObservabilityTests` 偶发失败：进程级 `AgentDiagnostics` instruments、`MeterListener` 与 OpenTelemetry provider 会被其他并行测试安装的 hostile listener 干扰，使无关的 `Add()`/`ForceFlush()` 偶发失败。本轮新增禁用并行的 `ProcessTelemetryCollection`，并将 `ObservabilityTests` 纳入该 collection；这只收紧测试调度，不改变生产 telemetry 行为。Observability 定向复跑 `74 passed / 0 failed`，完整 Integration 最终复跑 `1282 passed / 403 skipped / 0 failed`。
8. 本轮串行完整门禁最终通过：JavaScript syntax；Node browser SSE contract `13 passed / 0 failed`；format；Release build `0 warnings / 0 errors`；SSE lifecycle/concurrency/paging/browser 定向 Integration `17 passed / 0 failed / 0 skipped`；Unit `2078 passed / 4 skipped / 0 failed`；Integration `1282 passed / 403 skipped / 0 failed`；Python `1218 ran / 30 skipped / 0 failed`；repository text hygiene `810 files`；NuGet direct/transitive vulnerability audit 无发现。Replay contract、cleanup rollback、submission admission control、release pushed-digest production gate、protected Azure verifier runtime 与 GitHub attestation CLI validators 均通过；`actionlint 1.7.12`、`zizmor 1.29.0`、`ShellCheck 0.11.0` 均通过。
9. Kubernetes Windows production/schema/render/security artifact Gate 通过，独立 attempt 为 `reconnect-wait-20260827-8db1905e57704fb8882179053b6da171`，`state=passed`、`files=7`、Kubernetes `1.36.0`。该 artifact 只证明本地 Windows schema/render/security 合同，不冒充真实 Kubernetes API、Ingress/LB、多节点、云身份或长期 soak。NuGet 审计证据写入 `artifacts/reconnect-wait-nuget-vulnerability-audit.json`。

本轮复核快照继续固定：OpenHands `origin/main` = `b50c60c6728e2ce123ccb6e125bee3eb88ac87d1`；SWE-agent `origin/main` = `3ea751c087f32b16e039a2233dd6eefecef325d5`；LangGraph `origin/main` = `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`。

参考：

- [OpenHands WebSocket handshake watchdog 与 reconnect backoff tests](https://github.com/OpenHands/OpenHands/blob/main/__tests__/hooks/use-websocket.test.ts)
- [OpenHands reconnect replay side-effect tests](https://github.com/OpenHands/OpenHands/blob/main/__tests__/contexts/conversation-websocket-context.test.tsx)
- [LangGraph reconnect integration tests](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/tests/integration/test_reconnect.py)
- [LangGraph streaming fake server open-stream accounting](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/tests/streaming/_fake_server.py)

成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百四十三轮：SSE 永久失败分类与完整 frame 退避资格（2026-08-27，星期四）

本轮继续在固定快照上复核 OpenHands 与 LangGraph 的实时连接恢复实现。OpenHands 的 `use-websocket` tests 覆盖 handshake watchdog、stale socket fencing 和 capped exponential reconnect，但其连接在 `onopen` 时即重置退避；LangGraph async HTTP client 先对非成功响应 `raise_for_status()`，streaming controller 以单调 `since` cursor、重放去重和指数退避恢复。两者共同确认“传输建立”和“应用层已取得可重放进度”不是同一件事。本项目因此没有照搬 `open/200` 即重置，而是把退避资格收紧到至少处理一个完整、非空 SSE frame。

本轮生产合同与实现结果：

1. `classifyEventStreamFailure()` 采用封闭分类：网络失败可重试；`401` 进入重新认证；`404/410` 判定 Job missing；只有 `408/425/429/500/502/503/504` 默认重试。服务端布尔 `retryable:false` 可以进一步收紧，`retryable:true` 不能把永久状态扩展为可重试；非法 classifier 输入 fail closed。
2. ProblemDetails `retryable` 只接受布尔值。服务端显式提供非布尔值时设置 `invalidRetryableHint` 并按协议错误暂停，不能把 schema 漂移解释为临时网络错误。
3. SSE Content-Type 使用 exact media-type equality，只接受 `text/event-stream`（允许参数），拒绝 `text/event-streamx`、组合值和前缀伪装。UTF-8 decoder 使用 fatal 模式；增量 framing 正确保留跨网络 chunk 的尾部 `\r`，EOF 时丢弃未以空行完成的残余 frame，避免 split CRLF 被误判为空行或把截断事件提交给业务层。
4. 无 body、错误 MIME、非法 UTF-8、超 1 MiB、无合法 ID 的损坏事件以及其他本地协议错误都会暂停自动重连。暂停路径执行 generation fence 并 abort 当前 stream，但不取消 durable Job；UI 保留 active Job，显示“不可重试错误已暂停”，待 operator 修复后从最后确认 cursor 恢复。
5. 本地 backoff 只有在处理至少一个完整非空 frame 后才重置为 500 ms。HTTP `200` 后零完整 frame EOF 持续按 `500ms -> 1s -> 2s -> 4s -> 8s -> 10s` 增长；`Retry-After` 仍是不可提前的 floor，generation-bound 可取消 reconnect wait 与 stale callback fencing 保持不变。
6. 定向验证通过：JavaScript syntax；Node browser SSE contract `20 passed / 0 failed`；`BrowserControlPlaneSecurityTests` `6 passed / 0 failed / 0 skipped`；SSE/browser expanded Integration `17 passed / 0 failed / 0 skipped`；`dotnet format --verify-no-changes` 通过。
7. 串行完整门禁通过：repository hygiene `810 files`；locked restore；NuGet direct/transitive audit 无发现；Release build `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped / 0 failed`；Integration `1282 passed / 403 skipped / 0 failed`；Python `1218 ran / 30 skipped / 0 failed`；Replay、cleanup rollback、submission admission、release pushed-digest、protected Azure verifier runtime 与 GitHub attestation CLI validators 全部通过。`actionlint 1.7.12`、`zizmor 1.29.0` 与 `ShellCheck 0.11.0` 均通过。
8. Kubernetes Windows production/schema/render/security artifact Gate attempt 为 `sse-failure-classification-20260827-dd78a7217f7349f6aab43b38212025ca`，`state=passed`、`files=7`、Kubernetes `1.36.0`。它只证明本地 Windows schema/render/security 合同，不证明真实 Kubernetes API、Ingress/LB、多节点、云身份或长期 soak。NuGet 审计证据为 `artifacts/sse-failure-classification-nuget-vulnerability-audit.json`，其余本轮日志以 `artifacts/sse-failure-classification-*.log` 保存。

本轮复核快照继续固定：OpenHands `origin/main` = `b50c60c6728e2ce123ccb6e125bee3eb88ac87d1`；SWE-agent `origin/main` = `3ea751c087f32b16e039a2233dd6eefecef325d5`；LangGraph `origin/main` = `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`。

参考：

- [OpenHands WebSocket handshake watchdog 与 reconnect backoff tests](https://github.com/OpenHands/OpenHands/blob/main/__tests__/hooks/use-websocket.test.ts)
- [LangGraph async streaming HTTP status handling](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/langgraph_sdk/_async/http.py)
- [LangGraph shared stream replay tests](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/tests/streaming/test_shared_stream.py)
- [LangGraph streaming lifecycle watcher tests](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/tests/streaming/test_lifecycle_watcher.py)

成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百四十四轮：SSE canonical 双来源游标与冲突 fail-closed（2026-08-27，星期四）

本轮继续使用固定 GitHub 快照复核实时 stream 的恢复语义。OpenHands 的 WebSocket tests 把重连、stale connection fencing 与 handshake timeout 分开；LangGraph shared stream/lifecycle tests 则把单调 cursor、重放、订阅生命周期和 transport error 分开处理。这些实现共同支持一个生产原则：恢复位置必须是显式、单调且无歧义的协议状态，不能由框架宽松绑定、代理规范化或客户端隐式优先级决定。本项目不复制其具体传输或默认值，而是针对 SSE 同时存在 browser query cursor 与标准 `Last-Event-ID` 的边界收紧 authority。

本轮实现与合同：

1. `AgentJobsController.Events` 不再接收 typed `[FromQuery] long? after` 作为 authority，而是读取 `Request.Query["after"]` 与 `Request.Headers["Last-Event-ID"]` 的原始多值集合。这样前导零、正号、空白或重复值不会在安全决策前被 model binding 规范化。
2. 每个出现的来源必须 exactly one value；canonical 形式只允许 `0`，或首位 `1..9`、其余全部 ASCII `0..9` 的十进制字符串。长度上限 19，并由 `NumberStyles.None`、InvariantCulture 和 `Int64` parse 共同拒绝溢出。
3. 两来源缺失时从 `0` 开始；单来源合法时采用；两来源同时存在且数值相同才接受。冲突、重复、空值、前导零、`+1`、空白、负数、非 ASCII 数字与溢出统一返回 `400 Invalid event cursor`，错误不回显 hostile 原值。
4. 所有拒绝发生在任何 `jobs.GetAsync()` 或 `GetEventsAsync()` 之前。Integration store counters 固定验证错误路径 `JobReadCount=0`、`EventPageReadCount=0`；合法终态恢复验证完整 event IDs 及真实读取次数。
5. 定向验证通过：`AgentJobEventPagingTests` `22 passed / 0 failed / 0 skipped`；paging/lifecycle/concurrency/browser expanded Integration `34 passed / 0 failed / 0 skipped`；`dotnet format --verify-no-changes` 通过。
6. 串行完整门禁通过：NuGet direct/transitive audit 无发现；Release build `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped / 0 failed`；Integration `1299 passed / 403 skipped / 0 failed`；Python `1218 ran / 30 skipped / 0 failed`；Replay、cleanup rollback、submission admission、release pushed-digest、protected Azure verifier、GitHub attestation CLI、immutable Ubuntu snapshot validators、`actionlint 1.7.12`、`zizmor 1.29.0` 与 `ShellCheck 0.11.0` 全部通过。
7. Kubernetes Windows production/schema/render/security artifact Gate attempt 为 `sse-cursor-resolution-20260827-fb9b67817689460da566f6358e7e57e5`，`state=passed`、`files=7`、Kubernetes `1.36.0`。它只证明 Windows 本地静态合同，不证明真实 Kubernetes API、Ingress/LB、多副本、SQL、云身份或长期 soak。

本轮固定快照：OpenHands `origin/main` = `b50c60c6728e2ce123ccb6e125bee3eb88ac87d1`；SWE-agent `origin/main` = `3ea751c087f32b16e039a2233dd6eefecef325d5`；LangGraph `origin/main` = `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`。

参考：

- [OpenHands WebSocket reconnect tests](https://github.com/OpenHands/OpenHands/blob/main/__tests__/hooks/use-websocket.test.ts)
- [LangGraph async HTTP streaming](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/langgraph_sdk/_async/http.py)
- [LangGraph shared stream tests](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/tests/streaming/test_shared_stream.py)
- [LangGraph lifecycle watcher](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/tests/streaming/test_lifecycle_watcher.py)

成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百四十五轮：SSE cursor 低基数观测与真实 Kestrel 多值合同（2026-08-28，星期五）

本轮继续使用固定 GitHub 快照。OpenHands WebSocket tests 将重连、stale transport 与 timeout 分开断言；LangGraph streaming tests 将 transport 生命周期、shared-stream replay 和 cursor 行为分开验证。这些实现支持两个生产原则：协议 authority 必须独立于观测系统，且 transport 边界必须由真实网络栈测试，不能只依赖框架内对象模拟。本项目据此在上一轮 canonical 双来源解析之上补齐固定 telemetry schema、observer-failure 隔离和 loopback Kestrel HTTP/1.1 多值测试。

本轮实现与合同：

1. 新增 `coding_agent.job_events.cursor.resolutions{outcome}`；allowlist 固定为 `missing`、`after`、`last_event_id`、`matching_both`、`invalid_after`、`invalid_last_event_id`、`conflict`。未知或动态 outcome 返回 false 且不写 metric。
2. 每个 measurement 只有 `outcome` 一个 tag。cursor、Job ID、`after`/`Last-Event-ID` 原值、Authorization、route、correlation ID 和 event payload 均不进入 label，避免敏感数据和 cardinality explosion。
3. Controller 在任何 storage read 前记录确定性解析分类；两个来源都非法时固定先验证 `after`，因此 first failure 为 `invalid_after`。成功分类按缺失、单 query、单 header 和相同双来源区分；telemetry 不参与 sequence 决策。
4. metric listener 抛异常被 `TryRecordJobEventCursorResolution` 隔离。真实 Kestrel 成功测试在 observer callback 故障下仍返回 `200 text/event-stream`、event IDs `4,5`，并保持预期 durable read 次数，证明观测故障不改变 authority 或响应。
5. 新的真实 socket tests 发送重复 `?after=1&after=1` 与两个独立 `Last-Event-ID` header 行；Kestrel 到 ASP.NET Core 的实际多值投影仍被 fail closed，`JobReadCount=0`、`EventPageReadCount=0`。冲突双来源同样在 storage 前 `400`；相同 `3/3` 只推送后续事件。
6. 定向 SSE Integration `33 passed / 0 failed / 0 skipped`；完整串行门禁为 Release `0 warnings / 0 errors`、Unit `2078 passed / 4 skipped`、Integration `1304 passed / 403 skipped`、Python `1218 ran / 30 skipped`、repository hygiene `811 files`，NuGet direct/transitive audit 无发现；生产 validators、actionlint/zizmor 与 ShellCheck 均通过。
7. Kubernetes Windows production/schema/render/security artifact attempt `sse-cursor-telemetry-20260828-f365b0e5ab1847239a39005f055b83d1` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`。它只证明本地静态合同，不证明真实 Kubernetes API、Ingress/LB、HTTP/2、多副本、SQL、OTLP backend、云身份或长期 soak。

固定快照保持：OpenHands `origin/main` = `b50c60c6728e2ce123ccb6e125bee3eb88ac87d1`；SWE-agent `origin/main` = `3ea751c087f32b16e039a2233dd6eefecef325d5`；LangGraph `origin/main` = `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`。

参考：

- [OpenHands WebSocket reconnect tests](https://github.com/OpenHands/OpenHands/blob/main/__tests__/hooks/use-websocket.test.ts)
- [LangGraph async HTTP streaming](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/langgraph_sdk/_async/http.py)
- [LangGraph shared stream tests](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/tests/streaming/test_shared_stream.py)
- [LangGraph lifecycle watcher](https://github.com/langchain-ai/langgraph/blob/main/libs/sdk-py/tests/streaming/test_lifecycle_watcher.py)

成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百四十六轮：SSE response hardening 与 ASP.NET Core 禁缓冲合同（2026-08-28，星期五）

本轮在固定 agent 项目快照之外，增加对 Model Context Protocol C# SDK 固定实现的定点审查：

| GitHub/同类实现 | reviewed commit / 位置 | 可复用生产原则 | 本项目落地与边界 |
|---|---|---|---|
| [Model Context Protocol C# SDK](https://github.com/modelcontextprotocol/csharp-sdk) | [`609499b2988e3f4a4c732552290bc9241fb90db9`](https://github.com/modelcontextprotocol/csharp-sdk/blob/609499b2988e3f4a4c732552290bc9241fb90db9/src/ModelContextProtocol.AspNetCore/StreamableHttpHandler.cs#L647-L655)，`StreamableHttpHandler.cs` 647-655 | ASP.NET Core SSE 不应只写 content type；还应禁止 cache、声明 `Content-Encoding: identity`、关闭 Nginx buffering，并通过 `IHttpResponseBodyFeature.DisableBuffering()` 关闭 host response buffering。 | 成功 SSE 使用 `no-store, no-cache, no-transform`、`identity`、单值 `X-Accel-Buffering: no`、`Vary: Last-Event-ID` 并调用 `DisableBuffering()`；feature 缺失时 fail closed。未照搬 MCP wire protocol，且应用 header 不能替代真实 edge 验收。 |
| [OpenHands](https://github.com/OpenHands/OpenHands) | `b50c60c6728e2ce123ccb6e125bee3eb88ac87d1` | reconnect 测试应区分连接生命周期、stale transport 和客户端恢复，而不是把“设置了 header”视为端到端成功。 | 继续保留真实 Kestrel socket、durable cursor/event sequence 与 telemetry failure isolation；目标多副本 reconnect storm、Ingress/LB 和长期 idle timeout 仍未完成。 |
| [LangGraph](https://github.com/langchain-ai/langgraph) | `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5` | streaming transport、shared replay 与 lifecycle watcher 需要分别验证；恢复 authority 不应依赖单个活动连接。 | 本项目的恢复 authority 仍是 durable event archive 与 canonical cursor，而不是 response buffer 或 replica memory；尚未声称与 LangGraph stream protocol 兼容。 |
| [SWE-agent](https://github.com/SWE-agent/SWE-agent) | `3ea751c087f32b16e039a2233dd6eefecef325d5` | 生产 agent 需要明确的执行容量和资源边界；streaming 连接也必须纳入容量与失败预算。 | 已有 submission/admission、Prompt-memory overload 与 retry cooldown，但本轮没有把本地 header 测试冒充多 replica stream capacity 或 reconnect-storm acceptance。 |

本轮修复了一个真实 middleware composition 缺口：Controller 原先声明 `no-transform`，但全局 `OnStarting` 将其覆盖为 `no-store, no-cache`。现在 API/health 统一为 `no-store, no-cache, no-transform`，并增加 feature 调用和真实 Kestrel header 回归。应用不设置 HTTP/1.1-only `Connection` header，避免破坏 HTTP/2；测试也不再错误要求终态短流绝对没有 `Content-Length`。

第 146 轮串行门禁：定向 SSE/readiness Integration `59 passed / 0 failed / 0 skipped`；Release `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped / 0 failed`；Integration `1305 passed / 403 skipped / 0 failed`；Python `1218 ran / 30 skipped / 0 failed`；repository hygiene `811 files`；NuGet direct/transitive audit 无发现；生产 validators、actionlint/zizmor、ShellCheck 均通过。Kubernetes Windows artifact attempt `sse-response-hardening-20260828-db9762e25f424e46840fe1f898ad7eb7` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`，只证明本地静态合同。

真实 HTTP/2、Ingress/LB/CDN/WAF、compression/buffering、idle timeout、多副本 reconnect storm、真实 SQL、真实 OTLP、云身份和长期 soak 尚未验收。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百四十七轮：真实 Kestrel HTTP/2 与单连接 SSE 容量合同（2026-08-28，星期五）

本轮继续保持 OpenHands、SWE-agent 与 LangGraph 的固定快照不漂移，并增加 ASP.NET Core `v10.0.10` 测试基础设施的固定源码审查：

| GitHub/同类实现 | reviewed commit / 位置 | 可复用生产原则 | 本项目落地与边界 |
|---|---|---|---|
| [ASP.NET Core](https://github.com/dotnet/aspnetcore) | [`2adedfc51f57ce4f0e98616fa0eb1e65283dd6af`](https://github.com/dotnet/aspnetcore/blob/2adedfc51f57ce4f0e98616fa0eb1e65283dd6af/src/Mvc/Mvc.Testing/src/WebApplicationFactory.cs#L331-L338)，`v10.0.10` | 真实 Kestrel 测试要从 `IServerAddressesFeature` 提取动态监听地址；factory parameterless `CreateClient()` 与显式 options overload 的 BaseAddress 行为不同，错误的 `localhost:80` 不能冒充应用协议失败。 | HTTP/2 测试改用 parameterless client，严格 `RequestVersionExact`；测试专用 startup filter 直接记录 Kestrel connection identity。没有把 WAF/TestServer 协议投影当成真实 socket evidence。 |
| [Model Context Protocol C# SDK](https://github.com/modelcontextprotocol/csharp-sdk) | [`609499b2988e3f4a4c732552290bc9241fb90db9`](https://github.com/modelcontextprotocol/csharp-sdk/blob/609499b2988e3f4a4c732552290bc9241fb90db9/src/ModelContextProtocol.AspNetCore/StreamableHttpHandler.cs#L647-L655) | SSE stream response 要显式禁 cache/encoding/proxy buffering，并关闭 host buffering；协议验证应在真实 ASP.NET Core transport 上完成。 | 上轮 response hardening 本轮在真实 h2c 上复验，同时确认无 HTTP/2 hop-by-hop header；未照搬 MCP wire protocol。 |
| [OpenHands](https://github.com/OpenHands/OpenHands) | `b50c60c6728e2ce123ccb6e125bee3eb88ac87d1` | streaming lifecycle、reconnect 与 transport failure 要分层测试，连接断开不能重放 agent side effect。 | permit release、durable cursor 与 telemetry isolation 在 HTTP/2 socket 上验证；真实多 replica reconnect storm 仍待现场验收。 |
| [LangGraph](https://github.com/langchain-ai/langgraph) | `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5` | shared stream/replay 不应依赖单个 connection 或 replica memory；transport multiplexing 与恢复 authority 是不同问题。 | 同一 HTTP/2 connection 的 multiplexing 不改变 durable event archive authority，也不把 connection ID 作为授权或恢复键。 |
| [SWE-agent](https://github.com/SWE-agent/SWE-agent) | `3ea751c087f32b16e039a2233dd6eefecef325d5` | agent 服务必须对长连接和执行资源设定明确容量边界，并验证拥塞后的恢复。 | 每 replica SSE budget 跨 credential 共享，容量耗尽返回独立 `429/Retry-After`；尚未把内存 semaphore 伪装成 cluster-wide quota。 |

本轮新增两条真实 h2c cursor 测试和一条同 connection-ID multiplexing 测试。重复 `Last-Event-ID` 在 storage 前拒绝；成功响应保持 response-hardening header、event IDs 和 telemetry failure isolation；同一 HTTP/2 connection 上第一条流持有唯一 permit 后，第二个 API Key 被拒绝，释放后第三条恢复。该证据比“同一个 `HttpClient` 大概复用了连接”更严格，但仍只是本地 Kestrel 明文 loopback，不是 TLS/ALPN、Ingress/LB 或 cluster acceptance。

第 147 轮完整串行门禁：扩大定向 Integration `62/62`，单 connection-ID 合同 `1/1`；Release `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped`；Integration `1308 passed / 403 skipped`；Python `1218 ran / 30 skipped`；repository hygiene `811 files`；NuGet direct/transitive audit、生产 validators、actionlint/zizmor 与 ShellCheck 全部通过。Kubernetes Windows artifact attempt `sse-http2-contract-20260828-249baa24fbfb424c81fb1c4684367e7a` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`，只证明本地 schema/render/security 合同。

固定快照保持：OpenHands `origin/main` = `b50c60c6728e2ce123ccb6e125bee3eb88ac87d1`；SWE-agent `origin/main` = `3ea751c087f32b16e039a2233dd6eefecef325d5`；LangGraph `origin/main` = `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`。

真实 TLS/ALPN、Ingress/LB/CDN/WAF、service mesh、多 replica capacity/reconnect、真实 SQL、真实 OTLP、云身份和长期 soak 尚未验收。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百四十八轮：OTLP exporter 故障隔离、队列丢弃与关闭刷新预算（2026-08-28，星期五）

本轮固定审计与项目依赖一致的 OpenTelemetry .NET `core-1.17.0` tag，commit `e432cd549a81dabfc8b1c7c346c03cdf933013f1`，不把 `main` 后续 experimental self-observability 当成当前 SDK 能力：

| GitHub/上游实现 | reviewed commit / 位置 | 可复用生产原则 | 本项目落地与边界 |
|---|---|---|---|
| [OpenTelemetry .NET BatchExportProcessor](https://github.com/open-telemetry/opentelemetry-dotnet/blob/e432cd549a81dabfc8b1c7c346c03cdf933013f1/src/OpenTelemetry/BatchExportProcessor.cs) | `core-1.17.0` / `e432cd549a81dabfc8b1c7c346c03cdf933013f1` | batch processor 使用有界队列；队列满时丢弃新 telemetry，不应反压业务线程。 | 增加固定 EventSource 白名单桥接与 `items_dropped` counter；仍不把应用 counter 当成 durable loss ledger。 |
| [OpenTelemetrySdkEventSource](https://github.com/open-telemetry/opentelemetry-dotnet/blob/e432cd549a81dabfc8b1c7c346c03cdf933013f1/src/OpenTelemetry/Internal/OpenTelemetrySdkEventSource.cs) | 同一 commit，event 32 | SDK 在 processor shutdown 路径报告 dropped count；常态依赖这一事件无法替代 Collector/backend 自监控。 | `AgentOpenTelemetrySelfDiagnostics` 识别 `batch_queue_full_drop`、`measurement_dropped` 和固定 exporter failures，限频日志且从不转发 raw payload。 |
| [OpenTelemetry hosting registration](https://github.com/open-telemetry/opentelemetry-dotnet/blob/e432cd549a81dabfc8b1c7c346c03cdf933013f1/src/OpenTelemetry.Extensions.Hosting/OpenTelemetryServicesExtensions.cs) / [TelemetryHostedService](https://github.com/open-telemetry/opentelemetry-dotnet/blob/e432cd549a81dabfc8b1c7c346c03cdf933013f1/src/OpenTelemetry.Extensions.Hosting/Implementation/TelemetryHostedService.cs) | 同一 commit | hosting service 的 stop 自身不承担应用 final flush；hosted-service 注册/反序停止顺序会影响业务停止后是否还能主动 flush provider。 | 以独立 `AgentTelemetryShutdownService` 在业务服务停止后、provider dispose 前直接调用 `TracerProvider`/`MeterProvider`，两个 signal 共用 65 秒 deadline；失败不阻塞进程退出。 |

Production 校验固定 `ShutdownFlushTimeoutMilliseconds >= 2 × ExportTimeoutMilliseconds + 5000`。当前 Kubernetes budget 为 Worker `240 > 120 + 30 + 65`，API `120 - 15 > 65`。这些只证明静态预算有容纳空间；final flush 仍是 best-effort，不提供 durable queue、可靠投递或 exactly-once。queue overflow、loopback OTLP 和 unreachable Collector tests 也不能冒充 Collector/backend 生产验收。

本轮实现覆盖 SDK/exporter failure EventSource 低基数桥接、日志抑制窗口、dropped-item counter、provider final flush、共享 deadline、取消/异常隔离、role-aware host shutdown budget 与不可达 Collector readiness isolation。定向结果为 `10 + 1 + 38 + 8 + 47` 项全部通过。完整串行门禁：Release `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped`；Integration `1322 passed / 403 skipped`；Python `1218 ran / 30 skipped`；repository hygiene `814 files`；locked restore、format、NuGet direct/transitive audit、production validators、`actionlint 1.7.12`、`zizmor 1.29.0` 与 `ShellCheck 0.11.0` 全部通过。Windows Kubernetes `1.36.0` artifact attempt `4941decdeb494bed91d7bebe81d46d09` 为 `state=passed`、`files=7`。

仍需现场完成 Collector 容量/backpressure、retry/queue/storage、backend ingest/query、Collector/Pod restart 与网络分区丢数、TLS/mTLS/auth-header rotation/revocation，以及长期 soak、SLO 和告警链。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百四十九轮：CommitOnly Git reference TTL、exact compare-delete 与 SQL fail-closed migration（2026-08-28，星期五）

本轮不追随移动的 `main`，固定复核以下官方 GitHub commits：

| GitHub/上游实现 | reviewed commit / 位置 | 可复用生产原则 | 本项目落地与差异 |
|---|---|---|---|
| [LangGraph store/checkpoint TTL](https://github.com/langchain-ai/langgraph/blob/bdb8a9c7a4aa1390af225f6a5d292e5088659bd5/libs/cli/langgraph_cli/schemas.py) | `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`；`default_ttl`、`sweep_interval_minutes`、`sweep_limit`、`delete/keep_latest`，以及 [checkpoint prune conformance](https://github.com/langchain-ai/langgraph/blob/bdb8a9c7a4aa1390af225f6a5d292e5088659bd5/libs/checkpoint-conformance/langgraph/checkpoint/conformance/spec/test_prune.py) | TTL、sweep 周期/批量必须显式配置并由 conformance tests 覆盖；删除与保留最新状态是不同策略。 | 借鉴显式 TTL、poll、batch/page 和有界 sweep，但 Git branch 不是普通数据库 row：本项目不提供 `keep_latest` 猜测，必须冻结 full ref + expected OID，在 source lock 下 compare-delete。 |
| [SWE-agent architecture](https://github.com/SWE-agent/SWE-agent/blob/3ea751c087f32b16e039a2233dd6eefecef325d5/docs/background/architecture.md) / [trajectory lifecycle](https://github.com/SWE-agent/SWE-agent/blob/3ea751c087f32b16e039a2233dd6eefecef325d5/sweagent/agent/agents.py) | `3ea751c087f32b16e039a2233dd6eefecef325d5` | Agent policy、deployment/runtime 与 trajectory/result lifecycle 应分层；timeout/termination 需要显式终态，不应只依赖模型。 | retention reaper 属于 Worker control plane，不由模型生成 delete 命令；Job approval snapshot 与 SQL ledger 是 authority，日志/trajectory 只用于解释。 |
| [OpenHands runtime architecture](https://github.com/All-Hands-AI/OpenHands/blob/1a7130ce96331a4c645b36e42c25b7e92af555fa/docs/architecture.md) | `1a7130ce96331a4c645b36e42c25b7e92af555fa` | workspace/sandbox/runtime 生命周期必须与 UI/agent decision 解耦，并显式说明本地 Docker 与生产隔离边界。 | Production 执行后端继续强制 Docker；CommitOnly cleanup 是独立 durable Worker service。Host backend 只用于开发，也不能承担 durable external reconciliation。 |

本轮实现不把上游通用 TTL 直接套在可变 Git namespace 上，而是补齐以下不变量：

1. 审批终态冻结 `RetentionId/Job/Run/Attempt/Workspace generation/RepositoryIdentity/SourceLockIdentity/full ref/ExpectedObjectId/ExpiresAt`；SQL registration receipt 必须 exact initial `Pending/revision=0/attempt=0`，已过期 intent 与 lifecycle drift 在 ledger 调用前或 receipt 校验时 fail closed。
2. 状态固定为 `Pending -> DeletionDispatched -> Completed` 或 `ManualRecovery`；claim 后 shutdown/caller cancellation 传播给 host，保留 `DeletionDispatched` 供下一 Worker 对账，不伪造 `command-timeout`。
3. 自动删除只通过 `IGitTool.InspectReferenceAsync` 与 `IGitTool.DeleteReferenceIfMatchesAsync`；delete CAS conflict、delete 后同名 ref 被重建/移动、approval identity drift 都进入 `ManualRecovery`，不删除 observed new object。
4. source lock exception 与 lease-lost cancellation 统一为 `source-lease-lost` typed retry；指数退避、max attempts、dispatch recovery、poll/batch/page 和 health backlog 全部显式配置。
5. SQL runtime 只能执行七个 reviewed procedures，直接 table DML/read 被拒绝；Worker startup 在 reaper/job recovery 前验证 exact columns/collation/index/check/FK/procedure/permission contract。
6. 已有 ledger 的 `LastFailureCode` collation 不再被 deployment script 静默猜测或修改。若不是 `nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL`，migration 以 `51420` 停止，要求 drain/fence、backup、受审手工 migration、runtime-principal revalidation、canary 和 rollback plan。

定向合同结果：Retained Git reference reaper `24 passed / 0 failed / 0 skipped`；CommitOnly manager retention `24 passed / 0 failed / 0 skipped`。这些测试覆盖 lifecycle、host/caller cancellation、lease loss、CAS conflict、ref recreate/move、registration receipt drift 与 expired intent，但 fake/local Git 和静态 SQL source contract 不是共享 RWX、多 Worker、真实 SQL/HA 的生产验收。

固定快照：LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`；SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5`；OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa`。

真实 SQL schema 部署/T-SQL compile/ownership chain/暗表 DENY/column-permission escape、真实 Git + RWX + 至少两个 Worker kill/failover、Kubernetes shutdown 和受审 `ManualRecovery` 工具仍待现场验收。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 第 149 轮完整串行门禁与证据边界

最终 repository/local 结果：locked restore、format、Release build、repository hygiene、NuGet direct/transitive audit、production validators、actionlint/zizmor、ShellCheck、Kubernetes Windows manifest/schema/render/security Gate 全部通过；Release 为 `0 warnings / 0 errors`，Unit 为 `2078 passed / 4 skipped / 0 failed`，Integration 为 `1395 passed / 406 skipped / 0 failed`，Python 为 `1218 ran / 30 skipped / 0 failed`。retention reaper 与 CommitOnly manager 分别为 `24 passed / 0 skipped / 0 failed`；SQL retention validator 为 `8 passed / 3 skipped / 0 failed`。Kubernetes artifact attempt `commit-retention-20260828-round149` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`，证据目录为 `artifacts/commit-retention-contract-20260828-149/`。

首次 format gate 暴露 9 个 whitespace 和 7 个 final-LF 问题；首次 Python suite 暴露临时清单的 CR 字节。两类问题均已修复并全量 rerun 通过，最终没有未解决的 repository/local failure。真实 SQL 用例因连接未配置而 skip，Docker/live Kubernetes/RWX/多 Worker/HA 未执行，因此 GitHub 项目对照与本地合同仍不能被描述为正式生产接受。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百五十轮：Commit-retention SQL authority table 隐式副作用 fail-closed（2026-08-28，星期五）

本轮继续使用固定、可复核的 GitHub 快照，不把仓库当前 `main` 当作未冻结输入：LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5`、OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa`。

| 固定上游证据 | 可借鉴生产原则 | 本项目第 150 轮收紧 |
|---|---|---|
| [LangGraph Postgres checkpoint migrations](https://github.com/langchain-ai/langgraph/blob/bdb8a9c7a4aa1390af225f6a5d292e5088659bd5/libs/checkpoint-postgres/langgraph/checkpoint/postgres/base.py) | durable checkpoint schema 和 migration version 是显式协议；写入、索引与默认值不能只靠调用方约定。 | Commit-retention ledger 不只检查 required objects 存在，而是拒绝额外 trigger/default/index/check/FK 和带隐式行为的 required columns。 |
| [SWE-agent trajectory persistence](https://github.com/SWE-agent/SWE-agent/blob/3ea751c087f32b16e039a2233dd6eefecef325d5/sweagent/agent/agents.py) | trajectory 保存 history/environment/model stats，适合解释与 replay；它不是外部资源删除或数据库恢复 authority。 | SQL ledger + reviewed procedures + Git compare-delete tuple 继续作为 authority；trajectory/log 中的名称或状态不能授权删除 unknown ref，也不能覆盖 schema drift。 |
| [OpenHands Agent Canvas architecture](https://github.com/OpenHands/OpenHands/blob/1a7130ce96331a4c645b36e42c25b7e92af555fa/docs/architecture.md) | UI、agent decision、runtime/sandbox 与 automation backend 必须分层，host access 仅适合受信本地模式。 | SQL startup Gate 属于 Worker control plane，在 reaper/Job recovery 前运行；Production backend 继续强制 Docker，Host 不能用于绕过 durable authority checks。 |

具体实现：

1. required columns 现在同时校验 builtin type 与 behavior metadata，拒绝 user-defined/computed/identity/ROWGUIDCOL/generated-always/hidden/masked/FILESTREAM/sparse/column-set/encrypted，以及 bound default/legacy rule。
2. 新的 table-side-effect pass 枚举 retention table 的所有 trigger/default constraint；任何行都是 violation，disabled 或名称看似 harmless 也不例外。
3. index/check/FK 从“required subset”升级为 exact allowlist，额外 unique/index/filter、check 或 FK 不再静默接受。
4. 校验仍使用 runtime principal，并在 retention reaper 与 Job manager recovery 之前完成；失败只阻断启动，不自动执行 DDL 修复。
5. source contract 可在无 SQL 环境运行；真实 SQL mutation theory 新增 default、trigger、computed、alias type、额外 index/check/FK，但当前环境连接变量未配置，因此这些 case 明确 skip，不冒充现场验收。

与上游对照的边界不变：LangGraph 的 Postgres migration、SWE-agent 的文件 trajectory、OpenHands 的 runtime 分层都没有替本项目证明 SQL Server catalog metadata、ownership chaining、column permission escape、SQL HA 或共享 RWX Git compare-delete。正式上线仍需目标 SQL Server 2022/Azure SQL、独立 runtime/migration identities、真实 schema mutation/recovery、至少两个 Worker、Docker、Kubernetes、RWX 与 failover evidence。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 第一百五十轮最终门禁与对照边界

`artifacts/commit-retention-schema-contract-20260828-150/` 记录了本轮完整串行 Gate：Release `0 warnings / 0 errors`；Unit `2078/4/0`；Integration `1396/406/0`；Python `1218/30/0`；SQL retention validator `9/3/0`；reaper 与 CommitOnly manager retention 均为 `24/0/0`；repository hygiene `828 files`；NuGet direct/transitive audit、7 个 production validators、actionlint/zizmor、ShellCheck 和 Kubernetes Windows artifact Gate 均通过。Kubernetes attempt `commit-retention-schema-20260828-round150` 为 `passed`、`7 files`。

这些结果只证明本仓库新增的 exact-schema/implicit-side-effect fail-closed 合同在本地成立。LangGraph、SWE-agent、OpenHands 的固定快照没有替代目标 SQL Server/Azure SQL catalog 与权限边界测试，本地 source-contract 也没有替代真实 computed/alias mutation 编译；Docker、live Kubernetes、共享 RWX、多 Worker 与 SQL HA 仍缺现场证据。因此比较结论继续限定为 `repository/local contract passed; live production acceptance pending`，不得将 skipped/static/fake evidence 提升为 production acceptance。

## 第一百五十一轮：CommitRetention ManualRecovery 生产恢复分层（2026-08-28，星期五）

本轮只引用仓库内冻结的本地 GitHub 快照，不把远端当前 `main`、README 宣称或本地运行日志当作动态 authority。快照 commit 已用本地 `git rev-parse HEAD` 复核：

| 项目 | 本地快照与固定 commit | 定点文件 | 可借鉴分层 | 明确不是本项目 authority 的部分 |
|---|---|---|---|---|
| LangGraph | `F:\kakou\.tmp-github-research-20260827\langgraph`；`bdb8a9c7a4aa1390af225f6a5d292e5088659bd5` | `libs/checkpoint-postgres/langgraph/checkpoint/postgres/base.py` | `MIGRATIONS` 的顺序位置就是版本号，checkpoint、blob、write 表及索引通过显式 migration 演进；可借鉴“durable schema/version 是协议，而不是内存实现细节”。 | checkpoint/checkpointer 只能保存和恢复执行状态，不能批准 Git ref 删除，不能替代 expected-OID compare-delete，也不能证明本项目 SQL Server recovery ledger 已 durable。 |
| SWE-agent | `F:\kakou\.tmp-github-research-20260827\SWE-agent`；`3ea751c087f32b16e039a2233dd6eefecef325d5` | `sweagent/agent/agents.py` | trajectory、history、environment state、model stats 和 attempt 输出可用于解释、诊断、replay 与失败复盘；可借鉴“决策历史与执行环境分开记录”。 | trajectory/log 是观测材料，不是 mutation capability；它不能授权删除 ref、覆盖 approval、判定 SQL commit，或把相似历史当成 same-ID durable replay。 |
| OpenHands | `F:\kakou\.tmp-github-research-20260827\OpenHands`；`1a7130ce96331a4c645b36e42c25b7e92af555fa` | `docs/architecture.md` | 文档明确区分 frontend、Agent Server/runtime services、automation backend 与 sandbox/workspace isolation，并指出 host local mode 带来 workspace access 风险；可借鉴 control/runtime/sandbox 的职责隔离。 | OpenHands runtime/session/backend 不能替代本项目 admission control、source-lock 或 SQL authority；其 Host 模式只适合受信本地环境，不能成为 CommitRetention production recovery boundary。 |

本地定点复核可使用：

```text
git -C F:\kakou\.tmp-github-research-20260827\langgraph show bdb8a9c7a4aa1390af225f6a5d292e5088659bd5:libs/checkpoint-postgres/langgraph/checkpoint/postgres/base.py
git -C F:\kakou\.tmp-github-research-20260827\SWE-agent show 3ea751c087f32b16e039a2233dd6eefecef325d5:sweagent/agent/agents.py
git -C F:\kakou\.tmp-github-research-20260827\OpenHands show 1a7130ce96331a4c645b36e42c25b7e92af555fa:docs/architecture.md
```

### 第 151 轮可借鉴的生产分层

| 本项目层 | 从固定快照吸收的原则 | CommitRetention ManualRecovery 的正式边界 |
|---|---|---|
| 审批与 publisher 层 | version/identity 必须显式、可重放、可审计 | strict canonical approval envelope + SHA-256；仅 `github-protected-workflow/v1`；protected environment HMAC；`local/v1` 永不受信 |
| Admission quiescence 层 | 控制面与实际执行面分离，不能依赖 UI 或单进程内存 | exact admission freeze version + Worker drain + stale owner/lease fence；三份 evidence 分别哈希并绑定 approval |
| Source concurrency 层 | runtime state 必须有 durable 并发边界 | `sourceLockIdentity` 派生的 SQL session-scoped exclusive source-lock，连续覆盖 `Get -> Git -> Record` |
| Git mutation 层 | trajectory/checkpoint 可以解释动作，但不能代替 capability check | 只允许 `IGitTool.InspectReferenceAsync` 与 `IGitTool.DeleteReferenceIfMatchesAsync`；完整 ref + expected OID；before/after inspect；`reference-moved` 不删除新 OID |
| Durable evidence 层 | 持久状态、migration/version 和 replay 语义必须是协议 | `agent.AgentRetainedGitReferenceRecoveries` append-only authority；operator 在 SQL open 后/source-lock 前先做 effective-permission Gate；在受检 CommitRetention procedure 集合中仅两个 recovery procedure 有 effective `EXECUTE`；auditor 只读、runtime 拒绝；immutable trigger；same `RecoveryId` exact replay |
| Containment 与运维层 | runtime/sandbox/host 权限必须分层 | Docker-only one-shot Job、digest-pinned/non-root/read-only、`backoffLimit: 0`、`activeDeadlineSeconds: 600`；Host/local evidence 不参与生产签署 |

### 第 151 轮 offline operator capability Gate 增量

本项目新增的 `SqlServerCommitRetentionRecoveryPermissionValidator` 进一步把“谁可以恢复”从部署约定提升为 apply 路径中的 fail-closed Gate：non-pooled SQL connection 打开后、source applock 前，必须证明当前用户属于 dedicated operator、拒绝 runtime/auditor/approval/security-admin/submission/token-reservation/token-ledger 与 built-in privileged roles；在受检 CommitRetention procedure 集合中要求两个 recovery procedure 有 effective `EXECUTE`、拒绝七个普通 retention procedure，同时拒绝四张 protected table 的 table/column effective DML、DDL/control/ownership escape 和 `USER::principal` impersonation。合同违反映射 `policy_error: OperatorPermissionContractViolation`，无法确证映射 `database_error: OperatorPermissionValidationIndeterminate`。

这个 Gate 是本项目自己的 recovery capability boundary，不来自 LangGraph checkpoint、SWE-agent trajectory 或 OpenHands runtime/session。当前 unit/source-contract 只证明规则集合、参数化查询、pre-lock ordering 与错误映射；没有在真实 SQL Server/Azure SQL 上验证 nested role、database/schema/column grant、impersonation、metadata visibility 或 HA/failover，因此不能声称 live SQL acceptance。

### 第 151 轮 authority 结论

三个上游快照提供的是可借鉴的架构模式，不提供本项目的恢复授权链：

1. LangGraph 的 versioned checkpoint schema/migrations 说明 durable persistence 应显式演进，但 checkpoint 不是 Git delete authority，也不是本项目 SQL append-only evidence。
2. SWE-agent 的 trajectory/history 有助于解释“agent 为什么这样做”和重放诊断，但日志不能授权 ref mutation，不能覆盖 canonical approval/HMAC/hash，也不能证明 unknown SQL commit 的最终状态。
3. OpenHands 的 frontend/control/runtime/sandbox 分层支持把 Host 视为受信本地模式，而不是 production containment；OpenHands Agent Server、session 或 sandbox 不能代替本项目 dedicated SQL operator/auditor、source-lock 和 retention ledger。
4. 本项目唯一生产 authority chain 是：canonical approval + protected HMAC publisher；admission freeze + Worker drain/fence；SQL open 后/source-lock 前的 dedicated operator effective-permission Gate；同 identity source-lock；exact Git compare-delete；SQL append-only evidence。缺失任一环，流程必须 fail closed。
5. 外层 Docker/Kubernetes hard deadline 只负责 containment，不自动证明 Git 未运行或 SQL 未 commit。deadline、exit `5/6`、failover 或进程终止后的收敛仍必须使用同一 `RecoveryId`/envelope；exit `7` 只重发 publication，`Completed=false` 的 same-ID replay 不再次删除。

因此，本地 LangGraph/SWE-agent/OpenHands 快照不是本项目生产恢复 authority，也不是 vendor certification、现场安全评估或生产验收替代品。目标 SQL Server/Azure SQL、Docker/Kubernetes、共享 RWX、多 Worker、protected workflow/HMAC custody、timeout/kill/failover 与 auditor readback 尚须在真实环境留存证据。结论固定为 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百五十二轮：Event archive restore effective-permission Gate 修正（2026-08-28，星期五）

本轮继续使用固定上游快照，不把 LangGraph checkpoint、SWE-agent trajectory 或 OpenHands runtime/session 当作本项目生产恢复 authority：

- LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5` 继续只用于 durable checkpoint/versioning 对照；
- SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5` 继续只用于 trajectory 与执行审计对照；
- OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa` 继续只用于 runtime/sandbox/control-plane 分层对照。

本项目修正了 SQL Server 权限模型中的一个真实错误：SQL Server 不存在 database-wide `IMPERSONATE ANY USER` permission。restore provisioning 与 LLM token ledger auditor 不再把该 token 写入 executable permission contract；改为由 runtime Gate 枚举 `sys.database_permissions`、`sys.user_token`、`sys.database_principals`，并对每个 `USER::principal` 调用 `HAS_PERMS_BY_NAME(..., USER, IMPERSONATE)`，从而覆盖 direct grant、nested role 与 `public` token；database-user target 集合还必须覆盖 certificate-mapped `C` 与 asymmetric-key-mapped `K` principal。SQL Server/Managed Instance EngineEdition `1/2/3/4/8` 另逐个 LOGIN securable 扫描 specific impersonation，target 集合包含 certificate-mapped `C` 与 asymmetric-key-mapped `K` login；Azure SQL Database `EngineEdition=5` 不执行 SERVER/LOGIN securable query，只执行 database-scope contract；logical server login、`loginmanager`、Microsoft Entra/external administrator 与 IAM 必须由部署审计独立复核。未知 edition fail closed。

Event archive restore Gate 还新增：拒绝 `ORIGINAL_LOGIN()` 与当前 server identity 不一致；拒绝 required isolated role 缺失和除 `public`/required role 外的额外 database role；拒绝 target table column-level mutation、database/schema covering mutation/DDL、agent object `EXECUTE` 与 server privilege-management capability。write/recovery 两条路径都在 committed-target/empty-target 读取或写入之前执行同一 Gate。artifact validator 固定有效 `ALTER ANY USER`、`ALTER ANY ROLE`、`TAKE OWNERSHIP`、`EXECUTE` DENY，并对重新注入无效 database-wide user-impersonation token 的 checksum-consistent artifact 做负测。

定向本地结果：LLM token ledger unit `40 passed`；EventArchiveRestore integration contract `2 passed / 10 skipped / 0 failed`；artifact validator tests `10 passed / 1 skipped / 0 failed`。10 个 SQL case 的 skip 是因为本机未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，所以没有获得真实 SQL schema compile、direct/nested/public impersonation、column grant、metadata visibility、HA/failover 或 rollback acceptance。结论保持 `repository/local contract passed; live production acceptance pending`。

本项目 production recovery authority 仍只来自 approval envelope、protected publisher、SQL source-lock/fenced procedure、exact Git compare-delete 与 append-only evidence；上游 agent 项目不能替代这些边界。Production execution backend 仍必须是 Docker，Host 仅限本地开发，local recovery publisher 永不受信。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百五十三轮：Cryptographic database user impersonation 枚举补全（2026-08-28，星期五）

本轮继续使用固定且可复核的 GitHub 上游快照：LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5`、OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa`。这些项目的 checkpoint、trajectory、runtime/session 分层可用于 durable execution 与隔离设计对照，但都不替代本项目 SQL Server effective-permission authority。

SQL Server `sys.database_principals` 将 `C` 和 `K` 分别定义为映射到 certificate 与 asymmetric key 的 database user；`IMPERSONATE` 又是 USER securable 的有效权限。此前 Event Archive restore Gate 与 LLM token ledger auditor 只枚举 `S/U/G/E/X`，会漏掉对 `C/K` target user 的 effective impersonation。现在两个数据库 USER scan 均固定为 `S/U/G/C/K/E/X`，而 LOGIN scan 保持独立，不因 database principal 类型修正而盲目扩大 server principal 假设。

新增真实 SQL mutation 测试 helper 会分别创建 certificate-mapped user 和 asymmetric-key-mapped user，把 `IMPERSONATE ON USER::target` 授予最小 restore、SELECT-only recovery 或 ledger auditor identity，并要求 restore/recovery 以 `51206/51211` 在读取或写入前失败，ledger snapshot 则必须出现低基数 `database:IMPERSONATE USER` 并触发 privileged-identity blocker。静态合同同时固定 `C/K` 类型集合，避免未来回退。

Microsoft SQL 文档将无参数 `ORIGINAL_LOGIN()` 与 `SUSER_SNAME()` 列为 Azure SQL Database 可用函数；当前比较仍用于拒绝 server execution-context impersonation。但本机没有 Azure SQL Database `EngineEdition=5`、contained SQL user 或 Microsoft Entra user，因而不能把文档级可用性推导成现场返回值验收。生产 Gate 仍必须保存这三类身份的 exact function outputs、equality 与 negative impersonation evidence；未取得之前 Azure SQL contained-user 支持仍为 pending。

本轮定向本地结果：Release build `0 warnings / 0 errors`；LLM token ledger unit `41 passed / 0 skipped / 0 failed`；Event Archive restore + ledger SQL integration filter `2 passed / 16 skipped / 0 failed`。16 个 skip 的统一原因是未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，因此新增 `C/K` mutation 测试尚未在真实 SQL engine 执行。Docker CLI 也不在当前主机 PATH，不能形成 Docker lifecycle evidence。

成熟度保持 `repository/local contract passed; live production acceptance pending`。Production execution backend 必须是 Docker，Host 仅限本地开发，local recovery publisher 永不受信。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百五十四轮：EngineEdition-aware runtime identity 与 cryptographic LOGIN impersonation（2026-08-28，星期五）

本轮继续使用固定、可复核的 GitHub 快照：LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5`、OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa`。上游项目的 checkpoint、trajectory、runtime/session 隔离和恢复模型仍只用于生产原则对照；它们不能替代本项目 SQL Server/Azure SQL effective-permission、执行上下文和发布身份验收。

本轮实现与合同：

1. 应用 runtime permission Gate 先读取 `SERVERPROPERTY(N'EngineEdition')`。`1/2/3/4/8` 执行 SERVER 与 specific-LOGIN capability scan；Azure SQL Database `5` 不执行当前 database-context contract 无法可靠枚举的独立 LOGIN scan；未知 edition fail closed。该分支只是可执行能力隔离，绝不表示 Azure SQL Database 不存在 server login。
2. runtime Gate 新增 server execution-context invariant：`ORIGINAL_LOGIN()`、`SUSER_SNAME()` 必须非空且完全相等。任何 `EXECUTE AS LOGIN` 或其他 server identity drift 都在业务读取/写入前拒绝。
3. 生产 SQL 不再使用无参数 `SUSER_ID()` 排除当前 login，统一改为 `principal.name <> SUSER_SNAME()`。Microsoft 文档没有把 `SUSER_ID` 列为 Azure SQL Database 支持函数，而无参数 `SUSER_SNAME()` 在 Azure SQL Database 适用；静态回归明确拒绝重新引入无参数 `SUSER_ID()`。
4. Event Archive restore、LLM token ledger 与 runtime validator 的 server principal 枚举补齐 `C/K`：certificate-mapped login 与 asymmetric-key-mapped login 现在都进入 `IMPERSONATE ON LOGIN::target` 检查，不再只覆盖 `S/U/G/E/X`。真实 SQL mutation helper 可创建两类 cryptographic login、授予 impersonation 并严格清理对象。
5. Azure SQL Database `EngineEdition=5` 仍可采样其支持的 `sys.fn_my_permissions(NULL, N'SERVER')`；只跳过当前 capability contract 下的独立 specific-LOGIN enumeration。生产发布必须另外审计 logical server login、`loginmanager`、Microsoft Entra/external administrator 与云 IAM，且必须保存 Azure contained SQL user、Entra user 的 exact function outputs 和 negative impersonation evidence。
6. Event Archive restore artifact 已在移走 stale report 后重新执行 fail-closed validator：`56 files / 27 libraries / 13,687,758 bytes`，SQL SHA-256 `6119104a2022f9f87a601d578547136ceaf19e5bd0ebd93dd2d3c3d8dfa3b9fd`，entrypoint SHA-256 `7ec2b64fdf9aaa5c814bd7d30c8934a39a64524457328ea53b76697eb99badbd`，dependency manifest SHA-256 `01efe4185476ba2d951d58feba943fa3d2ed1f34d4d0bb5f8870a275d08a15dc`，`validationPassed=true`。
7. 完整 Unit 首次运行暴露 `ProcessRunner` timeout sequencing 测试依赖 PowerShell 冷启动后写 PID 文件的竞态：命令可能在 marker 创建前超时，使测试 callback 自身抛出 `FileNotFoundException`。测试现在使用既有 termination test hook 捕获真实 child PID、执行 tree kill、等待 exit，再由 cleanup 观察该 PID 已退出；这保留“确认退出后才能 cleanup”的合同，同时移除 shell 冷启动对测试语义的影响。修复后该测试定向通过，完整 Unit 重跑通过。

最终 repository/local 串行质量门：repository text hygiene `849 files`、format、NuGet direct/transitive vulnerability audit、Release build、Unit、Integration、Python、Node SSE、Replay、cleanup rollback、submission admission、release pushed-digest、protected Azure verifier、immutable Ubuntu snapshot、GitHub attestation CLI、restore artifact、actionlint `1.7.12`、zizmor `1.29.0` 与 ShellCheck `0.11.0` 均通过。Release build 为 `0 warnings / 0 errors`；Unit 为 `2114 passed / 4 skipped / 0 failed`（`2118 total`）；Integration 为 `1413 passed / 418 skipped / 0 failed`（`1831 total`）；Python 为 `1219 ran / 30 skipped / 0 failed`；Node SSE 为 `20 passed / 0 failed`。Kubernetes Windows manifest/schema/render/security artifact Gate attempt `engineedition-login-20260828-b135700009174b4f9f1383e2a9369171` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`。

418 个 Integration skip 包含未配置的真实 SQL Server/Azure SQL、Docker daemon 和平台/目标环境场景。当前主机没有 Docker CLI，且未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`；因此 cryptographic login helper、Azure SQL `EngineEdition=5` 返回值、metadata visibility、Docker durable lifecycle、真实 Kubernetes API/Ingress/LB、多副本、SQL HA/failover 与长期 soak 都没有 live acceptance，不能用静态、fake、local 或 skipped 证据替代。

成熟度保持 `repository/local contract passed; live production acceptance pending`。Production execution backend 必须是 Docker，Host 仅限本地开发，local recovery publisher 永不受信。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百五十五轮：LLM token ledger server execution-context binding 与 read-window drift rejection（2026-08-28，星期五）

本轮继续使用固定、可复核的 GitHub 快照：LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5`、OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa`。这些上游项目的 checkpoint、trajectory、runtime/session 隔离与恢复机制仍只作为生产原则对照；它们不能替代本项目 SQL Server/Azure SQL 读取窗口、effective permission 与执行身份的现场验收。

本轮把上一轮应用 runtime Gate 的 server execution-context invariant 延伸到独立 LLM token ledger 审计器，并将其绑定到整个 snapshot read window：

1. `CapabilitySql` 现在同时读取 `ORIGINAL_LOGIN() AS OriginalLogin` 与 `SUSER_SNAME() AS SessionLogin`。在 permission scan 或 ledger data read 前，两者必须均为非空、非空白字符串，并使用 ordinal exact equality 完全相等；任何 `EXECUTE AS LOGIN` 或其他 server-level impersonation 都 fail closed，failure code 固定为 `ImpersonatedServerExecutionContext`。
2. snapshot transaction commit 后不再只相信读前 capability。审计器重新读取 database name、snapshot isolation state、`EngineEdition`、original login 与 session login；读后 capability 必须与读前值完全一致，且读后身份仍未冒充，否则以 `SourceContextChangedDuringRead` 拒绝证据。
3. 读后 capability 校验发生在第二次 permission scan 之前，避免审计器在漂移后的 database、engine edition 或 server identity 下继续读取权限，再把不同上下文的结果拼成一份看似一致的证据。
4. permission set before/after exact comparison 保持不变；新 capability comparison 与既有 permission comparison 共同绑定 read window。前者拒绝执行环境漂移，后者拒绝 effective-permission 漂移，两类失败不互相替代。
5. `CapabilitySql` 与 specific-login scan 均不使用无参数 `SUSER_ID()`，继续保持 Azure SQL Database compatibility contract。新的真实 SQL Integration 场景会建立低权限 login、在管理员连接执行 `EXECUTE AS LOGIN`，再通过 private source seam 验证审计器在 permission/ledger read 前拒绝；测试没有扩大生产 API 或 friend assembly 范围。
6. 新增 Unit 覆盖 SQL projection、null/空白/不同 login fail-closed、相同 login 通过，以及 database name、snapshot state、`EngineEdition`、original login、session login 任一读窗漂移都失败。定向 `LlmTokenLedgerAuditTests` 为 `49 passed / 0 failed / 0 skipped`。
7. 真实 SQL ledger Integration 集合编译并执行为 `0 passed / 7 skipped / 0 failed`；新增 `EXECUTE AS LOGIN` 场景因未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 而 skip。它证明测试合同可构建，不构成真实 SQL Server 或 Azure SQL live acceptance。

本轮四个核心变更文件的 SHA-256 为：

- `tools/CodingAgent.LlmTokenLedgerAudit/SqlServerLlmTokenLedgerSource.cs`: `06a87c40f0d164e4144f0248230e46bc35592bd8584727efa0cb2727bac44a91`
- `tools/CodingAgent.LlmTokenLedgerAudit/LlmTokenLedgerAuditContracts.cs`: `57a7d4d8142fa49765cdde19959542ab7265b94c915c79324ac7bee976eda60d`
- `tests/CodingAgent.UnitTests/LlmTokenLedgerAuditTests.cs`: `87eb2f2af4ffad27f0542620252e0149bba7d4b56195aed7d93a1fa7b8c8be1a`
- `tests/CodingAgent.IntegrationTests/SqlServerLlmTokenLedgerAuditTests.cs`: `bcb9ae36d3c3420147f935182cb4449e1ecb7bc0c92f678b6193353df0e3d235`

最终 repository/local 串行质量门：repository text hygiene `849 files`、format、NuGet direct/transitive vulnerability audit、Release build、Unit、Integration、Python、Node SSE、Replay、cleanup rollback、submission admission、release pushed-digest、protected Azure verifier、immutable Ubuntu snapshot、GitHub attestation CLI、restore artifact、checksum-pinned actionlint `1.7.12`、zizmor `1.29.0` 与 ShellCheck `0.11.0` 均通过。Release build 为 `0 warnings / 0 errors`；Unit 为 `2122 passed / 4 skipped / 0 failed`（`2126 total`）；Integration 为 `1413 passed / 419 skipped / 0 failed`（`1832 total`）；Python 为 `1219 ran / 30 skipped / 0 failed`；Node SSE 为 `20 passed / 0 failed`。当前 Windows 主机无 Bash，因此本批次不能声称执行了原生 `bash -n`；checksum-verified Windows ShellCheck 已完成五个 Bash 文件的 parse/static analysis。

Kubernetes Windows manifest/schema/render/security artifact Gate attempt `local-windows-static-20260828-964131bef5ec4a1a9c2c02deacb8fc97` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`；它包含 production contract、固定 schema bundle、base/AKV overlay render、strict kubeconform 与 kube-linter security checks，但仍不是实际 Kubernetes API、admission、Ingress、LoadBalancer 或多副本运行验收。

当前主机没有 Docker CLI，且未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`。因此本轮 `EXECUTE AS LOGIN` ledger guard、cryptographic login helper、Azure SQL Database `EngineEdition=5` contained SQL/Entra identity 行为、server-principal metadata visibility、Docker durable lifecycle、真实 Kubernetes、SQL HA/failover/network partition 与长期 soak 都没有 live acceptance；fake、local、static 或 skipped 证据不得替代生产证据。

下一项优先审计是 SQL principal scan 对 catalog metadata visibility 的依赖。`sys.server_principals` 等 catalog view 可能只暴露调用者拥有或获授权查看的 securable metadata；若不可见对象被静默省略，specific-login permission scan 可能产生 false-negative evidence。后续必须在 SQL Server 2022、Azure SQL Database `EngineEdition=5`、contained SQL user、Microsoft Entra identity，以及 certificate/asymmetric-key mapped principals 上验证最小权限与 fail-closed 行为，不能未经兼容性和 least-privilege 论证就给 runtime/auditor broad server metadata 权限。

成熟度保持 `repository/local contract passed; live production acceptance pending`。Production execution backend 必须是 Docker，Host 仅限本地开发，local recovery publisher 永不受信。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

官方参考：

- [SQL Server metadata visibility configuration](https://learn.microsoft.com/en-us/sql/relational-databases/security/metadata-visibility-configuration)
- [`sys.server_principals`](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-server-principals-transact-sql)
- [`ORIGINAL_LOGIN`](https://learn.microsoft.com/en-us/sql/t-sql/functions/original-login-transact-sql)
- [`SUSER_SNAME`](https://learn.microsoft.com/en-us/sql/t-sql/functions/suser-sname-transact-sql)

## 第一百五十六轮：SQL principal metadata visibility least-privilege binding 与 broad definition permission rejection（2026-08-28，星期五）

本轮继续使用固定、可复核的 GitHub 快照，不把上游仓库当前 `main` 当作未冻结输入：LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5`、OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa`。上游 checkpoint、trajectory、runtime/session 隔离与恢复设计仍只提供架构原则；本项目 SQL principal visibility、effective-permission 与最小权限结论必须由自身合同和真实环境验收建立。

Microsoft 的 metadata visibility 规则明确指出：catalog view 可能只返回调用者拥有或已被授予某种权限的 securable，权限不足时可能静默返回部分行或空集。`sys.server_principals` 与 `sys.database_principals` 也分别说明，查看其他 LOGIN/USER 可以依赖目标 principal 上的 specific permission，而不是必须授予覆盖整个 SERVER 或 DATABASE 的 broad metadata permission。基于该语义，本轮将“能枚举需要审计的 principal”与“拥有全局定义可见性”拆成两个独立合同：前者通过精确 `IMPERSONATE ON LOGIN/USER` 建立目标可见性，后者被视为过度授权并 fail closed。

具体实现：

1. 应用 runtime SQL permission validator、独立 LLM token ledger source 与 Event Archive Restore target 现在都拒绝四类 database broad metadata permission：`VIEW DEFINITION`、`VIEW SECURITY DEFINITION`、`VIEW PERFORMANCE DEFINITION`、`VIEW CRYPTOGRAPHICALLY SECURED DEFINITION`；在支持 server securable scan 的引擎上同时拒绝 `VIEW ANY DEFINITION`、`VIEW ANY SECURITY DEFINITION`、`VIEW ANY PERFORMANCE DEFINITION`、`VIEW ANY CRYPTOGRAPHICALLY SECURED DEFINITION`。
2. broad metadata permission 不再通过静态 `HAS_PERMS_BY_NAME` 逐项检测。SQL Server 2022 引入了新的细粒度 definition permissions，而 `HAS_PERMS_BY_NAME` 对当前版本不认识的 securable class 或 permission 可能返回 `NULL`；本轮改为从 `sys.fn_my_permissions` 返回的当前 effective permission 集合中筛选实际存在的名称，避免旧版 SQL Server 因未知新权限产生兼容性误拒绝。
3. SERVER/LOGIN securable 查询严格受 `EngineEdition` 能力门保护，仅允许 `1/2/3/4/8` 执行；Azure SQL Database `EngineEdition=5` 不执行 `sys.fn_my_permissions(NULL, N'SERVER')`、server-principal 或 LOGIN securable scan。它继续只执行 database-scope 合同，不能把 Azure SQL 不支持的 server-level surface 当成空权限证据。
4. LLM token ledger 将 mutation permission 与 broad metadata visibility permission 分离；canonical v2 的 `effectiveMutationPermissions` 没有混入 metadata permission，外部证据协议语义未被偷偷扩展。读前 permission scan 和 snapshot commit 后的二次 scan 都执行 broad metadata rejection，新的稳定失败码为 `ExcessiveMetadataVisibilityPermissions`。
5. Event Archive Restore 将八类 broad metadata permission 纳入 prohibited effective permissions。restore 路径仍返回 SQL error `51206`，evidence recovery 路径仍返回 SQL error `51211`，没有通过新增检查改变既有外部故障协议。
6. 新增或强化的 integration contract 覆盖：database `VIEW DEFINITION` fail closed；server/database target principal 在 specific `IMPERSONATE ON LOGIN/USER` 授权前不可见、授权后可见；certificate/asymmetric-key mapped USER/LOGIN 的同类可见性；以及最小审计身份始终不持有 broad metadata permission。真实 SQL 场景因未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 而 skip，因此这些用例目前证明可构建的验收合同，而不是 SQL Server 2022 或 Azure SQL Database 的现场执行结果。
7. 定向 ledger Unit 为 `50 passed / 0 failed / 0 skipped`；SQL/restore 定向 Integration 为 `25 passed / 40 skipped / 0 failed`（`65 total`）。通过的部分包含静态 SQL、failure-code 与非 live 合同验证；40 个 skipped 场景不能计作生产通过。

本轮八个核心变更文件的 SHA-256 为：

- `src/CodingAgent.Api/Journal/SqlServerRuntimePermissionValidator.cs`: `648c98957d6c21594db137f8844a335126932589d11ef5a406ad0eee38f11008`
- `tools/CodingAgent.LlmTokenLedgerAudit/SqlServerLlmTokenLedgerSource.cs`: `296cad2506a411654d6dd688f0cd71915a5811a3d17bc2787923271d4f0c9322`
- `tools/CodingAgent.LlmTokenLedgerAudit/LlmTokenLedgerAuditContracts.cs`: `d023cf62627eea0cb2496880e3937f6e291636c34c882a977ce374a64cb73d6e`
- `tools/CodingAgent.EventArchiveRestore/SqlServerEventArchiveRestoreTarget.cs`: `e7a3b7acf4a94d14a88c58d31aa6c1dae4536425a9998dc9c29566c05c97d6f6`
- `tests/CodingAgent.UnitTests/LlmTokenLedgerAuditTests.cs`: `b278195da7efc2439704659e342518d8bfab3f8cae442e94a1df32be9fe0bc54`
- `tests/CodingAgent.IntegrationTests/SqlServerRuntimePermissionValidatorTests.cs`: `ca37c28e1bd613d003443008cc9aaf20f78f78400ad63d2c0843366d3f339029`
- `tests/CodingAgent.IntegrationTests/SqlServerLlmTokenLedgerAuditTests.cs`: `08488b426e36144226d739c78e7f65265e478d8157bb27fd42d2d6e1b7c43061`
- `tests/CodingAgent.IntegrationTests/EventArchiveRestoreSqlServerTests.cs`: `a0913db21dbb3a83f327127736a9390adc2bd503d329612f7571742e3b866647`

最终 repository/local 串行质量门：repository text hygiene `849 files`、format、NuGet direct/transitive vulnerability audit、Release build、Unit、Integration、Python、Node SSE、Replay、cleanup rollback、submission admission、release pushed-digest、protected Azure verifier、immutable Ubuntu snapshot、GitHub attestation CLI、Event Archive Restore artifact isolation、checksum-pinned actionlint `1.7.12`、zizmor `1.29.0` 与 ShellCheck `0.11.0` 均通过。Release build 为 `0 warnings / 0 errors`；Unit 为 `2123 passed / 4 skipped / 0 failed`（`2127 total`）；Integration 为 `1413 passed / 423 skipped / 0 failed`（`1836 total`）；Python 为 `1219 ran / 30 skipped / 0 failed`；Node SSE 为 `20 passed / 0 failed`。当前 Windows 主机没有 Bash，因此不能声称执行了原生 `bash -n`；Windows 上 checksum-verified ShellCheck 已完成五个 Bash 文件的 parse/static analysis。

Event Archive Restore artifact 位于 `artifacts/event-archive-restore-round-156/`，包含 `56 files`、`27 libraries`，SQL SHA-256 为 `6119104a2022f9f87a601d578547136ceaf19e5bd0ebd93dd2d3c3d8dfa3b9fd`，artifact isolation 已通过。首次生成的 `published-help.txt` 含 CRLF，validator 正确拒绝；修正为 UTF-8 无 BOM、LF-only 后重新生成并验证通过，这一失败没有被从最终证据中隐去。

本轮独立 Kubernetes Windows manifest/schema/render/security artifact Gate attempt `sql-metadata-visibility-20260828-7662b8cca35244d2933f03f814793f3a` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`；固定 schema bundle 为 `9 schemas`、`1612671 bytes`，manifest SHA-256 为 `b22c1f9b5440e809d374549ec2fdeca213e31285e7e169276878852ecb4cfdff`。该证据包含 production contract、base/Azure Key Vault overlay render、strict schema 与 security lint，但仍不是实际 Kubernetes API、admission、Ingress、LoadBalancer、多副本或 RWX 运行验收。

当前主机没有 Docker CLI，且未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`。因此尚未完成 SQL Server 2022/Azure SQL Database 上的 metadata visibility 现场验收、`EngineEdition=5` contained SQL/Microsoft Entra identity、certificate/asymmetric-key principal visibility、Docker durable lifecycle/image、真实 Kubernetes、多 replica、Worker kill/failover、SQL HA/failover/network partition、长期 soak 与 RTO/RPO 验证。fake、local、static 或 skipped 证据不得冒充上述生产接受。

下一优先级应转入可执行 live acceptance：在隔离的 SQL Server 2022 与 Azure SQL Database 环境运行新的 principal-visibility 矩阵，并将 Docker image digest、Kubernetes admission/runtime、故障注入和长期 soak 的不可变证据接入 release gate。在这些外部环境证据完成前，成熟度保持 `repository/local contract passed; live production acceptance pending`。Production execution backend 必须是 Docker，Host 仅限本地开发，local recovery publisher 永不受信。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

官方参考：

- [SQL Server metadata visibility configuration](https://learn.microsoft.com/en-us/sql/relational-databases/security/metadata-visibility-configuration?view=sql-server-ver17)
- [`sys.server_principals`](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-server-principals-transact-sql?view=sql-server-ver17)
- [`sys.database_principals`](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-database-principals-transact-sql?view=sql-server-ver17)
- [`HAS_PERMS_BY_NAME`](https://learn.microsoft.com/en-us/sql/t-sql/functions/has-perms-by-name-transact-sql?view=sql-server-ver17)
- [`sys.fn_my_permissions`](https://learn.microsoft.com/en-us/sql/relational-databases/system-functions/sys-fn-my-permissions-transact-sql?view=sql-server-ver17)
- [`SERVERPROPERTY`](https://learn.microsoft.com/en-us/sql/t-sql/functions/serverproperty-transact-sql?view=sql-server-ver17)

## 第一百五十七轮：CommitRetentionRecovery operator effective-permission 生产边界补全（2026-08-28，星期五）

本轮继续使用固定、可复核的 GitHub 快照，不把上游仓库当前 `main` 当作未冻结输入；本地 snapshot 的 `git rev-parse HEAD` 已复核为 LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5`、OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa`。

| 固定上游证据 | 可借鉴生产原则 | 本项目第 157 轮收紧 |
|---|---|---|
| [LangGraph Postgres checkpoint base](https://github.com/langchain-ai/langgraph/blob/bdb8a9c7a4aa1390af225f6a5d292e5088659bd5/libs/checkpoint-postgres/langgraph/checkpoint/postgres/base.py) | durable checkpoint/migration 是显式状态协议；恢复路径不能依赖调用者临时猜测数据库状态。 | Commit-retention recovery 在取得 source mutation lock、调用恢复 procedure 或接触 Git 前，先由数据库执行点证明 operator 的 identity、engine capability 与 effective-permission 合同。 |
| [SWE-agent trajectory persistence](https://github.com/SWE-agent/SWE-agent/blob/3ea751c087f32b16e039a2233dd6eefecef325d5/sweagent/agent/agents.py) | trajectory/history 适合解释和 replay，但不能替代外部资源 authority 与最小权限边界。 | CLI、stdout、审批 envelope 或 trajectory 不能证明 SQL principal 安全；只有 fail-closed preflight、durable SQL evidence 与真实 principal 注入测试可以建立恢复授权。 |
| [OpenHands architecture](https://github.com/OpenHands/OpenHands/blob/1a7130ce96331a4c645b36e42c25b7e92af555fa/docs/architecture.md) | agent、runtime/sandbox 与 automation backend 应分层，host access 只适合受信本地模式。 | operator、runtime、auditor、migration/DBA 继续分离；Production execution backend 仍强制 Docker，不能用 Host 或高权限 SQL identity 绕过恢复边界。 |

具体实现：

1. `SqlServerCommitRetentionRecoveryPermissionValidator` 的 identity row 现在同时采集 original/session login、database/current user、`EngineEdition`、LOGIN-scan capability 与 original server execution-context marker；original/session login 或 database/current user 为空、不一致、被 impersonate 时 fail closed。
2. engine capability 变成显式合同：`EngineEdition` `1/2/3/4/8` 必须对应 LOGIN/SERVER scan capability `1`，Azure SQL Database `EngineEdition=5` 必须对应 capability `0`；未知或不一致组合不再猜测兼容。`EngineEdition=5` 不执行 SERVER/LOGIN securable query，只执行 database-scope contract；logical server login、`loginmanager`、Microsoft Entra/external administrator 与 IAM 必须由部署审计独立复核。
3. 支持 SERVER scan 的 edition 新增 `sysadmin`、`securityadmin`、`serveradmin` 拒绝；同时拒绝 `CONTROL SERVER`、`ALTER ANY LOGIN`、`IMPERSONATE ANY LOGIN`、broad server metadata visibility，以及 `sys.fn_my_permissions(NULL, N'SERVER')` 返回的 `ALTER*`、`CREATE*`、`EXECUTE*` 与其他 elevated server mutation capability。
4. database/schema 权限合同补齐：database scope 拒绝 `CONTROL`、`ALTER`、`TAKE OWNERSHIP`、`ALTER ANY USER`、`ALTER ANY ROLE`、`CREATE USER`、`CREATE ROLE`；`agent` schema 拒绝 `VIEW DEFINITION`、`ALTER`、`CONTROL`、`TAKE OWNERSHIP`；database broad metadata visibility 也独立 fail closed。
5. impersonation 检查从 user-token 概括升级为逐 securable 验证：枚举每个可见 `USER::principal`，并在支持 LOGIN scan 的 edition 上枚举每个可见 `LOGIN::principal`；target 集合包含 certificate-mapped `C` 与 asymmetric-key-mapped `K` principal。`HAS_PERMS_BY_NAME` 的 USER/LOGIN target 使用裸 principal name，SERVER class securable 使用 `NULL`，避免错误 quoting/securable 参数造成假阴性或不确定结果。
6. parser 与 SQL 的 result-set/capability 分支保持完全一致：Azure SQL Database 分支过滤 SERVER rules 并要求空 server-role/login/server-metadata/server-mutation 结果集；任一缺失、多余、重复、shape drift 或未知 permission row 都 fail closed，而不是把不完整扫描解释为最小权限。
7. 新增的 opt-in SQL integration matrix 覆盖 minimal operator、database/server broad metadata visibility、`EXECUTE AS LOGIN`、`securityadmin`/`serveradmin`、certificate/asymmetric-key USER/LOGIN specific impersonation，并确认 specific impersonation 可见性不依赖 broad metadata grant。Integration project 通过 explicit assembly alias 隔离两个全局 `Program` 类型，避免测试项目因入口点名称碰撞失去可构建性。
8. README、Event Archive、LLM token ledger、deployment 与 runbook 的 Azure SQL Database 文档已统一为 `EngineEdition=5` database-scope-only 语义；CommitRetentionRecovery 运维合同同步列出 server roles、metadata visibility、privilege-management、specific USER/LOGIN impersonation 与 elevated server permission，避免实现已经 fail closed 而操作手册仍描述旧边界。

本轮除本日志外十一个变更文件的 SHA-256 为：

- `README.md`: `b8c52d1ef2a20870263b733cbd5f7e331eb2204ae7734bcecdaef84667b4a528`
- `docs/action-operation-journal-design.md`: `70e645caf79e303db73fb290dfffba9118cd6103adfd8a5eddf3b3b1b800f5d0`
- `docs/event-archive.md`: `9477214ab4b54801d99dae961e1cc526df97a24725f90f50642117aa8324f1b3`
- `docs/operations-runbook.md`: `fa40a98a10b5ebd4719260faf7bff09c978b2e79c90bd50dc190b938c1b0f315`
- `docs/production-deployment.md`: `d177fd0f36502b29404f9383109622909a7601e6fdea489bf09200047df34232`
- `tools/CodingAgent.CommitRetentionRecovery/README.md`: `bd4036996e86169325f05f6b1434ddf4efd75421a5f800157f79ca7156451613`
- `tools/CodingAgent.CommitRetentionRecovery/SqlServerCommitRetentionRecoveryPermissionValidator.cs`: `bcf4bab28ba79263c310622950051a48aa62f30105322f0d844a9f0365fc7d4d`
- `tests/CodingAgent.UnitTests/SqlServerCommitRetentionRecoveryPermissionValidatorTests.cs`: `6ec66dcee7dd40df30ce7b219db312db5eac5f892b4d404da8bd602f87b0fa01`
- `tests/CodingAgent.IntegrationTests/SqlServerCommitRetentionRecoveryPermissionValidatorSqlServerTests.cs`: `1e97497174121b7efdd98ab1ac120d9a129cb476797b6ead565bcb0832b3bf92`
- `tools/CodingAgent.CommitRetentionRecovery/CodingAgent.CommitRetentionRecovery.csproj`: `6c2ac4e2e2529e4ad062444a6f3007192296d4d410e76a206a2cbacc0a7c7bd9`
- `tests/CodingAgent.IntegrationTests/CodingAgent.IntegrationTests.csproj`: `902d3289421545288b59af4ed78cb866f79a273c74604a42af62ece4c7f0ead3`

最终 repository/local 严格串行质量门：format、Release build、Unit、Integration、Python、browser SSE、repository text hygiene、NuGet direct/transitive vulnerability audit、Replay、cleanup rollback、submission admission、release pushed-digest、protected Azure verifier、immutable Ubuntu snapshot、GitHub attestation CLI、Event Archive Restore artifact isolation、checksum-verified actionlint `1.7.12`、zizmor `1.29.0` 与 ShellCheck `0.11.0` 均通过。Release build 为 `0 warnings / 0 errors`；Unit 为 `2133 passed / 4 skipped / 0 failed`（`2137 total`）；Integration 为 `1413 passed / 430 skipped / 0 failed`（`1843 total`）；Python 为 `1219 ran / 30 skipped / 0 failed`；browser SSE 为 `20 passed / 0 failed`；repository text hygiene 为 `850 files`。定向 permission-validator Unit 为 `16 passed / 0 skipped / 0 failed`；定向 live SQL matrix 为 `0 passed / 7 skipped / 0 failed`，跳过原因是当前未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，不能计作 SQL Server 现场通过。

Event Archive Restore artifact 位于 `artifacts/event-archive-restore-round-157/`，包含 `56 files`、`27 libraries`，SQL SHA-256 为 `6119104a2022f9f87a601d578547136ceaf19e5bd0ebd93dd2d3c3d8dfa3b9fd`，artifact isolation 已通过。当前 Windows 主机没有 Bash，因此不能声称执行了原生 `bash -n`；checksum-verified ShellCheck 已完成五个 Bash 文件的静态分析。

本轮独立 Kubernetes Windows manifest/schema/render/security artifact Gate attempt `commit-retention-permissions-20260828-13c9c5ac35b54f65a24f04c0560f9440` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`；固定 schema bundle 为 `9 schemas`、`1612671 bytes`，manifest SHA-256 为 `b22c1f9b5440e809d374549ec2fdeca213e31285e7e169276878852ecb4cfdff`。该证据证明 production manifest contract、base/Azure Key Vault overlay render、strict schema 与 security lint，不是实际 Kubernetes API/admission、Ingress、LoadBalancer、多 replica、RWX 或故障恢复验收。

当前主机没有 Docker CLI，也未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`。因此尚未完成 SQL Server 2022/Azure SQL Database 上的 operator permission matrix、`EngineEdition=5` contained SQL/Microsoft Entra identity、Docker durable lifecycle/image、真实 Kubernetes、多 replica、Worker kill/failover、SQL HA/failover/network partition、长期 soak 与 RTO/RPO 验证。fake、local、static 或 skipped 证据不得冒充生产接受。

下一优先级仍是可执行 live acceptance：在隔离 SQL Server 2022 与 Azure SQL Database 环境运行本轮新增的 operator principal matrix，并把 Docker image digest、Kubernetes admission/runtime、故障注入和长期 soak 的不可变 evidence 接入 release gate。在这些外部环境证据完成前，成熟度保持 `repository/local contract passed; live production acceptance pending`。Production execution backend 必须是 Docker，Host 仅限本地开发，local recovery publisher 永不受信。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

官方参考：

- [SQL Server metadata visibility configuration](https://learn.microsoft.com/en-us/sql/relational-databases/security/metadata-visibility-configuration?view=sql-server-ver17)
- [`sys.server_principals`](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-server-principals-transact-sql?view=sql-server-ver17)
- [`sys.database_principals`](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-database-principals-transact-sql?view=sql-server-ver17)
- [`HAS_PERMS_BY_NAME`](https://learn.microsoft.com/en-us/sql/t-sql/functions/has-perms-by-name-transact-sql?view=sql-server-ver17)
- [`sys.fn_my_permissions`](https://learn.microsoft.com/en-us/sql/relational-databases/system-functions/sys-fn-my-permissions-transact-sql?view=sql-server-ver17)
- [`SERVERPROPERTY`](https://learn.microsoft.com/en-us/sql/t-sql/functions/serverproperty-transact-sql?view=sql-server-ver17)

## 第一百五十八轮：CommitRetentionRecovery effective-role token 完整性与验证协议 fail-closed（2026-08-28，星期五）

本轮继续以可复核的固定 GitHub 快照做设计对照，而不是追随远端浮动分支：LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5`、OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa`。LangGraph 的 durable checkpoint/Postgres migration、SWE-agent 的 trajectory/history/environment-state 分离、OpenHands 的 Agent Server/runtime/sandbox 与 Docker runtime 隔离，继续支持“持久状态是版本化协议、观测记录不是 mutation authority、生产执行与宿主工作区必须隔离”的方向；但三者都不能替代本项目 SQL Server effective-role token、Git expected-OID compare-delete、source lock、恢复 ledger 或目标环境 admission/runtime 验收。

固定上游定点：

- [LangGraph Postgres checkpointer migration](https://github.com/langchain-ai/langgraph/blob/bdb8a9c7a4aa1390af225f6a5d292e5088659bd5/libs/checkpoint-postgres/langgraph/checkpoint/postgres/base.py)
- [SWE-agent trajectory implementation](https://github.com/SWE-agent/SWE-agent/blob/3ea751c087f32b16e039a2233dd6eefecef325d5/sweagent/agent/agents.py)
- [OpenHands architecture](https://github.com/OpenHands/OpenHands/blob/1a7130ce96331a4c645b36e42c25b7e92af555fa/docs/architecture.md)

### 第 158 轮生产合同强化

1. `SqlServerCommitRetentionRecoveryPermissionValidator` 不再只判断若干已知高权限角色。它读取 `sys.user_token` 的完整 `DATABASE ROLE` effective token，数据库角色 exact allowlist 只能是 `public` 与 `coding_agent_commit_retention_operator`；在支持 SERVER scan 的 edition 上，再读取 `sys.login_token` 的完整 `SERVER ROLE` effective token，server role exact allowlist 只能是 `public`。额外的 fixed、user-defined、nested 或未来新增角色即使尚未暴露已知 permission，也一律 fail closed。
2. `sys.login_token` 保持 EngineEdition-aware 动态 SQL 隔离：SQL Server editions `1/2/3/4/8` 才解析并执行 SERVER-token scan；Azure SQL Database `EngineEdition=5` 返回协议规定的空 result set，不把不适用的查询静态嵌入其执行路径。该分支只表示当前验证能力边界，不表示 Azure SQL Database 不存在 server-level identity 风险。
3. database/server token result set 增加行级完整性合同：`principal_id` 必须非负、唯一且严格递增；role name 必须非空且唯一；`usage` 必须精确为 `GRANT OR DENY`；实际行数必须与 exact allowlist 完全相等。缺失、重复、乱序、未知、空值或其他 malformed 行全部拒绝，防止驱动、查询或协议漂移被误判为最小权限成立。
4. permission validation command 使用显式 `60` 秒 `CommandTimeout`。外层 Kubernetes Job 的 `activeDeadlineSeconds: 600`、工作流 timeout 和进程 cancellation 仍是独立边界，数据库命令 timeout 不能替代容器级 hard deadline。
5. `InvalidCastException`、`InvalidOperationException`、`IndexOutOfRangeException` 与 `SqlNullValueException` 现在统一映射为 `OperatorPermissionValidationIndeterminate`。错误消息只报告“unreadable or invalid result protocol”，不泄漏底层字段值或驱动细节；列数、列名、字段类型或 NULLability 漂移不能退化成泛化 database-open 失败，更不能继续进入 ref compare-delete。
6. live SQL integration fixture 的销毁改为数据库侧与 `master`/server 侧分别 best-effort：删除 database role/user 失败后仍继续删除 server role/login，反向亦然；全部失败最终以 `AggregateException` 汇总。若身份创建本身失败且清理也失败，异常同时保留 creation 与 cleanup 两类根因，避免测试主体泄漏掩盖原始错误。

本轮新增/扩展的定向合同包括 exact role-token allowlist、重复 principal ID、重复 role、非法 usage、空 role、严格排序、精确 row count、额外 database/server role、Azure 空 SERVER-token result set、显式 `CommandTimeout=60` 和 indeterminate failure mapping。定向 Unit 为 `21 passed / 0 skipped / 0 failed`；定向 live SQL matrix 为 `0 passed / 10 skipped / 0 failed`。这 `10` 个 skipped 的唯一事实是当前未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，绝不能记作 SQL Server 现场通过。

### 第 158 轮完整串行门禁与不可变证据

Repository/local 严格串行 Gate 已通过：

- `dotnet format --verify-no-changes` passed；Release build `0 warnings / 0 errors`；
- Unit `2138 passed / 4 skipped / 0 failed`，`2142 total`；
- Integration `1413 passed / 433 skipped / 0 failed`，`1846 total`；
- Python `1219 ran / 30 skipped / 0 failed`；browser SSE `20 passed / 0 failed`；
- repository text hygiene `850 files`；NuGet direct/transitive vulnerability audit 无发现；
- Replay contract、cleanup rollback、submission admission control、release pushed-digest、protected Azure release verifier、immutable Ubuntu snapshot、GitHub attestation CLI（6 个 workflow、9 次 verifier invocation）均通过；
- checksum-verified `actionlint 1.7.12`、`zizmor 1.29.0` 和 `ShellCheck 0.11.0` 通过；actionlint/zizmor 覆盖 6 个 workflow，ShellCheck 静态分析 5 个 Bash 脚本且无发现。

Event Archive Restore artifact 位于 `artifacts/event-archive-restore-round-158/`：`56 files`、`27 libraries`，SQL SHA-256 为 `6119104a2022f9f87a601d578547136ceaf19e5bd0ebd93dd2d3c3d8dfa3b9fd`，artifact isolation passed；目录包含 `published-help.txt`、`validation-report.json`、`sql/event-archive-restore-target.sql` 及其 `.sha256`。

本轮独立 Kubernetes Windows manifest/schema/render/security artifact Gate 使用全新 attempt `commit-retention-role-tokens-20260828-d03a78478e2d4ce6918dc3b08b46516e`，已 finalize 为 `state=passed`、`files=7`、Kubernetes `1.36.0`。固定 schema bundle 为 `9 schemas`、`1612671 bytes`，manifest SHA-256 为 `b22c1f9b5440e809d374549ec2fdeca213e31285e7e169276878852ecb4cfdff`。`artifacts/kubernetes/gate-status.json` 固定了每个证据文件的长度与 SHA-256。该结果只证明本地 Windows 上的 production manifest contract、base/Azure Key Vault overlay render、strict schema 和 security lint，不是实际 Kubernetes API/admission、Ingress、LoadBalancer、多 replica、RWX、节点终止或故障恢复验收。

第 158 轮关键文件 SHA-256：

- `tools/CodingAgent.CommitRetentionRecovery/SqlServerCommitRetentionRecoveryPermissionValidator.cs`: `ff17926099111a37f6f7fb07c8735cf501b37eabc991517b4c97183b0cd6fe99`
- `tests/CodingAgent.UnitTests/SqlServerCommitRetentionRecoveryPermissionValidatorTests.cs`: `598b7af711e690c553ebb7e437233255e2edc93b1a6b59d044839119f810e879`
- `tests/CodingAgent.IntegrationTests/SqlServerCommitRetentionRecoveryPermissionValidatorSqlServerTests.cs`: `a238659875826ed9162ab3794e64a3477e4da506b52cc7b8e663937bb9ff8004`
- `tools/CodingAgent.CommitRetentionRecovery/README.md`: `34062ca68d613d3080035e424128a466f675d4ea3cf7df7600dbe2ed7cd6bcc3`
- `docs/production-deployment.md`: `4f96a3b0567e3ad28011db215b57e72afd00ad15f6264a2ffddc3b961399fe2d`
- `docs/operations-runbook.md`: `04f5fc82e375803eb7943a51427f88e01814500b5fd2976773ba68add832287c`

### 生产接受边界

当前主机没有 Docker CLI，未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，也没有原生 Bash。因此本轮不能形成 Docker image/durable lifecycle、SQL Server 2022/Azure SQL effective-role token matrix 或原生 `bash -n` 证据；ShellCheck 只能声明 checksum-verified 静态分析通过。Production execution backend 必须是 Docker，Host 仅限受信本地开发，skipped/static/fake/local evidence 均不得冒充生产接受。

正式签署仍需在隔离 SQL Server 2022 与 Azure SQL Database 上运行 exact operator role-token/permission/impersonation matrix，覆盖 SQL login、contained SQL user、Microsoft Entra identity、嵌套角色、查询超时、result-protocol drift 与清理失败；并保存 Docker pushed image digest、真实 Kubernetes admission/runtime、多 replica、共享 RWX、Worker kill/failover、SQL HA/network partition、长期 soak、RTO/RPO 的不可变证据。在这些外部证据进入 protected release gate 前，成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

官方 SQL 参考：

- [`sys.user_token`](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-user-token-transact-sql?view=sql-server-ver17)
- [`sys.login_token`](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-login-token-transact-sql?view=sql-server-ver17)

## 第一百五十九轮：Command-approval operator effective-permission authority 与真实隔离 identity（2026-08-28，星期五）

### 固定 GitHub 对照

本轮在原有冻结快照 LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5`、OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa` 之外，增加两个固定提交：

- OpenHands Software Agent SDK `611629e6999ad398dc49c761721eefe18d5e6bd9`：明确区分本机 workspace 与 Agent Server 管理的 Docker/Kubernetes ephemeral workspace。可借鉴 execution plane 与 control plane 分层，但 Agent Server 的 local file persistence 和面向开发/测试/轻量部署的边界不能替代本项目 SQL authority、durable ledger 或生产恢复验收。
- Gemini CLI `5411f113cafae26161b4969b0237b8e1e024e2c2`：Trusted Folders 在不受信 workspace 禁用 workspace settings、`.env`、extension management、auto-accept、MCP 和 custom commands；sandbox expansion 是每次运行的显式提权，tool sandbox 默认限制在 workspace 且外部 mount 默认只读。可借鉴 fail-closed workspace admission 与最小 mount，但 headless trust bypass 或 sandbox 本身不能替代 protected inventory、SQL effective permission 和 live acceptance。

参考：

- [OpenHands Software Agent SDK fixed commit](https://github.com/OpenHands/software-agent-sdk/commit/611629e6999ad398dc49c761721eefe18d5e6bd9)
- [OpenHands Software Agent SDK README](https://github.com/OpenHands/software-agent-sdk/blob/611629e6999ad398dc49c761721eefe18d5e6bd9/README.md)
- [OpenHands Agent Server README](https://github.com/OpenHands/software-agent-sdk/blob/611629e6999ad398dc49c761721eefe18d5e6bd9/openhands-agent-server/openhands/agent_server/README.md)
- [Gemini CLI fixed commit](https://github.com/google-gemini/gemini-cli/commit/5411f113cafae26161b4969b0237b8e1e024e2c2)
- [Gemini CLI trusted folders](https://github.com/google-gemini/gemini-cli/blob/5411f113cafae26161b4969b0237b8e1e024e2c2/docs/cli/trusted-folders.md)
- [Gemini CLI sandbox](https://github.com/google-gemini/gemini-cli/blob/5411f113cafae26161b4969b0237b8e1e024e2c2/docs/cli/sandbox.md)

### 本项目新增生产合同

`SqlServerCommandApprovalOperatorPermissionValidator` 不再用 known-forbidden role blacklist 证明隔离，而是把 effective-role token exact allowlist 作为 authority：database 仅允许 `public` + `coding_agent_command_approval_operator`；支持 SERVER scan 时 server 仅允许 `public`。`EngineEdition` 只接受 `1/2/3/4/8` + capability `1`，或 Azure SQL Database `5` + capability `0`；未知组合 fail closed，Azure SQL Database 返回空 SERVER/LOGIN 扫描结果。

验证命令显式 `CommandTimeout=60`，并实施严格八结果集协议：identity、database roles、server roles、permission manifest、database impersonation、login impersonation、metadata visibility、elevated server permissions。role token 要求非负、唯一、严格递增 principal ID，唯一非空 role name，usage 精确为 `GRANT OR DENY` 和精确 row count。permission manifest 要求 RuleId、ordinal、securable/class、permission、scope、ExpectedGranted、EffectiveGranted 与总行数全部逐项一致；SQL/schema/type/null/order/result protocol drift 统一映射为脱敏 `Indeterminate`。

Permission authority 要求四个 reviewed operator procedures 的 `EXECUTE`，同时拒绝 database/schema/server broad mutation、broad metadata visibility、额外 fixed/custom/nested role、USER/LOGIN impersonation（包含 certificate/asymmetric-key principal）、forbidden procedure `EXECUTE`、七张 command-approval/job protected table 的 table/column data permission、required procedure grant 缺失与 execution-context drift。

Live SQL fixture 现在创建独立随机 SQL LOGIN/USER、仅加入 operator role、设置 `Pooling=false`，admin connection 仅做 setup/mutation/cleanup，validator 始终由隔离 identity 自己运行。新增 allowlist-controlled database/schema/server grant 与 fixed-server-role mutation helper，server role 使用参数化 `@RoleName` + SQL `QUOTENAME`，测试辅助命令 timeout 为 30 秒。

### 定向验证与当前边界

定向 Integration Gate：`25 passed / 18 skipped / 0 failed`（`43 total`）；build 为 `0 warnings / 0 errors`。`18` 个 skip 全因未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，不能描述为 SQL Server 现场通过。本轮完整串行 Gate 与第 159 轮不可变 artifact 将在最终 bytes 固定后另行记录，不能预填或沿用第 158 轮数字。

当前主机缺少 Docker CLI、`CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 和原生 Bash。Production backend 必须是 Docker，Host 仅限受信本地开发；skipped/static/fake/local evidence 均不得冒充真实 SQL Server/Azure SQL、Docker durable lifecycle、Kubernetes admission/runtime、多 replica/RWX、故障注入、长期 soak 或生产签署。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 第 159 轮完整串行门禁与不可变证据

最终 repository/local Gate 严格串行执行并归档到 `artifacts/command-approval-operator-permission-round-159/`：

- `dotnet format` 与 `dotnet format --verify-no-changes` 通过；Release build `0 warnings / 0 errors`；
- Unit `2138 passed / 4 skipped / 0 failed`（`2142 total`）；
- Integration `1431 passed / 443 skipped / 0 failed`（`1874 total`）；
- Python `1219 ran / 30 skipped / 0 failed`；browser SSE `20 passed / 0 failed`；
- repository text hygiene `851 files`；NuGet direct/transitive vulnerability audit 无发现；
- Replay contract、cleanup rollback、submission admission control、release pushed-digest、protected Azure release verifier、immutable Ubuntu snapshot 与 GitHub attestation CLI（`6` 个 workflow、`9` 次 verifier invocation）通过；
- checksum-verified actionlint `1.7.12`、zizmor `1.29.0` 和 ShellCheck `0.11.0` 通过；actionlint/zizmor 覆盖 `6` 个 workflow，ShellCheck 覆盖 `5` 个 Bash 脚本。当前 Windows 主机没有 Bash，因此没有执行原生 `bash -n`，只能声明 checksum-verified ShellCheck parse/static analysis 通过。

首次 Python invocation 直接使用 `python -m unittest discover`，因未指定仓库实际测试根 `tools/ci/tests` 而发现 `0` 个测试并以 exit `5` 失败；该原始失败保留在 `06-python-tests.log`，随后使用 workflow 的 exact command `python -m unittest discover -s tools/ci/tests -p 'test_*.py'` 完成上述 `1219` 项结果，未把零测试伪装为通过。Kubernetes evidence copy 后首次调用 verifier 时使用了不存在的 `--artifact-directory` 参数，CLI 在读取证据前拒绝；失败被保留，随后以受支持的 attempt-bound 命令复核原始 artifact 并对复制件做逐文件 length/SHA-256 比对。

Event Archive Restore artifact 位于 `artifacts/event-archive-restore-round-159/`：`56 files`、`27 libraries`，SQL SHA-256 为 `6119104a2022f9f87a601d578547136ceaf19e5bd0ebd93dd2d3c3d8dfa3b9fd`，artifact isolation passed；包含 `published-help.txt`、`validation-report.json`、目标 SQL 与独立 `.sha256`。

本轮全新 Kubernetes Windows manifest/schema/render/security attempt `command-approval-operator-permission-round159-20260828-61b9234a55f14322b55e35c4cc079599` 已 finalize 为 `state=passed`、`files=7`、Kubernetes `1.36.0`。固定 schema bundle 为 `9 schemas`、`1612671 bytes`，manifest SHA-256 为 `b22c1f9b5440e809d374549ec2fdeca213e31285e7e169276878852ecb4cfdff`。verified source 与 round-159 copy 共 `8` 个实际文件逐文件 length/SHA-256 一致；该证据只证明本地 Windows production manifest、base/Azure Key Vault overlay render、strict schema 和 security lint，不是目标 Kubernetes API/admission、Ingress/LB、多 replica、RWX、节点终止或故障恢复验收。

最终关键文件和 evidence 文件的 lowercase SHA-256、长度、工具版本、门禁计数及环境缺口写入 `artifacts/command-approval-operator-permission-round-159/critical-file-sha256.json`、`critical-file-sha256.txt` 与 `round-summary.json`。这些 manifest 在本段写入后的最终 bytes 上生成，不覆盖第 158 轮 artifact。

### 第 159 轮生产接受边界

截至 2026-08-28，当前主机没有 Docker CLI、未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`、也没有原生 Bash。因此 `443` 个 Integration skip 中的 live SQL、Docker、Kubernetes/云身份等 opt-in 场景不能计为通过；本轮新增 validator 的 `18` 个 live SQL skip 同样只证明 test inventory 存在。Production execution backend 必须是 Docker，Host 仅限受信本地开发，skipped/static/fake/local evidence 均不得冒充生产接受。

正式签署仍需在隔离 SQL Server 2022 与 Azure SQL Database 上执行 exact operator role-token/permission/impersonation matrix，并保留 Docker pushed image digest、真实 Kubernetes admission/runtime、多 replica、共享 RWX、Worker kill/failover、SQL HA/network partition、长期 soak 与 RTO/RPO 不可变证据。在这些外部证据进入 protected release gate 前，成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-28 第 160 轮：runtime SQL exact-role 与 effective-permission authority

### 固定快照

本轮继续使用本地只读研究快照 `F:\kakou\.tmp-github-research-20260827`，不以移动分支或最新标签作为设计证据：

- OpenHands Software Agent SDK `611629e6999ad398dc49c761721eefe18d5e6bd9`；
- Gemini CLI `5411f113cafae26161b4969b0237b8e1e024e2c2`；
- LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`；
- SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5`；
- OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa`。

固定 commit 允许把上游设计观察与本项目变更绑定到可重放 bytes；它不代表这些 commit 是上游当前最新版本，也不把上游测试或安全声明继承为本项目生产证据。

### 可借鉴原则与本项目 authority 边界

| 上游固定对照 | 可借鉴原则 | 本项目第 160 轮采用方式 | 不能替代的生产 authority |
|---|---|---|---|
| OpenHands Software Agent SDK | local workspace 与 Agent Server 管理的 Docker/Kubernetes ephemeral workspace 分层 | Production backend 继续要求 Docker，Host 仅限受信本地开发；runtime SQL identity 与 execution workspace 分开 | SQL exact-role/effective-permission Gate、durable job ledger、protected release 与 live SQL/Kubernetes 验收 |
| Gemini CLI | trusted folders fail closed；sandbox expansion 必须显式；workspace 外 mount 默认受限 | 未知 identity/engine/result protocol 一律 `Indeterminate` 并阻止 startup；不提供生产 bypass | 数据库 effective grants、nested roles、ownership chaining、USER/LOGIN impersonation与 catalog drift |
| LangGraph | checkpoint schema/version 和 durable replay 是显式协议 | SQL validator 把八结果集、列/type/null/order/count 和 permission manifest ordinal 当成版本化协议 | checkpoint 不能授权 SQL/Git mutation，也不能证明当前 principal 的 effective permission |
| SWE-agent | trajectory/history 支持解释和诊断 | `Contract` 与 `Indeterminate` 稳定分类，日志仅保留脱敏 code/error number | trajectory/log 不是 capability token，不能把未知权限状态升级为 allow |
| OpenHands | frontend/control/runtime/sandbox 分层 | admin 只做 fixture setup/mutation/cleanup；随机独立 runtime LOGIN/USER 自己执行 validator | session/runtime 分层不能代替 exact role graph、permission manifest、protected workflow 与现场 acceptance |

本轮核心结论是：agent framework 常见的 sandbox、workspace、checkpoint 和 trajectory 解决的是 containment、state 和 explainability；它们通常不提供本项目所需的 SQL Server effective-permission authority。正式 runtime 必须在真实 connection 上证明 database roles 精确为 `public + coding_agent_runtime`，适用时 server roles 精确为 `public`，并证明没有 broad mutation、metadata visibility、USER/LOGIN impersonation、elevated server permission、forbidden procedure 或受保护表 table/column permission。

### 严格协议与 fail-closed 分类

`SqlServerRuntimePermissionValidator` 固定 `CommandTimeout=60`，只接受八结果集：identity、database roles、server roles、permission manifest、USER impersonation、LOGIN impersonation、broad metadata visibility、elevated server permissions。`EngineEdition` 只接受 `1/2/3/4/8` + capability `1` 或 Azure SQL Database `5` + capability `0`；Azure 分支保留空 server/LOGIN result set。

Role principal ID 必须非负、唯一、严格递增；role name 必须非空唯一；usage 必须精确为 `GRANT OR DENY`。Permission manifest 通过显式 ordinal 逐项绑定 RuleId、securable、class、permission、scope、ExpectedGranted 与 EffectiveGranted。duplicate、reorder、tamper、truncate、null、非法 bit、列 drift 或结果集 drift 均不能降级通过。

确定的权限越界映射为 `Contract`，连接/SQL/timeout/engine/protocol 无法确证映射为 `Indeterminate`；两者都 fail closed。SQL error 只暴露 number。这个分类比把所有异常压成一般 startup failure 更利于处置，但分类本身仍不是授权；只有 exact manifest 通过才是 allow。

### Live fixture、门禁与证据边界

真实 SQL fixture 已改为独立随机 SQL LOGIN/USER、仅加入 runtime role、`Pooling=false`；admin 只做 setup、单一 mutation 和 cleanup。本地定向 Gate 为 `31 passed / 19 skipped / 0 failed`（`50 total`）。`19` 个 skip 仅表示未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`。

完整 repository/local Gate 为 Release build `0 warnings / 0 errors`、Unit `2138 passed / 4 skipped`、Integration `1439 passed / 443 skipped`、Python `1219 ran / 30 skipped`、browser SSE `20 passed`、NuGet direct/transitive vulnerability findings `0`；7 个 production validators、GitHub attestation CLI（`6` workflows / `9` invocations）、actionlint `1.7.12`、zizmor `1.29.0`、ShellCheck `0.11.0` 通过。Kubernetes attempt `runtime-sql-identity-round160-20260828-306fc2e2e8ce4bd0b64a4ca465cbbf6a` 只证明本地 rendered/static contract。

Event Archive Restore artifact 为 `56 files / 27 libraries`；首次 hygiene 因 `published-help.txt` 为 CRLF 失败，原始失败被保留，规范化为 UTF-8 no BOM/LF-only 后复验通过。生产证据要求不可变记录失败与修复链，不能只保留最终绿色结论。

当前主机没有 Docker CLI、SQL master connection 和原生 Bash。真实 SQL Server 2022/Azure SQL Database 的 role/permission/impersonation/protocol matrix、Docker durable lifecycle、Kubernetes API/admission、多 replica/RWX、Worker kill/failover、SQL HA/network partition 与长期 soak 尚未执行。Production backend 必须是 Docker，Host 仅限受信本地开发；skipped/static/fake/local evidence 均不得冒充生产接受。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 第一百六十一轮：LLM reservation recovery operator runtime permission authority（2026-08-28，星期五）

本轮继续使用固定上游快照而不是移动分支：OpenHands Software Agent SDK `611629e6999ad398dc49c761721eefe18d5e6bd9`、Gemini CLI `5411f113cafae26161b4969b0237b8e1e024e2c2`、LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5` 与 OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa`。上游的 runtime/workspace 分层、trusted folders、sandbox expansion、durable checkpoint 与 trajectory 继续支持 containment、state durability 和 explainability，但不会证明当前 SQL operator 的 effective authority。

### 本轮生产差距与实现

此前 LLM token reservation recovery 的文档和 schema 已定义 dedicated operator，但 apply 连接本身没有像 runtime、command-approval operator 与 commit-retention recovery 那样，在 mutation 前重新证明 exact role/effective permission。第 161 轮补上这一 capability Gate：

- recovery connection 强制 `Pooling=false`、`ApplicationName=CodingAgent.LlmTokenReservationRecovery`；`OpenAsync` 后先验证、通过后才创建 procedure command；
- database roles 精确为 `public + coding_agent_llm_token_reservation_operator`，适用 edition 的 server roles 精确为 `public`；
- `EngineEdition` 仅接受 `1/2/3/4/8 + capability 1` 或 Azure SQL Database `5 + capability 0`，并绑定 `ORIGINAL_LOGIN/SUSER_SNAME` 与 `USER_NAME/CURRENT_USER`；
- 九结果集协议增加 `unexpected executable procedure inventory`，直接扫描 `sys.procedures` 和 effective `EXECUTE`，新增 `agent` procedure 不再依赖人工同步静态 blacklist；
- 拒绝 broad database/schema mutation、DDL、DML、EXECUTE、metadata visibility、USER/LOGIN/certificate/asymmetric-key impersonation、elevated server permission和四张 authority table 的 table/column permission；
- `Contract -> policy_error: OperatorPermissionContractViolation / exit 5`，`Indeterminate -> database_error: OperatorPermissionValidationIndeterminate / exit 6`，且不泄漏连接串、query 或原始 SQL message；
- mutation response 收紧为 exactly one result set、one row、`WasApplied bool / RecoveryId Guid / AppliedAt DateTimeOffset` 三列，主动检测额外数据和全部 schema/type/null/identity drift。

### 与上游原则的边界

| 固定对照 | 可借鉴原则 | 第 161 轮采用方式 | 仍需本项目 authority |
|---|---|---|---|
| OpenHands Software Agent SDK | local 与 server-managed ephemeral workspace 分层 | Production 仍限定 Docker，Host 仅本地开发；SQL recovery identity 与 workspace 隔离 | exact SQL role/effective permission、reviewed procedure、immutable ledger evidence |
| Gemini CLI | trusted folder fail closed、sandbox expansion 显式授权 | unknown engine/identity/result protocol 均为 `Indeterminate`，无生产 bypass | SQL role graph、impersonation、metadata visibility、column permission |
| LangGraph | checkpoint/versioned persistence 与 replay | 九结果集、manifest ordinal 和三列 mutation response 视为版本化协议 | checkpoint 不是 mutation capability，也不能证明当前 principal |
| SWE-agent | trajectory/history 用于诊断 | 稳定 code 和脱敏分类支持值班处置 | 日志/trajectory 不可升级为 allow 或替代 ledger reconciliation |
| OpenHands | frontend/control/runtime/sandbox 分层 | admin 只做 fixture setup/mutation/cleanup，operator 自身执行 validator | live SQL Server/Azure SQL、Docker/Kubernetes、HA/soak acceptance |

### 定向 Gate 与未完成验收

最终定向 Unit 为 `99 passed / 0 skipped / 0 failed`。新增 live SQL integration inventory `16` 项，覆盖 baseline、custom/nested database role、fixed/custom server role、broad database/schema/server grant、metadata visibility、execution-context drift、certificate/asymmetric-key impersonation、required procedure grant removal、unexpected procedure grant及 protected table/column permission；当前因未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 全部 skipped，结果为 `0 passed / 16 skipped / 0 failed`。这只能证明编译和 skip 合同，不能声称 live SQL 通过。

当前主机没有 Docker CLI、SQL master connection 和原生 Bash。Production execution backend 必须是 Docker，Host 仅限受信本地开发；真实 SQL Server 2022/Azure SQL Database matrix、pushed image digest、Kubernetes API/admission/runtime、多 replica/RWX、Worker kill/failover、SQL HA/network partition、backup/restore 与长期 soak 仍待外部环境不可变证据。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 第 161 轮完整 Gate 与证据边界

完整 repository/local Gate：Release build `0 warnings / 0 errors`；Unit `2171 passed / 4 skipped / 0 failed`；Integration `1439 passed / 459 skipped / 0 failed`；Python `1219 ran / 30 skipped / 0 failed`；browser SSE `20 passed / 0 failed`；JavaScript syntax `2 files passed`；NuGet direct/transitive vulnerability findings `0`。7 个 production validators、GitHub attestation CLI contract（`6 workflows / 9 invocations`）、checksum-pinned actionlint `1.7.12`、zizmor `1.29.0`（`42` 个 reviewed ignore）和 ShellCheck `0.11.0`（`5 files`）均通过；原生 `bash -n` 因 Bash 不可用未运行。

Windows Kubernetes attempt `llm-token-reservation-recovery-permission-round161-20260828-b9ad6477059041aa9b3e7c50a79c46bc` 为 `passed / declared files=7`，Kubernetes `1.36.0`，固定 schema bundle `9 schemas / 1612671 bytes`，manifest SHA-256 `b22c1f9b5440e809d374549ec2fdeca213e31285e7e169276878852ecb4cfdff`；它只证明 rendered/static manifest contract。Event Archive Restore artifact 为 `56 files / 27 libraries`，SQL SHA-256 `6119104a2022f9f87a601d578547136ceaf19e5bd0ebd93dd2d3c3d8dfa3b9fd`；首次 CRLF hygiene 失败和 LF-only 修复后的成功均作为不可变证据保留。

对照项目中的 sandbox、workspace、checkpoint、trajectory 与发布链原则不能把 `4` 个 Unit skip、`459` 个 Integration skip、`16` 个 live SQL skip、static manifest gate 或本地 artifact isolation 升格为 production acceptance。当前主机没有 Docker CLI、原生 Bash和 SQL master connection；目标 SQL Server/Azure SQL、Docker、Kubernetes runtime、HA/failover、network partition、backup/restore 与长期 soak 仍待外部证据。成熟度保持 `repository/local contract passed; live production acceptance pending`。

## 第一百六十二轮：LLM token reservation recovery protected publication 与 artifact custody（2026-08-28，星期五）

本轮继续使用固定 commit 而不是移动 branch 做可重放对照：LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`、OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5`，并保留 OpenHands Software Agent SDK `611629e6999ad398dc49c761721eefe18d5e6bd9` 与 Gemini CLI `5411f113cafae26161b4969b0237b8e1e024e2c2` 的既有固定设计对照。它们提供了 job permission separation、短期 artifact coordination、sandbox/workspace 和 trajectory 分层原则，但没有替代本项目高权限 SQL recovery executable 的 exact payload、protected attestation 与 runtime approval authority。

固定上游定点：

- [LangGraph release workflow](https://github.com/langchain-ai/langgraph/blob/bdb8a9c7a4aa1390af225f6a5d292e5088659bd5/.github/workflows/release.yml)
- [OpenHands Docker workflow](https://github.com/OpenHands/OpenHands/blob/1a7130ce96331a4c645b36e42c25b7e92af555fa/.github/workflows/docker.yml)
- [SWE-agent pytest workflow](https://github.com/SWE-agent/SWE-agent/blob/3ea751c087f32b16e039a2233dd6eefecef325d5/.github/workflows/pytest.yaml)

### 固定对照与采用边界

| 固定对照 | 可借鉴生产原则 | 本轮采用 | 仍不能替代 |
|---|---|---|---|
| LangGraph release workflow | build 与高权限 publish job 分离，避免构建 dependency 接触 trusted-publishing 权限；upload/download action 使用 immutable commit pin | build job 只 `contents:read`；OIDC/attestation 权限只进入 protected publication job；action 全部 commit-pinned | 其 dist 下载按名称，不证明本项目 source artifact ID/digest、exact revalidation report、完整 subject set或 SQL mutation authority |
| OpenHands Docker workflow | 多架构 build 通过 1-day build-info artifact 协调，manifest job独立合并 | recovery staging 同样短期保存，发布 job独立消费 | pattern/merge artifact适合 build metadata，不适合高权限 executable；本轮禁止按 pattern/name 选择 source payload |
| SWE-agent pytest workflow | trajectory/log artifact 是诊断与复现材料 | 本项目继续把 CI evidence 与 operator authority 分离 | trajectory、workflow 绿灯或 generic evidence 不能授权 `Held -> Released` mutation |
| OpenHands SDK / Gemini CLI 固定设计对照 | server-managed workspace/sandbox 与 trusted-folder fail-closed | unknown file/dependency/reparse/identity drift 全部拒绝，Host 不进入 production apply | workspace trust不证明 publisher、artifact provenance、SQL role或 target runtime |

### 第 162 轮生产实现

`CodingAgent.LlmTokenReservationRecovery` 现在有专用 fail-closed artifact validator：publish payload 使用 exact reviewed relative-file allowlist和 exact deps library name/version/type closure；任何 apphost、配置/数据、sibling manifest、未知/额外 first-party file、API/Application/Infrastructure/Worker/EventArchive/EventRetention、ASP.NET/Semantic Kernel/OpenAI/OpenTelemetry dependency、duplicate JSON、noncanonical help、symlink/reparse point、hard link、stale report 或 bounds overflow均失败。与单纯 denylist 相比，SDK/TFM/package/layout 的任何变化都需要代码与 mutation tests 的显式 review。

`production-ci.yml` 新增完整两阶段 custody：全部 Gate 后的 default-branch push 上传 1-day staging artifact并导出 immutable ID/digest；`production-artifact` protected job按 ID下载且 digest mismatch fail closed，重新验证并要求 report exact 相等，生成 canonical `subjects.sha256` 和 in-toto predicate，创建 GitHub artifact attestation，解析 bundle 对齐完整 subject/predicate/identity，再用 checksum-pinned `/usr/local/bin/gh attestation verify` 验证 exact repository/workflow commit/predicate/source identity，最后上传 14-day attested publication。always cleanup 只按 immutable source artifact ID删除并接受 HTTP `204/404`。

artifact attestation 与 apply-time HMAC publisher attestation 保持正交：前者证明工具 bytes及发布 workflow，后者绑定某一 approval-envelope、RecoveryId、run/environment 和短时窗口。二者都不能替代 operator 自身的 SQL effective-permission Gate、stored procedure lock-time revalidation、immutable recovery ledger、digest-pinned Docker image或目标 Kubernetes/SQL live acceptance。

本地 workflow/validator/publication tests和 artifact isolation 只能证明 repository contract；GitHub protected environment reviewer/no-bypass、OIDC/Sigstore live issuance、GitHub API cleanup、pushed image digest、真实 recovery Job、SQL Server/Azure SQL和长期故障矩阵仍待现场证据。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


## Round 162 follow-up: production lessons applied and next gaps (2026-08-28)

The GitHub comparison was refreshed against fixed upstream source points rather than moving README claims. OpenHands Software Agent SDK demonstrates append-only event storage, lease generations and fail-closed confirmation policies; LangGraph documents checkpoint conformance, deterministic replay and bounded retry; SWE-ReX makes deployment lifecycle/startup failure/cleanup explicit; OpenHands Helm defaults illustrate why an upstream chart must not be treated as a hardened target profile.

- [OpenHands SDK EventLog](https://github.com/OpenHands/software-agent-sdk/blob/5d380a3b127e9ed932ed1eecba213ba175e17196/openhands-sdk/openhands/sdk/conversation/event_store.py)
- [OpenHands SDK confirmation policy](https://github.com/OpenHands/software-agent-sdk/blob/5d380a3b127e9ed932ed1eecba213ba175e17196/openhands-sdk/openhands/sdk/security/confirmation_policy.py)
- [LangGraph checkpoint conformance](https://github.com/langchain-ai/langgraph/blob/11ee185999b86bfea2d8c0e69cef9a5e37acf686/libs/checkpoint-conformance/README.md)
- [LangGraph bounded retry implementation](https://github.com/langchain-ai/langgraph/blob/11ee185999b86bfea2d8c0e69cef9a5e37acf686/libs/langgraph/langgraph/_internal/_retry.py)
- [SWE-ReX Docker deployment lifecycle](https://github.com/SWE-agent/SWE-ReX/blob/5c995c365dfb1fd5bc56fda688be5d8538f9931f/src/swerex/deployment/docker.py)
- [OpenHands Agent Canvas Helm values](https://github.com/OpenHands/OpenHands/blob/226a6d2e68ebd5c86e4f275a0f33ca25f1ee0878/helm/agent-canvas/values.yaml)

Round 162 converted those principles into executable local controls rather than prose only: stable file identity and complete-tree confirmation around the privileged recovery payload; nested reparse rejection; deterministic mutation tests; explicit side-effect-free CLI help contract; immutable failed-attempt preservation; mandatory `--no-restore` workflow validation; checksum-pinned workflow/shell linters; and a versioned Kubernetes render/schema/security evidence artifact.

At the close of Round 162, the comparison exposed concrete next work: a stable logical principal/tenant attached to API keys and durable Job/Conversation ownership, a physically separate operator HTTPS/mTLS listener and network path, Event Archive Restore stable-handle/reparse/hard-link/final-tree publication custody, and principal-scoped idempotency for production root submissions. The ownership item was completed at repository-contract level in Round 163 and the Event Archive Restore custody item in Round 166; the remaining items are still repository audit findings, not upstream requirements or accepted live controls.

Upstream source code cannot replace target evidence. The next meaningful production step is live SQL lease/fencing and unknown-outcome fault injection, real Docker effective OCI inspection, protected GitHub publication, and real Kubernetes admission/NetworkPolicy/multi-replica recovery. The conclusion remains `repository/local contract passed; live production acceptance pending`.

## Round 163 follow-up: stable API ownership and fail-closed migration (2026-08-28)

The next production gap identified in Round 162 is now implemented as a repository contract. Agent API credentials are complete scoped tuples with independent credential-instance identity and stable tenant/principal ownership. Jobs, job events, control/retry operations, conversations and idempotency namespaces are all authorized by the server-resolved owner. Current/next keys for the same owner share durable resources and the same principal rate-limit partition; cross-owner UUID access is indistinguishable from absence (`404`), while an authenticated owner lacking a required scope receives canonical `403`.

The implementation follows the same production principles seen in the fixed upstream references: OpenHands keeps conversation history behind an event-store abstraction and applies fail-closed confirmation policy; LangGraph makes checkpoint conformance and bounded retry explicit; SWE-ReX makes deployment lifecycle and cleanup states explicit. The repository does not copy their identity model. It converts those general lessons into local BOLA resistance, durable ownership, deterministic migration and mutation-tested deployment contracts.

- [OpenHands SDK EventLog](https://github.com/OpenHands/software-agent-sdk/blob/5d380a3b127e9ed932ed1eecba213ba175e17196/openhands-sdk/openhands/sdk/conversation/event_store.py)
- [OpenHands SDK confirmation policy](https://github.com/OpenHands/software-agent-sdk/blob/5d380a3b127e9ed932ed1eecba213ba175e17196/openhands-sdk/openhands/sdk/security/confirmation_policy.py)
- [LangGraph checkpoint conformance](https://github.com/langchain-ai/langgraph/blob/11ee185999b86bfea2d8c0e69cef9a5e37acf686/libs/checkpoint-conformance/README.md)
- [LangGraph bounded retry implementation](https://github.com/langchain-ai/langgraph/blob/11ee185999b86bfea2d8c0e69cef9a5e37acf686/libs/langgraph/langgraph/_internal/_retry.py)
- [SWE-ReX Docker deployment lifecycle](https://github.com/SWE-agent/SWE-ReX/blob/5c995c365dfb1fd5bc56fda688be5d8538f9931f/src/swerex/deployment/docker.py)

Legacy SQL ownership backfill is also fail closed. The Kubernetes migration Job accepts either both reviewed owner digests or neither, validates canonical lowercase SHA-256, creates a private mode-`0400` wrapper, sets both session-context values read-only, includes the canonical schema with `:r`, and runs exactly one `sqlcmd` process so the context survives every `GO`. Legacy JSON import likewise requires an explicit owner and preserves its source on failure. Static validator mutation tests reject optionality drift, missing Secret keys, uppercase digests, writable session context and direct schema execution that bypasses the wrapper.

At the close of Round 163, the next high-value gaps were: physically separating the operator HTTPS/mTLS listener and network path; applying stable-handle/reparse/hard-link/final-tree custody to Event Archive Restore publication; requiring principal-scoped idempotency keys for every production root submission; and completing live SQL/Kubernetes multi-replica acceptance. Round 166 completed the Event Archive Restore item at repository-contract level only. The other audit findings and all live acceptance remain open. Current maturity remains `repository/local contract passed; live production acceptance pending`.

## 第一百六十六轮：Event Archive Restore stable-handle 与 publication custody parity（2026-08-28，星期五）

本轮继续把“同类 Agent 的生产实践”与“本轮具体安全原语”分开。OpenHands、LangGraph、SWE-agent/SWE-ReX 等固定快照仍用于 sandbox、workspace、trajectory、checkpoint 与 deployment lifecycle 的 Agent 架构对照；但 Event Archive Restore 的剩余缺口是文件系统竞态和受保护 attestation publication，最直接的上游设计证据来自 Kubernetes、CPython、GitHub Actions attestation 与 Sigstore/cosign。所有链接固定到 review 时 commit，避免把移动 branch 当作可重放证据。

固定上游定点：

- [Kubernetes AtomicWriter at `ea5295928cf0ac8cbd7614830beaa257781fb516`](https://github.com/kubernetes/kubernetes/blob/ea5295928cf0ac8cbd7614830beaa257781fb516/pkg/volume/util/atomic_writer.go)
- [CPython `tempfile.py` at `683ef4082d374eb26c1ead33f8fd989eeadc742d`](https://github.com/python/cpython/blob/683ef4082d374eb26c1ead33f8fd989eeadc742d/Lib/tempfile.py)
- [CPython `os.py` at `683ef4082d374eb26c1ead33f8fd989eeadc742d`](https://github.com/python/cpython/blob/683ef4082d374eb26c1ead33f8fd989eeadc742d/Lib/os.py)
- [CPython `posixmodule.c` at `683ef4082d374eb26c1ead33f8fd989eeadc742d`](https://github.com/python/cpython/blob/683ef4082d374eb26c1ead33f8fd989eeadc742d/Modules/posixmodule.c)
- [GitHub `actions/attest` at `ab2fdc2ff8ddb030039960e2163481153ea0e03d`](https://github.com/actions/attest/blob/ab2fdc2ff8ddb030039960e2163481153ea0e03d/README.md)
- [Sigstore cosign at `58aae9e112fa1de80594eed34667e920ac4d4a3b`](https://github.com/sigstore/cosign/blob/58aae9e112fa1de80594eed34667e920ac4d4a3b/README.md)

| 固定对照 | 可借鉴原则 | 本轮本地实现 | 不可越界的结论 |
|---|---|---|---|
| Kubernetes AtomicWriter | projected volume 可通过 timestamp directory 与 `..data` symlink target 切换；caller 还必须自己处理并发语义 | publication/artifact root 和所有 nested entries 拒绝 symlink、Windows reparse/junction；runbook 禁止在 projected `..data` tree 中校验 | Atomic rename/symlink projection 不是本项目受信快照，也不能证明 payload 未被并发替换 |
| CPython `tempfile`/`os`/`posixmodule` | `O_CREAT|O_EXCL`、可用时 `O_NOFOLLOW`，以及 `lstat/open/fstat`、`st_nlink`、Windows file attributes 提供构建 race-resistant control 的原语 | report/publication output write-once；pre-open/opened/post-read/path-after identity；hard-link/reparse 拒绝 | CPython 暴露原语不等于自动获得事务文件系统或跨平台完全相同语义 |
| `actions/attest` | attestation 把 named subject digest 与 typed predicate 绑定，支持 checksum manifest/custom predicate，并输出 bundle/ID/URL | exact subject manifest、strict predicate、bundle/predicate/subject set 结构校验和 protected publisher job | 本地 helper 不签名；`signatureVerifiedByPublicationScript=false` 明确要求独立 GitHub CLI/consumer trust verification |
| Sigstore/cosign | verification 必须约束 expected identity/issuer，bundle 可携带离线验证材料；artifact 应按 digest 引用 | workflow identity/source digest/predicate type 固定，final consumer 重新验证 | README 示例不是目标 GitHub environment、OIDC、transparency log、registry 或 consumer 的现场验收 |

本轮实现把 Event Archive Restore artifact validator 与 publication helper 提升到与已完成 LLM recovery custody 相同的威胁模型：strict JSON duplicate/non-finite/type rejection；physical directory、reparse、hard-link 与 special-file rejection；bounded inventory；稳定句柄读取和 identity binding；最终完整树确认；`O_EXCL` write-once report/publication。新增 mutation tests 实际制造 read-window identity drift、enumeration 后替换、final-tree mutation、并发 output 占位、Windows reparse metadata、hard link、JSON coercion、attestation ID 类型漂移和 top-level/tree alias。C# workflow contract 固定源码原语与 mutation inventory，Python CI 实际执行测试而不是只检查字符串。

上游源码只是设计参考。它不能把本地主机、synthetic mutation、静态 workflow 或 skipped live tests 升格为受保护 GitHub publication、真实 Sigstore issuance、Docker/Kubernetes/SQL 运行时、HA/failover、backup/restore 或 soak acceptance。Event Archive Restore stable-handle/publication custody 已在 repository/local contract 层完成；剩余高价值 backlog 是 physically separate operator HTTPS/mTLS plane、所有 production root submission 的 principal-scoped idempotency，以及 live SQL/Kubernetes multi-replica acceptance。结论保持 `repository/local contract passed; live production acceptance pending`。

本轮最终 repository/local Gate：Artifact mutation `23 tests / 1 skipped`，publication mutation `24 tests / 2 skipped`，C# workflow contract `17 passed`；format 与 warning-free Release build 通过；Unit `2175 passed / 4 skipped`；Integration `1481 passed / 482 skipped`；Python `1356 ran / 32 skipped`；browser SSE `20 passed`；JavaScript syntax `2 files`；NuGet direct/transitive findings `0`。8 个 production validators、actionlint `1.7.12`、zizmor `1.29.0`（`44` 个 reviewed ignore）、ShellCheck `0.11.0` 和 Windows Kubernetes `1.36.0` static attempt `298d8c2f1cdb435dbec215ba322448e9` 通过；Round 160–165 evidence inventory 重新验签通过。原生 Bash、Docker CLI、SQL master connection 和 live protected publication/runtime 仍不可用，因此结论保持 `repository/local contract passed; live production acceptance pending`。

## 第一百六十七轮：Agent approve/reject principal-scoped durable idempotency 与 SQL metadata 防篡改（2026-08-28，星期五）

### 固定 GitHub 源码快照

本轮继续采用“独立实现、语义对标”，固定到可复核的 commit 和源码行，不把上游项目名称当作本项目生产能力证明：

- Temporal API [`4369aa1181ff557e03000e890ea37b1238859804`](https://github.com/temporalio/api/commit/4369aa1181ff557e03000e890ea37b1238859804)：[`StartWorkflowExecutionRequest`](https://github.com/temporalio/api/blob/4369aa1181ff557e03000e890ea37b1238859804/temporal/api/workflowservice/v1/request_response.proto#L147-L173) 将业务 `workflow_id`、调用方 `identity` 和唯一 `request_id` 分开；[`CreateWorkerDeploymentVersionRequest`](https://github.com/temporalio/api/blob/4369aa1181ff557e03000e890ea37b1238859804/temporal/api/workflowservice/v1/request_response.proto#L2728-L2744) 明确同一 request ID 重试为 successful no-op，而同一 deployment/build 使用不同 request ID 是 error。可对标原则是稳定请求身份、exact replay 和同业务资源冲突必须分流，而不是把所有重复请求都吞成成功。
- LangGraph [`11ee185999b86bfea2d8c0e69cef9a5e37acf686`](https://github.com/langchain-ai/langgraph/commit/11ee185999b86bfea2d8c0e69cef9a5e37acf686)：[`BaseCheckpointSaver`](https://github.com/langchain-ai/langgraph/blob/11ee185999b86bfea2d8c0e69cef9a5e37acf686/libs/checkpoint/langgraph/checkpoint/base/__init__.py#L182-L201) 把 `thread_id` 定义为 checkpoint 存取主键；PostgreSQL saver 的 [`checkpoints`](https://github.com/langchain-ai/langgraph/blob/11ee185999b86bfea2d8c0e69cef9a5e37acf686/libs/checkpoint-postgres/langgraph/checkpoint/postgres/base.py#L48-L75) 使用 `(thread_id, checkpoint_ns, checkpoint_id)` 等复合主键；conformance test [`test_put_multiple_threads_isolated`](https://github.com/langchain-ai/langgraph/blob/11ee185999b86bfea2d8c0e69cef9a5e37acf686/libs/checkpoint-conformance/langgraph/checkpoint/conformance/spec/test_put.py#L188-L210) 要求不同 `thread_id` 不互相干扰。其 [`THREAT_MODEL.md`](https://github.com/langchain-ai/langgraph/blob/11ee185999b86bfea2d8c0e69cef9a5e37acf686/.github/THREAT_MODEL.md#L420-L438) 同时明确：只凭可猜测 `thread_id` 会产生跨会话访问，授权必须由应用层实施。可对标原则是 durable identity 必须和 owner/authorization authority 绑定，不能只依赖裸 JobId 或客户端可见 key。
- OpenHands [`f26d734a848297d8dcf460b0bb739174e76511f0`](https://github.com/All-Hands-AI/OpenHands/commit/f26d734a848297d8dcf460b0bb739174e76511f0)：前端 [`use-event-store.ts`](https://github.com/All-Hands-AI/OpenHands/blob/f26d734a848297d8dcf460b0bb739174e76511f0/src/stores/use-event-store.ts#L55-L107) 使用 `eventIds` 做 O(1) 重复检测，[`addEvents`](https://github.com/All-Hands-AI/OpenHands/blob/f26d734a848297d8dcf460b0bb739174e76511f0/src/stores/use-event-store.ts#L153-L208) 合并初始历史和向前分页后重新排序；[`AppConversationStartRequest`](https://github.com/All-Hands-AI/OpenHands/blob/f26d734a848297d8dcf460b0bb739174e76511f0/src/api/conversation-service/agent-server-conversation-service.types.ts#L65-L70) 记录既有 conversation 可在 sandbox 回收后从 durable event store 恢复。证据边界必须分开：`use-event-store.ts` 只是 UI projection 去重，不是后端 durable transaction；durable resume 只由 conversation service 合同支持。
- Microsoft AutoGen [`027ecf0a379bcc1d09956d46d12d44a3ad9cee14`](https://github.com/microsoft/autogen/commit/027ecf0a379bcc1d09956d46d12d44a3ad9cee14)：[`AgentProxy`](https://github.com/microsoft/autogen/blob/027ecf0a379bcc1d09956d46d12d44a3ad9cee14/dotnet/src/Microsoft.AutoGen/Contracts/AgentProxy.cs#L36-L71) 要求 message ID 唯一并推荐 UUID，同时暴露 Agent state save/load；Python runtime 的 [`save_state` / `load_state`](https://github.com/microsoft/autogen/blob/027ecf0a379bcc1d09956d46d12d44a3ad9cee14/python/packages/autogen-core/src/autogen_core/_agent_runtime.py#L217-L233) 覆盖整个 hosted runtime；Orleans [`StateManager`](https://github.com/microsoft/autogen/blob/027ecf0a379bcc1d09956d46d12d44a3ad9cee14/dotnet/src/Microsoft.AutoGen/RuntimeGateway.Grpc/Services/Orleans/StateManager.cs#L8-L72) 串行化并合并持久化写入，避免多个 outstanding write 造成 ETag 冲突；production hosting 在缺少 [`Orleans:CosmosDBConnectionString`](https://github.com/microsoft/autogen/blob/027ecf0a379bcc1d09956d46d12d44a3ad9cee14/dotnet/src/Microsoft.AutoGen/RuntimeGateway.Grpc/Services/Orleans/OrleansRuntimeHostingExtenions.cs#L24-L75) 时 fail closed。可对标原则是生产持久化不能静默退化为内存、写入竞争要由 authority 边界收敛。

### 本项目独立实现与冲突语义

本项目没有引入上述框架，而是在现有 ASP.NET Core + SQL Server authority 中独立实现：

1. Production API 启动必须满足 `AgentApi:RequireIdempotencyKeyForMutations=true`。approve/reject 使用 `Idempotency-Key`，先按 tenant/principal 和独立 domain separator 生成 principal-scoped key digest；request digest 固定包含 schema version、tenant digest、principal digest、JobId、`approve|reject` 以及 approve 的 effective integration mode。相同明文 key 被不同 principal 使用不会映射到同一 durable identity。
2. `agent.SubmitAgentJobDecision` 是唯一允许首次绑定 `DecisionIdempotencyKeyHash` 与 `DecisionIdempotencyRequestHash` 的 SQL 原子边界。事务先对唯一 key index 做 `UPDLOCK,HOLDLOCK`，再对 owner-scoped Job 行做锁定 compare-and-set，返回 `Submitted`、`ExactReplay`、`NotFound`、`DecisionConflict` 或 `IdempotencyConflict`。同 key + 同 owner + 同 Job + 同 fingerprint 才是 exact replay；同 key 改 action/mode/Job/owner 是 idempotency conflict；Job 已有不同决定、已取消、状态不再待审或存在有效 lease 是 decision conflict。
3. HTTP 映射保持可判定：非法/缺失 production key 为 `400`；key 被不同请求复用为 `409`；任务已有不同决定为独立 `409`；durable idempotency authority 不可用为 `503`。成功首提和 exact replay 都返回权威 snapshot，并通过 `Idempotency-Replayed: false|true` 区分。
4. SQL decision metadata 现在是 write-once security metadata。普通新建 Save 不能预带；已存在 Job 不能增加、删除或修改；leased Save 必须 null-safe 精确匹配；合法 File → SQL legacy import 仍可保留有效 digest。SQL tamper 检测错误号保持 `51048`。
5. 旧的 `TrySubmitDecisionAsync` 与 `TryBeginDecisionAsync` 在打开 SQL 连接前拒绝任何调用方携带的 decision metadata，并且各自 UPDATE 增加 `DecisionIdempotencyKeyHash IS NULL` 与 `DecisionIdempotencyRequestHash IS NULL`。即使异常恢复把记录状态改回 `AwaitingApproval`，已绑定 durable decision identity 的行也不能从 legacy mutation boundary 被重新决定。

### 本地验证与生产边界

新增 pre-connection 和 source-contract 定向验证覆盖 legacy 两入口 fail-closed、数据库防御谓词以及 metadata 只能由原子 `SubmitDecisionAsync` 写入；定向结果为 `6 passed / 0 failed / 0 skipped`，扩展 decision/idempotency 结果为 `9 passed / 6 skipped / 0 failed`。这 `6` 个 skipped 全因当前主机未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，不能描述为真实 SQL Server 行为已通过。

固定上游源码只提供设计对照，不能替代本项目目标 SQL Server/Azure SQL 上的并发 exact replay/conflict、跨 principal 隔离、schema drift、HA/failover、多 replica takeover 和 backup/restore 证据。

### 第 167 轮完整 Gate 与可复核 artifact

- `dotnet format --verify-no-changes` 通过；Release build 为 `0 warnings / 0 errors`。
- Unit 为 `2179 passed / 4 skipped / 0 failed`（`2183 total`）；Integration 为 `1504 passed / 503 skipped / 0 failed`（`2007 total`）；Python 为 `1356 ran / 32 skipped / 0 failed`。
- Browser SSE 为 `20 passed / 0 failed`，并对 `wwwroot/sse-event-contract.js`、`wwwroot/app.js` 完成 JavaScript syntax 检查。首次错误引用不存在的 `wwwroot/sse-reconnect.js` 的日志仍保留；它是编排错误，不是实现失败。
- NuGet vulnerability audit 覆盖 `23` 个项目，direct/transitive findings 为 `0`；replay、cleanup rollback、submission admission、release digest、Azure verifier、GitHub attestation CLI、Ubuntu snapshot、Kubernetes contract 共 `8 / 8` production validators 通过。
- actionlint `1.7.12` 验证 `6` 个 workflow，zizmor `1.29.0` 通过并保留 `44` 个 reviewed ignore，ShellCheck `0.11.0` 验证 `5` 个 Bash 与 `1` 个 POSIX sh；当前主机没有原生 Bash，因此没有把未执行的 `bash -n` 写成通过。
- Windows Kubernetes static attempt `round167-20260828-ea50d78d4d5947e4858be6bb923e446c` 为 `state=passed`，Kubernetes `1.36.0`，`7` 个 declared payload 加 `gate-status.json` 共复制 `8` 个文件且 hash verification 通过。该证据只覆盖本地 render、strict schema 与 security lint。
- Round 160–166 七轮 sealed inventory 重新按 SHA-256 验证通过且没有改写；封存前 repository text hygiene 为 `875 files passed`。过宽 decision/idempotency filter 的 `7 passed / 9 skipped` attempt 与修正后的 `9 passed / 6 skipped / 0 failed` 都保留，以区分编排错误和权威结果。

完整 repository Gate 与 Round 167 可校验 artifact 只能证明本地合同。`4` 个 Unit skip、`503` 个 Integration skip、`32` 个 Python skip、`6` 个 targeted live-SQL skip、静态 Kubernetes、静态 shell lint 与本地 validator 都不得进入 live signoff；成熟度保持 `repository/local contract passed; live production acceptance pending`。

## 第一百六十八轮：SQL decision response conformance 与 fail-closed schema drift

本轮固定上游提交并只抽取设计原则：Temporal API `4369aa1181ff557e03000e890ea37b1238859804` 使用 typed request/response 与显式 `request_id`、`conflict_token`；LangGraph `11ee185999b86bfea2d8c0e69cef9a5e37acf686` 提供生产导向的 checkpoint conformance suite，并核对 exact checkpoint identity/metadata；AutoGen `027ecf0a379bcc1d09956d46d12d44a3ad9cee14` 在 `load_state` 前调用 `AssistantAgentState.model_validate`；OpenHands `f26d734a848297d8dcf460b0bb739174e76511f0` 记录长运行 agent server 按 tool name 缓存 schema 并拒绝冲突的重新注册。

本地独立实现把同一原则落到 SQL 决策边界：

1. `SubmitDecisionOnceAsync` 改用 reader，不再接受 `ExecuteScalarAsync`/`Convert.ToInt32` 的宽松转换。
2. 响应必须是 exactly one result set / row / column，列名大小写敏感地等于 `Disposition`，CLR type 为 `Int32`，非 NULL，且数值属于五态 enum。
3. malformed/unknown 响应在 event insert 和 transaction commit 之前 fail closed 并 rollback。
4. `agent.SubmitAgentJobDecision` 的四个出口都返回显式具名 `int Disposition`，startup schema validator 固定这些片段。
5. 专用 conformance matrix 与 source-order contract 把协议形状、类型、cardinality、domain 和副作用顺序作为可测试合同。

这不是复制 Temporal、LangGraph、AutoGen 或 OpenHands 的代码；上游源码也不能替代本项目真实 SQL Server/Azure SQL、权限、并发、HA、Docker/Kubernetes 与 release digest 验收。固定口径仍为“独立实现、语义对标”和 `repository/local contract passed; live production acceptance pending`。

### Round 168 本地证据与上游边界

本地完整 Gate：decision response conformance `21/0/0`；schema validator `37 passed / 49 skipped / 0 failed`；Release build `0 warnings / 0 errors`；Unit `2179/4/0`；Integration `1522/503/0`；Python `1356 ran / 32 skipped / 0 failed`；browser SSE `20/0`；NuGet `23 projects / 0 findings`；production validators `8/8`；workflow/security/shell static gates 通过；Kubernetes static attempt `round168-20260829-7fce2f7c5cbc477eb9acc304bc5f9ce6` 通过；Round 160–167 inventory 完整性通过；repository text hygiene 为 `876 files passed`。

`49` 个 schema-validator skip 和完整 Integration 中的 SQL skip 都源自未配置的 live SQL 环境，不能借上游项目、fake reader 或 source-contract 补成 live acceptance。Temporal、LangGraph、AutoGen、OpenHands 的固定源码只支持“外部持久化/运行边界应有显式、可测试、fail-closed 协议”这一设计结论。最终口径继续是“独立实现、语义对标”和 `repository/local contract passed; live production acceptance pending`。

## 第一百六十九轮：SQL mutation response conformance 与 cancellation commit atomicity（2026-08-29，星期六）

### 固定 GitHub 对照

| 固定源码快照 | 可借鉴原则 | Round 169 独立实现 | 不可替代的本项目 authority |
|---|---|---|---|
| Temporal API `4369aa1181ff557e03000e890ea37b1238859804` | mutation identity/concurrency 用 `request_id`、`conflict_token` 等 typed field 明示 | cancellation response 固定 named typed fields，并校验 receipt/disposition/status 关系 | SQL owner scope、idempotency ledger、outer transaction 与 exact procedure exits |
| LangGraph `11ee185999b86bfea2d8c0e69cef9a5e37acf686` | `SerializerProtocol` 与 checkpoint conformance 建立明确 round-trip 边界 | result set/row/column/name/order/CLR type/null/domain/extra data 全部严格验证 | SQL Server driver type、transaction nesting、schema validator 与 migration authority |
| AutoGen `027ecf0a379bcc1d09956d46d12d44a3ad9cee14` | persisted state 在应用前 model validation | approval/cancellation 响应在 event insert/commit 前验证 | Job/approval/cancellation 领域不变量与 rollback 责任 |
| OpenHands `f26d734a848297d8dcf460b0bb739174e76511f0` | 长运行 server 遇到 schema conflict 拒绝继续 | startup 与 runtime 都拒绝 response schema drift | deployed procedure definition、exact release digest 与 live SQL evidence |

采用方式固定为“独立实现、语义对标”。没有复制上游代码，也不把上游项目的生产经验当成本仓库验收。

### 本轮生产修复

1. cancellation acknowledgement 从 scalar/`Convert.ToBoolean` 改为 `DbDataReader` 严格一列协议，只接受非 NULL `Boolean CanAcknowledge`，并拒绝额外行/result set。
2. command approval suspension 固定五列 typed receipt，拒绝空 GUID、非法时间线和所有 shape/type/null 漂移；验证发生在事件写入与 transaction commit 之前。
3. cancellation 固定 `Accepted/Disposition/RequestId/JobStatus/JobUpdatedAt` 五列协议，拒绝未知 disposition/status、Accepted 不一致、空 receipt 及 NotFound metadata 污染。
4. cancellation 增加 caller-owned outer SQL transaction。procedure 内层 `COMMIT` 不再产生最终物理提交；只有完整响应验证成功才调用 outer `CommitAsync`，malformed response 进入 rollback。
5. startup validator 固定三个 procedure 的结果变量 SQL 类型和 aliases，避免 deployment drift 被宽松转换隐藏。

该修复缩小了 mutation 已提交但客户端无法安全解释响应的窗口；它不消除 commit acknowledgement 丢失或 failover unknown-outcome，生产仍依赖 principal-scoped durable idempotency 与只读 reconciliation。

### 证据与边界

定向测试覆盖合法值、列数/名称/顺序/CLR type、空/多行、NULL、额外 result set、空 GUID、非法时间线、四 cancellation disposition、未知 status/disposition、跨字段矛盾、transaction/commit/rollback source contract 和 SQL aliases。当前没有 live SQL master connection，相关 integration 仍会 skip；DataTableReader 与 source-contract 不能证明真实 SQL Server/Azure SQL transaction/driver 行为。

生产配置保持 `AgentApi:RequireIdempotencyKeyForMutations=true`、`AgentJobs=SqlServer`、`AgentExecution=Docker`，Host 仅 trusted local development/dry-run。Docker、目标 Kubernetes、多副本、HA/failover、backup/restore、protected release 与 soak 仍待绑定 exact digest 的 live evidence，因此成熟度仍为 `repository/local contract passed; live production acceptance pending`。

### Round 169 本地 Gate 与不可提升边界

严格 mutation response class 为 `50 passed / 0 skipped / 0 failed`，decision response class 为 `17 / 0 / 0`，schema validator 为 `37 passed / 50 skipped / 0 failed`，三类合计 `104 / 50 / 0`。完整 Release build `0 warnings / 0 errors`；Unit `2179 / 4 / 0`；Integration `1572 / 504 / 0`；Python `1356 ran / 32 skipped / 0 failed`；browser SSE `20 / 0`；NuGet `23 projects / 0 findings`；production validators `8 / 8`。actionlint `1.7.12`、zizmor `1.29.0`（`44` reviewed ignore）和 ShellCheck `0.11.0` 均通过。

Windows Kubernetes static attempt `round169-20260829-d2ee2699c2244d3f922fa6b5c6abebf1` 为 `passed`，`7` 个 declared payload 加 `gate-status.json` 共 `8` 个文件并复核 SHA-256；Round 160–168 九轮 inventory 完整性通过；repository text hygiene 为 `877 files passed`。`50` 个 targeted SQL skip、完整 Integration/Python skip、Docker/Bash/live SQL/目标 Kubernetes 缺失均保持显式，任何本地 Gate 都不得提升为 live production acceptance。

## 第一百七十轮：SQL lease lifecycle response conformance 与 claim commit atomicity（2026-08-29，星期六）

### 固定 GitHub 对照

| 固定源码快照 | 可借鉴原则 | Round 170 独立实现 | 不可替代的本项目 authority |
|---|---|---|---|
| Temporal API [`4369aa1181ff557e03000e890ea37b1238859804`](https://github.com/temporalio/api/blob/4369aa1181ff557e03000e890ea37b1238859804/temporal/api/workflowservice/v1/request_response.proto#L544-L631) | Activity claim 显式返回唯一 `task_token`、attempt/timing/heartbeat context；heartbeat 回传 token 并接收 cancellation state | claim receipt 显式携带 Job/owner/previous-current fence/issued-expiry/cancellation context，renewal 绑定同一 owner/token | SQL owner hash、Job state machine、fencing successor、lease duration、outer transaction 与 reconciliation |
| LangGraph [`11ee185999b86bfea2d8c0e69cef9a5e37acf686`](https://github.com/langchain-ai/langgraph/blob/11ee185999b86bfea2d8c0e69cef9a5e37acf686/libs/checkpoint-postgres/langgraph/checkpoint/postgres/__init__.py#L321-L345) | checkpoint blob 与 metadata 在一个 cursor boundary 写入 | claim mutation、response validation、snapshot/event materialization 与 commit 放进同一 transaction | SQL Server locks、driver result protocol、lease ownership 和 exact commit order |
| LangGraph [`11ee185999b86bfea2d8c0e69cef9a5e37acf686`](https://github.com/langchain-ai/langgraph/blob/11ee185999b86bfea2d8c0e69cef9a5e37acf686/libs/checkpoint-postgres/langgraph/checkpoint/postgres/__init__.py#L404-L439) | cursor 使用被序列化，pipeline 不可用时显式退回 transaction context | 所有 lease mutation 使用 caller-owned transaction，不允许 autocommit claim 后再解释 response | transaction isolation、SQL failover unknown-outcome、deadlock retry 与 fencing policy |
| AutoGen [`027ecf0a379bcc1d09956d46d12d44a3ad9cee14`](https://github.com/microsoft/autogen/blob/027ecf0a379bcc1d09956d46d12d44a3ad9cee14/dotnet/src/Microsoft.AutoGen/RuntimeGateway.Grpc/Services/Orleans/StateManager.cs#L8-L72) | durable state write 串行/合并，保持单一 outstanding write 并避免 ETag race | 不再把 scalar/coercion 当 lease authority；依赖事件只在完整 receipt 验证后发布 | SQL fencing token、snapshot invariant、event insertion 与 rollback responsibility |
| OpenHands [`f26d734a848297d8dcf460b0bb739174e76511f0`](https://github.com/All-Hands-AI/OpenHands/blob/f26d734a848297d8dcf460b0bb739174e76511f0/src/api/agent-server-adapter.ts#L1147-L1151) | 长运行 server 对冲突 schema re-registration fail closed | claim/renew/save 全部拒绝 shape/type/null/cardinality/result-set drift | deployed SQL text、target driver、trigger behavior 和 exact release digest |

采用方式固定为“独立实现、语义对标”。固定上游只支持设计方向，不能替代本项目 production acceptance。

### 本轮生产修复

1. normal claim、decision begin 与 decision recovery 三条 SQL 都返回 14 列具名 typed receipt；新增 `deleted.FencingToken AS PreviousFencingToken` 与 `CAST(@Now AS datetimeoffset(7)) AS LeaseIssuedAt`。
2. claim parser 要求 exact response shape、零或一行、单一 result set、canonical owner/idempotency hashes、合法 status/lineage、正向精确 fencing successor 和有效时间线；caller context 继续绑定 Job/owner/status，并要求 exact millisecond lifetime。
3. renewal 从单值结果升级为 7 列 receipt，严格绑定 JobId、LeaseOwner、FencingToken、lease execution status、SQL renewal time、expiry 和 cancellation；context validation 在 commit 前完成。
4. leased save 从单 Boolean 升级为 6 列 receipt，绑定 snapshot Job/status、fencing token、release/retain owner disposition、monotonic cancellation 与 `Saved=true`；parser/context validation 均在 event insertion 和 commit 前。
5. claim、renew、save 统一 caller-owned transaction。claim 只有在 receipt/context 和 lease materialization 全部成功后提交；所有异常进入 rollback。

### 证据与边界

严格 lease response class 为 `94/0/0`；lease+mutation+decision+store 组合为 `171 passed / 79 skipped / 0 failed`；manager/approval/decision 组合为 `210 passed / 32 skipped / 0 failed`。format verification 通过，Release build `0 warnings / 0 errors`。所有 live SQL dependent case 都因未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 明确 skip。

DataTableReader/source-contract 可证明本仓库 parser 与 source ordering，但不能证明目标 SQL Server/Azure SQL 的 `OUTPUT deleted/inserted` metadata、trigger 结果、datetimeoffset 精度、嵌套 transaction、commit acknowledgement、网络中断或 HA/failover。Docker、目标 Kubernetes、多副本 fencing、backup/restore、protected release 与 soak 也仍待 live evidence。

生产配置保持 `AgentApi:RequireIdempotencyKeyForMutations=true`、`AgentJobs=SqlServer`、`AgentExecution=Docker`，Host 仅 trusted local development/dry-run。最终口径保持 `repository/local contract passed; live production acceptance pending`。

### Round 170 完整 Gate 与纠错结论

最终本地基线为：lease response class `94/0/0`；lease+mutation+decision+store `171/79/0`；manager/approval/decision `210/32/0`；Unit `2179/4/0`；Integration `1666/504/0`；Python `1356 ran / 32 skipped / 0 failed`；browser JavaScript `20/0`；NuGet `23 project reports / 0 findings`；production validators `8/8`。actionlint `1.7.12`、zizmor `1.29.0`（`0` findings、`44` reviewed ignores）、ShellCheck `0.11.0`、Windows Kubernetes static attempt `round170-20260829-ea04b30763e543d0899435f8ee43ed70`、Round 160–169 十轮 sealed evidence integrity、`878` files repository text hygiene、final format 和 Release build `0 warnings / 0 errors` 全部通过。

本轮没有掩盖失败尝试：最初四个完整 Gate 因错误使用 `Tee-Object -LiteralPath` 根本没有执行；Python 首次真实全套又因刚追加的四份文档各含单个 CRLF 而失败，production validator 逐步定位 operations/deployment 文档。统一成 UTF-8 no BOM、LF-only 后，两类 Gate 均完整复跑成功。上游固定源码只是设计证据；SQL-dependent skips、Docker/Bash/target Kubernetes 缺失和 commit-acknowledgement unknown outcome 仍是 live boundary，因此结论保持 `repository/local contract passed; live production acceptance pending`。

## 第一百七十一轮：SQL source-mutation project-lock 严格响应协议与有界获取（2026-08-29，星期六）

本轮采用“独立实现、语义对标”，以固定 commit 的官方 SQL 文档和 GitHub 主仓源码作为设计输入，不复制其算法，也不把上游测试结果当成本项目生产验收。

固定上游定点：

- Microsoft SQL docs [`35c75852679833d542342564ad577bf3e8cfb086`](https://github.com/MicrosoftDocs/sql-docs/blob/35c75852679833d542342564ad577bf3e8cfb086/docs/relational-databases/system-stored-procedures/sp-getapplock-transact-sql.md)：`@LockTimeout` 为毫秒 `int`，`-1` 表示永久等待，acquire documented code 为 `0/1/-1/-2/-3/-999`。
- Microsoft SQL docs [`sp_releaseapplock`](https://github.com/MicrosoftDocs/sql-docs/blob/35c75852679833d542342564ad577bf3e8cfb086/docs/relational-databases/system-stored-procedures/sp-releaseapplock-transact-sql.md) 与 [`APPLOCK_MODE`](https://github.com/MicrosoftDocs/sql-docs/blob/35c75852679833d542342564ad577bf3e8cfb086/docs/t-sql/functions/applock-mode-transact-sql.md)：release documented receipt 为 `0/-999`，mode token 包括 canonical `Exclusive` 与 `NoLock`。
- Hangfire [`1d4778c23410b365b5f9ce35458202efe0b0f3ea`](https://github.com/HangfireIO/Hangfire/blob/1d4778c23410b365b5f9ce35458202efe0b0f3ea/src/Hangfire.SqlServer/SqlServerDistributedLock.cs)：finite server lock timeout、ADO timeout margin、session/connection loss即锁丢失。
- Quartz.NET [`ec050ea700c664eb194baef3559a54f0e1a9e5c6`](https://github.com/quartznet/quartznet/blob/ec050ea700c664eb194baef3559a54f0e1a9e5c6/src/Quartz/Impl/AdoJobStore/UpdateRowLockHandler.cs)：有界 retry 与 exact affected-row cardinality。
- DistributedLock [`8007a8686909be235dc339564adca4a0673843bb`](https://github.com/madelson/DistributedLock/blob/8007a8686909be235dc339564adca4a0673843bb/src/DistributedLock.SqlServer/SqlApplicationLock.cs)：typed millisecond timeout、documented return-code mapping 与 cancellation ambiguity 后的 defensive release。

### 本轮生产实现

1. 新增 `SourceMutationLock:SqlAcquireTimeoutSeconds`，默认/生产值 `30`，启动、健康检查、provider constructor 都限制 `1..300`；传给 `sp_getapplock` 的是 typed `SqlDbType.Int` milliseconds，ADO command 只增加 15 秒有限 safety margin。
2. acquire、ownership probe、release 从 scalar/coercion 改为 strict `DbDataReader` protocol：exact 列数/名称/顺序/CLR type、非 NULL、exact one row、exact one result set，尾随结果集也拒绝。
3. acquire 只接受 documented success `0/1`，未知 positive value 不前向猜测为成功；acquire/probe mode 必须 ordinal exact `Exclusive`。release 只接受 `0`，并要求 post-release mode ordinal exact `NoLock`。
4. protocol drift、documented failure、未知 code、大小写/空格 drift、schema/type/cardinality drift 全部 fail closed；probe drift 统一转换为 `ProjectLockLeaseLostException`。
5. 专用 non-pooled SQL session 的无条件关闭仍是最终释放保险；即使显式 release response validation 失败，也不得遗留 session-scoped lock。
6. 新增 SQL-free `DataTableReader` mutation matrix，覆盖 documented/undocumented code、列/类型/NULL/行/result-set/mode drift；live SQL case 继续要求外部 SQL fixture。

### 边界

本地 parser/source-contract、启动与健康测试可以证明仓库内 contract，但不能证明目标 SQL Server/Azure SQL 的实际 metadata、权限、deadlock/cancellation timing、网络断连、release acknowledgement、HA/failover 或长时间争用。Docker、目标 Kubernetes、多 Worker/RWX 与真实发布链仍待现场验收。生产配置保持 `AgentApi:RequireIdempotencyKeyForMutations=true`、`AgentJobs=SqlServer`、`AgentExecution=Docker`，Host 仅 trusted local development/dry-run。

成熟度结论保持：`repository/local contract passed; live production acceptance pending`。

## 第一百七十二轮：SQL project-lock callback isolation 与 bounded lease-loss signalling（2026-08-29，星期六）

本轮继续采用“独立实现、语义对标”。固定 GitHub 源码只用于建立 cancellation、ownership 与生命周期语义，不复制实现，也不把上游仓库状态当成本项目验收。

### 固定 GitHub 对照

| 固定源码快照 | 可借鉴原则 | Round 172 独立实现 | 不可替代的本项目 authority |
|---|---|---|---|
| dotnet/runtime [`d2ea726dd3d8faad797755c9fbb1ff15226e25f0`](https://github.com/dotnet/runtime/blob/d2ea726dd3d8faad797755c9fbb1ff15226e25f0/src/libraries/System.Private.CoreLib/src/System/Threading/CancellationTokenSource.cs#L291-L355) | `Cancel()` inline 执行 callback；`CancelAsync()` 同步转换 cancellation state、异步执行已有 callback，并以返回 task 表示 settlement/fault | public notification 使用 `CancelAsync()`；callback task fault 显式观察；未结算时延迟 CTS disposal | SQL lease state、ownership probe、dedicated session cleanup、application-lock release 与 source mutation fail-closed |
| temporalio/sdk-dotnet [`e1d3e42f5ccc5a934bc76a9d3ece0713b89aabcd`](https://github.com/temporalio/sdk-dotnet/blob/e1d3e42f5ccc5a934bc76a9d3ece0713b89aabcd/src/Temporalio/Bridge/CancellationToken.cs#L8-L56) | external-to-internal cancellation 单向绑定；释放时先解除 registration，再释放内部资源 | internal operational lifetime 与 public notification 分权，cleanup ownership 不交给 consumer | SQL command gate、probe interruption、monitor settlement 与 session close order |
| dotnet/aspnetcore [`8c1a406592b06b954acac509fa4725ca560b2e53`](https://github.com/dotnet/aspnetcore/blob/8c1a406592b06b954acac509fa4725ca560b2e53/src/Hosting/Hosting/src/Internal/ApplicationLifetime.cs#L18-L90) | 明确展示 synchronous public cancellation 是一种会等待 callback 的生命周期合同选择 | SQL fail-safe 路径选择相反合同：consumer callback 不能阻塞 connection-loss dispatch 或 cleanup | Worker SQL liveness、锁接管 SLO、driver timeout、HA/failover 与 incident policy |

### 本轮生产实现

1. 旧 `_leaseLifetime.Token` 同时承担内部取消和公共通知，任何 consumer blocking callback 都会卡在 synchronous `Cancel()`，使 `_monitorStop`、release 和 session close 失去执行机会。新增有界 baseline 在旧实现上稳定于 `500ms` 超时失败。
2. 新 `_operationalLifetime` 从不暴露，只用于 caller/internal linked cancellation、command gate、ownership probe、monitor 和 lease-loss classification。
3. `LeaseLossNotificationController` 缓存公共 token，调用 `CancelAsync()` 后不等待 callback；task fault 由 `OnlyOnFaulted` continuation 显式观察。
4. lease cleanup 完成后，callback task 已结算则立即释放 notification CTS，未结算则挂接 settlement continuation；永久阻塞 callback 只保留自己的 notification resource，不再持有 SQL cleanup custody。
5. lifecycle matrix 覆盖 connection-loss、direct dispose、在途 probe、blocking callback、immediate/late callback failure、重复 loss、并发 dispose 和单次 release/session disposal，当前为 `13 passed / 0 skipped / 0 failed`。

### 边界

固定 runtime 源码与 fake-session race 证明语义和 repository contract，不证明真实 SQL Server/Azure SQL provider callback、network abort、driver cancellation、线程池饥饿、lock takeover 或 HA/failover。生产仍固定 `AgentApi:RequireIdempotencyKeyForMutations=true`、`AgentJobs=SqlServer`、`AgentExecution=Docker`，Host 仅 trusted local development/dry-run。成熟度保持 `repository/local contract passed; live production acceptance pending`。


### Round 172 固定对照后的完整本地 Gate
权威复跑结果：targeted SQL project-lock `84 passed / 4 skipped / 0 failed`；Unit `2179 passed / 4 skipped / 0 failed`；Integration `1739 passed / 504 skipped / 0 failed`；Python CI `1358 ran / 32 skipped / 0 failed`；browser JavaScript 为 `2` 个 `node --check` 文件和 `20 passed / 0 failed`。NuGet direct/transitive audit 覆盖 `23` 个 project report、`0` 个 vulnerability finding；`8/8` production validators、actionlint `1.7.12`、zizmor `1.29.0`（`0` finding，`44` reviewed ignores）和 ShellCheck `0.11.0`（`5` 个 Bash、`1` 个 POSIX sh）通过。Windows Kubernetes static attempt `round172-20260829-534e703f08c042a9992eb6593cfa1233` 为 `passed`，复制 `7` 个 declared payload 加 `gate-status.json` 共 `8` 个文件并逐个复核 SHA-256；Round 160–171 共十二轮 sealed inventory 完整性通过。最终 `dotnet format --verify-no-changes` 和 Release build `0 warnings / 0 errors` 通过；repository text hygiene 为 `879 files passed`。

上述结果证明 repository/local contracts，不替代 live SQL、Docker、原生 Bash、目标 Kubernetes、受保护 GitHub environment 和长时间负载/故障注入验收。实现方式固定为“独立实现、语义对标”，成熟度保持 `repository/local contract passed; live production acceptance pending`。

## 第一百七十三轮：SQL project-lock 单一有界 cleanup 与 terminal session abort（2026-08-29，星期六）

### 固定 GitHub 对照

| 固定源码快照 | 可借鉴原则 | Round 173 独立实现 | 不可替代的本项目 authority |
|---|---|---|---|
| dotnet/runtime `d2ea726dd3d8faad797755c9fbb1ff15226e25f0` `Task.cs` | `Task.WaitAsync` 只结束等待 promise，不终止 source task | abandoned monitor/release/dispose task 被继续持有，late fault 显式观察；总 deadline 到期后 disposer 不再等待 | lease state、phase taxonomy、SQL release confirmation 和 incident takeover policy |
| dotnet/runtime `d2ea726dd3d8faad797755c9fbb1ff15226e25f0` `DbConnection.cs` | base `DisposeAsync`/`CloseAsync` 可在返回 awaitable 前调用同步实现 | provider release/dispose invocation 与 cleanup coordinator 都移到 caller thread 之外再施加 bound | Microsoft.Data.SqlClient 版本、真实 driver teardown、线程池与网络行为 |
| dotnet/SqlClient `22158732ffaa84fd52083ef7cd1f548332db245d` | public `Close` 可能等待不可取消的 busy operation；internal `Abort(Exception)` 不是受支持 API | 不反射 private abort；只 dispatch public close/dispose best effort，timeout 明确标记 server-side release unconfirmed | SQL Server session/lock authority、kill/failover/HA 与 takeover evidence |
| madelson/DistributedLock `8007a8686909be235dc339564adca4a0673843bb` | 先停止 monitoring，再显式 release，最后 disposal | 保留 ordering，并增加单一总 custody window、stable concurrent disposer result 与 acquisition error preservation | 本仓库 source identity、mutation fence、生产配置和 SQL protocol receipt |

实现方式固定为“独立实现、语义对标”；没有复制上游实现。

### 本轮生产修复

1. 新增 `SourceMutationLock:SqlCleanupTimeoutSeconds`，范围 `1..120`、生产值 `15`；Program startup、Worker health、appsettings、Kubernetes ConfigMap 和 validator 全链 fail closed。
2. lease cleanup 的 monitor、command gate、release、session disposal 共用一个总 deadline；任一 phase 到期即停止后续 graceful cleanup。
3. `DisposeAsync()` 先投递 coordinator，release/dispose provider invocation 再单独投递，避免同步阻塞发生在调用者线程。
4. timeout 后 lease 永久非 Active、notification 已发布、terminal abort 恰好启动一次；专用异常固定携带 phase/total timeout/resource，并声明 server-side release unconfirmed。
5. 被放弃的 source task 保持 rooted 并观察 late fault；所有并发 disposer 共享同一 completion 和同一稳定异常对象。
6. acquisition ownership probe 原始异常在 bounded cleanup 之后仍保持 authoritative，cleanup timeout 不会覆盖根因。
7. fake-session 回归覆盖 monitor/gate/release/dispose 四类 hang、同步阻塞 invocation、late fault、并发 disposer、正常 release failure 和构造边界。

### 边界

这些测试证明 caller custody、fail-closed state、exception stability 与 repository configuration contract；它们不证明真实 SQL Server/Azure SQL 已在 timeout 后释放 session-scoped application lock。真实网络分区、driver busy close、session kill、HA/failover、lock takeover、Docker/Kubernetes 与 soak 仍需绑定 exact release digest 的 live evidence。生产不变量保持 `AgentApi:RequireIdempotencyKeyForMutations=true`、`AgentJobs=SqlServer`、`AgentExecution=Docker`，Host 仅 trusted local development/dry-run。成熟度保持 `repository/local contract passed; live production acceptance pending`。

### Round 173 权威门禁

最终复跑结果：targeted SQL project-lock、ProductionHost 与 configuration-health 合同 `195 passed / 4 skipped / 0 failed`，其中 `SqlServerProjectLockLeaseTests` 为 `23/23`，另做十轮连续压力复跑共 `230/230`；Unit `2179 passed / 4 skipped / 0 failed`；Integration `1756 passed / 504 skipped / 0 failed`；Python CI `1360 ran / 32 skipped / 0 failed`；browser JavaScript 为 `2` 个 `node --check` 文件和 `20 passed / 0 failed`。NuGet direct/transitive audit 覆盖 `23` 个 project report、`0` 个 vulnerability finding；`8/8` production validators、actionlint `1.7.12`、zizmor `1.29.0`（`0` finding，`44` reviewed ignores）和 ShellCheck `0.11.0`（`5` 个 Bash、`1` 个 POSIX sh）通过。Windows Kubernetes static attempt `round173-20260829-0be52a5486e4421b92403bd045dee0b3` 为 `passed`，复制 `7` 个 declared payload 加 `gate-status.json` 共 `8` 个文件并逐个复核 SHA-256；Round 160–172 共十三轮 sealed inventory 完整性通过。最终 `dotnet format --verify-no-changes`、Release build `0 warnings / 0 errors` 与 repository text hygiene 通过。

首次并行验证曾因 Windows `Path.write_text` 把受检文件写成 CRLF，触发 LF-only contract 和 format ENDOFLINE；恢复 LF 后权威复跑全部通过，失败日志保留为编排纠错证据，不属于实现故障。Windows 手工静态工具 Gate 另有一次固定 SHA-256 抄录少一位的命令编排纠错；下载资产与仓库内 64 位 pin 实际完全一致，source 未被修改。所有 skip、静态检查和 fake-session 测试均不得提升为真实 SQL/Docker/Kubernetes 验收；结论仍为 `repository/local contract passed; live production acceptance pending`。

## 第二百二十八轮：.NET runtime instrumentation 注入治理（2026-08-31）

| 官方一手参考 | 可借鉴原则 | Round 228 独立实现 | 仍需真实环境证明 |
|---|---|---|---|
| OpenTelemetry .NET Instrumentation `docs/config.md` | auto-instrumentation 由 profiler/startup-hook 及 `OTEL_DOTNET_AUTO_*` 等环境设置控制 | 精确禁止变量加未来前缀，应用配置、Kubernetes ConfigMap 与 workload env 三层 fail closed | 托管平台、Operator、admission webhook、节点 agent 没有隐藏注入 |
| OpenTelemetry .NET Instrumentation `docs/manual.md` | profiler/startup hook 在应用代码启动前参与加载，应用内检查不是预防边界 | validator 明确只做检测/终止且错误不泄漏值；immutable ConfigMap、签名/digest 与 admission 承担预防 | 真实 CLR 启动顺序、Pod/节点隔离、凭据轮换与负向注入 evidence |
| OpenTelemetry .NET SDK README | SDK exporter/resource 行为可受标准 `OTEL_*` 环境配置影响 | 拒绝未审查 exporter/file configuration，同时保留明确受审的 diagnostics、compression 与 metric preference | 真实 Collector/backend、sidecar/mesh 和平台 telemetry policy 不会绕过应用合同 |

本轮没有复制上游实现，只根据官方配置面建立本仓库 authority。三个 `envFrom` ConfigMap 必须 `immutable: true`，repository 与 live target validator 都检查精确变量、前缀和 data digest；升级使用 replacement 对象身份与受控 Pod rollout，不允许 data 原地 patch。应用启动拒绝不能证明 hook 从未执行，因此真实 Kubernetes/admission/platform/identity 取证仍是发布阻断项。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同和 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 保持不变；成熟度保持 **repository/local contract passed; live production acceptance pending**。

## Dependency Review unknown-license fail-closed comparison (2026-09-02, Round 272)

A production dependency gate cannot treat an action's successful exit alone as proof that every changed dependency has known license metadata. The pinned GitHub action fails for forbidden or unresolved expressions but only reports `unlicensed`/`NOASSERTION`; the repository now consumes its structured output with a strict trusted guard and blocks all three categories under the exact `Apache-2.0, MIT` technical allowlist. Mutation tests reject output-binding drift, guard removal, category omission, exception/config insertion, mutable action identity, checkout, PR-file execution, and error suppression. This is stricter than advisory-only reference setups, but it remains a technical admission control rather than legal or live production acceptance. **repository/local contract passed; live production acceptance pending**.

## Dependency Review duplicate-member comparison update (2026-09-02, Round 273)

Strict key-set comparison after ordinary JSON decoding is insufficient when the decoder silently resolves duplicate names. A compromised or regressed producer could emit a populated rejection category followed by the same category as an empty array. The repository now uses Python's member-pair hook to reject every duplicate before constructing the object, returns a non-reflective generic error, and locks that behavior with executable hidden-category cases, mutation tests, the exact workflow validator, release bridge, and C# digest mirror.

This is parser ambiguity hardening, not evidence that the live GitHub producer or organization ruleset is correctly configured. **repository/local contract passed; live production acceptance pending**

## Dependency Review trust-domain isolation comparison (2026-09-02, Round 274)

Production-oriented pipelines should not let a dependency-analysis action mutate the execution environment of its own admission parser through same-job command files. This repository now uses a read-only producer plus an empty-permission, action-free consumer on a fresh runner. The consumer accepts only an explicit job output, uses absolute Bash/Python paths, clears startup-file variables, and enables Python `-I -S`; the aggregate checks both conclusions for every supported event. This is stricter than common same-job post-processing patterns but still requires live GitHub acceptance. **repository/local contract passed; live production acceptance pending**

## Dependabot configuration drift comparison (2026-09-02, Round 275)

Many repositories enable Dependabot but leave its YAML outside release authority, allowing unnoticed ecosystem, registry, ignore, grouping, target-branch, or execution-policy drift. This repository instead treats the file as a canonical security policy: only NuGet, GitHub Actions, and Docker are admitted, with exact schedules, limits, labels, and directory; a bounded regular-file reader, narrow syntax parser, duplicate-key rejection, exact-byte comparison, mutations, workflow lint, release bridging, and C# SHA-256 mirror all fail closed. Update proposals cannot automatically weaken immutable action pins or exact workflow jobs.

The comparison remains repository-local. Real GitHub scheduling, credentials, token scopes, labels, rulesets, upstream release trust, and negative canaries require protected live evidence. **repository/local contract passed; live production acceptance pending**
## Dependabot rebase-default comparison (2026-09-02, Round 276)

A common supply-chain weakness is to review a Dependabot pull-request head while leaving automatic rebase behavior implicit. GitHub documents automatic rebasing as the default. This repository instead pins `rebase-strategy: disabled` for NuGet, GitHub Actions, and Docker and rejects missing, automatic, duplicate, asymmetric, reordered, or byte-drifted variants through a narrow parser, exact canonical bytes, mutations, release bridging, and a C# SHA-256 mirror. This is stronger than merely enabling Dependabot because the bot's routine head-rewrite policy is reviewable and fail closed.

The comparison is not an assertion that Dependabot branches are immutable. Existing pull requests have a documented transition window of up to 30 days, and explicit rebase/recreate commands, branch writes, or GitHub-side policy can still alter heads. Production equivalence therefore depends on live rulesets, stale-approval dismissal, exact head binding, restricted bypasses, and negative canaries. **repository/local contract passed; live production acceptance pending**
## Dependabot cooldown-default comparison (2026-09-02, Round 277)

Common Dependabot configurations omit `cooldown` and inherit a GitHub-controlled default. GitHub's [official Dependabot options reference](https://docs.github.com/en/code-security/reference/supply-chain-security/dependabot-options-reference#cooldown) allows an explicit 0-90 day release-age delay, and its [July 14, 2026 default-cooldown change](https://github.blog/changelog/2026-07-14-dependabot-version-updates-introduce-default-package-cooldown/) from immediate proposals to a three-day default shows why omission is mutable external policy. This repository instead requires `default-days: 7` identically for NuGet, GitHub Actions, and Docker, with strict nested-key parsing, duplicate rejection, downgrade/asymmetry mutations, exact 911-byte identity, release-gate binding, and a C# digest mirror.

Unlike a blanket update freeze, the policy leaves Dependabot security updates unaffected as documented by GitHub. It still does not prove a version is benign after seven days or that the live scheduler honors the configuration; controlled young, mature, and vulnerable package fixtures remain required. **repository/local contract passed; live production acceptance pending**

## Dependabot security-review label parity comparison (2026-09-02, Round 278)

A common configuration applies a security-review label only to application-package updates while GitHub Actions and container-base-image changes follow ordinary dependency routing. GitHub's [official `labels` semantics](https://docs.github.com/en/code-security/reference/supply-chain-security/dependabot-options-reference#labels--) state that custom labels apply to all pull requests for an ecosystem, replace defaults, and are ignored if the label is undefined. This repository now requires the exact lowercase `security-review` label across NuGet, GitHub Actions, and Docker, while preserving `ci` and `container` classifiers.

The narrow parser and exact-byte policy reject omission, asymmetry, duplication, ordering drift, and case drift; release bridging and the C# digest mirror prevent silent weakening. Live repository-label existence, Dependabot actor behavior, rulesets, CODEOWNERS, and per-ecosystem pull-request canaries remain external acceptance requirements. **repository/local contract passed; live production acceptance pending**

## Warnings-as-errors authority comparison (2026-09-02, Round 279)

Many agent repositories make warnings fatal only in a designated CI build command, leaving developer, Dockerfile, or auxiliary publish paths dependent on caller discipline. This repository instead inherits unconditional compiler and MSBuild warning-as-error authority from `Directory.Build.props`, retains the NuGet audit warning set, and statically rejects first-party project overrides, case-drifted warning properties, command-line property overrides, and `warnnotaserror`/`warnasmessage`/`nowarn` demotion switches across restore-capable `dotnet` commands. Negative mutations plus an ordinary build/publish CS0219 canary demonstrate that omission of the CLI `-warnaserror` switch does not reopen the path.

This stronger repository contract does not establish live GitHub or container execution equivalence. Protected workflows, exact source binding, immutable image evidence, and external service acceptance remain necessary. **repository/local contract passed; live production acceptance pending**

## Repository-wide NuGet locked-restore authority (2026-09-02, Round 280)

`Directory.Build.props` now unconditionally fixes both `RestorePackagesWithLockFile=true` and `RestoreLockedMode=true`. Explicit CI, release, and Docker restores retain `--locked-mode` as defense in depth, while IDE restores, implicit restores, and plain `dotnet restore` invocations now fail instead of silently re-resolving a dependency graph that disagrees with a committed `packages.lock.json`. A .NET SDK 10.0.302 negative canary created a consistent lock file, changed a direct package version, omitted `--locked-mode`, and confirmed that the repository authority rejected the drift with `NU1004`.

The fail-closed restore-boundary validator requires each lock authority once, with canonical casing, an unconditional `PropertyGroup`, an unconditional property node, and value `true`. It rejects any redeclaration in first-party `.csproj`, `.props`, or `.targets` files under `src/`, `tests/`, or `tools/`. It also rejects `/p:`, `-p:`, and `--property:` overrides of either property in every scanned `dotnet restore/build/test/publish/pack/run/format/msbuild` command, including same-value overrides, so invocation sites cannot become competing authorities. Dependency updates must continue to submit reviewed project changes and all affected committed lock files together; force evaluation is not a production release path. This repository contract does not prove live GitHub runner behavior, NuGet availability, malicious-source resistance, signer-certificate rotation, or published-image execution. The Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## Direct NuGet declaration-to-lock parity (2026-09-02, Round 281)

Microsoft Agent Framework and Semantic Kernel demonstrate Central Package Management as a useful maintenance pattern, but copying that shape without preserving lock semantics would weaken this repository's evidence chain. A disposable .NET SDK 10.0.302 migration canary moved the 21 unique versions into Directory.Packages.props; locked restore rejected the result with NU1004 because dependencies moved into central management and the lock graph classification changed. No force evaluation or lock rewrite was accepted, so the 23 committed lock files remain byte-identical.

The repository now enforces the underlying production property directly. All 32 PackageReference declarations must be canonical, unconditional, literal stable numeric versions, unique by case-insensitive package ID, and free of floating/range/property/override forms. Hidden or competing authorities are forbidden. Every framework in the adjacent lock must contain exactly the declared direct set with matching casing, `type=Direct`, NuGet's `[version, )` request, and `resolved=version`. Fifteen negative mutations and a C# mirror make the boundary executable rather than documentary. Bare NuGet versions remain lower-bound requests; locked restore plus declaration/lock parity supplies the closure guarantee. Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## GitHub repository text-integrity comparison (2026-09-02, Round 282)

`pre-commit/pre-commit-hooks` exposes dedicated BOM and mixed-line-ending controls, and `open-telemetry/opentelemetry-collector` includes document-wide spelling and Markdown lint in its default repository validation. This repository already had strict UTF-8/LF and stable-file reading, but the Round 281 generation defect demonstrated that those checks were insufficient: hidden TABs, field-name fragmentation, and an unresolved replay sentinel still passed.

Round 282 adds repository-local, dependency-free rejection of those exact ambiguity classes and mirrors the contract in Python mutations plus C#. The comparison does not claim feature equivalence with either upstream project and does not convert local source hygiene into protected GitHub, artifact-signing, Kubernetes, SQL, or cloud-runtime acceptance. Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## Round 284：SQL migration Pod failure policy（2026-09-02）

Kubernetes `batch/v1` Job 的 `podFailurePolicy.rules` 按顺序求值；`FailJob` 会立即失败整个 Job，`Ignore` 不增加 `.spec.backoffLimit` 计数并创建 replacement。Kubernetes 的 Pod disruption condition 使用 `DisruptionTarget=True` 标记 eviction、抢占或 graceful node shutdown 等即将终止场景。GitHub 上同类 agent 基础设施（`cloud-ship/agentd`）也在 Job manifest 中区分 `DisruptionTarget` 与退出码失败；本仓库不复制其实现，而是把更窄的本地 migration authority 编码为精确合同。

本轮仅将 `sqlcmd` 脚本已有的两处 `exit 64` 归类为静态配置错误并 `FailJob`；`DisruptionTarget` 使用后置 `Ignore`，其余退出码继续走默认 `backoffLimit: 2`。同时显式固定 `podReplacementPolicy: Failed`、`activeDeadlineSeconds: 1800` 与规则顺序。Python mutation tests 分别拒绝缺失 policy、action/container/operator/value/condition 漂移、通用退出码永久化、规则重排/重复、retry/deadline 放宽和 eager replacement；C# mirror 与 Kubernetes schema Gate 提供独立覆盖。

这只证明 repository/static schema/local mutation contract；它不证明目标集群的 Job controller、节点 drain/eviction、真实 SQL 身份、网络失败或 migration rollback 行为。Replay tuple 保持 `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。**repository/local contract passed; live production acceptance pending**

## Round 285：Submission admission operation Pod failure policy（2026-09-02）

Kubernetes Job 的 `podFailurePolicy.rules` 按顺序匹配；`FailJob` 立即终止整个 Job，`Ignore` 不计入 backoff，并触发 replacement。`DisruptionTarget` 用于表示 eviction、抢占或 graceful node shutdown 等即将终止场景。与同类生产级 agent 基础设施中区分 disruption 与确定性退出码的做法一致，本轮不复制外部实现，而是把本仓库更窄的 submission admission authority 固化为可变异验证的本地合同。

运维 Job 的三处 operator 输入校验继续精确使用 `exit 64` 并由第一条规则 `FailJob`；第二条规则仅对 `DisruptionTarget` 使用 `Ignore`。Job 同时固定 `backoffLimit: 0`、`activeDeadlineSeconds: 300`、`ttlSecondsAfterFinished: 86400`、`restartPolicy: Never` 与 `podReplacementPolicy: Failed`。其余 SQL、认证、网络和未知失败不得自动重试；未知提交结果后的 replacement 必须沿用原 `EXPECTED_VERSION`，由 CAS version drift 阻止静默重复状态变更。Dedicated validator、Kubernetes aggregate validator、两组 mutation tests 和 C# mirror 分别拒绝 policy 缺失、action/container/operator/value/condition 漂移、通用退出码永久化、规则重排/重复、deadline/TTL/backoff/restart 放宽与 eager replacement。

这只证明 repository/static schema/local mutation contract；它不证明真实 Kubernetes Job controller、节点 drain/eviction、SQL 身份、NetworkPolicy、CAS 未知提交结果或 durable admission event。Replay tuple 保持 `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。**repository/local contract passed; live production acceptance pending**

## Round 286：Cleanup rollback preflight disruption recovery（2026-09-02）

Kubernetes Job 的 `podFailurePolicy` 可以把确定性进程退出与 Pod disruption 分开处理；`Ignore` 不把匹配 Pod 计入 backoff，而 `podReplacementPolicy: Failed` 避免 terminating Pod 与 replacement 同时运行。`agentd-dev/source-code` 的部署文档也公开区分配置错误与运行失败，但本仓库不复制其 exit taxonomy，而是沿用本地 preflight 已有且受测试约束的 `0/2/3/4` 协议。

本轮只把 `preflight` 容器的 usage error exit `2` 绑定到首条 `FailJob`；exit `3` blocker、exit `4` incomplete/unstable 和未知失败仍受 `backoffLimit: 0` 约束，不获得自动重试。后置 `Ignore` 仅匹配 `DisruptionTarget`，并与 `podReplacementPolicy: Failed` 组合，保证 RWO-Pod workspace 的 replacement 等旧 Pod 完整失败后再执行全新的双遍稳定扫描。Mutation tests 拒绝 policy 缺失、容器/退出码/条件漂移、broadened permanent exits、规则重排、deadline/TTL/backoff/restart 放宽和 eager replacement。

这只证明 repository/static schema/local mutation contract；它不证明真实 Kubernetes Job controller、node drain/eviction、CSI detach/reattach、RWO-Pod custody 或 rollback evidence chain。Replay tuple 保持 `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**

## Round 298：Kestrel ambient proxy trust boundary（2026-09-03）

本轮继续只采用 Microsoft 官方文档和 `dotnet/aspnetcore` 官方源码。`KestrelServerOptions.DisableStringReuse=true` 禁止跨请求复用相同的 materialized request string。ASP.NET Core `v10.0.11` 的 `ForwardedHeadersOptionsSetup` 对大小写不敏感的 `ForwardedHeaders_Enabled=true` 会启用 `X-Forwarded-For`/`X-Forwarded-Proto`，并清空默认 `KnownIPNetworks`/`KnownProxies`；官方安全指南同时列出 `ASPNETCORE_FORWARDEDHEADERS_ENABLED` 与 `DOTNET_FORWARDEDHEADERS_ENABLED` 环境入口。

当前 Agent 不接受这类 ambient trust：builder 创建前检查三个原始环境变量，builder 创建后检查统一配置键，命中即以固定脱敏错误 fail closed；Kubernetes validator 和 mutation tests 阻止 ConfigMap/workload 注入。未来若目标边缘确实需要 forwarded headers，只能新增显式、受限、可现场验收的 proxy/network/hop policy，不能恢复兼容开关。Replay tuple 保持不变。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**。

## Round 299 comparison delta: immutable host authority boundary (2026-09-03)

Production-grade controllers commonly rely on an ingress allowlist but leave application Host filtering permissive or reloadable. This repository now makes the application boundary explicit: Production rejects missing, delimiter-empty, `*`, `0.0.0.0`, and `[::]` `AllowedHosts` values before provider construction, then freezes the normalized allowlist into read-only `HostFilteringOptions`. Health and Kubernetes mutation tests share the same wildcard model.

This closes a local fail-open and configuration-drift gap; it does not establish parity with a live managed control plane. Comparative acceptance still needs hostile Host-header tests through the actual ingress/gateway, DNS and certificate lifecycle, plus evidence that upstream components do not rewrite an unapproved authority into an approved one. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 300 comparison delta: opaque fail-closed Host rejection (2026-09-03)

Many production controllers delegate authority checks to an ingress and retain ASP.NET Core's compatibility defaults for absent Host values and detailed Host Filtering rejection bodies. This repository now fixes the application boundary independently: Production rejects empty Host, suppresses the framework diagnostic body, preserves an immutable reviewed allowlist across options reload, and leaves Development behavior untouched. The implementation and tests are aligned with the official `dotnet/aspnetcore` Host Filtering source rather than copying an unrelated controller's configuration surface.

This improves defense in depth but does not make the local Agent equivalent to a managed production control plane. Comparative acceptance still requires hostile HTTP/1 Host and HTTP/2/HTTP/3 `:authority` probes through the real edge, plus DNS, certificate, proxy-rewrite and observability evidence tied to deployed digests. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 301 comparison delta: operator ClientHello SNI fail closed (2026-09-03)

Production controllers often terminate or originate upstream TLS at an ingress and rely on the edge to select the intended certificate. This repository now enforces the dedicated operator endpoint identity inside Kestrel as well: `ClientHelloInfo.ServerName` must exactly match the configured `ServerCertificateDnsName` using case-insensitive DNS comparison. Missing, empty, wrong, and suffix-confusion names receive a fixed opaque authentication failure before `AcquireRequiredMaterial`, so rejected handshakes cannot consume an operator certificate/CA material lease or reflect untrusted SNI.

This is intentionally independent from application Host Filtering. TLS SNI binds the reviewed operator TLS identity, while HTTP Host/`:authority` remains a separate post-decryption allowlist boundary; neither check replaces the other and equality between the two is not assumed. Local socket and contract tests cover accepted, rejected, and zero-active-lease paths. Comparative production acceptance still requires the actual ingress/LB upstream-SNI configuration, DNS/certificate rotation, handshake telemetry, and deployed-digest evidence. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 302 comparison delta：operator security rejection cardinality（2026-09-03）

生产级 controller 不能只知道 TLS 或连接失败总量，也不能把原始 SNI、证书 subject、客户端 IP 等高基数或敏感值放入 metric labels。本仓库新增单一 operator rejection counter，并把原因封闭为 `connection_limit`、`server_name`、`client_certificate` 三类；原有 per-plane admission metric 仍独立保留。该形状遵循 .NET metrics 对固定 tag 语义的建议和 OpenTelemetry cardinality 成本模型，同时保留 telemetry 非权威、fail-closed security decision 权威。

本地测试验证三个分类、唯一 `reason` 标签、SNI/证书拒绝真实握手路径和 observer fault containment。它不建立与任何托管 Agent 平台的生产等价性；真实 collector、告警、Ingress/LB、PKI、容量和部署 digest 仍待现场验收。Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.


## Round 314 comparison delta：bounded model-readable file consumption（2026-09-04）

Continue 的官方 `core/indexing/refreshIndex.ts` 在进入索引读取前删除超过固定 `MAX_FILE_SIZE_BYTES` 的候选，并把并发文件读取限制为 10；这证明生产级 coding agent 需要显式文件大小和并发边界，而不能把模型输出截断当成输入资源控制。本仓库原有 `MaxIndexFileBytes` 已保护索引路径，但 `FileTool` 精确读取、文件哈希和 Developer 搜索仍会先完整读取，再按 `MaxDeveloperObservationCharacters` 截断观察。

本轮把所有 model-readable text 路径统一到 no-follow、contained-handle 的有界 reader：byte ceiling 是必填参数；读取循环最多请求剩余额度再加 1 byte，静态超限或检查后增长都拒绝；精确读取返回不含绝对路径的稳定失败，搜索跳过超限候选并继续，且失败读取不进入 `session.ReadFiles`。同一模式也用于句柄 SHA-256，避免可执行文件在长度检查后增长造成无界 hash 消费。`ReadFileAction`、`ReadFileRangeAction` 与 `SearchTextAction` 的 durable handler 升级到 `v2`，旧 catalog digest 恢复时保持 exact-match fail closed。

这仍不是现场生产验收。真实 SMB/NFS/CSI/overlay filesystem 的并发增长、截断、替换、取消、memory-pressure、指标和告警，以及部署 digest 绑定仍需外部 acceptance 证据。Replay tuple 保持不变。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**。

## Round 315 comparison delta：bounded no-follow file-tree enumeration（2026-09-04）

Continue 的官方索引实现已经展示了候选文件大小与并发读取必须有显式边界；本轮继续补上另一个独立资源维度：在读取任何候选内容之前，目录树本身也可能通过单目录超大 fan-out、深层目录或大量 ignored-name siblings 造成无界分配和扫描。旧 `SafeFileTree` 对每个目录执行完整 `ToArray()`，Developer search/list 还绕过该安全遍历使用 `SearchOption.AllDirectories`，并对每个候选线性查找索引，规模增大时可退化为 O(n²)。

现在 `MaxProjectTreeEntries` 对文件、目录、ignored 目录和 reparse point 统一计数，超出即以不含路径的固定错误 fail closed；单目录结果最多物化到剩余全局预算，不再先完整分配。ProjectIndexer、FileTool 和 Developer search/list 使用相同 no-follow walker。Developer 枚举预先构造非敏感索引路径集合，列表即使只返回前 5000 项也会完成有界扫描并验证整个已访问树。`ListFilesAction`/`SearchTextAction` handler 分别升级为 `developer-contained-files/v2` 与 `developer-contained-search/v3`，旧 catalog digest 无法自动恢复。

这比仅限制输出文本或单文件字节更接近生产资源隔离，但仍不是现场验收。真实 SMB/NFS/CSI/overlay 上的枚举竞态、目录替换、百万级 fan-out、内存压力、延迟 SLO、指标/告警以及 Kubernetes 部署 digest 仍需外部 acceptance。Replay tuple 保持不变。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**。

## Round 316：受限工作区物化的全局树条目预算

非 Git 项目的 restricted-copy 现在使用 `Agent:MaxWorkspaceTreeEntries` 约束整个源树的枚举成本。文件、目录、ignored 目录与 reparse-point 条目共享同一预算；链接条目计数但不跟随，精确上限允许，发现第 N+1 个条目立即 fail closed。该预算与文件数、单文件字节和总字节预算共同生效，阻止大量空目录绕过资源边界；失败或取消时不会发布部分工作区。

## Round 317 comparison delta：bounded restricted-workspace actual byte consumption（2026-09-04）

Continue 官方索引路径使用固定 `MAX_FILE_SIZE_BYTES` 在读取前排除超大候选，说明 production coding agent 必须对输入资源建立显式上限；但 restricted-copy 的物理工作区复制还需要覆盖另一种竞态：`FileInfo.Length` 检查通过后，文件仍可能增长、被替换，或由特殊文件系统低报长度。旧实现随后调用 `Stream.CopyToAsync` 读到 EOF，因此静态元数据检查不能证明实际复制字节受限。

本轮将非 Git 工作区复制接入 shared no-follow/contained-handle reader。打开句柄后的长度只用于早拒绝，真正的单文件和整个 workspace 剩余预算按实际读取字节计算；读取请求最多为剩余额度加一字节，发现第 N+1 字节即使用固定、不含源路径的错误 fail closed，且超额字节不会写入目标。成功后再次验证 opened handle 与源路径 containment；pooled buffer 在 `finally` 中清零归还。legacy 失败清理不完整目录，durable 失败不发布 marker 并进入 `ManualRecovery / workspace-creation-incomplete`。

确定性测试使用“元数据长度为 1、实际可持续输出”的 stream，证明单文件与总预算均在 limit+1 停止；另覆盖精确边界、总预算精确耗尽后的空文件、预取消、legacy cleanup 与 durable custody。真实网络存储/CSI/overlay 竞态、故障注入、I/O 延迟与资源指标、告警阈值和部署 digest 仍需外部 acceptance。Replay tuple 保持不变。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**。
## Round 318 comparison delta：restricted-workspace materialization observability（2026-09-04）

Continue 的官方索引实现同时限制候选文件大小和并发读取数量，体现了生产 coding agent 对文件系统输入及 I/O 并发必须建立显式边界；OpenTelemetry Metrics SDK 进一步把每个 instrument 的不同 attribute 组合定义为 cardinality，并要求 SDK 支持硬上限与 overflow 聚合。仅“发出一个 workspace 指标”仍不够：如果标签携带路径、run ID、workspace ID 或异常文本，攻击者或异常 workload 可以把监控管道本身变成无界资源入口。

本轮为 legacy/durable restricted-copy 增加统一指标族，记录 attempt、单调时钟耗时、已观察树条目、已观察文件和完整复制字节。指标只允许 `mode/outcome/reason` 三个固定低基数维度；未知组合、负值、NaN 和 infinity 在发布前拒绝。`bytes_completed` 只包含完成复制且通过 opened-handle 后验 containment 校验的文件，不把失败文件已经写入的部分字节描述成 durable/committed 状态。每个 instrument 的 observer 回调分别 fault-contained，遥测故障不能替换原始异常、绕过 legacy cleanup、改变 durable custody 或发布 marker。

这使 repository/local 的资源拒绝更可告警，但仍不等于生产 observability 验收。真实 OTLP collector/exporter、backend cardinality overflow、dashboard/SLO、alert routing、retention、跨 Worker 聚合，以及 SMB/NFS/CSI/overlay 故障注入尚需现场证据；也没有因此改变 exactly-once、部署身份或供应链 admission 的边界。Replay tuple 保持不变。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**。

## Round 319 comparison delta：bounded materialization histogram aggregation（2026-09-04）

Round 318 made restricted-copy materialization measurable; Round 319 makes the aggregation usable at the reviewed production scale. Generic histogram defaults do not encode this Agent's units or limits, so `AgentDiagnostics` now advises four explicit, strictly increasing bucket sets for seconds, tree entries, files, and completed bytes. The final entry/file/byte boundaries match the repository's reviewed defaults (`250000`, `100000`, and `5000000000`), and the byte series also contains the exact `512000000` per-file boundary. This prevents every large workspace from collapsing into an undifferentiated terminal bucket when the current OpenTelemetry .NET SDK builds its stream.

The implementation follows the official OpenTelemetry .NET metrics guidance and the OpenTelemetry Metrics SDK view model: instrument-specific aggregation should be configured deliberately, while consumers may apply a stronger view. Repository tests therefore cover both levels: direct `InstrumentAdvice<T>` contract tests and an SDK/exporter integration test that enumerates the effective finite buckets. References: the official [OpenTelemetry .NET metrics implementation](https://github.com/open-telemetry/opentelemetry-dotnet/tree/main/src/OpenTelemetry/Metrics) and the [OpenTelemetry Metrics SDK View/Aggregation model](https://opentelemetry.io/docs/specs/otel/metrics/sdk/#view).

Unlike a cosmetic dashboard change, this preserves the Round 318 low-cardinality allow-list and failure containment while improving latency and resource-shape diagnosis. It does not prove that a real collector/backend preserves the advised boundaries, does not establish backend cardinality-overflow behavior, and does not create a live alert-delivery receipt. Those remain explicit acceptance gaps. Replay tuple remains unchanged; `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 320 comparison delta：materialization alert admission（2026-09-04）

Round 318 made restricted-copy materialization observable and Round 319 bounded its histogram aggregation. Round 320 adds the missing operational admission layer: `deploy/observability/restricted-workspace-materialization-alert-policy.json` freezes the five instrument contracts and defines failure, security, capacity, latency, and resource-shape alerts with fail-closed missing-data behavior. CI cross-checks policy, source, tests, workflows, and operator documentation instead of accepting a dashboard-only convention.

This follows the separation used by OpenTelemetry for metric production/aggregation and by Prometheus for backend alert evaluation: the Agent emits bounded low-cardinality evidence, while a reviewed backend adapter must render and prove the actual query and notification behavior. The repository still cannot prove collector bucket preservation, real workload baselines, cardinality overflow, storage fault behavior, or delivered alerts. Replay tuple is unchanged; `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 321: Restricted-workspace materialization live acceptance evidence contract

Production agent platforms commonly separate repository checks from protected-environment acceptance and bind promotion evidence to immutable revisions. This repository now applies that pattern to materialization observability: `restricted-workspace-materialization-live-evidence.json` must come from a protected external runner, carry independently supplied external expectations, bind exact source-policy/Collector/backend-rule/notification-route digests, and use distinct producer and approver identities.

The synthetic acceptance set covers all five reviewed materialization alerts, metric-family silence, and failure of the alert engine or normal notification route. Exact metric names, units, cumulative temporality, dimensions, and histogram boundaries must survive the collector/backend adapter. No repository fixture, generated JSON, or passing unit test is production authority, and no metric may become workspace custody or Replay authority. This is stronger than an undocumented dashboard check but still awaits real hosted-environment evidence: repository/local contract passed; live production acceptance pending.

## Restricted-workspace materialization live-evidence attestation provenance (Round 322)

Live materialization evidence is no longer accepted from a JSON file plus a local SHA-256 sidecar alone. The repository contract in `deploy/observability/restricted-workspace-materialization-live-attestation-policy.json` pins GitHub CLI 2.97.0 and its Linux AMD64 binary digest, requires a local Sigstore bundle, and binds the evidence subject digest to the expected repository, signer workflow, signer/source commit, source ref, predicate type, GitHub OIDC issuer, GitHub-hosted runner, and verified timestamp. The protected signer is `.github/workflows/attest-restricted-workspace-materialization-live-evidence.yml`; its only OIDC/attestation-writing job is bound to the `production-restricted-workspace-materialization-live-evidence` environment and immutable action commits.

Repository mode validates only this fail-closed contract. Live mode must supply exactly the evidence JSON, its exact-byte SHA-256 sidecar, and `restricted-workspace-materialization-live-evidence.attestation-bundle.json`; it executes the root-owned mode-0755 `/usr/local/bin/gh` through a checked file descriptor and rejects missing bundles, verifier drift, self-hosted provenance, identity/ref/digest drift, ambiguous results, malformed output, missing verified timestamps, warnings, or timeouts. Workflow-controlled predicate fields are not treated as independent identity evidence. The attested GitHub artifact is staging only and must be copied to approved immutable external retention for at least 365 days.

`productionAccepted=false`; repository/local contract passed; live production acceptance pending.

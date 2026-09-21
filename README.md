> **Delivery status (2026-09-18):** Source versions are stored in GitHub; the active
> local checkout and storage closeout still remain. Production acceptance is pending.
> Use the [current delivery plan](docs/DELIVERY_PLAN.md) for milestones, owners,
> blockers and evidence. [Earlier validation/storage reports](docs/REPOSITORY_STATUS.md)
> are historical records, not a current full-suite or production pass.

## Kubernetes production baseline

> API 扩缩容合同：`coding-agent-api` 由唯一的 `autoscaling/v2` HPA 管理，范围固定为 2–8，CPU request 利用率目标 65%；scale-up 每 60 秒最多翻倍或增加 2 Pod，scale-down 采用 600 秒稳定窗口且每 60 秒最多减少 25% 或 1 Pod。API Deployment 故意不声明 `spec.replicas`，避免 GitOps 重放覆盖 HPA 状态；Worker 因本地 cleanup custody 与 RWOP 工作区保持单副本并禁止 HPA。

# CodingAgent

基于 **.NET 10、C#、Semantic Kernel 和 OpenAI API** 的安全型多角色 Coding Agent。LLM 只负责分析和选择强类型动作；确定性 C# 状态机负责权限、局部文件写入、循环与字符预算、Git Worktree、构建测试、审批检查点和受控集成。

## 仓库输入卫生与发布前门禁

`tools/ci/validate_repository_text_hygiene.py` 在任何 restore、build、format 或测试之前，以 Python 标准库对第一方源码、项目文件、脚本、SQL、配置、文档、Dockerfile 和仓库 dotfile 执行 fail-closed 扫描：只接受 strict UTF-8、禁止 UTF-8 BOM、NUL 与任意 `CR` 字节，并拒绝候选 symlink/junction、非 regular file、遍历目录 symlink 和超过 16 MiB 的候选文本。`bin`、`obj`、`artifacts`、`TestResults`、`node_modules` 等生成目录不参与。当前合同故意不要求所有历史/vendor/runtime snapshot 文件补 final LF，避免把一次卫生修复伪装成受固定摘要保护资产的内容升级；但所有新修改文件仍须 LF-only 且以 LF 结尾。

`production-ci.yml` 与 `release-image.yml` 的 `quality-gate` 都在 checkout 后、安装 SDK/restore 前运行 exact command；C# workflow contract、release validator 与 Python mutation tests 会拒绝删除、重命名或移到 restore 之后。该 Gate 保护 CI 输入的可解析性与 diff/review 语义，不替代编译、供应链签名、真实 SQL/Docker/Kubernetes 或生产故障注入验收。

## 生产提交冻结与排空

Production API 使用 SQL Server 中的 durable singleton 作为所有副本共享的提交准入事实源：`Open` 接受新提交，`Frozen` fail closed。冻结只拒绝 job create、job retry 与同步 run；既有 Job 的 GET/events/cancel/approve/reject 继续开放，用于观察和排空。数据库 migration 初始为 `Frozen`，只能由独立 operator SQL 身份通过带 expected version 的 CAS procedure 切换；手工 operation Job 默认保留无效占位符，不能原样应用。
每个 API 进程只允许一个物理 admission refresh；caller cancellation 只取消自己的等待，source 的同步启动段由 `Task.Run` 隔离，submission coordinator 的 5 秒 hard deadline 使用非阻塞 cancellation。超时后立即返回 `Unavailable`；不合作 refresh 在真实 settlement 前继续占有 slot，禁止重发，迟到 `Open` 不进入 cache。Production 2 秒最大 TTL 使用 0.2 shortening-only jitter，实际 1.6–2 秒；Kubernetes 合同把 8 个配置锁在 API role，并拒绝 shared/Worker/workload override。监控累计 `decisions`、`refresh_delay`、`refresh_abandonments`，以及每进程无动态标签的 `refreshes.active`、`refreshes.abandoned_retained` 当前态；后者在 deadline 后仍未 settlement 时保持 `1/1`，settlement 后回到 `0/0`。

API/Worker 的 `/health/ready` 与 `/health` 由独立的进程内 readiness coordinator 聚合所有 `ready` check。它同样隔离同步启动段、让 caller cancellation 只取消当前 HTTP waiter，并以 6 秒应用级 hard deadline 发布固定脱敏的 fail-closed 结果；不合作 aggregate 在真实 settlement 前继续占有唯一 slot，后续 probe 不会重发，deadline 后迟到的 Healthy 会被丢弃。Healthy 返回 200，Degraded、Unhealthy、deadline 与 coordinator failure 都返回 503；响应禁止缓存。预算严格分层为 dependency/admission 5 秒 `<` readiness aggregate 6 秒 `<` kubelet `timeoutSeconds=7` `<` `periodSeconds=10`。`coding_agent.readiness.executions{outcome}`、`duration`、`executions.active` 与 `executions.abandoned_retained` 用于识别每个 `service.instance.id` 的聚合执行和 retained slot。

上线、滚动升级、冻结/解冻、低敏健康与指标、以及真实 SQL/Kubernetes/RWX 验收边界见 [Submission admission control 生产 runbook](docs/submission-admission-control.md)。

## HTTP 入站传输资源边界（持续更新至 2026-09-03）

Production 固定以下 `AgentHttpTransport` 合同，任何值漂移都会在启动期 fail closed；Kubernetes shared ConfigMap 必须提供全部三十项，API/Worker role ConfigMap 和 API/Worker/migration/submission workload `env` 均不得 shadow：

```text
MaxRequestBodyBytes=131072
MaxRequestBufferBytes=131072
MaxResponseBufferBytes=65536
MaxRequestLineSize=8192
MaxRequestHeadersTotalSize=16384
MaxRequestHeaderCount=64
Http2MaxRequestHeaderFieldSize=16384
RequestHeadersTimeoutSeconds=15
KeepAliveTimeoutSeconds=75
MinRequestBodyDataRateBytesPerSecond=1024
MinRequestBodyDataRateGracePeriodSeconds=10
MinResponseDataRateBytesPerSecond=1024
MinResponseDataRateGracePeriodSeconds=10
MaxConcurrentConnections=256
ManagementMaxConcurrentConnections=8
OperatorMaxConcurrentConnections=32
MaxConcurrentUpgradedConnections=0
Http2MaxStreamsPerConnection=32
Http2HeaderTableSize=0
Http2MaxFrameSize=16384
Http2KeepAlivePingDelaySeconds=30
Http2KeepAlivePingTimeoutSeconds=20
Http2InitialConnectionWindowSize=262144
Http2InitialStreamWindowSize=131072
SocketBacklog=128
SocketMaxReadBufferBytes=131072
SocketMaxWriteBufferBytes=65536
SocketWaitForDataBeforeAllocatingBuffer=true
SocketNoDelay=true
SocketUnsafePreferInlineScheduling=false
```

`MaxRequestBodyBytes` 是 **128 KiB 的 Content-Encoding 编码后 payload bytes**（HTTP transfer framing 不计入，且应用不做 request decompression），并同时约束 Kestrel、IIS、HTTP.sys、multipart form parsing 和 model binding 前的应用预读。带超限 `Content-Length` 的请求或实际流到第 131073 byte 的 chunked/no-length 请求返回 canonical `413 application/problem+json`；`Content-Encoding` 不是缺失/单一 `identity` 时返回脱敏 `415`；Kestrel 最小请求体速率超时返回 canonical `408`，而普通 `IOException`/client disconnect 不得误报成这些策略拒绝。

Kestrel 要求完整 request headers 在 15 秒内到达；request body 在 10 秒 grace 后至少维持 1024 bytes/s；每个 pending response write 同样采用 10 秒 grace 和 1024 bytes/s 最小排空速率；空闲 keep-alive 最长 75 秒。每个进程/Pod 最多 256 个 physical connections，每个 HTTP/2 connection 最多 32 个 concurrent streams；HPACK dynamic table 固定为 0，frame payload ceiling 固定为 16384 bytes；连续 30 秒没有收到 frame 时发送 keep-alive PING，20 秒未收到 ACK 即关闭连接；HTTP/2 connection/stream 初始接收窗口分别固定为 262144/131072 bytes。应用不启用 WebSocket/HTTP upgrade，所以 upgraded connection ceiling 固定为 0；这不是集群级配额，入口仍需独立控制总连接、每客户端公平性和连接洪水。

Kestrel application request/response pipe 的 backpressure threshold 分别固定为 131072/65536 bytes；minimum response data rate 只约束 Kestrel pending write（包括 HTTP/2 flow-control 阻塞），没有 pending write 的 SSE 心跳间隔不计时，因此不为 SSE 关闭该保护。Socket transport 位于 HTTP pipe 下层，另行固定 pending connection backlog=128、read/write pipe threshold=131072/65536 bytes、lazy buffer allocation=true、TCP NoDelay=true，并明确禁止 unsafe inline continuation scheduling。backlog 不是已通过 admission 的 active connection budget，socket pipe 也不是 Kestrel application request/response pipe。它不证明 kernel 实际 listen/SYN queue、客户端、Ingress、gateway、CNI、service mesh、LB 或端到端带宽行为。

合法请求前 64 KiB 保留在内存，之后由 `FileBufferingReadStream` 写入 `ASPNETCORE_TEMP`，未配置时回退 `Path.GetTempPath()`；Kubernetes 的 `/tmp`、Pod `ephemeral-storage`、并发请求数和慢上传必须一起做容量验收。`coding_agent.http.request_body.rejections{reason}` 只允许 `declared-too-large|streamed-too-large|unsupported-content-encoding|request-body-rate-timeout`；同时监控 Kestrel meter 的 `kestrel.rejected_connections`。标签不得加入 route、correlation ID、remote address、header 或正文。

Ingress/gateway/WAF/service mesh 必须配置为兼容或更严格的 client header deadline、client body timeout/minimum upload policy、same-or-lower body limit、upstream connection ceiling、HTTP/2 stream/header-table/frame ceilings 和 compatible-or-smaller flow-control windows，并禁止 request decompression 后再转发。代理 upstream idle timeout 应短于 Kestrel 的 75 秒 keep-alive，避免池中保留已被服务器关闭的 stale connection。边缘 `408/413/415` 错误页、重试和 connection reuse 必须通过真实 wire 验证。

API namespace 与同源控制台也有独立的 fail-closed 合同：未知 `/api`、`/api/**` 与 `/health/**` 必须返回 canonical `404 application/problem+json`，绝不能落入 SPA fallback 伪装成 `200 text/html`；未知 API 仍位于全局限流和对应认证边界之后，非保留控制面 namespace 的控制台路径才可回退到 `index.html`。所有 `/api` 与 `/health` 响应统一写入 `Cache-Control: no-store, no-cache`、`Pragma: no-cache` 和 `Expires: 0`。所有响应统一写入 CSP、`nosniff`、`DENY` frame policy、`no-referrer`、Permissions Policy、COOP/CORP 与 cross-domain policy；Kestrel 禁止添加 `Server` 实现标识。Ingress/CDN/WAF/service mesh 不得删除或弱化这些头，也不得再叠加冲突的第二份 CSP；外部代理若自行添加 `Server`，必须在 edge 配置中移除并通过真实响应验证。

仓库 TestServer 与真实 Kestrel socket tests 已覆盖 declared/chunked/rewind/multipart/encoding、partial headers、慢 body、connection rejection/recovery、HTTP/2 SETTINGS 与 oversized-frame rejection、未知 API/health namespace、缓存策略、安全头和 Kestrel `Server` 抑制；它们不替代真实浏览器 CSP 回归、HTTP/2、Ingress/CDN/WAF/LB、企业代理、slow-upload、连接洪水、多副本、Pod eviction 或滚动升级验收。结论保持 `repository/local contract passed; live production acceptance pending`。

## 跨会话 Agent 协作

多个后台任务可以通过同一个 `conversationId` 加入共享团队会话：

- 创建任务时不传 `conversationId`，API 会自动生成并在任务的 `request.conversationId` 与最终结果的 `conversationId` 中返回。
- 后续任务传入同一个 `conversationId`，Planner、Developer、PatchJudge 和 Reviewer 会读取该会话的历史消息与前序任务结论。
- Developer 工具循环支持 `sendTeamMessage` 和 `readTeamMessages`，可广播或定向发送接口约定、依赖变化、阻塞问题和测试发现。
- 团队消息有顺序号、长度限制和每个 Developer 会话的操作预算，消息始终按不可信数据处理，不能绕过工具权限或写入路径白名单。
- 控制台可填写、复制 Conversation ID，并展示共享消息。
- Development/Testing 默认使用原子文件存储，可通过 `AgentConversations:StoragePath` 修改位置；Production 强制 `AgentConversations:Provider=SqlServer`，API 与 Worker 共享同一 SQL 会话表。每条编排消息使用稳定 `EntryId`，接管重放会返回原 Sequence/Timestamp，内容漂移则 fail closed；多副本不依赖粘性会话或共享 state PVC。

共享消息 API：

```http
GET  /api/conversations/{conversationId}/messages?after=0&limit=100
POST /api/conversations/{conversationId}/messages
```

发送消息示例：

```json
{
  "runId": null,
  "role": "Architect",
  "recipientRole": "BackendDeveloper",
  "content": "公共接口必须保持向后兼容。"
}
```

## 已实现能力

- PlannerAgent：理解项目索引并生成模块、角色和任务依赖 DAG。
- DeveloperAgent：在每个候选会话中执行有硬上限的多轮 `DeveloperAction` 循环，可搜索、分段读取、语义查询、局部编辑、构建、测试、查看 Diff，并继续根据失败输出修复。
- Developer 多周期停滞检测：除连续相同动作外，还对已提交的 exact `ActionHash + ObservationHash` 识别 `A-B-A-B`、`A-B-C-A-B-C` 等周期；默认检查 period `2..5` 且要求 4 个完整重复，窗口严格有界。成功源码编辑会推进 mutation epoch 并清空旧窗口；durable takeover 从 completed step journal 重建检测状态，并在下一次 LLM/tool dispatch 前 fail closed。`developer.action-cycle-detected` 只报告 period/repeat 等低基数元数据，不携带 action、observation 或路径内容。
- PatchJudgeAgent：只在已通过路径、哈希、内容和操作类型校验的候选中选优；Judge 异常或返回未知 ID 时自动使用确定性评分回退。
- ReviewerAgent：默认并行启动正确性/架构、安全、性能、测试/可靠性四个专家审核角色，再由确定性代码合并结论。
- 多角色分模块执行：工作项携带 `RequiredRole`、`Module`、`Dependencies` 和 `AllowedPaths`。
- 并行调度：依赖已满足的工作项可以并行生成补丁。
- 确定性集成：并行补丁串行应用并检查原始内容 SHA-256。
- 隔离工作区：Git 项目使用独立临时分支和 Git Worktree；原仓库的 staged、unstaged 与 untracked 状态只记录不修改。durable 模式为 workspace/generation 持久化 checkpoint 与不可覆盖 marker；若进程在 `git worktree add` 成功后、marker 写入前退出，只在原仓库 `worktree list --porcelain -z`、exact branch/HEAD/root、原仓库 branch ref 和 clean status 全部可证明时接管，否则保留目录并进入 `ManualRecovery`。非 Git 目录仅作为受限复制降级。
- 自动验证：`dotnet restore`、`dotnet build`、`dotnet test`。
- 命令子进程结算：timeout、外部取消或后端异常后，先 kill 整个进程树，再在独立 5 秒期限内确认宿主进程退出；stdout/stderr 正常完成与异常终止都必须在 5 秒内排空。只有退出已确认后才执行后端 cleanup，并以独立 20 秒 cancellation + 外层 deadline 防止忽略 token 或同步阻塞的 callback 卡死 Worker。终止无法确认或输出管道无法结算时统一返回 fail-closed `Failed`，不会伪装为普通 timeout/cancel；`coding_agent.command_process_settlement.attempts{outcome}` 经非抛出 wrapper 发布，只接受固定低基数结果，不记录 PID、路径、命令参数或异常正文；同步 hostile `MeterListener` 不能跳过 cleanup、替换固定结果或阻止后续结算观察。生产告警必须实现 `deploy/observability/command-process-settlement-alert-policy.json`。这封闭的是单次 CLI 生命周期，不是 Host process durable receipt/reconciliation，也不能证明 Docker 容器副作用 exactly-once。阶段结论保持 **repository/local contract passed; live production acceptance pending**。
- Developer 候选命令恢复：每个候选由父 workspace incarnation 与 Developer node key 派生稳定 UUIDv5 workspace identity；每轮 build/test 使用独立 command node。Docker-backed 固定 dotnet command 使用 `command://{OperationId}` 外部 identity、`command-execution/docker/v5` 和确定性的 container/cache/result-volume identity，durable 执行不使用 `--rm`。接管通过 `docker ps --all`、container/image/volume `inspect` 核对 exact name、image、supervisor command、required labels、workspace bind、cache/result mounts、tmpfs、immutable image environment + Agent 明确覆盖、唯一 expected network attachment、rootfs/capabilities/security namespace/device/port/restart/resource/log policy；任何额外 mount、environment 或 network attachment 均 fail closed。Running 只做有界轮询；Exited/dead 只从同一 operation 的 root-owned bounded result-volume artifact 读取 manifest/stdout/stderr，验证 capture schema、OperationId、command SHA-256、时间、retained/total/truncated 元数据、content hash 与 container exit code后才返回 `Completed`（非零逻辑退出仍是可验证的 `Failed` 结果）。Docker daemon logs 永远只是有界运维诊断，绝不作为 authoritative receipt。`capture-supervisor-*`、artifact 缺失/篡改/不可读、NotFound、identity drift、unsupported 或持续 unavailable 都进入 `ManualRecovery`，绝不自动重发。已有 receipt Verified 后才精确删除 container 与 result volume；workspace cleanup 还会枚举并验证后清理同 instance/workspace 的 orphan result volumes。Host backend 仍不支持外部对账；随机物理会话路径不参与 durable identity。
- Developer 候选文件恢复：每轮 `ApplyTextEdits` 使用独立 file node，每个文件按 canonical relative-path SHA-256 派生稳定 ActionKey；create/update/delete 记录 `file.result` receipt、before/after byte digest 与 workspace incarnation。Verified 文件可在新的物理候选副本中重物化；当前状态既不匹配 before 也不匹配 after 时 fail closed，并在已派发未知结果时进入 `ManualRecovery`。takeover 只重放已通过 validator 且 `ActionCounted=true` 的文件动作；验证阶段已拒绝的 uncounted mutation 绝不进入执行器，journal 若声称 uncounted mutation 成功则按完整性损坏 fail closed。源码、明文相对路径和物理 workspace path 不进入 journal receipt。
- Developer 物理会话清理：关闭或 materialization 失败时不再吞掉递归删除异常；先执行有界即时重试，失败后优先同卷 quarantine rename，并以原子本地 custody record 进入 `pending/processing/settling/exhausted` 状态机，其中 `settling` 是内部发布阶段。新 claim 始终使用唯一 `{orphanId}.{claimId}.json` incarnation，并在长时间删除期间刷新 heartbeat；升级恢复只兼容 processing/settling 中 canonical legacy `{orphanId}.json`，不会再生成该旧格式，stale takeover 也不复用旧 owner 路径。owner 只有把自己的 processing incarnation 原子 move 到 settling 后才能发布 retry/exhausted 或完成删除，因此旧 owner 无法覆盖或删除 replacement claim。pending 文件名必须是 canonical `{orphanId}.json`；processing/settling 接受新 `{orphanId}.{claimId}.json` 及上述 legacy orphan-only claim。读取时同时绑定文件名 orphan identity、payload `OrphanId` 和 canonical `RelativePath` safe leaf 的稳定派生 identity；pending 删除前及 stale processing/settling 重新发布前都先验证。settlement destination 已存在时还必须证明同一 custody lineage、attempt 不倒退且 published record 不携带 active claim owner；无效或冲突 destination 以低基数 `settlement-conflict` fail closed，并保留 owned settling claim。pending→processing 的 source-missing 竞态、IO/权限失败分别归类为固定低基数 `claim-race` / `claim-move-failed`，失败时保留 pending custody 而不让单条记录中断整轮 sweep；processing→settling 的 move 失败以 `settlement-move-failed` 保留 processing custody。claim 已成功进入 settling 后，mtime refresh 的 IO/权限失败单独记录 `settlement-timestamp-refresh-failed` 并继续 owned settlement，不再误报 takeover。身份错配或损坏记录只有在 move 成功后才计入 exhausted；若 source 已被其他 reaper 移走则按竞态结束，若 move 因 IO/权限失败则以 `corrupt-move-failed` 保留 active custody，readiness 继续报告 corrupt，并由后续 sweep 重试，始终不触碰 workspace。 readiness inspection 也不再把全部 backlog materialize/反序列化：active 记录最多检查 `min(HealthMaxPendingRecords + 1, 10,000)` 个，exhausted 最多分类 `10,001` 个；超过界限返回带 lower-bound counts 的 `InspectionTruncated=true` 并 fail closed 为 unhealthy，避免探针在大 backlog 下长期占用 cleanup gate。 pending 不再固定取字典序前 N 项：每轮从原子持久化的 `pending-scan.cursor` 之后 round-robin，最多检查 `4 × ReaperBatchSize` 个记录，但只有成功取得 processing claim 的记录才占用 batch；损坏记录隔离失败、未到期 retry 或并发 claim race 都不会永久饿死后续合法 custody，进程重启后仍从游标继续。游标只保存 canonical record filename，不是删除授权；读写失败分别记录低基数 `scan-cursor-read-failed/scan-cursor-write-failed` 并保留进程内进度。reaper 同时恢复 stale processing/settling、清理 stale prepared record；单条 stale claim 的 mtime 读取、move/delete ACL 或 IO 故障分别以 `stale-recovery-metadata-failed`、`stale-claim-transition-failed` 保留 active custody，source-missing 竞态使用 `stale-claim-race`，prepared 删除失败使用 `stale-prepared-delete-failed` 留待后续 sweep，不再中断整轮。状态机另支持指数退避、最大次数/年龄、未跟踪 quarantine reconciliation、非法 leaf fail-closed marker、readiness 与低基数 `claim-lost/claim-race/claim-move-failed/corrupt-claim/corrupt-move-failed/settlement-conflict/settlement-move-failed/settlement-timestamp-refresh-failed/stale-claim-race/stale-claim-transition-failed/stale-recovery-metadata-failed/stale-prepared-delete-failed/scan-cursor-read-failed/scan-cursor-write-failed` metrics。heartbeat 只减少健康 claim 被误接管，真正的旧 owner fencing 来自唯一 incarnation 与 processing→settling ownership proof。该机制只负责 Worker-local physical copy cleanup，不是 SQL logical workflow checkpoint，也不承诺 filesystem delete exactly-once。
- 正式源码集成 Patch-set 恢复：`PatchApplier.ApplyPatchSetAsync` 先构建合并后的逐文件 manifest，并在第一次写入前预检全部 affected set；comparison-aware v2 在 apply 阶段使用 BOM-aware 文本 before 比较与 exact-byte after 比较，在 rollback 阶段反向使用。已 Verified 的文件可由新 coordinator 在不同物理项目路径重物化；部分 apply/rollback、lease 接管、receipt/input 漂移和 ambiguous state 均由 durable operation 收敛或 fail closed。
- 原子 Git 发布分支边界：durable 自动提交只接受 workspace checkpoint 冻结的 canonical `refs/heads/*` 目标。checkpoint 表示 detached HEAD（空 `SourceBranch`）时，在 journal、正式源码 patch、commit object 和 reference CAS 之前 admission fail closed；运维必须先 checkout 经批准的显式分支，再以新的 run attempt 重试，不能把 detached HEAD 当作可自动恢复的发布目标。
- 原子 Git 发布 worktree 绑定：只冻结目标 branch OID 不足以保护原始工作树；运行中的 source worktree 必须持续 attached 到 frozen target branch。协调器在 patch apply/takeover、validation、rollback、commit-object、reference CAS 及 CAS 后终态落盘边界复核 exact symbolic ref；漂移统一以 `target-worktree-reference-drift` 进入 `ManualRecovery`，不自动 checkout、回滚到其他 branch 或继续发布。
- Git-native source worktree custody：Production 的原子源码集成在 patch、validation、rollback 和 commit-object 阶段同时持有 Git 自身的长生命周期 `index.lock` guard 与 prepared `HEAD.lock` guard。reference CAS 前只释放 `HEAD.lock`，`index.lock` 全程保持；CAS 后立即按 frozen target branch 重获并验证 `HEAD.lock`。获取失败和运行中丢失分别使用 `source-worktree-custody-unavailable`、`source-worktree-custody-lost` fail closed；未知 lock 不会被自动删除。
- 自动修复：编译或测试失败后创建 BuildFixer 工作项并重新审核。
- 事务回滚：真实项目集成失败时恢复所有已修改文件。
- 无进展检测：连续选择完全相同的补丁达到阈值时触发 `work-item.stuck` 并提前终止。
- 资源硬预算：限制单次运行墙钟时间、LLM 调用次数、计划规模、Agent Prompt/Developer 文件上下文和 Patch 载荷；超限时在调用模型前安全终止。
- LLM chat transport 韧性：默认 OpenAI endpoint 与自定义兼容 endpoint 都显式使用受控 `OpenAIClient`，`RetryPolicy=0`，`HttpClient.Timeout=Timeout.InfiniteTimeSpan`，`ClientPipelineOptions.NetworkTimeout=Timeout.InfiniteTimeSpan`；逻辑期限仍由 provider soft timeout + outer hard deadline 负责。`openai-transport/v8` 保留 single explicit CONNECT、有界连接池、SDK 缓冲前 16 MiB response-body hard limit，以及网络派发前 16 MiB request-body hard limit；声明超限不序列化，未知长度、虚报较小长度或 hostile content 也不能发送截断正文。成功请求替换为 exact `Content-Length`、无 `Transfer-Encoding` 的受控 content；source cleanup、replacement dispose 或 hostile telemetry listener 均不得改变原始决定。response-body 拒绝发生在 provider 已返回响应之后，不能证明 provider 未执行或未计费。
- OpenAI request-buffer admission：同一 `OpenAITransportDescriptor` 创建的模型 client 共享进程级 64 MiB byte budget；首次 reservation 使用 weighted FIFO，最多 64 个 waiter、最长等待 5 秒，队尾小请求不得绕过队首。16 MiB 是单请求 hard limit，64 MiB 只是序列化 backing-buffer reservation，并不是进程总内存上限；Prompt 字符串、SDK object、response buffer、数组/GC overhead 仍须独立容量规划。`MemoryStream` 扩容采用 fail-fast，并在分配/复制前同时计入旧数组与新数组的瞬时共存；成功 lease 保留到 replacement content dispose。queue-full、capacity-timeout 与 capacity-growth 都是任何网络派发前的 definitive rejection；`semantic-kernel-json/v10` 将其终态记录为 `local_request_buffer_admission` / `request_buffer_unavailable`，不自动 resend、不进入 ManualRecovery，除非 definitive checkpoint 本身失败而升级为 unknown dispatch。低基数指标为 `coding_agent.openai_request_buffer.bytes_reserved`、`coding_agent.openai_request_buffer.bytes_queued`、`coding_agent.openai_request_buffer.waiters`、`coding_agent.openai_request_buffer.admission_rejections{reason=queue-full|capacity-timeout|capacity-growth|cancelled}` 与秒单位 `coding_agent.openai_request_buffer.admission_wait{outcome=granted|cancelled|capacity-timeout|setup-failure|completed-cleanup}`；`waiters` 是无动态标签的当前态 gauge，`admission_wait` 只记录真正入队 waiter 的一次终态等待，可在首次 rejection 前暴露持续排队与尾延迟。其中 `bytes_reserved` 表示当前 reservation，`bytes_queued` 表示仍在 linked list 中等待的 reservation demand，不是已分配内存或 RSS；两者之和可能超过 64 MiB。`waiters` 高但 `bytes_queued` 低通常表示大量小请求，反之表示少量大请求与 weighted head-of-line pressure。两个 admission histogram 通过 `InstrumentAdvice<double>` 声明默认秒单位边界 `[0, 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10]`；部署方显式 View 可以覆盖 Advice，但必须在 5 秒 timeout 附近保留可用分辨率。
- OpenAI response-buffer admission：provider response headers 返回后、SDK body buffering 之前，同一 transport descriptor 下所有模型 client 共享进程级 64 MiB response budget；每个已接收响应都保守预留完整 16 MiB，因此缺失或虚报较小的 `Content-Length` 不能绕过预算。admission 严格 FIFO，最多 64 个 waiter、最长等待 5 秒；queue-full/capacity-timeout 形成 `local_response_buffer_admission` / `response_buffer_unavailable`，legacy 不自动 retry，durable definitive checkpoint 成功后终态失败且不进入 ManualRecovery，checkpoint 失败则升级 unknown dispatch。正常读完后 lease 仍保留到 response content dispose；读取失败、正文超限或取消时立即释放。指标为 `coding_agent.openai_response_buffer.bytes_reserved`、`coding_agent.openai_response_buffer.waiters`、`coding_agent.openai_response_buffer.admission_rejections{reason=queue-full|capacity-timeout|cancelled}` 与秒单位 `coding_agent.openai_response_buffer.admission_wait{outcome=granted|cancelled|capacity-timeout|setup-failure|completed-cleanup}`；`waiters` 是无动态标签的当前态 gauge，`admission_wait` 只记录真正入队 waiter 的一次终态等待，可在首次 rejection 前暴露持续排队与尾延迟。admission 已发生在 provider headers 之后，不能证明远端未执行或未计费；64 MiB 也不是 Pod/RSS/cgroup 总内存上限。真实 provider、企业代理、计费审计、SQL failover、CNI/NetworkPolicy、长时间连接池与 Pod memory pressure/OOM 仍须独立生产验收。
- LLM provider 结算边界：`SemanticKernelJsonClient` 使用独立 provider cancellation source；`OpenAI:RequestTimeoutSeconds` 到达时以非阻塞 `CancelAsync` 发出 soft cancellation，再以“请求超时 + 固定 1 秒 grace”的独立 hard deadline 限制调用方等待。provider request callback 通过 `Task.Run` 隔离，即使 callback 在返回 `Task` 前同步阻塞，也不能永久占住调用线程；provider cancellation 不再直接 linked 到 caller token，恶意取消回调不能阻塞 caller 的 `Cancel()`。hard deadline 或 caller cancellation 后若物理请求仍未结算，cancellation source 与 LLM concurrency lease 一起转移到 settlement continuation，slot 保留到后台任务真正完成；永不完成的请求最多耗尽 `Agent:MaxConcurrentLlmCalls` 并使后续调用 fail closed，而不是无限堆叠未知请求。durable 授权后的超时/未知结果进入 `Indeterminate`/`ManualRecovery`，禁止 resend；legacy 在完整响应被观察前发生的 timeout/cancellation、429/5xx、transport、SDK 或 generic provider failure 同样 fail closed；只有完整 provider response 已观察后的本地 JSON/schema 校验失败可按 durable 规则重新授权，明确的 structured-output 拒绝本身不触发重新授权。`coding_agent.llm_provider_request.abandonments{mode=durable|legacy,reason=hard-deadline|caller-cancelled}` 只记录调用方离开时仍未结算的物理请求，并只使用固定低基数标签。该边界不能强制终止恶意或永不返回的 callback，也不能证明远端 provider 没有完成、计费或产生副作用。
- 工具安全：不使用 Shell 字符串拼接，只允许 `dotnet` 和 `git` 的受控子命令；命令输出流式保留首尾并设硬上限。
- 项目理解：扫描 `.cs`、项目文件、解决方案、README、JSON、Props/Targets；跳过链接/目录连接点和超大源文件；使用 Roslyn 建立符号定义、接口/继承、引用、方法调用和项目依赖图，并执行语义增强检索。
- Prompt Injection 防护：仓库内容明确视为不可信数据。
- 敏感内容防护：潜在密钥文件不发送原始内容给 LLM，并禁止第一阶段自动覆盖。
- 内存：保存项目索引和 Agent 执行历史。
- API：兼容同步运行端点，并提供持久化 Job、SSE 实时进度、取消、重试、审批/拒绝和健康检查。
- Durable run-attempt absolute deadline：首次 `PrepareRunAttempt` 由 SQL Server 以同一条语句冻结 `StartedAt`、`DeadlineAt` 与 `MaxRunDurationSeconds`；lease takeover、Worker 重启或后续配置增大都不能重置/延长整次 attempt 的预算。deadline 后禁止新的 Action `Prepared -> Dispatched` 和 LLM dispatch authorization；SQL error `51046`/`51045` 分别映射为明确 deadline rejection，而不是 lease loss。已经 dispatch 的 observation、verification、reconciliation、finalization 与 cleanup 仍可继续收敛，避免把超时变成永久悬挂。LLM deadline trigger 与 `DeadlineAt`/预算列在同一 migration transaction 中发布，关闭先 commit、后建 trigger 的在线升级空窗；生产升级仍必须执行 submission freeze、Worker drain、schema/readiness preflight 和真实多 Worker SQL Gate。
- Worker 停机排空：停止新 claim 后让已接纳的 run/decision 继续 heartbeat 和执行；超过 deadline 才取消，并通过 fenced 持久化把普通任务安全重排队、把审批意图交给 recovery Worker。
- 可视化面板：展示真实 Planner/Developer/Reviewer/Validation 事件，不再使用定时模拟阶段。

## 自动开发流程

```mermaid
flowchart TD
    A[用户需求] --> Q[持久化 AgentRunJob]
    Q --> W[创建 Git Worktree 与临时分支]
    W --> B[ProjectIndexer / Roslyn 语义图]
    B --> C[PlannerAgent 生成任务 DAG]
    C --> E[Developer 多轮工具循环]
    E --> F[搜索 / 分段读取 / 局部编辑]
    F --> I[Restore / Build / Test]
    I -->|失败| E
    I -->|成功| D[GetDiff 与 Reviewer / PatchJudge]
    D --> V[Worktree 最终质量门禁]
    V -->|失败| X[BuildFixer 受限修复]
    X --> V
    V -->|成功且需审批| H[Commit + AwaitingApproval]
    H -->|Reject| R[清理 Worktree，不改原仓库]
    H -->|CommitOnly| K[TTL 内保留 Commit，过期后 exact ref/object 清理]
    H -->|CherryPick| P[复核原 HEAD/状态并受控 cherry-pick]
    V -->|成功且无需审批| Z[按既有集成策略完成]
```

## 项目结构

```text
CodingAgent.slnx
src/
  CodingAgent.Domain/          领域模型
  CodingAgent.Application/     Agent/工具抽象和自动化编排
  CodingAgent.Infrastructure/  Semantic Kernel、Agent、工具、索引、工作区、Memory
  CodingAgent.Api/             ASP.NET Core API
tests/
  CodingAgent.UnitTests/
  CodingAgent.IntegrationTests/
```

## 配置

不要把 API Key 写入 `appsettings.json`。Production 必须至少配置一个完整的 `AgentApi:Credentials:{index}` scoped credential：`ApiKey`、独立生成的 `CredentialIdSha256`、稳定的 `TenantIdSha256`、稳定的 `PrincipalIdSha256` 和至少一个受支持 `Scope` 缺一不可；三个 digest 都必须是 canonical lowercase SHA-256。Production 明确拒绝 legacy `AgentApi:ApiKey`/`AgentApi:ApiKeys`，Development 仅保留兼容入口。每个 Key 必须是单一 header value，长度为 32–4096 UTF-8 bytes，不能含逗号或控制字符，`AgentApi:ApiKeyHeaderName` 不能设为 `Authorization`。受审的 current/next 轮换 pair 使用不同原始 Key、不同 credential-instance ID，但保持完全相同的 tenant/principal owner；不得从 Key hash 派生 credential ID。任一短、超长、歧义、半元组、重复 Key/credential ID、非法 digest 或空 scope 都会使 API fail startup。Production API 还强制 `AgentApi:RequireApiKey=true`：关闭认证会在启动期 fail closed；认证中间件保留第二层保护，即使绕过宿主验证，Production `/api` 也返回 `503` 而不会进入 Controller。每个请求只能提供一个自定义 API Key header 或一个 `Authorization: Bearer ...`，重复 header、合并后的逗号值以及同时提供两种来源都 fail closed。启用状态、header 名和预哈希凭据集在 resolver 构造时冻结；resolver 结果缓存在 `HttpContext.Items`，限流与认证复用完全相同的判定，运行期 options/header mutation 不能令同一请求跨分区或关闭认证。

全局和 job-submission 限流继续位于认证拒绝之前，但合法凭据按稳定的 `tenant/principal` owner 生成非明文 principal partition；同 owner 的 current/next Key 共享 quota，不同 principal 才拥有独立 quota。`POST /api/jobs` 与同样会创建 child Job 的 `POST /api/jobs/{jobId}/retry` 共享 `job-submission` named policy，同一 principal 调用任一入口都会消耗同一 submission quota，不能靠 retry 或轮换 Key 绕过。缺失或无效凭据只按直接 `RemoteIpAddress` 进入 unauthenticated fallback partition，任意随机 Key 不能创建无限 partition，也不能耗尽合法 principal 的进程内 quota。`/health/*` 不认证且显式绕过限流，避免探针因业务或攻击流量返回 `429`。这些 limiter 仍是每个 API 进程/副本内的 fixed window，不是跨副本 distributed limiter；稳定 owner 和 scope 提供 Job/Conversation 对象授权，但不等于企业 IdP、计费或 cluster-wide tenant fairness。需要全局配额时必须在受信控制面引入与同一 tenant/principal 绑定的分布式 limiter，不能把代理 IP、任意 `X-Forwarded-For`、credential instance 或浏览器自述 tenant 当成授权身份。

### Durable LLM token budget（2026-08-27）

Production Worker 使用两层 reviewed ceiling；API/shared ConfigMap 和 API、migration、submission workload 不得覆盖这些值：

| 配置 | reviewed value | 语义 |
| --- | ---: | --- |
| `Agent:MaxInputTokensPerRun` | `32000000` | 单个 durable RunAttempt 的 input token 上限 |
| `Agent:MaxOutputTokensPerRun` | `1048576` | 单个 durable RunAttempt 的 output token 上限 |
| `Agent:MaxTotalTokensPerRun` | `33048576` | 单个 durable RunAttempt 的 total token 上限 |
| `OpenAI:MaxInputTokensPerCall` | `1000000` | 单次 provider dispatch 的 input reservation |
| `OpenAI:MaxOutputTokensPerCall` | `32768` | 单次 provider dispatch 的 output reservation 与 provider output cap |

启动 DI、配置健康检查和 Kubernetes production contract 都要求五个值为正数、所有加法在 signed 64-bit 内、run total 不超过 run input+output，并要求每个 per-call 维度及 per-call total 不超过对应 per-run ceiling。Production Worker 缺少任一显式 key 都会 fail closed；不能依赖代码默认值掩盖 renderer/ConfigMap 漂移。

SQL token ledger 是 accounting authority。新 RunAttempt 先以 clean accounting version 0 创建；首次 durable LLM dispatch authorization 才在同一 SQL 事务中把它升级为 version 1 并冻结 run maxima。`PrepareRunAttempt` attach 到 version-1 attempt 时返回 SQL authority 的冻结值；只有 clean version-0 attempt 才以当前 Worker reviewed configuration 提交首次冻结请求。takeover、finalization 与 quarantine 必须沿用 SQL 返回的冻结值，不能按新进程配置重算。每次网络 dispatch 前先以 per-call input/output/total 做原子 reservation；provider 返回后，raw response 与 provider usage 在同一个 durable settlement 边界绑定。只有合法、非负且 `input + output = total` 的 usage 才能结算实际消耗和释放未使用 reservation。usage missing/invalid、usage 超 reservation、settlement conflict/error 或 provider outcome unknown 都必须 fail closed 并进入人工恢复；未知结果不退款，也不得自动重发。历史 unknown usage 不能回填为 `0`。

低基数指标已接入 production provider durable path：SQL authorization 以固定 flags 返回 `DispatchLimit`、`InputTokenBudget`、`OutputTokenBudget`、`TotalTokenBudget`，token budget denial 只按命中的 input/output/total 维度累计 `coding_agent.llm_token_budget.exhaustions`，纯 dispatch limit 不冒充 token exhaustion；provider usage 缺失或非法分别累计 missing/invalid。`RecordRawResponseAsync` 与 `RecordDefinitiveFailureWithUsageAsync` 返回显式 `LlmOperationSettlementResult`；只有 SQL authority 确认本次调用实际完成 held-to-settled transition、即 `WasNewlySettled=true` 时，才发射 `coding_agent.llm_tokens.settled{token.type=input|output|total}`。相同 durable fact 的幂等重复写返回 false，verified snapshot replay/recovery 也不补发；settlement conflict/error fail closed 且不发 settled。指标禁止携带 job/run/operation/dispatch/request/provider ID、model、endpoint、prompt、response 或异常正文。SQL ledger 始终是 authority；commit 成功后进程崩溃可能造成 telemetry 欠计，禁止借 replay 补计或用指标修复 ledger。

Event Archive v1 只归档 Job/Event，不包含 RunAttempt 或 LLM token ledger。token accounting 的灾备依赖完整 SQL backup/restore；恢复后必须在恢复业务流量前核对 run maxima、reservation、settlement 与 consumed totals。mixed-version migration 必须先冻结提交并 drain/fence 所有旧 Worker，再迁移 schema/contract 并以单一版本恢复领取。当前成熟度结论固定为：`repository/local contract passed; live production acceptance pending`。

### 命令三态授权与 durable 审批

命令执行先经过不可覆盖的 hard policy，再经过 `AgentCommandAuthorization` 的 exact executable + first verb 分类。正式宿主和 `AddCodingAgent()` 的嵌入宿主都使用同一个配置化策略；不存在 allow-all 默认注册。未知 executable/verb 使用 `DefaultDisposition`，Production Worker 强制它为 `Deny`，并要求 dotnet/git 的每个 canonical verb 恰好分类一次为 `Allow`、`RequireApproval` 或 `Deny`：

```json
{
  "AgentCommandAuthorization": {
    "DefaultDisposition": "Deny",
    "Rules": {
      "dotnet": {
        "AllowVerbs": "restore,build,test,format,--info,--version",
        "RequireApprovalVerbs": "",
        "DenyVerbs": ""
      },
      "git": {
        "AllowVerbs": "status,diff,rev-parse,symbolic-ref,log,check-attr,grep,ls-tree,read-tree,write-tree,commit-tree,update-ref,show-ref,add,commit,worktree,branch,cherry-pick",
        "RequireApprovalVerbs": "",
        "DenyVerbs": ""
      }
    }
  }
}
```

把 verb 切到 `RequireApproval` 时，Worker 会冻结完整 policy digest、command/workspace/execution/target/tool fingerprints、operation input hash 和由稳定 `SourceIdentity` 派生的 project scope；SQL durable 路径原子创建 Pending request、`AwaitingApproval(CommandExecution)` 和 lease release。独立 `/api/operator/command-approvals` API 使用与普通 Agent API 不同的 credential、专用 Header 和数据库身份；任何 `Authorization` Header 都会使 operator 认证 fail closed。每个 credential 必须是完整 `{ApiKey, CredentialIdSha256, ActorSha256, Reader|Denier|Approver, ProjectScopeSha256, NotBeforeUtc, ExpiresAtUtc, RevokedAtUtc?}` 元组：`ApiKey` 是认证因子，独立生成且唯一的 `CredentialIdSha256` 标识 credential instance，`ActorSha256` 是稳定 principal，`AuthorizationSha256(actor, role, scope)` 是授权 binding。Actor 必须来自企业 identity subject 的 canonical 映射，credential ID 不得从 API key 派生；同一 Actor 可以持有多个 role/scope binding，只有同一 binding 的 current/next 轮换才保持 exact actor/role/scope。凭据有效区间是 `[NotBeforeUtc, min(ExpiresAtUtc, RevokedAtUtc))`，基础生命周期为 15 分钟至 24 小时；legacy `ApiKey`/`ApiKeys`、重复 key/credential ID、非法 UTC 撤销时刻均 fail closed。Reader 只能 list/get，Denier 可 list/get/deny，Approver 可 list/get/grant/deny；list、detail 和 decision 都按 exact scope 在 SQL 层过滤，跨 scope UUID 返回 not found。grant/deny 原子 requeue Job，grant 只在后续 Worker claim 时与 `Prepared/0 -> Dispatched/1` 同一个 `SERIALIZABLE` 事务中 one-shot 消费。expiry reaper 使用 SQL time，Job cancellation 会把仍 Pending 的 request 收敛到 `Cancelled`。hard-policy `Deny` 与 authorization `Deny` 永远不能被历史 grant 覆盖。

每个配置 scope 在启动时都必须拥有贯穿 `CredentialExpiryWarningSeconds`（Production 固定 900 秒）的连续 active `Approver` 覆盖；coverage 使用 `min(ExpiresAtUtc, RevokedAtUtc)` 计算。运行中覆盖进入 15 分钟 warning horizon 时，operator credential readiness 变为 `Degraded`；覆盖归零或无 active credential 时变为 `Unhealthy`，两者经 `/health/ready` 都返回 `503`。Production 还强制 `CredentialRevocationMode=SqlServer`：每个 operator HTTP 请求都用隔离的 operator SQL 身份查询 append-only central revocation ledger（同一请求只共享查询 Task，不跨请求缓存）；命中的 credential 立即按无效凭据返回 `401`，SQL/协议不可用或 process-local high-watermark 回退则 fail closed 为 `503`，startup/readiness 也拒绝继续服务。写撤销只能由独立 `coding_agent_command_approval_security_admin` 角色调用 `agent.RevokeAgentCommandApprovalOperatorCredential`；配置中的 `RevokedAtUtc` + immutable Secret rollout 继续作为 scheduled revocation 与 defense-in-depth，而不再是唯一撤销路径。

生产 API/Worker 必须同时满足 SQL journal、schema/permission validator、signed deployment route、operator/reaper 和独立连接配置。scope 必须是 `SHA256(UTF8("explicit" + NUL + stable SourceIdentity))`，不能从 `ProjectPath`、Pod mount path 或 Worker 本地路径推导；原始 `SourceIdentity` 不能含凭据或 PII。当前 central SQL-backed request-time revocation 是生产基线，但 process-local high-watermark 不是硬件或外部可信 anti-rollback，且本地测试不能替代真实 SQL Server 多节点/failover/network-partition、Docker invocation-count、真实 Kubernetes Secret rollout/Ingress 与企业 OIDC/mTLS/PAM/自动签发/双人审批验收；完整合同见 [`docs/command-authorization-design.md`](docs/command-authorization-design.md)。

推荐使用环境变量：

```powershell
$env:OpenAI__ApiKey = "your-api-key"
$env:OpenAI__ModelId = "fallback-model-id"
$env:OpenAI__AutoSelectModel = "true"
$env:AgentSecurity__AllowedWorkspaceRoots__0 = "D:\Projects"
```

Agent 默认请求兼容服务的 `/models` 并进行自主模型路由，不再让所有角色固定共用一个模型。自主候选池默认只接受版本号不低于 `5.5` 的全部聊天模型，并额外允许 `codex-auto-review`；Planner 优先完整能力的通用推理模型，Developer 从 5.5+ 候选中选择编码模型，PatchJudge/Reviewer 可优先专用审查模型。Developer 永远不会使用 `codex-auto-review` 写代码。每个模型的 Kernel 按模型 ID 缓存；默认与自定义 endpoint 的 chat POST 都使用显式 `RetryPolicy=0`，因此 500、429、transport ambiguity 或 SDK/generic provider failure 在完整响应被观察前会 fail closed，不会被底层隐藏重发，也不会仅因存在下一候选就自动 resend。只有完整 provider response 已观察后的本地 JSON/schema 校验失败，才允许按 durable 规则重新授权受控尝试；明确的 structured-output 拒绝只记录为显式应用层兼容决策，本身不触发 durable 重新授权。模型目录 `/models` 是独立 GET 边界：其网络/协议/响应解析失败或目录 hard deadline 超时时，只有配置了非空 `ModelId` 才会受控使用 configured fallback；fallback 只表示本次路由仍可继续，不表示 `/models` endpoint、代理、TLS 或模型目录缓存健康。

模型目录缓存缺失或过期时，同一进程实例只创建一个物理 refresh，并让并发 caller 共享该 operation。`HttpMessageHandler.SendAsync` 通过 `Task.Run` 隔离返回 `Task` 前的同步阻塞；从物理 refresh 创建时开始计算 `OpenAI:RequestTimeoutSeconds` soft cancellation 和固定 1 秒 grace 后的 hard deadline。caller cancellation 只结束该 caller 的等待，不取消共享 refresh；hard deadline 后物理请求若仍未结算，single-flight operation 会保留到实际 settlement，后续 caller 不会无限创建新的 `/models` 请求。

`GET /api/models` 返回 `configuredModelId`、默认编码模型、`roleSelections`、可用状态和模型 ID 列表，不返回 API Key。控制台悬浮提示会显示各角色的自主路由结果。可用配置如下：

```json
{
  "OpenAI": {
    "ModelId": "fallback-model-id",
    "AutoSelectModel": true,
    "AutonomousModelRouting": true,
    "MinimumAutonomousModelVersion": "5.5",
    "AdditionalAutonomousModels": ["codex-auto-review"],
    "PreferredPlanningModels": [],
    "PreferredCodingModels": [],
    "PreferredReviewModels": []
  }
}
```

`OpenAIOptions.ValidateProductionRanges()` 在服务注册/构造阶段执行，以下配置越界会使应用启动失败，而不是延迟到请求路径：

| 配置 | 允许范围（含端点） |
|---|---:|
| `OpenAI:RequestTimeoutSeconds` | `1..3600` |
| `OpenAI:JsonRetryCount` | `0..5` |
| `OpenAI:RetryBaseDelayMilliseconds` | `0..60000` |
| `OpenAI:RetryMaxDelaySeconds` | `1..300` |
| `OpenAI:ModelCatalogCacheSeconds` | `1..86400` |
| `OpenAI:MaxCachedModelClients` | `1..128`（生产基线固定为 `32`） |

另有交叉约束：`RetryMaxDelaySeconds * 1000 >= RetryBaseDelayMilliseconds`。环境变量使用双下划线形式，例如 `OpenAI__RequestTimeoutSeconds`。durable JSON handler 已升级为 `semantic-kernel-json/v10`：客户端构造时冻结 `MaxOperationDispatches = JsonRetryCount + 1`，并把该上限、冻结的 `EndpointFingerprint` 与独立的 `openai-transport/v8` `TransportFingerprint` 写入 operation input fingerprint；恢复时不再读取运行期可变 options。retry policy、endpoint、proxy/direct identity、连接池生命周期、16 MiB request/response body hard limit、64 MiB shared request-buffer budget、64 MiB shared response-buffer budget、两侧各 64 waiter/5 秒 admission timeout、request growth/lease policy、response full-limit reservation/lease policy或 handler policy 漂移都会在新 authorization、route pin 和 provider dispatch 前 fail closed。v9 → v10 上线必须冻结提交、把 Worker 缩到 0，并完成、处置或隔离所有非终态 handler v9 LLM operation；禁止 v9/v10 Worker 混跑，禁止 relabel 历史 durable row，也禁止把 `openai-transport/v7` input 伪 backfill 为 v8。

`AgentOptions.ValidateProductionRanges()` 也在 `AddCodingAgent` 注册任何服务前执行：所有循环、并发、LLM、计划、Developer 工具、Prompt、Patch、索引、语义分析和 workspace 数值上限都必须处于有界范围，`WorkspaceRoot` 必须非空、已 trim、无控制字符且长度不超过 4096。只有明确具有“关闭采集/修复”语义的 `MaxBuildFixIterations`、`MaxPlannerFileEntries`、`MaxSemanticSymbols|References|Diagnostics` 允许为 `0`；会被运行时代码强制抬高的字段（例如 Reviewer fan-out、Developer rounds、conversation message、observation/prompt budget）若配置成无效的小值会在启动期 fail closed，而不是静默 clamp。`Agent:CommandTimeoutSeconds` 必须为 `1..3600`，`Agent:MaxCommandOutputLength` 必须为 `1..150000`。后者按 stdout/stderr 每流独立限制；150000 为最坏 JSON escaping 和 receipt metadata 在 `DurableOperationPayloadLimits.MaximumReceiptCharacters=2000000` 下预留空间。

并发 Prompt 还有三个交叉硬约束：`MaxParallelism * MaxDeveloperCandidateCount <= 32`、`MaxParallelism * ReviewerFanOut <= 32`，以及 `max(MaxConcurrentLlmCalls, 前述两个乘积) * max(MaxAgentPromptCharacters, MaxDeveloperTotalPromptCharacters) <= 64,000,000 characters`。Planner、Developer、PatchJudge、Reviewer 共用进程级 **weighted FIFO** Prompt memory gate；它按实际预留字符数排队，而不是为每个 Job 创建私有 gate。生产策略冻结为最多 `64` 个 waiter、最长等待 `5` 秒：第 `65` 个 waiter 以稳定的 `queue-full` 本地容量拒绝立即失败，已入队 waiter 超时则以 `capacity-timeout` 失败；二者都发生在 Prompt 构造/materialization 和 provider dispatch 之前。Durable Job 把该 definitive local rejection 收敛为普通终态失败，不自动重放、不进入 `ManualRecovery`；只有显式 retry 才会创建新 attempt。同步运行入口若启用仍可能表现为普通服务异常，因此生产应继续使用 durable Job API，并由上层按部署策略映射 overload 响应。

排队 waiter 使用 `CancellationToken.UnsafeRegister`，并在成功获批、取消、超时或 setup failure 后统一 dispose caller/timeout registration 与 timeout source；caller cancellation 与 grant/timeout 竞态会精确释放可能已授予的 lease。Gate 导出 `coding_agent.prompt_memory.characters_reserved`、`coding_agent.prompt_memory.characters_queued`、`coding_agent.prompt_memory.waiters`、`coding_agent.prompt_memory.admission_rejections{reason=queue-full|capacity-timeout|cancelled}` 与秒单位 `coding_agent.prompt_memory.admission_wait{outcome=granted|cancelled|capacity-timeout|setup-failure|completed-cleanup}`；标签集合固定且不得包含 Prompt、源码、路径、Job/operation identity 或异常文本。该 gate 和指标均为 **per-process**，不是跨 Pod distributed admission；64,000,000 characters 是保守 reservation contract，不是 RSS、managed heap、GC、cgroup 或 Pod 总内存上限，仍必须执行目标环境长时间并发/GC/cgroup/OOM 容量测试。`MaxConversationPromptCharacters` 默认 `120000`，conversation formatter 在预算内增量生成合法 JSON；`MaxPatchJudgeInputCharacters` 默认 `500000`，PatchJudge 在聚合/序列化候选前检查实际输入，避免先分配无界对象再裁剪。

命令参数向量也有不可配置的进程安全上限：最多 `256` 个参数、单参数最多 `4,096` characters、全部原始参数合计最多 `16,384` characters，格式化后的参数文本最多 `17,151` characters。校验发生在 display/string join、`Process.Start()`、Shell/Dotnet backend、durable identity/receipt 生成和恢复验证之前；超限时 fail closed，物理 runner invocation 为 `0`。`ProcessRunner` 对 stdout/stderr 的 daemon/CLI 传输读取另设每流 `MaxCommandOutputLength * 8` 的硬上限；超过时记录 `output-read-limit-exceeded`、终止进程树并失败收敛，不能无限读取并丢弃到 EOF。

如果使用兼容 OpenAI 的自定义服务：

```powershell
$env:OpenAI__Endpoint = "https://your-endpoint.example/v1"
```

默认 endpoint 与自定义 endpoint 共享同一 chat POST transport 合同：SDK transport retry 固定为 0，`HttpClient.Timeout` 与 `ClientPipelineOptions.NetworkTimeout` 均为 infinite；请求的逻辑期限只由 provider soft timeout 和 outer hard deadline 管理。该合同不覆盖独立的 `/models` GET 刷新边界。

`OpenAI:Endpoint` 统一通过 `openai-endpoint/v2` policy 解析：只允许绝对 HTTPS URL 或 loopback HTTP URL，禁止 userinfo、query 和 fragment，认证信息必须走专用 secret/header 配置。`AddCodingAgent` 在启动期只解析一次并冻结 immutable endpoint descriptor；health、模型目录、kernel factory、provider/client cache 和 durable input fingerprint 共用该 descriptor，运行期修改 `OpenAIOptions.Endpoint` 不会改变真实 dispatch 或 durable identity，切换 endpoint 必须重启。scheme、host、默认端口和末尾 `/` 会规范化；percent escape 的十六进制字母统一为大写，但不解码 `%2F` 等保留字符，普通 path 大小写也保留，因此 `%2f` 与 `%2F` 等价、encoded slash 与普通 `/` 不等价、`/v1/TenantA` 与 `/v1/tenanta` 也不同。由旧 fingerprint 合同升级到 v2、修改 endpoint 或 path identity 前，必须冻结提交、drain Worker 到 0 并处理所有未终态 LLM operation，禁止旧新 Worker 混跑。

自定义兼容层诊断只记录 method、脱敏后的 scheme/host/port/path 与失败 status code；不记录 URI userinfo/query/fragment、任何 header value、请求正文或响应正文。日志 provider 或诊断失败不得改变真实 HTTP 结果，但该本地合同仍不能替代集中日志系统的访问控制与真实网关审计。

### 显式模型出口代理

`OpenAI:EgressProxyEndpoint` 只允许绝对 HTTP(S) proxy authority，禁止凭据、path、query 和 fragment；`OpenAI:RequireEgressProxy=true` 会使缺失代理在服务注册前失败，并使 Production Worker readiness fail closed。启动时只解析一次并冻结 `openai-transport/v8` descriptor；后续修改 `OpenAIOptions` 或进程环境不会改变真实 transport。所有模型 HttpClient 显式 `UseProxy=false`，因此不会继承 `HTTP_PROXY`、`HTTPS_PROXY` 或 `ALL_PROXY`；配置代理时由自定义 `ConnectCallback` 对目标 authority 建立单次显式 CONNECT。handler 固定 15 秒 connect timeout、2 分钟 connection lifetime、1 分钟 idle timeout、5 秒/64 KiB response drain、64 KiB response header、request/response 各 16 MiB hard limit、进程共享 64 MiB request-buffer budget（64 waiter、5 秒 weighted-FIFO）以及进程共享 64 MiB response-buffer budget（64 waiter、5 秒 full-limit FIFO）。request 扩容在旧/新 backing array 瞬时共存时完整计费并 fail-fast，lease 保留至 replacement content dispose；response 在 provider headers 后、SDK 缓冲前预留完整 16 MiB，正常 lease 保留至 response content dispose，读取失败/超限/取消立即释放。HTTP proxy 走明文 HTTP/1.1，HTTPS proxy 先按系统信任建立 TLS、固定 ALPN HTTP/1.1、revocation `NoCheck`，再发送 CONNECT。CONNECT 层不自动 retry、不携带 proxy credentials，并严格限制响应语法/大小/无 body；两种路径都关闭 redirect、cookie、default credentials、pre-authentication 与自动解压。切换 proxy/direct、代理 CA/信任、CONNECT/TLS policy、连接池、request/response body、任一 buffer policy、受审模型路由或 cache 上限都必须滚动重启并发布新 transport identity，不能混用 v2/v3/v4/v5/v6/v7/v8 transport evidence。

Kubernetes base 把 Worker 模型出口固定为 `http://coding-agent-egress-proxy.coding-agent-egress.svc.cluster.local:3128`，并删除公网 `443`/wildcard egress；NetworkPolicy 只允许同时匹配 exact proxy Namespace 与 exact Pod labels 的 `3128/TCP`。base 故意不创建 proxy Namespace、Service 或 workload，所以未经平台 overlay 的部署不能连接模型。生产 overlay 必须提供高可用代理、provider hostname/SNI/CONNECT allowlist、认证、审计、脱敏、容量与告警，并以独立 RBAC/admission 管理代理 Namespace。目标集群只读 acceptance 会读取 Namespace 内全部六个 NetworkPolicy live object，要求集合恰好等于 reviewed set、拒绝任何额外 additive policy，并逐对象严格比较 API identity、Namespace/lifecycle、selector、peer、port 与 spec；SQL CIDR 是唯一允许由受审 overlay 改变的网络值，API、Worker 与 migration 三处必须使用同一个 canonical bounded CIDR。schema v8 继续把规范化后的 exact Namespace、exact 六个名称与六份 spec 计算为 domain-separated `coding-agent-kubernetes-network-policy-specs/v1` SHA-256，并与受保护 release-rendered `--expected-network-policy-specs-sha256` exact 比较；禁止从 live cluster 反算 expectation。三个 SQL CIDR 即使同时改成另一个 bounded 值也会 digest mismatch 并 fail closed。evidence 的 `networkPolicies` 只保存低敏 `requiredPresent`/`observedCount`/`specsSha256`，不包含完整 live spec 或 SQL CIDR；digest 只做内容绑定，不是签名、认证或 provenance。Pod label 不是密码学身份，NetworkPolicy 也只提供 L3/L4 约束；该 snapshot 不证明 CNI enforcement、Ingress source identity、proxy CONNECT target、provider FQDN/SNI/TLS、SNAT、`hostNetwork` 或 service mesh 行为，真实 CNI、代理、Ingress 与 provider TLS 端到端验收尚未执行。详见 [生产部署指南](docs/production-deployment.md#42-networkpolicy-必须定制的值) 与 [运维手册](docs/operations-runbook.md#45-模型-endpoint-失败)。

### OTLP 指标 temporality 合同

`OpenTelemetry:Otlp:MetricTemporalityPreference` 是指标 reader 的唯一 authoritative 应用配置，支持 `Cumulative`、`Delta` 与 `LowMemory`，并同时显式设置 `MetricReaderOptions.TemporalityPreference`、导出间隔和导出超时。Production 且 `OpenTelemetry:RequireExporterInProduction=true` 时只允许 `Cumulative`；`Delta`/`LowMemory` 仅用于明确的非生产配置，或生产方先显式设置 `RequireExporterInProduction=false` 并接受观测丢失/语义偏离风险。若进程环境还存在标准 `OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE`，它必须是受支持值并与应用配置一致，否则启动验证 fail closed；错误不会回显环境变量值。

Kubernetes 生产基线只在 shared ConfigMap 中设置 `OpenTelemetry__Otlp__MetricTemporalityPreference=Cumulative`。API/Worker role ConfigMap、API/Worker/migration/submission-operation workload 都不得 override，所有 ConfigMap/workload 也不得设置标准 OTEL temporality 环境变量，避免两套配置源随 overlay 漂移。静态 production contract、reviewed manifest integration 与 target-acceptance exact configuration 检查都会拒绝缺失、`Delta`、role/workload override 或标准环境变量注入。

`Cumulative` 不代表跨进程永久单调：counter 与 histogram 在进程/Pod restart、`service.instance.id` 切换后从新实例重新累计。看板和告警必须保留该资源属性，并在真实 Collector/backend 验证 reset、staleness、滚动重启以及 `rate`/`increase` 等查询语义。SDK `View` 可以覆盖 histogram 的 `InstrumentAdvice` buckets，但不能改变 reader temporality 合同。本地 exporter、配置 validator、fake/loopback/static/mutation green 只证明仓库内映射与拒绝合同，不能替代真实 Collector queue/retry/backpressure、Collector restart、backend counter/histogram 接受语义或丢数验收。

### OTLP 默认 histogram aggregation 合同

`OpenTelemetry:Otlp:MetricDefaultHistogramAggregation` 是 OTLP metric reader 默认直方图聚合的 authoritative 应用配置，支持 `ExplicitBucketHistogram` 与 `Base2ExponentialBucketHistogram`，也接受标准 snake_case 别名。Production 且 `OpenTelemetry:RequireExporterInProduction=true` 时只允许 `ExplicitBucketHistogram`；指数直方图不是错误，但属于不同的后端兼容性、容量与查询合同，只能用于明确的非生产配置，或由生产方先关闭 required-exporter 策略并记录风险接受。

OpenTelemetry .NET 1.17.0 没有向应用公开 `MetricReaderOptions.DefaultHistogramAggregation` setter，官方 OTLP 扩展通过 `OTEL_EXPORTER_OTLP_METRICS_DEFAULT_HISTOGRAM_AGGREGATION` 读取该内部选项。因此应用先捕获并校验外部环境值，再把受审应用配置规范化为进程内 `IConfiguration` alias 交给官方 SDK；这不是第二个运维配置源。外部标准变量若存在，只允许 `explicit_bucket_histogram` 或 `base2_exponential_bucket_histogram`，并且必须与应用配置一致，否则启动 fail closed。Kubernetes 只在 shared ConfigMap 设置 `OpenTelemetry__Otlp__MetricDefaultHistogramAggregation=ExplicitBucketHistogram`，禁止 role/workload override，也禁止任何清单直接设置标准变量。

默认聚合只在没有显式 `View` 时生效；`View` 优先于 default aggregation，而 explicit histogram 下的 `View` bucket 又优先于 `InstrumentAdvice`。当前 admission histogram 依靠 Advice 保留 5 秒 timeout 附近的有限边界，所以生产固定 explicit bucket；若改为 base2 exponential，Advice 的显式边界语义不再成立，必须按独立生产合同重新验收。仓库内 SDK options、exporter、validator 和 mutation 测试不能证明真实 Collector/backend 接受 exponential histogram，也不能证明 bucket、exemplar、查询或存储成本符合现场平台。

### OTLP exporter compression 与传输身份合同

`OpenTelemetry:Otlp:Compression` 是 exporter compression 的 authoritative 应用配置，支持 `None` 与 `Gzip`，并显式映射到真实 `OtlpExporterOptions.Compression`，不依赖 SDK 隐式默认值。通用标准变量 `OTEL_EXPORTER_OTLP_COMPRESSION` 若存在，只允许 `none`/`gzip` 且必须与应用配置一致；未知值或冲突在启动验证阶段 fail closed，诊断不会回显环境值。exporter disabled 时 non-default compression 与 endpoint/header/insecure flag 一样属于残留传输配置并被拒绝。

Kubernetes 正式基线只在 shared ConfigMap exact 设置 `OpenTelemetry__Otlp__Compression=None`，并禁止 role/workload override、通用 compression 环境变量以及 traces/metrics/logs per-signal compression 环境变量。`Gzip` 是受支持的应用能力，但会改变线速 payload、CPU、延迟和 Collector compatibility/capacity 合同；它不是当前 Kubernetes 生产等价配置，启用前必须经受审配置迁移和真实 Collector 压测，不能由 overlay 临时注入。


真实 wire Gzip 回归通过生产 `AddAgentObservability` 创建 exporter，并在 Kestrel TCP loopback 上对 traces/metrics 执行 `ForceFlush`。HTTP/protobuf 要求 `Content-Encoding: gzip`、wire body 为 Gzip、解压后 protobuf 非空；gRPC 要求 `grpc-encoding: gzip`、compressed frame flag 为 `1`、big-endian compressed length 正确且 frame body 可解压为非空 protobuf。两种协议都确认 credential 不进入解压后 payload。该本地证据只证明当前 SDK exporter 的真实 socket framing/decompression，不替代真实 Collector compatibility、CPU、export latency、容量、queue/retry/backpressure、重启或丢数验收。

应用继续 fail closed 拒绝通用和 per-signal 的 `*_CERTIFICATE`、`*_CLIENT_CERTIFICATE`、`*_CLIENT_KEY` shadow 环境变量，只报告变量名，不记录 CA、证书、私钥路径或内容；受审入口是 `OpenTelemetry:Otlp:TlsCaCertificatePath`、`TlsClientCertificatePath` 与 `TlsClientKeyPath` 三个应用键。Production 默认 `OpenTelemetry:RequireMutualTlsInProduction=true`，三条路径必须同时存在。这三条应用路径不会再被复制为 `OTEL_EXPORTER_OTLP_CERTIFICATE`、`OTEL_EXPORTER_OTLP_CLIENT_CERTIFICATE`、`OTEL_EXPORTER_OTLP_CLIENT_KEY` SDK alias；即使真实 `TracerProvider` 已构造，三个标准键仍为空。自有 `OtlpExporterOptions.HttpClientFactory` 是 OTLP TLS material 的唯一消费入口：它只把公开 CA certificate bundle 加入 `CustomRootTrust`，拒绝 CA private key、重复证书、非 PEM/多私钥与超限输入；client bundle 必须 leaf-first，leaf 必须与独立 private key 匹配，intermediate chain 以 offline `SslStreamCertificateContext` 装载。HTTP/protobuf 与 gRPC 共用该 factory，关闭 redirect、cookie、proxy、default credentials、自动解压与在线证书下载，并限定 TLS 1.2/1.3。client private-key UTF-8 输入不再创建不可主动清零的 managed `string`：读取阶段使用 pinned byte/char buffer，证书导入或异常后均在 `finally` 中 zeroize；TLS certificate/key handle 仍按 `HttpClient` 生命周期持有并在 dispose 时释放。三个文件在 startup validator 和 exporter factory 每次消费时都重新走 bounded stable-snapshot reader，而且两条路径调用同一套证书语义策略，不把启动成功视为后续 factory invocation 的永久授权：CA bundle 中每张证书都必须处于有效期内并声明 CA BasicConstraints；client leaf 必须处于有效期内，若存在 EKU 则必须包含 clientAuth；leaf 后的每张 chain entry 都必须处于有效期内并声明 CA。缺失 EKU 继续按 RFC 5280 的 unrestricted 语义允许，避免无意扩大企业 PKI 兼容性要求。stable ordinary-file 在启动后被替换成 expired client、wrong clientAuth EKU、non-CA intermediate、expired CA 或 non-CA trust certificate 时，factory 必须重新拒绝，并只返回无 path、PEM、private key 或 inner exception 的稳定外层错误。reader 本身不信任先前的 `FileInfo` 结果：Windows 使用 `CreateFileW(FILE_FLAG_OPEN_REPARSE_POINT)`、只允许 `FILE_SHARE_READ` 并比较 volume serial + 128-bit file ID；Linux 使用 `open(O_NOFOLLOW|O_CLOEXEC|O_NONBLOCK)` 与 `statx(AT_EMPTY_PATH)`，要求 type/inode/size/mtime/ctime 元数据并比较 device + inode，kernel 返回 mount ID 时也纳入 identity。reader 在同一已打开 handle 上双遍读取并 fixed-time 比较，再保持首 handle 打开的同时二次 no-follow 打开路径，复核 identity、长度、时间元数据与内容；Windows 通常在内核 share-mode 层阻止并发写/替换，Linux 以重读和 identity/state 差异检测。最终 path component 必须是 regular non-link/non-reparse file，错误不回显路径或 key；parent-directory symlink、三个独立文件之间的跨文件原子事务、函数返回后的永久路径不变以及同 Pod/UID/root 已失陷都不在该 reader 的保证内。因 OpenTelemetry .NET 1.17.0 尚未公开 default histogram aggregation setter，只有 `OTEL_EXPORTER_OTLP_METRICS_DEFAULT_HISTOGRAM_AGGREGATION` 继续作为受审应用值的进程内 SDK alias；它不承载证书或私钥。

首次成功构造 exporter transport 时，trace/metric exporter 共享的 runtime state 会冻结 CA bundle 与 client chain 的有序 DER 语义 identity，并记录其中最早的证书到期时间；后续 exporter 初始化若观察到不同 identity 会 fail closed。固定的 OpenTelemetry .NET 1.17.0 在每个 exporter 建立 export client 时调用一次 `HttpClientFactory`，因此当前实现**不支持证书热加载**：`otlp-tls-material` readiness 会重新读取并校验 authoritative files，baseline 尚未建立、读取/策略失败、material identity 被替换或已到期均为 `Unhealthy`；距离最早到期时间小于等于 15 分钟为 `Degraded`。本项目 readiness coordinator 对 `Degraded` 与 `Unhealthy` 都返回 HTTP 503，诊断只使用固定描述，不回显 path、PEM、private key、fingerprint 或原始异常。轮换必须创建新的 immutable/versioned Secret 并 rollout API/Worker；原地替换只会摘除 readiness，不会让已建立的 exporter transport 自动换证。

Windows 的 `SslStreamCertificateContext` 链构造可能把 intermediate 写入运行账户的 `CurrentUser\CA`。仓库测试生成的临时 PKI 现在只按本次生成证书的精确 thumbprint 做 best-effort 清理，并以 store count 前后不变作回归；生产代码不会猜测或删除系统证书库条目。Windows 服务必须使用专用服务账户，并把该账户证书库的基线、轮换增长、备份与退役清理纳入现场 runbook。

Kubernetes 基线分别使用 `coding-agent-docker-client-tls-v0000`、`coding-agent-api-otlp-client-tls-v0000` 与 `coding-agent-worker-otlp-client-tls-v0000` 三个 versioned immutable Secret；API 与 Worker OTLP client identity 禁止复用。source Secret 只挂载给 UID:GID `1654:1654` 的 non-root initContainer；应用容器只读挂载 `medium: Memory` 的 materialized snapshot，三个 regular non-link 文件必须为 `1654:1654`、mode `0400`。这是强制边界：Kubernetes projected Secret 的用户可见文件由 AtomicWriter 以指向 `..data` 的 symlink 发布，应用不能把 projected path 直接交给最终组件 no-follow reader。轮换必须创建新版本对象并 rollout，不能原地修改或依赖 `subPath` 热刷新。

### OTLP headers 与 shadow configuration 合同

`OpenTelemetry:Otlp:Headers` 是 exporter metadata 的唯一 authoritative 应用配置；Kubernetes API/Worker 仅允许通过各自 Secret 的 `OpenTelemetry__Otlp__Headers` key 注入该应用键。解析顺序与固定的 OpenTelemetry .NET 1.17.0 一致：先对完整字符串执行 URI unescape，再按逗号拆分 entry，并在每个 entry 的第一个等号处分隔 name/value。项目额外采用 defense-in-depth：编码前和解码后均最多 16,384 字符、最多 32 个 header、name 最多 128 字符、value 最多 4,096 字符；拒绝空 entry、缺少等号、非法/大小写重复 name、控制字符、surrogate 与 Unicode line/paragraph separator。空 value 合法，常见 `Authorization` 合法，但诊断绝不回显 value。

为避免 URI decode 改变配置结构，本项目有意拒绝 percent-encoded comma/equals（例如 `%2C`/`%3D`）；这比官方 SDK 的宽松接受集更严格，但后续 exporter 仍使用同一“整段先 decode”语义。`Host`、content/connection framing、`User-Agent`、trace propagation headers 以及所有 `grpc-` 前缀由 transport/propagator 控制，不能从配置覆盖。

标准 `OTEL_EXPORTER_OTLP_{ENDPOINT,HEADERS,PROTOCOL,TIMEOUT,INSECURE,CERTIFICATE,CLIENT_CERTIFICATE,CLIENT_KEY}` 及 traces/metrics/logs 对应 per-signal 变量都属于 shadow transport configuration，应用启动时 fail closed；per-signal compression 同样禁止。通用 `OTEL_EXPORTER_OTLP_COMPRESSION` 仅保留前述“受支持且必须与应用值一致”的兼容合同，而 Kubernetes 正式基线连它也禁止。静态/options/reflection/mutation 测试只能证明 parser、SDK option 与清单边界，不能证明真实 Collector 收到正确 auth header，也不能替代 header rotation/revocation、TLS/mTLS、wire behavior、queue/retry/backpressure 或 backend ingest 验收。

### OTLP exporter HTTPS 与明文风险接受合同

`OpenTelemetry:Otlp:Endpoint` 与 `OpenTelemetry:Otlp:AllowInsecureEndpoint` 共同定义 exporter 传输边界。Production 且 `OpenTelemetry:RequireExporterInProduction=true` 时，endpoint 必须是绝对 `https://` URI，并且 `AllowInsecureEndpoint=false`；此模式完全拒绝明文风险开关。非生产或显式关闭 required-exporter 策略时，`http://` 仍必须同时显式设置 `AllowInsecureEndpoint=true`，而 `https://` 必须保持 `false`，避免遗留风险接受在 endpoint 漂移后静默放开明文。exporter disabled 时也不得残留 endpoint、header 或 insecure flag。

`AllowInsecureEndpoint` 只表示对 **HTTP 明文传输** 的显式风险接受，不是跳过 HTTPS 证书校验、信任所有证书或关闭 hostname/SAN 检查。Kubernetes shared ConfigMap exact 固定 `OpenTelemetry__Otlp__Endpoint=https://otel-collector.observability.svc.cluster.local:4317` 与 `OpenTelemetry__Otlp__AllowInsecureEndpoint=false`；API/Worker role ConfigMap 和 API/Worker/migration/submission-operation workload 不得 override。静态 contract、reviewed manifest integration 与 target-cluster acceptance 都独立检查 exact 值，即使 live ConfigMap 被修改后重算 reviewed digest，HTTP 或 `true` 仍以 `configuration-invalid` fail closed。

本地 integration 已通过真实 Kestrel socket/TLS handshake 覆盖 HTTP/protobuf 的 HTTPS HTTP/1.1 与 gRPC 的 TLS HTTP/2：无客户端证书握手失败，正确客户端 leaf/intermediate chain 可认证，custom headers、`ForceFlush` 与非空 protobuf 均到达 wire。该证据验证的是本机自签 CA、当前 SDK 与自有 secure factory，不是目标 Collector、企业 PKI、吊销/轮换、CNI、queue/retry/backpressure 或 backend ingest 验收；生产仍必须在真实 API/Worker Pod 与真实 Collector 上完成这些现场 Gate。本轮不改变物理模型 POST/CONNECT、durable operation identity、`openai-transport/v8`、`semantic-kernel-json/v10` 或 replay manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### LLM provider 槽位指标

| 指标 | 类型与标签 | 语义 |
|---|---|---|
| `coding_agent.llm_provider_slots.in_use` | `ObservableGauge<long>`；`mode=durable|legacy` | 当前已取得的 LLM concurrency slot；同时包含正常执行与调用方已离开但物理请求仍未结算的 slot。 |
| `coding_agent.llm_provider_slots.abandoned_retained` | `ObservableGauge<long>`；`mode=durable|legacy`、`reason=hard-deadline|caller-cancelled` | 当前因 hard deadline 或 caller cancellation 已转交 settlement continuation、仍被保留的 slot；它是 `in_use` 的子集。 |
| `coding_agent.llm_provider_request.abandonments` | `Counter<long>`；`mode=durable|legacy`、`reason=hard-deadline|caller-cancelled` | 调用方离开时物理 provider request 尚未结算的累计事件。 |

两项 `ObservableGauge<long>` 从进程内固定标签组合的原子状态生成完整 current snapshot；一次 listener/exporter collection 失败不会因漏掉历史 `+1/-1` 而永久打歪下一次成功采集。它们仍按进程实例重建，进程/Pod 重启后从 0 重新开始；看板必须保留资源属性 `service.instance.id`，不能把重启归零解释为远端请求已取消或未计费。在 Kubernetes 清单中，`OpenTelemetry:ServiceInstanceId` 只提供 Pod UID prefix，应用启动时追加 32 字符 process-start UUID，因此同一 Pod 内 container/process restart 也会获得新实例标识；prefix 最多 222 字符，最终资源值最多 255 字符。不要再把 `service.instance.id` 复制成每条 metric measurement 的 tag。建议对 `abandoned_retained > 0` 持续、`in_use` 接近或达到 `Agent:MaxConcurrentLlmCalls`、以及 abandonment counter 持续增长告警；不要通过盲目调大并发上限掩盖 provider、代理、连接池或 endpoint 故障。

### Job 持久化

默认使用原子 JSON 文件，便于测试和离线运行：

```json
{
  "AgentJobs": {
    "Provider": "File",
    "StoragePath": "",
    "ImportLegacyJsonOnEmpty": true
  }
}
```

生产必须将 Job、Conversation 与 Action Journal 一并切换到 SQL Server。数据库、`agent` schema 和表由 migration 身份预先创建；运行时账号只授予 `AgentJobs`、RunAttempt、NodeExecution、ActionOperation、LlmOperation 与 LlmDispatchAttempt 所需的 `SELECT/INSERT/UPDATE`，Job Event、Conversation 与 ActionOperation Event 只允许 `SELECT/INSERT`，并授予 schema `VIEW DEFINITION`。不应授予 `db_owner`、DDL，append-only Event 表也不得授予 `UPDATE/DELETE`。连接字符串应保存在环境变量、密钥库或 .NET User Secrets，不要提交到仓库：

SQL durable Worker 的空队列轮询与故障重试是不同路径：`DurablePollIntervalMilliseconds` 控制正常空队列 cadence；SQL claim 抛错后按该值指数退避到 `DurablePollMaxBackoffSeconds`，并使用 `DurablePollJitterRatio` 打散多 Pod 同步重试。任一成功 claim 查询（即使返回空队列）都会清零连续失败计数。生产默认分别为 `500ms`、`30s`、`0.2`；监控 `coding_agent.durable_claim.errors{worker.kind,reason}` 与 `coding_agent.durable_claim.backoff{worker.kind,reason}`，其中固定低基数 `reason=fencing-token-exhausted` 表示租约 fencing token 已达 SQL `bigint` 上限并需要人工处置，`reason=claim-failed` 汇总其他数据库、网络、权限或 schema 异常。 运行期 admission denial 不计入 SQL claim failure：claim loop 把 gate 返回的 `RetryAfter` 作为不可提前的最短等待，再按 `WorkerAdmissionRetryJitterRatio` 增加均匀正向 jitter。生产默认 `0.2`，因此当前 5 秒 route/daemon denial 会在 5–6 秒间重试；run/decision loop 与不同 Pod 独立采样，恢复后触发的 fingerprint/probe 和 SQL claim 不再固定同相。监控 `coding_agent.worker.runtime_admission.retry_delay{worker.kind,reason}`；jitter 只改变下一次检查时间，不会在 denial 状态下放行。gate cache 的刷新还按 `WorkerAdmissionRefreshJitterRatio` 只向前缩短：生产默认 `0.2`，5 秒最大 freshness 窗口每次发布独立采样为 4–5 秒，不会把漂移检测上界延长到 5 秒之外。deployment-route 与 Docker readiness 都复用 claim gate 的同一 single-flight decision/cache，避免 readiness 另起一轮 fingerprint/daemon probe；监控 `coding_agent.worker.runtime_admission.refresh_delay{gate=deployment-route|docker-daemon}`。

SQL Job Store 启动时只投影非终态任务，并为每个活动任务加载最近 `MaxEventsPerJob` 条事件；终态历史通过 `LoadJobAsync` 按需读取，SSE 使用 `EventReadBatchSize`（默认 250）在 SQL 端分页并连续排空，支持 query `after` 和标准 `Last-Event-ID` 断点续传。容量可观测性由 `coding_agent.job_store.startup_projection.duration/jobs/events/errors` 与 `coding_agent.job_events.page_read.duration/size/errors` 提供；这些指标只携带低基数 `outcome` 标签，不包含 JobId、cursor、路径、Prompt 或源码。启动投影保留一次 Activity，SSE 空轮询不为每页创建 span，避免 trace 风暴。`MaxEventsPerJob` 只限制进程内 snapshot/恢复投影，不会删除 `agent.AgentJobEvents`；SQL 事件仍 append-only，长期 retention、归档、容量压测和恢复演练必须由独立受控运维流程完成。

SSE 还使用独立的每 API 副本并发准入：`AgentJobs:MaxConcurrentEventStreams` 默认 64、允许 1 到 4096，所有 API Key 共享同一预算，`QueueLimit=0`，普通 Job GET/create/cancel 等请求不占该预算。容量耗尽立即返回 `429`、`Retry-After: AgentJobs:EventStreamRetryAfterSeconds`（默认 1、允许 1 到 60）和固定 title `Job event stream capacity exhausted`；这不会改变全局/Operator fixed-window limiter 的原窗口 `Retry-After` 与 `Request rate limit exceeded` 语义。`coding_agent.job_events.streams.active` 与 `.rejected` 不携带 JobId、API Key、cursor 或路径；active permit 在客户端断开、取消或终态关闭时通过 `finally` 释放。该限制是 per-replica，不是跨 Pod semaphore；集群理论上限约为 `API replicas × MaxConcurrentEventStreams`，上线必须联合验证 LB 分配、HTTP/2 streams、Kestrel connections、SQL 空轮询、Pod drain 与重连风暴，不能通过轮换 Key、无限排队或盲目扩容绕过容量结论。

事件流生命周期同时绑定 request abort 与 `.NET Host ApplicationStopping`。停机信号会取消 durable event page、Job snapshot、response write/flush 与 300ms poll delay；响应尚未开始时 best-effort 返回 `503`、configured `Retry-After`、title `Agent event stream service is stopping`、code `event_stream_stopping` 和 `retryable=true`，若客户端恰好并发断开则吞掉预期的 cancellation/IO/disposed-stream 竞态。响应已经开始时直接结束 SSE，客户端必须从最后确认 cursor 恢复。已准入 Job 若从权威存储消失，空页后的 snapshot miss 会以 `job_missing` 关闭，不再 heartbeat 或无限 poll。`coding_agent.job_events.streams.closed{outcome}` 只允许 `application_stopping|client_cancelled|error|job_missing|terminal` 五个低基数结果。

同源浏览器只接受 canonical 正整数 delta-seconds `Retry-After`，范围固定为 1–3600 秒；服务端值是不可提前的 floor，floor 之后只增加 1–30 秒正向 jitter，普通网络重连继续使用 0.8–1.2 jitter。SSE 或恢复 GET 返回 `404` 时清除当前 tab 的 active-job 状态并停止无限重连。Kubernetes API Deployment 当前以 `preStop sleep 15` 先等待 endpoint/LB 摘除，再由 SIGTERM 触发上述 ApplicationStopping drain，`terminationGracePeriodSeconds=120` 提供剩余关闭预算；该时序、edge `Retry-After` 保留、跨 Pod cursor 恢复和重连风暴仍必须在真实 Ingress/LB/Kubernetes rollout 中验收。

Durable Worker 的本地终态只是一份待提交 projection：在携带 lease 的 fenced `SaveLeasedAsync` 成功前，`GET /api/agent/jobs/{jobId}` 不会暴露该终态，而是重新读取并返回 durable row；若 winner 已用更高 fencing token 提交另一份终态，loser 会立即标记 lease lost、取消旧执行并把缓存收敛到 winner snapshot。这样 API 不会短暂返回未持久化、重启后消失或属于 fenced-out Worker 的成功结果。该保证已有“终态提交被阻塞时仍返回 durable Running”和“takeover winner 覆盖 loser 终态”的确定性竞态测试；真实 SQL Server 多节点、网络分区与进程崩溃仍须在生产候选环境验收。

SQL durable 模式还把 `_jobs` 明确定义为活动执行/短期读取 projection，而不是历史事实库。startup projection、按需 store read、幂等 replay、decision/cancellation/authority reconcile，以及成功释放 fenced lease 的终态持久化，都会用 exact key/value compare-remove 驱逐同一个无 lease 终态实例；并发 claim 已替换的新 fenced state 不会被误删。`SaveLeasedAsync=false` 是明确的 fence rejection：任何 loser projection 都会在清除 lease 前从 cache 精确移除，且后续 freshness 选择看到 `LeaseLost` 时必须让 durable snapshot 获胜，即使 stale loser 的本地 event sequence 更高。网络异常或结果未知的写入仍保留带 lease projection 并通过 authority read 对账，不能把未知结果当作已失败重发。File/local 模式不改变，终态仍由进程内 state 提供。

监控 `coding_agent.job_cache.terminal_evictions{reason}`；`reason` 只允许 `persisted`、`store-read`、`replay`、`startup-projection`、`decision-reconcile`、`cancellation-reconcile`、`authority-reconcile`、`lease-rejected`。正常历史 GET 会增加 `store-read`，这表示受控驱逐而不是错误；`lease-rejected` 必须与 `coding_agent.leases.lost`、Worker 日志和 SQL fencing 状态关联调查。该 counter 不是 current cache size，也不能单独证明内存稳定。正式上线前仍要在大终态历史、真实 SQL、多个 API/Worker 下进行数小时 soak，记录 working set、GC pause/heap、SQL QPS 与 Job read p95/p99；本地 fake/static 回归不属于这项生产容量验收。

只读容量工具 `CodingAgent.EventBenchmarks` 使用正式 store 的 startup projection 与分页读取路径，生成 `coding-agent-event-benchmark/v2` JSON。无 policy 的运行始终是 advisory；正式 Gate 只允许 SQL provider，并要求 strict `coding-agent-event-benchmark-policy/v1` exact bytes、reviewed lowercase SHA-256、no-replace `--output`、固定 workload shape、稳定数据集、完整性干净和 SLO 全部通过。工具在读取前计算总 Event/page-read workload，运行时再次硬限制；每个 measured trial 都检查 Sequence、JobId、count、`LastEventSequence`、页面上限和 cursor。退出码 2/3/4/5、报告/摘要缺失或 policy digest 不符都阻断上线。完整用法见 [`docs/event-store-benchmark.md`](docs/event-store-benchmark.md)。File provider 只能验证 CLI/报告/隐私合同，**不等于真实 SQL Server 容量验收**。
脱敏导出工具 `CodingAgent.TrajectoryExport` 为单个已终态 Job 生成 `coding-agent-trajectory/v1`、`coding-agent-trajectory-redaction/v1` metadata-only artifact。它保留状态、聚合计数、验证摘要、Sequence/相对时间和受控 Event category，但永不输出 Job/Run/Conversation/source 标识、Task/Prompt/Message、路径/sourceIdentity、计划/Patch/源码、命令/输出、失败文本或 Commit SHA。只有 terminal、stable、non-empty、未截断且完整的 trajectory 返回 0；退出码 3/4 阻断上线。完整合同与生产 Gate 见 [`docs/trajectory-export.md`](docs/trajectory-export.md)。File 样例不能替代真实 SQL、权限、多节点或故障注入验收。
只读 retention 计划工具 `CodingAgent.EventRetention` 支持 `coding-agent-event-retention-plan/v1` 与 `/v2`：两者都只选择 cutoff 之前的 Succeeded/Failed/Cancelled Job，执行两次 discovery 和有限样本分页重放，并检查 Sequence、count、`LastEventSequence`、cursor、时间顺序、截断与源变化。v1 保持 aggregate-only；显式 `--binding-key-env` 生成的 v2 额外用 keyed HMAC 绑定 plan-time candidate set，不公开 Job ID。两者都固定 `readOnly=true`、`destructiveActionsEnabled=false`。完整合同见 [`docs/event-retention-plan.md`](docs/event-retention-plan.md)。File 基线只验证计划器与隐私合同，不替代真实 SQL 查询计划和一致性验收。

加密归档工具 `CodingAgent.EventArchive` 已落地 `coding-agent-event-archive-manifest/v1`、每 Job gzip + AES-256-GCM segment、派生 HMAC/SHA-256、source 双遍读取、staging 原子发布和发布后只读 verifier。create 必须绑定近期 clean retention plan 与完全相同的 cutoff；v1 继续兼容 aggregate-only evidence，v2 要求匹配的独立 binding key 并验证 candidate-set commitment，可检测 aggregate 相同的 Job 成员替换。full verify 可生成独立 HMAC-authenticated evidence；无 archive key 的 `verify-evidence` 默认只信任 exact current verifier artifact，或接受 digest-pinned、最长 366 天、只含 reader-supported schema 的严格 reviewed allowlist，并输出 evidence-check `/v2` compatibility 结果。`record-custody` / `verify-custody` 把 authenticated evidence、当前 encrypted copy 与 caller-supplied、SHA-256 pinned 的外部 immutable-storage observation 绑定成独立 HMAC receipt；它不调用云 API、不上传或修改对象，也不等价于 WORM 验收、公钥签名或 transparency。`CodingAgent.EventArchive` 本身仍没有 source delete/update/truncate 或 restore mutation；恢复写入由独立的 `CodingAgent.EventArchiveRestore` 承担。clean archive verify 只证明可认证、可解密、可读取和语义完整，不能代替恢复执行或生产灾备验收。完整合同和上线 Gate 见 [`docs/event-archive.md`](docs/event-archive.md)。

### Event Archive 隔离恢复

`CodingAgent.EventArchiveRestore` 是与只读 archive identity、API 和 Worker runtime 分离的高权限运维工具。它只恢复到新的 File 目录，或带受审 marker 的空 SQL Server 隔离库；禁止 merge、overwrite、跨 provider 恢复、schema migration 和连接生产 store。恢复前先由正式 verifier 完整读取一次 archive，再由独立 reader 做 semantic pass，最后在写目标时第三次完整读取；commit/publish 前必须对目标回读并比较 Job/Event count 与用途隔离 key 计算的 semantic HMAC。archive key、restore-evidence key、SQL connection string 和 target marker 只能通过命名环境变量输入，archive key 与 evidence key 的实际字节材料必须不同。

恢复 CLI 的项目依赖也与 runtime 解耦：`CodingAgent.EventArchiveRestore` 只引用 `CodingAgent.Domain`、`CodingAgent.EventArchive.Core` 和其传递依赖 `CodingAgent.EventRetention.Core`，不引用 `CodingAgent.Api`、Application、Infrastructure 或旧的 archive/retention executable。CLI/Core 分层既避免把 API 配置、`App_Data`、static web assets、OpenTelemetry、Semantic Kernel/OpenAI 等 runtime surface 带进高权限恢复 artifact，也让 archive/retention 的共享格式与读取逻辑保持单一实现。

所有新 `restore` 和 `recover-evidence` 都必须提供 detached `--runtime-policy <strict-read-only-json>`。当前 schema 是 `coding-agent-event-archive-restore-runtime-policy/v1`，要求 image、tool artifact、sandbox、environment、egress、workload identity 和 policy attestation 七个 canonical 大写 SHA-256 claim：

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

bundle 必须是不与 archive、target、evidence 或 prepared receipt 重叠的 detached regular non-reparse file，最大 64 KiB，使用无 BOM/NUL/CR 的 UTF-8 并以 LF 结尾；duplicate、unknown、missing member 或非 canonical digest 都 fail closed。工具同时绑定原始 bundle bytes SHA-256 与 canonical claims SHA-256。direct restore 在 prepared receipt 和 final evidence 前总计读取三次并要求 byte-stable；recovery 读取两次并要求 byte-stable，即使 claims 相同而 raw bytes 漂移也拒绝。**该 bundle 是 operator/controller-supplied expectation，不是 observation**。

所有新 `restore` / `recover-evidence` 还必须同时提供 `--runtime-observation`、`--runtime-observation-trust-bundle`、受保护发布输入提供的 lowercase trust-bundle SHA-256，以及 observation/trust-bundle sequence floor。observation 是 `application/vnd.in-toto+json` DSSE envelope，payload 为 in-toto Statement v1，使用组织固定的 ECDSA P-256/SHA-256 P1363 key；验证器要求 image/tool/sandbox/environment/egress/workload-identity/policy-attestation 与 runtime-policy exact binding，并要求 read-only mount、sentinel secret、deny-egress 在内的十项检查全部为 true，同时验证有效期、key/observation revoke、bundle/observation anti-rollback。direct 对 policy 和 observation 各读取三次，recovery 各读取两次且 raw bytes 必须稳定。该签名证明 pinned organizational key 对 exact short-lived statement 签名，不独立证明 observer 正确读取了 Kubernetes `Pod.status.containerStatuses[].imageID`、Bound ServiceAccount Token/TokenReview 或 admission 状态，也不证明集群确实强制执行这些控制；历史 `verify-evidence` 只认证 evidence 内嵌的 observation binding，不重新读取原 DSSE、trust bundle 或当前集群状态，也不替代 Fulcio/Rekor、KMS/HSM/WORM 和真实 SQL/Kubernetes/HA/RTO/RPO 验收。

File 目标示例：

```powershell
$env:CODING_AGENT_EVENT_ARCHIVE_KEY = '<由 secret provider 注入的 32-byte base64 archive key>'
$env:CODING_AGENT_EVENT_ARCHIVE_RESTORE_EVIDENCE_KEY = '<不同的 32-byte base64 evidence key>'
$runtimePolicy = 'F:\nestore-drill\policy\nuntime-policy.json'
$runtimeObservation = 'F:\nestore-drill\observation\nuntime-observation.dsse.json'
$runtimeObservationTrustBundle = 'F:\nestore-drill\observation\trust-bundle.json'
$runtimeObservationTrustBundleSha256 = '<64 lowercase hex from protected release input>'
$runtimeObservationMinSequence = 1
$runtimeObservationMinTrustBundleSequence = 1
dotnet run --project .\tools\CodingAgent.EventArchiveRestore\CodingAgent.EventArchiveRestore.csproj -c Release --no-build -- restore --archive F:\immutable-copy\coding-agent-events\batch-2026-08-17 --key-env CODING_AGENT_EVENT_ARCHIVE_KEY --target-provider file --target F:\nestore-drill\jobs --evidence F:\nestore-drill\evidence\nestore.json --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_EVIDENCE_KEY --runtime-policy $runtimePolicy --runtime-observation $runtimeObservation --runtime-observation-trust-bundle $runtimeObservationTrustBundle --runtime-observation-trust-bundle-sha256 $runtimeObservationTrustBundleSha256 --runtime-observation-min-sequence $runtimeObservationMinSequence --runtime-observation-min-trust-bundle-sequence $runtimeObservationMinTrustBundleSequence --json
```

SQL 目标必须先在专用空数据库中运行 `docs/sql-server-schema.sql`，再以 migration 身份应用 `deploy/sql/event-archive-restore-target.sql`。写入恢复 login/user 只加入 `coding_agent_event_archive_restore`；证据恢复必须使用另一个 login/user，且只加入 `coding_agent_event_archive_restore_recovery`。provisioning 只使用 SQL Server 实际存在的 DENY；SQL Server 不存在 database-wide `IMPERSONATE ANY USER`，因此 executable 会枚举当前 user token 对每个 `USER::principal`（包括 certificate-mapped `C` 与 asymmetric-key-mapped `K` database user）的 effective impersonation，并在 EngineEdition `1/2/3/4/8` 枚举包括 certificate-mapped `C` 与 asymmetric-key-mapped `K` login 在内的 specific login impersonation；Azure SQL Database `EngineEdition=5` 不执行 SERVER/LOGIN securable query，只执行 database-scope contract；logical server login、`loginmanager`、Microsoft Entra/external administrator 与 IAM 必须由部署审计独立复核。未知 edition fail closed。它还拒绝 impersonated server context、required isolated role 缺失、额外 database role、column-level mutation、database/schema covering permission 与 agent object `EXECUTE`。写入恢复要求 exact database name、`ApplicationIntent=ReadWrite` 和 marker SHA-256，并在 `Serializable` transaction 中锁定空表、写入、严格回读和 semantic compare 后才 commit。证据恢复连接使用 `ApplicationIntent=ReadOnly`，但它只是路由意图，不是权限边界；真正边界是独立 SELECT-only role、有效 DENY、人工 IAM/ownership 审计和 executable permission preflight：

```powershell
$env:CODING_AGENT_EVENT_ARCHIVE_RESTORE_SQL = '<由 secret provider 注入的最小权限连接串>'
$env:CODING_AGENT_EVENT_ARCHIVE_RESTORE_MARKER = '<64 位大写十六进制 marker SHA-256>'
dotnet run --project .\tools\CodingAgent.EventArchiveRestore\CodingAgent.EventArchiveRestore.csproj -c Release --no-build -- restore --archive F:\immutable-copy\coding-agent-events\sql-batch-2026-08-17 --key-env CODING_AGENT_EVENT_ARCHIVE_KEY --target-provider sqlserver --connection-string-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_SQL --expected-database CodingAgentEventRestoreDrill --target-marker-sha256-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_MARKER --evidence F:\nestore-drill\evidence\sql-restore.json --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_EVIDENCE_KEY --runtime-policy $runtimePolicy --runtime-observation $runtimeObservation --runtime-observation-trust-bundle $runtimeObservationTrustBundle --runtime-observation-trust-bundle-sha256 $runtimeObservationTrustBundleSha256 --runtime-observation-min-sequence $runtimeObservationMinSequence --runtime-observation-min-trust-bundle-sequence $runtimeObservationMinTrustBundleSequence --json
```

新写入的 prepared receipt 是 `coding-agent-event-archive-restore-prepared-receipt/v3`，final evidence 是 `coding-agent-event-archive-restore-evidence/v4`，只读 checker 输出 `/v4`。v4 evidence 必须认证并精确匹配 sibling `<evidence>.prepared.json` v3 receipt 及其原始文件 SHA-256，并同时绑定 restore/publication runtime-policy 与 signed runtime-observation。legacy receipt v1/v2 和 evidence v1/v2/v3 只保留只读验证兼容；只有 observation-bound v3 receipt 可启动新的 evidence recovery。

正常 restore 会在 target commit/publish **之前**写入 authenticated v3 prepared receipt，并在 commit 后重新打开 committed target 做独立 readback；只有 readback、archive、receipt、restore-time runtime policy 与 runtime observation 完全匹配后才发布 direct v4 evidence。prepared receipt 绝不是成功信号。如果 target 已成功但 final evidence 写入失败，且 evidence 仍不存在，可运行只读 `recover-evidence`。SQL recovery 必须切换为只属于 `coding_agent_event_archive_restore_recovery` 的独立连接；recovery 可使用与原 restore 不同的当前 runtime policy/observation，v4 evidence 顶层保留 receipt 中原 restore runtime bindings，publication 记录当前 recovery runtime bindings，policy 和 observation 均为 `ReadPasses=2`、`StableAcrossPasses=true`：

```powershell
$env:CODING_AGENT_EVENT_ARCHIVE_RESTORE_RECOVERY_SQL = '<独立 SELECT-only recovery 连接串>'
$recoveryRuntimePolicy = 'F:\nestore-drill\policy\necovery-runtime-policy.json'
$recoveryRuntimeObservation = 'F:\nestore-drill\observation\necovery-runtime-observation.dsse.json'
$recoveryRuntimeObservationTrustBundle = 'F:\nestore-drill\observation\necovery-trust-bundle.json'
$recoveryRuntimeObservationTrustBundleSha256 = '<64 lowercase hex from protected release input>'
$recoveryRuntimeObservationMinSequence = 1
$recoveryRuntimeObservationMinTrustBundleSequence = 1
dotnet run --project .\tools\CodingAgent.EventArchiveRestore\CodingAgent.EventArchiveRestore.csproj -c Release --no-build -- recover-evidence --archive F:\immutable-copy\coding-agent-events\sql-batch-2026-08-17 --key-env CODING_AGENT_EVENT_ARCHIVE_KEY --target-provider sqlserver --connection-string-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_RECOVERY_SQL --expected-database CodingAgentEventRestoreDrill --target-marker-sha256-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_MARKER --evidence F:\nestore-drill\evidence\sql-restore.json --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_EVIDENCE_KEY --runtime-policy $recoveryRuntimePolicy --runtime-observation $recoveryRuntimeObservation --runtime-observation-trust-bundle $recoveryRuntimeObservationTrustBundle --runtime-observation-trust-bundle-sha256 $recoveryRuntimeObservationTrustBundleSha256 --runtime-observation-min-sequence $recoveryRuntimeObservationMinSequence --runtime-observation-min-trust-bundle-sequence $recoveryRuntimeObservationMinTrustBundleSequence --json
```

```powershell
dotnet run --project .\tools\CodingAgent.EventArchiveRestore\CodingAgent.EventArchiveRestore.csproj -c Release --no-build -- verify-evidence --evidence F:\nestore-drill\evidence\sql-restore.json --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_RESTORE_EVIDENCE_KEY --json
```

Production CI 以 `UseAppHost=false` 发布独立 `event-archive-restore` artifact，生成 canonical SQL SHA-256 与 `published-help.txt`，随后运行 `validate_event_archive_restore_artifact.py`。该 fail-closed Gate 拒绝 symlink/reparse payload、`.exe`、`appsettings*`、`App_Data`、static web assets、sibling deps/runtimeconfig、未审查的一方文件和 API/Application/Infrastructure、archive/retention CLI、ASP.NET、Semantic Kernel/OpenAI/OpenTelemetry 依赖漂移；成功后才原子写入 `validation-report.json`。报告绑定文件数/总字节、entrypoint/deps digest、SQL digest 和 exact first-party closure，但它不是 provenance、签名、KMS/WORM、SQL 灾备或生产恢复验收。恢复工具仍不会被复制进 API/Worker runtime image。

final evidence 在 File publish 或 SQL commit 以及独立 committed-target readback **之后**写入；若目标已成功而 evidence I/O 失败，命令会返回失败，但不得向同一非空目标盲目重跑，也不得复用现有 prepared receipt 发起新的 restore。先确认 evidence 不存在、隔离 target/archive/receipt/runtime-policy/runtime-observation/trust-bundle、核对输入 hash 与 sequence floor，再运行只读 `recover-evidence`；recovery 不覆盖 evidence，不写 archive/target/receipt，成功后必须再执行 `verify-evidence`。recovered evidence 只证明 recovery readback 时当前 authenticated archive、当前 authenticated v3 receipt、当前 target 与声明的 restore/publication policy/observation bindings exact match，不能证明原始 commit 时间、commit 到 recovery 之间没有篡改、四者属于单一原子事务，也不等于 observer 正确读取 Kubernetes、真实 image admission、sentinel secret、read-only mount、deny-egress、OIDC/Fulcio/Rekor/KMS/HSM、WORM、SQL failover/network partition、权限拓扑、RTO/RPO 或故障注入验收。

生产 Worker 的 `AgentJobs:ShutdownDrainSeconds` 默认 120 秒，合法范围 1 到 3600 秒。`.NET Host` 会在任何 hosted service 的 `StopAsync` 之前触发 `ApplicationStopping`，本实现把它作为进程级停机线性化点：立即关闭 run/decision execution admission、取消 claim I/O、队列读取和 claim backoff；已接纳的 run、Worker decision 以及 Combined 模式 inline decision 都进入同一个 active-execution barrier，继续 SQL lease heartbeat，直到从该信号起算的 drain deadline。deadline 内完成则正常提交结果；超时后普通 run 以 fenced write 恢复为 `Queued/Pending` 并写入 `job.interrupted`，审批 decision 保留 `ApprovalIntegrating/Rejecting` 意图并写入 `approval.recovery-scheduled`。停机竞态中晚返回的 claim 会在任何副作用开始前释放租约，run 还会记录 `job.claim-released`。

停机有三个互不混用的 cancellation domain：claim I/O / execution admission、已接纳 execution、finalization hard deadline。并发或 caller-cancelled 的 `StopAsync` 只 join 唯一的 signal-anchored coordinator；caller 放弃等待不会重置预算或解除 deadline。admission 关闭状态、`worker.draining` 激活和两个 signal-anchored timer 在同一线性化锁内发布，任何并发 `StopAsync` 都不能在 timer 尚未 armed 时先完成 coordinator，也不能在 coordinator 已清理后再留下错误的 draining gauge。`AgentJobs:ShutdownFinalizationReserveSeconds` 默认 30 秒、合法范围 1 到 600 秒，`HostOptions.ShutdownTimeout` 会被提升到至少 `ShutdownDrainSeconds + ShutdownFinalizationReserveSeconds`。drain deadline 后 execution token 被取消，用 reserve 完成 fenced requeue/recovery 与 telemetry；hard deadline 后即使不合作执行仍未返回，Worker 也停止无限续租并把接管交给 lease expiry + fencing，旧执行的迟到写入会被拒绝。

Worker 清单不配置被动 `preStop sleep`：Kubernetes 会在执行 `preStop` 前启动 termination grace 倒计时，并在 hook 完成后才向容器发送 TERM；被动等待会让 durable claim loop 继续领取任务并白白消耗停机预算。Worker 没有 Service 流量需要先摘除，因此 Pod termination 立即触发 SIGTERM/宿主 drain，默认预算为 `drain 120s + finalization 30s = 150s < terminationGracePeriodSeconds 180s`。`coding_agent.worker.active_jobs{worker.kind=run|decision}` 与 `coding_agent.worker.draining` 都是 `ObservableGauge<long>`；`worker.kind` 只允许固定低基数值 `run|decision`。`coding_agent.worker.drain.forced` counter、`coding_agent.worker.drain.duration` histogram 及相关日志都属于 best-effort telemetry：listener/exporter/记录或日志失败不得影响 admission、active execution ownership、deadline 后 cancellation 或 drain 完成。两项 current gauge 按进程实例重建并在重启后归零，看板必须保留资源属性 `service.instance.id`，不能把归零解释为自然排空或远端副作用已停止。这些语义已有进程内与真实 Generic Host 顺序集成测试，但仍需在真实 Kubernetes、SQL Server、SIGTERM/SIGKILL 和实际 OTLP exporter 下验收。

```powershell
dotnet user-secrets set "AgentJobs:Provider" "SqlServer" --project .\src\CodingAgent.Api
dotnet user-secrets set "AgentConversations:Provider" "SqlServer" --project .\src\CodingAgent.Api
dotnet user-secrets set "AgentJournal:Provider" "SqlServer" --project .\src\CodingAgent.Api
dotnet user-secrets set "ConnectionStrings:CodingAgent" "<sql-server-connection-string>" --project .\src\CodingAgent.Api
```

当 SQL 表为空且 `ImportLegacyJsonOnEmpty=true` 且 legacy JSON 源非空时，必须同时显式设置 `AgentJobs:LegacyJsonImportOwner:TenantIdSha256` 与 `AgentJobs:LegacyJsonImportOwner:PrincipalIdSha256` 为受审 canonical lowercase SHA-256。导入的 Job、payload/result owner 与幂等命名空间全部绑定到该 owner；缺一个、格式非法或未配置都会使 SQL Job Store 初始化 fail closed，不会自动绑定 `LocalDevelopment`。原 `App_Data/jobs` JSON 始终保留作审计/恢复输入。

Production 启动时强制 `AgentJournal:Provider=SqlServer`，并校验 Action Journal schema、索引和最小权限契约。运行时只校验，不自动建表、补列或修复权限；必须先由显式 migration Job 执行 `docs/sql-server-schema.sql`。schema 不兼容时 API/Worker fail closed，`/health/ready` 也会返回 unhealthy。

SQL Conversation payload 使用严格 UTF-8 byte budget：默认 `MaxContentUtf8Bytes=2,000,000`、`MaxPayloadUtf8Bytes=8,000,000`、`MaxReadBatchPayloadUtf8Bytes=32,000,000`，进程级可配置硬上限分别为 `8,000,000`、`32,000,000`、`64,000,000` bytes。写入在打开 SQL 连接前完成最坏情况 metadata/payload 预检，并通过 byte-capped stream 序列化，非法 UTF-16 或 JSON escaping 膨胀会 fail closed。读取查询把 `DATALENGTH(Payload)` 放在 `Payload` 前并使用 `SequentialAccess`；在 `GetString` 前检查单项/批次上限，物化后再做精确 UTF-8 byte count 与关系键/metadata 一致性校验。

当前 durable operation 覆盖 Planner、Developer patch/session action、PatchJudge、Reviewer fan-out 的 LLM identity，Orchestrator 与 Developer 候选的固定 dotnet command、Developer 候选逐文件 create/update/delete，以及正式源码集成 `PatchApplier` 的逐文件 apply/rollback patch-set。LLM provider 响应先保存 raw checkpoint 再解析；command/file side effect 先冻结 identity，再写 immutable receipt 并验证。`Authorized`/`Indeterminate`、未知 test dispatch、已派发文件的模糊物理状态都必须 fail closed 或进入 `ManualRecovery`。Git worktree 创建已额外关闭 `worktree add` 成功到 marker 写入之间的特定崩溃窗口。Developer logical session 已冻结 parent baseline、session/workspace incarnation，并记录 `Prepared/Materialized/Completed/ManualRecovery/Aborted`。`Completed` 现在同时持久化独立、first-write-wins 的 immutable `CodePatch` 结果；当前 writer 使用 schema v2 lossless canonical JSON，在 property 排序与固定 enum/encoder 规则下保留源码 CR/LF 和 Unicode code point，并以 SHA-256 校验。reader 只兼容 legacy normalized v1 与 v2；接管先完整反序列化并校验 checkpoint/result generation、schema/hash、canonical bytes、original-content hash、work-item identity 与 portable 规范相对路径，然后直接返回结果，不计算 baseline、不加载 round step journal、不调用模型、也不创建物理 session。`Aborted` 与 `ManualRecovery` 继续在 materialization 前 fail closed；随机物理副本删除仍由 Worker-local cleanup custody 状态机负责。这里的承诺仍只是 **每次 durable authorization 最多一次自动派发 + accepted observation/Completed result 的 durable first-write recording**，不是 provider、进程、Git 或文件系统的物理 exactly-once；Git commit/cherry-pick/cleanup、Host process 外部对账、任意 Docker lifecycle、容器证据丢失后的自动判定与完整 Node checkpoint 仍未覆盖；当前只关闭 Docker-backed 固定 dotnet command 在受信容器证据仍存在时的特定窗口。lease 检查与 OS 原子 rename/delete 也无法组成同一事务，外部并发写仍必须依靠源码互斥、内容证明和恢复校验。

主要配置：

```json
{
  "Agent": {
    "MaxReviewIterations": 3,
    "ReviewerFanOut": 4,
    "MaxBuildFixIterations": 2,
    "MaxParallelism": 6,
    "DeveloperCandidateCount": 3,
    "MaxDeveloperCandidateCount": 4,
    "MaxConcurrentLlmCalls": 24,
    "MaxLlmCallsPerRun": 256,
    "MaxRunDurationSeconds": 3600,
    "MaxAgentPromptCharacters": 1000000,
    "MaxDeveloperContextCharacters": 600000,
    "MaxPatchJudgeInputCharacters": 500000,
    "MaxConversationEntriesInPrompt": 30,
    "MaxConversationMessageCharacters": 4000,
    "MaxConversationPromptCharacters": 120000,
    "MaxPlannerFileEntries": 5000,
    "MaxPlanSteps": 48,
    "MaxDependenciesPerStep": 24,
    "MaxAllowedPathsPerStep": 64,
    "MaxTargetFilesPerStep": 64,
    "MaxRepeatedPatchSelections": 3,
    "MaxDeveloperToolRounds": 24,
    "MaxDeveloperLlmCalls": 24,
    "MaxDeveloperReadFiles": 40,
    "MaxDeveloperSearches": 20,
    "MaxDeveloperWrites": 12,
    "MaxDeveloperBuilds": 4,
    "MaxDeveloperTests": 4,
    "MaxRepeatedDeveloperActions": 2,
    "MaxDeveloperActionCyclePeriod": 5,
    "DeveloperActionCycleRequiredRepeats": 4,
    "MaxDeveloperObservationCharacters": 60000,
    "MaxDeveloperTotalPromptCharacters": 500000,
    "MaxPatchFiles": 20,
    "MaxPatchCharacters": 500000,
    "MaxFilePatchCharacters": 200000,
    "CommandTimeoutSeconds": 180,
    "MaxCommandOutputLength": 100000,
    "MaxIndexFileBytes": 2000000,
    "MaxIndexedFileCharacters": 80000,
    "MaxProjectIndexCharacters": 1500000,
    "MaxProjectTreeEntries": 250000,
    "MaxValidationFeedbackCharacters": 120000,
    "MaxWorkspaceFiles": 100000,
    "MaxWorkspaceTreeEntries": 250000,
    "MaxWorkspaceBytes": 5000000000,
    "MaxWorkspaceFileBytes": 512000000,
    "MaxSemanticSymbols": 20000,
    "MaxSemanticReferences": 100000
  },
  "AgentConversations": {
    "Provider": "SqlServer",
    "MaxContentUtf8Bytes": 2000000,
    "MaxPayloadUtf8Bytes": 8000000,
    "MaxReadBatchPayloadUtf8Bytes": 32000000
  },
  "AgentSecurity": {
    "AllowedWorkspaceRoots": ["D:\\Projects"],
    "AllowedExecutables": ["dotnet", "git"]
  },
  "SourceMutationLock": {
    "SqlAcquireTimeoutSeconds": 30,
    "SqlCleanupTimeoutSeconds": 15,
    "IdentityMode": "Path",
    "RequireGitWorktreeCustody": false,
    "GitWorktreeCustodyAcquireTimeoutSeconds": 10,
    "RequireSignedBindings": false,
    "BindingSignatureHeaderName": "X-Agent-Source-Binding-Signature"
  }
}
```

`AllowedWorkspaceRoots` 必须显式包含目标项目。生产环境不要配置磁盘根目录。Production Worker 还必须将 `SourceMutationLock:IdentityMode` 设为 `Explicit`，并由受信控制面把稳定 `sourceIdentity` 注入每个任务。Production API 还强制 `RequireSignedBindings=true`，且只在 API Pod 中通过 Secret 注入一个或多个至少 32 UTF-8 bytes 的 HMAC Key；Worker 不得获得这些 Key。Production Worker 还必须把 `SqlAcquireTimeoutSeconds` 配置为 `1..300` 秒（仓库生产默认值为 `30`），禁止用 `-1` 让 `sp_getapplock` 无限等待；`SqlCleanupTimeoutSeconds` 必须为 `1..120` 秒（生产默认 `15`），并作为 monitor、command gate、显式 release 与 dedicated session disposal 共用的单一总 custody window，不能为每个阶段重新计时；同时必须设置 `RequireGitWorktreeCustody=true`，并把 `GitWorktreeCustodyAcquireTimeoutSeconds` 配置为 `1..300` 秒。任一配置缺失、关闭或越界都会使启动/健康检查 fail closed。SQL acquire/probe/release 只接受 exact 单 result set、单 row、具名强类型非 NULL receipt：acquire/probe 的 mode 必须逐字节等于 `Exclusive`，release 必须返回 documented `0` 且 mode 逐字节等于 `NoLock`；未知正数、类型/列/行数漂移和尾随 result set 一律拒绝。无论显式 release 是否失败，专用 non-pooled session 都仍会关闭，作为最终释放保险。cleanup coordinator、release 与 session-dispose 的潜在同步阻塞入口使用 dedicated long-running scheduler，不依赖 ThreadPool worker 可用性，避免 worker starvation 阻止 custody 释放启动；provider 调用还通过进程级 64 路 non-waiting admission gate 限制并发专用线程，容量耗尽时立即拒绝新调用、继续尝试 session disposal，并以 `Server-side release or session cleanup completion is unconfirmed` fail closed，避免故障 provider 导致无界线程增长。`coding_agent.sql_project_lock.cleanup_dispatch.in_use` 暴露当前进程已占用的 cleanup provider admission，`coding_agent.sql_project_lock.cleanup_dispatch.rejections{phase=release|session-dispose}` 只使用固定低基数 phase 记录饱和拒绝；前者持续接近 `64` 或后者出现任何增量都应触发告警和 SQL/网络/provider thread dump 排查。telemetry observer 故障不得改变 admission、exception、release/disposal ordering 或 custody 结果。若总 cleanup window 到期，lease 永久 fail closed、所有 disposer 收到同一 `ProjectLockCleanupTimeoutException`，并异步启动 terminal best-effort close/dispose；该结果只表示 caller custody 已终止，**不证明** SQL Server 已释放 session-scoped lock，消息会明确标记 `server-side release is unconfirmed`。

Production Worker 使用 Docker backend 时还必须配置稳定的 deployment/controller identity：

```json
{
  "AgentExecution": {
    "Backend": "Docker",
    "DockerInstanceId": "production-controller-a",
    "DockerExpectedDaemonId": "<exact-opaque-engine-id>",
    "DockerProbeTimeoutSeconds": 3,
    "DockerImage": "registry.example.invalid/sandbox@sha256:<64-lowercase-hex>",
    "PullPolicy": "never",
    "DockerLogDriver": "local",
    "DockerLogMaxSizeMegabytes": 2,
    "DockerLogMaxFiles": 1
  }
}
```

`DockerInstanceId` 为 1–63 个小写 ASCII 字母、数字、`.`、`_`、`-`，且必须以字母或数字开头和结尾。同一 durable journal/deployment 的所有 Worker replicas 必须完全相同；共享同一 Docker daemon 的不同 deployment 必须不同。它是 Agent controller identity，不是 daemon identity，禁止使用 Pod UID、Pod name、进程 ID 或每次 rollout 都变化的值。Production Worker 的 `DockerImage` 是独立 sandbox 镜像，必须是 `@sha256:` 后紧跟恰好 64 个小写十六进制字符的 canonical digest，`PullPolicy` 必须精确为小写 `never`；API/Worker 应用镜像与 sandbox 镜像必须作为两个独立构建、扫描、签名和部署对象，禁止把应用镜像误配为 `DockerImage`。Docker 日志策略必须精确为 `DockerLogDriver=local`、`DockerLogMaxSizeMegabytes=2`、`DockerLogMaxFiles=1`；这些日志只是有界运维诊断，永远不是 authoritative receipt。当前 environment fingerprint envelope schema 为 `2`：Host descriptor 为 `command-execution-environment/host/v5`，Docker descriptor 为 `command-execution-environment/docker/v11`。

Docker v11把 CA bundle解释为 unordered trust-set，把 client certificate chain解释为 ordered leaf-first verified chain；第一个 client certificate必须与 private key匹配，并绑定 client leaf DER与 public-key SPKI digest。private-key bytes不进入 durable hash，Docker CLI只消费进程生命周期内创建的 private read-only regular-file snapshot。snapshot root固定为版本化 `docker-tls-snapshots-v3`：root只允许`.custody.lock`与最多256个`tls-v1-{pid}-{processStartUtcTicks:x16}-{64-lowercase-hex nonce}`实例目录；实例exact布局为`owner.lock`、`ca.pem`、`cert.pem`、`key.pem`。`.custody.lock`以排他lease串行化reap/create，`owner.lock`以`FileShare.None`持有到provider Dispose/进程退出；reaper只在目录至少5分钟、PID+精确进程启动时间（Windows可用时再比对session ID）证明incarnation已失效、且能取得owner独占custody后删除，也可清理满足安全partial布局且无owner marker的中断创建；live、too-young或仍持锁目录保留，future timestamp、malformed/unknown metadata、权限/布局/容量漂移全部fail closed。v2 namespace不被v3自动采用或删除。Unix root/实例目录为`0700`、PEM/`owner.lock`为`0400`、`.custody.lock`为`0600`；Windows root/实例目录使用owner=current SID的protected exact DACL，PEM/`owner.lock`只给普通owner `Read|Synchronize`，`.custody.lock`给owner full control，SYSTEM/Administrators保留`FullControl`。每次解析在读取前后重新验证权限、regular non-reparse exact布局、证书/私钥语义与identity。v11还要求daemon server leaf DER SHA-256与server public-key SPKI SHA-256双pin；TLS probe失败时Docker CLI invocation为零。当前限制必须保留：同一服务SID/admin仍是信任边界；Unix advisory/file-share lock不能抵御同UID恶意非协作进程；未知或畸形residue会保留并阻断新snapshot，需operator处置；5分钟门槛意味着crash后不会立即回收；Dispose cleanup仍为best-effort；probe与Docker CLI仍是两条TLS连接；真实Windows服务SID+remote mTLS daemon现场验收仍未完成。

Docker executable、endpoint 与原始证书/config path 均不持久化。Docker executable identity 证明 logical name、canonical path SHA-256、content SHA-256 与 byte length，但不证明 publisher/signature/supply-chain provenance；Docker v10 + durable schema `7` + target schema `5`/`command-target-environment/v5` 与 Docker v9 + durable schema `6` + target schema `4`/`command-target-environment/v4` 均已降为 terminal historical/read-only，不能由 current Worker 接管 active command。Docker v7/schema-4/target-v2、Docker v8/schema-5/target-v3 以及 Host v3/v4 同样只保留 terminal historical/read-only evidence。Host v5 绑定 `ClearInheritedEnvironment`、logical executable name、canonical path/content SHA-256 与 byte length；Production Worker 必须显式配置 `AgentExecution__HostExecutablePaths__git=/usr/bin/git`，startup/readiness、fingerprint 与 dispatch 共用同一缓存 identity，实际启动只使用验证后的绝对路径，绝不从 command cwd 或变化后的 `PATH` 重新选取。每次使用前都会 no-follow 双读 rehash；但校验到进程启动之间的剩余 TOCTOU 仍必须由 digest-pinned application image、read-only rootfs、non-root Worker 与不可写系统二进制目录收口。`git-hardened/v1` 的 reviewed dictionary 是完整子进程环境，执行前必须清空 Worker 继承环境；container/result-volume identity 与 reconciliation 由独立 `command-execution/docker/v5` lifecycle contract 定义。任何 environment inheritance mode、TLS material、timeout/output/log/capture policy、image、instance、daemon pin 或 descriptor/lifecycle 版本变更都必须先冻结提交、drain Worker 到 0，并处置旧 `Prepared/Dispatched/Observed` command operation；禁止旧新 Worker 竞争同一 journal。

`DockerExpectedDaemonId` 是另一个完全独立的身份：它必须由受信部署流程预先取得并配置为目标 daemon `docker info` 返回的**解码后原始 Engine ID**。该值按 ordinal exact match 比较，不做 trim、大小写归一化或 UUID 解析；它被视为不透明、区分大小写的 data-root pin。fingerprint provider 只在内存中哈希该 exact 值，durable descriptor 只保存 SHA-256，不保存原始 Engine ID；原值也不得进入错误、日志或 payload。禁止首次启动时自动采集 actual ID（TOFU），也禁止在 mismatch 时直接把配置改成当前 endpoint 的值。Engine ID 不是证书身份、认证凭据或 fencing token；remote endpoint 仍必须先使用完整 mTLS、hostname/SAN/CA 验证和网络隔离。

`AgentExecutionOptions` 是启动期 snapshot，不支持运行期热改 backend、application/sandbox image、instance、daemon pin、network、resource、log 或 capture policy。修改 `DockerInstanceId`、`DockerExpectedDaemonId`、timeout/output/log/capture policy，或升级到 Docker environment `/v7`、lifecycle `/v5` 前，必须冻结提交、把 Worker drain 到 0，并处置全部旧 `Prepared/Dispatched/Observed` command operation；禁止旧新 descriptor/lifecycle Worker 混跑。

Production Docker Worker 会把 daemon probe 接入 `/health/ready`、SQL run/decision claim admission 和 Docker backend operation admission。identity mismatch、timeout、不可达、非法响应或配置错误会让 readiness unhealthy，并停止领取新任务；liveness 不受影响。readiness 与 run/decision claim 复用同一个 daemon gate、process-wide physical task single-flight 和 decision cache，不再由健康检查绕过缓存直接启动重复 Docker CLI；该 5 秒最大窗口按 `WorkerAdmissionRefreshJitterRatio=0.2` 只缩短为 4–5 秒。backend 对 dispatch/破坏性 cleanup 使用 Fresh probe，只读 reconciliation 最多复用 1 秒。三个进程内门禁（operation Docker、Worker Docker、signed deployment-route）都把 caller cancellation 只用于取消该 caller 的 `WaitAsync`；共享 physical probe/target verification 使用独立生命周期，同一 flight 不会因 leader 取消而被中止或由存活 waiter 重探测。可能同步阻塞的 probe/fingerprint 启动段通过 `Task.Run` 与调用者隔离，Docker physical probe 仍由其配置 timeout 收口；operation `Fresh` 继续要求结果在该请求开始后完成。该保证只覆盖单进程，不是跨 Pod distributed single-flight。两层 daemon gate 都不撤销已领取 lease，也不自动取消正在执行的 container；daemon 在 probe 后和 Docker CLI 多请求期间仍可能漂移，因此外部副作用仍依赖 durable journal、lease、fencing 和真实 mTLS 故障验收。变更 daemon pin 前必须暂停提交、drain Worker 到 0，再验证新 mTLS endpoint 和 Engine ID。

所有 Worker 还会把 signed deployment-route target 的运行期复验接入独立 `deployment-route` readiness 与 SQL run/decision claim admission。startup exact match 不是永久授权：每个 5 秒 monotonic process-wide physical task single-flight 窗口重新调用 target fingerprint provider，ordinal exact 比较 schema/descriptor，并以 fixed-time SHA-256 比较 digest；任一 readiness/claim caller 的取消只结束自身等待，不会取消或丢弃共享 target verification。宿主 executable path/content/length 或 target 配置在进程启动后漂移时，新的 claim 在缓存窗口后 fail closed。组合 gate 固定先检查 route，再检查可选 Docker daemon，因此 route 已拒绝时不会启动 Docker probe。development unsigned route 返回固定 `not-required`；signed context缺 target、provider失败或 mismatch分别只输出稳定低敏 reason，不输出 path/digest/异常 payload。`/health/live` 不受影响，避免无限重启掩盖持久漂移；dispatch前仍保留逐次 executable identity校验，形成 claim前与副作用前双层防线。OTLP 只暴露 `coding_agent.worker.deployment_route_admission.checks{outcome=verified|not-required|mismatch|unavailable}`、`coding_agent.worker.deployment_route_admission.duration{outcome}`、`coding_agent.worker.runtime_admission.denied{worker.kind,reason}`、`coding_agent.worker.runtime_admission.retry_delay{worker.kind,reason}` 与 `coding_agent.worker.runtime_admission.refresh_delay{gate=deployment-route|docker-daemon}`。每次 authoritative cache publication 都按 `WorkerAdmissionRefreshJitterRatio=0.2` 将 5 秒最大 freshness 窗口独立缩短到 4–5 秒，打散 readiness/claim refresh 且绝不延长检测上界；denial retry 仍保留 gate 给出的最短等待，并按 `WorkerAdmissionRetryJitterRatio=0.2` 只增加最多 20% jitter，当前 5 秒 denial 的实际等待为 5–6 秒。门禁先发布 authoritative decision/cache，再 best-effort 记录指标和 transition 日志；hostile in-process `MeterListener`/`ILogger` 抛错不会反转 decision、终止 claim loop 或跳过 durable claim backoff，可记录时也只记录异常类型而不记录 payload。

### 仓库质量配置

仓库根目录可放置 `codingagent.json`。restore/build/test 数组的第一个元素必须是对应的固定 verb；format/lint 门禁固定使用 `dotnet format`。所有后续参数都经过门禁专用白名单、相对路径、重解析点和越界校验，并通过 `ProcessStartInfo.ArgumentList` 执行，不会交给 Shell 解释器：

```json
{
  "restore": ["restore", "Repo.slnx", "--nologo"],
  "build": ["build", "Repo.slnx", "--no-restore", "--configuration", "Release"],
  "test": ["test", "tests/Verification/Verification.csproj", "--no-build", "--configuration", "Release"],
  "format": ["format", "--verify-no-changes", "--no-restore"],
  "lint": ["format", "analyzers", "--verify-no-changes", "--no-restore"],
  "requiredGates": ["restore", "build", "test", "format", "lint"]
}
```

restore、build、test 是 Orchestrator 始终执行的核心门禁；`requiredGates` 中声明 format/lint 后，对应命令也会按顺序执行并纳入 `ValidationSummary.IsSuccessful`。format/lint 强制包含 `--verify-no-changes`，因此验证阶段只能检查，不能静默改写 Worktree；未知门禁、缺失命令、任意 verb、输出路径越界或非白名单参数都会在进程启动前拒绝。

没有显式 `test` 配置时，系统通过 `<IsTestProject>true</IsTestProject>` 或 `Microsoft.NET.Test.Sdk` 发现测试项目，不依赖项目名包含 `Test`；发现多个测试项目时逐个执行并增量聚合测试数量。聚合器不保留全部 `CommandResult`，stdout/stderr 分别写入构造时冻结上限的 `BoundedTextBuffer`，因此项目数量增加不会让返回文本按 `N × 每流上限` 无界增长；零测试 synthetic diagnostic 也受同一上限约束。成功进程若没有报告任何测试，会被判定为失败。

## 高吞吐 / 高 Token 模式

当前默认配置偏向“用计算与 Token 换交付时间”：最多并行执行 6 个无依赖工作项；每个工作项默认由 3 个 Developer 按不同策略并行生成候选；PatchJudge 选出最优候选；Reviewer 再同时启动 4 个专业审核角色。全局最多允许 24 个 LLM 请求并发。项目索引预算为 150 万字符，单个 Agent Prompt 硬上限为 100 万字符，Developer 文件正文上下文上限为 60 万字符；Developer 会基于 Roslyn 图扩展一跳调用方和实现方，并优先保留目标文件。并行只用于 Patch 生成、选优与审核；补丁应用、哈希校验和最终集成仍保持确定性串行，避免用速度换一致性。

增加 Token 不等于无差别发送整个仓库。系统先构建语义图，再按符号、接口、调用边和工作项边界选择高相关文件，从而把额外预算用在真正影响修改的上下文上。

## 启动

```powershell
dotnet restore CodingAgent.slnx
dotnet build CodingAgent.slnx --no-restore
dotnet test CodingAgent.slnx --no-build
dotnet run --project src/CodingAgent.Api/CodingAgent.Api.csproj
```

健康检查：

```http
GET /health
```

## 调用完整自动工作流

```http
POST /api/agent/run
Content-Type: application/json
```

```json
{
  "task": "为用户模块增加手机号注册接口，并增加单元测试",
  "projectPath": "D:\\Projects\\Demo",
  "sourceIdentity": "tenant-a/storage-7/repository-42",
  "commitChanges": false,
  "maxParallelism": 6,
  "developerCandidateCount": 3,
  "requireHumanApproval": false
}
```

响应包括：

- `plan`：模块、角色和任务依赖 DAG。
- `changes`：经过审核并实际应用的补丁。
- `patchSelections`：所有候选、确定性验证结果、Judge 评分、最终候选和回退标记。
- `reviews`：每个工作项的并行专家审核合并结果。
- `validation`：Restore、Build、Test 输出。
- `reviewIterations`、`buildFixIterations` 和 `llmCalls`。
- `status`、失败原因和可选 Git Commit SHA。


## 后台 Job 与实时进度 API

推荐生产调用使用后台 Job API，避免代理、浏览器或负载均衡器中断同步长请求：

```http
POST /api/jobs
GET /api/jobs/{jobId}
GET /api/jobs/{jobId}/events?after=0
POST /api/jobs/{jobId}/cancel
POST /api/jobs/{jobId}/retry
POST /api/jobs/{jobId}/approve
POST /api/jobs/{jobId}/reject
```

Production scope 映射固定为：创建 Job 需要 `JobsSubmit`，读取 Job/Events 需要 `JobsRead`，cancel/approve/reject 需要 `JobsControl`，retry 同时需要 `JobsControl + JobsSubmit`，Conversation 读写分别需要 `ConversationsRead`/`ConversationsWrite`。缺 scope 返回 `403 application/problem+json`、`type=urn:coding-agent:problem:insufficient-scope`、`code=insufficient_scope` 和 `requiredScopes`；认证失败仍为 `401`。Job、Event、控制、retry 和 Conversation 都按服务端从 credential tuple 解析的 `TenantIdSha256 + PrincipalIdSha256` owner 隔离；跨 owner UUID 与真正不存在统一返回 `404`，不得泄露对象存在性。相同 owner 的 current/next Key 可继续读取和控制既有资源，不同 owner 即使知道 UUID 也不可见。`Idempotency-Key` digest 使用 owner namespace，因此不同 principal 可安全复用同一个外部 key，同 owner 的轮换 Key仍会 replay 同一次提交。浏览器/调用方只持有原始 Bearer 或自定义 Header Key，不发送 tenant/principal claim；任何客户端声明都不是 owner authority。

`POST /api/jobs` 接收与 `/api/agent/run` 相同的请求体并返回 `202 Accepted`。生产请求必须携带控制面生成的稳定 `sourceIdentity`，建议由 `tenant + storage backend + repository/workspace ID` 组成；它不能是 Worker 本地挂载路径，也不能由不可信终端用户任意指定。同一源码在不同节点的 mount path 可以不同，但必须使用相同 identity；同一路径承载不同租户源码时必须使用不同 identity。identity 不是 Secret：SQL application-lock 资源只保存其 SHA-256 摘要，但 Job Payload、审批 checkpoint 和审计备份仍会持久化原值，因此不要放入令牌、连接串或个人信息。

`POST /api/jobs/{jobId}/retry` 支持可选的 `Idempotency-Key`。客户端应为一次逻辑 retry submission 生成稳定 key，并在 HTTP timeout、断连、代理重试或响应丢失后复用同一值；服务端只保存 key 的 SHA-256 digest。相同 key 必须绑定同一个 parent Job 和同一份语义 `AgentRunRequest`：等价重放优先返回同一个 child Job，响应头 `Idempotency-Replayed: false|true` 表示本次是否命中既有 submission；同 key 改变 parent/request 返回幂等冲突。无论是否提供 key，一个 terminal parent 最多只能拥有一个直接 retry successor：首个创建返回 `202`，之后使用不同 key 或省略 key 的 retry 稳定返回 `409 Conflict`、`type=urn:coding-agent:problem:retry-successor-exists`、`code=agent_job_retry_successor_exists`、`retryable=false`，且不会创建第二个 child；不得通过更换 key 绕过该拒绝。child 自身仍可在终态后创建 grandchild。非法或多值 key 返回 `400 Bad Request`，本地队列已满返回 `429 Too Many Requests` 与 `Retry-After: 30`，submission admission 不可用返回 `503 Service Unavailable`。服务端判定顺序固定为 submission admission、same-key replay/conflict、same-parent successor uniqueness、global capacity、insert，因此 exact same-key replay 不会被已有 successor 误拒绝，也不会被当前容量覆盖。`Replayed=true` 与 single-successor 都只约束 durable submission/lineage，不证明模型、Git、进程、容器或其他外部副作用 exactly-once；遇到 `429/503` 应按 `Retry-After` 等待并继续复用原 key。retry 还与 create endpoint 共享 credential-partitioned `job-submission` fixed-window policy；该 limiter 可在 Controller 前返回另一个 `429`，其 `Retry-After` 由限流窗口决定，和队列已满固定返回的 `Retry-After: 30` 是两个独立边界。

`SourceMutationLock:IdentityMode=Path` 仅用于 Development/Testing 的单节点兼容模式；Production Worker 启动时强制 `Explicit`，缺少 `sourceIdentity` 会 fail closed。`Path` 和 `Explicit` 使用不同版本的锁命名空间，部署或回滚切换模式前必须停止提交、drain 全部 Worker、处理旧 `AwaitingApproval` checkpoint，再一次性切换，禁止旧/新模式 Worker 混跑。

Production 的 `POST /api/jobs` 与 `POST /api/agent/run` 还必须携带 `X-Agent-Source-Binding-Signature: v1=<64 hex>`。该值是 `HMAC-SHA256`，覆盖 NFC 后的**原样 `projectPath`**和规范化后的 `sourceIdentity`（NFC、trim）；它证明这组映射由持有 API-only HMAC Key 的受信控制面签发，但不替代 Agent API Key 身份认证，也不提供请求新鲜度。API 支持 current/next 多 Key 验证以轮换，所有非空 Key 都必须至少 32 UTF-8 bytes。签名与 Key 不得写入 Job Payload、事件、日志或工单，Worker 也不得接收 HMAC Key。控制面仍必须保证同一源码对象永久使用同一稳定 identity；HMAC 不能修复错误的注册表映射。

Canonical payload 无尾随换行，按以下字节序列拼接：

```text
UTF8("coding-agent-source-binding/v1\n")
+ UTF8(decimal(UTF8(NFC(projectPath)).Length)) + LF
+ UTF8(NFC(projectPath)) + LF
+ UTF8(decimal(UTF8(NFC(trim(sourceIdentity))).Length)) + LF
+ UTF8(NFC(trim(sourceIdentity)))
```

### Explicit source identity 升级预检

从旧版本或 `IdentityMode=Path` 切换到 `Explicit` 之前，必须冻结提交、把全部 Worker 缩到 0，并对持久化的非终态 Job 运行只读预检。工具不会推断、生成或回写 identity，也不会读取 Job Event；输出只包含 JobId、状态、问题代码和修复建议，不输出原始 `sourceIdentity`。

文件存储：

```powershell
dotnet run --project tools/CodingAgent.SourceIdentityPreflight -- `
  --provider file `
  --path <jobs-dir> `
  --json
```

SQL Server：

```powershell
$env:CODING_AGENT_SQL_PREFLIGHT_CONNECTION = "<read-only SQL connection>"
dotnet run --project tools/CodingAgent.SourceIdentityPreflight -- `
  --provider sqlserver `
  --connection-string-env CODING_AGENT_SQL_PREFLIGHT_CONNECTION `
  --timeout-seconds 30 `
  --json
```

Exit code `0` 才允许继续切换；`2` 表示参数错误，`3` 表示发现不兼容 Job/损坏记录，`4` 表示读取或查询失败。任何非 `0` 都必须阻断升级。不要为了通过预检而直接修改 SQL `Payload`、checkpoint、状态、lease 或 fencing token；identity 只能依据受信源码注册表和审计证据进行隔离式迁移。
生产镜像同时把同一工具放在 `/opt/coding-agent/tools/source-identity-preflight/`；CI 也发布 `source-identity-preflight` artifact。生产执行应固定镜像 digest 或保存 artifact 校验值，不能临时从未审计分支 `dotnet run`。

### Developer completion-result 升级预检

completion-result reader/writer、canonical JSON 或 semantic validation 合同变化时，必须冻结提交并把旧 Worker drain 到 0，再用目标版本对 `AgentDeveloperSessionCheckpoints/Results` 做一次完整只读扫描。`CodingAgent.DeveloperSessionResultPreflight` 流式校验 Completed/result coupling、schema v1/v2、canonical bytes、payload/envelope hash、operation/content state、exact original-content hash 和 portable path；超过 SQL 4,000,000 bytes 上限的 payload 不会载入内存。输出使用版本化 `coding-agent-developer-session-result-preflight/v1` 报告，只有 aggregate count、schema distribution 和固定问题代码，不含 SessionId、JobId、路径、源码、Prompt、payload 或连接串。

```powershell
$env:CODING_AGENT_DEVELOPER_RESULT_PREFLIGHT_CONNECTION = "<SELECT-only SQL connection>"
dotnet run --project tools/CodingAgent.DeveloperSessionResultPreflight -- `
  --connection-string-env CODING_AGENT_DEVELOPER_RESULT_PREFLIGHT_CONNECTION `
  --timeout-seconds 600 `
  --json
```

Exit code `0` 才允许继续；`2` 是参数错误，`3` 是不兼容/损坏 row，`4` 是扫描不完整。工具强制 `ApplicationIntent=ReadOnly`、关闭 pooling/retry，并在一个 Serializable transaction 中执行单条流式 SELECT；但 `ApplicationIntent` 不是权限边界，必须使用临时 SELECT-only identity。生产镜像路径为 `/opt/coding-agent/tools/developer-session-result-preflight/`，production CI 同时发布对应 artifact。完整运行手册见 [`docs/developer-session-result-preflight.md`](docs/developer-session-result-preflight.md)。当前环境没有真实 SQL Server，所以实现和 fake-source 测试不能替代 staging/生产零 skip 预检与执行计划、锁、断连和权限验收。

### Durable replay-contract 升级预检

Worker protocol、journal/node/action/observation schema、command environment descriptor/lifecycle/capture contract 或 file receipt 发生变化时，必须冻结入口、让旧 Worker 全 drain，并从目标 production image 运行 `CodingAgent.ReplayContractPreflight`。工具使用 reviewed manifest 对七张 durable 表（新增 `AgentLlmOperations`，并含 `AgentJobs` 与 `AgentDeveloperSessionCheckpoints`）做 aggregate-only、Serializable、SELECT-only 扫描；输出不含 durable ID、key、path、command、payload、receipt、hash、lease、连接串或 SQL 异常正文。

```powershell
$env:CODING_AGENT_REPLAY_PREFLIGHT_CONNECTION = "<SELECT-only SQL connection>"
dotnet run --project tools/CodingAgent.ReplayContractPreflight -- `
  --manifest deploy/replay-contract-manifests/coding-agent-worker-v1.json `
  --target-artifact-root <absolute-target-publish-directory> `
  --target-environment-evidence <absolute-target-environment-attestation.json> `
  --target-environment-evidence-sha256 <lowercase-raw-byte-sha256> `
  --target-image-digest <sha256:lowercase-hex> `
  --target-environment-attestation-signature <absolute-detached-signature.json> `
  --target-environment-attestation-trust-bundle <absolute-public-trust-bundle.json> `
  --target-environment-attestation-trust-bundle-sha256 <lowercase-raw-byte-sha256> `
  --minimum-target-environment-attestation-sequence <positive-integer> `
  --minimum-target-environment-trust-bundle-sequence <positive-integer> `
  --connection-string-env CODING_AGENT_REPLAY_PREFLIGHT_CONNECTION `
  --timeout-seconds 600 `
  --json
```

Exit code `0/2/3/4` 分别表示 compatible、usage error、blocker/invalid manifest、incomplete scan。reviewed manifest schema 固定为 `coding-agent-replay-contract-manifest/v2`，report schema 固定为 `coding-agent-replay-contract-preflight/v2`。manifest v2 对五个 production LLM response contract 执行 `ActionType + HandlerVersion + ResponseContractId + ResponseContractVersion + ParserVersion + ValidatorVersion` exact match；SQL 扫描 `AgentLlmOperations` 的 `Prepared(0)`、`Dispatched(1)`、`RawObserved(2)`、`Verified(3)` 与非法状态。`Verified` 仍会在 cache hit 时重新解析 canonical response，因此 parser/validator rollout 也必须冻结入口并先 drain，禁止修改历史 tuple label。报告只输出 aggregate counters 与固定 issue/count，不含 prompt、durable key、raw/parsed response、model route或具体不兼容 tuple。durable replay schema v2 已冻结 action-level expected receipt：nullable `ExpectedReceiptSchemaVersion` 对 legacy `NULL` 保留“历史预期未知”语义，新 operation 写正值并冻结，resume 必须 exact 匹配，accepted observation 的 actual receipt schema 必须等于 frozen expected；legacy `NULL` 不得依据 action type、当前 handler、manifest 或 observation 伪 backfill，只能由原兼容 Worker drain，或经受 fencing 保护的批准流程进入 `ManualRecovery`。

writer artifact identity schema v1 最初是 replay schema v2 的 run-level 切片，现已作为统一 provenance protocol 覆盖 run-attempt、operation prepare/dispatch 与 observation。进程从 `AppContext.BaseDirectory` 对实际部署文件树做内容寻址，绑定 canonical relative path、文件长度、逐文件 SHA-256、文件数与总字节数，并拒绝 symlink/reparse point、device、非 canonical path 与扫描期间文件树漂移。identity 由部署 bytes 计算，不接受环境变量、mutable tag 或人工配置；`coding-agent-writer-artifact/v1` 只是哈希域分隔/算法协议，单独的 protocol string 不能冒充 artifact identity。SQL 的所有 writer identity pair 都保持 nullable legacy unknown，不设置 default、不回填历史行；CHECK 的完整分支显式要求 schema/hash 同时 `IS NOT NULL`，避免 SQL Server `CHECK UNKNOWN` 让 partial pair 漏过。

process/command 另有独立于 semantic `InputHash` 的 `DurableCommandExecutionContract`。schema `1`–`5` 保留早期 target/tool-artifact演进；schema `6` 固定 Docker v9 + target schema `4`/`command-target-environment/v4`，schema `7` 固定 Docker v10 + target schema `5`/`command-target-environment/v5`。schema `1`–`7` 全部只允许 terminal historical/read-only，任何 active historical command均拒绝接管，不得按 current配置重解释或回填。prepare只创建 current durable schema `8`，其 exact production tuple为 environment schema `2` + Docker descriptor `command-execution-environment/docker/v11` + target schema `6`/`command-target-environment/v6` + tool artifact schema/digest。target v6在 Host route绑定宿主 `dotnet`、`git`，在 Docker mixed route绑定实际宿主 `git`、Docker executable logical name/canonical-path SHA-256/content SHA-256/length、explicit-mTLS tuple、CA unordered trust-set、leaf-first client chain、client leaf DER/SPKI以及 expected daemon server leaf DER/SPKI双 pin；raw absolute path仅用于 dispatch，禁止进入 durable evidence、日志和报告。client chain只使用 configured CA custom trust，要求 `clientAuth`，禁用 certificate download；缺 intermediate、不可信 issuer、同 subject错 key/signature或多余未参与 verified chain的证书均 fail closed。Worker在启动 Docker CLI前执行 hostname/SAN + `serverAuth` + custom-root chain + fixed-time server双 pin probe，任一失败时不启动 CLI；probe与 CLI是独立 TLS连接，仍存在有限 TOCTOU。resume、dispatch和 reconciliation对 persisted envelope做 ordinal exact compare。SQL的15个 nullable列保留 legacy command全 `NULL` 为“未知”，不设置 default、不回填；partial envelope、非 command携带 envelope、非 current/canonical contract均 fail closed。production reviewed manifest只接受 durable schema `8`、Docker v11、target schema `6`/v6、backend/lifecycle v5、capture v1、routing v1和 tool `dotnet-tool-command/v3`；Host tuple会被报告为 unsupported。Replay必须加载签名 schema-2 target-environment attestation及其 raw-byte SHA-256 pin、exact `sha256:` image digest、detached ECDSA P-256/SHA-256 IEEE-P1363 signature、digest-pinned SPKI trust bundle和外部 sequence floors；attestation把 exact image、target-v6 descriptor、reviewed manifest SHA-256与从 `--target-artifact-root` 重算的 target writer artifact四方绑定。aggregate-only SQL只在 `CASE` 中 exact比较 persisted target digest与目标 fingerprint，action-specific和target digest都不进入 SELECT、GROUP BY、JSON/human report、issue description或 remediation。

Developer in-process tool session 现在持久化 schema `1`、protocol `codingagent-tool-session/v1`、provider `codingagent-developer-tools/in-process/v1` 与 exact tool-catalog SHA-256；logical identity 只由 session ID、generation 和该不可变合同派生，不绑定物理 workspace、路径、endpoint、凭据或 process/container instance，并可派生不泄露这些物理信息的 SHA-256 identity。SQL 在 `AgentDeveloperSessionCheckpoints` 上使用四个 nullable 列和 trusted CHECK：legacy 四列全 `NULL` 保持 unknown 且不回填，partial/invalid/current-unsupported 合同 fail closed。Completed legacy patch 只能只读恢复既有结果；active legacy session 不能执行工具或被当前 provider 自动接管。Replay 只报告 `MissingDeveloperToolSessionContract`、`PartialDeveloperToolSessionContract`、`InvalidDeveloperToolSessionContract`、`UnsupportedDeveloperToolSessionContract` 的 aggregate count，不 SELECT、GROUP BY 或输出 catalog digest、SessionId 或物理定位信息。

Replay Preflight 对 run、operation prepare/dispatch 与 observation writer provenance 的 missing、partial、unsupported schema、非 canonical digest 全部 fail closed，报告不会输出 source/target writer digest 或 artifact path。runtime 与 preflight 共用结构化 evaluator：exact identity 直接允许；跨 artifact 只能由 directional、phase-scoped、target-bound、最长 31 天的 reviewed policy grant 允许。跨 artifact 部署准入现在要求完整签名信任链：policy raw bytes 与 lowercase SHA-256 pin、detached ECDSA P-256/SHA-256 IEEE-P1363 signature、SHA-256 pinned public trust bundle、`SHA-256(SPKI)` lowercase key ID、bundle/key validity、key/policy revocation，以及 policy/trust-bundle monotonic sequence floors。签名输入以自定义 length-prefixed domain separation 精确绑定 policy raw bytes、schema、algorithm 与 key ID；它借鉴 DSSE PAE 思路，但不是 DSSE wire-compatible。API、Worker 与 Replay 只读取 SPKI 公钥，私钥必须留在 offline/release signing boundary，不能进入 runtime、container、Kubernetes Secret 或 Replay 工具。七项跨 artifact 参数必须全部提供；若全部省略则保持 `ExactMatchOnly`。minimum sequence floors 必须由受保护发布控制面提供；若该控制面和 bundle/policy 能被整体回滚，本实现不能宣称具备硬件级或独立 durable anti-rollback。target-environment admission 现在使用独立签名 schema-2 attestation：签名精确覆盖 raw attestation bytes，并绑定 exact image digest、manifest、writer artifact 与 descriptor；trust bundle 执行 raw-byte digest pin、canonical P-256 SPKI、bundle/key validity、key revocation、独立 `revokedAttestationIds`、bundle 内和外部 sequence floors。它使用 target 专属自定义 length-prefixed domain-separated encoding，不宣称 DSSE/in-toto wire compatibility，route identity 现在取 exact signed attestation raw bytes 的 SHA-256；API 创建 SQL Job 时冻结 route schema/digest，Worker 只有在自身准入 route exact 相等时才可 claim，历史双 `NULL` route 保持 unknown、不回填且不可领取。该闭环只证明 deployment-level routing，仍不证明某个具体 Pod/container instance 的 lifecycle 或 runtime capture artifact。即使两条签名信任链、四阶段 reviewed grant、schema-8 command execution envelope（target schema 6/v6，包含所需 Host executable identities 与 Docker v11 client/TLS public-material identity）、signed target attestation、durable Job route 与 in-process Developer tool-session contract 全部通过，remote MCP/authenticated provider server/session identity、具体 workload/Pod/container lifecycle/capture evidence、必要的 node identity、TLS peer probe 与 Docker CLI API 请求的同连接原子绑定，以及独立 durable anti-rollback 仍未形成，因此所有 active run/node/action 继续无条件产生 `ActiveRunCompatibilityUnprovable`；只有 active records 为零才可继续升级。`ApplicationIntent=ReadOnly` 不是权限边界，临时身份只能获得七张 durable 表（含 `AgentJobs` 与 `AgentLlmOperations`）`SELECT`。本地 fake source、静态 query-shape 或 SQL/Docker skipped 测试不是生产验收；只有 `.github/workflows/production-ci.yml` 使用真实服务执行全部强制测试且零强制 skip 通过，才可计入生产验收。完整 threat model、发布步骤、evidence custody 与同类系统边界见 [`docs/replay-contract-preflight.md`](docs/replay-contract-preflight.md)。

跨 artifact 的 Replay 调用必须一次性提供完整七参数：

```powershell
--compatibility-policy <absolute-policy.json> `
--compatibility-policy-sha256 <lowercase-policy-sha256> `
--compatibility-signature <absolute-signature.json> `
--compatibility-trust-bundle <absolute-trust-bundle.json> `
--compatibility-trust-bundle-sha256 <lowercase-trust-bundle-sha256> `
--minimum-policy-sequence <positive-integer> `
--minimum-trust-bundle-sequence <positive-integer>
```

设置 `requireHumanApproval=true` 后，Worktree 验证成功会进入 `AwaitingApproval`。`approvalMode` 可为 `commitOnly` 或 `cherryPick`，也可在 approve 请求中覆盖：

```json
{ "integrationMode": "cherryPick" }
```

事件端点使用 Server-Sent Events，事件严格携带递增 `sequence`，支持客户端断线后通过 `after` 继续读取。审批前会重新比较原仓库 HEAD 与完整 porcelain 状态；过期审批返回 `409 Conflict`。approve/reject 都是幂等操作，reject 会清理 Worktree 且不修改原仓库。

生产环境的 `commitOnly` 不再无限期遗留临时分支：Worker 在审批终态内冻结 `RetentionId + RepositoryIdentity + SourceLockIdentity + refs/heads/... + ExpectedObjectId + ExpiresAt`，并要求 SQL ledger 返回 exact initial `Pending/revision=0/attempt=0` receipt；默认保留 168 小时。到期后 reaper 只在 source mutation lock 下执行 `InspectReferenceAsync` 与 `DeleteReferenceIfMatchesAsync`，绝不按名称无条件删除。ledger 状态固定为 `Pending -> DeletionDispatched -> Completed`，无法证明安全删除时进入不可自动重开的 `ManualRecovery`；重试采用有界指数退避，host shutdown/caller cancellation 在 claim 后保留 `DeletionDispatched` 供下一 Worker 按 exact tuple 对账。Production Worker 必须启用 `AgentCommitRetention` 且同时使用 SQL Job/Journal；API 不运行清理循环。部署、升级、告警和人工恢复见 [production deployment](docs/production-deployment.md) 与 [operations runbook](docs/operations-runbook.md)。

任务快照、审批检查点和审计事件可保存到原子 JSON 文件或 SQL Server。SQL 模式使用数据库时间、lease owner 和 fencing token 进行多 Worker领取、续租与过期接管；排队任务和 `AwaitingApproval` 可恢复。generic Action Journal 的 9 类 child prepare/transition/event SQL 现在都沿真实 entity→RunAttempt→Job 归属链，在同一带锁边界验证父 `RunAttempt=Running`、JobId、lease owner、fencing token 与数据库时间 lease；父运行一旦终态，合法的新 fence 也不能继续修改历史 child operation。执行中接管只允许跨越已 journal 化且可证明的边界：Planner 已验证或已保存 raw 响应可以继续，未知派发进入 `ManualRecovery`；尚未 journal 化的文件、Git、Docker 或命令副作用不能从 run boundary 盲目重放。

## 安全设计

1. DeveloperAgent 只能返回带 discriminator 的强类型动作，不能指定 executable 或任意命令参数。
2. Developer 工具先写入 Worktree 内的临时会话副本；完成后转换为兼容 `CodePatch/FilePatch`，再由确定性应用器进入正式 Worktree。
3. 局部编辑校验原始 SHA-256；`oldText` 必须唯一，行列范围必须完整，同批重叠编辑会拒绝。
4. 编码/BOM 与未修改区域的换行保持不变，写入使用临时文件加原子替换，并生成 Unified Diff。
5. 每个动作都受 `AllowedPaths`、项目根目录、字符预算、轮数、读取/搜索/写入/Build/Test/LLM 次数硬限制。
6. 绝对路径、`../`、符号链接和目录连接点逃逸会被拒绝。
7. 命令使用 `ProcessStartInfo.ArgumentList`，不经过 PowerShell/CMD 解释器；仓库质量配置仍需通过 verb/参数白名单。
8. Git 仓库只在 Worktree 中修改。审批前原始 HEAD 或 staged/unstaged/untracked 状态发生变化时拒绝集成。
9. BuildFixer 权限由原工作项、已修改文件和失败诊断计算，并拒绝删除、跳过、排除或弱化测试；测试发现数量下降会导致验证失败。
10. Planner DAG、Prompt、观察结果、Patch、工作区大小、运行时间和所有自主循环均有确定性硬上限。

## 测试

当前测试覆盖：

- 工作区根目录检查。
- 路径遍历阻止。
- 项目文件过滤、全文搜索和 Roslyn 语义增强搜索。
- 符号定义、类型引用、方法调用图与 csproj 项目依赖图。
- Patch 应用、哈希冲突、模块越界和回滚。
- Developer 多轮搜索、读取、编辑、构建、修复、最终 Diff 与 Finish；最大轮数、LLM 次数和重复动作终止。
- 局部编辑创建/更新/删除、哈希冲突、oldText 多匹配、重叠范围、AllowedPaths、UTF-16 BOM 与 CRLF 保持。
- Developer 候选并行生成、无效候选隔离、PatchJudge 选优和确定性回退。
- Developer 候选 restore/build/test 的稳定 workspace/round/action identity、跨随机物理副本 receipt 复用、输入漂移拒绝、缺 lease/context fail closed，以及 unknown test dispatch 的 `ManualRecovery`。
- Developer 候选逐文件 create/update/delete 的稳定 relative-path digest identity、`file.result` receipt、跨物理副本重物化、多文件中断恢复、receipt/input 漂移拒绝，以及 neither-before-nor-after fail closed。
- Developer logical session baseline/checkpoint，以及物理副本删除的即时 retry、同卷 quarantine、原子 custody、restart-safe/multi-process reaper、唯一 claim incarnation、heartbeat、stale processing/settling recovery、旧 owner fenced settlement、非法路径/leaf/reparse fail closed、health/metrics 与取消竞态。
- 正式源码集成 patch-set 的全 affected-set preflight、comparison-aware v2、BOM/编码语义比较、部分 apply/rollback 接管、跨 coordinator/跨物理路径 Verified 重物化和 stale lease 拒绝。
- SQL Job 启动投影、最近事件缓存、存储层 SSE 分页、跨多页严格顺序排空、标准 `Last-Event-ID` 续传与非法 cursor 拒绝。`coding-agent-trajectory/v1` 脱敏导出还覆盖敏感字段排除、空/非终态/截断/Sequence gap fail closed、SQL 连接串拒绝、输出路径和覆盖保护。
- Reviewer 拒绝后的自动重试。
- 最大审核次数、墙钟时限和 LLM 调用预算终止。
- 计划规模、Agent Prompt/Developer 上下文与 Patch 载荷上限；超限时不调用 LLM。
- 成功的端到端 Orchestrator 流程。
- API 健康检查。
- 真实临时 Git 仓库 Worktree 隔离，原 staged/unstaged/untracked 状态保持。
- 非 Test 命名测试项目发现、多项目测试聚合、无测试假绿拒绝、质量配置越界拒绝。
- requiredGates 的 format/lint 执行、未知/缺失/可写命令拒绝，以及附加门禁失败阻止最终成功。
- BuildFixer 删除/跳过/排除/弱化测试拒绝。
- 后台 Job 执行、文件 Store、AwaitingApproval 重启恢复、HEAD 过期拒绝、approve/reject 幂等和 SSE 事件流。
- Worker shutdown drain：deadline 内完成、超时取消重排队、drain 期间 heartbeat、停止后不再 claim、晚返回 claim 释放、审批意图保留并由新 Worker 接管。
- Orchestrator 结构化实时进度事件。

## 当前边界

当前版本已完成可运行的第一阶段纵向切片，但仍有以下边界：

- Conversation 可使用 SQL Server 共享持久化并支持稳定 EntryId 幂等追加；项目索引仍为进程内缓存，接管后会重建。
- SQL Job lease/fencing 和 API/Worker 分离已实现；durable LLM operation identity/replay 已覆盖 Planner、Developer patch、Developer 多轮 session action、PatchJudge 与 Reviewer fan-out。Orchestrator 最终验证及 Developer 候选会话的固定 `dotnet restore/build/test/format/lint` 已进入 durable command contract；候选逐文件 create/update/delete 与正式源码集成 `PatchApplier` 的逐文件 apply/rollback 也已进入 comparison-aware `file.result` contract。Developer round prompt/action/accepted observation、cursor/budget 已进入 fenced step journal，`ApplyTextEdits` 可在新物理副本重物化；`Completed` patch 已进入独立 immutable result artifact。Docker-backed 固定 dotnet command 已具备 environment descriptor v9、lifecycle contract v5、deterministic result volume、root-owned bounded capture artifact、strict manifest/stream/hash/exit-code verification、exact mount/environment/network/container identity 和 Verified 后 container/result-volume cleanup；daemon logs 永远不能作为 authoritative receipt。capture supervisor failure 保持 `Unavailable`、`Result=null`、`capture-supervisor-*` 并进入人工恢复，不能伪装为普通命令失败。其余覆盖仍不完整：候选 commit 创建、Git worktree/资源 cleanup、Host process reconciliation、通用 Docker lifecycle、plan/work-item 与完整图 checkpoint、部分 workspace 生命周期尚未逐项 journal/verify；build/test 也只恢复 accepted observation、不重放。host filesystem 的原子 rename/delete 不是通用事务文件系统。
- 每次运行使用一个真实 Git Worktree；每个 Developer 候选还会在该 Worktree 下的临时副本中试做，尚未为每个 WorkItem 创建独立 Git Worktree。
- 局部文本编辑已避免普通更新必须重发完整文件，但最终仍转换为兼容的完整 `FilePatch`；尚未使用 Roslyn `SyntaxEditor` 生成语法树编辑。
- `commitOnly` 审批会在配置的 TTL 内保留 commit/临时分支供用户 cherry-pick；生产 Worker 通过 durable SQL ledger、source lock 和 exact ref/object compare-delete 自动回收过期分支。`ManualRecovery`、真实 SQL/RWX/多 Worker kill-failpoint 与人工恢复工具仍是现场上线 Gate，不能用本机 fake Git 或 skipped SQL 测试替代。
- 超大文件和检测到潜在敏感值的文件继续 fail closed；应用级 shutdown drain 已实现并通过内存 durable-store 竞态测试，但真实 Docker daemon、SQL Server 多进程、Kubernetes SIGTERM/节点驱逐和故障注入尚未在当前环境完成验收。
- 模型目录 single-flight、provider hard deadline 和槽位 current metrics 是进程内代码边界；真实 Semantic Kernel/provider SDK、代理、连接池、计费审计、非合作 endpoint 与 Pod 重启故障注入仍未完成，configured model fallback 也不能作为 `/models` 健康证明。
- 尚未实现向量数据库、GitHub/GitLab PR 自动创建、多语言与远程 Agent。

下一阶段应优先实现：候选 Git commit 创建、worktree/容器/volume cleanup、Host process 与剩余 Docker lifecycle 的可验证副作用；审批 cherry-pick receipt 已进入代码，但必须在真实 SQL Server + 多 Worker + RWX 仓库上覆盖外部 reset、receipt drift、checkpoint 写失败、lease takeover 与 kill/failpoint。继续在真实 remote daemon/mTLS 环境验收 Docker command reconciliation、稳定 controller instance 隔离和 daemon identity 两层 gate，并补 plan/work-item 与完整图 checkpoint、conversation snapshot/cursor、真实 SQL 隔离恢复权限/HA/failover 与语义验收、与 runtime/归档/恢复工具隔离的离线 delete executor、persist latency/写入竞争与安全 replay/评分基准、workspace tree/image digest 证明、Docker/SQL/Kubernetes 接管故障注入、CommitOnly TTL 清理的真实 SQL/RWX/多 Worker 验收与受审人工恢复工具，以及 Roslyn SyntaxEditor。Git worktree 创建的 markerless crash recovery 与 Completed immutable patch result 已落地，但真实多 Worker/RWX mount/SQL 故障注入仍是上线 Gate；加密 archive manifest/checksum/read-only verifier v1 与独立空目标 restore writer/evidence verifier 已落地，但真实 SQL 权限拓扑、HA/failover、KMS/HSM/WORM、恢复故障注入、RTO/RPO、应用读兼容和离线删除执行仍是上线 Gate。

## 离线评测

后台 Job 会保留用于回归比较的运行结果。可使用内置评测工具聚合成功率、验证通过率、平均/P95 耗时、LLM 调用数、审核/构建修复轮数和确定性 Judge 回退率：

```powershell
dotnet run --project tools/CodingAgent.Evaluation/CodingAgent.Evaluation.csproj -- src/CodingAgent.Api/App_Data/jobs
```

输出 JSON：

```powershell
dotnet run --project tools/CodingAgent.Evaluation/CodingAgent.Evaluation.csproj -- src/CodingAgent.Api/App_Data/jobs --json
```

上述 summary 只用于观察，不能作为发布基线。正式回归使用版本化 exact-task Gate：suite 固定 `requestTask` + SHA-256、task ID 和阈值；独立 `coding-agent-evaluation-fixture-registry/v1` 逐文件绑定 canonical path、length 和 SHA-256，并由 Gate 对现场 fixture bytes、exact file set 和 suite `fixtureDigest` 重新验证。Fixture root 在 registry 读取前固定 canonical non-link 的 Fixture-root native identity，并在 registry、递归枚举、逐文件稳定读、最终复读和终末枚举前后重新核对。Reviewed suite 与每个 Job 复用 Windows/Linux native no-follow stable reader，拒绝 hardlink；Job root 在首次枚举前固定 canonical non-link 的 Job-root native identity，并在枚举、逐文件稳定读、最终复读和终末枚举前后重新核对；在稳定双读后对 Job exact set、逐文件 identity/length/SHA-256、终末集合和 suite 最终重读再次验证；Job 目录同时禁止缺失、替换、重复、额外文件、symlink/reparse、文件名/JobId 漂移、未知 root 字段和重复 JSON 属性。每个 Job 的 `SourceIdentity` 必须绑定 `suite/version/task/fixture`；`coding-agent-evaluation-evidence/v2` 只输出非敏感 task metadata，并提交 suite、registry、verified fixture set 和完整 Job set commitment。Evidence 输出必须按 CI run/attempt 使用 attempt-unique 路径；publisher 拒绝 alias 目录和已有/竞态目标，使用 `CreateNew` staging、durable flush、no-replace move 与发布后 stable reread，落实 never-overwrite，但不替代 WORM/object lock：

```powershell
dotnet run --project tools/CodingAgent.Evaluation/CodingAgent.Evaluation.csproj -- `
  gate `
  --jobs artifacts/benchmark/jobs `
  --suite artifacts/benchmark/suite.json `
  --fixture-root artifacts/benchmark/fixtures `
  --fixture-registry artifacts/benchmark/fixture-registry.json `
  --output artifacts/benchmark/evaluation-evidence.json
```

退出码 `2` 表示调用合同错误，`3` 表示 input/fixture contract 或 cherry-pick 风险，`4` 表示阈值回归，`5` 表示读写、平台或执行故障；全部必须阻断发布。`production-ci.yml` 在 `ubuntu-24.04` 的 `test-build-scan` 中另设 `Run protected Linux evaluation artifact custody tests`，精确运行全部 `EvaluationCommandTests`；Linux 上若 directory symlink、file symlink 或 hardlink 能力不可用，相关测试会失败而不是提前返回，从而防止 native no-follow/hardlink custody 分支因环境 skip 伪绿。该 step 生成固定文件名的 TRX；后续 `if: always()` upload 使用包含 commit/run/attempt 的唯一 artifact name、`if-no-files-found: error`、`overwrite: false` 和 14 天 retention，确保失败结论也留下 attempt-bound CI 证据。完整 schema、路径隔离、Windows/Linux fail-closed 验证、隐私边界和受信 runner 要求见 [`docs/agent-evaluation-gate.md`](docs/agent-evaluation-gate.md)。Registry/evidence 不是签名或 provenance，也不能单独证明 Agent 真正使用了这些 bytes；该 workflow 合同和本地静态测试仍不等于一次真实 GitHub-hosted Linux 执行，更不构成生产 baseline。真实 provider、受信 fixture publisher/runner、只读 mount、runner identity 和完整任务执行仍是独立 Gate。

## 脱敏 Trajectory 证据

已终态 Job 可导出 metadata-only trajectory，用于变更审计和回归对比，而不复制 Prompt、源码、Patch 或命令输出：

```powershell
dotnet run --project tools/CodingAgent.TrajectoryExport/CodingAgent.TrajectoryExport.csproj -c Release --no-build -- `
  --provider file `
  --path src/CodingAgent.Api/App_Data/jobs `
  --job-id <terminal-job-guid> `
  --output artifacts/trajectories/trajectory.json
```

生产 SQL 模式只接受环境变量中的连接串，并要求 SELECT-only 身份。Artifact 必须同时通过 v1 schema/redaction policy、完整性、独立敏感扫描与 SHA-256 Gate；它不是可执行 replay 或恢复备份。详见 [`docs/trajectory-export.md`](docs/trajectory-export.md)。

## Event Retention 只读计划

在任何归档或删除设计前，先生成 candidate plan；生产审批优先使用 v2 keyed candidate-set commitment，该工具不会修改 Job/Event 数据：

```powershell
$env:CODING_AGENT_RETENTION_BINDING_KEY = '<由 secret provider 注入的独立 32-byte base64 key>'
dotnet run --project tools/CodingAgent.EventRetention/CodingAgent.EventRetention.csproj -c Release --no-build -- `
  --provider file `
  --path src/CodingAgent.Api/App_Data/jobs `
  --cutoff-utc 2026-08-01T00:00:00Z `
  --output artifacts/event-retention/retention-plan.json `
  --binding-key-env CODING_AGENT_RETENTION_BINDING_KEY
```

生产 SQL 模式只从环境变量读取连接串，并要求 SELECT-only 身份。只有候选非空、两次 discovery 稳定、样本非空未截断且 Sequence/count/cursor/metadata 完整时返回 0。v1/v2 报告都不含源 JobId、Prompt、路径或 Payload；v2 只增加 keyId、candidate count 和 candidate-set HMAC。它不能授权或执行删除。详见 [`docs/event-retention-plan.md`](docs/event-retention-plan.md)。

## Event Archive 加密归档与只读验证

归档 create 必须使用已审查的 clean retention plan，不覆盖输出，也不修改 source：

```powershell
$env:CODING_AGENT_EVENT_ARCHIVE_KEY = '<由 secret provider 注入的 32-byte base64 archive key>'
$env:CODING_AGENT_RETENTION_BINDING_KEY = '<生成 v2 plan 时使用的独立 32-byte base64 key>'
dotnet run --project tools/CodingAgent.EventArchive/CodingAgent.EventArchive.csproj -c Release --no-build -- create `
  --provider file `
  --path src/CodingAgent.Api/App_Data/jobs `
  --plan artifacts/event-retention/retention-plan.json `
  --cutoff-utc 2026-08-01T00:00:00Z `
  --archive artifacts/event-archives/batch-2026-08-01 `
  --key-env CODING_AGENT_EVENT_ARCHIVE_KEY `
  --binding-key-env CODING_AGENT_RETENTION_BINDING_KEY `
  --json
```

独立 `verify` 只读取 archive 和 archive key，验证 manifest HMAC、segment hash/HMAC、AES-GCM、严格 schema、序列/时间/aggregate 和 source fingerprint，不写 restore。clean verify 可原子写出默认不覆盖、必须位于 archive tree 外的 `coding-agent-event-archive-verification-evidence/v1`；证据绑定 manifest SHA-256、实际 archive content-tree digest、archive/key ID、完整 counters 和 verifier artifact SHA-256，并可用第三把用途隔离的 32-byte evidence HMAC key 认证：

```powershell
$env:CODING_AGENT_EVENT_ARCHIVE_EVIDENCE_KEY = '<独立 32-byte base64 evidence key>'
dotnet run --project tools/CodingAgent.EventArchive/CodingAgent.EventArchive.csproj -c Release --no-build -- verify `
  --archive artifacts/event-archives/batch-2026-08-01 `
  --key-env CODING_AGENT_EVENT_ARCHIVE_KEY `
  --evidence artifacts/event-archive-verification/batch-2026-08-01.json `
  --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_EVIDENCE_KEY `
  --json
```

对已经完成 full verify 并生成 authenticated evidence 的 encrypted copy，可在不加载 archive key、不解密 payload 时检查 copy bytes 是否漂移：

```powershell
dotnet run --project tools/CodingAgent.EventArchive/CodingAgent.EventArchive.csproj -c Release --no-build -- verify-evidence `
  --archive artifacts/event-archives/immutable-copy-batch-2026-08-01 `
  --evidence artifacts/event-archive-verification/batch-2026-08-01.json `
  --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_EVIDENCE_KEY `
  --verifier-policy artifacts/event-archive-verification/reviewed-verifiers.json `
  --verifier-policy-sha256 <已批准 policy 的 64 位大写 SHA-256> `
  --json
```

policy 参数可省略；省略时只信任 exact current verifier artifact。提供 policy 时，文件必须与 evidence/archive 分离、digest pin 匹配、处于有效期内、只列 reader 已实现的 schema，并逐字段精确 allow verifier identity。`verify-evidence` 严格验证 evidence HMAC/clean report，并对当前 copy 的精确 manifest + segment 集合做双遍有界 SHA-256/content-tree 核对；未认证 evidence、缺/错 key、copy drift、额外 entry 或 reparse point 都不能返回 clean。它拒绝 archive `--key-env`、create-only 参数和 verify 模式下的 policy 参数，不写 archive/evidence/policy/restore，但也不解密或重做 Job/Event 语义验证，因此不能替代 copy 上先执行的完整 `verify`。evidence-check 输出为 `/v2`，包含 policy time/schema/verifier allowlist 结果；policy digest pin 与 HMAC 都不是公开签名。

### Immutable storage custody receipt

外部存储控制面先生成严格 JSON 的 `coding-agent-event-archive-storage-observation/v1`。工具只接受 `aws-s3`、`azure-blob`、`google-cloud-storage` 或 `custom-worm` 的明确 object version kind；locator、account 与 observer identity 必须只以 64 位大写 SHA-256 写入，object version、ETag、object SHA-256/length、provider metadata digest、retention mode/retain-until 和 authenticated-provider-API 标记必须完整。该 observation 是调用方提供的输入，**不是**本工具直接查询云 API 的结果。

```powershell
$env:CODING_AGENT_EVENT_ARCHIVE_CUSTODY_KEY = '<独立于 archive/binding/evidence key 的 32-byte base64 custody key>'
$observationSha256 = (Get-FileHash artifacts/event-archive-custody/storage-observation.json -Algorithm SHA256).Hash

dotnet run --project tools/CodingAgent.EventArchive/CodingAgent.EventArchive.csproj -c Release --no-build -- record-custody `
  --archive artifacts/event-archives/immutable-copy-batch-2026-08-01 `
  --evidence artifacts/event-archive-verification/batch-2026-08-01.json `
  --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_EVIDENCE_KEY `
  --storage-observation artifacts/event-archive-custody/storage-observation.json `
  --storage-observation-sha256 $observationSha256 `
  --custody-receipt artifacts/event-archive-custody/receipt.json `
  --custody-key-env CODING_AGENT_EVENT_ARCHIVE_CUSTODY_KEY `
  --minimum-retention-until-utc 2027-08-01T00:00:00Z `
  --max-observation-age-minutes 60 `
  --json

dotnet run --project tools/CodingAgent.EventArchive/CodingAgent.EventArchive.csproj -c Release --no-build -- verify-custody `
  --archive artifacts/event-archives/immutable-copy-batch-2026-08-01 `
  --evidence artifacts/event-archive-verification/batch-2026-08-01.json `
  --evidence-key-env CODING_AGENT_EVENT_ARCHIVE_EVIDENCE_KEY `
  --storage-observation artifacts/event-archive-custody/storage-observation.json `
  --storage-observation-sha256 $observationSha256 `
  --custody-receipt artifacts/event-archive-custody/receipt.json `
  --custody-key-env CODING_AGENT_EVENT_ARCHIVE_CUSTODY_KEY `
  --minimum-retention-until-utc 2027-08-01T00:00:00Z `
  --max-observation-age-minutes 60 `
  --json
```

`record-custody` 要求 authenticated evidence clean、observation fresh、retention mode 为 `compliance` 或 `external-worm`、lock enabled、retain-until 不早于显式未来下限，并拒绝 evidence/custody 相同 key material；receipt 为 `coding-agent-event-archive-custody-receipt/v1`，原子写入 archive tree 外且永不覆盖。`verify-custody` 输出 `coding-agent-event-archive-custody-receipt-check/v1`，重复核对 evidence/current copy/observation，并双读 receipt 检测运行期间漂移。receipt reader 还会完整校验嵌套 subject、evidence compatibility、storage/provider/version/retention、observer identity、时间戳与非空 limitations；篡改任一嵌套字段都会 fail closed，且验证不会重写 receipt。两条命令都拒绝 archive key、provider/source/plan/connection/binding/cutoff 参数以及 direct custody secret。当前 receipt recorder 必须与运行中的 exact current artifact 一致；升级期间应冻结/排空并使用单一版本，升级后如需重新背书应写新 receipt 路径，未来才考虑 recorder compatibility policy。SHA-256 pin 与 HMAC 是共享秘密/流水线控制，不是公开签名、DSSE、Sigstore/Rekor transparency 或真实 object-lock 生产验收。

不提供 evidence key 时生成的 artifact 会明确标记为未认证；dirty archive 不写成功证据。HMAC evidence 不是公开签名，也不能替代 KMS/HSM、immutable/WORM copy、独立 full copy verify、隔离 restore 和 semantic compare。archive manifest/evidence 会泄漏 segment count、窗口、状态/字节 aggregate 与 verifier digest；Windows ACL 依赖部署继承策略，SQL 双遍读取不是 snapshot transaction，且尚无 KMS 直连、经过目标环境验收的 production restore operation 或 delete executor。v1 plan 使用 archive create 时应移除 `--binding-key-env`；v2 plan 必须保留它，并且当前不能同时设置 `--from-utc`。详见 [`docs/event-archive.md`](docs/event-archive.md)。

## GitHub Agent 对比

调研对象、差距矩阵、已采用与明确不采用的模式见 `docs/github-agent-comparison.md`。2026-08-24 新一轮复核了 Open SWE 的 repository/actor authorization、Kubernetes Agent Sandbox 的共享控制面与跨租户 threat model、OpenHands SDK 的 confirmation/security 分层，以及 SWE-ReX 的 runtime boundary。本项目据此把 command-approval credential 从无 scope shared key 收紧为 role/project-scoped tuple，并在 SQL list/get/decision 层执行 exact scope 隔离；这些参考不构成 wire compatibility，也不能替代本项目的真实基础设施验收。

## 2026-08-26 Docker sandbox runtime evidence Gate

本轮把“Docker 参数看起来安全”升级为由 sandbox 子进程自行观测的 fail-closed 运行时证据。`CodingAgent.CommandCapture sandbox-probe` 输出 strict `coding-agent-sandbox-runtime-probe/v1` JSON，并要求 UID/EUID/GID/EGID 全部为 `1654`、`NoNewPrivs=1`、`Seccomp=2`、四组 capability 全零、根文件系统只读、`/tmp` 为 `rw,nosuid,nodev,noexec` 的 128 MiB tmpfs、cgroup v2 内存 1 GiB/swap 0/PIDs 128/CPU 1000 millicores、网络只剩 loopback、`/workspace` 与 `/tmp` 可写，同时非 root 子进程不能枚举 capture artifact，也不能写 result volume root。任一检查失败都会产生固定低基数 `failedChecks` 并返回非零。

mandatory Docker manifest 现在包含 7 个真实 daemon 测试，其中 `SandboxRuntimeProbe_EnforcesEffectiveChildBoundary` 必须经 production `DockerCommandExecutionBackend` dispatch、durable reconcile 和 cleanup。测试只在 probe dispatch 与 durable reconcile 成功后 no-replace 写出 `coding-agent-docker-sandbox-runtime-evidence/v1`，绑定 instance/resource token、daemon ID、exact image reference、local image content ID、`command-execution/docker/v5`、`codingagent-command-capture/v1` 与完整 probe。`validate_docker_acceptance.py` 已升级为 `coding-agent-docker-acceptance-evidence/v4`，对 TRX exact manifest、image `RepoDigests`、runtime evidence 身份、全部 sandbox 观测值以及四个输入文件的 length/SHA-256 做严格验证；release production-gate validator 会拒绝 runtime probe 路径、image/daemon 绑定或任一资源参数被删除/漂移。

该 Gate 借鉴同类项目把审批与隔离分层、把代码执行放入受限 runtime，并在可用时探测实际 enforcement capability 的原则：[OpenAI Codex Linux sandbox](https://github.com/openai/codex/blob/main/codex-rs/linux-sandbox/README.md)、[Gemini CLI sandbox](https://github.com/google-gemini/gemini-cli/blob/main/docs/cli/sandbox.md)、[OpenHands Runtime](https://github.com/OpenHands/OpenHands/blob/main/openhands/runtime/README.md)、[SWE-agent Docker](https://github.com/SWE-agent/SWE-agent/blob/main/docs/installation/docker.md)。本项目没有声明与这些项目的 policy、runtime、协议或 wire format 兼容。

截至 2026-08-26，本机没有 Docker CLI/daemon，也没有可用 Bash/WSL distribution；因此 7 个真实 Docker 测试在普通 Integration run 中均为 **skipped**，不是 runtime Gate 已通过。只有 GitHub `ubuntu-24.04` mandatory real-Docker job 才能对 exact pulled/pushed digest 生成上述证据；当前 probe 明确依赖 Linux cgroup v2。remote mTLS daemon、目标 Worker、rootless daemon、SELinux/AppArmor、daemon restart/image prune 和真实 kill/断连故障注入仍须现场验收。

## Git 自动提交安全边界

自动提交只处理本次 Agent 实际修改的 literal pathspec，并在提交前执行以下门禁：

- `git diff` 禁用 external diff 与 textconv。
- 命令级关闭 hooks、fsmonitor 和 GPG signing，并固定 pager/editor。
- `git check-attr -z filter` 检查每个目标文件；发现 clean/process filter 时在 `git add` 前 fail closed。
- `git commit` 继续携带同一组精确 pathspec，保留用户预先暂存的无关文件。

这些措施不能替代 OS/容器级沙箱。尤其 `dotnet restore/build/test/format` 仍可能加载项目并触发不可信构建逻辑，生产环境应把执行器放入低权限容器、VM 或独立 Worker。

## 发布供应链门禁

``.github/workflows/production-ci.yml` 与 `.github/workflows/release-image.yml` 被要求执行 NuGet 直接/传递依赖漏洞审计、格式校验、Release warnings-as-errors 构建、`CODING_AGENT_REQUIRE_SQL_TESTS=true` 的真实 SQL 测试，以及 `CODING_AGENT_REQUIRE_DOCKER_TESTS=true` 的真实 Docker daemon durable lifecycle 测试。发布链固定为 `quality-gate -> untagged publish-by-digest -> exact pushed sandbox production gate -> GitHub attestation/Cosign verification -> post-sign tag promotion`：`publish` 将 Buildx CLI 固定为 `v0.36.1`，并由 `tools/ci/remote_buildkit_boundary.py` 显式启动固定到 OCI index `sha256:28a898719c18a33f4e8000685287fa36fd0dd9560c6440227d3a732d79bb41d8` 的 `moby/buildkit:v0.32.2` daemon；daemon 只接受 `--log-format=text`，固定为 privileged、bridge network、`restart=no`，且由 **explicit BuildKit daemon + Buildx remote driver** 边界连接，checkout 后必须证明 `HEAD == GITHUB_SHA`，从该 commit 的 `%ct` 派生 `SOURCE_DATE_EPOCH` 与 canonical UTC `created`，两张镜像都使用同一时间基线。主 builder 先以 `push-by-digest=true,name-canonical=true,rewrite-timestamp=true,oci-mediatypes=true,compatibility-version=30` 推送未打正式 tag、未 attestation 的 app/sandbox candidate；随后启动名称不同、镜像 digest、daemon command、网络和隔离配置完全相同的第二个显式 BuildKit daemon，并创建对应的 Buildx remote builder，以完全相同的 context、Dockerfile、labels、build args、platform 与 exporter policy 对两张镜像执行 `no-cache: true` 重建。四个 Buildx output 必须先通过规范小写 SHA-256 校验，两个 builder 名称必须不同，且 app 与 sandbox 的 primary/rebuild digest 分别相等，才允许 registry inspect 和 Trivy 扫描；不一致会在签名与 promotion 之前 fail closed。`coding-agent-build-reproducibility/v2` 保存成功或失败的双构建比较，`coding-agent-published-image-subjects/v4` 保存通过后的 source、两个 builder、两组 digest 与 equality policy；正式 SemVer 与 `sha-${GITHUB_SHA}` tag 只能由依赖已验证 `sign` job 的低权限 `promote` job 从 exact `image@sha256:...` 创建。 promotion job 不启动 BuildKit daemon，也不调用 setup-buildx；它只安装 checksum-pinned Buildx client 并执行 digest-only promotion。写入前，job 使用从 `github.token` 换取的只读 `repository:...:pull` bearer token 对 app/sandbox 的四个目标 tag 做 authenticated `HEAD /v2/.../manifests/<tag>`：只有 `404` 被视为不存在，`200` 必须带唯一、规范的 `Docker-Content-Digest` 且等于 gated digest 才允许幂等重跑；`401/403/429/5xx`、transport failure、缺失/重复 header 或不同 digest 一律在有界重试后阻断。四项预检全部完成后才发生第一次 tag 写入，promotion 后仍逐 tag 验证 manifest digest。该 preflight 是额外防覆盖层，不是 registry 原子的 compare-and-swap 或服务端 immutable-tag policy；并发写仍有 TOCTOU，因此部署继续只使用 digest reference。release ref 拒绝 SemVer build metadata 和超过 OCI 128 字符上限的版本。Docker Gate 必须对将要发布的 exact sandbox digest 验证 lifecycle v5 dispatch/Running/conflict/NotFound、exact mount/environment/network/container identity、verified non-zero result、capture supervisor fail-closed、result-volume artifact tamper detection、Verified cleanup 与 orphan result-volume cleanup；daemon logs 不参与 receipt。sign job 用 SHA-256 固定的 GitHub CLI `2.97.0` 对 app/sandbox 的 provenance 与 CycloneDX SBOM 同时验证当前 action bundle 和 registry OCI bundle，绑定 signer workflow、protected tag ref 与 source commit，拒绝 self-hosted signer，再通过固定到 immutable action commit、且显式选择 Cosign `v3.1.3` 的 installer 进行 keyless 签名和 identity verify。部署仍必须使用 digest reference，正式 tag 仅用于发现和人工识别。本地 pre-push image、skipped Docker test 或静态合同不能替代真实 Gate。该双构建门禁及其余配置仍需在真实 GitHub tag ruleset、GHCR push-by-digest、固定 BuildKit digest 拉取、两个全新显式 daemon/remote builder 的无缓存 digest equality、daemon inspect/capture/cleanup 与 forbidden-entitlement 负向构建、OIDC、attestation OCI publication/verification、Cosign/Rekor、post-sign promotion、remote mTLS Docker 与 Kubernetes 环境完成验收。两个 Dockerfile 还固定 Ubuntu Snapshot `20260819T000000Z`、原始 `ubuntu.sources` SHA-256 与精确包版本；安装器只启用 snapshot 的 `noble`、`noble-updates`、`noble-security` 的 `main` component，保留 archive 签名、日期与 `Valid-Until` 校验，并写入完整 dpkg inventory。publish job 会从 exact pushed app/sandbox digest 提取并校验该 manifest，之后才允许 Trivy 扫描；`coding-agent-build-reproducibility/v2` 与 `coding-agent-published-image-subjects/v4` 也记录 snapshot、source hash、requested packages 和验证策略。该合同尚未在真实 GitHub runner 上完成 snapshot 网络构建、两个 fresh builder 的 digest equality、GHCR exact-digest manifest 提取和签名发布，因此当前文档仍不宣称 bit-for-bit 可复现或整链生产验收已经通过。

### Event Archive restore artifact 证明发布

Default-branch `push` 的 restore executable 只有在 `test-build-scan` 全部成功后才上传 1-day staging artifact；后续 `production-artifact` environment job 按 immutable artifact ID 下载并要求 digest mismatch 为 error，重新验证 artifact，生成 canonical `subjects.sha256` 与 custom predicate，再由 `actions/attest` 产生 GitHub artifact attestation。最终 publication 只有在本地 predicate/subject/bundle/metadata 复核和 `gh attestation verify` 对 repository、signer workflow、workflow digest、source commit/ref、custom predicate type 及 non-self-hosted runner policy 完成密码学校验后才以 durable artifact 上传。

临时 staging 不作为消费面：独立 cleanup job 只有 `actions: write`，不 checkout 代码，并在 attestation 成功或失败后按 immutable ID 删除；HTTP `204` 或已过期的 `404` 才视为成功，1-day retention 只是取消或平台异常时的兜底。`publication.json.localChecks.signatureVerifiedByPublicationScript=false` 是刻意保留的诚实边界：仓库脚本只验证结构、内容绑定和 identity，密码学签名验证由固定参数的 GitHub CLI 完成。当前本地只验证了 synthetic DSSE/Sigstore bundle、workflow 合同和 mutation tests，没有真实执行 GitHub OIDC/attestation，不能把本地 green 描述为 GitHub publication 已验收。详细消费命令和边界见 [`docs/event-archive.md`](docs/event-archive.md) 与 [`docs/production-deployment.md`](docs/production-deployment.md)。

## 调研与验证快照

详细对比见 [`docs/github-agent-comparison.md`](docs/github-agent-comparison.md)。审查基线日期保留为 2026-08-17；2026-08-26 当前 Prompt memory registration lifecycle 批次真实执行 Release build **0 warnings / 0 errors**、Unit **1717 passed / 4 skipped / 0 failed**（1721 total）和 Integration **1094 passed / 369 skipped / 0 failed**（1463 total），证据保存在 `artifacts/test-results/prompt-memory-registration-lifecycle`，两个完整 suite 前后 Windows `CurrentUser\CA` 均为 **28 -> 28**。旧实现的新增回归真实证明：已成功获批的 Prompt waiter 仍被长生命周期 `CancellationTokenSource` 强引用，连续 GC 后 gate `WeakReference` 仍存活；修复后 waiter completion 的统一 `finally` 注销 callback，定向 `AgentPromptMemoryGateTests` **5/5**。上一 runtime-admission 批次的 Unit **1716/4**、Integration **1094/369** 和定向 physical single-flight 结果保留在 `artifacts/test-results/runtime-admission-cancellation-singleflight`，不能冒充本轮重跑；此前同日的 Python **773 tests ran / 27 skipped / 0 failed**、完整 `ObservabilityTests` **73/73**、Docker daemon TLS probe **12/12**、direct validators 与 NuGet audit 同样只是保留证据。固定 Replay tuple 仍为 `openai-transport/v8`、`semantic-kernel-json/v10`，manifest SHA-256 仍为 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。本批次没有重跑 actionlint、ShellCheck、独立 `bash -n`、Kubernetes render/artifact、target-cluster live acceptance、mandatory SQL、真实 Docker lifecycle 或真实长时间 Prompt/GC/cgroup 压力；369 个 Integration skip 与这些现场场景不能计为生产验收。

## 2026-08-22 Kubernetes 目标集群只读验收 Gate

- `tools/ci/run_kubernetes_target_acceptance.py` 使用独立、短期、最小权限 `coding-agent-target-acceptance` ServiceAccount 对 exact context 生成 fail-closed snapshot；`tools/ci/validate_kubernetes_target_acceptance.py` 只接受 `coding-agent-kubernetes-target-acceptance/v10` evidence。operations bootstrap 位于 `deploy/kubernetes/operations/target-acceptance-rbac.yaml`，故意不进入 base kustomization。
- 三个 listener 使用互不共享的连接准入预算：public=`256`、management=`8`、operator=`32`。启用 dedicated listener 后，Kestrel 的进程级 `MaxConcurrentConnections` 必须保持 `null`，由每个 endpoint 的 connection middleware 在 TLS/HTTP 前独立准入；因此长期 public 连接饱和不会占用 management/operator 槽位。固定 `plane={public,management,operator}`、`outcome={accepted,rejected}` 指标和 active gauge 不含远端地址或请求数据。
- v10 同时固定三平面监听器：`8080` 只承载 application routes，`8081` 只承载 `/health`、`/health/live`、`/health/ready`，`8443` 只承载 operator mTLS routes。Kubernetes startup/readiness/liveness probe 只能使用容器端口 `management-http`；public Service、operator Service 与所有 ingress NetworkPolicy 都不得暴露 `8081`。target acceptance 必须先证明每个 Pod 的 `8080/health/*` 被拒绝，再通过 Pod proxy `8081` 验证 health，并在 v10 evidence 中记录固定端口、public rejection 与两次有界耗时。该只读检查不证明 kubelet、Ingress、Service mesh 或 CNI 的现场传输语义。
- operator mTLS listener 把 Kestrel TLS handshake deadline exact 固定为 `5s`，不再继承框架当前 `10s` 默认；未发送或未完成 ClientHello/mTLS 的 socket 必须在该窗口进入关闭路径。Production startup、API ConfigMap、repository Gate、target-cluster acceptance 与真实本地 TCP wire test 共同约束该值，并禁止 shared/Worker ConfigMap 或 workload env shadow。它只证明应用 listener deadline，不证明 Ingress、LB、service mesh、kernel backlog 或真实攻击容量。
- 正式入口必须由外部 release orchestrator 先持久化不可复用的 canonical UUID run-id，再调用 `tools/ci/manage_kubernetes_target_acceptance_identity.py bootstrap`；该工具 SHA-256 pin kubectl/bootstrap kubeconfig/RBAC manifest，创建 run-annotated exact 五对象，在 TokenRequest 前持久化不含 token、不可覆盖的 UID receipt，并生成 `0600` 最小 acceptance kubeconfig。无论 snapshot/validator 成败，独立 `finally`/post-job 都必须调用同一工具的 `cleanup`，以 receipt UID + run annotation + delete precondition 删除本次对象并清理本地状态。privileged bootstrap kubeconfig 与 acceptance kubeconfig 必须分离；删除本地 kubeconfig 不是 token revoke，ServiceAccount 删除也不是即时单 token revoke。SIGKILL 后 ServiceAccount/RBAC cleanup 的最终保证仍依赖持有独立 bootstrap 凭据的外部 release orchestrator；本地 stale-runtime reaper 只处理 dedicated Linux runner 私有 runtime，不执行 promotion、rollback、业务资源 mutation 或集群身份 cleanup。完整命令见 [`docs/operations-runbook.md`](docs/operations-runbook.md)。
- v7 继承 v6，并新增受保护的 `--expected-workspace-csi-provisioner`；v8 再新增每目标集群受保护的 `--expected-workspace-storage-class-uid`，阻断同名 StorageClass 删除重建后继续通过。两者都必须由本次 live target 之外的发布控制面批准，同时继续要求发布控制面保护 `--expected-api-server`、`--expected-cluster-ca-sha256` 与 `--expected-network-policy-specs-sha256`。前两者分别是 canonical HTTPS origin 与解码后 cluster CA bytes SHA-256；NetworkPolicy expectation 必须由 `calculate_kubernetes_target_network_policy_digest.py` 从受保护 release renderer 产出的 absolute strict Kubernetes `v1/List` JSON 计算。该 List 只能包含目标 Namespace 的 exact 六个 `networking.k8s.io/v1` NetworkPolicy，并要求 exact `name`/`namespace` metadata shape。所有 expectation 与 context、Namespace UID、镜像、route、source/change、replicas、kubectl 和 ConfigMap digest 一样，必须来自本次 kubeconfig/live target 之外的 approved release input，禁止从 live cluster 反算后自证。
- 正式 runner 与 validator 入口只允许 dedicated Linux runner；缺少 Linux procfs 或在 Windows 上运行会在读取目标凭据和发起网络请求前 fail closed。网络请求前，runner 对 kubectl 与 kubeconfig 做 bounded stable read 和 identity drift 检查，在 evidence parent 下创建随机 `0700` 私有 runtime，再长期打开 runtime、kubectl、kubeconfig 与 cache 的 no-follow handles。kubectl executable、`--kubeconfig`、`--cache-dir`、`HOME` 与临时目录都通过 `/proc/self/fd/<fd>` 绑定已审核对象，子进程使用 `close_fds=True` 与 exact `pass_fds`，并在每次调用前后重验 handle/path identity。resolved kubeconfig 必须是 exact `v1 Config`，仅含一个 cluster/context/user、目标 namespace、`server`、`certificate-authority-data` 与一个 bounded 三段式 static JWT；`exec`、`auth-provider`、`tokenFile`、client certificate/key、username/password、proxy、insecure TLS、CA 文件路径、TLS override 和任意额外字段全部 fail closed。kubectl 环境从空字典构造，只允许固定 locale/color、`KUBECTL_KUBERC=false`、`KUBERC=off` 及指向私有 handle 的 `HOME`、`USERPROFILE`、`XDG_CACHE_HOME`、`TMP`、`TEMP`、`TMPDIR`；不继承 CI/cloud secret、proxy、loader、profile 或父进程临时目录覆盖。静态合同与 mutation tests 会拒绝这些隔离措施被移除。
- Gate 要求 `--expected-token-audience` 来自受保护发布输入，并在首次 target API 请求前严格审计实际 static JWT：canonical base64url/strict JSON、Kubernetes v1.36 signer header shape、`RS256/ES256/ES384/ES512`、exact `aud/exp/iat/iss/jti/kubernetes.io/nbf/sub`、单 audience、专用 subject、`iat == nbf`、最长 1 小时 lifetime、最多 5 分钟 age、至少 40 分钟剩余、canonical lowercase JTI，以及只含 namespace 与 ServiceAccount name/UID 的 unbound private claims。JWT payload 本地 decode 不等于签名验证；随后 Gate 通过 exact API Server 的 `kubectl auth whoami` 锁定 exact subject/groups/唯一 canonical JTI extra，并要求 whoami credential ID 与已审计 JWT JTI exact 相等，再验证 required reads 与 Secret/RBAC/Namespace mutation/TokenRequest/Pod exec/attach/port-forward/log/eviction/scale/impersonation 等 forbidden 权限。它还绑定两个 Namespace UID、application/sandbox OCI digest、versioned route Secret、source/change/replicas、kubectl hash/version、rollout/ReplicaSet/Pod、EndpointSlice、PDB、当前 Pod Warning Event 与 API Server Pod-proxy health。schema 现为 `coding-agent-kubernetes-target-acceptance/v10`，expectation binding 同时包含受保护的 NetworkPolicy spec digest 与 workspace CSI provisioner token；live PVC 必须绑定 exact `coding-agent-workspace-rwop`，live StorageClass 必须匹配受审 provisioner、`WaitForFirstConsumer`、`Retain` 与 expansion policy。
- `tools/ci/calculate_kubernetes_target_config_digests.py` 从受保护 release-rendered 的三个 strict ConfigMap JSON 计算完整 `data` map digest；`tools/ci/calculate_kubernetes_target_network_policy_digest.py` 从受保护 release-rendered 的 strict `v1/List` JSON 计算六策略规范化 spec digest。BOM、duplicate property、relative/symlink input、错误 identity/metadata、额外或缺失策略与非字符串配置值都 fail closed。evidence v6 额外绑定 API Server 的 domain-separated pseudonym、cluster CA digest、`networkPolicies.specsSha256` 以及 Docker/API OTLP/Worker OTLP 三个 versioned TLS Secret expectation；snapshot 还要求每个受审 TLS materializer 的 `initContainerStatuses` exact、`restartCount=0`、空 `lastState`、唯一 `terminated` 状态、`exitCode=0`、`reason=Completed`、`signal=0`、批准 application digest 与 SHA-256 runtime `imageID`；evidence JSON 的 duplicate property 同样 fail closed。NetworkPolicy digest 不包含完整 spec/CIDR，也不是签名、认证或 provenance。
- private runtime 顶层 exact 四项为 `owner.json`、pinned kubectl、`kubeconfig` 与 `cache/`。runner 新建目录后立即获取 exclusive `flock`，并在任何 token-bearing kubeconfig 或 executable 副本之前，把 schema `coding-agent-target-acceptance-runtime-owner/v1` 的 runtime UUID、owner PID、PID start ticks、Linux boot ID、UID、创建时间和 kubectl 名称写入 `owner.json`，完成文件 `fsync` 与目录 `fsync`；每次创建新 runtime 前还会自动执行 stale-runtime preflight reaper。reaper 以 boot ID + PID + start ticks 防止 reboot/PID reuse 误判，只清理 released lock、足够老、owner 明确死亡且 exact-safe 的当前 schema tree；active、too-young、旧版/pre-marker、malformed、mode/UID drift、unknown entry、live owner + released lock 均保留；owner 或 inode identity timestamp 超前 captured wall clock 超过 5 分钟时按 `runtime-owner-clock-invalid` retained candidate 告警，而不是静默归入 too-young。独立 CLI `python tools/ci/reap_kubernetes_target_acceptance_runtimes.py` 对 retained candidate 非零退出；扫描、候选、reap、字节、cache 数量/字节/深度和 elapsed time 都有硬边界，deadline 只在 syscall 之间检查，不能强杀单个卡死的 filesystem syscall。cleanup 先删除 cache、kubeconfig 与 executable，`owner.json` 最后删除，再验证 root unlink postcondition 和 parent `fsync`；旧/pre-marker runtime 与 marker-last 后可能遗留的空 markerless root 禁止盲目递归删除。advisory `flock` 只适用于 dedicated、同 UID、私有本地 runner volume，same-UID hostile process 不在当前保证内。Windows 生产入口明确不可执行；本机未执行真实 target cluster 或 Linux reaper 故障注入，真实 SIGKILL、断电、reboot、共享 volume、跨版本运维仍须验收。目标 signer header shape、ServiceAccount/RBAC 外部 cleanup 最终保证及 TokenRequest eventual invalidation 也仍是生产边界，因此不能据此宣称完全生产就绪。详细边界见 [`docs/operations-runbook.md`](docs/operations-runbook.md) 与 [`docs/production-deployment.md`](docs/production-deployment.md)。

## 2026-08-22 Submission admission retained-refresh 与 readiness aggregate 分层预算

- `AgentSubmissionAdmissionGate` 的 `Meter` 攥在 singleton gate 实例内并随 gate `Dispose`，避免 static observable callback 长期引用已结束的测试/host 实例；同步 counter/histogram observer 抛错仍被隔离，不能影响 admission decision 或 cache publication。
- 新增 `coding_agent.submission_admission.refreshes.active` 与 `coding_agent.submission_admission.refreshes.abandoned_retained` 两个无动态标签的 `ObservableUpDownCounter<long>`。正常刷新为 `1/0`；coordinator 已 fail closed、物理 source 尚未 settlement 时为 `1/1`；真实 settlement 后为 `0/0`。`abandoned_retained` 始终是 `active` 的子集。
- Pod/进程重启会让本进程 current-state 指标消失或归零，但不等于远端 SQL 调用已经取消；排障必须保留 `service.instance.id`、累计 `refresh_abandonments`、SQL/连接池证据与 Pod 重启时间线。
- Submission admission 的 5 秒 deadline 仍只约束 SQL authoritative refresh；readiness aggregate 另有固定 6 秒应用级 deadline。API/Worker probe 固定 `/health/ready`、`periodSeconds=10`、`timeoutSeconds=7`、`failureThreshold=3`、`successThreshold=1`，因此完整预算是 `5 < 6 < 7 < 10`，而不是把剩余 2 秒全部交给 HTTP/调度。
- `AgentReadinessCoordinator` 对每个进程只运行一个 physical health aggregate。caller disconnect 只结束该 waiter；deadline 后固定脱敏地返回 503，并在不合作 aggregate settlement 前维持 `executions.active=1, executions.abandoned_retained=1`。任何迟到 Healthy 都不能覆盖已经发布的 fail-closed decision。
- readiness 指标为 `coding_agent.readiness.executions{outcome=healthy|degraded|unhealthy|deadline|failure}`、`coding_agent.readiness.duration`、`coding_agent.readiness.executions.active` 与 `coding_agent.readiness.executions.abandoned_retained`；两个 current-state instrument 无动态 tag，事故定位必须保留 OTLP `service.instance.id`。
- shared ConfigMap 必须精确设置 `AgentReadiness__HardDeadlineSeconds=6`；API/Worker role ConfigMap 和 API/Worker/migration/submission-operation workload 都不得 override。静态 validator 与 mutation tests 会拒绝 deadline 缺失、5、7、跨 role/workload 漂移，以及 readiness timeout 不满足分层预算。该合同只证明仓库清单，不等于真实 kubelet、CNI、Ingress、节点压力或 OTLP 背压验收。

## 2026-08-21 Command execution contract envelope

- `process/command` 的执行兼容证据已从 semantic `InputHash` 中分离：prepare 冻结 actual environment digest、Host/Docker backend 与 descriptor/backend/lifecycle/capture/routing/tool contract IDs，并把执行该工具的 exact deployment bytes 冻结为 `AgentWriterArtifactIdentity(schemaVersion: 1, sha256: ...)`；后续 resume/dispatch/reconcile 必须与持久化值 exact 相等。protocol/tool contract ID 只描述接口合同，不能替代实现 artifact identity。
- SQL migration 使用 15 个 nullable 字段和 trusted CHECK：legacy all-`NULL` command 保持 unknown；schema `1` 是无 target、无 tool artifact 的 base envelope；schema `2` 是 target schema `1`/`command-target-environment/v1` 但无 tool artifact；schema `3` 是 target v1 + tool artifact；schema `4` 使用 target schema `2`/`command-target-environment/v2`；schema `5` 使用 target schema `3`/`command-target-environment/v3` 与 Docker v8；schema `6` 使用 target schema `4`/`command-target-environment/v4` 与 Docker v9；schema `7` 使用 target schema `5`/`command-target-environment/v5` 与 Docker v10。schema `1`–`7` 全部是 terminal historical/read-only，durable schema `6`/`7` 的 Docker v9/v10 + target v4/v5 tuple 均不得由 current Worker 接管。schema `8` 才是 active current envelope，并要求 target schema `6`/`command-target-environment/v6` 与 tool artifact schema/digest pair 全部存在且 canonical。partial、非 command envelope 和不一致值全部 fail closed，禁止 default 或历史 backfill。
- production manifest 固定 exact Docker tuple，并声明 `toolArtifactSchemaVersion: 1` 与 `toolArtifactBinding: target-writer-artifact/v1`。target v6 descriptor 的 Host backend 必须按序绑定宿主 `dotnet`、`git`，Docker backend 必须绑定宿主 `git`、Docker v11 descriptor 与 TLS public-material identity；executable evidence 只含 logical name、path digest、content digest、length，不含 raw path。Docker v11 将 CA 作为无序 trust set，将 client certificate bundle 作为 leaf-first 有序链，并固定 client leaf DER 与 leaf SPKI；private key 只校验 leaf-key 匹配并进入进程私有 immutable snapshot，不做摘要，也不把该身份夸大为 daemon leaf pinning。Replay Preflight 以 aggregate-only SQL 区分 execution、target-environment 与 tool-artifact 的 missing/partial/invalid/mismatch；tool artifact 必须与从 `--target-artifact-root` 实际 bytes 重算的 target writer artifact exact 相等。action-specific/target digest 不被 SELECT 或 GROUP BY；tool-artifact digest 仅在内部 aggregate identity 比较所需的投影/分组中存在，三类 digest 都不会进入报告、issue 或 remediation。
- schema-2 target-environment attestation 已通过 raw-byte SHA-256 pin、detached ECDSA P-256/SHA-256 IEEE-P1363 signature、digest-pinned SPKI trust bundle、key/attestation revocation、validity 与外部 sequence floors，绑定 exact image digest、reviewed manifest、target writer artifact 和 canonical target v6 descriptor；command schema `8` 又把 exact tool implementation、所需 Host executable identities 与 Docker v11 client/TLS public-material identity 绑定到同一受准入 target。Worker route admission 会重算本地 target，因此 Git executable 或 TLS public material 漂移会在 claim 前拒绝。该 identity 不信任环境变量、raw path、assembly version、image tag 或 protocol string，也不宣称兼容 Sigstore/SLSA/in-toto/TUF，server leaf DER/SPKI双 pin已由启动 CLI前的 TLS probe强制，但 probe与 CLI分离连接，尚未形成同连接原子绑定。Job 已冻结 exact signed-evidence digest，Worker 只领取 route exact 相同的 Job；但它仍不证明具体 Kubernetes workload/Pod/container instance lifecycle、runtime capture artifact、remote provider identity、独立 durable anti-rollback 或真实 SQL/Docker/Kubernetes 验收，故 `ActiveRunCompatibilityUnprovable` 继续保留。
- 当前 manifest raw SHA-256：`bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-21 Durable in-process Developer tool-session contract

- `AgentDeveloperSessionCheckpoints` 已持久化 nullable schema/protocol/provider/catalog-digest 四元组；新 checkpoint 必须写 current exact contract，legacy 全 `NULL` 不设置 default、不回填，partial/invalid/unsupported 读取与接管全部 fail closed。
- logical session identity 由 session ID、generation 与 exact contract 派生；物理 workspace、路径、endpoint、凭据和 container/process instance 不进入 logical identity。Completed legacy patch 只允许读取已持久化结果，active legacy session 不允许执行工具。
- Replay Preflight 已把 `AgentLlmOperations` 作为第七张 durable 表纳入 aggregate-only 扫描，并覆盖状态 `0`–`3` 与 production LLM 六元组 exact match，四类固定 issue code 不暴露 catalog digest、SessionId 或物理定位信息；`ActiveRunCompatibilityUnprovable` 仍保留。
- 当前只闭合 in-process Developer provider与 deployment-level Job route；remote MCP/authenticated provider server/session identity、具体 Pod/container workload identity、runtime capture、独立 anti-rollback 及真实 SQL migration/permission/failure acceptance仍是生产 blocker。

## 2026-08-22 Kubernetes signed deployment-route 挂载与领取隔离

- production SQL route 不再由 Pod 名、Deployment 名、image tag、协议版本或环境变量推导：route 是 exact signed target-environment attestation raw bytes 的 SHA-256。API 创建 Job 时冻结 schema/digest，Worker claim SQL 只接受与其启动时准入 route exact 相同的记录；历史双 `NULL` route 保持 unknown、不回填且不可领取，Replay Preflight 会报告 missing/partial/invalid/mismatch。
- API 与 Worker 从同一个 immutable、versioned `coding-agent-deployment-route-v0000` 外部对象加载 evidence、detached signature、public trust bundle 与 reviewed replay manifest。四个文件都以独立 `subPath`、`readOnly: true` 挂载到 `/opt/coding-agent/deployment-route/`；普通 Secret/ConfigMap 整目录的 symlink 投影会被 runtime reparse-point policy拒绝。
- `AgentDeploymentRoute` 现在还要求 `ReplayManifestPath`，对 manifest 执行有界双读、路径 reparse-point 拒绝和 raw-byte SHA-256 pin，再进行 attestation admission。base 中 evidence/trust digest、sandbox image 与对象名仍是故意的 fail-closed placeholder；真实发布必须从同一个审核 release bundle patch，不能把仓库模板的静态 green 当成集群验收。
- `subPath` 不接收 Secret/ConfigMap 热更新，因此 route 升级必须创建新 immutable object、更新版本化 object name 并同时 rollout API/Worker；Worker 保持 `Recreate`，升级前继续执行 freeze、drain、Replay Preflight。静态 mutation tests 会拒绝缺文件、目录挂载、非只读、API/Worker object 不一致、mutable route object、manifest digest漂移、target image不一致、metadata route override或移除 `Recreate`。
- Worker 的 Docker mTLS source 使用 versioned immutable Secret `coding-agent-docker-client-tls-v0000`。该 projected Secret 只挂载给 UID/GID `1654` 的 non-root initContainer；initContainer 将 `ca.pem`、`cert.pem`、`key.pem` 复制为 UID/GID `1654:1654`、mode `0400` 的 regular files，写入 `medium: Memory` 的 `emptyDir`。Worker 主容器不直接挂载 source Secret，只以 `readOnly: true` 消费该 immutable materialized snapshot；结合 `supplementalGroupsPolicy: Strict`，避免 projected-volume group mode 扩宽私钥读取面。
- 当前证明仍停留在 deployment level。`metadata.uid/name` 只用于 telemetry/worker audit，未持久化成受签名的 per-Pod/container workload evidence；Pod UID、container ID/imageID、projected service-account token、TokenReview 或 SPIFFE/SPIRE identity 尚未进入 durable runtime receipt，因此不得声称实例级路由或 workload attestation 已闭环。

## 2026-08-21 Kubernetes 固定版本生产准入 Gate

- API、Worker、migration 已从共享 ServiceAccount 拆分为 `coding-agent-api`、`coding-agent-worker`、`coding-agent-migration`，三者均关闭自动 token；静态合同拒绝跨角色 Secret 引用。
- Namespace Restricted Pod Security 的 enforce/audit/warn 版本固定为 `v1.36`，schema target 固定为 Kubernetes `1.36.0`，避免 admission enforcement 随 `latest` 静默漂移。
- `tools/ci/validate_kubernetes_manifests.sh` SHA-256 固定 Linux Kustomize `5.8.1`、kubeconform `0.8.0`、kube-linter `0.8.3`；Git Bash/MSYS 会显式转交 `tools/ci/validate_kubernetes_manifests.ps1`，后者独立固定同版本 Windows amd64 资产 SHA-256。两条路径先用 `tools/ci/verify_kubernetes_schema_bundle.py` 校验仓库内 vendored 的十三个 Kubernetes `1.36.0` strict schema：来源固定到 `kubernetes-json-schema` commit `c8f4e61c63bc529749125ac566bccc6986e08d45`，manifest SHA-256 固定为 `550b7bae217330e93e0398fc9ca452b200d3aa906b69038ac005a55256e0eba2`，随后只使用本地 `{{.ResourceKind}}{{.KindSuffix}}.json` 路径执行 root-only render、strict schema、显式 security lint 与 repository-specific fail-closed policy；生产 Gate 禁止远程 schema fallback。新增的两个 cluster-scoped `scheduling.k8s.io/v1` PriorityClass 均显式 `globalDefault: false`、`preemptionPolicy: Never`，API 使用 `100000`、Worker 使用 `90000`；它们只改变排队优先级而不驱逐现有 Pod，且 Deployment 必须精确引用各自 class。
- production CI 和 release quality gate 都先运行 checksum-pinned actionlint `1.7.12`（`bash tools/ci/lint_github_actions.sh .`），再运行 checksum-pinned ShellCheck `0.11.0`，最后执行该 Kubernetes Gate。actionlint Gate 固定 Linux/Windows amd64 资产 SHA-256，拒绝本地 suppressing config、workflow 目录链接、未知非 YAML entry、空文件与 CR bytes，并显式关闭 ambient ShellCheck/pyflakes integration；静态 workflow lint 不等于真实 GitHub-hosted runner、OIDC、environment protection、artifact API 或 GHCR 验收。`kubernetes_artifact_contract.py prepare` 会在每次 Gate 前只清理 reviewed stale evidence，并拒绝 symlink/reparse point、hardlink、未知 entry 与不完整 status publication；CI attempt identity 固定为 `${{ github.run_id }}-${{ github.run_attempt }}-${{ github.job }}`，不能继承 self-hosted runner 或失败重试留下的旧目录。
- `artifacts/kubernetes/gate-status.json` 使用 `coding-agent-kubernetes-gate-artifacts/v1`，状态只能是 `running|failed|passed`。`passed` 必须绑定完整六文件集合；`failed` 可以保留已成功生成的 reviewed partial evidence；两种终态都逐文件绑定 exact byte length 与 SHA-256。running、stale attempt、目录 entry 漂移、内容漂移、空/截断 JSON、临时 status、hardlink 或未绑定 partial evidence均不可上传。`kubernetes-schema-bundle.json` 另行绑定 source commit、Kubernetes 版本、manifest digest、九个 schema 的长度/摘要与总字节数。
- `artifacts/kubernetes-cluster-admission/gate-status.json` 使用独立的 `coding-agent-kubernetes-cluster-admission-artifacts/v1`，attempt identity 在同一 run/job 基础上增加 `-cluster-admission`。`passed` 必须绑定完整 reviewed 顶层 evidence 和至少一份 `kind-logs/` 诊断文件；`failed` 只保留可安全解析并绑定的 partial evidence。递归扫描拒绝 hidden path、symlink/reparse、hardlink、特殊文件、越界深度/路径/文件数/总字节，并逐文件绑定 byte length 与 SHA-256。Gate 本身发布 `coding-agent-kubernetes-cluster-admission/v3`，同时记录 pre/post kind cluster enumeration、删除确认、临时目录清理与 `cluster-cleanup-evidence.json`；cleanup 失败也只能形成 terminal failed evidence。
- workflow 在任何 `if: always()` 上传前先执行独立 `finalize`/`verify`；hard kill或异常路径残留的 `running` 会转为 `failure.reason=workflow-finalization` 的 terminal failed evidence。上传仅在 finalizer step outcome为 success时运行，artifact name包含 `run_id`与`run_attempt`，`if-no-files-found: error`、`include-hidden-files: false`。`actions/upload-artifact` 已从 v4.6.2 升级并以完整 commit SHA 固定到 v7.0.1；GitHub提供的 archive digest是传输层摘要，不替代仓库内逐文件绑定。Mutation/unit tests还覆盖 action rollback、attempt/finalizer/outcome条件漂移、bare `if: always()`、缺文件 warn、hidden-file开启、finalizer顺序、bundle/README/schema hash漂移、extra/missing entry、duplicate JSON property、BOM/CRLF/NUL、symlink/reparse/hardlink、缺失 `KindSuffix`、远程 schema fallback、共享身份、Pod Security漂移、writable rootfs、mutable image、Secret交叉、API额外 egress、Worker私网 exclusion与工具 checksum。
- 该 Gate和本地 helper只证明仓库模板、固定 schema/security contract及本次 CI evidence custody；目标集群的 server-side defaulting、Pod Security/Admission webhook、CNI、RBAC/Workload Identity、Secret Store、CSI/RWX和 rollout仍须单独验收。

## 2026-08-19 Docker operation-time daemon admission

- Worker 领取新任务前的 5 秒 claim gate 保留；Docker backend 现在又在每个实际 CLI 入口前执行 operation gate，避免 claim 后直到 dispatch/cleanup 完全没有 daemon identity 复核。
- `docker run`、timeout reconciliation remove、Verified external cleanup、ephemeral cleanup 与 workspace container/volume remove 使用 Fresh probe；只读 `ps/inspect/logs/volume ls` 最多复用 1 秒 monotonic cache。并发 Fresh 使用 single-flight，顺序 Fresh 必须重新 probe。
- mismatch/timeout/unavailable/malformed/config-invalid 全部 fail closed，拒绝时 Docker runner invocation 为 0；新 metric `coding_agent.docker.runtime_operation_admission.denied{operation,reason}` 只使用固定低基数标签，错误/日志不包含 Engine ID、endpoint、stderr 或 TLS 路径。
- API-only 与 Host backend 不注册真实 Docker probe，仅使用 allow-all operation gate；Production Docker Worker 仍强制 expected daemon pin。
- 该实现只缩小 TOCTOU，不能形成 Docker API 原子事务：daemon 仍可能在 probe 后、`docker run` 的 create/start/attach 多请求期间或 in-flight execution 中漂移；mismatch 不会自动终止已运行 container，data-root/Engine ID 复制、remote mTLS 和真实 endpoint drift仍是上线 Gate。

## 2026-08-19 真实 Docker daemon lifecycle CI Gate

- 新增 `DockerConfiguredFact` 与 `CODING_AGENT_REQUIRE_DOCKER_TESTS`：普通无 Docker 环境明确 skip，production/release mandatory 模式缺配置、daemon 或 digest image 时 fail closed。
- mandatory manifest 保持真实 daemon acceptance 入口，要求覆盖 lifecycle v5 durable dispatch 后 container/result volume 保留、exact name/image/required labels/log policy/mount/environment/network/isolation、Running observation、identity conflict、NotFound 不重发、verified zero/non-zero result、capture artifact tamper 与 capture-supervisor failure fail closed、Verified cleanup、cache/result-volume orphan cleanup及 foreign-instance isolation；任何测试只有在真实 daemon 与 exact digest image 上实际执行且零 skip 才能计入验收，daemon logs 永远不得用于 receipt reconstruction。
- production CI 与 release quality-gate 使用与 `Dockerfile` 相同的 digest-pinned SDK image；从真实 CI daemon 取得并校验 `CODING_AGENT_DOCKER_TEST_DAEMON_ID` 后只写入 `GITHUB_ENV`，不打印或上传 ID；上传内容仍只有 `docker-version.txt`、image inspect JSON 和 `docker-durable-lifecycle.trx`。仓库合同锁定 digest、顺序、daemon pin、evidence 与 publish dependency。
- GitHub runner 本地 Docker socket 只是一层真实 daemon 验收，仍不能替代生产 remote mTLS、NetworkPolicy、RWX 多 Worker、daemon restart、日志截断/轮换和 Kubernetes takeover 故障注入。

## 2026-08-18 Developer round、Completed result 恢复与 SQL 热路径加固

- 新增 fenced `AgentDeveloperSessionSteps`：每轮在 LLM dispatch 前冻结 exact prompt，完成后 first-write-wins 保存 action、accepted observation、hash、round/budget cursor 与 no-progress/repeated 状态；takeover 会完整校验并重建 history。
- `ActionCounted` 只表示该轮是否推进一个 durable budget counter，不是通用 dispatch marker：`GetDiff` 与 Finish/Abort 必须为 `false`。当前仅因 validator 放行的 `ApplyTextEdits` 必然推进 Writes counter，恢复层才可用该字段区分可重物化 mutation 与派发前被拒绝的 mutation。
- takeover 在任何文件重物化前先对整个 journal 做两阶段 fail-closed 预校验：验证 workspace/generation、prompt/action/observation hash 与 canonical payload，按原 validator 和控制流确定性重建 ActionCounted、全部 budget counter、repeated/no-progress、DiffInspected/HasChanges，并要求 Finish/Abort 使用 exact control observation 且位于最后一轮。任一后续轮或 cursor/语义漂移都会在 LLM/tool dispatch 前拒绝，不能先重放早期 mutation 再发现尾部损坏。
- 停滞检测使用独立 execution identity：完整 canonical action payload 与 SHA-256 继续作为 durable journal、SQL/Local store 和 `RepeatedActionCount` 的不可变合同；运行时连续重复与多周期 detector 只排除不会影响工具执行的顶层 `DeveloperAction.Reason`。`TextEdit.Reason` 仍进入 identity，因为它会写入最终 change metadata。detector schema 已升级到 v2，并同时验证 full-payload hash 与派生 execution hash；takeover 会从 durable canonical payload 重建两套游标，模型只改 Reason 不能规避终止门禁。
- `ApplyTextEdits` 恢复通过 durable file receipt 重物化；只有整个 journal 预校验通过后才重放 counted mutation。read-only action、build/test 不重放，只恢复已接受 observation。
- Finish 首次完成时把 schema v2 lossless canonical `CodePatch` 与 SHA-256 在同一 fenced SQL Serializable transaction 中写入 append-only `AgentDeveloperSessionResults` 并将 checkpoint 转为 `Completed`。v2 锁定 property order、camel-case member、strict string enum 与 JSON encoder，并精确保留源码 CR/LF/Unicode；legacy normalized v1 仅保留读取兼容。重复同值完成幂等，冲突结果、缺失结果、非 Completed 意外结果、generation mismatch、非规范/超长/drive/ADS/重复路径、内容状态和 original-content hash drift 均 fail closed。
- `Completed` 接管直接 replay immutable result：不重新调用模型、不加载 step journal、不读取或创建源/候选 workspace。该结果重放不等于外部 Git、进程、容器或文件系统 exactly-once。
- SQL `Prepare/Complete` 不再每轮加载全部历史大 payload；Serializable transaction 使用 `(SessionId, RoundNo)` 聚集主键上的 `UPDLOCK/HOLDLOCK/FORCESEEK` aggregate summary，并以 `MAXDOP 1` 保持短事务锁序可预测。
- 新增 `coding_agent.developer_step_store.operations/errors/duration/journal_rounds`，仅使用固定低基数 operation/outcome 标签。step payload 含 Prompt、源码、diff 和命令输出，禁止进入 telemetry、公共 Event 或 SSE；生产必须使用 TDE、备份加密、最小权限、审计与受控密钥管理。
- 仍不得宣称外部 exactly-once：多文件 edit 不是整体事务；read-only dispatch 后、step complete 前可能重新读取；team message 依赖稳定 EntryId；真实 SQL key-range lock、执行计划、多 Worker takeover 和权限尚未在当前环境验收。

## 2026-08-19 审批 Git durable receipt 与证据漂移

- `CherryPick` 审批现在先冻结稳定 OperationId、语义输入、环境指纹和 verification contract，再按 `Prepared -> Dispatched -> Observed -> Verified` 写入 Action Journal；receipt 绑定候选 commit、集成 HEAD、parent/tree、规范化 message hash 与 identity hash，外部 identity 不暴露仓库路径或 source identity。
- 接管遵循 verify-before-retry：`Dispatched` 先核对 base/head 与 Git 证据，只有能证明副作用未发生且 frozen contract 未漂移时才允许受控重试；`Verified` receipt 后若 `RepositoryIntegrated` Job checkpoint 写失败，新的 Worker 以 receipt 对账并补 checkpoint，`DispatchCount` 保持 1，禁止再次 cherry-pick。
- `Verified` 只表示某一时刻验证成功，不表示可变 Git 仓库永远不变。外部 reset、HEAD/tree/parent/message/identity drift 或 receipt 冲突会执行 `Verified -> ManualRecovery`；原 output/verification hash 与 append-only events 保留用于取证，且状态机禁止回到 `Dispatched`。
- SQL 与 Git 不存在跨系统原子事务；该实现提供稳定身份、fencing、append-only evidence 和恢复决策，不宣称 Git exactly-once。真实 SQL Server、多 Worker、RWX 仓库、外部 reset、checkpoint/transition 失败和进程 kill/failpoint 必须在 staging 零 skip 验收。

## 2026-08-19 SourceIntegration 终态 receipt 失效升级

- 正式源码集成使用 fenced `SourceIntegrationJournal`，原子 Git 发布路径为 `Validated -> CommitObjectCreating -> RefUpdatePending -> Committed`；候选 commit SHA 在 reference CAS 前持久化，takeover 先对账 commit/ref/tree 证据，不重复创建或发布。
- durable publication 只允许 frozen canonical `refs/heads/*`。detached HEAD 的 direct-ref 模式无法与 OID compare-and-swap 组成一个受支持的原子前置条件；因此三层防护由 `AgentOrchestrator`、`SourceIntegrationCoordinator` 和 `GitTool` 共同拒绝 `HEAD`，且不会先修改原始 source tree。
- frozen target ref 的 OID 与 base 相等仍不足以证明 source worktree 属于该 branch：外部进程可把 worktree 从 `main` checkout 到同 OID 的 `feature`。活动态现在在首次/接管 patch、apply/rollback dispatch 前后、validation、candidate 创建、CAS 前以及 publication 对账到 `Committed` 前验证 `git symbolic-ref -q HEAD` exact 等于 frozen target；不相等时保留现有 receipt 并隔离。若 CAS 已成功才检测到漂移，target ref 可能已经发布，运维必须按 journal/ref/reflog 证据处置，禁止自动重试。
- `Committed`、`Completed`、`RolledBack` 都只表示终态写入时证据成立，不是对可变工作树和 Git ref 的永久声明。后续 tree/ref reset 或人工修改会分别以固定 reason `terminal-tree-evidence-drift`、`terminal-commit-reference-drift`、`terminal-rollback-tree-drift` 单向升级到 `ManualRecovery`。
- 升级保留原 `CommitSha`、`ValidationHash`、patch/completion/rollback tree receipt，只新增低敏 recovery reason 与当前 observed tree；`ManualRecovery` 仍禁止回到 patch、commit、ref update 或 rollback 执行态，旧 fencing token 不能提交升级。
- SQL schema 的 transition/aggregate constraints 同步允许终态 receipt 失效升级并要求保留相应 receipt。真实 SQL 测试已添加；无 SQL Server 环境中的 skip 不是生产验收，仍须在真实 Git + SQL + 多 Worker/RWX staging 注入 ref reset、tree drift、lease takeover 与 kill/failpoint。

## 2026-08-19 Git-native worktree custody 与生产边界

- 适用范围是请求 commit、已冻结 canonical `refs/heads/*` target、且仍处于活动 SourceIntegration 状态的原子发布路径。协调器先持有分布式 source mutation lease，再启动 `git update-index --index-info` 的长事务占有 `index.lock`，并启动 `git update-ref --stdin`，以 `start`、`option no-deref`、`symref-verify HEAD <frozen target>`、`prepare` 占有 `HEAD.lock`。获取后必须在 guard 内重新验证 pre-tree、base ref 与 active symbolic branch，封闭“检查后再拿锁”的竞态。
- patch apply/takeover、validation、失败补偿 rollback 与 commit-object creation 期间两个 guard 持续存活，并在关键 dispatch 前后验证 source lease、guard process 和 lock 文件。准备执行 reference CAS 时只中止并释放 `HEAD.lock` guard，让 `git update-ref --no-deref <target> <candidate> <base>` 能更新 frozen target；`index.lock` 不释放。CAS 返回后立即重获 prepared `HEAD.lock`，再次验证 HEAD 仍 symbolic 指向 frozen target，然后才允许写入 `Committed` checkpoint。
- 首次 `Prepared` 获取不到 custody 时抛出不可用错误、保持 `Prepared` 且不 dispatch patch，允许在外部冲突消除后重试；活动状态 takeover 无法获取时以 `source-worktree-custody-unavailable` 进入 `ManualRecovery`。已获取 custody 后 guard process/lock 消失、CAS 后无法重获 HEAD guard 或无法继续证明 ownership 时，以 `source-worktree-custody-lost` 隔离；此后禁止自动 rollback、candidate creation 或再次 CAS。若 CAS 可能已成功，journal 必须保留 `CommitSha`/`RefUpdatePending` evidence，不能按“未发布”重试。
- 系统不会盲删未知 `HEAD.lock` 或 `index.lock`。Pod/节点硬杀后发现残留 lock，人工处理顺序必须是：先确认仓库相关 Git guard/porcelain 进程均已退出；再确认不存在活动 source mutation lease/owner；再检查 SourceIntegration journal、candidate SHA、target ref/reflog 与 tree evidence；只有三项均有审计证据且代码所有者批准后，才可处理明确判定为 stale 的 lock。无法证明时保持冻结并升级人工恢复。
- 该机制只阻挡遵守 Git lock protocol 的普通 Git mutation，不防恶意同 UID 进程、直接写工作树/`.git` 文件、lock 路径替换攻击或底层共享 RWX 存储 mutation，也不构成 filesystem/Git/SQL 分布式事务。生产仍必须为 source 提供独占 mount/单写 ownership、进程/UID 隔离，并禁止未受控 IDE、sidecar、hook、同步器和其他 Worker 写入。
- 当前本地真实 Git 与 fake/coordinator 覆盖不能替代生产验收；真实 SQL Server + 真实 Git + 至少两个 Worker + 共享 RWX/mount 故障注入的 kill gate 尚未完成。完成该 Gate 前不得声称系统“完全生产就绪”，skipped SQL/Docker 测试也不得作为替代证据。

## 2026-08-22 Developer cleanup administrative fairness 与故障隔离

- pending、stale processing、stale settling、stale `.prepared` 与 untracked quarantine reconciliation 现在分别使用持久化 scan cursor，按 filename round-robin，并在进程重启后继续。每类每轮最多选择 `ReaperBatchSize × 4` 个候选；候选内存和 record 读取有界，但当前仍完整枚举目录，CPU 为 O(n)。超大 backlog 仍需真实 RWX 容量测试，必要时采用 prefix-sharded custody 或 indexed durable queue。
- pending/stale destination record read 的 source-missing race、IO/ACL denial 已单 artifact 隔离。fenced settlement publish 的权限失败保留 owned settling custody；`IOException` outcome unknown 只有在重新读取并验证 canonical destination identity/lineage 后才按幂等成功处理，无法对账时禁止删除或重试未知副作用。
- untracked quarantine registration 的单目录 IO/ACL 失败不再终止整轮 sweep：故障目录和内容原样保留，记录低基数 `quarantine-reconcile-failed`，后续合法 quarantine 仍可进入 custody 并清理。
- pending 以及 processing/settling/prepared/quarantine administrative scan 的枚举器创建或 lazy `MoveNext` 若遇到 `IOException`/`UnauthorizedAccessException`，现在按 custody root 隔离：分别记录 `pending-scan-enumeration-failed` 或 `administrative-scan-enumeration-failed`，丢弃该 root 已部分收集的窗口且不推进其 cursor，其他独立 root 继续 sweep。这里没有使用 `IgnoreInaccessible` 静默跳过未知 custody；readiness 对无法枚举的 custody root 仍应保持 unhealthy。
- reaper 不再复用 sweep-start wall clock：每条 pending record 在读取后重新判断 `NextAttemptAt`，claim 使用不早于该 record 已持久化 `UpdatedAt` 的 attempt 开始时间；删除和 heartbeat 停止后再取得 settlement 时间，并以不早于 attempt start 的值计算 orphan age、`LastAttemptAt`、`UpdatedAt` 与 `NextAttemptAt = settledAt + backoff`。长删除不会把退避时间提前消耗掉，也不会让同一 sweep 中后来变为 due 的 record 被陈旧时间无谓跳过；取消后回 pending 同样记录真实 settlement `UpdatedAt`。
- cleanup custody record 使用固定 `16 KiB + 1 byte` 缓冲区读取有界快照，不依赖可能变化或失败的 `FileStream.Length`；写入端先序列化为 UTF-8 bytes、验证同一 `16 KiB` 上限，再 write-through + flush + atomic move，形成读写对称大小合同。JSON 使用 .NET 10 strict 配置：字段名大小写敏感，duplicate property、未知字段、大小写 alias、宽松 number/null/required-member 语义都 fail closed。持久计数、字段长度、时间线与 claim 配对仍受约束：immediate/reaper count 分别限制为 `0..10` / `0..1000`，`CreatedAt <= UpdatedAt`，`NextAttemptAt >= CreatedAt`，`LastAttemptAt` 与 `ClaimedAt` 必须落在 `[CreatedAt, UpdatedAt]`，`ClaimOwner/ClaimedAt` 必须成对。超大、歧义、溢出或结构损坏记录在任何 workspace delete/republish 前 fail closed；processing/settling corrupt move 成功或失败都不会阻断同轮合法 pending cleanup，最大合法 reaper count 使用饱和递增而不会触发 `OverflowException`。
- cleanup custody 当前采用 schema `2` 双读/单写迁移：schema `1` 仅兼容读取且不得携带 checksum；所有新写、retry、stale recovery 与 settlement 重写都升级为 schema `2`。schema `2` 要求 canonical lowercase 64-hex `ContentSha256`，对固定顺序的 schema/orphan/path/timeline/attempt/failure/claim 语义字段计算 SHA-256，排除 checksum 自身，并使用 fixed-time byte comparison 验证。缺失、非 canonical、字段被改、checksum 被改、保留 checksum 的 schema downgrade 与 future schema 都在任何删除/republish 前 fail closed。
- corrupt custody 成功移入 exhausted 后，canonical `{orphanId}.corrupt-{guid}.json` 或 `{orphanId}.{claimId}.corrupt-{guid}.json` marker 会继续占有该 orphan；quarantine reconciliation 不得把仍有 corrupt evidence 的 workspace 当作 untracked 重新登记并删除。lookalike/malformed marker 不获得该授权。低基数 `coding_agent.developer_session_cleanup.custody_integrity{outcome=legacy-read|checksum-invalid|unsupported-schema}` 与 `/health` 的 `legacyActiveRecords` / `integrityProtectedActiveRecords` 用于观察迁移和回滚排空，不包含 orphan/session identity；legacy count 本身不直接使 readiness unhealthy。
- checksum 只检测规范化语义的意外 bit rot 或未经同步的内容修改，不是 MAC、签名或 PVC 写权限边界。能写共享卷的攻击者可以重算 SHA-256；schema `1` 兼容窗口内还可能降级记录。因此不能把本轮称为恶意篡改防护。Worker 清单继续使用 `strategy: Recreate` 并声明 custody schema annotation `"2"`；回滚到不理解 schema `2` 的旧 Worker 前必须冻结提交、排空 Worker，确认 `/health` 的 pending/processing 为 `0` 且持久卷不存在 active custody，否则旧 Worker 会 fail closed，甚至把 v2 记录转移到 exhausted 后停止自动清理。
- 新增镜像内只读 `CodingAgent.DeveloperSessionCleanupPreflight` 作为旧 Worker 回滚授权的一部分：它对 workspace 管理树执行两遍、有界、严格 UTF-8、reparse fail-closed 的稳定快照扫描，任何 active session、quarantine、pending/processing/settling/prepared/exhausted custody、非法 cursor、未知管理 artifact、扫描不完整或两遍漂移都阻断。退出码 `0/2/3/4` 分别表示 cleanup 状态清空、参数错误、已知 blocker、扫描不完整或不稳定；`0` 只证明 cleanup-state 局部条件，不代表 SQL/replay/deployment-route 或整体回滚已获准。手工 Kubernetes Job 使用 exact digest placeholder、双重只读 PVC、安全上下文并故意不进入 base kustomization。
- 完整 Integration Gate 暴露并修复了 durable Job create/claim cache race：SQL store 已返回 `Created` 前，新持久化 Job 可能已被 Worker claim 并把更新后的 fenced state 写入进程 `_jobs`。durable 模式现在以 store 作为 Job identity/uniqueness authority，将此时的 cache `TryAdd` 失败视为合法竞态；local/idempotent local queue 仍保持冲突即失败。异常补偿只按 exact key/value 删除本次 submission 插入的 state，不得误删 Worker 已替换的状态。确定性回归会在 store 持久化后阻塞 create return，强制 Worker 先 claim，并证明创建成功且只执行一次。
- 完整 Integration Gate 还暴露并修复了 durable terminal snapshot TOCTOU：durable active lease 的读取现在在锁内 clone，并对同一个 clone 判断 terminal；任何 leased terminal projection 都必须重读 durable store。未通过 fenced `SaveLeasedAsync` 的本地 loser 终态不会向 API 暴露，winner 终态会触发 lease-loss、取消 loser 并刷新缓存。随后新增的 `Idempotency-Key` 竞态回归又证明，幂等事务虽已返回持久化权威 snapshot，旧的 replay response 仍可能被 cache freshness 选择替换为未提交的本地 loser terminal；durable replay 现在始终返回该事务 snapshot，进程 cache 只保留给正在执行的 leased projection。修复前真实结果为 `Expected Running / Actual Succeeded`；authority 相邻定向 `3/3`、新 replay 竞态独立重复 `25/25` 均通过。这仍不替代真实 SQL、多 Worker、网络分区、HA/failover 或 exactly-once 外部副作用验收。
- `AgentJobManager` 不再公开同步 `Get`/`GetEvents`：它们只能读取 process-local cache，在 durable 模式会绕开 `GetAsync`/`GetEventsAsync` 的 SQL authority、fenced terminal 重读和 store event paging。生产 Controller 原本已全部使用异步入口；本轮将 local snapshot/event helper 收窄为 `private`，并加入反射 API-surface 回归。修复前该回归真实列出两个公开方法而失败，修复后 `1/1`、`AgentJobStoreTests 14/14`、`DurableAgentJobManagerTests 78/78` 均通过。
- 2026-08-25 本地证据：locked restore、repository text hygiene（683 files）与 format verify 通过；Debug/Release 均 `0 warnings / 0 errors`；Unit `1675 passed / 4 skipped / 0 failed`（1679 total）；Integration `1025 passed / 357 skipped / 0 failed`（1382 total）；Python CI/validator/mutation suite `716 passed / 27 skipped / 0 failed`（743 total）。OTLP/Observability headers/shadow-configuration/HTTPS/compression/transport-identity/temporality/histogram 专项 `46/46 passed`，Kubernetes production contract `268/268 passed`，target acceptance contract `56 passed / 5 skipped / 0 failed`，Restore/runtime-observation 专项 `67/67 passed`，production workflow contract `10/10 passed`，SQL restore 专项为 `1 passed / 9 skipped`，其中 9 个真实 SQL 用例因本机没有 master connection 而未执行。重新发布的 restore artifact 为 56 files、27 dependency libraries、13,641,163 bytes，first-party closure 仅含 Domain、EventRetention.Core、EventArchive.Core 与 EventArchiveRestore；entrypoint SHA-256 为 `35d6b4e99412b38d1a676f34986bcf455a34dd8d220100f4dbc8abaa13344c00`，dependency manifest SHA-256 为 `01efe4185476ba2d951d58feba943fa3d2ed1f34d4d0bb5f8870a275d08a15dc`，SQL SHA-256 为 `c807f9733938a6376e161f022e2b9b3168fd07ff90a61a6f54ad6aa5f441700b`，隔离 validator 通过。Replay、cleanup rollback、submission admission、release pushed-digest、Kubernetes production contract validator、NuGet direct/transitive vulnerability audit、actionlint 1.7.12 与 checksum-pinned ShellCheck 0.11.0 均实际通过。完整 Windows Kubernetes render/schema/lint 静态 Gate 通过，kubeconform 为 `22 valid / 0 invalid / 0 errors / 0 skipped`，KubeLinter passed，attempt `41c0d8fea563446e80ab0571620a9771` artifact 验证为 terminal `passed`。 OTLP wire 专项通过真实 Kestrel loopback 覆盖 HTTP/protobuf 与 h2c gRPC 的 traces/metrics path、headers、content type、body/frame、Gzip `Content-Encoding`/`grpc-encoding`、compressed frame flag/length、解压后 protobuf，以及 unauthenticated 诊断不泄漏测试 credential；它只证明本地 SDK exporter 的真实 socket 行为，不替代真实 Collector decompression/compatibility、policy、TLS/mTLS、rotation/revocation、CPU/延迟/容量、queue/retry/backpressure、丢数或 backend ingest。当前主机仍没有真实 SQL Server、Docker CLI/daemon、可用 WSL distribution 或目标 Kubernetes 凭据；mandatory SQL runtime、真实 Docker lifecycle/mTLS、kind cluster admission、target acceptance、独立 observer 的真实 Kubernetes 读取、真实 Collector auth-header rotation/revocation、TLS/mTLS/compression/backend、GitHub Actions/OIDC/Fulcio/Rekor/GHCR 发布链、KMS/HSM/WORM、多 Worker/RWX、HA/failover、RTO/RPO、权限漂移和 kill/断连故障注入仍未验收，skipped/static/mock/synthetic 结果不得被描述为系统“完全生产就绪”。
- 2026-08-26严格串行完整Gate：Release build `0 warnings / 0 errors`；Docker TLS provider定向`45 passed / 0 failed / 0 skipped`；Unit `1713 passed / 4 skipped / 0 failed`（1717 total）；Integration `1035 passed / 368 skipped / 0 failed`（1403 total）；repository text hygiene `683 files`、`dotnet format --verify-no-changes`（583 files、0 changed）、Replay preflight与manifest hash复核、Kubernetes render/strict schema/security lint、Kubernetes production contract及release pushed-digest contract全部通过。Kubernetes attempt为`1a07825deef642a08409df3c21c1583a`，6-file artifact为terminal `passed`。这些结果证明本地仓库合同回归为green；368个Integration skip仍包含未配置的真实SQL/Docker或平台现场Gate，不能计为生产验收。
- 2026-08-26 Prompt memory bounded-admission 批次先以旧实现真实复现第 `65` 个 waiter 未立即拒绝、最终由测试外层 timeout 收敛的失败，再冻结 `64 waiter / 5 秒` admission、稳定 `queue-full|capacity-timeout` 类型、五项低基数指标、caller/grant/timeout/setup race cleanup 和四类 Agent 的 provider-dispatch 前短路。定向 `27/27`；完整 Unit `1734 passed / 4 skipped / 0 failed`（1738 total）、Integration `1094 passed / 369 skipped / 0 failed`（1463 total）、Python `773 ran / 27 skipped / 0 failed`、Release build `0 warnings / 0 errors`、text hygiene `691 files`、locked restore、format verify、NuGet direct/transitive vulnerability audit及 Replay/cleanup rollback/submission admission/release pushed-digest/Kubernetes production direct validators 均通过，Windows `CurrentUser\CA` 在 Unit/Integration 均为 `28 -> 28`。证据目录为 `artifacts/test-results/prompt-memory-bounded-admission`。本批次未运行真实 SQL、Docker daemon/remote mTLS、Linux cgroup v2、目标 Kubernetes/Collector、长期 Prompt/GC/RSS/OOM 压力、actionlint、ShellCheck 或独立 `bash -n`，不得把本地 green 描述为这些现场 Gate 已通过。

## 2026-08-26 Prompt memory overload 的 HTTP/durable 生产合同

- `/api/agent/run` 在进程内 Prompt-memory admission 出现 queue-full 或 5 秒 capacity-timeout 时返回 `503 Service Unavailable`，同时返回 `Retry-After: 5`、`type=urn:coding-agent:problem:execution-capacity-unavailable`、`retryable=true`、`correlationId` 与稳定机器码 `agent_prompt_memory_queue_full|agent_prompt_memory_capacity_timeout`。这里表达的是服务实例暂时没有执行容量，不是调用方请求配额；`429` 继续保留给 submission/rate-limit 层。
- Durable Job 将同一 `failureCode`/`retryAfterSeconds=5` 投影到 Job 顶层、`Result` 和 SSE terminal progress。该拒绝发生在 provider dispatch 前，形成普通 `Failed` 终态，不进入 `ManualRecovery`，也不会由后台自动重试；只有调用方显式调用 `/retry` 才创建新 attempt。
- 公共响应只使用冻结的脱敏消息，不返回 Prompt、requested/capacity 数值、异常类型或内部异常 payload。`coding_agent.run_overload.projections{surface=synchronous|durable,reason=queue-full|capacity-timeout}` 只使用固定低基数标签，hostile `MeterListener` 也不能改变业务结果。
- 旧行为失败证据位于 `artifacts/test-results/prompt-memory-overload-projection-old-failure`；修复后证据位于 `artifacts/test-results/prompt-memory-overload-projection`。本轮定向 Unit `70/70`、定向 Integration `75/75`、完整 Unit `1735 passed / 4 skipped / 0 failed`、完整 Integration `1096 passed / 369 skipped / 0 failed`、Python CI contracts `773 ran / 27 skipped / 0 failed`，Release build 为 `0 warnings / 0 errors`。369 个 Integration skip 包含未配置的真实 SQL/Docker/平台 Gate，不能计为生产现场验收；本轮也没有运行真实多 Worker、目标 Kubernetes/Collector、Linux cgroup/长期容量 soak、actionlint、ShellCheck 或 Windows `CurrentUser\CA` 前后计数。
- Prompt gate 与 projection counter 都是 per-process，不是跨 Pod distributed quota。replay 合同保持 `openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-26 Durable overload retry cooldown

- Durable Prompt-memory overload 仍公开 `retryAfterSeconds=5`，但该值现在不再只是客户端建议。对 `agent_prompt_memory_queue_full|agent_prompt_memory_capacity_timeout` 的失败父任务，`POST /api/jobs/{jobId}/retry` 会以持久化 `CompletedAt + 5s` 计算 retry-not-before；截止时间前不创建 child、不分配下一 attempt，也不写入幂等提交，返回 `503 Service Unavailable` 与向上取整的剩余 `Retry-After`。
- retry-deferred ProblemDetails 固定为 `type=urn:coding-agent:problem:retry-deferred`、`code=agent_job_retry_deferred`、原始稳定 `causeCode`、`retryAfterSeconds`、`retryable=true` 和 `correlationId`。公开正文不包含 Prompt、requested/capacity、内部异常类型或任务 payload。
- 只有 Job/Result/terminal time/failure code/retry seconds 的持久化形状完全一致时才执行 cooldown；overload snapshot 漂移会 fail closed 为 integrity failure，而不是绕过 deadline。普通非 overload 失败的显式 retry 语义保持不变；截止时间到达后，同一幂等键可正常创建 `attempt=2`。
- 新增低基数指标 `coding_agent.job_retry.deferrals{reason=queue-full|capacity-timeout}`。指标 callback 位于 job lock 外，并由 telemetry wrapper 隔离；恶意 `MeterListener` 抛异常仍必须返回同一 503，且不得创建 child。
- 旧实现“立即 retry 返回 202”的真实 red TRX 位于 `artifacts/test-results/prompt-memory-retry-cooldown-old-failure`；green 证据位于 `artifacts/test-results/prompt-memory-retry-cooldown` 和 `artifacts/test-results/prompt-memory-retry-cooldown-full`。定向 cooldown `6/6`、retry/idempotency/lifecycle 回归 `157/157`、完整 Unit `1735 passed / 4 skipped / 0 failed`、完整 Integration `1100 passed / 369 skipped / 0 failed`、Python `773 ran / 27 skipped / 0 failed`，Release build `0 warnings / 0 errors`。
- 该保护阻止 deadline 之前的容量重试风暴，但不宣称解决 deadline 到达后的多调用方并发分叉；调用方仍应使用稳定 `Idempotency-Key`、有界总重试预算和 jitter。真实 SQL 多 API 实例并发、时钟偏差、故障转移、长期 overload soak 与 post-deadline duplicate-successor 仍属于后续生产 Gate。
- Replay 合同未变化：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-26 Durable retry lineage topology 与 legacy 原子导入

- Retry lineage 现在不仅禁止同一 parent 分叉，还要求完整持久化拓扑满足：root `attempt=1`、parent 必须存在且已经是 `Succeeded|Failed|Cancelled`、child `attempt=parent+1`、无环且每个 parent 最多一个直接 successor。任何损坏都 fail closed，不能在启动或保存时静默修补。
- File store 只接受 canonical `{JobId:N}.json`；非法 JSON、文件名/JobId 不一致、duplicate JobId、duplicate idempotency digest、orphan/nonterminal parent、attempt gap 或 duplicate successor 都会阻断初始化。Job store 根目录不得混放 report、备份或人工注释文件。
- SQL Server 以 `FK_AgentJobs_ParentJob`（`NO ACTION`）、`CK_AgentJobs_RetryLineage`、`UX_AgentJobs_ParentJobId` 和 startup data audit 共同执行边界。Migration 在发现 root attempt、orphan、nonterminal parent 或 attempt gap 时抛出 `51020`；禁止自动猜测 parent 或改写 attempt。
- exact same-key replay 的判定仍早于 parent topology，因此一个已成功创建的请求可以稳定 replay；新建 child 必须在同一事务内锁定并验证 terminal parent 与连续 attempt。已有 child 后 parent 不能回退为 nonterminal。
- 从 legacy JSON 向空 SQL store 的首次导入改为 parent-first（`Attempt → CreatedAt → JobId`）整批事务：`Serializable` 加 `TABLOCKX, HOLDLOCK`，事务内再次确认目标为空，任一 snapshot 失败则整批 rollback，deadlock retry 重启整个事务。源 JSON 保留供审计。
- 本地证据：File lineage red `8 failed / 7 passed`、green `15/15`；retry/File/SQL 配置型定向 `83 passed / 21 skipped`；完整 Unit `1735 passed / 4 skipped`；完整 Integration `1113 passed / 386 skipped`；Release build `0 warnings / 0 errors`；format 与 Replay contract validators 通过。SQL、Docker、Kubernetes 现场测试在本机仍未配置，所有 skip 都不计为生产验收。
- Replay tuple 未变化：`openai-transport/v8`、`semantic-kernel-json/v10`、manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-26 Coordinated File admission、bounded retry lineage 与 removable local FIFO

- 修复了 File/local 原子创建的 persisted-before-slot 窗口。旧路径可能先写入 durable JSON，随后才由 manager 领取进程 semaphore；当两者容量漂移时，会留下已持久化但没有本地执行准入的 queued orphan。现在 retry/idempotent create 使用 `TryCreateIdempotentWithAdmissionAsync`：File store 在同一创建锁内完成稳定仲裁后调用一次性 `AgentJobCreateAdmissionReservation`，只有 reservation 成功才写文件；reservation 不可用返回 `LocalAdmissionUnavailable`，manager 对外仍稳定投影为 `429 queue full`，且不创建文件、缓存或 FIFO 条目。持久化失败会释放 reservation；`Created` 返回时 reservation 必须仍被持有。
- Coordinated File create 的顺序冻结为 `submission admission → exact replay/conflict → parent topology → existing successor → retry attempt budget → persisted active capacity → process-local admission reservation → durable file write → process cache → removable local FIFO`。replay/conflict/successor/attempt-limit/capacity 分支不会调用或释放未持有的 reservation。普通无 key root 没有幂等或 retry topology 仲裁，仍在持久化前直接保留本地 slot；SQL durable-lease provider 继续使用数据库事务、共享 active capacity 与 Worker claim，不参与本地 reservation 协议。
- 修复了 queued cancellation 的 stale signal 窗口。旧 bounded `Channel<Guid>` 在任务取消并释放 admission slot 后仍可能保留旧 signal，使 replacement 已持久化却因 channel 仍满而无法入队。现在本地队列是私有 `LocalJobQueue`：`LinkedList<Guid>` 保持 FIFO，`Dictionary<Guid, LinkedListNode<Guid>>` 支持按 JobId O(1) 删除，`SemaphoreSlim` 只表示可读取 item。queued cancellation 必须先 `_queue.TryRemove(jobId)`，再释放 admission slot；startup recovery 也通过同一 FIFO 入队。队列不再拥有独立容量，条目数量受当前 admitted queued jobs 约束，不会因反复“创建→取消”累积无限 stale signals。
- 外部 queue-full 合同保持 `429`；新增低基数 counter `coding_agent.job_submission.local_admission_unavailable`，用于识别 File store 的 durable capacity 已允许、但本进程 reservation 暂不可用的配置/状态漂移。该指标不是容量 authority，不能据此重写 durable 事实或自动扩大队列。
- `AgentJobs:MaxAttemptsPerLineage` 表示同一 lineage 的总 attempt 数并包含 root；默认、Production 与 Kubernetes 显式值均为 `10`，合法范围 `1..100`。超限固定为 `409 agent_job_retry_attempt_limit_reached`、`retryable=false`，并记录 `coding_agent.job_retry.attempt_limit_rejections`。策略下调只影响未来 successor；exact replay 和 existing-successor conflict 仍优先。
- 架构仅作对照：[Hangfire SQL write transaction](https://github.com/HangfireIO/Hangfire/blob/main/src/Hangfire.SqlServer/SqlServerWriteOnlyTransaction.cs) 把 job/queue 命令放入同一数据库 write transaction；[Kubernetes client-go workqueue](https://github.com/kubernetes/client-go/blob/master/util/workqueue/queue.go) 在统一同步边界维护 queue/dirty/processing；[Temporal .NET `RetryPolicy`](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Common/RetryPolicy.cs) 与 [Microsoft Durable Task .NET](https://github.com/microsoft/durabletask-dotnet) 提供 durable retry policy 参考。本项目没有宣称与这些系统等价；File store 仍只适合单进程 local 模式，进程 crash 后依赖 startup recovery，正式横向扩展必须使用 SQL durable leases。
- 证据：旧 persisted-before-slot 行为位于 `artifacts/test-results/local-create-admission-old-failure`，修复 green/store/regression 位于 `local-create-admission-green`、`local-create-admission-store-regression`、`local-create-admission-regression`；旧 stale-signal red 位于 `local-queue-signal-old-failure`，removable FIFO green 为 `local-queue-signal-green` 的 `2 passed / 0 failed`。精确回归为 `AgentJobStoreTests 40/40`、`AgentJobsEndpointTests 50/50`。完整本地 Gate：Unit `1735 passed / 4 skipped / 0 failed`、Integration `1124 passed / 388 skipped / 0 failed`、Python `773 ran / 27 skipped / 0 failed`、Release build `0 warnings / 0 errors`；locked restore、format、NuGet direct/transitive vulnerability audit、694-file text hygiene、Replay/cleanup/submission/release validators、actionlint `1.7.12`、ShellCheck `0.11.0` 与 Kubernetes `1.36.0` static render/schema/security/artifact Gate 均通过。Windows 主机没有 Bash，因此没有独立执行 `bash -n`；ShellCheck 只证明五个 required shell scripts 通过其解析/静态检查。真实 SQL Server、Docker、API server admission、live Kubernetes、多副本/failover、RWX 与长期负载仍未执行，所有环境 skip 均不计为生产验收。
- Replay tuple 未变化：`openai-transport/v8`、`semantic-kernel-json/v10`、manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-26 queued cancellation 持久化屏障与 cleanup reaper 串行化

- File/local queued cancellation 的顺序进一步冻结为 `mark terminal + persistence-pending → remove FIFO entry → retain local admission slot → persist terminal snapshot → clear pending → release admission slot`。删除 runnable identity 后不得先释放 slot；否则 replacement 可能在旧取消状态尚未 durable 时越过容量边界。持久化失败会让 replacement 保持 fail closed，下一次 cancellation 会重试同一 terminal snapshot；只有持久化成功后才能清 pending 并释放 slot。Worker 已取得 availability token 的竞态也检查 pending flag，不能替失败的取消提前释放容量。
- 该屏障不伪装成文件系统事务。若终态持久化失败后进程立即崩溃，磁盘上仍可能只有旧 `Queued` snapshot，startup recovery 会按旧 durable state 重新恢复；失败请求没有获得 durable acknowledgement。正式多副本生产仍必须依赖 SQL transaction、durable cancellation intent、lease 与 fencing，而不是 File/local 内存标志。
- 完整 Unit Gate 发现 cleanup reaper 的旧 rename claim 在当前 `F:` 文件系统上并不排他：并发回归得到 `Expected 1 / Actual 2`，两个进程都可能把同一 source rename 到不同 claim path。现在 `developer-session-cleanup/reaper.lease` 以 `FileMode.OpenOrCreate + FileShare.None + WriteThrough` 覆盖整个 local sweep；竞争 loser 返回零结果并记录固定低基数 outcome `reaper-lease-unavailable`。lease path 若是 directory/reparse point 会 fail closed。
- untracked quarantine reconciliation 在准备补 custody record 前重新检查目录仍存在；stale enumeration 不会在目录已被另一流程删除后重新创建记录，并记录 `quarantine-disappeared`。进程退出或崩溃后 OS 关闭 lease handle，后续 sweep 可重新取得 lease并执行既有 stale-claim recovery；保留的 lease 文件本身不代表永久占有。
- `FileShare.None` 是同一 local filesystem 上协作进程的互斥，不是 distributed fencing，也不能抵御不遵守协议的同身份进程。File/local 仍只适合单进程开发、测试和受控恢复；多 Pod、RWX、多副本正式生产必须使用 SQL durable leases，不能把本地 reaper lease描述为与 Hangfire、Kubernetes、Temporal 或 Durable Task 等价。
- 证据：cancellation persistence red/green/regression 位于 `artifacts/test-results/local-cancellation-persistence-old-failure`、`local-cancellation-persistence-green`、`local-cancellation-persistence-regression`；cleanup lease 定向与完整 Gate 位于 `workspace-cleanup-reaper-lease`、`workspace-cleanup-reaper-lease-full-gate`。最新完整本地结果为 Release build `0 warnings / 0 errors`、Unit `1736 passed / 4 skipped / 0 failed`、Integration `1125 passed / 388 skipped / 0 failed`、Python `773 ran / 27 skipped / 0 failed`。Windows 主机没有 Bash，未独立执行 `bash -n`；真实 SQL Server、Docker、API-server admission、live Kubernetes、多副本/failover、RWX 与长期 soak 仍未执行，skip/static Gate 不计为现场生产验收。
- Replay tuple 未变化：`openai-transport/v8`、`semantic-kernel-json/v10`、manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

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


## 2026-08-26 Developer latest-mutation verification Gate

- `DeveloperSession` 以 `WorkspaceMutationGeneration` 跟踪成功且实际产生 edit 的 `applyTextEdits`。每次新 mutation 都递增 generation，并使旧的 `build`、`test`、`getDiff` 与 final-patch receipt freshness 失效；失败、空 edit 或只读动作不能伪造新 generation。
- `finish` 在默认生产策略下必须同时满足：已有实际修改、最后一次 mutation 之后成功执行 `build`、最后一次 mutation 之后成功执行 `test`，并由最终一次成功 `getDiff` 证明当前 canonical patch set 非空。仅仅“曾经修改过”不再等价于最终仍有补丁；修改后完整回滚到 baseline 时不能 finish。
- Durable production tool session 的新 round 使用 `DeveloperFinishVerificationPolicy=bound-command-and-patch-receipts-after-latest-mutation/v4`。build/test 继续要求宿主签发的 `developer-command-verification-receipt/v1`：binding 精确覆盖 durable tool-session identity、workspace incarnation、round/action operation identity，以及 terminal `CommandResult` 的状态、文件、参数、退出码、duration、test counts 和 stdout/stderr SHA-256。模型自行声明 `Success=true`、伪造 v2 command 字段、串用另一 action/round/session/workspace 的 receipt，或签发后修改 command 字段，都不能记录 bound command freshness。
- v4 还要求宿主签发 `developer-final-patch-verification-receipt/v1`。它把 final `getDiff` 绑定到 exact durable tool-session identity、workspace ID/generation、deterministic inspection/getdiff operation 和 canonical patch set；文件顺序不影响 digest，但路径、operation、原/新内容存在性与 SHA-256、unified diff、reason 或 operation identity 的任何漂移都会失配。原始源码与 diff 不写入 receipt，只进入 SHA-256。空补丁可以形成 `ChangeCount=0` 的审计 receipt，但 `getDiff` 返回失败且该 receipt 永远不能授权 v4 finish。
- 没有 durable tool-session identity 的 non-durable session 继续使用 `DeveloperFinishVerificationPolicy=command-receipts-after-latest-mutation/v2`。durable takeover 逐轮从 frozen `PromptPayload` 和 accepted action/observation 重建 exact command/patch expectation。已 prepared 的 v3 marker 继续只要求 bound command receipts；v2、v1 与无 marker round 分别保持历史 command-backed、成功-observation 与 legacy finish 语义，升级不能追溯改变冻结决策合同。旧 observation 缺少 verification 字段时仍保持原 canonical JSON，不追加 `null` 字段。
- `Agent:RequireFreshDeveloperVerificationBeforeFinish` 默认及 base/Production/Kubernetes reviewed config 均为 `true`。Production Worker 注册阶段不允许显式关闭，配置为 `false` 时 fail closed；非生产隔离测试可显式关闭以验证 legacy recovery 合同。
- command/patch receipts 都是宿主确定性 binding，不是模型声明。该 Gate 只证明 Developer tool loop 内被跟踪的命令结果和最终 patch artifact 一致；它不替代 orchestrator 后续 validation、真实 Docker sandbox、mandatory SQL Server、真实 Kubernetes/CSI lifecycle、GHCR 发布/provenance/attestation、长期 load/soak 或人工变更审批，static、fake 和环境 skip 仍不得表述为 live 生产验收。
- Replay tuple 保持冻结：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


## 2026-08-27 Protected evaluation fixture registry publisher

正式 fixture registry 现在有两个严格分离的入口：

- `CodingAgent.Evaluation publish-registry` 从完整 `--fixture-root` 生成 deterministic、attempt-unique、never-overwrite 的 `coding-agent-evaluation-fixture-registry/v1`；它适合本地验证和受控 CI 构建，但本地调用者不是受信 publisher。
- `.github/workflows/publish-evaluation-fixture-registry.yml` 是唯一允许称为受信 publisher 的仓库入口。它只接受 `workflow_dispatch`，并把 attestation/OIDC 权限限制在 protected environment `production-evaluation-registry-publisher` 的 `publish` job。

本地生成示例：

```powershell
dotnet run --project tools/CodingAgent.Evaluation/CodingAgent.Evaluation.csproj -- `
  publish-registry `
  --fixture-root artifacts/benchmark/fixtures `
  --registry-id production-fixtures `
  --registry-version v1 `
  --suite-id production-smoke `
  --suite-version v1 `
  --output artifacts/registry/evaluation-fixture-registry-<commit>-<run>-<attempt>.json `
  --json
```

正式 dispatch 必须提供 source run ID 与 exact `source_run_attempt`、artifact ID、exact `source_artifact_name`、`sha256:<digest>`、default-branch commit SHA、经 reviewer 审核的 `source_workflow_path` 与 exact `source_workflow_sha256`，以及 registry/suite ID 与 immutable version。source artifact 必须来自同仓库、non-fork、成功的 default-branch run。protected job 会从 `source_commit_sha` 通过 GitHub Contents REST raw media type 重新读取 workflow 文件，验证其严格 UTF-8/LF 形态和 SHA-256，并把 artifact name、run attempt、canonical run URL、repository ID/name、artifact retention timestamps 一并写入 `coding-agent-evaluation-fixture-source/v3` receipt。`source_workflow_path` 与 digest 仍是受保护审批输入；reviewer 必须从独立变更单和 exact source revision 核对，不能从待批准 artifact 的自述字段回填，也不能把 workflow digest 描述成 fixture 内容审核证明。

`source-artifact.json` 现使用 `coding-agent-evaluation-fixture-source/v3`，并把 source workflow 的声明式执行依赖作为一等 evidence。对 exact workflow bytes 的 fail-closed 扫描要求每个 external `uses:` 都是 `owner/repository[/action-path]@<40-character-lowercase-commit-SHA>`；expression、mutable tag/branch、local action、`docker://` action、local/remote reusable workflow、quoted/explicit mapping key、可隐藏 `uses` 的 flow mapping，以及 YAML anchor/alias/merge 都被拒绝。Workflow Runs REST 返回的 `referenced_workflows` 必须精确为空数组。`workflowRun.actionDependencies` 使用 `coding-agent-evaluation-fixture-source-workflow-action-dependencies/v1`，其 digest 同时承诺 source workflow digest 与按源代码行排序的 `(line, exact reference, repository, actionPath, commitSha)` 集合；该 receipt 随 source evidence 进入 `coding-agent-evaluation-fixture-registry-publication-predicate/v5`。这只证明声明式 `uses` 闭包符合策略；它不证明 `run:` 中没有 `curl`、包管理器或其他网络下载，reviewer 仍必须审核 exact source commit 的 shell/script 行为。

source provenance 通过后，`actions/download-artifact` 才使用 `skip-decompress: true` 把原始 archive 写入 quarantine；它不再在验证前解压不受信 fixture bytes。受信 Python 提取器要求 quarantine 中只有一个 regular、非 symlink、非 hardlink 文件，独立复核 GitHub metadata 中的 archive size/digest，并拒绝 absolute/`..`/backslash/colon、非 ASCII、重复或大小写碰撞路径、symlink/device/FIFO/socket、encrypted entry、非 stored/deflate 压缩及超出 file/count/total/depth/path 上限的内容。正式 publisher 固定在 `ubuntu-24.04`，调用时必须传 `--require-fd-relative`；生产路径不允许回退到 path-based 提取。destination parent 先收紧为 `0700`，提取器再逐层使用 dirfd、`O_DIRECTORY`/`O_NOFOLLOW`、identity binding、exclusive create 和 handle-relative fsync，把每个目录与文件绑定到已打开的父句柄。

完成写入后，提取器必须执行 exact inventory terminal rescan 与逐文件 SHA-256 **terminal rehash**；失败时只对已验证为 archive inventory 子集的树执行 fd-relative **partial destination cleanup**。发现未知节点、identity replacement、hardlink/special entry 或 cleanup 异常时必须保留现场并 fail closed。Windows path-based fallback 只用于本地 contract/mutation tests，不构成 production evidence。随后 C# publisher 仍独立执行 no-follow、hardlink、native identity、stable reread 和 exact inventory 验证。提取器同时生成严格 `coding-agent-evaluation-fixture-extraction/v4` 的 `source-extraction.json`；prepare 必须把它复制进 final publication，复核其中 `sourceReceiptSha256` 与 `source-artifact.json` 的 exact digest、artifact identity、`fdRelative=true`、`fdRelativeWasRequired=true`、terminal rehash checks，以及由完整 canonical `(path, length, SHA-256)` 文件集合计算的 `fixtureDigest`；该 `fixtureDigest` 必须与 registry 的 commitment exact 相等，再把 receipt digest 纳入 `coding-agent-evaluation-fixture-registry-publication-predicate/v5` 后再签名。

工作流只有在 publisher bundle manifest、source REST metadata、完整 fixture root、`publish-registry`、publication predicate、Sigstore bundle结构和 `gh attestation verify` 全部通过后才上传最终 artifact。任何 nonzero 都阻断后续 attestation/upload；若 fixture 漂移发生在 registry 已落盘之后，该文件必须隔离并由新 attempt 重跑。最终 publication 明确不包含 fixture bytes。

这项能力建立 publisher provenance，不等于 benchmark quality acceptance，也不等于 WORM/object lock。正式质量门禁仍需真实 provider/model、完整 Job set、只读 fixture mount、批准 baseline、固定 runner/image/config、不可变 evidence backend，以及真实 GitHub protected environment/Linux run。当前 workflow、validator 和本地测试通过都不能单独表述为 production accepted。

## 2026-08-27 GitHub Actions 确定性安全门禁

- `tools/ci/lint_github_actions.sh` 现在组合 checksum-pinned `actionlint 1.7.12` 与 `zizmor 1.29.0`。Linux/Windows x86_64 资产分别固定独立 SHA-256；下载只允许 HTTPS/TLS 1.2+，校验通过后才解压执行。
- `zizmor` 固定使用 `--offline --no-config --no-ignores --collect workflows --strict-collection --persona auditor --min-severity low --min-confidence high`。因此 runner token、网络状态、仓库内 ignore/config 或环境变量不能把 blocking policy 静默改弱；所有 workflow 都来自前置完成的 regular/non-symlink、LF-only、确定性排序枚举。
- protected fixture publisher 的顶层最小权限基线不再写成 flow-style `permissions: {}`，而是 canonical block mapping `permissions:\n  contents: none`。原因不是权限放宽，而是 source workflow dependency scanner 故意拒绝可隐藏 `uses:` 的 flow mapping；新增 `test_protected_publisher_workflow_satisfies_action_dependency_policy` 会直接扫描仓库中的真实 workflow bytes，并固定当前 10 条 commit-pinned external action references，防止“mutation fixture 全绿但实际受保护 workflow 无法生成 source receipt”的自不一致。
- 2026-09-01 本地实际结果：actionlint 对 6 个 workflow 通过；zizmor 对同一 exact 6-file 集合没有 low-or-higher/high-confidence finding（仅保留 38 个不在 blocking persona/置信度范围内的内建 ignored 项）；checksum-pinned ShellCheck 仍通过。GitHub context 表达式进入 shell 数据路径时先绑定到 step `env:`，`run:` 只读取 quoted shell variables；所有显式 job permission 都带可审计 rationale。该静态 Gate 不阻断 informational 或 low-confidence finding，也不分析 `run:` 中任意 shell 的完整业务语义，更不证明 protected environment、OIDC、GHCR、Linux/Docker、Azure、Kubernetes、SQL、多节点或 soak 已现场验收。

Replay tuple 保持不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-27 GitHub attestation verifier toolchain hardening

The repository no longer trusts the GitHub-hosted runner's ambient `gh` executable for release or protected-publication verification. Six workflows now install GitHub CLI `2.97.0` from the reviewed Linux amd64 release archive with SHA-256 `a2c9b8497e1f85b1ad0dfcb78b5a622e098801b8e461e459e88e1ee12f018112`, while independently pinning the extracted executable SHA-256 `141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409`. The canonical installer requires HTTPS for the initial request and redirects, TLS 1.2 or newer, verifies the archive before extraction, verifies the extracted binary before installation, and verifies `/usr/local/bin/gh` again after installation. It then requires exact metadata `0:0:755:regular file` and exact version `2.97.0`. `/usr/local/bin` is still written once to `GITHUB_PATH` for defensive interoperability, but all nine attestation verifier invocations execute `/usr/local/bin/gh` directly and do not depend on PATH resolution.

`tools/ci/validate_github_attestation_cli_contract.py` treats every six-space YAML list item as a step boundary, including unnamed or skipped steps, so installer fragments cannot be hidden in a neighboring step. The installer must be immediately adjacent to its reviewed verifier step; both named and unnamed interposed steps fail closed. At verifier entry, the workflow rechecks the installed binary digest, metadata, and exact version before any attestation command. The six reviewed verifier steps are bound by exact step name and SHA-256; changing function calls, arguments, control flow, exit-status propagation, environment, or step bytes requires an explicit contract review.

The contract also pins the complete bytes of all six verifier jobs, not only their verifier steps. Each job must run on `ubuntu-24.04`; job-level `continue-on-error`, `strategy`, `container`, and `services` are forbidden, while `if`, `needs`, `env`, `permissions`, `environment`, step order, and all other job-envelope bytes are covered by the full-job digest. Python mutation tests exercise binary/checkpoint drift, named and unnamed interposition, self-hosted runners, dynamic or false job conditions, and envelope changes. The C# workflow contract independently recomputes both verifier-step and full-job SHA-256 values.

The Actions lint entrypoint also probes `python3` and `python` by actually executing a Python-major-version check. This avoids selecting the non-executable WindowsApps `python3` alias merely because it appears in command lookup.

References: [GitHub CLI](https://github.com/cli/cli), [GitHub CLI 2.97.0](https://github.com/cli/cli/releases/tag/v2.97.0), [GitHub artifact attestations](https://docs.github.com/en/actions/security-for-github-actions/using-artifact-attestations), and [GitHub Actions security hardening](https://docs.github.com/en/actions/security-for-github-actions/security-guides/security-hardening-for-github-actions).

This is a repository/local contract. It does not prove live GitHub runner download behavior, protected-environment policy, OIDC issuance, Fulcio/Rekor availability, attestation publication, GHCR custody, or downstream Azure/Kubernetes/SQL/multi-node/soak acceptance. Status remains: `repository/local contract passed; live production acceptance pending`.

Replay tuple remains frozen: Transport `openai-transport/v8`, Handler `semantic-kernel-json/v10`, SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.

## Durable LLM token ledger 独立对账工具（2026-08-27）

`tools/CodingAgent.LlmTokenLedgerAudit` 是生产运维边界之外的只读 reconciliation CLI。当前 evidence schema `coding-agent-llm-token-ledger-audit/v2` 与 dataset schema `coding-agent-llm-token-ledger-dataset/v2` 在同一 SQL `SNAPSHOT` transaction 中有界读取四张 authority 表：`agent.AgentRunAttempts`、`agent.AgentLlmOperations`、`agent.AgentLlmDispatchAttempts` 与 `agent.AgentLlmTokenReservationRecoveries`。它验证 run/operation/dispatch authorization 数量、dispatch sequence、winner、token-accounting version、Held reservation、Settled usage、Released reservation、run reserved/consumed 聚合、Released 与 immutable recovery evidence 的一一对应、recovery reservation chain、orphan/duplicate row 与 quiescent 条件；它不会读取或输出 prompt、response、model、route 或 endpoint，也不会释放 Held reservation、补写 usage 或修改 ledger。

```powershell
dotnet run --project tools/CodingAgent.LlmTokenLedgerAudit -- `
  --mode online `
  --connection-string-env ConnectionStrings__CodingAgent `
  --timeout-seconds 60 `
  --max-rows 100000 `
  --evidence artifacts/llm-token-ledger-audit.json `
  --json
```

- `online`：允许 Running attempt 与 Held reservation 存在，把 Held 报告为 exposure；已经通过受审批恢复变成 Released 的 reservation 不再计入 Held exposure，也不计入 run reserved aggregate，但必须具有唯一且完全匹配的 recovery evidence。
- `quiescent`：只用于 submission 已冻结、旧 Worker 已 drain/fence 的 pre-unfreeze、迁移和灾备恢复门禁；任何 Running attempt 或 Held reservation 都 fail closed。符合 `/v2` 不变量的 Released reservation 可以存在，但缺失、重复、孤立或不匹配的 recovery evidence 仍会阻断。
- 数据库必须由 DBA 预先启用 `ALLOW_SNAPSHOT_ISOLATION ON`。工具不会自动更改数据库选项，也不会降级到 `READ COMMITTED`、RCSI 或多次不一致读取。
- 使用独立 user/login，并只加入 `coding_agent_llm_token_ledger_auditor`；该角色只对上述四张 authority 表取得精确 `SELECT`。应用 runtime、恢复 operator、migration/restore writer 与 auditor 不得复用 principal 或 secret。`ApplicationIntent=ReadOnly` 只是路由提示，不是权限边界；login/server role、database user/role、ownership、`EXECUTE` 与 impersonation 必须同时审计；database-user impersonation 枚举必须覆盖 certificate-mapped `C` 与 asymmetric-key-mapped `K` principal。SQL Server/Managed Instance 的 `EngineEdition` `1/2/3/4/8` 会额外枚举可见 LOGIN securable（包括 certificate-mapped `C` 与 asymmetric-key-mapped `K` login）并阻断 specific `IMPERSONATE ON LOGIN`，只输出固定分类 `server:IMPERSONATE LOGIN` 而不泄露目标 login；Azure SQL Database `EngineEdition=5` 不执行 SERVER/LOGIN securable query，只执行 database-scope contract；logical server login、`loginmanager`、Microsoft Entra/external administrator 与 IAM 必须由部署审计独立复核。未知 edition 以 source exit `4` fail closed，不能猜测兼容。
- 权限面在 ledger 读取前后各采样一次并要求完全相同，但一次完全发生在两次采样之间的瞬时 grant/revoke 仍可能不可观察。生产 release/incident evidence 必须同时保留 SQL Audit（或等价数据库审计）与 IAM/change-control 记录；工具自检不能替代外部身份时间线。
- evidence 是 bounded canonical JSON，在目标同目录写临时文件、flush-to-disk 后原子移动；目标父目录必须已存在，目标文件必须不存在，工具永不覆盖历史证据。dataset、database identity 与 issue entity identity 都使用 SHA-256 绑定或脱敏。
- exit code：`0` 通过，`2` 参数错误，`3` ledger reconciliation 失败，`4` source/snapshot 失败，`5` 行数上限，`6` evidence 发布失败，`7` SQL identity 不是只读权限面。

Event Archive v1 不包含 token ledger。完整 SQL backup/restore 后必须在解除 admission freeze 前运行 `quiescent` 对账，并另行与 provider 的可认证账单/receipt 对账。仓库和本地合同通过不代表真实 SQL Server/Azure SQL、Availability Group read routing、多副本 failover、provider usage、backup/restore 或长期负载已经验收；当前结论保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## Durable LLM token reservation 离线审批恢复（2026-08-27）

`tools/CodingAgent.LlmTokenReservationRecovery` 是唯一允许把符合条件的 `Held -> Released` reservation 写入 SQL 的运维边界。它默认 dry-run，不读取连接字符串、不访问数据库、不发布 evidence；`--apply` 只能由受信的 protected workflow publisher 执行，本地 publisher 永远不受信。恢复仅接受以下两个精确、可证明发生在 provider dispatch 之前的 failure pair，其他 unknown outcome、missing/invalid usage、provider/network uncertainty 或 legacy Held 一律保持 Held/ManualRecovery：

```text
local_request_buffer_admission / request_buffer_unavailable
local_request_body_limit       / request_body_too_large
```

运行时、恢复 operator 与 auditor 必须使用三个独立身份。runtime 被拒绝执行 `agent.ReleaseAgentLlmPreDispatchTokenReservation`，也不能访问 recovery evidence 表；operator 只拥有该 reviewed procedure 的 `EXECUTE`，对 RunAttempt、operation、dispatch 与 recovery 表没有 direct `SELECT`/DML；auditor 只读四张 authority 表且不得执行 procedure。procedure 在 `SERIALIZABLE` transaction 中同时锁定和复验 run、operation、dispatch、reservation aggregate、fencing token、hash、failure pair 与 approval window，并原子完成 run reserved counter 减法、dispatch `Held -> Released` 和 immutable recovery evidence insert。legacy Held 不自动迁移，也不允许批量退款。

approval 与 protected publisher attestation 必须是 canonical UTF-8 JSON（无 BOM、额外空白或尾随换行）。Windows/Linux 上的读取使用 no-follow regular-file handle，拒绝 leaf/parent symlink、junction/reparse point 与 device；同一 handle 双快照、基于 handle 的 identity/length/mtime/ctime 以及第二确认 handle 共同阻断路径替换和读取中 mutation。apply 在数据库调用前绑定 evidence 父目录 identity，创建 `CreateNew` 同目录临时文件后、原子 no-overwrite move 前后持续复验；临时文件 durable flush 后才发布，最终文件还要匹配原临时文件 identity 与预期 bytes。非 Windows/Linux 平台 fail closed。

同一 `RecoveryId` 与完全相同 envelope 的 replay 返回既有 `AppliedAt`，即使 approval 之后已过期也不会重做 mutation；新的 apply 则在取得数据库锁后重新检查 expiry，锁等待期间过期会以 SQL `51360` 拒绝。SQL `51356..51360` 是 policy failure（CLI exit `5`），`51361..51368` 是 ledger/envelope conflict（exit `4`），其他 SQL/cancellation unknown outcome 是 database failure（exit `6`）。如果 SQL 已提交但 evidence 发布失败，CLI exit `7`，必须保全数据库事实并人工对账；不得盲目重做数据库 mutation。

真实生产签署前仍必须完成 procedure 真实编译、operator direct-table DENY + procedure EXECUTE、trigger caller identity、auditor 四表 SELECT-only、same/different `RecoveryId` 并发、evidence insert rollback、锁等待期间 approval expiry、deadlock/retry、完整 backup/restore 与 provider-side reconciliation。当前状态仍是 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-27 HTTP correlation ID 信任边界

- `X-Correlation-ID` 只接受 exactly one 非零 UUID，输入格式限 `N`（32 字符）或 `D`（36 字符），响应统一为小写 32 位 `N`。缺失、空、非法、超长、逗号合并或多值输入都会生成新的 UUID；原始值不回显、不进入日志 scope，也不进入 metric tag。
- canonical correlation ID 通过 request-local helper 统一写入响应 header、认证/限流/Controller/exception ProblemDetails 和 health JSON。ASP.NET Core `HttpContext.TraceIdentifier` 保持服务器拥有且不会被客户端 header 覆盖；correlation ID 不能用于认证、幂等、租约、计费或 durable authority。
- 新增 `coding_agent.http.correlation_id.resolutions{outcome=accepted|generated_missing|generated_invalid|generated_multiple}`。标签集合是封闭低基数合同，不含 correlation/trace/request/credential/header/payload 值。Ingress 必须转发一个合法值，或先删除再生成一个值，不能把多个 hop 逗号拼接。
- 本地测试覆盖缺失、`N`/`D` 规范化、`Guid.Empty`、非法/超长/多值、原值不进日志、服务器 trace 不变、ProblemDetails/health/header 一致性和低基数指标。真实 LB/Ingress/WAF/service mesh、日志后端与 OTLP backend 仍需现场验收；状态是 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


## 2026-08-27 生产控制台凭据与 authenticated fetch-SSE

- 浏览器控制台只接受手工输入的 Bearer API Key；Key 只保存在当前页面的 JavaScript 内存中，验证请求发出后输入框立即清空。页面刷新、关闭或主动清除后必须重新认证，凭据不得进入 `localStorage`、`sessionStorage`、URL、Job、Conversation、日志或结果对象。
- `sessionStorage` 只保存当前 tab 的非敏感 Conversation ID 与 Job ID，用于刷新后定位后台工作；完整结果不持久化到浏览器。恢复出的 ID 仍是不可信输入，后端认证、租约、授权和 durable authority 不依赖浏览器状态。
- 所有控制面请求统一经过 same-origin `apiFetch()` 并设置 `Authorization: Bearer ...`、`credentials: same-origin` 与 `cache: no-store`。Job 实时事件不使用不能附加认证 header 的原生 `EventSource`，而是使用 authenticated `fetch()`、`ReadableStream` 与 `TextDecoder` 解析 `text/event-stream`。
- 每个响应绑定请求发起时的 credential generation；旧请求迟到的 `401` 不能清除后来输入的新 Key。当前凭据失效或主动清除时只中止浏览器 SSE，绝不取消后台 Job；新 Key 验证成功后从最后确认的正整数事件序号继续读取。
- 每轮 authenticated fetch 在响应头到达前启用 15 秒 connect watchdog；收到响应头后切换为 30 秒 byte-level inactivity watchdog。每个非空 byte chunk（包括 SSE heartbeat/comment）都会重新计时；超时只中止当前浏览器 transport，并按最后确认的 cursor 与既有退避重新连接，不取消后台 Job。
- 每次重连等待都由 generation-bound、可取消的单活动 timer 管理。`Retry-After: 3600` 加最大 30 秒正向 jitter 形成的最长 60.5 分钟等待，在凭据清除/轮换、Job 终态、任务切换或显式停止旧 generation 时会立即解除，旧 callback 不能启动新连接；这只停止浏览器等待，不取消后台 Job。没有发生这些生命周期事件时，客户端仍完整遵守服务端 `Retry-After` floor，绝不提前重连。
- SSE 客户端只接受 media type exactly 为 `text/event-stream`（允许参数），拒绝前缀伪装与组合值；UTF-8 使用 fatal decode。增量 parser 兼容 CRLF/LF/CR，并保留网络 chunk 末尾的单独 `\n`，避免 split CRLF 被误判为空行；EOF 时未以空行完成的残余 frame 一律丢弃。单事件和残留 buffer 上限均为 1 MiB。带合法事件 ID 的损坏 JSON 会推进 cursor 并跳过；没有合法 ID 的损坏事件以及 MIME、UTF-8、framing、buffer 等协议错误会 fail closed，并暂停自动重连。
- 终态读取的瞬时网络或服务错误不会把后台 Job 误报为失败，而会保留运行状态并继续重试；`401` 会暂停读取并要求重新认证。取消请求若因 `401` 失败，UI 必须明确说明后台 Job 未取消。
- 自动重连只对白名单状态 `408/425/429/500/502/503/504` 和网络失败开放；`retryable:false` 可以进一步收紧为暂停，`retryable:true` 不能扩展永久状态。`401` 进入重新认证，`404/410` 判定 Job 不存在，其余 HTTP 状态、非法 `retryable` 类型和本地协议错误都暂停，并显示“不可重试错误已暂停”；暂停浏览器 transport 不取消 durable Job。
- 本地指数退避只在至少处理一个完整、非空 SSE frame 后重置到 500 ms；HTTP `200` 后零完整 frame 即 EOF 会继续按 `500ms -> 1s -> 2s -> 4s -> 8s -> 10s` 增长，避免快速空响应形成重连风暴。服务端 `Retry-After` 仍是不可提前的 floor。
- Ingress/CDN/WAF/service mesh/企业代理必须允许 `Authorization` header，保持 SSE 流式传输、事件顺序与连接中断语义，禁用响应 buffering/compression transformation，并保留 `Cache-Control: no-store` 与 `X-Accel-Buffering: no` 等应用约束。15/30 秒 watchdog 是浏览器侧故障探测上限，不是服务端 Job deadline；后台 tab 的 timer throttling 可能延后触发。真实企业 IdP、API Key 生命周期与轮换、完整外部代理链、浏览器前后台兼容性、代理半开连接、多副本恢复和长连接容量仍需现场验收。

第 143 轮串行门禁真实结果：Node browser SSE contract `20 passed / 0 failed`；SSE/browser 定向 Integration `17 passed / 0 failed / 0 skipped`；Release build `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped / 0 failed`；Integration `1282 passed / 403 skipped / 0 failed`；Python `1218 ran / 30 skipped / 0 failed`；repository text hygiene `810 files`；NuGet direct/transitive vulnerability audit 无发现。独立 Kubernetes 本地 artifact attempt 为 `sse-failure-classification-20260827-dd78a7217f7349f6aab43b38212025ca`，`state=passed`、`files=7`、Kubernetes `1.36.0`；它不证明真实 Kubernetes API、Ingress/LB、多节点、云身份或长期 soak。NuGet 证据为 `artifacts/sse-failure-classification-nuget-vulnerability-audit.json`。

本地静态合同、真实 Kestrel/Chromium smoke 与定向集成测试只证明仓库内实现。当前结论保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-27 SSE canonical 双来源游标与冲突 fail-closed

`GET /api/jobs/{jobId}/events` 的恢复游标现在把原始 HTTP 输入而不是宽松 model binding 作为唯一 authority：服务端直接读取 `after` query 与 `Last-Event-ID` header 的完整多值集合，避免前导零、正号或重复值先被 typed `long?` 规范化，也不允许 query 静默覆盖 header。

- 每个出现的来源必须 **exactly one value**；canonical 值只能是 `0`，或以 `1..9` 开头、其余全部为 ASCII `0..9` 的十进制字符串，最长 19 字符且必须落在 `Int64` 非负范围内。
- 空值、空白、前导零、`+1`、负数、非 ASCII 数字、溢出、重复 query/header 都返回 canonical `400 Invalid event cursor`。错误响应只说明来源合同，不回显 hostile 原值。
- 两个来源都缺失时从序号 `0` 开始；只出现一个合法来源时使用它；两者都出现且数值相同才接受，冲突时返回 `400`。所有拒绝都发生在任何 Job snapshot 或 event page storage read 之前。
- 浏览器仍可用 `after=<last-confirmed-sequence>` 恢复；标准 SSE 客户端可发送 `Last-Event-ID`。入口代理不得拼接、重复或自行规范化这两个值，也不得在 access log、WAF event 或 telemetry label 中保存异常原值。

第 144 轮串行门禁真实结果：Release build `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped / 0 failed`；Integration `1299 passed / 403 skipped / 0 failed`；Python `1218 ran / 30 skipped / 0 failed`；NuGet direct/transitive vulnerability audit 无发现；Replay、cleanup rollback、submission admission、release pushed-digest、protected Azure verifier、GitHub attestation CLI 与 immutable Ubuntu snapshot validators 通过；`actionlint 1.7.12`、`zizmor 1.29.0`、`ShellCheck 0.11.0` 通过。Windows Kubernetes schema/render/security artifact attempt 为 `sse-cursor-resolution-20260827-fb9b67817689460da566f6358e7e57e5`，`state=passed`、`files=7`、Kubernetes `1.36.0`；该证据只证明本地静态合同，不证明真实 API server、Ingress/LB、多副本、SQL、云身份或长期 soak。

证据：`artifacts/sse-cursor-resolution-nuget-vulnerability-audit.json`、`artifacts/sse-cursor-resolution-release-build.log`、`artifacts/sse-cursor-resolution-unit-tests.log`、`artifacts/sse-cursor-resolution-integration-tests.log`、`artifacts/sse-cursor-resolution-python-tests.log`、`artifacts/sse-cursor-resolution-production-validators.log`、`artifacts/sse-cursor-resolution-github-actions-lint.log`、`artifacts/sse-cursor-resolution-shellcheck.log` 与 `artifacts/sse-cursor-resolution-kubernetes-manifest-gate.log`。

成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-28 SSE cursor 低基数观测与真实 Kestrel 多值合同

`GET /api/jobs/{jobId}/events` 的 canonical 双来源 authority 现已增加 payload-free 运行观测。新 counter `coding_agent.job_events.cursor.resolutions{outcome}` 只允许七个固定 outcome：`missing`、`after`、`last_event_id`、`matching_both`、`invalid_after`、`invalid_last_event_id`、`conflict`。未知或动态 outcome 不写入 metric；每条 measurement 只有一个 `outcome` tag，禁止加入 cursor、Job ID、header/query 原值、Authorization 或事件正文。telemetry listener/exporter 抛异常会被隔离，不能改变 cursor authority、storage read 或 HTTP 响应。

本轮不再只依赖直接调用 Controller 的模拟请求：真实 loopback Kestrel HTTP/1.1 测试发送重复 `?after=1&after=1`、两个独立 `Last-Event-ID` header 行、相同双来源和冲突双来源。重复/冲突请求均在任何 Job snapshot 或 event page read 前返回 `400`；相同 `after=3` 与 `Last-Event-ID: 3` 返回 `200 text/event-stream`，只推送 event IDs `4,5`。即使 metric observer 在记录 `matching_both` 时抛异常，流式响应、durable reads 和事件顺序仍保持不变。

第 145 轮串行门禁真实结果：定向 SSE Integration `33 passed / 0 failed / 0 skipped`；Release build `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped / 0 failed`；Integration `1304 passed / 403 skipped / 0 failed`；Python `1218 ran / 30 skipped / 0 failed`；repository text hygiene `811 files`；NuGet direct/transitive vulnerability audit 无发现；Replay、cleanup rollback、submission admission、release pushed-digest、protected Azure verifier、GitHub attestation CLI 与 immutable Ubuntu snapshot validators 通过；`actionlint 1.7.12`、`zizmor 1.29.0`、`ShellCheck 0.11.0` 通过。Windows Kubernetes schema/render/security artifact attempt 为 `sse-cursor-telemetry-20260828-f365b0e5ab1847239a39005f055b83d1`，`state=passed`、`files=7`、Kubernetes `1.36.0`；它只证明 Windows 本地 schema/render/security 合同，不证明真实 Kubernetes API、Ingress/LB、多副本、SQL、云身份或长期 soak。

证据：`artifacts/sse-cursor-telemetry-nuget-vulnerability-audit.json`、`artifacts/sse-cursor-telemetry-release-build.log`、`artifacts/sse-cursor-telemetry-unit-tests.log`、`artifacts/sse-cursor-telemetry-integration-tests.log`、`artifacts/sse-cursor-telemetry-python-tests.log`、`artifacts/sse-cursor-telemetry-production-validators.log`、`artifacts/sse-cursor-telemetry-github-actions-lint.log`、`artifacts/sse-cursor-telemetry-shellcheck.log` 与 `artifacts/sse-cursor-telemetry-kubernetes-manifest-gate.log`。

成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-28 SSE 响应不可缓存、不可变换与禁缓冲合同

`GET /api/jobs/{jobId}/events` 的成功 SSE 响应现在显式写入 `Cache-Control: no-store, no-cache, no-transform`、`Content-Encoding: identity`、单值 `X-Accel-Buffering: no` 与单值 `Vary: Last-Event-ID`。`no-transform` 防止中间层改变 event-stream framing；`identity` 明确表达应用侧不接受内容编码；`Vary` 防止带不同恢复 cursor 的请求共享缓存表示。全局 API security middleware 与 readiness endpoint 同步保留 `no-transform`，不会再覆盖 Controller 已声明的 directive。

SSE action 还要求 host 暴露 `IHttpResponseBodyFeature` 并调用 `DisableBuffering()`；feature 缺失时 fail closed，而不是在未知 host buffering 语义下继续伪装成可流式响应。应用不设置 HTTP/1.1 专属的 `Connection` header，以免破坏 HTTP/2；也不把终态短流可能由 Kestrel 生成 `Content-Length` 判为错误。直接 feature-wrapper 测试证明 `DisableBuffering()` 被调用，真实 loopback Kestrel HTTP/1.1 测试证明成功响应 header、cursor 后续 event IDs、store read 次数和 telemetry-failure isolation，但这些测试不能证明真实 Ingress/LB/CDN、HTTP/2 或平台 compression/buffering 行为。

本轮参考 Model Context Protocol C# SDK 固定 commit [`609499b2988e3f4a4c732552290bc9241fb90db9`](https://github.com/modelcontextprotocol/csharp-sdk/blob/609499b2988e3f4a4c732552290bc9241fb90db9/src/ModelContextProtocol.AspNetCore/StreamableHttpHandler.cs#L647-L655) 的 ASP.NET Core streamable HTTP response hardening：`text/event-stream`、禁止 cache、`Content-Encoding: identity`、`X-Accel-Buffering: no` 与 `DisableBuffering()`。本项目额外保留 durable cursor authority、`Vary: Last-Event-ID`、shutdown 前可返回 retryable `503` 的既有语义以及 telemetry 故障隔离。

第 146 轮串行门禁真实结果：定向 SSE/readiness Integration `59 passed / 0 failed / 0 skipped`；Release build `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped / 0 failed`；Integration `1305 passed / 403 skipped / 0 failed`；Python `1218 ran / 30 skipped / 0 failed`；repository text hygiene `811 files`；NuGet direct/transitive vulnerability audit 无发现；Replay、cleanup rollback、submission admission、release pushed-digest、protected Azure verifier、GitHub attestation CLI 与 immutable Ubuntu snapshot validators 通过；`actionlint 1.7.12`、`zizmor 1.29.0`、`ShellCheck 0.11.0` 通过。Windows Kubernetes schema/render/security artifact attempt 为 `sse-response-hardening-20260828-db9762e25f424e46840fe1f898ad7eb7`，`state=passed`、`files=7`、Kubernetes `1.36.0`；它只证明 Windows 本地静态合同，不证明目标 Kubernetes API、Ingress/LB、compression/buffering、HTTP/2、多副本、SQL、OTLP、云身份或长期 soak。

证据：`artifacts/sse-response-hardening-targeted-tests.log`、`artifacts/sse-response-hardening-repository-hygiene.log`、`artifacts/sse-response-hardening-restore.log`、`artifacts/sse-response-hardening-format.log`、`artifacts/sse-response-hardening-nuget-vulnerability-audit.json`、`artifacts/sse-response-hardening-release-build.log`、`artifacts/sse-response-hardening-unit-tests.log`、`artifacts/sse-response-hardening-integration-tests.log`、`artifacts/sse-response-hardening-python-tests.log`、`artifacts/sse-response-hardening-production-validators.log`、`artifacts/sse-response-hardening-github-actions-lint.log`、`artifacts/sse-response-hardening-shellcheck.log` 与 `artifacts/sse-response-hardening-kubernetes-manifest-gate.log`。

成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-28 真实 Kestrel HTTP/2 与单连接 SSE 容量合同

`AgentJobEventCursorHttpTests` 现在通过真实 loopback Kestrel、`HttpProtocols.Http2`、`HttpVersion.Version20` 与 `RequestVersionExact` 覆盖 h2c，而不是依赖内存 `TestServer` 的协议投影。重复 `Last-Event-ID` 在任何 Job/event store read 前返回 `400`；相同 query/header cursor 返回严格 HTTP/2 SSE，并保留 `Cache-Control: no-store, no-cache, no-transform`、`Content-Encoding: identity`、`X-Accel-Buffering: no` 与 `Vary: Last-Event-ID`。HTTP/2 响应不得带应用注入的 `Connection` 或 `Transfer-Encoding`，telemetry observer 抛异常也不能改变协议、storage read 或 event IDs。

新增并发合同把 `MaxConcurrentEventStreams=1` 放到同一条真实 Kestrel HTTP/2 连接上验证。测试专用 `IStartupFilter` 直接记录 `HttpContext.Connection.Id`：第一条 SSE 持有 permit 后，第二个不同 API Key 在同一 connection 上被 replica-wide stream budget 以 `429` 和 `Retry-After: 1` 拒绝；释放第一条响应后，第三条流在同一 connection 上重新获准。该合同证明预算按 replica 共享而不是按 credential 或 HTTP/2 connection 隔离，但不表示多个 Pod 共享一个 cluster-wide semaphore；目标容量仍应按 replica 数、终止宽限、连接迁移和 reconnect storm 单独验收。

真实 Kestrel 测试还固定了 .NET 测试夹具陷阱：为 `CreateClient(WebApplicationFactoryClientOptions)` 新建 options 时，默认 `BaseAddress` 是 `http://localhost`，会覆盖动态端口；参数less `CreateClient()` 使用 factory 在 server start 后提取的真实监听地址。本轮参考 ASP.NET Core `v10.0.10` 固定 commit [`2adedfc51f57ce4f0e98616fa0eb1e65283dd6af`](https://github.com/dotnet/aspnetcore/blob/2adedfc51f57ce4f0e98616fa0eb1e65283dd6af/src/Mvc/Mvc.Testing/src/WebApplicationFactory.cs#L331-L338) 的 server-address 提取，以及 [`CreateClient`](https://github.com/dotnet/aspnetcore/blob/2adedfc51f57ce4f0e98616fa0eb1e65283dd6af/src/Mvc/Mvc.Testing/src/WebApplicationFactory.cs#L637-L648) 与 [`ConfigureClient`](https://github.com/dotnet/aspnetcore/blob/2adedfc51f57ce4f0e98616fa0eb1e65283dd6af/src/Mvc/Mvc.Testing/src/WebApplicationFactory.cs#L729-L741) 行为；测试没有把错误的 `localhost:80` fallback 当成应用故障。

第 147 轮串行门禁真实结果：扩大定向 Integration `62 passed / 0 failed / 0 skipped`，单 connection-ID 合同 `1 passed / 0 failed / 0 skipped`；Release build `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped / 0 failed`；Integration `1308 passed / 403 skipped / 0 failed`；Python `1218 ran / 30 skipped / 0 failed`；repository text hygiene `811 files`；NuGet direct/transitive vulnerability audit 无发现；Replay、cleanup rollback、submission admission、release pushed-digest、protected Azure verifier、GitHub attestation CLI 与 immutable Ubuntu snapshot validators 通过；`actionlint 1.7.12`、`zizmor 1.29.0`、`ShellCheck 0.11.0` 通过。Windows Kubernetes schema/render/security artifact attempt 为 `sse-http2-contract-20260828-249baa24fbfb424c81fb1c4684367e7a`，`state=passed`、`files=7`、Kubernetes `1.36.0`。

这些测试使用本地明文 h2c，不证明生产 TLS/ALPN、Ingress/LB/CDN/WAF、service mesh、HTTP/3、跨 replica reconnect、真实 SQL event archive、真实 OTLP pipeline、云身份或长期 soak。成熟度保持 `repository/local contract passed; live production acceptance pending`。

证据：`artifacts/sse-http2-cursor-targeted-tests.log`、`artifacts/sse-http2-concurrency-targeted-tests.log`、`artifacts/sse-http2-expanded-targeted-tests.log`、`artifacts/sse-http2-single-connection-targeted-tests.log`、`artifacts/sse-http2-contract-repository-hygiene.log`、`artifacts/sse-http2-contract-restore.log`、`artifacts/sse-http2-contract-format.log`、`artifacts/sse-http2-contract-nuget-vulnerability-audit.json`、`artifacts/sse-http2-contract-release-build.log`、`artifacts/sse-http2-contract-unit-tests.log`、`artifacts/sse-http2-contract-integration-tests.log`、`artifacts/sse-http2-contract-python-tests.log`、`artifacts/sse-http2-contract-production-validators.log`、`artifacts/sse-http2-contract-github-actions-lint-clean.log`、`artifacts/sse-http2-contract-shellcheck.log` 与 `artifacts/sse-http2-contract-kubernetes-manifest-gate.log`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-28 OTLP exporter 故障隔离与关闭刷新预算

OpenTelemetry .NET `1.17.0` 的 batch processor 使用有界队列；队列满时新 telemetry 会被丢弃而不会对 Agent 业务路径施加反压。`AgentOpenTelemetrySelfDiagnostics` 只桥接固定白名单中的 `OpenTelemetry-Sdk` 与 OTLP exporter EventSource 事件，并用低基数 `coding_agent.opentelemetry.self_diagnostics.events{source,event_id,kind,severity}` 与 `coding_agent.opentelemetry.items_dropped{source,event_id,kind,severity}` 记录应用侧故障信号。日志按 `OpenTelemetry:SelfDiagnosticsLogIntervalSeconds=60` 限频且不转发原始 EventSource payload；这些信号可能自身无法导出，因此必须同时依赖进程日志、Collector 自监控和 backend 告警，不能把应用 counter 当成完整丢数账本。

`AgentTelemetryShutdownService` 在业务 hosted services 停止后、provider dispose 前依次对 traces 与 metrics 执行共享 deadline 的 `ForceFlush`。`OpenTelemetry:ShutdownFlushTimeoutMilliseconds=65000` 是两个 signal 共用的总预算，不是每个 signal 各 65 秒；失败、超时、取消或 exporter 异常只产生脱敏 warning，不能阻塞 host 退出。Production 校验要求该预算至少为 `2 × OpenTelemetry:Otlp:ExportTimeoutMilliseconds + 5000`。Kubernetes Worker 的关闭不等式为 `240 > 120 + 30 + 65`：240 秒 Pod grace 覆盖 120 秒 Job shutdown、30 秒单次 OTLP export 和 65 秒共享 final flush；API 的 `preStop sleep 15` 消耗 120 秒 grace 后仍满足 `120 - 15 > 65`。这些是不重叠预算的静态下界，不是可靠投递证明。

final flush 是 best-effort drain，不提供 durable queue、可靠投递或 exactly-once 语义。queue-overflow/self-diagnostic 单元测试、loopback OTLP wire 测试与不可达 Collector readiness 隔离测试只证明进程内故障隔离和配置合同；它们不证明 Collector/backend 生产验收。正式上线仍必须在目标环境验证 Collector 容量与 backpressure、memory/file queue 与 retry/storage 行为、backend ingest/query、Collector/Pod 重启和网络分区丢数、TLS/mTLS 与 auth-header rotation/revocation，以及长期 soak、SLO 与告警闭环。

本轮定向验证：Telemetry lifecycle `10/10`、不可达 Collector readiness isolation `1/1`、Agent job/role shutdown validation `38/38`、Kubernetes secret isolation `8/8`、Production host configuration `47/47`。完整串行门禁：Release build `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped`；Integration `1322 passed / 403 skipped`；Python `1218 ran / 30 skipped`；repository hygiene `814 files`；locked restore、format、NuGet direct/transitive audit、production validators、`actionlint 1.7.12`、`zizmor 1.29.0` 与 `ShellCheck 0.11.0` 全部通过。Windows Kubernetes `1.36.0` schema/render/security artifact attempt `4941decdeb494bed91d7bebe81d46d09` 为 `state=passed`、`files=7`，只证明本地派生清单合同。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-28 CommitOnly retention SQL 隐式副作用 fail-closed

`SqlServerCommitRetentionContractValidator` 现在把 `agent.AgentRetainedGitReferences` 当作 exact production authority table，而不是只确认“必需对象存在”。Worker 在 retention reaper 与 Job recovery 启动前必须验证：每个 required column 都是内建、非 computed、非 identity/rowguid/generated/hidden/masked/FILESTREAM/sparse/column-set/encrypted，且没有 bound default 或 legacy rule；表上不存在任何 DML trigger 或 default constraint；index、check constraint 与 foreign key 集合除 reviewed allowlist 外没有额外对象。disabled trigger、额外 unique index、额外 check/FK 也不被视为无害，因为它们仍代表未评审的写入副作用、拒绝条件或 namespace 行为。

runtime principal 仍只执行七个 reviewed procedures，并依赖 schema `VIEW DEFINITION` 完成 metadata Gate；直接 table read/DML、`ALTER`、`CONTROL` 与 `TAKE OWNERSHIP` 继续被拒绝。遇到 drift 时 startup fail closed，不删除 trigger/default、不自动 reshape column，也不猜测额外 constraint 的业务意图。值班人员必须 freeze admission、drain/fence Worker、采集 metadata/definition/permission evidence，经变更评审后由 migration principal 修复，再以 runtime principal 重跑 validator 和 canary。

本轮增加了无 SQL 环境也可运行的 source contract，以及真实 SQL mutation cases：default constraint、DML trigger、computed column、alias/user-defined type、额外 index/check/FK。当前机器未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，因此 mutation cases 只被发现并明确标记为 skip，不能被描述为真实 SQL 已验收；正式发布仍必须在目标 SQL Server 2022 与目标 Azure SQL SKU 上编译并执行这些负向用例，验证 metadata visibility、ownership chain、direct-table DENY 和 Worker startup ordering。

固定对照继续使用 LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5`、OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa`。LangGraph 的 versioned checkpoint migrations、SWE-agent 的 trajectory persistence 与 OpenHands 的 runtime/UI boundary 都说明持久化与执行生命周期必须显式建模；它们不能替代本项目 SQL Server-specific 的 trigger/default/column metadata 与 least-privilege startup Gate。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 第 150 轮最终门禁证据

第 150 轮串行门禁已完成并归档到 `artifacts/commit-retention-schema-contract-20260828-150/`：Release build `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped / 0 failed`；Integration `1396 passed / 406 skipped / 0 failed`；Python `1218 ran / 30 skipped / 0 failed`；SQL retention startup validator `9 passed / 3 skipped / 0 failed`；retained-reference reaper 与 CommitOnly manager retention 均为 `24 passed / 0 skipped / 0 failed`；repository text hygiene `828 files`；NuGet direct/transitive vulnerability audit 无发现；7 个 production validators、`actionlint 1.7.12`、`zizmor 1.29.0`、`ShellCheck 0.11.0` 与 Kubernetes Windows manifest/schema/render/security Gate 全部通过。Kubernetes artifact attempt `commit-retention-schema-20260828-round150` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`。

当前环境未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 且 Docker CLI 不可用，因此 3 个真实 SQL 用例明确 skip，Docker durable lifecycle 未执行；live Kubernetes API/admission、共享 RWX、至少两个 Worker kill/failover、SQL Server/Azure SQL catalog mutation、ownership chaining、column-permission escape 与 SQL HA/failover 仍未验收。computed/alias mutation T-SQL 也尚未在目标 SQL 服务真实编译执行。上述本地证据不得冒充生产签署，成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-28 Command-approval operator SQL effective-permission authority

启用 command-approval operator plane 时，`ConnectionStrings:CodingAgentCommandApprovalOperator` 必须指向独立、最小权限 SQL identity。`CommandApprovalOperatorStartupValidator` 先打开该独立连接并运行 `SqlServerCommandApprovalOperatorPermissionValidator`，权限合同未被确定证明时 host startup fail closed；随后才检查 central credential-revocation coverage。不得用 runtime、migration、auditor、`db_owner`、`securityadmin`、`serveradmin` 或 `sysadmin` 身份替代 operator，也不得提供跳过该 Gate 的生产开关。

Validator 不再依赖易漂移的 known-forbidden-role blacklist。effective database-role token 必须精确为 `public` + `coding_agent_command_approval_operator`；支持 SERVER scan 的 SQL Server edition 上，effective server-role token 必须精确为 `public`。`EngineEdition` 只接受 `1/2/3/4/8` + LOGIN/SERVER scan capability `1`，或 Azure SQL Database `5` + capability `0`；未知或不一致组合拒绝。Azure SQL Database 分支保留空 SERVER-token result set，不解析或执行 SERVER/LOGIN securable query。

验证使用显式 `CommandTimeout=60` 和严格八结果集协议：identity、database roles、server roles、permission manifest、database impersonation、login impersonation、metadata visibility、elevated server permissions。role token 的 principal ID 必须非负、唯一且严格递增，role name 必须非空且唯一，usage 必须精确为 `GRANT OR DENY`，并要求精确 row count。permission manifest 的 RuleId、ordinal、securable、class、permission、scope、ExpectedGranted、EffectiveGranted 和行数全部与本地 reviewed manifest 精确一致；列名、列数、类型、nullability、排序、额外/缺失结果集或其他 protocol drift 都映射为脱敏 `Indeterminate`，不能降级为 allow。

Operator 只需要四个 reviewed procedures：`ListPendingAgentCommandApprovalsForOperator`、`GetAgentCommandApprovalForOperator`、`GetAgentCommandApprovalOperatorCredentialRevocations`、`DecideAgentCommandApprovalAndRequeueJob`。Gate 拒绝 database/schema/server broad mutation、broad metadata visibility、额外 fixed/custom/nested role、USER/LOGIN impersonation（包括 certificate/asymmetric-key principal）、非 reviewed procedure `EXECUTE`、七张 command-approval/job protected table 的 table 或 column data permission，以及 required procedure `EXECUTE` 缺失和 execution-context drift。

本轮真实 SQL fixture 改为独立随机 SQL LOGIN/USER、仅加入 operator role、`Pooling=false`；admin 连接只负责 setup、权限 mutation 与 cleanup，验证始终由隔离 identity 自身执行。定向 Gate 为 `25 passed / 18 skipped / 0 failed`（`43 total`）。这 `18` 个 skipped 只说明当前主机未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，不能写成 SQL Server 现场验收通过。

固定 GitHub 对照新增 OpenHands Software Agent SDK `611629e6999ad398dc49c761721eefe18d5e6bd9` 与 Gemini CLI `5411f113cafae26161b4969b0237b8e1e024e2c2`。OpenHands 可借鉴 local workspace 与 Agent Server 管理的 Docker/Kubernetes ephemeral workspace 分层；Gemini CLI 可借鉴 trusted-folder fail-closed、每次运行显式 sandbox expansion 和 workspace-only/外部只读 mount。它们都不能替代本项目 SQL Server effective-permission authority、durable ledger、protected release gate 或 live production acceptance。

Production execution backend 必须是 Docker，Host 仅限受信本地开发。当前 repository/local contract 通过不等于真实 Docker、SQL Server/Azure SQL、Kubernetes、多 replica、共享 RWX、故障恢复或长期 soak 已验收；skipped/static/fake/local evidence 均不得冒充生产签署。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-28 Runtime SQL effective-permission authority（第 160 轮）

应用 runtime principal 现在由 `SqlServerRuntimePermissionValidator` 在真实连接上做 fail-closed effective-permission 验证。database effective-role token 必须精确为 `public` 与 `coding_agent_runtime`；支持 SERVER securable 扫描的 SQL Server edition 上，server role token 必须精确为 `public`。`EngineEdition` 仅接受 `1/2/3/4/8` 且 LOGIN/SERVER scan capability 为 `1`，或 Azure SQL Database `5` 且 capability 为 `0`；未知、null 或不一致组合全部拒绝。Azure SQL Database 分支仍返回稳定的空 server-token/LOGIN/server-permission result set，不会解析或执行不适用的 SERVER/LOGIN 查询。

验证命令固定 `CommandTimeout=60`，协议必须依序返回且只返回八个结果集：identity、database roles、server roles、permission manifest、USER impersonation、LOGIN impersonation、broad metadata visibility、elevated server permissions。identity 必须满足 `ORIGINAL_LOGIN() = SUSER_SNAME()` 与 `USER_NAME() = CURRENT_USER`；role principal ID 必须非负、唯一、严格递增，role name 必须非空且唯一，usage 必须精确为 `GRANT OR DENY`。permission manifest 使用显式 ordinal，并逐项核对 RuleId、securable、class、permission、scope、ExpectedGranted、EffectiveGranted、列定义、顺序和总行数。

确定的权限越界分类为 `Contract`；连接、SQL、timeout、未知 engine capability，以及列名、列数、类型、null、排序、重复、截断、额外/缺失结果集等无法确定权限状态的情况分类为 `Indeterminate`。两类都阻止 startup；SQL 异常只暴露 error number，不记录查询文本、连接字符串、credential 或原始数据库消息。不得通过 catch-all allow、跳过 startup Gate 或扩大 role/permission allowlist 恢复服务。

Gate 拒绝额外 fixed/custom/nested role、database/schema/server broad mutation、broad metadata visibility、USER/LOGIN impersonation、elevated server permission、非 reviewed procedure `EXECUTE`、受保护表的 table/column data permission，以及 required procedure permission 缺失。运行时生产连接必须使用独立、最小权限 identity，不得复用 migration、operator、auditor、`db_owner`、`securityadmin`、`serveradmin` 或 `sysadmin` identity。

真实 SQL fixture 已改为随机独立 SQL LOGIN/USER、仅加入 runtime role、`Pooling=false`；admin 连接只做 setup、单一 permission mutation 和 cleanup，validator 始终由隔离 runtime identity 自身执行。本地定向结果为 `31 passed / 19 skipped / 0 failed`（`50 total`）；`19` 个 skip 只表示当前未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，不是 SQL Server 或 Azure SQL 现场验收通过。

第 160 轮完整 repository/local Gate：Release build `0 warnings / 0 errors`；Unit `2138 passed / 4 skipped / 0 failed`；Integration `1439 passed / 443 skipped / 0 failed`；Python `1219 ran / 30 skipped / 0 failed`；browser SSE `20 passed / 0 failed`；NuGet direct/transitive vulnerability findings 为 `0`。7 个 production validators、GitHub attestation CLI contract（`6` 个 workflow、`9` 次 invocation）、checksum-pinned actionlint `1.7.12`、zizmor `1.29.0` 与 ShellCheck `0.11.0` 均通过。Windows Kubernetes attempt `runtime-sql-identity-round160-20260828-306fc2e2e8ce4bd0b64a4ca465cbbf6a` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`，只证明 rendered/static manifest contract。

Event Archive Restore artifact 为 `56 files / 27 libraries`，SQL SHA-256 为 `6119104a2022f9f87a601d578547136ceaf19e5bd0ebd93dd2d3c3d8dfa3b9fd`。首次 hygiene 验证发现 `published-help.txt` 为 CRLF 并失败；原始失败已保留，文件随后重写为 UTF-8 no BOM/LF-only，复验通过，未隐藏或改写失败历史。

固定 GitHub 对照继续使用 OpenHands Software Agent SDK `611629e6999ad398dc49c761721eefe18d5e6bd9`、Gemini CLI `5411f113cafae26161b4969b0237b8e1e024e2c2`、LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5` 与 OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa`。这些项目的 workspace/runtime 分层、trusted workspace、sandbox expansion、versioned checkpoint 和 trajectory 可作为纵深防御参考，但不能替代本项目 SQL effective-permission authority、durable ledger、protected release gate 或目标环境验收。

当前主机没有 Docker CLI、原生 Bash和 SQL master connection。Production execution backend 必须是 Docker，Host 仅限受信本地开发；skipped/static/fake/local evidence 不得冒充真实 SQL Server/Azure SQL、Docker durable lifecycle、Kubernetes admission/runtime、多 replica/RWX、kill/failover、网络分区或长期 soak。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-28 LLM token reservation recovery operator runtime permission Gate

`CodingAgent.LlmTokenReservationRecovery` 的 authorized apply 现在使用独立冷连接：`SqlConnectionStringBuilder.Pooling=false`，`ApplicationName=CodingAgent.LlmTokenReservationRecovery`。连接打开后先由当前 operator identity 运行 `SqlServerLlmTokenReservationRecoveryPermissionValidator`；只有 Gate 完整通过后才创建和执行 `agent.ReleaseAgentLlmPreDispatchTokenReservation` mutation command。验证失败时不会创建 mutation command，也不会把 admin/migration session 当成 operator authority。

operator 的 database effective-role token 必须精确为 `public` 与 `coding_agent_llm_token_reservation_operator`；支持 SERVER scan 的 edition 上，server role token 必须精确为 `public`。`EngineEdition` 只接受 `1/2/3/4/8 -> capability 1` 或 Azure SQL Database `5 -> capability 0`，未知、null 或不一致组合 fail closed。identity 必须满足 `ORIGINAL_LOGIN() = SUSER_SNAME()` 与 `USER_NAME() = CURRENT_USER`。Gate 拒绝 broad database/schema mutation、DDL、DML、`EXECUTE`、metadata visibility、USER/LOGIN/certificate/asymmetric-key impersonation、elevated server permission，以及四张 authority table 的 table/column permission。

验证命令固定 `CommandTimeout=60`，严格九结果集依次为 identity、database roles、server roles、permission manifest、USER impersonation、LOGIN impersonation、metadata visibility、unexpected executable procedure inventory、elevated server permissions。第八个结果集从 `sys.procedures` 动态枚举 operator 可执行的其他 `agent` procedure；任何非唯一 required procedure 都拒绝，因此新增 procedure 不会因静态 forbidden list 未更新而漏检。列名、列数、CLR/SQL 类型、null、排序、重复、截断、额外/缺失行或结果集等协议漂移全部 fail closed。

确定的越权映射为 `policy_error: OperatorPermissionContractViolation` / exit `5`；连接、SQL、timeout、未知 engine 或不可读协议映射为 `database_error: OperatorPermissionValidationIndeterminate` / exit `6`。错误不会输出连接字符串、query text 或原始 SQL message。procedure 响应也固定为 exactly one result set、one row、three columns：`WasApplied bool`、`RecoveryId Guid`、`AppliedAt DateTimeOffset`；额外行/结果集、列顺序/名称/类型漂移、null、RecoveryId mismatch 或默认时间均拒绝。

最终定向 Unit 为 `99 passed / 0 skipped / 0 failed`。Live SQL integration inventory 为 `16` 个 case，但当前未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，结果是 `0 passed / 16 skipped / 0 failed`；这只证明测试可编译和 skip 合同成立，不证明 SQL Server 2022 或 Azure SQL Database 现场验收。Production backend 必须是 Docker，Host 仅限受信本地开发；成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 第 161 轮完整 repository/local Gate

最终完整 Gate：Release build `0 warnings / 0 errors`；Unit `2171 passed / 4 skipped / 0 failed`；Integration `1439 passed / 459 skipped / 0 failed`；Python `1219 ran / 30 skipped / 0 failed`；browser SSE `20 passed / 0 failed`；JavaScript syntax `2 files passed`；NuGet direct/transitive vulnerability findings 均为 `0`。7 个 production validators、GitHub attestation CLI contract（`6 workflows / 9 invocations`）、checksum-pinned actionlint `1.7.12`、zizmor `1.29.0`（`42` 个 reviewed inline ignore）和 ShellCheck `0.11.0`（`5 files`）均通过；原生 `bash -n` 因当前主机无 Bash 未运行。

Windows Kubernetes attempt `llm-token-reservation-recovery-permission-round161-20260828-b9ad6477059041aa9b3e7c50a79c46bc` 为 `state=passed / declared files=7`，Kubernetes `1.36.0`，schema bundle 为 `9 schemas / 1612671 bytes`、manifest SHA-256 `b22c1f9b5440e809d374549ec2fdeca213e31285e7e169276878852ecb4cfdff`；它只证明本地 base/overlay rendered、strict schema 与 security lint 合同。Event Archive Restore artifact 为 `56 files / 27 libraries`，SQL SHA-256 为 `6119104a2022f9f87a601d578547136ceaf19e5bd0ebd93dd2d3c3d8dfa3b9fd`；首次 validator 正确拒绝 CRLF `published-help.txt`，失败日志保留，随后仅将该文件规范化为 UTF-8 no BOM/LF-only 并复验通过。

`4` 个 Unit skip、`459` 个 Integration skip、全部 live SQL skip、Kubernetes static gate 和本地 artifact isolation 都只是 inventory/contract evidence。当前主机仍无 Docker CLI、原生 Bash和 SQL master connection；真实 SQL Server 2022/Azure SQL Database、Docker durable lifecycle、pushed image digest、Kubernetes API/admission/runtime、多 replica/RWX、kill/failover、SQL HA/network partition、backup/restore 与长期 soak 仍未验收。成熟度保持 `repository/local contract passed; live production acceptance pending`。

## 2026-08-28 LLM token reservation recovery protected publication Gate

`CodingAgent.LlmTokenReservationRecovery` 已从“源码中存在的高权限运维工具”提升为独立、可复核的受保护发布对象。`production-ci.yml` 在 Release build 之后使用显式 `--no-build --no-restore`、`UseAppHost=false` 和 `PublishReadyToRun=false` 发布 framework-dependent payload；published help 作为合同输入，artifact validator 只接受 reviewed file/dependency closure，并拒绝 apphost/`.exe`、`appsettings*`/运行数据、sibling deps/runtimeconfig、未知文件、额外 first-party assembly、symlink/reparse point、hard link、stale report，以及 API/Application/Infrastructure/Worker/EventArchive/EventRetention、ASP.NET、Semantic Kernel、OpenAI 或 OpenTelemetry 依赖漂移。

默认分支 push 只有在全部 repository Gate 成功后才生成 1 天 staging artifact。独立 `production-artifact` protected job 按 immutable artifact ID 下载并强制 digest mismatch 失败，删除旧 report 后重新验证完整 payload，要求 staging 与 isolated revalidation report 的 bytes/SHA-256 完全一致，再构造 canonical `subjects.sha256` 与 in-toto predicate。GitHub artifact attestation 必须绑定 exact repository、`production-ci.yml` workflow ref/SHA、source commit/ref、run id/attempt、protected environment 与 source artifact ID/digest；返回的 Sigstore bundle 经过本地 subject/predicate/identity 结构复核，随后使用 checksum-pinned GitHub CLI 对入口 DLL执行 exact signer/predicate/source identity 验证。只有这些步骤全部成功才上传 14 天 attested publication，transient staging artifact 只能按 immutable ID 删除，HTTP `204` 或已不存在的 `404` 才算成功。

GitHub artifact attestation 只证明发布 payload 与供应链身份，不是 `--apply` 消费的短时 HMAC publisher attestation。正式恢复 Job 仍必须在即将执行时由受保护 workflow/environment 签发 `coding-agent.llm-token-reservation-recovery-publisher-attestation/v1`，使用独立 operator credential，并从另行验证的 digest-pinned Docker image 运行；本地 validator、downloaded artifact 或 GitHub attestation 都不能单独授权 SQL mutation。Production backend 仍为 Docker-only，Host 只允许受信本地 dry-run，成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


## 2026-08-28 Round 162 corrected publication verification closure

The LLM token reservation recovery publication boundary is now verified end to end at the repository/local level. The artifact validator binds every initial tree entry to a stable file identity, uses no-follow handle reads with pre-open/post-read identity confirmation, and repeats the complete-tree inventory before accepting the payload. The publication helper also rejects nested Windows reparse points/junctions. Mutation coverage is now `35 ran / 34 passed / 1 skipped` for the artifact validator and `17/17 passed` for publication; the single skip is the real-symlink case that this Windows account cannot create, while real hard-link and simulated reparse cases remain covered.

The first isolated publish was intentionally preserved as a failed attempt. Its raw Windows help contained CRLF; after LF normalization, the validator exposed a real integration defect: the executable help omitted the reviewed apply-time safety contract. The CLI now states that apply requires a canonical `github-protected-workflow/v1` attestation, rejects `local/v1`, uses only the dedicated recovery connection variable, and publishes evidence only after the database result is validated. A side-effect-free help test proves that `--help` reads no environment variables and creates no database instance. The corrected artifact at `artifacts/llm-token-reservation-recovery-publication-round-162/corrected-production/llm-token-reservation-recovery/` passed isolation with `48 files / 24 libraries / 13,041,930 bytes`; entrypoint SHA-256 is `d71f337411086840366cc0ca7eebafe6ba39d54c4468460a7d81653629619503`.

The complete Python gate initially exposed a second real contract integration defect: the replay validator still required the older mandatory SQL test command without `--no-restore`. The validator was strengthened to require `--no-build --no-restore`, and a mutation test now rejects workflows that re-enable restore. The final local gate passed: format; Release build with `0 warnings / 0 errors`; Unit `2174 passed / 4 skipped`; Integration `1439 passed / 459 skipped`; Python `1272 ran / 31 skipped`; browser SSE `20 passed`; JavaScript syntax for both production files; NuGet direct/transitive vulnerability findings `0`; all executable production validators; repository hygiene `859 files`; checksum-verified actionlint `1.7.12`, zizmor `1.29.0`, and ShellCheck `0.11.0`. Windows Kubernetes attempt `llm-token-reservation-recovery-publication-round162-20260828-b8458de0cf82460d9063057404938144` passed with seven declared evidence files for Kubernetes `1.36.0` static render/schema/security lint.

Stable API principal/tenant ownership for Jobs and Conversations is now implemented and mutation-tested at the repository/local contract level. The remaining highest-priority boundaries are physical separation of the operator HTTPS/mTLS listener, Service, and NetworkPolicy; migration of the same stable-file custody controls to Event Archive Restore publication; mandatory principal-scoped idempotency keys for production root submissions; and live SQL/Kubernetes multi-replica acceptance. These remaining items are backlog findings, not claims that the current deployment has passed those controls.

This host still has no Docker CLI, native Bash, live SQL master connection, protected GitHub environment, or real Kubernetes API/admission/runtime. All Docker, SQL, GitHub OIDC/Sigstore, NetworkPolicy, multi-replica, failover, backup/restore, and soak acceptance remains outstanding. Production execution stays Docker-only; Host stays trusted local development/dry-run only. Status remains `repository/local contract passed; live production acceptance pending`.

## 2026-08-28 Agent approve/reject principal-scoped durable idempotency（第 167 轮）

Production API 已要求所有 mutation 携带 `Idempotency-Key`，approve/reject 现在通过 owner-scoped durable identity 进入 SQL Server 原子 decision authority。key digest 绑定 tenant/principal；request digest 绑定 schema version、tenant/principal、JobId、`approve|reject` 和 approve 的 effective integration mode。只有同 key、同 owner、同 Job、同 action/mode 才返回 exact replay；同 key 改 action、mode、Job 或 owner 返回 idempotency conflict；Job 已有不同决定或已离开可决策状态返回独立 decision conflict。成功响应使用 `Idempotency-Replayed: false|true` 区分首提与重放。

`agent.SubmitAgentJobDecision` 是首次写入 `DecisionIdempotencyKeyHash` / `DecisionIdempotencyRequestHash` 的唯一原子边界。普通 Save 不能创建、删除或修改这两项 write-once metadata，leased Save 必须精确匹配。旧 `TrySubmitDecisionAsync` / `TryBeginDecisionAsync` 在任何 SQL I/O 前拒绝调用方携带 metadata，数据库 UPDATE 也只允许两列都为 NULL 的 legacy 行；因此异常恢复为 `AwaitingApproval` 不能绕过 durable identity 再次决策。非法 key 为 `400`，request conflict 和 decision conflict 分别为可区分的 `409`，durable authority 不可用为 `503`。

固定源码对标使用 Temporal API `4369aa1181ff557e03000e890ea37b1238859804`、LangGraph `11ee185999b86bfea2d8c0e69cef9a5e37acf686`、OpenHands `f26d734a848297d8dcf460b0bb739174e76511f0` 与 AutoGen `027ecf0a379bcc1d09956d46d12d44a3ad9cee14`。吸收的是 stable request identity、exact replay/conflict 分流、owner-scoped state、durable resume、序列化持久化和 production fail-closed 原则；实现仍为本项目独立代码。OpenHands `eventIds` 证据仅代表 UI projection 去重，不能误写成后端 durable transaction。

定向合同为 `6 passed / 0 failed / 0 skipped`；扩展 decision/idempotency 测试为 `9 passed / 6 skipped / 0 failed`。`6` 个 skipped 全因未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`。

第 167 轮完整 repository/local Gate：`dotnet format --verify-no-changes` 通过；Release build 为 `0 warnings / 0 errors`；Unit 为 `2179 passed / 4 skipped / 0 failed`（`2183 total`）；Integration 为 `1504 passed / 503 skipped / 0 failed`（`2007 total`）；Python 为 `1356 ran / 32 skipped / 0 failed`；browser SSE 为 `20 passed / 0 failed`，并对 `wwwroot/sse-event-contract.js` 与 `wwwroot/app.js` 完成 JavaScript syntax 检查。NuGet 对 `23` 个项目的 direct/transitive vulnerability findings 为 `0`；`8 / 8` production validators 通过。

固定工具链静态门禁为 actionlint `1.7.12`（`6` 个 workflow）、zizmor `1.29.0`（`44` 个 reviewed ignore）和 ShellCheck `0.11.0`（`5` 个 Bash + `1` 个 POSIX sh）通过；原生 `bash -n` 未执行。Windows Kubernetes static attempt `round167-20260828-ea50d78d4d5947e4858be6bb923e446c` 为 `state=passed`，Kubernetes `1.36.0`，`7` 个 declared payload 加 `gate-status.json` 共复制 `8` 个文件并逐项验证 SHA-256；它只证明 render/schema/security lint，不是目标集群 admission/runtime。Round 160–166 共 `7` 轮历史 evidence inventory 已重新按 SHA-256 验证且未改写；封存前 repository text hygiene 为 `875 files passed`。

两个编排纠错日志被原样保留：错误引用不存在的 `wwwroot/sse-reconnect.js`，以及过宽 VSTest filter 得到 `7 passed / 9 skipped`；权威复跑分别是 browser/JavaScript 全绿和 `9 passed / 6 skipped / 0 failed`。这些纠错不隐藏，也不计作实现失败。完整本地 Gate、静态 Kubernetes 和 skipped 测试都不能替代目标 SQL Server/Azure SQL、多副本、HA/failover、Docker/Kubernetes、受保护发布链与长期 soak 验收；状态保持 `repository/local contract passed; live production acceptance pending`。

## 2026-08-29 SQL decision 响应协议严格校验

第 168 轮把 `agent.SubmitAgentJobDecision` 的返回值从“可转换 scalar”收紧为正式的持久化协议。`SqlServerAgentJobStore.SubmitDecisionOnceAsync` 不再调用 `ExecuteScalarAsync` 或 `Convert.ToInt32`，而是通过 `ExecuteReaderAsync(CommandBehavior.Default)` 接收结果，并只接受：恰好一个 result set、恰好一行、恰好一列、列名严格为 `Disposition`、CLR 类型严格为 `System.Int32`、值非 NULL 且属于 `Submitted`、`ExactReplay`、`NotFound`、`DecisionConflict`、`IdempotencyConflict` 五态。

任何空结果、额外行/列/result set、错误列名、错误类型、NULL 或未知整数都会在 `InsertNewEventsAsync` 与 `CommitAsync` 之前抛出 `InvalidDataException`，进入既有 rollback 路径。SQL procedure 的四个控制流出口均显式输出具名 `int Disposition`；startup schema validator 同时固定这四个 definition fragments，避免部署漂移被客户端的宽松转换掩盖。

本轮新增 conformance-style tests 覆盖五个合法值及全部 malformed shape/domain，并用 source contract 固定 `response parse < event insert < transaction commit`。这套设计参考 Temporal 的显式 request/conflict 字段、LangGraph 的 storage conformance、AutoGen 的 state `model_validate` 和 OpenHands 对长运行 server schema conflict 的拒绝；实现仍为“独立实现、语义对标”，没有复制上游代码。

当前主机未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，因此这些结果不能描述为真实 SQL Server/Azure SQL 已通过。生产仍强制 `AgentApi:RequireIdempotencyKeyForMutations=true`、`AgentJobs=SqlServer`、`AgentExecution=Docker`，Host 仅限 trusted local development/dry-run。成熟度保持 `repository/local contract passed; live production acceptance pending`。

### 第 168 轮完整本地 Gate

严格 decision response 定向合同为 `21 passed / 0 skipped / 0 failed`；schema-validator class 为 `37 passed / 49 skipped / 0 failed`，其中 `49` 个全部需要未配置的 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，不得计入 live SQL。Release build 为 `0 warnings / 0 errors`；Unit 为 `2179 passed / 4 skipped / 0 failed`，Integration 为 `1522 passed / 503 skipped / 0 failed`，Python 为 `1356 ran / 32 skipped / 0 failed`。Browser SSE 为 `20 passed / 0 failed`，JavaScript syntax 为 `2 files`；NuGet vulnerability audit 覆盖 `23` 个 project report，direct/transitive findings 为 `0`；production validators 为 `8 / 8`。

Actionlint `1.7.12` 验证 `6` 个 workflow，zizmor `1.29.0` 通过并保留 `44` 个 reviewed ignore，ShellCheck `0.11.0` 验证 `5` 个 Bash 和 `1` 个 POSIX sh；native Bash 未执行。Windows Kubernetes static attempt `round168-20260829-7fce2f7c5cbc477eb9acc304bc5f9ce6` 为 `state=passed`、Kubernetes `1.36.0`、`7` 个 declared payload，复制 `gate-status.json` 后共 `8` 个文件并完成 hash verification。Round 160–167 八轮 sealed inventory 已重新按 SHA-256 验证；repository text hygiene 为 `876 files passed`。

这些通过项仍只证明 repository/local contract。Unit/Integration/Python/targeted skips、DataTableReader、source contract、静态 shell/Kubernetes 和本地 validator 不能替代 live SQL、Docker、目标 Kubernetes、受保护发布、HA/failover、backup/restore 或 soak；成熟度保持 `repository/local contract passed; live production acceptance pending`。

## 2026-08-29 SQL mutation response protocol 与 cancellation commit atomicity

第 169 轮把剩余三个 SQL mutation 返回边界从“可转换结果”收紧为正式、可版本化、fail-closed 的持久化协议：

- `agent.AssertAgentJobCancellationAcknowledgement` 只接受一个 result set、一行、一列，列名必须为 `CanAcknowledge`、CLR 类型必须为 `Boolean` 且非 NULL；空/多行、错列名/类型、NULL 和额外 result set 全部拒绝。
- `agent.SuspendAgentJobForCommandApproval` 固定 `ApprovalId / OperationId / RequestedAt / ExpiresAt / IdempotentReplay` 五列顺序、名称与 CLR 类型，全部非 NULL，并拒绝空 GUID 与 `ExpiresAt <= RequestedAt`。完整解析仍发生在 event insert 和 transaction commit 之前。
- `agent.RequestAgentJobCancellation` 固定 `Accepted / Disposition / RequestId / JobStatus / JobUpdatedAt` 五列协议；只允许四个 disposition 和已定义 Job status，校验 Accepted/disposition 一致性、非空 request receipt，以及 NotFound 不携带 durable metadata。
- cancellation 调用新增 caller-owned 外层 `SqlTransaction`。存储过程内部 `COMMIT` 在嵌套事务中只减少 `@@TRANCOUNT`；物理提交延迟到客户端验证完整 response protocol 之后。malformed response、driver/cancellation/commit 异常和已映射 conflict 都进入 rollback 路径。
- startup schema validator 同时固定三个 procedure 的结果变量 SQL 类型与 aliases，避免部署漂移被 `ExecuteScalar`、`Convert.*`、错误 CLR coercion 或额外调试结果掩盖。

该实现参考固定 commit 的 Temporal typed request/conflict field、LangGraph `SerializerProtocol`/storage conformance、AutoGen persisted-state validation 和 OpenHands schema-conflict rejection；采用方式仍是“独立实现、语义对标”，没有复制上游代码，也不把上游行为当成本项目生产验收。

### 第 169 轮本地 Gate

- mutation response parser：`50 passed / 0 skipped / 0 failed`；既有 decision response parser：`17 / 0 / 0`；schema validator：`37 passed / 50 skipped / 0 failed`。三类合计 `104 passed / 50 skipped / 0 failed`，`50` 个 skip 全部需要未配置的 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`。
- Release build：`0 warnings / 0 errors`；Unit：`2179 passed / 4 skipped / 0 failed`；Integration：`1572 passed / 504 skipped / 0 failed`；Python CI：`1356 ran / 32 skipped / 0 failed`。
- Browser SSE：`20 passed / 0 failed`，JavaScript syntax `2 files`；NuGet vulnerability audit：`23 projects / 0 direct or transitive findings`；production validators：`8 / 8`。
- actionlint `1.7.12` 验证 `6` 个 workflow；zizmor `1.29.0` 无 finding（`44` 个 reviewed ignore）；ShellCheck `0.11.0` 验证 `5` 个 Bash 与 `1` 个 POSIX sh。原生 Bash 不可用，未执行 native `bash -n`。
- Windows Kubernetes static attempt `round169-20260829-d2ee2699c2244d3f922fa6b5c6abebf1` 为 `state=passed`，Kubernetes `1.36.0`，`7` 个 declared payload 加 `gate-status.json` 共复制 `8` 个文件并逐项验证 SHA-256。
- Round 160–168 共九轮 sealed evidence inventory 已重新按 SHA-256 验证；repository text hygiene 为 `877 files passed`。

纠错证据未隐藏：初始 `GetDateTimeOffset` API 编译错误、NULL params-row 测试构造错误、workflow 文件发现为空以及 PowerShell `WriteAllText` overload 编排错误均保留，并有权威成功复跑。

这些结果仍只证明 repository/local contract。当前主机没有 live SQL master connection、Docker、原生 Bash或目标 Kubernetes；SQL Server 2022/Azure SQL transaction/driver、commit acknowledgement/failover unknown-outcome、多副本/RWX、HA、backup/restore、受保护发布和长期 soak 均未验收。生产配置继续强制 `AgentApi:RequireIdempotencyKeyForMutations=true`、`AgentJobs=SqlServer`、`AgentExecution=Docker`，Host 仅限 trusted local development/dry-run。成熟度保持 `repository/local contract passed; live production acceptance pending`。

## 2026-08-29 SQL lease lifecycle strict response protocol 与 claim commit atomicity

第 170 轮把 Agent Job 的 claim、heartbeat 和 leased save 从宽松 reader/scalar 处理收紧为可审计、fail-closed 的持久化协议：

- normal run、定向 decision 与 recovery decision 三个 claim 都固定 14 列：`JobId / TenantIdSha256 / PrincipalIdSha256 / Status / Payload / LeaseOwner / PreviousFencingToken / FencingToken / LeaseIssuedAt / LeaseExpiresAt / CancellationRequested / ParentJobId / DecisionIdempotencyKeyHash / DecisionIdempotencyRequestHash`。列数、名称、顺序、CLR 类型、NULL、行数和 result-set 数全部严格验证。
- claim receipt 必须包含 canonical owner/idempotency hash、合法 lineage、lease execution status、请求的 lease owner，以及 `FencingToken == PreviousFencingToken + 1`。SQL 返回自己的 `@Now` 作为 `LeaseIssuedAt`，客户端要求 `LeaseExpiresAt - LeaseIssuedAt` 精确等于请求的毫秒 duration。
- heartbeat 固定 7 列：`JobId / Status / LeaseOwner / FencingToken / LeaseRenewedAt / LeaseExpiresAt / CancellationRequested`；Job、owner、token 和 exact lifetime 都在 commit 前绑定请求上下文。空行表示 lease lost 并 rollback。
- leased save 固定 6 列：`JobId / Status / LeaseOwner / FencingToken / CancellationRequested / Saved`；receipt 必须与 snapshot identity/status 和 fencing token 一致，release 后 owner 必须为 NULL，retain 时 owner 必须保持一致，durable cancellation 不得被清除，`Saved` 必须为 true。
- 所有 claim/renew/save mutation 都由 caller-owned `SqlTransaction` 控制。完整 response parsing/context validation 在物理 commit 前完成；claim 的 payload/event materialization、save 的新 event 插入也在同一 transaction 内完成。malformed response、上下文不一致、materialization/driver/cancellation/commit 异常均进入 rollback 路径。

该方向参考固定 commit 的 Temporal task token/attempt/heartbeat context、LangGraph PostgreSQL cursor/transaction boundary、AutoGen serialized persistent write 和 OpenHands schema-conflict rejection；实现方式固定为“独立实现、语义对标”，未复制上游代码，也不把上游项目行为当作本仓库验收。

当前本地严格 lease class 为 `94 passed / 0 skipped / 0 failed`；lease+mutation+decision+store 组合为 `171 passed / 79 skipped / 0 failed`；manager/approval/decision 组合为 `210 passed / 32 skipped / 0 failed`。`79/32` 中的 SQL-dependent skip 需要未配置的 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`。Release build 为 `0 warnings / 0 errors`，format verification 通过。

本地 DataTableReader/source-contract 无法证明 SQL Server 2022/Azure SQL 的真实 driver metadata、trigger/result drift、connection abort、嵌套 transaction、物理 commit、HA/failover 和 unknown-outcome。生产配置仍要求 `AgentApi:RequireIdempotencyKeyForMutations=true`、`AgentJobs=SqlServer`、`AgentExecution=Docker`；Host 仅限 trusted local development/dry-run。成熟度保持 `repository/local contract passed; live production acceptance pending`。

### Round 170 完整本地 Gate（final）

权威复跑结果：Unit `2179 passed / 4 skipped / 0 failed`；Integration `1666 passed / 504 skipped / 0 failed`；Python CI `1356 ran / 32 skipped / 0 failed`；browser JavaScript 为 `2` 个 `node --check` 文件和 `20 passed / 0 failed`。NuGet direct/transitive audit 覆盖 `23` 个 project report、`0` 个 vulnerability finding；`8/8` production validators、actionlint `1.7.12`、zizmor `1.29.0`（`0` finding，`44` reviewed ignores）、ShellCheck `0.11.0`（`5` 个 Bash、`1` 个 POSIX sh）全部通过。Windows Kubernetes static attempt `round170-20260829-ea04b30763e543d0899435f8ee43ed70` 为 `passed`，复制 `7` 个 declared payload 加 `gate-status.json` 共 `8` 个文件并逐个复核 SHA-256；Round 160–169 共十轮 sealed inventory 完整性通过。最终 `dotnet format --verify-no-changes` 通过，Release build 为 `0 warnings / 0 errors`，repository text hygiene 为 `878 files passed`。

纠错证据保持可见：首次完整 Gate runner 的 `Tee-Object -LiteralPath` 参数错误未执行测试；随后 Python 全套在四份本轮文档仍含单个 CRLF 时产生 `382 failures / 1 error`，production validator 也分别定位到 operations/deployment 文档。四份文档统一规范为 UTF-8 no BOM、LF-only 后，production validators 与 Python 全套均权威复跑通过。上述本地结果不覆盖 live SQL、Docker、原生 Bash或目标 Kubernetes，结论仍为 `repository/local contract passed; live production acceptance pending`。

## 2026-08-29 SQL project-lock callback isolation 与有界 lease-loss 通知（第 172 轮）

`SqlServerProjectLockLease` 不再把内部 SQL 操作 lifetime token 直接暴露为 `LeaseLostToken`。内部 `_operationalLifetime` 只负责 command gate、ownership probe、monitor 和 fail-closed 分类；公共 token 由独立 `LeaseLossNotificationController` 管理。连接丢失或释放时，状态先进入 `Lost`/`Disposing` 并取消内部操作，再通过 `CancellationTokenSource.CancelAsync()` 发布公共通知，绝不等待 consumer callback 才停止 monitor、释放 application lock 或关闭 dedicated non-pooled SQL session。

公共 callback task 的异常被显式观察；notification CTS 仅在 callback 已结算时立即释放，仍在运行时则延迟到 task settlement 后释放。永久阻塞、延迟抛错、重复 connection-loss 和并发 `DisposeAsync` 的 consumer callback 都不得取得 SQL cleanup custody。consumer 仍必须保持 callback 无阻塞、无网络/磁盘 I/O、无锁反转；隔离是故障控制，不是允许不受控回调。

旧实现的有界 baseline 回归在 connection-loss dispatch 上于 `500ms` 超时失败；修复后的 lease lifecycle 矩阵为 `13 passed / 0 skipped / 0 failed`，覆盖公共 token 立即取消、在途 probe 独立中止、blocking/throwing/late-throw callback、单次 release/dispose 和重复/并发信号。固定 GitHub 对照为 `dotnet/runtime` `d2ea726dd3d8faad797755c9fbb1ff15226e25f0`、`temporalio/sdk-dotnet` `e1d3e42f5ccc5a934bc76a9d3ece0713b89aabcd` 与 `dotnet/aspnetcore` `8c1a406592b06b954acac509fa4725ca560b2e53`；实现方式为“独立实现、语义对标”。

生产不变量保持 `AgentApi:RequireIdempotencyKeyForMutations=true`、`AgentJobs=SqlServer`、`AgentExecution=Docker`，Host 仅限 trusted local development/dry-run。当前仓库证据不能替代真实 SQL Server/Azure SQL session kill、网络分区、driver cancellation、锁接管、Docker、目标 Kubernetes、多副本或长时间 soak；成熟度仍为 `repository/local contract passed; live production acceptance pending`。


### 第 172 轮完整本地 Gate（final）
权威复跑结果：targeted SQL project-lock `84 passed / 4 skipped / 0 failed`；Unit `2179 passed / 4 skipped / 0 failed`；Integration `1739 passed / 504 skipped / 0 failed`；Python CI `1358 ran / 32 skipped / 0 failed`；browser JavaScript 为 `2` 个 `node --check` 文件和 `20 passed / 0 failed`。NuGet direct/transitive audit 覆盖 `23` 个 project report、`0` 个 vulnerability finding；`8/8` production validators、actionlint `1.7.12`、zizmor `1.29.0`（`0` finding，`44` reviewed ignores）和 ShellCheck `0.11.0`（`5` 个 Bash、`1` 个 POSIX sh）通过。Windows Kubernetes static attempt `round172-20260829-534e703f08c042a9992eb6593cfa1233` 为 `passed`，复制 `7` 个 declared payload 加 `gate-status.json` 共 `8` 个文件并逐个复核 SHA-256；Round 160–171 共十二轮 sealed inventory 完整性通过。最终 `dotnet format --verify-no-changes` 和 Release build `0 warnings / 0 errors` 通过；repository text hygiene 为 `879 files passed`。

上述结果证明 repository/local contracts，不替代 live SQL、Docker、原生 Bash、目标 Kubernetes、受保护 GitHub environment 和长时间负载/故障注入验收。实现方式固定为“独立实现、语义对标”，成熟度保持 `repository/local contract passed; live production acceptance pending`。

### Explicit remote BuildKit entitlement boundary (2026-08-31)

Round 211 已撤销 Round 210 的“非空 daemon flag 即可覆盖默认授权”假设。Buildx `v0.36.1` 的 `docker-container` driver 会为其管理的 daemon 隐式加入 `network.host`，所以三个生产镜像发布 workflow 的六个真实构建 builder 均改为 **explicit BuildKit daemon + Buildx remote driver**。共享 helper 启动固定 digest 的 `moby/buildkit:v0.32.2` 容器，强制唯一 command `--log-format=text`、privileged、bridge network、`restart=no` 和 running state；setup-buildx 只连接精确 `docker-container://<container>` endpoint，并固定 `driver: remote`、`use: false`、`install: false`、`cache-binary: false`、`cleanup: true`。promotion job 不启动 daemon 或 setup-buildx，仅使用 checksum-pinned Buildx client。

仓库 validator 同时拒绝旧 `docker-container` driver、`driver-opts`、daemon flags/config 输入、`allow-insecure-entitlement`、`security.insecure`、`network.host` 与 build request `allow:`/`--allow`，并要求每个 daemon 在构建前 verify、构建后 `if: always()` capture/cleanup，且删除后 builder/容器均不存在。该静态合同尚未替代真实 GitHub-hosted runner 上对 remote driver、容器 image/command/privilege/network/restart 状态、host-network 与 insecure-security 负向构建、cleanup，以及 GHCR 发布链的现场验收。当前主机没有 Docker/Buildx CLI；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。

### BuildKit evidence custody

三个生产发布 workflow 的 `verify`/`capture` 调用必须显式传入 `--workspace "${GITHUB_WORKSPACE}"`，且 `--evidence-dir` 只能是受审阅的 workspace-relative 路径。`tools/ci/remote_buildkit_boundary.py` 的 BuildKit evidence custody 只在 Linux runner 上启用：它从 `/` 打开目录 fd，逐级以 `O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC` 和 `dir_fd` 锚定 workspace 与证据目录，拒绝 symlink、路径穿越、非目录组件和目录 identity drift。每个 helper-owned 证据文件使用 `O_CREAT | O_EXCL | O_NOFOLLOW`、`0600` 与 no-replace 语义创建；写入前后都必须是 single-link regular file、inode/device identity 不漂移、长度精确，并对文件和父目录执行 `fsync`。预先存在的文件不会被覆盖；写入中途失败时保留已创建文件作为 fail-closed tamper/failure signal，不在同一 runner 上静默重试覆盖。该本地 custody 合同不能替代真实 GitHub runner、GHCR、OIDC、Sigstore 与 Kubernetes 现场验收；结论仍为 **repository/local contract passed; live production acceptance pending**。

### Release artifact upload custody

生产镜像 workflow 不再把 `artifacts/published-images/` 作为可漂移目录直接以 `warn` 上传。`tools/ci/release_artifact_custody.py` 在最后一次 BuildKit capture 与 cleanup 后、上传前执行 Linux-only finalization：从 `/` 逐层使用 directory-fd、`O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC` 打开 workspace 与证据目录，要求 `pushed-image-v1` 的 22 个受审阅成员精确存在且没有额外文件；每个成员必须是 single-link regular file，并通过 no-follow fd 稳定读取、device/inode/长度复核、SHA-256 与单文件/总量上限检查。finalizer 将成员降为 `0400`，以 `O_CREAT | O_EXCL | O_NOFOLLOW` 写入 canonical `coding-agent-release-artifact-custody/v1` manifest，执行文件与目录 `fsync`，再次验证 exact membership 后把目录降为 `0500`；目录锁定并 `fsync` 后还会重新稳定读取并验证 manifest、以重新初始化的递减 aggregate budget 对 22 个成员执行 terminal rehash、核对 manifest/初始 hash/terminal hash 三者完全一致、再次核对 membership，并从 `/` 重新执行 no-follow traversal，要求新打开路径与原 directory fd 的 device/inode identity 一致。上传只在 finalizer 成功时运行，使用 run + attempt 唯一名称、`if-no-files-found: error`、`include-hidden-files: false`、`overwrite: false`，并验证 `upload-artifact` 返回的 immutable `artifact-id`、SHA-256 `artifact-digest` 与 canonical artifact URL；这些输出同时暴露为 publish job outputs。上传输出通过格式与 canonical URL 校验后，workflow 使用返回的 immutable artifact ID 将同一 artifact 下载到 `${RUNNER_TEMP}` 中一个预先要求不存在、以 `0700` 创建的 attempt-bound 目录；`release_artifact_custody.py verify` 再以 root-anchored no-follow traversal 拒绝 missing/extra、symlink、hardlink、重复 JSON key、非 canonical manifest、上下文漂移和逐文件 SHA-256/长度不一致，并把下载副本降权后才允许 publish job 成功。finalize 与 verify 不会先把所有单文件上限相加后才拒绝总量：它们按 canonical 文件顺序向每次 stable hash 传递 `512 MiB - 已验证字节` 的剩余预算，pathname 初始长度已超预算时在第一次读取前拒绝，读取中增长越界时最多再读取一个检测字节即 fail closed，避免攻击性文件集合迫使 helper 在总量拒绝前读取最多 `22 × 128 MiB`。terminal reconciliation 证明 helper 返回前、目录锁定后的 pathname 状态与 canonical manifest 一致；`0400/0500` 不是针对同 UID 或 root 的强制不可变边界，同 UID 仍可重新 chmod，helper 返回后到 upload 读取之间也仍存在无法由本地权限位完全消除的 TOCTOU。post-upload immutable-ID download、action digest enforcement 与下载副本复核仍是最终 fail-closed authority，并且不能替代一次真实 GitHub-hosted 服务执行、权限/retention 检查与跨 job/downstream retrieval 验收。因此当前结论仍是 **repository/local contract passed; live production acceptance pending**。

### GitHub Actions artifact rerun isolation（Round 216，2026-08-31）

所有 6 个生产 workflow 中的 25 个 `actions/upload-artifact` step 现在统一采用不可变上传合同：action 固定为 lower-case 40 字符 commit SHA；artifact 名称同时且各一次绑定 `${{ github.run_id }}` 与 `${{ github.run_attempt }}`，避免同一 workflow run 的 rerun 与上一 attempt 争用 v4 不可变 artifact 名称；`if-no-files-found: error`、`include-hidden-files: false`、`overwrite: false` 必须显式存在。由 `tools/ci/validate_github_artifact_upload_contract.py` fail closed 扫描 `.github/workflows/*.yml|*.yaml`，拒绝非 canonical step、mutable action reference、缺失或重复 attempt/run identity、同 workflow 重名、宽松缺文件策略、隐藏文件纳入和覆盖上传；该 validator 在 actionlint/zizmor 前由 `tools/ci/lint_github_actions.sh` 强制执行，mutation tests 与 C# repository contract 固定 6-workflow/25-upload 基线。

依据 GitHub Actions contexts 文档，rerun 保持 `github.run_id` 而递增 `github.run_attempt`；依据 `actions/upload-artifact` v4 文档，artifact 为 immutable archive，同名上传不能作为可变追加目标。本合同因此将 partial/missing evidence 从 `warn` 收紧为失败，并禁止 overwrite。它只证明仓库声明与本地 validator 行为，不能证明真实 GitHub Artifact service、hosted runner、retention、下载 digest、OIDC/Sigstore、GHCR 或目标 Kubernetes 的现场结果。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同和 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 均保持不变；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。

### GitHub Actions exact artifact download isolation（Round 217，2026-08-31）

所有 6 个生产 workflow 中的 12 个 `actions/download-artifact` step 现在统一采用 exact、fail-closed 下载合同：action 必须固定 lower-case 40 字符 commit SHA；每个 step 只能通过 `artifact-ids` 或 `name` 精确选择一个 artifact，禁止 `pattern` 和逗号分隔的多 ID；必须显式设置 `digest-mismatch: error` 与 `merge-multiple: false`；下载目录必须是 workflow 内唯一、无 glob/反斜杠/父目录跳转的 `artifacts/...` 或 `${{ runner.temp }}/...` 专用路径。跨 run 下载只有在 `github-token`、`repository`、`run-id` 三元组完整存在时才允许，并固定 token/repository 为当前 workflow 的 `${{ github.token }}` 与 `${{ github.repository }}`，避免静默跨仓库取件。

`tools/ci/validate_github_artifact_download_contract.py` 对全部 workflow 执行 strict UTF-8/LF、regular non-link、canonical named step、selector、destination 和 cross-run identity 检查，并在 actionlint/zizmor 前由 `tools/ci/lint_github_actions.sh` 强制运行。Python mutation tests 与 C# repository contract 固定 6-workflow/12-download inventory，覆盖 mutable action ref、无/多 selector、pattern、多 artifact ID、digest 降级、merge、路径逃逸/冲突、不完整或跨仓库身份、非 canonical step/bytes 与 symlink。该合同不把 artifact 名称当作 immutable identity；能使用 action 返回 ID 的同-run路径继续使用 ID，reviewed cross-run name 路径仍必须由独立审批输入和后续内容/来源验证约束。

本轮只证明仓库声明和本地 validator；真实 GitHub Artifact service 的权限、retention、digest、跨 run retrieval、并发与 hosted-runner 行为仍需现场执行。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同和 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 保持不变；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。
### GitHub Actions 显式 artifact retention 边界（Round 218，2026-08-31）

所有 6 个生产 workflow 中的 25 个 `actions/upload-artifact` step 现在除 immutable action SHA、run/attempt 唯一名称、missing-file error、hidden-file exclusion 与 no-overwrite 外，还必须显式选择受评审的 `retention-days` tier：`1`、`14`、`30` 或 `90`。`tools/ci/validate_github_artifact_upload_contract.py` repository-wide 拒绝缺失 retention、`0`/仓库默认值、表达式、前导零、超界或任意未评审天数，避免 repository/organization 默认 retention 漂移静默改变证据生命周期。

当前 tier 用途为：1 天只承载 attempt-bound staging/handoff，14 天用于 CI/运维证据，30 天用于一般 release/publication 证据，90 天用于受保护 verifier、签名或长期发布审计证据。新增 Python mutation tests 与独立 C# workflow contract 固定 6 workflow、25 upload 和唯一 retention key/approved tier。该静态合同不证明 GitHub Artifact service 会在期限到达时完成删除，也不替代访问控制、legal hold、备份、导出、跨区域复制和真实 retention 现场验收。NuGet direct/transitive audit、既有 fail-closed 合同和 Replay tuple 均保持不变；阶段结论为 **repository/local contract passed; live production acceptance pending**。

### GitHub Actions artifact upload 最小路径边界（Round 219，2026-08-31）

生产 workflow 的 25 个 `actions/upload-artifact` step 现在不仅要固定 immutable action、run/attempt 名称、fail-closed 上传策略和显式 retention，还必须把 `path` 限制到 `artifacts/<bounded-child>` 或 `${{ runner.temp }}/<bounded-child>`。单值必须是 canonical scalar；多值只能使用 `|` literal block，最多 16 项、每项最多 240 字符、同一 upload 只能使用一个批准根，且条目不得重复或形成祖先/后代重叠。路径 segment 只允许 ASCII 字母数字开头及字母数字、点、下划线、连字符；仓库根、`artifacts/` 根、绝对路径、反斜杠、`..`、glob、隐藏 segment、任意 GitHub expression、folded/chomped block 和非规范缩进全部 fail closed。

该边界针对 `upload-artifact` 官方支持相对/绝对路径、通配模式及多路径上传的宽泛能力，避免未来修改把工作区、runner 临时根或意外敏感文件集合纳入证据。Python mutation tests 与独立 C# workflow contract 固定当前 6 workflow、25 upload 的路径清单形态；真实 GitHub Artifact service 的 glob 展开、symlink 处理、文件权限、敏感信息扫描、服务端打包与下载内容仍须现场验收。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同和 Replay tuple 均保持不变；阶段结论为 **repository/local contract passed; live production acceptance pending**。

### GitHub Actions artifact upload 语义路径身份碰撞边界（Round 220，2026-08-31）

Round 219 的 raw-string 去重仍允许同一 upload 同时声明 `artifacts/evidence` 与 `artifacts/evidence/`：两种拼写不同，但去除可选尾斜杠后指向同一受审路径身份。Round 220 在祖先/后代检查前建立 trailing-slash-normalized identity set，任何规范化后重复都 fail closed；原有 exact duplicate、同根、segment、16 项和 240 字符边界保持不变。Python mutation test 固定该绕过，独立 C# workflow contract 另建 ordinal normalized set 并固定 validator 错误合同与 mutation inventory。

该静态修复不证明 GitHub hosted runner 的真实路径解析、symlink、最终归档成员或服务端打包结果。NuGet direct/transitive vulnerability audit 与 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 保持不变；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。

### Application runtime-state repository/build/publish/container exclusion boundary（Round 221，2026-08-31）

`src/CodingAgent.Api/App_Data` 是应用运行时 conversation/job 状态目录，不是源代码或发布资产。Round 221 的 pre-fix 复现确认 Web SDK 会把其中 3 个 stale JSON 原样复制到 publish output，可能把历史 prompt、错误、路径和运行信息带入包或镜像。仓库已删除这些 stale payload，并把 `**/App_Data/` 固定为 `.gitignore` 最终有效规则、把 `**/App_Data` 与 `**/App_Data/**` 固定为 `.dockerignore` 最终两个有效规则；API project 同时以 `Content`/`None` 的 `Update="App_Data\**\*"` 明确设置 `CopyToOutputDirectory="Never"` 与 `CopyToPublishDirectory="Never"`。

新增 `tools/ci/validate_runtime_state_exclusion.py` 对上述三层声明以及 source `App_Data` payload、symlink、junction、特殊文件、UTF-8/LF 和稳定 regular-file identity 全部 fail closed，并接入 authoritative lint gate；既有 NuGet restore validator 同步改为要求 `.tmp-*`/`.coding-agent-nuget-*` 保持相邻且禁止其后的任何 negation，同时允许后置的纯排除规则，避免新边界削弱 fresh-cache 合同。Python mutation tests 与独立 C# contract 固定 job-only ignore、后置 negation、缺 recursive Docker rule、缺 build/publish metadata、`Remove` 替代 `Update`、重复 MSBuild item、source payload、link 与 CRLF 等拒绝场景。真实 post-fix canary 已分别执行 Release build/publish，两个全新输出均为 `App_Data` entry `0`，canary 与临时输出均已精确清理。

本轮只证明 repository、MSBuild 和本地 Docker build-context 声明；部署必须继续把可写 runtime state 放在外部持久化存储，并现场验证真实 Docker/BuildKit context、镜像 layers、Kubernetes volume/权限、备份恢复和运行时多副本一致性。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同和 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 保持不变；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。

### Runtime instrumentation environment governance（Round 228，2026-08-31）

API 与 Worker 启动现在会 fail closed 拒绝 .NET profiler、startup hook、additional-deps/shared-store 和 OpenTelemetry auto-instrumentation/exporter 环境注入。禁止集合同时覆盖受审的精确变量与 `OTEL_DOTNET_AUTO_`、`OTEL_DOTNET_EXPERIMENTAL_` 前缀；错误只列出经 ordinal 排序、去重后的变量名，不回显路径、token 或变量值。经过审查的 `DOTNET_EnableDiagnostics`、`OTEL_EXPORTER_OTLP_COMPRESSION` 与 metric preference 配置不做 blanket deny，避免把明确合同误当成未知注入。

Kubernetes 预防边界要求 `coding-agent-config`、`coding-agent-api-config`、`coding-agent-worker-config` 三个 `envFrom` 来源都为 `immutable: true`，repository validator 与目标集群验收同时拒绝 ConfigMap data、显式 workload `env` 中的危险变量和未来前缀，既有完整 ConfigMap data digest 校验保持不变。不可变 ConfigMap 变更不得原地 patch；当前固定名称对象必须在受控发布窗口创建新的对象身份并滚动重建 Pod，且重新执行签名、digest、admission 与 target acceptance。

应用启动检查只是 defense in depth：profiler 或 startup hook 可能在 `Main` 之前已经加载，进程内 validator 只能检测并终止，不能证明外部代码从未执行。生产验收还必须检查 admission controller、托管平台 agent、service mesh、sidecar、initContainer 和节点级注入，并绑定真实 Pod spec、ConfigMap UID/resourceVersion、镜像 digest 与运行时证据。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同和 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 保持不变；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。

### Admission gate construction fail-closed boundary（Round 229，2026-08-31）

生产执行路径不再提供隐式 allow-all admission fallback。`AgentController` 与 `AgentJobsController` 必须显式注入非 nullable `IAgentSubmissionAdmissionGate`；`AgentJobManager` 缺 submission gate 时构造立即失败。Worker/Combined host 缺 `IWorkerExecutionAdmissionGate` 时同样构造失败，API-only host 只能显式使用 `DisabledWorkerExecutionAdmissionGate`，并稳定拒绝为 `worker-execution-disabled`、建议 30 秒后重试；API-only deny gate 不得被解释为 worker execution 已启用。

原有生产 `AllowAllAgentSubmissionAdmissionGate` 与 `AllowAllWorkerExecutionAdmissionGate` 已删除。开放 gate 只保留在 IntegrationTests 的 `TestAdmissionGates.OpenSubmission` 与 `TestAdmissionGates.OpenWorker`，测试 helper 必须逐处显式选择，不能通过 nullable 参数、默认值、service-locator fallback 或环境开关回流到生产。静态 validator、C# construction tests 和 Python mutation tests 固定 Controller/Manager 构造合同、API-only deny 语义以及 allow-all 类型不得重新出现。

本轮本地验证包括：focused .NET `227 total / 148 passed / 79 skipped / 0 failed`；full .NET `4,064 passed / 508 skipped / 0 failed`；full Python `1,899 tests / 35 skipped / 0 failed`；observability focused `91 passed / 0 failed`；Kubernetes target acceptance contract `88 tests / 5 skipped / 0 failed`。fresh signed locked restore、23 个 direct/transitive vulnerability reports、106/106 repository signatures、98 author signatures、23/23 lock-file byte continuity、Release build `0 warnings / 0 errors`、Replay preflight、repository hygiene 与 runtime-state exclusion 均通过。测试 skip、静态/本地 fake evidence 以及 repository manifest 检查都不能冒充真实生产现场签署。

真实 GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR、镜像 digest、集群 admission、多副本故障恢复与长期 soak 仍需绑定现场身份和证据验收。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同和 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 保持不变；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。

### Explicit worker admission composition（Round 230，2026-08-31）

`AgentJobManager` 的 `IWorkerExecutionAdmissionGate` 与 `IAgentSubmissionAdmissionGate` 现在都是 required、non-nullable、无默认值的构造参数，并在构造入口直接拒绝 null；Manager 内部不再根据 host role 或缺失依赖创建 admission fallback。API-only host 必须显式绑定精确的 `DisabledWorkerExecutionAdmissionGate.Instance`，而 Worker/Combined host 必须显式绑定 reviewed `CompositeWorkerExecutionAdmissionGate`；API 注入非 disabled gate、或 Worker/Combined 注入 disabled singleton，都会在启动构造阶段 fail closed，而不是等到领取任务后才暴露错误。

`Program.cs` 对所有 role 都注册 `IWorkerExecutionAdmissionGate`：API 分支返回 disabled singleton；Worker/Combined 分支固定组合 deployment-route 与 developer-receipt authentication gate，并在 Docker execution 时加入 Docker gate。Worker-only concrete dependencies 仍只在 worker-enabled role 注册。测试 host override 也必须遵守同一 role/gate coherence，不能用通用 open test gate 覆盖 API-only deny 合同。C# construction/host tests、静态 validator 与 13 个 Python mutation tests共同固定 required 参数、精确 singleton identity、两种 role mismatch rejection、reviewed composite 成员以及 production allow-all 类型不得回流。

本轮 corrective evidence 完整保留：首次 full .NET 因 `HostRoleEndpointTests` 的 API override 仍注入 open worker gate而出现 11 个失败，修复后 host-role focused 为 `12 passed / 0 failed`，最终 full .NET 为 Unit `2,187 passed / 4 skipped / 0 failed`、Integration `1,881 passed / 504 skipped / 0 failed`，合计 `4,068 passed / 508 skipped / 0 failed`。首次 full Python 因测试过程把 `packages.lock.json` 写回 CRLF 而触发 repository hygiene fail closed；恢复 23 个 lock 文件的 LF-only 字节并验证与基线完全一致后，最终 full Python 为 `1,906 tests / 35 skipped / 0 failed`。相关 focused .NET 为 `412 total / 331 passed / 81 skipped / 0 failed`，observability focused 为 `91 passed / 0 failed`，Kubernetes target acceptance 与 CSI lifecycle focused 合计 `126 tests / 11 skipped / 0 failed`。

fresh signed locked restore、23 个 direct/transitive vulnerability reports（0 findings）、134/134 repository signatures、126 author signatures、23/23 lock-file byte continuity、GitHub Actions actionlint/zizmor、ShellCheck、Kubernetes render/schema/security/artifact、Replay preflight、repository hygiene、runtime-state exclusion、`dotnet format --verify-no-changes` 与 Release build `0 warnings / 0 errors` 均通过。Round 229 只读 seal 也以 `103` 个 inventory files、目录实际 `105` 个只读文件、`errors=0` 完成连续性复验。

这些结果只证明 repository/local construction、composition、mutation、供应链与部署声明合同；测试 skip、静态 manifest、本地 fake evidence 和未绑定现场身份的结果都不能冒充真实 GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR、镜像 digest、集群 admission、多副本故障恢复或长期 soak 验收。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同与 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 保持不变；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。

### Worker admission decision contract（Round 231，2026-08-31）

Worker admission gate 的返回值现在在组合层与 `AgentJobManager` claim loop 两处执行同一 fail-closed 验证。null decision、空/超长（超过 96 字符）/非小写 ASCII kebab-case reason、携带非零 retry 的 accepted decision，以及 retry 小于等于零或超过 5 分钟的 denied decision，都会被规范化为固定拒绝 `runtime-gate-invalid-decision`，retry 固定为 5 秒。这样即使 custom DI gate、测试替换或未来实现返回恶意/损坏的 accepted decision，也不能绕过领取任务前的 admission 边界。

`CompositeWorkerExecutionAdmissionGate` 在消费每个 inner gate 返回值前先验证，并在构造时拒绝重复的同一 gate 实例；Manager 的第二层验证独立于 composite，防止非 composite 实现绕过合同。指标 reason normalization 显式保留 `runtime-gate-invalid-decision`，同时不暴露任意不受控 reason。C# 测试覆盖 malformed/null decision、reason 语法与长度、retry 上下界、重复 gate 实例以及 Manager 不得领取任务；静态 validator 新增 9 项 decision 合同，Python mutation suite 增至 24 项。

最终本地验证为 focused .NET `73 passed / 0 failed`，full .NET Unit `2,187 passed / 4 skipped / 0 failed`、Integration `1,887 passed / 504 skipped / 0 failed`，full Python `1,917 tests / 35 skipped / 0 failed`，Release build `0 warnings / 0 errors`。fresh signed locked restore、23 个 direct/transitive vulnerability reports（0 findings）、106/106 repository signatures、98 author signatures、23/23 lock-file byte continuity、Replay preflight、repository hygiene、runtime-state exclusion 与 NuGet restore boundary 均通过；fresh cache 中的 106 个 nupkg 还必须与 23 个 lock files 的唯一 `(id, version)` 闭包完全一致后才能封存。

这些结果只证明 repository/local decision validation、composition、claim-loop defense、mutation 与供应链合同。真实 GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR、镜像 digest、集群 admission、多副本故障恢复和长期 soak 尚未完成。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同与 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 保持不变；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。


### Bounded Worker admission check deadline（Round 232，2026-08-31）

Worker 生产执行路径现在把完整 `CompositeWorkerExecutionAdmissionGate` 包装在 process-wide single-flight 的 `BoundedWorkerExecutionAdmissionGate` 中。`AgentJobs:WorkerAdmissionCheckTimeoutSeconds` 的仓库默认值、Production 配置和 Kubernetes shared ConfigMap 均固定为 `10` 秒，启动验证只接受 `1..60`，production contract 还要求精确 `10` 且禁止 API/Worker role ConfigMap 或 workload 层覆盖。任何 composite check 超过 deadline 都固定 fail closed 为 `runtime-gate-timeout`，retry 固定为 5 秒；自定义 gate 即使在返回 `Task` 前同步阻塞，也通过线程池隔离，不能无限阻塞 claim loop 或 shutdown。

超时后 wrapper 会请求 cooperative cancellation，但只有 inner check 真正 settlement 后才清除 single-flight。忽略 cancellation 的 provider 不会令后续 poll 累积并行永久任务；所有等待者复用已经发布的 timeout denial。迟到的 accepted 结果只被观察并丢弃，不能在 deadline 之后重新授权；迟到 fault 被显式观察和记录，避免未观察异常。caller cancellation 只终止该 caller 的等待并优先于 deadline，不会取消共享 check；unexpected failure 继续映射为固定 `runtime-gate-unavailable`。日志实现或 cancellation callback 抛错也不得改变 admission 决策和清理。

C# 测试覆盖 timeout、cooperative cancellation、ignored-cancellation single-flight、late acceptance/fault、caller cancellation、同步阻塞 startup、bounded metric reason，以及 Manager 在 timeout 后 run/decision claim 均为 0、`StopAsync` 能快速完成、inner settlement 后恢复领取。静态 admission validator 与 32 个 mutation tests固定 composition、配置接线、timeout/retry、`Task.Run` 隔离、deadline wait、late observation 和 settlement-before-clear；Kubernetes validator 另固定 missing/changed/role/workload override 拒绝场景。本边界只保护尚未领取的新 lease，不撤销已领取 lease；真实 SQL latency、Kubernetes termination、外部身份、网络分区、多副本恢复和长期 soak 仍须现场验收。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同与 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 保持不变；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。
### Worker admission readiness authority parity（Round 233，2026-08-31）

Worker role 的 `/health/ready` 现在通过 `WorkerExecutionAdmissionHealthCheck` 调用最终注入的 `IWorkerExecutionAdmissionGate`，而不是重新拼装 route、Docker 或 developer-receipt 等部分依赖。health check 对最终 decision 再执行 `WorkerExecutionAdmissionDecision.FailClosedIfInvalid`；只有经过验证的 accepted decision 能返回 Healthy，timeout、malformed/null、任意 denial 和 unexpected failure 都固定返回低敏 Unhealthy，caller cancellation 原样传播。该 check 只在 Worker/Combined role 注册为 `worker-execution-admission`，因此 readiness 与 claim loop 使用同一最终 authority，API-only role 不伪造 Worker 可执行性。

Round 233 本地基线为 focused .NET `148 passed`、Unit `2,187 passed / 4 skipped`、Integration `1,908 passed / 504 skipped`、Python `1,934 passed / 35 skipped`、admission mutation `37/37`、Release build `0 warnings / 0 errors`。sealed artifact `artifacts/worker-admission-readiness-authority-parity-round-233` 的 inventory 为 73，目录文件 75，全部只读，aggregate SHA-256 为 `c1e09226572e4c371e61345a923a7a867d235c681252d0d3281a1fcdc33f7496`。这些证据仍不替代真实 kubelet、SQL、Docker、网络和多副本 Worker 现场验收。

### Shutdown readiness fencing（Round 234，2026-08-31）

`AgentReadinessCoordinator` 现在把 `.NET Host ApplicationStopping` 作为 readiness 最终发布的永久线性化 fence。停止信号后不再启动新的 physical aggregate；已经在等待 shared flight 的请求在返回前再次检查 fence；在途 flight 立即发布固定低敏 `Unhealthy`，并请求 cooperative cancellation。若某个 check 忽略 cancellation，process-wide slot 仍保留到真实 settlement，防止停机期间重复发起依赖调用；迟到的 Healthy 结果在 `_flightSync` 下被覆盖，不能让 `/health/ready` 从 503 复活。

HTTP 合同保持 no-store/no-cache/no-transform，固定描述为 `Application is stopping and readiness admission is closed.`，不暴露异常、租户、SQL、Docker 或动态停机原因。caller cancellation 仍只取消该 waiter；liveness 继续独立。telemetry 复用既有低基数 outcome `unhealthy`，不引入 `stopping` 新标签值。生产构造路径必须绑定 `IHostApplicationLifetime.ApplicationStopping`，静态 admission validator 与 mutation tests 固定 lifecycle registration、新 flight admission、queued-start fence、post-await fence、locked publication、physical cancellation 和 dispose cleanup。

NuGet direct/transitive vulnerability audit、既有 fail-closed 合同与 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 保持不变。真实 GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR、Ingress/LB endpoint removal、SIGTERM 时序、不合作 health check、镜像 digest、多副本故障恢复与 soak 尚未现场验收；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。

### Production hardening Round 235: bounded readiness waiters (2026-08-31)

`AgentReadinessCoordinator` now admits at most 64 concurrent callers to the one shared physical readiness aggregate in Production. A caller above that cap does not queue, does not start another dependency aggregate, and receives an immediate fixed low-sensitivity `Unhealthy` report (`Readiness request capacity is exhausted.`), which the HTTP readiness endpoints publish as `503`. Caller cancellation releases only that caller's waiter permit and still does not cancel the shared aggregate. Application stopping remains the higher-priority permanent readiness fence.

The production ConfigMap fixes `AgentReadiness__MaximumConcurrentWaiters=64`; role ConfigMaps and workload environment overrides remain forbidden. `coding_agent.readiness.waiters.active` reports current admitted waiters and `coding_agent.readiness.waiters.rejected` counts capacity rejection without tenant, route, host, exception, or configured-limit labels. The existing physical single-flight, six-second hard deadline, retained non-cooperative execution, late-result suppression, and Replay tuple are unchanged.

Stage conclusion: **repository/local contract passed; live production acceptance pending**


## Round 239: API failure-domain availability contract（2026-09-01）

Production API 由唯一的 `autoscaling/v2` `coding-agent-api` HPA 持有副本数，范围固定为 `minReplicas=2`、`maxReplicas=8`；`api-deployment.yaml` 必须省略 `spec.replicas`，避免 declarative re-apply 重置 live scale subresource。API Pod 通过 `topology.kubernetes.io/zone` 与 `kubernetes.io/hostname` 两个 `topologySpreadConstraints` 同时执行 `maxSkew=1`、`minDomains=2`、`whenUnsatisfiable=DoNotSchedule`。当第二个 zone 或 node 不可用时，调度必须 fail closed，让替代副本保持 `Pending`，不得为了表面 replica 数量把 public/operator endpoint 静默共置到同一故障域。HPA ownership、`RollingUpdate(maxSurge=1,maxUnavailable=0)`、`minReadySeconds=15`、`progressDeadlineSeconds=900` 以及 API `PodDisruptionBudget(minAvailable=1, unhealthyPodEvictionPolicy=AlwaysAllow)` 被统一绑定到 `deploy/kubernetes/api-failure-domain-availability-policy.json` v2。

新增 `tools/ci/validate_api_failure_domain_availability_policy.py` 及 mutation tests，生产 CI 与 release gate 都拒绝 topology key、`minDomains`、hard scheduling、HPA target/min/max、Deployment 重新声明 `spec.replicas`、rollout/PDB、live evidence schema、文档或 gate wiring 漂移。这个合同只控制 scheduler admission 和 voluntary eviction；不能证明真实 provider、CNI、Ingress/LB、SQL、应用进程或容量余量能承受故障。真实集群仍必须保存 node/zone、Pod/EndpointSlice、PDB、rollout、流量和 backend removal 时间线，并完成单 Pod、单 node、单 zone 与域不足 Pending 演练。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同和 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 保持不变；阶段结论仍为 **repository/local contract passed; live production acceptance pending**。

## Round 240: Namespace resource governance contract（2026-09-01）

`deploy/kubernetes/namespace-resource-governance.yaml` now installs one reviewed `ResourceQuota` and one `LimitRange` immediately after the namespace. The quota bounds aggregate CPU, memory, ephemeral storage, PVC storage, Pod/controller/config/secret/service counts, and fixes `services.nodeports=0` plus `services.loadbalancers=0` so an unreviewed Service cannot bypass the ClusterIP exposure path. It admits the three-Pod API rolling surge, one durable Worker, one migration Pod, a two-claim 200Gi workspace replacement window, and limited operational headroom; the validator recomputes effective init/native-sidecar/application-container resources and requires at least 10% aggregate headroom.

The `LimitRange` supplies defensive defaults and min/max/ratio boundaries, but defaults are not repository authority: every API, Worker, and migration init/application container must still declare positive `cpu`, `memory`, and `ephemeral-storage` requests and limits. Quota exhaustion is fail closed; do not delete or temporarily increase the quota to force rollout, migration, Secret rotation, diagnosis, or recovery. A platform-injected ResourceQuota/LimitRange must be detected and reconciled explicitly. Real API-server admission, scheduler placement, ReplicaSet surge, Secret generation overlap, PVC replacement, denied NodePort/LoadBalancer creation, and quota-exhaustion behavior remain live acceptance work. **repository/local contract passed; live production acceptance pending**.

## Round 241: Namespace quota saturation and drift alert contract（2026-09-01）

Production namespace admission is now paired with a fail-closed, backend-neutral alert policy in `deploy/observability/namespace-resource-governance-alert-policy.json`. The policy binds the stable kube-state-metrics `kube_resourcequota` source to the exact canonical ResourceQuota identity and hard values, reduces duplicate scrape series before joining `used` and `hard`, raises sustained warning at 80%, critical at 90%, full/exceeded critical conditions, detects hard-value/protected-state drift, and treats missing telemetry after 180 seconds as `not-healthy`.

Zero-hard `services.nodeports`/`services.loadbalancers` and the canonical ResourceQuota/LimitRange object counts use exact checks rather than invalid ratios. Backend adapters must pin kube-state-metrics identity/configuration, normalize resource quantities, self-monitor alerting and notification delivery, and prove synthetic warning/critical/full/exceeded/drift/silence cases. Alerts cannot delete, patch, or raise quota, and `status.used` is neither infrastructure-capacity proof nor an admission receipt. **repository/local contract passed; live production acceptance pending**

## Round 242: Namespace governance live acceptance evidence contract（2026-09-01）

`deploy/kubernetes/namespace-resource-governance-live-acceptance-policy.json` and `tools/ci/validate_namespace_resource_governance_live_acceptance.py` now define a fail-closed, low-sensitivity evidence boundary for real Namespace governance acceptance. Repository CI validates the contract only; a protected external runner must supply `namespace-resource-governance-live-evidence.json`, its exact SHA-256 sidecar, and external expectations for the API-server digest, kube-system/Namespace/ResourceQuota/LimitRange UIDs, source commit, and change binding.

The artifact must bind canonical ResourceQuota `spec.hard` and `status.hard`, complete `status.used`, the exact LimitRange, stable object UID/generation/spec digests, all eight API-server admission scenarios, and all eleven synthetic alert-backend faults. It rejects quota bypass or mutation, repository fixtures, missing cleanup, unpinned kube-state-metrics, unhealthy alert-engine self-monitoring, non-independent notification routing, raw credentials or audit identities, self-approved custody, and incomplete evidence. Metric alerts remain distinct from API-server denial receipts. **repository/local contract passed; live production acceptance pending**

## Round 243: Egress proxy live acceptance evidence contract（2026-09-01）

`deploy/kubernetes/egress-proxy-live-acceptance-policy.json` and `tools/ci/validate_egress_proxy_live_acceptance.py` define the fail-closed production evidence boundary for the explicit model CONNECT proxy. Repository validation checks the fixed Worker endpoint, `RequireEgressProxy`, exact Namespace+Pod selector and `3128/TCP`; it does not treat a NetworkPolicy object as CNI enforcement proof. A protected external runner must publish `egress-proxy-live-evidence.json` plus its exact SHA-256 sidecar and independently supplied external expectations for cluster/object UIDs, source/change identity, provider allowlist, workload identity policy, and proxy configuration/capacity policy.

Live acceptance requires a digest-pinned, restricted, multi-zone Deployment with at least two ready replicas, ClusterIP Service, ready EndpointSlice and `minAvailable: 1` PDB; transparent platform mTLS workload identity; approved CONNECT and provider TLS without interception; denial of unknown/lookalike/IP/private/metadata/non-443/non-CONNECT/malformed/rebinding/unauthorized/direct/credential-injection cases; bounded pod-loss, total-outage, saturation, reload and identity-rotation behavior; and independently notified synthetic proxy alerts. Raw authorities, workload identities, credentials, certificates, audit IDs, paths, queries, bodies and free-form messages are forbidden. **repository/local contract passed; live production acceptance pending**

## Round 244: API failure-domain live acceptance evidence contract（2026-09-01）

Round 239 的 hard topology-spread 与 PDB repository contract 现在有独立的 protected-environment evidence schema：`deploy/kubernetes/api-failure-domain-live-acceptance-policy.json`。`tools/ci/validate_api_failure_domain_live_acceptance.py` 默认验证 repository policy、源 policy、双 workflow 与文档；只有显式提供 evidence directory 和全部外部 expectation 时，才会验证真实现场证据。目标 cluster/API server、namespace、Deployment、public/operator Service、PDB、source/change、manifest bundle 与 traffic-entrypoint policy 必须由受保护 runner 外部传入，不能从 repository fixture 推导。

现场 acceptance 必须证明两个 ready API Pod 分布于两个 node 和两个 zone，两个 Service 的 EndpointSlice 均有两个 ready/serving endpoint，PDB 状态与 digest-pinned image 一致；还必须执行 rolling update、pod termination、node loss、zone loss、voluntary drain、第二故障域缺失以及 ingress/load-balancer endpoint removal 八个场景。连续性场景要求 public/operator probe 均成功、`failedRequests=0`、无 zero-ready-endpoint gap；第二故障域缺失必须观察到 replacement `Pending` 且禁止 co-location。六个 alert fault 必须由 pinned/self-monitored backend 和独立 notification route 给出 receipt。证据仅允许低敏 digest/UID/count/timestamp，采用严格 JSON、exact LF SHA-256 sidecar、独立 approver、365 天 retention，repository fixture 明确禁止充当生产证据。

本轮只闭合 repository-side live-evidence contract，不代表已在真实 provider、CNI、Ingress/LB、SQL、OIDC、Sigstore、GHCR 或告警后端完成验收。Stage conclusion: **repository/local contract passed; live production acceptance pending**

## Round 245 — SQL HA/DR live acceptance

Round 245 adds `deploy/sql/sql-ha-dr-live-acceptance-policy.json` and the fail-closed validator `tools/ci/validate_sql_ha_dr_live_acceptance.py`. The repository and release workflows now require the policy contract, while a protected external run may additionally submit `sql-ha-dr-live-evidence.json` plus its exact LF SHA-256 sidecar.

The evidence is provider-neutral across SQL Server availability groups and zone-redundant managed SQL, but it is not semantics-neutral: it binds the target, provider control plane, SQL endpoint, database GUID, source/change, schema, runtime-principal, HA, backup/PITR, encryption-recovery policies, and released image. It proves one fenced writable primary across at least two failure domains, planned and abrupt failover, fresh and pooled connection recovery, explicit unknown-outcome reconciliation with no automatic replay, lease/project-lock/ledger invariants, failback, checksum backup, actual isolated full and point-in-time restores, `DBCC CHECKDB`, encryption-key recovery, and independently delivered alert faults. `RESTORE VERIFYONLY` alone cannot satisfy restore acceptance.

Repository fixtures cannot satisfy production custody, raw connection strings/endpoints/credentials/backup paths/queries/keys/certificates are forbidden, and an independent approver plus at least 365-day retention is required. The Replay tuple remains unchanged. Until the protected SQL/provider and cross-system evidence is captured and approved, maturity remains **repository/local contract passed; live production acceptance pending**.

## Round 246 — production SQL client connection contract

Production API and Worker startup now validates the effective runtime SQL connection strings before
`builder.Build()` creates the root service provider. The main connection must use the exact process
identity `CodingAgent.Api` or `CodingAgent.Worker`; the API's independent command-approval identity
must use `CodingAgent.CommandApprovalOperator`. Validation failures report only the configuration key
and rejected property, never endpoint, database, user, password, token, or provider exception text.

Every production runtime/operator connection string must explicitly set:

- `Encrypt=True` (or `Mandatory`/`Strict`) and `TrustServerCertificate=False`;
- `Connect Timeout=5..30`, `Connect Retry Count=0`, `MultiSubnetFailover=True`, and
  `ApplicationIntent=ReadWrite`;
- `Pooling=True`, `Min Pool Size=0`, `Max Pool Size=1..200`, and
  `Load Balance Timeout=60..1800`;
- `Multiple Active Result Sets=False`, `Enlist=False`, and `Persist Security Info=False`;
- the exact role-specific `Application Name` above.

`AttachDbFilename`, `User Instance=True`, and `Failover Partner` are rejected. Use the reviewed HA
listener endpoint instead of client-side database mirroring. `Connect Retry Count=0` is deliberate:
Microsoft.Data.SqlClient otherwise attempts idle-connection recovery by default, but this agent has
session-scoped application locks, explicit transactions, and unknown-commit-outcome boundaries that
must surface connection loss rather than transparently crossing to a new session. Fresh connection
and pool recovery remain part of the Round 245 live HA/DR acceptance plan; mutation replay after an
ambiguous commit remains forbidden.

The source-mutation lock still derives its own dedicated non-pooled connection and now also forces
`ConnectRetryCount=0`, independent of the base runtime profile. The Kubernetes Secret example carries
the complete canonical profile, but operators must still run real target SQL listener/failover, pooled
connection recovery, network-partition, ambiguous-commit, backup/restore, and least-privilege tests.
Current status: **repository/local contract passed; live production acceptance pending**.

Primary references: Microsoft.Data.SqlClient
[`ConnectRetryCount`](https://learn.microsoft.com/dotnet/api/microsoft.data.sqlclient.sqlconnectionstringbuilder.connectretrycount),
[SQL Server HA/DR client support](https://learn.microsoft.com/sql/connect/ado-net/sql/sqlclient-support-high-availability-disaster-recovery),
and [SQL Server availability-group listener connectivity](https://learn.microsoft.com/sql/database-engine/availability-groups/windows/listeners-client-connectivity-application-failover).

### SQL deadlock retry observability (Round 247)

The fail-closed runtime and backend-neutral alert contract are documented in `deploy/observability/sql-deadlock-retry-alert-policy.json` and enforced by `tools/ci/validate_sql_deadlock_observability_policy.py`. Only deadlock victim 1205 is retried; metrics use fixed component/attempt dimensions, telemetry failures cannot replace retry outcomes, and any exhaustion is critical. These metrics never authorize replay: an unknown commit outcome requires authoritative reconciliation and must never be automatically replayed. **repository/local contract passed; live production acceptance pending**.

### Authoritative reaper telemetry isolation

Command-approval expiry and retained Git reference reapers now emit only the finite outcomes and reviewed SQL error numbers in `deploy/observability/reaper-outcome-alert-policy.json`. Synchronous `MeterListener` failures are contained per recording call, so telemetry cannot stop later batch candidates or replace SQL/Git durable authority. The repository validator and mutation tests pin both wrappers, both runtime call sites, alert semantics, workflow gates, tag allowlists, and the runbook. Backend translation, independent notification, stale-series behavior, and live synthetic-fault receipts remain required: **repository/local contract passed; live production acceptance pending**.


### Durable command lifecycle telemetry hardening (Round 251)

`deploy/observability/durable-command-lifecycle-alert-policy.json` pins the exact reconciliation/external-cleanup instruments, finite outcomes, alert severity/windows, and missing-telemetry behavior. Runtime publication is failure-isolated: a hostile synchronous metric observer cannot replace an authoritative verified receipt or durable reconciliation result. Backend mapping, live Docker cleanup, alert delivery, and operator response remain **repository/local contract passed; live production acceptance pending**.

### Durable lease-loss telemetry failure isolation (Round 253)

Lease-loss publication now crosses `AgentDiagnostics.TryRecordLeaseLoss()`: the instrument is private, attribute-free, and a synchronous hostile `MeterListener` cannot replace authoritative fencing semantics, terminate a recovery loop, skip stale-execution cancellation, or block the cancellation-reconciliation cache CAS. The integration regression proves that a different durable generation still cancels and clears the stale lease and replaces the local projection when the observer throws. `deploy/observability/durable-lease-loss-alert-policy.json` fixes API/Worker scope, cumulative OTLP identity, silence as `not-healthy`, and critical correlation with terminal `reason=lease-rejected` eviction. **repository/local contract passed; live production acceptance pending**

### Job-run completion telemetry isolation (Round 254)

Terminal Worker settlement now releases its authoritative admission slot before invoking observer-facing Activity or metric code. `AgentDiagnostics.TryRecordJobRunCompletion` accepts only the fixed `AgentJobStatus` set and finite non-negative elapsed time, then independently contains failures from the duration histogram and completion counter. A hostile-listener regression proves both callbacks are attempted, the exception does not escape, `SlotHeld` clears, and capacity can be reacquired. The backend-neutral contract is `deploy/observability/job-run-completion-alert-policy.json`. **repository/local contract passed; live production acceptance pending**.

### Queue-wait telemetry isolation (Round 255)

Worker queue-wait publication now uses the private, non-throwing `AgentDiagnostics.TryRecordQueueWait` boundary while preserving the existing `coding_agent.queue.wait` histogram, `ms` unit, and boolean `lease` tag. A hostile synchronous `MeterListener` regression invokes the real managed-execution path on an already-terminal claim and proves the observer exception cannot escape, strand `SlotHeld`, leak `_admissionSlots`, or block reacquisition. Invalid, non-finite, and negative elapsed values publish nothing. The backend-neutral contract is `deploy/observability/queue-wait-alert-policy.json`. **repository/local contract passed; live production acceptance pending**.

## Round 256 — job-submission telemetry isolation (2026-09-01)

`AgentJobManager.CreateAsync` no longer publishes `coding_agent.jobs.created` or `coding_agent.job_submission.local_admission_unavailable` through public instruments. `AgentDiagnostics` now owns private counters and validates the exact `storage=durable|local` domain before entering non-throwing observer boundaries. A synchronous hostile `MeterListener` after a committed create therefore cannot enter submission rollback, remove the exact cache projection, release the coordinated local admission slot, orphan a persisted local job without its queue signal, or replace the stable queue-full response for admission divergence.

The backend-neutral contract is `deploy/observability/job-submission-alert-policy.json`. It pins cumulative OTLP identities, `{job}`/`{submission}` units, sole `storage` cardinality, an attribute-free divergence counter, fail-closed silence, and a critical divergence alert. Durable/local store state, idempotency state, cache publication, queue signal, and admission ownership remain authoritative; telemetry is not a receipt or repair authority. Repository hostile-listener tests and mutation validation do not replace live GitHub, Azure, Kubernetes, SQL, OIDC, Sigstore, GHCR, Collector/backend, or notification acceptance. **repository/local contract passed; live production acceptance pending**.

## Round 257 — run-recovery telemetry observer isolation (2026-09-01)

Run-finalization recovery, terminal RunAttempt reconciliation, and snapshot-persistence-failure counters are now private behind fixed-domain, non-throwing publication boundaries. Recovery scheduling is observed only after its authoritative recovery snapshot commits; terminal reconciliation is observed only after the terminal progress/snapshot commits. Persistence-failure and recovery-reason measurements are attempted independently, and a hostile synchronous `MeterListener` cannot replace `RunAttemptFinalizationSnapshotPersistenceException` / `RunAttemptTerminalSnapshotPersistenceException`, block fencing takeover, or cause Orchestrator replay. Allowed status values are exactly `Succeeded|Failed|ManualRecovery|Cancelled`, stages are `finalization|terminal`, and the only optional recovery reason is `snapshot_persistence`.

The backend-neutral contract is `deploy/observability/run-recovery-alert-policy.json`, enforced by `tools/ci/validate_run_recovery_observability_policy.py` and mutation tests. Durable RunAttempt state, frozen target, fencing lease, Job snapshot, and persisted progress remain authoritative; metrics never authorize replay or recovery completion. Repository hostile-listener tests do not replace live GitHub, Azure, Kubernetes, SQL, OIDC, Sigstore, GHCR, Collector/backend, or notification acceptance. **repository/local contract passed; live production acceptance pending**.

## PR dependency vulnerability gate (Round 259)

As of 2026-09-01, `production-ci.yml` includes a PR-only, read-only GitHub Dependency Review job. It pins `actions/dependency-review-action` to an immutable commit, blocks vulnerable additions from `low` severity upward across `unknown`, `runtime`, and `development` scopes, disables warning-only/error-suppression behavior, grants no pull-request write permission, and never checks out or executes pull-request code. `tools/ci/validate_github_dependency_review_contract.py` is invoked by both the workflow quality gate and the release production validator; mutation tests reject permission, event, action identity, severity, scope, exception, retry, comment, token, and execution drift. Organization/legal approval for an exact license allow/deny policy remains outstanding, so license checking is explicitly not claimed as accepted. See `docs/github-dependency-review.md`.

Status: **repository/local contract passed; live production acceptance pending**

### GitHub merge queue aggregate required-check contract (Round 261)

As of 2026-09-01, `production-ci.yml` listens to exact `merge_group/checks_requested` and exposes only one stable required-check name: `Repository production gate`. The five-minute, empty-permission aggregate job always evaluates upstream results without checkout, actions, or network access. It requires repository validation success for every supported event, additionally requires Dependency Review success on `pull_request`, and requires that PR-only job to be exactly `skipped` on `push`, `merge_group`, and `workflow_dispatch`; unknown events/results and failed, cancelled, or skipped validation fail closed. The 75-minute `test-build-scan` job is now the non-required `Repository production validation` job, while Dependency Review remains strictly PR-only. Real rulesets must require only the aggregate check, not the event-incompatible PR-only display check. Event-aware concurrency, NuGet direct/transitive audit, and the Replay tuple are unchanged. Validators, mutation tests, release bridge, lint Gate, and C# hash contract reject drift. Real GitHub ruleset/check identity, queue admission, cancellation, requeue, and negative-canary behavior remain live acceptance work. See `docs/github-merge-queue.md`. **repository/local contract passed; live production acceptance pending**.

### Repository-wide required-check name isolation (Round 262)

The merge-queue validator now treats every `.github/workflows/*.yml` and `*.yaml` file as part of the required-check naming authority rather than inspecting `production-ci.yml` alone. It accepts only canonical regular UTF-8/LF workflow files and static job display names, counts the six workflow files and 23 jobs, resolves omitted job names to their job IDs, and proves that only `production-ci.yml:repository-production-gate` owns `Repository production gate`. Dynamic expressions, ambiguous YAML scalars, duplicate job-level `name` keys, Unicode-escaped aliases of the protected name, and symlinked workflow authorities fail closed. Step names do not participate in required-check identity. Python mutations and an independent C# repository mirror pin the same boundary. Real GitHub check-suite/App identity and ruleset behavior still require live evidence. **repository/local contract passed; live production acceptance pending**.

### Verified GitHub workflow-tool download and extraction boundary (Round 263)

The GitHub Actions quality gate now constrains both the initial URL and every curl redirect to HTTPS with `--proto '=https'` and `--proto-redir '=https'`. Pinned actionlint and zizmor archive SHA-256 verification still occurs before extraction. The archives are no longer passed directly to `tar` or `unzip`; `tools/ci/extract_verified_tool_archive.py` validates the complete member table first, rejects absolute/traversal/non-portable paths, duplicate or case-colliding names, encrypted ZIP members, symlinks, hardlinks, devices, FIFOs, unexpected file types, hardlinked input archives, pre-existing destinations, missing/duplicate expected binaries, and bounded entry/member/expanded sizes. It writes only regular files with exclusive creation and sanitized permissions, removes partial destinations on failure, and requires the exact expected actionlint/zizmor binary member.

The extractor source is SHA-256 locked by the Ubuntu/toolchain contract, wired before tool execution, covered by functional archive mutations and an independent C# mirror, and exercised against the real pinned Windows release archives. This reduces CI tool-bootstrap archive risk but does not prove GitHub release hosting, runner networking, DNS/TLS trust, upstream account security, or live protected-environment behavior. NuGet direct/transitive vulnerability audit, existing fail-closed contracts, and Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` remain unchanged. **repository/local contract passed; live production acceptance pending**.

### Verified ShellCheck archive extraction boundary (Round 264)

The shell-script quality gate now applies the same fail-closed archive policy to the pinned ShellCheck 0.11.0 bootstrap. Linux `tar.xz` and Windows ZIP downloads restrict both the initial request and redirects to HTTPS, verify the reviewed release checksum, verify the local extractor source SHA-256, and bind extraction to exactly `shellcheck-v0.11.0/shellcheck` or `shellcheck.exe`. Direct `tar`/`unzip` extraction is forbidden. The shared extractor now supports `tar-xz` without weakening traversal, link/special-file, collision, expected-member, size, destination, or cleanup controls; dedicated XZ tests exercise both the valid path and malicious member tables.

This repository boundary does not prove the GitHub release account, hosted runner image, DNS/TLS/proxy path, or live protected workflow custody. NuGet direct/transitive vulnerability audit, existing fail-closed contracts, and Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` remain unchanged. **repository/local contract passed; live production acceptance pending**.
### Verified Trivy bootstrap and no-checkout tooling custody (Round 265)

All five production Trivy consumers now use one SHA-256-locked installer instead of running `tar` after an archive checksum. `tools/ci/install_verified_trivy.sh` pins Trivy 0.72.0, the release archive digest, the extracted binary digest, and the exact 168,431,778-byte binary size; restricts the initial download and redirects to HTTPS/TLS 1.2; applies bounded retries/timeouts; verifies the shared extractor digest; and installs only into a run/attempt-isolated `${RUNNER_TEMP}` directory exposed through `${GITHUB_PATH}`. The shared extractor retains its 128 MiB default member limit. Only an explicitly supplied `--expected-member-size`, bounded by a separate 256 MiB ceiling and checked for exact equality, may admit the larger reviewed Trivy member; other archive members do not inherit that exception. Raw Trivy `tar`/`unzip`, `/usr/local/bin` mutation, `sudo`, and unchecked preinstalled binaries are prohibited.

Three checkout jobs invoke the repository installer directly. The release signing job and Azure verifier comparison job intentionally remain no-checkout boundaries: an upstream checkout job uploads only the installer and extractor as a one-day immutable artifact, exposes the action-returned artifact ID and digest, and the consumer downloads by ID with `digest-mismatch: error` into `${RUNNER_TEMP}`. Before execution, the consumer requires the exact two-file set, reviewed SHA-256 values, regular non-symlink single-link files, and a 131,072-byte per-file ceiling. `tools/ci/validate_trivy_install_contract.py`, 15 mutation tests, workflow self-validation, and an independent C# hash-backed mirror preserve the five-consumer inventory and custody rules.

This closes a repository/local bootstrap path; it does not prove the Trivy GitHub release account, hosted-runner image, DNS/TLS/proxy path, GitHub Artifact service digest/retention/access behavior, protected environments, OIDC/Sigstore, GHCR, Azure, Kubernetes, or SQL acceptance. NuGet direct/transitive vulnerability audit, existing fail-closed contracts, and Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` remain unchanged. **repository/local contract passed; live production acceptance pending**.

## Round 267: HPA-aware API failure-domain live acceptance convergence

The protected-cluster failure-domain evidence contract is now replica-count aware instead of treating the HPA floor as a fixed two-Pod deployment. Policy and evidence schemas are v2. A live invocation must add the externally pinned `--expected-hpa-uid` and capture a non-stale HPA generation/status with the reviewed 2-8 bounds, equal `currentReplicas` and `desiredReplicas`, `AbleToScale=True`, `ScalingActive=True`, and a known `ScalingLimited` state. The same baseline must match the Deployment scale and status, ready Pod inventory, both Service EndpointSlice ready/serving counts, PDB `currentHealthy`/`expectedPods`, and every scenario's before/after endpoint count.

Two and eight replicas are valid boundaries, and any converged count between them is valid. Ready Pods must remain unique and span at least two node UIDs and two zone digests; scaling above two may place multiple Pods on either domain while preserving that minimum coverage. PDB status must be current and satisfy `minAvailable=1`, `desiredHealthy=1`, and `disruptionsAllowed=replicas-1`. The steady-placement scenario must retain the full baseline; fault scenarios may observe any minimum at or above one, but zero endpoints, failed probes, stale controller status, replica disagreement, and scenario-baseline drift fail closed. Historical Round 244 described the then-fixed two-Pod fixture and is retained as history; this section is authoritative for new evidence.

This repository/local contract does not prove production metrics-pipeline durability, autoscaling under load, provider placement, CNI/Ingress/load-balancer convergence, SQL survivability, or alert delivery. **repository/local contract passed; live production acceptance pending**

## Round 268: protected HPA elasticity acceptance

The API availability contract now requires a controlled HPA elasticity exercise from a protected external runner. A non-zero digest-pinned load-generator image and a SHA-256-bound Kubernetes Metrics API identity must accompany three converged observations: baseline, scale-up, and recovered. Every phase binds the HPA UID and generation and requires agreement among HPA current/desired replicas, Deployment spec/ready replicas, both public and operator Service ready endpoints, and PDB expected/current healthy Pods.

CPU must cross the 65% HPA target, scale-up must complete within 600 seconds without using `ScalingLimited=True` or exceeding seven replicas, and removal of load must honor at least 600 seconds of stabilization while returning to the original 2-6 replica baseline within 1,200 seconds. Both traffic surfaces require at least 100 successful requests, zero failed requests, and no zero-ready-endpoint gap. Timeline, load-generator, cleanup, metrics identity, custody, and policy digests are fail-closed evidence. Repository fixtures test only the schema and rejection rules; they cannot satisfy live acceptance.

The Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. Sustained capacity, a real metrics backend, provider scheduler/CNI behavior, ingress/load-balancer convergence, SQL dependencies, protected GitHub/Azure/Kubernetes/OIDC/Sigstore/GHCR custody, and independent alert delivery still require live evidence. **repository/local contract passed; live production acceptance pending**

## Round 269: protected HPA Metrics API outage acceptance

The API availability evidence contract now includes a separate fail-closed Metrics API outage exercise after a successful controlled scale-up. The runner must remove load before fault injection, then observe 660-900 seconds with the CPU sample absent rather than stale, the HPA UID/generation unchanged, `AbleToScale=True`, `ScalingActive=False` with reason `FailedGetResourceMetric`, `ScalingLimited=False`, and no reduction from the scaled replica or public/operator endpoint count. Protected outage-wide minima for HPA current/desired replicas, Deployment spec/ready replicas, and each Service endpoint surface must all equal the successful scale-up count, closing the gap where a single recovered snapshot could hide a transient decrease. Each traffic surface requires at least 100 successes, zero failures, and no ready-endpoint gap.

After the Metrics API is restored, a fresh complete CPU sample must return within 300 seconds while the scaled count is still held. Scale-down may occur only after a new 600-second post-recovery stabilization interval and must return to the original two-through-six replica baseline. Injection, outage observation, recovery, traffic, cleanup, alert-backend, independent notification, policy, and custody receipts are all required; repository fixtures have no live acceptance authority.

The Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. This contract does not prove the real Metrics API, alert backend, Kubernetes/provider path, GitHub/Azure/OIDC/Sigstore/GHCR custody, load balancer, or SQL dependency until protected evidence is independently approved. **repository/local contract passed; live production acceptance pending**
## Round 270: API-server-observed HPA spec binding

Round 270 closes the admission/runtime-drift gap left by a repository manifest digest. The v5 availability and live-evidence contracts require the protected runner to read the `coding-agent-api` HPA back from the Kubernetes API server and include the exact low-sensitivity `spec` fields for `scaleTargetRef`, replica bounds, CPU target, and both scaling behaviors. The validator canonicalizes that object with `json-sort-keys-compact-utf8-v1`, recomputes SHA-256, compares it with an independently supplied protected expectation, and requires the same HPA UID, generation, and observation timestamp plus a protected API receipt.

A matching manifest bundle is no longer enough: a mutating admission webhook, defaulting surprise, emergency edit, or GitOps drift that changes the runtime target, metric, stabilization window, select policy, or rate policy fails closed. Mutation tests cover opt-out, omitted external expectation, missing snapshot, field drift, digest drift, missing receipt, generation drift, and timestamp drift. Repository fixtures remain non-authoritative.

**Maturity:** repository/local contract passed; live production acceptance pending.

## Round 271: topology-spread eligible-domain and rollout-revision isolation

The API Deployment now makes Kubernetes topology-spread eligibility explicit on both the zone and hostname constraints. `nodeAffinityPolicy: Honor` restricts eligible domains to nodes admitted by the Pod node selector and affinity, while `nodeTaintsPolicy: Honor` prevents an untolerated tainted node from being counted as usable capacity. Both constraints also use `matchLabelKeys: [pod-template-hash]`, so a rolling update evaluates the incoming ReplicaSet revision independently instead of allowing old and new revisions to distort each other's skew calculation.

The reviewed availability policy is version 6 and the fail-closed validator pins these fields in both policy JSON and the Deployment YAML. New mutations reject affinity/taint opt-out, missing revision isolation, and a substituted revision key. This closes a repository scheduling-semantics gap, but it does not prove that a target API server accepted the fields, that provider admission left them unchanged, that nodes carry correct zone labels and taints, or that a live scheduler maintained the intended placement. **repository/local contract passed; live production acceptance pending**


### GitHub Dependency Review fail-closed license admission (Round 272)

As of 2026-09-02, the PR-only `Reject vulnerable dependency additions` job retains its stable display identity while adding exact technical license admission. The pinned Dependency Review action now enables `license-check` with ordered allowlist `Apache-2.0, MIT`; no deny list, per-package exception, GHSA exception, or external config is accepted. Because pinned v5 reports `unlicensed`/`NOASSERTION` without failing, an exact trusted Python guard consumes `invalid-license-changes` through an environment binding and rejects missing, malformed, oversized, schema-drifted, non-array, or any non-empty `unlicensed`, `unresolved`, or `forbidden` result. It does not checkout or execute PR files. Executable guard tests, mutation tests, the workflow validator, release bridge, and C# hash mirror pin the behavior. The rule is a repository technical control, not a legal opinion; live GitHub canaries, Dependency Graph/ruleset enforcement, organization/legal approval, existing-inventory review, and exception governance remain pending. **repository/local contract passed; live production acceptance pending**.

## Round 273: duplicate-member-safe dependency license admission

The trusted post-Dependency-Review parser now rejects duplicate JSON object members through an exact `object_pairs_hook` before it accepts an empty `unlicensed`/`unresolved`/`forbidden` result. This closes the ambiguity where normal last-value-wins decoding could hide a populated category behind a repeated empty member. Negative executable tests cover all three categories without echoing untrusted payload content, and validator/C# hash contracts pin the reviewed job bytes.

No PR content is checked out or executed, the technical allowlist remains exactly `Apache-2.0, MIT`, and existing NuGet vulnerability and Replay contracts are unchanged. Live GitHub ruleset, Dependency Graph, legal-governance, and canary evidence remain external. **repository/local contract passed; live production acceptance pending**

### Dependency Review producer/consumer trust isolation (Round 274)

As of 2026-09-02, the immutable Dependency Review action and the fail-closed license parser no longer share a job. The read-only producer exports only `invalid-license-changes`; a fresh five-minute consumer job has empty permissions, no actions or checkout, binds only the producer job output, clears Bash startup-file variables, uses absolute tool paths, and executes Python with `-I -S`. The stable aggregate Gate requires both dependency jobs to succeed on pull requests and both to be skipped on non-PR events. Validators, mutations, release bridging, and C# digest mirrors reject trust-domain collapse or result-matrix weakening. **repository/local contract passed; live production acceptance pending**

## Round 275: canonical Dependabot policy authority

As of 2026-09-02, `.github/dependabot.yml` is a fail-closed repository and release authority rather than an unvalidated advisory file. The canonical policy contains exactly three weekly update streams—NuGet, GitHub Actions, and Docker—with fixed directories, Monday Asia/Shanghai windows, pull-request limits, and labels. `tools/ci/validate_github_dependabot_contract.py` reads only a bounded regular non-link strict-UTF-8/LF file, rejects parser-differential surfaces, duplicate keys/ecosystems, unknown keys, expressions, anchors, comments, alternative spellings, and unreviewed `registries`, `ignore`, `allow`, `groups`, `target-branch`, `insecure-external-code-execution`, or `vendor` options, then requires exact canonical bytes.

The validator runs before actionlint/zizmor in the workflow lint Gate and is transitively required by the release production validator. Python mutations, release-bridge tests, and an independent C# SHA-256/semantic mirror prevent silent removal or weakening. Dependabot proposals still require human review and synchronization of immutable action pins and exact workflow contracts; automation is not allowed to relax them merely to make an update green. Live GitHub scheduling, token permissions, labels, rulesets, proposed-version quality, and update execution remain unverified. The Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**
## Round 276: reviewed Dependabot PR heads do not opt into automatic rebasing

As of 2026-09-02, every canonical NuGet, GitHub Actions, and Docker update block explicitly sets `rebase-strategy: disabled`. GitHub documents automatic rebasing as the default and `disabled` as the switch that stops Dependabot rebasing, so relying on an omitted default is no longer accepted. The strict parser, exact-byte authority, mutation suite, release bridge, and independent C# mirror reject a missing value, `auto`, duplicates, alternate ordering, or any ecosystem without the policy. The canonical config is 803 bytes with SHA-256 `17834d5014f37abe53f053f4c4a931209648497f13f65c7a8e0a9be2569364b2`.

This narrows post-review head drift; it does not make a pull-request head immutable. GitHub notes that pull requests opened before disabling rebasing can continue to be rebased until 30 days after opening, and authorized `@dependabot rebase` or `@dependabot recreate` commands, human pushes, or other GitHub-side actions can still change a branch. Protected-branch rulesets, stale-approval dismissal, exact reviewed-head checks, command authorization, and live negative canaries remain required. The Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**
## Round 277: explicit Dependabot release-age cooldown policy (2026-09-02)

Dependabot version updates now require `cooldown.default-days: 7` for NuGet, GitHub Actions, and Docker. The repository no longer inherits GitHub's mutable platform default or accepts a zero/three-day, partial, scalar, duplicate, unknown-key, reordered, or otherwise byte-drifted cooldown. The strict parser admits only the reviewed nested `default-days` key, the Python mutation suite covers ambiguity and downgrade cases, and the C# production-workflow mirror binds all three declarations plus the canonical 911-byte SHA-256 `dc5c89312d3002a293b9646d769ffceb950e34f0169cf3dd87e508b61c6092a7`.

The seven-day floor is intentionally scoped to routine version updates. GitHub documents that Dependabot security updates are not delayed by this option; urgent vulnerability remediation therefore remains immediate, while ordinary newly published versions receive an observation window before proposal. Weekly scheduling can add further elapsed time, so operators must measure actual proposal latency and use reviewed manual dispatch only under incident procedure. This repository contract does not prove GitHub-side scheduling, package integrity, maintainer-account security, malicious-release detection, rulesets, or negative canaries. **repository/local contract passed; live production acceptance pending**

## Dependabot security-review label parity (2026-09-02, Round 278)

GitHub's [official `labels` option reference](https://docs.github.com/en/code-security/reference/supply-chain-security/dependabot-options-reference#labels--) states that configured labels apply to all Dependabot pull requests for the package manager, replace the default labels, and are ignored when the named label does not exist in the repository. The canonical policy now requires the `security-review` label on NuGet, GitHub Actions, and Docker updates rather than only on NuGet. This keeps action and container supply-chain changes in the same explicit review queue while preserving their `ci` and `container` classifiers.

The strict validator rejects missing, asymmetric, duplicated, reordered, or case-drifted `security-review` labels; the release gate and C# digest mirror bind the exact bytes. This repository contract does not prove that the live label exists, that GitHub applies it, or that label membership constitutes approval. Live acceptance must retain repository-label API evidence and Dependabot PR canaries for every ecosystem. **repository/local contract passed; live production acceptance pending**

## 仓库级 warnings-as-errors 权威（2026-09-02，Round 279）

`Directory.Build.props` 现在同时无条件固定 `TreatWarningsAsErrors=true` 与 `MSBuildTreatWarningsAsErrors=true`。因此即使本地构建、独立 `dotnet publish` 或 Dockerfile 发布命令没有显式传入 `-warnaserror`，C# 编译器 warning 与 MSBuild task warning 也必须使构建失败；现有 `NU1900`–`NU1905` NuGet 审计 warning-as-error 合同保持不变。

`tools/ci/validate_nuget_restore_boundary.py` 要求两项权威属性各出现一次、值为 `true`、不带条件或属性，并以 XML local-name 的大小写无关匹配扫描 `src/`、`tests/`、`tools/` 下的一方 `.csproj`、`.props`、`.targets`，拒绝项目级覆盖以及 `NoWarn`、`WarningsNotAsErrors`、`MSBuildWarningsNotAsErrors`、`MSBuildWarningsAsMessages` 降级。所有被扫描的 `dotnet restore/build/test/publish/pack/run/format/msbuild` 命令也不得通过 `/p:`、`--property:`、`NoWarn`、`warnnotaserror` 或 `warnasmessage` 等命令行入口改写或降级该权威。负向 mutation 与无显式 `-warnaserror` 的 CS0219 build/publish canary 已覆盖该边界。真实 GitHub runner、BuildKit/Docker、NuGet 服务异常和发布镜像路径仍需现场验收。**repository/local contract passed; live production acceptance pending**

## 仓库级 NuGet 锁定还原权威（2026-09-02，Round 280）

`Directory.Build.props` 现在无条件固定 `RestoreLockedMode=true`，并继续固定 `RestorePackagesWithLockFile=true`。显式 CI、release 与 Docker restore 仍保留 `--locked-mode` 作为纵深防御，但普通 IDE restore、隐式 restore 和未显式带该开关的 `dotnet restore` 也不能再在依赖声明与 `packages.lock.json` 不一致时静默重算依赖图。使用 .NET SDK 10.0.302 的负向 canary 先生成一致 lock file，再修改直接包版本，并在不传 `--locked-mode` 时确认 repository authority 以 `NU1004` 拒绝漂移。

`tools/ci/validate_nuget_restore_boundary.py` 以 XML local-name 的大小写无关扫描要求两项 lock authority 各出现一次、采用规范大小写、值为 `true`、且 `PropertyGroup` 和属性节点都无条件；`src/`、`tests/`、`tools/` 下的一方 `.csproj`、`.props`、`.targets` 不得重新声明它们。所有被扫描的 `dotnet restore/build/test/publish/pack/run/format/msbuild` 命令也不得通过 `/p:`、`-p:` 或 `--property:` 改写 `RestoreLockedMode` 或 `RestorePackagesWithLockFile`，即使传入相同值也会拒绝，避免调用点成为第二权威。依赖升级仍必须以受审查的项目文件与 23 个 lock file 同步变更进入仓库；本地紧急重算不是生产发布路径。真实 GitHub runner、NuGet 服务、恶意包源、签名证书轮换和发布镜像仍需现场验收。Replay tuple 保持 `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。**repository/local contract passed; live production acceptance pending**

## NuGet direct dependency declaration-to-lock parity (2026-09-02, Round 281)

The restore boundary now verifies all 32 first-party PackageReference declarations across the 23 solution projects against every framework object in the adjacent committed packages.lock.json. Direct package IDs must be unique case-insensitively and use literal, stable numeric Version attributes with no condition, MSBuild expression, range, floating version, prerelease, Update, Remove, VersionOverride, or child version metadata. Each lock entry must retain `type=Direct`, NuGet's canonical bare-version request form `[version, )`, and a resolved version equal to the reviewed declaration. Missing or extra direct entries fail closed.

Competing dependency authorities (PackageVersion, GlobalPackageReference, PackageDownload, central-package-management switches, shared-file PackageReference injection, or an unreviewed Directory.Packages.props) are rejected. A repository-external .NET SDK 10.0.302 Central Package Management canary was intentionally not adopted: ordinary locked restore returned NU1004 because centralizing versions changes lock-file dependency classification, even before any committed lock bytes changed. Dependency modernization therefore remains an explicit project-plus-lock review until a separately reviewed migration can preserve or intentionally re-baseline the full graph. Mutation coverage exercises 15 bypass and drift cases, and a C# mirror counts 32 literal declarations and 32 direct lock entries. The bare Version="x.y.z" declaration is a NuGet lower-bound request; the committed locked graph, not the XML spelling alone, fixes the resolved closure.

Replay tuple: `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## Repository text semantic-integrity boundary (2026-09-02, Round 282)

The repository text-hygiene Gate now rejects horizontal TAB bytes, non-newline ASCII control bytes, and the known unresolved replay-template sentinel in addition to BOM, NUL, CR, invalid UTF-8, oversized files, links, junctions, and read-time identity changes. This closes the demonstrated path where shell interpolation damaged Markdown field names and left an unexpanded replay value while the byte-level Gate still passed. Python mutations cover each new rejection and an independent C# mirror requires all five production documents to contain the exact Replay tuple with no hidden controls or unresolved sentinel.

This is source and release-document integrity evidence, not proof that GitHub, Azure, Kubernetes, SQL, OIDC, Sigstore, GHCR, or deployed runtime evidence is genuine. Replay tuple: `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## Round 292: Kestrel application-pipe backpressure envelope (2026-09-03)

Production now fixes `AgentHttpTransport:MaxRequestBufferBytes=131072` and `MaxResponseBufferBytes=65536` and applies them to `KestrelServerLimits.MaxRequestBufferSize` and `MaxResponseBufferSize` before listeners bind. The request threshold must cover both the configured request-line and aggregate-header ceilings; it is intentionally allowed to remain smaller than a streamed request body. Supported values are bounded to request `1..1048576` and response `0..1048576` bytes, while Production rejects any drift at startup.

The default and Production settings, shared Kubernetes ConfigMap, repository validator, target-acceptance runner, option mirror and negative tests carry one ordered twenty-two-setting authority. These thresholds govern Kestrel application pipes and backpressure only. They do not prove Windows/Linux socket buffers, ingress, gateway, service-mesh, load-balancer, client, or downstream response buffering. The frozen Replay contract remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**

## 2026-09-03 Round 296：冻结 Kestrel 安全敏感服务器默认值

Production 不再继承 Kestrel 对动态响应头压缩、同步 I/O、absolute-form request-target Host 覆盖和非 HTTP(S) scheme 的框架默认。`AgentHttpTransport:AllowResponseHeaderCompression=false`、`AllowSynchronousIo=false`、`AllowHostHeaderOverride=false`、`AllowAlternateSchemes=false` 由 typed options 直接映射到 `KestrelServerOptions`，并与 Production appsettings、唯一 shared Kubernetes ConfigMap、role/workload shadow rejection 和目标配置验收共用一份 exact contract。任何 Production 漂移均在启动阶段 fail closed。

关闭动态 HTTP/2/HTTP/3 响应头压缩用于降低敏感值与攻击者可控值共享压缩状态形成侧信道的风险；它不等于禁止响应正文压缩，也不能证明 Ingress、gateway、service mesh、CDN 或 LB 未重新压缩 headers/body。同步 request/response I/O 保持禁用，避免未知组件把阻塞 I/O 带入线程池。Host override 与 alternate schemes 保持禁用，使 absolute-form request target 不能静默放宽 reviewed `AllowedHosts`/HTTP(S) authority 边界。Repository integration tests 同时证明实际 `KestrelServerOptions` 四项为 `false`，且四个 `true` 漂移都拒绝启动；这仍不是恶意 wire、edge 或目标集群容量验收。

参考 Microsoft [Kestrel server options](https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/options?view=aspnetcore-10.0)、[HTTP/2 security considerations](https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/http2?view=aspnetcore-10.0) 与 [`KestrelServerOptions` API](https://learn.microsoft.com/dotnet/api/microsoft.aspnetcore.server.kestrel.core.kestrelserveroptions?view=aspnetcore-10.0)。Replay tuple 保持不变。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**。

## Kestrel HTTP/1 strict CRLF parser contract (2026-09-03)

The API process applies `Microsoft.AspNetCore.Server.Kestrel.DisableHttp1LineFeedTerminators=true` before `WebApplication.CreateBuilder(args)` and repeats the same value in the published runtime configuration. Kestrel therefore requires CRLF framing for HTTP/1 request lines, headers, and trailers instead of accepting a bare LF for compatibility. Real Kestrel socket tests prove that a normal CRLF health request succeeds while bare-LF request-line and header variants are rejected without reaching a successful endpoint response.

This is request-smuggling defense in depth, not an end-to-end claim. Every ingress, gateway, WAF, service mesh, load balancer, and upstream proxy hop must independently reject or normalize ambiguous framing consistently, and direct-Pod evidence must be retained separately from edge evidence. Tests and logs must never retain credentials or raw production headers. The Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 298: Kestrel ambient trust-boundary hardening (2026-09-03)

The API now sets `KestrelServerOptions.DisableStringReuse=true`, so equal request strings are reallocated rather than retained and reused across requests in this high-privilege process. Startup also rejects ASP.NET Core's ambient forwarded-header auto-enable path from `ASPNETCORE_FORWARDEDHEADERS_ENABLED`, `DOTNET_FORWARDEDHEADERS_ENABLED`, or `ForwardedHeaders_Enabled=true`. The rejection runs both before host-builder creation for raw environment aliases and immediately after builder creation for equivalent appsettings, command-line, or hosting configuration. This matters because the framework's compatibility path enables `X-Forwarded-For` and `X-Forwarded-Proto` while clearing its default known-network and known-proxy restrictions.

Repository integration tests cover all three aliases, exact framework case-insensitive `true` semantics, fixed sanitized rejection, disabled values, and the effective Kestrel option. The Kubernetes contract rejects the same names in every ConfigMap and reviewed workload. This does not add implicit proxy trust: any future forwarded-header support must be explicit reviewed application code with bounded trusted proxies/networks, forward limits, symmetry and header names, plus real edge acceptance. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

References: Microsoft [Kestrel web-server security considerations](https://learn.microsoft.com/aspnet/core/security/kestrel-considerations?view=aspnetcore-10.0), [`DisableStringReuse`](https://learn.microsoft.com/dotnet/api/microsoft.aspnetcore.server.kestrel.core.kestrelserveroptions.disablestringreuse?view=aspnetcore-10.0), and ASP.NET Core `v10.0.11` [`ForwardedHeadersOptionsSetup`](https://github.com/dotnet/aspnetcore/blob/v10.0.11/src/DefaultBuilder/src/ForwardedHeadersOptionsSetup.cs).

## Round 299: production AllowedHosts startup boundary (2026-09-03)

Production startup now parses `AllowedHosts` before `builder.Build()` and fails closed when the value is missing, blank, semicolon-empty, or contains ASP.NET Core's top-level wildcards `*`, `0.0.0.0`, or `[::]`. The validated, trimmed allowlist is installed as a read-only final `HostFilteringOptions` post-configuration snapshot, so a later configuration reload cannot silently replace the reviewed authority boundary with a wildcard. Development behavior is unchanged.

The configuration health check reuses the same validation semantics, and the Kubernetes contract rejects empty or top-level-wildcard values even when the required service names remain present. This is defense in depth for Host filtering, not a substitute for correct DNS, ingress/LB authority validation, TLS SNI/certificate checks, or real hostile-Host wire tests. Reference: Microsoft [Host filtering with ASP.NET Core Kestrel](https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/host-filtering?view=aspnetcore-10.0) and ASP.NET Core `v10.0.11` [`MiddlewareConfigurationManager`](https://github.com/dotnet/aspnetcore/blob/v10.0.11/src/Middleware/HostFiltering/src/MiddlewareConfigurationManager.cs). Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 300: fail-closed Host filtering response boundary (2026-09-03)

Production now freezes the complete ASP.NET Core Host Filtering boundary rather than only the allowlist: `HostFilteringOptions.AllowEmptyHosts=false` rejects requests whose Host header is absent or empty, while `IncludeFailureMessage=false` returns an opaque `400 Bad Request` with no framework diagnostic body for missing or unapproved hosts. The same final `PostConfigure` action reapplies all three controls after options reconstruction, so a dynamic configuration reload cannot restore framework-permissive values. Development behavior remains unchanged.

Repository tests exercise the real framework middleware for missing and unapproved Host values, verify an empty rejection body, verify the effective Production service-provider options, and lock registration before `builder.Build()`. This does not prove ingress, gateway, proxy, TLS SNI, DNS-rebinding, HTTP/2 `:authority`, or target-cluster behavior; those remain live acceptance requirements. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 301：operator SNI 在证书 material lease 前 fail closed（2026-09-03）

专用 operator mTLS listener 现在直接检查 TLS ClientHello 的 SNI：客户端必须发送 `AgentOperatorListener:ServerCertificateDnsName` 对应的精确 DNS identity，比较不区分大小写；缺失、空值、错误名称和后缀欺骗均在 TLS 握手阶段以固定、不回显输入的错误拒绝。该校验发生在 `AcquireRequiredMaterial` 之前，因此未通过 SNI 边界的连接不能取得 server certificate/client CA material lease。

TLS SNI pin 与 ASP.NET Core Host Filtering 是两个独立边界：前者绑定专用 TLS endpoint identity，后者继续校验解密后的 HTTP Host/`:authority`；系统不以二者必须字符串相等替代任一校验。repository/local socket tests 已覆盖正确/大小写 SNI、错误/缺失 SNI 以及拒绝后 active lease 为 0。真实 Ingress/LB 是否保留并发送 reviewed SNI、证书/DNS 生命周期以及外部握手遥测仍须现场验收。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**。

## Round 302：operator 安全拒绝的低基数指标（2026-09-03）

专用 operator listener 现在发出 `coding_agent.operator_listener.security_rejection` counter，并且只允许固定 `reason` 维度：`connection_limit`、`server_name`、`client_certificate`。指标不包含 SNI、证书 subject/指纹、客户端地址、Host、路径或任何身份标识；异常 telemetry observer 也不能改变 admission、SNI 或 mTLS 的 fail-closed 结果。现有 `coding_agent.listener_connections.admission` 继续报告各 listener plane 的 accepted/rejected 容量结果，新指标用于区分 operator 边界的拒绝阶段。

告警应分别观察三种固定原因，并与 Kestrel TLS handshake/connection metrics 关联；不得通过添加原始输入标签进行排障。repository/local tests 覆盖真实错误/缺失 SNI、错误/缺失 client certificate、operator connection limit 以及 hostile metric listener。真实 collector、告警路由、Ingress/LB、证书和目标集群拒绝流量仍须现场验收。Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 303：operator 安全拒绝告警合同（2026-09-03）

`deploy/observability/listener-connection-admission-policy.json` 现在正式绑定第三个 listener instrument `coding_agent.operator_listener.security_rejection`，并为 `connection_limit`、`server_name`、`client_certificate` 分别定义 120 秒 cumulative-increase critical alert。策略同时固定低基数标签、后端 mapping、三类 synthetic fault 和 reason-specific notification timeline；原有 operator capacity admission alert 继续独立保留。

该 event counter 是稀疏 series，未发生拒绝时没有 series 属于正常状态，因此不建立 standalone stale-series alert；telemetry silence 继续由始终导出的 active gauge fail closed 检测。指标和告警不能证明攻击、客户端身份或授权，也不得自动封禁、撤销或决定连接。真实 Collector/backend/通知路由、Ingress/LB、PKI 与目标集群验收仍待完成。Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**。

## Round 304 notification-delivery contract（2026-09-03）

`deploy/observability/listener-connection-admission-policy.json` 现在把告警触发之后的通知行为纳入同一个 fail-closed 合同。通知 incident identity 只能由 `policy_id + alert_id + deployment_environment + cluster + namespace + workload` 组成，禁止使用 Pod、instance、replica、node、SNI、IP、tenant、credential、证书身份/指纹、connection ID、异常或自由文本。三个 operator security reason alerts 通过不同 `alert_id` 保持三个独立 incident，alert-engine 多副本必须跨副本去重。

初次通知延迟固定 30 秒，group interval 固定 300 秒，repeat interval 固定 14,400 秒且必须是 group interval 的整数倍；`sendResolvedRequired=true`，首次 resolved 通知最迟 300 秒。风暴控制不得压制首次 firing 或首次 resolved 通知，generic operator admission aggregate 不得 inhibit 三个 reason-specific security alerts，三者也不得互相 inhibit。真实 alert backend/route HA、跨副本去重、故障切换、重复通知和恢复通知仍需目标环境 synthetic faults 验收。Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 305 notification-route security（2026-09-03）

通知合同现在进一步固定 receiver route 的安全与恢复边界：目标必须按 scheme/host/port allowlist 固定，启用 TLS 与证书校验，禁止 insecure skip-verify、ambient proxy 继承和跨 origin redirect。认证只能引用 secret file 或外部 secret provider，不能内联 credential；rendered config、日志与证据只能记录 secret version identifier，不能记录 secret value。

通知 payload 使用闭集字段 allowlist，禁止网络、身份、credential、证书、异常、message 和自由 annotation 数据。HTTP 请求超时固定 10 秒，重试必须有界并保持 incident identity；接收方必须能容忍 ambiguous failure 后的重复 delivery。候选配置必须先离线校验，reload 失败继续使用 last-known-good route。真实 receiver、证书、egress、secret rotation、timeout/retry 和 reload failure 仍须现场验收。Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 306 notification DNS / resolved-address SSRF boundary（2026-09-03）

Round 306 closes the gap between a reviewed notification URL and the actual socket destination. `resolvedAddressPolicy` now requires a reviewed resolver, full IPv4/IPv6 answer-set approval, whole-set rejection for mixed answers, direct dialing of the validated address without a second lookup, and connected-peer verification before notification bytes are sent.

DNS rebinding, stale DNS, direct-IP, ambient-proxy, unchecked pooled-connection, metadata, loopback, and link-local fallbacks remain fail-closed. TLS SNI and HTTP Host stay bound to the reviewed hostname, and same-origin redirects revalidate whenever they open a new connection. Resolver or egress validation failure is `not-healthy`.

The policy, strict validator, Python mutation suite, C# static mirror, deployment guide, observability guide, and operations drill carry the same contract. Live resolver/CNI/receiver fault evidence is still required: `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 307 notification message authenticity / replay boundary（2026-09-04）

The notification route now has an authenticated-message boundary in addition to TLS and resolved-address controls. `messageAuthenticityPolicy` fixes `rfc9421-hmac-sha256/v1`, RFC 9530 `Content-Digest`, HMAC-SHA-256, a reviewed tag/key ID, and signatures over method, authority, path, query, content type, content digest, and `X-Coding-Agent-Delivery-Id`. The receiver must verify exact body bytes before parsing or processing, use constant-time comparison, and reject unsigned, wrong-key/algorithm/tag, stale, future-dated, or ambiguous multiple-signature requests.

A logical notification keeps one opaque delivery ID across ambiguous retries, but each HTTP attempt gets a fresh `created`/`expires` window and nonce. Captured nonces are rejected. Same delivery ID plus the same digest is acknowledged without reprocessing; the same ID with a different digest is rejected. Replay/idempotency state and verifier clock/key lookup are mandatory dependencies whose loss is `not-healthy`.

Policy, validator, 39 adversarial mutations, C# static mirror, deployment acceptance, observability guidance, and operations drill carry the same fail-closed contract. Real signer, receiver, secret rotation, clock, replay cache, idempotency store, replica failover, and captured-message fault evidence remain pending. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 308 notification signing-key lifecycle（2026-09-04）

The notification authenticity contract now binds every versioned key ID to one exact immutable external-secret version and fixes a static key/algorithm allowlist. Request key IDs cannot select an algorithm or trigger remote discovery. Unknown, retired, revoked, rollback, or otherwise unreviewed identifiers are rejected; signing-key values are forbidden in logs, metrics, configuration, and evidence.

Exactly one active key signs new messages. Two-phase rotation installs the new verifier before activating the new signer, permits only one retiring verification key, and ends the old key's verification after a bounded 360-second overlap. The old key cannot sign after activation. Emergency revocation bypasses overlap immediately. Non-revocation reload failure retains last-known-good, while uncertain revocation state stops signing and becomes `not-healthy`.

Policy, strict validator, adversarial mutations, C# mirror, deployment acceptance, observability guidance, reference review, and the rotation/revocation drill carry the same contract. Real secret-store rotation, revocation propagation, signer/receiver failover, network capture, and recovery evidence remain pending. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 309 notification signing-key custody / least-privilege runtime boundary

Round 309 adds a strict `signingKeyCustodyPolicy`: exact-version external-secret reads through a statically bound workload identity; get-only least privilege; denial of list/watch/enumeration, unrelated-secret access, unversioned/latest fallback, and signer/receiver/transport identity reuse. HMAC material is forbidden in environment variables, command lines, ConfigMaps, repositories, images, persistent caches, diagnostics, dumps, plaintext swap/pagefiles, backups, and unapproved exports.

Signer memory leases are bounded to 300 seconds. Expiry, rotation, revocation, and shutdown discard retired material. A non-revocation store failure may retain only an unexpired known-non-revoked last-known-good key while health is false; identity or authorization uncertainty stops signing. Audit metadata is allowlisted and excludes key values, ciphertext, and derived authenticators.

This is a repository/local contract, not live secret-store, workload-identity, dump/swap, or memory-erasure acceptance. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 310 notification signing-key generation / strength / purpose separation (2026-09-04)

The notification HMAC contract now distinguishes algorithm selection from key quality. `signingKeyStrengthPolicy` requires exactly 256 bits / 32 decoded bytes of independently generated cryptographically secure random material from an approved secret-store or cryptographic-module boundary. Human-chosen passwords/passphrases, dictionary material, caller-supplied arbitrary text, public or low-entropy derivation, derivation from a prior key, and weak local emergency generation are forbidden.

The storage representation is strict canonical padded RFC 4648 Base64. Empty/short values, whitespace, alternate alphabets, malformed or non-canonical padding, normalization, and decoded-length mismatch are rejected rather than repaired. Reuse across immutable secret versions, deployment environments, tenants, purposes, or the transport credential is forbidden. Generation evidence exposes only reviewed metadata and excludes key values, ciphertext, hashes, fingerprints, check values, and derived authenticators. Any weak, reused, or unverifiable state is `reject-and-not-healthy`.

The repository validator, Python mutation suite, C# mirror, synthetic scenarios/faults, evidence schema, runbook, and deployment acceptance now bind this boundary. They do not prove a live CSPRNG/DRBG, secret-store/HSM ceremony, protected non-reuse registry, entropy-source health, receiver, or target-environment recovery. The repository-pinned Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

### Round 311 notification signature-base canonicalization / intermediary rewrite boundary

Round 311 closes the remaining ambiguity between the reviewed RFC 9421 profile and the bytes that the signer and receiver actually authenticate. `signatureBaseCanonicalizationPolicy.profile=rfc9421-rfc9651-strict-signature-base/v1` requires exactly one `coding-agent-notification` member in each `Signature-Input` and `Signature` Structured Fields Dictionary, exact label agreement, an inner-list input member, a byte-sequence signature member, raw duplicate dictionary-key/parameter rejection before normalization, complete-field parsing, and no unknown signature parameters.

The covered components and signature parameters are closed ordered lists. Field component names are lowercase, parameters on component identifiers are forbidden, covered fields are single-instance, and `@signature-params` is the final ASCII signature-base line joined with LF and no trailing line separator. The receiver derives components from the received target message rather than forwarded or reconstructed target fallbacks. Signing occurs only after final routing and header materialization; a gateway that rewrites a covered component must verify and re-sign with a distinct key identity. Any malformed, ambiguous, duplicate, unknown, unresolved, reserialized, or unverifiable input is `reject-and-not-healthy`.

## Round 312 strict Content-Digest / bounded body boundary

The notification contract now fixes `contentDigestVerificationPolicy.profile=rfc9530-rfc9651-sha256-strict-content-digest/v1`. `Content-Digest` is one complete RFC 9651 dictionary with exactly one parameter-free `sha-256` byte sequence, canonical serialization, and an exact 32-byte decoded digest. Raw duplicate keys or parameters, unknown or multiple members, trailing data, mismatch, or unverifiable input are `reject-and-not-healthy`.

The receiver accepts `Content-Digest` only as one header field, rejects it in trailers, forbids `Content-Encoding`, and hashes exact received representation bytes after transfer-coding removal and before any content decoding. Known-length and chunked/unknown-length bodies share `maximumNotificationBodyBytes=65536`; bounded streaming or buffering must reject excess before unbounded allocation. Digest and signature must both pass before acknowledgement, JSON parsing, or processing.

Repository/local contract passed; live sender, proxy, receiver, memory-pressure, Kubernetes, and fault-injection production acceptance pending. `productionAccepted=false`.

## Round 313 strict notification JSON / media-type / envelope boundary（2026-09-04）

The notification receiver now has a strict parsing and schema boundary after the existing body-size, Content-Digest, and RFC 9421 checks. `notificationPayloadValidationPolicy.profile=rfc8259-rfc9110-strict-json-payload/v1` accepts one parameter-free, signed `Content-Type: application/json` field, forbids MIME sniffing, and rejects invalid UTF-8, BOM, comments, trailing commas, trailing JSON values, duplicate object member names, unpaired surrogates, non-RFC 8259 numbers, and type coercion.

The accepted body is the exact 11-field `coding-agent-notification-envelope-json/v1`; it is not the native Alertmanager webhook body. A reviewed notification adapter or egress gateway must validate and normalize Alertmanager input, remove disallowed labels/annotations and sensitive fields, emit the closed envelope, and only then compute Content-Digest and the HTTP Message Signature. Direct native Alertmanager webhook delivery, unknown members, nested objects, arrays, schema drift, or resource-limit breaches are `reject-and-not-healthy` before acknowledgement, processing, or replay/idempotency state mutation.

Repository policy, validator, mutation suite, static C# mirror, deployment guidance, and operations drill now carry the same boundary. A live adapter, receiver parser, ingress/proxy chain, state store, and adversarial payload drill remain unverified. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.


## Round 314 bounded model-readable file access（2026-09-04）

All repository text delivered to a model is now subject to the reviewed `Agent:MaxIndexFileBytes` byte ceiling. `FileTool.ReadFileAsync`, `FileTool.ComputeFileHashAsync`, Developer `ReadFileAction` / `ReadFileRangeAction`, project indexing, semantic analysis, source fingerprinting, and Developer text search use the same no-follow, contained-handle reader. Exact reads fail closed with a stable path-free `IOException`; search skips an oversized candidate and continues through later bounded files. `MaxDeveloperObservationCharacters` remains a response-size limit and is no longer mistaken for an input-memory limit.

The shared reader now makes the byte limit mandatory and enforces it while consuming the opened handle: it requests at most the remaining allowance plus one byte, rejects growth beyond the ceiling, and never buffers the remainder. The handle-based SHA-256 path uses the same limit-plus-one pattern, closing the metadata-check/read race for executable identity hashing. Deterministic tests use a stream whose reported length is one byte but which can deliver thousands, proving rejection after exactly limit plus one bytes. The Developer durable tool catalog advances exact read/range and search handlers to `v2`; sessions pinned to the previous catalog digest cannot silently resume under the new semantics.

This follows the bounded-input principle visible in Continue's official indexing implementation, which excludes candidates above a fixed file-size threshold before indexing, but this repository additionally enforces the ceiling during actual handle consumption rather than trusting pre-read metadata alone. Live filesystem race/fault injection on production storage, memory-pressure telemetry, and deployed workload evidence remain pending. Replay tuple remains byte-for-byte unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 315 bounded no-follow project tree enumeration（2026-09-04）

`Agent:MaxProjectTreeEntries` now places one global, fail-closed budget on every file-system entry observed by model-facing project traversal. The default and production configuration are `250000`; validation accepts only `1..10000000` and requires the tree-entry budget to be at least `MaxWorkspaceFiles`. Files, ordinary directories, ignored directories, and skipped reparse points all consume the budget, so ignored names or links cannot be used to hide an unbounded sibling-directory fan-out. Exceeding the budget returns one stable path-free `IOException`.

`SafeFileTree` no longer calls `ToArray()` on an unbounded directory enumeration. It materializes at most the remaining reviewed global budget while preserving root containment checks and the before/after reparse-point validation around each directory. `ProjectIndexer`, `FileTool.ListFilesAsync`, Developer `ListFilesAction`, and Developer `SearchTextAction` now share this traversal. FileTool also enforces `MaxWorkspaceFiles` on the model-visible result set; Developer listing keeps its 5000-result response cap but still consumes the complete bounded traversal so an oversized tree cannot be silently accepted.

Developer search/list no longer use `Directory.EnumerateFiles(..., SearchOption.AllDirectories)`. They skip directory links through the shared no-follow walker, propagate cancellation into traversal, and build one case-insensitive set of non-sensitive indexed paths before scanning instead of performing an O(n) `ProjectIndex.Files.FirstOrDefault` for every candidate. The durable tool catalog advances `ListFilesAction` to `developer-contained-files/v2` and `SearchTextAction` to `developer-contained-search/v3`; a session pinned to the previous unbounded catalog digest fails exact-match resume.

Repository tests cover exact-budget success, budget-plus-one rejection, ignored-directory accounting, path-free failures, ProjectIndexer/FileTool/Developer enforcement, no-follow Developer search/list, configuration range/relationship validation, and previous-catalog rejection. Live SMB/NFS/CSI/overlay behavior, very large production trees, memory-pressure telemetry, alert thresholds, and deployed workload evidence remain pending. Replay tuple remains byte-for-byte unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

### Bounded restricted-workspace materialization

`Agent:MaxWorkspaceTreeEntries` applies one global fail-closed budget to every file-system entry observed while a non-Git source tree is materialized. Files, directories, ignored directories, and reparse-point entries all consume the same budget; reparse points are counted but never followed. The exact configured limit is accepted, while observing one additional entry aborts materialization and the incomplete legacy workspace is removed. This limit is independent from `MaxWorkspaceFiles` and `MaxWorkspaceBytes`, so empty-directory storms cannot bypass the workspace resource envelope.

## Round 317 bounded restricted-workspace actual byte consumption（2026-09-04）

Non-Git restricted-copy materialization no longer treats `FileInfo.Length` as an authoritative resource boundary or delegates an unbounded source stream to `Stream.CopyToAsync`. Each source file is opened through the shared no-follow handle path, validated against the canonical source root, and copied through a limit-plus-one reader. `Agent:MaxWorkspaceFileBytes` and the remaining `Agent:MaxWorkspaceBytes` are enforced against bytes actually consumed from the opened handle; metadata length is only an early-rejection optimization. Exact limits succeed, while any source that presents a limit-plus-one byte during handle consumption is rejected without writing that excess byte; path replacement or containment drift remains fail-closed through the existing opened-handle checks.

Legacy creation removes the incomplete restricted copy on byte-limit failure or cancellation. Durable creation preserves the incomplete directory for custody, does not publish the workspace marker, and records `ManualRecovery / workspace-creation-incomplete`. Limit failures use fixed path-free messages, pooled copy buffers are cleared before return, cancellation is checked before every read, and an empty file remains admissible when the total byte budget has been exactly consumed.

This extends the bounded-input principle visible in Continue's official indexing implementation from model-facing indexing to physical workspace materialization. Repository tests cover exact single-file and total boundaries, limit-plus-one rejection, under-reported stream length, zero remaining budget for empty files, pre-cancellation, legacy cleanup, and durable recovery. Real SMB/NFS/CSI/overlay growth and replacement races, storage fault injection, deployed resource telemetry, and live Kubernetes acceptance remain pending. Replay tuple remains byte-for-byte unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 318 restricted-workspace materialization observability（2026-09-04）

Non-Git restricted-copy workspace materialization now emits one bounded metric family for both legacy and durable paths:

- `coding_agent.restricted_workspace.materialization.attempts`
- `coding_agent.restricted_workspace.materialization.duration` (`s`)
- `coding_agent.restricted_workspace.materialization.entries_observed`
- `coding_agent.restricted_workspace.materialization.files_observed`
- `coding_agent.restricted_workspace.materialization.bytes_completed` (`By`)

Every instrument uses only the fixed `mode`、`outcome` and `reason` attributes. `mode` is limited to `legacy|durable`; outcome/reason pairs are an explicit allow-list covering completion, cancellation, tree/file/byte limits, reparse or containment rejection, enumeration/I/O failure, and unexpected failure. Paths、run/workspace IDs、exception text and source payload are never metric attributes. This follows the OpenTelemetry Metrics SDK requirement to bound distinct attribute combinations rather than relying on backend overflow after high-cardinality data has already reached the SDK. Continue's official indexer likewise bounds file size and concurrent readers; this repository applies the same bounded-resource principle to physical workspace creation and to its operational evidence.

`bytes_completed` counts only files whose opened-handle copy and post-read containment validation completed successfully. Bytes from a partially written failed file are intentionally excluded, so the metric is not presented as committed workspace state. Duration uses monotonic `Stopwatch` elapsed time and seconds as the instrument unit. A hostile or broken in-process metric observer is fault-contained independently for every instrument: it cannot replace the original cancellation/security/I/O/resource exception, suppress legacy partial-directory cleanup, alter durable `ManualRecovery / workspace-creation-incomplete` custody, or cause marker publication.

Repository tests cover allow-list rejection, exact legacy/durable success measurements, path-free attributes, completed-byte semantics on file-limit rejection, cancellation, stable failure classification, and hostile `MeterListener` callbacks. Actual OTLP collector/exporter delivery, production cardinality/overflow dashboards, latency and resource SLO thresholds, alert routing, real SMB/NFS/CSI/overlay fault injection, and deployed Kubernetes evidence remain live acceptance work. Replay tuple remains byte-for-byte unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 319 bounded restricted-workspace materialization histograms（2026-09-04）

The four restricted-workspace materialization histograms now publish explicit `InstrumentAdvice<T>.HistogramBucketBoundaries` instead of relying on a generic SDK histogram layout:

- duration (`s`): `0` through `900`, with sub-second, 1–10 second, 30–120 second, and 5–15 minute resolution;
- observed tree entries: `0` through the reviewed `250000` production limit;
- observed files: `0` through the reviewed `100000` production limit;
- fully completed bytes: `0` through the reviewed `5000000000`-byte production limit, with KiB/MiB-scale intermediate boundaries and the exact `512000000` per-file limit.

The counter and all four histograms retain the same closed `mode` / `outcome` / `reason` dimensions from Round 318. The bucket advice changes aggregation only: workspace custody, rejection, cleanup, durable `ManualRecovery`, original exceptions, and `bytes_completed` semantics remain authoritative and unchanged. Unit tests lock the exact ordered boundaries and verify strict monotonicity plus coverage of the production defaults. An integration test records one durable completion through the configured OpenTelemetry .NET SDK and inspects exported histogram buckets, proving that the current SDK consumes every advised boundary rather than merely exposing metadata.

This follows the OpenTelemetry metrics SDK view/advice principle of choosing aggregation configuration appropriate to the instrument rather than accepting an unrelated default. A downstream collector or backend may still override or remap histogram aggregation, so rendered backend buckets, missing-data behavior, query-name mapping, cardinality overflow, and real OTLP/collector failure behavior remain live acceptance work. Replay tuple is byte-for-byte unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 320 restricted-workspace materialization alert contract（2026-09-04）

`deploy/observability/restricted-workspace-materialization-alert-policy.json` now binds the five Round 318/319 instruments to an exact backend-neutral production alert contract. It freezes the `legacy|durable` mode allowlist, valid outcome/reason tuples, units, cumulative temporality, all advised histogram boundaries, telemetry-silence handling, and five operational/security/capacity/latency/resource-shape alert conditions. The policy explicitly keeps workspace custody, cleanup, durable checkpoints, `ManualRecovery`, original exceptions, and the Replay tuple authoritative; `bytes_completed` remains partial durable copy progress rather than source size or commit evidence.

A duplicate-member-rejecting validator cross-checks the policy against `AgentDiagnostics`, `WorkspaceManager`, failure-isolation regressions, histogram advice tests, the configured OpenTelemetry SDK integration test, both release workflows, and the operator documentation. Production and release CI now execute the validator, and mutation tests prove that role expansion, tuple expansion, forbidden attributes, bucket coarsening, alert demotion/removal, source-contract drift, documentation removal, and CI bypass fail closed. Real collector/backend query rendering, cardinality-overflow behavior, workload baselines, notification delivery, and live storage fault injection remain pending. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Restricted-workspace materialization live acceptance evidence contract (2026-09-04, Round 321)

`deploy/observability/restricted-workspace-materialization-live-acceptance-policy.json` and `tools/ci/validate_restricted_workspace_materialization_live_acceptance.py` define a fail-closed, low-sensitivity boundary for real collector/backend acceptance. Repository CI validates the contract only. A protected external runner must provide `restricted-workspace-materialization-live-evidence.json`, its exact SHA-256 sidecar, and all external expectations for the cluster/Namespace identity, source commit, change binding, source-policy digests, Collector configuration, backend rule group, and notification route.

The live artifact must prove exact name/unit/attribute/temporality mapping for all five materialization metrics, preservation of every reviewed histogram boundary, healthy Collector internal telemetry, backend ingest/query freshness, loaded rules, five synthetic materialization alerts, missing-family handling, and an independent notification when the alert engine or normal route fails. The artifact forbids credentials, endpoints, headers, certificate material, workspace paths, source code, exception text, payloads, and free-form operational messages. Metrics remain observation only and cannot mutate custody, markers, checkpoints, cleanup, `ManualRecovery`, or Replay state.

Validate the repository contract with `python3 tools/ci/validate_restricted_workspace_materialization_live_acceptance.py .`. A repository fixture can never satisfy live acceptance. Until independently approved live GitHub, Azure, Kubernetes, SQL, OIDC, Sigstore, GHCR, collector/backend, and notification evidence exists: repository/local contract passed; live production acceptance pending.

## Restricted-workspace materialization live-evidence attestation provenance (Round 322)

Live materialization evidence is no longer accepted from a JSON file plus a local SHA-256 sidecar alone. The repository contract in `deploy/observability/restricted-workspace-materialization-live-attestation-policy.json` pins GitHub CLI 2.97.0 and its Linux AMD64 binary digest, requires a local Sigstore bundle, and binds the evidence subject digest to the expected repository, signer workflow, signer/source commit, source ref, predicate type, GitHub OIDC issuer, GitHub-hosted runner, and verified timestamp. The protected signer is `.github/workflows/attest-restricted-workspace-materialization-live-evidence.yml`; its only OIDC/attestation-writing job is bound to the `production-restricted-workspace-materialization-live-evidence` environment and immutable action commits.

Repository mode validates only this fail-closed contract. Live mode must supply exactly the evidence JSON, its exact-byte SHA-256 sidecar, and `restricted-workspace-materialization-live-evidence.attestation-bundle.json`; it executes the root-owned mode-0755 `/usr/local/bin/gh` through a checked file descriptor and rejects missing bundles, verifier drift, self-hosted provenance, identity/ref/digest drift, ambiguous results, malformed output, missing verified timestamps, warnings, or timeouts. Workflow-controlled predicate fields are not treated as independent identity evidence. The attested GitHub artifact is staging only and must be copied to approved immutable external retention for at least 365 days.

`productionAccepted=false`; repository/local contract passed; live production acceptance pending.
## GitHub Actions shell 模板注入边界（2026-09-04）

生产发布工作流把 shell 中消费的 GitHub Actions step output 视为不可信边界数据。`.github/workflows/release-image.yml`、`.github/workflows/release-csi-probe-image.yml` 与 `.github/workflows/release-azure-key-vault-verifier-image.yml` 的 BuildKit boundary verification，以及主镜像发布的 Trivy exact-digest scan，必须先通过 step-level `env` 绑定，再在 `run` 中以带双引号的 shell 变量读取；受保护的 `run` block 禁止直接出现 `${{ steps.*.outputs.* }}`。`validate_release_production_gate.py`、`validate_kubernetes_production_contract.py` 与 `validate_azure_key_vault_verifier_runtime_contract.py` 对变量名、来源 step、输出字段、引号和无直接模板展开执行 fail-closed 校验，mutation tests 覆盖删除绑定、错误来源、恢复直接插值和变量漂移。此合同采用 GitHub Secure Use 对 inline script 的 intermediate environment variable 建议，并由 Zizmor `template-injection` 全量审计复核；不得用忽略规则掩盖 finding。

## Round 326 GitHub artifact 删除元数据绑定（2026-09-04）

`production-ci.yml` 中仅有的两个 `actions: write` 作业不再把上游 step output 中“看起来像数字”的 artifact ID 直接交给 DELETE。每个清理作业现在同时接收 upload action 返回的 artifact ID 与 SHA-256 digest，使用隔离的 `/usr/bin/python3 -I -S`、禁用环境代理、拒绝重定向并固定系统 TLS 信任，在删除前通过 GitHub Actions Artifacts REST `GET` 读取最多 64 KiB 的严格 JSON 元数据；只有 `id`、`name`、`digest`、API/download URL、未过期状态、正数大小、workflow run ID、source commit、repository ID 与 head repository ID 全部绑定当前受保护 run 时才发出同一 immutable ID 的 `DELETE`。初始 GET 404 仅表示目标已不存在，不会触发删除；GET 后的删除只接受空 body 的 HTTP 204，竞争导致的 404 作为幂等已删除结果处理，其他网络、TLS、编码、JSON、身份或状态漂移全部 fail closed。

`tools/ci/validate_github_artifact_cleanup_contract.py` 对两个高权限 job 做完整 SHA-256 审查，并 repository-wide 保证 `actions: write` 与 artifact DELETE 仅存在于这两个无 checkout、无 `contents`、无 OIDC、单 step 的清理边界。它已接入 `tools/ci/lint_github_actions.sh` 并在 actionlint/zizmor 前执行；Python mutation tests 与 `ProductionWorkflowContractTests` 独立固定 output/digest/prefix、20 位 ID 上限、metadata/run/commit/repository 绑定、TLS/代理/redirect、GET-before-DELETE、204 空响应和权限 inventory。真实 GitHub API、artifact 生命周期、审计日志与组织权限仍需现场验收；**repository/local contract passed; live production acceptance pending**。
## Round 327 必需 CodeQL SAST Gate（2026-09-04）

`.github/workflows/production-ci.yml` 现在把 C# CodeQL 作为 `Repository production gate` 的强制依赖，而不是可选扫描。`codeql-analysis` 固定运行于 `ubuntu-24.04`，job 权限仅为 `actions: read`、`contents: read` 与上传 SARIF 所需的 `security-events: write`；checkout、setup-dotnet、CodeQL init/analyze 全部固定 immutable commit。CodeQL 使用 `csharp`、`build-mode: manual` 和 `security-extended`，明确禁止 autobuild；构建前执行仓库文本卫生、确定性 SDK identity、私有 run/attempt/job 隔离 NuGet cache、`--locked-mode --no-http-cache` restore，再以 `--no-restore` 构建。聚合 Gate 对 `needs.codeql-analysis.result` 只接受 `success`，取消、跳过、超时或失败均阻断。

`tools/ci/validate_github_codeql_contract.py`、mutation tests、merge-queue validator、release production gate 与 `.NET` mirror contract 共同固定 workflow inventory、权限、action SHA、manual build、query suite、restore/build 边界和聚合依赖。2026-09-04 通过 `git ls-remote` 复核 `github/codeql-action` 的最高 v4 tag 为 `v4.37.9`，其 annotated tag peel 与 `releases/v4` 均指向 `cdf488f595d80d6e07e03d4674febd5ab45fa938`。

这些结果只证明 repository/local contract。生产现场仍必须确认 GitHub Advanced Security/Code Security 与 code scanning 已启用，真实 GitHub-hosted run 成功上传 SARIF，Security 页面可见分析结果，branch protection/merge queue 强制要求 `Repository production gate`，权限策略未使 fork PR 或受限 token 静默跳过上传，并完成 alert triage、审计与保留验证。在这些现场证据完成前：`productionAccepted=false`；`repository/local contract passed; live production acceptance pending`。

## 2026-09-04 Round 335：工作区清理的非递归删除与完成后置条件

Developer-session quarantine 的默认删除器不再用 managed recursion 遍历攻击者可控的目录深度，而改用显式 `Stack<DirectoryFrame>` 做逐目录 post-order 删除；打开的枚举器在取消或异常路径上统一释放，reparse point 仍只删除链接本身，根目录若被替换为链接继续 fail closed。删除调用返回后还必须在 5 秒单调时钟窗口内证明根路径已经从文件系统命名空间消失；`IOException`/`UnauthorizedAccessException` 只代表状态不确定，不得当作删除成功。后置条件未成立时 durable cleanup custody 保留，reaper 以现有有界退避和尝试上限继续恢复，而不会提前结算为 `deleted`。

该边界参考 Microsoft `Directory.Delete`/`Directory.EnumerateFileSystemEntries` API 合同以及 dotnet/runtime 关于 Windows 目录删除可能延后完成的运行时问题。repository tests 覆盖深层目录、只读文件、预取消、暂时存在、探测不确定、deadline 和显式帧栈 wiring；真实 Windows/CSI/NFS/Azure Files/EFS 卷上的 pending-delete、文件句柄竞争、Pod eviction 与多副本 reaper 仍须现场验收。Replay tuple 未改变。`productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## 2026-09-04 Round 336：Restricted-copy workspace 统一删除后置条件

`WorkspaceManager` 的非 Git restricted-copy 清理不再直接调用 `Directory.Delete(..., recursive: true)`。Durable cleanup、legacy workspace release，以及 legacy 物化失败后的不完整目录回收现在都经过共享 `WorkspaceTreeDeletion.DeleteAsync`：使用显式目录帧做 post-order 遍历，不进入 reparse point，并在最多 5 秒的单调时钟窗口内确认根路径已经从文件系统命名空间消失。删除过程取消、I/O 失败、访问状态不确定或后置条件超时均不会被解释为成功。

Durable restricted-copy 只有在共享删除合同完成后才调用 `CompleteCleanupAsync`。若删除器无法证明根路径消失，checkpoint 保持 `CleanupPending` 与已冻结的 `WorkspaceCleanupIntent/Delete`，后续持有有效 fencing lease 的调用可以安全重试；取消同样不会提前结算为 `Cleaned`。Legacy 调用者则直接收到清理失败，不再获得“已删除”的假成功。单元测试覆盖 durable 失败与取消后的 pending custody、后续重试、legacy wiring，以及禁止 `WorkspaceManager` 重新引入 recursive `Directory.Delete` 的实现合同。

该边界复用 Round 335 对 Microsoft `Directory.Delete`、`Directory.EnumerateFileSystemEntries` 与 dotnet/runtime Windows 延迟目录移除行为的审查。Repository/local tests 不能证明目标 Windows、CSI、NFS、Azure Files、EFS、overlay filesystem、杀毒/EDR 或 Pod eviction 下的真实删除完成语义；仍需带 open-handle、延迟 namespace removal、worker restart、lease handoff 和多副本竞争的现场故障注入。Replay tuple 未改变。`productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 337：verified tool archive 失败清理后置条件（2026-09-05）

`tools/ci/extract_verified_tool_archive.py` 不再用 `shutil.rmtree(..., ignore_errors=True)` 吞掉 checksum-pinned CI 工具归档解包失败后的清理错误。失败路径现在经过 `remove_failed_destination`：删除调用完成后必须以 `os.lstat` 的精确 `FileNotFoundError` 证明 destination 根路径已消失；并发删除导致的顶层 `FileNotFoundError` 只有在同一缺失后置条件成立时才视为幂等成功。其他 namespace 探测错误保持不确定并 fail closed。若删除报错或 API 返回后根仍存在，`ArchiveCleanupError` 同时保留原始解包异常与清理异常，命令保持非零退出，已有 destination 会让后续重试继续 fail closed，而不会被当成安全工具目录。

测试覆盖正常清理后的同路径重试、权限型清理失败、无效“成功返回”、不可判定的根路径探测以及并发根消失。Ubuntu snapshot validator、Trivy installer/validator、两个 release workflow、Python mutation tests 和 C# workflow mirror 的 extractor/installer/validator SHA-256 已同步更新并继续禁止 raw `tar`/`unzip` 旁路。Replay tuple 保持不变。此结论只证明 repository/local contract；真实 GitHub runner、Windows/Linux 文件系统、EDR、容器卷、权限故障和受保护发布现场仍需验收。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**。

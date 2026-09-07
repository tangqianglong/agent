# Durable Replay Contract Preflight

- signed deployment-route / AgentJobs route scan 与 durable LLM replay identity 复核日期：2026-08-24

`CodingAgent.ReplayContractPreflight` 是 Worker 升级前的 **只读、fail-closed metadata Gate**。它比较受评审 manifest 与 SQL durable journal 中仍可能被 Worker 接管的 run、node、action/observation 聚合元数据，阻止新 Worker 在无法证明 replay compatibility 时接管历史执行。

该工具不是自动迁移器，也不是“exactly-once”证明。durable replay schema v2 先以 action-level `ExpectedReceiptSchemaVersion` 冻结 expected receipt，再以 writer artifact identity schema v1 固定 run-attempt 的实际部署 bytes；当前同一 identity/provenance protocol 已扩展到 operation prepare、dispatch 与 observation，并由 runtime/preflight 共用的 structured evaluator 检查 source→target compatibility。它们都不改变 reviewed manifest 对 journal/node/action/observation contract 的约束，也不把 logical journal 提升为 physical exactly-once。

run-level identity 在进程启动时从 `AppContext.BaseDirectory` 计算。`coding-agent-writer-artifact/v1` 作为哈希域分隔，输入包含 ordinal 排序的 canonical relative path、文件长度、逐文件 SHA-256、文件数与总字节数；缺失/空目录、symlink/reparse point、device、非 canonical path、容量越界或扫描期间文件/文件树变化均 fail closed。Production 中该部署目录应保持只读。identity 不从环境变量、mutable image tag、release label、人工配置或 protocol string 读取；相同的 `coding-agent-worker/v1` 或 `coding-agent-writer-artifact/v1` 字符串本身不证明 artifact bytes 相同。

本版本已经把 source/target writer-artifact compatibility 和 provenance 扩展到 run-attempt、operation prepare、dispatch 与 observation 四个 phase：runtime 与 preflight 共用结构化 evaluator；exact identity 无需 policy，跨 artifact 仅允许 directional、phase-scoped、target-bound、time-bounded reviewed grant。部署准入从目标 artifact bytes 重新计算 identity，并对跨 artifact policy 执行完整 admission：policy raw bytes SHA-256 pin、detached ECDSA P-256/SHA-256 IEEE-P1363 signature、SHA-256 pinned SPKI public trust bundle、key validity/revocation、policy revocation，以及 policy/trust-bundle sequence floors。签名采用自定义 length-prefixed domain separation，精确绑定 schema、algorithm、key ID 与 policy raw bytes；它只借鉴 DSSE PAE 思路，不是 DSSE wire-compatible。target-environment 另有独立 schema-2 signed attestation 和专属 trust bundle/domain，绑定 exact image、manifest、target writer artifact 与 descriptor；schema `1`/unsigned fallback 均拒绝。

`process/command` 还使用独立于 semantic `InputHash` 的 durable execution envelope。schema `1`–`5` 保留早期 target/tool-artifact 演进；durable schema `6` 固定 Docker v9 与 target schema `4`/`command-target-environment/v4`，schema `7` 固定 Docker v10 与 target schema `5`/`command-target-environment/v5`。schema `1`–`7` 全部只允许 terminal historical/read-only restore，任何 active historical command 都 fail closed；prepare 只创建 current durable schema `8`，其 production exact tuple 为 Docker descriptor `command-execution-environment/docker/v11` + target schema `6`/`command-target-environment/v6` + tool artifact。prepare 同时冻结 action-specific environment、target-environment 与 `AgentWriterArtifactIdentity(schemaVersion: 1, sha256: ...)`，resume/dispatch/reconcile ordinal exact compare。production manifest 只接受该 exact Docker tuple，并以 `target-writer-artifact/v1` 声明 tool artifact 必须等于从目标 deployment bytes 重算的 writer artifact。Replay 通过 raw-byte SHA-256 pinned、独立签名的 schema-2 target-environment attestation，把 exact image digest、canonical target descriptor、reviewed manifest 与 target writer artifact 四方绑定；aggregate SQL 同时 exact 比较 persisted target digest 和 tool artifact identity。action-specific/target digest 不投影、不分组；tool-artifact digest只为内部 aggregate identity 比较投影/分组，任何 digest 都不输出。attestation trust admission 校验 detached ECDSA P-256/SHA-256 IEEE-P1363 signature、digest-pinned canonical P-256 SPKI bundle、bundle/key validity、key/attestation revocation、bundle 内与外部 sequence floors以及最长 7 天生命周期。protocol ID、环境变量、路径、assembly version 或 image tag 都不能替代 exact artifact identity；该专用 schema 也不是 Sigstore/SLSA/in-toto/TUF 兼容实现。signed attestation raw bytes 的 SHA-256 现在同时作为 schema-1 deployment route：API 创建 SQL Job 时冻结 route，Worker 的 claim SQL 只领取 exact-route 相同 Job；legacy route 双 `NULL` 保持 unknown、不回填且不可领取。Replay 通过 `AgentRunAttempts.JobId -> AgentJobs` 读取 route，并将 missing/partial/invalid/mismatch 分类为 blocker，报告不输出 route digest。该闭环只证明 deployment-level routing；它仍不证明 remote MCP/authenticated provider server/session identity、具体 workload/Pod/container instance lifecycle、runtime capture artifact、TLS peer probe与 Docker API请求的同连接原子绑定或独立 durable anti-rollback，因此所有 `Running` run/node/action 聚合记录仍无条件返回 `ActiveRunCompatibilityUnprovable`。实际跨 build 升级策略不变：**冻结入口、旧 Worker 全 drain、active records 归零、再一次性部署单一 Worker 版本**。

## 1. Gate 的适用范围

升级触及下列任一合同时必须执行：

- orchestrator/Worker protocol；
- journal schema；
- node type、handler version 或 node schema；
- action type、handler version、action schema 或 replay class；
- observation type、receipt schema 或 observation writer version；
- command environment fingerprint、Host/Docker descriptor、Docker lifecycle、capture contract；
- Developer/source-integration file mutation receipt；
- Developer in-process tool catalog/session contract；
- durable LLM handler、response contract、parser 或 validator identity；
- 任何会改变旧 `Prepared`、`Dispatched`、`RawObserved`、`Verified` operation 恢复语义的实现。

Reviewed manifest：

```text
deploy/replay-contract-manifests/coding-agent-worker-v1.json
SHA-256: bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

manifest 是 release evidence，不是运行时自动发现结果。当前 manifest schema 固定为 `coding-agent-replay-contract-manifest/v2`，report schema 固定为 `coding-agent-replay-contract-preflight/v2`。修改 manifest raw bytes 会改变 SHA-256；新增兼容项必须经过 replay review，不能为了让某次升级通过而临时扩大 wildcard 或版本范围。loader 拒绝未知字段、重复 JSON property、wildcard、重复/未排序 contract 和非法版本。

## 2. schema v2 的 expected receipt、writer identity、command execution 与 Developer tool-session evidence

### 2.1 Action-level expected receipt

schema v2 的 expected-receipt 切片采用有意保守的 expand 语义：

- `ExpectedReceiptSchemaVersion` 保持 nullable，使 migration 不需要猜测历史 writer 的预期；CHECK 只允许 `NULL` 或正值；
- 新 runtime 在首次创建 operation 的 fenced transaction 中写入 `definition.ReceiptSchemaVersion`，后续 `GetOrPrepare`/resume 必须与 frozen value exact 相等；
- 接受 observation 前，应用层与 SQL 状态转换都要求 actual `ReceiptSchemaVersion` 等于 operation 冻结的 expected value；不匹配不得写入 accepted observation；
- runtime 读取到 `NULL`、零或负值会按 journal integrity failure fail closed；Replay Preflight 报告 `MissingExpectedReceiptContract`；
- legacy `NULL` 不能依据当前 `ActionType`、当前代码、manifest 或已经存在的 observation 反推并 `UPDATE`。唯一允许的处置是继续由原兼容 Worker drain，或通过受 fencing 保护、经审批的恢复流程把 operation/Job 隔离到 `ManualRecovery`。

### 2.2 Writer artifact identity 与四阶段 provenance

identity schema v1 最初是 replay schema v2 的 run-level 切片，当前已作为同一 immutable identity protocol 覆盖四个 writer phase：

- `agent.AgentRunAttempts.WriterArtifactSchemaVersion`/`WriterArtifactSha256` 保存 run-attempt writer；
- `agent.AgentActionOperations.PreparedWriterArtifact*` 与 `DispatchWriterArtifact*` 分别冻结 prepare/dispatch writer；
- `agent.AgentActionObservations.WriterArtifact*` 保存 observation writer；
- 所有 pair 均 nullable 以保留 legacy unknown，没有 default，也不从 protocol/tag/current image 伪 backfill；新写入必须是 schema `1` + 64 位 lowercase hexadecimal SHA-256；
- migration 在重绑 trusted CHECK 前显式拒绝 partial/invalid row，完整分支同时要求 schema/hash `IS NOT NULL`，避免 SQL Server `CHECK UNKNOWN` 放过 partial pair；
- runtime 的 run attach、prepare/resume、dispatch/resume 与 observation append/replay 都调用同一 `AgentWriterArtifactCompatibilityPolicy.Evaluate(...)`；默认 `ExactMatchOnly`，拒绝时只输出 stable decision code，不输出 digest；
- Replay Preflight 对 run-attempt、prepare、dispatch、observation 分别验证 identity shape，并以同一 evaluator 比较 source 与从目标 bytes 重新计算的 identity。missing、partial、unsupported 或 invalid provenance 都映射为稳定 issue code。

结构化 `CompatibilityDecision` 只保存 stable `CompatibilityDecisionCode` 和可选的非秘密 `PolicyId`；`IsCompatible` 必须由 `ExactIdentity` 或 `ReviewedGrant` 推导，调用方不能构造 boolean/code 矛盾结果。evaluator 同时检查 source、target、phase 和 UTC evaluation time。exact identity 不需要 policy，也不携带 policy ID；跨 artifact 则必须命中 reviewed grant。

reviewed compatibility policy 采用 `coding-agent-writer-artifact-compatibility-policy/v1`，每个 grant 都是 source → target 的单向授权，并限定 `run-attempt`、`prepare`、`dispatch`、`observation` phase；policy 绑定当前 target identity、正整数 `policySequence`、UTC validity window（最长 31 天）、最多 256 个 grant，并拒绝 wildcard、未知字段、重复 JSON property、重复 grant、source=target、非 canonical identity 和非当前 target。policy raw bytes 先由 lowercase SHA-256 pin 固定，再由 `coding-agent-writer-artifact-compatibility-signature/v1` detached envelope 使用 `ecdsa-p256-sha256-p1363` 验证；签名输入以自定义 length-prefixed domain separation 绑定 envelope schema、policy schema、algorithm、`SHA-256(SPKI)` key ID 与 exact raw policy bytes。该编码受 DSSE PAE 启发但不与 DSSE wire-compatible。runtime/admission 只导入 P-256 SPKI 公钥，不包含私钥导入或签名路径。

CLI 的 `--target-artifact-root` 是必需参数，必须为 absolute deployment directory。admission 在 manifest 成功加载后、SQL source 创建和读取之前，用共享 `AgentWriterArtifactIdentityCalculator` 从该目录实际 bytes 重新计算 target identity。若无需跨 artifact grant，七项 compatibility 参数必须全部省略并保持 `ExactMatchOnly`；一旦配置任意一项，就必须同时提供 absolute policy/signature/trust-bundle path、policy/trust-bundle lowercase SHA-256 pin 与两个正整数 sequence floor。policy、signature、trust bundle 的读取都有界，拒绝 symlink/reparse point，并以双读 + SHA-256 fixed-time comparison 检测 same-length drift。usage/admission/runtime 诊断只输出 stable failure code，不得输出 artifact/policy/trust path、source/target/policy digest、signature、公钥或 key ID。

### 2.3 Command execution contract envelope 与 target-environment admission

`process/command` 的执行兼容证据使用 `DurableCommandExecutionContract`，与 semantic `InputHash` 分离。`InputHash` 仍只表示 action 输入语义，不能证明实际 backend、sandbox、lifecycle、capture、宿主 executable 或工具实现。schema `1` 是没有 target-environment、没有 tool artifact 的 historical base envelope；schema `2` 增加 target schema `1`/`command-target-environment/v1`，但仍不能证明 exact tool bytes；schema `3` 在 target v1 上增加 tool artifact；schema `4` 使用 target schema `2`/`command-target-environment/v2` 与 artifact；schema `5` 使用 target schema `3`/`command-target-environment/v3`、Docker v8 descriptor 与 artifact；schema `6` 使用 target schema `4`/`command-target-environment/v4`、Docker v9 descriptor 与 artifact；schema `7` 使用 target schema `5`/`command-target-environment/v5`、Docker v10 descriptor 与 artifact。schema `1`–`7` 都只允许 terminal historical/read-only restore，尤其 durable schema `6` + Docker v9 + target schema `4`/v4 不得按 current 配置重解释、回填或接管；任何 active historical command 都 fail closed。prepare 只创建 current schema `8`，并持久化：

- action-specific environment schema `2` 与 64 位 lowercase `CommandEnvironmentSha256`；
- actual backend：`host` 或 `docker`；
- backend-specific environment descriptor：Host v5 / Docker v11；
- backend contract：Host v1 / Docker v5；
- lifecycle contract：Host process v1 / Docker durable-container v5；
- capture contract：Host process v1 / `codingagent-command-capture/v1`；
- routing contract `command-execution-routing/dotnet-docker-otherwise-host/v1`；
- tool contract，且必须与 frozen action handler version ordinal exact 相等；该 protocol ID 只描述工具合同，不证明实现 bytes；
- deployment-level target schema `6`、descriptor contract `command-target-environment/v6` 与 64 位 lowercase `CommandTargetEnvironmentSha256`；
- target v6的 `host.executables`使用固定、按序集合：Host backend为宿主 `dotnet`、`git`，Docker backend为实际宿主 `git`；每项只包含 logical name、canonical path SHA-256、content SHA-256与 length，raw path不进入 attestation、SQL、日志或报告。Docker route还绑定 Docker v11 explicit-mTLS client profile、Docker executable identity、endpoint/certificate/config-path digests、CA unordered trust-set、leaf-first verified client chain、client leaf DER/SPKI以及 expected daemon server leaf DER/SPKI双 pin。client chain只以 configured CA bundle为 custom-root trust，要求 `clientAuth`、禁用 certificate download并拒绝缺 intermediate、不可信 issuer、同 subject错 key/signature和多余未参与 verified chain证书；private key只证明首张 leaf匹配并进入进程私有 immutable snapshot，其 bytes不进入 identity或输出。启动 Docker CLI前的有界 TLS peer probe保留 hostname/SAN，使用 configured CA custom-root，要求 `serverAuth`、禁用 downloads、使用固定 verification time并 fixed-time同时比较两个 server pin；任一失败时 CLI invocation为零。同 key续签但 leaf DER变化仍 fail closed。probe与 Docker CLI使用独立 TLS连接，因此仍有有限 TOCTOU，尚未把 pin验证和 Docker API请求在同一连接原子绑定。Docker executable identity验证 logical name/path/content/length但不证明 publisher/signature/supply-chain provenance；
- exact tool artifact schema `1` 与 64 位 lowercase `CommandToolArtifactSha256`，其 binding 固定为 reviewed manifest 的 `target-writer-artifact/v1`。

SQL在 `AgentActionOperations`上使用15个 nullable字段与 trusted CHECK。legacy command允许**全部字段均为 `NULL`**，表示历史执行环境无法证明；migration不设置 default，也不根据当前配置、manifest、target evidence、路径或版本字符串 backfill。schema `1`–`5`保留早期 base/target/tool-artifact演进；schema `6`必须是 Docker v9 + target schema `4`/`command-target-environment/v4` + tool artifact；schema `7`必须是 Docker v10 + target schema `5`/`command-target-environment/v5` + tool artifact。schema `1`–`7`仅能作为 terminal historical/read-only，任何 active historical row都是 blocker。current schema `8`必须同时包含完整 base、environment schema `2`、Docker v11、target schema `6`/`command-target-environment/v6`三元组以及 tool artifact schema/digest pair。partial envelope、非 command action携带任一 execution/target/artifact字段、非法 digest、未知 backend或 backend-specific tuple不一致都 fail closed。`GetOrPrepare`/resume对 persisted schema-8 envelope与 current definition做 exact compare，不提供 historical fallback，也不能因当前配置相似而重建或替换历史值。

reviewed production manifest对 `process/command`固定 current durable schema `8`与 exact Docker tuple：environment schema `2`、environment descriptor `command-execution-environment/docker/v11`、backend/lifecycle v5、capture v1、routing v1、tool `dotnet-tool-command/v3`，并要求 target schema `6`/`command-target-environment/v6`、宿主 `git` executable identity、Docker v11 client TLS public-material identity、daemon server leaf/SPKI双 pin、`toolArtifactSchemaVersion=1`与 `toolArtifactBinding=target-writer-artifact/v1`。Host envelope即使结构上 current，也与 production manifest不兼容并报告 `UnsupportedCommandExecutionContract`。base command action的 missing、partial、digest/shape invalid分别报告 `MissingCommandExecutionContract`、`PartialCommandExecutionContract`、`InvalidCommandExecutionContract`；非 command action出现 metadata/evidence报告 `UnexpectedCommandExecutionContract`。target三元组和 tool artifact pair均使用独立 missing/partial/invalid/mismatch分类，aggregate count为精确分类数量。

target-environment admission 的八项 CLI 输入全部必需：`--target-environment-evidence`、`--target-environment-evidence-sha256`、`--target-image-digest`、`--target-environment-attestation-signature`、`--target-environment-attestation-trust-bundle`、`--target-environment-attestation-trust-bundle-sha256`、`--minimum-target-environment-attestation-sequence`、`--minimum-target-environment-trust-bundle-sequence`。evidence、signature、trust bundle 都必须是只读 absolute regular-file path；loader 在 SQL source 创建/读取前分别执行有界双读、SHA-256 drift compare 与 reparse-point rejection。evidence 与 trust bundle raw bytes 分别由 lowercase SHA-256 pin 固定，strict JSON 拒绝 duplicate/unknown property。schema `2` attestation 同时绑定 exact target image digest、reviewed replay manifest SHA-256、从 `--target-artifact-root` 重算的 target writer artifact identity 和 canonical descriptor；schema `1`、缺少签名或 partial input 不存在兼容降级。由 descriptor canonical bytes 导出的 `CommandTargetEnvironmentFingerprint` 进入 scanner。

`CommandEnvironmentSha256` 是 action-specific、包含每个 command settling context 的环境摘要；`CommandTargetEnvironmentSha256` 是 command-independent、deployment-level 目标摘要；`CommandToolArtifactSha256` 是 exact implementation artifact identity，三者不能互相替代。SQL source 不 SELECT/GROUP BY action-specific 或 target digest，它们只在 aggregate `CASE` 内做 canonical/equality 检查；tool artifact schema/digest必须作为 aggregate group identity 投影/分组，scanner 随后与 `_targetWriterArtifact` exact compare。report model、JSON/human output、issue description 与 remediation 均不暴露任何 digest。

当前 target evidence是独立 signer产生的 cryptographic attestation：signature精确覆盖 raw attestation bytes；`SHA-256(SPKI)` key ID必须与 canonical P-256 SPKI re-export一致；bundle/key validity、key revocation、`revokedAttestationIds`、bundle内 `minimumAttestationSequence`和两个 external floors全部 fail closed。私钥不得进入 runtime/container/Kubernetes Secret/Replay。schema-8 command把 exact in-process tool implementation与 target v6中的 Host executable identities、Docker v11 client TLS identity和 daemon server leaf/SPKI双 pin绑定到 admitted target writer artifact；Worker route admission重新解析 executable与 TLS material，任何 path/content/length、client certificate identity或 server pin漂移都会使本地 target与签名证据不一致并在 claim前 fail closed。client chain只用 configured CA custom roots、要求 `clientAuth`并禁用 downloads；启动 Docker CLI前的 TLS probe还执行 hostname/SAN、`serverAuth`、fixed verification time和 fixed-time双 pin比较，失败时不启动 CLI。signed attestation raw bytes digest还作为 deployment route，在 API Job create时冻结并由 Worker exact-route claim。该证据仍没有完整绑定 remote MCP/authenticated provider server/session identity、具体 workload/Pod/container instance lifecycle、runtime capture artifact、必要 node identity、TLS peer pin验证与 Docker API请求的同连接原子绑定，以及独立 durable anti-rollback。因此 protocol字符串、环境变量、raw path、assembly version、mutable tag、`InputHash`、expected/actual receipt相等、单个 digest或 policy grant都不能单独证明 active cross-build handoff安全；扫描器仍无条件把所有 active run/node/action计入 `ActiveRunCompatibilityUnprovable`。

### 2.4 Durable in-process Developer tool-session contract

`AgentDeveloperSessionCheckpoints` 使用四个 nullable 字段冻结 logical tool-session contract：`ToolSessionContractSchemaVersion`、`ToolSessionProtocolId`、`ToolSessionProviderId` 与 `ToolCatalogSha256`。current contract 是 schema `1`、protocol `codingagent-tool-session/v1`、provider `codingagent-developer-tools/in-process/v1`，catalog digest 必须是 exact 64 位 lowercase hexadecimal SHA-256。新 checkpoint 必须写 current exact contract；migration 不设置 default、不使用 `WITH VALUES`、不回填 legacy row。trusted CHECK 只接受四列全 `NULL`，或四列全部非 `NULL` 且 exact current/canonical。

logical session identity 只绑定 session ID、generation 与 exact contract，可派生稳定 SHA-256；它刻意不包含物理 workspace、路径、endpoint、凭据、process/container instance。active legacy 全 `NULL` session 无法证明工具目录或 provider，不能由当前 runtime 自动恢复或继续执行工具；partial/malformed 合同是 integrity failure；valid 但非 current exact contract 是 compatibility failure。Completed legacy patch 已经有 immutable result 时只允许只读恢复，不会重新执行工具。当前证明范围仅覆盖 in-process Developer provider；remote MCP/authenticated provider 的 server identity、认证主体、capability snapshot 与 session binding 尚未闭环。

Replay 的第五个 aggregate-only 结果集只扫描 `Prepared`/`Materialized` checkpoint 且 parent run 为 `Running` 或 unknown/illegal state 的记录，互斥分类为 `MissingDeveloperToolSessionContract`、`PartialDeveloperToolSessionContract`、`InvalidDeveloperToolSessionContract`、`UnsupportedDeveloperToolSessionContract`。SQL 不投影或分组 catalog digest，报告只包含扫描总数、compatible 数和固定 issue/count，不输出 digest、SessionId、路径、endpoint 或凭据。

### 2.5 Durable LLM response replay identity

manifest v2 额外列出五个 production LLM response contract：`llm.task-plan`、`llm.code-patch`、`llm.developer-action`、`llm.patch-judge-decision` 与 `llm.review-result`。每项都要求以下六元组 ordinal exact match，不提供别名、范围或“兼容 parser”回退：

```text
ActionType
HandlerVersion
ResponseContractId
ResponseContractVersion
ParserVersion
ValidatorVersion
```

当前 production tuple 使用 `llm/json-completion`、`semantic-kernel-json/v10`、对应 response contract v1、`strict-json-single-object/v1` 与各自 validator v1。v10 operation input identity 分别绑定冻结的 `openai-endpoint/v2` endpoint fingerprint 与 `openai-transport/v8` transport fingerprint；后者覆盖 canonical proxy/direct、single explicit CONNECT、无 ambient proxy/retry/redirect/cookies/credentials/decompression、HTTPS proxy TLS policy、连接生命周期、request/response 各 16 MiB hard limit、process-shared 64 MiB request-buffer budget（64 waiter、5 秒 weighted FIFO、fail-fast transient-allocation-accounted growth、retained-until-content-disposal）以及 process-shared 64 MiB response-buffer budget（64 waiter、5 秒 strict FIFO、每个响应完整预留 16 MiB、正常 retained-until-content-disposal、读取失败立即释放）。request-buffer admission/growth 的网络前 definitive failure 固定为 `local_request_buffer_admission` / `request_buffer_unavailable`；provider headers 后的 response-buffer admission failure 固定为 `local_response_buffer_admission` / `response_buffer_unavailable`，不能据此断言远端未执行或未计费。strict parser 固定单一根对象、case-sensitive/unknown-property/duplicate-property fail closed、canonical enum、required constructor/nullability 约束与最大 JSON 深度 `64`。修改任一 handler/response/parser/validator 或 transport identity 语义都必须发布新 identity；**禁止把历史 `AgentLlmOperations` label 或 v2/v3/v4/v5/v6/v7 transport input 改成当前版本来伪造兼容**。

Replay 的第四个 aggregate-only 结果集读取 `AgentLlmOperations`。状态 `0 Prepared`、`1 Dispatched`、`2 RawObserved`、`3 Verified` 都进入扫描，状态 `4`/`5` 的 terminal rejected/indeterminate 记录不进入 replay-compatible count，未知或非法状态仍作为 invalid aggregate fail closed。`Verified` 不能省略：Worker cache hit 会在返回前重新反序列化 durable canonical response 并验证 canonical round-trip，因此 parser/response contract drift 仍会破坏恢复。

任何 LLM tuple change 都必须先冻结入口，停止新 claim，让旧 Worker 把状态 `0`–`3` 的 operation drain、完成或按受 fencing 保护的审批流程隔离，再运行目标版本 preflight 并一次性部署单一 Worker 版本。当前 v5 → v6 transition 必须明确处置所有非终态 v5 LLM operation，禁止 v5/v6 Worker 混跑；`openai-transport/v2`/`v3` operation 也不得伪 backfill 为 v4。同 endpoint/model/prompt 下的 proxy、连接池或 handler policy 漂移不得绕过该 gate。报告只输出 LLM group/record/compatible counters 与固定 issue/count，不输出敏感 tuple/payload/model route。

`ActiveRunCompatibilityUnprovable.count` 是受影响的 **run + node + action 扫描记录总量**，不是 unique run 数。例如 2 条 run、3 条 node、5 条 action 会报告 `count=10`；一组 run/node/action 会报告 `count=3`。

因此当前 schema v2 仍不允许 active cross-build handoff。writer-policy 与 target-attestation 两条 detached signature/public trust chain、key/policy/attestation revocation 与 monotonic sequence floors 已落地；但只有受保护控制面能防止 floors 随 policy/attestation/bundle 被整体回滚，当前实现不宣称硬件级或独立 durable anti-rollback。剩余 durable contract evidence、concrete workload/container-instance identity 与真实 SQL/Docker/Kubernetes 故障场景零强制 skip 验收完成后，才可以重新评审此 blocker。

## 3. 最小 SQL 权限

为每次发布创建临时 SQL 身份，只授予以下七张表的对象级 `SELECT`：

```sql
GRANT SELECT ON OBJECT::agent.AgentJobs TO [replay_preflight_identity];
GRANT SELECT ON OBJECT::agent.AgentRunAttempts TO [replay_preflight_identity];
GRANT SELECT ON OBJECT::agent.AgentNodeExecutions TO [replay_preflight_identity];
GRANT SELECT ON OBJECT::agent.AgentActionOperations TO [replay_preflight_identity];
GRANT SELECT ON OBJECT::agent.AgentActionObservations TO [replay_preflight_identity];
GRANT SELECT ON OBJECT::agent.AgentLlmOperations TO [replay_preflight_identity];
GRANT SELECT ON OBJECT::agent.AgentDeveloperSessionCheckpoints TO [replay_preflight_identity];
```

不得授予：

- `INSERT`、`UPDATE`、`DELETE`；
- schema/database ownership；
- DDL、impersonation 或应用运行时写权限；
- migration 身份、Worker 身份或共享管理员身份。

工具会强制 `ApplicationIntent=ReadOnly`、禁用 connection pooling 和 connect retry，并在单个 `Serializable` transaction 中执行一批 aggregate-only SELECT；但 `ApplicationIntent=ReadOnly` **不是权限边界**。真正的权限边界只能由 SQL Server grants/denies 提供。`Serializable` 可能阻塞 writer，所以执行期间必须保持入口冻结且 Worker 为零。

查询不会投影 durable IDs、node/action key、path、command、prompt、raw/parsed response、model route、payload、receipt、input/output/verification hash、lease owner、fencing token 或连接串。它使用 `LEFT JOIN`/`OUTER APPLY` 保留 orphan/incomplete parent 形状，显式纳入 unknown status，并禁止 `TOP/OFFSET/FETCH/LIMIT` 截断。

## 4. 正式执行顺序

1. 固定目标 source commit、exact production image digest、reviewed manifest raw bytes/SHA-256、目标 deployment root，以及 schema-2 target-environment attestation/signature/trust-bundle raw bytes、evidence/trust-bundle SHA-256、attestation ID/sequence/有效期、bundle sequence/有效期、signing key ID/有效期/吊销状态、`revokedAttestationIds`、bundle 内 minimum attestation sequence、两个外部受保护 sequence floor与审批记录。attestation 中的 target image、target writer artifact identity、manifest SHA-256 与 canonical descriptor 必须来自同一受评审 release。若使用 reviewed compatibility policy，同时固定 policy/signature/trust-bundle raw bytes、policy/trust-bundle SHA-256、policy ID/sequence/有效期、bundle sequence/有效期、signing key ID/有效期/吊销状态、两个受保护 sequence floor 与审批记录。所有私钥只允许存在于 offline/release signing boundary。
2. 冻结 API/队列的新提交；记录冻结时间和发布工单。
3. 停止旧 Worker 新 claim，等待旧 Worker drain；确认所有旧 Pod 已终止。
4. 从 SQL 与监控确认 `Running` run、active node、active action 全部为零，并确认 `AgentLlmOperations` 中状态 `0 Prepared`、`1 Dispatched`、`2 RawObserved`、`3 Verified` 的历史 response tuple 均由 reviewed manifest v2 接受；任何 handler/response/parser/validator 变更都必须先由旧 Worker drain，禁止直接改历史 tuple label。active legacy operation 若 `ExpectedReceiptSchemaVersion IS NULL`、任一 writer identity pair 为双 `NULL`，command execution envelope 为全 `NULL`，或 active Developer checkpoint 的 tool-session 四元组全 `NULL`，只能由原兼容 Worker drain，或按批准流程以当前有效 lease/fencing 转入 `ManualRecovery`；不得设置 default、按 action type/manifest/tag/protocol/current image/current tool catalog 猜值或直接 `UPDATE`。partial/invalid writer pair、partial/invalid/unsupported command envelope、partial/invalid/unsupported Developer tool-session contract 与 compatibility denial 都是 blocker；route 也必须完整有效且与本次 admitted signed attestation raw-byte digest exact相等；legacy route双 `NULL`、partial/invalid或 mismatch都阻断。即使四阶段 signed reviewed grant、expected receipt、schema-8 command envelope、target-v6 exact digest admission与 Docker v11 client/TLS public-material identity、deployment-level exact route 和 in-process Developer tool-session contract 有效，remote MCP/authenticated provider session identity、具体 workload/Pod/container instance lifecycle/capture runtime evidence、TLS peer pin验证与 Docker API请求的同连接原子绑定和独立 durable anti-rollback仍不充分，也必须 drain。不要通过直接改 status、lease、fencing token、receipt/hash/digest 或删除 journal row 来制造“归零”。
5. 创建临时 SELECT-only SQL 身份并通过 Secret 注入连接串。
6. 从 **目标 digest 的 production image** 运行工具：

```bash
set +e
export CODING_AGENT_REPLAY_PREFLIGHT_CONNECTION='<SELECT-only SQL connection>'

dotnet /opt/coding-agent/tools/replay-contract-preflight/CodingAgent.ReplayContractPreflight.dll \
  --manifest /opt/coding-agent/replay-contract-manifests/coding-agent-worker-v1.json \
  --target-artifact-root /app \
  --target-environment-evidence /run/release/command-target-environment-attestation.json \
  --target-environment-evidence-sha256 "$PINNED_TARGET_ENVIRONMENT_EVIDENCE_SHA256" \
  --target-image-digest "$TARGET_IMAGE_DIGEST" \
  --target-environment-attestation-signature /run/release/command-target-environment-signature.json \
  --target-environment-attestation-trust-bundle /run/release/command-target-environment-trust-bundle.json \
  --target-environment-attestation-trust-bundle-sha256 "$PINNED_TARGET_ENVIRONMENT_TRUST_BUNDLE_SHA256" \
  --minimum-target-environment-attestation-sequence "$MINIMUM_TARGET_ENVIRONMENT_ATTESTATION_SEQUENCE" \
  --minimum-target-environment-trust-bundle-sequence "$MINIMUM_TARGET_ENVIRONMENT_TRUST_BUNDLE_SEQUENCE" \
  --connection-string-env CODING_AGENT_REPLAY_PREFLIGHT_CONNECTION \
  --timeout-seconds 600 \
  --json \
  > /work/release-evidence/replay-contract-preflight.json
code=$?
set -e
```

7. 保存原始 stdout 报告、stderr、exit code、manifest raw bytes/hash、target-environment attestation/signature/trust-bundle raw bytes、evidence/trust-bundle hash、deployment-route versioned object name、外部 sequence floors 的控制面版本、source commit、目标 image digest、workflow revision、runner/OIDC provenance、开始/结束时间和 SQL identity 审批记录。target/environment digest、signature、public key、key ID 与 attestation ID 不得复制到报告、issue 或普通日志。
8. 只有 `code=0` 才能继续 Evaluation Gate 和 rollout。任何其他 code 都保持冻结。
9. 创建新的 `immutable: true`、versioned deployment-route Secret，只含 evidence/signature/public trust-bundle/replay-manifest；同步 patch API/Worker Pod template和共享 pins。`subPath` 不热更新，禁止原地改旧 Secret或只 rollout一侧。
10. API rollout后验证新 Job frozen route，再按 Worker `Recreate`一次性部署单一版本；确认旧 Pod已终止、Worker只 claim exact-route Job，完成 ready、synthetic、lease/fencing与恢复验证后再恢复提交。
11. 撤销/删除临时 SQL 身份；按回滚窗口保留旧 route object，再依 retention移除。

不要把连接串作为命令行参数。参数解析拒绝所有参数重复，防止 wrapper/注入层以“最后一个值覆盖前一个值”的方式改变受评审调用。八项 target-environment attestation 参数始终必须完整提供；schema `1`、unsigned 或 partial 配置不会降级为旧 evidence-only 模式。若需要跨 artifact grant，还必须一次性提供以下完整七参数；缺少任意一项都以 usage error fail closed：

```bash
  --compatibility-policy /run/release/compatibility-policy.json \
  --compatibility-policy-sha256 "$PINNED_POLICY_SHA256" \
  --compatibility-signature /run/release/compatibility-signature.json \
  --compatibility-trust-bundle /run/release/compatibility-trust-bundle.json \
  --compatibility-trust-bundle-sha256 "$PINNED_TRUST_BUNDLE_SHA256" \
  --minimum-policy-sequence "$MINIMUM_POLICY_SEQUENCE" \
  --minimum-trust-bundle-sequence "$MINIMUM_TRUST_BUNDLE_SEQUENCE"
```

target-environment 的两个 floor 与 compatibility policy 的两个 floor都必须由受保护发布控制面提供正整数，不能从待验证 attestation/policy/trust bundle 自身推导。API、Worker、container、Kubernetes runtime Secret 与 Replay 工具都不得持有任何 signing private key。Kubernetes runtime 的四个 artifact固定为 `/opt/coding-agent/deployment-route/` 下的只读单文件 `subPath`；普通 Secret/ConfigMap目录投影的 symlink会被 loader fail closed。

## 5. Exit codes

| Code | 含义 | 发布动作 |
|---:|---|---|
| `0` | 扫描完整且没有 metadata blocker | 保存 evidence，继续下一 Gate |
| `2` | CLI 使用错误 | 修正受评审命令；不得进入 rollout |
| `3` | manifest、target attestation/trust、compatibility policy/trust 被拒绝，或 journal metadata 有 blocker | drain、隔离或走批准的恢复流程；按 stable `target_environment_trust_error` / `compatibility_policy_error` / `compatibility_trust_error` code 修复发布输入，禁止原地改 evidence |
| `4` | manifest/read/schema/permission/query/cancellation/internal failure 导致扫描不完整 | 当作未知风险；修复读取条件后重新完整执行 |

`scanCompleted=false` 永远返回 `4`，不能因为当前已读取的局部结果为空而返回成功。unknown run/node/action status、缺表、缺 SELECT 权限、结果集 shape 不完整与 cancellation 都不会被解释为 compatible。

## 6. 报告与发布证据

JSON 报告只包含：

- report schema、生成时间；
- manifest ID/SHA-256 与目标 protocol；
- scan completion/failure code；
- run/node/action、deployment-route 与 Developer tool-session aggregate group/record count；
- compatible record count；
- 固定 issue code、aggregate count、固定 summary/remediation。

报告不包含 row identity 或敏感业务内容，尤其不会输出 `WriterArtifactSha256`、`CommandEnvironmentSha256`、`DeploymentRouteSha256` 或 `ToolCatalogSha256`；manifest SHA-256 与目标 image digest 只作为发布 evidence 在受控记录中保存。metadata-only 报告仍不能单独证明发布安全；必须与下列 evidence 绑定保存：

- exact production image digest，而不是 mutable tag；
- manifest raw bytes 与独立计算的 SHA-256；
- source commit、workflow revision、CI run/attempt；
- runner identity/OIDC subject 与 build attestation；
- 完整 stdout/stderr、exit code 和时间窗口；
- drain 证据、旧 Pod 终止证据和 SQL 身份审批/撤销记录。

失败后如需重跑，必须保存所有 attempt、退出码和 artifacts，并记录批准理由。禁止覆盖失败 evidence、删除失败 attempt 或只上传最好的一次结果。

## 7. CI 与镜像合同

`production-ci.yml` 执行以下固定 Gate：

- locked restore/build/publish Replay Preflight；
- 把 reviewed manifest 原始 bytes 打包进 artifact 并生成 SHA-256；
- 对 published DLL 执行 `--help` smoke；
- 运行 `tools/ci/validate_replay_contract_preflight.py` 与 mutation tests；
- 使用真实 SQL Server service，并设置 `CODING_AGENT_REQUIRE_SQL_TESTS=true`，使 SQL integration tests 不允许 skip；
- 构建 production image 后，以 `--network none --read-only` 执行镜像内 DLL `--help`；
- 从镜像读取 manifest，并与源码 reviewed bytes 做 exact `cmp`；
- 上传 Replay Preflight artifact。

本地没有 SQL Server、Docker daemon、Kubernetes、GHCR/OIDC/Cosign/Rekor 时，SQL/Docker/cluster 测试可能 skipped 或无法运行。这种本地 green 只证明静态合同与不依赖外部服务的测试，不是生产验收。只有 `.github/workflows/production-ci.yml` 使用真实服务，并在 `CODING_AGENT_REQUIRE_SQL_TESTS=true` 等强制条件下让所有 mandatory suites 零 skip 通过，才可计入生产验收；任何强制测试 skip、服务降级或静态替代都保持 Gate 未满足。

## 8. 故障处理

- `MissingWriterArtifactIdentity`：run-level pair 为 legacy 双 `NULL`；禁止从环境变量、tag、protocol version、当前目录或目标镜像反推历史 digest，只能由原兼容 Worker drain，或走受 fencing 保护的 `ManualRecovery`。
- `UnsupportedWriterArtifactIdentitySchema`：持久化 schema 不是当前 reader 支持的 `1`；使用明确支持该 schema 的受评审 preflight/Worker，或 drain/隔离，禁止改 schema 值伪装兼容。
- `InvalidWriterArtifactIdentity`：identity 为 partial pair，或 digest 不是 64 位 lowercase hex；按 journal integrity blocker 处理，不得补齐、规范化或替换 digest。
- `MissingCommandExecutionContract`：legacy command execution envelope 全 `NULL`；历史 environment/backend/tool 不能从 `InputHash`、当前 Worker、manifest、tag 或现有 receipt 反推，禁止 backfill，只能 drain 或 fenced `ManualRecovery`。
- `PartialCommandExecutionContract` / `InvalidCommandExecutionContract`：envelope 不完整、digest 非 canonical、schema/backend tuple 非 current 或 tool contract 与 frozen handler 不一致；保全原值并隔离，禁止补齐、规范化或替换。
- `UnsupportedCommandExecutionContract`：envelope 自身 current，但与 reviewed production manifest 的 exact Docker tuple 不同；选择 exact compatible target 或 drain，不能把 Host/其他 Docker tuple改列“对齐”。
- `UnexpectedCommandExecutionContract`：非 command action 携带 command metadata/evidence；按 journal integrity blocker 隔离，不得删除字段制造通过。
- `MissingCommandTargetEnvironmentContract`：command schema-2 target 三列全 `NULL`，或 active schema-1 historical envelope 缺少 current target admission；禁止从当前配置、manifest 或 evidence 反向 backfill，active command 必须 drain/隔离。
- `PartialCommandTargetEnvironmentContract` / `InvalidCommandTargetEnvironmentContract`：target 三元组不完整、schema/descriptor 非 current 或 digest 非 canonical；保全原值并隔离，禁止补齐、lowercase 或替换。
- `CommandTargetEnvironmentMismatch`：persisted deployment-level target digest 与本次 digest-pinned target evidence 不一致；选择 exact compatible release 或 drain，禁止改 SQL/evidence 让其“对齐”。
- `MissingDeveloperToolSessionContract`：active Developer checkpoint 的四列全 `NULL`；历史 catalog/provider/session contract 不能从当前工具目录、代码、路径、endpoint 或 completed result 反推，禁止 backfill，只能由原兼容 Worker drain 或 fenced `ManualRecovery`。
- `PartialDeveloperToolSessionContract`：四列只存在一部分；按 journal integrity blocker 保全原值并隔离，禁止补齐。
- `InvalidDeveloperToolSessionContract`：schema/protocol/provider/digest malformed 或非 canonical；禁止规范化、lowercase 或替换为 current 值。
- `UnsupportedDeveloperToolSessionContract`：合同自身完整有效但不是 current in-process exact contract；选择明确支持该合同的受评审 runtime，或 drain/隔离，不能改列“对齐”。
- `MissingDeploymentRouteIdentity`：Job route 双 `NULL`，包括 legacy记录；保持 unknown且不可领取，禁止从当前 evidence、Pod metadata、image/tag或环境变量 backfill。
- `PartialDeploymentRouteIdentity` / `InvalidDeploymentRouteIdentity`：route pair不完整、schema非 `1` 或 digest非 canonical lowercase SHA-256；保全原值并隔离，禁止补齐、lowercase或替换。
- `DeploymentRouteMismatch`：Job frozen route与本次 admitted signed attestation raw-byte digest不同；选择 exact-route release或隔离，禁止改 SQL/evidence制造匹配。
- `ActiveRunCompatibilityUnprovable`：即使 run-attempt/prepare/dispatch/observation identity、signed reviewed grant、schema-8 command execution envelope、target-v6 exact digest admission、Docker v11 client/TLS public-material identity、deployment-level exact route 与 in-process Developer tool-session contract 都完整有效，仍缺 remote MCP/authenticated provider server/session identity、具体 workload/Pod/container instance lifecycle/capture runtime evidence、TLS peer pin验证与 Docker API请求的同连接原子绑定和独立 durable anti-rollback；继续保持冻结，让旧版本 drain，或将整个 Job 隔离到批准的兼容 recovery Worker；不要让新 Worker 接管。
- `MissingExpectedReceiptContract`：表示 legacy `NULL` 或非法非正值。禁止依据 manifest、当前 handler、action type 或 actual observation 补写；只能由原兼容 Worker drain，或走受 fencing 保护的 `ManualRecovery`。
- `ExpectedReceiptContractMismatch`：frozen expected 与 reviewed target contract 不一致；不得改列“对齐”目标版本，必须 drain、选择 exact compatible target 或隔离恢复。
- `ObservationContractMismatch` / duplicate/incomplete：actual observation schema/type/writer 或 lifecycle 与 frozen expected/manifest 不一致；隔离 operation 并保全 receipt evidence，不要重写 receipt/hash。
- `RunAttemptNotRunning` / parent lifecycle issue：按 append-only evidence 和恢复流程修复生命周期；禁止只改 child/parent status 来消除统计。
- unsupported protocol/schema/contract：使用 exact compatible target，或 drain/隔离对应执行；manifest 只能在真实 replay review 后增加 exact tuple。
- `QueryFailed` / `InvalidSourceShape`：核对七表 schema 与七项 SELECT grant，确认没有走 replica lag/不一致快照；完整重跑。
- timeout/cancellation：视为 incomplete，不得沿用局部报告。

## 9. 从同类系统借鉴的边界

- [The Update Framework specification](https://github.com/theupdateframework/specification) 提供 metadata version/expiry、trusted keys 与 rollback/freeze attack 防护的设计基线；本项目仅采用 key validity/revocation、bundle expiry 与受保护 sequence floor 思路，不声称实现 TUF repository/metadata workflow。
- [DSSE](https://github.com/secure-systems-lab/dsse) 提供 pre-auth encoding/domain separation 思路；本项目使用自定义 length-prefixed signing input，不是 DSSE envelope 或 wire-compatible 实现。
- [Sigstore protobuf specifications](https://github.com/sigstore/protobuf-specs) 与 [root-signing](https://github.com/sigstore/root-signing) 展示 public trust material、key rotation 与 trusted-root 发布边界；本项目只加载 SHA-256 pinned SPKI trust bundle，不使用 Fulcio/Rekor，也不宣称 Sigstore compatibility。
- [in-toto Attestation](https://github.com/in-toto/attestation) 与 [SLSA verifier](https://github.com/slsa-framework/slsa-verifier) 提供 typed statement、trusted identity 和 policy-driven verification 思路；本项目 schema 是专用 compatibility admission，不是 in-toto Statement/SLSA provenance。
- [Temporal Worker Versioning](https://docs.temporal.io/worker-versioning) 把 deployment/version、current/ramping routing 和 workflow compatibility 作为显式控制面概念。本项目当前没有同等级的 persisted target-artifact routing，所以只借鉴“版本与流量迁移必须显式治理”的原则，并采用更保守的 drain-only Gate。
- [LangGraph durable execution](https://docs.langchain.com/oss/python/langgraph/durable-execution) 与 [Functional API](https://docs.langchain.com/oss/python/langgraph/functional-api) 说明 checkpoint/resume 仍要求对非确定性或有副作用的工作使用合适的 task/持久化边界。本项目据此把 action/observation lifecycle 与外部副作用 receipt 分开，但不会把 checkpoint/journal 存在本身宣传成 physical exactly-once。
- [OpenHands runtime architecture](https://docs.openhands.dev/openhands/usage/architecture/runtime) 展示 agent server、event stream 与可隔离 runtime 的分层。本项目只借鉴 logical execution state 与 physical sandbox 分离，不把临时容器、路径或 runtime session ID 当作 durable artifact compatibility 证明。
- [Microsoft AutoGen Core](https://microsoft.github.io/autogen/stable/user-guide/core-user-guide/framework/distributed-agent-runtime.html) 提供 event-driven/distributed runtime 抽象；其 distributed runtime 文档本身标注为 experimental。本项目只借鉴消息与执行边界，不把 runtime 编排等同于 durable exactly-once、受支持的 build routing 或跨 build replay compatibility。

这些来源是工程参考，不是本仓库的生产认证，也不表示实现互相兼容。TUF/DSSE/Sigstore/in-toto/SLSA 的信任与 envelope 设计、Temporal 的显式 version routing、LangGraph 的 checkpoint/task 规则、OpenHands 的 runtime 隔离和 AutoGen 的 runtime 抽象都不能替代本项目自己的 SQL evidence、artifact compatibility admission 与真实故障验收。

## 10. schema v2 当前切片与 active handoff 准入条件

当前 replay schema v2 已完成：

```text
Action-level expected receipt:
  AgentActionOperations.ExpectedReceiptSchemaVersion nullable expand
  new operation writes a positive frozen expected value
  resume compares the current definition to the frozen expected value
  accepted observation actual schema must equal frozen expected
  legacy NULL fails closed and is never guessed/backfilled

Writer artifact identity/provenance and compatibility:
  compute target identity from actual deployment bytes with the shared calculator
  persist nullable run-attempt, prepare, dispatch, and observation writer identity pairs
  new writes require schema 1 + canonical lowercase SHA-256
  runtime and preflight use the same structured evaluator for all four phases
  exact identity or directional/phase-scoped/target-bound/time-bounded reviewed grant
  strict bounded policy JSON with positive policySequence and raw-byte SHA-256 pin
  detached ECDSA P-256/SHA-256 IEEE-P1363 signature over custom domain-separated input
  SHA-256 pinned SPKI public trust bundle with bundle/key validity and revocation
  SHA-256(SPKI) key ID, policy revocation, and protected policy/bundle sequence floors
  no private-key import/signing path in API, Worker, admission, or Replay runtime
  stable non-secret policy/trust failure codes; no path/digest/signature/public-key diagnostics
  legacy NULL is not backfilled; partial/invalid/unsupported fails closed
  deployment admission runs after manifest load and before SQL source creation/read

Command execution contract envelope and target/tool admission:
  execution evidence is independent from semantic InputHash
  schemas 1-5 retain earlier target/tool-artifact evolution; schema 6 is Docker v9 + target schema 4/command-target-environment/v4; schema 7 is Docker v10 + target schema 5/command-target-environment/v5; schemas 1-7 remain terminal historical/read-only
  active current handoff requires schema 8 with target schema 6/command-target-environment/v6/digest and tool artifact schema 1/digest
  persist actual Host/Docker backend and descriptor/backend/lifecycle/capture/routing/tool IDs
  tool protocol ID is distinct from exact implementation artifact identity
  resume/dispatch/reconcile exact-compare the frozen persisted schema-8 envelope; no legacy fallback
  legacy command all-NULL remains unknown and is never backfilled
  migration uses 15 nullable fields; partial/invalid/non-command envelope fails closed
  target schema 6/v6 binds Host dotnet+git or Docker-route Host git executable identities as logical name/path digest/content digest/length, plus the Docker v11 explicit-mTLS client-profile and TLS public-material identities
  Docker v11 treats the CA bundle as an unordered trust set and the client certificate bundle as a leaf-first verified chain; it pins client leaf DER/SPKI, uses a process-private immutable key snapshot after leaf-key matching, requires exact daemon server leaf DER and SPKI pins, and gates every protected Docker CLI launch on a custom-root hostname/SAN/serverAuth TLS probe; the remaining boundary is that probe and CLI use separate TLS connections
  raw executable paths are dispatch-only and are never persisted or reported
  schema-2 target attestation binds exact image + replay manifest + target writer artifact + canonical target-v6 descriptor
  raw attestation and trust-bundle bytes are independently SHA-256 pinned
  detached target-specific ECDSA P-256 signature and canonical SPKI trust bundle are mandatory
  bundle/key validity, key/attestation revocation, max seven-day lifetime, and internal/external floors fail closed
  target attestation schema 1 and unsigned/partial fallback are rejected; private-key import/signing is absent from runtime
  production manifest accepts exact durable schema 8 + environment schema 2 + Docker descriptor v11 + target schema 6/command-target-environment/v6 + backend/lifecycle v5 + capture-v1/routing-v1/tool-v3 plus target-writer-artifact/v1
  aggregate SQL exact-compares target digest and tool artifact; reports never expose any digest
  environment variables, paths, assembly versions, image tags, and protocol strings are not artifact identity
  this project-specific binding is not Sigstore/SLSA/in-toto/TUF compatibility
  Replay Preflight still unconditionally preserves ActiveRunCompatibilityUnprovable

Developer in-process tool-session contract:
  checkpoint persists nullable schema/protocol/provider/catalog-SHA-256 as one exact tuple
  new checkpoints require schema 1 + current protocol/provider + canonical catalog digest
  legacy all-NULL remains unknown and is never backfilled
  active legacy cannot execute tools; completed legacy patch is read-only recovery only
  partial/invalid/unsupported fails closed under runtime, SQL CHECK, and preflight
  logical identity binds session ID + generation + exact contract, not physical location/credentials
  aggregate SQL/report never projects or exposes catalog digest or SessionId
  remote MCP/authenticated provider server/session identity remains outside this proof
```

允许 active cross-version/cross-build handoff 前仍至少需要持久化并验证：

```text
protected release-control-plane custody for minimum policy/trust-bundle sequence floors
independent durable or hardware-backed anti-rollback if active handoff will rely on rollback resistance
deployment-level signed route evidence is implemented; preserve exact Job freeze/Worker claim semantics
expected receipt 与 handler/writer artifact 的完整 provenance binding
node writer artifact identity（适用时）
remote MCP/authenticated provider server/session identity and capability contract
protected, non-rollback custody for target-attestation/trust-bundle sequence floors
exact concrete deployment/container instance routing beyond deployment-level target digest
external/remote tool implementation, server identity, capability snapshot, and session binding beyond the in-process target writer artifact
container lifecycle instance evidence beyond the persisted lifecycle contract ID
command capture artifact-policy evidence beyond the persisted capture contract ID
```

还必须具备：

- compatibility policy 与 target-environment attestation 各自的 detached signature/trust bundle 严格版本、审批、offline private-key custody、public-key rotation/revocation、受保护 floors 与 rollback resistance；legacy expected receipt 或 writer identity `NULL` 明确禁止 backfill；
- 新旧 writer/replayer 的正向、负向与 mutation compatibility tests；
- 保持 signed attestation raw-byte digest 的 deployment-level Job freeze/Worker exact-route claim，不得退化为 tag/protocol string、Pod metadata或 mutable配置比较；
- 真实 SQL 并发、权限、断连、CHECK/constraint trust 和故障注入验证；
- 真实 Host/Docker lifecycle、fingerprint 与 command-capture 验收；
- 回滚时相同的 manifest/evidence Gate。

本地 query-shape、fake source、内存测试或因缺少 SQL Server/Docker 而 skipped 的结果只能证明仓库内合同，不能计为生产验收。只有 `.github/workflows/production-ci.yml` 在真实服务上执行全部强制测试且零强制 skip 通过，才构成生产验收证据的一部分。在上述剩余条件达成前，`ActiveRunCompatibilityUnprovable` 是生产安全边界，不是待优化掉的误报。

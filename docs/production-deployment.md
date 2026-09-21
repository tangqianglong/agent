# Production deployment

基础清单包含唯一的 `autoscaling/v2` `coding-agent-api` HPA。其 CPU utilization 目标为 65%，副本范围为 2–8；scale-up 在 60 秒内最多增加 100% 或 2 个 Pod，scale-down 使用 600 秒稳定窗口并在 60 秒内最多减少 25% 或 1 个 Pod。`api-deployment.yaml` 不声明 `spec.replicas`，以免重复 apply 把 HPA 管理的 scale subresource 重置为静态值。Worker 继续固定单副本且禁止 HPA，因为 cleanup custody 尚未分布式化且工作区使用 ReadWriteOncePod。真实集群验收必须额外证明 metrics 后端和 HPA conditions 正常；静态 schema 通过不能替代该现场验收。

# Coding Agent 生产部署指南

- 文档审查基线日期：2026-08-17
- Developer session lifecycle/cleanup 增量复核日期：2026-08-22
- Docker daemon identity/readiness/claim + operation admission 增量复核日期：2026-08-19
- Kubernetes 生产准入、安全身份隔离与 schema/security gate 复核日期：2026-08-21
- kind 真实 API Server server-side admission Gate 复核日期：2026-08-22
- signed deployment-route 挂载、Job 冻结与 exact-route 领取隔离复核日期：2026-08-22
- Worker command capability、Git hardened environment、profile 权限/ACL/并发 index turnover、退出清理、崩溃残留启动 reaper 与 Kubernetes drift contract 复核日期：2026-08-22
- Submission admission physical single-flight、hard deadline、cache jitter 与 Kubernetes exact contract 复核日期：2026-08-22
- Submission admission current-state telemetry 与 readiness deadline budget 增量复核日期：2026-08-22
- Readiness aggregate single-flight、6 秒 fail-closed deadline 与 retained-slot telemetry 增量复核日期：2026-08-22
- Kubernetes 目标集群只读验收 schema v8、strict kubeconfig target binding、私有稳定输入快照、独立主体/RBAC 与完整 ConfigMap data 摘要增量复核日期：2026-08-22
- Kubernetes 本地固定 strict schema bundle 与离线校验增量复核日期：2026-08-24
- Repository strict UTF-8/LF、NUL/BOM/reparse fail-closed Gate 增量复核日期：2026-08-25
- Event Archive 独立空目标恢复、SQL 最小权限与 restore evidence 增量复核日期：2026-08-25
- Event Archive restore artifact 隔离 attestation、密码学校验与 transient staging cleanup 增量复核日期：2026-08-25
- Event Archive prepared receipt、commit 后 readback、evidence recovery 与 SQL SELECT-only recovery identity 增量复核日期：2026-08-25
- Event Archive signed runtime observation、trust-bundle pin、revocation/expiry 与 sequence anti-rollback 增量复核日期：2026-08-25
- OTLP HTTPS、compression、transport identity、metric reader temporality、Kubernetes 单一配置源与 Collector/backend reset 边界增量复核日期：2026-08-25
- Windows Docker mTLS snapshot protected-DACL、内容/布局漂移与残留边界增量复核日期：2026-08-26
- SQL durable terminal projection 有界化、rejected-fence authority 与 cache soak 边界增量复核日期：2026-08-26
- Docker sandbox 子进程 runtime probe、mandatory evidence v4 与 release fail-closed 参数绑定增量复核日期：2026-08-26
- OTLP CA-only custom trust、API/Worker 独立 mTLS 身份、真实 Kestrel TLS wire 与 target acceptance init runtime evidence v6 增量复核日期：2026-08-26
- OTLP TLS material stable regular-file snapshot、文件身份/元数据复核与 startup 后 factory 独立重验证增量复核日期：2026-08-26
- OTLP startup/factory 共享证书语义策略、ordinary-file replacement 回归与缺失 EKU 兼容边界增量复核日期：2026-08-26
- OTLP exporter runtime material identity、到期 readiness、Windows service-account certificate store 生命周期与 Docker cached probe request-time single-flight 增量复核日期：2026-08-26
- Developer receipt signing capability、七天轮换预警、Worker-only readiness 与 pre-claim admission 增量复核日期：2026-08-26
- Active execution Developer receipt authenticated fail-closed 与 delayed fenced recovery 增量复核日期：2026-08-26
- External signer cancellation-aware async contract、typed provider transient failure 与 not-before 回归增量复核日期：2026-08-26
- HTTP 入站 transport 128 KiB ceiling、header/body deadline、connection/HTTP2 ceiling、408/413/415 与 Kestrel metrics 增量复核日期：2026-08-27
- HTTP 控制面 API namespace、SPA fallback、browser isolation headers、no-store 与 Kestrel implementation disclosure 增量复核日期：2026-08-27
- OpenTelemetry trace-context-only propagation、baggage fail-closed 与 resource/propagator environment shadowing 边界增量复核日期：2026-08-31

本文档说明 `AgentHost:Role=Api|Worker` 的生产拓扑。Kubernetes 清单不使用 `Combined`：API 与执行面按进程、凭据、存储挂载和网络权限分离。

### Repository text hygiene Gate

生产与 release quality-gate 必须在 checkout 后、安装 .NET SDK 与任何 restore/build/format/test 之前执行：

```bash
python3 tools/ci/validate_repository_text_hygiene.py .
```

验证器只依赖 Python 标准库，按稳定顺序、`followlinks=False` 遍历仓库。第一方 `.cs`、`.csproj`、`.slnx`、`.props`、`.targets`、`.json`、`.md`、`.py`、`.ps1`、`.sh`、`.sql`、YAML/TOML/XML/TXT、常用 dotfile、`Dockerfile` 与 `Dockerfile.*` 必须满足以下条件：

1. strict UTF-8，文件开头不得有 UTF-8 BOM；
2. 不得出现 NUL 或任意 carriage-return byte，换行只能是 LF；
3. 候选必须是最大 16 MiB 的 regular file，候选 symlink/junction、非 regular file、遍历路径中的 symlink/junction 都 fail closed；
4. `.git`、`bin`、`obj`、`artifacts`、`TestResults`、`node_modules`、包缓存和测试缓存等明确生成目录被剪枝，不得用这些目录承载发布输入；
5. 当前不对整个历史仓库强制 final LF。部分 vendored schema、lock/runtime snapshot 受外部或仓库内摘要固定，补换行属于内容升级，必须单独审查并同步摘要。所有本次新增或修改文件仍要求结尾 LF。

`ProductionWorkflowContractTests` 对 production/release 两个 workflow 固定 exact command、唯一出现次数与执行顺序；`validate_release_production_gate.py` 还会独立读取 release `quality-gate` step，mutation tests 证明删除或移到 restore 后会失败。`.gitattributes` 仍保留 LF checkout 规则，但它不是该 Gate 的替代：含 NUL 的源码可能被 Git 当作 binary，且 attributes 本身不会证明 strict UTF-8、无 BOM、无 symlink 或 bounded regular-file identity。

本 Gate 只证明被枚举的仓库文本输入在扫描时满足局部字节与文件类型合同。它不证明 Git object provenance、runner 没有被攻陷、构建工具可信、依赖无漏洞、镜像已签名，也不替代真实 SQL Server、Docker daemon、Kubernetes 或 OIDC/GHCR 发布验收。

### Event Archive restore artifact attestation Gate

`event-archive-restore` 不再由通用 `if: always()` evidence upload 直接暴露。只有 default-branch `push` 且 `test-build-scan` 全部成功时，低权限 build job 才上传 1-day transient staging artifact，并输出 immutable artifact ID 与 GitHub artifact digest。独立 `attest-event-archive-restore` job 绑定受保护的 `production-artifact` environment，权限精确为 `contents: read`、`id-token: write`、`attestations: write`；它不拥有 `actions: write`，而 staging cleanup job 不拥有 OIDC/attestation 权限。

Attestation job 必须按以下顺序 fail closed：

1. 按 immutable artifact ID 下载 staging，并设置 `digest-mismatch: error`，禁止 name/pattern 歧义；
2. 重新运行 restore artifact validator，要求 source artifact ID/digest、source commit、workflow ref、workflow SHA、default-branch ref、run ID/attempt 与 `production-artifact` environment 全部 exact match；default-branch push 要求 workflow SHA 与 source commit 相同；
3. 对 publication payload 的所有 regular files 生成 canonical filename-sorted SHA-256 manifest `subjects.sha256`，生成 strict custom predicate `.../attestations/event-archive-restore-publication/v1`；duplicate JSON、额外字段、symlink/reparse/hardlink/special file、CR/BOM/NUL、超限 subject manifest 均拒绝；
4. 由固定 immutable commit 的 `actions/attest` 对全部 subject 和 custom predicate 生成 bundle；仓库脚本随后重新验证 in-toto statement、predicate、全部 subject、唯一 DSSE signature、bundle 字节格式、attestation ID/URL 与 `publication.json`；
5. 最终 upload 前必须执行 GitHub CLI 密码学校验，绑定 repository、signer workflow、signer digest、source digest/ref、custom predicate type，并拒绝 self-hosted signer。

消费者必须从受保护 release record 取得 expected repository、workflow digest、source commit/ref 和 predicate type，不能只信 artifact 内自报值。例如在 publication 根目录执行：

```bash
gh attestation verify event-archive-restore/CodingAgent.EventArchiveRestore.dll \
  --repo OWNER/REPOSITORY \
  --bundle attestation-bundle.json \
  --signer-workflow OWNER/REPOSITORY/.github/workflows/production-ci.yml \
  --signer-digest 0123456789abcdef0123456789abcdef01234567 \
  --predicate-type https://github.com/OWNER/REPOSITORY/attestations/event-archive-restore-publication/v1 \
  --source-digest 0123456789abcdef0123456789abcdef01234567 \
  --source-ref refs/heads/main \
  --deny-self-hosted-runners
```

GitHub Enterprise Server 必须把 predicate URL 的 origin 替换为实际 `GITHUB_SERVER_URL`。`publication.json.localChecks.signatureVerifiedByPublicationScript=false` 不得改成 `true`：publication script 没有实现 Sigstore/Fulcio/Rekor 密码学验证，真实签名信任由上述 `gh attestation verify` Gate 承担。final artifact 上传成功或失败后，独立 cleanup job 以 `always()` 执行，只授予 `actions: write`、不 checkout，并按 immutable ID 删除 staging；仅 HTTP `204` 或已过期 `404` 通过，1-day retention 只是 workflow 取消/平台异常的兜底。

本地 Python 测试使用 synthetic bundle 验证 fail-closed parser、subject/predicate/metadata 绑定；C# workflow contract 与 actionlint 验证静态 job/permission/order。它们不等于真实 GitHub-hosted runner OIDC、Fulcio/Rekor、GitHub attestation API、environment protection 或 artifact deletion 已完成。首次生产启用必须保存真实 run URL、artifact ID/digest、attestation ID/URL、CLI verify 输出和 cleanup HTTP outcome。

本 Gate 还要求 `published-help.txt` 明确：prepared receipt 不是成功信号、SQL evidence recovery 使用独立 SELECT-only identity `coding_agent_event_archive_restore_recovery`、`ApplicationIntent=ReadOnly` 不是权限边界。SQL payload validator 同时固定 write/recovery role 对 marker/Jobs/Events 的最小 GRANT、target mutation DENY、`ALTER ANY USER/ROLE`、`TAKE OWNERSHIP` 与 `EXECUTE` DENY，并拒绝不存在的 database-wide `IMPERSONATE ANY USER` token；删除任一 help/role contract 或重新注入该 token 的 mutation test 必须失败。这仍只是发布物静态/本地 synthetic 证据。真实 SQL recovery 必须在设置 `CODING_AGENT_REQUIRE_SQL_TESTS=true` 的 mandatory SQL job 中零 skip，并另做生产权限继承、ownership chaining、module signing、HA 与故障注入验收。

### Kubernetes Gate 分层

生产发布现在把 Kubernetes 验证拆成三层，且顺序固定：

1. `tools/ci/validate_kubernetes_manifests.sh` 使用 checksum-pinned Kustomize、Kubeconform 和 KubeLinter，生成 `artifacts/kubernetes/rendered-base.yaml` 并完成受约束的 render、strict schema 与 security lint；
2. `tools/ci/validate_kubernetes_cluster_admission.sh` 下载并校验 kind `v0.32.0` 与 kubectl `v1.36.1`，以 digest 固定的 `kindest/node:v1.36.1` 创建一次性单节点集群。脚本先把 `deploy/kubernetes/namespace.yaml` 真实写入 API Server，使 `restricted:v1.36` Pod Security 标签成为后续请求的实际 admission 状态，再对 rendered base、SQL migration Job、cleanup rollback preflight Job 与 submission admission control Job 共四个输入执行 `kubectl apply --server-side --dry-run=server`；
3. 应用 reviewed production overlay 并等待真实 rollout 后，由 `tools/ci/run_kubernetes_target_acceptance.py` 使用独立、短期、最小权限 ServiceAccount 对 exact target cluster 生成 read-only snapshot，再由 `tools/ci/validate_kubernetes_target_acceptance.py` 在同一组受保护期望值下验证 `coding-agent-kubernetes-target-acceptance/v10` evidence。完整 ConfigMap `data` 摘要必须预先由 `tools/ci/calculate_kubernetes_target_config_digests.py` 从受保护 release-rendered JSON 计算；NetworkPolicy expectation 则必须由 `tools/ci/calculate_kubernetes_target_network_policy_digest.py` 从 absolute、strict `v1/List` release-rendered JSON 计算。该 List 只能包含目标 Namespace 的 exact 六个 `networking.k8s.io/v1` NetworkPolicy，并要求受审的 exact `name`/`namespace` metadata shape。canonical HTTPS API Server origin、解码后 cluster CA bytes SHA-256 与 NetworkPolicy digest 都必须由本次 kubeconfig/live target 之外的受保护发布控制面固定。

第一层的工具下载缓存只存放已通过固定 SHA-256 校验的归档或可执行文件；每次 cache hit 都重新计算 SHA-256，损坏或被替换的条目会被忽略并重新下载，写入则先经随机 staging 文件复验再原子替换。`production-ci` 使用 commit-pinned `actions/cache` 恢复该目录并设置 `continue-on-error`；高权限 `release-image` tag 发布路径则不恢复任何跨运行 Actions cache，并显式关闭 `setup-node` 的 package-manager cache，因此缓存服务或先前运行不能向正式镜像发布 Gate 注入可执行工具。缓存只是可靠性/性能层，不是信任根；Kustomize、Kubeconform、KubeLinter 的版本和摘要仍由仓库合同固定。 Windows cache publisher 使用同目录的短 GUID staging leaf，避免深层持久化 cache root 与 digest-qualified 文件名组合超过传统 MAX_PATH；staging 和最终文件仍分别复验 SHA-256 后才原子替换。运维可通过 `CODING_AGENT_KUBERNETES_TOOL_CACHE` 指定持久化目录，Windows PowerShell 入口使用同一语义。Kubeconform 不再下载远程 schema：两条入口先运行 `verify_kubernetes_schema_bundle.py`，对仓库内十三个 Kubernetes `1.36.0` strict schema、上游 license、README、exact entry set、UTF-8/LF、reparse 状态、长度与 SHA-256 做 fail-closed 校验；来源固定到 `yannh/kubernetes-json-schema` commit `c8f4e61c63bc529749125ac566bccc6986e08d45`，manifest SHA-256 为 `550b7bae217330e93e0398fc9ca452b200d3aa906b69038ac005a55256e0eba2`。Kubeconform 只接受本地 `v1.36.0-standalone-strict/{{.ResourceKind}}{{.KindSuffix}}.json`，仍由跨平台 `run_bounded_process.py` 限定为 180 秒以防工具自身卡死；超时返回 124 并使 Gate 失败，工具自身卡死不能无限占用 CI runner。原生执行器复用 `bounded_verifier_process.py`：stdout/stderr 各自最多 4 MiB，超出上限即拒绝而不是截断后通过；输出捕获或清理失败返回 125，任何失败都不转发部分输出。180 秒覆盖启动、直接子进程退出与双管道 EOF，之后最多另等 5 秒清理直接子进程；清理关闭父进程管道端点，不因后代继承输出管道而无限等待，但不发现或终止后代进程，不能作为进程树隔离沙箱，也不保证同步系统启动调用或上游输出消费者阻塞的墙钟上限；任何远程 schema fallback 都由 repository contract 拒绝。因此 GitHub schema 可用性不再是静态 manifest Gate 的运行时依赖，网络只用于首次获取 checksum-pinned 工具（或工具缓存 miss）。基础清单还定义两个非抢占式、非默认、cluster-scoped PriorityClass：API=`100000`、Worker=`90000`，两者均为 `preemptionPolicy: Never`；运维变更必须同时验证 class 存在、Deployment 引用精确且 API 值高于 Worker，不能依赖默认的 `PreemptLowerPriority`。

原生执行器还在完整、有界输出物化后、向调用者交付前重新检查同一个单调时钟截止时间：观察时间达到或超过 deadline 就返回 124，不依赖 asyncio 定时器是否及时回调。已完成的 future、非零子进程退出码或延迟到达的 EOF 都不能绕过该检查；此前已记录的捕获失败分类保持不变，清理失败仍优先返回 125。该检查是结果准入规则，不是对同步操作的硬实时隔离，也不提供进程树终止保证。

第二层会把 kind/kubectl/server 版本、node container/image identity、输入 SHA-256、Namespace 实际标签、每个 admission 请求的 stdout/stderr 和哈希清单写入 `artifacts/kubernetes-cluster-admission/`。kind binary、kubectl binary 与 node image 均为 exact version/checksum/digest；CI 合同拒绝 client-side dry-run、`--validate=false`、mutable `latest`、先 dry-run workload 后创建 Namespace，以及遗漏证据上传。

第三层锁定 exact context、API Server、cluster CA、Namespace UID、OCI digest、versioned route Secret、source commit、change ID、replicas、kubectl binary/version、effective ServiceAccount identity、required/forbidden authorization、完整 ConfigMap data digest、受保护的 release-rendered NetworkPolicy spec digest、settled rollout/ReplicaSet/Pod/EndpointSlice/PDB、当前 Pod Warning Event和经 API Server Pod proxy 的低敏 health。runner 与 validator 都必须接收 `--expected-network-policy-specs-sha256 <protected-release-digest>` 和 `--expected-workspace-csi-provisioner <approved-csi-driver>`，并接收 `--expected-workspace-storage-class-uid <approved-live-uid>`。`--expected-api-server`、`--expected-cluster-ca-sha256` 与该独立发布期 NetworkPolicy digest expectation 不能由将被验收的 kubeconfig、`kubectl config view` 或 live API response 自证，禁止从 live cluster 反算。`deploy/kubernetes/operations/target-acceptance-rbac.yaml` 故意不在 base `kustomization.yaml`：它是 privileged operations bootstrap，不是业务 workload 权限；token 必须来自短期、非 Pod-bound TokenRequest。TokenRequest 没有普通单 token revoke API，不能把 Gate 后删除 kubeconfig 写成“token 已撤销”；临时身份与 RBAC 必须由独立 cleanup 记录实际结果。
application、management、operator listener 的连接预算分别固定为 `256`、`8`、`32`；它们由 endpoint connection middleware 在 TLS/HTTP 前独立执行。Kestrel 原生 `MaxConcurrentConnections` 会包裹所有 endpoint pipeline，因此 dedicated-listener 拓扑明确将该进程级共享上限设为 `null`，避免 public saturation 在 management/operator 预算执行前耗尽共享槽位。`coding_agent.listener_connections.admission` 只允许固定 `plane`/`outcome` 标签，`coding_agent.listener_connections.active` 只允许固定 `plane` 标签。

v10 还把 application、management 与 operator 三个 listener 的职责固定为 `8080`、`8081`、`8443`。`8081` 只允许 `/health`、`/health/live`、`/health/ready`，startup/readiness/liveness probe 只能指向 `management-http`；任何 Service 或 ingress NetworkPolicy 暴露 `8081` 都必须被 repository Gate 拒绝。target acceptance 对每个 Pod/path 先要求 public `8080/health/*` 请求失败，再通过 API Server Pod proxy 的 `8081` 读取并校验 health；v10 evidence 必须保存 `publicListenerPort=8080`、`managementListenerPort=8081`、`publicHealthRouteRejected=true` 和有界 probe elapsed time。该结果仍不能替代真实 kubelet、CNI、Ingress 或 Service mesh 现场验收。

operator `8443` listener 还把 `TlsHandshakeCallbackOptions.HandshakeTimeout` exact 固定为 `5s`，低于 ASP.NET Core 10.0.10 当前 `10s` 默认，并只允许 `1..30s` 的显式配置。Production 任何漂移都在启动前 fail closed；API ConfigMap 是唯一 Kubernetes authority，shared/Worker ConfigMap 和 workload env shadow 都被 repository Gate 与 target acceptance 拒绝。本地真实 TCP test 保持连接但不发送 TLS bytes，要求 Kestrel 在 deadline 关闭连接。该证据不覆盖 Ingress/LB/service mesh、kernel accept queue 或目标集群攻击容量。


正式身份生命周期固定为 `manage_kubernetes_target_acceptance_identity.py bootstrap -> run_kubernetes_target_acceptance.py -> validate_kubernetes_target_acceptance.py -> 独立 finally/post-job cleanup`。外部控制面必须在 dispatch 前持久化每次唯一且不得复用的 canonical UUID run-id；bootstrap 对 pinned kubectl、privileged bootstrap kubeconfig 和 RBAC manifest 做 SHA-256/stable-read 校验，先创建 run-annotated exact 五对象并在 TokenRequest 前写入不含 token、不可覆盖的 UID receipt，再生成 `0600` 最小 acceptance kubeconfig。bootstrap/cleanup privileged kubeconfig 与 acceptance kubeconfig 必须分离。cleanup 用 receipt UID、run annotation 和 UID delete precondition 只删除本次资源，ServiceAccount first，确认没有同 UID 残留或同 run-id 新 UID 重建后才删除 receipt；receipt 丢失时仅允许 fixed-name + exact run annotation 发现。它不执行 promotion、rollback 或业务资源 mutation。删除本地 kubeconfig不是 token revoke，ServiceAccount 删除也不是即时单 token revoke；SIGKILL 后 ServiceAccount/RBAC 的最终 cleanup 仍依赖独立 release orchestrator。本地 stale-runtime reaper 只处理 dedicated Linux runner 私有 runtime，不替代 cluster identity cleanup。完整命令与事故边界见 `docs/operations-runbook.md`。

runner/validator 正式入口只允许 dedicated Linux runner，要求 `/proc/self/fd`；Windows 与其他平台在读取目标凭据和发起网络请求前 fail closed。runner 每次创建新 runtime 前自动执行 bounded stale-runtime preflight reaper；新目录先获取 exclusive `flock`，再把 schema `coding-agent-target-acceptance-runtime-owner/v1` 的 `owner.json` 以 file `fsync` + directory `fsync` 持久化，marker 绑定 runtime UUID、PID、PID start ticks、Linux boot ID、UID、创建时间和 kubectl 名称，且必须早于任何 token-bearing kubeconfig 或 executable 副本。之后才建立 `cache/`、写 `0700` kubectl 与 `0600` kubeconfig，并长期打开 runtime、kubectl、kubeconfig、cache 的 no-follow handles。kubectl executable、`--kubeconfig`、`--cache-dir`、HOME 与 temp 通过 `/proc/self/fd/<fd>` 绑定，子进程使用 `close_fds=True` 与 exact `pass_fds`，并在每次调用前后重验 handle/path identity。child environment 从空字典构造，只含固定 locale/color、`KUBECTL_KUBERC=false`、`KUBERC=off`、`HOME`、`USERPROFILE`、`XDG_CACHE_HOME`、`TMP`、`TEMP`、`TMPDIR`；CI/cloud secret、proxy、dynamic loader、profile 和外部 temp override 不会继承。resolved kubeconfig 必须是 exact 单 cluster/context/user `v1 Config`，只含 approved `server`、inline `certificate-authority-data`、target namespace 和 bounded 三段式 static JWT；`exec`、`auth-provider`、`tokenFile`、client certificate/key、username/password、proxy、insecure TLS、CA path、transport override 和额外字段全部 fail closed。runtime 顶层 exact 四项是 `owner.json`、pinned kubectl、`kubeconfig` 与 `cache/`；Linux cleanup 要求完整 POSIX dirfd/fd-scan/no-follow/close-on-exec 能力，以固定 parent/runtime/cache dirfd 完成 no-delete preflight，对 cache 施加 4096 entries、128 MiB、depth 16 边界并拒绝 symlink/reparse/special file/hardlink。unlink/rmdir 只相对已验证 parent dirfd 执行，删除对象保持 open handle并验证 `st_nlink == 0`，随后同步每级 parent；owner marker 最后删除。任何未知 entry、越界、identity drift、postcondition 或清理错误都 fail closed，cleanup 成功之前不发布 passed evidence。passed/failed evidence 都经同 parent 私有 sibling staging、file/directory `fsync`、staging validation、`renameat2(RENAME_NOREPLACE)`、parent `fsync` 与 published validation；validator 保留 raw CLI path，并在 semantic validation 后重新稳定读取两文件。失败时隔离 runner、清理已知 kubeconfig 副本并触发外部 ServiceAccount/RBAC cleanup；删除本地文件不是 revoke，只能在重新证明 allowlist、边界和 entry identity 后人工删除，禁止盲目递归清理。

独立运维入口为 `python tools/ci/reap_kubernetes_target_acceptance_runtimes.py --runtime-parent "$ACCEPTANCE_EVIDENCE_PARENT" --minimum-age-seconds 7200 --maximum-elapsed-seconds 30`。active/too-young 只保留且不会单独导致失败；owner/inode identity timestamp 最多允许比 captured wall clock 超前 5 分钟，超过界限按 `runtime-owner-clock-invalid` 识别；该 retained candidate 会保留并使 CLI 非零退出，不能伪装成普通 too-young；malformed marker、mode/UID drift、unknown entry、live owner + released lock 等 retained candidate 也会保留并使 CLI 非零退出。单次最多扫描 4096 项、接受 256 候选、reap 16 个 runtime、删除 1 GiB，elapsed 默认 30 秒且最大 300 秒；deadline 只能在 syscall 之间检查。old/pre-marker tree 一律保留并按 incident 人工核验。advisory `flock` 只适用于 dedicated、同 UID、私有本地 runner volume，same-UID hostile process 不在保证内。真实 SIGKILL、断电、reboot、共享 volume、跨版本演练尚未在目标 Linux runner 验收。

第一、二层不能替代第三层，第三层也不能替代真实故障注入。kind Gate 证明固定版本 API Server 的 defaulting、validation 和 Pod Security admission 能接受仓库清单，但不拉取/启动业务镜像；target acceptance 的 Pod proxy 只证明 API Server 到当前 Pod 的 health 路径，不证明 kubelet probe transport、external Ingress/LB、完整 CNI/CSI/RWX、节点压力、eviction 或网络分区。API Server、CA、三个 ConfigMap expected digest 与 NetworkPolicy spec digest 若从本次 kubeconfig/live target 反算会形成循环自证，必须直接阻断。v8 evidence 绑定 API Server 的 domain-separated pseudonym、CA digest、`networkPolicies.specsSha256` 与三套 TLS Secret expectation，但不保存完整 NetworkPolicy spec 或 SQL CIDR；duplicate JSON property fail closed。NetworkPolicy SHA-256 与 matching evidence sidecar 只做内容绑定或发现偶然漂移，不是签名、认证或 provenance。本 Windows 工作区没有 Docker/bash/目标集群，且 Linux-only handle/publication/dirfd-cleanup tests 在这里跳过；未执行真实目标集群验收，不能把 Python 合同测试通过写成 kind 或 target-cluster Gate 已执行。dirfd/no-follow/handle postcondition 已显著缩小 POSIX path substitution 窗口，但 `stat/open -> unlinkat/rmdirat` 仍不是 kernel-level conditional delete；advisory `flock` 不防同 UID 恶意进程。本地 stale-runtime reaper 已关闭 JWT TTL/audience 之外的私有 runtime 自动补救缺口，但目标 signer header shape、ServiceAccount/RBAC 外部 cleanup 最终保证，以及真实 SIGKILL、断电、reboot、共享 volume、跨版本演练仍未验收，不能据此宣称完全生产就绪。


### Submission admission API role 精确合同

Production submission admission 只允许以下 8 项配置，且只能由 API role ConfigMap 提供：

```text
AgentSubmissionAdmission__Provider=SqlServer
AgentSubmissionAdmission__Mode=Frozen
AgentSubmissionAdmission__CacheTtlMilliseconds=2000
AgentSubmissionAdmission__RefreshJitterRatio=0.2
AgentSubmissionAdmission__QueryTimeoutSeconds=3
AgentSubmissionAdmission__RefreshTimeoutSeconds=5
AgentSubmissionAdmission__RetryAfterSeconds=30
AgentSubmissionAdmission__MaxFutureClockSkewSeconds=30
```

`validate_kubernetes_production_contract.py` 会拒绝缺失、错误值、任何额外 `AgentSubmissionAdmission__*`、shared/Worker role ConfigMap 覆盖，以及 API、Worker、migration、submission operation Job 的 workload env override。不能用 overlay、Helm values、admission webhook 或 emergency patch 悄然改变这些值；确需变更时必须先更新代码验证范围、静态合同、mutation tests、runbook 和目标环境故障注入证据。

每个 API 进程的 gate 只允许一个物理 SQL refresh。caller cancellation 只取消自身等待；source 在 `Task.Run` 中启动，以隔离返回 `Task` 前的同步阻塞。hard deadline 固定 5 秒并通过非阻塞 `CancelAsync` 发出 source cancellation；deadline 到达即返回并缓存 `Unavailable`。若 source 不合作，原 physical slot 保留到 settlement，后续 caller 不会重发；迟到结果不会写 cache 或推进 version/timestamp。该 single-flight 是进程内边界，多 Pod 不共享内存 slot，仍必须依赖同一 SQL singleton 和真实多副本验收。

2 秒最大 cache TTL 使用 `0.2` shortening-only jitter，实际 refresh delay 为 1600–2000ms，绝不延长陈旧上界。OTLP 必须采集：

```text
coding_agent.submission_admission.decisions{outcome="open|frozen|unavailable"}
coding_agent.submission_admission.refresh_delay
coding_agent.submission_admission.refresh_abandonments
coding_agent.submission_admission.refreshes.active
coding_agent.submission_admission.refreshes.abandoned_retained
```

后四项没有动态 tag。两个 `refreshes.*` 是 `ObservableUpDownCounter<long>` 当前态：物理 refresh 运行时为 `active=1, abandoned_retained=0`；5 秒 deadline/coordinator 已 fail closed 但物理 task 尚未 settlement 时为 `1/1`；settlement 后回到 `0/0`，`0/1` 不应出现。Meter 由 gate 实例持有并随 gate dispose 注销 observable callback，避免 static callback 长期引用旧 gate；任何 observer/logger failure 都不得改变准入决策、current state 或 cache publication。OTLP resource 必须保留 `service.instance.id`，否则多 API Pod 聚合后无法判断哪个进程保留了 refresh；Pod 重启造成该进程指标归零不等于远端 SQL 请求已被取消或 settlement。

API 与 Worker 的 readiness 均固定为 `/health/ready`、`periodSeconds=10`、`timeoutSeconds=7`、`failureThreshold=3`、`successThreshold=1`。dependency/admission check 的 5 秒上界先于 6 秒 readiness aggregate hard deadline，后者再先于 7 秒 kubelet transport timeout；7 秒仍小于 10 秒 cadence，即 `5 < 6 < 7 < 10`。`refresh_abandonments` 增长或任一 admission/readiness `abandoned_retained=1` 长期不归零时保持 fail closed，调查 SQL、DNS/TLS、连接池、线程池、NetworkPolicy 与 cancellation/settlement；禁止并行刷新、接受迟到 Healthy/Open、单纯扩大 timeout 或用 Pod 重启清除仪表盘掩盖故障。完整 freeze/drain/reopen 与真实验收步骤见 `docs/submission-admission-control.md`。

### Readiness aggregate shared 精确合同

Production shared ConfigMap 必须且只能提供：

```text
AgentReadiness__HardDeadlineSeconds=6
```

应用通用验证范围为 6–60 秒，但 Production 精确固定为 6 秒。该项属于 API/Worker 共用的 transport-independent aggregate 合同；API/Worker role ConfigMap 不得覆盖，API/Worker Deployment、migration Job、submission operation Job 也不得以 workload environment 覆盖。`validate_kubernetes_production_contract.py` 同时静态证明 `5 秒 dependency/admission < 6 秒 application aggregate < 7 秒 kubelet timeout < 10 秒 period`；overlay、Helm、admission webhook 或 emergency patch 若改变任一层，必须先更新代码、静态合同、mutation tests、runbook 与目标集群证据。

每个进程的 `AgentReadinessCoordinator` 只允许一个 physical aggregate。caller cancellation 只结束当前 waiter；health runner 的同步启动段在 `Task.Run` 中隔离；6 秒到达时非阻塞发送 cancellation，并立即发布固定脱敏 Unhealthy。若底层 check 不合作，原 aggregate 在 settlement 前保留 slot，后续 `/health` 与 `/health/ready` 共享 503，不重新发起 SQL/route/daemon/cleanup checks；deadline 后迟到 Healthy 被丢弃。`/health/live` 不经过 coordinator，继续独立证明进程与 HTTP pipeline 存活。

OTLP 必须订阅并保留以下指标及 `service.instance.id`：

```text
coding_agent.readiness.executions{outcome=healthy|degraded|unhealthy|deadline|failure}
coding_agent.readiness.duration
coding_agent.readiness.executions.active
coding_agent.readiness.executions.abandoned_retained
```

两个 current-state instrument 无动态 tag；正常 flight 为 `1/0`，deadline retained 为 `1/1`，settlement 为 `0/0`。Healthy 映射 200；Degraded、Unhealthy、deadline 与 coordinator failure 映射 503，并带 no-store/no-cache。若 `abandoned_retained=1` 持续，按实例摘流、保全各 check/SQL/trace/metric/probe 证据，一次只重启一个 Pod；禁止增大 deadline、并发 probe 或缩短 period 掩盖不合作 aggregate。

### HTTP 入站传输层精确合同（2026-08-27）

Production shared ConfigMap 必须按顺序精确设置：

```yaml
AgentHttpTransport__MaxRequestBodyBytes: "131072"
AgentHttpTransport__MaxRequestBufferBytes: "131072"
AgentHttpTransport__MaxResponseBufferBytes: "65536"
AgentHttpTransport__MaxRequestLineSize: "8192"
AgentHttpTransport__MaxRequestHeadersTotalSize: "16384"
AgentHttpTransport__MaxRequestHeaderCount: "64"
AgentHttpTransport__Http2MaxRequestHeaderFieldSize: "16384"
AgentHttpTransport__RequestHeadersTimeoutSeconds: "15"
AgentHttpTransport__KeepAliveTimeoutSeconds: "75"
AgentHttpTransport__MinRequestBodyDataRateBytesPerSecond: "1024"
AgentHttpTransport__MinRequestBodyDataRateGracePeriodSeconds: "10"
AgentHttpTransport__MinResponseDataRateBytesPerSecond: "1024"
AgentHttpTransport__MinResponseDataRateGracePeriodSeconds: "10"
AgentHttpTransport__MaxConcurrentConnections: "256"
AgentHttpTransport__ManagementMaxConcurrentConnections: "8"
AgentHttpTransport__OperatorMaxConcurrentConnections: "32"
AgentHttpTransport__MaxConcurrentUpgradedConnections: "0"
AgentHttpTransport__Http2MaxStreamsPerConnection: "32"
AgentHttpTransport__Http2HeaderTableSize: "0"
AgentHttpTransport__Http2MaxFrameSize: "16384"
AgentHttpTransport__Http2KeepAlivePingDelaySeconds: "30"
AgentHttpTransport__Http2KeepAlivePingTimeoutSeconds: "20"
AgentHttpTransport__Http2InitialConnectionWindowSize: "262144"
AgentHttpTransport__Http2InitialStreamWindowSize: "131072"
AgentHttpTransport__SocketBacklog: "128"
AgentHttpTransport__SocketMaxReadBufferBytes: "131072"
AgentHttpTransport__SocketMaxWriteBufferBytes: "65536"
AgentHttpTransport__SocketWaitForDataBeforeAllocatingBuffer: "true"
AgentHttpTransport__SocketNoDelay: "true"
AgentHttpTransport__SocketUnsafePreferInlineScheduling: "false"
```

API/Worker role ConfigMap，以及 API、Worker、SQL migration 和 submission-admission operation workload 的 `env` 都不得覆盖任一 `AgentHttpTransport__*`。repository validator、mutation tests 和 target-cluster acceptance runner 把三十个 key/value 作为独立语义 expectation；设置缺失、顺序/值漂移、额外 transport key、role shadow 或 workload shadow 都 fail closed。即使重新计算并批准漂移后的 ConfigMap digest，也不能使错误语义通过。

Kestrel 进程边界为：完整 request headers 必须在 15 秒内到达；request body 在 10 秒 grace 后至少 1024 bytes/s；idle keep-alive 为 75 秒；每进程/Pod 最多 256 个 physical connections；每个 HTTP/2 connection 最多 32 个 concurrent streams；inbound HPACK dynamic table 为 0，最大 frame payload 为 16384 bytes；连续 30 秒没有收到 frame 时发送 PING，20 秒未收到 ACK 即关闭；initial connection/stream receive windows 固定为 262144/131072 bytes。应用不注册 WebSocket 或其他 upgrade path，因此 `MaxConcurrentUpgradedConnections=0`。这些 connection/stream 数字是单进程边界，不是集群总配额，也不替代 edge 的 per-client、公平性、排队和连接洪水防护。Socket transport 另行固定 backlog=128、read/write pipe threshold=131072/65536 bytes、lazy allocation=true、NoDelay=true、unsafe inline scheduling=false；该 backlog 仅描述 listener 的 pending connection queue，不等于三个 listener 的 active connection admission budget。

request body 合同：

1. 131072 指 transfer framing 去除后、`Content-Encoding` 解码前的 content bytes；Kestrel、IIS、HTTP.sys、multipart 和应用中间件共享同一 ceiling；
2. `Content-Length > 131072` 或 chunked/no-length body 实际流到第 131073 byte 时返回 canonical `413 application/problem+json`；
3. exact 131072 bytes 可 rewind 后交给 model binding；普通 client disconnect/`IOException` 不得伪装成 `413`；
4. `Content-Encoding` 只允许缺失或单一 `identity`，否则返回脱敏 canonical `415`；
5. body 在 grace 后低于 minimum data rate 时，Kestrel 的 `BadHttpRequestException(408)` 由预读中间件映射为脱敏 canonical `408`，不能落入全局异常处理器变成 `500`；
6. 前 64 KiB 在内存，超过后写入 `ASPNETCORE_TEMP`/`Path.GetTempPath()`；Pod `/tmp`、`ephemeral-storage`、有效并发和其他临时工作必须共同预算。

入口层必须配置兼容或更严格的：

- client header timeout 不大于 15 秒；client body timeout/minimum upload policy 不弱于 1 KiB/s + 10 秒 grace；
- body limit `<= 128 KiB`，且禁止 request decompression 后作为 identity body 转发；
- upstream per-Pod connection ceiling、集群总连接/排队/每客户端公平性，以及 HTTP/2 stream ceiling不宽于应用可承受范围；
- upstream idle timeout 小于 Kestrel 75 秒 keep-alive，以减少连接池复用已被服务器关闭的 stale connection；
- 对 `408`、`413`、`415` 保留正确语义和 `application/problem+json`，不记录原始 header/body，不把不可安全重放的请求自动重试。

OTLP 必须显式订阅 `Microsoft.AspNetCore.Server.Kestrel` meter，至少监控 `kestrel.rejected_connections`；应用 meter 的 `coding_agent.http.request_body.rejections{reason}` 只允许 `declared-too-large|streamed-too-large|unsupported-content-encoding|request-body-rate-timeout`。不得把 path、source IP、credential、correlation ID、header 或 body 加入 metric tags。

控制面路由与浏览器隔离合同：

1. `/api` 和 `/api/{**path}` 的未知端点必须在全局限流、operator authentication 与 API Key authentication 之后返回 canonical `404 application/problem+json`，title 固定为 `API endpoint not found`，并携带 canonical correlation ID；framework-owned trace ID 可以继续用于服务端追踪，但不能被客户端 correlation header 覆盖；禁止落入 SPA fallback 返回 `200 index.html`；
2. 未知 `/health/{**path}` 必须返回 title 为 `Health endpoint not found` 的 canonical `404 application/problem+json`；只有非 `/api`、非 `/health` 的控制台客户端路由才由 `index.html` fallback 提供，静态资源、同源 authenticated `fetch` 与 `ReadableStream` SSE 不得依赖 inline script/style 或外部 CDN；
3. 所有 `/api` 和 `/health` 响应必须设置 `Cache-Control: no-store, no-cache`、`Pragma: no-cache`、`Expires: 0`，包括认证失败、404 与健康失败；
4. 所有响应必须设置 `Content-Security-Policy`、`X-Content-Type-Options: nosniff`、`X-Frame-Options: DENY`、`Referrer-Policy: no-referrer`、受限 `Permissions-Policy`、`Cross-Origin-Opener-Policy: same-origin`、`Cross-Origin-Resource-Policy: same-origin` 与 `X-Permitted-Cross-Domain-Policies: none`；当前 CSP 只允许同源 script/style/font/connect、同源或 `data:` image，并禁用 base、object、frame ancestor、manifest、media 与 worker；
5. Kestrel `AddServerHeader=false`，应用响应不得暴露 Kestrel 实现信息。该设置不能阻止 Ingress、CDN、WAF、service mesh 或企业代理自行添加 `Server`。

edge 必须原样保留或进一步收紧这些安全语义，但不得删除应用安全头、扩宽 CSP，或同时注入多份互相冲突的 CSP。若 edge 需要统一覆盖 CSP，只能在正式变更中原子替换并对控制台全部页面、静态资源、同源 authenticated fetch-SSE 做真实浏览器回归；不能通过加入 `'unsafe-inline'`、`'unsafe-eval'` 或宽泛外域恢复页面。现场必须分别检查直连 Service 与完整外部链路的 status、Content-Type、cache headers、security headers 和 `Server`。

上线阻断矩阵至少覆盖 HTTP/1.1 partial headers、declared/chunked、HTTP/2 DATA/stream saturation、`Expect: 100-continue`、minimum-rate timeout、client disconnect、same/lower ingress policies、idle reuse、connection flood/recovery、多副本总量、并发 exact-limit body、`/tmp`/ephemeral-storage 高水位、Pod eviction、未知 `/api`/`/health` 路由、认证失败、SPA client route、浏览器 CSP console、静态资源、同源 authenticated fetch-SSE、edge header 保真与外部 `Server` disclosure。仓库 TestServer 与真实 Kestrel loopback/socket 只是本地合同证据，不是 production browser/Ingress/Kubernetes 验收。

上游核对依据：Microsoft 的 [Kestrel server options](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/options?view=aspnetcore-10.0)、[Kestrel security considerations](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/security-considerations?view=aspnetcore-10.0)、[ASP.NET Core built-in metrics](https://learn.microsoft.com/en-us/aspnet/core/log-mon/metrics/metrics?view=aspnetcore-10.0) 与 [`FileBufferingReadStream`](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.webutilities.filebufferingreadstream?view=aspnetcore-10.0)；入口层参考 [ingress-nginx configuration](https://kubernetes.github.io/ingress-nginx/user-guide/nginx-configuration/configmap/) 和 Dify 官方 [Docker NGINX configuration](https://github.com/langgenius/dify/tree/main/docker/nginx)。Dify 面向通用 LLM 平台的宽松上传/timeout 参数只用于说明边缘层必须显式治理，不能照搬到本高权限控制面。

### Worker 命令 capability 与环境策略

Worker 命令授权采用两层 fail-closed 合同：

1. `AgentSecurity:CommandCapabilities` 是运行时授权源，逐 executable 固定 verb、是否必须隔离、工作区包含关系、危险参数拒绝集与 reviewed environment profile；
2. `AgentSecurity:AllowedExecutables` 只是 coarse kill switch。命令必须同时通过两层，但不能仅凭它获得授权。

Production Worker 的 exact profile 只能是：

- executable/capability 均精确为 `dotnet`、`git`，trusted workspace root 精确为 `/workspace`；
- `dotnet` 只允许 `restore/build/test/format/--info/--version`，`RequireIsolation=true`、`RequireWorkspaceContainment=true`、`EnvironmentPolicy=none`；若 Docker backend 没有报告该 executable 已隔离，命令在 dispatch 前拒绝；
- `git` 只允许代码中审核过的 verb，当前仍由 Host backend 执行，但 working directory 和可识别 path argument 必须在 trusted workspace 内，且不能经过 symlink/reparse traversal；
- `git` 必须使用 `git-hardened/v1`。这不是“允许某些环境变量名”的通配表，而是代码审核的完整环境 profile：固定空 global config/attributes、空 HOME/hooks、明确清空 repository/config/trace override、私有 canonical `GIT_INDEX_FILE`，以及固定的 `Coding Agent <coding-agent@localhost.invalid>` commit identity。当前版本先创建并重验私有 namespace `$TMPDIR/coding-agent-v3`（Windows 为 `%TEMP%\coding-agent-v3`），再在其 `git-environment` 下创建进程 root；namespace、parent、root 与子目录在 Unix 要求 exact `0700`，固定文件 exact `0600`，Windows 要求 owner 等于创建身份且 protected DACL 只包含该身份、SYSTEM、Administrators 的 FullControl。profile root 只允许审核过的固定条目，index 目录只允许 canonical `.index`/`.index.lock` regular artifact；本次选中的现存 index artifact 通过已打开句柄重验 owner/DACL。其他并发 Git 命令正在原子 rename/delete 的 canonical index artifact 只做名称、containment 与 regular/non-reparse 形状检查，避免安全 turnover 被误判。下一次同身份 Worker 启动会扫描当前版本 parent 中最多 256 个 canonical `<pid>-<process-start-utc-ticks-hex16>-<guid32>` root，以 PID 与进程启动时刻共同判定 incarnation；只对明确 stale、结构为审核过的完整树或创建中断子集、权限/owner/DACL 未漂移的 root 执行严格非递归删除。进程身份不可判定、unexpected entry、root limit、reparse/type/mode/ACL/owner/config/index 漂移或 ambiguous I/O 均保留证据并 fail closed。任意额外变量、固定值漂移、越界 index path、额外目录项、选中 index 的 ACL 漂移或 profile 文件被替换/污染都拒绝；
- Windows 路径包含检查要求 candidate 与 root 的 filesystem root/volume exact 一致，跨卷输入 fail closed。

`DeniedArgumentPrefixes` 只能减少已知危险入口，不是完整命令语法解析器或 OS sandbox。尤其不可信项目中的 MSBuild target、analyzer、NuGet/build script 仍可能在 `dotnet restore/build/test` 中执行；Production 的安全边界仍依赖 exact sandbox image、低权限用户、只读根文件系统、受限 mount、network/process/resource limits、Docker daemon identity admission 和真实故障注入验收。Host Git 也尚未等价于独立 sandbox。profile 在正常进程退出时会先重验结构/权限再 best-effort 删除；SIGKILL、崩溃或断电留下的当前版本 root 会由下一次同身份 Worker 启动时的 fail-closed reaper 处理，但这不是外部持续 custody 服务：无法可靠读取进程 identity/start time 时会保留，漂移或未知树不会自动删除，旧版本 namespace 不跨版本清理，同一 OS 身份或管理员仍不构成独立安全边界。路径重验与 Git 随后按名称打开文件之间的 TOCTOU 也没有由该 profile 消除；真实 SIGKILL、节点断电、volume/namespace 漂移与 Kubernetes restart Gate 仍必须在目标环境验收。

`tools/ci/validate_kubernetes_production_contract.py` 会 exact 校验 Worker 的 executable/capability、verb、isolation、workspace containment、environment profile 与 required deny set，并拒绝 shared/API ConfigMap 注入 Worker command policy、额外 executable/capability 或未审核 profile。该静态/变异合同证明清单没有发生已知 policy drift，不证明真实 Docker、kind 或目标生产集群已经完成运行时验收。
### Docker sandbox runtime evidence Gate

production/release workflow 必须在 GitHub `ubuntu-24.04` 的真实 Docker daemon 上运行 `tests/docker-acceptance-tests.txt` 中 exact 7 个测试，且设置 `CODING_AGENT_REQUIRE_DOCKER_TESTS=true`。其中 runtime probe 输出只能是 canonical absolute `CODING_AGENT_DOCKER_TEST_RUNTIME_PROBE_OUTPUT=${{ github.workspace }}/artifacts/docker-acceptance/sandbox-runtime-probe.json`；mandatory 模式缺失、文件名漂移、测试未发现、任一 skip、重复测试、非成功 TRX 或 evidence publication 失败都阻断发布。

`SandboxRuntimeProbe_EnforcesEffectiveChildBoundary` 必须通过 production Docker backend 在真实 sandbox child 内观测并验证：

- UID/EUID/GID/EGID exact `1654:1654`，`NoNewPrivs=1`，seccomp filter mode `2`，inheritable/permitted/effective/ambient capabilities 全零；
- `/` 只读，`/tmp` 是 `rw,nosuid,nodev,noexec` 的 128 MiB tmpfs；
- cgroup v2 的 `memory.max=1073741824`、`memory.swap.max=0`、`pids.max=128`、CPU exact 1000 millicores；
- 网络只存在 loopback；工作目录 exact `/workspace` 且 `/workspace`、`/tmp` 可写；
- sandbox child 不能枚举 `/run/codingagent-result/artifact`，也不能在 `/run/codingagent-result` 根创建文件。

probe schema 固定为 `coding-agent-sandbox-runtime-probe/v1`；成功后才允许 no-replace 发布 `coding-agent-docker-sandbox-runtime-evidence/v1`。后者必须绑定 exact instance/resource token、Docker daemon ID、candidate image reference、本地 image content ID、`command-execution/docker/v5`、`codingagent-command-capture/v1` 与 probe JSON。`validate_docker_acceptance.py` 生成的最终 evidence 必须是 `coding-agent-docker-acceptance-evidence/v4`，同时绑定 expected-test manifest、TRX、image inspect、runtime probe 的 byte length 与 SHA-256。

release Gate 只能先 publish sandbox candidate，再以 `${SANDBOX_IMAGE}@${SANDBOX_DIGEST}` pull/inspect，并把同一 exact reference传给 Docker tests与 validator。release production-gate static validator会拒绝 `--runtime-probe`、`--expected-image-reference`、`--expected-daemon-id`、`--expected-container-user "1654:1654"`、1 GiB memory、128 PIDs、1000 millicores或128 MiB tmpfs任一参数删除/漂移；不能退回 mutable tag、pre-push local image或只检查 workflow 文本。

当前合同明确依赖 Ubuntu 24.04 runner 上的 Linux cgroup v2、`/proc/self/status`、`/proc/self/mountinfo` 和 `/sys/fs/cgroup`。本地 Windows 无 Docker时的 skip不得签署为通过。即使 GitHub real-Docker Gate green，也仍需在目标 Worker与真实 remote mTLS daemon上验收rootless/低权限运行、SELinux/AppArmor、生产CNI/NetworkPolicy、daemon restart、image prune、volume故障、SIGKILL/节点重启、证书轮换/吊销及容量/长时间soak。

## 1. 运行时与角色审计

### 1.1 角色契约

| 角色 | HTTP 面 | 后台行为 | 生产副本 | 敏感配置 |
|---|---|---|---:|---|
| `Api` | 业务 API、静态控制台、`/health*` | 只把 intent/审批/取消等状态写入 SQL；不领取 durable job，不执行 Git、Docker 或模型调用 | 默认 2 | scoped Agent API credential、scoped command-approval operator credential、API/operator SQL 连接、OTLP Header |
| `Worker` | 只映射 `/health/live`、`/health/ready`、`/health` | 通过 SQL lease/fencing 领取并执行 durable job，包括模型、Git 和 Docker 副作用 | 默认 1 | Worker SQL 连接、模型 Key、Docker mTLS、OTLP Header |

发布镜像必须实现上述角色契约。上线前要做负向 smoke test：

- `Role=Api` 在没有 `OpenAI__ApiKey`、`DOCKER_HOST`、Docker 证书和 `/workspace` 时仍能 ready；
- `Role=Api` 提交任务后不会在本 Pod 内开始执行；
- `Role=Worker` 不映射业务 Controller/静态控制台，未经授权访问业务路径应为 `404`；
- `Role=Worker` 能从 SQL claim 任务并续租；
- 任一角色配置成未知值时必须 fail-fast，不能隐式回退到 `Combined`。

若镜像不满足这些检查，拒绝发布；不要用补回执行凭据或放宽 NetworkPolicy 的方式掩盖角色实现缺陷。

### 1.2 端口和健康检查

容器只监听 TCP `8080`：

- `/health/live`：仅证明进程和 HTTP 管道存活；
- `/health/ready`、`/health`：由 6 秒应用级 single-flight coordinator 聚合配置、SQL Job/Conversation/Action Journal，以及 Worker 的 signed deployment-route target、Developer physical-session cleanup custody 和 Docker daemon identity；仅 Healthy 返回 200，Degraded/Unhealthy/deadline/failure 返回 503；
- API Service `coding-agent` 把 `80` 转发到 API Pod 的 `8080`；
- Worker 没有 Service，kubelet 直接探测 Pod；这避免把 Worker 健康端口误当业务入口。

Developer cleanup readiness 只证明本地 custody backlog 未超阈值且不存在 corrupt/exhausted/过龄 orphan。Docker backend Worker 另有 daemon identity readiness：只证明执行时同一 Docker CLI 配置当前能在超时内取得合法 Engine ID，且与预置 pin exact match；它不证明 sandbox image、模型 endpoint、未来 endpoint 不漂移或完整 logical tool-session recovery 可用。生产仍必须配置独立 image/model synthetic 和真实故障演练。

### 1.3 SQL durable job 与分布式会话存储

`AgentJobs__Provider=SqlServer` 是 API/Worker 分离和多实例任务协调的权威状态源。SQL lease、heartbeat 和 fencing token 决定哪个 Worker 可以执行副作用；Pod 名通过 `AgentJobs__WorkerId` 注入，便于审计。

Durable Job 创建的 identity/uniqueness 同样以 store 的 `TryCreateIdempotentAsync(...)=Created` 为准，而不是进程 `_jobs` cache。SQL row 持久化后、create 调用返回前，Worker 可以先 claim 同一 Job 并把更新后的 fenced state 放入 cache；此时 submission 的 cache `TryAdd` 失败是合法 create/claim race，不能伪报 JobId collision，也不能回滚已持久化 Job。异常补偿只能删除本次 submission 实际插入的 exact key/value state，不能删除 Worker 已替换的状态。真实 SQL 多 Worker Gate 必须注入“persist 完成、return 延迟、另一 Worker 先 claim、API continuation 后恢复”的时序，并证明只执行一次、旧 fence 写入被拒绝、API 可按 JobId 读取权威状态。
#### Command Approval Expiry Reaper 生产部署与运维

Command Approval Expiry Reaper 是过期 durable command approval 的有界协调循环。它不执行命令，也不把审批过期直接当作一次外部副作用；它只在 SQL 中验证完整 execution chain 和 immutable receipt，然后把已过期审批与等待中的 Job 原子收敛到可继续受控拒绝的状态。

##### 运行边界与启动门禁

- Hosted service 只在宿主具有 Worker 能力且 `AgentJournal__Provider=SqlServer` 时注册。生产禁止 `Combined`，因此生产有效运行面严格是 `AgentHost__Role=Worker + SQL journal`；`Api` Pod 永不运行 Reaper，`File`/`Disabled` journal 也不会注册该循环。共享 ConfigMap 可以包含同一组值，但角色门禁不能被 workload override 绕过。
- `Production` Worker 若配置 `AgentApi__RequireHumanApproval=true`，则 `AgentCommandApprovalExpiry__Enabled` 必须为 `true`；否则 options validation 在启动时 fail-fast。不得通过关闭 Reaper、改成非 SQL journal 或把审批 Job 留在 `AwaitingApproval` 来规避该门禁。
- 启用后使用 Worker 的 `ConnectionStrings__CodingAgent` runtime identity。连接串缺失、schema/结果协议不匹配或 SQL 不可用都必须失败并产生可观测错误，不能回退到内存计时器、API Pod 或直接改表。

##### 配置项与容量建议

| 配置 | 合法范围 | 生产默认/建议起点 | 含义与调优原则 |
|---|---:|---:|---|
| `AgentCommandApprovalExpiry__Enabled` | `true|false` | `true` | 控制循环是否执行。生产 Worker 开启人工审批时必须为 `true`；关闭只适用于不满足该生产条件的开发/测试场景。 |
| `AgentCommandApprovalExpiry__PollIntervalSeconds` | `1..3600` | `5` | 两次 sweep 之间的等待时间。降低会增加空轮询和 SQL 压力，提高会增加审批过期后的收敛延迟；先保留 5 秒，再依据过期积压、SQL 延迟和锁等待调整。 |
| `AgentCommandApprovalExpiry__BatchSize` | `1..5000` | `100` | 单次 sweep 最多检查的候选数，`conflict` 和 `integrity-error` 候选也计入上限。容量近似受 `BatchSize / PollIntervalSeconds` 约束，但多 Worker 重叠、竞争和重放会降低有效吞吐；扩容前先验证数据库锁与事务延迟。 |
| `AgentCommandApprovalExpiry__QueryPageSize` | `1..500` 且不大于 `BatchSize` | `50` | 每次调用 list procedure 的 keyset page 大小。较小页面可平滑单次读取和取消响应，较大页面可减少 round trip；不得用超过 500 或大于 batch 的值绕过启动校验。 |
| `AgentCommandApprovalExpiry__CommandTimeoutSeconds` | `1..60` | `15` | list 和原子 transition 的 SQL command timeout。超时不是“候选已安全跳过”；它会使当前 sweep 失败并由下一轮重试。不要仅靠增大 timeout 掩盖阻塞、索引漂移或数据库容量问题。 |

调参必须以真实 SQL Server 上的 expiry 到 requeue 延迟、procedure p95/p99、deadlock/timeout、锁等待和 outcome 比例为依据。提高 Worker 副本数会创建多个独立 Reaper，而不是一个共享调度器；这会增加 list 调用和候选重叠，不能简单按副本数线性估算吞吐。

##### SQL 权限与原子收敛合同

在 command-approval expiry 管理面上，`coding_agent_runtime` 只允许执行：

- `agent.ListExpiredAgentCommandApprovalsForReaper`；
- `agent.ExpireAgentCommandApprovalAndRequeueJob`。

旧的低层 primitive `agent.ExpireAgentCommandApprovalRequest` 对 runtime identity 必须保持显式 `DENY EXECUTE`。它只能作为新 wrapper 内部实现细节存在，不能重新授予 runtime、operator、临时排障账号或应用登录。`coding_agent_command_approval_operator` 对上述两个 Reaper procedure 和旧 primitive 也全部显式 `DENY`；operator 不能承担后台过期协调。runtime 对审批请求/审批事件表的直接访问 `DENY`、operator 对审批与 Job 四张表的直接访问 `DENY` 都不能为排障放宽；runtime 因其他 Job 流程已有的列级权限也不能被用来绕过原子 wrapper。

`agent.ListExpiredAgentCommandApprovalsForReaper` 只返回过期协调所需的安全元数据，并按 `(ExpiresAt, ApprovalId)` 做 SQL Server keyset pagination。候选必须仍是 `Pending`、已到 SQL `SYSUTCDATETIME()` expiry、Job 为无 lease 且未取消的 `AwaitingApproval`、operation 为未 dispatch 的 `Prepared process/command`。`IX_AgentCommandApprovalRequests_ExpiryReaper` 必须存在且定义匹配 migration。

`agent.ExpireAgentCommandApprovalAndRequeueJob` 在 `SERIALIZABLE` 同一事务中锁定 Job、RunAttempt、Node、Operation、Approval、Approval Event 和 Job Event 链，验证 exact creation/expiry receipt、Job wait snapshot、event sequence 和 operation 未 dispatch，然后完成以下原子结果：

1. fresh path 把审批从 `Pending` 转成 `Expired`，只追加一次 exact `Expired` approval event；
2. 只追加一次 `job.command-approval-expired` Job receipt，并固定 `approved=false`；
3. 把 Job 从 `AwaitingApproval` 收敛到 `Queued/Pending`，清除 wait state，后续由正常 Worker 路径受控处理拒绝；
4. 任一完整性检查、事件追加或 Job compare-and-set 失败都回滚整个事务，不能留下新的半提交 split state。

因此 migration、runtime permission validator 和 Action Journal schema validator 必须先于 Worker rollout 通过。不得以直接调用旧 primitive、直接更新 `AgentCommandApprovalRequests`/`AgentJobs`、伪造 event，或删除冲突 receipt 的方式“修复”生产数据。

##### 幂等恢复、竞争与跨 sweep 公平性

- `expired-requeued` 是 fresh path：本轮完成审批过期、exact receipts 和 Job requeue。
- `idempotent-replay` 表示审批已经过期，且 exact `job.command-approval-expired` receipt 与 Job 状态已经完整存在；wrapper 只返回一致的 durable receipt，不重复写事件或再次更新 Job。
- `split-state-repaired` 表示审批已经是 `Expired`，但 Job 仍处于合法 `AwaitingApproval` 且缺少 resume receipt；wrapper 先验证既有 exact expiry receipt 和完整等待快照，再只补齐一次 Job receipt 与 requeue。它是受约束的历史 split-state repair，不是允许跳过 integrity check 的通用数据修复入口。
- `51221..51223` 被分类为 `conflict`：execution chain 已变化/不存在、状态 token 已陈旧或审批尚未到 SQL expiry。它们是多 Worker、人工决定、取消或时钟边界下的良性竞争，单次出现不应 page；Reaper 会继续处理本 batch 的其他候选。持续高比例 conflict、伴随积压不下降或集中出现同一错误码时仍需调查版本混跑、异常重试或时钟/数据漂移。

进程内 cursor 以 `(ExpiresAt, ApprovalId)` 保存最后检查位置，下一 sweep 从其后继续；到尾部后最多回绕一次并在原起点边界停止。即使排序靠前的记录持续产生 `integrity-error`，后续记录也不会在同一存活进程中永久饥饿。cursor 是公平性优化，不是 durable checkpoint：Pod 重启会从头开始；多个 Worker 各自持有独立 cursor，重叠候选依靠 SQL 锁、CAS、exact replay 和 conflict 分类收敛，不能依赖 cursor 提供 exactly-once。

##### 指标、告警与人工处置

`coding_agent.command_approval_expiry.reaper` 是 Counter，至少按 `outcome` 聚合；`conflict` 和 `integrity-error` 还带低基数 `sql.error_number`。必须采集以下全部 outcome：

| `outcome` | 含义 | 生产动作 |
|---|---|---|
| `expired-requeued` | fresh expiry 与 Job requeue 原子成功 | 正常容量信号；与审批过期率和 backlog 趋势核对。 |
| `idempotent-replay` | exact durable 结果已存在，本轮无重复写 | 允许低频出现；突增通常表示重试、Worker 重叠或 rollout/restart，应结合 SQL 延迟调查。 |
| `split-state-repaired` | 验证 exact receipt 后修复历史 split state | 修复本身成功，但应创建运维事件并检查旧版本、此前中断或非原子路径；持续出现必须升级处理。 |
| `conflict` | `51221..51223` 良性竞争 | 不按单次 page；按错误码监控持续比例、绝对量和 expiry backlog。 |
| `integrity-error` | `51220` 或 `51224..51227` durable integrity 失败 | **立即告警并人工介入**；不得绕过、跳过安全校验或直接改表。 |
| `sweep-error` | list/transition 的不可用、timeout、deadlock retry 耗尽、结果协议错误或其他未处理失败导致本轮中止 | **必须告警**；下一 bounded sweep 会在 poll interval 后重试，但自动重试不能替代根因处理。 |

Integrity error 的处置边界固定如下：

| SQL error | 解释 | 要求 |
|---:|---|---|
| `51220` | Reaper list/transition 的内部输入合同无效 | 检查部署版本、参数绑定、procedure 版本和 schema drift；不能改参数后绕过 validator。 |
| `51224` | approval creation/expiry immutable receipt 缺失、重复或不精确 | 冻结受影响 execution chain，保留数据库与日志证据，交由受控恢复流程判定。 |
| `51225` | Job `AwaitingApproval` wait snapshot、payload 或 event sequence 不一致 | 不得手工把 Job 改成 `Queued`；先证明 payload 与 durable events 的权威关系。 |
| `51226` | Job resume payload/event sequence、exact append 或 compare-and-set 失败 | 检查并发写、sequence exhaustion、约束与 trigger/schema drift；禁止伪造 `job.command-approval-expired`。 |
| `51227` | 已存在的 Job resume receipt 冲突或 replay 后 Job snapshot 不一致 | 视为 receipt corruption/不兼容 writer，隔离 Job 并进行人工取证。 |

任何 `integrity-error` 都只表示该候选没有通过安全收敛；cursor 继续前进不等于问题已解决。值班人员应冻结受影响 Job/approval chain 的进一步自动处理，保留 SQL snapshot、应用版本、procedure 定义、日志和带 `sql.error_number` 的指标，使用单独治理的只读诊断身份调查。禁止重新 `GRANT` 旧 primitive、禁用 validator、删除/覆盖 receipt、直接更新状态，或把 integrity error 降级成 conflict。`sweep-error` 至少触发告警；连续发生、所有成功 outcome 停止或 expiry backlog 增长时升级为 page，并检查 SQL 可用性、权限、索引、阻塞、timeout 和 result-set 协议。

##### 发布与回滚检查

发布前和 rollout 后必须完成以下检查：

1. 备份数据库后先执行 reviewed `sql-server-schema.sql`；确认两个 Reaper procedure、`IX_AgentCommandApprovalRequests_ExpiryReaper`、runtime 的两个 `GRANT EXECUTE`、旧 primitive 的 `DENY EXECUTE`，以及 operator 的三个 `DENY EXECUTE` 全部与发布 artifact 一致。
2. 确认生产 Worker 为 `AgentHost__Role=Worker`、`AgentJournal__Provider=SqlServer`、`AgentApi__RequireHumanApproval=true`、`AgentCommandApprovalExpiry__Enabled=true`，并使用 runtime connection；API Pod 不得注册或运行 Reaper，也不得出现 Reaper sweep 日志或 outcome。
3. 先用目标镜像和目标 runtime identity 执行 startup schema/permission validation，再启动 Worker。缺 procedure/index、额外权限、旧 primitive 可执行、结果 schema 不匹配或连接串错误都必须阻断 rollout。
4. 在隔离 canary 中让一个批准的测试命令审批自然过期，验证审批为 `Expired`、exact `Expired` approval event 只出现一次、`job.command-approval-expired` receipt 只出现一次且 `approved=false`、Job 为 `Queued/Pending`，后续 sweep 和 Worker 重启不产生重复 receipt。
5. rollout 观察窗口内确认有预期的 `expired-requeued`，允许少量 `conflict`/`idempotent-replay`，`integrity-error=0`、`sweep-error=0`；检查 split-state repair 是否符合已知历史量，并确认过期 backlog 按容量目标下降。

回滚前必须冻结新提交并 drain Worker。回滚目标版本必须认识 `agent.ListExpiredAgentCommandApprovalsForReaper` 与 `agent.ExpireAgentCommandApprovalAndRequeueJob`，并能在旧 primitive 被 `DENY` 的权限合同下启动；仍直接调用 `agent.ExpireAgentCommandApprovalRequest` 的版本是不兼容回滚目标。兼容的 expand schema、index 和 `DENY` 应保留，Worker 继续使用 `Recreate`，且回滚后 `Enabled` 仍为 `true`。

不得为了回滚成功而重新授予旧 primitive 或暂时关闭人工审批 expiry。若目标版本不兼容、migration 部分失败，或已有 active/pending approval 无法被双方安全解释，应保持 submission frozen、Worker 缩到 0、保留备份和 durable evidence，并选择 reviewed forward-fix 或独立批准的数据库恢复方案；Kubernetes rollback 不会撤销 SQL permission/schema，也不能修复 receipt corruption。回滚完成后重复权限验证、自然过期 canary、重复 receipt 检查和全部 outcome 告警检查，确认没有超过 expiry 的 Job 持续停留在 `AwaitingApproval`。


生产同时强制 `AgentConversations__Provider=SqlServer`。API 与 Worker 使用同一 `ConnectionStrings__CodingAgent` 数据库和 `agent.AgentConversationEntries` 表，不再把 `/var/lib/coding-agent/conversations` 或 API PVC 作为会话权威状态。`FileConversationMemory` 只允许 Development/Testing 兼容场景。Conversation payload 默认限制为 `MaxContentUtf8Bytes=2,000,000`、`MaxPayloadUtf8Bytes=8,000,000`、`MaxReadBatchPayloadUtf8Bytes=32,000,000`；进程级可配置硬上限分别为 `8,000,000`、`32,000,000`、`64,000,000` bytes，且必须满足 content <= payload <= batch。

同一 `ConversationId` 的 `AddAsync` 在 `SERIALIZABLE` 事务中，使用命名聚集主键 `PK_AgentConversationEntries (ConversationId, Sequence)` 上的 `UPDLOCK + HOLDLOCK` 范围锁分配下一序号，并在同一事务插入 JSON Payload。由此保证：

1. 多 API、多 Worker、滚动升级中的旧/新 Pod 可以并发写同一 Conversation；
2. Sequence 在该 Conversation 内全局唯一、从 1 严格递增且不会覆盖；
3. `after/limit` 由 SQL 按 `(ConversationId, Sequence)` 稳定分页；
4. 枚举和 `DateTimeOffset` 保存在 Payload 中，读取时还会校验 Payload 的 ConversationId、Sequence、Timestamp 与关系列一致；
5. 宿主启动和 readiness 都验证表、关键列及同名主键的真实定义，错误同名对象不能绕过。

运行时身份对 Conversation 表只需要 `SELECT, INSERT` 和 schema `VIEW DEFINITION`；不需要 `UPDATE`、`DELETE` 或 `ALTER`。SQL 不可用或 schema 不兼容时，API/Worker 必须 fail-fast/fail-readiness，不能回退到文件存储。写入在打开连接前执行最坏情况 metadata/payload UTF-8 预检，并使用 byte-capped stream 序列化，非法 UTF-16 或 JSON escaping 膨胀会 fail closed。读取 SQL 把 `DATALENGTH(Payload)` 放在 `Payload` 前，使用 `CommandBehavior.SequentialAccess | SingleResult`，在 `GetString` 前检查单行与累计 batch bytes，物化后再次计算精确 UTF-8 bytes，并校验 JSON、Role/Content、关系键和 metadata 一致性。

#### Job 启动投影与事件流

SQL Job Store 的进程启动恢复使用独立投影：只加载非终态 Job，并为每个活动 Job 读取最近 `AgentJobs__MaxEventsPerJob` 条事件。该配置默认 5000，启动校验范围为 100 到 100000，只限制进程内 snapshot 与启动恢复投影；它不会删除、截断或归档 `agent.AgentJobEvents`。按 Job 查询的按需加载同样只物化最近事件，而完整存储读取仍保留完整历史语义。

SSE 不应把全部事件一次性载入内存。`LoadEventPageAsync` 在 SQL 端按 `Sequence` 升序执行有界 `TOP (@MaxCount)`；`AgentJobs__EventReadBatchSize` 默认 250，启动校验范围为 1 到 5000。Controller 会连续排空已经持久化的多页事件，只有空页才进入 300ms poll，并每 10 秒发送 heartbeat；终态 Job 在读到空页后关闭。客户端可用 query `after` 或标准 `Last-Event-ID` 续传，显式 `after` 优先；负数、非法或多值 cursor 在读取 Job/事件存储前返回 `400`。

`CodingAgent.EventArchive` 还提供无 archive key 的 `record-custody` / `verify-custody`：它把 authenticated evidence、当前 encrypted copy 与 caller-supplied、SHA-256 pinned 的外部 storage observation 绑定为独立 HMAC receipt，要求 compliance/external-WORM lock、明确未来 retention floor、fresh authenticated-provider observation 与实际用途隔离的 custody key。该工具不直接查询云 API、不上传或修改 storage object；File/合成 observation 测试不能替代真实 object version、retention lock/WORM、KMS/HSM 和 provider 权限验收。当前 receipt recorder 采用 exact current artifact，部署升级必须先冻结/排空 custody 工作流，不能新旧版本并行。

`agent.AgentJobEvents` 当前仍是 append-only 持久历史；运行时没有自动 retention 或删除任务。`CodingAgent.EventRetention` 提供只读 v1 aggregate-only plan 与 opt-in v2 keyed candidate-set commitment；`CodingAgent.EventArchive` 保持 manifest/record/verifier v1，并可验证 retention plan v1/v2、生成 detached verification evidence 与 custody receipt。archive CLI 固定没有 source 或 restore mutation。独立 `CodingAgent.EventArchiveRestore` 已实现 File 新目录与 marker-bound 空 SQL 隔离库恢复：在任何 target mutation 前完成正式密码学 preflight，随后由独立 reader 和 write pass 再完整读取两次，commit/publish 前做 Job/Event count 与 semantic HMAC readback；随后写入同时绑定 restore-time runtime-policy expectation 与 pinned signed runtime-observation 的 authenticated prepared receipt v3，commit/publish 后重新打开 committed target 做独立 readback，最后才发布 evidence v4。新 restore/recovery 强制读取 strict detached runtime-policy，以及组织 key 签署的 DSSE/in-toto Statement v1；trust bundle raw bytes 必须匹配受保护 lowercase SHA-256 pin，bundle/observation sequence 必须达到外部 high-watermark，key/observation revoke、有效期、十项现场检查与 policy exact binding 任一不满足即 fail closed。direct 对 policy/observation 各三次、recovery 各两次完整读取且 raw bytes 必须稳定。若 final evidence 缺失，`recover-evidence` 只接受 observation-bound v3 receipt；SQL recovery 必须使用独立 SELECT-only identity。restore project dependency closure 已与 API/Application/Infrastructure、archive/retention executable 和 runtime libraries 解耦；production CI 对发布文件树、deps graph、help、SQL checksum 和 write/recovery role contract 做 fail-closed 验证。该实现关闭了“仓库内没有隔离 restore writer”“commit 后 evidence 失败只能长期人工悬置”“restore evidence 只绑定自声明 policy”和“restore artifact 被 API runtime 污染”的代码缺口，但 policy 只是 expectation，signed observation 只证明 pinned organizational key 对 exact short-lived statement 签名，verifier 不独立证明 observer 正确读取 Kubernetes 或集群真正执行 image admission、read-only mount、sentinel-secret isolation、deny-egress、workload identity/attestation。历史 `verify-evidence` 也不会重新读取 DSSE/trust bundle或查询当前集群。生产部署仍必须完成真实 observer 独立性、目标集群 negative tests、OIDC/KMS/HSM、SQL snapshot/查询计划/权限继承、immutable copy、真实恢复、HA/failover/network partition、RTO/RPO、删除审批/审计和回滚，不能把 `MaxEventsPerJob`、clean plan/verifier、prepared receipt、signed statement、artifact validation report 或 clean restore evidence 当作 Event 表治理已完成。

#### Event Archive 隔离恢复运行手册

1. 从受保护 production CI 下载 `event-archive-restore` artifact，先核对 GitHub run/commit/approval 与独立 provenance，再验证 `validation-report.json` schema/clean flag、entrypoint/deps digest、SQL digest，以及 first-party closure 精确等于 `CodingAgent.Domain`、`CodingAgent.EventRetention.Core`、`CodingAgent.EventArchive.Core`、`CodingAgent.EventArchiveRestore`。同时人工核对 `published-help.txt` 与 canonical SQL checksum。`validation-report.json` 只是 artifact 文件树/依赖合同证据，不能替代 provenance、签名或 SQL 灾备验收。不要在生产临时 checkout 未审查分支后 `dotnet run`，也不要把恢复 executable 加进 API/Worker runtime image。
2. 使用独立 operations runner、独立 archive-key access、独立 restore-evidence key、独立 target credential 和独立 observer identity。archive key/evidence key 的实际 byte material 必须不同；key、connection string 和 marker 都只能通过命名环境变量注入，不能出现在 CLI、工单正文或普通日志。observer signing key 不得由 restore process、API/Worker 或 target SQL identity 持有。
3. 由外部受信控制面生成、复核并保全 `coding-agent-event-archive-restore-runtime-policy/v1` expectation，填入 exact image、tool artifact、sandbox、environment、egress、workload identity 和 policy attestation 大写 SHA-256。bundle 必须是最大 64 KiB 的 detached regular non-reparse UTF-8/LF file，且不得与 archive/target/receipt/evidence 重叠。把 expected digests、bundle SHA-256、subject/predicate、OIDC issuer/workflow identity 与批准记录存入外部审计系统。
4. 由独立 observer 产生 `application/vnd.in-toto+json` DSSE envelope，payload 固定为 in-toto Statement v1 / `coding-agent-event-archive-restore-runtime-observation/v1`，并使用组织固定 ECDSA P-256/SHA-256 P1363 key 签名。受保护发布输入提供 trust-bundle lowercase SHA-256；外部不可回滚状态提供 observation 与 bundle sequence floor。保存 observation ID/sequence、bundle sequence、signing key ID、validity/revocation state、source document hash 和十项检查结果。不得从待验证 observation 自己推导 expectation、digest pin 或 high-watermark。
5. File 演练只允许全新目录，并确认目标与 archive/receipt/evidence/policy/observation/trust-bundle tree 不重叠。SQL 演练必须新建专用非系统数据库，先应用 `docs/sql-server-schema.sql`，再以 migration identity 应用 artifact 内的 `sql/event-archive-restore-target.sql`；创建两个不同 login/user：写入身份只加入 `coding_agent_event_archive_restore`，recovery 身份只加入 `coding_agent_event_archive_restore_recovery`。marker 由受保护控制面生成并分别注入 SQLCMD 和 operations runner。
6. SQL connection 的 Initial Catalog 与 `--expected-database` 必须 exact match。restore 使用 write-capable identity；`recover-evidence` 必须切换到 SELECT-only recovery identity。`ApplicationIntent=ReadOnly` 只是路由意图，不能代替 GRANT/DENY。执行前人工审计 login/user/role 的显式、nested/public 继承、ownership、module signing 与 server permissions；runtime Gate 只接受 EngineEdition `1/2/3/4/5/8`，拒绝 server impersonation context、required role 缺失或额外 database role，并扫描 table/column mutation、database/schema covering capability、agent object `EXECUTE`、`USER::principal` impersonation（含 certificate-mapped `C` 与 asymmetric-key-mapped `K` database user），以及 SQL Server/Managed Instance 上包括 certificate-mapped `C` 与 asymmetric-key-mapped `K` login 在内的 specific LOGIN impersonation。Azure SQL Database `EngineEdition=5` 不执行 SERVER/LOGIN securable query，只执行 database-scope contract；不得据此推断 Azure SQL 没有 server login，必须另行审计 server login、`loginmanager`、Microsoft Entra/external administrator 与 IAM。SQL Server 不存在 database-wide `IMPERSONATE ANY USER`，不得把无效 DENY 当成保护。该 runtime Gate 仍不是 IAM/SQL Audit/ownership 审计替代。
7. `restore` 与 `recover-evidence` 必须同时传 policy、DSSE、trust bundle、pinned trust digest 和两个 sequence floor；direct 对 policy/observation 各三次，recovery 各两次完整读取。保存 stdout JSON、退出码、tool/artifact digest、archive/receipt/evidence/policy/DSSE/trust-bundle 独立 digest、sequence high-watermark、target marker external binding、执行与 observer 身份、UTC 时间、变更单与目标只读 count。evidence 不含路径、server/database/login、connection string 或 payload，不能替代外部 target locator/custody 记录。
8. 只有三遍 archive read、pre-commit target readback、authenticated v3 prepared receipt、commit/publish 后独立 target readback、Job/Event count、semantic HMAC、policy/observation 三遍稳定读取和全部 observation verification clean 才允许接受 direct v4 result。direct evidence 要求顶层 restore runtime 与 publication runtime exact match，policy/observation 均 `ReadPasses=3`、`StableAcrossPasses=true`。prepared receipt 绝不是成功信号。SQL 事务内任一 commit 前失败必须证明整批 rollback；File 失败不得留下已发布目录。
9. 若退出码为 4 且 final evidence 缺失，先假定 target **可能已经成功恢复**。立即隔离 runner，确认 evidence 路径不存在并保全 archive、target、`<evidence>.prepared.json`、原 restore policy/observation/trust bundle identity；不得向同一非空目标盲目重跑、复用 receipt 发起新 restore 或手工删除部分 rows。需要重演时销毁整个隔离目标、创建新 marker/receipt/evidence path 后重新审批。legacy receipt v1/v2 只可只读验证，不能用于新的 recovery。
10. 若决定保留 target，可运行只读 `recover-evidence`：先记录 archive/target/v3 receipt/recovery-policy/DSSE/trust-bundle hash、pinned digest 与 sequence floor，SQL 切换到 `coding_agent_event_archive_restore_recovery` identity，运行 recovery，再确认所有输入未变化并执行 `verify-evidence`。recovered v4 顶层保留原 restore policy/observation，publication 记录 current recovery policy/observation；两者可不同，policy/observation 均必须 passes=2/stable=true。checker 必须得到 `RuntimePolicyRequired=true`、`RuntimePolicyValid=true`、`RuntimeObservationRequired=true`、`RuntimeObservationValid=true`。
11. 在目标 Kubernetes/operations runner 做独立 runtime acceptance：由与 restore writer 分离的 observer 实际读取 imageID、tool artifact、admission result、mount mode、sentinel secret、deny-by-default egress、workload identity/TokenReview 与 signed provenance/attestation，并执行 image mismatch、secret exposure、writable mount、egress escape、stale/revoked key、sequence rollback 等负测。signed statement 只证明 key 对 statement 的签名，不证明 observer 实现、其 Kubernetes 读取或目标集群 enforcement 正确；历史 checker 也不重新查询集群。
12. 恢复后由目标版本应用以只读方式验证 schema 与业务读取，记录实际 RTO/RPO、资源/日志/锁预算，并执行错 key、错 marker、policy/observation byte drift、权限撤销、write-capable recovery identity、进程终止、磁盘满、断网、SQL failover/`KILL SPID` 等故障注入。未完成这些真实证据前，代码存在或 CI green 都不能授权 source delete。

完整命令与 evidence schema 见 [`docs/event-archive.md`](event-archive.md)。本地未配置 SQL master connection 时，SQL 场景的 skip 只能记录为环境缺失；必须查看受保护 production CI 中 `CODING_AGENT_REQUIRE_SQL_TESTS=true` 的零 skip 结果，且不能把 CI 代替生产 SQL/HA 演练。

#### Worker 停机排空契约

`.NET Host` 在调用任何 hosted service 的 `StopAsync` 之前触发 `ApplicationStopping`。Worker 把该信号作为全局停机线性化点，预算绝不能因 hosted-service 逆序停止、阻塞的其他 `StopAsync`、并发调用或 caller cancellation 而从头计算。停机使用三个 cancellation domain：

1. **claim I/O / execution admission**：`ApplicationStopping` 立即关闭 run/decision admission，取消 SQL claim、local queue 读取、空闲等待和 claim backoff；忽略取消后晚返回的 claim 在任何 Git/Docker/workspace 副作用前被第二道 gate 拒绝，run 以 fenced write 回队并记录 `job.claim-released`，decision 只释放 lease；
2. **admitted execution**：已经通过 gate 的 run、Worker decision 与 Combined inline decision 进入同一 active-execution barrier，使用独立 execution token并继续 SQL lease heartbeat。最多等待 `AgentJobs__ShutdownDrainSeconds`，生产默认 120 秒、启动校验范围 1 到 3600 秒；deadline 后才强制取消。普通 run fenced 恢复为 `Queued/Pending` 并记录 `job.interrupted`；审批 decision 保留 `ApprovalIntegrating/Rejecting` 与 checkpoint，记录 `approval.recovery-scheduled` 后释放 lease；
3. **finalization hard deadline**：`AgentJobs__ShutdownFinalizationReserveSeconds` 为 forced cancellation settlement、fenced recovery write 与 telemetry 预留有界窗口，默认 30 秒、启动校验范围 1 到 600 秒。hard deadline 到达后 coordinator 必须返回，不合作 execution 不再让 Worker 无限续租；后续依靠 lease expiry + fencing takeover，旧 fence 的迟到写入必须被拒绝。

所有 `StopAsync` caller 都只 join 一个 signal-anchored coordinator。某个 caller token 取消只表示该 caller 不再等待，不会 disarm drain/finalization deadline，也不会给后续 caller 新预算。admission closed 的发布、`worker.draining` 激活与 drain/finalization timer arm 属于同一个线性化临界区；并发 `StopAsync` 不能越过尚未完成的 shutdown preparation，否则可能在 coordinator 已 disarm/清理后重新武装 timer 或留下卡住的 draining gauge。`Dispose` 只在 coordinator 仍活跃时取消 deadline token 以释放等待；正常完成后只 disarm timer，不能伪造 deadline expiry。`HostOptions.ShutdownTimeout` 在启动时被保证至少为 `ShutdownDrainSeconds + ShutdownFinalizationReserveSeconds`。不要把宿主 timeout 配得更小，也不要把 Kubernetes grace 当成无限执行窗口。

默认 Worker 清单的终止预算为：

```text
application drain            120s
finalization/export reserve   30s
--------------------------------
required                      150s
terminationGracePeriod       180s
```

`150 < 180` 由集成测试校验。Worker 清单禁止被动 `preStop`：Kubernetes 在执行 hook 前就开始计算 termination grace，并在 hook 完成后才发送 TERM；`sleep` 会让 durable claim loop 继续领取任务，同时侵占 drain/finalization 窗口。Worker 没有 Service 流量需要先摘除，因此 Pod termination 应立即触发 SIGTERM/宿主 drain。未来若引入真正的 application-aware drain hook，必须证明它在任何等待前先原子阻断 claim，并重新计算 grace 预算。

#### Developer physical-session cleanup custody（2026-08-18；2026-08-22 fencing + identity + schema-v2 integrity）

Worker 的随机 Developer session copy 位于 `Agent__WorkspaceRoot/developer-sessions`。关闭或 materialization 失败时，执行器先做 bounded immediate delete retry；仍失败则优先同卷 rename 到 `developer-session-quarantine`，并在 `developer-session-cleanup/{pending,processing,settling,exhausted}` 原子记录本地 custody；`settling` 仅是内部 settlement 状态。后台 reaper 启动即 sweep，之后按 interval 运行。每次 pending claim 都创建唯一 `{orphanId}.{claimId}.json` incarnation；长时间删除期间 heartbeat 刷新该 incarnation 的 mtime，stale recovery 同时扫描 processing 与 settling，并兼容旧 `{orphanId}.json` 文件名。

heartbeat 不是 fencing token。删除或 retry/exhausted settlement 前，owner 必须先把自己的 processing incarnation 原子 move 到同名 settling path；只有 move 成功才能发布 fsync 后的 prepared record 或删除完成记录。若 stale recovery 已移动旧 claim，原 owner 失去 source path，不能操作 replacement owner 的唯一 claim。进程在 processing→settling 后崩溃时，stale settling 会重新进入 pending；在 destination 已发布后崩溃时，重复 settling 会被回收。该协议不保证物理 delete exactly-once，但保证 custody 不会被 stale owner 静默覆盖。

active custody 文件名、payload identity 与 tracked path identity 都是删除授权的一部分：pending 只接受 canonical `{orphanId}.json`；新 processing/settling claim 使用 `{orphanId}.{claimId}.json`，stale recovery 仅为升级兼容而接受 canonical legacy `{orphanId}.json`。JSON `OrphanId` 必须与文件名 exact match，且 canonical `RelativePath` 的 direct-child safe leaf 必须稳定派生出同一 `OrphanId`。pending 在执行删除前验证；stale processing/settling 在重新发布前再次验证。非法文件名、损坏 JSON 或 identity mismatch 一律 fail closed；只有 corrupt record 成功 move 到 exhausted 后才增加本次 sweep 的 `ExhaustedRecords`。若 source 已被其他 reaper 移走则按竞态结束；若 move 因 IO/权限失败则保留 active custody、readiness 继续报告 corrupt，并记录低基数 `corrupt-move-failed` 等待后续 sweep，绝不使用 payload 指向另一个 managed workspace。若 retry/exhausted canonical destination 已存在，reaper 还必须验证相同 custody lineage、attempt non-regression 与无 active claim owner；destination 无效或冲突时保留 owned settling claim并记录低基数 `settlement-conflict`，不能仅因文件存在就删除当前 custody。
corrupt record 成功移入 exhausted 也不能释放 quarantine 的 custody。只有 canonical `{orphanId}.corrupt-{guid}.json` 或 `{orphanId}.{claimId}.corrupt-{guid}.json` marker 才会继续占有相同 orphan，阻止后续 untracked-quarantine reconciliation 重新生成 pending record并删除本应保留的 workspace；malformed/lookalike marker 不参与 identity。该 continuity 修复封闭了“损坏 claim 已隔离，但同一目录又被 reconciliation 重新授权删除”的绕过路径。

pending→processing claim 现在区分 `claimed`、source-missing race 与 source-still-present transition failure。`IOException` 或 `UnauthorizedAccessException` 不再自动终止整轮 sweep：race 记录 `claim-race`；权限/IO 阻断记录 `claim-move-failed` 并保留 pending custody。processing→settling 同样先独立完成 ownership move，再刷新 recovery mtime；move 失败且 processing source 仍存在时记录 `settlement-move-failed` 并保留 processing custody，move 已成功但 mtime refresh 失败时记录 `settlement-timestamp-refresh-failed`、继续 owned settlement，不把已经 fenced 的 claim 误报为 takeover。

stale processing/settling recovery 也按单记录 fail closed：last-write timestamp 无法读取时记录 `stale-recovery-metadata-failed` 并保留 claim；recovery move 或 duplicate-claim delete 遇到 IO/权限失败且 source 仍存在时记录 `stale-claim-transition-failed`，source 已消失只记录 `stale-claim-race`；stale `.prepared` 删除失败记录 `stale-prepared-delete-failed` 并留待后续 sweep。上述故障不会授权 workspace delete，也不会让一个异常 artifact 打断整轮 reaper。

pending selection 使用原子持久化的 `developer-session-cleanup/pending-scan.cursor` 做跨 sweep/restart round-robin。每轮最多验证 `4 × ReaperBatchSize` 个 filename-ordered 记录，只有原子 move 到唯一 processing claim 成功后才消耗 claim batch；corrupt quarantine move failure、尚未到 `NextAttemptAt` 的 retry 和并发 claim loser 只消耗有界 scan window，不会固定占住队首。cursor 只接受 canonical lowercase `{orphanId}.json`，文件内容最多 128 bytes，以同目录 write-through temporary + atomic replace 发布；损坏/不可读或无法持久化时分别记录 `scan-cursor-read-failed`、`scan-cursor-write-failed`，当前进程仍保留内存游标。cursor 是公平性提示，不参与 custody identity、删除授权或 exactly-once 证明。

stale processing、stale settling、stale `.prepared` 与 untracked quarantine reconciliation 也分别使用 `processing-scan.cursor`、`settling-scan.cursor`、`prepared-scan.cursor`、`quarantine-scan.cursor`。每类每轮只选择 `4 × ReaperBatchSize` 个 filename-ordered 候选，并把游标原子持久化，因此坏/不可处理前缀在进程重启后也不会永久饿死后续 artifact；窗口选择只保留两个 O(batch) 的有界集合。该实现仍需完整枚举相应目录才能选出 cursor 后候选与 wrap-around 候选，所以文件读取/metadata 处理有界，但目录枚举 CPU 仍为 O(n)。超大 backlog 的下一步应采用按 prefix 分片的目录布局或有索引的 durable queue，不能把当前 cursor 宣称为超大目录扩展性已解决。

pending scan 与四类 administrative scan 在枚举器创建和 lazy `MoveNext` 两个阶段都隔离 `IOException`/`UnauthorizedAccessException`。发生故障时，pending 记录 `pending-scan-enumeration-failed`，processing/settling/prepared/quarantine 记录 `administrative-scan-enumeration-failed`；该 root 本轮返回空窗口、丢弃已经部分枚举的候选且不推进 cursor，其他独立 custody root 继续。不得用 `IgnoreInaccessible` 把未知记录静默当成不存在；无法枚举的 root 必须保留 custody，并由 readiness/告警继续暴露。cancellation 与未知异常仍传播。

pending/stale destination record read 的 source-missing race 与 IO/ACL denial 已按单 artifact 隔离；fenced settlement publish 遇到 `UnauthorizedAccessException` 会保留 settling custody，`IOException` 的 outcome unknown 路径只在重新读取 canonical destination 并验证同一或更新 lineage 后才按幂等成功收敛，destination 不可读、缺失、无效或冲突都禁止删除 owned settling claim。untracked quarantine registration 的单目录 `IOException`/`UnauthorizedAccessException` 同样不再终止整轮 reconciliation：故障目录原样保留并记录 `quarantine-reconcile-failed`，后续合法 quarantine 仍可登记和清理。

reaper 的 due/claim/settlement 时间按 record attempt 采样，不再复用 sweep 开头的单一时间。每条 record 读取后取得 fresh observed time，并把 `attemptStartedAt` 向上钳制到不早于该 record 已持久化的 `UpdatedAt`，再判断 `NextAttemptAt`；成功 claim 后以它记录 `ClaimedAt/UpdatedAt`。删除结束且 heartbeat 停止后再取得 `settledAt`，并向上钳制到不早于 attempt start。retry/exhaustion 的 age、`LastAttemptAt`、`UpdatedAt` 与 `NextAttemptAt = settledAt + RetryDelay(attempt)` 都基于该 settlement 时间；取消返回 pending 也刷新 `UpdatedAt`，但不增加 retry attempt。这样即使一次 delete 比退避更久，新 pending record 也不会在发布时已经到期形成 hot retry；同一 batch 后续 record 若在前序长操作期间变为 due，也能在当前 sweep 被处理；前后 sweep 之间 wall clock 回拨也不会让本进程写出倒退于已有 record timeline 的 claim。该钳制仍不把跨节点 wall clock 变成 monotonic clock；生产仍需 NTP/节点时钟监控与真实 RWX 多 Worker 验收。

custody JSON 通过固定 `16 KiB + 1 byte` 缓冲区读取完整有界快照，不依赖 `FileStream.Length`；第 `16 KiB + 1` 个 byte、空文件、duplicate property、未知字段、大小写 alias、非 strict number/null/required-member 语义都会在删除或 stale republish 前 fail closed。写入端先序列化 UTF-8 bytes 并执行同一 `16 KiB` 上限，再 write-through、flush-to-disk 和 atomic move，避免 reader 有上限而 writer 没有对称合同。schema 还限制 immediate/reaper attempt 为 `0..10` / `0..1000`、failure code 最长 `128`、claim owner 最长 `256`，并要求 `CreatedAt <= UpdatedAt`、`NextAttemptAt >= CreatedAt`、可选 `LastAttemptAt/ClaimedAt` 落在 `[CreatedAt, UpdatedAt]`、`ClaimOwner/ClaimedAt` 成对出现。损坏 record 走既有 corrupt move：成功移入 exhausted 后继续扫描后续 record，move 失败则保留 active custody；processing/settling 均不得 republish 损坏 claim。最大合法 reaper count 使用饱和递增，避免持久化边界值触发 `OverflowException` 终止整轮 sweep。

custody 使用 schema `2` 双读/单写迁移。schema `1` 只在没有 `ContentSha256` 时兼容读取；所有新写以及 v1 的 retry、stale recovery、settlement 重写都通过 prepared-write 升级成 schema `2`。v2 的 `ContentSha256` 必须是 canonical lowercase 64-hex SHA-256；checksum 输入由 `Utf8JsonWriter` 按固定字段顺序编码 schema version、orphan/path、created/updated/next-attempt、immediate/reaper attempt、failure/last-attempt、claim owner/claimed-at，并排除 checksum 本身。reader 对 expected/actual digest 做 fixed-time byte comparison。任何覆盖字段 drift、checksum drift/缺失/非 canonical、携带 checksum 的 schema downgrade 或 future schema 都在 workspace delete、stale republish 和 destination reconciliation 前 fail closed。v1 owned claim 与语义等价的 v2 destination 在 publish-outcome-unknown 路径可幂等收敛，避免升级本身制造重复 custody。

这个 SHA-256 是无密钥的 canonical semantic integrity check，只能检测意外 bit rot 或未同步修改；它不是 MAC、数字签名、PVC 访问控制或 malicious-tamper boundary。能写 PVC 的主体可重算 digest，legacy v1 兼容窗口内还可降级 record。strict schema、checksum、PVC quota、inode/容量告警和真实存储 corruption 监控必须分别管理，不能把 checksum 宣称为攻击者防护。

生产默认：

- `DeveloperSessionCleanup__Enabled=true`，Production Worker 禁用会在 serving traffic 前 fail-fast；
- immediate attempts `3`、间隔 `100ms`；reaper interval `30s`、claim batch `32`、每轮 pending scan window 最多 `128`；
- reaper attempts `20`、最大 orphan 年龄 `24h`；退避 `5s` 到 `300s`；processing claim timeout `120s`、默认 heartbeat `30s`（timeout/3，且限制在 1..30s）；pending、processing、settling、prepared 与 quarantine 每类 scan window 默认最多 `128`；
- active backlog 大于 `100` 时 readiness degraded；corrupt、exhausted 或达到最大年龄时 unhealthy。 readiness inspection 的 active JSON 读取上限为 `min(HealthMaxPendingRecords + 1, 10,000)`，exhausted filename 分类上限为 `10,001`；超过任一界限时 status 仅返回已观察 lower bounds，并以 `InspectionTruncated=true` 直接 unhealthy，不能因探针超时或未扫描尾部而 fail open。`/health` 还输出 `legacyActiveRecords` 与 `integrityProtectedActiveRecords` 以观察 v1→v2 迁移和回滚排空；legacy count 本身不直接使 readiness unhealthy。

custody path 只允许 `developer-sessions/<safe-leaf>` 或 `developer-session-quarantine/<safe-leaf>`；managed root 和每一级管理目录必须是已验证的真实目录，不能是 reparse point。非法 quarantine leaf 绝不递归删除，只生成 deterministic、payload-free corrupt marker，因此 readiness 会阻断继续发布，但其他合法 orphan 仍可清理。metrics `coding_agent.developer_session_cleanup.attempts/quarantined/reaper` 只使用低基数 `outcome/renamed` 标签；reaper outcome 包含固定的 `claim-lost`、`claim-race`、`claim-move-failed`、`corrupt-claim`、`corrupt-move-failed`、`settlement-conflict`、`settlement-move-failed`、`settlement-timestamp-refresh-failed`、`stale-claim-race`、`stale-claim-transition-failed`、`stale-recovery-metadata-failed`、`stale-prepared-delete-failed`、`pending-record-read-race`、`pending-record-read-failed`、`stale-destination-read-race`、`stale-destination-read-failed`、`settlement-destination-read-failed`、`settlement-publish-failed`、`quarantine-reconcile-failed`、`pending-scan-enumeration-failed`、`administrative-scan-enumeration-failed`、`scan-cursor-read-failed`、`scan-cursor-write-failed`、`administrative-scan-cursor-read-failed` 与 `administrative-scan-cursor-write-failed`，不包含 orphan/claim/session identity。新 counter `coding_agent.developer_session_cleanup.custody_integrity` 只允许 `legacy-read`、`checksum-invalid`、`unsupported-schema` 三种 outcome，也不包含持久 identity。

这些记录与目录必须随 `/workspace` RWX PVC 持久化，并且底层存储必须为同一 filesystem 内 rename 提供原子性、为跨 Worker mtime 提供足够一致的可见性；不满足这些语义的 RWX 后端不能通过生产 Gate。如果平台把 `Agent__WorkspaceRoot` 改到 `emptyDir`，节点永久丢失后无法依靠本地 custody 恢复。local custody 只负责 physical copy cleanup，不替代 SQL `AgentDeveloperSessionCheckpoints`，不保存源码、命令、物理外部路径或明文 session identity，也不构成 filesystem delete exactly-once。
Worker Deployment 必须保留 `strategy: Recreate` 和 Pod-template annotation `coding-agent.openai.com/developer-session-cleanup-custody-schema: "2"`。升级可双读 v1/v2，但仍应冻结提交并排空旧 Worker，避免 custody writer/reader 与其他 durable replay 合同混跑。回滚到不理解 v2 的旧 Worker 前执行以下 fail-closed runbook：

1. 冻结新任务/Developer session 提交并确认 API 不再产生新 physical cleanup；
2. drain 当前 Worker 到零 active operation，停止所有 reaper writer；
3. 检查 `/health`：`pendingRecords=0`、`processingRecords=0`、`legacyActiveRecords=0`、`integrityProtectedActiveRecords=0`，并确认 `corruptRecords=0`、`exhaustedRecords=0`、`inspectionTruncated=false`；
4. 从准备回滚前正在运行的 exact production image digest 实例化 `deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml`，替换零 digest placeholder 和目标 PVC；保留 volumeMount 与 PVC source 两处 `readOnly: true`，不得把 Job 加入 base kustomization，也不得在旧 Worker 或任何 cleanup writer 仍运行时执行；
5. Job 内运行 `/opt/coding-agent/tools/developer-session-cleanup-preflight/CodingAgent.DeveloperSessionCleanupPreflight.dll --workspace-root /workspace --max-entries 100000 --stability-delay-ms 5000 --json`。工具只读且不创建缺失目录；它用两遍 canonical SHA-256 snapshot 阻断 active session、quarantine、pending/processing/settling/prepared/exhausted custody、非法 cursor、未知 artifact、reparse/ACL/IO/entry-limit 失败和扫描期间漂移。不要通过手工解析或忽略损坏 JSON 来绕过 blocker；
6. 退出码 `0` 表示两遍稳定且 cleanup 管理状态完全清空；`2` 是调用错误，`3` 是已知 blocker，`4` 是扫描不完整或快照不稳定。`2/3/4` 均不得授权回滚。若需处置 exhausted/corrupt/quarantine evidence，必须另走人工恢复和不可变取证流程，preflight 本身不会修改它们；
7. 即使 exit `0`，也只授权 cleanup-state 兼容条件；SQL schema、active durable operation、Replay Contract、signed deployment-route、镜像/配置和整体 rollback checklist 仍须独立通过。只有全部条件都有不可变发布证据时，才允许应用旧 Worker。

旧 strict Worker 不理解 `ContentSha256`，会把 v2 record fail closed；如果错误回滚时仍有 active custody，它还可能把记录移入 exhausted 并停止自动清理。因此 `Recreate` 只避免新旧 Pod 同时运行，不替代回滚前 active-custody drain。真实 RWX、多节点 mtime/rename、storage corruption、Pod kill 与回滚演练仍是生产 Gate。

#### Developer logical-session terminal lifecycle（2026-08-18）

SQL `AgentDeveloperSessionCheckpoints` 使用 `Prepared/Materialized/Completed/ManualRecovery/Aborted`。`Aborted` 只能从 `Materialized` fenced 提交；`ManualRecovery` 和 `Aborted` 在 `OpenAsync` 创建物理目录前 fail closed。`Completed` 必须存在 generation-coupled 的 immutable result；当前 writer 写 schema v2 lossless canonical JSON，reader 只接受 legacy normalized v1 与 v2。恢复会完整校验 envelope/canonical bytes、checkpoint/result coupling、work-item identity、operation/content state、exact original-content hash 和 portable 规范相对路径，再直接返回 patch，不 materialize workspace。运维不得直接改表恢复终态或修改 result。

可写入的终止 code 只包括 `agent-abort`、`round-limit`、`llm-call-limit`、`repeated-action-limit`、`no-progress-limit` 与 `prompt-budget-limit`。不得把用户/模型 abort message、异常消息、Prompt、路径或源码复制到 `TerminationCode`。provider/store transient failure、durable integrity failure 与 cancellation 不是确定性终态，应保留既有恢复或人工处置语义。

升级前 migration Job 必须应用 `TerminationCode/AbortedAt`、`AgentDeveloperSessionResults`、checkpoint generation 唯一键、复合 FK、CHECK constraints 和最小权限，再启动新 Worker；schema validator 不会自动修复。result 表的 runtime 权限只能是 SELECT/INSERT，禁止 UPDATE/DELETE/ALTER/CONTROL。schema-v2 rollout 必须冻结提交并 drain 旧 Worker 到 0，避免旧 writer 继续生成会归一化 CR/LF/Unicode 的 v1 result；不能把不兼容 v1 row 原地“修复”为 v2 或覆盖 append-only evidence。

`Completed` result 现在独立于 round step 和 physical workspace：恢复不调用模型、不加载 `AgentDeveloperSessionSteps`、不读取源目录，也不创建 session copy。`Aborted`/`ManualRecovery` 仍阻止重入。build/test 不重放，read-only dispatch 窗口和外部副作用 exactly-once 仍不受该结果合同保证。

#### Developer round step journal 数据安全与监控（2026-08-18）

`agent.AgentDeveloperSessionSteps` 保存 exact Prompt、action/observation JSON、源码/diff 片段和可能的命令输出，只能视为高敏私有恢复数据：

- 禁止把 `PromptPayload/ActionPayload/ObservationPayload` 写入日志、Activity tag、metric tag、公共 `AgentJobEvents`、SSE、trajectory、错误响应或工单附件；应用指标只允许固定 `operation={load|prepare|complete}` 与 `outcome={success|failure|cancelled}`。
- SQL Server 必须启用 TDE，备份必须单独加密；runtime 账号仅保留 schema 中声明的 SELECT/INSERT/列级 UPDATE，migration、runtime、archive/restore 身份继续隔离；启用数据库审计，并通过组织 KMS/HSM 管理证书、备份 key 与轮换。
- `AgentDeveloperSessionSteps` 暂无在线 DELETE/overwrite retention executor；不得为控制容量而手工删行、改状态或覆盖 payload。容量治理必须先经过受控 archive/restore/approval 设计。
- 应用监控 `coding_agent.developer_step_store.operations/errors/duration/journal_rounds`；SQL 侧同时监控表/LOB/索引大小、data/log file growth、写入吞吐、P95/P99 duration、lock wait、deadlock、blocked session、tempdb、备份窗口和 forced plan/执行计划漂移。
- `Prepare/Complete` 依赖 `(SessionId, RoundNo)` 聚集主键和 Serializable key-range lock；任何索引、隔离级别、query hint 或权限变更都必须重新跑真实 SQL 并发/故障注入。当前本地 skip 结果不能作为该 Gate。

恢复语义分两类：未完成 session 按 accepted observation/step journal 恢复，`ApplyTextEdits` 通过逐文件 durable receipt 重物化；Completed session 直接 replay 独立 immutable patch result。read-only action 与 build/test 不重放。两类语义都不承诺外部 side effect exactly-once。

### 1.4 配置和凭据隔离

`configmap.yaml` 包含三个 ConfigMap：

- `coding-agent-config`：端口、SQL durable job、SQL Conversation provider 和 OTel 公共配置；
- `coding-agent-api-config`：API Key、限流、同步执行关闭、强制人工审批，以及 command-approval credential 的 reviewable role/project scope；
- `coding-agent-worker-config`：workspace allowlist、Docker backend、模型 endpoint 和 Docker mTLS 客户端环境。

shared `coding-agent-config` 是 OTLP endpoint、明文风险开关、compression、metric reader temporality 与 default histogram aggregation 的唯一 Kubernetes ConfigMap 配置源，并精确设置 `OpenTelemetry__Otlp__Endpoint=https://otel-collector.observability.svc.cluster.local:4317`、`OpenTelemetry__Otlp__AllowInsecureEndpoint=false`、`OpenTelemetry__Otlp__Compression=None`、`OpenTelemetry__Otlp__MetricTemporalityPreference=Cumulative` 与 `OpenTelemetry__Otlp__MetricDefaultHistogramAggregation=ExplicitBucketHistogram`。API/Worker role ConfigMap、API/Worker/migration/submission-operation workload 都禁止 override。OTLP metadata 的 authoritative 应用键是 `OpenTelemetry:Otlp:Headers`；Kubernetes 只允许 API/Worker 从各自 Secret 的 `otlp-headers` key 注入 `OpenTelemetry__Otlp__Headers`，其他 ConfigMap/workload 不得提供该键。全部 ConfigMap/workload 都禁止标准 `OTEL_EXPORTER_OTLP_*` endpoint/headers/protocol/timeout/insecure/certificate/client-certificate/client-key、通用/per-signal compression 以及两项标准 metric reader 环境变量。应用配置是 authoritative source；通用 `OTEL_EXPORTER_OTLP_COMPRESSION` 在应用层只有取 `none`/`gzip` 且与应用值一致时可启动，但 Kubernetes 为保持单一配置源仍完全禁止。不要依赖 SDK/Collector 默认值，也不要同时维护应用键和标准环境变量两套可漂移配置。`AllowInsecureEndpoint` 只用于显式接受 HTTP 明文，不是 HTTPS certificate-validation bypass；生产 required-exporter 模式完全拒绝它。Production 还 exact 固定 `OpenTelemetry__RequireMutualTlsInProduction=true` 以及 `OpenTelemetry__Otlp__TlsCaCertificatePath=/var/run/secrets/coding-agent/otlp-client/ca.pem`、`TlsClientCertificatePath=.../cert.pem`、`TlsClientKeyPath=.../key.pem`。这三个应用键是唯一受审 TLS 路径入口；标准 OTLP certificate/client-certificate/client-key 环境变量仍 fail closed，而且应用不会把受审路径复制为这些 SDK alias。自有 exporter `HttpClientFactory` 是唯一 TLS material 消费入口，使用 CA-only `CustomRootTrust`，不要求把企业 CA 写入系统 trust store，并以独立 leaf-first client chain 与 private key 建立 mTLS。private-key 文件在 validator 与 factory 中都以 pinned byte/char buffer 读取，输入缓冲区在成功和异常路径 deterministic zeroize，不生成额外 immutable plaintext `string`；已导入的 key handle 仍持续到 exporter `HttpClient` dispose。每个 CA/certificate/key path 在 validator 和 factory 消费时都重新形成 bounded stable regular-file snapshot：Windows 用 no-follow `CreateFileW`、read-only sharing、volume serial + 128-bit file ID 与 write/change time；Linux 用 `open(O_NOFOLLOW|O_CLOEXEC|O_NONBLOCK)`、`statx(AT_EMPTY_PATH)`、device/inode、必需的 type/size/mtime/ctime，并在 kernel 返回时加入 mount ID。首 handle 双遍内容验证后保持打开，再二次打开当前 path 并复核 identity、长度、时间和内容；startup validation 成功不授予后续 factory 信任。validator 与每次 exporter factory invocation 还共享同一证书语义策略：所有 CA 都必须当前有效并声明 CA BasicConstraints；client leaf 必须当前有效，存在 EKU 时必须包含 clientAuth；leaf 后的所有 chain entry 必须当前有效且声明 CA。缺失 EKU 继续视为未施加用途限制；本批次没有新增 leaf BasicConstraints、KeyUsage、CA KeyCertSign、完整 client-chain-to-CA 或 revocation 强制要求。即使三个路径仍是普通文件，启动后替换为 expired client、wrong clientAuth EKU、non-CA intermediate、expired CA 或 non-CA trust certificate，也会在 factory 消费新 snapshot 时 fail closed。失败只返回稳定的无路径、无 PEM/key、无 inner exception 诊断。OpenTelemetry .NET 1.17.0 的进程内 SDK alias 只保留给没有公开 setter 的 default histogram aggregation，不承载任何 TLS material。

OTLP headers 按固定 OpenTelemetry .NET 1.17.0 语义处理：完整字符串先 URI decode，再按逗号和每项首个等号切分。仓库额外限制编码/解码长度、最多 32 项、name/value 长度，拒绝空 entry、非法或大小写重复 name、控制/换行字符、transport/propagation/grpc 保留头，并为防止 decode 改变结构有意拒绝 `%2C`/`%3D`。空 value 可以用于明确清空，常见 `Authorization` 可用，但 options/startup/admission 诊断不得回显 value。Secret rotation 必须在 Collector 端先建立重叠接受窗口，再更新 API/Worker Secret 并滚动重启，确认新 credential 真实 export 成功后撤销旧值并验证旧值失败；静态清单、SDK option/reflection 或 startup green 都不证明 Collector 收到了正确 header。


仓库内已有真实 Kestrel loopback wire Gate：它从生产 `AddAgentObservability` 注册路径解析 `TracerProvider`/`MeterProvider`，生成真实 Activity/measurement 并 `ForceFlush`。除 HTTP/protobuf、gRPC、headers、framing 与 Gzip 外，mTLS case 使用真实 socket/TLS，覆盖 HTTPS HTTP/1.1、TLS HTTP/2、custom CA、client leaf-first intermediate chain、客户端证书认证、无客户端证书握手失败以及非空 protobuf body。该 Gate 不是 fake handler，但 Collector 仍是本机 test server；它不代表目标 Collector 的企业 PKI、auth policy、证书吊销/轮换、CNI、queue/retry/backpressure 或 backend ingest 已通过。

Secret 示例拆成：

- `coding-agent-api-secrets`：scoped Agent API credential tuple、command-approval operator API key、API/operator SQL 连接、API OTLP Header；
- `coding-agent-worker-secrets`：模型 Key、Worker SQL 连接、Worker OTLP Header；
- `coding-agent-migration-secrets`：migration 专用 SQL 身份；
- `coding-agent-docker-client-tls-v0000`：版本化、不可变的 Docker daemon CA 和 Worker 客户端证书源 Secret；
- `coding-agent-api-otlp-client-tls-v0000`：版本化、不可变的 Collector CA 与 API 客户端证书源 Secret；
- `coding-agent-worker-otlp-client-tls-v0000`：版本化、不可变的 Collector CA 与 Worker 客户端证书源 Secret；API 与 Worker client identity 不得复用。

API Pod 明确不引用：

- `OpenAI__ApiKey`；
- `DOCKER_HOST`、`DOCKER_TLS_VERIFY`、`DOCKER_CERT_PATH`；
- `coding-agent-docker-client-tls-v0000`；
- `/workspace` PVC；
- `coding-agent-worker-config`。

即使平台 Secret 系统底层复用同一 SQL 密码，也应保持独立 Secret 对象和键名；更佳方案是为 API、command-approval operator、Worker、migration 使用不同数据库身份，并根据实际 SQL 调用验证最小权限。不要在没有权限回归测试的情况下凭空撤销 Worker 所需权限。

command-approval operator credential 是 `{ApiKey, CredentialIdSha256, ActorSha256, Role, ProjectScopeSha256, NotBeforeUtc, ExpiresAtUtc, RevokedAtUtc?}` 完整配置。API key、credential ID、Actor、两个 UTC 窗口与可选撤销时刻必须只从 Secret 注入；role/scope 是可审查授权策略，位于 API role ConfigMap。`ApiKey` 是 authentication factor，独立生成且唯一的 `CredentialIdSha256` 是 credential instance，`ActorSha256` 是稳定 principal，`AuthorizationSha256(actor, role, scope)` 是授权 binding；credential ID 与 Actor 均禁止从 API key 派生。operator 路由只接受专用 `X-Agent-Command-Approval-Operator-Key`，任何 ambient `Authorization` Header 都 fail closed。允许矩阵为 `Reader=list/get`、`Denier=list/get/deny`、`Approver=list/get/grant/deny`；同一 Actor 可以持有多个 role/scope binding。所有 list/get/decision 都由 SQL exact scope predicate 再次隔离，跨 scope UUID 返回 not found。legacy `ApiKey`/`ApiKeys`、重复 API key/credential ID、未知 role、uppercase/非法 digest、非 UTC或越界撤销时刻、缺失任一 required 字段都会在 enabled deployment 启动期 fail closed。

`ProjectScopeSha256` 必须从受信控制面给任务分配的稳定 `AgentRunRequest.SourceIdentity` 派生：`SHA256(UTF8("explicit" + NUL + SourceIdentity))`。禁止使用 `ProjectPath`、Pod/PVC mount path、Worker 当前路径或未经授权的终端用户输入；原始 identity 会进入 durable payload/备份，不能含凭据、连接串或 PII。

凭据基础窗口采用 UTC 半开区间 `[NotBeforeUtc, ExpiresAtUtc)`，每个窗口为 900–86400 秒；若配置 `RevokedAtUtc`，它必须位于窗口内部且有效终点变为 `min(ExpiresAtUtc, RevokedAtUtc)`。Production `AgentCommandApprovalOperator__CredentialExpiryWarningSeconds` 固定为 `900`；每个配置 scope 在 startup 必须由 active Approver 连续覆盖至少 900 秒。运行中 effective coverage 小于 900 秒时 readiness `Degraded`，coverage 归零时 `Unhealthy`，聚合 `/health/ready` 均返回 `503`，使流量在 expiry 或 scheduled revocation 前排空。Key rotation 必须为 next credential 生成新的独立 credential ID，并保持同一 authorization binding 的 actor/role/scope，窗口至少重叠 900 秒。

Production API 还必须 exact 配置 `AgentCommandApprovalOperator__CredentialRevocationMode: SqlServer`，且 Deployment、Secret 或 overlay 不得覆盖为 `ConfigurationOnly`；后者只允许非 Production 开发环境。resolver 在每个 operator HTTP 请求的认证阶段，用 `ConnectionStrings:CodingAgentCommandApprovalOperator` 对全部已配置 credential ID 调用 `agent.GetAgentCommandApprovalOperatorCredentialRevocations`；同一请求只缓存共享 Task，不跨请求缓存撤销结果。命中 central ledger 的 credential 立即返回 `401`；SQL 连接/timeout/结果协议异常或 high-watermark 回退时请求返回 `503`，startup validator 与 readiness 同样 fail closed。API/operator 角色只能执行 query procedure，不能直接访问 ledger 或执行 revoke procedure；单独治理的 `coding_agent_command_approval_security_admin` 只能执行 `agent.RevokeAgentCommandApprovalOperatorCredential`，不能 query 或直接改表；runtime 两个 procedure 都不能执行。配置型 `RevokedAtUtc` 和 immutable/versioned Secret rollout 继续用于 scheduled revocation、凭据删除与 defense-in-depth，但不是紧急撤销的唯一通道。企业 OIDC/mTLS/PAM、自动签发、双人审批、break-glass 和外部可信 anti-rollback 仍需外部集成。

#### OpenAI 配置范围与模型目录刷新

应用在 `AddCodingAgent` 注册服务前调用 `OpenAIOptions.ValidateProductionRanges()`；内部 provider/model-catalog 构造路径也复核相同范围。以下值均为闭区间，越界或交叉约束失败必须使启动 fail closed：

| 配置 | 允许范围 |
|---|---:|
| `OpenAI:RequestTimeoutSeconds` | `1..3600` |
| `OpenAI:JsonRetryCount` | `0..5` |
| `OpenAI:RetryBaseDelayMilliseconds` | `0..60000` |
| `OpenAI:RetryMaxDelaySeconds` | `1..300` |
| `OpenAI:ModelCatalogCacheSeconds` | `1..86400` |
| `OpenAI:MaxCachedModelClients` | `1..128`；production Worker exact `32` |

同时必须满足 `RetryMaxDelaySeconds * 1000 >= RetryBaseDelayMilliseconds`。Kubernetes 环境变量使用 `OpenAI__*` 名称；不要依赖运行时 `Task.Delay`、`CancelAfter` 或日期计算异常代替启动校验。

chat completion POST 的 transport 策略与应用层 JSON 重试配置分离。默认 OpenAI endpoint 和自定义兼容 endpoint 都显式构造受控 `OpenAIClient`，设置 `RetryPolicy=0`、`HttpClient.Timeout=Timeout.InfiniteTimeSpan`、`ClientPipelineOptions.NetworkTimeout=Timeout.InfiniteTimeSpan`；调用方逻辑期限仍由 provider soft timeout 与 outer hard deadline 负责。`openai-transport/v8` 使用 `SocketsHttpHandler`、`UseProxy=false`、`AllowAutoRedirect=false`，禁用 cookie、ambient credentials、pre-authentication 与 automatic decompression；显式代理只建立单次 HTTP/1.1 CONNECT。handler 固定 15 秒 connect timeout、2 分钟 pooled lifetime、1 分钟 idle timeout、5 秒/64 KiB response drain、64 KiB response header、request/response 各 16 MiB hard limit、同一 descriptor 内共享的 64 MiB request-buffer budget和独立 64 MiB response-buffer budget。request initial admission 使用 weighted FIFO，最多 64 waiter、最长 5 秒；扩容先完整预留新数组，按旧/新 backing array 瞬时共存计费，容量不足 fail-fast，lease 保留到 replacement content dispose。response admission 在 provider headers 后、SDK body buffering 前执行，每个响应完整预留 16 MiB，strict FIFO、最多 64 waiter、最长 5 秒；正常 lease 保留到 response content dispose，读取失败、正文超限或取消立即释放。两侧 64 MiB 都只是保守 buffer reservation，Prompt、SDK object、其他 response object 与 GC/数组 overhead 仍须单独纳入 Pod memory request/limit、并发和压力测试。一次 durable 授权不得被 SDK 或 handler 自动扩展为多个 chat POST/CONNECT attempt。 两侧 admission 都必须导出无动态标签的当前态 gauge：request 侧 `coding_agent.openai_request_buffer.bytes_queued`、`coding_agent.openai_request_buffer.waiters` 与 response 侧 `coding_agent.openai_response_buffer.waiters`，以及秒单位、固定 outcome 的 `coding_agent.openai_request_buffer.admission_wait{outcome=granted|cancelled|capacity-timeout|setup-failure|completed-cleanup}` 与 `coding_agent.openai_response_buffer.admission_wait{outcome=granted|cancelled|capacity-timeout|setup-failure|completed-cleanup}`。histogram 只统计真正进入 linked list 的 waiter，每次 grant/cancel/timeout/setup failure/防御性 cleanup exact-once 记录；立即 grant、zero-byte、pre-cancelled 和 queue-full 调用不产生样本。与各自 `bytes_reserved` 和 `admission_rejections` 联合告警，持续排队和 p95/p99 上升应在 queue-full/capacity-timeout 发生前暴露。gauge 是 process-local 状态，histogram 累积状态也会随进程重启重置；必须按 `service.instance.id` 分副本观察，不能把 Pod 重启后的归零当作上游恢复证据。 request `bytes_reserved` 表示当前 reservation，`bytes_queued` 表示等待中的 reservation demand；后者不是已分配内存或 RSS，且两者之和可以超过 64 MiB。`waiters` 高但 `bytes_queued` 低提示大量小请求，反之提示少量大请求或 weighted head-of-line pressure。两个 admission histogram 通过 `InstrumentAdvice<double>` 默认声明秒单位边界 `[0, 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10]`；部署方 View 优先于 Advice，但任何覆盖都必须在 5 秒 timeout 附近保留生产排障所需分辨率。

Agent Prompt materialization 还有独立于 provider request/response buffer 的进程级 admission。Planner、Developer、PatchJudge、Reviewer 共用 `64,000,000 characters` weighted FIFO budget，生产参数冻结为最多 `64` 个 waiter、最长 `5` 秒。queue full 立即抛出稳定 `queue-full` rejection；已排队但容量未在时限内释放时抛出 `capacity-timeout`。两类 definitive local rejection 都发生在 Prompt `StringBuilder`/serialization 和 `IAgentJsonClient` dispatch 前；caller cancellation 也会移除 waiter 并推进队首。Durable Job 的通用失败路径把它们收敛为普通终态，不自动 retry、不进入 `ManualRecovery`，只有 operator/user 显式 retry 才形成新 attempt。该语义避免容量事故触发自动重放风暴，但同步运行入口若启用仍须由上层把本地容量拒绝映射成明确 overload 响应。

Prompt gate 必须导出无动态 payload 标签的 `coding_agent.prompt_memory.characters_reserved`、`coding_agent.prompt_memory.characters_queued`、`coding_agent.prompt_memory.waiters`、`coding_agent.prompt_memory.admission_rejections{reason=queue-full|capacity-timeout|cancelled}` 与秒单位 `coding_agent.prompt_memory.admission_wait{outcome=granted|cancelled|capacity-timeout|setup-failure|completed-cleanup}`。wait histogram 使用 `[0, 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10]` 建议边界；View 可以覆盖但必须保留 5 秒附近分辨率。queue-full counter 增长、capacity-timeout 增长、`waiters` 长时间接近 64、queued/reserved characters 持续高位或 p95/p99 接近 5 秒都必须告警。所有 current gauge 都是 per-process；多 Pod 聚合必须保留 `service.instance.id`，且本地 gate 不是 distributed quota。characters reservation 不等于 UTF-16 backing array 精确 bytes，更不等于 managed heap、RSS、cgroup 或 Pod memory limit；上线前仍须以真实并发 Prompt、GC、provider latency、cgroup memory pressure 和 OOM behavior 建立容量证据。

只有在完整 provider response 已被观察后，本地 JSON/schema 校验失败才可按 durable 规则重新授权受控尝试；明确的 structured-output 拒绝不是 transport retry。durable handler `semantic-kernel-json/v10` 在构造时冻结 `MaxOperationDispatches = JsonRetryCount + 1`，并把 `openai-endpoint/v2` endpoint fingerprint 与 `openai-transport/v8` transport fingerprint 纳入 operation input hash。request-body 超限为 `local_request_body_limit` / `request_body_too_large`；request-buffer admission/growth rejection 为 `local_request_buffer_admission` / `request_buffer_unavailable`；response-buffer admission rejection 为 `local_response_buffer_admission` / `response_buffer_unavailable`；response-body 超限为 `local_response_body_limit` / `raw_response_too_large`；provider 返回的完整内容含 malformed UTF-16 时为 `local_response_encoding` / `raw_response_malformed_utf16`，不保存 raw payload/hash，并以已提取的 provider usage 结算。request-body/request-buffer 两类发生在物理 transport 前；response-buffer/body 两类发生在 provider 已返回 headers 后，不能证明 provider 未执行或未计费；encoding 类明确发生在响应及 usage 已返回之后。五类 definitive local failure 都不自动 resend、不进入 ManualRecovery；checkpoint 自身失败仍升级 unknown dispatch。发布 v10 前冻结提交、把 Worker 缩到 0，并完成、处置或隔离所有非终态 handler v9 operation；禁止 v9/v10 Worker 混跑、relabel durable row 或把 `openai-transport/v7` input 伪 backfill 为 v8。

`OpenAI:Endpoint` 必须通过统一 `openai-endpoint/v2` policy：只允许绝对 HTTPS 或 loopback HTTP；userinfo、query、fragment 一律 fail closed，禁止把 token 放入 URL。`AddCodingAgent` 在进程启动时只解析一次并注册 immutable endpoint descriptor；health、模型目录、kernel factory、provider/client cache、chat client endpoint、`/models` endpoint 与 durable `EndpointFingerprint` material 全部引用同一冻结结果。运行中修改 `OpenAIOptions.Endpoint` 不会重新绑定网络目标或 durable identity；配置切换必须通过新进程启动，并先执行 freeze/drain/migration。policy 规范化 scheme、IDN host、默认端口、末尾 `/`，以及 percent escape 中十六进制字母的大小写；它不解码 `%2F` 等保留字符，也不折叠普通 path 大小写。因此 `/v1/` 与 `/v1` 等价、`%2f` 与 `%2F` 等价，但 encoded slash 与普通 `/` 不等价，`/TenantA` 与 `/tenanta` 也不等价。恢复时任何 endpoint identity drift 都必须在授权和物理 provider dispatch 前触发 integrity/determinism failure。首次部署 v2 或后续修改 endpoint/path identity 前必须冻结提交、drain Worker 到 0、处置全部未终态 LLM operation，并禁止旧新 Worker 混跑。

自定义兼容 endpoint 的 transport diagnostics 只允许 method、安全 URI（scheme/host/非默认 port/path）和失败 HTTP status；禁止记录任何 header value、请求/响应正文、userinfo、query 或 fragment。throwing logger 与诊断路径异常必须 non-interfering。上线仍需验证 Collector、日志后端、代理/WAF 和 provider 自身不会回显或持久化 prompt、源码与凭据。

模型目录缓存缺失/过期时，`OpenAIModelCatalogService` 在每个进程实例内只保留一个物理 refresh；并发 caller 共享同一 operation。物理 request 通过 `Task.Run` 隔离 `HttpMessageHandler.SendAsync` 返回 `Task` 前的同步阻塞；soft cancellation 在 `RequestTimeoutSeconds` 到达时以非阻塞 `CancelAsync` 发出，hard deadline 为同一物理 refresh 创建时开始计算的“request timeout + 固定 1 秒 grace”。因此晚加入的 caller 不会获得一整段新的 deadline。

caller cancellation 只取消该 caller 对共享 operation 的等待，不直接取消物理 refresh。hard deadline 后若物理 request 尚未 settlement，single-flight operation 继续保留，后续 caller 继续共享它而不会无限重发 `/models`；只有物理 task 完成后才清除并允许下一次刷新。配置了非空 `OpenAI:ModelId` 时，目录 `TimeoutException` 可进入 `catalog-unavailable-configured-fallback` 路由；这只是可用性降级，不代表目录 endpoint、TLS、代理、凭据或缓存健康，必须保留单独的 `/models` synthetic 与告警。

### 1.5 生产强制条件

发布前至少满足：

- 应用镜像和 sandbox 镜像均使用真实 `sha256` digest；
- `AgentApi__RequireApiKey=true`，并至少配置一个完整 `AgentApi__Credentials__{index}` scoped credential：`ApiKey`、独立生成且唯一的 `CredentialIdSha256`、稳定的 `TenantIdSha256`、稳定的 `PrincipalIdSha256` 与至少一个受支持 scope 缺一不可；三个 digest 必须是 canonical lowercase SHA-256。所有 Key 必须是 32–4096 UTF-8 bytes 的单一 header value，不能含逗号或控制字符；`AgentApi__ApiKeyHeaderName` 必须是合法 header 名且不能为 `Authorization`。Production 明确拒绝 legacy `AgentApi__ApiKey`、`AgentApi__ApiKeys__*`、半元组、重复 Key/credential ID、非法 digest 与空 scope，并在 `ValidateOnStart` 阶段 fail closed；
- `AgentApi__EnableSynchronousRuns=false`；
- `AgentApi__RequireHumanApproval=true`；
- API `AgentCommandApprovalOperator__Enabled=true`，至少一个完整、唯一且与 Agent API Key 不同的 `{ApiKey, CredentialIdSha256, ActorSha256, Reader|Denier|Approver, ProjectScopeSha256, NotBeforeUtc, ExpiresAtUtc, RevokedAtUtc?}` credential；credential ID/actor/scope 必须是 canonical lowercase digest，基础窗口为 900–86400 秒，有效终点为 `min(ExpiresAtUtc, RevokedAtUtc)`；每个 scope 有贯穿 900 秒 warning horizon 的连续 active Approver coverage，并使用独立 `ConnectionStrings__CodingAgentCommandApprovalOperator`；
- API gateway/Ingress 必须为 operator 路由保留 exact 单一专用 Key Header；重复/逗号合并的专用 Header 会被拒绝，请求只要出现任何 `Authorization` Header 也会 fail closed，不能让通用 Bearer middleware 或 sidecar 把 ambient credential 带入高权限审批面；
- API gateway/Ingress 对 `X-Correlation-ID` 只能转发 exactly one UUID `N`/`D` 值，或先删除再生成单值；禁止把多个 hop 的值以逗号拼接、把用户输入复制到其他日志字段，或依赖入口值作为服务器 request identity。应用只接受非零 UUID，统一为小写 32 位 `N`；缺失、空、非法、超过 36 字符或多值时生成新 UUID，并且不回显/记录原始值；
- global 与 job-submission limiter 在认证中间件之前执行，但合法 scoped credential 按服务端解析的稳定 `TenantIdSha256 + PrincipalIdSha256` owner 生成非明文 principal partition；同 owner 的 current/next Key 即使 Key 与 credential ID 不同也共享 quota，缺失/无效 Key 才按直接 remote endpoint 分区。`POST /api/jobs` 与 `POST /api/jobs/{jobId}/retry` 必须共享同一 `job-submission` policy/principal partition，任何一条入口消耗的 permit 都对另一条可见，随机无效 Key 不得创建新 partition；
- `/health`、`/health/live`、`/health/ready` 显式绕过限流；不得让攻击流量或共享代理 partition 把 kubelet/负载均衡探针打成 `429`；
- `AgentJobs__Provider=SqlServer`，lease heartbeat 小于 lease duration 的一半；`MaxEventsPerJob` 在 100 到 100000，`EventReadBatchSize` 在 1 到 5000；
- `AgentJobs__ShutdownDrainSeconds` 在 1 到 3600 秒内，`AgentJobs__ShutdownFinalizationReserveSeconds` 在 1 到 600 秒内；Worker 不得配置被动 `preStop`，且 `drain + configured finalization reserve < terminationGracePeriodSeconds`；
- `AgentConversations__Provider=SqlServer`，API/Worker 指向同一已迁移数据库；默认 `MaxContentUtf8Bytes/MaxPayloadUtf8Bytes/MaxReadBatchPayloadUtf8Bytes=2,000,000/8,000,000/32,000,000`，不得超过进程硬上限 `8,000,000/32,000,000/64,000,000`；
- `AgentJournal__Provider=SqlServer`，禁止在 Production 使用 `Disabled`；generic Action Journal 的全部 child prepare/transition/event SQL 必须验证 owning `RunAttempt=Running` 与当前 Job lease/fence，终态父运行不可被新 fence 重新打开；
- Worker `DeveloperSessionCleanup__Enabled=true`，custody root 位于持久 `/workspace` 管理目录；
- `SourceMutationLock__IdentityMode=Explicit`，每个任务都有受信控制面分配的稳定 `sourceIdentity`；
- shared `SourceMutationLock__SqlAcquireTimeoutSeconds=30`，且任何环境都只能取 `1..300`，禁止 `-1` 无限 SQL wait；
- shared `SourceMutationLock__SqlCleanupTimeoutSeconds=15`，合法范围 `1..120`；monitor、command gate、release、session disposal 共用这一总 custody window，禁止逐阶段重新分配完整 timeout；
- Worker `SourceMutationLock__RequireGitWorktreeCustody=true`，`SourceMutationLock__GitWorktreeCustodyAcquireTimeoutSeconds` 在 `1..300` 秒；
- API `SourceMutationLock__RequireSignedBindings=true`，所有 API-only binding HMAC Key 均不少于 32 UTF-8 bytes；
- Worker `AgentExecution__Backend=Docker`、canonical lowercase `PullPolicy=never`、只读 sandbox rootfs、非 root 用户；`Never`/`NEVER` 不会被归一化，会在启动期 fail closed；
- Worker 必须显式配置 `AgentExecution__HostExecutablePaths__git=/usr/bin/git`，并保证该文件来自 digest-pinned application image、root-owned 且运行期不可写；Host dispatch 使用验证后的 canonical absolute path，禁止依赖 Worker `PATH`、command cwd 或平台 basename 搜索。startup/readiness、durable fingerprint 与实际 dispatch 共用同一 identity provider；每次 fingerprint/dispatch 前都以 no-follow 句柄双读 SHA-256，核对 path digest、content digest 与 length，identity 漂移立即 fail closed且错误不得泄漏绝对路径；
- 双读 rehash 只能缩小校验窗口，不能单独消除“最后一次校验到 `execve`/`CreateProcess`”之间的 TOCTOU。正式生产剩余边界必须由 digest-pinned application image、只读 root filesystem、非 root Worker、不可写 `/usr/bin` 与受控节点运行时共同承担；若镜像或挂载允许 Worker 修改 Git 二进制，不得视为生产可用；
- Worker `AgentExecution__DockerImage` 必须使用 exact `@sha256:<64-lowercase-hex>` canonical digest；短/长 digest、非 hex、大写算法或 hex、尾随内容与多个 `@` 均拒绝。startup options、`AddCodingAgent`、readiness、environment fingerprint 与 Docker backend 必须使用同一共享校验合同；
- API/Worker application image 与命令执行 sandbox image 是两个独立供应链对象：分别构建、SBOM/漏洞扫描、签名和 digest pin；Deployment/StatefulSet 的 `image` 只选择应用镜像，`AgentExecution__DockerImage` 只选择预拉取的 sandbox 镜像。发布 Gate 必须在签名/部署前对 exact pushed sandbox digest 运行 mandatory lifecycle acceptance；本地 tag、pre-push image 或应用镜像测试不能替代；
- Worker `AgentExecution__DockerInstanceId` 是合法且稳定的 deployment/controller identity：同一 durable journal 的 replicas 相同，共享 daemon 的不同 deployment 不同，禁止 Pod UID/name、进程 ID 或 rollout 随机值；
- Worker `AgentExecution__DockerExpectedDaemonId` 由受信流程预置为目标 daemon 的解码后原始 Engine ID，按 ordinal exact match 比较，禁止 TOFU、trim/lowercase/UUID parse；`DockerProbeTimeoutSeconds` 必须为 1–60；
- Worker Docker 日志策略必须为 exact `AgentExecution__DockerLogDriver=local`；当前正式生产基线固定为 `DockerLogMaxSizeMegabytes=2`、`DockerLogMaxFiles=1`。代码层虽接受 `1..64 MB` 和 `1..2 files`，但偏离 `2/1` 不是当前生产等价配置，而是 replay-contract 迁移，必须先冻结/drain 并审批。该日志仅用于有界运维诊断，不是 durable output receipt；
- `AllowedHosts` 不是 `*`；
- OTel exporter 可用，或通过受审 overlay 明确改变生产策略；
- Production 且 `OpenTelemetry__RequireExporterInProduction=true` 时，shared ConfigMap 必须 exact 使用 `OpenTelemetry__Otlp__Endpoint=https://otel-collector.observability.svc.cluster.local:4317`、`OpenTelemetry__Otlp__AllowInsecureEndpoint=false`、`OpenTelemetry__Otlp__Compression=None`、`OpenTelemetry__Otlp__MetricTemporalityPreference=Cumulative` 与 `OpenTelemetry__Otlp__MetricDefaultHistogramAggregation=ExplicitBucketHistogram`。HTTP endpoint 和 insecure opt-in 在该模式下均 fail closed；`Delta`/`LowMemory`/`Base2ExponentialBucketHistogram` 只允许明确的非生产配置，或生产方显式关闭 required-exporter 策略并记录风险接受。`Gzip` 是应用支持但当前 Kubernetes 正式基线未批准的传输变更，必须经真实 Collector 容量/兼容性压测后迁移。role/workload 不得 override；API/Worker 仅允许 Secret-backed `OpenTelemetry__Otlp__Headers`，其他对象不得设置；标准 OTLP endpoint/headers/protocol/timeout/insecure/certificate/client-certificate/client-key、通用/per-signal compression 和两项标准 metric reader 环境变量不得进入 Kubernetes 清单；
- `OpenTelemetry__Otlp__AllowInsecureEndpoint=true` 只允许 HTTP 明文的显式风险接受，不关闭 HTTPS 证书链或 hostname/SAN 校验。HTTPS 必须配 `false`，HTTP 必须配 `true`；生产 required-exporter 模式没有明文例外。当前基线明确要求 mTLS：API/Worker 分别使用独立 versioned immutable Secret，经 non-root initContainer materialize 到内存卷后，以 `OpenTelemetry__Otlp__TlsCaCertificatePath`、`TlsClientCertificatePath`、`TlsClientKeyPath` 三个应用键交给自有 `OtlpExporterOptions.HttpClientFactory`。CA 由 `CustomRootTrust` 处理，不要求预装到系统 trust store；三个应用路径不会被合成为标准 OTLP certificate/client-certificate/client-key SDK alias，标准变量始终 fail closed。真实上线仍须在目标 Collector 与企业 PKI 上验证 handshake、SAN、证书有效期、吊销、轮换、角色身份、Collector TLS policy 与 backend ingest；
- `OpenTelemetry:Otlp:Compression` 显式映射真实 exporter option。exporter disabled 时 endpoint/header/insecure/non-default compression 残留会 fail closed；通用 compression 环境值冲突或未知时错误不回显值。`OpenTelemetry:Otlp:Headers` 按 SDK 的整段 URI decode 顺序验证并增加 16,384 字符、32 项、name 128/value 4,096 限额，拒绝 `%2C`/`%3D` 结构编码、重复/非法/保留头和控制字符；错误不回显 header value。OpenTelemetry .NET 1.17.0 通过官方 OTLP `IConfiguration` adapter 写入内部 default histogram aggregation；应用先捕获并校验外部标准变量，再把 authoritative 应用值规范化为进程内 SDK alias；禁止在 overlay 中把该 alias 变成第二套运维配置。explicit `View` 优先于 default aggregation，View boundaries 又优先于 `InstrumentAdvice`；当前 admission 5 秒 timeout 桶合同要求生产保持 explicit bucket；
- OTel 必须采集并告警 `coding_agent.llm_provider_request.abandonments`；只允许 `mode=durable|legacy` 与 `reason=hard-deadline|caller-cancelled`，不得附加 model ID、endpoint、Prompt、响应、operation identity 或异常正文；
- OTel 必须采集并告警 `coding_agent.openai_request_body_limit.rejections{detection=content-length|buffered-copy}`；该拒绝发生在网络派发前，只允许固定 `detection` 标签；
- OTel 必须采集并告警 `coding_agent.openai_response_body_limit.rejections{detection=content-length|bounded-copy}`；只允许固定 `detection` 标签；两项指标都不得附加 model、endpoint、operation、Prompt、payload、异常或 request identity；
- API 不具备 Docker、模型或 Git 执行凭据；
- Worker 不对外提供业务 Service。

API 认证中间件会在构造时冻结 `RequireApiKey`、header 名以及每个 scoped credential 的 Key 比较材料、credential ID、tenant/principal owner 与 scope。即使测试宿主或未来 wiring 绕过启动验证，Production `/api` 在认证关闭时也必须返回 `503`，不能进入 Controller；`/health/*` 保持不认证以服务探针。运行期 options mutation 不得改变这一边界，策略切换必须重启。Job、Event、retry、控制与 Conversation 只接受服务端从 credential tuple 解析的 owner/scope：scope 不足返回 canonical `403 application/problem+json`，跨 owner UUID 与真正不存在统一返回 `404`。浏览器和普通调用方只提交原始 Key，不得自述 tenant/principal 作为 authority。

#### Durable Docker command container lifecycle（2026-08-18）

生产 Worker 的 fixed dotnet command 在 durable lease 下使用 `command://{OperationId:N}` 作为 SQL journal external identity。Docker lifecycle contract 为 `command-execution/docker/v5`：稳定 `DockerInstanceId` 的 SHA-256 前 24 位形成 instance token，映射 `codingagent-op-{instanceToken}-{operationId}` container、`codingagent-cache-{instanceToken}-{workspaceHash24}` cache volume 与 `codingagent-result-{instanceToken}-{workspaceHash24}-{operationId}` result volume。container/result volume 必须携带匹配的 managed/instance/contract/workspace/operation/command-sha256/result-volume/capture-contract identity，container 另含 deadline；durable 路径禁止 `--rm`。dispatch 以前创建并验证 result volume，container 以 root capture supervisor 启动真实 workload，将 bounded stdout/stderr 与 `codingagent-command-capture/v1` manifest 以 create-new、atomic rename、directory fsync 写入 `/run/codingagent-result/artifact`。daemon logs 只允许有界运维诊断，永远不能承担 receipt 完整性。任何 overlay、wrapper 或 daemon policy 都不得重写 resource identity、supervisor command、mount/environment/network/isolation/log policy或自动删除退出容器。

`DockerInstanceId` 只标识共享 durable journal 的 Agent deployment/controller，不标识 Docker daemon。相同 deployment 的所有 replicas 必须相同；不同 deployment 如果共享 daemon 必须不同。禁止从 Pod UID、Pod name、容器 ID、进程 ID 或随机启动值派生，否则 takeover 将看不到前任资源并把可恢复 operation 变成 `NotFound`/`ManualRecovery`。更改该值会同时改变 environment fingerprint、container/cache namespace 和 reconciliation scope，必须作为 replay-contract migration 处理。

`AgentOptions.ValidateProductionRanges()` 在服务注册前检查全部数值资源边界与 `WorkspaceRoot`；非法 parallelism、候选数、LLM/Developer budget、Prompt/Patch/index/workspace 上限会使进程 fail startup。仅 `MaxBuildFixIterations`、`MaxPlannerFileEntries` 和三个 `MaxSemantic*` 字段允许用 `0` 显式关闭相应工作；会被运行时抬高的无效小值不再静默生效。并发 envelope 必须同时满足 `MaxParallelism * MaxDeveloperCandidateCount <= 32`、`MaxParallelism * ReviewerFanOut <= 32`，以及 effective prompt holders × effective max prompt characters `<= 64,000,000`。Planner、Developer、PatchJudge、Reviewer 共用进程级 weighted FIFO Prompt memory gate；排队 waiter 的 caller cancellation registration 使用 `UnsafeRegister`，并在成功、取消或异常 completion 后统一 dispose，避免长生命周期 host/request token 按历史排队次数保留 waiter、gate 与调用方 `ExecutionContext`。`MaxConversationPromptCharacters=120000` 与 `MaxPatchJudgeInputCharacters=500000` 是默认预算。该代码级 GC 回归不替代目标 Pod 的长时间并发、GC heap/RSS、OOM/cgroup 与 shutdown cancellation storm 容量验收。`Agent:CommandTimeoutSeconds=1..3600`，`Agent:MaxCommandOutputLength=1..150000`，后者是 stdout/stderr 每流 retained cap，150000 为最坏 JSON escaping 后仍保持 command receipt 小于 2000000 characters 的安全边界。命令参数不可配置硬上限为 `256` 个、单项 `4,096` characters、合计 `16,384` characters、格式化文本 `33,535` characters；display、process launch、backend、durable identity/receipt 和恢复验证都在分配/派发前 fail closed。

command environment fingerprint envelope schema 保持 `2`，Host descriptor 为 `command-execution-environment/host/v5`，Docker descriptor 为 `command-execution-environment/docker/v11`。Docker v11 在稳定 `DockerInstanceId`、exact `DockerExpectedDaemonId` SHA-256、`EffectiveTimeoutTicks`、`MaxOutputCharactersPerStream`、exact Docker log policy、capture schema `codingagent-command-capture/v1` 与 artifact directory `/run/codingagent-result/artifact` 之外，还绑定 Docker client profile mode、Docker executable logical name、canonical path SHA-256、content SHA-256 与 byte length，endpoint、CA/client-cert/client-key 路径和固定 CLI config directory 的 SHA-256，以及 `tlsverify=true`、`ClearInheritedEnvironment=true`。Production Worker 必须使用 `explicit-mtls`、绝对 Docker executable、显式 `tcp://` endpoint、三条证书路径和镜像内只读空 config directory；每次 Docker CLI 调用使用显式全局参数并清空进程环境，不能继承 Docker context/config/endpoint/proxy fallback。Docker executable、endpoint、certificate/config raw path 均不持久化；Docker executable identity 验证 logical name、canonical path SHA-256、content SHA-256 与 byte length，但不证明 publisher/signature/supply-chain provenance；endpoint/certificate/config path digest 只绑定配置值或路径，不证明证书内容、client certificate SAN、CA provenance 或远端 daemon certificate provenance，也不对私钥内容做摘要。`DockerExpectedDaemonId` 是 Engine daemon ID pin，不是 mTLS peer identity。Docker v7 仅保留为 schema-4/target-v2 terminal historical/read-only evidence；Docker v8 仅保留为 schema-5/target-v3 terminal historical/read-only evidence。Host v5 在 runtime、受审 environment、working-directory identity 与相同 command settlement policy 上绑定 `ClearInheritedEnvironment`；`git-hardened/v1` 必须把 exact reviewed dictionary 作为完整子进程环境。Host v3/v4 仅保留 terminal historical/read-only，active v3/v4 replay fail closed。container/result-volume lifecycle/reconciliation contract 独立为 `command-execution/docker/v5`。`AgentExecutionOptions` 是启动期 snapshot；backend、Docker client profile、application/sandbox image、instance、daemon pin、network、resource limits、log/capture policy 的任何修改都要求重启并按 replay-contract 迁移。

每个新 `process/command` operation 必须在 prepare 时把 `DurableCommandExecutionContract` schema `8` 写入 SQL：action-specific environment schema/digest、actual backend、environment descriptor、backend/lifecycle/capture/routing/tool contract ID、deployment-level target schema/descriptor/digest，以及 exact tool artifact schema/digest 都与 semantic `InputHash` 分离。tool contract ID只描述协议，`AgentWriterArtifactIdentity(schemaVersion: 1, sha256: ...)` 才描述实际实现 bytes。schema `1` 是无 target/无 artifact 的 base envelope；schema `2` 使用 target schema `1`/`command-target-environment/v1` 但仍无 artifact；schema `3` 使用 target v1 并增加 artifact；schema `4` 使用 target schema `2`/`command-target-environment/v2` 与 artifact；schema `5` 使用 target schema `3`/`command-target-environment/v3`、Docker v8 descriptor 与 artifact；schema `1`–`5` 都只保留 terminal historical/read-only，active legacy command 不得接管。current schema `8` 必须使用 target schema `6`/`command-target-environment/v6` 与 artifact。target v6 的 Host backend继续按序绑定宿主 `dotnet`、`git`；Docker backend绑定实际宿主 `git`、Docker v11 descriptor，以及 Docker client profile mode、Docker executable logical name/path/content/length identity 与 endpoint/CA/client-cert/client-key/config-directory digest 与 TLS/clear-environment flag tuple。每个 Host executable 只保存 logical name、canonical path SHA-256、content SHA-256 与 length；Docker client endpoint/path也只保存 digest，raw absolute path和endpoint禁止持久化或输出，私钥内容不得摘要。tool contract必须与 frozen action handler ordinal exact 相等，tool artifact 必须与目标 deployment root 重算的 target writer artifact exact 相等。resume、dispatch 与 reconciliation 对 persisted schema-6 envelope exact compare，不能从当前配置重建历史合同。15 个 nullable SQL 字段只允许 legacy command 全 `NULL`、terminal schema-1/2/3/4/5 完整历史 envelope，或 current schema-6 完整 target-v6+artifact envelope；partial、非 command envelope、invalid digest/tuple 都由 trusted CHECK 与 runtime fail closed，migration 不设 default，也不从当前配置/manifest/evidence/path/version backfill。production reviewed manifest 只允许 exact Docker v11/v5/capture-v1/routing-v1/tool-v3 tuple，并固定 `toolArtifactSchemaVersion=1`、`toolArtifactBinding=target-writer-artifact/v1`。Replay 通过 raw-byte SHA-256 pinned、独立签名的 schema-2 target-environment attestation绑定 exact image digest、reviewed manifest、target writer artifact 与 canonical target-v6 descriptor，并在 aggregate SQL 中 exact 比较 persisted target digest和 tool artifact；action-specific/target digest不投影或分组，tool artifact digest仅用于内部 aggregate identity grouping，任何 digest都不进入 report/issue/remediation。Worker deployment-route admission 还会重算本地 target；宿主 `git`（Host route还包括 `dotnet`）的解析失败或 path/content/length 漂移，以及 Docker client-profile digest/flag 漂移，都在 Job claim 前 fail closed。attestation 使用 detached ECDSA P-256/SHA-256 IEEE-P1363 signature、digest-pinned canonical P-256 SPKI trust bundle、key/attestation revocation、validity 和 sequence floors；schema `1`/unsigned fallback 拒绝。该专用 binding 不信任环境变量、raw path、assembly version、image tag 或 protocol string，也不宣称 Sigstore/SLSA/in-toto/TUF 兼容；它同样不证明 client certificate SAN、CA/remote daemon certificate provenance或 Docker executable publisher/signature/supply-chain provenance。deployment-level exact route 已由 signed attestation raw bytes digest 的 Job freeze/Worker claim 闭合；但它仍不是具体 Kubernetes workload/Pod/container instance lifecycle 或 runtime capture attestation，也不能把 Pod name/UID 当作 route。

Worker 在 dispatch 返回异常或接管既有 Dispatched operation 时，先使用 instance + operation filters 的 `docker ps --all`、container/image/volume `inspect` 核对 exact container ID/name/image、supervisor command、required labels、workspace bind、cache/result mounts、`/tmp` tmpfs、read-only rootfs、capabilities/security options/namespaces、devices/ports/restart/resource/log policy、immutable image environment + Agent 明确覆盖，以及唯一 expected network attachment。额外 mount、额外/危险 environment（例如 `DOTNET_STARTUP_HOOKS`、`CORECLR_*`、`COR_*`、`COMPLUS_*`、`LD_PRELOAD`、`DYLD_*`）或额外 network attachment 均是 identity conflict。Running 只做有界轮询，不重发；Exited/dead 只读取同 operation result volume 中的 manifest/stdout/stderr，验证 schema、OperationId、command SHA-256、时间边界、retained/total/truncated 元数据、UTF-8/content hash 与 container exit code后返回 `Completed`。逻辑 exit code 非零是已验证的 `Failed` command result，不是 transport failure。artifact 缺失、篡改、读取失败、exit mismatch 或 runtime error保持 fail closed；NotFound 不能证明命令未执行，禁止自动 redispatch。

只有 receipt 已 Verified 才允许 exact-match best-effort remove，并在删除后再次确认 NotFound。Verified cleanup 同时使用 20 秒 token、`Task.Run` 隔离同步阻塞和外层 20 秒 deadline；callback 忽略 token、永不完成或在返回 `Task` 前阻塞都不能卡住 receipt replay。cleanup failure/timeout 不得回退到 dispatch，也不得隐藏已验证 receipt；workspace sandbox cleanup 仍是孤儿容器的运维兜底。OTLP 必须采集 `coding_agent.command_reconciliation.attempts`、`coding_agent.command_reconciliation.duration` 和 `coding_agent.command_external_cleanup.attempts`；reconciliation outcome 仅允许 `completed|running|not_found|unsupported|identity_conflict|unavailable|invalid`，external cleanup outcome 仅允许 `completed|failure|timeout`，不得包含 OperationId、container ID、workspace、命令、路径或错误文本。 这三个 instrument 及告警/缺失遥测语义由 `deploy/observability/durable-command-lifecycle-alert-policy.json` 固定；runtime instrument 必须保持 private，并且只能通过 failure-isolated wrapper 发布。

result-volume artifact 是 lifecycle v5 的 authoritative command receipt 边界；Docker daemon logs 无论是否完整、是否轮换，永远不是 authoritative receipt。capture supervisor 若发生 child start/read/settlement/output-limit/capture failure，manifest 必须记录受限 failure code、container 使用保留 exit code，reconciliation 返回 `Status=Unavailable`、`Result=null`、`ErrorCode=capture-supervisor-{failureCode}`，并进入人工恢复，绝不能伪装为 workload 的普通非零退出。Verified receipt 写入 journal 后才能精确删除 container 与 result volume；operation cleanup 必须核对 volume identity，workspace cleanup 必须枚举、逐个验证并删除同 instance/workspace 的 orphan result volumes，不能按全局名称前缀批量删除。该代码合同已实现，但尚未在本环境完成真实 daemon + mTLS + 多 Worker + 共享 mount、client crash/disconnect、daemon restart/image prune、权限与 orphan cleanup、rootless/SELinux/AppArmor 等验收；Host backend 和通用 shell/Git/container lifecycle 仍不在此恢复合同内。

#### Command subprocess settlement boundary（2026-08-19）

`ProcessRunner` 现在把宿主 CLI 的 timeout/cancellation/backend failure 分成三个有界结算阶段：先对 entire process tree 发出 kill，并在独立 5 秒 deadline 内等待主进程退出；再给重定向 stdout/stderr 最多 5 秒完成 EOF/drain；最后仅在退出已确认时执行可选 backend cleanup。cleanup 同时收到 20 秒 token，并被外层 20 秒 `WaitAsync` 强制约束；即使 callback 忽略 token、永不完成或在返回 `Task` 前同步阻塞，Worker 调用方也会在 deadline 后继续收敛。正常退出后的 stdout/stderr 也走同一有界 drain，不能因后代持有 pipe handle 永久挂住 Worker。除 retained cap 外，每流实际读取还有 `MaxCommandOutputLength * 8` characters 的硬上限；超过即记录 `output-read-limit-exceeded`、终止进程树并 fail closed，避免无限读取并丢弃到 EOF。

终止无法确认时返回 `Failed` 和稳定、无 payload 的诊断，并跳过 cleanup，避免 cleanup 与仍存活的 CLI 竞态；输出 drain timeout/failure 同样 fail closed。cleanup failure/timeout 不覆盖原始 timeout/cancel，但追加固定诊断，残留资源必须由 durable reconciliation、带标签的容器生命周期或外部 reaper 处理。非 durable Docker ephemeral cleanup 现在会检查 Fresh admission 与 `docker rm --force` maintenance result；admission 拒绝、非零退出、超时或取消必须由 callback 传播，不能误记为 `cleanup-completed`。`coding_agent.command_process_settlement.attempts{outcome=terminated|termination-unconfirmed|output-read-limit-exceeded|output-drain-timeout|output-drain-failed|cleanup-completed|cleanup-failed|cleanup-timeout}` 禁止附加 PID、container ID、workspace、路径、命令、参数或异常文本。该 instrument 私有且只能经固定 allowlist 的非抛出 wrapper 发布；同步 telemetry observer 失败不会跳过 cleanup、改变固定 `CommandResult` 或阻止同一流程的后续 settlement observation。生产 adapter 必须实现 `deploy/observability/command-process-settlement-alert-policy.json`，保持 60 秒 cumulative export、180 秒 silence=`not-healthy` 及 reviewed severity/window。

该边界只确认本机启动的 CLI 主进程及其输出读取已结算；`Kill(entireProcessTree)` 和 EOF 不能证明 remote Docker daemon 上的 container 已停止。durable Docker command 仍不把 ProcessRunner cleanup callback 当作权威回收：CLI transport 模糊结果必须回到 `command://{OperationId}`、container labels 与 SQL receipt reconciliation。Host backend 仍无可持久化的 external identity/receipt，Production Worker 因此继续强制 Docker；不得把该修复写成 Host exactly-once 或完整外部副作用恢复。

#### Semantic Kernel provider request settlement boundary（2026-08-19）

`SemanticKernelJsonClient` 对实际 provider request 使用两层期限。每次调用创建独立的 provider cancellation source；`OpenAI:RequestTimeoutSeconds` 到达时通过非阻塞 `CancelAsync` 发出 **soft cancellation**，调用方则以独立 deadline race 最多等待“provider request timeout + 固定 1 秒 cancellation grace”。provider token 不再直接 linked 到 caller token，因此 provider 注册的阻塞或抛异常取消回调不会在 caller 的 `Cancel()` 线程上同步执行。传入该边界的 callback 由 `Task.Run` 启动，并在排队前捕获 token；callback 即使在返回 `Task` 前同步阻塞，也不会把 Worker 调用线程永久卡死。durable 模式在授权后把 pinned provider context 获取与 chat completion 放入同一边界；legacy 模式对 chat completion 使用同一边界。soft cancellation 只是一项合作式请求，不能假定 SDK、HTTP handler 或远端 endpoint 一定会停止。

如果 hard deadline 或 caller cancellation 到达时后台 request task 仍未结算，调用方会停止等待，但不会立即释放 `_llmConcurrency`：semaphore lease 转移给后台 continuation，只有物理 task 最终完成时才释放。永不完成的 callback 会永久占用一个 slot；最多占满 `Agent:MaxConcurrentLlmCalls`，此后新 LLM 调用等待 slot 或由其 caller cancellation 收敛，从而 fail closed，避免在单个 Worker 内无限堆叠未知、可能计费的请求。容量规划不得通过盲目调大 `MaxConcurrentLlmCalls` 掩盖 abandonment；必须按 provider 配额、单请求内存/连接成本和故障域设置上限。

默认与自定义 endpoint 的 chat POST 都显式使用 `RetryPolicy=0`；`HttpClient.Timeout` 和 `ClientPipelineOptions.NetworkTimeout` 都为 infinite，实际逻辑期限由本节的 provider soft timeout 与 outer hard deadline 负责。SDK retry 层不得把 500、429 或 transport ambiguity 隐藏重发。durable dispatch 已授权后，hard timeout、caller cancellation、provider transport 模糊结果或其他无法证明未派发的异常都按 unknown dispatch 处理：先记录 `Indeterminate` 并把 operation 隔离到 `ManualRecovery`，随后抛出 unknown-dispatch 错误；自动 resend 被禁止。legacy 也不再把“provider task 已结算”误当作“远端一定未执行”：在完整响应被观察前发生的 cooperative soft timeout、caller-independent cancellation、429/5xx、transport、SDK 或 generic provider exception 都以固定错误 fail closed，禁止自动 retry。只有完整 provider response 已观察后的本地 JSON/schema 校验失败，才允许按 durable 规则重新授权受控尝试；provider 明确拒绝 structured output 只记录为显式应用层兼容决策，本身不触发 durable 重新授权。该 chat POST 合同不改变独立的 `/models` GET 边界。

OTel 必须同时采集以下固定低基数指标：

- `coding_agent.llm_provider_slots.in_use{mode=durable|legacy}`：`ObservableGauge<long>`，表示当前已取得的 LLM concurrency slot，包括正常执行和 retained abandonment；
- `coding_agent.llm_provider_slots.abandoned_retained{mode=durable|legacy,reason=hard-deadline|caller-cancelled}`：`ObservableGauge<long>`，表示调用方已离开但物理 request 尚未结算、lease 仍由 settlement continuation 持有的当前 slot；
- `coding_agent.llm_provider_request.abandonments{mode=durable|legacy,reason=hard-deadline|caller-cancelled}`：`Counter<long>`，只在调用方离开时后台请求仍未结算才增长。
- `coding_agent.openai_request_body_limit.rejections{detection=content-length|buffered-copy}`：`Counter<long>`，只在物理 transport 前的声明长度拒绝或有界复制拒绝时增长；每个被拒绝请求只记录一次；
- `coding_agent.openai_response_body_limit.rejections{detection=content-length|bounded-copy}`：`Counter<long>`，只在 SDK 缓冲前的声明长度拒绝或 bounded-copy 拒绝时增长；同一包装正文最多记录一次。

禁止加入 model ID、endpoint、Prompt、请求/响应、operation ID、request identity 或异常文本；request body-limit counter 的 `detection` 只允许 `content-length|buffered-copy`，response body-limit counter 只允许 `content-length|bounded-copy`。两项 `ObservableGauge<long>` 从进程内固定标签组合的原子状态生成完整 current snapshot；一次 listener/exporter collection 失败不会因漏掉历史 `+1/-1` 而永久污染下一次成功采集。它们仍是每个进程实例的 current value，进程/Pod 重启后从 0 重新开始；聚合视图必须保留资源属性 `service.instance.id`，重启归零不能证明远端请求已取消或未计费。Kubernetes 通过 downward API 把 Pod UID 作为 `OpenTelemetry:ServiceInstanceId` prefix，应用在每次进程启动时追加 32 字符 UUID；prefix 最多 222 字符，最终 `service.instance.id` 最多 255 字符，同一 Pod 内 restart 不复用旧实例标识。不要把该资源属性再复制成 measurement tag。对 `abandoned_retained > 0` 持续、`in_use` 接近/达到 `Agent:MaxConcurrentLlmCalls`、abandonment counter 持续增长，以及任一 body-limit counter 增长建立告警。部署验收必须覆盖忽略 token 的异步请求和返回 `Task` 前同步阻塞的 callback，并验证 slot 在后台 settlement 前不会复用；不得通过盲目提高 `MaxConcurrentLlmCalls` 隐藏故障。

`Task.Run + hard deadline` 只能阻止调用方永久等待并限制并发泄漏，不能强制终止恶意 callback、线程阻塞或已经离开进程的远端请求，也不能证明 provider 未完成或未计费。全部 slot 被未结算请求占用时，应先从流量中摘除 Worker、保全日志/trace/journal 与 provider 侧 request/billing 证据，再按运维手册受控重启 Pod；Pod 重启只恢复本地容量，不得把 durable operation 改回可 resend 状态。

#### Deployment-route target 运行期领取门禁（2026-08-22）

Worker startup 会先验证 signed target-environment attestation 与本地 target exact 一致，但 startup success 不是永久授权。所有 Worker 都注册 `deployment-route` readiness 和 claim admission；每个 5 秒 monotonic single-flight 窗口重新计算本地 target，schema/descriptor ordinal exact、SHA-256 fixed-time exact。Host route 的 `dotnet`/`git` 或 Docker hybrid route 的宿主 `git` 发生 path/content/length 漂移，或 provider 无法重算时，readiness 变为 unhealthy，SQL run/decision claim 在领取前停止；liveness 保持 healthy，已领取 lease与 in-flight execution不被自动取消。

Worker 的 composite admission 固定先执行 deployment-route gate，再执行可选 Docker daemon gate；route mismatch/unavailable 时不会调用后续 daemon probe。development unsigned route只产生 `deployment-route-target-not-required`；production signed route仅允许 `deployment-route-target-verified`。稳定 denial reason 只允许 `deployment-route-target-mismatch|deployment-route-target-unavailable`，日志只记录状态枚举，不记录 raw path、digest、key、attestation ID或异常 payload。指标只含固定 `outcome=verified|not-required|mismatch|unavailable`：

- `coding_agent.worker.deployment_route_admission.checks`；
- `coding_agent.worker.deployment_route_admission.duration`（ms）；
- `coding_agent.worker.runtime_admission.denied{worker.kind,reason}`；
- `coding_agent.worker.runtime_admission.retry_delay{worker.kind,reason}`（ms）；
- `coding_agent.worker.runtime_admission.refresh_delay{gate=deployment-route|docker-daemon}`（ms）。

5 秒 cache freshness 是最大检测窗口而不是原子保证；dispatch仍逐次验证 executable identity。deployment-route 与 Docker Worker claim/readiness gate 都使用 process-wide physical task single-flight：caller token 只取消该 caller 的 `WaitAsync`，不会取消、丢弃或重启共享 target verification/daemon probe；可能同步阻塞的 provider/probe 启动段通过 `Task.Run` 隔离。`AgentJobs:WorkerAdmissionRefreshJitterRatio` 对每次 authoritative cache publication 独立采样且只缩短 refresh delay；Production 精确锁定为 0.2，因此 route/daemon cache 在 4–5 秒后过期，绝不会把既有 5 秒漂移检测上界延长。deployment-route readiness 原本已复用 gate；Docker readiness 现在也复用 claim gate 的同一 single-flight decision/cache，不再每个 readiness 周期绕过 cache 直接启动额外 daemon probe。claim loop 将 gate 的 `RetryAfter` 作为不可提前的最短等待，并按 `AgentJobs:WorkerAdmissionRetryJitterRatio` 增加均匀正向 jitter；Production 默认 0.2，当前 5 秒 denial 实际等待 5–6 秒，使 run/decision loop 与不同 Pod 的恢复探测及随后 SQL claim 分散，但 denial 期间仍严格 fail closed。Kubernetes production contract 将两个 jitter ratio 都锁定为共享 ConfigMap 的精确值 0.2，并拒绝 role ConfigMap 或 workload environment override。target/daemon gate 会先发布 authoritative decision/cache，再 best-effort 发出 metrics 与 transition log；in-process `MeterListener`/`ILogger` 抛错不得反转 allow/deny、终止 run/decision claim loop或跳过 durable claim failure backoff，observer错误可记录时只记录异常类型。该隔离不把 collector/exporter 可用性当成 route 身份，也不免除 Production 的 OTLP exporter 要求。目标集群验收必须在 startup后替换/漂移可执行文件或 target配置，证明 4–5 秒 cache freshness 到期后的下一次 gate 调用使 ready/claim fail closed、route拒绝时 Docker probe invocation为0、readiness 与 claim 并发只产生一次 fresh verification、恢复 exact bytes后自动重新允许 claim；还应注入 observer exception，证明 authoritative readiness/claim状态不变并继续退避恢复。不能只用本地 fake provider或 hostile-listener单测代替只读镜像、真实节点文件系统和真实collector验收。

#### Docker daemon identity 与领取门禁（2026-08-19）

`DockerExpectedDaemonId` 与 `DockerInstanceId` 不得互换：前者 pin daemon data-root，后者划分 Agent controller ownership namespace。Moby 当前把 Engine ID 保存在 daemon data-root 的 `engine-id` 文件中；新值通常为 UUID，但旧文件按原始字符串读取，因此实现故意只限制非空、最多 256 字符和无控制字符，不规定 UUID、大小写、冒号或空格 grammar。部署系统应从已经通过 mTLS 认证的目标 endpoint 读取并人工/审批绑定解码后的原始值；不要把 `{{json .ID}}` 输出的 JSON 引号写进配置，也不要在首次运行时自动信任 actual ID。

Worker probe 使用与执行 backend 相同的 `DockerExecutable` 和进程环境。2026-09-18起，同一次 argv 形式的 `docker info --format` 投影严格六属性JSON对象：`ID`、`MemoryLimit`、`SwapLimit`、`CpuCfsPeriod`、`CpuCfsQuota`、`PidsLimit`；Go模板中的CPU字段为 `.CPUCfsPeriod` / `.CPUCfsQuota`。只有退出成功、stderr为空、stdout不超过4096字符、ID合法且exact match，并且五个资源能力均为JSON布尔true才为verified。缺项、重复、额外字段、错误类型或旧ID-only响应为invalid；任一能力false为 `docker-daemon-resource-limits-unsupported`，readiness为unhealthy，claim/operation拒绝。ID、stderr、endpoint和TLS路径不会进入health response；unexpected exception日志也只记录异常类型。

资源能力报告是必要准入条件，不能替代真实cgroup委派与CPU/内存/swap/PID硬限额压力验收；能力全部true不代表资源隔离已验收。rootless候选部署须核验cgroup v2/systemd及控制器实际生效，不可降级禁用门禁或回退Host/rootful。有限修复证据与本机部署边界见 `F:/kakou/docs/DELIVERY_PLAN.md` 第2.3节。

该 probe 有三条控制路径：

1. readiness 的 `docker-daemon` check：verified 为 healthy；未 pin 仅在非 Production degraded；mismatch/timeout/unavailable/invalid 全部 unhealthy；
2. singleton Worker claim admission gate：在 SQL `TryClaimNextAsync` 和 `TryClaimNextDecisionAsync` 之前检查；失败时不发出新 claim，5 秒后重试。并发 worker loop 共享 5 秒 monotonic single-flight cache，避免每个 poll 都启动 Docker CLI；
3. `IDockerRuntimeOperationAdmissionGate`：在 backend 真正发出 Docker CLI 前再次检查。`docker run`、timeout reconciliation remove、Verified external cleanup、ephemeral cleanup 以及 workspace container/volume remove 使用 `Fresh`；只读 `ps/inspect/logs/volume ls` 使用最多 1 秒的 monotonic cache。并发调用共享 process-wide physical task single-flight；caller cancellation 只结束自身等待，物理 probe 使用独立生命周期并继续向存活 waiter/cache 发布结果，leader 取消不会触发第二次 probe。同步 `ProbeAsync` 启动段通过 `Task.Run` 隔离，物理 Docker operation 仍由 `DockerProbeTimeoutSeconds` 收口。同一时刻开始的 Fresh 检查可以共享在请求开始后完成的 probe，顺序 Fresh 调用必须重新 probe。

operation gate 的 mismatch/timeout/unavailable/malformed/config-invalid 全部 fail closed：dispatch 返回通用 Rejected，maintenance 不调用 Docker runner；拒绝计数为 `coding_agent.docker.runtime_operation_admission.denied{operation,reason}`，`operation` 只允许 `command-dispatch|reconciliation|reconciliation-cleanup|external-cleanup|ephemeral-cleanup|workspace-cleanup|unknown`。日志、metric 和返回文本不得包含 expected/actual Engine ID、endpoint、stderr 或 TLS 路径。API-only 与 Host backend 使用无 probe 的 allow-all 实现，Docker Worker 才注册真实 probe/gate。

这些门禁不会把 mismatch 接入 liveness，不会撤销已经领取的 lease，也不会自动取消已经运行的 container。readiness 只影响入站流量；claim gate 停止主动 SQL polling；operation gate 进一步缩小 claim/probe 到实际 CLI dispatch 的窗口。上述 single-flight 只在单个进程内合并 physical work，不是跨 Pod distributed single-flight；真实 cancellation storm、Docker CLI/process 数量、remote daemon、network partition 与多 Worker/Pod 必须在目标环境验收。它仍不是 Docker API 原子事务：daemon 可能在 probe 完成后、`docker run` 的 create/start/attach 多请求之间或 in-flight execution 中漂移，Engine ID 文件也可以随 data-root 被复制。因此它不能替代 mTLS、SQL fencing、operation journal 或真实故障注入。若要更换 daemon/expected ID，先暂停提交并 drain Worker 到 0；确认无 active execution 和未处置的 Docker evidence 后，再更新受信配置并做 match/mismatch/endpoint drift 演练。

#### 真实 Docker daemon CI 验收门禁（2026-08-19）

`.github/workflows/production-ci.yml` 与 `.github/workflows/release-image.yml` 的 Docker gate 必须在真实 Docker CLI/daemon、校验后的 daemon ID、绝对 workspace 与 exact pushed digest sandbox image 下运行 mandatory `DockerDurableCommandLifecycleTests`，验证 lifecycle v5 dispatch/Running/conflict/NotFound、strict container/mount/environment/network identity、verified zero/non-zero artifact、tamper/capture-supervisor fail-closed、container/cache/result-volume cleanup 和 foreign-instance isolation；mandatory 模式缺任一前置条件必须失败，禁止 skip。release 先分别以 untagged push-by-digest 形式发布 application 与 sandbox candidate，扫描两个 exact registry digest，再对实际 pushed sandbox digest 跑 mandatory Gate；Gate 成功后才可生成并验证 provenance/SBOM attestation、执行 Cosign 签名，全部验证成功后才可提升正式 tag。部署仍引用 digest。本地 socket、fake runner、静态 workflow 测试或 pre-push image 不能证明该 Gate 已通过。

门禁保存 `docker-version.txt`、test image inspect JSON 和 `docker-durable-lifecycle.trx`；普通 CI evidence 保留 14 天，release quality evidence 保留 30 天。测试变量为：

```text
CODING_AGENT_REQUIRE_DOCKER_TESTS=true
CODING_AGENT_DOCKER_TEST_IMAGE=<repository:tag@sha256:digest>
CODING_AGENT_DOCKER_TEST_WORKSPACE=<absolute disposable host path>
CODING_AGENT_DOCKER_TEST_INSTANCE_ID=<stable lower-case CI controller identity>
CODING_AGENT_DOCKER_TEST_DAEMON_ID=<decoded exact Engine ID>
CODING_AGENT_DOCKER_TEST_EXECUTABLE=docker   # 可选
```

quality gate 先以 `docker info --format {{json .ID}}` 取得 CI ephemeral daemon identity，做 JSON/长度/控制字符校验后只写入后续 step 的 `GITHUB_ENV`，不打印 ID，也不把它写进上传 evidence。真实 lifecycle backend 配置同一 expected ID，因此 mandatory tests 同时覆盖 operation-time daemon pin；缺少该变量时 mandatory 模式 fail closed。这是 CI acceptance 配置，不是 Production TOFU，生产 expected ID 仍必须由独立受信流程预置。

GitHub-hosted runner 的这一层只证明“单 runner + 本地 Docker socket + digest image”的 backend lifecycle，**不证明**生产 remote daemon、mTLS client identity、NetworkPolicy、RWX 多 Worker 同路径、daemon restart、日志轮换/截断或节点接管。它是进入集群故障注入前的强制第一层 Gate，不能替代上面的生产验收矩阵。

#### 审批 Git ActionOperation 与跨系统恢复（2026-08-19）

Production `CherryPick` 审批必须启用 SQL Action Journal，并使用稳定 source identity、candidate/base commit evidence、handler/schema/verification contract 派生 OperationId。Worker 必须在 Git dispatch 前持有当前 decision lease/fencing token；process exit 或 Job phase 不能单独证明集成完成。canonical receipt 至少绑定 integration HEAD、parent/tree、规范化 message 与 identity hash，并按 `Prepared -> Dispatched -> Observed -> Verified` 追加事件。

Git mutation 与 SQL write 之间没有分布式事务。若 Git 已完成、ActionOperation 已 Verified，但 `RepositoryIntegrated` Job checkpoint 写失败，接管 Worker 必须先从 Verified receipt 对账，重新验证当前仓库，再补 Job checkpoint；禁止自动再次 cherry-pick。若 post-verification reset/force update/人工改写使当前证据失效，状态机只允许 `Verified -> ManualRecovery`，保留原 output/verification hash 和 append-only events，且禁止回到 `Dispatched`。

上线前必须在真实 SQL Server、真实 Git 仓库、共享 RWX 路径和至少两个 Worker 上注入：dispatch 前后 kill、Git 成功后 observation/verification/checkpoint 写失败、lease loss/stale fence、外部 reset、parent/tree/message/identity drift、receipt mismatch、重复 takeover 以及 ManualRecovery 后 redispatch 尝试。mandatory SQL job 中新增状态机测试必须零 skip；本地 fake repository 或 skipped SQL test 不构成验收。


#### SourceIntegration 终态证据失效（2026-08-19）

源码 patch/validation/commit 的独立 `SourceIntegrationJournal` 采用 fenced 状态机。带目标 ref 的发布路径必须按 `Validated -> CommitObjectCreating -> RefUpdatePending -> Committed` 执行：先创建并持久化 candidate commit SHA，再以 frozen base commit 对目标 ref 做 compare-and-swap，崩溃接管先验证 candidate/ref/tree evidence。

`Committed`、`Completed` 与 `RolledBack` 是历史 receipt，不是外部仓库永不变化的保证。终态重放发现 post-tree、target ref/HEAD 或 rollback pre-tree 漂移时，Worker 必须在同一有效 execution lease 下持久化 `ManualRecovery`，使用固定 reason code，并保留原 `CommitSha`、`ValidationHash`、`PatchAppliedTreeHash`、`CompletionTreeHash`、`RollbackTreeHash`。SQL constraint 允许且只允许这些终态单向升级，不允许从 `ManualRecovery` 重新进入执行状态；cancellation 和 lease/fencing failure 不得伪装成证据漂移。

生产 Gate 必须在真实 SQL + Git + RWX + 至少两个 Worker 上覆盖：candidate 创建后 kill、CAS 前后 kill、Committed 后 ref reset、Completed 后 tree mutation、RolledBack 后 pre-tree mutation、takeover、stale fence、重复 quarantine，以及 ManualRecovery 后 patch/commit/CAS 调用数保持不变。当前本机真实 SQL 用例 skip，不能作为该 Gate 已通过的证据。

#### Detached HEAD durable publication admission（2026-08-19）

Production durable auto-commit 只允许 workspace checkpoint 冻结的 canonical `refs/heads/*` target。detached HEAD 以空 `SourceBranch` 表示，并必须在正式 source patch、journal create/transition、commit-object creation 和 reference CAS 之前拒绝。`AgentOrchestrator`、`SourceIntegrationCoordinator` 与 `GitTool` 分别承担 checkpoint、definition 与 shell-dispatch 三层防护；不得在配置或自定义实现中重新允许 `HEAD`。

原因是 Git 不能为本项目提供一个受支持的 porcelain 原子条件，同时保证 HEAD 仍是 direct ref 且 OID 等于 expected value。checkpoint 后的外部 checkout 可能改变 symbolic/direct 模式；对 `HEAD` 做 best-effort `update-ref` 可能移动当前 branch，或在 `--no-deref` 下改写 HEAD 模式。生产策略因此是 fail closed，而不是自动 checkout/建 branch。

发生 admission failure 时，运维必须 checkout 经批准的显式 branch、重新建立 checkpoint，并创建新的 run attempt/source generation。旧 attempt 不得通过 SQL/marker/definition 编辑改绑 target。上线 Gate 还必须在真实 SQL + Git + RWX + 至少两个 Worker 下验证 checkpoint 后外部 checkout/ref mutation、CAS 前后 kill、takeover 与 stale fence；本地单进程 Git 测试不能替代该 Gate。

#### Source worktree active-branch invariant（2026-08-19）

Production durable auto-commit 的 source worktree 在非终态期间必须持续 attached 到 frozen target branch，不能只验证 target ref OID。两个 branch 可指向相同 base OID；checkpoint 后外部 checkout 到另一个 branch 会让 OID 检查通过，却把 patch/validation 与 candidate publication 分配到不同 branch 语义。

`SourceIntegrationCoordinator` 必须在 patch 首次执行与 takeover、apply/rollback dispatch 前后、validation、commit-object creation、reference reconciliation/CAS 前以及 CAS 后 `Committed` checkpoint 前读取 current symbolic ref，并要求 ordinal exact 等于 `TargetReferenceName`。detached、其他 branch 或 observation failure 均使用 `target-worktree-reference-drift` 持久化 `ManualRecovery`；不得自动 checkout、继续 rollback 或把 target 改绑当前 branch。CAS 后才检测到漂移时，target 可能已经发布 candidate，运维必须按已发生副作用对账。

该机制是应用层 fail-closed barrier，不是 Git/filesystem transaction。部署必须通过 source identity + distributed mutation lease 保证单写，并从挂载、凭据、RBAC 和作业编排层禁止未受控的 IDE、sidecar、同步器、hook 与其他 Worker 对生产 source 做 checkout/reset/ref mutation。上线 Gate 必须在真实 SQL + Git + RWX + 至少两个 Worker 下覆盖同 OID branch switch、partial apply/rollback、每个活动态 takeover、CAS 前后 kill 和 post-CAS pre-checkpoint drift。

#### Git-native source worktree custody（2026-08-19）

Production 原子源码集成必须在 source mutation lease 之上启用 Git-native custody。Worker 通过长生命周期 `git update-index --index-info` transaction 持有 `<git-dir>/index.lock`，并通过 `git update-ref --stdin` 的 `start`/`option no-deref`/`symref-verify HEAD <frozen target>`/`prepare` 持有 `<git-dir>/HEAD.lock`。两个 guard 获取完成后，协调器在 guard 内重新验证 pre-tree、base ref 与 active symbolic branch，之后才允许 patch dispatch。

patch apply/takeover、validation、失败 rollback 和 commit-object creation 期间两个 guard 都必须存活。发布 candidate 时只释放 HEAD guard，index guard 在整个 reference CAS 窗口持续；CAS 后必须立即重获 prepared HEAD guard 并验证 frozen target，成功后才能提交 `Committed` checkpoint。首次 `Prepared` 获取失败保持 `Prepared` 且零 patch；活动 takeover 获取失败使用 `source-worktree-custody-unavailable` 进入 `ManualRecovery`。运行中 guard 消失、ownership 不可证明或 CAS 后无法重获 HEAD guard 使用 `source-worktree-custody-lost`，禁止自动 rollback 和再次 CAS，并保留 candidate/ref evidence。

部署和运维不得盲删未知 `HEAD.lock`/`index.lock`。Pod/节点硬杀后只有按“确认无存活 Git process -> 确认无活动 source lease/owner -> 检查 SourceIntegration journal、candidate/ref/reflog/tree evidence -> 经批准处理明确 stale lock”的顺序完成，才可人工处置。custody 只阻挡普通、遵守 Git lock protocol 的 Git mutation；恶意同 UID 进程、直接文件写、直接 `.git` mutation 和底层 RWX mutation 不在保证内。生产仍需要独占 source mount、单写 ownership、进程/UID 隔离。

### 1.6 跨节点源码身份与变更锁

生产 Worker 必须使用 `SourceMutationLock__IdentityMode=Explicit`。`sourceIdentity` 是源码对象在控制面的稳定逻辑主键，建议编码 `tenant + storage backend + repository/workspace ID`，例如 `tenant-a/storage-7/repository-42`。不要使用 `/workspace/...`、盘符、Pod UID、临时 worktree 路径、branch 名或可变 remote URL；同一源码对象在所有 Worker、重试和审批恢复中必须保持完全相同的 identity。

SQL application-lock acquisition 必须通过 `SourceMutationLock__SqlAcquireTimeoutSeconds` 有界等待；生产基准固定 `30` 秒，启动验证和 Worker health 只接受 `1..300`。server-side `@LockTimeout` 使用 typed `int` milliseconds，ADO command timeout 只增加有限 15 秒 settlement margin，禁止 `@LockTimeout=-1` 或无限 command timeout。acquire/probe/release 都通过 `DbDataReader` 校验 exact column count/name/order/CLR type、非 NULL、exact one row 和 exact one result set；acquire 仅接受 `sp_getapplock` documented success `0/1` 且 canonical `Exclusive`，probe 必须 canonical `Exclusive`，release 仅接受 `0` 且 canonical `NoLock`。任何未知 positive code、大小写/空格 drift、schema/cardinality drift 都阻断 mutation。dedicated non-pooled session closure 始终保留为 release fail-safe，因此 release receipt 异常也不能遗留持锁 session。

Lease cleanup 另由 `SourceMutationLock__SqlCleanupTimeoutSeconds` 约束；生产基准为 `15` 秒且只接受 `1..120`。这是 monitor settlement、command-gate acquisition、`sp_releaseapplock` 与 dedicated session disposal 共用的**一个总窗口**。cleanup coordinator、release 与 session-dispose 的潜在同步阻塞入口必须通过 dedicated long-running scheduler 移出 disposer caller thread，且不得依赖 ThreadPool worker 可用性；release/session-dispose provider invocation 还受进程级 64 路 non-waiting admission gate 约束，容量耗尽必须立即 fail closed、不得排队等待或继续创建线程，并继续尝试后续 session disposal。部署必须采集 `coding_agent.sql_project_lock.cleanup_dispatch.in_use` 与 `coding_agent.sql_project_lock.cleanup_dispatch.rejections`；rejection 只允许 `phase=release|session-dispose` 两个低基数值，不得加入 resource、project path、连接信息、correlation ID 或 exception message。建议对任意 rejection 立即告警，并对 in-use 持续达到 80%（默认阈值 52/64）发出预警、持续达到 100% 发出严重告警；告警 runbook 必须核对 SQL connectivity、阻塞命令、session close、进程 thread dump 和 lock takeover，不能把本地 metric 当作 server-side release receipt。telemetry listener/exporter 故障不得改变 cleanup authoritative result。`Task.WaitAsync` 只限制等待方，超时后源任务仍被持有并观察 late fault。任一阶段耗尽总窗口后不再继续 graceful cleanup，lease 保持非 Active，公共 loss notification 已发布，terminal session abort 只做非阻塞 best effort，并抛出带固定 phase（`monitor|command-gate|release|session-dispose`）的 `ProjectLockCleanupTimeoutException`。该异常明确表示 `server-side release is unconfirmed`；后继 Worker 只能在 SQL authority 证明旧 session/lock 已消失后接管，不能把本地 timeout 当作 release receipt。acquisition probe 的原始失败在 bounded cleanup 后仍是 authoritative exception，cleanup timeout 不得替换它。 Backend-neutral 的受审 policy 位于 `deploy/observability/sql-cleanup-dispatch-alert-policy.json`：它要求 60 秒 cumulative export、任意 rejection 在 120 秒内 critical、in-use 连续 300 秒达到 52/64 warning、连续 120 秒达到 64/64 critical，并把超过 180 秒的 telemetry silence 视为 `not-healthy`。具体 backend 必须显式证明 OTLP instrument-name 翻译，不得假定 Prometheus 或把 absence 转成零。**The metric is not a SQL release receipt.**

Terminal abort 另提供 `coding_agent.sql_project_lock.terminal_abort.pending`（无 attributes 的 `ObservableGauge<long>`）和 `coding_agent.sql_project_lock.terminal_abort.completions`（只含 `outcome=completed|failed` 的 cumulative `ObservableCounter<long>`），unit 均为 `{operation}`。pending 包含已安排但尚未运行以及正在执行的 `Close/finally-Dispose`，只有整段 provider cleanup 实际结束才归还；即使 graceful cleanup 已超时，也不能提前清零。completed 只表示两个本地 provider 调用均正常返回，failed 包括任一调用抛出或任务调度失败；两者都不是 SQL Server 的 release receipt。该计数使用独立 primitive-only 状态，记录路径不初始化 Meter、不调用 instrument-publication 或 measurement listener；采集多字段时并非事务性快照。监控应检查 failed 增长与 pending 持续不退，结合上述 SQL/线程/接管核验流程排查；采集缺失不能当零。该补充不改变后台 Task.Run 的调度/容量，也不证明已消除 ThreadPool starvation 或完成 live backend 告警验收。resource、连接字符串、异常内容及用户输入不得进入上述三个固定时间序列。


身份必须由已认证、已授权的控制面根据租户和仓库注册表生成或校验，不能把请求体中的任意字符串直接当作信任边界。否则调用方可以为同一仓库提供不同 identity 绕过互斥，也可以碰撞其他租户 identity 造成拒绝服务。至少应保证：

- identity 在租户命名空间内唯一，并且提交身份有权访问对应 `projectPath`；
- `projectPath -> sourceIdentity` 映射在进入 Job Store 前完成，重试不得重新解释为另一个身份；
- identity 经过 Unicode Form C、去首尾空白、长度和控制字符校验；比较区分大小写；
- identity 不是 Secret。SQL application-lock 资源只包含版本前缀和 SHA-256 摘要，但 Job Payload、审批 checkpoint、备份和诊断仍可能持久化原值；禁止放入凭据、连接串、用户邮箱等敏感数据。

`Path` 是旧的节点本地 canonical path/repository-root 锁，仅允许 Development/Testing 单节点兼容。`Path` 的 v1 资源与 `Explicit` 的 v2 资源不会互斥，因此这不是可直接滚动切换的兼容变更。升级和回滚都必须 drain 全部 Worker，并处理缺少 `SourceLockIdentity` 的旧审批 checkpoint。

API Key resolver 只保存预哈希比较材料，并按服务端解析的稳定 tenant/principal owner 为 limiter 生成非明文 principal partition。解析结果按请求缓存，因此 limiter 先判定后，认证中间件不能因 header mutation 得到另一个 owner/scope；同 owner current/next Key 共享 quota。未认证 fallback 使用 Kestrel 当前看到的直接 `RemoteIpAddress`；本实现不信任任意转发 header。Ingress 后多个未认证调用方可能共享代理 partition，但合法 principal 与该 partition 隔离。当前 fixed-window limiter 仍是单副本进程内状态，扩容会线性增加 deployment 总配额；它不提供跨副本全局 quota、跨 principal 的 tenant-wide 计费或公平调度。需要这些语义时必须在受信网关/控制面引入与应用 owner mapping 一致的 distributed limiter，不能接受客户端自述 tenant/principal。

Production API 还必须拒绝未签名的源码映射。`AgentApi` Key 只认证 API 调用方；独立的 source-binding HMAC Key 只属于受信源码控制面和 API Pod，绝不能注入 Worker、普通客户端、Job Payload 或日志。请求头默认为 `X-Agent-Source-Binding-Signature`，格式严格为 `v1=<64 hexadecimal HMAC-SHA256 characters>`。Canonical payload 无尾随换行：

```text
UTF8("coding-agent-source-binding/v1\n")
+ UTF8(decimal(UTF8(NFC(projectPath)).Length)) + LF
+ UTF8(NFC(projectPath)) + LF
+ UTF8(decimal(UTF8(NFC(trim(sourceIdentity))).Length)) + LF
+ UTF8(NFC(trim(sourceIdentity)))
```

签名绑定的是请求中的 exact `projectPath`（仅做 Unicode NFC，不 trim、不改大小写、不解析成本机绝对路径）和规范化 identity。因此 API 网关、SDK 和控制面不得在签名后重写路径。签名是映射授权证据，不是 nonce，也不替代 API authentication；对同一 path/identity 的重放由 API Key、租户授权、速率限制和 Job 幂等策略控制。HMAC 只能证明持钥控制面签过该映射，不能保证控制面注册表本身正确。

## 2. 容器镜像

根目录 `Dockerfile` 使用多阶段构建：restore、publish、Docker CLI 获取和最终 ASP.NET runtime 分离。最终镜像：

- 以 UID/GID `1654` 非 root 运行；
- 固定生产环境和 `8080`；
- 只复制 publish 产物、SQL migration 文件和经过 digest 校验来源的 Docker CLI；
- 支持 `readOnlyRootFilesystem: true`；
- 不包含 Docker daemon，不挂载宿主机 `/var/run/docker.sock`；
- 由 OCI label 记录 source、version 和 revision。

示例构建：

```bash
docker buildx build \
  --platform linux/amd64 \
  --build-arg SOURCE_URL=https://git.example.internal/platform/coding-agent \
  --build-arg VERSION=2026.08.17.1 \
  --build-arg VCS_REF=<full-git-sha> \
  --tag registry.example.internal/coding-agent-api:2026.08.17.1 \
  --push .
```

随后执行 SBOM、漏洞扫描、签名和 provenance 验证，并把 Registry 返回的 digest 写入 API、Worker 和 migration Job；三者必须使用同一受批准应用 digest。

## 3. 只读根文件系统与存储

| 路径 | API | Worker | 介质 | 用途 |
|---|---|---|---|---|
| `/tmp` | 可写 | 可写 | 有 size limit 的 `emptyDir` | 临时文件、诊断、迁移中间文件 |
| `/tmp` 下的 `HOME` | 可写、非持久 | 可写、非持久 | 同一受限 `emptyDir` | SDK/CLI 临时 home；不是权威状态，Pod 重建可丢失 |
| `/workspace` | **不挂载** | 可写 | `coding-agent-workspace` RWX PVC | 经授权源码仓库根目录 |
| `/var/run/secrets/coding-agent/docker-client` | **不挂载** | 只读 | Secret | Docker mTLS 客户端证书 |
| 镜像根目录 | 只读 | 只读 | image | 程序和 Docker CLI |

Workspace PVC 必须允许 UID/GID 1654 在 `/workspace/.coding-agent/workspaces` 创建受管目录，并验证 RWX、容量和快照能力。`HOME=/tmp`，Pod 本地 CLI 状态不持久化。Conversation、durable Job 和 Action Journal 元数据均以 SQL 为权威状态，不依赖 PVC rename 语义。

经授权源仓库的仓库根必须保留 `.coding-agent-workspace.json` 给 Agent 使用：工作树和 HEAD 中均不得已有同名文件或目录。该 marker 只属于受管 worktree 的 durable identity，不得进入 status/diff/changed-file/commit candidate。上线前必须在真实 RWX mount 与真实 SQL 多 Worker环境注入：`git worktree add` 成功后进程退出、marker 写入前退出、marker 写入后 checkpoint activation 前退出，以及 cleanup/worktree removal/temporary branch removal 中断。接管验证必须证明不会重复执行 `git worktree add`；独立 clone、dirty tree、registration/ref/HEAD 漂移必须进入 `ManualRecovery`。本地真实 Git 单进程测试不能替代上述生产验收。

RWX 是跨节点测试/存储能力，不是允许多个 deployment 或普通工具同时写同一 source 的授权。source repository mount 必须对当前 owner deployment 独占，且执行面应与同 UID 的非受信进程隔离；不能因为存在 Git-native custody 就允许 sidecar、IDE、hook、同步器或其他 Worker 直接写工作树/`.git`。底层存储若能绕过 lock 语义进行 mutation，必须视为不满足生产前提。

API 不挂载任何持久卷；Worker 只挂载 workspace PVC。生产清单不配置文件会话或文件 Job 路径，也不保留兼容 state PVC。若要使用 File provider，只能在 Development/Testing 单实例环境另行提供可写路径，不能把它混入生产 base。

### 3.1 Docker daemon 的同路径约束

应用镜像只包含 Docker CLI。生产必须提供单独治理的 mTLS Docker daemon：

- 只监听 `2376`，不开放明文 `2375`；
- 使用独立短期客户端证书，限制可访问来源；
- 预加载并验证 digest-pinned sandbox 镜像；
- 禁止 privileged、host network 和宿主 socket 共享；
- 挂载与 Worker 完全相同的 `coding-agent-workspace`，路径为 `/workspace`；Worker 的受管 worktree 位于 `/workspace/.coding-agent/workspaces`；
- 带标签 `app.kubernetes.io/name=coding-agent-docker-sandbox`，供 Service/NetworkPolicy 选择。

Docker CLI 会把 Worker 看到的绝对 bind source 发送给 daemon；daemon 看不到同一卷、同一路径时任务会失败或操作错误仓库。清单不捆绑 daemon Deployment，默认 Service 无 Endpoint，属于 fail-closed。

`NetworkMode` 与 `RestoreNetworkMode` 默认均为 `none`。必须使用已审计的离线依赖；如确需在线 restore，只能使用专用网络、egress proxy/域名白名单和独立安全评审，禁止 `host` 或 `container:*`。

## 4. Kubernetes 资产与安全默认值

| 文件 | 内容 |
|---|---|
| `namespace.yaml` | 独立 Namespace 和 Pod Security 标签 |
| `serviceaccounts.yaml` | API、Worker、migration 三个独立且禁止自动令牌的 ServiceAccount |
| `configmap.yaml` | common/API/Worker 三组配置；common 含共享的 signed deployment-route admission 参数 |
| `secret.example.yaml` | API/Worker/migration/Docker TLS 与 immutable、versioned deployment-route public evidence 的占位示例，不进入 base |
| `persistent-volume-claims.yaml` | workspace RWX PVC；API 无持久卷，Worker 无独立 state PVC |
| `api-deployment.yaml` | `Role=Api`，2 副本，无执行面凭据和 workspace |
| `worker-deployment.yaml` | `Role=Worker`，1 副本，保留执行面配置 |
| `services.yaml` | API ClusterIP 与 fail-closed Docker mTLS Service；无 Worker Service |
| `pod-disruption-budgets.yaml` | API 至少 1 可用；单 Worker 阻止非计划自愿驱逐 |
| `network-policies.yaml` | default-deny，API/Worker/migration 分离 egress，Docker 只接受 Worker |
| `sql-migration-job.yaml` | 显式、一次性、非 root migration Job，不进入 base |
| `kustomization.yaml` | 不包含 Secret 和 migration Job |

Pod 共同安全设置包括非 root、drop all capabilities、RuntimeDefault seccomp、只读 rootfs、资源 requests/limits、startup/readiness/liveness、termination grace、禁止 ServiceAccount token 和 Service links。API、Worker、migration 必须分别使用 `coding-agent-api`、`coding-agent-worker`、`coding-agent-migration`，即使 `automountServiceAccountToken=false` 也不能合并身份；这为未来 workload identity、RBAC、Secret Store CSI 和 admission 规则保留最小爆炸半径。Worker 明确不配置被动 `preStop`，固定使用 120 秒应用 drain 和 180 秒 termination grace；修改 drain 或 grace 时必须同步 ConfigMap、清单、rendered artifact 和终止预算测试。若将来新增 hook，它必须在任何等待前先触发应用级 claim 阻断，不能恢复为单纯 `sleep`。

API 与 Worker 还必须读取同一份 signed deployment-route release evidence。四个公开验证文件固定挂载到 `/opt/coding-agent/deployment-route/{evidence.json,signature.json,trust-bundle.json,replay-manifest.json}`，每个 `volumeMount` 都使用 exact `subPath` 且 `readOnly: true`；Secret volume 必须 `optional: false`、`defaultMode: 0444`。不能把整个 Kubernetes Secret/ConfigMap 投影目录挂给 runtime，因为默认投影使用 symlink，而 loader 会拒绝 reparse-point/path traversal。`subPath` 挂载不会热更新，因此每次 route 变化都必须创建新的 `immutable: true`、版本化对象名（例如 `coding-agent-deployment-route-v0001`），同时 patch API/Worker Pod template 并 rollout；禁止原地覆盖旧对象。该 Secret 只允许 evidence、detached signature、public trust bundle 与 reviewed replay manifest，签名私钥永远留在 offline/release signing boundary。

### 4.1 固定版本的 Kubernetes 生产准入门禁

仓库把 Kubernetes API/schema 目标固定为 `1.36.0`，Namespace 的 `enforce/audit/warn` Restricted Pod Security 版本固定为 `v1.36`，不使用会随 apiserver 升级漂移的 `enforce-version: latest`。升级集群或清单 API 前必须先显式更新该版本并重新执行完整 Gate。

`tools/ci/validate_kubernetes_manifests.sh` 是仓库级入口：Linux amd64 runner 直接执行 checksum-pinned Linux 工具；Git Bash/MSYS/Cygwin 会显式转交 `tools/ci/validate_kubernetes_manifests.ps1`，由后者下载并校验同版本 Windows amd64 工具。两条路径执行同一 repository contract：

1. 以 SHA-256 固定并下载 Kustomize `5.8.1`、kubeconform `0.8.0`、kube-linter `0.8.3`，仅允许 HTTPS/TLS 1.2；
2. 使用 `LoadRestrictionsRootOnly` render `deploy/kubernetes`，再把显式 migration Job 加入验证输入；
3. 先校验 vendored schema bundle 的 exact root/schema entry、manifest/README/license/schema hash 与 strict JSON/UTF-8 合同，再让 kubeconform 针对 Kubernetes `1.36.0` 做 strict、exit-on-error 校验；schema location 只能是仓库内 `v1.36.0-standalone-strict/{{.ResourceKind}}{{.KindSuffix}}.json`，禁止联网 fallback；
4. kube-linter 关闭隐式默认检查集合，显式执行非 root、只读 rootfs、禁止 privilege escalation/privileged/host namespaces/host mount、drop `NET_RAW`、独立 ServiceAccount、NetworkPolicy isolation、资源 requests/limits、probe/port 和 immutable image 等检查；
5. `validate_kubernetes_production_contract.py` 额外验证 API/Worker/migration 身份与 Secret 不交叉、default-deny、API 不拥有 Docker/模型 egress、Worker 不拥有公网 `443` 或任意 `0.0.0.0/0`/`::/0` egress、模型流量只能到 exact `coding-agent-egress` Namespace 中 exact proxy Pod labels 的 `3128/TCP`、SQL TEST-NET 占位、digest-only image 与 CI/release Gate 顺序；同时检查 API `8080` ingress 只接受 exact `ingress-nginx` Namespace 与 controller Pod labels 的同一 peer、四个 route artifact 的 exact `subPath`/只读挂载、API/Worker 同一 versioned Secret、禁止 Pod metadata route override、sandbox target digest 一致、正 sequence floors、repository replay-manifest raw-byte digest、immutable 示例 Secret 和 Worker `Recreate`；mutation tests 会删除、拆分或篡改这些字段并要求 fail closed。

production CI 与 release quality gate 都先运行 checksum-pinned ShellCheck，再运行该 Kubernetes Gate；render、schema、lint、tool/input SHA evidence 与 `kubernetes-schema-bundle.json` 写入 `artifacts/kubernetes/` 并上传。添加或升级任何 Kubernetes kind/version 时，必须先从同一受审上游 commit 引入其 exact strict schema，更新 `schema-manifest.json` 和 verifier 中的长度/SHA-256固定值，运行 verifier unit/mutation tests，再更新 Kubernetes 版本；否则 local-only lookup 必须 fail closed。该 Gate 证明仓库模板满足固定 schema 与静态安全合同，**不**证明目标集群的 CRD、admission webhook、CNI、Pod Security Admission、Secret Store、storage class 或 server-side defaulting 已通过。正式发布仍必须对目标 apiserver 执行 server-side dry-run，在隔离命名空间完成 rollout/NetworkPolicy/身份负向测试，并以 `deploy/kubernetes/operations/target-acceptance-rbac.yaml` bootstrap 独立只读验收身份。该 operations manifest 不进入 base kustomization；`run_kubernetes_target_acceptance.py`/`validate_kubernetes_target_acceptance.py` 的 schema v8 evidence、三套 TLS Secret expectation、受保护 API Server/CA/token-audience expectation、actual JWT freshness/lifetime/private-claim/JTI audit、三个 release-reviewed ConfigMap digest 与独立发布期 NetworkPolicy digest expectation 是单独发布条件，不能由静态或 kind Gate 替代。TokenRequest 应请求 exact 单 audience 和 `1h` duration，但 API Server 可调整 lifetime，因此 runner 以 actual `exp/iat/nbf` 为准，并要求最多 1 小时、最多 5 分钟 age、至少 40 分钟剩余。JWT payload decode 不是签名验证；认证由 exact API Server `whoami` 及 credential-ID/JTI cross-binding 完成。

#### 4.1.1 Kubernetes manifest evidence 生命周期

`artifacts/kubernetes/` 不是普通日志目录，而是 attempt-bound 的发布证据边界：

1. Gate 开始时必须先调用 `kubernetes_artifact_contract.py prepare`。helper 只允许清理 exact reviewed 文件、`gate-status.json` 和符合固定命名的临时 status；目录本身、parent、status 与 evidence 必须是 physical directory/private regular file。symlink、Windows reparse point、hardlink、未知 entry、异常临时文件或清理后的 identity 漂移都必须阻断，不能用 `Remove-Item -Recurse -Force`/`rm -rf` 对未知路径做无条件清空。
2. CI attempt ID 必须是 `${{ github.run_id }}-${{ github.run_attempt }}-${{ github.job }}`。`gate-status.json` 的 schema 固定为 `coding-agent-kubernetes-gate-artifacts/v1`，并 exact 绑定该 attempt；重跑 workflow、不同 job 或 self-hosted runner遗留目录不能复用上一轮 status。
3. `prepare` 原子发布 `state=running` 且 `files=[]`。正常结束只能由 `complete` 转为 `passed`，并要求 `kube-linter.json`、`kubeconform.json`、`kubernetes-schema-bundle.json`、`rendered-base.yaml`、`toolchain-and-input-sha256.txt`、`validation-input.yaml` 六文件全部存在、非空、类型正确且逐文件绑定 byte length与SHA-256。
4. Gate 非零退出由 `fail` 转为 `failed`。合法、非空且可解析的 reviewed partial evidence可以保留并绑定；空文件、截断/非法 JSON、未reviewed文件或临时 publication会被删除或阻断。`passed`不得降级为failed，重复 `fail`只能幂等验证同一终态。
5. workflow 必须在任何 upload step之前执行 `if: always()` 的 `finalize`。若脚本因 hard kill、runner取消或未执行 trap而仍为 `running`，finalizer把它转成 `exitCode=1`、`reason=workflow-finalization` 的 `failed`，随后重新核对目录集合、attempt、status稳定性和所有length/digest；finalizer自身失败时不得上传。
6. upload condition固定为 `always() && steps.kubernetes_artifact_upload_contract.outcome == 'success'`；禁止裸 `if: always()`、`if-no-files-found: warn/ignore`、hidden files或把finalizer移动到upload之后。artifact name必须包含`run_id`与`run_attempt`。仓库将`actions/upload-artifact`完整SHA固定到v7.0.1 commit `043fb46d1a93c77aae656e7c1c64a875d1fc6a0a`；GitHub artifact自v4起不可变，v7输出archive SHA-256，但该archive digest不能替代`gate-status.json`的逐文件语义绑定。
7. running、stale attempt、unsafe directory、partial但未绑定、status/content漂移或未知entry全部不可上传。失败证据允许上传的前提是它已经terminal且digest-bound；这样既保留失败调查材料，又不把“目录里碰巧存在一些文件”冒充可审计证据。
8. 该合同只覆盖manifest Gate目录；`artifacts/kubernetes-cluster-admission/`、目标集群acceptance evidence和release provenance仍有各自独立schema/custody。Windows本地Gate与离线verify为green也不证明目标集群admission、CNI、CSI、RWX、kubelet probe或rollout已经验收。

### 4.2 NetworkPolicy 必须定制的值

SQL egress 使用 TEST-NET-1 `192.0.2.0/24` 占位，默认不能访问真实 SQL。部署前替换为真实最小 CIDR；不要改成 `0.0.0.0/0`。

API egress 仅允许 DNS、SQL、OTLP；没有 Docker、模型 provider 或公网 `443`。Worker 仅额外允许同 Namespace 的 Docker sandbox `2376/TCP`，以及 `coding-agent-egress` Namespace 中同时匹配 `app.kubernetes.io/name=coding-agent-egress-proxy` 和 `app.kubernetes.io/component=proxy` 的 Pod `3128/TCP`。Worker 没有 provider `443`、`0.0.0.0/0` 或 `::/0` 出口。Kubernetes 的 `namespaceSelector` 与 `podSelector` 必须保留在同一个 peer 中，语义是 AND；拆成两个 peer 会变成 OR 并扩大授权面。NetworkPolicy 只提供 L3/L4 约束，不验证 provider hostname、TLS 证书、SNI 或 HTTP CONNECT target，且是否真正执行依赖目标 CNI。

Worker role ConfigMap 把 `OpenAI__EgressProxyEndpoint` 固定为 `http://coding-agent-egress-proxy.coding-agent-egress.svc.cluster.local:3128`，设置 `OpenAI__RequireEgressProxy=true`，并把 `OpenAI__MaxCachedModelClients` exact 固定为 `32`；shared/API ConfigMap 禁止覆盖该 cache 上限。应用在启动期规范化并冻结 `openai-transport/v8` descriptor；缺失或非法代理配置会在注册前失败，Production Worker readiness 也会 fail closed。所有模型 HttpClient 显式 `UseProxy=false`，不会继承 ambient proxy。连接/pool/idle/drain/header/request-body/response-body 上限仍固定为 15 秒、2 分钟、1 分钟、5 秒/64 KiB、64 KiB、16 MiB、16 MiB；process-shared request-buffer budget固定 64 MiB、weighted-FIFO waiter固定 64、admission timeout固定 5 秒，growth固定 fail-fast-transient-allocation-accounted，lease固定 retained-until-content-disposal；独立 response-buffer budget固定 64 MiB、strict-FIFO waiter固定 64、admission timeout固定 5 秒，每个已接收响应完整预留 16 MiB，正常 lease保留到 response content dispose，读取失败/超限/取消立即释放。滚动发布必须先冻结提交、Worker=0、处置全部非终态 v9 LLM operation，再启用 v10；禁止 v9/v10 混跑、relabel durable row 或把 v7 transport input 伪 backfill 为 v8。平台容量计划不能把任一 64 MiB reservation 误当作 Worker RSS/cgroup 上限。

base 故意不创建 `coding-agent-egress` Namespace、Service 或 proxy workload，所以未定制部署无法连接模型，而不是退回公网直连。平台 overlay 必须提供独立运维的高可用代理，并至少实施 provider hostname/SNI/CONNECT allowlist、代理认证、最小信任 CA、审计日志、敏感字段脱敏、容量/连接上限、超时、健康检查、故障切换和告警。该 Namespace 应由独立 RBAC 与 admission policy 管理；Pod label 只是选择器，不是密码学 workload identity，不能代替 mTLS/SPIFFE 或等价身份控制。

`allow-api-ingress` 只接受 `ingress-nginx` Namespace 中同时匹配 `app.kubernetes.io/name=ingress-nginx` 与 `app.kubernetes.io/component=controller` 的 Pod 访问 `8080/TCP`，不再接受同 Namespace wildcard。若集群使用其他 ingress controller、代理 Namespace/labels/port 或 service mesh，必须通过受审 overlay 同步修改 ConfigMap、NetworkPolicy、contract validator 和 mutation tests；禁止为了排错删除 default-deny、拆分 selectors 或恢复 wildcard。

当前 target-cluster acceptance 已逐对象读取并严格比较 live NetworkPolicy spec：目标 Namespace 必须恰好只有 reviewed 的六个 policy，任何额外 additive policy、缺失/重复对象、API identity/Namespace/lifecycle 漂移、额外 spec 字段、wildcard/空 selector、selector 拆分、peer/port 漂移都会 fail closed；规则、peer 与 port 的纯顺序重排会先规范化，不制造伪漂移。SQL CIDR 是唯一允许由受审 overlay 改变的网络值，必须是 canonical bounded CIDR，并且 API、Worker 与 migration 的 SQL CIDR 必须相同。规范化后的 exact Namespace、exact 六个名称和六份 spec 使用 domain-separated `coding-agent-kubernetes-network-policy-specs/v1` canonical SHA-256；live digest 必须与受保护 release-rendered `--expected-network-policy-specs-sha256` exact 相等。三个 SQL CIDR 同时改成另一个 bounded 值也会产生 digest mismatch 并 fail closed，不能再通过内部自洽绕过发布批准。schema v8 evidence 的 `networkPolicies` 记录低敏 `requiredPresent`、`observedCount` 与 `specsSha256`，不包含完整 live spec 或 SQL CIDR。该 digest 不是签名、认证或 provenance；该读取也不证明 CNI enforcement、DNS、proxy CONNECT allowlist/认证、provider FQDN/SNI/TLS certificate、Ingress source identity、SNAT/`hostNetwork` 或 service-mesh 行为。真实 proxy/CNI/Ingress/provider TLS 端到端负向与故障切换验收尚未执行，仓库静态 Gate、target snapshot 或 readiness green 都不能替代。

## 5. Secret 管理

`secret.example.yaml` 只能作为字段清单，不得原样 apply。通过 External Secrets、CSI Secret Store、Sealed Secrets 或组织 Secret 平台生成对象：

```bash
kubectl -n coding-agent-system get secret \
  coding-agent-api-secrets \
  coding-agent-worker-secrets \
  coding-agent-migration-secrets \
  coding-agent-docker-client-tls-v0000 \
  coding-agent-api-otlp-client-tls-v0000 \
  coding-agent-worker-otlp-client-tls-v0000 \
  coding-agent-deployment-route-v0000
```

要求：

- 不在 Git、Helm values、CI 日志或工单中保存明文；
- Agent API current/next 必须按完整 tuple 滚动：Secret key 为 `agent-api-credential-{0|1}-api-key`、`-credential-id-sha256`、`-tenant-id-sha256`、`-principal-id-sha256`，scope 位于受审 ConfigMap；轮换时 Key 与 credential ID 必须不同，tenant/principal owner 与 scope 必须保持相同，scope 变化按授权策略变更处理；
- command-approval operator API key 独立存放，必须与 role/scope 作为一个受审 tuple 轮换；scope 变化不是普通 Key rotation，旧 scope Pending/Granted request 必须先终结或进入批准的人工恢复；
- source-binding HMAC Key 支持 current/next 多 Key 验证；每个非空 Key 都至少 32 UTF-8 bytes，可用 `openssl rand -base64 32` 生成可打印值；
- API Pod 只能解析 `coding-agent-api-secrets` 中被显式引用的键；
- Worker 不注入 Agent API Key 或 source-binding HMAC Key；
- 不记录 `X-Agent-Source-Binding-Signature`，不把签名或 HMAC Key写入 Event、Job Payload、trace attribute、指标 label、诊断包或工单；
- Docker、API OTLP 与 Worker OTLP 三套 TLS 源 Secret 都只挂给各自 non-root materializer initContainer；initContainer 将校验后的 `ca.pem`、`cert.pem`、`key.pem` 写入 `medium: Memory` 的 `emptyDir`，要求 regular non-link、owner `1654:1654`、mode `0400`，应用容器仅只读挂载物化目录，不直接挂载 source Secret；
- OTLP `ca.pem` 只能包含公开 CA certificate；不得包含任何 private key。API 与 Worker client certificate/key 必须是不同身份。轮换必须创建新的 immutable/versioned Secret，先让 Collector 重叠接受新旧身份，再 rollout 对应 Deployment，确认新身份 export 成功后撤销旧身份；
- deployment-route Secret 只保存公开验证材料，必须 `immutable: true` 并使用新的版本化对象名发布；不得含 signing private key，也不得原地更新后期待 `subPath` 热刷新；
- migration 身份不进入长期运行 Pod；
- SQL 连接强制 `Encrypt=True;TrustServerCertificate=False`；
- 每个凭据有 owner、过期时间、轮换和撤销流程。

## 6. SQL migration

### 6.1 运行原则

migration Job 不在 Kustomize base 内，必须显式审批。它从同一应用镜像复制 `/opt/coding-agent/migrations/sql-server-schema.sql`，再用固定 digest 的 `sqlcmd` 镜像执行。

migration Job 的 Pod failure policy 只把脚本显式使用的 `exit 64` 视为不可重试的静态操作员配置错误：规则必须绑定 `sqlcmd` 容器并立即 `FailJob`。`DisruptionTarget=True`（例如 eviction、抢占或 graceful node shutdown）使用后置 `Ignore` 规则，不消耗 `backoffLimit: 2`；规则按顺序求值，因此 `FailJob` 必须排在 `Ignore` 前。其他 `sqlcmd`、认证、网络和 SQL 退出码不被静态永久化，继续使用默认失败计数和现有 deadline。`podReplacementPolicy: Failed` 要求旧 Pod 完整进入 Failed 后才创建 replacement，避免 termination 期间 migration 重叠。任何扩大永久退出码集合、把 disruption 计入预算、调整规则顺序、放宽 `backoffLimit`/`activeDeadlineSeconds` 或改成 eager replacement 的变更都必须由 repository Gate 拒绝。

migration 身份只用于 DDL；API/Worker runtime 身份不得拥有建表、改表或删除 schema 的权限。Conversation、Job Event 和 ActionOperation Event 表运行时仅授予 `SELECT, INSERT`；`UPDATE` 只授予 `AgentJobs`、RunAttempt、NodeExecution 和 ActionOperation 当前状态表。append-only Event 表不得授予 `UPDATE/DELETE`。执行前必须备份，并确认变更是向后兼容的 expand 阶段。

升级到 tenant/principal owner schema 前，必须盘点 `agent.AgentJobs` 与 `agent.AgentConversationEntries` 中尚无 owner 的 legacy rows。若两表都没有 legacy rows，应从真实 `coding-agent-migration-secrets` 同时删除 `agent-legacy-owner-tenant-id-sha256` 与 `agent-legacy-owner-principal-id-sha256`；若存在 legacy rows，必须把全部 legacy rows 明确归属给同一个受审 owner，并同时提供两个 exactly 64 lowercase hexadecimal digest。只提供一个、使用 uppercase/非法 digest 或试图把不同 legacy rows 静默拆给多个 owner 都必须 fail closed。`sql-migration-job.yaml` 以 `umask 077`/`mktemp` 创建 mode `0400` wrapper，先用 `@read_only=1` 设置两个 `SESSION_CONTEXT`，再通过 `:r /migration/sql-server-schema.sql` 包含正式 schema，并只执行一次 `sqlcmd -i "${MIGRATION_WRAPPER}"`。不能用多个 `sqlcmd` process 先设置 context 再运行 schema：session context 不会跨连接形成 migration authority。

API/Worker 启动时只校验 Action Journal schema、索引和权限契约，不会自动创建、补列或修复权限。必须先成功执行本 migration；任何 schema 漂移都会令宿主启动失败并使 readiness unhealthy。`ManualRecovery` 表示外部副作用是否完成无法被安全证明，运维不得通过直接改表把它伪装成 `Verified`。

#### Durable replay schema v2：四阶段 writer artifact provenance（2026-08-21）

schema v2 已先以 expand 方式增加 nullable `agent.AgentActionOperations.ExpectedReceiptSchemaVersion`：不能添加覆盖历史行的 default，也不能按 `ActionType`、当前 handler、manifest 或 observation 推断并回填 legacy `NULL`。新 runtime 首次 prepare operation 时写正值并冻结，resume exact 比较；accepted observation 的 actual `ReceiptSchemaVersion` 必须与 frozen expected 相同。active legacy `NULL` 只能由原兼容 Worker drain，或通过受 fencing 保护、经批准的恢复流程隔离到 `ManualRecovery`。

writer artifact identity schema v1 最初是 replay schema v2 的 run-level 切片，现已作为统一 provenance protocol 覆盖 run-attempt、operation prepare/dispatch 与 observation。Worker/API 从 `AppContext.BaseDirectory` 对实际部署文件树做内容寻址，绑定 canonical relative path、length、逐文件 SHA-256、file count 与 total bytes；symlink/reparse point、device、非 canonical path、容量越界或扫描期间 tree drift 全部 fail startup。Production application root 必须保持只读。identity 不从环境变量、image tag、release label 或人工配置读取；`coding-agent-writer-artifact/v1` 只是哈希域分隔，不能以 protocol string 代替实际 artifact bytes。

SQL migration 为 run-attempt 增加 nullable `WriterArtifactSchemaVersion`/`WriterArtifactSha256`，为 action operation 增加 `PreparedWriterArtifact*`/`DispatchWriterArtifact*`，并为 observation 增加 `WriterArtifact*`；所有 pair 都不设置 default，不对 legacy 双 `NULL` 行伪 backfill。新 durable write 必须写 schema `1` 和 64 位 lowercase hex digest；attach/resume/replay 通过 structured evaluator 检查 frozen source 对当前 target 的 phase-specific compatibility。migration 会先拒绝 partial/invalid row，再以 `WITH CHECK` 重绑 trusted constraint；完整分支显式要求 pair 双方均 `IS NOT NULL`，避免 SQL Server `CHECK` 接受 `UNKNOWN` 而让 partial pair 漏过。若历史数据已出现 partial pair、schema 非 `1` 或非 canonical digest，migration 以对应 integrity `THROW` 阻断，禁止人工补齐或规范化后继续。

同一 identity protocol 现在还持久化 operation prepare/dispatch 与 observation writer provenance；runtime 与 Replay Preflight 对 run-attempt、prepare、dispatch、observation 共用结构化 evaluator。exact identity 直接允许；跨 artifact 只能由 directional、phase-scoped、target-bound、最长 31 天的 reviewed grant 允许。跨 artifact admission 已升级为 detached trust chain：policy raw bytes 与 lowercase SHA-256 pin、ECDSA P-256/SHA-256 IEEE-P1363 signature、SHA-256 pinned SPKI public trust bundle、`SHA-256(SPKI)` key ID、bundle/key validity、key/policy revocation、policy/trust-bundle sequence floors。自定义 length-prefixed domain separation 精确绑定 schema、algorithm、key ID 与 raw policy bytes；它不是 DSSE wire-compatible。process/command 已另外冻结 schema-2 independent execution/target envelope，并通过独立签名 schema-2 target-environment attestation exact admission deployment-level image/manifest/writer/descriptor；in-process Developer tool-session identity 与 deployment-level exact route 已落地，但 remote MCP/authenticated provider server/session identity、具体 Pod/container instance lifecycle/capture runtime evidence与 durable anti-rollback 仍未完备，因此 active cross-build handoff 继续 fail closed。

API/Worker runtime 若启用跨 artifact policy，必须同时配置以下七项；全部未配置时才回退为 `ExactMatchOnly`：

```text
AgentWriterArtifactCompatibility:PolicyPath
AgentWriterArtifactCompatibility:PolicySha256
AgentWriterArtifactCompatibility:SignaturePath
AgentWriterArtifactCompatibility:TrustBundlePath
AgentWriterArtifactCompatibility:TrustBundleSha256
AgentWriterArtifactCompatibility:MinimumPolicySequence
AgentWriterArtifactCompatibility:MinimumTrustBundleSequence
```

Kubernetes 环境变量名称使用双下划线，例如 `AgentWriterArtifactCompatibility__PolicyPath`。三个 path 必须是只读 absolute regular-file path，不得经过 symlink/reparse point；两个 digest 必须固定对应 raw bytes，两个 sequence floor 必须是受保护发布控制面提供的正整数。policy/signature/trust bundle 应作为不可变发布 artifact 单独挂载，不能允许 runtime 修改。API、Worker、container、Kubernetes Secret、Replay 工具都不得包含 signing private key；私钥只能存在于受审计的 offline/release signing boundary。trust bundle 只含 public SPKI material。若攻击者能把 runtime floors、trust bundle、signature 与 policy 整体回滚，本实现不能宣称具备独立 durable 或硬件级 anti-rollback；需要由外部受保护控制面/KMS/HSM/不可变发布记录保证 floor custody。

Replay 的 target-environment admission 不允许旧的 evidence-only 调用。每次发布都必须提供 schema-2 attestation、evidence raw-byte SHA-256、exact `sha256:` image digest、detached signature、trust-bundle raw-byte SHA-256，以及外部 minimum attestation/trust-bundle sequence；evidence、signature、trust bundle 都必须以 immutable absolute regular file 挂载。trust bundle 只含 canonical P-256 SPKI public keys，并执行 bundle/key validity、key revocation、独立 `revokedAttestationIds`、bundle 内 minimum attestation sequence 与外部 floors。attestation 生命周期最长 7 天，schema `1`、unsigned 或 partial 参数都 fail closed。该 target 专属自定义 domain-separated encoding 不是 DSSE/in-toto wire-compatible。

#### Durable run-attempt deadline 的原子发布（2026-08-25）

`DeadlineAt`、`MaxRunDurationSeconds`/durable LLM budget 与 `agent.TR_AgentRunAttempts_EnforceLlmDispatchDeadline` 是一个不可拆分的安全能力。migration 必须满足：

- 在一个显式 transaction 中完成 deadline 列/约束、预算列/约束与 trigger publication；`CREATE OR ALTER TRIGGER` 必须位于独立 batch，因此脚本使用同一 `sqlcmd` session 跨 `GO` 保持 transaction，并在 trigger batch 成功后才 commit；
- 不允许把 `COMMIT TRANSACTION` 移回 trigger 之前，也不允许把各 batch 分发到不同连接执行；Kubernetes migration Job 当前以单次 `sqlcmd -i` 执行 reviewed artifact，保留这一前提；
- migration 前继续冻结 submission、drain Worker、备份并运行兼容性 preflight。原子 DDL 关闭的是“列已可见但 trigger 尚未安装”的授权空窗，不证明任意 mixed-version Worker 都兼容，也不替代 rollback/failover 演练；
- migration 后在恢复 submission 前核对 trigger 存在、启用且 definition 包含 `AuthorizedLlmDispatches` 增量、`DeadlineAt <= SYSUTCDATETIME()` 和 SQL error `51045`；同时验证 Action dispatch 的 SQL-authoritative error `51046`，以及 API/Worker readiness；
- 真实 SQL Gate 必须暂停 migration 于 trigger 已创建但 transaction 未 commit 的位置，从旧 Worker/session 发起逾期授权并证明其被 schema lock 阻塞；commit 后同一授权必须以 `51045` 回滚，且 budget、dispatch attempt、operation 状态不变。还需覆盖 migration session crash/rollback、`KILL SPID`、断连与 Always On/failover。

本地静态合同可以证明脚本顺序，configured test 可以描述上述并发行为，但没有配置真实 SQL Server 时只会 skip，不能算生产验收。

#### Workspace physical-dispatch schema migration（2026-08-25）

Workspace checkpoint state `5..8` 与旧 Worker 不兼容；该 migration 禁止 rolling mixed-version。发布顺序必须是：冻结 submission、把 Worker 缩到 `0`、等待 lease/drain 收敛、备份、只读盘点、执行 schema、验证约束与 startup readiness、一次性发布同一版本 Worker，最后恢复流量。schema 执行前保存以下结果：

```sql
SELECT State, Kind, CleanupMode, COUNT_BIG(*) AS Rows
FROM agent.AgentWorkspaceCheckpoints
GROUP BY State, Kind, CleanupMode
ORDER BY State, Kind, CleanupMode;

SELECT WorkspaceId, RunAttemptId, State, Kind, CleanupStartedAt, CleanupMode,
       CleanupBranchHeadObjectId, LastLeaseOwner, LastFencingToken, UpdatedAt
FROM agent.AgentWorkspaceCheckpoints
WHERE (Kind = 1 AND CleanupStartedAt IS NOT NULL
       AND (CleanupMode IS NULL OR CleanupBranchHeadObjectId IS NULL))
   OR State IN (5, 6, 7, 8);
```

迁移前出现 state `5..8` 表示已有新 binary 写入，不能再按旧版本路径继续；出现缺少 frozen branch object ID 的 Git cleanup row 时，schema 会以 `51031` 回滚。只能先 drain 并由代码所有者根据 worktree registration、branch ref/object、marker 与审计记录修复或保持人工恢复，禁止从 `BaseHeadSha` 猜测。Restricted-copy legacy cleanup 只有唯一安全语义，可在 transaction 内补为 `CleanupMode=Delete`。

迁移后、恢复 Worker 前必须验证四个约束存在、启用且 trusted：

```sql
SELECT name, is_disabled, is_not_trusted, definition
FROM sys.check_constraints
WHERE parent_object_id = OBJECT_ID(N'agent.AgentWorkspaceCheckpoints')
  AND name IN
  (
      N'CK_AgentWorkspaceCheckpoints_State',
      N'CK_AgentWorkspaceCheckpoints_MarkerState',
      N'CK_AgentWorkspaceCheckpoints_Lifecycle',
      N'CK_AgentWorkspaceCheckpoints_CleanupIntent'
  )
ORDER BY name;
```

结果必须恰好四行，`is_disabled=0`、`is_not_trusted=0`，随后 API/Worker schema validator/readiness 必须通过。schema 以 deployment principal 在显式 transaction 中 `DROP`/`WITH CHECK ADD`/`CHECK CONSTRAINT` 重建这些约束；任何错误都应回滚 transaction，禁止手工 `NOCHECK` 后启动运行时。

回滚 binary 前先再次把 Worker 缩到 `0`。只要存在 state `5..8`，就禁止回滚到只理解 `0..4` 的 Worker，也禁止把 CHECK constraint 缩回旧范围或改写状态；应保持新 binary，完成 evidence-only convergence 或人工恢复。只有能证明没有新状态、没有新版本 lease/dispatch 且旧 artifact 仍通过当前 schema/replay/permission preflight 时，才可执行受审回滚。该规则不改变当前 replay tuple。

### 6.2 执行

```bash
NS=coding-agent-system
kubectl apply -f deploy/kubernetes/namespace.yaml
kubectl apply -f deploy/kubernetes/serviceaccounts.yaml
kubectl apply -f deploy/kubernetes/configmap.yaml
# 通过组织 Secret 系统创建示例列出的七个 versioned/role-isolated Secret；不要 apply 示例文件。

kubectl -n "$NS" delete job coding-agent-sql-migration --ignore-not-found
kubectl apply -f deploy/kubernetes/sql-migration-job.yaml
kubectl -n "$NS" wait --for=condition=complete job/coding-agent-sql-migration --timeout=30m
kubectl -n "$NS" logs job/coding-agent-sql-migration --all-containers=true
```

Job 启动前先确认真实 migration Secret 中两个 legacy owner key 同时存在或同时不存在，并把受审 owner mapping、Secret version、schema digest、Job UID、开始/结束 UTC 与 SQL 结果写入变更记录。默认 manifest 的 wrapper 和单次 `sqlcmd` session 是 backfill authority；不得手工改成两个命令、把 digest 写入命令行、开启 `set -x` 或回显 owner。

失败时保留 Job、日志和 SQL 错误，禁止循环重跑非幂等 DDL。先判断是否发生部分提交；必要时从备份恢复到隔离数据库验证。

## 7. 初次部署

### 7.1 部署前替换

必须通过环境 overlay 替换：

- API/Worker/migration 的应用镜像 digest；
- Worker sandbox 镜像 digest；
- `AgentDeploymentRoute__TargetImageDigest`，必须与 `AgentExecution__DockerImage` 的 digest 后缀 exact 相等；
- deployment-route evidence/trust-bundle raw-byte SHA-256、两个正整数 sequence floors、reviewed replay manifest raw-byte SHA-256，以及 API/Worker 共用的 versioned Secret object name；
- evidence、signature、public trust bundle 与 reviewed replay manifest 的 exact raw bytes；base 中 zero digest、`registry.example.invalid`、`v0000` 与缺失外部 Secret 都是故意的 fail-closed placeholder，不可直接上线；
- SQL host/database/CIDR；
- API ConfigMap 中故意非法的 `AgentCommandApprovalOperator__Credentials__0__ProjectScopeSha256=REPLACE_WITH_CANONICAL_LOWERCASE_PROJECT_SCOPE_SHA256`；按 exact stable `SourceIdentity` 计算并替换，不能用本地路径或在 Pod 中现算；同时把 Secret-backed `ApiKey`、独立生成的唯一 `CredentialIdSha256`、稳定 `ActorSha256`、UTC `NotBeforeUtc`/`ExpiresAtUtc`、可选 `RevokedAtUtc` 与 ConfigMap 中的 role/scope 作为同一个批准 tuple 复核，并确认专用 Header-only 认证和 `CredentialExpiryWarningSeconds=900`；
- OTel endpoint、Namespace/Pod 标签和 Header；
- `AllowedHosts`、Ingress host；
- PVC StorageClass、容量、备份标签；
- 模型 endpoint 及对应 FQDN/egress proxy；
- Docker daemon Service/Endpoint 与证书信任链；
- Worker ConfigMap 中故意非法的 `REPLACE_WITH_STABLE_CONTROLLER_INSTANCE_ID`：替换为 1–63 字符、首尾为小写 ASCII 字母/数字、中间仅含小写字母、数字、`.`、`_`、`-` 的稳定 `AgentExecution__DockerInstanceId`。同一 durable journal/deployment 的所有 replicas 必须相同，共享 daemon 的独立 deployment 必须不同；禁止 Pod UID/name、进程 ID 和每次 rollout 变化的值。
- Worker ConfigMap 中故意为空的 `AgentExecution__DockerExpectedDaemonId`：在受信 mTLS endpoint 上读取、JSON 解码后，以 YAML 字符串精确写入目标 Engine ID；未替换时 Production Worker 必须 fail-fast。不要用首次启动的实际值自动回填，也不要把 JSON 双引号包含在配置值中。

### 7.2 静态和准入检查

```bash
python tools/ci/verify_kubernetes_schema_bundle.py --repository-root . \
  --evidence-output artifacts/kubernetes/kubernetes-schema-bundle.json
kubectl kustomize deploy/kubernetes > rendered.yaml
kubeconform -strict -summary -kubernetes-version 1.36.0 \
  -schema-location "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/{{.ResourceKind}}{{.KindSuffix}}.json" \
  rendered.yaml
kubeconform -strict -summary -kubernetes-version 1.36.0 \
  -schema-location "tools/ci/kubernetes-json-schema/v1.36.0-standalone-strict/{{.ResourceKind}}{{.KindSuffix}}.json" \
  deploy/kubernetes/secret.example.yaml \
  deploy/kubernetes/sql-migration-job.yaml
kube-linter lint rendered.yaml deploy/kubernetes/sql-migration-job.yaml
kubectl apply --dry-run=server -f rendered.yaml
```

再执行镜像策略、签名、Pod Security、NetworkPolicy 和 Secret 准入检查。

仓库内的 `.github/workflows/production-ci.yml` 是默认生产门禁：

- GitHub Actions 与上传组件固定到不可变 commit；
- SQL Server service image 固定 digest，且设置 `CODING_AGENT_REQUIRE_SQL_TESTS=true`，缺少真实 SQL 连接时测试必须失败，禁止把 `if (!database.IsAvailable) return` 当作通过；
- 13 个 solution project 均提交 `packages.lock.json`，restore 使用 `--locked-mode`；format verify 发生在 build 前；Release build 使用 `-warnaserror`，NuGet 直接/传递依赖漏洞报告由脚本解析并阻断；
- 构建真实生产镜像，使用 checksum-pinned Trivy 扫描仓库与镜像的 HIGH/CRITICAL 可修复问题；
- 生成 CycloneDX SBOM、NuGet audit 和 image inspect 证据并上传。

Tag/manual 发布使用 `.github/workflows/release-image.yml`。quality gate 在 checkout 前要求 ref 是受保护的 `vMAJOR.MINOR.PATCH[-prerelease]` SemVer tag；包含 build metadata (`+...`)、超过 OCI tag 128 字符上限、普通 branch manual dispatch 或未受 ruleset 保护的 tag 都必须失败。发布依赖固定为 `quality-gate -> publish -> pushed-sandbox-production-gate -> sign -> promote`。quality job 只有 `contents: read`；publish job 才有 registry write且没有 OIDC；Buildx CLI 固定为 `v0.36.1`，`docker-container` driver 的 BuildKit 固定为 `moby/buildkit:v0.32.2@sha256:28a898719c18a33f4e8000685287fa36fd0dd9560c6440227d3a732d79bb41d8`。checkout 后必须验证 `HEAD == GITHUB_SHA`，从 commit `%ct` 生成 `SOURCE_DATE_EPOCH` 与 canonical UTC created 时间。primary builder 先以 `push-by-digest=true,name-canonical=true,rewrite-timestamp=true,oci-mediatypes=true,compatibility-version=30` 推送未打正式 tag、未生成默认 attestation 的 app/sandbox candidate；随后使用名称不同但 Buildx/BuildKit pin 与 driver 配置完全相同的第二个 builder，以完全相同的 build inputs 和 `no-cache: true` 重建两张镜像。两张镜像的 Ubuntu 包安装还必须传入固定 `UBUNTU_SNAPSHOT=20260819T000000Z`、基础镜像原始 `ubuntu.sources` SHA-256 以及 `ca-certificates=20260601~24.04.1`、`git=1:2.43.0-1ubuntu7.3`、`util-linux=2.39.3-9ubuntu6.5`；安装器只保留 `noble`/`noble-updates`/`noble-security main`，不关闭签名、日期或 `Valid-Until` 校验，并在镜像内生成 `/usr/share/coding-agent/manifests/ubuntu-packages.tsv`。registry identity 通过后、Trivy 扫描前，publish job 必须从 app/sandbox exact pushed digest 提取该文件并运行两次 `validate_ubuntu_package_manifest.py`；`coding-agent-build-reproducibility/v2` 和 `coding-agent-published-image-subjects/v4` 同时绑定 snapshot、source hash、requested packages 与校验策略。`coding-agent-build-reproducibility/v2` 记录两个 builder、primary/rebuild digest、no-cache policy 与比较范围；只有 app/sandbox digest 均相等，`coding-agent-published-image-subjects/v4` 才记录通过后的 builder/source/equality evidence并进入 exact registry digest inspect/scan。任何 builder identity、digest shape 或 equality 失败都先于扫描、签名和 promotion fail closed。pushed gate 以只读 registry 权限拉取并验证 exact sandbox digest，在移除 registry credential 后运行 mandatory Docker lifecycle。sign job 不 checkout repository，只消费已扫描且通过 Gate 的 immutable digest，单独获得 `id-token: write`/`attestations: write`：为 app/sandbox 生成 SLSA provenance 与 CycloneDX SBOM，使用 SHA-256 固定的 GitHub CLI `2.97.0`，分别以 `gh attestation verify --bundle` 和 `--bundle-from-oci` 验证当前 bundle 与 registry OCI bundle，绑定 signer workflow、source ref、source commit 并拒绝 self-hosted signer，然后通过固定 action commit且显式选择 Cosign `v3.1.3` 的 installer 执行 GitHub OIDC keyless 签名及 issuer/identity verify。promote job 只有 `packages: write`，必须在 sign 成功后从 exact `image@digest` 使用 `imagetools create --prefer-index=false` 创建 SemVer/SHA tag。创建前先用 `github.token` 向 GHCR 换取仅含 `repository:<name>:pull` scope 的 bearer token，并对 app/sandbox 四个目标 tag 发 authenticated manifest `HEAD`：`404` 是唯一“未存在”结果；`200` 必须返回唯一规范的 `Docker-Content-Digest` 且等于 gated digest，才允许幂等重跑；认证/授权、限流、服务端、transport、header shape 或 digest mismatch 均在三次有界重试后 fail closed。四项预检全部成功后才允许第一次 tag write，写后仍逐 tag 核对 manifest digest。部署说明继续只推荐 digest reference。两个 quality job 还必须在 Ubuntu snapshot contract 前依次运行 `bash tools/ci/lint_github_actions.sh .` 与 `bash tools/ci/lint_shell_scripts.sh .`。前者下载 actionlint `1.7.12`，固定 Linux amd64 SHA-256 `8aca8db96f1b94770f1b0d72b6dddcb1ebb8123cb3712530b08cc387b349a3d8` 与 Windows amd64 SHA-256 `6e7241b51e6817ea6a047693d8e6fed13b31819c9a0dd6c5a726e1592d22f6e9`，要求 HTTPS/TLS 1.2、临时目录与 checksum verify，确定性枚举 `.github/workflows`，拒绝 workflow 目录 symlink、未知非 YAML entry、空文件、CR bytes 与 `.github/actionlint.yaml`/`.github/actionlint.yml`，并显式使用 `-shellcheck=`、`-pyflakes=` 禁止 ambient executable 改变 lint 语义。后者下载 ShellCheck `0.11.0` 的固定 Linux x86_64 archive、校验 SHA-256、拒绝 CR bytes、执行 `bash -n` 和 warning 级 ShellCheck；`.gitattributes` 固定 `*.sh` 为 LF。Python mutation validator 与 C# repository contract 锁定 actionlint -> ShellCheck -> Kubernetes Gate 的命令和顺序以及 job 集合、dependency、最小权限、验证/签名/提升顺序、tag 防覆盖预检和第三方 Action immutable commit pin。

该预检只减少“正常重跑误覆盖已有 release tag”的风险，不提供 registry 原子 compare-and-swap：preflight 与 `imagetools create` 之间仍有 TOCTOU，两个 image 的 tag promotion 也不是跨 repository 事务。若目标 registry 提供服务端 immutable-tag policy，生产必须优先启用，并把 policy/permission drift 纳入审计；无论是否支持，都应将 `packages: write` 只授予 release workflow、限制并发发布、保留 post-write digest verify，并让 Kubernetes/部署清单只消费 `image@sha256:...`。`release-promotion/v2` evidence 会保留四项 preflight 的 `absent|already-target`、HTTP status、observed digest 与 attempts，但这些 artifact 仍不是 registry server-side audit log。

本地没有 SQL Server 时，SQL 集成测试仍可选择性跳过；**合并保护必须要求 `production-ci` 成功**，不能以本地的跳过结果替代 CI 证据。真实 branch/tag protection、environment approval、GHCR untagged push-by-digest 与 package permission、digest-pinned BuildKit pull、Ubuntu Snapshot 网络构建和 exact-digest package manifest 提取、工作流中两个全新 builder 的无缓存 output digest equality、OIDC claims、GitHub attestation 的当前/OCI bundle 验证、Cosign/Rekor、post-sign tag promotion、tag digest equality 和回滚流程仍须在 GitHub 托管环境验收；actionlint、Python/C# 文本合同或本地 skipped 测试不能替代该验收。

### 7.3 顺序

1. 创建 Namespace、ServiceAccount、ConfigMap、PVC、Service、NetworkPolicy；
2. 由 Secret 平台创建 API/Worker/migration/Docker TLS 四个凭据 Secret；
3. 由受保护 release automation 创建只含四个公开验证文件的 immutable、versioned deployment-route Secret，并确认 API/Worker Deployment 引用同一个 object name；
4. 验证 Docker daemon Endpoint、mTLS 和共享卷同路径；
5. 备份 SQL，执行 migration；
6. 应用 Kustomize base；
7. 等待 API 2/2 ready；
8. 等待 Worker 1/1 ready，并观察 lease heartbeat；
9. 验证 API 无 Docker/OpenAI env、无 `/workspace` 和 Docker Secret mount；
10. 验证 Worker 业务路径为 `404`，只保留 health；
11. 使用短期、非 Pod-bound 的独立 acceptance token 执行目标集群只读 Gate；以本次 kubeconfig/live target 之外的受保护输入固定 API Server 与 cluster CA，验证 strict static-JWT kubeconfig、private snapshot/cleanup、effective subject/groups/JTI、required/forbidden RBAC、Namespace UID、OCI digest、完整 ConfigMap data digest、受保护 release-rendered NetworkPolicy spec digest、rollout/EndpointSlice/PDB/Warning Event/health，并把 cleanup 后发布的 schema v8 evidence、三套 TLS Secret binding、materializer init runtime status 与 release OIDC provenance 写入受保护 artifact；
12. 撤销 acceptance token；若 operations RBAC 是临时资源，记录并删除；
13. 提交只读 canary job，确认 API 冻结的 deployment route 与 Worker admission route exact 相同，再完成审批、执行、审计和清理全链路；
14. 执行 Docker、模型、SQL、OTLP synthetic。

```bash
NS=coding-agent-system
kubectl apply -k deploy/kubernetes
kubectl -n "$NS" rollout status deployment/coding-agent-api --timeout=15m
kubectl -n "$NS" rollout status deployment/coding-agent-worker --timeout=15m
kubectl -n "$NS" get deploy,pod,svc,pdb,networkpolicy
```

## 8. 扩缩容

### 8.1 API

API 默认 2 副本，可水平扩容 SQL job API。扩容前确认：

- API 角色不会启动 Worker；
- 所有 job mutation 都经过 SQL 和幂等键；
- SQL Conversation Store 已通过跨 Pod 并发序号与增量读取验证；
- Ingress 的超时、SSE、粘性策略已验证；
- API rate limit 是按 Pod 还是全局已纳入容量设计。

```bash
kubectl -n coding-agent-system scale deployment/coding-agent-api --replicas=3
```

### 8.2 Worker

Worker 默认 1 副本。扩到 2 个或更多前，验证 SQL lease/fencing、共享 workspace 隔离、Docker daemon 容量、SQL Conversation Store 延迟/阻塞和模型配额。每 Pod 默认 `MaxConcurrentJobs=1`，总并发近似 Worker 副本数。

```bash
kubectl -n coding-agent-system scale deployment/coding-agent-worker --replicas=2
```

缩容 Worker 必须先停止新提交或进入维护模式。删除 Pod 后应用会停止新 claim，并给已接纳执行最多 120 秒完成；观察 `coding_agent.worker.draining`、`coding_agent.worker.active_jobs` 和 `coding_agent.worker.drain.duration`。`coding_agent.worker.active_jobs{worker.kind=run|decision}` 与 `coding_agent.worker.draining` 都是 `ObservableGauge<long>`，其中 `worker.kind` 只允许 `run|decision`；`coding_agent.worker.drain.forced` 是 counter，`coding_agent.worker.drain.duration` 是 histogram。listener/exporter、forced counter/histogram 记录或相关日志失败都属于 best-effort telemetry，不得影响 admission、execution ownership、deadline 后 cancellation 或 drain。两项 current gauge 在进程重启后归零，聚合和验收必须保留资源属性 `service.instance.id`，不能把归零解释为自然排空。若 `coding_agent.worker.drain.forced` 增长，确认普通 run 已 fenced requeue、审批 decision 已进入 recovery，而不是直接删除 SQL lease 或改 fencing token。

### 8.3 SQL durable projection 容量与 soak Gate

SQL 模式下 `_jobs` 只是活动执行/短期读取 projection；历史终态由 SQL `LoadJobAsync`/event paging 提供 authority。无 lease 终态在返回 snapshot 后精确驱逐，成功 fenced commit 释放 lease 后同样驱逐；明确 `SaveLeasedAsync=false` 的 loser 在清 lease 前从 cache 移除。带 lease 且写入结果未知的 terminal 不能为降低内存而强行删除，它必须继续走 authority read/fencing reconciliation。File/local 模式不适用该策略。

正式扩容或发布前，在与生产相同 SQL edition、连接池、索引、OTLP exporter 和 Pod resource limit 下执行至少数小时 soak：

1. 预置足够大的终态历史，并以受控速率执行随机 Job GET、幂等 replay、SSE reconnect 与 cancellation/decision reconcile；
2. 同时运行多个 API 与至少两个 Worker，注入 lease takeover、`SaveLeasedAsync=false`、Worker/Pod 强杀和 SQL 短暂不可用；
3. 按 `service.instance.id` 记录 working set、managed heap、Gen 2/LOH、GC pause、CPU、restart/OOM、SQL QPS/连接池/阻塞，以及 Job GET/Event page p50/p95/p99；
4. 观察 `coding_agent.job_cache.terminal_evictions{reason}`。`store-read` 随历史 GET 增长是预期回收；`lease-rejected` 必须与 `coding_agent.leases.lost`、fencing token 和 takeover 日志一致。长期为零只有在没有终态读取/提交时才正常；异常暴增应排查客户端轮询/重放、Ingress retry 和 SQL read latency；
5. 证明 working set 在稳定负载下达到平台，而不是随“已读取终态 Job 总数”单调增长，并为每 Pod 资源 request/limit、HPA 指标、SQL 容量和告警阈值形成签字基线。

仓库 deterministic tests、fake store、静态清单和 skipped SQL 用例都不能替代该 Gate。若没有真实 SQL/多 Pod/故障注入与长时间曲线，只能记录为“实现已回归”，不得标记“容量生产验收通过”。

## 9. 发布升级与回滚

### 9.1 升级

采用 expand/migrate/deploy/contract：

1. 记录旧镜像 digest、ConfigMap/Secret 版本和数据库备份；
2. 暂停新提交，等待不可中断副作用和审批阶段稳定；
3. 先执行向后兼容 migration；
4. 若 release route 变化，先创建新的 immutable、versioned deployment-route Secret，固定 evidence/signature/trust-bundle/replay-manifest raw bytes与 pins，再同步 patch API/Worker Pod template；禁止原地覆盖旧对象或只重启一侧；
5. 分别更新 API、Worker 镜像 digest；
6. API 使用 `maxSurge=1/maxUnavailable=0`，保持至少两个旧/新混合副本中的可用实例；
7. Worker Deployment 固定使用 `strategy.type=Recreate`，旧/新 Worker 不得重叠；保持提交冻结，等待旧 Worker drain 并确认旧 Pod 全部终止后再启动新版本。SQL lease/fencing 仍必须生效，但不能为旧 Docker environment descriptor/lifecycle contract 或其他 replay-contract 混跑提供安全性；`AgentExecution__DockerInstanceId` 在兼容升级中保持不变；
8. 若此次切换 `SourceMutationLock` 的 `Path`/`Explicit` 模式，必须先把 Worker 缩到 0，确认没有 `Running`、`ApprovalIntegrating` 或 `Rejecting`，并保持入口冻结；
9. 使用只读 SQL 身份运行 `CodingAgent.SourceIdentityPreflight`。只有 exit code `0` 才可继续；exit code `3` 表示仍有 legacy/non-terminal blocker，exit code `4` 表示本次检查没有完成，两者都必须中止升级；
10. 对 source-identity blocker 逐个完成、拒绝或隔离，依据受信源码注册表处理；禁止直接改 SQL `Payload`、checkpoint、状态、lease 或 fencing token，再重复预检直到 exit code `0`；
11. 若 completion-result reader/writer、canonical JSON 或 semantic validation 合同变化，继续保持入口冻结和 Worker=0，使用独立 SELECT-only SQL identity 运行 `CodingAgent.DeveloperSessionResultPreflight`；exit code 只有 `0` 才允许继续，`3` blocker 或 `4` incomplete scan 都必须中止升级；
12. 使用目标 production image 内的 `CodingAgent.ReplayContractPreflight` 和 reviewed manifest 扫描七张 durable 表（含 `AgentJobs`、`AgentLlmOperations` 与 `AgentDeveloperSessionCheckpoints`），并 aggregate-only 扫描 `AgentLlmOperations` 的状态 `0`–`3`，对五个 production LLM contracts 的 `ActionType/HandlerVersion/ResponseContractId/ResponseContractVersion/ParserVersion/ValidatorVersion` 六元组 exact match；除 `--target-artifact-root /app` 外，必须完整传入八项 target-environment admission：absolute attestation path、evidence raw-byte SHA-256、exact image digest、absolute detached-signature path、absolute trust-bundle path、trust-bundle raw-byte SHA-256、minimum attestation sequence 与 minimum trust-bundle sequence。admission 从目标部署 bytes 重算 writer identity，并把 exact image、canonical target descriptor、reviewed manifest 与 target writer artifact 四方绑定；schema `1`、unsigned 或 partial input 全部 fail closed。工具验证 run-attempt、prepare、dispatch、observation provenance、schema-2 command execution/target envelope 与 active Developer tool-session contract，并对 missing、partial/invalid、unsupported、unexpected、target mismatch、target trust 或 compatibility denial fail closed；报告不输出 writer/environment/target/catalog/policy/trust digest、path、signature、公钥、key ID 或 attestation ID。可选 compatibility policy 仍必须完整提供七项。即使两条签名信任链、exact Docker command tuple、deployment-level signed target admission 与 in-process Developer tool-session contract 有效，remote MCP/authenticated provider server/session identity、具体 workload/Pod/container instance lifecycle/capture runtime evidence与独立 durable anti-rollback 仍不足；deployment-level exact route 已由 signed attestation raw bytes digest、API Job freeze 与 Worker exact-route claim 闭合，因此必须确认 run/node/action active record 全为零。只有 exit code `0` 才可继续，`2/3/4` 均保持冻结；
13. 在受信、隔离的 benchmark runner 上，对目标 commit、镜像、模型配置和 reviewed suite 执行版本化固定任务 Evaluation Gate；只有 exit code `0` 才可继续，且必须先把 suite、完整 Job set、evidence 和 runner provenance 写入不可变发布记录；
14. 一次性部署单一兼容版本，再分别检查 rollout、角色负向测试、SQL lease、Docker synthetic、稳定 identity 跨节点互斥和审计事件；
15. 恢复提交；
16. contract schema 必须在旧版本彻底不可回滚后单独执行。

> **durable command replay-contract gate**：`command-execution-environment/host/v5|docker/v9`、environment fingerprint schema `2`、`dotnet-tool-command/v3`、durable command schema `8`/target schema `6` 与 durable command node contract `v5`/schema `5` 不能与旧 descriptor、target、execution envelope、`dotnet-tool-command/v2` 或 node v1-v4 Worker 混跑。Docker v11 绑定 stable instance、daemon pin、settlement/log/capture identity和 explicit-mTLS client-profile digest/flag tuple；每个 Docker 调用用显式全局参数与空进程环境，镜像内固定只读空 CLI config directory阻断 context/config/credential-helper/proxy fallback。Docker v7 + durable schema `4` + target v2、Docker v8 + durable schema `5` + target v3仅允许 terminal historical/read-only；Host v3/v4 同样只读，active legacy replay fail closed。Host v5绑定 `ClearInheritedEnvironment`、working-directory identity 与相同 settlement policy；`git-hardened/v1`先清空 Worker继承环境再应用 exact reviewed dictionary。container/result-volume lifecycle contract独立为 `command-execution/docker/v5`。升级 descriptor/target/execution/lifecycle、修改 Docker client profile、application/sandbox image、instance/daemon pin、默认 timeout、每流 output cap、log/capture policy前必须冻结提交、drain Worker到0、确认没有旧 `Prepared/Dispatched/Observed` command operation；不能确认时保留隔离的兼容 recovery Worker或隔离 Job，禁止旧新 Worker竞争同一 journal。endpoint/path digest与daemon ID pin不等价于证书或远端 daemon身份链；真实证书SAN、CA provenance、远端证书与轮换必须由外部控制面验收。

> **durable file replay-contract gate**：Developer 候选仍使用 `durable-file-node/v1`、`file-result-receipt/v1`；正式源码集成的 patch-set 使用 comparison-aware schema/receipt v2、合并后的逐文件 manifest 和父 patch completion barrier。不能让仍会直接写文件的旧 Worker 与新 Worker 处理同一批在途 Developer session 或 source-integration operation。升级前冻结提交并 drain Worker 到 0，确认不存在旧代码可继续执行的半完成 mutation。新 Worker 只能接管 frozen contract 一致的 `file/*` operation：apply 前做全 affected-set preflight，apply 使用 BOM-aware text before/exact-byte after，rollback 使用 exact-byte before/BOM-aware text after，部分 apply/rollback 按 receipt 接管；input drift、receipt drift、ambiguous state 一律 fail closed。journal receipt 不保存源码或明文路径，运维流程不得为了排障破坏该边界。lease/fencing 检查与宿主 OS 的原子 rename/delete 不是同一事务，仍存在必须通过单写 ownership、恢复校验和故障演练约束的窄竞态。

> **Developer completion-result schema gate**：新 Worker 只写 schema v2 lossless canonical result，但会读取语义自洽的 legacy normalized v1。发布前冻结提交并 drain 旧 Worker 到 0；在 staging/预发布环境用目标版本 reader 对既有 `AgentDeveloperSessionResults` 做只读全量兼容性检查，至少覆盖 schema、canonical bytes、payload/envelope hash、operation/content state、original-content hash 与 portable path。任何 v1 row 因历史 CRLF/Unicode 归一化而与 `OriginalContentHash` 不一致时都必须阻断 rollout 或隔离对应 Job 进入人工恢复；禁止 UPDATE/DELETE result、禁止重新计算 hash 后伪装成原始 evidence，也禁止让旧 v1 writer 在 rollout 中继续完成新 session。仓库已提供 `CodingAgent.DeveloperSessionResultPreflight` 自动执行该全量只读 Gate；但当前开发环境没有真实 SQL Server，现有实现、fake-source 测试和静态查询合同不能替代 staging/生产的零 skip 执行、实际计划、锁、断连和权限验收。

> **durable replay metadata gate**：reviewed manifest `coding-agent-worker-v1.json` 固定 orchestrator/Worker/journal/node/action/observation exact tuple。schema v2 已冻结 nullable `ExpectedReceiptSchemaVersion`；legacy `NULL` 产生 `MissingExpectedReceiptContract`，不得伪 backfill。writer artifact identity schema v1 现已覆盖 run-attempt、operation prepare/dispatch 与 observation provenance；所有 nullable pair 都保留 legacy unknown，完整 CHECK 分支显式要求双方 `IS NOT NULL` 以封闭 `CHECK UNKNOWN`。runtime 与 Replay Preflight 共用结构化 evaluator；exact identity 或 directional/phase-scoped/target-bound/time-bounded signed reviewed grant 才兼容。Replay deployment admission 强制从 `--target-artifact-root /app` bytes 重新计算 target identity；跨 artifact 时必须完整提供 policy/signature/trust-bundle paths、policy/trust-bundle lowercase SHA-256 pins 与两个 positive sequence floors。admission 验证 detached ECDSA P-256/SHA-256 IEEE-P1363 signature、SPKI key ID、bundle/key validity、key/policy revocation和 sequence floors；bounded double read、strict JSON、reparse/read-drift rejection 全部 fail closed。runtime 只持 public SPKI，private key 仅在 offline/release signing boundary。报告不输出 writer/policy/trust digest、path、signature、公钥或 key ID。process/command 已持久化并校验 independent execution envelope，production manifest 也锁定 exact Docker tuple。`AgentDeveloperSessionCheckpoints` 已增加 nullable tool-session schema/protocol/provider/catalog-digest 四元组和 trusted CHECK；新 checkpoint 必须写 current exact in-process contract，legacy 全 `NULL` 不回填，partial/invalid/unsupported fail closed，Completed legacy patch 只读恢复而 active legacy 不得执行工具。Replay 新增 `MissingDeveloperToolSessionContract`、`PartialDeveloperToolSessionContract`、`InvalidDeveloperToolSessionContract`、`UnsupportedDeveloperToolSessionContract` 四类 aggregate issue，且不输出 catalog digest。target-environment 的独立签名 attestation 已完成；其 raw attestation bytes SHA-256 现在是 schema-1 deployment route。API 创建 SQL Job 时冻结该 route，Worker 的 claim SQL 只领取 exact-route 相同 Job；历史 route 双 `NULL` 保持 unknown、不回填且不可领取。Replay 通过 `AgentRunAttempts.JobId -> AgentJobs` 聚合 route，分类 `MissingDeploymentRouteIdentity`、`PartialDeploymentRouteIdentity`、`InvalidDeploymentRouteIdentity` 与 `DeploymentRouteMismatch`，报告不输出 route digest。该闭环只证明 deployment-level routing；remote MCP/authenticated provider server/session identity、具体 workload/Pod/container instance lifecycle/capture runtime evidence与 durable anti-rollback 尚未完成，任何 active run/node/action 仍无条件报告 `ActiveRunCompatibilityUnprovable`。该 issue 的 count 是 run + node + action 扫描记录总量，不是 unique run 数。升级只能在旧 Worker 全 drain、active records 为零后继续；不能通过直接修改 status、lease、fencing token、expected/actual receipt、writer digest 或删除 row 制造通过结果。详见 `docs/replay-contract-preflight.md`。

SQL 预检命令（连接串只从环境变量读取，不放入 shell history）：

```bash
export CODING_AGENT_SQL_PREFLIGHT_CONNECTION='<read-only SQL connection>'
dotnet /opt/coding-agent/tools/source-identity-preflight/CodingAgent.SourceIdentityPreflight.dll \
  --provider sqlserver \
  --connection-string-env CODING_AGENT_SQL_PREFLIGHT_CONNECTION \
  --timeout-seconds 30 \
  --json

export CODING_AGENT_DEVELOPER_RESULT_PREFLIGHT_CONNECTION='<SELECT-only SQL connection>'
dotnet /opt/coding-agent/tools/developer-session-result-preflight/CodingAgent.DeveloperSessionResultPreflight.dll \
  --connection-string-env CODING_AGENT_DEVELOPER_RESULT_PREFLIGHT_CONNECTION \
  --timeout-seconds 600 \
  --json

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
  --json
code=$?
```

source-identity 工具只读取 `agent.AgentJobs`；completion-result 工具在一个 `Serializable` transaction 中流式读取 `agent.AgentDeveloperSessionCheckpoints/Results`，并会把不超过 4,000,000 SQL bytes 的私有 patch payload 载入进程做语义校验；replay 工具在单个 `Serializable` transaction 中只聚合读取 `agent.AgentJobs`、`agent.AgentRunAttempts`、`agent.AgentNodeExecutions`、`agent.AgentActionOperations`、`agent.AgentActionObservations`、`agent.AgentDeveloperSessionCheckpoints`；route 通过 `AgentRunAttempts.JobId -> AgentJobs` 读取。三者都不写数据库；replay 报告还明确排除 durable ID、key、path、command、payload、receipt、writer/environment/catalog digest、SessionId、lease、连接串与 SQL 异常正文。`Serializable` 可能阻塞 writer，因此必须持续保持提交冻结和 Worker=0。`ApplicationIntent=ReadOnly` 不是权限边界：DBA 仍必须为各临时身份只授予所需对象级 `SELECT`，执行后立即撤销/轮换凭据。Replay 执行必须保存 manifest raw bytes/SHA-256、target attestation/signature/trust-bundle raw bytes、evidence/trust-bundle pins、外部 sequence floors 的控制面版本、目标 image digest、完整报告/exit code 与 runner/OIDC provenance；失败重跑必须保留全部 attempts，禁止只挑最佳结果。运行期间不得恢复 API 提交或 Worker，否则检查结果会在切换前失效。fake-source/静态测试或本地 skipped SQL test 也不能代替真实 SQL 验收。

不要一次同时改应用 digest、sandbox digest、SQL schema、NetworkPolicy 和证书。

### 9.2 发布前固定任务 Evaluation Gate

`CodingAgent.Evaluation` 的 legacy summary 只用于观察，不能作为发布 Gate。正式候选必须由受信 CI 控制面在隔离 runner 上运行 reviewed suite 和受信 publisher 生成的内容寻址 fixture registry；suite task、fixture bundle/object version、目标代码、Worker/sandbox 镜像、provider/model ID 和影响采样的参数必须在运行前冻结。Fixture root 必须只读，Job 目录必须是该次运行的完整、只写一次输入，禁止删除失败任务、重复运行后只挑最好结果，或从生产历史事后拼接。Gate 对 suite、registry、fixture 与每个 Job 使用 Windows/Linux native no-follow stable reader并拒绝 hardlink；Fixture root 在 registry 读取前固定 canonical non-link 的 Fixture-root native identity，并在 registry、递归枚举、逐文件稳定读、最终复读和终末枚举前后重新核对，root rename/replacement 即使文件树未变也阻断；Job root 在首次枚举前固定 canonical non-link 的 Job-root native identity，并在枚举、逐文件稳定读、最终复读和终末枚举前后重新核对，目录 rename/replacement 即使保留同名同 bytes 文件也阻断；Job 首轮读取后还会复查 exact set、逐文件 identity/length/SHA-256 和终末集合，suite 会在 fixture/Job 验证后重读。Evidence parent 必须是 canonical non-link 目录，输出路径必须按 run/attempt 唯一；publisher 采用 `CreateNew` staging、`WriteThrough`/flush-to-disk、no-replace move 和发布后 stable reread，已有或竞态目标保持不变并以 code `5` 阻断（attempt-unique、never-overwrite）。suite、registry、fixture root、Job root 与 evidence 必须满足工具的非重叠路径合同：

```bash
set +e
dotnet /opt/coding-agent/tools/evaluation/CodingAgent.Evaluation.dll \
  gate \
  --jobs /work/evaluation/jobs \
  --suite /work/evaluation/reviewed-suite.json \
  --fixture-root /work/evaluation/fixtures \
  --fixture-registry /work/evaluation/reviewed-fixture-registry.json \
  --output /work/evaluation-artifacts/evaluation-evidence.json
code=$?
set -e
```

退出码合同：`0` 表示 exact suite/registry/fixture/Job input 有效且阈值全部通过；`2` 是缺失、重复或未知 CLI 参数；`3` 是 suite/registry/fixture/Job 合同无效、任务或文件缺失/替换/重复/漂移或疑似 cherry-pick；`4` 是输入有效但质量、成本或时延回归；`5` 是读取、写入、权限、取消、不支持的平台、输出目标已存在/竞态出现或其他运行故障。`2/3/4/5` 都必须阻断发布，不得把“工具未完成”降级为通过。确需重跑时，必须保留每次完整尝试、失败 evidence/受控日志和批准理由，创建新的 attempt 目录，不能覆盖旧对象后仅发布成功的一次。

发布记录至少保存并相互绑定：

- 原始 reviewed suite bytes、suite SHA-256、suite ID/version；
- 原始 `coding-agent-evaluation-fixture-registry/v1` bytes、registry SHA-256、registry ID/version、fixture-set commitment、fixture bundle/object version、来源和 publisher provenance；
- verified fixture file/byte count、只读 mount/runtime identity，以及 registry 与现场 bytes 一致的结果；
- 未裁剪 Job set 的不可变对象版本、文件计数和 input SHA-256；
- `coding-agent-evaluation-evidence/v2`；
- 代码 commit、release/runner/Worker/sandbox image digest 与构建 attestation；
- provider/model ID、非秘密采样参数、runner workflow revision、CI OIDC identity 和开始/完成时间；
- artifact retention、访问控制、legal hold/删除责任人。

Registry 和 evidence 自身都不是签名、透明日志、OIDC identity、in-toto/SLSA provenance 或 runner attestation；`SourceIdentity` 也只是声明式绑定。必须由发布系统对上述对象做不可变存储、签名/证明和关联，并证明运行时 Agent 使用的是同一只读 fixture mount。Suite、registry 和原始 Job 快照可能包含敏感信息，不能因为 evidence 做了 metadata-only 最小化就把原始 artifact 公开上传。

当前仓库已提供内容寻址 registry verifier、suite/Job native stable-reader、fixed-set 判定器、evidence attempt-unique/never-overwrite publisher 和合同测试；`production-ci.yml` 还在 `ubuntu-24.04` 的 `test-build-scan` 中设置独立 Evaluation artifact-custody step，精确运行全部 `EvaluationCommandTests`，并要求 Linux symlink/hardlink 能力缺失时失败而不是 skip。该 step 生成固定 TRX，后续 `if: always()` upload 以 commit/run/attempt 唯一 artifact name、`if-no-files-found: error`、`overwrite: false` 和 14 天 retention 保留失败或成功的 attempt-bound 结果。但本机尚未取得该 GitHub-hosted Linux step 的真实执行证据，且仍无受信 benchmark publisher/runner、真实 provider、已批准生产 baseline、macOS 实机矩阵或 WORM artifact backend；workflow 静态合同、本机 Windows hardlink/内容与集合漂移/发布竞态测试、手工 registry/Job JSON 和 summary 都不能勾选这项生产 Gate。完整合同见 `docs/agent-evaluation-gate.md`。

### 9.3 回滚

API 与 Worker 独立回滚：

```bash
NS=coding-agent-system
kubectl -n "$NS" rollout history deployment/coding-agent-api
kubectl -n "$NS" rollout undo deployment/coding-agent-api --to-revision=<revision>
kubectl -n "$NS" rollout status deployment/coding-agent-api --timeout=15m

kubectl -n "$NS" rollout history deployment/coding-agent-worker
kubectl -n "$NS" rollout undo deployment/coding-agent-worker --to-revision=<revision>
kubectl -n "$NS" rollout status deployment/coding-agent-worker --timeout=15m
```

若回滚会改变 `SourceMutationLock` identity mode，同样先冻结提交、drain Worker 到 0、确认无仓库副作用状态并处理不兼容审批 checkpoint；禁止回滚后让 v1/v2 锁 Worker 混跑。若新版本已写入旧版本不识别的数据或执行不向后兼容 DDL，停止应用回滚并进入隔离恢复；Kubernetes rollback 不会撤销 SQL migration、Git 副作用或 Docker 状态。Worker 回滚仍执行 `Recreate`，禁止旧/新 Pod 重叠；不得为“找不到”旧 container 而更换 `DockerInstanceId`。修改 ID 等同 ownership namespace 迁移，新 Worker看不到旧 ID 资源；旧 descriptor/lifecycle 资源也可能缺少当前 instance/contract/log-policy 证据，必须在冻结、Worker=0 条件下逐项处置旧 command operation 与遗留资源，NotFound 不能触发 redispatch。

## 10. 上线 Gate

以下任一失败都阻断生产流量。2026-08-26 本次 OTLP 证书语义策略批次真实重跑 locked restore、`dotnet format --verify-no-changes --no-restore`、Release build `0 warnings / 0 errors`、Unit `1714 passed / 0 failed / 4 skipped`（1718 total）、Integration `1084 passed / 0 failed / 369 skipped`（1453 total）、Python discovery `773 tests ran / 0 failed / 27 skipped`、NuGet direct/transitive vulnerability audit；最新 `ObservabilityTests` 为 `65 passed / 0 skipped / 0 failed`，文档更新后 repository text hygiene 为 `689 files`。reviewed Replay tuple/manifest SHA-256 仍固定为 `openai-transport/v8`、`semantic-kernel-json/v10`、`bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。同日较早批次保留的 Replay、cleanup rollback、submission admission、release pushed-digest、Kubernetes production contracts、production workflow contract `10/10`、target-acceptance `99 tests ran / 11 skipped / 0 failed` 与 Kubernetes `1.36.0` Windows 静态 attempt `local-20260826-otlp-stable-snapshot-01`（terminal `passed`、6-file artifact、kubeconform `22 valid / 0 invalid / 0 errors / 0 skipped`）没有在本次语义策略批次重新执行；actionlint、ShellCheck、独立 `bash -n` 和 direct CLI preflight 也未在本批次重跑。当前主机没有 Docker CLI/daemon，所以 7 个 mandatory Docker durable/runtime-probe 测试均为 skip；其余 Integration/Python skip 主要对应真实 SQL Server与平台依赖。所有 skip、static、mock 或 synthetic 结果都不能计为真实 SQL、Docker、目标 Kubernetes、Collector、企业 PKI、GitHub OIDC/GHCR、KMS/HSM/WORM、多 Worker/RWX、HA/failover、network partition、证书吊销/轮换、长期容量或 RTO/RPO 验收：

本地 Kestrel TCP loopback 已通过生产 `AddAgentObservability` 证明 HTTP/protobuf 与 gRPC 的 traces/metrics Gzip wire framing：包含 `Content-Encoding`/`grpc-encoding`、compressed flag、big-endian compressed length 与解压后的非空 protobuf。该证据不能计为真实 Collector decompression/compatibility、CPU、延迟、容量、queue/retry/backpressure、重启或丢数 Gate。

- [ ] 应用镜像在 `Api`/`Worker` 角色 smoke test 中满足角色契约；
- [ ] API 2/2 ready，Worker 至少 1/1 ready；shared ConfigMap exact 使用 `AgentReadiness__HardDeadlineSeconds=6` 且无 role/workload override，两类 Deployment 的 `/health/ready` 均 exact 使用 `periodSeconds=10`、`timeoutSeconds=7`、`failureThreshold=3`、`successThreshold=1`；在真实 kubelet/CNI/Ingress 下记录 probe p95/p99 与 timeout 分布，并以不合作 check 证明 `5 < 6 < 7 < 10`、deadline 后 503/retained slot/late-result discard/settlement recovery；
- [ ] 目标 OS、目标 temp volume 与目标 Worker 身份已完成 Git profile reaper 故障注入：分别在 root-only partial、完整 root、并发 index turnover 与 cleanup 中点执行进程硬杀/节点重启，下一实例只删除 PID+start-time 明确 stale 且 exact-safe 的当前版本 root；live/unknown/drifted/malformed/reparse/超限树保持并阻断启动，旧版本 namespace 走受控人工处置；
- [ ] Production API 只配置完整 scoped `AgentApi__Credentials__{index}` tuple，legacy `AgentApi__ApiKey`/`AgentApi__ApiKeys__*` 缺失；current/next 使用不同 Key 和 credential ID、相同 tenant/principal owner 与相同受审 scope。以两组 owner 和删减 scope 的 canary 证明：同 owner 轮换可读取/控制既有 Job 与 Conversation 并共享限流/幂等命名空间，跨 owner UUID 统一 `404`，scope 不足为 canonical `403`；浏览器未发送 tenant/principal claim；
- [ ] API Pod 无模型 Key、Docker env/TLS、workspace mount；command-approval operator credential 仅存在于 API role，Worker/shared ConfigMap、Worker Secret 和 Worker Pod 均不含 operator API key、Actor、role、scope、credential window、`CredentialRevocationMode` 或 operator revocation SQL 凭据；
- [ ] Production API ConfigMap exact 包含 `AgentCommandApprovalOperator__CredentialRevocationMode=SqlServer`，API Deployment/Secret/overlay 没有 override，启动负向 canary 已证明 missing、`ConfigurationOnly` 与未知值全部 fail closed；
- [ ] 每个 enabled operator credential 都是完整、唯一且与 Agent API Key 不同的 `{ApiKey, CredentialIdSha256, ActorSha256, Role, ProjectScopeSha256, NotBeforeUtc, ExpiresAtUtc, RevokedAtUtc?}`；credential ID 独立于 Key，operator 只接受专用 Header；legacy `ApiKey`/`ApiKeys`、非法 placeholder、非 UTC/过短/过长窗口、越界撤销、半元组和重复 Key/credential ID 的启动负向测试均 fail closed，同一 Actor 的合法多 binding 测试通过；
- [ ] 每个配置 scope 的 active Approver coverage 在 rollout 前大于 900 秒；以 current/next 至少 900 秒 overlap 验证 actor、authorization digest 与限流 partition 稳定，`/health/ready` 依次演练 `Healthy -> Degraded/503 -> Unhealthy/503`，并证明 next credential 可把 coverage 延长后恢复 `Healthy`；
- [ ] 以 Reader/Denier/Approver canary 验证权限矩阵，以两个不同 scope 验证 list/get/decision exact 隔离；跨 scope UUID 对 detail/grant/deny 均为 `404`，同 scope 但 role 不允许的 action 为 `403`；
- [ ] Worker 无 Agent API Key 和 source-binding HMAC Key，且业务 API 路径不可达；
- [ ] SQL migration 在备份后成功；API/operator SQL identity、Worker runtime identity 与 security-admin identity 分离。权限 canary 已证明 operator 只能执行 `GetAgentCommandApprovalOperatorCredentialRevocations`、security-admin 只能执行 `RevokeAgentCommandApprovalOperatorCredential`、runtime 两者均不可执行，三者均不可直接 SELECT/INSERT/UPDATE/DELETE central ledger；
- [ ] 在真实 SQL Server 和至少两个 API Pod 上写入一个 canary credential 的 central revoke receipt 后，不滚动 Pod 即从 Ingress 外部验证旧 Key 在所有 Pod 上立即返回 `401`；相同 reason/actor exact replay 返回 `AlreadyRevoked=1`，不同 immutable receipt 返回 SQL `51302`，且普通 operator/runtime 身份不能写撤销；
- [ ] 在真实 SQL Server + 多 API Pod 注入 query timeout、连接拒绝、网络分区、主备 failover 与 malformed result/procedure drift，operator 请求稳定返回 `503` + `Retry-After: 1`，`/health/ready` 返回 `503` 且恢复后重新变为 Healthy；不得用 fake source、静态 validator 或 skipped test 代替；
- [ ] 在隔离环境把 central revocation ledger 恢复到低于 API 进程已观察 high-watermark 的状态，验证请求和 readiness fail closed。该 watermark 仅为 process-local baseline，不是外部可信 anti-rollback；事故中不得自动清零状态或通过重启全部 API 规避告警，必须先冻结入口、保全 SQL/备份/审计证据并完成受控恢复；
- [ ] immutable/versioned Secret 中的 `RevokedAtUtc` rollout 仍完成 defense-in-depth 与最终凭据移除演练，但未被错误当作 central revoke 的替代证据；
- [ ] API role 的 8 个 `AgentSubmissionAdmission__*` 配置与批准值 exact match，shared/Worker ConfigMap 和所有 workload 无 override；真实 SQL + 至少两个 API Pod 已注入 query timeout、同步阻塞 source、忽略 cancellation、阻塞 callback、迟到 `Open`、failover 与 Pod kill，证明 5 秒 fail closed、每进程单 physical refresh、settlement 前不重发、迟到结果不发布，并核对 `decisions`、`refresh_delay`、`refresh_abandonments`、`refreshes.active`、`refreshes.abandoned_retained` 五项指标的 instrument 类型、范围、零动态 tag 与告警，逐 `service.instance.id` 观察 `1/0 -> 1/1 -> 0/0`，确认 Pod 重启归零不被误判为远端 SQL 已取消；同时保存真实 `/health/ready` probe latency/timeout 证据；本地 fake source、静态 validator 和 skipped test 未被当作替代证据；
- [ ] 在真实 SQL Server、至少两个 API Pod 和至少一个 Worker 上完成 retry submission 幂等 Gate：同一 parent/request/key 并发并注入 timeout、响应丢失、断连、`KILL SPID`、failover 与 queue saturation，只创建一个 child，恰有一个成功响应为 `Idempotency-Replayed: false`、其余等价响应为 `true`；同 key 跨 parent/request 返回 `409`，非法/多值返回 `400`，queue full 返回 `429 + Retry-After: 30`，admission unavailable 返回 `503`，且 conflict/admission/store/queue failure 不产生伪 ledger、额外 child 或 raw key 落库。`Replayed=true` 未被写成外部副作用 exactly-once；本地 in-memory/file/fake/synthetic 测试未被当作真实 SQL/HA 验收；
- [ ] 真实 SQL + 至少两个 Worker 已确定性注入 durable create/claim race：store 完成 `Created` 持久化但延迟返回，另一 Worker 先 claim 并更新 fenced state，随后 API create continuation 恢复；创建不伪报 JobId collision、不删除已领取状态、只执行一次，读取按 SQL 权威状态收敛；
- [ ] 真实 SQL + 至少两个 Worker 已注入 durable terminal authority race：loser 在 fenced `SaveLeasedAsync` 提交前形成本地 terminal projection，winner 完成 takeover 并提交不同终态；API `GetAsync` 始终只暴露 durable authority，未提交 loser 终态不可见，winner snapshot 最终收敛且旧 Worker 不得继续副作用；
- [ ] 同一真实 SQL 场景还覆盖 durable `Idempotency-Key` replay authority：幂等 ledger 事务返回 `Running` snapshot 后，本地 leased cache 在 fenced persistence 前形成 loser terminal；重复 POST 必须继续返回事务 snapshot，不得因 cache freshness 选择泄漏 `Succeeded`/`Failed`。winner 提交后，replay、`GetAsync` 与 SSE 最终收敛到同一 durable snapshot；相同 key 的 payload hash 冲突仍 fail closed，且测试使用至少两个进程，不以 in-memory store、mock、static 或 skipped 结果代替；
- [ ] release API-surface contract 证明 `AgentJobManager` 不公开同步 `Get`/`GetEvents`，Controller 查询/SSE 仅调用 `GetAsync`/`GetEventsAsync`；不得为诊断、兼容或性能重新暴露 process-local cache read，从而绕过 SQL authority、fenced terminal reload 或 store event paging；
- [ ] SQL CIDR、OTLP 标签、Ingress 标签已按集群定制；
- [ ] release-rendered 与 live shared ConfigMap 都精确为 `OpenTelemetry__Otlp__Endpoint=https://otel-collector.observability.svc.cluster.local:4317`、`OpenTelemetry__Otlp__AllowInsecureEndpoint=false`、`OpenTelemetry__Otlp__Compression=None`、`OpenTelemetry__Otlp__MetricTemporalityPreference=Cumulative` 与 `OpenTelemetry__Otlp__MetricDefaultHistogramAggregation=ExplicitBucketHistogram`；API/Worker role ConfigMap、API/Worker/migration/submission-operation workload 无 override；API/Worker 仅有各自 Secret-backed `OpenTelemetry__Otlp__Headers`，其他对象无该键；全部 ConfigMap/workload 无标准 OTLP endpoint/headers/protocol/timeout/insecure/certificate/client-certificate/client-key、通用/per-signal compression 和两项标准 metric reader shadow 变量；已执行 HTTP、insecure opt-in、compression 冲突/未知、forbidden shadow transport/TLS/mTLS 变量、header `%2C`/`%3D`、CRLF/NUL、duplicate/reserved/oversize、非 snake-case reader 环境值、Production `Delta` 与 `Base2ExponentialBucketHistogram` 的负向启动 canary并确认 fail closed，且诊断未泄漏 header value；
- [ ] 真实 API/Worker Pod 到 Collector 的 HTTPS handshake 已验证系统/企业 CA、证书链、SAN 与 endpoint hostname、有效期、轮换、失败告警和 Collector TLS 配置；若平台要求 mTLS，已通过受审 secret materialization/exporter wiring 另行验证客户端身份、私钥权限与轮换，未用隐藏 OTLP 环境变量绕过应用合同。真实 Collector auth 已证明 API/Worker header 上 wire、未授权和已撤销旧值被拒绝、rotation 重叠窗口无丢数且日志无 value 泄漏。正式 `Compression=None` 已从真实 exporter/Collector 证据确认；未来若切换 `Gzip`，已分别验证三类 signal 的 CPU、延迟、payload、decompression、queue/retry/backpressure 和丢数。本地 Kestrel loopback 已证明当前 SDK exporter 的 header delivery 与 HTTP/protobuf、gRPC Gzip framing/decompression；但未把该结果或 option mapping、SDK reflection、Secret reference、`AllowInsecureEndpoint=false` 当作真实 Collector acceptance/decompression、CPU/延迟/容量、pinning、revocation、mTLS 或 handshake 已通过的证明；
- [ ] 真实 Collector/backend 已验证 cumulative counter/histogram 的进程 restart、`service.instance.id` 切换、滚动更新、Collector restart、queue/retry/backpressure、丢数与 staleness/reset 语义；实际 dashboard/query 已核对 `rate`/`increase` 和多副本聚合。已证明 admission histogram 继续导出受审 explicit buckets并保留 5 秒 timeout 附近分辨率；任何 View override 都按 View > Advice 优先级重新验收，且未被误当作 reader temporality override。Collector/backend 对 exponential histogram 的支持另行现场 inventory，本地 exporter、validator、HTTP loopback/static/mutation green 未被计为该现场 Gate；
- [ ] Docker daemon 只接受 Worker mTLS，应用与 daemon 看到同一卷同一路径；
- [ ] durable command 使用 exact `command://{OperationId}`、`codingagent-op-{instanceToken24}-{operationId32}` / `codingagent-cache-{instanceToken24}-{workspaceHash24}` 名称，以及 exact managed/instance/contract/workspace/operation/deadline labels；durable create 无 `--rm`，container `inspect` 显示 exact `local`/`2m`/`1` log policy。daemon logs 只作有界诊断，不作为 receipt；
- [ ] 真实 Docker daemon 已对 exact pushed sandbox digest 注入 client crash/disconnect、daemon restart/image prune、Worker takeover、running/exited/dead、container/result-volume expiry/removal或篡改、capture supervisor failure、artifact reader failure、cleanup interruption、mTLS/network failure、timeout/cancellation 与 CLI 125/126/127；已证明 Running 不重发，Exited/dead 只凭 verified result-volume artifact形成 Completed/Failed logical result，daemon logs 从不作为 receipt，capture supervisor failure 与 artifact/identity 冲突进入 `ManualRecovery`，Verified cleanup 和同 instance/workspace orphan result-volume cleanup可验证。fake runner、静态合同、skip 或本地 pre-push image 未被当作验收；
- [ ] 真实受保护 release tag 已在 GitHub-hosted runner/GHCR 完成整链演练：pre-gate registry 中只有 untagged digest candidate；两个 setup-buildx step 均实际拉取已批准的 BuildKit index digest，runner 报告的 BuildKit 版本/commit 与批准记录一致；同一 source commit 在两个全新 builder/cache 环境构建两次时 app/sandbox digest 分别完全一致，`SOURCE_DATE_EPOCH`、created、`rewrite-timestamp`、OCI media type 与 compatibility-version evidence 可核验；Buildx output digest 可被 exact pull/inspect/scan；sandbox Gate 六项 mandatory lifecycle 零 skip；四份 GitHub attestation 当前 bundle 与 registry OCI bundle均按 workflow/ref/commit/predicate 验证；Cosign/Rekor 验证通过；SemVer/SHA tag 仅在 sign 后提升；四个 authenticated tag preflight 已覆盖 absent、same-digest idempotent、different-digest conflict、401/403、429/5xx 与 transport failure，只有 404 可表示 absent，所有 preflight 都先于第一次 write；promotion 后仍 exact 指向 gated digest；部署清单使用 `image@sha256:...` 而不是 tag。任何 package/OIDC/OCI bundle/Buildx/preflight/tag digest 失败都阻断 promotion，并明确记录 preflight/write 的 TOCTOU 非原子边界；
- [ ] 审批 Git ActionOperation 已在真实 SQL + 真实 Git + 至少两个 Worker 上覆盖稳定 OperationId、Prepared/Dispatched/Observed/Verified、Git 成功后 Job checkpoint 写失败接管、lease/stale fence、外部 reset 与 receipt drift；Verified receipt 恢复不增加 `DispatchCount`，证据失效执行 `Verified -> ManualRecovery` 并保留 hash/event，ManualRecovery 后 redispatch 被拒绝；
- [ ] claim gate 与 operation gate 的 match/mismatch/timeout/unavailable/endpoint drift 已分别演练；Fresh dispatch/destructive cleanup 不复用顺序旧 probe，Cached read-only probe 最多复用 1 秒，denied 时 Docker runner invocation 为 0；已明确记录 probe 后、CLI 多请求中和 in-flight execution 漂移仍非原子边界；
- [ ] OTLP 已收到 `coding_agent.command_reconciliation.attempts/duration`、`coding_agent.command_external_cleanup.attempts`、`coding_agent.worker.deployment_route_admission.checks/duration`、`coding_agent.worker.runtime_admission.denied`、`coding_agent.worker.runtime_admission.retry_delay`、`coding_agent.worker.runtime_admission.refresh_delay` 与 `coding_agent.docker.runtime_operation_admission.denied`；route outcome 只允许 `verified|not-required|mismatch|unavailable`，其余只出现批准的低基数 worker.kind/operation/reason，抽样确认无 OperationId、container ID、workspace、命令、路径、target/route digest、Engine ID、endpoint、key/attestation ID 或异常文本；
- [ ] OTLP 已收到 `coding_agent.command_process_settlement.attempts`；真实 Worker 已注入 timeout、external cancellation、CLI kill/exit race、每流读取超过 retained cap 8 倍、后代持有 stdout/stderr、cleanup failure/timeout 与 callback 忽略 token/同步阻塞，`termination-unconfirmed`、`output-read-limit-exceeded` 和 output-drain failure 均 fail closed，cleanup 只在已确认退出后发生；未把主进程退出误判为 remote container 已退出，也未把本地单元测试当作 Docker/Kubernetes 验收；
- [ ] `OpenAI` 五项生产范围和 retry 交叉约束已在部署渲染/启动 smoke 中验证；真实 loopback socket + OpenAI SDK 2.10.0 + Semantic Kernel 1.79.0 已证明 500、429、完整 POST 后断连、307/308、CONNECT 502/断连、畸形/超大 CONNECT response、IPv6 authority、取消清理和不受信 HTTPS proxy 证书都不会被本地 transport 隐藏重发；dropped CONNECT 已从旧 `WebProxy` 路径观测到的 16 次收敛为 v3 的 1 次。仍需在目标环境验证真实 provider、企业代理、受信 TLS peer、CNI/NetworkPolicy、长时间连接池、provider request/billing audit 与 proxy failover；不得把 loopback/static/synthetic green 当作生产验收；
- [ ] OTLP 已收到 `coding_agent.llm_provider_slots.in_use{mode}`、`coding_agent.llm_provider_slots.abandoned_retained{mode,reason}` 与 `coding_agent.llm_provider_request.abandonments{mode,reason}`；真实 Worker/provider fault injection 已覆盖 soft cancellation、hard deadline、caller cancellation、忽略 token 的永不完成请求与同步阻塞 callback。未结算请求在完成前持续占用 LLM slot，durable operation 进入 `Indeterminate`/`ManualRecovery` 且不 resend，legacy pre-response unknown outcome 不自动 retry；已验证实例重启后 current series 归零不被误判为远端取消，并演练全部 slot 耗尽后的摘流、证据保全和受控 Pod 重启，且未把重启当作 provider 请求未执行的证明；
- [ ] OTLP 已收到 `coding_agent.openai_request_body_limit.rejections{detection=content-length|buffered-copy}`；目标环境 fault injection 已覆盖 declared oversized、unknown/underreported overflow、pre-cancel/serialization failure cleanup、hostile listener/dispose 隔离、连接前零派发与 exact 16 MiB 单 POST/exact `Content-Length`/无 `Transfer-Encoding`。已核对该 counter 不含 model、endpoint、operation、Prompt、payload、异常或 request identity；
- [ ] OTLP 已收到 `coding_agent.openai_response_body_limit.rejections{detection=content-length|bounded-copy}`；目标环境 fault injection 已分别覆盖 declared oversized `Content-Length`、chunked/unknown overflow、source/read failure、立即连接资源回收、hostile listener/cleanup failure 隔离与 single POST/no retry。已核对该 counter 不含 model、endpoint、operation、Prompt、payload、异常或 request identity；本地 fake/loopback/static/synthetic 结果未被当作真实 provider、企业代理、计费或目标集群现场验收；
- [ ] OTLP 已收到 `coding_agent.prompt_memory.characters_reserved`、`coding_agent.prompt_memory.characters_queued`、`coding_agent.prompt_memory.waiters`、`coding_agent.prompt_memory.admission_rejections{reason=queue-full|capacity-timeout|cancelled}` 与 `coding_agent.prompt_memory.admission_wait{outcome=granted|cancelled|capacity-timeout|setup-failure|completed-cleanup}`；按 `service.instance.id` 分副本验证 queue-full、真实 5 秒 capacity-timeout、队首 cancel/timeout 后 follower 推进、grant/cancel/timeout race、listener/exporter failure 隔离和 cleanup 后 gauge 归零。已建立 waiter 接近 64、queued/reserved characters、p95/p99 接近 5 秒及 rejection 增长的告警阈值；已明确该 admission 只在单进程内生效，characters reservation 不是 RSS/GC/cgroup/Pod 总内存，也未以本地单元测试替代目标 Pod 长时间并发与 OOM 压力验收；
- [ ] OTLP 已收到 `coding_agent.worker.active_jobs{worker.kind=run|decision}` 与 `coding_agent.worker.draining` 两项 `ObservableGauge<long>`，以及 forced counter 和 duration histogram；标签未出现 `run|decision` 之外的 `worker.kind`。已验证 listener/exporter/记录/日志失败不会改变 admission、active execution ownership、forced cancellation 或 drain，实例重启后 current gauge 归零时仍保留 `service.instance.id`；本地 hostile-listener 测试未被当作真实 Kubernetes SIGTERM/SIGKILL、SQL fencing 或 Collector 故障验收；
- [ ] API submission limiter 已从同一合法 credential 依次执行 create→retry 与 retry→create，证明两条 endpoint 共享 `job-submission` quota并在超限时于 Controller 前返回 `429 + Retry-After`；next credential 仍独立进入 Controller。该结果已在 Ingress 外部按 API 副本数复测并记录 per-process 线性扩容边界；若要求 deployment-wide/tenant quota，已接入受信 distributed limiter，而不是把单副本 fixed-window 误报为全局限流；
- [ ] sandbox 镜像已预加载且 digest 一致，restore 默认无网；
- [ ] SQL Conversation Store 的 32 路同 Conversation 并发、跨实例读取、分页和 schema 拒绝测试已通过；
- [ ] 真实 SQL Server 上验证启动投影只加载非终态 Job、每 Job 最近事件上限，以及大规模终态历史下的启动时延和内存基线；
- [ ] OTLP 已收到 `coding_agent.job_store.startup_projection.duration/jobs/events/errors` 与 `coding_agent.job_events.page_read.duration/size/errors`；标签只含批准的低基数 `outcome`，抽样确认不含 JobId、cursor、sourceIdentity、路径、Prompt、源码或异常消息；
- [ ] 使用只读 SQL 身份在代表性真实 SQL 数据集上生成 `coding-agent-event-benchmark/v2` 报告；运行绑定 strict `coding-agent-event-benchmark-policy/v1` exact bytes 与独立审批的 lowercase SHA-256，policy 固定 trials/warmups/page size/startup cap、最小 dataset/sample 和 p95/p99/throughput SLO；进程设置显式 Event/page-read 硬预算，且 production evidence 使用 no-replace 输出；
- [ ] Event benchmark 退出码为 0，且 `provider=SqlServer`、`readOnly=true`、`integrity.isClean=true`、`stability.isStable=true`、`acceptance.evaluated=true`、`acceptance.passed=true`、`acceptance.failedChecks=[]`、policy digest 精确匹配；JSON/report SHA-256、policy SHA-256、应用 digest、schema/SQL 版本、数据快照时间和负载说明已关联变更单。退出码 2/3/4/5、报告缺失/可覆盖、哈希不符、样本不足、预算超限或敏感字段泄漏均被流水线 fail closed；
- [ ] 使用 SELECT-only SQL 身份为批准的 terminal 样本生成 `coding-agent-trajectory/v1` / `coding-agent-trajectory-redaction/v1`；`integrity.isClean=true`、`insufficientSample=false`、`nonTerminalSource=false`、`truncated=false`；
- [ ] Trajectory JSON、SHA-256、工具/应用 digest、数据快照与变更单已关联，独立敏感扫描未发现 identifier、Prompt/Task/Message、路径/sourceIdentity、源码/Patch、命令/输出、failure text、Commit SHA 或 Secret；退出码 3/4、未知 schema/policy 或哈希不符均 fail closed；
- [ ] 使用 SELECT-only SQL 身份生成 `coding-agent-event-retention-plan/v1`；`readOnly=true`、`destructiveActionsEnabled=false`、候选/样本非空、`integrity.isClean=true`、`sourceChangedDuringPlan=false`，实际执行计划、logical reads、spill、锁等待和 timeout 在批准预算内；
- [ ] Retention plan JSON、SHA-256、工具/应用 digest、schema/SQL 版本、数据快照、cutoff 和工单已绑定；独立扫描无 identifier/Prompt/路径/Payload/Secret，退出码 3/4、空候选、截断、哈希不符或源变化均 fail closed；
- [ ] 使用与 runtime 隔离的 SELECT-only SQL identity 和 secret-provider 注入的 archive key 运行 `CodingAgent.EventArchive create`；plan/cutoff/provider 完全一致，source 使用批准的 snapshot/quiesce 策略，发布后与 immutable copy 均用 archive key 独立 full verify clean，并为 copy 写出使用第三把用途隔离 key 认证的 detached evidence，记录 evidence SHA-256、content-tree digest、object version 与 retention lock；
- [ ] 在撤离 archive key 的 custody/control-plane 中运行 `CodingAgent.EventArchive verify-evidence`，用 evidence key 核对 immutable copy 的 manifest/content-tree/entry count/archive ID/keyId；默认 exact-current-artifact trust 或 digest-pinned reviewed verifier policy 已明确选择，policy 有效期不超过 366 天、只列 reader-supported schema、与 archive/evidence 分离且 digest 绑定变更单；命令未接收 archive key，archive/evidence/policy 前后 digest 不变，未认证 evidence、缺/错 key、policy 过期/digest 漂移/unlisted verifier/unsupported schema、segment/manifest drift、额外 entry/reparse 均返回 3 并阻断后续审批；`/v2` check 消费者已升级，该检查未被误报为 public-signature provenance 或 full decrypt/semantic verify；
- [ ] 独立 storage control-plane 已通过真实 provider API 生成 `coding-agent-event-archive-storage-observation/v1`，原始 locator/account/observer identity 已 SHA-256；observation digest、object version/ETag/checksum/length、compliance 或 external-WORM retention、retain-until、lock/legal-hold、API 调用身份与审计日志已绑定工单；
- [ ] 无 archive key 的单一版本 custody 主机已运行 `record-custody` 并保存不覆盖的 `coding-agent-event-archive-custody-receipt/v1`，再运行 `verify-custody` 保存 clean `/v1` check；evidence/custody key actual material 不同，archive/evidence/observation/receipt/policy 前后 digest 不变，命令未被误报为直接云 API、公开签名、transparency 或真实 WORM 验收；升级已先冻结/排空 exact-recorder 工作流；
- [ ] Archive manifest/segment、plan artifact、工具 digest、manifest SHA-256、object version/retention lock、`keyId`/KMS version 和工单已绑定；已审查 manifest 的窗口、状态/字节 aggregate 等 metadata 泄漏；
- [ ] Archive SQL identity 的登录/用户/角色、显式/继承权限、DDL、EXECUTE、ownership chaining 和 impersonation 已人工审计；不能只依赖 `HAS_PERMS_BY_NAME` preflight；
- [ ] SSE 在真实 SQL 上完成多页连续排空、`Last-Event-ID`/`after` 重连、慢客户端和终态空页关闭验证；Event page 查询延迟、索引使用与执行计划达到容量目标；
- [ ] 已从受保护 CI 获取 `event-archive-restore` artifact；独立验证 run/commit/approval/provenance，并核对 `validation-report.json` clean、entrypoint/deps/SQL digest、canonical checksum、published help、write/recovery role contract 和 exact first-party closure；report 未被误报为签名、KMS/WORM、SQL 灾备或生产恢复验收；恢复只在独立 operations runner 执行，API/Worker image、restore dependency closure 与 runtime identity 均不含 API/runtime restore credential；
- [ ] 外部受信控制面已生成并审批 strict `coding-agent-event-archive-restore-runtime-policy/v1` expectation，从独立 provenance/admission/identity policy 取得 expected image/tool/sandbox/environment/egress/workload-identity/policy-attestation digests；bundle 为 detached regular non-reparse UTF-8/LF、最大 64 KiB，raw SHA-256 与 canonical claims SHA-256 已绑定工单；bundle claims 未被误报为 runtime observation；
- [ ] 独立 observer 已产生 ECDSA P-256/SHA-256 P1363 签署的 DSSE/in-toto Statement v1；trust bundle raw SHA-256 来自受保护发布输入，observation/bundle sequence floor 来自外部不可回滚 high-watermark；key/observation revoke、有效期、十项 checks、policy exact binding、stale/rollback/mismatch negative tests 已完成；observer key 未进入 restore/API/Worker/SQL identity；
- [ ] File 新目录 restore 已用 immutable copy 实际演练：三遍 archive read、pre-commit readback、authenticated v3 prepared receipt、atomic publish、committed-target 独立 readback、Job/Event count、semantic HMAC，以及 policy/observation 各三遍稳定读取 clean；existing target/receipt/evidence/policy/DSSE/trust-bundle overlap、错 key、archive/input drift、sequence rollback 与 overwrite 均 fail closed；
- [ ] marker-bound 空 SQL restore 已用只属于 `coding_agent_event_archive_restore` 的真实 login/user 在 SQL Server 2022+ 实际演练；独立 recovery login/user 只属于 `coding_agent_event_archive_restore_recovery`，只有 marker/Jobs/Events SELECT，write-capable identity 运行 `recover-evidence` 会在 mutation 前被拒绝；显式/继承权限、ownership chaining、server/database role 已审计；wrong marker、non-empty target、trigger failure rollback、privileged identity、permission revoke、断连、`KILL SPID` 与 failover 均留下可审计结果；
- [ ] `coding-agent-event-archive-restore-prepared-receipt/v3`、restore evidence `/v4` 与只读 check `/v4` clean，archive/evidence key actual material 不同；schema-matched v3 sibling receipt raw SHA-256、restore/publication policy/observation bindings、DSSE/trust bundle digest、observation ID/sequence、bundle sequence、signing key ID、target locator、marker、tool/artifact digest、UTC/actor/ticket 已绑定外部审计；legacy receipt `/v1`、`/v2` 与 evidence `/v1`、`/v2`、`/v3` 仅只读兼容且未被用于新 recovery/restore；
- [ ] 已演练 commit/publish 成功但 final evidence publication 失败：operator 确认 evidence 不存在，不盲目重跑非空目标、不复用 receipt 发起 restore、不手工删 row；recovery 前后 archive/target/v3 receipt/recovery policy/DSSE/trust-bundle raw hashes 不变，SQL 使用独立 SELECT-only identity；`recover-evidence` 后再执行 `verify-evidence`，recovered v4 顶层保留原 restore bindings、publication 记录 current recovery bindings，policy/observation 均 passes=2/stable=true，且未被误报为原始 commit 时间、期间无 mutation、原子事务、observer 正确性或实际 runtime enforcement 证明；
- [ ] 独立目标集群 acceptance 已实际验证 imageID/admission、sentinel secret、read-only mount、deny-egress、workload identity/TokenReview 与 provenance，并执行负测；signed statement 和历史 `verify-evidence` 未被误报为 observer 读取正确、当前集群状态或 enforcement 的独立证明；
- [ ] 恢复目标已由目标版本应用只读验证，代表性数据量的 SQL plan、lock/log/I/O budget 与实际 RTO/RPO 达标；current reader 未被误报为跨 schema migration，clean receipt/evidence 未被误报为 KMS/WORM/HA/生产灾备或删除授权；
- [ ] 与 runtime/archive/restore 身份分离的离线 delete executor 已完成 dry-run、批次/锁/log budget、fencing/precondition、审批、审计和回滚演练；在此之前没有删除 `agent.AgentJobEvents`；
- [ ] `agent.AgentJobEvents` 增长预算、告警、备份、受控 retention/归档和恢复抽样已演练；`MaxEventsPerJob` 未被误用为 durable retention；
- [ ] Action Journal schema、lease/fencing、稳定 `sourceIdentity` 跨 mount 互斥、同路径多租户隔离、状态机、append-only Event 权限和 `ManualRecovery` 演练已通过；终态 RunAttempt 下 node/operation prepare、transition 与 event append 均被真实 SQL 拒绝，合法新 fence 也不能重开历史 child；
- [ ] 所有授权源仓库的工作树与 HEAD 均未占用根保留名 `.coding-agent-workspace.json`；marker 未进入 Git status/diff/changed-file/commit candidate；
- [ ] 真实 SQL 多 Worker + RWX mount 已覆盖 worktree add 后/marker 前、marker 后/activation 前、cleanup/worktree removal/temporary branch removal 中断；接管未重复 add，独立 clone、dirty tree、registration/ref/HEAD drift 均 fail closed 到 `ManualRecovery`；本地单进程 Git 测试未被当作该 Gate 的替代证据；
- [ ] Developer 候选 command 跨 Worker/跨物理 mount 接管已验证：相同逻辑 identity 复用 restore/build receipt，不同 workspace identity fail closed，test unknown dispatch 不重复执行；
- [ ] `AgentExecution__DockerInstanceId` 已由受信部署配置固定：同一 journal/deployment 全部 Worker 完全相同，共享 daemon 的其他 deployment 不同，未使用 Pod UID/name；升级到 Docker environment descriptor `/v7`、lifecycle `/v5` 或变更该值前已冻结提交、drain Worker=0 并处理旧 command operation；
- [ ] `AgentExecution__DockerExpectedDaemonId` 已从目标 Engine 的受保护运维通道受信获取并 exact 配置；其 SHA-256 已绑定 `command-execution-environment/docker/v11` durable identity，原值未进入持久化或诊断；match/mismatch/timeout/endpoint drift 已演练，mismatch 会使 readiness unhealthy 且停止新 run/decision claim，不会触发 liveness restart 或自动取消 in-flight job；变更 pin 前已暂停提交并 drain Worker=0。该 daemon ID 只检测 endpoint 指向错误 Engine，不证明 mTLS peer、client certificate SAN、CA provenance 或远端 daemon certificate provenance；这些必须由独立 PKI/cluster control-plane evidence验收；
- [ ] Developer 候选 file mutation 跨 Worker/跨物理 session 接管已验证：Verified 文件按 before/after byte digest 重物化，多文件中断后继续，neither-state 阻断后续文件并进入人工恢复路径；
- [ ] Developer physical-session cleanup 在真实 RWX PVC 上完成 delete lock/access-denied、rename failure、Pod restart、双 Worker claim、heartbeat 长删除、长删除后的 settlement-time backoff/无 hot retry、batch 后续 record 在前序长操作期间变为 due、节点时钟回拨/漂移、stale processing takeover、旧 owner 返回、processing→settling 各崩溃窗口、stale settling recovery、canonical filename/payload/path identity mismatch、settlement destination lineage conflict、非法/corrupt claim、非法 leaf/reparse、过龄/exhausted 与 readiness 告警演练；确认原子 rename 与跨节点 mtime 可见性满足前提、replacement claim 未被旧 owner 删除/覆盖、processing/settling/prepared/quarantine 四类持久 cursor 能跨重启轮转、单目录 record-read/publish/reconciliation ACL/IO 故障不阻断后续合法 artifact、超大/duplicate/未知字段/大小写 alias/计数溢出/时间倒退/claim 配对损坏 record 在 delete 或 stale republish 前 fail closed 且不阻断后续合法 artifact、processing/settling oversized claim 的 corrupt move 成功与失败路径、16 KiB 读写对称 record 上限与最大合法 attempt 饱和路径已演练，schema v1 无 checksum 兼容读取、所有后续写升级 v2、canonical checksum 缺失/非规范/内容 drift/schema downgrade/future schema 均 fail closed、v1→v2 publish outcome unknown 幂等收敛、prepared-write 失败保留 owned custody、canonical corrupt marker 持续阻止 quarantine reconciliation 重新授权删除，且 `custody_integrity`/health migration counts 已告警；升级与回滚前完成 Worker drain/migration并证明 active custody 为零、超大目录 O(n) 枚举成本已测量并受容量告警约束、custody 位于持久卷、非法目录未被删除，且没有把 local custody 误报为 SQL logical lifecycle 或 filesystem exactly-once；
- [ ] 回滚到不理解 cleanup schema v2 的旧 Worker 前，已冻结提交并 drain 所有 Worker/reaper；从当前 exact production image digest 运行只读 PVC 的 `developer-session-cleanup-rollback-preflight-job.yaml`，报告 exit `0`、双遍 stable、所有 issue count 为零，工具/镜像 digest、Job YAML、JSON 报告、UTC 时间、PVC snapshot/变更单均进入不可变证据。exit `2/3/4`、任意 quarantine/exhausted/corrupt/unknown artifact、entry limit、ACL/IO/reparse 或 snapshot drift 都阻断；exit `0` 未被误当作 SQL、Replay、signed-route 或整体 rollback approval；
- [ ] Durable run-attempt absolute deadline 已在真实 SQL Server、多 API/Worker 上验证：首次 prepare 冻结 SQL-authoritative deadline，takeover/重启/配置增大不延长预算；deadline 后 Action `51046` 与 LLM `51045` 均在 dispatch 前回滚且不增加计数/attempt；已 dispatch 的 observation/verification/reconciliation/finalization/cleanup 继续收敛。在线 migration 已证明 trigger 与 deadline/budget 同事务发布，未 commit 时旧 session 被阻塞，commit 后逾期授权被拒绝，并覆盖 migration rollback、`KILL SPID`、断连、Always On/failover；本地 skipped/static 测试未被计为该 Gate；
- [ ] Developer logical-session/result 在真实 SQL 多 Worker 上验证：`Materialized -> Aborted`、duplicate reason first-write-wins、Completed artifact 同值幂等/冲突拒绝、result insert + checkpoint update 原子回滚、Completed takeover 直接 replay、missing/unexpected/generation-drift result fail closed、Aborted/ManualRecovery reopen fail closed、stale fence 拒绝、schema/permission drift fail closed，以及主异常 + abort checkpoint + cleanup 三重失败证据完整；
- [ ] completion-result 合同升级前已冻结提交并 drain Worker=0；用独立 SELECT-only identity 运行镜像内 `CodingAgent.DeveloperSessionResultPreflight`，完整扫描 exit code 为 `0`，输出、工具 digest、UTC 时间、数据库快照/变更单和权限审计已留存；exit `3/4`、部分扫描或恢复写入均阻断 rollout；
- [ ] production CI 中 4 个真实 SQL completion-result preflight 测试 clean/FULL OUTER JOIN/oversized/schema-failure 实际执行且零 skip；fake-source、query-shape 和本地 skipped 结果未被当作生产验收，Serializable 锁、阻塞、断连、`KILL SPID`、SELECT-only 权限与代表性数据执行计划另已验证；
- [ ] Developer round step journal 的 aggregate SQL 已在真实 SQL Server 上执行；实际计划对 `PK_AgentDeveloperSessionSteps(SessionId, RoundNo)` 做受控 range seek，Serializable key-range lock 仅覆盖目标 session，`FORCESEEK/MAXDOP 1` 未造成不可接受的编译、阻塞或容量回退；
- [ ] Developer step `Prepare/Complete/GetSteps` 已在真实 SQL 多 Worker 上覆盖并发 prepare、并发 complete、lease takeover、stale fence、deadlock retry、`KILL SPID` 与中途断连；不存在 gap、双 Prepared、冲突 first-write overwrite 或未校验 history；
- [ ] OTLP 已收到 `coding_agent.developer_step_store.operations/errors/duration/journal_rounds`；按批准阈值验证 persist latency、journal depth、lock wait、deadlock、blocked session、data/log I/O、表/LOB/聚集索引容量与执行计划，标签和日志抽样确认无 JobId、SessionId、Prompt、路径、源码、diff、命令输出或异常文本；
- [ ] `AgentDeveloperSessionSteps` 已验证 TDE、备份加密、最小对象/列权限、数据库审计与 KMS/HSM 密钥轮换；payload 未进入公共 Event、SSE、trajectory 或非授权运维导出，且未通过手工 DELETE/overwrite 绕过恢复完整性；
- [ ] CI 中依赖真实 SQL Server 的 Developer step journal 测试实际执行且零 skip；本地 skipped SQL 测试、query-shape 测试或内存 store 测试未被当作生产验收替代证据；
- [ ] 正式源码集成 patch-set 的 comparison-aware v2 合同已验证：全 affected-set preflight、BOM-aware apply/rollback 比较、部分 apply 与部分 rollback 跨 Worker 接管、Verified 跨物理项目路径重物化，以及 input/receipt drift 和 ambiguous state fail closed；
- [ ] durable 自动提交只接受 checkpoint 冻结的 `refs/heads/*`；detached HEAD 在 journal/source patch/commit-object/CAS 前 fail closed；运行中 worktree 的 symbolic ref 在 apply/takeover、validation、rollback、candidate、CAS 与 CAS 后 terminal checkpoint 边界始终 exact 等于 frozen target，漂移进入 `target-worktree-reference-drift`；真实多 Worker/RWX 已覆盖同 OID branch switch、partial mutation、post-CAS drift 与外部 ref mutation，未把本地单进程 Git 测试当作替代证据；
- [ ] Production Worker 强制 `RequireGitWorktreeCustody=true` 且 acquire timeout 为 `1..300`；真实 SQL + Git + 至少两个 Worker + RWX/mount 已证明 patch/validation/commit-object 期间 `index.lock`/`HEAD.lock` guard 持续，CAS 前只释放 HEAD guard、index guard 持续，CAS 后重获并验证 HEAD guard；acquisition conflict 与 guard loss 分别进入 `source-worktree-custody-unavailable`/`source-worktree-custody-lost`，post-CAS failure 不重复 CAS；
- [ ] 源码 mutation 单写 ownership 和 lease-loss 故障演练覆盖 lease 检查与 OS 原子 rename/delete 之间的窄竞态；未把该实现宣称为 host filesystem physical exactly-once；
- [ ] 真实 SQL Server 已验证 `process/command -> command.result`、`file/* -> file.result`，调用错配、持久化 ObservationType/hash drift 与旧 fence 写入均 fail closed；
- [ ] durable replay schema v2 expand 已在真实 SQL 上验证：`ExpectedReceiptSchemaVersion` nullable 且 CHECK 只接受 `NULL`/正值；migration 不回填 legacy `NULL`；新 operation 写正值并冻结；resume 拒绝 expected drift；accepted observation actual schema 必须匹配 frozen expected；active legacy `NULL` 只能 drain 或通过 fenced recovery 进入 `ManualRecovery`；
- [ ] writer artifact identity schema v1 已在真实 SQL 上验证 run-attempt、operation prepare/dispatch 与 observation provenance：所有 identity pair 均无 default 且 legacy 双 `NULL` 未回填；partial pair、schema 非 `1`、大写/短/非 hex digest 被拒绝；CHECK 完整分支显式包含双方 `IS NOT NULL`，constraint trusted；新写入从只读 `AppContext.BaseDirectory` 部署 bytes 生成 identity，runtime 四阶段均调用同一 structured evaluator，attach/resume/replay 对不兼容 decision fail closed；
- [ ] Developer tool-session schema `1` 已在真实 SQL 上验证：`AgentDeveloperSessionCheckpoints` 四个 nullable schema/protocol/provider/catalog-digest 列无 default、无 `WITH VALUES`、legacy 全 `NULL` 未回填；trusted CHECK 只接受全 `NULL` 或 current exact canonical tuple；active legacy 不执行工具，partial/invalid/unsupported fail closed，Completed legacy patch 只读恢复；Replay 的 DeveloperSession aggregate issue 与七表最小权限均通过，报告未暴露 catalog digest、SessionId、路径、endpoint 或凭据；
- [ ] durable LLM replay contract 已在真实 SQL 上验证：manifest/report schema 分别为 `coding-agent-replay-contract-manifest/v2` 与 `coding-agent-replay-contract-preflight/v2`；`AgentLlmOperations` 的 `Prepared(0)`、`Dispatched(1)`、`RawObserved(2)`、`Verified(3)` 都被 aggregate 扫描，`4/5` 不计入 replay-compatible records，非法状态 fail closed；五个 production response contract 对 `ActionType/HandlerVersion/ResponseContractId/ResponseContractVersion/ParserVersion/ValidatorVersion` exact match；strict parser 固定单根对象与最大深度 64；升级前旧 Worker 已 drain，未 relabel 历史 row；报告未输出 prompt、key、raw/parsed response、model route或具体不兼容 tuple；
- [ ] environment fingerprint schema `2`、15个 nullable command execution/target/tool-artifact SQL列及 trusted CHECK、current `command-execution-environment/host/v5|docker/v11`、backend/lifecycle `command-execution/host/v1|docker/v5`、capture `command-capture/host-process/v1|codingagent-command-capture/v1`、routing v1、`dotnet-tool-command/v3`、`target-writer-artifact/v1`、durable command current schema `8` + target schema `6`/`command-target-environment/v6`、command node v5/schema 5与 durable-file-node/file-result-receipt v1升级已在冻结提交、Worker全 drain条件下演练；legacy command的15列全 `NULL`保持 unknown且不回填。schema `1`–`7`仅 terminal historical/read-only，其中 schema `7`固定 Docker v10 + target schema `5`/`command-target-environment/v5`，schema `6`固定 Docker v9 + target schema `4`/`command-target-environment/v4`；active current command必须使用 schema `8` + Docker v11 + target schema `6`/v6 + exact tool artifact pair。Docker v11/target-v6精确绑定 explicit-mTLS client profile、Docker executable identity、CA unordered trust-set、leaf-first verified client chain、client leaf DER/SPKI、expected daemon server leaf DER/SPKI双 pin以及 endpoint/certificate/config path digests与 TLS/clear-environment flags；启动 Docker CLI前必须通过 configured-CA custom-root、hostname/SAN、`serverAuth`、disabled certificate download和 fixed-time双 pin probe，失败时 invocation为零。tool contract ID与 implementation artifact identity分别验证，partial/invalid envelope、schema/version masquerade、historical active row与非 command携带 envelope均 fail closed；reviewed production manifest只接受 exact Docker-v11 + target-v6 + artifact binding，旧新 Worker不得混跑；probe与 Docker CLI分离连接的有限 TOCTOU已进入风险登记。
- [ ] 从目标 production image 运行 Replay Contract Preflight：reviewed manifest raw bytes/SHA-256 与镜像内容 exact 一致，`--target-artifact-root /app` 已从目标 bytes 重新计算 identity；target-environment evidence absolute path/lowercase raw-byte SHA-256 pin 已固定，evidence 与 reviewed manifest、target writer artifact、canonical descriptor 三方一致，persisted command tool artifact 与从 `--target-artifact-root` 重算的 target writer artifact exact 一致；若使用 compatibility policy，完整七参数一次性提供：absolute policy/signature/trust-bundle path、lowercase policy/trust-bundle SHA-256、正整数 minimum policy/trust-bundle sequence；policy ID/sequence/有效期、bundle sequence/有效期、signing key ID/有效期/吊销状态、policy revocation 与审批记录均已固定；private key 仅在 offline/release signing boundary，未进入 API/Worker/container/Kubernetes Secret/Replay；受保护控制面能证明两个 floor 未随发布物整体回滚，未把当前实现宣称为硬件级 anti-rollback；临时身份只有七张 durable 表（含 `AgentJobs`、`AgentLlmOperations` 与 `AgentDeveloperSessionCheckpoints`）`SELECT`，`ApplicationIntent=ReadOnly` 未被当作权限边界；报告 exit code 为 `0` 且 active run/node/action record 为零；任何 policy/trust failure、expected-receipt mismatch、四阶段 writer provenance issue、`MissingCommandExecutionContract`、`PartialCommandExecutionContract`、`InvalidCommandExecutionContract`、`UnsupportedCommandExecutionContract`、`UnexpectedCommandExecutionContract`、`MissingCommandTargetEnvironmentContract`、`PartialCommandTargetEnvironmentContract`、`InvalidCommandTargetEnvironmentContract`、`CommandTargetEnvironmentMismatch`、`MissingCommandToolArtifactIdentity`、`PartialCommandToolArtifactIdentity`、`InvalidCommandToolArtifactIdentity`、`CommandToolArtifactMismatch`、`MissingDeveloperToolSessionContract`、`PartialDeveloperToolSessionContract`、`InvalidDeveloperToolSessionContract`、`UnsupportedDeveloperToolSessionContract`、`InvalidLlmOperationAggregate`、`UnsupportedLlmOperationContract`、`MissingDeploymentRouteIdentity`、`PartialDeploymentRouteIdentity`、`InvalidDeploymentRouteIdentity`、`DeploymentRouteMismatch`、compatibility decision denial 或 `ActiveRunCompatibilityUnprovable` 都保持 rollout 阻断，报告未输出 LLM prompt/key/raw-or-parsed response/model route/specific tuple、writer/environment/catalog/policy/trust digest、path、SessionId、signature、公钥或 key ID；manifest/image/policy/signature/trust-bundle/report/runner OIDC provenance 和所有失败重跑 attempts 已写入不可变发布记录；本地 fake-source、静态 validator 或 skipped SQL/Docker test 未被当作替代证据；只有 `.github/workflows/production-ci.yml` 使用真实服务且所有强制测试零强制 skip 通过，才计入生产验收；
- [ ] `projectPath -> sourceIdentity` 映射由受信控制面授权，合法 HMAC 覆盖 exact path/normalized identity，缺失、篡改和跨 path/identity 重绑定均 fail closed；
- [ ] current/next HMAC Key 轮换已演练，所有 Key 均不少于 32 UTF-8 bytes，Worker 和日志中均不存在 Key/签名；
- [ ] API/Worker 从同一个 immutable、versioned Secret 读取 exact route evidence，四个文件均为只读单文件 `subPath`；真实集群已验证 missing/mutable/stale object、单边 rollout、route mismatch 与 legacy 双 `NULL` Job 都 fail closed，且未使用 Pod name/UID、Deployment 名、image tag或环境变量派生 route；
- [ ] PDB、资源、探针、termination grace 和容量压测通过；真实集群 SIGTERM 验证了停止新 claim、drain 期间 heartbeat、deadline 后 fenced requeue/decision recovery，且 `120+30<180`；
- [ ] 目标 release 已在受信隔离 runner 上执行 reviewed、版本化固定任务 suite，Evaluation Gate exit code 为 `0`；原始 suite、fixture provenance、未裁剪 Job set、evidence、代码/镜像 digest、模型参数和 CI OIDC identity 已写入不可变发布记录，且没有通过重跑挑选最佳结果；
- [ ] API/Worker 独立滚动升级和回滚演练通过；
- [ ] SQL（含 Conversation）与 Worker PVC 备份、隔离恢复、lease/审批恢复演练通过；
- [ ] Secret 未提交明文，轮换和撤销负责人明确；
- [ ] checksum-pinned Kustomize、Kubeconform、KubeLinter 与 CI kind API Server admission Gate 全部通过并保留两类预部署 evidence；目标集群另以短期、非 Pod-bound `coding-agent-target-acceptance` token 完成 schema v10 只读 Gate。Gate 在 dedicated Linux runner 上执行，runner/validator 的 Windows 入口已确认 fail closed；`--expected-api-server`、`--expected-cluster-ca-sha256` 与 `--expected-network-policy-specs-sha256` 来自本次 kubeconfig/live target 之外的受保护发布输入；NetworkPolicy expectation 由 strict `v1/List` release-rendered JSON 计算，禁止从 live cluster 反算。source kubectl/kubeconfig 已稳定读取并复制到 evidence parent 下的随机私有 runtime；runtime、kubectl、kubeconfig、cache 均以长期 no-follow handles 固定，kubectl executable、`--kubeconfig`、`--cache-dir`、HOME 与 temp 均使用 `/proc/self/fd/<fd>`，子进程以 `close_fds=True` 与 exact `pass_fds` 执行并在每次调用前后重验 identity。child environment 从空字典构造，只允许固定 locale/color、`KUBECTL_KUBERC=false`、`KUBERC=off`、`HOME`、`USERPROFILE`、`XDG_CACHE_HOME`、`TMP`、`TEMP`、`TMPDIR`，未继承 CI/cloud secret、proxy、loader、profile 或外部 temp override。resolved kubeconfig 仅含 exact API Server、inline CA、target namespace 与 bounded static JWT，未出现 exec/auth-provider/tokenFile/client cert/proxy/insecure TLS/额外字段；`kubectl auth whoami` 的 exact subject/groups/唯一 JTI extra、required reads、Secret/RBAC/Namespace mutation/TokenRequest/Pod subresource/scale/impersonation deny、`kube-system`/业务 Namespace UID、application/sandbox OCI digest、versioned route Secret、source/change/replicas、kubectl hash/version、三个从受保护 release-rendered JSON 计算的完整 ConfigMap `data` digest、从受保护 release-rendered NetworkPolicy `v1/List` 计算且与 live spec exact 比较的 `specsSha256`、settled rollout/ReplicaSet/Pod、EndpointSlice、PDB、当前 Pod Warning Event 与 API Server Pod-proxy health 全部匹配。runtime 顶层 exact 四项为 `owner.json`、pinned kubectl、`kubeconfig`、`cache/`；Linux runner 已验证 dirfd/fd-scan/no-follow/close-on-exec 能力，以固定 parent/runtime/cache dirfd 完成 no-delete preflight，cache 按数量/总字节/深度边界拒绝 symlink/reparse/special file/hardlink，unlink/rmdir 仅相对 verified dirfd 执行并以 open-handle `st_nlink == 0` 和 parent `fsync` 验证删除，全部 cleanup 成功后才允许发布 passed evidence。passed/failed evidence 均经同 parent 私有 sibling staging、file/directory `fsync`、staging validation、`renameat2(RENAME_NOREPLACE)`、parent `fsync` 与 published validation；validator 保留 raw CLI path，并在 semantic validation 后稳定重读 JSON/sidecar，核对 bytes/digest/file/directory identity 与 exact entries。evidence 目录只有 `coding-agent-kubernetes-target-acceptance/v10` JSON 和 matching sidecar，API Server pseudonym/CA digest 与 NetworkPolicy `specsSha256` 已绑定；evidence 不含完整 spec 或 SQL CIDR，digest 不是签名、认证或 provenance；duplicate JSON 已拒绝并已进入不可变 artifact/OIDC provenance；原始最小 kubeconfig及副本已销毁，临时 ServiceAccount/RBAC 已由独立 bootstrap cleanup 删除并记录实际结果。TokenRequest 没有普通单 token revoke API：ServiceAccount 删除不是瞬时单 token 撤销；若未删除 ServiceAccount，必须把 token 视为可用直到实际 `exp`，不得在 checklist 中写成“已撤销”。cleanup 失败按 incident 隔离 runner、保留私有 sibling 和失败证据，未盲目递归删除；未从 kubeconfig/live target 反算 expectation，未把 SHA sidecar 当作签名/provenance，也未把 Pod proxy、离线 lint、skipped Linux-only test 或单节点 kind green 当作 kubelet/CNI/Ingress/CSI/RWX/故障注入验收；dirfd/no-follow/handle postcondition 已部署且 Linux-only tests 在受保护 CI 中必须零 skip，但 `stat/open -> unlinkat/rmdirat` 非 kernel-level conditional delete、same-UID hostile process、JWT audience/freshness/lifetime/private-claim/JTI cross-binding 已纳入 runner；目标 signer header shape 与 ServiceAccount/RBAC 外部 cleanup 最终保证仍有风险接受或补救计划；本地 stale-runtime reaper 已实现并要求 owner marker-last cleanup，但真实 SIGKILL、断电、reboot、共享 volume、跨版本运维仍须验收；
- [ ] 目标 apiserver/admission webhook、Secret `subPath`/文件属性、真实 kubelet probe、external Ingress/LB、CNI、RWX/CSI、Secret Store、Pod kill/eviction/node failure 与有序回滚已在真实集群完成，证据未被只读 target snapshot 替代。

上述 Git custody Gate 当前尚未在真实 SQL Server + 真实 Git + 多 Worker + RWX/mount kill 场景完成；任何本地 real-Git、fake coordinator 或 skipped integration 结果都不能替代。该项完成前不得宣称系统“完全生产就绪”。

- [ ] 目标Windows Worker以正式服务SID启动后，已验证`%TEMP%\CodingAgent\docker-tls-snapshots-v3`：root仅含`.custody.lock`与受管实例目录；实例名精确绑定PID/start-ticks/nonce，实例exact四项为`owner.lock`、`ca.pem`、`cert.pem`、`key.pem`；root/实例owner与protected DACL exact一致，PEM/owner普通owner ACE为`Read|Synchronize`、custody文件owner为`FullControl`、SYSTEM/Administrators为`FullControl`，且无Users/Everyone/Authenticated Users、继承ACE、reparse point或额外entry。Unix目标则验证目录`0700`、PEM/owner `0400`、custody `0600`；
- [ ] 使用真实Windows remote mTLS Docker daemon与实际证书轮换/吊销策略完成startup/readiness/operation gate、CLI invocation-zero负测、leaf DER/SPKI双pin、ACL tamper、PID reuse、SID轮换、EDR/杀软干预、Worker/宿主crash与restart、5分钟age gate、locked/live/unknown residue、root 256容量和operator精确处置；v2 legacy namespace已单独盘点且未被v3自动删除。本地`45/45` provider定向测试只属于代码合同证据，不替代该现场Gate。

- [ ] API/Worker 使用新的 immutable/versioned OTLP TLS Secret rollout 后，旧 Pod 先保持健康、新 Pod 建立 exporter baseline，再观察 rollout 收敛；禁止原地替换已挂载 material 期待热加载。对 baseline 未建立、任一文件不可读/非法、identity 漂移、已到期和 `<= 15` 分钟到期分别验证 `/health/ready` 与 `/health` 返回 503，`/health/live` 不受影响，且响应/日志不含 path、PEM、key、fingerprint 或原始异常；
- [ ] Windows 生产服务使用专用服务账户；上线前记录该账户 `CurrentUser\CA` 精确基线，证书轮换后核对新增 intermediate 与批准链一致，并为旧链退役建立备份、审批和精确 thumbprint 清理步骤。仓库测试的 exact-thumbprint cleanup 只证明测试卫生，不授权生产应用自动删除系统证书库；
- [ ] 真实 Collector/企业 PKI 现场执行 API 与 Worker 独立身份的连接、拒绝、到期 warning、rollout 换证、旧 Pod drain、Collector/backend ingest 与告警演练；本地 Kestrel、readiness 和 factory tests 不替代吊销、长期轮换、CNI/CSI、Collector backpressure 或 backend 验收。

## Current replay tuple 与运行时 TLS 边界

- 当前 replay tuple固定为 durable command schema `8`、environment schema `2`、Docker descriptor `command-execution-environment/docker/v11`、target schema `6`与 `command-target-environment/v6`。reviewed manifest raw bytes的 SHA-256固定为 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。durable schema `7` + Docker v10 + target schema `5`/`command-target-environment/v5`以及 durable schema `6` + Docker v9 + target schema `4`/`command-target-environment/v4`仅允许 terminal historical/read-only；current Worker不得领取或接管使用任何 historical tuple的 active operation。
- Docker v11把 CA bundle解释为 unordered trust-set，把 client certificate chain解释为 ordered leaf-first verified chain；第一个 client certificate必须与 private key匹配，并绑定 client leaf DER与 public-key SPKI digest。private-key bytes不进入 durable hash，Docker CLI只消费进程生命周期内创建的 private read-only regular-file snapshot。snapshot root固定为版本化 `docker-tls-snapshots-v3`：root只允许`.custody.lock`与最多256个`tls-v1-{pid}-{processStartUtcTicks:x16}-{64-lowercase-hex nonce}`实例目录；实例exact布局为`owner.lock`、`ca.pem`、`cert.pem`、`key.pem`。`.custody.lock`以排他lease串行化reap/create，`owner.lock`以`FileShare.None`持有到provider Dispose/进程退出；reaper只在目录至少5分钟、PID+精确进程启动时间（Windows可用时再比对session ID）证明incarnation已失效、且能取得owner独占custody后删除，也可清理满足安全partial布局且无owner marker的中断创建；live、too-young或仍持锁目录保留，future timestamp、malformed/unknown metadata、权限/布局/容量漂移全部fail closed。v2 namespace不被v3自动采用或删除。Unix root/实例目录为`0700`、PEM/`owner.lock`为`0400`、`.custody.lock`为`0600`；Windows root/实例目录使用owner=current SID的protected exact DACL，PEM/`owner.lock`只给普通owner `Read|Synchronize`，`.custody.lock`给owner full control，SYSTEM/Administrators保留`FullControl`。每次解析在读取前后重新验证权限、regular non-reparse exact布局、证书/私钥语义与identity。v11还要求daemon server leaf DER SHA-256与server public-key SPKI SHA-256双pin；TLS probe失败时Docker CLI invocation为零。当前限制必须保留：同一服务SID/admin仍是信任边界；Unix advisory/file-share lock不能抵御同UID恶意非协作进程；未知或畸形residue会保留并阻断新snapshot，需operator处置；5分钟门槛意味着crash后不会立即回收；Dispose cleanup仍为best-effort；probe与Docker CLI仍是两条TLS连接；真实Windows服务SID+remote mTLS daemon现场验收仍未完成。
- OTLP trace/metric exporter 共享同一个进程内 material state。第一次成功的 `HttpClientFactory` invocation 冻结 CA bundle 与 client chain 的有序 DER identity 和最早 `NotAfter`; 后续 exporter 初始化只能接受同一 identity。OpenTelemetry .NET 1.17.0 在每个 exporter 建立 export client 时调用一次 factory，因此当前 transport 不支持热加载，private-key bytes 也不进入 baseline。
- `otlp-tls-material` readiness 每次重新读取 authoritative regular files 并重跑 strict PEM、leaf/key match、证书语义和 identity 比较。baseline 缺失、读取/策略失败、identity 改变或到期为 `Unhealthy`; 距最早到期 `<= 15` 分钟为 `Degraded`。readiness coordinator 对两者均返回 503，描述固定脱敏；轮换动作必须是 versioned Secret + rollout/restart，而不是原地替换。
- Windows `SslStreamCertificateContext.Create` 构造 client chain 时可能持久化 intermediate 到运行账户 `CurrentUser\CA`。测试 helper 只按自己生成证书的 exact thumbprint best-effort 回收，并验证完整 Gate 前后 store count 不变；生产实现不会自动删除系统证书。专用服务账户、证书库基线/容量、轮换和退役清理必须现场验收。
- Kubernetes TLS 输入必须来自三套彼此隔离的 versioned immutable Secret：`coding-agent-docker-client-tls-v0000`、`coding-agent-api-otlp-client-tls-v0000` 与 `coding-agent-worker-otlp-client-tls-v0000`。API/Worker OTLP client identity 不得复用，所有 CA PEM 只能包含公开 certificate。projected source 只挂载给 non-root initContainer；initContainer 以 UID:GID `1654:1654` 将 `ca.pem`、`cert.pem`、`key.pem` 复制到 `medium: Memory` 的 `emptyDir`，并验证输出为 UID:GID `1654:1654`、mode `0400` 的 regular non-link files。应用容器只读挂载 materialized snapshot，不直接挂载 source Secret。Kubernetes AtomicWriter 的用户可见 projected 文件本身是指向 `..data` 的 symlink，因此直接把 projected Secret path 交给应用 no-follow reader 必须失败；initContainer regular-file materialization 不是可选优化。轮换必须创建新版本对象并 rollout，禁止原地更新。OTLP reader 只对每个单文件调用返回的 snapshot 提供一致性检查，不提供 CA/certificate/key 三文件跨文件原子事务；versioned immutable Secret + 单次 initContainer copy/rollout 是当前跨文件版本边界。
- target-cluster read-only acceptance schema `coding-agent-kubernetes-target-acceptance/v10` 还必须 exact 绑定 Docker/API OTLP/Worker OTLP 三个受审 Secret 名，并逐 Pod 校验每个 TLS materializer 的 `initContainerStatuses` 数量、顺序、名称、`restartCount=0`、空 `lastState`、唯一成功 `terminated` 状态、批准 application digest 与 SHA-256 runtime `imageID`；waiting/running/ambiguous/extra/missing/drift 全部 fail closed。
- real cluster gate 除四个 server-side dry-run admission 输入外，还必须在 kind 的真实 kubelet 上运行隔离 TLS materialization probe；evidence schema 为 `coding-agent-kubernetes-cluster-admission/v3`，且 `runtimeTlsMaterializationProbe=true`。v3 还绑定 artifact attempt、GitHub job 与 cleanup evidence。独立 artifact lifecycle 使用 `coding-agent-kubernetes-cluster-admission-artifacts/v1`：`running|failed|passed` 终态、逐文件 length/SHA-256、完整 reviewed 顶层集合、至少一份递归 `kind-logs/`、hidden/symlink/reparse/hardlink/special-file/路径与容量边界拒绝；workflow finalizer 把可恢复的 running 转为 `workflow-finalization` failed，并且只有 finalizer outcome success 才允许以 `if-no-files-found: error` 上传。该 probe 不启动 production Worker，不验证证书语义，也不验证 production CNI/CSI；kind evidence 和 GitHub archive digest 都不能替代真实生产集群或真实远程 Docker mTLS 验收。

## 11. Prompt-memory overload 生产响应与运维 Gate（2026-08-26）

### 11.1 对外合同

| 场景 | HTTP/Job 结果 | 稳定机器字段 | 重试语义 |
|---|---|---|---|
| 同步 queue-full | `503 Service Unavailable` + `Retry-After: 5` | `code=agent_prompt_memory_queue_full`、`retryable=true` | 调用方在尊重 `Retry-After` 的基础上使用有界退避和 jitter；服务端不在同一请求内重放 |
| 同步 capacity-timeout | `503 Service Unavailable` + `Retry-After: 5` | `code=agent_prompt_memory_capacity_timeout`、`retryable=true` | 同上；超时表示本进程在冻结的 admission deadline 内未取得容量 |
| Durable queue-full/timeout | Job、Result、SSE terminal progress 均为普通 `Failed` | `failureCode` 与 `retryAfterSeconds=5` | 后台不自动 retry、不进入 `ManualRecovery`；只有显式 `/retry` 创建新 attempt |

`503` 表示当前服务实例无法接纳执行。它不得替换 admission/submission rate limit 的 `429`：`429` 仍表示调用方/租户请求配额或速率限制。负载均衡器、SDK 和告警规则必须分别统计两类状态，不能把它们折叠成同一种容量问题。

同步 ProblemDetails 固定为 `type=urn:coding-agent:problem:execution-capacity-unavailable`，包含稳定 `title`、`status=503`、脱敏 `detail`、`code`、`retryable=true` 与 `correlationId`。公共响应、Job failure、Result 和 SSE 不得出现 Prompt、任务正文、requested/capacity 数值、异常类型、内部 stack/inner exception 或 provider payload。

### 11.2 Durable 终态与恢复

- Queue-full/capacity-timeout 在 Prompt materialization/provider dispatch 前被精确识别；它是 definitive local rejection，不是 unknown remote dispatch。
- 普通 overload 必须保存 `Failed` 终态以及稳定 machine fields，且 restart terminal reconciliation 后仍保持一致。
- `Succeeded`、`Cancelled`、approval success/rejection、普通 cancellation 和转入 `ManualRecovery` 的路径必须清除陈旧 `failureCode`/`retryAfterSeconds`，避免把不可自动重放的状态误报为 retryable overload。
- Durable worker 不得自动创建下一 attempt。调用方只能在自己的总 deadline、幂等键和重试预算内显式调用 `/retry`；同一 Job 的快速循环重放会放大本地压力，必须被客户端或上游调度器阻止。

### 11.3 可观测性、告警与处置

必须采集：

```text
coding_agent.run_overload.projections{
  surface=synchronous|durable,
  reason=queue-full|capacity-timeout
}
```

并与以下 current-pressure 指标按同一 `service.instance.id` 关联：

```text
coding_agent.prompt_memory.characters_reserved
coding_agent.prompt_memory.characters_queued
coding_agent.prompt_memory.waiters
coding_agent.prompt_memory.admission_rejections{reason=...}
coding_agent.prompt_memory.admission_wait{outcome=...}
```

建议处置顺序：

1. 先按 `surface`、`reason` 和实例确认是 queue depth 已满还是排队超过 5 秒；同时检查 reserved/queued/waiters、进程 GC/RSS、Pod cgroup memory、provider latency 和 active job 数。
2. 若只有少量实例持续 queue-full，先检查流量倾斜、stale readiness、长任务和单实例异常；若所有实例同时增长，再评估安全扩容、任务大小上限和上游重试风暴。
3. 不得只通过提高 64 waiter、64,000,000 characters 或 timeout 来“消除”告警。characters 是保守的 Prompt accounting，不是 RSS/cgroup 字节；提高界限前必须完成目标 Pod 的并发、GC pause、OOM、shutdown cancellation storm 和恢复 soak。
4. 该 gate 与 counter 都是 per-process。扩 Pod 会线性增加本地总容量，但不提供 deployment-wide fairness、tenant quota 或跨实例 backpressure；需要这些语义时必须增加受信的 distributed admission 层。
5. Telemetry listener/exporter 失败不得改变 `503` 或 durable terminal projection；若业务结果正常而 metric 丢失，应单独处理 Collector/exporter 故障，不能据此重放任务。

### 11.4 证据边界

旧行为 red TRX 保存在 `artifacts/test-results/prompt-memory-overload-projection-old-failure`；green TRX 保存在 `artifacts/test-results/prompt-memory-overload-projection`。本轮定向 Unit `70/70`、定向 Integration `75/75`、完整 Unit `1735 passed / 4 skipped / 0 failed`、完整 Integration `1096 passed / 369 skipped / 0 failed`、Python `773 ran / 27 skipped / 0 failed`，Release build `0 warnings / 0 errors`，locked restore、format、NuGet direct/transitive audit、text hygiene 与 Replay/cleanup rollback/submission admission/release pushed-digest direct validators 通过。

369 个 Integration skip 仍包含未配置的真实 SQL/Docker/平台 Gate；本轮没有真实多 Worker、目标 Kubernetes/Collector、Linux cgroup/长期容量 soak、actionlint、ShellCheck，也没有记录 Windows `CurrentUser\CA` 前后计数。上述本地结果不能替代目标环境验收。Replay tuple 仍为 `openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.5 Durable overload retry-not-before

`retryAfterSeconds` 对 Durable Prompt-memory overload 是服务端执行合同，而不是仅供客户端显示：

1. 仅当父 Job 的稳定 failure code 为 `agent_prompt_memory_queue_full` 或 `agent_prompt_memory_capacity_timeout`，并且 Job/Result 都是 `Failed`、`CompletedAt`、failure code 与冻结的 `retryAfterSeconds=5` 完全一致时，API 才计算 `retryNotBefore = CompletedAt + 5s`。
2. 当前 UTC 时间早于该 deadline 时，`POST /api/jobs/{jobId}/retry` 返回 `503`、剩余秒数向上取整的 `Retry-After`，以及 `urn:coding-agent:problem:retry-deferred` ProblemDetails；不会创建 child、不会递增 attempt、不会发布 `Idempotency-Replayed`。
3. snapshot 形状不一致时必须 fail closed 为 journal/integrity error，禁止把损坏的 retry metadata 当成 cooldown 已结束。普通非 overload 的失败任务不进入此分支。
4. deadline 到达后才允许现有 retry/idempotency 路径创建下一 attempt。客户端即使收到 503 仍必须实施总 deadline、最大 attempts、稳定幂等键、指数退避与 jitter；服务端 cooldown 不能替代调用方预算。

公开错误固定为：

```text
HTTP 503 Service Unavailable
Retry-After: <1..5>
type=urn:coding-agent:problem:retry-deferred
code=agent_job_retry_deferred
causeCode=agent_prompt_memory_queue_full|agent_prompt_memory_capacity_timeout
retryAfterSeconds=<1..5>
retryable=true
correlationId=<trace id>
```

监控 `coding_agent.job_retry.deferrals{reason=queue-full|capacity-timeout}`，并与 parent overload projection、Prompt-memory reserved/queued/waiters、API instance、幂等 replay 与 child creation rate 联合告警。该 counter 是 telemetry，不是控制面 authority；listener/exporter 故障不能放行 retry。

当前边界：pre-deadline cooldown 使用持久化终态，因此进程重启后仍可重新计算；但本地证据没有覆盖真实 SQL 多 API 实例、数据库/节点时钟漂移、failover 或 deadline 后不同幂等键同时创建多个 successor。发布前必须在目标 SQL 与多副本 API 上执行这些并发/故障 Gate，不能用 File store integration test 代替。

证据：旧行为 red 为 `artifacts/test-results/prompt-memory-retry-cooldown-old-failure/old-immediate-retry-accepted.trx`；green 为 `artifacts/test-results/prompt-memory-retry-cooldown/retry-cooldown-expanded.trx`、`retry-idempotency-regression.trx` 以及 `artifacts/test-results/prompt-memory-retry-cooldown-full`。完整本地结果为 Unit `1735/4 skipped`、Integration `1100/369 skipped`、Python `773/27 skipped`、Release build `0 warnings / 0 errors`。369 个 Integration skip 中的真实 SQL/Docker/平台 Gate 仍不计为通过。Replay tuple 保持 `openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.6 Durable retry single-successor

一个 terminal parent 最多只能拥有一个直接 retry successor。该约束是服务端 durable lineage invariant，不依赖调用方是否正确使用 `Idempotency-Key`，也不因 cooldown 到期、API 副本重启或更换 key 而失效。parent → child → grandchild 合法；禁止的是同一个 parent 分叉为两个直接 child。

API 判定顺序必须保持：

```text
submission admission
→ same-key replay/conflict
→ same-parent successor uniqueness
→ global capacity
→ insert
```

因此：

| 请求 | 结果 | 副作用 |
|---|---|---|
| 首次合法 retry | `202 Accepted`、`Idempotency-Replayed: false`（提供 key 时） | 原子创建唯一 child |
| 相同 key、相同 parent/request | `202 Accepted`、`Idempotency-Replayed: true` | 返回原 child，不重新占用 capacity |
| 相同 key、不同 parent/request | 既有 idempotency `409 Conflict` | 不创建 child |
| 不同 key或无 key，且 parent 已有 child | `409 Conflict`、`agent_job_retry_successor_exists` | 不创建第二个 child |
| child 终态后对 child retry | 按正常规则处理 | 可创建 grandchild |

single-successor 的公开拒绝合同固定为：

```text
HTTP 409 Conflict
type=urn:coding-agent:problem:retry-successor-exists
code=agent_job_retry_successor_exists
retryable=false
correlationId=<trace id>
```

客户端不得在收到该 `409` 后更换 key 重试；应读取已经存在的 child 或由 operator 调查调用方状态。该合同不承诺外部副作用 exactly-once，Worker 对模型、Git、容器和远程工具的 dispatch 仍必须依赖既有 fence、journal、manual-recovery 与幂等边界。

File store 在独占 store lock 内完成 ledger 检查、同 parent successor 查询、capacity 检查与 insert。SQL Server 将 `ParentJobId` 结构化保存，并以 filtered unique index 作为最终并发仲裁：

```sql
CREATE UNIQUE NONCLUSTERED INDEX UX_AgentJobs_ParentJobId
ON agent.AgentJobs(ParentJobId)
INCLUDE (JobId)
WHERE ParentJobId IS NOT NULL;
```

`CK_AgentJobs_RetryLineage` 还要求 Payload 是合法 JSON、Payload 中的 parent 与结构化 `ParentJobId` 一致，并禁止 self-parent。save、lease、decision 路径拒绝 lineage mutation；manager/store 的提前检查仅用于返回可读错误，不能代替数据库唯一索引。未实现原子 retry successor 创建的自定义 store 必须 fail closed，不能退化为先查后写。

升级时 migration 在建约束前扫描历史数据：非法 JSON、parent 形状不合法、不一致或 self-parent 抛出 `51018`；遗留 duplicate direct successors 抛出 `51019`。任何一种错误都必须保持 submission `Frozen`、drain Worker 并由 operator 审计修复。禁止 migration 自动删除 child、任选 winner 或重写 lineage，因为系统没有足够信息判断哪条执行及其外部副作用应被保留。startup validator 必须核对 check constraint 与 filtered unique index 的存在、定义、enabled/trusted 状态；发现 drift 时 Production 启动失败。

本地 green 证据为 durable retry 定向 `202 passed / 55 skipped / 0 failed`、fake-store 合同 `123 passed / 0 skipped / 0 failed`、完整 Unit `1735 passed / 4 skipped / 0 failed`、完整 Integration `1106 passed / 379 skipped / 0 failed`、Python CI contracts `773 ran / 27 skipped / 0 failed`，Release build `0 warnings / 0 errors`。旧行为 red 保存在 `artifacts/test-results/durable-retry-single-successor-old-failure/old-duplicate-successors.trx`；green 保存在 `artifacts/test-results/durable-retry-single-successor/targeted-final.trx` 与 `fake-store-contract-final.trx`。

379 个 Integration skip 仍包含未配置的真实 SQL/Docker/平台 Gate。本机没有执行 SQL Server migration/constraint/index 的真实解析与并发仲裁，也没有执行多 API/Worker、failover、clock skew、Linux runtime/cgroup、真实 Kubernetes API-server、actionlint、ShellCheck 或长期故障注入。发布前这些 configured tests 必须在目标环境通过；本地 skip 不计为验收。Replay tuple 保持 `openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.7 Durable retry lineage topology、SQL migration 与 legacy 导入

生产持久化必须把 retry lineage 视为不可拆分的图合同，而不只是单行 JSON 字段：

```text
root attempt = 1
parent exists
parent status ∈ {Succeeded, Failed, Cancelled}
child attempt = parent attempt + 1
one direct successor per parent
parent/attempt immutable
```

File provider 的 job-store 目录只能包含 canonical `{JobId:N}.json`。升级前必须把 report、备份、临时文件和人工说明移出该目录；初始化遇到 malformed JSON、非 canonical filename、filename/payload JobId mismatch、duplicate JobId/digest、orphan/nonterminal parent、attempt gap 或 duplicate successor 时会拒绝启动。不要通过删除“报错文件”来恢复，除非已经完成外部副作用审计并有批准的修复记录。

SQL Server 升级要求：

1. 将 submission 设为 `Frozen`，确认 retained refresh 正常并 drain 所有 Worker；
2. 备份 `agent.AgentJobs`、相关 events/receipts 和原始 schema；
3. 执行 reviewed `docs/sql-server-schema.sql`；
4. 若收到 `51018`，检查非法 JSON、payload/structured parent mismatch 或 self-parent；若收到 `51019`，检查同一 parent 的多个 direct successor；若收到 `51020`，检查 root attempt、orphan parent、nonterminal parent 和 attempt continuity；
5. 不允许 migration 自动选择 winner、补猜 parent、重编号 attempt 或删除 child。必须把每条候选与 event journal、lease/fence、Git/容器/模型外部副作用和 operator 工单关联后人工决定；
6. 修复后从原始备份重新演练 migration，再验证 `FK_AgentJobs_ParentJob` enabled/trusted、`NO ACTION` referential actions、`CK_AgentJobs_RetryLineage` trusted，以及 `UX_AgentJobs_ParentJobId` exact filter/key/include；
7. 只在 startup validator、configured SQL regression、多副本并发和 rollback rehearsal 全部通过后恢复 submission。

首次从 legacy File provider 导入空 SQL store 时，应用会按 `Attempt → CreatedAt → JobId` 排序，并以一个 `Serializable`、`TABLOCKX/HOLDLOCK` 事务重新确认目标为空后整批导入。任一 snapshot、FK、constraint 或 event 写入失败都会 rollback 全批；deadlock retry 会创建新事务并重试完整批次。Operator 必须保留源 JSON，比较导入前后 job/event 数量和 digest，并验证失败演练后 SQL store 仍为空。不要依赖文件名字典序，也不要自行改回逐条事务。

当前本地 evidence 只证明 C# 编译、File/fake-store 行为、SQL 测试代码与 schema 静态合同：Unit `1735 passed / 4 skipped`、Integration `1113 passed / 386 skipped`、Release `0 warnings / 0 errors`。本机没有 SQL Server、Docker、可用 Kubernetes 或多副本环境；386 个 Integration skip 不计为生产通过。Replay tuple 固定为 `openai-transport/v8`、`semantic-kernel-json/v10`、manifest SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.8 Coordinated File admission 与 retry attempt budget

`AgentJobs:MaxAttemptsPerLineage` 是服务端创建策略，表示同一 retry lineage 的**总 attempt 数并包含 root**。默认、`appsettings.Production.json` 与 Kubernetes ConfigMap 都显式为 `10`；启动接受 `1..100`，越界直接失败。不要把该值解释为“允许额外 retry 10 次”。

跨 provider 的稳定 durable 仲裁顺序是：

```text
submission admission
→ exact same-key replay/conflict
→ parent topology
→ existing direct successor
→ retry attempt budget
→ persisted/global active capacity
```

File/local 的 retry/idempotent coordinated create 在上述仲裁之后继续执行：

```text
→ process-local admission reservation
→ durable file write
→ process cache
→ removable local FIFO
```

普通无 key root 没有幂等/retry topology，仍在任何 durable write 前直接保留 local slot。SQL provider 使用 `Serializable` transaction、数据库 active capacity 与 durable Worker lease，不调用 process-local reservation。

| 场景 | 结果 | 是否创建/占用新容量 |
|---|---|---|
| same key + same parent/request 已存在 | `202`、`Idempotency-Replayed: true` | 否；不调用 local reservation |
| same key 绑定不同语义 | 既有 idempotency `409` | 否 |
| parent 已有 direct successor | `409 agent_job_retry_successor_exists` | 否 |
| 下一 attempt 超过预算 | `409 agent_job_retry_attempt_limit_reached` | 否 |
| persisted/global active capacity 满 | `429` queue full | 否 |
| File durable capacity允许但 process reservation暂不可用 | `429` queue full；记录 `coding_agent.job_submission.local_admission_unavailable` | 否；不得写文件/cache/FIFO |
| 所有检查通过 | `202` | File 在持有 reservation 时写文件，随后加入 cache/FIFO；SQL 原子提交 durable row |

attempt-limit ProblemDetails 固定为：

```text
HTTP 409 Conflict
type=urn:coding-agent:problem:retry-attempt-limit
code=agent_job_retry_attempt_limit_reached
retryable=false
maxAttemptsPerLineage=<effective configured value>
detail=The retry lineage has reached its configured attempt limit.
```

策略下调不会修改、删除或判坏已有 lineage；历史 attempt 即使高于新值仍保留可读和可审计，只禁止新的 successor。same-key exact replay 和 existing-successor conflict 仍优先。提高值可能重新允许尚无 successor 的 terminal tail 创建下一 attempt，因此只能在审查失败原因、外部副作用和成本预算后执行，不能把提高上限当作事故绕过手段。

所有 API Pod 必须部署相同的 `MaxAttemptsPerLineage`。该策略是 request-time 配置而不是 SQL 持久化字段；混合版本/混合配置会造成同一 lineage 的接受结果依赖负载均衡命中的 Pod。变更时应冻结或严格控制 submission，更新 reviewed 配置，完成全体 API coordinated rollout，逐 Pod 验证 effective config/image/revision 后再恢复流量。readiness 当前不证明跨 Pod 值一致，发布 Gate 必须显式检查。

监控 `coding_agent.job_retry.attempt_limit_rejections` 并关联 `code`、调用方、lineage root/tail、失败原因、successor conflict、queue depth 和成本/SLO。counter 增长通常表示调用方 retry policy 失控、预算过小或故障持续，不应自动提高上限。`coding_agent.job_submission.local_admission_unavailable` 只适用于 File/local coordinated create，持续增长表示 persisted active capacity 与本进程 admission reservation 漂移或取消/恢复路径异常；两个指标都不是 control-plane authority。

File provider 在单一 store 锁内完成稳定仲裁和 one-shot reservation。reservation 成功后才允许 durable write；write failure 必须释放；`Created` 返回时 reservation 必须仍持有。默认 `IAgentJobStore` policy-aware/coordinated overload 对不支持者 fail closed，生产自定义 non-durable provider 必须实现等价语义。SQL store 保持原 `Serializable` admission row/idempotency/parent/successor/capacity/insert 和 durable lease 设计。

### 11.9 Removable local FIFO、取消顺序与部署边界

旧 bounded `Channel<Guid>` 可在 queued cancellation 后留下 stale signal：已取消任务先释放 admission slot，而旧 signal 尚未被 Worker 消费；replacement 获得 slot并成功持久化后，仍可能因为 channel 满而无法 signal。不得用 unbounded channel 规避，因为连续“创建→取消”会造成不可删除 signal 无限增长。

当前 `LocalJobQueue` 使用 `LinkedList<Guid>` FIFO、JobId→node index 与 `SemaphoreSlim` availability。必须维持以下不变量：

1. local admission semaphore 是唯一 process-local capacity authority；FIFO 不配置第二个独立容量上限；
2. queued cancellation 先从 FIFO `TryRemove(jobId)`，再释放 admission slot；顺序不得颠倒；
3. Worker 只通过 `DequeueAsync` 消费，startup recovery 只通过同一 `Enqueue` 重建；
4. FIFO 条目最多对应当前 admitted queued jobs；反复取消不能留下 stale JobId/token；
5. persistence commit 后 cache/FIFO 仍是进程内步骤；crash 依赖 canonical File snapshots 在下次 startup recovery 重建，不能宣称文件系统与内存跨进程原子。

File/local provider 只允许单进程开发、测试或受控恢复，不得放在多 API/Worker 副本后，不得依赖共享 PVC 模拟 distributed queue。正式 Production 已要求 SQL Server durable leases；SQL 路径没有使用该 FIFO作为跨 Pod authority。若 Production 配置回退到 File provider，startup validator/部署 Gate 应阻断，而不是通过增大 `MaxQueueDepth` 接受风险。

本地证据包括 persisted-before-slot red/green、stale-signal red、removable FIFO `2/2` green、`AgentJobStoreTests 40/40` 与 `AgentJobsEndpointTests 50/50`。完整 Gate：Unit `1735 passed / 4 skipped / 0 failed`、Integration `1124 passed / 388 skipped / 0 failed`、Python `773 ran / 27 skipped / 0 failed`、Release `0 warnings / 0 errors`；locked restore、format、NuGet vulnerability audit、694-file text hygiene、Replay/cleanup/submission/release validators、actionlint `1.7.12`、ShellCheck `0.11.0` 与 Kubernetes `1.36.0` static manifest/artifact Gate 通过。Windows 主机没有 Bash，未独立执行 `bash -n`。2 个 configured SQL tests 及其他真实 SQL/Docker/Kubernetes/平台测试未配置而 skip，不计为通过；real API-server admission、live rollout、多副本/failover 和长期 load/soak 仍是发布前 Gate。

Replay tuple 保持 `openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.10 queued cancellation persistence barrier

File/local queued cancellation 不得把“内存已终态”或“FIFO 已删除”当成 durable commit。部署、代码审查和故障注入必须维持以下全序：

```text
mark terminal + persistence-pending
→ remove JobId from local FIFO
→ retain process-local admission slot
→ persist terminal snapshot
→ clear persistence-pending
→ release admission slot
```

约束如下：

1. FIFO删除阻止新的本地执行领取，但不能释放capacity；replacement必须等旧terminal snapshot持久化成功。
2. persistence失败时API调用失败，pending与slot保持；重复cancel重试同一terminal state，成功后才释放。
3. Worker可能已经取得fungible availability token；unstarted path必须检查pending，不能用该token竞态提前释放slot。
4. 若持久化失败后进程崩溃，磁盘仍可能是旧`Queued` snapshot，startup recovery会按durable事实恢复；失败请求没有durable acknowledgement。operator不得仅凭先前客户端看到的异常或进程日志认定取消已提交。
5. 该屏障只适用于单进程File/local manager。多API/Worker副本必须使用SQL中的durable cancellation intent、transaction、lease和fencing，不能依赖本地flag或共享PVC模拟。

升级/回归证据必须至少保留持久化失败、retry cancel、replacement fail-closed、Worker token竞态与正常replacement可执行场景。当前证据位于`artifacts/test-results/local-cancellation-persistence-*`，精确结果为`AgentJobStoreTests 41/41`、`AgentJobsEndpointTests 50/50`。

### 11.11 Developer-session cleanup reaper lease

完整Unit Gate已证明当前部署主机文件系统上的rename不能单独承担排他claim：并发测试曾得到`Expected 1 / Actual 2`，两个reaper可能同时领取并删除同一cleanup custody。File/local cleanup现在要求：

1. 在任何stale-claim recovery、untracked quarantine reconciliation、claim或delete前，验证`developer-session-cleanup/reaper.lease`不是directory/reparse point；
2. 以`FileMode.OpenOrCreate`、`FileAccess.ReadWrite`、`FileShare.None`、`FileOptions.WriteThrough`持有lease贯穿整个sweep；
3. 无法取得lease的竞争者立即返回零结果，记录`reaper-lease-unavailable`，不得执行半个sweep；
4. untracked quarantine准备写custody前重新确认目录仍存在；stale snapshot消失只记录`quarantine-disappeared`；
5. 进程退出/崩溃依靠OS关闭handle释放lease。文件可保留；后续reaper取得handle后继续现有stale-claim recovery。

该lease是cooperative local filesystem mutual exclusion，不是distributed fencing。它没有lease epoch、quorum或跨节点一致性，不能用于多Pod、RWX或多副本生产cleanup authority。正式Production仍要求SQL durable leases；若运行拓扑需要跨节点cleanup ownership，必须把claim/heartbeat/fence/settlement放入共享durable store并做真实failover验收。

最新证据：`workspace-cleanup-reaper-lease`中cleanup suite `92/92`、并发回归连续`25/25`；`workspace-cleanup-reaper-lease-full-gate`中Release `0 warnings / 0 errors`、Unit `1736 passed / 4 skipped / 0 failed`、Integration `1125 passed / 388 skipped / 0 failed`、Python `773 ran / 27 skipped / 0 failed`。Windows主机没有Bash，未独立执行`bash -n`；真实SQL Server、Docker、API-server admission、live Kubernetes、多副本/failover、RWX与长期load/soak仍是发布前Gate，当前skip/static结果不计为现场验收。

Replay tuple保持`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256`bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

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


### 11.12 Developer latest-mutation completion Gate

Production Worker 必须显式保持：

```text
Agent:RequireFreshDeveloperVerificationBeforeFinish=true
```

Kubernetes reviewed ConfigMap 对应：

```text
Agent__RequireFreshDeveloperVerificationBeforeFinish: "true"
```

生产启动在该值为 `false` 时 fail closed。不要通过关闭此开关处理模型不会结束、构建耗时或测试不稳定；应修复 build/test 工具、预算、隔离 runtime 或测试可靠性。允许关闭的唯一场景是非生产 legacy/compatibility 隔离测试。

完成协议如下：

1. 成功且产生实际 edit 的 `applyTextEdits` 递增 `WorkspaceMutationGeneration`，并使旧 build/test/getDiff 与 patch-receipt freshness 失效。失败或空 edit 不推进 generation。
2. 拥有 durable tool-session identity 的新 production round 使用 v4 marker `DeveloperFinishVerificationPolicy=bound-command-and-patch-receipts-after-latest-mutation/v4`。build/test observation 必须成功、`Command.Status=Succeeded`、`ExitCode=0`、executable identity 非空，并携带宿主签发且 exact matching 的 `developer-command-verification-receipt/v1`。
3. 最终 `getDiff` 必须成功并携带 `developer-final-patch-verification-receipt/v1`。receipt 必须精确绑定当前 tool-session identity、workspace ID/generation、deterministic inspection/getdiff operation 和 canonical patch set，且 `ChangeCount > 0`。路径、operation、文件集合、原/新内容、unified diff、reason 或 identity 漂移均拒绝；receipt 只保存 SHA-256 binding，不保存 raw source/diff。
4. 修改后完整回滚到 baseline 时，`session.Changes` 必须为空，`getDiff` 返回 `Success=false`。允许生成 `ChangeCount=0` 的审计 receipt 以证明“检查到空”，但它不能满足 v4 completion policy。不要用历史 `HasChanges=true` 代替 final patch 事实。
5. 没有 durable identity 的 non-durable session 继续使用 v2 command-backed policy。每个 prepared round 通过 frozen `PromptPayload` 固定语义；已 prepared 的 v3、v2、`build-test-after-latest-mutation/v1` 与无 marker round 分别保持 bound-command、command-backed、成功-observation 与 legacy 合同，恢复时不得追溯升级。
6. durable takeover 必须从 accepted action/observation 重建 command 与 patch expectation。最后一次源码 mutation 之后必须重新成功 build、重新成功 test，并对 exact final patch set 重新成功 `getDiff`，然后才允许 finish。
7. 监控 finish rejection 时应区分缺 build、缺 test、缺/错绑 command receipt、缺/错绑 patch receipt、empty/reverted patch、diff 未检查和后续 mutation 导致 freshness 失效；不得通过放宽权限、sandbox 或关闭生产开关来消除 rejection。

该 Gate 的证据范围严格限制为 Developer loop 内配置的 build/test command receipts 与 canonical final patch receipt。它不证明命令覆盖正确、测试环境与生产同构或外部副作用安全，也不替代 orchestrator validation、真实 Docker daemon、mandatory SQL Server、真实 Kubernetes/CSI lifecycle、GHCR digest/provenance/attestation、长期 soak 和 change-control。Windows static/fake/skipped 结果不得升级为 live 发布证据。

Replay tuple 保持冻结：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.13 Developer receipt signing readiness

Production Worker 必须同时保持：

```text
Agent:RequireAuthenticatedDeveloperVerificationBeforeFinish=true
DeveloperReceiptAuthentication:Enabled=true
DeveloperReceiptAuthentication:ExpirationWarningSeconds=604800
```

Kubernetes reviewed Worker ConfigMap 对应：

```text
Agent__RequireAuthenticatedDeveloperVerificationBeforeFinish: "true"
DeveloperReceiptAuthentication__Enabled: "true"
DeveloperReceiptAuthentication__ExpirationWarningSeconds: "604800"
```

`developer-receipt-authentication` 只注册到 Worker 的 `ready` 聚合；API-only host 不加载 signing material，也不注册该检查。状态语义如下：

1. authentication 被 active finish policy 要求，而 signer disabled、disposed、状态不可读取或能力不完整时为 `Unhealthy`；
2. trust bundle 尚未生效、已到期，或 signing key inactive/已撤销时为 `Unhealthy`；
3. signer 可用但距 `min(trust-bundle valid-until, signing-key revoked-at)` 小于等于 `604800` 秒时为 `Degraded`；
4. active 且剩余能力窗口大于七天时为 `Healthy`；
5. 非生产 Worker 若 active finish policy 不要求 authenticated receipt，则为 `Healthy`，但该例外不能用于 Production；
6. readiness endpoint 将 `Degraded` 与 `Unhealthy` 都映射为 HTTP `503`。不要把 `Degraded` 当作仍可继续领取新工作的宽限许可。

轮换与发布要求：

1. 在进入七天 warning horizon 前生成新的 signing key 与 trust bundle，使用新的 immutable/versioned `coding-agent-developer-receipt-signing-vNNNN` 和 `coding-agent-developer-receipt-trust-vNNNN` Secret；禁止覆盖旧 Secret；
2. 独立核对 bundle validity、key active/revocation 时间、严格递增 sequence、批准的 public key 与私钥匹配；不要把私钥、PEM、raw key ID 或签名写入日志/工单；
3. 更新 `DeveloperReceiptAuthentication__TrustBundleSha256`、`DeveloperReceiptAuthentication__MinimumTrustBundleSequence`，并更新 Worker Deployment 的 exact Secret 引用；
4. 运行静态 Kubernetes/repository contracts，通过变更审批后 rollout/restart Worker。当前 authenticator 不热加载，单独更新 volume/Secret 不会刷新已加载进程；
5. 逐 Pod 验证 `/health/ready` 恢复 `200`/`Healthy`，确认低敏感度 health data 中 can-sign、bundle-valid、key-active 与 sequence 符合批准 inventory，再观察新 receipt finish canary；
6. 保留旧 public trust material覆盖所有仍需验证的历史 receipt；只有在保留期、回放与回滚窗口都满足后，才按独立审批撤销/移除旧 key；
7. 如果 rollout 后仍为 `Degraded`/`Unhealthy`，停止新 Developer claim，保全旧/new Secret 版本、bundle、配置和 Pod 事件，回滚到完整且仍有效的上一套 versioned material；不得关闭 authenticated/fresh finish policy、降低 warning horizon 或篡改 sequence/digest 绕过。

readiness 只证明当前进程已加载 signer 的时间/revocation 状态；代码级 SQL/local pre-claim admission 已在 11.14 落地。它仍不证明真实 HSM/KMS、external signer、长期 soak、Kubernetes 多副本 rollout、跨副本 bundle sequence 一致性、active execution drain、HA/灾备或历史 receipt 验证链。

Replay tuple 保持冻结：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.14 Developer receipt pre-claim admission

Production Worker 的 receipt capability 同时控制 `/health/ready` 与新工作领取。运行语义固定为：

1. `NotRequired`/`Ready` 允许 claim；Production 正常情况下只能是 `Ready`；
2. `Expiring`、not-yet-valid、expired、signing-key inactive/revoked、disabled/unavailable 或状态读取异常全部拒绝；
3. `Expiring` 从剩余 capability window **小于等于 `604800` 秒**开始，既返回 readiness `503`，也停止新 claim；
4. composite gate 顺序为 deployment-route → Developer receipt → Docker；前序拒绝不会继续调用后续 gate；
5. deny reason 只允许固定低基数值，retry 为 30 秒；不要把动态异常或 material identity 放入标签；
6. API-only host 不注册 shared evaluator、receipt gate 或 `IWorkerExecutionAdmissionGate`。

该 gate 位于 durable/local run 与 decision-recovery 的 claim 之前。由于此处还没有可信任务类型，策略为 Worker 级 global fail-closed：receipt signer 不可用时，当前 Worker 的所有新 run/decision claim 都会暂停，而不仅是 Developer 类型。容量规划和轮换窗口必须考虑这一保守影响。

发布/轮换验收必须同时验证：

1. 在 signer 为 `Healthy` 时，Worker 可继续发生 run 与 decision claim；
2. 将测试时钟/材料推进到七天精确边界后，readiness 为 `503`，且新的 run/decision claim 计数保持为零；
3. 处于拒绝状态时不会继续探测 Docker gate，也不会在 metric reason 中出现异常正文、key ID、路径、digest、PEM 或签名；
4. rollout 到新 versioned immutable material 并恢复 `Healthy` 后，admission 在下一次有界检查中重新开放；
5. API-only Pod 不加载 signing material，也不出现 receipt admission 服务。

pre-claim gate **不取消 active execution**。进入 warning horizon 后预期行为是“停止新增、允许既有任务按当前 lease/heartbeat/finalization 合同收尾”，而不是强杀容器。若业务要求 signer 一旦失效就禁止既有 Developer task 完成，必须另行设计可恢复的 execution-time admission/fencing；不得把本 gate 宣称为该保证。

Replay tuple 保持冻结：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.15 Active execution Developer receipt signer recovery

pre-claim gate 不取消 active execution，因此 Production 还必须维持 execution-time signer failure contract：

1. authenticated durable Developer receipt 在 build/test 与 final patch 两条路径都必须 fail closed；`CanSign=false`、capability 读取失败或真实 `Sign()` 失败均禁止生成 unsigned receipt；
2. 故障只投影为固定 `developer_receipt_signing_unavailable`/30 秒 recovery，不得输出 key ID、路径、digest、PEM、签名、provider 原始错误或 inner exception；
3. durable Job 保持 `Running`，RunStatus 回到 `Planning`，RunAttempt 保持 `Running`，Developer step/command journal 保留既有 `Prepared`/`Verified` 事实；
4. Worker 持久化 `job.developer-receipt-signing-recovery-scheduled` 与 `NextAttemptAt` 后必须释放 lease；下一 Worker 只有取得更高 fencing token 才能继续；
5. takeover 必须沿用同一 RunId、RunAttemptId、attempt number 与 server-authoritative deadline。已经 `Verified` 的物理 restore/build/test 不得再次 dispatch；
6. 用户 cancellation 是独立 durable intent，不得被 30 秒 not-before 永久阻塞；正常 store claim 应允许 cancellation 立即进入 fenced terminalization。

发布验收至少检查：

- `coding_agent.developer_receipt_signing.recoveries` 在注入故障时增长，`coding_agent.developer_receipt_signing.recovery_delay` 记录固定 30 秒；
- signer 故障后 Job 为 `Running/Planning`、有 `NextAttemptAt`、无 `job.failed`/`job.manual-recovery-required`，且当前 lease 已释放；
- signer 恢复后同一 RunAttempt 被新 fence takeover并成功，既有 command dispatch count 不增加，最终 receipt 为 authenticated；
- legacy/non-authenticated 环境仍可按兼容合同生成 unsigned receipt，但 Production 不得关闭 authenticated/fresh finish policy来取得该行为；
- 连续 outage、deadline 到期、cancellation、host drain、lease renewal loss、SQL failover 与 rollout/rollback 竞争均在 staging 完成故障注入。

出现 recovery metric 持续增长时，先按运维手册第 12 节恢复 versioned immutable signing/trust material或 external signer；不要手工 retry Job、清除 journal、伪造 receipt、降低 trust sequence、延长已签 bundle或关闭 authentication。

Replay tuple 保持冻结：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.16 External signer adapter production contract

本轮只提供 external signer 的应用边界，尚未注册任何 AWS/Azure/GCP/HSM adapter。选择 provider 并进入部署前，adapter 必须满足：

1. override `IDeveloperReceiptAuthenticator.SignAsync`，使用 provider 官方异步 SDK 与传入 cancellation token；禁止 `.Result`、`.Wait()`、`GetAwaiter().GetResult()` 或在线程池中包装同步网络调用；
2. 为每次远端签名设置有界 provider deadline，且总 SDK retry budget 必须小于当前 Worker execution/finalization 剩余预算；caller cancellation 优先，不能被 provider retry或 30 秒 durable recovery吞掉；
3. 只将明确 transient 的 timeout、429/throttle、503/unavailable、连接中断或 HSM session loss 转换为 `DeveloperReceiptAuthenticationProviderUnavailableException`。转换后的异常必须使用固定正文且无 inner exception；未知 SDK exception、认证/授权错误、invalid key/version/algorithm、输入/配置/程序错误不得无限 retry；
4. provider endpoint、key URI/version、request/correlation ID、HTTP/RPC body、credential、signature、receipt subject、PEM 和 SDK exception正文不得进入 Job、event、observation、metric label 或普通应用日志。允许低基数 provider family、stable classification 与 outcome；敏感诊断只能进入经过批准的 provider-side audit；
5. `Verify` 必须使用本地 pinned trust bundle/historical public key，不得在 finish/replay 路径调用远端 signer；否则 provider outage 会同时破坏历史 receipt verification与 durable replay；
6. adapter 的 readiness/runtime status 必须来自有界、低敏感度、可缓存的 capability state，不能让每次 `CanSign` property访问执行无界网络 I/O；claim gate 与 actual sign 的 TOCTOU 仍由 active recovery合同处理；
7. 发布前必须完成真实 provider staging：正常签名、token cancellation、deadline、429/503、连接 reset、credential expiry、key disabled/revoked、partial success、retry exhaustion、mixed old/new public trust bundle、多 Worker rollout/rollback和至少一个长期 outage soak；
8. 真实 evidence 必须证明 authenticated v3 receipt可由本地 verifier验证、provider failure不会产生 unsigned receipt、cancellation不会产生 recovery event、classified transient failure会在 30 秒 not-before 后由更高 fence继续同一 RunAttempt，且既有 `Verified` command不重放。

当前 process-local ECDSA 路径继续受原合同支持；异步默认实现只是 source compatibility，不是 remote provider 的许可。没有具体 adapter、真实 service evidence 与上述 Gate 时，Production 配置不得声称使用 external signer/HSM/KMS。

Replay tuple 保持冻结：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.17 Developer receipt signing durable recovery budget

Production Worker 的自动恢复配置必须显式审核，仓库默认值为：

```text
AgentJobs__DeveloperReceiptSigningRecoveryInitialBackoffSeconds=30
AgentJobs__DeveloperReceiptSigningRecoveryMaxBackoffSeconds=300
AgentJobs__DeveloperReceiptSigningRecoveryMaxAttempts=5
AgentJobs__DeveloperReceiptSigningRecoveryJitterRatio=0.2
```

部署合同：

1. initial 不得低于 30 秒；max 不得短于 initial；jitter 只能是有限 `0..0.5` 且实现必须只增加 delay，不能让 retry早于指数 base delay。不要通过降低 initial掩盖 external signer SLA或制造 claim hot loop。
2. `DeveloperReceiptSigningRecoveryCount` 是 durable Job事实，不能在 rollout、重启、failover、SQL migration或人工处置中重置。历史 snapshot缺失该字段按 `0` 兼容；负数或反序列化异常必须阻断启动/claim。
3. `MaxAttempts=5` 表示允许 5 次 scheduled automatic recovery；第 6 次观察到 typed transient failure时进入 exhaustion。`MaxAttempts=0` 表示第一次 transient failure立即 fail closed到 `ManualRecovery`。
4. scheduled recovery 必须持久化 `NextAttemptAt`、attempt-bearing `job.developer-receipt-signing-recovery-scheduled` 并释放 lease；replacement Worker仅在 due time后以更高 fencing token继续同一 RunAttempt。已 `Verified` command不得重新物理 dispatch。
5. exhaustion 必须清空 `NextAttemptAt`，记录 `job.developer-receipt-signing-recovery-exhausted` 和 counter `coding_agent.developer_receipt_signing.recovery_exhausted`，只完成一次 fenced `ManualRecovery` finalization；不得再自动 claim、手工递增/清零 count或 unsigned downgrade。
6. 告警至少覆盖：任意 exhaustion为 page；recovery count接近 max为 warning；scheduled event逾期两个 poll周期仍无 takeover为 page；exhausted Job再次 orchestrate、同一 verified command重放或出现 unsigned Production receipt按 P0处理。
7. 发布前必须用与生产相同配置完成：连续 typed outage直到 exhaustion、Worker restart/failover、same-attempt fence takeover、用户 cancellation绕过 not-before、deadline竞争、旧 snapshot兼容、负数 snapshot拒绝和 exhausted Job静默观察。真实 provider还需独立验证 SDK deadline/retry、429/503/session loss与 credential/key状态。

本地 Gate 已证明代码/配置/静态 manifest合同，不证明真实 KMS/HSM或多 Worker外部依赖行为。没有 vendor adapter与真实 staging evidence时，Production external signer仍不得宣称完成验收。

Replay tuple 保持冻结：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.18 External signer 进程内有界执行部署合同（2026-08-26，星期三）

Production Worker必须显式保留以下 bounded boundary配置；当前仓库默认值为：

```text
DeveloperReceiptAuthentication__SignTimeoutSeconds=10
DeveloperReceiptAuthentication__SignCancellationGraceSeconds=2
DeveloperReceiptAuthentication__MaxConcurrentSignOperations=2
```

部署合同：

1. 该配置建立的是**每个 Worker进程内**的有界执行/隔离，不是 Deployment总并发、跨 Worker semaphore、provider account quota或 durable operation fence。扩容副本会线性增加潜在物理 signer并发；上线前必须把 `replicas × MaxConcurrentSignOperations × SDK internal attempts`纳入 provider quota与故障预算。
2. soft timeout到期后先 signal provider token；`SignTimeoutSeconds + SignCancellationGraceSeconds`到期才向 caller fail closed。不得把 grace理解为第二次 retry，也不得让 SDK自身 timeout/retry超出外层 hard deadline。
3. slot只有在 **provider task settlement、`CancellationToken` callback drain、CTS dispose** 全部完成后才释放。hard deadline、caller cancellation、boundary failure或 host shutdown都不能凭 logical request结束提前归还；阻塞的 cancellation callback同样占用 slot。
4. `MaxConcurrentSignOperations`饱和时立即返回 typed provider unavailable并进入既有受预算约束的 workflow recovery，不创建无界本地 waiter。禁止通过提高副本数、无限增大 concurrency、缩短 recovery delay或关闭 authentication掩盖持续饱和。
5. 同步 `Sign(...)`只用于兼容既有调用者，并会阻塞等待同一个 bounded `SignAsync(...)`路径，因此不得再直接绕过 semaphore/deadline；正式 `DeveloperToolExecutor`仍必须使用 async入口。vendor adapter不得在 async入口执行同步网络 I/O；现有 `Task.Run`只是同步前置阻塞的 bounded quarantine。
6. `DeveloperReceiptAuthenticationBoundaryStartupValidator`由 `AddCodingAgent`直接注册并必须随每个正式 API/Worker host启动；composition root不得删除 mandatory `IHostedService`。validator读取最终 options和最终公开 authenticator，enabled时必须是 bounded wrapper，disabled时必须是精确 fail-closed singleton；自定义 DI、测试替身或未来 vendor集成不得在 `AddCodingAgent`后替换公开 service，adapter必须被组装到 wrapper内部。
7. rolling update/termination必须允许 retained operation与 cancellation callback drain完成；inner provider只在物理 signing operation与已进入 inner的 status/verify调用全部归零后 dispose。不得把 Pod重启当作“清空 slot”的常规恢复，因为当前没有跨 Worker durable provider-operation fencing，旧远端请求的最终状态可能未知。
8. 至少采集并告警：`coding_agent.developer_receipt_signing.provider_deadlines`、`provider_abandonments`、`provider_admission_rejections`、`provider_slots.in_use`、`provider_slots.abandoned_retained`。持续 `concurrency-saturated`、`hard-deadline`、`boundary-failure`或 `cancellation-drain`必须阻断放量；metric label只能使用实现中冻结的低基数 outcome/reason。
9. 发布前真实 external signer Gate必须覆盖正常 authenticated sign/local verify、soft/hard deadline、caller cancellation、provider忽略 token、阻塞 cancellation callback、429/503/session loss、credential expiry、key disabled/revoked、SDK retry exhaustion、process crash、rolling replacement、至少两个 Worker并发与长期 outage soak。必须证明没有 unsigned fallback、没有 verified command重放，也没有通过扩容制造无界 orphan provider work。
10. 当前仓库**没有真实 AWS/Azure/GCP/HSM adapter**，也**没有跨 Worker durable operation fencing**。现有 File/SQL Job state、lease/fencing和 recovery count只约束 workflow，不提供远端 KMS/HSM operation唯一性。没有 provider request identity/audit/settlement reconciliation前，不得将 external signer配置标记为已生产验收。
11. static/skipped Gate只验证代码、配置、manifest和测试合同；不等于真实 KMS/HSM、SQL Server、Docker daemon、目标 Kubernetes、CSI/identity、网络策略、多副本/failover或容量/故障验收。整体生产化仍未完成。

官方 GitHub参考：

- [Azure Key Vault `CryptographyClient`](https://github.com/Azure/azure-sdk-for-net/blob/main/sdk/keyvault/Azure.Security.KeyVault.Keys/src/Cryptography/CryptographyClient.cs)
- [AWS KMS `IAmazonKeyManagementService`](https://github.com/aws/aws-sdk-net/blob/master/sdk/src/Services/KeyManagementService/Generated/IAmazonKeyManagementService.cs)
- [Google Cloud KMS generated client](https://github.com/googleapis/google-cloud-dotnet/blob/main/apis/Google.Cloud.Kms.V1/Google.Cloud.Kms.V1/KeyManagementServiceClient.g.cs)
- [Temporal .NET `ActivityExecutionContext`](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Activities/ActivityExecutionContext.cs)

Replay tuple保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.19 Retained signer capacity readiness与恢复配置（2026-08-26，星期三）

生产Worker必须同时固定以下配置：

```text
DeveloperReceiptAuthentication__SignTimeoutSeconds=10
DeveloperReceiptAuthentication__SignCancellationGraceSeconds=2
DeveloperReceiptAuthentication__MaxConcurrentSignOperations=2
DeveloperReceiptAuthentication__SignCapacityRecoveryStabilitySeconds=30
```

部署与放量合同：

1. `SignCapacityRecoveryStabilitySeconds`默认30秒、允许1至300秒；生产ConfigMap固定30。它使用单调时间验证capacity稳定，不受UTC/NTP墙钟跳变影响。禁止为追求吞吐把它设为0、在manifest中删除，或在未完成故障分析前缩短。
2. 普通短时并发占满`MaxConcurrentSignOperations`不会把Worker标记为unready；新增调用只会立即得到既有`concurrency-saturated` provider-unavailable。只有全部slots都被hard-deadline、caller-cancelled、boundary-failure或cancellation-drain等retained physical work占据时，runtime才进入`SigningCapacitySaturated`。
3. Saturated时`CanSign=false`、`/health/ready`返回503，pre-claim gate拒绝新run/decision claim。readiness只排空新流量，不应触发liveness重启；禁止把restart当作释放远端operation的常规手段。
4. 任一retained operation物理settlement并完成slot释放后进入`SigningCapacityRecovering`。此时已领取工作可以使用恢复的slot继续生成authenticated receipt，但readiness和新claim仍保持drained，直到连续30秒不再full-retained saturation。
5. Recovering窗口内再次达到full-retained saturation会重置窗口。发布系统不得只看`CanSign=true`就恢复流量；必须等待health回到Ready并确认transition、retained gauge和provider audit共同稳定。
6. 至少采集：`coding_agent.developer_receipt_signing.provider_capacity_transitions{state=ready|saturated|recovering}`、`provider_slots.in_use`、`provider_slots.abandoned_retained`、`provider_deadlines`、`provider_abandonments`、`provider_admission_rejections`。transition counter只有`state`tag；不得加入Pod、key URI、endpoint、receipt subject、exception或其他高基数/敏感标签。
7. 告警建议：首次`saturated`立即page并暂停放量；`recovering`持续超过`2 × SignCapacityRecoveryStabilitySeconds`、在15分钟内反复`saturated ↔ recovering`、retained gauge不下降或capacity transition与gauge不一致均按provider boundary事故处理。恢复必须要求至少一个完整稳定窗口和provider-side审计，而不是仅等待retry。
8. capacity是每Worker进程本地状态。容量评审必须按`replicas × MaxConcurrentSignOperations × vendor SDK internal attempts`计算最坏总并发；HPA/手工扩容不能用来绕过retained saturation，否则可能线性放大unknown remote work。
9. Kubernetes contract validator已要求精确值30并通过mutation tests拒绝缺失/漂移。任何修改timeout/grace/concurrency/stability都必须一起更新appsettings、Production appsettings、ConfigMap、validator、测试、容量模型、runbook与批准证据。
10. 真实external signer发布Gate仍必须覆盖provider credentials、key disabled/revoked、429/503、SDK retry/timeout、网络分区、进程crash、rolling replacement、至少两个Worker并发和长期outage/soak，并证明没有unsigned fallback或verified command重放。
11. 当前没有真实AWS/Azure/GCP/HSM adapter、跨Worker durable remote-operation fencing或crash后settlement reconciliation；因此本轮只完成process-local admission hardening，不能标记external signer或整个agent已通过正式生产验收。
12. Replay tuple保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.20 Signing slot release invariant发布合同（2026-08-26，星期三）

1. `SemaphoreSlim.Release()`成功是capacity恢复的强制提交点。只有release成功后，Worker才可减少`provider_slots.in_use`/`provider_slots.abandoned_retained`并进入Recovering；任何实现、adapter或未来重构不得把catch后的logical settlement当作slot归还。
2. release失败必须保持readiness 503和pre-claim drain，并拒绝直接sign；配置reload、30秒stability window、其他operation settlement或health probe均不得自动清除fault latch。
3. 必须采集`coding_agent.developer_receipt_signing.provider_capacity_invariant_failures{reason=slot-release-failed}`并对任意非零值立即P0 page。`provider_admission_rejections{reason=capacity-invariant-failure}`用于确认故障后没有新provider调用；标签不得扩展为exception/key/endpoint/Pod UID等高基数或敏感值。
4. 发布Gate必须注入一次over-release/slot-release failure，证明capacity持续Saturated、`CanSign=false`、新sign不进入inner provider、gauges不虚假下降且transition不会进入Recovering/Ready。
5. 故障后的replacement必须受变更审批控制。replacement前保全Job/RunAttempt、fencing token、Worker revision、retained reason和provider audit时间窗；replacement后确认没有verified command重放或语义重复签名，再逐步恢复。
6. HPA扩容、手工加副本、人工改gauge或关闭authenticated receipt均不是恢复方案。每个replacement/new replica都有独立slots，且当前没有跨Worker durable provider-operation fencing，盲目扩容会放大unknown remote work。
7. 本轮静态发布证据：locked restore、format、Release build `0 warnings / 0 errors`、Unit `1886/4 skipped`、Integration串行复验`1167/388 skipped`、Python `866/27 skipped`、742-file text hygiene、Replay preflight，以及Kubernetes `1.36.0` Windows Gate attempt `local-20260826-signer-slot-release-invariant`。本轮首次并行产生7个缺失render artifact的编排失败，Gate完成后未改代码串行重跑全部通过；该临时串行规避已在11.21由attempt-bound verified read取代。
8. 当前仓库没有真实AWS/Azure/GCP/HSM adapter、provider request identity或crash reconciliation。该合同只保证本地capacity invariant fail closed，不构成真实external signer或整体agent生产验收。
9. Replay tuple保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.21 Attempt-bound generated Kubernetes artifact合同（2026-08-26，星期三）

1. `artifacts/kubernetes/rendered-base.yaml`与`validation-input.yaml`是Kubernetes Gate的generated output，不是稳定source file。任何并发消费者必须先读取同目录`gate-status.json`，且只接受schema `coding-agent-kubernetes-gate-artifacts/v1`、非空attempt ID和`state=passed`。
2. status中的目标文件记录必须恰好一条，`length>0`且SHA-256为64位lowercase十六进制。消费者必须按“status-before → payload → status-after”读取，并要求两次status exact bytes相同后验证payload长度与摘要；随后才允许strict UTF-8解析。
3. `state=running`代表新attempt尚未发布，消费者可在60秒上限内等待。文件/目录暂时不存在、I/O冲突或status JSON正处于原子替换窗口可重试；`failed`、未知state、schema/binding/hash漂移不得重试成通过。
4. 2026-08-26故意并行复验：定向attempt `local-20260826-kubernetes-artifact-read-barrier`和全量attempt `local-20260826-kubernetes-artifact-read-barrier-full`均通过，Integration同时`1167 passed / 388 skipped / 0 failed`。上一轮首次并行造成的7个瞬时缺失未复现；locked restore、format、Release build `0 warnings / 0 errors`、Unit `1886/4 skipped`、Python `866/27 skipped`、742-file text hygiene与Replay preflight也通过。
5. 11.20中的“不得并行”是修复前的临时规避，现已废止。Integration与manifest Gate可并行执行，前提是所有generated artifact消费者都使用上述verified read；任何直接`File.ReadAll*`绕过均应由review/测试拒绝。
6. GitHub `upload-artifact`的immutable/unique artifact原则是本合同的参照，但本地屏障不替代GitHub真实runner上传下载、artifact retention/custody、kind、目标集群admission或rollout验收。

发布阻断条件：status超过60秒仍不稳定；status不是passed；attempt为空；目标binding非唯一；status在读取期间变化；length/SHA-256不匹配；payload不是strict UTF-8；或发现新的直接generated-artifact读取路径。任何一项均不得用串行重跑掩盖。

Replay tuple保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.20 Azure Key Vault Developer receipt signer部署合同（2026-08-26，星期三）

`azure-key-vault`是Worker-only可选生产provider。仓库base manifest仍显式保留`local-pem`，平台切换到Azure时必须由受审overlay一次性替换完整配置和Pod material；禁止只改`Provider`后留下本地private-key mount或缺失Workload Identity token。

Azure配置必须同时满足：

```text
DeveloperReceiptAuthentication__Enabled=true
DeveloperReceiptAuthentication__Provider=azure-key-vault
DeveloperReceiptAuthentication__SigningKeyPath=<absent>
DeveloperReceiptAuthentication__TrustBundlePath=/opt/coding-agent/developer-receipt-trust/trust-bundle.json
DeveloperReceiptAuthentication__TrustBundleSha256=<exact lowercase SHA-256>
DeveloperReceiptAuthentication__MinimumTrustBundleSequence=<approved positive sequence>
DeveloperReceiptAuthentication__AzureKeyVaultKeyUri=https://<3-24-char-vault>.vault.azure.net/keys/<key-name>/<32-lower-hex-version>
DeveloperReceiptAuthentication__AzureSigningKeyId=<64-lower-hex SPKI SHA-256 in trust bundle>
DeveloperReceiptAuthentication__AzureTenantId=<canonical tenant UUID>
DeveloperReceiptAuthentication__AzureClientId=<canonical workload application UUID>
DeveloperReceiptAuthentication__AzureFederatedTokenFilePath=/var/run/secrets/coding-agent/azure/federated-token
DeveloperReceiptAuthentication__AzureEgressProxyEndpoint=http://coding-agent-egress-proxy.coding-agent-egress.svc.cluster.local:3128
DeveloperReceiptAuthentication__AzureNetworkTimeoutSeconds=5
DeveloperReceiptAuthentication__AzureMaxRetries=2
DeveloperReceiptAuthentication__AzureRetryDelayMilliseconds=200
DeveloperReceiptAuthentication__AzureMaxRetryDelayMilliseconds=2000
DeveloperReceiptAuthentication__ProviderProbeIntervalSeconds=30
DeveloperReceiptAuthentication__SignTimeoutSeconds=10
DeveloperReceiptAuthentication__SignCancellationGraceSeconds=2
DeveloperReceiptAuthentication__MaxConcurrentSignOperations=2
DeveloperReceiptAuthentication__SignCapacityRecoveryStabilitySeconds=30
```

部署要求：

1. 只向Worker ServiceAccount投射audience为`api://AzureADTokenExchange`的短期service-account token；`automountServiceAccountToken=false`保持不变。token文件必须是canonical absolute path，Worker可读但不得进入API、sandbox、init output、support bundle或artifact。
2. 为exact namespace/ServiceAccount subject建立Entra federated identity credential，并把tenant/client/issuer/audience/subject作为外部change-control evidence。禁止`DefaultAzureCredential`、client secret、共享证书或跨环境复用identity。
3. Key Vault启用RBAC data-plane模式。首选在exact key resource scope创建custom role，唯一`DataActions`为`Microsoft.KeyVault/vaults/keys/sign/action`；不得授予secret read、key read/list、decrypt、wrap/unwrap、create/update/delete/rotate、role assignment或control-plane Contributor。若平台暂时只能使用内置`Key Vault Crypto User`，必须把其更宽权限记录为release exception和限期整改项。
4. Key URI必须固定具体version，禁止`latest`或无version URI。key必须是P-256且允许ES256 sign；release inventory同时绑定vault/key/version、public SPKI SHA-256、trust-bundle raw SHA-256、bundle sequence和change ID。
5. Entra token endpoint与`*.vault.azure.net:443`都必须通过受审CONNECT proxy。Worker NetworkPolicy只允许proxy Service；proxy ACL只允许批准tenant登录endpoint和exact vault hostname，拒绝任意CONNECT、明文转发、TLS interception、credential logging和响应body capture。当前代码不从系统proxy环境推断授权。
6. Azure provider部署不得创建或挂载`coding-agent-developer-receipt-signing-*` private-key Secret；local public trust bundle仍必须使用immutable versioned Secret和digest pin。切回`local-pem`时反向要求完整、原子地恢复private-key material并删除Azure-only字段/token projection。
7. `DeveloperReceiptAuthenticationPossessionStartupValidator`、`DeveloperReceiptAuthenticationProviderRecoveryService`和boundary validator都是mandatory hosted services。transient startup outage允许Pod存活但`/health/ready=503`且claim drained；permanent auth/RBAC/key/result/trust失败必须阻止启动或保持永久unavailable，不能靠无限probe制造green。
8. 发布Gate必须在隔离staging执行真实possession、签名/本地验签、429/503/network timeout、401/403、wrong key version、disabled key、proxy deny、token rotation、Pod restart和rollback。保存Key Vault audit、proxy allow/deny、Pod readiness、availability transitions、sign latency与durable recovery evidence，且不得包含digest/signature/token。
9. rollout顺序固定为：新key version和public bundle审批 → RBAC/federation/proxy先验验证 → 新immutable trust Secret与配置部署 → 单Worker canary possession/receipt Verify → drain/rollout → 保留旧version和public key覆盖回滚/历史验证窗口。不得先disable旧key再验证新路径。
10. 当前依赖锁为`Azure.Identity 1.14.2`加自有REST adapter。NuGet通道恢复后，迁移官方`Azure.Security.KeyVault.Keys.CryptographyClient`必须作为独立变更，不能顺带改变retry、proxy、redaction、P1363、exact-kid或local reverify合同。

以下任一项阻断正式发布：identity/RBAC/proxy evidence缺失；使用unversioned key；Worker仍挂载本地private key；startup probe被删除；permanent错误持续reprobe；availability metric出现动态tag；Key Vault返回未本地验签即写入receipt；live staging未执行；或完整仓库Gate未通过。

本轮只有定向`54 passed / 0 failed`，尚未完成本轮完整Unit/Integration/Python/Kubernetes/Replay Gate及真实Azure验收，因此不得据此宣称整体Agent已经正式生产就绪。

Replay tuple保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


## Azure Key Vault Kubernetes overlay 发布补充（增量复核日期：2026-08-26）

`deploy/kubernetes-overlays/azure-key-vault` 是受审示例 overlay，不是可直接部署的环境配置。发布系统必须在一个 change set 中替换 vault/key/version、signing-key ID、tenant/client、trust-bundle Secret/digest/sequence 和环境专用 proxy identity；任一 placeholder（包括全零 digest/ID 和示例 UUID）仍存在都必须阻断 apply。

### 原子切换与挂载不变量

Azure rollout 必须同时满足：

1. Worker ConfigMap 选择 `DeveloperReceiptAuthentication__Provider=azure-key-vault`，source patch 用 YAML `null` 删除 `DeveloperReceiptAuthentication__SigningKeyPath`，rendered ConfigMap 中该 key 完全不存在。
2. local private-key materializer init container、source/material volume、private-key Secret 和 `/opt/coding-agent/developer-receipt-signing` mount 全部从 rendered Deployment 消失。
3. digest-pinned public trust bundle Secret、read-only `subPath` mount、digest、minimum sequence 和 provider probe interval 保持不变；远端 signer 返回必须继续由该 bundle 本地验签。
4. `automountServiceAccountToken: false` 保持不变，只给 Worker 显式投射 audience `api://AzureADTokenExchange`、`expirationSeconds=3600` 的 token，并挂载到 `/var/run/secrets/azure/tokens/azure-identity-token`。
5. tenant/client 必须同时出现在 ServiceAccount annotation 与 ConfigMap，并 exact 相等。禁止 client secret、`DefaultAzureCredential` fallback 和 webhook/ambient environment 注入成为应用正确性的必要条件。
6. Entra 与 Key Vault 流量只能通过受审的显式 HTTP CONNECT proxy。不得把 `HTTP_PROXY`、`HTTPS_PROXY`、`ALL_PROXY` 或 `NO_PROXY` 当成授权配置，也不得为 Worker 开放任意 direct Internet egress。

修改 `volumeMounts` patch 时必须使用 Kubernetes strategic-merge key `mountPath`。本轮已验证：按 `name` 删除 private-key mount 会让 Kustomize 替换整个应用 mount list，静默删除 workspace、deployment route、Docker TLS、OTLP TLS 和 public trust bundle。当前 patch 只按 `/opt/coding-agent/developer-receipt-signing` 删除，并由 mutation test 固定该回归。

### 发布前静态 Gate

Windows：

```powershell
$env:CODING_AGENT_KUBERNETES_TOOL_CACHE = '<reviewed-cache>'
$env:CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID = '<unique-attempt-id>'
powershell -NoProfile -ExecutionPolicy Bypass `
  -File tools/ci/validate_kubernetes_manifests.ps1 .
```

Linux release runner：

```bash
export CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID='<unique-attempt-id>'
bash tools/ci/validate_kubernetes_manifests.sh .
```

Gate 的顺序必须保持：render base → render Azure overlay → source/rendered Azure contract → base 与 overlay strict kubeconform → base 与 overlay kube-linter → terminal artifact commit。`artifacts/kubernetes/` 的受审 exact 7-file 集合为：

- `rendered-base.yaml`
- `rendered-azure-key-vault-overlay.yaml`
- `validation-input.yaml`
- `kubeconform.json`
- `kube-linter.json`
- `kubernetes-schema-bundle.json`
- `toolchain-and-input-sha256.txt`

`gate-status.json` 是 terminal custody document，不计入上述 payload file count；它必须绑定同一 attempt、`state=passed`、每个 payload 的长度与 SHA-256。source 或 rendered validator、schema、lint、artifact exact-set 中任一失败都禁止上传为 passed evidence。

### 环境绑定 Azure release manifest Gate（增量复核日期：2026-08-27）

仓库 Gate 产出的 `rendered-azure-key-vault-overlay.yaml` 仍是包含 placeholder 的结构样例，只能证明 source/rendered 结构、schema、lint 与 artifact custody；它不是生产发布物。外部 release orchestrator 必须先生成最终环境绑定 manifest，再创建 schema 为 `coding-agent-azure-key-vault-release-expectations/v1` 的批准文件。该文件必须绑定 exact source commit、change ID、rendered manifest SHA-256、Namespace、Worker Deployment/ServiceAccount、federated subject、tenant/client UUID、versioned Key Vault URI、signing-key ID、projected-token audience/path/expiration、显式 CONNECT proxy，以及 versioned trust Secret/digest/minimum sequence。

同时必须创建 strict `coding-agent-azure-key-vault-release-toolchain/v1` manifest，绑定同一 source commit、`coding-agent-azure-key-vault-release-expectations/v1` schema、validator exact repository-relative path/SHA-256 和 overlay helper exact path/SHA-256。expectations JSON 与 toolchain manifest 都不能自我批准；受保护 change-control 必须在两个 JSON 之外分别固定 exact byte SHA-256，并把 expected source commit 与 change ID 作为独立 CLI 输入：

```bash
python3 tools/ci/validate_azure_key_vault_release_manifest.py \
  --manifest "$RELEASE_RENDERED_MANIFEST" \
  --expectations "$APPROVED_AZURE_EXPECTATIONS" \
  --toolchain-manifest "$APPROVED_AZURE_TOOLCHAIN" \
  --expected-expectations-sha256 "$APPROVED_EXPECTATIONS_SHA256" \
  --expected-toolchain-manifest-sha256 "$APPROVED_TOOLCHAIN_SHA256" \
  --expected-source-commit "$APPROVED_SOURCE_COMMIT" \
  --expected-change-id "$APPROVED_CHANGE_ID"
```

`validate_azure_key_vault_release_manifest.py` 对 expectations、toolchain manifest 和 manifest 做 stable regular-file double read，拒绝 symlink/reparse/hardlink、BOM、CRLF、无 final LF、duplicate/extra property、post-validation replacement 和 digest drift；它还验证当前 validator 与 overlay helper exact bytes，helper 只从已验证 snapshot 编译执行，结束前再次复核 toolchain/source identity。同时拒绝示例 UUID、`replacevault`、unversioned/all-zero key version、全零 signing/trust digest、`v0000` trust Secret、proxy credentials、all-zero source commit、额外 Developer receipt 设置、任何位置的 local private-key material、ambient proxy/client secret、ServiceAccount identity drift、token audience/path/expiration/file-mode drift，以及 public trust mount/Secret/digest drift。

### Azure release verifier toolchain 绑定（增量复核日期：2026-08-27）

release orchestrator 必须先由受保护 launcher、固定 verifier image 或等价外部信任根验证将要执行的 entrypoint/toolchain digest，再启动 validator。仓库内 Python 进程对自身文件的 hash 属于 defense in depth，不能把“任意 workspace code 自己打印 passed”提升为 provenance。toolchain manifest、其外部 SHA-256、launcher/image identity、validator/helper bytes、source commit 与最终 stdout/stderr 必须进入同一不可变 release record；任一值变化都要重新审批，禁止复用旧 digest。

两个 validator 的职责不得混淆：

1. `validate_azure_key_vault_overlay.py` 验证仓库 placeholder 示例的 source patch 和 Kustomize rendered 结构；
2. `validate_azure_key_vault_release_manifest.py` 验证最终环境绑定 manifest，并必须拒绝 placeholder；
3. 后者只覆盖 Azure signer release boundary，不替代 application/sandbox image digest、deployment route、TLS Secret、SQL、NetworkPolicy、storage class 等 base placeholder 的替换、签名发布和 target-cluster acceptance。

release orchestrator 必须从受保护 source commit 运行该工具，并把 final manifest、expectations/toolchain 原始 bytes、两个外部 SHA-256、受保护 launcher 或 verifier-image identity、source commit、change ID 与 validator 结果作为同一 release record 保存。任何一个值只从 JSON 自述读取、未由外部控制面固定，均不得 apply。

### 本轮本地证据与发布边界

2026-08-26 完整本地串行 Gate 实际结果：

- locked restore 通过；format verify 通过；
- Release build `0 warnings / 0 errors`；
- Unit `1930 passed / 4 skipped / 0 failed`；
- Integration `1167 passed / 388 skipped / 0 failed`；
- Python `888 ran / 27 skipped / 0 failed`，其中 Azure overlay mutation `18 passed / 0 failed`；
- repository text hygiene `755 files`；
- Replay、cleanup rollback、submission admission、release pushed-digest preflight 全部通过；
- Windows Kubernetes attempt `local-full-gate-20260827-1` 通过 Kubernetes `v1.36.0` fixed 9-schema bundle、base/Azure render、source/rendered validator、strict schema/security lint 和 7-file artifact custody。

本机 NuGet feed 仍可能 TLS EOF，本轮 restore 因此使用 `--ignore-failed-sources -p:NuGetAudit=false`；这只是本地环境绕行，`.github/workflows/production-ci.yml` 与 `.github/workflows/release-image.yml` 的独立 NuGet vulnerability audit 不得删除、跳过或降级。Linux manifest script 已接线，但当前 Windows 环境没有 `bash.exe`，必须由 Ubuntu CI 真实执行。

上述证据仍不允许正式发布。进入 production 前至少还要完成：真实 Entra federation；exact ServiceAccount subject；key-resource-scope sign-only RBAC；approved CONNECT proxy ACL 与 NetworkPolicy；真实 possession/sign/local-verify；401/403、429/5xx/timeout、disabled/revoked/wrong-version 故障注入；单 Worker canary、drain、multi-Pod rollout/rollback；Key Vault 与 proxy audit evidence；长期 outage/soak。未完成这些现场验收时，只能声明本地静态/合同 Gate 通过。

Replay tuple 不得修改：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
### 11.22 Protected Azure release verifier OCI 信任边界（2026-08-27，星期四）

Azure release validator 的最终执行入口必须从 workspace Python 提升为受保护、digest-pinned 的 OCI verifier：

1. verifier 只能由 `.github/workflows/release-azure-key-vault-verifier-image.yml` 从受保护的 `azure-verifier-v*` tag 发布。工作流必须保持 `source_contract`、`build_primary`、`build_verification`、`compare_scan`、`attest_sign` 五作业拓扑；两次 `no-cache` 构建必须分别运行在独立 GitHub-hosted Ubuntu job/runner，checkout exact source commit，使用 pinned Buildx/BuildKit，且两个 build job 都不得获得 OIDC/attestation 权限。
2. 每个 build job 必须以 digest-only 方式发布并上传独立、带 `SHA256SUMS` 的 immutable `build-evidence.json`。`compare_scan` 必须按 immutable artifact ID 下载两份 evidence，重新验证 strict bytes/schema、source metadata、GitHub-hosted runner boundary 与不同 job identity，要求 exact image digest 相等；coordinator 不得 checkout source、取得 OIDC、attestation 或 package-write 权限。HIGH/CRITICAL Trivy finding 必须 fail closed，并生成 CycloneDX SBOM 与 `coding-agent-azure-key-vault-release-verifier-reproducibility/v1`。
3. `attest_sign` 必须只依赖 `compare_scan`，使用 protected environment `production-azure-verifier-image-release`，且不得 checkout repository。它按 immutable artifact ID 下载 coordinator candidate，并分别按原始 primary/verification artifact ID 再下载两个 build artifacts；三个下载都必须 `digest-mismatch: error`。发布任何 attestation/signature 前，必须校验 candidate 与两个原始 artifact 的 `SHA256SUMS`，逐字段复核原始 build evidence，并要求 candidate 内 copied evidence 与原始 artifact bytes 完全一致。随后必须用 job token 从 canonical GitHub Artifact REST endpoint 读取三个 artifact 的服务端 metadata。联网前必须再次确认 request 为 explicit `GET`、body absent，且 header 集合 exact 等于 `Accept`、Bearer `Authorization`、固定 `User-Agent` 与 `X-GitHub-Api-Version`；请求必须禁用 ambient proxy、拒绝所有 redirect，并要求最终 response URL 与 canonical endpoint exact 相等。创建 TLS context 前必须拒绝 `SSLKEYLOGFILE` 与 OpenSSL CA file/path 环境覆写；context 必须固定 TLS 1.2 minimum、`CERT_REQUIRED`、hostname verification、无 key log 与非空 CA store。收到 HTTP 200 后还必须要求唯一 JSON `Content-Type`、absent/UTF-8 charset、absent/`identity` content encoding；拒绝重复或共存的 `Content-Length`/`Transfer-Encoding`，只允许 canonical bounded content length 或单一 `chunked`，并在 JSON decode 前核对 declared length 与实际 body exact 相等。随后 exact 比对 ID、archive digest、name、expiry、positive size、API/archive URL、workflow run、head SHA 与 repository IDs，生成 `artifact-metadata.json`；再用三组 artifact ID/digest 与 exact image digest 重建 reproducibility object，拒绝任何 transport、TLS、custody、service metadata 或 `digestsEqual/runnerBoundary` 漂移。`artifact-metadata.json` 必须在 attestation 前生成并进入最终 release inventory。inventory 生成后必须对 `release-inventory.json` 执行 keyless `cosign sign-blob`，用 exact GitHub OIDC issuer/workflow identity 立即 `verify-blob`，再次复核 inventory SHA-256，并在上传 release evidence 前保留 bundle、signature 与 verification record。
4. production verification 必须调用 `.github/workflows/verify-azure-key-vault-release.yml`，并使用 protected environment `production-azure-key-vault-release-verification` 中的 exact `AZURE_KEY_VAULT_RELEASE_VERIFIER_IMAGE`、certificate identity、verifier source commit 和 verifier source ref。image 必须是 `ghcr.io/...@sha256:<digest>`，source ref 必须是受保护 `refs/tags/azure-verifier-v<semver>`；四个值必须来自同一 reviewed release inventory。三文件 release evidence 必须由 exact `evidence_run_id` + immutable numeric `evidence_artifact_id` 选择，并以 `artifact-ids`、current repository、`merge-multiple: false`、`digest-mismatch: error` 下载；artifact name/pattern 不得作为生产选择器。
5. runtime job 不得 checkout workspace、不得取得 OIDC/attestation/package-write 权限。它必须先验证 Cosign GitHub OIDC issuer/exact certificate identity，再用 GitHub OCI bundle 验证 SLSA 与 CycloneDX attestation 的 exact signer workflow、source ref、source digest，并拒绝 self-hosted runner provenance。
6. exact digest pull 后必须核对 canonical image ID、`USER 65532:65532` 与固定 isolated Python entrypoint。容器以 `--pull=never --network none --read-only --cap-drop ALL --security-opt no-new-privileges:true` 运行，限制 PID、memory、swap 与 CPU，只把恰好三个 regular/non-link/non-empty/read-only release input 挂到 `/inputs:ro`，不得挂载 workspace 或 Docker socket。
7. verifier entrypoint 只接受 expectations SHA-256、toolchain SHA-256、application source commit 和 change ID 四个外部批准值；manifest 路径固定，继承环境被清空，使用 `os.execve` 启动镜像内固定 validator。任何 extra/symlink/hardlink/writable/empty input、全零或非 canonical approval、entrypoint/toolchain drift 都 fail closed。
8. 发布记录必须包含三个上游 GitHub artifact 的 ID/digest、`artifact-metadata.json`、verifier image release inventory、inventory Cosign blob bundle/signature/verification、image Cosign/GitHub attestation verification、protected environment approval、三文件 artifact run/name、input SHA-256、image inspect/ID、runtime evidence 和 stdout/stderr。四个 release evidence upload 与一个 isolated runtime evidence upload 必须全部固定 `if-no-files-found: error`、`include-hidden-files: false`、`overwrite: false`、`retention-days: 90` 和完整 SHA action pin；不得以 missing evidence warning、hidden inclusion、delete-and-recreate overwrite 或 30-day intermediate retention 通过。任一 artifact service metadata、digest、identity、source ref/commit、workflow 或审批值变化都必须重新发布/审批。

仓库当前已经固定 Dockerfile、entrypoint、两个 workflow、production CI 静态合同、Artifact REST request/response-framing/metadata/TLS transport binding 和 mutation/executable fixture tests；verifier runtime contract 为 `130 ran / 1 skipped / 0 failed`，本地最新 Azure 定向组合为 `180 ran / 3 skipped / 0 failed`，完整 Python discovery 为 `1074 ran / 30 skipped / 0 failed`（`1044 passed`）。但本机没有 Docker，且尚未真实执行 GitHub protected environments、两个独立 GitHub-hosted runner、GitHub Artifact REST service/request/response-framing/TLS comparison、GHCR push/pull、BuildKit reproducibility、artifact custody、image/inventory Cosign keyless signature 或 OCI attestation retrieval。因此本节是 production release contract，不是现场验收；在真实 Linux/GitHub/Azure Gate 完成前不得声明 production accepted。

#### 11.22.1 Runtime OCI config/content binding

Before the protected verifier container starts, the runtime workflow downloads the reviewed release input by the approved immutable artifact ID (never by name or pattern) and persists the complete Docker
inspection and independently validates the inspected object. Acceptance requires platform
`linux/amd64`; `RepoDigests` must be the one-element list containing the configured
`ghcr.io/...@sha256:<digest>` reference; `Config.User` must be `65532:65532`; the entrypoint must be
the fixed exec-form isolated-Python launcher; CMD must be absent or exec-form and must not invoke
`/bin/sh -c` or `/bin/bash -c`; and `Config.Volumes` must be absent or empty. OCI labels
`org.opencontainers.image.source`, `org.opencontainers.image.revision` and
`org.opencontainers.image.version` must exactly bind the current GitHub repository URL, the protected
verifier source commit and the version derived from the protected `azure-verifier-v<semver>` tag.
The normalized values are written to `verifier-image-metadata.json`, embedded in
`runtime-evidence.json`, and covered by the final evidence `SHA256SUMS`. Any mismatch is a release
blocker, not a warning. These checks are repository/static contract evidence until exercised by the
real GitHub-hosted Linux runner against the exact GHCR digest.

Replay tuple 保持冻结：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


## 2026-08-27 受保护 evaluation fixture registry 发布前置 Gate

生产 benchmark 不得直接使用开发机或普通 CI 生成的 fixture registry。正式 registry 必须由 `.github/workflows/publish-evaluation-fixture-registry.yml` 在 protected environment `production-evaluation-registry-publisher` 中发布。平台侧必须配置 required reviewers、prevent self-review、protected-default-branch deployment policy，并在可用时关闭管理员 bypass；未配置这些规则时，工作流文件存在不构成受信发布边界。

部署审批按以下顺序执行：

1. reviewer 从独立变更单取得 source run ID、exact `source_run_attempt`、artifact ID、exact `source_artifact_name`/digest、default-branch commit、reviewed `source_workflow_path`/`source_workflow_sha256` 和 immutable registry/suite versions；禁止从待批准 artifact 的自述字段回填批准值；
2. source run 必须成功完成，head branch/commit、exact attempt、workflow path/file digest、repository ID/name、canonical run URL 和 non-fork head repository 必须与批准值 exact 相等；artifact 必须未过期，name 必须匹配，created/expires 必须是有序的 canonical UTC timestamp，artifact REST metadata 的 workflow run/repository identity 也必须一致；
3. preflight 必须在 GitHub-hosted `ubuntu-24.04` 上完成 locked restore、未削弱的 NuGet direct/transitive vulnerability audit、Python archive extraction policy/mutation suite、Release build、exact `EvaluationCommandTests` 和 publisher bundle manifest；
4. protected job 必须先验证 attempt-bound publisher bundle，再拉取和验证 source REST provenance；只有之后才允许 `actions/download-artifact` 以 `skip-decompress: true` 将 raw archive 放入 quarantine。`extract-source-archive` 必须复核唯一 archive 的 exact size/digest，拒绝 traversal、重复/大小写碰撞、special/encrypted entry、非 stored/deflate 压缩和超限展开，并以 exclusive create 写入新 fixture root。该 job 固定 `ubuntu-24.04`、私有 `umask`/destination parent，并必须传 `--require-fd-relative`；生产不得 path-based fallback。每层目录通过 dirfd + no-follow handle binding，完成后执行 exact inventory terminal rescan 和逐文件 SHA-256 terminal rehash。失败时只允许 fd-relative partial destination cleanup 已验证子集；未知节点、identity replacement 或 cleanup 异常必须保留现场并 fail closed。Windows fallback 仅限本地 contract/mutation tests；随后 C# publisher 仍独立执行 no-follow、hardlink、native identity、stable reread、exact inventory 并运行 `publish-registry`。只有 exit `0` 才可 prepare custom predicate。prepare 必须把严格校验后的 `source-extraction.json` 复制进 final publication，验证 `sourceReceiptSha256` 与 `source-artifact.json` exact 相等，并要求 extraction `fixtureDigest` 与 registry 对完整 canonical `(path, length, SHA-256)` 文件集合的 commitment exact 相等，再把 extraction receipt digest、artifact identity、required fd-relative、terminal rehash evidence 与该 `fixtureDigest` 绑定进 `coding-agent-evaluation-fixture-registry-publication-predicate/v5`；之后才可调用 OIDC attestation、完成结构验证和 exact `gh attestation verify`；
5. final upload 只能指向 `artifacts/evaluation-fixture-registry-publication/`，必须 `if-no-files-found: error`、`include-hidden-files: false`、`overwrite: false`，且 inventory 不得出现 fixture bytes、fixture source root 或 publisher executable bytes。

source receipt 必须是 `coding-agent-evaluation-fixture-source/v3`，并包含 `workflowRun.actionDependencies`（schema `coding-agent-evaluation-fixture-source-workflow-action-dependencies/v1`）。source workflow 的每个 external `uses:` 必须固定到完整小写 40-character commit SHA；mutable ref、expression、local action、`docker://` action、local/remote reusable workflow、quoted/explicit YAML key、可隐藏 `uses` 的 flow mapping、anchor/alias/merge 均拒绝，Workflow Runs REST 的 `referenced_workflows` 必须精确为空。dependency digest 绑定 workflow digest 与 ordered exact action reference records，并随 source receipt 进入 publication predicate v5。此策略不证明 `run:` 中没有网络下载或动态执行；部署审批者仍必须审核 exact source revision 的 shell/script。

如果 `publish-registry` 在 durable output 已创建后检测到 fixture post-publication drift 并退出非零，该 output 是失败 attempt 的隔离证据，不得 attestation、上传、改名复用或手工续跑；必须从新的 source/run/attempt 重新发布。GitHub artifact 的 retention 和 attestation 不是 WORM/object-lock，生产保存仍需组织级 retention、删除审计或不可变归档后端。

Registry publication 只批准 fixture content commitment 与 publisher provenance，不批准 Agent 质量。promotion 仍必须在受控 runner 上用只读 fixture mount、固定 application/sandbox image digest、真实 provider/model 参数、完整 Job set、批准 baseline 和 `coding-agent-evaluation-evidence/v2` 执行 gate。当前尚未真实完成该 protected workflow、GitHub Artifact REST live metadata、OIDC/Sigstore、Linux custody、不可变归档和真实 benchmark，因此本节仍是 repository contract，不是 production accepted。

### 11.23 GitHub Actions 双层静态安全 Gate（2026-08-27，星期四）

1. 所有生产和发布 workflow 必须先通过 `tools/ci/lint_github_actions.sh`。脚本固定 `actionlint 1.7.12` 与 `zizmor 1.29.0` 的 Linux/Windows x86_64 release archive SHA-256，校验后才执行。
2. 输入集合必须由 `.github/workflows` 的 non-symlink regular YAML 文件确定性枚举；未知扩展、空文件、CR byte、symlink 或本地 actionlint/zizmor config均 fail closed。
3. zizmor必须固定 `--offline --no-config --no-ignores --collect workflows --strict-collection --persona auditor --min-severity low --min-confidence high`。禁止通过 `GH_TOKEN`、网络查询、ignore annotation或仓库 config改变发布结果。GitHub context 进入 `run:` 数据路径前必须在 step `env:` 中完成边界绑定，shell 侧只读取 quoted variables；所有显式 job permission 必须附带可审计 rationale。informational 与 low-confidence finding 不在此 blocking threshold 内。
4. protected evaluation publisher 的 workflow-level零权限基线使用 canonical block mapping `contents: none`，不得恢复为 flow-style `{}`；实际 workflow bytes必须由 `test_protected_publisher_workflow_satisfies_action_dependency_policy` 通过同一 action-dependency scanner自证一致。
5. 2026-08-27 本地 Gate 对6个 workflow通过actionlint且zizmor无满足 blocking threshold的finding；这只证明静态 repository contract，不证明真实 GitHub environment reviewer/no-bypass、OIDC/Sigstore、GHCR或下游运行时行为。

Replay tuple不得修改：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.24 GitHub attestation CLI 与 verifier-step 完整性合同（2026-08-27，星期四）

1. `.github/workflows/production-ci.yml`、`publish-evaluation-fixture-registry.yml`、`release-image.yml`、`release-csi-probe-image.yml`、`release-azure-key-vault-verifier-image.yml` 和 `verify-azure-key-vault-release.yml` 的 attestation verifier job 不得依赖 runner 预装或 PATH 中偶然出现的 `gh`。六个 job 必须使用完全相同的 canonical installer。
2. installer 同时固定 GitHub CLI `2.97.0` Linux amd64 archive SHA-256 `a2c9b8497e1f85b1ad0dfcb78b5a622e098801b8e461e459e88e1ee12f018112` 与 extracted binary SHA-256 `141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409`。`curl` 必须限制初始协议和 redirect 为 HTTPS、要求 TLS 1.2+；随后依次对下载 archive、解压出的 `bin/gh` 和安装后的 `/usr/local/bin/gh` 执行 `sha256sum --check --strict`，任何一处漂移都 fail closed。
3. `sudo install --mode 0755` 后必须要求 `/usr/local/bin/gh` 的 `stat --format='%u:%g:%a:%F'` 精确等于 `0:0:755:regular file`，并以绝对路径检查 exact version `2.97.0`。verifier step 入口必须再次复核 installed binary SHA-256、owner/group/mode/type 和 exact version，避免 installer 完成后到首次 verifier 调用前发生替换。
4. installer 仍只允许一次把 `/usr/local/bin` 写入 `$GITHUB_PATH`，但这是防御性发布，不是信任来源。当前固定 inventory 为六个 workflow、六个 verifier job、九次调用，所有调用都必须以 `/usr/local/bin/gh attestation verify` 开始；`gh`、`command gh`、变量包装器、`/tmp/gh`、alias/function/PATH 重绑定均拒绝。
5. validator 以任意 `^      -` YAML list item 作为 step 边界，而不是只识别带 `name` 的 step。installer 和 verifier 必须各自位于 canonical named step，且 installer 必须立即位于 verifier 之前；插入 named 或 unnamed step 都会阻断。两步均不得带 step-level `if` 或 `continue-on-error`，verifier 必须显式 `shell: bash`。
6. 六个 verifier step 的完整 UTF-8/LF bytes 由 `(workflow, job) -> (exact step name, SHA-256)` manifest 固定。该合同覆盖入口复验、函数定义后的实际调用、subject/identity flags、变量绑定、控制流和退出码传播；删除函数调用、把调用放进 `false` 分支或追加 `|| true` 都会导致 digest mismatch 并阻断。
7. 六个完整 verifier job 另有独立 SHA-256 manifest。每个 job 必须精确使用 `runs-on: ubuntu-24.04`，禁止 job-level `continue-on-error`、`strategy`、`container` 和 `services`；job-level `if`、`needs`、`env`、`permissions`、`environment`、step 顺序及其余 envelope bytes 都由 full-job digest 冻结。C# 合同独立复算六个 verifier-step 与六个 full-job digest，不能只信任 Python validator 自己声明的常量。
8. `tools/ci/lint_github_actions.sh` 在 Git Bash/Windows 中不再只用 `type -P` 判断 Python。它依次探测 `python3`、`python`，并实际执行 Python 3 major-version probe，避免 WindowsApps alias 被误选后才失败。
9. 升级 GitHub CLI 必须作为受审供应链迁移：更新版本、官方 archive digest、extracted binary digest、六个 canonical installer、verifier-step/full-job manifest、Python/C# mutation contracts，并在 GitHub-hosted `ubuntu-24.04` 上重新验证真实下载与 attestation。不得把 `latest`、runner ambient binary 或未校验安装器作为紧急绕过。

参考 [GitHub CLI release](https://github.com/cli/cli/releases/tag/v2.97.0)、[artifact attestations](https://docs.github.com/en/actions/security-for-github-actions/using-artifact-attestations)、[`actions/attest`](https://github.com/actions/attest)、[runner-images](https://github.com/actions/runner-images) 与 [Actions security hardening](https://docs.github.com/en/actions/security-for-github-actions/security-guides/security-hardening-for-github-actions)。仓库静态合同不能证明 GitHub control plane、protected environment reviewer/no-bypass、OIDC、Fulcio/Rekor、GHCR 或真实 runner 网络行为；现场 Gate 完成前结论只能是 `repository/local contract passed; live production acceptance pending`。

Replay tuple 不得修改：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-27 Durable LLM token budget 生产部署合同

### Reviewed configuration 与角色隔离

Production Worker 的唯一 reviewed values 是：

| Worker key | value |
| --- | ---: |
| `Agent__MaxInputTokensPerRun` | `32000000` |
| `Agent__MaxOutputTokensPerRun` | `1048576` |
| `Agent__MaxTotalTokensPerRun` | `33048576` |
| `OpenAI__MaxInputTokensPerCall` | `1000000` |
| `OpenAI__MaxOutputTokensPerCall` | `32768` |

renderer 必须把它们放入 Worker 专用 ConfigMap；shared/API ConfigMap，以及 API、migration、submission workload env 均不得出现这些 key。应用 DI、`AgentConfigurationHealthCheck` 和 `tools/ci/validate_kubernetes_production_contract.py` 三层都 fail closed 验证正数、signed 64-bit checked sum、run total 关系，以及 per-call input/output/total 不超过 per-run ceiling。Production Worker 五个 key 必须显式存在；默认值不能替代受审部署输入。

### Durable execution contract

新 RunAttempt 先以 clean `LlmTokenAccountingVersion=0` 创建；首次 durable LLM dispatch authorization 在同一 SQL 事务中升级为 version 1，并冻结 `MaxLlmInputTokens`、`MaxLlmOutputTokens`、`MaxLlmTotalTokens`。`PrepareRunAttempt` attach 到 version-1 attempt 时必须返回 SQL authority 的冻结 maxima；只有 clean version-0 attempt 才使用当前 Worker reviewed configuration 作为首次冻结请求。正常执行、takeover、workspace finalization 和 quarantine lease 都必须显式携带已冻结 maxima；后续 ConfigMap 变更不能改写 version-1 attempt。只做审批/路径清理且保证不派发 LLM 的 lease 可以使用显式保守正值，但不能把该例外扩展到任何真实 execution/finalization 路径。

每个 provider dispatch 使用 per-call input reservation 和 output reservation/cap；网络调用前必须完成 fenced SQL reservation。raw response 与 provider usage 在 durable settlement 中绑定；只有非负、exact-total、未超 reservation 的 usage 才能把实际值计入 consumed 并释放差额。missing/invalid usage、usage 超 reservation、settlement conflict/error 和 unknown provider outcome 都必须阻断自动重发并进入人工恢复。unknown outcome 不退款，历史 unknown usage 不得回填为 `0`。SQL ledger 是 authority；telemetry 与 provider dashboard 不是 repair source。

### Migration、backup 与 rollout

token-accounting schema/contract 升级必须先冻结 submission，然后 drain/fence 所有旧 Worker 至零 claimant；完成完整 SQL backup 后再应用 migration、schema validator 和单一版本 Worker。禁止旧/新 writer 滚动混跑。canary 必须覆盖 reservation exhaustion、合法 settlement、missing/invalid usage、重复 settlement conflict、lease takeover 使用冻结 maxima，以及 finalization/quarantine 不重算配置。回滚版本若不能理解新 ledger，保持 admission frozen，不得强行启动旧 Worker。

Event Archive v1 不包含 RunAttempt 或 LLM token ledger。灾备发布必须证明完整 SQL backup/restore 能恢复 maxima、reserved/consumed counters、operation/dispatch settlement state，并在恢复流量前完成数据库内部及 provider 账单对账；Event Archive restore 只能恢复其 Job/Event 范围，不能授权继续执行 token-accounted RunAttempt。

### Observability 与接受标准

低基数 instruments 为 `coding_agent.llm_tokens.settled{token.type=input|output|total}`、`coding_agent.llm_token_budget.exhaustions{budget.type=input|output|total}`，以及 usage missing/invalid、settlement conflict/error counters。production provider 路径已使用 SQL 返回的固定 denial flags 精确区分 input/output/total exhaustion；纯 dispatch limit 不发 token exhaustion。usage-settling store 调用返回显式 `LlmOperationSettlementResult`；settled 只在 SQL authority 返回 `WasNewlySettled=true` 时发射。相同 durable fact 的幂等重复写返回 false，verified snapshot replay/recovery 不补发；conflict/error fail closed 且不发 settled。禁止 ID、model、endpoint、prompt、response 或异常正文标签。SQL ledger 永远是 authority；commit 后进程崩溃可能造成 telemetry 欠计，禁止通过 replay 补计或用指标 repair ledger。真实 SQL/provider/多副本故障注入前只能把这些指标作为 repository-tested observation path，不能声明现场告警链已经验收。

仓库配置、静态合同和本地测试通过后仍需真实 SQL Server integration、真实 provider usage、Kubernetes 多副本 takeover、commit 后崩溃/断连故障注入、backup/restore、告警和人工恢复演练。唯一允许的结论是 `repository/local contract passed; live production acceptance pending`。

Replay tuple 不得修改：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-27 Durable LLM token ledger audit 部署 Gate

### 独立身份与数据库能力

生产环境必须提供独立 auditor login/user，只加入 `coding_agent_llm_token_ledger_auditor`；应用 runtime、LLM token reservation recovery operator、migration、command approval、restore writer 与 auditor 不能复用 principal 或 secret。schema 为 `agent.AgentRunAttempts`、`agent.AgentLlmOperations`、`agent.AgentLlmDispatchAttempts` 与 `agent.AgentLlmTokenReservationRecoveries` 四张 authority 表授予精确 `SELECT`，并显式 deny agent schema 及 database 级有效 DML、DDL、`EXECUTE` 与 privilege-management capability。SQL Server 不存在 database-wide `IMPERSONATE ANY USER`，所以 schema 不能依赖该无效 DENY；auditor executable 会枚举 `USER::principal` 的 effective impersonation，且 target principal 集合必须覆盖 certificate-mapped `C` 与 asymmetric-key-mapped `K` database user。auditor evidence/dataset schema 必须分别为 `coding-agent-llm-token-ledger-audit/v2` 与 `coding-agent-llm-token-ledger-dataset/v2`。database role 无法否定 sysadmin、server role、database/schema ownership、module signing 或外部管理员能力，因此 release record 还必须包含 login/server/database identity 审查。工具会检测已知 effective object/schema/database/server mutation、execute 与 impersonation 权限并以 exit `7` fail closed；在 SQL Server/Managed Instance `EngineEdition` `1/2/3/4/8` 上还扫描 specific `IMPERSONATE ON LOGIN`，target 集合包含 certificate-mapped `C` 与 asymmetric-key-mapped `K` login，命中时只输出固定分类 `server:IMPERSONATE LOGIN`。Azure SQL Database `EngineEdition=5` 不执行 SERVER/LOGIN securable query，只执行 database-scope contract；这不是“Azure SQL 不存在 login”的假设，server login、`loginmanager`、Microsoft Entra/external administrator 与 IAM 必须由 release identity inventory 独立审计。未知 edition 以 source exit `4` 阻断。该自检不是 IAM inventory 的替代品。

DBA 必须在部署前显式执行并验证 `ALLOW_SNAPSHOT_ISOLATION ON`。schema migration 不自动切换该数据库选项，auditor 也没有所需权限；不可用时工具返回 source failure，绝不降级。Availability Group/只读副本场景可以保留 `ApplicationIntent=ReadOnly`，但它只是 routing hint：release acceptance 必须记录实际 server/replica、database、schema version、数据延迟与 failover 行为，不能仅凭 connection-string flag 声称只读或新鲜。权限在数据读取前后各采样一次并必须一致；完全发生在两次采样之间的瞬时 grant/revoke 仍需要 SQL Audit（或等价数据库审计）、IAM 与变更工单时间线作为外部旁证。

### Release / migration gate

1. 冻结 submission 并 drain/fence 所有旧 Worker；禁止不同 token-accounting writer 版本滚动混跑。
2. 完整备份 SQL authority，至少覆盖四张 ledger authority 表及其相关 durable authority；Event Archive v1 不能替代。
3. 应用 schema、role 与应用版本；运行 schema validator 和 dedicated-identity permission smoke。
4. 以 `online` 运行一次容量/暴露基线；任何 exit 非 `0` 都阻断。
5. 在零 Running attempt、零 Held reservation 的窗口运行 `quiescent`；符合 `/v2` 的 Released reservation 可以存在，但必须与唯一 immutable recovery evidence 完全匹配，且不得计入 Held exposure/run reserved aggregate。保存 canonical evidence、dataset SHA-256、tool/source/schema/image digest、database identity hash、change ID 与 operator identity到不可变 release record。
6. 与 provider 的可认证账单/receipt 对账。auditor 不读取 provider 数据，因此 SQL 通过不能替代该步骤。
7. canary 验证 reservation exhaustion、合法 settlement、missing/invalid usage、unknown outcome、duplicate settlement、takeover/fencing、commit 后崩溃与 telemetry 欠计；随后才逐批 unfreeze。

CLI 的 timeout 与 row limit 是 release input，必须受 change control。每个结果集用 `TOP(max+1)` 和持久键顺序读取；截断返回 exit `5`。evidence 父目录必须预创建，目标必须是新文件；exit `6` 表示没有形成可接管证据，即使 scanner 内部曾得到通过也不能发布。

### 现场验收矩阵

仓库 Gate 之外至少需要：SQL Server 2022 与目标 Azure SQL SKU 语法/权限 smoke；snapshot isolation 并发写验证；AG/read replica routing 与 stale-read评估；grant/revoke、specific/any impersonation、owner/sysadmin 负向测试；100k/1m 行查询计划、tempdb、内存和 timeout 测试；多 Worker failover；真实 provider usage；unknown outcome 人工恢复；recovery procedure 编译、operator direct-table DENY + procedure EXECUTE、trigger caller identity、四表 auditor SELECT-only、same/different RecoveryId 并发、evidence insert rollback、锁等待 expiry、deadlock/retry；完整 backup/restore 后 quiescent + provider reconciliation；长期 soak 与报警演练。完成前唯一允许结论是 `repository/local contract passed; live production acceptance pending`。

Replay tuple 不得修改：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-27 Durable LLM token reservation recovery 部署合同

### 身份与数据库权限

生产必须把 runtime、recovery operator、auditor 与 migration/restore writer 分离：

- runtime 不得执行 `agent.ReleaseAgentLlmPreDispatchTokenReservation`，也不得读写 `agent.AgentLlmTokenReservationRecoveries`；
- `coding_agent_llm_token_reservation_operator` 只取得该 reviewed procedure 的 `EXECUTE`，并被拒绝直接 `SELECT`/DML RunAttempt、operation、dispatch 和 recovery 四表；
- `coding_agent_llm_token_ledger_auditor` 只对四张 authority 表取得精确 `SELECT`，不得执行 procedure 或拥有 mutation/impersonation 能力；
- deployment/owner 身份只能在受控 migration 中使用，不得注入 recovery job。

schema/permission validator、dedicated-identity smoke 与 release evidence 必须共同证明这些能力面。ownership chaining、module signing、database/schema owner、server role、sysadmin 和外部管理员仍须单独审计，不能只看 database role membership。

### Protected publisher 与文件系统边界

CLI 默认 dry-run；没有 `--apply` 时不得读取 connection string、建立 SQL connection 或发布 evidence。apply 的 local publisher 永远不受信，只接受 `github-protected-workflow/v1` attestation，并绑定 exact repository、workflow ref、workflow commit、run id/attempt、protected environment、approval hash、RecoveryId 与短时窗口。HMAC key、trusted repository/workflow/environment 和 recovery connection string 必须是独立 protected secrets，禁止出现在镜像、ConfigMap、命令行、日志或 evidence 中。

approval/attestation 必须通过 Windows/Linux no-follow stable-file read：canonical absolute path、regular file、无 leaf/parent symlink/junction/reparse/device、基于 handle 的 identity/length/mtime/ctime、同 handle 双快照和第二确认 handle。evidence 父目录在数据库调用前绑定 identity，并在临时文件创建后、写入/flush 后、原子 move 前后复验；目标必须是新文件，使用同目录 `CreateNew`、durable flush、no-overwrite move，并验证 published identity/bytes。未支持平台 fail closed。发布 workload 的 volume、UID/GID、mount propagation、backup agent 与 sidecar 必须经过现场攻击性测试，不能只凭本地 NTFS 测试推断 Linux/Kubernetes 语义。

### 允许的补偿与 SQL 事务语义

只允许把以下 definitive pre-dispatch failure 从 Held 改为 Released：

```text
local_request_buffer_admission / request_buffer_unavailable
local_request_body_limit       / request_body_too_large
```

unknown provider outcome、missing/invalid usage、网络可能已发出、其他 failure class/code 和 legacy Held 不得进入该流程。fresh apply 必须在 `SERIALIZABLE` 锁后复验 run/operation/dispatch、fencing、hash、reservation before/after、failure pair 和当前 approval expiry，并在一个 transaction 中原子完成 run reserved decrement、dispatch `Held -> Released` 与 immutable recovery row insert。Released 不属于 Held exposure 或 run reserved aggregate；每条 Released 必须有唯一 recovery evidence，auditor `/v2` 必须验证一一对应与 chain。legacy Held 不自动迁移。

完全相同 `RecoveryId` + envelope 的 exact replay 可以返回已存在的 `AppliedAt`/`WasApplied=false`，即使 approval 后续过期也不重做 mutation；不同 envelope 或另一个 RecoveryId 争用同一 dispatch 必须 conflict。锁等待期间过期的 fresh apply 返回 `51360`。SQL `51356..51360` 映射 policy/CLI exit `5`，`51361..51368` 映射 conflict/exit `4`，其他 SQL 和 cancellation unknown outcome 映射 database/exit `6`。

### 发布失败、回滚与接受标准

evidence target preflight 失败发生在 DB 调用前；一旦 CLI 明确报告数据库 transaction 成功但 evidence publication 失败，必须进入人工 reconciliation，不得重做数据库 mutation。值班人员应冻结相关流量，以独立 auditor 读取四表 `/v2` snapshot，确认 RecoveryId、Released dispatch、reservation chain 和 `AppliedAt`，保留失败路径/临时文件/approval/attestation/run metadata，再通过单独受审流程补齐外部 custody。不能回滚 Released row 或删除 recovery evidence；两者由 trigger/contract 保持 immutable。

release acceptance 必须包含真实 procedure 编译、operator/runtime/auditor 权限 smoke、trigger caller identity、same/different RecoveryId 并发、same-dispatch conflict、evidence insert fault rollback、锁等待 expiry、deadlock/timeout/unknown-outcome、完整 backup/restore、provider-side reconciliation、protected environment reviewer/no-bypass、OIDC/secret custody、Linux/Kubernetes 文件竞态与多副本演练。完成前只能声明 `repository/local contract passed; live production acceptance pending`。

Replay tuple 不得修改：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.25 HTTP correlation ID 信任边界（2026-08-27，星期四）

`X-Correlation-ID` 是受限的客户端相关键，不是认证信息，也不是 ASP.NET Core/Kestrel 的服务器 request identity。API、Worker health surface 与默认 ProblemDetails pipeline 采用同一解析合同：请求头必须 exactly one value，长度只能是 UUID `N` 的 32 字符或 `D` 的 36 字符，能够按对应格式解析且不能为 `Guid.Empty`。接受的值统一输出为小写 32 位 `N`；缺失、空值、非法字符、前后空白、超长、逗号合并或多个 header value 都生成新的非零 UUID。原始非法值不得进入响应、日志 scope、ProblemDetails、health payload、metric tag 或异常正文。

应用把 canonical correlation ID 放入 request-local `HttpContext.Items`，通过统一 helper 投影到响应 `X-Correlation-ID`、认证/限流/Controller/exception ProblemDetails 与 health JSON；响应启动前会再次覆盖该 header，防止下游组件意外改写。`HttpContext.TraceIdentifier` 保持服务器拥有且不被客户端覆盖，用于区分“客户端跨服务关联键”和“本实例唯一请求跟踪键”。任何审计、计费、幂等、授权、租约或恢复逻辑都不得以 correlation ID 作为 authority。

必须采集：

```text
coding_agent.http.correlation_id.resolutions{
  outcome=accepted|generated_missing|generated_invalid|generated_multiple
}
```

该 counter 只允许固定 `outcome`，不得包含 correlation ID、trace ID、remote address、route、credential、header 原值或 payload。`generated_invalid`/`generated_multiple` 突增应检查 Ingress/header normalization、代理重试和恶意流量；不得为降低告警而放宽格式或记录样本原值。生产验收至少覆盖 LB/Ingress/service mesh 的单值保留、重复 header 行与逗号合并行为、超长/控制字符拒绝、ProblemDetails/health/response-header 一致性、日志脱敏、OTLP backend 标签集合和滚动升级 mixed-version 行为。

仓库测试证明本地中间件、统一投影、hostile logger-scope teardown 与低基数 meter 合同；它不能替代真实 Ingress、WAF、service mesh、Collector/backend 或多副本验收。结论保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


### 11.26 Browser control-plane credential 与 SSE 部署合同（2026-08-27，星期四）

生产控制台不是匿名页面上的便利客户端，而是受认证的 operator control plane。部署必须保持以下边界：

1. API 必须继续启用 `AgentApi__RequireApiKey=true`，并通过受保护 Secret 注入完整 current/next scoped credential tuple。浏览器只允许手工输入原始 Bearer Key；tenant/principal owner、credential ID 与 scope 全部由服务端冻结的 tuple 解析，浏览器不得发送或覆盖这些 claim。Key 仅存在于当前页面 JavaScript 内存，连接请求发出后密码框立即清空。刷新、关闭页面或主动清除后必须重新认证；不得把 Key、Key hash、principal partition 或 Bearer header 写入 `localStorage`、`sessionStorage`、URL、Job、Conversation、结果、日志、trace、metric 或浏览器诊断导出。
2. `sessionStorage` 只允许保存当前 tab 的 Conversation ID 与 Job ID，用于重新定位 durable 后台工作；不得保存完整结果、prompt、响应、patch、命令输出或认证材料。浏览器状态不是 durable authority，服务端必须重新执行认证、授权、fencing 与资源所有权检查。
3. 所有 `/api/**` 请求必须通过 same-origin authenticated `fetch()` 发送 Bearer header。Job 事件流使用 `Accept: text/event-stream`、`ReadableStream` 和增量 `TextDecoder`；不得退回原生 `EventSource`、query-string token、cookie fallback 或跨域 credential forwarding。
4. 浏览器按 credential generation 绑定响应。旧请求迟到的 `401` 不得清除后来输入的新 Key；只有当前 generation 的 `401` 才能使凭据失效。清除/失效只停止当前浏览器 SSE，不调用 Job cancel。重新认证后客户端从最后确认的正整数 event ID 恢复，不从浏览器自述推断 Job 成功或失败。
5. SSE 响应 media type 必须 exactly 为 `text/event-stream`，允许参数，但必须拒绝 `text/event-streamx`、组合值和其他前缀伪装。每轮 authenticated fetch 在响应头到达前必须启用 15 秒 connect watchdog，headers 后切换为 30 秒 byte-level inactivity watchdog；每个非空 byte chunk（包括 heartbeat/comment）刷新 inactivity timer。watchdog abort 只关闭当前 transport，不取消 Job、不把 transport failure 投影为 durable terminal state。parser 必须使用 fatal UTF-8 decode，兼容 CRLF/LF/CR，保留跨 chunk 的尾部 `\n`，并在 EOF 丢弃未以空行完成的残余 frame；无 body、错误 MIME、非法 UTF-8、事件/残留 buffer 超过 1 MiB、无合法 ID 的损坏事件和其他协议错误都必须 fail closed 并暂停自动重连。带合法正整数 ID 的损坏 JSON 会推进 cursor 后丢弃。网络失败和 HTTP `408/425/429/500/502/503/504` 才允许默认重连；布尔 `retryable:false` 可以进一步收紧，`retryable:true` 不能扩展永久状态；`401` 要求重新认证，`404/410` 按 Job missing 停止，其他状态与非布尔 `retryable` 均暂停。普通重连使用 500 ms–10 s 指数退避与 0.8–1.2 jitter，只有处理至少一个完整非空 frame 才重置到 500 ms；HTTP `200` 后零完整 frame EOF 必须继续指数增长。`Retry-After` 只接受 canonical 正整数 delta-seconds 1–3600，并保持不可提前的 server floor，之后仅增加 1–30 秒正向 jitter。每次 delay 必须进入 generation-bound、单活动、可取消 timer；包括最大 3630000 ms 等待在内，clear/credential rotation、Job terminal、任务切换、页面卸载或 generation stop 都必须立即解除旧 await，旧 callback 不得创建 fetch。暂停 browser transport 或取消 wait 均不调用 Job cancel；UI 必须保留 active Job 并明确显示“不可重试错误已暂停”，不能把客户端暂停解释为 durable terminal state。
6. Ingress/CDN/WAF/service mesh/企业代理必须允许请求 `Authorization` header，不能把它改写为 query 参数或记录其值；必须支持长连接和增量 flush，关闭 response buffering、缓存与会聚合事件的 transformation。对 NGINX 类入口应验证 `proxy_buffering off` 或等价配置，并确保应用的 `Cache-Control: no-store, no-cache`、`X-Accel-Buffering: no`、Content-Type 和连接关闭语义在完整链路上保持。若启用 compression，必须证明不会缓存、聚合或延迟事件；默认应对 SSE 禁止 transform。
7. edge idle/read timeout 必须大于应用 heartbeat/预期空闲间隔但仍有明确上限；Pod drain、rolling update、LB reset 与网络抖动应通过 cursor 重连恢复。API Deployment 的 `preStop sleep 15` 先等待 endpoint/LB 摘除，hook 后 SIGTERM 触发 `ApplicationStopping`；`terminationGracePeriodSeconds=120` 从 Pod termination 开始计算，15 秒 hook 会占用预算。停机信号必须取消 event page、snapshot、response write/flush 和 poll delay；响应未开始时 best-effort 返回 `503`、configured `Retry-After`、title `Agent event stream service is stopping`、code `event_stream_stopping`，响应已开始时直接关闭。客户端并发断开产生的 cancellation/IO/disposed-stream 不得升级为未处理请求错误。连接总量、每 Pod 长连接、HTTP/2 stream、API rate limit、Worker/SQL capacity 必须联合压测，不能以无限 timeout 或关闭限流掩盖容量问题。
8. API role ConfigMap 必须保留 exact `AgentJobs__MaxConcurrentEventStreams=64` 与 `AgentJobs__EventStreamRetryAfterSeconds=1`；shared/Worker ConfigMap 和 API/Worker/migration/submission workload `env` 不得 shadow。所有 Key 共享单副本 `job-events` 并发预算，队列固定为 0；第 65 条并发事件流必须立即得到 `429`、`Retry-After: 1` 和 `Job event stream capacity exhausted`，普通 API 不消耗 permit。副本释放连接后必须可重新进入；global fixed-window denial 必须继续保留自身窗口值且不能增加 stream-rejected telemetry。`coding_agent.job_events.streams.closed{outcome}` 只允许 `application_stopping|client_cancelled|error|job_missing|terminal`，不得携带动态身份、cursor 或路径。

上线验收至少覆盖：无 Key/错误 Key、同 owner current-next 轮换、不同 credential ID 但 owner/scope 不漂移、同 owner Job/Conversation/幂等 replay 连续可见、跨 owner UUID 返回 `404`、scope 不足返回 `403`、同 owner Key 共享 principal rate-limit partition、旧 `401` 与新认证竞态、clear/refresh 后不恢复 Key、浏览器 storage/URL/log 泄漏检查、authenticated SSE header、exact `text/event-stream` media type 与参数、前缀伪装/组合值拒绝、fatal UTF-8、CRLF/LF/CR framing、split CRLF、EOF 截断 frame 丢弃、无 body、1 MiB parser ceiling、poison event、断线 cursor、15 秒 connect watchdog、30 秒 byte-level inactivity watchdog、heartbeat 刷新、前后台 tab timer throttling、headers 后代理半开连接、只在完整非空 frame 后重置 backoff、HTTP `200` 零 frame EOF 指数增长、网络与 `408/425/429/500/502/503/504` 可重试白名单、`retryable:false` 收紧、`retryable:true` 不扩权、非布尔 hint fail closed、`401` reauthenticate、`404/410` job missing、其他永久状态暂停、暂停后 durable Job 与 active-job 保留、严格 `Retry-After` floor 与 1–30 秒正向 jitter、最长 3630000 ms wait、wait 期间 clear/terminal/task-switch 立即取消、timer/stop 同时发生只 settle 一次、stale callback 不重连、终态读取瞬时失败、cancel `401`、跨 Key 共享并发预算、普通 API 不占 permit、释放后再准入、global limiter 分类、`streams.active/rejected/closed` 低基数导出、未开始 503、已开始 drain close、Job missing close、客户端断开 IO 竞态、Pod `preStop`/SIGTERM/termination grace、多副本 cursor 恢复、Ingress/CDN/WAF buffering/compression、企业代理 header policy 和真实浏览器 CSP。容量测试必须按 `API replicas × 64` 验证实际集群上限、负载分配与 reconnect storm；真实企业 IdP、scoped credential 签发/轮换/吊销、外部代理链与多副本长时间容量未完成前，只能声明 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.27 SSE resume cursor authority 与 edge normalization（2026-08-27，星期四）

生产 API 的 `GET /api/jobs/{jobId}/events` 只把原始 `after` query 和 `Last-Event-ID` header 多值集合视为恢复 authority。不得改回由 typed `long?` model binding 先规范化输入，也不得建立 query-over-header 或 header-over-query 的静默优先级。

1. 每个出现的来源必须 exactly one value；只接受 `0`，或无前导零的 ASCII 正十进制，最长 19 字符且必须处于非负 `Int64` 范围。空值、空白、正号、负数、Unicode 数字、溢出与重复值全部 fail closed。
2. 两个来源都缺失时 cursor 为 `0`；单一合法来源被采用；两者同时存在时必须解析为同一序号。冲突、非法或重复输入必须在任何 Job snapshot/event page storage read 之前返回 canonical `400 ProblemDetails`，且不得回显 hostile 值。
3. Ingress/CDN/WAF/service mesh 必须禁止 duplicate header/query normalization、逗号合并、leading-zero/plus-sign cleanup 与缓存层 cursor 改写。路由、缓存和重试策略不得删除一个冲突来源后把请求转成合法请求。
4. telemetry 只能使用固定低基数 outcome；cursor、Job ID、`Last-Event-ID`/`after` 原值、Authorization 与事件正文不得进入 metric labels。诊断日志只保存 correlation ID、入口/Pod 版本、固定失败分类和值数量，不保存 hostile payload。
5. canary smoke 必须从直连 Service 和完整 edge 各运行合法/非法矩阵，并确认拒绝路径 storage read count 为零。混合版本 rollout 中若旧 Pod 接受非 canonical 或冲突值，必须停止扩量；不能把新旧解析差异称为兼容。
6. 回滚不得放宽成“任一来源可解析就接受”或“优先一个来源”。若 edge 产品无法保留严格多值语义，应在进入应用前拒绝重复/冲突请求，而不是替应用选择值。

第 144 轮本地证据：Release `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped`；Integration `1299 passed / 403 skipped`；Python `1218 ran / 30 skipped`；NuGet direct/transitive audit 无发现；生产 validators、actionlint/zizmor 与 ShellCheck 通过。Kubernetes Windows artifact attempt `sse-cursor-resolution-20260827-fb9b67817689460da566f6358e7e57e5` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`，只证明本地 schema/render/security 合同。

正式上线仍需验证真实 API server、Ingress/LB/WAF、企业代理、HTTP/2、多副本 cursor 恢复、真实 SQL/event archive、容量和长期 soak。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.28 SSE cursor resolution telemetry 与真实 transport Gate（2026-08-28，星期五）

生产发布必须同时保留 canonical cursor authority 和有限 telemetry schema：

1. `coding_agent.job_events.cursor.resolutions` 只允许 `missing|after|last_event_id|matching_both|invalid_after|invalid_last_event_id|conflict`。每个 measurement 只有 `outcome` 一个 tag；禁止 cursor、Job ID、原始 query/header、Authorization、route、correlation ID 或 event payload。未知 outcome 必须 fail closed，不得临时把错误文本或客户端标识写入标签。
2. telemetry 不是准入或恢复 authority。任何 listener/exporter callback 异常必须被吞掉，不能改变选择的 sequence、first-failure 分类、storage read、HTTP status、ProblemDetails 或 SSE event order。
3. 发布前真实 transport smoke 必须经过 Kestrel socket，而不是只构造 `DefaultHttpContext`：重复 query、两个独立 `Last-Event-ID` header 行、同值双来源、冲突双来源都要覆盖。非法请求必须在任何 Job/event storage read 前返回 `400`；合法 `after=N` 与 `Last-Event-ID: N` 必须只返回 `N` 之后的事件。
4. 完整 edge Gate 必须从直连 Service 与外部 Ingress/LB/WAF 各执行一次相同矩阵，并检查代理没有合并、删除、重排或规范化 cursor。HTTP/2 与 HTTP/1.1 都需要验证；本地 loopback HTTP/1.1 不能代替目标环境。
5. OTLP/metrics backend 验收要验证 schema allowlist、聚合 temporality、drop/backpressure、exporter restart、标签 cardinality budget、retention 和告警。不得把无真实 Collector 的 `MeterListener` 测试称为 telemetry production acceptance。
6. mixed-version rollout 中，若旧 Pod 接受 duplicate/conflict、输出额外标签或让 observer failure 改变响应，必须停止扩量。回滚不能放宽成 query/header 优先级或动态标签；应恢复受审的 strict parser 与固定 outcome 集。

第 145 轮本地证据：定向 SSE Integration `33 passed`；Release `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped`；Integration `1304 passed / 403 skipped`；Python `1218 ran / 30 skipped`；repository hygiene `811 files`；NuGet direct/transitive audit 无发现；生产 validators、`actionlint 1.7.12`、`zizmor 1.29.0` 与 `ShellCheck 0.11.0` 通过。Kubernetes Windows artifact attempt `sse-cursor-telemetry-20260828-f365b0e5ab1847239a39005f055b83d1` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`，只证明 Windows 本地 schema/render/security 合同。

正式上线仍需真实 Kubernetes API、Ingress/LB/WAF、企业代理、真实 SQL/event archive、多副本恢复、真实 OTLP pipeline、容量与长期 soak。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.29 SSE response hardening 与 edge acceptance Gate（2026-08-28，星期五）

生产镜像中的成功 SSE 响应必须显式提供：

```text
Content-Type: text/event-stream
Cache-Control: no-store, no-cache, no-transform
Content-Encoding: identity
X-Accel-Buffering: no
Vary: Last-Event-ID
```

应用必须调用 `IHttpResponseBodyFeature.DisableBuffering()`，且 feature 缺失时 fail closed。`X-Accel-Buffering` 和 `Vary` 必须使用单值赋值，避免应用自身产生重复 header。全局 response security middleware 与 readiness endpoint 必须保留 `no-transform`，不能在 response start 时覆盖局部 streaming 合同。不要设置 `Connection` 等 HTTP/1.1 hop-by-hop header；HTTP/2/3 兼容性优先。终态短流可能由 Kestrel 写入合法 `Content-Length`，因此发布 Gate 不应使用“始终没有 Content-Length”作为替代性的流式证明。

发布前必须执行：

1. 真实 Kestrel/Service 与完整 Ingress/LB/CDN/WAF 两条路径的成功和拒绝矩阵；检查 header 单值性、无 `Set-Cookie`、cursor 后续事件、无跨 cursor 缓存复用。
2. HTTP/1.1 与 HTTP/2 持续流 smoke；记录首字节、逐帧 flush、idle timeout、断线和重连。只验证终态短流不够。
3. 平台 compression/buffering negative test：开启可能的全局压缩、代理缓冲或内容变换配置，确认 `text/event-stream` 被显式排除；随后在最终生产配置重测。
4. 多 replica reconnect storm：受控并发断线/重连、滚动终止与跨 Pod 恢复，验证 durable event archive、连接容量、文件描述符/stream limit、backpressure、429/503 分类和 retry jitter。
5. 真实 SQL/event archive 与真实 OTLP Collector/backend 验收；确认观测 drop/backpressure 不改变协议 authority，且 cursor/header/event payload 不进入 metric label 或常规日志。

本轮 repository 测试边界包括直接 response-feature wrapper 和真实 loopback Kestrel HTTP/1.1。前者证明调用了 `DisableBuffering()`，后者证明应用实际输出 header 与事件；两者都不是目标 Ingress/LB/CDN、HTTP/2、平台压缩或长期连接验收。应用 header 只是配置意图，不能作为入口产品实际不缓存、不变换、不缓冲的证据。

第 146 轮本地串行证据：定向 Integration `59 passed`；Release `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped`；Integration `1305 passed / 403 skipped`；Python `1218 ran / 30 skipped`；repository hygiene `811 files`；NuGet direct/transitive audit 无发现；生产 validators、`actionlint 1.7.12`、`zizmor 1.29.0` 与 `ShellCheck 0.11.0` 通过。Kubernetes Windows artifact attempt `sse-response-hardening-20260828-db9762e25f424e46840fe1f898ad7eb7` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`，只证明 Windows 本地 manifest/schema/render/security 合同。

正式上线仍需目标 HTTP/2、Kubernetes API、Ingress/LB/CDN/WAF、compression/buffering、idle timeout、多副本 reconnect storm、真实 SQL、真实 OTLP、云身份和长期 soak。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.30 HTTP/2 SSE 与 replica stream-capacity 发布 Gate（2026-08-28，星期五）

目标部署必须把 HTTP/2 当作逐 hop 验收项，而不是只看客户端浏览器协议。外部 TLS/ALPN、Ingress/LB 到 Service、service mesh 到 Pod 的协议与降级策略都要记录；应用成功 SSE 不得出现 HTTP/2 禁止的 hop-by-hop header，并必须继续输出禁缓存、禁变换、禁缓冲合同。明文 loopback h2c 只能证明 Kestrel 应用协议行为，不能替代生产证书、ALPN、入口控制器或云 LB。

`AgentJobs__MaxConcurrentEventStreams` 是每个 API replica 的共享 permit budget：同一进程内所有 credential 和 HTTP/2 connection 共用，但不同 Pod 不共享该内存 semaphore。容量规划至少应显式计算正常 replica 数、最低可用 replica、滚动发布 surge/unavailable、Pod termination drain、Ingress idle timeout、每 connection concurrent stream、文件描述符、event archive read latency、reconnect jitter 和峰值 reconnect storm。不要把 `replicas * perReplicaLimit` 直接视为可承诺容量，而应按故障态最低容量和真实压测结果留余量。

发布 Gate 至少包括：

1. 真实 TLS/ALPN HTTP/2 持续流，而不是仅终态短流；比较直连 Pod/Service 与完整 edge 的首字节、逐帧 flush、Content-Encoding、buffering、idle timeout、GOAWAY/RST_STREAM 和 cursor 恢复。
2. 单 connection multiplexing：budget=1 时第一条流保持活动，第二个不同 API Key 必须得到 stream-capacity `429` 与受审 `Retry-After`，普通控制面请求不得被误归类；关闭第一条后 permit 与 active gauge 归零，新流重新获准。
3. 多 connection、多 replica 和滚动终止：验证流量倾斜、Pod drain、跨 Pod 重连、durable archive sequence、重复 event 展示容忍与 side-effect 不重放。
4. 故障注入：客户端取消、代理断开、Pod SIGTERM、Ingress reload、upstream protocol downgrade、Collector backpressure 和 SQL/event archive 慢读。所有路径都要证明 permit 释放，telemetry 故障不得改变协议 authority。
5. 观测与安全：active/rejected 指标只用固定低基数维度；API Key、Job ID、cursor、connection/stream ID、Authorization 和 event payload 不得进入 metric label、常规日志或 artifact。

本轮本地证据直接记录 Kestrel `Connection.Id`，证明三次 event 请求在同一 HTTP/2 connection 上完成容量拒绝与恢复；它不证明 cluster-wide 容量、TLS/ALPN、真实 Ingress/LB 或多副本。ASP.NET Core 测试夹具必须使用 factory 提取的动态监听地址；新建 client options 的默认 `http://localhost` 不得作为生产探针模板。

第 147 轮完整门禁：Release `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped`；Integration `1308 passed / 403 skipped`；Python `1218 ran / 30 skipped`；NuGet direct/transitive audit、生产 validators、`actionlint 1.7.12`、`zizmor 1.29.0`、`ShellCheck 0.11.0` 与 repository hygiene 通过。Windows Kubernetes artifact `sse-http2-contract-20260828-249baa24fbfb424c81fb1c4684367e7a` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`，只证明本地静态合同。

正式上线仍需目标 Kubernetes API、TLS/ALPN、Ingress/LB/CDN/WAF、service mesh、多副本 reconnect storm、真实 SQL/event archive、真实 OTLP pipeline、云身份和长期 soak。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.31 OTLP exporter 故障隔离与 final-flush 发布 Gate（2026-08-28，星期五）

生产部署必须把业务可用性、telemetry 接受和 telemetry 持久化分成三个独立状态。OpenTelemetry .NET `1.17.0` 的 batch processor 使用有界进程内队列；容量耗尽时丢弃新 telemetry 而不是反压业务。应用的 `AgentOpenTelemetrySelfDiagnostics` 仅监听固定 SDK/exporter EventSource 白名单，以脱敏日志和低基数 counters 暴露 queue/export failure。该投影不是 Collector health、backend ingest receipt 或完整 dropped-item ledger；当 OTLP pipeline 故障时，它也可能无法从同一 exporter 到达 backend。

部署基线必须保持：

```text
OpenTelemetry__Otlp__ExportTimeoutMilliseconds = 30000
OpenTelemetry__ShutdownFlushTimeoutMilliseconds = 65000
OpenTelemetry__SelfDiagnosticsLogIntervalSeconds = 60
Worker terminationGracePeriodSeconds = 240
API terminationGracePeriodSeconds = 120
API preStop sleep = 15
```

Production options validation 要求 `65000 >= 2 × 30000 + 5000`。Worker 关闭预算必须保持 `240 > 120 + 30 + 65`，且不得增加会先消耗 Pod grace 的被动 `preStop sleep`；API 要保持 `120 - 15 > 65`。65 秒是 traces/metrics 两次 `ForceFlush` 共用的 deadline，而不是每个 signal 的独立额度。flush failure、exception、host cancellation 或 deadline exhaustion 只能记录不含 exporter payload 的 warning 并继续退出。final flush 始终是 best-effort，不能声明 durable delivery、at-least-once 或 exactly-once。

发布阻断 Gate 至少包括：

1. 在目标 Collector 的正常、过载、拒绝、慢响应和完全不可达状态下执行峰值 telemetry 压测，记录应用 queue drop、Collector receiver/processor/exporter queue、retry、memory limiter、磁盘/持久队列和 backend ingest lag。
2. 分别重启/驱逐 Collector 与 API/Worker Pod，注入网络分区和 DNS/TLS/auth 故障，量化丢失窗口；确认业务 readiness 不被 exporter 故障绑死，同时 telemetry freshness 告警能从独立通道触发。
3. 从 backend 查询受控 canary trace/metric，并保留发送时间、Collector 接受、backend 可查询时间和缺口证据。loopback receiver 或 `ForceFlush=true` 不能替代 backend receipt。
4. 验证 TLS/mTLS 证书和 OTLP auth header 的 initial load、rotation、overlap、revocation、过期与 rollback；日志、EventSource bridge、artifact 和 diagnostics 都不得泄漏 header、证书私钥、endpoint query 或响应正文。
5. 运行跨 rollout、Collector restart、峰值流量和降级恢复的长期 soak，建立 queue-drop、export failure、ingest lag 与 missing-canary 告警链；故障期间的 self-diagnostic 缺失本身也必须可检测。

仓库 queue-overflow/self-diagnostic tests、loopback wire tests、不可达 Collector readiness isolation、静态 shutdown budget 和 Kubernetes manifest gate 只证明本地合同。第 148 轮完整串行门禁为 Release `0 warnings / 0 errors`、Unit `2078 passed / 4 skipped`、Integration `1322 passed / 403 skipped`、Python `1218 ran / 30 skipped`；locked restore、format、NuGet direct/transitive audit、production validators、actionlint/zizmor、ShellCheck 与 repository hygiene 全部通过。Windows Kubernetes artifact `4941decdeb494bed91d7bebe81d46d09` 为 `state=passed`、`files=7`，仍不代表现场验收。目标 Collector/backend、真实 TLS/mTLS/auth、持久队列、重启丢数和长期 soak 未完成前，状态必须保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.32 CommitOnly retained Git reference TTL 与 SQL 升级 Gate（2026-08-28，星期五）

#### 11.32.1 生产角色与配置不变量

`commitOnly` 只把已验证 commit 暂时保留给人工 cherry-pick，不代表临时分支可以无限期存在。Production 必须保持：

```text
AgentCommitRetention__Enabled = true
AgentCommitRetention__RetentionHours = 168
AgentCommitRetention__PollIntervalSeconds = 30
AgentCommitRetention__BatchSize = 32
AgentCommitRetention__QueryPageSize = 32
AgentCommitRetention__RetryBaseDelaySeconds = 5
AgentCommitRetention__RetryMaxDelaySeconds = 300
AgentCommitRetention__MaxAttempts = 20
AgentCommitRetention__DispatchRecoveryDelaySeconds = 120
AgentCommitRetention__CommandTimeoutSeconds = 15
AgentCommitRetention__HealthMaxReadyRecords = 100
```

该能力只在 Worker 注册：Production Worker 必须同时使用 SQL `AgentJobs` 与 SQL `AgentJournal`，并持有经过启动校验的 `coding_agent_runtime` 身份；API 不运行 reaper，migration principal 不进入长期 Pod。`DispatchRecoveryDelaySeconds` 必须大于 `CommandTimeoutSeconds`，`QueryPageSize <= BatchSize`。扩容只增加竞争领取者，不改变每条记录的 `RetentionId + Revision` CAS、source mutation lock 或 exact Git tuple。

审批完成时，Worker 在 Job approval snapshot 与 `agent.AgentRetainedGitReferences` 中冻结相同的：

```text
RetentionId / JobId / RunId / RunAttemptId
WorkspaceId / WorkspaceGeneration
RepositoryIdentity / SourceLockIdentity
ReferenceName = refs/heads/<temporary-branch>
ExpectedObjectId / CreatedAt / ExpiresAt
```

注册成功 receipt 必须是 exact initial `Pending`：`Revision=0`、`AttemptCount=0`、`NextAttemptAt=ExpiresAt`、`UpdatedAt=CreatedAt`，所有 failure/lifecycle timestamp 为 `NULL`。已过期 intent、非初始状态或任何字段漂移都 fail closed，不能把已有 `DeletionDispatched`、`Completed` 或 `ManualRecovery` 行冒充新注册成功。

状态机固定为：

| 状态 | 数值 | 含义 | 允许的后继 |
|---|---:|---|---|
| `Pending` | 0 | 等待 TTL 或退避到期 | `DeletionDispatched` |
| `DeletionDispatched` | 1 | 已领取，Git 结果必须对账 | `Pending`、`Completed`、`ManualRecovery` |
| `Completed` | 2 | exact ref 已删除或已证明不存在 | 无 |
| `ManualRecovery` | 3 | 不能安全自动完成 | 无自动后继 |

删除路径必须先重新加载 Job approval snapshot 并 exact 比较 durable identity，再获取 `SourceLockIdentity` 对应的 repository mutation lock；随后只允许调用 `IGitTool.InspectReferenceAsync` 与 `IGitTool.DeleteReferenceIfMatchesAsync(repositoryRoot, referenceName, expectedObjectId, ...)`。不得使用 branch short name、observed new object ID、无 expected OID 的 `update-ref -d`、`branch -D` 或目录删除替代。删除后还要重新 inspect：ref 被外部重建或移动时进入 `ManualRecovery`，不能把旧 compare-delete 成功当作当前 ref 仍不存在的永久证明。

#### 11.32.2 `LastFailureCode` collation 升级

`docs/sql-server-schema.sql` 只为不存在的 ledger 创建 `LastFailureCode nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL`。已有表若该列的类型、长度、nullable/computed 属性或 collation 不精确，deployment script 现在以 SQL error `51420` 停止；它不会静默 `ALTER COLUMN`，Worker startup validator 也会继续 fail closed。这样可避免 migration Job 显示成功、但 rollout 才发现 binary comparison 语义漂移。

升级前必须：

1. 通过 submission admission 冻结新任务，等待活动审批/集成完成；将 Worker 缩到 `0`，确认没有持有 repository mutation lock、Job lease 或正在执行的 retention sweep。仅停止 API 流量不等于 Worker 已排空。
2. 使用 deployment/migration principal；runtime principal 必须继续没有 `ALTER`、direct `SELECT/INSERT/UPDATE/DELETE` 或 ownership 权限。
3. 完成数据库 full backup、恢复演练点、变更票和回滚决策；记录旧 collation、表行数、`ManualRecovery` 数、最早 ready time、约束/index/procedure definition 和权限快照。
4. 查询 `sys.columns/sys.types`，确认唯一允许的 drift 是 `LastFailureCode` collation；若 type、length、nullability、computed、constraint、index、trigger、procedure 或 permission 还有其他漂移，停止并单独评审，禁止用本步骤“顺便修复”。
5. 将 `CK_AgentRetainedGitReferences_Lifecycle` 的受信/启用状态和定义与 `docs/sql-server-schema.sql` exact 复核。SQL Server 若要求先移除该依赖约束，只能在同一事务中删除并按受审定义重建。

只在上述 preflight 已批准后执行受控事务：

```sql
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 30000;
BEGIN TRY
    BEGIN TRANSACTION;

    ALTER TABLE agent.AgentRetainedGitReferences
        DROP CONSTRAINT CK_AgentRetainedGitReferences_Lifecycle;

    ALTER TABLE agent.AgentRetainedGitReferences
        ALTER COLUMN LastFailureCode
            nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL;

    ALTER TABLE agent.AgentRetainedGitReferences WITH CHECK
        ADD CONSTRAINT CK_AgentRetainedGitReferences_Lifecycle CHECK
        (
            (Status = 0 AND DispatchedAt IS NULL AND CompletedAt IS NULL AND ManualRecoveryAt IS NULL)
            OR
            (Status = 1 AND DispatchedAt IS NOT NULL AND CompletedAt IS NULL AND ManualRecoveryAt IS NULL)
            OR
            (Status = 2 AND DispatchedAt IS NOT NULL AND CompletedAt IS NOT NULL AND ManualRecoveryAt IS NULL)
            OR
            (Status = 3 AND CompletedAt IS NULL AND ManualRecoveryAt IS NOT NULL AND LastFailureCode IS NOT NULL)
        );

    ALTER TABLE agent.AgentRetainedGitReferences
        CHECK CONSTRAINT CK_AgentRetainedGitReferences_Lifecycle;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
```

不要在 Worker 仍运行时把 lock timeout 调大后强行等待。任何 timeout/deadlock/constraint failure 都应回滚、保持 admission frozen，并重新采集 blocker；不得在约束已删除但事务未确认的情况下继续 rollout。

#### 11.32.3 部署后验证、canary 与回滚

1. 重新执行 `docs/sql-server-schema.sql`，必须不再出现 `51420`。
2. 以 runtime principal 启动一个 Worker canary；startup validator 必须验证 exact columns/collation、PK/UQ/ready index、trusted checks/FKs、七个 reviewed procedures、`EXECUTE` allowlist、table direct-DML deny、无 dynamic SQL/impersonation。Migration principal 成功执行 SQL 不能替代 runtime principal 验证。
3. 直接读取 `agent.AgentRetainedGitReferences` 必须因权限失败；`EXEC agent.GetRetainedGitReferenceHealth` 必须通过 ownership chain 返回有界 aggregate。
4. 创建真实 Git canary：完成一次 `commitOnly` 审批，确认初始 receipt、TTL、到期 claim、source lock、exact ref/object delete、post-delete inspect 和 `Completed`。另做 external ref move/recreate 负向用例，必须进入 `ManualRecovery` 且新 object 不被删除。
5. 至少两个 Worker 在真实 SQL Server 与共享 RWX 仓库上注入 claim 前后 kill、inspect 后 kill、delete 前后 kill、host shutdown/caller cancellation、lease loss、SQL failover/deadlock 和外部 ref move；证明未知结果不重复无条件删除，且 shutdown 不伪造 `command-timeout`。
6. 观察 `/health/ready` 的 `commit-retention`：任一 `ManualRecovery` 为 unhealthy；ready backlog 超过 `HealthMaxReadyRecords` 为 degraded；SQL/权限/contract 检查失败为 unhealthy。同步告警 `coding_agent.commit_retention.reaper{outcome}` 的 `manual-recovery`、`sweep-error`、持续 `retry-scheduled` 和 `claim-conflict` 异常增长。

回滚应用镜像前先确认旧 Worker 是否理解当前 ledger schema/状态机；不兼容版本不得接管。Schema rollback 不建议在线反向修改 collation：保持 admission frozen 和 Worker=0，优先修复前滚；必须回退数据库时使用已验证 backup/restore 与变更票，并重新运行完整 schema、权限和 canary Gate。`Completed` receipt 不保证外部 ref 永久不存在，`ManualRecovery` 行也不得通过 SQL 手改回 `Pending`。

本地 fake Git、内存 store、静态 SQL source test 或未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 导致的 skip 都不能作为上述现场验收。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

#### 11.32.4 第 149 轮 repository/local 串行门禁证据

2026-08-28 在 Windows 本地环境按仓库生产 Gate 的等价命令串行复核，最终结果如下：

- passed：locked restore；format rerun；Release build `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped / 0 failed`；Integration `1395 passed / 406 skipped / 0 failed`；Python `1218 ran / 30 skipped / 0 failed`；repository text hygiene `828 files`；NuGet direct/transitive vulnerability audit 无发现；7 个 production Python validators；`actionlint 1.7.12`、`zizmor 1.29.0`、`ShellCheck 0.11.0`；Kubernetes Windows manifest/schema/render/security artifact attempt `commit-retention-20260828-round149` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`。
- retention 定向 passed：reaper `24 passed / 0 skipped / 0 failed`；CommitOnly manager `24 passed / 0 skipped / 0 failed`；SQL startup-validator source/registration contract `8 passed / 3 skipped / 0 failed`。
- skipped/not executed：`CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 未配置，所以 3 个真实 SQL retention 用例和完整 Integration 中依赖 SQL 的用例没有执行；本机没有 Docker CLI/daemon 与 live Kubernetes API，因此 Docker durable lifecycle、真实 cluster admission、共享 RWX、多 Worker kill/failover 不是本轮证据。所有这些均不得用静态、fake/local 或 manifest artifact 冒充。
- resolved gate findings：首次 format gate 捕获 9 个 whitespace 与 7 个 final-LF 问题，修复后 full format rerun 通过；首次 Python suite 因临时清单 `.tmp-round149-relevant-files.txt` 含 CR 字节失败，该非产品文件已移入 evidence 目录，Python suite 与 standalone hygiene 均重新通过。最终 rerun 没有未解决失败。

证据目录：`artifacts/commit-retention-contract-20260828-149/`。该目录证明 repository/local contract，不证明生产环境 SQL、Docker、Kubernetes、RWX、HA 或运维恢复接受；成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

#### 11.32.5 Commit-retention authority table 隐式行为发布 Gate（第 150 轮）

`agent.AgentRetainedGitReferences` 的发布合同是 exact schema，不是 minimum-compatible schema。以下任一项都必须阻断 Worker startup 和 rollout：

- required column 使用 alias/CLR user-defined type，或成为 computed、identity、ROWGUIDCOL、generated-always、hidden、masked、FILESTREAM、sparse、column-set、Always Encrypted column；
- required column 绑定 default object 或 legacy rule；
- 表上存在任何 trigger 或 default constraint，包括 disabled、`NOT FOR REPLICATION`、`INSTEAD OF` 或名称看似测试用途的对象；
- required allowlist 之外存在额外 named index、check constraint 或 foreign key。额外 unique/index/filter、check 或 FK 可能改变 procedure 的写入接受集合、锁/计划或外部引用行为，不能按“不会执行”放行。

Startup validator 必须继续排在 `RetainedGitReferenceReaper`、`AgentJobManager` recovery 与所有 retention consumer 之前。生产 runtime user 需要 schema-level `VIEW DEFINITION` 读取 `sys.columns`、`sys.types`、`sys.triggers`、`sys.default_constraints`、`sys.indexes`、`sys.check_constraints` 与 `sys.foreign_keys`；这只是 metadata 能力，不得通过授予 table `SELECT`/DML、`ALTER` 或 broad database role 来解决。若 metadata 不可见，validator 应报告 missing/drift 并 fail closed，而不是跳过检查。

发布前由 migration/DBA 身份采集并保存：

```sql
SELECT c.name, ty.name AS type_name, ty.is_user_defined, c.is_computed, c.is_identity,
       c.is_rowguidcol, c.generated_always_type, c.is_hidden, c.is_masked,
       c.is_filestream, c.is_sparse, c.is_column_set, c.encryption_type,
       c.default_object_id, c.rule_object_id
FROM sys.columns AS c
JOIN sys.types AS ty ON ty.user_type_id = c.user_type_id
WHERE c.object_id = OBJECT_ID(N'agent.AgentRetainedGitReferences', N'U');

SELECT name, is_disabled, is_not_for_replication, is_instead_of_trigger
FROM sys.triggers
WHERE parent_class = 1
  AND parent_id = OBJECT_ID(N'agent.AgentRetainedGitReferences', N'U');

SELECT dc.name, c.name AS column_name, dc.definition
FROM sys.default_constraints AS dc
JOIN sys.columns AS c
  ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
WHERE dc.parent_object_id = OBJECT_ID(N'agent.AgentRetainedGitReferences', N'U');
```

trigger/default 查询必须返回零行；column behavior flags 必须全部符合 validator 的 no-implicit-behavior 合同。随后以 runtime principal 运行 startup validator，并验证七个 reviewed procedure 可执行、table direct read/DML 被拒绝。必须现场注入 default、trigger、computed、alias type、额外 index/check/FK 后确认 canary startup 失败，再回滚 drift 并确认启动恢复。测试数据库可以每 case 重建；不得在生产 authority table 上临时制造 drift。

出现 violation 时不得让 deployment script 自动 drop 未知 trigger/default，或把 computed/user-defined column 隐式改回普通 column。保持 submission frozen 与 Worker `0`，保存 object definition、owner、create/modify time、签名/permission、SQL Audit/change ticket 和相关 query plan；确认来源后执行受审 migration。对未知对象的“先删再看”会破坏取证，也可能绕过由其他系统拥有的业务约束。

本轮 repository/local source contract 与 Release build 已通过；真实 SQL mutation theory 因 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 未配置而 skip。该结果不证明目标 SQL Server/Azure SQL catalog semantics、低权限 metadata visibility、DDL rollback、AG failover 或多 Worker startup fencing。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

#### 11.32.6 第 150 轮发布 Gate 最终证据

证据目录 `artifacts/commit-retention-schema-contract-20260828-150/` 已完成串行归档：Release `0 warnings / 0 errors`；Unit `2078/4/0`；Integration `1396/406/0`；Python `1218/30/0`；SQL retention validator `9/3/0`；retained-reference reaper `24/0/0`；CommitOnly manager retention `24/0/0`；repository hygiene `828 files`。NuGet direct/transitive audit、7 个 production validators、`actionlint 1.7.12`、`zizmor 1.29.0`、`ShellCheck 0.11.0` 与 Kubernetes `1.36.0` Windows manifest/schema/render/security artifact 均通过；artifact attempt 是 `commit-retention-schema-20260828-round150`，终态 `passed`，文件数 `7`。

发布签署仍必须把以下项目视为未满足，而不是 waiver：当前没有 SQL master connection，3 个 SQL-backed tests 被明确 skip；Docker CLI 不可用；目标 SQL Server 2022/Azure SQL 上的 catalog mutation、computed/alias DDL 编译、ownership chaining、column permission escape 与 HA/failover 尚未执行；live Kubernetes API/admission、RWX 与至少两个 Worker kill/failover 也尚未执行。只有在目标环境用运行时身份重新执行并产生不可变证据后才可签署，当前成熟度仍为 `repository/local contract passed; live production acceptance pending`。

### 11.33 CommitRetention ManualRecovery production sidecar（2026-08-28，星期五）

本节是 `tools/CodingAgent.CommitRetentionRecovery/README.md` 的生产部署 sidecar 文档，不表示采用 Kubernetes sidecar 常驻容器。`ManualRecovery` apply 必须是一次性 Docker Job；Host 仅可用于本地开发和 dry-run，Host 输出、local publisher、fake Git/SQL、静态 manifest 或 skipped test 都不是可信生产证据。当前结论保持 `repository/local contract passed; live production acceptance pending`。

#### 11.33.1 Docker-only Job 与外层 hard deadline

生产恢复镜像必须由受保护发布流程生成，按 immutable digest 部署，并归档镜像 digest、SBOM、签名/provenance、Git 与 .NET runtime 版本。容器内只运行已发布 artifact，禁止在生产 Job 中 `restore`、`build` 或从可变 package feed 临时取依赖。最低容器边界如下：

- `runAsNonRoot: true`、`allowPrivilegeEscalation: false`、`readOnlyRootFilesystem: true`、drop all capabilities、`seccompProfile: RuntimeDefault`；
- `automountServiceAccountToken: false`，除非独立评审证明 Job 必须访问 Kubernetes API；默认不得挂 Docker socket、宿主 HOME、通用 workspace root 或其他 repository；
- 只把 approval 指定的 repository 和全新的 evidence 输出目录挂为可写；approval、admission freeze、Worker drain/fence 与 publisher attestation 输入只读挂载；
- 网络只允许目标 SQL Server/Azure SQL 和必要的基础设施端点。删除本地 retained ref 不需要 Git remote 网络；
- repository 必须以 approval 中 `repositoryIdentity` 对应的同一 canonical 容器路径执行 dry-run 与 apply，不得在宿主路径签批后换路径、换卷或换 repository apply。

环境 overlay 至少要把以下生命周期约束落到最终渲染后的 Job；这段只表示合同，不是可直接发布的完整 manifest：

```yaml
spec:
  backoffLimit: 0
  activeDeadlineSeconds: 600
  template:
    spec:
      restartPolicy: Never
      automountServiceAccountToken: false
      securityContext:
        runAsNonRoot: true
        seccompProfile:
          type: RuntimeDefault
      containers:
        - name: commit-retention-recovery
          securityContext:
            allowPrivilegeEscalation: false
            readOnlyRootFilesystem: true
            capabilities:
              drop: ["ALL"]
```

`activeDeadlineSeconds: 600` 是当前外层容器 hard deadline，并且 workflow job 自身还必须有独立 timeout。它必须短于 publisher attestation 的 900 秒最大窗口；attestation 应在 apply 即将启动时由 protected workflow 生成，不能在长时间排队前预签。`restartPolicy: Never` 与 `backoffLimit: 0` 禁止平台隐式重复 Git mutation。进程内 cancellation、SQL command timeout 或 Git command timeout 都不能替代外层 deadline；Job 被强杀、节点丢失或 deadline 到期且没有完整 SQL/file evidence 时，一律按 indeterminate 处理。

#### 11.33.2 专用 SQL 身份与 protected publisher

生产至少分离以下 trust domains：

| 身份 | 允许能力 | 明确禁止 |
|---|---|---|
| `coding_agent_commit_retention_operator` | 只执行 `agent.GetRetainedGitReferenceForRecovery` 与 `agent.RecordRetainedGitReferenceRecovery` | authority table 直接 `SELECT/INSERT/UPDATE/DELETE`、DDL、常规 retention procedures、broad database role、impersonation |
| `coding_agent_commit_retention_auditor` | 只读 `agent.AgentRetainedGitReferenceRecoveries` | 两个 recovery procedures、任何 mutation、父 retention table 读取、impersonation |
| `coding_agent_runtime` | 常规 Worker/retention runtime procedures | ManualRecovery procedures 和 recovery evidence table |
| migration/DBA | 受审 schema deployment、backup/restore、forensic 操作 | 作为长期 Worker 或 recovery Job principal |

`CODING_AGENT_COMMIT_RETENTION_RECOVERY_CONNECTION_STRING` 只能映射到短期 operator principal。其 effective database-role token 必须精确为 `public` + `coding_agent_commit_retention_operator`；支持 SERVER token scan 时，effective server-role token 必须精确为 `public`。任何 built-in、自定义、嵌套或未来新增的额外 role，即使没有额外 permission，也必须阻断。不能使用 runtime、auditor、migration、`db_owner` 或 `sysadmin` “先跑通再收权”。Auditor 必须使用独立连接和独立凭据做 readback，不能复用 operator session 兼任审批人。

##### Offline operator effective-permission preflight

Apply 在 non-pooled `SqlConnection.OpenAsync` 成功后、创建 source lock resource 和调用 `sp_getapplock` 之前自动运行 `SqlServerCommitRetentionRecoveryPermissionValidator`。该顺序是 production invariant：权限合同未被证明时，不取得 source-lock、不调用两个 recovery procedures，也不进入 `IGitTool.InspectReferenceAsync` / `IGitTool.DeleteReferenceIfMatchesAsync`。部署不得提供关闭此 Gate 的开关。

Gate 先验证 identity/capability tuple：`ORIGINAL_LOGIN()` 必须与 `SUSER_SNAME()` 非空且一致，`USER_NAME()` 必须与 `CURRENT_USER` 非空且一致；只接受 `EngineEdition` `1/2/3/4/8` + LOGIN/SERVER scan capability `1`，或 Azure SQL Database `EngineEdition=5` + capability `0`。未知或不一致组合 fail closed。`EngineEdition=5` 不执行 SERVER/LOGIN securable query，只执行 database-scope contract；logical server login、`loginmanager`、Microsoft Entra/external administrator 与 IAM 必须由部署审计独立复核。

Gate 不再以易漂移的 known-forbidden role 名单证明隔离。它枚举 `sys.user_token` 的全部 `DATABASE ROLE` token，要求 exact set 仅为 `public` 与 `coding_agent_commit_retention_operator`；因此 runtime、auditor、approval、submission、ledger、built-in、自定义、嵌套和未来新增 database role 即使当前无额外 permission 也会被拒绝。在支持 SERVER scan 的 edition 上，它通过只在该分支解析执行的动态 SQL 枚举 `sys.login_token` 的全部 `SERVER ROLE` token，要求 exact set 仅为 `public`，从而拒绝 fixed、user-defined、nested 和未来新增 server role。Azure SQL Database `EngineEdition=5` 保持空 SERVER-token result-set 协议，不执行该查询。两组 token result set 都要求非负、唯一且严格递增的 `principal_id`、非空唯一 role name、精确 `GRANT OR DENY` usage 与精确 row count；缺失、重复、乱序、未知或 malformed 行全部 fail closed。它随后基于 effective permission 复核：

- database scope 必须没有 `CONTROL/ALTER/TAKE OWNERSHIP/ALTER ANY USER/ALTER ANY ROLE/CREATE USER/CREATE ROLE`，`agent` schema 必须没有 `VIEW DEFINITION/ALTER/CONTROL/TAKE OWNERSHIP`；
- database scope 必须没有 broad metadata visibility；在支持 SERVER scan 的 edition 上还拒绝 broad server metadata visibility、`CONTROL SERVER`、`ALTER ANY LOGIN`、`IMPERSONATE ANY LOGIN`，以及 `ALTER*`、`CREATE*`、`EXECUTE*` 等 elevated server mutation permission；
- 两个 recovery procedures 必须有 `EXECUTE`；七个普通 retention procedures 必须没有 `EXECUTE`；
- `AgentRetainedGitReferences`、`AgentRetainedGitReferenceRecoveries`、`AgentSubmissionAdmissionControl`、`AgentSubmissionAdmissionEvents` 必须没有 `SELECT/INSERT/UPDATE/DELETE/ALTER/CONTROL/TAKE OWNERSHIP`；
- `SELECT/INSERT/UPDATE` 还必须逐列检查，拒绝 column-level grant 绕过 table-level deny；
- 必须枚举每个可见 `USER::principal` 的 effective `IMPERSONATE`；在支持 LOGIN scan 的 edition 上还必须枚举每个可见 `LOGIN::principal`，包括 certificate/asymmetric-key mapped principal。任一路径都 fail closed。

已完成的合同违反映射为 `policy_error: OperatorPermissionContractViolation` / exit `5`；验证命令使用显式 60 秒 timeout，查询失败、列数/列名漂移、不可读字段类型或 SQL 状态无法得出确定结论时映射为 `database_error: OperatorPermissionValidationIndeterminate` / exit `6`。这两个精确 code 发生在 source-lock 之前；其他 exit `5/6` 仍可能来自 `Get` 或 `Record` 边界，不能据此推断 Git 未运行。

当前实现具备 unit/source-contract 与 opt-in live integration matrix，但测试入口存在不等于已经取得现场证据。发布 Gate 仍必须在目标 SQL Server 2022/Azure SQL 以真实 operator principal 验证 minimal operator，并注入 direct/nested custom database role、user-defined server role、database/schema grant、column-level grant、specific USER/LOGIN impersonation、server/database built-in role、broad metadata visibility、elevated server permission、result-shape/query failure 和 failover 场景；未实际运行、skipped 或未保全 evidence 时不得声称权限边界已验收。

Apply 只信任 `github-protected-workflow/v1` publisher；`local/v1`、缺少 attestation 或本地手工生成的 HMAC 永远不能成为生产授权。以下配置必须来自受保护 environment/secret store，且值不能以内联明文进入 Pod spec、参数、stdout/stderr、evidence、trace 或工单：

```text
CODING_AGENT_COMMIT_RETENTION_RECOVERY_CONNECTION_STRING
CODING_AGENT_COMMIT_RETENTION_RECOVERY_PUBLISHER_HMAC_KEY
CODING_AGENT_COMMIT_RETENTION_RECOVERY_TRUSTED_REPOSITORY
CODING_AGENT_COMMIT_RETENTION_RECOVERY_TRUSTED_WORKFLOW_REF
CODING_AGENT_COMMIT_RETENTION_RECOVERY_TRUSTED_ENVIRONMENT
```

HMAC key 是 base64 编码的 32-64 bytes 独立 secret。Publisher attestation 必须把 repository、workflow ref、workflow commit SHA-256、run id/attempt、protected environment、approval-envelope SHA-256、`RecoveryId` 和短时有效窗口绑定在同一 canonical claims object 上，并对省略 `macSha256` 字段后的 canonical bytes 计算 HMAC-SHA-256。格式正确的 commit hash 不是独立信任根；branch/environment protection、reviewer/no-bypass、镜像 provenance 与 secret custody 必须共同成立。

#### 11.33.3 Approval hashes、quiescence 与 source-lock

Approval envelope 必须使用工具定义的 strict canonical UTF-8 JSON，并把 `RecoveryId`、retention/revision/job/workspace identity、canonical repository/source identity、完整 `refs/heads/...`、唯一允许删除的 expected object ID、exact frozen admission version，以及 approval/change/actor 和 freeze/drain/fence evidence SHA-256 一并绑定。不得为通过 parser、延长有效期或改变目标而重排字段、补空白、改时间戳、换 hash 或覆盖原文件。

正式签批前必须按固定顺序建立 quiescence：

1. freeze 新 submission/admission，并记录 exact admission control version 与 durable admission event；
2. drain 所有可能执行该 source mutation 的 Worker，使相关 in-flight work 和 retention consumer 到达受审的零活动状态；
3. fence stale owner、lease、旧 replica 和 failover 后仍可能接管的执行者；
4. 分别发布不可覆盖的 freeze、drain、fence evidence，计算 SHA-256，并把摘要写入同一 approval envelope；
5. 在整个 `Get -> Git -> Record -> auditor readback` 窗口保持同一 freeze version，不允许提前解冻。

工具使用 `sourceLockIdentity` 派生与 runtime 相同的 source mutation resource，并在一个 non-pooled SQL session 上取得 session-scoped exclusive `sp_getapplock`。该 session 必须连续覆盖 `GetRetainedGitReferenceForRecovery`、repository safety/before inspect/compare-delete/after inspect、`RecordRetainedGitReferenceRecovery`。两个 procedure 都复验 exact lock resource 和当前 session 的 `Exclusive` lock。无法取得锁、锁 owner 不一致、admission version 漂移或中途解冻都必须 fail closed；不得改用文件锁、容器名或人工口头确认代替 source-lock。

#### 11.33.4 唯一 Git mutation 与 SQL append-only evidence

ManualRecovery 对 Git ref 的读取和删除只能经过：

```text
IGitTool.InspectReferenceAsync
IGitTool.DeleteReferenceIfMatchesAsync
```

固定顺序是 safety check -> before inspect -> exact compare-delete -> after inspect。禁止 `git branch -D`、无 expected OID 的裸 `git update-ref -d`、short branch name、remote API 删除、目录删除或把新观察到的 OID 改写进旧 approval。Before 已 missing 才能记录 `reference-already-missing`；before/after 出现不同 OID 必须记录 `reference-moved` 并保留 `ManualRecovery`；只有 compare-delete 后 after inspect 证明 missing 才能记录 `reference-deleted`。command success 本身不是完成证据，任何 failed/unverified/indeterminate observation 都保留 `ManualRecovery`。

`agent.AgentRetainedGitReferenceRecoveries` 是恢复 authority：36 columns、exact PK、`(RetentionId, ExpectedRevision)` 唯一约束、exact FK、六个 checks，以及拒绝 `UPDATE/DELETE` 的 immutable trigger `TR_AgentRetainedGitReferenceRecoveries_Immutable`。Operator 只能通过 reviewed procedures append；auditor 只读；runtime 无权访问。输出 JSON 是 SQL 结果的 canonical custody/publication copy，必须以 `CreateNew` 临时 regular file、durable flush 和 atomic no-overwrite move 发布；它不能覆盖、编辑或替代 SQL authority。

#### 11.33.5 Replay、冲突与 indeterminate 收敛

- 同一 `RecoveryId` 加完整相同 envelope 命中既有 SQL row 时，只返回 append-only result，不再调用 Git；文件 evidence 必须选择新的、不存在的路径。
- exit `7` 表示 SQL evidence 已 durable 但文件 publication 失败；只允许相同 `RecoveryId`/envelope 配合 fresh protected attestation 向新路径重发。
- exit `5`、exit `6`、SQL timeout、Job hard deadline、节点终止或网络断开不能证明 Git 未执行。`Get` 通过后 Git 可能已经运行，而 `Record` 可能因 admission drift、failover 或 timeout 未返回；保持 freeze，用相同 `RecoveryId` 和完全相同 envelope 做 reconciliation。
- 已记录 `Completed=false` 时，同一 ID 只 replay，不会再次删除。只有独立修复原因、重新观测当前 resulting revision/object、取得新 approval 后，才能用新 `RecoveryId` 发起新的恢复尝试。
- `reference-moved` 永远不能删除新 OID。不同 ID 争用同一 `(RetentionId, ExpectedRevision)` 是冲突，不得通过直接 SQL 修改或旁路 Git 删除解除。
- approval 过期后不得修改 issued/expires/hash 或换 ID 冒充原尝试。先由 auditor 确认 SQL 是否已有 durable row，再进入独立批准的 custody repair；未知 commit 期间 admission 保持 frozen。

#### 11.33.6 现场发布 Gate

生产签署至少需要：目标 SQL Server 2022/Azure SQL 的 exact schema，以及 offline operator pre-lock validator 对 required/forbidden roles、procedure grants、四张 protected table/column grants、`USER::principal` impersonation 和 indeterminate failure 的 live effective-permission evidence；protected workflow reviewer/no-bypass、HMAC custody 和镜像 digest；Docker-only 正常路径；freeze/drain/fence 与 source-lock contention；外部 ref move/recreate；same-ID replay、different-ID conflict、`Completed=false` replay；Git/SQL timeout、kill-tree、600 秒 container deadline；SQL commit 后 publication failure；auditor readback、immutable trigger negative tests；共享 RWX、至少两个 Worker、Kubernetes admission/shutdown 与 SQL HA/failover。

上述 live evidence 未齐全时不得把本地合同、local publisher 或静态 Job 渲染提升为生产验收，也不得为上线临时放宽 operator/auditor、HMAC、freeze、source-lock、compare-delete 或 append-only 约束。成熟度固定为 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.34 Command-approval operator SQL authority 与现场准入

#### 11.34.1 独立身份与 startup ordering

启用 command-approval operator plane 时，`ConnectionStrings:CodingAgentCommandApprovalOperator` 必须解析为独立、短期轮换、最小权限 SQL identity。`CommandApprovalOperatorStartupValidator` 的固定顺序为：读取独立 connection string、打开连接、运行 `SqlServerCommandApprovalOperatorPermissionValidator`、关闭验证连接，然后在启用 SQL revocation mode 时读取 central credential-revocation coverage。权限合同未被确定证明时 host startup fail closed；不得先开放 operator HTTP surface、先读取审批数据或先执行 requeue mutation，也不得提供绕过 Gate 的配置。

允许的 effective database-role token exact set 仅为：

```text
public
coding_agent_command_approval_operator
```

在支持 SERVER scan 的 edition 上，effective server-role token exact set 仅为 `public`。任何 built-in、自定义、嵌套或未来新增的 database/server role，即使尚未观察到额外 permission，也必须阻断。不得用 runtime、auditor、migration、`db_owner`、`securityadmin`、`serveradmin`、`sysadmin` 或共享应用连接代替 operator。

#### 11.34.2 EngineEdition 与八结果集验证协议

Gate 只接受 `EngineEdition` `1/2/3/4/8` + LOGIN/SERVER securable scan capability `1`，或 Azure SQL Database `EngineEdition=5` + capability `0`；未知、null 或不一致组合 fail closed。`EngineEdition=5` 必须返回空 SERVER-role、LOGIN-impersonation、SERVER-metadata 和 elevated SERVER permission 结果，不得解析执行这些 SERVER/LOGIN 查询。Azure logical-server role、Microsoft Entra administrator、external identity 和 IAM 仍需独立部署审计。

验证命令显式设置 `CommandTimeout=60`，并要求严格八结果集协议：

1. identity；
2. database role tokens；
3. server role tokens；
4. permission manifest；
5. database principal impersonation；
6. login principal impersonation；
7. database/server metadata visibility；
8. elevated server permissions。

Identity 必须满足 `ORIGINAL_LOGIN() = SUSER_SNAME()` 且两者非空，以及 `USER_NAME() = CURRENT_USER` 且两者非空。role token 的 `principal_id` 必须非负、唯一且严格递增；role name 必须非空且唯一；usage 必须精确为 `GRANT OR DENY`；行数必须与 exact allowlist 一致。permission manifest 的 ordinal、RuleId、securable name/class、permission name、scope、ExpectedGranted、EffectiveGranted 与总行数必须逐项精确匹配。额外/缺失结果集、列名或顺序变化、不可读类型、null drift、额外行、缺失行、重复/乱序 token 和 SQL 查询错误全部映射为脱敏 `Indeterminate`，不得把未知状态当成 allow。

#### 11.34.3 Reviewed permission manifest

Operator 必须且只能具备下列 procedure `EXECUTE`：

```text
agent.ListPendingAgentCommandApprovalsForOperator
agent.GetAgentCommandApprovalForOperator
agent.GetAgentCommandApprovalOperatorCredentialRevocations
agent.DecideAgentCommandApprovalAndRequeueJob
```

Gate 拒绝 database scope 的 broad mutation/ownership、`agent` schema 的 `VIEW DEFINITION/EXECUTE/ALTER/CONTROL/TAKE OWNERSHIP`、SERVER scope 的 broad metadata/mutation/impersonation，以及非 reviewed command-approval、reaper、dispatch、cancellation 和 credential-revocation procedures 的 `EXECUTE`。它还拒绝以下表上的 `SELECT/INSERT/UPDATE/DELETE/ALTER/CONTROL/TAKE OWNERSHIP`，其中 `SELECT/INSERT/UPDATE` 必须逐列扫描，不能用 column grant 绕过 table-level deny：

```text
agent.AgentCommandApprovalRequests
agent.AgentCommandApprovalEvents
agent.AgentCommandApprovalOperatorCredentialRevocations
agent.AgentJobCancellationRequests
agent.AgentJobCancellationIdempotency
agent.AgentJobs
agent.AgentJobEvents
```

必须枚举所有可见 `USER::principal` 的 effective `IMPERSONATE`；支持 LOGIN scan 时还必须枚举所有可见 `LOGIN::principal`，包括 certificate/asymmetric-key mapped principal。任何 broad metadata visibility、额外 fixed/custom/nested role、USER/LOGIN impersonation、required procedure grant 缺失、forbidden procedure grant、protected table/column data access 或 execution-context drift 都 fail closed。

#### 11.34.4 现场发布 Gate 与证据边界

Live fixture 必须创建独立随机 SQL LOGIN/USER、仅加入 `coding_agent_command_approval_operator`、使用 `Pooling=false`，并由该 identity 自身打开连接执行 validator；admin 连接只能用于数据库/role/login setup、受控 permission mutation 与 cleanup。现场矩阵至少覆盖 allowed baseline、database/schema/server broad permission、database/server metadata visibility、额外 custom/nested/fixed role、USER/LOGIN/certificate/asymmetric-key impersonation、required/forbidden procedure `EXECUTE`、table/column permission、identity drift、timeout、result-protocol drift 与 cleanup failure。SQL Server 2022 和目标 Azure SQL Database SKU 必须分别留存原始 result、identity、版本、时间、cleanup outcome 与不可变 SHA-256。

本轮 repository 定向 Gate 为 `25 passed / 18 skipped / 0 failed`（`43 total`）；`18` 个 skip 的唯一含义是当前未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`。当前主机也没有 Docker CLI 和原生 Bash，因此不能形成 Docker durable lifecycle、SQL live matrix 或原生 `bash -n` 证据。Production execution backend 必须是 Docker，Host 仅限受信本地开发，skipped/static/fake/local evidence 不得冒充生产验收。成熟度保持 `repository/local contract passed; live production acceptance pending`。

OpenHands Software Agent SDK `611629e6999ad398dc49c761721eefe18d5e6bd9` 的 local workspace / Agent Server ephemeral workspace 分层，以及 Gemini CLI `5411f113cafae26161b4969b0237b8e1e024e2c2` 的 trusted folders、显式 sandbox expansion 和 workspace-only mount 可作为执行面设计参考；它们不能替代 SQL effective-permission authority、durable approval ledger、protected workflow、镜像 digest、真实 Kubernetes admission/runtime 和目标数据库现场证据。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 11.35 Runtime SQL effective-permission 发布 Gate（2026-08-28，星期五）

### 11.35.1 部署前 identity 与权限合同

生产 runtime 必须使用独立最小权限 SQL identity。database effective-role token 只能是 `public` 与 `coding_agent_runtime`；支持 SERVER scan 的 SQL Server edition 上，server token 只能是 `public`。禁止复用 migration、command-approval operator、recovery operator、auditor、`db_owner`、`securityadmin`、`serveradmin` 或 `sysadmin` identity，也禁止把额外 custom/nested role 作为部署便利。

发布配置必须启用 `SqlServerRuntimePermissionValidator`，且没有生产 bypass。连接打开后、任何 durable job mutation 前，validator 以当前 runtime identity 运行，固定 `CommandTimeout=60`。`EngineEdition` 只允许 SQL Server/Azure SQL Managed Instance 等 `1/2/3/4/8` 且 LOGIN/SERVER scan capability 为 `1`，或 Azure SQL Database `5` 且 capability 为 `0`。Azure SQL Database 使用稳定空 server-role/LOGIN/server-permission result set；unknown/null/inconsistent capability fail closed。

严格八结果集协议依次为 identity、database roles、server roles、permission manifest、USER impersonation、LOGIN impersonation、broad metadata visibility、elevated server permissions。identity、列名/列数/类型/nullability、排序、row count、result-set count、role token 与 manifest ordinal 必须精确。permission manifest 的 RuleId、securable、class、permission、scope、ExpectedGranted、EffectiveGranted 逐项校验；重复、乱序、篡改、截断、null 或非法 bit 均拒绝。

已确定的权限越界分类为 `Contract`；连接、SQL、timeout、engine capability 或协议异常分类为 `Indeterminate`。两者都阻止 startup/readiness。SQL error 只允许进入脱敏 error number；部署日志和 artifact 不得包含连接字符串、token、password、query text 或原始数据库消息。

### 11.35.2 Canary 与现场验收

1. 先冻结 admission，并确认旧 Worker 已 drain；以 migration/DBA identity 部署 schema、roles 和 reviewed grants。
2. 为 canary 创建全新 runtime credential；不得复用管理员连接池。Pod 使用 `Pooling=false` 的诊断连接冷启动并通过 validator，随后再使用生产连接策略。
3. 记录 exact database/server role token、permission manifest、engine capability、产品版本、runtime identity、镜像 digest、Kubernetes workload identity、开始结束 UTC 和 artifact SHA-256。
4. 在 SQL Server 2022 与目标 Azure SQL Database SKU 分别执行 baseline 和负向 permission mutation。至少覆盖 database/schema/server broad permission、metadata visibility、额外 role、USER/LOGIN/certificate/asymmetric-key impersonation、required/forbidden procedure `EXECUTE`、table/column permission、execution-context drift、timeout、engine drift 和所有 result protocol drift。
5. 每个 mutation 只能影响一个 reviewed dimension，admin 连接只做 setup/mutation/cleanup；validator 必须由 runtime identity 自身执行。负向 case 必须证明任何 job dequeue/claim/append/update 前失败。
6. 完成 credential rotation、旧 session termination、cleanup inventory 和第二次 cold startup。cleanup 失败时保留现场、阻止 rollout，不自动删除未知 principal/role。
7. SQL Gate 通过后仍需完成 pushed image digest、真实 Kubernetes API/admission、网络策略、secret/workload identity、至少两个 Worker、共享 RWX、kill/failover、SQL HA/network partition、event replay 和长期 soak；静态 manifest 不能替代这些步骤。

### 11.35.3 Repository Gate 与不可变证据

第 160 轮 repository/local 结果：定向 runtime permission tests `31 passed / 19 skipped / 0 failed`（`50 total`）；Release build `0 warnings / 0 errors`；Unit `2138 passed / 4 skipped / 0 failed`；Integration `1439 passed / 443 skipped / 0 failed`；Python `1219 ran / 30 skipped / 0 failed`；browser SSE `20 passed / 0 failed`；NuGet direct/transitive vulnerability findings `0`。7 个 production validators、GitHub attestation CLI contract（`6` workflows / `9` invocations）、checksum-pinned actionlint `1.7.12`、zizmor `1.29.0` 与 ShellCheck `0.11.0` 通过。

Kubernetes Windows attempt `runtime-sql-identity-round160-20260828-306fc2e2e8ce4bd0b64a4ca465cbbf6a` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`；固定 schema bundle 为 `9 schemas / 1612671 bytes`，manifest SHA-256 为 `b22c1f9b5440e809d374549ec2fdeca213e31285e7e169276878852ecb4cfdff`。这只证明 base/overlay render、strict schema 与 security lint 的本地合同。

Event Archive Restore artifact 为 `56 files / 27 libraries`，SQL SHA-256 为 `6119104a2022f9f87a601d578547136ceaf19e5bd0ebd93dd2d3c3d8dfa3b9fd`。首次 artifact hygiene 因 `published-help.txt` 为 CRLF 失败；失败记录被保留，随后只对该文件做 UTF-8 no BOM/LF-only 规范化并复验通过。最终证据必须列出关键文件 length/lowercase SHA-256、工具版本、门禁计数、skip 原因与环境缺口；inventory 不把自身纳入自己的 hash 集合。

### 11.35.4 生产接受边界

当前主机没有 Docker CLI、未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，也没有原生 Bash。`19` 个定向 skip 和 `443` 个 Integration skip 不构成 live SQL、Docker 或 Kubernetes 通过。Production execution backend 必须是 Docker，Host 仅限受信本地开发；skipped/static/fake/local evidence 均不得进入 production-signoff passed 集合。

固定 GitHub 对照为 OpenHands Software Agent SDK `611629e6999ad398dc49c761721eefe18d5e6bd9`、Gemini CLI `5411f113cafae26161b4969b0237b8e1e024e2c2`、LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5` 与 OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa`。上游的 ephemeral workspace、trusted folders、sandbox expansion、checkpoint 与 trajectory 只能补充 containment/observability，不能替代 exact SQL effective-permission authority、durable ledger、protected workflow、pushed digest 或目标环境验收。

在真实 SQL Server/Azure SQL、Docker durable lifecycle、Kubernetes API/admission/runtime、多 replica/RWX、故障注入、HA/failover、网络分区和长期 soak 的不可变证据进入 protected release gate 前，成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 11.36 LLM token reservation recovery operator 发布 Gate（2026-08-28，星期五）

### 11.36.1 部署身份、连接与 pre-mutation authority

生产恢复 Job 必须继续是 digest-pinned、一次性 Docker Job；Host 只能用于受信本地 dry-run。Job 使用独立 operator credential，连接由 `SqlConnectionStringBuilder` 强制 `Pooling=false` 和 `ApplicationName=CodingAgent.LlmTokenReservationRecovery`。连接打开后、任何 ledger mutation command 创建前，必须由该 operator identity 自身运行 `SqlServerLlmTokenReservationRecoveryPermissionValidator`；admin/DBA/migration session 不得代跑。

database effective-role token 精确 allowlist 为 `public` + `coding_agent_llm_token_reservation_operator`；支持 SERVER scan 的 edition 上 server allowlist 只有 `public`。`EngineEdition` 只允许 `1/2/3/4/8 -> capability 1` 或 Azure SQL Database `5 -> capability 0`。identity 必须满足 `ORIGINAL_LOGIN() = SUSER_SNAME()`、`USER_NAME() = CURRENT_USER`。额外 role、execution-context drift 或未知 capability 都阻止 Job。

### 11.36.2 严格 permission/result 协议

permission validation 使用显式 `CommandTimeout=60` 和九结果集协议：identity、database roles、server roles、permission manifest、USER impersonation、LOGIN impersonation、metadata visibility、unexpected executable procedure inventory、elevated server permissions。所有列定义、类型、null、排序、row count、result-set count 与 manifest ordinal 都是版本化合同。

Gate 拒绝 broad database/schema mutation、DDL、DML、`EXECUTE`、metadata visibility、USER/LOGIN/certificate/asymmetric-key impersonation、elevated server permission和四张 token-ledger authority table 的 table/column permission。它通过 `sys.procedures` 动态枚举 operator 对其他 `agent` procedure 的 effective `EXECUTE`；唯一允许的 procedure 是 `agent.ReleaseAgentLlmPreDispatchTokenReservation`。部署新 procedure 时不允许依赖静态 forbidden list 或用 schema-wide `EXECUTE` 简化授权。

`Contract` 映射 `policy_error: OperatorPermissionContractViolation` / exit `5`；`Indeterminate` 映射 `database_error: OperatorPermissionValidationIndeterminate` / exit `6`。两者都发生在 mutation command 创建前并 fail closed，但其他 exit `5/6` 未必是 pre-mutation。日志和 artifact 只能记录稳定 code、分类和脱敏 SQL error number，不得包含连接字符串、query text、credential 或原始 SQL message。

procedure mutation 响应固定 exactly one result set、one row、three columns：`WasApplied bool`、`RecoveryId Guid`、`AppliedAt DateTimeOffset`。禁止 `SingleResult`/`SingleRow` 隐藏额外数据；reader 必须主动拒绝额外行、额外结果集、列数/顺序/名称/CLR 类型漂移、null、RecoveryId mismatch 和默认时间。

### 11.36.3 Canary、rollback 与 production acceptance

1. 冻结 recovery admission，drain/fence 旧 Job 和旧 operator session；以受审 migration 部署 role/procedure grants。
2. 创建全新 operator credential，以 `Pooling=false` 冷连接运行 baseline；记录产品版本、EngineEdition、identity、exact role tokens、permission manifest、镜像 digest、开始结束 UTC 和 artifact SHA-256。
3. 在 SQL Server 2022 与目标 Azure SQL Database SKU 分别注入一个维度的负向 mutation：custom/nested/fixed role、database/schema/server broad grant、metadata visibility、USER/LOGIN/certificate/asymmetric-key impersonation、required procedure grant removal、unexpected procedure grant、protected table/column permission、execution-context/engine/result-protocol drift。
4. 每个负向 case 必须证明 mutation command 未创建。admin 只做 setup/mutation/cleanup；cleanup 失败时保留现场并阻止 rollout，不自动 drop 未知 principal/role。
5. 验证严格三列 mutation response 的 baseline/idempotent replay，并注入额外行、结果集、列/类型/null/mismatched ID 等 drift；procedure execution 后的 timeout/kill 必须走 ledger reconciliation，不能自动 retry。
6. SQL Gate 完成后仍需 pushed image digest、真实 Kubernetes API/admission/runtime、network policy、secret/workload identity、多 replica、RWX、kill/failover、SQL HA/network partition、backup/restore 和长期 soak 证据。

本地最终定向 Unit 为 `99 passed / 0 skipped / 0 failed`。Live SQL integration `16` 项因未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 全部 skipped，不能进入 production-signoff passed 集合。当前主机没有 Docker CLI 和原生 Bash；Production backend 必须是 Docker，Host 仅限受信本地开发。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 11.36.4 第 161 轮 release evidence inventory

最终 repository/local 证据：Release build `0 warnings / 0 errors`；Unit `2171 passed / 4 skipped / 0 failed`；Integration `1439 passed / 459 skipped / 0 failed`；Python `1219 ran / 30 skipped / 0 failed`；browser SSE `20 passed / 0 failed`；JavaScript syntax `2 files passed`；NuGet direct/transitive vulnerability findings 均为 `0`。7 个 production validators、GitHub attestation CLI contract（`6 workflows / 9 invocations`）、checksum-pinned actionlint `1.7.12`、zizmor `1.29.0`（`42` 个 reviewed inline ignore）和 ShellCheck `0.11.0`（`5 files`）通过；原生 `bash -n` 未运行，因为当前主机没有 Bash。

Windows Kubernetes attempt `llm-token-reservation-recovery-permission-round161-20260828-b9ad6477059041aa9b3e7c50a79c46bc` 为 `state=passed / declared files=7`；Kubernetes `1.36.0`，schema bundle `9 schemas / 1612671 bytes`，manifest SHA-256 `b22c1f9b5440e809d374549ec2fdeca213e31285e7e169276878852ecb4cfdff`。该证据仅覆盖本地 render/schema/security lint。Event Archive Restore artifact 为 `56 files / 27 libraries`，SQL SHA-256 `6119104a2022f9f87a601d578547136ceaf19e5bd0ebd93dd2d3c3d8dfa3b9fd`；首次 CRLF `published-help.txt` 失败被保留，LF-only 修复后 artifact isolation 通过。

Release gate 仍必须拒绝把 `4` 个 Unit skip、`459` 个 Integration skip、`16` 个 live SQL skip、static Kubernetes evidence 或本地 artifact validator 当作生产接受。当前主机无 Docker CLI、SQL master connection 与原生 Bash；在目标 SQL、pushed Docker digest、真实 Kubernetes API/admission/runtime、多 replica/RWX、故障注入、HA/network partition、backup/restore 和 soak 证据齐备前，成熟度保持 `repository/local contract passed; live production acceptance pending`。

## 11.37 LLM token reservation recovery protected artifact publication Gate（2026-08-28，星期五）

### 11.37.1 可发布 payload 合同

`CodingAgent.LlmTokenReservationRecovery` 是可以改变 token ledger 的高权限 operator binary，因此不能复用 API/Worker image 的宽 closure，也不能只依赖 solution build。生产 CI 必须对该 project 进行单独 framework-dependent publish，并固定 `--no-build --no-restore`、`UseAppHost=false`、`PublishReadyToRun=false`。artifact root 只允许 reviewed file inventory、入口 `.dll/.pdb/.deps.json/.runtimeconfig.json`、已锁定 SqlClient dependency/runtime/resource 文件和 canonical `published-help.txt`；validation report 在完整枚举与验证结束后才新建。

artifact validator 使用 exact relative-path allowlist 与 exact deps library name/version/type closure，而不是“只要不是已知坏包就允许”的 denylist。它还独立拒绝 apphost/`.exe`、runtime configuration/data、sibling manifests、unknown first-party closure、multiple target graphs、duplicate JSON keys、library type/version drift、ASP.NET/Semantic Kernel/OpenAI/OpenTelemetry 与应用层依赖、非 canonical help、symlink/reparse point/junction、hard link、非 regular entry、file/byte bound overflow 和 stale report。dependency lock 更新、TFM/SDK升级或 publish layout 变化都必须作为显式 release review 同时更新 allowlist 和 mutation tests，不能临时放宽 validator。

### 11.37.2 两阶段 custody 与最小权限工作流

`test-build-scan` 仅拥有 `contents:read`，不拥有 OIDC 或 attestation write。所有 gate 成功的 default-branch push 才上传 1 天 staging artifact，并导出 GitHub 分配的 immutable ID/digest。专用 attestation job 依赖 build success，运行在 `ubuntu-24.04` 和 protected `production-artifact` environment，仅在该 job授予 `id-token:write`/`attestations:write`。下载必须使用 artifact ID 和 `digest-mismatch:error`；artifact 名称只用于可读性，不是 authority。

下载后的 publication helper 执行第二次 complete-tree validation，并要求重建 report 与 staging report byte-for-byte 相同；这阻止 build-to-publish 间 payload、help、deps 或 validator evidence 漂移。helper 生成 canonical sorted subjects manifest、专用 in-toto predicate和 publication metadata，predicate 绑定 source artifact ID/digest、repository、source/workflow SHA、ref、event、default branch、run id/attempt、environment、validator schema/report digest。GitHub attestation bundle必须与完整 subject set和 exact predicate 一致；任何额外/缺失/重复 subject、base64/DSSE/in-toto 格式漂移、unexpected top-level file 或 metadata mismatch 都 fail closed。

结构验证完成后，workflow 安装 archive 与 binary SHA-256 均固定的 GitHub CLI，验证 owner/mode/version，再直接执行 `/usr/local/bin/gh attestation verify`。验证条件包括 exact repository、`production-ci.yml` signer workflow、workflow commit digest、predicate type、source commit/ref 和 `--deny-self-hosted-runners`。只有 cryptographic identity verification 成功才上传 14 天 final publication。独立 always cleanup job使用 staging ID DELETE，`204/404` 之外的响应均失败。

### 11.37.3 运行时授权不是 artifact attestation

GitHub artifact attestation 证明“哪些 bytes 由哪个 protected publication workflow 从哪个 source artifact 发布”，不会授权某次 ledger mutation。`--apply` 仍必须携带短时 canonical publisher attestation，绑定 approval-envelope SHA-256、RecoveryId、repository/workflow commit、run id/attempt 与 protected environment，并由独立 32-64 byte HMAC secret 签发。生产部署必须同时验证：final publication supply-chain、构建进 digest-pinned recovery image 的 exact payload/subjects、image provenance、运行时 HMAC publisher attestation、operator SQL permission gate 和 immutable ledger/evidence结果。

final framework-dependent artifact 不是 Docker runtime acceptance。生产 Job 继续要求 digest-pinned image、GitHub/registry provenance、non-root/read-only/least-capability runtime、dedicated secret、network policy、`restartPolicy: Never`、`backoffLimit: 0`、hard deadline和目标 SQL identity。未在 protected GitHub environment 实际运行 attestation job、未执行 live `gh attestation verify`、未构建并验证 pushed image 或未在目标 SQL/Kubernetes执行，均不能登记为 production passed。

当前成熟度保持 `repository/local contract passed; live production acceptance pending`。Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


## 11.38 Round 162 corrected recovery artifact release contract (2026-08-28)

The reviewed recovery payload has a complete repository/local publication chain. Initial enumeration identities are retained for help, runtimeconfig, deps, entrypoint, and every non-key file; reads use no-follow stable handles where supported; the final tree is re-enumerated before report creation. Publication subject enumeration rejects nested Windows reparse directories as well as leaf links and hard links. This closes the gap where semantic validation and final hashing could otherwise observe different bytes.

The first publish remains a failed release candidate because its executable help omitted the protected apply contract. Source was fixed and rebuilt to a new corrected path; the corrected payload passed with `48 files / 24 libraries / 13,041,930 bytes`, entrypoint digest `sha256:d71f337411086840366cc0ca7eebafe6ba39d54c4468460a7d81653629619503`. Production consumers must verify the final publication subject set and image digest; copying the framework-dependent directory or its report is not a deployment authorization.

The final repository gate passed format, warning-free Release build, Unit `2174/4 skipped`, Integration `1439/459 skipped`, Python `1272/31 skipped`, browser SSE `20`, JavaScript syntax, zero NuGet vulnerability findings, production validators, repository hygiene, actionlint/zizmor, ShellCheck, and a Windows Kubernetes `1.36.0` static artifact. The replay workflow validator now explicitly requires mandatory SQL tests to use both `--no-build` and `--no-restore`, with a mutation test rejecting restore re-entry.

Release authorization is still pending the real boundaries: protected environment reviewers/no-bypass, OIDC/Sigstore issuance and verification, immutable registry digest, Docker effective runtime controls, operator SQL identity and live mutation/reconciliation tests, real API server admission, Service/NetworkPolicy connectivity, external secret/KMS failure, multi-replica fencing, failover, backup/restore, and soak evidence. Per-principal API object authorization is completed at the repository/local contract level in §11.39, and Event Archive Restore stable-handle/publication custody is completed at that level in §11.40. The remaining repository audit backlog includes a physically separate operator HTTPS/mTLS plane and mandatory principal-scoped idempotency for production root submissions; live SQL/Kubernetes multi-replica acceptance remains external evidence. Production remains Docker-only; Host is trusted local development/dry-run only. Status: `repository/local contract passed; live production acceptance pending`.

## 11.39 API scoped principal/tenant ownership 与 legacy migration Gate（2026-08-28，星期五）

### 11.39.1 Credential、scope 与 resource-owner authority

Production API 只接受完整 `AgentApi:Credentials:{index}`：`ApiKey`、独立 `CredentialIdSha256`、稳定 `TenantIdSha256`、稳定 `PrincipalIdSha256` 和非空 scope 集。固定 scope 为 `JobsSubmit`、`JobsRead`、`JobsControl`、`ConversationsRead`、`ConversationsWrite`；retry 同时要求 `JobsControl + JobsSubmit`。认证失败是 `401`，scope 不足是 canonical `403`，跨 owner UUID 与不存在统一为 `404`。Job snapshot、request、result、event access、Conversation 和 idempotency digest 都必须使用同一个服务端解析的 owner，不接受 body/header 中的 tenant/principal claim。

current/next 轮换是 credential-instance rotation，不是 owner migration：两个 tuple 使用不同原始 Key 和不同、不可由 Key 派生的 credential ID，但保持完全相同的 tenant/principal 与 scope。因此两个 Key 可访问相同 durable 资源、对同一个 external idempotency key replay 同一提交，并共享同一个 process-local principal rate-limit partition。owner 或 scope 变化必须作为授权迁移单独评审，不能伪装成普通 Key rotation。

### 11.39.2 Legacy SQL/JSON owner 迁移

schema 升级前冻结新 submission、drain Worker、备份并盘点 legacy Job/Conversation rows。没有 legacy rows 时从真实 migration Secret 同时删除两个 owner key；存在时把所有 legacy rows 归属给一个受审 owner 并同时提供 canonical lowercase digest。默认 migration Job 在私有 wrapper 内设置 read-only session context，并通过同一 `sqlcmd` session 的 `:r` 执行 schema；缺失、半元组、非法 digest 及跨 session 做法都必须阻断。

如果 SQL 目标表为空且启用 `AgentJobs:ImportLegacyJsonOnEmpty`，还必须同时设置 `AgentJobs:LegacyJsonImportOwner:TenantIdSha256` 与 `AgentJobs:LegacyJsonImportOwner:PrincipalIdSha256`。导入 Job、request/result owner 与 idempotency namespace 必须全部绑定该 owner；缺失或非法时 startup fail closed，legacy JSON 源文件保留，不自动绑定 `LocalDevelopment`。

### 11.39.3 Production acceptance boundary

发布验收必须在真实 SQL Server/Azure SQL、真实 Secret rollout、至少两个 API replica 与完整 Ingress 链路验证 owner isolation、scope matrix、current/next quota/idempotency continuity、migration partial-failure handling 和旧 Key revocation。repository tests、静态 Kubernetes contract、local host 与 skipped SQL tests 不能替代现场证据。结论保持 `repository/local contract passed; live production acceptance pending`。

## 11.40 Event Archive Restore stable-handle 与 protected publication custody Gate（2026-08-28，星期五）

### 11.40.1 Artifact 物理 custody 与稳定读取

Event Archive Restore 的隔离发布目录必须是 physical non-reparse directory；raw root、canonical root 和 `validation-report.json` parent 都要分别验证。递归枚举不得跟随 symlink，Windows `FILE_ATTRIBUTE_REPARSE_POINT`/junction、symlink、特殊文件和 `st_nlink > 1` 的 hard link 一律 fail closed。文件数与总字节有固定上限，初始枚举记录每个文件的 `(st_dev, st_ino, st_size, st_mtime_ns)`，语义读取、SQL checksum、dependency manifest、help contract 与最终 SHA-256 都必须绑定该 identity。

每次读取使用 `os.open`，在平台提供时加入 `O_NOFOLLOW`/`O_CLOEXEC`，随后以 `os.fstat` 校验 opened object。pre-open、opened、post-read 与 path-after identity 必须完全一致，读取字节数必须与枚举时 size 一致。所有语义校验完成后重新枚举完整 artifact tree，并同时比较 path set、aggregate bytes 和每个 identity；文件替换、增删、reparse/hard-link 注入或读中漂移均阻断发布。该控制是 fail-closed race detection，不声称在所有文件系统上提供事务快照。

### 11.40.2 Strict JSON 与 write-once evidence

Dependency/predicate/bundle/publication JSON 同时拒绝 duplicate member 与 `NaN`、`Infinity`、`-Infinity`。签名 predicate 的字符串字段必须是 JSON string，run/artifact counter 必须是正 JSON integer；禁止把 bool、数字字符串或其他类型强制转换后接受。attestation ID 也必须保留为受限字符串。

`validation-report.json`、prepared predicate/manifest 和 finalized publication metadata 都是 write-once output：目标存在时包括 dangling link 在内均拒绝；创建必须使用 `O_CREAT | O_EXCL`，在支持时同时使用 `O_NOFOLLOW`，不得 `replace` 或覆盖旧字节。创建后还要核验 opened/committed/path identity。失败候选属于事故证据，必须保留到人工分类完成。

### 11.40.3 Publication tree 与受保护 workflow

publication helper 对 artifact subjects、predicate、Sigstore bundle 与 publication metadata 使用相同 stable-handle custody。verify 在读取任何受信字段前记录包括 root、目录和文件在内的完整 physical tree identity，并在所有 manifest、predicate、bundle、metadata 与 digest 校验完成后再次枚举比较。root 或 nested reparse directory、top-level alias、hard-linked bundle、subject set 漂移、tree identity 漂移和非规范 JSON 类型均拒绝。

GitHub attestation 仍由受保护 default-branch push job 生成，build/staging job 不获得 OIDC 权限；final publication 必须经过本地结构验证和独立 `gh attestation verify` 的 workflow identity/source digest/predicate type 约束。stable-handle 校验只证明 runner 本地候选在验证窗口内满足 repository custody contract，不能替代 GitHub environment reviewer/no-bypass、Sigstore trust、artifact service immutability 或最终生产消费者验证。

### 11.40.4 Repository Gate 与 production acceptance 边界

Python mutation inventory 必须实际执行，至少覆盖 read 中 identity 漂移、初始枚举后替换、最终树增删、并发 report 占位不覆盖、Windows reparse/junction、hard link、严格整数/字符串 JSON、non-string attestation ID、top-level alias 和 verify 末端 tree drift。C# workflow contract 固定这些源码控制和 mutation test inventory，避免后续重构静默删除。

本地通过只能登记为 `repository/local contract passed; live production acceptance pending`。正式签收仍要求同一 commit 在受保护 GitHub environment 中完成真实 attestation 生成/验证与下载消费，并在目标 Docker/Kubernetes/SQL 环境完成 image digest、admission、NetworkPolicy、secret/KMS、multi-replica、HA/failover、backup/restore 和长期 soak。当前主机没有 Docker CLI、原生 Bash或 SQL master connection；Production execution backend 继续只允许 Docker，Host 仅限受信本地开发/干跑。

### 11.40.5 第 166 轮 repository/local evidence

Artifact mutation suite 为 `23 passed-equivalent / 1 skipped / 0 failed`，publication mutation suite 为 `24 passed-equivalent / 2 skipped / 0 failed`，C# production workflow contract 为 `17 passed / 0 skipped / 0 failed`。完整门禁为：format verify 通过；Release build `0 warnings / 0 errors`；Unit `2175 passed / 4 skipped / 0 failed`；Integration `1481 passed / 482 skipped / 0 failed`；Python `1356 ran / 32 skipped / 0 failed`；browser SSE `20 passed / 0 failed`；JavaScript syntax `2 files passed`；NuGet direct/transitive vulnerability findings `0`。

8 个 production validators、GitHub attestation CLI contract（`6 workflows / 10 invocations`）、checksum-pinned actionlint `1.7.12`、zizmor `1.29.0`（`44` 个 reviewed inline ignore）和 ShellCheck `0.11.0`（`5` 个 Bash 文件加 `1` 个 POSIX sh 文件）通过；原生 `bash -n` 因 Bash 不可用未执行。Windows Kubernetes static attempt `298d8c2f1cdb435dbec215ba322448e9` 为 `state=passed / declared files=7`，并复制了 `8` 个当次静态证据文件；该结果只覆盖 render、strict schema 与 security lint，不是 API server admission/runtime 验收。历史 Round 160–165 evidence inventory 均重新按 SHA-256 验证且未改写。最终结论仍是 `repository/local contract passed; live production acceptance pending`。

## 11.41 Agent approve/reject principal-scoped idempotency 发布 Gate（2026-08-28，星期五）

### 11.41.1 强制入口合同

Production 必须保持 `AgentApi:RequireIdempotencyKeyForMutations=true`；应用已有启动验证，禁止为兼容旧客户端把它改为 false。approve/reject 客户端必须为一次逻辑决定生成稳定、不可猜测且符合长度/字符合同的 `Idempotency-Key`，网络 timeout、连接中断或未知响应只能使用原 key 和原请求重试，不能生成新 key“碰碰运气”。key 不得写入日志、trace baggage、metric label、ProblemDetails 或审计明文。

生产部署必须使用支持 durable decision idempotency 的 SQL Server Job store。若运行时退化为不支持该能力的 store，带 key 的 approve/reject 必须返回 `503`，不能降级到进程内 dedupe 或 legacy mutation。数据库 schema、唯一 filtered index `UX_AgentJobs_DecisionIdempotencyKeyHash`、`agent.SubmitAgentJobDecision` procedure、runtime effective-permission validator 和 schema validator 必须在 API/Worker 接流量前全部通过。

### 11.41.2 原子提交与可观测结果

request fingerprint 包含 schema version、tenant/principal digest、JobId、action 和 approve 的 effective integration mode。SQL procedure 在同一事务中锁定 key identity 和 owner-scoped Job 行，并返回五态：

| disposition | HTTP/行为 | 发布判定 |
|---|---|---|
| `Submitted` | `200` 或 `202`，`Idempotency-Replayed: false` | 首次决定已 durable 提交，可由当前或其他 Worker claim 执行 |
| `ExactReplay` | 权威 snapshot，`Idempotency-Replayed: true` | 原 key/原 fingerprint 的安全重试，不重新创建 decision intent |
| `NotFound` | `404` | 对调用 principal 不存在或 owner 不匹配；不得泄露跨 tenant 资源 |
| `IdempotencyConflict` | `409`，不同审批请求 | 同 key 被不同 Job/action/mode/owner 使用；客户端必须停止自动重试并人工核对 |
| `DecisionConflict` | `409`，任务已有不同决定/状态不允许 | 不得用新 key覆盖；进入状态核对或事故流程 |

只允许低基数 disposition/outcome 指标；禁止把 JobId、principal、tenant、key/hash、correlation ID 或 payload 放入 metric label。日志只记录受控 correlation ID、脱敏 disposition、Job 状态和固定 failure code；exact replay 不能误报为新提交吞吐。

### 11.41.3 SQL metadata 防篡改 Gate

`DecisionIdempotencyKeyHash` 与 `DecisionIdempotencyRequestHash` 是 write-once security metadata：

1. 普通 Save 新建不得预带；更新不得增加、删除或修改；leased Save 必须 null-safe 精确匹配。
2. `SubmitDecisionAsync`/`agent.SubmitAgentJobDecision` 是首次绑定的唯一边界；procedure 必须保持 `UPDLOCK,HOLDLOCK`、owner predicates、唯一 key index 和两列 NULL compare-and-set。
3. legacy `TrySubmitDecisionAsync` / `TryBeginDecisionAsync` 必须在连接前拒绝 metadata，UPDATE 必须同时要求两列为 NULL。发布审查不得删除这些双层防御以“兼容”旧调用。
4. File → SQL import 只能迁移已通过 digest/state 验证的 metadata；导入后仍受 SQL write-once 和 owner authority 约束。
5. schema validator 缺少 procedure fragment/index/include/filter、发现 dynamic SQL/`EXECUTE AS` 或 metadata constraint drift 时 readiness 必须 fail closed。

### 11.41.4 Canary、并发矩阵与接受边界

目标 SQL Server 2022 和 Azure SQL Database canary 至少执行：同 key exact replay；同 key 改 approve/reject；同 key 改 integration mode；同 key 跨 Job；同明文 key 跨 principal/tenant；两个副本并发同请求；两个副本并发相反决定；提交后 Worker kill 与另一副本 claim；记录被异常恢复成 `AwaitingApproval` 后 legacy boundary 仍拒绝；schema drift/startup failure；SQL timeout/deadlock retry；backup/restore 后 replay；HA failover 后 replay/conflict 一致。

必须设置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 执行 live SQL fixture，并保存数据库 edition/version、collation、schema hash、procedure definition hash、runtime/operator identity、测试开始结束 UTC、所有 passed/skipped/failed、清理结果和 artifact SHA-256。任何 skipped live SQL case 都不允许进入 production signoff。

当前 repository/local 定向合同为 `6 passed / 0 failed / 0 skipped`，扩展 decision/idempotency 为 `9 passed / 6 skipped / 0 failed`；`6` 个 skipped 原因是 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION is not configured`。在上述 live matrix 和多副本/HA 证据归档前，状态保持 `repository/local contract passed; live production acceptance pending`。

### 11.41.5 第 167 轮发布证据与拒绝提升条件

最终 repository/local Gate 数字：format 通过；Release build `0 warnings / 0 errors`；Unit `2179 passed / 4 skipped / 0 failed`；Integration `1504 passed / 503 skipped / 0 failed`；Python `1356 ran / 32 skipped / 0 failed`；browser SSE `20 passed / 0 failed`，JavaScript syntax `2 files`；NuGet `23` 个项目 direct/transitive vulnerability findings 为 `0`；production validators `8 / 8`。

供应链/静态门禁为 actionlint `1.7.12`（`6 workflows`）、zizmor `1.29.0`（`44 reviewed ignores`）、ShellCheck `0.11.0`（`5 Bash + 1 POSIX sh`）通过。原生 Bash 不可用，所以 `bash -n` 未执行。Kubernetes attempt `round167-20260828-ea50d78d4d5947e4858be6bb923e446c` 使用 Kubernetes `1.36.0`，`state=passed`；artifact contract 的 `7` 个 payload 加 `gate-status.json` 共 `8` 个文件已复制并逐项 hash 验证。该 attempt 是 Windows static render/schema/security lint，不是目标集群 API/admission/runtime acceptance。

Round 160–166 七轮 historical evidence inventory 已重新逐项验证 SHA-256 且未改写；repository text hygiene 封存前为 `875 files passed`。`15-browser-javascript-contracts-attempt-1-wrong-path.log` 与 `17-decision-idempotency-targeted-attempt-1-overbroad-filter.log` 必须随 artifact 保留，不能删除或用权威成功日志覆盖。

任何 `4` 个 Unit skip、`503` 个 Integration skip、`32` 个 Python skip、`6` 个 targeted SQL skip、source/static/local validator、Windows Kubernetes artifact 或未运行的 native shell 都必须从 production signoff 集合排除。发布仍需绑定 exact immutable image digest、目标 SQL migration hash、目标 Kubernetes/NetworkPolicy/storage/secret provider、受保护 GitHub environment/OIDC/Sigstore、multi-replica/HA/backup-restore/fault-injection/soak 证据；否则保持 `repository/local contract passed; live production acceptance pending`。

## 11.42 SQL decision response protocol 发布 Gate（Round 168）

`agent.SubmitAgentJobDecision` 的 result shape 是版本化生产协议，不是可随意转换的内部实现细节。发布必须同时满足：procedure 四个控制流出口各自返回一列具名 `Disposition` 的 SQL `int`；API 使用 reader；只接受一个 result set、一行、一列、精确列名、CLR `Int32`、非 NULL 和已定义五态。禁止恢复 `ExecuteScalarAsync`、`Convert.ToInt32`、忽略额外 result set、接受 `smallint`/`bigint`/字符串或把未知 integer 映射到默认状态。

Startup schema validation 必须在接流量前核对四个显式输出片段。若 readiness 无法读取 definition、procedure 被加密、alias/type/出口发生漂移，或应用与 migration 版本不兼容，必须阻止 rollout；不得跳过 validator 后继续运行。Reader validation 必须发生在任何 decision event insert 和 transaction commit 之前，所有 malformed response 都必须 rollback，且不得降级到 File/in-memory store 或 legacy decision API。

### 11.42.1 目标环境验收矩阵

在 SQL Server 2022 与 Azure SQL Database 上，用真实 runtime identity 分别注入：零 result set、额外 result set、零/多行、零/多列、错误 alias/casing、NULL、`smallint`、`bigint`、string、`-1`、`5` 与超大 integer。每个 case 都要保存 UTC、edition/version/compatibility/collation、procedure definition hash、migration identity、application digest、exception/telemetry、Job/event before-after snapshot，并证明事务无副作用。

随后执行 exact replay、same-key/different-request、different-decision、cross-principal/cross-tenant、相反决定并发、timeout/deadlock/cancellation、process restart、connection reset、rolling version skew、HA/failover、backup/restore 和多 replica 矩阵。只有证据绑定 exact source revision、migration set 与 immutable OCI digest 才可进入 production signoff。

### 11.42.2 当前发布边界

本地主机没有 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`、Docker daemon 或目标 Kubernetes/受保护发布环境。Source-contract、DataTableReader conformance、startup validator、build、skipped tests 和静态 Kubernetes 均不是 live SQL/Docker/Kubernetes 验收。生产配置继续要求 `AgentApi:RequireIdempotencyKeyForMutations=true`、`AgentJobs` provider `SqlServer`、`AgentExecution` backend `Docker`；Host 仅限 trusted local development/dry-run。状态保持 `repository/local contract passed; live production acceptance pending`。

### 11.42.3 Round 168 repository Gate 基线

发布审核可复核的本地基线为：strict response tests `21 passed / 0 skipped / 0 failed`；schema validator `37 passed / 49 skipped / 0 failed`；build `0 warnings / 0 errors`；Unit `2179/4/0`；Integration `1522/503/0`；Python `1356/32/0`；browser `20/0`；NuGet `23 project reports / 0 findings`；production validators `8/8`。Repository text hygiene 为 `876 files passed`；workflow/static shell gates通过；Kubernetes static attempt 仅认 `round168-20260829-7fce2f7c5cbc477eb9acc304bc5f9ce6`，其范围只有 Windows render、strict schema 和 security lint。

`49` 个 targeted schema skip、`503` 个 Integration skip、`32` 个 Python skip、`4` 个 Unit skip 与 native Bash/Docker/live SQL/target Kubernetes/protected publication 缺口必须进入 release exception report。任何 skip/static/local result 都不得登记为 production passed。只有绑定 exact source revision、migration set 和 immutable OCI digest 的 live evidence 才能改变成熟度。

## 11.43 SQL mutation response protocol 与 cancellation commit atomicity 发布 Gate（Round 169）

Round 169 将三个会改变 durable Job/approval/cancellation 状态的 SQL 返回值视为版本化生产协议，而不是可转换的数据。发布包、startup validator、应用 parser 与数据库 procedure 必须来自同一 exact release digest；任何一侧漂移都应阻断启动或在事务内 fail closed。

### 11.43.1 固定响应合同

- `agent.AssertAgentJobCancellationAcknowledgement`：恰好一个 result set、一行、一列；列名 `CanAcknowledge`，SQL `bit`/CLR `Boolean`，非 NULL；禁止额外行和 result set。
- `agent.SuspendAgentJobForCommandApproval`：按顺序返回 `ApprovalId uniqueidentifier`、`OperationId uniqueidentifier`、`RequestedAt datetimeoffset(7)`、`ExpiresAt datetimeoffset(7)`、`IdempotentReplay bit`；全部非 NULL，两个 ID 非空且 `ExpiresAt > RequestedAt`。
- `agent.RequestAgentJobCancellation`：按顺序返回 `Accepted bit`、`Disposition tinyint`、`RequestId uniqueidentifier NULL`、`JobStatus tinyint NULL`、`JobUpdatedAt datetimeoffset(7) NULL`；只允许四个 disposition，`Accepted` 必须与 disposition 一致，Accepted 必须携带非空 request receipt，NotFound 不得携带 durable metadata。

startup schema validator 必须同时固定 procedure 参数、关键锁/ledger/owner 条件、结果变量的 SQL 类型和最终 aliases。不得通过列重命名、宽松 `Convert.*`、`ExecuteScalar`、`SingleResult`、额外调试 SELECT 或兼容视图绕过该合同。

### 11.43.2 原子提交顺序

`RequestAgentJobCancellation` 的客户端必须先创建外层 `SqlTransaction`，再在该 transaction 上执行 procedure。procedure 内部 `BEGIN/COMMIT` 只改变嵌套 `@@TRANCOUNT`；物理提交必须等到客户端读取完整结果、验证 shape/type/null/domain/跨字段不变量并确认没有额外数据后才执行。解析异常、driver 异常、取消、commit 失败或已映射的 SQL conflict 均进入 rollback 路径。

该设计避免“数据库 mutation 已提交，但响应已漂移或不可解释”的发布状态。它不消除 commit acknowledgement 丢失、连接中断或 failover 后的 unknown-outcome；生产调用仍必须携带 durable idempotency key，并通过只读 Job/event/ledger authority 对账，禁止换新 key 盲重试。

### 11.43.3 发布顺序与回滚

1. 在隔离 SQL 副本执行 migration，保存 procedure definition hash、数据库 compatibility/collation、运行身份与 exact image/source digest。
2. 使用目标 runtime identity 运行 startup schema validator；任一 missing/renamed/retyped/extra-result 漂移都阻断 rollout。
3. 运行四态 cancellation、approval exact replay、acknowledgement true/false、malformed response、并发、timeout、connection abort 和 failover matrix；确认 malformed response 在 outer commit 前 rollback。
4. canary 只允许 `AgentApi:RequireIdempotencyKeyForMutations=true`、`AgentJobs=SqlServer`、`AgentExecution=Docker`。Host backend 仅限 trusted local development/dry-run，不是生产回退。
5. 回滚必须恢复成相互兼容的应用+procedure 组合。禁止只回滚应用而保留新 protocol、只热改 procedure、关闭 startup validator 或把 provider 切到 File。

Windows 本地 DataTableReader/source-contract、静态 schema、Kubernetes render 和 repository tests 不能替代 SQL Server 2022/Azure SQL、HA/failover、Docker、目标 Kubernetes、多副本、backup/restore 与长期 soak。当前状态仍为 `repository/local contract passed; live production acceptance pending`。

## 11.44 SQL lease lifecycle response protocol 与 commit atomicity 发布 Gate（Round 170）

Round 170 将 run/decision claim、lease renewal 和 leased snapshot save 的 SQL 返回值视为版本化生产协议。应用 SQL 文本、parser、事务顺序、测试与发布镜像必须来自同一 exact source/release digest；任何 response drift 都必须在 transaction 内 fail closed。

### 11.44.1 固定响应合同

| 边界 | 精确列协议 | 关键语义 |
|---|---|---|
| run/decision claim | `JobId Guid`、`TenantIdSha256 string`、`PrincipalIdSha256 string`、`Status byte`、`Payload string`、`LeaseOwner string`、`PreviousFencingToken long`、`FencingToken long`、`LeaseIssuedAt DateTimeOffset`、`LeaseExpiresAt DateTimeOffset`、`CancellationRequested bool`、`ParentJobId Guid?`、`DecisionIdempotencyKeyHash string?`、`DecisionIdempotencyRequestHash string?` | zero-or-one row、一个 result set；canonical owner/hash pair；execution status；`FencingToken=Previous+1`；expiry 晚于 issued；caller context 的 Job/owner/status/lifetime 精确匹配 |
| renewal | `JobId Guid`、`Status byte`、`LeaseOwner string`、`FencingToken long`、`LeaseRenewedAt DateTimeOffset`、`LeaseExpiresAt DateTimeOffset`、`CancellationRequested bool` | zero-or-one row、一个 result set；同一 Job/owner/token；execution status；exact requested lifetime；空行表示 lost lease |
| leased save | `JobId Guid`、`Status byte`、`LeaseOwner string?`、`FencingToken long`、`CancellationRequested bool`、`Saved bool` | zero-or-one row、一个 result set；与 snapshot Job/status/token 一致；release 后 owner 为 NULL，retain 时 owner 不变；cancellation 单调；`Saved=true`；空行表示 lost lease |

所有协议都严格检查 column count/name/order/CLR type、NULL、row cardinality、extra result set 和领域不变量。禁止恢复 `ExecuteScalar`、`Convert.*`、按 ordinal 读取部分列、忽略额外 row/result set 或容忍 renamed aliases。

### 11.44.2 原子提交顺序

1. 打开 connection 和 caller-owned transaction。
2. 在 transaction 上执行 claim/renew/save SQL。
3. 读取完整 result protocol，拒绝 shape/type/null/cardinality/semantic drift。
4. 绑定 caller context：请求 Job/owner/status/fence/lifetime 或 snapshot/release disposition。
5. claim 在同一 transaction 内反序列化 Job 并读取最近 events；save 在同一 transaction 内插入新 events。
6. 只有上述步骤全部成功才 `CommitAsync`；无 row 按 no-claim/lost-lease rollback，任何异常进入 best-effort rollback 后重新抛出。

该顺序防止“lease mutation 已 autocommit，但 Worker 无法安全解释或物化 claim”。它不消除 commit acknowledgement 丢失：连接在 commit 附近中断时结果仍是 unknown，必须以 durable Job/lease/event authority 对账，不能凭客户端异常猜测未提交。

### 11.44.3 发布与 live SQL 矩阵

1. 在 SQL Server 2022 和目标 Azure SQL SKU 上部署 exact migration/application pair，保存 source/image digest、SQL version/edition/compatibility/collation、runtime principal 与 query text hash。
2. 使用 production runtime identity 运行正常 claim、定向 decision、decision recovery、renew、save retain/release；验证真实 driver 返回的列名、CLR type、datetimeoffset 精度、NULL 和 `OUTPUT deleted/inserted` 行为。
3. 注入 renamed/reordered/retyped/nullable/extra/missing column、额外 row/result set、trigger/debug SELECT、错误 owner/status/fence、非 successor token、错误 lifetime、release owner 未清空和 cancellation downgrade；确认 commit 前 fail closed 并 rollback。
4. 执行两个以上 Worker 的并发 claim、expired-lease takeover、stale owner renew/save、deadlock、statement timeout、connection abort、SQL restart/failover 与网络分区；用 authoritative read 证明单一 fence owner和 unknown-outcome reconciliation。
5. 绑定 pushed immutable OCI digest 在目标 Kubernetes 执行 SIGTERM/SIGKILL、Pod/Node loss、滚动升级、多 replica/RWX、backup/restore 和 soak。禁止用 File provider 或 Host backend 作为生产回退。

当前本地严格 lease class `94/0/0`、store protocol target `171/79/0`、manager/approval/decision target `210/32/0`，format 与 Release build 通过；这些仅是 repository/local contract。生产仍要求 `AgentApi:RequireIdempotencyKeyForMutations=true`、`AgentJobs=SqlServer`、`AgentExecution=Docker`，最终状态为 `repository/local contract passed; live production acceptance pending`。

### 11.44.4 Round 170 发布证据

发布审核只接受最终权威日志：strict lease `94/0/0`，store protocol target `171/79/0`，manager/approval/decision `210/32/0`，Unit `2179/4/0`，Integration `1666/504/0`，Python `1356/32/0`，browser `20/0`，NuGet `23/0`，production validators `8/8`。actionlint `1.7.12`、zizmor `1.29.0`、ShellCheck `0.11.0`、Windows Kubernetes static attempt `round170-20260829-ea04b30763e543d0899435f8ee43ed70`、Round 160–169 sealed inventory、repository text hygiene `878 files`、final format 与 Release build `0 warnings / 0 errors` 均通过。

失败日志必须随 release evidence 保留：`Tee-Object -LiteralPath` 参数错误的四个未执行 attempt，以及文档 CRLF 导致的 production-validator/Python 失败，均不能删除或改写为成功。LF-only 修复后的 final logs 才是发布 Gate。即便本地 Gate 全绿，未完成 SQL Server 2022/Azure SQL、Docker immutable image、target Kubernetes、多副本 fencing/failover 和 protected release 的 digest-bound live matrix 时，发布状态只能是 `repository/local contract passed; live production acceptance pending`。

## 11.45 SQL project-lock callback isolation 发布 Gate（Round 172）

### 11.45.1 固定运行时合同

1. `IProjectLockLease.LeaseLostToken` 只能作为 consumer notification，禁止再用作 SQL monitor、command gate 或 ownership probe 的内部 lifetime token。
2. lease state 必须先原子进入 `Lost`/`Disposing`，再取消内部 operational lifetime，最后发布公共通知。
3. 公共通知必须使用非等待的 `CancelAsync()`；调用返回前 `IsCancellationRequested` 已同步变为 `true`，但现有 callback 在 default scheduler 上异步结算。
4. callback task fault 必须被显式观察；notification CTS 只能在 callback task 已完成时释放，否则必须延迟释放。
5. blocking、throwing 或重入 consumer callback 不得延迟 monitor settlement、显式 application-lock release、dedicated non-pooled session disposal 或并发 `DisposeAsync` completion。
6. consumer callback 仍必须是无阻塞、无外部 I/O、无同步等待和无锁反转的快速信号处理器；隔离层只负责防止它接管 SQL 资源生命周期。

### 11.45.2 发布与回滚顺序

1. 先运行 Round 172 SQL-free lifecycle matrix 与 source-contract Gate，确认旧 baseline 在 `500ms` 内可复现阻塞，而新实现相同 case 通过。
2. canary 必须使用 production invariants：`AgentApi:RequireIdempotencyKeyForMutations=true`、`AgentJobs=SqlServer`、`AgentExecution=Docker`；Host backend 不能参与生产验收。
3. 在隔离 SQL fixture 上同时执行 active probe、connection/session kill、blocking callback、throwing callback、并发 dispose 与随后锁接管；记录 exact image digest、SQL edition/version、driver version、session id、resource hash、时间线和清理结果。
4. 只有 connection-loss dispatch、fail-closed mutation、session closure 和后继 worker takeover 都满足目标 SLO，才允许扩大流量。
5. 回滚不得恢复共享 `_leaseLifetime.Token` 或 synchronous public `Cancel()`。若 live driver cancellation 暴露新问题，冻结 source identity、停止新 claim、保留 dedicated session/SQL 取证并回滚整个 Worker image。

### 11.45.3 当前证据边界

本地 fake session、`PeriodicTimer`、source-contract 与 callback race 测试证明 repository contract，不证明真实 `SqlConnection` 在网络断连、command timeout、server abort、HA/failover 或线程池压力下的结算时序。当前主机没有 SQL master connection、Docker daemon、原生 Bash 或目标 Kubernetes，因此发布状态只能是 `repository/local contract passed; live production acceptance pending`。


### Round 172 部署前完整本地 Gate
权威复跑结果：targeted SQL project-lock `84 passed / 4 skipped / 0 failed`；Unit `2179 passed / 4 skipped / 0 failed`；Integration `1739 passed / 504 skipped / 0 failed`；Python CI `1358 ran / 32 skipped / 0 failed`；browser JavaScript 为 `2` 个 `node --check` 文件和 `20 passed / 0 failed`。NuGet direct/transitive audit 覆盖 `23` 个 project report、`0` 个 vulnerability finding；`8/8` production validators、actionlint `1.7.12`、zizmor `1.29.0`（`0` finding，`44` reviewed ignores）和 ShellCheck `0.11.0`（`5` 个 Bash、`1` 个 POSIX sh）通过。Windows Kubernetes static attempt `round172-20260829-534e703f08c042a9992eb6593cfa1233` 为 `passed`，复制 `7` 个 declared payload 加 `gate-status.json` 共 `8` 个文件并逐个复核 SHA-256；Round 160–171 共十二轮 sealed inventory 完整性通过。最终 `dotnet format --verify-no-changes` 和 Release build `0 warnings / 0 errors` 通过；repository text hygiene 为 `879 files passed`。

上述结果证明 repository/local contracts，不替代 live SQL、Docker、原生 Bash、目标 Kubernetes、受保护 GitHub environment 和长时间负载/故障注入验收。实现方式固定为“独立实现、语义对标”，成熟度保持 `repository/local contract passed; live production acceptance pending`。

## Explicit remote BuildKit entitlement boundary (2026-08-31)

Round 211 修正了 Round 210 的假设：仅给 `docker/setup-buildx-action` 设置非空 daemon flags 不能证明 entitlement 已关闭。Buildx `v0.36.1` 的 `docker-container` driver 会为其管理的 daemon 隐式加入 `network.host`；因此生产发布不再让 setup-buildx 创建或配置 daemon。六个真实构建 builder（主应用 primary/rebuild、CSI probe primary/verification、Azure verifier primary/verification）统一采用 **explicit BuildKit daemon + Buildx remote driver**：`tools/ci/remote_buildkit_boundary.py` 以固定 OCI index digest 启动 BuildKit 容器，容器固定 privileged、bridge network、`restart=no`，且 `Config.Cmd` 必须精确等于 `["--log-format=text"]`；setup-buildx 只以 `driver: remote` 连接精确的 `docker-container://<container>` endpoint，并固定 `use: false`、`install: false`、`cache-binary: false`、`cleanup: true`。release promotion 不启动 daemon，也不调用 setup-buildx，只安装经过 SHA-256 校验且版本/commit 一致的 Buildx client。

共享 helper 和三个 fail-closed validator 会在构建前验证容器 ID、固定 image digest、唯一 command、privileged、bridge、restart policy、running state，以及 `docker buildx inspect --bootstrap` 的 `Driver: remote`；任何 `allow-insecure-entitlement`、`security.insecure`、`network.host`、build request `allow:`/`--allow`、旧 `driver: docker-container`、`driver-opts`、daemon config/flags 输入或 endpoint 漂移都会阻断。每个 daemon 都在构建后通过 `if: always()` capture inspect/logs，再删除 remote builder 和容器，并证明资源已不存在。

真实 GitHub runner 验收必须保存 start/verify/capture/cleanup evidence，并逐项确认：`docker buildx inspect --bootstrap` 为 remote driver；容器 image digest、`Config.Cmd`、privileged、bridge、`restart=no` 和 running state精确匹配；capture 后 builder/容器确实删除；分别请求 host network 和 `security.insecure` 的负向构建在签名、attestation 和 tag promotion 前被拒绝。当前主机没有 Docker/Buildx CLI，无法执行这组现场验证；在真实 GitHub/BuildKit/GHCR 证据齐全前，结论保持 **repository/local contract passed; live production acceptance pending**。

## BuildKit evidence custody

发布 workflow 中所有 `remote_buildkit_boundary.py verify/capture` 必须同时提供绝对的 `--workspace "${GITHUB_WORKSPACE}"` 与固定的 workspace-relative `--evidence-dir`。helper 仅接受 Linux runner，并从 `/` 使用 directory-fd/openat 风格逐级打开路径；每一层都带 `O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC`，因此 workspace 或 evidence 目录中的 symlink、`..`、非目录节点与目录 identity drift 都会 fail closed。证据文件用 `O_CREAT | O_EXCL | O_NOFOLLOW` 和 `0600` no-replace 创建，校验 regular-file、`st_nlink == 1`、稳定的 device/inode 与精确长度，然后依次 `fsync` 文件及证据目录。任何同名预置文件都会阻断发布，写入失败产生的部分文件不会被删除或覆盖；应在新的干净 runner 上重新执行。此 BuildKit evidence custody 是 repository/local 合同，真实生产验收状态仍是 **repository/local contract passed; live production acceptance pending**。

## Release pushed-image artifact upload custody

`release-image.yml` 的 pushed-image evidence 只能在 `release_artifact_custody.py finalize` 成功后上传。受审阅合同固定 22 个 source member；finalizer 使用 Linux root-anchored directory-fd/no-follow traversal、single-link regular-file admission、stable descriptor hashing、device/inode/length checks、bounded bytes、read-only lockdown、exclusive canonical manifest 与 file/directory `fsync`。目录降为 `0500` 并同步后，helper 必须 terminal reread/validate manifest，以重新初始化的递减 aggregate budget rehash 全部 22 个成员，要求 initial rows、manifest rows 与 terminal rows exact 相等，再次核对 membership，并从 `/` fresh reopen 路径，要求 fresh fd 与原 directory fd 的 device/inode identity 相同。GitHub artifact 必须采用 run/attempt 唯一名称，`if-no-files-found: error`、hidden exclusion 与 no-overwrite；workflow 还验证并导出 action 返回的 immutable artifact ID、artifact SHA-256 digest 和 canonical URL。随后必须用该 immutable ID 下载同一 artifact 到 `${RUNNER_TEMP}` 的预先不存在、`0700`、attempt-bound 目录，并调用 `release_artifact_custody.py verify`：下载副本必须具备 exact 22+manifest membership，manifest 必须是 strict UTF-8、无 duplicate key、canonical byte form且精确绑定 contract/artifact/source commit/run/attempt，所有成员须再次通过 no-follow stable descriptor hash、single-link、size、device/inode/length 与 manifest SHA-256 对比。finalize/verify 的 512 MiB aggregate ceiling 是读取预算而不只是事后求和：每个 canonical member 只获得 `MAX_TOTAL_BYTES - total` 的剩余预算，初始 `st_size` 超限时不会开始读取，读取中的增长只允许读取到 bound+1 用于检测后立即阻断。运维人员不得把 artifact 名称当作 identity，也不得把本地 manifest SHA-256 当作 GitHub ZIP digest；下游现场 Gate 应同时绑定 immutable artifact ID、action output digest、manifest context 和逐文件 digest。terminal reconciliation 只证明 helper 返回前、目录锁定后的 pathname 状态；`0400/0500` 不是针对同 UID/root 的强制不可变边界，helper 返回后到 upload 读取之间仍存在 TOCTOU。post-upload immutable-ID download、action digest enforcement 与下载副本复核仍是最终 fail-closed authority；仓库合同也不能代替真实 GitHub-hosted runner、Artifact service、GHCR、OIDC/Sigstore 或 Kubernetes 验收。阶段结论保持 **repository/local contract passed; live production acceptance pending**。

## GitHub Actions artifact rerun isolation（Round 216，2026-08-31）

发布前必须运行 `python3 tools/ci/validate_github_artifact_upload_contract.py .`，并继续通过 `tools/ci/lint_github_actions.sh`。validator 覆盖 `.github/workflows` 下全部 6 个 YAML workflow，并要求每个 `actions/upload-artifact` step：使用 lower-case 40 字符 commit SHA；artifact 名称同时且各一次包含 `${{ github.run_id }}` 与 `${{ github.run_attempt }}`；同一 workflow 内名称唯一；显式设置 `if-no-files-found: error`、`include-hidden-files: false`、`overwrite: false`；上传 path 必须存在于 `with` mapping。当前受审基线为 25 个 upload step，数量漂移必须伴随 validator/C# contract 审查，不能静默放宽。

运维含义：同一个 `run_id` 的重新运行会获得新的 `run_attempt`，因此每次 attempt 写入独立 immutable artifact，而不是覆盖或追加前一次归档；任何缺失 evidence 都使 upload 失败，隐藏文件不会被意外纳入，rerun 也不能借 `overwrite` 改写旧证据。真实发布仍须在 GitHub hosted runner 上验证 artifact ID、retention、下载 digest 与权限边界，并完成 Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR 现场验收。NuGet direct/transitive audit、fail-closed 语义与 Replay tuple 不变；结论保持 **repository/local contract passed; live production acceptance pending**。

## GitHub Actions exact artifact download isolation（Round 217，2026-08-31）

发布前必须运行 `python3 tools/ci/validate_github_artifact_download_contract.py .`，并继续通过 `tools/ci/lint_github_actions.sh`。validator 覆盖 `.github/workflows` 下全部 6 个 YAML workflow 和 12 个 `actions/download-artifact` step，要求：

- action reference 是 lower-case 40 字符 commit SHA；step 有 canonical scalar 名称和唯一 `with` mapping；
- `artifact-ids` 与 `name` 必须且只能存在一个，禁止 `pattern`，`artifact-ids` 不得表达多个 ID；
- `digest-mismatch: error` 与 `merge-multiple: false` 必须显式存在；
- `path` 必须位于 `artifacts/...` 或 `${{ runner.temp }}/...` 的专用目录，拒绝 glob、反斜杠、dot segment、空目录名和 workflow 内目标冲突；
- 跨 run 读取必须同时提供 `github-token`、`repository`、`run-id`，且 token/repository 固定为当前 workflow token 和当前 repository；缺一项、PAT 或其他 repository 均 fail closed。

运维人员不得用 artifact name、pattern 或 merge 行为替代 immutable artifact ID；同-run生产者已提供 ID 时必须继续按 ID 下载。reviewed cross-run name/ID 必须来自独立批准记录，并在解压或执行前验证 source run、attempt、commit、workflow、artifact digest、manifest 和成员 digest；`digest-mismatch: error` 只验证 GitHub action 暴露的 archive digest，不替代内容级 provenance/custody。真实 GitHub hosted runner、Artifact service、权限、retention 和跨 run API 行为仍须现场验收；Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR 也未由本地合同证明。NuGet direct/transitive audit、fail-closed 语义和 Replay tuple 不变，状态保持 **repository/local contract passed; live production acceptance pending**。
## GitHub Actions 显式 artifact retention 边界（Round 218，2026-08-31）

生产 workflow 不得依赖 GitHub repository/organization 的默认 artifact retention。每个 `actions/upload-artifact` step 必须显式提供单一 canonical scalar `retention-days`，且只能取经 change review 固定的 `1`、`14`、`30`、`90`：1 天仅用于 attempt-bound staging/handoff，14 天用于 CI/运维证据，30 天用于一般发布证据，90 天用于受保护 verifier/签名/审计证据。`0`、缺失值、表达式、引号/前导零伪装、负数、超界值或其他任意天数全部 fail closed；新增 artifact 类型必须先完成数据分类、审计/法务需求和成本评审，再扩展 validator，而不能借 repository default 绕过。

`validate_github_artifact_upload_contract.py` 与 `ProductionWorkflowContractTests` repository-wide 枚举 6 个 workflow 的 25 个上传，要求 retention key 恰好一次且属于受审 tier，并继续保持 immutable SHA、attempt-bound 名称、`if-no-files-found: error`、`include-hidden-files: false`、`overwrite: false`。运维验收仍须在真实 GitHub 组织检查最终生效的 repository/org retention 上限、到期删除、手工删除权限、下载访问、legal hold、备份/导出和审计日志；本地 YAML 合同不能证明服务端删除或数据治理完成。NuGet direct/transitive vulnerability audit、Replay tuple 和既有 fail-closed 边界不得削弱，状态保持 **repository/local contract passed; live production acceptance pending**。

## GitHub Actions artifact upload 最小路径边界（Round 219，2026-08-31）

每个生产 `actions/upload-artifact` 的 `path` 必须显式落在两个受审根之一：repository-local `artifacts/<bounded-child>`，或隔离 verifier 使用的 `${{ runner.temp }}/<bounded-child>`。不得上传 `.`、repository root、裸 `artifacts/`、裸 runner temp、绝对路径、Windows 路径、父目录穿越、glob/negation、隐藏 segment 或任何未批准 expression。多路径只能使用 canonical `|` literal block，最多 16 项，每项不超过 240 字符；同一上传不得混合两个根、不得重复，也不得同时列出目录及其后代。新增根、表达式、glob 或更大清单必须经过敏感数据分类、最小披露、容量和恢复评审后修改 validator，不能在 workflow 中直接绕过。

`validate_github_artifact_upload_contract.py` 对原始 canonical YAML 行进行解析，不依赖会折叠 block scalar 的宽松 YAML round-trip；`ArtifactUploadStep.artifact_paths` 保存已验证清单，Python mutation tests 覆盖 root escape、绝对路径、`..`、glob、隐藏文件、表达式、混根、重叠、重复、数量/长度和 block 语法，独立 C# workflow contract 再枚举全部 25 个上传。部署现场仍须在 GitHub hosted runner 验证实际归档成员、symlink/权限行为、敏感信息扫描、压缩包内容及下载后的 digest/custody；本地静态合同不能证明服务端归档内容。状态保持 **repository/local contract passed; live production acceptance pending**。

参考：[GitHub 官方 `actions/upload-artifact` README](https://github.com/actions/upload-artifact#usage) 说明 `path` 可接受文件、目录、通配模式、绝对/相对路径和多行路径，且多路径以最小共同祖先组织归档；[GitHub Docs：Store and share data with workflow artifacts](https://docs.github.com/en/actions/tutorials/store-and-share-data) 说明 artifact 用于持久化并在 job 间共享输出。

## GitHub Actions artifact upload 语义路径身份碰撞边界（Round 220，2026-08-31）

Artifact upload 多路径清单的唯一性必须按受审路径身份而不只是原始字符串判断。`artifacts/result` 与 `artifacts/result/`、`${{ runner.temp }}/result` 与 `${{ runner.temp }}/result/` 均是同一 identity；同时声明会产生重复选择和审计歧义，必须在上传前拒绝。Validator 先保留 exact-string 去重，再对每个已验证条目执行单次尾斜杠规范化并使用 ordinal set 拒绝碰撞，然后才执行祖先/后代重叠检查。不得通过修改 workflow 拼写绕过该顺序。

部署现场仍须检查真实上传 archive 的成员、路径解析和 symlink/权限行为；本地合同只证明 repository 声明及 mutation fail-closed。NuGet direct/transitive vulnerability audit 与 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 不变；状态保持 **repository/local contract passed; live production acceptance pending**。

### Round 221 application runtime-state 排除与部署边界（2026-08-31）

`src/CodingAgent.Api/App_Data` 仅允许作为开发/运行时产生的 conversation/job 状态位置，不得进入 source payload、repository commit、Docker build context、build output 或 publish output。Round 221 的 pre-fix publish 在该目录发现并复制了 3 个 stale JSON；修复后 `.gitignore` 使用最终规则 `**/App_Data/`，`.dockerignore` 使用最终规则 `**/App_Data` 和 `**/App_Data/**`，`CodingAgent.Api.csproj` 对 `Content` 与 `None` 的 `App_Data\**\*` 都设置 `CopyToOutputDirectory="Never"`、`CopyToPublishDirectory="Never"`。

`tools/ci/validate_runtime_state_exclusion.py` 已接入 authoritative lint gate，要求 ignore/MSBuild 声明唯一、顺序不允许被后置 negation 覆盖，且 source runtime directory 只能包含普通目录，不得包含 payload、symlink、junction 或特殊文件。NuGet restore validator 继续要求 `.tmp-*` 与 `.coding-agent-nuget-*` 相邻，并拒绝该 pair 后的任何 negation，但允许后续纯排除规则。Round 221 post-fix canary 在全新 Release build 与 publish 输出中均得到 `0` 个 `App_Data` entry，随后删除 canary、pre-fix/post-fix 临时输出。生产部署仍须把状态写入受备份、加密、容量限制、租户隔离和恢复演练覆盖的外部存储；不得通过重新包含 `App_Data`、修改 MSBuild copy metadata 或扩大 Docker context 绕过合同。

该本地验证不证明真实 Docker/BuildKit image layers、Kubernetes volume ownership/permissions、SQL 或对象存储一致性、备份恢复和多副本并发行为。NuGet direct/transitive vulnerability audit、既有 fail-closed 合同及 Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 保持不变；阶段结论为 **repository/local contract passed; live production acceptance pending**。


## Telemetry pipeline health adapter evidence（Round 225，2026-08-31）

每个生产环境在解除 telemetry 阻断前必须实现并提交 `deploy/observability/telemetry-pipeline-health-policy.json` 的 adapter evidence。该 evidence 必须固定 Collector distribution/version，给出 application heartbeat/self-diagnostics 与 Collector internal telemetry 的 exact backend metric-name/resource mapping，提供 `coding-agent-api`、`coding-agent-worker` freshness query、独立本地日志 query、全部 alert windows/missing-data 行为、notification route 与 alert-engine health query，并记录 owner 和 review timestamp。

部署 smoke 必须生成可审计的 synthetic fault 结果：unreachable/slow Collector、429/5xx、application batch queue overflow、Collector queue saturation/restart、backend ingest stall、alert-engine 或 notification-route failure。任何 application、Collector、backend、alert-engine 或 notification-route telemetry silence 都必须解释为 `not-healthy`，不得回退为健康。基础 Kubernetes manifest 只声明 mTLS OTLP client，不捆绑 Prometheus/Prometheus Operator；backend-specific alert rules 由环境 adapter 管理，不得把未经版本/名称映射验收的规则塞进 base。

本地 validator、mutation tests 和 ObservableGauge test 不证明真实 Collector scrape/export independence、backend ingest/query、日志通道独立性、告警引擎/通知送达或 fault injection 时间线。真实现场 evidence 未齐前，结论保持 **repository/local contract passed; live production acceptance pending**。

## Collector reliable-delivery adapter evidence（Round 226，2026-08-31）

每个生产环境必须提交 `deploy/observability/collector-reliable-delivery-policy.json` 对应的 Collector reliable-delivery adapter evidence。Evidence 必须固定 Collector distribution/version/image digest、rendered config digest、组件 inventory 与 `file_storage` beta 风险接受，并列出 metrics/traces exporter 的 queue、retry、timeout、overflow、storage reference 和 service-extension 注册值。若不使用受审 `v0.159.0`，必须针对 queue admission、restart replay、retry exhaustion、permanent errors、Auth-extension context、corruption/recreate 和 internal telemetry 做逐项语义差异评审。

Storage evidence 必须包含 volume class、绝对路径、ownership/permissions、单 writer、静态加密、有限正数 `max_size`、`fsync`、容量余量、compaction 峰值 I/O、recreate/腐坏备份和 backup/restore custody。Exporter credential 不得依赖持久队列保存 Auth-extension context；Collector 重启后必须从受控身份来源重新取得认证材料。Repository Kubernetes base 不包含 Collector Deployment，这些值不能由本地 manifest gate 代替。

Release 阻断 evidence 必须包含 synthetic fault 时间线和 accepted/enqueued/sent/lost/duplicate reconciliation：backend outage、429/5xx、process/Pod restart、PV reattach、两种 overflow 行为、disk/storage fault、corruption、retry exhaustion、permanent error 与 graceful shutdown。Independent monitoring 必须证明 enqueue/send-failure、`error.permanent`、queue pressure、storage/capacity 和 telemetry silence 告警不依赖 application OTLP pipeline。Persistent queue 只提供 at-least-once restart recovery，不能证明 exactly-once、backend receipt 或完整性。

在真实 Collector、Kubernetes/PV、backend、identity、alert engine 和 notification route evidence 齐全前，本地 validator 结果只能表述为 **repository/local contract passed; live production acceptance pending**。

## OpenTelemetry trace-context-only propagation boundary（Round 227，2026-08-31）

应用进程只允许 W3C `traceparent` / `tracestate` 跨进程传播。`AddAgentObservability` 在任何 provider 创建前显式安装 `TraceContextPropagator`，不提取也不注入 `baggage`。Baggage 是调用方可控的任意 name/value 容器，不得用于 tenant、Job、prompt、credential、authorization decision 或任何业务权威；需要观测的稳定字段必须由受审代码以低基数、无敏感值的 span attribute 或 metric dimension 明确添加。

`OpenTelemetry:ServiceName`、`OpenTelemetry:ServiceNamespace` 与进程唯一 `service.instance.id` 是 resource identity 的唯一配置源。生产和测试启动验证会拒绝 `OTEL_RESOURCE_ATTRIBUTES`、`OTEL_SERVICE_NAME` 与 `OTEL_PROPAGATORS`，并只在错误中列出变量名、不回显值；这防止环境注入未审查 resource attributes、替换服务身份或重新启用 baggage。`OTEL_EXPORTER_OTLP_*` 的既有 fail-closed 集继续生效，不能为了兼容平台默认值而降级为 warning。

部署 adapter 还必须检查 .NET auto-instrumentation、service mesh、sidecar 和代理层没有另行注入 `baggage`。本地合同测试证明应用默认 propagator 只产生 `traceparent` / `tracestate`，不能证明真实网络链路、Collector/backend 或第三方代理没有重写 headers。上线前必须用非秘密、唯一 canary 对入站与出站链路做 packet/header capture，证明 trace correlation 保留且 canary baggage 不越过进程边界；现场验收完成前结论保持 **repository/local contract passed; live production acceptance pending**。


## Runtime profiler / startup-hook injection boundary（Round 228，2026-08-31）

生产环境不得通过 application configuration、ConfigMap data、workload `env`、admission mutation、平台扩展或节点代理注入未审查的 .NET runtime instrumentation。精确禁止集合包括 `DOTNET_ADDITIONAL_DEPS`、`DOTNET_SHARED_STORE`、`DOTNET_STARTUP_HOOKS`、`CORECLR_ENABLE_PROFILING`、`CORECLR_PROFILER`、`CORECLR_PROFILER_PATH`、`CORECLR_PROFILER_PATH_32`、`CORECLR_PROFILER_PATH_64`、`COR_ENABLE_PROFILING`、`COR_PROFILER`、`COR_PROFILER_PATH`、`COR_PROFILER_PATH_32`、`COR_PROFILER_PATH_64`、`OTEL_CONFIG_FILE`、`OTEL_EXPERIMENTAL_FILE_BASED_CONFIGURATION_ENABLED`、`OTEL_LOGS_EXPORTER`、`OTEL_METRICS_EXPORTER` 与 `OTEL_TRACES_EXPORTER`；任何以 `OTEL_DOTNET_AUTO_` 或 `OTEL_DOTNET_EXPERIMENTAL_` 开头的未来扩展也必须 fail closed。错误证据只能记录变量名，禁止记录变量值、库路径、credential 或 token。

`coding-agent-config`、`coding-agent-api-config` 与 `coding-agent-worker-config` 是 API/Worker `envFrom` 的预防边界，三个对象必须各自且唯一地声明 `immutable: true`。repository validator 和目标集群 acceptance 必须同时验证 immutability、完整 `data` digest、危险精确变量、危险前缀及 workload 显式 `env`；不得用“应用启动会拒绝”替代部署前阻断。对当前固定对象名的配置升级不得执行 data 原地 patch：先由受保护发布路径渲染、签名并核验 replacement 内容，再在受控窗口创建新的 ConfigMap 对象身份，滚动重建全部引用 Pod，并重新收集 admission、实际对象 UID/resourceVersion、data digest、Pod spec 与 rollout completion evidence。旧 Pod 未重建前仍使用创建时展开的环境，不能把 ConfigMap replacement 当成即时撤销。

应用内 validator 只提供 defense in depth。CLR profiler、startup hook 或 additional dependency 可能在 `Main` 和依赖注入启动验证之前加载；检测到变量后终止进程不能撤销已执行代码，也不能证明进程、节点或 credential 未受影响。任何该类拒绝都按潜在 pre-main code execution 事件处理：停止扩量、隔离受影响 Pod/节点、轮换可能暴露的凭据、保存不含秘密值的注入来源证据，并检查 mutating admission webhook、托管平台 extension、OpenTelemetry operator、service mesh、sidecar/initContainer、DaemonSet 与节点启动配置。

现场验收必须对 exact release digest 做负向注入测试，证明 repository gate、server-side admission/策略和 target acceptance 在 Pod 创建前拒绝所有精确变量及两个前缀；还要证明签名/digest 验证后的三个 ConfigMap 为 immutable，运行 Pod 没有隐藏注入，且应用拒绝日志不泄漏值。官方语义参考固定为 OpenTelemetry .NET instrumentation 的 `docs/config.md`、`docs/manual.md` 与 OpenTelemetry .NET SDK README；这些参考不替代本仓库的禁止集合和部署 authority。真实 GitHub/Azure/Kubernetes/OIDC/Sigstore/GHCR/Collector 证据未齐前，结论保持 **repository/local contract passed; live production acceptance pending**。

### Listener connection admission alert adapter

Before production rollout, implement an environment-specific adapter for `deploy/observability/listener-connection-admission-policy.json`. Pin the backend/adapter version; record exact OTLP name and label translation; preserve cumulative-counter increase/rate semantics; install every capacity rejection, utilization, operator security-reason and active-gauge stale-series rule; self-monitor the alert engine; and route notifications independently from the application OTLP path. Attach live evidence for public sustained saturation, single management/operator capacity rejection, each of the three operator security reasons, all-plane active-series silence, and alert-engine/notification-route failure. Backend-specific rules do not belong in the Kubernetes base until their API/CRD, tenancy, authentication and name mapping have been reviewed.

The adapter must install `operator-security-connection-limit-critical`, `operator-security-server-name-critical`, and `operator-security-client-certificate-critical` as 120-second cumulative-increase alerts with exact fixed reason filters. The security counter is event-sparse: sparse counter absence is not telemetry silence and must not have its own stale-series alert. Correlate missing data with the always-observed active gauge, retain `not-healthy` handling, and never manufacture zero samples. Do not approve the environment from repository tests or metric presence. These metrics cannot prove connection release, routing health, attack attribution, client identity, authorization or recovery. Until the real backend, Collector, Kubernetes, load balancer, clients and notification route pass the declared faults, status remains **repository/local contract passed; live production acceptance pending**.


### Round 239：API failure-domain availability contract（2026-09-01）

`deploy/kubernetes/api-failure-domain-availability-policy.json` v2 冻结 API autoscaling ownership、rollout、failure-domain placement 与 PDB 的共同边界。唯一的 `autoscaling/v2` `coding-agent-api` HPA 管理 2–8 个副本，Deployment 必须省略 `spec.replicas`；至少两个 ready API Pod 必须覆盖至少两个 eligible zone 和两个 eligible node，zone/hostname spread 都是 `maxSkew=1`、`minDomains=2`、`DoNotSchedule`。第二个故障域缺失时，`Pending` 是预期 fail-closed 结果，禁止改回 `ScheduleAnyway`、删除 `minDomains`、恢复固定 `spec.replicas` 或临时降低 selector 以让部署“变绿”。

上线前必须在真实目标记录 cluster UID/Kubernetes version、node UID 与 zone label、Deployment generation/revision/image digest、Pod UID/node/zone/readiness transition、EndpointSlice `ready/serving/terminating`、Ingress/LB backend removal、PDB status 和请求错误/延迟时间线。演练至少覆盖 rolling update 无零 ready endpoint 窗口、单 Pod 终止、单 node 丢失、单 zone 丢失、voluntary node drain、第二故障域不可用时替代 Pod 保持 Pending。PDB 只约束 voluntary eviction；静态调度合同也不证明 SQL/CNI/Ingress/LB 或每副本容量。未绑定上述现场身份与证据前仍是 **repository/local contract passed; live production acceptance pending**。

### Round 240：Namespace resource governance contract（2026-09-01）

Apply `namespace-resource-governance.yaml` directly after `namespace.yaml`. Its single `ResourceQuota` limits aggregate requests/limits, storage and namespaced object counts; `services.nodeports: "0"` and `services.loadbalancers: "0"` preserve the reviewed explicit ClusterIP-only service path. The budget includes the API HPA floor of two replicas plus one rolling-surge Pod, one Worker, one SQL migration Pod, two simultaneous 200Gi workspace PVCs, and bounded operational capacity; the HPA ceiling still requires target-cluster quota and load validation before scale-out acceptance. The single `LimitRange` enforces per-container, per-Pod, and PVC min/max boundaries.

Before rollout, query all existing and platform-injected ResourceQuota/LimitRange objects and compare the API-server observed `status.hard/status.used` with the canonical policy. Do not silently merge overlapping defaults or scopes. Exercise a real three-Pod API surge concurrently with Worker and migration admission, a two-generation Secret rotation, workspace claim replacement, and explicit denied NodePort/LoadBalancer requests. Every reviewed container must retain explicit requests/limits despite LimitRange defaulting. If capacity is insufficient, restore cluster capacity or submit a reviewed policy change; never delete or temporarily raise quota. Render/schema/policy checks do not prove cluster capacity or admission. **repository/local contract passed; live production acceptance pending**.

### Round 241：Namespace quota saturation and drift alert contract（2026-09-01）

Before treating namespace governance as operable, deploy an environment adapter for `deploy/observability/namespace-resource-governance-alert-policy.json`. Pin the kube-state-metrics image digest and rendered configuration, prove ResourceQuota collection is enabled, and map the stable `kube_resourcequota{namespace,resourcequota,resource,type}` series for `coding-agent-system/coding-agent-namespace-budget`. Reduce duplicate scrape replicas with max semantics before joining `used` and `hard`; preserve the exact resource label and Kubernetes quantity normalization.

Install warning at 80% for 15 minutes, critical at 90% for 5 minutes, full/exceeded critical checks, canonical-hard drift, exact protected-state checks for zero-hard exposure keys and the single quota/limit objects, plus a 180-second hard/used missing telemetry critical condition. Self-monitor the alert engine and an independent notification route. Exercise every bound synthetic fault and attach cluster/namespace identity, kube-state-metrics digest/config, exact rule/query definitions and notification timelines. `status.used` does not prove node/storage/SQL capacity or an API-server rejection. Alerts must never mutate quota. **repository/local contract passed; live production acceptance pending**

### Round 242：Namespace governance live acceptance evidence contract（2026-09-01）

Production promotion now has a concrete validator for the live Namespace governance evidence handoff. The protected external runner must publish `namespace-resource-governance-live-evidence.json` plus an exact SHA-256 sidecar, while the verifier receives independently approved external expectations for the API-server and Kubernetes object identities, source commit, and change digest. Self-asserted target identity is rejected.

The evidence covers canonical ResourceQuota/LimitRange observations, immutable spec identity across the exercise, admitted surge/worker/migration/PVC/Secret scenarios, denied NodePort/LoadBalancer and quota-exhaustion requests, conflict detection, and eleven synthetic alert paths including silence, duplicate scrape series, and alert-engine/notification failure. Receipts are digest-only and low sensitivity; raw kubeconfig, token, Secret, audit ID, user identity, body, exception, or message fields are forbidden. CI proves the repository contract, not the live API-server or alert backend. **repository/local contract passed; live production acceptance pending**

### Round 243：Egress proxy live acceptance evidence contract（2026-09-01）

Production promotion must validate the explicit model CONNECT proxy with `egress-proxy-live-evidence.json`, its exact LF SHA-256 sidecar, and external expectations that are not derived from the artifact. The expected API-server digest; kube-system, Worker Namespace, proxy Namespace, Service, Deployment and PDB UIDs; source commit/change digest; provider allowlist digest; workload identity policy digest; and proxy configuration/capacity policy digest come from the approved release record. The base continues to omit proxy objects and therefore remains fail closed until the platform overlay supplies them.

The live exercise proves CNI enforcement and absence of direct fallback, not merely NetworkPolicy syntax. It records low-sensitivity digests for a pinned two-replica/multi-zone proxy, ready endpoints, PDB, restricted security context, platform mTLS workload identity and rotation, CONNECT allow/deny and SSRF boundaries, provider TLS hostname validation without interception, bounded outage/saturation/reload/identity failures, recovery revalidation, backend self-monitoring and independent synthetic-alert notifications. The harness may kill a selected Pod but must not patch, scale or reconfigure canonical Service/Deployment/PDB objects. **repository/local contract passed; live production acceptance pending**

### 2.244 API failure-domain live acceptance evidence contract（Round 244，2026-09-01，星期二）

Production overlay/release operator MUST collect `api-failure-domain-live-evidence.json` in one protected run and invoke `tools/ci/validate_api_failure_domain_live_acceptance.py` with `--evidence-dir` plus every externally pinned expectation. The evidence directory MUST contain only that JSON file and `api-failure-domain-live-evidence.json.sha256`; the sidecar is exactly `<lowercase-sha256><two spaces>api-failure-domain-live-evidence.json<LF>`. Symlinks, unstable reads, duplicate JSON properties, BOMs, stale evidence, extra files, repository fixtures, raw node names, credentials, request data, messages, and unbounded values fail closed.

Bind the API-server digest, kube-system/namespace/Deployment/public-Service/operator-Service/PDB UIDs, source commit, change digest, rendered manifest-bundle digest, and traffic-entrypoint policy digest from the protected deployment control plane. Capture the exact source/live-policy hashes, Kubernetes version, Deployment generation/revision, and non-zero OCI image digest. Observe two ready pods across two node UIDs and two zone digests, both Service EndpointSlices, and PDB status before fault injection.

Execute all eight canonical scenarios with public and operator probes at no more than two-second intervals. Rolling update, pod/node/zone loss and endpoint removal must preserve at least one ready endpoint with no zero-ready gap and no failed probe; the load-balancer/Ingress removal latency is bounded to 120 seconds. A voluntary drain must prove PDB denial of an unsafe eviction. Removing second-domain eligibility must leave the replacement Pending and must never co-locate it. Restore every injected condition and retain timeline/cleanup receipts. Validate six alert faults against a pinned rule set, self-monitored backend, and independent notification route without mutating the canonical Deployment, Services, or PDB.

Kubernetes topology spread controls scheduler placement, PDB covers voluntary disruption only, EndpointSlice conditions expose endpoint readiness/serving/terminating state, and node shutdown remains an involuntary-failure concern. These semantics follow the official Kubernetes topology-spread, disruption, EndpointSlice, and graceful-node-shutdown documentation referenced by the policy. A passing repository validator does not prove provider capacity, real traffic continuity, CNI/Ingress/LB convergence, SQL survivability, or notification delivery. **repository/local contract passed; live production acceptance pending**

### 2.245 SQL HA/DR live acceptance

Run `python3 tools/ci/validate_sql_ha_dr_live_acceptance.py .` in every repository and release gate. A live acceptance runner must pass `--evidence-dir` and all expected target/provider/endpoint/database/source/change/schema/principal/HA/backup/PITR/encryption/image bindings; missing expectations fail closed. The evidence directory contains only `sql-ha-dr-live-evidence.json` and `sql-ha-dr-live-evidence.json.sha256`, with strict JSON, duplicate-key rejection, stable bounded reads, exact-byte SHA-256, LF-only sidecar, and low-sensitivity digest/GUID data.

Accept either a SQL Server availability group or a provider-managed zone-redundant service only after observing one fenced writable primary, two healthy replicas in two failure domains, FULL recovery, PAGE_VERIFY CHECKSUM, validated encrypted transport, encrypted backups, bounded RTO/RPO, connection-pool recovery, no automatic replay of an unknown commit outcome, preserved lease/project-lock/ledger invariants, failback/resynchronization, checksum backup, actual isolated restore/PITR, clean `DBCC CHECKDB`, and encryption recovery. `RESTORE VERIFYONLY` is required but insufficient. Keep **repository/local contract passed; live production acceptance pending** until independent live evidence is approved.

### 2.246 Production SQL client connection policy

Before the Production API or Worker builds its root service provider,
`SqlServerConnectionStringProductionPolicy` parses and validates the effective SQL connection
material without opening a connection and without exposing provider exception text. Required role
identities are `CodingAgent.Api`, `CodingAgent.Worker`, and the API-only
`CodingAgent.CommandApprovalOperator`.

The exact deployment profile is shown in `deploy/kubernetes/secret.example.yaml`. It requires
encrypted certificate-validated transport, a 5–30 second connect timeout, disabled SqlClient idle
reconnect (`Connect Retry Count=0`), HA-listener parallel probing (`MultiSubnetFailover=True`),
`ApplicationIntent=ReadWrite`, bounded pooling (`Min Pool Size=0`, `Max Pool Size=1..200`, connection
lifetime 60–1800 seconds), MARS disabled, ambient transaction enlistment disabled, and security-info
persistence disabled. All fields must be explicit; relying on driver defaults is rejected so a package
upgrade cannot silently alter the production contract. Attach-file, SQL Express user-instance, and
legacy database-mirroring failover-partner modes are forbidden.

This policy does not replace live HA/DR acceptance. Before rollout, prove listener failover for fresh
and pooled connections, stale-pool eviction, bounded application recovery, session-lock loss,
transaction rollback, ambiguous-commit manual reconciliation, and backup/restore on the exact target
service. Keep the deployment frozen if any evidence is absent. Status remains
**repository/local contract passed; live production acceptance pending**.

## SQL deadlock runtime observability contract (Round 247, 2026-09-01)

Deploy both API and Worker with the reviewed backend-neutral policy in `deploy/observability/sql-deadlock-retry-alert-policy.json`. The backend must map the exact `coding_agent.sql.deadlock.retries`, `coding_agent.sql.deadlock.retry_delay`, and `coding_agent.sql.deadlock.exhaustions` OTLP instruments from `CodingAgent` meter `1.0.0`, preserve 60-second cumulative export, retain only fixed `component` and bounded integer `attempt`, page critically on any exhaustion, and treat telemetry silence after 180 seconds as `not-healthy`.

The runtime retries only SQL Server deadlock victim 1205 around a caller-owned database-only unit that creates and disposes a fresh connection/transaction per invocation. It does not authorize retry of connection failures, command timeout, cancellation, or an unknown commit outcome. Telemetry is failure-isolated: an in-process listener/exporter failure cannot interrupt the retry or replace the authoritative terminal deadlock exception. No metric is a commit, rollback, lock-release, durable-settlement, or safe-replay receipt; an unknown commit outcome requires authoritative reconciliation and must never be automatically replayed. Live signoff still requires target SQL contention/failover exercises plus verified backend alert and notification receipts. **repository/local contract passed; live production acceptance pending**.

### Mixed-error retry admission (Round 551, 2026-09-09)

The default deadlock detector requires the **first** `SqlError` to be `1205`, as
before, and now checks the entire error collection. Only further `1205` errors or
`3621` (statement terminated) companions are admitted. A later timeout, connection
failure, constraint error, or any other number stops automatic retry and preserves
the exact original `SqlException`. A `1205` later in the collection does not grant
retry authority; neither does `3621` alone, a wrapped exception, or message text.
The same classifier also applies inside the already-authorized immediate
`CommandApprovalExpiryUnavailableException` and
`RetainedGitReferenceStoreUnavailableException` adapters. Each adapter still
requires its own exact domain wrapper with an immediate `SqlException`; no nested,
aggregate, raw SQL, other-domain or message-based exception gains new authority.
The existing database-only fresh-connection/transaction boundary, delay, attempt
limit, cancellation, total operation deadlines, physical cleanup custody and
telemetry contracts remain unchanged. Rejected bundles do not emit deadlock-retry
or deadlock-exhaustion metrics. Retention registration/CAS rules are unchanged.

This is a deliberately conservative restriction, not a general transient-failure
classifier or proof of rollback. Mixed server diagnostics that previously retried
may now require operator inspection and authoritative outcome reconciliation. Do
not respond by adding SQL error numbers to the allowlist without a new safety
review. Managed SqlClient error-collection tests are synthetic and do not prove a
particular bundle occurs on the target server; live SQL fault/commit-outcome
acceptance remains pending. Microsoft documents that `SqlException.Number` wraps
the first error and that `3621` only reports statement termination. EF Core's
broader transient detector was reviewed as a contrast, not imported as this
Agent's replay authority.

## Authoritative reaper outcome telemetry acceptance

Deploy the backend adapter for `deploy/observability/reaper-outcome-alert-policy.json` only after reviewing exact OTLP name translation, cumulative temporality, the fixed outcome sets, the command-approval SQL error allowlist `51220..51227`, 180-second stale-series behavior, alert-engine self-monitoring, and an independent notification route. The application isolates synchronous listener failures, so observability cannot terminate a reaper batch or replace the authoritative durable result. No environment may add approval, retention, job, repository, branch, tenant, SQL text, exception message, or free-form labels.

Before signoff, inject command-approval integrity/sweep failures, commit-retention manual-recovery/integrity/sweep failures, telemetry silence, and a hostile in-process listener in a non-production target. Retain backend queries, notifications, durable-ledger reconciliation, and proof that later candidates continue. Metrics are not SQL/Git receipts. Until those live receipts and the wider GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance set exist, **repository/local contract passed; live production acceptance pending**.

### Durable lease-loss telemetry boundary (Round 253, 2026-09-01)

Deploy `deploy/observability/durable-lease-loss-alert-policy.json` for both API and Worker roles. Preserve the exact attribute-free `coding_agent.leases.lost` cumulative counter, 60-second OTLP export interval, 180-second silence boundary, and correlation to `coding_agent.job_cache.terminal_evictions{reason=lease-rejected}`. Backend adapters must not introduce job, identity, worker, lease, fencing, status, exception, message, or free-form dimensions. Production acceptance must inject a real stale-lease/different-generation scenario and prove cancellation, exact lease clearing, cache convergence, durable authority, heartbeat freshness, and independent warning/critical notification delivery. Local hostile-listener tests are not a substitute. **repository/local contract passed; live production acceptance pending**

### Job-run terminal telemetry and capacity settlement (Round 254)

Deploy the backend adapter for `deploy/observability/job-run-completion-alert-policy.json` with exact cumulative OTLP identities, units, the reviewed `status` allowlist, and silence as `not-healthy`. Worker admission release precedes Activity and metric observers; both private instruments are published through an independent non-throwing boundary. Do not add job/tenant/principal/worker/lease/fencing/exception/message labels or use telemetry as a durable terminal/admission receipt. Live canary listener injection, backend mapping, notification delivery, and capacity recovery evidence are still required. **repository/local contract passed; live production acceptance pending**.

### Queue-wait telemetry and pre-execution admission safety (Round 255)

Deploy the backend adapter for `deploy/observability/queue-wait-alert-policy.json` with the exact cumulative OTLP identity, histogram semantics, millisecond unit, boolean `lease` values, and silence as `not-healthy`. Worker code publishes through a private finite/non-negative non-throwing boundary before execution-state settlement; do not expose the instrument or restore direct manager publication. Do not add job/tenant/principal/worker/lease-owner/fencing/exception/message labels or treat the metric as an admission or durable-claim receipt. Live canary hostile-listener injection, real queue saturation, Kubernetes replica/drain behavior, SQL lease contention, backend mapping, notification delivery, and capacity reacquisition evidence are still required. **repository/local contract passed; live production acceptance pending**.

### Job-submission telemetry and committed-create authority (Round 256)

Deploy `deploy/observability/job-submission-alert-policy.json` with exact cumulative identities, `{job}` and `{submission}` units, sole `storage=durable|local`, an attribute-free local-admission divergence series, and silence as `not-healthy`. Keep both runtime counters private and retain the validated non-throwing wrappers. `coding_agent.jobs.created` must remain after authoritative commit/cache publication and, for local execution, after queue signaling; observer callbacks must never enter rollback cleanup. Treat any local-admission-unavailable increase as critical, but reconcile store/idempotency/cache/queue/admission state before action. Do not add dynamic labels or interpret metrics as receipts, replay authority, slot-release authority, or repair commands. Live hostile-listener canary, Kubernetes saturation/drain, SQL arbitration, backend mapping, notification delivery, and cross-system acceptance are still required. **repository/local contract passed; live production acceptance pending**.

### Round 257 run-recovery observability gate

Before promotion, run `python3 tools/ci/validate_run_recovery_observability_policy.py .` and keep `deploy/observability/run-recovery-alert-policy.json` unchanged unless the runtime, tests, runbook, and backend mapping are reviewed together. The Worker pipeline must export the three exact cumulative counters over OTLP gRPC mTLS every 60 seconds and treat 180 seconds of silence as `not-healthy`. Verify in staging that recovery snapshot persistence precedes recovery telemetry, terminal reconciliation commits before its metric, hostile observer failures do not alter typed exceptions or fencing takeover, and notification routes fire for snapshot failures, ManualRecovery, and sustained recovery churn. This repository gate is **repository/local contract passed; live production acceptance pending**.

## Pull-request dependency admission and aggregate required check (2026-09-02, Round 272)

Production deployment requires the real GitHub repository to require only `Repository production gate`. Do not separately require `Reject vulnerable dependency additions`: that job is deliberately PR-only and is skipped for merge-group commits. The aggregate Gate requires repository validation and Dependency Review success on pull requests, while `push`, `merge_group`, and `workflow_dispatch` require repository validation success plus an exact skipped Dependency Review result. Unknown events/results, failure, cancellation, or skipped repository validation remain blocking.

The Dependency Review contract fixes exact read-only permission, bounded hosted runner, immutable action, vulnerability checking from `low` severity across every supported scope, and the exact technical SPDX allowlist `Apache-2.0, MIT`. A separate empty-permission consumer job consumes the producer's declared `invalid-license-changes` job output only through an environment binding and fails on absent/malformed/oversized/schema-drifted output or any `unlicensed`, `unresolved`, or `forbidden` item. Advisory/comment mode, exception sources, checkout, execution of PR files, error suppression, and `if: always()` are forbidden.

Live acceptance must capture a successful clean PR; vulnerable, disallowed-license, and missing/`NOASSERTION`-license canaries where both Dependency Review and the aggregate fail; a merge-group run where Dependency Review is skipped but the aggregate succeeds; and a cancelled/failed repository validation where the aggregate fails. Retain exact ruleset, check-suite/App identity, workflow commit, synthetic commit/ref, run URLs, output evidence, non-cancellation/requeue evidence, and bypass review. The technical allowlist is not a legal conclusion: organization/legal approval, existing-inventory review, attribution/notice duties, and exception governance remain external acceptance. Repository validators do not prove these controls. **repository/local contract passed; live production acceptance pending**.

## Repository-wide GitHub required-check name isolation (Round 262)

Promotion now requires `python3 tools/ci/validate_github_merge_queue_contract.py .` to report exactly `workflowFiles=6` and `jobNames=23`. Every workflow authority must be a regular non-symlink canonical UTF-8/LF file, every job display name must be a static unambiguous literal (or the job ID when omitted), and only `.github/workflows/production-ci.yml:repository-production-gate` may resolve to `Repository production gate`. Dynamic expressions, YAML aliases/anchors/block scalars, duplicate job-level names, quoted or Unicode-escaped collisions, and a secondary `.yaml` owner are blocking.

This closes a repository-local ambiguity but does not prove the live check-run producer, GitHub App identity, ruleset selection, merge queue, or protected-branch enforcement. Retain live clean/negative PR and merge-group evidence before promotion; keep NuGet direct/transitive audit and the Replay tuple unchanged. **repository/local contract passed; live production acceptance pending**.

## GitHub Actions workflow-tool bootstrap custody (Round 263)

Before accepting a release workflow, verify that actionlint and zizmor are downloaded only from their versioned GitHub release URLs, curl restricts the initial request and redirects to HTTPS, SHA-256 verification precedes extraction, and extraction is delegated to the SHA-256-locked `extract_verified_tool_archive.py`. The extractor must receive the exact platform-specific binary member name and must reject traversal/absolute/non-portable paths, duplicate/case-colliding members, links and special files, encrypted ZIP entries, hardlinked archives, pre-existing destinations, corrupt streams, and entry/member/total expansion overflow. Direct `tar --extract`, `unzip`, mutable tool aliases, or post-extraction-only checks are not acceptable substitutes.

Deployment approval still requires live evidence for the GitHub runner image, outbound proxy/DNS/TLS path, release-host access, protected environment, OIDC/Sigstore, GHCR, and negative-canary behavior. The repository contract and pinned archive replay are necessary but not sufficient. NuGet direct/transitive audit and Replay tuple remain mandatory and unchanged. **repository/local contract passed; live production acceptance pending**.

## ShellCheck bootstrap archive custody (Round 264)

Promotion requires `lint_shell_scripts.sh` to download only the pinned ShellCheck 0.11.0 platform archive over HTTPS-only redirects, verify its reviewed SHA-256, verify the shared extractor source digest, and extract into a new dedicated directory through `extract_verified_tool_archive.py`. Linux must use `tar-xz` with exact member `shellcheck-v0.11.0/shellcheck`; Windows must use ZIP with exact member `shellcheck.exe`. Direct `tar --extract`, `unzip`, mutable release aliases, and unchecked local binaries are prohibited.

The repository validator, mutation tests, extractor XZ adversarial tests, and independent C# mirror preserve this boundary. Production approval still needs evidence for the real GitHub runner, outbound proxy/DNS/TLS path, release-host custody, protected environments, OIDC/Sigstore, and GHCR. NuGet direct/transitive audit and Replay tuple remain mandatory and unchanged. **repository/local contract passed; live production acceptance pending**.
## Trivy installer and no-checkout artifact custody gate (Round 265)

Before promotion, run `python3 tools/ci/validate_trivy_install_contract.py .` and retain its output with ShellCheck, actionlint, zizmor, artifact upload/download validators, release validators, the focused C# `TrivyInstallation_UsesHashPinnedSafeExtractionAcrossAllProductionConsumers` test, the full Python/.NET Gates, NuGet direct/transitive audit, and Replay preflight. The accepted repository inventory is exactly three direct installer consumers plus two no-checkout artifact consumers. Trivy remains pinned to 0.72.0 with reviewed archive digest, exact 168,431,778-byte binary size, binary digest, and extractor digest. The extractor default remains 128 MiB; only the exact expected member may use the separately bounded 256 MiB reviewed-size path.

Do not grant checkout to release `sign` or Azure verifier `compare_scan`. Their producer must upload only the installer/extractor pair with immutable run/attempt naming and one-day retention, export the action-returned artifact ID/digest, and their consumer must download by ID into `${RUNNER_TEMP}` with merge disabled and digest mismatch fatal. Exact filename-set, SHA-256, regular/non-symlink/single-link, and 131,072-byte tooling-member checks must complete before Bash executes the installer. Promotion must fail if any raw Trivy extraction, archive URL/checksum duplication in workflows, global install, mutable action, relaxed permission, or artifact name selection returns.

Live signoff still requires a real GitHub-hosted run proving download redirects, runner custody, artifact digest/retention/access behavior, no-checkout permissions, Trivy execution against immutable pushed digests, protected environments, OIDC/Sigstore, GHCR, Azure, Kubernetes, and SQL evidence. NuGet direct/transitive audit and Replay tuple remain unchanged. **repository/local contract passed; live production acceptance pending**.

### 2.267 HPA-aware API failure-domain live acceptance convergence

For new protected-environment evidence, invoke `tools/ci/validate_api_failure_domain_live_acceptance.py` with the existing external expectations plus `--expected-hpa-uid`. Evidence schema v2 requires a current HPA observation (`uid`, generation/observedGeneration, 2-8 bounds, equal current/desired replicas, and the three condition summaries) and a current Deployment observation whose scale, total, updated, ready, and available replicas all equal the HPA baseline with zero unavailable replicas. Deployment UID, generation, revision, and digest must agree with the externally bound run.

Do not scale the evidence fixture back to exactly two Pods. Collect exactly the converged HPA desired count, from two through eight. The Pod set must use unique UIDs and name digests and cover at least two distinct node UIDs and zone digests; multiple Pods may share either of the two eligible domains. Each public/operator Service must report ready and serving EndpointSlice counts equal to the baseline and zero terminating endpoints. Current PDB status must bind its generation and satisfy `minAvailable=1`, `currentHealthy=expectedPods=baseline`, `desiredHealthy=1`, and `disruptionsAllowed=baseline-1`.

Every scenario starts and ends at the same baseline. The steady placement scenario's observed minimum equals that baseline; each disruption scenario must remain at or above one ready endpoint, with the existing zero-gap, zero-failed-request, pending-without-colocation, eviction-block, removal-latency, cleanup, alert, and custody requirements unchanged. A converged HPA snapshot is not production load or metrics-pipeline proof. **repository/local contract passed; live production acceptance pending**

### 2.268 Protected HPA elasticity acceptance

Run the protected elasticity acceptance only from an independently controlled external runner against the exact deployed revision. Record a non-zero digest-pinned load-generator image, its receipt digest, and a digest identifying the live Kubernetes Metrics API path. Capture baseline, scale-up, and recovered observations with the bound HPA UID/generation. At each phase require HPA current equals desired, Deployment spec equals ready, both public and operator ready endpoint counts equal the replica count, and PDB expected Pods equals current healthy Pods. Missing or older-than-60-second metric samples fail closed.

Start between two and six replicas. Drive average CPU above the 65% target and prove at least one additional replica, no more than seven, within 600 seconds with `AbleToScale=True`, `ScalingActive=True`, and `ScalingLimited=False`. After load removal, do not accept scale-down before the 600-second stabilization floor; require return to the original baseline within 1,200 seconds and bound the complete exercise to 1,800 seconds. Require at least 100 successful public requests and 100 successful operator requests, zero failures, no zero-endpoint gap, and exact timeline/cleanup receipts. Repository-generated fixtures are validation tests only and have no live acceptance authority.

The Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. The exercise does not establish sustained capacity, a durable real metrics backend, provider or load-balancer behavior, SQL availability, or protected GitHub/Azure/Kubernetes/OIDC/Sigstore/GHCR custody. **repository/local contract passed; live production acceptance pending**

### 2.269 Protected HPA Metrics API outage acceptance

Run this as a distinct protected exercise after demonstrating a valid scale-up. Bind the same HPA UID/generation and Metrics API identity, remove load, then inject a controlled Metrics API outage. Do not accept a stale sample as an outage: the outage phase must report no CPU value, no sample age, one missing sample per scaled replica, `AbleToScale=True`, `ScalingActive=False` with `FailedGetResourceMetric`, and `ScalingLimited=False`. Observe that state for at least 660 and at most 900 seconds—longer than the configured 600-second downscale stabilization—and require HPA, Deployment, both Services, and PDB to remain converged at the scaled count. The protected summary must also report outage-wide minima for HPA current/desired, Deployment spec/ready, and public/operator ready endpoints; every minimum must equal the scale-up count so a transient decline cannot be hidden by the final phase snapshot.

Keep public and operator probes running throughout, with at least 100 successes per surface, zero failures, and no endpoint gap. Require the critical `api-hpa-metrics-unavailable` alert and independent notification receipt. After restoring metrics, require a complete sample no older than 60 seconds within 300 seconds while replicas remain at the scaled count, then start a new 600-second stabilization interval before returning to the original baseline. The complete exercise is bounded to 1,800 seconds and requires exact injection, observation, recovery, timeline, and cleanup receipt digests.

Repository validation cannot substitute for a real metrics adapter, controller, alert backend, provider, traffic path, or protected custody. Preserve the Replay tuple and all existing fail-closed rules. **repository/local contract passed; live production acceptance pending**
### 2.270 API-server-observed HPA spec binding

Production acceptance must not infer the live HPA configuration from `horizontal-pod-autoscaler.yaml` or `manifestBundleSha256`. In the same protected run as the HPA UID and generation capture, read `autoscaling/v2` `coding-agent-api` from the target API server and project only the contract fields: `scaleTargetRef`, `minReplicas`, `maxReplicas`, the CPU utilization metric target, and the complete `scaleUp`/`scaleDown` behavior including stabilization windows, `selectPolicy`, and ordered policies.

Serialize the projected object with sorted keys and compact separators as UTF-8, calculate SHA-256, retain a protected API-read receipt digest, and supply the digest independently through `--expected-server-observed-hpa-spec-sha256`. Evidence must include the field-level projection as well as its digest; a digest-only assertion is insufficient. The projected object, digest, HPA UID, HPA generation, and observation timestamp must describe one server observation, and the steady-state HPA status must match that generation and timestamp. Abort acceptance on any admission mutation or runtime drift, even when repository and manifest-bundle digests are valid.

This repository validates the contract but has not performed the target-cluster protected run: repository/local contract passed; live production acceptance pending.

### 2.271 Topology-spread eligible-domain and rollout-revision isolation

The production API Deployment must preserve the following exact fields on both hard `topologySpreadConstraints` entries:

- `nodeAffinityPolicy: Honor`, so the `kubernetes.io/os: linux` node selector and any future reviewed node affinity participate in eligible-domain calculation;
- `nodeTaintsPolicy: Honor`, so a node carrying an untolerated taint cannot inflate the scheduler's view of usable zone or node capacity;
- `matchLabelKeys: [pod-template-hash]`, so topology skew is computed per Deployment revision during a rolling update.

Do not replace either `Honor` value with `Ignore`, remove `pod-template-hash`, use a mutable application label as the revision key, or weaken `DoNotSchedule`. The repository validator checks the policy object, exact YAML fragments, and exact occurrence counts so a duplicate permissive constraint cannot hide beside the approved pair. This policy follows the Kubernetes topology-spread contract documented at `https://kubernetes.io/docs/concepts/scheduling-eviction/topology-spread-constraints/`.

Before live acceptance, read the admitted Deployment from the target API server and verify the effective spread constraints, node selector/affinity, Pod tolerations, node taints, node UIDs, and zone labels. Exercise a rolling update plus an untolerated-taint capacity loss and prove that a missing second eligible domain leaves replacement capacity Pending rather than counting an unusable node or co-locating replicas. Repository validation alone remains **repository/local contract passed; live production acceptance pending**.

## Round 273 release prerequisite: unambiguous Dependency Review JSON

The release validator now transitively binds a Dependency Review guard that uses duplicate-member-aware JSON decoding. Promotion must stop if a repeated `unlicensed`, `unresolved`, or `forbidden` name can be accepted, even when the last repeated value is an empty array. The failure path is generic and must not disclose untrusted payload content.

Before production promotion, execute protected GitHub canaries for duplicate members, missing/unknown licenses, disallowed licenses, and vulnerable additions, and confirm that the aggregate required check blocks merge. Repository validation alone cannot prove those live controls. **repository/local contract passed; live production acceptance pending**

## Round 274 release prerequisite: Dependency Review trust-domain isolation

Promotion must reject any workflow that runs the third-party Dependency Review action and the license parser in the same job. The consumer must need a successful producer, expose no permissions or actions, use absolute `/usr/bin/bash` and `/usr/bin/python3`, clear `BASH_ENV`/`ENV`, and invoke Python with `-I -S`. The aggregate must require consumer success on pull requests and exact skip on non-PR events. Live GitHub output transport, hosted-runner isolation, ruleset identity, and negative canaries remain mandatory external evidence. **repository/local contract passed; live production acceptance pending**

## Round 275 release prerequisite: canonical Dependabot configuration

Production promotion now transitively validates `.github/dependabot.yml`. It must be the exact reviewed strict-UTF-8/LF regular file containing only the NuGet, GitHub Actions, and Docker weekly update streams with their fixed Asia/Shanghai schedules, limits, and labels. Duplicate/unknown keys or ecosystems, parser-ambiguous YAML, mutable expressions, and unreviewed registry/selection/grouping/target/vendor/insecure-execution options fail closed. A semantically similar alternate YAML rendering is intentionally not accepted because it expands parser-differential and review surface.

Dependabot-generated pull requests are proposals, not authority to change immutable action pins, workflow job hashes, vulnerability admission, or release policy. A protected live GitHub run must still prove scheduling, labels, update credentials, permission boundaries, branch/ruleset enforcement, and negative canaries. NuGet direct/transitive audit and the Replay tuple remain unchanged. **repository/local contract passed; live production acceptance pending**
## Round 276 release prerequisite: Dependabot automatic rebase is explicitly disabled

Release validation now requires `rebase-strategy: disabled` in each canonical NuGet, GitHub Actions, and Docker update entry. Omission, `auto`, duplication, ecosystem asymmetry, key reordering, or noncanonical bytes fail closed. This removes dependence on GitHub's default automatic-rebase behavior and reduces the chance that a dependency pull-request head changes after review without an explicit action.

Do not treat this repository contract as immutable-head enforcement. Pull requests created before the policy change can remain subject to GitHub's documented 30-day rebasing behavior, while explicit Dependabot commands, authorized branch writes, and other service-side actions may still rewrite or recreate the proposal. Promotion therefore still requires live protected-repository evidence for exact head-SHA binding, stale-approval dismissal, ruleset bypass restrictions, comment-command authorization, and a changed-head negative canary. NuGet direct/transitive vulnerability audit and the Replay tuple remain unchanged. **repository/local contract passed; live production acceptance pending**
### 2.277 Dependabot release-age cooldown authority (Round 277, 2026-09-02)

The production dependency policy requires `cooldown.default-days: 7` for every configured NuGet, GitHub Actions, and Docker version-update entry. The fail-closed validator accepts only that nested key/value and exact canonical bytes; missing, zero, three-day default, scalar, duplicate, semver-specific override, unknown key, asymmetric ecosystem, order, or text drift is rejected. The release bridge, GitHub Actions lint path, mutations, and C# SHA-256 mirror must agree on the 911-byte identity `dc5c89312d3002a293b9646d769ffceb950e34f0169cf3dd87e508b61c6092a7`.

GitHub documents cooldown as a release-age filter for version updates and states that security updates are unaffected. Live acceptance must prove the target repository parses all three ecosystems, routine versions younger than seven days are excluded, an older controlled fixture is proposed on the expected weekly cycle, a controlled vulnerable dependency still produces an immediate security update, and no ruleset/bypass or manual check silently changes reviewed authority. Capture configuration commit, Dependabot run/log identity, upstream publication time, proposal time, package/version/digest, event type, PR head, and cleanup receipt using bounded low-sensitivity evidence. **repository/local contract passed; live production acceptance pending**

## Dependabot label-routing deployment boundary (2026-09-02, Round 278)

All three reviewed package ecosystems now carry the exact lowercase `security-review` label in addition to `dependencies` and their ecosystem classifier. GitHub's [Dependabot labels contract](https://docs.github.com/en/code-security/reference/supply-chain-security/dependabot-options-reference#labels--) applies configured labels to all pull requests for that package manager, substitutes them for defaults, and ignores names not already defined in the repository. Deployment therefore requires pre-provisioning and API verification of the live label before Dependabot is admitted.

Promotion evidence must include positive NuGet, GitHub Actions, and Docker canaries and a negative missing/renamed-label drill. The release must fail if any canary omits `security-review`, if an unreviewed label set appears, or if reviewers infer authorization from a label alone. Repository ruleset, stale-approval dismissal, merge queue, actor restrictions, and exact head-SHA review remain separate authorities. **repository/local contract passed; live production acceptance pending**

## Repository-wide warnings-as-errors deployment prerequisite (2026-09-02, Round 279)

Production deployment now requires repository-level compiler and MSBuild warning authority, not only workflow-local `-warnaserror` flags. `Directory.Build.props` fixes both `TreatWarningsAsErrors` and `MSBuildTreatWarningsAsErrors` to unconditional `true`; the restore-boundary validator rejects missing, false, duplicate, conditional, project-level override, and warning-demotion properties across first-party MSBuild files. The existing NuGet `NU1900`-`NU1905` warning-as-error and direct/transitive vulnerability admission remain mandatory.

This closes local and container publish paths that could otherwise compile without the workflow switch. It does not prove the real BuildKit stages, GitHub-hosted runner, or deployed image execute the reviewed source and properties; immutable image, attestation, OIDC/Sigstore, GHCR, Azure, Kubernetes, SQL, and negative-canary evidence remain required.  The warning authority validator additionally uses case-insensitive XML local-name matching and rejects command-line property/switch downgrades on all statically discovered restore-capable `dotnet` commands. **repository/local contract passed; live production acceptance pending**

## Repository-wide NuGet locked-restore authority (2026-09-02, Round 280)

`Directory.Build.props` now unconditionally fixes both `RestorePackagesWithLockFile=true` and `RestoreLockedMode=true`. Explicit CI, release, and Docker restores retain `--locked-mode` as defense in depth, while IDE restores, implicit restores, and plain `dotnet restore` invocations now fail instead of silently re-resolving a dependency graph that disagrees with a committed `packages.lock.json`. A .NET SDK 10.0.302 negative canary created a consistent lock file, changed a direct package version, omitted `--locked-mode`, and confirmed that the repository authority rejected the drift with `NU1004`.

The fail-closed restore-boundary validator requires each lock authority once, with canonical casing, an unconditional `PropertyGroup`, an unconditional property node, and value `true`. It rejects any redeclaration in first-party `.csproj`, `.props`, or `.targets` files under `src/`, `tests/`, or `tools/`. It also rejects `/p:`, `-p:`, and `--property:` overrides of either property in every scanned `dotnet restore/build/test/publish/pack/run/format/msbuild` command, including same-value overrides, so invocation sites cannot become competing authorities. Dependency updates must continue to submit reviewed project changes and all affected committed lock files together; force evaluation is not a production release path. This repository contract does not prove live GitHub runner behavior, NuGet availability, malicious-source resistance, signer-certificate rotation, or published-image execution. The Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## NuGet direct dependency release boundary (2026-09-02, Round 281)

Release admission now fails before restore when a first-party direct package declaration and its committed lock graph disagree. The repository validator requires 32 current PackageReference items to be literal and unconditional, forbids competing package-version authorities, and compares the case-exact direct set plus `type`, `requested`, and `resolved` fields in every lock framework. This closes the path where a reviewed project file and a stale or manually edited lock file can each appear plausible in isolation. Locked restore and the direct/transitive vulnerability audit remain mandatory and are not replaced by this structural check.

Central Package Management is not enabled. A disposable SDK 10.0.302 canary produced NU1004 under locked restore because the migration changes lock classification; adopting it would violate current lock-byte continuity without an explicit graph re-baseline. Deployment artifacts therefore continue to consume the existing reviewed project-plus-lock authority. Replay tuple: `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## Repository text semantic-integrity release boundary (2026-09-02, Round 282)

Release admission now treats production documentation and first-party source bytes as security-relevant inputs. The canonical text Gate fails closed on hidden TABs, non-newline ASCII controls, the known unresolved replay-template sentinel, BOM, NUL, CR, invalid UTF-8, oversized candidates, links/junctions, and read-time identity changes. It executes before SDK installation and restore in the quality Gate and is transitively required by release validation, so malformed documentation cannot be normalized after dependency or publication work begins.

The release operator must retain negative-canary output and verify the exact Replay tuple in all five production documents. Passing this repository contract does not establish protected GitHub review, immutable pushed-image execution, Sigstore/OIDC issuance, Kubernetes admission/runtime, Azure identity, or SQL failover acceptance. Replay tuple: `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## Submission admission operation Job Pod failure policy（2026-09-02，Round 285）

手工运行的 `deploy/kubernetes/operations/submission-admission-control-job.yaml` 会通过带 `EXPECTED_VERSION` 的 CAS procedure 修改 durable submission admission 状态，因此不能把 operator 输入错误、基础设施 disruption 与 SQL/认证/网络错误混成同一种重试语义。Job 保持 `backoffLimit: 0`、`activeDeadlineSeconds: 300`、`ttlSecondsAfterFinished: 86400`、`restartPolicy: Never`，并增加按顺序求值的精确 `podFailurePolicy`：`sqlcmd` 容器三处静态输入校验只允许 `exit 64`，该退出码由首条 `FailJob` 立即终止整个 Job；后置 `Ignore` 仅匹配 `DisruptionTarget`，避免 eviction、preemption 或 graceful node shutdown 消耗唯一失败预算。任何其他 SQL、认证、网络或未知退出仍不会自动重试。

`podReplacementPolicy: Failed` 禁止旧 Pod 尚处于 terminating 时提前并发启动 replacement。若 disruption 后是否提交成功不确定，replacement 仍必须使用原 `EXPECTED_VERSION`；已成功提交会造成版本漂移并由 CAS procedure fail closed，不得通过改版本、放宽退出码、改成 `Count`/`FailIndex` 或启用 `OnFailure` 来“修复”一次不确定操作。运行手工 Job 前仍必须复制受审的一次性 manifest、填入当前正版本与不可逆审计哈希，并在真实目标集群验证 Job controller、SQL 身份、NetworkPolicy 和 durable admission event。

本地合同只证明 manifest、strict Kubernetes schema、mutation tests 与 C# mirror；未完成真实目标集群 disruption/CAS 现场验收前，结论保持 `productionAccepted=false`。Replay tuple 保持 `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。**repository/local contract passed; live production acceptance pending**

## Cleanup rollback preflight Job Pod failure policy（2026-09-02，Round 286）

只读 `deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml` 在回滚旧 Worker 前检查 workspace custody。它保留 `backoffLimit: 0`：exit `3` 的已知 blocker、exit `4` 的不完整/不稳定扫描以及其他未知失败都必须阻断并由 operator 从头调查，不能自动重试。唯一被永久分类的进程退出是命令已有的 usage error exit `2`，第一条 `FailJob` 规则必须精确绑定 `preflight` 容器和 `[2]`，不得扩大到 blocker 或 incomplete 结果。

第二条规则仅对 `DisruptionTarget=True` 使用 `Ignore`，使 eviction、抢占或 graceful node shutdown 不消耗零重试预算；`podReplacementPolicy: Failed` 要求旧 Pod 完整失败后才启动 replacement，避免同一 ReadWriteOncePod PVC 在 terminating Pod 与 replacement 间出现重叠 custody。replacement 仍执行完整双遍稳定快照；任何 exit `3/4` 都继续失败，不能因 disruption policy 变成授权。

`activeDeadlineSeconds: 900`、`ttlSecondsAfterFinished: 86400`、`restartPolicy: Never`、规则顺序、容器名、operator、退出码和 replacement policy 均由 dedicated validator、aggregate Kubernetes validator、两组 mutation tests 与 C# mirror 固定。真实目标集群仍需演练 node drain/eviction、RWO-Pod detach/reattach、旧 Pod 完整终止、replacement 双遍扫描与 evidence custody。Replay tuple 保持 `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**

## Bounded inbound HTTP header envelope (2026-09-03, Round 288)

Production fixes `AgentHttpTransport:MaxRequestLineSize=8192`, `MaxRequestHeadersTotalSize=16384`, `MaxRequestHeaderCount=64`, and `Http2MaxRequestHeaderFieldSize=16384`. The values are applied to Kestrel before listeners bind and are identical for public, management, and operator planes; connection limits remain plane-specific. The canonical shared ConfigMap is the only Kubernetes authority, and role/workload overrides are forbidden.

Before promotion, verify the ingress/gateway request-line, aggregate-header, field-count, and HTTP/2 decoded-header limits are equal or stricter. Exercise a normal authenticated request plus negative 414/431 canaries at the external load balancer and directly at the Pod management boundary. Preserve generic errors and never log rejected header content. Passing repository socket/configuration tests does not prove the live proxy chain or production traffic envelope.

Replay tuple: `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**

## HTTP/2 decoder memory envelope（2026-09-03，Round 291）

Production fixes `AgentHttpTransport__Http2HeaderTableSize=0` and `AgentHttpTransport__Http2MaxFrameSize=16384`. The first advertises that request peers must not create HPACK dynamic-table state; the second retains the protocol-minimum frame payload ceiling. Both values are applied before Kestrel binds listeners and are identical for public, management and operator planes. Missing, reordered, overridden or drifted Kubernetes values are release blockers.

Before promotion, prove the external HTTP/2 chain does not rewrite these limits into a looser downstream envelope. Capture direct-Pod and full-edge SETTINGS separately, exercise a bounded 16385-byte negative frame canary in a protected non-production target, and retain immutable workload/edge identities. A proxy-generated rejection is not Pod proof. Do not run malformed-frame probes against shared production traffic without an approved safety window.

Repository configuration, mutation and h2c wire tests do not prove live TLS/ALPN behavior, proxy HPACK state, rapid-reset resilience, or attack capacity. The Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**

## Kestrel application-pipe buffer envelope (2026-09-03, Round 292)

Production fixes `AgentHttpTransport__MaxRequestBufferBytes=131072` and `AgentHttpTransport__MaxResponseBufferBytes=65536` in the shared ConfigMap. Role and workload ConfigMaps must not override either value. Startup validation rejects unsupported values, a request buffer below `MaxRequestLineSize` or `MaxRequestHeadersTotalSize`, and any Production drift. The response value of 65536 makes the reviewed backpressure threshold explicit instead of inheriting a framework default.

Before promotion, inspect the effective Kestrel options and separately document kernel, ingress, gateway, service-mesh, load-balancer, client, and downstream response buffer policies. Repository tests do not establish those live layers or capacity under hostile traffic. The frozen Replay contract remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**

## Kestrel minimum response data-rate release boundary (2026-09-03, Round 293)

发布前 shared `coding-agent-config` 必须精确提供 `AgentHttpTransport__MinResponseDataRateBytesPerSecond: "1024"` 和 `AgentHttpTransport__MinResponseDataRateGracePeriodSeconds: "10"`；API/Worker role ConfigMap 以及 API、Worker、migration、submission、cleanup workload 均不得以 `env`/`envFrom` shadow。应用启动时 typed range validation 拒绝非有限或越界 rate/grace，Production exact-contract validation 拒绝任何 reviewed value 漂移，随后才把值映射到 Kestrel。

部署验收必须覆盖：客户端停止读取普通 HTTP/1.1 response；HTTP/2 stream/connection flow-control stall；认证 SSE 的事件、heartbeat、断连、cursor 恢复和 permit 释放；Ingress/LB timeout 与 Kestrel timeout 的交互。应用配置只证明 pending Kestrel write 的 fail-closed 边界，不证明 kernel、edge、service mesh、客户端或端到端带宽。未完成真实目标集群与网络路径验收前保持 `productionAccepted=false`；`repository/local contract passed; live production acceptance pending`。

## Kestrel socket transport resource envelope (2026-09-03, Round 295)

Production fixes the socket transport below Kestrel's HTTP protocol pipes: `AgentHttpTransport__SocketBacklog=128`, `SocketMaxReadBufferBytes=131072`, `SocketMaxWriteBufferBytes=65536`, `SocketWaitForDataBeforeAllocatingBuffer=true`, `SocketNoDelay=true`, and `SocketUnsafePreferInlineScheduling=false`. Supported numeric ranges are backlog `1..4096` and each socket pipe threshold `4096..1048576`; the read threshold must also cover `MaxRequestHeadersTotalSize`. Startup range validation and the exact Production contract run before serving traffic.

The shared ConfigMap is the only Kubernetes authority. Repository validation requires the complete ordered thirty-setting `AgentHttpTransport__*` tuple and rejects missing, reordered, additional, drifted, role-shadowed, or workload-shadowed values. Target-cluster acceptance repeats the semantic check after binding the reviewed ConfigMap digest, so recomputing a digest for a modified ConfigMap does not authorize changed transport semantics.

`SocketTransportOptions.Backlog` bounds the pending connection queue exposed to the sockets transport; it is not the already-admitted active connection budget. Socket `MaxReadBufferSize`/`MaxWriteBufferSize` are transport-pipe backpressure thresholds and are distinct from `KestrelServerLimits.MaxRequestBufferSize`/`MaxResponseBufferSize`. Lazy allocation stays enabled so idle accepted sockets do not eagerly allocate read buffers, and unsafe inline continuation scheduling stays disabled. References: `https://github.com/dotnet/aspnetcore/blob/v10.0.10/src/Servers/Kestrel/Transport.Sockets/src/SocketTransportOptions.cs`, `https://github.com/dotnet/aspnetcore/blob/v10.0.10/src/Servers/Kestrel/Transport.Sockets/src/WebHostBuilderSocketExtensions.cs`, and `https://learn.microsoft.com/dotnet/api/microsoft.aspnetcore.server.kestrel.transport.sockets.sockettransportoptions`.

Repository configuration and option tests do not prove the effective kernel listen/SYN queues, Ingress/LB queueing, CNI/service-mesh behavior, SYN-flood resistance, or hostile-traffic capacity. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**

## Round 296：Kestrel server-wide 安全选项发布门禁（2026-09-03）

发布 bundle 必须同时包含且只包含以下 shared ConfigMap authority：

```yaml
AgentHttpTransport__AllowResponseHeaderCompression: "false"
AgentHttpTransport__AllowSynchronousIo: "false"
AgentHttpTransport__AllowHostHeaderOverride: "false"
AgentHttpTransport__AllowAlternateSchemes: "false"
```

Production appsettings、typed options、Kestrel composition root、repository validator、C# manifest mirror 与 target acceptance 必须保持一致。缺失、重排、漂移、role ConfigMap 重定义或 API/Worker workload env shadow 都是 release blocker。部署前读取实际 `KestrelServerOptions`，确认 `AllowResponseHeaderCompression`、`AllowSynchronousIO`、`AllowHostHeaderOverride`、`AllowAlternateSchemes` 全为 `false`；随后在受控环境执行 HTTP/2/HTTP/3 response-header、absolute-form Host mismatch、非 HTTP(S) scheme 和依赖同步 I/O 的负向 wire tests。

应用关闭 response-header compression 不约束 edge 产品，也不关闭独立配置的 response-body compression。必须逐 hop 验证 Ingress/gateway/service mesh/CDN/LB 的压缩、authority rewrite、forwarded-header 和 scheme policy，并记录产品版本与不可变配置 digest。未完成目标 Kubernetes、真实边缘路径和攻击/容量验收前，不得把 repository 结果描述为 production accepted。Replay tuple 不变；`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**。

## HTTP/1 line-termination release Gate (2026-09-03)

Release artifacts must carry the runtime host option `Microsoft.AspNetCore.Server.Kestrel.DisableHttp1LineFeedTerminators=true`; the entry point also applies and verifies the switch before `WebApplication.CreateBuilder(args)`. The repository Gate must fail if either side disappears or changes. A real Kestrel loopback test must retain the control case (CRLF succeeds) and malformed cases (bare-LF request line and header do not produce a successful endpoint response and the peer terminates the connection).

Production rollout acceptance additionally requires direct-Pod and every-edge-hop wire probes under immutable image/config identity. Validate parser agreement across ingress, gateway, WAF, service mesh, load balancer, and any enterprise proxy; do not infer agreement from one layer's `400`. Raw production request material is forbidden in evidence. The Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 298 deployment contract: no ambient forwarded-header activation (2026-09-03)

Deployment configuration must not set `ASPNETCORE_FORWARDEDHEADERS_ENABLED`, `DOTNET_FORWARDEDHEADERS_ENABLED`, or `ForwardedHeaders_Enabled=true`. ASP.NET Core's compatibility setup would otherwise enable forwarded-for/proto processing and clear the default trusted-proxy restrictions. The process rejects raw environment aliases before builder creation and rejects the effective `ForwardedHeaders_Enabled` configuration immediately afterward; Kubernetes validation forbids every alias in shared/role ConfigMaps and reviewed workloads. `KestrelServerOptions.DisableStringReuse=true` is hard-coded rather than exposed as a deployment override.

If a target environment requires forwarded headers, add an explicit reviewed application policy with bounded `KnownProxies`/`KnownNetworks`, `ForwardLimit`, header symmetry and exact header names, then perform real ingress/gateway/LB spoofing and multi-hop acceptance. Repository-local validation is not that live acceptance. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 299 deployment contract: explicit immutable AllowedHosts (2026-09-03)

Every Production role must receive a non-empty semicolon-delimited `AllowedHosts` allowlist before startup. The framework top-level wildcards `*`, `0.0.0.0`, and `[::]` are forbidden anywhere in the list; delimiter-only values are also forbidden. `F:\kakou\deploy\kubernetes\configmap.yaml` remains the reviewed shared source, and role ConfigMaps or workload environment blocks must not shadow it.

Startup trims the entries and applies a read-only final `HostFilteringOptions` snapshot immediately before `builder.Build()`. Configuration reload may trigger options reconstruction, but cannot replace that effective snapshot. Deployment acceptance must still prove the intended public/internal hosts through the real ingress, gateway, TLS/SNI and DNS path, including negative requests with unapproved Host values. Reference: Microsoft [Host filtering](https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/host-filtering?view=aspnetcore-10.0). Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 300 deployment gate: complete HostFiltering fail-closed options (2026-09-03)

A Production deployment is invalid unless the process exposes the reviewed immutable `AllowedHosts` list and simultaneously fixes `HostFilteringOptions.AllowEmptyHosts=false` and `HostFilteringOptions.IncludeFailureMessage=false`. The final startup `PostConfigure` registration is intentionally placed immediately before `builder.Build()` so configuration reloads cannot re-enable empty Host acceptance or the framework diagnostic response. Development defaults are not changed by this policy.

Pre-rollout acceptance must send missing/empty and unapproved Host/`:authority` traffic through the direct listener and through the actual ingress, gateway, mesh and load balancer paths. Every case must fail with `400` before application handling and without a Host Filtering diagnostic body; approved hosts must still route normally. Preserve sanitized evidence tied to exact image/configuration/workload digests. Local tests are not live infrastructure acceptance. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 301 deployment gate：operator SNI exact pin（2026-09-03）

所有连接专用 operator mTLS listener 的 ingress、gateway、service mesh 或运维客户端都必须在 upstream TLS ClientHello 中发送与 `AgentOperatorListener:ServerCertificateDnsName` 精确一致的 SNI；仅允许 DNS 大小写差异，不允许缺失、空值、通配、别名或后缀扩展。应用在读取 server certificate/client CA material 之前拒绝不合规 SNI，并使用固定 opaque authentication failure，避免错误连接取得 material lease或把输入写入诊断正文。

该 gate 不替代 `AllowedHosts`/Host Filtering。部署验收必须分别验证 TLS SNI 与 HTTP/1 Host、HTTP/2/3 `:authority`，也不得假设二者必须使用同一字符串。仓库与本地 Kestrel socket contract 已通过；真实 ingress/LB 的 upstream SNI、DNS/证书轮换、握手失败监控和 deployed digest 证据仍待完成。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**。

## Round 302 deployment gate：operator rejection metrics（2026-09-03）

部署必须订阅 `CodingAgent.ListenerConnections` meter，并导出 `coding_agent.operator_listener.security_rejection`。唯一 measurement attribute 是 `reason`，允许集合为 `connection_limit`、`server_name`、`client_certificate`；任何 raw SNI、Host、client address、certificate identity、credential 或路径维度都属于 release blocker。collector/processor 不得重命名、删除或扩展该固定分类。

上线前分别制造受控的 operator admission 饱和、错误 SNI 和无效 client certificate 负向 canary，证明三类 counter 可区分、无敏感标签且告警可达；同时证明 observer/exporter 故障不会改变 fail-closed 行为。仓库测试和本地 Kestrel socket 证据不能替代真实 OTLP backend、Ingress/LB、PKI 和目标集群验收。Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 303 deployment gate：operator security-rejection alert contract（2026-09-03）

`listener-connection-admission-policy.json` now binds the third `CodingAgent.ListenerConnections` instrument and three reason-specific critical alerts. Every environment adapter must preserve the exact metric and `reason` values, evaluate cumulative increase/rate over 120 seconds, retain `onMissingTelemetry=not-healthy`, and attach separate notification timelines for controlled connection-limit, wrong/missing SNI and missing/untrusted client-certificate faults. The existing operator capacity-rejection alert remains independently required.

The security counter is sparse and therefore has no standalone stale-series rule; the always-observed active gauge is the only listener telemetry-silence authority. A reason alert is not attack, identity, authentication or authorization evidence and cannot trigger automatic blocking, revocation or connection admission. Real Collector/backend rule rendering, notification delivery, Ingress/LB, PKI and target-cluster faults remain live acceptance work. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 304 deployment gate: bounded notification delivery（2026-09-03）

Every target-environment adapter for `listener-connection-admission-policy.json` must implement stable incident grouping on `policy_id + alert_id + deployment_environment + cluster + namespace + workload`, plus cross-alert-engine-replica deduplication. Pod/instance/replica identity and SNI, IP, tenant, credential, certificate identity/fingerprint, connection ID, exception, message, and free-form values are forbidden from grouping. The three reason-specific security alerts must remain distinct incidents; the generic operator capacity alert cannot replace or inhibit them.

Bind the backend-equivalent timing to initial delay 30 seconds, group interval 300 seconds, repeat interval 14,400 seconds, and `sendResolvedRequired=true`; the first resolved notification must arrive within 300 seconds. The repeat interval must remain an integer multiple of the group interval. Storm controls may deduplicate one incident burst, but cannot suppress its first firing or first resolved delivery. Treat route/receiver failure and alert-engine self-monitoring failure as `not-healthy` through an independent route.

Production acceptance must provide protected, timestamped synthetic evidence for a same-reason burst, all three reasons concurrently, alert-engine replica failover, notification-route failover, resolved transition, and bounded repeat delivery. Preserve rendered rule/route digests, stable incident identities, receiver acknowledgements, owner/approver and cleanup evidence. Repository mutation tests do not prove a live alert backend, HA state store, route credentials, receiver, escalation chain, or target cluster. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

### Listener notification route security acceptance

Bind each production receiver to an approved scheme/host/port allowlist with TLS certificate validation. `insecureSkipVerifyForbidden=true`, ambient proxy inheritance and cross-origin redirects are forbidden, and authentication must use a secret file or external secret reference rather than inline credentials. Acceptance evidence must contain the rendered route digest and a secret version identifier without the secret value; redact Authorization, Cookie, webhook URL credentials, and request bodies.

The payload must match the closed allowlist in `listener-connection-admission-policy.json`. Configure the equivalent of `requestTimeoutSeconds=10`, bounded retry, stable incident identity, and `receiverMustTolerateDuplicateDeliveryAfterAmbiguousFailure=true`. Validate candidate configuration offline before reload; an invalid reload must retain the last-known-good route. Exercise certificate failure, redirect/proxy bypass attempts, receiver timeout with lost acknowledgement, secret rotation/revocation, and invalid reload. Repository validation does not prove the live receiver, egress policy, PKI, secret store, retry semantics, or last-known-good behavior. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

### Listener notification DNS and resolved-address security acceptance

Production notification acceptance requires more than an allowlisted URL. The backend adapter must prove `allResolvedAddressesMustBeApproved=true`, resolve before every new connection, validate the complete IPv4/IPv6 answer set, and reject a mixed set in full. The exact validated address must be dialed without a second resolver lookup, and the resulting **connected peer address** must match before any request bytes are emitted.

Acceptance evidence must cover trusted resolver identity/configuration, explicit IP/non-global-address review, loopback/link-local/cloud-metadata rejection, DNS rebinding, stale-answer and direct-IP rejection, checked connection reuse, redirect revalidation, and reviewed-hostname binding for TLS SNI, HTTP Host, and certificate validation. Resolver or egress validation uncertainty is `not-healthy`; there is no ambient-proxy or fallback route.

A Kubernetes NetworkPolicy file is repository evidence only. Live acceptance still requires CNI enforcement, resolver behavior, receiver endpoint, certificate, and synthetic fault evidence from the target environment. Until that evidence exists, `productionAccepted=false` and **repository/local contract passed; live production acceptance pending**.

### Listener notification message authenticity and replay acceptance

The production notification adapter or reviewed egress gateway must implement `messageAuthenticityPolicy.profile=rfc9421-hmac-sha256/v1`. Admission requires HTTP POST with `application/json`, RFC 9530 `Content-Digest` (`sha-256`), RFC 9421 HMAC-SHA-256, tag `coding-agent-notification/v1`, key ID, `created`, `expires`, a per-attempt nonce, and the exact covered components `@method + @authority + @path + @query + content-type + content-digest + x-coding-agent-delivery-id`. The signing key is externally referenced, is distinct from transport authentication material, and never appears in rendered evidence.

Target acceptance must prove `receiverMustVerifyDigestAndSignatureBeforeParsingOrProcessing=true`, constant-time comparison, no unsigned or multiple-signature ambiguity fallback, a maximum signature age of 300 seconds, maximum clock skew of 30 seconds, replay-cache retention of at least 360 seconds, and idempotency retention of at least 86,400 seconds. Each logical delivery has one opaque delivery ID. An ambiguous retry preserves that ID and signs the attempt again with a fresh nonce. `sameDeliveryIdSameDigestDisposition=acknowledge-without-reprocessing`; `sameDeliveryIdDifferentDigestDisposition=reject`.

Acceptance faults must cover body and covered-component tampering, wrong key/algorithm/tag, absent or ambiguous signatures, expired/future freshness parameters, captured nonce replay, same-ID/same-digest retry, same-ID/different-digest conflict, receiver restart, replica failover, signing-key rotation, and loss of the verifier clock, replay cache, or idempotency store. Any unverifiable state is `not-healthy`; repository policy and synthetic fixtures are not live receiver proof. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

### Listener notification signing-key lifecycle acceptance

The production adapter/gateway and receiver must implement the nested `signingKeyLifecyclePolicy`. Acceptance requires `versionedKeyIdRequired=true`, `keyIdMustBindExactSecretVersion=true`, a static key/algorithm allowlist, no key-ID-selected algorithm, and no request-driven remote key discovery. Unknown, retired, revoked, unversioned, URI-shaped, rollback, and algorithm-confusing key IDs are rejected before processing and without network lookup. Evidence may include key IDs and exact secret-version identifiers but never key values.

There is exactly one active signing key. Rotation is two phase: install the new verification key, then activate it for signing. New signatures use only the active key; the previous key is verification-only for exactly 360 seconds, with `maximumAcceptedVerificationKeys=2`, then is rejected. The overlap must cover maximum signature age plus both skew margins and must not exceed replay-cache retention. This key-set overlap does not relax the one-unambiguous-signature-per-message contract.

Acceptance must separately prove normal rotation and emergency revocation. Revocation bypasses overlap and rejects the key immediately. Secret-version rollback is forbidden. An invalid non-revocation reload retains last-known-good, while uncertain revocation state or failed revocation reload enforces `failedRevocationReloadMustStopSigningAndBecomeNotHealthy=true`. Capture propagation across signer, receiver, alert-engine replicas, route failover, and restart, plus recovery from an authenticated monotonic key/revocation snapshot.

Repository mutation and static tests are not secret-store or target-runtime evidence. Until real key rotation, revocation, propagation, outage, recovery, and redaction evidence is retained, `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
### Listener notification signing-key custody and runtime exposure acceptance (Round 309)

Production deployment must prove `signingKeyCustodyPolicy` against the real signer and external secret store. The signer uses a statically bound workload identity with exact-version, get-only access; list/watch/enumerate, unrelated-secret access, unversioned/latest fallback, plaintext environment variables, command-line secrets, ConfigMaps, repository/image embedding, and persistent local caches are forbidden. Signer, receiver, and transport-credential identities remain separate.

The key may exist only in signer process memory for `maximumInMemoryLeaseSeconds=300`. Deployment evidence must show discard on lease expiry, rotation, revocation, and shutdown; prevention of core/crash/diagnostic dump and plaintext swap/pagefile exposure; and absence from backups or exports outside the approved secret-store policy. Audit output is restricted to key ID, exact version, operation, result, and bounded reason code.

A store read failure is `retain-bounded-last-known-good-and-not-healthy` only while the cached version is unexpired and known non-revoked. Identity or authorization uncertainty uses `signerIdentityOrAuthorizationUncertainDisposition=stop-signing-and-not-healthy`. Repository checks cannot establish those live controls; **live production acceptance pending** and `productionAccepted=false`.

### Listener notification signing-key generation and strength acceptance (Round 310)

Before enabling notification signing, prove that every exact immutable secret version was independently generated inside the approved secret-store or cryptographic-module boundary by the reviewed cryptographically secure random generator. The decoded HMAC-SHA256 key must be exactly 32 bytes with at least 256 bits of generated entropy; operator passwords/passphrases, dictionary or public/low-entropy input, caller-supplied arbitrary text, prior-key derivation, local emergency generation, and silent key repair are forbidden.

Store only canonical padded RFC 4648 Base64. Acceptance must inject empty, short, non-canonical, alternate-alphabet, whitespace-bearing, malformed-padding, and wrong-decoded-length values and prove rejection before signing. Prove that key bytes are not reused across immutable versions, environments, tenants, purposes, or transport credentials. The non-reuse proof must use protected registry identity and secret-version provenance without exporting key bytes, ciphertext, hashes, fingerprints, check values, or derived authenticators.

Retain the exact metadata allowlist, owner and independent approver, generator class and policy identity, algorithm, decoded key bits, exact secret version, result/reason code, health transition, and cleanup. Missing or unverifiable entropy, provenance, strict decoding, independent generation, or non-reuse state must use `invalidWeakReusedOrUnverifiableKeyDisposition=reject-and-not-healthy`; it may not retain a weak candidate or fall back to the prior key. Repository policy and synthetic fixtures are not live generation or entropy evidence. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

### Listener notification signature-base canonicalization and intermediary acceptance

Production admission requires `signatureBaseCanonicalizationPolicy.profile=rfc9421-rfc9651-strict-signature-base/v1`. Capture evidence that the receiver rejects raw duplicate `Signature-Input`/`Signature` dictionary keys or parameters before normalization; accepts exactly one matching `coding-agent-notification` label; enforces inner-list and byte-sequence member types; consumes the entire Structured Field; rejects unknown parameters; and enforces the exact ordered component and signature-parameter lists.

The acceptance run must prove lowercase parameter-free component identifiers, single-instance covered fields, integer `created`/`expires`, string `nonce`/`keyid`/`alg`/`tag`, fixed HMAC-SHA-256 and tag values, final-line `@signature-params`, ASCII/LF/no-trailing-separator construction, and received-request component derivation. Signing before final route/header materialization or accepting forwarded/reconstructed-target fallback fails admission. Any covered-component rewrite must invalidate the original signature; a rewriting gateway may proceed only after verification and re-signing with a distinct key identity. `malformedAmbiguousDuplicateUnknownOrUnresolvedInputDisposition=reject-and-not-healthy`. Repository/local contract passed; live production acceptance pending.

## Listener notification Content-Digest and bounded-body acceptance

Production acceptance must prove `contentDigestVerificationPolicy`, including `profile=rfc9530-rfc9651-sha256-strict-content-digest/v1`, `maximumNotificationBodyBytes=65536`, one parameter-free `sha-256` byte sequence of exactly 32 decoded bytes, complete Structured Fields consumption, and raw duplicate rejection before normalization.

Prove single-header-only delivery, trailer rejection, `contentEncodingForbidden=true`, exact post-transfer-decoding/pre-content-decoding byte scope, and the same hard limit for Content-Length and chunked/unknown-length requests. Show that oversize input is rejected before unbounded allocation and that malformed, mismatched, unsupported, oversized, or unverifiable input is `reject-and-not-healthy` before acknowledgement, JSON parsing, or processing. Live production acceptance pending.

## Listener notification JSON/media-type/envelope acceptance

Production admission requires `notificationPayloadValidationPolicy.profile=rfc8259-rfc9110-strict-json-payload/v1`. The edge and receiver must expose exactly one raw parameter-free `Content-Type: application/json` field; the signed value must match it exactly. Duplicate/combined fields, parameters, fallback selection, normalization, and MIME sniffing are forbidden. Digest and signature validation precede UTF-8 decoding and JSON parsing.

The decoder accepts strict UTF-8 without BOM and exactly one RFC 8259 object. It rejects comments, trailing commas/data, duplicate member names recursively before materialization, unescaped controls, unpaired surrogates, non-finite/non-grammar numbers, and coercion. Enforce `maximumJsonNestingDepth=2`, `maximumJsonTokens=24`, `maximumMembersPerObject=11`, `maximumSingleStringUtf8Bytes=2048`, `maximumAggregateStringUtf8Bytes=4096`, and the same 65,536-byte limit used by Content-Digest processing.

`payloadPolicy.schemaProfile=coding-agent-notification-envelope-json/v1` is the only receiver schema. `directNativeAlertmanagerWebhookForbidden=true`: the native Alertmanager webhook is not accepted because its nested alerts, labels, and annotations are a different and broader trust boundary. The reviewed adapter/egress gateway must validate and normalize that input into exactly the required 11 fields, with fixed types/nullability/enums, RFC 3339 timestamps, per-field UTF-8 limits, HTTPS runbook URL, no unknown fields, and no sensitive/free-form data, before digest and signature generation.

Schema/resource validation must complete before acknowledgement, processing, replay-cache insertion, or idempotency state mutation. Any malformed, ambiguous, duplicate, schema-invalid, direct-native, over-limit, or unverifiable state is `reject-and-not-healthy`. Acceptance requires live adversarial fixtures through every ingress/proxy/gateway hop and proof of bounded memory, state non-mutation, health recovery, and failover behavior. Repository/local contract passed; live production acceptance pending.
## Restricted-workspace materialization alert deployment（Round 320）

Deploy `deploy/observability/restricted-workspace-materialization-alert-policy.json` only through a reviewed collector/backend adapter that preserves the exact cumulative metric identities, units, `mode` / `outcome` / `reason` tuples, and histogram boundaries. Rendered backend rules must separate completed latency/resource quantiles from rejected, failed, and cancelled attempts; missing telemetry must be joined with pipeline heartbeat, collector self-monitoring, rule-engine health, and an independent notification route rather than converted to zero.

Before signoff, exercise legacy and durable copies at exact and limit-plus-one tree-entry, file-count, per-file byte, and total-byte boundaries; inject enumeration, I/O, cancellation, hostile observer, and storage replacement/growth faults. Retain proof that failure telemetry cannot replace the original exception, suppress cleanup, change durable custody, or bypass `ManualRecovery`. Capture real percentile buckets, cardinality/overflow state, rule evaluations, notifications, recovery, and cleanup receipts without recording paths, file names, principals, messages, or exceptions. Repository policy validation is necessary but does not prove the deployed collector/backend or storage target. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Restricted-workspace materialization live acceptance evidence contract (Round 321)

After deploying the reviewed Collector, backend rules, and notification adapter, run the acceptance harness only from a protected external runner. The harness must emit a directory containing exactly `restricted-workspace-materialization-live-evidence.json` and `restricted-workspace-materialization-live-evidence.json.sha256`. Pass every external expectations value independently; do not derive the expected cluster/Namespace identity, commit/change digest, policy digests, Collector configuration digest, backend rule-group digest, or notification-route digest from the evidence being checked.

Example validation shape:

```bash
python3 tools/ci/validate_restricted_workspace_materialization_live_acceptance.py . \
  --evidence-dir "$EVIDENCE_DIR" \
  --expected-cluster-uid "$EXPECTED_CLUSTER_UID" \
  --expected-namespace-uid "$EXPECTED_NAMESPACE_UID" \
  --expected-source-commit "$EXPECTED_SOURCE_COMMIT" \
  --expected-change-id-sha256 "$EXPECTED_CHANGE_ID_SHA256" \
  --expected-alert-policy-sha256 "$EXPECTED_ALERT_POLICY_SHA256" \
  --expected-pipeline-health-policy-sha256 "$EXPECTED_PIPELINE_HEALTH_POLICY_SHA256" \
  --expected-collector-config-sha256 "$EXPECTED_COLLECTOR_CONFIG_SHA256" \
  --expected-backend-rule-group-sha256 "$EXPECTED_BACKEND_RULE_GROUP_SHA256" \
  --expected-notification-route-sha256 "$EXPECTED_NOTIFICATION_ROUTE_SHA256"
```

The synthetic scenarios must run against the real collector/backend path and notification route while leaving authoritative workspace custody, markers, durable checkpoints, cleanup, `ManualRecovery`, and Replay state unchanged. Retain the immutable artifact for at least 365 days with independent producer/approver identities. A local fixture or repository Gate is insufficient: repository/local contract passed; live production acceptance pending.

## Restricted-workspace materialization live-evidence attestation provenance (Round 322)

Live materialization evidence is no longer accepted from a JSON file plus a local SHA-256 sidecar alone. The repository contract in `deploy/observability/restricted-workspace-materialization-live-attestation-policy.json` pins GitHub CLI 2.97.0 and its Linux AMD64 binary digest, requires a local Sigstore bundle, and binds the evidence subject digest to the expected repository, signer workflow, signer/source commit, source ref, predicate type, GitHub OIDC issuer, GitHub-hosted runner, and verified timestamp. The protected signer is `.github/workflows/attest-restricted-workspace-materialization-live-evidence.yml`; its only OIDC/attestation-writing job is bound to the `production-restricted-workspace-materialization-live-evidence` environment and immutable action commits.

Repository mode validates only this fail-closed contract. Live mode must supply exactly the evidence JSON, its exact-byte SHA-256 sidecar, and `restricted-workspace-materialization-live-evidence.attestation-bundle.json`; it executes the root-owned mode-0755 `/usr/local/bin/gh` through a checked file descriptor and rejects missing bundles, verifier drift, self-hosted provenance, identity/ref/digest drift, ambiguous results, malformed output, missing verified timestamps, warnings, or timeouts. Workflow-controlled predicate fields are not treated as independent identity evidence. The attested GitHub artifact is staging only and must be copied to approved immutable external retention for at least 365 days.

`productionAccepted=false`; repository/local contract passed; live production acceptance pending.
## Release workflow shell template-injection boundary (2026-09-04)

Treat every GitHub Actions step output consumed by a privileged release shell as boundary data. The main image, CSI probe, and Azure Key Vault verifier release workflows must bind BuildKit container and Buildx builder outputs through the reviewed step-level `BUILDKIT_CONTAINER` and `BUILDX_BUILDER` environment variables, then pass only the quoted shell forms `"${BUILDKIT_CONTAINER}"` and `"${BUILDX_BUILDER}"` to the boundary verifier. The main Trivy gate similarly binds `APP_IMAGE`, `APP_DIGEST`, `SANDBOX_IMAGE`, and `SANDBOX_DIGEST` before constructing quoted exact-digest references. A `${{ steps.*.outputs.* }}` expansion inside any protected `run` block is release-blocking even when the current producer appears trusted. The three production validators enforce the exact producer/output tuple and quoted variable use, mutation tests prove removal, rebinding, direct interpolation, and quoting drift fail closed, and the full Zizmor `template-injection` audit must remain empty rather than ignored. This follows GitHub Secure Use guidance to route inline-script context values through an intermediate environment variable.

## GitHub transient artifact cleanup deployment gate（Round 326）

发布前必须运行 `python3 tools/ci/validate_github_artifact_cleanup_contract.py .`，并继续通过 `tools/ci/lint_github_actions.sh`。当前受审 inventory 精确为 `production-ci.yml` 的两个 cleanup job；全仓库 `actions: write` 和 artifact `DELETE` 也必须精确为两个。任何 job bytes、output 名、artifact prefix、权限、runner、timeout、shell、TLS、代理、redirect、metadata 字段、GET/DELETE 顺序或响应策略变化，都必须显式更新完整 job SHA-256、Python mutation tests 与 C# mirror，而不能只改 workflow。

现场部署应在独立 GitHub 测试仓库验证：正常删除返回 204；重复/竞争删除的 404 幂等行为；伪造 ID、digest、name、run、commit、repository ID、expired/size/URL 元数据不会发出 DELETE；网络超时、TLS trust override、代理与 redirect fail closed；组织审计日志能记录精确 artifact ID、workflow run 和 actor；`actions: write` 不可由未受保护分支、fork PR 或未审批 environment 获得。仓库合同不能证明真实 GitHub 服务端删除、retention、legal hold 或审计导出，状态保持 **repository/local contract passed; live production acceptance pending**。
## Round 327 deployment gate：mandatory CodeQL SAST（2026-09-04）

Before any production deployment, the exact source commit must have a successful `CodeQL security analysis` job in `.github/workflows/production-ci.yml`, and the protected `Repository production gate` must consume `needs.codeql-analysis.result == success`. The job is fixed to C#, manual build mode, `security-extended`, immutable action commits, least privilege, a fresh run/attempt/job-scoped NuGet cache, locked restore, and a no-restore Release build. Do not accept autobuild, mutable action tags, missing SARIF upload, broadened permissions, shared cache reuse, or skipped/cancelled results.

Repository validation is necessary but not sufficient for deployment approval. The release approver must retain the GitHub run URL and source SHA, verify the CodeQL job ran on the intended GitHub-hosted runner, confirm the SARIF result for that commit is visible in GitHub Security/code scanning, verify branch protection and merge queue require the exact static check name `Repository production gate`, and review unresolved alerts according to the organization severity policy. Also verify that fork/event token restrictions cannot cause an apparently green aggregate check while analysis or upload was skipped. Until GHAS/Code Security enablement, real query execution, SARIF persistence, required-check enforcement, alert triage, audit, and retention are independently accepted, the deployment status remains `productionAccepted=false` and `repository/local contract passed; live production acceptance pending`.

## 2026-09-04 Round 330: CodeQL Bash startup-environment hardening

The `codeql-analysis` job has repository-scoped `security-events: write`, so every repository-controlled `run:` step now inherits the exact custom shell `/usr/bin/bash --noprofile --norc -euo pipefail {0}`. Job-level `BASH_ENV` and `ENV` are fixed to empty strings, and the former step-level `shell: bash` override is forbidden. This prevents runner or workflow environment state from silently loading Bash/POSIX startup files and ensures strict error, unset-variable, and pipeline handling across text-hygiene checks, SDK identity validation, NuGet cache preparation, restore, and the instrumented build.

The exact-byte CodeQL validator, Python mutation suite, and C# workflow mirror reject removal or weakening of the hardened shell, non-empty startup-file variables, and step-level shell overrides. Primary references: `https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-syntax#jobsjob_iddefaultsrun` and `https://www.gnu.org/software/bash/manual/html_node/Bash-Startup-Files.html`. Repository checks cannot prove GitHub-hosted runner image behavior, organization-level variable injection, CodeQL service availability, SARIF upload/retention, branch protection, or alert triage. Replay tuple is unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Restricted-workspace live-evidence signer Bash startup boundary (Round 331)

The only job holding `id-token: write` and `attestations: write` in `.github/workflows/attest-restricted-workspace-materialization-live-evidence.yml` now sets the exact job default `/usr/bin/bash --noprofile --norc -euo pipefail {0}` and explicitly clears both `BASH_ENV` and `ENV`. Step-level shell overrides are forbidden. The attestation policy seals the resulting exact workflow digest, while the Python validator, reviewed-hash mutation tests, and .NET mirror reject missing, weakened, duplicated, or relocated startup controls.

This repository contract reduces non-interactive shell startup injection risk but does not establish live trust. Production signoff still requires the real protected environment, GitHub-hosted runner, OIDC certificate identity, artifact attestation bundle, subject digest, retention path, and independent approver evidence. Replay tuple is unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## 2026-09-04 Round 332: production artifact-attestation Bash startup hardening

`attest-event-archive-restore` and `attest-llm-token-reservation-recovery` are isolated write-capable provenance jobs. Every repository-controlled `run:` step in those jobs now inherits `/usr/bin/bash --noprofile --norc -euo pipefail {0}` from `defaults.run.shell`; job-level `BASH_ENV` and `ENV` are exact empty strings, and step-level shell overrides are forbidden. This closes the ambient Bash/POSIX startup-file injection path for artifact revalidation, predicate finalization, checksum-pinned GitHub CLI installation, and cryptographic attestation verification. The validator preserves the other verifier jobs' explicit `shell: bash` contract while applying the stronger inherited-shell contract only to the two reviewed production jobs.

Deployment acceptance still requires live protected-branch execution, OIDC token issuance, protected `production-artifact` environment policy, immutable artifact-ID custody, GitHub attestation publication and verification, and negative-canary evidence. Repository checks alone are not production acceptance. Replay tuple is unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 333 production validation artifact-producer Bash startup acceptance (2026-09-04)

The protected-branch production workflow must keep `test-build-scan` on `ubuntu-24.04` with `contents: read`, timeout 75 minutes, and the exact job-level shell `/usr/bin/bash --noprofile --norc -euo pipefail {0}`. `BASH_ENV` and `ENV` must each occur once with an empty value at job scope. No step in this job may declare `shell:` or override either startup variable. The job must run `validate_production_validation_job_shell_contract.py` and its mutation suite before build/test evidence is trusted or staged for later attestation.

For live acceptance, retain the GitHub run URL, source SHA, run attempt, runner image evidence, service-container digests, uploaded artifact IDs/digests, and downstream attestation bundles. Execute a negative canary that introduces a non-empty `BASH_ENV` or a step-level `shell: bash` in a non-production branch and prove the required static gate fails before artifact staging. Repository/local validation alone is not live acceptance. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 334 release workflow Bash startup acceptance (2026-09-04)

Production release deployment must retain the reviewed Bash boundary on `quality-gate`, `publish`, `pushed-sandbox-production-gate`, `sign`, and `promote`: `ubuntu-24.04`, the job-specific timeout, exactly one `/usr/bin/bash --noprofile --norc -euo pipefail {0}` job default, and exactly one empty `BASH_ENV` plus `ENV` at job scope. No reviewed release step may override `shell`, and no reviewed job may use `continue-on-error`. The static validator, mutation tests, GitHub Actions lint integration, release-gate integration, and C# mirror must pass before a candidate image is published or promoted.

Live acceptance additionally requires an immutable protected SemVer tag, successful GitHub-hosted execution of all five jobs, exact candidate and promoted GHCR digests, pushed-sandbox runtime evidence, OIDC/Sigstore certificate and transparency verification, provenance/SBOM attestations, artifact custody receipts, environment/approver evidence, and a negative canary proving startup-boundary drift blocks the release. Repository/local checks do not satisfy those external controls. Replay tuple is unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Durable LLM control-text integrity acceptance (2026-09-21)

The runtime must reject malformed UTF-16 in every durable LLM logical/control field before opening SQL or changing durable state. This includes logical identity, handler/contract/parser/validator/model, worker lease identity/version, dispatch model, failure/error, and manual-recovery reason fields. Valid `U+FFFD` and well-formed astral pairs remain accepted; a lone surrogate is always rejected. Do not add gateway, serializer, collation, or logging normalization that converts an invalid input into a replacement character, because that would collapse distinct ingress bytes into a different durable value.

On read, malformed non-null operation or dispatch control text is a durable integrity incident. Admission and reconstruction use the same `DurableLlmControlTextContract`; an integrity exception may identify only the opaque operation ID and exact field name plus the validation category, never the rejected value. The worker must remain fail closed, must not resend the model request, must not normalize or update the row, and must not reinterpret the fault as transient provider failure. Alert and quarantine by opaque operation/run identity only; do not emit prompts, payloads, raw/parsed responses, lease owner text, failure text, or malformed content. Recovery requires reviewed SQL evidence, backup/restore comparison, writer-version attribution, and an explicit operator decision under the existing manual-recovery controls.

Deployment acceptance must include: (1) high- and low-surrogate negative cases before SQL connection creation; (2) valid replacement-character and astral-pair controls; (3) real SQL tamper/corruption reads for operation failure/error/recovery and dispatch model/failure/error; (4) proof that no provider resend, token-accounting mutation, replay identity drift, or in-place repair occurs; and (5) alert/runbook evidence after restart and backup restore. The repository currently has 36 formal pre-connection negative theory cases plus a focused shared-contract regression covering 12 persisted malformed combinations, 4 legal Unicode controls, optional null/malformed handling, and 2 identity-canonicality cases. Focused source/test semantic compilation and isolated behavior execution pass, but formal project xUnit and real SQL tamper acceptance remain pending behind their respective local resource/live-environment gates. Replay tuple is unchanged. **repository/local contract passed; live production acceptance pending**.

## Action-journal stable-key and control-text acceptance (2026-09-21)

Before opening SQL, the action-journal repository must reject malformed UTF-16 in lease owner/version fields, run compatibility versions, node/action keys and control fields, optional input references, and every persisted transition identity/reference/failure/error/summary field. Optional `NULL` remains valid, but any non-null string must be a well-formed scalar sequence within its existing length bound. Valid `U+FFFD` and well-formed astral pairs remain accepted. The runtime must not normalize, repair, log, or hash malformed input into a replacement value.

`NodeKeyHash` and `ActionKeyHash` must be computed with strict UTF-8 encoder fallback disabled. Production acceptance requires the same failure before SQL connection creation, proof that legal Unicode reaches the SQL boundary unchanged, real SQL insert/replay/collision checks under the deployed collation, restart and backup/restore evidence, and confirmation that fencing, first-write-wins, and Replay identity do not drift. The repository currently contains 42 malformed high/low-surrogate theory rows over 21 fields plus two legal-scalar controls; a zero-disk current-source behavior probe passes. Formal project xUnit and live SQL acceptance remain pending behind the recorded resource/environment gates. Replay tuple is unchanged. **repository/local contract passed; live production acceptance pending**.

## Action-journal persisted-row corruption acceptance (2026-09-21)

The deployed runtime must treat malformed or noncanonical text already present in action-journal SQL rows as a durable integrity incident. Run-attempt, node, prepared-action, transition-state, verified-output, and event reconstruction must reapply the current required/optional length, UTF-16 scalar, and lowercase SHA-256 contracts before any replay comparison, compatibility decision, retry classification, output verification, or event consumption. No gateway, serializer, collation, restore process, or compatibility shim may repair a lone surrogate or normalize a bad hash into an accepted value.

On failure, the runtime may identify only the opaque durable entity and field name and must retain the validation category as the inner cause. It must not disclose the rejected text, update the row, downgrade the incident to a transient failure, or dispatch/resend the associated physical action. Operators must quarantine the affected run or operation, attribute the writer/restore path, compare backup evidence, and use the existing reviewed recovery controls rather than editing the value in place.

Repository evidence currently includes direct regression source, a zero-disk compile-and-behavior probe of the exact production validation members, five focused in-memory invocations of the exact regression methods against cached xUnit `2.9.3`, semantic compilation of the exact transition-state reader record, and an AST proof that affected SQL reader ordinal traces did not change. Production acceptance still requires controlled live SQL corruption cases for every reader family, negative proof of provider/command redispatch and row mutation, alert redaction evidence, restart behavior, backup/restore comparison, and operator runbook execution. Formal project xUnit and the fresh dependency audit remain pending behind the recorded storage Gate. Replay tuple is unchanged. **repository/local contract passed; live production acceptance pending**.

## Action-journal persisted enum and finalization corruption acceptance (2026-09-21)

The deployed runtime must reject every undefined SQL `tinyint` reconstructed as `RunAttemptStatus`, `NodeExecutionStatus`, `ActionOperationStatus`, or `ActionReplayClass`. This applies equally to ordinary SELECT readers and values returned from `INSERT`/`UPDATE OUTPUT`; a successful write statement does not make its returned state trusted. Event `FromStatus` may remain SQL `NULL`, but every non-null enum must be defined. Unknown values must raise `ActionJournalIntegrityException` before compatibility, transition, replay, convergence, output, or event logic proceeds.

Run-finalization convergence must also revalidate persisted `FailureClass` and `ErrorCode` using their existing optional 64- and 128-character scalar contracts. Integrity telemetry and operator output may include only the opaque run/node/operation/event identity and field name, never the rejected byte or text. The runtime must not coerce an unknown state, edit the row, fall through a switch, resend a provider/command action, or treat the incident as transient.

Repository evidence currently proves that all 18 SQL enum materialization casts are guarded, all defined values are preserved, undefined byte `255` is rejected without disclosure, the finalization text limits fail closed, and the 12 affected SQL reader/output ordinal traces are unchanged. The exact three new regression methods compile and pass in memory against cached xUnit `2.9.3`; this is focused source evidence, not formal project xUnit. Production acceptance still requires controlled SQL tamper cases for every enum family and finalization text field, negative proof of redispatch and mutation, restart behavior, backup/restore comparison, alert redaction, and operator runbook execution. Replay tuple is unchanged. **repository/local contract passed; live production acceptance pending**.

## Action-journal persisted counter corruption acceptance (2026-09-21)

The deployed runtime must reject any persisted action-operation `DispatchCount` outside `0..1` and any persisted `EventSequence` or action-event `OperationSequence` outside `1..int.MaxValue`. The same rule applies to ordinary SELECT reconstruction, run-finalization convergence, and values returned by `INSERT`/`UPDATE OUTPUT`; a successful SQL statement or integer conversion does not make the returned control state trusted.

Failure must occur as `ActionJournalIntegrityException` before compatibility, transition, convergence, replay, event delivery, or physical provider/command execution can consume the value. Operator-visible diagnostics may contain only the opaque operation/event identity and field name, never the rejected integer. The runtime must not clamp, repair, write back, retry, infer a value from status, or redispatch the associated action.

Repository evidence currently proves all ten counter materialization points are guarded while SQL raw strings and the complete `GetInt32` ordinal trace remain unchanged; focused exact-member and xUnit-method probes pass in memory. This is not formal project xUnit or live SQL acceptance. Production acceptance still requires controlled negative/zero/over-one tamper cases for every reader/output family, proof of no provider/command redispatch and no row mutation, restart behavior, backup/restore comparison, alert redaction, and operator runbook execution. A bounded no-restore direct/transitive audit currently reports zero vulnerable packages across all 23 projects; the fresh restore-backed audit and authoritative rebuild remain pending behind the recorded storage Gate. Replay tuple is unchanged. **repository/local contract passed; live production acceptance pending**.

## Action-journal event-sequence exhaustion acceptance (2026-09-21)

Before local production acceptance, seed an otherwise valid prepared action with `EventSequence=2147483647` under a controlled disposable SQL fixture and exercise both ordinary transition and run-finalization convergence. Each call must fail as `ActionJournalIntegrityException` before the mutation command executes. The operation status, dispatch count, event sequence, dispatch-writer identity, event-row count, run-attempt state, lease, and fencing facts must remain byte-for-byte/logically unchanged, and no provider or command executor may be invoked. Diagnostics and telemetry may identify only the opaque operation and `EventSequence`; they must not include the exhausted integer or a nested CLR/SQL overflow.

Also prove the legal boundary: `2147483646` advances once to `2147483647`, appends the matching event atomically, and any subsequent advancing transition is rejected without renumbering or wraparound. Repeat after process restart and backup/restore, capture the alert/runbook path, and include a multi-operation finalization case demonstrating transaction-wide rollback if any child has exhausted its sequence capacity. Do not repair the row in place or reinterpret exhaustion as retryable provider/database failure.

Repository evidence currently shows the shared pre-mutation guard, parameterized transition sequence, exact helper behavior, focused xUnit-method execution, unchanged reader trace, and formal SQL regression source. Those SQL regressions have not yet run as authoritative project xUnit or live acceptance. The separate durable-operation store increment paths are outside this closure. Replay tuple is unchanged. **repository/local contract passed; live production acceptance pending**.

## Durable-operation lifecycle event-sequence exhaustion acceptance (2026-09-21)

Before local production acceptance, use disposable SQL fixtures to place otherwise valid durable operations at `EventSequence=2147483647` in each advancing state: Prepared before dispatch authorization, Dispatched before observation, Observed before verification, and Dispatched before manual recovery. Each call must fail as `DurableOperationIntegrityException` before approval consumption, receipt insertion, operation mutation, recovery mutation, or event append. Logs, traces, and operator output may contain only the opaque operation identity and `EventSequence`; they must not contain the exhausted integer or a nested CLR/SQL overflow.

For every path capture before/after authority facts and prove status, dispatch count, external identity, receipt/observation, output, verification, recovery metadata, writer-artifact identity, event count, lease owner, and fencing token remain unchanged. Attach negative evidence that no command/provider executor ran and, where approval is required, that the approval was not consumed. Also prove `2147483646` advances exactly once to `2147483647`, while terminal/idempotent reads at the boundary remain readable and do not invent a successor.

Repeat the matrix after process restart and SQL backup/restore, trigger the redacted capacity alert, and execute the reviewed operator runbook without resetting or renumbering the row. Repository evidence currently includes the shared guard, all four formal regression fixtures, zero Roslyn syntax diagnostics, unchanged production SQL/raw strings and reader trace, Replay preflight, and a no-restore 23-project vulnerability audit with zero reported vulnerable packages. The SQL fixtures and formal project tests have not yet run under the stopped authoritative build-output Gate, and the audit is not fresh restore-backed evidence. Replay tuple is unchanged. **repository/local contract passed; live production acceptance pending**.

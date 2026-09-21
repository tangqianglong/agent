# Coding Agent 生产运维手册

- 文档审查日期：2026-08-17；Kubernetes 生产准入门禁复核：2026-08-21；signed deployment-route 挂载、Job 冻结与领取隔离复核：2026-08-22；kind API Server admission Gate、Worker command capability 与 Git hardened environment（含权限/ACL、退出清理和崩溃残留启动 reaper）复核：2026-08-22；目标集群只读验收 schema v8、独立主体/RBAC、strict kubeconfig target binding、完整 ConfigMap data 与独立 NetworkPolicy spec 摘要复核：2026-08-22；Kubernetes manifest evidence attempt/terminal/digest artifact lifecycle与upload-artifact v7.0.1 pin复核：2026-08-24；Event Archive signed runtime observation、trust-bundle pin与anti-rollback recovery边界复核：2026-08-25；Windows Docker mTLS snapshot protected-DACL、内容/布局漂移与残留边界复核：2026-08-26；SQL durable terminal projection 有界化与 rejected-fence authority 复核：2026-08-26；Docker sandbox runtime probe、mandatory evidence v4 与 release 参数绑定复核：2026-08-26；OTLP CA-only mTLS、API/Worker 独立身份、真实 Kestrel TLS wire 与 target init runtime evidence v6 复核：2026-08-26；Developer receipt signing capability、七天轮换预警、Worker-only readiness 与 pre-claim admission 复核：2026-08-26；active execution authenticated receipt fail-closed 与 delayed fenced recovery 复核：2026-08-26；external signer cancellation-aware async/typed failure 边界复核：2026-08-26；HTTP 入站 transport ceiling、header/body deadline、connection/HTTP2 ceiling、408/413/415 与 Kestrel metrics 事故边界复核：2026-08-27；AgentExecution pre-provider 启动校验集中化、异常确定性与 Docker 配置脱敏复核：2026-08-29

本手册适用于 Kubernetes 中分离运行的 `AgentHost:Role=Api` 与 `AgentHost:Role=Worker`。API 是控制面和 SQL intent 入口；Worker 是唯一执行 Git、Docker、模型调用和 durable recovery 的执行面。

## 1. 值班速查

```bash
NS=coding-agent-system

kubectl -n "$NS" get deploy,pod,svc,pdb,networkpolicy
kubectl -n "$NS" get pod -l app.kubernetes.io/component=api -o wide
kubectl -n "$NS" get pod -l app.kubernetes.io/component=worker -o wide
kubectl -n "$NS" rollout status deployment/coding-agent-api --timeout=5m
kubectl -n "$NS" rollout status deployment/coding-agent-worker --timeout=5m
kubectl -n "$NS" logs deployment/coding-agent-api --since=15m --all-pods=true
kubectl -n "$NS" logs deployment/coding-agent-worker --since=15m --all-pods=true
kubectl -n "$NS" get endpoints coding-agent coding-agent-docker-sandbox
```

正常基线：

- API Deployment 至少 2 个 ready Pod，Service 只选择 `component=api`；
- Worker Deployment 至少 1 个 ready Pod，没有业务 Service；
- API 日志只有提交、查询、审批/取消 intent，没有 job claim、Git 或 Docker 执行；
- Worker 日志有 SQL poll/lease/heartbeat，需要执行时访问模型与 Docker；
- `coding-agent-docker-sandbox` 有经过批准的 mTLS Endpoint；
- SQL lease 没有无解释的长期过期，状态 6/7 没有超过两个 lease 周期；
- API Pod 中不存在模型 Key、`DOCKER_HOST`、Docker Secret mount 或 `/workspace`；
- Worker 业务 API 路径返回 `404`，health 正常；
- API 与 Worker 从同一个 immutable、versioned Secret 读取 exact deployment-route evidence；API 新建 Job 冻结的 route 与 Worker claim route exact 相等。

事故优先级：

1. 发现重复 Git 集成、错误仓库、副作用 fencing 失效：立即暂停提交并把 Worker 缩到 0；
2. 发现 API 获得执行面凭据或可以本地执行：隔离该版本并回滚；
3. SQL 不一致、`recovery-required`、Conversation sequence/Payload 校验失败：保全证据，禁止手工改状态；
4. 单纯 API 容量/入口故障：保持 Worker lease 状态可观测，避免盲目重启全部组件。

### 1.1 发布前 Kubernetes 准入检查

在 Ubuntu/Linux amd64 的 release runner 上先执行仓库固定门禁：

```bash
bash tools/ci/lint_shell_scripts.sh .
bash tools/ci/validate_kubernetes_manifests.sh .
bash tools/ci/validate_kubernetes_cluster_admission.sh .
```

必须保留并审核两组预部署证据：`artifacts/kubernetes/` 中的 rendered manifest、Kubeconform/KubeLinter 输出、输入/toolchain SHA-256，以及 `kubernetes-schema-bundle.json`；后者必须是 `coding-agent-kubernetes-json-schema-bundle-verification/v1`，并绑定 source commit `c8f4e61c63bc529749125ac566bccc6986e08d45`、Kubernetes `1.36.0`、manifest SHA-256 `550b7bae217330e93e0398fc9ca452b200d3aa906b69038ac005a55256e0eba2`、十三个 schema 和 `1760519` 总字节。Kubeconform 只能读取仓库内 `{{.ResourceKind}}{{.KindSuffix}}.json`；证据或 Gate 中出现 `raw.githubusercontent.com/yannh/kubernetes-json-schema` 应视为发布阻断。第二组是 `artifacts/kubernetes-cluster-admission/` 中的 kind/kubectl/server 版本、node image/container identity、Namespace 实际标签、四个 server-side admission 请求的 stdout/stderr、隔离 Docker TLS materialization probe 的 Job/Pod/两段日志和 `admission-evidence.json`。真实 API Server Gate 必须在静态 Gate 后运行；它先持久化 `coding-agent-system` Namespace，再对 rendered base、SQL migration Job、cleanup rollback preflight Job 和 submission admission control Job 执行 `--server-side --dry-run=server`，随后在 kind 的真实 kubelet 上运行隔离 probe。probe 使用 versioned immutable TLS Secret，projected source 只挂给 UID/GID `1654:1654` 的 non-root initContainer；initContainer 把 `ca.pem`、`cert.pem`、`key.pem` 复制到 `medium: Memory` 的 `emptyDir`，并验证输出都是 UID:GID `1654:1654`、mode `0400` 的 regular non-link files，verifier 仅以只读方式挂载 materialized 目录。evidence 必须是 `coding-agent-kubernetes-cluster-admission/v3` 且 `runtimeTlsMaterializationProbe=true`；缺任一 runtime evidence 或仍为 v1/v2 都应阻断发布。新增 Kubernetes kind/API version 时不得临时恢复联网 schema：先在受审变更中更新 vendored schema、manifest、verifier 固定摘要及其 unit/mutation tests，再重跑静态 Gate 与真实 API Server Gate。本地 strict schema green 只说明固定 JSON Schema 接受输入，不能替代 API Server defaulting/admission。PriorityClass 是 cluster-scoped 资源：上线前必须确认 `coding-agent-api-critical=100000` 与 `coding-agent-worker-critical=90000` 均为 `globalDefault: false`、`preemptionPolicy: Never`，并确认两个 Deployment 精确引用；若 class 缺失，Priority admission 会拒绝新 Pod，因此应在 workload rollout 前先 apply 并完成 server-side dry-run。

#### 1.1.1 Manifest Gate artifact检查

CI中的manifest Gate attempt必须是`${{ github.run_id }}-${{ github.run_attempt }}-${{ github.job }}`；artifact显示名必须包含`run_id`与`run_attempt`。下载或在runner上审核前，先用同一个attempt离线验证：

```bash
python3 tools/ci/kubernetes_artifact_contract.py verify \
  --repository-root . \
  --attempt-id "$CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID"
```

值班判断规则：

- `state=passed`：必须exact绑定六个reviewed文件的byte length与SHA-256，且目录不能有其他entry；任何缺失、额外、hardlink/reparse、内容变更或status二次读取漂移都阻断。
- `state=failed`：允许上传已成功生成并绑定的partial evidence，但必须有`failure.exitCode`和低基数`failure.reason`；空/截断/非法JSON不得保留。失败artifact是调查材料，不是Gate通过。
- `state=running`：一律不可上传或用于发布。hard kill/取消留下running时，workflow finalizer应将其变为`reason=workflow-finalization`的terminal failed；若finalizer未运行或失败，按CI custody故障处理，不得手工把JSON改成passed/failed。
- `attemptId`与当前run/job不一致、目录为symlink/reparse point、任一evidence为hardlink、出现未知entry或`.gate-status.*.tmp`时，隔离runner并保全目录；不要直接递归删除后重跑来掩盖原因。下一轮`prepare`只会清理reviewed stale layout，unsafe layout会继续fail closed。
- workflow upload必须由finalizer success outcome显式gate，使用`if-no-files-found: error`、`include-hidden-files: false`，并以完整commit SHA固定`actions/upload-artifact` v7.0.1。GitHub的artifact/archive digest只证明上传归档，不替代`gate-status.json`逐文件绑定。
- Windows本地命令与离线verify通过只说明本地render/schema/lint及artifact custody通过；它不代表kind Gate、目标apiserver、Pod Security/admission webhook、CNI、CSI/RWX、Secret Store、真实kubelet probe或rollout已验收。

`artifacts/kubernetes-cluster-admission/`和目标集群acceptance evidence不属于上述manifest目录schema；必须继续按各自validator、cleanup与release provenance合同独立审核，不能因manifest artifact green而跳过。

#### 1.1.2 Cluster Admission Gate artifact检查

cluster Gate attempt必须是`${{ github.run_id }}-${{ github.run_attempt }}-${{ github.job }}-cluster-admission`。下载专用artifact后，先恢复其原目录名，再执行：

```bash
python3 tools/ci/kubernetes_cluster_admission_artifact_contract.py verify \
  --repository-root . \
  --attempt-id "$CODING_AGENT_KUBERNETES_CLUSTER_ADMISSION_ARTIFACT_ATTEMPT_ID"
```

值班判断规则：

- `gate-status.json` schema必须是`coding-agent-kubernetes-cluster-admission-artifacts/v1`；`state=passed`要求完整reviewed顶层集合和至少一份`kind-logs/`文件，`state=failed`只允许绑定安全partial evidence，`state=running`一律不可接受。
- 每个绑定文件必须同时匹配exact相对路径、byte length与SHA-256；`admission-evidence.json`必须是`coding-agent-kubernetes-cluster-admission/v3`，并绑定同一artifact attempt与GitHub job。
- 递归`kind-logs/`以及顶层evidence拒绝hidden component、symlink/reparse point、hardlink、特殊文件、未审核顶层entry、路径/深度/数量/单文件/总字节越界。failed finalization会删除不能安全解析的partial文件，而不是把任意runner残留打包上传。
- `cluster-cleanup-evidence.json`必须证明Gate前/后kind cluster enumeration、目标cluster删除确认和临时目录清理。Gate主体green但cleanup失败仍是terminal failed；不得手工改status绕过。
- Shell的EXIT/HUP/INT/TERM trap负责正常失败与信号路径；若子进程被强杀但runner仍可执行post-step，workflow独立finalizer把残留running转为`failure.reason=workflow-finalization`并verify。若runner整体消失导致finalizer未运行，则本次没有可接受artifact，必须按runner/custody incident处理。
- 专用upload只能由finalizer step `outcome == 'success'`显式gate，必须`if-no-files-found: error`、`include-hidden-files: false`并使用完整SHA固定的`actions/upload-artifact` v7.0.1。GitHub返回的archive digest只绑定上传归档，不替代逐文件manifest，也不证明kind或目标集群行为。


CI 的一次性 kind 集群只覆盖固定 Kubernetes `v1.36.1` API Server defaulting/validation/Pod Security，以及一个隔离的 Secret/fsGroup/initContainer/memory-`emptyDir` TLS materialization runtime probe。它不启动 production Worker，不验证 CA/client certificate/private key 的证书语义或远端 daemon 身份，也不代表 production CNI/CSI/Ingress、外部 Secret、RBAC、admission webhook 或真实远程 Docker mTLS 已验收。应用 exact production overlay 并等待真实 rollout 后，还必须执行独立的**目标集群只读验收 Gate**：

1. 外部 release orchestrator 必须在 dispatch 前持久化 canonical UUID `run-id`；`run-id` 每次唯一且不得复用。由受保护的 privileged bootstrap 身份调用 `tools/ci/manage_kubernetes_target_acceptance_identity.py bootstrap`，而不是手工 `apply`。该工具对 checksum-pinned kubectl、bootstrap kubeconfig 与 `deploy/kubernetes/operations/target-acceptance-rbac.yaml` 做稳定读取，逐个 client-side dry-run exact 五个对象，再创建带 `coding-agent.openai.com/target-acceptance-run-id` annotation 的 ServiceAccount、ClusterRole、ClusterRoleBinding、Role、RoleBinding；这些对象故意不在 base `kustomization.yaml` 中，不能由业务 Pod 自动创建；
2. lifecycle manager 在 TokenRequest 前把 exact 五个实际 UID、run binding 和受保护输入 digest 写入私有、不可覆盖的 `receipt`；`receipt` 不含 token，但必须按 secret-adjacent 本地状态保护。随后通过 TokenRequest 为 `system:serviceaccount:coding-agent-system:coding-agent-target-acceptance` 请求 exact audience、`1h` duration 的短期、非 Pod-bound token。audience 必须是受保护发布输入中的 exact 单值，不能从 JWT 或 live target 回填；不得设置 bound object，不得复用 privileged bootstrap、管理员、API、Worker 或 migration 凭据。bootstrap/cleanup privileged kubeconfig 与 acceptance kubeconfig 必须分离。API Server 可以调整请求的 lifetime，因此 runner 仍以实际 JWT claims 为准；工具只创建 POSIX `0600`、不可覆盖的独立最小 acceptance kubeconfig。bootstrap kubeconfig 与 acceptance kubeconfig 都拒绝 `exec`、`auth-provider`、`tokenFile`、client certificate/key、username/password、proxy、`insecure-skip-tls-verify`、CA 文件路径、TLS server-name/compression override 或额外字段；运行前关闭 shell xtrace，token 不得进入日志、receipt 或 artifact；
3. 由受保护 release-rendering path 把已审核的 `coding-agent-config`、`coding-agent-api-config`、`coding-agent-worker-config` 三个对象分别输出为 strict UTF-8 JSON 普通文件，再计算完整 `data` map 摘要；同一路径还必须输出一个 absolute、普通、非 symlink、单 hardlink、strict UTF-8、exact Kubernetes `v1/List` JSON，其中只包含目标 Namespace 的 exact 六个 `networking.k8s.io/v1` NetworkPolicy，且每个对象的 metadata 只有受审的 exact `name`/`namespace` shape。再由 `calculate_kubernetes_target_network_policy_digest.py` 计算独立发布期 NetworkPolicy digest expectation。**禁止**从已部署目标集群读取 ConfigMap 或 NetworkPolicy 后反算 expected digest；那是循环自证，不是发布批准证据；
4. 由受保护发布控制面独立固定 canonical HTTPS API Server origin 与解码后 cluster CA bytes 的 SHA-256，并与 exact context、`kube-system`/`coding-agent-system` Namespace UID、application/sandbox OCI digest、versioned route Secret、source commit、change ID、期望副本数、kubectl binary SHA-256、client/server version、三个 ConfigMap digest、`--expected-network-policy-specs-sha256`、`--expected-workspace-csi-provisioner` 和 `--expected-workspace-storage-class-uid` 一起运行 snapshot 与离线 validator。该受保护的 release-rendered expectation 不能由本次 kubeconfig 或 live target 提供；`--expected-api-server`、`--expected-cluster-ca-sha256`、NetworkPolicy digest 及其他 expectation 均不得从 live cluster 反算后回填，否则是循环自证；
5. Gate 的外部 release orchestrator 必须在独立 `finally`/post-job 路径中调用 lifecycle manager `cleanup`。cleanup 优先删除 ServiceAccount，再以 receipt 中的 exact UID、run annotation 与 Kubernetes `DeleteOptions.preconditions.uid` 删除其余本次资源，并确认同 UID 未残留、同 run-id 未被新 UID 重建；receipt 缺失时只能按 fixed object name + exact run annotation 发现本次对象。cleanup 不执行 promotion、rollback 或业务资源 mutation；全部集群资源和本地 acceptance kubeconfig 清理成功后才删除 receipt。删除本地 acceptance kubeconfig 不是 token revoke；ServiceAccount 删除不是即时单 token revoke，只会在 API Server 的 ServiceAccount 删除检查窗口后使旧 token 最终失效。若 ServiceAccount/RBAC 被保留，必须把 token 视为可用直到实际 `exp`，当前 runner 最长只接受 1 小时 lifetime。SIGKILL 后 cleanup 的最终保证依赖持有独立 bootstrap 凭据的 release 控制面；ServiceAccount/RBAC 的最终 cleanup 仍依赖外部 release orchestrator。runner 断电或 finally 未执行时必须隔离 runner，并在删除确认或 token 到期前阻断下一次 Gate。本地 stale-runtime reaper 只负责 dedicated Linux runner 的私有 runtime，不替代集群身份 cleanup；只有 private runtime exact cleanup 成功后才允许发布 passed evidence。evidence 必须上传到受保护、不可变的 CI artifact，并由 release OIDC/provenance 绑定 source commit、change approval、runner 与输入摘要。

```bash
# UNIQUE_ACCEPTANCE_RUN_ID 必须由外部 orchestrator 在 dispatch 前生成、持久化并保证永不复用。
python tools/ci/manage_kubernetes_target_acceptance_identity.py bootstrap \
  --kubectl "$PINNED_KUBECTL" \
  --kubectl-sha256 "$PINNED_KUBECTL_SHA256" \
  --bootstrap-kubeconfig "$PINNED_BOOTSTRAP_KUBECONFIG" \
  --bootstrap-kubeconfig-sha256 "$PINNED_BOOTSTRAP_KUBECONFIG_SHA256" \
  --context "$TARGET_CONTEXT" \
  --run-id "$UNIQUE_ACCEPTANCE_RUN_ID" \
  --receipt "$ACCEPTANCE_IDENTITY_RECEIPT" \
  --acceptance-kubeconfig "$SHORT_LIVED_ACCEPTANCE_KUBECONFIG" \
  --rbac-manifest "$PINNED_TARGET_ACCEPTANCE_RBAC" \
  --rbac-manifest-sha256 "$PINNED_TARGET_ACCEPTANCE_RBAC_SHA256" \
  --token-audience "$PINNED_ACCEPTANCE_AUDIENCE"

# 这三个 JSON 必须来自受保护的 release renderer，而不是 kubectl get/live cluster。
python tools/ci/calculate_kubernetes_target_config_digests.py \
  --shared-configmap-json "$RELEASE_SHARED_CONFIGMAP_JSON" \
  --api-configmap-json "$RELEASE_API_CONFIGMAP_JSON" \
  --worker-configmap-json "$RELEASE_WORKER_CONFIGMAP_JSON" \
  > "$RELEASE_EVIDENCE_ROOT/config-digests.json"

# 这个 absolute v1/List JSON 必须来自受保护的 release renderer，禁止由 kubectl get/live cluster 生成。
python tools/ci/calculate_kubernetes_target_network_policy_digest.py \
  --network-policies-json "$ABSOLUTE_RELEASE_NETWORK_POLICY_LIST_JSON" \
  --namespace coding-agent-system \
  > "$RELEASE_EVIDENCE_ROOT/network-policy-digest.json"

EXPECTED_ARGS=(
  --context "$TARGET_CONTEXT"
  --namespace coding-agent-system
  --expected-kube-system-uid "$PINNED_KUBE_SYSTEM_UID"
  --expected-namespace-uid "$PINNED_CODING_AGENT_NAMESPACE_UID"
  --expected-application-image "$APPLICATION_IMAGE_AT_DIGEST"
  --expected-sandbox-image "$SANDBOX_IMAGE_AT_DIGEST"
  --expected-route-secret "$VERSIONED_ROUTE_SECRET"
  --expected-docker-client-tls-secret "$VERSIONED_DOCKER_CLIENT_TLS_SECRET"
  --expected-api-otlp-client-tls-secret "$VERSIONED_API_OTLP_CLIENT_TLS_SECRET"
  --expected-worker-otlp-client-tls-secret "$VERSIONED_WORKER_OTLP_CLIENT_TLS_SECRET"
  --source-commit "$SOURCE_COMMIT"
  --change-id "$APPROVED_CHANGE_ID"
  --expected-api-replicas 2
  --expected-worker-replicas 1
  --expected-kubectl-sha256 "$PINNED_KUBECTL_SHA256"
  --expected-api-server "$PINNED_TARGET_API_SERVER"
  --expected-cluster-ca-sha256 "$PINNED_TARGET_CA_SHA256"
  --expected-client-version v1.36.1
  --expected-server-version v1.36.1
  --expected-shared-config-sha256 "$REVIEWED_SHARED_CONFIG_SHA256"
  --expected-api-config-sha256 "$REVIEWED_API_CONFIG_SHA256"
  --expected-worker-config-sha256 "$REVIEWED_WORKER_CONFIG_SHA256"
  --expected-network-policy-specs-sha256 "$REVIEWED_NETWORK_POLICY_SPECS_SHA256"
  --expected-workspace-csi-provisioner "$REVIEWED_WORKSPACE_CSI_PROVISIONER"
  --expected-workspace-storage-class-uid "$REVIEWED_WORKSPACE_STORAGE_CLASS_UID"
  --expected-token-audience "$PINNED_ACCEPTANCE_AUDIENCE"
)

python tools/ci/run_kubernetes_target_acceptance.py \
  --kubectl "$PINNED_KUBECTL" \
  --kubeconfig "$SHORT_LIVED_ACCEPTANCE_KUBECONFIG" \
  --output-dir "$NEW_ABSOLUTE_EVIDENCE_DIR" \
  "${EXPECTED_ARGS[@]}"

python tools/ci/validate_kubernetes_target_acceptance.py \
  --evidence-dir "$NEW_ABSOLUTE_EVIDENCE_DIR" \
  "${EXPECTED_ARGS[@]}"
```

NetworkPolicy 摘要计算器的输入占位路径必须替换成受保护 release renderer 产出的绝对路径：

```powershell
python tools/ci/calculate_kubernetes_target_network_policy_digest.py `
  --network-policies-json <absolute-release-rendered-network-policy-list.json> `
  --namespace coding-agent-system
```

独立 `finally`/post-job 必须在 acceptance runner 成败之外执行；它使用 privileged bootstrap kubeconfig，而不是刚生成的 acceptance kubeconfig：

```bash
python tools/ci/manage_kubernetes_target_acceptance_identity.py cleanup \
  --kubectl "$PINNED_KUBECTL" \
  --kubectl-sha256 "$PINNED_KUBECTL_SHA256" \
  --bootstrap-kubeconfig "$PINNED_BOOTSTRAP_KUBECONFIG" \
  --bootstrap-kubeconfig-sha256 "$PINNED_BOOTSTRAP_KUBECONFIG_SHA256" \
  --context "$TARGET_CONTEXT" \
  --run-id "$UNIQUE_ACCEPTANCE_RUN_ID" \
  --receipt "$ACCEPTANCE_IDENTITY_RECEIPT" \
  --acceptance-kubeconfig "$SHORT_LIVED_ACCEPTANCE_KUBECONFIG"
```

runner 在创建新 private runtime 前会自动执行同一 stale-runtime preflight reaper；运维也可独立运行：

```bash
python tools/ci/reap_kubernetes_target_acceptance_runtimes.py \
  --runtime-parent "$ACCEPTANCE_EVIDENCE_PARENT" \
  --minimum-age-seconds 7200 \
  --maximum-elapsed-seconds 30
```

active 与 too-young runtime 只计数并保留，不会仅因此让独立 CLI 失败；captured wall clock 最多容忍 owner/inode identity timestamp 超前 5 分钟，超过该界限必须按 `runtime-owner-clock-invalid` 识别；该 retained candidate 会原样保留并使 CLI 非零退出，不能静默归入 too-young；malformed marker、mode/UID drift、unknown entry、live owner + released lock、越界或 ambiguous I/O 等 retained candidate 同样会原样保留并使 CLI 非零退出。单次调用最多扫描 parent 4096 项、接受 256 个候选、reap 16 个 runtime 和删除 1 GiB；每个 cache 最多 4096 项、128 MiB、深度 16。elapsed 默认 30 秒、最大 300 秒，deadline 只在 filesystem syscall 之间检查，不能中断单个卡死的 syscall。旧版本或 pre-marker runtime 没有可验证 owner identity，必须隔离后逐项证明 exact tree，禁止无边界递归盲删。

`--output-dir` 必须是尚不存在的绝对路径；其 parent 必须已存在、不是 symlink/reparse point，并且不得授予 group/world write。生产 runner 与 validator 只允许 dedicated Linux runner；必须存在 `/proc/self/fd`，且 Python runtime 必须明确支持 `dir_fd` open/stat/unlink/rmdir/mkdir、fd-based `scandir`、`follow_symlinks=False`、`O_NOFOLLOW`、`O_DIRECTORY` 与 `O_CLOEXEC`，否则会在读取目标凭据和发起网络请求前 fail closed。Windows 或其他平台不进入生产路径。kubectl 与 kubeconfig 输入必须是 absolute canonical 普通文件；runner 使用 `lstat -> open/fstat -> bounded read -> fstat -> lstat` 检查 device/inode/type/size/mtime/ctime 漂移，并在任何网络请求前核对 kubectl SHA-256。随后它在 evidence parent 下创建随机 `0700` sibling runtime，立即对 runtime directory 获取 exclusive `flock`，并先写 schema `coding-agent-target-acceptance-runtime-owner/v1` 的 `owner.json`。owner marker 绑定 runtime UUID、owner PID、PID start ticks、Linux boot ID、effective UID、创建时间和 kubectl 名称；其文件 `fsync` 与 runtime directory `fsync` 都必须发生在任何 token-bearing kubeconfig 或 executable 副本之前。之后才建立 `cache/`，把 kubectl 与 kubeconfig 的稳定 bytes 分别写为 `0700`、`0600` 私有副本，并长期打开 runtime、kubectl、kubeconfig、cache 的 no-follow handles。kubectl executable、`--kubeconfig`、`--cache-dir`、HOME 与临时目录参数都使用 `/proc/self/fd/<fd>`；每次调用使用 `close_fds=True` 与 exact `pass_fds`，并在调用前后重验 handle/path identity。父进程环境不会复制给 kubectl：child environment 从空字典构造，只允许 `LC_ALL`、`LANG`、`NO_COLOR`、`KUBECTL_KUBERC`、`KUBERC`、`HOME`、`USERPROFILE`、`XDG_CACHE_HOME`、`TMP`、`TEMP`、`TMPDIR`，其中所有目录都绑定私有 runtime/cache handle；CI/cloud secret、proxy、dynamic loader、profile 与外部 temp override 不会继承。source path 在 snapshot 后被替换不会改变本次执行输入；private path 或 handle identity 漂移会立即 fail closed。

网络请求前，runner 执行 `kubectl --kubeconfig <private> --context <expected> config view --raw --minify --output=json` 并用拒绝 duplicate property 的 strict JSON parser 审计 resolved kubeconfig。只接受 exact `v1 Config`、空 preferences、一个 cluster/context/user、exact current context 与 `coding-agent-system` namespace；cluster 只能含 approved `server` 和 inline `certificate-authority-data`，user 只能含一个 bounded static JWT token。API Server 必须 exact match `--expected-api-server`，解码后的 CA bytes 必须 exact match `--expected-cluster-ca-sha256`；动态 credential provider、文件型 credential/TLS material、client certificate、proxy/insecure TLS、transport override 或任何未知字段一律在首次 target API 请求前 fail closed，错误信息不得回显 token、stdout 或 stderr。JWT segment 必须是 canonical base64url 和 strict UTF-8 JSON；protected header 只接受 Kubernetes internal signer 的 exact `alg/kid` 或 external signer 的 exact `alg/kid/typ`，存在 `typ` 时必须为 `JWT`，算法只允许 Kubernetes v1.36 signer 支持的 `RS256/ES256/ES384/ES512`。claims 必须 exact 为 `aud/exp/iat/iss/jti/kubernetes.io/nbf/sub`：audience 与 `--expected-token-audience` exact 单值匹配，subject 为专用 ServiceAccount，`iat == nbf`，lifetime 最多 3600 秒，审计时 token age 最多 300 秒，并至少剩余 2400 秒；JTI 必须是 canonical lowercase UUID，`kubernetes.io` 只能包含 namespace 与 ServiceAccount name/UID，Pod/Secret/Node binding 或额外 private claim 均拒绝。该本地 decode 不验证签名，也不能单独证明身份；随后 exact API Server 的 `kubectl auth whoami` 才完成认证，并要求其 credential ID 与已审计 JWT JTI exact 相等。schema 现为 v4，并把受保护的 NetworkPolicy spec digest expectation 纳入同一 expectation binding。

schema `coding-agent-kubernetes-target-acceptance/v10` 通过 `kubectl auth whoami` 锁定 exact ServiceAccount、exact groups 和唯一 canonical `authentication.kubernetes.io/credential-id=JTI=<lowercase UUID>`，并逐项证明 required reads 可用、Secret/RBAC/Namespace mutation/TokenRequest/exec/attach/port-forward/log/eviction/scale/impersonation 等权限全部不可用。任何多余 group、auth extra、RBAC verb、ConfigMap key、`binaryData`、UID/image/route/rollout/EndpointSlice/PDB/Warning Event/health 漂移都 fail closed。v4 binding 与 cluster evidence 同时保存 API Server 的 domain-separated pseudonym、approved CA digest 和 `kubeconfigStaticTokenVerified=true`；validator 对 evidence JSON 的 duplicate property 也 fail closed。

private runtime cleanup 的顶层 exact allowlist 是四项：`owner.json`、pinned kubectl、`kubeconfig` 与 `cache/`。kubectl/kubeconfig/owner marker 必须继续是 expected 普通、非 reparse、单链接文件；cache 必须是 expected 普通目录。Linux 路径先以 no-follow parent/runtime/cache dirfd 完成全量 no-delete preflight；cache 通过 fd-based `scandir` 施加 reviewed entry-count、aggregate-byte 与 maximum-depth 边界，每个节点都必须名称和类型合法、不是 symlink/reparse point，也不是 device/socket/FIFO 等 special file。实际 `unlink`/`rmdir` 只使用相对已验证 parent dirfd 的操作，目标在删除期间保持 open handle，删除后要求该 handle 的 `st_nlink == 0`，随后同步 parent directory。cleanup 必须先删除 cache、token-bearing `kubeconfig` 与 executable，owner marker 最后删除；marker 被删除后到 root `rmdir` 之间若发生 hard kill，可能留下空的 markerless root，reaper 会 fail closed 保留，必须按 incident 流程人工核验。出现未知顶层 entry、cache 越界、身份漂移、特殊文件、无法枚举、postcondition 不成立或 unlink/rmdir/fsync 失败时，整体以 `runtime-cleanup-failed` fail closed，不得写入 passed evidence。该失败可能留下 evidence parent 下的私有 `.coding-agent-target-acceptance-*` sibling：立即隔离 runner、销毁已知 kubeconfig 副本，并触发外部 ServiceAccount/RBAC cleanup；在删除确认或 token 到期前不得称为已撤销，同时保留 output/runner 审计记录，把目录当作安全事故证据；人工处置前重新核对顶层 allowlist、cache 边界和所有 entry identity，只删除确认过的文件与由深到浅变空的目录，禁止调用无边界递归删除、跟随链接或把未知树当作 cache。无法证明身份时继续 fail closed，并按 incident response 转移/封存主机。

runner 的 Pod proxy 只证明 API Server 到当前 Pod 的 `/health/live`、`/health/ready` 路径，不证明真实 kubelet probe transport、external Ingress/LB、完整 CNI/CSI/RWX 或节点故障。passed 与 failed evidence 都先写入 final path 同 parent 的随机 `0700` sibling staging；写入端同步 JSON、sidecar 与 staging directory，在 staging 内完成完整 schema/expectation 验证，再以 Linux `renameat2(RENAME_NOREPLACE)` 原子发布整个目录、同步 parent，并复验已发布目录。final path 已存在、跨设备/不支持 no-replace 或发布后 identity 漂移都 fail closed，不会覆盖旧 evidence。validator 接收 `--evidence-dir` 的原始 spelling，不在入口提前 `.resolve()`；它要求 absolute、非 alias/non-reparse 目录，并在语义检查完成后再次稳定读取 JSON 与 sidecar，比较 bytes、digest、file/directory identity 与 exact entry set。目录成功时只含 `target-acceptance-evidence.json` 与 matching SHA-256 sidecar；JSON duplicate property 会被拒绝。sidecar 只用于发现偶然字节漂移，不是 MAC、签名、身份认证或 provenance；必须依赖受保护 artifact custody、OIDC provenance 和外部批准记录。若外部 Secret/Workload Identity 集成需要额外业务权限，只能给 API、Worker、migration 各自最小资源名和 verb，禁止复用 acceptance ServiceAccount 或共享业务 ServiceAccount。四个 route 文件仍必须是 exact `subPath`、`readOnly: true` 的单文件挂载；普通 Secret/ConfigMap 整目录投影含 symlink，会被 runtime reparse-point 检查 fail closed。Windows 生产入口明确不可执行；Linux-only handle/publication/dirfd/flock/reaper 测试在本 Windows 主机不会形成真实验收。本机也未执行真实目标集群验收，静态合同、mutation 或离线 validator 通过都不能替代该 Gate。dirfd/no-follow/handle postcondition 已显著缩小 POSIX path substitution 窗口，但 `stat/open -> unlinkat/rmdirat` 仍不是 kernel-level conditional delete；advisory `flock` 只适用于 dedicated、同 UID、私有本地 runner volume，same-UID hostile process 不在当前保证内。JWT audience、freshness、lifetime、unbound private claims 与 JTI/whoami cross-binding 已在 runner 中 fail closed；protected-header exact shape 仍须在目标 Kubernetes v1.36 发行版及实际 internal/external signer 上验证。本地 reaper 已实现，但尚未在目标 Linux runner 完成真实 SIGKILL、断电、reboot、共享 volume、跨版本演练；ServiceAccount/RBAC 的最终 cleanup 仍依赖外部 release orchestrator，因此不能据此宣称完全生产就绪。


### 1.2 Worker 命令策略发布前检查

每次发布都要从**最终 rendered Worker Pod 环境**核对以下 exact contract，不能只看 `appsettings.json`：

```text
AllowedWorkspaceRoots = [/workspace]
AllowedExecutables     = [dotnet, git]
dotnet                 = isolation=true, workspace=true, environment=none
git                    = isolation=false, workspace=true, environment=git-hardened/v1
```

同时执行：

```bash
python tools/ci/validate_kubernetes_production_contract.py .
python -m unittest discover -s tools/ci/tests -p 'test_*.py'
```

任何以下现象都阻断 rollout：

- executable/capability 多出 `python`、`bash`、`pwsh` 等项，或 `dotnet` 新增 `publish`；
- `dotnet` isolation 被关闭，Git workspace containment 被关闭，required dangerous-argument deny 被删除；
- `EnvironmentPolicy` 变成未知值、Git 不再是 `git-hardened/v1`，或 API/shared ConfigMap 获得 Worker command policy；
- Worker 启动日志出现 command capability schema validation failure；
- Production 使用 Host backend 执行要求 isolation 的 `dotnet`。

运行时若出现“命令未获得声明式 capability 授权”“capability 要求隔离执行”“环境变量不符合命令 capability”或“参数包含越出允许工作区/链接跳转的路径”，先保全 Job、command envelope、deployment route 与低基数错误码，不要通过临时扩大 allowlist、关闭 containment、切换为任意 environment allow 或直接改数据库状态来恢复任务。策略变更必须经过代码审查、mutation test、版本化发布和旧 Job compatibility/replay 判断。

`git-hardened/v1` 会先创建并重验私有 `$TMPDIR/coding-agent-v3/git-environment`（Windows 为 `%TEMP%\coding-agent-v3\git-environment`），再为每个 Worker 进程创建 `<pid>-<process-start-utc-ticks-hex16>-<guid32>` root；每次 dispatch 重新核对 exact root entry set、空 HOME/hooks、config/attributes、canonical index/index-lock artifact 和 exact 环境字典。Unix namespace/parent/root/目录必须保持 exact `0700`、固定文件 exact `0600`；Windows profile 目录/固定文件 owner 必须保持为创建身份，protected DACL 只允许该身份、SYSTEM、Administrators 的 FullControl，本次命令选中的现存 index 还会通过文件句柄重验 owner/DACL。其他命令并发原子 rename/delete 的 canonical index/index-lock 只做名称、containment 和 regular/non-reparse 形状检查；这是为了避免合法 turnover 造成全局拒绝，不代表绕过选中 index 的 ACL 校验。正常进程退出会再次重验后 best-effort 非递归删除该 root；若结构、owner、mode 或 DACL 已漂移，清理会保留目录而不是冒险删除。

Worker 启动时会对当前版本 parent 做 fail-closed stale-root reaping：最多接受 256 个 canonical root；PID 不存在，或 PID 已复用且 start-time 不同，才判定为 stale；PID/start-time exact 当前或其他存活进程则保留，进程 metadata 因权限/平台错误不可判定也保留。reaper 只删除审核过的完整树或创建中断留下的已知结构子集，每个现存目录、固定文件和 index artifact 都先重验 containment、regular/non-reparse、exact mode 或 owner/protected DACL；删除按固定顺序、非递归执行，并对同身份并发 reaper 的短暂 sharing/delete race 做有界重试。只有明确 not-found 才算清理成功，access denied、ambiguous I/O、unexpected entry、malformed root name、root 超限、文件非空、ACL/mode/owner/type/reparse 漂移都保留证据并阻断启动。

告警包含 `policy parent contains an unexpected entry`、`exceeds its root limit`、`failed safe cleanup` 或 profile owner/DACL/mode drift 时：立即摘流该 Worker，保全 parent/root 名称、owner、ACL/mode、entry 清单和相关进程 PID/start time；不要改名后继续、不要递归删除、不要把目录“修好”后重跑 reaper。先证明对应 PID incarnation 已退出、没有 Git process/lock/SQL source mutation lease，再由代码所有者在维护窗口对明确 stale 的当前版本 root 做逐项处置。versioned namespace 故意不跨版本自动清理；旧版本目录必须按发布记录和旧 reader 合同单独审计。该 reaper 只在下一次同身份 Worker 启动时运行，不是持续 custody 服务，也未消除 profile path check 与 Git 随后按名称打开之间的 TOCTOU；真实 SIGKILL、宿主断电、temp volume 丢失、Kubernetes restart 与同 UID/管理员攻击仍按未完成生产 Gate 处理。

危险参数 deny 不是完整 sandbox。若命令涉及不可信 MSBuild 项目，仍按 Docker sandbox 事故处理：核对 exact image digest、daemon ID、mount/network/resource identity、capture artifact 和 reconciliation 状态。Host Git 仍不具备独立容器/VM 隔离，任何怀疑发生 hooks/config/env/path 绕过的情况都应暂停 Worker，而不是自动重试。

## 2. 状态、租约和恢复模型

### 2.1 Job Status 数值

| 数值 | 状态 | 含义 |
|---:|---|---|
| 0 | `Queued` | 等待 Worker 领取 |
| 1 | `Running` | 普通 Agent 执行中，必须持有 lease |
| 2 | `AwaitingApproval` | 等待人工批准/拒绝 |
| 3 | `Succeeded` | 已成功完成，包括批准完成 |
| 4 | `Failed` | 失败；可能包含 `recovery-required` |
| 5 | `Cancelled` | 已取消或审批拒绝完成 |
| 6 | `ApprovalIntegrating` | 批准副作用状态机执行中，必须持有 decision lease |
| 7 | `Rejecting` | 拒绝清理状态机执行中，必须持有 decision lease |

默认 lease 90 秒、heartbeat 20 秒、poll 500ms。领取、续租和保存以 SQL Server 数据库时间和 fencing token 为准。API 不持有执行 lease；只有 Worker 可以 claim 普通任务和 decision recovery。

旧 Worker 即使在网络分区后恢复，也不能用旧 fencing token 覆盖新 Worker 的结果。任何试图手工清空 LeaseOwner 或修改 FencingToken 的操作都会破坏这一保证。

### 2.2 审批 checkpoint

审批状态机阶段：

1. `Prepared`：decision intent 已持久化，尚未证明仓库集成；
2. `RepositoryIntegrated`：cherry-pick/仓库集成已确认，并记录 integration HEAD；
3. `WorkspaceCleaned`：临时 worktree、容器和沙箱资源已确认清理；
4. 最终写入 `approved` 或 `rejected`。

状态 6/7 的 Worker 崩溃后，由其他 Worker 在 lease 过期后接管。恢复逻辑必须使用 Git tree/ancestor 和审计信息证明副作用归属；不能证明时 fail-closed 为 `Failed` + `recovery-required`。

#### 2.2.1 Candidate-time retained branch v2

`AwaitingApproval` 发布前必须先把 retained branch 写入 durable retention ledger，并在 approval checkpoint 中冻结同一身份：`RetainedBranchContractVersion=2`、`RetainedBranchRetentionId`、`RetainedBranchCreatedAt`、`RetainedBranchExpiresAt`，以及 Run/RunAttempt/workspace/repository/source-lock/reference identity。后续批准、拒绝、`CommitOnly`、接管、重载或失败投影不得按 decision 时间重新计算创建时间、expiry 或 retention id。ledger 不可用、注册冲突、候选意图已过期、checkpoint 落盘失败或任一 identity 漂移，都必须在发布待审状态前 fail closed。

Reaper 在解析 repository、取得锁或调用 Git 前先核对完整冻结 tuple：

- v2 Job 仍为 `AwaitingApproval` 或 decision 仍为空：以 `approval-candidate-expired` 进入 manual recovery，不访问 Git，不自动删 branch；
- v2 decision 为 `recovery-required`：以 `approval-recovery-required` 进入 manual recovery，不访问 Git，不自动删 branch；
- 只有 durable `approved` 或 `rejected` 才能继续正常删除对账；其他 decision、缺字段或 contract version 均为 integrity incident；
- legacy v1 必须显式为 version 1，并以 durable `DecisionStartedAt` 作为 ledger creation identity；不得把缺字段 legacy snapshot 猜成 v2。

若执行失败需要 manual recovery，终态投影只可把尚未决定的 v2 checkpoint 标为 `recovery-required`；已经 durable 的 `approved`/`rejected` 不得覆盖。值班处置时冻结自动删除，关联读取 Job snapshot、approval checkpoint 和 retention ledger，逐字段核对 retention id、created/expiry、RunAttempt、workspace、repository/source-lock 与 reference name。未能证明 branch 副作用和 ledger 所有权前，不得手工删除 ref、改 decision、重发批准/拒绝或把状态改回 `AwaitingApproval`；恢复只能走受审 recovery 流程，并保留 SQL、Git object/ancestor、lease/fencing 和审计证据。

### 2.3 Conversation 状态

生产 Conversation 权威状态位于 SQL Server `agent.AgentConversationEntries`。API 与 Worker 共用 SQL provider；多进程写同一 `ConversationId` 由 `SERIALIZABLE` 事务和主键范围锁串行分配 Sequence。每条编排消息还携带稳定 `EntryId`，`(ConversationId, EntryId)` 唯一索引使接管重放返回原 Sequence/Timestamp；同一 EntryId 的 RunId/type/role/recipient/content 漂移会 fail closed。不再依赖 ClientIP 粘性、进程锁、文件 rename 或 API PVC。

Conversation SQL payload 使用 UTF-8 byte budget：默认 `AgentConversations__MaxContentUtf8Bytes=2000000`、`MaxPayloadUtf8Bytes=8000000`、`MaxReadBatchPayloadUtf8Bytes=32000000`，可配置硬上限分别为 `8000000`、`32000000`、`64000000` bytes，且必须保持 content ≤ payload ≤ batch。读取查询必须把 `DATALENGTH(Payload)` 放在 `Payload` 前，并使用 `SequentialAccess | SingleResult`；在任何 `GetString` 前先检查单项和累计 batch cap，物化后再核对精确 UTF-8 byte count。越界、非法 UTF-16、声明长度/实际长度漂移都按 fail-closed 数据事故处理，不得通过临时扩大上限掩盖。

Prompt admission 同样是生产资源边界：`MaxParallelism * MaxDeveloperCandidateCount <= 32`、`MaxParallelism * ReviewerFanOut <= 32`，且 effective holder 数乘 effective maximum prompt 不得超过 `64,000,000` characters。Planner、Developer、PatchJudge、Reviewer 共用进程级 weighted FIFO gate；`MaxConversationPromptCharacters` 默认 `120000`，`MaxPatchJudgeInputCharacters` 默认 `500000`。启动因这些乘积或预算越界而失败时，不得通过运行期 clamp、拆分私有 gate 或绕过启动校验恢复流量。

值班时把以下情况视为数据一致性事故：

- Sequence 不从 1 连续递增、出现缺口，或主键/列定义与 migration 不一致；
- 同一 `(ConversationId, EntryId)` 出现多行、稳定 EntryId 重放分配了新 Sequence，或唯一索引定义漂移；
- Payload JSON 无法反序列化，或其中 Id、ConversationId、Sequence、Timestamp 与关系列不一致；
- SQL deadlock/超时持续发生，导致 Conversation 写入错误率或延迟升高；
- 应用配置意外回退到 `AgentConversations__Provider=File`。

出现后先暂停该 Conversation 的写入和相关 Worker job，保全 SQL 备份、阻塞图、应用日志和相关 JobId；不要手工插入、更新、删除或重排 Conversation 行。生产运行时身份没有 `UPDATE/DELETE/ALTER` 权限。

### 2.4 Action Journal 状态

Production 必须配置 `AgentJournal__Provider=SqlServer`。RunAttempt、NodeExecution、ActionOperation 当前状态与 append-only ActionOperation Event 位于 SQL；宿主启动只校验 schema 和权限，不会自动迁移。generic child mutation SQL 必须沿 entity→RunAttempt→Job 真实归属链，在同一 `UPDLOCK/HOLDLOCK` 边界要求父 `RunAttempt=Running` 和当前 Job lease/fence/数据库时间未过期；终态父运行即使被新 Worker 取得合法更高 fence，也不能再 prepare/transition child 或 append event。schema 缺失、列/索引漂移或 Event 表出现 `UPDATE/DELETE` 权限时，API/Worker 必须 fail closed。

状态编码：

- RunAttempt：`0 Running`、`1 Succeeded`、`2 Failed`、`3 ManualRecovery`、`4 Cancelled`；
- NodeExecution：`0 Prepared`、`1 Running`、`2 Verified`、`3 Failed`、`4 ManualRecovery`、`5 Cancelled`；
- ActionOperation：`0 Prepared`、`1 Dispatched`、`2 Observed`、`3 Verified`、`4 Failed`、`5 ManualRecovery`；
- LlmOperation：`0 Prepared`、`1 Dispatched`、`2 RawObserved`、`3 Verified`、`4 Failed`、`5 ManualRecovery`；
- LlmDispatchAttempt：`0 Authorized`、`1 RawObserved`、`2 Accepted`、`3 Rejected`、`4 DefinitiveFailure`、`5 Indeterminate`。

Planner durable LLM 的预算冻结、授权计数和 DispatchAttempt 插入必须在同一个 `SERIALIZABLE` 事务中完成，并受当前 Job lease/fence 与 Running RunAttempt 约束。provider 返回后先写 raw response/hash，再解析和接受；授权后的预算不退款。`Verified`/`RawObserved` 可在路由发现与 API Key 读取前恢复，`Authorized`/`Indeterminate` 不得自动重发。该实现不承诺 provider 物理 exactly-once。

Developer 候选 restore/build/test 使用稳定逻辑 workspace incarnation 和 round-scoped command node。随机物理 session/mount path 不能作为恢复身份；Docker-backed fixed dotnet command 以 `command://{OperationId}`、`command-execution/docker/v5`、deterministic container/cache/result-volume identity 对账。Running 只做有界轮询且不重发；Exited/dead 只从 result volume 读取并验证 `codingagent-command-capture/v1` manifest/stdout/stderr，验证通过后返回 Completed logical result，逻辑非零 exit 是可验证的 Failed result。Docker daemon logs 永远只用于有界运维诊断，绝不作为 authoritative receipt。`capture-supervisor-*`、artifact 缺失/篡改/不可读、NotFound、exact mount/environment/network/container identity drift 或持续 unavailable 必须进入 `ManualRecovery`，不能把“新目录”或“容器不存在”当作未执行证明。Verified receipt 后才允许删除 container/result volume；workspace cleanup 只清理 identity 验证通过的同 instance/workspace orphan result volumes。Host backend 不支持外部 reconciliation。

只有 `Verified` ActionOperation/LlmOperation 的输出可以供下游使用。`ManualRecovery` 表示系统无法安全证明外部副作用是否发生或属于哪次派发；它不是普通可重试失败。不得通过直接更新当前行、删除 Event 或重新派发来“修复”。先冻结相关 Job，保全 provider request ID、命令/进程证据、SQL Event、lease/fencing token 与 Worker 日志，再由代码所有者和运维共同裁决。

### 2.5 Job 事件加载、分页与 retention

生产 SQL Job Store 启动时只投影非终态 Job，并为每个活动 Job 读取最近 `AgentJobs__MaxEventsPerJob` 条事件。`MaxEventsPerJob` 默认 5000、允许 100 到 100000，仅是进程内 snapshot/启动恢复投影上限；它不删除或归档 `agent.AgentJobEvents`。若启动内存或时延异常，先检查非终态 Job 数量、每 Job 最近事件量、SQL page/read latency 和执行计划，不要通过直接删 Event 或下调缓存参数伪装 durable retention。

SSE 通过存储层 `LoadEventPageAsync` 按 Sequence 升序分页，`AgentJobs__EventReadBatchSize` 默认 250、允许 1 到 5000。Controller 连续排空已有页，空页时才轮询；客户端优先使用标准 `Last-Event-ID`，也可显式使用 query `after`，二者同时存在时 `after` 优先。非法、负数或多值 cursor 应在任何 Job/Event 读取前返回 `400`。终态 Job 会在最后一页后的空页关闭连接；已准入 Job 若从权威存储消失，空页后的 snapshot miss 立即以 `job_missing` 关闭，不再发送 heartbeat 或无限轮询。

每条 stream 的 cancellation token 同时链接 request abort 与 `.NET Host ApplicationStopping`。停机时必须取消 event page、snapshot、response write/flush 和 300ms poll delay；响应未开始时 best-effort 返回 `503`、configured `Retry-After`、`Agent event stream service is stopping`、`event_stream_stopping`、`retryable=true`，客户端并发断开导致的 cancellation/IO/disposed-stream 只作为预期 drain 竞态收敛。响应已开始时不得尝试改写 JSON 错误，而是关闭连接并依赖 durable cursor 恢复。

每个 API 副本使用独立 named concurrency limiter `job-events`。`AgentJobs__MaxConcurrentEventStreams` 默认 64、允许 1 到 4096，所有 API Key 共用，普通 API 不占 permit，等待队列固定为 0；耗尽时返回 `429`、固定 title `Job event stream capacity exhausted` 和 `AgentJobs__EventStreamRetryAfterSeconds`（默认 1、允许 1 到 60）。轮换 Key 不能绕过预算；global/Operator fixed-window denial 仍返回各自完整窗口，不能被误分类为 stream capacity。该预算不是跨 Pod 全局配额，变更副本数或单副本上限前必须按 `replicas × limit` 重新核对 Kestrel、HTTP/2、Ingress/LB 与 SQL poll 容量。

OTLP 必须接收启动投影指标 `coding_agent.job_store.startup_projection.duration`、`.jobs`、`.events`、`.errors`，事件分页指标 `coding_agent.job_events.page_read.duration`、`.size`、`.errors`，以及无动态标签的 `coding_agent.job_events.streams.active`、`.rejected`。`coding_agent.job_events.streams.closed{outcome}` 的 outcome 只允许 `application_stopping|client_cancelled|error|job_missing|terminal`；不得加入 JobId、API Key、cursor、sourceIdentity、路径、Prompt、源码或异常消息。其他 event-store 指标只能使用已定义的低基数 `outcome=success|error|cancelled` 标签或不带标签。正常客户端取消只计 cancelled latency，不增加 page-read error；SSE page read 不创建逐轮询 Activity，以免空轮询形成 trace 风暴。active 长时间接近上限、rejected 增长或 closed outcome 异常偏移时，先检查客户端重复 tab、404 stale Job、断线重连风暴、edge idle timeout、Pod drain、连接分配和 SQL latency；不得通过 Key 轮换、启用 limiter 队列或直接提高上限消除告警。

告警阈值应先以容量测试和正常部署基线校准：任一 startup projection error 立即告警；startup duration、活动 Job 数或最近 Event 数持续越过批准基线时调查未终态积压和 SQL 计划；page read error 持续增加或 p95/p99 duration 越过 SLO 时检查 SQL/网络/权限；page size 长期贴近 `EventReadBatchSize` 且连接持续追赶时评估生产者速率、客户端消费和分页容量。不要把高 page size 本身误判为数据丢失，也不要用删除 Event 消除告警。

当前 SQL Event 是 append-only，应用没有自动 retention/删除。`CodingAgent.EventArchive` 已提供加密 manifest/segment 和只读语义 verifier v1，但不写 restore、也不删除 source；写入恢复由独立 `CodingAgent.EventArchiveRestore` 在全新 File 目录或 marker-bound 空 SQL 隔离库执行。容量治理仍必须由受控离线流程完成，至少包含：保留期和法律/审计要求、真实 SQL 一致性边界、不可变复制、批次和锁/log 预算、隔离恢复、semantic compare、删除审批/审计以及回滚方案。任何物理删除前先在隔离环境恢复并验证 SSE/审计依赖；不得把 journal 真相源与公共 `AgentJobEvents` 混为同一保留策略。

#### 2.5.1 只读 Event Store 容量基线

上线或变更 `AgentJobEvents` schema/index、`MaxEventsPerJob`、`EventReadBatchSize`、SQL 规格、网络拓扑前，必须在批准的隔离恢复库、只读副本或专用 benchmark 库运行 `CodingAgent.EventBenchmarks --provider sqlserver`。连接串只从临时环境变量读取；临时 SQL 身份只授予读取所需对象的 `SELECT`，不得授予 DML/DDL。`--timeout-seconds` 只约束工具自己的 SQL 数据集聚合查询，startup projection/page read 仍走正式 store 路径。

正式 Gate 必须使用 `coding-agent-event-benchmark-policy/v1` strict policy，并同时传入独立审批的 exact bytes lowercase SHA-256 与 no-replace `--output`。Policy 必须固定 measured/warmup trials、page size、startup projection cap、最小 dataset/sample 及 startup/page p95/p99、full replay p95 和 events/s；不得在候选执行时从同一个可变 policy 临时计算 digest 后自我批准。每次进程还必须设置明确的 `--max-total-replay-events` 与 `--max-total-page-reads`，预估或运行时超限均按读取失败处理。

每组至少保存 3 次独立进程运行的 `coding-agent-event-benchmark/v2` JSON，同时保存报告 SHA-256、policy SHA-256、应用 digest、schema 版本、SQL 版本/规格、数据快照时间、网络位置和并发负载，并由变更单关联；不要把这些部署标识或连接串写进报告。除退出码 0 外，报告必须满足 `provider=SqlServer`、`integrity.isClean=true`、`stability.isStable=true`、`acceptance.evaluated=true`、`acceptance.passed=true`、policy digest 精确匹配且 `failedChecks=[]`。退出码 2/3/4/5、报告缺失/可覆盖、哈希不符、样本不足、Sequence/cursor/count 异常或敏感字段泄漏都阻断上线。

详细命令、报告口径与限制见 [`event-store-benchmark.md`](event-store-benchmark.md)。File provider 只能生成 advisory report，不能替代真实 SQL 查询计划、锁竞争、persist latency、reserved pages/index/log 增长、长时间 soak 和故障恢复验收。
#### 2.5.2 脱敏 Trajectory 证据

变更、事故复盘或版本化评测需要导出执行时间线时，使用 `CodingAgent.TrajectoryExport`，不要复制 SQL Payload、Job snapshot、Prompt、模型响应、Patch 或命令输出。生产 SQL 模式只从临时环境变量读取连接串，并使用 SELECT-only 身份；`ApplicationIntent=ReadOnly` 只是路由提示，不是权限边界。File provider 输出必须位于 Job Store 之外，已有 artifact 默认不得覆盖。

批准的 `coding-agent-trajectory/v1` 必须同时使用 `coding-agent-trajectory-redaction/v1`，且 `integrity.isClean=true`、`insufficientSample=false`、`nonTerminalSource=false`、`truncated=false`。保存 JSON、SHA-256、工具/应用 digest、schema/redaction policy、数据快照时间和变更单关联；JobId 与源环境映射只保存在权限更严格的工单系统中。另用独立规则扫描 identifier、Task/Prompt/Message、路径/sourceIdentity、源码/Patch、命令/输出、failure text、Commit SHA、连接串和 Secret。退出码 3/4、哈希不符、未知合同或任一敏感命中都阻断批准。

详细字段、命令、退出码与限制见 [`trajectory-export.md`](trajectory-export.md)。该 artifact 是 metadata-only 审计证据，不是可执行 replay、Job/Event 备份或恢复原始 Prompt/源码的渠道；File 样例不替代真实 SQL、多节点 fencing 与故障注入验收。

#### 2.5.3 Event Retention 只读候选计划

任何归档、TTL 或删除实现进入设计审批前，先运行 `CodingAgent.EventRetention`。未设置 `--binding-key-env` 时生成 aggregate-only `coding-agent-event-retention-plan/v1`；生产审批优先显式生成 `/v2`，用独立 32-byte keyed HMAC 绑定 candidate set，但 artifact 不公开 Job ID。SQL 模式只从临时环境变量读取连接串，使用 SELECT-only 身份；`ApplicationIntent=ReadOnly` 不能替代数据库权限。候选仅包括 cutoff 之前的 Succeeded/Failed/Cancelled Job；SQL 使用 `AgentJobs.UpdatedAt`，File 使用 `Job.CompletedAt`，二者不能直接视为同一候选集合。

计划必须满足 `readOnly=true`、`destructiveActionsEnabled=false`、`integrity.isClean=true`、`integrity.insufficientSample=false` 和 `sourceChangedDuringPlan=false`。保存 JSON、SHA-256、应用/工具 digest、schema/SQL 版本、数据快照时间、cutoff、实际执行计划、logical reads、spill/锁等待和变更单关联；v2 还要在外部受控 inventory 记录 binding keyId、KMS/HSM version、custody 与 rotation，不记录 key。独立扫描确认没有源 identifier、Prompt/Message、路径/sourceIdentity、Payload、源码、命令输出或 Secret。退出码 3/4、空候选、截断、源变化、哈希不符或隐私命中均阻断归档审批。

详细合同见 [`event-retention-plan.md`](event-retention-plan.md)。该计划不是归档 manifest，也不能授权 DELETE。File 基线 `artifacts/event-retention/file-plan-2026-08-17.json` 仅验证 CLI/隐私/完整性合同；真实 SQL 计划、锁预算和一致性仍需单独验收。

#### 2.5.4 Event Archive v1

`CodingAgent.EventArchive create` 只能在 clean、近期且 cutoff 完全相同的 retention plan 上运行。v1 继续 aggregate-only 兼容；v2 必须用 `--binding-key-env` 提供与 plan 相同且独立于 archive key 的 32-byte key，并且当前禁止 `--from-utc`。生产 SQL 模式使用独立 SELECT-only identity，连接串、archive key 和可选 binding key 只从环境变量注入；命令行中的 direct/inline `--connection-string`、`--key`、`--binding-key` 被拒绝且不得回显值。verify 不再静默接受 connection/binding/source/plan 等 create-only 参数。`HAS_PERMS_BY_NAME` 只检查两张目标表的 SELECT 与 INSERT/UPDATE/DELETE，不足以证明没有 DDL、EXECUTE、impersonation 或间接写权限，仍需人工权限审计。

create 使用 source 双 discovery + 双完整内容读取、每 Job gzip + AES-256-GCM、派生 HMAC、manifest 最后写和同父目录发布，随后立即运行 read-only verifier。对 immutable copy 或独立验证副本运行 `verify --evidence <new-detached.json>`；evidence 必须位于 archive tree 外、默认不覆盖，clean 才写入，并绑定 manifest/content-tree digest、完整 counters 和 verifier artifact SHA-256。生产应通过 `--evidence-key-env` 注入与 archive/binding key 都不同的 32-byte key；direct/inline evidence key 被拒绝。

完成 copy 上的 full verify 后，无 archive key 的 custody/control-plane 可运行 `verify-evidence --archive <copy> --evidence <detached.json> --evidence-key-env <name> --json`。默认 trust root 是当前运行中 verifier artifact 的 exact identity；跨版本保留期必须额外提供 `--verifier-policy <reviewed.json> --verifier-policy-sha256 <approved-uppercase-hex>`。policy 最长 366 天，只能列当前 reader 支持的 schema，verifier assembly/version/file/digest 必须逐字段匹配；policy 过期、digest 漂移、unknown schema 或 unlisted verifier 均退出 3。该命令要求 authenticated evidence，严格核对其 clean/read-only report，并对当前 manifest + segment 精确集合执行两遍有界 content-tree 读取；copy drift、额外 entry、reparse、缺/错 evidence key 或未认证 evidence 都 fail closed。它明确拒绝 archive `--key-env`、source/plan/connection/binding/cutoff 参数，只读 archive/evidence/policy，不解密 payload，也不能替代前置 full verify。值班必须保留 `/v2` check JSON/退出码、manifest SHA-256、detached evidence 与 policy SHA-256、工具 digest、plan SHA-256、archive/evidence `keyId` 对应的外部 KMS version、object version/retention lock、source snapshot/一致性方式和工单。退出码 2/3/4、full verify 非 clean、evidence 缺失/未认证、compatibility 非 satisfied、`verify-evidence` 非 clean 或 content-tree/object version 不一致均隔离 artifact 并阻断恢复/删除。HMAC/policy digest pin 不是公开签名，也不替代 WORM、transparency、isolated restore 或 semantic compare。

v1 verifier 证明当前 archive key/reader 下可认证、可解密、可解析以及 Job/Event sequence、status、timestamp 和 aggregate 一致；它不写 restore。plan v1 只绑定 aggregate artifact；plan v2 可检测 aggregate 相同的 Job 成员替换，但不绑定 payload bytes，也不关闭 plan/archive 间 ABA 或 SQL 非 snapshot 风险。Windows archive 根 ACL、父目录 fsync、单 Job 数倍内存峰值、SQL 非 snapshot transaction 和 manifest metadata 泄漏都必须在变更单中接受或缓解。完整命令、退出码、schema 和 delete 前 Gate 见 [`event-archive.md`](event-archive.md)。

#### 2.5.5 Immutable storage custody receipt

full verify + authenticated evidence + `verify-evidence` clean 后，由独立 storage control-plane 使用真实 provider API 读取 object version、ETag、checksum/content length、retention mode、retain-until、lock/legal-hold 与调用身份。控制面必须把原始 locator/account/observer identity 先 SHA-256，再生成 `coding-agent-event-archive-storage-observation/v1`；随后保存 observation 原始 bytes 的 SHA-256，并在无 archive key 的主机上运行 `record-custody`。命令要求 compliance/external-WORM lock、未来 retention floor、fresh observation、authenticated-provider-API 标记和独立 custody HMAC key，输出 archive tree 外、不覆盖的 `coding-agent-event-archive-custody-receipt/v1`。

值班复验使用相同 archive/evidence/observation/receipt 与显式 bounds 运行 `verify-custody`，保存 `coding-agent-event-archive-custody-receipt-check/v1`、退出码、工具 artifact digest、evidence/observation/receipt SHA-256、四类 keyId 对应的外部 KMS version、object version 与工单。receipt/evidence/observation/archive 任一漂移、retention/freshness 失败、错 key、recorder identity 变化或 check 非 clean 都隔离该批次。`record-custody`/`verify-custody` 不调用云 API；若 control-plane observation 不是来自真实、已认证且审计保留的 provider API，本 receipt 没有生产意义。

当前 receipt recorder 必须是 exact current artifact。升级前冻结 custody 入口并排空在途 record/verify；升级中不得让新旧版本并行背书同一 receipt；升级后若需要续签，使用新 receipt 路径并保留旧 receipt/observation，不覆盖历史。HMAC/digest pin 不等于公开签名或 transparency，仍需真实 WORM/object-lock 演练、KMS/HSM custody、isolated restore 和 semantic compare。

#### 2.5.6 Event Archive 隔离恢复与 evidence recovery

只从受保护 production publication 取得 `event-archive-restore`，先执行 GitHub attestation 消费验证，再核对 `validation-report.json`、canonical SQL checksum、published help、exact first-party closure，以及 `coding_agent_event_archive_restore` / `coding_agent_event_archive_restore_recovery` 两个 role 的最小 GRANT 与有效 DENY 合同。SQL payload 中出现不存在的 database-wide `IMPERSONATE ANY USER` token 必须拒绝；不能把不可执行的 DENY 当作安全边界。artifact validator、synthetic DSSE/trust bundle 和 workflow 静态测试不证明真实 OIDC、observer、Kubernetes enforcement、SQL、KMS/WORM、HA 或 RTO/RPO。

正常 restore 使用独立 operations runner、用途隔离的 archive/evidence key、strict detached runtime-policy expectation、组织 key 签署的 short-lived runtime observation 和全新目标。SQL 必须预创建两个不同 login/user：写入身份只属于 `coding_agent_event_archive_restore`，evidence recovery 身份只属于 `coding_agent_event_archive_restore_recovery`；除 `public` 外两者不得属于其他 database role。后者只拥有 marker/Jobs/Events SELECT；`ApplicationIntent=ReadOnly` 只是路由意图，不能替代 GRANT/DENY、角色继承审计和 executable preflight。运行前确认 EngineEdition 受支持、`ORIGINAL_LOGIN()` 未被 impersonate，并审计 nested/public role、column-level grant、database/schema covering capability、agent procedure `EXECUTE`、`USER::principal` impersonation及 SQL Server/Managed Instance specific LOGIN impersonation。受保护 CI 中 `CODING_AGENT_REQUIRE_SQL_TESTS=true` 的 SQL restore/recovery 测试必须零 skip。

`coding-agent-event-archive-restore-runtime-policy/v1` 必须由外部受信控制面生成并审批，绑定 exact image/tool/sandbox/environment/egress/workload-identity/policy-attestation 大写 SHA-256。bundle 最大 64 KiB，必须是 detached regular non-reparse UTF-8/LF file，并与 archive/target/receipt/evidence/observation/trust-bundle 隔离。该 bundle 是 expectation，不是 runtime observation。

独立 observer 必须生成 `application/vnd.in-toto+json` DSSE envelope：payload 为 in-toto Statement v1，predicate schema 为 `coding-agent-event-archive-restore-runtime-observation/v1`，签名算法为 ECDSA P-256/SHA-256 P1363。trust bundle raw bytes 必须匹配受保护发布输入给出的 lowercase SHA-256；observation 与 bundle sequence floor 必须来自外部不可回滚 high-watermark。key/observation revoke、有效期、policy exact binding与十项 checks 任一失败都拒绝。restore/recovery 必须同时传 policy、DSSE、trust bundle、digest pin 和两个 sequence floor；direct 对 policy/observation 各三次、recovery 各两次完整读取且 raw bytes 必须稳定。

restore 在 commit 前写 `<evidence>.prepared.json` authenticated v3 receipt，但它**从来不是成功信号**。commit/publish 后工具重新打开 committed target 做独立 count/semantic readback，成功且 policy/observation 第三遍验证稳定后才发布 evidence `/v4`。若退出码 4 且 final evidence 缺失，按“target 可能已成功”处置：

1. 冻结 runner，确认 evidence 路径不存在；保全 archive、target、v3 prepared receipt、原 restore runtime-policy、DSSE envelope 与 trust bundle，分别记录 raw hash/object version/数据库 snapshot identity；
2. 同时保存 trust-bundle pinned digest、observation ID/sequence、bundle sequence、signing key ID、key/observation revoke 与 validity state、外部 high-watermark、observer identity/source-document hash；不得从待验证 artifact 自己重建 pin 或 sequence floor；
3. 不向非空目标重跑 restore，不复用 receipt，不手工删部分 row；要重演只能经审批销毁整个隔离目标并使用新 marker/receipt/evidence path；legacy receipt v1/v2 仅可只读验证，不能用于新的 recovery；
4. 若保留 target，SQL 切换到独立 SELECT-only recovery identity，用经审批的 current recovery policy/observation 运行 `recover-evidence`；任一 archive/receipt/target/policy/DSSE/trust-bundle drift、sequence rollback、身份/权限或 semantic mismatch 都必须失败且不发布 evidence；
5. recovery 前后复核 archive/target/receipt/policy/DSSE/trust-bundle raw bytes 未变化，再运行 `verify-evidence`，要求 v4 evidence、schema-matched v3 sibling receipt、authentication/publication clean，以及 `RuntimePolicyRequired=true`、`RuntimePolicyValid=true`、`RuntimeObservationRequired=true`、`RuntimeObservationValid=true`；
6. 保存命令/退出码、工具与 artifact digest、archive/receipt/evidence/policy/DSSE/trust-bundle hash、observation/key/bundle identity、sequence floors、target locator/marker、SQL identity/role audit、UTC/actor/ticket。

`recovered-post-commit-readback` v4 evidence 顶层保留 receipt 中原 restore policy/observation，publication 记录当前 recovery policy/observation且允许不同；policy/observation 均必须为 passes=2/stable=true。它只证明 recovery readback 时当前 authenticated archive、receipt、target 与声明的 bindings exact match。它不证明原始 commit 时间、commit 到 recovery 之间没有 mutation，不把 receipt、commit、readback 与 evidence publication 变成单一原子事务，也不独立证明 observer 正确读取 Kubernetes 或集群实际 enforcement。历史 `verify-evidence` 不重新读取原 DSSE/trust bundle，也不查询当前集群。完整命令、schema 和限制见 [`event-archive.md`](event-archive.md)。

### 2.5.1 SQL durable terminal projection cache

- `_jobs` 是活动执行/短期读取 projection，不是历史事实库。SQL terminal row 通过 `LoadJobAsync`/event paging 按需读取；startup、store read、replay、decision/cancellation/authority reconcile 和成功释放 lease 的 terminal commit 会精确驱逐同一个无 lease state。
- exact key/value remove 只删除被检查的实例；如果并发 claim 已用新的 fenced `ManagedJob` 替换，旧路径不得删除 replacement。File/local provider 不驱逐历史终态。
- 带 lease terminal 表示 fenced commit 仍可能未收敛，必须保留并由 GET 重读 SQL authority。网络失败/超时导致 commit 结果未知时不得手工清 cache、重发或改 SQL lease。
- `SaveLeasedAsync=false` 是明确 fence rejection：loser projection 在清 lease 前移除；任何残留 `LeaseLost` state 的 freshness 选择必须让 durable refresh 获胜，即使 loser 的 sequence 更高。
- `coding_agent.job_cache.terminal_evictions{reason}` 固定 reason：`persisted|store-read|replay|startup-projection|decision-reconcile|cancellation-reconcile|authority-reconcile|lease-rejected`。标签不得增加 JobId、路径、cursor、Prompt 或请求内容。

### 2.6 SourceMutationLock 稳定身份

Production Worker 必须为 `SourceMutationLock__IdentityMode=Explicit`。每个 Job 的 `sourceIdentity` 应由受信控制面按 `tenant + storage backend + repository/workspace ID` 生成并在入队前校验授权；Worker 本地 mount path 不是跨节点身份。原值不是 Secret，可能存在于 Job Payload、审批 checkpoint 和备份中，不得包含凭据或个人信息。

Production Worker 还必须设置 `SourceMutationLock__RequireGitWorktreeCustody=true`，`SourceMutationLock__GitWorktreeCustodyAcquireTimeoutSeconds` 必须为 `1..300` 秒；关闭、缺失、越界或 Git tool 不支持都应使启动/readiness 或执行 fail closed。custody 在 source mutation lease 之上持有 Git-native `index.lock` 长事务和 prepared `HEAD.lock` 事务：patch、validation、rollback、commit-object 期间两个 guard 均保持；reference CAS 前只释放 HEAD guard、index guard 不释放，CAS 后立即按 frozen target 重获并验证 HEAD guard。

Shared production ConfigMap 必须同时固定 `SourceMutationLock__SqlAcquireTimeoutSeconds="30"` 与 `SourceMutationLock__SqlCleanupTimeoutSeconds="15"`；前者合法范围 `1..300`，后者合法范围 `1..120`，`-1` acquire 或无界 cleanup 均禁止上线。cleanup timeout 是 monitor、command gate、release 和 session disposal 共用的一个总 custody window，不得按阶段重置。ADO command timeout 在 server-side lock timeout 之外只保留有限 safety margin，不能被设置成无限值。acquire receipt 必须精确为 `LockResult Int32, LockMode String`，probe 必须精确为 `LockMode String`，release 再次返回两列；三者都只能有一个 result set、一行、非 NULL 值和 exact ordinal 列名/类型。acquire 只接受文档化 success `0/1` 且 exact `Exclusive`，probe 也必须 exact `Exclusive`；release 只接受 `0` 且 exact `NoLock`。未知正返回值、大小写/空格漂移、额外列/行/result set 都按 protocol drift fail closed。显式 release 报错后仍必须关闭持锁 non-pooled SQL session；值班人员不得因应用错误而保持该 session 或人工改写 receipt。

Production API 必须设置 `AgentApi__RequireApiKey=true` 和 `SourceMutationLock__RequireSignedBindings=true`，并验证 `X-Agent-Source-Binding-Signature: v1=<64 hex>`。每个 Agent API credential 都必须是完整 `{ApiKey, CredentialIdSha256, TenantIdSha256, PrincipalIdSha256, Scopes[]}` tuple；Key 为 32–4096 UTF-8 bytes 的单一 header value，三个 digest 为 canonical lowercase SHA-256，自定义 header 名不得为 `Authorization`。Production 拒绝 legacy `AgentApi__ApiKey`/`AgentApi__ApiKeys__*`、半元组、重复 Key/credential ID 和空 scope。resolver 在启动时冻结 tuple 并对每个请求只解析一次：重复 header、逗号合并值、同时提供自定义 header 与 Bearer 都返回 `401`；运行期 options/header mutation 不能令 limiter、owner 与 scope 分叉。同 owner current/next Key 使用相同非明文 principal rate-limit partition，缺失/错误 Key 共享直接 remote endpoint fallback；`/health/*` 不认证且绕过 limiter。Job/Conversation/幂等空间只按服务端 tuple owner 隔离，跨 owner 与不存在统一 `404`，scope 不足为 canonical `403`。浏览器只发送原始 Key，不发送 tenant/principal claim。source-binding HMAC 仍独立负责源码映射授权；HMAC Key 只能存在于受信控制面和 `coding-agent-api-secrets`，Worker、普通调用方、日志、Event、Job Payload、trace/metric label 与工单中都不得出现 Key、Key digest、principal partition 或签名。

以下情况按源码并发安全事故处理：

- 同一源码对象在不同 Job、Worker 或审批恢复中出现不同 `sourceIdentity`；
- 两个租户/存储对象复用了同一 identity；
- 生产 Worker 以 `Path` 模式启动，或 Explicit Job 缺少 identity；
- v1 Path Worker 与 v2 Explicit Worker 同时运行；
- 旧 `AwaitingApproval` checkpoint 缺少 `SourceLockIdentity` 却尝试恢复；
- 生产提交缺少/伪造 binding signature，或同一签名被尝试重绑定到其他 path/identity；
- Worker Pod 出现 `SourceMutationLock__BindingSigningKeys__*` 环境变量或 source-binding Secret 引用。

发现后立即冻结新提交并把 Worker 缩到 0，保全 Job Payload、checkpoint、SQL lease/fence、仓库 HEAD/reflog 和控制面映射记录。先证明没有并发 Git 副作用，再修复映射或隔离旧 checkpoint；不要通过手工修改 SQL Payload 为任务“补 identity”。

## 3. 日常监控和告警

最低告警集：

| 信号 | 建议条件 | 处理入口 |
|---|---|---|
| API ready | ready API 少于 1，或 2 副本长期只剩 1 | SQL/配置/入口排障 |
| Readiness aggregate retained execution | `coding_agent.readiness.executions.abandoned_retained > 0` 持续，或 `executions.active=1` 长期不结算 | 按 4.2.2 逐 `service.instance.id` 摘流，保全各 check/SQL/trace/metric/probe 证据，一次只重启一个 Pod；不要扩大 timeout 或并发 probe |
| Worker ready | Worker ready 为 0 | Worker 配置、SQL、deployment-route target、Developer cleanup、Docker daemon identity；再检查 image/model synthetic |
| Submission admission retained refresh | `coding_agent.submission_admission.refreshes.abandoned_retained > 0` 持续，或 `active=1` 长期不结算 | 按 4.2.1 逐 `service.instance.id` 摘流、保全 SQL/trace/metric 证据并有序重启；不要并行 refresh 或只清仪表盘 |
| Role violation | API 出现 job claim/Git/Docker；Worker 返回业务 API | 立即阻断发布/回滚 |
| Queue depth | 持续增长或接近 `MaxQueueDepth=100` | Worker、模型、Docker、配额 |
| Local create admission drift | `coding_agent.job_submission.local_admission_unavailable` 持续增长（仅 File/local） | 按 4.2.4 核对 coordinated reservation、queued cancellation、startup recovery；Production 出现该指标应先确认是否错误回退到 File provider |
| Retry attempt budget | `coding_agent.job_retry.attempt_limit_rejections` 任意持续增长 | 按 4.2.3 核对调用方 retry policy、lineage tail、有效配置与多 Pod 配置一致性；不要自动提高上限 |
| Lease overdue | 过期超过 2 个 poll 周期仍未接管 | SQL/Worker 排障 |
| Worker drain | `coding_agent.worker.draining` 持续超过配置 drain + `ShutdownFinalizationReserveSeconds`，或 active_jobs 在 drain 后不下降 | 停机排空与 lease 排障 |
| Forced drain | `coding_agent.worker.drain.forced` 任意增长 | 核对 run requeue、decision recovery、终止预算与长副作用 |
| Decision stuck | 状态 6/7 超过 2 个 lease 周期 | 审批恢复流程 |
| Manual recovery | `approval.manual-recovery-required` 或 decision=`recovery-required` | 人工仓库核对 |
| Route target admission | `coding_agent.worker.deployment_route_admission.checks{outcome=mismatch|unavailable}` 或 `coding_agent.worker.runtime_admission.denied{reason=deployment-route-target-*}` 持续增长 | 停止发布/扩容；核对 immutable route、target配置和镜像内 executable bytes，禁止输出 path/digest或直接改 pin追随 actual |
| Docker claim admission | `coding_agent.worker.runtime_admission.denied` 的 Docker reason 持续增长 | 先看低基数 worker.kind/reason；检查 expected daemon pin、mTLS endpoint、timeout 和 daemon 可用性 |
| Docker operation admission | `coding_agent.docker.runtime_operation_admission.denied` 任意持续增长，尤其 `command-dispatch` 或 cleanup | 按低基数 operation/reason 定位；确认实际 Docker runner 未被调用，并检查 endpoint drift、daemon restart 和 pin mismatch |
| Command process settlement | `termination-unconfirmed`、`output-drain-timeout` 或 `output-drain-failed` 任意增长；`cleanup-failed`/`cleanup-timeout` 持续增长 | 暂停相关自动重试；区分本机 CLI 与外部 Docker 状态，按 4.7 保全 journal/container evidence |
| Docker synthetic | `docker version`、证书或镜像 inspect 失败 | daemon/mTLS/NetworkPolicy/image policy |
| Model synthetic | TLS、401/403、429、5xx、超时 | Worker Secret、配额、egress |
| LLM provider slots | `coding_agent.llm_provider_slots.abandoned_retained{mode,reason} > 0` 持续，或 `coding_agent.llm_provider_slots.in_use{mode}` 接近/达到 `Agent:MaxConcurrentLlmCalls` | 按 4.5 摘流并检查 retained request；不要盲目调大并发上限 |
| LLM provider abandonment | `coding_agent.llm_provider_request.abandonments{mode,reason}` 任意持续增长；`hard-deadline` 应按严重处理 | 按 4.5 保全 durable journal 与 provider 证据；检查 SDK/HTTP handler/endpoint，不要自动 resend |
| LLM provider request body limit | `coding_agent.openai_request_body_limit.rejections{detection}` 任意增长 | 按 4.5 核对 Prompt/工具上下文预算、SDK 序列化变化与上游输入放大；该拒绝发生在网络派发前，不要盲目提高上限 |
| LLM provider response body limit | `coding_agent.openai_response_body_limit.rejections{detection}` 任意增长 | 按 4.5 核对 framing、代理错误页、异常模型输出与 provider 行为；不要盲目提高上限或自动 resend |
| HTTP inbound request body | `coding_agent.http.request_body.rejections{reason}` 任意持续增长；`streamed-too-large` 或 `unsupported-content-encoding` 突增 | 按 12.18 区分恶意/错误客户端、Ingress limit 漂移、chunked/HTTP2 行为与 compression policy；禁止临时提高 128 KiB 上限或记录 body 样本 |
| HTTP correlation resolution | `generated_invalid` 或 `generated_multiple` 突增 | 核对 Ingress/WAF/service mesh 是否合并重复 header、上游是否发送非 UUID；禁止把原始值写入日志或临时放宽格式 |
| OTLP export | Exporter 持续失败 | Collector、Header、网络 |
| PVC | 使用率 >75% 预警，>85% 严重 | 容量、快照、受控清理 |
| SQL | 连接耗尽、阻塞、备份失败、日志空间高 | DBA 流程 |
| Conversation | sequence/Payload 校验失败、持续 deadlock/超时 | 暂停相关任务并保全 SQL 证据 |
| Action Journal | `ManualRecovery`、`Dispatched` 超过恢复窗口、event sequence/权限契约异常 | 暂停相关 Job，保全外部身份与 SQL Event |
| Event table growth | `agent.AgentJobEvents` 行数/空间增长超预算，备份或日志窗口逼近阈值 | 暂停自动清理；核对来源、容量模型和受控归档计划 |
| Startup projection | API/Worker 启动投影时延或内存超过 SLO，非终态 Job 数异常 | 检查活动 Job 数、最近事件上限、索引和执行计划 |
| Terminal projection eviction | `lease-rejected` 任意增长，或历史 GET 增长但 working set 随已读终态总数单调上升 | 关联 `coding_agent.leases.lost`、fencing/takeover 日志、SQL read p95/p99 与客户端 polling/replay；`store-read` 非零本身不是故障 |
| SSE page latency | Event page p95/p99、超时或连接积压超过 SLO | 检查 `(JobId, Sequence)` 查询计划、batch size、慢客户端与入口缓冲 |
| Trajectory artifact | schema/redaction policy 未知、完整性失败、哈希不符或敏感扫描命中 | 隔离 artifact，阻断批准，核对导出工具 digest 与源快照 |

Terminal eviction counter 是累计事件，不是 current cache gauge。值长期为零时先确认观察窗口内是否真的有 terminal commit/history GET；`store-read` 突增通常来自轮询、客户端重放或 Ingress retry，先看 SQL QPS/latency，不要因此关闭驱逐。`lease-rejected` 应按 ownership/fencing 事件调查；确认 winner row、fencing token、loser Worker 停止写入和后续 authority GET，禁止通过删除 SQL lease、降低 sequence 或重启全部 Pod 掩盖。若 working set/Gen 2/LOH 仍随历史读取单调上升，保留 heap dump 与按 `service.instance.id` 的时序证据，在流量可控时摘除单 Pod；不得把 fake/static test 当作容量结论。

健康 endpoint、日志和 trace 不得收集 API Key、授权头、模型 Key、Docker 私钥、Prompt/响应正文、源码或完整命令参数。SQL `Payload` 和事件可能含 diff、仓库路径与审批证据，只允许受控运维账号读取。

### 3.1 OTLP HTTPS/mTLS、auth headers、compression、指标 temporality、histogram aggregation 与 backend 验收

生产 shared ConfigMap 必须精确包含 `OpenTelemetry__Otlp__Endpoint=https://otel-collector.observability.svc.cluster.local:4317`、`OpenTelemetry__Otlp__AllowInsecureEndpoint=false`、`OpenTelemetry__RequireMutualTlsInProduction=true`、`OpenTelemetry__Otlp__TlsCaCertificatePath=/var/run/secrets/coding-agent/otlp-client/ca.pem`、`OpenTelemetry__Otlp__TlsClientCertificatePath=/var/run/secrets/coding-agent/otlp-client/cert.pem`、`OpenTelemetry__Otlp__TlsClientKeyPath=/var/run/secrets/coding-agent/otlp-client/key.pem`、`OpenTelemetry__Otlp__Compression=None`、`OpenTelemetry__Otlp__MetricTemporalityPreference=Cumulative` 与 `OpenTelemetry__Otlp__MetricDefaultHistogramAggregation=ExplicitBucketHistogram`。API/Worker role ConfigMap、API/Worker/migration/submission-operation workload 不得设置这五个键。OTLP auth metadata 只允许 API/Worker workload 从各自 Secret 的 `otlp-headers` key 注入 `OpenTelemetry__Otlp__Headers`；ConfigMap、migration 和 submission-operation 不得提供或覆盖它。任何 ConfigMap 或 workload 也不得出现标准 `OTEL_EXPORTER_OTLP_*` endpoint/headers/protocol/timeout/insecure/certificate/client-certificate/client-key、通用/per-signal compression，以及两项标准 metric reader 环境变量。上线前从受保护的 release-rendered manifest 核对 expectation，再读取 live ConfigMap/Deployment/Job；不要从 live 集群反算期望值。若 Production required-exporter 模式使用 HTTP、设置 insecure flag、使用 `Delta`/`LowMemory`/`Base2ExponentialBucketHistogram`，或应用配置与受支持标准环境变量冲突/未知，宿主应在启动验证阶段 fail closed；不要通过删除 startup probe、关闭 options validation 或在 role overlay 追加第二套值绕过。

`OpenTelemetry:Otlp:Compression` 显式映射 exporter 的真实 `OtlpExporterOptions.Compression`，支持 `None`/`Gzip`。应用层通用 `OTEL_EXPORTER_OTLP_COMPRESSION` 只有在值为 `none`/`gzip` 且与应用配置一致时才可启动；Kubernetes 正式基线为保持单一配置源完全禁止该变量，并 exact 固定 `None`。per-signal compression 变量全部不受支持。切换 `Gzip` 会改变 CPU、延迟、线速 payload 与 Collector capacity/compatibility，必须作为独立配置迁移压测，不能被当作无语义变化的 overlay。

`OpenTelemetry:Otlp:Headers` 是唯一 authoritative metadata source，Kubernetes 仅通过 Secret-backed `OpenTelemetry__Otlp__Headers` 注入。解析与 OpenTelemetry .NET 1.17.0 保持“整段 URI decode，再按逗号和首个等号切分”的顺序；项目额外限制编码/解码长度、header 数量和单项长度，拒绝空 entry、重复/非法 name、控制/换行字符、transport/propagation/grpc 保留头，并有意拒绝 `%2C`/`%3D` 改变结构。值班日志、startup 失败和 admission 证据只允许出现变量名或规则，不得记录 `Authorization` 或任何 header value。轮换时先在 Collector 端建立重叠接受窗口，再轮换 API/Worker Secret 并滚动重启；确认新 Pod export 成功后撤销旧 credential，最后验证旧值确实失败。不能用 Secret 已更新或 parser green 代替真实 Collector auth/rotation/revocation 验收。


本地 OTLP wire 回归不是 reflection/fake exporter：测试通过生产 `AddAgentObservability` composition root 构建真实 `TracerProvider`/`MeterProvider`，对 Kestrel loopback 执行 `ForceFlush`。除明文 HTTP/protobuf、h2c gRPC、headers、framing 与 Gzip case 外，mTLS case 还建立真实 socket/TLS，覆盖 HTTPS HTTP/1.1、TLS HTTP/2、CA-only custom trust、client leaf-first intermediate chain、正确客户端身份、无客户端证书握手失败与非空 protobuf。该 Gate 验证当前 SDK 和自有 secure factory 的本机 wire 行为，但不能替代目标 Collector 的企业 PKI、auth policy、旧身份撤销、CNI、重试/背压或 backend ingest。

OTLP 证书公钥强度补充（2026-09-06，本地合同验证）：配置 CA bundle 的每一项、客户端叶证书及其后所有 chain entries，以及 Collector 成功构建的完整选中路径（server leaf、所有中间 CA、精确匹配的根）都必须使用 RSA >= 2048 位或 ECDSA >= 256 位公钥；其他算法与弱 key 均 fail-closed。该下限与现有 operator TLS 策略对齐，不是外部合规认证。启动 options validation、运行时 material inspection 和每次 secure factory 初始化复用同一 material 语义检查；弱配置不会创建新的 exporter client，修复材料后可重新创建。客户端没有 EKU 扩展仍按原合同允许，已有错误 redaction、CustomRootTrust、hostname/SAN、禁下载、NoCheck 和既有连接轮换合同不变。专用回归包含真实 loopback mTLS 的弱中间 CA 拒绝/强链接受及 RSA/ECDSA 正例；本地 Windows 结果不能替代 Linux/OpenSSL、企业 PKI、在线撤销或目标 Collector 现场验收。阶段结论保持 `repository/local contract passed; live production acceptance pending`。

`OpenTelemetry:Otlp:AllowInsecureEndpoint` 只授权非生产或 required-exporter 显式 opt-out 场景中的 HTTP 明文，不会关闭 HTTPS 证书链或 hostname/SAN 校验。HTTP 必须配 `true`，HTTPS 必须配 `false`；风险接受结束后应删除该 opt-in 并滚动重启。应用拒绝 `OTEL_EXPORTER_OTLP[_<SIGNAL>]_{CERTIFICATE,CLIENT_CERTIFICATE,CLIENT_KEY}` shadow 变量，错误只列变量名、不回显值；受审三条应用路径由自有 `OtlpExporterOptions.HttpClientFactory` 消费。factory 对 CA-only PEM 建立 `CustomRootTrust`，拒绝 CA private key、重复/超限/非 PEM、多私钥和 key smuggling；client bundle 必须 leaf-first 且 leaf/key 匹配，intermediate 以 offline certificate context 装载。HTTP/protobuf 与 gRPC 都禁用 redirect、cookie、proxy、default credentials、自动解压和 certificate download，并只允许 TLS 1.2/1.3。项目固定的 OpenTelemetry .NET 1.17.0 只通过官方 OTLP `IConfiguration` adapter 设置内部 default histogram aggregation；应用会在校验前捕获外部标准 reader 变量，再把 authoritative 应用值规范化为 SDK 使用的进程内 snake_case alias，该内部 alias 不是第二个运维配置源。

值班和上线验收至少执行以下检查：

1. 从 release expectation 和 live object 分别确认 endpoint/insecure、mTLS requirement、三条 TLS materialized path、compression、temporality 与 histogram aggregation shared 配置 exact，role/workload 无 override；确认 API/Worker 只有预期的 Secret-backed `OpenTelemetry__Otlp__Headers`，其他 ConfigMap/workload 无该应用键，并且全部标准 OTLP endpoint/headers/protocol/timeout/insecure/certificate/client-certificate/client-key、compression 与 metric reader shadow 变量均不存在。确认 exporter disabled 场景没有 endpoint/header/insecure/non-default compression 残留。
2. 用真实 Collector auth policy 验证 API 与 Worker 各自 header 被实际接收，未授权/旧 credential 被拒绝，日志与事件无 value 泄漏；按“Collector 重叠接受 -> Secret 轮换 -> Pod 滚动 -> 新值成功 -> 旧值撤销并失败”完成 rotation/revocation 演练。本地 Kestrel loopback 已证明当前 SDK exporter 会把配置 header 发到 wire，但不要把它当作真实 Collector auth policy 已接受、旧 credential 已撤销或 rotation/revocation 已完成的证明。
3. 用真实 API/Worker Pod 完成 Collector mTLS handshake。验证 CA-only trust、server chain/SAN/hostname、API 与 Worker 独立 client identity、source Secret 仅 initContainer 可见、tmpfs snapshot 的 UID:GID `1654:1654`/mode `0400`、有效期、轮换、旧身份撤销和失败告警。不要把本地 Kestrel green 写成目标 Collector 或企业 PKI 已验收。
4. 本地真实 SDK exporter 已证明 HTTP/protobuf 与 gRPC Gzip framing 可在 wire 上产生并被测试端解压；正式基线仍保持 `Compression=None`，并用真实 Collector/exporter 指标验证实际配置。若未来受审切换 `Gzip`，分别测量 API/Worker CPU、export latency、payload bytes、Collector decompression/compatibility、queue/retry/backpressure、重启和丢数，且按 traces/metrics/logs 分别验收；本地 loopback green 不能替代这些生产结果。
5. 按 `service.instance.id` 分开观察累计 counter/histogram 和 current gauge，记录滚动重启前后实例 ID、最后一次旧实例样本与第一条新实例样本；新进程从零累计是预期 reset，不是 provider 请求已取消、队列已自然排空或故障已恢复的证明。
6. 在目标 Collector/backend 对 counter 与 histogram 分别执行受控增长、进程重启、单 Pod 滚动替换、Collector restart 与短时网络阻断；确认 queue/retry/backpressure、temporality 转换、staleness、重复/丢失样本和资源属性保留符合平台合同。
7. 对实际查询语言验证 reset 处理。Prometheus/PromQL 类后端必须用真实序列核对 `rate`/`increase` 在 reset、stale series、多副本聚合和 scrape/export 间隔下的结果；不能把本地单调计数或 exporter success 当作 dashboard 正确性证明。
8. 核对 admission histogram 仍为 explicit bucket，并保留 5 秒 timeout 附近的 Advice 分辨率。显式 `View` 优先于 default aggregation，View 的 explicit boundaries 又优先于 Advice；任何 View 或切换 `Base2ExponentialBucketHistogram` 都必须重新验证 bucket、告警阈值、backend 查询与存储成本，且不得被当作 reader temporality override。
9. 对目标 Collector/backend 做 explicit 与 exponential capability inventory；当前生产合同只批准 explicit。即使本地 SDK 能生成 exponential histogram，也不能据此认定 Collector、转换器、remote-write/backend、dashboard 或告警链路支持。
10. exporter/Collector/backend 任何一层 green 都只证明该层响应；必须联合核对应用发出的已知样本、Collector 接收/发送/丢弃指标和 backend 查询结果。未完成目标 Collector mTLS、compression、证书轮换/撤销和 backend 故障注入时，不得把本地 Kestrel、validator 或静态 Kubernetes Gate 写成生产验收通过。

#### 3.1.1 OTLP mTLS 独立轮换

1. 分别为 API 和 Worker 签发新的 client identity，创建新的 immutable/versioned Secret，例如 `coding-agent-api-otlp-client-tls-v0001` 与 `coding-agent-worker-otlp-client-tls-v0001`；不得复用 key/certificate，不得原地修改 v0000。每个 `ca.pem` 只能含公开 CA certificate。
2. 先让 Collector trust/auth policy 在受控时间窗同时接受旧、新 server/client chain；分别验证新 API、新 Worker 身份具备最小 exporter 权限，角色交叉使用必须失败。
3. 更新受保护 release input、rendered manifest、`--expected-api-otlp-client-tls-secret`/`--expected-worker-otlp-client-tls-secret`，先滚动一个角色并观察 `service.instance.id`、export success/error、Collector accepted/rejected identity 与 backend 已知样本，再滚动另一个角色。
4. 确认 source Secret 未挂入 application container，materializer `initContainerStatuses` 为单次成功终态，materialized files 为 `1654:1654`、`0400` regular non-link files；target acceptance v6 必须绑定新对象名和 runtime status。
5. 新身份稳定后撤销旧 client identity/chain，明确验证旧 API 与旧 Worker 身份均失败；保留旧 Secret 只到批准的 rollback window 结束，然后按审计流程删除。任何 ambiguous handshake、角色串用、restart、旧身份仍成功或 backend 丢样都中止 rollout。

### 3.2 只读 SQL 观测

使用只读运维身份，不使用 API、Worker 或 migration 身份。

状态计数：

```sql
SELECT Status, COUNT_BIG(*) AS JobCount
FROM agent.AgentJobs
GROUP BY Status
ORDER BY Status;
```

活跃与过期租约：

```sql
SELECT
    JobId,
    Status,
    LeaseOwner,
    LeaseExpiresAt,
    FencingToken,
    UpdatedAt,
    CASE WHEN LeaseExpiresAt < SYSDATETIMEOFFSET() THEN 1 ELSE 0 END AS IsExpired,
    JSON_VALUE(Payload, '$.currentMessage') AS CurrentMessage
FROM agent.AgentJobs
WHERE LeaseOwner IS NOT NULL
ORDER BY LeaseExpiresAt;
```

审批恢复视图：

```sql
SELECT
    JobId,
    Status,
    UpdatedAt,
    LeaseOwner,
    LeaseExpiresAt,
    FencingToken,
    JSON_VALUE(Payload, '$.result.approval.decision') AS Decision,
    JSON_VALUE(Payload, '$.result.approval.decisionPhase') AS DecisionPhase,
    JSON_VALUE(Payload, '$.result.approval.commitSha') AS CommitSha,
    JSON_VALUE(Payload, '$.result.approval.integrationHeadSha') AS IntegrationHeadSha,
    JSON_VALUE(Payload, '$.failureReason') AS FailureReason
FROM agent.AgentJobs
WHERE Status IN (2, 4, 6, 7)
ORDER BY UpdatedAt;
```

最近审计事件：

```sql
SELECT TOP (200)
    JobId,
    Sequence,
    CreatedAt,
    JSON_VALUE(Payload, '$.progress.eventType') AS EventType,
    JSON_VALUE(Payload, '$.progress.message') AS Message
FROM agent.AgentJobEvents
ORDER BY CreatedAt DESC, Sequence DESC;
```
Action Journal 人工恢复队列：

```sql
SELECT
    r.JobId,
    r.RunAttemptId,
    r.RunId,
    r.Status AS RunStatus,
    n.NodeExecutionId,
    n.NodeKey,
    n.Status AS NodeStatus,
    o.OperationId,
    o.ActionKey,
    o.ActionType,
    o.Status AS OperationStatus,
    o.ExternalIdentity,
    o.LastLeaseOwner,
    o.LastFencingToken,
    COALESCE(o.VerifiedAt, o.FailedAt, o.ObservedAt, o.DispatchedAt, o.PreparedAt) AS LastOperationAt
FROM agent.AgentRunAttempts AS r
LEFT JOIN agent.AgentNodeExecutions AS n ON n.RunAttemptId = r.RunAttemptId
LEFT JOIN agent.AgentActionOperations AS o ON o.NodeExecutionId = n.NodeExecutionId
WHERE r.Status = 3 OR n.Status = 4 OR o.Status = 5
ORDER BY LastOperationAt, r.JobId;
```

不要把查询结果复制到普通聊天、无代码数据分级保护的工单或公共日志平台。

## 4. 常见故障

### 4.1 API Pod 无法启动或 ready 失败

检查：

```bash
kubectl -n "$NS" describe pod -l app.kubernetes.io/component=api
kubectl -n "$NS" logs deployment/coding-agent-api --all-pods=true --tail=300
kubectl -n "$NS" get secret coding-agent-api-secrets coding-agent-deployment-route-v0000
kubectl -n "$NS" get endpoints coding-agent
```

常见原因：API Key 少于 32 字符、SQL 连接失败、Job/Conversation/Action Journal schema 不兼容、`AllowedHosts` 不匹配、OTLP exporter 必填但不可用、deployment-route Secret 缺失/文件不是 regular file、evidence/trust/manifest raw-byte pin不匹配、签名/sequence/image/manifest admission失败，或镜像角色实现仍要求 Worker 执行配置。route 错误只按 stable code排查，不把 path、digest、signature、公钥、key ID或 attestation ID写入日志/工单。

最后一种情况属于发布缺陷：API 必须能在没有模型 Key、Docker 配置、workspace 的情况下 ready。不要把 Worker Secret 或 Docker mount 加回 API；回滚镜像。

API readiness exact 合同是 `/health/ready`、`periodSeconds=10`、`timeoutSeconds=7`、`failureThreshold=3`、`successThreshold=1`；shared `AgentReadiness__HardDeadlineSeconds=6` 不得被 role/workload override。submission admission 内部 hard deadline 为 5 秒，readiness aggregate 在 6 秒 fail closed，kubelet 在 7 秒终止 transport，7 秒仍小于 10 秒 cadence。若 describe/event 显示约 5 或 6 秒即被 kubelet timeout，说明清单、overlay、网络或 admission mutation 漂移；若真实 p99 接近 7 秒，先保全每个 health-check duration、SQL session、线程池、trace 与网络证据，不要把 aggregate/probe timeout 继续放大。

### 4.2 Worker Pod 无法启动或 ready 失败

```bash
kubectl -n "$NS" describe pod -l app.kubernetes.io/component=worker
kubectl -n "$NS" logs deployment/coding-agent-worker --all-pods=true --tail=300
kubectl -n "$NS" get secret coding-agent-worker-secrets coding-agent-docker-client-tls-v0000 coding-agent-deployment-route-v0000
```

先排 SQL、配置、deployment-route admission、Developer cleanup 和 `docker-daemon` readiness。API/Worker 必须引用同一个 versioned route Secret，四个文件必须以只读单文件 `subPath` 挂载；不得用 Pod name/UID、Deployment 名、image tag、环境变量或首次观察值派生 route。Worker 的 `deployment-route` readiness会在 startup后继续按 5 秒 monotonic single-flight 窗口重算本地 target；signed route mismatch或provider unavailable会让 readiness unhealthy并在 SQL claim前阻断，liveness仍保持健康。Host route核对镜像内 `dotnet`/`git`，Docker route核对宿主 `git`与Docker descriptor；不要把 raw path、digest、key/attestation ID或异常 payload写入日志/工单，也不要只重启Pod掩盖持续漂移。Docker backend Worker ready还会验证 daemon Engine ID pin，但不验证 sandbox image、模型 endpoint，也不能保证 probe 后 endpoint 不漂移；ready 正常但任务失败时仍继续执行 4.4/4.5。

若 Worker 映射业务 API，或要求/持有 Agent API Key、source-binding HMAC Key，视为角色隔离失败，停止 rollout；不要给 Worker 注入这些控制面凭据。

Worker readiness 使用同一 `/health/ready` 10/7/3/1 合同和 shared 6 秒 aggregate deadline；route/daemon 内部最大 5 秒窗口必须先于 aggregate fail-closed publication，aggregate 又必须先于单次 7 秒 probe transport timeout，且 probe budget 不得覆盖下一次 10 秒 cadence。静态 YAML/validator 只能证明配置值，不能证明真实 kubelet、CNI、Ingress、节点压力、OTLP 背压和 health aggregation latency 已满足预算。

### 4.2.1 Submission admission retained refresh 长期未结算

`refreshes.active=1, refreshes.abandoned_retained=0` 表示正常物理 refresh 正在运行；deadline/coordinator 已 fail closed、物理 task 仍未 settlement 时为 `1/1`；settlement 后必须回到 `0/0`。`0/1` 是不合法 current state，应按 telemetry/并发缺陷处理。两个 current-state instrument 没有动态 tag，因此必须从 OTLP resource 保留 `service.instance.id`、Pod UID/name、image digest 与 deployment revision；不要把多个 API Pod 的值先求和后再定位故障实例。

处理顺序：

1. 立即确认 submission 仍为 fail closed，并定位 exact `service.instance.id`/Pod；同时保存五项 admission metric、health probe event、稳定错误码、trace/span 时间线和 image/deployment identity。不要记录连接串、SQL 文本参数、签名材料或异常 payload。
2. 将异常 API Pod 从流量端点摘除；若可用 API 少于已批准冗余，先冻结外部提交而不是扩散重试。禁止启动第二个 physical refresh、接受迟到 `Open`、热改 5 秒 deadline/2 秒 TTL，或连续重启所有 API Pod。
3. 使用独立只读运维身份保全 SQL session/request、wait/lock、连接池、DNS/TLS、NetworkPolicy、线程池 starvation、driver cancellation callback 与实际 settlement 证据；把 `refresh_abandonments` counter 的增长与 current state `1/1` 的持续区间对齐。
4. 在批准的有界调查窗口后仍为 `1/1`，先确认另一个 API Pod ready 且提交冻结，再一次只重启一个异常 Pod。进程退出只会销毁实例 Meter 并使该实例指标消失/归零；它不证明远端 SQL 请求已经被取消，必须继续追踪原 SQL session 或由 DBA 按事故流程处置。
5. 恢复时先证明旧远端调用已 settlement，再观察新实例完成 `1/0 -> 0/0` 的成功 refresh、`decisions{outcome=open}`、version/timestamp 单调和至少两个连续 readiness 周期；随后逐步恢复流量。若再次进入 `1/1`，保持摘流并升级数据库/网络/driver 事故，不得用滚动重启制造“绿色”仪表盘。

### 4.2.2 Readiness aggregate retained execution 长期未结算

`coding_agent.readiness.executions.active=1, abandoned_retained=0` 表示一个 physical readiness aggregate 正在运行；6 秒 application deadline 已发布 503、但底层 aggregate 仍未 settlement 时为 `1/1`；settlement 后必须回到 `0/0`。`executions{outcome=deadline|failure}` 是累计事件，不能替代 current state。指标无 Pod 动态 tag，必须按 OTLP resource `service.instance.id`、Pod UID/name、image digest 和 revision 拆分；跨 Pod 先求和会丢失事故实例。

处理顺序：

1. 确认 `/health/live` 仍可独立响应，并验证 `/health/ready`/`/health` 固定返回低敏 503、no-store/no-cache；记录 `5 < 6 < 7 < 10` 配置、probe events、四项 readiness metrics、每个 physical check duration/trace 与当前 deployment identity。不要导出异常正文、SQL 连接串、health data 中的租户或路径。
2. 按 exact `service.instance.id` 将异常 Pod 从 Service endpoint 摘流。若冗余不足，先冻结新提交和受影响 Worker claim，不要通过缩短 period、提高 failure threshold 或增加并发 probe 制造额外 physical aggregate。
3. 保全 SQL session/wait/lock、route/daemon/cleanup check、线程池、连接池、DNS/TLS、NetworkPolicy、collector/exporter 背压和 cancellation callback 证据；将 coordinator deadline 时间与底层 check settlement 对齐。caller disconnect、kubelet transport timeout 或指标 series 消失都不证明远端调用已停止。
4. retained 状态超过批准窗口后，确认至少一个同角色副本 ready 且流量/提交已安全控制，然后一次只重启一个异常 Pod。继续追踪旧 SQL/remote call；不得同时滚动所有 API/Worker，也不得把重启后的 `0/0` 当作旧调用 settlement 证据。
5. 恢复必须证明旧 aggregate 的底层调用已 settlement，新实例至少完成一次 `1/0 -> 0/0` Healthy flight，并连续通过两个 10 秒 readiness 周期。若再次进入 `1/1`，继续摘流并升级依赖/线程池/driver/collector 事故；禁止把 `AgentReadiness__HardDeadlineSeconds` 从 6 调大、把 kubelet timeout 从 7 调大，或新增并行健康端点绕过 coordinator。

### 4.2.3 Retry attempt budget 拒绝或多 Pod 配置漂移

稳定症状是：

```text
HTTP 409 Conflict
type=urn:coding-agent:problem:retry-attempt-limit
code=agent_job_retry_attempt_limit_reached
retryable=false
maxAttemptsPerLineage=<effective value>
```

该 `409` 是服务端最终拒绝，不是瞬时 overload。客户端必须停止对该 lineage 自动创建新 successor；不要换 `Idempotency-Key`、不要把它改写为 `429/503` 重试，也不要仅因告警就提高上限。same-key exact replay、已存在 direct successor 和 attempt-limit 有固定优先级，所以看到不同结果时先确认请求语义与已有 durable tail，而不是根据 queue depth 猜测。

处理顺序：

1. 记录低敏 `code`、correlation ID、root/tail Job ID、当前 attempt、失败 cause、调用方/revision 与响应中的 effective limit；禁止导出 Prompt、模型正文、凭据或完整 payload。
2. 通过受审 HTTP/SQL 只读路径确认 lineage 满足 root `attempt=1`、连续 parent/attempt、single-successor，并判断这是预期预算耗尽、调用方 retry loop、持续基础设施故障还是配置过小。不要手工改 attempt、parent 或删除 child。
3. 按 OTLP resource `service.instance.id`/Pod/revision 拆分 `coding_agent.job_retry.attempt_limit_rejections`。逐 Pod 核对 `AgentJobs__MaxAttemptsPerLineage` 的 reviewed effective value；所有 API Pod 必须一致。混合值会让接受结果依赖负载均衡命中的 Pod，readiness 目前不会替你证明一致性。
4. 若发现配置漂移，冻结或严格限制新 submission，保全 ConfigMap/Deployment/ReplicaSet/image digest 与 HTTP 证据，完成 coordinated rollout；逐 Pod 验证相同 effective config 后再恢复流量。不要通过连续重试“等待命中上限更大的 Pod”。
5. 若需要提高预算，先审计 lineage 的外部副作用、失败分类、成本/SLO、下游容量和调用方 backoff，再走受控配置变更。提高值可能允许 terminal tail 创建新 successor；降低值只影响未来 successor，不会删除或判坏已有历史。活跃 rollout 期间避免修改该策略。
6. 恢复后验证：边界 attempt 可创建、下一 attempt 返回稳定 409、same-key replay 仍返回原 child、已有 successor 仍优先于 attempt-limit、attempt-limit 仍优先于 queue capacity，并且没有额外 snapshot/SQL row/进程 slot。

发布前真实 Gate 必须在目标 SQL Server 与至少两个 API Pod 上覆盖相同/不同 key并发、容量饱和、配置 rollout 中断、SQL deadlock/断连/failover 和重启。File/fake-store 与本机 SQL skip 不等于生产验收。

### 4.2.4 File/local coordinated admission 或 FIFO 漂移

稳定外部症状仍是 `429 queue full`；只有内部低基数 counter `coding_agent.job_submission.local_admission_unavailable` 区分“persisted active capacity 允许，但本进程 reservation 暂不可用”。该 counter 仅存在于 File/local coordinated retry/idempotent create，不应出现在正式 SQL durable-lease部署。客户端继续按既有 `429`/`Retry-After` 合同处理，不能根据内部 metric 换 key 或推断 durable create 已发生。

处理顺序：

1. 先确认 effective `AgentJobs:Provider`、`SupportsDistributedLeases`、Pod role/replica 与部署清单。Production 若落到 File/local，立即冻结 submission并阻断 rollout；不要通过共享 PVC、sticky session 或扩大 `MaxQueueDepth` 伪装 distributed queue。
2. 对单进程 File/local 事故，保全 canonical Job JSON目录清单、Job 状态、进程日志、`JobsCreated`/queue-depth/local-admission metric时间线与 cancellation请求；不要把 Prompt、payload、路径、凭据或完整 JSON上传到普通工单。禁止直接删除 queued snapshot、手写 signal 或修改 semaphore计数。
3. 核对 coordinated create 顺序：stable replay/conflict/topology/successor/attempt/capacity 仲裁后才领取 one-shot reservation，reservation 后才 durable write；`LocalAdmissionUnavailable` 不得留下 file/cache/FIFO，persistence failure 必须释放，`Created` 必须仍持有 slot。
4. 核对 cancellation 顺序：queued Job 必须先从 removable FIFO删除，再释放 admission slot。若历史版本使用 bounded `Channel<Guid>`，不要热改成 unbounded；冻结新提交、排空或有序重启到修复版本，并保全 persisted-unsignaled 证据。
5. 重启前列出全部 nonterminal canonical snapshots；重启后 startup recovery 应把仍为 `Queued` 的 admitted jobs加入 FIFO，Worker 应逐个消费。若存在 JSON queued 但永不执行、duplicate JobId、未知文件或 topology/integrity错误，保持冻结并按 File store fail-closed恢复流程处理，不要删除文件“恢复绿色”。
6. 恢复验证至少覆盖：capacity=1 创建 A、取消 A、立即创建 B（无 key和 idempotent各一次）；B 必须创建并执行/可取消，目录中不得留下额外 unsignaled queued job；反复创建/取消后队列/内存不能单调增长。再验证 queue full仍返回稳定 `429`、exact replay/successor/attempt-limit优先级不漂移。

当前本地证据为 stale-signal red 两例、removable FIFO green `2/2`、`AgentJobStoreTests 40/40`、`AgentJobsEndpointTests 50/50`；完整 Unit `1735/4 skipped`、Integration `1124/388 skipped`、Python `773/27 skipped`、Release `0 warnings / 0 errors`。这些结果和 Kubernetes static Gate 不替代真实 SQL、Docker、API-server admission、live Kubernetes、多副本/failover或长期 soak；Windows 主机没有 Bash，本轮没有独立 `bash -n`。

### 4.3 SQL 不可用

症状包括 API 提交/查询失败、Worker ready 失败、lease heartbeat 中断、队列不接管。

1. 检查 SQL DNS、NetworkPolicy 的真实 CIDR、TLS 链和账号过期；
2. 分别验证 API SQL 身份和 Worker SQL 身份，避免用 migration 身份代替；
3. 检查连接池、阻塞、日志空间和 Always On/故障转移状态；
4. SQL 未恢复前暂停新提交；
5. 不要通过重启所有 Worker“修复”SQL；这会扩大 lease 不确定窗口；
6. SQL 恢复后观察至少两个 lease duration，确认没有重复副作用。

### 4.4 Docker daemon 不可用

从受控诊断 Pod或经过批准的 Worker 调试容器检查，不把私钥输出到终端记录：

```bash
kubectl -n "$NS" get endpoints coding-agent-docker-sandbox
kubectl -n "$NS" get networkpolicy allow-worker-egress allow-docker-sandbox-ingress
kubectl -n "$NS" get secret coding-agent-docker-client-tls-v0000
```

核对：

- DNS 解析到受管 daemon；
- TCP 2376 和双向 TLS 正常，证书未过期且 SAN/CA 正确；
- daemon 只允许 `component=worker` 来源；
- application image 与 sandbox image 必须是两个独立 digest-pinned artifact；前者由 Kubernetes workload `image` 选择，后者仅由 `AgentExecution__DockerImage` 选择，二者分别扫描、签名和部署，禁止互换；
- sandbox image 使用 exact `@sha256:<64-lowercase-hex>` canonical digest 并已预加载，`PullPolicy` 精确为小写 `never`；不要用 `Never`/`NEVER`、大写/短/非 hex digest、tag-only image 或尾随后缀绕过门禁；
- production container log policy精确为 `DockerLogDriver=local`、`DockerLogMaxSizeMegabytes=2`、`DockerLogMaxFiles=1`，并被 current `command-execution-environment/docker/v11` durable identity绑定。Docker v11继承capture/artifact、explicit-mTLS client profile、Docker executable identity、endpoint/certificate/config-path digest、CA trust-set、verified client chain、client leaf DER/SPKI与process-lifetime private read-only snapshot，并要求server leaf DER/SPKI双pin。snapshot使用`docker-tls-snapshots-v3`、root `.custody.lock`和实例`owner.lock`；reap/create串行化，目录上限256，stale判定绑定PID/start-time/session、5分钟age gate与exclusive custody。权限、exact四项布局、non-reparse和证书/私钥identity逐次复验；unknown residue fail closed。Worker在启动Docker CLI前执行configured-CA/hostname/SAN/`serverAuth`/fixed-time双pin probe，失败时不启动CLI。same SID/admin、Unix advisory lock、probe/CLI双连接、best-effort Dispose和真实Windows remote mTLS现场验收仍是明确边界。
- Worker 与 daemon 把同一 `coding-agent-workspace` RWX 卷挂到 `/workspace`，并都能访问 `/workspace/.coding-agent/workspaces`；
- 没有误用宿主 socket、明文 2375、privileged 或 host network。

如果配置在 startup、`/health/ready`、fingerprint 或 command dispatch 任一路径被拒绝，不要单独放宽某一层。四条路径必须共用同一 canonical image/pull-policy 合同；先修正受审配置和预拉取的 digest，再重启 Worker。任何 image、pull policy、timeout、output cap 或 environment descriptor 变化都按 durable identity 变更处理：暂停提交、drain Worker=0，并处置旧 `Prepared/Dispatched/Observed` command operation。

#### 4.4.1 Docker mTLS snapshot v3 custody异常或崩溃残留

snapshot只位于当前用户temp下的versioned `CodingAgent/docker-tls-snapshots-v3`。严禁读取、复制或上传PEM内容；只收集root/实例路径、type、owner、ACL/mode、entry名称/长度、PID/start/session metadata和时间戳。

Windows只检查metadata：

```powershell
$root = Join-Path $env:TEMP 'CodingAgent\docker-tls-snapshots-v3'
Get-Acl -LiteralPath $root | Format-List Owner,AreAccessRulesProtected,Access
Get-ChildItem -LiteralPath $root -Force | Select-Object Name,Mode,Attributes,LinkType,Length,LastWriteTimeUtc
Get-ChildItem -LiteralPath $root -Directory -Force | ForEach-Object {
  $_.FullName
  Get-Acl -LiteralPath $_.FullName | Format-List Owner,AreAccessRulesProtected,Access
  Get-ChildItem -LiteralPath $_.FullName -Force | Select-Object Name,Mode,Attributes,LinkType,Length,LastWriteTimeUtc
}
```

Linux/Unix只记录type/mode/owner/path，不读取内容：

```bash
root="${TMPDIR:-/tmp}/CodingAgent/docker-tls-snapshots-v3"
find "$root" -maxdepth 2 -printf '%y %m %U:%G %p\n'
```

正常合同：

- root exact控制文件为`.custody.lock`；除它外最多256个实例目录，实例名为`tls-v1-{pid}-{16 lowercase hex start ticks}-{64 lowercase hex nonce}`；
- 实例exact四项为`owner.lock`、`ca.pem`、`cert.pem`、`key.pem`，全部regular non-link；
- Windows root/实例owner为当前服务SID且DACL受保护，只含当前SID/LocalSystem/Builtin Administrators。目录ACE为可继承`FullControl`；PEM/`owner.lock`普通owner为`Read|Synchronize`，`.custody.lock`普通owner为`FullControl`；
- Unix root/实例为`0700`，PEM/`owner.lock`为`0400`，`.custody.lock`为`0600`；
- 活跃provider持续独占`owner.lock`；`.custody.lock`只在枚举、reap、create或Dispose精确清理期间短期独占。

reaper在每次新snapshot创建前运行：目录不足5分钟、PID/start-time/session仍live或`owner.lock`仍被持有时保留；只有进程incarnation已证明stale且能取得owner独占custody时才删除；无owner的安全partial布局可在age gate后清理。future timestamp、malformed/unknown owner metadata、权限/布局/容量漂移或额外entry会保留并阻断新snapshot，这是fail-closed quarantine，不是“reaper失效”。legacy `docker-tls-snapshots-v2`不会被v3自动采用或删除。

处置步骤：

1. 立即停止该Worker的新claim并摘流；记录错误、路径、PID、服务SID、owner/ACL/mode、entry metadata和时间戳，不读取PEM。
2. 确认所有共享该v3 root的Worker均已停止，并确认没有进程仍持有`.custody.lock`或目标`owner.lock`。不要在活跃多Worker root上递归删除。
3. 依据目录名和`owner.lock` metadata核对PID、精确start ticks、session与nonce；若无法证明owner incarnation已退出、布局属于本版本且没有link/reparse，保留证据并升级人工恢复。
4. 只删除经批准的exact实例目录；不要`icacls /reset`、递归`chmod`、添加Everyone/Users/Authenticated Users，也不要通过放宽权限让Worker继续运行。畸形root控制文件或root容量异常应重建全新受审v3 root，而不是就地“修好”可疑文件。
5. 从干净部署重启并观察startup/readiness、snapshot创建、reaper结果和Docker invocation-zero负测。v2 residue按独立legacy runbook盘点，不与v3自动清理混用。

边界：same service SID/admin仍可修改parent或替换路径；Unix advisory/file-share lock不能防同UID恶意非协作进程；5分钟门槛意味着crash后不会立即回收；Dispose cleanup仍为best-effort；TLS probe与Docker CLI仍是两条连接。疑似same-SID/admin篡改应按服务身份或主机边界失陷处理。正式上线前仍需以真实Windows服务SID和remote mTLS daemon演练ACL tamper、PID reuse、SID轮换、EDR/杀软、Worker/宿主强杀、locked/unknown residue和容量耗尽。

先核对运行期 route target：

- `deployment-route-target-mismatch` 表示本地 target 与启动时已签名 target不再 exact一致；`deployment-route-target-unavailable` 表示本地 target无法安全重算。两者都停止新 run/decision claim，但不撤销已领取 lease；
- route gate固定先于 Docker gate。若 route拒绝时仍观察到新的 Docker daemon probe，应按实现/部署回归处理；
- gate与 readiness共享同一 single-flight cache；默认 `WorkerAdmissionRefreshJitterRatio=0.2` 时，每次 cache publication 都只向前缩短 5 秒最大 freshness 为 4–5 秒，因此多 Pod 不再固定同相且不会延长漂移检测上界。故障注入后，cache 到期后的下一次 gate 调用仍不恢复时，先冻结提交并将Worker缩到0，再比较受审镜像、immutable route对象、target配置和root-owned executable来源；
- 恢复必须通过发布受审的exact bytes/config并重新部署，不得通过放宽schema/descriptor、关闭签名、改expected digest追随actual或把liveness也改为失败来制造重启循环；
- 同时观察 `coding_agent.worker.deployment_route_admission.checks/duration{outcome}`、`coding_agent.worker.runtime_admission.denied{worker.kind,reason}`、`coding_agent.worker.runtime_admission.retry_delay{worker.kind,reason}` 与 `coding_agent.worker.runtime_admission.refresh_delay{gate}`。`outcome`只允许 `verified|not-required|mismatch|unavailable`，`gate`只允许 `deployment-route|docker-daemon`；默认 `WorkerAdmissionRetryJitterRatio=0.2` 时 5 秒 denial 的 retry delay 只能落在 5–6 秒，默认 `WorkerAdmissionRefreshJitterRatio=0.2` 时 refresh delay 只能落在 4–5 秒；
- metrics/logger 是 observer，不是授权来源。单独的 collector/exporter/logger 故障不应改变 readiness/claim decision，也不应停止 claim failure backoff；若指标缺失但 readiness/claim异常，先分别诊断 observer链路与 authoritative gate，禁止因“看不到指标”而放宽route或daemon pin。in-process observer exception在实现中被隔离，但无限阻塞callback仍需通过真实collector/故障注入验证并由进程级超时、资源隔离和告警收口。

再核对 daemon identity pin：

- `AgentExecution__DockerExpectedDaemonId` 是通过受信 mTLS endpoint 预置的解码后原始 Engine ID；它是不透明、区分大小写的 exact value，不是 UUID 合同，也不能替代证书或 SQL fencing；
- 可在受控诊断环境执行 `docker info --format '{{json .ID}}'` 并把结果作为 JSON string 解码后与受批准配置逐字符比较；不要把 JSON 引号写进配置，不要 trim/lowercase，也不要把 actual ID 输出到公开工单或 health response；
- 禁止 TOFU：mismatch 时先检查 DNS、Service Endpoint、Docker context/环境、证书和 data-root。不要通过把 expected 改成眼前 actual 来恢复 ready；
- mismatch、timeout、unavailable 或 malformed response 会使 readiness unhealthy，并让 claim gate 停止新的 run/decision SQL claim。Docker readiness 与 claim 复用同一 gate/cache，不再绕过 cache 额外执行 daemon CLI；该状态不会触发 liveness restart，也不会立即取消 in-flight job，已执行副作用仍按 lease/journal/fencing 处理；
- claim gate 使用最大 5 秒 monotonic single-flight cache；`WorkerAdmissionRefreshJitterRatio=0.2` 只把实际 refresh delay 缩短到 4–5 秒，不延长 endpoint 漂移检测上界。denial 后以 gate delay 为最短值，再增加 `WorkerAdmissionRetryJitterRatio` 正向 jitter；这会进一步打散多 Pod 恢复检查和 SQL claim，但不会提前重试或在 denied 状态放行。告警同时看 `coding_agent.worker.runtime_admission.denied{worker.kind,reason}`、`coding_agent.worker.runtime_admission.retry_delay{worker.kind,reason}`、`coding_agent.worker.runtime_admission.refresh_delay{gate}` 和 ready 状态；
- backend 还有独立 operation gate：`docker run` 和 destructive remove 使用 Fresh probe，只读 `ps/inspect/volume ls`（以及仅供运维诊断的 `logs`）最多复用 1 秒 monotonic cache。拒绝时不调用 Docker runner，并增加 `coding_agent.docker.runtime_operation_admission.denied{operation,reason}`；API-only/Host 不启动 Docker probe；任何 `docker logs` 输出都不能进入 authoritative receipt 或 takeover 成功判定；
- operation gate 只缩小 TOCTOU，不形成原子 Docker transaction。probe 后、`docker run` 的 create/start/attach 多请求之间和已经运行的 container 期间仍可能漂移；mismatch 不会自动终止 in-flight container。不要把新 metric 归零解读为 endpoint 永不漂移。

Docker 恢复后先运行只读 synthetic，再只对当前 controller instance 做复核：container 使用 `codingagent.managed=true`、exact `codingagent.instance=<DockerInstanceId>`、`codingagent.contract=command-execution/docker/v5` 与 operation filters；result volumes 使用同一 instance/contract/workspace/operation、command SHA-256、result-volume 和 capture-contract labels，并限定 deterministic `codingagent-result-{instanceToken}-{workspaceHash24}-{operationId}`。先只读 `ps --all`/container/image/volume `inspect`，核对 exact name/image/supervisor、required labels、workspace/cache/result mounts、tmpfs、immutable image env + Agent overrides、唯一 expected network、isolation/resource/log policy；任何额外 mount/env/network 或 dangerous runtime injection 都按 identity conflict 处理。Running 继续有界轮询；Exited/dead 只通过受限 reader读取并验证 manifest/stdout/stderr。`capture-supervisor-*`、artifact 读取/哈希/exit mismatch、NotFound或 identity drift 立即暂停自动恢复并进入 `ManualRecovery`。如人工采集 bounded `docker logs`，只能作为诊断附件，永远不能作为 receipt。禁止全局扫描、批量删除其他 deployment 资源或因 NotFound 自动重发；恢复任务前确认 Verified container/result-volume cleanup 及 orphan result-volume cleanup 均可验证。不要临时关闭 TLS 或放宽 NetworkPolicy。

CI/release 中的 `Run mandatory Docker durable lifecycle integration` 失败时，先下载 `docker-acceptance` evidence，依次核对 daemon/version、exact sandbox image inspect 与 TRX；不得把 capture stdout/stderr、Engine ID 或凭据上传为 evidence。`CODING_AGENT_REQUIRE_DOCKER_TESTS=true` 下缺配置、daemon 不可达、exact digest image 未预拉取、daemon ID 缺失、identity/artifact/cleanup 断言失败或任何 skip 都必须让 job 失败。release 必须先分别 publish application/sandbox image，再取得实际 pushed sandbox digest并对该 digest运行 mandatory lifecycle v5 tests，成功后才允许 sign/attest/deploy；本地 socket、pre-push image、fake runner 或静态 workflow 检查不能互相替代，更不能据此宣称 remote mTLS/Kubernetes 已验收。

runtime probe 故障必须按 fixed `failedChecks` 定位，不能通过删参数或放宽 validator 恢复发布：`identity` 检查 `1654:1654`；`no-new-privileges`、`seccomp-filter`、`capability-drop` 检查进程权限；`root-read-only`、`tmpfs-policy` 检查 mount；`memory-limit`、`swap-limit`、`pids-limit`、`cpu-limit` 检查 cgroup v2；`network-none` 检查只剩 loopback；`workspace-write`、`tmp-write`、`capture-artifact-isolation`、`result-root-isolation` 检查目录边界。先确认 `sandbox-runtime-probe.json` 为 no-replace regular file、schema 是 `coding-agent-docker-sandbox-runtime-evidence/v1`、`validationPassed=true`，并与 job 的 instance/resource token、daemon ID、exact image reference/local image ID、command/capture contracts 一致；随后由 `validate_docker_acceptance.py` v4 同时核对 TRX exact 7-test manifest、`RepoDigests`、全部 runtime observation 和四项输入 hash。证据缺失、重复 JSON property、BOM/NUL、非 strict UTF-8、unknown/missing property、identity drift、非空 `failedChecks` 或 hash 不一致均按发布失败处理。

GitHub `ubuntu-24.04` runner 是当前 mandatory real-Docker 证据生成环境，probe 明确假设 Linux cgroup v2。若 runner 发生 `/proc/self/cgroup` 格式、tmpfs `size=`、`memory.swap.max`、loopback 枚举或权限异常，不得把它降级为 warning；先保留完整受限 evidence、确认 runner/runtime 版本和 Docker inspect，再在受审变更中更新实现与测试。本地 Windows 没有 Docker造成的 7 个 skip只说明未执行。即使 GitHub Gate 成功，也不能替代目标 Worker、remote mTLS daemon、rootless、SELinux/AppArmor、daemon restart/image prune、生产网络/卷与 kill/断连故障注入。

若确实计划替换 daemon 或 data-root，先暂停新提交并按 5.3 将 Worker drain 到 0；确认 active execution 为 0，并逐项处置所有 `Prepared/Dispatched/Observed` Docker operation 与 retained evidence。随后在隔离诊断中验证新 endpoint 的 mTLS、Engine ID、共享 `/workspace` 和 digest image，再通过受审变更更新 `DockerExpectedDaemonId`。不要在运行中的 Worker 上热改 pin，也不要把 Engine ID 变更当作证书轮换。

### 4.5 模型 endpoint 失败

只在 Worker 排查：

- `coding-agent-worker-secrets/openai-api-key` 是否轮换、撤销或配额耗尽；
- `OpenAI__Endpoint`、provider TLS、企业 CA 与代理 CONNECT allowlist；
- `OpenAI__EgressProxyEndpoint` 是否仍为受审 proxy Service authority，`OpenAI__RequireEgressProxy` 是否为 `true`，`OpenAI__MaxCachedModelClients` 是否仍为受审值 `32`；
- Worker NetworkPolicy 是否只允许 exact `coding-agent-egress` Namespace + exact proxy Pod labels 的 `3128/TCP`，且没有 provider `443`、`0.0.0.0/0` 或 `::/0`；
- 代理认证、provider hostname/SNI/CONNECT allowlist、容量、HA、审计与告警是否正常；
- 401/403、407、429 和 5xx 是否按 provider/代理类型告警；
- 是否发生 Prompt/源码泄露到日志。

API 不应访问模型 endpoint。若 API 出现模型调用，立即回滚。

应用不会继承 `HTTP_PROXY`、`HTTPS_PROXY` 或 `ALL_PROXY`。进程内冻结的 `openai-transport/v8` descriptor 创建 `SocketsHttpHandler` 并显式 `UseProxy=false`：无显式代理时直连；有显式 HTTP(S) proxy 时由自定义 `ConnectCallback` 对目标 authority 建立一次 HTTP/1.1 CONNECT tunnel，不使用 `WebProxy`。handler 固定 15 秒 connect timeout、2 分钟 pooled lifetime、1 分钟 idle timeout、5 秒/64 KiB response drain、64 KiB provider response header、request/response 各 16 MiB hard limit，以及进程共享 64 MiB request-buffer budget和独立的 64 MiB response-buffer budget。request initial admission 为 weighted FIFO，最多 64 waiter、最长 5 秒；queue-full、capacity-timeout、capacity-growth 均在网络派发前拒绝，扩容按旧/新数组瞬时共存完整计费并 fail-fast，lease 保留至 replacement content dispose。response admission 位于 provider headers 之后、SDK body buffering 之前，每个响应按完整 16 MiB reservation，strict FIFO、最多 64 waiter、最长 5 秒；正常 lease 保留至 response content dispose，读取失败、正文超限或取消立即释放。两侧 64 MiB 都不包含 Prompt、SDK object、其他 response object、GC/数组开销，不能当作 Pod/进程总内存上限。HTTPS proxy 仍使用系统信任和 ALPN HTTP/1.1，revocation 固定 `NoCheck`；两条路径都禁止 redirect、cookie、ambient credentials、pre-authentication 与 automatic decompression。修改代理、信任、CONNECT/TLS、连接池、request/response hard limit、任一 buffer budget/admission/growth/lease policy、受审模型路由或 cache 上限后必须滚动重启 Worker，并按 v7→v8 transport identity 与 v9→v10 handler replay gate 处置在途 operation。

代理 URI 只允许绝对 HTTP(S) authority，不得包含 userinfo、path、query 或 fragment。readiness/启动错误只报告违反的规则，不回显原始敏感值。若配置含凭据或 secret query，先按凭据泄露事件轮换，再修正 Secret/ConfigMap；禁止把凭据重新塞回 URI。代理认证应使用独立 Secret、workload identity 或 mTLS，并由平台侧实现，不能依赖 Pod label。

base 不提供 `coding-agent-egress` Namespace、Service 或 workload，未定制部署模型调用失败是预期的 fail-closed 行为。上线前由独立平台团队提供并验收高可用代理；Namespace 的 RBAC/admission、Service selector、Pod identity、CONNECT allowlist、CA、审计、容量和故障切换都必须有 owner。NetworkPolicy 只约束 L3/L4，不能证明 CONNECT target、SNI、证书或 provider 域名正确，且 enforcement 依赖 CNI。

发布 Gate 会读取目标 Namespace 的全部 NetworkPolicy live spec，并要求 exact 六个 reviewed policy；缺失、重复都会阻断，并拒绝任何额外 additive policy。runner 会规范化纯规则顺序后比较 default-deny、API ingress exact peer/`8080/TCP`、Worker proxy exact peer/`3128/TCP`、所有 selector/peer/port shape；API、Worker 与 migration 的 SQL egress 必须各有一个相同的 canonical bounded CIDR。随后使用 domain-separated `coding-agent-kubernetes-network-policy-specs/v1` canonical SHA-256 与受保护 release-rendered `--expected-network-policy-specs-sha256` exact 比较；独立发布期 NetworkPolicy digest expectation 不得从 live cluster 反算。即使三处 SQL CIDR 同时改成另一个 bounded 值，live policy 彼此仍一致，但 digest mismatch 也会 fail closed。只有 SQL CIDR 是当前允许由受审 overlay 改变的网络值；任何批准变更都必须先更新受保护 release-rendered JSON 和 expectation，再同步 runner、repository contract、mutation tests 与发布审查，不能在 live cluster 单独放宽。schema v8 evidence 的 `networkPolicies` 保存低敏 `requiredPresent`/`observedCount`/`specsSha256`，不包含完整 live spec 或 SQL CIDR。该 SHA-256 只做内容绑定，不是签名、认证或 provenance；它也不证明 CNI enforcement、Ingress source identity、proxy CONNECT target、provider FQDN/SNI/TLS、SNAT、`hostNetwork` 或 service mesh 行为，真实 proxy/CNI/Ingress/provider TLS 端到端验收尚未执行。

排障顺序：

1. 从 Worker readiness 查 `OpenAI:EgressProxyEndpoint`/`RequireEgressProxy` 配置合同，不要输出原始 proxy URI；
2. 检查 rendered 与 live Worker NetworkPolicy 的同一 peer 是否同时含 exact Namespace selector 和 Pod selector，避免拆成两个 OR peer；
3. 验证 proxy Service/EndpointSlice 后端、代理身份和认证，再从代理侧执行批准 provider 的 TLS/CONNECT synthetic；
4. 验证未批准 hostname、直接 provider `443` 和 wildcard destination 均被拒绝；
5. 检查 Ingress、CNI、SNAT、`hostNetwork` 与 service-mesh sidecar 行为是否改变 source/destination identity；
6. 恢复后滚动重启 Worker，并确认旧 transport fingerprint 不再存在。

若 Worker 因 OpenAI 配置启动失败，先核对以下闭区间和交叉约束；不要通过放宽代码校验或等待请求期异常绕过：

| 配置 | 允许范围 |
|---|---:|
| `OpenAI__RequestTimeoutSeconds` | `1..3600` |
| `OpenAI__JsonRetryCount` | `0..5` |
| `OpenAI__RetryBaseDelayMilliseconds` | `0..60000` |
| `OpenAI__RetryMaxDelaySeconds` | `1..300` |
| `OpenAI__ModelCatalogCacheSeconds` | `1..86400` |
| `OpenAI__MaxCachedModelClients` | `1..128`；production exact `32` |

并且 `OpenAI__RetryMaxDelaySeconds * 1000 >= OpenAI__RetryBaseDelayMilliseconds`。durable handler `semantic-kernel-json/v10` 会在进程构造时冻结 `MaxOperationDispatches = JsonRetryCount + 1`，并把冻结的 `EndpointFingerprint` 与 `openai-transport/v8` `TransportFingerprint` 写入 operation input identity。不要运行期热改 retry、endpoint、proxy、连接池、request/response hard limit、64 MiB shared request-buffer budget、64 MiB shared response-buffer budget、两侧各 64 waiter/5 秒 admission timeout、request growth/lease policy或 response full-limit reservation/lease policy。request-body 超限终态记录 `local_request_body_limit` / `request_body_too_large`；request-buffer queue-full、capacity-timeout 或 capacity-growth 终态记录 `local_request_buffer_admission` / `request_buffer_unavailable`；response-buffer queue-full 或 capacity-timeout 终态记录 `local_response_buffer_admission` / `response_buffer_unavailable`；response-body 超限终态记录 `local_response_body_limit` / `raw_response_too_large`。这些本地 failure 都不保存超限 payload、不自动 resend且在 definitive checkpoint 成功后不进入 ManualRecovery；只有 checkpoint 自身失败时升级 unknown dispatch并继续禁止自动重发。response-buffer admission 和 response-body rejection 都发生在 provider 已返回 headers 之后，不能证明 provider 未执行或未计费。v9 → v10 升级必须冻结提交、Worker 缩到 0、处置全部非终态 v9 LLM operation；禁止 v9/v10 混跑、relabel durable row 或把 v7 transport input 伪 backfill 为 v8。观测 `coding_agent.openai_request_buffer.bytes_reserved`、`coding_agent.openai_request_buffer.bytes_queued`、`coding_agent.openai_request_buffer.waiters`、`coding_agent.openai_request_buffer.admission_rejections{reason=queue-full|capacity-timeout|capacity-growth|cancelled}`、秒单位 `coding_agent.openai_request_buffer.admission_wait{outcome=granted|cancelled|capacity-timeout|setup-failure|completed-cleanup}`、`coding_agent.openai_response_buffer.bytes_reserved`、`coding_agent.openai_response_buffer.waiters`、`coding_agent.openai_response_buffer.admission_rejections{reason=queue-full|capacity-timeout|cancelled}` 与秒单位 `coding_agent.openai_response_buffer.admission_wait{outcome=granted|cancelled|capacity-timeout|setup-failure|completed-cleanup}`；标签禁止携带 model、endpoint、operation、Prompt、payload、异常或 request identity。两个 `waiters` 都是 process-local、无动态标签的当前态 gauge：短暂非零只是排队，持续非零或反复接近 64 应在 rejection 出现前触发容量/延迟告警；两个 histogram 只从真实 linked-list 入队开始计时，并在 grant/cancel/timeout/setup failure/防御性 cleanup 中 exact-once 记录。按 `service.instance.id` 分副本看 gauge，并按 outcome 观察等待时延 p95/p99 与 timeout/cancel 比例；`setup-failure` 或 `completed-cleanup` 非零应按内部资源/竞态异常处理。Pod 重启导致 gauge 和 cumulative histogram state 归零都不能解释为 provider 或企业代理已经恢复。 request 侧 `bytes_reserved` 是当前 reservation，`bytes_queued` 是仍在等待的 reservation demand，不是已分配内存或 RSS；二者之和可以超过 64 MiB。`waiters` 高而 `bytes_queued` 低通常表示大量小请求，反之表示少量大请求或 weighted head-of-line pressure。两个 admission histogram 的默认秒单位桶为 `[0, 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10]`；这是 instrumentation Advice，部署方显式 View 优先，但覆盖后仍须保留 5 秒 timeout 附近的分辨率。

先区分 chat POST 与模型目录 GET。默认 OpenAI endpoint 和自定义兼容 endpoint 的 chat POST 都显式设置 `RetryPolicy=0`；`HttpClient.Timeout=Timeout.InfiniteTimeSpan`、`ClientPipelineOptions.NetworkTimeout=Timeout.InfiniteTimeSpan`，逻辑期限只由 provider soft timeout 与 outer hard deadline 负责。500、429 或 transport ambiguity 不得被 SDK 隐藏重发。只有完整 provider response 已观察后的本地 JSON/schema 校验失败，才可按 durable 规则重新授权受控尝试；明确的 structured-output 拒绝只记录为显式应用层兼容决策，本身不触发 durable 重新授权。排障时不要通过恢复 SDK retry、设置有限 transport timeout 或在入口脚本重放来绕过该边界。

模型目录缓存缺失/过期时，同一 Worker 进程只允许一个物理 refresh；并发 caller 共享该 operation。`/models` 是独立 GET 边界，不继承 chat POST zero-retry 的语义。refresh 通过 `Task.Run` 隔离 handler 在返回 `Task` 前的同步阻塞，soft cancellation 在 request timeout 到达时发出，hard deadline 从物理 refresh 创建时开始计算并包含固定 1 秒 grace。caller cancellation 只结束该 caller 的等待，不取消共享 refresh；hard deadline 后未结算 operation 会继续作为 single-flight 保留，后续 caller 不会无限创建新 `/models` 请求。目录 response 作为不可信输入处理：duplicate JSON property、深度超过 8、超过 1024 个原始 `data` 条目、model ID 超过 256 字符或含控制字符都会拒绝，不能通过提高原始字符上限绕过语义边界。

若日志出现 `MaxCachedModelClients` limit，先核对目录是否异常漂移、路由是否引入了大量一次性 model ID，以及是否存在大小写/空白之外的 provider ID churn。已缓存模型仍可继续复用；新 model transport 会 fail closed，factory failure 不消耗 slot。不要在线放大上限“解锁”；先冻结路由、drain Worker、审查 provider 目录与容量，再以受审 ConfigMap rollout 重建进程 cache。默认 `32` 只是进程资源上限，不证明这些模型全部获准，也不替代 provider-side allowlist、代理 CONNECT allowlist 或 egress enforcement。

先核对 endpoint policy：`OpenAI__Endpoint` 只允许绝对 HTTPS 或 loopback HTTP，且不得包含 userinfo、query、fragment；禁止把 token 放进 URL。`openai-endpoint/v2` 规范化 scheme/IDN host/default port/末尾 `/`，并把 percent escape 的十六进制字母统一为大写；它不解码 `%2F` 等保留字符，也不折叠普通 path 大小写，所以 `%2f` 与 `%2F` 等价、encoded slash 与普通 `/` 不等价，`/TenantA` 与 `/tenanta` 也是不同 durable identity。endpoint descriptor 只在 `AddCodingAgent` 启动时解析并冻结一次，health、catalog、kernel factory、provider/cache 与 durable fingerprint 必须显示同一 identity。若运行期配置源已变更但进程未重启，实际 dispatch 仍使用旧 descriptor；不要把配置面板中的新值误判为已生效。endpoint 或 fingerprint 合同变更必须冻结提交、drain Worker 到 0、确认没有未终态 LLM operation 后重启切换；禁止旧新 Worker 混跑，恢复时 drift 应在任何新授权和物理 provider dispatch 前 fail closed。

兼容 handler 只记录 method、安全 URI 的 scheme/host/非默认 port/path 和失败 status，不记录 header value 或请求/响应 body。若日志中出现 query secret、prompt、源码或 provider 错误正文，按外围代理、Collector、日志 backend 或 provider 泄密事件处理，不要通过开启应用 payload 日志排障。

配置了非空 `OpenAI__ModelId` 时，目录 timeout 可使用 configured fallback。出现 fallback 日志 `catalog-unavailable-configured-fallback` 时必须按 degraded 处理：聊天调用可暂时继续，但 `/models` endpoint、TLS、代理、凭据或缓存并未被证明健康；继续运行目录 synthetic，并检查同一实例是否长期复用未结算 refresh。

#### Provider request body hard limit

`coding_agent.openai_request_body_limit.rejections{detection=content-length|buffered-copy}` 是物理 transport 调用前的本地拒绝 counter。`content-length` 表示声明长度已超过 16 MiB，序列化不会开始；`buffered-copy` 表示未知长度或虚报较小长度的 content 在有界复制时至少尝试写入 `limit + 1` 字节。成功请求会改写为准确 `Content-Length` 并清除全部 `Transfer-Encoding`。同一请求只记录一个固定 detection；禁止 model、endpoint、operation、Prompt、payload、异常、JobId 或 request identity。

该拒绝发生在调用 inner/physical transport 之前，因此可证明本地未派发该请求；durable 与 legacy 都停止自动 retry。指标增长时先检查 Prompt、工具 schema、文件上下文和 SDK 序列化体积，不要用入口重放、手工 resend 或临时提高 `MaximumRequestBodyBytes` 掩盖预算失控。源 content 在成功、超限、序列化失败与取消（含 pre-cancelled token）时 best-effort dispose；hostile cleanup/listener 不能改变原始决定。

#### Provider response body hard limit

`coding_agent.openai_response_body_limit.rejections{detection=content-length|bounded-copy}` 是 SDK 缓冲前的本地拒绝 counter。`content-length` 表示响应声明长度已超过 16 MiB，读取正文前即拒绝；`bounded-copy` 表示 unknown/chunked 响应至少实际读取到 `limit + 1` 字节后拒绝。同一包装正文最多记录一次。该指标只允许 `detection` 这一动态标签，值只能是上述两项；禁止加入 model、endpoint、operation、Prompt、payload、异常、JobId 或 request identity。

该 counter 是本地资源保护信号，不证明 provider 没有执行、计费或产生其他远端结果。legacy 路径遇到同一专用 body-limit exception 也只发起一次 provider 调用并停止自动 retry。指标增长时检查 provider/代理 HTTP framing、WAF/代理生成的错误页、异常模型输出、版本/SDK 行为和真实 request/billing audit；不要通过临时提高 `MaximumResponseBodyBytes`、入口重放或手工 resend 掩盖问题。若只是本地 fake handler、loopback 或 synthetic fault injection 触发，只能证明代码合同，不能作为真实 provider/企业代理现场验收。

正文超限或读取失败后 transport 会立即 best-effort dispose 上游 stream/content；cleanup 失败与 hostile metric listener 必须被隔离，不能替换原 body-limit/读取异常。持续增长并伴随连接池、内存、429/5xx 或 provider abandonment 异常时，先摘流受影响 Worker、保全无 payload 的 transport/OTLP/provider 证据，再决定是否滚动重启。

#### Provider hard deadline、abandonment 与 LLM slot 耗尽

同时查看三个指标：

- `coding_agent.llm_provider_slots.in_use{mode=durable|legacy}`：当前已取得的 slot，包含正常执行与 retained abandonment；
- `coding_agent.llm_provider_slots.abandoned_retained{mode=durable|legacy,reason=hard-deadline|caller-cancelled}`：调用方已离开、但物理 request 未结算而继续保留的当前 slot；
- `coding_agent.llm_provider_request.abandonments{mode=durable|legacy,reason=hard-deadline|caller-cancelled}`：上述离开事件的累计 counter。

`hard-deadline` 表示 provider request 在配置 timeout 的 soft cancellation 之后又超过固定 1 秒 grace；`caller-cancelled` 表示上游取消时后台 provider task 仍未结算。两者都不证明远端请求被取消或没有计费。指标未增长也不代表 endpoint 一定健康：合作式取消、在边界前返回的异常或尚未达到 deadline 的慢请求不会记为 abandonment。

两项 `ObservableGauge<long>` 从进程内固定标签组合的原子状态生成完整 current snapshot；一次 listener/exporter collection 失败不会因漏掉历史 `+1/-1` 而永久打歪下一次成功采集。它们仍按进程实例重建，进程/Pod 重启后从 0 开始。看板和告警必须保留资源属性 `service.instance.id`；Kubernetes 中它由 Pod UID prefix 与每次进程启动生成的 32 字符 UUID 组成，因此同一 Pod 内 restart 也会切换实例。不要把该资源属性复制成 measurement tag。若只看聚合总和，滚动重启可能把归零误判为自然 settlement；重启归零也不能证明远端请求已取消或未计费。`abandoned_retained` 应是 `in_use` 的子集；持续大于 0、`in_use` 接近/达到 `Agent__MaxConcurrentLlmCalls`，或 abandonment counter 持续增长都需要处置。

每个未结算请求继续占用一个 LLM concurrency slot，直到后台 task 真正完成。出现上述信号并伴随 Job 卡在模型调用、queue depth 上升或所有调用等待 slot 时，按以下顺序处理：

1. 暂停新 Job，并从 Service/调度中摘除受影响 Worker；不要先扩大 `Agent__MaxConcurrentLlmCalls`，否则只会扩大未知请求和潜在计费面。
2. 记录 Pod/镜像版本、实例 ID、时间窗、`mode/reason` current/counter、相关 Job/Run/LLM operation、DispatchNo、route fingerprint 与 request/raw hash；不得导出 Prompt、响应正文、模型 Key、endpoint 凭据或异常正文。
3. 检查 provider 状态页、配额、账单/request audit、代理/TLS/连接池/HTTP handler 和 SDK 线程栈。对 durable operation，确认 SQL 中 `Indeterminate`/`ManualRecovery` 已持久化；任何 `Authorized` 或 `Indeterminate` dispatch 都禁止 resend，除非 provider 侧受信证据能证明未执行，并且通过受审恢复代码创建新 attempt。
4. 对 legacy 调用，只要在完整响应被观察前发生 hard timeout、cooperative soft timeout、429/5xx、transport、SDK 或 generic provider failure，就属于缺少幂等证明的 unknown outcome；chat POST 已显式配置 `RetryPolicy=0`，同一调用会 fail closed，SDK 不得隐藏 retry。不要在入口层、队列层或人工脚本立即重放，先核查是否已产生远端请求/费用，再由业务负责人决定是否发起新的独立请求。只有确认完整 provider response 已被观察且失败发生在本地 JSON/schema 校验时，才可按 durable 恢复规则重新授权。
5. 若 slot 不能自然释放，在保全日志、trace、thread dump、journal 和 provider 证据后受控重启 Pod。重启只清除进程内阻塞 callback，并使本进程两项 current series 与 semaphore 容量从新实例重新开始；它不能撤销已离开的 HTTP 请求，也不能把 durable operation 从 `ManualRecovery` 改回可派发状态。
6. 恢复流量前，用受控 synthetic 验证 provider 能在 timeout 内完成或合作取消，并确认 `abandoned_retained` 回到 0、`in_use` 恢复到正常基线且 abandonment 不再增长。若再次增长，保持摘流并升级 provider/平台负责人。

provider cancellation source 与 caller token 相互独立，soft/caller cancellation 通过非阻塞 `CancelAsync` 触发；阻塞或抛异常的 provider cancellation callback 不应阻塞 caller cancellation，也不得让 concurrency lease 在物理 request settlement 前释放。`Task.Run + outer hard deadline` 仍不能强制终止恶意 callback、无限同步阻塞或远端已经接收的请求。当前已有真实 OS loopback socket + OpenAI SDK/Semantic Kernel 故障注入，证明本地 500/429/断连/redirect/CONNECT/TLS 边界与取消清理；但它与 fake handler 一样不能替代真实 provider、企业代理、受信 TLS、长时间连接池、provider request audit 和计费审计。

### 4.6 PVC 或 workspace 故障

检查 `coding-agent-workspace` 的容量、inode、mount、UID/GID 1654、RWX、快照和 storage backend 事件。API 无持久卷，Worker 只挂载 workspace；Conversation 与 durable Job 的权威状态在 SQL，不应因 PVC 故障丢失或回退到文件存储。

容量不足时先暂停新 Job，不删除：

- 状态 1、6、7 对应工作区；
- 状态 2 等待审批的 diff/commit/worktree；
- 活跃 lease/fencing 的证据；
- 受管 workspace、容器/volume 与 Git 审批证据。

清理必须按 JobId、容器/volume 标签和审批状态建立可审计清单，由代码所有者批准。

#### 4.6.1 Durable workspace physical-dispatch 与 `ManualRecovery`（2026-08-25）

Workspace checkpoint 数值固定为：`0=Creating`、`1=Active`、`2=CleanupPending`、`3=Cleaned`、`4=ManualRecovery`、`5=GitWorktreeCreateDispatched`、`6=GitWorktreeRemovalDispatched`、`7=GitWorktreeRemoved`、`8=GitBranchDeletionDispatched`。`5/6/8` 表示物理命令已经获得 durable dispatch authorization，不表示命令一定成功或一定失败；不得因为 Worker/Pod 消失就重发。正常 takeover 只允许读取物理证据并推进 checkpoint；一旦变为 `4`，Worker 不会自动清除。

先从 SQL authority 取证：

```sql
SELECT WorkspaceId, RunAttemptId, JobId, RunId, Generation, State, Kind,
       CanonicalRoot, RepositoryRoot, TemporaryBranch, BaseHeadSha, MarkerHash,
       CleanupMode, CleanupBranchHeadObjectId, FailureClass, ErrorCode,
       LastLeaseOwner, LastFencingToken, CreatedAt, UpdatedAt, ActivatedAt,
       CleanupStartedAt, CleanedAt, ManualRecoveryAt
FROM agent.AgentWorkspaceCheckpoints
WHERE WorkspaceId = @WorkspaceId OR RunAttemptId = @RunAttemptId;
```

常见 reason 与处置边界：

| reason | 含义 | 禁止动作 |
|---|---|---|
| `git-worktree-creation-outcome-unverified` | create 已 dispatch，但进程结果或 exact worktree 证据不确定。 | 不得再次 `git worktree add`，不得删目录后重试。 |
| `git-worktree-creation-command-failed` | create 返回失败、取消或本地调用异常，checkpoint 已冻结。 | 不得把状态改回 `Creating`；先证明 branch/worktree 是否实际产生。 |
| `git-worktree-creation-unverified` | 目录存在，但 registration、root、branch、HEAD、clean status 或 project root 与 durable identity 不一致。 | 不得 adoption、reset、clean、强制覆盖 marker。 |
| `git-worktree-removal-outcome-unverified` | removal 已 dispatch，但 missing registration/path 证据不能确定。 | 不得再次 remove，也不得直接进入 branch delete。 |
| `git-worktree-removal-command-failed` | removal 命令明确失败/取消。 | 不得按路径递归删除后伪造 `GitWorktreeRemoved`。 |
| `git-branch-deletion-outcome-unverified` | compare-delete 已 dispatch，但 ref 是否删除不确定。 | 不得按 branch 名无条件 `update-ref -d` 或创建同名 branch。 |
| `git-branch-deletion-command-failed` | compare-delete 明确失败或发现 generation conflict。 | 不得删除 observed object 与 frozen object 不同的 ref。 |

处置顺序：

1. 暂停相关 Job 和新 submission，记录 Worker/Pod、镜像 digest、WorkspaceId/Generation、lease owner/fence、reason 与时间；不要先改 SQL。
2. 对 workspace、marker、repository `.git/worktrees` metadata 和 branch ref 做只读快照。可使用 `git worktree list --porcelain`、`git status --porcelain=v1 --untracked-files=all`、`git show-ref --verify refs/heads/<temporary-branch>` 与 `git rev-parse`；不得运行 `reset --hard`、`clean -fdx`、`worktree remove --force` 或无条件 `update-ref -d`。
3. 核对 canonical path、非 link/reparse、worktree registration、bare/detached/prunable flags、branch reference、workspace HEAD、repository ref object、frozen cleanup object ID、clean status 和 marker hash。trajectory/log 只能辅助解释，不能代替这些物理证据。
4. 若 checkpoint 仍为 `5/6/7/8`，只让受审 Worker 以更高 fencing token执行已有 evidence-only reconciliation；不要通过运维脚本重放物理调用。若已为 `4`，保持冻结，升级代码所有者/平台/安全负责人；当前没有受支持的 SQL 更新可以把它恢复为自动生命周期。
5. 人工修复必须使用受审、版本化的恢复工具生成前后证据和批准记录；未实现该工具前，保留 workspace/ref/SQL row，不得手工伪造 `Active`、`Cleaned` 或 marker。

本机 real-Git/fake fault tests 不是共享 RWX/CSI 或多 Worker验收。生产演练必须在真实 SQL Server、至少两个 Worker 和真实共享存储上分别强杀 create 后 marker 前、remove dispatch 后、branch compare-delete 后、constraint migration 中途与 lease takeover 边界，并证明物理调用不重复。

### 4.7 Command process termination/output/cleanup 未结算

`ProcessRunner` 后端回收有独立硬期限：回收 token 不安装 CTS 定时器，期限到达只发起 `CancelAsync`，不在返回路径等待后端取消回调。已返回 `cleanup-timeout` 不表示物理回收或回调结束；token/WaitHandle 的所有者保留到回收 task 与取消 task **都结算**，再观察失败并释放 CTS。任一方永久不合作时相关资源仍保留；这是有界逻辑返回，不是强制线程终止或远程资源回收证明。回收 delegate 自己抛出的 `TimeoutException`/`OperationCanceledException` 属于 `cleanup-failed`，不得伪装成 runner 期限到达；原命令 timeout/cancel 状态和敏感异常脱敏不变。

此边界用于非 durable Docker 命令的 container removal callback；durable reconciliation/Verified cleanup 不在本次变更范围。取消回调阻塞/异常的本地注入测试不能推断真实 Docker 回调已发生同类故障。异常终止必须先确认本机进程退出；无法确认仍抛 indeterminate、不得发布 terminal receipt，且不得提前 cleanup。此改进不覆盖同步 telemetry listener、日志/OS 暂停，也不证明远端 container/volume 已被清除。阶段结论仍为 `repository/local contract passed; live production acceptance pending`。

命令在格式化、启动、durable identity 和 receipt 生成前受不可配置硬上限约束：最多 `256` 个参数、单参数最多 `4,096` characters、原始参数合计最多 `16,384` characters、格式化文本最多 `33,535` characters。任一超限都必须在物理 runner invocation 前 fail closed。`ProcessRunner` 除 retained stdout/stderr cap 外，每流最多读取 retained cap 的 `8` 倍；超过时必须终止进程树并记录 `output-read-limit-exceeded`，不能继续读取并丢弃到 EOF。

查看 `coding_agent.command_process_settlement.attempts{outcome}`：

- `terminated` 表示 timeout/cancel/error 路径已确认本机 CLI 主进程退出，不表示 remote Docker container 已退出；
- `termination-unconfirmed` 表示 kill 后仍无法在期限内证明退出。立即暂停相关 Job 的自动重试，保留 Worker 日志、Action Journal、Docker label/inspect 和 workspace；如收集 daemon logs，只作为有界运维诊断，不得据此构造 receipt。不要盲目再次派发，也不要把 Pod 重启当作外部副作用已清除；
- `output-read-limit-exceeded` 表示 stdout 或 stderr 的实际读取量超过 retained cap 的 `8` 倍。结果已 fail closed，进程树应被终止；不得把 retained 截断内容、daemon logs 或缺失 EOF 当作完整命令证据；
- `output-drain-timeout`/`output-drain-failed` 表示进程已退出但 stdout/stderr 未可靠结算，常见原因包括后代继续持有 pipe、runtime/文件描述符异常或强制终止竞态。结果已 fail closed，不能从缺失输出推断命令成功或失败；
- `cleanup-failed`/`cleanup-timeout` 不覆盖原 timeout/cancel，但表示可能残留 container、cache volume 或 per-operation result volume。durable Verified cleanup 的 `coding_agent.command_external_cleanup.attempts{outcome=failure|timeout}` 同样按此处理；receipt replay 已完成不等于资源已删除。只使用该 operation 的 deterministic identity 与 exact deployment instance/contract/workspace/operation/command hash/capture labels做受控 cleanup/reconciliation；禁止按名称前缀全局 `docker rm -f` 或 `docker volume rm`；
- `cleanup-completed` 仅在 callback 完成且其 maintenance result 未报告失败时记录；非 durable Docker ephemeral callback 对 Fresh admission 拒绝、`docker rm --force` 非零退出、超时或取消必须抛出并落为 `cleanup-failed|cleanup-timeout`。即便 completed，也不证明任意外部系统 exactly-once，不能替代 Docker inspect、SQL receipt Verify 或 workspace custody。

对于 durable Docker command，按 4.4 的 lifecycle v5 container/result-volume identity 做只读 reconciliation：Running 不重发；Exited/dead 仅在 manifest/stdout/stderr schema、OperationId、command hash、stream metadata/content hash、timestamps 与 container exit code全部验证后返回 Completed。逻辑非零 exit 保留为 verified Failed result。`capture-supervisor-*` 必须返回 `Unavailable`、`Result=null` 并直接进入人工恢复；artifact 缺失、篡改、读取失败或 identity conflict同样 fail closed。daemon logs 永远不是 receipt。对于 Host backend，没有 durable external identity/receipt 可以在 Worker 崩溃后证明先前进程结果；生产配置不得切回 Host。指标故意不带 PID、路径、命令参数、artifact payload 或异常正文。

### 4.8 SQL project-lock cleanup dispatch pressure

生产告警的版本化、backend-neutral 合同位于 `deploy/observability/sql-cleanup-dispatch-alert-policy.json`。它绑定 `CodingAgent` meter `1.0.0` 的 exact OTLP instrument identity，不假定 Prometheus、Prometheus Operator CRD 或特定厂商的 metric-name 翻译。环境适配器必须证明 exact instrument-to-query 映射、60 秒 cumulative export interval、固定 `phase=release|session-dispose` 和 missing-data 行为；不得把 unknown/absent telemetry 显示为 healthy。

- `coding_agent.sql_project_lock.cleanup_dispatch.rejections` 任意 120 秒窗口出现增量即 critical，并且 rule 必须覆盖 `release` 与 `session-dispose` 两个 fixed phase；
- `coding_agent.sql_project_lock.cleanup_dispatch.in_use` 连续 5 次 export、共 300 秒达到 `52/64` 即 warning；连续 2 次 export、共 120 秒达到 `64/64` 即 critical；
- in-use gauge 或相应 telemetry pipeline 超过 `180` 秒无新样本必须进入 `not-healthy`，不能按零值、恢复或安全状态处理；counter 在无 rejection 时可能没有独立时序，所以 freshness 必须由同一 Worker/process 的 gauge/pipeline 信号证明；
- rule 不得增加 project、source identity、job、session、lock resource、exception、message 或其他动态 label。backend adapter 必须把最终规则、query、collector route、tenant 和通知目标作为环境证据留存。

处置顺序：立即停止扩大 Worker 并发和滚动替换；记录受影响 Pod/Worker、镜像 digest、告警窗口及 fixed phase；核对 OTLP collector/exporter freshness 与 mTLS 失败；检查 SQL connectivity、阻塞命令、`sp_releaseapplock`、session close/dispose、进程 thread dump 与 lock takeover。若 rejection 或 saturation 与 cleanup timeout/lease loss 同时出现，暂停同一 source 的新 mutation，保留 SQL session/lock、Action Journal 和 Worker 日志证据，只有 SQL authority 能证明旧 session/lock 已消失后才允许接管。

`in_use` 是进程本地 admission 压力，不是集群总量；rejection 代表 provider operation 未能启动，也不等于 SQL Server 已保留或释放 lock。A zero or missing series is not proof that server-side release completed. **The metric is not a SQL release receipt.** telemetry listener、collector 或告警 backend 故障不得改变 cleanup authoritative result。
## 5. Worker 崩溃和 lease 接管

### 5.1 单 Worker 意外退出

1. 暂停新提交或降低入口速率；
2. 记录退出 Pod、镜像 digest、WorkerId、JobId、LeaseExpiresAt、FencingToken；
3. 让 Deployment 恢复 Worker，不要先改 SQL；
4. 等待至少一个 lease duration + poll/调度余量；
5. 确认新 WorkerId 获得更高 fencing token；
6. 检查旧 Worker 没有继续写事件、集成仓库或清理新 Worker 资源；
7. 对状态 6/7 按第 6 节核对 checkpoint；
8. 运行 Docker/模型 synthetic 后恢复提交。

Worker 停机使用 signal-anchored 应用级 drain，而不是收到停止信号就立即取消 active job。`.NET Host` 先触发 `ApplicationStopping`，本实现把它作为全局线性化点：立即关闭 execution admission 与 claim I/O；已接纳 run、Worker decision 和 Combined inline decision 继续 heartbeat。admission closed、`worker.draining=1` 与 drain/finalization timer arm 在同一临界区完成后，并发 `StopAsync` 才能创建唯一 coordinator；因此 timer 不会在 coordinator 已 disarm 后被事后重新武装，draining gauge 也不会在 coordinator 已清理后才迟到置 1。即使另一个 hosted service 先阻塞自己的 `StopAsync`，或者某个 `StopAsync` caller token 取消，预算仍从原始信号起算，不会重置。

默认在信号后等待 `ShutdownDrainSeconds=120` 秒，再取消 execution；普通 run 应 fenced 恢复为 `Queued/Pending` 并产生 `job.interrupted`，审批 decision 应保留状态 6/7并产生 `approval.recovery-scheduled`。随后只有 `ShutdownFinalizationReserveSeconds=30` 秒用于 settlement、fenced write 与 telemetry；总计 150 秒的 hard deadline 到达后必须返回。若执行不合作，heartbeat 应停止并等待 lease expiry + 新 Worker fencing takeover，旧执行的迟到写入不得覆盖接管结果。权威恢复机制仍是 SQL lease/fencing，drain 不能把长任务变成 exactly once。

默认 Kubernetes 总预算为 `drain 120s + finalization/export 30s = 150s < terminationGracePeriodSeconds 180s`。Worker 没有被动 `preStop`，Pod termination 应立即发送 SIGTERM并启动应用 drain；若 kubelet 在 180 秒后发送 SIGKILL，最后的 fenced write 或 telemetry 仍可能来不及完成，因此任何 forced drain 都必须核对 SQL 状态、lease owner/fence 与事件。

SQL claim 故障不会再按固定 500ms 重试：每个 run/decision Worker 独立指数退避并加 jitter，成功查询后复位。排障时同时查看：

- `coding_agent.durable_claim.errors{worker.kind=run|decision,reason=fencing-token-exhausted|claim-failed}`：claim 异常计数；`fencing-token-exhausted` 表示对应队列仍有可领取工作但其 SQL `bigint` fencing token 容量已耗尽，必须人工检查并处置，不能只等待自动恢复；
- `coding_agent.durable_claim.backoff{worker.kind=run|decision,reason=fencing-token-exhausted|claim-failed}`：实际退避毫秒；
- `coding_agent.worker.active_jobs{worker.kind=run|decision}`：`ObservableGauge<long>`，当前进程已接纳、尚未结束的执行；`worker.kind` 只允许固定值 `run|decision`；
- `coding_agent.worker.draining`：`ObservableGauge<long>`，当前进程是否正在 drain，正常应从 0 变 1 再回 0；
- `coding_agent.worker.drain.forced`：`Counter<long>`，deadline 到达后的强制取消次数，任意增长都应审计；
- `coding_agent.worker.drain.duration{forced=true|false}`：histogram，排空总耗时毫秒；
- SQL 连接、登录失败、权限、schema validator 与网络策略日志。

上述 current gauge、forced counter、duration histogram 及相关日志都是 best-effort telemetry。listener/exporter/measurement callback 或 logger 失败不得改变 admission、`active execution` ownership、deadline 后 cancellation、fenced requeue/recovery 或 drain 完成；若 telemetry 与 SQL 权威状态冲突，以 SQL lease/fencing 与事件为准。两项 `ObservableGauge<long>` 按进程实例重建并在进程/Pod 重启后归零，看板与告警必须保留资源属性 `service.instance.id`，不能把归零解释为自然排空、任务已取消或远端副作用已停止。

若 backoff 长时间接近 `AgentJobs:DurablePollMaxBackoffSeconds`，不要通过降低上限制造重试风暴；先恢复 SQL/网络/权限，再确认指标自动回落。

### 5.2 租约长时间不接管

按顺序排查：

1. 至少一个 Worker ready 且 `Role=Worker`；
2. Worker SQL 网络、数据库时间和权限正常；
3. `LeaseExpiresAt` 是否真的按 SQL 时间过期；
4. poll 是否运行、队列是否被配置/模型初始化阻塞；
5. 当前 WorkerId 是否持续 heartbeat；
6. 是否有数据库锁、长事务或 schema 不匹配；
7. 是否误把 Worker 缩到 0或 NetworkPolicy 阻断 SQL。

可安全的最后手段：暂停提交、把 Worker 缩到 0、等待所有 lease 确认过期、保全 SQL/PVC/Git 证据，然后恢复 1 个 Worker观察 claim。

**禁止**直接设置 `LeaseOwner=NULL`、改 `LeaseExpiresAt`、增减 `FencingToken` 或把状态改回 `Queued`。同一阻塞连续发生时升级应用与 DBA 负责人。

### 5.3 计划 Worker drain

1. 在入口/业务层暂停新提交，但保持 API 查询和审批审计可用；
2. 记录当前 Worker Pod、WorkerId、active JobId、lease owner/fencing token 和四个 drain 指标基线；
3. 对正在执行不可安全中断的外部副作用，优先等待其进入已持久化阶段或自然完成；
4. 缩容并观察 Pod：

```bash
kubectl -n "$NS" scale deployment/coding-agent-worker --replicas=0
kubectl -n "$NS" get pod -l app.kubernetes.io/component=worker -w
```

5. Pod 进入 termination 后应立即收到 SIGTERM并触发 `ApplicationStopping`；确认 `worker.draining` 变为 1，claim token 已取消，且不再新增 run/decision claim。若观察到固定等待后才进入 drain，检查 overlay 是否错误加入了被动 `preStop`；
6. `active_jobs` 应在配置的 120 秒 drain 内归零且 heartbeat 持续。若 drain deadline 到达，`drain.forced` 增长，execution token 被取消；随后普通任务应为 `Queued/Pending + job.interrupted`，审批应保持状态 6/7并出现 `approval.recovery-scheduled`；
7. 在额外配置的 30 秒 finalization reserve 内观察 fenced settlement。信号后 150 秒 hard deadline 到达时，即使 execution 不合作，host wait 也应返回且 heartbeat 不再续租；等待 lease expiry 与更高 fence 接管，并确认旧执行无法覆盖新结果；
8. 在 180 秒 grace 结束前确认 Pod 正常退出。若发生 SIGKILL、事件缺失或状态不确定，按崩溃/lease 接管处理，禁止手改 SQL。

缩到 0 后 API 可保持服务，但新 intent 只会在 SQL 排队。恢复：

```bash
kubectl -n "$NS" scale deployment/coding-agent-worker --replicas=1
kubectl -n "$NS" rollout status deployment/coding-agent-worker --timeout=15m
```

### 5.4 Action Journal `ManualRecovery`

1. 暂停该 Job 和同一目标仓库的新自动化；如果无法限定范围，把 Worker 缩到 0；
2. 记录 JobId、RunAttemptId、RunId、NodeExecutionId、OperationId、ActionKey、ExternalIdentity、WorkerId、镜像版本、lease owner 和 fencing token；LLM 还要记录 DispatchNo、route fingerprint、request/raw hash 与状态；
3. 导出对应 `AgentActionOperationEvents`；LLM 同时导出 `AgentLlmOperations` 和 `AgentLlmDispatchAttempts`。确认 sequence 连续、winner 唯一、hash/长度与当前状态一致；
4. 对 LLM 派发，若状态是 `Authorized` 或 `Indeterminate`，先向 provider 查询 request/idempotency identity；无法可靠查询时禁止自动重发，也不得创建第二次授权来“试一下”；
5. 对命令派发，检查逻辑 `WorkingDirectoryIdentity`、WorkspaceId/Generation、environment fingerprint v7、`command://{OperationId}`、exact container/image/supervisor/labels/mount/environment/network/isolation/state、deterministic result volume、capture manifest/stream hashes和已有 journal/verifier证据；daemon logs 只能作为诊断，不能作为 authoritative receipt。Running 只能继续受审轮询；Exited/dead 只有 verified result-volume artifact才能形成 Completed/Failed logical result。`capture-supervisor-*`、artifact/identity冲突、container NotFound、Host process、任意 shell/Git/通用 container lifecycle都不得自动重放，必须进入人工恢复或受审隔离；
6. 对 `file/*` 派发，只比较 journal 中的 relative-path digest、mutation contract、before/after byte digest 与受信 workspace incarnation。不得把 receipt hash 反查为路径、把源码贴入工单，或凭物理 session 消失推断“未执行”。current=after 时只补齐/验证 receipt，current=before 时由受审执行器重放；current=neither 时保持/进入 `ManualRecovery`。Verified/Observed conflict 必须先保全物理文件和 SQL 行，禁止强制覆盖；
7. 对审批 Git operation，导出 candidate/base/integration SHA、parent/tree、message/identity hash、DispatchCount、output/verification hash/ref 和全部 events；先只读核对 HEAD、reflog 与 object graph。`Verified` 后发现 reset 或证据漂移时必须保持/升级为 `ManualRecovery`，不得直接 cherry-pick、把状态改回 `Dispatched`，也不得删除旧 hash/event；
8. 若能证明副作用未发生，只能通过受审的恢复代码路径创建新 attempt；不要直接把旧 operation 改回 `Prepared`；
9. 若能证明副作用已发生，先由 verifier 重建证据，再通过受审恢复路径推进；不要手工伪造 `Verified`；
10. 仍不能证明时保持 `ManualRecovery`，升级安全、代码所有者、provider/平台负责人。
当前没有受支持的 SQL 运维动作可以跳过上述流程。ActionOperation Event 是 append-only 审计记录，运行时身份不得 `UPDATE/DELETE`。
### 5.5 Durable run-attempt absolute deadline

`Agent:MaxRunDurationSeconds` 是整次 durable run attempt 的绝对预算，不是每个 Worker、每次 takeover 或每次 action/LLM 调用各自重新获得的 timeout。首次 prepare 时 SQL Server 使用同一条语句的 `SYSUTCDATETIME()` 冻结 `StartedAt` 和 `DeadlineAt`；之后配置增大、Worker 重启、lease takeover 或恢复流程均不得改写该 deadline。

值班排查先读取 SQL authority，而不是相信单个 Worker 的本地 timer：

```sql
SELECT
    RunAttemptId,
    JobId,
    RunId,
    Status,
    StartedAt,
    DeadlineAt,
    MaxRunDurationSeconds,
    AuthorizedLlmDispatches,
    MaxLlmDispatches,
    LeaseOwner,
    LeaseExpiresAt,
    FencingToken
FROM agent.AgentRunAttempts
WHERE RunAttemptId = @RunAttemptId;
```

处理规则：

1. `DeadlineAt <= SYSUTCDATETIME()` 后不得人工重放或修改计数来放行新的外部副作用。Action `Prepared -> Dispatched` 会由 SQL repository 以 `51046` 拒绝；LLM authorization 会由 trigger 以 `51045` 拒绝。这两个错误表示 SQL-authoritative deadline 已过，不是 lease takeover，也不应按 lease-loss 重试。
2. 明确发生在 dispatch 前的拒绝应把 run 收敛为 `TimedOut`；不得伪造 `Dispatched`、扣减/返还 durable 预算或插入 dispatch attempt。若外部副作用已 dispatch 但 observation 未知，继续走既有 `Indeterminate`/`ManualRecovery` 对账，不能因为 deadline 已过而 resend。
3. deadline 不阻止已 dispatch 操作的 observation、verification、reconciliation，也不阻止 run finalization、workspace/source cleanup 或 evidence retention。它只封住“新的 physical dispatch”，不能用于跳过收尾。
4. 升级 `docs/sql-server-schema.sql` 时，`DeadlineAt`/durable budget 与 `TR_AgentRunAttempts_EnforceLlmDispatchDeadline` 必须在同一显式事务中发布。脚本通过同一 `sqlcmd` 连接跨 `GO` 保持事务，并在 trigger batch 后才 `COMMIT TRANSACTION`。若 trigger 缺失、disabled、definition drift，或 schema validator/readiness 未通过，API/Worker 必须保持 fail closed。
5. 该原子 migration 只关闭 commit-before-trigger 窗口，不替代发布流程的 submission freeze、Worker drain、备份、mixed-version compatibility preflight 与回滚计划。真实 SQL Server 上仍要并发验证：migration 未 commit 时旧 Worker 的更新被 schema lock 阻塞；commit 后逾期授权由 `51045` 拒绝；还要覆盖 `KILL SPID`、断连、Always On/failover 和 migration rollback。

当前本地环境没有真实 SQL Server；configured migration/dispatch tests 会被跳过，因此不能据此宣布多 Worker 在线升级 Gate 已完成。

## 6. 审批与拒绝恢复

### 6.1 自动恢复

状态 6/7 且 lease 过期后，decision recovery Worker 应在一个 lease duration + 调度/poll 延迟内接管。检查：

- WorkerId 和 fencing token 是否变化；
- decision phase 是否从 `Prepared`、`RepositoryIntegrated` 或 `WorkspaceCleaned` 继续；
- Git ancestor/tree 校验是否成功；
- 同一 commit 是否被重复 cherry-pick；
- worktree、容器和 volume 是否只清理一次；
- 最终状态、审计事件和 API 响应一致。

不要因为 API 已接受 approve/reject intent 就认定副作用完成；以 SQL checkpoint、Git 证据和 Worker 审计事件为准。

### 6.2 `recovery-required` 人工流程

触发表示系统无法安全证明仓库副作用是否属于本次审批。处理：

1. 暂停该仓库、Conversation 和关联 Job 的自动化；必要时 Worker 全局缩到 0；
2. 快照 SQL、state PVC、workspace PVC和目标仓库；
3. 记录 JobId、父 Job、ConversationId、decision、phase、commit SHA、integration HEAD、lease owner/token；
4. 只读检查目标分支 HEAD、reflog、目标 tree、ancestor、worktree 和残留容器/volume；
5. 对比审批事件、代码评审、变更文件和业务变更单；
6. 若已集成：不得再次 approve/cherry-pick，保留原 Job 为人工恢复审计记录；
7. 若确认未集成：先证明目标 HEAD 不包含该 tree，再由代码所有者决定创建新任务；
8. 不确定时保持 fail-closed，升级安全、代码所有者和应用负责人；
9. 恢复前运行仓库一致性、Docker 残留和 SQL 状态复核。

当前没有受支持的管理员动作可以把 `recovery-required` 强行改成成功或重新排队。直接编辑 Payload/Status、删除事件或伪造 checkpoint 会破坏审计和 fencing 语义。

### 6.3 审批拒绝恢复

拒绝流程也可能已经删除部分 worktree/container。恢复时按 checkpoint 判断，不要重复删除未知路径。任何路径不在 `AllowedWorkspaceRoots`、标签不匹配 JobId 或所有权不明确时停止清理。

### 6.4 Verified 后 Git 证据失效

该事故表示 receipt 在某一时刻通过验证，但当前可变仓库已不再满足 frozen verification contract。它与“从未验证成功”不同，必须保留历史证据。

1. 立即暂停同一 source identity 的新审批和自动源码 mutation；必要时 Worker 缩到 0；
2. 快照 SQL current/event 表、目标仓库 object database/refs/reflog、state/workspace PVC，并记录发现漂移的 UTC 时间；
3. 读取 ActionOperation 当前状态与完整 events，确认是否发生 `Verified -> ManualRecovery`，`DispatchCount` 是否仍为 1，原 OutputHash/VerificationHash 是否保留；
4. 只读核对 candidate commit、integration HEAD、parent/tree、规范化 message 和 identity evidence；区分外部 reset/force update、对象丢失、人工 amend/rebase 与 journal corruption；
5. 禁止重新 dispatch/cherry-pick 旧 operation、直接更新 SQL 为 Verified、删除 append-only event，或用新的 HEAD 覆盖旧 receipt；
6. 若业务决定重新集成，关闭原 Job 作为 `ManualRecovery` 审计记录，在代码所有者批准后创建新的 logical operation/Job；不得复用旧 OperationId；
7. 在解除冻结前，验证其他同仓库 operation、分支保护、审计日志和备份，确认漂移没有扩散。

若 ActionOperation 已 Verified、Git 仍满足 receipt，但 Job decision phase 仍是 `Prepared`，优先判断为 checkpoint 持久化中断：恢复 Worker 应复验 receipt 并补 `RepositoryIntegrated`，正常情况下不得增加 `DispatchCount` 或 Git cherry-pick 调用数。


### 6.5 SourceIntegration 终态 tree/ref receipt 失效

该事故适用于正式源码集成 journal 的 `Committed`、`Completed` 或 `RolledBack` 已存在，但当前 target ref/HEAD、post-tree 或 rollback pre-tree 不再匹配持久证据：

1. 暂停同一 source identity 的新 mutation，保留工作树、`.git` object/ref/reflog、SQL 行与 Worker 日志；不要先 reset 或清理；
2. 读取 `AgentSourceIntegrations` 的 definition、state、last transition、`CommitSha`、`ValidationHash`、patch/completion/rollback tree hash、fencing token 和 recovery reason；
3. 预期状态应单向变为 `ManualRecovery`，reason 分别为 `terminal-commit-reference-drift`、`terminal-tree-evidence-drift` 或 `terminal-rollback-tree-drift`，且原 receipt 字段不得被清空；
4. 确认没有新的 patch apply、commit object、reference CAS、commit 或 rollback side effect；旧 Worker 的 stale fence 写入必须被拒绝；
5. 禁止手工把状态改回 `Committed/Completed/RolledBack`，禁止复用旧 journal 重新执行。需要重新集成时，在代码所有者批准并完成证据快照后创建新的 run attempt/source generation；
6. 若 `ManualRecovery` 未能持久化，按控制面高优先级事故处理：保持 mutation freeze，检查 SQL lease/权限/schema constraint、网络与 cancellation；不得仅凭抛出的异常宣称已隔离。

#### SourceIntegration revision capacity exhausted

终态事件为 `job.manual-recovery-required` 且 `FailureCode=source_integration_revision_exhausted` 时，表示该 source checkpoint 的持久 `Revision` 已达到 SQL `bigint` 上限。这是永久容量边界，不是瞬态 SQL/网络故障。

1. 冻结该 Job/source generation 的自动重放与普通 retry；核对 RunAttempt 已为 `ManualRecovery`，工作区已进入 fenced quarantine，并保留 Job/Result/progress 的固定错误码和消息。
2. 只读核对 source checkpoint 的 definition、state、revision、last lease/transition 及目标 ref/tree receipt。旧 checkpoint 必须保持原样；系统不会再消耗一个 revision 来把该 source 行改写成 `ManualRecovery`。
3. 禁止把 `Revision` 手工重置、递减或直接改写旧 source 行，禁止复用旧 RunAttempt/source generation，也不得把 provider wrapper、连接串或 SQL 文本复制到公开错误。
4. 完成副作用核验和事故证据保全后，由代码所有者批准新的 RunAttempt/source generation；新操作必须建立新的 deterministic definition/checkpoint。若同一逻辑身份不能安全创建新 checkpoint，继续保持隔离并升级控制面事故。
5. 监控固定低基数 code 的首次出现即告警；容量达到 `long.MaxValue` 通常意味着数据损坏、异常写放大或不受控迁移，应审计 revision 增长来源，而不是恢复自动重试。

### 6.6 Detached HEAD durable commit admission failure

告警或失败消息包含 `does not publish from detached HEAD` 时，表示 workspace checkpoint 捕获到 detached HEAD。该失败发生在正式源码 patch、SourceIntegration journal、commit object 与 reference CAS 之前；它不是已发布/未发布结果不明，也不应被手工改写为成功。

1. 暂停同一 source identity 的新 mutation，保留失败 run attempt、workspace checkpoint、仓库 refs/reflog 与 Worker 日志；
2. 只读确认当前 `git symbolic-ref -q HEAD`、`git rev-parse HEAD`、目标代码所有者批准的 branch，以及工作树/staged/untracked 状态；不要让自动化对 `HEAD` 执行 `update-ref`；
3. 若没有经批准的显式 branch，保持 fail closed 并交由代码所有者决定创建/选择 branch；系统不会自动创建 branch 或猜测 target；
4. 在受控维护窗口 checkout 经批准的 branch，重新运行仓库安全检查并建立新的 workspace checkpoint；
5. 创建新的 run attempt/source generation 重试。禁止修改旧 SourceIntegration definition、复用旧 candidate intent，或把旧 attempt 的 `TargetReferenceName` 从 `HEAD` 手工改成 branch；
6. 若发现 admission 之前已出现 source mutation、journal transition、commit object 或 CAS，按高优先级完整性事故处理，因为这违反当前三层 fail-closed 合同。

本地真实 Git 回归只证明拒绝路径不会改变 detached HEAD 或显式 branch ref；共享 RWX、多 Worker、外部 checkout/ref mutation 与 SQL/Git kill/failpoint 仍必须在 staging 验收。

### 6.7 Source worktree target branch drift

告警或异常 reason 为 `target-worktree-reference-drift` 时，表示 durable definition 的 frozen `refs/heads/*` target 与当前 `git symbolic-ref -q HEAD` 不再 exact 相等。即使 target branch 与当前 branch 暂时指向同一 OID，也不能继续：工作树文件可能属于另一个 branch，而 candidate/CAS 仍绑定 frozen target。

1. 立即冻结同一 source identity 的新 claim/mutation，并阻止人工 IDE、同步器、hook 或其他自动化继续 checkout/reset/clean；保留 source mutation lease、Worker 日志、`AgentSourceIntegrations` definition/events、refs、reflog、index 与工作树快照。
2. 只读采集 `git symbolic-ref -q HEAD`、`git rev-parse HEAD`、frozen target OID、base OID、candidate `CommitSha`（若有）、`git status --porcelain=v2`、受影响路径 hash 与 target reflog；输出进入受控事故证据，不写回旧 journal。
3. 根据状态判定副作用边界：`Prepared/PatchApplying` 且 tree 为 pre-state 通常表示尚未 dispatch；partial/post tree 表示可能已有 patch；`CommitObjectCreating` 可能已有 unreachable candidate；`RefUpdatePending` 或 target 已等于 `CommitSha` 表示 CAS 可能/已经成功。不得仅凭异常消息假定“未发布”。
4. 禁止自动 checkout 回 target、禁止对当前 branch 盲目 rollback、禁止重放旧 patch/candidate/CAS。若当前 worktree 含 partial/post-state，由代码所有者按逐文件 before/after receipt 决定恢复；若 target 已发布 candidate，先把该事实作为已发生副作用处理。
5. 在受控维护窗口确认目标 branch、工作树/index 与 target ref 达到批准状态后，保持旧 attempt 为 `ManualRecovery`，创建新的 workspace checkpoint、run attempt 与 source generation；不得修改旧 `TargetReferenceName`、`BaseCommitSha`、`CommitSha` 或把旧状态改回执行态。
6. 若漂移未被持久化、ManualRecovery 后仍出现 patch/rollback/candidate/CAS，或 stale Worker 能继续写入，按 P0 fencing/source-ownership 事故处理。

本地 real-Git 测试只覆盖单进程 main/feature 同 OID 的 checkout 漂移与零 patch/candidate/CAS 拒绝。它不消除检查与外部 Git 操作之间的竞态；真实 SQL + Git + RWX + 多 Worker staging 必须注入每个活动状态后的 checkout、partial mutation、CAS 前后 kill 与 takeover。

### 6.8 Git worktree custody 不可用、丢失与残留 lock

`source-worktree-custody-unavailable` 表示需要的 Git-native guard 无法建立。若发生在首次 `Prepared` acquisition，系统应保持 `Prepared`、不 dispatch patch，待冲突消除后由正常调度重试；若发生在 `PatchApplying` 或之后的 takeover，必须持久化 `ManualRecovery`。`source-worktree-custody-lost` 表示已建立的 guard process/lock 不再可证明，或 CAS 后无法重获并验证 HEAD guard；系统必须停止自动 rollback/candidate/CAS 并隔离。若 journal 已是 `RefUpdatePending`，`CommitSha` 必须视为“可能已发布”的证据保留，禁止第二次 CAS。

正常生命周期中，`index.lock` guard 从 patch 前持续到 terminal checkpoint/释放；`HEAD.lock` guard 覆盖 patch、validation、rollback 与 commit-object，只在 reference CAS 前短暂释放。CAS 期间 `index.lock` 仍保持；CAS 返回后立即重获 prepared HEAD guard，并验证 `git symbolic-ref -q HEAD` 仍 exact 等于 frozen target，之后才可写 `Committed`。

发现未知或硬杀残留的 `HEAD.lock`/`index.lock` 时，**禁止直接 `rm`/`Remove-Item`、禁止使用脚本按年龄批量删除，也禁止把 lock 存在解释为可安全接管**。按以下顺序处理：

1. 立即冻结同一 source identity 的新 claim/mutation，保全 Pod/节点、仓库与 SQL 证据；
2. 确认原 Worker、custody guard 以及仓库相关 `git update-index`、`git update-ref`、checkout/reset/merge 等 Git process 均已退出；无法跨节点证明时继续冻结；
3. 查询 SQL，确认不存在活动 source mutation lease/owner，旧 lease 已按数据库时间过期且 stale fencing token 不能再写；不要手改 lease；
4. 检查 SourceIntegration journal 的当前/前一状态、reason、`CommitSha`、tree receipt，并只读采集 target ref/reflog、HEAD、index/worktree；先判断 patch、rollback 或 CAS 是否可能已经发生；
5. 只有 2–4 均有审计证据、代码所有者批准且 lock 被明确判定为 stale 后，才在维护窗口处理对应 lock；随后重新运行 Git 完整性/状态检查，以新的 run attempt/source generation 恢复。任何不确定性都保持 `ManualRecovery`，不得复用旧 candidate intent。

该 custody 只阻止遵守 Git lock protocol 的普通 Git mutation，不能防恶意同 UID 进程、直接文件写、直接修改 `.git` 或底层 RWX storage mutation。生产仍必须提供独占 source mount/单写 ownership、进程或 UID 隔离，并禁止 IDE、sidecar、hook、同步器和其他部署写入。真实 SQL + Git + 多 Worker/RWX kill gate 尚未完成；本地测试或 skipped integration test 不能据此证明完全生产就绪。

## 7. 计划升级与回滚

### 7.1 升级前 drain

1. 冻结新提交；
2. 记录 API/Worker 当前 digest、ReplicaSet、ConfigMap/Secret 版本；
3. 等待状态 1 的普通任务完成；
4. 处理或明确保留状态 2 的审批；
5. 确认状态 6/7 没有正在仓库集成；
6. 确认 Docker 无不明 managed 残留；
7. 创建 SQL/PVC 备份；
8. 若需 schema，先执行向后兼容 migration；
9. 若版本改变 `SourceMutationLock` identity mode，列出全部旧 `AwaitingApproval` checkpoint，并准备 Worker 全停切换，不能使用普通 rolling overlap。
10. 若版本改变 durable identity、UUIDv5 namespace/派生字符串、command environment fingerprint、capture contract、target descriptor 或 node contract，必须将其视为 replay-contract 升级。当前 tuple 是 environment fingerprint schema `2`、Host v5/Docker v11 descriptor、Docker lifecycle v5、capture schema v1、durable command schema `8` + target schema `6`/`command-target-environment/v6` 与 command node v5/schema 5；部署要求 Worker 全 drain、确认无旧 descriptor/lifecycle/target/node operation 在途，再一次性部署单一版本。durable schema `6` + Docker v9 + target schema `4`/`command-target-environment/v4` 仅为 terminal historical/read-only，不能由 current Worker 接管 active operation；Docker v7/schema `4`/target v2、Docker v8/schema `5`/target v3、Host v3/v4 与 schema `1`–`3` 同样只读；

#### `Path` -> `Explicit` 只读预检

1. 保持入口冻结并确认 Worker 副本为 `0`；
2. 由 DBA 创建临时只读身份，只授予读取 `agent.AgentJobs` 所需权限；不要复用应用 migration 身份或运行时写身份；
3. 通过 Secret 注入连接串，不要把连接串作为命令行参数；
4. 运行：

```bash
export CODING_AGENT_SQL_PREFLIGHT_CONNECTION='<read-only SQL connection>'
dotnet /opt/coding-agent/tools/source-identity-preflight/CodingAgent.SourceIdentityPreflight.dll \
  --provider sqlserver \
  --connection-string-env CODING_AGENT_SQL_PREFLIGHT_CONNECTION \
  --timeout-seconds 30 \
  --json
code=$?
```

5. `code=0`：保存 JSON 报告和镜像/工具 digest 后继续；`code=2`：修正命令；`code=3`：存在不兼容或损坏 Job；`code=4`：查询未成功完成；
6. `code` 非 `0` 时升级必须保持阻断。按 JobId 对照受信源码注册表、备份和 append-only 审计证据完成/拒绝/隔离记录，然后重新执行；
7. 禁止直接补写 Payload/checkpoint identity，禁止修改 `Status`、lease、fencing token 或删除 Event 来“通过”检查；
8. 预检通过后仍保持冻结，部署单一 `Explicit` Worker 版本并完成 ready/synthetic/跨 mount 互斥验证，最后恢复提交；
9. 撤销临时 SQL 身份并确认报告、日志和工单中没有连接串或 raw identity。

文件后端只能用于 Development/Testing；可用 `--provider file --path <jobs-dir> --json` 检查原子 JSON 快照。工具不自动修复任何数据。

### 7.2 Durable replay-contract 只读预检

1. 继续保持入口冻结、旧 Worker 副本为 `0`，确认旧 Pod 全部终止；不要让新 Worker 提前 claim。
2. 从数据库与 drain evidence确认 `Running` run、active node、active action为零，并审计 `AgentLlmOperations` 的 `Prepared(0)`、`Dispatched(1)`、`RawObserved(2)`、`Verified(3)`；这些状态都仍可能在接管时执行 durable response replay。manifest/report 必须分别是 `coding-agent-replay-contract-manifest/v2` 与 `coding-agent-replay-contract-preflight/v2`，五个 production LLM contract 必须 exact 比较 `ActionType/HandlerVersion/ResponseContractId/ResponseContractVersion/ParserVersion/ValidatorVersion`。parser、validator 或 response contract rollout 前必须冻结入口并由旧 Worker drain；禁止通过修改历史 tuple label 让新 Worker接管。schema-v2 receipt和 writer-artifact identity的 legacy nullable值不得按 action type、当前 handler、manifest或 observation回填；partial/invalid/unsupported identity均为 blocker。command execution envelope的历史分支必须精确解释：schema `1`–`5`保留早期 target/tool-artifact演进；schema `6`只对应 Docker v9 + target schema `4`/`command-target-environment/v4`；schema `7`只对应 Docker v10 + target schema `5`/`command-target-environment/v5`。schema `1`–`7`全部只允许 terminal historical/read-only。active current command必须是 schema `8`，并持久化 environment schema `2`、Docker v11、target schema `6`/`command-target-environment/v6`以及 exact tool artifact schema/digest。target v6的 Host route绑定宿主 `dotnet`、`git`；Docker mixed route绑定实际宿主 `git`、Docker executable logical name/path digest/content digest/length、explicit-mTLS profile、CA unordered trust-set、leaf-first verified client chain、client leaf DER/SPKI和 expected daemon server leaf DER/SPKI双 pin。raw executable/certificate/key path不得持久化或输出，private-key bytes不得摘要。Docker executable identity不证明 publisher/signature/supply-chain provenance；server双 pin也不证明 CA组织来源。production manifest只接受 exact durable schema `8` + Docker v11 + target v6 + artifact binding；legacy全 `NULL`、partial、invalid、historical active或 Host envelope都是 blocker，不能从 `InputHash`、current Worker、环境变量、raw path、assembly version、image tag或 protocol string反推。signed schema-2 target attestation raw bytes SHA-256还是 schema-1 deployment route：API创建 SQL Job时冻结 route，Worker只 claim exact-route相同 Job，并在 claim前重算本地 target；executable、client TLS material或 server双 pin漂移均 fail closed。historical route双 `NULL`保持 unknown、不回填且不可领取。该闭环证明 deployment-level routing和启动 CLI前的 daemon peer双 pin，但仍不证明 remote MCP/authenticated provider server/session identity、具体 workload/Pod/container instance lifecycle/capture runtime evidence、TLS probe与 Docker API同连接原子绑定或 durable anti-rollback；因此任何剩余 active record仍无条件返回 `ActiveRunCompatibilityUnprovable`。
3. 固定目标 source commit、exact production image digest、目标 deployment root与 reviewed manifest raw bytes。当前 manifest为 `deploy/replay-contract-manifests/coding-agent-worker-v1.json`，SHA-256为 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。同时固定 schema-2 target-environment attestation/signature/trust-bundle raw bytes、各自 lowercase SHA-256、attestation ID/sequence/UTC有效期、bundle sequence/UTC有效期、signing key状态、`revokedAttestationIds`、bundle内 minimum attestation sequence、两个外部受保护 sequence floor和审批记录。target descriptor必须是 schema `6`/`command-target-environment/v6`，并包含 Host `dotnet`+`git`或 Docker-route Host `git`的 logical-name/path-digest/content-digest/length identity，以及 Docker v11 explicit-mTLS client profile、CA unordered trust-set、leaf-first verified client chain、client leaf DER/SPKI、expected daemon server leaf DER/SPKI双 pin、Docker executable identity和 endpoint/certificate/config-directory path digests与 TLS/clear-environment flags。禁止保存 raw executable、endpoint、certificate/key/snapshot path或 private-key content。client chain只信任 configured CA custom roots，要求 `clientAuth`并禁用 downloads；启动 CLI前的 daemon probe还要求 hostname/SAN、`serverAuth`和两个 pin同时匹配。Docker executable identity不等价于 publisher provenance，证书 identity不等价于 CA组织 provenance；probe与 CLI分离连接仍是有限 TOCTOU。private snapshot在当前进程内不可变，但 Windows ACL、crash residue和 snapshot reaper仍是未闭环限制。如使用 reviewed compatibility policy，还要固定其 policy/signature/trust-bundle raw bytes、lowercase SHA-256、ID/sequence/有效期、吊销状态、外部 sequence floors和审批记录。所有签名私钥只允许存在于 offline/release signing boundary，不得进入 API、Worker、container、Kubernetes Secret或 Replay。
4. 由 DBA 创建一次性身份，只授予下列七表对象级 `SELECT`，不得复用 Worker、migration 或管理员身份：

```sql
GRANT SELECT ON OBJECT::agent.AgentJobs TO [replay_preflight_identity];
GRANT SELECT ON OBJECT::agent.AgentRunAttempts TO [replay_preflight_identity];
GRANT SELECT ON OBJECT::agent.AgentNodeExecutions TO [replay_preflight_identity];
GRANT SELECT ON OBJECT::agent.AgentActionOperations TO [replay_preflight_identity];
GRANT SELECT ON OBJECT::agent.AgentActionObservations TO [replay_preflight_identity];
GRANT SELECT ON OBJECT::agent.AgentLlmOperations TO [replay_preflight_identity];
GRANT SELECT ON OBJECT::agent.AgentDeveloperSessionCheckpoints TO [replay_preflight_identity];
```

5. 从目标 digest 的 production image 运行；连接串只能由 Secret/环境变量注入：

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

如需要跨 artifact grant，在受评审命令中把以下完整七参数放在 `--target-artifact-root /app` 之后；缺少任意一项都会以 usage error fail closed：

```bash
  --compatibility-policy /run/release/compatibility-policy.json \
  --compatibility-policy-sha256 "$PINNED_POLICY_SHA256" \
  --compatibility-signature /run/release/compatibility-signature.json \
  --compatibility-trust-bundle /run/release/compatibility-trust-bundle.json \
  --compatibility-trust-bundle-sha256 "$PINNED_TRUST_BUNDLE_SHA256" \
  --minimum-policy-sequence "$MINIMUM_POLICY_SEQUENCE" \
  --minimum-trust-bundle-sequence "$MINIMUM_TRUST_BUNDLE_SEQUENCE"
```

八项 target-environment inputs 全部必需：schema-2 attestation、evidence raw-byte pin、exact image digest、detached signature、public trust bundle、trust-bundle raw-byte pin和两个外部 sequence floor。evidence/signature/trust bundle 必须只读 absolute regular-file 挂载；loader 分别执行 bounded double-read、SHA-256 drift compare、reparse-point rejection 和 strict JSON。signature 精确覆盖 raw attestation bytes，并绑定 exact image、reviewed manifest、target writer artifact 与 canonical descriptor；schema `1`、unsigned 或 partial input 不会降级。trust admission 校验 canonical P-256 SPKI、`SHA-256(SPKI)` key ID、bundle/key validity、key revocation、独立 `revokedAttestationIds`、bundle 内 minimum attestation sequence、最长 7 天 attestation lifecycle与外部 floors。target 和 compatibility floors 都必须来自受保护发布控制面，不能从待验证文件自身推导；若整套配置可被回滚，不能宣称具备独立 durable anti-rollback。 Replay CLI 示例可从受控 `/run/release` 读取；Kubernetes API/Worker runtime 则固定从 `/opt/coding-agent/deployment-route/` 读取同一审核 bundle中的 evidence、signature、trust bundle和 replay manifest。runtime 额外固定 `ReplayManifestSha256`，manifest也执行 bounded double-read、reparse-point rejection和 raw-byte digest pin。

6. `code=0`：扫描完整且无 blocker，保存 evidence 后继续；`code=2`：受评审命令错误；`code=3`：manifest/target-attestation trust/compatibility policy trust/journal blocker；`code=4`：schema/permission/read/query/cancellation 等导致扫描不完整。只有 `0` 可以继续。LLM 报告只允许 aggregate group/record/compatible counters 与固定 issue/count，不得记录 prompt、durable key、raw/parsed response、model route或具体不兼容 replay tuple。
7. `ApplicationIntent=ReadOnly` 不是权限边界。若缺任一表 `SELECT`，工具必须以 incomplete scan 阻断；不要临时授予 schema ownership、DML 或 runtime write 权限。
8. 按 issue code 处置：
   - `MissingExpectedReceiptContract`：legacy expected 为 `NULL`/非法值；禁止 backfill，只能由原兼容 Worker drain，或以受 fencing 保护的批准流程转入 `ManualRecovery`；
   - `MissingWriterArtifactIdentity`：run-level identity 为 legacy 双 `NULL`；禁止从当前 image、环境变量、tag 或 protocol string 伪 backfill，只能 drain 或 fenced `ManualRecovery`；
   - `UnsupportedWriterArtifactIdentitySchema`：schema 不是受支持的 `1`；选择明确支持该 schema 的受评审版本，或 drain/隔离，禁止改值对齐；
   - `InvalidWriterArtifactIdentity`：partial pair 或 digest 非 64 位 lowercase hex；按 integrity blocker 保全原值，禁止补齐、lowercase 或替换；
   - `ExpectedReceiptContractMismatch`：frozen expected 与目标 manifest 不同；选择 exact compatible target、drain 或隔离，禁止改列对齐；
   - `MissingCommandExecutionContract`：legacy command envelope 全 `NULL`；禁止从 `InputHash`、当前 Worker、manifest、tag 或 receipt 反推并 backfill，只能 drain 或 fenced `ManualRecovery`；
   - `PartialCommandExecutionContract` / `InvalidCommandExecutionContract`：envelope 不完整、digest/contract ID 非 canonical、schema/backend tuple 非 current 或 tool 与 frozen handler 不一致；保全原值并隔离，禁止补齐、规范化或替换；
   - `UnsupportedCommandExecutionContract`：current envelope 与 reviewed production manifest 的 exact Docker tuple 不同；选择 exact compatible target 或 drain，禁止改列对齐；
   - `UnexpectedCommandExecutionContract`：非 command action 携带 command metadata/evidence；按 integrity blocker 隔离，禁止删除字段制造通过；
   - `MissingCommandTargetEnvironmentContract`：active schema-4 command 缺失 target-v2 三元组，或 schema-1/2/3 historical envelope仍处 active；禁止从当前配置/manifest/evidence/executable path 反推 backfill，只能由 exact-compatible旧 Worker drain 或隔离；
   - `PartialCommandTargetEnvironmentContract` / `InvalidCommandTargetEnvironmentContract`：target 三元组不完整、current schema/descriptor 不是 `5`/`command-target-environment/v6`、digest 非 canonical，或 descriptor 缺失/错序/伪造 required Host executable identity、Docker v11 client-profile/public-certificate tuple；保全原值并隔离，禁止补齐或替换；
   - `CommandTargetEnvironmentMismatch`：persisted target digest 与本次 digest-pinned target evidence不一致；选择 exact compatible release或 drain，禁止改 SQL/evidence 制造通过。Worker本地 target 与 signed route不相等、宿主 executable解析失败或 path/content/length漂移时也必须阻断 claim，不得通过修改 PATH、raw path或 attestation掩盖漂移；
   - `MissingCommandToolArtifactIdentity`：schema-`5` command 的 artifact pair 全 `NULL`，或 legacy schema-`1`/`2`/`3`/`4` command 仍处 active；禁止从当前目录、environment、tag、assembly version 或 protocol ID 回填；
   - `PartialCommandToolArtifactIdentity` / `InvalidCommandToolArtifactIdentity`：artifact schema/digest 只存在一部分、schema 非 `1` 或 digest 非 canonical；保全原值并隔离，禁止补齐、lowercase 或替换；
   - `CommandToolArtifactMismatch`：persisted exact tool implementation artifact 与本次 `--target-artifact-root` 重算的 target writer artifact 不一致；选择 exact compatible release 或 drain，禁止改 SQL、路径或 manifest binding 制造通过；
   - `MissingDeveloperToolSessionContract`：active Developer checkpoint 四列全 `NULL`；禁止从当前 catalog/provider、路径、endpoint 或 completed result 反推并 backfill，只能由原兼容 Worker drain 或 fenced `ManualRecovery`；
   - `PartialDeveloperToolSessionContract`：四列只存在一部分；按 integrity blocker 保全原值并隔离，禁止补齐；
   - `InvalidDeveloperToolSessionContract`：schema/protocol/provider/digest malformed 或非 canonical；禁止规范化或替换；
   - `UnsupportedDeveloperToolSessionContract`：合同完整有效但不是 current in-process exact contract；选择明确支持该合同的受评审 runtime，或 drain/隔离，禁止改列对齐；
   - `ObservationContractMismatch`：actual receipt schema/type/writer 与 frozen expected/manifest 不一致；保全 observation/receipt evidence并隔离，禁止重写 actual receipt；
   - `WriterArtifactCompatibility*`：source/target/phase/time 无效，policy 缺失、target 不匹配、尚未生效、已过期或 grant 不存在；按 stable decision code 修复发布输入或选择 exact-compatible target，禁止改 durable digest、扩大 wildcard 或输出 digest 排障。`compatibility_policy_error` / `compatibility_trust_error` 表示 writer policy raw bytes、signature、trust bundle、key validity/revocation、policy revocation 或 sequence floor admission 失败；`target_environment_error` / `target_environment_trust_error` 表示 target attestation 文件稳定读取、raw digest pin、schema/signature/trust、image binding、key/attestation revocation、validity 或 sequence floor admission 失败。只按 stable code 处置，不得把 path、digest、image、signature、公钥、key ID、attestation ID 或 floor 写入工单/日志；
   - `MissingDeploymentRouteIdentity`：Job route 双 `NULL`，包括 legacy 记录；保持 unknown，禁止从当前 evidence、Pod metadata、image、tag或 Worker配置 backfill。该 Job 不可由当前 Worker claim，只能由原兼容环境完成或隔离；
   - `PartialDeploymentRouteIdentity` / `InvalidDeploymentRouteIdentity`：route pair不完整、schema非 `1` 或 digest非 canonical lowercase SHA-256；保全原值并隔离，禁止补齐、lowercase或替换；
   - `DeploymentRouteMismatch`：Job frozen route与本次 admitted signed attestation raw-byte digest不同；选择 exact-route release或隔离，禁止修改 SQL/evidence制造匹配；
    - `ActiveRunCompatibilityUnprovable`：即使 expected/actual、run-attempt/prepare/dispatch/observation signed reviewed grant、schema-`8` command envelope、schema-2 signed target attestation（含 target schema `6`/`command-target-environment/v6`、required Host executable identities与 Docker v11 client/server TLS identity）、deployment-level exact route和 in-process Developer tool-session contract都有效，仍缺 remote MCP/authenticated provider server/session identity、具体 workload/Pod/container instance lifecycle/capture runtime evidence、TLS peer pin验证与 Docker API请求的同连接原子绑定、真实远程 Docker mTLS端到端验收和独立 durable anti-rollback；必须 drain到零。
9. 对其他 blocker 只能选择让旧版本完成、隔离整个 Job/operation、或按批准恢复流程处理。禁止直接改 status、lease、fencing token、expected/actual receipt、hash、payload 或删除 journal row，再重跑制造成功。
10. 保存 manifest raw bytes/hash、target-environment attestation/signature/trust-bundle raw bytes、evidence/trust-bundle hash、目标 image digest、deployment-route versioned object name、target 与 compatibility policy sequence floors 的控制面版本、可选 compatibility policy/signature/trust-bundle raw bytes与批准 digest、报告、stderr、exit code、workflow revision、CI run/attempt、runner/OIDC provenance、冻结/drain 证据和 SQL 身份审批/撤销记录。私钥、raw secret、签名输入、environment/tool catalog digest、signature、公钥、key ID、attestation ID 与 SessionId 不得进入报告。重跑必须保留全部 attempts，禁止覆盖失败报告或只挑最佳结果。
11. 通过后仍保持冻结，先创建新的 immutable、versioned deployment-route Secret并同步 patch API/Worker，再完成 Evaluation Gate与一次性单一 Worker版本部署；`subPath` 不热更新，禁止仅修改原 Secret或只 rollout一侧。上线后撤销临时 SQL 身份并按发布记录保留/轮换旧对象。完整 threat model 见 `docs/replay-contract-preflight.md`。
12. 本地 SQL/Docker 测试若因服务缺失而 skipped，只能作为仓库内静态/单元证据。只有 `.github/workflows/production-ci.yml` 在真实服务上执行所有 mandatory suites 且零强制 skip，才可把该次结果纳入生产验收；任何 skip 或静态替代都保持发布工单未验收。

本地 fake source、静态 query-shape 测试或因缺 SQL Server/Docker 而 skipped 的 integration test 都不是生产证据；production CI 中真实 SQL tests 的零 skip 只能作为仓库 CI Gate，仍不能替代目标生产 SQL 权限/锁/断连演练、目标 Host/Docker lifecycle、fingerprint 与 command-capture 验收。

### 7.3 发布前固定任务 Evaluation Gate

1. 从已评审、版本化的 suite 和受信 publisher 生成的 `coding-agent-evaluation-fixture-registry/v1` 创建单次候选运行；核对 registry 原始字节摘要、fixture bundle/object version 与 suite `fixtureDigest`，并在开始前冻结代码 commit、release/runner/Worker/sandbox image digest、provider/model ID 和所有影响采样的非秘密参数；
2. 在隔离、受信 runner 中把 fixture root 以只读方式挂载并执行全部 task。每个 suite task 恰好产生一个终态 Job 快照；Job 目录完成后转为只读，不得删除失败项、补入其他运行、重复任务后挑选最佳结果或从生产 Job 历史取样。运行结果还必须显示 suite/registry/fixture/Job 的 native no-follow stable-reader 未因平台能力而失败；Fixture root 必须在 registry 读取前固定 canonical non-link 的 Fixture-root native identity，并在 registry、递归枚举、每文件稳定读、最终复读与终末枚举前后重新核对；Job root 必须在首次枚举前固定 canonical non-link 的 Job-root native identity，并在枚举、每文件稳定读、最终复读与终末枚举前后重新核对；hardlink、目录 identity replacement、双读 identity/length/SHA-256 漂移、Job exact-set 变化或最终重读漂移任一命中都保持发布阻断；
3. suite 与 registry 放在 fixture root 外；Job root 与 fixture root 不得重叠；为 `${run_id}-${run_attempt}-${job}` 建立新的 attempt-unique canonical non-link artifact 目录，把 evidence 输出到两个 input root 之外。不得预创建同名文件；已有或竞态出现的目标必须保持原样并让 never-overwrite publisher 返回 code `5`。记录退出码：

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

4. `code=0` 才允许进入 API/Worker rollout；`2` 表示缺失/重复/未知调用参数，`3` 表示 suite/registry/fixture/Job invalid 或 cherry-picked input，`4` 表示阈值回归，`5` 表示读取/写入/权限/取消/平台/运行故障，全部保持发布阻断；
5. 校验 `coding-agent-evaluation-evidence/v2` 中 suite/input/registry SHA-256、suite 与 registry ID/version、`fixtureDigest == verifiedFixtureDigest`、fixture file/byte count、task 数量和 `InputValid=true`、`Passed=true`，并与 publisher、mount 和 runner 记录比对。不要手工改 evidence；
6. 将原始 suite/registry bytes、fixture bundle/object version与 publisher provenance、只读 mount/runtime identity、未裁剪 Job set 的不可变对象版本、evidence、代码和全部镜像 digest、构建 attestation、provider/model 配置、workflow revision、CI OIDC identity、时间范围与工单写入同一发布记录；registry/evidence/`SourceIdentity` 都不是签名或 provenance；
7. suite、registry 与 Job artifact 可能含 Prompt、路径、事件、命令输出或 provider payload，按敏感构建证据限制访问和保留。metadata-only evidence 不能降低原始 artifact 的保护级别；
8. 如果需要重跑，保留所有旧 attempt、退出码、artifact object version 和批准理由，再创建新的独立运行与输出目录；禁止删除/覆盖失败 evidence 或只上传通过的一次。若 code `5` 指向 existing/racing output、目录 alias 或发布后 stable reread 失败，隔离 runner 并保全目标与 `.coding-agent-evaluation-evidence-*` staging，不要清理后伪装成首次运行；
9. 当前仓库已实现内容寻址 registry verifier、suite/Job native stable-reader、集合终末复查与 evidence attempt-unique/never-overwrite publication；`production-ci.yml` 还在 `ubuntu-24.04` 上设置独立 artifact-custody step，精确运行 `EvaluationCommandTests`，Linux symlink/hardlink 能力缺失时必须失败而不是 skip。该 step 的固定 TRX 由 `if: always()` upload 使用 commit/run/attempt 唯一名称保存 14 天；缺失 TRX、hidden inclusion 或覆盖旧 artifact 会继续使 workflow 失败。只有该 GitHub-hosted step 的真实 run 日志可作为 Linux native-reader 证据；本地 workflow 静态合同和 Windows green 不能替代。仓库仍未提供受信 benchmark publisher/runner、真实 provider、批准 baseline、macOS 实机矩阵或 WORM artifact backend，因此本地构造 registry/Job、CLI 合同测试和 legacy summary 仍不能作为本步骤已完成的证据。详见 `docs/agent-evaluation-gate.md`。

### 7.3 API 升级

API 默认 2 副本，`maxSurge=1/maxUnavailable=0`：

```bash
kubectl -n "$NS" rollout status deployment/coding-agent-api --timeout=15m
kubectl -n "$NS" get rs -l app.kubernetes.io/component=api
```

验证：API Key、提交幂等、查询/SSE、审批 intent、SQL 连接、OTLP，以及 API admission route与发布记录 exact一致；同时确认新 API Pod没有 Worker日志、模型/Docker env、workspace/TLS mount。Conversation 写路径需验证跨 API/Worker 实例共享、Sequence 连续和增量分页。

API Deployment 的 `preStop sleep 15` 只用于让 endpoint removal/LB propagation 先发生；hook 完成后 SIGTERM 才触发 `.NET Host ApplicationStopping`，随后所有活动 SSE 立即取消 store/read/write/poll 并关闭。`terminationGracePeriodSeconds=120` 从 Pod termination 开始计时，因此 15 秒 hook 已占用其中一部分。rollout smoke 必须同时验证：未开始响应可得到 `503 + Retry-After + event_stream_stopping`；已开始响应关闭后按最后 cursor 在其他 ready Pod 恢复；Job 已删除时浏览器在 `404` 后停止；`streams.closed{outcome}` 只出现固定五值；Ingress/LB 不缓存、缓冲、改写或吞掉 `Retry-After`。本地 direct-controller/TestServer 合同不能替代真实 endpoint propagation、Ingress/LB drain 和 reconnect-storm 验收。

Durable 集群的幂等 smoke 必须覆盖 authority 竞态：在同一 `Idempotency-Key` 的 SQL ledger 已返回 `Running` snapshot、而持有 lease 的 Worker 本地已形成尚未通过 fenced `SaveLeasedAsync` 提交的 terminal projection 时，重复 POST 仍必须返回 SQL 事务 snapshot，不得由 API 进程 cache 提升为 `Succeeded`/`Failed`。随后由 winner 提交终态，再重放并确认收敛到同一 durable snapshot；若 replay 与直接 `GetAsync`/SSE 的 SQL 权威状态分歧，立即停止 rollout、冻结新提交并保全 Job、ledger、lease owner/fence 与事件证据。该 smoke 必须使用真实 SQL 和至少两个进程；本地 in-memory 回归不能替代。

Retry submission 的客户端与运维合同：该 endpoint 与 `POST /api/jobs` 共享 credential-partitioned `job-submission` fixed-window policy，限流在 Controller/幂等 ledger 前执行；收到该层 `429` 时不会创建 child 或 ledger。为一次逻辑 `POST /api/jobs/{parentJobId}/retry` 生成稳定 `Idempotency-Key`，在 timeout、断连、代理重试、响应丢失以及 `429/503` 后继续复用原 key；若响应带 `Retry-After`，必须等待后再重试。`Idempotency-Replayed: true` 只表示返回的是同一 child submission，不表示模型、Git、process、container 或其他外部副作用 exactly-once。`409` 表示同一 key 已绑定不同 parent/request，必须停止自动重试并按语义冲突调查，禁止换 key 掩盖；`400` 修正 header 后才可重新提交。无 key 的 retry 保持非幂等，生产控制面不应依赖它进行网络故障恢复。

真实 durable smoke 还必须在真实 SQL Server 与至少两个 API 实例上同时发起同一 retry key，并注入响应丢失、连接断开、`KILL SPID`、主备 failover 与 queue saturation：只允许创建一个 child，首次成功响应为一个 `Idempotency-Replayed: false`，其余等价响应为 `true`；跨 parent/request 冲突、admission failure、store failure 与 queue-full 都不得留下伪 ledger 或额外 child。若观察到多个 child、多个 `false`、digest 之外的 raw key 落库、replay 与 `GetAsync`/SSE authority 分歧，立即停止 rollout、冻结提交并保全 parent/child Job、ledger、fence、SQL transaction 与 HTTP 证据。本地 in-memory/file、fake store 或 synthetic fault injection 不能替代此 SQL/HA Gate。

运维查询只能通过公开 HTTP 查询/SSE 路径或直接受审 SQL 工具完成；不得新增或恢复同步 `AgentJobManager.Get`/`GetEvents` 作为“快速诊断”入口。当前 release contract 通过反射测试要求这两个 process-local cache 方法不在 public surface，生产代码必须继续只使用 `GetAsync`/`GetEventsAsync`。

### 7.4 Worker 升级

Worker Deployment 固定使用 `strategy.type=Recreate`，不允许旧/新 Worker Pod 重叠。升级前停止新提交，等待 active execution 完成或进入有证据的可恢复状态，确认旧 Pod 已终止后才允许新 Pod启动；SQL lease/fencing 仍是接管保护，但不能把它当作 mixed replay-contract 兼容层：

```bash
kubectl -n "$NS" get deployment/coding-agent-worker -o jsonpath='{.spec.strategy.type}{"\n"}'
kubectl -n "$NS" rollout status deployment/coding-agent-worker --timeout=15m
kubectl -n "$NS" get rs -l app.kubernetes.io/component=worker
```

验证：只映射 health、SQL claim/heartbeat、Docker mTLS、daemon identity pin、sandbox digest、模型调用、Git worktree、审批恢复和清理；还必须确认 Worker admission route与 API exact一致、legacy双 `NULL`/mismatched route Job不可 claim；新 Pod 启动前不得存在旧 Worker Pod。`AgentExecution__DockerInstanceId` 必须与此次 deployment 的 durable journal ownership 保持完全相同，不能用 Pod UID/name、进程 ID 或 rollout 随机值。`AgentExecution__DockerExpectedDaemonId` 也必须保持目标 daemon 的 exact pin；若此次升级同时更换 daemon，必须先完成独立的 Worker=0 迁移流程。

若切换 `Path`/`Explicit`：停止提交，把 Worker 缩到 0，确认 SQL 中没有 `Running`、`Integrating`、`ApprovalIntegrating` 或 `Rejecting`；对旧 `AwaitingApproval` 逐个完成、拒绝或隔离；全量部署单一模式后再恢复副本和流量。v1/v2 锁资源不互斥，禁止把这类切换当普通滚动升级。

若改变 durable command replay contract（当前 environment schema `2`、descriptor `command-execution-environment/host/v5|docker/v11`、lifecycle `command-execution/docker/v5`、capture `codingagent-command-capture/v1`、tool `dotnet-tool-command/v3`、durable schema `8` + target schema `6`/`command-target-environment/v6`），禁止版本重叠。Host v5绑定 clear-environment、timeout/output cap、working-directory identity和 executable logical-name/path/content/length。Docker v11绑定 stable instance、expected Engine ID、resource/network/log/capture、Docker executable、explicit-mTLS profile、CA unordered trust-set、leaf-first verified client chain、client leaf DER/SPKI、immutable TLS snapshot和 expected server leaf DER/SPKI双 pin；所有 Docker CLI调用使用 explicit globals与空进程环境，并在启动前通过 custom-root + hostname/SAN + `serverAuth` + fixed-time双 pin probe。修改 application/sandbox image、Docker client profile、client TLS material、server双 pin、timeout/output或 network/resource/log/capture policy都属于 replay-contract变更。先冻结提交并 drain Worker=0；schema `7` + Docker v10 + target schema `5`/v5、schema `6` + Docker v9 + target schema `4`/v4以及所有更早 tuple只允许 terminal historical/read-only，active historical operation由 current Worker fail closed。一次性部署单一 current版本，启动前完成生产配置审查、executable/client-chain/snapshot/server-peer双 pin readiness和 sandbox synthetic。probe与Docker CLI分离连接的有限TOCTOU、same-SID/admin边界、snapshot crash residue与真实Windows远程mTLS验收仍需独立记录。

### 7.5 回滚

API 与 Worker 分别回滚，不要把两者绑成一个不可观测动作。若回滚会改变 `SourceMutationLock` identity mode，先执行与升级相同的冻结、Worker 全 drain 和旧 checkpoint 处理，禁止新旧锁模式混跑：

```bash
kubectl -n "$NS" rollout history deployment/coding-agent-api
kubectl -n "$NS" rollout undo deployment/coding-agent-api --to-revision=<revision>
kubectl -n "$NS" rollout status deployment/coding-agent-api --timeout=15m

kubectl -n "$NS" rollout history deployment/coding-agent-worker
kubectl -n "$NS" rollout undo deployment/coding-agent-worker --to-revision=<revision>
kubectl -n "$NS" rollout status deployment/coding-agent-worker --timeout=15m
```

若已执行不向后兼容 schema、模型产生不可逆外部副作用或新版本写入旧版本不认识的 Payload，停止回滚并进入隔离恢复。回滚到旧 release 时必须恢复该 release 对应的 immutable route object name和 pins，并同步 rollout API/Worker；不能让新 route API 与旧 route Worker混合运行，也不能原地改 Secret。应用 rollback 不会撤销 SQL、Git、Docker 或外部 API 副作用。回滚时不得顺手更换 `DockerInstanceId` 或 `DockerExpectedDaemonId`：前者切换 ownership namespace，后者改变 environment fingerprint；新 Worker 都不能静默接管旧 identity。旧 Docker lifecycle v2 资源又没有 v3 instance/contract labels。若确需迁移任一 identity，必须冻结、Worker=0、逐项处置所有旧 `Prepared/Dispatched/Observed` operation 和遗留资源，不能把 NotFound 当作“未执行”后重发。`AgentExecutionOptions` 是启动期 snapshot，任何 backend/image/network/resource/identity 变更都通过重启和受控迁移生效。

## 8. 备份与恢复

### 8.1 备份范围

- SQL Server `agent` schema，包括 Job、Event、Conversation、幂等、lease/fencing 和审批 checkpoint；
- API 无持久卷；Worker 的 `HOME=/tmp`，该临时状态不纳入备份；
- `coding-agent-workspace` PVC：源码仓库、worktree 和未完成审批证据；
- 应用/sandbox 镜像 digest、ConfigMap、NetworkPolicy、PDB 和 Secret 版本元数据；
- Docker daemon managed container/volume 的 JobId 标签清单；缓存不是权威备份。

SQL 使用组织标准 full/differential/log、加密和跨故障域复制。至少每季度隔离恢复演练；备份成功不等于可恢复。

### 8.2 一致性备份

1. 暂停新提交；
2. 等待状态 1、6、7 清空，记录无法清空的 Job；
3. 把 Worker 缩到 0；
4. 确认 lease/heartbeat停止并记录数据库时间；
5. 把 API 缩到 0，避免 Conversation 和 intent 新写入；
6. 创建 SQL 一致性备份；
7. 创建 `coding-agent-workspace` PVC 与 SQL 时间点一致的 snapshot；
8. 保存镜像 digest、配置和 Secret 版本引用；
9. 先恢复 API 1 个 Pod验证，再恢复 Worker 1 个 Pod，最后 API 回到 2 个；
10. 恢复流量并记录 RPO/RTO。

无法 drain 的事故备份标记为 crash-consistent；恢复后必须执行 lease、审批、Git 和 Conversation 审计。

### 8.3 隔离恢复

1. 恢复到隔离 Namespace、隔离 SQL 和隔离 Docker daemon；
2. 阻断外部入口、模型公网和生产仓库写入；
3. 恢复 SQL 到选定时间点；
4. 恢复 `coding-agent-workspace` PVC，保持 UID/GID 1654 以及 `/workspace` 绝对路径；
5. 部署与备份兼容的旧应用/sandbox digest；
6. Worker保持 0，API先启动 1 个 Pod只做只读核对；
7. 验证 Job/Event、Conversation、workspace、Secret 版本和 schema；
8. 启动 1 个 Worker，观察过期 lease/decision recovery，禁止直接批量恢复；
9. 执行 Docker synthetic 和只读 canary；
10. 通过变更审批后切换流量，API恢复至少 2 副本。

## 9. 凭据和证书轮换

### 9.1 Agent API scoped credential

Agent API 轮换必须替换完整 credential instance，不能只增加一条裸 Key：

1. 生成全新的 32–4096 UTF-8 bytes 原始 Key，以及独立生成、不可由 Key hash 派生且全配置唯一的 canonical lowercase `CredentialIdSha256`；
2. 从旧 tuple 复制完全相同的稳定 `TenantIdSha256`、`PrincipalIdSha256` 和受审 scope。owner 或 scope 变化是授权迁移，不是普通轮换；
3. 在新的 immutable/versioned `coding-agent-api-secrets` 中发布完整 index `1`：`agent-api-credential-1-api-key`、`agent-api-credential-1-credential-id-sha256`、`agent-api-credential-1-tenant-id-sha256`、`agent-api-credential-1-principal-id-sha256`；ConfigMap 同时发布 index `1` 的 exact scopes。禁止半元组、只加 Key 或使用 legacy `agent-api-key-next`；
4. 只滚动 API，不滚动 Worker。确认 startup/readiness 通过，且 Production env 中没有 `AgentApi__ApiKey`/`AgentApi__ApiKeys__*`；
5. 分别用 current/next Key 读取同一 owner 的现有 Job、Events 与 Conversation，执行允许的控制操作，并用同一个 `Idempotency-Key` 验证 replay continuity；两个 resolution 的 credential ID 必须不同，但 owner、scope 和 principal rate-limit partition 必须相同；
6. 用另一个 owner 的 credential 访问上述 UUID，所有读取/控制统一为 `404`；用删除一个必要 scope 的 canary credential 验证 canonical `403 application/problem+json`，不得退化成 `404` 或进入 Controller 后才失败；
7. 更新调用方只使用 next Key，观察至少一个最长请求/SSE 重连窗口；随后删除旧 index `0` 的全部 tuple 字段并再次滚动 API，确认旧 Key 返回 `401` 而新 Key 继续访问原有 durable 资源；
8. 归档 Secret object/version、两个 credential ID、稳定 tenant/principal digest、scope、变更单和 HTTP/限流/幂等证据；绝不归档原始 Key。

限流验收至少覆盖：同 owner current/next Key 先后调用 `POST /api/jobs` 和 `POST /api/jobs/{jobId}/retry`（含反向顺序）必须共享同一个 job-submission quota 并返回 `429`，不能靠换 Key 或 retry 绕过；同 owner Key 也共享 global quota。不同 owner 使用不同 process-local principal partition；缺失与多个无效 Key 在同一直接 remote endpoint 上共享 fallback quota，无效流量耗尽后合法 principal 仍可调用；重复/混合凭据 fail closed；连续 `/health/live`、`/health/ready` 不受 quota 影响。多副本下还要从 Ingress 外部实测 deployment 总吞吐，确认当前 per-process limiter 的线性扩容边界；若 SLO 要求跨副本 global/tenant quota 或计费，接入与服务端 owner mapping 一致的受信 distributed limiter，不能接受客户端自述 tenant/principal。

### 9.2 Command-approval operator credential

operator credential 不是 shared Key，而是完整 `{ApiKey, CredentialIdSha256, ActorSha256, Role, ProjectScopeSha256, NotBeforeUtc, ExpiresAtUtc, RevokedAtUtc?}` 配置。身份模型必须分层记录：`ApiKey` 是 authentication factor；`CredentialIdSha256` 是独立生成、canonical lowercase 且全配置唯一的 credential instance ID，禁止由 API key 派生；`ActorSha256` 是稳定 principal；`AuthorizationSha256(actor, role, scope)` 是 authorization binding。同一 Actor 可以持有多个 role/scope binding，不能把 enterprise RBAC 错误收窄成“一人只能有一个角色/范围”。`Reader` 只能 list/get，`Denier` 可 list/get/deny，`Approver` 可 list/get/grant/deny；任何 role 都只能访问 exact scope。scope 使用 `SHA256(UTF8("explicit" + NUL + stable SourceIdentity))`，不能使用 `ProjectPath`、Pod mount path 或 Worker 本地路径；原始 `SourceIdentity` 不得包含凭据、连接串或个人信息。

operator 调用方只能发送配置的专用 Header `X-Agent-Command-Approval-Operator-Key`。请求只要出现 `Authorization` Header，无论其值是否为合法 operator key，resolver 都按 invalid 处理；不得让 gateway、sidecar 或通用 SDK 自动附加 ambient Bearer credential。上线前同时验证：专用 Header 成功；合法 key 放入 Bearer 被拒绝；专用 Header 与 Authorization 混用被拒绝；普通 Agent API key 在任一 operator 来源中均被拒绝。

每个 credential 的基础 UTC 窗口为 `[NotBeforeUtc, ExpiresAtUtc)`，生命周期必须为 900–86400 秒。可选 `RevokedAtUtc` 必须是 UTC、晚于 `NotBeforeUtc` 且不晚于 `ExpiresAtUtc`；实际有效终点是 `min(ExpiresAtUtc, RevokedAtUtc)`，已经缓存到当前请求的成功 resolution 也会在该终点重新 fail closed。Production `CredentialExpiryWarningSeconds` 固定 900 秒；每个配置 scope 在启动时必须有 active Approver 连续覆盖未来 900 秒。运行中最短 effective coverage 小于 900 秒时 `command-approval-operator-credentials` readiness 为 `Degraded`，coverage 归零或无 active credential 时为 `Unhealthy`；聚合 `/health/ready` 对两者都返回 `503`。Production 强制 `CredentialRevocationMode=SqlServer`，每个 operator HTTP 请求都重新读取 central ledger；health data 还报告 central revocation enabled/available、observed UTC、high-watermark 与 centrally-revoked 低基数计数，不包含 Key、Actor、credential ID 或 scope digest。central source 无法验证时 readiness 为 `Unhealthy`，operator 请求返回 `503`，不得回退到 configuration-only 认证。

轮换步骤：

1. 冻结新的 `RequireApproval` 提交，或明确记录本次 credential scope 内所有 Pending/Granted request，并确认至少还有一个独立 Approver 可以完成恢复；
2. 生成全新的至少 32 UTF-8 bytes API key，以及与 Key 无关的全新 canonical lowercase `CredentialIdSha256`；禁止从 Key 哈希生成 credential ID，也禁止复用 Agent API Key、旧 operator Key、旧 credential ID 或 source-binding HMAC Key；
3. 对“同一 authorization binding 的 Key rotation”，next credential 复制旧 credential 的 exact `ActorSha256`、role 与 `ProjectScopeSha256`，但使用新的 credential ID。若要给同一 Actor 新增/删除 role 或 scope，应创建独立 binding 并走授权策略变更，而不是伪装成 Key rotation；
4. 设置 UTC `NotBeforeUtc`/`ExpiresAtUtc`，正常 next credential 不设置 `RevokedAtUtc`。next 必须在旧 effective end 前至少 900 秒生效，自身基础生命周期不超过 24 小时；先校验 RFC3339、UTC offset、时钟同步和 planned rollout 时长；
5. 在受审 overlay 中增加 next credential index 的全部 required 字段。Key、credential ID、Actor 与两个窗口从 Secret 注入，role/scope 来自 API role ConfigMap；不得只预声明可选 Key、只补时间或制造半元组；
6. 在 Secret manager 发布新版本并滚动 API。若平台使用 Kubernetes immutable Secret，创建新的 versioned Secret object，并在同一受审 overlay 中原子更新所有相关 `secretKeyRef`；不要原地修改 immutable object；
7. rollout 期间确认 `/health/ready` 始终为 `Healthy`，再分别用旧/新 Key 验证同 scope pending list、detail 和该 role 允许的 grant/deny；两个 resolution 的 credential ID 必须不同，但 actor、authorization digest 与 rate-limit partition 必须一致；不允许的 action 为 `403`，另一个 scope 的 UUID 为 `404`；
8. 更新调用方只使用 next Key，等待旧 effective end；旧 Key 到期后应返回 `401`。不得在 next credential 已生效并验证前提前撤销旧 Key；
9. 移除旧 credential 的全部字段并再次滚动，确认 readiness 保持 `Healthy`；归档 Secret version、credential ID、稳定 Actor digest、role、scope digest、UTC 窗口、批准人、变更单和验证证据。日志和工单不得保存原始 Key 或原始 `SourceIdentity`。

中央 SQL 紧急撤销（Production 主路径）：

1. 立即冻结新的高风险审批调用和 credential 轮换变更，确认目标 `CredentialIdSha256` 是配置中独立生成的 canonical lowercase SHA-256；不要从 API key 重新计算或猜测 credential ID。若同一 scope 仍需持续审批，先准备独立 replacement Approver；没有 replacement 时接受 readiness 因 coverage 归零而排空，禁止强行保持流量。
2. 由与 API/operator/runtime 分离的 security-admin 数据库身份连接 SQL Server。该身份必须只属于 `coding_agent_command_approval_security_admin`；禁止使用应用连接串、migration owner、`sysadmin` 或临时给 operator/runtime 加表权限来完成日常撤销。
3. 选择稳定的 `ReasonCode`：UTF-8/ASCII 计 1–128 bytes、首尾无空白、只允许 lowercase `[a-z0-9._-]`，例如 `credential.compromised`。`RevokedByActorSha256` 必须是执行该安全动作的稳定 actor 的 canonical lowercase SHA-256，不是目标 credential owner，也不得从 API key 派生。
4. 执行并保存结果，不记录原始 API key：

```sql
EXEC agent.RevokeAgentCommandApprovalOperatorCredential
    @CredentialIdSha256 = '<canonical lowercase sha256>',
    @ReasonCode = 'credential.compromised',
    @RevokedByActorSha256 = '<canonical lowercase actor sha256>';
```

5. 首次成功返回 schema version、`RevocationSequence`、SQL 生成的 UTC `RevokedAtUtc` 与 `AlreadyRevoked=0`。使用完全相同的 credential/reason/actor 重放必须返回相同 sequence/time 且 `AlreadyRevoked=1`；这用于安全重试。SQL `51301` 表示输入不合法，修正输入后重试；SQL `51302` 表示该 credential 已有不同 immutable receipt，立即按审计冲突事故处理，禁止覆盖、删表或改历史行。
6. 不滚动 API，在 Ingress 外部对至少两个 API Pod 验证该 Key 的 list/detail/grant/deny 全部立即返回 `401`，其他未撤销 credential 仍按 role/scope 工作。随后检查 `/health/ready`：若 replacement coverage 足够应保持 Healthy；若被撤销的是唯一有效 Approver，则应为 `503`，这是预期的 fail-closed drain。
7. 在下一次受审 rollout 中仍发布新的 immutable/versioned API Secret：设置配置型 `RevokedAtUtc` 或直接删除旧 credential tuple，并原子更新所有 `secretKeyRef`。这是 defense-in-depth、scheduled revocation 与最终 secret hygiene，不得把 rollout 完成时间冒充 central revoke 生效时间。
8. 归档 credential ID、reason code、revoking actor digest、SQL sequence/time、exact replay 结果、变更单、Ingress 多 Pod HTTP 证据、readiness/OTLP 证据及后续 Secret object/version；绝不归档原始 API key、数据库密码或原始 `SourceIdentity`。

故障与回退处理：

- central query SQL timeout、连接失败、failover、network partition、procedure/schema/result drift 都必须使 operator 请求返回 `503` + `Retry-After: 1`，readiness 为 `Unhealthy/503`；不得切到 `ConfigurationOnly`、复用旧结果或临时关闭 startup validator。
- resolver 维护 process-local ledger high-watermark；观察到更小值表示可能发生数据库回档、连错库或 ledger 丢失，必须冻结入口、保全 SQL/backup/audit/evidence 并升级安全事故。该 watermark 不是外部可信 anti-rollback；禁止自动清零或通过重启全部 API 来规避告警，恢复必须由受控 SQL/安全流程证明 ledger 连续性。
- `coding_agent_command_approval_operator` 只能执行 query procedure，`coding_agent_command_approval_security_admin` 只能执行 revoke procedure，`coding_agent_runtime` 两者都不能执行；三者均不得直接 SELECT/INSERT/UPDATE/DELETE `agent.AgentCommandApprovalOperatorCredentialRevocations`。任何权限 canary 不满足都阻断发布。

Kubernetes base 当前声明 credential index `0`：required `ApiKey`、`CredentialIdSha256`、`ActorSha256`、`NotBeforeUtc`、`ExpiresAtUtc` 来自 `coding-agent-api-secrets` 的五个独立 key；可选 `RevokedAtUtc` 通过 `optional: true` 的第六个 `secretKeyRef` 注入，active Secret 不应创建该 key；role/scope 来自 API role ConfigMap。Secret example、scope 与时间值都是故意 fail closed 的 placeholder，不能原样应用。需要 overlap rotation 时，发布 overlay 必须增加 index `1` 的完整 required tuple，并通过同等 production-contract/mutation validation；base 合同不会替你生成轮换窗口。

legacy `AgentCommandApprovalOperator:ApiKey`/`ApiKeys` 在 operator enabled 时会阻断启动，不能作为回滚方案。当前 Production baseline 已实现 bounded credential window、显式 credential instance、central SQL-backed request-time revocation、append-only immutable receipt、multi-binding principal、overlap coverage、rollout-based scheduled revocation 与提前 readiness drain。仍未实现企业 OIDC/mTLS/PAM、自动颁发、双人复核、break-glass、硬件/外部可信 anti-rollback，也尚未完成真实 SQL failover/network partition 和真实 Kubernetes Secret rollout/Ingress 验收；不得描述为企业身份治理已经完成。

### 9.3 Source-binding HMAC Key

1. 使用至少 32 UTF-8 bytes 的随机可打印值创建 next Key，例如 `openssl rand -base64 32`；
2. 将它写入 `coding-agent-api-secrets/source-binding-signing-key-next`，只滚动 API，不滚动 Worker；
3. 用旧 Key 和 next Key 分别为同一 canary path/identity 生成签名，确认两者均可提交；确认篡改 path、篡改 identity、缺 header 均返回 400 且不产生 Job；
4. 更新受信源码控制面，使新签名只使用 next Key；普通 API 调用方不得获得该 Key；
5. 观察至少一个最长调用/重试窗口，确认没有旧 Key 签名流量；
6. 将 next 提升为 `source-binding-signing-key`，删除旧键并再次滚动 API；
7. 验证旧 Key 失效、Worker 环境无 `BindingSigningKeys`，并检查日志/trace/事件中没有签名泄漏。

轮换期间每一个已配置 Key 都必须不少于 32 UTF-8 bytes；混入一个短 Key 会使 API fail startup。binding signature 没有时效字段，撤销旧 Key 后，同一 path/identity 的旧签名才会失效。

### 9.4 模型 Key

只更新 `coding-agent-worker-secrets/openai-api-key`并滚动 Worker。先暂停新任务或确认模型调用可重试；API 不需要重启，也不得获得该 Key。

### 9.5 SQL 密码

API、Worker、migration 分开轮换：数据库先允许新凭据，更新对应 Secret，分别滚动并验证，再撤销旧凭据。migration 凭据平时可禁用，仅在批准窗口短时启用。

### 9.6 Docker mTLS

当前 production只支持一组 exact daemon server leaf+SPKI双 pin，不支持 overlap pin set，因此 daemon server certificate轮换必须走冻结与 drain，不能声明无停机：

1. 冻结新提交，停止新 Job/command admission；
2. drain所有 Worker与 active command到零，并用 Replay Preflight确认 active run/node/action为零；
3. 在受信 release boundary从新 daemon certificate原始 bytes计算 leaf DER SHA-256和 public-key SPKI SHA-256；禁止 TOFU，也禁止在 mismatch后从当前网络端点自动采集并信任证书；
4. 若同时轮换 client chain/CA，先在离线验证边界证明 leaf-first chain使用 configured CA custom-root可构建、具备 `clientAuth`、禁用 certificate download且 private key匹配首张 leaf；daemon可临时信任新旧 client credential，但 Worker仍不得旧新 replay tuple混跑；
5. 在同一批准变更中同步更新 daemon certificate、`coding-agent-docker-client-tls-v0000`（如适用）、Worker ConfigMap中的 `AgentExecution__DockerExpectedServerLeafCertificateSha256` 与 `AgentExecution__DockerExpectedServerPublicKeySpkiSha256`、target-v6 descriptor/attestation、reviewed manifest和 deployment-route evidence；
6. 一次性部署单一 Worker版本；不得让旧新 server pin配置同时 claim同一 journal；
7. readiness必须通过 executable identity、client-chain/snapshot、hostname/SAN、configured-CA custom-root、`serverAuth`、server leaf+SPKI双 pin、Engine ID exact-match和 sandbox image synthetic；
8. 全部证据归档后才恢复提交。

同一 public key续签也会改变 leaf DER，因此两个 pin必须一起更新，且旧 leaf mismatch应 fail closed。证书/key/path/digest不得写入普通日志、`kubectl describe`附件或工单；仅记录批准的非敏感 evidence引用。TLS probe与 Docker CLI各自建立连接，轮换验收仍需记录有限 TOCTOU。

### 9.7 Deployment-route evidence / trust bundle

1. 保持新提交冻结，准备 exact evidence、detached signature、public trust bundle 与 reviewed replay manifest raw bytes；离线签名私钥不得进入 cluster、CI artifact、runtime 或 Secret；
2. 从受保护控制面固定 evidence/trust-bundle/replay-manifest raw-byte SHA-256、exact sandbox image digest、minimum attestation/trust-bundle sequence 与审批记录；
3. 创建新的 `immutable: true` versioned Secret，例如 `coding-agent-deployment-route-v0001`，只包含 `evidence.json`、`signature.json`、`trust-bundle.json`、`replay-manifest.json`；
4. 同一变更同时 patch API/Worker Deployment 的 object name 与共享 ConfigMap pins，先做 server-side dry-run，再按 API rollout 与 Worker `Recreate`/drain顺序发布；`subPath` 不热更新，禁止原地修改旧 Secret；
5. 验证两个进程 admission route exact一致、API 新 Job frozen route正确、当前 Worker只 claim exact-route Job；注入 missing file、digest drift、单边 rollout与 route mismatch时必须 fail closed；
6. 保留旧对象直到回滚窗口关闭和所有旧 route Job完成/隔离，再按组织 retention删除。route digest不得写入公开报告，Pod name/UID、Deployment名、image tag和环境变量不得充当 route。

当前证明仅到 deployment-level signed route；它不认证具体 Pod UID、containerID、imageID、node或 container lifecycle/capture。若未来引入 projected ServiceAccount token、TokenReview或 SPIFFE/SPIRE，必须作为独立 workload-identity证据审查，不能把它们自动等同于 durable replay route。

### 9.8 Archive / evidence / custody keys

archive encryption key、retention binding key、verification evidence key 与 custody receipt key 必须是四个不同的实际 key material、四个 inventory item 和独立 rotation/escrow policy；仅使用不同环境变量名不够。轮换 custody/evidence key 时先冻结新 receipt，保留旧 key version 直到所有受保留 receipt/evidence 完成抽样复验或迁移；不得通过覆盖旧 receipt 伪造轮换。部署到新 EventArchive artifact 前先 drain custody verifier，因为当前 receipt recorder exact-artifact check 不支持 mixed-version rolling overlap。

## 10. PDB、节点维护与灾难演练

API PDB `minAvailable: 1` 允许 2 副本中自愿中断 1 个；节点维护前仍应确认两个 API 分布在不同节点/故障域。

Worker默认单副本且 PDB `maxUnavailable: 0`，会阻止自愿驱逐。维护有两种批准路径：

- 先验证 Conversation/lease 并把 Worker扩到 2，等新 Pod ready 后 drain；或
- 暂停提交、等待任务完成、把 Worker缩到 0，再按维护窗口处理 PDB/节点，维护后恢复 1。

不要为方便 drain 长期删除 PDB。`unhealthyPodEvictionPolicy: AlwaysAllow` 允许不健康 Pod 被驱逐恢复，但不替代事故判断。

至少季度演练：

- 向 Worker 发送 SIGTERM，分别演练 deadline 内完成和 deadline 后 forced drain，核对停止 claim、heartbeat、fenced run requeue 与 decision recovery；
- 强杀 Worker并观察 lease/fencing 接管；
- API 单 Pod和整组故障；
- SQL 断连、故障转移和恢复；
- 同一 Developer 候选在不同 Worker/不同物理 mount path 下接管：restore/build Verified receipt 不重复执行，test unknown dispatch 进入 ManualRecovery，旧 fence 无法写入；
- Developer 多文件 edit 在第一文件 Verified 后强杀：新物理 session 重物化已完成文件并继续后续文件，`session.Changes` 完整重建；同时注入 before/after 之外的物理状态，确认整次 Apply fail closed 且不执行后续文件；
- 正式 `PatchApplier.ApplyPatchSetAsync` 在部分 apply 和部分 rollback 后强杀，由另一 Worker/另一物理项目路径接管：先完成全 affected-set preflight，再按 comparison-aware v2 receipt 重物化/继续；BOM-aware 比较、input/receipt drift、ambiguous state 与 lease loss 均 fail closed；同时记录 lease 检查与 OS rename/delete 非事务窄竞态；
- 在真实 SQL + Git + 至少两个 Worker + RWX/mount 上强杀 custody guard、Worker Pod 和节点：覆盖 patch/validation/commit-object、CAS 前只释放 HEAD guard、CAS 后 HEAD guard 重获失败、index guard 全程保持、takeover acquisition conflict，以及硬杀残留 `HEAD.lock`/`index.lock` 的人工处置顺序；确认 `source-worktree-custody-unavailable`/`source-worktree-custody-lost` 后没有 rollback 或重复 CAS；
- 为终态 Job 构造多页事件，使用 `Last-Event-ID` 和显式 `after` 断线重连，验证无漏页、允许按序去重、已有页连续排空且终态空页关闭；
- 在接近容量目标的大终态历史和活动 Job 集合上重启 API/Worker，验证启动只加载非终态 Job/最近事件，记录启动投影时延、内存、page latency、索引与执行计划；
- 使用真实 SQL snapshot/quiescent source 运行 retention plan 与 `EventArchive create`，复制到 immutable storage 后在 copy 上用 archive key 独立 full verify 并生成 authenticated evidence；撤离 archive key 后再用 `verify-evidence` 核对 object version 对应的 encrypted bytes，注入 segment/manifest drift、额外 entry、错 evidence key并确认 fail closed；随后使用受保护发布的 `CodingAgent.EventArchiveRestore`、独立写入身份、strict runtime-policy expectation 与组织 key 签署的 DSSE/in-toto observation 恢复到 marker-bound 空库，核对 v3 prepared receipt、commit 后 readback、v4 evidence 与应用只读兼容。对 trust digest pin、key/observation revoke、有效期、policy mismatch、observation/bundle sequence rollback、sentinel secret、writable mount 与 egress escape做负测；另注入 final evidence publication failure，使用独立 `coding_agent_event_archive_restore_recovery` SELECT-only identity运行 `recover-evidence`，验证 write-capable identity 被拒绝，archive/target/receipt/policy/DSSE/trust-bundle 前后不变并再次 `verify-evidence`。当前仍没有 delete executor；禁止把 File/synthetic observation、prepared receipt、signed statement 或 recovered evidence 当成真实 SQL/Kubernetes observer/HA/RTO/RPO 演练或删除授权；
- 在真实 SQL Server 中验证 `file/* -> file.result`、`process/command -> command.result`，交叉错配和持久化 ObservationType 漂移均被拒绝；
- Docker daemon 断连、证书过期、镜像缺失；
- 模型 401/429/超时；
- approve 在 `Prepared`、Git dispatch/Observed/Verified、`RepositoryIntegrated` 后崩溃；另在 Verified 后外部 reset/force update 或 receipt mismatch，确认升级 `ManualRecovery`、保留 hash/event 且不重复 cherry-pick；
- reject 清理中断；
- 32 路跨实例 Conversation 并发写、SQL deadlock/超时和 Payload 元数据损坏告警；
- SQL（含 Conversation）+ Worker PVC 隔离恢复；
- Agent API、source-binding HMAC、模型、SQL、Docker 凭据独立轮换；
- API/Worker 独立升级和回滚。

演练记录 RTO、RPO、重复副作用、数据丢失、残留资源和告警时延。任何重复仓库集成、无法解释的 fencing token、Conversation sequence 异常或 API 执行面越权都阻断上线。

## Current replay tuple 与运行时 TLS 边界

- 当前 replay tuple固定为 durable command schema `8`、environment schema `2`、Docker descriptor `command-execution-environment/docker/v11`、target schema `6`与 `command-target-environment/v6`。reviewed manifest raw bytes的 SHA-256固定为 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。durable schema `7` + Docker v10 + target schema `5`/`command-target-environment/v5`以及 durable schema `6` + Docker v9 + target schema `4`/`command-target-environment/v4`仅允许 terminal historical/read-only；current Worker不得领取或接管使用任何 historical tuple的 active operation。
- Docker v11把 CA bundle解释为 unordered trust-set，把 client certificate chain解释为 ordered leaf-first verified chain；第一个 client certificate必须与 private key匹配，并绑定 client leaf DER与 public-key SPKI digest。private-key bytes不进入 durable hash，Docker CLI只消费进程生命周期内创建的 private read-only regular-file snapshot。snapshot root固定为版本化 `docker-tls-snapshots-v3`：root只允许`.custody.lock`与最多256个`tls-v1-{pid}-{processStartUtcTicks:x16}-{64-lowercase-hex nonce}`实例目录；实例exact布局为`owner.lock`、`ca.pem`、`cert.pem`、`key.pem`。`.custody.lock`以排他lease串行化reap/create，`owner.lock`以`FileShare.None`持有到provider Dispose/进程退出；reaper只在目录至少5分钟、PID+精确进程启动时间（Windows可用时再比对session ID）证明incarnation已失效、且能取得owner独占custody后删除，也可清理满足安全partial布局且无owner marker的中断创建；live、too-young或仍持锁目录保留，future timestamp、malformed/unknown metadata、权限/布局/容量漂移全部fail closed。v2 namespace不被v3自动采用或删除。Unix root/实例目录为`0700`、PEM/`owner.lock`为`0400`、`.custody.lock`为`0600`；Windows root/实例目录使用owner=current SID的protected exact DACL，PEM/`owner.lock`只给普通owner `Read|Synchronize`，`.custody.lock`给owner full control，SYSTEM/Administrators保留`FullControl`。每次解析在读取前后重新验证权限、regular non-reparse exact布局、证书/私钥语义与identity。v11还要求daemon server leaf DER SHA-256与server public-key SPKI SHA-256双pin；TLS probe失败时Docker CLI invocation为零。当前限制必须保留：同一服务SID/admin仍是信任边界；Unix advisory/file-share lock不能抵御同UID恶意非协作进程；未知或畸形residue会保留并阻断新snapshot，需operator处置；5分钟门槛意味着crash后不会立即回收；Dispose cleanup仍为best-effort；probe与Docker CLI仍是两条TLS连接；真实Windows服务SID+remote mTLS daemon现场验收仍未完成。
- Kubernetes TLS 输入必须来自三套隔离的 versioned immutable Secret：Docker Worker、API OTLP 与 Worker OTLP。API/Worker OTLP client identity 禁止复用，CA PEM 只能含公开 certificate。source 只挂给 non-root initContainer；materializer 以 UID:GID `1654:1654` 写入 `medium: Memory` 的 snapshot，并验证 `ca.pem`、`cert.pem`、`key.pem` 为 `1654:1654`、mode `0400` 的 regular non-link files。应用容器只读挂载 materialized 目录，不直接挂载 source Secret；轮换必须创建新版本对象并 rollout。
- target-cluster acceptance schema `coding-agent-kubernetes-target-acceptance/v10` 必须 exact 绑定 `--expected-docker-client-tls-secret`、`--expected-api-otlp-client-tls-secret`、`--expected-worker-otlp-client-tls-secret`，并逐 Pod 证明每个 TLS materializer 的 init status 数量/顺序/名称 exact、零 restart、空 lastState、唯一成功 terminated 状态、批准 application digest 与 SHA-256 runtime imageID；任一 waiting/running/ambiguous/extra/missing/drift 都阻断发布。
- real cluster gate 除四个 server-side dry-run admission 输入外，还必须在 kind 的真实 kubelet 上运行隔离 TLS materialization probe；evidence schema 为 `coding-agent-kubernetes-cluster-admission/v3`，且 `runtimeTlsMaterializationProbe=true`。独立 artifact lifecycle schema 为 `coding-agent-kubernetes-cluster-admission-artifacts/v1`，要求 attempt-bound terminal status、逐文件 length/SHA-256、递归 kind diagnostics 安全扫描、cleanup evidence 与 workflow finalizer；仅 finalizer outcome success 时允许 fail-closed 上传。该 probe 不启动 production Worker，不验证证书语义，也不验证 production CNI/CSI；因此不能替代真实生产集群或真实远程 Docker mTLS 验收。

## 11. File/local cancellation 与 cleanup reaper 事故处置

本节只适用于单进程开发、测试或受控恢复。Production多副本必须使用SQL durable lease/fencing；不得把共享PVC上的File provider或`reaper.lease`当作distributed queue/leader election。

### 11.1 queued cancellation persistence failure

症状：queued Job已从本地FIFO消失，cancel请求返回错误，replacement持续queue-full或`coding_agent.job_submission.local_admission_unavailable`增长。

处置：

1. 不要手工释放semaphore、删除Job snapshot或重启后直接认定取消成功；保留日志、Job snapshot和事件证据。
2. 确认进程仍存活时，对同一Job重试cancel。实现会重用terminal/pending state再次持久化；成功后才清pending并释放slot。
3. 若进程已崩溃/重启，以磁盘durable snapshot为准。旧snapshot仍为`Queued`时，startup recovery可能重新入队；失败的原cancel请求没有durable acknowledgement。
4. 在允许replacement前，验证旧Job已有durable terminal snapshot、FIFO中无旧JobId、pending已清且slot只释放一次。Worker曾取得availability token时也必须证明没有提前释放。
5. 若需要多副本或跨进程取消权威，停止File模式并迁移到经真实SQL Gate验收的durable cancellation/lease路径，不要通过扩大`MaxQueueDepth`绕过。

冻结的正确顺序：

```text
terminal/pending → remove FIFO → retain slot → persist → clear pending → release slot
```

### 11.2 cleanup reaper lease contention 或残留

症状：cleanup sweep返回全零并出现`reaper-lease-unavailable`，或者`developer-session-cleanup/reaper.lease`保留在磁盘。

处置：

1. 保留的regular lease文件本身不是故障；ownership由打开的`FileShare.None` handle决定。先确认是否有另一个本地reaper正在执行，不要仅因文件存在就删除。
2. 正常竞争loser返回零结果，不执行reconcile/claim/delete；等待owner sweep结束后再运行。持续竞争需要检查进程重叠、sweep耗时、I/O阻塞和服务重复启动。
3. owner进程退出或崩溃后，OS应关闭handle；下一次sweep可复用保留文件并取得lease，再执行stale-claim recovery。禁止用时间戳猜owner并强删活跃claim。
4. lease path若变成directory或reparse point，系统fail closed。隔离路径、保全取证、修复文件系统/权限后再恢复；不要让应用自动跟随link。
5. 若看到`quarantine-disappeared`，通常表示scan snapshot已过期且目录先被删除；确认没有重新生成custody record即可。若反复出现，检查是否存在未协调的外部清理器。
6. 该lease不能解决多节点/RWX并发。发现多个Pod使用File cleanup时立即冻结相关操作，缩容到单owner并迁移到SQL durable claim/fence；本地`FileShare.None`结果不得作为跨节点安全证明。

当前验证证据位于`artifacts/test-results/workspace-cleanup-reaper-lease`和`workspace-cleanup-reaper-lease-full-gate`：cleanup `92/92`、并发重复`25/25`、Unit `1736/4 skipped`、Integration `1125/388 skipped`、Python `773/27 skipped`、Release `0 warnings / 0 errors`。真实SQL/Docker/live Kubernetes、多副本/failover/RWX和长期soak尚未现场验收；Windows主机无Bash，未独立执行`bash -n`。

Replay tuple保持`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256`bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## Kubernetes

API 可用性容量由唯一的 `coding-agent-api` `autoscaling/v2` HorizontalPodAutoscaler 管理：`minReplicas=2`、`maxReplicas=8`、CPU utilization 目标 65%，scale-down 稳定窗口 600 秒。发布前必须确认 metrics API 可用、HPA `AbleToScale`/`ScalingActive`/`ScalingLimited` 条件健康且 `observedGeneration` 不落后；HPA 存在但 metrics 不可用不算验收通过。Worker 不得配置 HPA，仍由单副本、Recreate、RWOP 与 Worker-local cleanup custody 共同 fail closed。

 Worker workspace custody（生产边界）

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

## 12. Developer receipt signing readiness、pre-claim admission 与轮换事故处置

### 12.1 告警判定

Worker 的 `/health/ready` 中 `developer-receipt-authentication` 应长期为 `Healthy`。以下状态均按生产事故处理：

- `Degraded`：当前 signer 仍可签名，但 trust bundle 到期或 signing key 计划撤销已经进入 `604800` 秒（七天）warning horizon；聚合 readiness 为 HTTP `503`，pre-claim gate 同时停止新的 run/decision claim，应立即开始轮换，不得等到到期日；
- `Unhealthy` + not-yet-valid：新 bundle 的生效时间在未来，或节点时间/材料配置错误；pre-claim gate 停止新的 run/decision claim；
- `Unhealthy` + expired/inactive：bundle 已到期、key 已撤销/inactive，不能再签发新的 Developer verification receipt；pre-claim gate 停止新的 run/decision claim；
- `Unhealthy` + unavailable：认证关闭、signer disposed、材料加载/状态读取失败或能力字段不一致；pre-claim gate 停止新的 run/decision claim；
- Production Worker 未注册该 check、API host 注册该 check、warning horizon 不是 `604800` 秒：视为部署合同漂移，阻断发布。

health response 只允许低敏感度布尔值与 trust bundle sequence。不要把 key ID、material path、digest、PEM、private key、签名或异常正文复制到日志、告警标签和工单。

运行期 admission reason 只允许 `developer-receipt-authentication-expiring`、`-not-yet-valid`、`-expired`、`-signing-key-inactive` 与 `-unavailable`。deny retry 为 30 秒，并受既有 Worker admission poll 控制；不得通过缩短 warning horizon、关闭 authenticated finish policy 或绕过 gate 来恢复吞吐。由于 claim 前没有可信任务类型，当前是 Worker 级 global fail-closed，会暂停所有新的 run/decision claim，而不仅是 Developer 工作。

### 12.2 `Degraded` 预防性轮换

1. 冻结 signing/trust 配置的其他并发变更，记录变更单、当前 Deployment revision、旧 Secret object/version、批准的 bundle sequence 与到期/计划撤销 UTC；
2. 离线生成新 signing key 与 trust bundle，验证新 public key、active/revocation window、bundle validity、严格递增 sequence 和私钥匹配；私钥只进入批准的 Secret 系统；
3. 创建新的 immutable/versioned `coding-agent-developer-receipt-signing-vNNNN` 与 `coding-agent-developer-receipt-trust-vNNNN` Secret。不得 patch/覆盖旧 Secret；
4. 更新 `DeveloperReceiptAuthentication__TrustBundleSha256`、`DeveloperReceiptAuthentication__MinimumTrustBundleSequence` 和 Worker Deployment 的两个 exact Secret 引用；保持 `Enabled=true`、`ExpirationWarningSeconds=604800` 与 authenticated/fresh finish policy开启；
5. 先运行 repository/Kubernetes static contracts，再执行受控 Worker rollout。当前 signer 不支持热加载，Secret 或 projected volume 更新后必须 restart/rollout；
6. 逐 Pod 检查 `/health/ready` 为 `200`，确认 `developer-receipt-authentication=Healthy`、can-sign/bundle-valid/key-active 为真且 sequence 等于批准 inventory；确认 runtime admission deny metric停止增长、run/decision claim 在有界重试后恢复，再执行一个隔离 Developer canary，验证 build/test/final-patch authenticated receipts 能正常完成；
7. 观察至少一个完整业务窗口，无旧 revision Pod、无 mixed sequence、无 finish receipt rejection 后再结束变更。旧 public trust material必须保留到所有历史 receipt 的验证/保留窗口结束；旧 private key按批准 custody 流程撤销/销毁。

### 12.3 `Unhealthy` 紧急处置

1. 保持受影响 Pod unready，并验证 `developer-receipt-authentication-*` runtime admission deny metric持续出现、新的 run/decision claim 计数保持为零。已有 active execution 继续心跳/收尾是当前合同的预期，不要把它误判为新 claim；若 capability 已拒绝后仍出现新的 claim，立即按 P0 admission 回归升级，必要时将 Worker 缩到 `0`；
2. 保全受影响 Pod UID/revision、UTC、低敏感度 health data、Secret object/version、ConfigMap revision、bundle sequence 和 Kubernetes events；不要导出私钥或把原始 material附到工单；
3. 区分 not-yet-valid、expired、revoked/inactive 与 unavailable。校验节点时钟、approved bundle validity/revocation、Secret 引用、digest 与 minimum sequence；禁止先读取 live 值再回填“expected”自证；
4. 如果上一套 versioned signing/trust material仍在有效期、未撤销且与历史合同兼容，可按批准 rollback同时恢复完整的 Secret 引用、digest、minimum sequence与 Deployment revision；不得只回滚私钥或只回滚 trust bundle；
5. 如果上一套不再有效，按 12.2 创建全新的 versioned pair并 rollout。不要延长已经签署的 bundle、改撤销时间、降低 sequence、关闭 authentication/fresh finish policy或把 warning horizon改短来恢复 readiness；
6. 逐 Pod验证 `Healthy` 后等待下一次有界 admission 检查恢复领取，再小流量恢复 Worker，检查新任务没有复用旧 process/material。确认在事故窗口内进入 finish 的任务能安全重试或走 durable recovery，禁止手工伪造 receipt；
7. 事故复盘必须包含：为何七天预警未完成轮换、是否存在 mixed sequence、pre-claim deny 后是否仍出现新 claim、active execution 如何收尾、是否发生真实签名失败、历史 receipt 验证是否受影响，以及 HSM/KMS/external signer、超时/熔断或跨副本一致性是否需要后续加固。

### 12.4 证据边界

readiness 与 pre-claim gate 共享同一进程本地 capability evaluator：前者投影部署健康，后者阻断新的 durable/local run 与 decision-recovery claim。它们不执行虚假签名，也不取消 active execution。active execution 中途失去 signer 时，应用现在会 fail closed、保留 durable RunAttempt/step/command 事实并调度 delayed fenced recovery；但该代码级合同仍不证明私钥由 HSM/KMS保护、外部 signer SLA、Kubernetes rollout 无混跑、所有副本 sequence一致、长期 outage/soak、HA/灾备或真实轮换已经通过。上述项目必须使用独立 staging rollout、故障注入、跨副本证据和灾备演练。

冻结 Replay tuple 不得修改：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 12.5 Active execution signer recovery

当 `coding_agent.developer_receipt_signing.recoveries` 增长或 Job 出现 `job.developer-receipt-signing-recovery-scheduled` 时：

1. 先确认这是 active execution 的 authenticated receipt signer 暂时不可用，而不是新 claim 绕过 pre-claim gate。记录 JobId、RunId、RunAttemptId、当前 Deployment revision、Pod UID、低敏感度 capability reason、bundle sequence 与 UTC；禁止采集私钥、PEM、签名或 provider 原始异常正文。
2. 核对 durable snapshot：`Status=Running`、`RunStatus=Planning`、`NextAttemptAt` 非空、`CompletedAt/FailureReason/FailureCode` 为空，存在 recovery event，且没有 `job.failed` 或 `job.manual-recovery-required`。RunAttempt 应仍为 `Running`。
3. 核对当前 Job lease 已释放。`NextAttemptAt` 到期后 replacement Worker 必须取得更高 fencing token并沿用同一 RunId/RunAttemptId/attempt number；如果旧 fence仍能写入，按 P0 fencing violation 处理。
4. 核对 Developer durable journal：触发故障前已完成的 restore/build/test command operation 应保持 `Verified`，Developer step 应保持 `Prepared`；恢复后 physical dispatch count 不得增加，只允许补 authenticated receipt与后续 observation。
5. 按 12.2/12.3 恢复完整 versioned immutable signing/trust pair并 rollout，或按 external signer/HSM/KMS 的批准 runbook恢复服务。不要手工重试/复制 Job、删除 command/step journal、伪造 receipt、允许 unsigned downgrade、降低 minimum sequence或关闭 authenticated/fresh finish policy。
6. 若用户要求取消，提交正常 durable cancellation。cancellation intent应允许 store绕过 recovery not-before进入 fenced cancellation；不得直接删除 Job row或 workspace。
7. signer 恢复后确认 recovery metric停止持续增长、Job 最终成功或按正常 deadline/cancellation合同终态化、`NextAttemptAt` 被清空、RunAttempt只产生一次合法 terminal transition，且 receipt authentication/freshness验证通过。

以下任一情况立即升级：recovery event 后 lease 未释放；`NextAttemptAt` 逾期超过两个 Worker poll 周期仍无 takeover；同一已验证 command被再次物理执行；出现 unsigned Production receipt；RunAttempt被错误标记 Failed/ManualRecovery；低敏感度边界泄露 provider/key/material信息；多个副本使用不一致 trust-bundle sequence；或 outage 逼近冻结 run deadline。

冻结 Replay tuple 不得修改：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 12.6 External signer 异常分类与取消处置

若未来启用 external signer/HSM/KMS，值班必须先区分三类结果：

1. **用户/host cancellation**：应表现为 cancellation intent/`OperationCanceledException`，不得出现 `job.developer-receipt-signing-recovery-scheduled`。若取消被改写成 provider unavailable，立即回滚 adapter；这会让用户取消进入错误的 30 秒重试循环。
2. **已分类 transient provider outage**：adapter 内部转换为固定、无 inner 的 `DeveloperReceiptAuthenticationProviderUnavailableException`，workflow 再投影为 `developer_receipt_signing_unavailable`。按 12.5检查 lease release、not-before、same RunAttempt takeover 与 command non-replay。
3. **permanent/unknown/programming failure**：认证/授权、invalid key/version/algorithm、`ArgumentException`、canonicalization、配置错误、未知 SDK exception不得进入 transient recovery。它们应按既有 terminal/manual-recovery合同暴露低敏感度 stable code并触发发布阻断。

出现下列信号时视为 adapter 合同违规：

- Job/event/observation/普通日志出现 provider endpoint、key URI、request ID、HTTP/RPC body、credential、PEM、signature、receipt subject或 SDK exception正文；
- raw `TimeoutException`、`HttpRequestException`、RPC/provider exception越过 adapter进入 workflow；
- cancellation 后 recovery metric增长；
- async signer退回同步阻塞，Worker thread pool排队/claim heartbeat受损；
- `Verify` 在 replay/finish 时访问远端 provider；
- recovery snapshot写入后 250 ms 内提前再次执行，或 `NextAttemptAt` 初始剩余时间明显低于固定 30 秒合同；
- 429/503故障导致进程内 hot retry与 durable retry叠加，超过 frozen execution deadline。

处置顺序：停止新 claim并保留 active lease证据；检查 adapter/provider低敏感度 metrics 与 provider-side audit；确认 caller token、per-call deadline、SDK retry count和stable classification；恢复 provider或 rollout到已验证版本；不要打印原始 exception、降低 authentication、改写 Job、删除 journal或手工补签。恢复后运行 authenticated receipt local verification、same-attempt takeover与 cancellation fault injection，再逐步开放 Worker。

当前仓库没有具体 external provider adapter，因此本节是上线前硬合同，不是已完成现场能力。进程内 ECDSA 的现有 runbook仍为当前可部署路径。

冻结 Replay tuple 不得修改：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 12.7 Signer recovery budget耗尽处置

触发条件：出现 `job.developer-receipt-signing-recovery-exhausted`、`coding_agent.developer_receipt_signing.recovery_exhausted` 增长，或 Job 已进入 `ManualRecovery` 且 `DeveloperReceiptSigningRecoveryCount > AgentJobs:DeveloperReceiptSigningRecoveryMaxAttempts`。

处置步骤：

1. 立即冻结新提交和新 Worker claim，保留 Job、RunAttempt、lease/fencing、step/command journal与 provider-side audit evidence；不要删除 row、重置 recovery count、修改 `NextAttemptAt`、复制 Job或手工补签。
2. 核对 authoritative snapshot：`NextAttemptAt` 必须为空；存在一次 `job.developer-receipt-signing-recovery-exhausted`；RunAttempt最终为 `ManualRecovery`；不应有后续 scheduled event、orchestrator claim或 verified command redispatch。重复 exhaustion/finalization按 P0 durable-state violation处理。
3. 记录低敏感度信息：Job/RunAttempt ID、durable recovery count、配置 max、最后一次 scheduled attempt/due time、Worker instance、fencing token、provider family/stable classification、Deployment revision与 UTC。禁止复制 endpoint、key URI、request ID、credential、PEM、signature、receipt subject、HTTP/RPC body或 raw SDK exception。
4. 判断根因：provider长期 unavailable/rate-limit、credential expiry、key disabled/revoked、network/DNS/TLS、adapter版本错误、timeout/retry预算错误或 trust-bundle rollout漂移。未知/永久/认证授权错误若被当作 transient累计，先回滚 adapter并按分类合同缺陷处理。
5. 恢复 provider和完整 versioned immutable signing/trust pair，在隔离 staging完成 authenticated sign/verify、caller cancellation、deadline、429/503/session loss、mixed old/new bundle与 same-attempt takeover。不要仅凭 readiness恢复就直接重开 exhausted Job。
6. 人工恢复必须走批准的 ManualRecovery流程：先证明既有 `Verified` command与 workspace事实完整、没有未知副作用，选择受控恢复/终止策略并记录 change ID。任何恢复都不得把 count清零后自动 replay；需要新的执行时应创建符合既有 retry-lineage/idempotency合同的新任务。
7. 逐步恢复 claim后监控 recovery scheduled/exhausted counter、delay histogram、lease takeover、command dispatch count、thread-pool/connection占用和 provider audit。再次增长立即回滚并保持 admission frozen。

以下情况升级为 P0：exhaustion 后 Job仍被自动 claim；`NextAttemptAt` 非空或被未来 due time覆盖；同一 RunAttempt出现多个 manual-recovery terminal transition；verified command再次物理执行；caller cancellation消耗 recovery budget；普通日志泄露 provider/key/material；或为恢复服务关闭 authenticated finish policy。

当前默认 budget只约束 workflow durable replay，不代替 provider per-call timeout、SDK retry ceiling、circuit breaker或 non-cooperative signer调用隔离。上线 external signer前必须完成这些独立边界。

冻结 Replay tuple 不得修改：`openai-transport/v8`、`semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 12.8 External signer bounded boundary告警与处置（2026-08-26，星期三）

触发条件：以下任一指标持续增长/不归零，或 startup出现 Developer receipt authentication boundary validation failure：

- `coding_agent.developer_receipt_signing.provider_deadlines`在 `outcome=settled-after-cancellation`或 `outcome=abandoned-retained`上增长；
- `coding_agent.developer_receipt_signing.provider_abandonments`在 `reason=hard-deadline`、`caller-cancelled`、`boundary-failure`或 `cancellation-drain`上增长；
- `coding_agent.developer_receipt_signing.provider_admission_rejections{reason="concurrency-saturated"}`增长；
- `coding_agent.developer_receipt_signing.provider_slots.in_use`长期等于配置上限；
- `coding_agent.developer_receipt_signing.provider_slots.abandoned_retained`在任一 reason上长期大于零。

处置步骤：

1. 立即停止放量并冻结新的高风险 Developer claim；保存 Job/RunAttempt、Worker instance、fencing token、Deployment revision、配置的 timeout/grace/concurrency、低基数 outcome/reason与 provider-side audit时间窗。禁止记录 endpoint、key URI/version、credential、request body、signature、receipt subject、PEM或 raw SDK exception。
2. 确认这是**进程内**边界：每个 Worker各自拥有 slot。先计算活跃副本与各自 `provider_slots.in_use`，不要把单 Pod的空闲误认为集群无 orphan，也不要通过水平扩容绕过 `concurrency-saturated`；当前没有跨 Worker durable provider-operation fencing。
3. `hard-deadline`表示 logical caller已经 fail closed但物理 provider task尚未 settlement；`caller-cancelled`表示用户/host caller离开但底层调用仍未结束；`boundary-failure`表示 deadline/control plumbing故障后仍保留物理调用；`cancellation-drain`表示 provider task可能已经结束，但 `CancellationTokenSource.CancelAsync()` callback尚未 drain或 CTS尚未 dispose。四种情况都不得手工释放 slot。
4. slot ownership必须持续覆盖 **provider task settlement、`CancellationToken` callback drain、CTS dispose**。只有 gauge按同一 reason回到零才表明本进程已完成释放；日志显示 caller已返回、Job已进入 recovery或 provider task已完成，都不能单独作为 slot settlement证据。
5. 检查 provider SDK timeout/retry/cancellation实现：确认没有同步网络 I/O、无限 internal retry、阻塞 token callback、thread-pool starvation或把 unknown exception误标 transient。兼容性的同步 `Sign`也必须重新进入 bounded `SignAsync`路径；正式 `DeveloperToolExecutor`仍必须直接 await async入口。发现 wrapper直接委托 inner同步签名或 adapter在 async入口退回同步网络调用时立即回滚。
6. 若 startup guard失败，比较最终 DI graph：`AddCodingAgent`必须仍注册 mandatory hosted validator，正式 composition root不得移除它；enabled配置必须解析为 bounded wrapper，disabled配置必须解析为精确 `DisabledDeveloperReceiptAuthenticator.Instance`。删除/回滚覆盖公开 `IDeveloperReceiptAuthenticator`的注册，不要另行替换 guard或禁用 validator；未来 provider只能在 boundary内部替换。
7. host shutdown期间 inner provider会等待所有物理 operation、callback drain以及已进入 inner的 status/verify调用归零后再 dispose。不要循环重启Pod来清空 gauge：进程退出可能让远端operation最终状态未知，并在 replacement Worker上产生语义重复。先使用 provider-side audit确认请求是否接收/完成，再按批准的 ManualRecovery或新 Job流程处理。
8. 恢复前在隔离 staging重现并通过：正常 async/sync sign与 local verify、soft cancellation、hard deadline、setup/caller cancellation、provider忽略 token、无关 cancellation、阻塞 callback、饱和 fail-fast、status/verify与 host dispose竞态、final DI replacement、429/503/session loss、credential/key状态与至少两个 Worker的并发/替换。逐步恢复后持续观察 retained gauge、admission rejection、workflow scheduled/exhausted与 command dispatch count。

以下情况升级为 P0：slot/gauge出现负数或重复释放；retained operation未 settlement却接纳超过上限的新调用；host dispose期间提前销毁仍被调用的 provider；DI替换绕过 bounded wrapper；caller cancellation产生 unsigned receipt；verified command再次物理执行；普通日志泄露 provider/key/material；或通过扩容/重启制造无法仲裁的重复远端签名。

当前仓库**没有真实 AWS/Azure/GCP/HSM adapter**，也**没有跨 Worker durable provider-operation fencing**。process-local quarantine和 startup guard不能证明 provider request唯一性、远端副作用 exactly-once或崩溃后的 settlement reconciliation。static/skipped Gate也不等于真实 KMS/HSM、SQL Server、Docker、目标 Kubernetes、多副本/failover和长期 outage/soak验收；整体生产化仍未完成。

官方 GitHub参考：

- [Azure Key Vault `CryptographyClient`](https://github.com/Azure/azure-sdk-for-net/blob/main/sdk/keyvault/Azure.Security.KeyVault.Keys/src/Cryptography/CryptographyClient.cs)
- [AWS KMS `IAmazonKeyManagementService`](https://github.com/aws/aws-sdk-net/blob/master/sdk/src/Services/KeyManagementService/Generated/IAmazonKeyManagementService.cs)
- [Google Cloud KMS generated client](https://github.com/googleapis/google-cloud-dotnet/blob/main/apis/Google.Cloud.Kms.V1/Google.Cloud.Kms.V1/KeyManagementServiceClient.g.cs)
- [Temporal .NET `ActivityExecutionContext`](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Activities/ActivityExecutionContext.cs)

冻结 Replay tuple不得修改：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 12.9 Retained signer capacity saturation与恢复处置（2026-08-26，星期三）

触发条件：`developer-receipt-authentication`显示`SigningCapacitySaturated`或`SigningCapacityRecovering`；pre-claim reason为`developer-receipt-authentication-signing-capacity-saturated`/`-recovering`；或`coding_agent.developer_receipt_signing.provider_capacity_transitions`出现对应transition。

1. 立即暂停Worker放量、HPA扩容和手工副本增加。readiness 503会停止新流量，pre-claim gate会停止新run/decision claim；不要修改liveness、绕过gate、关闭authenticated receipt或循环重启Pod。
2. 记录低敏感度证据：时间窗、Deployment revision、Worker instance、replica数、`SignTimeoutSeconds=10`、`SignCancellationGraceSeconds=2`、`MaxConcurrentSignOperations=2`、`SignCapacityRecoveryStabilitySeconds=30`、capacity transition state、retained reason gauges、deadlines/abandonments/admission rejection与durable recovery outcome。禁止记录key URI/version、credential、request body、digest、signature、receipt subject、PEM或raw SDK exception。
3. 区分普通瞬时并发和retained故障。只有`provider_slots.abandoned_retained`总数达到该Worker的`MaxConcurrentSignOperations`才应进入Saturated；如果仅`provider_slots.in_use`达到上限而retained未满且readiness被排空，按状态机/telemetry不一致升级P0。
4. 对每个retained reason分别调查：`hard-deadline`检查provider超时和内部retry；`caller-cancelled`检查caller/host取消但SDK仍运行；`boundary-failure`检查deadline/control plumbing；`cancellation-drain`检查阻塞callback和CTS释放。slot不得人工归还，必须等待provider task settlement、callback drain与CTS dispose全部完成。
5. 任一物理slot释放后状态应进入Recovering。此时`CanSign=true`只表示existing work可继续补签，不表示可以恢复new-work intake；确认active execution没有unsigned fallback，Verified command dispatch count没有增加，并保留durable RunAttempt/fencing证据。
6. Recovering必须连续通过30秒单调稳定窗口。窗口内再次full-retained saturation会回到Saturated并重置计时；不要用UTC时间差、日志顺序或单次health 200推断窗口完成。
7. 恢复放量前同时满足：health为Ready；最近一个完整stability window没有新saturated transition；retained gauges为0或与已批准的非full状态一致；provider-side audit能够解释每个未知请求；没有重复远端签名、unsigned receipt、verified command重放或异常高admission retry。
8. 如果Recovering持续超过60秒、15分钟内多次抖动、retained gauge不下降、transition缺失/重复、slot出现负数/超上限或health与state不一致，升级P0并保持drain。不要用扩容掩盖，因为每个新Worker会增加自己的物理slots。
9. Pod必须重启或节点必须驱逐时，先用provider-side audit确认旧请求是否接收/完成，保全Job/RunAttempt、fencing token和provider时间窗，再按批准的ManualRecovery或新Job流程处理。当前没有跨Worker durable provider-operation fencing，replacement无法仅凭本地状态仲裁旧远端请求。
10. 在隔离staging复现并通过：普通并发满载不排空readiness、full retained saturation、物理slot释放后Recovering、existing-work补签、30秒窗口、再次饱和重置、provider忽略token、阻塞callback、429/503、credential/key状态、process crash、rolling replacement与至少两个Worker并发。

以下情况立即P0：普通合作性并发造成readiness抖动；full retained saturation仍允许新claim；Recovering期间恢复新claim；semaphore先于physical settlement释放；capacity transition metric出现高基数tag；扩容导致unknown remote operations增长；崩溃后无法仲裁却重新发送语义相同签名；或任何secret/key/receipt material泄露。

当前仓库没有真实AWS/Azure/GCP/HSM adapter、provider-side operation identity/reconciliation或跨Worker durable fencing。process-local capacity状态不能证明远端exactly-once，static/skipped Gate也不等于真实KMS/HSM、SQL Server、Docker、目标Kubernetes、多副本/failover和长期outage/soak验收；整体生产化仍未完成。

官方GitHub参考：

- [Azure Key Vault `CryptographyClient`](https://github.com/Azure/azure-sdk-for-net/blob/main/sdk/keyvault/Azure.Security.KeyVault.Keys/src/Cryptography/CryptographyClient.cs)
- [Google Cloud KMS generated client](https://github.com/googleapis/google-cloud-dotnet/blob/main/apis/Google.Cloud.Kms.V1/Google.Cloud.Kms.V1/KeyManagementServiceClient.g.cs)
- [Temporal .NET `ActivityExecutionContext`](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Activities/ActivityExecutionContext.cs)
- [Kubernetes readiness probe](https://kubernetes.io/docs/concepts/configuration/liveness-readiness-startup-probes/)

Replay tuple不得修改：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 12.10 `slot-release-failed` capacity invariant事故（2026-08-26，星期三）

触发条件：`coding_agent.developer_receipt_signing.provider_capacity_invariant_failures{reason=slot-release-failed}>0`，随后health保持`SigningCapacitySaturated`，并可能出现`provider_admission_rejections{reason=capacity-invariant-failure}`。

1. 立即按P0停止放量并禁止HPA/手工扩容。保持readiness/pre-claim drain；不要改liveness、人工释放semaphore、清零gauge、缩短stability window或关闭authenticated receipt。
2. 保存低敏感度证据：Worker instance与Deployment revision、Job/RunAttempt/fencing token、capacity transition、in-use/retained gauges、release-failure与admission rejection计数、provider audit时间窗。禁止记录key URI/version、credential、request、signature、receipt subject、PEM或raw exception。
3. 验证故障后没有新的inner provider调用：`capacity-invariant-failure`应拒绝direct sign，capacity不得进入Recovering/Ready，in-use/retained ownership不得因失败release而下降。如果任一条件不满足，视为本地lease accounting fail-open并立即停止全部Worker。
4. 检查是否存在double release、lease state损坏、未经boundary的semaphore操作、并发dispose或测试/自定义DI替换。对照.NET runtime语义：count已到maximum时`Release`会抛`SemaphoreFullException`，catch不代表release成功。
5. 在替换进程前查询provider-side audit，确认旧sign request是否接收、完成或仍未知；保全durable command journal，禁止重放已Verified command。当前没有跨Worker operation fencing，不能仅凭restart判断旧请求不存在。
6. 经批准执行单Pod replacement并保持其他流量drained。新Pod必须先通过startup guard、health Ready、retained gauges基线与canary authenticated sign/local verify；确认无重复副作用后再逐步恢复。
7. 在隔离staging复现原始release failure和修复后的latch行为，运行full build/test/Kubernetes/replay Gate，并调查导致semaphore count失配的根因。没有根因、provider audit或可重复证据时不得恢复全量。

本轮仓库级证据：locked restore、format、Release build `0 warnings / 0 errors`、Unit `1886 passed / 4 skipped / 0 failed`、Integration在manifest Gate完成后串行复验`1167 passed / 388 skipped / 0 failed`、Python `866 ran / 27 skipped / 0 failed`、742-file text hygiene、Replay preflight和Kubernetes attempt `local-20260826-signer-slot-release-invariant`均通过。本轮首次并行曾出现仅由artifact重建窗口导致的瞬时缺失；该临时串行规避已在12.11由attempt-bound verified read取代。

以下情况保持P0：release失败后gauge下降或状态进入Recovering/Ready；新sign进入provider；多Pod同时replacement；通过扩容恢复吞吐；verified command重放；provider audit无法解释unknown request；或任何敏感material泄露。

当前没有真实AWS/Azure/GCP/HSM adapter、跨Worker durable provider-operation fencing或crash settlement reconciliation。本处置只保护process-local capacity accounting，不能证明远端exactly-once；整体生产化仍未完成。

官方GitHub参考：

- [.NET `SemaphoreSlim`](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/Threading/SemaphoreSlim.cs)
- [Temporal .NET `ActivityExecutionContext`](https://github.com/temporalio/sdk-dotnet/blob/main/src/Temporalio/Activities/ActivityExecutionContext.cs)
- [Kubernetes readiness probe](https://kubernetes.io/docs/concepts/configuration/liveness-readiness-startup-probes/)

Replay tuple不得修改：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 12.11 Generated Kubernetes artifact读取竞态处置（2026-08-26，星期三）

触发条件：Integration读取`rendered-base.yaml`或`validation-input.yaml`时等待超过60秒，或报告noncanonical status、非passed attempt、binding非唯一、length/SHA-256 mismatch、strict UTF-8失败、status bytes在读取前后变化。

1. 不要把失败归类为普通test flake，也不要通过取消manifest Gate、复制旧artifact、延长无限等待或反复串行重跑来制造green。先保存`gate-status.json`、attempt ID、文件length/hash、producer与consumer起止时间和CI run/job identity。
2. 若status为`running`，确认对应Gate仍存活且处于正常prepare/render/schema/lint阶段；60秒仍未进入terminal state则停止发布并调查卡死、磁盘/杀毒软件锁定或producer异常退出。
3. 若status为`failed`或schema/binding不canonical，按Gate失败处理。禁止消费者退回直接读取payload；失败attempt没有可信发布代际。
4. 若两次status bytes不同，说明读取跨越attempt切换，verified helper会自动重新等待；若持续抖动，停止并发producer，检查是否有两个Gate复用同一workspace/attempt目录。
5. 若length/hash mismatch，在不修改证据的前提下分别计算payload摘要并核对status；检查非原子写入、越权进程修改、缓存/同步工具或恶意篡改。不得把status改成匹配当前文件后继续发布。
6. 若只有测试直接`File.ReadAll*` generated YAML而失败，修复测试使其经过`ReadVerifiedKubernetesArtifact`。11.20的临时“不得并行”限制已经废止；受屏障保护的Integration与manifest Gate现在允许并行。
7. 修复后至少再次故意并行执行完整Integration和Kubernetes Gate，使用唯一attempt ID，并确认Gate passed、Integration零失败、status终态及两个payload length/hash一致。2026-08-26定向基线attempt为`local-20260826-kubernetes-artifact-read-barrier`，全量基线attempt为`local-20260826-kubernetes-artifact-read-barrier-full`；Integration为`1167 passed / 388 skipped / 0 failed`，其余门禁为Unit `1886/4 skipped`、Python `866/27 skipped`、742-file text hygiene和Replay preflight passed。

以下情况保持P0发布阻断：failed attempt仍被消费；绕过verified helper；binding/hash漂移；两个producer写同一目录；用旧payload配新status；或证据被人工改写。该处置不证明真实GitHub artifact service、目标Kubernetes集群或整体生产验收已经完成。

官方参考：

- [GitHub `actions/upload-artifact`](https://github.com/actions/upload-artifact)
- [GitHub artifact v4 migration](https://github.com/actions/upload-artifact/blob/main/docs/MIGRATION.md)
- [Kubernetes readiness/startup probes](https://kubernetes.io/docs/concepts/configuration/liveness-readiness-startup-probes/)

Replay tuple不得修改：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 12.12 Azure Key Vault receipt signer事故、轮换与回滚（2026-08-26，星期三）

#### 12.12.1 告警与初步分类

重点观察：

- `/health/ready`中的Developer receipt condition；
- `coding_agent.developer_receipt_signing.provider_availability_transitions{state=available|unavailable}`；
- provider deadline、abandonment、retained slot、capacity saturation/invariant failure；
- durable `developer_receipt_signing_unavailable` recovery和30秒not-before；
- Key Vault audit与CONNECT proxy allow/deny记录。

禁止把vault URI、key ID、tenant/client、token path、digest、signature、Authorization header、request/trace ID或raw Azure exception复制到ticket、chat或durable journal。应用日志只应出现固定分类和exception type。

分类：

1. **transient**：408、429、500、502、503、504、网络连接失败、非caller cancellation的per-attempt deadline，或credential链中明确由transport failure引起的认证失败。adapter在process-local ceiling内重试；仍失败时标记`Unavailable`并允许bounded possession recovery。
2. **permanent/configuration**：400、401、403、404、invalid tenant/client/federation、RBAC拒绝、unversioned/wrong key、wrong algorithm/signature、malformed/oversized response、local trust mismatch。停止无限probe，保持drain；通过配置/RBAC/key/trust变更或受控replacement恢复。
3. **capacity invariant**：retained slots全满或physical semaphore release失败。按既有P0 signer-capacity runbook处置；重启前必须审计远端unknown operation，禁止通过扩容绕过。

#### 12.12.2 transient outage

1. 冻结新发布，确认Worker仍存活但unready且新claim为零；不要关闭authenticated/fresh finish policy。
2. 核对proxy健康、DNS、Entra endpoint和exact vault hostname ACL、token file rotation、Key Vault service health与429/5xx audit。
3. 确认每轮recovery间隔至少为配置值，provider并发不超过`MaxConcurrentSignOperations`，没有无界后台请求或动态metric tag。
4. provider恢复后，等待possession probe完成并出现单次`available` transition；验证ready、pre-claim和一条canary receipt的本地trust-bundle Verify后再恢复流量。
5. outage超过SLO时drain active work并执行受控rollback；不要把`ProviderProbeIntervalSeconds`降到5秒以下或提高retry ceiling制造thundering herd。

#### 12.12.3 401/403、wrong key或trust mismatch

1. 立即按permanent failure处理并保持drain；禁止循环重启、无限probe或授予`Owner`/`Contributor`/vault-wide Crypto Officer临时绕过。
2. 用外部inventory比较issuer、subject、audience、tenant/client、exact key resource scope、versioned URI、key enabled状态、ES256能力、SPKI SHA-256、bundle raw SHA-256与sequence。
3. RBAC只应包含`Microsoft.KeyVault/vaults/keys/sign/action`。若发现更宽built-in role，先恢复服务所需的最小可审批准入，再创建限期降权工单；不得让应用拥有role-assignment权限。
4. wrong signature/kid或local Verify失败按潜在provider/config compromise处置：隔离Pod、保全audit/proxy evidence、停止该key version、切换到上一套仍有效的versioned key+bundle；不得发布未验签receipt。

#### 12.12.4 正常轮换

1. 在Key Vault创建新的P-256 key version，不修改旧version；导出/取得public SPKI，在隔离工具计算lowercase SHA-256 key ID。
2. 生成sequence递增的public trust bundle，保留所有仍需验证且未撤销的旧public key；计算exact raw bundle SHA-256并完成审批。
3. 为新version验证custom key-scope sign-only RBAC、federation与proxy ACL；用隔离staging执行digest sign和本地bundle Verify。
4. 创建新的immutable trust Secret，原子更新versioned Key URI、AzureSigningKeyId、bundle digest、minimum sequence和Secret引用；单Worker canary startup possession必须成功。
5. rollout完成后验证availability、ready/claim、receipt、durable recovery和Key Vault audit。观察期结束前保留旧key version与old/new public keys，以支持rollback和历史receipt Verify。
6. 只有在retention、rollback、active run、replay和审计窗口全部关闭后，才按独立审批disable旧key version；删除/purge属于更高风险变更，不与普通轮换同批执行。

#### 12.12.5 回滚

1. 回滚必须恢复一个完整配置集合：provider、versioned URI、signing key ID、trust Secret/digest/sequence、tenant/client/token projection和proxy ACL；禁止只回滚其中一个字段。
2. 上一key version必须仍enabled且其public key仍在当前bundle。若bundle已前滚，可保留new+old public key并只回滚signing URI/ID，前提是sequence anti-rollback策略仍满足。
3. canary possession和一条本地Verify成功前保持Worker unready。若旧路径也失败，停止claim并升级P0，不得切换unsigned receipt或`local-pem`临时私钥绕过。

#### 12.12.6 仍缺的现场证据

当前尚无真实Entra federation、sign-only RBAC、approved proxy、Key Vault audit、live throttling/disable/revoke、跨节点rollout和长期soak证据；本轮完整仓库Gate也尚未结束。`Azure.Identity 1.14.2`与REST adapter属于暂行locked依赖。以上runbook是发布前必须演练的合同，不是已完成验收的声明。

官方参考：

- [Azure Key Vault REST Sign](https://learn.microsoft.com/rest/api/keyvault/keys/sign/sign?view=rest-keyvault-keys-2025-07-01)
- [Azure Key Vault RBAC](https://learn.microsoft.com/azure/key-vault/general/rbac-guide)
- [Azure RBAC Key Vault permissions](https://learn.microsoft.com/azure/role-based-access-control/permissions/security)
- [Azure WorkloadIdentityCredential](https://learn.microsoft.com/dotnet/api/azure.identity.workloadidentitycredential)

Replay tuple不得修改：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


#### Key Vault Retry-After 等待边界与恢复验收（2026-09-06）

- REST signer 对已分类 transient HTTP status 的标准 `Retry-After` 同时支持 `delay-seconds` 和 HTTP-date。HTTP-date 使用本机 UTC，并在响应提供 `Date` 时保守保留更长的 server-relative floor；等待窗口建立后只按 monotonic elapsed time 消耗，NTP/人工墙钟调整不会提早放行。
- `AzureMaxRetryDelayMilliseconds` 是单次等待预算，不是截短服务端 floor 的授权。剩余 floor 超出预算，或等待中并发响应延长 floor 后无法在预算内完成时，立即返回脱敏的 provider-unavailable；不得提前重发，不得创建超长后台 timer。原重试次数、token acquisition / network timeout、签名外层 hard deadline 和并发隔离继续有效。
- 冷却只保存在同一个 REST signer 实例内。即使当前调用的重试次数已耗尽，后续签名、恢复探测也必须先经过该窗口；获取 token 期间其他请求收到限流时，发送签名请求前再检查一次。并发的较短 floor 或已在途成功响应不得清除更长窗口。已经发出的请求不能撤回；这不是跨 Pod / tenant 全局限流器，不持久化跨进程冷却，也不解析未声明的服务商自定义 retry header。
- 没有可用标准 `Retry-After`、零值或已过期日期时，保留有界 exponential backoff；有效 floor 不能缩短 exponential backoff。永久 status、非 canonical 响应、错误 key identity 或本地 ES256 验签失败仍不得成为可恢复成功。调用者取消立即中止等待，但不得清除其余调用共享的冷却。
- 现场验收：从 Key Vault audit 与 approved CONNECT proxy 侧关联非敏感请求时间，注入 `429/503` 的秒数/日期 floor、超过本地预算的长 floor、并发限流与短暂断流。确认冷却中无新签名请求、没有重复 token acquisition，ready/claim 维持 fail-closed；冷却结束后必须完成实际 provider 签名及本地 trust-bundle 验签才能恢复。另行测量多 Pod 同时恢复的流量峰值；本地 per-instance 窗口不能替代服务配额、跨副本退避或真实 Entra/Key Vault 验收。
- 本地 fake-clock、并发控制、真实回环 HTTP 和真实 ES256 验签仅证明对应仓库合同。回环测试中的 URI rewrite 只存在于测试，不修改生产 HTTPS、approved proxy、TLS trust 或证书策略；全仓现有 TLS 失败与现场生产验收状态必须分别记录，不能据此标记 production accepted。

#### Key Vault 并发结果、readiness 与永久故障锁存

- Provider availability、是否允许恢复探测以及 failure generation 由同一个短临界区维护；HTTP、token acquisition、ES256 验签和 metric callbacks 不在锁内执行，不串行化正常并发签名。每个实际观察到的 transient failure 或在途调用取消都会更新 failure generation，即使实例已经 unavailable；成功本身不更换 generation。
- 每个签名调用在 provider admission 时取得 generation，只有结果通过 canonical/key identity/本地 trust-bundle 验签、调用未取消且 generation 仍匹配时才可提交签名并恢复 readiness。故障之前开始、之后才成功的调用返回脱敏 provider-unavailable，不能充当恢复证明；过期成功也不能把已经被新一代有效签名恢复的实例再次 drain。恢复服务使用的 bounded possession probe 同样受此边界约束。
- 永久 provider exception、非 canonical/null 结果、错误 key identity 或本地 ES256 验签失败会在当前 authenticator 实例锁存永久 unavailable。之后的新调用在 admission 阶段拒绝，后到的成功、transient failure 或 cancellation 均不得清除锁存，也不得重新启用周期性 probe。按既有永久故障处置流程修复配置/身份/信任后，经授权重建实例并完成 startup possession validation；禁止循环重启或无限探测绕过。
- 非协作 provider 在调用取消后返回的有效签名不能发布或恢复 readiness，返回的签名 buffer 仍清零。已提交的签名和已发出的网络请求不能撤回；故障后对历史收据的本地验证继续受原 trust-bundle 有效期/撤销规则保护，不依赖 provider 当前可用性。
- Availability metric 只记录实际 available/unavailable 转换，标签不扩展；callback 在锁外，抛异常不改变签名状态。并发 callback 的交付顺序不构成线性事件日志，永久阻塞的 listener 仍可能阻塞其所属调用直至外层 deadline/retained-slot 边界处置；不声称隔离任意外部 callback 或全局多 Pod 状态。
- 本地受控并发、真实 ES256 和 bounded possession probe 证明的是仓库状态顺序合同，不是 Azure/Entra/proxy/多 Pod 现场恢复或 TLS 身份隔离验收；原有 fail-closed、Retry-After、NuGet 审计、Replay 和外层签名容量/deadline 合同不变。

### 12.13 Azure Key Vault overlay 渲染、发布与回滚运行手册（2026-08-26）

本节补充 12.12 的 provider runtime 处置，专门覆盖 Kubernetes overlay。示例 overlay 含 placeholder，任何值班人员都不得直接执行 `kubectl apply -k deploy/kubernetes-overlays/azure-key-vault`。

#### 12.13.1 发布前检查

1. 使用唯一 `CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID` 执行平台对应 manifest Gate；确认输出同时包含 `Azure Key Vault overlay source and rendered contract passed`、strict schema/security lint success 和 `files=7`。
2. 核对 `gate-status.json` 为同一 attempt 的 terminal `passed`；确认 `rendered-azure-key-vault-overlay.yaml` 的长度/SHA-256 已绑定，目录中无 unreviewed 或 partial 文件。
3. 在 rendered Worker ConfigMap 中确认：provider 为 `azure-key-vault`；`SigningKeyPath` 完全不存在；Key URI 为 exact version；signing key ID 为 lowercase SHA-256；tenant/client、token path、proxy 与 retry 均为已审批值，不含示例 UUID、全零 digest/ID 或 `replacevault`。
4. 在 rendered Deployment 中确认 local private-key init container、source/material volumes、private-key Secret 和 private-key mount 全部不存在；public trust mount、workspace、deployment route、Docker TLS、OTLP TLS 及其他 base mounts 全部保留。
5. 特别审查 patch 使用 private-key `mountPath` 作为 `$patch: delete` merge key。若改为 `name`、渲染后 mount 数量下降或任一 required mount 消失，立即阻断发布；这不是可接受的“overlay 差异”。
6. 确认 `automountServiceAccountToken: false`，只存在 audience `api://AzureADTokenExchange`、3600 秒、命名路径的 projected token；ServiceAccount annotation 与 ConfigMap tenant/client exact 一致。
7. 确认不存在 Azure client secret 和 ambient proxy；NetworkPolicy 与 proxy ACL 只允许受审 Entra endpoint 与 exact vault hostname，且禁止 direct public egress、TLS interception、credential/body logging。

#### 12.13.2 环境绑定 release manifest 批准

1. 不得把 manifest Gate 的 placeholder `rendered-azure-key-vault-overlay.yaml` 直接提升为 production artifact。由受保护 release renderer 生成最终环境绑定 manifest，并计算 exact bytes SHA-256。
2. 创建 strict `coding-agent-azure-key-vault-release-expectations/v1` JSON，绑定 source commit、change ID、manifest digest、exact Worker identity/federated subject、tenant/client、versioned key URI/signing-key ID、token、CONNECT proxy 和 public trust Secret/digest/sequence；文件使用 UTF-8、LF-only、final LF，且不得经过会改写 bytes 的审批系统。
3. 创建 strict `coding-agent-azure-key-vault-release-toolchain/v1` manifest，绑定同一 source commit、expectations schema、`tools/ci/validate_azure_key_vault_release_manifest.py` exact SHA-256 和 `tools/ci/validate_azure_key_vault_overlay.py` exact SHA-256。change-control 在两个 JSON 之外分别记录 exact SHA-256；source commit 与 change ID 也必须从受保护 release context 注入，不能从 JSON 自述反算或复制后视为独立批准。
4. 受保护 launcher 或固定 verifier image 必须先验证 entrypoint/toolchain digest，不能先执行任意 workspace Python 再相信其自报 provenance。从该受保护 source commit 执行：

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

5. 只有 exit code 0 且输出中的 change/source/manifest/toolchain digest 与 release record exact 相等时才能进入 apply。保留 manifest、expectations/toolchain bytes、两个外部 digest、launcher/image identity、命令行参数来源和 stdout/stderr；失败后禁止原地编辑已批准 JSON，必须生成新的 bytes 和新的审批 digest。
6. validator 会从已批准 toolchain manifest 校验当前 entrypoint/helper bytes，只从 verified helper snapshot 编译执行，并在成功前重读 toolchain/source；但该 in-process self-check 仍不是独立信任根，protected launcher/image verification 不得省略。
7. 该 Gate 不批准 image、deployment route、TLS Secret、SQL、NetworkPolicy、storage class 或其他 base placeholder。继续执行各自 release preflight 和 target-cluster acceptance；不得用 Azure validator green 代替整套 production acceptance。

#### 12.13.3 canary 与 rollout

1. 保持 submission admission frozen 或 Worker claim drained；先部署单 Worker canary。
2. 等待 startup possession proof、`/health/ready=200`、provider `available` transition 和一条 canary receipt 的本地 trust-bundle Verify。任何一步失败都不得扩大副本。
3. 核对 Key Vault audit、proxy allow/deny、Pod identity、token rotation、sign latency 和 application redaction；证据中不得出现 token、digest、signature 或 raw response。
4. 再逐批恢复 Worker；每批验证 claim fencing、active run recovery、verified command no-replay、readiness 和 receipt publication。当前仓库没有自动 progressive-delivery controller，人工/平台 rollout 必须提供等价 pause、analysis、abort 与 rollback evidence。
5. 观察窗口结束前保留上一 key version 和包含 old/new public key 的 trust bundle，以覆盖 rollback、active run、replay 与历史 receipt 验证。

#### 12.13.4 mount-loss 或错误 provider switch 事故

出现 Pod CrashLoop、workspace/deployment-route/Docker/OTLP/trust 文件缺失，或 ConfigMap 同时含 Azure provider 与 local `SigningKeyPath` 时：

1. 立即冻结提交、停止扩大 rollout；若存在错误执行风险，把 Worker 缩到 0，但不要删除 SQL/journal/artifact evidence。
2. 保存 exact source patch、Kustomize 版本、rendered overlay、7-file artifact status、Deployment/ReplicaSet/Pod spec 和 events。
3. 对照 base 与 overlay mount list。若 patch 按 `name` 删除 `volumeMounts`，按本轮已知 strategic-merge 缺陷处理，不要通过逐个补 mount 临时修复。
4. 回滚必须恢复完整 provider 集合：provider、Key URI/ID、tenant/client/token projection、proxy、trust bundle/digest/sequence，以及 local path需要的 private-key material。禁止只恢复 `SigningKeyPath` 或只改 ServiceAccount annotation。
5. 回滚 canary 重新通过 possession、readiness、receipt local Verify 与 durable recovery 后，才恢复 claim。

#### 12.13.5 本轮验证状态

2026-08-26 本地串行结果为 Release build `0 warnings / 0 errors`、Unit `1930/4 skipped`、Integration `1167/388 skipped`、Python `888/27 skipped`、Azure mutation `18/0`、755-file text hygiene，以及 Replay/cleanup/submission/release preflight 和 Windows Kubernetes attempt `local-full-gate-20260827-1` 全部通过。NuGet 本地 restore 因 feed TLS EOF 使用 audit-disabled 的离线绕行，但 CI vulnerability audit 仍为强制；Linux Gate 尚待 Ubuntu runner 实跑。

尚无真实 Entra federation、key-scope sign-only RBAC、approved proxy、Key Vault live fault/rotation/audit、multi-node rollout 或 soak evidence。值班状态应标记为“本地静态/合同 Gate 通过，现场生产验收未完成”，不得标记为 production accepted。

Replay tuple 继续冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
### 12.14 Protected verifier image 发布与 checkout-independent Azure release 验证（2026-08-27，星期四）

#### 12.14.1 发布 verifier image

1. 只从已审核且受保护的 `azure-verifier-v<semver>` tag 触发 `release-azure-key-vault-verifier-image.yml`；确认 `GITHUB_REF_PROTECTED=true`。禁止从 branch、unprotected tag 或手工构造的 mutable image reference 发布。
2. 分别审核 `build_primary` 与 `build_verification`：两个 job 必须运行在不同的 GitHub-hosted Ubuntu runner，checkout 同一 exact source commit，使用 pinned Buildx/BuildKit 做 no-cache、digest-only build。每个 job 的 immutable artifact 都必须包含独立 `build-evidence.json` 与 `SHA256SUMS`，并记录 job identity、runner environment、source metadata、image digest 和 artifact ID/digest；两个 job 都不得有 OIDC/attestation 权限。
3. 审核 `compare_scan`：它必须不 checkout source、无 OIDC/write 权限，按 immutable artifact ID 下载两份 build evidence，验证 GitHub-hosted 且 job identity 不同、source metadata exact 一致、image digest exact 相等；随后才执行 Trivy HIGH/CRITICAL enforcement、CycloneDX 生成并上传包含 `reproducibility.json` 的 candidate artifact。protected environment reviewer 只在这些证据完整后批准 `production-azure-verifier-image-release`。
4. 审核 `attest_sign`：它必须只依赖 `compare_scan`、不得 checkout source，并分别按 coordinator、primary 和 verification 的 immutable artifact ID 完成三个 `digest-mismatch: error` 下载。确认它校验三套 `SHA256SUMS`，逐字段复核两份原始 build evidence，并要求 candidate 内 copied build evidence 与原始 artifact bytes 完全相同。签名前确认 job token 只用于 canonical `https://api.github.com/repos/<owner>/<repo>/actions/artifacts/<id>` endpoint；联网前核对 explicit `GET`、absent body 和 exact 四项 header 集合（`Accept`、Bearer `Authorization`、固定 `User-Agent`、`X-GitHub-Api-Version`）；请求必须禁用 ambient proxy、拒绝 redirect、要求 final response URL exact 相等，并在 TLS context 创建前拒绝 `SSLKEYLOGFILE` 与 OpenSSL CA file/path 环境覆写。TLS 必须保持 1.2 minimum、`CERT_REQUIRED`、hostname verification、无 key log 与非空 CA store。HTTP 200 response 必须只有一个 JSON `Content-Type`，charset 只能 absent/UTF-8，`Content-Encoding` 只能 absent/`identity`；拒绝 duplicate 或并存的 `Content-Length`/`Transfer-Encoding`，只允许 canonical bounded length 或单一 `chunked`，并核对 declared length 与实际 body exact 相等；服务端 ID、archive digest、exact name、未过期状态、positive size、API/archive URL、workflow run ID、head SHA、repository/head-repository ID 还必须与 protected outputs 全部一致；`artifact-metadata.json` 必须已生成。随后再用 primary/verification artifact ID、artifact digest 与 exact image digest 重建并比较 `coding-agent-azure-key-vault-release-verifier-reproducibility/v1`。只有 service metadata、`digestsEqual=true` 与 `runnerBoundary=distinct-github-hosted-jobs` 全部通过才能发布 SLSA/CycloneDX attestations 与 Cosign keyless signature。最后确认 `artifact-metadata.json` 被 inventory 哈希收录；`release-inventory.json` 随后必须在 SHA-256 复核前提下完成 keyless `sign-blob`/exact issuer+identity `verify-blob`，且 bundle、signature、verification record 在 release evidence upload 前存在。再把 exact image digest、certificate identity、source commit 和 protected source ref 作为不可拆分集合更新到 verification environment。

#### 12.14.2 执行环境绑定 release verification

1. release producer artifact 必须只包含顶层 `rendered-release.yaml`、`release-expectations.json` 和 `release-toolchain.json`。记录 exact workflow run ID、action 返回的 immutable numeric artifact ID 与 archive digest；禁止以 artifact name/pattern 重新选择、重新打包、增加 checksum sidecar、嵌套目录、合并多个 artifacts 或把 workspace 作为 artifact。
2. 从 change-control 独立取得 expectations SHA-256、toolchain SHA-256、application source commit 与 change ID。值不得仅从三文件自述复制后视为独立批准。
3. 触发 `verify-azure-key-vault-release.yml`，只传入 exact `evidence_run_id` 与 immutable numeric `evidence_artifact_id`；禁止传 artifact name。protected environment reviewer 必须同时核对四个 verifier environment values、四个 release approval inputs、run/artifact-ID pair、archive digest 和目标 change ticket。workflow 必须以 `artifact-ids`、exact repository/run、`merge-multiple: false` 与 `digest-mismatch: error` 下载。
4. workflow 必须先完成 Cosign exact identity/issuer verification，再完成 registry SLSA 与 CycloneDX attestation verification，最后才 pull/run exact verifier digest。若出现 checkout、workspace mount、mutable tag、self-hosted provenance、网络化 verifier container、writable root、root user、extra input 或任一 verification 缺失，立即阻断发布。
5. 成功后保存 schema `coding-agent-azure-key-vault-release-verifier-runtime/v2` 的 `runtime-evidence.json`；其中 `evidenceRunId` 与 `evidenceArtifactId` 必须精确记录已审核的 numeric tuple，且不得出现旧的 `evidenceArtifactName`。同时保存 `SHA256SUMS`、image inspect/ID、Cosign verification、两份 GitHub attestation verification、verifier stdout、workflow run/attempt 和 environment approval audit。只有这些 evidence 与 release manifest/application source/change ID exact 对齐时才能继续 apply 与 target-cluster acceptance。值班审核还必须确认 release workflow 的四个 upload 与 runtime workflow 的 isolated evidence upload 全部是 `if-no-files-found: error`、`include-hidden-files: false`、`overwrite: false`、`retention-days: 90`；任何 missing-evidence warning、hidden inclusion、overwrite 或低于 90 天的 retention 都按 custody contract drift 阻断。

本轮本地合同证据为 verifier runtime `130 ran / 1 skipped / 0 failed`、Azure release-manifest/verifier 组合 `180 ran / 3 skipped / 0 failed`、完整 Python discovery `1074 ran / 30 skipped / 0 failed`（`1044 passed`），并通过 763-file text hygiene、Replay、Kubernetes production/target acceptance evidence 与全部 workflow actionlint。Artifact REST request-shape/response media-framing/transport/TLS 结果来自 mocked HTTP fixture 和本机 SSL context introspection，不是 GitHub protected environment 的 live acceptance。

#### 12.14.2.1 Review the OCI runtime binding evidence

Before approving downstream apply, verify that `verifier-image-metadata.json` and the embedded
`verifierImageMetadata` object in `runtime-evidence.json` agree exactly. The accepted platform is only
`linux/amd64`; `repoDigests` must contain exactly the configured protected-environment digest
reference; user and entrypoint must be the reviewed fixed values; declared volumes must be empty; CMD
must not be shell-form; and the OCI source/revision/version labels must match the repository URL,
protected verifier source commit and protected verifier tag version. Confirm both files are included in
`SHA256SUMS`. Treat a missing field, extra RepoDigest, architecture drift, label mismatch, shell-form
CMD or declared volume as verifier substitution and stop the release. Do not hand-edit evidence or
relax the protected environment variables to make a failed inspection pass.

#### 12.14.3 失败与回滚

- independent build digest 不同、runner/job identity 重复、download digest、Artifact REST request-shape/proxy/redirect/final-URL/TLS/media-type/encoding/framing 或 service digest/name/run/source/repository identity、artifact ID/digest custody 任一不一致：按不可复现构建或供应链替换事故处理，禁止挑选任一 digest 继续签名；保存两个 immutable build artifacts、coordinator candidate、`artifact-metadata.json` 与 workflow run metadata，调查 base image、BuildKit、context、timestamp、runner boundary、artifact expiry 和 artifact substitution。
- vulnerability scan、SBOM、image attestation 或 release-inventory blob signature/verification 失败：禁止 `continue-on-error` 绕过 enforcement，禁止手工补造 bundle；修复后从新 protected tag 重新发布。
- Cosign identity/source ref/source digest/signer workflow 不一致：视为 verifier provenance substitution，冻结 Azure release，回滚 environment variables 到上一套完整已审核 inventory，不能单独改正一个字符串后重跑。
- runtime container 或三文件 input contract 失败：保留原 artifact，不得原地编辑；由 release producer 生成新的 immutable artifact 和审批 digest。
- GitHub/GHCR、Linux runner、protected environment 或 target Azure Gate 未实际完成时，值班记录只能写“repository contract passed / live verification pending”，不得写 production accepted。

Replay tuple 继续冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


## 2026-08-27 Evaluation fixture registry 发布运行手册

### 发布前

1. 确认 GitHub environment 名称精确为 `production-evaluation-registry-publisher`，已启用 required reviewers、prevent self-review 和 protected default branch；确认发起人不能自行批准，管理员 bypass 按组织策略关闭。
2. 从 source workflow run 页面和独立变更单记录：run ID、exact `source_run_attempt`、artifact ID、exact `source_artifact_name`/digest、head commit、default branch、`source_workflow_path`、exact `source_workflow_sha256`、repository identity、artifact created/expires、registry/suite ID 与 version。必须实际打开 exact revision 的 workflow 审核并独立计算 digest，不能只看输入字符串，也不能从 artifact 自述内容回填批准值。
3. 确认 source run 结论为 success、same repository、non-fork head、default-branch exact commit/attempt；确认 canonical run URL、workflow file digest 和 artifact retention timestamp window。fixture artifact 应包含完整 root，不得只上传筛选后的成功任务 fixture。
4. 用 `workflow_dispatch` 从 protected default branch 启动 `.github/workflows/publish-evaluation-fixture-registry.yml`，逐项填写上述 exact values。

5. 检查 source workflow dependency policy：`source-artifact.json` 必须是 `coding-agent-evaluation-fixture-source/v3`；所有 external `uses:` 必须为完整小写 40-character commit SHA，local/`docker://` action、expression、mutable ref、local/remote reusable workflow、quoted/explicit key、flow mapping concealment 与 YAML anchor/alias/merge 必须被拒绝；run REST 的 `referenced_workflows` 必须精确为 `[]`。记录 `workflowRun.actionDependencies` 的 `coding-agent-evaluation-fixture-source-workflow-action-dependencies/v1` digest，并确认其进入 `coding-agent-evaluation-fixture-registry-publication-predicate/v5`。不要把该结果当成 `run:` 脚本网络封闭证明；仍须人工审核 exact commit 中的下载、包管理器和间接执行。

### 运行中

- `preflight` 必须在 `ubuntu-24.04` 完成 text hygiene、locked restore、NuGet vulnerability audit、Python archive extraction policy/mutation suite、Release build、全部 `EvaluationCommandTests`、isolated tool publish 和 publisher manifest；任一步失败都不得批准 `publish`。
- environment reviewer 在批准前再次比较 dispatch input、source run、artifact metadata、workflow source revision 和 change ticket。
- `publish` 必须按 immutable ID 下载并先验证 publisher bundle；之后先获取 source artifact/run/workflow REST metadata并运行 `validate-source`，不得先解压 fixture bytes。provenance 通过后，source download 必须显示 `skip-decompress: true` 和 quarantine path；`extract-source-archive` 命令必须包含 `--require-fd-relative`，并成功报告 archive size/digest、canonical ASCII path、regular entry、stored/deflate、count/size bounds、exclusive create、`fdRelative=true`、`fdRelativeWasRequired=true` 与 terminal rehash。生产不允许 path-based fallback；每层目录必须由 dirfd + no-follow handle binding 约束，之后才可执行由 C# publisher 独立 no-follow/hardlink/native identity/stable reread/exact inventory 验证的 `publish-registry`。prepare 还必须把 `source-extraction.json` 纳入 final publication，核对 `sourceReceiptSha256` 与 `source-artifact.json` exact digest，并要求 receipt `fixtureDigest` 与 registry 对完整 canonical `(path, length, SHA-256)` 文件集合的 commitment exact 相等，确认 receipt SHA-256、artifact identity、required fd-relative、terminal rehash evidence 和该 `fixtureDigest` 已写入 `coding-agent-evaluation-fixture-registry-publication-predicate/v5`。
- 只有 `publish-registry` exit `0` 才允许出现 predicate/subject、`actions/attest`、`finalize`、`verify`、`gh attestation verify` 和 final upload。不得对失败 step 使用手工生成文件或 `continue-on-error` 续跑。

### 成功验收与归档

保存 workflow run/attempt、environment approval audit、source artifact ID/digest、publisher artifact ID/digest/manifest digest、registry SHA-256、publication predicate、subject manifest、attestation bundle/ID/URL、`gh attestation verify` 输出和 final artifact ID/digest。解包 final artifact 后执行 `evaluation_fixture_registry_publication.py verify`，并确认只含允许 inventory，fixture bytes 与 publisher executable 不在 final publication 中。

### 失败处置

- source metadata、fork/default branch、run attempt、artifact name、workflow path/`source_workflow_sha256`、canonical run URL 或 retention timestamp 不一致：按 source substitution 事件处理，冻结 artifact，禁止改输入迎合 live metadata；修复审批记录或重新生成 source run。
- publisher manifest 不一致：按 publisher bundle tampering 处理，保留 preflight artifact 和 run logs，使用新 attempt 重新构建，不能跳过 manifest 检查。
- archive extraction 失败：确认日志中的 fd-relative partial destination cleanup 是否完成。它只能删除经 archive inventory 验证的 regular file/directory 子集；若出现未知节点、identity replacement、hardlink/special entry 或 cleanup 异常，必须保留整个 runner workspace 现场并 fail closed，禁止人工递归删除后续跑。Windows fallback 的本地 green 不替代 `ubuntu-24.04` live evidence。
- registry 已落盘但命令因最终 fixture drift 非零：隔离整个 attempt，禁止 attest/upload/rename；调查 artifact extraction、并发写入、mount 权限和 runner contamination，再从新 source artifact 重跑。
- attestation identity、predicate、source digest/ref 或 signer workflow 不一致：按 provenance substitution 处理，不得仅重签现有 registry；使用新 protected attempt 完整重跑。
- artifact retention 到期、被删除或组织无法提供 WORM/object-lock：状态标记为 custody incomplete，不能仅凭本地副本继续 production benchmark。

Registry 发布成功不代表 quality gate 通过。值班人员还必须确认真实 provider/model、完整 Job set、只读 fixture mount、批准 baseline、固定 runner/image/config 和 `coding-agent-evaluation-evidence/v2`；上述现场证据缺失时状态只能写“trusted registry publication complete / production evaluation pending”，不得写 production accepted。

### 2026-08-27 GitHub Actions 安全 lint 失败处置

1. 先确认 `tools/ci/lint_github_actions.sh` 下载的 actionlint/zizmor archive名称、版本与仓库固定 SHA-256 exact匹配；禁止临时跳过摘要验证、改用 mutable installer或下载后直接执行。
2. actionlint失败时按 exact workflow/file/line修复语法，不得加入 repository-local actionlint config。zizmor失败时必须保留 `--offline --no-config --no-ignores --strict-collection --persona auditor --min-severity low --min-confidence high`，不得用 ignore、降低阈值或在线元数据漂移绕过。修复 template-injection 时应把 GitHub context 先绑定到 step `env:`，并在 `run:` 中只读取 quoted shell variables；修复 undocumented-permissions 时保留最小权限并添加可审计 rationale。informational 或 low-confidence finding 不由该阈值阻断。
3. 若 protected fixture publisher恢复为 `permissions: {}`，即使GitHub语义仍为默认零权限，也必须视为 source dependency scanner自不一致并阻断；恢复 canonical `permissions:\n  contents: none` 后运行真实-workflow regression与完整 publisher mutation suite。
4. 本地修复后至少执行 workflow lint、ShellCheck、Ubuntu snapshot contract、publisher Python suite、`ProtectedEvaluationFixtureRegistryPublisher_IsFailClosedAndAttested` 与 `UbuntuPackages_UseAnImmutableSignedSnapshotAndAreVerifiedFromPushedDigests`。记录 exact linter版本、输入 workflow数和finding阈值。
5. 静态 lint green不能关闭 live production acceptance事件；仍须独立完成 protected environment、OIDC/Sigstore、GHCR、Linux/Docker、Azure、Kubernetes、SQL、多节点和soak证据。

Replay tuple冻结不变：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 2026-08-27 GitHub attestation CLI / verifier 合同故障处置

发布或受保护 publisher 的 attestation 校验失败时，先区分 toolchain 合同故障与 live identity/custody 故障：

1. 在 exact revision 上运行 `python tools/ci/validate_github_attestation_cli_contract.py .`，确认 inventory 是 6 个 workflow、6 个 verifier job、9 次 verifier invocation。随后运行 `bash tools/ci/lint_github_actions.sh .`。Windows Git Bash 必须看到脚本实际执行 Python 3 probe；仅能查找到 WindowsApps `python3` alias 不算可用解释器。
2. 检查 verifier job 的 installer 是否仍固定 `version="2.97.0"`、archive SHA-256 `a2c9b8497e1f85b1ad0dfcb78b5a622e098801b8e461e459e88e1ee12f018112`、binary SHA-256 `141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409` 和 HTTPS redirect/TLS 1.2+。必须依次验证下载 archive、extracted binary、installed binary 三个 checkpoint；禁止临时改用 runner 预装 `gh`、包管理器、`latest` 或跳过任一 checksum。
3. installer 完成后和 verifier 入口都必须确认 `/usr/local/bin/gh` digest、`0:0:755:regular file` metadata 与 exact version `2.97.0`。installer 必须立即位于 verifier step 之前；若中间出现 named 或 unnamed step，按可利用替换窗口处理并阻断，不得只调整 validator 规避。
4. 九次 verifier 必须直接执行 `/usr/local/bin/gh attestation verify`。即使 `$GITHUB_PATH`、PATH 或 runner image 中已有 `gh`，也不得把裸命令视为等价修复；`GITHUB_PATH` 只是一次性防御性发布。
5. 如果 validator 报 verifier-step 或 full-job SHA-256 drift，按安全变更处理：比较完整 step/job，而不是只比较命令文本。step 重点检查入口复验、函数实际调用、永不执行分支、identity/subject flags、`|| true`/`set +e`/状态吞噬和 step-level `if`/`continue-on-error`；job 重点检查 `runs-on: ubuntu-24.04`、job-level `if`/`needs`/`env`/`permissions`/`environment`、step 顺序，以及被禁止的 `continue-on-error`、`strategy`、`container`、`services`。不得直接把新 digest 回填到 manifest 使 Gate 变绿。
6. 只有代码审查确认变更必要后，才允许同时更新 workflow、Python manifest/mutation tests 与 C# verifier-step/full-job digest contract；随后重跑 actionlint、zizmor、ShellCheck、定向 Python/C# 测试和完整回归。
7. repository Gate 通过但 live `/usr/local/bin/gh attestation verify` 失败时，保留 run/attempt、runner image、下载 archive digest、extracted/installed binary digest、两次 metadata/version probe、subject digest、bundle、signer workflow/ref/digest、OIDC/Sigstore 错误和 Artifact/GHCR metadata。不得把 live identity、transparency-log、网络或 custody 失败降级为静态合同通过。

现场 GitHub protected environment、OIDC/Fulcio/Rekor、GHCR、Linux runner、Azure、Kubernetes、SQL、多节点和 soak 未全部验收时，值班结论必须写 `repository/local contract passed; live production acceptance pending`，不得写 `production accepted`。

Replay tuple 继续冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 2026-08-27 Durable LLM token budget 运行手册

### 发布、启动与漂移检查

Production Worker 必须显式取得下列 reviewed values：

```text
Agent__MaxInputTokensPerRun=32000000
Agent__MaxOutputTokensPerRun=1048576
Agent__MaxTotalTokensPerRun=33048576
OpenAI__MaxInputTokensPerCall=1000000
OpenAI__MaxOutputTokensPerCall=32768
```

五个 key 只能来自 Worker 专用配置。shared/API ConfigMap，以及 API、migration、submission workload 都不得声明或覆盖它们。DI、`AgentConfigurationHealthCheck` 和 Kubernetes production contract 必须同时验证：值为正数；input+output 的 signed 64-bit 加法不溢出；run total 不大于 run input+output；per-call input/output/total 都能放入相应 per-run ceiling。Production Worker 缺少任一 key 时按配置事故处理，不得依赖默认值启动。

### Reservation、settlement 与 authority

1. 新 RunAttempt 以 clean accounting version 0 创建；首次 durable LLM dispatch authorization 在同一 SQL 事务中升级为 version 1 并冻结 run maxima。`PrepareRunAttempt` attach 到 version-1 attempt 时必须返回 SQL authority 的冻结 maxima；只有 clean version-0 attempt 才使用当前 Worker reviewed configuration 作为首次冻结请求。lease takeover、workspace finalization 与 quarantine 必须使用已冻结 maxima；后续配置变更不能改写 version-1 attempt。
2. provider dispatch 前，SQL 在同一 fenced transaction 中 reserve 本次最大 input、最大 output 与二者 total；容量不足时不得发起网络调用。authorization 必须返回固定 `DispatchLimit`、`InputTokenBudget`、`OutputTokenBudget`、`TotalTokenBudget` flags，多个预算维度可同时命中；若 SQL UPDATE 零行但 authority 复读后没有任何拒绝理由，按 durable integrity failure 处理，禁止返回模糊 denial。
3. provider 返回后，raw response 与 provider usage 必须在 durable settlement 边界一起提交。合法 usage 必须非负、三元组精确相加且不超过 reservation；settlement 将实际 usage 计入 consumed，并只释放可证明未使用的 reservation。
4. SQL reservation/settlement ledger 是 authority。OpenTelemetry counter、日志、provider dashboard 与账单只能用于旁证和报警，不能用于重建或覆盖 ledger。

### 告警与低基数指标

- `coding_agent.llm_tokens.settled{token.type=input|output|total}`：已可靠 settlement 的 token 数；仅允许三个固定 `token.type`。
- `coding_agent.llm_token_budget.exhaustions{budget.type=input|output|total}`：reservation 被 run ceiling 拒绝；仅允许三个固定 `budget.type`。
- `coding_agent.llm_token_usage.missing`、`coding_agent.llm_token_usage.invalid`：provider usage 缺失或非法。
- `coding_agent.llm_token_settlement.conflicts`、`coding_agent.llm_token_settlement.errors`：重复/冲突或持久化结算错误。

`RecordRawResponseAsync` 与 `RecordDefinitiveFailureWithUsageAsync` 返回 `LlmOperationSettlementResult`；production provider 路径只在 SQL authority 返回 `WasNewlySettled=true` 时发射 input/output/total settled 增量。相同 durable fact 的幂等重复写返回 false，verified snapshot replay/recovery 不补发。authorization denial 按固定 flags 精确发射 input/output/total exhaustion，纯 `DispatchLimit` 不发 token exhaustion；usage 缺失/非法分别发 missing/invalid；settlement determinism conflict 发 conflict，其他 durable/non-durable 写失败发 error，全部 fail closed 且不发 settled。所有相关 meter 禁止增加 job、run、attempt、operation、dispatch、request/provider ID、model、endpoint、prompt、response、租户自由文本或异常正文标签。SQL ledger 仍是唯一 authority；commit 后进程崩溃可能令 telemetry 欠计，禁止通过 replay 补计或用 counter 修复 ledger。调查关联依赖受控日志和只读 SQL 查询，不通过高基数 metric tag 完成。

### Missing/invalid usage、unknown outcome 与人工恢复

出现 usage missing/invalid、usage 大于 reservation、settlement conflict/error 或“请求可能已到 provider、但没有可信观察结果”时：

1. 立即停止该 RunAttempt 的自动 provider retry；保持原 reservation，不退款，不把 unknown usage 写成 `0`。
2. 保留 fencing token、dispatch 状态、raw-response/usage hash、错误分类和数据库备份证据；日志与工单中不得复制 prompt/raw response/密钥。
3. 冻结提交并 drain Worker；若只隔离单个作业，也必须确保旧 lease 失效且没有并发 claimant。
4. 使用只读 SQL 身份核对 RunAttempt maxima、reserved/consumed totals、dispatch token-accounting state 与 finalization 状态。禁止直接 UPDATE token ledger、重标 provider outcome 或删除冲突 row。
5. 只有经过审批的 repair/migration 工具能依据 provider 的可认证账单/receipt 生成补偿事实；没有足够证据时维持 ManualRecovery/indeterminate，并按保守上限做容量和财务处理。
6. 恢复领取前重跑 schema/config health、Kubernetes contract 和对账查询；记录结论与未决 reservation。

### Mixed-version migration、排空与回滚

涉及 RunAttempt token columns、lease tuple、reservation/settlement 语义或 provider usage parser 的升级不是普通 rolling update。顺序必须是：冻结新提交；把 Worker replicas 降为 `0` 或以等价 admission/fencing 机制停止新 claim；等待所有旧 Worker 退出并处置非终态 dispatch；做完整 SQL backup；应用 expand migration 与 validator；部署单一新版本；运行只读对账和 canary；最后恢复提交。禁止旧/新 token-accounting writer 混跑，禁止把 legacy/unknown usage 批量回填为 `0`。回滚若不能保持新 ledger 语义可读，必须继续冻结而不是启动旧 Worker。

### Backup、restore 与 Event Archive 边界

Event Archive v1 只有 Job/Event，不含 RunAttempt、LLM operation/dispatch 或 token ledger，因此不能单独用于 token accounting 灾备。恢复必须使用包含完整 `agent.AgentRunAttempts`、LLM operation/dispatch 和相关 durable 表的 SQL backup/restore。恢复后、解除 admission freeze 前，核对每个 accounting-version row 的正数 maxima、checked totals、reservation/consumed 加法、dispatch settlement 状态和未决 unknown outcome；再与 provider 侧可认证账单做抽样/全量对账。只恢复 Event Archive 会永久缺少 token authority，禁止接续执行。

现场 SQL、provider usage、Kubernetes 多副本、故障注入、backup/restore 与告警链路未完成验收时，结论只能是 `repository/local contract passed; live production acceptance pending`。

Replay tuple 继续冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 12.15 Durable LLM token ledger audit 运维手册（2026-08-27）

### 12.15.1 一次性 DBA 前置条件

1. 在维护窗口由数据库部署身份启用并验证 snapshot isolation；auditor 自己不得拥有修改数据库选项的权限：

```sql
ALTER DATABASE [<coding-agent-database>] SET ALLOW_SNAPSHOT_ISOLATION ON;
SELECT name, snapshot_isolation_state, snapshot_isolation_state_desc
FROM sys.databases
WHERE database_id = DB_ID(N'<coding-agent-database>');
```

只有 `snapshot_isolation_state = 1` / `ON` 才允许运行。`IN_TRANSITION_TO_ON`、`OFF`、查询失败或权限不足都按 source failure 处理，禁止降级 isolation level。

2. 创建独立 login/user；只把 database user 加入 `coding_agent_llm_token_ledger_auditor`。该角色只对 `agent.AgentRunAttempts`、`agent.AgentLlmOperations`、`agent.AgentLlmDispatchAttempts` 与 `agent.AgentLlmTokenReservationRecoveries` 四张 authority 表取得精确 `SELECT`。不得同时加入 `coding_agent_runtime`、`coding_agent_llm_token_reservation_operator`、migration、approval、`db_owner`、`db_ddladmin`、`db_datawriter` 或自定义执行角色。单独审计 server role、database owner、schema/object owner、direct grant、certificate/module signing、`EXECUTE AS`、specific/any user/login impersonation，并确认 database-user target 枚举覆盖 certificate-mapped `C` 与 asymmetric-key-mapped `K` principal。`ApplicationIntent=ReadOnly` 不是安全控制。工具在 SQL Server/Managed Instance `EngineEdition` `1/2/3/4/8` 上必须运行 LOGIN securable scan，target 集合包含 certificate-mapped `C` 与 asymmetric-key-mapped `K` login，发现 specific `IMPERSONATE ON LOGIN` 时只记录 `server:IMPERSONATE LOGIN` 并以 exit `7` 阻断。Azure SQL Database `EngineEdition=5` 不执行 SERVER/LOGIN securable query，只执行 database-scope contract；不得据此推断 Azure SQL 没有 server login，必须另行核对 server login、`loginmanager`、Microsoft Entra/external administrator 与 IAM inventory。任何未知 edition 返回 source exit `4`，不得以关闭该扫描的方式继续。
3. 把 connection string 仅注入受控 auditor job 的环境变量；禁止写入 CLI 参数、日志、evidence 或工单。evidence 目录必须由外部 custody 预创建并限制写入者；每次使用唯一文件名。
4. 在真实 SQL Server 版本与 Azure SQL SKU 上先执行 schema smoke、permission smoke、online/quiescent 空数据 smoke；SQL Server/Managed Instance 还必须覆盖低权限 principal 的 server-principal metadata visibility、`sys.fn_my_permissions(..., N'LOGIN')`、specific LOGIN impersonation grant/revoke，Azure SQL Database 必须覆盖 `EngineEdition=5` 分支，以及 contained SQL user 与 Microsoft Entra user 下无参数 `ORIGINAL_LOGIN()`/`SUSER_SNAME()` 的实际返回值和非 impersonated equality。保存数据库 engine/version、schema digest、tool artifact digest 与结果。未做这一步不能把本地 integration skip 当作通过。
5. 开启 SQL Audit 或等价数据库审计，并把 auditor principal 的 GRANT/DENY/REVOKE、role membership、ownership 与 login 变更送入不可变外部 custody。工具只比较读取前后的两个权限 snapshot；如果一次 grant/revoke 完全发生在这两个采样之间，数据库内自检可能看不到，因此 SQL Audit/IAM/change record 是强制旁证而不是可选观测。

### 12.15.2 在线周期检查

```powershell
dotnet run --project tools/CodingAgent.LlmTokenLedgerAudit -- `
  --mode online `
  --connection-string-env ConnectionStrings__CodingAgent `
  --timeout-seconds 60 `
  --max-rows 100000 `
  --evidence artifacts/llm-token-ledger-online-<attempt>.json `
  --json
```

`online` 的 exit `0` 表示 `/v2` 四表 snapshot 中的 ledger invariants 与 identity policy 通过，不表示没有 unresolved financial exposure。值班人员仍必须检查 `unresolvedHeldDispatches`、expired-running holds、terminal-attempt holds、legacy rows 与 ManualRecovery counts，并同 provider 可认证 usage/账单建立告警。`Released` 不再计入 Held exposure 或 run reserved aggregate，但每条 Released dispatch 必须有唯一、完全匹配且 immutable 的 recovery evidence；缺失、重复、孤立、不匹配或 recovery chain 断裂都不是“已退款”，而是 reconciliation failure。禁止仅因 conservative hold 存在就手工退款，也禁止把 hold/recovery 从报告中删除后重新签证据。

默认 `60s/100000` 是有界保护，不是容量目标。exit `5` 时先冻结扩大流量，核对表行数、查询计划、索引、tempdb 和审计窗口；只有经过变更审批才能提高上限，最大 `1000000`。不得通过分页多次读取后手工拼接“通过”结果，因为那会破坏单 snapshot 数据集合同。

### 12.15.3 Quiescent / pre-unfreeze gate

适用于 token schema/contract migration、writer 版本切换、重大人工恢复和完整 SQL backup restore：

1. 冻结 submission admission，停止新任务进入。
2. drain Worker 至零新 claim；使旧 lease 过期或完成 fencing，保存旧/新 replica 与 writer artifact evidence。
3. 处理或隔离所有 non-terminal provider outcome；没有可认证 usage 时保持 Held/ManualRecovery，不能猜测 settlement。
4. 使用独立 auditor identity 运行：

```powershell
dotnet run --project tools/CodingAgent.LlmTokenLedgerAudit -- `
  --mode quiescent `
  --connection-string-env ConnectionStrings__CodingAgent `
  --timeout-seconds 120 `
  --max-rows 100000 `
  --evidence artifacts/llm-token-ledger-quiescent-<attempt>.json `
  --json
```

5. 只有 exit `0`、新 evidence 已进入不可变外部 custody、tool/source/schema/database identity 已绑定、provider-side reconciliation 也通过，才允许 canary/unfreeze。任何 Running RunAttempt 或 Held reservation 都必须得到 exit `3`；带有有效一一对应 recovery evidence 的 Released reservation 可以存在，但不能用 `online` 报告替代 quiescent gate。
6. Event Archive restore 不能满足该步骤；必须恢复至少包含四张 ledger authority 表（`AgentRunAttempts`、`AgentLlmOperations`、`AgentLlmDispatchAttempts`、`AgentLlmTokenReservationRecoveries`）及其相关 durable authority 的完整 SQL backup。restore 后先运行 quiescent，再做 provider 账单/receipt 对账。

### 12.15.4 Exit code 与处置

| code | 含义 | 处置 |
| ---: | --- | --- |
| `0` | 当前 mode 通过 | 继续检查 exposure/custody；quiescent 还需 provider reconciliation |
| `2` | 参数错误 | 修复受审命令，不运行临时弱化参数 |
| `3` | ledger invariant 或 quiescent 条件失败 | 保持 freeze；调查 hashed issue examples 与只读 SQL，不直接 UPDATE |
| `4` | connection、snapshot、shape、未知 `EngineEdition`、permission-set drift 或 query failure | 保持 freeze；检查 SQL/SKU/schema/timeout，不降级 isolation 或关闭 LOGIN scan |
| `5` | 任一结果集超过上限 | 容量/查询计划审查；不得把截断结果签成通过 |
| `6` | evidence 无法安全发布 | 结果不具 custody；修复目录/权限/唯一名称后重跑 |
| `7` | auditor 有 mutation/execute/impersonation 权限 | 证据不受信；撤销提升权限并用新 snapshot 重跑 |

工具的 stderr 只输出分类，不输出 connection string 或 SQL exception 正文。prompt、response、model、route、endpoint 不属于数据集。发现异常后应保全数据库 backup、dataset/evidence SHA-256、tool digest、schema digest、provider receipt 与变更工单；不得把敏感原文复制到常规日志。

真实 SQL/provider/multi-replica/failover/backup-restore/soak 未完成前，状态必须保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 12.16 Durable LLM token reservation 离线恢复运行手册（2026-08-27）

### 12.16.1 适用条件与冻结边界

`Held -> Released` 不是常规 runtime settlement，也不是 unknown provider outcome 的退款路径。开始前冻结 submission、drain/fence 相关 Worker，并证明 operation/dispatch 是 `semantic-kernel-json/v10` 下的 definitive pre-dispatch failure。只允许两个 exact pair：

```text
local_request_buffer_admission / request_buffer_unavailable
local_request_body_limit       / request_body_too_large
```

任何网络已经开始、provider outcome 未知、missing/invalid usage、usage 超 reservation、普通 settlement error/conflict、failure pair 不精确匹配或 legacy Held，都保持 Held/ManualRecovery。legacy row 不自动迁移，不得用脚本批量改成 Released。

### 12.16.2 身份、审批与 dry-run

1. runtime principal 必须被拒绝执行 `agent.ReleaseAgentLlmPreDispatchTokenReservation`，并被拒绝访问 `agent.AgentLlmTokenReservationRecoveries`。
2. 独立 `coding_agent_llm_token_reservation_operator` 只取得该 procedure 的 `EXECUTE`；对 RunAttempt、operation、dispatch 和 recovery 四表不得有 direct `SELECT`/DML，也不得复用 runtime、migration/restore 或 auditor secret。
3. auditor 只加入 `coding_agent_llm_token_ledger_auditor`，只读四张 authority 表，不得执行 recovery procedure。数据库 deployment/owner 身份只用于受控 migration，不用于日常 apply。
4. approval envelope 必须绑定 exact recovery/run/operation/dispatch、fencing token、operation/request hash、reservation before/after arithmetic、两个 failure pair 之一、approval evidence/change ticket/actor hash 以及不超过 86,400 秒的窗口。
5. 先在不注入 recovery connection string 的环境运行默认 dry-run：

```powershell
dotnet run --project tools/CodingAgent.LlmTokenReservationRecovery -- `
  --approval-envelope <absolute-canonical-json-path> `
  --approval-envelope-sha256 <lowercase-sha256> `
  --publisher-attestation <absolute-canonical-json-path>
```

dry-run 必须报告 `databaseCalled:false`，不得创建 evidence。它可以报告 publisher policy，但永远不能代替 protected environment approval。

### 12.16.3 Protected apply 与文件 custody

本地 publisher 永远不受信。apply 只能在受保护 workflow/environment 中执行，并由 canonical `coding-agent.llm-token-reservation-recovery-publisher-attestation/v1` 绑定 repository、workflow ref/commit、run id/attempt、protected environment、approval-envelope SHA-256、RecoveryId 与短时 issuance window。HMAC key、trusted repository/workflow/environment 与 recovery connection string 必须使用独立 protected secret；不得输出到日志或 evidence。

```powershell
dotnet run --project tools/CodingAgent.LlmTokenReservationRecovery -- `
  --approval-envelope <absolute-canonical-json-path> `
  --approval-envelope-sha256 <lowercase-sha256> `
  --publisher-attestation <absolute-canonical-json-path> `
  --apply `
  --evidence <absolute-new-json-path>
```

approval 与 attestation 读取在 Windows/Linux 使用 no-follow regular-file handle，拒绝 leaf/parent symlink、junction/reparse point、device 与非 canonical absolute path；同一 handle 双快照、identity/length/mtime/ctime 复验和第二确认 handle 必须全部通过。apply 在调用数据库前绑定 evidence 父目录 identity；发布器在临时文件创建后、写入/flush 后、原子 move 前后持续复验父目录和目标，使用同目录 `CreateNew`、durable flush 与 no-overwrite move，并验证最终文件 identity/bytes 等于已拥有的临时文件。非 Windows/Linux 平台必须 fail closed。

### 12.16.4 SQL、重放与失败处置

procedure 使用 `SERIALIZABLE` transaction 和锁后复验，原子完成 run reserved counter 减法、dispatch `Held -> Released` 与 immutable recovery evidence insert。Released 不计入 Held exposure，也不计入 run reserved aggregate；每条 Released 必须与唯一 recovery row 一一对应。完全相同的 `RecoveryId` + envelope replay 返回既有 `AppliedAt` 和 `WasApplied=false`，即使原 approval 后续过期也不会重复 mutation；fresh apply 必须在取得锁后重新检查当前时间，锁等待期间过期返回 `51360`。

| CLI exit | SQL/边界 | 处置 |
| ---: | --- | --- |
| `0` | dry-run 通过，或 apply 与 evidence publication 都完成 | 将 canonical evidence、approval、attestation、run metadata 和 digest 送入不可变 custody；再跑 auditor `/v2` |
| `4` | SQL `51361..51368` 或 approval hash/ledger conflict | 保持 freeze，调查 immutable envelope、fencing、dispatch/recovery identity；禁止直接 UPDATE |
| `5` | publisher policy failure，或 SQL `51356..51360` | 修复审批/受保护发布策略；`51360` 包括锁等待后过期，不得延长旧 envelope |
| `6` | 其他 SQL、contract/result failure 或 cancellation unknown outcome | 在任何 retry 前使用 auditor、RecoveryId 和数据库事实人工判定是否已提交 |
| `7` | evidence preflight/publication failure | preflight failure 表示数据库未调用；若消息明确数据库已成功，则不得重做数据库 mutation，先人工对账并保全 recovery row |

数据库成功但 evidence publication 失败时，不得把第二次 apply 当作普通文件重试。先用独立 auditor 验证 Released/recovery 一一对应、`AppliedAt` 与 reservation chain，再由受控 change record 决定如何补齐外部 custody；原失败目标、临时文件和数据库事实都必须保全。

### 12.16.5 现场验收清单

真实发布前必须在目标 SQL Server/Azure SQL 环境完成：procedure 编译；operator direct-table DENY + procedure EXECUTE；runtime DENY；trigger 在 procedure caller/ownership chain 下允许预期原子 transition、拒绝其他 caller；auditor 四表 SELECT-only；相同/不同 RecoveryId 并发；同 dispatch 双恢复；recovery evidence insert failure 整体 rollback；approval 在锁等待期间过期；deadlock、timeout 与 retry/unknown-outcome 演练；完整 backup/restore 后 `/v2` quiescent；provider-side reconciliation。protected GitHub environment reviewer/no-bypass、attestation secret custody、Linux 文件系统语义和 evidence external custody 也必须现场验证。

上述现场 Gate 未完成前，结论只能是 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 12.17 HTTP correlation ID 运行手册（2026-08-27）

### 12.17.1 正常合同与入口配置

- 应用只接受 exactly one `X-Correlation-ID`，其值必须是非零 UUID `N`/`D`；下游统一看到小写 32 位 `N`。`HttpContext.TraceIdentifier` 仍由服务器拥有，不得在代理中把 correlation ID 当成 trace identifier、认证 principal、幂等键或审计 authority。
- Ingress/WAF/service mesh 应选择两种模式之一：完整保留一个已验证 UUID；或删除所有外部 `X-Correlation-ID` 后生成一个 UUID。禁止保留多个 header 行后逗号拼接，禁止把无效原值复制到 access-log、自定义 telemetry tag、错误页或回包。
- 发布 smoke 应分别发送：无 header、有效 `N`、有效 `D`、`Guid.Empty`、非法字符、37 字符、两个 header value 和逗号合并值。每次都检查响应 header；ProblemDetails 或 health JSON 存在时必须与 header exact 相同，并确认服务端 request trace 没有被输入覆盖。

### 12.17.2 指标与告警

```text
coding_agent.http.correlation_id.resolutions{
  outcome=accepted|generated_missing|generated_invalid|generated_multiple
}
```

按 `service.instance.id` 和部署版本观察比例，但不要给该 metric 添加 route、remote IP、correlation ID、trace ID 或 header 样本。`generated_missing` 是否异常取决于入口是否承诺生成；`generated_invalid` 常见于格式错误、超长、空值或逗号合并；`generated_multiple` 表示应用实际看到多个值。告警只能使用固定 outcome 与资源属性，不得为调查方便开启原始 header 采集。

### 12.17.3 异常处置

1. 先用受控 synthetic 直接访问应用 Service 与经过 Ingress 的公开入口，比较四个 outcome；确认问题发生在客户端、LB、WAF、Ingress 还是 service mesh。
2. 若代理合并重复 header，修复为“验证后保留单值”或“删除后重建”，不要在应用端接受 comma-separated list。若合法 `D` 被代理改写，检查大小写/字符过滤，但应用输出仍应为 canonical `N`。
3. 检查 response `X-Correlation-ID`、ProblemDetails/health `correlationId` 和应用日志 scope 是否一致；日志中一旦发现原始非法 header，按 telemetry data-exposure incident 保全后端查询、retention 与访问记录并执行清理流程。
4. 指标缺失时检查 `CodingAgent` meter、OTLP Collector 与 backend ingest；不得让 exporter/listener 故障改变 HTTP 状态或请求处理。
5. mixed-version rollout 中若旧 Pod 仍回显任意字符串，应立即停止扩量，按 Pod/version 隔离并回滚；不能把新旧行为混合视为兼容。

本地合同不证明真实代理、日志采集器或 OTLP backend 已安全处理这些值。现场 Gate 完成前值班结论只能是 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
## 12.18 HTTP 入站 transport 运行手册（2026-08-27）

### 12.18.1 正常合同

shared ConfigMap 必须精确包含三十项：

```text
AgentHttpTransport__MaxRequestBodyBytes=131072
AgentHttpTransport__MaxRequestBufferBytes=131072
AgentHttpTransport__MaxResponseBufferBytes=65536
AgentHttpTransport__MaxRequestLineSize=8192
AgentHttpTransport__MaxRequestHeadersTotalSize=16384
AgentHttpTransport__MaxRequestHeaderCount=64
AgentHttpTransport__Http2MaxRequestHeaderFieldSize=16384
AgentHttpTransport__RequestHeadersTimeoutSeconds=15
AgentHttpTransport__KeepAliveTimeoutSeconds=75
AgentHttpTransport__MinRequestBodyDataRateBytesPerSecond=1024
AgentHttpTransport__MinRequestBodyDataRateGracePeriodSeconds=10
AgentHttpTransport__MinResponseDataRateBytesPerSecond=1024
AgentHttpTransport__MinResponseDataRateGracePeriodSeconds=10
AgentHttpTransport__MaxConcurrentConnections=256
AgentHttpTransport__ManagementMaxConcurrentConnections=8
AgentHttpTransport__OperatorMaxConcurrentConnections=32
AgentHttpTransport__MaxConcurrentUpgradedConnections=0
AgentHttpTransport__Http2MaxStreamsPerConnection=32
AgentHttpTransport__Http2HeaderTableSize=0
AgentHttpTransport__Http2MaxFrameSize=16384
AgentHttpTransport__Http2KeepAlivePingDelaySeconds=30
AgentHttpTransport__Http2KeepAlivePingTimeoutSeconds=20
AgentHttpTransport__Http2InitialConnectionWindowSize=262144
AgentHttpTransport__Http2InitialStreamWindowSize=131072
AgentHttpTransport__SocketBacklog=128
AgentHttpTransport__SocketMaxReadBufferBytes=131072
AgentHttpTransport__SocketMaxWriteBufferBytes=65536
AgentHttpTransport__SocketWaitForDataBeforeAllocatingBuffer=true
AgentHttpTransport__SocketNoDelay=true
AgentHttpTransport__SocketUnsafePreferInlineScheduling=false
```

API/Worker role ConfigMap 和 workload `env` 不得 shadow。15 秒是完整 request-header deadline；request body 在 10 秒 grace 后至少 1 KiB/s；75 秒是 Kestrel idle keep-alive；256 是每进程/Pod physical connection ceiling；32 是每 HTTP/2 connection concurrent stream ceiling；0 禁用 inbound HPACK dynamic table，16384 bytes 是 frame payload ceiling；30/20 秒分别是 frame-silence PING delay 与 missing-ACK timeout；262144/131072 bytes 分别是 connection/stream initial receive window。应用没有 WebSocket/upgrade surface，因此 upgraded connection ceiling 为 0。Socket transport backlog=128 只限制 listener pending connection queue，不是 active connection admission budget；read/write pipe threshold=131072/65536 bytes 与 Kestrel application pipe 分层，lazy allocation/NoDelay 必须为 true，unsafe inline scheduling 必须为 false。集群级连接总量仍等于各 Pod 容量与实际副本的组合，必须由 edge、HPA/PDB 和容量计划共同限制。

状态码语义必须分离：`408` 是 minimum request-body rate timeout；`413` 是 encoded request content 超过 131072 bytes；`415` 是 `Content-Encoding` 不是缺失/单一 `identity`。三者均为 canonical `application/problem+json` 和脱敏 correlation ID，只有 `413` 包含 `maxRequestBodyBytes`。普通 client disconnect、socket reset 和 `IOException` 不属于策略拒绝，不能重写为 `408/413/415`。

未知 `/api` 或 `/api/**` 必须在限流与认证之后返回 `404 application/problem+json`，title 为 `API endpoint not found`；未知 `/health/**` 必须返回 title 为 `Health endpoint not found` 的 `404 application/problem+json`。两类保留 namespace 都绝不能返回 SPA 的 `200 text/html`；其他控制台 client route 仍应返回 `index.html`。所有 `/api` 和 `/health` 响应必须是 `no-store/no-cache/Expires=0`。所有响应必须保留 CSP、`nosniff`、frame deny、no-referrer、Permissions Policy、COOP/CORP 和 cross-domain policy；Kestrel 本身不得发送 `Server`。

Ingress/gateway/WAF/service mesh 必须采用兼容或更严格的 client-header deadline、client-body timeout/minimum upload policy、same-or-lower body limit、upstream connection ceiling、HTTP/2 stream/header-table/frame ceilings 和 compatible-or-smaller flow-control windows；禁止 request decompression 后再转发。代理 upstream idle timeout 应小于 75 秒，避免池中复用已被 Kestrel 关闭的 stale connection。edge 不得删除或弱化应用安全头，不得叠加冲突 CSP；外部链路不得重新暴露代理或服务器实现信息。

### 12.18.2 告警与快速检查

应用 rejection counter 固定 reasons：

- `declared-too-large`：读取 body 前即可拒绝；核对 SDK、入口 body limit 和错误上传端点；
- `streamed-too-large`：核对 chunked/HTTP2、伪造长度、边缘层是否只检查 `Content-Length`；
- `unsupported-content-encoding`：核对 client/gateway 自动 gzip、重复/合并 header；
- `request-body-rate-timeout`：核对 slow client、边缘 buffering、body timeout、网络丢包和连接占用。

同时监控 Kestrel meter 的 `kestrel.rejected_connections`。该值增长说明单 Pod 256 connection ceiling 正在拒绝新连接；若仅某个 `service.instance.id` 增长，先检查负载不均、stale upstream pool、长 keep-alive、slow uploads 和 HTTP/2 使用率，不要直接扩大 ceiling。

```bash
NS=coding-agent-system
kubectl -n "$NS" get configmap coding-agent-config -o json   | jq '.data | with_entries(select(.key | startswith("AgentHttpTransport__")))'
kubectl -n "$NS" get configmap coding-agent-api-config coding-agent-worker-config -o yaml   | grep -n 'AgentHttpTransport__' && exit 1 || true
kubectl -n "$NS" get deploy coding-agent-api coding-agent-worker -o yaml   | grep -n 'AgentHttpTransport__' && exit 1 || true
kubectl -n "$NS" top pod -l app.kubernetes.io/component=api
kubectl -n "$NS" describe pod -l app.kubernetes.io/component=api   | grep -i -E 'ephemeral|evict|disk|pressure'

BASE=https://coding-agent.example.invalid
curl -kisS "$BASE/api/not-found" | sed -n '1,30p'
curl -kisS "$BASE/health/not-found" | sed -n '1,30p'
curl -kisS "$BASE/health/live" | sed -n '1,30p'
curl -kisS "$BASE/workspace/client-route" | sed -n '1,30p'
```

以上四个 `curl` 只用于快速分流，不是发布 Gate。期望未知 API 与未知 health 子路径都为 `404 application/problem+json` 且带 `no-store`，已登记 health endpoint 带 `no-store`，控制台 client route 为 `200 text/html`；四者均应只有一套兼容安全头且不暴露 `Server`。若外部链路与直连 Service 不一致，优先定位 Ingress/CDN/WAF/service mesh/企业代理的 header rewrite 或缓存。不要把 `grep`/`jq` 当成正式证据；正式发布仍运行 repository validator、只读 target acceptance 和真实浏览器检查。所有指标只按固定 reason、`service.instance.id` 和受审 resource attributes 聚合，禁止加入 path、IP、credential、correlation ID、header 或 body。

### 12.18.3 事故处置

1. 先区分 external edge、Kestrel 和应用中间件。保存状态码、Content-Type、correlation ID、协议版本、是否 chunked/HTTP2/`Expect: 100-continue`、连接复用状态、入口组件版本和脱敏配置；不保存正文。
2. `408` 增长时，比较直连 Service 与经过 edge 的 slow-upload synthetic；确认 edge 是否先 buffering、是否比应用更宽松，以及 timeout 是否误伤批准网络。不要通过关闭 minimum rate 或无限延长 grace 恢复流量。
3. `kestrel.rejected_connections` 增长时，确认是否单 Pod 热点、连接泄漏、过长 edge idle timeout、slowloris/洪水或 HTTP/1.1 使用异常。先限流/摘流/修复负载均衡；扩容必须同时核对 SQL、OTLP、Docker/模型 egress 和集群总连接预算。
4. 若 edge 允许大于 128 KiB，立即降到 same-or-lower；不要抬高应用 ceiling。若出现 gzip/其他 encoding，关闭客户端或 gateway 的 compression/decompression 转换。
5. `/tmp` 或 node ephemeral storage 接近阈值时，先摘除单个 API Pod、限制入口并保全 eviction/slow-request 证据；不要并行重启全部副本，也不要删除仍被进程打开的临时文件。
6. 若 client disconnect、timeout 或 socket failure 被错误返回 `500/408/413/415`，阻断发布并复现真实 wire；全局异常处理器不得泄漏 `BadHttpRequestException`。
7. 若未知 `/api` 或 `/health/**` 返回 `200 text/html`，立即视为路由边界回归并阻断发布；保存直连 Service 与完整 edge 链路的 status、Content-Type、correlation ID 和脱敏响应头，不要记录页面中的敏感运行数据。
8. 若安全头缺失、出现两份冲突 CSP、CSP 被扩宽为 `'unsafe-inline'`/`'unsafe-eval'`、API/health 可缓存或外部链路出现 `Server`，先确定是哪一层改写；不得以关闭 CSP 或缓存保护临时恢复。
9. 用真实浏览器检查首页、客户端路由、静态 JS/CSS、同源 authenticated `fetch` 与 `ReadableStream` SSE；保留 CSP violation、Network response headers、Ingress/CDN/WAF 版本与脱敏配置。只用 `curl` 成功不能证明浏览器控制台可用。
10. 修复后在真实入口验证 partial headers、declared/chunked、HTTP/2 streams、exact/over limit、unsupported encoding、minimum-rate timeout、idle reuse、connection flood/recovery、多副本、临时盘清理、Pod eviction、未知 API/health namespace、认证失败、SPA route、浏览器 CSP 与 edge header 保真，再恢复流量。

本地 TestServer、真实 Kestrel socket、Kubernetes manifest mutation 和 offline target validator 通过，只能得出 `repository/local contract passed; live production acceptance pending`；它们不等价于真实浏览器、Ingress、CDN/WAF、企业代理或目标 Kubernetes 的现场验收。

## 12.19 Browser control-plane 认证轮换与 SSE 恢复（2026-08-27，星期四）

### 12.19.1 正常认证与轮换

1. 只从批准的 secret delivery 渠道取得 API Key；不要把 Key 粘贴到聊天、工单、shell history、浏览器 URL 或截图。确认访问的是批准的 HTTPS origin，页面显示 `MEMORY ONLY` 后再输入。
2. 点击连接后确认输入框立即清空，模型目录验证成功，浏览器 Network 中 `/api/models` 和后续 `/api/**` 使用 `Authorization: Bearer ...`。不要导出包含请求 header 的 HAR；需要诊断时先清除/脱敏认证材料。
3. 轮换时先在服务端发布 next Key，再让 operator 页面输入新 Key。旧请求的迟到 `401` 不应清除新凭据；若新连接仍被清除，阻断轮换并检查 credential-generation 回归、代理重试和缓存。
4. 新 Key 验证成功后，正在运行的 Job 应从最后确认的 event sequence 恢复。主动“清除凭据”、页面刷新或当前 generation 收到 `401` 只会暂停浏览器事件流，不会取消后台 Job。只有显式 cancel 请求获得服务端成功响应后，才能声称 Job 已取消。
5. 浏览器 `sessionStorage` 只应出现非敏感 Conversation/Job ID；`localStorage` 必须为空且两种 storage 都不得包含 Key、Bearer、完整结果、prompt、response、patch 或命令输出。页面刷新后必须重新输入 Key。

### 12.19.2 SSE 监控与故障定位

- 正常事件请求的 media type 必须 exactly 为 `text/event-stream`，参数允许但 `text/event-streamx`、逗号组合值或其他前缀匹配必须拒绝；并保持 `Cache-Control: no-store`、`X-Accel-Buffering: no` 或部署等价语义。完整 edge 链路必须允许 `Authorization`，禁用缓存、response buffering 和会延迟增量 flush 的 transformation。
- 客户端保留最后确认的正整数 event ID，并以 500 ms–10 s 指数退避加 0.8–1.2 jitter 重连。只有处理过完整、非空 SSE frame 才把本地 base 重置为 500 ms；HTTP `200` 后零完整 frame EOF 必须继续按 `500ms -> 1s -> 2s -> 4s -> 8s -> 10s` 增长。频繁回到最小 backoff 通常表示有效事件持续到达后连接关闭；零 frame 连接若频繁回到最小值则是回归。持续到最大 backoff 应分别比较浏览器到 edge、edge 到 Service、Service 到 Pod 的状态。
- 每次连接在响应头到达前由 15 秒 connect watchdog 保护；响应头到达后由 30 秒 byte-level inactivity watchdog 保护。任何非空 byte chunk（包括 heartbeat/comment）都会刷新 inactivity timer。watchdog 只 abort 当前 fetch，随后从最后确认 cursor 按既有 backoff 恢复，不等价于 Job 失败、取消或服务端 deadline。
- 重连等待是 generation-bound 的单活动可取消 timer。`Retry-After` 最大 3600 秒，叠加最大 30 秒正向 jitter 后单次等待最长 3630000 ms；正常连接恢复必须完整遵守该 floor。主动清除/轮换凭据、Job 终态、任务切换、页面卸载或任何 `stopJobEvents()` generation 变化必须立即取消仍在等待的 timer，并让旧 await 返回“不再重连”；这不会调用 Job cancel，也不能被解释成服务端已停止执行。
- timer 到点、人工 stop 和 stale callback 竞态必须只 settle 一次。验收应在等待期间分别触发 clear credential、终态完成与任务切换，确认旧 timer/闭包不继续存活、不显示旧错误、不创建新 fetch；同时单独验证没有 lifecycle interrupt 时 `Retry-After: 3600` 不会被本地 backoff 缩短。
- 浏览器后台 tab 可能节流 `setTimeout`，因此现场观测到的触发时间可以晚于 15/30 秒和计划重连时间，不能据此放宽应用阈值或代理 idle timeout。验收必须分别在前台、后台和自动化浏览器中制造 DNS/TLS/edge blackhole、headers 后半开、heartbeat 丢失与正常 heartbeat，核对没有并行重复连接、cursor 回退或 Job 副作用重放。
- parser 使用 fatal UTF-8 decode，兼容 CRLF/LF/CR，并必须保留跨网络 chunk 的尾部 `\n`；EOF 时未以空行完成的残余 frame 必须丢弃。错误 MIME、非法 UTF-8、无 body、事件/残留 buffer 超过 1 MiB、没有合法 ID 的损坏事件和其他本地协议错误都会 fail closed 并暂停自动重连，而不是形成永久 reconnect loop。带合法 ID 的损坏 JSON 会被跳过并推进 cursor；出现“已跳过损坏的实时事件”必须保留 event ID、服务版本与脱敏 transport metadata，调查服务端序列化/代理转换，但不得记录事件正文或凭据。
- failure classifier 只允许网络失败以及 HTTP `408/425/429/500/502/503/504` 自动重连；服务端布尔 `retryable:false` 可以进一步收紧为暂停，`retryable:true` 不能把其他永久状态变成可重试。`401` 必须停止并要求重新认证，`404/410` 必须按 Job missing 停止，其他 HTTP 状态、非布尔 `retryable` 或非法 classifier 输入必须 fail closed。
- 终态读取出现网络错误、5xx 或临时不可用时，UI 应保持 Job 运行并继续重试，不得显示确定失败。若 cancel 返回 `401`，应明确记录“后台 Job 未取消”，重新认证后再查询状态或重新发起取消。

快速分流可在真实入口和直连 Service 分别检查响应头，但不要把下面命令输出中的 Authorization 保存到 shell history 或工单：

```bash
BASE=https://coding-agent.example.invalid
curl -kisS -N \
  -H 'Authorization: Bearer <redacted-current-key>' \
  -H 'Accept: text/event-stream' \
  "$BASE/api/jobs/<job-id>/events?after=<last-sequence>"
```

验收时使用短期专用测试 Key，并在测试后吊销；正式证据只保存状态码、Content-Type、cache/buffering headers、事件 ID 单调性、重连时间、入口/Pod 版本和已脱敏配置。不得保存 Bearer 值、事件正文、完整 Job 结果或用户 prompt。

### 12.19.3 事故处置

1. API Key 疑似泄漏：立即在服务端撤销/轮换，阻断旧 Key，检查浏览器扩展、HAR、代理日志、WAF、SIEM 和工单附件；不要仅清除页面内存后宣称完成处置。
2. 当前 Key 大面积 `401`：区分 current/next 配置漂移、Secret rollout、时钟/代理问题与攻击流量；保持后台 Job，不做批量重提。验证新 Key 后从 cursor 恢复并与 durable Job 状态对账。
3. SSE 成批断连或事件延迟：先检查 CDN/WAF/Ingress buffering、compression、idle timeout、HTTP/2 stream/connection ceiling、Pod drain 与 LB reset；不得通过 query token、关闭认证或无限延长 timeout 临时恢复。
4. 大量 `15 秒内未建立`：按 DNS、TCP/TLS、WAF、Ingress/LB、Service endpoint 与 Pod admission 顺序定位，并确认没有代理先返回 headers 后静默。大量 `30 秒没有收到任何数据`：比较直连 Pod 与完整 edge 的 heartbeat byte 时间，检查 buffering、compression、idle reset、流量整形和浏览器后台 timer throttling；不要仅提高 watchdog 掩盖半开连接。
5. 清除凭据、Job 终态或任务切换后仍出现旧 generation 重连：立即阻断控制台发布，记录不含凭据/事件正文的 generation、计划 delay、实际 callback/fetch 时间和页面 lifecycle；检查单活动 wait identity、timer disarm 与 post-await generation fence。不要通过缩短或忽略服务端 `Retry-After` 掩盖 stale timer。
6. poison event 重复：确认事件是否有合法正整数 ID。无 ID 时修复服务端/代理后再恢复；有 ID 时客户端会跳过，仍需核对 durable Event Archive、后续序号连续性和最终 Job 状态，不能把“跳过”当作数据完整性通过。
7. 浏览器把后台 Job 误报失败、清除新 Key、或刷新后恢复 Key：立即阻断生产控制台发布，保存不含秘密的浏览器 console/network metadata，并重跑静态合同、真实 Chromium smoke 与完整 edge acceptance。
8. UI 出现“不可重试错误已暂停”：先保持 durable Job 与当前 active-job 标识，不要盲目重提或手工推进 cursor。按 `401`、`404/410`、其他永久 HTTP 状态、非法 `retryable`、MIME/UTF-8/framing/buffer 错误分流；对比直连 Pod 与完整 edge 响应，修复认证、Job 生命周期、服务端 ProblemDetails 或代理转换后，使用有效凭据从最后确认 cursor 恢复。只有服务端确认 Job 不存在或 operator 明确终止时才清除恢复状态。

真实企业 IdP、API credential 生命周期、Ingress/CDN/WAF/企业代理、Pod drain、多副本长连接和长期容量仍需现场 Gate。当前状态保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 12.20 SSE resume cursor 双来源解析与处置（2026-08-27，星期四）

### 12.20.1 正常合同

- `GET /api/jobs/{jobId}/events` 允许 `after` query 或标准 `Last-Event-ID` header 恢复。两个来源都缺失表示从 `0` 开始；单来源合法时采用该值；两者同时存在时必须表示同一序号。
- 每个来源必须 exactly one value。只接受 canonical ASCII 非负十进制：`0`，或首位 `1..9` 且其余为 `0..9`；最长 19 字符并且不得超过 `9223372036854775807`。
- 空值、前后空白、前导零、正号、负数、Unicode 数字、溢出、重复值或双来源冲突均返回 `400`。服务端在读取 Job 或 event storage 之前拒绝，且 ProblemDetails 不回显原始值。
- 浏览器控制台继续发送最后确认的正整数 `after`；通用 SSE 客户端可以使用 `Last-Event-ID`。重连必须从最后完整处理的事件 ID 恢复，不得根据 UI 渲染完成、HTTP `200` 或未完成 frame 推进。

### 12.20.2 入口与观测要求

1. Ingress、CDN、WAF、service mesh 与企业代理必须完整保留单一 header/query 值，禁止把多个 `Last-Event-ID` 合并成逗号列表，禁止删除一个来源后让冲突请求看似合法，也禁止把 `01`、`+1`、Unicode 数字或空白规范化成另一个值。
2. access log、WAF event、trace attribute、metric label 与工单不得记录被拒绝的原始 cursor；只记录固定分类，例如 `invalid_after`、`invalid_last_event_id`、`duplicate_source` 或 `conflict`。Job ID、cursor 和 header/query 原值都不得成为低基数指标标签。
3. 发布 smoke 至少覆盖：无 cursor、`after=0`、`after=3`、`Last-Event-ID: 3`、相同双来源、冲突双来源、重复 query、重复 header、前导零、正号、空白、负数、非 ASCII 数字和 `Int64` 溢出。对所有非法输入确认 `400` 且 durable store 没有 Job/event read。
4. 真实 edge 验收应同时从直连 Service 与完整外部入口发送相同矩阵，比较应用最终看到的 value count 与响应；本地 controller/integration 测试不证明代理不会合并或改写 header。

### 12.20.3 事故处置

1. `400 Invalid event cursor` 突增时，先按客户端版本、入口层和固定失败分类分流，不要采集原始 cursor。直连 Service 正常而外部入口失败时，检查代理的 query normalization、重复 header 合并、缓存键和 WAF rewrite。
2. 同一客户端同时发送 query/header 且冲突时，不得临时配置“query 优先”或“header 优先”。修复客户端只发送一个 authority，或在发出请求前确认两者 exact 对齐；后台 durable Job 不应因此被取消或重提。
3. 发现非法 cursor 仍触发 storage read、SQL 查询或 event page scan 时，立即停止扩量并回滚到受审版本；保存不含 hostile 值的请求分类、Pod/version、correlation ID 与 storage counters，重跑 paging/lifecycle/concurrency contracts。
4. 若某代理把 `01`、`+1` 或 Unicode 数字改写成合法 ASCII 值，应视为边界语义破坏。修复代理后重新完成 full-edge negative matrix，不得仅在应用前增加另一层宽松 parse。
5. 若合法重连出现事件缺口或重复，核对 durable event archive 的单调 sequence、客户端最后完整 frame cursor、两个来源是否一致及代理缓存/重试行为；重复显示不得触发 Job side effect 重放，缺口不得通过手工推进 cursor 掩盖。

本地门禁与 Windows Kubernetes 静态 artifact 只证明 repository/local contract。真实 API server、Ingress/LB、企业代理、多副本恢复与长时间连接仍需现场验收；结论保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 12.21 SSE cursor resolution 低基数观测与故障处置（2026-08-28，星期五）

### 12.21.1 正常指标合同

唯一新增指标为：

```text
coding_agent.job_events.cursor.resolutions{outcome}
```

`outcome` 只能是：

```text
missing
after
last_event_id
matching_both
invalid_after
invalid_last_event_id
conflict
```

每条 measurement 必须只有一个 `outcome` tag；cursor 数值、Job ID、`after`/`Last-Event-ID` 原值、header/query 数量、Authorization、correlation ID、route 和 event payload 都不得成为标签。未知 outcome 必须被拒绝而不是动态扩展 label set。metric 是诊断投影，不是恢复 authority；listener/exporter 抛异常时 HTTP 解析、拒绝顺序、storage access 和响应必须保持不变。

### 12.21.2 告警与快速检查

1. 对 `invalid_after`、`invalid_last_event_id` 与 `conflict` 按 API replica/version 和入口资源属性观察比率；不要按 Job、cursor 或用户建立维度。`missing|after|last_event_id|matching_both` 可作为客户端迁移和恢复模式基线，不应直接代表成功完成 Job。
2. `invalid_after` 优先于 `invalid_last_event_id`：当两个来源都非法时服务端先验证 query，因此只记录确定性的 first-failure `invalid_after`。不要把两类 counter 相加后推断 hostile request 数量之外的细节。
3. synthetic 必须同时覆盖直连 Service 与完整 edge：重复 `?after=1&after=1`、两个独立 `Last-Event-ID` 行、逗号合并、同值双来源和冲突双来源。重复/冲突必须返回 `400`，并确认 SQL/store 没有 Job/event read。
4. `matching_both` 应返回 `200 text/event-stream`，从共同 cursor 后继续。若 metrics backend 缺失 measurement，但请求语义正确，先检查 OTLP pipeline；不得通过让 telemetry 失败请求来“提高可见性”。
5. 若指标出现未列出的 outcome、额外 tags 或 cursor/Job 泄漏，按 telemetry schema/data-exposure incident 处理：停止扩量，隔离受影响 exporter/backend，保存受控 schema evidence，清理高基数或敏感数据并回滚到受审版本。

### 12.21.3 本地证据与现场边界

真实 loopback Kestrel HTTP/1.1 已验证重复 query、重复 header 行、同值和冲突双来源；telemetry observer 故障注入已验证不会改变成功 SSE。第 145 轮定向 SSE Integration `33/33`；完整 Unit `2078 passed / 4 skipped`、Integration `1304 passed / 403 skipped`、Python `1218 ran / 30 skipped`，Release build `0 warnings / 0 errors`，NuGet direct/transitive audit、生产 validators、actionlint/zizmor、ShellCheck 与 repository hygiene 均通过。Windows Kubernetes artifact attempt `sse-cursor-telemetry-20260828-f365b0e5ab1847239a39005f055b83d1` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`，只证明本地静态合同。

真实 Ingress/LB/WAF/header normalization、HTTP/2、企业代理、真实 OTLP Collector/backend、高基数保护、多副本重连、SQL/event archive 与长期容量仍需现场验收。当前状态保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 12.22 SSE 禁缓存、禁变换与禁缓冲运行手册（2026-08-28，星期五）

### 12.22.1 正常响应合同

成功的 `GET /api/jobs/{jobId}/events` 必须同时满足：

```text
Content-Type: text/event-stream
Cache-Control: no-store, no-cache, no-transform
Content-Encoding: identity
X-Accel-Buffering: no
Vary: Last-Event-ID
```

`X-Accel-Buffering` 与 `Vary` 必须各只有一个值。应用必须取得 `IHttpResponseBodyFeature` 并调用 `DisableBuffering()`；host 不暴露该 feature 时请求 fail closed。不要为 SSE 增加 HTTP/1.1-only `Connection` header，因为它会污染 HTTP/2 hop-by-hop 语义。不要仅凭终态短流存在 `Content-Length` 判定失败：响应在结束前未强制 `StartAsync()`，Kestrel 可以对已完整缓冲的短终态响应计算长度；真正需要验证的是持续流的首字节时延、逐帧到达和中间层不聚合。

`Last-Event-ID` 会改变返回事件集合，因此 `Vary: Last-Event-ID` 是应用合同的一部分，但这不授权任何缓存保存 SSE。`no-store`、`no-cache` 与 `no-transform` 三个 directive 必须按语义检查，不能依赖序列化顺序。全局 security middleware 和 health/readiness 响应也必须保留 `no-transform`，不得在 `OnStarting` 中把 action 已设置的合同覆盖掉。

### 12.22.2 直连与完整 edge smoke

1. 对直连 Service/Kestrel 和完整 Ingress/LB/CDN/WAF 路径分别发起无 cursor、合法 `after`、合法 `Last-Event-ID`、相同双来源、冲突双来源和重复多值请求。
2. 对成功 SSE 检查上述五个 header、无 `Set-Cookie`、event IDs 严格从已确认 cursor 后继续，并确认不同 `Last-Event-ID` 不会命中共享缓存对象。
3. 让任务产生持续事件而不是只有终态短流，记录首字节、每帧间隔、代理 flush、idle timeout 与断线时间；确认没有 gzip/br 压缩、整流聚合、重新编码或延迟批量转发。
4. HTTP/1.1 与 HTTP/2 都要执行。若平台支持 HTTP/3，也应独立验证；本地 HTTP/1.1 loopback 不能替代目标协议版本。
5. 至少从两个 API replica 重连，覆盖滚动发布、Pod 终止、连接迁移和 reconnect storm；确认 cursor authority 仍来自 durable event archive，而不是 replica 内存或代理缓存。
6. 保存 edge config/version、响应 header、协议、timing、Pod/replica、correlation ID 和脱敏 event sequence evidence；不要保存 Authorization、Prompt、event payload 或 hostile cursor 原值。

### 12.22.3 故障处置

- 缺少 `no-transform`、出现非 `identity` Content-Encoding、重复 `X-Accel-Buffering`/`Vary`，或代理仍压缩/缓冲：停止 canary 扩量，比较直连与 edge 结果，修复应用 middleware 或入口策略后重跑完整矩阵。不要通过放宽应用断言来接受未知变换。
- header 正确但事件仍批量到达：应用 header 不是 Ingress/LB/CDN 行为证明。检查 response buffering、compression middleware、service mesh、proxy buffering、CDN transform、flush threshold 和 idle timeout，并保存目标平台证据。
- HTTP/2 失败而 HTTP/1.1 正常：检查是否错误注入 `Connection`、`Keep-Alive`、`Transfer-Encoding` 等 hop-by-hop header，以及代理是否降级或重写协议。应用不得为修复 HTTP/1.1 而破坏 HTTP/2。
- `Last-Event-ID` 重连得到旧表示或事件缺口：立即检查缓存键、`Vary` 保留、cursor normalization、durable archive sequence 和多副本读一致性；不得手工推进 cursor 掩盖缺口。
- host 缺少 `IHttpResponseBodyFeature`：视为不支持受审 SSE host contract，返回失败并阻止 rollout；只有经过新 host 实现、真实流测试和变更审查后才可支持替代 buffering API。

### 12.22.4 本地证据与生产边界

直接 feature 测试证明 `DisableBuffering()` 调用，真实 loopback Kestrel HTTP/1.1 测试证明响应 header、事件序列、store reads 与 telemetry-failure isolation。第 146 轮定向 Integration `59/59`；完整 Release `0 warnings / 0 errors`、Unit `2078 passed / 4 skipped`、Integration `1305 passed / 403 skipped`、Python `1218 ran / 30 skipped`，NuGet audit、生产 validators、actionlint/zizmor、ShellCheck 与 repository hygiene 均通过。Windows Kubernetes artifact attempt `sse-response-hardening-20260828-db9762e25f424e46840fe1f898ad7eb7` 为 `state=passed`、`files=7`、Kubernetes `1.36.0`，只证明本地静态合同。

真实 HTTP/2、Ingress/LB/CDN/WAF、compression/buffering、idle timeout、reconnect storm、多副本、SQL event archive、OTLP pipeline、云身份与长期 soak 仍需现场验收。当前状态保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 12.23 HTTP/2 SSE 多路复用与 replica 容量处置（2026-08-28，星期五）

### 12.23.1 正常运行合同

- 生产 edge 必须分别记录客户端到 edge、edge 到 Service 以及 Service 到 Pod 的实际协议；浏览器显示 HTTP/2 不代表 upstream hop 仍是 HTTP/2。应用不得发送 `Connection`、`Keep-Alive`、`Proxy-Connection`、`Transfer-Encoding` 或 `Upgrade` 等 HTTP/2 禁止的 hop-by-hop header。
- 每个 API replica 的 `AgentJobs:MaxConcurrentEventStreams` 是该进程内所有 API Key、tenant partition 和 HTTP/2 connection 共享的 SSE permit budget，不是每 credential 或每 connection 的额度。多 Pod 总容量不能简单冒充单一全局 semaphore；需要结合 replica 数、滚动终止、负载分布和 reconnect storm 评估。
- 达到 stream budget 时返回 `429 Job event stream capacity exhausted` 与 canonical `Retry-After`；全局固定窗口限流仍保持自己的 `Retry-After` 和 ProblemDetails 分类。释放/断开活动流后 permit 与 active gauge 必须最终回到零，新流才能重新获准。
- HTTP/2 multiplexing 不能绕过应用 stream budget。即使多个 stream 共用一个 TCP connection，也要逐请求执行认证、cursor validation、容量获取和 durable store 权限边界；connection ID、stream ID 或客户端 correlation ID 都不是授权 authority。

### 12.23.2 发布 smoke 与容量验收

1. 在真实 TLS/ALPN edge 和 Pod 直连两条路径分别确认 HTTP/2；若平台只在某一 hop 使用 HTTP/1.1，必须明确记录，不得用本地 h2c 结果替代。
2. 在同一 HTTP/2 connection 上保持第一条持续 SSE 打开，再以不同 API Key 发起第二条；当 replica budget 为 1 时必须得到 stream-capacity `429`，普通非 SSE API 仍按自身限流合同工作。
3. 关闭第一条流，观察 `coding_agent.job_event_streams.active` 最终归零，再按 `Retry-After` 与 jitter 重连；确认 permit 可恢复且 rejected counter 只记录真实 stream-capacity rejection。
4. 扩展到多个 connection、多个 Pod、滚动发布和连接迁移。记录每 Pod active/rejected、文件描述符、Kestrel connection/stream 指标、CPU/内存、event archive latency 与断线恢复 cursor；禁止在 metric label 中放 API Key、Job ID、cursor、connection ID 或 event payload。
5. 注入 Pod termination、Ingress idle timeout、GOAWAY、RST_STREAM、上游降级和 reconnect storm。确认 durable Job 不因 transport 断开而取消，cursor 从最后完整 event ID 恢复，且 permit 在异常路径也被释放。

### 12.23.3 故障处置

- HTTP/2 请求连接到 `localhost:80` 或错误端口：先检查测试/探针是否用新建 `WebApplicationFactoryClientOptions` 覆盖动态 Kestrel 地址；不要把夹具 BaseAddress 错误归类为生产应用拒绝。
- 同一 replica 活动流数超过配置上限：立即停止扩量，检查 permit 获取是否发生在 response start 前、所有断开/异常/cancellation 路径是否 dispose lease，以及 middleware 是否绕过 Controller。不要通过提高上限掩盖泄漏。
- active gauge 不归零但 socket 已断：采集不含 credential/payload 的 Pod、route template、协议、终止原因和 stack dump，验证 response dispose、request-aborted 与 shutdown drain；必要时摘除 Pod，不能手工修改 gauge。
- 429 暴增而 CPU/内存正常：区分 stream-capacity、全局固定窗口和 readiness/shutdown `503`。检查 reconnect jitter、Ingress retry、客户端是否重复开流以及 replica 流量倾斜，不得把所有拒绝合并成一个告警类别。
- HTTP/2 edge 失败而本地 h2c 正常：检查 TLS/ALPN、Ingress upstream protocol、service mesh、hop-by-hop header 注入、buffering/compression、idle timeout 和 GOAWAY 行为；本地 loopback 绿灯不能解除 rollout block。

### 12.23.4 本地证据边界

第 147 轮真实 loopback Kestrel h2c 测试验证 strict HTTP/2、cursor fail-before-storage、SSE response hardening、observer failure isolation、同一 `Connection.Id` 的 multiplexing、跨 credential replica budget、`429/Retry-After` 与 permit 释放。完整门禁为 Unit `2078/4`、Integration `1308/403`、Python `1218/30`，Release `0 warnings / 0 errors`。Kubernetes artifact `sse-http2-contract-20260828-249baa24fbfb424c81fb1c4684367e7a` 只证明 Windows 本地 manifest/schema/render/security 合同。

真实 TLS/ALPN、Ingress/LB/CDN/WAF、service mesh、跨 Pod stream 分布、真实 SQL、真实 OTLP、云身份与长期 soak 仍需现场验收。当前状态保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 12.24 OTLP exporter 队列丢弃、关闭刷新与故障处置（2026-08-28，星期五）

### 12.24.1 正常运行合同

- 当前依赖锁定为 OpenTelemetry .NET `1.17.0`。batch processor 的有界队列满时丢弃新 telemetry，不反压 Agent 请求或 Job 执行。SDK 的 dropped-item EventSource 事件不能当作逐条 durable ledger；应用只把固定白名单事件投影为脱敏、低基数信号。
- 观察 `coding_agent.opentelemetry.self_diagnostics.events{source,event_id,kind,severity}` 与 `coding_agent.opentelemetry.items_dropped{source,event_id,kind,severity}`。允许的 tags 仅为固定 source/event/kind/severity；endpoint、header、证书路径、exception、span/metric payload、Job、credential、correlation ID 与 tenant 都不得进入日志或 label。
- `OpenTelemetry:SelfDiagnosticsLogIntervalSeconds=60` 只控制相同 source/event 的日志窗口；measurement 仍按事件记录。self-diagnostics 是应用侧 exporter/queue failure 信号，不是完整丢数统计，而且同一个故障可能同时阻断这些 metrics 的导出。必须同时监控本地进程日志、Collector internal telemetry 和 backend ingest/query freshness。
- `OpenTelemetry:ShutdownFlushTimeoutMilliseconds=65000` 是 traces 后 metrics 的共享总 deadline。final `ForceFlush` 只做 best-effort drain；失败不能阻止业务退出，也不提供 durable queue、可靠投递、去重或 exactly-once。

### 12.24.2 发布与关闭预算 Gate

1. Production 启动校验必须保持 `ShutdownFlushTimeoutMilliseconds >= 2 × Otlp.ExportTimeoutMilliseconds + 5000`。当前 `30000` ms export timeout 对应最小 `65000` ms shared flush budget；不得为了加快 rollout 而降低到该下界以下。
2. Worker 必须保持 `terminationGracePeriodSeconds=240` 且没有被动 `preStop sleep`。预算复核为 `240 > 120 + 30 + 65`：Job shutdown 120 秒、OTLP 单次 export 30 秒、final shared flush 65 秒。预算不能推导为所有步骤都会完整执行；外部 SIGKILL、node eviction 和 runtime cancellation 仍可能截断。
3. API 当前 `terminationGracePeriodSeconds=120`、`preStop sleep 15`；hook 已消耗 grace 后必须保持 `120 - 15 > 65`。目标集群要实测 endpoint removal、连接 drain、host stop、flush 和 Pod exit 时间线，不能只检查 YAML。
4. 发布 smoke 要分别注入不可达 Collector、慢 Collector、429/5xx、连接中断、queue overflow、Collector restart 与 Pod SIGTERM。业务 readiness 不得仅因 exporter 不可达失败，但 telemetry freshness/SLO 告警必须触发。
5. queue-overflow/self-diagnostic tests、loopback OTLP wire tests 和 unreachable-collector readiness tests 只证明 repository/local isolation。解除生产阻断前仍需验证 Collector 容量/backpressure、retry/queue/storage、backend ingest/query、重启与网络分区丢数、TLS/mTLS/auth-header rotation/revocation 和长期 soak 告警链。

### 12.24.3 告警与事故处置

- `batch_queue_full_drop` 或 `measurement_dropped` 增长：先停止扩量，比较应用发送速率、batch queue 参数、Collector 接收/拒绝、网络延迟、CPU/内存和 backend ingest lag。不要简单增大内存队列掩盖持续过载；先验证最坏流量和故障恢复时的内存上界。
- `collector_unreachable`、`timeout`、`transient_http_failure` 或 `export_failure` 增长：保持业务 authority 与 telemetry 分离，检查 DNS、Service/NetworkPolicy、证书、auth header、Collector health 和 retry/storage。禁止把 endpoint、响应正文或 secret 打进日志。
- shutdown flush warning：根据 signal 区分 traces/metrics，核对 shared deadline 是否在前一个 signal 已耗尽、host cancellation 是否先到、Collector 是否阻塞。即使进程正常退出也要按 telemetry gap 处理，不能声称已可靠送达。
- backend 没有 self-diagnostic metrics 但本地日志有事件：这符合 exporter failure 可能同时阻断自监控出口的模型。以 Collector/backend freshness 和独立日志通道交叉确认，不得依赖单一 OTLP pipeline 自证健康。

本轮本地定向合同为 Telemetry lifecycle `10/10`、不可达 Collector readiness isolation `1/1`、role/shutdown validation `38/38`、secret isolation `8/8`、production host configuration `47/47`。完整串行门禁为 Release `0 warnings / 0 errors`、Unit `2078/4`、Integration `1322/403`、Python `1218/30`，locked restore、format、NuGet direct/transitive audit、production validators、actionlint/zizmor、ShellCheck 与 repository hygiene 全部通过；Kubernetes artifact `4941decdeb494bed91d7bebe81d46d09` 只证明 Windows 本地 schema/render/security。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 12.25 CommitOnly retained Git reference TTL 运行手册（2026-08-28，星期五）

### 12.25.1 正常合同与值班观测

Production Worker 的 `AgentCommitRetention:Enabled` 必须为 `true`；API 不执行清理。默认 TTL 为 168 小时，poll 30 秒，每 sweep 最多 32 条、每页 32 条，自动恢复最多 20 次，退避从 5 秒指数增长到 300 秒，dispatch recovery 为 120 秒，单次 Git/reconciliation deadline 为 15 秒。值班人员不得把 `RetentionHours` 降为 `0` 或把 recovery delay 设为不大于 command timeout 来“加快清理”。

每条记录的 authority 是 SQL ledger 加 Job approval snapshot，不是日志中的 branch name。四个状态为 `Pending(0)`、`DeletionDispatched(1)`、`Completed(2)`、`ManualRecovery(3)`。正常路径在 source mutation lock 下执行 exact `ReferenceName + ExpectedObjectId` inspect/compare-delete；`Completed` 可表示 `reference-deleted` 或 `reference-already-missing`。host shutdown 或 caller cancellation 若发生在 claim 后，应留下 `DeletionDispatched` 和 recovery timestamp，下一 Worker 再对账；值班人员看到这种暂态时不要立即手改为 `Pending`。

监控：

| 信号 | 正常解释 | 告警/动作 |
|---|---|---|
| readiness `readyRecords` | 到期或 recovery-due 的 `Pending/DeletionDispatched` 数 | 大于 `HealthMaxReadyRecords` 为 degraded；停止扩量并检查 SQL、source lock、Git latency、poll/batch 容量 |
| readiness `manualRecoveryRecords` | 不可自动恢复的记录数 | 任意非零为 unhealthy，立即进入本节人工恢复流程 |
| readiness `oldestReadyAt` | backlog 最老 due time | 持续老化说明 sweep 不前进；不要只提高 batch，先排除 lease/SQL/Git 故障 |
| `coding_agent.commit_retention.reaper{outcome=deleted|already-missing}` | 已安全结算 | 与审批量/TTL 分布核对 |
| `...{outcome=retry-scheduled}` | typed transient failure 已持久化退避 | 持续增长检查 `LastFailureCode`、Git/SQL/lock；达到上限会转 `attempts-exhausted` |
| `...{outcome=manual-recovery}` | 自动路径冻结 | page 平台、代码所有者和安全负责人 |
| `...{outcome=claim-conflict}` | revision CAS 被其他 Worker 推进 | 少量是正常竞争；突增检查重复 controller、时钟/SQL latency 和热分区 |
| `...{outcome=sweep-error}` | sweep 外层失败 | 检查 startup/SQL/权限/host 日志，禁止用 readiness override 绕过 |

`LastFailureCode` 常见分类：`reference-inspection-failed`、`repository-safety-check-failed`、`source-lease-lost`、`command-timeout`、`delete-command-failed`、`delete-outcome-indeterminate`、`delete-outcome-unverified`、`reconciliation-failed` 可先按 transient 处理；`approval-identity-drift`、`reference-moved`、`attempts-exhausted` 必须视为安全边界或恢复预算耗尽。代码可能在后续版本增加新固定低基数 code；未知 code 不得自动映射为可重试。

### 12.25.2 `ManualRecovery` 处置

1. 冻结新 submission，停止与该 `RepositoryIdentity/SourceLockIdentity` 相关的所有 Agent mutator；记录 incident/change ticket、镜像 digest、Worker/Pod、RetentionId、Job/Run/Attempt/Workspace generation、Revision、AttemptCount、LastFailureCode 和全部 timestamp。不要先修改 SQL。
2. 使用独立 DBA/read-only incident 身份读取 ledger 与 Job approval snapshot；runtime principal 不应获得 table direct SELECT。核对两处 `RetentionId`、repository/source lock identity、full ref、expected object ID、expiry 和 workspace generation exact 一致。
3. 在所有 mutator 已 drain 后，对 repository 做只读证据采集：canonical root/native identity、worktree registration、`git show-ref --verify <full-ref>`、observed OID、commit/tree/parent 和相关审计。branch short name、目录名和日志文本不能替代 full ref/OID。
4. 若 ref 指向不同 OID，绝不删除 observed ref；这通常表示用户或外部系统复用了名称。若 ref 已不存在，也不能仅凭一次 shell 检查把 SQL 行改成 `Completed`。保留证据并由受审恢复工具执行 fenced reconciliation。
5. 当前没有允许值班人员直接重开 `ManualRecovery` 的 SQL procedure，也不允许 `UPDATE Status=0`。未部署版本化恢复工具前，安全默认是保留 row/ref、持续冻结该 identity，并升级代码所有者；不得使用 `git branch -D`、无 expected OID 的 `git update-ref -d` 或删除 `.git/worktrees` 元数据。
6. 恢复工具必须复用 `IGitTool.InspectReferenceAsync` 与 `IGitTool.DeleteReferenceIfMatchesAsync`、同一 source mutation lock、expected revision CAS，并生成 before/after evidence。工具完成前的人工决定只能作为批准输入，不能伪造 authoritative receipt。

### 12.25.3 SQL `51420`、升级与回滚

migration Job 报 `51420` 表示已有 `AgentRetainedGitReferences.LastFailureCode` 不满足 exact `nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL` 合同。不要让 Worker 带着 drift 启动，也不要授予 runtime `ALTER`。处置顺序：

1. 保持 submission frozen，排空并 scale Worker 到 `0`；确认没有 retention sweep、Job lease 或 repository lock。
2. 完成 full backup/restore point，保存 `sys.columns`、`sys.check_constraints`、`sys.indexes`、`sys.foreign_keys`、`sys.sql_modules` 与 effective permissions 快照。
3. 确认唯一 drift 是 collation；其他 type/length/nullability/computed/constraint/index/procedure/permission 漂移必须单独评审。
4. 由 migration principal 按 `docs/production-deployment.md` 11.32.2 的事务化步骤 drop/recreate exact lifecycle check 并 `ALTER COLUMN`。lock timeout、deadlock、constraint failure 一律回滚，不得强制在线穿透。
5. 重跑完整 `docs/sql-server-schema.sql`，再以 runtime principal 运行 startup validator、direct-DML negative check 和 health procedure；随后只启一个 Worker canary。
6. canary 通过后渐进扩容。若失败，保持 admission frozen；优先前滚修复。需要数据库回退时只使用已验证 backup/restore 或另行批准的反向 migration，不能临时猜测旧 collation。

### 12.25.4 现场验收边界

上线前必须在真实 SQL Server、真实 Git、共享 RWX 路径和至少两个 Worker 上覆盖：registration receipt drift、过期 intent、claim/delete/reconciliation 各边界 kill、SIGTERM、caller cancellation、lease loss、SQL failover/deadlock、外部 ref move/recreate、CAS conflict、retry exhaustion、readiness/metrics 告警和 schema/permission drift。每个 destructive case 都要证明“最多删除 frozen expected object 的 full ref”，且未知结果不会自动重发无条件 delete。

当前 repository/local contract 已覆盖定向 reaper `24/24` 与 CommitOnly manager retention `24/24`；真实 SQL tests 在未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 时会 skip，skip、fake/local/static 证据都不能冒充生产接受。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 12.25.5 第 149 轮值班验收记录

2026-08-28 本地最终门禁为：Release `0 warnings / 0 errors`；Unit `2078 passed / 4 skipped / 0 failed`；Integration `1395 passed / 406 skipped / 0 failed`；Python `1218 ran / 30 skipped / 0 failed`；retention reaper `24/0/0`；CommitOnly manager `24/0/0`；SQL retention validator `8 passed / 3 skipped / 0 failed`。locked restore、format、repository hygiene `828 files`、NuGet direct/transitive vulnerability audit、production validators、actionlint/zizmor、ShellCheck 与 Kubernetes Windows manifest artifact 均通过；evidence 在 `artifacts/commit-retention-contract-20260828-149/`，Kubernetes attempt 为 `commit-retention-20260828-round149`、`state=passed`、`files=7`。

值班交接必须保留以下限制：真实 SQL retention 的 3 个用例因 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 未配置而 skip；本机无 Docker daemon/live Kubernetes API，也没有真实共享 RWX 与至少两个 Worker 的 kill/failover。首次 format 与 Python/hygiene 发现的 whitespace/final-LF 和临时 CRLF 清单均已修复并完整 rerun，但这些修复后的本地证据仍不能解除现场 Gate。成熟度保持 `repository/local contract passed; live production acceptance pending`。

### 12.25.6 retention SQL implicit-behavior violation 处置（第 150 轮）

Worker 启动日志出现 `unexpected TRIGGER`、`unexpected DEFAULT_CONSTRAINT`、`unexpected INDEX/CHECK_CONSTRAINT/FOREIGN_KEY`，或 column actual metadata 中 `user_defined/computed/identity/rowguid/hidden/masked/...=True`、`generated_always_type<>0`、`encrypted=True`、`default_object/rule_object=present` 时，按 authority-schema incident 处理：

1. 保持 submission admission frozen；停止 rollout，把所有 Worker scale 到 `0`，确认 retention claim/reaper 与 Job recovery 不再运行。不要通过关闭 `AgentCommitRetention:Enabled`、删掉 startup validator 或改为 Host backend 绕过。
2. 用只读 DBA/forensic 身份采集 `sys.columns/sys.types/sys.triggers/sys.sql_modules/sys.trigger_events/sys.default_constraints/sys.indexes/sys.index_columns/sys.check_constraints/sys.foreign_keys/sys.foreign_key_columns`、object owner、effective permission、create/modify time、SQL Audit 与变更票。证据先外部保存并计算摘要。
3. 判断对象来源和预期。名称含 `test`、对象 disabled、default 看似与 procedure 写值相同，都不能降级为 warning。额外对象可改变数据接受集合、失败模式、锁、计划、复制/审计路径或 caller-context side effect。
4. 由代码所有者、DBA 与安全 reviewer 批准精确 migration；在 backup/restore point、`LOCK_TIMEOUT` 和显式 transaction 下修复。不得授予 runtime DDL，不得让应用启动时自动 drop/alter，也不得直接编辑 SQL ledger 行掩盖 schema drift。
5. 重跑 `docs/sql-server-schema.sql`，以独立 runtime user 运行 startup validator、七个 procedure smoke、direct table `SELECT/INSERT/UPDATE/DELETE` negative tests。只启动一个 Worker canary，确认 `/health/ready`、retention backlog 与日志无 schema violation 后逐步扩容。
6. 在隔离测试库重放对应 mutation 并确认 validator 确实拒绝：default、AFTER/INSTEAD OF/disabled trigger、computed、alias type、额外 index/check/FK、column-level permission escape。保存 SQL engine/SKU/version、principal/role、schema digest、异常文本与回滚结果。

如果 runtime 看不到 catalog metadata，先修复精确 schema `VIEW DEFINITION`；不能授予 table `SELECT` 或 `db_owner` 作为临时方案。若 violation 在 AG/failover 后只出现在部分 replica，保持全部 Worker fenced，检查连接路由、schema replication/restore 时间线与 stale replica；任何 replica 未满足 exact contract 都不得接管 retention work。

本地 source tests 只能证明 validator 源码包含这些 fail-closed 查询和 ordering。当前真实 SQL theory 因未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 而 skip；没有 Docker/live Kubernetes/RWX/多 Worker/SQL HA evidence。值班结论必须保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

#### 12.25.7 第 150 轮值班验收与证据边界

本轮基线位于 `artifacts/commit-retention-schema-contract-20260828-150/`。可用于 repository/local 回归比对的结果为：Release `0/0`，Unit `2078 passed / 4 skipped / 0 failed`，Integration `1396 passed / 406 skipped / 0 failed`，Python `1218 ran / 30 skipped / 0 failed`，SQL retention validator `9/3/0`，reaper `24/0/0`，CommitOnly manager retention `24/0/0`，repository hygiene `828 files`；NuGet、production validators、Actions security、ShellCheck 与 Kubernetes artifact Gate 全部通过。

值班人员不得把 `3 skipped` 的 SQL validator 结果解释成数据库已验收，也不得把静态 Kubernetes artifact 或 unavailable Docker 当作 live lifecycle 证据。上线前仍需目标环境记录 runtime principal、schema digest、mutation case、procedure ownership chain、column permission escape、Docker durable restart、RWX 双 Worker kill/failover、Kubernetes admission/shutdown 与 SQL HA/failover。缺失任一证据时保持 admission freeze，并按受审 migration/recovery 流程处理；不得直接改表或把 `ManualRecovery` 改回 `Pending`。成熟度固定为 `repository/local contract passed; live production acceptance pending`。

## 12.26 CommitRetention ManualRecovery 正式运行手册（2026-08-28，星期五）

本手册仅用于 `ManualRecovery` retained Git reference 的受审对账。生产 apply 必须通过 `CodingAgent.CommitRetentionRecovery` 的 Docker-only 一次性 Job；不得在 Host、Worker Pod、DBA 终端或临时脚本中直接删 ref 或回填 SQL。local publisher 不受信，dry-run 不是授权，当前成熟度仍是 `repository/local contract passed; live production acceptance pending`。

### 12.26.1 进入条件、角色与冻结责任

开始前建立单一 incident/change record，并指定四个相互分离的责任人或身份：审批 reviewer、`coding_agent_commit_retention_operator` 执行身份、`coding_agent_commit_retention_auditor` 只读复核身份、migration/DBA forensic 身份。Operator 只允许执行 `agent.GetRetainedGitReferenceForRecovery` 与 `agent.RecordRetainedGitReferenceRecovery`；auditor 只允许 `SELECT agent.AgentRetainedGitReferenceRecoveries`。不得把 runtime、operator、auditor、migration 凭据合并，也不得临时授予 `db_owner`、direct table DML 或 impersonation。

满足以下任一条件时不得开始 apply：目标 retention row 不是 `ManualRecovery`；expected revision/object、完整 ref name 或 repository/source identity 未取证；无法冻结 admission；Worker 未 drain；stale owner/lease 未 fence；approval 或任一 evidence hash 不完整；protected publisher/HMAC 不可用；目标 SQL、repository mount 或 evidence directory 不是受审对象。

### 12.26.2 标准执行顺序

1. **Freeze admission。** 停止新 submission/admission，记录 exact admission control version、控制行/事件 identity、UTC 时间、操作者和变更票。冻结必须持续到 auditor 对账与最终解冻批准，不得只在生成 approval 时短暂冻结。
2. **Drain Worker。** 将所有可能执行该 source 的 Worker/retention consumer drain 到受审的零活动状态。记录 replica 数、相关 in-flight work、retention claims、队列/backlog 与最后活动时间；仅 scale 到零但仍有外部 owner 或未过期 lease 不算完成。
3. **Fence stale execution。** Fence 旧 Worker、lease owner、failover replica 和任何能够继续 mutation 的 session。确认不会由另一 control plane 自动扩容或接管，并记录 fence generation/token/owner 与验证时间。
4. **固定 quiescence evidence。** 分别把 freeze、drain、fence evidence 写到不可覆盖文件，确认 canonical path、regular-file/no-follow 边界并计算 lowercase SHA-256。原件进入受保护 custody；摘要进入 approval envelope。
5. **生成 canonical approval。** 使用当前 retention/job/run/workspace、`expectedRevision`、canonical `repositoryIdentity`/`sourceLockIdentity`、完整 `refs/heads/...`、唯一 expected object ID、exact admission version、三份 quiescence hash、approval/change/actor hash 和有效期生成 strict canonical JSON。另算 approval-envelope SHA-256。不得手工重排字段、补换行、改时间戳或用 short branch name。
6. **在最终容器路径 dry-run。** 使用与 apply 相同的 image digest、repository volume、canonical mount path 和只读输入运行 dry-run；不得先在 Host 或另一目录 dry-run 后直接 apply。确认输出明确为 `databaseCalled:false`、`gitCalled:false`，且 repository/evidence identity 和所有 hash 都通过。Dry-run 失败时丢弃本次发布准备，修复来源后重新审批；不得修改 envelope bytes 迎合 parser。
7. **签发 protected publisher attestation。** 由 protected workflow/environment 在 apply 即将启动时签发 `github-protected-workflow/v1` attestation，绑定 trusted repository、workflow ref/commit、run id/attempt、protected environment、approval SHA-256 与相同 `RecoveryId`。用独立 base64 32-64 bytes key 对 canonical claims 计算 HMAC-SHA-256。`local/v1`、人工本地 HMAC 或缺少 attestation 一律拒绝。
8. **启动一次性 Docker Job。** 镜像必须 digest-pinned、non-root、read-only rootfs、drop capabilities、`restartPolicy: Never`、`backoffLimit: 0`、`activeDeadlineSeconds: 600`，并有独立 workflow timeout。只读挂载 approval/quiescence/attestation，只写挂载受审 repository 与全新 evidence directory；evidence 目标路径必须尚不存在。平台不得自动重试。
9. **保全原始执行证据。** 记录 Job UID、Pod/container ID、节点、开始/结束时间、image digest、最终渲染 Job spec hash、workflow run/attempt、stdout、stderr、exit code、termination reason、deadline/eviction/failover event、repository volume identity 和 evidence 文件 SHA-256。不得只保留 workflow UI 的绿色/红色状态。
10. **Auditor 读取 SQL authority。** 使用独立 auditor principal 查询 `agent.AgentRetainedGitReferenceRecoveries` 中相同 `RecoveryId`，复核 retention/revision、完整 envelope digests、before/delete/after observation、outcome、resulting status/revision、`Completed`、recorded time 与 immutable trigger/effective permissions。文件 JSON 必须与 SQL row 的 canonical result 一致；文件缺失或 publication 失败不能被解释为 SQL 未 commit。
11. **决定保持 freeze 或受控 unfreeze。** 只有 SQL evidence durable、auditor readback 一致、Git after-state 与 outcome 一致、没有 stale owner、backlog 可安全恢复且 reviewer 明确批准时才能按 exact admission version 受控解冻。`Completed=false`、`reference-moved`、任意 indeterminate、SQL/file 不一致或身份漂移时保持 freeze，转入 12.26.5 reconciliation。

正式 apply 命令参数合同见 `tools/CodingAgent.CommitRetentionRecovery/README.md`。生产中只运行已发布 artifact；不得使用 `dotnet run` 触发 restore/build。

### 12.26.3 SQL operator effective-permission preflight

每次 apply 都会在 SQL connection `OpenAsync` 后、source `sp_getapplock` 前自动执行 `SqlServerCommitRetentionRecoveryPermissionValidator`。值班人员不需要、也不得先用高权限连接“预热”或人工取得 applock。Gate 检查的是当前 execution context 的 effective permission，包括 role/database/schema/column inheritance，而不是仅比对登录名或显式 role DDL。

通过条件必须同时满足：

1. `ORIGINAL_LOGIN()` 与 `SUSER_SNAME()` 非空且一致，`USER_NAME()` 与 `CURRENT_USER` 非空且一致，拒绝 impersonated 或不确定 execution context；
2. `EngineEdition` `1/2/3/4/8` 必须对应 LOGIN/SERVER scan capability `1`，Azure SQL Database `EngineEdition=5` 必须对应 capability `0`；未知或不一致组合 fail closed。`EngineEdition=5` 只执行 database-scope contract，logical server login、`loginmanager`、Microsoft Entra/external administrator 与 IAM 由部署审计独立复核；
3. `sys.user_token` 的全部 `DATABASE ROLE` effective token 精确为 `public` 与 `coding_agent_commit_retention_operator`；任何 direct/nested custom role、application role、built-in role 或未来新增 role 都拒绝，即使它没有额外 permission；
4. 在支持 SERVER scan 的 edition 上，`sys.login_token` 的全部 `SERVER ROLE` effective token 精确为 `public`；fixed、user-defined、nested 或未来新增 server role 都拒绝。Azure SQL Database `EngineEdition=5` 不执行该 SERVER-token 查询；database/server token 行必须同时满足非负、唯一、严格递增的 `principal_id`，非空唯一 role name，精确 `GRANT OR DENY` usage 与精确 row count；
5. database scope 没有 `CONTROL/ALTER/TAKE OWNERSHIP/ALTER ANY USER/ALTER ANY ROLE/CREATE USER/CREATE ROLE`，`agent` schema 没有 `VIEW DEFINITION/ALTER/CONTROL/TAKE OWNERSHIP`；
6. database scope 没有 broad metadata visibility；在支持 SERVER scan 的 edition 上也没有 broad server metadata visibility、`CONTROL SERVER`、`ALTER ANY LOGIN`、`IMPERSONATE ANY LOGIN` 或 `ALTER*`、`CREATE*`、`EXECUTE*` 等 elevated server mutation permission；
7. 对 `GetRetainedGitReferenceForRecovery`、`RecordRetainedGitReferenceRecovery` 有 effective `EXECUTE`，对七个普通 retention procedures 没有 effective `EXECUTE`；
8. 对 retained-reference/recovery 和 admission control/event 四张表没有 effective `SELECT/INSERT/UPDATE/DELETE/ALTER/CONTROL/TAKE OWNERSHIP`，且任何 column-level `SELECT/INSERT/UPDATE` grant 都不存在；
9. 每个可见 `USER::principal` 都没有 effective `IMPERSONATE`；在支持 LOGIN scan 的 edition 上，每个可见 `LOGIN::principal`（包括 certificate/asymmetric-key mapped principal）也没有 effective `IMPERSONATE`。

处置两个精确错误码时必须区分调用阶段：

- `policy_error: OperatorPermissionContractViolation`（exit `5`）：validator 已得出合同违反；本次 invocation 尚未取得 source-lock，也未进入 ref inspect/compare-delete。保持 freeze，保全 identity/violation 输出，由 DBA 移除多余 role/grant/impersonation 或补回且仅补回两个 required procedure `EXECUTE`；禁止换成更高权限 principal。
- `database_error: OperatorPermissionValidationIndeterminate`（exit `6`）：validator 的显式 60 秒命令 timeout 到期，或因查询、列数/列名、不可读字段类型、SQL 状态无法确证；本次 invocation 同样尚未取得 source-lock 或进入 ref compare-delete。保持 freeze，检查目标 database、连接路由、metadata/effective-permission visibility、SQL error/failover 和 result-set 完整性；不得把“无法验证”降级为通过。

只有这两个精确 code 可以按当前调用顺序判定为 pre-lock failure。其他 exit `5/6` 可能发生在 `Get` 或 `Record`，仍按 Git 已可能运行处理。修复权限后必须使用原 approval/`RecoveryId`（仍有效时）重新启动一个 `backoffLimit: 0` Job；不能让平台自动 retry，也不能因为 preflight 失败而扩大 operator 能力。

当前仓库具备 unit/source-contract 与 opt-in live integration matrix，但没有在目标 SQL Server/Azure SQL 实际运行就没有 principal evidence；skipped case 不是通过。首次上线必须由 DBA 在隔离目标环境先用最小 operator 身份确认正常通过，再分别注入 direct/nested custom database role、user-defined server role、database/schema grant、column grant、specific USER/LOGIN impersonation、broad metadata visibility、server/database built-in role、elevated server permission、validation-query/result-shape failure 与 failover，逐项确认 fail closed 并保全 engine/version、principal DDL、tool digest 和原始结果。

### 12.26.4 结果分类与最低处置

| 结果 | 含义 | 值班处置 |
|---|---|---|
| exit `0` 且 auditor/file 一致 | 本次命令完成其受审结果发布 | 仍需核对 `Completed`、outcome 和 Git after-state；不得仅凭 exit code 自动解冻 |
| exit `2` | 参数/usage 错误 | 不接触旧 envelope bytes；修复生成流程并重新走审批 |
| exit `3` | source/unverified，或已记录非完成 Git outcome | 保持 freeze，检查 stdout status、文件 evidence 和 SQL row；不得旁路删除 |
| exit `4` | source-lock/tuple/ref/delete conflict | 保全 owner、revision、OID 和 SQL evidence；调查并发或 ref move，禁止改用强制删除 |
| exit `5` | publisher/admission/procedure policy 失败 | 仅精确 `OperatorPermissionContractViolation` 是 pre-lock；其他 policy failure 不能推断 Git 未运行 |
| exit `6` | SQL/result/cancellation 未知 | 仅精确 `OperatorPermissionValidationIndeterminate` 是 pre-lock；其他 database failure 按 unknown commit 处理 |
| exit `7` | SQL evidence durable、文件 publication 失败 | 相同 ID/envelope 加 fresh attestation，向新的 evidence path 重发；不得再次 mutation |
| Job deadline/kill/eviction，无完整终态 | 外层 indeterminate | 保持 freeze，保存 Job/Kubernetes/SQL/Git 证据，然后执行 same-ID reconciliation |

特别注意：`GetRetainedGitReferenceForRecovery` 成功后，工具可能已经执行 `InspectReferenceAsync` 与 `DeleteReferenceIfMatchesAsync`，随后 `RecordRetainedGitReferenceRecovery` 才因 admission drift、SQL timeout/failover、policy 或容器终止失败。因此 exit `5/6`、进程被杀或外层 600 秒 deadline 都不能作为“Git 肯定未运行”的证明。

### 12.26.5 Same-ID reconciliation、重跑与冲突

1. 保持原 freeze、drain、fence，不要启动 Worker，也不要创建新 recovery attempt。
2. 固定原 approval envelope bytes、SHA-256 和 `RecoveryId`；先由 auditor 查询是否已有 row。即使查询暂时无结果，也不能直接假定 transaction 未 commit，应结合 SQL failover/replica 路由和时间线复核。
3. approval 仍有效时，由 protected workflow 为同一 approval/ID 签发 fresh attestation，并使用新的、不存在的 evidence path 重跑。SQL 已有 exact row 时返回 replay，不再调用 Git；没有 row 时工具在同一 source-lock 下重新 inspect，并根据当前 ref 状态收敛为 already-missing、exact compare-delete、moved 或 retained ManualRecovery。
4. SQL 已记录 `Completed=false` 时，同一 ID 永远只 replay，不会再次删除。不要循环重跑期待 outcome 改变。
5. 只有失败原因被独立修复、当前 resulting revision 和 ref/object 重新取证、旧尝试已完成 custody 对账并获得全新 approval 后，才可使用新 `RecoveryId`。新尝试必须绑定当前事实，不能复制旧 expected revision/OID。
6. `reference-moved` 表示 ref 当前指向不同 OID；禁止把新 OID 填入旧 approval、禁止 `git branch -D`、禁止裸 `git update-ref -d`。如确需处理新 ref，必须作为独立恢复对象重新审批。
7. 不同 `RecoveryId` 命中相同 `(RetentionId, ExpectedRevision)` 或 envelope 任一字段不同即为冲突。不得删除/更新 `agent.AgentRetainedGitReferenceRecoveries`、不得直接改 parent retention row、不得关闭 immutable trigger。

如果 approval 在 reconciliation 前过期，不得修改 `approvalIssuedAt`/`approvalExpiresAt`、重算 hash、换 `RecoveryId` 或补签本地 publisher。由 auditor 确认 SQL durable state，封存原 Job/Git/SQL 时间线，进入独立批准的 custody repair。未知 Git/SQL 边界尚未解释前 admission 保持 frozen。

### 12.26.6 Git 与 SQL 禁止动作

整个事件期间禁止：

- 直接执行 `git branch -D`、不带 expected OID 的 `git update-ref -d`、remote ref delete、目录删除或任何绕过 `IGitTool.InspectReferenceAsync` / `IGitTool.DeleteReferenceIfMatchesAsync` 的 mutation；
- 用 short branch name、当前观察到的新 OID 或人工猜测替换 approval 中的完整 ref/expected object；
- 直接 `INSERT/UPDATE/DELETE` recovery evidence 或 parent retention row，禁用 `TR_AgentRetainedGitReferenceRecoveries_Immutable`，或授予 operator/auditor broad role；
- 覆盖已有 evidence 文件、把文件 JSON 当作比 SQL 更高的 authority，或因 publication 失败重做 Git；
- 把 local publisher、Host dry-run、fake/mock result、静态 Kubernetes YAML、未配置真实 SQL 导致的 skipped tests 当作上线签署证据。

唯一允许的 Git mutation 调用仍是：

```text
IGitTool.InspectReferenceAsync
IGitTool.DeleteReferenceIfMatchesAsync
```

唯一 durable recovery authority 是 `agent.AgentRetainedGitReferenceRecoveries` 的 append-only row；canonical file 只用于外部 custody 和交叉校验。

### 12.26.7 解冻、复盘与现场验收

受控 unfreeze 前由 reviewer、operator 和 auditor 三方确认：SQL row 与文件 hash 一致；Git after-state 与 outcome 一致；`Completed`/resulting status/revision 满足合同；source-lock 已释放；无旧 Worker/lease 可复活；Job 不会因 controller 重试再次启动；HMAC/operator 短期凭据已撤销；evidence 已进入只读 custody。解冻必须使用当前 exact admission version，并保留解冻事件和恢复后的 canary/backlog 指标。

复盘至少覆盖：为什么进入 `ManualRecovery`、freeze/drain/fence 是否充分、source-lock contention、compare-delete before/after、SQL commit 与 publication 时间线、600 秒 hard deadline 是否合理、same-ID replay 是否收敛、权限是否保持最小化。首次生产验收还必须在目标 SQL Server/Azure SQL、Docker/Kubernetes、真实共享 RWX、至少两个 Worker 和 SQL HA/failover 环境执行 kill/timeout/ref-move/publication-failure 场景。缺失现场证据时结论保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 12.27 Command-approval operator SQL 权限事件与上线核验

### 12.27.1 值班判定与立即动作

启用 operator plane 时，只要 startup 报告 permission contract violation、validation indeterminate、central revocation coverage 不足，或 operator endpoint 未进入 ready，都按安全阻断处理，不得通过换用 runtime/DBA 凭据、临时加入 broad role、直接授表权限或关闭 startup validator 恢复服务。立即停止 operator admission，保留 API/Worker 其他平面现状，建立 incident/change record，并固定：部署版本、镜像 digest、Pod/container identity、SQL endpoint/database、`EngineEdition`、operator credential version、错误分类、UTC 时间、stdout/stderr 与平台 event。

生产 operator 身份的 effective database-role token 必须精确为 `public` + `coding_agent_command_approval_operator`；支持 SERVER scan 时 server-role token 必须精确为 `public`。任何额外 built-in/custom/nested/future role 都视为 drift。不要仅查询显式 role membership 后宣布安全；必须以 operator 自身连接运行完整 effective-role、permission、impersonation 与 metadata protocol。

### 12.27.2 受控诊断顺序

1. **保持 fail closed。** 不开放 operator endpoint，不人工代执行 `DecideAgentCommandApprovalAndRequeueJob`，不复用 runtime/auditor/migration identity。
2. **确认连接 authority。** 核对 `ConnectionStrings:CodingAgentCommandApprovalOperator` 的 secret/version、目标 server/database、认证类型和 `Pooling=false` 的现场测试配置；禁止把连接字符串或 token 写入日志。
3. **以 operator 自身复跑。** 在隔离诊断容器中运行同一版本 validator，记录 `EngineEdition` 与 SERVER/LOGIN scan capability。只接受 `1/2/3/4/8 -> 1` 或 Azure SQL Database `5 -> 0`。
4. **验证八结果集协议。** 依序检查 identity、database roles、server roles、permission manifest、database impersonation、login impersonation、metadata visibility、elevated server permissions；任何额外/缺失 result set、列/type/null/order/row-count drift 都按 `Indeterminate`，不要人工忽略。
5. **核对 exact roles。** role token 的 principal ID 必须非负、唯一、严格递增；name 唯一非空；usage 精确为 `GRANT OR DENY`。额外 role 先调查继承链和变更来源，不得通过扩展 allowlist 快速放行。
6. **核对 reviewed procedures。** 只有四个 operator procedures 应具备 `EXECUTE`；required grant 缺失或任何 reaper/dispatch/cancellation/revocation 等 forbidden procedure grant 都阻断。
7. **核对 protected data。** 七张 command-approval/job 表不得有 table/column `SELECT/INSERT/UPDATE/DELETE`，也不得有 `ALTER/CONTROL/TAKE OWNERSHIP`。逐列检查 `SELECT/INSERT/UPDATE`，不要只看 object-level deny。
8. **核对 impersonation 与 metadata。** 枚举所有可见 `USER::` 和适用 edition 的 `LOGIN::` effective `IMPERSONATE`，包括 certificate/asymmetric-key principal；同时检查 database/server broad metadata visibility 和 elevated server permission。
9. **由 migration/DBA 修复。** 在独立受审变更中撤销错误 role/grant、恢复 required procedure grant 或修正部署对象。不要由 operator 自己改变权限，不自动删除未知 principal/role。
10. **fresh credential + cold startup。** 修复后轮换 operator credential，终止旧 session，冷启动一个新 Pod/container 并重跑 startup validator 与 central revocation coverage；只有确定通过后才逐步恢复 operator admission。

### 12.27.3 Live acceptance 取证矩阵

现场验收必须分别在目标 SQL Server 2022 和 Azure SQL Database SKU 使用独立随机 SQL LOGIN/USER 或目标 contained/Entra identity。identity 只能加入 operator role，测试连接使用 `Pooling=false`；admin 连接只做 setup、单一 mutation 和 cleanup。每个 case 都应留存 before/after permission inventory、validator classification、脱敏错误、SQL/version/identity、开始结束 UTC、cleanup result 和 artifact SHA-256。

至少执行 allowed baseline、database `ALTER`/`VIEW DEFINITION`、schema `ALTER`/`EXECUTE`、server `ALTER ANY LOGIN`/`VIEW ANY DEFINITION`、custom/nested database role、`securityadmin`/`serveradmin`/`sysadmin`、USER/LOGIN/certificate/asymmetric-key impersonation、required procedure grant removal、forbidden procedure grant、table/column grant、`EXECUTE AS USER/LOGIN` context drift、query timeout、列/type/null/result-count protocol drift以及 cleanup failure。每个负向 case 必须证明在任何审批 mutation 前 fail closed；测试后复核 role/login/user 和 grant 均已清理。

本地定向结果为 `25 passed / 18 skipped / 0 failed`（`43 total`）。`18` 个 skip 只代表未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，不是现场通过。当前主机没有 Docker CLI 和原生 Bash；因此 Docker image/durable lifecycle、原生 `bash -n`、真实 SQL Server/Azure SQL、Kubernetes admission/runtime、多 replica/RWX、kill/failover、网络分区和长期 soak 仍待外部环境证明。

### 12.27.4 禁止动作与恢复条件

禁止把 operator 加入 `db_owner`、`securityadmin`、`serveradmin`、`sysadmin` 或任意额外 role；禁止授予 schema-wide `EXECUTE`、broad metadata visibility、direct table/column data access、USER/LOGIN impersonation；禁止为未知 edition、timeout、SQL error 或 protocol drift 增加“暂时允许”；禁止让 admin session 代替 operator session 验证；禁止把 skipped/static/fake/local evidence 写成 production acceptance。

只有 exact role/token、八结果集 manifest、central credential revocation coverage、冷启动、operator canary 和独立审计均通过，且变更/凭据撤销证据进入不可变 custody 后，才可恢复 operator admission。Production execution backend 继续要求 Docker，Host 仅限受信本地开发；成熟度保持 `repository/local contract passed; live production acceptance pending`。

固定设计对照为 OpenHands Software Agent SDK `611629e6999ad398dc49c761721eefe18d5e6bd9` 与 Gemini CLI `5411f113cafae26161b4969b0237b8e1e024e2c2`；前者的 execution/workspace 分层和后者的 trusted workspace/sandbox expansion 只能作为补充防线，不能替代 SQL Server effective-permission authority。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 12.28 Runtime SQL identity 与 effective-permission Gate 处置（2026-08-28，星期五）

### 12.28.1 正常运行合同

- runtime database role token 必须精确为 `public` 与 `coding_agent_runtime`。支持 SERVER scan 的 SQL Server edition 上，server token 必须精确为 `public`；额外 fixed/custom/nested role 均为越权，不得临时加入 allowlist。
- `EngineEdition` 只接受 `1/2/3/4/8 -> LOGIN/SERVER capability 1` 或 Azure SQL Database `5 -> capability 0`。Azure 分支必须保留空 server role、LOGIN impersonation、server metadata 和 elevated server permission 结果集；未知 edition、null 或 capability 不一致按未知权限状态处理。
- validator 使用 `CommandTimeout=60`，八结果集顺序固定为 identity、database roles、server roles、permission manifest、USER impersonation、LOGIN impersonation、broad metadata visibility、elevated server permissions。额外或缺失 result set、column/type/null/order/count drift 均不可忽略。
- identity 必须满足 `ORIGINAL_LOGIN() = SUSER_SNAME()` 且 `USER_NAME() = CURRENT_USER`。role principal ID 必须非负、唯一且严格递增；role name 必须非空唯一；usage 必须精确为 `GRANT OR DENY`。permission manifest 的 ordinal、RuleId、securable、class、permission、scope、expected/effective bit 必须逐项精确。
- `Contract` 表示已确定的权限合同违反；`Indeterminate` 表示连接、查询、timeout、engine capability 或结果协议使权限无法确定。两者都必须让 startup/readiness fail closed。日志只能保留分类、稳定错误代码和 SQL error number，不得写 credential、连接字符串、query text 或原始数据库消息。

### 12.28.2 Startup Gate 失败处置

1. **停止 rollout。** 保持 admission frozen，不扩容失败版本，不让旧 runtime credential 绕过新 Gate，也不切换到 migration/admin/operator identity。
2. **确定分类。** `Contract` 进入权限越界变更流程；`Indeterminate` 进入连接、engine、timeout、catalog/protocol drift 调查。不得把 `Indeterminate` 重试成功一次视为稳定通过。
3. **以 runtime 自身复跑。** 使用与 Pod 相同镜像、配置和独立 runtime credential，设置 `Pooling=false`，冷连接执行同一 validator；admin session 只能读取部署侧 inventory，不得代跑 validator。
4. **核对 identity/engine。** 留存脱敏 server/database identity、SQL product/version、`EngineEdition`、capability、开始结束 UTC 和 correlation ID。若 execution context 已被 `EXECUTE AS`、proxy 或连接池污染，立即销毁连接并轮换 credential。
5. **核对 exact roles。** 检查数据库和适用的 server effective token；调查额外 role 的 membership chain、owner 与变更来源。禁止先删除未知 principal 或自动重写 role graph。
6. **核对 permission manifest。** 按显式 ordinal 检查 required procedure `EXECUTE`、forbidden procedure、database/schema/server broad permission、受保护表的 table/column data permission、metadata visibility 和 elevated server permission。任何 duplicate/reorder/truncation/null/非法 `EffectiveGranted` 都按协议损坏处理。
7. **核对 impersonation。** 枚举所有可见 `USER::principal` 与适用 edition 的 `LOGIN::principal` effective `IMPERSONATE`，包括 certificate/asymmetric-key mapped principal；不要只检查普通 SQL user/login。
8. **由 migration/DBA 修复。** 权限修复必须来自独立、受审、可回滚的变更；runtime identity 不得自助修复。修复后轮换 credential、终止旧 session、冷启动单个 canary 并重新运行完整 Gate。
9. **逐步恢复。** 只有 startup validator、credential revocation、readiness、审计事件和 canary job 均通过，且证据进入不可变 custody 后，才可解除 admission freeze 并逐步扩容。

### 12.28.3 Live acceptance 矩阵

目标 SQL Server 2022 和目标 Azure SQL Database SKU 必须分别使用独立随机 SQL LOGIN/USER 或受审 contained/Entra identity。identity 只能加入 runtime role，测试连接使用 `Pooling=false`；admin 连接只负责 setup、单一 mutation 与 cleanup。每个 case 留存 before/after role 与 permission inventory、validator classification、脱敏 error、产品版本、identity、开始结束 UTC、cleanup outcome 和 artifact SHA-256。

至少覆盖：allowed baseline；额外 custom/nested/fixed role；database/schema/server `ALTER/CONTROL/TAKE OWNERSHIP`；database/server metadata visibility；USER/LOGIN/certificate/asymmetric-key impersonation；required procedure grant removal；forbidden procedure grant；受保护表 table/column `SELECT/INSERT/UPDATE/DELETE`；identity/execution-context drift；未知/null/inconsistent engine capability；query timeout/cancellation；duplicate/reordered/tampered/truncated/null permission manifest；列名、列数、类型、排序、row count 和 result-set count drift；cleanup failure；SQL HA/failover 与连接池旧 session。每个负向 case 必须证明在任何 job mutation 前 fail closed。

### 12.28.4 本地证据与生产边界

第 160 轮定向 Gate 为 `31 passed / 19 skipped / 0 failed`（`50 total`）。完整 Gate 为 Release build `0 warnings / 0 errors`、Unit `2138 passed / 4 skipped`、Integration `1439 passed / 443 skipped`、Python `1219 ran / 30 skipped`、browser SSE `20 passed`，NuGet direct/transitive vulnerability findings 为 `0`。7 个 production validators、GitHub attestation CLI、actionlint `1.7.12`、zizmor `1.29.0` 和 ShellCheck `0.11.0` 通过。

Windows Kubernetes attempt `runtime-sql-identity-round160-20260828-306fc2e2e8ce4bd0b64a4ca465cbbf6a` 只证明本地 rendered/static manifest contract。Event Archive Restore artifact 为 `56 files / 27 libraries`；首次因 `published-help.txt` 使用 CRLF 而失败，原始失败已保留，随后规范化为 UTF-8 no BOM/LF-only 并复验通过。

当前主机没有 Docker CLI、原生 Bash，也未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`。`19` 个定向 skip 与 `443` 个 Integration skip 均不能写成现场通过。Production backend 必须是 Docker，Host 仅限受信本地开发；真实 SQL Server/Azure SQL、Docker durable lifecycle、Kubernetes API/admission、Ingress/LB、多 replica、共享 RWX、Worker kill/failover、SQL HA/network partition 和长期 soak 仍待外部环境证明。成熟度保持 `repository/local contract passed; live production acceptance pending`。

固定 GitHub 设计对照为 OpenHands Software Agent SDK `611629e6999ad398dc49c761721eefe18d5e6bd9`、Gemini CLI `5411f113cafae26161b4969b0237b8e1e024e2c2`、LangGraph `bdb8a9c7a4aa1390af225f6a5d292e5088659bd5`、SWE-agent `3ea751c087f32b16e039a2233dd6eefecef325d5` 与 OpenHands `1a7130ce96331a4c645b36e42c25b7e92af555fa`。它们只能提供 execution/workspace 分层、trusted workspace、sandbox、checkpoint/trajectory 等参考，不能替代本项目的 SQL authority 与 live acceptance。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

## 12.29 LLM token reservation recovery operator permission Gate 处置（2026-08-28，星期五）

### 12.29.1 正常 apply 顺序与最小权限合同

1. authorized apply 使用 dedicated recovery connection string 创建冷连接，并强制 `Pooling=false`、`ApplicationName=CodingAgent.LlmTokenReservationRecovery`；不得复用 runtime、auditor、migration、DBA 或旧连接池 session。
2. `OpenAsync` 后立即由 operator identity 自己运行 permission validator。只有 validator 完整通过后才允许创建 mutation command；因此 `OperatorPermissionContractViolation` 与 `OperatorPermissionValidationIndeterminate` 都是 pre-mutation failure。
3. database effective roles 必须精确为 `public` 与 `coding_agent_llm_token_reservation_operator`；适用 edition 的 server roles 必须精确为 `public`。额外 fixed/custom/nested role 即使暂未显现已知 grant 也必须拒绝。
4. `EngineEdition` 只接受 `1/2/3/4/8` 且 LOGIN/SERVER scan capability 为 `1`，或 Azure SQL Database `5` 且 capability 为 `0`。未知、null、不一致组合不可重试放行。
5. identity 必须满足 `ORIGINAL_LOGIN() = SUSER_SNAME()` 与 `USER_NAME() = CURRENT_USER`。发现 `EXECUTE AS`、proxy、连接池 execution-context residue 或身份空值时销毁连接、轮换 credential，并调查来源。

### 12.29.2 九结果集协议与动态 procedure inventory

validator 的 `CommandTimeout=60`，只接受以下顺序：

```text
1 identity
2 database effective-role tokens
3 server effective-role tokens
4 permission manifest
5 USER impersonation inventory
6 LOGIN impersonation inventory
7 broad metadata visibility inventory
8 unexpected executable agent procedure inventory
9 elevated server permission inventory
```

role token 要求 principal ID 非负、唯一且严格递增，role name 非空唯一，usage 精确为 `GRANT OR DENY`。permission manifest 按显式 ordinal 核对 RuleId、securable、class、permission、scope、ExpectedGranted、EffectiveGranted 和总行数。Gate 拒绝 broad database/schema mutation、DDL、DML、`EXECUTE`、metadata visibility、USER/LOGIN/certificate/asymmetric-key impersonation、elevated server permission，以及 `AgentRunAttempts`、`AgentLlmOperations`、`AgentLlmDispatchAttempts`、`AgentLlmTokenReservationRecoveries` 的 table/column permission。

第八个结果集必须基于 `sys.procedures` 动态枚举当前 principal 对 `agent` schema 中除 `ReleaseAgentLlmPreDispatchTokenReservation` 外的 effective `EXECUTE`。任意返回行都表示越权；不要维护或临时缩短一个静态 forbidden-procedure list。列名、列数、类型、null、排序、重复、截断、额外/缺失行或 result set 都按协议损坏 fail closed。

### 12.29.3 分类、值班动作与 mutation result 协议

| 输出 | Exit | 权威含义 | 值班动作 |
|---|---:|---|---|
| `policy_error: OperatorPermissionContractViolation` | 5 | 已确定的 role/permission/identity 合同违反；mutation command 尚未创建 | 保持 admission freeze，由 DBA/migration 路径修复 grant/role/identity，轮换 credential 后以冷连接复跑 |
| `database_error: OperatorPermissionValidationIndeterminate` | 6 | 连接、SQL、timeout、engine capability 或结果协议无法确证；mutation command 尚未创建 | 按未知权限状态处理，保全脱敏 SQL error number 和环境 inventory，禁止 catch-all allow 或切换管理员身份 |

其他 exit `5/6` 仍可能来自 publisher policy、stored procedure 或数据库 execution，不能仅凭 exit code 推断 mutation 未运行；必须同时匹配上述精确 code。日志不得保存连接字符串、query text、credential 或原始 SQL message。

permission Gate 通过后，reviewed procedure 的响应仍必须 exactly one result set、one row、three columns，顺序和类型固定为 `WasApplied bool`、`RecoveryId Guid`、`AppliedAt DateTimeOffset`。额外行/结果集、额外列、列顺序/名称/类型漂移、null、RecoveryId mismatch 或默认时间全部按 database failure 处置。exit `6` 或 Job kill 发生在 procedure execution 后时结果可能未知，必须先查 recovery ledger，禁止盲目重做 mutation。

### 12.29.4 Live SQL 现场矩阵与当前边界

SQL Server 2022 与目标 Azure SQL Database SKU 必须分别使用随机独立 operator LOGIN/USER 或受审 contained/Entra identity；只加入 operator role，设置 `Pooling=false`。admin session 只能做 setup、单一 permission mutation 与 cleanup，validator 必须由 operator 自身执行。至少覆盖 baseline、custom/nested/fixed role、database/schema/server broad permission、metadata visibility、execution-context drift、USER/LOGIN/certificate/asymmetric-key impersonation、required procedure grant removal、unexpected procedure grant、四表 table/column permission、engine/protocol drift、timeout/cancellation、cleanup failure和 HA/failover。

本地最终定向 Unit 为 `99 passed / 0 skipped / 0 failed`；Live SQL inventory `16` 项全部因未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 跳过，结果为 `0 passed / 16 skipped / 0 failed`。当前主机也缺少 Docker CLI 和原生 Bash。Production execution backend 必须是 Docker，Host 仅限受信本地开发；这些 skipped/static/local 证据不得冒充 production acceptance。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。

### 12.29.5 第 161 轮完整 Gate 与值班证据边界

最终 repository/local Gate 为：Release build `0 warnings / 0 errors`；Unit `2171 passed / 4 skipped / 0 failed`；Integration `1439 passed / 459 skipped / 0 failed`；Python `1219 ran / 30 skipped / 0 failed`；browser SSE `20 passed / 0 failed`；JavaScript syntax `2 files passed`；NuGet direct/transitive vulnerability findings 均为 `0`。7 个 production validators、GitHub attestation CLI contract（`6 workflows / 9 invocations`）、checksum-pinned actionlint `1.7.12`、zizmor `1.29.0`（`42` 个 reviewed ignore）与 ShellCheck `0.11.0`（`5 files`）通过；原生 `bash -n` 因 Bash 不可用未运行。

Kubernetes attempt `llm-token-reservation-recovery-permission-round161-20260828-b9ad6477059041aa9b3e7c50a79c46bc` 为 `passed`，artifact contract 声明 `7` 个文件，归档目录实际 `8` 个文件；Kubernetes `1.36.0`，固定 schema bundle `9 schemas / 1612671 bytes`，manifest SHA-256 `b22c1f9b5440e809d374549ec2fdeca213e31285e7e169276878852ecb4cfdff`。这只是 rendered/static manifest evidence，不能登记为 cluster admission 或 runtime passed。Event Archive Restore artifact 为 `56 files / 27 libraries`，SQL SHA-256 `6119104a2022f9f87a601d578547136ceaf19e5bd0ebd93dd2d3c3d8dfa3b9fd`；首次 CRLF hygiene 失败和修复后成功日志必须同时留存。

值班签收时必须把 `4` 个 Unit skip、`459` 个 Integration skip、`16` 个 live SQL skip、无 Docker、无 Bash、无 SQL master connection 分别登记为未验收原因。不得把 static render、本地 validator、synthetic fixture 或 skipped case 写入 production-signoff passed 集合；成熟度保持 `repository/local contract passed; live production acceptance pending`。

## 12.30 LLM token reservation recovery artifact publication 处置（2026-08-28，星期五）

### 12.30.1 发布前置条件与隔离边界

高权限 token ledger recovery executable 不得从开发机 `bin/`、generic CI evidence、手工 zip、浮动 branch artifact 或未受保护 workflow 进入生产。canonical 发布源只能是 default-branch push 的 `production-ci.yml`：Release build 与全部 repository gate 成功后，以 `--no-build --no-restore`、`UseAppHost=false`、`PublishReadyToRun=false` 生成 `artifacts/llm-token-reservation-recovery`。已有 Event Archive Restore publish 同样必须显式 `--no-restore`，避免 publish 阶段隐式解析或获取新 dependency graph。

validator 必须证明 exact reviewed relative-file inventory、exact dependency library identity/type closure、唯一 first-party project、唯一 target graph、canonical LF-only published help，以及 file-count/byte bounds。任何 `.exe`/apphost、配置或数据文件、sibling `.deps.json`/`.runtimeconfig.json`、未知文件、API/Application/Infrastructure/Worker/EventArchive/EventRetention first-party closure、ASP.NET/Semantic Kernel/OpenAI/OpenTelemetry dependency、duplicate JSON member、symlink、Windows reparse point/junction、hard link、非 regular file 或预先存在的 `validation-report.json` 都是发布 blocker。不得通过扩宽 glob、跳过文件、删除负向 test 或把 validator 改成 warning 处置漂移。

### 12.30.2 Staging、protected publication 与 attestation custody

1. `test-build-scan` 只有在全部步骤成功、event 为 default-branch push 时才上传 1 天 staging artifact，并输出 GitHub 返回的 immutable artifact ID 与 `sha256:` digest。generic `production-ci-evidence` 不得包含该 payload。
2. 独立 `attest-llm-token-reservation-recovery` job 必须运行在 GitHub-hosted `ubuntu-24.04`，使用 `production-artifact` environment；build job 不持有 `id-token:write` 或 `attestations:write`，protected job 只授予 `contents:read`、`id-token:write`、`attestations:write`。
3. protected job 只能按 source artifact ID 下载，并设置 `digest-mismatch:error`。按名称、pattern、latest run 或人工复制下载都不能形成 production custody。
4. 下载后读取 staging report，删除它，以同一个 validator 隔离复验并原子写回 report；新 report 与 staging report 的 canonical bytes/SHA-256 必须完全一致。随后对 artifact 全文件生成排序、portable、无重复的 `subjects.sha256`，并把 exact repository、commit、ref、workflow ref/SHA、run id/attempt、environment、source artifact ID/digest、validator schema/report digest 写入 predicate。
5. `actions/attest-build-provenance` 只接受该 subject manifest 与专用 predicate type `.../attestations/llm-token-reservation-recovery-publication/v1`。publication helper 必须解析返回的 Sigstore bundle，复核 in-toto statement、完整 subject set、predicate bytes 和发布 identity；它明确不把结构解析冒充 signature verification。
6. checksum-pinned、root-owned、mode `0755` 的 GitHub CLI 必须直接执行 `/usr/local/bin/gh attestation verify`，绑定 exact repository、signer workflow、workflow digest、predicate type、source commit/ref，并拒绝 self-hosted runner identity。成功后才允许上传 14 天 attested publication。
7. 无论 protected job 成败，cleanup job 都按 immutable staging artifact ID 调用 GitHub REST DELETE；只接受 `204` 与 already absent/expired `404`。非法 ID、其他 HTTP 状态或无法确认删除均需告警并保留 custody incident。

### 12.30.3 消费、回滚与值班禁令

final publication 的 `publication.json`、predicate、subjects manifest、attestation bundle、validation report 和 payload 必须作为一个不可拆分 custody object 保存。消费方先运行 publication `verify`，再使用受信 GitHub CLI重新验证签名身份，并将 final artifact ID/digest、bundle digest、subjects digest、entrypoint digest 和目标 image digest写入 release record。禁止只复制 DLL、只看 workflow 绿灯、依赖 artifact 名称、忽略 source artifact digest，或在 revalidation/attestation/cleanup 失败后继续部署。

该 artifact attestation 与运行时 `coding-agent.llm-token-reservation-recovery-publisher-attestation/v1` 是两个独立 trust boundary：前者证明 executable supply chain；后者由 protected workflow 在 apply 即将启动时以独立 HMAC key 绑定 approval hash、RecoveryId 和不超过 900 秒窗口。二者缺一均不得执行 `--apply`。正式 Job 还必须使用 digest-pinned Docker image、独立 operator secret、`restartPolicy: Never`、`backoffLimit: 0` 与外层 deadline；Host 或裸 DLL仅允许受信本地 dry-run。

若 final artifact 或 bundle 验证失败，回滚是撤销该 release/镜像 digest 并重新从已审查 commit 走完整 publish，不是覆盖原 artifact、编辑 report/predicate、重签旧 payload 或延长 staging retention。若 cleanup 失败，保留 source/final artifact IDs、digests、run/attempt、environment approval audit 和 HTTP 状态；先关闭 custody gap，再允许下一次 release。

本轮 repository/local 证据仍不能替代 GitHub protected environment、OIDC/Sigstore live verification、pushed image digest、真实 Docker/Kubernetes Job、目标 SQL Server/Azure SQL、secret custody、故障注入与长期 soak。成熟度保持 `repository/local contract passed; live production acceptance pending`。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。


## 12.31 Round 162 recovery publication verification and incident handling (2026-08-28)

### 12.31.1 Preserved failed attempts

Never overwrite the first publish directory or its failure logs. The original artifact under `artifacts/llm-token-reservation-recovery-publication-round-162/llm-token-reservation-recovery/` first failed because Windows emitted CRLF help and then, after help-only normalization, failed because the executable did not publish the required protected-workflow safety phrase. Both failures are authoritative regression evidence; replacing them with a later green result would destroy the integration history.

The corrected artifact is isolated under `corrected-production/llm-token-reservation-recovery/`. Its raw help was `842` bytes with `15` carriage returns and SHA-256 `a11bb57d0a4fe154afa20b106ac5941c2256e9053807fa0f8a5b3f9756408dd8`; canonical normalization produced `827` UTF-8 bytes, LF-only with a final LF, SHA-256 `f0b1247c540ee11dfe7012161426e67b92fc47a7fa875ddaff2e71cc7aae9b70`. The final validator accepted `48 files`, `24 libraries`, and `13,041,930` bytes; entrypoint SHA-256 is `d71f337411086840366cc0ca7eebafe6ba39d54c4468460a7d81653629619503`.

### 12.31.2 Publication drift response

A missing help phrase, CR/BOM, unknown file, library/version/type drift, sibling manifest, apphost, hard link, reparse point/junction, unstable identity, file replacement, or final-tree mismatch is a release blocker. Preserve the entire failed attempt, fix source or contract code, rebuild to a new path, and rerun the raw-help failure plus canonical normalization plus final validation chain. Do not patch a published DLL, edit the validation report, widen an allowlist to make an unexplained payload pass, or reuse a stale report.

The full Python gate also caught a stale replay workflow validator after the production test command was strengthened with `--no-restore`. The accepted remediation was to strengthen the validator and add a mutation test that removes `--no-restore`; weakening the workflow was not accepted. When a mutation test fails for an unrelated earlier invariant, first repair the repository baseline so every mutation reaches the intended assertion.

### 12.31.3 Local gate and remaining live runbook

Final local evidence: Unit `2174/4 skipped`, Integration `1439/459 skipped`, Python `1272/31 skipped`, browser SSE `20`, vulnerability findings `0`, repository hygiene `859 files`, actionlint `1.7.12`, zizmor `1.29.0`, ShellCheck `0.11.0`, and Kubernetes static attempt `llm-token-reservation-recovery-publication-round162-20260828-b8458de0cf82460d9063057404938144` in `passed` state with seven declared files. Native `bash -n` was not executed because Bash is unavailable.

Before production sign-off, run the same commit through protected GitHub publication, live `gh attestation verify`, digest-pinned Docker image acceptance, target SQL permission/rollback/concurrency/expiry/failover matrix, Kubernetes server-side admission and runtime, NetworkPolicy connectivity, multi-replica lease takeover, backup/restore, and long-duration fault/soak tests. Skipped, static, synthetic, Host, or local evidence cannot be promoted to production acceptance. Status remains `repository/local contract passed; live production acceptance pending`.

## 12.32 API principal/tenant ownership migration 与事故处置（2026-08-28，星期五）

### 12.32.1 正常升级顺序

1. 冻结新 Job submission，记录当前 scoped credential/owner/scope inventory，drain Worker 到 0 并等待所有 lease/fence 收敛；备份 SQL 与 legacy JSON source。
2. 盘点 `agent.AgentJobs`、`agent.AgentConversationEntries` 及旧 `App_Data/jobs`。分别记录 legacy row/file 数量与明确业务 owner；禁止按调用时间、当前 Key 或本地默认值猜测 owner。
3. 若 SQL 没有 pre-owner rows，从真实 `coding-agent-migration-secrets` 同时删除 `agent-legacy-owner-tenant-id-sha256` 和 `agent-legacy-owner-principal-id-sha256`。若存在，将全部 legacy rows 明确归属给一个受审 owner 并同时设置两个 exactly 64 lowercase hexadecimal digest；只设置一个、uppercase、非法值或多个 owner 争议都阻断迁移。
4. 只运行默认 `sql-migration-job.yaml`：私有 wrapper 以 `umask 077`/`mktemp` 创建并收紧为 `0400`，两个 `SESSION_CONTEXT` 均为 `@read_only=1`，正式 schema 通过 `:r` 包含，exactly one `sqlcmd -i "${MIGRATION_WRAPPER}"` 保持同一 session。禁止拆成多个 sqlcmd、在命令行或日志回显 digest、启用 `set -x`。
5. migration 完成后，以只读审计查询验证每个 Job snapshot 的 `Owner`、`Job.Request.ResourceOwner` 与 `Job.Result.ResourceOwner` 一致，Conversation owner 列完整，owner/index/constraint 与 runtime permission 合同匹配。任何 partial commit、null owner、owner mismatch 或 schema drift 都保持 admission freeze。
6. 如果启用 legacy JSON import，仅在 SQL Job 表为空时同时配置 `AgentJobs:LegacyJsonImportOwner:TenantIdSha256` 与 `AgentJobs:LegacyJsonImportOwner:PrincipalIdSha256`。导入失败或 owner 缺失时保留源 JSON 并停止；不得移动、删除源文件或自动绑定 `LocalDevelopment`。
7. 以两个不同 owner 和一个删减 scope 的 credential canary 验证 `401/403/404` 边界、current/next owner 连续性、principal quota 共享、幂等 namespace 隔离和 Conversation 隔离，再逐步恢复 Worker 与流量。

### 12.32.2 失败与未知结果处置

migration Job 失败时保留 Job、所有 container 日志、SQL 错误号、数据库状态、Secret version、wrapper/schema digest 和开始结束 UTC。先判断 DDL/backfill 是否部分提交；不要循环重跑未知状态，也不要手工 UPDATE owner 列或临时放宽 NOT NULL/constraint。必要时从备份恢复到隔离数据库，使用相同 owner mapping 重演并由 DBA/代码所有者共同签收。

若线上出现跨 owner 可见、同 owner 轮换后资源消失、scope 不足未返回 `403`、snapshot/request/result owner 不一致或同 owner Key 出现独立 quota，立即冻结 submission、阻断相关 credential、保全 correlation/credential ID（非原始 Key）、SQL rows/events 和 Ingress 证据，并把事件按 authorization boundary breach 处理。不得通过把所有 credential 改为同一 owner、返回 `403` 泄露对象存在性、清空幂等 ledger 或复制 Job 来恢复。

### 12.32.3 现场接受边界

必须在目标 SQL Server/Azure SQL、真实 Kubernetes Secret rollout、至少两个 API replica、Ingress 和故障注入下完成 migration、隔离、轮换、吊销、rate-limit 与 idempotency 矩阵。本地 Unit/Integration、静态 manifest validator、skipped live SQL 和 Host backend 证据不能进入 production-signoff passed 集合。成熟度保持 `repository/local contract passed; live production acceptance pending`。

## 12.33 Event Archive Restore artifact/publication custody 事故处置（2026-08-28，星期五）

### 12.33.1 正常发布顺序

1. 只从受保护 default-branch push 的 `production-ci.yml` 获取 staging artifact；记录 commit SHA、workflow SHA、run ID/attempt、immutable artifact ID/digest、environment 和开始 UTC。禁止从开发机 `bin/`、generic evidence、手工 zip 或同名浮动 artifact 替代。
2. 下载到全新 publication root。root 及其 parent 必须是本机 physical non-reparse directory；不得位于 Kubernetes projected Secret/ConfigMap 的 `..data` symlink tree、同步盘、可写网络共享、已有 junction 或其他会在校验窗口切换 target 的路径。
3. `prepare` 重新执行 artifact validator；确认 report/predicate/manifest 目标不存在。任何 stale file、dangling link、hard link、symlink/reparse、特殊文件、超界 payload、strict JSON 或 identity drift 都停止，不自动修复。
4. attestation job 使用固定 `actions/attest` commit 和 custom predicate/subject checksum manifest 生成 bundle；随后 `finalize` 与 `verify` 结构校验，再用固定 GitHub CLI image 执行 exact signer workflow/digest/source/predicate 验证。全部成功后才能上传 final publication。
5. 消费者从 final publication 重新计算 subject digests、验证 predicate/bundle/workflow identity，并绑定最终部署 image/artifact digest。不要把 `signatureVerifiedByPublicationScript=false` 误判为失败或成功；该字段明确表示 cryptographic verification 由独立 CLI/消费者承担。

### 12.33.2 Custody failure 分类与立即动作

- `changed identity while being opened/read`、`changed after artifact tree enumeration`、`tree changed`：立即停止同一目录重试，隔离 runner/workspace，保留完整目录、filesystem/mount 信息、EDR/同步软件事件和 UTC；按 TOCTOU/并发写入或文件系统不稳定调查。
- `symlink`、`reparse point/junction`、`hard-linked`、`non-physical directory`：视为 custody boundary violation。不要解析 target、复制后继续或临时允许链接；从受信 artifact ID 重新下载到全新物理目录。
- `already exists`/`stale evidence`：不得覆盖或删除。将整个失败 candidate 以 attempt-bound 名称封存，记录原文件 hash/identity；新 run 使用新目录。
- `non-standard JSON constant`、duplicate member、wrong JSON type、non-string attestation ID：按 producer/schema drift 或恶意输入处理。禁止用 `int(...)`、`str(...)`、宽松 parser 或手工编辑让其通过。
- manifest/predicate/bundle/metadata subject drift：保全全部 bytes、拒绝上传 final publication，并检查 staging artifact ID/digest、workflow ref/SHA、attestation output 和下载步骤是否来自同一 run attempt。

### 12.33.3 恢复、回滚与证据

恢复只能创建新 publication attempt，不能就地修补失败目录。最低证据包括：错误分类、命令版本与固定 commit、runner OS/filesystem/mount type、artifact ID/digest、publication tree inventory、每个保留文件 SHA-256、开始结束 UTC、相关 workflow logs、独立 `gh attestation verify` 输出和最终消费验证。未知状态下禁止删除 staging artifact；确认 final publication 已上传且验证成功，或人工决定作废并完成证据复制后，才按 cleanup policy 处理 transient staging artifact。

本地 Python/C# mutation、静态 workflow 和 Host 文件系统只能证明 repository contract。生产签收仍需受保护 GitHub environment、真实 Sigstore/GitHub attestation service、最终 artifact consumer、Docker digest 和目标 Kubernetes/SQL 运行时证据。当前主机没有 Docker CLI、原生 Bash或 SQL master connection；成熟度保持 `repository/local contract passed; live production acceptance pending`。

### 12.33.4 第 166 轮本地验收记录

2026-08-28 的最终 repository/local 快照：artifact mutation `23 tests / 1 skipped`，publication mutation `24 tests / 2 skipped`，workflow contract `17/0/0`；完整 Unit `2175/4/0`，Integration `1481/482/0`，Python `1356/32/0`，browser SSE `20/0`，Release build `0 warnings / 0 errors`，NuGet vulnerability findings `0`。8 个 production validators、6-workflow actionlint/zizmor、6-file ShellCheck static gate 和 Kubernetes Windows static attempt `298d8c2f1cdb435dbec215ba322448e9` 通过。

值班人员不得把 `4` 个 Unit skip、`482` 个 Integration skip、`32` 个 Python skip、synthetic filesystem mutation、Windows static Kubernetes、未执行的原生 `bash -n` 或本地 attestation structure check 计入 live signoff。没有 protected-environment reviewer/no-bypass、OIDC/Sigstore issuance、最终消费者 digest verification、Docker effective OCI runtime、目标 SQL 权限/HA、真实 Kubernetes admission/NetworkPolicy、多副本 fencing、backup/restore 和 soak/fault-injection 证据时，状态保持 `repository/local contract passed; live production acceptance pending`。

## 12.34 Agent approve/reject idempotency 冲突与 metadata 事故处置（2026-08-28，星期五）

### 12.34.1 正常调用与安全重试

Production approve/reject 必须携带稳定 `Idempotency-Key`。一次逻辑决定从首次发送到所有网络重试都使用同一 key、同一 Job、同一 action 和同一 effective integration mode。收到 `Idempotency-Replayed: true` 表示 durable authority 返回已有权威 snapshot，不代表重新执行一次集成/清理；值班指标和审计不得把它计为第二次业务决定。

未知响应时先按原 key 原请求重放；不得改 key、切换 approve/reject、修改 integration mode 或直接调用 legacy store 方法。`404` 按 owner-scoped 不可见处理，不能通过其他 principal 探测同 Job。key 原文和两个 digest 都不得复制到工单、聊天、日志或 dashboard。

### 12.34.2 结果分类与立即动作

- `400` invalid/missing key：检查 production 配置是否仍为 `RequireIdempotencyKeyForMutations=true`，修复客户端 key 生成；禁止临时关闭启动 Gate。
- `409` idempotency conflict：同 key 已关联不同 fingerprint。立即停止自动重试，冻结相关客户端版本，核对 JobId、action、integration mode、tenant/principal、首次请求 UTC 和 response；只能创建新的、明确的新业务操作时才使用新 key，不能用新 key覆盖同一未知决定。
- `409` decision conflict：Job 已有其他 durable 决定、已取消、离开待审状态或存在有效决策 lease。读取权威 Job/events 和 lease 状态，等待/恢复既有决定；禁止手工把状态改回 `AwaitingApproval`。
- `503` idempotency authority unavailable：停止审批流量，检查 SQL connectivity、schema/readiness、filtered unique index、procedure permission 和 store capability。不得降级为内存 dedupe、File store 或无 key legacy mutation。
- `200/202` + replay header 缺失/非法：视为 API/proxy contract drift；停止自动判定，保存原始 headers/body 和 edge trace，在确认代理未剥离且版本一致前不继续发布。

### 12.34.3 Metadata tamper 与 legacy bypass 告警

出现 SQL `51048`、decision metadata mismatch、legacy boundary ArgumentException、unique index/procedure schema drift 或“状态为 `AwaitingApproval` 但 metadata 非空”时：

1. 冻结新的 create/retry/approve/reject；保持只读 GET/events 和取证通道。
2. 保留数据库备份/快照、相关行的 owner digest、JobId、status、lease、两个 metadata digest、rowversion/更新时间、procedure/index/constraint definition hash 和应用版本；禁止记录 key 明文或 payload secret。
3. 不得清空/替换 metadata、禁用 constraint/index、删除 `AND ... IS NULL` predicate、从 legacy `TrySubmitDecisionAsync`/`TryBeginDecisionAsync` 继续执行，或直接改状态“解卡”。
4. 核对首次 decision event、request fingerprint 的 action/mode、Worker lease/fencing、API correlation、SQL deadlock/timeout 和部署切换时间。无法证明唯一权威决定时按 unknown side effect 处理，禁止自动重放外部 Git 集成或 Worktree 清理。
5. 恢复只能通过 reviewed migration/repair procedure，在隔离副本和备份上先复现；修复后必须重跑 exact replay/conflict、跨 principal、相反决定并发和异常 `AwaitingApproval` legacy-bypass 矩阵。

### 12.34.4 Live SQL 取证与当前边界

Live acceptance 必须在目标 SQL Server 2022 与 Azure SQL Database 上配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，保存 edition/version/collation、runtime identity、schema/procedure/index hashes、并发矩阵、HA/failover、backup/restore、清理结果和 UTC。skipped、fake store、source-contract、pre-connection failure 和本地 build 只能证明 repository contract。

第 167 轮本地定向结果为 `6 passed / 0 failed / 0 skipped`，扩展 decision/idempotency 为 `9 passed / 6 skipped / 0 failed`；`6` 个 skipped 明确因为 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION is not configured`。在真实 SQL、多副本、HA、Docker/Kubernetes 和长期 soak 证据完成前，状态保持 `repository/local contract passed; live production acceptance pending`。

### 12.34.5 第 167 轮值班证据基线

值班核对的 authoritative repository/local 基线为：format passed；Release build `0 warnings / 0 errors`；Unit `2179/4/0`；Integration `1504/503/0`；Python `1356 ran / 32 skipped / 0 failed`；browser SSE `20/0`；JavaScript syntax `2 files`；NuGet `23 projects / 0 findings`；production validators `8/8`。actionlint `1.7.12` 验证 `6` 个 workflow，zizmor `1.29.0` 通过并有 `44` 个 reviewed ignore，ShellCheck `0.11.0` 验证 `5` 个 Bash 和 `1` 个 POSIX sh；native `bash -n` 未运行。

Kubernetes 静态证据只认 attempt `round167-20260828-ea50d78d4d5947e4858be6bb923e446c`：`state=passed`、Kubernetes `1.36.0`、`7` 个 declared payload、artifact 目录实际 `8` 个文件并完成 hash verification。不得从该记录推断 API server、admission、CNI/NetworkPolicy、CSI、secret provider、RWX、多副本或运行时故障切换已通过。Round 160–166 七轮 inventory 已按 SHA-256 复验未变化；封存前 repository text hygiene 为 `875 files passed`。

若调查证据链，必须同时保留两个纠错 attempt：browser 首次引用不存在的 `wwwroot/sse-reconnect.js`，以及 targeted filter 过宽产生 `7 passed / 9 skipped`。权威日志分别是 `15-browser-javascript-contracts.log` 和 `17-decision-idempotency-targeted.log`（`9 passed / 6 skipped / 0 failed`）。禁止删除失败尝试、重命名覆盖、只摘取成功摘要或把编排错误报成代码故障。

交接和 incident report 必须显式列出 `4` 个 Unit skip、`503` 个 Integration skip、`32` 个 Python skip、targeted `6` 个 SQL skip，以及 Docker/Bash/live SQL/目标 Kubernetes/受保护发布链/HA/soak 缺口。只有绑定 exact release digest 的 live evidence 才能改变成熟度；当前仍是 `repository/local contract passed; live production acceptance pending`。

## 12.35 SQL decision response protocol drift 处置（Round 168）

出现 `agent.SubmitAgentJobDecision returned an invalid response`、`InvalidDataException`、readiness procedure fragment mismatch、approve/reject `503` 或 decision event 与 Job 状态不一致时，按持久化协议漂移处理，而不是一般客户端解析错误。

1. 立即停止新的 approve/reject 和自动重试，保持只读 GET/events 与取证通道；禁止改用 File/in-memory dedupe、legacy `TrySubmitDecisionAsync`/`TryBeginDecisionAsync`、手工 SQL UPDATE 或忽略异常继续 commit。
2. 保存 SQL edition/version/compatibility/collation、runtime identity、application/source/image digest、migration set、procedure definition hash/文本可见性、schema-validator output、UTC、correlation、Job owner digest/JobId/status/lease/rowversion 和 decision events。禁止记录原始 idempotency key、principal credential、完整 payload secret 或可逆 digest material。
3. 按 shape 分类：无/多 result set，无/多行，无/多列，alias/casing 漂移，CLR type 漂移，NULL，未知 disposition。核对最近 migration、manual hotfix、encrypted module、blue/green/rolling version skew 与数据库路由。
4. 在隔离副本复现并证明 parser 在 event insert 和 commit 之前失败，且外层事务 rollback。若存在 timeout/failover 导致的 outcome ambiguity，按 unknown side effect 处理，只读取权威 Job/events，不自动提交新 key 或相反决定。
5. 恢复必须通过 reviewed forward migration 或 rollback，使四个出口重新返回具名 SQL `int Disposition`，并先通过 startup validator。恢复流量前重跑 malformed response matrix、exact replay/conflict、跨 principal、多连接并发、HA/failover 与 backup/restore。

当前主机未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，因此 DataTableReader/source-contract/schema fragment 测试只能证明 repository contract。没有绑定 exact release digest 的目标 SQL、Docker/Kubernetes、多 replica 和长时间故障注入证据时，不得改变 `repository/local contract passed; live production acceptance pending` 状态。

### 12.35.1 第 168 轮值班证据基线

当前 authoritative repository/local baseline：decision response `21/0/0`；schema validator `37/49/0`；Release build `0 warnings / 0 errors`；Unit `2179/4/0`；Integration `1522/503/0`；Python `1356 ran / 32 skipped / 0 failed`；browser SSE `20/0`；NuGet `23 projects / 0 findings`；production validators `8/8`。Actionlint `1.7.12`、zizmor `1.29.0`（`44` reviewed ignore）与 ShellCheck `0.11.0` 通过；native Bash 未运行。

Kubernetes 静态证据仅认 attempt `round168-20260829-7fce2f7c5cbc477eb9acc304bc5f9ce6`，`7` 个 declared payload 加 `gate-status.json` 共 `8` 个文件。Round 160–167 八轮 sealed inventory 已复验，repository text hygiene 为 `876 files passed`。调查时必须保留错误 solution、C# string escaping、newline literal 和历史 inventory schema verifier 的纠错日志；后两项在 artifact 建立前发生，因此明确标记为 transcript-derived、不是 raw compiler log。当前仍是 `repository/local contract passed; live production acceptance pending`。

## 12.36 SQL mutation response drift 与 cancellation unknown-outcome 处置（Round 169）

当日志出现 `returned an invalid response`、`InvalidDataException`、startup procedure fragment mismatch、cancellation/approval `503`，或客户端结果与 Job/events/ledger 不一致时，按 durable mutation protocol 事故处理，不要降级为普通反序列化告警。

### 12.36.1 立即动作

1. 停止新的 cancellation、approval suspension 和自动 mutation retry，保留只读 GET/events、SQL 只读取证与现有 Worker drain；不要删除 ledger/event receipt。
2. 禁止关闭 `AgentApi:RequireIdempotencyKeyForMutations`、切换 File provider、启用 Host production backend、改用 `ExecuteScalar`/`Convert.*`、忽略 extra result set、手工 UPDATE Job/approval/cancellation 表或重放相反 mutation。
3. 保存 UTC、release/image/source digest、database endpoint/edition/version/compatibility/collation、runtime identity、migration set、procedure definition hash、startup validator output、correlation、JobId/owner digest、rowversion/status/lease/fencing token、idempotency ledger摘要和 event receipt。不得记录原始 key、credential、Prompt、完整 payload 或可逆 secret material。

### 12.36.2 协议分类

- acknowledgement：空/多 result set、空/多行、列数/列名/CLR type 漂移、NULL。
- approval suspension：上述 shape/type 漂移，以及空 `ApprovalId`/`OperationId`、非法 `RequestedAt/ExpiresAt` 时间线或返回身份与请求不匹配。
- cancellation：上述 shape/type 漂移，以及未知 disposition/status、`Accepted` 与 disposition 冲突、Accepted 缺失/空 RequestId、NotFound 携带 metadata。
- atomicity：确认 command 绑定客户端外层 transaction，parser 完成发生在 `CommitAsync` 前，异常路径执行 rollback；同时检查 procedure 是否新增调试 SELECT、触发器/代理对象、动态 SQL 或版本错配。

### 12.36.3 Unknown outcome 与恢复

如果连接在 procedure 执行、响应读取或 outer commit acknowledgement 附近中断，必须把结果视为 unknown side effect。使用相同 principal scope 与相同 idempotency key 查询 authoritative Job、events、cancellation ledger 和 approval receipt；只有 exact replay/已持久化证据能收敛结果。不要换新 key，也不要根据 HTTP timeout 推断数据库未提交。

恢复只能通过 reviewed forward migration 或成对回滚应用+procedure，恢复 exact aliases/types/semantics 后先通过 startup validator，再执行 malformed response rollback、四 disposition、approval replay、ack true/false、双连接并发、SQL restart/failover、network partition、backup/restore 和多 replica matrix。恢复流量必须绑定 exact release digest 并保存不可变证据。

### 12.36.4 当前验收边界

Round 169 本地定向合同覆盖严格 response parser、parser-before-commit、rollback source contract 和 startup fragments；但当前主机未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，也没有 Docker、原生 Bash或目标 Kubernetes。所有 skipped/live-unavailable 项不得计入生产验收。成熟度保持 `repository/local contract passed; live production acceptance pending`。

## 12.37 SQL lease response drift、stale fence 与 unknown-outcome 处置（Round 170）

日志出现 `agent job lease claim/renewal/leased save returned an invalid response`、`InvalidDataException`、unexpected result set、fencing successor/lifetime mismatch，或客户端 lease 结论与 SQL Job/event 状态不一致时，按 durable lease authority 事故处理，不要降级为普通反序列化告警。

### 12.37.1 立即动作

1. freeze 新 submission/decision admission，并让现有 Worker 进入 reviewed drain；保留只读 Job/events/lease/ledger 查询。不要手工清 lease、改 expiry、改 fencing token、删 event 或复用 stale owner。
2. 禁止切换 File provider、启用 Host production backend、关闭 mutation idempotency、恢复 scalar/coercion reader、放宽 extra row/result-set 检查，或换新 Job/idempotency key 盲重试。
3. 保存 UTC、source/image digest、database endpoint/edition/version/compatibility/collation、runtime identity、deployment/migration set、相关 SQL text hash、JobId/owner digest、status、lease owner、previous/current fence、issued/renewed/expiry、cancellation、parent/decision hashes、correlation 和异常阶段。不得记录连接字符串、credential、原始 idempotency key、Prompt、完整 payload 或可逆 secret。

### 12.37.2 分类

- **claim protocol drift**：14 列 shape/type/null/cardinality/result-set 任一漂移；owner/hash/lineage/status 非法；fence 不是 previous 的精确正后继；SQL lifetime 与请求不一致；claim materialization 在 commit 前失败。
- **renewal protocol drift**：7 列漂移；Job/owner/token 不匹配；非 execution status；expiry 时间线或 exact duration 不一致。
- **save protocol drift**：6 列漂移；snapshot Job/status/token 不一致；release 后 owner 仍存在或 retain 时 owner 改变；durable cancellation 被清除；`Saved=false`。
- **stale lease**：无 receipt row 属于预期的 claim unavailable/lost lease，不应当被当成成功；stale Worker 必须停止副作用并走既有 fenced recovery。
- **unknown outcome**：连接/进程在 SQL execution、response read 或 `CommitAsync` acknowledgement 附近中断，无法根据异常确定物理提交结果。

### 12.37.3 对账与恢复

unknown outcome 必须先用只读 authority 查询 Job status、lease owner/fence/expiry、cancellation、最近 events、decision idempotency 和 operation receipts。只有 exact durable evidence 才能决定继续、reclaim 或人工恢复；禁止直接重放外部副作用。若 claim 已提交但客户端未收到 acknowledgement，后续只有 expiry/takeover 产生的新 fencing token 能取得 authority；旧 Worker 必须被隔离。

恢复只能通过 reviewed forward migration 或成对回滚应用+SQL 版本。恢复 aliases/types/semantics 后，先运行 malformed receipt rollback matrix，再运行正常 claim/renew/save、双 Worker takeover、stale fence、timeout/abort、SQL restart/failover、网络分区、backup/restore 和目标 Kubernetes kill/rollout。所有证据必须绑定 exact immutable release digest。

### 12.37.4 当前边界

本地 DataTableReader/source-contract 覆盖严格协议与 parser-before-commit ordering；严格 lease class 为 `94 passed / 0 skipped / 0 failed`。但当前主机未配置 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`，也没有 Docker、原生 Bash或目标 Kubernetes。SQL-dependent skip、静态 manifest 和本地 rollback source contract 不得登记为 production passed。状态保持 `repository/local contract passed; live production acceptance pending`。

### 12.37.5 Round 170 证据与值班判定

最终 repository/local evidence：strict lease `94/0/0`；组合 store `171/79/0`；manager/approval/decision `210/32/0`；Unit `2179/4/0`；Integration `1666/504/0`；Python `1356/32/0`；browser `20/0`；NuGet `0` findings；production validators `8/8`；workflow/shell、Windows Kubernetes static、Round 160–169 inventory、`878` files text hygiene、format 和 Release build 均通过。Kubernetes static attempt 为 `round170-20260829-ea04b30763e543d0899435f8ee43ed70`。

值班时必须区分最终成功与纠错 attempt：错误 `Tee-Object` 参数导致的“未执行”，以及 CRLF 文档导致的 Python `382 failures / 1 error` 和两个 validator failures 都是可审计失败证据；只有 LF-only 修复后的完整复跑可作为本地 Gate。它仍不授权把 SQL-dependent skip 或静态 Kubernetes 结果标成生产验收；当前状态为 `repository/local contract passed; live production acceptance pending`。

## 12.38 SQL project-lock lease-loss callback stall 处置（Round 172）

### 12.38.1 症状与立即动作

典型症状包括 source mutation 已 fail closed 但 Worker 的 lock monitor、release 或 dedicated SQL session 长时间未结算，或者 connection-loss 事件线程出现异常阻塞。立即冻结同一 source identity 的新 claim/mutation，保留 JobId、tenant/principal、source identity hash、SQL session id、resource、Worker instance/image digest、首次 lease-loss 时间和 callback registration 来源；不得在仍有活动 session owner 时人工强制接管。

### 12.38.2 分类

1. 若 `LeaseLostToken.IsCancellationRequested=false`，优先检查 state transition、connection event 和 provider wiring；这是 lease-loss publication failure。
2. 若公共 token 已取消、consumer callback 阻塞，但 monitor/release/session cleanup 正常，隔离合同有效；单独修复 consumer callback，禁止把外部 I/O、同步等待或锁获取放入 token registration。
3. 若公共 callback 阻塞同时 SQL cleanup 也阻塞，检查运行镜像是否退化为共享 `_leaseLifetime.Token`、公共 synchronous `Cancel()`，或是否绕过 `LeaseLossNotificationController`。
4. 若内部 probe/driver cancellation 本身不结算，按 SQL command timeout、连接状态、线程池饥饿和 driver fault 处理；公共 callback 隔离不能替代真实 SQL/driver 的有界取消。
5. throwing callback 不应使 `DisposeAsync` 失败；若 cleanup error 包含 consumer callback exception，视为回归并停止 rollout。

### 12.38.3 恢复与验收

- 先证明旧 owner session 已关闭或由 SQL Server 明确回收，再允许后继 worker 获取同一 application lock。
- 在隔离 fixture 重放 blocking、late-throw、in-flight probe、重复 connection-loss 和 concurrent dispose 矩阵；确认 connection-loss dispatch 与 cleanup 不等待 callback release。
- 保留 callback 最终释放/异常结算证据，避免测试线程或生产诊断 helper 永久占用线程池。
- 只有真实 SQL Server/Azure SQL、Docker Worker 和目标 Kubernetes 下的 kill、断网、接管与 soak 证据通过，才能关闭 live incident。

Round 172 本地矩阵 `13 passed / 0 skipped / 0 failed` 只证明 repository/local contract。当前结论保持 `repository/local contract passed; live production acceptance pending`。


### Round 172 运维证据门禁
权威复跑结果：targeted SQL project-lock `84 passed / 4 skipped / 0 failed`；Unit `2179 passed / 4 skipped / 0 failed`；Integration `1739 passed / 504 skipped / 0 failed`；Python CI `1358 ran / 32 skipped / 0 failed`；browser JavaScript 为 `2` 个 `node --check` 文件和 `20 passed / 0 failed`。NuGet direct/transitive audit 覆盖 `23` 个 project report、`0` 个 vulnerability finding；`8/8` production validators、actionlint `1.7.12`、zizmor `1.29.0`（`0` finding，`44` reviewed ignores）和 ShellCheck `0.11.0`（`5` 个 Bash、`1` 个 POSIX sh）通过。Windows Kubernetes static attempt `round172-20260829-534e703f08c042a9992eb6593cfa1233` 为 `passed`，复制 `7` 个 declared payload 加 `gate-status.json` 共 `8` 个文件并逐个复核 SHA-256；Round 160–171 共十二轮 sealed inventory 完整性通过。最终 `dotnet format --verify-no-changes` 和 Release build `0 warnings / 0 errors` 通过；repository text hygiene 为 `879 files passed`。

上述结果证明 repository/local contracts，不替代 live SQL、Docker、原生 Bash、目标 Kubernetes、受保护 GitHub environment 和长时间负载/故障注入验收。实现方式固定为“独立实现、语义对标”，成熟度保持 `repository/local contract passed; live production acceptance pending`。

## 12.39 SQL project-lock cleanup timeout 与未确认释放处置（Round 173）

### 12.39.1 告警语义

`ProjectLockCleanupTimeoutException` 的 `Phase` 只允许 `monitor`、`command-gate`、`release`、`session-dispose`。它表示 Worker 已在 `SourceMutationLock__SqlCleanupTimeoutSeconds` 的单一总 custody window 内停止等待、lease 已永久非 Active、公共 loss notification 已发布，并已请求 dedicated session 的 terminal best-effort abort。它**不表示** `sp_releaseapplock` 成功，也不证明 TCP/driver/SQL Server 已回收 session；异常中的 `server-side release is unconfirmed` 必须原样保留到 incident evidence。

### 12.39.2 立即动作与分类

1. 冻结同一 source identity 的新 mutation/重试；保存 resource digest、phase、configured total timeout、Worker instance/image digest、SQL endpoint、已知 session id、首次/最后错误 UTC、Job/Run/attempt/fence 与 correlation。不得记录连接串 Secret 或原始 credential。
2. `monitor`：检查 probe 是否忽略 cancellation、driver command 是否卡死、线程池是否饥饿；不要直接跳过 monitor settlement 后宣称安全。
3. `command-gate`：定位仍持 gate 的 EnsureActive/probe 调用及其调用栈；这通常表示在途 ownership verification 未结算。
4. `release`：显式 release receipt 未确认。查询 SQL authority 的 session/request/application-lock 状态；禁止仅因本地 disposer 已返回就启动并发 writer。
5. `session-dispose`：release 可能已经返回成功，但 dedicated connection teardown 未结算；仍按 session release 未确认处理，直到 SQL authority 证明 session 不再持锁。
6. acquisition/verification 原始异常仍应是外层 authoritative failure。若 cleanup timeout 替换了原始 probe error，视为 regression 并停止 rollout。

### 12.39.3 恢复门槛

- 只有 SQL Server/Azure SQL 权威视图证明旧 dedicated session 已关闭且 application lock 不存在，或经批准终止该 session 并复核 lock 消失，才能恢复同 identity 写入。
- 不得反射调用 `SqlConnection` 内部 abort API、复用持锁连接、手工伪造 release receipt、扩大 cleanup timeout 掩盖永久 hang，或让后继 writer 与未知旧 owner 并行。
- 恢复前重放 monitor/gate/release/dispose 四 phase fault injection、concurrent dispose stable exception、synchronous-blocking invocation 与 late fault observation；随后在目标 SQL、网络分区、failover、Docker Worker、目标 Kubernetes 和长期 soak 中验证 lock takeover。
- 本地 fake-session/contract Gate 只能登记为 `repository/local contract passed; live production acceptance pending`。

### 12.39.4 Round 173 运维证据门禁

权威复跑结果：targeted SQL project-lock、ProductionHost 与 configuration-health 合同 `195 passed / 4 skipped / 0 failed`；lease lifecycle `23/23`，十轮连续压力复跑 `230/230`；Unit `2179 passed / 4 skipped / 0 failed`；Integration `1756 passed / 504 skipped / 0 failed`；Python CI `1360 ran / 32 skipped / 0 failed`；browser JavaScript `20/20`；NuGet direct/transitive `23` 个 project report、`0` finding；`8/8` production validators、actionlint `1.7.12`、zizmor `1.29.0`（`0` finding，`44` reviewed ignores）、ShellCheck `0.11.0` 通过。Kubernetes `1.36.0` Windows static attempt `round173-20260829-0be52a5486e4421b92403bd045dee0b3` passed，`7` 个 declared payload 与 `gate-status.json` 的复制件逐个复核 SHA-256；Round 160–172 十三轮历史 seal 完整性通过；最终 format、Release `0 warnings / 0 errors` 与 repository text hygiene 通过。

首轮并行验证暴露的是 Windows CRLF 写回编排问题，另一次手工静态工具命令把固定 SHA-256 少抄一位；两者均已保留原始纠错日志，恢复仓库 pin/LF 后权威 Gate 通过，不能登记为产品实现缺陷。504 个 Integration skip、32 个 Python skip、4 个 targeted skip、无原生 Bash、无 Docker、无目标 Kubernetes、无 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 均必须继续登记为未验收边界。成熟度只能写为 `repository/local contract passed; live production acceptance pending`。

## 12.40 SQL project-lock 非超时 session-dispose 故障与 terminal abort（Round 176）

### 12.40.1 告警语义

`session-dispose` 不只可能超时，也可能在 custody window 内直接失败。此时 lease 已永久非 Active，原始 dispose 异常仍是 authoritative cleanup result，同时 Worker 会请求 dedicated non-pooled SQL session 的 terminal best-effort abort。若显式 release 已成功，该故障表示“连接终止未确认”，不能改写为“application lock release 失败”；若显式 release 也失败，则 release 与 dispose 两份证据按该顺序保留，服务端锁与 session 终止都未确认。

Terminal abort 是本地 containment 请求，不是 SQL authority receipt。它可在后台失败或延迟，且不得覆盖 graceful cleanup 异常；因此 `DisposeAsync` 返回、`Abort()` 已调用或本地状态为 `Disposed` 都不能单独证明 TCP 连接已断开、SQL session 已回收或后继 writer 可安全接管。

### 12.40.2 立即动作与分类

1. 冻结同一 source identity 的 mutation 和自动重试；保留 release/dispose 异常对象、顺序、Worker/image digest、SQL endpoint、已知 session id、resource digest、首次/最后错误 UTC、Run/attempt/fence 与 correlation。不得记录连接串或 credential。
2. 只有 `release` 失败但 `session-dispose` 成功时，不额外请求 abort：dedicated non-pooled session 的成功终止是 fallback release mechanism。仍需按异常与现场策略确认是否允许重试。
3. `session-dispose` 失败时，无论 release 是否已确认，检查 driver Close/Dispose、线程池、网络与 SQL endpoint；确认 terminal abort 只授权一次，abort 自身故障未替换原始结果。
4. command gate 获取失败且 dispose 失败时，禁止执行显式 release，也禁止释放未取得的 gate；证据顺序必须是 gate failure、dispose failure，随后只做 terminal abort。
5. 并发或重复 disposer 必须观察同一个终态异常对象，release/dispose/abort 各自最多执行一次；发现不同结果、重复 abort 或 evidence 重排时立即停止 rollout。

### 12.40.3 恢复门槛

- release receipt 已确认但 dispose 失败：至少证明旧 session 不再持有目标 application lock，并处置可能残留的连接资源；不得把连接终止故障静默降级为成功。
- release 与 dispose 都失败：只有 SQL Server/Azure SQL 权威视图证明旧 dedicated session 已终止且 application lock 不存在，或经批准 kill session 后复核 lock 消失，才能恢复同 identity 写入。
- 重放 release-failure/dispose-success、release-success/dispose-failure、release+dispose 双失败、gate+dispose 双失败、abort-throw 与 concurrent dispose 矩阵，并验证 timeout 仍保持 `ProjectLockCleanupTimeoutException` 权威分类。
- fake session 只能证明本地授权、异常身份/顺序与 exactly-once 行为。真实 SQL teardown、锁消失、接管、网络分区、failover 和 soak 仍需现场验收。

实现方式固定为“独立实现、语义对标”；当前成熟度保持 `repository/local contract passed; live production acceptance pending`。

## 12.41 SQL project-lock lease 构造失败后的 acquisition cleanup terminal abort（Round 177）

### 12.41.1 告警语义

SQL `sp_getapplock` 已返回并建立 dedicated non-pooled session 后，lease 尚未成功发布前仍可能失败。一个可验证的边界是订阅 `ConnectionLost` 事件时抛错：`SqlServerProjectLockLease` 构造未完成，调用方没有 lease handle，但 provider 已经持有必须终止的 SQL session。此时最初的构造/获取异常是 authoritative acquisition result，不能被后续 cleanup 异常、timeout 或 abort 异常替换。

如果 bounded `session.DisposeAsync()` 在窗口内直接失败，普通 disposal 不能证明远端 SQL session 已终止。provider 会额外请求一次 prompt terminal best-effort `Abort()`；若 disposal 超时，仍观察 abandoned task 并请求 abort。Abort 只是本地 containment 请求，不是 SQL Server 的 lock/session authority receipt。

### 12.41.2 立即动作与分类

1. 同一 source identity 暂停 mutation、自动接管和自动重试；保留原始 lease-construction/acquisition exception 的类型、对象身份、stack、首次 UTC、resource digest、Worker/image digest、attempt/fence 与 SQL endpoint。不得记录连接串或 credential。
2. `session-dispose` 成功时不得重复 abort；该 dedicated non-pooled session 的成功终止是 acquisition-failure cleanup 的完成证据。
3. `session-dispose` 非超时失败或超时时，应只授权一次 abort。Abort 抛错不得改写、聚合或遮蔽原 acquisition failure；发现 top-level exception 变成 cleanup/abort failure 时立即回滚。
4. 此路径没有完整构造的 lease，因此不得额外发送 `sp_releaseapplock`，也不得假设 release protocol 已运行。终止 dedicated session 是本地 containment 机制，最终恢复仍依赖 SQL authority evidence。
5. 如果构造失败发生在事件订阅边界，检查 session adapter、事件实现、driver callback 和 instrumentation；同时核对 dispose/abort 的调用计数，避免重复终止动作掩盖生命周期 bug。

### 12.41.3 恢复门槛

- 本地永久测试必须覆盖：dispose fault 后 abort、abort 自身抛错、dispose success 不 over-abort、dispose timeout 保持原 acquisition exception，且 release count 为零。
- 生产恢复前必须由 SQL Server/Azure SQL 权威视图证明旧 session 已终止且目标 application lock 不存在；必要时经批准 kill session 后再次复核。仅看到 `Abort()` 已调用或 Acquire 返回原异常不足以恢复写入。
- 重放同 identity 后继 acquisition，确认不会与旧 session 并存；再执行网络中断、close fault、restart/failover 与 takeover 测试。
- repository fake 只能证明 exception identity、bounded cleanup、abort authorization 和 no-over-abort。真实 TCP teardown、lock disappearance 与 HA/failover 行为仍属 live acceptance。

实现方式固定为“独立实现、语义对标”；当前成熟度保持 `repository/local contract passed; live production acceptance pending`。

## 12.42 SQL project-lock session 获取失败后的 raw connection terminal abort（Round 178）

### 12.42.1 告警语义

`SqlServerProjectLockSession.AcquireAsync` 在 dedicated non-pooled `SqlConnection` 已创建后，依次执行 open、`sp_getapplock`、lock receipt 校验，最后才发布 session wrapper。上述任一步骤抛错时，raw connection 仍由 acquisition path 托管；如果 `sp_getapplock` 已成功但响应读取、校验或调用方 cancellation 随后失败，该连接还可能持有 session-scoped application lock。

失败路径先在 `SqlCleanupTimeoutSeconds` 内尝试普通 `Dispose`。只有该操作成功才视为本地 graceful cleanup 完成；若 Dispose fault、以 cancellation 结束或超时，则授权一次 prompt terminal Close→Dispose containment。超时的 abandoned dispose task 会继续被观察，terminal containment 自身在后台执行，避免 driver close 阻塞原 acquisition path。任何 cleanup/abort 故障都不得替换最初的 connection-open、command、response-validation 或 caller-cancellation 异常。

### 12.42.2 立即动作与分类

1. 暂停同一 source identity 的 mutation、自动 retry 和 takeover；保存原 acquisition exception 的精确类型、stack、首次 UTC、resource/source digest、release/image digest、Worker/attempt/fence 和 SQL endpoint。禁止记录完整连接串、credential、原始 idempotency key 或 payload secret。
2. 区分失败窗口：connection open、`sp_getapplock` command、receipt read/shape/mode validation、caller cancellation，以及后续 raw Dispose fault/cancel/timeout。不要因调用方没有拿到 session/lease handle 就假设 SQL lock 从未建立。
3. raw Dispose 成功时不得再次 terminal abort；fault、cancel、timeout 时 terminal action 只能授权一次。发现 Close→Dispose 重复调度、cleanup exception 成为 top-level 结果或 acquisition path 超出 cleanup budget 时立即停止 rollout。
4. 此路径尚未发布有效 session wrapper，不得发送 `sp_releaseapplock`，也不得把本地 Close/Dispose 调度记录当成远端 session disappearance receipt。
5. 检查线程池饥饿、driver Close/Dispose 卡死、网络分区、SQL failover、连接状态回调和 endpoint 健康；timeout 后还要确认 abandoned Dispose 的 late fault 已被观察，而不是进入未观察任务异常路径。

### 12.42.3 恢复门槛

- repository 永久测试必须覆盖 raw Dispose fault、cancellation、timeout、abort failure suppression、successful dispose no-over-abort、bounded return 和 exactly-once terminal authorization。
- 生产恢复前必须用 SQL Server/Azure SQL 权威视图确认旧 dedicated session 已终止且目标 application lock 不存在；必要时按审批流程 kill session，并在操作后再次核对 session 与 lock。
- 对相同 source identity 重放后继 acquisition，证明不会与旧 session 并存；再执行 command 成功/receipt 失败、caller cancellation、dispose hang、close fault、网络分区、restart/failover 和 takeover 矩阵。
- repository action-injection tests 只能证明本地控制流、异常权威性、bounded return 和 no-over-abort。真实 TCP teardown、SQL session/lock 消失、驱动并发 Close/Dispose 行为与 HA/failover 仍属于 live acceptance。

实现方式固定为“独立实现、语义对标”；当前成熟度保持 `repository/local contract passed; live production acceptance pending`。


## 12.43 AgentSubmissionAdmission 启动期 pre-provider 配置失败处置（Round 179）

### 12.43.1 告警语义

`AgentSubmissionAdmission` 控制是否允许接收新 Agent 工作。进程在 `builder.Build()` 创建根 DI provider 之前，用与正常 options pipeline 相同的 validator 绑定并校验该配置；随后仍保留 `ValidateOnStart` 作为第二道启动门禁。因此，Provider/Mode、缓存 TTL、refresh jitter、query/refresh timeout、Retry-After、时钟偏差、SQL fail-closed mode、`ConnectionStrings:CodingAgent` 或 Production API 的 SQL Server 要求不合法时，进程必须直接启动失败，且配置错误必须保持为权威异常。

如果日志只出现 `ObjectDisposedException: IServiceProvider`，或者发现 host/provider 已构造后才暴露上述配置错误，应按启动确定性回归处理，而不是把它归类为可忽略的测试 transient。Round 179 已把已知 minimal-host observer 竞争窗口移到 provider 构造之前。

### 12.43.2 立即动作与分类

1. 停止自动重启风暴和继续 rollout；保存首个进程的完整异常链、release/image digest、配置版本、Pod/实例 identity、UTC 时间与角色（API/Worker）。不得记录完整连接串、API key、签名 key 或 secret 内容。
2. 优先定位 `OptionsValidationException` 或 configuration binding failure。逐项核对生产不变量：API 使用 `Provider=SqlServer`、SQL 模式为 `Frozen`、缓存 TTL 不超过 5000 ms、query/refresh deadline 合法且 refresh 不短于 query、连接串键存在且非空。
3. 如果顶层异常是 `ObjectDisposedException`，检查是否为旧二进制、测试/启动包装器是否延迟观察 host、以及 provider 是否在 preflight 之前被提前构造。不得通过放宽断言、忽略 ODE 或重试到偶然成功来恢复。
4. preflight 通过但 `ValidateOnStart` 失败表示两次绑定之间配置发生变化，或后续配置源覆盖了值。冻结 rollout，保存配置提供者顺序和最终解析值，并修复 TOCTOU/投影时序后再启动。
5. 当前 admission 服务使用一个启动快照，不支持把安全合同热更新为已构造对象。配置变更后执行受控进程重启；不要把 `IConfiguration` reload 事件当成 admission gate 已原子切换的证据。

### 12.43.3 恢复门槛

- 使用与目标角色、环境和配置提供者顺序一致的离线/预发布启动验证，确认错误文本指向实际无效键，且进程在 health listener 和后台服务启动前失败。
- 修复配置后，确认 `/health/live` 与 `/health/ready` 按预期转换；Production API 还必须证明 SQL admission control row 可读、失败时保持 fail-closed、Retry-After 合法且未接收新 mutation。
- 对目标 Kubernetes rollout 至少验证缺失 secret、空连接串、非法 enum、refresh deadline 越界、SQL 不可达和配置投影变化矩阵；保留首个失败日志和恢复后的 deployment revision/digest。
- repository 测试只能证明 pre-provider failure ordering、异常权威性和本地 options 合同。真实 secret projection、容器入口、目标编排器重启策略、SQL authority 和多副本 rollout 仍属 live acceptance。

实现方式固定为“独立实现、语义对标”；当前成熟度保持 `repository/local contract passed; live production acceptance pending`。

## 12.44 SourceMutationLock 启动期 pre-provider 配置失败处置（Round 180）

### 12.44.1 告警语义

`SourceMutationLock` 决定跨副本 source mutation 的稳定身份、SQL application-lock deadline、Git worktree custody 和 API source-binding HMAC 门禁。进程在 `builder.Build()` 创建根 DI provider 之前，用与正常 options pipeline 相同的 validator 绑定并校验全部合同；随后仍保留 `ValidateOnStart` 作为第二道启动门禁。因此，identity mode、SQL acquire/cleanup timeout、Git custody timeout、Production identity/custody 要求、签名 header、HMAC key 强度或 Production API signed-binding 要求不合法时，进程必须直接启动失败，且 `OptionsValidationException` 必须保持为权威异常。

如果日志只出现 `ObjectDisposedException: IServiceProvider`，或者发现 host/provider 已完成构造后才暴露上述配置错误，应按启动确定性回归处理，不得把它归类为可忽略的测试 transient。验证失败文本只能描述规则，绝不能回显 `BindingSigningKeys` 的内容。

### 12.44.2 立即动作与分类

1. 停止自动重启风暴和继续 rollout；保存首个进程的完整异常链、release/image digest、配置版本、Pod/实例 identity、UTC 时间与角色。不得记录 HMAC key、API key、连接串密码或 secret 原文。
2. 优先定位 `OptionsValidationException` 或 configuration binding failure。逐项核对：Production 使用 `IdentityMode=Explicit`；SQL acquire 为 `1..300` 秒、cleanup 为 `1..120` 秒；Git custody acquisition 为 `1..300` 秒；Production Worker 设置 `RequireGitWorktreeCustody=true`；Production API 设置 `RequireSignedBindings=true`。
3. API 启用 signed bindings 时，确认 header name 是合法 HTTP header，且至少有一个 key，并且每个去空白、去重后的 key 都达到 32 UTF-8 bytes。不得通过打印 key、临时改短强度、关闭签名或切回 path identity 来恢复服务。
4. 如果顶层异常是 `ObjectDisposedException`，检查是否为旧二进制、启动包装器是否在 host build 后延迟观察异常、以及 provider 是否在 preflight 之前被提前构造。不得通过忽略 ODE、放宽断言或重复启动到偶然成功来恢复。
5. preflight 通过但 `ValidateOnStart` 失败表示两次绑定之间配置发生变化，或后续配置源覆盖了值。冻结 rollout，保存配置提供者顺序和脱敏后的最终解析元数据，并修复 TOCTOU/投影时序后再启动。

### 12.44.3 恢复门槛

- 使用与目标角色、环境和配置提供者顺序一致的离线/预发布启动验证，确认错误文本指向实际无效键，进程在根 provider、health listener 和后台服务启动前失败。
- 修复配置后，分别验证 Production API 与 Worker：API 的 signed source binding 接受合法签名并拒绝篡改/replay；Worker 在 SQL lock 和 Git-native custody 同时成立时才执行 mutation，任一 custody 获取失败都 fail closed。
- 对目标 Kubernetes rollout 至少验证非法 enum、timeout 上下界、缺失/弱 HMAC key、非法 header、关闭 signed bindings、关闭 Git custody、secret projection 延迟和配置覆盖顺序矩阵；保留首个失败日志与恢复后的 deployment revision/digest。
- repository 测试只能证明 pre-provider failure ordering、异常权威性、HMAC key 不泄漏和本地 options 合同。真实 secret projection、目标 SQL session/lock、Git worktree 多进程竞争、多副本 rollout 和故障注入仍属 live acceptance。

实现方式固定为“独立实现、语义对标”；当前成熟度保持 `repository/local contract passed; live production acceptance pending`。
## 12.45 AgentExecution 启动期 pre-provider 配置失败处置（Round 181）

### 12.45.1 告警语义

`AgentExecution` 决定 Worker 在宿主还是 Docker 中执行、生产 Docker mTLS/daemon/image identity、宿主可执行文件映射、daemon probe/log policy，以及每次 sandbox 的 CPU、内存、PID 与只读根文件系统边界。进程现在由同一个 `AgentExecutionOptionsValidator` 承担三处语义一致的校验：`AddCodingAgent` 注册前合同、`builder.Build()` 创建根 DI provider 之前的配置 preflight，以及保留的标准 options pipeline/`ValidateOnStart`。不得在 `Program.cs` 或基础设施注册代码中恢复第二套 AgentExecution-only 规则。

无效配置必须在根 provider、health listener 和后台服务启动前失败。preflight 与 options pipeline 对相同输入必须产生相同 `OptionsName`、`OptionsType` 和有序 failure 集；`AddCodingAgent` 仍保持 fail-before-registration 的 `InvalidOperationException` 外部合同，并采用同一有序 failure 集的第一项。API-only 进程不拥有 Docker executor，因此跳过 Worker Docker ownership/daemon/image 规则，但 Backend grammar、宿主可执行文件映射以及 CPU、内存、PID 的通用边界仍必须校验。

如果日志只出现 `ObjectDisposedException: IServiceProvider`，或者无效 `CpuLimit` 等执行配置要等到 host/provider 完成构造后才暴露，应按启动确定性回归处理，不能归类为测试 transient。失败文本只能描述规则，绝不能回显 `DockerHost`、证书/私钥路径、pin 原文、连接串或其他 secret material。

### 12.45.2 立即动作与分类

1. 停止自动重启风暴和继续 rollout；保存首个进程的完整异常链、release/image digest、配置版本、Pod/实例 identity、角色与 UTC 时间。只记录配置键、值类型和脱敏后的长度/摘要，不记录 endpoint 中的凭据、TLS 私钥内容或 secret 原文。
2. 优先区分 configuration binding failure 与 `OptionsValidationException`。binding failure 表示值无法转换为目标类型；validation failure 表示已绑定值违反生产合同。不得通过 catch-and-continue、运行期 clamp、默认回退或把 Worker 临时切换到 `Host` 来恢复。
3. 通用检查：`Backend` 只能是 `Host`/`Docker`；`HostExecutablePaths` 的键必须是受限逻辑名、值必须是对应文件名的 canonical absolute path；`CpuLimit` 为 `(0,64]`，内存为 `128 MiB..128 GiB`，PID 为 `16..4096`。
4. Worker Docker 检查：client profile 必须完全未显式配置，或一次性提供 canonical Docker executable、`tcp://` endpoint、CA/client certificate/client key 与固定 CLI config directory；`DockerInstanceId` 必须是跨副本稳定的小写 deployment identity；可选 daemon ID 不能包含控制字符；probe timeout 为 `1..60` 秒；image reference、pull policy 和 local log rotation 必须满足 exact grammar/range。
5. Production Worker 额外检查：必须使用 Docker；显式 mTLS profile 和两个 lowercase SHA-256 server pin 均完整；`HostExecutablePaths:git` canonical；`DockerExpectedDaemonId` exact；image 使用 lowercase sha256 digest pin；`ReadOnlyRootFileSystem=true` 且 `PullPolicy=never`。不得删除 pin、改用 tag、扩大资源上限、关闭只读根或借 API-only 角色绕过 Worker 门禁。
6. 如果顶层异常是 `ObjectDisposedException`，检查旧二进制、测试/入口包装器是否在 host build 后延迟观察异常、以及是否有人在 preflight 前构造临时或根 provider。不得通过忽略 ODE、放宽断言或重试到偶然成功来恢复。
7. preflight 通过但 `ValidateOnStart` 失败表示两次绑定之间配置源发生变化，或后续 provider 覆盖了值。冻结 rollout，保存配置 provider 顺序和脱敏后的最终解析元数据，修复投影/TOCTOU 后执行受控重启；不要把 reload 事件当成已构造 executor 原子更新的证据。

### 12.45.3 恢复门槛

- 使用与目标角色、环境和配置 provider 顺序一致的离线/预发布启动验证，确认异常指向实际无效键，并通过启动观察者证明失败发生在根 provider 构造前。对同一输入同时比较 preflight 和 options pipeline 的完整有序 failure 集。
- 修复配置后，在目标 Worker 镜像中验证 canonical `git`/Docker executable 实际存在且不可被 PATH 替换；验证 Secret 投影文件类型/权限、mTLS 握手、leaf/SPKI pin、远端 daemon ID 和 digest-pinned image 均与发布证据 exact 一致。
- 对目标 rollout 至少验证 Backend、宿主路径、client profile 缺项/非 canonical、instance/daemon identity、probe timeout、image/pull/log policy、CPU/内存/PID 上下界、TLS pin、只读根与配置覆盖顺序矩阵；保留首个失败日志、恢复后的 deployment revision/digest 和 readiness 转换证据。
- Round 181 的 repository 证据只证明集中规则、pre-provider failure ordering、异常类型/顺序确定性、endpoint 值不泄漏和本地 options 合同。静态 Kubernetes、mock/skip、无 Docker daemon 的本地测试不能证明真实 mTLS、daemon identity、cgroup/PID enforcement、镜像拉取、remote sandbox、重启策略或多副本 rollout 已验收。
- GitHub 对标只采用语义：.NET options pipeline 按注册顺序聚合 validator failures；SWE-agent 用强类型配置拒绝未知字段；AutoGen Docker executor 在实例构造时拒绝非法 timeout；OpenHands `RemoteWorkspace` 把远端 sandboxed agent server 作为生产部署推荐以增强隔离与安全，并区分开发期动态构建与生产预构建镜像。本项目保持独立实现，不复制上游代码，也不把上游设计本身当成本项目生产验收证据。

实现方式固定为“独立实现、语义对标”；当前成熟度保持 `repository/local contract passed; live production acceptance pending`。

## NuGet restore source trust boundary

The repository owns a root `NuGet.Config` that clears inherited package and audit sources, permits only the canonical HTTPS nuget.org v3 endpoint, and maps every package ID to that source. This prevents developer, runner, or container-host configuration from silently adding a package feed to production restores. Repository credentials and fallback package folders are forbidden.

All solution projects retain `packages.lock.json`, and production CI plus Docker build stages restore with `--locked-mode`. Every Docker build context must copy `NuGet.Config` before its first restore. Run the fail-closed contract locally with:

```powershell
python tools/ci/validate_nuget_restore_boundary.py .
dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode --no-http-cache
```

Adding an intentional private feed requires a reviewed `NuGet.Config` change, an explicit non-overlapping package-source mapping, credential delivery outside the repository, lock-file regeneration, vulnerability audit, and release-pipeline acceptance. Do not rely on user- or machine-level NuGet configuration for production inputs.

### Restore invocation anti-bypass contract

Every GitHub Actions job that executes `dotnet restore` must run `python3 tools/ci/validate_nuget_restore_boundary.py .` in the immediately preceding step. Every `.yml` or `.yaml` workflow and Docker restore must provide exactly one `--configfile` argv token followed by the exact `NuGet.Config` argv token, plus exactly one `--locked-mode` argv token. Quoting those individual tokens is allowed because it preserves argv identity; substring, combined, duplicated, or inline alternatives are not. Explicit restore discovery starts at a statically identifiable `dotnet` executable in shell-command position, accepts bare or full-path executables whose basename is `dotnet`/`dotnet.exe`, accepts quoted or escaped static verbs and backslash continuations, validates every command independently when a physical line contains multiple `dotnet` invocations, and fails closed when the verb is indirect or shell quoting is malformed. Any noncanonical executable position followed by a static restore-capable verb, or by an indirect verb containing `$`, backtick, or `%`, fails closed instead of being silently skipped. This generic boundary covers timing, priority, detachment, timeout, and custom wrappers (for example `time`, `nice`, `nohup`, `timeout`, and repository-local wrapper commands), including backslash-continued commands. The executable identity must also remain statically attributable: a shell-variable, `%NAME%`, backtick substitution, or `$(...)` token followed by a static restore-capable verb fails closed, including a second dynamic invocation hidden after a valid literal restore decoy. An indirect verb after a dynamic executable fails closed when the executable occupies shell-command position or the executable token itself identifies dotnet; this preserves detection for wrapped `$DOTNET` commands without treating unrelated adjacent workflow values as executable/verb pairs. Dynamic dotnet identities on continued wrapper lines remain forbidden, while ordinary continued interpolation arguments, Docker image interpolation, quoted documentation strings, and inert arguments whose following token is not restore-capable remain data. The known shell execution wrappers `command`, `exec`, `env`, and `sudo` retain their dedicated unsupported-wrapper diagnostic. Tokens that merely carry literal `dotnet` as argument data, such as Docker `--entrypoint dotnet` (including a continued image reference containing shell interpolation), are not treated as direct CLI invocations. Unquoted shell operators and comments terminate the active restore command, so flags placed after `&&`, `||`, `;`, `|`, `&`, or `#` cannot act as decoys. The validator rejects command-line sources, ignored source failures, force/force-evaluate, alternate config files, and quoted or combined MSBuild property overrides that can change sources, fallback folders, lock enforcement, audit policy, or warning suppression.

After the explicit restore, every workflow and Docker `dotnet build`, `test`, `publish`, `pack`, `run`, or `format` invocation must pass exactly one `--no-restore` argv token. Substring matching is not sufficient: `--no-restore` embedded inside a larger quoted argument is a decoy, while an exactly quoted `"--no-restore"` remains the same argv token. The validator performs POSIX quote-aware tokenization, fails closed on malformed quoting, and terminates the active command at unquoted `&&`, `||`, `;`, `|`, or `&` even when the operator has no surrounding whitespace; a flag in a later command cannot authorize the first command. Quoted operator and `#` characters remain ordinary argument data, while an unquoted shell comment ends the active command. Restore-enabling switches such as `--force`, `/restore`, restore inside a combined `/t:Build;Restore` target list, or `Restore=true`/`RestoreForce=true`/`RestoreForceEvaluate=true` inside a combined MSBuild property list are forbidden, and `dotnet msbuild` must never request a restore. This prevents later stages from silently performing a second restore outside the repository-owned config, lock, and audit boundary.

`Directory.Build.props` pins `NuGetAudit=true`, `NuGetAuditMode=all`, and `NuGetAuditLevel=low`; NU1900 through NU1905 are build-breaking and must not appear in `NoWarn` or `WarningsNotAsErrors`. The separate direct/transitive vulnerability JSON audit remains mandatory: restore-time audit and the report gate are complementary controls and neither may be removed because the other is green.

If the boundary gate fails, treat it as a supply-chain policy incident. Do not bypass it with `--source`, `--ignore-failed-sources`, `--force-evaluate`, `-p:NuGetAudit=false`, or lock-mode overrides. Review the exact workflow/Docker invocation and repository config change, regenerate lock files only in a controlled update, rerun the direct/transitive audit, and retain the failing evidence.

### Shell command evaluator boundary (Round 190)

The restore boundary also rejects command-evaluation modes that can conceal a second parser and executable identity from repository review. Direct or supported-wrapper invocations of POSIX shells with a `-c` option, PowerShell with `-Command`/`-EncodedCommand` (including the accepted short forms), `cmd.exe /c` or `/k`, and `eval` fail closed in scanned GitHub Actions workflows and Dockerfiles. This applies even when the payload is quoted, encoded, indirect, or backslash-continued: reviewers must see literal `dotnet` plus its restore-capable verb and exact argv in the repository-owned command rather than trust a nested command string. Evaluator names inside quoted documentation remain inert data, and launching a shell without a command-evaluation mode is not classified as a nested payload by this specific gate. Repository scripts invoked without `-c` remain subject to their own review and other repository gates; they must not be used to relocate or hide NuGet restore. A boundary rejection must be resolved by replacing the nested evaluator with the direct, statically verifiable `dotnet` command, never by weakening the validator or encoding the payload differently.

Round 190 repository evidence covers POSIX shell, wrapper, PowerShell command and encoded-command, `cmd.exe`, `eval`, multiline payload, documentation-string, and non-evaluation-mode contracts. The maturity remains `repository/local contract passed; live production acceptance pending` until the real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance matrix is complete.

### Indirect shell evaluator identity boundary (Round 191)

A shell evaluator executable must itself remain statically attributable. A variable-expanded identity such as `$SHELL`, `${SHELL}`, `$env:PWSH`, or `%COMSPEC%`, and a command-substituted or backtick-resolved identity such as `$(command -v bash)` or `` `command -v sh` ``, fails closed when it occupies shell-command position and is followed by a command-evaluation switch. The same rule applies behind the existing `command`, `exec`, `env`, and `sudo` wrapper boundary and across backslash continuations. POSIX `-c` option combinations, PowerShell `-Command`/`-EncodedCommand` short or long forms, and `cmd` `/c` or `/k` are therefore rejected even when a valid literal restore appears earlier as a decoy. Dynamic evaluator resolution cannot prove which parser or payload will execute, so the only supported remediation is a direct repository-visible command with literal executable identity and statically reviewable argv.

The discriminator is deliberately evaluator-specific rather than a blanket ban on interpolation followed by `-c`: quoted documentation arguments remain data, compiler commands such as `$CC -c dotnet_adapter.c` remain valid, and interpolated container image arguments before an unrelated `-c` remain valid when they are not in command position. These positive contracts prevent supply-chain enforcement from turning ordinary arguments into false executable identities. Round 191 preserves all Round 190 literal evaluator protections, the mandatory NuGet direct/transitive vulnerability audit, and the fixed Replay tuple. The maturity remains `repository/local contract passed; live production acceptance pending` until the real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance matrix is complete.

### Opaque indirect evaluator payload boundary (Round 192)

A dynamic executable token whose spelling does not reveal a known shell family is still an evaluator boundary when it occupies shell-command position (including after the supported `command`, `exec`, `env`, or `sudo` wrappers), selects `-c`/`-lc`, PowerShell-style `-Command`, or `cmd`-style `/c`/`/k`, and supplies a payload that contains a command-position literal or indirect `dotnet` executable followed by a restore-capable verb. Examples such as `$RUNNER -c 'dotnet restore CodingAgent.slnx'`, `${EXECUTOR} -Command "dotnet restore CodingAgent.slnx"`, `%LAUNCHER% /c "dotnet restore CodingAgent.slnx"`, and `$(resolve-tool) -c '$DOTNET restore CodingAgent.slnx'` fail closed. The check spans backslash continuations, wrapper environment assignments, and a valid literal restore decoy earlier on the same command line. An opaque `-EncodedCommand` boundary fails closed without decoding because its executable and payload semantics cannot be established from repository-visible argv.

The discriminator remains payload- and command-position-aware: `$CC -c dotnet_adapter.c`, `$TOOL -c documentation-only`, quoted documentation strings, and interpolated container image arguments remain valid. Operators must replace an opaque evaluator with a literal, repository-visible executable and direct statically reviewable `dotnet` argv rather than suppressing the validator. Round 192 preserves every earlier fail-closed contract, the mandatory NuGet direct/transitive vulnerability audit, and the fixed Replay tuple. The maturity remains `repository/local contract passed; live production acceptance pending` until the real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance matrix is complete.

### Noncanonical shell evaluator payload boundary (Round 193)

A literal shell evaluator does not become safe merely because another launcher or tool appears before it in the same shell command segment. A restore-capable payload behind `timeout`, `nohup`, `nice`, `xargs`, `taskset`, `docker run`, or any other noncanonical prefix can still execute a nested `dotnet restore`, `build`, `test`, `publish`, `pack`, `run`, `format`, or `msbuild` command outside the repository-visible argv boundary. The NuGet restore gate therefore inspects literal POSIX shells using any short-option cluster that contains `c`, PowerShell command or encoded-command forms, `cmd /c` or `/k`, and `eval` even when the evaluator is not the first executable token. If the nested payload contains a command-position literal or indirect `dotnet` executable with a restore-capable verb, the command fails closed. Encoded PowerShell payloads fail closed without decoding because their restore behavior cannot be proven from reviewable text.

The noncanonical rule remains payload-aware to avoid turning ordinary data into execution: a prefixed shell without command-evaluation mode, `sh -c 'dotnet documentation-only'`, `sh -c 'echo dotnet restore ...'`, and a fully quoted documentation string remain inert for this contract. Operators must replace nested restore-capable evaluator payloads with direct repository-visible `dotnet` argv that preserve locked restore and `NuGet.Config`; adding another wrapper, container launcher, option cluster, encoding, or decoy restore is not remediation. Round 193 preserves every earlier fail-closed contract, the mandatory NuGet direct/transitive vulnerability audit, and the fixed Replay tuple. The maturity remains `repository/local contract passed; live production acceptance pending` until the real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance matrix is complete.

### Noncanonical shell evaluator indirect executable payload boundary (Round 194)

A noncanonical literal evaluator payload can hide a restore-capable invocation behind an indirect executable name that does not contain the word `dotnet`. Payloads such as `timeout 30 sh -c '$CLI restore CodingAgent.slnx'`, `nohup bash -lc '${RUNNER} build CodingAgent.slnx'`, `docker run image cmd /c '%CLI% pack ...'`, `nice pwsh -Command '& $CLI publish ...'`, and `sh -c 'env $CLI restore ...'` must fail closed: the command-position expansion can resolve to `dotnet`, so checking only variable names that spell `dotnet` leaves the locked/audited restore boundary bypassable. The payload scanner now treats any indirect executable in command position, including after supported execution wrappers and across backslash continuations, as a potential `dotnet` identity when its following verb is restore-capable or indirect.

The rule remains verb- and command-position-aware. Compiler payloads such as `sh -c '$CC -c native.c'`, unrelated commands such as `sh -c '$CLI status --short'`, nested argument data such as `sh -c 'echo $CLI restore ...'`, and fully quoted documentation strings remain valid. Operators must use literal repository-visible `dotnet` argv rather than relying on variable, environment, command-substitution, or wrapper-expanded executable identities. Round 194 preserves every earlier fail-closed contract, the mandatory NuGet direct/transitive vulnerability audit, and the fixed Replay tuple. The maturity remains `repository/local contract passed; live production acceptance pending` until the real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance matrix is complete.

### Continued indirect executable command-position boundary (Round 195)

A line continuation does not turn an indirect executable into inert data. A Dockerfile or shell command such as `RUN \
  $CLI restore CodingAgent.slnx`, `RUN env \
  "$CLI" restore ...`, `RUN timeout 30 \
  $CLI build ...`, or `RUN docker run image \
  $CLI pack ...` can resolve the command-position expansion to `dotnet` after the validator has inspected the preceding physical line. The NuGet restore boundary therefore reconstructs the logical command prefix across backslash continuations before classifying an indirect executable. Bare command position, supported execution wrappers, and other launcher prefixes fail closed when the following token is restore-capable or indirect. The same rule applies to `%CLI%`, `$env:CLI`, and an indirect verb continued onto another physical line.

The continuation rule remains command/data-position-aware. Once a concrete literal non-launcher command is visible, established argument positions—including repository uses of `echo`, `printf`, and `validate_subject`—may carry interpolated data followed by verb-shaped text without being treated as an executable. Operators must not split an expanded tool identity across physical lines to hide it from review; use literal repository-visible `dotnet` argv with locked restore and `NuGet.Config`. Round 195 preserves every earlier fail-closed contract, the mandatory NuGet direct/transitive vulnerability audit, and the fixed Replay tuple. The maturity remains `repository/local contract passed; live production acceptance pending` until the real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance matrix is complete.

### Continued container and remote execution launcher boundary (Round 196)

A container or cluster CLI remains an execution launcher when its nested command begins on the next physical line. Forms such as `docker exec app \
  $CLI restore ...`, `podman exec app \
  "$CLI" build ...`, `nerdctl run image \
  $CLI test ...`, `kubectl exec pod -- \
  $CLI pack ...`, `oc exec`, `crictl exec`, and `buildah run` can resolve the nested command-position expansion to `dotnet`. Treating the continued token as ordinary argument data leaves locked restore, `NuGet.Config`, and the audited dependency boundary bypassable inside another container or cluster workload.

The continuation classifier now recognizes execution-bearing subcommands for Docker, Podman, nerdctl, kubectl/OpenShift, CRI tooling, and Buildah before deciding whether a continued indirect token occupies a nested executable position. The rule is subcommand-sensitive: non-execution operations such as `docker inspect`, `podman image inspect`, and `kubectl get` may continue interpolated resource identifiers followed by verb-shaped data without becoming executable identities. Operators must expose restore-capable commands as literal repository-visible `dotnet` argv rather than hiding them behind local, container, or remote execution launchers. Round 196 preserves every earlier fail-closed contract, the mandatory NuGet direct/transitive vulnerability audit, and the fixed Replay tuple. The maturity remains `repository/local contract passed; live production acceptance pending` until the real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance matrix is complete.
### Continued OS process-context launcher boundary (Round 197)

Process-context utilities still execute a following argv command when that command starts on the next physical line. Forms such as `chroot /rootfs \
  $CLI restore ...`, `setpriv --reuid=1000 \
  $CLI build ...`, `unshare --mount \
  $CLI test ...`, `setsid`, `stdbuf`, `ionice`, `prlimit`, and `numactl` can resolve the continued executable expansion to `dotnet`. The NuGet boundary now classifies these utilities as launchers, so an indirect executable followed by a restore-capable or indirect verb fails closed even across a backslash continuation.

The rule remains command-position-aware. Ordinary utilities such as `install`, `cp`, and `printf` may continue interpolated data operands followed by verb-shaped text without being treated as nested executable identities. Operators must keep restore-capable executable identities literal and repository-visible rather than hiding them behind namespace, privilege, scheduling, buffering, resource-limit, or NUMA wrappers. Round 197 preserves every earlier fail-closed contract, the mandatory NuGet direct/transitive vulnerability audit, and the fixed Replay tuple. The maturity remains `repository/local contract passed; live production acceptance pending` until the real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance matrix is complete.
### Continued privilege, init, and namespace launcher boundary (Round 198)

Privilege, init, transient-service, namespace, and scheduling utilities can still execute a child command when its executable begins on the next physical line. `doas`, `runuser`, `systemd-run`, `tini`, `dumb-init`, `chpst`, `gosu`, `su-exec`, `nsenter`, and command-running `chrt` forms therefore occupy an executable boundary just like the process-context launchers covered earlier. A continued `$CLI` or equivalent indirect token followed by a restore-capable or indirect verb now fails closed rather than escaping locked restore, repository `NuGet.Config`, and direct/transitive vulnerability review.

The classifier preserves documented non-execution modes instead of treating every option sequence as a child launch. `doas -C` performs configuration matching, while `chrt -p`/`--pid` (including `--pid=...`) changes or queries an existing task; interpolated operands continued beneath those modes remain data. Operators must keep restore-capable executable identities literal and repository-visible rather than hiding them behind privilege switching, PID-1 shims, transient services, namespace entry, or scheduler wrappers. Round 198 preserves every earlier fail-closed contract, the mandatory NuGet direct/transitive vulnerability audit, and the fixed Replay tuple. The maturity remains `repository/local contract passed; live production acceptance pending` until the real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance matrix is complete.


### Required NuGet package signatures and repository signer rotation (Round 199)

The repository-owned `NuGet.Config` now sets `signatureValidationMode=require` and trusts exactly one repository signer: `nuget.org` at `https://api.nuget.org/v3/index.json`. The trust entry pins three reviewed SHA-256 certificate fingerprints, requires `allowUntrustedRoot=false`, and contains no author signer, owner wildcard, alternate service index, or additional repository signer. Because every production restore already passes the exact repository config with `--configfile NuGet.Config`, a package that cannot satisfy this signature policy fails before build or publish; user- and machine-level trust configuration cannot silently broaden the accepted signer set.

The restore-boundary validator owns the same reviewed certificate set and fails closed if the signature mode is absent, inherited, duplicated, conditional, or changed to `accept`; if trusted signers are absent or additional; or if a repository certificate is added, removed, duplicated, changed from SHA-256, or allowed to chain to an untrusted root. This contract supplements locked dependency graphs, package-source mapping, restore-time audit, and the mandatory direct/transitive vulnerability report. A valid signature establishes signer integrity for the downloaded archive; it does not establish that a package version is non-malicious or non-vulnerable.

The current reviewed repository certificate fingerprints are:

- `0e5f38f57dc1bcc806d8494f4f90fbcedd988b46760709cbeec6f4219aa6157d`
- `5a2901d6ada3d18260b9c6dfe2133c95d74b9eef6ae0e5dc334c8454d1477df4`
- `1f4b311d9acc115c8dc8018b5a49e00fce6da8e2855f9f014ca6f34570bc482d`

A legitimate nuget.org certificate rotation is a controlled supply-chain change, not an availability exception:

1. Copy `NuGet.Config` to a disposable review file and run `dotnet nuget trust sync nuget.org --configfile <review-file>` against that copy. Never sync an unreviewed change directly into the production branch.
2. Compare the old and new repository certificate sets, verify the canonical service index and upstream rotation through NuGet/Microsoft primary sources, and record the reason, reviewer, and effective date.
3. Update `NuGet.Config` and `EXPECTED_REPOSITORY_CERTIFICATES` in `tools/ci/validate_nuget_restore_boundary.py` in the same reviewed change. Add or update mutation tests for every changed trust assumption.
4. Run `python tools/ci/validate_nuget_restore_boundary.py .`, `dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode`, the direct/transitive vulnerability audit, the complete Python CI suite, repository text hygiene, and the normal release gates before merging.
5. Delete the disposable review file. Do not work around an expired or rotated signer by changing `signatureValidationMode` to `accept`, setting `allowUntrustedRoot=true`, adding an author/wildcard signer, or disabling signature verification.

Round 199 preserves every earlier fail-closed restore contract, the mandatory NuGet direct/transitive vulnerability audit, and the fixed Replay tuple (`openai-transport/v8`, `semantic-kernel-json/v10`, `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`). The maturity remains `repository/local contract passed; live production acceptance pending` until the real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance matrix is complete.

## NuGet signature-verification runtime enforcement

Repository-owned `NuGet.Config` requires signed packages and pins the reviewed `nuget.org` repository signer certificates. Linux additionally needs the signature-verification runtime switch to remain enabled. Every GitHub Actions workflow that runs `dotnet restore` therefore declares these values once in its top-level `env` block, before `jobs`:

```yaml
env:
  DOTNET_NUGET_SIGNATURE_VERIFICATION: "true"
  NUGET_CERT_REVOCATION_MODE: online
```

Every Docker build stage that restores packages declares the equivalent values inside that stage and before its first restore:

```dockerfile
ENV DOTNET_NUGET_SIGNATURE_VERIFICATION=true \
    NUGET_CERT_REVOCATION_MODE=online
```

`tools/ci/validate_nuget_restore_boundary.py` treats this as a fail-closed runtime trust boundary. It rejects missing or non-canonical values, `false` or `offline`, duplicate declarations, job/step shadowing, shell-inline overrides, writes through `GITHUB_ENV`, `unset`, Docker `ARG`/`ENV` duplicates, and declarations placed after restore. Do not bypass the gate by moving these settings into runner configuration or image defaults; the reviewed repository must carry the complete policy explicitly.

Online revocation checking is mandatory. A certificate-status endpoint, trust-chain, clock, DNS, proxy, or egress failure that prevents NuGet from establishing valid signature status must fail restore. Do **not** change `NUGET_CERT_REVOCATION_MODE` to `offline`, disable `DOTNET_NUGET_SIGNATURE_VERIFICATION`, add `--ignore-failed-sources`, or relax `signatureValidationMode` as an availability workaround. Preserve the failing logs and package identity, confirm UTC time and the approved outbound path to NuGet certificate-status infrastructure, investigate signer rotation or revocation, update certificate pins only through the documented controlled trust-sync procedure, then rerun the locked restore and direct/transitive vulnerability audit.

Local/repository validation proves only that the declarations and static anti-downgrade contract are present. Native Linux restore, proxy/OCSP/CRL failure injection, signer-rotation response, GitHub-hosted runner execution, and the remaining real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance boundaries are still live evidence. Until those are complete, the maturity statement remains: **repository/local contract passed; live production acceptance pending**.

## NuGet signature/revocation cache-bypass prevention (Round 201)

A Docker or BuildKit cache hit reuses a previously completed layer and does not rerun the `RUN dotnet restore` instruction. Therefore the signature-verification environment controls above are necessary but not sufficient: if a restore layer is reused, a later signer revocation or certificate-status change is not evaluated during that image build. Every repository-owned GitHub Actions container build now disables build cache explicitly. Shell builds must carry exactly one literal `--no-cache` argv token, and every `docker/build-push-action` step must carry exactly one literal `no-cache: true` inside its unique `with` block. Primary release builds and independent reproducibility rebuilds both follow this rule; isolated builders and digest-equality verification remain mandatory and are not substitutes for a fresh restore.

`tools/ci/validate_nuget_restore_boundary.py` inventories all workflow container builds and fails closed on a missing, false, assigned, expression-based, quoted, misplaced, or duplicate cache control. It also rejects unreviewed alternate workflow builder entry points such as Compose builds, Buildx Bake, Buildctl, Podman, Nerdctl, and Buildah so a contributor cannot bypass the statically verified path merely by switching build front ends. Do not weaken this gate to recover build speed. If build duration becomes operationally unacceptable, redesign the dependency-verification boundary with reviewable evidence and mutation tests rather than restoring a cache path that can suppress online revocation evaluation.

For manual incident or release reproduction, use the same no-cache build behavior, retain the locked repository `NuGet.Config`, and preserve the first failing restore logs. A cache purge alone is not acceptance evidence. Native Linux/Docker execution, live OCSP/CRL or signer-revocation failure injection, real GitHub runner behavior, and the remaining GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR matrix still require live validation. Round 201 preserves the mandatory direct/transitive NuGet vulnerability audit, every earlier fail-closed contract, and the fixed Replay tuple (`openai-transport/v8`, `semantic-kernel-json/v10`, `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`). The maturity remains **repository/local contract passed; live production acceptance pending**.

## Fresh NuGet cache isolation and ambient-cache rejection (Round 202)

A cache-disabled container build does not by itself prove that `dotnet restore` ignored packages or HTTP responses already present on the GitHub runner or in a Docker build stage. Every restore-bearing workflow job therefore owns a fresh cache root under the checked-out workspace. Its exact name is `.coding-agent-nuget-${{ github.run_id }}-${{ github.run_attempt }}-<literal-job-id>`; `NUGET_PACKAGES` points to its `packages` child and `NUGET_HTTP_CACHE_PATH` points to its `http-cache` child. The run ID, run attempt, and literal job ID prevent cross-run, rerun, and cross-job reuse.

The `Prepare fresh NuGet restore caches` step must remain immediately before `Validate NuGet restore invocation boundary`, which must remain immediately before the literal restore step. The preflight reconstructs the expected root from `GITHUB_WORKSPACE`, `GITHUB_RUN_ID`, `GITHUB_RUN_ATTEMPT`, and `GITHUB_JOB`; rejects any mismatched path, existing entry, or dangling symlink; and creates the root and both children with mode `0700`. Do not replace this with `mkdir -p`, a shared runner cache, `actions/cache`, a cleanup-and-reuse sequence, or a path supplied through repository/environment configuration. If the root already exists, preserve runner and workflow evidence and investigate contamination or a stale/malicious filesystem entry instead of deleting it and continuing.

Every explicit restore carries exactly one literal `--no-http-cache`. Repository workflows and Dockerfiles may not override package locations with `--packages`, `RestorePackagesPath`, alternate `NUGET_PACKAGES`/`NUGET_HTTP_CACHE_PATH` declarations, shell assignments, `GITHUB_ENV`, Docker build arguments, or BuildKit cache mounts. The three Docker restore stages use `/tmp/coding-agent-nuget/{packages,http-cache}` and prove that `/tmp/coding-agent-nuget` neither exists nor is a symlink before creating private directories and running restore in the same `RUN` instruction. Keeping creation and restore in one layer prevents an earlier image layer from supplying ambient package material.

The required local checks are:

```powershell
python tools/ci/validate_nuget_restore_boundary.py .
python -m unittest tools.ci.tests.test_nuget_restore_boundary

dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode --no-http-cache
dotnet list CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

A successful repository gate proves the static path, ordering, private-directory, and argv contracts. It does not prove behavior on a real GitHub-hosted or self-hosted runner, a real Docker/BuildKit daemon, a live NuGet endpoint, or during signer/revocation failure. Round 202 retains the direct/transitive vulnerability audit, all prior fail-closed controls, and the fixed Replay tuple (`openai-transport/v8`, `semantic-kernel-json/v10`, `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`). The maturity remains **repository/local contract passed; live production acceptance pending**.

## NuGet fresh-cache Docker build-context exclusion contract (Round 203)

The GitHub restore jobs deliberately place private, run/attempt/job-scoped NuGet package and HTTP caches under `github.workspace` so the fresh-cache preflight can bind each cache to an auditable workflow identity. Every repository-owned container build uses the repository root (`.`) as its build context, so `.dockerignore` must keep the exact rule `.coding-agent-nuget-*` as its final active rule. This prevents those potentially large dependency caches from being transferred to Docker or BuildKit as context input.

Fail-closed requirements:

- keep exactly one unindented `.coding-agent-nuget-*` rule as the final active `.dockerignore` rule; comments may follow, but no active pattern or negation may follow;
- do not add `Dockerfile*.dockerignore` files: Dockerfile-specific ignore files take precedence over the root `.dockerignore` and would create a separate policy surface;
- all `docker/build-push-action` invocations must use exactly one literal `context: .` and no `build-contexts:` input;
- all shell `docker build` invocations must end with exactly one literal `.` context and must not use `--build-context`;
- preserve the existing no-cache image-build contract and the fresh NuGet restore-cache isolation contract; this exclusion is an additional supply-chain boundary, not a substitute for either;
- treat a missing/reordered exclusion, a Dockerfile-specific override, an indirect/remote context, or a named-context bypass as a supply-chain incident because dependency archives and cache metadata may have crossed the intended builder boundary.

The local validator and workflow contract tests prove repository configuration only. Native Docker/BuildKit transfer behavior, runner cleanup, and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain live-environment gates. Docker documents that `.dockerignore` removes matching files from the context before it is sent to the builder and that a Dockerfile-specific ignore file takes precedence over the root file: `https://docs.docker.com/build/concepts/context/`. GitHub documents `github.workspace` as the runner working directory and checkout location: `https://docs.github.com/en/actions/learn-github-actions/contexts`.

Maturity remains: **repository/local contract passed; live production acceptance pending**.


## Transient workspace Docker build-context exclusion contract (Round 204)

Local development, validation, research, and self-hosted runner residue is stored under root `.tmp-*` paths. These paths may contain downloaded executables, NuGet archives and HTTP metadata, test evidence, logs, or other data that is not a declared image input. Every supported container build uses repository-root context `.`, so `.dockerignore` must keep exactly one unindented `.tmp-*` rule immediately before the final `.coding-agent-nuget-*` rule. The two rules must be the last two active rules; comments may follow, but no pattern or negation may appear between or after them.

Fail-closed requirements:

- do not rename, indent, broaden, duplicate, negate, or reorder `.tmp-*`; alternate transient patterns create an unreviewed policy surface;
- do not add an active rule between `.tmp-*` and `.coding-agent-nuget-*`, and do not add an active rule after the cache exclusion; broad negations can re-include transient evidence or dependency caches;
- do not add `Dockerfile*.dockerignore`, named build contexts, remote/indirect contexts, or nested Dockerfile paths;
- preserve literal repository-root context `.` and the existing no-cache image-build contract for all eight `docker/build-push-action` and two CLI builds;
- treat a missing/reordered transient exclusion or discovered `.tmp-*` material in a builder-side context as a supply-chain incident. Preserve the workspace and builder evidence, identify whether credentials, package archives, executable tools, or test data crossed the boundary, rotate exposed credentials, invalidate affected artifacts, and rerun from a clean workspace only after containment.

At the Round 204 baseline, 20 root `.tmp-*` entries held 3,517 files totaling 584,533,381 bytes. That measurement is evidence of the local exposure surface, not a production performance claim. The repository gate proves static ignore ordering and build-entry-point constraints only; it cannot prove the bytes actually transferred by a native Docker/BuildKit daemon or the cleanup behavior of a real runner.

Docker documents that `.dockerignore` removes matching files from the context before it is sent to the builder, identifies temporary files and logs as typical exclusions, and gives Dockerfile-specific ignore files precedence over the root file: `https://docs.docker.com/build/concepts/context/`. The official checkout action documents its optional cleanup operation, but production safety does not rely on cleanup succeeding: `https://github.com/actions/checkout`.

Round 204 retains the mandatory direct/transitive NuGet vulnerability audit, all prior fail-closed controls, and the fixed Replay tuple (`openai-transport/v8`, `semantic-kernel-json/v10`, `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`). Maturity remains **repository/local contract passed; live production acceptance pending**.

## Deterministic .NET SDK identity boundary

Production builds must use the single reviewed release SDK identity declared by `global.json`: version `10.0.302`, `rollForward: disable`, and `allowPrerelease: false`. `Dockerfile`, `Dockerfile.sandbox`, and `Dockerfile.csi-probe` must embed that SDK image as literal tag-and-digest-pinned `FROM` instructions; no base-image identity may be exposed through an `ARG` or variable-expanded `FROM`. Every production `actions/setup-dotnet` step must use the reviewed immutable action commit, accept only `global-json-file: global.json`, and run `python3 tools/ci/validate_dotnet_sdk_identity.py .` immediately before installation.

Treat any missing/duplicate/extra `global.json` member, feature/patch roll-forward, prerelease allowance, SDK image tag or digest drift, `dotnet-version`/quality/channel input, resolver environment override, mutable setup action reference, removed validator step, or unexpected setup-dotnet workflow as a supply-chain incident. Do not work around an unavailable exact SDK by relaxing roll-forward. Install the exact SDK from Microsoft release metadata in an isolated tool root, verify the published SHA-512 before extraction, then rerun the SDK identity validator, locked restore, package-signature verification, direct/transitive vulnerability audit, lock-file byte comparison, Replay verification, format, tests, and warning-free Release build.

This repository contract proves reviewed selection inputs and local mutation resistance. It does not prove the hosted runner downloaded the intended bytes, the container registry served the reviewed digest, or live GitHub/OIDC/Sigstore/GHCR execution. Maturity remains **repository/local contract passed; live production acceptance pending**.


## Non-overridable production base-image identity boundary (Round 206)

All eight base-image uses across `Dockerfile`, `Dockerfile.sandbox`, `Dockerfile.csi-probe`, and `Dockerfile.azure-key-vault-release-verifier` are literal `FROM <repository>:<version>@sha256:<digest> AS <stage>` instructions. The SDK, ASP.NET runtime, Docker CLI copy stage, and Python verifier base identities must not be routed through global `ARG` values. Docker explicitly permits an `ARG` declared before the first `FROM` to be consumed by `FROM`, and build arguments are caller-supplied inputs; therefore digest pinning inside an overridable build argument does not establish a repository-owned identity boundary.

`tools/ci/validate_dotnet_sdk_identity.py` owns the complete four-Dockerfile/eight-stage inventory. It rejects image-valued ARG reintroduction, any `$` expansion in a production `FROM`, tag or digest drift, stage-name drift, missing/duplicate/extra base stages, non-canonical digest pins, and GitHub workflow attempts to supply any retired image identity through `--build-arg` or `build-args:`. The Kubernetes CSI and Azure verifier validators independently require their exact literal base lines and reject variable indirection. Provenance build arguments such as source commit, version, creation time, and snapshot/package inputs remain allowed because they do not select a base image.

During a base-image refresh, edit the literal `FROM` line and all exact validator constants in one reviewed change. Resolve the digest from the authoritative registry, inspect the manifest platform set, rebuild twice using independent builders, scan the resulting digest, produce SBOM/provenance, sign and attest the exact digest, and promote only after all existing release gates pass. Never restore an image `ARG` for convenience, pass a replacement base through workflow inputs, or use a tag-only/`latest` source as an outage workaround. Treat any mismatch as a supply-chain boundary failure and retain Dockerfile, workflow, BuildKit, manifest, and registry evidence.

Official references reviewed on 2026-08-31: Dockerfile `ARG`/`FROM` interaction (`https://docs.docker.com/reference/dockerfile/#understand-how-arg-and-from-interact`) and Docker build variables (`https://docs.docker.com/build/building/variables/`). This repository gate proves source and workflow contracts only; live registry resolution, native Docker/BuildKit behavior, hostile `--build-arg` injection, and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain pending. Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. Maturity remains **repository/local contract passed; live production acceptance pending**.

### Round 207：Dockerfile frontend 身份固定（2026-08-31）

四个生产 Dockerfile 的第一行必须精确为 `# syntax=docker/dockerfile:1.7.1@sha256:a57df69d0ea827fb7266491f2813635de6f17269be881f696fbfdf2d83dda33e`。该引用同时固定 Dockerfile frontend 的 patch tag 与 OCI index digest；不得退回可移动的 `1.7` 标签、仅 tag 引用、其他 digest、重复/后置 parser directive，或在 Dockerfile/生产 workflow 中声明或传入 `BUILDKIT_SYNTAX`。Docker 官方说明 external frontend 由 `# syntax` 选择，且预定义 `BUILDKIT_SYNTAX` build argument 可以覆盖该选择，因此生产 validator 必须同时锁定 directive 并拒绝受审 workflow 中的 override。

更新 frontend 时必须重新从 Docker 官方 registry 读取 manifest，核对 `Docker-Content-Digest` 与响应 bytes 的 SHA-256，修改中央、Kubernetes CSI、Azure verifier 和 C# 独立合同，运行 mutation/full Gate、NuGet direct/transitive audit、package signature、lock 与 Replay 验证，再按新 digest 构建、扫描、签名和现场验收。仓库静态合同不能阻止绕过受审 workflow 的任意本地调用者传入 BuildKit 预定义参数；真实 BuildKit/registry/GitHub runner 验收前，结论保持 **repository/local contract passed; live production acceptance pending**。

### Round 208：post-restore Docker build 网络隔离（2026-08-31）

三个 .NET 生产镜像的依赖恢复步骤必须继续使用默认 build 网络，以便执行 locked restore、NuGet repository/author signature、在线吊销检查和 direct/transitive vulnerability audit；restore `RUN` 不得声明 `--network=none`，也不得与 publish 合并。所有 `dotnet publish` 必须在独立指令中以 `RUN --network=none` 开始并保留每个 publish 命令的 `--no-restore`。Azure Key Vault release verifier 的本地 build-argument 格式校验与权限收敛同样必须以 `RUN --network=none` 执行。禁止把这些受审步骤改为 `default`/`host`、重复 network mode，或把隔离参数移动到 restore 步骤。

Docker 官方 Dockerfile reference 说明 `RUN --network` 从 Dockerfile frontend 1.3 起可用；`none` 会移除外部网络访问，仅保留隔离于该进程的 loopback。因此当前固定的 frontend `docker/dockerfile:1.7.1@sha256:a57df69d0ea827fb7266491f2813635de6f17269be881f696fbfdf2d83dda33e` 支持该合同。中央 SDK/image validator、Kubernetes CSI validator、Azure verifier validator、Python mutation tests 与 C# workflow contract 必须独立锁定此边界。

若 Docker/BuildKit 构建在 offline publish 阶段失败，不得临时移除 `--network=none`；应将失败视为未声明依赖、恶意/漂移 MSBuild target/analyzer/task，或构建环境不兼容，并保留完整日志调查。仓库静态和 mutation Gate 不证明原生 BuildKit 实际执行、loopback/egress 行为、镜像启动、registry admission 或真实 GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR 现场链路。Replay tuple 仍为 `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`；阶段结论保持 **repository/local contract passed; live production acceptance pending**。

### Round 209：Docker local-finalization 网络隔离（2026-08-31）

四份生产 Dockerfile 的 reviewed local-only RUN 网络矩阵必须保持：`Dockerfile` 2 条、`Dockerfile.sandbox` 2 条、`Dockerfile.csi-probe` 2 条、`Dockerfile.azure-key-vault-release-verifier` 1 条，共 7 条且全部精确使用一次 `--network=none`。除已有 publish/validator 步骤外，主镜像 operator TLS materializer 权限与目录收敛、sandbox workspace/result 与工具树权限收敛、CSI `/app` 权限收敛也必须离线执行。不得删除隔离、改为 `default`/`host`、重复 network mode，或把 `none` 移到 restore。

locked restore 和 Ubuntu snapshot package installation 是明确的联网边界，必须继续与 local-only RUN 分离；publish 每个子命令继续携带 `--no-restore`。若 finalization 在离线环境失败，不得临时开放网络，应按基础镜像工具漂移、未声明 hook/side effect 或构建环境差异处理并保留日志。发布前运行中央 SDK identity、Kubernetes、NuGet boundary、release、Python、C# workflow、signed locked restore、signature、direct/transitive vulnerability、lock、Replay、format、build 与 actionlint Gate。

本地静态/mutation 结果不能替代真实 Docker/BuildKit 网络执行、镜像启动、registry admission 或 GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR 现场验收。Replay tuple 不变；阶段结论保持 **repository/local contract passed; live production acceptance pending**。

## BuildKit entitlement incident check (2026-08-31)

发布值班人员应把 **explicit BuildKit daemon + Buildx remote driver** 视为供应链安全边界。三个生产 release workflow 共有六个真实构建 daemon；每个都必须由 `tools/ci/remote_buildkit_boundary.py` 启动固定 digest 的 BuildKit 容器，并保持唯一 command `--log-format=text`、privileged、bridge network、`restart=no` 和 running state。对应 setup-buildx 步骤必须固定 `driver: remote`、精确 `docker-container://<container>` endpoint、`use: false`、`install: false`、`cache-binary: false` 与 `cleanup: true`。promotion job 不得启动 daemon 或调用 setup-buildx，只能使用 checksum-pinned Buildx client。

发现旧 `docker-container` driver、`driver-opts`、任何 daemon flags/config 输入、`allow-insecure-entitlement`、`security.insecure`、`network.host`、build request `allow:`/`--allow`、容器 inspect 漂移、capture 缺失、cleanup 未执行或删除后资源仍存在时，必须立即阻断发布并按供应链配置漂移处置。不要退回 Round 210 的“非空 flag 覆盖默认 entitlement”做法；Buildx `v0.36.1` 的 `docker-container` driver 会隐式加入 `network.host`，该做法不能构成关闭 entitlement 的证据。

真实发布验收需保存 start、verify、setup-buildx、`docker buildx inspect --bootstrap`、capture 和 cleanup 证据，确认 driver 为 remote，容器 digest/command/privilege/network/restart/running 全部精确匹配，并执行请求 host network 与 `security.insecure` 的负向样例。只有两类请求都被拒绝、删除后的 builder/容器均不存在，且 exact digest、attestation、签名和 promotion Gate 继续通过，才可关闭该项现场验收。当前主机没有 Docker/Buildx CLI；没有真实 GitHub/BuildKit/GHCR 证据时，结论必须保持 **repository/local contract passed; live production acceptance pending**。

## BuildKit evidence custody 故障处置

值班人员看到 `BuildKit evidence custody requires a Linux runner`、`symbolic link refused`、`identity drifted`、`unsafe link count` 或 `Refusing to replace pre-existing BuildKit evidence` 时，必须把该次发布视为已阻断，不得删除证据后在同一 workspace 内续跑。确认 workflow 对每个 `verify`/`capture` 都传入 `--workspace "${GITHUB_WORKSPACE}"`，并且 evidence 目录保持受审阅的 workspace-relative 路径；helper 应以目录 fd 和 `O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC` 锚定目录，以 `O_CREAT | O_EXCL | O_NOFOLLOW`/`0600` 创建 single-link regular file，并完成 file/directory `fsync`。保留失败 artifact 和 runner 日志，在新的干净 runner 上重跑；不得把本地静态通过解释为现场通过。阶段结论保持 **repository/local contract passed; live production acceptance pending**。


## 49 OpenTelemetry pipeline health、独立信号与 freshness 处置（Round 225，2026-08-31）

生产告警必须实现 `deploy/observability/telemetry-pipeline-health-policy.json` 的四平面合同，不能让 OTLP pipeline 只依赖自己上报的故障指标自证健康：

1. **应用 self-diagnostics**：`coding_agent.opentelemetry.self_diagnostics.events` 与 `coding_agent.opentelemetry.items_dropped` 仅说明本进程观察到了固定白名单 SDK/exporter 事件。两者仍走同一 application OTLP metrics pipeline，缺失不能解释成没有故障。
2. **独立本地日志**：`OpenTelemetry self-diagnostic failure.` 日志必须经 independent log route 收集，只允许 `source/event_id/kind/severity/occurrence_count/suppressed_count`，不得转发 EventSource raw payload、endpoint、header、证书路径、exception、credential、Job 或 tenant。该通道缺失或 shipper 停止同样是 `not-healthy`。
3. **Collector internal telemetry**：必须按目标 Collector distribution/version 映射 receiver accepted/refused、exporter enqueue/send failed、sent、queue size/capacity，并用独立 scrape/export route 监控。任何 refused/enqueue_failed/send_failed 增长在 120 秒内 critical；queue utilization `>= 0.8` 持续 300 秒 warning，`>= 1.0` 持续 120 秒 critical；Collector 自监控静默超过 180 秒为 `not-healthy`。
4. **backend ingest/query freshness**：`coding_agent.opentelemetry.pipeline.heartbeat` 是无 attributes、固定值 `1` 的 ObservableGauge，每次 metrics collection 产生 sample。告警按 backend sample timestamp，而不是常量 value，分别覆盖 `service.name=coding-agent-api|coding-agent-worker`；查询间隔 60 秒，最新 sample age 超过 180 秒或 series 缺失必须 critical/`not-healthy`。同时必须自监控 alert engine 与 notification route，防止“查询或通知系统已坏但面板仍绿”。

### 49.1 发布验收与事故处置

- 环境 adapter 必须提交 Collector distribution/version、application/Collector exact metric-name mapping、resource mapping、heartbeat/Collector/log queries、窗口与 missing-data 语义、独立通知路由、alert-engine health query、owner/review timestamp。
- synthetic fault evidence 至少覆盖 unreachable/slow Collector、429/5xx、application batch queue overflow、Collector queue saturation/restart、backend ingest stall，以及 alert-engine 或 notification-route failure。每次均记录注入时间、预期 signal plane、首次告警时间、通知送达时间、恢复时间与查询快照。
- application error/drop counter 或本地日志出现时停止扩量，先对照 Collector refused/queue/export 与 backend lag。应用 metrics 消失但本地日志存在是预期故障模型，不能反向当作“backend 没看到所以没事”。
- heartbeat 只证明 application metric collection/export/ingest/query freshness，不证明 trace completeness、日志送达、逐条 durable queue、可靠投递、去重或 exactly-once。Collector internal telemetry 也不证明 backend 已 ingest/query。
- final `ForceFlush` 仍是 best effort，不是 production delivery receipt。业务 readiness 继续与 exporter 可达性隔离，但 telemetry/alerting health 必须 fail closed。

官方基线：OpenTelemetry Collector internal telemetry 文档要求使用 Collector 自身指标监控 receiver、exporter 与 queue；当前锁定的 OpenTelemetry .NET `1.17.0` / commit `e432cd549a81dabfc8b1c7c346c03cdf933013f1` 的 batch processor 在有界队列满时丢弃新 telemetry，并通过 SDK EventSource 暴露有限 self-diagnostics。repository mutation tests、C# observable-gauge test 与 CI/release validator 只能证明本地合同；真实 Collector/backend、独立日志、alert engine、notification routing 与 fault injection 尚待现场验收。

Replay tuple 保持冻结：Transport `openai-transport/v8`、Handler `semantic-kernel-json/v10`、SHA-256 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。阶段结论保持 **repository/local contract passed; live production acceptance pending**。

## 50 Collector persistent queue and retry recovery

生产环境必须把 `deploy/observability/collector-reliable-delivery-policy.json` 实现为独立 Collector adapter。首先核对实际 distribution、`v0.159.0` 或经审查的语义差异、image digest、完整 rendered config digest 和组件清单；确认 metrics/traces exporter 都启用 persistent `sending_queue`，其 `storage` 指向已在 `service.extensions` 注册的 `file_storage`。`queue_size`、`num_consumers`、`sizer`、`block_on_overflow`、`wait_for_result`、每次 export timeout、backoff 参数和 finite positive max_elapsed_time 必须是显式值，禁止用 `max_elapsed_time: 0` 宣称无限重试即可防丢。

值班处置必须区分三类丢失边界：队列满或 storage write 失败导致的 enqueue failure 发生在 exporter retry 之前；permanent errors 会立即停止重试；finite retry exhaustion 也会结束该批次。三者都必须由 independent Collector telemetry、日志和 backend reconciliation 告警并计入 lost accounting。不得只看 `queue_size` 回落或 exporter 恢复就声称历史数据完整。

现场演练至少覆盖 backend outage、429 retry delay、5xx、带非空队列的 Collector process kill/Pod restart/PV reattach、blocking 开关两种 queue overflow、disk-full、read-only storage、I/O error、corrupt database、retry exhaustion、permanent export error 和带非空队列的 graceful shutdown。记录 accepted/enqueued/sent/lost/duplicate 数量、恢复时长、容量余量和 backend 查询结果。重启后允许 at-least-once duplicate，必须证明下游能够识别或容忍；不得宣称 exactly-once。

`file_storage` 必须使用专用绝对路径、单 writer、非 ephemeral volume、静态容量上限、`fsync`、静态加密、最小权限和磁盘/inode 告警。若启用 recreate，腐坏数据库备份、告警、损失/重复边界和人工恢复步骤必须得到批准，不能静默创建新库。Auth-extension context 不会随持久队列保存；重启后的 exporter identity/credential 必须从独立受控来源重新取得。任何 independent Collector telemetry silence 都解释为 `not-healthy`。

本节合同与 mutation tests 只验证 repository 声明，不能替代目标 Collector、Kubernetes/PV、backend、OIDC/secret、告警路由和故障注入。阶段结论保持 **repository/local contract passed; live production acceptance pending**。

## 51 OpenTelemetry baggage / resource shadowing 事件处置（Round 227，2026-08-31）

正常应用 wire contract 只有 `traceparent` 与可选 `tracestate`，绝不能由应用注入 `baggage`。启动若因 `OTEL_RESOURCE_ATTRIBUTES`、`OTEL_SERVICE_NAME` 或 `OTEL_PROPAGATORS` 失败，先保存变量**名称**、deployment revision、pod identity 和来源控制器证据；不要把变量值复制到 ticket、日志或聊天。移除 shadow variable 后重新走签名镜像和完整 readiness，而不是禁用 validator。

若真实入站/出站 capture 发现 `baggage`：

1. 立即按潜在敏感数据越界处理，冻结相关 telemetry retention/deletion 操作并通知安全值班；不得把 header 值贴入常规工单。
2. 用非秘密唯一 canary 区分应用、.NET auto-instrumentation、service mesh、sidecar、gateway 和 backend agent 的注入点。应用本身必须继续导出相同 trace id/span parent relationship，但 canary baggage 不得从应用进程提取或注入。
3. 检查 `CORECLR_ENABLE_PROFILING`、平台 auto-instrumentation、mesh telemetry policy 和代理 header mutation；任何额外 instrumentation 必须有独立受审合同，不能依赖 `OTEL_PROPAGATORS` 绕过应用边界。
4. 修复后同时验证：入站 baggage 未进入应用传播上下文；出站只有 `traceparent`/`tracestate`；resource 中没有环境注入字段；Collector/backend 中 canary 查询为零；独立 capture 与查询证据具有目标、时间、版本和 digest 绑定。

该处置不改变现有 span attribute scrubber，也不声称它能清理 Activity event/link、第三方 log body、Collector persistent queue 内已排队 payload 或 backend 已 ingest 数据。那些平面需要各自的二次 redaction、retention/deletion 和 live canary 验收。阶段结论保持 **repository/local contract passed; live production acceptance pending**。


## 52 Runtime instrumentation / startup-hook 注入事件处置（Round 228，2026-08-31）

若 API 或 Worker 因禁止的 runtime instrumentation 环境变量启动失败，按潜在 `Main` 前代码执行事件处理，而不是普通配置错误。日志和工单只记录经排序去重的变量名、release digest、Pod UID、node、deployment revision、ConfigMap UID/resourceVersion 与 admission audit identity；禁止复制变量值、profiler/startup-hook 路径、token 或 credential。

1. 立即停止 rollout 和扩量，隔离受影响 Pod；不要通过禁用 validator、删除错误日志或临时 allowlist 恢复服务。由于 CLR profiler/startup hook 可能在 `Main` 前加载，进程退出不等于风险撤销。根据暴露面隔离节点，并轮换该 Pod 可访问的 service-account、OTLP、SQL、Docker、signer 和对象存储凭据。
2. 导出 server-side 最终 Pod spec 与 managedFields/admission audit，逐项检查 workload `env`、`envFrom`、initContainer、sidecar、ephemeral container、mutating webhook、OpenTelemetry operator、service mesh、平台 agent、DaemonSet 和节点级启动配置。不要只看仓库 manifest。
3. 核对 `coding-agent-config`、`coding-agent-api-config`、`coding-agent-worker-config` 均为 `immutable: true`，其 UID/resourceVersion 与受保护 release evidence 一致，完整 `data` digest 等于发布期 expectation。若对象可变、来源未知或 digest 不符，保持 incident open。
4. 修复禁止原地 patch ConfigMap data。对当前固定名称对象，在受控窗口停止/排空引用 workload，由受保护路径生成并验证 replacement，创建新的对象身份后滚动重建所有 Pod；确认旧 Pod 全部退出，再重新执行 server-side admission、target acceptance、readiness 与 telemetry smoke。
5. 负向复测所有精确禁止变量以及 `OTEL_DOTNET_AUTO_`、`OTEL_DOTNET_EXPERIMENTAL_` 前缀，要求部署策略在 Pod 创建前拒绝；另在隔离环境验证应用 defense-in-depth 拒绝只输出变量名。保存 exact image digest、ConfigMap digest、Pod spec、audit event 和时间线，不得把本地 mutation test 当作现场证据。

只有当注入来源已消除、潜在暴露凭据完成轮换、全部受影响 Pod/节点处置完毕且真实 target evidence 通过后，才可关闭事件。本地 repository/validator/test 结果只能表述为 **repository/local contract passed; live production acceptance pending**。
## 53 Readiness shutdown fence 运行处置（Round 234，2026-08-31）

API 或 Worker 收到 `.NET Host ApplicationStopping` 后，本副本 `/health/ready` 必须立即固定为 503，描述只能是 `Application is stopping and readiness admission is closed.`；不得等待当前 readiness aggregate、SQL、Docker 或 exporter 自行超时。停止信号会请求取消当前 physical aggregate，但不合作 check 在真实 settlement 前仍占用 single-flight slot，此时 `readiness.executions.active=1` 可以持续，而新 aggregate 数量不得增长。late Healthy 绝不能使该副本重新 ready；`/health/live` 可继续 200 直到 HTTP host 退出。

滚动升级或异常停机时保存 Pod UID、image digest、deployment revision、ApplicationStopping 时间、endpoint removal 时间、首个 readiness 503、physical settlement 和进程退出时间。若停止后仍出现 200、第二次 physical aggregate、动态错误正文或新的 `stopping` metric outcome，应停止 rollout并按 readiness fence 失效处理；不要扩大 probe timeout 或删除 cancellation/retained-slot 逻辑。真实验收必须覆盖正在运行的 cooperative 与 non-cooperative check、并发 probe、caller disconnect、Ingress/LB endpoint propagation、多副本滚动替换和 termination grace。

仓库/本地测试只证明代码与静态合同。NuGet direct/transitive vulnerability audit、Replay tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec` 与既有 fail-closed 边界保持不变；成熟度仍为 **repository/local contract passed; live production acceptance pending**。

## Bounded readiness waiter operations (Round 235, 2026-08-31)

Production fixes `AgentReadiness__MaximumConcurrentWaiters=64`. Every `/health/ready` or `/health` caller admitted below the cap shares the existing single physical aggregate; requests above the cap fail closed immediately with HTTP `503` and the fixed description `Readiness request capacity is exhausted.` Do not raise the cap through a role ConfigMap or Deployment environment override; the production validator rejects both.

Monitor `coding_agent.readiness.waiters.active` and the monotonic `coding_agent.readiness.waiters.rejected`. Sustained rejection means probe or local management-plane fan-out exceeds the reviewed per-process budget; investigate kubelet, sidecars, service meshes, synthetic monitors, and direct public health traffic before changing capacity. No metric carries tenant or request identity. A cancelled client releases its waiter permit but does not cancel the shared physical dependency checks. During shutdown, the ApplicationStopping fence remains authoritative and readiness stays unhealthy.

This local contract does not prove behavior under a real kubelet/CNI/service-mesh flood or node memory pressure. **repository/local contract passed; live production acceptance pending**

## 54 Listener connection admission and saturation

Production uses independent endpoint-scoped connection budgets: public `256`, management `8`, operator `32`. Monitor `coding_agent.listener_connections.active{plane}`, cumulative `coding_agent.listener_connections.admission{plane,outcome}`, and cumulative `coding_agent.operator_listener.security_rejection{reason}`. Counter alerts must use backend `increase`/`delta`/`rate` semantics over the declared window; comparing a raw cumulative total to an incident threshold is invalid. The only permitted dimensions are `plane=public|management|operator`, `outcome=accepted|rejected`, and `reason=connection_limit|server_name|client_certificate`.

Alert handling is deliberately asymmetric. management/operator 的任意 capacity rejection 都是 critical；the operator security counter adds separate critical alerts for connection-limit, server-name, and client-certificate rejection stages. Stop rollout, scale-out and listener-dependent automation; retain Pod UID, image digest, deployment revision, exact backend query/result, Collector status, LB/Ingress/CNI state and a reason-specific notification timeline. A rejection class is not confirmed attack, client identity, authentication or authorization evidence, and must never drive automatic blocking or connection authority.

该安全拒绝指标是稀疏 counter：没有发生某一 reason 时可以合法地没有该 series。稀疏 counter 没有 standalone stale-series alert，也不能把 absent series 当作零值、健康或故障；telemetry silence 只由始终导出的 `coding_agent.listener_connections.active{plane}` 在 180 秒后判定为 `not-healthy`。每个 reason alert 仍必须声明 `onMissingTelemetry=not-healthy`，backend adapter 必须把它关联到 active-gauge freshness，而不是伪造 counter 零值或因从未发生事件而持续告警。

Triage in this order:

1. Confirm the alert engine and independent notification route are healthy, then verify API heartbeat, Collector receive/export telemetry, exact instrument mapping, cumulative increase/rate query and fixed reason mapping. If active-gauge telemetry is missing, keep listener state unknown/not-healthy; do not infer `active=0` or fabricate security-rejection samples.
2. Compare all three planes and replicas. For `connection_limit`, correlate operator admission rejection and active utilization. For `server_name`, inspect sanitized ClientHello/SNI routing evidence outside metric labels. For `client_certificate`, inspect trust bundle generation, leaf policy and handshake results without placing subject, issuer, serial, fingerprint or client identity in labels.
3. Inspect Kestrel connection duration, TLS handshake failures, HTTP/2 stream behavior, load-balancer connection reuse, client cancellation and downstream latency. Determine whether admitted connections drain after the initiating fault is removed.
4. Protect management and operator capacity first. Rate-limit or isolate a proven offending upstream at the LB/network boundary only after independent evidence; scale replicas only after confirming downstream SQL/Docker/LLM/OTLP capacity and unchanged listener limits. Never raise a listener budget as the first response, re-enable a shared process-wide cap, or auto-block from a reason counter.
5. Recovery requires two clean critical windows, five clean warning evaluations, fresh active series for all planes, zero new management/operator capacity and operator security rejections, public rejections within baseline, active connections below warning thresholds, and successful real-path readiness/operator checks. Continue for one complete client retry/backoff cycle and retain all three synthetic reason timelines.

这些指标不能证明连接已释放或 listener 健康；they do not prove attack attribution, identity or authorization and never authorize, revoke, block or release a connection. Close only after the real listener, LB/Ingress, client behavior, telemetry and notification routes are verified. Repository validation and synthetic local tests remain **repository/local contract passed; live production acceptance pending**.


## 55 API failure-domain placement and disruption response

触发条件包括 API 副本长期 `Pending`、HPA 低于两个 ready Pod、ready endpoint 未覆盖至少两个 eligible zone/node、rollout 超过 progress deadline、PDB 阻止预期 drain、单 Pod/node/zone 故障后 public 或 operator smoke traffic 出现零 endpoint 窗口。先冻结 rollout，不要把 hard spread 改回 `ScheduleAnyway`：检查 eligible node、taint/toleration、resource request、zone/hostname label、scheduler event、Deployment revision、Pod UID、EndpointSlice condition、PDB `disruptionsAllowed` 与 Ingress/LB backend propagation。

1. 确认 HPA 是唯一副本所有者、`minReplicas=2`、`maxReplicas=8`、Deployment 未声明 `spec.replicas`，并确认至少两个 ready API Pod 覆盖不同 node 与 zone，image digest、route evidence 和 revision 相同。
2. 若替代 Pod 因第二 domain 不可用而 Pending，保留 scheduler event 并恢复合格 zone/node；禁止通过 selector 漂移、删除 `minDomains` 或临时共置绕过。
3. 对 voluntary drain，保存 eviction request、PDB status 与 Pod/EndpointSlice transition；对 involuntary failure，PDB 不是保护证据。
4. 连续探测 public 与 operator surface，关联首个 terminating、endpoint removal、最后成功请求、replacement ready 和 LB backend removal 时间。
5. 只有 rollout、单 Pod、单 node、单 zone 和域不足 Pending 演练全部绑定真实 cluster/node/Pod/image 身份后，才能关闭该部署阻断项。

HPA 的两个副本下限只提供一次副本损失后的单 endpoint 连续性，不证明剩余副本具有业务容量余量，也不证明 metrics pipeline 或 2–8 副本范围已经过真实负载验收。Repository policy、schema/render、mutation 与本地 synthetic 结果不能替代真实 scheduler、CNI、Ingress/LB、SQL 和 load/soak evidence；阶段结论保持 **repository/local contract passed; live production acceptance pending**。

## 56 Namespace resource quota and limit response

Trigger this procedure when admission reports exceeded quota or LimitRange rejection, a rollout/migration/Secret rotation/PVC replacement stalls, `status.used` approaches `status.hard`, or an unexpected ResourceQuota/LimitRange appears. Freeze the affected rollout and preserve namespace UID, cluster UID/version, exact rejected API response, quota `spec.hard/status.hard/status.used`, LimitRange objects, Pod/ReplicaSet/Job/PVC/Secret UIDs, scheduler events, image digests, and the operator timeline. Redact Secret values.

1. Distinguish a legitimate peak (three API Pods during surge, Worker, migration, claim replacement or Secret overlap) from leaked Jobs/ReplicaSets/PVCs/Secrets. Never interpret missing metrics as spare quota.
2. Confirm every rejected Pod still has explicit CPU, memory and ephemeral-storage requests/limits; the `LimitRange` defaults are a safety net, not permission to accept manifest drift.
3. For object leaks, stop the creating controller and use the owner/reference and established cleanup/rollback contracts. For real capacity shortage, recover cluster/node/storage capacity or review a durable quota change. Never delete or temporarily increase ResourceQuota to push work through.
4. Treat any platform-injected ResourceQuota or LimitRange as a conflict requiring explicit reconciliation. Do not rely on admission ordering or silently combine multiple defaults.
5. Verify `services.nodeports=0` and `services.loadbalancers=0` by attempting denied test objects through the real API server; retain the denial without exposing a listener.
6. Recovery requires normal `status.used` headroom, successful API surge/Worker/migration admission, successful two-claim replacement and Secret overlap, no orphaned objects, and repeated real-path readiness/operator checks.

Repository render, strict schema, mutation and capacity arithmetic cannot prove real API-server admission, scheduler, CSI, CNI, SQL, node capacity or controller behavior. **repository/local contract passed; live production acceptance pending**.

## 57 Namespace ResourceQuota saturation, drift, and telemetry

1. Page on `namespace-quota-near-capacity-critical`, full/exceeded, hard-drift, protected-state drift, or telemetry-stale. Treat missing telemetry as `not-healthy`; never reinterpret an absent `kube_resourcequota` hard/used series as zero use or free capacity.
2. Bind the incident to cluster UID/version, namespace UID, ResourceQuota UID, kube-state-metrics image/config digest, and the exact backend query. Confirm duplicate scrape series were reduced before `used`/`hard` joining and inspect every affected `resource` label.
3. For 80%/90%/full/exceeded alerts, compare observed `status.hard/status.used` with the canonical policy and identify the workload/object growth. Correlate actual admission failures with API-server audit/events; ResourceQuota metrics alone are not rejection receipts and do not prove node, scheduler, CSI, network, SQL, or workload capacity.
4. For hard drift, diff all canonical keys and quantities. For protected-state drift, require `count/resourcequotas=1`, `count/limitranges=1`, `services.nodeports=0`, and `services.loadbalancers=0`. Zero-hard keys must not enter ratio expressions.
5. Restore underlying cluster capacity, remove leaked reviewed objects through their owning controller/runbook, or submit an approved policy change. 绝不能自动删除、patch 或抬高 ResourceQuota/LimitRange，也不能通过关闭告警或把 missing telemetry 当作 healthy 来强行推进 rollout、migration、PVC replacement 或 Secret rotation。
6. Before closure, inject and retain warning, critical, full, exceeded, hard drift, missing hard/used, duplicate-series, and alert-engine/notification-route failures. Record notification timing, owner approval and rollback state.

Repository validation proves the policy contract only; the backend mapping, real alerts, fault injection and notification delivery still require live evidence. **repository/local contract passed; live production acceptance pending**

## 58 Namespace governance live acceptance evidence contract

The production acceptance operator must run the Namespace governance exercise from a protected external runner and validate `namespace-resource-governance-live-evidence.json` with independently pinned external expectations. The expected API-server digest, kube-system UID, Namespace UID, ResourceQuota UID, LimitRange UID, source commit, and change digest must come from the approved release record, never from the evidence artifact itself.

Required evidence includes exact ResourceQuota `spec.hard`/`status.hard`, complete `status.used`, exact LimitRange limits, stable UID/generation/spec digests, all reviewed API-server scenarios, cleanup receipts, and all synthetic alert cases. Admission and alert receipts are stored as SHA-256 digests; raw API audit IDs, tokens, kubeconfigs, Secret values, user identities, request/response bodies, exceptions, and free-form messages must not enter the artifact.

If any scenario is missing, cleanup is incomplete, quota bypass or mutation is attempted, protected object identity changes, a backend receipt is absent, alert-engine self-monitoring is unhealthy, notification routing is not independent, custody is self-approved, or the sidecar differs, stop promotion. Do not delete, patch, raise, or silently merge ResourceQuota/LimitRange to make acceptance pass. A synthetic alert is not an API-server denial receipt. **repository/local contract passed; live production acceptance pending**

## 59 Egress proxy live acceptance evidence contract

Run the model CONNECT proxy acceptance only from a protected external runner. Obtain every external expectations value from the approved release/change record, then collect exactly `egress-proxy-live-evidence.json` and `egress-proxy-live-evidence.json.sha256`. Validate with `python3 tools/ci/validate_egress_proxy_live_acceptance.py . --evidence-dir <dir>` and all expected API-server, Kubernetes UID, source/change, provider allowlist, workload identity, and proxy configuration policy arguments. Never copy expectation values from the evidence itself.

Confirm two ready digest-pinned proxy replicas on distinct node UIDs and zones, ready EndpointSlice coverage, `minAvailable: 1`, restricted security context, unchanged object UID/generation/spec digests, CNI-enforced Worker-to-proxy-only `3128/TCP`, platform mTLS workload identity with rotation, and no application proxy credentials. Exercise all CONNECT/SSRF denials, provider TLS without interception, no direct public fallback, single-Pod loss, total endpoint loss, bounded saturation, configuration reload failure, identity rotation failure and recovery. Trigger and independently notify all eight proxy synthetic alerts. Stop and reject evidence if canonical objects were patched/scaled/reconfigured, raw authority or identity material appears, custody is self-approved, or the sidecar is not exact. **repository/local contract passed; live production acceptance pending**

## 60 API failure-domain live acceptance evidence contract

Before any production promotion, run the Round 244 acceptance harness from a protected external runner against the exact released change. Pin cluster/API-server, namespace, Deployment, both API Services, PDB, source, manifest bundle and traffic-entrypoint policy identities as verifier arguments. Never populate those expectations from the submitted evidence or a repository fixture.

Operational sequence:

1. Confirm at least two eligible nodes in at least two zones, then capture two ready pods on distinct node UIDs and zone digests, both Service EndpointSlices, PDB status, Deployment generation/revision and the released image digest.
2. Keep bounded public and operator probes running at intervals of two seconds or less. Execute rolling update, one-pod termination, one-node loss, one-zone loss, voluntary drain, second-domain removal and stale-backend removal scenarios independently.
3. Abort on any zero-ready-endpoint interval, failed request, co-location, unbounded scenario, missing cleanup receipt, or endpoint removal exceeding 120 seconds. The required under-capacity result is a Pending replacement, not a weakened `ScheduleAnyway` patch.
4. For drain, preserve the canonical PDB and capture the rejected unsafe eviction. Do not delete or relax the PDB to make the scenario pass. Remember that involuntary node/zone loss is outside PDB protection.
5. Inject all six bounded alert faults without mutating the canonical Deployment, Services, or PDB. Capture alert-backend and independent notification receipts, including the alert-path self-failure case.
6. Restore nodes/zones/routes, verify two-domain steady state again, produce low-sensitivity evidence plus exact LF SHA-256 sidecar, and obtain approval from an identity distinct from the producer.

If any external binding, EndpointSlice timeline, probe timeline, alert receipt, cleanup receipt, or custody field is missing, quarantine the release and keep the prior deployment. Do not infer acceptance from topology-spread YAML, PDB existence, local mutation tests, or synthetic fixtures. **repository/local contract passed; live production acceptance pending**

## 61. SQL HA/DR live acceptance

1. Pin the production environment, provider control plane, listener/endpoint, database GUID, source/change, schema, runtime-principal, HA, backup/PITR, encryption-recovery policy, and released image digests before fault injection.
2. Confirm exactly one writable primary, fencing, at least two healthy replicas in distinct failure domains, FULL recovery, CHECKSUM page verification, validated TLS, and encrypted backups.
3. Exercise planned failover, abrupt primary loss, fresh and pooled connection recovery, unknown commit outcome, former-primary fencing, application lock/lease/ledger invariants, and failback. Never automatically replay an unknown outcome; reconcile through the existing idempotency and ledger boundary.
4. Produce a checksum full backup, run `RESTORE VERIFYONLY`, perform a real isolated full restore and PITR to a known commit boundary, run `DBCC CHECKDB`, and prove encrypted-backup key/certificate recovery. Delete the isolated target and record a digest-only cleanup receipt.
5. Inject every policy alert fault through a pinned, self-monitored backend and an independent notification path. Preserve canonical SQL resources during alert injection.
6. Seal strict JSON and its exact LF SHA-256 sidecar under protected custody with an independent approver and 365-day retention. Do not record endpoints, hostnames, identities, connection strings, credentials, backup paths, SQL text, messages, keys, or certificates.

Any missing binding, second failure domain, fencing proof, scenario, restore isolation, CHECKDB result, alert receipt, or custody control is a hard failure. Stage status remains **repository/local contract passed; live production acceptance pending**.

## 62. Production SQL connection policy operations

At startup, an error naming `ConnectionStrings:CodingAgent` or
`ConnectionStrings:CodingAgentCommandApprovalOperator` and a SQL client property is a configuration
admission failure. Do not bypass it and do not paste the connection string into tickets or logs.
Compare the Secret version against the canonical profile in `deploy/kubernetes/secret.example.yaml`,
rotate through the normal immutable/versioned Secret process, then restart the affected role.

Operational checks:

1. Verify the main `Application Name` is exactly `CodingAgent.Api` or `CodingAgent.Worker`, and the
   dedicated operator connection is exactly `CodingAgent.CommandApprovalOperator`.
2. Verify TLS certificate name/chain validation, `Connect Retry Count=0`,
   `MultiSubnetFailover=True`, bounded pool size/lifetime, MARS disabled, `Enlist=False`, and
   `Persist Security Info=False` are explicit.
3. Never add `Failover Partner`, attach-file, user-instance, or `TrustServerCertificate=True` as an
   incident workaround.
4. For source-mutation-lock incidents, remember its derived connection is independently forced to
   `Pooling=false` and `ConnectRetryCount=0`; a lost session means lock custody is lost and all source
   mutation must remain failed closed.
5. After any listener, network, certificate, driver, or pool change, rerun Round 245 SQL HA/DR live
   scenarios including fresh/pooled recovery and ambiguous-commit rejection. Driver-side reconnect is
   not mutation retry authority.

A local startup/test pass is not target-environment acceptance. Until live SQL, Kubernetes, identity,
network, and recovery evidence is signed, report only **repository/local contract passed; live
production acceptance pending**.

## 63. SQL Server deadlock retry and exhaustion

The reviewed backend-neutral alert contract is `deploy/observability/sql-deadlock-retry-alert-policy.json`. Page immediately when `coding_agent.sql.deadlock.exhaustions` increases for either API or Worker, and treat more than 180 seconds of telemetry silence as `not-healthy`. Preserve only the fixed `component` and integer `attempt` dimensions; do not add endpoint, database, identity, job/session/request, SQL text, exception number/message, or free-form labels.

1. Confirm the alert backend maps the exact three OTLP instruments from `CodingAgent` meter `1.0.0` and preserves cumulative temporality. Absence is not zero.
2. Identify the fixed component and total-attempt boundary, then inspect SQL deadlock graphs, transaction scope/order, blocking duration, connection health, and deployment changes using protected SQL tooling. Never copy connection strings, SQL text, object names, principals, or exception messages into telemetry or general tickets.
3. Inspect the entire SqlException.Errors collection using protected SQL tooling, not only SqlException.Number (the first error). The shared classifier requires leading 1205 and allows only 1205 or 3621 (statement terminated) throughout. This applies to the default detector and the already-authorized immediate SQL inner exception of each exact expiry/retention unavailable wrapper; other wrappers and deeper nesting remain outside retry authority. A later timeout, connection, constraint, or other error rejects the whole bundle; 3621 alone and a nonleading 1205 do not grant retry authority. Confirm every admitted attempt created its own connection and transaction. Connection failures, command timeouts, cancellation, and unknown commit outcome are outside this retry authority. Rejected mixed bundles propagate their original exception without deadlock-retry/exhaustion metrics; absence of those metrics is not recovery proof. Do not widen the allowlist to restore availability without reviewing outcome safety.
4. If the outcome may have committed, stop automatic action and perform authoritative reconciliation through the existing idempotency/ledger boundary. An unknown commit outcome must never be automatically replayed.
5. Do not interpret retry, delay, or exhaustion metrics as a commit, rollback, lock-release, durable-settlement, or safe-replay receipt. A telemetry observer/exporter failure must not interrupt retry or replace the original terminal deadlock.
6. Before closure, reproduce the contention safely in a non-production environment, verify bounded attempts and cancellation, validate the alert and independent notification route, and retain the deadlock artifact under restricted custody.

Repository tests and policy validation cannot prove target SQL topology, workload behavior, backend queries, alert delivery, or safe reconciliation. **repository/local contract passed; live production acceptance pending**.

## 64. Authoritative reaper outcome failures

Production alert adapters must implement `deploy/observability/reaper-outcome-alert-policy.json` without adding dynamic labels. Page immediately on command-approval `integrity-error` or `sweep-error`, and on commit-retention `manual-recovery`, `integrity-error`, or `sweep-error`. Missing series beyond 180 seconds is `not-healthy`, not zero. First verify independent telemetry-pipeline health and alert-engine delivery, then query the durable command-approval or retained-reference ledger; never infer completion from a counter.

For command approvals, preserve the bounded `sql.error_number` set `51220..51227` and correlate it with stored-procedure/schema validation and the structured application log without copying SQL text, identities, or exception messages into metrics. For retained references, inspect the durable attempt/revision/failure code, validate the frozen approval identity, and use the recovery CLI when manual recovery is required. Do not perform an unverified branch delete: repository mutation lock plus compare-and-delete remains mandatory.

Inject a non-production hostile-listener/synthetic failure and retain evidence that later batch candidates still execute, alerts notify through the independent route, and recovered durable state—not telemetry—closes the incident. Target backend mapping, stale-series behavior, notification delivery, SQL/Git authority, and live fault receipts are still outstanding here. **repository/local contract passed; live production acceptance pending**.


## 65. Durable command reconciliation and external cleanup

Production alert adapters must implement `deploy/observability/durable-command-lifecycle-alert-policy.json` with the exact three OTLP instruments and fixed `outcome` values. Page immediately for reconciliation `identity_conflict`, external cleanup `failure`, or external cleanup `timeout`; route reconciliation `unavailable` as warning. More than 180 seconds of telemetry silence is `not-healthy`, never evidence of success.

1. Treat the durable command operation snapshot and verified receipt as authority. Metrics do not authorize dispatch, redispatch, verification, cleanup, deletion, or recovery.
2. For `identity_conflict`, freeze automatic action and compare the deterministic external identity, deployment instance/contract, workspace incarnation, operation identity, command digest, capture labels, and durable snapshot. Never delete by prefix or guessed container name.
3. For reconciliation `unavailable`, inspect the bounded probe path, Docker endpoint health, operation-admission decision, timeout, and retry count. Do not convert unavailability into a fresh dispatch when a prior dispatch may have occurred.
4. For external cleanup `failure|timeout`, keep the verified receipt visible and use the workspace sandbox/reconciliation fallback. Confirm exact-match remove and post-delete NotFound before declaring the external resource gone.
5. Preserve only the reviewed low-cardinality outcome. Never attach OperationId, container ID, workspace, command, path, source identity, exception, message, endpoint, or free-form labels.
6. Before closure, inject a non-production hostile metric observer and synthetic unavailable/failure/timeout outcomes, prove durable receipt/state continuity, validate backend query translation and independent notification delivery, and retain exact target evidence.

Repository tests and mutation-tested policy validation do not prove live OTLP export, backend mapping, Docker authority, orphan removal, alert delivery, or operator response. **repository/local contract passed; live production acceptance pending**.

### Durable external-cleanup cancellation lifetime

The executor recognizes its logical deadline by task identity, not by backend exception type. A backend-local `TimeoutException` or `OperationCanceledException` that wins the race is `failure`, not `timeout`. A deadline requests cancellation with `CancelAsync` without joining cancellation callbacks on the verified-receipt path.

The cleanup token source stays alive until both the cleanup task and asynchronous cancellation callbacks settle. Late faults from either owner are observed before disposal; a logical deadline does not prove cleanup or callback completion. A blocked callback or non-cooperative backend can retain this state indefinitely. The cancellation-lifetime contract alone provides neither a global external-cleanup backlog bound nor isolation from blocking synchronous cleanup telemetry observers; measurement-callback isolation is supplied separately by the collection-only counter described below.

A verified receipt remains authoritative; cleanup failures never authorize redispatch, guessed-identity deletion, or recovery. Use the existing workspace sandbox/reconciliation fallback and require exact-match deletion with post-delete NotFound evidence. Repository fixtures exercise the real executor with local test dispatchers, not live Docker/SQL deletion or OTLP acceptance. **repository/local contract passed; live production acceptance pending**.

### Durable external-cleanup metric collection isolation

External-cleanup recording adjusts only three fixed, overflow-safe atomic totals. Measurement callbacks run only during observable collection, never on the verified-receipt or cleanup-token disposal path. The private ObservableCounter preserves `coding_agent.command_external_cleanup.attempts`, `{attempt}`, the sole `outcome=completed|failure|timeout` attribute, and the Cumulative LongSum export contract. No per-event telemetry queue, timer, or background task is introduced.

Collectors see all three series including zeros. Reads never reset totals; separate reads are not a transactional snapshot, and process restart resets these nondurable counters. Isolation starts after instrument initialization and does not promise collector/exporter health, global external-cleanup admission, forced cancellation, or live deletion/OTLP acceptance. Reconciliation instruments remain synchronous. Telemetry silence remains not-healthy; counters never grant deletion or redispatch authority. **repository/local contract passed; live production acceptance pending**.

### Durable external-cleanup retained-state admission

At most 64 external-cleanup reservations are retained per process across executor instances. The default gate is shared across the process and independent of ProcessRunner's cleanup-capable execution gate. It attempts immediate acquisition without queuing capacity waiters; it is not a fairness or zero-latency guarantee under lock contention. Acquisition occurs only after an authoritative verified receipt and exact external identity are available, before scheduling external cleanup.

Capacity exhaustion starts no cleanup task and allocates no cleanup token source or deadline timer. The already verified receipt is returned unchanged; the existing fixed `failure` outcome is recorded so saturation is not reported as successful cleanup. The existing critical external-cleanup-failure alert also covers these refused attempts. It cannot distinguish saturation from backend failure by this metric alone. Operators must investigate persistent failure/timeout signals, telemetry silence, worker health and authoritative cleanup evidence; metric totals cannot authorize deletion or redispatch. Workspace sandbox cleanup/reconciliation remains the durable fallback, not a promise that a refused attempt was retried or that a remote resource was deleted.

The reservation remains owned until both the cleanup task and asynchronous cancellation callbacks settle. Ownership transfers exactly once to the settlement observer; the receipt path cannot release late work's reservation. Token disposal and release occur after joint settlement even for late faults; a backend-local exception is still failure, not a deadline. A permanently uncooperative owner may retain its slot indefinitely, but later receipts cannot create an unbounded in-process cleanup backlog.

This is not a cluster-wide or remote-resource count limit. It does not cap the command dispatch rate, arbitrary backend-created subtasks, external orphan accumulation, or deployment replica count. It does not force completion or make restart safe deletion authority. A restart resets the in-memory budget; old remote work still requires exact-identity, ownership/fencing and durable cleanup verification. Local bounded-admission fixtures do not establish live Docker/SQL/Kubernetes cleanup or recovery acceptance. Reconciliation measurement callbacks and first instrument publication remain outside this isolation guarantee. **repository/local contract passed; live production acceptance pending**.

## 66. Command process settlement

Production alert adapters must implement `deploy/observability/command-process-settlement-alert-policy.json` with the exact `coding_agent.command_process_settlement.attempts` identity and eight reviewed `outcome` values. Page immediately for `termination-unconfirmed`, `output-drain-timeout`, `output-drain-failed`, `cleanup-failed`, or `cleanup-timeout`; route `output-read-limit-exceeded` as warning. More than 180 seconds of telemetry silence is `not-healthy`, never proof that command processes settled.

1. Treat the returned `CommandResult`, verified process-exit checks, bounded output-drain state, and durable command receipt/reconciliation as authority. Metrics never authorize termination, cleanup, retry, redispatch, deletion, or receipt mutation.
2. For `termination-unconfirmed`, remove the Worker from new work, preserve process-tree and runtime evidence, and do not run cleanup that may race a live CLI. Escalate to controlled Pod/host remediation; never infer remote Docker container termination from local parent-process state.
3. For output drain timeout/failure, preserve bounded stdout/stderr diagnostics and inspect descendants retaining pipe handles, read-loop faults, OS limits, and runtime pressure. Do not reinterpret the result as a normal timeout/cancellation.
4. For cleanup failure/timeout, retain the original timeout/cancel result plus its fixed diagnostic, then reconcile exact Docker labels, `command://{OperationId}`, result volume, and SQL receipt. Never delete by prefix, guessed name, PID, or stale path.
5. For output-read-limit growth, inspect command behavior and abuse/resource-pressure indicators. Do not raise the reviewed `MaxCommandOutputLength * 8` hard-read multiplier as an incident workaround.
6. Confirm backend mapping preserves only `outcome`; reject PID, process/container/workspace identity, command, argument, path, exception, message, and free-form attributes. Exercise a synchronous throwing listener/export adapter and prove cleanup, fixed result, and later observations continue.

Repository tests and mutation gates prove only the local contract. Real Worker processes, Docker/Kubernetes behavior, OTLP Collector/backend ingestion, installed alerts, missing-data handling, notification routing, and operator response remain live acceptance work. **repository/local contract passed; live production acceptance pending**.

## 67. Durable lease-loss authority convergence

Policy: `deploy/observability/durable-lease-loss-alert-policy.json`. The attribute-free `coding_agent.leases.lost` counter is emitted by API and Worker authority-reconciliation paths. Any five-minute increase is warning; simultaneous growth of `coding_agent.job_cache.terminal_evictions{reason=lease-rejected}` is critical. Missing telemetry is not healthy: first verify `coding_agent.opentelemetry.pipeline.heartbeat`, exporter self-diagnostics, exact cumulative backend mapping, and the independent alert route.

For an alert, correlate durable job/event state, owner boundary, lease expiry and fencing-token history using approved operational queries; never add those values as metric labels or paste secrets into incident records. Confirm the stale execution was cancelled, its exact lease was cleared, the cache converged to the durable generation, and no terminal loser remained authoritative. Do not retry an ambiguous side effect from this metric alone. If convergence cannot be proved, stop new admissions for the affected shard/owner, preserve evidence, and use the durable reconciliation procedure. A hostile or failed telemetry observer is never allowed to alter fencing, cancellation, cache replacement, or worker-loop control flow.

Repository tests validate the non-throwing boundary and policy shape only. Protected backend mapping, real failover/fencing, SQL/Kubernetes behavior, and notification delivery remain live acceptance evidence. **repository/local contract passed; live production acceptance pending**

## 68 Job-run terminal telemetry and admission capacity

Trigger this procedure for `job-run-failure-observed`, `job-run-duration-critical`, telemetry silence, a mismatch between accepted and settled work, or suspected local admission exhaustion. Use `deploy/observability/job-run-completion-alert-policy.json` as the exact identity/status contract.

1. Treat durable job state and the local admission semaphore as authority; the metrics are observation only. Missing telemetry is `not-healthy`, not evidence that no jobs ran.
2. Verify the backend preserves the two exact instrument names, cumulative counter/histogram semantics, the original null counter unit and `ms` histogram unit, and only the fixed eight `status` values. Reject any job, tenant, principal, worker, lease owner, fencing token, exception, message, or free-form label.
3. Correlate failure/duration alerts with durable SQL state, worker logs, lease/fencing state, queue depth, and OpenTelemetry pipeline heartbeat/self-diagnostics. Never infer a terminal result or release capacity from a metric.
4. If capacity appears stuck, stop new claims, preserve process/thread dumps and admission counts, then drain or restart through the reviewed shutdown contract. Do not mutate durable terminal state, release an unknown slot manually, or bypass admission.
5. Exercise a synchronous hostile listener in a production-shaped canary and prove both terminal instruments are attempted, observer exceptions do not escape, `SlotHeld` clears exactly once, and the next admission succeeds. Also inject backend loss and alert-route failure.
6. Close only after durable state, admission recovery, OTLP mapping, missing-data behavior, notifications, and operator response have independent evidence. Repository tests do not prove live SQL/Kubernetes/backend behavior. **repository/local contract passed; live production acceptance pending**.

## 69 Queue-wait telemetry and pre-execution admission safety

Trigger this procedure for `queue-wait-latency-warning`, `queue-wait-latency-critical`, queue-wait telemetry silence, a divergence between claimed work and executable work, or suspected admission-slot exhaustion. Use `deploy/observability/queue-wait-alert-policy.json` as the exact identity, unit, boolean `lease`, and missing-data contract.

1. Confirm the Worker OTLP pipeline heartbeat and self-diagnostics are healthy. Missing queue-wait measurements are `not-healthy`; do not infer an empty queue from silence.
2. Preserve the exact `CodingAgent`/`1.0.0` meter, `coding_agent.queue.wait` histogram, `ms` unit, cumulative temporality, 60-second export, and boolean `lease` values. Reject backend mappings that coerce the boolean to free-form strings or change histogram semantics.
3. Compare queue depth, durable-claim age, Worker replica readiness, `_admissionSlots` availability, active executions, drain state, SQL latency, and provider/runtime admission pressure. Queue wait is observation only and cannot establish claim ownership or admission authority.
4. If capacity appears stranded, inject a canary listener that throws only for `coding_agent.queue.wait` in a disposable Worker. Verify the exception does not escape `ExecuteManagedJobAsync`, `SlotHeld` clears for a no-longer-runnable claim, the semaphore count returns, and a subsequent zero-timeout acquisition succeeds.
5. Never add job, tenant, principal, worker, lease owner, fencing token, exception, message, or other free-form labels. Correlate through bounded logs/traces without converting identifiers into metric dimensions.
6. Escalate sustained high latency only after separating durable backlog from local execution admission and downstream dependency saturation. Capture Collector/backend mapping and alert-notification evidence from the real environment.

Repository verification:

```bash
python3 tools/ci/validate_queue_wait_observability_policy.py .
python3 -m unittest tools.ci.tests.test_queue_wait_observability_policy_contract
```

The hostile-listener proof is local and process-level. Kubernetes scheduling, live SQL/lease contention, Collector/backend temporality, notification routing, and capacity recovery still require environment acceptance. **repository/local contract passed; live production acceptance pending**.

## 70. Job-submission telemetry and committed-create authority

Production adapters must implement `deploy/observability/job-submission-alert-policy.json` exactly: cumulative OTLP export every 60 seconds, `{job}` for `coding_agent.jobs.created`, `{submission}` for the attribute-free `coding_agent.job_submission.local_admission_unavailable`, sole `storage=durable|local`, and telemetry silence beyond 180 seconds as `not-healthy`. Page the critical route whenever the local-admission-unavailable delta is greater than zero.

1. First verify Collector/backend pipeline health and the independent notification path. Missing telemetry is not proof that no submission occurred.
2. Reconcile the authoritative job store and idempotency record before touching process state. Confirm whether the create committed and whether the exact cache projection and local queue signal exist.
3. For local admission divergence, stop accepting additional local work on the affected replica and inspect process/store admission counts. Preserve the stable queue-full response; do not retry automatically merely because the metric incremented.
4. Never release a slot, delete/requeue a job, authorize replay, or repair idempotency from a counter. Durable/local store state, cache ownership, queue signal, and admission-slot ownership are authoritative.
5. Keep attributes bounded to the policy. Do not add job, tenant, principal, conversation, project, idempotency key, parent job, exception, message, path, or other free-form data.
6. Before closure, inject a non-production synchronous hostile listener and retain proof that durable success remains visible, a local committed job retains both its slot and queue signal, divergence persists no orphan, backend mapping preserves exact units/attributes, and the critical notification is delivered.

Repository tests prove only the local failure-isolation contract. Real Kubernetes replica behavior, SQL arbitration, Collector/backend mapping, paging delivery, GitHub/Azure/OIDC/Sigstore/GHCR integration, and operator recovery evidence are still required. **repository/local contract passed; live production acceptance pending**.

## 71. Run recovery telemetry and authoritative snapshots

Policy: `deploy/observability/run-recovery-alert-policy.json`. Gate: `python3 tools/ci/validate_run_recovery_observability_policy.py .`.

Treat any increase in `coding_agent.run_attempt.snapshot_persistence_failures`, any `coding_agent.run_finalization.recoveries{target_status="ManualRecovery"}`, or more than three recovery observations in 15 minutes as critical. Telemetry silence beyond 180 seconds is also `not-healthy`; first verify the OpenTelemetry pipeline heartbeat and Collector/backend path rather than assuming no recovery work occurred.

Triage against authoritative SQL/store records and fencing state: inspect the RunAttempt terminal/finalization target, current lease owner and fencing token, the latest committed Job snapshot/event, workspace finalization or quarantine receipt, and whether a new owner completed takeover. Do not replay the Orchestrator, delete state, release a lease, or mark recovery complete from a metric delta. For `reason=snapshot_persistence`, preserve the original typed failure and reconcile the authoritative snapshot under a valid fencing lease. A hostile in-process observer is contained and may explain missing telemetry, but cannot by itself prove successful recovery. Backend alert delivery and actual Kubernetes/SQL/fencing acceptance remain **repository/local contract passed; live production acceptance pending**.

## GitHub dependency-review operations (2026-09-02, Round 272 license admission update)

The `Reject vulnerable dependency additions` PR job is a merge gate, not an advisory report. Keep its token at exact `contents: read`, but require only the aggregate `Repository production gate` check in the real repository ruleset; never separately require this PR-only display check because merge-group runs intentionally skip it. The historical display name is retained for check identity, while the job now enforces vulnerability admission plus an exact `Apache-2.0, MIT` technical SPDX allowlist.

Retain three classes of negative canary: a known vulnerable direct/transitive addition, a dependency with a disallowed license, and a dependency with missing/`NOASSERTION` license metadata. Each must make both Dependency Review and the aggregate Gate fail. The pinned action output must cross into the separate empty-permission `dependency-license-admission` job only through the declared job output and `INVALID_LICENSE_CHANGES`; absent, empty, malformed, oversized, wrong-schema, or any non-empty `unlicensed`, `unresolved`, or `forbidden` array is blocking. A missing dependency snapshot, action failure, unknown scope, development-only vulnerable addition, or low-severity finding must not be bypassed with `warn-only`, `continue-on-error`, `if: always()`, retries that mask an incomplete snapshot, an exception list, external configuration, or a manual success override. The producer executes only the pinned action. The consumer executes exact trusted inline guard code with absolute Bash/Python paths, cleared `BASH_ENV`/`ENV`, Python `-I -S`, no `uses:`, no checkout, and no token permissions.

The technical allowlist is not legal approval. Obtain and retain written organization/legal approval, notice/attribution review, exception ownership, expiry/renewal, and evidence-retention policy before live acceptance. Repository tests do not prove GitHub Dependency Graph availability, ruleset enforcement, hosted-runner behavior, legal approval, or a live canary.

Status: **repository/local contract passed; live production acceptance pending**

## GitHub merge queue aggregate-Gate operations (Round 261)

Require only the exact aggregate `Repository production gate` check in the real GitHub ruleset and enable merge queue only after `.github/workflows/production-ci.yml` is present on the default branch. Do not separately require `Reject vulnerable dependency additions`; it is intentionally PR-only. Record the ruleset revision, required-check GitHub App/status identity, workflow commit, merge-group synthetic commit/ref, upstream job conclusions, run URL, and final queue result.

Run a clean PR, vulnerable-dependency PR, passing merge-group candidate, and failed or cancelled repository-validation canary. Verify the aggregate matrix: PR requires repository validation plus both dependency jobs to succeed; merge-group requires repository validation success plus both PR-only dependency jobs `skipped`; failure/cancellation/unknown results fail; `merge_group/checks_requested` starts the workflow; a failed aggregate blocks merge; superseded ordinary runs may cancel; the active merge-group run does not cancel. Also exercise base-branch update/requeue and review every bypass role. Do not weaken the PR-only Dependency Review job, aggregate permissions/result matrix, post-merge NuGet direct/transitive audit, or Replay tuple. Roll back the ruleset if the exact check identity cannot be selected or queue candidates remain indefinitely pending. Full procedure: `docs/github-merge-queue.md`. **repository/local contract passed; live production acceptance pending**.

## GitHub required-check display-name collision response (Round 262)

Treat any duplicate, dynamic, or unexpectedly renamed `Repository production gate` check as a merge-control incident. Freeze ruleset changes and run `python3 tools/ci/validate_github_merge_queue_contract.py .`; the accepted repository inventory is exactly six workflow files and 22 static job display names, with sole ownership at `.github/workflows/production-ci.yml:repository-production-gate`. Do not resolve a collision by weakening required checks, adding an expression-based alias, or requiring multiple same-named checks. Remove the conflicting workflow job, preserve canonical UTF-8/LF regular files, rerun the merge-queue mutation suite plus workflow lint/release gates, and retain the validator output and workflow hashes.

Before unfreezing, inspect the real GitHub check suite and GitHub App identity for a clean PR and merge-group commit, prove the ruleset selects the intended aggregate check, and run a same-name negative canary in a disposable branch/repository if policy permits. Local parsing cannot prove GitHub's emitted identity or protected-ruleset selection. **repository/local contract passed; live production acceptance pending**.

## GitHub workflow-tool archive rejection response (Round 263)

If `lint_github_actions.sh` reports a redirect-protocol, checksum, or verified archive extraction failure, treat it as a supply-chain incident and do not bypass the gate with direct `tar`, `unzip`, a mutable URL, a relaxed curl protocol, or an unchecked local binary. Preserve the downloaded archive, expected digest, runner image identity, curl/Python versions, final HTTPS URL chain, and the low-sensitivity extractor error outside the repository only under the approved incident-evidence process. Do not upload credentials, proxy authorization, tokens, or full environment dumps.

Confirm that `--proto '=https'` and `--proto-redir '=https'` remain present, the archive digest matches the reviewed constant, the input has one link, the destination did not pre-exist, and the archive contains exactly one expected binary. Path traversal, absolute or Windows-special names, case collisions, duplicate entries, encrypted ZIP members, links/special files, over-limit expansion, CRC/read failures, and unexpected member types are intentional fail-closed rejections. Upstream tool upgrades require a reviewed version/digest update, inspection through the extractor, mutation/full Gate replay, and a new evidence seal; never follow `latest` or copy an executable from an unverified machine.

Repository checks do not establish GitHub release-host integrity, live DNS/TLS/proxy behavior, or protected-runner custody. Keep the incident open until those live controls are independently evidenced. **repository/local contract passed; live production acceptance pending**.

## ShellCheck archive rejection response (Round 264)

If `lint_shell_scripts.sh` rejects the ShellCheck download, extractor digest, or archive member table, do not bypass the Gate with system `tar`, `unzip`, a preinstalled binary, a mutable URL, or a relaxed redirect protocol. Preserve the reviewed version/digests, runner image identity, curl/Python versions, HTTPS redirect chain, and low-sensitivity failure reason under the incident-evidence process; never capture proxy credentials, tokens, or full environment dumps.

Confirm `--proto '=https'` and `--proto-redir '=https'`, the platform archive checksum, the exact extractor SHA-256, and the expected member (`shellcheck-v0.11.0/shellcheck` on Linux or `shellcheck.exe` on Windows). The destination must be new, the input archive must be a regular single-link file, and all members must pass the shared traversal, portability, collision, type, encryption, count, size, and expansion policy before any tool is executed. An upgrade requires reviewed version/digest changes, XZ/ZIP adversarial tests, full Gate replay, and a new evidence seal.

Repository checks do not establish GitHub release-host integrity, live DNS/TLS/proxy behavior, runner custody, or protected-environment enforcement. Keep live acceptance open. **repository/local contract passed; live production acceptance pending**.
## Trivy bootstrap rejection and tooling-artifact incident response (Round 265)

If `validate_trivy_install_contract.py`, the installer, or a workflow Trivy bootstrap fails, keep the release blocked. Do not bypass the failure with raw `tar`/`unzip`, `curl | sh`, a system/preinstalled Trivy, `sudo`, `/usr/local/bin`, mutable release aliases, name-selected artifacts, or `digest-mismatch: warn`. Preserve the reviewed version/archive/binary/extractor digests, expected binary size, runner image, curl/Python versions, HTTPS redirect chain, action-returned artifact ID/digest, and the low-sensitivity failure reason under the approved incident-evidence process. Do not capture tokens, proxy authorization, complete environments, or secret-bearing URLs.

For direct consumers, confirm the installer and extractor source hashes, exact Trivy member and size, regular single-link archive/binary, new run/attempt-isolated `${RUNNER_TEMP}` destination, and final binary digest/version. For the release `sign` and Azure verifier `compare_scan` no-checkout consumers, confirm the producer uploaded only the exact installer/extractor pair with one-day retention, the consumer used the immutable artifact ID with `digest-mismatch: error`, the destination remained under `${RUNNER_TEMP}`, and pre-execution validation rejected extra, missing, symlink, non-regular, hardlinked, oversized, or hash-mismatched members. A legitimate upgrade requires reviewed archive/binary sizes and digests, installer/extractor/validator digest updates, mutation and C# mirror updates, focused/full Gate replay, and a new evidence seal.

Repository checks do not establish upstream publisher custody, hosted-runner integrity, DNS/TLS/proxy behavior, GitHub Artifact service enforcement, or the protected OIDC/Sigstore/GHCR/Azure/Kubernetes/SQL path. Keep the incident and live acceptance open until independent production receipts exist. **repository/local contract passed; live production acceptance pending**.

## 67 HPA-aware API failure-domain live acceptance convergence

Before fault injection, pin the HPA UID independently and record HPA generation/observedGeneration, bounds, current/desired replicas, and `AbleToScale`, `ScalingActive`, and `ScalingLimited`. Reject the run if status is stale, the active scaling conditions are not true, the limited state is unknown, the bounds differ from 2-8, or current and desired replicas disagree. Treat the converged desired count as the only steady-state baseline.

Confirm that Deployment generation/revision/image matches the protected binding; `specReplicas`, status, updated, ready, and available replicas equal the baseline; and unavailable replicas are zero. Collect exactly that many unique ready Pods, covering at least two nodes and two zones. Confirm both Service EndpointSlices have baseline ready/serving endpoints and zero terminating endpoints. Reject stale PDB status or any state other than `minAvailable=1`, `currentHealthy=expectedPods=baseline`, `desiredHealthy=1`, and `disruptionsAllowed=baseline-1`.

For all eight scenarios, require before/after endpoint counts to return to the baseline. The steady-placement minimum is the full baseline; fault scenarios may dip but never below one. Preserve the existing zero-ready-gap, zero failed probes, no-colocation, bounded removal latency, PDB denial, cleanup receipts, six alert faults, and independent approval. If any controller, Pod, EndpointSlice, PDB, or scenario count disagrees, freeze rollout and investigate rather than normalizing the evidence. HPA convergence alone does not accept real load, provider, CNI, ingress/load-balancer, SQL, or alert-route behavior. **repository/local contract passed; live production acceptance pending**

## 68 Protected HPA elasticity acceptance

Use a protected external runner and an approved non-zero digest-pinned load generator. Before load, bind the live Metrics API identity, HPA UID/generation, deployed revision, namespace, Services, and PDB. Capture a converged baseline of two through six replicas. During load, require CPU above 65%, scale-up by at least one replica within 600 seconds, no more than seven replicas, fresh complete metric samples, and canonical HPA conditions `AbleToScale=True`, `ScalingActive=True`, `ScalingLimited=False`. At baseline, scale-up, and recovery, stop and fail closed if HPA, Deployment, either Service endpoint set, or PDB counts disagree.

After removing load, preserve the timeline receipt and reject any claimed recovery before 600 seconds. Recovery must return to the original baseline within 1,200 seconds and the whole exercise must finish within 1,800 seconds. Abort acceptance on any failed public/operator request, fewer than 100 successes per surface, a zero-ready-endpoint gap, stale or missing metrics, a limited HPA, an unpinned load image, receipt mismatch, cleanup failure, or non-independent custody. Do not promote repository fixtures or a static HPA snapshot to live evidence. Escalate unresolved endpoint, provider, metrics, load-balancer, scheduler/CNI, SQL, or alert-route failures to the owning operator.

The Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`; this procedure never authorizes replay or changes durable authority. Until real Kubernetes/provider/metrics/load-balancer/SQL and protected GitHub/Azure/OIDC/Sigstore/GHCR receipts are independently accepted, the status is **repository/local contract passed; live production acceptance pending**.

## 69 Protected HPA Metrics API outage acceptance

1. From the protected runner, bind the deployed revision, HPA UID/generation, Metrics API identity, Services, PDB, load-generator digest, and traffic probes. Establish a two-through-six replica baseline and scale above 65% CPU to at least one additional replica, never beyond seven.
2. Remove load before injecting the Metrics API outage. Continue public/operator probes and observe 660-900 seconds. Capture outage-wide minima for HPA current/desired replicas, Deployment spec/ready replicas, and public/operator ready endpoints, and require every minimum to equal the successful scale-up count. Abort if replicas or either endpoint surface decline, any request fails, a ready-endpoint gap occurs, the HPA identity/generation changes, a CPU sample is merely stale instead of absent, or conditions differ from `AbleToScale=True`, `ScalingActive=False/FailedGetResourceMetric`, `ScalingLimited=False`.
3. Verify `api-hpa-metrics-unavailable-critical` in the pinned backend and an independent notification receipt without mutating the canonical HPA, Deployment, Services, or PDB. Treat missing alert telemetry as not healthy.
4. Restore the Metrics API. Within 300 seconds require a complete CPU sample no older than 60 seconds, active non-limited HPA conditions, and the scaled replica/endpoints/PDB count still converged. Start a new stabilization clock at this recovery observation; reject scale-down before 600 seconds.
5. Require return to the exact baseline within the 1,800-second exercise bound. Preserve injection, outage, recovery, traffic, cleanup, backend, notification, and approver receipts. If cleanup or convergence is uncertain, freeze promotion and investigate; never normalize evidence or infer health from silence.

This procedure does not authorize Replay or weaken durable authority. Real Kubernetes/provider/metrics/alert/load-balancer/SQL and GitHub/Azure/OIDC/Sigstore/GHCR acceptance remains outstanding. **repository/local contract passed; live production acceptance pending**
## 70 API-server-observed HPA spec drift response

1. Stop the acceptance run if the v5 validator reports a missing server-observed HPA spec, canonical digest mismatch, external expectation mismatch, API receipt failure, or UID/generation/timestamp mismatch. Do not substitute the repository manifest or manifest-bundle digest.
2. Read the `coding-agent-api` HPA directly from the same Kubernetes API server identity already bound by the run. Project the exact approved fields and compare them with `runtimeHpaSpecAcceptance.serverObservedSpec`.
3. Determine whether the difference came from admission mutation, API defaulting, an emergency edit, GitOps reconciliation, or collection from the wrong cluster/object generation. Preserve the protected API-read receipt and audit evidence outside the low-sensitivity acceptance artifact.
4. Restore the approved object through the controlled deployment path, wait for a new observed generation and steady-state convergence, then restart the entire protected exercise with freshly supplied external expectations. Never patch evidence to match a drifted object.
5. Escalate repeated or unexplained mutation as a production security/configuration-integrity incident. Repository/local contract passed; live production acceptance pending.

## 71 Topology-spread eligible-domain drift response

Treat any API Deployment observation that omits or changes `nodeAffinityPolicy: Honor`, `nodeTaintsPolicy: Honor`, or `matchLabelKeys: [pod-template-hash]` on either zone or hostname spread constraint as a release-blocking scheduling drift. Also block if node taints/tolerations, node selector/affinity, zone labels, or the incoming Pod's `pod-template-hash` make the observed eligible-domain set different from the approved two-zone/two-node model.

Response procedure:

1. Stop rollout promotion and preserve the API-server Deployment/ReplicaSet/Pod observations plus protected receipts; do not patch the live object interactively.
2. Compare the admitted constraints with `deploy/kubernetes/api-deployment.yaml` and `deploy/kubernetes/api-failure-domain-availability-policy.json` version 6.
3. Inventory node UIDs, zone-label digests, taint digests, and Pod toleration digests through the protected low-sensitivity evidence path. Never place raw node names, credentials, kubeconfigs, or audit payloads in repository evidence.
4. If an untolerated tainted node was counted as capacity, restore the approved `Honor` semantics and rerun second-domain-unavailable plus rolling-update exercises. A Pending replacement is the required fail-closed outcome when no second eligible domain exists.
5. Re-run `python3 tools/ci/validate_api_failure_domain_availability_policy.py .`, the Kubernetes production contract, mutation tests, text hygiene, Replay scan, and the direct/transitive NuGet vulnerability audit before considering promotion.

A passing repository Gate cannot prove API admission or scheduler behavior. **repository/local contract passed; live production acceptance pending**

## Dependency Review duplicate-member canary (Round 273)

When validating a workflow change or investigating an unexpected clean license result, include a protected negative fixture whose `invalid-license-changes` JSON repeats one reviewed category: the first occurrence is populated and the second is empty. Run the guard independently for `unlicensed`, `unresolved`, and `forbidden`. Every run must fail with the generic duplicate-member error, must not print the canary package/member content, and must make the aggregate `Repository production gate` fail for the pull request.

Treat any accepted duplicate member, missing output, action error, unavailable snapshot, or unexpected aggregate result as a release blocker. Retain the immutable workflow commit, run URL, check identities, and redacted output. This repository canary procedure does not replace execution on the protected GitHub repository. **repository/local contract passed; live production acceptance pending**

## Dependency Review consumer isolation operations (2026-09-02, Round 274)

Treat `dependency-review` as an untrusted-output producer and `dependency-license-admission` as its isolated fail-closed consumer. Do not merge these jobs, add any action or checkout to the consumer, grant it permissions, change its `needs`/success condition, use PATH-resolved tools, or enable Bash/Python startup customization. During live canaries retain both job conclusions and the aggregate conclusion. A producer failure followed by a skipped consumer must still fail the aggregate. **repository/local contract passed; live production acceptance pending**

## Dependabot policy drift response (2026-09-02, Round 275)

Treat any `GitHub Dependabot contract failed` result as a release blocker. Do not normalize or bypass differences by adding an ignore, allow, group, private registry, target branch, vendoring flag, insecure external-code execution, expression, YAML anchor, comment, or alternate scalar spelling. Compare `.github/dependabot.yml` with the reviewed three-ecosystem policy, identify who requested the change, and require a security/supply-chain review before changing both the config and its exact validator authority.

For a legitimate dependency update, preserve immutable GitHub Action commit pins and all existing exact workflow hashes until the new upstream commit has been reviewed and the repository contracts are deliberately updated. Re-run the Dependabot mutation suite, release bridge, C# repository contract, GitHub workflow lint, full Python/.NET Gates, Replay scan, and fresh direct/transitive NuGet vulnerability audit. In the protected repository, separately confirm that all three schedules, labels, PR limits, token permissions, and ruleset requirements behave as intended; repository validation does not prove the GitHub service-side configuration. **repository/local contract passed; live production acceptance pending**
## Dependabot rebase drift response (2026-09-02, Round 276)

Treat removal or alteration of any `rebase-strategy: disabled` entry as a release-blocking supply-chain policy change. Do not accept an omitted value on the assumption that GitHub defaults are stable, and do not substitute `auto`. Restore the exact canonical policy or obtain an explicit security review that updates the validator, mutations, C# digest mirror, release evidence, and operational controls together. Before reviewing a newly opened dependency pull request, record its exact head SHA and require stale approvals to be dismissed when that SHA changes.

The repository setting stops normal Dependabot automatic rebases for the three admitted ecosystems, but incident handling must account for GitHub's documented transition window: pull requests opened before rebasing was disabled may continue to be rebased until 30 days after opening. Also audit Dependabot comment-command use (`@dependabot rebase` and `@dependabot recreate`), human pushes, ruleset bypasses, and approval retention. Re-run the focused mutations, release bridge, C# mirror, workflow lint, full .NET/Python Gates, Replay scan, and fresh direct/transitive NuGet vulnerability audit. Live GitHub validation must prove ruleset enforcement, stale-approval dismissal, command authorization, and a negative canary that rejects a changed reviewed head. **repository/local contract passed; live production acceptance pending**
### Round 277 operator procedure: Dependabot seven-day cooldown

`.github/dependabot.yml` must contain exactly one `cooldown` mapping with exactly `default-days: 7` in each NuGet, GitHub Actions, and Docker update entry. Run `python tools/ci/validate_github_dependabot_contract.py .` before reviewing or releasing any change. Missing, zero, platform-default three-day, scalar, duplicate, ecosystem-asymmetric, semver-override, or unknown cooldown fields are policy drift and must fail closed; do not bypass the release gate or edit the validator digest independently.

This cooldown applies to routine version-update proposals, not Dependabot security updates. During an urgent non-security upgrade, retain the seven-day authority unless the production change process records the upstream identity, package digest, reason, approvals, isolated validation, rollback, and live GitHub run evidence. A manual Dependabot check can alter proposal timing but must not silently rewrite the canonical policy. Monitor observed publication-to-proposal latency because weekly scheduling can extend the effective delay beyond seven days. **repository/local contract passed; live production acceptance pending**

## Dependabot security-review label parity operations (2026-09-02, Round 278)

The canonical Dependabot policy requires `security-review` on NuGet, GitHub Actions, and Docker pull requests. GitHub documents that custom [`labels`](https://docs.github.com/en/code-security/reference/supply-chain-security/dependabot-options-reference#labels--) replace default labels and silently ignores a configured label that is absent from the repository. Before enabling the live schedule, operators must create and protect the exact lowercase `security-review` label, retain its repository API identity, and run one controlled Dependabot pull-request canary per ecosystem. Each canary must retain the repository/default-branch identity, package ecosystem, pull-request number and immutable head SHA, Dependabot actor identity, observed labels, workflow conclusions, reviewer decision, and cleanup result.

A missing label, case variant, unexpected default-label fallback, partial ecosystem coverage, or label removal is a release blocker. The label is routing metadata, not approval authority: CODEOWNERS, rulesets, required checks, exact reviewed-head binding, and merge-queue enforcement remain mandatory. **repository/local contract passed; live production acceptance pending**

### Round 279 operator procedure: repository-wide warnings-as-errors authority

Before restore, build, test, publish, or release, run `python tools/ci/validate_nuget_restore_boundary.py .`. `Directory.Build.props` must contain exactly one unconditional `TreatWarningsAsErrors=true` and exactly one unconditional `MSBuildTreatWarningsAsErrors=true`; do not condition either property on configuration or CI state. The validator uses case-insensitive XML local-name matching and rejects first-party project, props, or targets files that shadow those authorities or introduce `NoWarn`, `WarningsNotAsErrors`, `MSBuildWarningsNotAsErrors`, or `MSBuildWarningsAsMessages`. It also rejects command-line warning-policy overrides or downgrade switches on every statically discovered `dotnet restore/build/test/publish/pack/run/format/msbuild` command, including `/p:`, `--property:`, `warnnotaserror`, `warnasmessage`, and `nowarn` variants. Keep `NU1900` through `NU1905` in `WarningsAsErrors` and retain the direct/transitive NuGet vulnerability audit.

For incident verification, inject a temporary compiler warning and prove ordinary `dotnet build --no-restore` and `dotnet publish --no-restore` fail without an explicit `-warnaserror` switch; remove the canary before the positive Gate. Then run the focused mutation suite, production C# contract, full Release build, format verification, Unit/Integration/Python suites, Replay preflight, lock-file byte continuity, and fresh isolated NuGet audit. Repository proof does not replace execution on the real GitHub runner and production container build path. **repository/local contract passed; live production acceptance pending**

## Repository-wide NuGet locked-restore authority (2026-09-02, Round 280)

`Directory.Build.props` now unconditionally fixes both `RestorePackagesWithLockFile=true` and `RestoreLockedMode=true`. Explicit CI, release, and Docker restores retain `--locked-mode` as defense in depth, while IDE restores, implicit restores, and plain `dotnet restore` invocations now fail instead of silently re-resolving a dependency graph that disagrees with a committed `packages.lock.json`. A .NET SDK 10.0.302 negative canary created a consistent lock file, changed a direct package version, omitted `--locked-mode`, and confirmed that the repository authority rejected the drift with `NU1004`.

The fail-closed restore-boundary validator requires each lock authority once, with canonical casing, an unconditional `PropertyGroup`, an unconditional property node, and value `true`. It rejects any redeclaration in first-party `.csproj`, `.props`, or `.targets` files under `src/`, `tests/`, or `tools/`. It also rejects `/p:`, `-p:`, and `--property:` overrides of either property in every scanned `dotnet restore/build/test/publish/pack/run/format/msbuild` command, including same-value overrides, so invocation sites cannot become competing authorities. Dependency updates must continue to submit reviewed project changes and all affected committed lock files together; force evaluation is not a production release path. This repository contract does not prove live GitHub runner behavior, NuGet availability, malicious-source resistance, signer-certificate rotation, or published-image execution. The Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## 16.29 NuGet direct declaration-to-lock admission (2026-09-02, Round 281)

Before restore, run `python tools/ci/validate_nuget_restore_boundary.py .`. In addition to source, signer, audit, fresh-cache, warning, and locked-restore controls, the gate admits a dependency change only when every solution-project PackageReference is an unconditional literal stable numeric version and every adjacent lock framework contains the same case-exact direct package set. The lock record must remain `type: Direct`, `requested: [version, )`, and `resolved: version`; extra, missing, case-drifted, or malformed records are terminal failures. Do not use floating/range/property-driven versions, conditional package references, Update/Remove/VersionOverride, child `<Version>`, shared props injection, PackageVersion, GlobalPackageReference, PackageDownload, or Central Package Management without a new reviewed migration contract.

A repository-external Central Package Management canary using SDK 10.0.302 failed closed with NU1004 because centralization reclassifies dependencies in committed lock files. The repository was therefore not migrated and all 23 lock files remain byte-continuous. For a legitimate dependency update, change the owning project declaration, regenerate the affected lock file outside production execution, review both the direct request and transitive diff, then rerun locked restore plus direct/transitive vulnerability audit. Do not use `--force-evaluate` in a production Gate. Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## 16.30 Repository text semantic-integrity response (2026-09-02, Round 282)

Run `python tools/ci/validate_repository_text_hygiene.py .` before restore, build, test, publication, or evidence sealing. A TAB, non-newline ASCII control byte, unresolved replay-template sentinel, BOM, NUL, CR, invalid UTF-8, oversized candidate, link/junction, or unstable file identity is a terminal repository-input failure. Do not auto-rewrite the file in a production Gate: retain the failed log, repair the reviewed source, rerun the mutation tests, and then rerun the full hygiene/replay/release chain.

When the Gate reports a hidden byte, inspect the file as bytes rather than trusting rendered Markdown. Confirm all five production documents carry the exact Replay tuple, then run the C# production workflow mirror. This contract prevents malformed local source from entering evidence; it does not validate live publication or runtime systems. Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. **repository/local contract passed; live production acceptance pending**

## 55 Bounded inbound HTTP header envelope

The canonical limits are request line `8192` bytes, aggregate HTTP/1 headers `16384` bytes, at most `64` headers, and HTTP/2 decoded header field block `16384` bytes. Treat any ConfigMap, application setting, ingress, gateway, service mesh, or load-balancer value that is looser than the Kestrel envelope as a release blocker. Role and workload overrides are forbidden.

For incident validation, send one normal authenticated request and bounded synthetic over-limit probes. HTTP/1 request-line overflow must fail with 414 and header count/size overflow with 431 before controller or health endpoint execution. Do not include credentials, cookies, tenant IDs, request paths, or rejected header values in evidence. A proxy-generated response is not Pod proof; retain separate external and direct-Pod evidence with timestamps and immutable deployment identity.

Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**

## 56 HTTP/2 decoder memory envelope

The canonical inbound values are `Http2HeaderTableSize=0` and `Http2MaxFrameSize=16384`. Treat an application, shared ConfigMap, ingress, gateway or service-mesh value that enables a larger dynamic table or frame payload as a release blocker. Role/workload overrides remain forbidden.

For incident checks, compare direct-Pod and full-edge SETTINGS, then use only an approved bounded non-production malformed-frame probe. Kestrel must advertise header-table size zero and close a peer that declares a 16385-byte frame with HTTP/2 `FRAME_SIZE_ERROR`. Preserve only timestamps and immutable deployment/edge digests; do not retain request headers, credentials, client addresses or frame payloads.

This signal does not establish rapid-reset protection or capacity. Missing SETTINGS evidence, a surviving oversized-frame connection, telemetry silence or proxy-only proof is `not accepted`, never success. The Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**

## Kestrel request/response application-pipe backpressure (2026-09-03, Round 292)

The canonical Kestrel thresholds are request buffer `131072` bytes and response buffer `65536` bytes. Treat a missing, unlimited, reordered, overridden, or drifted application/ConfigMap value as a release blocker. The request buffer must be at least the configured request-line and aggregate-header ceilings; it need not contain the entire request body because body handling remains streaming and separately limited.

During incident review, compare the effective Kestrel options on public, management, and operator listeners and retain only immutable workload/configuration digests. Do not infer these values from an ingress rejection or client write latency. A passing options mirror proves neither kernel socket memory nor ingress, gateway, service-mesh, load-balancer, client, or downstream response buffering. Validate those layers independently in the protected target. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**

## 57 Kestrel minimum response data-rate incident response（2026-09-03，Round 293）

Production 将 `AgentHttpTransport:MinResponseDataRateBytesPerSecond=1024` 与 `MinResponseDataRateGracePeriodSeconds=10` 显式映射到 `KestrelServerLimits.MinResponseDataRate`。该计时器只在 Kestrel 存在未完成的 response write 时运行；每次 write 的允许时间是 grace period 与 `bytes/rate` 中较大者。HTTP/2 connection/stream flow-control 阻塞输出时也属于 pending write。没有 pending write 的 SSE 空闲期不计时，因此 `/api/jobs/{id}/events` 的约 10 秒 heartbeat 不需要也不得使用 `IHttpMinResponseDataRateFeature` 放宽生产合同。

告警或现场出现 slow-reader、response write timeout、HTTP/2 flow-control stall、SSE reconnect storm 时：先按 Pod/协议/route template 关联 Kestrel connection 与 request duration 指标、活动 SSE 数、文件描述符和 ingress upstream 状态；不得记录 API key、Job ID、cursor、header 或 payload。确认客户端是否停止读取、edge 是否积压、HTTP/2 window 是否被耗尽，并检查每次断连后 SSE permit 和 active gauge 是否释放。不要通过设为 `null`、零或给 SSE 添加 per-request 例外来止血；确需调整必须同时更新 typed production contract、shared ConfigMap、role/workload shadow rejection、target acceptance 证据和容量测试。

该设置只证明 Kestrel application-write/flow-control 边界。真实 kernel socket buffer、Ingress/gateway/service mesh/LB、下游读取速度、TLS/ALPN、跨 Pod reconnect 和端到端吞吐仍需现场故障注入。阶段结论保持 `productionAccepted=false`；`repository/local contract passed; live production acceptance pending`。

## Kestrel 安全敏感服务器选项事故处置（2026-09-03，Round 296）

Production 的 canonical 值为 `AgentHttpTransport__AllowResponseHeaderCompression=false`、`AgentHttpTransport__AllowSynchronousIo=false`、`AgentHttpTransport__AllowHostHeaderOverride=false`、`AgentHttpTransport__AllowAlternateSchemes=false`。它们是 Kestrel server-wide 行为，对 public、management 与 operator listener 同时生效；shared ConfigMap 是 Kubernetes 唯一 authority，role ConfigMap 或 workload env shadow 均为发布阻断。

出现 header compression 侧信道告警、线程池阻塞、absolute-form authority/Host 不一致或异常 scheme 时，不得通过把任何值改成 `true` 止血。先保留不可变 release/workload/configuration digest，比较应用实际 `IOptions<KestrelServerOptions>`、Pod shared ConfigMap 和 edge 配置；不得保存 credential、完整 header、request target、client address 或 payload。随后分别验证：应用 response-header compression 仍关闭；同步 request/response I/O 仍被拒绝；authority 与 Host 不一致不会静默覆盖；非 HTTP(S) absolute-form scheme 被拒绝。Ingress、gateway、mesh、CDN、LB 和企业代理可能独立压缩、重写 authority 或接受其他 scheme，必须逐 hop 单独取证，不能用应用 options mirror 替代。

若第三方中间件依赖同步 I/O，应修改或隔离该组件，而不是放宽全局 Kestrel 开关。若业务确需不同 authority/scheme 语义，必须建立独立 listener、威胁模型、AllowedHosts/forwarded-header 边界和真实 wire 验收，不得在现有控制面上原地开启。Repository tests 与静态 Kubernetes Gate 只证明本地合同；`productionAccepted=false`，**repository/local contract passed; live production acceptance pending**。

## Kestrel HTTP/1 strict CRLF incident and acceptance procedure (2026-09-03)

The API executable must publish `Microsoft.AspNetCore.Server.Kestrel.DisableHttp1LineFeedTerminators=true`, and startup must set the same AppContext switch before creating the host builder. Treat a missing, false, late, or externally weakened value as a release blocker. Do not expose a configuration override for this process-wide parser boundary.

For target acceptance, retain two bounded and credential-free captures against the direct Pod listener: a canonical CRLF request must complete normally, while requests containing a bare LF in the request line or a header line must be rejected and the connection terminated without a successful application response. Repeat equivalent probes through each ingress/gateway/WAF/service-mesh/load-balancer path and compare outcomes. A proxy-only rejection does not prove the Pod parser, and a Pod-only rejection does not prove that front and back parsers agree. Never store cookies, authorization headers, tenant identifiers, query strings, or rejected header values in evidence.

A parser mismatch, successful bare-LF request, missing runtime option, timeout without bounded connection termination, or lack of immutable deployment identity is `not accepted`. The Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 298 operator check: ambient forwarded-header trust is forbidden (2026-09-03)

Before starting or rolling the API/Worker, verify that `ASPNETCORE_FORWARDEDHEADERS_ENABLED`, `DOTNET_FORWARDEDHEADERS_ENABLED`, and `ForwardedHeaders_Enabled` are absent or do not have the framework-enabling value `true` (case-insensitive) in process environment, appsettings, command-line arguments, ConfigMaps and workload `env`. The application intentionally fails before serving traffic if ambient enablement is observed. Do not work around the failure by changing the value or suppressing validation: remove the ambient configuration and, if forwarding is genuinely required, implement a reviewed explicit `UseForwardedHeaders` policy with exact trusted proxy/network ranges and validate it against the real edge.

The host also requires `KestrelServerOptions.DisableStringReuse=true`. Repository tests and the Kubernetes static contract verify these controls, but operators must still capture target ingress/gateway/LB header rewriting, proxy identity, hop count, TLS termination and spoofing-negative evidence. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 299 operations: AllowedHosts startup rejection (2026-09-03)

A Production process now exits before the service provider is built when `AllowedHosts` is absent, blank, parses to no entries, or contains `*`, `0.0.0.0`, or `[::]`. Treat the fixed `Production requires an explicit AllowedHosts allowlist without a top-level wildcard.` error as a deployment-contract failure. Correct the shared immutable ConfigMap or the approved deployment input; do not bypass the failure by changing environment, removing Host filtering, or introducing a role/workload override.

The startup allowlist is trimmed and frozen into read-only `HostFilteringOptions`. If a dynamic configuration source later drifts, health remains unhealthy while the effective middleware options retain the startup snapshot. During incident response, compare the approved ConfigMap, effective process configuration, ingress hosts, TLS SNI/SAN, and captured Host headers. Repository tests do not prove DNS-rebinding resistance or target ingress behavior; hostile-Host wire acceptance remains required. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 300 operations: empty Host rejection and opaque failure response (2026-09-03)

For every Production role, effective `HostFilteringOptions` must show the reviewed immutable `AllowedHosts` snapshot together with `AllowEmptyHosts=false` and `IncludeFailureMessage=false`. A request with no Host, an empty Host, or a Host outside the allowlist must stop at Host Filtering with `400 Bad Request`; the response must not contain the framework's default diagnostic body. Do not diagnose this by enabling `IncludeFailureMessage`, allowing empty Host, or widening the allowlist. Correlate only sanitized request metadata with the approved ingress host/SNI inventory and retain no credentials or raw production headers.

If a deployment unexpectedly accepts an empty or hostile Host, halt rollout and capture the release digest, effective options, shared ConfigMap digest, listener, ingress/gateway route, TLS termination point, HTTP version and hop topology. Test both direct listener and every real edge path, including HTTP/1 Host and HTTP/2/HTTP/3 `:authority`, without relying on an application options mirror as wire evidence. Repository middleware and WebApplicationFactory tests prove only the local contract. Replay tuple remains unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 301 operator SNI 运行边界（2026-09-03）

专用 operator TLS 端口要求 ClientHello SNI 精确匹配 `AgentOperatorListener:ServerCertificateDnsName`（DNS 比较不区分大小写）。缺失、空值、错误名称或追加后缀会在取得 TLS material lease 前被拒绝，服务端只返回固定认证失败，不记录或回显不可信 SNI。排障时若 operator mTLS 在 HTTP 之前失败，先确认 ingress/LB upstream TLS 配置显式发送 reviewed SNI，再检查证书链、client certificate 和 HTTP Host；不得通过放宽 SNI policy 或改为 wildcard 绕过问题。

SNI 与 HTTP Host Filtering 必须分别验收：SNI 证明连接访问 reviewed TLS identity，Host/`:authority` 证明解密后的请求 authority 在应用 allowlist 中，二者不要求字符串相等。repository/local tests 证明错误/缺失 SNI 不增加 active material lease；仍需在真实 ingress/LB 上捕获握手结果、SNI 配置、证书轮换和拒绝遥测。`productionAccepted=false`；**repository/local contract passed; live production acceptance pending**。

## Round 302 operator rejection telemetry（2026-09-03）

监控 `coding_agent.operator_listener.security_rejection{reason=...}`，允许值严格为 `connection_limit`、`server_name`、`client_certificate`。`connection_limit` 表示 operator endpoint 的独立 socket admission budget 饱和；`server_name` 表示 ClientHello SNI 在 TLS material lease 前被拒绝；`client_certificate` 表示 mTLS client certificate 缺失或未通过固定 trust/leaf policy。不要为该指标增加 SNI、Host、证书、IP、credential、路径或异常文本标签。

任一原因突增都应停止自动推广并保留 sanitized counter、时间窗口、部署 digest 和 collector 健康证据；随后分别检查容量、upstream SNI 和 client PKI。指标导出失败不是放宽安全边界的理由，应用拒绝语义不依赖 observer 成功。repository/local contract 只证明 instrument 和真实本地握手/容量路径；目标 collector、alert、Ingress/LB 与集群仍待验收。`productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 304 operations: bounded listener-alert notification delivery（2026-09-03）

Listener admission notifications must group only by `policy_id + alert_id + deployment_environment + cluster + namespace + workload`. Do not group by Pod, instance, replica, node, SNI, remote/client IP, tenant, credential, certificate identity/fingerprint, connection ID, exception, or message. If a backend adapter exposes any such label in incident identity, stop rollout, preserve the rendered rule/route digest, and repair the adapter rather than masking the cardinality or privacy failure downstream.

For the first firing and first resolved notifications, collect the alert-engine event timestamp, route attempt, receiver acknowledgement, stable incident identity, and rendered configuration digest. The initial delay is 30 seconds, group interval 300 seconds, repeat interval 14,400 seconds, and the first resolved receipt is due within 300 seconds. A same-reason burst should yield one initial incident notification; the three security reasons must yield three distinct incidents. The aggregate operator admission alert must not inhibit any reason-specific security alert, and reason-specific alerts must not inhibit one another.

During alert-engine or route failover, keep the same incident identity, prove cross-replica deduplication, and verify bounded retry/repeat behavior without dropping the initial firing or resolved transition. Missing or unverifiable delivery is `not-healthy`; do not use it to relax TLS, SNI, certificate, connection-limit, admission, or authorization controls. Real backend replicas, route credentials, receiver acknowledgements and target-cluster synthetic faults remain live acceptance. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

### 54.1 notification receiver security drill

1. 对 rendered route 执行离线配置校验并保存 digest；认证材料只能以 secret file/external secret reference 出现，证据仅记录 secret version identifier，严禁记录 credential value、Authorization/Cookie 或完整 webhook URL。
2. 在隔离测试 receiver 上依次注入未知 CA、hostname mismatch、跨 origin redirect、ambient proxy、非 allowlist scheme/host/port，确认全部 fail closed，旧的 last-known-good route 继续服务。不得用 `insecure_skip_verify`、明文 HTTP 或临时放宽 egress 作为恢复动作。
3. 注入超过 10 秒的 receiver timeout 与 acknowledgement 丢失，确认 retry 有界、incident identity 不变，并确认 receiver 对 ambiguous failure 后的 duplicate delivery 幂等或去重。acknowledgement 不得回显 request body。
4. 轮换 receiver credential，确认新 secret version 生效、旧版本撤销，日志、告警、config dump 和证据中均无 secret value。验证失败或通知不可确认时状态保持 `not-healthy`，通过独立健康路由升级。
5. 保留时间线、配置 digest、secret version identifier、目标 allowlist、TLS 证书链、receiver acknowledgement、重复投递计数、reload 结果、owner/approver 与清理证据。repository mutation 不能替代真实 receiver/egress/PKI/secret-store 演练。

### notification receiver DNS/SSRF drill（2026-09-03，Round 306）

1. Render the reviewed notification hostname, scheme, port, resolver identity/configuration digest, and address allowlist without rendering credentials.
2. Return an approved IPv4/IPv6 address set and prove the adapter dials a validated address directly, keeps the reviewed hostname for SNI and HTTP Host, and records the **connected peer address** match.
3. Return a mixed approved/unapproved answer set. The required result is to **reject the entire mixed answer set**; selecting only approved answers is a contract failure.
4. Change the DNS answer between validation and connection, inject a second-resolution path, or make the connected peer differ from the validated address. No notification body may be sent and the route must be `not-healthy`.
5. Exercise IPv4 and IPv6 loopback, link-local, non-reviewed non-global, and cloud metadata targets. All remain blocked; IP literals require explicit address allowlisting and cannot bypass hostname review.
6. Exercise stale-answer, direct-IP, ambient-proxy, and unchecked pooled-connection fallbacks. Each must fail closed. A same-origin redirect that opens a new connection must repeat resolution and full-answer validation.
7. Remove resolver or egress-validation evidence. The route remains `not-healthy`; Kubernetes NetworkPolicy manifest inspection alone is not proof that the deployed CNI enforced the egress decision.

Record the synthetic fault timeline, all DNS answers, allowlist decision, selected validated address, connected peer match, TLS hostname binding, route health transition, and proof that no payload left on rejection. Do not record credentials, webhook URLs, authorization headers, cookies, or secret values.

### notification receiver authenticity/replay drill（2026-09-04，Round 307）

1. Render only the reviewed `rfc9421-hmac-sha256/v1` profile, receiver identity, signing key ID/version, covered-component list, freshness limits, and cache retention values. Never render the HMAC key or transport credential.
2. Send a valid POST with `application/json`, RFC 9530 `Content-Digest`, RFC 9421 `Signature-Input`/`Signature`, tag `coding-agent-notification/v1`, and covered method, authority, path, query, content type, digest, and delivery ID. Prove verification occurs on exact body bytes before JSON parsing or processing.
3. Mutate the body, method, authority, path, query, content type, digest, delivery ID, key ID, algorithm, or tag after signing. Also inject missing or ambiguous multiple signatures. Every case must be rejected before processing; there is no unsigned fallback.
4. Exercise missing, expired, and future-dated `created`/`expires` values and clock skew beyond 30 seconds. Reuse an already accepted nonce inside the 360-second replay window. All attempts fail closed and the notification route is `not-healthy`.
5. Inject an ambiguous acknowledgement loss. The retry must preserve the opaque logical delivery ID but use a fresh signature nonce and freshness window. Reusing the captured signature or nonce is a replay failure.
6. Resend the same delivery identifier and exact content digest with a fresh valid signature. The receiver must acknowledge without reprocessing. Then send the **same delivery identifier with a different digest**; it must be rejected and must not overwrite the idempotency record.
7. Make the verifier clock, signing-key lookup, replay cache, or idempotency store unavailable. No payload may be processed and no healthy receipt may be emitted. Capture low-cardinality failure reason, adapter/receiver versions, key ID/version, freshness window, delivery ID hash, content digest, nonce result, and durable idempotency result without secret values.
8. Repeat during signing-key rotation, alert-engine replica failover, notification-route failover, and receiver restart. A legitimate ambiguous retry uses a **fresh signature nonce**, while stable delivery identity and same-digest idempotency survive the failover boundary.

Passing repository validation or a mocked verifier does not prove live signer/receiver behavior. Production acceptance still requires real secret-store rotation, synchronized clocks, durable replay/idempotency state, multi-replica failover, captured-message replay, tampering, dependency outage, and recovery evidence. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

### notification signing-key rotation/revocation drill（2026-09-04，Round 308）

1. Record the signer/receiver build digests, owner/approver, active versioned key ID, exact external-secret version identifier, static algorithm mapping, replay retention, and proposed rotation timeline. Never copy key values, Authorization data, webhook credentials, or payloads into logs, metrics, tickets, or evidence.
2. Offline-validate a key set containing exactly one active key and one new verification key. Install the new verifier before switching the signer. Prove the receiver accepts a valid in-flight message from the old key during the bounded 360-second overlap while every new signature after activation uses only the new active key.
3. Attempt signing with the retiring key after activation and verification with it after overlap. Both must be rejected. Confirm at most two verification keys are accepted and that a message with multiple candidate signatures still fails the Round 307 ambiguity rule.
4. Submit unknown, unversioned, algorithm-confusing, URI-shaped, and rollback key IDs. Each must be rejected without DNS, HTTP, JWKS, secret-store, or other request-driven remote key discovery. Confirm the key ID binds one exact secret version and cannot select the signature algorithm.
5. Exercise emergency revocation during overlap. The revoked key is rejected immediately, the overlap is bypassed, and no new signing occurs with it. Preserve the revocation generation, monotonic secret-version evidence, transition time, low-cardinality outcome, and proof that no key value was emitted.
6. Load an invalid non-revocation key set. The signer and verifier retain the last-known-good set and expose the rejected reload. Then make revocation state unavailable or fail a revocation reload: signing must stop, route health becomes `not-healthy`, and operators are paged through the independent route; last-known-good must not mask uncertain revocation.
7. Recover by restoring an authenticated, monotonic revocation/key-set snapshot, validating it offline, installing verifier state, and only then resuming active-key signing. Repeat across alert-engine failover, notification-route failover, receiver restart, and signer restart.
8. Retain the key-ID/secret-version inventory without values, active/retiring transition timeline, overlap calculation, active-only signing proof, post-overlap rejection, emergency-revocation result, no-remote-discovery capture, reload/rollback disposition, route-health transitions, and cleanup evidence.

A repository validator or mocked key store is not live acceptance. Real external-secret versioning, signer/receiver rollout, emergency revocation, multi-replica propagation, clock behavior, network capture, and recovery must still be proven in the protected environment. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
### notification signing-key custody/runtime exposure drill（2026-09-04，Round 309）

1. Bind the signer to one reviewed workload identity and one exact immutable secret version. Prove exact-version get-only authorization; attempts to list, watch, enumerate, read unrelated secrets, use an unversioned URI, or fall back to a latest alias must be denied. The receiver verifier and transport credential identities must not receive signer-secret access.
2. Prove the key is absent from environment variables, command lines, ConfigMaps, source/repository files, images, persistent caches, sidecars, init containers, and unrelated processes. Only the signer process may hold key material, with a maximum 300-second in-memory lease.
3. Exercise lease expiry, normal rotation, emergency revocation, process shutdown, and crash restart. Retired material must be discarded and unusable after the corresponding boundary; a captured old process or stale cache must not resume signing.
4. Disable or isolate core dumps, crash dumps, diagnostic dumps, debugger/profiler attachment, and plaintext swap/pagefile exposure for the signer. Verify backup, export, and replication paths outside the approved secret-store policy cannot copy the key. Never collect a dump containing the key as evidence.
5. Audit only key ID, exact secret version, operation, result, and bounded reason code. Scan logs, metrics, traces, tickets, dump indexes, and evidence for secret values, ciphertext, derived HMAC authenticators, payloads, and credentials; any occurrence fails acceptance.
6. Make the external store unavailable during a non-revocation reload. Only an unexpired known-non-revoked last-known-good key may remain usable, and health must be `not-healthy`. Expire the lease or make revocation state uncertain; signing must stop.
7. Break workload identity binding or authorization. `signerIdentityOrAuthorizationUncertainDisposition=stop-signing-and-not-healthy`; ambient credentials, broader roles, cached tokens for another identity, or transport credentials must not provide fallback.

Passing local mutation tests does not prove the live secret store, workload identity, node dump/swap controls, or process-memory lifecycle. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## notification signing-key generation/strength drill (Round 310)

1. In the approved secret-store or cryptographic-module boundary, generate a new immutable notification HMAC key version from the reviewed cryptographically secure random generator. Do not accept an operator password, passphrase, dictionary token, copied transport credential, caller-supplied arbitrary text, public/low-entropy input, or material derived from the retiring key. Retain generator identity/class and ceremony approval, never the key value.
2. Before activation, decode the stored `base64-rfc4648-canonical` value with a strict decoder and prove it is exactly 32 bytes / 256 bits. Negative canaries must cover empty and short values, non-canonical Base64, missing or excessive padding, embedded whitespace, alternate Base64 alphabets, invalid characters, and decoders that silently normalize input. Every negative case must be rejected before the key can sign and must set the route not healthy.
3. Prove independent generation for every immutable secret version and compare only protected registry identities, never exported key bytes, hashes, fingerprints, check values, or derived authenticators. Inject attempted reuse across versions, deployment environments, tenants, purposes, and the transport credential; each attempt must be rejected with `invalidWeakReusedOrUnverifiableKeyDisposition=reject-and-not-healthy`.
4. Capture metadata-only evidence with the exact allowlist `key_id`, `secret_version`, `algorithm`, `decoded_key_bits`, `generator_class`, `generation_result`, and `reason_code`. Scan logs, metrics, traces, evidence bundles, crash material, and operator output for forbidden key value, ciphertext, hash, fingerprint, check value, derived authenticator, payload, or credential content.
5. Exercise generator unavailability, unverifiable entropy-source identity, missing generation provenance, non-reuse registry unavailability, and a failed secret-store write. No fallback may create a local pseudo-random key, reuse the prior key, accept arbitrary text, weaken length/encoding checks, or continue signing. Preserve owner, independent approver, timestamps, exact secret version, rendered policy digest, rejection reason, health transition, recovery, and cleanup evidence.

Repository mutation tests prove only the closed policy and fail-closed validator. They do not prove a live CSPRNG/DRBG, secret-store or HSM boundary, protected non-reuse registry, operator ceremony, key import path, receiver, or production fault recovery. Keep `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

### notification signature-base canonicalization/intermediary rewrite drill

1. Capture the raw `Signature-Input` and `Signature` field values at the receiver without recording signature bytes or key material. Inject raw duplicate dictionary keys or parameters and prove rejection occurs before Structured Fields normalization; do not accept last-value-wins behavior.
2. Prove there is exactly one `coding-agent-notification` member in both dictionaries, the labels match exactly, the input member is an inner list, and the signature member is a byte sequence. Reject trailing input, unknown parameters, wrong parameter types, wrong `alg`/`tag`, or a parameter-order drift.
3. Mutate component order, duplicate an identifier, change a covered field name's case, add a component parameter, split a covered field into multiple instances, or make component resolution fail. Every mutation must be rejected and reported not healthy.
4. Prove `@signature-params` is the final ASCII signature-base line, lines use LF, and there is no trailing line separator. Never emit the HMAC, key material, or key-derived check values.
5. Sign only after final route selection and header materialization. Exercise an intermediary rewrite of authority, path, query serialization, content type, content digest, or delivery ID. The original signature must fail; if a reviewed gateway rewrites, it must verify then re-sign under a distinct key identity.
6. On raw duplicate dictionary keys or parameters, malformed fields, ambiguous labels, unresolved components, parser uncertainty, or an unverified rewrite, reject the request and mark the notification route not healthy. Repository/local contract success is not live receiver acceptance.

## Notification Content-Digest/bounded-body drill

Exercise the strict `rfc9530-rfc9651-sha256-strict-content-digest/v1` receiver with: raw duplicate dictionary keys/parameters, extra or unknown members, a parameterized member, non-canonical byte sequence, wrong decoded length, digest mismatch, trailing Structured Fields data, duplicate header occurrence, trailer-only/late digest, `Content-Encoding`, and known-length plus chunked bodies at 65535, 65536, and 65537 bytes.

Capture proof that the receiver hashes exact representation bytes after transfer-coding removal, never parses JSON or acknowledges before both digest and signature succeed, and rejects the 65537-byte case before unbounded allocation. Dependency, parser, body-limit, or verification uncertainty must become `reject-and-not-healthy`; do not classify the route healthy. This repository drill remains local evidence, not live production acceptance.

## Notification JSON/media-type/envelope drill

1. Capture the reviewed adapter, signer, receiver, JSON parser, and ingress/gateway build digests plus the exact `coding-agent-notification-envelope-json/v1` schema revision. Do not capture production payloads, credentials, signing keys, Authorization/Cookie headers, or full webhook URLs.
2. Prove one raw, parameter-free `Content-Type: application/json` field is covered by the signature. Inject duplicate fields, comma-combined values, casing/value drift, `charset` parameters, missing type, wildcard/suffix types, signed/received mismatch, and MIME-sniffable non-JSON bytes. Every case must reject before UTF-8/JSON processing.
3. After valid Digest and Signature, inject invalid UTF-8, UTF-8 BOM, comments, trailing commas, a second JSON value, non-whitespace trailing bytes, unescaped controls, duplicate object member names at the top level and nested depth, lone high/low surrogates, NaN/Infinity, leading-plus/leading-zero numbers, and string/number/boolean/null coercion. Record only bounded reason codes and health transitions.
4. Exercise exact boundaries: depth 2/3, tokens 24/25, members 11/12, single string 2,048/2,049 UTF-8 bytes, aggregate strings 4,096/4,097 bytes, and body 65,536/65,537 bytes. Both known Content-Length and chunked/unknown-length input must reject over-limit data before unbounded allocation.
5. Send the exact 11-field envelope, then remove each required field, add each unknown field, change every field type, violate severity/status enums, null a non-null field, use invalid/non-offset RFC 3339 timestamps, exceed each per-field byte cap, and use a non-HTTPS runbook URL. Test `ends_at=null` only where allowed.
6. Send a native Alertmanager webhook body containing `version`, `groupKey`, `truncatedAlerts`, `alerts`, labels, or annotations directly to the receiver; it must reject. Then prove the reviewed adapter validates its native input, emits only the exact envelope, and computes Content-Digest/signature after normalization.
7. For every malformed, ambiguous, duplicate object member names, schema-invalid, direct-native, or resource-limit case, prove `reject-and-not-healthy`, no acknowledgement, no processing, no payload echo, and no replay/idempotency state mutation. Restore health only after a valid independently generated request.

Passing repository mutations or a mock parser is insufficient. Retain live receiver, proxy-hop, memory-bound, state-store, failover, and recovery evidence. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 320 restricted-workspace materialization alert response

The authoritative alert contract is `deploy/observability/restricted-workspace-materialization-alert-policy.json`. First verify the OpenTelemetry pipeline heartbeat, collector/exporter queue and retry health, backend rule evaluation, and the independent notification route; do not interpret an absent materialization series as a healthy zero. Confirm that the backend still exposes the exact cumulative `mode`, `outcome`, and `reason` dimensions and the reviewed histogram boundaries before using a percentile.

For `outcome=failed`, stop new non-Git restricted-copy admissions on the affected worker pool, preserve the original exception and durable checkpoint, and inspect storage/CNI/CSI/SMB/NFS/overlay health without retrying an unknown materialization outcome. For `reparse-point`, `source-containment`, or `security-boundary`, preserve the low-sensitivity tuple and investigate the source trust boundary; never add path, file name, principal, exception, or message labels. For configured-limit rejections, distinguish an expected tenant/input rejection from fleet-wide pressure before changing a reviewed limit.

For duration or resource-shape alerts, filter to `outcome=completed,reason=none`, split `legacy` and `durable`, and compare p99 against the exact bucket layout. `bytes_completed` records only bytes copied before the terminal outcome and cannot prove source size, marker publication, checkpoint settlement, cleanup, or safe replay. Keep `ManualRecovery` and the original failure authoritative, reconcile durable custody, restore the injected condition, and retain backend query plus notification receipts. Run `python3 tools/ci/validate_restricted_workspace_materialization_observability_policy.py .` after any policy, metric, or workflow change. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 321 restricted-workspace materialization live acceptance response

The Restricted-workspace materialization live acceptance evidence contract requires `restricted-workspace-materialization-live-evidence.json`, its exact SHA-256 sidecar, and independently supplied external expectations. Treat any missing receipt, mapping drift, changed histogram boundary, unexpected attribute, silence over 180 seconds, unhealthy Collector/backend plane, unloaded rule, missing synthetic alert, missing notification, self-approval, or sensitive field as `not-healthy` and fail closed.

Operator sequence:

1. Stop acceptance and preserve the evidence directory byte-for-byte; do not patch the artifact or recalculate expectations from it.
2. Compare the externally approved policy, Collector configuration, backend rule-group, notification-route, source-commit, change, cluster, and Namespace bindings.
3. Check Collector internal telemetry independently from backend ingest/query freshness and rule-engine health.
4. Re-run all five alert synthetic scenarios, the metric-family silence scenario, and the alert-engine/route failure scenario; require the independent notification path.
5. Confirm no scenario changed workspace custody, markers, durable checkpoints, cleanup, `ManualRecovery`, or Replay state.
6. Rotate any accidentally exposed secret and discard the contaminated artifact; credentials, endpoints, headers, certificate material, paths, payloads, source code, exceptions, and free-form messages are forbidden.

Do not promote based on repository fixtures or unit tests. Until real collector/backend and notification evidence is independently approved: repository/local contract passed; live production acceptance pending.

## Restricted-workspace materialization live-evidence attestation provenance (Round 322)

Live materialization evidence is no longer accepted from a JSON file plus a local SHA-256 sidecar alone. The repository contract in `deploy/observability/restricted-workspace-materialization-live-attestation-policy.json` pins GitHub CLI 2.97.0 and its Linux AMD64 binary digest, requires a local Sigstore bundle, and binds the evidence subject digest to the expected repository, signer workflow, signer/source commit, source ref, predicate type, GitHub OIDC issuer, GitHub-hosted runner, and verified timestamp. The protected signer is `.github/workflows/attest-restricted-workspace-materialization-live-evidence.yml`; its only OIDC/attestation-writing job is bound to the `production-restricted-workspace-materialization-live-evidence` environment and immutable action commits.

Repository mode validates only this fail-closed contract. Live mode must supply exactly the evidence JSON, its exact-byte SHA-256 sidecar, and `restricted-workspace-materialization-live-evidence.attestation-bundle.json`; it executes the root-owned mode-0755 `/usr/local/bin/gh` through a checked file descriptor and rejects missing bundles, verifier drift, self-hosted provenance, identity/ref/digest drift, ambiguous results, malformed output, missing verified timestamps, warnings, or timeouts. Workflow-controlled predicate fields are not treated as independent identity evidence. The attested GitHub artifact is staging only and must be copied to approved immutable external retention for at least 365 days.

`productionAccepted=false`; repository/local contract passed; live production acceptance pending.
## GitHub Actions template-injection response and release hold (2026-09-04)

Before approving any image release, inspect the protected BuildKit verification and Trivy scan steps and run the repository validators, actionlint, and an all-severity Zizmor audit. Each GitHub Actions step output used by shell must be bound at step-level `env` to its reviewed producer and consumed only as a quoted shell variable. Immediately hold release if a protected `run` block contains `${{ steps.*.outputs.* }}`, if `BUILDKIT_CONTAINER`/`BUILDX_BUILDER` or the four Trivy subject variables are absent, rebound to another step/output, renamed, or unquoted, or if Zizmor reports `template-injection`. Do not add a Zizmor ignore, lower severity, or move the expression into another inline shell fragment. Repair the workflow and its fail-closed validator, add or update a mutation proving the unsafe form is rejected, rerun all three production validators and workflow linters, and retain the audit output in release evidence. Repository/local success does not replace live GitHub environment acceptance.

## Round 326 GitHub transient artifact cleanup incident response

当 `cleanup-event-archive-restore-staging` 或 `cleanup-llm-token-reservation-recovery-staging` 失败时，不得手工把校验放宽为 name/pattern 删除，也不得跳过 GET metadata binding。先记录 workflow run ID/attempt、source SHA、repository ID、artifact ID、upload digest 和失败阶段；对 404 区分“初始 GET 已不存在”与“metadata 校验后删除竞争”，两者都没有未授权删除。任何非 200 metadata、非 204 delete、redirect、代理/TLS 环境覆盖、超大/非 JSON/重复字段、ID/name/digest/URL/expired/size/run/commit/repository 漂移都按 fail-closed 安全事件处理。

恢复时使用只读 API 独立核对 artifact 元数据和审计日志；只有确认 artifact 精确属于该 run/attempt 与 source commit 后，才由受授权运维人员按组织变更流程删除。禁止复制 workflow token、禁止使用 PAT 替代 `${{ github.token }}`、禁止扩大到 `contents`/OIDC/attestation 权限。完成后重新运行 cleanup validator、GitHub Actions lint、mutation tests、NuGet direct/transitive vulnerability audit、Replay 与锁文件连续性 Gate。真实 GitHub 组织侧验收完成前结论保持 **repository/local contract passed; live production acceptance pending**。
## Round 327 CodeQL SAST 失败响应（2026-09-04）

`CodeQL security analysis` 是 `Repository production gate` 的必需上游。值班人员不得把 `failure`、`cancelled`、`skipped`、超时或 SARIF upload 权限错误改成 warning，也不得删除 `codeql-analysis` dependency、使用 `continue-on-error`、切换 autobuild、降低 query suite 或扩大 token 权限来恢复发布。先保留 run URL、run/attempt、source SHA、CodeQL init/analyze 日志、manual build 日志与 SARIF upload outcome；核对 job 权限仅为 `actions: read`、`contents: read`、`security-events: write`，再确认隔离 NuGet cache 为当前 run/attempt/job 创建且 locked restore 和 `--no-restore` build 都成功。

修复后必须运行 CodeQL validator/mutation tests、merge-queue contract、`.NET` `ProductionWorkflowContractTests`、GitHub Actions lint、NuGet direct/transitive vulnerability audit、23 个 lock-file 连续性与 Replay tuple Gate。现场还要在 GitHub Security/code scanning 页面确认该 commit 的结果存在且可查询，验证 branch protection/merge queue 实际要求 `Repository production gate`，并处理新增 alert；仅有本地 validator 绿色或 workflow YAML 正确不能解除发布冻结。若组织未启用所需 GitHub code-scanning 功能、SARIF 未落库、token policy 使上传跳过，或 required check 可被绕过，保持发布冻结和 `productionAccepted=false`。

## 2026-09-04 Round 330 CodeQL shell-startup incident check

For the `codeql-analysis` job, treat any missing `defaults.run.shell`, any shell other than `/usr/bin/bash --noprofile --norc -euo pipefail {0}`, any non-empty `BASH_ENV`/`ENV`, or any step-level shell override as a fail-closed production CI incident. Do not retry around the contract. Restore the reviewed exact job, run `python tools/ci/validate_github_codeql_contract.py .`, the CodeQL mutation tests, GitHub Actions lint, and the repository production Gate, then confirm the immutable workflow digest before re-enabling release decisions.

Live acceptance still requires a real GitHub-hosted CodeQL run, successful database construction, SARIF upload visible in the Security UI, enforced required-check policy, and retained alert/audit evidence. Replay tuple is unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## 2026-09-04 Round 331 restricted-workspace attestation shell-startup incident check

For the `attest-live-evidence` job, treat a missing or changed job-level `defaults.run.shell`, any value other than `/usr/bin/bash --noprofile --norc -euo pipefail {0}`, a missing or non-empty `BASH_ENV`/`ENV`, or any step-level `shell` override as a fail-closed provenance incident. Restore the reviewed workflow and matching policy digest, then run `python tools/ci/validate_restricted_workspace_materialization_live_attestation.py .`, its mutation tests, the .NET production workflow contract, GitHub Actions lint, and the full repository production Gate before allowing new evidence attestations.

Live acceptance still requires a protected GitHub-hosted run, enforced environment approvals, OIDC and artifact-attestation issuance, independent verification of the emitted bundle and subject digest, and approved immutable external retention. Replay tuple is unchanged. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## 2026-09-04 Round 332 production attestation Bash startup incident check

The `attest-event-archive-restore` and `attest-llm-token-reservation-recovery` jobs hold `id-token: write` and `attestations: write`. Treat any missing, duplicated, relocated, or weakened job-level `defaults.run.shell`, any value other than `/usr/bin/bash --noprofile --norc -euo pipefail {0}`, a missing or non-empty `BASH_ENV`/`ENV`, or any step-level `shell` declaration as a fail-closed provenance incident. Restore the reviewed job envelopes, then run `python tools/ci/validate_github_attestation_cli_contract.py .`, its mutation suite, GitHub Actions lint, ShellCheck, the production release Gate, and the direct/transitive NuGet vulnerability audit. Do not accept an attestation generated under an unreviewed startup environment. Repository validation does not prove live OIDC issuance, protected-environment approval, GitHub artifact custody, or GitHub attestation service behavior. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 333 runbook: production validation job Bash startup integrity (2026-09-04)

Before approving production CI evidence, confirm the `test-build-scan` job contains exactly one shell declaration and that it is the job-level `/usr/bin/bash --noprofile --norc -euo pipefail {0}` default. Confirm job-scope `BASH_ENV: ""` and `ENV: ""` occur exactly once, with no step-level shell or startup-variable override. Run:

```bash
python3 tools/ci/validate_production_validation_job_shell_contract.py .
python3 -m unittest tools.ci.tests.test_production_validation_job_shell_contract
python3 tools/ci/validate_nuget_restore_boundary.py .
```

Treat removal of `--noprofile`, `--norc`, `-u`, `pipefail`, either empty startup variable, the validator step, lint integration, or release-gate integration as a fail-closed incident. Do not attest or promote staged Event archive restore or LLM token reservation recovery artifacts from the affected run. Preserve the run URL, source SHA, run attempt, artifact IDs/digests, validator output, and a negative-canary failure for the incident record. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.
## Round 334 runbook: production release workflow Bash startup integrity (2026-09-04)

Before trusting any release evidence, verify that `quality-gate`, `publish`, `pushed-sandbox-production-gate`, `sign`, and `promote` each run on `ubuntu-24.04`, retain their reviewed timeout, and contain exactly one shell declaration: the job-level `/usr/bin/bash --noprofile --norc -euo pipefail {0}` default. Confirm `BASH_ENV: ""` and `ENV: ""` each occur exactly once at job scope and that no reviewed job contains a step-level `shell:` or `continue-on-error:`. Run:

```bash
python3 tools/ci/validate_release_workflow_shell_contract.py .
python3 -m unittest tools.ci.tests.test_release_workflow_shell_contract
python3 tools/ci/validate_release_production_gate.py .github/workflows/release-image.yml
```

Treat any missing job, changed runner or timeout, weakened shell option, non-empty startup variable, step override, reviewed run-step-count drift, or lint/release-gate integration drift as a fail-closed release incident. Block publishing, signing, and promotion; preserve the source SHA, run URL and attempt, job logs, candidate image digests, artifact IDs/digests, attestations, and the failing negative canary. Re-run GitHub Actions lint, ShellCheck, locked restore/build/tests, Kubernetes static checks, Replay scan, and direct/transitive NuGet vulnerability audit before resuming. Repository validation cannot prove GitHub-hosted runner behavior, protected-tag enforcement, GHCR custody, OIDC/Sigstore issuance, or live promotion. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 335：Developer-session 删除后置条件故障处置（2026-09-04）

默认 workspace cleanup 只有在 `WorkspaceTreeDeletion.DeleteAsync` 完成显式帧栈 post-order 删除，并在最多 5 秒内确认 quarantine 根路径不存在后，才能删除 processing custody 并记录 `coding_agent.developer_session_cleanup.reaper{outcome="deleted"}`。路径仍存在或探测返回 I/O/访问不确定状态时，删除器抛出 `IOException`；custody 必须回到 pending/exhausted 流程，`lastFailureCode` 为 `io-failure`，不得手工把记录改成成功。

排障步骤：

1. 先检查 cleanup health、pending/processing/exhausted 数量和 `retry`/`exhausted` 指标，不要直接删除 custody JSON。
2. 确认目标是 managed quarantine 的直接子目录，且根和父链没有 reparse point、mount 替换或 CSI remount。
3. 查找仍持有目录/文件句柄的 command、scanner、antivirus 或 sidecar；释放句柄后让有界 reaper 自动重试。
4. 若持续 `io-failure`，保留目录、custody、时间线和卷事件作为证据；不得使用 `Directory.Delete(..., recursive: true)`、shell `rm -rf` 或绕过 custody 的人工删除来伪造成功。
5. 在 Windows、目标 CSI/NFS/Azure Files/EFS 驱动上分别做 pending-delete、重启、Pod eviction 和双 reaper 竞争验收。

Microsoft API references: https://learn.microsoft.com/dotnet/api/system.io.directory.delete and https://learn.microsoft.com/dotnet/api/system.io.directory.enumeratefilesystementries. Windows delayed-removal reference: https://github.com/dotnet/runtime/issues/29973. Repository validation does not replace live storage acceptance. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Round 336：Restricted-copy workspace 删除未结算处置（2026-09-04）

Checkpoint-managed restricted-copy workspace 只有在 `WorkspaceTreeDeletion.DeleteAsync` 完成显式帧栈删除并证明根路径不存在后，才能从 `CleanupPending` 转为 `Cleaned`。若调用返回 `IOException`、`UnauthorizedAccessException` 或取消，先确认 checkpoint 仍保留 `WorkspaceCleanupIntent/Delete`，不得手工调用 recursive delete、删除 checkpoint，或直接篡改为 `Cleaned`。

处置步骤：

1. 保存 job/run/attempt、workspace ID、generation、lease owner、fencing token、checkpoint 状态和固定 cleanup intent；日志与工单中不要复制工作区内容或凭据。
2. 核对 cleanup 根仍是受管 workspace root 的直接子目录，marker 与 checkpoint identity 一致，父链和根没有 reparse point、mount 替换或路径重定向。
3. 检查仍持有句柄的 Agent command、scanner、antivirus/EDR、sidecar 或卷驱动；在释放竞争句柄后，由持有当前 fencing lease 的正常 finalization 路径重试。
4. 删除器抛错或被取消时，`CleanupPending` 是正确的 fail-closed 状态。若状态被提前写成 `Cleaned` 而根仍存在，立即停止 rollout，保留存储与 checkpoint 证据并进入 manual recovery。
5. 生产验收必须在每种目标存储上覆盖正常删除、open-handle、延迟 namespace removal、进程重启、Pod eviction、lease takeover 和双 worker 竞争；只有真实根路径消失且 durable 状态随后结算才算通过。

本地回归至少运行 `WorkspaceManagerTests` 与 `WorkspaceTreeDeletionTests`，随后执行 locked restore、Release build、完整 Unit/Integration/Python、Kubernetes static Gate、Replay 扫描和 NuGet direct/transitive vulnerability audit。现场存储故障注入未完成前保持 `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Verified tool archive cleanup incident response（Round 337）

当 actionlint、zizmor、ShellCheck 或 Trivy bootstrap 输出 `ArchiveCleanupError`、`cleanup could not remove`、`could not verify archive extraction destination absence` 或 `returned before the destination disappeared` 时，立即保持相关 CI/release job 失败：

1. 不得改用 raw `tar`/`unzip`、系统预装工具、`ignore_errors=True`、同名已有目录或跳过 SHA-256/expected-member 校验继续发布。
2. 记录 run/attempt、runner image、archive/extractor/installer digest、destination 的低敏路径、原始解包异常类型及清理异常类型；不要记录 token、完整环境、代理凭据或 secret-bearing URL。
3. 将 destination 视为不可信的部分解包目录。不要执行其中任何文件，也不要让后续步骤将其加入 `PATH`。保留 job 失败和审计证据；若运行环境仍存活，由授权人员在确认绝对路径属于该 run/attempt 的隔离 `${RUNNER_TEMP}` 后单独处置。
4. 只有在 `os.lstat` 或平台等价的 namespace probe 精确证明根路径缺失后，才可在新的 run/attempt 隔离目录中重新执行原始 checksum-pinned extractor。重试仍必须拒绝预存在 destination；不要通过覆盖或合并旧目录恢复。
5. 如果故障可重复，收集文件系统/EDR/容器卷类型、打开句柄和权限证据，按 runner/storage 事件升级。仓库单元测试中的模拟清理失败不是现场验收替代品。

正常损坏归档路径应删除 destination 并允许同路径重试；并发删除引发的顶层 `FileNotFoundError` 仅在后续 `os.lstat(destination)` 同样精确返回 `FileNotFoundError` 时视为幂等完成。任何清理异常、不可判定探测或“调用返回但根仍存在”都必须保持非零退出。阶段成熟度固定为 `productionAccepted=false`；**repository/local contract passed; live production acceptance pending**。

## 12.85 SQL cleanup 的单调总期限与延迟通知（Round342）

SQL mutation lease 的 `SqlCleanupTimeoutSeconds` 仍是 monitor、command-gate、release、session-dispose 共用的单一总 custody window；生产默认 15 秒、合法范围 1..120 秒均不变。计时从 cleanup 开始读取单调 timestamp，整个流程只创建一次同源定时器，不能按阶段重新计时。系统默认使用 `TimeProvider.System`；测试可注入同一时间源，不能把可控时间误记为真实 SQL 故障验收。

取消定时器的通知可能比实际期限晚。阶段入口、阶段完成（包括已完成 Task 的快速路径）、失败处理以及 dispatcher 实际调用 SQL provider 前，都要重新检查单调 elapsed budget。超期成功也不能回报“已安全结算”；超期故障保留原始异常，并以 `ProjectLockCleanupTimeoutException` 与原 phase 作为终态。若 command gate 已经成功取得但结算时发现过期，仍必须准确记录持有状态并释放 gate；不能因归类为 timeout 丢失 gate 所有权。

超期只授权既有 terminal best-effort abort，不授权后续 graceful release/dispose，不能说明 SQL authority 已回收锁或 session。独立 worker 的启动延迟不得绕过 provider 调用前的期限检查。这个改进不承诺硬实时唤醒：挂起的 OS/driver 调用、调度器停顿、定时器回调延迟与宿主故障仍需真实现场验证。

Round339 的 `releaseEntered` 观测超时只保留了测试等待失败，没有 dispose 的实际 phase，不能追溯断言它的精确原因。新确定性测试证明：早期 monitor/command-gate 可以耗尽同一个 window，根本不会进入 release；因此 release 专用 fixture 不应要求宿主调度必然在 200ms 内到达目标阶段。本轮把五个 phase-specific fixture 改为进入所需阶段后显式推进同一个 200ms 测试时钟，未延长生产窗口；原有真实时间 monitor/gate/同步阻塞 smoke tests 保留。

另有独立 red/green 证据：只注入时间源、不加单调期限检查时，15 个定向用例中 13 个失败；包括延迟通知下的超期完成、超期 dispatch 和累计窗口边界。原失败日志与 TRX 留档，修复后须重新跑定向和全量 Gate。NuGet direct/transitive audit、Replay tuple、fail-closed 和禁止人工删除 Git 锁的合同不变。

阶段结论仍为 `repository/local contract passed; live production acceptance pending`；真实 GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR 尚未全部验收。

### SQL disposal admission must close before cleanup scheduling (Round555)

The first `SqlServerProjectLockLease.DisposeAsync` call now publishes `Disposing` under the existing single-owner disposal lock, before publishing its shared completion task. New `EnsureActiveAsync` calls therefore cannot start command-gate or provider work while the dedicated cleanup worker has not started yet. An ownership check already waiting inside its probe must still pass the existing post-probe lifecycle check; a monitor already waiting for the command gate must not start a new probe after disposal admission closes. Repeated disposal callers continue to await the same task and terminal outcome.

Only logical admission moves to the caller. Physical monitor settlement, cancellation notification, command-gate custody, SQL release/dispose, terminal abort, and the existing total cleanup clock remain on the asynchronous cleanup path. This does not make cleanup complete when `DisposeAsync` returns, reset or extend any deadline, detach provider cleanup, or promise scheduler/driver hard-real-time behavior. An admission rejection is not a SQL release receipt. The historical Round543 combined monitor-probe/gate-release final-disposal timeout remains without a demonstrated causal repair.

Six deterministic regressions pause the first cleanup-worker timestamp rather than relying on a probabilistic scheduling race. Original source and the compiled late-state negative control fail all six; the candidate passes all 82 SQL lease tests. Those are local contracts, not live SQL/HA/DR acceptance. The 20 previously observed Windows OTLP issuer-delivery failures remain mandatory and unresolved: **repository/local contract NOT passed; live production acceptance pending**. NuGet direct/transitive vulnerability audit, all lockfiles, fail-closed behavior, and the Replay tuple remain required.

## 12.86 SQL cleanup rejection 的采集隔离（Round343）

`coding_agent.sql_project_lock.cleanup_dispatch.rejections` 改为 `ObservableCounter<long>`：cleanup 饱和路径仅对两个固定 phase 的进程累计计数执行原子递增，不调用 `Counter.Add`、observer、exporter 或后台工作队列。collection callback 读取累计值，不清零、不按 scrape 重置。meter/name/unit 与 `phase=release|session-dispose`、Cumulative temporality、120 秒 increase 告警和 180 秒 silence 失败策略均不变；部署策略中的 instrument kind 必须为 `observable-counter`。

只 catch measurement callback 的异常不够：同步阻塞的监听器不会抛异常，原先可使 dispatcher 的“容量已满”快速拒绝停住，连同 lease cleanup 的 terminal abort 一并停住。现在监听器只能阻塞其采集线程，不能占用 cleanup 的拒绝路径。计数器不为每次拒绝创建 Task、线程或队列，因此持续饱和也不引入无界 telemetry 积压。每次 collection 固定返回两个 phase（含初始零值）；无论有无 listener、listener 抛错、blocked scrape 或重复 collection，累计计数不会清零，亦不得解释为 SQL release receipt。

这不是对任意进程内代码或所有 instrumentation 生命周期的隔离承诺：首次静态初始化/InstrumentPublished、其他指标、宿主停顿与 exporter/backend 故障仍有独立风险。采集停住时必须触发 telemetry silence 告警，不能把没有增量或零值显示为健康；真实 OTLP 后端对同步到异步 instrument 的切换、进程重启和 cumulative reset 映射需现场验收。当前测试覆盖受控 `MeterListener` 阻塞、饱和恢复、terminal abort、并发拒绝和固定标签，不代表真实 SQL/OTLP 现场验收已完成。

fail-closed、SQL cleanup 总窗口、64 路容量、异常身份、禁止人工删除 Git 锁、NuGet direct/transitive audit 与 Replay tuple 均不改变。阶段结论仍为 `repository/local contract passed; live production acceptance pending`。

## 12.87 SSE 容量拒绝的指标采集隔离（Round344）

`coding_agent.job_events.streams.rejected` 使用单个无标签 `ObservableCounter<long>`，保留 `CodingAgent` / `1.0.0` meter、`{stream}` 单位和进程级 Cumulative 语义。已初始化 instrument 后，HTTP `OnRejected` 路径仅原子递增累计总数，不执行 measurement listener、collector 或 exporter callback，不按拒绝次数创建 Task、线程或队列。collection 仅读取累计值，不清零；重复采集不能当作新的 rejection delta 相加，断开重连不能丢掉无人采集期间的计数。指标不得添加 API key、credential、tenant、principal、job、cursor、connection 或异常标签。

本修复不改变授权、replica-wide SSE 并发预算、零排队、HTTP 429、`Retry-After` 或 ProblemDetails。容量拒绝仍为 `Job event stream capacity exhausted`，全局 fixed-window 拒绝仍为 `Request rate limit exceeded` 且不计入该容量指标；一个已占用 stream 关闭后 permit 仍须释放，其他凭据才能按同一共享预算进入。指标不是 permit 所有权或全局集群容量证明，跨副本统计必须按后端累计计数规则处理。

阻塞 measurement callback 不会抛异常，因此旧实现仅 catch 无法保证返回拒绝响应。真实本地 loopback Kestrel 的 HTTP/1.1 和 HTTP/2 blocked-observer 用例在修复前均停在等待 HTTP 响应处；throwing-observer 对照用例通过。修复保留四个用例不变，验证完整拒绝响应、普通查询和 stream permit 回收在 observer 未放行时仍可完成。另补无 listener、并发累计、重复采集、无动态标签和本地 OpenTelemetry SDK cumulative long-sum 导出测试。

边界仍包括首次静态初始化 / InstrumentPublished、其他指标、线程或进程停顿、真实 ingress / Collector / backend / OTLP 映射。采集缺失不能解释成“零拒绝且健康”；仪表种类切换、重启 reset、告警及通知链路需要现场验证。本地 Kestrel/SDK 并不代表生产边缘网络或后端已验收。SQL cleanup 的前轮合同、NuGet direct/transitive vulnerability audit、23 份锁、Replay tuple、fail-closed 与禁止人工删除生产 Git 锁均保持不变。

阶段结论仍为 `repository/local contract passed; live production acceptance pending`；真实 GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR 尚未全部验收。

## 12.88 SSE 关闭指标与许可释放隔离（Round345）

`coding_agent.job_events.streams.closed` 改为 `ObservableCounter<long>`，仅保留 `application_stopping`、`client_cancelled`、`error`、`job_missing`、`terminal` 五种固定 `outcome`，每次采集都返回五个进程累计值（包括零）。保留 `CodingAgent` / `1.0.0`、`{stream}` 和 Cumulative long-sum 语义；未知或空 outcome 不产生序列、不修改计数。禁止 credential、tenant、job、cursor、connection 或异常文本标签。

已初始化 instrument 后，关闭 recorder 只原子递增一个计数，不同步执行 measurement callback，不按关闭次数创建 Task、线程或队列。controller 的 finally 必须及时返回，外层 limiter 才能释放其拥有的许可；active gauge 已为零不代表许可已释放。关闭分类、原始业务异常、停止时 503、授权、共享容量、零队列与 limiter 所有权均保持不变，不以删除锁或扩大容量掩盖故障。

真实 loopback Kestrel HTTP/1.1 和 HTTP/2 回归分别覆盖客户端断连和 terminal 响应完成。测试客户端独占 handler、禁用响应 drain 以确定触发断连；修复前四个阻塞 observer 用例失败（许可未回收或响应未完成），四个抛错对照通过。早期 drain 时序污染的尝试单独保留，不当作纯生产缺陷证据；纠正后的八个用例在修复后不得改写。生命周期测试按采集前后精确差值验证唯一关闭原因，额外验证业务异常实例不被吞掉或替换；累计计数覆盖并发、断连重连、重复采集、未知标签和本地 OpenTelemetry SDK 导出。

采集只读、不清零，不把 cumulative 样本逐次相加；进程重启 reset、同步到 observable 映射、五个 outcome、采集静默与告警通知均须现场验证。静默不是健康，指标不是许可或 SQL 权威。首次静态初始化/InstrumentPublished、其他 callback、进程停顿及真实 ingress/Collector/backend 不在此次隔离承诺范围内。NuGet direct/transitive vulnerability audit、23 份锁文件、Replay tuple、fail-closed 与禁止人工删除生产 Git 锁保持不变。

阶段结论仍为 `repository/local contract passed; live production acceptance pending`，不宣称真实 GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR 已全部验收。
## 12.89 SSE 游标解析指标与请求许可隔离（Round346）

`coding_agent.job_events.cursor.resolutions` 使用 `ObservableCounter<long>`，保留 `CodingAgent` / `1.0.0`、`{request}` 和 Cumulative long-sum 语义。每次采集返回七个固定 `outcome` 的进程累计值，包括零值：`missing`、`after`、`last_event_id`、`matching_both`、`invalid_after`、`invalid_last_event_id`、`conflict`。未知或空 outcome 返回 false、不修改计数，不允许实际游标、job、credential、tenant、principal、连接或异常内容成为标签。

已初始化 instrument 后，cursor recorder 只原子递增一个固定计数，不同步调用 measurement listener，不为请求创建 Task、线程或队列。外层 limiter 在 controller 解析游标前已持有许可；此时 active stream gauge 仍可为零，存储也尚未读取。仅 catch listener 异常不能解除阻塞 listener，因此非法游标的 400 响应同样需要独立于 measurement callback 返回。不得通过扩大许可、放开排队、跳过游标校验或释放不属于 recorder 的许可来规避问题。

真实 loopback Kestrel HTTP/1.1、HTTP/2 用例覆盖七个解析结果的阻塞/抛错监听器：修复前 14 个 blocking response 用例超时，另 2 个 blocking permit 用例确认存储读取为零、active 为零但后续请求持续收到容量 429；16 个 throwing 对照通过。修复后保留经准入时序校正的同一组 32 个 HTTP 回归用例，验证完整响应和许可重新准入在 observer 未放行时完成。非法/冲突游标始终不访问存储；合法游标只读取后续事件，保留不变换、不缓存、Last-Event-ID Vary 等响应合同。新增并发累计、监听器重连、固定系列和真实本地 OpenTelemetry SDK 累计导出检查；原有 HTTP/分页/存储断言不删，指标断言改为只有预期 outcome 精确 +1。

测试中的独立 collector 可能先于 HTTP 请求进入 callback，因此不能用 observerEntered 代表主请求已取得许可。首次绿色专项的 3 个主请求 429 暴露了探测请求抢先准入的测试竞态；保留失败证据，并仅在测试工厂增加 MVC action-filter 准入信号，再发起许可探测。修正后的测试在独立归档源码副本上以旧 runtime 重跑 red，再与当前 runtime 的 green 比较；不增加生产容量、不放宽响应断言或等待上限，不把测试竞态作为生产缺陷。

Controller、授权和 owner 校验、canonical decimal 解析、重复 query/header 拒绝、来源冲突规则、replica-wide 并发预算、零队列、关闭原因以及 SQL/Git fail-closed 合同均不改变。游标指标不是授权证据、存储读取收据或许可所有权证明。累计采集不清零、不逐次求和；采集缺失不能显示为健康。

首次静态初始化/InstrumentPublished、其他指标 callback、进程停顿、真实 ingress、Collector/backend 的仪表映射、七个系列、重启 reset、静默告警及通知链路仍需单独验证。本地 Kestrel/SDK 不是现场验收。保持 NuGet direct/transitive vulnerability audit、23 份依赖锁、Replay tuple 以及禁止人工删除生产 Git 锁。阶段结论仍为 `repository/local contract passed; live production acceptance pending`。

## 12.90 Immediate developer cleanup 与持久交接的指标隔离（Round347）

`coding_agent.developer_session_cleanup.attempts` 和 `coding_agent.developer_session_cleanup.quarantined` 改为 `ObservableCounter<long>`，保留 `CodingAgent` / `1.0.0`、`{attempt}` / `{custody}`、Cumulative long-sum。前者只有字符串 `outcome=deleted|retry`；后者只有布尔类型 `renamed=false|true`，不是字符串。每次采集返回包括零值的两个固定系列。未知/空/动态 attempt outcome 返回 false，不修改任何系列；路径、session、异常、用户或凭据不成为标签。

instrument 初始化后，两个 recorder 仅对四个固定进程累计值进行原子更新，不同步运行 measurement callback，不创建任务、线程、队列或重试采集。原先 catch 只能隔离抛错，不能解除阻塞监听器。修改前五个阻塞清理回归超时，五个抛错对照通过：成功删除返回、重试后成功、重试到持久交接、rename 成功及保留原路径 custody 均被覆盖。相同生命周期用例要求 callback 未放行时完成清理；custody 场景还要求新 cleaner 实例依据持久记录恢复、删除合成 workspace 并清空 pending/processing。原有拒绝未知标签和抛错测试保留，并以显式采集与精确累计差值避免空测试。

路径/reparse 校验、工作区所有权、持久记录格式及写入顺序、rename fallback、锁、重试/取消与恢复合同不变。指标不是删除许可、持久化收据或可删除生产 Git 锁的依据。累计采集不清零，不逐次相加；进程重启 reset、静默告警、两个系列和布尔标签的 Collector/backend 映射仍需现场验证。

隔离仅针对这两项 measurement callback：reaper/custody-integrity 等其他指标、首次静态初始化/InstrumentPublished、日志 observer、I/O 阻塞和进程停顿不在此承诺范围。真实 GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR 验收尚未完成，本地回归和 SDK 导出不能替代现场证据。保留 NuGet direct/transitive vulnerability audit、23 份依赖锁和 Replay 合同；阶段判定须为 `repository/local contract passed; live production acceptance pending`，`productionAccepted=false`。

## 12.91 Reaper 与 custody integrity 的指标隔离（Round348）

`coding_agent.developer_session_cleanup.reaper` 与 `coding_agent.developer_session_cleanup.custody_integrity` 使用私有 ObservableCounter<long>，保留 CodingAgent/1.0.0、{outcome}/{record}、字符串 outcome 和累计 long-sum。reaper 的 39 个既有 outcome 及 custody 的 legacy-read/checksum-invalid/unsupported-schema 三个 outcome 均为固定系列，包括零值；未知、空及动态值被拒绝。42 个进程累计值仅由原子更新递增，采集只做 Volatile.Read，不清零、不动态建标签、不为操作创建 Task/线程/队列。

已初始化的 instrument 不在 ReapAsync/InspectAsync/持久记录校验路径同步执行 measurement callback。旧实现的 catch 只能隔离抛错，不能解除阻塞回调；正确 red 为 7 个 blocking 超时、7 个 throwing 对照通过。相同生命周期回归覆盖删除、重试、耗尽、损坏记录 disposition、legacy/checksum/schema 校验，要求后续候选完成、同一 cleaner 的 gate 可复用、新 cleaner 的 lease 与重试恢复在 observer 未放行时完成。无效 workspace 不进入 deleteTree；损坏记录仍计为 CorruptRecords 而不是普通 ExhaustedRecords。首次测试误用了这两个分类的断言，失败和修正记录保留。

记录格式、校验和、路径/reparse、所有权、fenced settlement、heartbeat/取消、retry/age budget、批次/cursor 及删除授权不变。指标不能证明持久化成功，不能授权删除或解除生产 Git 锁。三类 custody 分类为读取事件，不等同于唯一坏记录数量；重复读取会产生累计事件。

39/3 系列、累计 reset、Collector/backend 映射与静默告警仍需现场验证。首次静态初始化/InstrumentPublished、日志、I/O 阻塞、其他子系统指标和进程停顿不在本轮隔离范围。本地 SDK 导出不是真实生产验收。保留 NuGet direct/transitive vulnerability audit、23 份依赖锁和 Replay 合同；productionAccepted=false，repository/local contract passed; live production acceptance pending。

### Backend exception diagnostic boundary (round350, 2026-09-05)

Runner-generated backend failures no longer copy exception messages into `CommandResult.StandardError`. The allowlist emits `process-os-error` with an invariant signed 32-bit native error code, `process-io-error`, or `process-state-error`. This preserves a bounded operational reason without exposing dispatch-only executable paths, working directories, exception data, nested errors, or localized free-form messages. The formatter output is at most 96 characters; this is not a new cap on the complete command result or command-produced output.

Investigate native codes using the worker OS and deployment configuration through approved operator access. Do not restore raw `Exception.Message`, stack traces, physical paths, or dynamic metric labels to the result as a troubleshooting shortcut. The existing catch filter, status authority, process termination confirmation, output drain and cleanup/cancellation ownership contracts are unchanged. An unconfirmed process outcome still fails closed rather than receiving a terminal receipt.

Local regressions exercise real failed `Process.Start` calls and the real host identity provider/backend, including serialization of the returned result, plus oversized/throwing exception payloads and hostile numeric culture. They do not constitute SQL persistence, live Docker, or telemetry-backend acceptance and do not claim general redaction of command arguments, subprocess output, or other exception paths. `productionAccepted=false`; repository/local contract passed; live production acceptance pending.

### Cleanup admission and retained-work backpressure

Cleanup-capable commands share a **process-wide limit of 64** reservations, across runner instances. Admission uses an immediate non-queued check before process start. The fixed `process-cleanup-capacity-exhausted` reason means **not started / Rejected**; an already-cancelled request retains cancellation precedence. Reservations include active cleanup-capable commands and background owners retained after logical timeout. A transferred reservation is released only after **both cleanup and cancellation tasks settle**, including late faults; normal completion, pre-cancellation or start failure releases an unused reservation.

The maintenance commands without cleanup bypass this gate, including nested recovery commands, so saturation must not block its own cleanup. This is **not a cap on all processes**, output readers or orphaned processes. Unconfirmed process exit still fails closed without a terminal receipt; admission does not prove actual Docker removal, external reconciliation, or force-termination of uncooperative callbacks.

On capacity rejection, reduce new cleanup-capable dispatch and inspect cleanup failures/timeouts through authorized operations and exact resource identities. Do not mask uncooperative backends by blindly increasing the cap, busy retrying, repeatedly restarting workers, or deleting resources by prefix. A released slot proves local owner settlement only, not successful external deletion. No new telemetry outcome, dynamic label, dependency or Replay tuple is introduced.

Validation boundary: `repository/local contract passed; live production acceptance pending`; `productionAccepted=false`.

### Process settlement measurement callback isolation

The settlement instrument is a **collection-only observable counter** backed by **eight fixed process-lifetime totals**. Command execution only performs overflow-checked atomic increments; collection reads the totals with `Volatile.Read`. The instrument name, `{attempt}` unit, sole `outcome` dimension and eight reviewed outcomes are unchanged. All eight series are observable, **including zero-valued series**; repeated collection and replacement readers **never reset or increase totals**. The policy's `counter` kind denotes the same cumulative monotonic long-sum backend semantics, verified with the real local OpenTelemetry SDK rather than inferred from the instrument's class name.

After initialization, settlement **measurement callbacks cannot delay** confirmed process-exit handling, subsequent cleanup or cleanup-admission release: callbacks run only when a collector explicitly observes the instrument, not on the command's recording path. No telemetry queue, background dispatch task, timer or unbounded series is introduced. This boundary does not cover arbitrary **instrument publication/initialization**, a hostile exporter or overall collector health. Collection may still block or throw; telemetry silence remains `not-healthy`, never evidence that work or external cleanup succeeded.

These counters are **not a durable ledger**: process restart resets them, overflow rejects the increment rather than wrapping, and independent atomic reads do not form a transactional cross-outcome snapshot. Confirm exact OTLP/backend mapping, alerts and missing-telemetry behavior in the real environment. This local contract does not prove Docker resource removal or live telemetry acceptance. `repository/local contract passed; live production acceptance pending`; `productionAccepted=false`.

### Exceptional reconciliation observations

Exceptional or canceled reconciliation probes submit the existing unavailable outcome exactly once per probe; bounded admission may reject the observation. This covers synchronous exceptions, faulted tasks, null results, backend-local timeouts and cancellation. The fixed seven-outcome allowlist, sole `outcome` tag, attempt Counter and latency Histogram (milliseconds) remain unchanged; `failure` is not a valid reconciliation outcome. Successful recovery records a separate `completed` observation, not a second observation for the failed probe.

Non-cancellation exceptions retain the original bounded three-probe path to manual recovery, `reconciliation-threw` code and original inner exception. Cancellation still propagates without retry or manual-recovery mutation. The unavailable series cannot distinguish caller cancellation or worker shutdown from backend unavailability. Correlate the existing warning with shutdown, cancellation and authorized durable-state evidence before taking action; it does not imply command failure or successful external cleanup. These observations never grant redispatch or deletion authority.

Local regressions exercise real executor exception/cancellation paths, receipt recovery and throwing listeners, plus real SDK cumulative Counter/Histogram export and repeated flushes. Reconciliation measurement callbacks run on one bounded background publisher, not on the execution or verified-receipt path. Throwing-listener exception containment does not prove latency isolation, remote OTLP delivery, alert firing or live backend availability. Telemetry silence remains `not-healthy`.

Validation boundary: `repository/local contract passed; live production acceptance pending`; `productionAccepted=false`.

### Bounded reconciliation metric publication

`command-reconciliation-publication-policy.json` supplements the existing lifecycle policy; it is a repository contract, not evidence that backend alerts have been deployed or routed. Reconciliation instruments remain synchronous. Their original Counter and Histogram, seven outcomes, sole outcome tag and units are preserved; only the thread that calls them changes. One process-wide consumer retains at most 64 observations including its active callback. Admission uses TryWrite without capacity waiters, per-observation tasks or inline measurement delegates; the consumer suppresses caller ExecutionContext flow.

A true TryRecordCommandReconciliation return means accepted, not recorded or remotely delivered. Valid observations rejected at capacity are not retried; invalid outcomes or durations are rejected before admission and do not create health series. A permanently blocked listener can pin one consumer and up to 64 samples, but cannot hold a verified receipt or allocate an unbounded backlog. This does not isolate instrument initialization, InstrumentPublished, collectors or exporters. Other unrelated telemetry paths are not changed by this contract.

- `coding_agent.command_reconciliation.publication`: collection-only ObservableCounter, SDK LongSum/Cumulative, unit `{observation}`, only `outcome=published|failure|rejected`. Published means both local recording calls returned without throwing, not that every listener or remote OTLP backend received them. Failure can be a partial Counter/Histogram publication; no retry avoids duplicate observations. Rejected counts valid samples not accepted.
- `coding_agent.command_reconciliation.publication_pending`: collection-only ObservableGauge, SDK LongGauge, unit `{observation}`, no attributes; range 0..64 includes the active callback until it settles. The gauge remains collectable while a measurement listener blocks.
- Warn on any failure/rejected increase over 120 seconds and pending continuously above zero for 300 seconds. Persistent pending is a backlog signal, not proof of deadlock; sustained traffic can keep it nonzero. Check process health and collector freshness, then investigate the registered listener/exporter with authorized evidence. These alerts never authorize redispatch, forced lease takeover, receipt mutation or deletion.
- Missing telemetry is not healthy; preserve exact backend mapping and the 180-second silence boundary. Prove live scrape/export, alert routing and operator response separately. A zero pending gauge alone is not evidence that telemetry was delivered or that execution is healthy.

Health totals saturate at Int64.MaxValue; separate reads are not a transactional snapshot. Totals reset on process restart. The queue and health metrics are best effort, not a durable ledger; process shutdown can lose queued observations. SDK ForceFlush does not drain this application publication queue. Tests explicitly await pending zero before asserting the original Counter/Histogram or repeated cumulative flushes. Shutdown durability and collector/exporter liveness remain out of scope.

Status: `productionAccepted=false`; `repository/local contract passed; live production acceptance pending`.


### Readiness cancellation callback retention

The readiness single-flight slot stays retained until both the physical aggregate and the first
`CancelAsync` callback task have settled. Physical completion alone cannot reopen admission.
After a deadline or coordinator failure, subsequent callers reuse the published fixed unhealthy
report while callbacks remain pending; they do not enqueue another aggregate or cancellation job.
Caller cancellation only detaches that waiter. ApplicationStopping permanently closes readiness
admission, and coordinator disposal does not recycle a still-retained callback operation.
Cancellation callback failure is observed without retrying or replacing the fail-closed report.
Healthy/degraded fast completion also joins any cancellation signalled by concurrent shutdown
before clearing the slot. Existing receipt, ownership/fencing, retry and deletion authority do not change.

`coding_agent.readiness.cancellation.retained` is a tag-free ObservableGauge<long> with unit
`{cancellation}` and values 0 or 1 per singleton coordinator. It is 1 while the first cancellation
operation remains pending, including when `coding_agent.readiness.executions.active` and
`coding_agent.readiness.executions.abandoned_retained` have returned to 0. It is not a callback
count, does not accumulate across scrapes, and is not proof of remote telemetry delivery.

For readiness 503 with physical-active=0 and cancellation-retained=1, investigate a stuck health
check cancellation callback. Do not recycle the single-flight slot on another timeout: that would
allow an unbounded callback backlog. Recovery requires the callback to settle or an operationally
controlled process replacement. Keep liveness separate; a permanently stuck callback intentionally
keeps readiness unhealthy. The bound is one cancellation operation, not a bound on arbitrary callback
registrations or tasks a callback launches. Synchronous logger/meter/exporter/startup hooks and
independently registered post-cancellation callbacks remain separate liveness boundaries.

Local coverage includes real blocked/throwing callback regressions with independent physical
settlement, both settlement orders, deadline-source faults, repeated shutdown signalling,
caller cancellation/disposal, and OpenTelemetry SDK gauge exports across repeated flushes.
Production rollout/restart, Kubernetes probe behavior, OTLP freshness and alert delivery still
require live acceptance. `productionAccepted=false`.
Stage conclusion: repository/local contract passed; live production acceptance pending.


## Readiness diagnostic logger isolation (Round359)

Readiness uses one nonblocking, no-queue diagnostic dispatch slot per singleton coordinator,
shared with its cancellation controller. ILogger.Log executes outside health publication,
physical/cancellation resource release and ApplicationStopping. Slot admission precedes
queueing; overload, closed admission and enqueue failure drop the log instead of starting
another worker or calling the logger inline. Callback exceptions are observed without recursive
logging. The permit remains retained until the queued/running callback actually settles;
Close is permanent, does not reset a retained permit and never joins a blocked logger.
An admitted callback may still run during teardown; queued work that observes Close is dropped.
These are best-effort readiness diagnostics, NOT the security audit or receipt delivery channel.
No request ExecutionContext/AsyncLocal logging scope is propagated to this worker.

| Instrument | Kind | Unit | Meaning |
| --- | --- | --- | --- |
| `coding_agent.readiness.logs.active` | ObservableGauge<long> | `{log}` | Queued/running diagnostic callback, 0 or 1 per coordinator |
| `coding_agent.readiness.logs.dropped` | ObservableCounter<long> | `{log}` | Cumulative skipped logs: busy, closed, enqueue rejected or closed before execution |
| `coding_agent.readiness.logs.faulted` | ObservableCounter<long> | `{log}` | Cumulative diagnostic callback exceptions caught after dispatch |

All three instruments have no tags and observe scalar local state only. Repeated collection
must not increment them. Counter values are process-local cumulative state; SDK delta readers
export differences. A retained logger and growing dropped count indicate impaired local
logging, not remote OTLP delivery or telemetry freshness. A callback that never returns keeps
one work item retained; recovery requires fixing the provider or a controlled process replacement.
There is no automatic retry, unbounded diagnostic backlog or timeout-based permit recycling.

Existing physical-aggregate and first-CancelAsync retention, readiness waiter limits, permanent
shutdown admission fence, fail-closed reports and Replay tuple are unchanged. Synchronous
Counter.Add/Histogram.Record listener blockage, Meter registration/disposal, provider shutdown,
thread-pool starvation, real backend monitoring and live replacement acceptance remain separate
unresolved concerns. Local SDK tests are not remote export or production acceptance evidence.

productionAccepted=false
repository/local contract passed; live production acceptance pending

### Readiness metric callback isolation (Round360)

Readiness execution, duration and rejected-waiter measurements are best-effort diagnostics,
not receipt/audit delivery or admission authority. A single asynchronous consumer per
coordinator publishes the original counters/histogram. The 64-sample capacity includes
the running callback; producers use nonblocking TryWrite, never wait for capacity or invoke
MeterListener callbacks on the request, physical-settlement or host-stopping path. Worker
creation suppresses ExecutionContext flow; observations retain only a reviewed kind,
low-cardinality outcome and finite nonnegative duration, not request identity or closures.

| Instrument | SDK type | Unit | Meaning |
| --- | --- | --- | --- |
| `coding_agent.readiness.metrics.pending` | Gauge | `{sample}` | Retained samples including callback, 0..64 |
| `coding_agent.readiness.metrics.active` | Gauge | `{sample}` | Running callback, 0..1 |
| `coding_agent.readiness.metrics.published` | Monotonic counter | `{sample}` | Callback returned successfully, not remote-delivery proof |
| `coding_agent.readiness.metrics.dropped` | Monotonic counter | `{sample}` | Capacity/closure/invalid/enqueue rejection and queued-on-close losses |
| `coding_agent.readiness.metrics.faulted` | Monotonic counter | `{sample}` | Callback threw; partial listener delivery is not retried |

All five health instruments have no tags; counters saturate at Int64.MaxValue instead of
wrapping. Original `coding_agent.readiness.executions`, `coding_agent.readiness.duration` and `coding_agent.readiness.waiters.rejected`
instrument names/types/units and outcome labels remain unchanged. Publication may lag the
HTTP response; exporters and tests must await publication before expecting samples.

Close stops admission without joining or reclaiming a running callback. Queued samples are
dropped when the consumer resumes. A stuck callback therefore retains at most 64 samples
and one worker; it must not be reported as settled merely because the coordinator closed.
Sustained active/pending with increasing drops or faults warrants inspecting in-process
listeners/exporters, not increasing admission capacity, retrying observers or relaxing
fail-closed health. Health snapshots read atomic state without calling the blocked listener.
Do not equate published with OTLP acknowledgement. Meter registration/disposal callbacks,
provider shutdown budget, ThreadPool starvation and remote OTLP outage acceptance remain
outside this local guarantee. SDK cumulative/delta tests are local, not collector validation.

`productionAccepted=false`; repository/local contract passed; live production acceptance pending.

### Round361 shutdown diagnostic isolation

- The first StopAsync invocation owns cancellation and the original shared flush deadline. All later calls join its completion; StartAsync does not reset shutdown, and there is no retry or second flush operation.
- Provider callbacks remain synchronous and ordered traces then metrics. A completed StopAsync is not remote delivery acknowledgement. An exporter ignoring its timeout can still block this service; this change does not detach that operation or race it against DI provider disposal.
- Failure logging uses at most two retained diagnostic records including the active callback, one per signal. The single consumer runs without request ExecutionContext/Activity/AsyncLocal scopes. Enqueue does not wait, callbacks never run on the flush path, and Close completes writer admission without reclaiming an active callback. False, exception, canceled and exhausted-budget records contain fixed kind/signal only, never exporter exception payloads.
- A blocked logger cannot delay the remaining signal or StopAsync. Records remain retained until the physical callback returns; diagnostic completion is separate from stop completion. Logger failures are counted locally without recursive logging, retry or inline fallback. There are no new metric labels or exported metric names in this change.
- This is not a process-hard shutdown deadline. Provider shutdown/disposal, logging-provider disposal, ThreadPool starvation and a permanently blocked callback still require lifecycle/ownership review and live controlled process termination evidence. Do not return early from ForceFlush until provider ownership and teardown are designed together.
- Repository evidence includes real blocked ILogger callbacks, repeated/concurrent StopAsync, retained-state and context regressions, shared-deadline/cancellation checks, and a real OpenTelemetry SDK plus Host test. It does not prove remote OTLP delivery or production teardown liveness.

productionAccepted=false; repository/local contract passed; live production acceptance pending.

### Bounded self-diagnostic dispatch and loss accounting

SDK EventSource producers now enqueue payload-free typed records into **two independent
64-record dispatchers**, one metrics plane and one logs plane. The bound is per listener,
per plane and includes the claimed/active callback, not just queued records. No per-event
Task.Run, retry, inline callback fallback, raw payload, exception or request closure is queued.
One persistent context-suppressed consumer serves each plane. An observer's synchronous or
ExecutionContext-flowing asynchronous recursive SDK event is rejected; an ordinary producer
on another context is not globally silenced. Code that explicitly suppresses its own context
flow is outside that recursion fence. Constructor-time EventListener callbacks remain null-safe.

`StopAsync` only queues suppressed-log summaries and **keeps the EventListener enabled for
provider disposal**. Only `Dispose` closes admission, discards unclaimed queued records and
counts that loss. It does not wait for a callback or pretend an active callback has finished:
**active retention lasts until the callback actually returns**. A successfully enqueued record
is not a guarantee of delivery at process exit. A full or closed queue never blocks the SDK.
The original finite known-event map, event/source/severity labels and log rate-limit remain.
The batch queue-full dropped count is copied as a positive integral value before enqueue.
Raw EventSource payload objects are neither retained nor formatted.

Dispatch health instruments use the prefix
`coding_agent.opentelemetry.self_diagnostics.dispatch.` and the single fixed `plane` attribute
(`metrics` or `logs`), unit `{record}`:

- `retained`, `active`: instantaneous gauges; totals across all listener instances, so 64 is
  **not** a process-wide limit. Readings are concurrent snapshots, not a transactional ledger.
- `delivered`, `dropped`, `faulted`, `recursive_rejected`: process-lifetime saturating observable
  counters (SDK cumulative/delta semantics). Dropped counts queue-full/closed rejections plus
  discarded queued records, not every source event suppressed by the log rate-limit.
- Delivered means a dispatch callback returned, not that a Collector/backend acknowledged it.
  Faulted means that callback threw; a metric callback can publish one instrument before a
  later instrument throws, so it must not be retried. Recursive-rejected counts events against
  the originating observer plane and does not count them again as ordinary queue drops.

Producer accounting uses a **primitive-only state holder**, not AgentDiagnostics static
initialization or instrument publication. Health collection still depends on the application
metrics pipeline; prolonged retention, increasing drops/faults/recursive rejections or silence
must be investigated through separate local-log transport and backend freshness checks, not
interpreted as healthy. Queue pressure or process exit can lose logs, including summaries.

This protects EventSource producers from those metric/log callbacks; it does not provide a
hard process-shutdown deadline, forcibly terminate user callbacks, control provider ownership,
or solve a logging-provider disposal hang. Provider callbacks remain synchronous in the
shutdown flusher. Real provider/DI teardown under faults and the full deployed acceptance
matrix are still required: repository/local contract passed; live production acceptance pending.


### Cold telemetry publication process gate

The integration executable now contains a **test-only fresh-process probe**. Normal VSTest
execution still discovers the entire suite; direct execution accepts only the fixed
`--cold-telemetry-probe` scenarios. Each child arms InstrumentPublished before any static
instrument access, rejects already-published application instruments, and reports its owned
process identity. A deliberately prewarmed negative control must fail, not silently skip.
No diagnostics are exported over a network by these probes.

The blocked-publication case exercises the real SDK drop event, fills the metrics queue,
checks 64 retained including the active callback, then checks 1 retained after close and
127 discarded/rejected records. Logs and the summary proceed separately. After explicit
release, the actual consumer is joined and exactly one event plus seven dropped-item units
are observed; discarded records are never retried. Invalid control input/EOF must fail only
after the child releases and joins its owned consumer. The parent also has a bounded watchdog
and may terminate only the child process it started if the protocol stalls.

A throwing publication callback has a different outcome: **static initialization poisoning**
persists for that type in the affected process. Primitive dispatch fault accounting and logs
remain usable, but that does not restore the application metrics pipeline. The probe verifies
three counted faults with no initializer retry; a separate replacement child starts clean.
This is evidence for replacement as a recovery mechanism, not an automatic replacement
implementation, a whole-Host cold-start guarantee, or a deployed supervision acceptance.
The protocol and child-exit evidence are captured in the integration TRX test output.

Provider ownership/teardown, direct static metric users, callback preemption, scheduler
starvation, external log-provider teardown, service-manager replacement and remote backend
freshness still need their own fault and deployment acceptance. Scope remains:
repository/local contract passed; live production acceptance pending.

### Diagnostic initialization startup barrier

The process-scoped `AgentDiagnostics` startup barrier runs in `IHostedLifecycleService.StartingAsync`, before any hosted `StartAsync`, including workload services and Kestrel, even with `ServicesStartConcurrently=true`. It is registered even when telemetry export is disabled: business code still uses application diagnostics. `RuntimeHelpers.RunClassConstructor` plus a final initialization receipt must both succeed; a partially published or poisoned instrument set cannot satisfy this barrier.

A fixed five-second startup wait rejects this Host startup on timeout; cancellation rejects the original attempt. Initialization itself has one process-owned, context-free background thread and one retained callback. Timeout, cancellation and hosted Stop do not release or restart the callback. Retention ends only when it physically returns. The original Host startup task remains failed/cancelled after late completion; a different Host can reuse the same successful initialization, never redispatch it. An initializer exception is latched without retaining its payload, and requires process replacement. The startup failure message has no original observer exception/inner exception or configuration data.

This is not callback preemption, a service-construction deadline, a provider/DI-disposal deadline or a hard process-exit deadline. Other telemetry types and hosted-service constructors may run before the lifecycle phase. Operators must retain external startup supervision and verify failed rollout/replacement behavior; automatic supervisor replacement is not implemented here. Remote backend delivery and freshness are still independent acceptance requirements.

The fresh-process tests use the real WebApplication/Host lifecycle, production observability registration and Kestrel on loopback with OTLP export disabled. First/last publication exceptions, a blocked callback, cancellation, deadline, sequential/concurrent startup, disabled-export initialization, prewarmed rejection and a separate replacement child are exercised. Actual child PID, workload-start count, listening-address count, loopback HTTP success and physical-worker-join/Host-disposal receipts are captured in TRX. This is local Host lifecycle evidence, not acceptance of the full deployed Agent with real SQL, credentials or cloud services.

Status: `repository/local contract passed; live production acceptance pending`.

### Process metrics startup ownership

The process-metrics constructor is inert: it allocates neither Process nor Meter and invokes no
instrument listeners during DI resolution. `IHostedLifecycleService.StartingAsync` now owns one
isolated initialization attempt, using the existing fixed five-second startup wait. All process
instruments must publish successfully before any hosted `StartAsync`, including concurrent Host
startup and Kestrel. The four existing metric names/units are unchanged (three on non-Windows).
When observability is disabled no process-metrics service is created; the independent diagnostic
startup barrier remains active. Initialization does not flow caller AsyncLocal/Activity context.

Timeout or cancellation rejects that Host startup permanently; repeated lifecycle calls retain the
original task outcome. It is not physical callback cancellation and cannot trigger a retry. There
is one retained callback until publication AND any required partial cleanup really finish. If DI
is disposed while initialization is blocked, cleanup remains worker-owned: disposal cannot close
the native Process handle underneath the active callback. After the callback returns, disposed
state prevents resource commitment and the worker disposes the partial Meter and then Process.
Meter cleanup may itself block; ownership stays retained until it returns or throws.

For committed resources, disposal remains synchronous: this is not a hard disposal deadline.
Process cleanup runs in `finally` even if Meter disposal throws. This does not repair arbitrary listener bookkeeping: .NET can stop later completion notifications after an observer throws.
No external listener, whole DI-construction deadline, process-kill/restart supervisor, or complete
provider disposal guarantee is inferred. Observations omit partial/disposed/unsupported data
instead of reporting invented zeros. Hosted Stop preserves existing semantics; DI owns Dispose.

The test-only fresh-process probes exercise the real production registration, sequential/concurrent
Host startup, loopback HTTP, first/last publication faults, cancellation, deadline, blocked/throwing
cleanup, native-handle closure, and an independent replacement-process positive control. Red
baseline and repaired runtime use the same reviewed probe sources with forced non-incremental
builds. These local tests are not acceptance of the full deployed Agent: GitHub/Azure/Kubernetes/
SQL/OIDC/Sigstore/GHCR现场验收仍待完成。 productionAccepted=false;
repository/local contract passed; live production acceptance pending.


### Operator TLS diagnostic fault containment

Operator TLS material reload commits its security state and completes connection retirement/material cleanup before best-effort diagnostics. A throwing reload metric listener or logger cannot replace the reload outcome, escape `InitializeRequired`, or terminate the production reload BackgroundService. Metric and log attempts are separately contained: metric failure does not skip the log attempt. Admitted healthy logs retain the original levels/messages but delivery is asynchronous (Round377); reload metric accounting is collection-only with the existing fixed outcome labels (Round376). There is no retry or recursive failure logging.

The fail-closed material initialization, certificate expiry, maximum-stale deadline, retired connection abortion, and lease-delayed certificate disposal remain unchanged. Genuine TLS load/lifecycle/cleanup failures are not broadly swallowed. A diagnostic `OperationCanceledException` is not a reload cancellation signal. The Host keeps its default `BackgroundServiceExceptionBehavior.StopHost`; do not set it to Ignore to hide diagnostic defects.

Logging now uses bounded best-effort logger callback isolation, not a hard scheduling deadline or durable delivery (Round377). One queued/running callback is retained until physical settlement; excess attempts are dropped without inline fallback. Admission/status deadline enforcement remains in the material provider. It does not repair arbitrary MeterListener bookkeeping, guarantee metric/log delivery, isolate metric constructors, or bound provider disposal. Use the acceptance/failure gauges, material-generation status and actual mTLS probes when a callback fails; metric collection may be missing even while process-local reload totals remain intact, and the log may be missing. Real deployed certificate rotation, telemetry delivery, and process recovery still require live evidence.

`productionAccepted=false`; repository/local contract passed; live production acceptance pending.


### Self-diagnostic EventListener startup ownership

Production DI registers `AgentSelfDiagnosticsStartupService`, not the eagerly constructed `AgentOpenTelemetrySelfDiagnostics` listener. Resolving all hosted services does not construct an EventListener or enable SDK sources. The owner uses the existing fixed five-second `StartingAsync` barrier before any hosted `StartAsync`, including concurrent Host startup. A single dedicated background worker without caller ExecutionContext owns the construction attempt. Real SDK `EventCommandExecuted` subscription callbacks can run synchronously inside EventListener construction; a blocked callback must not defeat the startup wait. Timeout, cancellation and constructor failure reject workload startup with the original memoized outcome, without retry or late resurrection.

Logical rejection does not free the physical callback: retention lasts until construction and worker-owned cleanup really return. Dispose during construction closes publication without waiting on the blocked constructor. A listener completed after rejection is disposed by the initialization worker; a listener already published before rejection remains owned until disposal. Published listeners are taken for disposal exactly once outside the lifecycle lock. `StopAsync` preserves the existing suppression-summary behavior and keeps the listener alive for provider shutdown; actual EventListener disposal happens only when its owner is disposed. Direct internal listener construction, synchronous subscription, event allowlist, payload redaction, queue bounds and shutdown ordering are unchanged.

Ownership containment is not callback preemption, a global EventSource lock remedy, a whole-DI/provider construction deadline, or a hard EventListener/provider disposal or process-exit deadline. A blocked command callback may hold the runtime's global listener lock and affect unrelated EventSource operations. EventSource can itself swallow command callback exceptions; successful constructor return does not prove remote telemetry delivery or change that runtime behavior. Arbitrary later source-creation callbacks and partially constructed objects whose constructors throw remain outside this ownership receipt. Use a supervisor/process replacement and deployed SDK/collector probes to validate those boundaries.

The local fault probe uses the real installed OpenTelemetry SDK singleton, real EventCommandExecuted callbacks, both sequential/concurrent Host startup, and an actual Kestrel HTTP probe on successful starts. It checks no callback during hosted-service resolution, cancellation and deadline rejection, late cleanup, disabled observability, and no caller context in the construction worker. These are repository/local contracts, not GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR live acceptance.

`productionAccepted=false`; repository/local contract passed; live production acceptance pending.

### Worker host-startup admission barrier

Host-backed `AgentJobManager` background run and decision recovery loops wait for
`IHostApplicationLifetime.ApplicationStarted` before entering either local or durable workers.
The wait is in `ExecuteAsync`, not `StartAsync`, so sequential and concurrent Host startup do not
wait on their own completion signal. A later hosted service failing in `StartAsync` or `StartedAsync`
never opens this barrier. The real production singleton registration injects the Host lifetime;
explicit hostless direct construction keeps its caller-owned lifecycle for compatibility.

This is an additional startup barrier, not a replacement for runtime admission or readiness:
Docker/route/receipt checks and durable lease fencing remain mandatory after the signal.
ApplicationStopping, StopAsync, startup cancellation, and Dispose cancel the existing claim token,
settling a pending wait without claiming work. A late ApplicationStarted signal cannot reopen a
cancelled worker. Startup callbacks only complete an asynchronous signal; they do not run jobs inline.

The barrier does not defer job-store initialization/startup projection, gate every hosted service,
or promise a whole-process startup/exit deadline. It does not authorize shortening Kubernetes
termination grace periods: other hosted services and inline caller operations are outside its scope.
The API 120-second and Worker 240-second Pod termination budgets are unchanged. No supervisor
replacement or live SQL/Kubernetes failure-recovery acceptance is claimed by local Host tests.

Verification: `WorkerHostStartupTests` exercises a real Host with the production-style manager
registration, both startup concurrency modes, local/durable workers, late lifecycle failures,
startup cancellation, shutdown/disposal before the signal, and post-start runtime-gate denial.
Stage: repository/local contract passed; live production acceptance pending.

### Reconciliation reapers wait for successful Host startup

Host-backed `CommandApprovalExpiryReaper`, `RetainedGitReferenceReaper`, and
`DeveloperSessionCleanupReaper` wait for `ApplicationStarted` in `ExecuteAsync` before the first
sweep. The retained-reference worker also defers its job-store initialization until this signal.
Production `AddHostedService<T>` registrations inject the real Host lifetime; no registration
order or startup validator is removed. A later `StartAsync` or `StartedAsync` failure never opens
these three loops, including when hosted services start concurrently.

Their execution tokens combine the BackgroundService token with `ApplicationStopping`, so pending
startup waits and cooperative active sweeps settle on startup cancellation, StopAsync, Dispose,
or application shutdown. Cancellation wins if the two signals are already set; a late startup
signal cannot reopen a completed worker. Registrations are released after wait settlement and
callbacks only complete an asynchronous signal, never a cleanup operation. Disabled approval and
retention workers still complete without waiting or accessing their stores. Explicit hostless
direct construction and direct `SweepAsync`/cleanup calls remain caller-owned.

The gate does not replace fair cursors, durable claims, compare-and-delete, repository mutation
locks, cleanup custody checks, runtime job admission, or existing retry/outcome contracts.
It deliberately does not delay TLS material rotation or receipt-provider recovery, which may be
needed to establish or restore startup readiness. It does not gate all side effects during DI
construction, guarantee a whole-process deadline, interrupt an uncooperative store, or validate
external supervisor replacement. API/Worker Pod termination budgets remain 120/240 seconds.

Verification: `ReaperHostStartupTests` exercises all three real hosted-service registrations,
sequential/concurrent startup, late lifecycle failures, startup cancellation, direct lifecycle
shutdown/late-start races, disabled workers, and cooperative active-sweep cancellation. Store
ports are controlled in local tests; no actual customer repository or workspace is deleted.
`productionAccepted=false`; repository/local contract passed; live production acceptance pending.


### Operator mTLS: complete client-chain policy (Round370)

A successful native custom-trust chain build is necessary but is not sufficient for operator client authentication. Every CA on the selected client path (all intermediates and the configured trust anchor) must be currently valid at the same evaluation instant, have an explicit CA basic-constraints extension, have an explicit key-cert-sign usage extension, and meet the existing RSA >= 2048 / ECDSA >= 256 public-key policy. A strong leaf beneath a weak or missing-key-usage intermediate is rejected. Rotate such intermediates before rollout; do not weaken the leaf/root policy or add an insecure compatibility bypass.

The caller's UTC evaluation instant is also set on native chain verification, including client trust-anchor loading; the leaf checks and the chain engine must not use different clocks. This is not time-validity suppression: out-of-window chains still fail. Peer certificates remain untrusted chain-building hints; only the offline chain ending at a configured custom trust anchor can authenticate. System trust fallback, certificate downloads, and online revocation are not enabled by this change. Existing SNI, server material, hot rotation, stale/expiry fail-closed behavior, and Replay tuple remain unchanged.

Local regression evidence uses generated test-only certificates and covers weak intermediates at multiple depths, missing explicit signing usage, past/future evaluation windows, and normal direct/intermediate paths. These checks are not Linux/native-provider, live Kubernetes, or production PKI acceptance. Stage conclusion: repository/local contract passed; live production acceptance pending.


### Operator mTLS: supplied server-chain linkage (Round372)

Server PEM bundles containing CA entries now undergo an offline native structural path check before startup or installation of a replacement generation. The native chain must place every supplied CA in the contiguous path segment immediately above the leaf. Unordered CA entries remain supported when the native builder can order them; unrelated extra entries, same-subject/different-key replacements, internal gaps, invalid signatures between supplied issuers, and native EKU/path-length/other constraint errors are rejected. An ambient cached issuer cannot bridge an internal hole in that configured segment. Existing per-certificate validity, key usage, key strength, leaf SAN/private-key/EKU, bounded stable-file reads and redacted error contracts remain in force.

This is outgoing server presentation validation, not a new server trust store. The independent inbound client-CA bundle is never used to authenticate the server, and server bundle entries are never promoted to client trust. Native verification uses the caller's UTC instant, CustomRootTrust with no configured server anchors, NoFlag, no certificate downloads and NoCheck. Only terminal PartialChain/UntrustedRoot statuses are tolerated in this local structural check; other status bits, including those combined with unknown trust, still fail. Inbound client authentication retains its separate strict configured-anchor chain validation without such tolerance.

A root may be omitted. Existing leaf-only files remain supported because there is no independent configured server-issuer inventory with which to prove completeness. Native ambient issuers may extend the tail above the entire supplied segment; they may not replace or interpose between supplied entries. Consequently this check cannot authenticate the highest supplied certificate without its issuer, prove that missing issuers are available to remote clients, guarantee ambient-store-independent context assembly, or prove remote trust. A self-signed terminal certificate's self-signature is not an independently authenticated identity. Cross-signed alternative branches that do not all fit one selected contiguous path are intentionally rejected: deploy one coherent presentation chain, not a collection of alternative trust paths. Check the actual served chain and peer trust on each deployment platform.

Invalid reloads retain the previous material only within the existing last-successful-validation stale/expiry bounds; they neither advance the material generation nor refresh that deadline. After fail-closed retirement, restoring coherent material permits a new generation. The provider/lease/rotation implementation, online revocation behavior, existing connection lifecycle and Replay tuple are unchanged.

Local evidence covers valid RSA/ECDSA chains with/without roots, multiple intermediates, unordered inputs, caller-time verification, leaf-only compatibility, ambient cache interaction, startup rejection, and reload/retirement/recovery. Generated test-only CA-store entries are removed only by their exact random fixture identities. RFC 8446 section 4.4.2 informs the omission/ordering boundary; .NET runtime v10.0.8 X509ChainPolicy is pinned reference source, not claimed latest. This does not certify TLS interoperability on Linux or the real operator PKI. productionAccepted=false; repository/local contract passed; live production acceptance pending.

### OTLP mTLS: supplied client-chain linkage (Round373)

The client PEM file is presentation material, not the Collector trust inventory. Before startup validation accepts the configuration, runtime inspection returns a snapshot, or the secure factory creates a client, all supplied client CA entries must form one contiguous native-selected path immediately above the matching leaf. The shared presentation-path policy also serves the existing operator server check without changing its semantics. It rejects unrelated entries, same-subject/wrong-key substitutes, verifiably broken signatures, internal missing issuers, extra unrelated certificates, invalid application policy and path constraints. The factory still redacts initialization errors and does not register a baseline for invalid material; correcting files permits a first successful initialization. Already-registered baseline identity pinning and existing connection lifecycle semantics are unchanged.

This is a stricter local configuration policy, not a requirement to reject every extraneous certificate received from a remote TLS peer. Leaf-only files, absent client leaf EKU, omitted roots and unordered supplied CA entries remain supported when otherwise valid. Client identity may be issued by a different PKI from the Collector. Collector CA entries are never used to repair the client presentation path, and supplied client certificates never become Collector trust anchors. Native verification uses caller UTC time, empty CustomRootTrust, NoFlag, no downloads, NoCheck and clientAuth. Only terminal PartialChain/UntrustedRoot status bits are tolerated for local presentation; peer authentication retains strict configured trust. All other status bits, including errors combined with unknown trust, are rejected. Existing file stability, PEM bounds, key matching, strength, redaction and Replay contracts remain intact.

Ambient issuers may extend only the tail above the complete supplied segment, not fill an internal hole or replace a supplied CA. Without an independent issuer inventory, this cannot prove a missing tail is complete, verify the highest supplied signature without its issuer, guarantee ambient-independent certificate-context assembly, or establish remote trust. Deploy one coherent presentation path, not multiple cross-signed alternative branches. The new HTTP/1.1 and HTTP/2 tests exercise real loopback mTLS with independent client/server roots and the production secure factory; they do not capture raw TLS Certificate messages and cannot exclude native ambient-cache assistance. Target Linux/OpenSSL, deployed Collector authorization, issuer availability, revocation, remote ingestion and existing-connection behavior still require现场验收. Status: `repository/local contract passed; live production acceptance pending`.


### OTLP mTLS: presentation/trust separation and unresolved Windows wire delivery (Round374)

All explicitly supplied client issuers are passed to the client certificate context, even if
an identical CA is also explicitly present in the independent Collector trust bundle. Removing
such overlap used to discard valid presentation issuers. Collector trust is still not an
implicit inventory for omitted client issuers, and presenting a client CA never authorizes a
Collector from that PKI. The peer-validation callback, client-chain validation, snapshot pinning,
redacted initialization, connection lifecycle, dependency locks and Replay tuple are unchanged.

**Open local release gap:** context assembly does not prove transmitted-chain completeness.
On this Windows host (Windows 10.0.26200, .NET 10.0.10), the actual factory's TLS 1.2 client
Certificate message still contains only the leaf for test chains with two supplied intermediates,
with/without a supplied root and with all tested Collector-trust overlaps (RSA and ECDSA).
The regression tests inspect bounded, reassembled plaintext handshake bytes before
ChangeCipherSpec, rather than the validation callback's ambient-assisted chain. The isolated
.NET peer pins only the random test leaf, so its successful HTTP exchange alone is not a proof
that a roots-only Collector could authenticate that client. An independent Python/OpenSSL peer,
configured with only the random client root, separately observed one certificate and rejected
that handshake with `unable to get local issuer certificate` before receiving an HTTP request.
This is local reproduction, not a general claim about all Windows or OpenSSL releases.

The overlap-filter fix is necessary but does not resolve this native wire-delivery gap. Full-chain
PKCS#12 export/single-leaf reimport and a diagnostic retaining the imported collection both failed
to fix it on this host; those experimental production changes were withdrawn. No client root was
installed into any OS Trusted Root store, no verification bypass was introduced, and failed wire
assertions remain enabled. Temporary diagnostics and their non-secret outputs are archived
outside the repository; the portable raw-wire regression suite has no external Python dependency.

Do not use earlier context/loopback successes as acceptance for Windows multi-level OTLP mTLS.
Before rollout, require actual certificate-message/peer-authentication evidence on the intended
OS/runtime and Collector with only the intended trust anchors and without cached intermediates.
Do not repair this by broadening Collector trust or disabling verification. The outstanding fix
must preserve fail-closed behavior and be rechecked for missing-issuer failure, untrusted Collector
rejection, both key algorithms and configured trust overlap. TLS 1.3, Linux/OpenSSL deployment,
remote ingestion, revocation and real production infrastructure acceptance remain unverified.
Round374 status: **repository/local contract NOT passed; live production acceptance pending**.
`productionAccepted=false`. Round373's passed status describes its prior, narrower contracts only.


### OTLP mTLS: independent roots-only peer regression (Round375)

The release regression now exercises the actual exporter factory against a separate Python/OpenSSL TLS peer for RSA and ECDSA at exact TLS 1.2 and exact TLS 1.3. The peer trusts exactly the generated client root, not intermediates or default/system roots. Before exposing an ephemeral IPv4 loopback listener, separate in-memory reference exchanges must accept the complete client chain and reject the same leaf without its issuers specifically for a missing-issuer verification failure. A fixture failure, missing Python/OpenSSL capability, unexpected negative-control failure, timeout, or malformed/oversized subprocess output fails the test; none is converted to a skip or transport success.

Run `dotnet test tests/CodingAgent.IntegrationTests/CodingAgent.IntegrationTests.csproj --filter FullyQualifiedName~ActualFactoryAuthenticatesToIndependentRootsOnlyPeer` and `python -B -m unittest discover -s tools/ci/tests -p test_otlp_roots_only_peer.py -v` from the repository with the normal locked-restore/build and artifact prerequisites. Windows test hosts require `python` on PATH; other hosts require `python3`, with OpenSSL-backed TLS 1.2 and TLS 1.3. The child uses isolated Python mode and disables bytecode output. This is a test-only dependency, not a production transport replacement. The listener accepts one loopback connection with an absolute deadline and bounded handshake/request buffers; output omits key material, HTTP bodies and arbitrary exception text. Only random fixture files and processes are used and cleaned up.

On the current Windows host, all four positive full-chain controls and all four missing-issuer negative controls passed, but all four actual factory exchanges were rejected by the roots-only peer with `SSLCertVerificationError`, verification code 20, before HTTP request acceptance. This extends the known TLS 1.2 raw-wire failure to an independently checked TLS 1.3 interoperability failure; TLS 1.3 encrypted certificate messages are not being claimed as plaintext-captured. The existing 16 TLS 1.2 raw-wire assertions remain unchanged. Neither context inspection nor a permissive leaf-pinning loopback peer is sufficient acceptance evidence.

Two temporary CurrentUser CA visibility variants and two live process-memory presentation-store variants still transmitted only one certificate at TLS 1.2. Their source/results are archived, and their native/store modifications were not retained in production or canonical tests. These observations reject the tested mitigations, not establish a Windows root cause. No test root was installed in Trusted Root, no user trust was broadened, no client issuers were reclassified as Collector trust, and the exporter factory, NuGet locks and Replay contract are unchanged in this round. A supported native fix or a separately reviewed transport strategy remains necessary; do not add trust-store writes, suppress verification, or skip these cases to obtain a green gate.

Current stage conclusion: repository/local contract NOT passed; live production acceptance pending. This Windows/local regression is not Linux, real Collector, Kubernetes, cloud identity, registry, signing, SQL, or production deployment acceptance.


### Operator TLS reload metrics: collection-only accounting (Round376)

`coding_agent.operator_tls.reload` keeps its meter/name/version/unit and its six fixed `outcome` values: `disabled`, `initialized`, `rotated`, `unchanged`, `retained_last_known_good`, `failed_closed`. It is now an ObservableCounter reporting six process-local cumulative totals, including zero-valued outcomes. The TLS reload path performs only atomic accounting: no measurement listener, logger, queued callback or worker is invoked by `RecordReload`. Unknown outcomes do not create series; each total saturates at Int64.MaxValue rather than wrapping. Collection does not reset totals. This changes the .NET instrument from synchronous Counter to ObservableCounter; real OpenTelemetry SDK tests require LongSum/Cumulative output and no double counting across repeated flushes.

A blocked or throwing measurement callback cannot block later certificate reload accounting. Deterministic tests hold a real MeterListener callback open while the actual operator material provider retains last-known-good material, enforces stale/expiry rejection, aborts retired connections, releases the last material lease and accepts a valid replacement generation. Tests release and join the blocked collector before cleanup. Existing lifecycle errors, stale/expiry bounds, security decisions, abort/cleanup ordering and TLS wire assertions remain intact. There is no diagnostic retry or synchronous listener fallback.

These totals are not a durable audit ledger: restart resets them, saturation stops new increments, disposed instruments are not collected, and separate atomic reads do not constitute a transactional cross-outcome snapshot. Missing or stalled collection is not a healthy zero. Confirm instrument migration, restart/reset interpretation, alerts and OTLP delivery in the actual backend. Instrument construction/publication, Meter disposal, process/thread stalls and real deployment recovery are not isolated by the Round376 metric change. Round377 isolates the separate logger from the reload service with one retained callback; neither change claims a hard scheduling deadline or complete arbitrary-provider lifecycle isolation.

The existing Windows OTLP mTLS issuer-delivery defect remains unresolved. All 16 raw TLS1.2 wire cases and four independent roots-only peer cases remain mandatory, without changed assertions, trust relaxation or skipped failures. No system trust-store workaround, private native property or new package was introduced. `localContractPassed=false`; `productionAccepted=false`; repository/local contract NOT passed; live production acceptance pending.


## Operator TLS diagnostic log dispatch: one retained callback (Round377)

TLS load, acceptance, stale/expiry enforcement, connection abort, generation retirement and lease cleanup remain authoritative; they complete before diagnostic dispatch. Only rotated, retained-last-known-good and failed-closed outcomes request logs. The dispatcher has one combined queued/running permit per metrics/provider instance, acquired before enqueue. A saturated or closed dispatcher drops the attempted log; queue rejection or scheduling exceptions release its permit and count as drops. There is no inline fallback, retry, recursive failure logging, timeout permit reclamation or growing queue. A callback fault (including cancellation exceptions) is contained and counted; only physical settlement releases the permit. This is best-effort diagnostics, never an authorization/audit receipt or durable event journal.

The production scheduler is ThreadPool.UnsafeQueueUserWorkItem with preferLocal=false; caller ExecutionContext/AsyncLocal scopes are not flowed. A cold dispatcher starts no dedicated worker. Admitted events retain the original log level/template/exception and a captured generation value; delayed generation-2 output must not relabel itself as generation 3. No certificate generation, material lease, request scope or provider instance is captured by the diagnostic closure. At most one callback and its logger/exception payload are retained: this bounds item count, not exception-object byte size. Security audits and authorization receipts must continue to use their existing durable paths, not this lossy dispatcher.

Provider disposal and metrics disposal close admission without waiting for a blocked callback. A queued callback suppressed after close counts as dropped, and its permit is not reclaimed until that callback settles. A callback already past the close check may still finish (or enter the logger in a race with close); close is not physical cancellation or a linearizable stop of external logging. It must not reopen dispatch. A permanently blocked logger can retain one worker/payload until process termination; successful host shutdown is not proof that the callback completed or the log was delivered. Constructors/instrument publication, Meter.Dispose callbacks, arbitrary external cleanup callbacks, thread-pool/process starvation and real deployment recovery remain outside this isolation guarantee.

Three untagged collection-only instruments in CodingAgent.OperatorTls expose diagnostic degradation, each with unit {log}:
- coding_agent.operator_tls.log.active: observable gauge, 0 or 1 for the combined queued/running permit (including a still-running callback after close).
- coding_agent.operator_tls.log.dropped: observable cumulative counter for saturation/closed/rejected/suppressed attempts.
- coding_agent.operator_tls.log.faulted: observable cumulative counter for callback exceptions.

Dropped/faulted counters saturate at long.MaxValue and reset on process restart; collection does not reset them. Dispatch and close perform atomic accounting only and never invoke measurement listeners. A collecting listener may itself block or throw; missing/stalled metrics are not healthy zeroes, and disposed instruments no longer report residual work. In the actual telemetry backend, alert on increases in drop/fault counts and investigate active=1 persisting across expected reload periods; correlate with acceptance/expiry/status and actual mTLS probes. Backend naming/temporality/reset interpretation and alert delivery still require deployment verification. Concurrent observations are not a transactional snapshot.

Validation retains all original lifecycle/security assertions, with explicit physical log settlement before healthy/throwing-log output assertions. Tests additionally cover real blocked logging during stale/expiry retirement, connection abort, lease release, recovery and provider disposal; a real reload BackgroundService keeps StopHost behavior, continues later ticks and stops without waiting for the logger. Queue capacity, rejection, fault recovery, close races, ExecutionContext suppression, frozen generation, counter saturation, actual provider/metrics close and collection-only observability are tested independently. The old synchronous implementation fails the two real-provider blocked-logger regressions before the fix.

Windows OTLP mTLS client issuer delivery remains unresolved. All 16 raw TLS1.2 wire cases and four independent roots-only peer cases remain mandatory; no roots are installed, peer trust is not widened and no failure is skipped. localContractPassed=false; productionAccepted=false. repository/local contract NOT passed; live production acceptance pending. Linux/native-provider and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain pending.


### OTLP certificate signature digest profile (round378)

OTLP startup validation, material inspection and each new secure HTTP client reject configured Collector CA certificates, the client leaf and every supplied client issuer unless their certificate signatures use the supported SHA-2 profile. The selected Collector path is checked again after native path construction, including its leaf, every selected intermediate and the exact configured trust anchor. This is an explicit application policy, not reliance on the platform's default treatment of SHA-1.

- Supported certificate signature identifiers: RSA PKCS#1 v1.5 or ECDSA with SHA-256, SHA-384 or SHA-512; RSA-PSS with an explicit SHA-256/384/512 message digest and MGF1 using SHA-256/384/512. An unsupported identifier is rejected; this does not mean every excluded algorithm is cryptographically weak.
- RSA PKCS#1 and SHA-2 digest AlgorithmIdentifier parameters may be absent or NULL. ECDSA signature parameters must be absent. Inner TBSCertificate and outer certificate algorithm identifiers must be semantically equal. Unexpected parameters, malformed DER envelopes, duplicate/reordered PSS fields, trailing values and empty/non-byte-aligned signature values are rejected.
- PSS absent/default message digest or MGF means SHA-1 and is rejected, including an empty parameter sequence. PSS salt must fit a nonnegative 32-bit integer; absent salt means 20, absent trailer means 1, and other trailers are rejected. Salt length is not used as a digest-strength proxy. MGF and message digests may differ only if both are in the supported SHA-2 profile. Native verification still determines key-specific PSS validity and provider interoperability; parser acceptance is not handshake evidence.
- The profile does not replace signature verification, path constraints, EKU, validity, public-key minimums, hostname validation, exact configured-root membership, download restrictions or the separation of outgoing presentation issuers from Collector trust. Applying a digest profile to a configured trust anchor is a configuration restriction, not a claim that its self-signature establishes trust. No Trusted Root/My installation or trust relaxation was introduced.
- Outgoing material checks cover the supplied client bundle; they do not assert a new inventory policy for ambient issuers extending the permitted presentation tail. Leaf-only/root-omitted and contiguous-segment contracts are unchanged. Revocation behavior is unchanged; this is not an OCSP/CRL implementation.
- Invalid configured material continues to fail closed with redacted errors. An existing factory re-reads material for each new client: a weak replacement is rejected and valid SHA-2 replacement restores creation. Already-created clients are not retroactively revoked by this change.
- Regression evidence distinguishes real startup/factory/selected-callback tests from synthetic DER parser tests. Nine SHA-1 cases genuinely failed against the previous production code; the test-only signer exists only to construct mathematically valid deprecated-signature fixtures.

Windows client issuer delivery remains a separate unresolved acceptance blocker. All canonical wire/independent-peer cases remain mandatory; this policy must not be represented as a fix for them. Until those local failures and external acceptance are resolved: **repository/local contract NOT passed; live production acceptance pending**. Replay identity and NuGet direct/transitive audit requirements are unchanged.


### OTLP mTLS: fresh-process client identity isolation (Round379)

The integrated `OtlpClientIdentityProcessTests` Gate now checks a separate security property: an actual OTLP factory connection must not cause a later connection with no configured client certificate to authenticate as that client. Each case executes the test assembly in a new .NET process, with random fixture certificates, a loopback-only peer, bounded output and deadlines, and verified child-process settlement. Both exact TLS 1.2 and TLS 1.3 and RSA/ECDSA run without OS skips. The donor is disposed before the unrelated connection starts. Donor and probe use different authorities/SNI and sockets but the same TLS protocol mask, revocation and default resumption settings, rather than a cache-key-changing workaround. The peer checks the generated identity in its validation callback and after a completed native TLS handshake and HTTP exchange; a missing callback, wrong donor identity, timeout or missing result fails the Gate.

Run `dotnet test tests/CodingAgent.IntegrationTests/CodingAgent.IntegrationTests.csproj --filter FullyQualifiedName~OtlpClientIdentityProcessTests` after normal locked restore and build. The test-only executable dispatcher is not an application entry point or a production runtime patch. There are 21 cases: eight actual-factory isolation regressions, four separate-process collection-only donor controls, four separate-process no-donor controls and five invalid-invocation controls. The actual-factory cases include both a normally unconfigured client and one whose certificate-selection callback explicitly returns null. Neither permits an inherited identity. Failed isolation remains an ordinary failed test, never an expected-failure pass.

On the current Windows/.NET 10.0.10 host, all eight actual-factory cases failed: the unconfigured connection presented the exact donor certificate and completed TLS and the synthetic HTTP request. All 13 controls passed. Upstream dotnet/runtime issue 132563 and pull request 132079 document a related Windows anonymous-credential cache defect and a runtime fix. These sources and the locally observed result do not establish that a currently approved servicing runtime fixes this host; no runtime version, binary, private native property or trust store was changed here. NuGet package vulnerability auditing does not replace this native/runtime behavior Gate.

This closes a missing regression-coverage gap, **not the runtime vulnerability**. The collection-only control is test evidence, not an approved production transport replacement: it does not establish delivery of the configured intermediate chain. The peer deliberately observes the exact random fixture leaf or absence and does not claim roots-only chain validation, independent OpenSSL verification, or real Collector acceptance. The existing 16 raw-wire and four independent-peer issuer-delivery regressions are unchanged; the cache defect has not been established as their cause. Do not suppress either set of failures, change the cache key merely to make this probe pass, install test roots, loosen validation, or replace the runtime with an unreviewed nightly. A supported fixed runtime or a separately reviewed identity-isolated transport must pass both identity and chain-delivery Gates on each intended deployment platform before acceptance.

Current stage conclusion: repository/local contract NOT passed; live production acceptance pending. `localContractPassed=false`; `productionAccepted=false`. Agent work remains active; CRM is outside this work.


### Key Vault per-attempt deadline result fencing (Round384)

The REST signing adapter now checks a monotonic per-attempt budget independently of timer delivery and cooperative cancellation. Checks bracket successful credential acquisition, the final shared-cooldown wait before HTTP dispatch, response stream opening, every body read (including EOF), stream/response disposal and canonical result publication. At or beyond the configured network timeout, a late otherwise valid result is rejected as transient; caller cancellation propagates without another retry. A result decoded immediately before the final check has its signature buffer cleared if that check rejects it.

Each retry receives a fresh attempt budget while the existing retry ceiling, shared Retry-After floor, local waiting budget and outer total-operation deadline remain in force. Transient status headers still update the shared cooldown even if they arrive after the local attempt budget; observed permanent HTTP statuses remain permanent. A timeout does not clear an authenticator's already-latched permanent fault. Response/stream ownership is settled before retry; this change neither abandons unfinished provider work nor releases an outer retained concurrency slot early.

The timer still requests cooperative cancellation. Monotonic checks prevent late success and unnecessary subsequent stages even if timer callbacks are delayed; they cannot forcibly interrupt arbitrary blocking credentials, streams or disposal code. An operation already committed before the final check boundary cannot be recalled. The existing bounded authentication layer remains responsible for caller-facing total deadlines and retained in-flight capacity.

Deterministic regression tests advance only the monotonic timestamp at credential/header/open/read/EOF/disposal boundaries, while the wall clock remains fixed. Caller-cancellation variants deliberately ignore the supplied token. A separate real-timer control waits for attempt cancellation before returning body bytes. Real ES256 fixtures exercise timely success, bounded retry with the same digest, temporary readiness drain and recovery through a fresh locally verified signature. These are local contracts, not Azure/Entra/approved-proxy or multi-Pod acceptance.

The 28 existing Windows TLS issuer-delivery and client-identity-isolation failures remain mandatory and unresolved. No trust roots, transport substitutes, runtime workarounds or new packages are introduced. Replay and NuGet direct/transitive auditing remain unchanged. Until all required local and live acceptance completes: repository/local contract NOT passed; live production acceptance pending.


### Entra token endpoint transient-failure recovery (Round385)

Azure.Identity can wrap a token endpoint HTTP failure in `AuthenticationFailedException` with a typed `MsalServiceException`, without any inner `HttpRequestException`. Treating every such response as a permanent workload-identity configuration error incorrectly latched receipt signing unavailable after an Entra outage. The REST signer now recognizes only the existing transient HTTP allowlist (408, 429, 500, 502, 503, 504) from that typed service status. It returns sanitized temporary unavailability after the configured retry ceiling; a fresh locally verified signature is still required before the authenticator reopens admission.

Credential response `Retry-After` headers use the existing shared monotonic cooldown, including the explicit server Date-relative floor when the local wall clock is ahead. This cooldown applies to subsequent calls and recovery probes, not merely the current retry loop. A floor outside the local waiting budget returns unavailable instead of retrying early. The Azure SDK's own retry and throttling behavior remains additional to the adapter retry ceiling and bounded by the existing attempt/outer operation deadlines; the adapter does not bypass the SDK throttle cache or abandon retained work.

Observed non-transient service statuses (including 400/401/403), unknown status, missing credentials and message-only errors remain permanent. An OAuth error string such as `temporarily_unavailable`, a diagnostic mentioning 503, or a nested transport exception cannot override a concrete non-transient service status. Caller cancellation still stops retries. No exception response body, assertion, token, tenant detail or request diagnostic is attached to the outward failure.

Local tests use the pinned real WorkloadIdentityCredential/MSAL stack with intercepting in-memory HTTP handlers to establish the wrapping and status behavior; instance discovery is disabled and SDK retries are reduced only in that fixture. Provider restoration is simulated, followed by real ES256 receipt verification. Separate typed-error tests exercise retry ceilings, shared floors, clock skew, cancellation and permanent-status precedence. These tests are not real Azure/Entra/proxy, token rotation or multi-Pod acceptance. No dependency, lockfile, Replay tuple, previous deadline fence or permanent-fault generation ordering is changed.

The 28 Windows TLS issuer-delivery and client-identity-isolation failures remain unresolved. Stage conclusion: repository/local contract NOT passed; live production acceptance pending. `localContractPassed=false`; `productionAccepted=false`.


### Workload Identity credential response byte boundary (Round386)

The production Workload Identity credential transport now enforces a fixed 64 KiB decoded HTTP entity-body limit before Azure.Core or MSAL response buffering. It applies to every credential response, including discovery metadata, successful tokens, OAuth errors and throttling responses. A declared Content-Length above the cap is rejected before consuming body bytes; missing or dishonest length cannot bypass the streaming limit. At most one overflow byte is consumed to distinguish an exact-limit body from a larger body. Automatic decompression remains disabled by the existing approved-proxy handler.

This closes a resource gap distinct from the existing 16 KiB Key Vault signing-response limit, which is unchanged. The pinned Azure.Core HttpClientTransport requests ResponseHeadersRead, and the MSAL HttpManager eventually materializes the response body as a string. Raising/lowering HttpClient.MaxResponseContentBufferSize alone would not enforce the streaming transport boundary. The real-SDK reproducer consumed a complete 256 KiB body for both token success and errors; an HTTP503 body was read twice by the SDK's own retry before the fix. The reproducer used the exact previous production transport construction with intercepted HTTP, not a live Entra service.

The new transport uses only public Azure.Core pipeline APIs and the existing locked dependencies. It preserves status and headers (including Retry-After and Date), settles the network body before exposing a bounded in-memory response, checks caller cancellation after reads/EOF/disposal, and disposes a rejected response without replacing the original failure when cleanup also fails. Its additional buffer is cleared on failure or response-stream disposal; this is not a claim that all Azure SDK token strings or internal copies are zeroized. The synchronous path performs synchronous reads, rather than blocking on asynchronous network I/O.

Oversized or invalid-length responses fail closed without body text and do not become transient solely because the HTTP status is429/5xx. In-limit typed Entra transient/permanent classification from Round385, bounded retry/cooldown semantics, Round384 attempt-deadline fencing, outer retained-concurrency ownership, proxy/TLS policies and local ES256 verification are unchanged. Recovery from a malicious oversized credential response requires operator investigation; do not loosen the bound just to restore readiness. Blocking/uncooperative native I/O is not forcibly terminated by this byte limit; existing total deadlines and retained slots remain necessary.

The 28 Windows TLS issuer-delivery/client-identity-isolation failures remain mandatory and unresolved. No trust roots, new packages, runtime substitutes, disabled tests or Replay changes are introduced. Production acceptance still requires real Entra/Azure/approved-proxy and multi-Pod acceptance in addition to the other deployment/service gates: repository/local contract NOT passed; live production acceptance pending.

Round386 stream ownership note: Azure.Core deliberately retains MemoryStream subclasses after response disposal. The bounded credential stream therefore composes its private MemoryStream; direct response disposal closes it, while ExtractResponseContent transfers ownership to the SDK caller until that caller disposes it. Sync/async regression assertions cover both paths; only the newly introduced buffer is cleared, not every SDK-internal copy.


### Round387 Windows OTLP explicit identity isolation (local validation)

The Windows OTLP factory selects exactly its configured private-key leaf through the public
`ClientCertificates` collection and `LocalCertificateSelectionCallback`. It no longer supplies
`ClientCertificateContext` to Windows TLS; the already-built complete presentation context is
retained by the certificate lease. Other platforms keep context-based presentation. This is an
application-level mitigation for the observed anonymous-credential identity inheritance on the
pinned runtime, not a runtime security fix, TLS-cache-key variation or trust-store workaround.
Protocol mask, revocation, resumption and Collector trust verification are unchanged.

Fresh-process identity gates cover disposed and live donors, RSA/ECDSA, TLS1.2/TLS1.3 and both
anonymous selection modes. Live donors must authenticate with the same configured identity again
after the anonymous exchange. Real wire-byte issuer inventory and independent roots-only peer
gates remain mandatory: explicit identity selection does not establish certificate-chain delivery.
Do not treat this mitigation as production acceptance or use it to suppress existing failures.
Current overall conclusion: repository/local contract NOT passed; live production acceptance pending.


### Round388: OTLP preparation must not publish client authorities into native stores

Windows OTLP uses the explicit single-leaf selection mitigation from Round387, but no longer constructs an unused `SslStreamCertificateContext` for that platform. On runtime 10.0.11 that constructor can persist presentation issuers into the CurrentUser or LocalMachine Intermediate Certification Authorities store before any TLS exchange, including when exporter baseline registration subsequently rejects a changed identity. The factory now retains the configured presentation leaf and issuer inventory in its existing certificate-material lease. It does not write CA stores or install trusted roots. Non-Windows transports retain the existing native certificate context, Collector trust callback, TLS mask and connection settings.

The regression observes this fixture's exact certificate DER identities in native CA and Root stores, not ambient chain contents or subject names. RSA/ECDSA and root-present/root-omitted cases cover successful construction/disposal, rejected initialization, real TLS exchange and material inspection. Original raw-wire and independent roots-only-peer assertions remain mandatory; an owned issuer inventory is not proof that Schannel transmitted those issuers. Existing Windows CA entries from older application runs are **not** automatically removed: the Agent cannot establish exclusive ownership of certificates also used by other applications. Operators must review prior deployment effects separately; never bulk-delete stores or install a trust root as a workaround.

Scope remains `repository/local contract NOT passed; live production acceptance pending`: the full Round388 integration run has **24 failures**, not only the 20 existing Windows issuer-delivery failures. Four previously passing mTLS cases also regressed: both HTTP versions of `ActualMtlsFactorySendsUsableClientPathWithIndependentTrust` and both protocols of `OtlpMutualTls_AuthenticatesClientIdentityOnRealTlsWire`. A fresh-process rerun reproduced all four. The candidate is **not accepted**; avoiding global-store publication does not establish compatibility, full-chain transmission, runtime-wide identity isolation or production acceptance. Do not add fixture issuers to the peer, install roots, weaken TLS validation or skip Windows to hide these failures. CRM and other user projects are outside this work.


### Round389: HTTPS enforcement at the mutual-TLS request boundary

Startup endpoint validation is still mandatory. In addition, the certificate-owning OTLP handler rejects every non-HTTPS request before dispatching it to the socket handler, on both synchronous and asynchronous send paths. The check uses the resolved absolute request URI, so HTTPS `BaseAddress` plus relative signal paths continues to work. A later caller supplying an HTTP URI or changing `BaseAddress` cannot silently send telemetry bodies or authorization headers in cleartext through a client configured for mutual TLS. The rejection has a fixed diagnostic without request data or an inner exception; redirects and proxies remain disabled and existing timeout, trust, identity and certificate-lease behavior is unchanged.

The regression uses a real bounded loopback HTTP receiver and synthetic secrets, checks no TCP connection and no body serialization on rejection, and retains authenticated HTTPS positive controls for both send paths and RSA/ECDSA. These controls pin the test client leaf and **do not** prove issuer-chain delivery. This is a send-boundary defense, not a claim that an external attacker can bypass the existing startup configuration validator. It neither fixes nor waives the 24 Windows integration failures recorded above. Current overall conclusion: `repository/local contract NOT passed; live production acceptance pending`.


### Round390: Windows WinHTTP chain-delivery diagnostic remains rejected

- A standalone archive-only canary pins stable `System.Net.Http.WinHttpHandler` 10.0.11 on SDK 10.0.400 / runtime 10.0.11. Its own lock and direct/transitive vulnerability audit are separate from the repository's 23 locks. No production transport or dependency is changed.
- Six fresh-process cases cover RSA/ECDSA with a single leaf or a retained PFX collection containing public-only intermediate certificates, with/without its public root. The independent Python/OpenSSL peer trusts exactly the client root and requires successful full-chain and rejected leaf-only reference controls. All six cases reject the actual WinHTTP client with missing-issuer error 20. Exact generated DER identities were absent from CurrentUser/LocalMachine CA, Root and My stores at all five read-only checkpoints; no global store writes or trust installation are performed by the canary.
- The peer now reports a bounded, passive TLS 1.2 Certificate-vector observation: certificate count and ordered DER SHA-256 only, never private keys, PEM, request data or exception text. Fragmented records/handshakes are supported, capture is capped at 256 KiB and 16 certificates, and parsing stops at ChangeCipherSpec. Observation failure is explicit and cannot override the independent OpenSSL handshake outcome. TLS 1.3 reports `not-applicable-tls13`, not a guessed plaintext chain.
- Integration assertions require the actual TLS 1.2 leaf/lower/upper fingerprints, allowing only the configured root as an optional fourth certificate. All existing HTTP success, TLS validation, no-store-publication and HTTPS-boundary assertions remain required. A parsed vector alone is not authentication or production acceptance.
- The canary is diagnostic evidence only, not a supported transport replacement or proof that every WinHTTP/native configuration is impossible. Two initial harness defects (multiple keyed certificates in the experimental PFX, then per-certificate clock drift) were corrected before the six-case matrix; raw failed attempts are retained and are not counted as transport results. Native-handle/memory-store variants were not run.
- The prior 24 Windows mTLS blocking failures include the four Round388 compatibility regressions; none is waived. Agent goal remains active, CRM and user projects are untouched, and generated material stays under `F:\kakou-agent-generated-archive-20260902`.

Current status: `candidateAccepted=false`, `localContractPassed=false`, `productionAccepted=false`.
Stage conclusion: **repository/local contract NOT passed; live production acceptance pending**.


### Round391: standalone Windows chain reproducer and strict evidence classification

The local source-only reproducer removes Agent, OTLP, HttpClient and third-party .NET package dependencies: public SslStream selects the single client leaf while the public-only issuer PFX collection remains alive. This packages the existing failing path for support, **not a new transport candidate or another PFX workaround**. Do not invoke the known store-publishing context constructor, install roots/issuers or publish the local draft without authorization.

`tools/ci/verify_otlp_chain_repro.py` recomputes the narrow TLS1.2 proof from an ordered leaf/lower/upper vector (optional exact root), both independent roots-only reference controls, an authenticated request/response, custom server validation, and empty exact-DER observations of all six stores at five stages. Merely completing a diagnostic or setting its success flag cannot pass. Exit 0 means only that local full-chain proof; exit 2 means missing/unproved chain delivery; exit 3 means invalid evidence or invocation. No exit accepts compatibility or production. Malformed/oversized/duplicate-key input, omitted checks, coerced booleans/integers, wrong certificate order and inconsistent producer claims fail closed with fixed redacted output. The unsigned local report is not an attestation.

The original isolated RSA/ECDSA runs each observed only the expected leaf and received OpenSSL verification error20, with no generated DER found in global stores. All source-only reproduction inputs and the unpublished support draft are classified under the existing generated archive; synthetic fixture keys and test output are kept separately outside the source-only bundle. This is diagnostic/support progress, not a production runtime fix. The 24 existing Windows mTLS failures, including four Round388 compatibility regressions, remain release-blocking. Replay identity, the 23 repository locks and direct/transitive vulnerability auditing remain unchanged.

Overall status: **repository/local contract NOT passed; live production acceptance pending**. Agent work continues; CRM and other user projects remain untouched.

### Round392: isolated managed-TLS client-chain candidate, not an exporter replacement

The Windows release blocker remains open. A distinct local candidate constructs the outgoing TLS `Certificate` message through public managed APIs from exact-pinned `BouncyCastle.Cryptography` 2.7.0 (upstream release commit `4007498b13582d90ee1eda5d9920c324428b98b3`). This package exists only in the generated archive's standalone canary, not in any of the 23 main projects. It does not use a Windows certificate context, PFX-backed Schannel presentation, private/native handles, global CA/Root/My writes or trust installation.

The fresh-process matrix contains 20 real exchanges: RSA/ECDSA x exact TLS 1.2/1.3 x complete chain, leaf-only, wrong Collector root, wrong DNS name and wrong private key. All four complete-chain exchanges authenticated against the independent OpenSSL roots-only peer, validated the server, and completed the small HTTP/1.1 request/response. Both TLS 1.2 positive exchanges passively observed exactly the configured leaf, lower issuer and upper issuer in that order. TLS 1.3 ciphertext is not treated as a plaintext certificate inventory; those two successes prove independent chain authentication and exchange only. Each case first requires a successful full-chain reference and a rejected leaf-only reference.

All 16 negative exchanges failed as required: missing client issuers produced OpenSSL verification error 20; wrong Collector trust or name was rejected before client credentials were selected; wrong private keys could not complete client authentication. Fresh fixture DER identities were absent from CurrentUser/LocalMachine CA, Root and My stores at all five read-only checkpoints. This is exact-fixture checkpoint evidence, not continuous surveillance of all store activity.

The archive-only candidate suite has 49 passing tests: 20 real-output contracts, 21 evidence-integrity/overclaim checks and eight real process-boundary checks. Public fixture DER hashes are recomputed independently. The existing repository peer (51) and SslStream evidence-validator (26) tests still pass. The rerun Windows targeted Gate remains 111 total / 87 passed / 24 failed / zero skipped, with every outcome unchanged from Round391. The full integration/Python suites and main build were not redundantly rerun for a documentation-only repository change; their Round391 results remain historical evidence, not newly executed Gates.

The standalone package has an exact lock, verified author/repository signatures and direct/transitive vulnerability auditing. The package-file SHA-512 and signed NuGet content hash are recorded separately: the former matches the cache file hash, and `dotnet nuget verify` recomputes the latter matching the lock and metadata. The 23 main project locks and their direct/transitive audit remain in force. None of these checks approves another TLS implementation in the production dependency graph. Initial prototype C# API-binding mistakes, Python API capitalization and evidence-preparation hash assumptions were corrected; original failures are retained, not hidden or counted as transport failures or intentional red tests.

**Adoption remains gated.** This is a raw-TLS plus minimal HTTP/1.1 feasibility prototype, not a drop-in `HttpMessageHandler` or general Collector certificate policy. It deliberately pins the synthetic server DER and one-certificate server presentation. Production integration must separately preserve HTTPS request identity/authority, SNI, exact ALPN/HTTP2/gRPC behavior, independent Collector chain/hostname/EKU validation, proxy and redirect refusal, donor-to-anonymous identity isolation, certificate-material rotation/disposal, synchronous and asynchronous cancellation, pooling, flow control and bounded resource use. Do not implement an implicit HTTP downgrade or change the existing peer trust/Windows failure expectations to adopt it. No live Collector or platform acceptance was performed.

All generated sources, fixtures, binaries and evidence remain categorized below the existing generated archive; only this runbook changed in the repository. Replay identity and production transport are unchanged. `candidateAccepted=false`, `localContractPassed=false`, `productionAccepted=false`: **repository/local contract NOT passed; live production acceptance pending**.

### Round393: SNI/ALPN candidate boundary and a rejected direct HTTPS adapter

The isolated managed-TLS candidate now preserves HTTPS endpoint authority, sends canonical DNS SNI, and requires an explicit HTTP1.1 or h2 ALPN before exporting client credentials. The unchanged Round392 binary failed the new strict SNI peer in both RSA/TLS1.2 and RSA/TLS1.3 red baselines. This change remains outside all 23 main projects; the production Windows transport is not fixed.

The final fresh 72-case matrix covers RSA/ECDSA x exact TLS1.2/1.3 x HTTP1.1/h2 x nine modes. Eight full-chain metadata cases passed: four fixed HTTP1.1 request/response exchanges and four h2 TLS handshakes with **zero HTTP2 application bytes**. Four TLS1.2 positives additionally observed the exact ordered three-certificate client vector. TLS1.3 proves independent roots-only authentication, not plaintext certificate inventory. All 56 ordinary negative cases rejected missing/wrong ALPN, wrong SNI, wrong server identity/root, leaf-only chain or wrong key. Protocol/trust negatives selected no client credentials. Five exact-fixture read-only checkpoints across all six CA/Root/My stores stayed empty in every case.

Eight additional real HTTPS adapter probes returned the managed TLS stream through SocketsHttpHandler.ConnectCallback while preserving HTTPS URI, authority and exact request version. Every peer observed a nested TLS ClientHello; HttpClient failed and PlaintextStreamFilter was not reached. Pinned .NET v10.0.11 source confirms that this path creates another SslStream for a generic returned stream and uses native SslStream metadata for HTTP2. This rules out that direct hook as the production adapter in the tested runtime, not every possible integration. No plaintext URI rewrite, fake native state or handwritten production HTTP2 parser was introduced. ALPN h2 selection alone is not HTTP2/gRPC interoperability.

The 34 C# endpoint policy checks and 103 archive Python checks passed (72 real-output contracts, 19 evidence mutations, three integrity checks and nine process boundaries). Existing peer/evidence-validator suites passed 51/26 checks. The newly executed Windows targeted Gate remains 111 total / 87 passed / 24 failed / zero skipped, with every outcome and duplicate-name multiplicity unchanged from Round392. Initial public-API compile mistakes, pre-handshake stream access, and two disposal-I/O harness errors in matrix-v1 are retained as real failures; the corrected final build-v5 and fresh matrix-v2 are canonical. They were not hidden or counted as intentional red tests.

Candidate locked restore, exact package signature verification and direct/transitive audit passed; main direct/transitive vulnerability audit and restore-boundary checks also passed. Main locks and Replay remain unchanged. This round does not approve the archive dependency for production. A supported HTTPS-preserving HTTP1.1/HTTP2 transport, general Collector trust, identity-aware pooling, rotation/key disposal, cancellation, backpressure and real gRPC/Collector/Linux evidence remain open. The 24 existing Windows failures still block release. Main build and full unit/integration/Python suites were not rerun for this documentation-only main-repository edit; Round391 full results remain historical.

Only this runbook changed in the main repository. All candidate source, fixtures, failed/corrected runs, tests and primary-source research were created directly in the classified generated archive; no user files were moved/deleted and no CRM work was touched. Agent work continues with `candidateAccepted=false`, `localContractPassed=false`, `productionAccepted=false`: **repository/local contract NOT passed; live production acceptance pending**.

## Round394 - OTLP send-time authority and URI boundary (2026-09-06)

The secure OTLP client now enforces URI userinfo/query/fragment and explicit Host restrictions at dispatch, after HttpClient resolves BaseAddress and merges default headers. Both synchronous and asynchronous sends reject before inner-handler network or content serialization. Presence is checked without parsing raw Host values: matching, malformed, empty, mixed-case and default headers are all rejected. Existing absolute-HTTPS refusal is retained. The fixed error never includes URI, header or body values; nothing is silently stripped or rewritten.

The pinned .NET runtime source derives HTTPS SNI/certificate-validation hostname from an explicit Host header. The old implementation was reproduced with 22 connected-and-serialized red failures before the runtime patch: 21 have completed affirmative TLS peer/body reports, including 6 observed SNI overrides, plus 4 valid controls. One synchronous fragment case sampled its peer task before a report was available; it is not counted as completed peer evidence. The exact same 26 new tests pass after the patch; with existing HTTPS controls, the authority Gate is 38/38. Valid URI-derived Host/SNI, body and authorization delivery, encoded path delimiters, and RSA/ECDSA identities remain covered by real local TLS controls. The test peer pins the client leaf: this is not full issuer-chain evidence.

Fresh Round394 execution (SDK 10.0.400 / runtime 10.0.11):

- Locked restore and full nonincremental main build pass with zero warnings/errors.
- Targeted: 137 total, 113 passed, 24 failed, 0 skipped. Existing 111 case outcomes and duplicate-name multiplicities match Round393.
- Unit: 2806 total, 2802 passed, 0 failed, 4 skipped; outcomes match Round391.
- Full integration: 3413 total, 2885 passed, 24 failed, 504 skipped. The old 3387 outcomes match Round391, normalizing only the known random-GUID display label. All 26 additions pass; no new failure/skip.
- Full Python: 4018 total, 3972 passed, 0 failed, 46 skipped. Current-attempt Kubernetes contracts, format, direct/transitive vulnerability audit for 23 projects, restore boundary and repository text hygiene pass.
- Main 23 NuGet lock files, restore policy and Replay occurrence/runbook-line inventory are unchanged. No main dependency was added and no certificate-store writes, private/native handles, URI plaintext rewrite, Windows skip or peer issuer enrichment was introduced.

This is not a configured-endpoint allowlist and does not repair the 24 Windows client-chain/compatibility release blockers. Round390 WinHTTP leaf-only behavior and Round393 generic-stream ConnectCallback nested TLS remain rejected paths; h2 ALPN-only negotiation is not HTTP2/gRPC application proof. Linux/real Collector and live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain pending.

Source remains in `F:\kakou`. Evidence, source backups/diff, research and organization records are classified under `F:\kakou-agent-generated-archive-20260902`, in the corresponding `round394-otlp-request-authority-boundary-20260906` directories. Only the eight attempt-identified Kubernetes generated files are moved back out of the source tree, with hash continuity; no user files are deleted or moved. CRM pause does not pause the Agent goal; CRM and other projects are untouched.

`candidateAccepted=false`; `localContractPassed=false`; `productionAccepted=false`; goal active.

**repository/local contract NOT passed; live production acceptance pending**


## Round395 - signed curl real HTTP2/mTLS feasibility and rejection boundaries (2026-09-06)

The archive-only candidate uses the official Windows curl 8.22.0_1 executable (LibreSSL 4.3.2, nghttp2 1.70.0), not Schannel and not private/native handles. Before extraction or execution, the package SHA-256 matched the official Windows download page and its minisign prehashed Ed25519 signature plus trusted-comment signature were verified with the distinct official curl-for-win public key. Twenty-one verifier contracts passed (two positive controls, nineteen negative mutations). This is local minisign verification, not live Sigstore/GHCR acceptance or a complete transitive native-component vulnerability attestation.

A new isolated Python/OpenSSL peer uses the maintained hyper-h2 parser for actual HTTP2 framing, HPACK, stream state and flow control. Its three dependencies are version/hash locked and installed from verified wheels only into the classified archive; PyPI metadata reported no vulnerabilities for those exact versions. The peer loads exactly one independent client root, never supplied issuers or default stores. Full-chain and rejected leaf-only reference handshakes run before each candidate exchange. Synthetic private-key fixture directories have restricted owner/SYSTEM ACLs; fixture certificates are absent from six CurrentUser/LocalMachine CA/Root/My stores at read-only checkpoints.

Executed evidence: eight smoke cases, a 48-case RSA/ECDSA x TLS1.2/1.3 x HTTP1/HTTP2 matrix, and four adversarial no-ALPN cases: 60 real loopback exchanges. The matrix includes eight full-chain successes, eight missing-issuer failures, eight wrong-Collector-root failures, eight wrong-name failures, eight non-followed redirects, four gRPC status-13 responses, and four strict-peer missing-ALPN failures. The full-chain HTTP2 cases transmit a 140005-byte unary gRPC request containing a valid deterministic OTLP protobuf fixture, receive the five-byte empty gRPC response frame and final grpc-status trailer, and traverse multiple DATA events beyond the initial flow-control window. These are real application bytes, not ALPN-only success, but not a .NET OpenTelemetry exporter integration or a live Collector. TLS1.2 success reports show the exact leaf/lower/upper certificate order; TLS1.3 proves roots-only authentication, not a plaintext certificate count.

Two production-disqualifying CLI behaviors were reproduced rather than hidden:

- Four gRPC error responses have HTTP 200 and curl exit 0 despite final grpc-status 13. Process success or HTTP status alone must never be mapped to exporter success.
- A strict peer rejecting absent ALPN only proves peer refusal. Four additional deliberately permissive peers omit ALPN yet accept real HTTP2/gRPC requests from curl; curl reports HTTP2 and exit 0. The chosen CLI invocation therefore does not enforce negotiated h2 before application dispatch. No main fail-closed policy was changed to accommodate this.

The new independent evidence verifier checks all 60 outputs and passes 33 tests, including 30 evidence-tampering/missing-proof rejections. It classifies neither gRPC status-13 nor no-ALPN exchanges as application acceptance. The archive-only locked restore/build pass without warnings/errors. Current direct/transitive NuGet audits cover the candidate and all 23 main projects, with no reported vulnerabilities; existing 51 roots-only peer and 26 reproducer-validator Python tests pass. The current targeted main Gate reuses the unchanged Round394 Release binaries: 137 total, 113 passed, 24 failed, zero skipped. Every case name, outcome and duplicate-name multiplicity matches Round394, with no normalization. No fresh full main build/unit/integration/Python result is claimed for this documentation-only repository edit.

Do not adopt this executable as a production HttpMessageHandler: ALPN admission, correct exporter/gRPC error semantics, persistent connection pooling, bounded concurrency/backpressure, cancellation/drain, rotation/disposal/identity isolation, deployment and complete native-component supply-chain review are not satisfied. The 24 Windows issuer/compatibility failures remain release blockers; the main factory, tests, 23 locks, restore/audit policy and Replay inventory are unchanged. This candidate supplies new feasibility and falsification evidence, not a production runtime fix.

Source stays in `F:\kakou`; all new code, binary, isolated environment, synthetic fixtures, research and results are classified under `F:\kakou-agent-generated-archive-20260902`, using `round395-curl-http2-mtls-canary-20260906` category directories and r395 build/scratch directories. No user files are deleted/moved; CRM and other projects are untouched. The Agent goal remains active.

`candidateAccepted=false`; `localContractPassed=false`; `productionAccepted=false`.

**repository/local contract NOT passed; live production acceptance pending**


## Round396 - persistent public TLS/HTTP2 worker and .NET bridge canary (2026-09-06)

This round implements an archive-only HttpMessageHandler candidate backed by a long-lived, per-origin/per-identity/per-trust-epoch Node worker. Node public TLS, HTTPS and HTTP2 APIs own the complete network stack. The handler does not return a TLS stream to SocketsHttpHandler, rewrite HTTPS as HTTP, manipulate private/native TLS handles, install global CA certificates, patch the runtime, or supplement the peer with issuers. The main Agent factory has NOT been switched.

The isolated Node v24.20.0 executable was executed only after its SHA-256 matched the unique win-x64/node.exe entry in the GPG-verified official SHASUMS256 manifest. The authorized signer fingerprint was cross-checked against official Node/release-keys sources; a modified-manifest negative failed signature verification. An initial MSYS path mismatch and a nonzero long-path GPG agent/import attempt are preserved as tool failures, not counted as successful custody. The successful route uses explicit dearmor/show-keys/gpgv with a dedicated keyring and short archive-only home, without user/global keyring installation. This establishes local artifact custody, not complete Node/OpenSSL/nghttp2 vulnerability, SBOM, licensing or deployment acceptance.

The new .NET bridge verifies the pinned Node binary digest, starts only its owned hidden worker with an environment allowlist (not inherited TLS/proxy/preload/keylog settings), uses bounded stdio frames/body/header/concurrency limits, retains HTTP status and gRPC trailers, and fails pending calls when the worker dies. The worker checks certificate authorization and exact ALPN in the public secureConnect callback BEFORE handing a socket to HTTPS or creating an HTTP2 session. EOF/shutdown also close sockets still handshaking, preventing late orphan sessions. No application success is inferred from process exit or HTTP 200.

Final executed matrix: 100 .NET-to-worker-to-independent-peer cases, 116 real loopback TLS connections and 136 HTTP requests. Coverage is RSA/ECDSA x exact TLS1.2/1.3 x HTTP1/HTTP2, including reusable complete-chain connections, missing-issuer/wrong-root/wrong-host rejection, non-followed redirects, no-ALPN rejection, response-size limits, two identity epochs, HTTP2 same-connection concurrency, per-stream cancellation, disposal/child death, GOAWAY reconnect, stream reset, and actual Grpc.Net.Client unary calls. The HTTP2 request is a 140005-byte valid deterministic OTLP-shaped gRPC message, traversing multiple DATA frames/flow control. TLS1.2 successful handshakes show the actual ordered leaf/lower/upper certificates. TLS1.3 never claims a plaintext certificate count.

Important distinctions from Round395: all eight deliberately permissive no-ALPN peers observe ZERO client application bytes and the worker records certificate verification followed by ALPN refusal. Under TLS1.3 the server can see EOF before its handshake completes because the client already rejected ALPN; a first verifier incorrectly required server-side completion. That failed observation and the first 100-case run remain intact; explicit public-callback counters were added and the complete matrix rerun, not relabeled. TLS1.2 also has independent completed-handshake/no-ALPN evidence. Four actual Grpc.Net.Client calls map grpc-status 13 to RpcException status 13; four missing-trailer cases fail with Cancelled, exactly as the pinned upstream implementation specifies. Four valid unary calls succeed with an empty response. These are real .NET gRPC calls, NOT an OpenTelemetry exporter or live Collector acceptance.

Gates: 58 independent evidence tests (one positive matrix and 57 missing/tampered-proof rejections), 29 worker IPC/policy/EOF/shutdown tests, plus the unchanged 51 roots-only peer and 26 reproducer-validator tests pass. Candidate first-lock generation is isolated to the new project, followed by locked restore and Release builds with zero warnings/errors. Current direct/transitive NuGet audits cover the 23 main projects and the one new candidate project, reporting no vulnerabilities. All 23 main locks are unchanged. The fresh main targeted invocation reuses the unchanged Round394 Release assemblies: 137 total, 113 passed, 24 failed, zero skipped; each test name, outcome and duplicate-name multiplicity exactly matches Round395 without normalization. No fresh main full build/unit/integration/Python pass is claimed. Fixture certificates are absent from six read-only observed CurrentUser/LocalMachine CA/Root/My stores; private-key parents are owner/SYSTEM restricted.

This is progress, not adoption. Remaining work includes the production OpenTelemetry HTTP/protobuf and gRPC exporter seam, a supported deployable worker artifact/launch policy, complete component supply-chain review, resource/handle cleanup under repeated identity rotation, process crash/backpressure/fragmented IPC stress, memory/secret lifetime, deadlines and pool draining under load, Linux/real Collector coverage, and full main factory/store/wire regression gates. The custom bridge currently buffers bounded request/response bodies and is not a general streaming handler. It is not justified to remove or skip any of the 24 current Windows release-blocking failures.

All new source, research, executable, evidence and synthetic fixtures remain classified inside F:\kakou-agent-generated-archive-20260902 using round396-persistent-http2-helper-20260906 and r396/g396 build/scratch directories. Source stays in F:\kakou; no user files were moved or deleted, no global runtime was installed, CRM and other projects were not operated. The Agent goal stays active.

`candidateAccepted=false`; `localContractPassed=false`; `productionAccepted=false`.

**repository/local contract NOT passed; live production acceptance pending**


## Round397 (2026-09-06): actual OpenTelemetry exporter seam and bounded worker resource cleanup

This remains an archive-only candidate, not a replacement for the main Windows transport. The main targeted Gate was invoked again using the existing Round394 Release assemblies: 137 total, 113 passed, 24 failed, zero skipped. Names, outcomes and duplicate-name multiplicity match Round396 exactly. No fresh full main build or full-suite pass is claimed.

The pinned official OpenTelemetry .NET core-1.17.0 source confirms that desktop HttpProtobuf uses synchronous HttpClient.Send, while the HTTP2 exporter blocks on SendAsync. The candidate now implements Send with context-free continuations. OTel's default HTTP1.1 RequestVersionOrLower is satisfied by selecting exactly HTTP1.1; the helper still enforces exact negotiated ALPN and never downgrades or falls back to HTTP. Real exporter subclasses observe base.Export results using public SDK APIs and retain the proper ParentProvider/resource relationship; neither ForceFlush nor HTTP200 alone is considered success.

The final actual-SDK matrix contains 112 cases: RSA/ECDSA, exact TLS1.2/1.3, HttpProtobuf/Grpc, None/GZip, complete chain versus leaf-only/wrong-root/wrong-name/no-ALPN/redirect/server-error. Three real Activities and a real Meter counter are exported per case. Sixteen valid cases return five actual ExportResult.Success results each; all96 negative cases report Failure. The independent roots-only peer decodes 240 actual requests (including valid requests answered with errors/redirects) using pinned official generated OTLP protobuf classes. It retains the synthetic wire payload, rechecks its hash, and verifies span IDs, trace IDs, resource, scope, tags, metric sum7, compression and actual response status. TLS1.2 sees exactly leaf/lower/upper; TLS1.3 never fabricates a cleartext certificate count. All16 no-ALPN cases write zero client application bytes.

The bridge now counts active calls, stops admission, cancels/terminates only its owned worker, waits for active/queued calls plus reader/stderr tasks, observes exit, and disposes Process, redirected pipes, CTS and semaphores. It does not dispose primitives underneath in-flight users. Dispose has a five-second wait bound; a foreign content stream that ignores cancellation remains a failure, not an asserted clean exit. Four lifecycle runs cover144 alternating-identity epochs and48 malformed-initialization failures, with idle disposal,12 active/queued calls, worker death and concurrent idempotent Dispose. No GC.Collect is used. After warmup the four handle-count spreads are7,7,9,3, below the predeclared24 bound. This is a short local handle test, not a heap plateau or production soak guarantee.

The original100-case transport regression passes with the cleanup flags independently checked. Final evidence tests:51 OTel/lifecycle,61 transport (the previous58 plus three cleanup-proof rejection tests),29 worker IPC, and the existing51 roots-only peer plus26 reproducer tests. Candidate locked restore and Release build pass with zero warnings/errors. Current direct/transitive vulnerability audits cover23 main projects plus the candidate and report no vulnerabilities. All23 main locks remain unchanged. The signed93MB Node runtime is reused read-only from sealed Round396; no duplicate runtime or global installation is created. Python wheels are pinned/hash-checked in a private classified venv; empty PyPI vulnerability metadata is not a complete supply-chain review.

The original runs and final reruns remain separately labeled. Forty execution-source/binary files were hashed before the final diagnostic runs and verified unchanged afterward; this is local custody, not external attestation. Synthetic fixture parents retain owner/SYSTEM ACLs, six certificate stores are only read, and the final observation finds no fixture certificate or active candidate process. All new artifacts stay classified below F:\kakou-agent-generated-archive-20260902. CRM, other projects and unknown user files are untouched; nothing is moved or deleted.

Remaining blockers include main24 Windows mTLS failures, explicit .NET sync policy/cancellation coverage, production batch-export load/shutdown, IPC fragmentation/duplicate properties/backpressure and partial-frame cancellation, secret-buffer lifetime (including cancellation before acquiring the writer), deployable signed-worker policy, complete component supply-chain review, Linux/real Collector and live-platform acceptance. Main factory adoption and complete main Gates must follow, not precede, these checks. The Agent goal remains active.

`candidateAccepted=false`; `localContractPassed=false`; `productionAccepted=false`.

**repository/local contract NOT passed; live production acceptance pending**


## Terminal OpenTelemetry shutdown and in-flight export ownership (Round400)

After business hosted services stop, AgentTelemetryShutdownService now calls the actual trace and metric provider Shutdown APIs, in that order, within the existing shared ShutdownFlushTimeoutMilliseconds budget. It no longer uses ForceFlush as the host-stop boundary. In the pinned SDK, a trace batch can already be removed from the queue while its synchronous exporter is still executing; ForceFlush may return true at that point. Metric ForceFlush also does not terminate the periodic export worker.

The provider adapter is terminal, not an on-demand flush API. Do not invoke it while business work is still admitted. A normal completed shutdown drains admitted trace batches, performs the metric worker's final collection, and stops both workers before DI disposal. Existing single-flight StopAsync ownership, cancellation checks, shared remaining-budget calculation, bounded asynchronous redacted diagnostics, and reverse hosted-service stop ordering remain intact. A timed-out or failed callback is reported without retrying the provider or blocking on logging.

Shutdown success means that the SDK lifecycle call completed successfully, not that any particular span/metric reached durable collector storage. The tests include exporters returning Failure; worker completion and delivery outcome remain distinct. The caller cannot impose a process-hard deadline on an arbitrary synchronous exporter or logging-provider Dispose. A timed-out worker may remain active until the real transport deadline/callback completes; existing controlled termination and live shutdown acceptance are still required. Do not detach provider work into an unowned fire-and-forget task to make StopAsync appear bounded.

Regression coverage uses real BatchActivityExportProcessor and PeriodicExportingMetricReader workers, controlled in-flight callbacks, Host.StopAsync, final metric values, export failures, queued partial batches, repeated stop, a live periodic worker followed by no further scheduled collections across four intervals, and disposal counts. The pinned metric SDK still permits explicit ForceFlush after Shutdown; terminal ownership is an application lifecycle rule, not revocation of that SDK API. Readiness tests deliberately use ForceFlush before shutdown to observe failed exports rather than interpreting Shutdown as a delivery result. The existing shared-budget, cancellation, blocked logger and reentrant-stop tests remain applicable. These tests use synthetic exporter callbacks; they do not assert real Collector/network durability or cure the separate Windows client-certificate-chain failures.

Current stage: repository/local contract NOT passed; live production acceptance pending. No production acceptance is inferred from the lifecycle regression suite.


## Classified Kubernetes manifest-gate output (Round401)

By default the manifest gate still publishes `artifacts/kubernetes` below the validated repository. For an external classified output, set `CODING_AGENT_KUBERNETES_ARTIFACT_ROOT` to an existing absolute physical directory disjoint from the repository, and set `CODING_AGENT_KUBERNETES_ARTIFACT_ATTEMPT_ID` to a fresh explicit ASCII attempt identifier before running the gate and its consuming tests. The gate creates the `kubernetes` child exclusively: an existing child is rejected, not cleaned or reused. Create a new dedicated parent for each run and retain earlier evidence. An empty, relative, missing, overlapping or reparse-point root is rejected; there is no fallback to repository artifacts when an override is configured.

Both Windows PowerShell and Bash gate entrypoints use this environment root. The artifact lifecycle CLI also accepts `--artifact-root` on prepare/complete/fail/finalize/verify; when using that CLI option directly, pass the same root to every lifecycle command and export the matching environment value for consuming .NET tests. An explicit CLI option overrides its environment default. The external parent is an operator-selected local evidence location, not an authenticity or production-acceptance credential.

The test reader still validates the repository source root, requires the selected artifact and gate-status files, checks the schema and passed state, exactly one matching record, positive length and SHA-256, and rereads gate status to detect a changing publication. For a configured external root it additionally requires the producing attempt ID and rejects directory/file reparse points; missing evidence or a wrong attempt cannot select stale repository output. Existing workflow defaults and mandatory artifact contracts remain intact. Logical `artifacts/kubernetes/...` labels in toolchain evidence name artifact roles; the physical location is the explicitly configured parent, and gate-status binds the actual child files.

A successful local render/schema/lint gate is not live Kubernetes admission, CSI, network-policy, SQL, or production rollout acceptance. Current stage: repository/local contract NOT passed; live production acceptance pending.


### Operator TLS leased callback authority

Retained certificates are custody, not authentication authority. The leased
client-certificate callback requires a live, unreleased lease on the current
non-retired generation and a non-disposed provider. UTC and monotonic deadline checks run at validation admission and completion.
A delayed reload loop cannot grant a stale callback; rotation or disposal racing a
successful native chain result must reject it. Same-identity successful revalidation
and last-known-good within the existing budget remain supported. Trust roots and
certificate validation policy are unchanged.

The state lock is not held across native chain validation. Each admitted validation
retains its own private material custody until its finally block settles. Retiring or
releasing a connection does not dispose certificates still in use by any validation.
Connection lease counts do not include private validation custody; zero connection
leases alone therefore does not prove physical native validation settlement. No new
queue, retry, native validation timeout or connection-abort completion guarantee is
introduced. Existing retirement/cleanup failures remain authoritative.

Run the existing operator TLS lifecycle/wire controls plus
OperatorTlsValidationAuthorityTests and OperatorTlsValidationCustodyTests. Managed
callback and deterministic race tests are not live handshake or revocation receipts.
Keep the 16 raw TLS1.2 presentation tests and four independent roots-only peer tests
mandatory even when Windows failures are reproduced on the unchanged baseline.
Do not suppress them or reclassify failures as acceptance. Repository/local contract
NOT passed; live production acceptance pending.


## Experimental IPC outgoing buffer ownership (Round560)

The experimental Node HTTP bridge and its shared control-frame writer are compiled
only into the integration-test project, not into the production Agent assembly or
package. This is an isolated qualification increment, not an enabled transport.
Do not point production credentials or traffic at it. The worker's inbound JSON
admission, complete IPC schemas/lifecycle, runtime/script supply chain and actual
exporter/platform qualification remain incomplete.

The outgoing writer now acquires its semaphore before serializing a frame. An
already-canceled or queued-and-canceled sender does not create a serialized copy.
Once a byte array is returned by serialization, the writer owns it until its
finally block clears it before releasing the acquired permit, including oversized
frames, cancellation during serialization, stream acquisition failure, partial
I/O failure and successful dispatch. Any exception after I/O begins invokes the
broken-worker callback; an ambiguous partial frame is not deliberately reused.
Callback failure still executes the clearing/release finally. These guarantees
cover returned byte arrays only, not immutable credential strings or serializer
internals. They do not establish complete process-memory secret erasure.

The 2 MiB frame limit, LF delimiter, TLS trust/identity/authority policy and Replay
tuple are unchanged. The process-free WorkerControlFrameWriterTests exercise the
real bridge's pre-I/O admission without construction and instrument the writer
with synthetic buffers and partial-write streams. The frozen 26 cases passed
after the fix. Restoring the original bridge and mechanically extracted original
writer reproduced the same 16 failures; omitting zeroization produced 17 failures;
restoring the candidate passed all 26 again. These negative controls are local
regression evidence, not TLS wire, live collector, memory-dump or production
acceptance evidence.

Keep the existing 20 Windows TLS failures mandatory and visible. This increment
does not repair the worker's 21 previously observed strict inbound-control-frame
failures and does not change the production transport factory. Repository/local
contract NOT passed; live production acceptance pending.


## Experimental worker startup budget (Round561)

Experimental bridge startup now uses one five-second budget for initialization
writing and readiness, instead of starting the readiness timeout only after a
potentially blocked write. Caller cancellation can reject creation before runtime
launch and can stop the initialization/readiness wait. Deadline expiry remains a
failure; a late write or ready result cannot turn it into successful startup.

Ending a wait is not proof that initialization I/O has stopped. The bridge retains
the actual initialization task, observes its outcome and the readiness outcome,
and joins them during cleanup before disposing streams, semaphores or lifetime
state. Its existing cleanup wait remains bounded; an operation that does not
settle remains owned by the background cleanup rather than being labeled clean.
The startup budget does not bound synchronous runtime hashing/process creation,
and the existing disposal wait can add time after startup failure. It is not a
universal five-second process-launch-and-reclamation guarantee.

WorkerStartupBudgetTests use controlled one-shot time to exercise timeout, caller
and lifetime cancellation, one shared budget, late completion and failure
propagation. The existing26 frame-buffer ownership cases remain mandatory.
The explicit test-executable --worker-startup-process-probe additionally uses an
operator-supplied already-pinned Node runtime and a synthetic no-network fixture
that stalls stdin, delays draining without becoming ready, or announces a fixed
ready marker. The fixture does not parse JSON or replace the unqualified worker.
The retained-write mode uses a controlled pending task on a real owned bridge to
prove cleanup waits for initialization custody; it is not a claim of kernel I/O
that remained blocked after child exit. The probe may stop only the child whose
parent marker, creation time and executable identity it has verified.

Local fault probes reproduced both startup stalls on the unchanged parent-commit
bridge and terminated each owned child. The candidate timed out both faults and
returned process/resource counts to zero; normal startup/disposal passed. Omitting
the initialization join is separately detected by the retained-write probe.
These are explicit qualification probes, not automatic Node installation or a
production transport switch. Complete IPC/runtime supply-chain qualification, the
21 known inbound-control-frame failures,20 mandatory Windows TLS failures and
live platform acceptance remain unresolved. Repository/local contract NOT passed;
live production acceptance pending.


## CI storage reserve: read-only mount rejection

`tools/ci/check_ci_storage_reserve.py` also requires valid `statvfs.f_flag`
metadata and the platform's `os.ST_RDONLY` bit. A read-only mount, missing mount
flags, or an unavailable/invalid read-only-bit definition is reported as
`unavailable`, so the CLI exits nonzero even when byte and inode reserves are
otherwise sufficient. The existing JSON schema and sanitized role-only output
are unchanged. Every required volume is still inspected independently at all
four existing workflow checkpoints; the after-mandatory-SQL check still runs
when the mandatory test command fails.

The fixed floors remain 1 GiB of caller-available bytes and 10,000
caller-available inodes. Other mount flags do not waive these floors. This is a
read-only preflight, not a write probe, cleanup operation, artifact-retention
quota, or proof of future write access: per-directory permissions, per-user
quotas, remounts, consumption races and within-phase growth can still prevent
writes. Never interpret a passing reserve check as recovery from ENOSPC or as
production acceptance. Direct/transitive NuGet audit and mandatory test
selection remain enforced independently.

The local regression suite simulates Linux mount flags and checks rejection,
missing/invalid metadata, every phase/volume and use of the platform bit. It is
not evidence from a real read-only Linux mount or a hosted runner. That runtime
acceptance remains pending. The Python mount-flag contract is documented at
<https://docs.python.org/3/library/os.html#os.statvfs>.


## Pushed-image evidence: strict bounded JSON admission

The existing release pushed-sandbox gate reads Docker image-inspect evidence
through `tools/ci/validate_pushed_image_reference.py`. Admission is limited to
4 MiB of UTF-8 JSON and 64 nested object/array containers, counting the root
array. The byte limit bounds the actual binary read; the nesting check runs
before JSON materialization and ignores delimiters inside escaped strings.
Malformed/unsupported JSON, duplicate decoded member names at any depth
(including unused metadata), non-standard NaN/Infinity constants and floating
point overflow to infinity are rejected. Identical duplicate values are not an
exception. Failure diagnostics for these parse checks do not echo keys/values.

The existing exact-reference, Linux/amd64 and image-identity checks and the
`coding-agent-pushed-image-reference-evidence/v1` output schema are unchanged.
Rejected input exits nonzero and retains `validationPassed=false` with the
expected immutable subject, not a successful image projection. If writing a
success receipt fails, the attempted failure receipt also resets that flag and
removes the image projection. A second persistence failure remains fatal; no
receipt durability is claimed when the filesystem cannot accept the write.

The regression module `tools/ci/tests/test_pushed_image_evidence_json.py` is
included by the existing production/release unittest discovery. It checks
nested/escaped duplicates, numeric and resource limits, string escaping,
unchanged valid evidence, existing identity rejection and CLI failure receipts.
The Python JSON reference documents the default last-value behavior and the
`object_pairs_hook`, `parse_constant` and `parse_float` controls used here:
<https://docs.python.org/3.12/library/json.html>.

These checks do not authenticate an inspect file, eliminate filesystem races,
verify registry content or replace Docker runtime tests, artifact custody,
GHCR/OIDC/Sigstore validation or production acceptance. Do not raise a bound or
weaken parsing to make unexpected release evidence pass: investigate the input
and runner first. NuGet direct/transitive audit and Replay are unchanged.

## Browser SSE generation ownership and obsolete status responses (Round 564)

Each browser job-event connection owns a generation, its abort controller and
its reconnect wait. Stopping/replacing that connection also revokes its pending
completion ownership, including reconnects to the same job after credential
changes. Responses from an obsolete generation must not advance the resume
cursor, render progress/results, clear active-job recovery state, invalidate
current credentials or cancel a replacement reconnect/completion.

The console checks ownership after asynchronous connection/status reads and at
event callbacks. The reader checks its owned AbortSignal before/after reads and
between buffered frames; cancellation still cancels the reader and releases its
lock. Attempt teardown aborts only the owned controller, never a replacement's
controller. Completion uses an identity token, not a shared boolean that a late
failure could clear. Generation-owned status reads defer HTTP 401 side effects
to the fenced caller; other JSON calls retain automatic credential invalidation.
A current 401 still pauses recovery without cancelling the backend job.

The existing CI Node entry point `tools/ci/tests/browser_sse_event_contract.test.cjs`
loads `browser_sse_generation.test.cjs`, which executes the complete production
`app.js` in an isolated VM with deferred reads/responses and virtual timers.
Coverage includes same/different-job replacement, real JSON authentication
handling, completion ownership, pending/buffered reads, native ReadableStream
cleanup, current completion, watchdog retries and existing fail-closed limits.
These are deterministic local JavaScript contracts, not real browser, network,
server or deployment acceptance. Run the existing Node entry point and both
production script syntax checks; do not treat a green local subset as a full Gate.

Reference algorithms: WHATWG DOM AbortSignal (`throwIfAborted`) and WHATWG
Streams reader cancellation/release, in the official `whatwg/dom` and
`whatwg/streams` GitHub repositories. This change does not replace the backend
job authority, alter SSE canonical IDs or Replay tuples, relax protocol limits,
change retry classification, or modify NuGet direct/transitive audit policy.

For live validation, delay an old stream read and status response, reconnect to
the same job with valid credentials, then release the delayed responses. Only
the current connection may update cursor/UI/recovery state; a current 401 must
still require reauthentication. Repeat with job replacement, terminal status,
watchdog timeout and protocol failure. No live browser/deployment run is claimed
by the repository tests. Overall acceptance still depends on the outstanding
mandatory runtime, CI/supply-chain and live production Gates.

## Idle-console tab recovery ownership (Round 565)

Restoring the remembered active/last job is a background read, not permission to
replace a newer user run. The console now starts tab recovery only while idle.
Every restoration captures its request sequence, credential generation and
event-stream generation. All must still match, and the console must still be
idle, before applying a result/error or continuing from active-job lookup to
last-job fallback. This also covers a newer run that starts and finishes before
the old response returns: being idle again does not revive the old request.

The latest restoration owns the result when multiple recovery calls overlap.
A credential replacement or stream stop revokes outstanding recovery, even if
no job has started. Obsolete responses cannot render old results, attach old
progress streams, clear active/last recovery keys, invalidate current credentials
or start fallback reads. Recovery status requests defer HTTP401 effects to their
ownership-checked caller; a current401 still requires authentication without
purging the remembered job. Current active-job recovery, terminal history and
missing-active-job fallback remain supported.

`tools/ci/tests/browser_tab_recovery.test.cjs` runs through the production Node
entry point alongside all prior browser/SSE tests. The shared
`browser_control_plane_harness.cjs` evaluates the complete production script;
the recovery tests use the real API fetch/JSON/error pipeline with deferred fake
network responses. They cover pending/assigned/finished user runs, both storage
keys, overlapping idle recoveries, credential replacement, stream stop and
current successful/unauthorized/missing-job recovery. This is local JavaScript
contract evidence, not rendered-browser or live HTTP/server acceptance.

The official React documentation repository's data-fetching effect example
illustrates ignoring obsolete async results to avoid response-order races
(`reactjs/react.dev`, `useEffect` reference). This console remains vanilla
JavaScript; no React dependency was added. Its multiple recovery entry points
require explicit request and lifecycle ownership, not merely a component cleanup
flag. Run the existing Node entry point and production script syntax checks;
do not weaken authentication or treat this subset as full production acceptance.
NuGet direct/transitive audit policy and Replay tuple are unchanged.


## Browser Job assignment: pending submission is not the historical Job

When creating or retrying a Job, the console retains its remembered Job ID for
an explicit retry if submission fails. That historical ID is not the active
identity of a request which has not yet returned a Job response. A separate
pending-assignment state now prevents cancellation and event-stream connection
against that historical Job while waiting for response headers or body parsing.
Starting a run revokes previous event-stream and completion ownership immediately.
The cancel button stays disabled until `beginJob` installs the accepted Job ID;
only then may credential reconnect and cancel operations address that Job.

This applies to both normal submission and retry. Retry still addresses the
remembered parent Job, not a cleared/null ID. Successful acceptance updates both
active/last storage keys and enables cancellation. Rejection leaves history
available for an explicit retry, without automatically resubmitting or cancelling
anything. Current HTTP401 handling remains fail-closed. Clearing/replacing a
credential during pending assignment does not reconnect the historical Job; an
already accepted active Job continues to support credential reconnection.

`tools/ci/tests/browser_job_assignment.test.cjs` runs the complete production
script through the shared VM harness and actual HTTP helpers. The production
Node entry includes29new regressions covering create/retry, delayed headers/body,
programmatic cancellation despite a disabled button, connect/clear credentials,
stream ownership revocation, accepted-Job operations, first submission, failed
submission history and duplicate-submit guards. Existing123tests remain intact.
These tests use a fake DOM, deterministic deferred HTTP responses and recorded
SSE attachments, not a rendered browser or live server. They do not validate the
Job-response schema or ambiguous network-failure recovery. Ownership of late
cancellation responses is covered by the cancellation-receipt section below.

No NuGet dependency/audit setting, Replay tuple or workflow gate is changed.
Full repository and live production acceptance still require the outstanding
runtime, hosted CI, supply-chain and environment validations.


## Browser cancellation receipts: run and credential ownership

A cancellation POST can finish after the console has completed a Job, started a
new submission, rebound even the same Job ID, or replaced its credential. Its
late success/error/HTTP401 must not update the replacement console, release a
new cancellation request, or invalidate replacement authentication. Cancellation
now owns an identity token separate from the SSE connection generation. Starting,
ending or assigning a run and replacing/clearing a credential revoke that token.
Both the success and error paths check ownership before any UI/auth side effect;
HTTP401 handling is deferred to that current caller and remains fail-closed.

A duplicate programmatic cancellation is suppressed while its request is in
flight and after acknowledgement. A current failure releases ownership for an
explicit retry; credential replacement also releases the obsolete request and
re-enables cancel for an assigned active Job. No automatic retry, fallback
mutation or backend cancellation is introduced by changing console state. A
late receipt being ignored does not mean its original server-side POST was undone.
The existing server scope, owner and idempotency behavior is unchanged.

SSE stopping/reconnecting alone does not revoke cancellation ownership: the same
run may still receive a valid cancellation acknowledgement or current401 while
its progress stream changes. Do not couple mutation receipts to the stream's
reconnect generation. An acknowledgement is not authoritative Job completion;
active Job recovery remains until the existing terminal-status path completes.

`tools/ci/tests/browser_job_cancellation.test.cjs` contributes59actual-app VM
regressions to the existing production Node entry. It exercises delayed headers
and body parsing, lifecycle replacement including the same Job ID, replacement
credentials/cancellation requests, HTTP and network failures, duplicate submits,
explicit retry and current same-Job stream reconnection. Prior152tests and the
shared harness remain unchanged. Fixtures execute the actual HTTP helpers with
fake responses and record SSE attachments; they are not real-browser, live HTTP
or server cancellation acceptance. Cancellation-disposition interpretation and
receipt validation are addressed below in Round569; ambiguous mutation recovery
remains separate work.

NuGet direct/transitive audit policy, lockfiles, Replay tuple and server mutation
contracts are unchanged. The passing browser subset is not full repository or
live production acceptance.


### Read-side Job snapshot validation (Round568)

The browser validates successful Job GET responses before inspection, completion
(including an already-fetched snapshot), or active/last-Job restoration can apply
state. Each response must be an object with a canonical-format GUID matching the
requested Job (case-insensitive), a declared `AgentJobStatus` string, and a boolean
`isTerminal` agreeing with Succeeded/Failed/Cancelled. A non-null result must be an
object with a GUID Run ID and a declared `AgentRunStatus` string. Non-null message
and failure text must be strings. Enum spelling follows the checked-in controller
and its default System.Text.Json string-enum converter; numeric or unknown enum
values are not silently treated as running. Unknown metadata remains compatible.
This validates the control envelope and result identity/status header, not every
nested result, patch, validation, conversation or approval field.

Ownership checks still precede validation effects. An obsolete response cannot
pause a replacement run, erase its recovery keys, display a protocol error or
invalidate replacement credentials. A current invalid snapshot is not evidence
of backend completion or failure. The completion path and SSE EOF status probe
pause protocol retries, preserve the active Job, and offer explicit reconnection.
Idle restoration preserves its keys and reports the protocol error; a malformed
active response cannot silently fall back to unrelated history. An authoritative
current404 and current401 keep their existing missing-Job/authentication behavior.
No backend mutation, implicit cancellation or automatic submission retry is added.

The production Node entry includes `browser_job_snapshot.test.cjs`:157new tests
plus211prior tests. The older SSE and restoration fixtures now carry real GUIDs,
server enum spelling, and result headers; their behavioral assertions are kept
(the fixture strings changed, so those files are not byte-identical). Tests use
the complete actual browser script, real HTTP helper functions with fake responses,
and simulated DOM/timers, not a running browser or live backend. Static checks
also compare the declared8Job/12Run enum values, without executing .NET.

At Round568, mutation schemas remained separate work; cancellation receipts are
addressed below in Round569. Create/retry schemas, ambiguous submission recovery,
full nested-result validation and late conversation rendering remain separate work. NuGet audit configuration and23lockfiles, Replay tuple, server contracts
and cancellation/SSE ownership rules are unchanged. This passing subset does not
resolve the full runtime, supply-chain, archive quota or hosted acceptance gaps.


### Cancellation receipt validation and truthful acknowledgement (Round569)

A successful cancellation POST is not proof of stopped execution or rollback.
The browser now explicitly retains the response metadata, validates it after
cancellation ownership checks, and requires the checked-in controller contract:
HTTP200, a matching validated Job snapshot, a boolean `cancellationRequested`,
`Cancellation-Disposition` in Accepted/ExactReplay/TerminalReplay, and
`Idempotency-Replayed` exactly true for ExactReplay and false otherwise. Missing,
combined, noncanonical or inconsistent header values fail closed. The HTTP helper
still returns only the body by default; its metadata opt-in is not a fetch option.
HTTP404 with ExactReplay remains a failure, not a successful Job receipt.

The UI distinguishes acceptance, a historical exact receipt, and an existing-state
receipt. For nonterminal snapshots it says final stopping/rollback results still
need confirmation; for terminal snapshots it reports the declared state without
attributing rollback to this request. It does not render a result, clear recovery
keys, finalize the Job or start another request from the mutation receipt. Final
state remains the responsibility of the separately validated read-side lifecycle.
In particular, `CancelLocalAsync` can return TerminalReplay with a still-running
Job and `cancellationRequested=false`; the browser must not infer terminal state
from that disposition or reject the actual local-manager shape. Backend semantics
are unchanged and not runtime-qualified in this round.

A malformed2xx receipt is uncertain: the server may already have processed the
request. The browser keeps the cancellation ownership token and disabled cancel
button, retains active/last Job recovery and credentials, warns the operator to
query state, and neither retries POST nor starts an automatic GET/reconnect. An
existing SSE stream may continue; stop/reconnect of the same Job stream does not
revoke cancellation ownership. A lifecycle or credential replacement can revoke
it, permitting a subsequent explicit cancellation, not an automatic retry.
Obsolete receipts have no UI/auth/recovery effects. Existing current401 handling
and explicit HTTP/network-failure retries are preserved. This does not solve
ambiguous transport failures, full nested-result trust, or create/retry receipts.

The production Node test entry includes96new receipt cases plus368prior tests.
Coverage includes all3dispositions across8Job states,29invalid receipt variants
at both header/body delay points, lifecycle/credential races, stream ownership,
metadata opt-in and replayed404. Legacy cancellation/assignment fixtures now use
HTTP200 with proper Job/disposition/replay fields; cancellation success-message
assertions reflect the truthful wording, retaining their behavioral assertions.
These tests execute the actual app script and HTTP helpers with fake responses,
DOM and timers; they are not a browser session, .NET run or live HTTP acceptance.
NuGet direct/transitive audit policy,23lockfiles, Replay tuple and server/model
contracts are unchanged. This is a passing bounded subset, not full acceptance:
repository/local contract NOT passed; live production acceptance pending.


### Create/retry receipt validation and uncertain submission (Round570)

Historical note: Round571 below supersedes the in-memory-only uncertainty and
HTTP/network-error behavior described in this section.

Before adopting a new Job, the browser validates the actual submission controller
contract:HTTP202, canonical boolean Idempotency-Replayed, and a valid Job envelope
with a GUID, declared status, consistent terminal flag and valid result header.
The new ID is server-assigned, not a previously known identity. Create additionally
requires a null parent and task/project/requested-conversation echoes matching the
captured submission payload. Retry requires a new successor GUID and ParentJobId
matching the requested predecessor, rather than comparing against editable form
fields. Request task/project must be strings and conversation must be null or a
GUID; nullable conversation follows the declared model and is not written over
existing conversation recovery. Server-generated conversations and GUID casing
remain supported. Unknown metadata and authoritative approval/commit policy
overrides are allowed. This is envelope/correlation validation, not cryptographic
request attestation or full nested-result/request validation. Response Location
is not followed; API routes are built only from the validated GUID.

A submission owns its effects via a token independent of its SSE generation.
Start/stop/rebind of the run lifecycle revokes that token. Obsolete success,
protocol errors and401responses cannot replace a newer Job, write conversation
state, clear recovery, stop a newer submission or invalidate its credentials.
Validation happens before conversation writes, beginJob or success notification.
Credential replacement retains pending submission ownership so an already-created
Job is not lost merely because authentication was rotated; existing credential-
generation checks still control401invalidation. Same-Job stream stop alone also
does not revoke the pending mutation. A terminal202replay is an accepted snapshot,
not proof that the UI should finalize directly; read-side recovery remains separate.

Malformed2xx is uncertain, not a confirmed rejection. The page reports submission
state as unconfirmed, stops its elapsed animation, and keeps running/pending with
run/cancel disabled. It retains historical Job/conversation keys and cannot POST
another create/retry/cancel or reconnect the historical Job. It neither adopts an
unvalidated ID nor automatically GETs, reconnects or retries. Credential rotation
does not reopen this uncertain submission. Operators must reconcile backend state
through controlled operations before an explicit lifecycle reset or retry.

The uncertainty lock is currently in-memory and is NOT durable across page reload
or another tab. It is not an idempotency key, exactly-once mechanism or complete
unknown-submission recovery protocol. Existing HTTP/network-error behavior is
unchanged; ambiguous transport/body-read failures, persistent mutation receipts,
full nested-result validation and late conversation fetches need separate work.
The console's production source-identity/source-binding submission integration
also needs investigation; this round does not claim the UI is production accepted.

The production Node entry now includes199new submission cases plus464prior tests:
all8Job statuses with both replay flags for create/retry,26invalid variants at
header/body delays for both operations, request correlation/lineage, stale and
replacement ownership, nullable/generated conversations and server-policy changes.
Shared fixtures and prior assignment success bodies now include the actual Job,
parent, request/conversation and replay header shapes; behavioral assertions remain.
These are actual app/helper VM tests with fake HTTP, DOM and timers, not browser,
.NET or live-server acceptance. NuGet direct/transitive audit policy,23lockfiles,
Replay tuple, server contracts and previous cancellation/read-side contracts are
unchanged. repository/local contract NOT passed; live production acceptance pending.


### Per-tab submission journal and reload protection (Round571)

Create/retry now writes and reads back a bounded sessionStorage checkpoint before
sending a POST. The Idempotency-Key header is the cryptographic UUIDv4 from that
checkpoint; unavailable crypto or failed/unverified storage prevents dispatch.
The exact six-field, version1record stores only operation, random key, predecessor
GUID, phase and accepted Job GUID. It does not persist Bearer credentials, task,
project path, request body, source-binding signatures or results. Reads reject
oversized/noncanonical JSON, duplicate/unknown fields, invalid GUIDs, phases and
retry lineage. The checkpoint is neither an authorization token nor executable
instructions, and must never be used to replay under a replacement credential.

A validated202receipt must checkpoint accepted plus Job ID and verify readback
before conversation field/storage writes, Job ownership/history or stream start.
Only the exact owned pending record can be replaced. Accepted checkpoints remain
available if optional active/last-Job storage fails; read-side restore prefers the
accepted GUID and validates the ordinary authenticated Job GET. No mutation is
sent during restore. A known accepted record can be replaced with a new key for
an explicit new logical submission when the normal running guard permits it.

Uncertainty is stronger than Round570: transport/body-read errors, malformed2xx,
408,409,unrecognized422and5xx keep the pending record and disable run/cancel.
Only a complete400/401/403/404/429rejection, corresponding to pre-admission paths
in the checked-in API, may remove its exact owned pending record; removal must
read back null before unlocking. The existing credential-generation fence still
owns401effects. This classification is not an attestation of a reverse proxy's
behavior; deployment must preserve the API's admission/response semantics.
Neither case automatically repeats a POST or rotates an unresolved key. Generic
uncertainty messages do not render raw transport/server error details.

Startup synchronously checks the journal before health/auth discovery. Pending,
corrupt or unreadable state locks the console before asynchronous restoration can
run. Restore and new submissions recheck it. Credential replacement and lifecycle
reset do not erase the record or bypass an unknown submission. Do not tell an
operator to clear sessionStorage or open another tab and retry as a recovery
procedure: reconcile backend state through controlled operations first.

This is same-tab reload protection, NOT browser-crash-proof durability, cross-tab
coordination, exactly-once execution or a completed recovery protocol. Storage
clearing, tab closure or browser/storage failure can lose sessionStorage. There
is no TTL or automatic deletion of an unknown record. A stable-owner discovery
and read-only idempotency lookup/operator-resolution interface remains absent;
there is no safe automatic mutation replay or in-console pending-record resolution.
The production sourceIdentity and signed source-binding submission integration,
persistent cancellation journal and complete nested-result validation also remain
separate work. Server authentication/admission contracts are not weakened.

The production Node entry has102new tests plus663prior tests (765total). Tests
exercise actual app/helpers with fake DOM, HTTP, storage and timers, including
cold initialization, same-tab reload simulation, storage/crypto failure, exact
ownership, verified acceptance ordering and uncertainty classification. Four
prior409/503cases now assert uncertainty, and two lifecycle-reset cases now assert
that reset cannot bypass it. Six stale-owner race fixtures explicitly synthesize
an already-resolved accepted record to test replacement ownership; this is not
an operator resolution API. Prior assertions are not claimed entirely unchanged.
These tests are not a real browser, .NET run or live API acceptance. Preserve all
23NuGet locks, direct/transitive vulnerability audit policy, Replay tuple and
server/model contracts. The bounded browser subset passes; wider known failures
and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain pending.
repository/local contract NOT passed; live production acceptance pending.


### Conversation read ownership and message-page validation (Round572)

The console's conversation GET is now owned by a request token plus its captured
Job, result object and credential generation. Selecting a new conversation, even
the same ID, revokes the previous read before aborting its transport and clears
previous conversation content immediately. A response already queued by a transport
must still pass the ownership fence; cancellation is not the correctness boundary.
Late success, malformed pages, transport errors and401responses cannot overwrite
a newer selection, invalidate its credentials or release a still-pending replacement
reader. Credential replacement/clearing, run start/stop and Job binding also revoke
the read and clear already-rendered conversation data. Same-Job SSE reconnect/stop
alone does not revoke an independently owned conversation read.

Conversation GET opts into response metadata and defers401effects. Only the current
owner may apply an HTTP401through the existing credential-generation check. Other
failures show a fixed message, not raw upstream diagnostics; they do not cancel or
complete a Job or issue a mutation. This scope clears conversation content, not
all previously rendered result data: broader result/export credential scoping is
still a separate audit item.

Only a nonempty GUID can form the authenticated conversation route. The page must
be HTTP200, an array of at most100entries matching the actual after0/limit100query.
Validate the entire page before rendering: each entry has a unique nonempty GUID,
matching conversation GUID, GUID RunId (empty remains valid for external messages),
strictly increasing positive JavaScript-safe sequence, declared entry type, string
role/content, nullable string recipient and parseable string timestamp. GUID case,
sequence gaps, all9declared entry types, metadata extensions and cross-run shared
messages remain valid. This does not restrict messages to the current RunId; that
would break shared-conversation semantics. Rendering remains HTML-escaped.
Malformed pages are not silently treated as empty or partly displayed. This is
page-level envelope/correlation validation, not cryptographic owner attestation,
a full message-content policy or byte-limited HTTP parsing. The server remains
responsible for authenticated owner/scope enforcement.

This remains a single first page of at most100messages; pagination, current-reader
time/response-byte budgets, full nested result validation, all-result credential
clearing and live browser/server tests are not claimed complete. Production
source-binding integration and unknown-submission operator reconciliation from
Round571 also remain pending; no server admission policy was weakened.

The production Node entry includes182new cases plus765prior cases (947total),
using the actual app/native HTTP helpers with fake DOM, storage, HTTP and timers.
Prior test assertions are unchanged; the shared harness only additionally exposes
the real renderResult for a completeJob-to-conversation integration control. Tests
exercise delayed headers/body, stale401effects, pending replacement cleanup,
rendered-data clearing, request signals, schema/correlation, escaping and legitimate
cross-run/empty-RunId behavior. Static C# literal mirrors are not a .NET run.
Preserve23NuGet locks, direct/transitive audit policy, Replay tuple and server
contracts. Passing this subset does not resolve known full-suite or live failures.
repository/local contract NOT passed; live production acceptance pending.


### Credential presentation isolation (Round573)

Changing or clearing the console credential, including reconnecting with the same
value, now immediately revokes the previous SSE/status generation and conversation
reader, before waiting for the new credential's model-discovery request. It clears
the current result reference and removes fetched result DOM children rather than
only hiding them. The result panel and export controls are disabled; previous
logs/sidebar text, agent-stage labels, toast text/timer and model label/tooltip are
replaced with generic boundary state. Late pre-boundary status/SSE success, errors
and already-queued callbacks cannot restore old presentation. This extends the
conversation-only clearing in Round572; it does not authenticate a new owner merely
because a different credential string was entered.

This boundary does not cancel a backend Job, reset its resume cursor, remove the
durable submission/recovery journal or clear the operator's task/path/conversation
form. In-flight create/retry acceptance keeps its existing mutation ownership and
must still checkpoint the validated acceptance; credential replacement is not a
reason to discard an unknown outcome or replay a POST. Only a new server-authorized
read may recover results using the current credential. Existing intentionally open
development mode remains usable when the server permits it; production admission
and fail-closed contracts are unchanged.

Clipboard success and handled-error notifications are scoped to their captured
result object and credential generation; conversation-ID fallback additionally
checks the current selected form ID. Missing clipboard support or rejection yields
fixed feedback rather than an unhandled/raw browser diagnostic. Already-initiated
clipboard writes cannot be recalled. Result download still exports the current
JSON and revokes its transient object URL in a finally block, including when anchor
creation or clicking fails. Serialization/URL/anchor/click failures show a generic
message. Previously saved files and external clipboard content are not erased.
This is presentation isolation, not memory zeroization: pending closures may retain
references until they settle, and selected form/recovery identifiers intentionally
remain. It is not a credential-to-server-owner attestation or result-schema policy.

The production Node entry adds85cases to947prior cases (1032total), exercising the
actual app/native HTTP/result rendering with fake DOM, transport, storage, timers,
clipboard and object URLs. Shared DOM harness additions model contains and child
removal only; these tests do not substitute for real browser behavior. Existing
behavioral assertions are unchanged. The focused checks include every result
container, pending credential verification, delayed headers/body/errors, queued
SSE callbacks, reconnect settlement, preserved recovery/form state, fresh authorized
history/export, clipboard continuation ownership and download failure cleanup.

Full nested-result validation/rendering safety, conversation byte/time budgets and
pagination, production source-binding submission, durable cancellation recovery and
operator/server reconciliation remain separate work. No .NET build/restore, fresh
NuGet audit, real browser or live environment acceptance is claimed by this round.
Preserve23NuGet locks, direct/transitive vulnerability audit policy, Replay tuple
and server/model contracts. Passing this bounded browser/static subset does not
resolve known full-suite failures or archive quota/hosted CI restrictions.
repository/local contract NOT passed; live production acceptance pending.


### Rendered-result preflight and quality evidence (Round574)

Every Job snapshot reader now validates nested fields consumed by the console
before accepting a result, clearing active recovery or changing result/UI state.
The direct result renderer repeats this synchronous preflight. Wrong containers,
null array entries, scalar coercions, noncanonical file operations, inconsistent
command flags, invalid numeric/date display values or conflicting validation
aggregates raise a fixed JobSnapshotContractError. Active/last recovery and prior
result containers remain intact; the console does not fall back from a corrupt
active response to unrelated history. A corrected, newly owned read can recover.
Existing credential, SSE, cancellation and submission-journal ownership remains.

This is a rendered-field contract, not validation of every AgentRunResult field:
unused approval/export metadata, candidate patch bodies, module metadata and
unrendered test statistics are outside this preflight. Older projections may omit
display-only fields; omitted validation is unknown, never success. Present rendered
collections must have the expected shape. Unknown string/numeric operation enums
are rejected (the server declares Create/Update/Delete, not Modify). Nullable
commands, null quality dictionaries/entries and empty dictionaries follow the
server ValidationSummary evidence semantics; absence is shown as NOT RUN rather
than inventing a Skipped execution.

A success banner, completion toast/sidebar and positive quality metric require
Succeeded Run status plus explicit, consistent IsSuccessful evidence: Restore,
Build and Test must each have Succeeded status and true IsSuccess, and every
additional quality-gate command must pass. A false aggregate contradicting complete
passing evidence is rejected too. Extra gates are now visible, including failure
status/output. Gate names, command exit-code HTML and other displayed strings are
escaped; operation CSS classes come from a fixed allowlist. The API's nullable
Int32 ExitCode and PatchOperation enum constrain the wire types: these rendering
hardening tests do not demonstrate authenticated, end-to-end exploitable XSS.

Native-app Node regressions cover all four GET readers, direct preflight, recovery
preservation, false-green prevention, signed Int32 exit codes, nullable negative
server results, additional gate display, escaping and obsolete reads. They use fake
DOM/HTTP/storage, not a real browser. The shared fake classList toggle does not model
the force argument; tests use text/status/HTML evidence rather than claiming browser
DOM equivalence. Preflight prevents data-shape rendering faults; it is not a general
DOM-failure rollback mechanism, payload byte/time budget, server authorization or
resource admission control. Real browser/live acceptance remains pending.

The credential-isolation fixture was corrected from nonexistent Modify to Update
and now supplies the server's empty qualityGates dictionary; prior behavioral
assertions are unchanged. No server/model, NuGet lock/audit policy, Replay tuple or
production OTLP factory change. No build/restore, fresh NuGet audit or live
acceptance is claimed. Known full-suite failures, archive quota restriction and
hosted CI payment/spending restriction remain separate. Passing this browser/static
subset does not mean repository-wide or production acceptance.
repository/local contract NOT passed; live production acceptance pending.


### Console HTTP response-body resource boundary (Round575)

The shared console reader for model discovery, Job status/results, conversation
GETs, create/retry/cancel receipts and non-success SSE responses now consumes a
ReadableStream, never an unbounded Response.text() fallback. It accepts at most
16 MiB (16,777,216) of actual delivered bytes, independent of absent, inaccurate
or compressed Content-Length. A geometrically grown byte buffer is capped at that
budget rather than retaining a list of arbitrarily many tiny chunks. UTF-8 must
be valid, including across byte boundaries; malformed UTF-8 and non-byte streams
fail closed. Empty bodies, bounded non-JSON detail and malformed-JSON presentation
retain their previous policy. Normal successful SSE streams keep their separate
existing protocol, frame, watchdog and Replay contracts.

A non-resetting 30-second deadline starts at body-reader entry, after HTTP headers.
A timer settles a stalled read even if cancellation is ignored; monotonic checks
also catch deadlines during continuously ready reads and at EOF/decoding/JSON
completion. This is not a general header/connect timeout, nor preemption of
synchronous decoding/JSON parsing or a whole-browser heap quota. General request
header deadlines, concurrency admission and operator handling of server-configured
results larger than the interactive-console budget remain open work. The API can
legitimately produce larger results; exceeding this UI budget does not mean the
Job failed, and operators must not resubmit it merely to obtain a smaller result.

Failed/aborted reads cancel upstream and release the reader without awaiting
potentially hung cancellation; timers and external abort listeners are removed.
External exception text, abort reasons and forged status/receipt markers are not
trusted. Incomplete reads never acquire the HTTP header status of a complete
rejection. Create/retry retain the durable pending submission journal; cancel
retains its lifecycle-owned disabled state and asks for a read-side status check,
not a duplicate POST. A complete HTTP rejection still follows its established
policy. Pre-header transport failure handling is unchanged, including cancellation
retry behavior; extending uncertainty handling to that boundary needs separate
review. Existing credential/Job/result ownership fences still discard stale work.

Permanent byte/UTF-8 failures stop automatic SSE/status retry; incomplete active
recovery never falls back to unrelated history or deletes its active reference.
Timeouts remain transient for live read-side recovery; neither failure invents a
terminal Job result. Conversation replacement propagates abort through the shared
reader, without letting late body completion overwrite the successor view.

Tests execute the actual app with fake DOM/storage/timers and real WHATWG
Response/ReadableStream cases, not a live browser. Legacy text-only fixtures are
adapted to one byte chunk in the test harness only, preserving Response identity
and deferred-body races. Explicit body/null fixtures bypass that adapter. Credential
clear tests await model discovery rather than assuming a fixed number of text()
microtasks; the old network-retry case now explicitly rejects before headers,
while new incomplete-body tests require retained cancellation ownership. No prior
behavioral assertion was relaxed. Byte/deadline/mutation/stale-owner regressions
are included by the production CI's canonical Node entry point.

No server/model, 23 NuGet lockfiles, direct/transitive vulnerability audit policy,
Replay tuple or production OTLP factory change. No build/restore, fresh audit,
real-browser or live production acceptance is implied by this subset. Existing
full-suite failures, archive quota excess and hosted CI restrictions remain.
repository/local contract NOT passed; live production acceptance pending.

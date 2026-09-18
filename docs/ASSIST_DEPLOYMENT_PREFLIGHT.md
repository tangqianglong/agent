# Agent辅助B｜首轮上线预检（M0 / M2–M4）

> 2026-09-18；只读材料核对，完成即停止。**未执行任何验收，未关闭生产接受项。** 本报告不授权部署、身份/权限/证书操作或清理；MAIN保留TLS归属、整合和最终判定。

## 0. 观察基线与证据边界

- 实际HEAD：`c43e0bc1dc51df9e6fd90f358aea8aef6a6d280c`，与用户给定基线一致；于 **2026-09-18T11:47:21+08:00** 和 **11:54:42+08:00** 两次本地读取，未请求远端。
- 混合工作区：两次观察均无已跟踪文件修改；已有未跟踪的 `F:/kakou/AGENTS.md`、`F:/kakou/docs/PARALLEL_COORDINATION.md`，以及继承文件 `F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.LeaseDeadline.cs`、`F:/kakou/tools/experimental/otlp-http-worker/secure-http-worker.cjs`、`F:/kakou/tools/experimental/otlp-http-worker/test_control_frames.py`。结束观察另出现A的 `F:/kakou/docs/ASSIST_TEST_BASELINE.md`；未读取/修改A报告或继承文件内容。本报告新增后也未提交，不能把共享工作区视作纯HEAD快照。
- 已按要求先读 `F:/kakou/AGENTS.md:10–40,83–106`、`F:/kakou/docs/PARALLEL_COORDINATION.md:6–22`。仅写本报告，不更新协调文件或交付计划。
- 交付计划的既有测试/Gate/推送证据主要绑定旧业务SHA `255942099fecb472755e40eb907f9ca8c87fbee0`（`F:/kakou/docs/DELIVERY_PLAN.md:24–34`）；此轮不重新验证，也不升级为当前SHA现场通过。以下“存在”仅指已读本地文档/脚本，**不是命令已运行**。
- M0/M2/M3/M4均仍PENDING；GitHub、Azure、Kubernetes、SQL、OIDC、Sigstore、GHCR、provider及可观测性/灾备现场要求全部保留。首发适用性待用户确认，不因改选OS/托管方式自动删项（`F:/kakou/docs/DELIVERY_PLAN.md:15–20,42–47,53–68`）。

## 1. 用户最少确认什么（只需事实、负责人或受保护记录的位置）

已有环境清单能覆盖时，提供其**位置与负责人**即可，不需要逐项在聊天重抄，更不要发送秘密值。

| 最小确认包 | 需要的非秘密信息 | 用途 / 当前缺失 |
|---|---|---|
| **A. 首发边界** | OS/架构、托管方式、首个隔离验收环境ID与最终生产环境ID、环境负责人；逐项确认上述全部现场要求的首发关系 | M0。Linux/Kubernetes分离API/Worker只是仓库基线，不是用户决定。其他选择需MAIN记录差距并取得边界确认，不能以Linux本地通过代替历史Windows TLS强制测试失败的归属/修复证据。 |
| **B. 受控任务与模型** | 授权任务/测试仓库与允许写入的分支或范围；稳定SourceIdentity记录位置；provider、endpoint、model、配额/费用边界及凭据引用位置 | M2。需要真正可完成、审批、拒绝、取消和恢复的任务，不能只测health。provider是否经现有CONNECT proxy及谁提供代理需明确。 |
| **C. SQL与执行存储** | 隔离SQL实例/数据库、DBA和API/operator/Worker/migration身份配置位置；HA/备份恢复目标；Docker执行面、workspace/StorageClass及网络清单位置 | M2/M4。无需提供连接串密码、kubeconfig、证书或私钥；后续由运维从可信记录给出endpoint/网络范围、daemon pin、cluster/namespace UID等预期值，不由运行时“发现后自动信任”。 |
| **D. 发布与信任** | 候选SHA/变更ID、发布负责人、受保护发布环境/registry位置；GitHub/OIDC、Sigstore及Azure Key Vault适用性和批准的身份/信任记录位置 | M3。GitHub源码托管不等于已选GHCR。Azure Developer receipt signer与OCI制品Sigstore签名是不同边界，不应互相替代；Azure若适用需tenant/client、精确federated subject/audience、versioned key及公开trust记录，由负责人安全交付。 |
| **E. 外部入口与观测** | 域名/Ingress、访问身份范围；OTLP Collector/backend、告警接收方、独立心跳/合成探针、egress proxy的配置记录及责任人 | M4。仓库未替用户部署Collector或模型出口代理；需已有服务或明确另行批准的建设，不得默认为现成。 |
| **F. 演练权限与窗口** | 谁可批准非生产任务副作用、SQL迁移、freeze/drain、滚动/回滚、HA/DR与CSI/节点故障；允许的隔离目标、窗口和停止条件 | M2/M4。提供授权边界而非直接给予本助手权限；身份bootstrap、清理、故障注入等需逐项明确。 |

定位依据：`F:/kakou/docs/production-deployment.md:294–318,550–582,943–953,1099–1118`；`F:/kakou/deploy/kubernetes-overlays/azure-key-vault/README.md:3–21,30–41`；`F:/kakou/deploy/observability/README.md:17–31`。

## 2. 可复用预检入口：先区分副作用，再交给获准责任人执行

级别：**S0**=只读已有本地输入/标准输出（Python可加`-B`避免导入缓存写入）；**S1**=仅写本地证据/渲染物；**S2**=联网查询/认证/探测但不变更业务workload；**S3**=资源创建、配置/身份变更、任务副作用、故障注入或清理。组合入口按最高级别标注。**本轮S0也没有执行。** 下列参数是待绑定入口，不是已获准可直接执行的部署命令；不能新建源码副本或输出根。

| 里程碑 / 入口（精确文件行号） | 条件与可复用动作 | 级别、结果边界 |
|---|---|---|
| M0/M4：`F:/kakou/tools/ci/verify_kubernetes_schema_bundle.py:261–282` | 现有Python及checkout；入口参数`--repository-root <现有checkout>`，不传`--evidence-output`时只验证已有固定schema bundle。部署手册完整render/schema入口见 `F:/kakou/docs/production-deployment.md:1120–1131`。 | **S0**；加`--evidence-output`则S1。只能证明bundle/渲染合同，不能证明集群。Kubernetes前提未选定时先保留清单，不据此决定平台。 |
| M3/M4：`F:/kakou/tools/ci/kubernetes_artifact_contract.py:414–451,579–618`；`F:/kakou/tools/ci/kubernetes_cluster_admission_artifact_contract.py:779–816` | 已有、来源可信且绑定同一run/attempt/job的manifest或cluster-admission制品。分别使用`verify --repository-root <现有checkout> --attempt-id <原attempt> --allow-state passed`；原手册位置 `F:/kakou/docs/operations-runbook.md:53–91`。 | **S0**。重要：默认`verify`接受完整的failed终态证据，**退出0不自动代表Gate通过**；发布准入需限定passed并核对源run/SHA。不要调用prepare/finalize/cleanup代替核验。 |
| M0/M3：`F:/kakou/deploy/kubernetes-overlays/azure-key-vault/README.md:23–70`；`F:/kakou/tools/ci/validate_azure_key_vault_release_manifest.py:834–865` | 如Azure适用，复用README **44–51行完整七参数命令**：最终manifest、expectations、toolchain manifest及独立批准的两个SHA256、source commit、change ID。只用不含私钥/客户端秘密的受审渲染物。 | **S0静态输入校验**，不能把example overlay通过当生产通过。正式可信执行仍需checkout-independent protected verifier，见同README **71–75,111–135**；未运行它，未证明Azure/OIDC/sign权限成立。 |
| M4：`F:/kakou/tools/ci/validate_kubernetes_target_acceptance.py:999–1023,1056–1068` | 复用已有target evidence目录和所有外部期望参数；要求受控Linux runner，不能在当前Windows环境把替代执行当等价验收。期望必须来自独立发布记录：context、两种Namespace UID、API origin/CA摘要、版本、app/sandbox digest、Secret名字、配置/网络摘要、CSI身份、SHA/变更ID等。 | **S0证据复核**，不是现场采集。不要直接复制runner参数组：validator的参数清单以999–1023行为准，runner另有token-audience等专用参数。无可信现场证据则仍UNVERIFIED。 |
| M2/M4：`F:/kakou/tools/ci/validate_sql_ha_dr_live_acceptance.py:526–553` | `repository_root`单独调用只核对仓库合同；现场证据复核必须同时给`--evidence-dir`和530–535行全部12个`--expected-*`，绑定目标/控制面/SQL endpoint、数据库GUID、SHA/变更、schema/权限/HA/PITR/加密策略及image digest。 | **S0**；脚本不提供现场故障采集本身。不传证据会明确输出“live evidence not supplied”，不能勾选SQL HA/DR完成。既有阈值与全部scenario保留，见 `F:/kakou/deploy/sql/sql-ha-dr-live-acceptance-policy.json:35–54`。 |
| M4补充合同/证据入口：`F:/kakou/tools/ci/validate_api_failure_domain_live_acceptance.py:365–368`；`F:/kakou/tools/ci/validate_egress_proxy_live_acceptance.py:228–231`；`F:/kakou/tools/ci/validate_namespace_resource_governance_live_acceptance.py:225–227` | 复用各脚本`--evidence-dir`及完整`--expected-*`，来自批准的变更/发布记录，不从待验证live状态反推“期望”。 | **S0本地合同/证据复核**；不运行不表示通过，只有仓库合同无现场输入也不算live接受。不得以三项索引代替既有完整子检查。 |
| M2/M4角色/健康入口：`F:/kakou/docs/production-deployment.md:294–318` | 获准环境部署后复用角色负向smoke清单与`/health/live`、`/health/ready`；Api不带模型/Docker/workspace仍ready，Worker业务路径404。 | 健康探测 **S2**，提交/claim任务 **S3**。ready仅说明有限依赖/当前状态，不证明模型任务、sandbox image、Ingress、节点恢复或端到端成功。 |
| M2/M4升级Replay：`F:/kakou/docs/operations-runbook.md:1240–1279` | 复用既有production image内preflight DLL；已批准并完成入口冻结/旧Worker停止、active state检查，SELECT-only身份经受保护环境注入，固定manifest、image和签名证据；完整命令见1263–1277行。 | 数据库读取 **S2** +报告S1；**前置freeze/drain/缩容为S3**，不是可随时执行的无副作用检查。本轮不授权SQL、恢复或已拒绝操作。 |

### 不能误列为“安全只读预检”的相邻入口

- **manifest wrapper会下载工具、写缓存/证据**：`F:/kakou/tools/ci/validate_kubernetes_manifests.sh:50–88,138–176`。不是纯离线命令；不能本轮运行，也不能为提速改mandatory gate。
- **cluster admission不是只做server dry-run**：`F:/kakou/tools/ci/validate_kubernetes_cluster_admission.sh:376–381,484–500`；手册要求kind集群创建/删除和cleanup证据（`F:/kakou/docs/operations-runbook.md:86–94`）。属于S3，不得直接在用户目标上“试一下”。
- **target runner远端只读≠整个流程无写删**：`F:/kakou/tools/ci/run_kubernetes_target_acceptance.py:4029–4073`会reap stale runtime、创建私有runtime并cleanup；`F:/kakou/docs/operations-runbook.md:96–100,178–211`还规定独立bootstrap/短期身份及finally撤销、Linux路径安全前提。因此流程为 **S2+S3本地清理/外部身份生命周期**，现有拒绝范围不被其“只读”名称解除。Pod proxy通过亦不证明kubelet/Ingress/CNI/CSI。
- **CSI lifecycle有实际资源及残留保管责任**：`F:/kakou/tools/ci/run_kubernetes_workspace_csi_lifecycle_acceptance.py:1505–1509,1568–1594`要求显式`--acknowledge-retained-volume-custody yes`，清理probe Pod后仍可能保留Retain PVC/PV；S3，需专用环境及独立清理批准，不运行。
- **不是所有名为validator的脚本都纯本地**：`F:/kakou/tools/ci/validate_restricted_workspace_materialization_live_acceptance.py:437–471`在证据路径调用外部`gh` attestation verifier。其可执行文件信任、身份和网络边界需另行审查批准，不把它归入本轮纯离线入口，也不删掉该现场要求。
- **M3发布本身、迁移/回滚/备份恢复均未执行**：发布准入要求见 `F:/kakou/docs/production-deployment.md:1147–1151`；一致性备份会freeze/缩容，隔离恢复会重建状态，见 `F:/kakou/docs/operations-runbook.md:1422–1448`。这些是获准后受控验收，不是当前只读清单授权。

## 3. 本地可准备与外部责任（重复阻塞仅归并一次）

| 归并项 / 状态 | MAIN可在现有权限内准备 | 用户/外部负责人动作与关闭依据 |
|---|---|---|
| **ENV-BOUNDARY：PENDING**（统一覆盖M0/M2–M4） | 审阅本报告，在唯一交付计划记录A–F缺失项；固定候选SHA、输入来源与各Gate责任。保留未知，不补造manifest/签名/UID，不替用户选K8s。 | 用户回答最小环境包或给出已有记录位置；平台/DBA/发布/观测负责人提供各自受保护输入和授权。未绑定目标前，不承诺上线日期。 |
| **LOCAL-INPUT：待准备，不是通过** | 可以整理已有无凭据overlay、placeholder替换表、approved expectation字段和证据目录引用；若后续获准执行S0，复用既有工具/checkout/输出位置，不复制、不新增缓存树。 | 真正替换与渲染、凭据分发、身份设定由获准操作者执行。生产模板内zero digest、example registry、v0000、SQL/CIDR、SourceIdentity scope、daemon ID均需可信来源，见 `F:/kakou/docs/production-deployment.md:1103–1118`。原模板故意fail closed，不是现成部署。 |
| **B-CI：历史EXTERNAL-BLOCKED；当前SHA CI UNVERIFIED** | 不重复A的production-ci清单，不轮询。继承 `F:/kakou/docs/DELIVERY_PLAN.md:72–81` 的唯一记录即可。 | 历史SHA `adebc5f8e63bb87139fcc7bebb7adf25787220ac`，run **35302973720** / suite **95610999384** / attempt **1** / job **105469294624**，2026-09-18 UTC观察9 jobs均0 steps、付款/支出限额注释；CI观察秒级时间缺失，不能用ref核验时间代替。**仅请求账户所有者修复后告知**，不索取秘密、不调整计费；届时由MAIN有界复查，不能把旧原因归到c43e0bc。 |
| **PERMISSION / LIVE：全部未验证** | MAIN继续既定TLS关键路径；当前报告只索引验收入口。存储10,000,000,000字节限制仍UNATTESTED，不进行容量盘点或清理。 | 独立批准现场读取、身份bootstrap/撤销、任务/SQL/CSI/DR演练及必要清理；Windows private-store/PFX及其他拒绝范围保持关闭，不能换工具、平台或辅助Agent绕过。 |

## 4. 最多三个决定性下一步

1. **用户＋环境负责人：完成M0事实确认。** 回答第1节A–F或提供一个受保护环境清单位置和各负责人；MAIN逐项保留GitHub/Azure/K8s/SQL/OIDC/Sigstore/GHCR/provider现场要求及适用性。材料到齐后预计30–60分钟形成环境绑定表，外部等待未知。
2. **MAIN：安全检查点消费此报告，不重做库存。** 合并环境缺失与副作用边界到交付计划；继续当前Windows TLS归属，与A的强制CI基线分工不变。只挑一个里程碑关键阻塞推进；本报告不要求立即运行任何命令。
3. **获准的发布/平台/DBA负责人：先独立钉住SHA、digest、身份/目标和证据预期，再按已有完整门禁取证。** 优先复核已有制品和批准输入，随后才在专用环境执行受控现场验收；缺少证据就记录缺失。环境/权限/CI就绪前没有可信总体ETA；交付计划M2的1–2日、M3的0.5–1日、M4的1–3日仅为各自条件性首轮估计，不能相加承诺上线。

## 5. 交付与未执行项

- 本助手唯一新增/改动文件：`F:/kakou/docs/ASSIST_DEPLOYMENT_PREFLIGHT.md`。完成后在会话交付该文件SHA-256；不把自身hash写入文件造成循环。
- 本轮只做指定文件读取、仓库HEAD/status观察及报告写入/自身核对。**没有**build/test/restore、验证脚本运行、网络/账户API/线上连接、秘密/真实.env读取、服务启动、部署、配置/计费/权限/证书操作、磁盘扫描清理、worktree/源码复制/备份、提交/推送、自动化或再派Agent。
- 已接受的生产项：**0**；已完成的辅助交付：M0/M2–M4前置事实与可复用入口索引。文件哈希仅证明本报告字节，不证明任何现场验收。首轮任务到此停止。

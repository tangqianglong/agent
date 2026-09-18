# Agent辅助A｜M1a 测试基线核对（首轮，已停止执行性工作）

## 1. 范围与观察基线

- 2026-09-18 UTC 静态审查；已先读 `F:/kakou/AGENTS.md` 与 `F:/kakou/docs/PARALLEL_COORDINATION.md`，接受有限分工。只交付本报告；不接管 MAIN 的 TLS 根因、代码修复或最终验收。
- 开始观察 03:46:54.4668392Z，复核 03:49:22.6120177Z；两次 HEAD 均为 **c43e0bc1dc51df9e6fd90f358aea8aef6a6d280c**，与指定基线一致。读取共享工作树，不是原子快照；抽查范围内 `git diff --name-only HEAD` 无输出，未发现这些已跟踪输入与 HEAD 混合，不代表全工作区无改动。
- `255942099fecb472755e40eb907f9ca8c87fbee0..HEAD` 的限定生产/测试/CI/依赖配置/部署路径差异为空；这仅支持源码前提未变，不证明现有二进制、缓存或运行环境仍匹配。
- 以下 **P** 均指 `F:/kakou/.github/workflows/production-ci.yml`；`P:数字` 为本次读取的行号。该文件 SHA256：`30e4fa9b301ecf1d43cf57442d03dc5323097d2764031a7617b003efa4db1894`。
- **结论：强制清单已静态核对；M1a 未通过。** “必需”指仓库工作流规定，不声称已读取 GitHub branch protection/ruleset 的实际 required-check 配置。当前候选 SHA 的线上执行全部 UNVERIFIED。

## 2. 证据新鲜度与复用边界

|标记|已有证据及定位|可复用 / 不能替代|
|---|---|---|
|S：当前静态|本报告的 YAML、项目、选择器及属性读取|可复用作检查矩阵；不能证明命令执行、服务可用或测试通过。|
|L：已有本地记录，未独立重放|`F:/kakou/docs/DELIVERY_PLAN.md:24-34`；`F:/kakou/docs/model-project-root-admission.md:115-179`：2026-09-18，Windows/.NET 10.0.400，选定 10017 Unit + 1091 Integration，零失败/跳过；9 项 Gate；23 项目缓存 audit|只保留原有限结论；源码、依赖、配置、选择器、环境均匹配才可复用。未核验二进制/完整输出。不是 Ubuntu 完整测试、fresh restore 或新漏洞源证明；文档后继的文本卫生不能自动沿用。|
|X：旧 SHA 的已记录外部阻塞|`F:/kakou/docs/DELIVERY_PLAN.md:72-81`：SHA `adebc5f8e63bb87139fcc7bebb7adf25787220ac`，run **35302973720** / suite **95610999384** / attempt **1**，job **105469294624**；2026-09-18 UTC 观察到付款/限额注释、9 job 均 0 steps|仅复用“该次未执行”的历史记录。注释观察没有秒级时间；03:23:23.606446–03:23:24.080135Z 是 ref 核验而非注释时间。不能用旧原因解释 c43e0bc 的未观察运行；本助手未查 GitHub/API。|
|H：历史未关闭|`F:/kakou/docs/DELIVERY_PLAN.md:83-91` 转述 2026-09-09、业务 SHA `50a164fde6c39f9700ac8fc470acb1741cd0f323`：20 项 Windows TLS 失败；SQL 157/161 通过、4 NotExecuted；workflow 371/375 通过、4 skipped；释放阶段超时|均 STALE/UNVERIFIED，不视为当前失败或通过。精确旧跳过身份与当前归属未从该短计划取得；TLS 归属留给 MAIN，本助手不进入对应实现/证书调查。|

补充协调回执（MAIN协调消息，非助手独立取证）：MAIN 已读取最新规则并接收分工，继续独占 Windows TLS 归属；MAIN 定点读取的 round552 汇总 JSON 只有 SQL 157/161、4 NotExecuted 与 workflow 371/375、4 skipped，不含精确 skip 身份或原因。本助手已读短文档也没有补齐这些身份，故明确保留 UNKNOWN；不凭数量推断、不扩展归档扫描。闭合须由 MAIN 在原授权范围取得精确身份及原因，并与当前候选 SHA 的对应结果逐项核对，汇总数量本身不足以闭合。

## 3. 必需 job/check 矩阵（9 个，按事件判定）

入口 P:3-9：所有分支 push、pull_request、merge_group/checks_requested、workflow_dispatch；无路径过滤。P:14-16：非 merge_group 可取消同 ref 旧运行，被取消不等于通过。全部 job 使用 ubuntu-24.04。

|job ID / 显示 check 名|触发与关闭条件、入口|先决条件 / 当前证据|
|---|---|---|
|`dependency-review` / Reject vulnerable dependency additions|仅 PR；漏洞 severity=low，scopes=unknown/runtime/development；许可证仅 Apache-2.0、MIT，warn-only=false（P:28-52）|GitHub 依赖差异元数据；S/X，当前运行未观察，PR 必须真实成功。|
|`dependency-license-admission` / Reject missing or unresolved dependency licenses|PR 且前项 success；`invalid-license-changes` 必须是精确结构且 unlicensed/unresolved/forbidden 三数组为空（P:54-106）|上游真实输出，缺失/畸形/重复键拒绝；S/X，不能以 dependency-review 单独成功替代。|
|`test-build-scan` / Repository production validation|所有上述事件；完整子检查见第4节（P:109-846），75 分钟超时|SQL、Docker、registry、工具及网络；L 仅覆盖选定局部，整 job 必须真实执行。|
|`codeql-analysis` / CodeQL security analysis|所有上述事件；C# manual build、security-extended、独立 fresh locked restore、Release instrumented build、SARIF upload（P:848-922；配置 P:882-887）|actions:read / contents:read / security-events:write；45 分钟；S/X，普通本地 build 不可替代。|
|`repository-production-gate` / Repository production gate|always；test-build-scan 与 CodeQL 必须 success；PR 的两个 dependency job 必须 success，push/merge_group/dispatch 则必须 skipped（P:924-978）|需精确事件及四项 result；S/X。它只依赖这四个 job，不汇总下列四项。|
|`attest-event-archive-restore` / Attest isolated Event archive restore artifact|默认分支 push 且 test-build-scan success；下载指定 ID 制品、重验、签名、结构与密码验证、发布（P:980-1126；步骤 P:1009/1017/1042/1051/1095/1118）|production-artifact 受保护环境、id-token:write / attestations:write、真实 staging ID/digest；S/X，适用时必须真实执行，未授权不启动。|
|`attest-llm-token-reservation-recovery` / Attest isolated LLM token reservation recovery artifact|同上，独立 LLM recovery 制品链（P:1128-1277；步骤 P:1159/1167/1192/1201/1246/1269）|同类受保护环境/权限，不能借用另一制品证据；S/X。|
|`cleanup-event-archive-restore-staging` / Delete transient Event archive restore staging artifact|always，默认分支 push 且 staging ID 与 digest 非空；依赖 validation 与对应 attestation，验证元数据后删除临时制品（P:1279-1435）|actions:write；S/X。签名失败不自动豁免符合条件的清理；本报告不授权删除。|
|`cleanup-llm-token-reservation-recovery-staging` / Delete transient LLM token reservation recovery staging artifact|独立的同类条件/元数据绑定清理（P:1437-1453 起）|actions:write；S/X，需对应制品的真实结果。|

**避免误判：** PR 正常需要前五项成功；非默认分支 push、merge_group、dispatch 的正常三项执行结果是 validation/CodeQL/gate 成功，另两项依赖检查按规则跳过，四项制品后处理也不适用。默认分支 push 还须逐项记录两条签名/清理链，不能只看聚合 Gate。此处区分“不适用”与“运行失败后被跳过”，没有删减门禁。

## 4. Repository production validation 内部检查矩阵

下表按现有 step 连续范围归组，组内列出的检查均保留；命令仅作为入口记录，**未执行**。所有行均为 S；有 L 重叠也不能据此标记整组通过。

|必需检查 / 入口与选择器|先决条件与验收输出|
|---|---|
|文本卫生、Bash 启动合同及其 unittest、Trivy 安装合同及其 unittest、SDK 身份（P:151-165）；Node `--check` 两个浏览器 JS + `node --test tools/ci/tests/browser_sse_event_contract.test.cjs`（P:173-183）|按 global.json 装 SDK；Node **24.12.0**，Python3、bash。L 的 9 Gates 不是这些全部 unittest/浏览器测试。|
|SQL/registry 就绪（P:185-205）；storage/custody failure-isolation unittest（P:207-211）；存储准入四阶段（P:213-217、402-424、602-606）|SQL Server **2022-CU26**、registry:2 均固定 digest（P:128-140），端口 1433/5000、真实 Docker daemon。`F:/kakou/tools/ci/check_ci_storage_reserve.py:18-21` 规定至少 1 GiB 与 10000 inode；只读了阈值，未检查本机磁盘。|
|fresh caches、restore 边界、`dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode --no-http-cache`；direct/transitive vulnerability JSON；format；Release warnings-as-errors build（P:219-281）|CI 两 job 各自新建 run/attempt/job 私有 NuGet 根，已有根拒绝复用；在线漏洞源/签名撤销可达。`dotnet list ... --vulnerable --include-transitive --format json` 及 gate 输出必须来自此次运行；L 缓存 0 漏洞不能顶替。|
|发布/验证 EventArchiveRestore、LlmTokenReservationRecovery、SourceIdentityPreflight、DeveloperSessionResultPreflight、DeveloperSessionCleanupPreflight、ReplayContractPreflight（P:283-378）|Release 构建后的实际产物、help、SQL/Replay manifest 摘要、artifact validators；不是只检查源文件存在。|
|checksum-pinned actionlint + ShellCheck（P:380-384）；Kubernetes v1.36 manifest 验证/证据 finalize（P:386-397、574-582）|校验工具及依赖下载；cache restore 是唯一 `continue-on-error: true`（P:387），后续验证并未豁免。|
|**全 solution 测试**：`dotnet test CodingAgent.slnx --configuration Release --no-build --no-restore --nologo`，无 `--filter`（P:408-417）|`CODING_AGENT_REQUIRE_SQL_TESTS=true` 和 master connection（P:410-412）；两个测试项目见 `F:/kakou/CodingAgent.slnx:27-30`。TRX 输出到 workflow 指定目录；必须来自同 SHA 的前序 build。|
|诊断边界 unittest、脱敏投影与上传（P:399-400、427-448）；Linux custody 专项（P:450-487）|投影需两份 solution TRX，绑定 SHA/run/attempt；custody 精确 filter 为 `FullyQualifiedName~EvaluationCommandTests`，保存独立 TRX。failure-path 仅在 P:465 条件成立且原 custody skipped 时执行，不能替换已有失败结果。|
|**全部 Python release validator 回归**：`python3 -m unittest discover -s tools/ci/tests -p "test_*.py"`（P:489-490）|不是仅 9 个合同脚本；须完整 discovery 执行，不静默改 pattern。|
|Replay、cleanup rollback、submission admission；observability alert、SQL deadlock、reaper、durable-command lifecycle、process settlement、lease-loss、job-run completion、queue-wait 合同（P:492-522）|逐项运行相应 `tools/ci/validate_*.py .`；入口/文件名以该精确行段为准，全部 exit0；L 仅其中部分。|
|restricted-workspace observability/live evidence/live attestation；job-submission、run-recovery、telemetry pipeline、listener admission、API failure-domain policy/live evidence、SQL HA/DR live evidence 合同（P:523-551）|同上；名称含 live 的**合同校验**不是目标环境现场验收。|
|namespace governance policy/alert/live evidence、egress live evidence、Collector reliable delivery、release pushed-digest gate、Azure verifier runtime 合同（P:553-572）；Ubuntu snapshot 合同（P:599-600）|全部原脚本入口保留；release gate 输入为 `.github/workflows/release-image.yml`，不是签名/发布实际成功。|
|**真实 Kubernetes v1.36 API server admission** + 独立 finalize（P:584-597）|`bash tools/ci/validate_kubernetes_cluster_admission.sh .`，runner 的容器/集群能力、attempt 绑定证据；manifest 静态合同不能替代。|
|sandbox 无缓存 build/push 到本地 registry、固定 digest/image ID/daemon ID；Trivy filesystem、sandbox image 扫描及 SBOM（P:608-673）|固定工具、镜像/漏洞数据库网络可达；保留现有 HIGH/CRITICAL、exit-code 1、ignore-unfixed 范围，不把该范围宣称“所有漏洞为零”。|
|**独立 Docker mandatory 测试**（P:675-691）：Integration project，`FullyQualifiedName~CodingAgent.IntegrationTests.DockerDurableCommandLifecycleTests` + `--settings tests/docker-acceptance.runsettings`|`CODING_AGENT_REQUIRE_DOCKER_TESTS=true`，镜像/daemon/实例/workspace/runtime probe 配置齐全。`F:/kakou/tests/docker-acceptance-tests.txt:2-8` 的 **7 个确切身份**全部通过；`F:/kakou/tests/docker-acceptance.runsettings:3` 拒绝零测试。|
|Docker TRX/镜像/运行边界验收 + resource leak audit（P:693-722，always）|`F:/kakou/tools/ci/validate_docker_acceptance.py:125-183` 拒绝缺失、额外、重复、非 Passed 身份并核计数；绑定 user 1654:1654、1 GiB、pids128、1000m CPU、128 MiB tmpfs（P:703-712）。资源审计成功不可由单纯 dotnet exit0 替代。|
|production image 无缓存 build；镜像内 Replay help/manifest 字节一致、cleanup rollback help；镜像扫描、SBOM/inspect（P:724-772）|精确候选 SHA 镜像实测，不是主机 preflight。|
|security/build、Kubernetes 两组验证后证据上传（P:775-814）；默认分支条件 staging（P:817-846）|保留 SHA/run/attempt、ID/digest 绑定及缺失文件 error；一般证据保留14日，staging 1日。上传 step 绿灯不表示所有其他检查通过；需对应结果一起审阅。|

依赖不变量：`F:/kakou/global.json:3-5` 固定 SDK **10.0.400 / rollForward=disable / allowPrerelease=false**；`F:/kakou/Directory.Build.props:6-13` 为 warnings-as-errors、locked restore、NuGetAudit **true/all/low** 与 NU1900–NU1905 errors；`F:/kakou/NuGet.Config:3-27` 为 require signature、明确源/映射/审计源、trusted signers。不得降低。上述 CI 私有 fresh 根是既有 hosted workflow 行为，不是给本地另建缓存/输出根的授权。

## 5. 具体差异与遗漏风险（不提出降低门禁）

1. **11108 不是完整 CI 选择器。** `F:/kakou/docs/model-project-root-admission.md:148-164` 采用前一轮 U/I 加 F，且 DurableCommandExecutorTests 仍 ReceiptStructure-only；`F:/kakou/docs/model-catalog-utf8-admission.md:139-169` 又引用两个既有文档组合选择器。可复用其历史身份摘要 `f735e3d059c32f71f57f5ba150a34cfc6958a14599344628834d0f47a5e37427`（前文:140），不能将该组合当作 P:414 的无过滤 solution 运行。本报告没有为追平数字而展开更多历史，也未取得一份当前完整发现身份清单。
2. **“全 solution 绿”不单独关闭 Docker/跳过验收。** full-solution 步在 sandbox 配置/构建之前，Docker mandatory 在后续独立步骤。`F:/kakou/tests/CodingAgent.IntegrationTests/DockerTestAttributes.cs:27-45` 在非 required 且缺配置时返回 Skip；SQL 类似见 `F:/kakou/tests/CodingAgent.IntegrationTests/SqlServerTestAttributes.cs:27-41`，required 缺连接会在 fixture 抛错（`F:/kakou/tests/CodingAgent.IntegrationTests/SqlServerAgentJobStoreTests.cs:3754-3766`）。不能拿未设 mandatory 环境的本地绿灯代替 CI，也不能把正常分阶段跳过误作准许永久遗漏。
3. **诊断投影成功不是测试接受。** `F:/kakou/tools/ci/export_mandatory_test_diagnostics.py:140-165` 保存 Failed/NotExecuted；:168-189 校验两份程序集后明确标记 `diagnostic-only; not production acceptance`。因其退出0就忽略跳过会误报通过；历史4+4跳过仍缺当前身份/原因闭环，不能只看聚合计数。
4. **Gate 范围与事件有边界。** P:926-930 只聚合四个 job；默认分支制品链不在其 needs 内。PR 依赖扫描不能以非 PR 按规则 skipped 的一次运行证明已执行。实际 required-check/保护环境配置未查询，不能根据 YAML 推定线上已强制实施。
5. **OS/现场证据不能跨域替代。** 此 CI 的 runner 为 Ubuntu（P:118/854 等），L 为 Windows 选定回归，H 的 Windows 失败由 MAIN 独占处理。Kubernetes/SQL/live-named 合同与真实目标集群/SQL/provider 接受分别记账；不能由任一局部通过关闭 M1b 或 M2–M4。

边界核对：其他6个 workflow 仅核对触发器。`F:/kakou/.github/workflows/release-image.yml:3-7` 为 `v*.*.*` tag/dispatch；`F:/kakou/.github/workflows/release-csi-probe-image.yml:3-6` 为 `v*` tag；`F:/kakou/.github/workflows/release-azure-key-vault-verifier-image.yml:3-6` 为 `azure-verifier-v*` tag；`F:/kakou/.github/workflows/verify-azure-key-vault-release.yml:3-4`、`F:/kakou/.github/workflows/publish-evaluation-fixture-registry.yml:3-4`、`F:/kakou/.github/workflows/attest-restricted-workspace-materialization-live-evidence.yml:3-4` 为 dispatch。它们不是普通分支 push 自动完成的 M1a 证明；发布/现场适用性交给 MAIN/辅助B，不删除原要求，不触发这些流程。

## 6. 最多三项下一步与责任

1. **MAIN（本地整合，约20–30分钟）**：在安全检查点把本矩阵并入唯一计划，固定候选 SHA/event/环境；把11108、9 Gates、缓存audit只记 L。复用现有 selector/身份记录；缺完整发现身份或旧跳过身份就明确缺失，不用数量补证明。继续其现有 TLS 关键路径，不由助手重复调查；不因本报告启动被拒绝本地操作。
2. **仓库账户所有者（外部，等待时间未知）**：沿用计划已提出的唯一付款/限额修复请求，完成后告知；不再重复催询账户、不在聊天提供秘密。需要读取实际 ruleset/保护环境时，由 MAIN 在获准且有状态变化后做一次有界核验；不是本轮助手权限。
3. **MAIN / 获准 CI 负责人（有条件真实执行，时长待测）**：账户与环境可用且执行获准后，在原 workflow/既有合法环境运行候选 SHA 的完整适用矩阵，不改 triggers/checks/filters。保存每项 outcome、测试身份/跳过归属、fresh audit、扫描、CodeQL 与制品证据；默认分支条件链另需其授权。先锁定一个里程碑关键失败做冻结 RED→最小修复→相同 GREEN→受影响回归；未获许可则记录缺失事实与责任，不转而无限扫描。

## 7. 本轮执行声明

只读取相关本地文件、有限 Git diff/rev-parse 与单文件摘要，并直接写入 `F:/kakou/docs/ASSIST_TEST_BASELINE.md`。没有运行 build/test/restore/validator，没有访问 GitHub/API/外部账号，没有 TLS/PFX/证书存储、系统设置/服务、磁盘扫描/清理、源码复制/worktree/备份、提交/推送或子Agent操作。受保护三文件未修改，未读取其正文。未修改主计划或协调文件；本报告交付后停止，不继续轮询或扩展任务。

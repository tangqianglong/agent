# Agent 生产交付计划

更新：2026-09-18 UTC。当前唯一交付索引；历史证据保留，不按轮次或测试数量判断交付。

**repository/local contract passed; live production acceptance pending**

这里只表示下列有边界的本地合同；M1完整测试、历史Windows TLS问题及现场验收均未关闭。

## 1. 范围与判定规则

- R1：用户要求可正式生产运行的 Agent；覆盖安全、可靠性、可观测性、故障恢复、供应链、测试和部署。
- R2：用户 heartbeat 要求实际修改、失败优先测试和 Gate；NuGet direct/transitive audit、现有 fail-closed 与 Replay tuple 不得削弱。
- R3：版本代码放到 tangqianglong/agent，最终不保留本地源码；当前工作副本仅为未完成的临时迁移，不能冒充已满足。
- R4：只整理/清理能证明由 Agent 创建的文件，不碰用户/CRM；统一分类，归档上限10,000,000,000字节。CRM暂停不等于暂停本项目。
- R5：持续推进不等于无期限扫描。保留 F:/kakou/AGENTS.md 的有限里程碑、外部阻塞及存储要求；本文件不授权部署、签名、计费变更、清理或新任务/agent。

首发部署尚未由用户确认。仓库现有生产文档基线是 Linux/Kubernetes、分离 API/Worker、SQL Server 与隔离执行面；这是已有实现，不是用户已批准的部署选择。
用户 heartbeat 明确禁止在列举的 GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR 等现场验收完成前宣称生产通过。
因此全部保持未关闭；同时把“是否属于首发拓扑”单独记为待确认。不能因仓库支持某平台就扩张首发，也不能把未确认项悄悄删除或以本地测试代替现场证据。

状态仅用：LOCAL-PASSED（有边界的本地通过）、PENDING、EXTERNAL-BLOCKED、STALE/UNVERIFIED、ACCEPTED（指定需求及目标环境真正验收完毕）。目前没有整体生产 ACCEPTED。
现有工作流、策略文件、runbook 的所有强制子检查继续有效；下表是索引，不取代或缩小其测试/准入清单。

## 2. 当前证据与已闭合事项

- 业务修复基线：255942099fecb472755e40eb907f9ca8c87fbee0，分支 codex/sql-fixture-cleanup-reliability。
  2026-09-18T03:38:41.439080Z 正常 push 完成；独立 ls-remote 于03:39:10.781797Z确认同一SHA。
- 已闭合本地安全缺口：项目根重定向到保留元数据/凭据目录时失去祖先限制；真实校验、FileTool、索引与新鲜索引到 Developer 读取链复现并修复。
  F:/kakou/docs/model-project-root-admission.md：冻结RED8通过/30失败，完全相同GREEN38通过；只增加14行生产逻辑。只关闭该本地缺口，不关闭整体文件隔离或生产安全要求。
- 本机 Windows，既有.NET10.0.400、Release、no-restore/no-build测试；选定回归11108通过，保留前11070全部身份，零失败/跳过。
  这不是全套通过。集合SHA256：f735e3d059c32f71f57f5ba150a34cfc6958a14599344628834d0f47a5e37427。
- 9项最终Gate于03:38:11.922869-03:38:14.282877Z通过：文本卫生、SDK身份、NuGet恢复边界、生产/发布shell、Replay、发布生产Gate、Kubernetes合同、Azure verifier运行合同。
- 23项目缓存NuGet direct/transitive audit于03:34:20.828968-03:34:24.148791Z报告0漏洞项；23 assets与基线一致。
  漏洞源新鲜度未独立证明。缓存审计不等于fresh restore/online audit。true/all/low、warnings-as-errors、locked restore、trusted signers不变。
- 本交付计划是上述业务SHA的文档后继；不改变生产代码、测试选择、依赖或环境。只有这些前提仍完全一致时才复用以上证据。
  本文档发布SHA的线上CI未观察；不会把前一SHA的计费失败原因套用到它。
- 2026-09-18本轮M0/M1观察基线：c43e0bc1dc51df9e6fd90f358aea8aef6a6d280c。1759份tracked文件逐字节匹配上次快照，SHA256为ccd64697b06ad70bed72c935053a349a222ae90c5fa72db03457711acc9f0b1a；只变更本计划及两份静态辅助报告，不改生产源码/测试/选择器。未重跑或扩大11108集合。
- 本轮新执行：TLS捕获解析10项于03:54:10.992467-03:54:12.917283Z通过（0失败/跳过），只验证字节解析，不建立TLS、不创建证书、不证明20项握手失败已修复。
  精确filter：FullyQualifiedName~CodingAgent.IntegrationTests.OtlpPresentationTrustSeparationTests.CaptureParser；沿用已构建Release、--no-build --no-restore及既有环境。身份SHA256为928264a6d03dba62412614c14cc43d4f2e93028c33cacda45b9a260781cdd0b4，stdout为1188c5184b41e9f1001b8cb3f51bb909f0fedd57cad678302714ee4f85b555e5（2332字节，stderr0）。
- 本轮缓存NuGet direct/transitive audit于03:54:12.917283-03:54:15.283006Z再次exit0：23项目、0漏洞项，23份assets与批准基线及审计前后均相同；stdout5609字节，SHA256为65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a，stderr0。漏洞源新鲜度仍未独立证明。
- 本轮文档集成九项合同Gate于03:59:32.551945-03:59:34.979173Z全部exit0（文本卫生1761文件）；脚本清单与前述九项相同。这不是执行完整CI或部署；提交前仍校验最终文档/暂存范围。
- 两份限定辅助报告经MAIN审阅：F:/kakou/docs/ASSIST_TEST_BASELINE.md、F:/kakou/docs/ASSIST_DEPLOYMENT_PREFLIGHT.md。均为c43e0bc的静态入口/依赖清单，不是助手执行验收；只关闭“清单形成”子交付，生产接受项仍为0。

## 3. 有限里程碑与待验收项

所有工时是专注工作估计，不是承诺；外部等待不计入。发生已证明的关键安全缺陷可调整顺序，但必须记录对里程碑的影响。

| ID / 优先级 / 需求 | 用户可见结果与精确关闭检查 | 当前证据、状态 | 责任 / 下一步 | 估计与不确定性 |
| --- | --- | --- | --- | --- |
| M0 / P0 / R1-R2 | 首发拓扑和验收边界可执行：确认OS/托管方式、模型服务、SQL、签名方案、环境归属；逐项确认第4节是否首发必需，用户批准且没有默删heartbeat要求 | PENDING；c43e0bc的现有入口及副作用清单已静态整理，尚无用户环境选择 | 用户决定；按第6节提供首发环境/负责人或受保护记录位置，固定目标ID和候选SHA；不替用户选平台 | 输入到齐后30-60分钟绑定环境；外部等待未知 |
| M1a / P0 / R1-R2 | 现有production-ci所有适用job/check、fresh locked restore+audit、构建、完整测试及扫描在候选SHA完成；不得扩大排除或靠跳过获绿 | 历史账户EXTERNAL-BLOCKED；当前SHA线上UNVERIFIED；九job及完整子检查已静态核对，选定11108/九合同Gate不等于完整CI | 账户所有者修复后通知；MAIN依辅助A矩阵执行原流程并核验事件条件、跳过原因与实际required-check配置，不改触发器 | 静态清单已交付；环境恢复后完整运行时长待测，不从选定套件外推 |
| M1b / P0 / R1-R2 | 历史20项Windows OTLP TLS失败和环境跳过逐项有归属：当前相同身份复现、判定产品/环境原因，冻结RED最小修复相同GREEN或有证据的既有修复；不取消强制测试 | 20项源级身份/受限调用已定位；运行STALE/UNVERIFIED，10项纯解析通过不能替代；历史4 SQL+4 workflow跳过仍缺精确身份/原因 | MAIN负责归属；Windows PFX/证书存储限制先由用户明确解除相应范围，才可按第5节原fixture取证；不换工具绕过 | 获准且环境齐备后30-60分钟首轮20项及原因核对；修复工时取决于真实失败，仍未知 |
| M2 / P0 / R1-R2 | Agent在选定非生产环境实际完成授权任务、审批、隔离修改、build/test、提交/拒绝/取消，并跨API/Worker重启恢复；SQL租约/fence/idempotency/ledger、模型失败、超时、断网及命令失败都产生正确终态和不确定状态 | PENDING；本地合同不能代替真SQL/Docker/provider；当前SHA无该现场证据 | 用户提供受控环境及最小身份配置（不在聊天贴密钥）；本地复用 F:/kakou/docs/production-deployment.md、F:/kakou/docs/operations-runbook.md 和原CI故障/集成Gate，保留每一强制用例 | 环境就绪后1-2工作日初次验收；故障修复另计，权限/服务配额不确定 |
| M3 / P0 / R1-R2 | 可验证的不可变制品：同SHA/digest通过build/scan/SBOM/provenance、OIDC签名与独立校验后才允许提升tag；错误主体/摘要/过期/撤销应fail closed | PENDING；F:/kakou/.github/workflows/release-image.yml等只有本地合同通过，无实际发布签名接受 | 用户/发布负责人批准受保护环境；按现有release与Azure verifier链逐项取证，不用普通git push替代release | 就绪后0.5-1工作日首次链路；外部信任配置、额度与签名授权高不确定 |
| M4 / P0 / R1-R2 | 目标部署可运维：真实API/Worker/网络/存储/身份校验，健康/指标/日志/告警送达，压力与资源预算、滚动更新、freeze/drain、回滚、重启/节点故障、备份恢复/SQL HA-DR达到既有策略阈值；target证据不能被本地静态结果替代 | PENDING；当前只有Kubernetes/Azure静态合同；没有目标集群、真实CSI/CNI/OTLP、DR现场证明 | 用户/运维指定目标与演练窗口；本地按第4节harness和runbook执行已获准的完整检查；危险演练需单独批准 | 环境就绪后1-3工作日首次演练；存储/HA-DR/负载结果可能扩大工时 |
| M5a / P1 / R3 | 版本只存GitHub：远端SHA独立一致；最终没有本地源码/.git副本，且在移除前确认活动任务终止、回溯可用、仅删除已知自有范围 | PENDING；源码推送已达成，本地 F:/kakou 与.git仍在；不得宣称GitHub-only完成 | 用户批准并决定最终交接/停用时机；本地先完成证据和目标迁移，既有删除拒绝不重试 | 放行后30-60分钟规划核验；清理时长未知 |
| M5b / P0存储约束 / R4 | 已证明自有的生成物集中分类、归档不超过10,000,000,000字节；超限只清理批准且可证明安全的内容，不碰用户/CRM/活动缓存 | EXTERNAL-BLOCKED、容量UNATTESTED；扫描/清理已拒绝，未绕过；无新源码副本、备份或输出根 | 用户恢复限定归档只读盘点授权后先测量；有超限清单再明确安全清理范围。拒绝未解除前不扫描、不删 | 授权后盘点通常15-30分钟；现有体积/文件数未知，删除不包含在估计中 |

首轮估计不能相加当作发布日期：M0、账户/环境/权限和M1b缺陷事实尚未闭合。只有得到这些结果后才能给出可信的最终交付日期。

## 4. 现场验收声明盘点（全部尚未接受）

下表每行都继承M0的首发适用性待确认、M1/M2/M3/M4的责任和预算；未知不是通过。
“代码/策略存在”仅用于定位检查入口。禁止因历史摘要罗列平台而直接增购云资源或额外建设一套平台。

| 现场项 / 原始需求 / 首发适用性 | 精确验收入口与关键证据 | 当前SHA/环境事实 / 状态 | 负责人 / 下一决定性动作 / 工时不确定性 |
| --- | --- | --- | --- |
| GitHub CI / R1-R2及明确heartbeat / 仓库托管已选择，Actions需可执行 | F:/kakou/.github/workflows/production-ci.yml：指定SHA、所有required检查真实执行，不能是0-step；制品/结果绑定同SHA | 2559420已推送；该SHA CI UNVERIFIED。上次确证账单阻塞见第5节 | 账户所有者修复计费/额度后通知；仅届时做有界观察和原工作流运行；外部等待未知 |
| Azure Key Vault / R2显式声明、R1签名边界 / 首发方案未确认 | F:/kakou/.github/workflows/verify-azure-key-vault-release.yml、F:/kakou/tools/ci/validate_azure_key_vault_release_manifest.py：目标tenant/vault/key/version、最小权限、签名/独立验证、撤销/轮换失败用例与同digest关联 | 2559420只有verifier静态合同；无现场Azure证据 | 云/密钥管理员确认是否首发、配好受保护身份后运行既有验收；0.5-1日初次检查，权限故障未知 |
| Kubernetes/CNI/CSI / R1部署可靠性、R2显式声明 / 仓库基线但用户未确认 | F:/kakou/tools/ci/run_kubernetes_target_acceptance.py 与 validate_kubernetes_target_acceptance.py；run_kubernetes_workspace_csi_lifecycle_acceptance.py；API failure-domain、egress、namespace resource governance、restricted workspace materialization既有live validators与policy全部保留 | 2559420本地合同通过，不证明集群、kubelet/Ingress/CNI/CSI/RWX/节点故障 | 集群运维提供专用目标/最小身份及演练批准；先锁定context/UID/digest再验收；1-3日，真实拓扑未知 |
| SQL Server与HA/DR / R1持久化恢复、R2显式声明 / 现有durable生产拓扑依赖，首发实例待定 | 原production-ci SQL集成；F:/kakou/tools/ci/validate_sql_ha_dr_live_acceptance.py、F:/kakou/deploy/sql/sql-ha-dr-live-acceptance-policy.json；真故障后的fence/idempotency和独立备份恢复证据 | 2559420无现场SQL证据；历史157通过/4未执行不是当前验收 | DBA提供隔离数据库/最小角色/备份恢复环境；按原Gate验证，不手改durable状态；0.5-2日，HA/权限不确定 |
| OIDC / R1身份/供应链、R2显式声明 / 取决于受保护发布及云方案，未确认 | release-image及Azure/restricted-materialization既有验证链：真实issuer/subject/audience、环境保护、过期/错主体拒绝，不能用本地伪JWT证明身份建立 | 2559420无真实token交换/主体信任证明 | GitHub/云/集群身份管理员确定信任策略；在获准的发布链验证；约半日，信任联调未知 |
| Sigstore/attestations / R1供应链、R2显式声明 / 现有release链，是否首发按M0确认 | F:/kakou/.github/workflows/release-image.yml：不可变digest签名、GitHub attestations、SBOM/provenance、独立身份验证及失败门禁，全部保留 | 2559420只有release合同；没有本次真实签名与透明日志/可信验证证据 | 发布负责人批准受保护执行，禁止为存代码触发release；约半日，外部服务/授权未知 |
| GHCR / R3已选GitHub源码但不等于选GHCR制品，R2显式声明 / 未确认首发registry | 同一release-image链：push后读回digest、针对不可变digest扫描/运行/签名、验证后tag promotion、部署引用一致 | 2559420的git push只证明源码，不证明容器仓库/镜像交付 | Registry负责人配置限定发布权限并确认仓库；M3获批后执行；约半日，权限/配额未知 |
| 模型provider / R1可用Agent、heartbeat供应链/现场边界 / 必需，endpoint/model未选择 | 在选定真实provider完成发现与授权任务，验证认证、TLS、model selection/fallback、token预算、取消、429/5xx/坏响应、无秘密泄露；保留既有Replay | 2559420及前版只有本地合成HTTP/真实组件测试，无LLM/live-provider验收 | 用户提供provider/model及受保护配置位置，不贴密钥；M2受控任务验收；0.5-1日，配额/模型兼容性未知 |
| 可观测性、灾备与发布回滚 / R1 / 必需，后端/窗口待确认 | F:/kakou/docs/operations-runbook.md、submission admission与event archive runbooks、F:/kakou/deploy/observability既有策略：真实collector/backend、告警送达、冻结排空、崩溃恢复、独立恢复与回滚证据达到既有阈值 | 2559420无真链路/负载/DR验收，Windows TLS历史失败未关闭 | 运维指定后端与演练窗口；先M1失败归属，再M4端到端；1-3日与M4重叠，不另行累加 |

## 5. 已知阻塞、历史失败和证据新鲜度

### B-CI：账户操作只请求一次

上次已观察SHA：adebc5f8e63bb87139fcc7bebb7adf25787220ac。
Run35302973720，suite95610999384，attempt1；Repository production validation job105469294624。
观察日期2026-09-18 UTC，CLOSED4/4；9个job全部0steps，3失败/6跳过；注释确认为账户付款失败或支出限额。
现存内存回执未保存CI注释请求的秒级时间；03:23:23.606446-03:23:24.080135Z是该SHA远端ref核验时间，不能冒充CI观察时刻。

**唯一账户动作请求：请仓库账户所有者在GitHub Billing & plans修复付款/支出限额，完成后告知。不要提供银行卡、token或其他秘密。**
没有修复通知或可观察外部状态变化，不再因新commit重复查询该账户阻塞；不跳过CI、不改触发器、不降低required checks。
2559420与本计划后继SHA均标UNVERIFIED；不能用旧注释断言新SHA当前失败原因。

### B-TEST：历史失败与跳过的有限归属（MAIN，当前源级检查）

历史输入：F:/kakou/docs/REPOSITORY_STATUS.md 的2026-09-09 round552；比较业务基线50a164fde6c39f9700ac8fc470acb1741cd0f323。
本轮仅定点读取已知 F:/kakou-agent-generated-archive-20260902/gate-and-test-evidence/round552-operator-tls-validation-authority-20260909/FINAL-RESULT-COMPARISON-UNSEALED.json，未扫描归档。
该文件3207字节，SHA256为33e7b423dad9b27bd724d6ecc44b607f1cd42640311637e9fa34a94c4df6c8f7，observedUtc=2026-09-09T15:57:58.478280+00:00。
它只证明当时汇总：原212 TLS=192通过/20失败；SQL161=157通过/4 NotExecuted；workflow375=371通过/4 skipped；不是当前运行证据，也不含精确原始失败消息/stack或八项skip身份。

20项当前源码身份均在 F:/kakou/tests/CodingAgent.IntegrationTests/OtlpPresentationTrustSeparationTests.cs。
以下为源码逐项枚举，不冒充新执行日志或已追回的历史raw rows；完整类名前缀为CodingAgent.IntegrationTests.OtlpPresentationTrustSeparationTests。

| 方法及精确参数 | 身份集合 / 断言 / 归属 |
| --- | --- |
| ActualTls12ClientCertificateMessageContainsEverySuppliedIssuer(overlap, includeRoot, ecdsa)，:524-529、564-582 | 16项：每个overlap=none/root/issuer/all分别对应(false,false)、(false,true)、(true,false)、(true,true)，布尔顺序固定includeRoot/ecdsa；实际TLS1.2 Certificate消息须有leaf+两级issuer，若含root须与指定root一致，不能混入collector root。MAIN负责源级/产品归属，现场执行受下述权限约束。 |
| ActualFactoryAuthenticatesToIndependentRootsOnlyPeer(ecdsa, protocol)，:334-436 | 4项：(false,TLSv1.2)、(true,TLSv1.2)、(false,TLSv1.3)、(true,TLSv1.3)。调用 F:/kakou/tools/ci/otlp_roots_only_peer.py 的独立Python/OpenSSL roots-only peer；先证明full-chain参考可用且leaf-only参考被拒，随后检查真实factory请求和协议，TLS1.2另核对wire链。MAIN负责，Python/OpenSSL可用性也是原fixture前提。 |

该fixture SHA256为2ef026644a54ff1a9acc8ebe06e1997b3026d454585a5a00cfa226c502ad19ec；生产 F:/kakou/src/CodingAgent.Api/Configuration/AgentOtlpSecureHttpClientFactory.cs 为adbcd2c0f66bf4d2a394a3815d4125578067e4abd9df2d78f45476a867b92157。
两者与50a164f的Git blob逐字节相同，故不能说本轮已实现修复；其他依赖/环境及native行为不能仅凭两份源码推断。

**原样复现为何未执行：** 全20项均构造PresentationFixture；:891-896会Export(Pkcs12)及Windows DefaultKeySet LoadPkcs12；:987-1006的Dispose访问CurrentUser/LocalMachine CA store，发现精确自有生成证书时会ReadWrite/Remove。真实factory的:239-265也有Windows PFX重新导入。因此“只跑测试”并非无证书/私钥存储副作用，已拒绝的Windows private-store/PFX范围没有重开。本轮没有访问store、生成PFX、安装证书、执行peer或改系统设置。

**已知接线而非已证实新根因：** factory :85-99、117-126在Windows不构造native ClientCertificateContext，选择自有leaf；:538-543保留issuer库存。库存存在不能证明native wire发送完整链，当前源码也不足以区分具体native/环境失败。不得为取绿向全局store灌CA、放松远端验证/信任边界、引入未获准替代worker或取消原20项。

**下一决定性检查（尚未运行）：** 获得精确Windows合成PFX/证书存储操作授权与安全环境后，沿用原fixture、既有SDK/cache/TEMP/build根、Release/no-restore；固定生产/fixture字节，filter为FullyQualifiedName~CodingAgent.IntegrationTests.OtlpPresentationTrustSeparationTests.ActualTls12ClientCertificateMessageContainsEverySuppliedIssuer 或 FullyQualifiedName~CodingAgent.IntegrationTests.OtlpPresentationTrustSeparationTests.ActualFactoryAuthenticatesToIndependentRootsOnlyPeer（dotnet OR组合）。核验恰好20个上述身份、逐项outcome、实际失败位置、peer控制/协议/wire证据；原20/25秒deadline不变。未获准就保持STALE/UNVERIFIED，不换工具/平台绕过；若建立产品缺陷，才进入冻结RED→最小修复→同一GREEN→受影响完整回归。

**八项历史跳过仍UNKNOWN：** 定点汇总、短报告与辅助A均未提供四个SQL NotExecuted/四个workflow skipped的精确方法与原因。当前源码确有环境条件Skip（F:/kakou/tests/CodingAgent.IntegrationTests/SqlServerTestAttributes.cs:27-41），但不能据此给历史八项猜原因。MAIN需已知原逐项回执位置（定点读，不扫归档）或获准原CI新执行的完整逐项诊断；先保留历史未闭合项，再核对当前身份/跳过归属，不能把新绿灯写成已追回旧身份。SQL required模式和完整Python discovery继续保留。round543释放阶段超时同样STALE/UNVERIFIED，未证明因果修复。

### B-MATRIX：辅助清单已审阅，不是执行结果

- F:/kakou/docs/ASSIST_TEST_BASELINE.md列出production-ci九job、全部内部检查及事件条件。MAIN抽查workflow SHA256为30e4fa9b301ecf1d43cf57442d03dc5323097d2764031a7617b003efa4db1894；:408-417是无filter的完整solution+mandatory SQL，:924-978的聚合Gate仅依赖四job，不能替代默认分支的两条签名/清理链。实际branch protection/ruleset尚未观察。
- 现有九job均ubuntu-24.04，没有Windows CI job；保留Windows历史失败归属，不把Linux通过记成Windows修复，也不未经M0确认新增平台矩阵。11108、纯解析10、九合同脚本均不等同完整.NET/Python/Docker/CodeQL/扫描/制品接受。
- F:/kakou/docs/ASSIST_DEPLOYMENT_PREFLIGHT.md按S0已有本地输入、S1本地产物写入、S2网络/认证读取、S3变更/任务/清理区分入口。本轮未运行其验收命令；特别是target runner有runtime清理及身份生命周期，CSI可能保留PVC/PV，部分“validator”会联网验证attestation，不能以名称含预检就自动运行。
- 源码托管到GitHub不代表已选择GHCR；Azure receipt签名和OCI Sigstore制品签名不互相替代。既有模板中的占位digest/identity不自动替换，不猜独立expected值。上述全部仍由第4节的目标环境与责任人关闭。

### B-STORAGE与拒绝范围

10GB以十进制10,000,000,000字节计。当前归档体积UNATTESTED；此前扫描/清理拒绝仍有效，不通过另一工具重试。
本地源码迁移也未完成，活动checkout/.git不得擅删。协调文件AGENTS.md与三份继承未跟踪文件继续保护、不混入业务提交。
已有关闭的lease预算/定时器/fenced持久化、source-lease调度、strict-json worker、OTLP/model-catalog monotonic、浏览器deadline、WindowsTLS私有存储/PFX、operator SQL revocation、auditvalidator等范围不因本计划重新开放。
需要恢复某项操作时必须明确其范围和必要性，不能用“生产目标”作为笼统授权。

## 6. 下一单里程碑与必要确认

**本轮已闭合的子交付：** M1a强制清单、M1b的20项源级身份与受限步骤、M0/M2-M4前提/副作用索引；不是这些里程碑已验收。八项历史skip原始身份、Windows当前行为及所有live结果仍缺失。本轮不为增加commit/测试数另开无关修复。

**下一单里程碑仍是M0/M1：固定首发环境与获得一项合法、决定性的失败复现。**

1. 用户可提供既有受保护环境清单的位置及负责人；最少需首发OS/托管方式、隔离验收环境、模型provider/model、SQL/执行存储、发布签名/registry、观测出口和演练批准人。详细字段在辅助B第1节，无需聊天发送密码、token、私钥或kubeconfig。Linux/Kubernetes分离API/Worker仍只是仓库基线，不是默认批准。
2. Windows历史20项按B-TEST明确受限操作；只有对应授权解除后才执行原fixture。当前可合法进行的源级归属和纯解析检查已完成；没有新事实时不继续猜测native根因或换工具重试。授权且环境就绪后预计30-60分钟得到首轮逐项结果，缺陷修复时间仍待事实决定。
3. B-CI沿用一次账户修复请求，未收到修复/真实状态变化不轮询新SHA。八项skip需已知逐项回执或获准CI逐项诊断。B-STORAGE未解除前容量仍UNATTESTED，不扫描、不清理、不删除checkout。外部等待未知，不能相加工时承诺生产日期。

拿到决定性结果后只选一个验收阻断问题修复；其他改进入待办。一个子项阻塞不代表整体goal已阻塞/完成，不把文档交付或本地绿灯升级为production accepted。

## 7. 不变量与证据索引

- 精确Replay：openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec。
- 不弱化fail-closed，不改NuGet true/all/low、locked restore、trusted signers、warnings-as-errors；保留现有mandatory测试、选择器和回归身份。DurableCommandExecutorTests仍ReceiptStructure-only，未获准范围仍关闭。
- 当前回归重现/身份、生产diff与限制：F:/kakou/docs/model-project-root-admission.md。
- 上一轮回归入口：F:/kakou/docs/model-catalog-utf8-admission.md；更早选择器：F:/kakou/docs/dotnet-test-failure-ownership.md。
- 部署与运维细项：F:/kakou/docs/production-deployment.md、F:/kakou/docs/operations-runbook.md、F:/kakou/docs/submission-admission-control.md、F:/kakou/docs/event-archive.md；其全部强制子检查不被本表覆盖或删减。
- workflow与策略源：F:/kakou/.github/workflows、F:/kakou/deploy/sql、F:/kakou/deploy/kubernetes、F:/kakou/deploy/observability。

未经上述真实验收，不把阶段结论升级为production accepted。也不以新增轮次、commit、测试数或运行时间代替需求闭合。

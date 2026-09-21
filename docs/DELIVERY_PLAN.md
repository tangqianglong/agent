# Agent 本机生产交付计划

Updated 2026-09-21; single delivery index. Branch `codex/sql-fixture-cleanup-reliability`, checkpoint parent HEAD `31554df` (`fix(agent): reject corrupt persisted journal states`); the worktree carries the focused persisted Action Journal counter reconstruction repair, formal regression source, and operator-contract updates. The continuing Goal is active. Routine Agent architecture, source, tests, audits, documentation, and local commits are delegated to MAIN without command-by-command approval; reserved boundaries remain billing, formal release, user/CRM data, private keys/PFX/certificate stores, and irreversible system operations. All ten identified `DispatchCount`/`EventSequence`/`OperationSequence` materialization points now validate their durable ranges before domain use. A zero-disk exact-helper probe preserved four legal boundaries and rejected three invalid values; the exact two new xUnit methods compiled in memory and passed four focused invocations. Current source/test syntax diagnostics are zero, all 29 SQL raw-string blocks and the complete `GetInt32` ordinal trace are byte/order-equivalent to the parent, and the changed files remain strict UTF-8/LF/no-BOM. A bounded no-restore direct/transitive NuGet vulnerability audit completed for all 23 projects with zero reported vulnerable packages; a fresh restore-backed audit, Release rebuild, and formal project xUnit remain pending because the canonical build-output budget Gate remains at its last observed stop state. Live production, real SQL counter-tamper acceptance, real-provider/recovery acceptance, and final user acceptance remain pending.

**repository/local contract passed; live production acceptance pending**

这里只表示已列明的局部本地合同；完整回归、真实本机运行、安全与恢复验收均未完成，不是 production accepted。

## 1. 最新用户事实与范围

2026-09-18 用户原话：**“本地部署，然后githup只做版本管理啊”**。

- R1：首次交付运行在这台 Windows 本机；GitHub 仅保存源码版本。不再让用户选择云平台，不把 GitHub Actions 的历史计费问题当成本机交付的通用前置条件。
- R2：生产安全、隔离、SQL 持久化、真实模型调用、审批、取消、恢复、可观测性、回归与实际运行证据继续保留。NuGet direct/transitive audit、fail-closed 和 Replay 身份不得削弱。
- R3：旧“最终不留本地源码”与本机部署/活动开发有冲突，显式待澄清。建议解释为“保留一份活动源码与必要运行文件；版本历史放 GitHub，不制造各版本副本/备份”。本次不擅自认为旧要求已满足，也不删除 F:/kakou 或 .git；该保留问题不阻塞当前只读验证及计划修订。
- R4：不碰用户/CRM；归档上限仍为十进制 10,000,000,000 字节，不得改名/迁移规避。2026-09-18新增有限授权：协调会话独占清理执行，先只读盘点 F:/kakou-agent-generated-archive-20260902；完成保留路径约定后，仅删除可证明由Agent生成且已不用的临时测试项目/用例/输出。正式回归测试、未闭环失败证据、活动输出/缓存/运行态、用户/CRM数据、来源不明文件和五个继承未跟踪文件不在授权内。MAIN不并行盘点或删除，不新增扫描/备份根；具体既有拒绝与执行限制仍须遵守，不能再把全部生成物清理一概写成未授权。此为先前授权记录，归档已删除后的当前操作以R7为准，不继续归档盘点。
- R5：本次有限清理授权不扩展到其他操作：不启用虚拟化（后续R9/R10明确批准的最小组件步骤除外）、不安装其他软件、不改服务/防火墙/DNS/证书、不访问证书存储或生成 PFX、不建立 SQL 库/身份、不做模型真实调用、不复制源码或擅建新输出根（R8明确批准的单一当前工作根除外）。不新建主任务，不新增/重启辅助 Agent。
- R6：2026-09-18用户再次明确核心交付验收：现有Agent完成一次受控真实.NET开发任务，读项目→改代码→构建/测试→修复→审查→用户确认成果。原本地安全/持久化/恢复要求作为该真实任务的必要边界保留，不扩张为全部云平台建设或用更多静态清单替代用户确认。

- R7：2026-09-18最新用户原话：“好了，现在kakou-agent-generated-archive-20260902已经删除了，继续开始任务吧”。协调者报告 F:/kakou-agent-generated-archive-20260902 的os.path.lexists=False；MAIN不重复遍历或恢复该根。原主线/原目标继续，不新建目标、助手、会话、源码副本；不安装软件或改SDK pin/锁文件。只复用已查实的常规SDK/共享依赖，新增当前工作输出位置须先明确小预算并获准，不能捆绑28GiB运行设施或恢复历史轮次。约16:24北京时间协调者恢复同一持续Goal，MAIN随后get_goal已实查active；此前SQL blocked及三次计数不计入本次续跑。16:33曾因输出目录边界标blocked；后续预算源码阶段17:03曾再标blocked。当前用户已明确批准R8范围，工具回读active；历史计数及未批准结论不再作为本轮阻塞。

- R8：2026-09-18用户针对唯一当前输出提案明确回复“允许”。仅创建/使用 F:/kakou/artifacts/current 及第2.5节五个角色目录，2GiB总预算、1.5GiB停止线、不自动扩容；首次已执行locked restore → Release build → 原32项资源准入回归。同一继续开发请求下，同一修复的后续非现场受影响验证沿用该根与预算，第2.7节已执行61/264与23项目audit，不另加逐命令审批门槛；这不是完整套件/现场副作用的一揽子放行。此目录授权不再重复索取；不包含28GiB运行设施、额外输出根、安装/证书/系统/SQL/模型配置、删除或旧归档恢复。

- R9：2026-09-19用户针对“一次UAC，仅执行第3.3.2节前置检查和三个Hyper-V组件启用，不自动重启、不操作SQL/证书”明确回复“允许”。这解除该次管理员执行/组件范围的授权缺口，不是重复的R8输出授权。已实际执行一次提权预检并退出；不把授权解释为无限次提权、绕过检查、重启、清除维护标记或其他系统/运行设施操作。

- R10：2026-09-19用户明确：“允许第二次 UAC，保留 Chrome 记录，按原方案启用三个 Hyper‑V 组件，不自动重启。”仅授权本次新的标准UAC、既定前置检查及第3.3.2节原命令；已实际完成（第2.15节）。不扩展为无限次提权、清除Chrome记录、重启、虚拟机/网络/SQL/证书或其他运行设施授权。

- R11：2026-09-19用户明确“已重启”。这是R10之后真实外部状态变化，已核验且解除待重启子项；不是新UAC、VM/网络/SQL/证书/模型操作授权。原Goal本轮get_goal回读active，继续同一任务，不新建或沿用旧三次阻塞。

- R12：2026-09-19用户明确“允许一次只读 UAC”。已于11:36使用且子进程exit1自然退出；只读交换机观察成功、管理接口映射守卫停止（第2.17节），不意味着整个检查通过。仅此一次，不自动重试或扩大查询/身份；不授权组件、VM/VHD/交换机/NAT/IP/DNS/防火墙/SQL/证书/Chrome/模型/删除/重启等变更。修复探针的源码和离线测试属于原MAIN代码范围，并非新的提权授权。

- R13：2026-09-19用户再次明确“允许，允许统统允许，别tm在sb一样暂停了行不行”。接收为待处理只读UAC及继续既定开发的明确授权，同范围必要、非破坏性诊断不再人为拆成逐命令审批。已用一次UAC；真实结果是查询成功但0匹配，不是新的系统拒绝，因此在同一管理接口范围以普通身份执行精确NetAdapter别名查询并核对已获MAC，不是借另一工具绕过权限拒绝。未重新调用被拒的非提权Hyper-V查询。此前计划中对每次映射方法修订再请示是自设流程，不能替代用户拒绝；本轮据新授权修正。此授权不无限扩展到删除、证书/SQL/共享服务变更、付费、安装/重启、28GiB运行根或未明确的新系统实施；具体既有拒绝继续遵守。

- R14：2026-09-19用户进一步明确“我关于agent的开发已经全权交给你了”。MAIN据此自主连续推进Agent源码、正式测试、构建、NuGet direct/transitive审计、现有输出根内证据和常规本机非破坏性验证，不再把未逐条批准当成普遍停工理由。只有付费、用户/CRM数据、私钥/PFX/证书存储、正式发布和不可逆系统操作仍需停在边界前说明；已有具体执行层拒绝也不换工具绕过。本事实不把未执行的VM/ISO/安装、SQL/模型或外部CI冒充为通过。

状态：LOCAL-PASSED=指定本地检查通过；PENDING=尚未完成；AUTH-BLOCKED=操作尚未获准；HISTORICAL/UNVERIFIED=历史或不足以支持当前状态；NOT-FIRST-DEPLOYMENT=不属于此次本机方案，不表示该平台验收通过。没有整体 ACCEPTED。

此前 heartbeat 罗列的云平台现场要求在第4节逐项重映射；不能把“不适用首发”写成“通过”，也不删除相关源码、测试、策略或 workflow。现有强制检查的执行方式如需适配本机，先给精确差异与授权方案，不静默改变。

## 2. 本机事实与分阶段实际执行证据

**删除后的证据边界：** 据用户与协调者，旧归档根已不存在。该根内SDK、r440b构建/assets、r469环境/临时目录、旧包缓存及round700/round552等原始证据均不再可从原路径取用；下文历史摘要/哈希仅保留追溯，不代表原始文件仍可复核，不得继续no-build/no-restore或宣称重获旧测试证据。源码/锁文件和Git内文档保留；新构建须生成当前成果，不恢复历史轮次。

### 2.1 只读资源探测

2026-09-18 查询 Win32_OperatingSystem/ComputerSystem/Processor、F: 逻辑卷元数据、限定命令路径与已知服务：

- Windows 11 专业版，10.0.26200，64位，20 个逻辑处理器；物理内存 34,138,931,200 字节（约31.79 GiB），采样空闲 10,313,183,232 字节（约9.61 GiB）。空闲值是瞬时采样，不是已获分配的额度。
- F: 容量 193,367,576,576 字节，采样空闲 46,459,678,720 字节（约43.27 GiB）。这里只读卷统计，没有遍历归档；归档是否低于10GB仍 UNATTESTED。
- 固件虚拟化能力字段为 true，HypervisorPresent=false。未证明 SLAT/全部 Hyper-V 功能就绪，也未启用组件或重启。
- 初始探测确认MSSQLSERVER服务Running/Auto、SQLCMD已在PATH，当时没有连接SQL。随后第2.4节的单次metadata查询确认版本16.0.1200.5、Express Edition (64-bit)、EngineEdition=4；不证明许可证/补丁适用性、Agent专用库、生产TLS、TCP端口、最小权限或容量可用。没有读取用户数据库、操作CRM或更改服务。
- Docker 不在 PATH，两个标准 Docker Desktop 文件路径不存在；不冒充全盘搜索证明“绝对没有 Docker”。wsl --list --verbose exit1 的 UTF-16 原文明确“未安装适用于 Linux 的 Windows 子系统”；没有执行它提示的安装命令。
- Git 与既有 .NET 工具可定位。验证仍使用原批准 .NET 10.0.400、Python 3.12、缓存/TEMP/ArtifactsPath，不切换 PATH 上另一 SDK。

首个合并资源命令因查询不存在的可选服务返回 exit1，部分结果不能冒充整体成功；随后定点服务查询 exit0 确认 MSSQLSERVER 状态，WSL自身 exit1 如实保留。没有安装、后台常驻进程或新输出目录。

### 2.2 决定性本地准入检查：已执行，不是只列命令

源码 F:/kakou/src/CodingAgent.Api/Program.cs:170-184 明确 Production 必须 Api/Worker 分离且使用 SQL Server；Combined 被拒绝。F:/kakou/src/CodingAgent.Infrastructure/Configuration/AgentExecutionOptionsValidator.cs:56-77 明确 Production Worker 必须 Docker、完整 mTLS 客户端配置、leaf/SPKI/daemon pins、digest固定镜像、只读root及 PullPolicy=never。不能用 Development + File + Host 冒充本地生产部署。

2026-09-18T05:00:45.061011-05:00:46.880344Z：沿用已有 Release，--no-build --no-restore，以下选择器 **45通过/0失败/0跳过，exit0**：

    FullyQualifiedName~CodingAgent.IntegrationTests.AgentExecutionOptionsValidatorTests.Validate_RejectsEveryContractBranch|FullyQualifiedName~CodingAgent.IntegrationTests.AgentExecutionOptionsValidatorTests.Validate_AcceptsCompleteProductionWorkerContract|FullyQualifiedName~CodingAgent.IntegrationTests.SqlServerConnectionStringProductionPolicyTests.

这些方法只构造内存配置和连接字符串，不打开 SQL、Docker、监听端口、证书/PFX或存储。结果证明现有拒绝/接纳规则可在本机测试，**不证明 SQL 连通、Docker 运行或本机生产已启动**。测试身份集合 SHA256=712e49b48f9d2c9ecacceb19e4176f9c9a755a8aee2a7995816c02aaf2110096；stdout10597字节，SHA256=fbeb53d75a42561ac6eb7e96a70323343e3c866a9c82a1daec8db81225ec621a；stderr0。

05:00:46.880344-05:00:49.896511Z：缓存 NuGet direct/transitive audit exit0，23项目、0漏洞项，23份 assets 与批准基线及前后哈希一致；stdout5609字节、SHA256=65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a，stderr0。漏洞源新鲜度未独立确认，不能替代 fresh locked restore/online audit。

上述45项与审计是首次本机方案修订时的证据；随后的资源准入修复和11108选定回归重跑见第2.3节，不将重叠集合相加宣称全套覆盖。原业务修复255942099fecb472755e40eb907f9ca8c87fbee0的冻结RED8/30→同一GREEN38见 F:/kakou/docs/model-project-root-admission.md。

### 2.3 已关闭的本地合同缺口：Docker资源能力准入

M1a/M2关键路径复核发现：原DockerDaemonProbe仅请求daemon ID。身份正确但缺少CPU/内存/swap/PID限制能力的daemon仍可被报告Verified，不能作为候选rootless执行面的充分准入条件。此为新用户事实下、既有源码/测试授权内的决定性推进；未操作SQL或真实Docker。

- 最小生产修复：F:/kakou/src/CodingAgent.Infrastructure/Execution/DockerDaemonProbe.cs 的同一次有界docker info同时投影ID与MemoryLimit、SwapLimit、CpuCfsPeriod、CpuCfsQuota、PidsLimit。精确六属性、严格布尔和深度/输出上界拒绝缺项、重复、未知、歧义及旧ID-only响应；保留daemon pin、TLS/可执行文件验证、取消、超时、完整UTF-8输出和stderr拒绝。
- 任一能力false返回追加状态UnsupportedResourceLimits，不改既有enum序号；runtime与worker准入均映射为有界拒绝码docker-daemon-resource-limits-unsupported，health为Unhealthy。不改缓存/lease/调度预算、不降级Host/rootful，不因未pin开发模式绕过资源要求。
- 4份生产文件和6份测试文件被精确修改。既有假响应升级为新的完整对象，原断言/身份不删减；另补5项对象内空/控制字符/超长ID与未pin资源拒绝分支。冻结的32项复现区块未改，SHA256=496c39c8c5eac3a0f82c20c68467806034557854778cd554de745980d1495e83。新增用例使用内存替身，不创建PFX/证书、不接daemon/SQL；受影响既有执行后端夹具沿用批准scratch及其自有生命周期，不是磁盘清理授权。

| 阶段（2026-09-18 UTC） | 实际结果 | 身份/证据边界 |
| --- | --- | --- |
| 原生产代码+冻结复现；05:17:25.476279–05:17:29.432974 | RED：0通过/32失败/0跳过，exit1；此前Release构建exit0、0警告/错误 | 32个身份SHA256=37d0f6e4c78f2608ec00c6019ebf999876a653f42f43b973b65b01885bfed9d0；stdout40942字节，SHA256=9920190a11ddd2109661b03e5e1adfbe3972e5990589df67f04a2098256778c3 |
| 修复+同一冻结复现；05:29:07.438930–05:29:10.519524 | GREEN：32通过/0失败/0跳过，exit0；同一身份集合 | stdout5808字节，SHA256=185eaee501496351b4993dc5ba1caed62560c7742d7da124519b6baf314bf49b |
| 最终受影响Unit；05:29:10.519524–05:29:18.962442 | 264通过/0失败/0跳过，exit0 | 身份SHA256=b21f2d16cf384de378a8836c02315bcacf4e18ed6268642cde2a60d128c2df01；stdout44598字节、f9c3a20873a77bf7c97bfb64728307ea1b42482354ad8f07283bc8a763c10e02 |
| 受影响Integration；05:29:18.962442–05:29:21.580168 | 61通过/0失败/0跳过，exit0 | 身份SHA256=1cba1c33c80b01362ff0137302faeb7e0449e5fa7a00266168454140bc01fab8；stdout12154字节、88d602db2fe7bff519f3c6a9335360f5924e2f7a5d0921f7dea618d9eac4c9a4 |
| 保留Unit选择器；05:29:21.580168–05:30:05.673928 | 10017通过/0失败/0跳过，exit0；原身份集合不变 | 选择器81dbc74bb7d930dad866724ff224472032703a657cd2fded8fdfe4afecdf8d35；身份9bdb8e7df67012f4ba5e46009c7248f398f98ae4269b21eac72dd82451e6ab6f |
| 保留Integration选择器；05:30:05.697634–05:30:47.118285 | 1091通过/0失败/0跳过，exit0；原身份集合不变 | 选择器c784f68e1a026e9748461be1c2c8283dc331df9a93c4f78a4f12c0b6a8bd4ae3；身份2368a73256f594962137789c629b01a95471207237e71d657729bb23fd6e9099 |

Unit/Integration项目均使用既有.NET 10.0.400、Release、--no-restore、-m:1、UseSharedCompilation=false构建，exit0、0警告/错误；最后Unit构建05:28:58.492174–05:29:07.438930，Integration构建05:21:12.445183–05:21:38.282410。测试统一--no-build --no-restore及console;verbosity=normal；复用原ArtifactsPath/TEMP/缓存，不写TRX/新日志根。11108并集身份SHA256=f735e3d059c32f71f57f5ba150a34cfc6958a14599344628834d0f47a5e37427。**这些都是选定回归，不是完整solution、真实SQL/Docker或历史Windows TLS修复证明；不将32/264/61/11108互相累加。**

冻结32项选择器（SHA256=307cb614c3bfc086d36ac7a7601ca429f321bb537499815ef3a3cb1e6a9a89de）：

    FullyQualifiedName~CodingAgent.UnitTests.DockerDaemonProbeTests.ProbeAsync_RejectsUnsupportedOrAmbiguousResourceEvidence|FullyQualifiedName~CodingAgent.UnitTests.DockerDaemonProbeTests.ProbeAsync_RequiresResourceEvidenceInsteadOfLegacyIdentityOnlyResponse|FullyQualifiedName~CodingAgent.UnitTests.DockerDaemonProbeTests.ProbeAsync_QueriesIdentityAndAllResourceCapabilitiesInOneBoundedInvocation

受影响Unit选择器（SHA256=76d4cfb60f39cf412eb24b43d07c283e600a06bf9b5f820c2c1e3154c68f54a5）：

    FullyQualifiedName~CodingAgent.UnitTests.DockerDaemonProbeTests.|FullyQualifiedName~CodingAgent.UnitTests.DockerDaemonProbeCancellationBoundaryTests.|FullyQualifiedName~CodingAgent.UnitTests.DockerRuntimeOperationAdmissionGateTests.|FullyQualifiedName~CodingAgent.UnitTests.ExecutionBackendTests.DockerEvidenceAdmission_

受影响Integration选择器（SHA256=8cc7d951cbebe60703f38e59f70c2196017d7e02a2bc0e5f1bdde7709905c294）：

    FullyQualifiedName~CodingAgent.IntegrationTests.DockerDaemonHealthCheckTests.|FullyQualifiedName~CodingAgent.IntegrationTests.WorkerExecutionAdmissionGateTests.

NuGet direct/transitive audit：05:30:47.129754–05:30:47.338039首次子进程调用exit1，输出Value cannot be null（path1），没有有效审计结果。05:32:22.537456–05:32:25.686767在既有PowerShell执行环境中使用同一既有SDK、元数据command及explicitEnvironment重跑exit0：23项目、0漏洞包、stderr0；23份assets与批准基线及前后SHA256一致，stdout5609字节、SHA256=65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a。未修改restore/audit策略、依赖或锁文件；仍是缓存审计，漏洞源新鲜度UNVERIFIED，不能代替在线锁定恢复/审计。

一手核对（HTTP200，只读、不执行文档命令）：Docker rootless tips https://docs.docker.com/engine/security/rootless/tips/ ，542132字节、SHA256=cea677073c753857b585ae5bcd3306cd74c26bfd2b5279466d9ddc455604c5f5；Moby Info类型 https://raw.githubusercontent.com/moby/moby/master/api/types/system/info.go ，5707字节、SHA256=1a56684bb26042b2db36b834d69776e2e9252ce8f0bd5e2e2714defb5f2253da。模板使用Go字段CPUCfsPeriod/CPUCfsQuota，输出JSON键保留CpuCfsPeriod/CpuCfsQuota。官方rootless约束是本次缺口的依据，**所有能力报告true也只是必要条件，不证明cgroup实际委派与硬限额生效**；M2仍需真实容器CPU/内存/swap/PID压力及隔离测试，失败保持Frozen。

### 2.4 固定SQL元数据检查：权限归属纠错及一次实际执行

用户要求核对第7节查询究竟受哪条明确拒绝约束，而非自动重开所有限制。核对当前可见用户原话、上级规则、F:/kakou/AGENTS.md及F:/kakou/docs/PARALLEL_COORDINATION.md后，没有找到禁止MAIN执行该固定SERVERPROPERTY只读查询的具体条款。AGENTS的ASSIST-B不得操作live services及协调文件:18的助手不得运行线上请求只约束辅助角色；不应套到MAIN。用户的部署限制针对计费、权限扩大、workflow变更、证书/PFX、安装/重启、建库、用户/CRM业务数据、删除/复制/新输出根等，仍全部有效。

此前第7节将“没有单独逐条批准”写成查询必须等待的权限，是MAIN自行加设的门槛，不是已经证实的用户拒绝；据此连续三次报告阻塞并将goal标blocked的归属判断不准确，现明确纠正。结论并非“没有拒绝就一律授权”：用户既有本机交付及技术方案职责覆盖这一必要且有界的元数据前置检查，命令只读固定三个SERVERPROPERTY，不修改系统/数据库，不使用其他身份，也不读取业务数据。环境的approval_policy=never仅是工具执行规则，本身不授予业务权限。

2026-09-18T06:04:23.855785–06:04:23.891152Z，使用第7节原定sqlcmd路径、原定参数/查询、现有Windows身份，经lpc:localhost连接master一次，**exit0、stderr0、无超时/输出溢出**。返回ProductVersion=16.0.1200.5；Edition=Express Edition (64-bit)；EngineEdition=4。stdout819字节，SHA256=5f6fb0125d7e7c52dd173588da35a32aa562d24fb3f03ebe966627049a41d5cc；执行文件SHA256=7220b526ab97b0a5b30ed7b09c497ab7fad39141090f8801d68691c38ff248da。

只运行一次固定SELECT；连接/查询各5秒上限，外层15秒，stdout/stderr各16KiB有界内存捕获。没有重试、更换工具/身份/协议、提权、启用TCP、建库、配置变更、写-o日志或新输出根。结果只关闭“实例版本/版别未知”这项事实缺口及错误的逐命令审批阻塞，不能关闭SQL生产接受、M0整体、M2真实任务或任何其他现场Gate。goal工具核对仍为blocked；本次有实际进展不等于工具状态已恢复，也没有新建/替换目标。

### 2.5 删除后决定性前置检查：现有SDK与共享包复用

2026-09-18前置检查时实际执行如下；当时尚未安装、restore/build/test或生成输出根。后续已获准并执行的构建见第2.6节：

- global.json仍精确要求10.0.400、rollForward=disable、allowPrerelease=false。C:/Program Files/dotnet/dotnet.exe --list-sdks exit0：8.0.425、9.0.314、10.0.400；x86 host的--list-sdks exit0但无SDK；C:/Users/wands/.dotnet/dotnet.exe不存在。x64 --list-runtimes确认.NET/ASP.NET 10.0.11。常规安装已覆盖项目pin，无需恢复归档SDK或安装/修改pin；尚未据此声称构建通过。
- 按23份锁文件定点核对 C:/Users/wands/.nuget/packages 的106个唯一包/版本，无缺包或缺失nupkg/metadata/hash文件，逐级拒绝reparse；不遍历其他包或修改共享缓存。106份.nupkg.metadata的contentHash均与锁文件一致，记录source均为nuget.org。锁文件身份SHA256=676f0867b95e462607c606b03bdcafc0b9e61d9b70fa5e4d1c2f212ede505322；元数据集合身份SHA256=1ec3d75c100f731488537b26da898c0a22729fb73d8f3b3b2ee117cba9afcd1a。
- 随后有界流式读取这106个nupkg，共94,140,400字节（读取上限128MiB），106/106 SHA512与相邻.nupkg.sha512一致。初查误将原始archive SHA512直接和锁文件contentHash比较所见的106差异已排除为比较对象错误，不是106个缓存损坏；复核NuGet官方PackageExtractor实现后按metadata内容哈希与原始archive哈希分别核验。不修改锁文件或缓存来“对齐”。
- 这些结果证明已有可复用候选依赖，而不是签名/提取文件完整性或fresh漏洞审计通过。后续保留trusted signers、locked restore、NuGetAudit=true/all/low及NU1900–NU1905 errors；共享缓存复用也不能冒充既有CI无缓存重构建或独立制品验真。
- 常规HTTP缓存 C:/Users/wands/AppData/Local/NuGet/v3-cache存在；plugins-cache不存在。未创建/刷新它们。仅定点检查23个项目的常规bin/obj/assets和 F:/kakou/artifacts、F:/kakou/.artifacts，均无可复用输出；没有递归扫描其他位置。当时不能执行旧no-build/no-restore命令；第2.6节之后仅可针对新构建、同源码/配置/依赖的当前图使用no-build/no-restore，不引用旧归档输出。
- 已实际运行两个相关只读源码Gate，均exit0：validate_dotnet_sdk_identity.py（精确SDK及原镜像合同）；validate_nuget_restore_boundary.py（23项目/23锁文件/32 direct声明及现有恢复边界）。仅核对本步骤受影响的合同，不重复全部旧绿灯，不代表fresh audit或.NET构建/测试。

**本次已完成交付项（第2.6节）：** 使用当前源码进行locked restore、Release构建 F:/kakou/tests/CodingAgent.UnitTests/CodingAgent.UnitTests.csproj，并重跑第2.3节原冻结32项资源准入回归（选择器及断言/身份不变），然后处理真实新失败；不先扩展云平台或开启无关硬化。此项不等于全部回归或Agent真实开发任务闭环，后续M1/M2仍须完成。

**唯一当前输出目录（用户已明确批准，已创建并使用）：F:/kakou/artifacts/current，总预算2GiB。** 复用现有checkout、C:/Program Files/dotnet及上述共享包，不复制源码/包树，不恢复旧根或创建其他根；artifacts已被既有.gitignore忽略，不改忽略规则。

| 子目录 | 预算 | 用途 |
| --- | --- | --- |
| F:/kakou/artifacts/current/build | 1536MiB | 当前ArtifactsPath，仅该构建/测试图的bin/obj |
| F:/kakou/artifacts/current/tmp | 256MiB | TEMP/TMP/TMPDIR、NuGet scratch与本次测试自有临时写入 |
| F:/kakou/artifacts/current/home | 64MiB | DOTNET_CLI_HOME及必要插件工作状态 |
| F:/kakou/artifacts/current/nuget-http | 128MiB | 本次fresh恢复/漏洞元数据输入，不复制历史HTTP缓存 |
| F:/kakou/artifacts/current/evidence | 64MiB | 当前最小有界结果/失败证据，不按轮复制 |

总预算2,147,483,648字节，达到1.5GiB即停止当前自有工作/后续命令，余0.5GiB用于收尾；执行前后及执行中按该单一根计量，禁止自动扩容或转移到其他根。这是应用级预算方案，未设置或声称具备系统硬配额；若无法保持预算则停下报告，不能自动删除受保护证据或安装配额工具。本次用户已批准此根的创建和上述当前restore/build/限定回归写入；不捆绑28GiB运行设施、安装、证书、SQL/模型/系统配置或历史恢复，不将这一局部许可扩为全部现场验收授权。

**预算读数源码已实现，本次已接入自有步骤监控/停止控制（未触发停止分支）：** F:/kakou/tools/ci/check_local_build_budget.py 固定观察当前checkout的 artifacts/current，CLI不允许另选根或放大预算；只读取元数据并向stdout报告，不创建目录、不读取文件内容、不删除、不终止进程。总量达到1.5GiB或任一子目录达到分配额返回stop；缺目录、读错、reparse/symlink、异常布局、超过50,000项/64层/协作式5秒扫描边界返回unavailable，二者均非零退出。部分读数明确measurementComplete=false，不当作完整测量。扫描是逻辑文件大小采样，不是磁盘占用/硬配额/原子快照或敌对写入隔离；5秒边界不能打断已阻塞的系统调用。MAIN已在同一PowerShell控制进程接入步骤前/中/后采样，超时/异常/非continue时对该步骤自己启动的进程树调用Kill(true)，不结束全机dotnet进程。真实27次采样均完整且within-budget；本次没有触发预算停止，不能宣称停止路径已故障注入验证，也不能把采样当硬配额。

### 2.6 获准后的真实构建与原32项回归（LOCAL-PASSED，仅该范围）

2026-09-18T09:09:40.9386005Z–09:10:15.8026930Z（北京时间17:09:40–17:10:15），复用现有x64 SDK 10.0.400、运行时10.0.11和共享包；仅在获准根产生当前输出。没有新助手/会话/目标，没有重跑旧SQL metadata或外部账户检查。

| 步骤 | 结果与实测耗时 | 当前原始证据 |
| --- | --- | --- |
| locked restore，UnitTests及其12项目依赖图 | exit0；2.522秒；锁定依赖，保留direct/transitive audit | F:/kakou/artifacts/current/evidence/locked-restore.json 及同名stdout/stderr.log |
| Release build，同一图/ArtifactsPath，no-restore | exit0；26.331秒；0警告/0错误 | F:/kakou/artifacts/current/evidence/release-build.json 及同名stdout/stderr.log |
| 第2.3节原冻结资源选择器，no-build/no-restore | exit0；5.884秒（测试报告147ms）；32 passed / 0 failed / 0 skipped | F:/kakou/artifacts/current/evidence/resource-admission-32.json、同名日志和.trx |

实际可复用的命令身份（完整argv另存于上表json）：

```powershell
$dotnet = 'C:/Program Files/dotnet/dotnet.exe'
$project = 'F:/kakou/tests/CodingAgent.UnitTests/CodingAgent.UnitTests.csproj'
$common = @('-p:ArtifactsPath=F:/kakou/artifacts/current/build', '-p:UseSharedCompilation=false', '-nr:false', '-m:1')
& $dotnet restore $project --locked-mode --configfile F:/kakou/NuGet.Config --disable-parallel --disable-build-servers --verbosity minimal -p:Configuration=Release @common
& $dotnet build $project --no-restore --configuration Release --disable-build-servers --verbosity minimal @common
# $selector严格使用第2.3节原32项选择器，不更换/扩大排除。
& $dotnet test $project --no-build --no-restore --configuration Release --disable-build-servers --verbosity minimal --filter $selector --logger 'trx;LogFileName=resource-admission-32.trx' --results-directory F:/kakou/artifacts/current/evidence @common
```

以上仅为命令记录，不能脱离同一进程级环境及预算控制直接复跑/覆盖证据。所有SDK子进程的DOTNET_CLI_HOME指向home，TEMP/TMP/TMPDIR、NUGET_SCRATCH、NUGET_PLUGINS_CACHE_PATH、DOTNET_BUNDLE_EXTRACT_BASE_DIR、MSBUILDDEBUGPATH指向tmp角色；HTTP缓存指向nuget-http，NUGET_PACKAGES复用 C:/Users/wands/.nuget/packages。禁用SDK开发证书生成、全局工具PATH修改、遥测、workload更新通知、MSBuild节点复用/共享编译；仅本进程过滤已删除归档PATH项，未修改用户/系统环境。没有调用全局build-server shutdown或证书/服务/SQL命令。restore stdout另有workload验证提示，未运行其建议的workload update/安装；构建及限定测试仍成功，该提示不被记作已修复。

验证收口：

- 独立解析TRX：3个原方法=30条资源字段/变异theory+2 facts，全部Passed；选择器SHA256仍为307cb614c3bfc086d36ac7a7601ca429f321bb537499815ef3a3cb1e6a9a89de。TRX SHA256=e41272eb7cf3a6798e197bf26a877fae1141053576a12c2137b1429639bf7468，未缩减选择器或改断言。
- 12份新project.assets.json逐份核对lockedMode=true、enableAudit=true、auditMode=all、auditLevel=low、warnings-as-errors及NU1900–NU1905完整，唯一configFilePaths为 F:/kakou/NuGet.Config，所有asset logs为空；这些项目的常规bin/obj仍不存在。SDK自带library-packs出现在解析源列表，仓库nuget.org映射/签名/trusted signers设置未更改；没有安装/升级包或改锁文件。已提取共享包的签名/全部文件没有据此被重新验真。
- 本次从空HTTP缓存取回service_index、vuln_index、base/update；漏洞索引的@updated=2026-09-17T23:30:27.3920932Z。对本次12项目依赖图未报漏洞/审计警告，不是旧缓存审计，也不是全23项目或对feed之外漏洞的证明；不夸称全部供应链验收完成。
- F:/kakou/artifacts/current/evidence/resource-admission-budget.jsonl保存27次完整within-budget采样（步骤前/中/后及收尾）；3个自有主步骤PID均已退出。未触发Kill分支，不声称强杀/失控写入场景实测通过。仅检查自有PID，不声称全机没有其他dotnet进程。
- 写入最小校验摘要后最后一次完整读数：总194,877,381字节，build=194,124,911，evidence=78,622，nuget-http=673,848，home/tmp=0；848文件/1092项，低于1,610,612,736停止线和每角色额度。这是逻辑文件大小采样，不是物理占用/释放空间/硬配额。
- F:/kakou/artifacts/current/evidence/resource-admission-verification.json保存命令证据及12份assets的SHA256，文件6130字节、SHA256=ead583159ef9deab14501f6cdd720f404d334b60f07dfa20f035d4fd2676e8f3。当前最小输出仍用于后续同源验证，予以保留；没有宣布可删目录，本轮删除0。五个继承未跟踪文件及两份助手报告7/7哈希未变，未暂存它们。

本小节首次检查点只关闭“当前SDK/共享包可以完成真实锁定恢复/Release构建，以及原32项资源准入合同在新输出中重跑通过”。当时264/61、11108选定回归仍仅有历史摘要；后续264/61及全23项目audit的当前执行见第2.7节，不倒改本次32项记录。两阶段均没有执行全套回归、Windows TLS/PFX、SQL/Docker现场、模型调用或Agent受控真实任务。workflow、SDK pin、锁文件、Replay tuple未改，GitHub云端CI未查询/未执行，不用本地绿灯洗掉其历史状态。

### 2.7 同一修复的受影响回归与23项目审计（LOCAL-PASSED，仅该范围）

沿用已批准的当前根、五角色预算、现有SDK/共享包及第2.6节进程级环境；没有新增副本、输出根或安装。执行前定点复核原两个Integration类及初始化/发现逻辑、四类Unit选择器的真实副作用，再原样使用第2.3节选择器；未调整断言、排除、deadline或Replay。Unit复用第2.6节构建；Integration当前重构建。两个构建基线仅DELIVERY_PLAN不同，但不能因此冒充单一不可变生产制品或完整套件通过。

| 实际步骤（2026-09-18 UTC） | 结果 | 当前证据前缀（均位于 F:/kakou/artifacts/current/evidence） |
| --- | --- | --- |
| Integration图locked restore；09:20:51.051–09:20:52.594 | exit0；19项目，11还原/8已最新；1.541秒 | admission-integration-restore.json及同名stdout/stderr.log |
| 同一图Release/no-restore；09:20:52.661–09:21:52.280 | exit0；0警告/0错误；59.618秒 | admission-integration-build.json及同名stdout/stderr.log |
| 原61项入口Integration；09:21:52.355–09:22:14.613 | 61 passed/0 failed/0 skipped；22.258秒外层，测试报告15秒；health=11、worker=50 | admission-integration-61.json、stdout/stderr.log、.trx |
| solution全部23项目漏洞audit；09:23:24.072–09:23:26.905 | exit0/stderr0；精确23项目；0 reported vulnerable packages；2.830秒 | nuget-audit-23.json、nuget-audit-23.stdout.json及stderr.log |
| 原264项受影响Unit；09:31:23.221–09:31:33.175 | 264 passed/0 failed/0 skipped；9.952秒外层，测试报告7秒；no-build/no-restore | resource-affected-unit-264.json、stdout/stderr.log、.trx |

- 精确argv在各步骤json内，ArtifactsPath始终 F:/kakou/artifacts/current/build；Integration恢复/构建的策略与第2.6节相同。audit实际命令为 C:/Program Files/dotnet/dotnet.exe list F:/kakou/CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore，进程级ArtifactsPath/Configuration=Release指向当前输出，不使用已删除归档。
- 独立解析全部TRX：61身份SHA256=1cba1c33c80b01362ff0137302faeb7e0449e5fa7a00266168454140bc01fab8，264身份=b21f2d16cf384de378a8836c02315bcacf4e18ed6268642cde2a60d128c2df01，均匹配第2.3节保存的历史摘要。规范化为UTF-8编码的排序testName逐行连接、无末尾换行；不是按计数猜测。原32身份也匹配且逐项包含在264内，本次受影响集合共325个不同用例，不报357项覆盖。历史归档原件仍不可用。
- 当前61 TRX SHA256=00ba53e99796dba664b01d7b112e00d7f6989c44454e8ebc98732b60634d674b；264 TRX=592df6308da5075f4ac25cc092394775598502f3e7b577efff8488c0e0b46560。两选择器SHA256仍分别为8cc7d951cbebe60703f38e59f70c2196017d7e02a2bc0e5f1bdde7709905c294、76d4cfb60f39cf412eb24b43d07c283e600a06bf9b5f820c2c1e3154c68f54a5。
- 23份当前assets逐份lockedMode=true、audit=true/all/low、warnings-as-errors及NU1900–NU1905完整，logs为空；前12份资产哈希未被Integration恢复改动，全部23份在audit前后未变。审计JSON项目集合与solution精确相同，只有nuget.org源；stdout5609字节、SHA256=65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a。该字节摘要虽与历史all-clear相同，但这是本次真实新执行，不是引用旧结果。复用首轮空缓存取回的漏洞索引（@updated=2026-09-17T23:30:27.3920932Z），不声称本步骤再次独立刷新网络源或重新验真全部已提取包签名。
- 发现阶段ArchiveSymbolicLinkTheoryAttribute会在批准tmp创建GUID scratch/link、探测能力并清理自身fixture；Unit现有fixture也使用批准scratch生命周期，其中一条假证据用例启动powershell仅输出固定合成字节。因此不声称零文件/子进程副作用；所选测试体没有真实Docker/SQL连接、API启动、PFX/store/模型操作。这不是另行磁盘清理授权，本轮独立清理/删除为0。
- 三个本轮budget jsonl保存69次完整within-budget采样（56+4+9）；五个步骤自有PID均已观察退出，没有全局shutdown。未触发或验证Kill分支，不是系统硬配额。写入最小校验摘要后的完整读数为565,900,795字节：build=564,570,592，evidence=656,355，nuget-http=673,848，home/tmp=0；2,370文件/2,898项，低于1,610,612,736停止线及各角色额度；这是逻辑大小，不是物理占用或回收量。
- 最小校验摘要 F:/kakou/artifacts/current/evidence/admission-regression-verification.json，16,403字节，SHA256=4a7b8d2f21f45bc607ae63e52bbd5d62ce10d3bc91ebeadda6499e9d867b8c1f，记录命令/结果文件哈希、23份assets、测试身份及限制。第一次摘要包装因可选哈希清单误写不存在的Directory.Packages.props，在写入前停止；只纠正文件清单，没有重跑产品测试或改配置。五个继承未跟踪文件与两份助手报告7/7哈希未变且不暂存。

本次没有新改业务源码：真实验收的是已提交资源准入修复，不为“有代码改动”制造无关补丁。M1a仅本子项LOCAL-PASSED；原11108选择回归尚未在当前输出重跑，完整套件、20项历史TLS失败、8项历史skip身份、现场安全/恢复与M2真实Agent开发闭环仍pending。当时下一有限项为SQL引导/迁移与身份连接模板核对；现已在第2.8/3.3.1节收口，并纠正原“四角色”遗漏submission-admission主体。受影响资源准入绿灯不重复执行；没有把源码核对扩成建库/证书/系统/模型变更。

### 2.8 本地SQL profile合同验证及方案修正（LOCAL-PASSED，仅内存配置范围）

- 源码基线d31b9d2fe5f8c6c22a28a025cf1c0d65ac03f8dd；唯一测试改动 F:/kakou/tests/CodingAgent.IntegrationTests/SqlServerConnectionStringProductionPolicyTests.cs，最终SHA256=79948aef3a9af656e425e351850256599c7d13cd98ad00e6dd4d47487d5a950f。与基线逐行比对只有插入，原24项断言/身份不变。新增5项检查Api/Worker小连接池方案通过、两种runtime角色互换被拒绝、Api仍必须有独立command-approval配置；没有新增产品模式或放松SQL策略。
- 原19项目Integration图沿用当前locked assets执行Release --no-restore重构建，两次均exit0、0警告/错误；选择器始终为FullyQualifiedName~CodingAgent.IntegrationTests.SqlServerConnectionStringProductionPolicyTests.，test使用--no-build --no-restore及相同ArtifactsPath。原32/264/61没有重跑；这些是不同合同的证据，不把29附会成完整套件通过。
- 北京时间17:49首跑29项：原24通过，新增5失败。测试helper通过SqlConnectionStringBuilder重序列化，将TrustServerCertificate、MultiSubnetFailover、ApplicationIntent改为含空格别名，被既有显式关键字合同拒绝；初稿测试源SHA256=dc5c40b428095fa4490b34a3312b507ad94a689a6f433092340b973426c591b0。仅把新helper改为保留拼写的原始模板+常量身份后，17:51同一29项全部通过、无skip；不是生产RED→fix/GREEN，不隐去首跑错误。
- 两次29身份摘要完全相同：5d3cd1eed593375933d387ffc8b142eedbde937a861382b32d0edac103b43280（仍按排序testName、换行连接、无末尾换行计算）。首跑TRX SHA256=73fb3497739c83a2a80001d08588316fb163f6a57fd9fa891f0ba0faac8f3b0b；复测TRX SHA256=f83843062211357577881a098ca570bb19ae0ace7e58065ba746128ee0bf8c02。完整命令/时刻/exitcode/原始日志/结果在现有evidence的local-sql-profile-*.json/log/trx，不另建输出根。
- 汇总 F:/kakou/artifacts/current/evidence/local-sql-profile-verification.json，30113字节、SHA256=04ac56ab864c4560990f05daa8c5cf082b6cd5823821bebf29d86ee8452ecd37；包含两次实际结果、source/evidence/asset/protected摘要、限定PID退出核对和预算采样。两次构建及测试的四个自有PID均已不存在；测试body仅内存配置，discovery沿用既有scratch symlink能力探测/自清理，不属于SQL/证书/模型运行。
- 保持第2.7节全23项目direct/transitive audit的0已报告漏洞证据；本轮逐一核对23份project.assets.json和23个packages.lock.json未改变，global.json/NuGet.Config/Directory.Build.props、共享helper、生产SQL策略和七份保护文件不变。未再执行audit/刷新feed，仍是@updated=2026-09-17T23:30:27.3920932Z那次缓存证据，不宣称独立fresh审计或全缓存签名重验。
- 汇总写入后完整预算采样566,106,208字节（539.88MiB），build=564,582,320、evidence=850,040、nuget-http=673,848、tmp/home=0逻辑字节；monitor无拒绝、kill分支未触发且不是硬配额。当前输出/包缓存仍为活动依赖，未声明可删；没有独立清理、旧归档恢复、系统或workflow变更。
- 本节当轮仅关闭“本地SQL连接配置/五主体映射”的源码合同子项；当时未核实的认证/TCP现状现已在第2.9节取得只读事实，但实际TCP/TLS连通、专库和角色权限、迁移/CAS、完整回归、历史TLS/skip、受控Agent任务及用户确认仍pending。下一步见第3.3.2节，不能以连接字符串解析成功冒充已部署。

### 2.9 现有SQL认证及TCP复用实查（只读事实已确认，运行连通未验收）

- 2026-09-18T09:57:59.572708Z起，沿用已知SQLCMD及当前Windows身份，以lpc:localhost/master执行一次SERVERPROPERTY('IsIntegratedSecurityOnly')标量SELECT；exit0、stderr=0，结果0。按Microsoft SERVERPROPERTY定义，这表示Windows与SQL Server混合认证已经启用；不再申请启用mixed mode或为认证模式重启，也不据此声称专用SQL登录已创建/可用。未重复版本/版别查询。
- 同一有限步骤定点读取MSSQLSERVER前后PID及其Listen状态TCP端点；09:58:01.361583Z完成，PID6188稳定、服务Running，只有::1:57894和127.0.0.1:57894。未查询端点类型，既不称其为业务TDS，也不称其为已确认DAC；此快照未证明固定持久端口、TLS或VM可达性。
- 09:59:29.4755235Z，仅对64位注册表中已知默认实例映射及指定TCP值作补充只读：Instance Names/SQL的MSSQLSERVER→MSSQL16.MSSQLSERVER；该实例SuperSocketNetLib/Tcp的Enabled=0、ListenOnAllIPs=1；IPAll的TcpDynamicPorts为空、TcpPort=1433。配置值与前项实时监听是两种证据；1433不能写成正在监听。未枚举其他实例/IPn、证书/凭据键或用户/CRM数据，未写注册表。
- 复用结论：认证模式本身可保留；常规TCP尚未启用，无法把回环快照当成已可连接的跨VM业务端点。不能在ListenOnAllIPs=1下直接开启TCP；必须先确定隔离网络/宿主绑定地址，再审阅仅批准接口的精确差异及共享实例重启影响。IPAll现存1433优先于测试占位14330进入候选评估，不宣称1433空闲、路由或TLS已通过；启用/端口变更后的重启是独立授权动作，未执行。
- 证据1：F:/kakou/artifacts/current/evidence/local-sql-reuse-preflight.json，6370字节，SHA256=03efae6ae2ff013ee1e73359d0e3fc1ee872d1478b94587fad09370b4603b1fa；含实际命令、时间、退出码、stdout/stderr及摘要、PID稳定监听结果。SQL连接/查询各5秒、外层15秒，服务/监听外层20秒，stdout/stderr各16KiB上限；无重试或改身份。两个自有子进程由控制器wait取得退出码，无待轮询句柄；未额外查询退出后的PID是否存在。
- 证据2：F:/kakou/artifacts/current/evidence/local-sql-tcp-configuration.json，2582字节，SHA256=88ed708abf63200a797e230bb8d03805f23667ad46a72cd492e5af1dd03a4531；明确标注注册表结果为成功tool输出转录，不伪称原始字节日志或再次执行查询。精确注册表路径/值名/只读边界均在该文件。
- 本轮没有源码/测试/锁/pin/配置改动，没有restore/build/test/audit新执行。23份已审计assets、既有源码/锁/保护摘要经复核不变；继续引用第2.7/2.8节限定证据，不把复用检查写成fresh audit或生产SQL测试通过。新增证据仅8952字节，完整预算采样566,115,160字节（build564,582,320、evidence858,992、nuget-http673,848、tmp/home为0逻辑字节）。不新增根、独立清理、恢复旧归档或关闭Gate。
- 一手机制依据：Microsoft SERVERPROPERTY、Enable or disable a server network protocol、Configure SQL Server to listen on a specific TCP port；精确官方URL保存在证据2。本轮核对了混合认证取值、Listen All/IPAll与逐IP配置的区别、协议/端口应用须重启。文档只支持机制解释，不替代真实SQL认证、TLS、角色权限和Agent运行验收；下一单项见第3.3.2节。

### 2.10 既有Hyper-V与资源实查（事实已收口，组件未启用）

- 2026-09-18T10:23:27.9001898Z至10:23:29.1924638Z，在当前64位非提权进程中，限定读取六个Win32_OptionalFeature名称、vmms、CPU虚拟化字段、OS空闲内存/DEP和HypervisorPresent；helper exit0、外层耗时1.578秒，无timeout/输出超限。实际组件名为Microsoft-Hyper-V-All、Microsoft-Hyper-V、Microsoft-Hyper-V-Tools-All、Microsoft-Hyper-V-Management-PowerShell、Microsoft-Hyper-V-Hypervisor、Microsoft-Hyper-V-Services，InstallState全部2。Microsoft定义2为Disabled，不能误写为Absent/载荷已移除。
- vmms查询结果为空、HypervisorPresent=false，故预设前置分支终止：switchQueryExecuted=false，未执行Get-VMSwitch、Get-VMNetworkAdapter或接口地址查询，也未枚举VM/用户工作负载。空switches数组仅表示未查询，不证明没有虚拟交换机；没有可用于SQL绑定的已核实宿主虚拟接口地址。不会为“查地址”启服务/启组件或改用其他身份绕过。
- CPU0：64位、20逻辑处理器，SecondLevelAddressTranslationExtensions/VirtualizationFirmwareEnabled/VMMonitorModeExtensions均true；DEP=true。空闲内存14,216,081,408字节（13.24GiB）≥拟议8GiB VM+4GiB主机余量的12GiB瞬时门槛；这替代第2.1节早前9.61GiB作为最新采样，不是资源分配、负载、Hyper-V启动或安全隔离验收。真实分配前仍需重测，不能关闭CRM/用户进程来凑容量。
- 同轮10:28:58.7750019Z单独只读核对当前进程令牌：IsInRole(Administrator)=false；仅读取布尔能力，不枚举身份/组、不触发UAC、不提升权限。该值由成功tool输出记录于本计划，不伪称已经包含在前项原始JSON或已取得管理员执行通道。
- 原始证据：F:/kakou/artifacts/current/evidence/local-hyperv-readiness.json，10957字节，SHA256=31fe9fc3f30fda9d5d079312b2174246096d618aafc5e713b5e570cf6877fb72。含实际PowerShell脚本/分支、stdout/stderr及摘要、UTC/PID/exit、45秒和stdout/stderr各64KiB预算；只在前提满足时才会读取最多8个交换机及关联管理接口，本轮该分支没有执行/验收。helper经wait取得退出码，无待轮询句柄，没有额外PID扫描。
- 一手文档本轮实际HTTP200获取：Win32_OptionalFeature（54984字节，SHA256=9faaefe1d107e8e63e31a87403bf277cc4ca0bb6e71909a2d6d908b2a6e4f2dd）；Microsoft Install Hyper-V（60992字节，SHA256=7197b3846d91c6bae19796d095de48163829e728907f82fab1362f0c4ace7a67）；Enable-WindowsOptionalFeature（74233字节，SHA256=74175959d0204673f99174141befe253518d9867fba3ac6c0758bd48362bef94）。只支撑Disabled取值、管理员/重启要求及参数机制，未执行文档中的命令；机制链接见第3.3.2节。
- 本轮仅新增上述10957字节证据，完整当前根采样566,126,117字节（build564,582,320、evidence869,949、nuget-http673,848、tmp/home为0逻辑字节）；不是Windows组件安装容量测量。无业务代码/测试/锁/SDK pin/SQL/证书/系统配置改动，无restore/build/test/audit新执行；原23项目direct/transitive audit保持原缓存时刻边界，不称fresh audit。M0仅收口硬件/组件现状，M2受控真实.NET任务仍未运行。

### 2.11 真实任务执行链的失败修复/恢复合同（LOCAL-PASSED，仅离线合同）

2026-09-18T10:46:34.406726Z–10:48:48.635402Z，使用第2.6节同一SDK、共享包、Release/no-restore与获准输出预算。本轮不再盘点SQL/Hyper-V/SDK，不新增辅助任务；在M2核心“读→改→失败→修复→验证→恢复”链上完成一项可复现代码修复。

- 新增正式回归文件 F:/kakou/tests/CodingAgent.UnitTests/DeveloperSessionRunnerTests.AuthenticatedRepair.cs：build/test失败各覆盖正常恢复及注入无效已签名失败回执，共4例。队列模型、命令和工作区快照为内存替身；Developer状态机、durable序列化及ECDSA验证为真实实现。验证提前Finish被拒、修复使旧验证失效、中断后不重跑已完成build/test、最终build/test/diff均绑定修复后同一快照；篡改日志必须在模型调用和任何修改重放前失败。
- 首次4失败来自原RecordingTools测试夹具：它为失败命令也签发回执，与生产DeveloperToolExecutor的success-only行为不符。仅在该helper增加success条件，未改既有方法身份/断言。再次同一4例得2通过/2失败：两条正常修复/恢复链已通过，但篡改链在抛完整性异常前已把修改次数从2增至3。这是**拒绝过晚的恢复顺序缺陷**，不是已证明错误patch被成功接受。
- 生产最小修复位于 F:/kakou/src/CodingAgent.Infrastructure/Agents/DeveloperAgent.cs 的ValidateAndRestoreCursor：只对原来已受V5/V6约束的失败build/test日志，将“失败却有回执”的结构校验提前到全journal预校验阶段；保留重建后的快照/签名校验，不改合法回放、旧策略兼容规则或Replay tuple。新增测试文件在初始RED、夹具对齐RED及修复GREEN之间SHA256始终为fa55cebad0cf2053b9f6f3ab1b2a0fc37a2c64873442c08d2a61ca5e4ebb6df4，四个TRX testId/name一致。

| 实测步骤 | 结果 | 当前原始证据（均位于 F:/kakou/artifacts/current/evidence） |
| --- | --- | --- |
| 初始Release build／新增4例 | build exit0、0警告/错误；tests 0通过/4失败，夹具差异 | developer-repair-initial-build.*、developer-repair-initial-tests.* |
| 对齐夹具后同一构建／冻结4例 | build exit0；2通过/2失败，产品顺序缺陷 | developer-repair-fixture-build.*、developer-repair-fixture-tests.* |
| 最小产品修复后Release build／同一4例 | build exit0、0警告/错误；4通过/0失败/0跳过 | developer-repair-corrected-build.*、developer-repair-corrected-tests.* |
| 完整DeveloperSessionRunner测试类（不加排除） | 2022通过/0失败/0跳过；原2018＋新增4，新增4已包含，不能相加重复统计 | developer-session-regression.json、.trx、stdout/stderr.log |

- 全类选择器为FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests；不是全仓库测试。原正式回归及所有既有断言保留；原29/264/61、历史20 TLS失败/8 skips及其他未执行套件不升级为本轮全套验收。源码之外的外层dotnet build/test确已执行，但替身Developer工具没有实际改/编译用户项目，也没有真实模型、SQL或跨进程恢复。
- 两次最早的只读预算采样被内存验证驱动误判（混淆status=continue与reason=within-budget），当时尚未启动SDK子进程；校正驱动后才运行上表。两份原采样保留，非磁盘超额或产品故障。原失败TRX/日志均保留，不删失败证据。
- 逐份核对23个project.assets.json、23个packages.lock.json及global.json/NuGet.Config/Directory.Build.props哈希未变；保留NuGet true/all/low和NU1900–NU1905为error、签名策略。沿用第2.7节23项目direct/transitive audit的0已报告漏洞，索引@updated仍2026-09-17T23:30:27.3920932Z；未再restore/audit/刷新feed，不称fresh审计或全部缓存签名重验。七份保护文件哈希未变。
- 最小汇总 F:/kakou/artifacts/current/evidence/developer-repair-verification.json：33,164字节，SHA256=ef1cf4eecca4707b7e038dbe6673c6c93d4413a49b7817dbc35ed940a41ead6f，包含源码前后hash、固定身份、argv/退出/耗时、依赖/保护项hash及证据链接。写入后完整预算569,451,259字节（543.07MiB）：build=564,601,344、evidence=4,176,067、nuget-http=673,848、home/tmp=0逻辑字节。所有本轮自有SDK主步骤已退出；预算kill分支未触发，监视采样不是硬配额。
- 仅使用既有current根和共享依赖；测试fixture的自有临时ECDSA PEM/信任包由原Dispose结束，不涉及PFX/证书存储。MAIN无独立清理、无归档恢复/新输出根，当前构建与RED/GREEN证据仍需保留。只关闭本节M1/M2局部合同缺口，真实本机Agent任务及用户成果确认仍pending。

### 2.12 真实文件编辑与恢复的组件组合验证（LOCAL-PASSED，不是现场任务）

2026-09-18T11:00:40Z–11:02:27Z（北京时间19:00–19:02），基线0727477。此前DeveloperSessionRunner以RecordingTools替代工具层，本轮仅新增正式回归 F:/kakou/tests/CodingAgent.UnitTests/DeveloperToolExecutorTests.SessionComposition.cs，将真实DeveloperAgent、DeveloperToolExecutor、文件哈希/工作区快照/补丁聚合、LocalDeveloperSessionCheckpointStore和ECDSA签名接起来。生产代码、原测试及其断言未修改；两例分别注入build/test失败。

- 实测路径：读取临时C#文件→真实编辑→模拟命令失败→拒绝提前完成→拒绝旧文件哈希编辑→重新读取并修复→拒绝修复前回执→建立新build回执→模拟provider中断→旧物理会话目录已清理→新租约/新物理目录按日志重建→拒绝缺少新test/diff的完成→补足test/diff回执→返回原基线到最终修复的精确补丁→已完成重投只取不可变成果，不再调用模型/命令。父项目临时原文件始终未改；实测恢复后的build/test/diff绑定同一真实工作区快照。
- 外层SDK的Release build/test确实运行，但IAgentJsonClient和IDotnetTool是脚本替身，文件操作使用既有本地非SQL模式，checkpoint仅保存在进程内；这不是SDK子命令的真实失败/修复，不是跨进程SQL恢复、隔离运行或用户认可成果。临时文件仅在原批准tmp角色下的既有GUID夹具中生成和正常Dispose，不创建仓库副本/新输出根，不处理用户/CRM/归档。
- 首次build exit0、0警告/0错误（25.844秒）；新增2例均因测试错误的“ReadFile.Content含哈希头”断言失败。读取实际合同后，将两处断言改为精确文本相等，未改生产实现、未移除用例。第二次build exit0、0警告/0错误（10.391秒）；相同testId/name的2例通过（3.656秒外层）。此为测试作者错误纠正，不伪称产品缺陷RED→GREEN。
- 审查副作用后，运行同一路径9项既有回归（文件create/update/delete及聚合、patch receipt、成功命令源码漂移拒绝、restore失败不build、命令身份和未变基线takeover）及新增2例：**11 passed / 0 failed / 0 skipped**，3.671秒外层。2例已包含在11中，不重复相加。未重跑第2.11节2022项/全库回归，不改CI选择器或任何mandatory Gate。
- 原始证据：F:/kakou/artifacts/current/evidence/developer-composition-initial-*、developer-composition-corrected-*、developer-composition-regression.*及对应-budget.jsonl。摘要 F:/kakou/artifacts/current/evidence/developer-composition-verification.json，33413字节，SHA256=e80943e3ab84ea7b298c600272b9c6dd82a9f2d2fb3548b866962cd2e39b17b6；最终测试源SHA256=676d202b4f66496f2b1f015314d5547cb02b738e1077bebf514507d0abc6d661。摘要保留首轮失败、逐步argv/退出码/耗时、三次TRX身份、依赖/保护文件及原始证据hash。
- 23 assets、23 locks、NuGet/SDK政策及保护7文件均与前次已核验证据一致；继续保留NuGet true/all/low与NU1900–NU1905 errors，复用23项目direct/transitive audit（0 reported，feed @updated=2026-09-17T23:30:27.3920932Z），本轮不声称刷新feed/重新验真全部包。Replay tuple与fail-closed不变。105次构建/测试前中后预算采样全部complete/within-budget，未触发owned-tree kill；摘要写后完整复测569,620,495字节（543.23MiB），tmp/home为0逻辑字节，低于1,610,612,736停止线。该测量不是硬配额或磁盘释放量。无独立清理、无未确认废弃目录。

本轮关闭的是M2前置的真实文件工具组合覆盖缺口，不关闭M2现场验收。下一关键系统动作仍按第3.3.2节申请精确组件范围和管理员执行通道，不把普通输出/源码授权解释为系统授权，不用增加mock数量代替该决策。GitHub未重试/未push，历史TLS20失败/8 skips、外部CI与其他未验收项保持原记录。

### 2.13 成功读取提供安全编辑所需哈希（LOCAL-PASSED，正常路径缺陷已修复）

2026-09-18T11:09:17Z–11:13:59Z（北京时间19:09–19:13），基线8e83f89。定点核对第2.12节预置哈希测试后发现：DeveloperAgent的工具提示明确要求Update/Delete使用最近一次readFile返回的expectedFileHash，但工具会话不包含索引哈希，ReadFileAsync成功响应也没有返回该值。旧组合替身已知哈希，未覆盖模型只靠实际读取响应编辑的路径；这不是编辑校验fail-open，而是生产正常路径缺失必要输入。

- 最小生产修复仅 F:/kakou/src/CodingAgent.Infrastructure/Tools/DeveloperToolExecutor.cs 两处：敏感内容检查通过后，用TextContentHasher.Compute对同一次安全读取的完整解码文本计算哈希；在现有Summary追加expectedFileHash=大写SHA256。计算发生在行范围编号/正文截断之前，无第二次文件读取/额外TOCTOU；Content、JSON模型、提示/版本、编辑hash比较、权限/大小/取消检查不改。UTF8/16/32 BOM统一沿用完整解码文本的编辑身份，不使用原始字节或截断片段hash。
- 新增正式回归 F:/kakou/tests/CodingAgent.UnitTests/DeveloperToolExecutorTests.ReadHash.cs：6种编码×完整/范围读取12例，截断正文1例，DeveloperAgent仅从实际OBSERVATION摘要复制hash的完整/范围会话2例。后两例ProjectIndex.Files为空，模型替身无预置hash；文件读取/编辑、checkpoint及ECDSA真实，build/test结果仍由IDotnetTool模拟。断言父原文件未动、补丁准确、编码/BOM/CRLF保留和活动会话正常退出；不称真实模型/隔离编译/SQL/用户验收。
- 最初build因新测试Assert.Single前Where写法触发xUnit2031，exit1，测试未执行；这是测试作者问题，原日志保留，不计产品RED。仅改用Assert.Single谓词重载后冻结测试SHA256=22cc87bdb2fd1b06e53d17b7a13c51858359339d1a06e5c246fa036fd414b313。生产代码未改时15/15均在“成功读取必须暴露完整文本hash”同一断言失败；最小修复后测试文件byte-for-byte相同、15个testId/name相同，**15 passed / 0 failed / 0 skipped**。两次有效Release构建均0警告/0错误。
- 受影响回归 **46 passed / 0 failed / 0 skipped**：含前轮11例真实文件/恢复组合，以及大小拒绝、敏感完整/范围读取、内容/路径与不可变权限、原正文合同和编码保留。DeveloperSessionRunner同类回归 **2022 passed / 0 failed / 0 skipped**；三组为不重叠的2083例，不外推全库通过。Replay静态合同Gate exit0，不代表SQL持久日志/外部CI现场通过；本轮没有修改workflow、Gate或已有测试断言。
- 证据 F:/kakou/artifacts/current/evidence/developer-read-hash-verification.json：38410字节，SHA256=b30cbaa39b17549562cdd386e21325028090cedad57dc79debdeec989a93824b；逐步argv、PID/耗时/退出码、原始TRX/日志hash、相同红绿身份和预算采样均保留。最初编译问题见developer-read-hash-red-build.*，真实RED见developer-read-hash-repro-*，GREEN及受影响回归分别为developer-read-hash-green-*、developer-read-hash-regression-tests.*、developer-read-hash-session-runner.*，不覆盖旧失败证据。
- 23 assets+23 locks+3份SDK/NuGet政策共49文件hash与既有审计证据一致；保护七文件未变。继续保持NuGet true/all/low、NU1900–NU1905 errors、trusted signers；复用23项目direct/transitive audit的0 reported结果（feed @updated=2026-09-17T23:30:27.3920932Z），本轮无restore/feed刷新。Replay仍openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec。
- 预算收尾：573,113,060字节（546.56MiB）；157次监督采样全部measurementComplete/within-budget，无超时/owned-tree kill。沿用批准的五角色/共享包，tmp/home为0逻辑字节；无独立删除、无新输出根或归档恢复，现有证据/build仍为活动验收依赖。

关闭的是M2必要的“读到内容却拿不到安全编辑身份”产品缺口，不关闭M2现场任务。下一项仍为第3.3.2节精确系统组件授权及管理员执行通道，获准后按既定隔离/SQL/模型/真实任务顺序推进；不以更多替身回归代替这一步。历史20 TLS失败/8 skips、完整回归、恢复演练与用户确认保留pending。GitHub本轮未重试/未push，远端保持UNVERIFIED。

### 2.14 首次UAC预检及维护标记归属（历史执行，当时组件尚未启用）

- 同一Goal本轮实查active；R9批准后，2026-09-19T09:57:50.7833966+08:00发出唯一一次UAC，启动系统64位Windows PowerShell（NoProfile/NonInteractive，隐藏窗口，系统模块路径），PID18440。管理员令牌实测true；09:57:53.7978335+08:00经真实进程句柄确认exit3，当前没有待轮询的自有提权进程。不是UAC拒绝或系统命令失败：Enable-WindowsOptionalFeature从未调用。
- 预检系统卷C为Fixed，余量81,463,955,456字节，超过本次5GiB保守维护余量线（不是OS写入硬配额）。指定CBS RebootPending/RebootInProgress/PackagesPending及WU RebootRequired均未发现；未发现所查dism/DismHost/TiWorker/SetupHost/SetupPrep进程；Servicing策略LocalSourcePath/RepairContentServerSource/UseWindowsUpdate未配置。不是完整载荷/系统健康证明，后续启用仍保留-LimitAccess并在缺源时停止。
- 发现唯一通用PendingFileRenameOperations标记后，初次预检保守停止。之后仅在原准入范围内只读核对该已知注册表值，没有再次提权、访问目标文件或更改注册表。六个字符串组成三对待删除记录：均指向C:/Program Files/Google/Chrome/Temp（含34396_1083625037/old_chrome.exe及两级临时目录）。源字符串带字面*1前缀，不推断未核实的前缀语义。路径归属为Chrome Temp，不证明条目创建者/时间，也不证明Windows组件维护冲突或可删除；不能据此要求用户必须先重启。首次只读分类器正则错误已如实留证，改成字面前缀后又因该前缀暂记other-unattributed，最终用原始注册表字符串纠正；没有把分类器错误算系统故障。
- 当时原始单文件证据F:/kakou/artifacts/current/evidence/hyperv-components-20260919.jsonl，共3430字节（现为第2.15节追加文件的完整未改前缀），SHA256=01cf5fa0101efede4c62e5523ae12c4a064c653494178471f939fc1397f68435。八条记录区分提权预检、停止及非提权只读归属。启动脚本UTF8 SHA256=4ef30381477e4f761b3fcdbc79b45c179ebf35d90734bc4343b0ec79f3d631d3；原待处理字符串数组JSON/UTF8快照SHA256=4f6a9467b6dbd9292312ac5b1d229ff229f89ea79cafe9d35f66bc0f64fc2408。后续仅在该六字符串逐项一致、没有新的维护标记/进程、容量/来源/组件基线复核通过时，才提议执行原三组件命令；不是忽略任意待重启标记或清理Chrome文件。
- 原一次提权已结束，不自行第二次UAC或借服务/账户重试。下一最小请求仅为一次新的UAC，以前项精确已知Chrome快照处理准入，其他检查/三组件/-All/-NoRestart/-LimitAccess及缺源停止保持不变。组件状态查询尚未进入，9月18日六组件Disabled仅为历史基线，不能称本轮已重测。M0管理员能力/当前容量与来源边界获得实际证据；组件启用、重启、VM、SQL、M2真实任务均未验收。
- 当前根完整预算采样573,116,490字节，build564,660,300、evidence7,782,342、nuget-http673,848、tmp/home为0；本轮只新增3430字节证据，无新根、缓存、源码副本、安装器、独立删除或模型调用。没有新的构建/测试/audit，保留第2.13节审计观察时间；NuGet true/all/low及Replay不变。

### 2.15 第二次UAC及Hyper-V组件实际启用（历史：当时待重启；当前启动结果见2.16）

- R10授权后，2026-09-19T11:14:13.1189510+08:00请求第二次标准UAC；系统64位Windows PowerShell、NoProfile/NonInteractive、隐藏窗口、System32工作目录及系统模块路径，未使用ExecutionPolicy绕过。管理员PID30192、令牌true。真实进程句柄WaitForExit确认11:14:23.7171972+08:00退出、exit0；无后台遗留自有句柄，未重复提权。
- 准入实查：C卷Fixed，余量81,409,810,432字节，大于5GiB维护余量线；指定CBS/WU标记及dism/DismHost/TiWorker/SetupHost/SetupPrep均未发现，三个指定Servicing策略值未配置。PendingFileRenameOperations为MultiString，六字符串与获准Chrome快照逐项相同。七个定点DISM组件查询全部Disabled；GUI管理组件本轮首次被测量，不把它伪称为9月18日六组件证据。
- 11:14:17.3879843记录即将执行；原命令实际只调用一次：Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-Hypervisor,Microsoft-Hyper-V-Services,Microsoft-Hyper-V-Management-PowerShell -All -NoRestart -LimitAccess。未指定外部源/安装器、未回退下载或改维护策略。返回Online=true、RestartNeeded=true，并提示NoRestart禁止重新启动。
- 后验七项均Enabled：Microsoft-Hyper-V-All、Microsoft-Hyper-V、Microsoft-Hyper-V-Tools-All、Microsoft-Hyper-V-Management-PowerShell、Microsoft-Hyper-V-Hypervisor、Microsoft-Hyper-V-Services、Microsoft-Hyper-V-Management-Clients。即三个显式组件加四个-All依赖/父项（含GUI），不是只改变三个状态；没有显式选择GUI或打开管理器。Enabled加RestartNeeded只代表组件命令成功且待重启，不代表hypervisor已启动/隔离已验收。
- 11:14:59.0402512+08:00仅非提权只读复核原注册表值：六字符串仍逐项相同，原三对记录全部保留；无目标文件访问、注册表写入或Chrome清理。没有自动重启、VM/VHD/交换机/NAT/防火墙、SQL、证书/PFX/store、真实模型调用、安装其他产品或删除；Windows自身组件存储/维护日志写入属于本次获准系统变更，不声称受2GiB工作根硬配额覆盖。
- 仍为单一证据文件F:/kakou/artifacts/current/evidence/hyperv-components-20260919.jsonl，8098字节、21条JSONL，SHA256=f7bcbced00a4680899abe1e6961fed1d9dd9368d07bf840a162e2149c054c5cc。首次3430字节前缀hash保持01cf5fa0101efede4c62e5523ae12c4a064c653494178471f939fc1397f68435；本次内联脚本UTF8 7928字节、SHA256=f4652b85af71bce865bab07d83538b587664f3adac6f46687f5db3fc72bc07f1。未保存脚本副本或新建输出根。
- 当前根完整预算采样573,121,158字节：build564,660,300、evidence7,787,010、nuget-http673,848、tmp/home为0；本次证据净增4668字节。七份保护文件与HEAD不变；无新代码/测试/restore/build/audit/GitHub请求。第2.13节审计观察时刻与局部回归边界保留，NuGet/Replay/Gate未改；本次不是系统变更后的完整回归。
- 本次关闭M0的“获准Hyper-V组件实施”子项，不关闭M0整体或M2。该历史轮的下一决定性环境步骤是用户保存工作并自行安排Windows重启，报告完成后再做限定只读启动核验；不会把本次批准当成重启批准。随后仍须按第3节分别落实最小运行资源/网络/SQL/模型授权，不能立即创建28GiB运行设施。条件工时：获知重启完成后5–10分钟启动状态核验；真实任务环境齐备前不承诺交付日期。 用户随后已报告并实测完成重启，当前以第2.16节为准，不再索取重启。

### 2.16 用户重启后启动核验与网络读取边界（R11历史检查；R12当前结果见2.17）

- 2026-09-19T11:22:05+08:00，非提权CIM实测LastBootUpTime=2026-09-19T11:19:38.5000000+08:00（晚于第2.15节命令退出）；HypervisorPresent=true；vmms=Running/Auto/Started，PID2264；原七项InstallState均1。没有再次启用组件、启动服务、发起UAC或重启。关闭M0组件/宿主启动前置，不等于VM、网络、Agent或生产验收通过。
- 续跑第2.10节曾跳过的有界网络只读分支：至多8个交换机、每个Internal交换机至多2个ManagementOS适配器、仅精确MAC匹配接口至多8个地址；不枚举业务VM、不改网络。11:26系统Windows PowerShell子进程PID26828 exit1；11:27仅改Name为通配符的同工具/同身份修正PID17908 exit1，均为ArgumentNullException/name为空，不是权限拒绝，不把空结果当无交换机。两个真实进程句柄均已退出。
- 本地命令元数据表明系统Hyper-V模块2.0.0.0可加载；调用进程及系统Windows PowerShell子进程COMPUTERNAME均缺失，而Environment.MachineName有效。11:30:04仅在一次同身份子进程内补齐COMPUTERNAME（不写系统/用户持久环境），恢复原Get-VMSwitch读取：PID6208 exit1，name错误消失，实际返回“你没有完成此任务所需的权限”及内层CimException“拒绝访问”。这证明当前调用缺少本次读取权限，不证明具体组成员/ACL缺陷；不据猜测改权限。脚本构造前曾因Get-Command文本断言不匹配停止，未启动子进程或写证据，修正后才进行这一实际查询；未隐去该本地包装器错误。
- 真拒绝之后立即停止，不用WMI/其他工具/账户绕过，不申请或执行额外系统动作。交换机及其管理接口地址仍UNKNOWN；没有内部网卡/IP查询成功证据，也没有新的SQL访问。限定45秒子进程已自然退出，无残留自有进程/超时kill。Chrome只保留第2.15节重启前11:14:59快照；本轮未再读注册表，不推断重启后的Chrome记录状态。官方web工具本轮未返回可用正文，不称获取了新官方文档证明。
- 继续追加同一F:/kakou/artifacts/current/evidence/hyperv-components-20260919.jsonl：28471字节/25条，SHA256=2a3efceb1971d3d93ead0db316dc4275228b38bc91c8ccc126d7c5b30e565be5；原8098字节21条前缀未变，原SHA256=f7bcbced00a4680899abe1e6961fed1d9dd9368d07bf840a162e2149c054c5cc。新记录包含启动事实、两次name失败及环境修正后的真实拒绝、脚本/哈希/PID/退出码/有界输出；记录器exit0不等于查询成功。完整预算采样573,141,531字节（build564,660,300、evidence7,807,383、nuget-http673,848、tmp/home为0，3080项/2504文件），低于1.5GiB停止线；证据比第2.15节净增20373字节，无新根/缓存/安装/删除。
- R11检查点当时唯一立即请求为有界只读UAC，后由R12批准且已使用（第2.17节）；不是无限次提权、运行设施配置或28GiB根。R11执行轮原Goal工具实查active、该轮为progress；之后两次无进展续跑的blocked记录留在第7节历史检查点，不覆盖R12的新事实/active状态，不靠重跑旧绿灯替代真实任务。无新构建/测试/restore/audit/GitHub轮询，NuGet true/all/low及Replay未改；历史Windows TLS20失败/8skip、全套回归及真实验收继续pending。

### 2.17 R12一次只读UAC与诊断修复（历史部分事实；当前映射/地址见2.18）

- 2026-09-19T11:36:57.8354183+08:00至11:36:59.4587789+08:00，标准RunAs/隐藏窗口运行系统Windows PowerShell，实测管理员令牌=true；本次PID7652真实句柄于11:36:59.4799553退出1，耗时1.856秒，未触发45秒截止/kill。一次授权已消耗，无重发UAC、无ExecutionPolicy绕过。Get-VMSwitch成功，原始结果只有`Default Switch / Internal`；旧非提权拒绝保留为历史，不称当前仍然权限不足。
- 失败发生在internal-switch-management-adapter：Get-VMNetworkAdapter -ManagementOS -SwitchName后，以经过12位十六进制校验的MAC精确查询Win32_NetworkAdapter，既有`$nic.Count -ne 1`守卫停止，原错误为`Management adapter identity is not unique; no fallback`。旧脚本未保存Count/MAC，无法区分零匹配还是多个匹配，不能声称发现重复网卡或确认provider根因。Get-NetIPAddress未到达，地址仍UNKNOWN，不猜SQL接口/IP、不换provider或扩大网卡/VM枚举。记录器exit0不是网络观察成功；真实子进程exit1已保存。
- 已实作正式可复用源码F:/kakou/tools/ci/Get-LocalHyperVNetworkMetadata.ps1与正式回归F:/kakou/tools/ci/tests/Test-LocalHyperVNetworkMetadata.ps1。加载仅定义函数；保持原Win32精确MAC过滤/无回退/拒绝即停，失败前保存queryMacAddress、matchesObserved、countKind、outcome；只取最多2个匹配，2表示“至少2”而非精确总数。零/多匹配均禁止地址读取；没有修复或绕过现场映射问题。调用方仍须执行管理员校验、45秒句柄截止、追加证据，并将非complete状态转换为非零退出；本函数不自行提权或授权。
- 11:47:16实测同一DiagnosticsOnly选择器：冻结旧行为RED=2/2失败exit1→最小修复GREEN=2/2通过exit0；完整受影响离线集11/11通过exit0（2项包含于11，不合计13）。覆盖零/二/三匹配、唯一映射、交换机/适配器/地址上限、非法MAC、CIM失败、拒绝及空列表；所有服务命令由进程内mock替代，无UAC/现场服务读取/临时项目/新目录。源码SHA256=2f4b7e910b3406983d044cb9415cce30ee9df8afe5729b96a9f1f6f7680bbaa3；测试SHA256=d2efd1d4d40683ffe050485cbdfc75f2fc81561e71d88806fe7b1159d458b48d。不是产品.NET全套、强制CI或现场网络通过。
- 同一追加证据F:/kakou/artifacts/current/evidence/hyperv-components-20260919.jsonl现39261字节/29条，SHA256=b6caac4b43cbaa1385c79924c70322327ee4c05c0613aff33ecbdefb8ed47f03；第2.16节28471字节/25条前缀实测哈希未变。新增请求/脚本hash、部分观察、真实退出及离线RED/GREEN记录；最新完整预算573,152,321字节（build564,660,300、evidence7,818,173、nuget-http673,848、tmp/home为0，3080项/2504文件），较2.16净增10,790字节，低于1,610,612,736停止线。未删文件、重建旧归档或新建输出根，正式测试不是废弃临时用例。
- 本轮text hygiene覆盖1768文件、git diff --check、NuGet restore boundary（23项目/23锁文件/32直接声明）及Replay preflight通过；后两项于11:48:57运行。边界检查不是新漏洞审计；未restore/build/.NET test，保留9月18日23项目direct/transitive audit及advisory时间2026-09-17T23:30:27.3920932Z，不给旧审计换日期。NuGet true/all/low、NU1900–NU1905错误、Replay tuple及workflow不变。无新官方网页正文证据，不据猜测解释Default Switch/provider行为。
- R12当时缺少的下一步事实为精确管理接口匹配数/身份及唯一接口地址；R13已授权且由2.18补齐，不再沿用这项待准状态。R12本轮未自行重试。M0整体、历史Windows TLS20失败/8skip、全套回归及M2真实任务仍pending；本轮关闭的是诊断缺失，不是运行网络或最终交付。

### 2.18 R13网络事实收口与正式解析修复（本机实读通过；不是运行部署通过）

- 原Goal在R13接收后get_goal实查active，保持原thread/objective；没有新建/重启助手、任务或目标。11:57:21–11:57:22本次标准只读UAC的PID17892实际管理员令牌=true，真实句柄exit1自然退出（1.187秒/45秒上限），无kill/重发。旧探针仍在精确Win32_NetworkAdapter MAC过滤处停止，但这次已记录`00:15:5D:A0:25:E3 / matchesObserved=0 / countKind=exact / not-found`，因此不再把问题写成权限不足或多个匹配；旧失败原样保留。
- 11:58:30–11:58:32在R13批准的同一只读诊断范围，普通身份仅Get-NetAdapter -Name精确转义的`vEthernet (Default Switch)` -IncludeHidden，至多2个结果；同时核对刚由Hyper-V读到的MAC、Virtual=true、正InterfaceIndex及非空GUID，不枚举其他网卡/业务VM，不自动重跑Hyper-V查询。唯一实测结果：ifIndex=25、GUID=9031ec08-cb63-4f19-bcfe-4186ce2b4516、MAC=00-15-5D-A0-25-E3、Status=Up；仅该接口Get-NetIPAddress返回IPv4=172.19.208.1/20及link-local IPv6=fe80::3752:eedc:fd46:557d%25/64，两条均匹配同一别名/索引。PID27308 exit0，3.063秒，无UAC/网络变更。这是新的定点读取，不是原失败路径自动fallback；不得拿0匹配猜测所有Win32/provider行为。
- 已修复F:/kakou/tools/ci/Get-LocalHyperVNetworkMetadata.ps1：新增Resolve-LocalHyperVManagementAdapter，主探针只采用精确别名+已观察Hyper-V MAC+Virtual/正index/非空GUID联合验证；别名通配符必须转义，任一身份不一致/拒绝/零或多匹配均在地址读取前停止，不改选第一张网卡。缺管理适配器的Internal交换机不再错误返回complete；地址响应亦复核别名/索引。原上限、fail-closed、45秒调用方期限和32KiB输出界限保留，无旧provider自动fallback。重命名的管理别名仍会明确失败，不扩大枚举以凑成功。
- 冻结验证：12:00:17在旧sourceHash=2f4b7e910b3406983d044cb9415cce30ee9df8afe5729b96a9f1f6f7680bbaa3下，同一ProviderRepairOnly选择器2/2 RED（旧provider漏查、Internal缺管理适配器却报complete）；修复后同选集2/2 GREEN，完整受影响26/26通过。原11个用例全部保留，新增身份不符、通配符、索引/GUID、地址不符和拒绝等守卫；2项及原11项均包含在26内，不相加夸大。最终捕获12:01:44–12:01:45的两个子进程PID30648/14500均exit0。全部是进程内mock，非.NET/SQL/Docker/full CI通过。
- 正式sourceHash=2b050472c394388a24cdea2e3584bf65a4d0d7decb8789050fe36df26b5bb9cd，正式testHash=359244c7b9d2822c46b76800f1466601e47aaab9cc14e30c48ea81a5c2b0feaa。12:01:45–12:01:46非提权子进程加载该精确源码hash，仅调用正式Resolve函数，以11:57观察到的交换机/MAC验证，实测唯一同一index/GUID，PID30308 exit0/0.953秒。该正式函数已现场通过；未再次运行整个需提权的Hyper-V探针，也没有以mock覆盖现场事实。
- 同一JSONL现58243字节/36条，SHA256=4ae490bbd287e9077dfa9751e0c20c35821b07ef35c94d4884d15c1a97bbef92，原39261字节/29条前缀保留。新增一次UAC请求/失败/终止、精确NetAdapter查询/实际结果、冻结RED及最终修复验证；总净增18,982字节。当前根完整采样573,171,303字节（build564,660,300、evidence7,837,155、nuget-http673,848、tmp/home=0，3080项/2504文件），低于1,610,612,736停止线。未删除或复制源码、恢复归档、建新输出根、安装软件或改配置。
- 本轮NuGet restore boundary及Replay preflight再次通过，仅证明边界未变，不是fresh漏洞audit；没有.NET restore/build/test。9月18日23项目direct/transitive审计及advisory时间边界仍原样保留；NuGet true/all/low及NU1900–NU1905为错误、Replay tuple、workflow均未改变。本轮web未取得可用官方正文，不虚构引用或以未取回的文档解释根因；本次关闭依据是上述本机原始结果及同源码验证。
- 关闭M0的当前管理接口/地址事实缺口，不再索取同项UAC。地址只代表这一时点，未验其跨重启稳定性；不据此直接配置SQL监听、DNS或防火墙。下一关键项见3.3：先补齐L1本机部署描述与配置合同，再按一份完整、可审阅的有限实施差异推进，不将已获准的普通诊断再次逐命令卡住。真实Agent任务/隔离/持久化/恢复仍未验收。

### 2.19 L1双角色systemd正式源码交付（同一R13续跑，非现场部署）

- MAIN实作 F:/kakou/deploy/local-systemd/coding-agent-api.service、coding-agent-worker.service、README.md，以及 F:/kakou/tools/ci/validate_local_systemd_contract.py、tools/ci/tests/test_local_systemd_contract.py；均为正式部署/回归资产，不是临时项目。入口依据真实net10.0工程和Dockerfile：/usr/bin/dotnet /opt/coding-agent/app/CodingAgent.Api.dll，共享单一只读制品而非复制源码。独立非root身份、必需的独立NetworkNamespacePath、按角色显式DNS/hosts只读绑定；没有缺namespace跳过/降级共享网络或忽略错误的启动前缀。
- 配置通过LoadCredential的两份只读快照加--contentRoot=%d接入默认.NET配置，不将secret写入Environment/命令行。私有完整Production JSON必须以仓库完整生产基线叠加审核后的实际值生成；不是只放密码的局部JSON。CLI固定Production/Role、首发1并发和停机预算；TLS继续用独立角色只读目录保持既有旋转合同，未生成、导入或读取证书/秘密。实际配置生成/ACL/有效drop-in仍待现场验收，不假设静态文本可以约束任意管理员覆写。
- 资源/生命周期源码边界：API 1CPU/1GiB/256 tasks，Worker 2CPU/2GiB/512 tasks，各288MiB有界tmpfs；无capabilities、NoNewPrivileges、只读系统、限定写路径、隔离另一角色凭据/原始socket。120s drain+30s finalization+65s telemetry=215s，TimeoutStopSec=240s；bounded restart、SIGTERM→最终cgroup清退。尚未实测systemd/cgroup/ACL；日志速率限制不是磁盘配额，服务限额不冒充独立sandboxd资源限制。
- 明确避免错误放行：AgentSubmissionAdmission.Mode=Frozen只是SqlServer provider要求的fail-closed启动配置；源码中的SQL admission row仍为权威，不能用该CLI值覆盖已有Open。首发真实端口/任务开放前必须验证数据库Frozen状态；本轮没查询/改写SQL。Type=exec只确认exec，不确认应用ready。
- 冻结复现命令python -B -m unittest tools.ci.tests.test_local_systemd_contract.LocalSystemdDeliveryTests -v：原先两个必需service不存在，2测试/4角色子项FileNotFoundError；加入正式资产后相同2项通过。重构原始测试文件并比较SHA256，确认冻结类内容未变。完整本模块56/56通过（含前述2项，不相加），含44个内存篡改拒绝案例。Gate检查的是源码策略，不是实际systemd缺namespace启动失败。现有production-ci.yml:490的test_*.py discovery会收集该模块；workflow未改，云端这次未运行。
- 最小证据 F:/kakou/artifacts/current/evidence/local-systemd-contract.jsonl：14,854字节/7条，SHA256=777ab0c0c9404d75108ae3dcf7a2d6528729ccfb1c978f6e5fa0656c4c076fa0，保存RED、GREEN/56项、部署源码Gate、NuGet restore boundary、Replay preflight的命令/exit/输出/源码hash。最终文本卫生Gate1771文件及git diff --check均通过，10份保护/前置证据hash复核未变。所有子进程已真实退出；测试只在内存变异，没有产生临时fixtures、镜像、缓存或新输出根。当前根完整采样573,186,157字节（build564,660,300、evidence7,852,009、nuget-http673,848、tmp/home0），仅新增该14,854字节证据；未删除任何文件。
- 本次没有.NET restore/build/test或fresh漏洞audit；NuGet true/all/low、NU1900–NU1905 error及direct/transitive审计要求保持，最近advisory观察时刻仍为2026-09-17T23:30:27.3920932Z；boundary Gate不能替代更新后的audit。Replay tuple/锁文件/SDK pin不变。官方web工具本次未返回正文；普通HTTPS只读成功取得systemd/systemd v255的man/systemd.exec.xml与systemd.service.xml，依据实际上游正文核对NetworkNamespacePath/LoadCredential/tmpfs/Type=exec语义，未保存文档副本或运行上游代码。
- 只关闭M0“本地双角色服务源码缺失”子项，不关闭M0整体/M1/M2。Linux真实语法、namespace inode互异、凭据/路径ACL、监听及资源限制、SQL Frozen、ready、shutdown/restart均未执行；下一步骤见3.3.2。GitHub仅版本管理，不轮询历史账单，不改变CI/云发布要求的适用性，也不把此静态Gate作为外部CI结果。

### 2.20 L1控制台接线的真实框架回归修复（非正式Agent启动）

- 定点复用核对已完成：常规SDK仍为C:/Program Files/dotnet/dotnet.exe的10.0.400，实际测试runtime为10.0.11；API和四个预检工具均有现存Release DLL/deps/runtimeconfig。assets仅有net10.0目标，包复用C:/Users/wands/.nuget/packages；这不是已验收Linux发布包，未publish、下载镜像或创建运行根。
- 发现上一服务源码遗漏：API的--contentRoot=%d把默认wwwroot也指向credential目录，真实ASP.NET Production WebRootFileProvider看不到控制台。最小修复仅在F:/kakou/deploy/local-systemd/coding-agent-api.service固定--webroot=/opt/coding-agent/app/wwwroot；Worker不提供静态资源，其service字节未变。不把webroot指向secret目录、应用配置根或可写任务树；不改认证/Production验证器或默认配置提供者。
- 新增正式F:/kakou/tests/CodingAgent.IntegrationTests/LocalSystemdWebRootTests.cs，读取实际service argv，仅将两个Linux目录映射为已有源码目录，用Production TestServer验证HTML/JS/CSS字节一致，以及私有根JSON请求404。没有运行Program、打开TCP端口、访问SQL/证书/模型、生成fixture或复制项目。冻结选择器FullyQualifiedName~CodingAgent.IntegrationTests.LocalSystemdWebRootTests；同一Release编译产物、相同argv及测试文件SHA256=1cea82b12f405a0364c88f2ade1c992627163e19c14ea59192f62385c719bced：RED为1失败/1通过，service修复后GREEN为2通过。最初新测试编译触发xUnit2031，先修正Assert.Single调用写法再冻结实际RED；不把编译失误记作产品缺陷。
- 同步严格service源码Gate及README，增加6个API webroot篡改拒绝案例；本模块62/62通过（含原56，不相加）。本轮仅重构建现有Integration图，--no-restore/单节点/禁共享编译，成功构建0警告/错误；NuGet boundary、Replay preflight均通过。不是完整suite、Linux systemd语法/隔离或完整Agent认证验收，历史Windows TLS 20失败/8跳过仍未闭环。
- 实际执行23项目dotnet list package --vulnerable --include-transitive --format json --no-restore；结果包含23个framework/project且无reported direct/transitive漏洞。首次runner缺失标准APPDATA等变量，出现path1参数为空；核对普通shell的标准值后只修正本次子进程环境再执行成功，未改用户/系统环境、不是NuGet漏洞或权限拒绝。使用的索引base @updated=2026-09-17T23:30:27.3920932Z，update @updated=2026-09-18T17:30:30.4156532Z；base摘要b3269117876fbaa1f4c0243cba53a915ff2b996a08155d4c622830be78c607c7，patch为{}。本次不是fresh locked restore，也不声称缓存审计替代发布时fresh输入；true/all/low及NU1900–NU1905 errors保持。
- 最小原始证据F:/kakou/artifacts/current/evidence/local-systemd-webroot.jsonl（60,512字节/14条，SHA256=6109b5105d95541e397bca8c72ac3aa28bc41da90c6a9b7df198be5b47faf2ba）保存命令/PID/终止exit/冻结身份/预算/审计及保护摘要。最终文本卫生1772文件、git diff --check均通过。早期本地化console文字有解码替换，英文测试名/失败断言和exit仍在，已显式记录限制；后续audit保留raw输出。无新增临时项目、根、证书、系统设施或删除；当前build与证据仍活动，不交给清理。34份workflow/锁文件/SDK/生产边界/Replay输入对HEAD未改，AGENTS/协调报告/三个继承业务文件hash与交接一致。阶段仅关闭M0的服务控制台接线子项，原Goal保持active，本轮有实际progress，不使用历史blocked计数。

### 2.21 本机Linux安装介质的有限预检（2026-09-19，未安装）

- 当前原Goal实查active；本轮没有新目标/助手/会话、源码副本、安装进程或删除。下一关键项由3.3.2细化到3.3.3，不重跑2.20绿灯，也不重复账户/SQL/Hyper-V查询。
- 已复用现有Git GnuPG 2.4.9、Windows OpenSSH和Python。2026-09-19T04:41:54Z官方HEAD：ubuntu-24.04.5-live-server-amd64.iso为4,080,486,400字节；只有HEAD，没有ISO payload。SHA256SUMS正文893字节、摘要728064ecf411f4ab702d9c3ca0a938ce672771424c028a1b52b2449f7eb5a068；其中该ISO期望SHA256=97f3d7ffb032c3eb3b23d2c8be9cc76e60c2c1f2c0146ba5ba9fe01cafae0fd8。这不是ISO已下载/已验真。
- Ubuntu官方验证教程独立列出的完整公钥指纹843938DF228D22F7B3742BC0D94AA3F0EFE21092与下载公钥一致；限定64KiB响应，不接收其他身份。本机gpgv使用显式公共keyring、强摘要约束，真实验证清单签名exit0/VALIDSIG；同一argv对内存中单字节篡改清单exit1/BADSIG。签名采用SHA512，签名时间2026-09-15T19:11:12Z。只关闭“取得并验证指定介质清单”子项；未断言独立实时撤销源/完整介质/安装/生产环境通过。
- 保留两次runner问题：最初Git/MSYS不接受Windows反斜杠homedir，未执行签名验证；改为MSYS绝对路径后密码学检查成功，但GPG仍在已批准F:/kakou/artifacts/current/home/trustdb.gpg创建1200字节空初始trustdb，外层“home不得变化”断言因此exit1。不是权限拒绝，也不是坏签名；没有默认用户GPG keyring/ownertrust导入、私钥或Windows证书存储操作。该自有文件保留供协调清理归属，不并行删除，不把整个wrapper说成全通过。
- 最小证据F:/kakou/artifacts/current/evidence/local-runtime-bootstrap-preflight.jsonl记录命令、原始stdout/stderr、官方文档/元数据摘要、失败和正反例；同时保留同目录公共keyring 47,882字节、清单893字节、签名833字节，均不是秘密。官方安装文档只证明交互/配置机制；其中一次旧文档URL为404、cloud-init文档为403，未换工具绕过，不能写成文档已读取或无人值守安装已验证。
- 04:44:35Z瞬时主机空闲：F卷171,776,667,648字节，物理RAM 19,441,516,544字节；不是资源保留或负载验收。2.20服务/正式测试、AGENTS/协调报告及三个继承业务文件共10份hash仍一致。NuGet/SDK/workflow/Replay没有修改；23项目direct/transitive审计沿用2.20的明确时间/输入，不冒称本轮新audit。

### 2.22 安装介质内容校验核心与冻结回归（2026-09-19，仅本地合同）

- 实作F:/kakou/tools/ci/local_runtime_media.py及正式测试F:/kakou/tools/ci/tests/test_local_runtime_media.py；固定2.21已验签清单绑定的URL/长度/SHA256，不接收外部URL/凭据或改版参数。网络之前、每次写入之前及flush之前调用容量准入；拒绝重定向、非200/URL漂移、缺失/重复/非规范Content-Length、编码/范围响应、可见超长/截断/摘要不符、短写/I/O失败和过期截止时间。模块导入无网络/磁盘副作用，不自动重试、删除或提升文件。
- 这只是payload library，不是完整下载/部署CLI。调用方仍须完成已批准根、ACL/reparse/独占文件、容量、持久落盘及原子不覆盖提升的准入；receipt只证明流经本函数的payload字节。20秒socket timeout和1800秒操作间截止检查不是DNS/进程级绝对硬超时。真实HTTP framing可能不暴露响应外的尾部wire字节，测试只证明这些字节不写入，不声称检查了底层连接全部数据。运行根/VM/安装授权边界仍见3.3.3，没有创建它们。
- 第一次冻结测试在实现不存在时setUpClass报ModuleNotFoundError、0测试执行、unittest exit5；外层runner错误地断言exit1，原始失败保留。这是新增能力缺失，不是已发布产品回归。初版实现26通过；复核后补3项read1/真实stdlib HTTPResponse内存测试（保留原26断言），首轮1失败/2夹具错误。两个夹具遗漏urllib通常补齐的response.url，只修正夹具元数据再冻结；不把夹具错误算产品缺陷。
- 冻结修复：相同argv和测试SHA256=423c070c09dfd01a6753217282b6d3bca4fd01370f79bf6a72defee22930bbc8，RED为28通过/1失败；唯一生产修复read(n)改为read1(n)，让截止检查在底层读取之间执行，GREEN为29通过（不是26+29，也不是全suite）。最终源码SHA256=068fe63aa3189e39921a961e20152c008dc58e2e23d353d47537ff3c6fb2fdcc。命令为现有Python3.12.10的`python.exe -B -W error -X utf8 -m unittest tools.ci.tests.test_local_runtime_media -v`；测试全部内存流，无真实socket、ISO、临时项目或夹具文件。现有production-ci.yml第490行test_*.py发现覆盖此模块；workflow未改，外部CI未运行。
- NuGet restore-boundary和Replay preflight本轮均exit0；保持23项目/23锁文件、true/all/low及NU1900–NU1905 errors，Replay tuple不变。direct/transitive漏洞审计仅沿用2.20于2026-09-19T04:35:18Z–04:35:29Z的23项目结果（无reported漏洞）；核对workflow/SDK/锁文件/依赖策略无差异，没有声称新audit/fresh restore。本轮没有.NET构建或重跑已绿的systemd/.NET suite；历史TLS20失败/8跳过仍未关闭。
- 证据F:/kakou/artifacts/current/evidence/local-runtime-media-contract.jsonl，8条/35,474字节，SHA256=97ea5522112744d424398e88e16b73f476f310fe5c1905d16f59a1ceb8381d2d，保留各次真实argv、exit、失败输出、冻结摘要、保护/预算检查。10份交接保护文件摘要一致，无提交/推送/新根/删除。该文件是未闭合部署项的当前证据，不交给清理；最终文本卫生及diff检查状态见本文件末尾检查点。

### 2.23 只读运行目录与容量准入（2026-09-19，代码及本机读取通过）

- 实作F:/kakou/tools/ci/local_runtime_admission.py及正式测试F:/kakou/tools/ci/tests/test_local_runtime_admission.py。入口固定`python.exe -B -W error -X utf8 -m tools.ci.local_runtime_admission`，不接收路径/创建/安装参数，仅绑定六个只读Windows API。定点核对F卷固定本地设备、非替代盘映射、非reparse目录、拟用根不存在、NTFS持久ACL能力/非只读卷及两次观察身份一致；不枚举根内文件、其他盘或VM。只有原生ERROR_FILE_NOT_FOUND=2表示目标不存在；权限拒绝、路径丢失或未知状态直接失败，不重试/换身份。
- 按GetDiskFreeSpaceExW的lpFreeBytesAvailableToCaller而非仅整卷free判断44GiB预算+12GiB宿主余量；磁盘配额下两者可不同。按GlobalMemoryStatusEx的ullAvailPhys要求12GiB空闲物理RAM。五秒观察窗口只拒绝慢/不一致快照，不是native API硬超时；调用者另外设15秒自有进程限时。固定返回bootstrapAuthorized=false、resourcesReserved=false、filesystemWriteSafetyVerified=false，防止将只读成功误用成系统操作授权或无竞态落盘保证。依据官方API契约：Microsoft GetDiskFreeSpaceExW / GetVolumeInformationW / QueryDosDeviceW / MEMORYSTATUSEX。
- 冻结测试SHA256=0beaa13273da4e4124451cc5ef88a58f4f6034be9bade71c2e7fb9339e130743；同一argv在实现不存在时0测试执行/ModuleNotFoundError/exit5，实现后20通过。该RED是新增能力缺失，不是既有产品缺陷；全部替换native bindings，不访问服务/磁盘、不生成fixture。覆盖配额边界、精确门槛、alias/reparse/已有目标、错误不当作缺失、身份漂移、时间漂移及Win32缓冲区宽度/MULTI_SZ。源码SHA256=2b2e641f83180673f5a30c745f1a1ef17982d421208d2c9529eb275dfecda968；既有CI的test_*.py自动发现无需修改workflow，外部CI仍未运行。
- 实际普通身份进程PID8840于2026-09-19T05:12:36Z执行该固定入口，0.047秒自然exit0、stderr空、未触发超时；没有UAC。真实结果：拟用F:/kakou-agent-runtime不存在；F卷为本地NTFS，当前调用者可用171,636,125,696字节（门槛60,129,542,144），可用物理RAM18,483,855,360字节（门槛12,884,901,888）。这些是瞬时读取，不是预留或持续准入。没有创建运行根/VM、下载ISO、安装软件、目录写入试验、SQL/证书操作、源码复制或删除。
- 证据F:/kakou/artifacts/current/evidence/local-runtime-admission.jsonl为6条/12,033字节，SHA256=e07629a63fdb344f7a35551a7f83685f78bd432e8091d2c40b5e161da36eb62a，含冻结红绿、实际命令/PID/exit/快照、NuGet边界/Replay及保护/预算检查。NuGet boundary和Replay本轮通过；direct/transitive审计仍仅引用2.20的2026-09-19T04:35:18Z–04:35:29Z/23项目结果，不冒称新audit或fresh restore。12份前轮保护/媒体源码/测试摘要一致，tracked修改仍仅本计划；没有重跑已绿的.NET/systemd/29项media suite。
- 下一关键项仍为3.3.3，不以本探针替代安全持有父目录/ACL/独占文件/持久原子不覆盖提升，以及真正Linux VM/固定SDK/systemd语法和随后完整Agent任务验收。源代码与无副作用测试属于既有授权内工作；运行根和guest实施未获新的授权，不因自动续跑扩展。当前Goal保持active，本轮是progress，不是verified wait或三轮blocked。

### 2.24 句柄锚定落盘与真实NTFS不覆盖提升（2026-09-19，局部通过）

- 实作F:/kakou/tools/ci/local_runtime_staging.py；新增正式回归F:/kakou/tools/ci/tests/test_local_runtime_staging.py与F:/kakou/tools/ci/tests/test_local_runtime_staging_native.py。没有安装/下载入口或导入副作用。输入为既存F卷目录、明确设备/volume serial、固定media pin与必须提供的容量守卫；打开并核对全部父目录canonical NT路径/类型/volume/file ID，保留deny-delete句柄，目标父目录另deny-write。仅通过父句柄+受限leaf执行NtCreateFile(FILE_CREATE/share=0)，不通过可写DOS绝对路径先创建后校验，不接管已有文件。
- 每次写入前检查容量/身份，限制总量和1MiB块；短写、错误、deadline、reparse、额外硬链或身份漂移使该实例终止，不能继续commit。完成时FlushFileBuffers，沿原句柄rewind/read校验落盘内容的长度/SHA256，再执行同目录不覆盖rename，flush并复核最终file ID/path后才能发receipt。文件始终同一独占句柄；不关闭后重开、不自动重试/续传/删除。1800秒是操作间deadline，不是native调用硬超时；flush/receipt不证明断电持久性或句柄关闭后的ACL保护。
- 冻结18项core测试SHA256=653c11461f71f89210bc3ccd6e7bddeda511faa29da86d17fd0ada9fd38f37ae：缺模块RED为0测试/exit5（新增能力缺失），实现后同文件18通过。另有19项ABI/失败/native适配/媒体流与staging组合测试，合计37通过；全部注入内存native，不自动读写磁盘/加载DLL/联网。源码SHA256=bd57b6ac75ebdbd60cd1b7d3ef3fe2bc7a6c067412c4c33edacf4b75a116c0ff；native测试SHA256=55b9ff6dd590cc1f24ee857f6413e6508700019dabeae8cfec11ec5d0d6d3013。ABI测试最初锁定了不适用于本宿主的Win32适配，修正的是原生接口预期而非放松不覆盖/锁/leaf断言；两项实际失败各有单独冻结RED→GREEN回归，不能把19项统称原文件完全未变。
- 真实普通身份微量试验仅使用既有F:/kakou/artifacts/current/tmp：2026-09-19T05:26:21Z首试Win32 SetFileInformationByHandle返回ERROR_INVALID_PARAMETER=87；05:28:04Z改成明确的NT接口后，RootDirectory目标写打开与保留的目录锁发生STATUS_SHARING_VIOLATION=0xc0000043。两次都无receipt，保留原失败与25字节partial。最终按Microsoft FILE_RENAME_INFORMATION文档的“NULL RootDirectory + simple filename”同目录形式使用原文件句柄：不解析cwd/DOS路径，不释放/放宽目录锁，不切身份，也没有运行时fallback。这是适配代码修复，不是绕过UAC/策略拒绝。参考Microsoft NtCreateFile、NtSetInformationFile、FILE_RENAME_INFORMATION，准确网址保存在证据中。
- 2026-09-19T05:29:14Z相同操作/容量/锁与断言的真实试验0.359秒自然exit0、stderr空（另用一个明确的新partial leaf避免覆盖前两次失败）：25字节写入/flush/回读SHA/同目录提升通过；同名FILE_CREATE和同名rename各返回0xc0000035，已有目标内容/摘要不变。容量守卫实际调用12次。该现场只验证微小自有文件在当前NTFS的成功与冲突拒绝，不代替镜像下载、恶意并发压力/断电演练、私有根ACL审核、生产目录配额或Linux运行验收。
- 证据F:/kakou/artifacts/current/evidence/local-runtime-staging.jsonl为14条/50,998字节，SHA256=e83fa501bc709142be994c9297930dd4824a615df3e0f3cd21772332c4d4001c，含三次现场脚本/exit、全部失败、冻结回归、最终37通过、Gates与保护摘要。NuGet boundary、Replay及文本卫生（1779文件）通过；NuGet direct/transitive仍只引用2.20的2026-09-19T04:35:18Z–04:35:29Z/23项目实际audit，不冒称新audit/restore。.NET源码、锁/SDK/workflow及14份保护文件未变，没有外部CI执行、commit/push或重跑完整.NET套件。
- 四个明确自有fixture各25字节，共100字节：F:/kakou/artifacts/current/tmp/local-runtime-staging-native.partial、F:/kakou/artifacts/current/tmp/local-runtime-staging-corrected.partial、F:/kakou/artifacts/current/tmp/local-runtime-staging-native.verified、F:/kakou/artifacts/current/tmp/local-runtime-staging-collision.partial。三个probe进程均退出、无活动句柄；本检查点闭环后不再作为运行依赖，可交唯一协调清理者处理，但MAIN不自行删除（实际删除=0）。其余原33个零字节文件、build/cache/evidence仍保持；不把未知来源文件归入可删范围。原失败原始记录已固定在JSONL，不通过删除试验文件掩盖失败。
- 下一单一里程碑仍是3.3.3的获准运行设施与真实systemd验证；2.22下载校验、2.23只读准入、2.24同句柄staging已可复用，不重做本轮绿灯。仍需实际root/ACL及整体预算守卫接线，不将这三个库当作已经完整的bootstrap。当前Goal保持active，本轮是progress；未创建拟用运行根/VM、下载ISO、安装、UAC、修改SQL/证书或恢复归档。repository/local contract passed; live production acceptance pending。

### 2.25 私有ACL强制准入（2026-09-19，合同通过；现有tmp真实准入拒绝）

- P0/M0，owner MAIN：关闭“公开media staging仍依赖调用方自行保证ACL”的源码缺口，不增加新平台/任务。实作F:/kakou/tools/ci/local_runtime_acl.py，接入F:/kakou/tools/ci/local_runtime_staging.py的_PrivateWindowsApi。仅对已持有的目标目录/子文件读取OWNER+DACL；只接受调用者、SYSTEM、Administrators的owner/allow，拒绝缺失/null/空DACL、目录未protected、不可信读权限和不支持的ACE格式。目录CREATOR OWNER仅可为继承模板，实际子文件必须已经解析成可信SID；不以deny抵消不可信allow。纯解析有64KiB/128 ACE等边界；它不是有效权限/可用性授予模拟器。
- 目录需先合格才可创建空子文件，子文件继承ACL需合格才可写载荷，后续describe继续复核。同一持有句柄要求READ_CONTROL；祖先只保持原有traverse/read-attributes及deny-delete，不要求F卷整体私有。share=0、目录deny-write、不覆盖、同句柄回读及Replay不变。GetSecurityInfo/LocalFree与TOKEN_QUERY读取不改变ACL/特权/身份：只在ERROR_NO_TOKEN时读取进程token，拒绝访问等其他错误立即终止。SID指针限于返回buffer内，错误/receipt不输出SID或descriptor，句柄/内存释放保持原错误。不隔离恶意同用户/管理员，不保证句柄关闭后ACL/path稳定或断电持久性。
- F:/kakou/tools/ci/tests/test_local_runtime_acl.py冻结18项（SHA256=0bda6738ab943d3d5ee7196b3642d9b86f7086da734d4f79753dc4c6b1247929）：缺模块RED exit5/0测试→完全同文件18通过。补充F:/kakou/tools/ci/tests/test_local_runtime_acl_native.py的26项synthetic Win32/token/ACL漂移/释放/禁止写入测试；首跑1失败是新测试把GetSecurityInfo的官方8参数误写9，修正该ABI预期，保留首跑证据，不放松安全断言。全部test_local_runtime*.py共130项通过（20 admission+29 media+37 staging+44 ACL），不是完整.NET套件；原staging18+19两份文件摘要未变。
- 真实普通身份只读检查F:/kakou/artifacts/current/tmp，脚本自然exit0、stderr空：admission=rejected、policy_rule=dacl_not_protected；在目标目录准入阶段停止，payload/new file/ACL change/UAC均为0，4个已保留祖先句柄释放，无仍运行的探针进程。未改ACL、未选择其他目录重试，也不把“成功拒绝”记作目录通过。2.24的微量试验仍是历史raw staging证据，不能推成当前公开private入口的现场正例。
- 证据集中F:/kakou/artifacts/current/evidence/local-runtime-acl.jsonl：冻结RED/GREEN、补充首跑失败、130项回归、实际只读脚本/结果、保护摘要与Gate。源码ACL SHA256=8330ec8749bb0e7a295a80e7fb474128ca70e8b0afffb4a5d1a0e8df4e4e2597；staging SHA256=925463465e5bacca3d3864f37489b18096a9a74dba2ab27b61cac96917e67329。Microsoft GetSecurityInfo/OpenThreadToken/GetTokenInformation原始文档已用有界HTTPS读取（web工具无内容），引用地址在证据中。14份保护文件、.NET源码/锁/SDK/workflow未动；NuGet boundary、Replay通过，direct/transitive结果仍明确引用2.20的04:35:18Z–04:35:29Z/23项目audit，不伪称本轮新audit/restore。
- 下一单一里程碑仍3.3.3获准的私有运行设施及真实systemd；ACL检查已可复用，private root实际建立、预算总守卫和VM/SDK尚未交付。本轮不改现有tmp的权限来凑正例，不用其2GiB额度暂存4GiB ISO，不新建运行根/下载/安装/改SQL或证书/启动助手/重复系统检查。当前子合同passed、实际目录准入未通过；本轮progress，Goal active，不标完成/blocked。repository/local contract passed; live production acceptance pending。

### 2.26 首次介质准备预算接线（2026-09-19，内存/注入合同通过，非现场下载）

- 实作 F:/kakou/tools/ci/local_runtime_prepare.py，将2.22 payload、2.24句柄落盘/回读/不覆盖提升、2.25私有ACL与实际Win32目录/容量读取接成`prepare_ubuntu_media()`。固定拟用根/ISO/角色/预算，无CLI或import时副作用；不创建目录、改ACL、删文件、安装或自行授予下载权限。源码SHA256=51903fc5a07edf584438d4c6a2e15fa9a869178adbafe8833b32e281c1083137。
- **精确阶段边界：仅3.3.3步骤1、创建VM之前的第一次介质准备。** 必须先获得该运行批次授权并建立私有四角色骨架；除唯一当前ISO外，任何已有文件/目录/部分下载/VM状态都拒绝，不递归忽略其他角色，不把未知项视为0。它并未替代整套运行预算：VM/VHD/运行态增长与40GiB停止后正常关闭仍pending，后续阶段不能复用本函数去接管已有VM。未真实创建/枚举拟用根或调用公开下载入口，不能称Linux环境已建立。
- 全部计量走持有的root/四角色/文件句柄，目录仅增加只读LIST_DIRECTORY，保留ACL准入及deny-write/delete共享；不枚举F盘根。核对名称/ID/类型、拒绝reparse/ADS/多硬链接/删除待定；以文件/流逻辑和分配长度较大值计量，并计入各目录及根的报告分配量。配额敏感的caller-free至少覆盖44GiB尚未消耗额度+12GiB宿主余量；累计预测占用达到40GiB、角色上限、只读卷、映射漂移、任一不可读/不完整结果均失败关闭。创建前/网络前/分块/flush/提升前后同一路径检查；错误保留单个未完成或最终文件，不返回成功receipt、不自动重试或清理。
- 只读原生适配依据Microsoft官方`GetFileInformationByHandleEx`、FILE_ID_BOTH_DIR_INFO/FILE_STREAM_INFO/FILE_STANDARD_INFO和类枚举；显式区分目录NO_MORE_FILES与其他错误，成功无流仅按文档EOF规则接受目录。每目录64条/4页/每页64KiB、每次观察5秒及事务1800秒的操作间截止；不是native系统调用硬中断、Windows目录配额、原子快照或同用户/管理员恶意写入防护。文件系统自身元数据不冒称精确目录计量，剩余额度/整卷可用空间和既定余量仍需保持；调用者必须串行安装且VM保持关闭。
- 正式新增 F:/kakou/tools/ci/tests/test_local_runtime_prepare.py 冻结SHA256=b5b25268734c7d1baf281f83f198b5adec12d5b3b6ca4fa8c19faa5d15eb8cda，先因实现缺失ModuleNotFoundError/0测试/exit5，后原18项不变GREEN。补充 F:/kakou/tools/ci/tests/test_local_runtime_prepare_native.py 最终27项，SHA256=0dbe166b9b0e411d2261a7989adc59c49ca519305e8272da57485dbabc6a6358：首轮26项发现新入口未拒绝零句柄，最小修复后同26项通过；再添加只读卷前置拒绝单例RED→GREEN，原44项不变。两次失败均为本轮新代码缺口，非既有产品历史故障；未改断言凑绿。全部175项`test_local_runtime*.py`通过，其中本轮新增45项，其余130项保持原身份；纯内存/注入native，不冒充真实native库存/ACL正例/ISO或Agent任务。
- 证据唯一追加于 F:/kakou/artifacts/current/evidence/local-runtime-prepare.jsonl，保留实际argv/退出码/RED/GREEN/校验摘要与review修复。20份既有保护及runtime源码/测试摘要复核未变；NuGet restore-boundary和Replay已通过。direct/transitive审计仅引用2026-09-19T04:35:18Z–04:35:29Z/23项目无reported漏洞结果；本轮未改.NET/锁文件/SDK/依赖/workflow，未做新restore/audit/外部CI，未降低true/all/low或NU1900–NU1905 errors。
- 当前是实际源码/测试进展，不是更多部署清单或现场通过。下一关键项仍为3.3.3获准私有运行设施→真实systemd验证→受控.NET任务；不继续扩展无关检查器。一般VM预算和所有未验收运行要求继续保留，目标active，未标complete/blocked。repository/local contract passed; live production acceptance pending。

### 2.27 当前任务编排回归与预算错误诊断（2026-09-19，局部验收收口）

- 关闭M1a的一个明确子项：在现有SDK/共享包和 F:/kakou/artifacts/current 内重新Release构建Unit依赖图（no-restore，15.156秒，0警告/0错误），执行两个完整测试类，而非再次跑此前DeveloperSessionRunner绿灯。选择器固定为`FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.`；覆盖审查修复、计划/产物归属、取消/进程不确定性及资源释放。模型/Git/dotnet为测试替身，真实文件仅既有tmp下的自有合成夹具，不访问SQL/证书/真实模型，不把替身build/test当真实Agent开发任务。
- **保留首次失败边界：** 2026-09-19T06:06:20Z–06:06:53Z，监控采样返回`unavailable / observation-unavailable / measurementComplete=false`，自有测试树被停止，exit1、无TRX，不能统计通过数。该次仅读到100字节/39文件是部分下界，不是总量、超额或访问拒绝的证明；当时没有错误分类，所以原始文件系统错误仍未知。
- 最小实作 F:/kakou/tools/ci/check_local_build_budget.py：仅为原异常分支增加固定`observationError`四类`missing-entry/access-denied/io-error/invalid-metadata`；不输出路径/异常文本/类型名/errno，不重试、不忽略消失项，不改变status/reason/CLI非零/预算/停止行为。F:/kakou/tools/ci/tests/test_local_build_budget.py新增8个正式方法，原28方法不变；冻结测试SHA256=b84ef838720f02d83a42653a302d217115f274b0f8af3bc55ac4813ee5383b42，RED保留10条failure记录（含subtest），原样GREEN为36通过/0跳过。源码SHA256=dbf0edd437b0c646ac45dcb63aed268ced63c0f452605b7376b0aff0c7778031。此修复只关闭诊断缺口，不宣称消失文件或权限错误已获证实/修复。
- 一次同选择器诊断复跑于06:08:33Z–06:09:01Z完整结束：**2104 passed / 0 failed / 0 skipped**，27.906秒；TRX定义为AgentOrchestratorTests 2103项、ContractTests 1项。未改变.NET源码/测试/参数/时限/采样规则，894份.NET源码/项目/锁文件等清单摘要前后均768d608fe8540a2300b75c23867868d46247e5f1465ae5010f02476529fb5a30；复跑没有不完整采样，因此首次中止原因未复现，不能反向补写`missing-entry`。这两个类的当前合同关闭，完整Unit/solution、历史TLS/skip与现场M2仍未关闭。
- 当前证据 F:/kakou/artifacts/current/evidence/orchestrator-current-regression.jsonl 和同名.trx；TRX SHA256=ae8e35350580860abbabfd4fc8ede550a2e194500bcc40bf7823ef0f166808e9，测试显示身份SHA256=1cabc145182fb5fd2fcf9907c32b0647ae69ba5fc5f16e5fd12f60a03cd73987。包括第一次停止、冻结RED/GREEN、第二次完整结果、原始argv/输出、二进制摘要及预算；不覆写首轮失败。20份既有保护/运行代码摘要不变。NuGet restore-boundary、Replay通过；本轮未restore或修改依赖，23项目direct/transitive漏洞审计仍仅引用2026-09-19T04:35:18Z–04:35:29Z，不把静态Gate称为新在线审计。
- 预算采样577,029,817字节/2533文件（最终证据追加前），低于1,610,612,736停止线；正常测试沿用原Dispose生命周期回收自有夹具，MAIN没有独立清理。首次中止残留 F:/kakou/artifacts/current/tmp/coding-agent-orchestrator/614c1c7042d84d48a981075ae50e15b7 下project/Sample.cs与workspaces/5b0be7b5e8564f788014814683b87a79/Sample.cs各22字节，作为未归因中止的最小证据暂留，清理仍归协调者；不重建旧归档、不新增输出根。下一单一主线仍3.3.3有限Linux实施→真实.NET任务，不凭部分回归无限扩展硬化。repository/local contract passed; live production acceptance pending。


### 2.28 强介质验证接入正式VM bootstrap（2026-09-19，离线合同通过；现场未执行）

- 正式更新 F:/kakou/tools/ci/Initialize-LocalCodingAgentVm.ps1：`ValidateMedia`替换重复的PowerShell文件hash路径，VM查询/创建前必须通过`coding-agent-prepared-media/v1` receipt；固定status、ISO绝对路径、4,080,486,400字节、SHA256、属性集合及volumeSerial/fileId。validator异常、非零退出、stderr、额外stdout、超时、越界输出、JSON或任一字段漂移统一映射`runtime-media-preflight-failed`，不传播provider/Python私有输出。桥接固定 Python 3.12、cwd=F:/kakou、`-B -S -W error -X utf8 -m tools.ci.local_runtime_prepare --validate-prepared-for-vm`，清理可注入Python环境变量；内部1800秒、外层1,860,000ms，有界读取并只终止自有child。介质失败均发生在`ListVMs/ListSwitches/NewVM`之前，原VM参数、停止和不自动重试合同不变。源码SHA256=40c97b77c54ca8bfebcb6a481cfc630d8deb61e6527691f026f2798505446ea3。
- 冻结RED为PowerShell 7下23项中22项因生产脚本仍要求旧`GetHash`而得到`vm-bootstrap-api-invalid`，唯一通过非提权先停。最小接线后同一合同扩展到28项：PowerShell 7.6.5 **28/28 passed**，Windows PowerShell 5.1 **28/28 passed**，parser通过。测试SHA256=52b64c533a6bf816601929cb75374e517825cc25e3ecab1a7c21d1d63c2acd0e；未弱化任一断言。
- F:/kakou/tools/ci/local_runtime_prepare.py只接受`--validate-prepared-for-vm`，成功输出唯一receipt JSON行，任意内部异常固定为`prepared-media-validation-failed`且不泄露私有异常文本。prepare/staging组合91/91通过；扩展ACL/admission/media/prepare/staging组合184/184通过。当前prepare/staging源码SHA256分别为065773b34a1e518d8ca6f7b5697ad9f4713eae2b7b77d6e309697b62c2e243a5和777796205f09d3ed78ec5ec01493e7ff60ae28623292a2ca510ea6919ff9d5bb；对应主测试SHA256为d83e197f0e3419b26481a7ead96f6ef5d754cb88700f5e08e3156092c995e9e7与653c11461f71f89210bc3ccd6e7bddeda511faa29da86d17fd0ada9fd38f37ae。
- 实际只读桥接确认 F:/kakou-agent-runtime 不存在时Python CLI exit1且仅输出固定失败JSON，不创建根；PowerShell bridge只返回`runtime-media-preflight-failed`。bootstrap未带`-Apply`时exit2/`apply-flag-required`，无UAC、服务查询或VM变更。本轮未下载ISO、未创建/启动VM、未安装软件。
- Replay production contract及repository text hygiene通过（1787文件）；Replay/text/budget单元组合254 passed、2 skipped，跳过仅因当前Windows令牌无symlink创建特权。Replay tuple保持`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
- NuGet direct/transitive审计使用既定SDK/共享包和F:/kakou/artifacts/current，覆盖23项目、23 assets、23 locks，reported vulnerabilities=0，assets/locks前后未变；stdout SHA256=65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a。证据 F:/kakou/artifacts/current/evidence/local-vm-media-bridge-nuget-audit.json SHA256=1ad7b72f368bdf5060fb352b5e78f6b06b8b36e42757fcdf49a10ed0ef0af2。
- 最新完整预算测量为577,033,673字节，measurementComplete=true、status=continue，低于1,610,612,736停止线。`py_compile`曾生成三个明确自有`.pyc`，合计110,841字节；一次精确删除被执行层`blocked by policy`拒绝，实际删除0，不换工具或拆分绕过，后续不再运行会生成`.pyc`的编译命令。它们不是生产源码，也不阻塞继续开发；旧归档和运行根均未恢复。
- 本节关闭“正式VM入口没有强介质接线”的源码/离线合同缺口，不代表ISO、VM、guest OS、systemd或真实Agent任务现场通过。下一主线先整合、Gate、选择性版本提交，再在保留系统边界内推进本机实际运行；不再因现场尚未执行而停止所有源码工作。repository/local contract passed; live production acceptance pending。

## 3. 具体最小本地运行候选 L1（R9/R10最小组件步骤已执行，正式bootstrap已实现，现场运行设施仍未执行）

**推荐一台本机 Linux 隔离运行虚拟机，而不是云平台/Kubernetes集群；Windows继续作为用户入口与现有SQL候选宿主。** VM内API/Worker采用分身份、分网络命名空间的systemd服务；只保留一个专用rootless沙箱Docker daemon，collector为独立服务。此为待适配核验的具体方案，不是已有一键部署脚本。虚拟机启用/创建必须另获批准，不声称原生Windows双进程已可直接上线，也不通过更换平台给历史Windows TLS问题洗绿。

**方案复核修正：** 本轮初稿曾考虑管理daemon与沙箱daemon同VM并存；Docker官方dockerd参考将同宿主多daemon标为experimental，故不采纳为首发建议。不能为节省资源把沙箱控制权限与承载API密钥的管理daemon混用。改用系统服务并不免除原安全目标；rootless/命名空间/权限映射须先通过下列真实核验，失败则保持冻结，不自动退回rootful、privileged或Host执行。

### 3.1 进程、数据和网络

| 组件 | 本机候选接线 | 必须保持/待验证 |
| --- | --- | --- |
| Windows入口 | 本机浏览器/客户端→仅loopback的受限转发→VM内API；拟议宿主端口18080（API）/18443（operator），不是现已监听的端口 | 不开放公网或LAN；转发/防火墙均未创建；API credential与operator mTLS不可关闭，宿主TLS终止/回环威胁模型须在配置批准前确定 |
| API与Worker | 同一VM内coding-agent-api/worker两个独立systemd服务，分别用非root专用身份及预建网络命名空间；同一批准构建版本分别 AgentHost__Role=Api、Worker，ASPNETCORE_ENVIRONMENT=Production | 两个角色内部都保持8080/8081；operator为8443。Program与AgentOperatorListenerSecurity默认ListenAnyIP，原生Windows同一网络空间并排启动会争用固定端口；不靠ASPNETCORE_URLS覆盖或改合同绕开。Worker和管理端口不映射到LAN |
| SQL | 现有Windows MSSQLSERVER单次metadata已确认16.0.1200.5 / Express Edition (64-bit)；能否承载独立CodingAgentLocal仍需适配与预算核验，不建库、不复用CRM身份 | jobs/events/conversations/journal/lease/fence/ledger仍SQL Server；API/Worker/command-approval/submission-admission/migration至少五个独立主体按第3.3.1节分权；Encrypt、TrustServerCertificate=False、固定AppName/连接池/timeout等原合同保留；版本/edition已知，生产适用性、兼容性、独立备份与资源隔离未确认 |
| 执行面 | VM内唯一专用rootless sandbox Docker daemon，独立sandboxd身份，不承载API/Worker/collector；Worker仅用明确TLS端点、固定daemon/证书pin；不挂原始docker.sock，不用DinD/privileged | 只给sandbox挂批准的任务工作区/受限cache，不挂F盘、用户/CRM、API凭据或私钥；daemon OS身份无权读控制面secret。Worker与daemon看到同一规范Linux工作区；映射UID/ACL、锁、rename及回收必须真验证，不用chmod777补通 |
| 任务隔离 | 延续镜像digest固定、非root容器用户、只读root、network=none、capability/verb/路径白名单和审批；预恢复依赖也按原网络策略 | daemon控制能力仍视为高权限，不向sandbox暴露TLS私钥/2376；必须cgroup v2+systemd且cpu/memory/pids控制器实际委派并生效，拒绝资源限制被忽略。单VM仍共享内核，不冒充多租户强隔离或已通过边界测试 |
| 签名与身份 | 使用仓库已支持的 DeveloperReceiptAuthentication.Provider=local-pem、固定公钥trust bundle与signed source/deployment binding；API使用现有scoped credentials | 不需要Azure Key Vault或云OIDC才能选local-pem；这与OCI发布签名不同。仍需批准的密钥路径/ACL/轮换，不创建密钥，不写入git或聊天，不伪造expected摘要 |
| 可观测性 | VM内本地OTLP collector及有界日志/指标存储，API/Worker→collector仍要求mTLS；本机运维可读health/ready、事件与告警 | 不关闭RequireExporterInProduction/RequireMutualTlsInProduction。operator固定DNS SAN coding-agent-operator.coding-agent-system.svc须在本机受控解析与证书上真实成立；当前未改hosts/DNS/证书 |
| 模型调用 | Agent在本机运行；模型调用沿用现有OpenAI配置接口，endpoint/model由已有受保护配置记录提供，不读出secret | “本地部署”不自动等于已要求本地GPU推理，也不授权新云资源；没有真实调用/费用。真实provider授权、预算、取消、429/5xx及脱敏仍必须验收 |

候选服务配置差异必须先审批：API/Worker以系统service的User隔离、NetworkNamespacePath分别指向/run/netns/agent-api与/run/netns/agent-worker；命名空间缺失则启动失败，不降级共享网络。拟用NoNewPrivileges、空capability集合、ProtectSystem与限定ReadWritePaths；不把仅PrivateNetwork=true当成已配置SQL/模型/collector路由。网络准备、DNS、secret ACL及sandboxd的subuid/subgid和cgroup授权均属待批系统配置。Docker数据根用VM本地文件系统，不用NFS；先证明daemon读不到API/worker私钥、映射后的sandbox非root用户可处理批准工作区、CPU/内存/PID硬限额真生效，再允许提交Open。

不创建第二份Agent源码checkout、worktree或版本备份。未来经批准部署只传同一候选SHA的运行制品；任务工作区是受控执行所必需的数据，需独立批准来源与预算，不能把目前“禁止复制源码”当作已解除。原生Windows服务化作为后续适配项，不在本轮偷偷改端口/TLS/路径合同。

### 3.2 资源建议与准入阈值

这是根据现有配置形成的**起步预算估算，不是性能/SLA证据或供应商最低规格**：

- VM起步4 vCPU、8 GiB RAM；初次受控任务拟将 MaxConcurrentJobs 从当前2配置为1，仍需配置授权。单sandbox保留现有2 CPU、2 GiB内存、256 PIDs、512 MiB tmpfs限制；不是放松安全阈值。
- SQL优先使用经核验的现有实例，不自动安装第二套，也不改共享SQL max server memory。Agent数据库/backup容量和恢复目标须单独定额，不挤占CRM。
- VM磁盘建议24 GiB容量、另预留最多4 GiB本地运行制品/日志预算；禁止自动checkpoint/镜像备份堆积，卷剩余空间至少保留12 GiB作为起步准入阈值，容量门禁必须在实施前落地验证。上述为新运行预算提案，不是当前获准占用。
- 2.10的9.61/13.24GiB为历史内存采样；2.21当前瞬时物理RAM空闲19,441,516,544字节，高于8GiB VM加4GiB宿主余量的12GiB起步阈值。但尚未分配/启动，不能关闭容量/负载验收；实际分配前重测，不停止用户/CRM进程来凑预算。
- 唯一建议运行根仍为 F:/kakou-agent-runtime；**本轮没有创建，也没有获得新根许可**。旧28GiB仅计24GiB虚拟磁盘和4GiB制品，漏计安装介质/VM状态/元数据，不能沿用为完整运行预算。3.3.3现给出44GiB峰值规划及40GiB预停止线；是待批准保守估算，不是平台保证/已配置硬配额/自动扩容许可。不把旧归档迁入其中，不绕过归档10GB或2GiB工作根规则。
- 第2.10节SLAT/固件/VM monitor/DEP及当时组件Disabled/vmms未发现是历史基线；第2.15/2.16节已实际启用并核验重启后HypervisorPresent=true、vmms Running、七项Enabled。宿主启动前置已通过，VM/网络/资源负载仍未验收。Microsoft Hyper-V官方硬件要求页已只读获取（HTTP200，55766字节，SHA256=e01543b0fd1ea29280929fb92ab9a97e33e487351b0725bc3495efe9c1673cee）；其中Windows 11 Pro适用不等于本机SLAT/组件/容量已验收。参考入口：https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/host-hardware-requirements 。首轮Docker请求未得到正文；收口复核已获取Docker官方dockerd参考（HTTP200，663884字节，SHA256=965b899ce83f6acfb8c6c80ff2c05a8a1188d7843e04e6d1ee22f36d51dfc13a），据此排除同宿主多daemon首发建议。
- 一手支持性参考（2026-09-18读取，只证明机制文档，不证明本机适配通过）：https://docs.docker.com/reference/cli/dockerd/ 的Run multiple daemons；https://docs.docker.com/engine/security/rootless/ 及 https://docs.docker.com/engine/security/rootless/tips/ 的TLS端点/资源限制；systemd官方源 https://raw.githubusercontent.com/systemd/systemd/main/man/systemd.exec.xml 的NetworkNamespacePath。rootless的CPU/内存/PID限制需要cgroup v2/systemd及控制器委派，不能以默认支持作假设；未执行文档中的任何安装/修改/删除命令。

### 3.3 实施顺序（只读metadata已执行，其余配置/部署未实施）

1. 固定SQL metadata/认证/TCP只读事实保留原观察时间，不重复查询。组件/启动已通过；R13已补齐Default Switch宿主管理接口及当前地址（2.18/3.3.2），该事实子项关闭，不再申请同一UAC。当前172.19.208.1/20不是获准的固定SQL接线，不直接启用全接口TCP、改网络、重启SQL或创建VM。L1双角色服务源码/离线合同已在2.19完成，2.20另以真实.NET框架复现并修复控制台webroot接线；不再把它们列为未完成。下一项按3.3.2接入实际Linux设施及私有配置，不重复静态清单、不执行未批准安装或更改workflow。
2. 已完成组件/用户重启不再索取重复授权；受限虚拟网络、VM与运行根仍须另行给出精确方案并获准；不把WSL/Docker Desktop安装列为隐藏步骤。虚拟化层适配与资源验证失败则停，不自动换产品或启用云。
3. 给出API/Worker/SQL/collector/daemon全部精确配置差异、本机DNS/端口/ACL方案及所需证书动作，逐项获准；现有代码默认Production文件是需填写的fail-closed模板，不是可直接启动的完整配置。
4. 在批准环境运行原锁定依赖恢复、构建、完整.NET/Python与真实SQL/Docker验收；原workflow保持不动。本地执行迁移矩阵必须先审阅，禁止把九个静态脚本当全套或扩大排除。
5. 先在批准位置建立专库/独立主体，再由独立migration身份运行同SHA的schema；schema本身不建库/登录。启API/Worker/collector时保持Frozen，完成运行验证后仅由独立submission-admission operator以带变更单/操作者摘要的CAS切Open；不得误用command-approval身份或自动开放。
6. 只对获准的小型验收项目跑一次真实模型任务：提交→审批→隔离改动→build/test→受控提交；再验证拒绝/取消、重启恢复、重复幂等、租约/fence、故障与备份恢复。达到第4节全部本地接受项才可签收；失败记录真实身份与原始结果，不转成模拟通过。

### 3.3.1 本地SQL配置差异已定点核对（源码/配置合同，不是现场已建成）

**纠正原方案的身份遗漏：至少五个独立主体，不是“四角色”就足够。** 下表名称是拟议专用主体，不代表现有login/user；API与Worker虽同属runtime角色，仍须独立身份/凭据。数据库角色令牌只允许列出的角色，不用db_owner、额外角色或共享CRM登录补通：

| 主体候选 | 用途及权限合同 | 凭据投放边界 |
| --- | --- | --- |
| coding_agent_local_api | API的ConnectionStrings:CodingAgent；数据库角色public + coding_agent_runtime；Application Name=CodingAgent.Api | 仅API服务 |
| coding_agent_local_worker | Worker的ConnectionStrings:CodingAgent；数据库角色public + coding_agent_runtime；Application Name=CodingAgent.Worker | 仅Worker服务 |
| coding_agent_local_command_approval | API的ConnectionStrings:CodingAgentCommandApprovalOperator；public + coding_agent_command_approval_operator；Application Name=CodingAgent.CommandApprovalOperator | 仅API命令审批通路，不能替代提交准入operator |
| coding_agent_local_submission | coding_agent_submission_operator；只执行agent.SetAgentSubmissionAdmissionMode，不直接读写control/audit | 独立按需运维进程，不挂入API/Worker |
| coding_agent_local_migration | 仅实施已审阅的schema/migration；建库/建login/user是另列的管理员动作，不假装由schema自动完成 | 一次性迁移通路，不交给常驻服务或日常operator |

依据：F:/kakou/src/CodingAgent.Api/Journal/SqlServerRuntimePermissionValidator.cs 与 F:/kakou/src/CodingAgent.Api/CommandApprovals/SqlServerCommandApprovalOperatorPermissionValidator.cs 的精确角色令牌校验；SQL Server非Azure支持分支的服务器角色令牌应仅public。F:/kakou/docs/sql-server-schema.sql:25–28允许EngineEdition=4，:11518起定义既有角色，但不创建数据库/login/user。该源码兼容性不是Express容量、权限、TLS或运行验收通过。command_approval_security_admin、llm_token_ledger_auditor、llm_token_reservation_operator、commit_retention_operator/auditor在对应绑定/轮换、审计/恢复操作时仍须独立按需身份；首次流程若需要这些操作，必须先补相应主体，不能把“至少五个”解释成已覆盖全部运维权限或把它们混入runtime。

**可复测的连接参数方案：** API/Worker及command-approval分别配置，当前三个profile只使用保留的假主机名和测试密码，未创建真实秘密。部署时必须替换为已确认的SQL DNS及固定TCP端口；14330只是内存测试占位值，不是实际端点或部署要求。第2.9节已读到当前IPAll保存1433但TCP禁用；优先评估该现存端口与批准接口，不把保存值写成监听/空闲/连通证明，也不为测试占位数值重配共享实例。共同参数如下，追加上表对应Application Name以及已批准的认证材料：

```text
Server=tcp:<approved-sql-dns>,<approved-fixed-port>;Database=CodingAgentLocal;
Encrypt=True;TrustServerCertificate=False;Connect Timeout=5;Connect Retry Count=0;
MultiSubnetFailover=True;ApplicationIntent=ReadWrite;Pooling=True;
Min Pool Size=0;Max Pool Size=16;Load Balance Timeout=300;
Multiple Active Result Sets=False;Enlist=False;Persist Security Info=False;
```

- 上述是单行连接字符串的展示换行，不是可直接部署的密钥文件。Max Pool Size=16按每个连接池计算，不是整个实例的连接总额；Connect Timeout=5是建连超时，不替代现有命令/事务预算。禁止用先前metadata的lpc连接代替此TCP运行方案。
- F:/kakou/src/CodingAgent.Api/Configuration/SqlServerConnectionStringProductionPolicy.cs:94–97已要求显式Server/Database；不新增重复验证。既有策略要求显式关键字拼写，不能把模板交给SqlConnectionStringBuilder重序列化后假定仍满足该合同。本轮仅修正新增测试模板的拼写，没修改生产验证器、共享测试helper或任何原断言。
- MultiSubnetFailover=True保留。Microsoft当前英文SqlClient一手文档说明单IP TCP目标可使用此设置；不按旧的本地化片段制造“单机模式必须关闭”的缺陷。2026-09-18定点读取HTTP200、59697字节、SHA256=ff4575afc7484dcea1be3ce833e54b29d7c3e54373b724d9a2b5aa52894bc7f4；参考：https://learn.microsoft.com/en-us/sql/connect/ado-net/sql/sqlclient-support-high-availability-disaster-recovery?view=sql-server-ver17 。文档不证明本机TCP/证书连通，也不提供HA能力。
- 第2.9节已经确认实例支持SQL登录认证，无需改变现有混合认证模式或引入Kerberos；专用login/user仍未创建、未验证，不使用共享CRM身份补通。TCP/TLS DNS匹配/信任仍未验收，禁止TrustServerCertificate=True、lpc替代生产TCP或更改证书/PFX/store绕过。
- 专库起步容量提案为data初始128MiB/上限1GiB、log初始64MiB/上限512MiB、各64MiB增量；这是待SQL管理员核对位置/可用空间/负载后的新配置预算，不是已分配空间或性能承诺，不包含在2GiB构建目录授权内。专用备份位置/保留与M4恢复阈值须单独批准，不改共享SQL内存/CRM库、不把备份落入当前构建输出。本轮没有新建SQL文件或目录。

**首次开闸顺序不能省略：** schema在目标库创建agent schema及角色/对象，初始ControlId=1、Mode=Frozen、Version=1；bootstrap全零摘要只标识初始化。migration不能自动Open。依赖/健康/权限/恢复条件验证完成后，通过独立审计只读路径取得当前version，再由submission主体执行F:/kakou/docs/submission-admission-control.md:87–94的CAS过程（ExpectedVersion、NewMode、ChangeTicketSha256、ActorSha256）；保存前后版本/UTC/变更依据。不得给submission主体补SELECT、硬编码认为version仍为1、复用命令审批密钥或伪造摘要。

### 3.3.2 Hyper-V组件/启动与当前管理接口事实已收口（不再待同项UAC）

| 项目 | 当前证据 | 下一动作/边界 |
| --- | --- | --- |
| 组件及启动前置 | 七项Enabled，用户重启11:19:38.500，HypervisorPresent=true、vmms Running/Auto | 子项已关闭，不再请求重启或组件启用 |
| 管理接口身份 | 2.18实测Default Switch对应vEthernet (Default Switch)，MAC与Hyper-V记录相同，Virtual=true，ifIndex25及非空GUID；正式修复函数非提权实测通过 | 子项已关闭，不再以未知映射/只读UAC权限暂停；旧Win32零匹配仍保留历史 |
| 当前地址 | 11:58同一接口IPv4=172.19.208.1/20、IPv6 link-local两条；读取无修改 | 不是静态分配/跨重启稳定性或VM连通验收；不直接据此配置SQL/防火墙 |
| Chrome及既有数据 | 保留重启前快照，重启后未访问注册表；用户/CRM未改 | 不清理或重新检查Chrome记录，不把旧快照当当前状态 |
| 运行设施 | 仍为L1候选，尚无VM/VHD/新运行根、专库/身份/证书或真实模型任务 | 继续源码部署描述及精确整体实施差异；不把R13泛化成无限系统/删除授权 |

正式探针单次路径为精确NetAdapter别名加Hyper-V MAC联合校验，不保留“Win32失败就自动换工具”的fallback。0/多匹配、别名/MAC/索引/GUID不符、真实拒绝或超界均停，不选第一项、不扩查用户网卡；主调用仍受45秒截止/32KiB输出界限。加载源码不执行查询；只需核验已记录管理接口时使用正式Resolve函数、普通令牌和明确的原始观察身份，不再次索取管理员UAC或将旧证据当永久身份。

**该源码子项已交付：** 第2.19节双角色service及56项源码回归已完成；第2.20节修复控制台webroot接线，同一2项真实.NET框架测试RED→GREEN及受影响62项源码回归通过。仍不是Linux systemd/完整Agent运行证据，不重复探针/静态清单。**下一单一关键交付项：** 将这些同hash服务接到获准的Linux运行设施与完整role-specific生产配置，首先运行systemd-analyze verify并验证缺namespace/credential确实失败、两namespace inode互异；随后才进行ready及受控.NET任务。当前宿主没有已验收可用的该Linux/systemd设施，未执行这些命令。所缺是第3.2的有限VM/当前运行存储及网络接线实施边界（非又一次管理网卡UAC）；提交一份精确整体差异，不把创建28GiB运行根/安装软件/证书/SQL写入捆绑进已批准2GiB源码构建根，不擅自实施或新建输出根。服务源码内已列定目录、身份、端口与资源限制，私有完整JSON、DNS/TLS和SQL状态按第3.1/3.3.1逐一接线；配置许可与真实模型/演练窗口不能靠静态56项代替。Linux环境及所需私有配置具备后预计30–60分钟首轮语法/启动归属，真实任务工时另见M2；M0整体/M2仍PENDING。

### 3.3.3 下一单一现场批次：一台本机Linux VM到真实systemd语法验收（正式入口已实现，现场未执行）

**不是重复申请R13只读UAC，也不是要求选择平台。** 常规开发与同根验证由R14持续授权；本批描述未执行的运行根、VM/VHD与guest安装边界。正式bootstrap及强介质门禁已在2.28完成离线合同验证，现场证据仍必须来自实际执行，不能以源码通过替代。

**范围与预算：** 仅 F:/kakou-agent-runtime，一个Generation 2 VM `CodingAgentLocal`，4 vCPU、固定8GiB RAM、一块最大虚拟容量24GiB的动态VHDX；仅接已有Default Switch。无物理磁盘直通、宿主目录共享、新switch/NAT/端口转发/主机防火墙修改；禁止自动checkpoint、自动启动及自动保存状态，宿主关机时guest正常shutdown。安装期间guest只获取Ubuntu/.NET官方软件，不探测用户/CRM。Windows/Chrome/共享SQL/证书存储不改，宿主不自动重启。

| 唯一运行根下角色 | 峰值预算（GiB） | 约束 |
| --- | ---: | --- |
| disks | 25 | 一块24GiB虚拟容量VHDX及容器格式余量；不扩盘、不建第二块盘 |
| vm | 9 | 配置/运行状态/VMGS/VMRS等保守预留；不是已测最大值，实际增长须量测，不自动checkpoint/Save |
| media | 4 | 仅4,080,486,400字节官方原版ISO和小元数据；不重打包ISO、不留多版本 |
| state | 4 | 当前安装/验证记录及必要当前制品；不承诺足够后续独立builder/registry/SQL备份 |
| 未分配余量 | 2 | 不主动使用；非扩容授权 |
| 合计 | 44 | 47,244,640,256字节规划上限；40GiB（42,949,672,960字节）预停止线 |

实施前要求F卷空闲不少于44GiB预算+12GiB宿主余量，RAM空闲不少于12GiB。根/VM/目标文件若已存在或有reparse/身份不符则停止，不覆盖/接管/删目录。44GiB不是立即分配量，也不是Windows已强制执行的目录配额；写入步骤前后测量，下载有固定长度/摘要门禁，VM启动前后核实运行态实际占用。达到40GiB即停止新增工作并正常关闭本VM；不能安全控制增长则保持关闭并报告，不用删除/强断电/自动扩容补救。不会把2GiB构建根当ISO暂存区；归档上限保持不变。

**有顺序的实施动作与验收：**

1. 获本批明确批准后，先复核2.23准入/目标不存在，再创建唯一根的四个私有角色目录；普通身份通过2.26`prepare_ubuntu_media()`执行首次介质准备，固定原版4,080,486,400字节ISO及2.21签名绑定SHA256。2.22内容门禁、2.24独占句柄/flush/回读/不覆盖提升、2.25 ACL和2.26首次准备阶段总量/角色/caller-free守卫已在源码接线；175项回归为内存/注入合同，并非下载或运行根现场准入。**不接受其他已有文件/VM/状态；不能将本介质专用profile当整个VM生命周期预算已完成。** 出错保留单个部分/最终文件，不挂载、不启动、不重下、不默换版本；现有F:/kakou/artifacts/current/tmp因dacl_not_protected实测拒绝，不擅改ACL或利用其2GiB额度暂存ISO。本批实际private root建立与正例、ISO下载、VM启动前后的完整运行态预算控制仍待执行/验证。
2. 使用现有Hyper-V模块，在本批一次正常UAC内只创建/设置这个VM，固定所有VM/VHD/snapshot/smart-paging路径到该根。正式入口 F:/kakou/tools/ci/Initialize-LocalCodingAgentVm.ps1 已实现并通过PowerShell 7/5.1各28项离线合同，强制在任何Hyper-V观察/变更前验证2.28固定receipt；下列参数继续作为该入口的冻结VM配置说明，**不是现场已执行证据**：

   ```powershell
   $r = 'F:\kakou-agent-runtime'
   $vm = New-VM -Name 'CodingAgentLocal' -Generation 2 -MemoryStartupBytes 8GB `
       -NewVHDPath "$r\disks\agent.vhdx" -NewVHDSizeBytes 24GB `
       -Path "$r\vm" -SwitchName 'Default Switch'
   Set-VM -VM $vm -ProcessorCount 4 -StaticMemory -AutomaticStartAction Nothing `
       -AutomaticStopAction ShutDown -AutomaticCheckpointsEnabled $false `
       -CheckpointType Disabled -SnapshotFileLocation "$r\vm" -SmartPagingFilePath "$r\vm"
   $dvd = Add-VMDvdDrive -VM $vm -Path "$r\media\ubuntu-24.04.5-live-server-amd64.iso" -Passthru
   Set-VMFirmware -VM $vm -EnableSecureBoot On `
       -SecureBootTemplate MicrosoftUEFICertificateAuthority -FirstBootDevice $dvd
   Start-VM -VM $vm
   ```

   Secure Boot保持启用，Linux模板仅限新guest UEFI；不等于Windows证书存储修改。不执行Set-VMHost、不改变全局默认路径/已有VM。配置失败就保留本VM关闭状态，不自动删除回滚。
3. 安装使用已存在的VMConnect与未改动的官方ISO，目标只允许本批新建的24GiB空VHD；采用可见、有人值守的Ubuntu Server最小安装，不自动分区宿主/共享盘、不安装额外server role。账户/登录材料只在本地安全交互中设置，不进入聊天、源码或证据。当前没有已验证无人值守seed/控制台自动化：不能把计划写成全自动完成，也不盲输安装确认；如需用户现场操作，仅针对这个已准备好的安装界面给出精确动作，不再问部署平台。Canonical官方autoinstall文档亦说明默认会要求破坏性安装确认，本批不通过修改原版介质或跳过确认来回避该边界。
4. 在这台专用guest内安装固定.NET SDK **10.0.400**及对应runtime（核验为10.0.11）；只从官方来源取得固定Linux x64包，验证官方release metadata的版本/架构/摘要后安装。先解析/验证包元数据，不因版本不可用改用latest/roll-forward或修改宿主global.json/锁文件；将guest的/usr/bin/dotnet接到该固定安装。仅在guest内安装所需基础软件，不装Windows软件，不在本批安装Docker/collector或生产TLS私有材料。
5. 从当前同hash部署资产仅交付两份service文件到guest的暂存位置（不是复制源码checkout/工作树），执行实际`dotnet --info`、`systemd --version`、`systemd-analyze verify`；记录版本、命令、exit及unit hash，遇到未知指令/不存在执行文件即失败，不剔除指令。此批**不enable/start Agent服务**、不以Running VM当ready。不越过SQL/凭据/namespace等下一阶段边界去试启服务；缺namespace/credential拒绝与运行身份/ACL检查仍待必要前提齐全后按3.3.2执行。

**现场执行边界：** R14允许MAIN继续代码、测试、构建与非破坏性本机验证，不再为这些常规步骤索权；本轮整合不自动创建44GiB运行根、不下载ISO、不创建/启动VM或安装guest。后续进入该现场批次时仍严格限定为上述单一根/单一VM/固定预算和正常UAC，不扩展到SQL建库/身份/重启、PFX/证书存储、删除、模型计费、正式发布、workflow更改或其他根。预计1–2小时完成首轮OS/SDK/systemd归属（网络/交互/版本可用性有不确定性），不是正式Agent交付ETA；在此之前继续完成可验证的源码整合和版本管理，不再停工。

### 3.4 本机制品验收差异：M3精确提案（未批准、未实施）

本次限定核对e16c295源码，未重做助手清单，也未运行打包/签名/发布。结论：**可规划本机原生服务包，但现有云镜像发布证明不能直接套用；发布信任适配是尚未关闭的必要项，不是要求用户恢复Actions计费。**

已核对的直接依据：

- F:/kakou/Dockerfile:45–81的publish是framework-dependent输出；105–115还装入Docker CLI、四个预检工具（source identity、result、cleanup、Replay）、Replay manifest、SQL schema和operator TLS脚本，运行层另有ASP.NET runtime/Git/系统依赖。仅复制CodingAgent.Api.dll或/out，不能视为等价运行包。此处读取脚本清单，不授权执行任何TLS/证书操作。
- F:/kakou/.github/workflows/release-image.yml:611、877、1306、1394、1465–1482、1556分别约束无缓存独立重构建digest相等、漏洞扫描、SBOM、来源验真、签名身份和最后promotion。1428/1445明确deny-self-hosted-runners，签名issuer为GitHub Actions、identity为精确release workflow/ref。不能把本机进程伪装成GitHub job，不能删这些参数，不能用本地验签结果改写外部CI状态。
- F:/kakou/src/CodingAgent.Application/ActionJournal/AgentWriterArtifactIdentityCalculator.cs:20–65已有部署文件树身份；拒绝symlink/reparse及漂移，但该哈希不认证发布者、不证明审批/漏洞扫描。它可继续用于原生目录的writer/Replay核对，**不代替发布签名、OCI digest或现有业务receipt**，无需改变Replay tuple。

建议新增明确命名的独立本地验收profile local-native-v1；此名字只是提案，不存在已交付入口。现有release-image.yml及其Gate保持原样、适用时仍执行。以下全部是实施前必须批准的差异和验收要求：

| 边界 | 本机最小实现提案与拒绝条件 |
| --- | --- |
| 应用运行包 | 同一冻结源SHA、锁文件、SDK和明确Linux/架构生成API/Worker共用的只读应用树，另带四预检工具、Replay manifest和schema。framework-dependent包须绑定已安装ASP.NET runtime、Git、Docker CLI及OS依赖的精确版本/内容身份与SBOM；不能把容器base-image digest当成宿主运行时已核验。服务单元、环境/端口、身份及文件ACL也纳入审批清单，secret内容不入包/git。 |
| 沙箱分发 | 保留Dockerfile.sandbox、精确name@sha256及PullPolicy=never，不以裸SDK镜像、可变tag或仅image ID替代。不要假设docker load后必然保留所需RepoDigest；必须在目标daemon独立解析同一canonical digest并执行mandatory lifecycle。若没有已受信的可用分发点，候选为同VM独立非root身份的内部TLS registry服务（仅builder/daemon可达，不在sandbox daemon内托管、不向LAN/任务开放），而非GHCR或第二个Docker daemon；实现、TLS/DNS/端口/预算均另批。 |
| 构建与扫描 | 保留两次隔离、无缓存构建及确定性输出比较；本机两个目录不是已证明的隔离builder。执行fresh locked restore与NuGet true/all/low直接/传递审计，保留原完整适用测试/真实SQL与Docker、扫描/许可证及SBOM要求。现有Trivy HIGH,CRITICAL/exit1/ignore-unfixed策略及未修复项原始报告不得静默改写；原生运行依赖与沙箱必须分别覆盖，缓存审计不能顶替fresh输入。 |
| 本地证据封装 | 提议独立schema coding-agent-local-release/v1，绑定source SHA、change ID、目标OS/架构、release序号/有效期、工具身份、规范成员路径/长度/SHA256、writer树身份、sandbox OCI digest、两次build结果、全部适用Gate的状态/证据摘要和批准的回滚目标。缺项、未知/重复字段、路径穿越/链接、散列漂移、过期或未获准的序号一律拒绝；不得伪造GitHub run/attempt或将其现有custody manifest当本地格式使用。 |
| 发布者与独立验真 | 提议本地受保护发布公钥锚定的签名bundle，签名身份与业务receipt signer分离；期望公钥/验证器摘要必须从独立批准记录取得，不能从候选包自举。候选工作区/构建身份无权修改独立验真工具、信任记录或签名材料。使用cosign等工具需固定版本/二进制来源，并逐项保留签名与时间/透明日志证据核验；不得增加insecure-ignore类参数使离线材料通过。缺少所需bundle/trust/proof就拒绝，任何密钥使用、外网签名/透明日志提交另行授权。 |
| 安装与回滚 | 验真通过后才进入批准的不可变版本槽，freeze/drain和Replay/SQL迁移准入仍适用；失败不启动Open。运行用户不能改制品/信任材料，回滚也必须重新验真且通过原数据/Replay兼容合同。没有此链条前，commit/push或启动成功都不构成本地制品接受。 |

新增registry、两个隔离builder及证据所需空间尚未测得；第3.2/3.3.3节44GiB是新增介质/VM状态余量后的当前运行预算提案，**仍没有证明包含独立构建缓存/分发副本**。不能自动扩容、另建输出根或利用版本槽绕过归档10GB。正式配置申请必须给出逐目录预算及可用空间证据；只复用当前checkout/工具，任何候选制品输出位置须先批准，不生成源码副本。

**最小变更授权草案（尚未请求执行）：** 允许MAIN仅在仓库新增独立local-native-v1验收入口、schema与冻结负例/正例测试；保留所有既有workflow、发布Gate、默认拒绝与Replay合同，不执行build/publish/install/sign或修改本机配置。入口的严格绑定、独立信任、负例拒绝及原合同回归先由本地测试证明，再单独申请受保护验真环境/公钥记录与实机试跑。该授权不能扩大为放行无签名包、跳过旧失败或自动接受现有缓存。当前没有收到这项批准，**不开始实现替代发布链**；第7节固定SQL元数据检查现已一次完成；下一步围绕已有实例事实与受控.NET任务形成必要配置差异，不重复询问部署平台或扩大云发布建设。

核对记录：Dockerfile SHA256=f5f9f131aca9479e1247b192e262121c56487f42c1f38f4822e3d7794e468431；release-image.yml=9d9df8479af0833c45a8791b9e07430604e261f182cc6f5899a4bc7afe4d7064；writer身份实现=48b4dc05a8af6aeee248a5024502f5d9f61b9971b76acb8fa0da5efa133e9ec0。读取官方.NET deployment说明和仓库现用cosign v3.1.3的sign-blob/verify-blob文档仅证明工具机制，不证明本机信任链成立；HTTP200，文档SHA256依次为3ad80a94270d4c4455dee24969a840bac042aabf7b8bae3241c18876b4d71cdd、f9da9619db8e310a6ce890311537e4952bbacea86e43cdf0f7005c080e16dd52、8cbce9529bb345eceb73867765907d6dda34e1f6b2ffd599e90fd4aa9e277ab7。官方入口：https://learn.microsoft.com/en-us/dotnet/core/deploying/ ，https://raw.githubusercontent.com/sigstore/cosign/v3.1.3/doc/cosign_sign-blob.md ，https://raw.githubusercontent.com/sigstore/cosign/v3.1.3/doc/cosign_verify-blob.md 。

## 4. 原验收要求逐项映射（不削弱安全目标）

| 原要求/平台 | 本机首发适用性与关闭证据 | 当前状态/责任 |
| --- | --- | --- |
| GitHub源码版本管理 | 必需：显式文件提交、正常push、独立远端SHA回读；不需要云部署/容器release来存源码 | 最近一次成功独立核验的远端基线为1640ae6c0886d7776a9af93db3a8d52a013496aa。上轮计划提交992fd15b1fd326b83d064272f947c89bc72fde07的push exit128（Recv failure: Connection was reset）；2026-09-18T10:13:25.468470Z至10:13:46.588016Z一次独立ls-remote也exit128，提示github.com:443无法连接。当前远端UNVERIFIED，不能声称已推送或断言远端仍是旧SHA；不把传输失败归因于Actions账单。MAIN保留本地提交，不改代理/凭据/分支保护、不连续重试；网络状态恢复后再正常push+独立回读，本地只读主线不受此通用阻塞 |
| GitHub Actions/托管CI | 保留支持能力及所有workflow；不是本地运行通用前置。托管CI若未运行，永远标UNVERIFIED，不能用本机日志声称Actions通过 | 历史计费问题仅阻塞托管CI支线；不再轮询，不要求先修账单才规划/验证本机 |
| 构建、完整回归与供应链审计 | 首发必需：fresh locked restore+direct/transitive audit、构建、现有适用完整.NET/Python、扫描/依赖许可证、真SQL/Docker；保持原断言和身份，不能以选定45/11108代替 | 第2.2/2.3节记录45配置检查、资源准入RED/GREEN、264/61及原11108选定回归与缓存audit；完整本地命令/前提矩阵仍须批准，不冒充全套或默改CI |
| 安全/身份/隔离 | 首发必需：API/operator分权、mTLS、signed bindings/receipt、规范路径、deny-by-default、命令审批、限额、secret隔离、容器真实边界和错误输入fail closed | PENDING；本轮纯配置检查通过不是边界渗透/权限接受 |
| SQL/持久化/故障恢复 | 首发必需：专库migration、最小角色、提交Frozen/Open CAS、jobs/events/lease/fence/idempotency/ledger、崩溃重启、独立备份恢复与拒绝越权 | PENDING；SQL服务Running不是验收。多节点HA不作为单机HA承诺，单机恢复/数据完整性绝不省略 |
| 模型真实调用 | 首发必需：获准provider/model完成真实任务；认证/TLS/预算/取消/429/5xx/坏响应/脱敏逐项验证，保留Replay | PENDING；需受保护配置记录位置，不索取聊天secret |
| 可观测性/运维 | 首发必需：本地collector真实mTLS、日志/指标/告警送达、就绪、冻结排空、进程重启、磁盘/资源压力、备份恢复与版本回滚 | PENDING；单机不能宣称节点HA或断电后无数据损失，需要真实恢复证据 |
| Azure/Key Vault | NOT-FIRST-DEPLOYMENT：本机选现有local-pem路径，不需Azure账号；Azure实现/测试/策略全部保留，未来启用必须真验收 | Azure现场仍未执行，不记passed；本地签名密钥与trust bundle轮换仍必需 |
| Kubernetes/CSI/CNI/HPA | NOT-FIRST-DEPLOYMENT：不为本机首次运行创建集群；其静态回归继续保留，不强加云集群验收 | Kubernetes现场未执行；本地卷权限/锁/网络隔离/重启恢复以本地真环境检查，不用N/A掩盖对应安全目标 |
| 云OIDC | NOT-FIRST-DEPLOYMENT：本机API/scoped credentials/operator mTLS与local-pem不依赖云token交换 | 保留云发布信任检查；不把API身份、worker receipt或未来OIDC验证相互替代 |
| GHCR/云发布 | NOT-FIRST-DEPLOYMENT：GitHub只存版本，不因push源码触发人工release/tag/image发布；本地运行制品仍要绑定源SHA与不可变摘要、审计与可回滚 | PENDING本地制品接受；release-image现有自动规则不关闭/改触发器，不伪造其结果 |
| Sigstore/云attestation | 当前云OIDC/GHCR发布链不属于首发；不是取消本地制品来源/摘要/签名要求。拟议本地受保护签收记录/独立验证如与现有接受合同不同，先明确差异并批准，未实现前不关闭供应链项 | 当前云签名未执行；本地制品签收方案仍PENDING，不能用git commit或local-pem业务receipt顶替OCI签名 |
| Windows历史20 TLS+8 skip | 历史失败、跳过与原身份不能消失；如部分代码在候选Linux运行面不承载，仍需明确平台归属/影响，不以换平台、纯解析或本地新绿灯证明修复 | 见第6节，权限限制未解除；此问题不再作为阻止所有本地计划/无副作用测试的理由 |
| 本地源码/归档 | 活动checkout保留，不新建版本副本；旧不留源码冲突待澄清。协调会话独占已知归档根的盘点/有限清理，范围见R4及B-STORAGE | 用户/协调者确认旧根不存在，回收字节未知；旧活动输出/证据不可用，不恢复。第2.5节常规SDK/共享包已定点核对；最小2GiB当前输出根已获准并使用，最新完整采样539.90MiB，见第2.10节；不是归档/运行设施或Windows组件变更新授权 |

## 5. 有限里程碑、责任与关闭条件

| ID/优先级 | 可交付结果与精确关闭条件 | 当前状态/下一动作/责任 | 条件工时与不确定性 |
| --- | --- | --- | --- |
| M0/P0 | 本机拓扑与资源/身份/存储配置可执行；不再待选云平台 | 整体PENDING；第2.8节profile/五主体LOCAL-PASSED、第2.9节SQL混合认证/TCP禁用回环为当时现场事实，非专库/身份/TLS验收。第2.15/2.16节组件/启动及2.18当前管理接口/地址事实均已关闭；正式解析实测通过，26项mock不冒充运行部署。2.19双角色systemd正式资产已交付；2.20控制台webroot实测修复及2项.NET/62项Python通过，不再请求相同UAC/重启；2.21已验介质清单签名与篡改拒绝（未下载ISO）；2.26完成首次介质准备事务及175项局部回归，非运行根/VM验收；下一单一动作按3.3.3的有限Linux实施批次，VM/SQL/证书等实施范围保留 | Linux环境及私有配置具备后30–60分钟首轮启动归属；真实任务另计 |
| M1a/P0 | 候选SHA完成保持原断言/身份的本地完整构建、测试、审计/扫描；真SQL/Docker零未解释skip | PENDING整体；第2.6/2.7节当前LOCAL-PASSED：Unit 12/Integration 19项目图locked restore/Release build、原32及受影响264/61、全23项目direct/transitive audit；32包含于264。45/11108与旧证据仍HISTORICAL，不能外推全套通过。资源准入修复受影响回归已收口；第2.8节完成29项SQL连接profile内存测试，第2.11节完成恢复顺序修复及2022项DeveloperSessionRunner原身份/新增回归，第2.12节新增真实文件工具组合2例及同路径9项回归（合计11）；第2.13节修复读取hash缺失，15新例/46受影响例/2022恢复例及Replay Gate通过，均仍非全套。M0的SQL认证/TCP现状已实查，虚拟化前提也已实查（第2.10节），第2.15/2.16节组件实施与重启后宿主启动均已实测通过，R13当前接口/地址已实读且正式Resolve函数实测通过；第2.18节26项仅为探针mock回归（包含此前11项），第2.19节56项仅为新部署源码合同（包含2项冻结复现），均非产品全套；第2.27节当前完整编排两类2104项已通过，预算诊断原28+新增8项通过，首次采样中止根因仍未复现/未关闭；历史局部测试不是系统变更后的完整回归，后续仍须按原身份/副作用边界验收；不重复绿灯/无差别盘点、不改workflow、不等账单恢复 | 完整回归需先复核受限副作用/原执行边界，时长待测，不从325/11108外推 |
| M1b/P0 | Windows历史20逐项原样复现与产品/环境归属，冻结RED最小修复同一GREEN；8个旧skip有原始身份/原因 | AUTH-BLOCKED仅受限PFX/store步骤，其他本地安全步骤继续；MAIN不换工具绕过 | 获准且环境就绪后30-60分钟首轮归属，修复未知 |
| M2/P0 | 本机真实Agent任务+审批/拒绝/取消/隔离build-test-提交，跨进程重启恢复及SQL一致性 | PENDING整体；第2.11节已验证失败→修复→签名回执→恢复的离线合同，并修复无效日志拒绝过晚；第2.12节补齐真实文件/哈希/检查点/签名组件组合与新目录恢复；第2.13节补齐模型从读取响应取得安全编辑hash的正常路径，冻结RED→GREEN；上述均不是实际隔离编译、真实模型或跨进程SQL验收。继续按第3节受控任务上线顺序，系统动作以第2.18/3.3.2节组件/启动/当前网络事实已关闭、2.19服务源码已交付、后续进入Linux现场配置及真实运行准备为当前检查点，不为此扩大云端范围 | 环境齐备后1-2工作日首次验收，缺陷另计 |
| M3/P0 | 本地不可变制品来源、审计、摘要、独立验真与回滚记录；不能以源码push替代 | PENDING；第3.4节已形成基于源码的精确差异/实现授权草案，尚未批准/实现/实机验真；不执行替代发布或删Gate | 方案批准/工具齐备后0.5-1日；签收与扫描工具条件待核实 |
| M4/P0 | 本机日志/指标/告警、资源负载、freeze/drain、重启/异常终止、独立备份恢复与回滚达到现有适用阈值 | PENDING；需要限定演练窗口，不操作用户/CRM、共享服务或用户文件 | 环境齐备后1-3工作日首次演练；不是HA承诺 |
| M5/P0存储 | 活动源码保留冲突有明确结论；归档<=10,000,000,000字节；仅清理可证明自有且废弃的临时产物，保护项完整；运行预算经批准 | 旧根已由用户删除，助手未删除或重建；不能再复用旧输出。2GiB当前工作目录已批准，第2.6/2.7节真实构建/回归/audit已完成，最新完整采样577,029,817字节/2533文件（第2.27量测，追加最终证据前；含1200字节专用GPG trustdb、100字节既有小夹具及44字节本次中止残留；无新输出根）；历史具体执行层限制不因此解除 | 此目录权限子项已关闭，不再索取重复授权；当前输出用于后续验收须保留，未宣布废弃目录；其他运行设施与活动源码旧要求冲突仍待处理，不捆绑恢复历史。协调者清理范围保持独立，不预报回收量 |

工时不含授权/资源等待，不能相加承诺发布日期。只有实际证据改变下一步才算进展，不靠重复查询、commit数或扩大测试数字。

## 6. 历史未闭合证据与限制（保留，不移作本地通用前置）

### B-CI：只影响GitHub托管CI支线

最后实际观察：SHA adebc5f8e63bb87139fcc7bebb7adf25787220ac，run35302973720/suite95610999384/attempt1，job105469294624；2026-09-18 UTC CLOSED4/4，九job全0steps（3失败/6跳过），注释为账户付款/限额。注释请求秒级时间未保留，不能拿远端ref时间代替。

2559420、c43e0bc、226658e及本计划后继的Actions状态未观察/未验证。**不把旧计费注释套用到新SHA，也不把修账单当本机交付通用前置。** 原一次账户请求只在未来需要托管CI时恢复；无修复通知/状态新事实不轮询。保留全部workflow、触发器与required checks；若现有分支规则影响git写入，按真实规则处理，不绕过。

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


### B-REPORTS：静态报告的适用边界

F:/kakou/docs/ASSIST_TEST_BASELINE.md 与 F:/kakou/docs/ASSIST_DEPLOYMENT_PREFLIGHT.md 是前一范围下的静态清单，不是执行证据。本次不改助手报告；其“首发拓扑未确认/云端前置”之类旧上下文以本计划2026-09-18新用户事实为准，原配置/命令副作用提示仍有效。

production-ci.yml SHA256=30e4fa9b301ecf1d43cf57442d03dc5323097d2764031a7617b003efa4db1894；九job均ubuntu-24.04，无Windows CI；无filter完整solution+mandatory SQL及四needs聚合Gate等原义保留。九项本地静态Gate不是全.NET/Python/Docker/CodeQL/制品验收。

### B-STORAGE与有限清理授权

**当前安全检查点：用户已删除归档并恢复开发。** 用户与协调者确认 F:/kakou-agent-generated-archive-20260902 不存在（协调者os.path.lexists=False）；MAIN不重复扫描、不恢复文件/缓存/历史轮次。此前九路径清单现为不可用历史依赖/证据索引，不再视作活动保留路径，不能由摘要推定原始结果可复核。

当前明确可用工具为 C:/Program Files/dotnet（含精确10.0.400 SDK）、C:/Users/wands/.nuget/packages（106个锁定包的有界核对见第2.5节）、C:/Users/wands/AppData/Local/Programs/Python/Python312、C:/Program Files/Git、C:/Users/wands/.cache/codex-runtimes/codex-primary-runtime，以及活动源码 F:/kakou。未在这些共享工具/依赖位置执行清理、安装或重建；仅为执行子进程排除继承PATH中的已删除归档项，不修改用户/系统PATH。

现已按用户明确授权创建 F:/kakou/artifacts/current 并完成本次构建/32回归；2GiB预算、1.5GiB停止线，最后完整逻辑大小194,877,381字节（第2.6节），不捆绑28GiB运行设施。用户清理的实际回收量未知，不沿用32.77GB/118GB旧数；本次助手删除仍为0。既有具体执行层拒绝不因目录消失而自动解除；目录消失不等于禁止全部源码开发；恢复后实际Goal曾回读active。当前关键路径及新的阻塞审计见第7节，不能用更多静态清单替代真实构建。

以下为此前交接事实，当前操作约束以R7及本安全检查点为准：

2026-09-18新增用户要求仅覆盖可证明由Agent生成且已不用的临时测试用例/项目/输出。协调会话为此次唯一清理执行者，先只读盘点既有根 F:/kakou-agent-generated-archive-20260902；用户交接称尚未删除，且在保留路径约定完成前不删除。MAIN仅核对已知依赖/证据引用、提供保留清单并维护本计划，不并行扫描、清理或新增扫描/备份根。用户已授权该限定范围，不能自行再加“全部删除逐命令另批”；但明确拒绝、执行限制、路径约定和逐项来源/用途核验不可绕过。

归档容量仍UNATTESTED，上限10,000,000,000字节；卷空闲不等于归档合规。正式回归测试、未闭环失败证据、活动输出/缓存/运行态、用户/CRM数据、来源不明文件和五个继承未跟踪文件均排除。五个文件为 F:/kakou/AGENTS.md、F:/kakou/docs/PARALLEL_COORDINATION.md、F:/kakou/tests/CodingAgent.IntegrationTests/DurableAgentJobManagerTests.LeaseDeadline.cs、F:/kakou/tools/experimental/otlp-http-worker/secure-http-worker.cjs、F:/kakou/tools/experimental/otlp-http-worker/test_control_frames.py，不混入提交或删除；活动checkout和两份助手报告亦保留。

**协调者补充交接（2026-09-18；以下盘点/执行限制是协调者回执，不是MAIN重新检查归档所得）：**

- F:/kakou/AGENTS.md第116行起由协调者明确追加有限清理规则；SHA256=932204cb6413bbdbba18ecf1d78c241ada3251d4b8e9149b7e601c727a05b8c1，MAIN已核对，不是未知漂移。两份助手报告与三份业务继承未跟踪文件未变，MAIN不改/暂存这些文件。
- 协调者仅只读检查既有根，实际删除0文件/0字节；没有新报告、备份、清理脚本或输出根，交接时无协调清理进程运行。发出清理要求、只读盘点或提供保留表均不等于清理完成。
- F:/kakou-agent-generated-archive-20260902/build-test-and-runtime-generated非长路径初查约32.77GB，但有1163个长路径读取错误；此数仅为不完整初查，不是该目录或整个归档的完整总量。后续有界长路径归档盘点达到上限终止，未得到完整新总量。2026-09-10约118GB只属历史值，不得当当前容量；当前总量与10GB合规状态仍UNATTESTED。
- 据交接，F:/kakou-agent-generated-archive-20260902/ARCHIVE-RETENTION-POLICY.md及F:/kakou-agent-generated-archive-20260902/organization-reports/archive-retention-10gb-20260910/STATUS.md记录历史cleanup-script创建/preview曾被执行层blocked by policy；没有证据证明该具体限制已解除。**最新用户已授权有限清理，不等于所有清理缺乏授权，也不等于具体执行层拒绝已解除。** 不重试被拒操作，不换工具/身份/分片绕过；本次MAIN不读取重验这些归档文件、不重复盘点、不并行删除。既有活动目录/缓存/运行态/证据全部保留，精确保留表及“无已确认废弃目录”结论不变。

**此前最小已知保留/依赖清单（原根已报告不存在，以下均UNAVAILABLE-LOCAL，不恢复）：** 以下工具/构建/缓存路径来自定点读取的 F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915/NUGET-AUDIT-CACHED-ASSETS-FINAL.json 中的command/explicitEnvironment。它们是已知复用配置及后续构建/审计依赖，不是“当前有进程占用”的证明；此前不能仅凭无构建进程就认定已无用；现在原根已报告不存在，这些原路径均不再作为活动依赖；替代工具/共享包仅使用第2.5节已查实的位置。

| 需保留的精确路径 | 已知构建/证据依赖 |
| --- | --- |
| F:/kakou-agent-generated-archive-20260902/toolchains-and-workdirs/active-toolcache/dotnet-10.0.400-round380 | 现用SDK与dotnet.exe，后续构建/审计工具链 |
| F:/kakou-agent-generated-archive-20260902/build-test-and-runtime-generated/r440b | ArtifactsPath；构建输出/assets，既有no-build/no-restore复用依赖 |
| F:/kakou-agent-generated-archive-20260902/build-test-and-runtime-generated/r469i | DOTNET_CLI_HOME，既有CLI环境依赖 |
| F:/kakou-agent-generated-archive-20260902/runtime-scratch/r469t | TEMP/TMP/ASPNETCORE_TEMP；仍在配置中的scratch，不整体视为废弃 |
| F:/kakou-agent-generated-archive-20260902/nuget-restore-and-cache/r337p | NUGET_PACKAGES；现有locked restore/build包依赖 |
| F:/kakou-agent-generated-archive-20260902/nuget-restore-and-cache/r469h | NUGET_HTTP_CACHE_PATH；既有缓存审计输入，不能声称fresh audit |
| F:/kakou-agent-generated-archive-20260902/nuget-restore-and-cache/r469plugins | NUGET_PLUGINS_CACHE_PATH；既有NuGet环境依赖 |
| F:/kakou-agent-generated-archive-20260902/organization-reports/round700-process-environment-bounds-20260915 | NUGET-AUDIT-CACHED-ASSETS-FINAL.json、STATIC-GATES-FINAL.json等命令/环境/assets与静态Gate基线 |
| F:/kakou-agent-generated-archive-20260902/gate-and-test-evidence/round552-operator-tls-validation-authority-20260909 | FINAL-RESULT-COMPARISON-UNSEALED.json及未闭环Windows TLS/SQL/workflow跳过证据，见本节既有归属 |

**明确确认废弃的生成目录：无。** 该表不是整个根的盘点，也不是表外全部可删；round543释放超时等未闭环历史证据仍保护，未核实精确目录不能猜。时间久、名称含temp/round、暂无进程均不足以证明废弃。此前在该根内继续核实/清理的安排已停止；归档已删除，助手不再访问或重建该根。任何以后另行获准的清理仍须核对精确目标、来源/无依赖依据、绝对路径边界及reparse风险，不能据历史清单恢复执行。保留清单不是永久冻结整个归档；后续有证据证明可移除的项再按同一约定处理，不另造备份或移动垃圾冒充清理。

此前关闭的lease预算/定时器/fenced持久化、source-lease调度、strict-json worker、OTLP/model-catalog monotonic、浏览器deadline、Windows TLS私有存储/PFX、operator SQL revocation、auditvalidator等范围未因新拓扑事实重开。没有新助手、source copy、输出根、系统设置或权限变更。

## 7. 既有回执与当前清理边界

- 本机首发/GitHub版本管理事实已进入第3–5节具体拓扑、资源和验收映射；未创建主任务或新增/重启助手，不重复助手静态盘点。
- 前轮修复/计划提交时goal曾为active；随后MAIN把自行加设的SQL逐命令审批门槛误作明确授权阻塞，连续三次核查后将同一goal标blocked。第2.4节当时已纠正归属并推进一次实际查询，当时工具仍回读blocked；该历史状态不代表现在。用户R11重启后执行轮get_goal曾回读active，当前状态以末尾安全检查点为准（实查active）；不新建或宣称complete。thread仍为01a00e63-580f-7010-b0d6-68cf861c34d3。
- 上个有限修复只推进资源准入缺口，证据见第2.3节。已落实最小生产修复和测试，不把方案、静态清单或模拟测试计作现场部署通过。未连接SQL、安装VM/Docker、修改网络/服务/证书、读取secret、调用付费模型、扫描/清理磁盘或创建输出根。
- 上个资源准入修复轮：2026-09-18T05:35:06.977372–05:35:09.375728Z，九项静态Gate全部exit0/stderr0：文本卫生、SDK身份、NuGet恢复边界、production-validation shell、release shell、Replay、release生产Gate、Kubernetes、Azure verifier；git diff --check亦exit0。沿用既有Python3.12 -B -W error -X utf8及批准环境。最终文本卫生1761文件通过；不是完整CI或云/真实运行验收。
- 保护回读：两份助手报告及五个未跟踪文件SHA256均与交接一致；A=d6e647012efe29ed5632a33ef48f3a470995bd0f8c83f46bb47d8c99e8722fd7、B=6a5a57af36ebade33a6c62bd7ff26b8a064522bcad656ebf551619c21114d210，未变更。
- e16c295已仅提交4份生产文件、6份测试文件和两份相关文档；05:36:21.8155105Z普通push完成，05:36:23.3592007Z独立远端回读一致。协调文件、助手报告和继承未跟踪文件未改未提交。workflow、Replay、NuGet策略与依赖没有变更；未知云CI保持UNVERIFIED，不轮询旧计费阻塞。
- 前轮M3计划修订：续跑前一轮归类为progress，不是verified wait；当时没有待等待的live进程句柄。只读确认原生包/OCI信任差异并修订第3.4节，修正第4节过时的回归摘要，不实施新增发布profile或系统配置。业务/测试/依赖未变，不重复重构建或把旧结果伪装成新执行；第2.3节缓存NuGet审计作为历史证据保留，本次没有执行新的漏洞审计，fresh审计仍待环境批准。此次只显式提交本计划。
- 前轮M3计划修订验证：2026-09-18T05:46:19.842687–05:46:22.207527Z，上述九项静态Gate全部exit0、stderr0；文本卫生覆盖1761文件，NuGet恢复边界核对23项目/23锁文件，Replay/既有release/平台合同均未改。05:46:22.233315Z，git diff --check exit0、无输出。运行前后七份保护文件SHA256均与交接一致，暂存区为空且唯一tracked差异为本计划；无构建、.NET测试、SQL/Docker/签名/部署执行，也未写新证据文件或输出根。记录本回执后再验证最终文本与diff，随后仅普通commit/push并独立回读远端SHA，不查询Actions账户。

### 上轮：SQL metadata权限纠错

**该轮决定性步骤已执行：纠正固定SQL metadata查询的权限归属，并一次读取实例版本/版别。** 未找到针对MAIN该查询的明确禁令；之前“尚未单独批准”不能构成用户拒绝，第2.4节记录核对依据及实际结果。不是把自动续跑或工具宽权限视为新增授权，也不放开PFX/证书存储、安装、重启、建库、业务数据、删除、计费或workflow变更。

实际使用现有Windows身份经本机shared-memory连接master，5秒连接/查询限时，仅执行一次原定命令：

    & 'C:\Program Files\Microsoft SQL Server\Client SDK\ODBC\170\Tools\Binn\SQLCMD.EXE' -X1 -x -S lpc:localhost -E -d master -l 5 -t 5 -b -Q "SET NOCOUNT ON; SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')) AS ProductVersion, CONVERT(nvarchar(128), SERVERPROPERTY('Edition')) AS Edition, CONVERT(int, SERVERPROPERTY('EngineEdition')) AS EngineEdition;"

该命令**本轮已执行且exit0**，精确结果及时间见第2.4节。固定ODBC sqlcmd绝对路径，-X1/-x保留，没有启动额外脚本、读取SQLCMDINI内容、读取用户/CRM数据库、枚举业务表、修改SQL或索取凭据；输出只在有界内存和本会话中，未生成日志根。参考微软官方sqlcmd说明：https://learn.microsoft.com/en-us/sql/tools/sqlcmd/sqlcmd-utility 。shared-memory metadata不是生产TLS连通证明；不再重复这项查询。后续Hyper-V/重启/运行根、数据库创建、证书、模型调用与部署仍须按具体操作判断授权并提交精确差异，不以本次只读检查扩成一揽子实施许可。

本次实际关闭的是SQL版本/版别事实缺口，并纠正错误的权限阻塞归属；M3仅方案完成，资源能力准入代码/测试是第2.3节前轮成果。没有宣称Agent已部署、完成真实.NET任务或可正式上线。下一有限工作是用已有实例/资源事实编制受控.NET任务所需的精确配置差异，不再请求重复的metadata权限、不新增云平台建设。本轮到此停止服务访问，只维护本计划；不改协作文件、助手报告、业务源码/测试或运行配置。

### 清理授权与保留路径交接（含补充回执）

- 前次交接仅维护本计划中的R4/R5、存储验收行、M5和B-STORAGE；定点引用既有环境/证据，不重新盘点归档，不重复SQL metadata，不运行构建/测试/恢复或旧绿灯Gate，不改业务代码/配置。MAIN无在途构建/查询进程；协调会话仍是唯一清理执行者。
- 提供上述九个保留路径及依赖，未确认任何废弃生成目录；MAIN本轮删除0文件/0字节，没有测量归档大小，不宣称清理完成或容量合规。后续需协调会话核实候选路径后推进，不把这份最小保留表视为表外删除许可。
- 仅做文档UTF-8/LF/noBOM、尾随空白及git diff --check验证，显式仅提交本计划；保护文件不编辑/暂存。无新根、源码副本、助手、证书/服务/SQL/模型/计费/workflow操作。
- 本次补充仅记录协调者的新回执，区分有限业务授权、具体执行层拒绝和未完成容量测量；九个保留路径不变，没有新确认可删目录。没有盘点、预览/重试清理或新建会话，不把历史118GB或不完整32.77GB写成当前完整总量。
- 上述清理交接时goal曾回读blocked，是历史状态。最新协调者恢复后，MAIN已通过get_goal核实同一目标active，objective/createdAt保持原值；没有创建新目标/助手，不把消息送达当恢复证明，不沿用旧三次blocked计数。生产验收仍pending。

### 历史检查点：恢复原开发任务，SDK/包复用已实查（后续输出授权见第2.6节）

- 当时同一持续Goal已实际回读active。完成第2.5节的SDK/运行时、106包元数据与94,140,400字节有界完整archive哈希核对，以及两项相关源码Gate；未把它们写成restore/build/test或真实模型任务通过。
- 尚未修改业务代码或产生新的构建输出；未安装、改锁/pin、恢复旧根、重复SQL查询或新增助手。本轮源码合同验收已有实际执行，不只是计划推送；下一项固定为当前源码构建及原32项回归。
- 唯一待确认的本步骤操作是2GiB当前工作根及其restore/build/限定回归写入；请求已给出精确子目录和预算，不让用户重选平台，不因旧外部CI/历史blocked循环停工。文档/七份保护文件校验保持，workflow、Replay和NuGet策略不变。

### 历史阻塞审计：当时当前输出根尚未获准（2026-09-18 16:33北京时间；已由R8解除）

- 本次续跑的首次SDK/包检查及随后两次自动续跑均遇到同一输出目录边界；只计算本次三轮，不计旧SQL阻塞。上一轮为no progress，不是verified wait：没有在途构建或工具句柄。静态复核和状态回执不算交付进展。
- 当前依据是用户恢复任务时明确保留“不要默默新建工具/输出根”的限制，以及协调者维护的 F:/kakou/AGENTS.md 第100–101行禁止new output roots；不是把本计划“尚未逐条批准”的文字当成用户拒绝，也不是沿用ASSIST-A/B服务访问限制。2GiB方案已提交，但未收到对该新增输出范围的确认；自动续跑通知未解除该具体限制。
- 第三轮定点核验：AGENTS及PARALLEL_COORDINATION哈希未变，F:/kakou/artifacts/current仍不存在，工作区无tracked改动；不重扫SDK/包或归档、不重复SQL/云端账户检查。原32项回归仍待真实构建执行，既有Linux CI空闲空间检查不能代替Windows工作根预算监控。
- 为避免用无关硬化、更多文档或未执行的新代码替代真实交付，goal工具已将同一目标更新为blocked（updatedAt=1789720420），objective/createdAt未改变，未标complete。没有运行restore/build/test、创建输出根或删除文件；本记录仅同步真实状态，不计作验收完成。
- 最小解除请求仍只有第2.5节的 F:/kakou/artifacts/current 及其locked restore/Release构建/原32项限定回归写入：总预算2GiB、1.5GiB停止、不自动扩容；不包含运行设施、安装、证书、系统/SQL配置或历史恢复。获准后按新的恢复审计直接进入该执行项，不重做SDK/包盘点，不新建目标/助手。

### 历史安全检查点：预算检查已完成，当时等待输出授权（17:03；已由R8解除）

- 恢复时get_goal曾返回原thread的active（updatedAt=1789721515）；之后第1轮完成只读预算检查器，第2轮与第3轮仅定点核对同一输出权限/根不存在事实，没有在途构建句柄。前轮归类no progress而非verified wait。新三轮均未获输出范围确认，有限源码准备项已完成，不再追加辅助工具替代真实构建；goal工具现已更新同一目标为blocked（updatedAt=1789722231），objective/createdAt未变、未新建目标、未标complete。该计数不借用SQL或16:33旧阻塞，状态同步不计交付进展。
- 新增 F:/kakou/tools/ci/check_local_build_budget.py 与 F:/kakou/tools/ci/tests/test_local_build_budget.py；仅在既有源目录添加正式代码/回归，不新增工具安装根、输出根、临时fixture或归档。该脚本未接入或改动任何workflow；不替换既有Linux CI reserve Gate。
- 功能测试先执行精确阈值用例，因实现尚不存在出现ModuleNotFoundError（新增功能未实现的RED，不是.NET产品失败复现）；实现后同一用例及全28项通过。测试完整命令：C:/Users/wands/AppData/Local/Programs/Python/Python312/python.exe -B -W error -X utf8 -m unittest -v tools.ci.tests.test_local_build_budget。所有目录、文件和读错均内存模拟；没有创建/清理真实fixture、调用真实预算目录扫描或启动子进程。覆盖固定预算、总/分项精确边界、跨目录累计、相对根/异常布局、链接/reparse、打开前复查、缺失Windows属性、特殊文件/异常大小、读错/文件消失、扫描项数/深度/时限及CLI非零拒绝，28 passed/0 skipped。
- 本次通过仅证明只读预算决策源码及模拟边界，不证明系统配额、实时停止能力、真实SDK构建、fresh NuGet漏洞审计、原32项.NET回归或本机生产验收。真实目录仍不存在，保持第2.5节唯一输出授权请求；获准后直接将该读数接入自有构建控制并执行locked restore → Release build → 原32项回归，不再开启新一轮无关硬化或盘点。

### 上轮安全检查点：原264/61受影响回归与全23项目audit已实测

- 同一持续Goal本轮回读active（updatedAt=1789724049）；没有创建/替换目标或将其标complete/blocked。第2.7节为真实执行，不是消息送达或静态清单；不沿用旧输出授权阻塞，不新增逐命令审批循环。
- 自有restore/build/test/audit五个主步骤均已退出；当前只保留 F:/kakou/artifacts/current/build、tmp、home、nuget-http、evidence 以及 C:/Users/wands/.nuget/packages 共享依赖。当前根完整采样539.69MiB；不恢复旧归档、不另建根、不执行独立清理。现有SDK/Python/Git常规安装路径沿用第2.5节，不制造工具副本。
- 当时下一单项为M0→M2的SQL源码接线；第2.8/3.3.1节现已完成并纠正“四角色”遗漏，原预计源码检查不再重复。没有因此访问用户/CRM、建库/账户、改服务/证书/网络或调用模型。
- 本轮没有为记改动而改业务代码，旧32结果保留，264/61原身份验证通过且没有重复覆盖计数。原11108/完整回归、Windows历史TLS/skip、实际Agent任务及用户成果确认仍pending；repository/local contract passed; live production acceptance pending。

### 上轮安全检查点：Hyper-V现状已实查，组件变更未授权

- 原Goal本轮实查active（updatedAt=1789726688），未创建/重置或标complete/blocked。前轮分类progress：实际SQL现状改变后续行动；本轮也取得六组件Disabled、硬件/内存字段及非管理员能力的新事实，不以计划提交数计进度。
- 有界helper已wait退出，无在途构建/查询/推送句柄；无虚拟交换机/接口/VM查询、无安装/启用/系统或SQL修改。唯一下一系统动作是第3.3.2节小范围NoRestart组件提案，不伪造已实施，不自动重启或扩大到VM/28GiB运行设施。
- 当前根539.90MiB。仍保留 F:/kakou/artifacts/current/build、tmp、home、nuget-http、evidence，C:/Users/wands/.nuget/packages 和常规安装SDK/Python/Git；无可明确废弃的新目录，MAIN实际删除=0，不与协调者并行清理，不恢复旧归档。
- 本轮tracked写入仅本计划；新增一份原始只读证据。业务/测试/锁/pin及七份保护文件保持；没有新restore/build/test/audit或模型任务。原29/264/61及23项目audit不升级为全套/fresh证据，历史20 TLS失败/8 skips继续pending。
- GitHub延续第4节传输失败/远端UNVERIFIED；本轮未网络重试，读取Microsoft文档成功不证明github.com连通恢复。仅保留本地正常提交，不改凭据/代理/workflow或把远端未保存声称已完成。组件授权是首次明确系统变更边界，未达到连续三轮整体无进展的blocked条件；完整目标保持active，repository/local contract passed; live production acceptance pending。

### 上轮安全检查点：恢复顺序修复已实作并验证

- 原Goal本轮回读active（updatedAt=1789727981），不创建/重置/标complete或沿用旧blocked；有实际源码与RED→GREEN进展，未到整体无进展条件。范围为第2.11节，完整目标尚未达成。
- 本轮tracked候选仅DeveloperAgent.cs、既有DeveloperSessionRunnerTests.cs的helper单条件、新增正式AuthenticatedRepair回归及本计划；两份助手报告/协调文件及三个继承业务untracked均不改、不暂存。无运行中的本轮SDK主步骤，不声称全机没有其他进程。
- 2022是该测试类完整通过，不是整个Agent/本机生产已通过。原SQL/资源证据保留限定适用性；真实任务、人工确认、历史TLS/skip、隔离/SQL/TLS部署与演练仍pending。下一系统关键步骤仍是第3.3.2节精确组件提案，不能把本轮源码/输出权限外推为系统授权；不因该子项未获准阻断其他合法的关键验收工作。
- 保留 F:/kakou/artifacts/current/build、tmp、home、nuget-http、evidence 与 C:/Users/wands/.nuget/packages；当前总543.07MiB。无可确认已废弃的新目录，无独立删除或新归档；正式回归与未丢弃的失败证据不能清理。GitHub仍UNVERIFIED，本轮无push/网络重试，不把本地正常提交计为远端保存。

### 上轮安全检查点：文件工具组合验收已实作，现场验收未冒充

- 同一Goal实际回读active，本轮新增正式组件回归且完成2例/11项有界验证；不新建目标/助手/会话，不恢复旧归档，也不把进展记作整体完成。生产代码及原测试不改，本轮仅本计划与SessionComposition正式测试在写范围，保护七文件hash全部未变。
- 本轮五个SDK主步骤均已退出，预算收尾tmp/home为0逻辑字节；这是自有步骤/目录结论，不扫描或声称全机无进程。仅正常夹具/会话退出清理，无独立磁盘清理，不宣布用户清理任务完成。build、tmp、home、nuget-http、evidence与共享NuGet/常规SDK仍保留为活动依赖，当前输出543.23MiB。
- 本次只补上真实文件操作与状态机接线的证据；首次新增断言错误已完整归因，不夸称修复了新产品缺陷。下一关键路径是第3.3.2节系统变更的精确批准/管理员方式，再按原序推进隔离执行、SQL/模型和受控真实.NET任务；不能反复增加替身用例代替这个现场步骤。历史受限TLS/跳过、全套回归/恢复演练和用户确认仍pending。
- 无新网络重试/远端核验，不把本地正常提交计为GitHub已保存。总体结论仍为repository/local contract passed; live production acceptance pending。

### 上轮安全检查点：读取哈希缺失修复已验证，真实任务仍待环境实施

- 同一Goal实查active，实际修改生产逻辑并取得冻结RED→GREEN及受影响回归，未创建目标/助手/会话或宣称整体完成。本轮只写DeveloperToolExecutor.cs、新增正式ReadHash测试和本计划；七份保护文件未变。
- 本轮所有自有验证子步骤已退出，没有需等待的进程句柄；未扫描或声称全机无其他进程。保留 F:/kakou/artifacts/current/build、tmp、home、nuget-http、evidence 与 C:/Users/wands/.nuget/packages、常规SDK/Python/Git。当前完整采样573,113,060字节（546.56MiB）；没有可确认废弃的新目录，MAIN无独立删除，也未重建旧归档。
- M2必要产品缺口已关闭；真实本机隔离运行、SQL持久化、模型实际任务、用户成果确认及历史受限TLS/全套回归仍未完成。下一系统动作及唯一该步所缺权限见第3.3.2节，不重复盘点/索要已有输出授权、不以普通继续开发授权代替系统变更授权。没有GitHub重试/push，远端未核验；本地提交不计远端保存。
- 阶段结论：repository/local contract passed; live production acceptance pending。

### 历史安全检查点（2026-09-18）：连续三轮权限阻塞，Goal已blocked（未完成）

- 2026-09-18T11:29:36.000Z，原thread/goal 01a00e63-580f-7010-b0d6-68cf861c34d3由update_goal实际回读blocked；objective、既有成果及未验收要求不变，不新建目标。最后有实质进展的提交为36b3893；之后三轮均只核对相同HEAD/计划/授权，没有在途验证句柄、新源码变更、测试或验收进展，分类为no progress而非verified wait。此次状态同步不冒充交付进展。
- 同一阻塞：第3.3.2节必要Hyper-V组件及依赖的最小变更尚无明确批准，也没有获准的管理员执行通道。用户要求本机配置改变须先提交精确方案/最小授权；自动目标续跑不解除该范围，也不扩大原2GiB输出授权。解除请求仍仅为该节三组件/-All/-NoRestart/-LimitAccess及受控管理员方式；实施前检查维护状态、容量和来源，不自动重启、不捆绑VM/SQL/网络/证书/模型/28GiB设施。
- 已检查剩余M0–M4：真实隔离任务/SQL恢复需环境；历史TLS原样复现含明确受限PFX/store操作；本地发布方式改变/运行演练另有既定范围。当前没有证据支持绕过这些限制或用新替身用例关闭现场要求；不为保持active而重复绿灯、盘点、网络轮询或无限缺陷搜索。收到明确授权或真实外部状态变化后按新的blocked审计继续原目标，不沿用旧三次计数直接停。
- 本轮仅同步本计划状态，未执行系统操作/删除/安装、未新增输出根/证据副本、未push。保留第2.13节验证与预算的观察时间/适用性，不声称本轮重测；所有现场/完整回归待验收项仍pending。repository/local contract passed; live production acceptance pending。

### 历史安全检查点（2026-09-19，R9授权之前）：恢复后第三轮同一阻塞，Goal曾blocked

- 2026-09-19已实际回读同一Goal恢复为active，不沿用9月18日三轮计数。恢复后独立连续三轮均未满足第3.3.2节最小组件变更/受控管理员通道条件，没有新的代码、测试或验收进展，也没有已确认存活的自有进程句柄；分类为no progress，不是verified wait。
- 本轮2026-09-19T09:48:32+08:00定点回读HEAD仍为65cdebc2e65540bf8052aefe3bb8497c21bd84a7，工作区仍仅原五份继承未跟踪文件，AGENTS/协调文件/计划hash未变；当前执行令牌仍非管理员。核对M0–M4，真实隔离任务、SQL恢复、受限TLS复现及发布/演练均保留原前置条件；不以新替身覆盖或重跑绿灯冒充现场进展。
- 上一轮已将唯一当前解除请求明确为：一次标准Windows UAC，仅启动系统PowerShell执行第3.3.2节的准入检查与三个组件启用，保留-All/-NoRestart/-LimitAccess，完成即退出。本轮只有自动续跑，没有对该管理员执行方式的新确认；不触发UAC、不借账户/服务绕过，不把现有2GiB目录授权扩大为系统变更授权。重启、VM/VHD、SQL/网络/证书、模型调用、安装其他产品及恢复归档均未执行。
- 达到本次恢复后的三轮阈值后，update_goal在2026-09-19T01:48:46Z实际返回blocked（updatedAt=1789782526）；保留原thread/objective/历史成果，不创建或完成目标。后续收到执行方式确认或真实外部状态变化，再按新的blocked审计继续原主线。
- 本轮只同步本计划的当前/历史状态；未修改业务代码/测试/锁文件/workflow，未构建、删除、push或新增输出根。第2.13节测试与573,113,060字节预算数据仍是9月18日证据，不声称本轮重测。repository/local contract passed; live production acceptance pending。

### 历史安全检查点（2026-09-19，R10之前）：第二次UAC待确认，Goal曾blocked（未完成）

- R9执行轮确有实际预检/归属进展，不能改称没有执行或用户未批准：一次UAC成功，组件命令未调用，提权进程已确认退出。随后两次自动续跑仅复核不变的工作区/证据，均为no progress，不是verified wait；没有运行中的自有句柄可继续等待。
- 同一新的续跑条件“第二次UAC须明确确认”已在R9执行轮末及随后两轮连续出现。本次审计计入原执行轮的阻塞出现，但不将其预检进展抹去，也不沿用R9之前三次计数。本轮2026-09-19T10:03:50.9951259+08:00复核HEAD、五份继承未跟踪状态、指导/协调/计划及3430字节预检证据未变；复核M0–M4后没有可在既有边界内独立关闭关键验收的下一动作。
- 达到三轮条件后，update_goal于2026-09-19T02:03:57Z实际返回blocked（updatedAt=1789783437）。保留原thread/objective及全部未验收要求，不创建或完成目标；这是等待明确输入，不是系统维护已被证明冲突，也不是仍有提权进程在运行。
- 唯一当前解除请求不变：确认一次新的UAC，保留已知Chrome Temp三条记录，复核精确六字符串快照及其余维护/容量/来源/组件准入后执行原三组件命令，保持-All/-NoRestart/-LimitAccess。任何新增/变化条目仍停；不清理文件/注册表、不自动重启、不操作SQL/证书/VM。收到确认或真实外部状态变化后按新的blocked审计继续原主线。
- 本轮只同步本计划状态，没有新代码/测试/构建/audit/系统操作、GitHub请求或输出文件，不把状态同步算交付进展。第2.14节3430字节证据与573,116,490字节预算是前一执行轮采样，未声称本轮重测。repository/local contract passed; live production acceptance pending。

### 历史安全检查点（2026-09-19，R10之后、R11之前）：当时待重启，Goal曾blocked

- R10执行轮是真实进展：第二次UAC成功，原命令exit0、RestartNeeded=true，七项Enabled，Chrome三对记录事后原样保留。不能因后续等待抹去这次实施，也不能把组件成功称为Hyper-V/Agent已就绪。管理员进程和真实等待句柄均已退出，没有可继续轮询的自有活跃句柄。
- 随后第一次自动续跑在2026-09-19T11:17:18+08:00复核工作区/计划/证据未变，仅状态核对，为no progress而非verified wait；本次第二次自动续跑于11:17:54+08:00再次复核相同事实，也没有交付进展。没有收到用户重启完成的新事实，未重复查询组件/注册表/启动状态，不据此断言系统绝对尚未重启。
- 同一新阻塞“待用户安排重启完成，再核验启动”自R10执行轮末起连续三轮出现，已满足本次fresh blocked审计；不沿用此前UAC/输出/SQL阻塞计数。复核M0–M5后，剩余关键验收仍依赖运行环境、受限TLS/证书、部署实施或演练窗口；没有已知可在当前范围内独立关闭关键项的下一动作，不用重复绿灯/任意新缺陷搜索替代核心真实.NET任务。
- update_goal于2026-09-19T03:18:02Z实际回读同一原Goal为blocked（updatedAt=1789787882）；objective/原任务和全部未验收要求保留，不新建或标完成。关闭的仍只是M0组件实施子项；M0启动/运行设施、M1完整回归/历史TLS、M2真实.NET任务、M3制品、M4恢复及M5剩余要求没有变成通过。
- 本次仅同步本计划的实际Goal状态；HEAD、五份继承未跟踪状态、指导/协调文件及8098字节21条组件证据未变。无新构建/测试/audit/GitHub请求、UAC、重启、SQL/证书/VM/网络操作、模型调用或删除；573,121,158字节预算仍是R10执行轮的最后完整采样，本次未重新计量。NuGet direct/transitive及Replay等不变量未改。
- 该历史轮的下一决定性步骤为用户保存工作、选择不影响CRM/SQL的时段自行重启并报告完成（现R11已完成，第2.16节接续）；之后进行5–10分钟限定只读启动核验，不重跑启用命令、不把原批准扩成重启/VM/SQL授权。收到用户恢复/新外部事实后重新审计原Goal，不能假称消息送达就已恢复。repository/local contract passed; live production acceptance pending。

### 历史安全检查点（2026-09-19，R11之后/R12之前）：Goal曾blocked；当时网络只读权限待准

- 已执行且关闭：重启完成事实、Hyper-V宿主启动前置；第2.16节保留三个网络查询的不同失败原因。COMPUTERNAME缺失只在子进程纠正，当前已经是明确的系统权限拒绝，不能继续用同身份/换工具试探或把空结果当不存在交换机。
- R11执行轮确有启动核验/失败归属进展，当时同一Goal为active；后续两次自动续跑没有新授权或环境事实。当前update_goal已实际回读blocked（2026-09-19T11:34:11+08:00，updatedAt=1789788851）；同一thread/objective保持不变，不新建、缩小或标完成。没有待等待的自有活跃句柄，不把状态重述当verified wait。
- 当前最小请求：第3.3.2节一次有界只读UAC；未执行、未自动提权。用户无需再次重启；不请求泛选部署平台，不重复SQL metadata或旧GitHub计费问题。
- 本轮文档检查：git diff --check exit0；Repository text hygiene Gate覆盖1766文件通过；七份保护文件哈希与交接一致。不是产品回归、漏洞审计或现场运行验收。
- 本轮仅改唯一计划并向既有证据文件追加；没有业务/测试/依赖/workflow变更或新构建/audit。九月十八日局部通过不能当完整回归/真实运行；M0整体、M1历史TLS/完整回归、M2真实.NET任务、M3制品、M4恢复及M5剩余要求继续pending。repository/local contract passed; live production acceptance pending。

- 首次自动续跑复核（2026-09-19T11:33:13+08:00）：上一轮启动核验/环境错误归属为progress；本轮无只读UAC新授权，HEAD、28,471字节证据及指导/协调文件未变，仅纠正M1a行残留“待重启”摘要，不计作新验收进展。本轮为no progress，非verified wait；现有自有句柄均已终止，不再查询被拒服务或借其他工具/身份重试。同一新权限阻塞自R11轮末起第二次出现，尚未达三轮blocked阈值，原Goal实查active，不重用旧阻塞计数。

- 第二次自动续跑复核（2026-09-19T11:34:00+08:00）：上一轮为no progress，本轮再次确认HEAD/计划/组件证据/指导文件未变，无只读UAC新授权；未重试被拒查询、提权或新建任务。同一新权限阻塞在R11轮末及两次续跑连续出现，fresh三轮阈值满足。复核M0–M5后，剩余关键验收依赖获准的环境实施、受限TLS/证书或真实运行/恢复窗口；当前没有已知可独立闭合关键项的已授权下一动作，不转为无关扫描/重复绿灯。因而如实标blocked，等待第3.3.2节一次有界只读UAC授权或真实状态变化；不是将任务宣称完成。此次仅同步计划状态，未生成新运行证据，既有28,471字节/25条证据完整保留。

### 历史安全检查点（2026-09-19，R12执行轮）：当时Goal active；有进展，地址事实未完成

- 已实查原Goal为active（11:50回读），没有创建/缩小/完成Goal；R12是新授权，本轮为progress，不沿用R11三次阻塞计数或自行立即标blocked。
- 实际新增结果：一次只读提权的交换机事实、映射守卫停止的真实exit1，及正式探针诊断修复的冻结RED→GREEN/11项mock回归（2.17）。没有仍在等待的自有进程、自动提权/重试、网络/SQL/证书/Chrome变更、删除、安装、新输出根、提交/push或GitHub轮询。
- 当前唯一下一决定性现场步骤为3.3.2新一次同范围只读UAC；需要用户重新明确允许，不能将旧一次授权重复使用。旧脚本漏记匹配数是本次诊断不足，已如实修复；不把它归咎于用户未重启，也不保证再读一定取得地址。所需后续VM/SQL/真实模型等实施仍各有范围，不捆绑本次请求。
- 本轮当前目录573,152,321字节，2GiB预算/1.5GiB停止线内。只保留正式源码/回归与最小追加证据；未创造废弃临时项目，删除=0。保护的五份继承未跟踪文件及A/B报告未修改。
- 已完成局部诊断合同，不是核心真实.NET任务交付。M0整体、M1完整回归/历史TLS、M2真实.NET任务、M3制品、M4恢复及M5剩余要求继续pending；repository/local contract passed; live production acceptance pending。

- R12后首次自动续跑复核（2026-09-19T11:53:27+08:00）：上一轮一次只读观察及诊断RED→GREEN为progress；本轮HEAD、源码/测试、计划及39261字节证据均未变，既有真实句柄退出记录为terminal，无新UAC授权/现场状态。未再次提权、读取被拒服务或重跑产品测试；M0/M2仍需下一网络事实，M1受限TLS及M3/M4实施/演练边界未改变，没有已知可独立关闭关键项的已授权动作，不转为无关缺陷搜索。本轮是no progress而非verified wait；同一新阻塞自R12轮末起第二次出现，未到三轮阈值，get_goal实查active。此处仅记录审计状态，不计为新验收，不生成额外证据或重复请求旧重启/组件授权。

### 历史安全检查点（2026-09-19，R12后第二次自动续跑/R13之前）：Goal曾blocked（未完成）

- 11:54:20定点复核HEAD、计划、AGENTS/协调文件、探针/测试及39261字节证据均与上次一致；没有新用户授权或真实环境变化。上一轮和本轮均为no progress，不是verified wait；一次UAC的真实句柄已终止，没有可以继续等待的自有进程。未重试提权、改用其他身份/provider、扫描归档、重跑绿灯或生成新运行证据。
- 新阻塞自R12执行轮末及两次自动续跑连续三轮出现，fresh审计阈值满足。复核M0–M5后，剩余关键验收依赖下一网络事实及受限环境/证书/实施/演练窗口；没有已知可在当前授权内独立闭合关键项的动作，不以无关硬化替代真实.NET任务。update_goal已于2026-09-19T11:54:26+08:00实际返回同一原Goal为blocked（updatedAt=1789790066），objective/原任务/全部未验收要求不变，未宣称完成。
- 唯一当前最小解除请求仍为第3.3.2节新一次、最多45秒、相同查询范围的只读UAC。R12的一次已消耗；不自动重试、不重复请求用户重启或组件启用。收到新授权/真实状态变化后按新的blocked审计继续原目标，不沿用此次三轮计数直接停。repository/local contract passed; live production acceptance pending。

### 历史安全检查点（2026-09-19，L1控制台接线修复）：当时Goal active；有实际代码/测试进展

- 原Goal实查active，未新建/完成/缩小目标；上一轮已有服务源码进展，本轮继续真实.NET框架复现和最小API service修复，不是重复状态审计。R12旧blocked不代表当前状态；不再询问同一只读UAC或重启。
- 当前关闭的是服务配置目录与公共资源目录分离这一交付缺陷：同一2项.NET测试RED 1失败/1通过→GREEN 2通过；受影响源码模块62通过，23项目直接/传递依赖审计未报告漏洞。首轮测试写法编译失败、runner标准环境缺失导致的audit失败及修正均保留，不掩盖为首跑全绿；详见2.20。
- 下一单一里程碑仍是3.3.2：实际Linux运行设施/私有配置接线后systemd语法、缺依赖失败关闭、namespace/ACL/ready及真实.NET任务。需要落实3.2既有运行存储和系统实施的具体边界；R8已经覆盖同根源码构建/受影响测试，不再逐命令重复审批，但不据此擅建28GiB运行根或操作SQL/证书。没有正在安装/启动的后台进程，不把服务源码或TestServer称为正式Agent已部署。
- 当前输出根完整采样573,266,217字节（build 564,679,848、evidence 7,912,521、nuget-http 673,848、tmp/home 0）；证据与当前build仍需保留，删除=0，无旧归档访问/恢复或新增根。本轮新正式测试不是废弃临时用例，不清理。M0整体、M1完整回归/历史TLS、M2真实任务、M3制品、M4恢复、M5剩余冲突仍pending；repository/local contract passed; live production acceptance pending。

## 8. 不变量与索引

- Replay不变：openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec。
- NuGet true/all/low、locked restore、trusted signers、warnings-as-errors不变；fail-closed、mandatory测试、既有11108回归身份不削弱；DurableCommandExecutorTests仍ReceiptStructure-only。
- 既有生产/运行要求入口：F:/kakou/docs/production-deployment.md、F:/kakou/docs/operations-runbook.md、F:/kakou/docs/submission-admission-control.md、F:/kakou/docs/event-archive.md。适用性以本计划第4节为索引，不能用本计划概括文字静默省略安全检查。
- 主线独占本计划、业务代码/测试与重构建；协调文件及两份已结束助手报告不在本轮写范围。

### 历史安全检查点（2026-09-19，只读准入实作与实际执行）：当时Goal active

- 上轮归类progress：2.22真实源码/冻结回归/计划验证。当前原Goal实查active；本轮新增20项正式回归通过并完成实际只读准入，仍为progress；无live待等待句柄，不沿用旧blocked计数，不新建任务/助手或宣称完成。
- 关闭的是“可复用的精确路径/调用者容量只读前置检查”，真实结果见2.23；不是bootstrap/VM/systemd或完整Agent验收。下一单一里程碑仍为3.3.3运行设施及真实systemd验证，未获批的44GiB峰值/40GiB停止线不自行创建、安装或变更；已解决的UAC/重启/SQL metadata不重问/重跑。
- 仅定点量测既有F:/kakou/artifacts/current且不跟随reparse，计入本轮最终证据后573,448,871字节/2517文件：build 564,679,848、evidence 8,093,975、nuget-http 673,848、home 1,200、tmp 0字节；低于1,610,612,736停止线。没有扫描已删除归档/其他目录或新增输出根，删除=0；当前build/cache/证据仍活动，无临时fixture/项目待清理。GPG trustdb归属仍见2.21。
- 本次20项冻结回归、实际只读探针、NuGet boundary、Replay已通过；最终文本卫生通过（1776文件），git diff --check通过，UTF-8/LF/noBOM。12份保护文件摘要、workflow/SDK/依赖输入未变；正式源码/测试留在原checkout，无commit/push，没有新restore/audit。
- 完整回归、历史Windows TLS20失败/8跳过、Linux隔离/SQL/模型/恢复及受控真实.NET任务和用户成果确认仍pending。repository/local contract passed; live production acceptance pending。

### 上轮安全检查点（2026-09-19，强制ACL准入与真实只读拒绝）：当轮Goal active

- 原Goal实查active，本轮为2.25实际源码/冻结回归/失败路径/本机只读验证的progress。没有后台构建、安装、测试或待等的探针；不沿用旧blocked计数，不新建任务/助手，不把权限读取通过说成部署通过。
- 2026-09-19T05:44:20Z定点量测既有F:/kakou/artifacts/current为573,555,354字节/2523文件（追加本次量测/Gate记录前）：build 564,679,848、evidence 8,200,358、nuget-http 673,848、home 1,200、tmp 100；低于1,610,612,736停止线。只遍历既有根且不跟随reparse，未新增输出根/源码副本/归档。本轮没有新临时fixture，正式ACL回归需保留；2.24四个25字节fixture清理归属不变，MAIN实际删除=0。
- 已关闭公开staging缺少强制ACL准入的代码项；现有tmp未protected的事实已写入3.3.3，未修改其权限/换路径重试。下一单一里程碑仍为3.3.3的private root/整体预算接线及真实Linux/systemd验证，拟定44GiB批次未自行创建。已解决的UAC、Hyper-V启动、重启及SQL metadata不重复。
- 130项受影响回归、NuGet boundary与Replay通过；最终文本卫生/diff检查结果追加于同一ACL证据索引。14份保护文件及既有staging37项测试文件摘要未变，无commit/push、外部CI或新restore/audit。完整.NET回归、历史Windows TLS20失败/8跳过、Linux隔离/SQL/模型/恢复及受控真实.NET任务与用户确认仍pending；repository/local contract passed; live production acceptance pending。


### 历史安全检查点（2026-09-19，任务编排当前回归与诊断收口）：当轮Goal active

- 本轮2.27为当前重构建/首次真实中止归档/最小诊断源码修复/冻结RED→GREEN/相同选择器完整回归的progress。原Goal active，不新建/重启助手、目标或任务，不沿用旧blocked计数；所有本轮自有构建/测试进程均已退出，无待等后台安装或下载。
- 当前关闭的是任务编排两类2104项与预算错误可归属性合同（36项），不是完整产品或现场任务。首次采样中止原因仍未知，后一次绿灯不等于因果修复，诊断不放宽停止规则；后续若复现，可按固定错误分类作单一决定性归属，不盲目重复或忽略采样。
- 保留既有 F:/kakou/artifacts/current/build、nuget-http、home、tmp、evidence 与 C:/Users/wands/.nuget/packages；新证据/中止夹具路径及最新带时间边界量测见2.27。MAIN无独立删除/清理，无根外输出、源码副本、ISO或VM。四个旧25字节夹具仍保持2.24的协调清理归属；本次44字节中止残留暂按未归因证据保留。
- NuGet boundary与Replay通过，末次文本卫生/diff和预算写入同一JSONL。无锁文件/SDK/依赖/workflow变更、commit/push、新restore/audit或外部CI。下一单一交付里程碑仍3.3.3有限本机Linux实施及真实.NET闭环；44GiB批次不把自动续跑当授权，不再扩大检查器。完整回归、Windows TLS20失败/8跳过、SQL/模型/恢复与用户确认仍pending。repository/local contract passed; live production acceptance pending。

- 续跑权限检查点（2026-09-19T14:13:00+08:00）：上一轮2.27为progress；本轮仅定点复核计划、TRX及22份已变更/保护源码摘要，均与上一轮记录相符，没有新代码/测试/安装/后台句柄，属于no progress而非verified wait。下一决定性现场步骤仍是3.3.3同一批次：F:/kakou-agent-runtime单根44GiB峰值/40GiB停止线、CodingAgentLocal一台4vCPU/8GiB/24GiB VHDX虚拟机、已有Default Switch、Ubuntu及固定.NET安装和systemd语法验收。该提案之后尚无用户明示批准，自动续跑不构成安装/新根授权；所缺不是GitHub计费、旧UAC或SQL metadata。遵守既有“不默建根/安装”边界，不用额外局部绿灯替代真实闭环，向用户一次给出该完整批次的最小确认。原Goal保持active，本次为上轮实际进展之后第一次无进展权限阻塞观察，未达到blocked阈值；没有新验收项关闭，未宣称目标完成。

- 续跑权限复核2（2026-09-19T14:13:56+08:00）：上一轮为no progress；本轮定点确认22份源码/保护摘要未变、最后测试已exit0终止，工作区没有使3.3.3进入实施的新授权或外部事实。无当前活跃句柄可等待，不属于verified wait；不重复测试、UAC、账户/资源轮询，不扩大检查器或改走未授权部署。相同新根/VM/安装范围缺口连续第二轮no progress，原Goal仍active，未达到三轮blocked阈值。上条已给完整批次确认，本轮不重复另提授权方案；无新验收关闭。

### 历史停止记录（2026-09-19，有限本机运行批次待批准）：MAIN将Goal标为blocked

- 续跑权限复核3（2026-09-19T14:14:51+08:00）：上一轮为no progress；定点复核22份源码/保护文件摘要无变化，既有自有构建/测试命令均已终止，没有可验证的运行句柄可等待。此轮仍无新的用户范围批准或相关外部事实，属于连续第三轮同一新根/VM/安装缺口的no progress，不把状态记录当工程进展。
- 已实际调用原Goal的update_goal(status=blocked)，工具回读status=blocked、updatedAt=1789798470；未新建/修改objective或标complete。本轮未执行安装、UAC、建目录、测试、清理或外部账户查询，不为维持active而增加局部绿灯/外围检查器。
- 唯一下一现场批次及最小确认仍是3.3.3原提案：F:/kakou-agent-runtime一根44GiB峰值/40GiB停止线，CodingAgentLocal一台4vCPU/8GiB/24GiB动态VHDX，已有Default Switch，Ubuntu/固定.NET安装及systemd真实语法验收；不包含SQL/证书/删除/计费/workflow等范围。得到该批次明确确认或可证明的相应外部状态变化后，续跑采用新的blocked审计，不复用本次三轮计数。
- 最近实际工程成果及未闭合项仍以2.27为准；没有新增验收关闭或生产交付完成。repository/local contract passed; live production acceptance pending。

### 历史安全检查点（2026-09-19，用户询问再次停止的原因）：权限归属校正

- 本轮用户问“为什么有停止了？”。已实际get_goal确认原thread的status仍为blocked；没有调用恢复接口、创建目标/任务/助手或冒称持续运行已恢复。停止是MAIN主动状态变更，不是新构建失败、Hyper-V技术故障或GitHub计费阻塞。
- 纠正MAIN的判断：3.3.3是后来提出的新运行根/VM/安装批次，尚未执行；但没有用户明确拒绝继续既定源码实施、同一已批准输出根内的相关验证或版本管理。不能用计划自己写的“待批准”证明用户拒绝整个开发，也不能把一个现场前置项机械放大为整个目标无可推进工作。R13已授权的同范围操作不再逐命令索批，不重做已完成的只读UAC、Hyper-V启用、重启或SQL metadata查询。
- 同时不把此次询问虚构成对新增44GiB占用、VM创建、安装或其他保留范围的精确批准；本轮未创建运行根/VM、下载安装、提权、删除、碰用户/CRM/SQL/证书或更改workflow。原具体拒绝保持有效。
- 定点代码核对：首次介质准备已接线，但3.3.3中的VM创建/配置/启动仍只有参数轮廓，尚无完整可执行实施入口；其有限源码实施不需要先执行现场安装。后续只推进这一交付关键接线，不新增外围检查器或用重复局部绿灯替代真实.NET验收。
- 本轮仅核清停止原因并纠正文档；没有新工程验收关闭，不把文档修订算作恢复或交付进展。最近实际构建/测试仍为2.27的2104/0/0，不能宣称本轮重跑、全套通过或production accepted。repository/local contract passed; live production acceptance pending。


### 最新安全检查点（2026-09-19，R14后连续开发与本轮整合Gate）

- 持续Goal已由工具实查为active；本轮实际完成2.28正式接线、计划纠错及最终Gate，不沿用旧blocked三轮计数，不创建目标、会话、助手、worktree或源码副本。R14后的常规开发不再逐命令索权；本检查点后继续版本整合，不把现场边界放大成停工。
- PowerShell parser通过；现有PowerShell 7.6.5运行时与Windows PowerShell 5.1分别执行同一离线VM合同，均为28/28 passed，明确uacInvoked=false、liveServiceQueries=0、vmMutations=0、outputDirectoriesCreated=0。最初按不存在的Program Files路径启动PowerShell 7在测试开始前失败，随后只用Get-Command定位现有7.6.5运行时；没有安装或复制工具，也不把编排路径错误记为产品RED。
- 固定Python 3.12环境没有pytest模块，未安装依赖；改用这些正式unittest测试自身支持的标准库runner，并保持`-B`/`PYTHONDONTWRITEBYTECODE=1`。最终同一选择覆盖budget、ACL、admission、media、prepare、staging、native、Replay及text hygiene：**438 tests ran / 0 failed / 2 skipped**；两个skip仅为当前Windows令牌不能创建文件/目录symlink，其他436项通过。该结果 supersede 顶部当前Gate摘要，但不删除2.28保留的早期254/2与184/184证据。
- 补齐本次选择性提交涉及的既有本地部署资产验证：local systemd Python合同62/62通过并直接SOURCE gate通过；Hyper-V网络metadata离线合同在PowerShell 7.6.5与5.1各26/26通过，均无UAC/服务查询/输出目录；IntegrationTests Release no-restore构建0警告/0错误，`LocalSystemdWebRootTests` 2/2通过、0失败/0跳过。该构建复用唯一当前输出根，不接触现场systemd或Hyper-V。
- 独立生产Gate再次通过：repository text hygiene=1787 files；Replay production contract passed；`git diff --check`无输出。预算完整测量status=continue、measurementComplete=true、577,063,226字节，角色为build=564,679,840、evidence=11,684,089、home=25,305、nuget-http=673,848、tmp=144，低于1,610,612,736停止线。
- NuGet证据仍为23项目/0漏洞、23 assets与23 locks前后不变，证据SHA256=1ad7b72f368bdf5060fb352b5e78f6b06b8b36e42757fcdfdf49a10ed0ef0af2；本轮未修改锁文件、SDK pin或依赖。F:/kakou-agent-runtime及旧归档均不存在，未下载ISO、创建/启动VM、安装、提权、接触用户/CRM/SQL业务数据/PFX/证书存储、付费、发布或改变workflow。
- 三个既有自有`.pyc`仍因具体执行层删除拒绝而保留，实际删除0；本轮`-B`验证未新增pyc，不换工具绕过。下一步仅选择性暂存MAIN拥有的本地部署/预算文件，明确排除五个保护untracked及协调文件，审查后提交到当前版本分支。repository/local contract passed; live production acceptance pending。

### 最新安全检查点（2026-09-19，真实 .NET 任务 Attempt 5 与审批前 Gate）

- 持续Goal已由工具再次实查为`active`。用户已把Agent常规开发交给MAIN自主推进；本轮没有新建Goal、任务、会话、助手、worktree、仓库副本或输出根，也没有触碰计费、发布、用户/CRM数据、私钥/PFX/证书存储或不可逆系统操作。
- Git身份生产修复仍是当前11份tracked业务/测试修改的一部分：普通`GitTool.CommitAsync`与`commit-tree`共用固定`Coding Agent <coding-agent@localhost.invalid>`身份，环境白名单不放宽hooks、GPG、全局Git配置或临时index custody。受影响Unit已有59 passed / 4 skipped / 0 failed；Release API构建0 warning / 0 error。HEAD仍为`ac2cba30b3280cefa03412d53b127505e20f757d`，未修改用户全局Git identity，未commit/push。
- 真实受控任务Attempt 5为Job `f67d3dd5-e729-472a-8fda-789fd4977268`，当前持久状态`AwaitingApproval`、runStatus=`AwaitingApproval`、waitState=`SourceIntegration`、非终态。候选commit=`2a169e47115d952745ea78291a2c341187046086`，parent=`ac2cba30b3280cefa03412d53b127505e20f757d`；只修改`demo/TodoSample/src/TodoSample.Core/TodoService.cs`与`demo/TodoSample/tests/TodoSample.Core.Tests/TodoServiceTests.cs`，实现按完成状态、插入顺序返回独立稳定快照并补齐测试。隔离restore/build成功，21/21 tests passed，Correctness/Security/Performance/TestReliability四类Reviewer均通过；31次模型调用、0次build-fix。当前API仍在`127.0.0.1:5199`保留该审批状态，未自行approve/cherry-pick；成果确认是该任务刻意保留的唯一人工边界。
- Replay生产合同按正式workflow同命令执行：`python -B tools/ci/validate_replay_contract_preflight.py .` exit0，输出`Replay contract preflight production contract passed.`；证据`F:/kakou/artifacts/current/evidence/replay-production-contract-current.log`，55 bytes，SHA256=`90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45`。冻结tuple保持`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。
- 受影响Integration选择覆盖`AgentJobStoreTests`、`AgentJobsEndpointTests`及`ApprovalGitOperationContractTests`：144 passed / 0 failed / 0 skipped；TRX=`F:/kakou/artifacts/current/test-results/source-integration-approval-current.trx`，609751 bytes，SHA256=`2b77bcbdfa95a0b535105ec3569f369091eac08b3fdf21d69977414e9b34327e`。这与真实Attempt 5共同证明本地任务、持久等待状态及审批路径，不替代未执行的外部现场验收。
- NuGet direct/transitive漏洞审计已刷新：`dotnet list CodingAgent.slnx package --vulnerable --include-transitive --format json` exit0，23项目、0个带漏洞条目、stderr 0 bytes；证据JSON 5609 bytes，SHA256=`65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a`。未修改锁文件、SDK pin、源或审计策略。
- 完整Unit当前**不能标绿**：实际运行结果为19591 passed / 18 failed / 5 skipped（总19614）。同一18项定点复现为234 passed / 18 failed（总252），TRX=`F:/kakou/artifacts/current/test-results/unit-baseline-failures-20260919.trx`；失败分为`ProductionWorkflowContractTests` 3项、`OpenAIModelCatalogFreshnessTests` 7项、`ModelEditDiffAuthorizationTests` 8项。不得以本轮144项Integration、21项TodoSample或历史局部绿灯覆盖这些当前失败；也不得削弱workflow/fail-closed测试求绿。
- 最终`git diff --check` exit0。工作区仍精确保留11份MAIN tracked修改及5份继承/协调untracked；未使用`git add .`，没有暂存、覆盖或删除受保护文件。下一决定性动作是向用户一次展示上述两文件候选并取得明确成果确认；获批后才调用现有审批API并验证主分支集成，随后精确暂存/提交MAIN产品修复，再按冻结复现逐组处理18项基线失败。repository/local contract passed; live production acceptance pending。
### 最新安全检查点（2026-09-19，完整 Unit 恢复与受限子进程回归）

- 持续Goal由工具回读为`active`；本轮属于实际修复与验证进展，不是等待、消息送达或新Goal。未创建会话/助手/worktree/仓库副本/输出根，未改变HEAD、workflow、触发器、Replay tuple、锁文件或SDK pin，也未自动批准TodoSample候选。
- 对剩余3项`ProductionWorkflowContractTests`先执行冻结RED，结果0 passed / 3 failed，证据`F:/kakou/artifacts/current/test-results/production-workflow-contract-red-20260919.trx`。逐项核对确认断言漂移自旧实现文本：启动边界现使用不可变`DeveloperReceiptAuthenticationConfigurationSnapshot`，BuildKit helper现复用`bounded_verifier_process.py`的stdin/shell/输出/超时边界，清理现使用单调`cleanup_deadline`并将`transport.close()`纳入同一预算。仅将静态合同断言改为验证这些更强的现有边界；没有删除用例、放宽fail-closed、添加死字符串或修改workflow。相同3项随后3/3通过，TRX=`F:/kakou/artifacts/current/test-results/production-workflow-contract-current.trx`，5,941 bytes，SHA256=`6d7a4ff55edab8a1d7a35931611896f0f4ae4c30bf2c09b0238a23c474e20c98`。
- 原失败选择按三个完整测试类重跑，252/252 passed，TRX=`F:/kakou/artifacts/current/test-results/unit-baseline-repair-252-current.trx`，849,556 bytes，SHA256=`ca9f9014e708b1704087084e4b26cd7dc4bc317258adc48720ac91ca96c87972`。完整Unit随后19,610 passed / 0 failed / 5 skipped（总19,615），TRX=`F:/kakou/artifacts/current/test-results/unit-full-current-20260919.trx`，30,923,093 bytes，SHA256=`fe69820440ee4cfd5dcd85ed3799ecfc71337bc81bc64d3c5f3109fd76246573`。新增的malformed completion回归在现有实现上直接通过，证明异常失败路径会释放共享响应预算，因此没有为未经复现的假设修改生产代码。5项skip仍为Windows上不适用/无法证明的Unix mode、reparse及descriptor-alias用例，不冒充已执行。
- 额外运行共享受限进程/BuildKit六模块回归时，首次101项中1项因Windows嵌套Python进程0.5秒启动窗不足而未创建后代完成标记；生产受限进程已按预期在截止期失败并回收其拥有的直接子进程。修复测试fixture而非生产边界：增加原子`descendant-started`握手，将测试启动预算改为2秒、后代自终止延迟改为3秒，并继续证明继承pipe不会延长调用截止期；不宣称或新增后代进程树隔离。相同选择最终101/101 passed，日志=`F:/kakou/artifacts/current/evidence/python-buildkit-bounded-process-tests-current.log`，18,970 bytes，SHA256=`60c113f078367a592c4a6006b5324ccde554c0fda38c359114734bce05c41f22`。
- Replay生产合同fresh通过，证据SHA256仍为`90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45`；tuple保持`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。NuGet direct/transitive fresh审计为23项目、0 vulnerable entries、stderr 0 bytes，JSON SHA256=`65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a`；`git diff --check` exit0。
- 真实任务仍由本机API进程PID `2632`监听`127.0.0.1:5199`；只读GET确认Job `f67d3dd5-e729-472a-8fda-789fd4977268`仍为`AwaitingApproval` / `SourceIntegration`，候选commit=`2a169e47115d952745ea78291a2c341187046086`，base/HEAD仍为`ac2cba30b3280cefa03412d53b127505e20f757d`。该唯一人工成果确认边界保持，不自行approve/cherry-pick；审批前不提交或改变HEAD，以免破坏候选集成基线。审批前补丁预检已验证：候选唯一parent精确等于当前HEAD，路径集合严格只有上述两文件，与MAIN当前tracked diff交集为空，`git apply --check --whitespace=error-all`通过。
- 当前本地决定性结果：18项Unit基线失败已全部关闭，完整Unit与受影响Integration、Replay及漏洞审计均有当前证据。下一里程碑是在保持API/候选基线的同时审查并整理MAIN未提交diff；成果确认后立即走现有审批API、验证源码集成，再精确暂存MAIN拥有文件并提交。GitHub仅作版本管理，外部CI/云发布/现场平台验收本轮未执行，既不以历史付款错误推断当前状态，也不以本地绿灯代替。**repository/local contract passed; live production acceptance pending**。
### 最新安全检查点（2026-09-19，真实任务终态集成与 Git 自动化身份闭环）

- 持续 Goal `01a00e63-580f-7010-b0d6-68cf861c34d3` 由工具回读为 `active`。用户已将 Agent 的常规源码开发、构建、测试、审查、非破坏性本机检查及普通 Git 版本管理交由 MAIN 自主推进；只有计费/账单、正式发布、用户或 CRM 数据、私钥/PFX/证书库以及不可逆系统操作仍需停下说明。本轮未创建 Goal、会话、助手、worktree、仓库副本或输出根，未修改 workflow/触发器、SDK pin、锁文件或 Replay tuple，也未触碰五个受保护的继承/协调 untracked 文件。
- 真实 TodoSample 任务 `f67d3dd5-e729-472a-8fda-789fd4977268` 已完成受控闭环：候选提交 `2a169e47115d952745ea78291a2c341187046086` 最终集成为 `45d404c07aaf2786c09184a89dd343ce02e88288`，parent 为 `ac2cba30b3280cefa03412d53b127505e20f757d`；Job 当前为 `Succeeded` / `Succeeded`、`isTerminal=true`、`lastEventSequence=51`、`decisionPhase=WorkspaceCleaned`，候选隔离路径已不存在。事件 44–51 保留了冻结状态不匹配安全退回、缺少 committer identity 时成功 abort、修复后重新审批、仓库集成及隔离工作区清理的完整证据；没有手改 Job JSON、清空 ledger、绕过状态合同或遗留 `CHERRY_PICK_HEAD`。
- Git 自动化身份已按生产边界修复：普通 commit 与 cherry-pick 显式使用固定身份 `Coding Agent <coding-agent@localhost.invalid>`，不读取、修改或冒充用户全局身份；环境策略只允许固定 bot identity，或“受控私有临时 index + 固定 bot identity”。真实第三次审批因运行中的 API 仍加载旧 Release 映像，仅在该次调用期间设置 repository-local bot identity，并在 `finally` 中恢复为空；六条临时 `assume-unchanged` 状态也已全部恢复。
- 冻结 RED 为 0 passed / 1 failed，TRX=`F:/kakou/artifacts/current/test-results/git-cherry-pick-identity-red-20260919.trx`，SHA256=`df52a270206a871b7db5594bf91e47616e82691cc0f776ab90753325d2bd6732`。相同 GREEN 为 2/2，TRX=`F:/kakou/artifacts/current/test-results/git-cherry-pick-identity-green-20260919.trx`，SHA256=`979a7a38bf15b94651d45d2b4985310076fc31178a4eeb15bddab77b2bbbe6f6`；两个完整相关 Unit 类为 59 passed / 4 个 Windows 不适用 skip，SHA256=`c776483affa4c32dbc464b8e61b308b6a75c58849e439b6e43cc271680fbbdd9`。
- MAIN 的 16 个产品/测试文件已精确提交为 `d215901a989d3227cc7bfe96a319f6f470a450a3`（`fix(agent): harden model transport and source integration`），author/committer 均为固定 Coding Agent bot，未使用 `git add .`。该提交同时保留已经验证的 OpenAI response-buffer lease/disposal、模型目录单调时钟缓存、Semantic Kernel structured-output/模型参数合同、workflow 静态合同及 bounded-process fixture 修复。
- 当前验证证据：TodoSample 21/21（SHA256=`883393c69b3cf82bc0625b7760a255ca33cd50c723012a3e0a00415aa0506642`）；审批相关 Integration 144/144（SHA256=`07a60deb3c434d7925a979af9be5abd94ce97225d7ebc96456efc6e0b0203574`）；完整 Unit 最近证据 19,610 passed / 0 failed / 5 skipped；Python bounded-process/BuildKit 101/101；Replay 通过且 tuple 保持 `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`；NuGet direct/transitive 审计覆盖 23 个项目、0 vulnerability entries、stderr 0 bytes，JSON SHA256=`031c0bcc5c55ca748e87c9b1efbb6f42577e09570eabe7b581f0d3aace3ead7e`。`CodingAgent.Infrastructure` 与 TodoSample Release build 均为 0 warning / 0 error。
- 完整 Solution Release 复建尚未标绿：本机 API PID `2632` 仍监听 `127.0.0.1:5199` 并加载旧 Release 映像，锁住 API DLL 后产生 MSB3021/MSB3027；改写 `BaseIntermediateOutputPath` 的替代尝试因没有对应 `project.assets.json` 布局失败，也不能计为成功。停止/重启该 API 的复合命令曾被执行策略拒绝，因此没有换工具绕过或重复同一拒绝；这不影响上述已完成的定点构建/测试证据，但完整 Solution Release 仍明确为未验证。
- 下一里程碑缺口来自真实失败暴露的 durable 审批幂等重试不可达：`SafeToRetry` 会把 Job 重置到 `AwaitingApproval`，旧 `DecisionIdempotency` ledger 仍保留；同 key 只 exact-replay 失败快照，新 key 又被判 decision conflict，而 Production 强制 mutation key。下一步先为 File 与 SQL 存储冻结失败复现，再设计不清历史 key、不破坏 exact replay、不放开 Production key 要求的显式 retry generation/operation 合同，随后执行相关 Unit、Integration、SQL 合同、Replay 与 NuGet audit。不得通过手改 Job JSON、清空 ledger、关闭 key 要求或 Production unkeyed 路径绕过。
- GitHub 仅作版本管理；首发为 Windows 本机部署。外部 CI、云发布、Azure/GHCR/Kubernetes/OIDC/Sigstore 等现场验收本轮未执行，既不以历史付款错误推断当前状态，也不以本地绿灯替代。**repository/local contract passed; live production acceptance pending**。


### 当前安全检查点（2026-09-19，durable 审批重试与 SQL 持久化闭环）

- 本轮在原持续 Goal（状态实查为 `active`）和原分支 `codex/sql-fixture-cleanup-reliability` 上继续；基线 HEAD 为 `369c2d9c29d0e8f7ce2af5abdaac7ae5c7c80e49`。没有新建 Goal、任务、助手、worktree、仓库副本或输出根，没有修改 workflow/触发器、SDK pin、锁文件或五份受保护的继承/协调 untracked 文件。
- 已关闭真实任务暴露的 durable 审批幂等重试不可达：`ApprovalCheckpoint` 现在维护单调 `DecisionRetryGeneration` 与仅含 principal-scoped digest/operation identity 的 append-only history；`SafeToRetry` 只推进代际并清除当前尝试意图，不清空旧 key。File 与 SQL 存储均允许当前代际的新 key、保持历史代际 exact replay，并拒绝跳代、同代换 key、历史 digest/operation 漂移及无授权第二决定；Production mutation key 要求、fail-closed 冲突语义和既有 Replay tuple未放宽。
- SQL durable 路径新增 `agent.AgentJobDecisionIdempotencyLedger`，以 key 为主键、`(JobId, RetryGeneration)` 为唯一代际、可选 operation identity 唯一，并由 FK/check/collation 及 schema validator 精确校验。legacy `AgentJobs` JSON→关系列迁移后加入 batch 边界，导入已有当前 key 时同步生成 generation 0 ledger；没有删除历史 ledger 或通过手改 Job JSON 绕过状态合同。
- Conversation SQL 初始化的两个 check constraint 期望已按 SQL Server 实际规范化 definition 精确修正，仍为完整字符串等值比较，不改成片段匹配。幂等 replay 命中时先完整释放 `SqlDataReader`/command scope，再提交 transaction，关闭“已有打开 DataReader”真实运行时失败；共享 fixture 的固定 digest 已按测试身份隔离，单个测试内同 key 语义保持不变。
- 新增 Manager 行为回归：仓库安全检查失败时必须回到 `AwaitingApproval`、`DecisionRetryGeneration` 从 0 增至 1、清除 operation/timestamp/phase/decision、追加 `approval.retryable-failure`，且不执行 cherry-pick、workspace 删除或 journal transition。测试 double 默认行为未改变。
- 当前验证：受影响 Integration（`AgentJobStoreTests`、`SqlServerAgentJobStoreTests`、`SqlServerActionJournalSchemaValidatorTests`、`SqlServerConversationMemoryTests`）376/376；`SqlDurableApproval_*` 15/15；排除受保护 `DurableAgentJobManagerTests.LeaseDeadline.cs` 中 6 个方法对应的 21 个失败实例后，完整其余 Manager 629/629。Debug Integration build 0 warning / 0 error。SQL 测试仅使用随机 `CodingAgentStoreTest_*` fixture 数据库，并由 teardown 删除；进程级 SQL 环境变量已恢复。
- 必须保留的未闭合证据：完整 `DurableAgentJobManagerTests` 首轮为 655 total / 634 passed / 21 failed，失败全部来自受保护的继承未跟踪 `DurableAgentJobManagerTests.LeaseDeadline.cs`；MAIN 未修改、暂存或删除该文件，因此不能声称完整 Manager 全绿。完整 Solution Release 也未重跑：PID 2632 仍加载旧 Release API 并锁定默认输出，既有停止/重启复合操作曾被执行策略拒绝，本轮没有换工具绕过该具体拒绝。
- Replay 当前 raw-byte manifest SHA-256 精确为 `bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`，正式 preflight exit 0；冻结 tuple 保持 `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。NuGet `--vulnerable --include-transitive --no-restore` fresh 审计覆盖 23 项目/23 frameworks，direct 0、transitive 0。
- 下一决定性动作是最终 owned diff 审查、`git diff --check`、精确暂存本节列出的产品/测试/唯一计划文件并提交、推送 GitHub 版本仓库；禁止 `git add .`，继续排除五份受保护 untracked。GitHub 仅作版本管理；外部 CI、云发布、Azure/GHCR/Kubernetes/OIDC/Sigstore 及真实生产 rollout 本轮未执行，不以本地结果替代。**repository/local contract passed; live production acceptance pending**。


### 当前安全检查点（2026-09-19，完整 Integration 分诊与 revocation 生命周期闭环）

- 本轮在原持续 Goal（状态实查为 `active`）、原分支 `codex/sql-fixture-cleanup-reliability` 和已推送基线 HEAD `d9def335dafb50ffbbfafd3ce671249ef43fb173` 上连续推进；没有新建 Goal、任务、助手、worktree、仓库副本或输出根，没有修改 workflow/触发器、SDK pin、锁文件、Replay tuple 或五份受保护的继承/协调 untracked 文件。用户已明确授权 MAIN 自主执行日常源码、测试、构建、审计和普通 Git 操作，本轮未再把逐命令确认当作停工门槛。
- 新的完整 Debug Integration 分诊基线（排除受保护 `DurableAgentJobManagerTests.LeaseDeadline.cs` 中 6 个方法，强制本机 SQL）为 `8428 total / 8266 passed / 154 failed / 8 skipped`，耗时 25m08s。该结果是修复前真实基线，不冒充当前全套已绿；SQL 环境变量 `CODING_AGENT_SQL_TEST_MASTER_CONNECTION` 与 `CODING_AGENT_REQUIRE_SQL_TESTS` 在运行后均恢复为未设置。
- 已闭合其中 10 个 SQL 合同陈旧断言：durable retry procedure 现精确冻结 3 个 fail-closed decision-conflict 出口、共 6 个 disposition 出口；四个强化后的 canonical check-definition SHA-256 已更新；真实 SQL catalog 证明 `NOT FOR REPLICATION` check constraint 同时变为 untrusted，启动校验测试现要求同时拒绝 replication exemption 与 trust 违规并验证 teardown 恢复。四个受影响类在本轮强制本机 SQL 验证中 `63/63` 通过；环境变量恢复后最终默认环境复跑为 `60 passed / 0 failed / 3 configured-SQL skipped`，没有放宽 definition 等值、startup fail-closed 或数据保留合同。
- 已关闭 `SqlServerCommandApprovalOperatorCredentialRevocationSource` 的 semaphore disposal 竞态：生命周期锁先关闭新准入并登记已开始调用，已获准的真实 SQL owner 保留原 caller/deadline 语义，排队调用在取得 gate 后、进入 SQL 前以 `ObjectDisposedException` 失败；只有所有 owner/waiter 退出后才销毁 gate。冻结复现由 `2/6` 提升为 `6/6`，连续十轮压力复跑 `60/60`，更广 revocation 选择 `47 passed / 0 failed / 1 skipped`；唯一 skip 是需真实配置 SQL 的 ledger 测试，不能算现场 SQL 通过。telemetry queue/query in-flight 均回到 0，未删除、跳过或放宽历史失败测试。
- 当前验证 Gate：受影响文件 `dotnet format --verify-no-changes --include ...` exit 0；`git diff --check` exit 0；Replay production contract validator exit 0，冻结 tuple 仍为 `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`；NuGet `--vulnerable --include-transitive --format json --no-restore` exit 0，覆盖 23 个项目/framework，direct 0、transitive 0。全仓 `dotnet format --verify-no-changes` 仍因大量与本轮无关的既有 tracked 格式差异 exit 1；本轮没有越权批量格式化或把该历史失败写成通过。
- 完整 Integration 尚未在这 14 个已定位失败闭合后重跑，因此不能用算术推断剩余失败数；Kubernetes artifact 缺失、历史 Windows TLS、Docker live skip、真实模型/恢复/用户确认、受保护 LeaseDeadline 21 项边界及 Release 输出锁仍分别保留。下一决定性动作是精确暂存本节 owned 产品/测试/文档、提交并推送 GitHub 版本仓库，然后从剩余真实失败选择一个可复现的里程碑关键缺口继续，不转回无限规划。GitHub 仅作版本管理；未执行云 CI、云发布、Azure/GHCR/Kubernetes/OIDC/Sigstore 或真实生产 rollout。**repository/local contract passed; live production acceptance pending**。
### 当前安全检查点续跑（2026-09-19，Integration 契约夹具闭环）

- 已推送基线 HEAD `e5b186c65d113cc9f107d391d9f8d3c7b9aa6077` 上完成一次新的完整 Debug Integration（继续排除受保护 `DurableAgentJobManagerTests.LeaseDeadline.cs` 中 6 个方法，强制本机 SQL）：`8428 total / 8280 passed / 140 failed / 8 skipped`，耗时 23m47s。证据 `F:/kakou/artifacts/current/evidence/integration-full-current.trx`，14,588,585 bytes，SHA256=`585eb7866c41b718bb1d777e5350312aaba587d0e7aa31b50a6c9c64f294aeda`。相对前一真实基线减少 14 项失败，但该结果仍是本轮后续三个本地修复之前的全套快照；不以算术推断当前剩余失败数。SQL 测试连接仅置于测试子进程，运行结束后两个 SQL 环境变量均已核实为未设置。
- 已修正 `SqlServerAgentJobDecisionMetadataSourceContractTests` 对已重命名持久化候选变量的陈旧精确字符串，同时保留“完整响应先验证、再写事件、最后提交事务”的顺序断言。冻结复现 `1/1` 通过，类回归 `4/4` 通过；TRX 分别为 `decision-metadata-source-contract-frozen.trx`（SHA256=`3f813607e2c9ffb47d12878b22bdad56f4de22237274b8d10625c888a85d03b2`）和 `decision-metadata-source-contract-class.trx`（SHA256=`12a5c8a2910b5770f3788b0f1d4a77d52002cb5684eb3028cf66c42580183c25`）。未改生产事务顺序或弱化断言。
- 已闭合 `SqlServerAgentJobCommandApprovalSuspensionTests` 的同源 SQL 契约夹具漂移：冻结 RED 为 `0/2`，分别证明 suspend helper 缺少 project-scope 必填参数、operator 查询仍按旧签名调用；修复补齐 `ProjectScopeSchemaVersion`/`ProjectScopeSha256`，并使精确结果列冻结与当前 operator detail 合同一致（包含 project scope 和 decision authorization 摘要，不暴露命令、环境或路径等敏感列）。相同两项现 `2/2` 通过，完整类回归 `84/84` 通过；RED/固定/类回归 TRX SHA256 分别为 `e11a3a272402ea2b8940d4f8b0cd59a22f1e7de56b26a2e398327422e900c7e2`、`ff970fa6b5d2ad4a6c3fff15607bc36bbc84539e33e92a1a349a9d27f82a2598`、`bc2968214b8b8ae55c1ebb44ecf8e7d0dc739e6b4d69419f17e8aaa002543acb`。没有授予底表权限、放宽 ownership-chain 隔离或改变 fail-closed 行为。
- 本续跑仅修改上述两份 tracked 测试和本计划；没有修改生产源码、workflow/触发器、锁文件、SDK pin、Replay tuple 或五份受保护 untracked。两份 owned C# 文件的 `dotnet format --verify-no-changes --include ...` exit 0；Replay production contract validator exit 0，tuple 保持 `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`；NuGet direct/transitive fresh audit 覆盖 23 项目/framework，direct 0、transitive 0。完成最终 diff 检查后精确提交并推送；随后以完整 TRX 中 `SqlServerDurableOperationStoreTests` 的两个 current-CHECK fixture 冲突作为下一冻结复现候选，不处理 Kubernetes artifact 前置、不触碰受保护 LeaseDeadline 或 PID 2632/4664。GitHub 仅作版本管理，外部 CI、云发布和真实生产 rollout 未执行。**repository/local contract passed; live production acceptance pending**。

### 当前安全检查点续跑（2026-09-19，Durable operation 历史合同夹具闭环）

- 冻结复现 `LegacySchemaOne_IsRejectedWhileActiveButRemainsReadableAsTerminalHistory` 与 `PreviousSchemaThree_IsRejectedWhileActiveButRemainsReadableAsTerminalHistory` 在进入被测 store 行为前均被 `CK_AgentActionOperations_CommandExecutionContract` 拒绝，结果 `0/2`；证据 `F:/kakou/artifacts/current/evidence/durable-operation-legacy-schema-frozen-failing.trx`，17,136 bytes，SHA256=`7cb3b8d879b4051e018272276ea0c1471e906025d45de5206a2e8ec7286ec60a`。根因是夹具只降级 execution schema 到 1/3，却保留当前 Docker environment descriptor `v11`；SQL 的历史组合只接受 `v7`–`v10`，失败发生在历史可读/活动拒绝语义之前。
- 最小修复仅在同一测试的两个 UPDATE 中分别绑定正式协议常量 `LegacyDockerEnvironmentDescriptorContractId` (`docker/v7`) 与 `PreviousDockerEnvironmentDescriptorContractId` (`docker/v8`)；未使用 `NOCHECK`、未修改生产 SQL CHECK、未放宽 `IsStructurallyValid`/fail-closed 行为，也未改变 Replay tuple。相同两项现 `2/2 passed`，证据 `durable-operation-legacy-schema-fixed.trx`，4,678 bytes，SHA256=`92971d38c3ef4ed41344a2360588675f34d4d01cda7421a447add2c47ed229ad`；完整 `SqlServerDurableOperationStoreTests` 类回归 `43 passed / 0 failed / 0 skipped`，证据 `durable-operation-store-class.trx`，67,695 bytes，SHA256=`202f8244ff93175df83c77a715f989532a46007463d69aebda12a5febb3f652b`。SQL 强制变量只存在于测试子进程并在退出时清除；临时 fixture 数据库由既有 collection teardown 管理，没有访问用户/CRM 数据。
- owned C# `dotnet format --verify-no-changes`、`git diff --check` 与 Replay production contract validator 均 exit 0；tuple 保持 `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。NuGet direct/transitive `--no-restore` 审计覆盖 23 项目/framework，direct 0、transitive 0；证据 SHA256=`65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a`。五份受保护 untracked hash 未改变，本轮未触碰 PID 2632/4664、workflow、锁文件、SDK pin、证书或系统配置。完整 Integration 尚未在本修复后重跑，不能从旧 `140 failed` 快照算术推断当前失败数；下一步精确提交/推送本测试与计划，再从该 TRX 选择下一项可本机闭合且不属于 Kubernetes、受保护 LeaseDeadline 或外部现场的高价值失败。**repository/local contract passed; live production acceptance pending**。
### 当前安全检查点续跑（2026-09-19，Workspace checkpoint schema drift 夹具闭环）

- 从完整 Integration TRX 选取非 Kubernetes、非受保护 LeaseDeadline、可本机闭合的 `StartupValidator_RejectsWorkspaceCheckpointSchemaDrift`。相同理论测试冻结复现为 `6 passed / 1 failed`；失败参数试图将 `CleanupMode` 改成 `smallint`，已先删除 `CK_AgentWorkspaceCheckpoints_CleanupIntent`，但仍被依赖同列的 `CK_AgentWorkspaceCheckpoints_Lifecycle` 阻断，未进入 startup validator。证据 `F:/kakou/artifacts/current/evidence/workspace-checkpoint-schema-drift-frozen.trx`，19,151 bytes，SHA256=`9b3ecf10fd0edbceb932f47af0b2c2cd495b03621f80d1029e31d14ab10f40e7`。
- 最小修复只给该 drift fixture 增加显式删除 lifecycle CHECK，使非法列类型能够被注入并由被测 startup validator fail-closed 拒绝；没有修改生产 schema、validator、约束定义或断言。相同理论测试现 `7/7 passed`，证据 `workspace-checkpoint-schema-drift-fixed.trx`，12,946 bytes，SHA256=`dfce238144687de01d1c0d280768e9b6abe6b49c7d689a5ac4de539a5073235e`；完整 `SqlServerWorkspaceCheckpointStoreTests` 类回归 `23 passed / 0 failed / 0 skipped`，证据 `workspace-checkpoint-store-class.trx`，36,604 bytes，SHA256=`7ce5feeaa802b58c3a7d97a593d0d96b16d22e1fe06404949c2c8db284252d30`。
- 本轮 owned format、`git diff --check`、Replay validator 与 NuGet direct/transitive audit 均通过，23项目/framework、direct 0、transitive 0，Replay tuple 未变。上一闭环已本地提交为 `c223d8f4442493c305e30281b99973e16a970a45`；向 GitHub 版本仓库的首次 push 遭连接重置，一次有界重试又在 443 端口连接超时，远端仍为 `9470de1f49b8fe1f9e95dcfc46f4e1b87fbec8b2`。这是当前网络传输阻塞，不是测试/代码失败或计费结论；不循环轮询、不因此暂停本地开发，待出现可观察网络状态变化后再推送累计提交。五份受保护 untracked、PID 2632/4664、workflow、锁文件、SDK pin、用户/CRM、证书与系统配置均未触碰。**repository/local contract passed; live production acceptance pending**。

### 当前安全检查点续跑（2026-09-19，Replay LLM 状态合同计数闭环）

- 从旧完整 Integration TRX 选取 `SqlSource_LlmReplayContractsScanStatusesZeroThroughThreeAndRejectLegacyParserPrivately`。冻结复现为 `0 passed / 1 failed`：被测 SQL source 正确只扫描 LLM status 0–3，报告 `5` 个 LLM aggregate/record 且私密拒绝 legacy parser，但测试把 `ActiveRunCompatibilityUnprovable` 断言为 `5`，实际为 `6`；证据 `F:/kakou/artifacts/current/evidence/replay-llm-status-contracts-frozen.trx`，4,728 bytes，SHA256=`8c93040e7a97769ec10364deb92770a3a1bec0bcdd5205414ffaf576024c6c44`。
- Scanner 正式计数语义按每个含 active run provenance 的 aggregate record 累加：本例有 `1` 个 run record，加上被扫描的 `5` 个 LLM operation records，共 `6`。Unit 合同 `Scanner_ResumableLlmOperationsRequireExactReviewedReplayTuple` 已独立固定“每个 active LLM aggregate 均贡献该拒绝计数”。最小修复仅把该集成测试的精确期望从 `5` 改为 `6`；未修改生产 scanner、SQL status 范围、manifest/tuple、fail-closed 行为或后续 JSON 隐私断言。
- 相同冻结项修复后 `1/1 passed`，证据 `replay-llm-status-contracts-fixed.trx`，3,243 bytes，SHA256=`6997ea25351f27163aa0f59c81d62383b973cc135dfb626bdc89a95678afb938`；完整 `SqlServerReplayContractPreflightTests` 类回归 `27 passed / 0 failed / 0 skipped`，证据 `replay-contract-preflight-class.trx`，42,470 bytes，SHA256=`d8a1ed0c24ec2863b8c4b025c6e7e5126fa97fa574be149dafd062e8e4a09085`。临时 SQL fixture 数据库继续由 collection teardown 删除，没有访问用户/CRM 数据。
- 第一次验证误用默认 `bin/Release`，只得到 PID 2632 锁定 API 依赖的构建失败；没有停止、重启或修改该 Release 进程。随后复用既有 `F:/kakou/artifacts/current/build` 隔离 `ArtifactsPath` 完成上述构建与测试，没有创建新输出根。
- owned C# `dotnet format --verify-no-changes`、`git diff --check`、Replay production contract validator 均 exit 0；tuple 保持 `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`。NuGet direct/transitive `--no-restore` 审计覆盖 23 项目、vulnerable entries 0，JSON SHA256=`65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a`。五份受保护 untracked、PID 2632/4664、workflow、锁文件、SDK pin、证书及系统配置均未触碰；GitHub 网络没有可观察恢复，因此未重复 push。下一步精确提交本测试与计划，并继续从旧完整 Integration TRX 选择下一个本机可闭合高价值缺口；旧 `140 failed` 快照不用于算术推断当前剩余失败数。**repository/local contract passed; live production acceptance pending**。

### Current safe checkpoint (2026-09-19): Event Archive owner preservation and SQL fixture pool closure

- The SQL Event Archive source previously read Job and Events but not the resource owner, so a restored snapshot could fall back to the local-development owner and owner drift between the two reads was absent from the candidate digest. The minimal production repair adds TenantIdSha256 and PrincipalIdSha256 to the schema probe, discovery/load reads, and metadata digest; it rejects empty or non-canonical lowercase SHA-256 owner values. The restore target also writes the original owner through explicit SQL parameters. Replay identity and fail-closed behavior were not weakened.
- Added CandidateDigest_IncludesOwnerIdentity and the real-SQL SqlSource_PreservesOwnerThroughSelectOnlyDiscoveryAndLoad regression. The owner-focused run passed 2/2: event-archive-owner-source-current.trx (4,477 bytes, SHA256 c3dcddbde687f7d8001d15b25ea2b87acba2f295a7748bc8f514c6aba6e40118). The full Event Archive Restore SQL class passed 26/26: event-archive-restore-sql-current.trx (41,009 bytes, SHA256 05dc11e29e6412271344ef9448fc53b0a2d0b80bf73b5722c7278a03823eb33f). The source under test used an independent recovery/select-only login; the administrator identity was used only to create, seed, and tear down the isolated fixture database. No user/CRM data was accessed.
- The first combined five-class SQL regression was 101 passed / 3 failed. All three failures were the same cross-collation fixture: its file-growth connection remained in the exact connection pool, preventing ALTER DATABASE ... COLLATE from acquiring exclusive access. The minimal fixture repair clears only that exact connection string pool; it does not clear all pools or change production logic. The frozen three cases now pass 3/3: ledger-cross-collation-pool-repair-current.trx (6,485 bytes, SHA256 67e4df8e7a98610f25c820b75e0bb22dcd3294cb82dbbb9298a0ddc6e6a7218b). The five-class regression now passes 104/104 with 0 failed and 0 skipped: cryptographic-affected-sql-regression-current.trx (163,567 bytes, SHA256 48c427deb3b700a62f011fd14309a71aaa66a5916d19f04e2c723f240971c352).
- A build targeting default bin/Release failed only because the already-running API at PID 2632 locked its assemblies; the process was not stopped, restarted, or overwritten. Reusing F:/kakou/artifacts/current/build, the complete solution Release build with warnings as errors completed with 0 warnings and 0 errors. Evidence: release-build-current.log (3,389 bytes, SHA256 5fbd71c3cae4a7978b588d2bb2bd237797442c8c32854954b34db7b4b7060228). Owned C# formatting and git diff --check pass.
- The Replay production validator exits 0. The tuple remains openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec. The NuGet --vulnerable --include-transitive --no-restore audit covers 23 projects/frameworks with 0 direct and 0 transitive vulnerable entries: nuget-vulnerability-audit-current.json (5,609 bytes, SHA256 65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a). F:/kakou/artifacts/current currently contains 6,967 files and 1,296,719,980 logical bytes (about 1.208 GiB), below the 10,000,000,000-byte limit; it remains active build/evidence and is not disposable.
- The five protected untracked files, workflows, lock files, SDK pin, certificates, system configuration, and user/CRM data were not touched. The next action is exact-path staging of the 19 MAIN-owned tracked business/test changes plus this plan, staged-diff review, and a local commit. GitHub remains version management only; without observable network recovery, do not loop on push. repository/local contract passed; live production acceptance pending.

### Current safe checkpoint (2026-09-19): Commit Retention SQL startup contract closure

- The frozen `SqlServerCommitRetentionStartupValidatorTests` baseline was 43 total / 27 passed / 16 failed. The root cause was an object-level `DENY CONTROL` masking the runtime schema `VIEW DEFINITION` grant and, for the recovery auditor, masking the reviewed `SELECT` grant. The schema now omits only those conflicting `CONTROL` denies while retaining explicit data/DDL denies. Isolated SQL probes confirmed runtime `SchemaViewDefinition=1`, `RetentionControl=0`, `RecoveryControl=0`; the recovery role/auditor authority regression and ownership-chained runtime procedure access pass.
- Once metadata became visible, source-form predicate fragments were proven incompatible with SQL Server catalog rewrites such as `BETWEEN`, `IN`, `NOT LIKE`, `NOT IN`, and arithmetic parenthesization. Both Commit Retention validators now compare SHA-256 of the complete `SqlServerDefinitionNormalizer` output for every reviewed CHECK constraint. This is stricter than partial fragment matching: any normalized constraint-definition drift fails closed and reports expected/actual fingerprints. The column-permission escape regressions now grant the column to `coding_agent_runtime`, the principal level at which SQL Server actually permits a column GRANT to override the object DENY; a direct user grant under the role DENY was not an effective escape.
- The identical complete SQL class now passes 43/43 with 0 failed and 0 skipped: `commit-retention-startup-fixed-current.trx` (74,310 bytes, SHA256 `9a78af27a127712af6059b00557177e34ceacc0ba95e6af4014eefbfa355b4b3`). The focused three-case repair passes 3/3: `commit-retention-startup-three-repair-current.trx` (6,185 bytes, SHA256 `559703fe5bbd10fcdc5aab3a4b8f48f42f051474dc76f2751de70ae4e11f337d`). Runtime permission validation passes 53/53: `sql-runtime-permission-validator-current.trx` (82,901 bytes, SHA256 `9a47f5bd7e8f9d6ec9e1062fe1ea083bccc388c0413450428cfa4b09810086c4`). Recovery permission plus retained-reference store regression passes 23/23: `commit-retention-permission-store-regression-current.trx` (37,617 bytes, SHA256 `ac98394c42638a22f8713edde406d9bc6a5cd424be6aefdc6cb1523d5e21436b`).
- Changed C# formatting and repository `git diff --check` pass. The complete solution Release build with warnings as errors passes with 0 warnings / 0 errors: `release-build-current.log` (3,389 bytes, SHA256 `f5bdf8e3da7d8607c72eca5fe859fda91590894a15882ec94c4c578c82b16af3`). Replay production validation exits 0 and the tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. NuGet direct/transitive `--no-restore` audit covers 23 projects with 0 vulnerable entries: `nuget-vulnerability-audit-current.json` (5,609 bytes, SHA256 `65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a`).
- All isolated catalog/permission probe databases were removed; no probe database remains. The existing API PID 2632 remains running and was not stopped, restarted, or overwritten. `F:/kakou/artifacts/current` contains 6,973 files and 1,297,011,673 logical bytes, below the 10,000,000,000-byte cap and still active evidence/build state. The five protected inherited untracked files, workflow, lock files, SDK pin, certificates, system configuration, and user/CRM data were not touched. Next action is exact-path staging, staged-diff review, and one local commit; without observable GitHub network recovery, do not loop on push. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-19): SQL migration publication and durable handle idempotency closure

- The frozen pair `remaining-sql-two-freeze.trx` was 0/2. `DeadlineTriggerMigration_PublishesAtomicallyBeforeCommit` had two fixture defects rather than a weakened database contract: `SET LOCK_TIMEOUT` shared a batch with the blocked `UPDATE`, so compilation could wait behind the migration Sch-M lock before the session timeout was established; and the batch search accepted a `COMMIT TRANSACTION;` embedded inside a stored-procedure body instead of the standalone outer schema commit. The test now sets the 1-second lock timeout on the already-open session before sending the update, uses a bounded 10-second client timeout, and finds only the standalone commit after the trigger batch. The frozen reproduction passes 1/1: `deadline-trigger-migration-fixed-current.trx` (3,135 bytes, SHA256 `467d7b143bea8b5ae12a115cf1bb4acbc95bb559e6f9c637eff9a740a17c0515`); the complete `SqlServerLlmOperationStoreTests` class passes 33/33: `llm-operation-store-class-current.trx` (51,298 bytes, SHA256 `8281467dbd89d271c22485b549e42633f736d9cb81d097df1bf26586af3433f5`).
- `PrepareRunAttempt_FreezesDurableContract_AndRejectsIdCollisions` compared the complete returned record even though `ServerNow` is documented as the SQL statement observation time and therefore legitimately changes on each attach. The revised assertion remains fail-closed for the durable contract: it requires exact record equality after substituting only the second observation timestamp, requires both timestamps, and requires the later attach observation not to move backwards. It does not ignore any durable identity, deadline, status, finalization, or frozen LLM-budget field. The identical reproduction passes 1/1: `action-journal-durable-contract-fixed-current.trx` (3,144 bytes, SHA256 `c8dff75138c0632de67212ba8af2e8e0a2244432caee1040d539f40325230b67`); the complete `SqlServerActionJournalTests` class passes 52/52: `sql-server-action-journal-class-current.trx` (83,635 bytes, SHA256 `78115adafabde85131d575847bf157fa2fc78f1a5436e2fce10e9b5e48e58804`). The two original frozen selections now pass together 2/2: `remaining-sql-two-fixed-current.trx` (4,603 bytes, SHA256 `e92e1d0d76bd975f6032befafb29a383908359fd0e6ba39eed6b89bbf4ecd4f8`).
- Exact-file `dotnet format whitespace --verify-no-changes --no-restore` for the two owned changes and repository `git diff --check` pass. A separate full-solution format probe still reports widespread pre-existing whitespace debt in unrelated files; those findings were not modified or silently presented as this checkpoint's failure. The complete solution Release build with warnings as errors passes with 0 warnings / 0 errors: `release-build-current.log` (3,389 bytes, SHA256 `4783364d753b4145d2a41a1c6050d401fe64763cf91d9e3c6a289d439491281c`).
- Replay production-contract validation exits 0: `replay-contract-validator-current.log` (55 bytes, SHA256 `90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45`). The tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. NuGet `--vulnerable --include-transitive --format json --no-restore` covers 23 projects with 0 vulnerable entries: `nuget-vulnerability-audit-current.json` (5,609 bytes, SHA256 `65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a`); stderr is empty. This cached audit does not independently attest fresh advisory-feed availability.
- `F:/kakou/artifacts/current` contains 6,983 files and 1,297,311,694 logical bytes (about 1.208 GiB), below the 10,000,000,000-byte cap and remains active build/evidence state. The default Release API PID 2632 remains running and was not stopped, restarted, or overwritten. No disposable project copy or new output root was created. The five protected inherited untracked files, workflows, dependency/lock files, SDK pin, certificates, system configuration, and user/CRM data were not changed.
- The complete Integration suite has not been rerun at this checkpoint; current remaining-failure count must not be inferred from the old suite by subtraction. Historical Windows TLS/OTLP failures, Kubernetes artifact applicability/evidence, live provider/recovery execution, local deployment runtime acceptance, and final user confirmation remain pending. Next milestone is exact-path commit of this bounded repair, then one current remaining delivery-critical reproduction from the preserved baseline rather than reopening already closed items. **repository/local contract passed; live production acceptance pending**.
### Current safe checkpoint: OTLP helper request cancellation reliability and storage gate

- The bounded helper run completed with **4 passed / 1 failed** across request body/header admission, unexpected worker exit, owned-process disposal, and cancellation recovery. The sole failure was the cancellation test fixture: its 500 ms timer could expire before the pinned Node helper completed startup and opened the intentionally stalled TLS connection. Production cancellation behavior was not proven defective by that result. The test now waits for the server-side TCP accept and then explicitly cancels while the TLS handshake is stalled, preserving the intended assertion that a subsequent request succeeds through the same live helper PID. The changed file remains UTF-8 without BOM and LF-only; repository `git diff --check` passes.
- No rebuilt result is claimed for that repair yet. The previously built five-test selection remains 4/5, and no old green result is substituted for the pending identical rerun. Static worker syntax validation using the pinned Node executable passes, and `python -B tools/ci/validate_replay_contract_preflight.py F:/kakou` exits 0 with `Replay contract preflight production contract passed.` The frozen Replay tuple is unchanged.
- A fresh pre-build budget check correctly failed closed. A bounded, non-reparse inventory measured `F:/kakou/artifacts/current` at **2,223,440,232 logical bytes** (about 2.071 GiB), above the approved 1.5 GiB stop line. The later `runtime` and `test-results` directories also make the original five-role budget reader return `unexpected-root-entry`; this is a real plan/gate drift and is not bypassed by running `dotnet` directly.
- Ten superseded, unreferenced OTLP build directories under `F:/kakou/artifacts/current/build` were verified as Agent-owned, inactive, regular directories with no running process command-line reference. Their measured total is **749,620,574 logical bytes**: `otlp-validator-tests`, `otlp-helper-frozen-green`, `otlp-helper-probe2`, `otlp-helper-targeted`, `otlp-presentation-trust-separation`, `otlp-helper-probe`, `otlp-helper-green`, `otlp-frozen-red`, `otlp-validator-compile`, and `otlp-helper-compile`. The exact native PowerShell recursive deletion was rejected by the execution layer before any deletion; actual removed paths and bytes are therefore **0**. The operation was not retried through another tool, helper, or smaller fragments.
- The budget reader drift is repaired without increasing the approved 2 GiB total or 1.5 GiB stop line. `runtime` is charged to the existing `tmp` role and `test-results` to `evidence`; 128 MiB is transferred from the build role to evidence, resulting in role caps of build 1408 MiB, tmp 256 MiB, home 64 MiB, NuGet HTTP 128 MiB, and evidence 192 MiB. Unknown root entries, aliases that collectively reach a role cap, total-stop thresholds, reparse points, incomplete scans, and metadata failures remain fail-closed. `python -B -m unittest tools.ci.tests.test_local_build_budget -v` passes **38/38**. The live reader now recognizes all seven current directories and stops at the total threshold; its partial lower bound was 1,610,735,818 bytes, so it still does not permit a build.
- Related no-build checks also pass: the Node-helper bundle staging suite is **102/102**, pinned-worker syntax validation exits 0, and the runtime identities remain worker SHA-256 `1837dac80c940aea4b788bd998d5d38dfe3a3666ca5ec11bb15964ac3f4a979b` at 13,715 bytes and Node SHA-256 `5c976096e04e5c2c1f091938926234cc9fbebfe9787ddd149351b3b0ecc707b5`. These checks do not replace the pending .NET rebuild or tests.
- The current blocking fact is storage-policy execution, not missing user authority, GitHub billing, Hyper-V, SQL metadata, certificates, or a routine engineering decision. Source work and non-output checks continue, but Release rebuild, identical five-test rerun, complete OTLP trust-separation class, fresh 23-project direct/transitive NuGet vulnerability audit, and final affected regression remain pending until the approved output root is below its stop line. The default Release API PID 2632 was not stopped, restarted, or overwritten; protected inherited untracked files and user/CRM data were not touched. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21): bounded cancellation control and resumed storage audit

- The persistent Goal was resumed as `active`; this is the first fresh audit of the prior storage blocker, not reuse of the old blocked count. All ten previously identified superseded OTLP build directories still exist. The current authoritative budget reader returns `status=stop`, `reason=total-stop-threshold`, with a partial lower bound of 1,610,735,818 bytes against the unchanged 1,610,612,736-byte stop line. No build, restore, test run, deletion, alternate output root, process stop, or protected-file change was attempted. PID 2632 and the current local runtime owned by PID 30192 remain untouched.
- Focused source review found a same-milestone reliability defect: after caller cancellation, the control-frame write used `CancellationToken.None`, so a busy or wedged IPC write gate could prevent the caller's cancellation from completing indefinitely. `AgentOtlpNodeHttpHandler` now gives the cancel/control exchange one bounded two-second token linked to worker lifetime. If that control exchange cannot complete, the session fails closed and breaks its owned worker rather than being silently reused.
- `WindowsNodeHelperCancellationFailsClosedWhenControlChannelIsBusy` is added as a deterministic regression. It holds the real session write gate only after the helper has opened the intentionally stalled TLS connection, cancels the request, requires caller completion within five seconds, and verifies the owned worker reaches the stopped/exited state. This supplements rather than weakens the existing test that proves ordinary cancellation preserves the same healthy helper PID.
- The changed handler is SHA-256 `86bb2fd9e0ed4c4faf7baa1d34ca8b0f1b2c6a506f634d038c1e8b66f8e6c342`; the changed trust-separation test is SHA-256 `f48019e36e533dc8928d55faba5e4043ec6f214a4be128b606cfdd15b448b234`. Both are UTF-8, LF-only, without BOM. `git diff --check`, Replay contract preflight, and pinned-worker `node --check` pass. A standalone in-process Roslyn syntax parse was attempted but could not load the pinned SDK assembly into the existing PowerShell load context (`manifest definition does not match`); it is not counted as verification and was not retried through a generated project.
- The pending authoritative verification is now the rebuilt six-test cancellation/bounds/lifecycle selection, followed by the complete trust-separation/security/validator regressions and fresh 23-project direct/transitive NuGet vulnerability audit. Those remain unexecuted until the approved output root is below its stop line; no historical result is substituted. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21 continued): atomic helper publication during disposal

- The second resumed storage audit is unchanged: all ten superseded OTLP build directories still exist and the authoritative reader again stops at 1,610,735,818 observed bytes against the unchanged 1,610,612,736-byte stop line. This is not counted as new build evidence and no deletion or alternate output was attempted.
- Focused lifecycle review found a distinct process-custody race in `GetSessionAsync`: `Dispose` could set the handler disposed while `_session` was still null, after which an in-flight `WorkerSession.CreateAsync` could publish the new session and leave its owned helper outside the dispose exchange. Session publication now uses `Interlocked.CompareExchange`; disposal is rechecked after publication; a session published into a disposed handler is atomically withdrawn and disposed; and every startup failure atomically removes/disposes any published session before rethrowing. The handler remains permanently poisoned after failed startup, preserving the existing fail-closed contract.
- `WindowsNodeHelperDisposeDuringStartupDoesNotPublishWorker` is added. It observes the real startup gate held while no session is published, disposes the transport in that exact window, requires `ObjectDisposedException`, requires the private session slot to remain null, and requires that no request reaches the listening network boundary. The existing established-session process-reaping regression is retained unchanged.
- Current focused identities are handler SHA-256 `3e40f0e34908dc6fd6282cf366aa351a5c98522e0fa0dfe1a237796e1c809ff4` and trust-separation test SHA-256 `aa25cb4c310aa665b9ca2a0a5b67263f7b85366d6c54236a76c2852dcb094fe4`; both remain UTF-8, LF-only, without BOM. `git diff --check`, Replay preflight, and pinned-worker syntax validation pass. A no-output focused `csc` check was attempted, first exceeding the Windows command-line limit with the full reference set and then being rejected because Roslyn does not accept the Windows null device as `/out`; neither attempt created an artifact or counts as compilation evidence.
- The next authoritative execution remains one Release rebuild in the approved current output, followed by the eight request-bound/cancellation/lifecycle/protocol-integrity cases, complete trust-separation/security/validator regressions, and fresh 23-project direct/transitive NuGet audit. They remain unexecuted while the budget gate is stopped. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21 continued): zero-disk Roslyn compilation

- The latest authoritative storage result remains stopped at 1,610,735,818 observed bytes against the unchanged 1,610,612,736-byte stop line; this checkpoint did not rerun or bypass that Gate, delete anything, create another output root, or touch the protected runtime processes. A first zero-disk attempt reached Roslyn emit with no C# diagnostics but Roslyn rejected a named-pipe `/out` target with CS2012; the pipe received zero bytes and no artifact was created.
- A collectible isolated `AssemblyLoadContext` then loaded the pinned SDK Roslyn 5.9.0 assemblies without colliding with PowerShell's Roslyn 5.0 runtime. `CodingAgent.Api.GlobalUsings.g.cs`, `AgentOtlpTlsMaterialFileReader.cs`, and the current `AgentOtlpNodeHttpHandler.cs` compiled and emitted successfully to a `MemoryStream`: 29 pinned framework references, `Success=true`, 51,712 emitted bytes, no warning/error diagnostics (only eight hidden CS8019 unused-global-using diagnostics). The stream was disposed and the load context unloaded; no DLL, PDB, project, script, log, directory, or cache was written.
- The current `OtlpPresentationTrustSeparationTests.cs` was separately type-checked with its generated global usings and linked `RepositoryTestPaths.cs` against the existing `otlp-helper-security` build contract and the installed net10.0 reference packs. It also emitted to memory successfully: 388 de-duplicated references, `Success=true`, 106,496 emitted bytes, zero errors. Its 613 CS1701 reference-unification warnings come from using existing copied package binaries for a no-build compatibility check, so this evidence proves focused source/type compatibility only and is not represented as an authoritative project build or test execution.
- These checks close the immediate risk of accumulating syntactically or semantically uncompilable handler/test edits while disk output is stopped. They do not execute the two new concurrency regressions, do not replace the required Release rebuild, full affected suites, or fresh 23-project direct/transitive NuGet vulnerability audit, and do not establish external CI or live deployment acceptance. Goal status remains active because this turn produced new compile evidence rather than repeating the same blocker. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21 continued): real helper busy-cancellation execution

- Without reopening the stopped build-output budget or creating a project/output directory, the current `AgentOtlpTlsMaterialFileReader.cs` and `AgentOtlpNodeHttpHandler.cs` were compiled with the pinned Roslyn 5.9 toolchain into a 60,416-byte `MemoryStream` harness. The harness used the fixed Node input `F:/kakou/artifacts/current/tmp/node-helper-v24.20.0-inputs/node.exe` (SHA-256 `5c976096e04e5c2c1f091938926234cc9fbebfe9787ddd149351b3b0ecc707b5`) and repository worker `src/CodingAgent.Api/OtlpTransport/agent-otlp-node-worker.cjs` (SHA-256 `1837dac80c940aea4b788bd998d5d38dfe3a3666ca5ec11bb15964ac3f4a979b`) to exercise an actual owned helper process while the control-write gate was deliberately busy.
- The real-process result passed the bounded cancellation contract: caller cancellation returned after 2,027.8831 ms, below the frozen five-second ceiling; the session reported stopped; owned Node PID 10308 was reaped and confirmed exited. This directly exercises the repaired two-second fail-closed cancel/control path rather than merely compiling it. An earlier harness-only cleanup-order error attempted to inspect `Process.HasExited` after disposing the `Process` object; the transient in-memory harness was corrected and rerun, and that error is not attributed to production code.
- `F:/kakou/artifacts/current/tmp` was measured immediately before and after the successful execution at 2,071 files, 4,394 directories, and 122,260,768 logical bytes; all three values were unchanged (`ScratchUnchanged=true`). No DLL, PDB, project, fixture, script, log, cache, or new directory was written, and no fixed helper process remained. This is current process-level evidence for `WindowsNodeHelperCancellationFailsClosedWhenControlChannelIsBusy`; it is not a substitute for the authoritative Release rebuild, the committed xUnit case, complete affected suites, fresh 23-project NuGet direct/transitive vulnerability audit, external CI, or live deployment acceptance.
- The next zero-disk decisive check is the current-source startup/dispose publication race represented by `WindowsNodeHelperDisposeDuringStartupDoesNotPublishWorker`. Formal project validation remains queued behind the unchanged storage Gate and must resume in the fixed order already recorded when that Gate reports `continue`. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21 continued): process-backed startup/dispose publication race

- The second current-source lifecycle repair was executed without reopening the stopped build-output budget. PowerShell's in-memory Roslyn path compiled `AgentOtlpTlsMaterialFileReader.cs`, `AgentOtlpNodeHttpHandler.cs`, and an ephemeral same-assembly harness; no assembly, project, script, fixture, log, cache, or output directory was written. The harness generated its short-lived CA/client material only in memory and used the fixed Node and repository worker identities recorded above.
- The harness captured the exact process-backed startup publication window: `_startupGate` was held, `_session` was still null, and the newly owned fixed-Node helper was PID 25104. Disposing the handler in that window produced `System.ObjectDisposedException`, left `_session` null, did not make the loopback listener pending (`networkReached=false`), and reaped PID 25104 (`workerExited=true`). The aggregate result was `success=true`, directly exercising the current `Interlocked.CompareExchange` publication/disposal path represented by `WindowsNodeHelperDisposeDuringStartupDoesNotPublishWorker`.
- `F:/kakou/artifacts/current/tmp` was 2,071 files, 4,393 directories, and 122,260,768 logical bytes both before and after (`ScratchUnchanged=true`). The directory count differs from the earlier cancellation checkpoint's independent baseline, but this run itself added or removed nothing; no conclusion is drawn about the external change between checkpoints. The focused process execution closes the immediate runtime uncertainty for both new lifecycle paths, but the authoritative Release rebuild, committed xUnit execution, complete affected suites, fresh 23-project direct/transitive NuGet audit, external CI, and live deployment acceptance remain pending behind their recorded prerequisites. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21 continued): malformed helper response fails closed

- Focused review found a protocol-integrity gap in the same Windows OTLP helper session: a JSON-valid `response` frame that omitted required response fields caused a raw `KeyNotFoundException`, but the owned helper remained alive and the session could be reused. The frozen current-source reproduction observed `exceptionType=System.Collections.Generic.KeyNotFoundException`, `workerStoppedBeforeDispose=false`, `workerAliveBeforeDispose=true`, and owned Node PID 2644; the helper exited only during disposal. The exact scratch snapshot was unchanged at 2,071 files, 4,393 directories, and 122,260,768 logical bytes.
- The minimal repair centralizes helper response construction and treats malformed response structure, invalid response/error metadata, oversized response bodies, invalid response headers/trailers, unknown worker error values, and invalid diagnostics as protocol corruption. Those paths now call `BreakWorker()` and throw a bounded `HttpRequestException`; reviewed ordinary worker request failures remain request-scoped and are not misclassified as protocol corruption. The repository regression `WindowsNodeHelperMalformedResponseFailsClosed` now exercises two independent helper fixtures in one formal `[Fact]`: a frame missing required response fields and a frame containing case-insensitively duplicate response-header names. Each variant requires its stable bounded error message, stopped-session state, and owned-worker termination. Existing fail-closed behavior, Replay identity, and the normal cancellation-reuse contract are retained; the formal focused case count remains **eight**.
- The additional frozen red reproduction proved that duplicate header names could bypass the first repair: the helper returned HTTP 200 with `headerValues=["one","two"]`, `exceptionType=null`, `workerStoppedBeforeDispose=false`, `workerAliveBeforeDispose=true`, and owned Node PID 7500. Header and trailer materialization now tracks names with `StringComparer.OrdinalIgnoreCase`; any semantic duplicate fails closed as `OTLP helper returned invalid headers.` or `OTLP helper returned invalid trailers.` rather than accepting ambiguous metadata.
- The identical current-source process matrix is green for both malformed frames. Missing required fields returned `System.Net.Http.HttpRequestException` / `OTLP helper returned an invalid response frame.`, stopped the worker, and reaped PID 39012. The case-insensitive duplicate-header frame returned `System.Net.Http.HttpRequestException` / `OTLP helper returned invalid headers.`, stopped the worker, and reaped PID 41364. Aggregate `success=true`; `F:/kakou/artifacts/current/tmp` remained exactly 2,071 files, 4,393 directories, and 122,260,768 logical bytes before and after (`ScratchUnchanged=true`), with no DLL, PDB, project, script, fixture, log, cache, or directory written.
- Separate zero-disk compilation checks pass for the current files. `AgentOtlpTlsMaterialFileReader.cs` plus `AgentOtlpNodeHttpHandler.cs` emitted 52,736 bytes to a `MemoryStream` with 279 runtime references, zero errors, and zero warnings. After the focused compiler caught and the source corrected an insufficient raw-string interpolation delimiter in the duplicate-header fixture, `OtlpPresentationTrustSeparationTests.cs` plus linked `RepositoryTestPaths.cs` emitted 111,616 bytes with the existing 388-reference net10.0 contract, zero errors, and 635 expected `CS1701` reference-unification warnings from legacy xUnit binaries. The latter used the most recent existing reviewed API reference at `artifacts/current/build/otlp-helper-security/Release/net10.0/CodingAgent.Api.dll`; it is focused source/type evidence, not an authoritative project build.
- Pinned Node syntax validation previously exited 0, with Node SHA-256 `5c976096e04e5c2c1f091938926234cc9fbebfe9787ddd149351b3b0ecc707b5` and worker SHA-256 `1837dac80c940aea4b788bd998d5d38dfe3a3666ca5ec11bb15964ac3f4a979b`. Formal verification remains the Release rebuild followed by the **eight** focused request-bound/cancellation/lifecycle/protocol-integrity cases, then the complete trust-separation/security/validator suites and fresh 23-project direct/transitive NuGet vulnerability audit. These remain pending behind the unchanged recorded storage Gate; the focused in-memory checks do not substitute for them, external CI, or live deployment acceptance. **repository/local contract passed; live production acceptance pending**.
### Current safe checkpoint (2026-09-21 continued): reviewed OTLP helper patch committed locally

- MAIN completed the bounded staged semantic review for the Windows helper configuration fail-closed path, PEM ownership/zeroing lifetime, C#/Node IPC contract, formal security regressions, and build-budget/staging changes. The staged allowlist was exactly 15 MAIN-owned paths; `git diff --cached --check` passed, the tracked worker remained SHA-256 `1837dac80c940aea4b788bd998d5d38dfe3a3666ca5ec11bb15964ac3f4a979b`, and none of the five protected inherited untracked files was staged or modified.
- The reviewed change is now local commit `96e540fd64a340dd6d2df87ca9d74f93169937f7` (`feat(agent): harden Windows OTLP helper transport`), 15 files changed with 2,370 insertions and 101 deletions. This records source/version state only; no push, workflow execution, release, service restart, certificate-store/PFX operation, user/CRM access, cleanup, or alternate output root occurred.
- The authoritative storage Gate remains the last observed `status=stop` lower bound of 1,610,735,818 bytes against the unchanged 1,610,612,736-byte stop line. With no relevant storage-state change, MAIN did not rerun it and did not launch a Release build or formal xUnit/NuGet batch. Once the Gate is observably `continue`, validation remains fixed as: Release rebuild; eight request-bound/cancellation/lifecycle/protocol-integrity cases; complete trust-separation/security/validator suites; fresh 23-project direct/transitive NuGet vulnerability audit. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21 continued): IPv6 OTLP literal identity repaired and exercised

- A bounded current-source reproduction identified an IPv6-only TLS identity defect in the reviewed Windows OTLP helper. Node 24.20.0 preserves brackets in `new URL("https://[::1]").hostname`; the prior helper therefore classified `"[::1]"` as a DNS name, sent it as SNI, and validated it against DNS SAN instead of the required IPv6 IP SAN. The frozen pre-repair result was `hostname="[::1]"`, `isIp=0`, `servername="[::1]"`, `authorized=false`, `ERR_TLS_CERT_ALTNAME_INVALID`.
- The minimal production repair adds strict network-host normalization: only a bracketed value whose unwrapped form is a valid IPv6 address is accepted and unwrapped; ordinary DNS and IPv4 behavior is unchanged, while malformed bracketed hostnames fail closed during initialization. The identical no-file TLS probe now reports `networkHostname="::1"`, `isIp=6`, `servername=null`, `authorized=true`, and an authorized mutual-TLS peer.
- `OtlpNodeHttpHandlerSecurityTests.Ipv6LiteralUsesIpSanWithoutBracketedSni` now provides the formal regression. It creates an in-memory CA plus an IP-SAN-only `::1` server identity, starts only the already reviewed/pinned Node executable as an isolated IPv6 TLS peer, requires the generated client certificate, performs a real request through the current production handler/worker, and asserts IPv6 transport, mutual authorization, exact client identity, HTTP success, and absence of SNI. It writes no certificate/PFX, does not access a certificate store, clears the child environment, bounds all I/O, zeroes the production TLS byte arrays, kills a surviving child, and removes its owned temporary directory. The first fixture design using a managed `SslStream` peer was rejected at runtime because Windows did not support the generated ephemeral server key; it was replaced rather than weakening the assertion or using PFX/store persistence.
- Worker identity is now SHA-256 `6e6c9d3007c16bb9f3a0385e1a8268c3bb1bce89f0a2e2382a5ece51e9a89de8`, 13,997 bytes. Runtime and staging pins agree; the deterministic bundle name is `node-otlp-v1-990d992d728496d51401e1775e74f6d22572f53ad0528b62e329eb372e95b8e5`, with the unchanged 776-byte manifest.
- Bounded validation passed: fixed Node `--check`; the exact bundle-manifest unit; Replay contract preflight; `git diff --check`; UTF-8/LF/no-BOM checks; and a zero-disk Roslyn Release compilation of the current handler, TLS file reader, regression, and repository-path helper (85,504 emitted bytes in memory, 170 references, zero errors). The same in-memory assembly then executed `Ipv6LiteralUsesIpSanWithoutBracketedSni` successfully against the current worker; this is focused current-source evidence, not an authoritative project build or full xUnit run.
- The earlier rejected managed-peer fixture attempt left one empty owned directory, `C:/Users/wands/AppData/Local/Temp/coding-agent-otlp-helper-ipv6-wh5vbjbg.goj` (zero files and zero logical bytes; no fixed-Node process remains). MAIN attempted one exact, root-checked removal, but the execution layer rejected it as `blocked by policy`; no alternate tool, helper, or fragmented retry was used. Actual removal is therefore zero and this empty residue remains pending a permitted cleanup checkpoint.
- The authoritative storage Gate remains the last observed `status=stop` lower bound of 1,610,735,818 bytes against the unchanged 1,610,612,736-byte stop line. No relevant external storage-state change was reported, so MAIN did not rerun that Gate and did not launch a Release rebuild, formal xUnit batch, or NuGet audit. Once the Gate is observably `continue`, the authoritative sequence is: Release rebuild; the now **nine** focused request-bound/cancellation/lifecycle/protocol-integrity/IPv6-identity cases; complete trust-separation/security/validator suites; and the fresh 23-project direct/transitive NuGet vulnerability audit. **repository/local contract passed; live production acceptance pending**.


### Current safe checkpoint (2026-09-21 continued): HTTP/2 connect cancellation owns and releases the candidate transport

- A frozen same-write reproduction against the reviewed Node 24.20.0 executable and the then-current production worker sent an HTTP/2 request immediately followed by its cancellation while TLS connection establishment was still pending. The caller received exactly one `cancelled` response with `connections=1` and `tlsVerified=0`, but the peer subsequently observed `tcp=1`, `secure=1`, `sessions=1`, `streams=0`. This proved that cancellation removed the request without owning or terminating its unclaimed candidate TLS/HTTP/2 transport.
- The minimal worker repair replaces the unowned shared connect promise with a connection state that records its TLS socket, candidate HTTP/2 session, active waiter set, claimed state, and aborted state. Explicit cancellation and request timeout now use the same `abandon` boundary. When the last waiter leaves before any still-pending request claims the connection, the candidate session and socket are destroyed; when another valid waiter remains, the shared connection is retained and can serve it. The established-session reuse path and existing fail-closed protocol behavior are unchanged.
- `OtlpNodeHttpHandlerSecurityTests.CancelledH2ConnectOnlyOutlivesCallerWhenAnotherWaiterNeedsIt` adds two formal Theory rows that drive the production worker binary protocol directly. With no second waiter, the cancelled request must leave `secure=0`, `sessions=0`, and `streams=0`. With a second waiter, request 1 is still cancelled exactly once while request 2 succeeds over the one shared authorized HTTP/2 session, producing `secure=1`, `sessions=1`, and `streams=1`. Both rows also require the reviewed helper to remain alive after the cancellation boundary, covering accidental unhandled rejection/process termination. TLS authority, server, and client material stays in memory; the child environment is reduced to `SystemRoot`/`WINDIR`; control and initialization bytes are zeroed; and surviving processes are bounded and reaped.
- The reviewed worker is now 15,161 bytes with SHA-256 `057a49546424fbffe1b05f4f79fb531d63e112739b02edce25ab287c6df3a4e4`. Runtime pin, staging pin, byte count, and exact-manifest unit agree. The deterministic bundle identity is `node-otlp-v1-28ef62b770a5f5141585cd48d3e88236db768147bd351519e9e6b997a6518683`; manifest length remains 776 bytes.
- Current bounded verification passed: fixed Node `--check`; the complete node-helper staging unit module at 102/102 (including the exact bundle-manifest pin); Replay production-contract preflight; `git diff --check`; and UTF-8/LF/no-BOM checks for all six changed code/test/pin/plan files. A first zero-disk compile attempt included unrelated generated ASP.NET global usings and was rejected before emit because those optional references were intentionally absent; it wrote no output and is not counted as product evidence. The corrected minimal BCL+xUnit reference set compiled the current handler, TLS reader, repository-path helper, and complete security-test source to a 101,376-byte Release assembly in a `MemoryStream` with 281 references and zero warnings/errors. That exact in-memory assembly then executed both new cancellation rows and the existing IPv6 identity regression successfully. These are current-source focused checks, not a formal project build or xUnit batch. A separate repository-wide text-hygiene attempt remains non-green on the unchanged tracked `demo/TodoSample/src/TodoSample.Core/packages.lock.json`: its index/HEAD form is LF, while the clean worktree form is CRLF (`git ls-files --eol`: `i/lf w/crlf`, `git diff` exit 0). The six files owned by this repair are UTF-8, LF-only, and no-BOM. The unrelated lock file was not edited, staged, or used to weaken the Gate.
- The authoritative storage Gate remains the last observed `status=stop` lower bound of 1,610,735,818 bytes against the unchanged 1,610,612,736-byte stop line. No relevant storage-state change was reported, so it was not rerun and no Release build, formal xUnit batch, or NuGet audit was launched. Once the Gate is observably `continue`, the authoritative sequence is: Release rebuild; the now **eleven** focused request-bound/cancellation/lifecycle/protocol-integrity/IPv6-identity executions; complete trust-separation/security/validator suites; and the fresh 23-project direct/transitive NuGet vulnerability audit. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21 continued): command argument receipt identity is reversible

- A frozen RED reproduction invoked `CommandDisplay.FormatProcessArguments` from the existing Release binary `src/CodingAgent.Infrastructure/bin/Release/net10.0/CodingAgent.Infrastructure.dll` (SHA-256 `695553082d9174d4a0d3c7c3455a6b0859dbbd77906ce647528c7d30dfb39299`). The old implementation rendered both the one-element vector `["a b"]` and the two-element vector `["\"a", "b\""]` as `"a b"`; it also rendered both an empty vector and a one-element empty-string vector as empty text. The command result and Developer verification receipt therefore could not distinguish those logical argument vectors.
- Durable identity is not being redefined: `DurableCommandExecutor` already captures `request.Command.Arguments.ToArray()` in both the operation semantic input and approval fingerprint, and immutable command snapshots retain the raw vector. The repair is limited to canonical result/receipt display: empty arguments render as `""`, embedded quotes and backslashes use the reversible `CommandLineToArgvW` grammar, and the raw `256` argument / `4,096` per argument / `16,384` aggregate admission limits are unchanged. The derived formatted-text ceiling is now `33,535`, the exact maximum for 256 admitted arguments containing 64 quotes each. Replay tuple/schema values are unchanged.
- Formal regressions now freeze the formerly colliding vectors, empty-vector versus empty-argument identity, the exact `33,535` boundary, one-past rejection, and distinct Developer verification-receipt bindings. The pre-existing admission and maximum-empty-vector fixtures were also updated to the reversible contract, and all current design/runbook references now report the derived `33,535` ceiling. Historical evidence records were not rewritten as new executions.
- Current bounded verification passed without creating a build-output root: the complete current `CommandArgumentPolicy` and `CommandDisplay` classes compiled in memory; fixed cases produced canonical text `"a b"` for the single vector, `"\"a" "b\""` for the split vector, `""` for one empty argument, and empty text for no arguments; the maximum was `33535` and one-past was rejected. With an inert `argv[0]` prepended for the Windows parser contract, 1,000 deterministic random vectors (seed `20260921`, 0-8 arguments, 0-32 generated tokens, including empty text, space, tab, backslash, quote, Unicode, and surrogate pairs) round-tripped through `CommandLineToArgvW`. Using the existing Application binary against the two new canonical strings produced distinct receipt bindings `26fc8a0cef6b7c00414dc1435a0af93cf3a2b8348ec46df7fcca0c72b0365e33` and `ff35dbe57bdbf8ee75bc8e18cac5a81e48bcef0ad5cb4c8f556fa7c3c595b35c`; cross-match was false. Replay production-contract preflight, `git diff --check`, and UTF-8/LF/no-BOM checks for all changed files passed.
- The authoritative storage Gate remains the last observed `status=stop`, with `observedBytes=1,610,735,818` above `stopAtBytes=1,610,612,736`; no relevant external storage change has been reported, so the Gate was not rerun. Consequently no Release rebuild, formal xUnit batch, or fresh 23-project direct/transitive NuGet vulnerability audit was launched, and the in-memory focused checks must not be represented as those Gates. When storage becomes observably `continue`, run the Release rebuild, the affected command-display/policy/Unicode/Developer-receipt/durable-receipt regressions, related security suites, then the full 23-project vulnerability audit. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21): Developer command null-text ambiguity closure

- Frozen RED against the existing Release application binary (`F:/kakou/src/CodingAgent.Application/bin/Release/net10.0/CodingAgent.Application.dll`, SHA256 `3d83f4a60188e9118da4a613f0de4e9f587155e78cf9e951763f35739fe60616`) proved that a receipt created with `StandardOutput = null` matched the same command after substituting `StandardOutput = ""`; the colliding binding was `e3a93f6367f75cebfd2aa7cfe626fd81d9ab050342e13058efd392e705508dbc`. `StandardError` had the same null/empty ambiguity.
- The minimal production repair makes receipt creation reject null `FileName`, `Arguments`, `StandardOutput`, and `StandardError` values before hashing. Receipt envelopes v1/v2/v3, their canonical non-null binding inputs, Replay schema/tuple, and fail-closed matching behavior are unchanged. Added the formal regression `CreateAndMatches_RejectNullCommandTextInsteadOfCollidingWithEmpty`; it covers both creation rejection and failure to match an existing empty-text receipt after either output field becomes null.
- A clean, independent .NET 10 process reused the already-installed `Microsoft.DotNet.Interactive` Roslyn assemblies and compiled the current protocol source only to a 28,160-byte in-memory assembly. Focused GREEN passed: null output/error creation was rejected, an empty receipt did not match either null substitution, normal create/match succeeded, and the normal binding `35ae23e7cd7204f049a0553f553ebe219304727d55c2f8ee3b4c419e500a537e` exactly matched the existing Release binary. No persistent build output or background process was created.
- Replay production-contract preflight passed with the frozen tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. Source SHA256 is `c8bc892545acc92075cde5e15e7de040bc7ba8f5dc3d8e0e65c253f5df8387d8`; regression-test SHA256 is `de159e88c775991974eff2ba4a47a486192c70b03b7ef02d7d1ef1e410c513f0`.
- The authoritative storage Gate remains `status=stop`: `observedBytes=1,610,735,818` exceeds `stopAtBytes=1,610,612,736`. With no relevant storage-state change, it was not polled again. Release rebuild, formal xUnit regressions, and the full 23-project NuGet direct/transitive vulnerability audit remain pending until the Gate reports `continue`; the focused in-memory GREEN is not a substitute for those Gates. No files were deleted, no new output root was created, and the five protected inherited untracked files were not modified. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21): Developer command malformed-UTF-16 identity closure

- A frozen reproduction against the existing Release Application binary (`F:/kakou/src/CodingAgent.Application/bin/Release/net10.0/CodingAgent.Application.dll`, SHA256 `3d83f4a60188e9118da4a613f0de4e9f587155e78cf9e951763f35739fe60616`) proved a second command-receipt identity ambiguity. For each of `FileName`, `Arguments`, `StandardOutput`, and `StandardError`, a one-code-unit unpaired high surrogate (`U+D800`) and the distinct replacement character (`U+FFFD`) produced the same v2 receipt binding; the malformed command also matched the valid replacement-character receipt. The two strings are ordinally different, while the previous default UTF-8 and canonical JSON encoders both replaced the malformed code unit.
- The minimal fail-closed repair validates all four command text fields as well-formed UTF-16 before any v1/v2/v3 binding or authentication subject is created, and hashes stdout/stderr with a throw-on-invalid UTF-8 encoder as defense in depth. It accepts valid surrogate pairs, changes no well-formed input binding, and does not alter receipt envelopes, Replay schema/tuple, or authentication contracts.
- Added the four-row formal regression `CreateAndMatches_RejectMalformedUtf16InsteadOfCollidingWithReplacement`. Each row freezes the existing valid `U+FFFD` binding, proves normal matching, then proves malformed creation rejection and cross-match failure. The valid baseline bindings remain `e9494e1d32feb8ad44ec1a125e9d5a35b59c5b50ef5a0b5589e91f1e29db4d1a`, `177e0e0f3f84fcfd132526de6721c71aeb4396b1c549fd8d71403c7ad30dab60`, `e6eb408f1a80706f45d199217a294ce07392a169dc63ead1591a2132b445348b`, and `5eab92834647c5633408dec7fe635c74c929ee79c5a6b7345b1e45dc870195ea` in field order.
- The current protocol compiled with zero warnings/errors to a 28,672-byte in-memory Release assembly. Focused execution passed all four fields, preserved the ordinary binding `8eaa1ebe972826a264e4026efb064448beebefed6cd5e33d2a35ee4ef6bd9a4f` against the old binary, and accepted/matched a well-formed astral Unicode pair. The complete modified test source separately compiled with zero warnings/errors to a 17,920-byte in-memory assembly using the real UnitTests friend-assembly name. Preliminary harness-reference attempts failed before emit and produced no persistent output; they are not product failures or GREEN evidence.
- Replay production-contract preflight passed with the frozen tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. Protocol SHA256 is `97626b6ff02625e947bec0e688ec3be4c9eccdb9b1a62ebbe6949b64cba468e1`; formal-test SHA256 is `777b47924b76ada652bc315dccff632dddfb22c85f69b24b52693365af86ff6c`.
- The authoritative storage Gate remains the last observed `status=stop` (`observedBytes=1,610,735,818`; `stopAtBytes=1,610,612,736`), so Release rebuild, formal xUnit execution, and the fresh 23-project NuGet direct/transitive vulnerability audit were not launched. The Gate was not repolled without a storage-state change, and the in-memory checks are not represented as those formal Gates. No persistent build output, deletion, new output root, background process, workflow, lock file, SDK pin, protected untracked file, certificate, SQL, or system configuration was touched. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21): Developer patch malformed/null-text identity closure

- Frozen RED against the existing Release Application binary (`F:/kakou/src/CodingAgent.Application/bin/Release/net10.0/CodingAgent.Application.dll`, SHA256 `3d83f4a60188e9118da4a613f0de4e9f587155e78cf9e951763f35739fe60616`) proved that five distinct patch fields—`OriginalContentHash`, `OriginalContent`, `NewContent`, `UnifiedDiff`, and `Reason`—mapped an unpaired high surrogate (`U+D800`) and the valid replacement character (`U+FFFD`) to the same patch-set identity. In every case the malformed patch matched the valid receipt. The frozen valid patch-set hashes are `c7ec9e9170b812feb28a8251d42963d50699f80ff13514a1e6b4f330c8d5dc30`, `17ae80027accb9b2da0ec4b5614712b31b324cdd7cf5c888e4a210e3214803af`, `a643376b7ee39fda605574488980d9ac485fad8de6e7675ce680aa6d07c1c8ec`, `1a8204c318f083a59e85a845548a0005b4b6fe0416b1e2e72874f1aa6aa53233`, and `b0529dcc75f845990878c4707446204c76d90f73dca2f3ea3b994fedb8bce291` in that order. Separate RED rows proved that null `UnifiedDiff` and `Reason` values matched valid empty-string receipts, with patch-set hashes `92a83a7327bb5efa5df9834d10eaaa83986938de4e03695d5e9b27589735e099` and `21c2edf1243c13206d2bfbaa6be5a8c95907d2ad35be27733cb9a7e10ed661be`.
- The minimal fail-closed repair requires non-null `FilePath`, `UnifiedDiff`, and `Reason`; validates every present patch text field (including optional original hash/content and new content) as well-formed UTF-16 before any v1/v2/v3 patch-set, binding, or authentication subject is created; and uses throw-on-invalid UTF-8 for hashed patch text as defense in depth. Optional original/new content remains disambiguated by the existing presence flags. Valid surrogate pairs, canonical path handling, receipt envelopes, Replay tuple/schema, and every well-formed identity remain unchanged.
- Formal regressions add five malformed-text rows, two null-required-text rows, and one valid astral-pair round trip. The current production source compiled into a locationless in-memory assembly against the installed .NET 10 reference pack. Focused execution rejected every malformed/null creation, made every cross-match false, accepted the astral pair, and preserved the ordinary old-binary patch set `bcd397fab19f2b2c15f0f7fa4c5d1cfb90cc4a1d7f9fc2ccf19561f352c7ec6e` and binding `b8105627c27406a4056d8d7713f60f8714a1aa6406af236b74468b79f8fcb760`. The combined current protocol plus complete formal test class then compiled in memory and executed 22/22 cases successfully; the harness suppressed only expected xUnit-v2/System.Runtime compatibility warning `CS1701`. Preliminary harness-reference and automatic-theory-dispatch attempts did not produce a valid product verdict, created no persistent output, and are excluded from GREEN.
- Replay production-contract preflight passed with the frozen tuple `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. Protocol SHA256 is `0e136693854408462a8038e7e6b17fc3ac53e945ba82d9a6f61d905862368c61`; formal-test SHA256 is `d0cbc1d62f9ddae9ef16b738afa28d9d6ee11f638daea5e9e86d4bfa68f3841f`. Both are valid UTF-8, LF-only, and BOM-free.
- The authoritative storage Gate remains the last observed `status=stop` (`observedBytes=1,610,735,818`; `stopAtBytes=1,610,612,736`). With no relevant storage-state change it was not polled again, so Release rebuild, formal xUnit execution, and the fresh 23-project direct/transitive NuGet vulnerability audit remain pending. The in-memory checks are not represented as those Gates. No persistent build output, deletion, new output root, background process, workflow, lock file, SDK pin, protected inherited untracked file, certificate, SQL, or system configuration was touched. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21): Approval Git evidence rejects malformed text identities

- Frozen RED against the existing Release Application binary (`F:/kakou/src/CodingAgent.Application/bin/Release/net10.0/CodingAgent.Application.dll`, SHA256 `3d83f4a60188e9118da4a613f0de4e9f587155e78cf9e951763f35739fe60616`) proved two durable approval-evidence identity collisions. `HashMessage` assigned both the distinct valid replacement character (`U+FFFD`) and an unpaired high surrogate (`U+D800`) the same hash `83d544ccc223c057d2bf80d3f2a32982c32c3c0db8e2674820da5064783fb097`. `HashPaths` likewise assigned `src/U+FFFD.cs` and `src/U+D800.cs` the same framed affected-path hash `26d23ca630a86e6aa4f45505b8b0234af3bf8c20579bf75056dc57aa270fc129`. These hashes bind candidate/decision/integration approval evidence, so replacement fallback was not an acceptable identity boundary.
- The minimal fail-closed repair validates commit-message and affected-path text as well-formed UTF-16 before normalization or hashing, and uses one throw-on-invalid UTF-8 encoder for message and framed-path bytes as defense in depth. Null/blank/path-traversal rules, newline normalization, path ordering/case canonicalization, evidence versions, journal shapes, Replay tuple/schema, and every well-formed identity remain unchanged. `BuildCherryPickMessage` inherits the same message admission before it can create a durable integration message.
- Added `ApprovalGitEvidenceTests` with three focused cases: malformed message rejection across hash/normalization/cherry-pick creation; malformed affected-path rejection; and frozen well-formed message/path/cherry-pick identities plus valid astral Unicode. The ordinary frozen identities remain message `4630beb6c1a03daa31df1fbb98f0406441e7e904855112b4aded3c8aee51668c`, paths `7406fd40b734170e19bdc9a2a60be4914a07668a885b774d0abb7e7d4d4bba34`, and cherry-pick message `311b9afae0a61fee3b84b92e4714177742e4a2b75351b95222cde2880315c67e`.
- The current production source plus the complete new formal test class compiled into a locationless 16,896-byte Release assembly using the installed Roslyn and real xUnit assemblies; explicit focused execution passed 3/3. Preliminary harness-loading/global-using setup attempts failed before emit, created no persistent output, and are excluded from GREEN. Production-source SHA256 is `65184ff4750b2ce105a32619920e47d0dfff0e7711871ac4f861796c3923be9d`; formal-test SHA256 is `5746099d6b5a6e94c6df619664a03cffea98c882b1768366e7fc26a9087a83cc`; both are strict UTF-8, LF-only, and BOM-free.
- Replay production-contract preflight, Release rebuild, formal project xUnit execution, and the fresh 23-project direct/transitive NuGet vulnerability audit are still required for this worktree state. The authoritative storage Gate remains the last observed `status=stop` (`observedBytes=1,610,735,818`; `stopAtBytes=1,610,612,736`) and was not repolled without a relevant storage-state change. No persistent build output, deletion, new output root, background process, workflow, lock file, SDK pin, protected inherited untracked file, certificate, SQL, or system configuration was touched. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21): Completion artifacts reject malformed patch-text identities

- Frozen RED against the existing Release Application binary (`F:/kakou/src/CodingAgent.Application/bin/Release/net10.0/CodingAgent.Application.dll`, SHA256 `3d83f4a60188e9118da4a613f0de4e9f587155e78cf9e951763f35739fe60616`) proved that valid replacement text (`U+FFFD`) and malformed unpaired-high-surrogate text (`U+D800`) produced the same canonical completion payload and artifact hash in nine durable patch fields. Frozen valid-`U+FFFD` hashes are: WorkItemId `fa83d0ce396086c90651b253b7fa2dbdda0b6f229e9ce54174750d2e38d250da`; AuthorRole `7aabad328a1bf5ebadfce017a387f4fcd5bb6c0a4f6dc321db8f8fc421226df2`; Summary `ff8726e9c51fd2b468c86db9feef16730d549cc9e2a3f5c0512743cd4aa12cc7`; BaseCommitSha `420a55c04463fd39c2f5bdc1d2eacd3042a2376631a44dc90ca729bac65163e3`; SuggestedCommands `209f13dfd0dd3c58a4054b9efbf1a6876d998413ad0c2b38abf17e5ce73a1b76`; OriginalContent `588703dc839de349cf499ab65c631abfdea4387c506908e07dd174fee0bc37c8`; NewContent `96b02c60374e8ddae80228221ac3e56f34206ed93414261762a54bbe30949a3e`; UnifiedDiff `b463842e3f6bbc88cb2bd31bfa4fde59ec4cde80cb597e893d6ee4f1bdf7bcdc`; Reason `f2790137cbfe33baa7b157508eeba40275f634f8b55203a6eff5fb8e14970928`. FilePath was already fail-closed by canonical-path validation; OriginalContentHash already had a hexadecimal-format contract.
- The minimal production repair validates every affected patch field as well-formed UTF-16 before canonical serialization and uses throw-on-invalid UTF-8 for original-content hashing. A lone low surrogate, a lone/truncated high surrogate, or a high surrogate not followed by a low surrogate now raises `DeveloperSessionCompletionArtifactIntegrityException`; valid surrogate pairs remain accepted. No BaseCommitSha format rule was added, no well-formed identity changed, and the artifact schema, Replay tuple, path policy, size limits, and operation/content invariants remain unchanged.
- The formal regression adds a nine-row theory that first freezes each valid replacement-character artifact hash and then requires the corresponding malformed value to fail closed, plus one round-trip case covering a valid astral character across patch metadata and file content. Current production source and the complete `DeveloperSessionCompletionArtifactProtocolTests` class compiled into a `MemoryStream` with installed Roslyn 5.0 and real xUnit assemblies, then executed **43/43 cases** across 20 methods; the target rows passed 9/9 and the astral-pair case passed 1/1. Compilation reported 45 expected `CS0436` warnings because the current protocol source intentionally shadows the same type in the referenced old Release assembly, and zero unexpected warnings/errors. Earlier harness-loading and argument-dispatch attempts produced no product verdict and no persistent file.
- Replay production-contract preflight passed. Production-source SHA256 is `bd187505a1228d1cced0827e06fba61b16b2d3b2a4fb459cb01986000936adae`; formal-test SHA256 is `7082a07ca71cace02dc40d34c7840eaf3e667d0c90968330f95a0f205332ad03`; both are strict UTF-8, LF-only, and BOM-free. `git diff --check` passed before the plan update.
- The authoritative storage Gate remains the last observed `status=stop` (`observedBytes=1,610,735,818`; `stopAtBytes=1,610,612,736`) and was not repolled without a relevant storage-state change. Therefore Release rebuild, formal project xUnit execution, and the fresh 23-project direct/transitive NuGet vulnerability audit remain pending; the memory harness is not represented as those Gates. No deletion, persistent build output, output root, workflow, lock file, SDK pin, protected inherited untracked file, certificate, SQL, or system configuration was touched. **repository/local contract passed; live production acceptance pending**.


### Current safe checkpoint (2026-09-21): Durable Developer steps reject malformed UTF-16 identities

- Frozen RED used the unchanged old Release Application and Infrastructure binaries (`CodingAgent.Application.dll` SHA256 `3d83f4a60188e9118da4a613f0de4e9f587155e78cf9e951763f35739fe60616`; `CodingAgent.Infrastructure.dll` SHA256 `695553082d9174d4a0d3c7c3455a6b0859dbbd77906ce647528c7d30dfb39299`). The compatible UTF-8 hash for a valid replacement character (`U+FFFD`) and an unpaired high surrogate (`U+D800`) was identically `83d544ccc223c057d2bf80d3f2a32982c32c3c0db8e2674820da5064783fb097`; the old Local durable step store accepted the malformed prompt, action payload, and observation payload when supplied with that replacement hash. This is a durable takeover/replay identity collision, not a display-only Unicode issue.
- The minimal repair leaves `Utf8ContentHash` and its frozen replacement-fallback compatibility contract unchanged. `DeveloperSessionStepPayloadLimits` now exposes one well-formed-UTF-16 admission validator; both Local and SQL step stores call it for prompt, action payload, observation payload, and durable `ActionType` before accepting or opening the SQL transaction path. Lone/truncated high surrogates and lone low surrogates fail closed; valid `U+FFFD` and valid surrogate pairs remain accepted. No step schema, hash algorithm for well-formed text, Replay tuple, counter, fencing, ordering, or first-write-wins contract changed.
- Formal regressions cover all four durable text positions in the Local store, require rejection before journal mutation, preserve the prepared step after rejected completion, cover both lone-surrogate classes, and accept replacement plus astral text. The SQL regression covers the same four positions and is intentionally structured so validation must reject before attempting the deliberately unusable SQL connection. Current contract, Local store, and the complete `LocalDeveloperSessionStepStoreTests` source compiled in memory against the existing Release references with 107 expected source-shadow `CS0436` diagnostics and zero unexpected warnings/errors; explicit focused execution passed **13/13 cases**. A whole-file isolated SQL-test compile reached only four unrelated inaccessible historical test-helper types and is not counted as GREEN. A later temporary child-script execution attempt was rejected by the execution layer before process creation; the exact temp script does not exist and no alternate tool/helper retry was used.
- Current SHA256 identities are: step contract `47cc7bccd81693c5217bc3e9614439bee8d54154147bf7b071db27114d85d9bb`; Local store `3c556311eb306fdbceca703163339ec7f2eadfb8aaf72c1e35a315b792f28d3e`; SQL store `2c0488291dab63a894c61b532d9827749490625629e793e57b4cf5926b4a7798`; Local regression `c549411c66c31ca80535e5619e5212a2d6fae9c3f5c273f0bd22b423d3b9d973`; SQL regression `7bf03881d609a1235ab9a691126f78ffd453f0dc6205158fb82ae02e447e2b4e`. All five are strict UTF-8, LF-only, and BOM-free. Replay production-contract preflight and `git diff --check` passed before this plan update.
- The authoritative storage Gate remains the last observed `status=stop` (`observedBytes=1,610,735,818`; `stopAtBytes=1,610,612,736`) and was not repolled without a relevant storage-state change. Release rebuild, formal project xUnit execution (including the SQL pre-connection regression), and the fresh 23-project direct/transitive NuGet vulnerability audit therefore remain pending; the in-memory checks do not substitute for those Gates. No database connection, user/CRM data access, deletion, persistent build output, new output root, workflow, lock file, SDK pin, certificate/PFX/store operation, or system configuration change occurred. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21): Durable LLM raw/parsed payloads reject malformed UTF-16 identities

- Frozen compatibility evidence shows that .NET UTF-8 replacement fallback gives valid `U+FFFD` and an unpaired surrogate the same SHA-256 identity (`83d544ccc223c057d2bf80d3f2a32982c32c3c0db8e2674820da5064783fb097`). Before this repair, a provider response or persisted verified payload containing the malformed form could cross a raw/parsed durability identity boundary under the same compatible hash as well-formed text. The repair does not change the hash algorithm or Replay tuple; it rejects malformed UTF-16 before hashing, parsing, checkpoint persistence, verified-cache admission, or SQL connection work.
- `DurableLlmPayloadLimits.IsWellFormedUtf16` performs allocation-free scalar validation. `SemanticKernelJsonClient` classifies malformed provider raw text as definitive `local_response_encoding` failure with stable code `raw_response_malformed_utf16`, never persists that raw payload/hash, and preserves unknown-dispatch isolation if finalization itself cannot be checkpointed. Raw checkpoints and verified cached raw/parsed payloads are independently revalidated fail-closed. `SqlServerLlmOperationStore` rejects malformed raw or parsed text before opening the SQL connection and rejects malformed persisted integrity material on read. Valid replacement characters and valid astral surrogate pairs remain admitted. No Replay tuple/schema, durable key, token-accounting ownership, fencing, first-write-wins, or fail-closed contract was weakened.
- Operator contracts in `docs/action-operation-journal-design.md` and `docs/production-deployment.md` now register `local_response_encoding` / `raw_response_malformed_utf16`, distinguish it from transport/body failures, state that provider usage has already been observed and settled, and preserve the no-resend/unknown-dispatch boundary. The Replay tuple remains unchanged.
- Zero-disk semantic compilation is GREEN: current Infrastructure sources plus the new helper emitted 1,614,848 bytes in memory from 105 sources with only 12 expected source-shadow `CS0436` and 27 expected mixed-reference `CS1701` diagnostics, and zero unexpected diagnostics. The SQL store slice emitted 212,480 bytes in memory with 11 expected `CS0436`, 863 expected `CS1701`, and zero unexpected diagnostics. A current focused slice of 17 production/support/test source files, including both formal unit-test files and the new RawObserved recovery regression, compiled in memory with zero errors; the emitted image remained in memory and was not persisted.
- Explicit focused unit behavior is GREEN **8/8**: provider high-surrogate and low-surrogate raw responses settle as definitive local encoding failures; RawObserved recovery-cache high-surrogate and low-surrogate payloads fail before hash comparison, provider dispatch, authorization, verification, or rejection writes while preserving the RawObserved snapshot; verified-cache high-surrogate and low-surrogate payloads fail before hash/parse admission; valid `U+FFFD` and a valid astral pair remain accepted. Two verifier-only setup attempts failed before a product verdict—first from loading an incompatible restored Roslyn assembly, then from a recursive PowerShell assembly-resolve callback. The corrected isolated `AssemblyLoadContext` harness compiled the current slice and passed all eight identical product cases; neither verifier defect is recorded as a product failure.
- SQL pre-connection admission behavior is GREEN **4/4** in a zero-disk harness equivalent to the formal regression: raw high surrogate, raw low surrogate, parsed high surrogate, and parsed low surrogate each throw `DurableOperationIntegrityException` before attempting the deliberately unreachable `127.0.0.1,1` endpoint. A whole formal Integration-test project execution was not performed; the harness is not represented as project xUnit GREEN.
- Replay production-contract preflight passed on the current worktree and the frozen tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. `git diff --check` passed. The six owned files are strict UTF-8, LF-only, and BOM-free. SHA-256: helper `11edb1f7a1a99a0ff9e1780795f0da2c00d45b076b03b5898280b66f3b9de68c`; client `32925006433c2f4334bf26a04c9fb19a5c6ab36d669bc1a29952e003af3e9dcd`; SQL store `dbac73948dd6e2b18231bb53f1c5c611bffd2e9180c1a50cce5f1f77de76b581`; durability regression `dcd9e51315d4957394cd2e27af33c38e96a8c639c84920b852d8f39525f4bdfa`; verified-admission regression `546627313b2b6f68a418b02a0241be3ec76315beb0d6f9ebb3470fb480c0028e`; SQL regression `9f9bf82460664c88895eca9b7ec7dfddc8e8bcdafed31a06041d2b0f36c502`.
- The repository build-output budget Gate is distinct from drive free space. The canonical bounded Gate was rechecked at this checkpoint and returned `status=stop`, `measurementComplete=false`, `observedBytes=1,610,735,818`, and `stopAtBytes=1,610,612,736`; it stopped scanning immediately after proving the threshold was crossed, so the observed byte count is not a complete root total. This defers only persistent Release rebuild, formal project xUnit execution, and the fresh 23-project direct/transitive NuGet vulnerability audit; it does not pause source work, review, Replay checks, or zero-disk validation. No deletion, new output root, workflow, dependency, lock file, SDK pin, protected inherited untracked file, database, certificate/PFX/store, user/CRM data, or system configuration was touched. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21): durable LLM control-text UTF-16 integrity

- Closed gap: frozen durable LLM control text previously enforced only null/blank/length constraints, so an isolated UTF-16 high or low surrogate could reach the SQL provider in logical identity, handler/contract/parser/validator/model, execution/finalization lease, dispatch model, failure/error, or manual-recovery fields. `ValidateRequiredLength` now requires a well-formed UTF-16 scalar sequence before any SQL connection work. `ValidateIdentityComponent` retains its existing no-line-break and already-NFC requirements after the scalar check. Replay tuple, operation identity formula, durable schema, fencing, token accounting, first-write-wins, and fail-closed behavior are unchanged.
- Persisted-read boundary: operation failure class, error code, manual-recovery reason, and each dispatch model/failure/error field are revalidated during operation integrity reconstruction. Null remains allowed only for optional fields; malformed, blank, oversized, or otherwise invalid persisted control text becomes `DurableOperationIntegrityException` and is never normalized, repaired, replayed, or treated as a provider retry. Valid `U+FFFD` and valid astral surrogate pairs remain allowed.
- Formal regression source adds 36 theory cases covering high/low surrogate rejection across definition identity/control fields (16), execution lease (6), finalization lease (6), dispatch model (2), and outcome/recovery fields (6). Each uses the deliberately unavailable SQL endpoint and requires the local `malformed UTF-16` `ArgumentException`, proving the write-side rejection precedes connection opening. A previous zero-disk behavior harness also admitted 20 legal replacement/astral cases; identity variants reached deterministic-identity validation because that harness intentionally mutated `with` fields without recalculating `OperationId`, so that observation is not represented as a provider-success test.
- Verification at this checkpoint: product SQL-store slice in-memory compilation/behavior remains GREEN, formal test Roslyn syntax parse remains GREEN, Replay preflight remains GREEN, and `git diff --check` is rerun at finalization. No persistent output was created. The canonical build-output Gate remains at its last bounded observation: `status=stop`, `measurementComplete=false`, `observedBytes=1,610,735,818`, `stopAtBytes=1,610,612,736`. Therefore Release rebuild, formal project xUnit, and fresh 23-project direct/transitive NuGet audit are explicitly pending rather than silently substituted by the harness. No deletion, output-root creation, workflow/lock/SDK change, protected inherited untracked-file change, database mutation, certificate/PFX/store access, user/CRM access, push, deployment, or release occurred. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21): shared durable LLM control-text read contract

- `DurableLlmControlTextContract` now owns required, identity, persisted-required, persisted-identity, and persisted-optional validation. `SqlServerLlmOperationStore` uses it on both admission and reconstruction, eliminating separate copies of the UTF-16/blank/length/NFC/newline rules. Persisted failures remain fail closed and now identify the opaque operation ID and exact field name while retaining the original `ArgumentException`; rejected values are not logged, normalized, repaired, retried, or written back. Replay tuple, operation identity, schema, fencing, token accounting, and first-write-wins are unchanged.
- Formal regression source directly covers 12 high/low-surrogate persisted combinations across identity and ordinary fields, 4 legal `U+FFFD`/astral controls, nullable optional admission plus malformed non-null rejection, and exact line-break/NFC identity causes. A separate process-executed harness compiled the production helper with its real payload/exception dependencies and passed all of those behavior categories. The final execution created 8,343 temporary bytes under the existing `artifacts/current` root and removed both exact files immediately; no output root or cache remains. This harness is not represented as formal xUnit GREEN.
- Replay production-contract preflight passed and the frozen tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. The focused production/test source also compiles semantically in memory with zero errors and zero warnings (`11,264` emitted memory bytes); the three owned C# files have zero Roslyn syntax errors, strict UTF-8/LF/no-BOM, and `git diff --check` passes. SHA-256: helper `1704c5594079057d846ac304330b16122bd6d9f827c5af826a1cec467ab6e628`; store `0d38cfc6a71c5ebe65c1c8d0eca9b2010757855a394b768fc4ed21a5f1f542ec`; regression `842051be5bf18ea02bb6b380928c8ef968986c97dc1fdcc3343dbac9535daff5`.
- Full repository text hygiene is currently not GREEN: `demo/TodoSample/src/TodoSample.Core/packages.lock.json` is 66 working-tree bytes with 5 CRLF pairs, while its tracked index blob is 61 bytes, LF-only, and Git reports no content diff because the path is normalized by `text=auto eol=lf`. The file came from commit `ac2cba30b3280cefa03412d53b127505e20f757d`; this focused patch did not touch it because lock-file mutation remains outside the authorized change. This checkout condition is recorded rather than hidden or counted against the three owned files.
- The canonical build-output Gate was not repolled without a storage-state change and remains at the last bounded observation: `status=stop`, `measurementComplete=false`, `observedBytes=1,610,735,818`, `stopAtBytes=1,610,612,736`. Formal project xUnit, Release rebuild, fresh 23-project direct/transitive NuGet audit, real SQL tamper, provider/recovery, restart/restore, and final user acceptance remain pending. No database, workflow, dependency, lock, SDK pin, certificate/PFX/store, user/CRM data, deployment, release, or push operation occurred. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21): action-journal durable text and stable-key collision closure

- Frozen RED evidence showed that the previous replacement-fallback hash path mapped a lone surrogate and legal `U+FFFD` to the same SHA-256: `83d544ccc223c057d2bf80d3f2a32982c32c3c0db8e2674820da5064783fb097` (`EF BF BD` in both cases). This was a durable `NodeKeyHash`/`ActionKeyHash` identity-collision risk rather than a cosmetic encoding issue.
- The minimal repair introduces the shared `DurableTextEncoding.IsWellFormedUtf16` boundary, preserves the existing `DurableLlmPayloadLimits.IsWellFormedUtf16` public API by delegation, and applies scalar validation to all non-null SQL action-journal durable text before connection opening. The covered fields are lease owner/worker/orchestrator, run orchestrator/minimum-worker, node key/type/handler, action key/type/input reference/handler, and transition external identity, output/verification references, failure class, retry disposition, error code/reference, public summary, and payload reference. `NodeKeyHash`/`ActionKeyHash` now use strict UTF-8 with encoder fallback disabled as defense in depth. Length, required/optional, fencing, idempotency, schema, and Replay contracts are unchanged.
- Formal regression source adds 42 malformed high/low-surrogate rows across those 21 fields and two legal-scalar rows for `U+FFFD` and an astral pair. Malformed cases require the local `ArgumentException` before the deliberately unavailable SQL endpoint; legal cases require reaching that endpoint and receiving `SqlException`, so they cannot pass by being rejected by local Unicode validation.
- A zero-disk in-memory Roslyn probe compiled the current shared helper together with the exact validation/hash members extracted from `SqlServerActionJournalRepository`. It passed lone-high rejection, lone-low rejection, legal replacement acceptance, legal astral acceptance, optional `NULL` acceptance, malformed optional rejection, strict-hash `EncoderFallbackException`, and distinct legal hashes (`U+FFFD`=`83d544…b097`, astral=`ebbc0b…aec5`); emitted bytes existed only in memory. Replay production-contract preflight passed and the frozen tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`. All five owned C# files are strict UTF-8, LF-only, no BOM, and `git diff --check` passes.
- The canonical build-output Gate was not repolled without an external storage-state change and remains at the last bounded observation: `status=stop`, `measurementComplete=false`, `observedBytes=1,610,735,818`, `stopAtBytes=1,610,612,736`. Formal project xUnit, Release rebuild, fresh 23-project direct/transitive NuGet vulnerability audit, real SQL persistence/collision/tamper, restart/restore, and final user acceptance remain pending; the in-memory probe is not represented as those Gates. No output root, persistent temporary file, deletion, database mutation, workflow/dependency/lock/SDK change, certificate/PFX/store access, user/CRM access, push, deployment, or release occurred. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21): action-journal persisted-row text corruption fails closed

- The write-side scalar boundary from commit `8838b4d` did not by itself prove that already-persisted or externally corrupted SQL text would be rejected during reconstruction. The focused read-side repair now validates every string value materialized by `ReadRunAttempt`, `ReadNodeExecution`, `ReadActionOperation`, transition-state `PersistedOperation.Read`, `GetVerifiedOutputAsync`, and `GetEventsAsync`. Required and optional control text retain their existing length/null rules, while hashes must remain exactly 64 lowercase hexadecimal characters. Malformed UTF-16, blank required text, overlength text, and noncanonical hashes now raise `ActionJournalIntegrityException` before the value can participate in replay, compatibility, retry, output verification, or event consumption.
- `ActionJournalIntegrityException` now optionally retains the originating `ArgumentException`. The public failure message includes only an opaque run/node/operation/event identifier and the exact field name; it never includes the rejected value. The repository does not normalize, repair, update, retry, or disclose a corrupt value. Existing one-argument exception construction remains source-compatible.
- Formal regression source directly covers lone-high and lone-low surrogates for required and optional persisted text, optional `NULL`, legal `U+FFFD`, a legal astral pair, four malformed/noncanonical hash forms, and canonical required/optional hashes. A zero-disk in-memory Roslyn probe compiled the exact current production validation members and exception declaration (`5,120` emitted memory bytes) and passed all rejection, preservation, inner-cause, and non-disclosure checks. The four exact regression methods also compiled in memory against cached xUnit `2.9.3` and passed five focused invocations (`8,704` emitted memory bytes: two theory rows plus three facts). A separate semantic probe compiled the exact nested `PersistedOperation` record with zero errors, including its unqualified generated-property `nameof(...)` expressions. An AST comparison against `HEAD` proved that all six affected reader ordinal traces are byte-order-equivalent at the call level; no SQL projection ordinal changed. Current SHA-256 identities are: exception model `067d2078a5918ab5f16b45ff377f157caa07eccba54125e7f828a25578f23e11`; SQL repository `516ac40a6784cd6e0ece846957313fbb4b1937dca785da268ac8ad4819e75e3a`; regression source `39a8ea16fbb935d380e5fdc0ef343fe49ee0bed27b3b002551fabdde4b27ae02`. All three C# files are strict UTF-8, LF-only, and BOM-free.
- This checkpoint is repository evidence, not a formal xUnit execution or a real SQL tamper test. Real SQL corruption fixtures must still prove fail-closed reconstruction for each reader family, no transition/provider resend, operator alerting, restart behavior, and backup/restore handling. Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.
- The canonical build-output Gate was not repolled without an external storage-state change and remains at the last bounded observation: `status=stop`, `measurementComplete=false`, `observedBytes=1,610,735,818`, `stopAtBytes=1,610,612,736`. Formal project xUnit, Release rebuild, fresh 23-project direct/transitive NuGet vulnerability audit, real SQL persistence/tamper, restart/restore, and final user acceptance remain pending. No persistent probe output, new output root, deletion, database mutation, workflow/dependency/lock/SDK change, certificate/PFX/store access, user/CRM access, push, deployment, or release occurred. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21): persisted action-journal enum and finalization corruption fails closed

- Frozen RED against an existing Release API assembly proved that CLR materialization accepts byte `255` as `ActionOperationStatus` even though `Enum.IsDefined` is false; the current source had no persisted-enum validator. The bounded repair adds one generic fail-closed validator and applies it to every SQL enum materialization path, including `INSERT`/`UPDATE OUTPUT`, finalization convergence, transition output, event from/to status, run-attempt status/finalization target, node status, action status/replay class, and transition-state reconstruction. All 18 SQL enum casts are now guarded. Undefined values raise `ActionJournalIntegrityException` containing only the opaque entity and field name; the rejected numeric value is not disclosed and no normalization, repair, row mutation, or retry occurs.
- The previously uncovered run-finalization convergence reader now also revalidates optional `FailureClass` and `ErrorCode` using the existing 64- and 128-character scalar boundaries before any terminalization decision. No new schema, counter, or numeric-range contract was added in this repair. Replay tuple, SQL statements, projections, and domain enum values are unchanged.
- A zero-disk Roslyn probe compiled the exact current enum validator and durable enum/exception declarations to a 3,584-byte in-memory assembly. It preserved defined values and rejected `255` for all four durable enum types with opaque messages and no inner exception. The exact three new regression methods plus their production validation members compiled against cached xUnit `2.9.3` to a 7,680-byte in-memory assembly and passed 3/3. Current source/test syntax diagnostics are zero. AST validation proves every SQL enum cast is a direct `ValidatePersistedEnum` descendant and that the call-level reader/output ordinal traces for 12 affected methods are identical to `HEAD`.
- A broader in-memory whole-API compilation attempt is not counted as GREEN: after supplying the net10.0 and ASP.NET reference packs it stopped on eight unrelated stale-prebuilt/source-generator dependency gaps and emitted no assembly. It did not identify a semantic error in the new enum expressions, but it is not substituted for the blocked authoritative Release build.
- The canonical build-output Gate was not repolled without an external storage-state change and remains at the last bounded observation: `status=stop`, `measurementComplete=false`, `observedBytes=1,610,735,818`, `stopAtBytes=1,610,612,736`. Formal project xUnit, Release rebuild, fresh 23-project direct/transitive NuGet vulnerability audit, controlled live SQL enum/finalization corruption, restart/restore, alert/runbook evidence, and final user acceptance remain pending. No persistent probe output, new output root, deletion, database mutation, workflow/dependency/lock/SDK change, certificate/PFX/store access, user/CRM access, push, deployment, or release occurred. **repository/local contract passed; live production acceptance pending**.

### Current safe checkpoint (2026-09-21): persisted action-journal counters fail closed

- Frozen RED before the repair proved that persisted `EventSequence=0` and `DispatchCount=2` remained ordinary CLR integers at reconstruction and that no shared persisted-range validator existed. The minimal repair adds `ValidatePersistedInt32Range` and applies it at all ten relevant materialization boundaries: four `DispatchCount` reads, five `EventSequence` reads (including finalization convergence and both `INSERT`/`UPDATE OUTPUT` handles), and the event reader's `OperationSequence`. `DispatchCount` accepts only `0..1`; durable event/operation sequences accept `1..int.MaxValue`.
- An invalid counter raises `ActionJournalIntegrityException` before compatibility, transition, convergence, replay, event delivery, or provider/command dispatch logic can consume it. The exception contains only the opaque durable entity and field name, omits the rejected integer, has no inner exception, and performs no normalization, repair, row mutation, or retry. The existing downstream dispatch-count check remains as defense in depth. Replay tuple and schema are unchanged.
- Current repository evidence: both changed C# files have zero syntax diagnostics; Roslyn identifies exactly ten validator invocations (`DispatchCount=4`, `EventSequence=5`, `OperationSequence=1`); all 29 SQL raw-string blocks are byte-equivalent to parent `31554df`; the complete 22-entry `GetInt32` reader/output ordinal trace is unchanged. A zero-disk 2,560-byte exact-helper assembly preserved four legal boundaries and rejected three invalid cases without disclosure. The exact two new xUnit methods compiled against cached xUnit `2.9.3` into a 4,608-byte in-memory assembly and passed four focused invocations. No persistent probe output was created.
- This is focused repository evidence, not formal project xUnit or a controlled SQL tamper test. Real acceptance still requires SQL fixtures for negative/zero/over-one counters across each reader family, proof that no physical provider/command action is resent and no row is mutated, restart/restore behavior, alert redaction, and reviewed operator recovery. The canonical build-output Gate was not repolled without a relevant storage-state change and remains at the last bounded observation: `status=stop`, `measurementComplete=false`, `observedBytes=1,610,735,818`, `stopAtBytes=1,610,612,736`. A bounded `dotnet list CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore` run completed for all 23 projects with zero reported vulnerable packages; because it reused existing assets, the fresh restore-backed audit remains pending. Release rebuild, formal project xUnit, live SQL acceptance, real model task, and final user confirmation remain pending. No new output root, deletion, database mutation, workflow/dependency/lock/SDK change, certificate/PFX/store access, user/CRM access, push, deployment, or release occurred. **repository/local contract passed; live production acceptance pending**.

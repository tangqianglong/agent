# Agent 本机生产交付计划

更新：2026-09-18；唯一交付索引，分支codex/sql-fixture-cleanup-reliability。同一持续Goal已于2026-09-18T11:29:36.000Z经工具标blocked（未完成），第7节记录连续三轮同一权限阻塞；未新建/替换目标。最近实作提交36b3893e14ffe6eb84c663bbdf94a2bfa43176f5，修复前源码基线8e83f890af702d91fc9e90c0fe479604bf363b63；第2.13节修复真实读取响应未提供expectedFileHash的正常编辑缺口。冻结15例真实RED→相同15例GREEN，受影响文件/安全组合46例及DeveloperSessionRunner 2022例通过；均0失败/0跳过，Replay静态Gate通过。保持正文/JSON结构、编辑拒绝规则和Replay tuple不变。23项目audit核对49项依赖/政策hash未变后复用，不称刷新。当前根573,113,060字节（546.56MiB）；未操作系统/SQL/证书或调用模型，Hyper-V提案仍未授权/未实施；GitHub未重试、远端UNVERIFIED。真实隔离.NET任务、完整回归、SQL/模型/恢复和用户确认仍pending，不以本轮脚本模型/模拟命令替代。

**repository/local contract passed; live production acceptance pending**

这里只表示已列明的局部本地合同；完整回归、真实本机运行、安全与恢复验收均未完成，不是 production accepted。

## 1. 最新用户事实与范围

2026-09-18 用户原话：**“本地部署，然后githup只做版本管理啊”**。

- R1：首次交付运行在这台 Windows 本机；GitHub 仅保存源码版本。不再让用户选择云平台，不把 GitHub Actions 的历史计费问题当成本机交付的通用前置条件。
- R2：生产安全、隔离、SQL 持久化、真实模型调用、审批、取消、恢复、可观测性、回归与实际运行证据继续保留。NuGet direct/transitive audit、fail-closed 和 Replay 身份不得削弱。
- R3：旧“最终不留本地源码”与本机部署/活动开发有冲突，显式待澄清。建议解释为“保留一份活动源码与必要运行文件；版本历史放 GitHub，不制造各版本副本/备份”。本次不擅自认为旧要求已满足，也不删除 F:/kakou 或 .git；该保留问题不阻塞当前只读验证及计划修订。
- R4：不碰用户/CRM；归档上限仍为十进制 10,000,000,000 字节，不得改名/迁移规避。2026-09-18新增有限授权：协调会话独占清理执行，先只读盘点 F:/kakou-agent-generated-archive-20260902；完成保留路径约定后，仅删除可证明由Agent生成且已不用的临时测试项目/用例/输出。正式回归测试、未闭环失败证据、活动输出/缓存/运行态、用户/CRM数据、来源不明文件和五个继承未跟踪文件不在授权内。MAIN不并行盘点或删除，不新增扫描/备份根；具体既有拒绝与执行限制仍须遵守，不能再把全部生成物清理一概写成未授权。此为先前授权记录，归档已删除后的当前操作以R7为准，不继续归档盘点。
- R5：本次有限清理授权不扩展到其他操作：不启用虚拟化、不安装软件、不改服务/防火墙/DNS/证书、不访问证书存储或生成 PFX、不建立 SQL 库/身份、不做模型真实调用、不复制源码或擅建新输出根（R8明确批准的单一当前工作根除外）。不新建主任务，不新增/重启辅助 Agent。
- R6：2026-09-18用户再次明确核心交付验收：现有Agent完成一次受控真实.NET开发任务，读项目→改代码→构建/测试→修复→审查→用户确认成果。原本地安全/持久化/恢复要求作为该真实任务的必要边界保留，不扩张为全部云平台建设或用更多静态清单替代用户确认。

- R7：2026-09-18最新用户原话：“好了，现在kakou-agent-generated-archive-20260902已经删除了，继续开始任务吧”。协调者报告 F:/kakou-agent-generated-archive-20260902 的os.path.lexists=False；MAIN不重复遍历或恢复该根。原主线/原目标继续，不新建目标、助手、会话、源码副本；不安装软件或改SDK pin/锁文件。只复用已查实的常规SDK/共享依赖，新增当前工作输出位置须先明确小预算并获准，不能捆绑28GiB运行设施或恢复历史轮次。约16:24北京时间协调者恢复同一持续Goal，MAIN随后get_goal已实查active；此前SQL blocked及三次计数不计入本次续跑。16:33曾因输出目录边界标blocked；后续预算源码阶段17:03曾再标blocked。当前用户已明确批准R8范围，工具回读active；历史计数及未批准结论不再作为本轮阻塞。

- R8：2026-09-18用户针对唯一当前输出提案明确回复“允许”。仅创建/使用 F:/kakou/artifacts/current 及第2.5节五个角色目录，2GiB总预算、1.5GiB停止线、不自动扩容；首次已执行locked restore → Release build → 原32项资源准入回归。同一继续开发请求下，同一修复的后续非现场受影响验证沿用该根与预算，第2.7节已执行61/264与23项目audit，不另加逐命令审批门槛；这不是完整套件/现场副作用的一揽子放行。此目录授权不再重复索取；不包含28GiB运行设施、额外输出根、安装/证书/系统/SQL/模型配置、删除或旧归档恢复。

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

## 3. 具体最小本地运行候选 L1（方案，尚未授权实施）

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
- 早前9.61GiB空闲不满足建议门槛；第2.10节最新瞬时采样为13.24GiB，现满足拟议8GiB VM加4GiB主机余量的12GiB采样阈值，但尚未获准分配/启动，不能据此关闭容量或负载验收。实际分配前重测，不停止用户/CRM进程、不改其内存来凑预算。
- 若实施，唯一建议运行根为 F:/kakou-agent-runtime，总预算28 GiB；**本轮没有创建，也没有获得新根许可**。需用户明确批准运行预算及位置，不把旧归档迁入其中或绕过归档10GB规则。F盘当前卷空闲不代表归档合规或可立刻分配。
- 第2.10节已进一步核实SLAT/固件/VM monitor/DEP字段，但Hyper-V组件Disabled、vmms未发现，仍不能证明已可启动VM。Microsoft Hyper-V官方硬件要求页已只读获取（HTTP200，55766字节，SHA256=e01543b0fd1ea29280929fb92ab9a97e33e487351b0725bc3495efe9c1673cee）；其中Windows 11 Pro适用不等于本机SLAT/组件/容量已验收。参考入口：https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/host-hardware-requirements 。首轮Docker请求未得到正文；收口复核已获取Docker官方dockerd参考（HTTP200，663884字节，SHA256=965b899ce83f6acfb8c6c80ff2c05a8a1188d7843e04e6d1ee22f36d51dfc13a），据此排除同宿主多daemon首发建议。
- 一手支持性参考（2026-09-18读取，只证明机制文档，不证明本机适配通过）：https://docs.docker.com/reference/cli/dockerd/ 的Run multiple daemons；https://docs.docker.com/engine/security/rootless/ 及 https://docs.docker.com/engine/security/rootless/tips/ 的TLS端点/资源限制；systemd官方源 https://raw.githubusercontent.com/systemd/systemd/main/man/systemd.exec.xml 的NetworkNamespacePath。rootless的CPU/内存/PID限制需要cgroup v2/systemd及控制器委派，不能以默认支持作假设；未执行文档中的任何安装/修改/删除命令。

### 3.3 实施顺序（只读metadata已执行，其余配置/部署未实施）

1. 现有SQL版本/版别见第2.4节，五主体/profile合同见第2.8/3.3.1节；第2.9节已实查混合认证开启、常规TCP配置禁用及回环监听快照，不重复查询。第2.10节已确认Hyper-V组件尚未启用，未继续查询网络；下一项按第3.3.2节申请必要组件的最小系统变更，不再重复metadata。SQL限定地址仍未知，在组件/网络边界确认前不申请或执行全网监听/重启；只读访问不授权建库、证书、服务或网络改动。
2. 单独批准Hyper-V组件/可能的重启、受限虚拟网络、VM与运行根；不把WSL/Docker Desktop安装列为隐藏步骤。虚拟化层适配与资源验证失败则停，不自动换产品或启用云。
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

### 3.3.2 下一决定性步骤：必要Hyper-V组件的最小变更提案（未授权、未实施）

第2.9/2.10节已给出决定性事实，不再重复SQL认证/监听或Hyper-V盘点。L1不能复用一个正在运行的Hyper-V环境；继续虚构SQL宿主虚拟IP或先开启全部网卡监听是不安全的。**下一项所缺的是一次必要Windows组件变更的明确授权与受控管理员执行上下文**；当前进程非管理员，不自行触发UAC、借其他账户/服务代跑或把普通“继续开发”解释为提权授权。此为M0子项边界，不自动将整个Goal标blocked。

| 项目 | 已实查当前值 | 本次拟议目标及边界 |
| --- | --- | --- |
| Hyper-V核心 | Hypervisor、Services均Disabled，vmms未发现，HypervisorPresent=false | 仅启用Microsoft-Hyper-V-Hypervisor、Microsoft-Hyper-V-Services；Windows必需父项/默认依赖随-All处理，并记录实际变更；不伪称只改变三个位或启用后已可运行 |
| 必要管理命令 | Microsoft-Hyper-V-Management-PowerShell为Disabled | 一并启用该PowerShell管理组件，供后续受控虚拟网络/VM管理；不主动选择GUI管理器、WSL、Docker Desktop或其他产品 |
| 执行身份/重启 | 当前进程非管理员；未取得维护窗口 | 获准后仅在用户批准的管理员执行通道操作；-NoRestart禁止本次命令自动重启。启用可能注册/改变必要服务，NoRestart不等于零系统变动或已生效；后续Windows重启会中断SQL/CRM，必须另定窗口，不能现在重启 |
| 来源/磁盘 | 六组件为Disabled而非Absent；载荷完整性/系统维护容量未验收 | 使用-LimitAccess阻止向Windows Update补源，不添加外部下载源/安装器；该参数不等于所有策略修复源均在本机。实施前若发现缺源/外部策略源、容量不足或维护冲突即停，不删文件、联网补齐或无限扩容。Windows组件存储/默认维护日志属于这次系统变更，不能假装受原2GiB构建根配额覆盖 |
| SQL/网络/运行设施 | SQL TCP Disabled；尚无已核实Agent側宿主虚拟IP | 全部保持不动：无SQL配置/重启、建库/账户、证书/PFX/store、交换机/防火墙/NAT、VM/VHD、28GiB运行根、模型调用或源码副本；不把这些捆进本次授权 |

下面是**待授权方案文本，不是已执行命令**；只有范围与管理员执行方式明确后才进入实施前检查：

```powershell
Enable-WindowsOptionalFeature -Online `
  -FeatureName @('Microsoft-Hyper-V-Hypervisor',
                 'Microsoft-Hyper-V-Services',
                 'Microsoft-Hyper-V-Management-PowerShell') `
  -All -NoRestart -LimitAccess
```

- 实施前仅核对管理员能力、指定组件当前值、系统卷维护余量/待决维护状态及修复源边界；发现与本次证据不一致或权限/源受限即停，不换工具/身份重试。现有2GiB输出授权不是此系统操作批准，也不新建Agent工具/输出根。Windows服务化步骤不使用构建预算监控器强杀系统servicing；先确定空间与维护条件，不能承诺组件/OS写入被硬限于2GiB。
- 验收只记录Windows命令返回状态、六个指定组件的新状态及RestartNeeded；若要求重启，结果标“启用待重启”，不标Hyper-V/Agent已就绪，不自动继续建VM。条件工时为获准及维护就绪后15–30分钟首次启用观察，操作系统维护/重启等待另计。
- 回退也不是当前授权：保留本次Disabled基线与实际新增依赖清单，按Windows依赖顺序只逆转本次从Disabled→Enabled的项；不使用-Remove、不删除VM/用户文件、不自动重启。若出现其他维护或所有权不清，不自行扩大禁用范围；先提交差异和所需回退窗口。之后启用SQL仍须给精确接口/端口/共享实例影响及单独授权；不更改已经满足的混合认证。
- 官方机制依据：https://learn.microsoft.com/en-us/windows/win32/cimwin32prov/win32-optionalfeature 、https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/get-started/Install-Hyper-V 、https://learn.microsoft.com/en-us/powershell/module/dism/enable-windowsoptionalfeature?view=windowsserver2025-ps 。-All会启用父项及其默认依赖，不表述成仅启用列名而无依赖变化；-LimitAccess只阻止Windows Update回退，不能替代修复源/权限核对。

M0整体/M2仍PENDING。此提案推进的是原本机隔离执行路径，不偷偷改成无隔离Host执行、不把结果SQL扫描或现有profile单测冒充“Agent真实读改构建修复审查确认”闭环；没有新证据前不重复相同检查、另造辅助工具或改做无限硬化。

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

新增registry、两个隔离builder及证据所需空间尚未测得；第3.2节28GiB只是起步运行预算，**没有证明包含构建缓存/分发副本**。不能自动扩容、另建输出根或利用版本槽绕过归档10GB。正式配置申请必须给出逐目录预算及可用空间证据；只复用当前checkout/工具，任何候选制品输出位置须先批准，不生成源码副本。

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
| M0/P0 | 本机拓扑与资源/身份/存储配置可执行；不再待选云平台 | 整体PENDING；第2.8节29内存profile及五主体源码映射LOCAL-PASSED；第2.9节现场事实为混合认证开启、TCP配置禁用/监听仅回环，非专库/身份/TLS验收。第2.10节已实查Hyper-V组件Disabled/硬件字段满足/当前进程非管理员，未查询网络。下一项为第3.3.2节三项必要组件及依赖的NoRestart最小变更授权和管理员通道，不再重复SQL/组件查询 | 获准且系统维护条件满足后15-30分钟首次启用观察；重启/网络/VM/SQL仍是后续独立范围，不承诺此一步完成部署 |
| M1a/P0 | 候选SHA完成保持原断言/身份的本地完整构建、测试、审计/扫描；真SQL/Docker零未解释skip | PENDING整体；第2.6/2.7节当前LOCAL-PASSED：Unit 12/Integration 19项目图locked restore/Release build、原32及受影响264/61、全23项目direct/transitive audit；32包含于264。45/11108与旧证据仍HISTORICAL，不能外推全套通过。资源准入修复受影响回归已收口；第2.8节完成29项SQL连接profile内存测试，第2.11节完成恢复顺序修复及2022项DeveloperSessionRunner原身份/新增回归，第2.12节新增真实文件工具组合2例及同路径9项回归（合计11）；第2.13节修复读取hash缺失，15新例/46受影响例/2022恢复例及Replay Gate通过，均仍非全套。M0的SQL认证/TCP现状已实查，虚拟化前提也已实查（第2.10节），下一系统动作尚需第3.3.2节范围授权；不重复绿灯/只读盘点、不改workflow、不等账单恢复 | 完整回归需先复核受限副作用/原执行边界，时长待测，不从325/11108外推 |
| M1b/P0 | Windows历史20逐项原样复现与产品/环境归属，冻结RED最小修复同一GREEN；8个旧skip有原始身份/原因 | AUTH-BLOCKED仅受限PFX/store步骤，其他本地安全步骤继续；MAIN不换工具绕过 | 获准且环境就绪后30-60分钟首轮归属，修复未知 |
| M2/P0 | 本机真实Agent任务+审批/拒绝/取消/隔离build-test-提交，跨进程重启恢复及SQL一致性 | PENDING整体；第2.11节已验证失败→修复→签名回执→恢复的离线合同，并修复无效日志拒绝过晚；第2.12节补齐真实文件/哈希/检查点/签名组件组合与新目录恢复；第2.13节补齐模型从读取响应取得安全编辑hash的正常路径，冻结RED→GREEN；上述均不是实际隔离编译、真实模型或跨进程SQL验收。继续按第3节受控任务上线顺序，系统动作先满足第3.3.2节最小授权，不为此扩大云端范围 | 环境齐备后1-2工作日首次验收，缺陷另计 |
| M3/P0 | 本地不可变制品来源、审计、摘要、独立验真与回滚记录；不能以源码push替代 | PENDING；第3.4节已形成基于源码的精确差异/实现授权草案，尚未批准/实现/实机验真；不执行替代发布或删Gate | 方案批准/工具齐备后0.5-1日；签收与扫描工具条件待核实 |
| M4/P0 | 本机日志/指标/告警、资源负载、freeze/drain、重启/异常终止、独立备份恢复与回滚达到现有适用阈值 | PENDING；需要限定演练窗口，不操作用户/CRM、共享服务或用户文件 | 环境齐备后1-3工作日首次演练；不是HA承诺 |
| M5/P0存储 | 活动源码保留冲突有明确结论；归档<=10,000,000,000字节；仅清理可证明自有且废弃的临时产物，保护项完整；运行预算经批准 | 旧根已由用户删除，助手未删除或重建；不能再复用旧输出。2GiB当前工作目录已批准，第2.6/2.7节真实构建/回归/audit已完成，最新完整采样573,113,060字节（546.56MiB）（第2.13节）；历史具体执行层限制不因此解除 | 此目录权限子项已关闭，不再索取重复授权；当前输出用于后续验收须保留，未宣布废弃目录；其他运行设施与活动源码旧要求冲突仍待处理，不捆绑恢复历史。协调者清理范围保持独立，不预报回收量 |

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
- 前轮修复/计划提交时goal曾为active；随后MAIN把自行加设的SQL逐命令审批门槛误作明确授权阻塞，连续三次核查后将同一goal标blocked。第2.4节已纠正归属并推进一次实际查询；本次工具仍回读blocked，未伪称恢复、未新建目标、未宣称complete。thread仍为01a00e63-580f-7010-b0d6-68cf861c34d3。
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

### 当前安全检查点：连续三轮权限阻塞，Goal已blocked（未完成）

- 2026-09-18T11:29:36.000Z，原thread/goal 01a00e63-580f-7010-b0d6-68cf861c34d3由update_goal实际回读blocked；objective、既有成果及未验收要求不变，不新建目标。最后有实质进展的提交为36b3893；之后三轮均只核对相同HEAD/计划/授权，没有在途验证句柄、新源码变更、测试或验收进展，分类为no progress而非verified wait。此次状态同步不冒充交付进展。
- 同一阻塞：第3.3.2节必要Hyper-V组件及依赖的最小变更尚无明确批准，也没有获准的管理员执行通道。用户要求本机配置改变须先提交精确方案/最小授权；自动目标续跑不解除该范围，也不扩大原2GiB输出授权。解除请求仍仅为该节三组件/-All/-NoRestart/-LimitAccess及受控管理员方式；实施前检查维护状态、容量和来源，不自动重启、不捆绑VM/SQL/网络/证书/模型/28GiB设施。
- 已检查剩余M0–M4：真实隔离任务/SQL恢复需环境；历史TLS原样复现含明确受限PFX/store操作；本地发布方式改变/运行演练另有既定范围。当前没有证据支持绕过这些限制或用新替身用例关闭现场要求；不为保持active而重复绿灯、盘点、网络轮询或无限缺陷搜索。收到明确授权或真实外部状态变化后按新的blocked审计继续原目标，不沿用旧三次计数直接停。
- 本轮仅同步本计划状态，未执行系统操作/删除/安装、未新增输出根/证据副本、未push。保留第2.13节验证与预算的观察时间/适用性，不声称本轮重测；所有现场/完整回归待验收项仍pending。repository/local contract passed; live production acceptance pending。

## 8. 不变量与索引

- Replay不变：openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec。
- NuGet true/all/low、locked restore、trusted signers、warnings-as-errors不变；fail-closed、mandatory测试、既有11108回归身份不削弱；DurableCommandExecutorTests仍ReceiptStructure-only。
- 既有生产/运行要求入口：F:/kakou/docs/production-deployment.md、F:/kakou/docs/operations-runbook.md、F:/kakou/docs/submission-admission-control.md、F:/kakou/docs/event-archive.md。适用性以本计划第4节为索引，不能用本计划概括文字静默省略安全检查。
- 主线独占本计划、业务代码/测试与重构建；协调文件及两份已结束助手报告不在本轮写范围。

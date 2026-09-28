# 受控真实 .NET 任务验收

此入口用于首发本机部署的决定性验收：Agent 必须在隔离工作区中完成一次真实 C#/.NET 任务，经历规划、修改、首次验证失败、修复、复审、最终构建/测试、受控源码集成和用户批准。GitHub 只负责版本管理；本合同不依赖 GitHub Actions、Azure、GHCR 或 Kubernetes。

## 输入边界

`tools/ci/verify_controlled_dotnet_task.py` 只读取 `CodingAgent.TrajectoryExport` 生成的 metadata-only JSON。它要求：

- `provider=SqlServer`、`readOnly=true`、trajectory v1 与脱敏 v1；
- `exportId` 必须是非空、全小写、带连字符的规范 UUID `D` 文本；`generatedAtUtc` 必须严格匹配 .NET 导出器的 UTC JSON 形态 `YYYY-MM-DDTHH:MM:SS[.1-7位小数]+00:00`，并基于验收主机可信 UTC 时钟处于最近 24 小时内且不得比当前时间超前 5 分钟以上；花括号/大写/无连字符 UUID、空格日期分隔符、`Z` 后缀或超过 7 位小数均拒绝；
- 所有由 .NET `int` 导出的 attempt、结果/测试/Quality Gate 计数和整型完整性计数都必须落在有符号 32 位范围内；sequence、elapsed/duration milliseconds 与 `missingSequences` 保持非负有符号 64 位合同，不能为了统一检查而错误缩窄；即使越界计数在 JSON 内部自洽也必须拒绝；
- 完整、连续、无漂移、未截断的终态事件序列必须从 sequence 1 的 `Job/Pending` 入队证据开始，且后续关键生命周期证据必须同时匹配规范类别与状态（例如 `Planning/Planning`、`Development/Developing`、`Validation/Validating`）；非空 `approved` 只能出现在真实生产路径会携带决定值的 `Review` 或 `Approval` 类事件，Job/Planning/Development/Validation 等类别上的合成审批值必须拒绝；每次进入初始或修复后 Validation 之前，都必须先出现 `Review/Reviewing` 且 `approved=true` 的已完成审核，只有 `review.started` 的缺失决定或 `approved=false` 的拒绝审核不能解锁后续阶段，但可在之后真正通过审核前作为历史事件保留；CherryPick 的审批侧集成事件由导出器按 `approval.*` 前缀规范化为 `Approval/Integrating`，并且必须显式携带 `approved=true`，不能用拒绝/缺失决定或实际导出器不会产生的合成 `Integration/Integrating` 代替；
- Job/Run/Result 均为 `Succeeded`，未取消，真实请求 commit 与人工审批；
- `approvalMode=CherryPick`，因此批准后候选提交已受控集成，而不是仅保留一个待人工再集成的 commit；
- 至少一个真实变更、一次 build-fix 迭代、两轮审核；
- 生命周期顺序至少为 Planning → Development → Review → Validation → repair Development → repair Review → Validation → approval-side Integration → final approved；
- 不得用历史上已通过的一段生命周期为最终版本放行：最后一次批准侧集成之前的 Validation 必须晚于所有后续 Planning/Development/Review。之后再修改或复审，必须重新验证并重新经过批准侧集成；只有重验而没有新的集成也拒绝；该 Validation 前最近一条 Review 必须明确 approved=true，不能复用后来已被未完成/拒绝审核取代的旧批准。已审补丁在验证前应用到工作区、以及批准侧集成期间再次验证源码属于合法路径，仍允许；此检查只绑定脱敏事件顺序，不宣称能从这些元数据证明逐文件补丁身份或真实执行。
- Build 与非空 Test 均成功，测试计数自洽，所有 Quality Gate 成功；
- 最终事件是 `Succeeded` 且 `approved=true` 的 Approval；
- 原始 prompt、源码、patch、路径、命令与输出继续由 trajectory 脱敏合同排除；
- SQL 导出器声明的三条限制说明必须逐字、顺序一致地匹配已审阅合同，不能以任意三条非空文本代替只读身份、快照一致性和脱敏边界。

路径必须是规范绝对路径，任何 symlink/reparse、hardlink 别名、重复 JSON 键、BOM、未知字段、未知枚举、尺寸/mtime 漂移或合同缺项均返回非零。输入必须始终是单一 hard link 的普通文件；验收器通过 `os.open` 使用平台可用的 `O_NOFOLLOW`/`O_CLOEXEC`/`O_BINARY`，将路径快照绑定到打开的 descriptor，在 handle 仍打开时再次逐级检查所有路径组件未变成 symlink/reparse，并在读取后复核同一 handle 的 identity/change-time 以及关闭后的规范路径 identity。JSON 整数在转换前限制于 .NET `Int64` 域，超长或越界整数以固定退出码 `3` 拒绝且不得泄露 traceback。验收器不连接 SQL、不读取源码、不执行命令、不写 receipt。

## 现场步骤

1. 以 `CommitChanges=true`、`RequireHumanApproval=true`、`ApprovalMode=CherryPick` 提交一个批准的、有意包含可修复失败的真实 .NET 任务。
2. Agent 完成最终测试并停在源码集成审批点后，由用户审核成果并批准；拒绝或未确认不得改写成通过。
3. Job 在 SQL Server 中成为终态后，使用 SELECT-only 身份和已构建的同 digest Release 工具导出：

```powershell
$env:ConnectionStrings__CodingAgent = '<select-only-sql-connection-string>'

$trajectory = 'F:\kakou\artifacts\current\evidence\controlled-dotnet-task-trajectory.json'
dotnet run --project F:\kakou\tools\CodingAgent.TrajectoryExport -c Release --no-build -- `
  --provider sqlserver `
  --connection-string-env ConnectionStrings__CodingAgent `
  --job-id <terminal-job-guid> `
  --output $trajectory `
  --page-size 250 `
  --max-events 100000

py -3 -B F:\kakou\tools\ci\verify_controlled_dotnet_task.py --trajectory $trajectory
```

成功时 stdout 只有一个有界 JSON 摘要，包含输入字节的 SHA-256、验证事件数、修复次数、通过测试数和通过 Gate 数。合同拒绝和文件读取/检查错误均只写有界 stderr、固定返回退出码 3，不输出 traceback、底层路径细节或输入提供的重复/未知 JSON 字段名，避免将恶意字段名放大或注入日志。

## 证据边界

此校验器通过只表示“给定 SQL trajectory 满足受控任务闭环合同”。24 小时窗口拒绝陈旧文件，但不单独证明同一窗口内的唯一性、来源签名或证据保管链；现场仍须保留本次导出的 SHA-256、操作时间和受控主机记录。在真实 SQL Job、真实模型调用、真实隔离工作区、最终用户批准和导出物尚未出现前，单元测试或合成 trajectory 不能冒充现场验收。它也不替代本地 systemd/VM、恢复演练、权限、可观测性、NuGet 漏洞审计、Replay 或完整回归。

固定阶段结论仍为：**repository/local contract passed; live production acceptance pending**。

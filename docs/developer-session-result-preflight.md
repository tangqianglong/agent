# Developer completion-result SQL 预检

`CodingAgent.DeveloperSessionResultPreflight` 是 schema v2 发布前的只读全量兼容性 Gate。它面向 `agent.AgentDeveloperSessionCheckpoints` 与 `agent.AgentDeveloperSessionResults`，用于证明**目标版本 reader 能读取当前数据库中的每个 Completed result**；它不会迁移、修复、重算 hash 或回写任何记录。

## 1. 必须何时运行

以下变更禁止直接 rolling overlap，发布前必须冻结入口并把旧 Worker drain 到 0：

- completion-result writer/reader schema 变化；
- canonical JSON、enum、encoder、payload/path 上限或 semantic validation 变化；
- checkpoint/result generation coupling 或 Completed 恢复逻辑变化；
- 从仍可能写 schema v1 的版本升级到当前 schema v2 writer。

冻结期间不得恢复提交、审批集成或可完成 Developer session 的 Worker。否则预检完成后新增的 result 不在证据范围内。

## 2. 校验范围

工具在一个 SQL `Serializable` transaction 中执行单条、流式 `FULL OUTER JOIN` 查询，并检查：

- checkpoint state 是否为 reader 支持的 `Prepared/Materialized/Completed/ManualRecovery/Aborted`；
- 每个 `Completed` checkpoint 是否恰有一个 result，非 `Completed` checkpoint 是否错误地出现 result；
- checkpoint/result `SessionId` 与 `SessionGeneration` coupling；
- schema distribution，以及 schema 是否仅为 legacy normalized v1 或 lossless v2；
- canonical JSON bytes、strict member/enum contract、payload SHA-256；
- work-item/author、operation/content state、exact `OriginalContentHash`；
- portable canonical relative path、路径长度、drive/ADS/traversal/control-character/case-insensitive duplicate；
- payload SQL byte length。超过 4,000,000 bytes 的 row 不会被加载到进程内存，而是直接计为 blocker。

schema v1 只保留兼容读取。若历史 v1 canonicalization 已把 CRLF/Unicode 归一化到与 `OriginalContentHash` 不一致，预检必须 fail closed；禁止通过 UPDATE/DELETE 或重新计算 hash 伪造原始 evidence。

## 3. 安全边界

连接串只能由环境变量注入。工具会覆盖以下 SqlClient 设置：

- `Application Name=CodingAgent.DeveloperSessionResultPreflight`；
- `ApplicationIntent=ReadOnly`；
- `Pooling=false`；
- `ConnectRetryCount=0`。

`ApplicationIntent=ReadOnly` **不是权限边界**。DBA 必须使用与 runtime 分离的临时 SQL identity，只授予这两张表所需的 `SELECT`，并人工审计 database/schema/server role、DDL、`EXECUTE`、ownership chaining 和 impersonation。工具本身只发送 transaction/SELECT/COMMIT，不包含 INSERT、UPDATE、DELETE、MERGE、DDL 或 procedure execution。

result payload 可能包含源码、diff 和命令建议。工具必须在受控主机运行；虽然输出与错误只包含 aggregate count、schema distribution 和固定问题代码，不包含 SessionId、JobId、文件路径、payload、Prompt 或连接串，但进程本身仍会为语义校验读取上限内的私有 payload。不得启用 process dump、命令 trace 或未经批准的诊断采集。

`Serializable` 会保持一致的 checkpoint/result 视图，也可能阻塞 writer；这正是必须先冻结提交并 drain Worker 的原因。不要在仍有生产写入时运行。

## 4. 使用方式

生产镜像内：

```bash
export CODING_AGENT_DEVELOPER_RESULT_PREFLIGHT_CONNECTION='<SELECT-only SQL connection>'
dotnet /opt/coding-agent/tools/developer-session-result-preflight/CodingAgent.DeveloperSessionResultPreflight.dll \
  --connection-string-env CODING_AGENT_DEVELOPER_RESULT_PREFLIGHT_CONNECTION \
  --timeout-seconds 600 \
  --json
```

源码工作区：

```powershell
$env:CODING_AGENT_DEVELOPER_RESULT_PREFLIGHT_CONNECTION = '<SELECT-only SQL connection>'
dotnet run --project tools/CodingAgent.DeveloperSessionResultPreflight -- `
  --connection-string-env CODING_AGENT_DEVELOPER_RESULT_PREFLIGHT_CONNECTION `
  --timeout-seconds 600 `
  --json
```

不支持 inline/direct connection-string 参数，避免凭据进入 shell history、进程列表或 CI 日志。

## 5. Exit code 与证据

| Exit code | 含义 | 发布动作 |
|---:|---|---|
| `0` | 全量扫描完成且无 blocker | 可进入下一 Gate；仍不是生产验收全部完成 |
| `2` | 参数错误 | 修正调用，旧结果无效 |
| `3` | 扫描完成但存在不兼容/损坏 row | 阻断 rollout，隔离对应 workflow 进入人工恢复 |
| `4` | connection/query/transaction/cancellation 导致扫描不完整 | 阻断 rollout，从头重新执行完整扫描 |

JSON/human 输出都携带固定报告版本 `coding-agent-developer-session-result-preflight/v1`；下游留证与解析必须先验证该版本，不能把未知 schema 当作成功。保存：镜像 digest 或 CI artifact SHA-256、工具输出、UTC 时间、数据库/备份变更单引用、Worker=0 与入口冻结证据、SQL identity 权限审计。输出故意没有 row identity；若需要定位，必须由 DBA 在单独受控流程中使用等价只读条件定位，不能扩大该工具的公共输出面。

## 6. 当前验收边界

仓库内已有 13 个单元测试，覆盖 fake streaming source、partial-scan、schema distribution、coupling、corrupt artifact、oversized payload、输出脱敏、CLI、connection-string safety 和单条 SELECT/FULL OUTER JOIN/bounded payload/no-mutation query-shape；工具已发布到 production CI artifact 和生产镜像。另有 4 个真实 SQL 集成门禁覆盖 clean schema v2、missing/orphan FULL OUTER JOIN、超大 payload 不物化和缺表 query failure fail-closed，`production-ci` 通过 `CODING_AGENT_REQUIRE_SQL_TESTS=true` 禁止跳过。

当前开发环境没有真实 SQL Server，因此尚未验证真实表数据量下的执行计划、Serializable key-range lock、阻塞/死锁、只读副本路由、权限负向测试、断连、`KILL SPID` 或完整扫描时间。生产/staging 必须零 skip 运行并保留证据。该 Gate 只证明 immutable Completed result 可被目标 reader 完整校验，不证明 Git、process、filesystem、provider 或 Docker 副作用 exactly-once。

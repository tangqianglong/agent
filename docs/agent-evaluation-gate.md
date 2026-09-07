# 版本化 Agent Evaluation Gate

`CodingAgent.Evaluation` 区分两种用途：

1. **summary**：兼容原有离线聚合，只用于观察任意 Job 目录的成功率、验证通过率、耗时和调用量；
2. **gate**：对经过评审、版本化、固定任务和固定 fixture 集合执行 fail-closed 回归判定，并生成 `coding-agent-evaluation-evidence/v2`。

summary 不是发布门禁。只有 suite、fixture registry、fixture bytes 和 exact Job set 全部满足合同，且所有阈值通过时，gate 退出码才为 `0`。

## 1. 威胁模型

普通“挑一个 Job 目录做平均值”可以被以下方式误导：

- 删除失败任务，只保留成功任务；
- 对同一任务运行多次，只选择最好的一次；
- 把未终态或缺少 result/timestamp 的记录混入分母；
- 修改任务 Prompt、fixture 或 source identity，但继续沿用旧基线；
- 只在 suite 中声明任意 `fixtureDigest`，却不验证 runner 上的真实 fixture bytes；
- 在验证过程中替换、增加、删除、硬链接或重定向 fixture 文件；
- 让损坏 JSON、重复属性、未知字段或文件名/JobId 漂移被宽松 parser 忽略；
- 在报告中复制 Prompt、源码路径、命令输出或 provider payload。

Gate 要求 exact set，并分别提交 suite 原始字节、fixture registry 原始字节、内容寻址 fixture set 和 Job 文件完整字节集合。Evidence 不复制 Prompt、`ProjectPath`、`SourceIdentity`、fixture 内容、patch、命令输出或事件正文。

## 2. Suite 合同

Suite schema 固定为：

```text
coding-agent-evaluation-suite/v1
```

最小结构：

```json
{
  "schemaVersion": "coding-agent-evaluation-suite/v1",
  "suiteId": "production-smoke",
  "suiteVersion": "v1",
  "fixtureDigest": "sha256:<64 lowercase hex>",
  "tasks": [
    {
      "taskId": "fix-parser",
      "requestTask": "修复解析器并补充回归测试。",
      "requestTaskSha256": "sha256:<SHA-256 of the exact normalized requestTask>"
    }
  ],
  "thresholds": {
    "minimumSuccessRate": 1.0,
    "minimumValidationPassRate": 1.0,
    "maximumP95DurationSeconds": 1800,
    "maximumAverageLlmCalls": 40,
    "maximumAverageReviewIterations": 3,
    "maximumAverageBuildFixIterations": 2,
    "maximumDeterministicFallbackRate": 0.25
  }
}
```

规则：

- `suiteId`、`suiteVersion`、`taskId` 只能使用小写字母、数字、`.`、`_`、`-`，长度 1–128；
- 最多 1000 个任务；task ID 与 request digest 都必须唯一；
- `requestTask` 最多 100000 字符；仅 CRLF/CR 会规范为 LF，尾随空格等其他内容保持有意义；
- `requestTaskSha256` 必须和精确 Prompt 匹配；不能只修改 Prompt 而沿用旧 digest；
- `fixtureDigest` 必须与 registry 和现场验证得到的内容寻址 commitment 完全相同；
- 所有阈值必须显式存在、有限且在合法范围内；未知字段和重复 JSON 属性由 strict parser 拒绝。

每个 Job 的 `Request.SourceIdentity` 必须精确等于：

```text
benchmark://<suiteId>/<suiteVersion>/<taskId>@<fixtureDigest>
```

这个字符串是声明式绑定，不是签名，也不能证明 Agent 实际读取了这些 fixture bytes。生产 runner 仍必须把任务执行、只读 fixture mount、目标 commit/image、provider/model 参数和 runner identity 纳入外部 provenance。

## 3. 内容寻址 fixture registry

Registry schema 与 fixture-set commitment domain 分别固定为：

```text
coding-agent-evaluation-fixture-registry/v1
coding-agent-evaluation-fixture-set/v1
```

最小 registry：

```json
{
  "schemaVersion": "coding-agent-evaluation-fixture-registry/v1",
  "registryId": "production-fixtures",
  "registryVersion": "v1",
  "suiteId": "production-smoke",
  "suiteVersion": "v1",
  "totalFiles": 1,
  "totalBytes": 24,
  "fixtureDigest": "sha256:<canonical fixture-set commitment>",
  "fixtures": [
    {
      "path": "workspace/input.txt",
      "kind": "file",
      "length": 24,
      "sha256": "sha256:<SHA-256 of exact file bytes>"
    }
  ]
}
```

Registry 必须由受信 publisher 从冻结的 fixture staging area 生成并评审，不能由待评测 Agent 或同一不受信进程自行声明。格式要求：

- UTF-8、无 BOM、仅 LF、无 NUL；JSON 不允许 comment、trailing comma、重复属性或未知属性；
- entry 按 path 严格 ordinal 排序；path 使用 `/`，只能由可见安全 ASCII 组件组成；拒绝绝对路径、`..`、反斜杠、盘符、隐藏组件和别名；
- `kind` 只能是 `file`；1–10000 个文件；深度最多 16；path UTF-8 最多 512 bytes；
- 单文件最多 64 MiB，fixture 总量最多 2 GiB，registry 最多 4 MiB；
- `totalFiles`、`totalBytes`、每个 length/SHA-256、registry aggregate digest 与 suite `fixtureDigest` 必须相互一致。

Fixture-set digest 使用 domain separation、严格排序和长度前缀，绑定每个 entry 的 path、kind、byte length 与原始 32-byte SHA-256。输入顺序不会改变结果，路径或内容的任何变化都会改变 commitment。

### 3.1 `publish-registry` 的确定性生成

本地或隔离构建作业可以用同一个受测工具从完整 fixture root 生成 registry：

```powershell
dotnet run --project tools/CodingAgent.Evaluation/CodingAgent.Evaluation.csproj `
  --configuration Release `
  --no-restore `
  -- publish-registry `
  --fixture-root artifacts/benchmark/fixtures `
  --registry-id production-fixtures `
  --registry-version v1 `
  --suite-id production-smoke `
  --suite-version v1 `
  --output artifacts/registry/evaluation-fixture-registry-<commit>-<run>-<attempt>.json `
  --json
```

输出路径必须同时绑定 commit、run 和 attempt，并且此前不存在。publisher 会冻结 Fixture-root native identity，执行 no-follow/regular-file/hardlink/hidden/special-entry 检查、exact-set 枚举、稳定双读和最终逐文件复读；发布采用 durable、attempt-unique、never-overwrite 路径。只有命令退出码为 `0` 才表示 registry 已完成本地一致性发布。**本地执行者仍不是受信 publisher**：本地 JSON 没有 protected-environment approval、GitHub OIDC identity 或可验证 attestation，不能直接升级为正式 registry。

### 3.2 Protected registry publisher

正式入口固定为 `.github/workflows/publish-evaluation-fixture-registry.yml`，只允许 `workflow_dispatch`。仓库管理员必须预先创建 GitHub environment `production-evaluation-registry-publisher`，启用 required reviewers、prevent self-review、只允许 protected default branch，并在平台能力允许时禁止管理员绕过。受保护 job 之外的本地命令、普通 CI job 或手工重新上传都不得称为受信 publisher。

触发时必须提供：

```bash
gh workflow run publish-evaluation-fixture-registry.yml \
  --ref <protected-default-branch> \
  -f source_run_id=<successful-source-run-id> \
  -f source_run_attempt=<exact-positive-attempt> \
  -f source_artifact_id=<immutable-artifact-id> \
  -f source_artifact_name=<exact-reviewed-artifact-name> \
  -f source_artifact_digest=sha256:<artifact-archive-digest> \
  -f source_commit_sha=<lowercase-40-hex-default-branch-commit> \
  -f source_workflow_path=.github/workflows/<reviewed-source-workflow>.yml \
  -f source_workflow_sha256=sha256:<exact-workflow-file-digest> \
  -f registry_id=production-fixtures \
  -f registry_version=<immutable-version> \
  -f suite_id=production-smoke \
  -f suite_version=<immutable-version>
```

`source_run_attempt`、`source_artifact_name`、`source_workflow_path` 与 `source_workflow_sha256` 都是审批输入。environment reviewer 必须在批准前从独立变更单核对 exact run attempt、artifact ID/name/digest、commit、workflow path/file digest、suite/registry version；批准值不得从待批准 artifact 的自述内容回填。protected job 会用 GitHub Contents REST raw media type 从 `source_commit_sha` 重新取得 workflow 文件，要求 strict UTF-8、LF-only、final LF，并复算 SHA-256。source artifact 只接受来自同一 repository、non-fork head repository、成功完成、default-branch commit、exact attempt 且路径精确匹配的 `push`/`workflow_dispatch` run；artifact name、retention timestamp window、canonical run URL 以及 REST metadata 的 artifact/run/repository identity 必须与审批值一致。workflow digest 证明审批者和 publisher 看到同一 source workflow bytes，但仍不是 fixture 内容审核证明。

`source-artifact.json` schema 为 `coding-agent-evaluation-fixture-source/v3`。validator 对 exact source workflow bytes 执行保守依赖扫描：external `uses:` 只接受 `owner/repository[/action-path]@<40-character-lowercase-commit-SHA>`；mutable tag/branch、expression、local/`docker://` action、local/remote reusable workflow、quoted/explicit key、可隐藏 action 的 flow mapping 和 YAML anchor/alias/merge 一律 fail closed，同时要求 Workflow Runs REST 的 `referenced_workflows` 精确等于 `[]`。`workflowRun.actionDependencies` 采用 `coding-agent-evaluation-fixture-source-workflow-action-dependencies/v1`，digest 绑定 workflow digest 和严格 source-line 顺序的 exact references；这份 evidence 经 source receipt 进入 `coding-agent-evaluation-fixture-registry-publication-predicate/v5`。该约束不分析 `run:` 内的网络获取或脚本间接执行，reviewer 仍需审核 exact source commit 及 shell/script 行为。

工作流的信任顺序固定为：

1. 非受保护 `preflight` job 在 `ubuntu-24.04` 上对 exact commit 做 locked restore、完整 direct/transitive NuGet vulnerability audit、Python archive extraction policy/mutation suite、Release build、全部 `EvaluationCommandTests`，再生成 publisher bundle 的 canonical SHA-256 manifest；
2. protected `publish` job 只按 immutable artifact ID 下载 publisher bundle并先复核 manifest；随后先拉取 source artifact/run/workflow REST metadata，`validate-source` 必须在下载任何 source fixture archive 之前完成 provenance 绑定；
3. provenance 通过后，`actions/download-artifact` 以 `skip-decompress: true` 将 raw archive 放入 quarantine。`extract-source-archive` 独立复核唯一 regular/non-symlink/non-hardlink archive 的 size/digest，拒绝 path traversal、大小写碰撞、special/encrypted entry、非 stored/deflate 压缩和 zip bomb bounds，并用 exclusive create 写入全新 fixture root。正式 job 固定 `ubuntu-24.04` 并强制 `--require-fd-relative`，不允许 production 回退到 path-based 提取；每层目录必须通过 dirfd + no-follow handle binding 创建/打开。完成后执行 exact inventory terminal rescan、逐文件 SHA-256 terminal rehash；失败时仅对已验证子集执行 fd-relative partial destination cleanup，未知节点、identity replacement 或 cleanup 异常必须保留现场并 fail closed。Windows fallback 只覆盖本地 contract/mutation tests，不是生产证据；
4. 安全提取通过后才允许执行已验证 bundle 内的 `publish-registry`；C# publisher 对提取结果再次做 no-follow/native identity/hardlink/stable reread/exact inventory 复核，registry 文件名固定绑定 `github.sha`、`github.run_id` 和 `github.run_attempt`；
5. `publish-registry` 返回 `0` 后，prepare 必须严格验证 `source-extraction.json`，将其复制进 final publication，以 `sourceReceiptSha256` exact 绑定 `source-artifact.json`，并要求 extraction receipt 的 `fixtureDigest` 与 registry 对完整 canonical `(path, length, SHA-256)` 文件集合的 commitment exact 相等，再把 receipt SHA-256、artifact identity、required fd-relative evidence、terminal rehash checks 和该 `fixtureDigest` 写入 `coding-agent-evaluation-fixture-registry-publication-predicate/v5`；随后才可生成 subject manifest，并由 `actions/attest` 使用 OIDC 创建 attestation；
6. `finalize`、结构复核和带 exact signer workflow/digest、predicate type、source digest/ref、拒绝 self-hosted provenance 的 `gh attestation verify` 全部通过后，才能上传最终 publication。

如果 publisher 因发布后的 fixture 漂移返回非零，即使 attempt-local registry 文件已经落盘，也必须把它隔离为失败产物；禁止继续 prepare、attest、upload 或手工从失败 step 恢复。修复 source artifact 后必须使用新的 run/attempt 和新输出名重跑。

最终 publication 只允许 registry、source receipt、publisher manifest、subject manifest、predicate、attestation bundle 和 publication metadata；**不得包含 fixture bytes**。GitHub artifact retention、artifact ID/digest 与 attestation 提供 custody/provenance binding，但不是 WORM/object lock；删除权限、retention 到期和平台管理员能力仍需外部保留策略控制。registry 只证明受信 publisher 对 fixture 集合做过内容承诺，不是质量 evidence，也不证明 Agent 在运行时实际消费了这些 bytes。正式 benchmark 仍必须使用真实 provider/model、完整且不可挑选的 Job set、只读 fixture mount、批准 baseline、固定 runner/image/config 和不可变 evidence backend。

## 4. 现场 fixture 验证

Gate 对 `--fixture-root` 执行 fail-closed 检查：

- fixture root、registry 和每个 fixture file 必须是 regular、非 symlink/reparse、非 special entry；fixture file 和 registry hardlink count 必须为 1；
- hidden entry、未知文件、缺失文件、大小或 SHA-256 不符全部拒绝；
- 目录树必须与 registry 是 exact file set；验证末尾再次枚举，防止验证过程中增加或删除文件；
- 每个文件稳定双读并比较 native file identity、长度、版本元数据和 SHA-256；全部文件完成后再做最终内容读取，检测较早已验证文件随后发生的漂移；
- handle 解析后的 canonical path 必须等于预期路径，并且仍位于 fixture root；
- Windows 使用 `GetFileInformationByHandle`，Linux 使用 `statx`/`O_NOFOLLOW`；macOS 当前明确 fail closed，返回运行故障而不是降级检查。

这些检查降低常见 TOCTOU 和 artifact 替换风险，但不等价于文件系统快照或不可变存储。生产 runner 必须把 fixture bundle 挂载为只读，隔离同 UID 的敌对进程，并保留 bundle/object version 与发布 provenance。Windows/Linux 的 native 路径仍必须在对应受保护 CI runner 上执行；本机 Windows 通过不能替代 Linux 实机验证。

## 5. Exact Job 输入与 CLI

```powershell
dotnet run --project tools/CodingAgent.Evaluation/CodingAgent.Evaluation.csproj -- `
  gate `
  --jobs artifacts/benchmark/jobs `
  --suite artifacts/benchmark/suite.json `
  --fixture-root artifacts/benchmark/fixtures `
  --fixture-registry artifacts/benchmark/fixture-registry.json `
  --output artifacts/benchmark/evaluation-evidence.json
```

可追加 `--json` 把同一 evidence 输出到 stdout。每个 option 最多出现一次；重复 option 是 usage error。生产流水线通常只上传 `--output` 文件，避免扩大日志面。

路径隔离要求：

- evidence 必须位于 Job 目录和 fixture root 之外，且不得覆盖 suite/registry；生产流水线必须为每个 run/attempt 分配新的 attempt-unique 输出路径；
- Gate 在读取输入前拒绝已有 evidence 目标与解析到 alias/symlink/reparse 的输出目录；发布时使用同目录 `CreateNew` staging、`WriteThrough`、flush-to-disk、stable native reread 和 `File.Move(..., overwrite: false)`，因此已有或竞态出现的目标会被原样保留并以退出码 `5` fail closed（never-overwrite）；
- suite 与 registry 必须是不同 artifact，并且都位于 fixture root 之外；
- Job root 与 fixture root 不得重叠；
- registry、suite、fixture 和 Job 输入在运行前应冻结为只读；失败 attempt 不得覆盖或复用。

Job 输入目录规则：

- 只能包含 1–1000 个顶层 regular `.json` 文件；目录、symlink/reparse、临时文件和其他扩展名全部拒绝；
- Fixture root 在 registry 读取前固定 canonical non-link 的 Fixture-root native identity，并在 registry、递归枚举、每个 fixture 文件验证、最终复读和终末枚举前后重新检查，目录身份变化立即 fail closed；reviewed suite 与每个 Job 文件都使用 Windows/Linux native no-follow handle；hardlink count 必须为 1，并对 native identity、长度、版本元数据与 SHA-256 做稳定双读；Job root 在首次枚举前固定 canonical non-link 的 Job-root native identity，并在初始枚举、每个文件验证、最终复读和终末枚举前后重新检查，身份变化立即 fail closed；所有 Job 首轮验证后再次枚举 exact file set、重新读取每个文件并做终末集合复查，suite 也在 fixture/Job 验证后重新读取；
- 每个文件名必须精确为 `<jobId:N>.json`，大小不超过 32 MiB，总输入不超过 512 MiB；
- snapshot root 只允许 `job`、`events`、`idempotency`；未知字段、错误类型和任意层级重复 JSON 属性均拒绝；
- 每个 suite task 必须恰好匹配一个 Job；missing、unknown、duplicate、额外 Job 都使 input invalid；
- Job 必须终态，start/completion timestamp 有效，result 完整，Job/Run/Result terminal status 一致，计数非负；
- 阈值只在 input contract 完全有效后评估，避免对污染输入生成“通过”结论。

Job-set commitment 对按文件名 ordinal 排序后的文件名、长度和完整文件字节计算 SHA-256；suite commitment 对 suite 文件原始字节计算 SHA-256。两者都写入 evidence。

## 6. Evidence 与退出码

Evidence schema：

```text
coding-agent-evaluation-evidence/v2
```

除 v1 的 suite/Job/阈值信息外，v2 新增并要求：

- `fixtureRegistryId`、`fixtureRegistryVersion`；
- `fixtureRegistryArtifactSha256`：registry 原始字节 SHA-256；
- `verifiedFixtureDigest`：现场 fixture bytes 重新计算的 commitment；
- `fixtureFiles`、`fixtureBytes`；
- `fixtureDigest == verifiedFixtureDigest`，并与 suite/registry binding 一致。

Evidence 仍包含 suite artifact SHA-256、完整 Job set SHA-256、`InputValid`、`Passed`、聚合指标、每 task 非敏感运行元数据和稳定 issue code。持久文件固定为 UTF-8、无 BOM、LF 结尾，最大 16 MiB；发布后再次验证 regular/non-link、hardlink count、native identity、length、SHA-256 与完整 bytes。若 suite/registry/fixture 在进入语义评估前就无法安全读取或验证，或 evidence 无法完成 never-overwrite 发布，工具不会伪造/替换 evidence；发布记录必须保留退出码和受控 stderr。

| 退出码 | 含义 |
|---:|---|
| `0` | exact input 有效，全部阈值通过 |
| `2` | CLI 用法错误，包括缺失或重复 option |
| `3` | suite/registry/fixture/Job 合同无效，或 fixed set 被替换、缺失、重复、漂移 |
| `4` | 输入有效，但质量/成本/时延阈值回归 |
| `5` | 文件读取、写入、权限、取消、不支持的平台或其他运行故障 |

`2/3/4/5` 都必须阻断发布。Evidence 和 registry 都不是签名、OIDC identity、in-toto/SLSA provenance 或透明日志；发布系统仍必须把它们与 runner image digest、代码 commit、fixture bundle object version、模型/provider 配置和 CI identity 绑定并签名。

## 7. 当前边界

仓库已提供内容寻址 registry、现场 bytes 验证、exact-set 判定器、evidence v2、mutation/CLI 测试和隐私边界，并在 `production-ci.yml` 的 `ubuntu-24.04` `test-build-scan` 中静态固定独立的 `Run protected Linux evaluation artifact custody tests`。该 step 精确运行全部 `EvaluationCommandTests`；Linux 上若 directory symlink、file symlink 或 hardlink 能力不可用，测试必须失败而不是 return/skip。测试结果写入固定 TRX 路径，并由后续 `if: always()`、digest-pinned `upload-artifact` 使用 commit/run/attempt 唯一名称上传；缺失文件、hidden inclusion 或覆盖旧 artifact 都不能通过。但当前本机尚未取得这项 GitHub-hosted Linux step 的真实运行记录，且仍没有真实 provider、受信 benchmark publisher/runner、批准的生产 baseline、macOS 实机矩阵或不可变 artifact backend。因此：

- 单元/集成测试只能证明门禁合同，不能证明 Agent 质量；
- 不得把手工构造的 registry 或 Job JSON 当作正式 baseline；
- 不得把 summary 输出替代 gate evidence；
- registry 证明“验证器读取过哪些 bytes”，不证明 Agent 执行时真正使用了这些 bytes；
- 真实发布前仍需在受控 Worker、只读 fixture mount、固定代码/镜像、固定模型/参数和真实 provider 上执行完整任务集，并保留所有 attempt 与未裁剪 Job set；
- 仓库合同现在要求受保护 Linux step 零 skip 覆盖 `O_NOFOLLOW`/`statx`、hardlink、内容漂移、较早文件后续漂移、file-set drift、existing/racing output preserve、Job-root alias 与 evidence parent alias 拒绝；但只有真实 GitHub-hosted `ubuntu-24.04` run 的完整日志和结论才能证明该 step 实际执行，不能用 workflow 文本、本机 Windows green 或静态合同代替；
- 原子 no-replace 和发布后稳定复读不等于 WORM/object-lock、签名或在同 UID 敌对进程下的永久不可变性；CI 仍必须立即上传到不可变、按 attempt 分离的受控 artifact backend。

设计参考 [OpenHands automation](https://github.com/OpenHands/automation) 的运行历史/事件组织、[SWE-agent](https://github.com/SWE-agent/SWE-agent) 与 [SWE-ReX](https://github.com/SWE-agent/SWE-ReX) 的隔离 task deployment/trajectory、[SWE-bench](https://github.com/SWE-bench/SWE-bench) 的固定实例评测，以及 [OpenAI Evals](https://github.com/openai/evals) 的版本化 eval 定义。借鉴这些项目不代表本 registry 已获得它们的 provenance、安全或质量保证；正式基线必须来自可复现、受信且不可事后挑选的运行。

### 3.3 Publisher workflow 自一致性与仓库级安全 lint

protected publisher 的 exact workflow bytes 也是 source dependency policy 的被验证对象。顶层默认权限必须使用 block-style `permissions:\n  contents: none`，不能用 `permissions: {}`：两者都表达不授予默认 token 权限，但后者属于 scanner 明确拒绝的 flow mapping。`test_protected_publisher_workflow_satisfies_action_dependency_policy` 直接读取 `.github/workflows/publish-evaluation-fixture-registry.yml`，复算 workflow digest并执行同一 scanner，固定当前 10 条完整小写 40-character commit SHA action references。这样真实 workflow 与 mutation fixture 必须同时满足 policy。

repository workflow Gate 还运行 checksum-pinned `actionlint 1.7.12` 和 `zizmor 1.29.0`。zizmor固定 offline、no-config、no-ignores、strict collection、auditor persona，并阻断 low-or-higher/high-confidence findings；仓库内配置或 ignore不能降低该阈值。GitHub context 进入 shell 数据路径时必须先绑定到 step `env:`，`run:` 只读取 quoted shell variables；显式 job permission 必须保留可审计 rationale。informational 或 low-confidence finding 不属于该阻断阈值。该 Gate仍不替代对 exact `run:` shell/script、下载端点和间接执行的人工审核，也不构成 live protected-environment验收。

### 3.4 Protected publisher 的固定 GitHub CLI 与 verifier-step 合同

`publish-evaluation-fixture-registry.yml` 的最终 cryptographic verification 不得使用 runner ambient `gh`。protected `publish` job 必须运行仓库统一的 canonical installer：GitHub CLI `2.97.0` Linux amd64 archive SHA-256 `a2c9b8497e1f85b1ad0dfcb78b5a622e098801b8e461e459e88e1ee12f018112`、extracted binary SHA-256 `141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409`、HTTPS-only redirect 和 TLS 1.2+。installer 必须依次验证 archive、extracted binary、installed binary，要求 `/usr/local/bin/gh` metadata 精确为 `0:0:755:regular file` 并验证 exact version `2.97.0`。`GITHUB_PATH` 发布不是 verifier 的解析来源；最终命令必须直接执行 `/usr/local/bin/gh attestation verify`。

仓库级 validator 固定六个 workflow、六个 verifier job、九次 verifier invocation。publisher 的 installer 必须立即位于 `Cryptographically verify exact GitHub attestation identity` 之前；解析器以所有 YAML step list item 为边界，因此 named 或 unnamed interposed step 都会失败。verifier 入口再次复核 installed binary SHA-256、metadata 和 version，随后 exact step name 与完整 verifier-step SHA-256 继续绑定 repository/signer/source/predicate、实际函数调用、控制流和非零退出码传播。

完整 verifier job 另由独立 SHA-256 固定，要求 `runs-on: ubuntu-24.04`，禁止 job-level `continue-on-error`、`strategy`、`container`、`services`，并把 `if`、`needs`、`env`、`permissions`、`environment`、step 顺序与其余 job envelope 纳入审核边界。对应 Python mutation tests 与 C# 独立 verifier-step/full-job digest 复算必须同时通过。

这只加固 registry publication 的工具链与执行合同，不证明 protected environment 实际配置、GitHub OIDC/Sigstore 服务、Artifact REST/GHCR custody、fixture live bytes 或 Agent quality gate 已完成。正式状态仍是 `repository/local contract passed; live production acceptance pending`。

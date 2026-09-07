# Docker executable 与 TLS identity 生产合同设计

## 1. 决策摘要

Docker execution identity 采用单向版本演进，不在原有 durable row 上重解释：

| durable command envelope | Docker environment descriptor | target descriptor | 状态 |
|---|---|---|---|
| schema `6` | `command-execution-environment/docker/v9` | schema `4` / `command-target-environment/v4` | terminal historical/read-only |
| schema `7` | `command-execution-environment/docker/v10` | schema `5` / `command-target-environment/v5` | terminal historical/read-only |
| schema `8` | `command-execution-environment/docker/v11` | schema `6` / `command-target-environment/v6` | current |

**Production current tuple 只能是 durable schema `8` + environment fingerprint schema `2` + Docker descriptor `command-execution-environment/docker/v11` + target schema `6`/`command-target-environment/v6`.** schema `1`–`7` 只允许读取 terminal history；任何 active historical command 都 fail closed，禁止回填、原地升级或按 current 配置重新解释。

Docker v10 已固定 Docker CLI executable identity、explicit-mTLS client profile、CA trust-set identity、leaf-first client certificate chain identity、client leaf DER/SPKI identity和进程私有 immutable TLS snapshot。Docker v11 在此基础上增加远端 daemon server leaf DER 与 server public-key SPKI 的双 pin，并把有界 TLS peer probe 设为启动 Docker CLI 前的强制门禁。

## 2. 上游参考与采用边界

- [OpenAI Codex Linux sandbox](https://github.com/openai/codex/tree/main/codex-rs/linux-sandbox) 体现“安全边界必须在执行点 fail closed 强制，而不是只依赖高层 prompt 或协议字符串”的原则；本项目不复制其 Linux-only sandbox 实现。
- [Docker CLI](https://github.com/docker/cli) 提供显式 endpoint、TLS verification、CA/client certificate/key 与 config directory；本合同额外固定 CLI bytes、TLS public material和独立 server peer identity probe。
- [Sigstore policy-controller](https://github.com/sigstore/policy-controller) 体现 admission 时把可变引用约束到不可变身份的原则；本合同不是 Sigstore、in-toto、SLSA 或 TUF wire-compatible attestation。
- [Temporal .NET SDK](https://github.com/temporalio/sdk-dotnet) 将外部副作用置于可恢复 activity 边界；本项目继续把 Docker command 视为 at-least-once side effect，不宣称 Docker process exactly-once。

## 3. 威胁模型

### 3.1 必须阻断

1. Docker CLI 在 fingerprint、target admission、peer probe、dispatch、reconcile 或 cleanup 之间发生 same-length 或 length drift。
2. Docker executable 路径指向 symlink、junction、reparse point、device、directory，或经过父路径 link traversal。
3. CA/client certificate source 在准入后漂移，导致 fingerprint 使用的 public material 与 Docker CLI 实际消费的材料不同。
4. client bundle 缺 intermediate、issuer 不可信、同 subject 但 key/signature 错误、存在未参与 verified chain 的多余证书，或首张 leaf 与 private key 不匹配。
5. daemon certificate 虽通过 CA/hostname 检查但 leaf DER 或 SPKI 不等于发布时批准的双 pin。
6. PATH、working directory、Docker context 或继承环境重新选择 executable、endpoint 或凭据。
7. 诊断泄露 raw executable/certificate/key path、digest、certificate bytes、signature 或 private-key content。

### 3.2 明确边界

1. executable point-of-use 复核到 `Process.Start` 之间仍有窄 TOCTOU；由 digest-pinned application image、read-only root filesystem、non-root Worker 与不可写 executable/snapshot directory继续收口。
2. TLS peer probe 与 Docker CLI 各自建立独立 TLS 连接，因此双 pin 验证尚未与实际 Docker API 请求在同一连接上原子绑定；这是有限 TOCTOU，不是“尚未 pin daemon certificate”。
3. 不验证 Docker CLI publisher signature、package provenance、SBOM provenance或 CA 的组织来源。
4. `DockerExpectedDaemonId` 是 Engine ID pin，不是 mTLS peer certificate identity；它与 server leaf/SPKI 双 pin 分别验证。
5. client private-key bytes 永不进入 fingerprint、attestation、journal、日志或报告。
6. Windows 上 private snapshot ACL 尚未达到 Unix mode 的等价硬化；异常退出仍可能留下由 best-effort cleanup 处理的 residue。

## 4. Docker executable identity 与 point-of-use 规则

`DockerExecutableIdentity` 包含 logical name `docker`、dispatch-only canonical absolute path、canonical path SHA-256、content SHA-256与 byte length。raw path 仅传给 `ProcessStartInfo.FileName`，不得持久化或输出。

provider 首次解析配置路径后缓存 expected identity；fingerprint、target admission、readiness/peer probe、dispatch、reconcile 与 cleanup 构造 invocation 前，都对同一 absolute path执行 canonical name/path、execute bit、no-follow regular-file read、大小上限、双读稳定性和 cached identity ordinal exact compare。任一步失败都返回不含路径或 digest 的稳定错误，且 Docker CLI invocation count 必须为零。

## 5. Docker v10/v11 client TLS material identity

### 5.1 CA bundle：唯一 custom trust

CA bundle 解析为有界、无重复的证书集合，并以 domain-separated 的**无序 trust set** identity与 certificate count进入 durable descriptor；仅改变 PEM block 顺序不改变 identity，增加、删除、替换、重复或解析歧义均 fail closed。client chain 只信任该 configured CA bundle，不回退到操作系统 trust store。

### 5.2 Client certificate bundle：leaf-first verified chain

client certificate bundle 必须是 leaf-first 有序链。验证使用 configured CA bundle 作为唯一 custom root trust，要求 client leaf 具备 `clientAuth` EKU，禁用 AIA/certificate download并使用固定 verification time。缺 intermediate、不可信 issuer、同 subject 错 key/signature、链顺序错误，以及未参与 verified chain 的多余证书都 fail closed。

其 durable identity包括 ordered-chain identity、certificate count、client leaf DER SHA-256和 client leaf public-key SPKI SHA-256。首张 leaf 必须与 configured private key匹配；private-key bytes 不做摘要，也不进入 durable identity或任何输出。

### 5.3 Immutable private snapshot

CA、client chain 与 private key全部通过验证后，provider 将其复制为进程私有、只读的 regular-file snapshot；Docker CLI 只读取 snapshot path，不再直接消费可变 source files。source material解析失败、leaf-key mismatch、snapshot构造失败或 source/snapshot identity漂移都 fail closed。

“immutable”仅表示 Worker 进程控制的私有只读快照与 point-of-use exact compare，不表示已获得 HSM，也不允许公开摘要 private key。

## 6. Docker v11 daemon TLS peer 双 pin

Production 必须同时配置两个恰好 64 个 lowercase hexadecimal字符的 SHA-256：

- `AgentExecution:DockerExpectedServerLeafCertificateSha256`：daemon leaf certificate DER SHA-256；
- `AgentExecution:DockerExpectedServerPublicKeySpkiSha256`：daemon leaf public-key SPKI SHA-256。

在启动任何受保护 Docker CLI process 前，Worker 使用 immutable client TLS snapshot对 configured `tcp://host:port` 建立有界 TLS 1.2/1.3 probe。probe 保留 hostname/SAN verification，只使用 configured CA bundle执行 custom-root chain build，要求 leaf 为非 CA且具备 `serverAuth` EKU，禁用 certificate download，使用 `TimeProvider` 冻结的 verification time，并对 leaf DER 与 SPKI digest执行 fixed-time compare。**两个 pin 必须同时匹配**；即使续签证书复用同一 public key，只要 leaf DER改变也会 fail closed。timeout、连接不可用、链/hostname/EKU错误、任一 pin mismatch或配置无效时均不得启动 Docker CLI。

probe 与随后 Docker CLI 的 TLS session是两个连接。当前保证是“先验证批准的 daemon peer，失败时 invocation=0”，不是“在同一 TLS connection内把 pin check与 Docker API request原子绑定”。

## 7. Canonical descriptor

Docker v11 action-specific descriptor与 target-v6 Docker descriptor持久化：

- Docker executable logical name、canonical path SHA-256、content SHA-256与 length；
- explicit-mTLS profile、endpoint、CA/client-cert/client-key source path digest、固定 CLI config directory digest与 TLS/clear-environment flags；
- CA unordered trust-set identity与 certificate count；
- client leaf-first ordered-chain identity与 certificate count；
- client leaf DER SHA-256与 client leaf public-key SPKI SHA-256；
- expected server leaf DER SHA-256与 expected server public-key SPKI SHA-256；
- 既有 image、instance、expected Engine ID、resource、network、log、capture、settlement与 working-directory identity。

private-key content不进入 descriptor。raw executable、certificate、key与 snapshot path均不进入 descriptor、attestation、SQL、日志或报告。

historical schema `6`/Docker v9/target v4不含 TLS public-material identity；historical schema `7`/Docker v10/target v5含 client TLS public-material identity但不含 server双 pin。两者 canonical bytes保持原样，只能由历史只读解析器解释；不得以当前 source files或 current descriptor回填 historical row。

## 8. 迁移与 rollout

1. 冻结新 Job/command admission。
2. drain旧 Worker及 active command到零；不能 drain 的历史 Job只能进入批准的隔离 recovery Worker或人工恢复。
3. 使用 Replay Preflight确认 active run/node/action为零，并确认不存在由 current Worker接管的 schema `1`–`7` operation。
4. 从受信发布边界计算 current daemon leaf DER SHA-256与 SPKI SHA-256，生成并离线签名 target-v6 attestation，更新 reviewed manifest、Worker ConfigMap双 pin和 deployment-route evidence。
5. 一次性部署单一 Worker版本；禁止 v9/v10/v11、target v4/v5/v6、durable schema `6`/`7`/`8` Worker竞争同一 journal。
6. readiness必须依次验证 executable identity、client chain/snapshot、server TLS peer双 pin与 Engine ID，再恢复提交。
7. 不得根据当前 path、certificate、key、manifest、image tag或 protocol string回填或重解释 historical row。

## 9. Daemon server certificate 轮换

当前只支持一组 exact leaf+SPKI双 pin，不支持 overlap pin set或无停机证书切换：

1. 冻结新提交并停止新 command admission。
2. drain Worker与 active command到零。
3. 在受信发布边界读取新 daemon certificate，计算 leaf DER SHA-256和 SPKI SHA-256；禁止 TOFU，也禁止在 mismatch后从当前网络端点自动采集并信任证书。
4. 在同一批准变更中同步更新 daemon certificate、Worker ConfigMap双 pin、target-v6 descriptor/attestation与 deployment-route evidence。
5. 一次性部署单一 Worker版本，不允许旧新 pin配置混跑。
6. readiness/TLS probe、Engine ID和 sandbox synthetic全部通过后才恢复提交。

## 10. 验收矩阵

- executable provider：正常 identity、same-length drift、length drift、missing、directory、reparse、parent link、execute-bit和错误脱敏；
- CA/client chain：custom-root only、`clientAuth`、disabled downloads、fixed verification time、缺 intermediate、不可信 issuer、同 subject错 key/signature、额外未验证证书和 leaf-key mismatch；
- private snapshot：Docker CLI只消费 snapshot；snapshot为进程私有只读 regular files，失败或漂移时 invocation count为零；
- server peer probe：hostname/SAN、`serverAuth`、custom-root chain、双 pin同时匹配、同 key续签 leaf变化、timeout/unavailable/mismatch均 fail closed且 invocation count为零；
- fingerprint/target：executable、TLS public material或任一 server pin变化都会改变 Docker v11/target-v6 identity，raw path与 private-key content不出现在 descriptor/report；
- durable envelope：current只接受 schema `8` + target schema `6`/v6 + Docker v11；schema `7` + Docker v10 + target schema `5`/v5和 schema `6` + Docker v9 + target schema `4`/v4只接受 terminal historical/read-only；
- SQL/Replay：trusted CHECK与 manifest拒绝 partial、version masquerade、cross-version tuple和 active historical row；
- Kubernetes：Production同时要求server双 pin，Worker以 non-root、read-only方式消费物化 TLS snapshot；
- 边界说明：明确记录 probe与 Docker CLI分离连接的有限 TOCTOU，不得再写“daemon leaf pinning尚未完成”；
- 文档 Gate：UTF-8、无 BOM、LF-only、无 NUL。

const $ = (selector, root = document) => root.querySelector(selector);
const $$ = (selector, root = document) => [...root.querySelectorAll(selector)];

const {
  classifyEventStreamFailure,
  createEventStreamReconnectTimer,
  createEventStreamWatchdog,
  isEventStreamContentType,
  normalizeEventStreamTextChunk,
  parseRetryAfterMilliseconds,
  planEventStreamReconnect,
  validateMalformedEventId,
  validateProgressEnvelope
} = globalThis.CodingAgentSseEventContract;

const elements = {
  form: $('#runForm'),
  runButton: $('#runButton'),
  task: $('#taskInput'),
  projectPath: $('#projectPathInput'),
  sourceIdentity: $('#sourceIdentityInput'),
  sourceBindingSignature: $('#sourceBindingSignatureInput'),
  approvalMode: $('#approvalModeInput'),
  conversationId: $('#conversationIdInput'),
  parallelism: $('#parallelismInput'),
  candidateCount: $('#candidateCountInput'),
  commit: $('#commitInput'),
  health: $('#healthChip'),
  model: $('#modelChip'),
  results: $('#results'),
  empty: $('#emptyState'),
  elapsed: $('#elapsed'),
  logText: $('#liveLogText'),
  sideStatus: $('#sideStatus'),
  sideStatusText: $('#sideStatusText'),
  toast: $('#toast'),
  cancelButton: $('#cancelButton'),
  retryButton: $('#retryButton'),
  approvalPanel: $('#approvalPanel'),
  approvalMessage: $('#approvalMessage'),
  approvalDiff: $('#approvalDiff'),
  approvalRisk: $('#approvalRisk'),
  approvalFiles: $('#approvalFiles'),
  approveButton: $('#approveButton'),
  rejectButton: $('#rejectButton'),
  refreshApprovalButton: $('#refreshApprovalButton'),
  apiKey: $('#apiKeyInput'),
  connectApiKeyButton: $('#connectApiKeyButton'),
  clearApiKeyButton: $('#clearApiKeyButton'),
  authStatus: $('#authStatus')
};

let currentResult = null;
let runStartedAt = null;
let elapsedTimer = null;
let running = false;
let currentJobId = null;
let jobAssignmentPending = false;
let jobSubmission = null;
let jobCancellation = null;
let approvalSnapshot = null;
let jobDecision = null;
let approvalStatusRead = null;
let approvalResumeJobId = null;
let conversationRead = null;
let currentStage = 'planning';
let completingJob = null;
let apiCredential = '';
let apiCredentialGeneration = 0;
let modelCatalogRequestGeneration = 0;
let tabRestoreRequestGeneration = 0;
let authState = 'unknown';
let eventStreamAbortController = null;
let eventStreamReconnectWait = null;
let eventStreamGeneration = 0;
let lastEventSequence = 0;

const submissionJournalKey = 'coding-agent:submission-journal';
const responseCredentialGenerations = new WeakMap();
const maximumSseEventCharacters = 1024 * 1024;
// Interactive-console budgets, not a claim that every server-configured Job fits.
const maximumHttpResponseBytes = 16 * 1024 * 1024;
const httpResponseBodyTimeoutMilliseconds = 30000;
const eventStreamConnectTimeoutMilliseconds = 15000;
const eventStreamInactivityTimeoutMilliseconds = 30000;

const stageMessages = [
  ['planning', 'PlannerAgent 正在扫描项目结构并拆解开发任务……'],
  ['developing', '多个 Developer 正在并行生成候选 Patch，PatchJudge 将自动选优……'],
  ['reviewing', 'ReviewerAgent 正在检查正确性、安全、性能与测试覆盖……'],
  ['validating', '正在隔离工作区执行 restore、build 和 test……']
];

function escapeHtml(value) {
  return String(value ?? '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&#039;');
}

function safeArray(value) { return Array.isArray(value) ? value : []; }
function statusText(value) { return String(value ?? 'Unknown'); }
function isSucceeded(value) { return /success|succeeded|completed|approved/i.test(statusText(value)); }
function initials(role) { return String(role || 'Agent').split(/(?=[A-Z])|\s+/).filter(Boolean).map(x => x[0]).join('').slice(0, 2).toUpperCase(); }

function notify(message, isError = false) {
  elements.toast.textContent = message;
  elements.toast.className = `toast show${isError ? ' error' : ''}`;
  window.clearTimeout(elements.toast._timer);
  elements.toast._timer = window.setTimeout(() => elements.toast.className = 'toast', 3600);
}

function readTabState(key) {
  try { return window.sessionStorage.getItem(key); } catch { return null; }
}

function writeTabState(key, value) {
  try { window.sessionStorage.setItem(key, value); } catch { /* optional tab recovery only */ }
}

function removeTabState(key) {
  try { window.sessionStorage.removeItem(key); } catch { /* optional tab recovery only */ }
}

// The journal is a recovery checkpoint, not authority to replay a mutation under another credential.
// Never persist the Bearer credential, task text, project path or full request here.
function submissionUncertainError() {
  const error = new Error('提交回执的状态、Job、重试来源或会话信息无效；请先核对后台任务，不要重复提交。');
  error.name = 'SubmissionReceiptContractError';
  return error;
}

function readSubmissionJournal() {
  const raw = window.sessionStorage.getItem(submissionJournalKey);
  if (raw === null) return null;
  if (typeof raw !== 'string' || raw.length > 512) throw submissionUncertainError();
  const journal = JSON.parse(raw);
  if (JSON.stringify(journal) !== raw) throw submissionUncertainError();
  const guid = value => typeof value === 'string' && value.length === 36
    && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value);
  const fields = ['version', 'operation', 'idempotencyKey', 'parentJobId', 'phase', 'jobId'];
  if (!journal || typeof journal !== 'object' || Array.isArray(journal)
    || Object.keys(journal).length !== fields.length || !fields.every(field => Object.hasOwn(journal, field))
    || journal.version !== 1 || !['create', 'retry'].includes(journal.operation)
    || !guid(journal.idempotencyKey) || !/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i.test(journal.idempotencyKey)
    || !['pending', 'accepted'].includes(journal.phase)
    || (journal.operation === 'create' ? journal.parentJobId !== null : !guid(journal.parentJobId))
    || (journal.phase === 'pending' ? journal.jobId !== null : !guid(journal.jobId))
    || (journal.phase === 'accepted' && journal.parentJobId !== null
      && journal.parentJobId.toLowerCase() === journal.jobId.toLowerCase())) throw submissionUncertainError();
  return journal;
}

function prepareSubmissionJournal(submission) {
  if (readSubmissionJournal()?.phase === 'pending') throw submissionUncertainError();
  const idempotencyKey = globalThis.crypto?.randomUUID?.();
  if (typeof idempotencyKey !== 'string'
    || !/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i.test(idempotencyKey)) throw submissionUncertainError();
  const record = { version: 1, operation: submission.parentJobId === null ? 'create' : 'retry',
    idempotencyKey, parentJobId: submission.parentJobId, phase: 'pending', jobId: null };
  const raw = JSON.stringify(record);
  window.sessionStorage.setItem(submissionJournalKey, raw);
  if (window.sessionStorage.getItem(submissionJournalKey) !== raw) throw submissionUncertainError();
  return { record, raw };
}

function assertPendingSubmissionJournal(submission) {
  if (!submission.journal || window.sessionStorage.getItem(submissionJournalKey) !== submission.journal.raw) {
    throw submissionUncertainError();
  }
}

function checkpointSubmissionAcceptance(submission, job) {
  assertPendingSubmissionJournal(submission);
  const raw = JSON.stringify({ ...submission.journal.record, phase: 'accepted', jobId: job.jobId });
  window.sessionStorage.setItem(submissionJournalKey, raw);
  if (window.sessionStorage.getItem(submissionJournalKey) !== raw) throw submissionUncertainError();
}

function handleSubmissionFailure(submission, error) {
  // These complete HTTP rejections occur before admission in the checked-in API.
  // Conflict, request timeout,5xx, transport/body-read failure and malformed success remain unknown.
  if (submission.journal && [400, 401, 403, 404, 429].includes(error?.status)) {
    try {
      assertPendingSubmissionJournal(submission);
      window.sessionStorage.removeItem(submissionJournalKey);
      if (window.sessionStorage.getItem(submissionJournalKey) !== null) throw submissionUncertainError();
    } catch {
      return showSubmissionError(submissionUncertainError());
    }
    return showRunError(error);
  }
  showSubmissionError(submissionUncertainError());
}

function submissionRecoveryState() {
  try {
    const journal = readSubmissionJournal();
    if (journal?.phase === 'pending') throw submissionUncertainError();
    return { journal, blocked: false };
  } catch {
    // Protect synchronously, before health/auth discovery or background Job restoration can race a new POST.
    startRunUi();
    showSubmissionError(submissionUncertainError());
    return { journal: null, blocked: true };
  }
}

function setAuthState(state, message) {
  authState = state;
  elements.authStatus.className = `credential-status ${state}`;
  elements.authStatus.textContent = message;
  elements.clearApiKeyButton.disabled = !apiCredential;
}

function resetAuthenticatedPresentation() {
  resetApprovalState(true);
  // Purge fetched presentation, not operator input or fail-closed recovery journals.
  currentResult = null;
  for (const selector of ['#resultTitle', '#resultSubtitle', '#resultEyebrow', '#metricGrid', '#planSummary', '#planSteps',
    '#assumptions', '#risks', '#selectionSummary', '#selectionCards', '#changeSets', '#reviewSummary',
    '#reviewCards', '#validationCards']) $(selector).replaceChildren();
  elements.results.classList.add('hidden');
  elements.empty.classList.remove('hidden');
  elements.empty.innerHTML = '<span class="empty-glyph">⌁</span><h2>结果已清除</h2><p>重新验证当前凭据后，从服务端读取有权访问的结果。</p>';
  for (const selector of ['#downloadButton', '#copyRunButton', '#copyConversationButton']) $(selector).disabled = true;
  elements.sideStatus.textContent = running ? '读取已暂停' : '待命';
  elements.sideStatusText.textContent = '凭据已变更，等待重新验证。';
  elements.logText.textContent = running
    ? '旧凭据的读取已停止，后台 Job 未取消；验证新凭据后可继续恢复。'
    : '旧结果已清除，等待当前凭据的服务端结果。';
  resetTrack();
  window.clearTimeout(elements.toast._timer);
  elements.toast.textContent = '';
  elements.toast.className = 'toast';
  if (elements.model) {
    elements.model.className = 'health-chip checking';
    elements.model.querySelector('b').textContent = '模型尚未验证';
    elements.model.title = '等待当前凭据的模型列表。';
  }
}

function replaceApiCredential(value) {
  apiCredential = value;
  apiCredentialGeneration += 1;
  modelCatalogRequestGeneration += 1;
  // Revoke old status/SSE ownership before clearing data, including while new-key validation is pending.
  stopJobEvents();
  resetConversationView();
  resetAuthenticatedPresentation();
  jobCancellation = null;
  if (running && !jobAssignmentPending && currentJobId) elements.cancelButton.disabled = false;
}

function apiHeaders(source, credential) {
  const headers = new Headers(source || {});
  if (credential) headers.set('Authorization', `Bearer ${credential}`);
  return headers;
}

function sameOriginApiPath(value) {
  const url = new URL(value, window.location.origin);
  if (url.origin !== window.location.origin || !url.pathname.startsWith('/api/')) {
    throw new Error('拒绝向非同源 API 地址发送控制台凭据。');
  }
  return `${url.pathname}${url.search}`;
}

async function apiFetch(url, options = {}) {
  const { headers, ...requestOptions } = options;
  const credential = apiCredential;
  const credentialGeneration = apiCredentialGeneration;
  const response = await fetch(sameOriginApiPath(url), {
    ...requestOptions,
    cache: 'no-store',
    credentials: 'same-origin',
    headers: apiHeaders(headers, credential)
  });
  responseCredentialGenerations.set(response, credentialGeneration);
  return response;
}

function apiError(response, body, fallback) {
  const hasRetryableHint = body !== null
    && typeof body === 'object'
    && !Array.isArray(body)
    && Object.prototype.hasOwnProperty.call(body, 'retryable');
  const invalidRetryableHint = hasRetryableHint && typeof body.retryable !== 'boolean';
  const error = new Error(invalidRetryableHint
    ? '服务端错误响应包含无效的 retryable 提示。'
    : body?.detail || body?.title || fallback || `请求失败：HTTP ${response.status}`);
  error.status = response.status;
  error.credentialGeneration = responseCredentialGenerations.get(response);
  error.retryAfterMilliseconds = parseRetryAfterMilliseconds(response.headers.get('retry-after'));
  error.retryable = hasRetryableHint && !invalidRetryableHint ? body.retryable : null;
  error.invalidRetryableHint = invalidRetryableHint;
  return error;
}

function eventStreamProtocolError(message, cause = null) {
  const error = new Error(message, cause ? { cause } : undefined);
  error.name = 'EventStreamProtocolError';
  return error;
}

function invalidateCredentialGeneration(credentialGeneration, message) {
  if (credentialGeneration !== undefined && credentialGeneration !== apiCredentialGeneration) return false;
  requireCredential(message);
  return true;
}

function invalidateCredentialForResponse(response, message) {
  return invalidateCredentialGeneration(responseCredentialGenerations.get(response), message);
}

function invalidateCredentialForError(error, message) {
  return invalidateCredentialGeneration(error?.credentialGeneration, message);
}

function requireCredential(message = '生产 API 需要有效的 Bearer 凭据。') {
  replaceApiCredential('');
  stopJobEvents();
  setAuthState('required', `${message} 凭据不会写入浏览器存储。`);
  if (elements.model) {
    elements.model.className = 'health-chip offline';
    elements.model.querySelector('b').textContent = 'API KEY REQUIRED';
    elements.model.title = '输入生产 API Key 后重新连接。';
  }
}

async function checkHealth() {
  elements.health.className = 'health-chip checking';
  elements.health.querySelector('b').textContent = '正在检查 API';
  try {
    const response = await fetch('/health', { cache: 'no-store' });
    if (!response.ok) throw new Error(`HTTP ${response.status}`);
    elements.health.className = 'health-chip online';
    elements.health.querySelector('b').textContent = 'API ONLINE';
  } catch {
    elements.health.className = 'health-chip offline';
    elements.health.querySelector('b').textContent = 'API OFFLINE';
  }
}

async function loadModelCatalog() {
  if (!elements.model) return false;
  const requestGeneration = ++modelCatalogRequestGeneration;
  elements.model.className = 'health-chip checking';
  elements.model.querySelector('b').textContent = '正在获取模型';
  try {
    const hadCredential = Boolean(apiCredential);
    const response = await apiFetch('/api/models');
    const body = await readResponseBody(response);
    if (requestGeneration !== modelCatalogRequestGeneration) return false;
    if (!response.ok) {
      if (response.status === 401) {
        invalidateCredentialForResponse(
          response,
          hadCredential ? 'Bearer 凭据无效或已轮换。' : '生产 API 需要有效的 Bearer 凭据。');
        return false;
      }
      throw apiError(response, body, `HTTP ${response.status}`);
    }
    const available = body.selectedModelAvailable === true;
    elements.model.className = `health-chip ${available ? 'online' : 'offline'}`;
    elements.model.querySelector('b').textContent = available
      ? `MODEL ${body.selectedModelId}`
      : `MODEL 不可用：${body.selectedModelId || '未选中'}`;
    const routes = Object.entries(body.roleSelections || {}).map(([role, model]) => `${role}: ${model}`).join('；');
    elements.model.title = `自主路由：${routes || body.selectionReason || '未知'}；服务提供 ${safeArray(body.models).length} 个模型；配置回退：${body.configuredModelId || '无'}`;
    setAuthState(
      apiCredential ? 'connected' : 'open',
      apiCredential
        ? 'Bearer 凭据已连接，仅保存在当前页面内存中。'
        : '服务当前未要求 API Key；生产环境应启用认证。');
    return true;
  } catch (error) {
    if (requestGeneration !== modelCatalogRequestGeneration) return false;
    elements.model.className = 'health-chip offline';
    elements.model.querySelector('b').textContent = 'MODEL OFFLINE';
    elements.model.title = error.message || '模型列表获取失败';
    if (authState === 'unknown') setAuthState('offline', '暂时无法验证 API 凭据。');
    return false;
  }
}

async function connectApiCredential() {
  const candidate = elements.apiKey.value;
  elements.apiKey.value = '';
  if (!candidate) {
    requireCredential('请输入 API Key。');
    return;
  }

  const byteLength = new TextEncoder().encode(candidate).length;
  if (candidate !== candidate.trim() || candidate.includes(',') || /[\u0000-\u001f\u007f]/.test(candidate) || byteLength < 32 || byteLength > 4096) {
    requireCredential('API Key 格式无效；必须为 32–4096 UTF-8 字节且不含首尾空白、逗号或控制字符。');
    return;
  }

  replaceApiCredential(candidate);
  setAuthState('checking', '正在验证 Bearer 凭据……');
  if (!await loadModelCatalog()) return;

  if (running && currentJobId) {
    connectJobEvents(currentJobId, lastEventSequence);
    if (approvalResumeJobId === currentJobId) await refreshApprovalJob();
  } else {
    await restoreTabState();
  }
}

function clearApiCredential() {
  replaceApiCredential('');
  elements.apiKey.value = '';
  stopJobEvents();
  setAuthState('required', '凭据已从页面内存清除；刷新页面也不会恢复。');
  if (running) elements.logText.textContent = 'API 凭据已清除，后台 Job 未取消；重新连接后可恢复实时进度。';
  void loadModelCatalog().then(available => {
    if (available && running && currentJobId) {
      connectJobEvents(currentJobId, lastEventSequence);
      if (approvalResumeJobId === currentJobId) void refreshApprovalJob();
    }
  });
}
function formatElapsed(ms) {
  const total = Math.max(0, Math.floor(ms / 1000));
  return `${String(Math.floor(total / 60)).padStart(2, '0')}:${String(total % 60).padStart(2, '0')}`;
}

function resetTrack() {
  $$('.agent-node').forEach(node => {
    node.classList.remove('active', 'done');
    $('.node-state', node).textContent = '等待';
  });
}

function setStage(stage, finalState) {
  const stages = stageMessages.map(x => x[0]);
  const index = Math.max(0, stages.indexOf(stage));
  currentStage = stages[index];
  $$('.agent-node').forEach((node, nodeIndex) => {
    const isTarget = nodeIndex === index;
    node.classList.toggle('done', finalState === 'success' || nodeIndex < index);
    node.classList.toggle('active', isTarget && finalState !== 'success');
    const state = $('.node-state', node);
    state.textContent = finalState === 'success' || nodeIndex < index
      ? '完成'
      : isTarget && finalState === 'failed'
        ? '失败'
        : isTarget ? '执行中' : '等待';
  });
}

function startRunUi() {
  resetApprovalState();
  resetConversationView();
  jobSubmission = null;
  // Retain the historical Job for explicit retries, but revoke its active ownership.
  jobAssignmentPending = true;
  jobCancellation = null;
  stopJobEvents();
  running = true;
  currentResult = null;
  window.clearInterval(elapsedTimer);
  runStartedAt = Date.now();
  elements.runButton.disabled = true;
  elements.runButton.innerHTML = '<span class="button-icon">◌</span><span>Agent 团队执行中</span><small>请勿关闭页面</small>';
  elements.results.classList.add('hidden');
  elements.empty.classList.remove('hidden');
  elements.empty.innerHTML = '<span class="empty-glyph">···</span><h2>正在执行自动开发流程</h2><p>任务完成后将自动展示计划、Patch、审核结果和验证日志。复杂任务通常需要 1–5 分钟。</p>';
  elements.sideStatus.textContent = '执行中';
  elements.sideStatusText.textContent = 'Agent 团队正在协作';
  resetTrack();
  currentStage = 'planning';
  setStage('planning');
  elements.logText.textContent = stageMessages[0][1];
  elements.elapsed.textContent = '00:00';
  elapsedTimer = window.setInterval(() => elements.elapsed.textContent = formatElapsed(Date.now() - runStartedAt), 1000);
  elements.cancelButton.classList.remove('hidden');
  elements.cancelButton.disabled = true;
}

function stopRunUi(succeeded) {
  resetApprovalState();
  resetConversationView();
  jobSubmission = null;
  jobCancellation = null;
  jobAssignmentPending = false;
  running = false;
  window.clearInterval(elapsedTimer);
  stopJobEvents();
  elements.cancelButton.classList.add('hidden');
  elements.elapsed.textContent = formatElapsed(Date.now() - runStartedAt);
  elements.runButton.disabled = false;
  elements.runButton.innerHTML = '<span class="button-icon">▶</span><span>启动自动开发</span><small>CTRL + ENTER</small>';
  elements.sideStatus.textContent = succeeded ? '执行成功' : '执行失败';
  elements.sideStatusText.textContent = succeeded ? '所有质量门禁已通过' : '请检查失败原因和日志';
  if (succeeded) {
    setStage('validating', 'success');
    elements.logText.textContent = '工作流完成：计划、代码修改、审核和质量验证均已结束。';
  } else {
    setStage(currentStage, 'failed');
  }
}

function readSubmissionBinding() {
  // Consume an operator-issued proof, never a signing key. The server remains
  // responsible for authenticating the exact projectPath/sourceIdentity pair.
  const identity = elements.sourceIdentity.value.trim();
  if (!identity || identity.length > 512 || /[\p{Cc}\p{Cs}]/u.test(identity)) {
    throw new Error('请填写有效的源码身份（最多512字符，不含控制字符或损坏Unicode）；不要用本机挂载路径代替。');
  }
  const sourceIdentity = identity.normalize('NFC');
  if (sourceIdentity.length > 512) throw new Error('规范化后的源码身份不能超过512字符。');
  const signature = elements.sourceBindingSignature.value.trim();
  if (!/^v1=[0-9a-f]{64}$/i.test(signature) || !signature.startsWith('v1=')) {
    throw new Error('请填写运维端签发的源码绑定签名：v1= 加64位十六进制；不要填写签名密钥。');
  }
  const approvalMode = elements.approvalMode.value;
  if (!['CommitOnly', 'CherryPick'].includes(approvalMode)) {
    throw new Error('请选择有效的人工批准后处理方式。');
  }
  return { sourceIdentity, signature, approvalMode };
}

async function runAgent(event) {
  event.preventDefault();
  if (running) return;
  // A consumed proof must not hide an earlier ambiguous durable submission.
  if (submissionRecoveryState().blocked) return;
  let binding;
  try { binding = readSubmissionBinding(); }
  catch (error) { return notify(error.message, true); }
  const payload = {
    task: elements.task.value.trim(),
    projectPath: elements.projectPath.value.trim(),
    sourceIdentity: binding.sourceIdentity,
    conversationId: elements.conversationId.value.trim() || null,
    commitChanges: elements.commit.checked,
    maxParallelism: Number(elements.parallelism.value),
    developerCandidateCount: Number(elements.candidateCount.value),
    requireHumanApproval: true,
    approvalMode: binding.approvalMode
  };
  if (!payload.task || !payload.projectPath) return notify('请填写需求和项目路径。', true);

  // The proof is request-only: no journal, saved form, Job payload or result copy.
  elements.sourceBindingSignature.value = '';
  startRunUi();
  const submission = { payload, parentJobId: null };
  jobSubmission = submission;
  const ownsSubmission = () => jobSubmission === submission && running && jobAssignmentPending;
  try {
    submission.journal = prepareSubmissionJournal(submission);
    const receipt = await fetchJson('/api/jobs', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': submission.journal.record.idempotencyKey,
        'X-Agent-Source-Binding-Signature': binding.signature },
      body: JSON.stringify(payload),
      deferUnauthorized: true, includeResponse: true
    });
    if (!ownsSubmission()) return;
    const body = validateSubmissionReceipt(receipt, submission);
    checkpointSubmissionAcceptance(submission, body);
    if (body.request.conversationId) {
      elements.conversationId.value = body.request.conversationId;
      writeTabState('coding-agent:conversation-id', body.request.conversationId);
    }
    beginJob(body);
    notify(`后台任务已创建：${body.jobId}`);
  } catch (error) {
    if (!ownsSubmission()) return;
    handleSubmissionFailure(submission, error);
  }
}

function beginJob(job) {
  resetApprovalState();
  resetConversationView();
  jobSubmission = null;
  jobCancellation = null;
  currentJobId = job.jobId;
  jobAssignmentPending = false;
  elements.cancelButton.disabled = false;
  completingJob = null;
  lastEventSequence = 0;
  writeTabState('coding-agent:active-job', currentJobId);
  writeTabState('coding-agent:last-job', currentJobId);
  elements.sideStatusText.textContent = `JOB ${currentJobId}`;
  connectJobEvents(currentJobId, 0);
}

function cancelEventStreamReconnectWait() {
  const wait = eventStreamReconnectWait;
  eventStreamReconnectWait = null;
  if (wait) wait.cancel();
}

function stopJobEvents() {
  eventStreamGeneration += 1;
  completingJob = null;
  if (eventStreamAbortController) eventStreamAbortController.abort();
  eventStreamAbortController = null;
  cancelEventStreamReconnectWait();
}

function waitForEventStreamReconnect(delayMilliseconds, generation) {
  // An obsolete continuation must not cancel the replacement generation's timer.
  if (generation !== eventStreamGeneration) return Promise.resolve(false);
  cancelEventStreamReconnectWait();
  return new Promise(resolve => {
    let settled = false;
    const wait = { timer: null, cancel: null };
    const settle = shouldReconnect => {
      if (settled) return;
      settled = true;
      wait.timer.disarm();
      if (eventStreamReconnectWait === wait) eventStreamReconnectWait = null;
      resolve(shouldReconnect && generation === eventStreamGeneration);
    };
    wait.timer = createEventStreamReconnectTimer(
      delayMilliseconds,
      () => settle(true),
      window.setTimeout.bind(window),
      window.clearTimeout.bind(window));
    wait.cancel = () => settle(false);
    eventStreamReconnectWait = wait;
    if (generation !== eventStreamGeneration) {
      wait.cancel();
      return;
    }
    wait.timer.arm();
  });
}

function connectJobEvents(jobId, after = 0) {
  if (jobAssignmentPending) return;
  stopJobEvents();
  lastEventSequence = Number.isSafeInteger(after) && after >= 0 ? after : 0;
  const generation = eventStreamGeneration;
  void consumeJobEvents(jobId, generation);
}

function isCurrentJobEventStream(jobId, generation) {
  if (jobAssignmentPending) return false;
  return running && currentJobId === jobId && generation === eventStreamGeneration;
}

async function consumeJobEvents(jobId, generation) {
  let reconnectDelay = 500;
  while (isCurrentJobEventStream(jobId, generation)) {
    let controller = null;
    let connectWatchdog = null;
    let inactivityWatchdog = null;
    let watchdogReason = null;
    let streamObservedFrame = false;
    let reconnectRetryAfterMilliseconds = null;
    let reconnectErrorMessage = '实时事件流已关闭';
    try {
      controller = new AbortController();
      eventStreamAbortController = controller;
      const abortForWatchdog = reason => {
        watchdogReason = reason;
        if (!controller.signal.aborted) controller.abort();
      };
      connectWatchdog = createEventStreamWatchdog(
        eventStreamConnectTimeoutMilliseconds,
        () => abortForWatchdog('connect_timeout'),
        window.setTimeout.bind(window),
        window.clearTimeout.bind(window));
      connectWatchdog.arm();
      const response = await apiFetch(`/api/jobs/${jobId}/events?after=${lastEventSequence}`, {
        headers: { Accept: 'text/event-stream' },
        signal: controller.signal
      });
      connectWatchdog.disarm();
      if (!isCurrentJobEventStream(jobId, generation)) return;
      controller.signal.throwIfAborted();
      inactivityWatchdog = createEventStreamWatchdog(
        eventStreamInactivityTimeoutMilliseconds,
        () => abortForWatchdog('inactivity_timeout'),
        window.setTimeout.bind(window),
        window.clearTimeout.bind(window));
      inactivityWatchdog.arm();
      if (!response.ok) {
        const body = await readResponseBody(response, controller.signal);
        throw apiError(response, body, `实时事件连接失败：HTTP ${response.status}`);
      }
      const contentType = response.headers.get('content-type');
      if (!isEventStreamContentType(contentType)) {
        throw eventStreamProtocolError('实时事件端点返回了非 SSE 响应。');
      }
      if (!response.body) throw eventStreamProtocolError('浏览器未提供可读取的 SSE 响应流。');

      await readEventStream(
        response.body,
        envelope => {
          if (!isCurrentJobEventStream(jobId, generation)) return;
          const decision = validateProgressEnvelope(envelope, jobId, lastEventSequence);
          if (decision.disposition === 'stale') return;
          lastEventSequence = decision.sequence;
          const progress = envelope.payload.progress;
          applyProgress(progress);
          if (/^job\.(completed|failed|cancelled)$/.test(progress?.eventType || '')) void completeJob(jobId, null, generation);
          if (progress?.eventType === 'job.awaiting-approval'
            || /^approval\.(approved|rejected|integration\.started|rejection\.started)$/.test(progress?.eventType || '')) {
            approvalResumeJobId = jobId;
            void refreshApprovalJob(jobId, generation);
          }
        },
        malformedEvent => {
          if (!isCurrentJobEventStream(jobId, generation)) return;
          const decision = validateMalformedEventId(malformedEvent.id, lastEventSequence);
          if (decision.disposition === 'stale') return;
          lastEventSequence = decision.sequence;
          elements.logText.textContent = `已跳过损坏的实时事件 #${decision.sequence}，后续事件仍会继续处理。`;
        },
        () => inactivityWatchdog.arm(),
        () => { streamObservedFrame = true; },
        controller.signal);
      inactivityWatchdog.disarm();

      if (!isCurrentJobEventStream(jobId, generation)) return;
      if (await inspectJob(jobId, generation)) return;
    } catch (caughtError) {
      let error = caughtError;
      if (!isCurrentJobEventStream(jobId, generation)) return;
      if (error?.name === 'AbortError' && watchdogReason === null) return;
      if (watchdogReason === 'connect_timeout') error = new Error('实时事件连接在 15 秒内未建立。');
      if (watchdogReason === 'inactivity_timeout') error = new Error('实时事件连接连续 30 秒没有收到任何数据。');
      const failureDisposition = classifyEventStreamFailure(
        error?.status ?? null,
        error?.retryable ?? null,
        error?.name === 'SseEventContractError'
          || error?.name === 'EventStreamProtocolError'
          || error?.name === 'JobSnapshotContractError'
          || error?.invalidRetryableHint === true);
      if (failureDisposition === 'reauthenticate') {
        invalidateCredentialForError(error, 'SSE 连接的 Bearer 凭据无效或已轮换。');
        elements.logText.textContent = '实时连接已暂停；后台 Job 未取消。输入新凭据后将从最后事件序号恢复。';
        return;
      }
      if (failureDisposition === 'job_missing') {
        removeTabState('coding-agent:active-job');
        stopRunUi(false);
        elements.logText.textContent = '后台 Job 已不在权威存储中，实时恢复已停止，避免无限重连。';
        notify('后台 Job 已过期、被删除或不再可读取。', true);
        return;
      }
      if (failureDisposition === 'stop') {
        stopJobEvents();
        const status = Number.isSafeInteger(error?.status) ? ` HTTP ${error.status}` : '';
        elements.logText.textContent = `实时连接因不可重试的${status || '协议'}错误已暂停；后台 Job 未取消。请检查部署、权限或协议版本后重新连接。`;
        notify(error?.message || '实时事件协议失败，已停止自动重连。', true);
        return;
      }
      reconnectRetryAfterMilliseconds = error?.retryAfterMilliseconds ?? null;
      reconnectErrorMessage = error?.message || '实时连接中断';
    } finally {
      connectWatchdog?.disarm();
      inactivityWatchdog?.disarm();
      controller?.abort();
      if (eventStreamAbortController === controller) eventStreamAbortController = null;
    }

    if (!isCurrentJobEventStream(jobId, generation)) return;
    const reconnectPlan = planEventStreamReconnect(
      reconnectDelay,
      streamObservedFrame,
      reconnectRetryAfterMilliseconds,
      Math.random());
    elements.logText.textContent = `${reconnectErrorMessage}，${Math.round(reconnectPlan.waitMilliseconds / 100) / 10} 秒后从事件 #${lastEventSequence} 恢复。`;
    if (!await waitForEventStreamReconnect(reconnectPlan.waitMilliseconds, generation)
      || generation !== eventStreamGeneration) return;
    reconnectDelay = reconnectPlan.nextBaseDelayMilliseconds;
  }
}

async function readEventStream(stream, onEvent, onMalformedEvent, onActivity, onFrame, signal) {
  signal?.throwIfAborted();
  const reader = stream.getReader();
  const decoder = new TextDecoder('utf-8', { fatal: true });
  let buffer = '';
  let pendingCarriageReturn = false;
  try {
    while (true) {
      signal?.throwIfAborted();
      const { value, done } = await reader.read();
      // A read may already be queued when cancellation revokes this connection.
      signal?.throwIfAborted();
      if (value?.byteLength > 0) onActivity();
      let decodedChunk;
      try {
        decodedChunk = decoder.decode(value || new Uint8Array(), { stream: !done });
      } catch (error) {
        throw eventStreamProtocolError('实时事件流包含无效的 UTF-8。', error);
      }
      const normalizedChunk = normalizeEventStreamTextChunk(
        decodedChunk,
        pendingCarriageReturn,
        done);
      pendingCarriageReturn = normalizedChunk.pendingCarriageReturn;
      buffer += normalizedChunk.text;
      let boundary;
      while ((boundary = buffer.indexOf('\n\n')) >= 0) {
        signal?.throwIfAborted();
        if (boundary > maximumSseEventCharacters) {
          throw eventStreamProtocolError('实时事件超过浏览器安全上限。');
        }
        const block = buffer.slice(0, boundary);
        dispatchEventBlock(block, onEvent, onMalformedEvent);
        signal?.throwIfAborted();
        if (block.length > 0) onFrame();
        buffer = buffer.slice(boundary + 2);
      }
      if (buffer.length > maximumSseEventCharacters) {
        throw eventStreamProtocolError('实时事件缓冲区超过浏览器安全上限。');
      }
      if (done) return;
    }
  } catch (error) {
    try { await reader.cancel(); } catch { /* the original stream failure remains authoritative */ }
    throw error;
  } finally {
    reader.releaseLock();
  }
}

function dispatchEventBlock(block, onEvent, onMalformedEvent) {
  let eventName = 'message';
  let id = '';
  const data = [];
  for (const line of block.split('\n')) {
    if (!line || line.startsWith(':')) continue;
    const separator = line.indexOf(':');
    const field = separator < 0 ? line : line.slice(0, separator);
    let value = separator < 0 ? '' : line.slice(separator + 1);
    if (value.startsWith(' ')) value = value.slice(1);
    if (field === 'event') eventName = value;
    else if (field === 'id' && !value.includes('\0')) id = value;
    else if (field === 'data') data.push(value);
  }
  if (eventName !== 'progress' || data.length === 0) return;
  let payload;
  try {
    payload = JSON.parse(data.join('\n'));
  } catch {
    const error = eventStreamProtocolError('实时事件包含无效的 JSON。');
    if (!onMalformedEvent) throw error;
    onMalformedEvent({ id, error });
    return;
  }
  onEvent({ id, payload });
}

function applyProgress(progress) {
  if (!progress) return;
  const status = String(progress.status || '').toLowerCase();
  const stage = status.includes('planning') || status.includes('pending') ? 'planning'
    : status.includes('develop') ? 'developing'
    : status.includes('review') ? 'reviewing'
    : status.includes('validat') || status.includes('integrat') || status.includes('succeed') ? 'validating'
    : null;
  if (stage) setStage(stage);
  const role = progress.role ? `[${progress.role}] ` : '';
  elements.logText.textContent = `${role}${progress.message || progress.eventType}`;
  elements.sideStatus.textContent = status.includes('cancel') ? '正在取消' : '执行中';
}

// Validate the fields consumed by this presentation, not unused approval/export metadata.
// Older projections may omit display fields; absence is never successful validation evidence.
function validateResultPresentation(result) {
  const record = value => value !== null && typeof value === 'object' && !Array.isArray(value);
  const text = value => typeof value === 'string';
  const boolean = value => typeof value === 'boolean';
  const int32 = value => Number.isInteger(value) && value >= -2147483648 && value <= 2147483647;
  const count = value => int32(value) && value >= 0;
  const nullable = check => value => value === null || check(value);
  const fields = (value, keys, check) => keys.every(key => !Object.hasOwn(value, key) || check(value[key]));
  const list = check => value => Array.isArray(value) && value.every(check);
  const strings = list(text);
  const timestamp = value => text(value)
    && /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$/.test(value)
    && Number.isFinite(Date.parse(value));
  const file = value => record(value) && ['Create', 'Update', 'Delete'].includes(value.operation)
    && fields(value, ['filePath', 'unifiedDiff', 'reason'], text);
  const patch = value => record(value) && fields(value, ['workItemId', 'authorRole', 'summary'], text)
    && fields(value, ['changes'], list(file));
  const step = value => record(value) && fields(value, ['title', 'description', 'requiredRole'], text)
    && fields(value, ['acceptanceCriteria'], strings);
  const plan = value => record(value) && fields(value, ['goal', 'summary'], text)
    && fields(value, ['steps'], list(step)) && fields(value, ['assumptions', 'risks'], strings);
  const issue = value => record(value) && fields(value, ['filePath', 'problem', 'suggestion'], text);
  const review = value => record(value) && boolean(value.approved)
    && fields(value, ['reviewerRole', 'summary'], text) && fields(value, ['issues'], list(issue));
  const score = value => record(value) && fields(value, ['candidateId'], text)
    && fields(value, ['totalScore'], int32);
  const candidate = value => record(value) && fields(value, ['candidateId', 'strategy'], text)
    && fields(value, ['isValid'], boolean) && fields(value, ['deterministicScore'], Number.isFinite)
    && fields(value, ['validationErrors'], strings);
  const selection = value => record(value) && fields(value, ['workItemId', 'selectedCandidateId', 'summary'], text)
    && fields(value, ['attempt'], count) && fields(value, ['usedFallback'], boolean)
    && fields(value, ['scores'], list(score)) && fields(value, ['candidates'], list(candidate));
  const command = value => record(value)
    && ['Succeeded', 'Failed', 'TimedOut', 'Cancelled', 'Rejected', 'Skipped'].includes(value.status)
    && boolean(value.isSuccess) && value.isSuccess === (value.status === 'Succeeded')
    && fields(value, ['exitCode'], nullable(int32))
    && fields(value, ['fileName', 'arguments', 'standardOutput', 'standardError', 'duration'], text);
  const validation = value => record(value) && fields(value, ['restore', 'build', 'test'], nullable(command))
    && fields(value, ['qualityGates'], nullable(gates => record(gates) && Object.values(gates).every(nullable(command))))
    && fields(value, ['isSuccessful'], successful => boolean(successful) && successful === validationEvidenceSucceeded(value));
  const statuses = ['Pending', 'Planning', 'Developing', 'Reviewing', 'Validating', 'Integrating',
    'AwaitingApproval', 'Succeeded', 'Failed', 'TimedOut', 'Cancelled', 'MaxIterationsExceeded'];
  if (!record(result) || !isConversationGuid(result.runId, true) || !statuses.includes(result.status)
    || !fields(result, ['conversationId'], value => isConversationGuid(value, true))
    || !fields(result, ['startedAt'], timestamp) || !fields(result, ['completedAt'], nullable(timestamp))
    || !fields(result, ['reviewIterations', 'buildFixIterations', 'llmCalls'], count)
    || !fields(result, ['plan'], nullable(plan)) || !fields(result, ['changes'], list(patch))
    || !fields(result, ['reviews'], list(review)) || !fields(result, ['patchSelections'], list(selection))
    || !fields(result, ['validation'], nullable(validation))) {
    const error = new Error('Job 结果的显示结构或质量证据无效；已保留恢复信息，请检查服务端协议后重新连接。');
    error.name = 'JobSnapshotContractError';
    throw error;
  }
  return result;
}

function commandSucceeded(command) {
  return command?.status === 'Succeeded' && command.isSuccess === true;
}

function validationEvidenceSucceeded(validation) {
  const gates = validation?.qualityGates;
  return commandSucceeded(validation?.restore) && commandSucceeded(validation?.build)
    && commandSucceeded(validation?.test) && gates !== null && typeof gates === 'object'
    && !Array.isArray(gates) && Object.values(gates).every(commandSucceeded);
}

function resultSucceeded(result) {
  return result?.status === 'Succeeded' && result.validation?.isSuccessful === true
    && validationEvidenceSucceeded(result.validation);
}

// Read-side snapshots must match the requested resource before any terminal/UI effects.
// Enum spelling follows AgentJobsController's System.Text.Json string-enum contract.
function validateJobSnapshot(job, expectedJobId) {
  const record = value => value !== null && typeof value === 'object' && !Array.isArray(value);
  const guid = value => typeof value === 'string' && value.length === 36
    && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value);
  const jobStatuses = ['Queued', 'Running', 'AwaitingApproval', 'Succeeded', 'Failed',
    'Cancelled', 'ApprovalIntegrating', 'Rejecting'];
  const runStatuses = ['Pending', 'Planning', 'Developing', 'Reviewing', 'Validating',
    'Integrating', 'AwaitingApproval', 'Succeeded', 'Failed', 'TimedOut', 'Cancelled', 'MaxIterationsExceeded'];
  const terminalStatuses = ['Succeeded', 'Failed', 'Cancelled'];
  if (!record(job) || !guid(job.jobId) || !guid(expectedJobId)
    || job.jobId.toLowerCase() !== expectedJobId.toLowerCase()
    || !jobStatuses.includes(job.status)
    || typeof job.isTerminal !== 'boolean'
    || job.isTerminal !== terminalStatuses.includes(job.status)
    || (job.result !== null && (!record(job.result) || !guid(job.result.runId)
      || !runStatuses.includes(job.result.status)))
    || (job.currentMessage != null && typeof job.currentMessage !== 'string')
    || (job.failureReason != null && typeof job.failureReason !== 'string')) {
    const error = new Error('Job 状态响应的身份或结构无效；已保留恢复信息，请检查服务端协议后重新连接。');
    error.name = 'JobSnapshotContractError';
    throw error;
  }
  if (job.result !== null) validateResultPresentation(job.result);
  return job;
}

async function inspectJob(jobId, generation = eventStreamGeneration) {
  if (!isCurrentJobEventStream(jobId, generation) || completingJob) return false;
  const job = await fetchJson(`/api/jobs/${jobId}`, { deferUnauthorized: true });
  if (!isCurrentJobEventStream(jobId, generation)) return false;
  validateJobSnapshot(job, jobId);
  if (job.isTerminal) {
    await completeJob(jobId, job, generation);
    return true;
  }
  updateApprovalPresentation(job);
  return false;
}

// Only an authenticated, resource-bound GET may expose the final human decision.
// SSE notifications merely trigger a read; neither events nor HTTP 202 approve a Job.
function resetApprovalState(preserveResumeJob = false) {
  // Retain only an already-known approval Job identity across credential changes.
  // Never retain private presentation or refresh unrelated running/cancelling Jobs.
  if (!preserveResumeJob) approvalResumeJobId = null;
  approvalSnapshot = null;
  jobDecision = null;
  approvalStatusRead = null;
  elements.approvalPanel.classList.add('hidden');
  elements.approveButton.disabled = true;
  elements.rejectButton.disabled = true;
  elements.approvalMessage.textContent = '';
  elements.approvalDiff.textContent = '';
  elements.approvalRisk.textContent = '';
  elements.approvalFiles.textContent = '';
}

function approvalJournalError() {
  return new Error('审批恢复记录无法确认；已禁止新的决定，请保留记录并核对后台 Job 状态。');
}

function readApprovalJournal(snapshot) {
  let raw;
  try { raw = window.sessionStorage.getItem(`coding-agent:approval:${snapshot.jobId}`); }
  catch { throw approvalJournalError(); }
  if (raw === null) return null;
  let value;
  try { value = JSON.parse(raw); } catch { throw approvalJournalError(); }
  const keys = ['version', 'jobId', 'runId', 'commitSha', 'integrationMode', 'operation', 'idempotencyKey'];
  if (!value || Array.isArray(value) || typeof value !== 'object'
    || raw !== JSON.stringify(value) || Object.keys(value).length !== keys.length
    || !keys.every(key => Object.hasOwn(value, key)) || value.version !== 1
    || value.jobId !== snapshot.jobId || value.runId !== snapshot.runId
    || value.commitSha !== snapshot.commitSha || value.integrationMode !== snapshot.integrationMode
    || !['approve', 'reject'].includes(value.operation) || !isConversationGuid(value.idempotencyKey)) {
    throw approvalJournalError();
  }
  return value;
}

function renderApprovalControls() {
  elements.approveButton.disabled = true;
  elements.rejectButton.disabled = true;
  const snapshot = approvalSnapshot;
  if (!snapshot || jobDecision || !running || jobAssignmentPending
    || snapshot.jobId !== currentJobId || snapshot.credentialGeneration !== apiCredentialGeneration) return;
  try {
    const journal = readApprovalJournal(snapshot);
    elements.approveButton.disabled = !snapshot.canApprove || (journal !== null && journal.operation !== 'approve');
    elements.rejectButton.disabled = journal !== null && journal.operation !== 'reject';
    elements.approveButton.textContent = journal?.operation === 'approve' ? '重试同一批准请求' : '批准成果';
    elements.rejectButton.textContent = journal?.operation === 'reject' ? '重试同一拒绝请求' : '拒绝成果';
  } catch (error) {
    elements.approvalMessage.textContent = error.message;
  }
}

function updateApprovalPresentation(job) {
  approvalResumeJobId = ['AwaitingApproval', 'ApprovalIntegrating', 'Rejecting'].includes(job.status)
    ? currentJobId : null;
  approvalSnapshot = null;
  elements.approvalPanel.classList.add('hidden');
  elements.approveButton.disabled = true;
  elements.rejectButton.disabled = true;
  elements.approvalDiff.textContent = '';
  elements.approvalRisk.textContent = '';
  elements.approvalFiles.textContent = '';
  if (job.status !== 'AwaitingApproval' || job.result?.status !== 'AwaitingApproval') return;
  currentResult = job.result;
  renderResult(job.result);
  elements.approvalPanel.classList.remove('hidden');
  elements.sideStatus.textContent = '等待确认';
  elements.sideStatusText.textContent = '请审阅修改、审核意见和构建／测试结果，再选择批准或拒绝。';
  const checkpoint = job.result.approval;
  if (!checkpoint || !['CommitOnly', 'CherryPick'].includes(checkpoint.integrationMode)
    || typeof checkpoint.commitSha !== 'string' || ![40, 64].includes(checkpoint.commitSha.length)
    || /[^0-9a-f]/i.test(checkpoint.commitSha) || checkpoint.decision != null || checkpoint.decidedAt != null
    || (checkpoint.diff !== undefined && typeof checkpoint.diff !== 'string')
    || (checkpoint.riskSummary !== undefined && typeof checkpoint.riskSummary !== 'string')
    || (checkpoint.changedFiles !== undefined && (!Array.isArray(checkpoint.changedFiles)
      || !checkpoint.changedFiles.every(value => typeof value === 'string')))) {
    elements.approvalMessage.textContent = '待审批提交的身份或决定状态不完整；只能刷新状态，不会提交审批。';
    return;
  }
  elements.approvalDiff.textContent = checkpoint.diff || '服务端未提供 Diff 摘要；请核对完整候选提交。';
  elements.approvalRisk.textContent = checkpoint.riskSummary || '服务端未提供风险摘要。';
  elements.approvalFiles.textContent = (checkpoint.changedFiles || []).join('\n');
  approvalSnapshot = { jobId: currentJobId, runId: job.result.runId.toLowerCase(), commitSha: checkpoint.commitSha.toLowerCase(),
    integrationMode: checkpoint.integrationMode, credentialGeneration: apiCredentialGeneration,
    canApprove: job.result.validation?.isSuccessful === true && validationEvidenceSucceeded(job.result.validation) };
  const effect = checkpoint.integrationMode === 'CherryPick'
    ? '批准后将候选提交集成到原仓库' : '批准后只保留候选提交，不集成到原仓库';
  elements.approvalMessage.textContent = `候选提交 ${checkpoint.commitSha} · ${checkpoint.integrationMode}：${effect}。拒绝不会集成候选修改。`;
  renderApprovalControls();
}

async function refreshApprovalJob(jobId = currentJobId, generation = eventStreamGeneration) {
  if (!isCurrentJobEventStream(jobId, generation)) return;
  if (approvalStatusRead?.jobId === jobId && approvalStatusRead.generation === generation) return;
  const read = { jobId, generation };
  approvalStatusRead = read;
  try {
    await inspectJob(jobId, generation);
  } catch (error) {
    if (!isCurrentJobEventStream(jobId, generation) || approvalStatusRead !== read) return;
    if (error?.status === 401) invalidateCredentialForError(error, '审批状态读取未获认证，请重新连接。');
    else {
      approvalSnapshot = null;
      renderApprovalControls();
      notify(error.message || '审批状态读取失败；未提交新的决定。', true);
    }
  } finally {
    if (approvalStatusRead === read) approvalStatusRead = null;
  }
}

async function decideCurrentJob(operation) {
  const snapshot = approvalSnapshot;
  if (!['approve', 'reject'].includes(operation) || !snapshot || jobDecision || jobCancellation
    || !running || jobAssignmentPending || currentJobId !== snapshot.jobId
    || snapshot.credentialGeneration !== apiCredentialGeneration
    || (operation === 'approve' && !snapshot.canApprove)) return;
  let journal;
  try {
    journal = readApprovalJournal(snapshot);
    if (journal && journal.operation !== operation) return;
    if (!journal) {
      journal = { version: 1, jobId: snapshot.jobId, runId: snapshot.runId,
        commitSha: snapshot.commitSha, integrationMode: snapshot.integrationMode,
        operation, idempotencyKey: crypto.randomUUID() };
      const raw = JSON.stringify(journal);
      const key = `coding-agent:approval:${snapshot.jobId}`;
      window.sessionStorage.setItem(key, raw);
      if (window.sessionStorage.getItem(key) !== raw) throw approvalJournalError();
    }
  } catch {
    elements.approveButton.disabled = true;
    elements.rejectButton.disabled = true;
    notify(approvalJournalError().message, true);
    return;
  }
  const decision = { snapshot, journal };
  jobDecision = decision;
  renderApprovalControls();
  const ownsDecision = () => jobDecision === decision && running && !jobAssignmentPending
    && currentJobId === snapshot.jobId && snapshot.credentialGeneration === apiCredentialGeneration;
  try {
    const { body: job, response } = await fetchJson(`/api/jobs/${snapshot.jobId}/${operation}`, {
      method: 'POST', deferUnauthorized: true, includeResponse: true,
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': journal.idempotencyKey },
      ...(operation === 'approve' ? { body: JSON.stringify({ integrationMode: journal.integrationMode }) } : {})
    });
    if (!ownsDecision()) return;
    try {
      validateJobSnapshot(job, snapshot.jobId);
      const statuses = operation === 'approve'
        ? ['AwaitingApproval', 'ApprovalIntegrating', 'Succeeded', 'Failed', 'Cancelled']
        : ['AwaitingApproval', 'Rejecting', 'Failed', 'Cancelled'];
      if (response.status !== (job.isTerminal ? 200 : 202) || !statuses.includes(job.status)
        || !['true', 'false'].includes(response.headers.get('Idempotency-Replayed'))
        || (job.result !== null && job.result.runId.toLowerCase() !== snapshot.runId)) throw new Error();
    } catch {
      throw new Error('审批回执的身份、状态或幂等信息无效；请刷新后台状态，不会自动重发决定。');
    }
    elements.logText.textContent = '审批请求已受理；正在读取后台状态，尚不能认定集成或清理完成。';
    // A mutation receipt cannot finalize presentation; obtain a new authoritative snapshot.
    await refreshApprovalJob(snapshot.jobId, eventStreamGeneration);
  } catch (error) {
    if (!ownsDecision()) return;
    if (error?.status === 401) invalidateCredentialForError(error, '审批请求未获认证，请重新连接。');
    else {
      elements.logText.textContent = '审批回执未确认；已保留原请求标识。请刷新状态，或显式重试同一决定；不会自动提交。';
      notify(error.message || '审批回执未确认。', true);
    }
  } finally {
    if (ownsDecision()) {
      jobDecision = null;
      renderApprovalControls();
    }
  }
}

async function completeJob(jobId, knownJob = null, generation = eventStreamGeneration) {
  if (!isCurrentJobEventStream(jobId, generation) || completingJob) return;
  // Identity ownership prevents a late response from releasing a newer completion.
  const completion = { jobId, generation };
  completingJob = completion;
  try {
    const job = knownJob || await fetchJson(`/api/jobs/${jobId}`, { deferUnauthorized: true });
    if (!isCurrentJobEventStream(jobId, generation) || completingJob !== completion) return;
    validateJobSnapshot(job, jobId);
    if (!job.isTerminal) return;
    removeTabState('coding-agent:active-job');
    removeTabState(`coding-agent:approval:${jobId}`);
    const result = job.result;
    const succeeded = job.status === 'Succeeded' && resultSucceeded(result);
    stopRunUi(Boolean(succeeded));
    if (result) {
      currentResult = result;
      renderResult(result);
      elements.results.scrollIntoView({ behavior: 'smooth', block: 'start' });
    } else {
      elements.empty.classList.remove('hidden');
      elements.empty.innerHTML = `<span class="empty-glyph">!</span><h2>任务未生成结果</h2><p>${escapeHtml(job.failureReason || job.currentMessage)}</p>`;
    }
    notify(succeeded ? '自动开发任务已成功完成。' : (job.failureReason || '任务未通过质量门禁。'), !succeeded);
  } catch (error) {
    if (!isCurrentJobEventStream(jobId, generation) || completingJob !== completion) return;
    if (error?.status === 401) {
      invalidateCredentialForError(error, 'Bearer 凭据无效或已轮换。');
      elements.logText.textContent = '最终状态读取已暂停；后台 Job 未取消。重新连接后将继续恢复。';
      return;
    }
    if (error?.name === 'JobSnapshotContractError' || error?.name === 'HttpResponseContractError') {
      stopJobEvents();
      elements.logText.textContent = '最终 Job 状态响应无效；读取已暂停，后台 Job 未取消。';
      notify(error.message, true);
      return;
    }
    elements.logText.textContent = '最终状态暂时无法读取；实时通道将继续重试，不会把后台 Job 误判为失败。';
    notify(error.message || '最终状态读取失败，稍后自动重试。', true);
  } finally {
    if (completingJob === completion) completingJob = null;
  }
}

function validateCancellationReceipt(receipt, expectedJobId) {
  const error = new Error('取消回执的状态、身份或协议字段无效；请先查询 Job 状态，不要重复提交取消。');
  error.name = 'CancellationReceiptContractError';
  const job = receipt?.body;
  const response = receipt?.response;
  try {
    validateJobSnapshot(job, expectedJobId);
  } catch (snapshotError) {
    if (snapshotError?.name === 'JobSnapshotContractError') throw error;
    throw snapshotError;
  }
  const disposition = response?.headers?.get('Cancellation-Disposition');
  const replayed = response?.headers?.get('Idempotency-Replayed');
  if (response?.status !== 200 || typeof job.cancellationRequested !== 'boolean'
    || !['Accepted', 'ExactReplay', 'TerminalReplay'].includes(disposition)
    || replayed !== (disposition === 'ExactReplay' ? 'true' : 'false')) throw error;
  // Local cancellation can return TerminalReplay while the Job is still running.
  return { job, disposition };
}

async function cancelCurrentJob() {
  if (jobAssignmentPending || !currentJobId || !running || jobCancellation || jobDecision) return;
  // Cancellation belongs to this run/credential lifecycle, not its reconnecting SSE stream.
  const cancellation = { jobId: currentJobId };
  jobCancellation = cancellation;
  const ownsCancellation = () => jobCancellation === cancellation
    && running && !jobAssignmentPending && currentJobId === cancellation.jobId;
  elements.cancelButton.disabled = true;
  try {
    const receipt = await fetchJson(`/api/jobs/${cancellation.jobId}/cancel`, {
      method: 'POST', deferUnauthorized: true, includeResponse: true
    });
    if (!ownsCancellation()) return;
    const { job, disposition } = validateCancellationReceipt(receipt, cancellation.jobId);
    const prefix = {
      Accepted: '服务端已受理取消请求',
      ExactReplay: '服务端返回同一取消请求的历史回执',
      TerminalReplay: '服务端返回取消请求的现有状态'
    }[disposition];
    const suffix = job.isTerminal
      ? `Job 当前快照已终止（${job.status}），此回执不代表本次取消执行了回滚。`
      : 'Job 尚未终止，停止与回滚结果需等待最终状态确认。';
    // Retain mutation ownership and read-side recovery; only status reads finalize the Job.
    elements.logText.textContent = `${prefix}；${suffix}`;
  } catch (error) {
    if (!ownsCancellation()) return;
    if (error?.name === 'CancellationReceiptContractError' || error?.incompleteResponse === true) {
      // An incomplete body or malformed success may already have mutated the server. Do not repeat POST.
      elements.logText.textContent = '取消回执无法确认；请求可能已被处理。已保留 Job 恢复信息，请先重新连接查询状态，不会自动重复取消。';
      notify(error.message, true);
      return;
    }
    jobCancellation = null;
    elements.cancelButton.disabled = false;
    if (error?.status === 401) {
      invalidateCredentialForError(error, 'Bearer 凭据无效或已轮换。');
      elements.logText.textContent = '取消请求未获认证；后台 Job 未取消。重新连接凭据后可再次取消。';
    }
    notify(error.message, true);
  }
}

async function retryLastJob() {
  if (!currentJobId || running) return notify('没有可重试的 Job。', true);
  startRunUi();
  const submission = { parentJobId: currentJobId };
  jobSubmission = submission;
  const ownsSubmission = () => jobSubmission === submission && running && jobAssignmentPending;
  try {
    submission.journal = prepareSubmissionJournal(submission);
    const receipt = await fetchJson(`/api/jobs/${submission.parentJobId}/retry`, {
      method: 'POST', headers: { 'Idempotency-Key': submission.journal.record.idempotencyKey },
      deferUnauthorized: true, includeResponse: true
    });
    if (!ownsSubmission()) return;
    const body = validateSubmissionReceipt(receipt, submission);
    checkpointSubmissionAcceptance(submission, body);
    beginJob(body);
  } catch (error) {
    if (!ownsSubmission()) return;
    handleSubmissionFailure(submission, error);
  }
}

function validateSubmissionReceipt(receipt, submission) {
  const error = new Error('提交回执的状态、Job、重试来源或会话信息无效；请先核对后台任务，不要重复提交。');
  error.name = 'SubmissionReceiptContractError';
  const job = receipt?.body;
  const response = receipt?.response;
  try {
    // The new Job ID is server-assigned; validate its envelope before using it in routes or storage.
    validateJobSnapshot(job, job?.jobId);
  } catch (snapshotError) {
    if (snapshotError?.name === 'JobSnapshotContractError') throw error;
    throw snapshotError;
  }
  const guid = value => typeof value === 'string' && value.length === 36
    && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value);
  const sameGuid = (left, right) => guid(left) && guid(right) && left.toLowerCase() === right.toLowerCase();
  const request = job.request;
  if (response?.status !== 202 || !['true', 'false'].includes(response?.headers?.get('Idempotency-Replayed'))
    || !request || typeof request !== 'object' || Array.isArray(request)
    || typeof request.task !== 'string' || typeof request.projectPath !== 'string'
    || (request.conversationId !== null && !guid(request.conversationId))) throw error;
  if (submission.parentJobId === null) {
    const payload = submission.payload;
    // Server policy may tighten commit settings, but cannot downgrade the requested
    // human checkpoint, change its integration mode or bind another source identity.
    if (job.parentJobId !== null || request.task !== payload.task || request.projectPath !== payload.projectPath
      || request.sourceIdentity !== payload.sourceIdentity || request.requireHumanApproval !== true
      || request.approvalMode !== payload.approvalMode
      || (payload.conversationId !== null && !sameGuid(request.conversationId, payload.conversationId))) throw error;
  } else if (!sameGuid(job.parentJobId, submission.parentJobId) || sameGuid(job.jobId, submission.parentJobId)) {
    throw error;
  }
  return job;
}

function showSubmissionError(error) {
  if (error?.name !== 'SubmissionReceiptContractError') return showRunError(error);
  // Unknown successful submission is not a rejection: retain the pending lock and historical recovery.
  window.clearInterval(elapsedTimer);
  elements.runButton.innerHTML = '<span class="button-icon">?</span><span>提交结果待核对</span><small>不要重复提交</small>';
  elements.sideStatus.textContent = '提交状态待确认';
  elements.sideStatusText.textContent = '无法确认后台是否已创建 Job';
  elements.logText.textContent = '提交回执无法确认；服务端可能已创建任务。已保留历史恢复信息，请先核对后台状态，不要重复提交。';
  elements.empty.classList.remove('hidden');
  elements.empty.innerHTML = '<span class="empty-glyph">?</span><h2>提交结果待核对</h2><p>请通过受控运维流程核对后台任务，当前页面不会自动重复提交。</p>';
  notify(error.message, true);
}

function showRunError(error) {
  if (error?.status === 401) invalidateCredentialForError(error, 'Bearer 凭据无效或已轮换。');
  stopRunUi(false);
  elements.logText.textContent = `执行失败：${error.message}`;
  elements.empty.classList.remove('hidden');
  elements.empty.innerHTML = `<span class="empty-glyph">!</span><h2>任务执行失败</h2><p>${escapeHtml(error.message)}</p>`;
  notify(error.message, true);
}

function httpResponseReadError(name, message, retryable = true) {
  const error = new Error(message);
  error.name = name;
  error.incompleteResponse = true;
  error.retryable = retryable;
  // Never attach HTTP header status: a partial rejection is not a complete receipt.
  return error;
}

async function readResponseBody(response, signal) {
  const ownedErrors = new WeakSet();
  const readError = (...args) => { const error = httpResponseReadError(...args); ownedErrors.add(error); return error; };
  const contractError = () => readError(
    'HttpResponseContractError', 'HTTP 响应超过 16 MiB，或响应流不是有效的 UTF-8 字节流。', false);
  const timeoutError = () => readError(
    'HttpResponseTimeoutError', 'HTTP 响应正文在 30 秒内未读取完成。');
  const deadline = performance.now() + httpResponseBodyTimeoutMilliseconds;
  let reader = null;
  let completed = false;
  let failure = null;
  let pendingReject = null;
  const fail = error => { failure ??= error; pendingReject?.(failure); };
  const abort = () => fail(readError('AbortError', 'HTTP 响应读取已取消。'));
  const check = () => {
    if (performance.now() >= deadline) fail(timeoutError());
    if (failure) throw failure;
  };
  const timer = window.setTimeout(() => fail(timeoutError()), httpResponseBodyTimeoutMilliseconds);
  signal?.addEventListener('abort', abort, { once: true });
  if (signal?.aborted) abort();
  try {
    check();
    if (response.body === null) return {};
    if (!response.body || typeof response.body.getReader !== 'function') throw contractError();
    reader = response.body.getReader();
    let bytes = new Uint8Array(0);
    let size = 0;
    while (true) {
      check();
      // One pending rejection slot, not Promise.race against a forever-pending
      // abort promise on every chunk. Settle even if a reader ignores cancellation.
      const packet = await new Promise((resolve, reject) => {
        pendingReject = reject;
        Promise.resolve(reader.read()).then(resolve, reject);
      });
      pendingReject = null;
      check();
      if (!packet || typeof packet.done !== 'boolean') throw contractError();
      if (packet.done) { completed = true; break; }
      const value = packet.value;
      if (!(value instanceof Uint8Array) || value.byteLength > maximumHttpResponseBytes - size) throw contractError();
      const needed = size + value.byteLength;
      if (needed > bytes.byteLength) {
        const grown = new Uint8Array(Math.min(maximumHttpResponseBytes, Math.max(16384, needed, bytes.byteLength * 2)));
        grown.set(bytes.subarray(0, size));
        bytes = grown;
      }
      bytes.set(value, size);
      size = needed;
    }
    let text;
    try { text = new TextDecoder('utf-8', { fatal: true }).decode(bytes.subarray(0, size)); }
    catch { throw contractError(); }
    check();
    if (!text) return {};
    const contentType = response.headers.get('content-type') || '';
    if (!contentType.includes('json')) return { detail: text };
    let body;
    try { body = JSON.parse(text); }
    catch { body = { detail: '服务端返回了无效的 JSON 响应。' }; }
    check();
    return body;
  } catch (error) {
    if (failure) throw failure;
    if (ownedErrors.has(error)) throw error;
    throw httpResponseReadError('HttpResponseReadError', 'HTTP 响应正文未完整读取，无法确认服务端结果。');
  } finally {
    pendingReject = null;
    window.clearTimeout(timer);
    signal?.removeEventListener('abort', abort);
    if (reader) {
      if (!completed) {
        try { Promise.resolve(reader.cancel()).catch(() => {}); } catch { /* Best effort, never await cleanup. */ }
      }
      try { reader.releaseLock(); } catch { /* Preserve the original read outcome. */ }
    } else if (signal?.aborted) {
      try { Promise.resolve(response.body?.cancel()).catch(() => {}); } catch { /* No reader acquired. */ }
    }
  }
}

async function fetchJson(url, { deferUnauthorized = false, includeResponse = false, ...options } = {}) {
  const response = await apiFetch(url, options);
  const body = await readResponseBody(response, options.signal);
  if (!response.ok) {
    // Generation-owned status callers must fence before applying authentication effects.
    if (response.status === 401 && !deferUnauthorized) invalidateCredentialForResponse(response, 'Bearer 凭据无效或已轮换。');
    throw apiError(response, body);
  }
  return includeResponse ? { body, response } : body;
}

function renderResult(result) {
  validateResultPresentation(result);
  const succeeded = resultSucceeded(result);
  const awaitingApproval = result.status === 'AwaitingApproval';
  elements.retryButton.disabled = running;
  elements.empty.classList.add('hidden');
  elements.results.classList.remove('hidden');
  const banner = $('#resultBanner');
  banner.classList.toggle('failed', !succeeded && !awaitingApproval);
  $('.result-symbol', banner).textContent = awaitingApproval ? '?' : succeeded ? '✓' : '!';
  $('#resultTitle').textContent = awaitingApproval ? '等待你确认成果' : succeeded ? '自动开发完成' : '工作流未完全通过';
  $('#resultEyebrow').textContent = awaitingApproval ? 'REVIEW REQUIRED' : 'RUN RESULT';
  $('#resultSubtitle').textContent = `RUN ${result.runId || 'N/A'} · ${statusText(result.status).toUpperCase()}`;
  renderMetrics(result);
  renderConversation(result.conversationId);
  renderPlan(result.plan || {});
  renderPatchSelections(result.patchSelections);
  renderChanges(result.changes);
  renderReviews(result.reviews);
  renderValidation(result.validation || {});
  $('#downloadButton').disabled = false;
  $('#copyRunButton').disabled = !result.runId;
  $('#copyConversationButton').disabled = !(result.conversationId || elements.conversationId.value.trim());
}


function resetConversationView() {
  // Revoke ownership before aborting: a transport may already have queued its completion.
  const previous = conversationRead;
  conversationRead = null;
  previous?.controller.abort();
  $('#conversationSummary').textContent = '共享会话未加载';
  $('#conversationMessages').innerHTML = '<p>共享消息已清除，等待当前结果。</p>';
}

function isConversationGuid(value, allowEmpty = false) {
  return typeof value === 'string' && value.length === 36
    && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value)
    && (allowEmpty || value !== '00000000-0000-0000-0000-000000000000');
}

function validateConversationReceipt(receipt, conversationId) {
  const error = new Error('无法确认共享会话消息，请稍后重新读取。');
  error.name = 'ConversationReadContractError';
  const messages = receipt?.body;
  if (receipt?.response?.status !== 200 || !Array.isArray(messages) || messages.length > 100) throw error;
  const types = ['UserRequirement', 'Plan', 'Development', 'Review', 'Validation', 'Integration', 'AgentMessage', 'Error', 'System'];
  const entryIds = new Set();
  let sequence = 0;
  for (const message of messages) {
    if (!message || typeof message !== 'object' || Array.isArray(message)
      || !isConversationGuid(message.id) || entryIds.has(message.id.toLowerCase())
      || !isConversationGuid(message.conversationId) || message.conversationId.toLowerCase() !== conversationId.toLowerCase()
      || !isConversationGuid(message.runId, true)
      || !Number.isSafeInteger(message.sequence) || message.sequence <= sequence
      || !types.includes(message.type) || typeof message.role !== 'string' || typeof message.content !== 'string'
      || (message.recipientRole !== null && typeof message.recipientRole !== 'string')
      || typeof message.timestamp !== 'string' || !Number.isFinite(Date.parse(message.timestamp))) throw error;
    entryIds.add(message.id.toLowerCase());
    sequence = message.sequence;
  }
  return messages;
}

async function renderConversation(conversationId) {
  resetConversationView();
  const container = $('#conversationMessages');
  const summary = $('#conversationSummary');
  if (conversationId === null || conversationId === undefined || conversationId === '') {
    summary.textContent = '未启用共享会话';
    container.innerHTML = '<p>当前结果没有 Conversation ID。</p>';
    return false;
  }
  if (!isConversationGuid(conversationId)) {
    container.innerHTML = '<p>无法确认共享会话消息，请稍后重新读取。</p>';
    return false;
  }
  const request = { controller: new AbortController() };
  const jobId = currentJobId;
  const result = currentResult;
  const credentialGeneration = apiCredentialGeneration;
  conversationRead = request;
  // Conversation selection is independent of SSE reconnects, but never of its Job/result or credential.
  const ownsRead = () => conversationRead === request && currentJobId === jobId
    && currentResult === result && apiCredentialGeneration === credentialGeneration;
  summary.textContent = `Conversation ${conversationId}`;
  container.innerHTML = '<p>正在读取共享消息……</p>';
  try {
    const receipt = await fetchJson(`/api/conversations/${conversationId}/messages?after=0&limit=100`, {
      deferUnauthorized: true, includeResponse: true, signal: request.controller.signal
    });
    if (!ownsRead()) return false;
    const messages = validateConversationReceipt(receipt, conversationId);
    container.innerHTML = messages.length ? messages.map(message => `
      <article class="review-card">
        <div class="review-status"><b>${escapeHtml(message.role || 'Agent')}</b><span>#${escapeHtml(message.sequence ?? '')}${message.recipientRole ? ` → ${escapeHtml(message.recipientRole)}` : ' → ALL'}</span></div>
        <p>${escapeHtml(message.content || '')}</p>
        <small>${escapeHtml(message.type || 'AgentMessage')} · ${escapeHtml(message.timestamp || '')}</small>
      </article>`).join('') : '<p>暂无共享消息。</p>';
    return true;
  } catch (error) {
    if (!ownsRead()) return false;
    if (error?.status === 401) {
      invalidateCredentialForError(error, 'Bearer 凭据无效或已轮换。');
      return false;
    }
    // Do not display raw upstream/transport diagnostics, even for the current owner.
    container.innerHTML = '<p>无法确认共享会话消息，请稍后重新读取。</p>';
    return false;
  } finally {
    if (conversationRead === request) conversationRead = null;
  }
}

function renderMetrics(result) {
  const started = result.startedAt ? new Date(result.startedAt) : null;
  const completed = result.completedAt ? new Date(result.completedAt) : null;
  const duration = started && completed ? formatElapsed(completed - started) : elements.elapsed.textContent;
  const fileCount = safeArray(result.changes).reduce((sum, patch) => sum + safeArray(patch.changes).length, 0);
  const approved = safeArray(result.reviews).filter(x => x.approved).length;
  const steps = safeArray(result.plan?.steps).length;
  const candidateTotal = safeArray(result.patchSelections).reduce((sum, selection) => sum + safeArray(selection.candidates).length, 0);
  const metrics = [
    ['运行状态', statusText(result.status), resultSucceeded(result) ? '质量门禁通过' : '查看详细结果'],
    ['计划任务', steps, '模块化工作项'],
    ['候选方案', candidateTotal, `${safeArray(result.patchSelections).length} 次 Patch 选优`],
    ['文件变更', fileCount, `${safeArray(result.changes).length} 个 Patch 集合`],
    ['审核通过', `${approved}/${safeArray(result.reviews).length}`, `${result.reviewIterations ?? 0} 次审核迭代`],
    ['LLM 调用', result.llmCalls ?? 0, '单次运行硬预算计数'],
    ['总耗时', duration, `${result.buildFixIterations ?? 0} 次编译修复`]
  ];
  $('#metricGrid').innerHTML = metrics.map(([label, value, note]) => `<article class="metric"><span>${escapeHtml(label)}</span><strong>${escapeHtml(value)}</strong><small>${escapeHtml(note)}</small></article>`).join('');
}

function renderPlan(plan) {
  $('#planSummary').textContent = plan.summary || plan.goal || '未返回计划摘要';
  const steps = safeArray(plan.steps);
  $('#planSteps').innerHTML = steps.length ? steps.map((step, index) => `
    <article class="plan-step">
      <span class="ordinal">${String(index + 1).padStart(2, '0')}</span>
      <div><h3>${escapeHtml(step.title)}</h3><p>${escapeHtml(step.description)}</p></div>
      <span class="role-pill">${escapeHtml(step.requiredRole || 'Developer')}</span>
      <div class="criteria">${safeArray(step.acceptanceCriteria).map(x => `<span>✓ ${escapeHtml(x)}</span>`).join('')}</div>
    </article>`).join('') : '<p class="muted">没有计划步骤。</p>';
  renderList('#assumptions', plan.assumptions, '无额外假设');
  renderList('#risks', plan.risks, '未识别到显著风险');
}

function renderList(selector, values, empty) {
  const items = safeArray(values);
  $(selector).innerHTML = items.length ? items.map(x => `<li>${escapeHtml(x)}</li>`).join('') : `<li>${escapeHtml(empty)}</li>`;
}

function renderPatchSelections(selections) {
  const items = safeArray(selections);
  const fallbackCount = items.filter(item => item.usedFallback).length;
  $('#selectionSummary').textContent = items.length
    ? `${items.length} 次选优 · ${fallbackCount} 次确定性回退`
    : '本次运行没有候选选优记录';
  $('#selectionCards').innerHTML = items.length ? items.map(selection => {
    const candidates = safeArray(selection.candidates);
    const scores = new Map(safeArray(selection.scores).map(score => [score.candidateId, score]));
    return `<article class="review-card">
      <div class="review-status"><b>${escapeHtml(selection.workItemId)}</b><span class="${selection.usedFallback ? 'rejected' : 'approved'}">${selection.usedFallback ? 'DETERMINISTIC FALLBACK' : 'JUDGE SELECTED'}</span></div>
      <p><strong>${escapeHtml(selection.selectedCandidateId)}</strong> · 第 ${escapeHtml(selection.attempt)} 轮</p>
      <p>${escapeHtml(selection.summary || '已完成候选选择')}</p>
      <ul>${candidates.map(candidate => {
        const judgeScore = scores.get(candidate.candidateId);
        const state = candidate.candidateId === selection.selectedCandidateId ? '✓' : candidate.isValid ? '○' : '✕';
        const scoreText = judgeScore ? `Judge ${judgeScore.totalScore}` : `Deterministic ${Number(candidate.deterministicScore || 0).toFixed(1)}`;
        return `<li><b>${state} ${escapeHtml(candidate.candidateId)}</b> ${escapeHtml(candidate.strategy)} — ${escapeHtml(scoreText)}${candidate.isValid ? '' : ` · ${escapeHtml(safeArray(candidate.validationErrors).join('; '))}`}</li>`;
      }).join('')}</ul>
    </article>`;
  }).join('') : '<p>单候选兼容模式或尚无选优记录。</p>';
}

function renderChanges(changeSets) {
  const patches = safeArray(changeSets);
  $('#changeSets').innerHTML = patches.length ? patches.map(patch => `
    <article class="change-set">
      <header class="change-head">
        <span class="role-avatar">${escapeHtml(initials(patch.authorRole))}</span>
        <div><h3>${escapeHtml(patch.authorRole || 'DeveloperAgent')}</h3><p>${escapeHtml(patch.summary || patch.workItemId)}</p></div>
        <span class="change-count">${safeArray(patch.changes).length} FILES</span>
      </header>
      ${safeArray(patch.changes).map(file => `
        <details class="file-patch">
          <summary><span class="operation ${['Create', 'Update', 'Delete'].includes(file.operation) ? file.operation.toLowerCase() : 'unknown'}">${escapeHtml(file.operation)}</span><span>${escapeHtml(file.filePath)}</span><small>查看 DIFF ＋</small></summary>
          <pre class="diff">${escapeHtml(file.unifiedDiff || file.reason || '无 Diff 内容')}</pre>
        </details>`).join('')}
    </article>`).join('') : '<p>没有产生代码变更。</p>';
}

function renderReviews(reviews) {
  const items = safeArray(reviews);
  $('#reviewSummary').textContent = `${items.filter(x => x.approved).length}/${items.length} 次审核通过`;
  $('#reviewCards').innerHTML = items.length ? items.map((review, index) => `
    <article class="review-card">
      <div class="review-status"><b>${escapeHtml(review.reviewerRole || `Reviewer ${index + 1}`)}</b><span class="${review.approved ? 'approved' : 'rejected'}">${review.approved ? '✓ APPROVED' : '✕ CHANGES REQUESTED'}</span></div>
      <p>${escapeHtml(review.summary || '未提供审核摘要')}</p>
      ${safeArray(review.issues).length ? `<ul>${review.issues.map(issue => `<li><b>${escapeHtml(issue.filePath)}</b> ${escapeHtml(issue.problem)} — ${escapeHtml(issue.suggestion)}</li>`).join('')}</ul>` : '<p class="approved">未发现阻断问题</p>'}
    </article>`).join('') : '<p>没有审核记录。</p>';
}

function renderValidation(validation) {
  const commands = [['Restore', validation.restore], ['Build', validation.build], ['Test', validation.test]]
    .concat(Object.entries(validation.qualityGates || {}));
  $('#validationCards').innerHTML = commands.map(([name, command]) => {
    if (!command) return `<article class="validation-card"><header class="validation-head"><h3>${escapeHtml(name)}</h3><span class="failed">NOT RUN</span></header><pre class="command-output">没有执行记录</pre></article>`;
    const success = commandSucceeded(command);
    const output = [command.standardOutput, command.standardError].filter(Boolean).join('\n');
    return `<article class="validation-card"><header class="validation-head"><h3>${escapeHtml(name)}</h3><span class="${success ? '' : 'failed'}">${escapeHtml(command.status)}</span></header><div class="validation-meta"><span>EXIT ${escapeHtml(command.exitCode ?? '-')}</span><span>${escapeHtml(command.duration || '')}</span></div><pre class="command-output">${escapeHtml(output || `${command.fileName || ''} ${command.arguments || ''}`)}</pre></article>`;
  }).join('');
}

function downloadResult() {
  if (!currentResult) return notify('当前没有可下载的结果。', true);
  let url = null;
  try {
    const blob = new Blob([JSON.stringify(currentResult, null, 2)], { type: 'application/json' });
    url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = `coding-agent-${currentResult.runId || 'result'}.json`;
    link.click();
  } catch {
    notify('无法下载当前结果，请检查浏览器支持后重试。', true);
  } finally {
    if (url !== null) URL.revokeObjectURL(url);
  }
}

async function copyRunId() {
  const result = currentResult;
  if (!result?.runId) return;
  const credentialGeneration = apiCredentialGeneration;
  const ownsCopy = () => currentResult === result && apiCredentialGeneration === credentialGeneration;
  try {
    await navigator.clipboard.writeText(result.runId);
    if (ownsCopy()) notify('Run ID 已复制。');
  } catch {
    if (ownsCopy()) notify('无法复制 Run ID，请检查浏览器权限后重试。', true);
  }
}

async function copyConversationId() {
  const result = currentResult;
  const conversationId = result?.conversationId || elements.conversationId.value.trim();
  if (!conversationId) return notify('当前没有会话 ID。', true);
  const credentialGeneration = apiCredentialGeneration;
  const ownsCopy = () => currentResult === result && apiCredentialGeneration === credentialGeneration
    && conversationId === (currentResult?.conversationId || elements.conversationId.value.trim());
  try {
    await navigator.clipboard.writeText(conversationId);
    if (ownsCopy()) notify('会话 ID 已复制；新任务填写该 ID 即可加入同一协作会话。');
  } catch {
    if (ownsCopy()) notify('无法复制会话 ID，请检查浏览器权限后重试。', true);
  }
}

async function restoreTabState() {
  if (running) return false;
  const recovery = submissionRecoveryState();
  if (recovery.blocked) return false;
  const requestGeneration = ++tabRestoreRequestGeneration;
  const credentialGeneration = apiCredentialGeneration;
  const streamGeneration = eventStreamGeneration;
  // Background recovery may only apply while it still owns the idle console.
  const isCurrentRestore = () => !running
    && requestGeneration === tabRestoreRequestGeneration
    && credentialGeneration === apiCredentialGeneration
    && streamGeneration === eventStreamGeneration;
  const activeJobId = recovery.journal?.jobId || readTabState('coding-agent:active-job');
  if (activeJobId) {
    try {
      const job = await fetchJson(`/api/jobs/${activeJobId}`, { deferUnauthorized: true });
      if (!isCurrentRestore()) return false;
      validateJobSnapshot(job, activeJobId);
      currentJobId = activeJobId;
      if (job.isTerminal) {
        removeTabState('coding-agent:active-job');
        if (job.result) {
          currentResult = job.result;
          renderResult(job.result);
          elements.sideStatus.textContent = '历史结果';
          elements.sideStatusText.textContent = `JOB ${activeJobId}`;
        }
        return true;
      }
      startRunUi();
      beginJob(job);
      updateApprovalPresentation(job); // The restore above was an authenticated, validated GET.
      elements.logText.textContent = job.currentMessage || '已恢复后台任务连接。';
      return true;
    } catch (error) {
      if (!isCurrentRestore()) return false;
      if (error?.status === 401) {
        invalidateCredentialForError(error, 'Bearer 凭据无效或已轮换。');
        return false;
      }
      if (error?.name === 'JobSnapshotContractError' || error?.incompleteResponse === true) {
        notify(error.message, true);
        return false; // Do not hide a corrupt active response behind unrelated history.
      }
      if (error?.status === 404) removeTabState('coding-agent:active-job');
    }
  }

  if (!isCurrentRestore()) return false;
  const lastJobId = readTabState('coding-agent:last-job');
  if (!lastJobId || lastJobId === activeJobId) return false;
  try {
    const job = await fetchJson(`/api/jobs/${lastJobId}`, { deferUnauthorized: true });
    if (!isCurrentRestore()) return false;
    validateJobSnapshot(job, lastJobId);
    currentJobId = lastJobId;
    if (job.result) {
      currentResult = job.result;
      renderResult(job.result);
      elements.sideStatus.textContent = '历史结果';
      elements.sideStatusText.textContent = `JOB ${lastJobId}`;
      return true;
    }
  } catch (error) {
    if (!isCurrentRestore()) return false;
    if (error?.status === 401) invalidateCredentialForError(error, 'Bearer 凭据无效或已轮换。');
    else if (error?.status === 404) removeTabState('coding-agent:last-job');
    else if (error?.name === 'JobSnapshotContractError' || error?.incompleteResponse === true) notify(error.message, true);
  }
  return false;
}

async function initializeControlPlane() {
  await checkHealth();
  if (await loadModelCatalog()) await restoreTabState();
}

elements.approveButton.addEventListener('click', () => { void decideCurrentJob('approve'); });
elements.rejectButton.addEventListener('click', () => { void decideCurrentJob('reject'); });
elements.refreshApprovalButton.addEventListener('click', () => { void refreshApprovalJob(); });
elements.form.addEventListener('submit', runAgent);
$('#downloadButton').addEventListener('click', downloadResult);
$('#copyRunButton').addEventListener('click', copyRunId);
$('#copyConversationButton').addEventListener('click', copyConversationId);
elements.cancelButton.addEventListener('click', cancelCurrentJob);
elements.retryButton.addEventListener('click', retryLastJob);
elements.connectApiKeyButton.addEventListener('click', connectApiCredential);
elements.clearApiKeyButton.addEventListener('click', clearApiCredential);
elements.apiKey.addEventListener('keydown', event => {
  if (event.key !== 'Enter') return;
  event.preventDefault();
  void connectApiCredential();
});
$('#themeButton').addEventListener('click', () => document.body.classList.toggle('compact'));
document.addEventListener('keydown', event => {
  if ((event.ctrlKey || event.metaKey) && event.key === 'Enter') elements.form.requestSubmit();
});
$$('.nav a').forEach(link => link.addEventListener('click', () => {
  $$('.nav a').forEach(x => x.classList.remove('active'));
  link.classList.add('active');
}));

submissionRecoveryState();
elements.conversationId.value = readTabState('coding-agent:conversation-id') || '';
setAuthState('unknown', '正在检测 API 是否要求凭据……');
void initializeControlPlane();
window.setInterval(checkHealth, 30000);
window.setInterval(() => {
  if (authState !== 'checking') void loadModelCatalog();
}, 300000);
window.addEventListener('beforeunload', stopJobEvents);



const assert = require('node:assert/strict');
const nodeTest = require('node:test');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { webcrypto } = require('node:crypto');
const contract = require('../../../src/CodingAgent.Api/wwwroot/sse-event-contract.js');

// Execute the complete production script, including initialization. No browser,
// sockets, real timers, source rewriting or duplicate control-plane implementation.
const appPath = path.resolve(__dirname, '../../../src/CodingAgent.Api/wwwroot/app.js');
const appScript = new vm.Script(fs.readFileSync(appPath, 'utf8'), { filename: appPath });
const test = (name, run) => nodeTest(name, { timeout: 2000 }, run);
const oldJob = '89abcdef-0123-4567-89ab-0123456789ab';
const newJob = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
const encoder = new TextEncoder();

function deferred() {
  let resolve;
  let reject;
  const promise = new Promise((yes, no) => { resolve = yes; reject = no; });
  return { promise, resolve, reject };
}

async function flush() {
  for (let i = 0; i < 12; i += 1) await Promise.resolve();
}

function node() {
  const children = new Map();
  const classes = new Set();
  return {
    value: '', textContent: '', innerHTML: '', className: '', disabled: false,
    classList: {
      add: (...values) => values.forEach(value => classes.add(value)),
      remove: (...values) => values.forEach(value => classes.delete(value)),
      contains: value => classes.has(value),
      toggle: value => classes.has(value) ? classes.delete(value) : classes.add(value)
    },
    querySelector(selector) {
      if (!children.has(selector)) children.set(selector, node());
      return children.get(selector);
    },
    replaceChildren() { this.textContent = ''; this.innerHTML = ''; children.clear(); },
    querySelectorAll: () => [],
    addEventListener() {}, scrollIntoView() {}
  };
}

function harness({ initialStorage = [], activateInitialJob = true, configureStorage = () => {} } = {}) {
  const document = node();
  document.body = node();
  const storage = new Map(initialStorage);
  const timers = new Map();
  const rendered = [];
  let timerId = 0;
  const window = {
    location: { origin: 'https://agent.example.test' },
    sessionStorage: {
      getItem: key => storage.get(key) ?? null,
      setItem: (key, value) => storage.set(key, value),
      removeItem: key => storage.delete(key)
    },
    setTimeout(callback, delay) { const id = ++timerId; timers.set(id, { callback, delay }); return id; },
    clearTimeout: id => timers.delete(id),
    setInterval: () => ++timerId,
    clearInterval() {}, addEventListener() {}
  };
  configureStorage(window);
  const context = vm.createContext({
    document, window, CodingAgentSseEventContract: contract,
    fetch: () => new Promise(() => {}), // Startup health request remains inert.
    TextEncoder, TextDecoder, AbortController, Headers, URL, Uint8Array, performance, crypto: webcrypto
  });
  appScript.runInContext(context);
  // Legacy HTTP fixtures supply a deferred text() instead of a browser stream.
  // Adapt only those fixtures; explicit body (including null), native streams and
  // their cancellation/deadline tests pass through untouched. Production never
  // falls back to text(). Keep the old text method for exact-parent controls.
  const nativeReadResponseBody = context.readResponseBody;
  context.readResponseBody = (response, ...options) => {
    if (response && !('body' in response) && typeof response.text === 'function') {
      let consumed = false;
      const reader = {
        async read() {
          if (consumed) return { done: true };
          consumed = true;
          return { done: false, value: encoder.encode(await response.text()) };
        },
        cancel: async () => {}, releaseLock() {}
      };
      response.body = { getReader: () => reader };
    }
    return nativeReadResponseBody(response, ...options);
  };
  const nativeFetchJson = context.fetchJson;
  const nativeRenderResult = context.renderResult;
  context.renderResult = result => rendered.push(result);
  context.fetchJson = async () => { throw new Error('Unexpected status request'); };
  const evaluate = text => vm.runInContext(text, context);
  const activate = (jobId, cursor = 3) => {
    context.selectedJob = jobId;
    context.selectedCursor = cursor;
    evaluate(`running = true; currentJobId = selectedJob; lastEventSequence = selectedCursor;
      runStartedAt = Date.now(); writeTabState('coding-agent:active-job', selectedJob);
      elements.logText.textContent = 'replacement-log';`);
  };
  const replace = (jobId = newJob, cursor = 3) => { context.stopJobEvents(); activate(jobId, cursor); };
  const snapshot = () => ({
    running: evaluate('running'), jobId: evaluate('currentJobId'),
    generation: evaluate('eventStreamGeneration'), cursor: evaluate('lastEventSequence'),
    completing: evaluate('completingJob'), log: document.querySelector('#liveLogText').textContent,
    credential: evaluate('apiCredential'), activeJob: storage.get('coding-agent:active-job'),
    rendered: rendered.slice(), toast: document.querySelector('#toast').textContent
  });
  const fireDelay = delay => {
    const entry = [...timers].find(([, timer]) => timer.delay === delay);
    assert.ok(entry, `Expected an armed ${delay}ms timer`);
    timers.delete(entry[0]);
    entry[1].callback();
  };
  // Valid operator-issued production binding fixture; never a real signing key.
  document.querySelector('#sourceIdentityInput').value = 'fixture-tenant/repository-1';
  document.querySelector('#sourceBindingSignatureInput').value = 'v1=' + 'a'.repeat(64);
  document.querySelector('#approvalModeInput').value = 'CommitOnly';
  if (activateInitialJob) activate(oldJob);
  return { context, evaluate, activate, replace, snapshot, timers, storage, rendered, fireDelay, nativeFetchJson, nativeRenderResult, document };
}

function streamFixture(reads = []) {
  const stats = { acquired: 0, reads: 0, cancelled: 0, released: 0 };
  const reader = {
    read() { stats.reads += 1; return reads.shift() ?? Promise.resolve({ done: true }); },
    cancel() { stats.cancelled += 1; return Promise.resolve(); },
    releaseLock() { stats.released += 1; }
  };
  return { stats, stream: { getReader() { stats.acquired += 1; return reader; } } };
}

function response(stream, contentType = 'text/event-stream') {
  return { ok: true, body: stream, headers: new Headers({ 'content-type': contentType }) };
}

function frame(sequence = 8, eventType = 'test.event', jobId = oldJob) {
  return `event: progress\nid: ${sequence}\ndata: ${JSON.stringify({
    jobId, sequence, progress: { eventType, message: 'obsolete-progress' }
  })}\n\n`;
}

function chunk(text) { return { value: encoder.encode(text), done: false }; }
function jobSnapshot(jobId = oldJob, status = 'Running', result = null) {
  return { jobId, status, isTerminal: ['Succeeded', 'Failed', 'Cancelled'].includes(status),
    result, currentMessage: 'fixture-job-progress', failureReason: null };
}
function terminal(jobId = oldJob) {
  return jobSnapshot(jobId, 'Succeeded', { runId: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc', status: 'Succeeded' });
}

function submissionJob(jobId = newJob, parentJobId = null, conversationId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb') {
  return { ...jobSnapshot(jobId, 'Queued'), parentJobId,
    request: { task: 'test task', projectPath: 'fixture-project', conversationId,
      sourceIdentity: 'fixture-tenant/repository-1', requireHumanApproval: true, approvalMode: 'CommitOnly' } };
}

module.exports = { test, harness, deferred, flush, streamFixture, response, frame, chunk, terminal, jobSnapshot, submissionJob, oldJob, newJob, encoder };

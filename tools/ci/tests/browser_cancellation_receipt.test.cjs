const assert = require('node:assert/strict');
const { test, harness, deferred, flush, jobSnapshot, terminal, oldJob, newJob } = require('./browser_control_plane_harness.cjs');
const activeKey = 'coding-agent:active-job';
const lastKey = 'coding-agent:last-job';
const initialCredential = 'receipt-test-credential-not-sent-to-network';
const prefixes = {
  Accepted: '服务端已受理取消请求',
  ExactReplay: '服务端返回同一取消请求的历史回执',
  TerminalReplay: '服务端返回取消请求的现有状态'
};
const uncertainLog = '取消回执无法确认；请求可能已被处理。已保留 Job 恢复信息，请先重新连接查询状态，不会自动重复取消。';

function receiptJob(jobId = oldJob, status = 'Running') {
  return { ...jobSnapshot(jobId, status, status === 'Succeeded' ? terminal(jobId).result : null), cancellationRequested: true };
}

function receipt({ job = receiptJob(), disposition = 'Accepted', replayed = disposition === 'ExactReplay' ? 'true' : 'false',
  status = 200, raw, contentType = 'application/json' } = {}) {
  const headers = new Headers({ 'content-type': contentType });
  if (disposition !== null) headers.set('Cancellation-Disposition', disposition);
  if (replayed !== null) headers.set('Idempotency-Replayed', replayed);
  return { ok: status >= 200 && status < 300, status, headers,
    text: async () => raw === undefined ? JSON.stringify(job) : raw };
}

function receiptHarness() {
  const h = harness();
  const requests = [];
  const streams = [];
  h.context.consumeJobEvents = async (...args) => streams.push(args);
  h.context.startRunUi();
  h.context.beginJob({ jobId: oldJob });
  h.context.replaceApiCredential(initialCredential);
  h.context.fetchJson = h.nativeFetchJson;
  const serve = response => {
    h.context.fetch = async (url, options) => {
      assert.equal(Object.hasOwn(options, 'includeResponse'), false);
      assert.equal(Object.hasOwn(options, 'deferUnauthorized'), false);
      assert.equal(url, `/api/jobs/${oldJob}/cancel`);
      assert.equal(options.method, 'POST');
      assert.equal(options.headers.get('Authorization'), `Bearer ${h.evaluate('apiCredential')}`);
      requests.push(url);
      return response;
    };
  };
  const cancelDisabled = () => h.document.querySelector('#cancelButton').disabled;
  return { ...h, requests, streams, serve, cancelDisabled };
}

for (const disposition of ['Accepted', 'ExactReplay', 'TerminalReplay']) {
  for (const status of ['Queued', 'Running', 'AwaitingApproval', 'Succeeded', 'Failed', 'Cancelled', 'ApprovalIntegrating', 'Rejecting']) {
    test(`${disposition}/${status} receipt reports only acknowledged facts and preserves final-state recovery`, async () => {
      const h = receiptHarness();
      const job = receiptJob(oldJob, status);
      // The actual local manager can return TerminalReplay for a still-running Job.
      if (disposition === 'TerminalReplay') job.cancellationRequested = false;
      h.serve(receipt({ job, disposition }));
      await h.context.cancelCurrentJob();
      const suffix = job.isTerminal
        ? `Job 当前快照已终止（${status}），此回执不代表本次取消执行了回滚。`
        : 'Job 尚未终止，停止与回滚结果需等待最终状态确认。';
      assert.equal(h.snapshot().log, `${prefixes[disposition]}；${suffix}`);
      assert.equal(h.snapshot().toast, '');
      assert.equal(h.evaluate('running'), true, 'mutation receipts do not complete the read-side lifecycle');
      assert.equal(h.storage.get(activeKey), oldJob);
      assert.equal(h.storage.get(lastKey), oldJob);
      assert.equal(h.rendered.length, 0);
      assert.equal(h.cancelDisabled(), true);
      await h.context.cancelCurrentJob();
      assert.equal(h.requests.length, 1, 'no duplicate POST or automatic GET/stream change');
      assert.equal(h.streams.length, 1);
    });
  }
}

const invalid = [
  ['missing disposition', { disposition: null }],
  ['empty disposition', { disposition: '' }],
  ['unknown disposition', { disposition: 'FutureDisposition' }],
  ['NotFound cannot be a 200 receipt', { disposition: 'NotFound' }],
  ['noncanonical disposition', { disposition: 'accepted' }],
  ['combined dispositions', { disposition: 'Accepted, Accepted' }],
  ['missing replay flag', { replayed: null }],
  ['empty replay flag', { replayed: '' }],
  ['numeric replay flag', { replayed: '0' }],
  ['noncanonical replay flag', { replayed: 'False' }],
  ['combined replay flags', { replayed: 'false, false' }],
  ['Accepted cannot be exact replay', { replayed: 'true' }],
  ['ExactReplay needs true flag', { disposition: 'ExactReplay', replayed: 'false' }],
  ['TerminalReplay is not exact replay', { disposition: 'TerminalReplay', replayed: 'true' }],
  ['unexpected created status', { status: 201 }],
  ['unexpected accepted status', { status: 202 }],
  ['unexpected empty status', { status: 204 }],
  ['empty body', { raw: '' }],
  ['broken JSON', { raw: '{' }],
  ['HTML success', { raw: '<html>proxy error</html>', contentType: 'text/html' }],
  ['null body', { job: null }],
  ['array body', { job: [] }],
  ['foreign running Job', { job: receiptJob(newJob) }],
  ['foreign terminal Job', { job: receiptJob(newJob, 'Succeeded') }],
  ['unknown Job state', { job: receiptJob(oldJob, 'FutureRunning') }],
  ['false terminal type', { job: { ...receiptJob(), isTerminal: 'false' } }],
  ['invalid result header', { job: { ...receiptJob(oldJob, 'Succeeded'), result: {} } }],
  ['missing cancellation flag', { job: jobSnapshot() }],
  ['nonboolean cancellation flag', { job: { ...receiptJob(), cancellationRequested: 'true' } }]
];

for (const phase of ['headers', 'body']) {
  for (const [name, options] of invalid) {
    test(`unverifiable ${name} (${phase}) receipt preserves uncertainty and suppresses another mutation`, async () => {
      const h = receiptHarness();
      const pending = deferred();
      const response = receipt(options);
      const initialLog = h.snapshot().log;
      h.serve(phase === 'headers' ? pending.promise : { ...response, text: () => pending.promise });
      const cancelling = h.context.cancelCurrentJob();
      const owner = h.evaluate('jobCancellation');
      await flush();
      assert.equal(h.cancelDisabled(), true);
      assert.equal(h.snapshot().log, initialLog);
      pending.resolve(phase === 'headers' ? response : await response.text());
      await cancelling;
      assert.equal(h.snapshot().log, uncertainLog);
      assert.match(h.snapshot().toast, /取消回执/);
      assert.equal(h.evaluate('jobCancellation'), owner);
      assert.equal(h.cancelDisabled(), true);
      assert.equal(h.evaluate('running'), true);
      assert.equal(h.evaluate('apiCredential'), initialCredential);
      assert.equal(h.storage.get(activeKey), oldJob);
      assert.equal(h.storage.get(lastKey), oldJob);
      assert.equal(h.rendered.length, 0);
      assert.equal(h.streams.length, 1);
      await h.context.cancelCurrentJob();
      assert.equal(h.requests.length, 1);
    });
  }
}

for (const phase of ['headers', 'body']) {
  for (const transition of ['finished', 'new-job', 'same-job', 'credential']) {
    test(`obsolete malformed ${phase} receipt has no effects after ${transition}`, async () => {
      const h = receiptHarness();
      const pending = deferred();
      const response = receipt({ raw: '{', disposition: null });
      h.serve(phase === 'headers' ? pending.promise : { ...response, text: () => pending.promise });
      const cancelling = h.context.cancelCurrentJob();
      await flush();
      if (transition === 'finished') h.context.stopRunUi(true);
      else if (transition === 'credential') h.context.replaceApiCredential('replacement-test-credential');
      else { h.context.startRunUi(); h.context.beginJob({ jobId: transition === 'same-job' ? oldJob : newJob }); }
      const before = { ...h.snapshot(), storage: [...h.storage], disabled: h.cancelDisabled(), owner: h.evaluate('jobCancellation') };
      pending.resolve(phase === 'headers' ? response : await response.text());
      await assert.doesNotReject(cancelling);
      assert.deepEqual({ ...h.snapshot(), storage: [...h.storage], disabled: h.cancelDisabled(), owner: h.evaluate('jobCancellation') }, before);
    });
  }
}

test('credential replacement permits explicit recovery after an uncertain receipt without auto-posting', async () => {
  const h = receiptHarness();
  h.serve(receipt({ disposition: null }));
  await h.context.cancelCurrentJob();
  assert.equal(h.cancelDisabled(), true);
  h.context.replaceApiCredential('replacement-test-credential');
  assert.equal(h.cancelDisabled(), false);
  assert.equal(h.requests.length, 1);
  h.serve(receipt());
  await h.context.cancelCurrentJob();
  assert.equal(h.requests.length, 2);
  assert.match(h.snapshot().log, /^服务端已受理/);
});

for (const action of ['stop', 'reconnect']) {
  test(`same-Job stream ${action} retains uncertain receipt ownership`, async () => {
    const h = receiptHarness();
    const pending = deferred();
    h.serve(pending.promise);
    const cancelling = h.context.cancelCurrentJob();
    await flush();
    if (action === 'stop') h.context.stopJobEvents();
    else h.context.connectJobEvents(oldJob, 4);
    pending.resolve(receipt({ disposition: null }));
    await cancelling;
    assert.equal(h.snapshot().log, uncertainLog);
    await h.context.cancelCurrentJob();
    assert.equal(h.requests.length, 1);
    assert.equal(h.cancelDisabled(), true);
  });
}

for (const includeResponse of [false, true]) {
  test(`fetchJson metadata opt-in is local and preserves its existing default (${includeResponse})`, async () => {
    const h = receiptHarness();
    const response = receipt();
    h.serve(response);
    const result = await h.context.fetchJson(`/api/jobs/${oldJob}/cancel`, { method: 'POST', includeResponse });
    if (includeResponse) {
      assert.equal(result.response, response);
      assert.equal(result.body.jobId, oldJob);
      assert.equal(result.response.headers.get('Cancellation-Disposition'), 'Accepted');
    } else { assert.equal(result.jobId, oldJob); assert.equal(Object.hasOwn(result, 'response'), false); }
  });
}

test('current replayed missing-Job response remains HTTP404, not a successful cancellation receipt', async () => {
  const h = receiptHarness();
  h.serve(receipt({ status: 404, job: { detail: 'fixture missing Job' }, disposition: 'ExactReplay' }));
  await h.context.cancelCurrentJob();
  assert.equal(h.snapshot().toast, 'fixture missing Job');
  assert.equal(h.evaluate('jobCancellation'), null);
  assert.equal(h.cancelDisabled(), false);
  assert.equal(h.storage.get(activeKey), oldJob);
});

const assert = require('node:assert/strict');
const { test, harness, deferred, flush, oldJob, newJob, jobSnapshot } = require('./browser_control_plane_harness.cjs');
const successLog = '服务端已受理取消请求；Job 尚未终止，停止与回滚结果需等待最终状态确认。';
const unauthorizedLog = '取消请求未获认证；后台 Job 未取消。重新连接凭据后可再次取消。';
const initialCredential = 'initial-test-credential-not-sent-to-network';
const replacementCredential = 'replacement-test-credential-not-sent-to-network';

function jsonResponse(status, body) {
  return { ok: status >= 200 && status < 300, status,
    headers: new Headers({ 'content-type': 'application/json', 'Cancellation-Disposition': 'Accepted', 'Idempotency-Replayed': 'false' }),
    text: async () => JSON.stringify(body) };
}

function cancellationHarness() {
  const h = harness();
  const streams = [];
  const requests = [];
  const queued = [];
  h.context.consumeJobEvents = async (...args) => { streams.push(args); };
  h.context.startRunUi();
  h.context.beginJob({ jobId: oldJob });
  h.context.replaceApiCredential(initialCredential);
  h.context.fetchJson = h.nativeFetchJson;
  h.context.fetch = async (url, options) => {
    assert.equal(Object.hasOwn(options, 'deferUnauthorized'), false);
    requests.push({ url, method: options.method || 'GET' });
    if (url === '/api/models') return jsonResponse(200, { selectedModelAvailable: true, selectedModelId: 'fixture' });
    assert.ok(url.endsWith('/cancel'));
    assert.equal(options.method, 'POST');
    const next = queued.shift();
    assert.ok(next, 'unexpected duplicate or automatic cancellation request');
    return next(url);
  };
  const queue = (outcome = 200, phase = 'body') => {
    const pending = deferred();
    const status = typeof outcome === 'number' ? outcome : 200;
    let requestedJobId;
    queued.push(url => {
      requestedJobId = url.split('/')[3];
      return phase === 'headers'
        ? pending.promise : { ...jsonResponse(status, {}), text: () => pending.promise };
    });
    return () => {
      if (outcome === 'network') pending.reject(new Error('fixture transport failure'));
      else {
        const body = status === 200 ? { ...jobSnapshot(requestedJobId), cancellationRequested: true } : { detail: `fixture HTTP ${status}` };
        pending.resolve(phase === 'headers' ? jsonResponse(status, body) : JSON.stringify(body));
      }
    };
  };
  const cancelDisabled = () => h.document.querySelector('#cancelButton').disabled;
  const snapshot = () => ({ ...h.snapshot(), cancelDisabled: cancelDisabled(), auth: h.evaluate('authState'),
    status: h.document.querySelector('#sideStatus').textContent,
    detail: h.document.querySelector('#sideStatusText').textContent,
    storage: [...h.storage].sort(), streams: streams.slice() });
  return { ...h, queue, requests, streams, cancelDisabled, snapshot };
}

for (const phase of ['headers', 'body']) {
  for (const transition of ['finished', 'submitting', 'new-job', 'same-job-rebound']) {
    for (const outcome of [200, 401, 503, 'network']) {
      test(`obsolete cancel (${phase}, ${outcome}) cannot modify ${transition} lifecycle`, async () => {
        const h = cancellationHarness();
        const settle = h.queue(outcome, phase);
        const cancelling = h.context.cancelCurrentJob();
        await flush();
        assert.equal(h.requests.length, 1);
        h.context.stopRunUi(true);
        if (transition !== 'finished') h.context.startRunUi();
        if (transition === 'new-job') h.context.beginJob({ jobId: newJob });
        if (transition === 'same-job-rebound') h.context.beginJob({ jobId: oldJob });
        const before = h.snapshot();
        settle();
        await cancelling;
        assert.deepEqual(h.snapshot(), before);
        assert.equal(h.requests.length, 1, 'obsolete receipts must not send fallback mutations');
      });
    }
  }
}

for (const action of ['connect', 'clear']) {
  for (const outcome of [200, 401, 503, 'network']) {
    test(`${action} credential revokes pending cancel (${outcome}) without late UI/auth effects`, async () => {
      const h = cancellationHarness();
      const settle = h.queue(outcome);
      const cancelling = h.context.cancelCurrentJob();
      await flush();
      if (action === 'connect') {
        h.document.querySelector('#apiKeyInput').value = replacementCredential;
        await h.context.connectApiCredential();
      } else {
        // Wait for discovery itself, not a fixed count of text()-specific ticks.
        const loadModelCatalog = h.context.loadModelCatalog;
        let discovery;
        h.context.loadModelCatalog = (...args) => (discovery = loadModelCatalog(...args));
        h.context.clearApiCredential();
        await discovery;
        await flush();
      }
      assert.equal(h.cancelDisabled(), false, 'new credentials must not inherit a permanently disabled cancel button');
      const before = h.snapshot();
      settle();
      await cancelling;
      assert.deepEqual(h.snapshot(), before);
      assert.equal(h.evaluate('apiCredential'), action === 'connect' ? replacementCredential : '');
      assert.equal(h.requests.length, 2);
    });
  }
}

for (const outcome of [200, 401, 503, 'network']) {
  test(`obsolete cancel (${outcome}) cannot release a replacement cancellation request`, async () => {
    const h = cancellationHarness();
    const settleOld = h.queue(outcome);
    const oldRequest = h.context.cancelCurrentJob();
    await flush();
    h.context.stopRunUi(true);
    h.context.startRunUi();
    h.context.beginJob({ jobId: newJob });
    const settleNew = h.queue(200);
    const newRequest = h.context.cancelCurrentJob();
    await flush();
    assert.equal(h.requests.length, 2);
    const before = h.snapshot();
    settleOld();
    await oldRequest;
    assert.deepEqual(h.snapshot(), before);
    await h.context.cancelCurrentJob();
    assert.equal(h.requests.length, 2, 'replacement in-flight request still owns the mutation guard');
    settleNew();
    await newRequest;
    assert.equal(h.evaluate('currentJobId'), newJob);
    assert.equal(h.snapshot().log, successLog);
    assert.equal(h.cancelDisabled(), true);
    assert.equal(h.requests[1].url, `/api/jobs/${newJob}/cancel`);
  });
}

for (const outcome of [200, 401, 409, 503, 'network']) {
  test(`current cancel (${outcome}) preserves acknowledgement, authentication and explicit retry semantics`, async () => {
    const h = cancellationHarness();
    // A transport rejection before headers is distinct from an incomplete body.
    const settle = h.queue(outcome, outcome === 'network' ? 'headers' : 'body');
    const cancelling = h.context.cancelCurrentJob();
    await flush();
    assert.equal(h.cancelDisabled(), true);
    settle();
    await cancelling;
    assert.equal(h.evaluate('running'), true, 'a cancellation response is not authoritative Job completion');
    assert.equal(h.storage.get('coding-agent:active-job'), oldJob);
    assert.equal(h.requests.length, 1);
    if (outcome === 200) {
      assert.equal(h.snapshot().log, successLog);
      assert.equal(h.cancelDisabled(), true);
      assert.equal(h.evaluate('apiCredential'), initialCredential);
    } else {
      assert.equal(h.cancelDisabled(), false);
      if (outcome === 401) {
        assert.equal(h.evaluate('apiCredential'), '');
        assert.equal(h.evaluate('authState'), 'required');
        assert.equal(h.snapshot().log, unauthorizedLog);
        h.context.replaceApiCredential(replacementCredential);
      } else {
        assert.equal(h.evaluate('apiCredential'), initialCredential);
        assert.equal(h.snapshot().toast, outcome === 'network' ? 'fixture transport failure' : `fixture HTTP ${outcome}`);
      }
      const settleRetry = h.queue(200);
      const retry = h.context.cancelCurrentJob();
      assert.equal(h.requests.length, 2);
      settleRetry();
      await retry;
      assert.equal(h.snapshot().log, successLog);
      assert.equal(h.cancelDisabled(), true);
    }
  });
}

for (const action of ['stop', 'reconnect']) {
  for (const outcome of [200, 401]) {
    test(`same-Job stream ${action} does not discard a current cancel (${outcome}) receipt`, async () => {
      const h = cancellationHarness();
      const settle = h.queue(outcome);
      const cancelling = h.context.cancelCurrentJob();
      await flush();
      const previousGeneration = h.evaluate('eventStreamGeneration');
      if (action === 'stop') h.context.stopJobEvents();
      else h.context.connectJobEvents(oldJob, 4);
      assert.ok(h.evaluate('eventStreamGeneration') > previousGeneration);
      assert.equal(h.cancelDisabled(), true);
      settle();
      await cancelling;
      assert.equal(h.snapshot().log, outcome === 200 ? successLog : unauthorizedLog);
      assert.equal(h.cancelDisabled(), outcome === 200);
      assert.equal(h.evaluate('apiCredential'), outcome === 200 ? initialCredential : '');
    });
  }
}

for (const state of ['in-flight', 'acknowledged']) {
  test(`duplicate programmatic cancellation is suppressed while ${state}`, async () => {
    const h = cancellationHarness();
    const settle = h.queue(200);
    const cancelling = h.context.cancelCurrentJob();
    if (state === 'acknowledged') { settle(); await cancelling; }
    await h.context.cancelCurrentJob();
    assert.equal(h.requests.length, 1);
    if (state === 'in-flight') { settle(); await cancelling; }
    assert.equal(h.cancelDisabled(), true);
  });
}

for (const outcome of [200, 401, 503, 'network']) {
  test(`new-credential cancellation of the same Job survives obsolete receipt (${outcome})`, async () => {
    const h = cancellationHarness();
    const settleOld = h.queue(outcome);
    const oldRequest = h.context.cancelCurrentJob();
    await flush();
    h.document.querySelector('#apiKeyInput').value = replacementCredential;
    await h.context.connectApiCredential();
    const settleNew = h.queue(200);
    const newRequest = h.context.cancelCurrentJob();
    await flush();
    assert.equal(h.requests.filter(request => request.url.endsWith('/cancel')).length, 2);
    const before = h.snapshot();
    settleOld();
    await oldRequest;
    assert.deepEqual(h.snapshot(), before);
    await h.context.cancelCurrentJob();
    assert.equal(h.requests.filter(request => request.url.endsWith('/cancel')).length, 2);
    settleNew();
    await newRequest;
    assert.equal(h.snapshot().log, successLog);
    assert.equal(h.evaluate('apiCredential'), replacementCredential);
    assert.equal(h.cancelDisabled(), true);
  });
}

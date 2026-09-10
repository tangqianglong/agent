const assert = require('node:assert/strict');
const { test, harness, deferred, flush, oldJob, newJob, jobSnapshot } = require('./browser_control_plane_harness.cjs');
const activeKey = 'coding-agent:active-job';
const lastKey = 'coding-agent:last-job';
const thirdJob = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb';

function job(jobId = oldJob, isTerminal = true, runId = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc') {
  return { ...jobSnapshot(jobId, isTerminal ? 'Succeeded' : 'Running',
    isTerminal ? { runId, status: 'Succeeded' } : null), currentMessage: 'old-job-progress' };
}

function jsonResponse(status, body) {
  return { ok: status >= 200 && status < 300, status,
    headers: new Headers({ 'content-type': 'application/json' }),
    text: async () => typeof body === 'string' ? body : JSON.stringify(body) };
}

function recoveryHarness(origin = 'active') {
  const h = harness();
  const streams = [];
  h.evaluate('running = false; currentJobId = null; currentResult = null;');
  h.storage.clear();
  h.storage.set(origin === 'active' ? activeKey : lastKey, oldJob);
  if (origin === 'active') h.storage.set(lastKey, thirdJob);
  h.context.fetchJson = h.nativeFetchJson;
  h.context.replaceApiCredential('initial-test-credential-not-sent-to-network');
  h.context.consumeJobEvents = async (...args) => { streams.push(args); };
  const snapshot = () => ({
    ...h.snapshot(), result: h.evaluate('currentResult'), auth: h.evaluate('authState'),
    side: h.document.querySelector('#sideStatus').textContent,
    detail: h.document.querySelector('#sideStatusText').textContent,
    storage: [...h.storage].sort(), streams: streams.slice()
  });
  return { ...h, streams, snapshot };
}

for (const origin of ['active', 'last']) {
  for (const phase of ['submitting', 'assigned', 'finished']) {
    for (const outcome of ['running', 'terminal', 401, 404, 503]) {
      test(`obsolete ${origin} restoration cannot take over a ${phase} user run (${outcome})`, async () => {
        const h = recoveryHarness(origin);
        const pending = deferred();
        const requests = [];
        h.context.fetch = async (url, options) => {
          assert.equal(Object.hasOwn(options, 'deferUnauthorized'), false);
          requests.push(url);
          if (requests.length > 1) return jsonResponse(200, job(thirdJob));
          return { ...jsonResponse(typeof outcome === 'number' ? outcome : 200, {}), text: () => pending.promise };
        };
        const restoring = h.context.restoreTabState();
        await flush();
        assert.equal(requests.length, 1);
        h.context.startRunUi();
        if (phase !== 'submitting') h.context.beginJob(job(newJob, false));
        if (phase === 'finished') h.context.stopRunUi(true);
        const before = h.snapshot();
        pending.resolve(JSON.stringify(typeof outcome === 'number' ? { detail: 'obsolete failure' } : job(oldJob, outcome === 'terminal')));
        assert.equal(await restoring, false);
        assert.deepEqual(h.snapshot(), before);
        assert.equal(requests.length, 1, 'obsolete failures must not launch fallback restoration');
      });
    }
  }
}

for (const origin of ['active', 'last']) {
  for (const outcome of ['running', 'terminal', 401, 404]) {
    test(`credential replacement revokes idle ${origin} restoration (${outcome})`, async () => {
      const h = recoveryHarness(origin);
      const pending = deferred();
      h.context.fetch = async () => ({ ...jsonResponse(typeof outcome === 'number' ? outcome : 200, {}), text: () => pending.promise });
      const restoring = h.context.restoreTabState();
      await flush();
      h.context.replaceApiCredential('replacement-test-credential-never-sent');
      const before = h.snapshot();
      pending.resolve(JSON.stringify(typeof outcome === 'number' ? {} : job(oldJob, outcome === 'terminal')));
      assert.equal(await restoring, false);
      assert.deepEqual(h.snapshot(), before);
    });
  }
}

for (const origin of ['active', 'last']) {
  for (const outcome of ['terminal', 401, 404]) {
    test(`newer ${origin} recovery owns the result even when both finish idle (${outcome})`, async () => {
      const h = recoveryHarness(origin);
      const first = deferred();
      let requests = 0;
      h.context.fetch = async () => (++requests === 1
        ? { ...jsonResponse(typeof outcome === 'number' ? outcome : 200, {}), text: () => first.promise }
        : jsonResponse(200, job(oldJob, true, 'dddddddd-dddd-4ddd-8ddd-dddddddddddd')));
      const oldRestore = h.context.restoreTabState();
      await flush();
      assert.equal(await h.context.restoreTabState(), true);
      assert.equal(h.evaluate('currentResult.runId'), 'dddddddd-dddd-4ddd-8ddd-dddddddddddd');
      const before = h.snapshot();
      first.resolve(JSON.stringify(typeof outcome === 'number' ? {} : job()));
      assert.equal(await oldRestore, false);
      assert.deepEqual(h.snapshot(), before);
      assert.equal(requests, 2);
    });
  }
}

for (const origin of ['active', 'last']) {
  test(`stream stop revokes otherwise-idle ${origin} recovery`, async () => {
    const h = recoveryHarness(origin);
    const pending = deferred();
    h.context.fetch = () => pending.promise;
    const restoring = h.context.restoreTabState();
    h.context.stopJobEvents();
    const before = h.snapshot();
    pending.resolve(jsonResponse(200, job()));
    assert.equal(await restoring, false);
    assert.deepEqual(h.snapshot(), before);
  });

  test(`already-running console does not initiate ${origin} recovery`, async () => {
    const h = recoveryHarness(origin);
    h.context.startRunUi();
    let calls = 0;
    h.context.fetch = async () => { calls += 1; return jsonResponse(200, job()); };
    const before = h.snapshot();
    assert.equal(await h.context.restoreTabState(), false);
    assert.deepEqual(h.snapshot(), before);
    assert.equal(calls, 0);
  });
}

test('current active running recovery attaches once and retains authoritative job identity', async () => {
  const h = recoveryHarness();
  h.context.fetch = async () => jsonResponse(200, job(oldJob, false));
  assert.equal(await h.context.restoreTabState(), true);
  assert.equal(h.evaluate('running'), true);
  assert.equal(h.evaluate('currentJobId'), oldJob);
  assert.equal(h.storage.get(activeKey), oldJob);
  assert.equal(h.storage.get(lastKey), oldJob);
  assert.equal(h.streams.length, 1);
  assert.equal(h.streams[0][0], oldJob);
  assert.equal(h.evaluate('lastEventSequence'), 0);
});

for (const origin of ['active', 'last']) {
  test(`current terminal ${origin} recovery still renders history without starting events`, async () => {
    const h = recoveryHarness(origin);
    h.context.fetch = async () => jsonResponse(200, job());
    assert.equal(await h.context.restoreTabState(), true);
    assert.equal(h.evaluate('running'), false);
    assert.equal(h.evaluate('currentResult.runId'), 'cccccccc-cccc-4ccc-8ccc-cccccccccccc');
    assert.equal(h.evaluate('currentJobId'), oldJob);
    assert.equal(h.streams.length, 0);
    assert.equal(h.storage.has(activeKey), false);
  });

  test(`current ${origin} 401 remains fail-closed without purging recoverable job state`, async () => {
    const h = recoveryHarness(origin);
    h.context.fetch = async () => jsonResponse(401, { detail: 'expired' });
    assert.equal(await h.context.restoreTabState(), false);
    assert.equal(h.evaluate('apiCredential'), '');
    assert.equal(h.evaluate('authState'), 'required');
    assert.equal(h.storage.get(origin === 'active' ? activeKey : lastKey), oldJob);
    assert.equal(h.rendered.length, 0);
    assert.equal(h.streams.length, 0);
  });
}

test('current missing active job may fall back to the remembered last job', async () => {
  const h = recoveryHarness();
  const urls = [];
  h.context.fetch = async url => {
    urls.push(url);
    return url.endsWith(oldJob) ? jsonResponse(404, {}) : jsonResponse(200, job(thirdJob, true, 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee'));
  };
  assert.equal(await h.context.restoreTabState(), true);
  assert.deepEqual(urls, [`/api/jobs/${oldJob}`, `/api/jobs/${thirdJob}`]);
  assert.equal(h.storage.has(activeKey), false);
  assert.equal(h.evaluate('currentJobId'), thirdJob);
  assert.equal(h.evaluate('currentResult.runId'), 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee');
});

test('initialization cannot restore over a user run started while health/model requests were pending', async () => {
  const h = recoveryHarness();
  const health = deferred();
  h.context.checkHealth = () => health.promise;
  h.context.loadModelCatalog = async () => true;
  let jobs = 0;
  h.context.fetch = async () => { jobs += 1; return jsonResponse(200, job()); };
  const initialized = h.context.initializeControlPlane();
  h.context.startRunUi();
  h.context.beginJob(job(newJob, false));
  const before = h.snapshot();
  health.resolve();
  await initialized;
  assert.deepEqual(h.snapshot(), before);
  assert.equal(jobs, 0);
});

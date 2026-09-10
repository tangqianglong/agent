const assert = require('node:assert/strict');
const { test, harness, deferred, flush, oldJob, newJob, jobSnapshot, submissionJob } = require('./browser_control_plane_harness.cjs');
const activeKey = 'coding-agent:active-job';
const lastKey = 'coding-agent:last-job';

function jsonResponse(status, body) {
  return { ok: status >= 200 && status < 300, status,
    headers: new Headers({ 'content-type': 'application/json', 'Idempotency-Replayed': 'false' }),
    text: async () => JSON.stringify(body) };
}

function submissionHarness(operation = 'create', phase = 'headers') {
  const h = harness();
  h.context.stopRunUi(true);
  h.storage.clear();
  h.storage.set(lastKey, oldJob);
  h.context.replaceApiCredential('original-test-credential-not-sent-to-network');
  h.context.fetchJson = h.nativeFetchJson;
  h.evaluate(`elements.task.value = 'test task'; elements.projectPath.value = 'fixture-project';
    elements.parallelism.value = '1'; elements.candidateCount.value = '1';`);
  const streams = [];
  const requests = [];
  const pending = deferred();
  const endpoint = operation === 'retry' ? `/api/jobs/${oldJob}/retry` : '/api/jobs';
  h.context.consumeJobEvents = async (...args) => { streams.push(args); };
  h.context.fetch = async (url, options) => {
    assert.equal(Object.hasOwn(options, 'deferUnauthorized'), false);
    requests.push({ url, method: options.method || 'GET' });
    if (url === endpoint) {
      if (phase === 'headers') return pending.promise;
      return { ...jsonResponse(202, {}), text: () => pending.promise };
    }
    if (url === '/api/models') return jsonResponse(200, { selectedModelAvailable: true, selectedModelId: 'fixture' });
    if (url.endsWith('/cancel')) return {
      ...jsonResponse(200, { ...jobSnapshot(newJob), cancellationRequested: true }),
      headers: new Headers({ 'content-type': 'application/json', 'Cancellation-Disposition': 'Accepted', 'Idempotency-Replayed': 'false' })
    };
    throw new Error(`Unexpected request ${url}`);
  };
  const start = () => operation === 'retry'
    ? h.context.retryLastJob() : h.context.runAgent({ preventDefault() {} });
  const settle = (status = 202, body = submissionJob(newJob, operation === 'retry' ? oldJob : null)) => {
    assert.ok(phase === 'headers' || status === 202);
    pending.resolve(phase === 'headers' ? jsonResponse(status, body) : JSON.stringify(body));
  };
  const cancelDisabled = () => h.document.querySelector('#cancelButton').disabled;
  return { ...h, streams, requests, endpoint, start, settle, cancelDisabled };
}

for (const operation of ['create', 'retry']) {
  for (const phase of ['headers', 'body']) {
    test(`pending ${operation} (${phase}) cannot cancel historical Job; accepted Job can be cancelled`, async () => {
      const h = submissionHarness(operation, phase);
      const submitting = h.start();
      await flush();
      assert.deepEqual(h.requests, [{ url: h.endpoint, method: 'POST' }]);
      await h.context.cancelCurrentJob();
      assert.equal(h.requests.length, 1, 'no cancellation request before server-assigned Job identity');
      assert.equal(h.cancelDisabled(), true);
      assert.equal(h.storage.get(lastKey), oldJob, 'pending intent must not erase retry history');
      assert.equal(h.streams.length, 0);
      h.settle();
      await submitting;
      assert.equal(h.evaluate('currentJobId'), newJob);
      assert.equal(h.storage.get(activeKey), newJob);
      assert.equal(h.storage.get(lastKey), newJob);
      assert.equal(h.cancelDisabled(), false);
      assert.equal(h.streams.length, 1);
      assert.equal(h.streams[0][0], newJob);
      await h.context.cancelCurrentJob();
      assert.deepEqual(h.requests.at(-1), { url: `/api/jobs/${newJob}/cancel`, method: 'POST' });
      assert.equal(h.cancelDisabled(), true);
    });

    for (const action of ['connect', 'clear']) {
      test(`${action} credential during pending ${operation} (${phase}) cannot reconnect historical Job`, async () => {
        const h = submissionHarness(operation, phase);
        const submitting = h.start();
        await flush();
        if (action === 'connect') {
          h.document.querySelector('#apiKeyInput').value = 'replacement-test-credential-never-sent-to-network';
          await h.context.connectApiCredential();
        } else {
          h.context.clearApiCredential();
          await flush();
        }
        assert.deepEqual(h.requests, [{ url: h.endpoint, method: 'POST' }, { url: '/api/models', method: 'GET' }]);
        assert.equal(h.streams.length, 0, 'credential callbacks must not attach the previous Job');
        assert.equal(h.evaluate('running'), true);
        assert.equal(h.cancelDisabled(), true);
        h.settle();
        await submitting;
        assert.equal(h.streams.length, 1);
        assert.equal(h.streams[0][0], newJob);
        assert.equal(h.cancelDisabled(), false);
      });
    }

    test(`pending ${operation} (${phase}) rejects direct history reconnect without changing its cursor`, async () => {
      const h = submissionHarness(operation, phase);
      const submitting = h.start();
      await flush();
      const before = h.snapshot();
      h.context.connectJobEvents(oldJob, 800);
      assert.deepEqual(h.snapshot(), before);
      assert.equal(h.streams.length, 0);
      assert.equal(h.context.isCurrentJobEventStream(oldJob, h.evaluate('eventStreamGeneration')), false);
      h.settle();
      await submitting;
      assert.equal(h.context.isCurrentJobEventStream(newJob, h.evaluate('eventStreamGeneration')), true);
    });

    test(`pending ${operation} (${phase}) revokes prior event ownership before waiting for acceptance`, async () => {
      const h = submissionHarness(operation, phase);
      const controller = new AbortController();
      h.context.priorController = controller;
      h.evaluate('eventStreamAbortController = priorController; completingJob = { jobId: currentJobId };');
      const previousGeneration = h.evaluate('eventStreamGeneration');
      const submitting = h.start();
      assert.equal(controller.signal.aborted, true);
      assert.ok(h.evaluate('eventStreamGeneration') > previousGeneration);
      assert.equal(h.evaluate('completingJob'), null);
      assert.equal(h.context.isCurrentJobEventStream(oldJob, previousGeneration), false);
      h.settle();
      await submitting;
      assert.equal(h.streams.length, 1);
      assert.equal(h.streams[0][0], newJob);
    });
  }

  for (const status of [401, 409, 503]) {
    test(`${operation} HTTP${status} preserves history and permits only confirmed rejection to retry`, async () => {
      const h = submissionHarness(operation);
      const submitting = h.start();
      await flush();
      h.settle(status, { detail: 'request rejected' });
      await submitting;
      if (status !== 401) {
        //409cannot justify key rotation, and503may follow an accepted mutation.
        assert.equal(h.evaluate('running'), true);
        assert.equal(h.evaluate('jobAssignmentPending'), true);
        assert.equal(h.evaluate('currentJobId'), oldJob);
        assert.equal(h.storage.get(lastKey), oldJob);
        assert.equal(h.storage.has(activeKey), false);
        assert.equal(h.streams.length, 0);
        assert.equal(h.requests.length, 1);
        assert.equal(JSON.parse(h.storage.get('coding-agent:submission-journal')).phase, 'pending');
        h.context.replaceApiCredential('retry-test-credential-not-sent-to-network');
        await h.context.retryLastJob();
        assert.equal(h.requests.length, 1);
        assert.equal(h.streams.length, 0);
        return;
      }
      assert.equal(h.evaluate('running'), false);
      assert.equal(h.evaluate('currentJobId'), oldJob);
      assert.equal(h.storage.get(lastKey), oldJob);
      assert.equal(h.storage.has(activeKey), false);
      assert.equal(h.streams.length, 0);
      assert.equal(h.requests.length, 1);
      const expectedCredential = status === 401 ? '' : 'original-test-credential-not-sent-to-network';
      assert.equal(h.evaluate('apiCredential'), expectedCredential);
      if (status === 401) assert.equal(h.evaluate('authState'), 'required');
      h.context.replaceApiCredential('retry-test-credential-not-sent-to-network');
      h.context.fetch = async (url, options) => {
        assert.equal(url, `/api/jobs/${oldJob}/retry`);
        assert.equal(options.method, 'POST');
        return jsonResponse(202, submissionJob(newJob, oldJob));
      };
      await h.context.retryLastJob();
      assert.equal(h.evaluate('running'), true);
      assert.equal(h.evaluate('currentJobId'), newJob);
      assert.equal(h.cancelDisabled(), false);
      assert.equal(h.streams.length, 1);
    });
  }
}

test('first-ever create has no cancellation target until acceptance', async () => {
  const h = submissionHarness();
  h.evaluate('currentJobId = null;');
  h.storage.clear();
  const submitting = h.start();
  await h.context.cancelCurrentJob();
  assert.equal(h.requests.length, 1);
  assert.equal(h.cancelDisabled(), true);
  h.settle();
  await submitting;
  assert.equal(h.evaluate('currentJobId'), newJob);
  assert.equal(h.cancelDisabled(), false);
});

test('accepted active Job still reconnects and cancels after credential replacement', async () => {
  const h = submissionHarness();
  const submitting = h.start();
  h.settle();
  await submitting;
  h.document.querySelector('#apiKeyInput').value = 'replacement-test-credential-never-sent-to-network';
  await h.context.connectApiCredential();
  assert.deepEqual(h.streams.map(args => args[0]), [newJob, newJob]);
  await h.context.cancelCurrentJob();
  assert.equal(h.requests.at(-1).url, `/api/jobs/${newJob}/cancel`);
});

test('pending request still completes normally after duplicate create and retry are ignored', async () => {
  const h = submissionHarness();
  const submitting = h.start();
  await h.context.runAgent({ preventDefault() {} });
  await h.context.retryLastJob();
  assert.equal(h.requests.length, 1);
  h.settle(202, submissionJob());
  await submitting;
  assert.equal(h.document.querySelector('#conversationIdInput').value, 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb');
  assert.equal(h.storage.get('coding-agent:conversation-id'), 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb');
  assert.equal(h.streams.length, 1);
});

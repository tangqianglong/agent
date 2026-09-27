const assert = require('node:assert/strict');
const { test, harness, deferred, flush, jobSnapshot, submissionJob, oldJob, newJob } = require('./browser_control_plane_harness.cjs');
const conversation = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb';
const otherConversation = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc';
const credential = 'submission-fixture-credential-not-sent-to-network';
const activeKey = 'coding-agent:active-job';
const lastKey = 'coding-agent:last-job';
const conversationKey = 'coding-agent:conversation-id';
const uncertainLog = '提交回执无法确认；服务端可能已创建任务。已保留历史恢复信息，请先核对后台状态，不要重复提交。';

function receipt(operation, { body = submissionJob(newJob, operation === 'retry' ? oldJob : null),
  status = 202, replayed = 'false', raw, contentType = 'application/json' } = {}) {
  const headers = new Headers({ 'content-type': contentType });
  if (replayed !== null) headers.set('Idempotency-Replayed', replayed);
  return { ok: status >= 200 && status < 300, status, headers,
    text: async () => raw === undefined ? JSON.stringify(body) : raw };
}

function submissionHarness(operation) {
  const h = harness();
  h.context.stopRunUi(true);
  h.storage.clear();
  h.storage.set(lastKey, oldJob);
  h.storage.set(conversationKey, conversation);
  h.context.replaceApiCredential(credential);
  h.context.fetchJson = h.nativeFetchJson;
  h.evaluate(`elements.task.value = 'test task'; elements.projectPath.value = 'fixture-project';
    elements.conversationId.value = '${conversation}'; elements.parallelism.value = '1'; elements.candidateCount.value = '1';`);
  const requests = [];
  const streams = [];
  const endpoint = operation === 'retry' ? `/api/jobs/${oldJob}/retry` : '/api/jobs';
  h.context.consumeJobEvents = async (...args) => streams.push(args);
  const serve = response => {
    h.context.fetch = async (url, options) => {
      assert.equal(Object.hasOwn(options, 'includeResponse'), false);
      assert.equal(Object.hasOwn(options, 'deferUnauthorized'), false);
      requests.push({ url, method: options.method, body: options.body });
      return response;
    };
  };
  const start = () => {
    if (operation === 'retry') return h.context.retryLastJob();
    // A new explicit form submission supplies its operator-issued proof again.
    // Production clears that input after dispatch; never recover it from storage.
    h.document.querySelector('#sourceBindingSignatureInput').value = 'v1=' + 'a'.repeat(64);
    return h.context.runAgent({ preventDefault() {} });
  };
  const owner = () => h.evaluate("typeof jobSubmission === 'undefined' ? null : jobSubmission");
  const snapshot = () => ({ ...h.snapshot(), pending: h.evaluate('jobAssignmentPending'),
    owner: owner(), storage: [...h.storage], conversation: h.document.querySelector('#conversationIdInput').value,
    runDisabled: h.document.querySelector('#runButton').disabled,
    cancelDisabled: h.document.querySelector('#cancelButton').disabled,
    status: h.document.querySelector('#sideStatus').textContent, streams: streams.slice() });
  return { ...h, snapshot, requests, streams, serve, start, owner, endpoint };
}

for (const operation of ['create', 'retry']) {
  for (const status of ['Queued', 'Running', 'AwaitingApproval', 'Succeeded', 'Failed', 'Cancelled', 'ApprovalIntegrating', 'Rejecting']) {
    for (const replayed of ['false', 'true']) {
      test(`valid ${operation}/${status}/replayed=${replayed} receipt assigns once without pretending execution completed`, async () => {
        const h = submissionHarness(operation);
        const body = { ...submissionJob(newJob, operation === 'retry' ? oldJob : null), ...jobSnapshot(newJob, status), extra: 'compatible' };
        h.serve(receipt(operation, { body, replayed }));
        await h.start();
        assert.equal(h.evaluate('currentJobId'), newJob);
        assert.equal(h.evaluate('jobAssignmentPending'), false);
        assert.equal(h.evaluate('running'), true);
        assert.equal(h.owner(), null);
        assert.equal(h.storage.get(activeKey), newJob);
        assert.equal(h.storage.get(lastKey), newJob);
        assert.equal(h.snapshot().cancelDisabled, false);
        assert.deepEqual(h.streams.map(args => args[0]), [newJob]);
        assert.equal(h.rendered.length, 0);
        assert.equal(h.requests.length, 1);
        if (operation === 'create') assert.match(h.snapshot().toast, /后台任务已创建/);
      });
    }
  }
}

const invalid = [
  ['missing replay flag', () => ({ replayed: null })],
  ['noncanonical replay flag', () => ({ replayed: 'False' })],
  ['combined replay flag', () => ({ replayed: 'false, false' })],
  ['unknown replay flag', () => ({ replayed: 'unknown' })],
  ['unexpected OK', () => ({ status: 200 })],
  ['unexpected Created', () => ({ status: 201 })],
  ['unexpected empty success', () => ({ status: 204 })],
  ['empty body', () => ({ raw: '' })],
  ['broken JSON', () => ({ raw: '{' })],
  ['HTML body', () => ({ raw: '<html>proxy failure</html>', contentType: 'text/html' })],
  ['null body', () => ({ body: null })],
  ['array body', () => ({ body: [] })],
  ['missing Job ID', job => ({ body: { ...job, jobId: undefined } })],
  ['unsafe Job ID', job => ({ body: { ...job, jobId: '../admin' } })],
  ['numeric Job ID', job => ({ body: { ...job, jobId: 7 } })],
  ['unknown status', job => ({ body: { ...job, status: 'FutureQueued' } })],
  ['terminal disagreement', job => ({ body: { ...job, isTerminal: true } })],
  ['invalid result', job => ({ body: { ...job, result: {} } })],
  ['missing parent field', job => ({ body: { ...job, parentJobId: undefined } })],
  ['missing request', job => ({ body: { ...job, request: undefined } })],
  ['array request', job => ({ body: { ...job, request: [] } })],
  ['missing conversation', job => ({ body: { ...job, request: { ...job.request, conversationId: undefined } } })],
  ['invalid conversation', job => ({ body: { ...job, request: { ...job.request, conversationId: '<unsafe>' } } })],
  ['numeric conversation', job => ({ body: { ...job, request: { ...job.request, conversationId: 7 } } })],
  ['invalid task type', job => ({ body: { ...job, request: { ...job.request, task: {} } } })],
  ['invalid project type', job => ({ body: { ...job, request: { ...job.request, projectPath: [] } } })]
];
for (const operation of ['create', 'retry']) {
  for (const phase of ['headers', 'body']) {
    for (const [name, change] of invalid) {
      test(`unverifiable ${operation} ${name} at ${phase} keeps unknown submission locked and historical recovery intact`, async () => {
        const h = submissionHarness(operation);
        const pending = deferred();
        const response = receipt(operation, change(submissionJob(newJob, operation === 'retry' ? oldJob : null)));
        h.serve(phase === 'headers' ? pending.promise : { ...response, text: () => pending.promise });
        const submitting = h.start();
        const owner = h.owner();
        const before = h.snapshot();
        await flush();
        assert.deepEqual(h.snapshot(), before);
        pending.resolve(phase === 'headers' ? response : await response.text());
        await submitting;
        assert.equal(h.snapshot().log, uncertainLog);
        assert.match(h.snapshot().toast, /提交回执/);
        assert.equal(h.snapshot().status, '提交状态待确认');
        assert.equal(h.evaluate('running'), true);
        assert.equal(h.evaluate('jobAssignmentPending'), true);
        assert.ok(h.owner());
        assert.equal(h.owner(), owner);
        assert.equal(h.snapshot().runDisabled, true);
        assert.equal(h.snapshot().cancelDisabled, true);
        assert.equal(h.evaluate('currentJobId'), oldJob);
        assert.equal(h.storage.has(activeKey), false);
        assert.equal(h.storage.get(lastKey), oldJob);
        assert.equal(h.storage.get(conversationKey), conversation);
        assert.equal(h.snapshot().conversation, conversation);
        assert.equal(h.evaluate('apiCredential'), credential);
        assert.equal(h.rendered.length, 0);
        assert.equal(h.streams.length, 0);
        await h.context.runAgent({ preventDefault() {} });
        await h.context.retryLastJob();
        await h.context.cancelCurrentJob();
        h.context.connectJobEvents(oldJob, 7);
        assert.equal(h.requests.length, 1, 'no unsafe retry, history cancel, GET or stream recovery');
        assert.equal(h.streams.length, 0);
      });
    }
  }
}

for (const [operation, name, change] of [
  ['create', 'unexpected parent', job => ({ ...job, parentJobId: oldJob })],
  ['create', 'foreign task', job => ({ ...job, request: { ...job.request, task: 'other task' } })],
  ['create', 'foreign project', job => ({ ...job, request: { ...job.request, projectPath: 'other-project' } })],
  ['create', 'foreign conversation', job => ({ ...job, request: { ...job.request, conversationId: otherConversation } })],
  ['create', 'lost explicit conversation', job => ({ ...job, request: { ...job.request, conversationId: null } })],
  ['retry', 'missing lineage', job => ({ ...job, parentJobId: null })],
  ['retry', 'foreign lineage', job => ({ ...job, parentJobId: newJob })],
  ['retry', 'self successor', job => ({ ...job, jobId: oldJob })]
]) {
  test(`${operation} rejects ${name} before adopting Job or conversation`, async () => {
    const h = submissionHarness(operation);
    h.serve(receipt(operation, { body: change(submissionJob(newJob, operation === 'retry' ? oldJob : null)) }));
    await h.start();
    assert.equal(h.snapshot().log, uncertainLog);
    assert.equal(h.evaluate('currentJobId'), oldJob);
    assert.equal(h.storage.get(conversationKey), conversation);
    assert.equal(h.streams.length, 0);
  });
}

for (const operation of ['create', 'retry']) {
  for (const phase of ['headers', 'body']) {
    for (const transition of ['finished', 'new-submission', 'replacement-job']) {
      for (const outcome of ['valid', 'malformed', '401']) {
        test(`obsolete ${operation} ${phase}/${outcome} has no effects after ${transition}`, async () => {
          const h = submissionHarness(operation);
          const pending = deferred();
          const response = receipt(operation, outcome === 'malformed' ? { raw: '{' }
            : outcome === '401' ? { status: 401, body: { detail: 'fixture denied' } } : {});
          h.serve(phase === 'headers' ? pending.promise : { ...response, text: () => pending.promise });
          const submitting = h.start();
          await flush();
          h.context.stopRunUi(true);
          if (transition !== 'finished') h.context.startRunUi();
          if (transition === 'replacement-job') h.context.beginJob({ jobId: newJob });
          const before = h.snapshot();
          pending.resolve(phase === 'headers' ? response : await response.text());
          await submitting;
          assert.deepEqual(h.snapshot(), before);
          assert.equal(h.requests.length, 1);
        });
      }
    }
  }
}

for (const operation of ['create', 'retry']) {
  test(`${operation} receipt remains owned through credential replacement and uses the captured request`, async () => {
    const h = submissionHarness(operation);
    const pending = deferred();
    h.serve(pending.promise);
    const submitting = h.start();
    h.context.replaceApiCredential('replacement-fixture-credential');
    h.evaluate(`elements.task.value = 'edited task'; elements.projectPath.value = 'edited-project'; elements.conversationId.value = '${otherConversation}';`);
    pending.resolve(receipt(operation));
    await submitting;
    assert.equal(h.evaluate('currentJobId'), newJob);
    assert.equal(h.evaluate('apiCredential'), 'replacement-fixture-credential');
    assert.equal(h.requests.length, 1);
    assert.equal(h.streams.length, 1);
  });
  test(`${operation} nullable conversation and GUID casing follow the model without treating metadata as completion`, async () => {
    const h = submissionHarness(operation);
    h.evaluate("elements.conversationId.value = '';");
    const body = submissionJob(newJob.toUpperCase(), operation === 'retry' ? oldJob.toUpperCase() : null, null);
    h.serve(receipt(operation, { body }));
    await h.start();
    assert.equal(h.evaluate('currentJobId'), newJob.toUpperCase());
    assert.equal(h.storage.get(conversationKey), conversation);
    assert.equal(h.streams.length, 1);
    assert.equal(h.rendered.length, 0);
  });
  test(`${operation} lifecycle reset cannot bypass a durable uncertain submission`, async () => {
    const h = submissionHarness(operation);
    h.serve(receipt(operation, { raw: '{' }));
    await h.start();
    assert.equal(h.snapshot().runDisabled, true);
    h.context.stopRunUi(false);
    assert.equal(h.requests.length, 1);
    h.serve(receipt(operation));
    await h.start();
    assert.equal(h.requests.length, 1);
    assert.equal(h.evaluate('currentJobId'), oldJob);
    assert.equal(h.evaluate('running'), true);
    assert.equal(h.evaluate('jobAssignmentPending'), true);
    assert.equal(JSON.parse(h.storage.get('coding-agent:submission-journal')).phase, 'pending');
  });
}


test('create accepts authoritative approval/commit policy overrides without comparing mutable policy flags', async () => {
  const h = submissionHarness('create');
  h.evaluate('elements.commit.checked = true;');
  const body = submissionJob();
  body.request.commitChanges = false;
  body.request.requireHumanApproval = true;
  h.serve(receipt('create', { body }));
  await h.start();
  assert.equal(JSON.parse(h.requests[0].body).commitChanges, true);
  assert.equal(h.evaluate('currentJobId'), newJob);
  assert.equal(h.streams.length, 1);
});

test('create with no requested conversation may adopt the validated server-generated GUID', async () => {
  const h = submissionHarness('create');
  h.evaluate("elements.conversationId.value = '';");
  h.serve(receipt('create', { body: submissionJob(newJob, null, otherConversation) }));
  await h.start();
  assert.equal(JSON.parse(h.requests[0].body).conversationId, null);
  assert.equal(h.snapshot().conversation, otherConversation);
  assert.equal(h.storage.get(conversationKey), otherConversation);
});

test('create correlates an explicitly requested conversation case-insensitively', async () => {
  const h = submissionHarness('create');
  h.document.querySelector('#conversationIdInput').value = conversation.toUpperCase();
  h.serve(receipt('create'));
  await h.start();
  assert.equal(h.evaluate('currentJobId'), newJob);
  assert.equal(h.snapshot().conversation, conversation);
});

for (const operation of ['create', 'retry']) {
  for (const outcome of ['valid', 'malformed', '401']) {
    test(`obsolete ${operation}/${outcome} cannot release a real replacement submission's ownership`, async () => {
      const h = submissionHarness(operation);
      const pendingOld = deferred();
      const pendingNew = deferred();
      const oldResponse = receipt(operation, outcome === 'malformed' ? { raw: '{' }
        : outcome === '401' ? { status: 401, body: { detail: 'fixture denied' } } : {});
      h.serve({ ...oldResponse, text: () => pendingOld.promise });
      const oldSubmission = h.start();
      await flush();
      h.context.stopRunUi(false);
      // Synthetic already-resolved journal enables a distinct owner for this race test.
      // This is not a browser reconciliation API or permission to clear unknown submissions.
      assert.equal(typeof h.storage.get('coding-agent:submission-journal'), 'string');
      const saved = JSON.parse(h.storage.get('coding-agent:submission-journal'));
      assert.equal(saved.phase, 'pending');
      h.storage.set('coding-agent:submission-journal', JSON.stringify({ ...saved, phase: 'accepted', jobId: newJob }));
      h.serve(pendingNew.promise);
      const newSubmission = h.start();
      const before = h.snapshot();
      pendingOld.resolve(await oldResponse.text());
      await oldSubmission;
      assert.deepEqual(h.snapshot(), before);
      pendingNew.resolve(receipt(operation));
      await newSubmission;
      assert.equal(h.evaluate('currentJobId'), newJob);
      assert.equal(h.owner(), null);
      assert.equal(h.requests.length, 2);
      assert.equal(h.streams.length, 1);
    });
  }
  test(`${operation} stream stop alone does not revoke the pending mutation receipt`, async () => {
    const h = submissionHarness(operation);
    const pending = deferred();
    h.serve(pending.promise);
    const submitting = h.start();
    h.context.stopJobEvents();
    pending.resolve(receipt(operation));
    await submitting;
    assert.equal(h.evaluate('currentJobId'), newJob);
    assert.equal(h.streams.length, 1);
  });
  test(`${operation} credential replacement does not reopen an uncertain submission for duplicate POSTs`, async () => {
    const h = submissionHarness(operation);
    h.serve(receipt(operation, { raw: '{' }));
    await h.start();
    h.context.replaceApiCredential('replacement-fixture-credential');
    assert.equal(h.snapshot().runDisabled, true);
    assert.equal(h.snapshot().cancelDisabled, true);
    await h.context.runAgent({ preventDefault() {} });
    await h.context.retryLastJob();
    assert.equal(h.requests.length, 1);
    assert.equal(h.streams.length, 0);
  });
}

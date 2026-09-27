const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { test, harness, deferred, flush, jobSnapshot, oldJob, newJob } = require('./browser_control_plane_harness.cjs');
const runId = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc';
const commit = 'a'.repeat(40);
const journalKey = `coding-agent:approval:${oldJob}`;
function command() { return { status: 'Succeeded', isSuccess: true, exitCode: 0 }; }
function awaiting(mode = 'CherryPick') {
  return jobSnapshot(oldJob, 'AwaitingApproval', {
    runId, status: 'AwaitingApproval', changes: [], reviews: [],
    validation: { restore: command(), build: command(), test: command(), qualityGates: {}, isSuccessful: true },
    approval: { commitSha: commit, integrationMode: mode, decision: null, decidedAt: null }
  });
}
function response(body, status = 200, replayed = 'false') {
  return { ok: status >= 200 && status < 300, status,
    headers: new Headers({ 'content-type': 'application/json', 'Idempotency-Replayed': replayed }),
    text: async () => JSON.stringify(body) };
}
function setup(options) {
  const h = harness(options);
  h.context.replaceApiCredential('approval-fixture-credential-never-sent-to-network');
  h.context.fetchJson = h.nativeFetchJson;
  h.context.renderResult = value => { h.nativeRenderResult(value); h.rendered.push(value); };
  h.context.consumeJobEvents = async () => {};
  const requests = [];
  let snapshot = awaiting();
  let mutate = async () => response(jobSnapshot(oldJob, 'ApprovalIntegrating', snapshot.result), 202);
  h.context.fetch = async (url, options) => {
    const request = { url, method: options.method || 'GET', headers: options.headers, body: options.body };
    requests.push(request);
    return request.method === 'POST' ? mutate(request) : response(snapshot);
  };
  return { ...h, requests, posts: () => requests.filter(x => x.method === 'POST'),
    setSnapshot: value => { snapshot = value; }, setMutation: value => { mutate = value; },
    inspect: () => h.context.inspectJob(oldJob), decide: operation => h.context.decideCurrentJob(operation),
    element: selector => h.document.querySelector(selector) };
}

test('console provides explicit approval, rejection and read-only refresh controls', () => {
  const html = fs.readFileSync(path.resolve(__dirname, '../../../src/CodingAgent.Api/wwwroot/index.html'), 'utf8');
  for (const id of ['approvalPanel', 'approveButton', 'rejectButton', 'refreshApprovalButton', 'approvalMessage']) {
    assert.match(html, new RegExp(`id="${id}"`));
  }
  assert.match(html, /id="approvalPanel"[^>]*aria-live="polite"/);
});

test('an authoritative awaiting-approval snapshot exposes reviewable results without completing the Job', async () => {
  const h = setup();
  assert.equal(await h.inspect(), false);
  assert.equal(h.rendered.length, 1);
  assert.equal(h.element('#approvalPanel').classList.contains('hidden'), false);
  assert.equal(h.element('#approveButton').disabled, false);
  assert.equal(h.element('#rejectButton').disabled, false);
  assert.match(h.element('#approvalMessage').textContent, /CherryPick/);
  assert.match(h.element('#approvalMessage').textContent, new RegExp(commit));
  assert.equal(h.element('#resultTitle').textContent, '等待你确认成果');
  assert.equal(h.element('#sideStatus').textContent, '等待确认');
  assert.equal(h.snapshot().running, true);
  assert.equal(h.storage.get('coding-agent:active-job'), oldJob);
  assert.equal(h.posts().length, 0);
});

for (const mode of ['CherryPick', 'CommitOnly']) {
  test(`explicit approval preserves the displayed ${mode} mode and uses the same-origin authenticated API`, async () => {
    const h = setup(); h.setSnapshot(awaiting(mode)); await h.inspect();
    await h.decide('approve');
    assert.equal(h.posts().length, 1);
    const request = h.posts()[0];
    assert.equal(request.url, `/api/jobs/${oldJob}/approve`);
    assert.deepEqual(JSON.parse(request.body), { integrationMode: mode });
    assert.equal(request.headers.get('Authorization'), 'Bearer approval-fixture-credential-never-sent-to-network');
    assert.match(request.headers.get('Idempotency-Key'), /^[0-9a-f-]{36}$/);
    assert.equal(h.snapshot().running, true); // HTTP 202 is not completion.
    assert.equal(h.storage.get('coding-agent:active-job'), oldJob);
  });
}

test('explicit rejection does not send an integration mode or infer completion', async () => {
  const h = setup(); await h.inspect();
  h.setMutation(async () => response(jobSnapshot(oldJob, 'Rejecting', awaiting().result), 202));
  await h.decide('reject');
  assert.equal(h.posts().length, 1);
  assert.equal(h.posts()[0].url, `/api/jobs/${oldJob}/reject`);
  assert.equal(h.posts()[0].body, undefined);
  assert.equal(h.snapshot().running, true);
});

test('double clicks and an opposite click cannot issue concurrent decisions, even across SSE reconnect', async () => {
  const h = setup(); await h.inspect(); const pending = deferred();
  h.setMutation(() => pending.promise);
  const request = h.decide('approve'); await flush();
  h.context.connectJobEvents(oldJob, 3);
  await h.decide('approve'); await h.decide('reject');
  assert.equal(h.posts().length, 1);
  assert.equal(h.element('#approveButton').disabled, true);
  assert.equal(h.element('#rejectButton').disabled, true);
  pending.resolve(response(jobSnapshot(oldJob, 'ApprovalIntegrating', awaiting().result), 202));
  await request;
  assert.equal(h.snapshot().running, true);
});

test('lost decision response preserves one recoverable key and cannot authorize the opposite decision', async () => {
  const h = setup(); await h.inspect();
  h.setMutation(async () => { throw new TypeError('fixture connection lost'); });
  await h.decide('approve');
  const firstKey = h.posts()[0].headers.get('Idempotency-Key');
  const journal = h.storage.get(journalKey);
  assert.ok(journal);
  assert.equal(JSON.parse(journal).idempotencyKey, firstKey);
  assert.doesNotMatch(journal, /credential|Bearer|source|projectPath|diff/i);
  await h.decide('reject');
  assert.equal(h.posts().length, 1);
  await h.inspect(); // Reads never replay a mutation.
  assert.equal(h.posts().length, 1);
  await h.decide('approve');
  assert.equal(h.posts().length, 2);
  assert.equal(h.posts()[1].headers.get('Idempotency-Key'), firstKey);
  assert.equal(h.element('#rejectButton').disabled, true);
});

test('tab restoration shows the pending outcome and retains the exact decision identity without auto POST', async () => {
  const first = setup(); await first.inspect();
  first.setMutation(async () => { throw new TypeError('fixture lost response'); });
  await first.decide('approve');
  const h = setup({ initialStorage: [...first.storage], activateInitialJob: false });
  assert.equal(await h.context.restoreTabState(), true);
  assert.equal(h.element('#approvalPanel').classList.contains('hidden'), false);
  assert.equal(h.posts().length, 0);
  assert.equal(h.element('#rejectButton').disabled, true);
  await h.decide('approve');
  assert.equal(h.posts().length, 1);
  assert.equal(h.posts()[0].headers.get('Idempotency-Key'), first.posts()[0].headers.get('Idempotency-Key'));
});

for (const storageFailure of ['read', 'write', 'readback']) {
  test(`unavailable ${storageFailure} decision journal fails closed before POST`, async () => {
    const h = setup(); await h.inspect();
    const storage = h.context.window.sessionStorage;
    if (storageFailure === 'read') storage.getItem = () => { throw new Error('storage disabled'); };
    else if (storageFailure === 'write') storage.setItem = () => { throw new Error('storage full'); };
    else storage.setItem = () => {};
    await h.decide('approve');
    assert.equal(h.posts().length, 0);
    assert.equal(h.snapshot().running, true);
  });
}

for (const [label, mutate] of [
  ['missing checkpoint', job => { job.result.approval = null; }],
  ['unknown mode', job => { job.result.approval.integrationMode = 'unsafe'; }],
  ['invalid commit', job => { job.result.approval.commitSha = '<script>'; }],
  ['recorded decision', job => { job.result.approval.decision = 'Approved'; }],
  ['mismatched run state', job => { job.result.status = 'Succeeded'; }]
]) {
  test(`${label} cannot expose a usable approval action`, async () => {
    const h = setup(); const job = awaiting(); mutate(job); h.setSnapshot(job);
    await h.inspect(); await h.decide('approve'); await h.decide('reject');
    assert.equal(h.posts().length, 0);
    assert.equal(h.element('#approveButton').disabled, true);
    assert.equal(h.element('#rejectButton').disabled, true);
  });
}

test('failed quality evidence never enables approval but can still be rejected', async () => {
  const h = setup(); const job = awaiting();
  job.result.validation.test = { status: 'Failed', isSuccess: false, exitCode: 1 };
  job.result.validation.isSuccessful = false; h.setSnapshot(job); await h.inspect();
  await h.decide('approve');
  assert.equal(h.posts().length, 0);
  assert.equal(h.element('#approveButton').disabled, true);
  assert.equal(h.element('#rejectButton').disabled, false);
});

for (const label of ['foreign Job', 'foreign Run', 'wrong status code', 'missing replay header', 'opposite transition']) {
  test(`malformed ${label} mutation receipt cannot complete or discard the decision checkpoint`, async () => {
    const h = setup(); await h.inspect();
    const body = jobSnapshot(oldJob, 'ApprovalIntegrating', awaiting().result);
    let status = 202; let replayed = 'false';
    if (label === 'foreign Job') body.jobId = newJob;
    if (label === 'foreign Run') body.result.runId = newJob;
    if (label === 'wrong status code') status = 200;
    if (label === 'missing replay header') replayed = 'invalid';
    if (label === 'opposite transition') body.status = 'Rejecting';
    h.setMutation(async () => response(body, status, replayed));
    await h.decide('approve');
    assert.equal(h.snapshot().running, true);
    assert.equal(h.storage.get('coding-agent:active-job'), oldJob);
    assert.ok(h.storage.get(journalKey));
    assert.match(h.element('#toast').textContent, /回执/);
    assert.equal(h.posts().length, 1);
  });
}

for (const change of ['credential', 'job']) {
  test(`late mutation response cannot affect a replacement ${change}`, async () => {
    const h = setup(); await h.inspect(); const pending = deferred();
    h.setMutation(() => pending.promise);
    const requested = h.decide('approve'); await flush();
    if (change === 'credential') h.context.replaceApiCredential('replacement-credential-only-in-memory');
    else { h.context.startRunUi(); h.context.beginJob({ jobId: newJob }); }
    const before = h.snapshot();
    pending.resolve(response(jobSnapshot(oldJob, 'ApprovalIntegrating', awaiting().result), 202));
    await requested;
    assert.deepEqual(h.snapshot(), before);
    assert.equal(h.element('#approvalPanel').classList.contains('hidden'), true);
    assert.equal(h.element('#approveButton').disabled, true);
    assert.ok(h.storage.get(journalKey));
  });
}

test('terminal authoritative read hides approval controls and never labels an awaiting result successful', async () => {
  const h = setup(); await h.inspect();
  const result = awaiting().result; result.status = 'Succeeded';
  h.setSnapshot(jobSnapshot(oldJob, 'Succeeded', result));
  await h.inspect();
  assert.equal(h.snapshot().running, false);
  assert.equal(h.element('#approvalPanel').classList.contains('hidden'), true);
  assert.equal(h.element('#approveButton').disabled, true);
  assert.equal(h.element('#resultTitle').textContent, '自动开发完成');
  assert.equal(h.posts().length, 0);
});

test('unknown actions and snapshots that moved beyond the approval checkpoint cannot mutate', async () => {
  const h = setup(); await h.inspect(); await h.decide('unsafe');
  h.setSnapshot(jobSnapshot(oldJob, 'ApprovalIntegrating', awaiting().result)); await h.inspect();
  await h.decide('approve'); await h.decide('reject');
  assert.equal(h.posts().length, 0);
  assert.equal(h.element('#approveButton').disabled, true);
});

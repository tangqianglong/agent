const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { test, harness, deferred, flush, jobSnapshot, oldJob, newJob,
  streamFixture, response, frame, chunk } = require('./browser_control_plane_harness.cjs');
const runId = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc';
const commit = 'a'.repeat(40);
function awaiting() {
  const command = { status: 'Succeeded', isSuccess: true };
  return jobSnapshot(oldJob, 'AwaitingApproval', { runId, status: 'AwaitingApproval',
    validation: { restore: command, build: command, test: command, qualityGates: {}, isSuccessful: true },
    approval: { integrationMode: 'CherryPick', commitSha: commit, decision: null, decidedAt: null,
      diff: '<img src=x onerror="CANDIDATE_PRIVATE_DIFF">', changedFiles: ['Private.cs'], riskSummary: 'fixture risk' } });
}
function setup() {
  const h = harness();
  h.context.replaceApiCredential('fixture-approval-credential-only-in-memory');
  h.context.fetchJson = async () => awaiting();
  h.context.renderResult = value => { h.nativeRenderResult(value); h.rendered.push(value); };
  return h;
}

test('reconnecting a credential reads a known pending approval even when no new SSE event arrives', async () => {
  const h = setup(); await h.context.inspectJob(oldJob); h.rendered.length = 0; let reads = 0;
  h.context.consumeJobEvents = async () => {};
  h.context.loadModelCatalog = async () => true;
  h.context.fetchJson = async url => { assert.equal(url, `/api/jobs/${oldJob}`); reads++; return awaiting(); };
  h.document.querySelector('#apiKeyInput').value = 'replacement-credential-with-at-least-32-characters';
  await h.context.connectApiCredential(); await flush();
  assert.equal(reads, 1);
  assert.equal(h.document.querySelector('#approveButton').disabled, false);
  assert.equal(h.rendered.length, 1);
});

for (const eventType of ['job.awaiting-approval', 'approval.approved', 'approval.rejected',
  'approval.integration.started', 'approval.rejection.started']) {
  test(`${eventType} triggers an authoritative read without waiting for the live stream to close`, async () => {
    const h = setup(); let reads = 0; const blocked = deferred();
    const f = streamFixture([Promise.resolve(chunk(frame(8, eventType))), blocked.promise]);
    h.context.apiFetch = async () => response(f.stream);
    h.context.fetchJson = async url => { assert.equal(url, `/api/jobs/${oldJob}`); reads++; return awaiting(); };
    const consumed = h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
    await flush(); await flush();
    assert.equal(reads, 1);
    assert.equal(h.document.querySelector('#approveButton').disabled, false);
    h.context.stopJobEvents(); blocked.resolve({ done: true }); await consumed;
  });
}

test('pending checkpoint exposes escaped final diff and risk, then purges them on credential rotation', async () => {
  const h = setup(); await h.context.inspectJob(oldJob);
  assert.equal(h.document.querySelector('#approvalDiff').textContent, awaiting().result.approval.diff);
  assert.equal(h.document.querySelector('#approvalRisk').textContent, 'fixture risk');
  assert.match(h.document.querySelector('#approvalFiles').textContent, /Private.cs/);
  assert.equal(h.document.querySelector('#approvalDiff').innerHTML, '');
  h.context.replaceApiCredential('replacement-credential');
  for (const selector of ['#approvalDiff', '#approvalRisk', '#approvalFiles']) {
    assert.equal(h.document.querySelector(selector).textContent, '');
  }
});

test('case-insensitive snapshot identity cannot strand the approved job at a disabled action', async () => {
  const h = setup(); const job = awaiting(); job.jobId = oldJob.toUpperCase(); job.result.runId = runId.toUpperCase();
  h.context.fetchJson = async () => job;
  await h.context.inspectJob(oldJob);
  assert.equal(h.document.querySelector('#approveButton').disabled, false);
  let observed;
  h.context.fetchJson = async (url, options) => { observed = { url, options }; throw new Error('fixture lost response'); };
  await h.context.decideCurrentJob('approve');
  assert.equal(observed.url, `/api/jobs/${oldJob}/approve`);
});

for (const [field, value] of [['diff', {}], ['riskSummary', []], ['changedFiles', {}], ['changedFiles', [null]]]) {
  test(`malformed ${field} cannot enable review-based approval`, async () => {
    const h = setup(); const job = awaiting(); job.result.approval[field] = value;
    h.context.fetchJson = async () => job;
    await h.context.inspectJob(oldJob);
    assert.equal(h.document.querySelector('#approveButton').disabled, true);
    let posts = 0; h.context.fetchJson = async () => { posts++; };
    await h.context.decideCurrentJob('approve'); assert.equal(posts, 0);
  });
}

for (const change of ['credential', 'job']) {
  test(`late awaiting-approval read cannot restore actions after ${change} replacement`, async () => {
    const h = setup(); const pending = deferred(); h.context.fetchJson = () => pending.promise;
    const inspected = h.context.inspectJob(oldJob);
    if (change === 'credential') h.context.replaceApiCredential('replacement-credential');
    else { h.context.startRunUi(); h.context.consumeJobEvents = async () => {}; h.context.beginJob({ jobId: newJob }); }
    const before = h.snapshot(); pending.resolve(awaiting()); await inspected;
    assert.deepEqual(h.snapshot(), before);
    assert.equal(h.document.querySelector('#approveButton').disabled, true);
  });
}

for (const value of ['{', '{}', '[]', 'null', '{"version":1,"version":1}',
  JSON.stringify({ version: 1, jobId: oldJob, runId, commitSha: 'b'.repeat(40), integrationMode: 'CherryPick',
    operation: 'approve', idempotencyKey: newJob })]) {
  test(`invalid or foreign-candidate decision checkpoint fails closed: ${value}`, async () => {
    const h = setup(); h.storage.set(`coding-agent:approval:${oldJob}`, value);
    await h.context.inspectJob(oldJob);
    assert.equal(h.document.querySelector('#approveButton').disabled, true);
    assert.equal(h.document.querySelector('#rejectButton').disabled, true);
    let posts = 0; h.context.fetchJson = async () => { posts++; };
    await h.context.decideCurrentJob('approve'); await h.context.decideCurrentJob('reject');
    assert.equal(posts, 0);
  });
}

test('production controls register click handlers rather than exposing automatic approvals', () => {
  const source = fs.readFileSync(path.resolve(__dirname, '../../../src/CodingAgent.Api/wwwroot/app.js'), 'utf8');
  assert.ok(source.includes("elements.approveButton.addEventListener('click', () => { void decideCurrentJob('approve'); });"));
  assert.ok(source.includes("elements.rejectButton.addEventListener('click', () => { void decideCurrentJob('reject'); });"));
  assert.ok(source.includes("elements.refreshApprovalButton.addEventListener('click', () => { void refreshApprovalJob(); });"));
});

for (const status of ['AwaitingApproval', 'ApprovalIntegrating', 'Rejecting']) {
  test(`credential recovery retains only the pending ${status} Job identity across repeated rotations`, async () => {
    const h = setup(); const pending = awaiting(); pending.status = status;
    h.context.fetchJson = async () => pending;
    await h.context.inspectJob(oldJob);
    h.context.replaceApiCredential('intermediate-credential');
    h.context.replaceApiCredential('another-intermediate-credential');
    assert.equal(h.document.querySelector('#approvalDiff').textContent, '');
    assert.equal(h.document.querySelector('#approveButton').disabled, true);
    let reads = 0;
    h.context.consumeJobEvents = async () => {};
    h.context.loadModelCatalog = async () => true;
    h.context.fetchJson = async () => { reads++; return awaiting(); };
    h.document.querySelector('#apiKeyInput').value = 'replacement-credential-with-at-least-32-characters';
    await h.context.connectApiCredential();
    assert.equal(reads, 1);
    assert.equal(h.document.querySelector('#approveButton').disabled, false);
  });
}

test('a new run does not inherit a prior approval status recovery request', async () => {
  const h = setup(); await h.context.inspectJob(oldJob);
  h.context.startRunUi(); h.context.consumeJobEvents = async () => {};
  h.context.beginJob({ jobId: newJob });
  h.context.loadModelCatalog = async () => true;
  let reads = 0; h.context.fetchJson = async () => { reads++; return awaiting(); };
  h.document.querySelector('#apiKeyInput').value = 'replacement-credential-with-at-least-32-characters';
  await h.context.connectApiCredential();
  assert.equal(reads, 0);
  assert.equal(h.document.querySelector('#approveButton').disabled, true);
});

test('a submission receipt alone cannot expose approval actions before an authoritative GET', async () => {
  const h = setup(); h.context.startRunUi(); h.context.consumeJobEvents = async () => {};
  h.context.beginJob(awaiting());
  assert.equal(h.document.querySelector('#approveButton').disabled, true);
  assert.equal(h.document.querySelector('#rejectButton').disabled, true);
  assert.equal(h.rendered.length, 0);
  await h.context.inspectJob(oldJob);
  assert.equal(h.document.querySelector('#approveButton').disabled, false);
});

test('an in-flight approval prevents a concurrent cancellation mutation', async () => {
  const h = setup(); await h.context.inspectJob(oldJob);
  const pending = deferred(); const requests = [];
  h.context.fetchJson = async (url, options) => { requests.push({ url, options }); return pending.promise; };
  const approving = h.context.decideCurrentJob('approve'); await flush();
  const cancelling = h.context.cancelCurrentJob(); await flush();
  try {
    assert.equal(requests.length, 1);
    assert.equal(requests[0].url, `/api/jobs/${oldJob}/approve`);
  } finally {
    pending.reject(new Error('fixture response lost'));
    await Promise.all([approving, cancelling]);
  }
});

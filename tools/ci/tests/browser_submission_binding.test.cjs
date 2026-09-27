const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { test, harness, deferred, submissionJob, oldJob, newJob } = require('./browser_control_plane_harness.cjs');
const header = 'X-Agent-Source-Binding-Signature';
const signature = 'v1=' + 'a'.repeat(64);
const identity = 'fixture-tenant/repository-1';
function setup() {
  const h = harness({ activateInitialJob: false });
  h.context.replaceApiCredential('fake-submission-credential');
  h.context.fetchJson = h.nativeFetchJson;
  h.context.consumeJobEvents = async () => {};
  h.evaluate(`elements.task.value = 'test task'; elements.projectPath.value = 'fixture-project';
    elements.parallelism.value = '1'; elements.candidateCount.value = '1';`);
  const requests = [];
  let job = submissionJob();
  let handler = async () => ({ ok: true, status: 202,
    headers: new Headers({ 'content-type': 'application/json', 'Idempotency-Replayed': 'false' }),
    text: async () => JSON.stringify(job) });
  h.context.fetch = async (url, options) => { requests.push({ url, ...options }); return handler(url, options); };
  const field = id => h.document.querySelector('#' + id);
  return { ...h, requests, field, setJob: value => { job = value; }, serve: value => { handler = value; },
    start: () => h.context.runAgent({ preventDefault() {} }) };
}

test('production submission form exposes required source identity, masked binding and explicit approval mode', () => {
  const html = fs.readFileSync(path.resolve(__dirname, '../../../src/CodingAgent.Api/wwwroot/index.html'), 'utf8');
  assert.match(html, /<input[^>]*id="sourceIdentityInput"[^>]*required/);
  assert.match(html, /<input[^>]*id="sourceBindingSignatureInput"[^>]*type="password"[^>]*required/);
  assert.match(html, /id="sourceBindingSignatureInput"[^>]*autocomplete="off"/);
  assert.match(html, /id="approvalModeInput"/);
  assert.match(html, /value="CommitOnly"/);
  assert.match(html, /value="CherryPick"/);
  assert.doesNotMatch(html, /id="projectPathInput"[^>]*value="F:/);
  assert.match(html, /X-Agent-Source-Binding-Signature/);
});

for (const mode of ['CommitOnly', 'CherryPick']) {
  test(`signed ${mode} submission requests human approval and keeps authorization proof out of JSON/storage`, async () => {
    const h = setup();
    h.field('approvalModeInput').value = mode;
    const job = submissionJob(); job.request.approvalMode = mode; h.setJob(job);
    await h.start();
    assert.equal(h.requests.length, 1);
    const request = h.requests[0], body = JSON.parse(request.body);
    assert.equal(request.url, '/api/jobs');
    assert.equal(request.method, 'POST');
    assert.equal(request.headers.get(header), signature);
    assert.equal(request.headers.get('Authorization'), 'Bearer fake-submission-credential');
    assert.equal(body.sourceIdentity, identity);
    assert.equal(body.requireHumanApproval, true);
    assert.equal(body.approvalMode, mode);
    assert.equal(h.evaluate('currentJobId'), newJob);
    assert.equal(h.field('sourceBindingSignatureInput').value, '');
    assert.ok(!JSON.stringify(body).includes(signature));
    assert.ok(!JSON.stringify([...h.storage]).includes(signature));
    assert.ok(!JSON.stringify([...h.storage]).includes(identity));
    assert.ok(!h.snapshot().toast.includes(signature));
  });
}

const invalid = [
  ['missing identity', 'sourceIdentityInput', ''],
  ['whitespace identity', 'sourceIdentityInput', '   '],
  ['oversize identity', 'sourceIdentityInput', 'a'.repeat(513)],
  ['control identity', 'sourceIdentityInput', 'repo\nother'],
  ['C1 control identity', 'sourceIdentityInput', 'repo\u0085other'],
  ['unpaired high surrogate', 'sourceIdentityInput', 'repo\ud800'],
  ['unpaired low surrogate', 'sourceIdentityInput', 'repo\udc00'],
  ['missing signature', 'sourceBindingSignatureInput', ''],
  ['bad signature prefix', 'sourceBindingSignatureInput', 'V1=' + 'a'.repeat(64)],
  ['short signature', 'sourceBindingSignatureInput', 'v1=' + 'a'.repeat(63)],
  ['long signature', 'sourceBindingSignatureInput', 'v1=' + 'a'.repeat(65)],
  ['nonhex signature', 'sourceBindingSignatureInput', 'v1=' + 'x'.repeat(64)],
  ['header injection', 'sourceBindingSignatureInput', signature + '\r\nOther: injected'],
  ['comma-joined signatures', 'sourceBindingSignatureInput', signature + ',' + signature],
  ['unknown approval mode', 'approvalModeInput', 'ApplyWithoutReview'],
  ['missing approval mode', 'approvalModeInput', '']
];
for (const [name, id, value] of invalid) {
  test(`${name} fails before dispatch, journal creation or UI job ownership`, async () => {
    const h = setup(); h.field(id).value = value;
    await h.start();
    assert.equal(h.requests.length, 0);
    assert.equal(h.evaluate('running'), false);
    assert.equal(h.evaluate('jobAssignmentPending'), false);
    assert.equal(h.storage.has('coding-agent:submission-journal'), false);
    assert.ok(h.snapshot().toast.length > 0);
    assert.ok(!h.snapshot().toast.includes(signature));
  });
}

for (const input of ['  tenant/cafe\u0301  ', 'tenant/\ud83d\ude80', 'a'.repeat(512)]) {
  test(`source identity normalizes before dispatch and receipt binding (${input.length} UTF-16 units)`, async () => {
    const h = setup(); h.field('sourceIdentityInput').value = input;
    const normalized = input.trim().normalize('NFC');
    const job = submissionJob(); job.request.sourceIdentity = normalized; h.setJob(job);
    await h.start();
    assert.equal(h.requests.length, 1);
    assert.equal(JSON.parse(h.requests[0].body).sourceIdentity, normalized);
    assert.equal(h.evaluate('currentJobId'), newJob);
  });
}

for (const [name, mutate] of [
  ['missing source identity', request => { delete request.sourceIdentity; }],
  ['foreign source identity', request => { request.sourceIdentity = 'another-tenant/repo'; }],
  ['nonstring identity', request => { request.sourceIdentity = {}; }],
  ['approval disabled', request => { request.requireHumanApproval = false; }],
  ['approval missing', request => { delete request.requireHumanApproval; }],
  ['approval truthy string', request => { request.requireHumanApproval = 'true'; }],
  ['integration mode changed', request => { request.approvalMode = 'CherryPick'; }],
  ['integration mode missing', request => { delete request.approvalMode; }]
]) {
  test(`${name} receipt leaves one uncertain submission, never assigns or resubmits`, async () => {
    const h = setup(); const job = submissionJob(); mutate(job.request); h.setJob(job);
    await h.start(); await h.start();
    assert.equal(h.requests.length, 1);
    assert.equal(h.evaluate('currentJobId'), null);
    assert.equal(h.evaluate('jobAssignmentPending'), true);
    assert.equal(JSON.parse(h.storage.get('coding-agent:submission-journal')).phase, 'pending');
    assert.equal(h.field('sourceBindingSignatureInput').value, '');
  });
}

test('binding is consumed before asynchronous dispatch and retained only by the in-flight HTTP request', async () => {
  const h = setup(), pending = deferred();
  h.serve(() => pending.promise);
  const run = h.start();
  assert.equal(h.requests.length, 1);
  assert.equal(h.field('sourceBindingSignatureInput').value, '');
  assert.ok(!h.evaluate('JSON.stringify(jobSubmission)').includes(signature));
  assert.ok(!JSON.stringify([...h.storage]).includes(signature));
  pending.reject(new Error('fixture response lost'));
  await run;
  assert.equal(h.evaluate('jobAssignmentPending'), true);
  assert.equal(h.requests.length, 1);
});

test('source binding header is not sent on existing-job retries or authenticated status reads', async () => {
  const h = setup(); h.activate(oldJob); h.context.stopRunUi(true);
  h.setJob(submissionJob(newJob, oldJob));
  await h.context.retryLastJob();
  assert.equal(h.requests[0].url, `/api/jobs/${oldJob}/retry`);
  assert.equal(h.requests[0].headers.has(header), false);
  await h.context.fetchJson(`/api/jobs/${newJob}`);
  assert.equal(h.requests[1].headers.has(header), false);
});


for (const raw of ['{', JSON.stringify({ version: 1, operation: 'create',
  idempotencyKey: '01234567-89ab-4cde-8fab-0123456789ab', parentJobId: null,
  phase: 'pending', jobId: null })]) {
  test(`an unresolved durable journal outranks a consumed signature (${raw.length} bytes)`, async () => {
    const h = setup();
    h.storage.set('coding-agent:submission-journal', raw);
    h.field('sourceBindingSignatureInput').value = '';
    await h.start();
    assert.equal(h.requests.length, 0);
    assert.equal(h.evaluate('running'), true);
    assert.equal(h.evaluate('jobAssignmentPending'), true);
    assert.equal(h.storage.get('coding-agent:submission-journal'), raw);
    assert.match(h.snapshot().toast, /提交|核对/);
  });
}

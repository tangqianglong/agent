const assert = require('node:assert/strict');
const { test, harness, deferred, flush, oldJob, newJob, terminal } = require('./browser_control_plane_harness.cjs');
const activeKey = 'coding-agent:active-job';
const lastKey = 'coding-agent:last-job';
const readers = ['inspect', 'complete', 'restore-active', 'restore-last'];
const containers = ['#resultTitle', '#resultSubtitle', '#metricGrid', '#planSummary', '#planSteps', '#assumptions', '#risks',
  '#selectionSummary', '#selectionCards', '#changeSets', '#reviewSummary', '#reviewCards', '#validationCards'];
const marker = '<img src=x onerror="PRIVATE_NESTED_RESULT">&';
function command(status = 'Succeeded') {
  return { status, isSuccess: status === 'Succeeded', exitCode: status === 'Succeeded' ? 0 : -1,
    fileName: 'dotnet', arguments: 'test', standardOutput: marker, standardError: '', duration: '00:00:01.1234567',
    totalTests: 1, passedTests: status === 'Succeeded' ? 1 : 0, failedTests: status === 'Succeeded' ? 0 : 1, skippedTests: 0 };
}
function result() {
  const patch = { workItemId: 'item', authorRole: 'Developer', summary: marker, changes: [
    { operation: 'Update', filePath: marker, unifiedDiff: marker, reason: marker }
  ] };
  return { ...terminal().result, conversationId: '00000000-0000-0000-0000-000000000000',
    startedAt: '2026-09-10T00:00:00+00:00', completedAt: '2026-09-10T00:00:02.1234567+00:00',
    reviewIterations: 1, buildFixIterations: 0, llmCalls: 3,
    plan: { goal: marker, summary: marker, assumptions: [marker], risks: [marker],
      steps: [{ title: marker, description: marker, requiredRole: 'Developer', acceptanceCriteria: [marker] }] },
    changes: [patch], reviews: [{ approved: true, reviewerRole: 'Reviewer', summary: marker,
      issues: [{ filePath: marker, problem: marker, suggestion: marker }] }],
    patchSelections: [{ workItemId: 'item', attempt: 1, selectedCandidateId: 'candidate', summary: marker, usedFallback: false,
      scores: [{ candidateId: 'candidate', totalScore: 7 }],
      candidates: [{ candidateId: 'candidate', strategy: marker, isValid: true, deterministicScore: 7.5, validationErrors: [], patch }] }],
    validation: { isSuccessful: true, restore: command(), build: command(), test: command(), qualityGates: { security: command() } } };
}
function reply(value) {
  return { ok: true, status: 200, headers: new Headers({ 'content-type': 'application/json' }), text: async () => JSON.stringify(value) };
}
function setup(reader = 'complete') {
  const h = harness();
  h.context.replaceApiCredential('result-fixture-credential-never-sent-to-network');
  h.context.fetchJson = h.nativeFetchJson;
  h.context.renderResult = value => { h.nativeRenderResult(value); h.rendered.push(value); };
  h.storage.clear(); h.storage.set(lastKey, oldJob);
  if (reader !== 'restore-last') h.storage.set(activeKey, oldJob);
  if (reader.startsWith('restore-')) h.evaluate('running = false; currentJobId = null;');
  const requests = [];
  for (const selector of containers) {
    h.document.querySelector(selector).textContent = 'previous-text';
    h.document.querySelector(selector).innerHTML = 'previous-html';
  }
  h.document.querySelector('#downloadButton').disabled = true;
  const consume = () => reader === 'inspect' ? h.context.inspectJob(oldJob)
    : reader === 'complete' ? h.context.completeJob(oldJob) : h.context.restoreTabState();
  const serve = value => { h.context.fetch = async (url, options) => {
    assert.equal(url, `/api/jobs/${oldJob}`); assert.equal(options.method || 'GET', 'GET'); requests.push(url); return reply(value);
  }; };
  return { ...h, requests, consume, serve };
}
function ui(h) { return containers.map(selector => {
  const node = h.document.querySelector(selector); return [selector, node.textContent, node.innerHTML];
}); }
function set(value, path, replacement) {
  const keys = path.split('.'); const last = keys.pop();
  for (const key of keys) value = value[key];
  value[last] = replacement;
}
const malformed = [
  ['plan', []], ['plan.steps', {}], ['plan.steps.0', null], ['plan.steps.0.title', {}],
  ['plan.steps.0.description', []], ['plan.steps.0.requiredRole', false],
  ['plan.steps.0.acceptanceCriteria', {}], ['plan.steps.0.acceptanceCriteria.0', null],
  ['plan.summary', {}], ['plan.goal', 1], ['plan.assumptions', 'hidden'], ['plan.risks.0', {}],
  ['changes', {}], ['changes.0', null], ['changes.0.authorRole', {}], ['changes.0.summary', []],
  ['changes.0.workItemId', 1], ['changes.0.changes', {}], ['changes.0.changes.0', null],
  ['changes.0.changes.0.operation', 'Modify'], ['changes.0.changes.0.operation', 1],
  ['changes.0.changes.0.operation', 'update'], ['changes.0.changes.0.operation', marker],
  ['changes.0.changes.0.filePath', {}], ['changes.0.changes.0.unifiedDiff', []], ['changes.0.changes.0.reason', false],
  ['reviews', null], ['reviews.0', null], ['reviews.0.approved', 'false'], ['reviews.0.reviewerRole', {}],
  ['reviews.0.summary', {}], ['reviews.0.issues', {}], ['reviews.0.issues.0', null],
  ['reviews.0.issues.0.filePath', []], ['reviews.0.issues.0.problem', {}], ['reviews.0.issues.0.suggestion', true],
  ['patchSelections', {}], ['patchSelections.0', null], ['patchSelections.0.usedFallback', 'false'],
  ['patchSelections.0.attempt', 1.5], ['patchSelections.0.summary', {}], ['patchSelections.0.selectedCandidateId', []],
  ['patchSelections.0.scores', {}], ['patchSelections.0.scores.0', null], ['patchSelections.0.scores.0.candidateId', {}],
  ['patchSelections.0.scores.0.totalScore', '7'], ['patchSelections.0.candidates', {}], ['patchSelections.0.candidates.0', null],
  ['patchSelections.0.candidates.0.candidateId', 1], ['patchSelections.0.candidates.0.strategy', {}],
  ['patchSelections.0.candidates.0.isValid', 'false'], ['patchSelections.0.candidates.0.deterministicScore', '7'],
  ['patchSelections.0.candidates.0.validationErrors', {}], ['patchSelections.0.candidates.0.validationErrors.0', null],
  ['validation', []], ['validation.isSuccessful', 'true'], ['validation.restore', []], ['validation.build', 1],
  ['validation.test.status', 'FutureStatus'], ['validation.test.status', 0], ['validation.test.isSuccess', 'true'],
  ['validation.test.isSuccess', false], ['validation.test.exitCode', marker], ['validation.test.exitCode', 0.5],
  ['validation.test.exitCode', 2147483648], ['validation.test.exitCode', -2147483649],
  ['validation.test.standardOutput', {}], ['validation.test.standardError', []], ['validation.test.fileName', {}],
  ['validation.test.arguments', false], ['validation.test.duration', {}], ['validation.qualityGates', []],
  ['validation.qualityGates.security', []], ['validation.qualityGates.security.isSuccess', false],
  ['validation.isSuccessful', false], ['validation.restore', null], ['validation.qualityGates', null],
  ['validation.qualityGates.security', null], ['llmCalls', '3'], ['reviewIterations', -1], ['buildFixIterations', 2147483648],
  ['startedAt', 'not-a-date'], ['completedAt', {}], ['conversationId', '../messages']
];
for (const reader of readers) {
  for (const [path, replacement] of malformed) {
    test(`nested result ${reader} rejects ${path}=${JSON.stringify(replacement)} before presentation or recovery effects`, async () => {
      const h = setup(reader), value = result(); set(value, path, replacement);
      const before = { ui: ui(h), state: h.snapshot(), storage: [...h.storage] };
      h.serve({ ...terminal(), result: value });
      if (reader === 'inspect') await assert.rejects(h.consume(), { name: 'JobSnapshotContractError' });
      else await h.consume();
      assert.equal(h.evaluate('running'), before.state.running);
      assert.equal(h.evaluate('currentJobId'), before.state.jobId);
      assert.equal(h.evaluate('currentResult'), null);
      assert.deepEqual([...h.storage], before.storage);
      assert.deepEqual(ui(h), before.ui);
      assert.equal(h.document.querySelector('#downloadButton').disabled, true);
      assert.equal(h.rendered.length, 0); assert.equal(h.requests.length, 1);
      assert.equal(h.evaluate('completingJob'), null);
      if (reader !== 'inspect') {
        assert.match(h.snapshot().toast, /Job/);
        assert.ok(!h.snapshot().toast.includes(marker));
      }
    });
  }
  test(`nested result ${reader} renders valid fields and escaped quality gates via native HTTP`, async () => {
    const h = setup(reader), value = result(); value.validation.qualityGates = { [marker]: command() };
    h.serve({ ...terminal(), result: value }); await h.consume(); await flush();
    assert.equal(h.rendered.length, 1); assert.equal(h.evaluate('currentResult.runId'), value.runId);
    assert.equal(h.document.querySelector('#resultTitle').textContent, '自动开发完成');
    const html = h.document.querySelector('#validationCards').innerHTML;
    assert.equal((html.match(/class="validation-card"/g) || []).length, 4);
    assert.ok(html.includes('&lt;img')); assert.ok(!html.includes('<img'));
    assert.ok(h.document.querySelector('#changeSets').innerHTML.includes('operation update'));
    assert.equal(h.document.querySelector('#downloadButton').disabled, false);
    assert.ok(!h.storage.has(activeKey)); assert.equal(h.storage.get(lastKey), oldJob);
    if (!reader.startsWith('restore-')) assert.match(h.snapshot().toast, /成功完成/);
  });
  for (const missing of ['all validation', 'aggregate', 'quality gates', 'restore']) {
    test(`nested result ${reader} never reports success with missing ${missing}`, async () => {
      const h = setup(reader), value = result();
      if (missing === 'all validation') delete value.validation;
      else if (missing === 'aggregate') delete value.validation.isSuccessful;
      else if (missing === 'quality gates') { delete value.validation.qualityGates; value.validation.isSuccessful = false; }
      else { delete value.validation.restore; value.validation.isSuccessful = false; }
      h.serve({ ...terminal(), result: value }); await h.consume();
      assert.equal(h.rendered.length, 1);
      assert.equal(h.document.querySelector('#resultTitle').textContent, '工作流未完全通过');
      assert.ok(!h.document.querySelector('#metricGrid').innerHTML.includes('质量门禁通过'));
      if (!reader.startsWith('restore-')) {
        assert.ok(!h.snapshot().toast.includes('成功完成'));
        assert.notEqual(h.document.querySelector('#sideStatus').textContent, '执行成功');
      }
    });
  }
}
for (const [path, replacement] of malformed) {
  test(`nested result direct rendering rejects ${path}=${JSON.stringify(replacement)} atomically`, () => {
    const h = setup(), value = result(), before = ui(h); set(value, path, replacement);
    assert.throws(() => h.nativeRenderResult(value), { name: 'JobSnapshotContractError' });
    assert.deepEqual(ui(h), before); assert.equal(h.requests.length, 0);
  });
}
for (const status of ['Failed', 'TimedOut', 'Cancelled', 'Rejected', 'Skipped']) {
  test(`nested result ${status} additional quality gate cannot be masked by successful standard commands`, async () => {
    const h = setup(), value = result();
    value.validation.qualityGates.security = command(status); value.validation.isSuccessful = false;
    h.serve({ ...terminal(), result: value }); await h.consume();
    assert.equal(h.rendered.length, 1);
    assert.equal(h.document.querySelector('#resultTitle').textContent, '工作流未完全通过');
    assert.ok(h.document.querySelector('#validationCards').innerHTML.includes(`<span class="failed">${status}</span>`));
    assert.ok(!h.snapshot().toast.includes('成功完成'));
  });
}
for (const gates of [null, { missing: null }, {}]) {
  test(`nested result accepts server-shaped non-passing or empty quality gates ${JSON.stringify(gates)}`, async () => {
    const h = setup(), value = result(); value.validation.qualityGates = gates;
    value.validation.isSuccessful = gates !== null && Object.keys(gates).length === 0;
    h.serve({ ...terminal(), result: value }); await h.consume();
    assert.equal(h.rendered.length, 1);
    assert.equal(h.document.querySelector('#resultTitle').textContent,
      value.validation.isSuccessful ? '自动开发完成' : '工作流未完全通过');
    if (gates?.missing === null) assert.ok(h.document.querySelector('#validationCards').innerHTML.includes('NOT RUN'));
  });
}
for (const operation of ['Create', 'Update', 'Delete']) {
  test(`nested result accepts canonical ${operation} operation`, () => {
    const h = setup(), value = result(); value.changes[0].changes[0].operation = operation;
    h.nativeRenderResult(value);
    assert.ok(h.document.querySelector('#changeSets').innerHTML.includes(`operation ${operation.toLowerCase()}`));
  });
}
for (const exitCode of [-2147483648, -1, 0, 2147483647, null]) {
  test(`nested result preserves nullable signed Int32 exit code ${exitCode}`, () => {
    const h = setup(), value = result(); value.validation.test.exitCode = exitCode;
    h.nativeRenderResult(value);
    assert.ok(h.document.querySelector('#validationCards').innerHTML.includes(`EXIT ${exitCode ?? '-'}`));
  });
}
test('nested result component renderers escape exit code and restrict operation class even without preflight', () => {
  const h = setup(), value = result(); value.changes[0].changes[0].operation = 'Update" onmouseover="UNSAFE';
  h.context.renderChanges(value.changes);
  const changes = h.document.querySelector('#changeSets').innerHTML;
  assert.ok(changes.includes('class="operation unknown"')); assert.ok(!changes.includes('onmouseover="UNSAFE'));
  value.validation.test.exitCode = marker; h.context.renderValidation(value.validation);
  assert.ok(!h.document.querySelector('#validationCards').innerHTML.includes('<img'));
});
test('nested result contradictory command flag never gets a green component status', () => {
  const h = setup(), value = command('Failed'); value.isSuccess = true;
  h.context.renderValidation({ test: value });
  assert.ok(h.document.querySelector('#validationCards').innerHTML.includes('<span class="failed">Failed</span>'));
});
test('nested result legacy minimal projection is displayable but never affirmative evidence', () => {
  const h = setup(); h.nativeRenderResult(terminal().result);
  assert.equal(h.document.querySelector('#resultTitle').textContent, '工作流未完全通过');
});
test('nested result finite deterministic scores reject Infinity before rendering', () => {
  const h = setup(), value = result(); value.patchSelections[0].candidates[0].deterministicScore = Infinity;
  assert.throws(() => h.nativeRenderResult(value), { name: 'JobSnapshotContractError' });
});
for (const reader of readers) {
  test(`nested result ${reader} ignores stale malformed response before validation and presentation`, async () => {
    const h = setup(reader), pending = deferred(); h.context.fetch = () => pending.promise;
    const completion = h.consume(); await flush(); h.replace(newJob);
    const before = { state: h.snapshot(), ui: ui(h), storage: [...h.storage] };
    const value = result(); value.changes = [null]; pending.resolve(reply({ ...terminal(), result: value }));
    await completion;
    assert.deepEqual(h.snapshot(), before.state); assert.deepEqual(ui(h), before.ui); assert.deepEqual([...h.storage], before.storage);
  });
}

for (const [status, isSuccess] of [['Failed', true], ['Succeeded', false]]) {
  test(`nested result rejects contradictory ${status}/${isSuccess} independently of negative aggregate`, async () => {
    const h = setup(), value = result(); value.validation.test.status = status;
    value.validation.test.isSuccess = isSuccess; value.validation.isSuccessful = false;
    h.serve({ ...terminal(), result: value }); await h.consume();
    assert.equal(h.rendered.length, 0); assert.equal(h.storage.get(activeKey), oldJob);
    assert.equal(h.evaluate('currentResult'), null); assert.match(h.snapshot().toast, /Job/);
  });
}
for (const missing of ['isSuccess', 'status']) {
  test(`nested result rejects missing command ${missing} with negative aggregate`, async () => {
    const h = setup(), value = result(); delete value.validation.test[missing]; value.validation.isSuccessful = false;
    h.serve({ ...terminal(), result: value }); await h.consume();
    assert.equal(h.rendered.length, 0); assert.equal(h.storage.get(activeKey), oldJob); assert.match(h.snapshot().toast, /Job/);
  });
}
for (const missing of ['qualityGates', 'restore', 'build', 'test']) {
  test(`nested result rejects affirmative aggregate with missing ${missing}`, async () => {
    const h = setup(), value = result(); delete value.validation[missing];
    h.serve({ ...terminal(), result: value }); await h.consume();
    assert.equal(h.rendered.length, 0); assert.equal(h.storage.get(activeKey), oldJob); assert.match(h.snapshot().toast, /Job/);
  });
}
for (const reader of readers) {
  test(`nested result ${reader} validates nonterminal results before any read side effects`, async () => {
    const h = setup(reader), value = result(); value.changes = [null];
    const before = { ui: ui(h), storage: [...h.storage], jobId: h.evaluate('currentJobId') };
    h.serve({ ...terminal(), status: 'Running', isTerminal: false, result: value });
    if (reader === 'inspect') await assert.rejects(h.consume(), { name: 'JobSnapshotContractError' });
    else await h.consume();
    assert.equal(h.rendered.length, 0); assert.deepEqual(ui(h), before.ui);
    assert.deepEqual([...h.storage], before.storage); assert.equal(h.evaluate('currentJobId'), before.jobId);
  });
  test(`nested result ${reader} can re-read corrected result after rejecting malformed data`, async () => {
    const h = setup(reader), invalid = result(); invalid.reviews = [null];
    h.serve({ ...terminal(), result: invalid });
    if (reader === 'inspect') await assert.rejects(h.consume(), { name: 'JobSnapshotContractError' });
    else await h.consume();
    assert.equal(h.rendered.length, 0); assert.equal(h.storage.get(lastKey), oldJob);
    if (reader !== 'restore-last') assert.equal(h.storage.get(activeKey), oldJob);
    h.serve({ ...terminal(), result: result() }); await h.consume();
    assert.equal(h.rendered.length, 1); assert.equal(h.document.querySelector('#resultTitle').textContent, '自动开发完成');
    assert.ok(!h.storage.has(activeKey));
  });
}
test('nested result displays default failed server result with null command evidence', async () => {
  const h = setup(), value = { ...terminal().result, status: 'Failed', plan: null, changes: [], reviews: [], patchSelections: [],
    completedAt: null, validation: { isSuccessful: false, restore: null, build: null, test: null, qualityGates: {} } };
  h.serve({ ...terminal(), status: 'Failed', result: value }); await h.consume();
  assert.equal(h.rendered.length, 1); assert.equal(h.document.querySelector('#resultTitle').textContent, '工作流未完全通过');
  assert.equal((h.document.querySelector('#validationCards').innerHTML.match(/NOT RUN/g) || []).length, 3);
});
test('nested result failed Run cannot inherit successful Job or validation presentation', async () => {
  const h = setup(), value = result(); value.status = 'Failed';
  h.serve({ ...terminal(), result: value }); await h.consume();
  assert.equal(h.rendered.length, 1); assert.equal(h.document.querySelector('#resultTitle').textContent, '工作流未完全通过');
  assert.ok(!h.document.querySelector('#metricGrid').innerHTML.includes('质量门禁通过'));
  assert.ok(!h.snapshot().toast.includes('成功完成'));
});
test('nested result validator is read-only and leaves unused export metadata intact', () => {
  const h = setup(), value = result(); value.approval = { unused: { arbitrary: marker } };
  const before = JSON.stringify(value); h.nativeRenderResult(value);
  assert.equal(JSON.stringify(value), before);
});

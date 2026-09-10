const assert = require('node:assert/strict');
const { test, harness, deferred, flush, oldJob, newJob, jobSnapshot, terminal,
  streamFixture, response } = require('./browser_control_plane_harness.cjs');
const activeKey = 'coding-agent:active-job';
const lastKey = 'coding-agent:last-job';
const resultId = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc';
const readers = ['inspect', 'complete', 'restore-active', 'restore-last'];

function jsonResponse(body, contentType = 'application/json; charset=utf-8', status = 200) {
  return { ok: status >= 200 && status < 300, status,
    headers: new Headers({ 'content-type': contentType }), text: async () => body };
}

function readerHarness(reader) {
  const h = harness();
  const streams = [];
  const requests = [];
  h.context.replaceApiCredential('snapshot-fixture-credential-never-sent-to-network');
  h.context.fetchJson = h.nativeFetchJson;
  h.storage.clear();
  h.storage.set(lastKey, oldJob);
  if (reader !== 'restore-last') h.storage.set(activeKey, oldJob);
  if (reader.startsWith('restore-')) h.evaluate('running = false; currentJobId = null;');
  h.context.consumeJobEvents = async (...args) => streams.push(args);
  const consume = () => reader === 'inspect' ? h.context.inspectJob(oldJob)
    : reader === 'complete' ? h.context.completeJob(oldJob) : h.context.restoreTabState();
  const serve = (body, contentType, status) => {
    h.context.fetch = async (url, options) => {
      assert.equal(url, `/api/jobs/${oldJob}`);
      assert.equal(options.method || 'GET', 'GET');
      requests.push(url);
      return jsonResponse(body, contentType, status);
    };
  };
  return { ...h, consume, serve, streams, requests };
}

const invalid = [
  ['empty body', ''], ['broken JSON', '{'], ['HTML success', '<html>proxy error</html>', 'text/html'],
  ...[
    ['null root', null], ['array root', []], ['scalar root', true], ['empty object', {}],
    ['missing Job ID', { ...terminal(), jobId: undefined }],
    ['foreign Job ID', terminal(newJob)],
    ['path-shaped Job ID', { ...terminal(), jobId: '../conversations' }],
    ['whitespace Job ID', { ...terminal(), jobId: ` ${oldJob}` }],
    ['newline Job ID', { ...terminal(), jobId: `${oldJob}\n` }],
    ['foreign nonterminal Job ID', jobSnapshot(newJob)],
    ['numeric Job ID', { ...terminal(), jobId: 1 }],
    ['unknown status', { ...terminal(), status: 'FutureTerminal' }],
    ['unknown nonterminal status', jobSnapshot(oldJob, 'FutureRunning')],
    ['numeric status', { ...terminal(), status: 3 }],
    ['noncanonical enum casing', { ...terminal(), status: 'succeeded' }],
    ['missing terminal flag', { ...terminal(), isTerminal: undefined }],
    ['string terminal flag', { ...terminal(), isTerminal: 'false' }],
    ['nonterminal declared terminal', { ...terminal(), status: 'Running' }],
    ['terminal declared running', { ...terminal(), isTerminal: false }],
    ['array result', { ...terminal(), result: [] }],
    ['scalar result', { ...terminal(), result: 'completed' }],
    ['missing result', { ...terminal(), result: undefined }],
    ['missing result identity', { ...terminal(), result: { status: 'Succeeded' } }],
    ['invalid result identity', { ...terminal(), result: { runId: '../messages', status: 'Succeeded' } }],
    ['missing result status', { ...terminal(), result: { runId: resultId } }],
    ['unknown result status', { ...terminal(), result: { runId: resultId, status: 'FutureStatus' } }],
    ['invalid message type', { ...terminal(), currentMessage: {} }],
    ['invalid failure type', { ...terminal(), failureReason: {} }]
  ].map(([name, value]) => [name, JSON.stringify(value)])
];

for (const reader of readers) {
  for (const [name, body, contentType] of invalid) {
    test(`${reader} rejects ${name} without accepting status or losing recovery`, async () => {
      const h = readerHarness(reader);
      const before = { running: h.evaluate('running'), jobId: h.evaluate('currentJobId'), storage: [...h.storage] };
      h.serve(body, contentType);
      if (reader === 'inspect') await assert.rejects(h.consume(), { name: 'JobSnapshotContractError' });
      else await h.consume();
      assert.equal(h.evaluate('running'), before.running);
      assert.equal(h.evaluate('currentJobId'), before.jobId);
      assert.deepEqual([...h.storage], before.storage);
      assert.equal(h.rendered.length, 0);
      assert.equal(h.streams.length, 0);
      assert.equal(h.requests.length, 1);
      assert.equal(h.evaluate('apiCredential'), 'snapshot-fixture-credential-never-sent-to-network');
      assert.equal(h.evaluate('completingJob'), null);
      if (reader !== 'inspect') assert.match(h.snapshot().toast, /Job/);
    });
  }
}

for (const status of ['Queued', 'Running', 'AwaitingApproval', 'Succeeded', 'Failed', 'Cancelled', 'ApprovalIntegrating', 'Rejecting']) {
  test(`valid ${status} snapshot preserves the server terminal contract`, async () => {
    const h = readerHarness('inspect');
    const job = jobSnapshot(oldJob, status, status === 'Succeeded' ? terminal().result : null);
    h.serve(JSON.stringify(job));
    let observed;
    await assert.doesNotReject(async () => { observed = await h.consume(); });
    assert.equal(observed, job.isTerminal);
    assert.equal(h.evaluate('running'), !job.isTerminal);
    assert.equal(h.storage.has(activeKey), !job.isTerminal);
    assert.equal(h.rendered.length, status === 'Succeeded' ? 1 : 0);
  });
}

for (const reader of readers) {
  test(`${reader} accepts matching GUID casing and forward-compatible metadata`, async () => {
    const h = readerHarness(reader);
    h.serve(JSON.stringify({ ...terminal(oldJob.toUpperCase()), futureMetadata: { version: 1 } }));
    await h.consume();
    assert.equal(h.rendered.length, 1);
    assert.equal(h.rendered[0].runId, resultId);
    assert.equal(h.storage.has(activeKey), false);
  });
  for (const phase of ['headers', 'body']) {
    test(`${reader} ignores an obsolete malformed ${phase} response before schema effects`, async () => {
      const h = readerHarness(reader);
      const pending = deferred();
      h.context.fetch = async () => phase === 'headers' ? pending.promise
        : { ...jsonResponse(''), text: () => pending.promise };
      const reading = h.consume();
      await flush();
      if (reader.startsWith('restore-')) h.context.startRunUi();
      h.replace(newJob);
      const before = { ...h.snapshot(), storage: [...h.storage], streams: h.streams.slice() };
      pending.resolve(phase === 'headers' ? jsonResponse('{') : '{');
      await assert.doesNotReject(reading);
      assert.deepEqual({ ...h.snapshot(), storage: [...h.storage], streams: h.streams.slice() }, before);
    });
  }
}

for (const reader of ['complete', 'restore-active', 'restore-last']) {
  test(`${reader} can explicitly recover after a malformed current response`, async () => {
    const h = readerHarness(reader);
    h.serve(JSON.stringify(terminal(newJob)));
    await h.consume();
    assert.equal(h.rendered.length, 0);
    h.serve(JSON.stringify(terminal()));
    await h.consume();
    assert.equal(h.rendered.length, 1);
    assert.equal(h.storage.has(activeKey), false);
  });
}

test('invalid active snapshot must not fall back to unrelated history or erase its recovery key', async () => {
  const h = readerHarness('restore-active');
  h.storage.set(lastKey, newJob);
  let requests = 0;
  h.context.fetch = async () => { requests += 1; return jsonResponse(JSON.stringify(terminal(newJob))); };
  assert.equal(await h.consume(), false);
  assert.equal(requests, 1);
  assert.equal(h.storage.get(activeKey), oldJob);
  assert.equal(h.storage.get(lastKey), newJob);
  assert.equal(h.rendered.length, 0);
});

test('known completion snapshots cannot bypass identity validation', async () => {
  const h = readerHarness('complete');
  await h.context.completeJob(oldJob, terminal(newJob));
  assert.equal(h.rendered.length, 0);
  assert.equal(h.storage.get(activeKey), oldJob);
  assert.equal(h.evaluate('running'), true);
});

test('invalid snapshot after SSE EOF pauses protocol retries without cancelling the backend Job', async () => {
  const h = harness();
  const f = streamFixture([Promise.resolve({ done: true })]);
  h.context.apiFetch = async () => response(f.stream);
  h.context.fetchJson = async () => terminal(newJob);
  const consuming = h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
  await flush();
  try {
    assert.equal(h.evaluate('running'), true);
    assert.equal(h.storage.get(activeKey), oldJob);
    assert.equal(h.rendered.length, 0);
    assert.equal(h.evaluate('eventStreamReconnectWait'), null);
    assert.match(h.snapshot().log, /暂停/);
    assert.equal(f.stats.released, 1);
  } finally {
    h.context.stopJobEvents();
    await consuming;
  }
});

test('completion protocol failure disarms an already pending reconnect without losing Job recovery', async () => {
  const h = readerHarness('complete');
  const waiting = h.context.waitForEventStreamReconnect(1000, h.evaluate('eventStreamGeneration'));
  await h.context.completeJob(oldJob, terminal(newJob));
  try {
    assert.equal(h.evaluate('eventStreamReconnectWait'), null);
    assert.equal(h.evaluate('running'), true);
    assert.equal(h.storage.get(activeKey), oldJob);
    assert.equal(h.rendered.length, 0);
  } finally {
    h.context.stopJobEvents();
    await waiting;
  }
});

// Check the checked-in server enum declarations as well as concrete HTTP examples.
// This is contract drift detection, not execution of the .NET serializer.
test('validator accepts every declared server Job and Run status without changing the snapshot', () => {
  const fs = require('node:fs');
  const path = require('node:path');
  const domain = path.resolve(__dirname, '../../../src/CodingAgent.Domain/Models');
  const values = (file, name) => {
    const source = fs.readFileSync(path.join(domain, file), 'utf8');
    const match = source.match(new RegExp(`enum ${name}\\s*\\{([^}]+)\\}`));
    assert.ok(match, `Expected declared ${name}`);
    return match[1].split(',').map(value => value.trim()).filter(Boolean);
  };
  const jobStatuses = values('AgentJob.cs', 'AgentJobStatus');
  const runStatuses = values('Enums.cs', 'AgentRunStatus');
  assert.equal(jobStatuses.length, 8);
  assert.equal(runStatuses.length, 12);
  const h = harness();
  assert.equal(typeof h.context.validateJobSnapshot, 'function');
  for (const jobStatus of jobStatuses) {
    for (const runStatus of runStatuses) {
      const job = jobSnapshot(oldJob, jobStatus, { runId: resultId, status: runStatus });
      const before = JSON.stringify(job);
      assert.doesNotThrow(() => assert.equal(h.context.validateJobSnapshot(job, oldJob), job));
      assert.equal(JSON.stringify(job), before);
    }
  }
});

for (const expected of [newJob, '', oldJob + '\n', 1, null]) {
  test(`invalid requested Job identity cannot authorize a valid snapshot (${JSON.stringify(expected)})`, () => {
    const h = harness();
    assert.throws(() => h.context.validateJobSnapshot(terminal(), expected), { name: 'JobSnapshotContractError' });
  });
}

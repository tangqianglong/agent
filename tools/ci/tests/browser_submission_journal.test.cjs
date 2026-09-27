const assert = require('node:assert/strict');
const { test, harness, deferred, flush, submissionJob, oldJob, newJob } = require('./browser_control_plane_harness.cjs');
const key = 'coding-agent:submission-journal';
const activeKey = 'coding-agent:active-job';
const lastKey = 'coding-agent:last-job';
const guid = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;
const fixtureKey = '01234567-89ab-4cde-8fab-0123456789ab';
const credential = 'fixture-secret-must-not-be-journaled';
const secret = 'fixture-server-secret-must-not-render';
function record(operation = 'create', phase = 'pending') {
  return { version: 1, operation, idempotencyKey: fixtureKey, parentJobId: operation === 'retry' ? oldJob : null,
    phase, jobId: phase === 'accepted' ? newJob : null };
}
function journal(h) {
  const raw = h.storage.get(key);
  assert.equal(typeof raw, 'string', 'A durable journal must exist');
  assert.ok(raw.length <= 512);
  return JSON.parse(raw);
}
function reply(operation, status = 202) {
  return { ok: status >= 200 && status < 300, status,
    headers: new Headers({ 'content-type': 'application/json', 'Idempotency-Replayed': 'false' }),
    text: async () => JSON.stringify(status === 202 ? submissionJob(newJob, operation === 'retry' ? oldJob : null) : { detail: secret }) };
}
function setup(operation = 'create', initialStorage) {
  const h = harness();
  h.context.stopRunUi(true);
  h.storage.clear();
  h.storage.set(lastKey, oldJob);
  if (initialStorage !== undefined) h.storage.set(key, initialStorage);
  h.context.replaceApiCredential(credential);
  h.context.fetchJson = h.nativeFetchJson;
  h.evaluate(`elements.task.value = 'test task'; elements.projectPath.value = 'fixture-project';
    elements.parallelism.value = '1'; elements.candidateCount.value = '1';`);
  const requests = [];
  const streams = [];
  h.context.consumeJobEvents = async (...args) => streams.push(args);
  let handler = async () => reply(operation);
  h.context.fetch = async (url, options) => { requests.push({ url, options }); return handler(url, options); };
  const start = () => {
    if (operation !== 'create') return h.context.retryLastJob();
    // Model fresh operator input for each explicit form submission, not proof replay.
    h.document.querySelector('#sourceBindingSignatureInput').value = 'v1=' + 'a'.repeat(64);
    return h.context.runAgent({ preventDefault() {} });
  };
  return { ...h, start, requests, streams, serve: fn => { handler = fn; } };
}
function locked(h) {
  assert.equal(h.evaluate('running'), true);
  assert.equal(h.evaluate('jobAssignmentPending'), true);
  assert.equal(h.document.querySelector('#runButton').disabled, true);
  assert.equal(h.document.querySelector('#cancelButton').disabled, true);
  assert.equal(h.rendered.length, 0);
}
function cold(storage) {
  const h = harness({ initialStorage: storage, activateInitialJob: false });
  const calls = [];
  h.context.fetchJson = h.nativeFetchJson;
  h.context.fetch = async (...args) => { calls.push(args); throw new Error('Unexpected recovery mutation'); };
  h.calls = calls;
  return h;
}
for (const operation of ['create', 'retry']) {
  test(`${operation} persists bounded non-secret key before dispatch and checkpoints acceptance before binding`, async () => {
    const h = setup(operation), pending = deferred();
    h.serve(async (url, options) => {
      const saved = journal(h);
      assert.equal(saved.phase, 'pending');
      assert.equal(saved.operation, operation);
      assert.equal(saved.parentJobId, operation === 'retry' ? oldJob : null);
      assert.deepEqual(Object.keys(saved).sort(), ['version', 'operation', 'idempotencyKey', 'parentJobId', 'phase', 'jobId'].sort());
      assert.match(saved.idempotencyKey, guid);
      assert.equal(new Headers(options.headers).get('Idempotency-Key'), saved.idempotencyKey);
      assert.equal(new Headers(options.headers).get('Authorization'), `Bearer ${credential}`);
      assert.equal(url, operation === 'create' ? '/api/jobs' : `/api/jobs/${oldJob}/retry`);
      assert.equal(h.storage.get(key).includes(credential), false);
      assert.equal(h.storage.get(key).includes('test task'), false);
      assert.equal(h.storage.get(key).includes('fixture-project'), false);
      return pending.promise;
    });
    const submitting = h.start();
    const before = journal(h);
    await h.start();
    assert.equal(h.requests.length, 1);
    pending.resolve(reply(operation));
    await submitting;
    assert.deepEqual(journal(h), { ...before, phase: 'accepted', jobId: newJob });
    assert.equal(h.evaluate('currentJobId'), newJob);
    assert.equal(h.storage.get(lastKey), newJob);
    assert.equal(h.streams.length, 1);
  });
  test(`${operation} uses a new key only for a new explicit submission after known acceptance`, async () => {
    const h = setup(operation);
    await h.start();
    const first = journal(h).idempotencyKey;
    h.context.stopRunUi(true);
    // A retry's next predecessor is the previously accepted successor.
    h.serve(async () => ({ ...reply(operation), text: async () => JSON.stringify(submissionJob(
      'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb', operation === 'retry' ? newJob : null)) }));
    await h.start();
    assert.notEqual(journal(h).idempotencyKey, first);
    assert.equal(h.requests.length, 2);
  });
  for (const outcome of ['network', 'body-read', 'malformed', 408, 409, 422, 500, 502, 503, 504]) {
    test(`${operation}/${outcome} remains uncertain across reload, credentials and lifecycle reset without a second POST`, async () => {
      const h = setup(operation);
      h.serve(async () => {
        if (outcome === 'network') throw new TypeError(secret);
        if (outcome === 'body-read') return { ...reply(operation), text: async () => { throw new Error(secret); } };
        if (outcome === 'malformed') return { ...reply(operation), text: async () => '{' };
        return reply(operation, outcome);
      });
      await h.start();
      locked(h);
      assert.equal(journal(h).phase, 'pending');
      assert.equal(h.evaluate('currentJobId'), oldJob);
      assert.equal(h.streams.length, 0);
      assert.equal(h.snapshot().log.includes(secret), false);
      assert.equal(h.snapshot().toast.includes(secret), false);
      const saved = [...h.storage];
      h.context.stopRunUi(false);
      h.context.replaceApiCredential('different-owner-credential');
      await h.start();
      locked(h);
      assert.equal(h.requests.length, 1);
      assert.deepEqual([...h.storage], saved);
      const reloaded = cold(saved);
      locked(reloaded);
      reloaded.context.replaceApiCredential('different-owner-credential');
      assert.equal(await reloaded.context.restoreTabState(), false);
      await reloaded.context.runAgent({ preventDefault() {} });
      await reloaded.context.retryLastJob();
      assert.equal(reloaded.calls.length, 0);
      assert.deepEqual([...reloaded.storage], saved);
    });
  }
  for (const status of [400, 401, 403, 404, 429]) {
    test(`${operation} confirmed pre-admission HTTP${status} clears only its pending journal and never auto-resubmits`, async () => {
      const h = setup(operation);
      let sentKey;
      h.serve(async (url, options) => { sentKey = new Headers(options.headers).get('Idempotency-Key'); return reply(operation, status); });
      await h.start();
      assert.match(sentKey || '', guid);
      assert.equal(h.storage.has(key), false);
      assert.equal(h.evaluate('running'), false);
      assert.equal(h.requests.length, 1);
      assert.equal(h.storage.get(lastKey), oldJob);
      h.context.replaceApiCredential('explicit-new-credential');
      h.serve(async () => reply(operation));
      await h.start();
      assert.equal(h.requests.length, 2);
      assert.notEqual(journal(h).idempotencyKey, sentKey);
    });
  }
  for (const mode of ['read-throws', 'write-throws', 'write-silent', 'readback-missing', 'crypto-missing', 'crypto-throws', 'crypto-invalid']) {
    test(`${operation} refuses dispatch when pending journal or secure key cannot be established (${mode})`, async () => {
      const h = setup(operation), storage = h.context.window.sessionStorage;
      const get = storage.getItem, set = storage.setItem;
      let written = false;
      if (mode === 'read-throws') storage.getItem = k => { if (k === key) throw new Error(secret); return get(k); };
      if (mode === 'write-throws') storage.setItem = (k, v) => { if (k === key) throw new Error(secret); set(k, v); };
      if (mode === 'write-silent') storage.setItem = (k, v) => { if (k !== key) set(k, v); };
      if (mode === 'readback-missing') {
        storage.setItem = (k, v) => { written = true; set(k, v); };
        storage.getItem = k => written && k === key ? null : get(k);
      }
      if (mode.startsWith('crypto')) h.context.crypto = mode === 'crypto-missing' ? undefined : {
        randomUUID() { if (mode === 'crypto-throws') throw new Error(secret); return 'unsafe-key'; }
      };
      await h.start();
      locked(h);
      assert.equal(h.requests.length, 0);
      assert.equal(h.streams.length, 0);
      assert.equal(h.evaluate('currentJobId'), oldJob);
      assert.equal(h.storage.get(lastKey), oldJob);
      assert.equal(h.snapshot().log.includes(secret), false);
      assert.equal(h.snapshot().toast.includes(secret), false);
    });
  }
  for (const mode of ['write-throws', 'write-silent', 'readback-throws', 'foreign-journal']) {
    test(`${operation} cannot bind a valid Job without an owned verified acceptance checkpoint (${mode})`, async () => {
      const h = setup(operation), pending = deferred();
      h.serve(async () => pending.promise);
      const submitting = h.start();
      const saved = journal(h);
      const storage = h.context.window.sessionStorage, set = storage.setItem, get = storage.getItem;
      let wroteAccepted = false;
      if (mode === 'write-throws') storage.setItem = (k, v) => { if (k === key) throw new Error(secret); set(k, v); };
      if (mode === 'write-silent') storage.setItem = (k, v) => { if (k !== key) set(k, v); };
      if (mode === 'readback-throws') {
        storage.setItem = (k, v) => { if (k === key) wroteAccepted = true; set(k, v); };
        storage.getItem = k => k === key && wroteAccepted ? (() => { throw new Error(secret); })() : get(k);
      }
      if (mode === 'foreign-journal') h.storage.set(key, JSON.stringify({ ...saved, idempotencyKey: fixtureKey }));
      const before = h.storage.get(key);
      pending.resolve(reply(operation));
      await submitting;
      locked(h);
      assert.equal(h.evaluate('currentJobId'), oldJob);
      assert.equal(h.storage.get(lastKey), oldJob);
      assert.equal(h.streams.length, 0);
      if (mode === 'foreign-journal') assert.equal(h.storage.get(key), before);
    });
  }
  for (const mode of ['throws', 'silent', 'foreign-journal']) {
    test(`${operation} rejection cannot unlock while its journal removal is unverified (${mode})`, async () => {
      const h = setup(operation), pending = deferred();
      h.serve(async () => pending.promise);
      const submitting = h.start();
      journal(h);
      const storage = h.context.window.sessionStorage;
      if (mode === 'throws') storage.removeItem = () => { throw new Error(secret); };
      if (mode === 'silent') storage.removeItem = () => {};
      if (mode === 'foreign-journal') h.storage.set(key, JSON.stringify(record()));
      const before = h.storage.get(key);
      pending.resolve(reply(operation, 400));
      await submitting;
      locked(h);
      assert.equal(h.storage.get(key), before);
      assert.equal(h.requests.length, 1);
    });
  }
  test(`${operation} acceptance journal recovers after optional history writes fail`, async () => {
    const h = setup(operation), storage = h.context.window.sessionStorage, set = storage.setItem;
    storage.setItem = (k, v) => { if ([activeKey, lastKey].includes(k)) throw new Error(secret); set(k, v); };
    await h.start();
    assert.equal(journal(h).phase, 'accepted');
    assert.equal(h.storage.get(lastKey), oldJob);
    const reloaded = cold([...h.storage]);
    assert.equal(reloaded.evaluate('running'), false);
    const streams = [];
    reloaded.context.consumeJobEvents = async (...args) => streams.push(args);
    reloaded.context.fetch = async (url, options) => {
      reloaded.calls.push({ url, method: options.method || 'GET' });
      assert.equal(url, `/api/jobs/${newJob}`);
      return reply(operation);
    };
    assert.equal(await reloaded.context.restoreTabState(), true);
    assert.equal(reloaded.evaluate('currentJobId'), newJob);
    assert.equal(streams.length, 1);
    assert.deepEqual(reloaded.calls, [{ url: `/api/jobs/${newJob}`, method: 'GET' }]);
  });
}
const corrupt = [
  '', '{', 'null', '[]', 'x'.repeat(513),
  JSON.stringify(record()) + ' ', JSON.stringify(record(), null, 2),
  JSON.stringify(record()).replace('{', '{"phase":"accepted",'),
  JSON.stringify({ ...record(), version: 2 }),
  JSON.stringify({ ...record(), extra: 'secret' }),
  JSON.stringify({ ...record(), idempotencyKey: 'unsafe' }),
  JSON.stringify({ ...record(), operation: 'future' }),
  JSON.stringify({ ...record(), phase: 'future' }),
  JSON.stringify({ ...record(), parentJobId: oldJob }),
  JSON.stringify({ ...record('retry'), parentJobId: null }),
  JSON.stringify({ ...record(), jobId: newJob }),
  JSON.stringify({ ...record('create', 'accepted'), jobId: '../unsafe' }),
  JSON.stringify({ ...record('retry', 'accepted'), jobId: oldJob })
];
for (const [index, raw] of corrupt.entries()) {
  test(`cold startup protects corrupt journal variant${index} instead of restoring unrelated history`, async () => {
    const h = cold([[key, raw], [activeKey, oldJob], [lastKey, oldJob]]);
    locked(h);
    assert.equal(await h.context.restoreTabState(), false);
    assert.equal(h.calls.length, 0);
    assert.equal(h.storage.get(key), raw);
  });
}
test('cold startup without a journal leaves the console available', () => {
  const h = cold([]);
  assert.equal(h.evaluate('running'), false);
  assert.equal(h.storage.has(key), false);
});
test('corrupt journal introduced before idle restoration prevents a historical GET', async () => {
  const h = cold([[lastKey, oldJob]]);
  h.storage.set(key, '{');
  assert.equal(await h.context.restoreTabState(), false);
  locked(h);
  assert.equal(h.calls.length, 0);
});

// Observe actual side effects without throwing inside optional best-effort storage
// writes: those deliberately catch failures, which must not swallow test assertions.
for (const operation of ['create', 'retry']) {
  test(`${operation} verifies acceptance before conversation, history, Job ownership and stream side effects`, async () => {
    const h = setup(operation), observations = [];
    const storage = h.context.window.sessionStorage, get = storage.getItem, set = storage.setItem;
    let acceptedReadbacks = 0;
    const observe = effect => observations.push({ effect, journal: journal(h), acceptedReadbacks });
    storage.getItem = k => {
      const value = get(k);
      if (k === key && value && JSON.parse(value).phase === 'accepted') acceptedReadbacks += 1;
      return value;
    };
    storage.setItem = (k, v) => {
      if (['coding-agent:conversation-id', activeKey, lastKey].includes(k)) observe(k);
      set(k, v);
    };
    const field = h.document.querySelector('#conversationIdInput');
    let conversation = field.value;
    Object.defineProperty(field, 'value', { get: () => conversation, set: value => {
      observe('conversation-field'); conversation = value;
    } });
    h.context.consumeJobEvents = async () => observe('stream');
    await h.start();
    const expected = operation === 'create'
      ? ['conversation-field', 'coding-agent:conversation-id', activeKey, lastKey, 'stream']
      : [activeKey, lastKey, 'stream'];
    assert.deepEqual(observations.map(row => row.effect), expected);
    for (const row of observations) {
      assert.equal(row.journal.phase, 'accepted', `${row.effect} preceded acceptance`);
      assert.equal(row.journal.jobId, newJob);
      assert.ok(row.acceptedReadbacks >= 1, `${row.effect} preceded verified readback`);
    }
  });
}
for (const mode of ['read-throws', 'storage-property-throws']) {
  test(`cold startup locks unreadable storage before health or authentication resolves (${mode})`, async () => {
    const h = harness({ activateInitialJob: false, initialStorage: [[activeKey, oldJob], [lastKey, oldJob]],
      configureStorage(window) {
        if (mode === 'read-throws') window.sessionStorage.getItem = () => { throw new Error(secret); };
        else Object.defineProperty(window, 'sessionStorage', { get() { throw new Error(secret); } });
      } });
    locked(h);
    assert.equal(h.snapshot().log.includes(secret), false);
    assert.equal(h.snapshot().toast.includes(secret), false);
    assert.equal(await h.context.restoreTabState(), false);
    h.context.replaceApiCredential('replacement-credential');
    locked(h);
    h.context.stopRunUi(false);
    assert.equal(await h.context.restoreTabState(), false);
    locked(h);
  });
}

// Accepted-shape corruption must be rejected independently of the pending lock.
// Pending-only fixtures would still lock if canonical/schema validation vanished.
const accepted = record('create', 'accepted');
const corruptAccepted = [
  JSON.stringify(accepted) + ' ', JSON.stringify(accepted, null, 2),
  JSON.stringify(accepted).replace('{', '{"phase":"pending",'),
  JSON.stringify({ ...accepted, extra: true }),
  JSON.stringify({ ...accepted, version: 2 }),
  JSON.stringify({ ...accepted, version: undefined }),
  JSON.stringify({ ...accepted, parentJobId: undefined }),
  JSON.stringify({ ...accepted, idempotencyKey: 'unsafe' }),
  JSON.stringify({ ...accepted, idempotencyKey: '01234567-89ab-1cde-8fab-0123456789ab' }),
  JSON.stringify({ ...accepted, operation: 'future' }),
  JSON.stringify({ ...accepted, parentJobId: oldJob }),
  JSON.stringify({ ...record('retry', 'accepted'), parentJobId: null }),
  JSON.stringify({ ...record('retry', 'accepted'), jobId: oldJob.toUpperCase() }),
  JSON.stringify({ ...accepted, jobId: null })
];
for (const [index, raw] of corruptAccepted.entries()) {
  test(`cold startup rejects accepted-shape journal corruption independently of pending protection variant${index}`, async () => {
    const h = cold([[key, raw], [activeKey, oldJob], [lastKey, oldJob]]);
    locked(h);
    assert.equal(await h.context.restoreTabState(), false);
    assert.equal(h.calls.length, 0);
    assert.equal(h.storage.get(key), raw);
  });
}

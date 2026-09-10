const assert = require('node:assert/strict');
const { test, harness, deferred, flush, oldJob, newJob, terminal, submissionJob } = require('./browser_control_plane_harness.cjs');
const conversationA = 'abcdefab-cdef-4abc-8def-abcdefabcdef';
const conversationB = 'fedcbafe-dcba-4fed-8cba-fedcbafedcba';
const zero = '00000000-0000-0000-0000-000000000000';
const credential = 'conversation-fixture-credential';
const secret = 'STALE_PRIVATE_MESSAGE';
const serverSecret = 'private-upstream-diagnostic';
const types = ['UserRequirement', 'Plan', 'Development', 'Review', 'Validation', 'Integration', 'AgentMessage', 'Error', 'System'];
function message(conversationId = conversationA, sequence = 1, content = secret) {
  return { id: `aaaaaaaa-aaaa-4aaa-8aaa-${String(sequence).padStart(12, '0')}`, conversationId, runId: zero,
    sequence, type: 'AgentMessage', role: 'Developer', recipientRole: null, content, timestamp: '2026-09-10T08:00:00.1234567+00:00' };
}
function reply(body = [message()], status = 200, contentType = 'application/json') {
  return { ok: status >= 200 && status < 300, status, headers: new Headers({ 'content-type': contentType }),
    text: async () => JSON.stringify(body) };
}
function setup() {
  const h = harness();
  h.context.replaceApiCredential(credential);
  h.context.fetchJson = h.nativeFetchJson;
  h.context.consumeJobEvents = async () => {};
  const requests = [];
  let handler = async () => reply();
  h.context.fetch = async (url, options) => { requests.push({ url, options }); return handler(url, options); };
  return { ...h, requests, serve: fn => { handler = fn; },
    read: id => h.context.renderConversation(id),
    view: () => ({ summary: h.document.querySelector('#conversationSummary').textContent,
      html: h.document.querySelector('#conversationMessages').innerHTML }) };
}
function delayed(h, phase, outcome) {
  const gate = deferred();
  const status = typeof outcome === 'number' ? outcome : 200;
  const body = status === 200 ? [message()] : { detail: serverSecret };
  const response = reply(body, status);
  if (phase === 'headers') h.serve(() => gate.promise);
  else h.serve(async () => ({ ...response, text: () => gate.promise }));
  return () => {
    if (outcome === 'transport') gate.reject(new TypeError(serverSecret));
    else {
      const text = outcome === 'malformed' ? '{' : JSON.stringify(body);
      gate.resolve(phase === 'headers' ? { ...response, text: async () => text } : text);
    }
  };
}
for (const type of types) {
  test(`conversation renders declared ${type} entries with empty RunId and escaped free-text roles/content`, async () => {
    const h = setup();
    h.serve(async () => reply([{ ...message(conversationA.toUpperCase(), 8, '<script>content</script>'),
      type, role: '<b>role</b>', recipientRole: '<img recipient>', extraMetadata: 'allowed' }]));
    await h.read(conversationA);
    assert.equal(h.requests.length, 1);
    assert.equal(h.requests[0].url, `/api/conversations/${conversationA}/messages?after=0&limit=100`);
    assert.equal(new Headers(h.requests[0].options.headers).get('Authorization'), `Bearer ${credential}`);
    assert.match(h.view().html, /&lt;script&gt;content&lt;\/script&gt;/);
    assert.match(h.view().html, /&lt;b&gt;role&lt;\/b&gt;/);
    assert.match(h.view().html, /&lt;img recipient&gt;/);
    assert.equal(h.view().html.includes('<script>'), false);
    assert.equal(h.evaluate('currentJobId'), oldJob);
    assert.equal(h.snapshot().credential, credential);
  });
}
test('conversation clears previous private text immediately while a new page is pending', async () => {
  const h = setup();
  await h.read(conversationA);
  assert.ok(h.view().html.includes(secret));
  const finish = delayed(h, 'headers', 'ok');
  const reading = h.read(conversationB);
  assert.equal(h.view().html.includes(secret), false);
  finish(); await reading;
});
for (const phase of ['headers', 'body']) for (const outcome of ['ok', 'malformed', 'transport', 401, 403, 503]) {
  for (const replacement of ['same', 'different', 'none']) {
    test(`obsolete conversation ${phase}/${outcome} cannot overwrite ${replacement} selection or invalidate its credential`, async () => {
      const h = setup(), finish = delayed(h, phase, outcome);
      const reading = h.read(conversationA);
      await flush();
      const nextId = replacement === 'none' ? null : replacement === 'same' ? conversationA : conversationB;
      h.serve(async () => reply([message(nextId, 2, 'CURRENT_MESSAGE')]));
      await h.read(nextId);
      const before = h.view(), state = h.snapshot();
      finish(); await reading;
      assert.deepEqual(h.view(), before);
      assert.deepEqual(h.snapshot(), state);
      assert.equal(h.view().html.includes(secret), false);
      assert.equal(h.view().html.includes(serverSecret), false);
      assert.equal(h.requests[0].options.signal?.aborted, true);
      assert.equal(h.requests.length, replacement === 'none' ? 1 : 2);
    });
  }
  for (const transition of ['start', 'stop', 'bind', 'credential', 'clear-credential']) {
    test(`conversation ${phase}/${outcome} loses ownership after ${transition} without backend mutation`, async () => {
      const h = setup(), finish = delayed(h, phase, outcome);
      const reading = h.read(conversationA);
      await flush();
      if (transition === 'start') h.context.startRunUi();
      if (transition === 'stop') h.context.stopRunUi(true);
      if (transition === 'bind') h.context.beginJob(submissionJob(newJob));
      if (transition === 'credential') h.context.replaceApiCredential('replacement-credential');
      if (transition === 'clear-credential') h.context.replaceApiCredential('');
      const before = h.view(), state = h.snapshot();
      finish(); await reading;
      assert.deepEqual(h.view(), before);
      assert.deepEqual(h.snapshot(), state);
      assert.equal(h.view().html.includes(secret), false);
      assert.equal(h.view().html.includes(serverSecret), false);
      assert.equal(h.requests[0].options.signal?.aborted, true);
      assert.equal(h.requests.length, 1);
    });
  }
}
for (const phase of ['headers', 'body']) {
  for (const replacement of ['job', 'result', 'credential-generation']) {
    test(`conversation ${phase} response checks captured ${replacement} ownership beyond the request token`, async () => {
      const h = setup(), finish = delayed(h, phase, 'ok');
      const reading = h.read(conversationA);
      await flush();
      h.evaluate(replacement === 'job' ? `currentJobId = '${newJob}';` : replacement === 'result' ? 'currentResult = {};' : 'apiCredentialGeneration += 1;');
      const before = h.view();
      finish(); await reading;
      assert.deepEqual(h.view(), before);
      assert.equal(h.view().html.includes(secret), false);
    });
  }
  test(`same-Job SSE stop does not revoke an independently owned conversation ${phase} read`, async () => {
    const h = setup(), finish = delayed(h, phase, 'ok');
    const reading = h.read(conversationA);
    await flush(); h.context.stopJobEvents(); finish(); await reading;
    assert.ok(h.view().html.includes(secret));
    assert.equal(h.requests[0].options.signal?.aborted, false);
  });
  test(`current conversation HTTP401 at ${phase} invalidates only its current credential without cancelling Job`, async () => {
    const h = setup(), finish = delayed(h, phase, 401);
    const reading = h.read(conversationA);
    await flush(); finish(); await reading;
    assert.equal(h.snapshot().credential, '');
    assert.equal(h.evaluate('authState'), 'required');
    assert.equal(h.evaluate('currentJobId'), oldJob);
    assert.equal(h.evaluate('running'), true);
    assert.equal(h.requests.length, 1);
    assert.equal(h.view().html.includes(serverSecret), false);
  });
}
for (const value of [undefined, null, '']) {
  test(`absent conversation ${String(value)} clears the old view without requesting messages`, async () => {
    const h = setup(); await h.read(conversationA); await h.read(value);
    assert.equal(h.requests.length, 1); assert.equal(h.view().html.includes(secret), false);
  });
}
for (const [index, id] of ['../jobs', 'https://other.example.test', 'bad?secret=x', zero, ` ${conversationA}`, `${conversationA}\n`, 42, false, {}].entries()) {
  test(`invalid conversation identifier variant${index} never forms an authenticated route`, async () => {
    const h = setup(); await h.read(id);
    assert.equal(h.requests.length, 0);
    assert.match(h.view().html, /无法确认共享会话消息/);
  });
}
const invalidBodies = [null, {}, 'text', [null],
  [message(), message(conversationA, 2, 'second'), message(conversationA, 2, 'duplicate')],
  [message(conversationA, 2), message(conversationA, 1)],
  [message(), { ...message(conversationA, 2), id: message().id.toUpperCase() }],
  Array.from({ length: 101 }, (_, index) => message(conversationA, index + 1)),
  ...[
    { conversationId: conversationB }, { conversationId: zero }, { id: 'invalid' }, { id: zero }, { runId: null },
    { sequence: 0 }, { sequence: -1 }, { sequence: 1.5 }, { sequence: Number.MAX_SAFE_INTEGER + 1 }, { sequence: '1' },
    { type: 'FutureMessage' }, { type: 0 }, { role: {} }, { content: null }, { recipientRole: [] },
    { timestamp: 'not-a-date' }, { timestamp: 0 }, { role: undefined }, { recipientRole: undefined }
  ].map(change => [message(), { ...message(conversationA, 2), ...change }])
];
for (const [index, body] of invalidBodies.entries()) {
  test(`conversation page variant${index} is rejected atomically before displaying any private message`, async () => {
    const h = setup(); h.serve(async () => reply(body)); await h.read(conversationA);
    assert.equal(h.view().html.includes(secret), false);
    assert.match(h.view().html, /无法确认共享会话消息/);
    assert.equal(h.snapshot().credential, credential);
    assert.equal(h.requests.length, 1);
  });
}
for (const status of [201, 202, 204, 403, 404, 429, 500, 503]) {
  test(`conversation rejects non-contract HTTP${status} without exposing response diagnostics or mutating Job`, async () => {
    const h = setup(); h.serve(async () => reply(status < 300 ? [message()] : { detail: serverSecret }, status));
    await h.read(conversationA);
    assert.equal(h.view().html.includes(secret), false);
    assert.equal(h.view().html.includes(serverSecret), false);
    assert.match(h.view().html, /无法确认共享会话消息/);
    assert.equal(h.evaluate('currentJobId'), oldJob);
    assert.equal(h.evaluate('running'), true);
    assert.equal(h.requests.length, 1);
  });
}
for (const count of [0, 100]) {
  test(`conversation accepts an ordered HTTP200 page of ${count} entries including sequence gaps`, async () => {
    const h = setup(); h.serve(async () => reply(Array.from({ length: count }, (_, index) => message(conversationA, index * 2 + 1))));
    await h.read(conversationA);
    assert.equal((h.view().html.match(/class="review-card"/g) || []).length, count);
    assert.equal(h.view().html.includes('无法确认'), false);
  });
}
for (const transition of ['credential', 'start', 'stop', 'bind']) {
  test(`already rendered conversation data is cleared on ${transition}, not merely protected from late responses`, async () => {
    const h = setup(); await h.read(conversationA); assert.ok(h.view().html.includes(secret));
    if (transition === 'credential') h.context.replaceApiCredential('replacement-credential');
    if (transition === 'start') h.context.startRunUi();
    if (transition === 'stop') h.context.stopRunUi(false);
    if (transition === 'bind') h.context.beginJob(submissionJob(newJob));
    assert.equal(h.view().html.includes(secret), false);
    assert.equal(h.requests.length, 1);
  });
}
test('actual completeJob and renderResult launch the current conversation read after lifecycle cleanup', async () => {
  const h = setup(), job = terminal(); job.result.conversationId = conversationA;
  h.context.renderResult = h.nativeRenderResult;
  await h.context.completeJob(oldJob, job);
  await flush();
  assert.equal(h.evaluate('running'), false);
  assert.equal(h.evaluate('currentResult.conversationId'), conversationA);
  assert.equal(h.requests.length, 1);
  assert.ok(h.view().html.includes(secret));
});

for (const phase of ['headers', 'body']) {
  for (const outcome of ['ok', 'transport', 401]) {
    test(`obsolete conversation ${phase}/${outcome} cleanup cannot release a still-pending replacement reader`, async () => {
      const h = setup(), finishOld = delayed(h, phase, outcome);
      const oldRead = h.read(conversationA); await flush();
      const pendingNew = deferred(); h.serve(() => pendingNew.promise);
      const newRead = h.read(conversationB); await flush();
      const before = h.view();
      finishOld(); await oldRead;
      assert.deepEqual(h.view(), before);
      assert.equal(h.requests[1].options.signal?.aborted, false);
      pendingNew.resolve(reply([message(conversationB, 3, 'NEW_READER_COMPLETED')]));
      await newRead;
      assert.ok(h.view().html.includes('NEW_READER_COMPLETED'));
      assert.equal(h.snapshot().credential, credential);
      assert.equal(h.requests.length, 2);
    });
  }
  for (const outcome of ['transport', 'malformed']) {
    test(`current conversation ${phase}/${outcome} failure is sanitized and never cancels or completes its Job`, async () => {
      const h = setup(), finish = delayed(h, phase, outcome);
      const reading = h.read(conversationA); await flush(); finish(); await reading;
      assert.match(h.view().html, /无法确认共享会话消息/);
      assert.equal(h.view().html.includes(serverSecret), false);
      assert.equal(h.evaluate('currentJobId'), oldJob);
      assert.equal(h.evaluate('running'), true);
      assert.equal(h.snapshot().credential, credential);
      assert.equal(h.requests.length, 1);
    });
  }
}
test('shared conversation accepts another RunId and empty recipient metadata without requiring the current result RunId', async () => {
  const h = setup(); h.evaluate(`currentResult = { runId: '${oldJob}' };`);
  h.serve(async () => reply([{ ...message(), runId: newJob, recipientRole: '', timestamp: '0001-01-01T00:00:00+00:00' }]));
  await h.read(conversationA);
  assert.ok(h.view().html.includes(secret));
  assert.equal(h.view().html.includes('无法确认'), false);
});
test('conversation non-JSON HTTP200 does not masquerade as an empty successful page', async () => {
  const h = setup(); h.serve(async () => reply([message()], 200, 'text/plain')); await h.read(conversationA);
  assert.match(h.view().html, /无法确认共享会话消息/);
  assert.equal(h.view().html.includes(secret), false);
});

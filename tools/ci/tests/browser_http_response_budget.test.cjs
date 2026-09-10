const assert = require('node:assert/strict');
const { test, harness, deferred, flush, chunk, oldJob, newJob } = require('./browser_control_plane_harness.cjs');
const limit = 16 * 1024 * 1024;
const timeout = 30000;
const oversized = new Uint8Array(limit + 1);
const journalKey = 'coding-agent:submission-journal';

function setup() {
  const h = harness();
  let now = 0;
  h.context.performance = { now: () => now };
  h.advance = delta => { now += delta; };
  h.context.fetchJson = h.nativeFetchJson;
  h.context.consumeJobEvents = async () => {};
  h.context.replaceApiCredential('fixture-current-credential');
  return h;
}
function reply(reads = [], { status = 200, type = 'application/json', length, cancel = () => Promise.resolve(), text = '{}' } = {}) {
  const stats = { acquired: 0, read: 0, cancel: 0, release: 0, text: 0 };
  const reader = {
    read() { stats.read++; const next = reads.shift(); return typeof next === 'function' ? next() : Promise.resolve(next ?? { done: true }); },
    cancel() { stats.cancel++; return cancel(); },
    releaseLock() { stats.release++; }
  };
  const response = { ok: status >= 200 && status < 300, status,
    headers: new Headers({ 'content-type': type, ...(length === undefined ? {} : { 'content-length': length }) }),
    body: { getReader() { stats.acquired++; return reader; } },
    text: async () => { stats.text++; return text; } };
  return { response, stats };
}
function timers(h) { return [...h.timers.values()].filter(t => t.delay === timeout); }
function contract(error) {
  assert.equal(error.name, 'HttpResponseContractError');
  assert.equal(error.incompleteResponse, true);
  assert.equal(error.retryable, false);
  assert.equal(error.status, undefined, 'incomplete body must not become a definitive HTTP rejection');
  assert.equal(error.message.includes('fixture-secret'), false);
  return true;
}
function deadline(error) {
  assert.equal(error.name, 'HttpResponseTimeoutError');
  assert.equal(error.incompleteResponse, true);
  assert.equal(error.status, undefined);
  return true;
}

for (const [label, bytes, expected] of [
  ['empty', new Uint8Array(), {}], ['json', new TextEncoder().encode('{"ok":true}'), { ok: true }],
  ['split-utf8', new TextEncoder().encode('{"text":"中😀文"}'), { text: '中😀文' }],
  ['bom', new Uint8Array([239, 187, 191, ...new TextEncoder().encode('{"ok":true}')]), { ok: true }]
]) {
  test(`body streams ${label} without Response.text and releases reader`, async () => {
    const h = setup();
    const f = reply([...bytes].map(byte => ({ done: false, value: new Uint8Array([byte]) })), { text: JSON.stringify(expected) });
    const value = await h.context.readResponseBody(f.response);
    assert.equal(JSON.stringify(value), JSON.stringify(expected));
    assert.equal(f.stats.text, 0);
    assert.equal(f.stats.cancel, 0);
    assert.equal(f.stats.release, 1);
    assert.equal(timers(h).length, 0);
  });
}
test('16 MiB exact inclusive boundary succeeds; allocation follows actual bytes', async () => {
  const h = setup();
  const bytes = new Uint8Array(limit).fill(120); bytes[0] = bytes[limit - 1] = 34;
  const f = reply([{ done: false, value: bytes.subarray(0, 17) }, { done: false, value: bytes.subarray(17) }]);
  let value;
  await assert.doesNotReject(async () => { value = await h.context.readResponseBody(f.response); });
  assert.equal(value.length, limit - 2);
  assert.equal(f.stats.release, 1);
  assert.equal(f.stats.text, 0);
});
for (const length of [undefined, '0', '1', `${limit}`, `${limit + 1}`, 'invalid']) {
  for (const fragmented of [false, true]) {
    test(`actual delivered byte bound rejects ${fragmented ? 'cumulative' : 'single'} overflow with Content-Length ${length}`, async () => {
      const h = setup();
      const values = fragmented ? [oversized.subarray(0, limit), oversized.subarray(limit)] : [oversized];
      const f = reply(values.map(value => ({ done: false, value })), { length });
      await assert.rejects(h.context.readResponseBody(f.response), contract);
      assert.equal(f.stats.read, values.length, 'do not drain an oversized body');
      assert.equal(f.stats.cancel, 1);
      assert.equal(f.stats.release, 1);
      assert.equal(f.stats.text, 0);
      assert.equal(timers(h).length, 0);
    });
  }
}
for (const bytes of [[0xc0, 0xaf], [0xff], [0xe4, 0xb8], [0xed, 0xa0, 0x80]]) {
  test(`invalid UTF-8 ${bytes.join('-')} fails closed, not replacement decoded`, async () => {
    const h = setup(); const f = reply([{ done: false, value: new Uint8Array(bytes) }]);
    await assert.rejects(h.context.readResponseBody(f.response), contract);
    assert.equal(f.stats.release, 1);
    assert.equal(timers(h).length, 0);
  });
}
for (const value of [null, 'fixture-secret', [1, 2], new Int16Array([1])]) {
  test(`non-byte stream chunk ${Object.prototype.toString.call(value)} fails closed`, async () => {
    const h = setup(); const f = reply([{ done: false, value }]);
    await assert.rejects(h.context.readResponseBody(f.response), contract);
    assert.equal(f.stats.cancel, 1); assert.equal(f.stats.release, 1);
  });
}
test('explicit null body is empty, never text fallback', async () => {
  const h = setup(); const f = reply(); f.response.body = null;
  assert.equal(JSON.stringify(await h.context.readResponseBody(f.response)), '{}');
  assert.equal(f.stats.text, 0); assert.equal(timers(h).length, 0);
});
test('missing browser body contract fails without text fallback', async () => {
  const h = setup(); const f = reply(); f.response.body = undefined;
  await assert.rejects(h.context.readResponseBody(f.response), contract);
  assert.equal(f.stats.text, 0); assert.equal(timers(h).length, 0);
});
for (const mode of ['throws', 'rejects', 'never-resolves']) {
  test(`failed body cleanup ${mode} cannot replace budget failure or hang settlement`, async () => {
    const h = setup(); const f = reply([{ done: false, value: oversized }], {
      cancel: () => { if (mode === 'throws') throw new Error('fixture-secret'); return mode === 'rejects' ? Promise.reject(new Error('fixture-secret')) : new Promise(() => {}); }
    });
    await assert.rejects(h.context.readResponseBody(f.response), contract);
    await flush(); assert.equal(f.stats.cancel, 1); assert.equal(f.stats.release, 1);
    assert.equal(timers(h).length, 0);
  });
}
for (const phase of ['first-read', 'after-progress']) {
  test(`absolute body deadline settles ${phase} even when reader ignores cancellation`, async () => {
    const h = setup(); const stalled = deferred();
    const f = reply([...(phase === 'after-progress' ? [chunk('{')] : []), () => stalled.promise]);
    const reading = h.context.readResponseBody(f.response); const rejected = assert.rejects(reading, deadline);
    await flush(); assert.equal(timers(h).length, 1); h.fireDelay(timeout); await rejected;
    assert.equal(f.stats.cancel, 1); assert.equal(f.stats.release, 1); assert.equal(timers(h).length, 0);
    stalled.resolve(chunk('"late":true}')); await flush();
    assert.equal(f.stats.cancel, 1); assert.equal(f.stats.release, 1);
  });
}
for (const atEnd of [false, true]) {
  test(`monotonic deadline catches microtask-only ${atEnd ? 'EOF' : 'trickle'} before delayed timer dispatch`, async () => {
    const h = setup(); const f = reply([
      () => { h.advance(15000); return chunk(' '); },
      () => { h.advance(15000); return atEnd ? { done: true } : chunk(' '); }
    ]);
    await assert.rejects(h.context.readResponseBody(f.response), deadline);
    assert.equal(f.stats.read, 2); assert.equal(f.stats.cancel, 1); assert.equal(f.stats.release, 1);
    assert.equal(timers(h).length, 0);
  });
}
for (const phase of ['before', 'pending']) {
  test(`external abort ${phase} read settles without reflecting caller reason`, async () => {
    const h = setup(); const controller = new AbortController(); const stalled = deferred();
    const f = reply([() => stalled.promise]);
    if (phase === 'before') controller.abort(new Error('fixture-secret'));
    const reading = h.context.readResponseBody(f.response, controller.signal);
    const rejected = assert.rejects(reading, e => { assert.equal(e.name, 'AbortError'); assert.equal(e.incompleteResponse, true); assert.equal(e.message.includes('fixture-secret'), false); return true; });
    await flush(); if (phase === 'pending') controller.abort(new Error('fixture-secret'));
    await rejected; assert.equal(f.stats.read, phase === 'before' ? 0 : 1); assert.equal(timers(h).length, 0);
    if (phase === 'pending') stalled.reject(new Error('fixture-secret')); await flush();
  });
}
test('abort listeners remain constant per read and are removed after success', async () => {
  const h = setup(); const controller = new AbortController(); let active = 0, maximum = 0;
  const add = controller.signal.addEventListener.bind(controller.signal), remove = controller.signal.removeEventListener.bind(controller.signal);
  controller.signal.addEventListener = (...args) => { active++; maximum = Math.max(maximum, active); return add(...args); };
  controller.signal.removeEventListener = (...args) => { active--; return remove(...args); };
  const f = reply(Array.from({ length: 1000 }, () => chunk(' ')).concat([chunk('{}')]));
  assert.equal(JSON.stringify(await h.context.readResponseBody(f.response, controller.signal)), '{}');
  assert.equal(active, 0); assert.ok(maximum <= 1); assert.equal(timers(h).length, 0);
});
for (const type of ['text/plain', 'text/html', 'application/json']) {
  test(`budget applies before ${type} interpretation and HTTP error effects`, async () => {
    const h = setup(); const f = reply([{ done: false, value: oversized }], { type, status: 401 });
    h.context.fetch = async () => f.response;
    await assert.rejects(h.nativeFetchJson('/api/jobs/test'), contract);
    assert.equal(h.evaluate('apiCredential'), 'fixture-current-credential');
  });
}
test('small non-JSON and malformed JSON preserve existing presentation policy', async () => {
  const h = setup();
  assert.equal((await h.context.readResponseBody(reply([chunk('plain')], { type: 'text/plain', text: 'plain' }).response)).detail, 'plain');
  assert.equal((await h.context.readResponseBody(reply([chunk('{')], { text: '{' }).response)).detail, '服务端返回了无效的 JSON 响应。');
});

for (const operation of ['create', 'retry', 'cancel']) {
  for (const failure of ['oversize', 'timeout', 'read-error', 'invalid-utf8']) {
    for (const status of [200, 401]) {
      test(`${operation} ${status} ${failure} body keeps unknown mutation ownership, never repeats POST`, async () => {
        const h = setup(); h.evaluate("elements.task.value = 'test task'; elements.projectPath.value = 'fixture-project'; elements.parallelism.value = '1'; elements.candidateCount.value = '1';");
        if (operation !== 'cancel') h.context.stopRunUi(false);
        const stalled = deferred(); let calls = 0;
        const reads = failure === 'timeout' ? [() => stalled.promise] : failure === 'read-error' ? [() => Promise.reject(new Error('fixture-secret'))]
          : [{ done: false, value: failure === 'oversize' ? oversized : new Uint8Array([255]) }];
        const f = reply(reads, { status });
        h.context.fetch = async () => { calls++; return f.response; };
        const start = () => operation === 'create' ? h.context.runAgent({ preventDefault() {} }) : operation === 'retry' ? h.context.retryLastJob() : h.context.cancelCurrentJob();
        const request = start(); await flush();
        if (failure === 'timeout') { assert.equal(timers(h).length, 1); h.fireDelay(timeout); }
        await request;
        assert.equal(h.evaluate('running'), true); assert.equal(h.evaluate('apiCredential'), 'fixture-current-credential');
        if (operation === 'cancel') {
          assert.notEqual(h.evaluate('jobCancellation'), null);
          assert.equal(h.document.querySelector('#cancelButton').disabled, true);
          assert.match(h.snapshot().log, /取消回执无法确认/);
          assert.equal(h.storage.get('coding-agent:active-job'), oldJob);
        } else {
          assert.equal(JSON.parse(h.storage.get(journalKey)).phase, 'pending');
          assert.equal(h.evaluate('jobAssignmentPending'), true);
        }
        await start(); assert.equal(calls, 1); assert.equal(f.stats.release, 1);
        assert.equal(timers(h).length, 0); assert.equal(h.snapshot().toast.includes('fixture-secret'), false);
      });
    }
  }
}
for (const failure of ['oversize', 'timeout']) {
  test(`obsolete cancellation ${failure} cannot reenable or overwrite successor`, async () => {
    const h = setup(); const pending = deferred(); const f = reply([() => pending.promise]);
    h.context.fetch = async () => f.response;
    const cancelling = h.context.cancelCurrentJob(); await flush(); h.replace(newJob);
    const before = h.snapshot();
    if (failure === 'timeout') h.fireDelay(timeout); else pending.resolve({ done: false, value: oversized });
    await cancelling; assert.deepEqual(h.snapshot(), before);
  });
}
for (const path of ['inspectJob', 'completeJob']) {
  test(`${path} oversized authoritative result retains Job recovery and no terminal presentation`, async () => {
    const h = setup(); const f = reply([{ done: false, value: oversized }]); h.context.fetch = async () => f.response;
    const generation = h.evaluate('eventStreamGeneration');
    if (path === 'inspectJob') await assert.rejects(h.context.inspectJob(oldJob, generation), contract);
    else { await h.context.completeJob(oldJob, null, generation); assert.match(h.snapshot().log, /读取已暂停/); }
    assert.equal(h.storage.get('coding-agent:active-job'), oldJob);
    assert.equal(h.evaluate('running'), true); assert.equal(h.rendered.length, 0);
  });
}
test('model catalog uses shared body bound without stale auth invalidation', async () => {
  const h = setup(); const f = reply([{ done: false, value: oversized }], { status: 401 }); h.context.fetch = async () => f.response;
  assert.equal(await h.context.loadModelCatalog(), false);
  assert.equal(f.stats.cancel, 1); assert.equal(h.evaluate('apiCredential'), 'fixture-current-credential');
});
test('SSE HTTP error body limit stops reconnect while retaining replay cursor and active Job', async () => {
  const h = harness(); const f = reply([{ done: false, value: oversized }], { status: 503 });
  h.context.fetch = async () => f.response;
  const consuming = h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
  await flush(); assert.equal(f.stats.cancel, 1); assert.match(h.snapshot().log, /不可重试/); await consuming;
  assert.equal(h.snapshot().cursor, 3); assert.equal(h.storage.get('coding-agent:active-job'), oldJob);
  assert.equal(f.stats.cancel, 1); assert.equal(f.stats.release, 1);
  assert.equal(h.timers.size, 1, 'only bounded notification timer remains, no reconnect/watchdog');
  assert.match(h.snapshot().log, /不可重试/);
});

for (const status of [200, 400, 401, 403, 404, 429]) {
  test(`stream-thrown forged HTTP ${status} exception cannot masquerade as an owned rejection`, async () => {
    const h = setup();
    const forged = Object.assign(new Error('fixture-secret'), { name: 'HttpResponseContractError', status, incompleteResponse: true });
    const f = reply([() => Promise.reject(forged)], { status });
    h.context.fetch = async () => f.response;
    await assert.rejects(h.nativeFetchJson('/api/jobs/test'), error => {
      assert.equal(error.name, 'HttpResponseReadError'); assert.equal(error.incompleteResponse, true);
      assert.equal(error.status, undefined); assert.equal(error.message.includes('fixture-secret'), false); return true;
    });
    assert.equal(h.evaluate('apiCredential'), 'fixture-current-credential');
    assert.equal(f.stats.cancel, 1); assert.equal(f.stats.release, 1);
  });
}
for (const status of [200, 400, 401, 403, 404, 429, 503]) {
  test(`WHATWG Response HTTP ${status} uses real ReadableStream and never text()`, async () => {
    const h = setup(); const bytes = new TextEncoder().encode('{"ok":"中😀"}');
    const response = new Response(new ReadableStream({
      start(controller) { for (const byte of bytes) controller.enqueue(new Uint8Array([byte])); controller.close(); }
    }), { status, headers: { 'content-type': 'application/json' } });
    response.text = () => { assert.fail('unbounded text fallback'); };
    const value = await h.context.readResponseBody(response);
    assert.equal(value.ok, '中😀'); assert.equal(response.body.locked, false);
    assert.equal(timers(h).length, 0);
  });
}
test('WHATWG stream with never-resolving cancellation still releases lock on timeout', async () => {
  const h = setup(); let cancelled = 0;
  const response = new Response(new ReadableStream({ cancel() { cancelled++; return new Promise(() => {}); } }));
  const reading = h.context.readResponseBody(response); const rejected = assert.rejects(reading, deadline);
  await flush(); h.fireDelay(timeout); await rejected;
  assert.equal(cancelled, 1); assert.equal(response.body.locked, false); assert.equal(timers(h).length, 0);
});
test('WHATWG stream actual-byte overflow cancels upstream without draining', async () => {
  const h = setup(); let cancelled = 0;
  const response = new Response(new ReadableStream({ start(c) { c.enqueue(oversized); }, cancel() { cancelled++; } }));
  const rejected = assert.rejects(h.context.readResponseBody(response), contract);
  await flush(); assert.equal(cancelled, 1, 'reject oversize without waiting for an endless upstream');
  await rejected; assert.equal(response.body.locked, false);
});
for (const status of [400, 401, 403, 404, 429]) {
  test(`complete HTTP ${status} rejection remains distinguishable from an incomplete response`, async () => {
    const h = setup(); const f = reply([chunk('{"detail":"rejected"}')], { status });
    h.context.fetch = async () => f.response;
    await assert.rejects(h.nativeFetchJson('/api/jobs/test'), e => {
      assert.equal(e.status, status); assert.notEqual(e.incompleteResponse, true); return true;
    });
    assert.equal(h.evaluate('apiCredential'), status === 401 ? '' : 'fixture-current-credential');
  });
}

for (const failure of ['oversize', 'timeout', 'read-error']) {
  test(`active recovery ${failure} retains active reference and cannot fall back to unrelated history`, async () => {
    const h = setup(); h.context.stopRunUi(false); h.storage.set('coding-agent:active-job', oldJob); h.storage.set('coding-agent:last-job', newJob);
    const stalled = deferred(); let calls = 0;
    const f = reply(failure === 'timeout' ? [() => stalled.promise] : failure === 'read-error' ? [() => Promise.reject(new Error('fixture-secret'))] : [{ done: false, value: oversized }]);
    h.context.fetch = async () => { calls++; return f.response; };
    const restoring = h.context.restoreTabState(); await flush();
    if (failure === 'timeout') h.fireDelay(timeout);
    assert.equal(await restoring, false); assert.equal(calls, 1);
    assert.equal(h.storage.get('coding-agent:active-job'), oldJob); assert.equal(h.storage.get('coding-agent:last-job'), newJob);
    assert.equal(h.rendered.length, 0); assert.equal(timers(h).length, 0);
  });
}
for (const action of ['oversize', 'timeout', 'replace']) {
  test(`native conversation GET ${action} owns body budget and abort lifecycle`, async () => {
    const h = setup(); const stalled = deferred(); const f = reply([() => stalled.promise]);
    h.context.fetch = async () => f.response;
    const reading = h.context.renderConversation('abcdefab-cdef-4abc-8def-abcdefabcdef'); await flush();
    if (action === 'oversize') stalled.resolve({ done: false, value: oversized });
    else if (action === 'timeout') h.fireDelay(timeout);
    else await h.context.renderConversation(null);
    assert.equal(await reading, false); assert.equal(f.stats.cancel, 1); assert.equal(f.stats.release, 1);
    const summary = h.document.querySelector('#conversationSummary').textContent;
    const html = h.document.querySelector('#conversationMessages').innerHTML;
    if (action === 'replace') {
      assert.equal(summary, '未启用共享会话'); assert.match(html, /没有 Conversation ID/);
      stalled.resolve(chunk('[{"content":"fixture-secret"}]')); await flush();
      assert.equal(h.document.querySelector('#conversationMessages').innerHTML, html);
    }
    assert.equal(html.includes('fixture-secret'), false); assert.equal(timers(h).length, 0);
  });
}
test('SSE replacement abort settles an incomplete HTTP error body without late retry/auth effects', async () => {
  const h = harness(); const stalled = deferred(); const f = reply([() => stalled.promise], { status: 401 });
  h.context.fetch = async () => f.response;
  const reading = h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
  await flush(); h.replace(newJob); const before = h.snapshot();
  await reading; assert.equal(f.stats.cancel, 1); assert.equal(f.stats.release, 1);
  assert.deepEqual(h.snapshot(), before); assert.equal(h.timers.size, 0);
});
test('body deadline begins only after headers; general header timeout remains explicitly outside this contract', async () => {
  const h = setup(); const headers = deferred(); h.context.fetch = () => headers.promise;
  const reading = h.nativeFetchJson('/api/models'); await flush(); assert.equal(timers(h).length, 0);
  const f = reply([chunk('{}')]); headers.resolve(f.response);
  assert.equal(JSON.stringify(await reading), '{}'); assert.equal(f.stats.release, 1);
});

const assert = require('node:assert/strict');
const { test, harness, deferred, flush, oldJob, terminal, streamFixture, response, frame, chunk } = require('./browser_control_plane_harness.cjs');
const credentialA = 'original-owner-credential-never-sent-to-network';
const credentialB = 'replacement-owner-credential-never-sent-to-network';
const privateText = 'PRIOR_OWNER_PRIVATE_OUTPUT';
const diagnostic = 'PRIVATE_BROWSER_DIAGNOSTIC';
const conversation = 'abcdefab-cdef-4abc-8def-abcdefabcdef';
const resultNodes = ['#resultTitle', '#resultSubtitle', '#metricGrid', '#planSummary', '#planSteps', '#assumptions', '#risks',
  '#selectionSummary', '#selectionCards', '#changeSets', '#reviewSummary', '#reviewCards', '#validationCards'];
function jsonReply(body, status = 200) {
  return { ok: status >= 200 && status < 300, status, headers: new Headers({ 'content-type': 'application/json' }),
    text: async () => JSON.stringify(body) };
}
function result(marker = privateText) {
  const command = { status: 'Succeeded', isSuccess: true, exitCode: 0, standardOutput: marker, standardError: marker };
  return { ...terminal().result, conversationId: conversation, llmCalls: 7,
    plan: { summary: marker, steps: [{ title: marker, description: marker, requiredRole: 'Developer', acceptanceCriteria: [marker] }], assumptions: [marker], risks: [marker] },
    patchSelections: [{ workItemId: marker, summary: marker, candidates: [], scores: [] }],
    changes: [{ authorRole: 'Developer', summary: marker, changes: [{ operation: 'Update', filePath: marker, unifiedDiff: marker }] }],
    reviews: [{ approved: true, summary: marker, issues: [{ filePath: marker, problem: marker, suggestion: marker }] }],
    validation: { isSuccessful: true, restore: command, build: command, test: command, qualityGates: {} } };
}
function setup() {
  const h = harness();
  h.context.replaceApiCredential(credentialA);
  h.context.fetchJson = h.nativeFetchJson;
  h.context.renderResult = h.nativeRenderResult;
  const nativeConsume = h.context.consumeJobEvents;
  const streams = [], requests = [], blobs = [], revocations = [], copies = [], links = [];
  h.context.consumeJobEvents = async (...args) => { streams.push(args); };
  let fetchHandler = async () => jsonReply([]);
  let copyHandler = async () => {};
  let clickHandler = () => {};
  h.context.fetch = async (url, options) => { requests.push({ url, options }); return fetchHandler(url, options); };
  h.context.Blob = Blob;
  h.context.URL = class extends URL {
    static createObjectURL(blob) { blobs.push(blob); return `blob:fixture-${blobs.length}`; }
    static revokeObjectURL(url) { revocations.push(url); }
  };
  h.document.createElement = tag => {
    assert.equal(tag, 'a');
    const link = { click() { clickHandler(); } }; links.push(link); return link;
  };
  h.context.navigator = { clipboard: { writeText(value) { copies.push(value); return copyHandler(value); } } };
  return { ...h, nativeConsume, streams, requests, blobs, revocations, copies, links,
    serve: handler => { fetchHandler = handler; }, onCopy: handler => { copyHandler = handler; }, onClick: handler => { clickHandler = handler; } };
}
async function seed(h) {
  const job = terminal(); job.result = result();
  await h.context.completeJob(oldJob, job); await flush();
  assert.equal(h.evaluate('currentResult.runId'), job.result.runId);
  assert.ok(h.document.querySelector('#changeSets').innerHTML.includes(privateText));
  h.document.querySelector('#liveLogText').textContent = privateText;
  h.document.querySelector('#sideStatus').textContent = privateText;
  h.document.querySelector('#sideStatusText').textContent = privateText;
  h.document.querySelector('#emptyState').innerHTML = privateText;
  h.document.querySelector('#modelChip').querySelector('b').textContent = privateText;
  h.document.querySelector('#modelChip').title = privateText;
  h.context.notify(privateText);
}
function view(h) {
  return { state: h.snapshot(), currentResult: h.evaluate('currentResult'),
    nodes: [...resultNodes, '#conversationSummary', '#conversationMessages', '#emptyState', '#sideStatus', '#sideStatusText']
      .map(id => { const node = h.document.querySelector(id); return [id, node.textContent, node.innerHTML]; }),
    hidden: h.document.querySelector('#results').classList.contains('hidden') };
}
function rotate(h, mode) {
  if (mode === 'replace') h.context.replaceApiCredential(credentialB);
  else if (mode === 'same-token') h.context.replaceApiCredential(credentialA);
  else if (mode === 'clear') h.context.clearApiCredential();
  else if (mode === 'require') h.context.requireCredential('fixture authentication boundary');
  else if (mode === 'invalid-connect') {
    h.document.querySelector('#apiKeyInput').value = 'bad'; void h.context.connectApiCredential();
  } else {
    h.document.querySelector('#apiKeyInput').value = credentialB; void h.context.connectApiCredential();
  }
}
for (const id of resultNodes) {
  test(`credential rotation removes ${id} content from DOM rather than merely hiding it`, async () => {
    const h = setup(); await seed(h);
    const node = h.document.querySelector(id); assert.ok(node.textContent || node.innerHTML);
    h.context.replaceApiCredential(credentialB);
    assert.equal(node.textContent, ''); assert.equal(node.innerHTML, '');
  });
}
for (const mode of ['replace', 'same-token', 'clear', 'require', 'invalid-connect', 'pending-connect']) {
  test(`${mode} synchronously removes result/export and fetched diagnostics before credential verification`, async () => {
    const h = setup(); await seed(h); h.serve(() => new Promise(() => {}));
    const stage = h.document.querySelector('#fixtureAgentNode');
    stage.classList.add('active', 'done'); stage.querySelector('.node-state').textContent = privateText;
    h.document.querySelectorAll = selector => selector === '.agent-node' ? [stage] : [];
    const oldToastTimer = h.document.querySelector('#toast')._timer;
    assert.equal(h.timers.has(oldToastTimer), true);
    rotate(h, mode);
    assert.equal(h.timers.has(oldToastTimer), false);
    assert.equal(stage.classList.contains('active'), false); assert.equal(stage.classList.contains('done'), false);
    assert.equal(stage.querySelector('.node-state').textContent, '等待');
    assert.equal(h.evaluate('currentResult'), null);
    assert.equal(h.document.querySelector('#results').classList.contains('hidden'), true);
    assert.equal(h.document.querySelector('#emptyState').classList.contains('hidden'), false);
    for (const id of ['#liveLogText', '#sideStatus', '#sideStatusText', '#emptyState', '#toast']) {
      const node = h.document.querySelector(id); assert.equal(`${node.textContent}${node.innerHTML}`.includes(privateText), false, id);
    }
    const model = h.document.querySelector('#modelChip');
    assert.equal(model.querySelector('b').textContent.includes(privateText), false);
    assert.equal(model.title.includes(privateText), false);
    assert.equal(h.document.querySelector('#downloadButton').disabled, true);
    assert.equal(h.document.querySelector('#copyRunButton').disabled, true);
    assert.equal(h.document.querySelector('#copyConversationButton').disabled, true);
    h.context.downloadResult(); await h.context.copyRunId();
    assert.equal(h.blobs.length, 0); assert.equal(h.copies.length, 0);
    assert.equal(h.requests.some(x => x.options.method === 'POST'), false);
  });
}
for (const mode of ['replace', 'clear', 'require']) {
  test(`${mode} preserves backend Job/recovery journal and operator form without inventing cancellation`, async () => {
    const h = setup(); await seed(h); h.activate(oldJob, 21); h.serve(() => new Promise(() => {}));
    h.storage.set('coding-agent:submission-journal', 'opaque-existing-unknown-journal');
    h.storage.set('coding-agent:last-job', oldJob); h.storage.set('coding-agent:conversation-id', conversation);
    h.document.querySelector('#taskInput').value = 'operator draft';
    h.document.querySelector('#projectPathInput').value = 'operator-selected-path';
    h.document.querySelector('#conversationIdInput').value = conversation;
    const storage = [...h.storage]; rotate(h, mode);
    assert.deepEqual([...h.storage], storage);
    assert.equal(h.evaluate('running'), true); assert.equal(h.evaluate('currentJobId'), oldJob);
    assert.equal(h.evaluate('lastEventSequence'), 21);
    assert.equal(h.document.querySelector('#taskInput').value, 'operator draft');
    assert.equal(h.document.querySelector('#projectPathInput').value, 'operator-selected-path');
    assert.equal(h.document.querySelector('#conversationIdInput').value, conversation);
    assert.equal(h.requests.some(x => x.options.method === 'POST'), false);
  });
}
for (const origin of ['complete', 'inspect']) for (const phase of ['headers', 'body']) {
  for (const outcome of ['ok', 'malformed', 'transport', 401, 403, 503]) {
    test(`pre-rotation ${origin}/${phase}/${outcome} cannot repopulate cleared result or diagnostics`, async () => {
      const h = setup(), gate = deferred();
      const status = typeof outcome === 'number' ? outcome : 200;
      const job = terminal(); job.result = result();
      const body = status === 200 ? job : { detail: diagnostic };
      const reply = jsonReply(body, status);
      h.serve(phase === 'headers' ? () => gate.promise : async () => ({ ...reply, text: () => gate.promise }));
      const reading = (origin === 'complete' ? h.context.completeJob(oldJob) : h.context.inspectJob(oldJob))
        .then(() => null, error => error); // inspectJob errors are handled by its owning stream caller.
      await flush(); h.context.replaceApiCredential(credentialB);
      const before = view(h);
      if (outcome === 'transport') gate.reject(new TypeError(diagnostic));
      else {
        const text = outcome === 'malformed' ? '{' : JSON.stringify(body);
        gate.resolve(phase === 'headers' ? { ...reply, text: async () => text } : text);
      }
      await reading;
      assert.deepEqual(view(h), before); assert.equal(h.evaluate('currentResult'), null);
      assert.equal(h.requests.length, 1); assert.equal(h.snapshot().credential, credentialB);
    });
  }
}
for (const delivery of ['wire', 'queued-progress', 'queued-terminal', 'queued-malformed']) {
  test(`credential boundary revokes old SSE ${delivery} before any private progress effect`, async () => {
    const h = setup(), gate = deferred(); let callbacks;
    const fixture = streamFixture([gate.promise]);
    h.serve(async () => response(fixture.stream));
    if (delivery !== 'wire') h.context.readEventStream = async (stream, progress, malformed) => {
      callbacks = { progress, malformed }; await gate.promise;
    };
    const reading = h.nativeConsume(oldJob, h.evaluate('eventStreamGeneration'));
    await flush(); h.context.replaceApiCredential(credentialB); const before = view(h);
    if (delivery === 'wire') gate.resolve(chunk(frame(8).replace('obsolete-progress', privateText)));
    else {
      if (delivery === 'queued-malformed') callbacks.malformed({ id: '8' });
      else callbacks.progress({ id: '8', payload: { jobId: oldJob, sequence: 8,
        progress: { eventType: delivery === 'queued-terminal' ? 'job.completed' : 'test.event', message: privateText } } });
      gate.resolve();
    }
    await flush();
    const after = view(h), aborted = h.requests[0].options.signal.aborted;
    const requestCount = h.requests.length, cursor = h.evaluate('lastEventSequence');
    // Settle test-owned transport/reconnect even for the unfixed parent; timeout is not a negative control.
    h.context.stopJobEvents(); await reading;
    assert.deepEqual(after, before); assert.equal(aborted, true);
    assert.equal(requestCount, 1); assert.equal(cursor, 3);
  });
}
test('credential replacement cancels the exact old reconnect wait without cancelling the Job', async () => {
  const h = setup();
  const waiting = h.context.waitForEventStreamReconnect(5000, h.evaluate('eventStreamGeneration'));
  let settled = false, value; waiting.then(result => { settled = true; value = result; });
  h.context.replaceApiCredential(credentialB); await flush();
  assert.equal(settled, true); assert.equal(value, false);
  assert.equal(h.evaluate('eventStreamReconnectWait'), null);
  assert.equal([...h.timers.values()].some(x => x.delay === 5000), false);
  assert.equal(h.evaluate('running'), true); assert.equal(h.requests.length, 0);
});
for (const origin of ['active', 'last']) {
  test(`newly authorized ${origin} history can display and export fresh results after credential purge`, async () => {
    const h = setup(); await seed(h); h.storage.clear(); h.storage.set(`coding-agent:${origin}-job`, oldJob);
    h.context.replaceApiCredential(credentialB);
    const job = terminal(); job.result = result('NEW_OWNER_OUTPUT');
    h.serve(async url => jsonReply(url.includes('/conversations/') ? [] : job));
    assert.equal(await h.context.restoreTabState(), true); await flush();
    assert.ok(h.document.querySelector('#changeSets').innerHTML.includes('NEW_OWNER_OUTPUT'));
    assert.equal(h.document.querySelector('#results').classList.contains('hidden'), false);
    for (const id of ['#downloadButton', '#copyRunButton', '#copyConversationButton']) assert.equal(h.document.querySelector(id).disabled, false);
    h.context.downloadResult(); assert.equal(h.blobs.length, 1);
    const exported = await h.blobs[0].text(); assert.ok(exported.includes('NEW_OWNER_OUTPUT')); assert.equal(exported.includes(privateText), false);
    assert.equal(new Headers(h.requests.at(-1).options.headers).get('Authorization'), `Bearer ${credentialB}`);
  });
}
test('active Job can reconnect with the new credential without losing its resume cursor', async () => {
  const h = setup(); h.activate(oldJob, 29);
  h.serve(async () => jsonReply({ selectedModelAvailable: true, selectedModelId: 'fixture', models: [] }));
  h.document.querySelector('#apiKeyInput').value = credentialB;
  await h.context.connectApiCredential();
  assert.equal(h.streams.length, 1); assert.equal(h.streams[0][0], oldJob);
  assert.equal(h.evaluate('lastEventSequence'), 29); assert.equal(h.evaluate('running'), true);
  assert.equal(h.requests.length, 1); assert.equal(h.requests[0].url, '/api/models');
});
for (const action of ['copyRunId', 'copyConversationId']) {
  test(`current ${action} still copies the selected identity`, async () => {
    const h = setup(); await seed(h); await h.context[action]();
    assert.deepEqual(h.copies, [action === 'copyRunId' ? terminal().result.runId : conversation]);
    assert.match(h.snapshot().toast, /已复制/);
  });
  for (const outcome of ['success', 'rejection']) for (const transition of ['credential', 'new-run', 'result']) {
    test(`${action}/${outcome} cannot notify or expose diagnostics after ${transition} replaces its owner`, async () => {
      const h = setup(); await seed(h); const gate = deferred(); h.onCopy(() => gate.promise);
      const copying = h.context[action]().then(() => null, error => error);
      if (transition === 'credential') h.context.replaceApiCredential(credentialB);
      if (transition === 'new-run') h.context.startRunUi();
      if (transition === 'result') h.evaluate('currentResult = { ...currentResult };');
      const before = view(h);
      if (outcome === 'success') gate.resolve(); else gate.reject(new Error(diagnostic));
      assert.equal(await copying, null); assert.deepEqual(view(h), before);
      assert.equal(h.copies.length, 1, 'an already initiated clipboard write is not recalled or repeated');
    });
  }
  test(`current ${action} failure is handled with generic feedback, not an unhandled raw rejection`, async () => {
    const h = setup(); await seed(h); h.onCopy(async () => { throw new Error(diagnostic); });
    const error = await h.context[action]().then(() => null, caught => caught);
    assert.equal(error, null); assert.match(h.snapshot().toast, /无法复制/);
    assert.equal(h.snapshot().toast.includes(diagnostic), false);
  });
}
for (const outcome of ['success', 'rejection']) {
  test(`copyConversationId fallback ${outcome} notification is fenced when the operator changes the selected form ID`, async () => {
    const h = setup(), gate = deferred(); h.document.querySelector('#conversationIdInput').value = ` ${conversation} `;
    h.onCopy(() => gate.promise); const copying = h.context.copyConversationId().then(() => null, error => error);
    h.document.querySelector('#conversationIdInput').value = oldJob; const before = view(h);
    if (outcome === 'success') gate.resolve(); else gate.reject(new Error(diagnostic));
    assert.equal(await copying, null); assert.deepEqual(view(h), before); assert.deepEqual(h.copies, [conversation]);
  });
}
test('copyConversationId preserves explicit trimmed operator form fallback without fetching private history', async () => {
  const h = setup(); h.document.querySelector('#conversationIdInput').value = ` ${conversation} `;
  await h.context.copyConversationId(); assert.deepEqual(h.copies, [conversation]); assert.equal(h.requests.length, 0);
});
test('result download serializes the current result and revokes its single transient URL', async () => {
  const h = setup(); await seed(h); h.context.downloadResult();
  assert.equal(h.blobs[0].type, 'application/json'); assert.equal(JSON.parse(await h.blobs[0].text()).runId, terminal().result.runId);
  assert.equal(h.links[0].download, `coding-agent-${terminal().result.runId}.json`);
  assert.deepEqual(h.revocations, ['blob:fixture-1']);
});
for (const failure of ['click', 'element', 'url', 'serialize']) {
  test(`download ${failure} failure is sanitized and does not leave a created result URL alive`, async () => {
    const h = setup(); await seed(h);
    if (failure === 'click') h.onClick(() => { throw new Error(diagnostic); });
    if (failure === 'element') h.document.createElement = () => { throw new Error(diagnostic); };
    if (failure === 'url') h.context.URL.createObjectURL = () => { throw new Error(diagnostic); };
    if (failure === 'serialize') h.evaluate('currentResult.self = currentResult;');
    let threw = false; try { h.context.downloadResult(); } catch { threw = true; }
    assert.equal(threw, false);
    assert.deepEqual(h.revocations, ['click', 'element'].includes(failure) ? ['blob:fixture-1'] : []);
    assert.match(h.snapshot().toast, /无法下载/); assert.equal(h.snapshot().toast.includes(diagnostic), false);
  });
}

for (const action of ['copyRunId', 'copyConversationId']) {
  for (const outcome of ['success', 'rejection']) {
    test(`${action}/${outcome} independently checks its captured credential generation even if result identity is unchanged`, async () => {
      const h = setup(); await seed(h); const gate = deferred(); h.onCopy(() => gate.promise);
      const copying = h.context[action]().then(() => null, error => error);
      h.evaluate('apiCredentialGeneration += 1;'); const before = view(h);
      if (outcome === 'success') gate.resolve(); else gate.reject(new Error(diagnostic));
      assert.equal(await copying, null); assert.deepEqual(view(h), before);
    });
  }
  test(`${action} without a browser clipboard API gives generic feedback instead of rejecting the event handler`, async () => {
    const h = setup(); await seed(h); delete h.context.navigator;
    const error = await h.context[action]().then(() => null, caught => caught);
    assert.equal(error === null, true); assert.match(h.snapshot().toast, /无法复制/);
  });
}
test('explicit development no-key mode can still display fresh server-authorized history after a boundary', async () => {
  const h = setup(); await seed(h); h.storage.clear(); h.storage.set('coding-agent:last-job', oldJob);
  h.context.replaceApiCredential('');
  const job = terminal(); job.result = result('DEVELOPMENT_RESULT');
  h.serve(async url => jsonReply(url.includes('/conversations/') ? [] : job));
  assert.equal(await h.context.restoreTabState(), true); await flush();
  assert.equal(new Headers(h.requests.at(-1).options.headers).has('Authorization'), false);
  assert.ok(h.document.querySelector('#changeSets').innerHTML.includes('DEVELOPMENT_RESULT'));
  h.context.downloadResult(); assert.equal(h.blobs.length, 1);
});

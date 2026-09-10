const assert = require('node:assert/strict');
const { test, harness, deferred, flush, streamFixture, response, frame, chunk, terminal, jobSnapshot, oldJob, newJob, encoder } = require('./browser_control_plane_harness.cjs');

for (const sameJob of [false, true]) {
  for (const text of [frame(), 'event: progress\nid: 8\ndata: {broken\n\n', frame(8, 'job.completed')]) {
    test(`obsolete pending read cannot mutate ${sameJob ? 'same-job' : 'replacement-job'} state: ${text.includes('{broken') ? 'malformed' : text.includes('job.completed') ? 'terminal' : 'progress'}`, async () => {
      const h = harness();
      const pending = deferred();
      const f = streamFixture([pending.promise]);
      h.context.apiFetch = async () => response(f.stream);
      let statusRequests = 0;
      h.context.fetchJson = async () => { statusRequests += 1; return terminal(); };
      const consumed = h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
      await flush();
      assert.equal(f.stats.reads, 1);
      h.replace(sameJob ? oldJob : newJob);
      const before = h.snapshot();
      pending.resolve(chunk(text));
      await consumed;
      await flush();
      assert.deepEqual(h.snapshot(), before);
      assert.equal(statusRequests, 0);
      assert.equal(f.stats.cancelled, 1);
      assert.equal(f.stats.released, 1);
      assert.equal(h.timers.size, 0);
    });
  }
}

for (const sameJob of [false, true]) {
  test(`obsolete fetch response never acquires a reader (${sameJob ? 'same job' : 'new job'})`, async () => {
    const h = harness();
    const pending = deferred();
    const f = streamFixture([Promise.resolve(chunk(frame()))]);
    let ownedSignal;
    h.context.apiFetch = (url, options) => { ownedSignal = options.signal; return pending.promise; };
    const consumed = h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
    h.replace(sameJob ? oldJob : newJob);
    const replacementController = new AbortController();
    h.context.replacementController = replacementController;
    h.evaluate('eventStreamAbortController = replacementController');
    const before = h.snapshot();
    pending.resolve(response(f.stream));
    await consumed;
    assert.deepEqual(h.snapshot(), before);
    assert.equal(f.stats.acquired, 0);
    assert.equal(ownedSignal.aborted, true);
    assert.equal(replacementController.signal.aborted, false);
    assert.equal(h.evaluate('eventStreamAbortController'), replacementController);
    assert.equal(h.timers.size, 0);
  });
}

test('obsolete reconnect request leaves the current reconnect timer armed', async () => {
  const h = harness();
  const oldGeneration = h.evaluate('eventStreamGeneration');
  h.replace(oldJob);
  const waiting = h.context.waitForEventStreamReconnect(900, h.evaluate('eventStreamGeneration'));
  const owner = h.evaluate('eventStreamReconnectWait');
  assert.equal(await h.context.waitForEventStreamReconnect(100, oldGeneration), false);
  assert.equal(h.evaluate('eventStreamReconnectWait'), owner);
  h.fireDelay(900);
  assert.equal(await waiting, true);
  assert.equal(h.timers.size, 0);
});

for (const sameJob of [false, true]) {
  for (const outcome of ['terminal', 'running', 'error']) {
    test(`obsolete EOF inspection cannot cancel replacement reconnect (${sameJob ? 'same' : 'new'} job, ${outcome})`, async () => {
      const h = harness();
      const pending = deferred();
      let inspections = 0;
      h.context.fetchJson = () => { inspections += 1; return pending.promise; };
      h.context.apiFetch = async () => response(streamFixture().stream);
      const consumed = h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
      await flush();
      assert.equal(inspections, 1);
      h.replace(sameJob ? oldJob : newJob);
      const waiting = h.context.waitForEventStreamReconnect(900, h.evaluate('eventStreamGeneration'));
      const owner = h.evaluate('eventStreamReconnectWait');
      const before = h.snapshot();
      if (outcome === 'error') pending.reject(Object.assign(new Error('old-auth-failure'), { status: 401 }));
      else pending.resolve(outcome === 'terminal' ? terminal() : jobSnapshot());
      await consumed;
      assert.deepEqual(h.snapshot(), before);
      assert.equal(h.evaluate('eventStreamReconnectWait'), owner);
      h.fireDelay(900);
      assert.equal(await waiting, true);
    });
  }
}

for (const sameJob of [false, true]) {
  for (const outcome of ['terminal', 'running', 'error', 'unauthorized']) {
    test(`obsolete completion cannot overwrite or release replacement completion (${sameJob ? 'same' : 'new'} job, ${outcome})`, async () => {
      const h = harness();
      const oldResponse = deferred();
      const newResponse = deferred();
      let requests = 0;
      h.context.fetchJson = () => (++requests === 1 ? oldResponse.promise : newResponse.promise);
      const completing = h.context.completeJob(oldJob);
      h.replace(sameJob ? oldJob : newJob);
      const replacement = h.context.completeJob(sameJob ? oldJob : newJob);
      assert.equal(requests, 2, 'revoking a generation must release its completion ownership');
      const before = h.snapshot();
      if (outcome === 'error' || outcome === 'unauthorized') {
        oldResponse.reject(Object.assign(new Error('obsolete failure'), { status: outcome === 'unauthorized' ? 401 : 503 }));
      } else oldResponse.resolve(outcome === 'terminal' ? terminal() : jobSnapshot());
      await completing;
      assert.deepEqual(h.snapshot(), before);
      newResponse.resolve(terminal(sameJob ? oldJob : newJob));
      await replacement;
      assert.equal(h.evaluate('running'), false);
      assert.equal(h.storage.has('coding-agent:active-job'), false);
      assert.equal(h.rendered.length, 1);
      assert.ok(!h.evaluate('completingJob'));
    });
  }
}

test('completion is single-flight and releases ownership after a current nonterminal response or failure', async () => {
  const h = harness();
  const pending = deferred();
  let requests = 0;
  h.context.fetchJson = () => { requests += 1; return pending.promise; };
  const first = h.context.completeJob(oldJob);
  await h.context.completeJob(oldJob);
  assert.equal(requests, 1);
  pending.resolve(jobSnapshot());
  await first;
  assert.ok(!h.evaluate('completingJob'));
  h.context.fetchJson = async () => { throw new Error('temporary'); };
  await h.context.completeJob(oldJob);
  assert.equal(h.evaluate('running'), true);
  assert.ok(!h.evaluate('completingJob'));
  h.context.fetchJson = async () => terminal();
  await h.context.completeJob(oldJob);
  assert.equal(h.rendered.length, 1);
  assert.equal(h.evaluate('running'), false);
});

test('a stopped job cannot begin a late completion request', async () => {
  const h = harness();
  h.context.stopRunUi(false);
  let requests = 0;
  h.context.fetchJson = async () => { requests += 1; return terminal(); };
  await h.context.completeJob(oldJob);
  assert.equal(requests, 0);
  assert.equal(h.rendered.length, 0);
});

test('current progress, replayable malformed frame and terminal EOF inspection still complete', async () => {
  const h = harness();
  const f = streamFixture([Promise.resolve(chunk(frame(4) + 'event: progress\nid: 5\ndata: {broken\n\n'))]);
  let signal;
  h.context.apiFetch = async (url, options) => { signal = options.signal; return response(f.stream); };
  h.context.fetchJson = async () => terminal();
  await h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
  assert.equal(h.evaluate('lastEventSequence'), 5);
  assert.equal(h.evaluate('running'), false);
  assert.equal(h.rendered.length, 1);
  assert.equal(signal.aborted, true);
  assert.equal(f.stats.released, 1);
  assert.equal(h.evaluate('eventStreamAbortController'), null);
});

test('signal cancellation between coalesced frames suppresses remaining buffered dispatch', async () => {
  const h = harness();
  const controller = new AbortController();
  const f = streamFixture([Promise.resolve(chunk(frame(1) + frame(2)))]);
  let events = 0;
  const reading = h.context.readEventStream(f.stream, () => { events += 1; controller.abort(); }, () => {}, () => {}, () => {}, controller.signal);
  await assert.rejects(reading, { name: 'AbortError' });
  assert.equal(events, 1);
  assert.equal(f.stats.reads, 1);
  assert.equal(f.stats.cancelled, 1);
  assert.equal(f.stats.released, 1);
});

test('already-aborted reader does not acquire a stream lock', async () => {
  const h = harness();
  const controller = new AbortController();
  controller.abort();
  const f = streamFixture();
  await assert.rejects(h.context.readEventStream(f.stream, () => {}, () => {}, () => {}, () => {}, controller.signal), { name: 'AbortError' });
  assert.equal(f.stats.acquired, 0);
});

for (const reason of ['connect', 'inactivity']) {
  test(`${reason} watchdog still retries without dispatching data that resolves after abort`, async () => {
    const h = harness();
    const pending = deferred();
    const f = streamFixture(reason === 'inactivity' ? [pending.promise] : [Promise.resolve(chunk(frame()))]);
    let signal;
    h.context.apiFetch = (url, options) => {
      signal = options.signal;
      return reason === 'connect' ? pending.promise : Promise.resolve(response(f.stream));
    };
    const consumed = h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
    await flush();
    h.fireDelay(reason === 'connect' ? 15000 : 30000);
    assert.equal(signal.aborted, true);
    pending.resolve(reason === 'connect' ? response(f.stream) : chunk(frame()));
    await flush();
    assert.equal(h.evaluate('lastEventSequence'), 3);
    assert.ok(h.evaluate('eventStreamReconnectWait'), 'watchdog abort must remain retryable');
    assert.equal(h.evaluate('running'), true);
    h.context.stopJobEvents();
    await consumed;
    assert.equal(h.timers.size, 0);
  });
}

test('protocol failure before reader acquisition aborts only its own transport', async () => {
  const h = harness();
  let signal;
  const f = streamFixture();
  h.context.apiFetch = async (url, options) => { signal = options.signal; return response(f.stream, 'text/html'); };
  await h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
  assert.equal(signal.aborted, true);
  assert.equal(f.stats.acquired, 0);
  assert.equal(h.evaluate('eventStreamReconnectWait'), null);
  assert.equal(h.evaluate('running'), true, 'protocol pause must not cancel the background job');
});

for (const bytes of [new Uint8Array([255]), encoder.encode('x'.repeat(1024 * 1024 + 1)), encoder.encode('x'.repeat(1024 * 1024 + 1) + '\n\n')]) {
  test(`reader remains fail-closed for invalid UTF-8 or bounded frame/buffer (${bytes.length} bytes)`, async () => {
    const h = harness();
    const f = streamFixture([Promise.resolve({ done: false, value: bytes })]);
    await assert.rejects(h.context.readEventStream(f.stream, () => assert.fail('must not dispatch'), () => {}, () => {}, () => {}, new AbortController().signal), { name: 'EventStreamProtocolError' });
    assert.equal(f.stats.cancelled, 1);
    assert.equal(f.stats.released, 1);
  });
}


for (const sameJob of [false, true]) {
  for (const entryPoint of ['complete', 'inspect']) {
    test(`actual HTTP 401 from obsolete ${entryPoint} cannot invalidate ${sameJob ? 'same-job' : 'new-job'} credentials`, async () => {
      const h = harness();
      h.context.fetchJson = h.nativeFetchJson;
      h.context.replaceApiCredential('test-credential-never-sent-over-network');
      const body = deferred();
      let statusReads = 0;
      h.context.fetch = async url => url.includes('/events?')
        ? response(streamFixture().stream)
        : { ok: false, status: 401, headers: new Headers({ 'content-type': 'application/json' }),
          text() { statusReads += 1; return body.promise; } };
      const pending = entryPoint === 'complete' ? h.context.completeJob(oldJob)
        : h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
      await flush();
      assert.equal(statusReads, 1, 'exercise the real apiFetch/fetchJson error pipeline');
      h.replace(sameJob ? oldJob : newJob);
      const before = h.snapshot();
      body.resolve('{"detail":"expired"}');
      await pending;
      assert.deepEqual(h.snapshot(), before);
    });
  }
}

for (const entryPoint of ['complete', 'inspect']) {
  test(`actual current ${entryPoint} 401 still invalidates credentials and pauses without cancelling the job`, async () => {
    const h = harness();
    h.context.fetchJson = h.nativeFetchJson;
    h.context.replaceApiCredential('test-credential-never-sent-over-network');
    h.context.fetch = async url => url.includes('/events?')
      ? response(streamFixture().stream)
      : { ok: false, status: 401, headers: new Headers({ 'content-type': 'application/json' }), text: async () => '{"detail":"expired"}' };
    if (entryPoint === 'complete') await h.context.completeJob(oldJob);
    else await h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
    assert.equal(h.evaluate('apiCredential'), '');
    assert.equal(h.evaluate('authState'), 'required');
    assert.equal(h.evaluate('running'), true);
    assert.equal(h.storage.get('coding-agent:active-job'), oldJob);
    assert.ok(!h.evaluate('completingJob'));
    assert.equal(h.evaluate('eventStreamReconnectWait'), null);
    assert.match(h.snapshot().log, /已暂停/);
  });
}

for (const sameJob of [false, true]) {
  test(`event callbacks independently fence obsolete ${sameJob ? 'same-job' : 'new-job'} delivery`, async () => {
    const h = harness();
    const pending = deferred();
    let callbacks;
    h.context.readEventStream = (stream, event, malformed) => { callbacks = { event, malformed }; return pending.promise; };
    h.context.apiFetch = async () => response(streamFixture().stream);
    const consumed = h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
    await flush();
    assert.ok(callbacks);
    h.replace(sameJob ? oldJob : newJob);
    const before = h.snapshot();
    assert.doesNotThrow(() => {
      callbacks.event({ id: '9', payload: { jobId: oldJob, sequence: 9, progress: { eventType: 'job.completed' } } });
      callbacks.malformed({ id: '10' });
      callbacks.event({ id: 'not-canonical', payload: null });
    });
    assert.deepEqual(h.snapshot(), before);
    pending.resolve();
    await consumed;
  });
}

test('EOF retry releases its owned transport before reconnect wait', async () => {
  const h = harness();
  const f = streamFixture();
  let signal;
  h.context.apiFetch = async (url, options) => { signal = options.signal; return response(f.stream); };
  h.context.fetchJson = async () => jobSnapshot();
  const consumed = h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
  await flush();
  assert.ok(h.evaluate('eventStreamReconnectWait'));
  assert.equal(signal.aborted, true);
  assert.equal(f.stats.released, 1);
  assert.equal(h.evaluate('eventStreamAbortController'), null);
  h.context.stopJobEvents();
  await consumed;
});


test('native ReadableStream cancellation releases the lock and drops buffered successors', async () => {
  const h = harness();
  const controller = new AbortController();
  let cancelled = 0;
  let dispatched = 0;
  const stream = new ReadableStream({
    start(source) {
      source.enqueue(encoder.encode(frame(1) + frame(2)));
      source.enqueue(encoder.encode(': unread heartbeat\n\n'));
      source.close(); // A regressed reader reaches EOF instead of hanging the test.
    },
    cancel() { cancelled += 1; }
  });
  await assert.rejects(h.context.readEventStream(stream, () => { dispatched += 1; controller.abort(); }, () => {}, () => {}, () => {}, controller.signal), { name: 'AbortError' });
  assert.equal(dispatched, 1);
  assert.equal(cancelled, 1);
  assert.equal(stream.locked, false);
});

test('default fetchJson authentication remains fail-closed and private options are not sent', async () => {
  const h = harness();
  h.context.fetchJson = h.nativeFetchJson;
  h.context.replaceApiCredential('test-credential-never-sent-over-network');
  h.context.fetch = async (url, options) => {
    assert.equal(Object.hasOwn(options, 'deferUnauthorized'), false);
    assert.equal(options.credentials, 'same-origin');
    return { ok: false, status: 401, headers: new Headers({ 'content-type': 'application/json' }), text: async () => '{}' };
  };
  await assert.rejects(h.context.fetchJson('/api/jobs/test', { deferUnauthorized: true }), { status: 401 });
  assert.notEqual(h.evaluate('apiCredential'), '');
  await assert.rejects(h.context.fetchJson('/api/jobs/test'), { status: 401 });
  assert.equal(h.evaluate('apiCredential'), '');
  assert.equal(h.evaluate('authState'), 'required');
});

for (const status of [404, 410]) {
  test(`current authoritative status ${status} still stops recovery without a reconnect loop`, async () => {
    const h = harness();
    h.context.fetchJson = h.nativeFetchJson;
    h.context.fetch = async url => url.includes('/events?')
      ? response(streamFixture().stream)
      : { ok: false, status, headers: new Headers({ 'content-type': 'application/json' }), text: async () => '{}' };
    await h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
    assert.equal(h.evaluate('running'), false);
    assert.equal(h.storage.has('coding-agent:active-job'), false);
    assert.equal(h.evaluate('eventStreamReconnectWait'), null);
  });
}

test('current terminal event completes once and aborts a later queued read', async () => {
  const h = harness();
  const result = deferred();
  const laterRead = deferred();
  const f = streamFixture([Promise.resolve(chunk(frame(4, 'job.completed'))), laterRead.promise]);
  let requests = 0;
  h.context.fetchJson = () => { requests += 1; return result.promise; };
  h.context.apiFetch = async () => response(f.stream);
  const consumed = h.context.consumeJobEvents(oldJob, h.evaluate('eventStreamGeneration'));
  await flush();
  assert.equal(requests, 1);
  assert.equal(f.stats.reads, 2);
  result.resolve(terminal());
  await flush();
  assert.equal(h.evaluate('running'), false);
  assert.equal(h.rendered.length, 1);
  const before = h.snapshot();
  laterRead.resolve(chunk(frame(5)));
  await consumed;
  assert.deepEqual(h.snapshot(), before);
  assert.equal(f.stats.cancelled, 1);
  assert.equal(f.stats.released, 1);
  assert.ok(!h.evaluate('completingJob'));
});

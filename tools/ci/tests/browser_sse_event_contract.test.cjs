const assert = require('node:assert/strict');
const test = require('node:test');
const {
  calculateReconnectDelayMilliseconds,
  classifyEventStreamFailure,
  createEventStreamReconnectTimer,
  createEventStreamWatchdog,
  isEventStreamContentType,
  normalizeEventStreamTextChunk,
  parseCanonicalEventId,
  parseRetryAfterMilliseconds,
  planEventStreamReconnect,
  validateMalformedEventId,
  validateProgressEnvelope
} = require('../../../src/CodingAgent.Api/wwwroot/sse-event-contract.js');

const jobId = '89abcdef-0123-4567-89ab-0123456789ab';

function envelope(id, sequence = Number(id), actualJobId = jobId) {
  return {
    id,
    payload: {
      jobId: actualJobId,
      progress: { eventType: 'test.event' },
      sequence
    }
  };
}

test('event IDs accept only canonical positive safe decimal integers', () => {
  assert.equal(parseCanonicalEventId('1'), 1);
  assert.equal(parseCanonicalEventId(String(Number.MAX_SAFE_INTEGER)), Number.MAX_SAFE_INTEGER);
  for (const value of ['', '0', '01', '+1', '-1', ' 1 ', '1e3', '1.0', String(Number.MAX_SAFE_INTEGER + 1), 1, null]) {
    assert.equal(parseCanonicalEventId(value), null, String(value));
  }
});

test('progress envelope requires matching SSE id, numeric payload sequence, and job identity', () => {
  assert.deepEqual(validateProgressEnvelope(envelope('7'), jobId.toUpperCase(), 6), {
    disposition: 'accept',
    sequence: 7
  });
  assert.deepEqual(validateProgressEnvelope(envelope('7'), jobId, 7), {
    disposition: 'stale',
    sequence: 7
  });

  const invalid = [
    envelope('01', 1),
    envelope('1e3', 1000),
    envelope('7', 8),
    envelope('7', '7'),
    envelope('', 7),
    envelope('7', 7, 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'),
    { id: '7', payload: { jobId, sequence: 7, progress: null } },
    { id: '7', payload: null },
    null
  ];
  for (const value of invalid) {
    assert.throws(() => validateProgressEnvelope(value, jobId, 0), { name: 'SseEventContractError' });
  }
});

test('duplicate and out-of-order progress events remain stale and cannot advance the cursor', () => {
  assert.deepEqual(validateProgressEnvelope(envelope('5'), jobId, 9), {
    disposition: 'stale',
    sequence: 5
  });
  assert.deepEqual(validateProgressEnvelope(envelope('9'), jobId, 9), {
    disposition: 'stale',
    sequence: 9
  });
});

test('malformed JSON may be skipped only with a canonical forward event id', () => {
  assert.deepEqual(validateMalformedEventId('10', 9), { disposition: 'skip', sequence: 10 });
  assert.deepEqual(validateMalformedEventId('9', 9), { disposition: 'stale', sequence: 9 });
  for (const value of ['', '0', '01', '+10', ' 10 ', '1e1']) {
    assert.throws(() => validateMalformedEventId(value, 9), { name: 'SseEventContractError' });
  }
});

test('unsafe cursors fail closed', () => {
  for (const value of [-1, 1.5, Number.MAX_SAFE_INTEGER + 1, '1', null]) {
    assert.throws(() => validateProgressEnvelope(envelope('1'), jobId, value), {
      name: 'SseEventContractError'
    });
  }
});


test('Retry-After accepts only bounded canonical positive delta-seconds', () => {
  assert.equal(parseRetryAfterMilliseconds('1'), 1000);
  assert.equal(parseRetryAfterMilliseconds('3600'), 3600000);
  for (const value of ['', '0', '01', '+1', '-1', ' 1 ', '3601', '1.0', '1e3', 1, null]) {
    assert.equal(parseRetryAfterMilliseconds(value), null, String(value));
  }
});

test('event stream content type requires the exact SSE media type', () => {
  for (const value of ['text/event-stream', 'TEXT/EVENT-STREAM', ' text/event-stream ; charset=utf-8']) {
    assert.equal(isEventStreamContentType(value), true, String(value));
  }
  for (const value of ['', 'text/event-streamx', 'text/event-stream, application/json', 'application/json', null, 1]) {
    assert.equal(isEventStreamContentType(value), false, String(value));
  }
});

test('event stream text normalization preserves CRLF split across transport chunks', () => {
  assert.deepEqual(normalizeEventStreamTextChunk('data: one\r', false, false), {
    pendingCarriageReturn: true,
    text: 'data: one'
  });
  assert.deepEqual(normalizeEventStreamTextChunk('\n', true, false), {
    pendingCarriageReturn: false,
    text: '\n'
  });
  assert.deepEqual(normalizeEventStreamTextChunk('\rdata: two\r\r', false, true), {
    pendingCarriageReturn: false,
    text: '\ndata: two\n\n'
  });
  assert.deepEqual(normalizeEventStreamTextChunk('', true, true), {
    pendingCarriageReturn: false,
    text: '\n'
  });
});

test('event stream text normalization rejects invalid parser state', () => {
  for (const args of [[null, false, false], ['', null, false], ['', false, null]]) {
    assert.throws(() => normalizeEventStreamTextChunk(...args), { name: 'SseEventContractError' });
  }
});

test('event stream failure classification retries only network and reviewed transient HTTP classes', () => {
  assert.equal(classifyEventStreamFailure(null, null, false), 'retry');
  assert.equal(classifyEventStreamFailure(null, true, false), 'retry');
  assert.equal(classifyEventStreamFailure(null, false, false), 'stop');

  for (const status of [408, 425, 429, 500, 502, 503, 504]) {
    assert.equal(classifyEventStreamFailure(status, null, false), 'retry', String(status));
    assert.equal(classifyEventStreamFailure(status, true, false), 'retry', String(status));
    assert.equal(classifyEventStreamFailure(status, false, false), 'stop', String(status));
  }

  assert.equal(classifyEventStreamFailure(401, true, false), 'reauthenticate');
  assert.equal(classifyEventStreamFailure(404, true, false), 'job_missing');
  assert.equal(classifyEventStreamFailure(410, true, false), 'job_missing');
  for (const status of [400, 403, 409, 422, 501, 505]) {
    assert.equal(classifyEventStreamFailure(status, null, false), 'stop', String(status));
    assert.equal(classifyEventStreamFailure(status, true, false), 'stop', String(status));
  }
});

test('event stream protocol failures and invalid classifier inputs fail closed', () => {
  assert.equal(classifyEventStreamFailure(null, null, true), 'stop');
  assert.equal(classifyEventStreamFailure(503, true, true), 'stop');
  for (const args of [
    [0, null, false],
    [600, null, false],
    [200.5, null, false],
    [200, 'true', false],
    [200, null, null]
  ]) {
    assert.throws(() => classifyEventStreamFailure(...args), { name: 'SseEventContractError' });
  }
});

test('server Retry-After is a floor and receives only positive bounded jitter', () => {
  assert.equal(calculateReconnectDelayMilliseconds(500, 1000, 0), 1000);
  assert.equal(calculateReconnectDelayMilliseconds(500, 1000, 0.999999), 2000);
  assert.equal(calculateReconnectDelayMilliseconds(500, 3600000, 0.999999), 3630000);
  assert.equal(calculateReconnectDelayMilliseconds(10000, 1000, 0), 10000);
  assert.equal(calculateReconnectDelayMilliseconds(10000, 1000, 0.999999), 12000);
});

test('reconnect planning resets only after a complete SSE frame and advances zero-frame backoff', () => {
  assert.deepEqual(planEventStreamReconnect(500, false, null, 0.5), {
    waitMilliseconds: 500,
    nextBaseDelayMilliseconds: 1000
  });
  assert.deepEqual(planEventStreamReconnect(4000, false, null, 0.5), {
    waitMilliseconds: 4000,
    nextBaseDelayMilliseconds: 8000
  });
  assert.deepEqual(planEventStreamReconnect(10000, false, null, 0.5), {
    waitMilliseconds: 10000,
    nextBaseDelayMilliseconds: 10000
  });
  assert.deepEqual(planEventStreamReconnect(10000, true, null, 0.5), {
    waitMilliseconds: 500,
    nextBaseDelayMilliseconds: 1000
  });
  assert.deepEqual(planEventStreamReconnect(10000, true, 3600000, 0), {
    waitMilliseconds: 3600000,
    nextBaseDelayMilliseconds: 1000
  });
});

test('reconnect planning rejects invalid backoff state and frame markers', () => {
  for (const args of [
    [499, false, null, 0.5],
    [10001, false, null, 0.5],
    [500.5, false, null, 0.5],
    [500, null, null, 0.5]
  ]) {
    assert.throws(() => planEventStreamReconnect(...args), { name: 'SseEventContractError' });
  }
});

test('network reconnect jitter remains bounded and invalid delay inputs fail closed', () => {
  assert.equal(calculateReconnectDelayMilliseconds(500, null, 0), 400);
  assert.equal(calculateReconnectDelayMilliseconds(500, null, 0.5), 500);
  assert.equal(calculateReconnectDelayMilliseconds(500, null, 0.999999), 600);
  for (const args of [[0, null, 0], [500, 0, 0], [500, -1, 0], [500, null, -0.1], [500, null, 1]]) {
    assert.throws(() => calculateReconnectDelayMilliseconds(...args), { name: 'SseEventContractError' });
  }
});

test('event stream watchdog re-arms safely and ignores stale timer callbacks', () => {
  const scheduled = [];
  const cancelled = [];
  let timeouts = 0;
  const watchdog = createEventStreamWatchdog(
    30000,
    () => { timeouts += 1; },
    (callback, delay) => {
      const handle = scheduled.length;
      scheduled.push({ callback, delay });
      return handle;
    },
    handle => cancelled.push(handle));

  watchdog.arm();
  watchdog.arm();
  assert.deepEqual(cancelled, [0]);
  assert.equal(scheduled[1].delay, 30000);

  scheduled[0].callback();
  assert.equal(timeouts, 0);
  scheduled[1].callback();
  scheduled[1].callback();
  assert.equal(timeouts, 1);

  watchdog.arm();
  watchdog.disarm();
  assert.deepEqual(cancelled, [0, 2]);
  scheduled[2].callback();
  assert.equal(timeouts, 1);
});

test('event stream watchdog rejects unbounded delays and invalid callbacks', () => {
  const schedule = () => 1;
  const cancel = () => {};
  for (const timeout of [0, -1, 1.5, 120001, Number.MAX_SAFE_INTEGER + 1]) {
    assert.throws(
      () => createEventStreamWatchdog(timeout, () => {}, schedule, cancel),
      { name: 'SseEventContractError' });
  }
  assert.throws(() => createEventStreamWatchdog(30000, null, schedule, cancel), {
    name: 'SseEventContractError'
  });
});


test('event stream reconnect timer supports the bounded Retry-After ceiling and cancellation', () => {
  const scheduled = [];
  const cancelled = [];
  let elapsed = 0;
  const timer = createEventStreamReconnectTimer(
    3630000,
    () => { elapsed += 1; },
    (callback, delay) => {
      const handle = scheduled.length;
      scheduled.push({ callback, delay });
      return handle;
    },
    handle => cancelled.push(handle));

  timer.arm();
  assert.equal(scheduled[0].delay, 3630000);
  timer.disarm();
  assert.deepEqual(cancelled, [0]);
  scheduled[0].callback();
  assert.equal(elapsed, 0);
});

test('event stream reconnect timer remains single-shot with a synchronous scheduler', () => {
  const handle = { id: 'synchronous-timer' };
  const cancelled = [];
  let elapsed = 0;
  const timer = createEventStreamReconnectTimer(
    1000,
    () => { elapsed += 1; },
    callback => {
      callback();
      return handle;
    },
    value => cancelled.push(value));

  timer.arm();
  timer.disarm();
  assert.equal(elapsed, 1);
  assert.deepEqual(cancelled, [handle]);
});

test('event stream reconnect timer rejects waits beyond the Retry-After plus jitter ceiling', () => {
  const schedule = () => 1;
  const cancel = () => {};
  for (const timeout of [0, -1, 1.5, 3630001, Number.MAX_SAFE_INTEGER + 1]) {
    assert.throws(
      () => createEventStreamReconnectTimer(timeout, () => {}, schedule, cancel),
      { name: 'SseEventContractError' });
  }
  assert.throws(() => createEventStreamReconnectTimer(1000, null, schedule, cancel), {
    name: 'SseEventContractError'
  });
});

// production-ci invokes this entry point explicitly; include actual-app ownership regressions.
require('./browser_sse_generation.test.cjs');
require('./browser_tab_recovery.test.cjs');
require('./browser_job_assignment.test.cjs');
require('./browser_job_cancellation.test.cjs');
require('./browser_job_snapshot.test.cjs');
require('./browser_cancellation_receipt.test.cjs');
require('./browser_submission_receipt.test.cjs');
require('./browser_submission_journal.test.cjs');
require('./browser_conversation_read.test.cjs');
require('./browser_credential_presentation.test.cjs');
require('./browser_result_presentation.test.cjs');
require('./browser_http_response_budget.test.cjs');
require('./browser_job_approval.test.cjs');
require('./browser_job_approval_lifecycle.test.cjs');
require('./browser_submission_binding.test.cjs');

(function initializeSseEventContract(root, factory) {
  const contract = Object.freeze(factory());
  if (typeof module === 'object' && module.exports) module.exports = contract;
  else Object.defineProperty(root, 'CodingAgentSseEventContract', {
    configurable: false,
    enumerable: false,
    value: contract,
    writable: false
  });
})(typeof globalThis === 'object' ? globalThis : this, function createSseEventContract() {
  'use strict';

  const canonicalPositiveInteger = /^[1-9][0-9]*$/;
  const canonicalJobId = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
  const maximumRetryAfterSeconds = 3600;
  const minimumPositiveRetryJitterMilliseconds = 1000;
  const maximumPositiveRetryJitterMilliseconds = 30000;
  const maximumWatchdogMilliseconds = 120000;
  const maximumReconnectWaitMilliseconds =
    maximumRetryAfterSeconds * 1000 + maximumPositiveRetryJitterMilliseconds;
  const initialReconnectBackoffMilliseconds = 500;
  const maximumReconnectBackoffMilliseconds = 10000;
  const retryableHttpStatuses = new Set([408, 425, 429, 500, 502, 503, 504]);

  function fail(message) {
    const error = new Error(message);
    error.name = 'SseEventContractError';
    throw error;
  }

  function parseCanonicalEventId(value) {
    if (typeof value !== 'string' || !canonicalPositiveInteger.test(value)) return null;
    const sequence = Number(value);
    return Number.isSafeInteger(sequence) && sequence > 0 ? sequence : null;
  }

  function parseRetryAfterMilliseconds(value) {
    if (typeof value !== 'string' || !canonicalPositiveInteger.test(value)) return null;
    const seconds = Number(value);
    return Number.isSafeInteger(seconds) && seconds <= maximumRetryAfterSeconds
      ? seconds * 1000
      : null;
  }

  function isEventStreamContentType(value) {
    if (typeof value !== 'string') return false;
    const parameterSeparator = value.indexOf(';');
    const mediaType = (parameterSeparator < 0 ? value : value.slice(0, parameterSeparator))
      .trim()
      .toLowerCase();
    return mediaType === 'text/event-stream';
  }

  function normalizeEventStreamTextChunk(value, pendingCarriageReturn, endOfStream) {
    if (typeof value !== 'string'
      || typeof pendingCarriageReturn !== 'boolean'
      || typeof endOfStream !== 'boolean') {
      fail('实时事件文本分块状态无效。');
    }

    let text = pendingCarriageReturn ? `\r${value}` : value;
    let nextPendingCarriageReturn = false;
    if (!endOfStream && text.endsWith('\r')) {
      text = text.slice(0, -1);
      nextPendingCarriageReturn = true;
    }

    return Object.freeze({
      pendingCarriageReturn: nextPendingCarriageReturn,
      text: text.replaceAll('\r\n', '\n').replaceAll('\r', '\n')
    });
  }

  function classifyEventStreamFailure(status, retryableHint, protocolFailure) {
    if (status !== null
      && (!Number.isSafeInteger(status) || status < 100 || status > 599)) {
      fail('实时事件 HTTP 状态无效。');
    }
    if (retryableHint !== null && typeof retryableHint !== 'boolean') {
      fail('实时事件 retryable 提示无效。');
    }
    if (typeof protocolFailure !== 'boolean') {
      fail('实时事件协议失败标记无效。');
    }

    if (protocolFailure) return 'stop';
    if (status === null) return retryableHint === false ? 'stop' : 'retry';
    if (status === 401) return 'reauthenticate';
    if (status === 404 || status === 410) return 'job_missing';
    if (retryableHint === false) return 'stop';
    return retryableHttpStatuses.has(status) ? 'retry' : 'stop';
  }

  function calculateReconnectDelayMilliseconds(baseDelayMilliseconds, retryAfterMilliseconds, randomValue) {
    if (!Number.isSafeInteger(baseDelayMilliseconds) || baseDelayMilliseconds <= 0) {
      fail('实时事件重连基础延迟无效。');
    }
    if (retryAfterMilliseconds !== null
      && (!Number.isSafeInteger(retryAfterMilliseconds) || retryAfterMilliseconds <= 0)) {
      fail('实时事件 Retry-After 延迟无效。');
    }
    if (typeof randomValue !== 'number' || !Number.isFinite(randomValue) || randomValue < 0 || randomValue >= 1) {
      fail('实时事件重连 jitter 随机值无效。');
    }

    const serverFloor = retryAfterMilliseconds || 0;
    const delayBase = Math.max(baseDelayMilliseconds, serverFloor);
    if (serverFloor > 0) {
      const jitterCeiling = Math.min(
        Math.max(Math.floor(delayBase * 0.2), minimumPositiveRetryJitterMilliseconds),
        maximumPositiveRetryJitterMilliseconds);
      return delayBase + Math.floor(randomValue * (jitterCeiling + 1));
    }

    return Math.round(delayBase * (0.8 + randomValue * 0.4));
  }

  function planEventStreamReconnect(
    baseDelayMilliseconds,
    observedCompleteFrame,
    retryAfterMilliseconds,
    randomValue) {
    if (!Number.isSafeInteger(baseDelayMilliseconds)
      || baseDelayMilliseconds < initialReconnectBackoffMilliseconds
      || baseDelayMilliseconds > maximumReconnectBackoffMilliseconds) {
      fail('实时事件重连退避状态无效。');
    }
    if (typeof observedCompleteFrame !== 'boolean') {
      fail('实时事件完整 frame 标记无效。');
    }

    const qualifiedBaseDelayMilliseconds = observedCompleteFrame
      ? initialReconnectBackoffMilliseconds
      : baseDelayMilliseconds;
    return Object.freeze({
      waitMilliseconds: calculateReconnectDelayMilliseconds(
        qualifiedBaseDelayMilliseconds,
        retryAfterMilliseconds,
        randomValue),
      nextBaseDelayMilliseconds: Math.min(
        qualifiedBaseDelayMilliseconds * 2,
        maximumReconnectBackoffMilliseconds)
    });
  }

  function createEventStreamTimer(
    timeoutMilliseconds,
    maximumMilliseconds,
    timerName,
    onTimeout,
    scheduleTimeout,
    cancelTimeout) {
    if (!Number.isSafeInteger(timeoutMilliseconds)
      || timeoutMilliseconds <= 0
      || timeoutMilliseconds > maximumMilliseconds) {
      fail(`实时事件 ${timerName} 延迟无效。`);
    }
    if (typeof onTimeout !== 'function'
      || typeof scheduleTimeout !== 'function'
      || typeof cancelTimeout !== 'function') {
      fail(`实时事件 ${timerName} 回调无效。`);
    }

    let generation = 0;
    let timeoutHandle = null;

    function clearScheduledTimeout() {
      if (timeoutHandle === null) return;
      const handle = timeoutHandle;
      timeoutHandle = null;
      cancelTimeout(handle);
    }

    function arm() {
      clearScheduledTimeout();
      const armedGeneration = ++generation;
      const scheduledHandle = scheduleTimeout(() => {
        if (generation !== armedGeneration) return;
        timeoutHandle = null;
        generation += 1;
        onTimeout();
      }, timeoutMilliseconds);
      if (generation === armedGeneration) timeoutHandle = scheduledHandle;
      else cancelTimeout(scheduledHandle);
    }

    function disarm() {
      generation += 1;
      clearScheduledTimeout();
    }

    return Object.freeze({ arm, disarm });
  }

  function createEventStreamWatchdog(
    timeoutMilliseconds,
    onTimeout,
    scheduleTimeout,
    cancelTimeout) {
    return createEventStreamTimer(
      timeoutMilliseconds,
      maximumWatchdogMilliseconds,
      'watchdog',
      onTimeout,
      scheduleTimeout,
      cancelTimeout);
  }

  function createEventStreamReconnectTimer(
    timeoutMilliseconds,
    onTimeout,
    scheduleTimeout,
    cancelTimeout) {
    return createEventStreamTimer(
      timeoutMilliseconds,
      maximumReconnectWaitMilliseconds,
      '重连等待',
      onTimeout,
      scheduleTimeout,
      cancelTimeout);
  }

  function parsePayloadSequence(value) {
    return Number.isSafeInteger(value) && value > 0 ? value : null;
  }

  function isExpectedJobId(value, expectedJobId) {
    return typeof value === 'string'
      && typeof expectedJobId === 'string'
      && canonicalJobId.test(value)
      && canonicalJobId.test(expectedJobId)
      && value.toLowerCase() === expectedJobId.toLowerCase();
  }

  function validateCursor(afterSequence) {
    if (!Number.isSafeInteger(afterSequence) || afterSequence < 0) {
      fail('实时事件游标不是安全的非负整数。');
    }
  }

  function validateProgressEnvelope(envelope, expectedJobId, afterSequence) {
    validateCursor(afterSequence);
    if (!envelope || typeof envelope !== 'object' || !envelope.payload || typeof envelope.payload !== 'object') {
      fail('实时事件缺少事件信封。');
    }

    const eventId = parseCanonicalEventId(envelope.id);
    const payloadSequence = parsePayloadSequence(envelope.payload.sequence);
    if (eventId === null || payloadSequence === null || eventId !== payloadSequence) {
      fail('实时事件 ID 与 payload sequence 不一致。');
    }
    if (!isExpectedJobId(envelope.payload.jobId, expectedJobId)) {
      fail('实时事件 Job 身份与当前任务不一致。');
    }
    if (!envelope.payload.progress || typeof envelope.payload.progress !== 'object' || Array.isArray(envelope.payload.progress)) {
      fail('实时事件缺少 progress payload。');
    }
    if (eventId <= afterSequence) return Object.freeze({ disposition: 'stale', sequence: eventId });
    return Object.freeze({ disposition: 'accept', sequence: eventId });
  }

  function validateMalformedEventId(value, afterSequence) {
    validateCursor(afterSequence);
    const eventId = parseCanonicalEventId(value);
    if (eventId === null) fail('损坏的实时事件缺少 canonical 正整数 ID。');
    if (eventId <= afterSequence) return Object.freeze({ disposition: 'stale', sequence: eventId });
    return Object.freeze({ disposition: 'skip', sequence: eventId });
  }

  return {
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
  };
});

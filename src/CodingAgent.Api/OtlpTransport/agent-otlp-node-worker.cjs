'use strict';

// Owned OTLP transport helper for Windows. Initialization uses a bounded binary
// frame so CA/certificate/private-key bytes never become JSON strings. The
// parent pins this file and node.exe by SHA-256 before every process start.
const tls = require('node:tls');
const https = require('node:https');
const http2 = require('node:http2');
const net = require('node:net');

const MAGIC = Buffer.from('CAOTLP01', 'ascii');
const INIT_HEADER_BYTES = 24;
const MAX_FRAME = 8 * 1024 * 1024;
const MAX_ORIGIN = 2048;
const MAX_MATERIAL = 131072;
const MAX_BODY = 4 * 1024 * 1024;
const MAX_RESPONSE = 1024 * 1024;
const pending = new Map();
const sockets = new Set();
const sessions = new Set();
const decoder = new TextDecoder('utf-8', {fatal: true});

let input = Buffer.alloc(0);
let initialized = false;
let config;
let context;
let agent;
let session;
let connecting;
let stopping = false;
let connections = 0;
let tlsVerified = 0;
let alpnRejected = 0;

function emit(frame) {
  const text = JSON.stringify({...frame, tlsVerified, alpnRejected}) + '\n';
  if (Buffer.byteLength(text) > MAX_FRAME || process.stdout.writableLength > MAX_FRAME) return fatal();
  process.stdout.write(text);
}

function stop(code, notify) {
  if (stopping) return;
  stopping = true;
  for (const [id, item] of pending) {
    clearTimeout(item.timer);
    item.cancelled = true;
    item.request?.destroy();
    if (notify) emit({kind: 'response', id, error: 'shutdown'});
  }
  pending.clear();
  agent?.destroy();
  for (const item of sessions) item.destroy();
  for (const socket of sockets) socket.destroy();
  input.fill(0);
  input = Buffer.alloc(0);
  context = undefined;
  process.exitCode = code;
  process.stdin.destroy();
  setTimeout(() => process.exit(code), 500).unref();
}

function fatal() { stop(2, false); }

function parseHttpsUrl(value, originOnly) {
  const url = new URL(value);
  if (url.protocol !== 'https:' || url.username || url.password || url.search || url.hash ||
      !url.pathname.startsWith('/') || (originOnly && url.pathname !== '/')) throw Error();
  return url;
}

function parseOrigin(value) { return parseHttpsUrl(value, true); }
function parseRequestUrl(value) { return parseHttpsUrl(value, false); }

function transportDiagnostic(error) {
  const code = typeof error?.code === 'string' ? error.code : '';
  return /^[A-Z0-9_]{1,64}$/.test(code) ? code : 'UNKNOWN';
}

function classifyTransportError(error) {
  const code = transportDiagnostic(error);
  if (code === 'ERR_TLS_CERT_ALTNAME_INVALID') return 'tls_hostname_validation';
  if (['UNABLE_TO_VERIFY_LEAF_SIGNATURE', 'SELF_SIGNED_CERT_IN_CHAIN',
       'DEPTH_ZERO_SELF_SIGNED_CERT', 'CERT_HAS_EXPIRED', 'CERT_NOT_YET_VALID',
       'INVALID_PURPOSE'].includes(code)) return 'tls_server_validation';
  if (code.startsWith('ERR_SSL_') || code === 'TLS_ALPN_MISMATCH' ||
      code === 'TLS_UNAUTHORIZED') return 'tls_handshake';
  if (['ECONNREFUSED', 'ECONNRESET', 'EPIPE', 'ETIMEDOUT'].includes(code)) return 'connection_failed';
  return 'request_failed';
}

function normalize(headers) {
  const result = Object.create(null);
  for (const [key, value] of Object.entries(headers)) {
    if (key.startsWith(':')) continue;
    const values = Array.isArray(value) ? value : [String(value)];
    if (!/^[!#$%&'*+.^_`|~0-9a-z-]+$/.test(key) || values.some(item => typeof item !== 'string' || /[\r\n\0]/.test(item))) throw Error();
    result[key] = values;
  }
  if (Buffer.byteLength(JSON.stringify(result)) > 65536) throw Error();
  return result;
}

function networkHostname(url) {
  const hostname = url.hostname;
  if (hostname.startsWith('[') && hostname.endsWith(']')) {
    const unbracketed = hostname.slice(1, -1);
    if (net.isIP(unbracketed) !== 6) throw Error();
    return unbracketed;
  }
  return hostname;
}

function handshake(protocol, observe) {
  return new Promise((resolve, reject) => {
    if (stopping) return reject(Error('shutdown'));
    const options = {
      host: config.hostname,
      port: config.port,
      secureContext: context,
      rejectUnauthorized: true,
      minVersion: 'TLSv1.2',
      maxVersion: 'TLSv1.3',
      ALPNProtocols: [protocol]
    };
    if (!net.isIP(config.hostname)) options.servername = config.hostname;
    const socket = tls.connect(options);
    if (observe) observe(socket);
    sockets.add(socket);
    socket.once('close', () => sockets.delete(socket));
    connections++;
    const timer = setTimeout(() => socket.destroy(Error('connect_timeout')), 10000);
    function failed(error) {
      clearTimeout(timer);
      socket.destroy();
      reject(error instanceof Error ? error : Error('tls_failed'));
    }
    socket.once('error', failed);
    socket.once('secureConnect', () => {
      clearTimeout(timer);
      if (stopping) return failed(Error('shutdown'));
      if (!socket.authorized) {
        const error = Error('tls_failed');
        error.code = String(socket.authorizationError || 'TLS_UNAUTHORIZED');
        return failed(error);
      }
      tlsVerified++;
      const negotiated = socket.alpnProtocol;
      const protocolAccepted = negotiated === protocol ||
        (protocol === 'http/1.1' && negotiated === false);
      if (!protocolAccepted) {
        alpnRejected++;
        const error = Error('tls_failed');
        error.code = 'TLS_ALPN_MISMATCH';
        return failed(error);
      }
      socket.removeListener('error', failed);
      socket.on('error', () => {});
      resolve(socket);
    });
  });
}

function releaseConnectionWaiter(item) {
  const state = item.connecting;
  if (!state) return;
  item.connecting = null;
  state.waiters.delete(item);
  if (!state.waiters.size && !state.claimed) {
    state.aborted = true;
    state.candidate?.destroy();
    state.socket?.destroy(Error('cancelled'));
  }
}

function abandon(item) {
  item.cancelled = true;
  item.request?.destroy();
  releaseConnectionWaiter(item);
}

function beginH2Connection() {
  const state = {
    aborted: false,
    candidate: null,
    claimed: false,
    promise: null,
    socket: null,
    waiters: new Set()
  };
  state.promise = (async () => {
    const socket = await handshake('h2', value => {
      state.socket = value;
      if (state.aborted) value.destroy(Error('cancelled'));
    });
    if (stopping || state.aborted) {
      socket.destroy();
      throw Error(stopping ? 'shutdown' : 'cancelled');
    }
    const next = http2.connect(config.origin, {
      createConnection: () => socket,
      settings: {enablePush: false, maxHeaderListSize: 65536},
      maxSessionMemory: 8
    });
    state.candidate = next;
    sessions.add(next);
    next.once('close', () => sessions.delete(next));
    next.on('error', () => {});
    next.on('goaway', () => {
      if (session === next) session = undefined;
      next.close();
    });
    await new Promise((resolve, reject) => {
      next.once('connect', resolve);
      next.once('error', reject);
    });
    if (stopping || state.aborted) {
      next.destroy();
      throw Error(stopping ? 'shutdown' : 'cancelled');
    }
    session = next;
    return next;
  })().finally(() => {
    if (connecting === state) connecting = undefined;
  });
  return state;
}

async function h2session(item) {
  if (session && !session.closed && !session.destroyed) return session;
  const state = connecting || (connecting = beginH2Connection());
  state.waiters.add(item);
  item.connecting = state;
  try {
    const active = await state.promise;
    if (!item.cancelled && pending.get(item.id) === item) state.claimed = true;
    return active;
  } finally {
    releaseConnectionWaiter(item);
  }
}

function complete(id, response, error, diagnostic = null) {
  const item = pending.get(id);
  if (!item) return;
  pending.delete(id);
  clearTimeout(item.timer);
  emit({kind: 'response', id, error, diagnostic, connections, ...(response || {})});
}

function cancel(id) {
  const item = pending.get(id);
  if (!item) return;
  abandon(item);
  complete(id, null, 'cancelled');
}

async function request(frame) {
  if (!Number.isSafeInteger(frame.id) || frame.id <= 0 || pending.has(frame.id)) return fatal();
  let url;
  let body;
  let headers;
  try {
    url = parseRequestUrl(frame.uri);
    if (url.origin !== config.origin || !['GET', 'POST'].includes(frame.method) || !['http/1.1', 'h2'].includes(frame.protocol)) throw Error();
    if (typeof frame.body !== 'string' || frame.body.length > Math.ceil(MAX_BODY / 3) * 4) throw Error();
    body = Buffer.from(frame.body, 'base64');
    if (body.toString('base64') !== frame.body || body.length > MAX_BODY) throw Error();
    headers = Object.create(null);
    const normalizedNames = new Set();
    if (!Array.isArray(frame.headers) || frame.headers.length > 128) throw Error();
    for (const pair of frame.headers) {
      if (!Array.isArray(pair) || pair.length !== 2) throw Error();
      const [key, value] = pair;
      if (typeof key !== 'string' || typeof value !== 'string' || !/^[!#$%&'*+.^_`|~0-9A-Za-z-]+$/.test(key) || /[\r\n\0]/.test(value)) throw Error();
      const normalized = key.toLowerCase();
      if (['host', 'connection', 'transfer-encoding', 'upgrade', 'proxy-authorization', 'proxy-connection'].includes(normalized) || normalizedNames.has(normalized)) throw Error();
      if (normalized === 'content-length' && value !== String(body.length)) throw Error();
      normalizedNames.add(normalized);
      headers[key] = value;
    }
    if (!normalizedNames.has('content-length')) headers['Content-Length'] = String(body.length);
    if (Buffer.byteLength(JSON.stringify(headers)) > 65536) throw Error();
  } catch {
    return emit({kind: 'response', id: frame.id, error: 'policy'});
  }

  const item = {id: frame.id, cancelled: false, connecting: null, request: null, timer: setTimeout(() => {
    abandon(item);
    complete(frame.id, null, 'timeout');
  }, 120000)};
  pending.set(frame.id, item);
  const chunks = [];
  let size = 0;
  let status = 0;
  let responseHeaders = {};
  let trailers = {};
  const data = chunk => {
    size += chunk.length;
    if (size > MAX_RESPONSE) {
      item.request?.destroy();
      complete(frame.id, null, 'response_limit');
    } else {
      chunks.push(chunk);
    }
  };
  const end = () => {
    try {
      complete(frame.id, {
        status,
        headers: normalize(responseHeaders),
        trailers: normalize(trailers),
        body: Buffer.concat(chunks).toString('base64'),
        protocol: frame.protocol
      }, null);
    } catch {
      complete(frame.id, null, 'invalid_response');
    }
  };

  try {
    if (frame.protocol === 'h2') {
      const active = await h2session(item);
      if (item.cancelled || !pending.has(frame.id)) return;
      const stream = active.request({':method': frame.method, ':path': url.pathname, ':scheme': 'https', ':authority': url.host, ...headers});
      item.request = stream;
      stream.on('response', value => { status = Number(value[':status']); responseHeaders = value; });
      stream.on('trailers', value => { trailers = value; });
      stream.on('data', data);
      stream.on('end', end);
      stream.on('error', error => complete(
        frame.id, null, classifyTransportError(error), transportDiagnostic(error)));
      stream.on('aborted', () => complete(frame.id, null, 'aborted'));
      stream.end(body);
    } else {
      const outgoing = https.request(url, {method: frame.method, headers, agent}, response => {
        status = response.statusCode;
        responseHeaders = response.headers;
        response.on('data', data);
        response.on('end', () => { trailers = response.trailers; end(); });
        response.on('aborted', () => complete(frame.id, null, 'aborted'));
        response.on('error', () => complete(frame.id, null, 'response_failed'));
      });
      item.request = outgoing;
      outgoing.on('error', error => complete(
        frame.id, null, classifyTransportError(error), transportDiagnostic(error)));
      outgoing.end(body);
    }
  } catch (error) {
    complete(frame.id, null, 'transport_failed', transportDiagnostic(error));
  }
}

function frame(value) {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return fatal();
  if (value.kind === 'request') request(value);
  else if (value.kind === 'cancel' && Number.isSafeInteger(value.id)) cancel(value.id);
  else if (value.kind === 'shutdown') stop(0, true);
  else fatal();
}

function initialize() {
  if (initialized || input.length < INIT_HEADER_BYTES) return false;
  if (!input.subarray(0, MAGIC.length).equals(MAGIC)) return fatal();
  const originLength = input.readUInt32BE(8);
  const caLength = input.readUInt32BE(12);
  const certificateLength = input.readUInt32BE(16);
  const keyLength = input.readUInt32BE(20);
  if (originLength < 1 || originLength > MAX_ORIGIN || caLength < 1 || caLength > MAX_MATERIAL ||
      certificateLength < 1 || certificateLength > MAX_MATERIAL || keyLength < 1 || keyLength > MAX_MATERIAL) return fatal();
  const total = INIT_HEADER_BYTES + originLength + caLength + certificateLength + keyLength;
  if (total > MAX_FRAME) return fatal();
  if (input.length < total) return false;

  const owned = input.subarray(0, total);
  const remainder = Buffer.from(input.subarray(total));
  let offset = INIT_HEADER_BYTES;
  const originBytes = owned.subarray(offset, offset += originLength);
  const ca = owned.subarray(offset, offset += caLength);
  const certificate = owned.subarray(offset, offset += certificateLength);
  const key = owned.subarray(offset, offset + keyLength);
  try {
    const url = parseOrigin(decoder.decode(originBytes));
    context = tls.createSecureContext({
      ca,
      cert: certificate,
      key,
      minVersion: 'TLSv1.2',
      maxVersion: 'TLSv1.3'
    });
    config = {origin: url.origin, hostname: networkHostname(url), port: Number(url.port || 443)};
    agent = new https.Agent({keepAlive: true, maxSockets: 2, maxFreeSockets: 2, timeout: 15000});
    agent.createConnection = (_options, callback) => {
      handshake('http/1.1').then(socket => callback(null, socket), error => callback(error));
    };
    initialized = true;
    input = remainder;
    emit({kind: 'ready', schemaVersion: 2});
    return true;
  } catch {
    remainder.fill(0);
    fatal();
    return false;
  } finally {
    owned.fill(0);
  }
}

function consume() {
  if (!initialized) {
    if (!initialize() || stopping) return;
  }
  while (true) {
    const end = input.indexOf(10);
    if (end < 0) return;
    const line = input.subarray(0, end);
    input = input.subarray(end + 1);
    try {
      const value = JSON.parse(decoder.decode(line));
      frame(value);
      if (stopping) return;
    } catch {
      fatal();
      return;
    }
  }
}

process.stdin.on('data', chunk => {
  if (input.length + chunk.length > MAX_FRAME) return fatal();
  input = Buffer.concat([input, chunk]);
  consume();
});
process.stdin.on('end', () => stop(input.length ? 2 : 0, false));
process.stdin.on('error', fatal);
process.stdout.on('error', fatal);
process.on('uncaughtException', fatal);
process.on('unhandledRejection', fatal);
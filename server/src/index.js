// Disk Duplicator anonymous statistics endpoint (Cloudflare Worker + D1).
// Stores no IP addresses, user agents or headers. Never logs request data.

export const LIMITS = {
  maxBody: 256 * 1024,
  os: 80,
  lang: 8,
  detail: 300,
  summary: 500,
  log: 200000,
  eventsPerHour: 30,
  reportsPerDay: 5,
};

export const KINDS = ['job_ok', 'job_partial', 'job_failed', 'job_cancelled', 'device_lost', 'crash'];
export const MODES = ['backup', 'restore', 'clone', 'verify'];

const ID_RE = /^[0-9a-f]{32}$/;
const VER_RE = /^\d{1,3}\.\d{1,3}\.\d{1,3}$/;

// All SQL lives here so that it is easy to audit (bound parameters only).
export const SQL = {
  upsertInstall:
    'INSERT INTO installs (id, first_seen, last_seen, version, os, lang, runs) VALUES (?1, ?2, ?2, ?3, ?4, ?5, 1) ' +
    'ON CONFLICT(id) DO UPDATE SET last_seen = excluded.last_seen, version = excluded.version, ' +
    'os = excluded.os, lang = excluded.lang, runs = runs + 1',
  // Conditional insert: the limit check and the insert are one atomic statement.
  insertEventLimited:
    'INSERT INTO events (ts, id, version, kind, mode, code, detail) ' +
    'SELECT ?1, ?2, ?3, ?4, ?5, ?6, ?7 WHERE (SELECT COUNT(*) FROM events WHERE id = ?2 AND ts >= ?8) < ?9',
  insertReportLimited:
    'INSERT INTO reports (ts, id, version, mode, summary, log) ' +
    'SELECT ?1, ?2, ?3, ?4, ?5, ?6 WHERE (SELECT COUNT(*) FROM reports WHERE id = ?2 AND ts >= ?7) < ?8',
  statTotal: 'SELECT COUNT(*) AS c FROM installs',
  statSince: 'SELECT COUNT(*) AS c FROM installs WHERE last_seen >= ?1',
  statByVersion: 'SELECT version AS k, COUNT(*) AS c FROM installs GROUP BY version ORDER BY c DESC',
  statEvents: 'SELECT kind AS k, COUNT(*) AS c FROM events WHERE ts >= ?1 GROUP BY kind ORDER BY c DESC',
  statReportCount: 'SELECT COUNT(*) AS c FROM reports',
  statLatestReports: 'SELECT n, ts, version, mode, summary FROM reports ORDER BY n DESC LIMIT 20',
  getReport: 'SELECT n, ts, id, version, mode, summary, log FROM reports WHERE n = ?1',
};

// ---------- pure helpers ----------

export function cleanString(value, max, keepNewlines) {
  if (typeof value !== 'string') return '';
  const re = keepNewlines
    ? /[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F-\u009F]/g
    : /[\u0000-\u001F\u007F-\u009F]/g;
  let s = value.replace(re, '');
  if (s.length > max) s = s.slice(0, max);
  return s;
}

export function validId(id) { return typeof id === 'string' && ID_RE.test(id); }
export function validVersion(v) { return typeof v === 'string' && VER_RE.test(v); }

export function isJsonContentType(ct) {
  if (!ct) return false;
  return /^application\/json\s*(;.*)?$/i.test(ct.trim());
}

function bad(status, message) { return { error: { status: status, message: message } }; }

function optionalMode(b) {
  if (b.mode === undefined || b.mode === null || b.mode === '') return { value: null };
  if (typeof b.mode !== 'string' || MODES.indexOf(b.mode) < 0) return bad(400, 'bad mode');
  return { value: b.mode };
}

// Each parser returns {error: {status, message}} or {value}.
export function parsePing(b) {
  if (!validId(b.id)) return bad(400, 'bad id');
  if (!validVersion(b.v)) return bad(400, 'bad version');
  return { value: { id: b.id, v: b.v, os: cleanString(b.os, LIMITS.os), lang: cleanString(b.lang, LIMITS.lang) } };
}

export function parseEvent(b) {
  if (!validId(b.id)) return bad(400, 'bad id');
  if (!validVersion(b.v)) return bad(400, 'bad version');
  if (typeof b.kind !== 'string' || KINDS.indexOf(b.kind) < 0) return bad(400, 'bad kind');
  const m = optionalMode(b);
  if (m.error) return m;
  let code = null;
  if (b.code !== undefined && b.code !== null) {
    if (typeof b.code !== 'number' || !Number.isSafeInteger(b.code)) return bad(400, 'bad code');
    code = b.code;
  }
  return { value: { id: b.id, v: b.v, kind: b.kind, mode: m.value, code: code, detail: cleanString(b.detail, LIMITS.detail) } };
}

export function parseReport(b) {
  if (!validId(b.id)) return bad(400, 'bad id');
  if (!validVersion(b.v)) return bad(400, 'bad version');
  const m = optionalMode(b);
  if (m.error) return m;
  if (b.log !== undefined && b.log !== null && typeof b.log !== 'string') return bad(400, 'bad log');
  if (typeof b.log === 'string' && b.log.length > LIMITS.log) return bad(413, 'log too large');
  return {
    value: {
      id: b.id, v: b.v, mode: m.value,
      summary: cleanString(b.summary, LIMITS.summary),
      log: cleanString(b.log || '', LIMITS.log, true),
    },
  };
}

function json(status, obj) {
  return new Response(JSON.stringify(obj), {
    status: status,
    headers: { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store' },
  });
}
function fail(status, message) { return json(status, message ? { ok: false, error: message } : { ok: false }); }

function timingSafeEqual(a, b) {
  const x = new TextEncoder().encode(a), y = new TextEncoder().encode(b);
  let diff = x.length ^ y.length;
  const n = Math.max(x.length, y.length);
  for (let i = 0; i < n; i++) diff |= (x[i] || 0) ^ (y[i] || 0);
  return diff === 0;
}

function authorized(request, env) {
  if (!env || typeof env.STATS_TOKEN !== 'string' || env.STATS_TOKEN === '') return false;
  const h = request.headers.get('authorization') || '';
  const m = /^Bearer (.+)$/.exec(h);
  return !!m && timingSafeEqual(m[1], env.STATS_TOKEN);
}

// Reads the body with a hard size cap. Returns {text} or {error}.
async function readBody(request) {
  const cl = request.headers.get('content-length');
  if (cl !== null && cl !== '') {
    const n = Number(cl);
    if (!Number.isFinite(n) || n < 0) return bad(400, 'bad length');
    if (n > LIMITS.maxBody) return bad(413, 'body too large');
  }
  if (!request.body) return { text: '' };
  const reader = request.body.getReader();
  const chunks = [];
  let total = 0;
  for (;;) {
    const r = await reader.read();
    if (r.done) break;
    total += r.value.byteLength;
    if (total > LIMITS.maxBody) {
      try { await reader.cancel(); } catch (e) { /* ignore */ }
      return bad(413, 'body too large');
    }
    chunks.push(r.value);
  }
  const all = new Uint8Array(total);
  let off = 0;
  for (const c of chunks) { all.set(c, off); off += c.byteLength; }
  try {
    return { text: new TextDecoder('utf-8', { fatal: true }).decode(all) };
  } catch (e) {
    return bad(400, 'bad utf-8');
  }
}

async function readJson(request) {
  if (!isJsonContentType(request.headers.get('content-type'))) return bad(415, 'content-type must be application/json');
  const r = await readBody(request);
  if (r.error) return r;
  let obj;
  try { obj = JSON.parse(r.text); } catch (e) { return bad(400, 'bad json'); }
  if (obj === null || typeof obj !== 'object' || Array.isArray(obj)) return bad(400, 'body must be an object');
  return { value: obj };
}

// ---------- handlers ----------

async function handlePost(kind, request, env) {
  const body = await readJson(request);
  if (body.error) return fail(body.error.status, body.error.message);
  const now = new Date();
  const ts = now.toISOString();

  if (kind === 'ping') {
    const p = parsePing(body.value);
    if (p.error) return fail(p.error.status, p.error.message);
    const x = p.value;
    await env.DB.prepare(SQL.upsertInstall).bind(x.id, ts, x.v, x.os, x.lang).run();
    return json(200, { ok: true });
  }
  if (kind === 'event') {
    const p = parseEvent(body.value);
    if (p.error) return fail(p.error.status, p.error.message);
    const x = p.value;
    const since = new Date(now.getTime() - 3600 * 1000).toISOString();
    const res = await env.DB.prepare(SQL.insertEventLimited)
      .bind(ts, x.id, x.v, x.kind, x.mode, x.code, x.detail, since, LIMITS.eventsPerHour).run();
    if (!res || !res.meta || res.meta.changes < 1) return fail(429, 'rate limit');
    return json(200, { ok: true });
  }
  const p = parseReport(body.value);
  if (p.error) return fail(p.error.status, p.error.message);
  const x = p.value;
  const since = new Date(now.getTime() - 24 * 3600 * 1000).toISOString();
  const res = await env.DB.prepare(SQL.insertReportLimited)
    .bind(ts, x.id, x.v, x.mode, x.summary, x.log, since, LIMITS.reportsPerDay).run();
  if (!res || !res.meta || res.meta.changes < 1) return fail(429, 'rate limit');
  return json(200, { ok: true });
}

async function handleStats(env) {
  const day = 24 * 3600 * 1000, now = Date.now();
  const since = function (d) { return new Date(now - d * day).toISOString(); };
  const count = async function (sql, arg) {
    const st = env.DB.prepare(sql);
    const row = await (arg === undefined ? st : st.bind(arg)).first();
    return row ? row.c : 0;
  };
  const group = async function (sql, arg) {
    const st = env.DB.prepare(sql);
    const r = await (arg === undefined ? st : st.bind(arg)).all();
    const out = {};
    for (const row of (r.results || [])) out[row.k === null ? '' : row.k] = row.c;
    return out;
  };
  const latest = await env.DB.prepare(SQL.statLatestReports).all();
  return json(200, {
    ok: true,
    installs: {
      total: await count(SQL.statTotal),
      last_1d: await count(SQL.statSince, since(1)),
      last_7d: await count(SQL.statSince, since(7)),
      last_30d: await count(SQL.statSince, since(30)),
    },
    by_version: await group(SQL.statByVersion),
    events_30d: await group(SQL.statEvents, since(30)),
    reports: { total: await count(SQL.statReportCount), latest: latest.results || [] },
  });
}

async function handleReport(n, env) {
  const row = await env.DB.prepare(SQL.getReport).bind(n).first();
  if (!row) return fail(404);
  const head = 'n: ' + row.n + '\nts: ' + row.ts + '\nversion: ' + row.version + '\nmode: ' + (row.mode || '') +
    '\nsummary: ' + (row.summary || '') + '\n\n';
  return new Response(head + (row.log || ''), {
    status: 200,
    headers: { 'content-type': 'text/plain; charset=utf-8', 'cache-control': 'no-store' },
  });
}

const INFO_TEXT =
  'Disk Duplicator statistics endpoint. Anonymous: a random installation id, the program version, ' +
  'Windows version and language; error reports only when the user sends one. No IP addresses are stored.';

export default {
  async fetch(request, env) {
    try {
      const url = new URL(request.url);
      const path = url.pathname;
      const method = request.method;

      if (path === '/') {
        if (method !== 'GET') return fail(405);
        return new Response(INFO_TEXT, { status: 200, headers: { 'content-type': 'text/plain; charset=utf-8' } });
      }
      const post = { '/v1/ping': 'ping', '/v1/event': 'event', '/v1/report': 'report' }[path];
      if (post) {
        if (method !== 'POST') return fail(405);
        return await handlePost(post, request, env);
      }
      if (path === '/v1/stats') {
        if (method !== 'GET') return fail(405);
        if (!authorized(request, env)) return fail(404);
        return await handleStats(env);
      }
      const m = /^\/v1\/report\/(\d{1,15})$/.exec(path);
      if (m) {
        if (method !== 'GET') return fail(405);
        if (!authorized(request, env)) return fail(404);
        return await handleReport(Number(m[1]), env);
      }
      return fail(404);
    } catch (e) {
      // Deliberately no logging of request data.
      return fail(500, 'internal error');
    }
  },
};

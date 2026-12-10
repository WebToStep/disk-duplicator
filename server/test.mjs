// Dependency-free test: node server/test.mjs  (Node 20+)
import worker, { SQL, cleanString, validId, validVersion } from './src/index.js';

// ---- in-memory fake of the D1 surface the worker uses (dispatch by exact SQL text) ----
function makeDb() {
  const t = { installs: [], events: [], reports: [] };
  const handlers = {
    [SQL.upsertInstall]: (a) => {
      const [id, ts, v, os, lang] = a;
      const row = t.installs.find((r) => r.id === id);
      if (row) { row.last_seen = ts; row.version = v; row.os = os; row.lang = lang; row.runs++; }
      else t.installs.push({ id, first_seen: ts, last_seen: ts, version: v, os, lang, runs: 1 });
      return { changes: 1 };
    },
    [SQL.insertEventLimited]: (a) => {
      const [ts, id, version, kind, mode, code, detail, since, max] = a;
      if (t.events.filter((r) => r.id === id && r.ts >= since).length >= max) return { changes: 0 };
      t.events.push({ n: t.events.length + 1, ts, id, version, kind, mode, code, detail });
      return { changes: 1 };
    },
    [SQL.insertReportLimited]: (a) => {
      const [ts, id, version, mode, summary, log, since, max] = a;
      if (t.reports.filter((r) => r.id === id && r.ts >= since).length >= max) return { changes: 0 };
      t.reports.push({ n: t.reports.length + 1, ts, id, version, mode, summary, log });
      return { changes: 1 };
    },
    [SQL.statTotal]: () => [{ c: t.installs.length }],
    [SQL.statSince]: (a) => [{ c: t.installs.filter((r) => r.last_seen >= a[0]).length }],
    [SQL.statByVersion]: () => group(t.installs, 'version', () => true),
    [SQL.statEvents]: (a) => group(t.events, 'kind', (r) => r.ts >= a[0]),
    [SQL.statReportCount]: () => [{ c: t.reports.length }],
    [SQL.statLatestReports]: () =>
      t.reports.slice().reverse().slice(0, 20).map((r) => ({ n: r.n, ts: r.ts, version: r.version, mode: r.mode, summary: r.summary })),
    [SQL.getReport]: (a) => t.reports.filter((r) => r.n === a[0]),
  };
  function group(rows, key, pred) {
    const m = new Map();
    for (const r of rows) if (pred(r)) m.set(r[key], (m.get(r[key]) || 0) + 1);
    return [...m.entries()].map(([k, c]) => ({ k, c })).sort((a, b) => b.c - a.c);
  }
  const db = {
    prepare(sql) {
      const h = handlers[sql];
      if (!h) throw new Error('unexpected SQL: ' + sql);
      const mk = (args) => ({
        bind: (...a) => mk(a),
        run: async () => { const r = h(args); return { success: true, meta: { changes: r.changes } }; },
        first: async () => { const r = h(args); return r[0] || null; },
        all: async () => ({ results: h(args) }),
      });
      return mk([]);
    },
  };
  return { db, t };
}

let pass = 0, failN = 0;
function check(name, cond) {
  if (cond) { pass++; console.log('PASS ' + name); } else { failN++; console.log('FAIL ' + name); }
}

const ID = 'a'.repeat(32);
const ID2 = '0123456789abcdef0123456789abcdef';
const BASE = 'https://stats.example';
function req(method, path, body, headers) {
  const h = Object.assign({}, headers);
  const init = { method, headers: h };
  if (body !== undefined) {
    if (!('content-type' in h)) h['content-type'] = 'application/json';
    init.body = typeof body === 'string' ? body : JSON.stringify(body);
  }
  return new Request(BASE + path, init);
}
async function call(env, r) {
  const res = await worker.fetch(r, env);
  const text = await res.text();
  let j = null;
  try { j = JSON.parse(text); } catch (e) { /* not json */ }
  return { status: res.status, text, json: j, headers: res.headers };
}
const mkEnv = (token) => { const x = makeDb(); return { env: { DB: x.db, STATS_TOKEN: token }, t: x.t }; };

// ---- pure functions ----
check('validId ok', validId(ID));
check('validId rejects uppercase/short', !validId('A'.repeat(32)) && !validId('abc') && !validId(5));
check('validVersion', validVersion('2.4.0') && !validVersion('2.4') && !validVersion('1.2.3.4') && !validVersion('1000.1.1') && !validVersion('1.2.3 '));
check('cleanString strips controls and caps', cleanString('a\u0000b\nc\u007Fd', 10) === 'abcd' && cleanString('x'.repeat(20), 5) === 'xxxxx');
check('cleanString keeps newlines for logs', cleanString('a\r\nb\tc\u0001', 50, true) === 'a\r\nb\tc');

// ---- ping ----
{
  const { env, t } = mkEnv('tok');
  const p = { id: ID, v: '2.4.0', os: 'Windows 11 10.0.26100', lang: 'ru' };
  let r = await call(env, req('POST', '/v1/ping', p));
  check('ping 1 -> 200 ok', r.status === 200 && r.json.ok === true);
  const first = t.installs[0].first_seen;
  await new Promise((res) => setTimeout(res, 5));
  r = await call(env, req('POST', '/v1/ping', Object.assign({}, p, { v: '2.4.1' })));
  check('ping 2 -> one install, runs 2', t.installs.length === 1 && t.installs[0].runs === 2);
  check('ping keeps first_seen, updates last_seen/version', t.installs[0].first_seen === first && t.installs[0].last_seen > first && t.installs[0].version === '2.4.1');
  r = await call(env, req('POST', '/v1/ping', { id: ID, v: '2.4.0', os: 'x\u0000y'.repeat(60), lang: 'abcdefghijkl' }));
  check('ping truncates/strips os and lang', t.installs[0].os.length === 80 && t.installs[0].os.indexOf('\u0000') < 0 && t.installs[0].lang === 'abcdefgh');
}

// ---- validation ----
{
  const { env, t } = mkEnv('tok');
  const n0 = () => t.installs.length + t.events.length + t.reports.length;
  let r = await call(env, req('POST', '/v1/ping', { id: 'zz', v: '2.4.0' }));
  check('bad id -> 400', r.status === 400 && n0() === 0);
  r = await call(env, req('POST', '/v1/ping', { id: ID, v: 'abc' }));
  check('bad version -> 400', r.status === 400 && n0() === 0);
  r = await call(env, req('POST', '/v1/ping', '{not json'));
  check('bad json -> 400', r.status === 400 && n0() === 0);
  r = await call(env, req('POST', '/v1/ping', '[1]'));
  check('json array -> 400', r.status === 400 && n0() === 0);
  r = await call(env, req('POST', '/v1/ping', { id: ID, v: '2.4.0' }, { 'content-type': 'text/plain' }));
  check('wrong content type -> 415', r.status === 415 && n0() === 0);
  r = await call(env, req('POST', '/v1/ping', { id: ID, v: '2.4.0' }, { 'content-type': 'application/json; charset=utf-8' }));
  check('json with charset accepted', r.status === 200);
  const big = JSON.stringify({ id: ID, v: '2.4.0', os: 'x'.repeat(300 * 1024) });
  const before = n0();
  r = await call(env, req('POST', '/v1/ping', big));
  check('oversized body -> 413, nothing stored', r.status === 413 && n0() === before);
  // oversized with a lying/absent Content-Length: stream the body
  const stream = new ReadableStream({ start(c) { c.enqueue(new TextEncoder().encode(big)); c.close(); } });
  const sreq = new Request(BASE + '/v1/ping', { method: 'POST', headers: { 'content-type': 'application/json' }, body: stream, duplex: 'half' });
  r = await call(env, sreq);
  check('oversized streamed body -> 413', r.status === 413 && n0() === before);
}

// ---- events ----
{
  const { env, t } = mkEnv('tok');
  const ev = (o) => req('POST', '/v1/event', Object.assign({ id: ID, v: '2.4.0', kind: 'job_ok', mode: 'backup', code: 0, detail: 'ok' }, o));
  let r = await call(env, ev({}));
  check('event ok', r.status === 200 && t.events.length === 1);
  r = await call(env, ev({ kind: 'job_weird' }));
  check('event bad kind -> 400', r.status === 400 && t.events.length === 1);
  r = await call(env, ev({ mode: 'format' }));
  check('event bad mode -> 400', r.status === 400);
  r = await call(env, ev({ code: 1.5 }));
  check('event non-integer code -> 400', r.status === 400);
  r = await call(env, ev({ code: '5' }));
  check('event string code -> 400', r.status === 400);
  r = await call(env, ev({ mode: '', code: null, kind: 'crash' }));
  check('event empty mode and null code ok', r.status === 200 && t.events[1].mode === null && t.events[1].code === null);
  for (const k of ['job_ok', 'job_partial', 'job_failed', 'job_cancelled', 'device_lost', 'crash']) {
    r = await call(env, ev({ kind: k, id: ID2 }));
    if (r.status !== 200) check('kind accepted ' + k, false);
  }
  check('all whitelisted kinds accepted', t.events.filter((e) => e.id === ID2).length === 6);
  r = await call(env, ev({ id: ID2, detail: 'd'.repeat(1000) }));
  check('event detail truncated to 300', t.events[t.events.length - 1].detail.length === 300);
}

// ---- rate limits ----
{
  const { env, t } = mkEnv('tok');
  const ev = (id) => req('POST', '/v1/event', { id, v: '2.4.0', kind: 'job_ok', mode: 'verify', code: 0, detail: '' });
  let last;
  for (let i = 0; i < 30; i++) last = await call(env, ev(ID));
  check('30 events accepted', last.status === 200 && t.events.length === 30);
  last = await call(env, ev(ID));
  check('31st event -> 429, not stored', last.status === 429 && t.events.length === 30);
  last = await call(env, ev(ID2));
  check('other id unaffected', last.status === 200 && t.events.length === 31);

  const rp = (id) => req('POST', '/v1/report', { id, v: '2.4.0', mode: 'clone', summary: 's', log: 'line1\nline2' });
  for (let i = 0; i < 5; i++) last = await call(env, rp(ID));
  check('5 reports accepted', last.status === 200 && t.reports.length === 5);
  last = await call(env, rp(ID));
  check('6th report -> 429, not stored', last.status === 429 && t.reports.length === 5);
}

// ---- reports ----
{
  const { env, t } = mkEnv('tok');
  let r = await call(env, req('POST', '/v1/report', { id: ID, v: '2.4.0', mode: 'restore', summary: 'x'.repeat(900), log: 'a\u0000b\nc' }));
  check('report ok, summary cut to 500, log cleaned', r.status === 200 && t.reports[0].summary.length === 500 && t.reports[0].log === 'ab\nc');
  r = await call(env, req('POST', '/v1/report', { id: ID, v: '2.4.0', mode: 'restore', summary: 's', log: 'x'.repeat(200001) }));
  check('report log > 200000 -> 413', r.status === 413 && t.reports.length === 1);
  r = await call(env, req('POST', '/v1/report', { id: ID, v: '2.4.0', mode: 'restore', summary: 's', log: 'x'.repeat(200000) }));
  check('report log == 200000 accepted', r.status === 200 && t.reports.length === 2);
}

// ---- info page, stats, routing ----
{
  const { env } = mkEnv('secret');
  let r = await call(env, req('GET', '/'));
  check('GET / plain text', r.status === 200 && r.headers.get('content-type').startsWith('text/plain') && r.text.startsWith('Disk Duplicator statistics endpoint.') && r.text.endsWith('No IP addresses are stored.'));

  await call(env, req('POST', '/v1/ping', { id: ID, v: '2.4.0', os: 'w', lang: 'en' }));
  await call(env, req('POST', '/v1/ping', { id: ID2, v: '2.3.1', os: 'w', lang: 'ru' }));
  await call(env, req('POST', '/v1/event', { id: ID, v: '2.4.0', kind: 'job_ok', mode: 'backup', code: 0, detail: '' }));
  await call(env, req('POST', '/v1/event', { id: ID, v: '2.4.0', kind: 'job_ok', mode: 'backup', code: 0, detail: '' }));
  await call(env, req('POST', '/v1/event', { id: ID, v: '2.4.0', kind: 'crash', mode: '', code: 5, detail: 'boom' }));
  await call(env, req('POST', '/v1/report', { id: ID, v: '2.4.0', mode: 'backup', summary: 'sum', log: 'LOGTEXT' }));

  r = await call(env, req('GET', '/v1/stats'));
  check('stats without token -> 404', r.status === 404);
  r = await call(env, req('GET', '/v1/stats', undefined, { authorization: 'Bearer wrong' }));
  check('stats wrong token -> 404', r.status === 404);
  r = await call(env, req('GET', '/v1/stats', undefined, { authorization: 'Bearer secret' }));
  check('stats with token -> 200', r.status === 200 && r.json.ok === true);
  check('stats installs numbers', r.json.installs.total === 2 && r.json.installs.last_1d === 2 && r.json.installs.last_7d === 2 && r.json.installs.last_30d === 2);
  check('stats by version / events / reports', r.json.by_version['2.4.0'] === 1 && r.json.by_version['2.3.1'] === 1 &&
    r.json.events_30d.job_ok === 2 && r.json.events_30d.crash === 1 && r.json.reports.total === 1 &&
    r.json.reports.latest.length === 1 && r.json.reports.latest[0].summary === 'sum' && !('log' in r.json.reports.latest[0]));

  r = await call(env, req('GET', '/v1/report/1', undefined, { authorization: 'Bearer secret' }));
  check('report by n -> text/plain with log', r.status === 200 && r.headers.get('content-type').startsWith('text/plain') && r.text.endsWith('LOGTEXT'));
  r = await call(env, req('GET', '/v1/report/99', undefined, { authorization: 'Bearer secret' }));
  check('missing report -> 404', r.status === 404);
  r = await call(env, req('GET', '/v1/report/1'));
  check('report without token -> 404', r.status === 404);

  const noSecret = mkEnv(undefined).env;
  r = await call(noSecret, req('GET', '/v1/stats', undefined, { authorization: 'Bearer undefined' }));
  check('no secret configured -> stats 404', r.status === 404);
  r = await call(noSecret, req('GET', '/v1/stats', undefined, { authorization: 'Bearer ' }));
  check('no secret, empty bearer -> 404', r.status === 404);

  r = await call(env, req('GET', '/nope'));
  check('unknown route -> 404 {ok:false}', r.status === 404 && r.json && r.json.ok === false);
  r = await call(env, req('GET', '/v1/ping'));
  check('GET on POST route -> 405', r.status === 405);
  r = await call(env, req('POST', '/v1/stats', {}));
  check('POST on stats -> 405', r.status === 405);
  r = await call(env, req('POST', '/', {}));
  check('POST / -> 405', r.status === 405);
  r = await call(env, req('DELETE', '/v1/report/1'));
  check('DELETE report -> 405', r.status === 405);
  check('no CORS headers', r.headers.get('access-control-allow-origin') === null);
}

console.log('\n' + pass + ' passed, ' + failN + ' failed');
process.exit(failN ? 1 : 0);

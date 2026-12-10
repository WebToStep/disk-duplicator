import { runDaily } from "./cron";
import { buildReportMessage, sendOrQueue } from "./notify";
import { clip, compareVersions, newReportId, type Env } from "./util";

export type { Env } from "./util";

const MAX_BODY = 64 * 1024;
const MAX_PER_INSTALL_PER_DAY = 200;

function json(status: number, body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { "content-type": "application/json", "cache-control": "no-store" },
  });
}

const fail = (status: number, error: string) => json(status, { error });

/** Reads the body, giving up as soon as it exceeds the limit. Returns null if too large. */
async function readLimited(request: Request): Promise<string | null> {
  if (!request.body) return "";
  const reader = request.body.getReader();
  const chunks: Uint8Array[] = [];
  let total = 0;
  for (;;) {
    const { done, value } = await reader.read();
    if (done) break;
    total += value.byteLength;
    if (total > MAX_BODY) {
      await reader.cancel();
      return null;
    }
    chunks.push(value);
  }
  const all = new Uint8Array(total);
  let off = 0;
  for (const c of chunks) {
    all.set(c, off);
    off += c.byteLength;
  }
  return new TextDecoder().decode(all);
}

type Json = Record<string, unknown>;

interface Valid {
  kind: "job" | "crash";
  app: string;
  fingerprint: string;
  install: string | null;
  expected: boolean;
  title: string;
  body: Json;
}

function validate(body: unknown): Valid | string {
  if (!body || typeof body !== "object" || Array.isArray(body)) return "body must be a JSON object";
  const b = body as Json;
  if (b.schema !== 1) return "unsupported schema";
  if (b.kind !== "job" && b.kind !== "crash") return "bad kind";
  if (typeof b.app !== "string" || !/^\d+\.\d+\.\d+$/.test(b.app)) return "bad app version";
  if (typeof b.fingerprint !== "string" || !/^[0-9a-fA-F]{64}$/.test(b.fingerprint)) return "bad fingerprint";
  let install: string | null = null;
  if (b.install !== undefined && b.install !== null) {
    if (typeof b.install !== "string" || b.install.length < 1 || b.install.length > 64) return "bad install";
    install = b.install;
  }
  if (b.expected !== undefined && typeof b.expected !== "boolean") return "bad expected";
  const err = b.error && typeof b.error === "object" && !Array.isArray(b.error) ? (b.error as Json) : {};
  const type = typeof err.type === "string" ? err.type : "";
  const key = typeof err.key === "string" ? err.key : "";
  const msg = typeof err.message === "string" ? err.message.split(/\r?\n/)[0] : "";
  const title = clip([type, key, msg].filter(Boolean).join(" ") || "(no error info)", 300);
  return {
    kind: b.kind,
    app: b.app,
    fingerprint: b.fingerprint.toLowerCase(),
    install,
    expected: b.expected === true,
    title,
    body: b,
  };
}

async function handleReport(request: Request, env: Env, ctx: ExecutionContext): Promise<Response> {
  if (request.headers.get("X-DD-App") !== env.APP_KEY) return fail(401, "unauthorized");

  // Client IP is used only as the rate-limit key and is never stored or logged.
  const key = request.headers.get("CF-Connecting-IP") || "unknown";
  const rl = await env.RATE_LIMITER.limit({ key });
  if (!rl.success) return fail(429, "too many requests");

  const ct = (request.headers.get("Content-Type") || "").split(";")[0].trim().toLowerCase();
  if (ct !== "application/json") return fail(415, "content type must be application/json");

  const declared = request.headers.get("Content-Length");
  if (declared !== null && Number(declared) > MAX_BODY) return fail(413, "report too large");
  const text = await readLimited(request);
  if (text === null) return fail(413, "report too large");

  let parsed: unknown;
  try {
    parsed = JSON.parse(text);
  } catch {
    return fail(400, "invalid JSON");
  }
  const v = validate(parsed);
  if (typeof v === "string") return fail(400, v);

  const now = new Date();
  const nowIso = now.toISOString();

  if (v.install) {
    const row = await env.DB.prepare(
      `INSERT INTO install_daily (install, day, count) VALUES (?, ?, 1)
       ON CONFLICT(install, day) DO UPDATE SET count = count + 1 RETURNING count`,
    )
      .bind(v.install, nowIso.slice(0, 10))
      .first<{ count: number }>();
    if (row && row.count > MAX_PER_INSTALL_PER_DAY) return fail(429, "daily limit for this install reached");
  }

  const existing = await env.DB.prepare("SELECT status, fixed_in, expected FROM groups WHERE fingerprint = ?")
    .bind(v.fingerprint)
    .first<{ status: string; fixed_in: string | null; expected: number }>();
  const isNew = !existing;
  const cmp = existing?.status === "fixed" && existing.fixed_in ? compareVersions(v.app, existing.fixed_in) : null;
  const regression = cmp !== null && cmp >= 0;

  let id = "";
  let stored = false;
  for (let attempt = 0; attempt < 5 && !stored; attempt++) {
    id = newReportId();
    const stmts = [
      env.DB.prepare(
        `INSERT INTO groups (fingerprint, title, kind, expected, first_seen, last_seen, count, installs, first_app, last_app, status)
         VALUES (?, ?, ?, ?, ?, ?, 1, 0, ?, ?, 'new')
         ON CONFLICT(fingerprint) DO UPDATE SET count = count + 1, last_seen = excluded.last_seen, last_app = excluded.last_app`,
      ).bind(v.fingerprint, v.title, v.kind, v.expected ? 1 : 0, nowIso, nowIso, v.app, v.app),
      env.DB.prepare("INSERT INTO reports (id, received_at, fingerprint, app, install, body) VALUES (?, ?, ?, ?, ?, ?)").bind(
        id, nowIso, v.fingerprint, v.app, v.install, text,
      ),
    ];
    if (v.install) {
      stmts.push(
        env.DB.prepare("INSERT OR IGNORE INTO group_installs (fingerprint, install) VALUES (?, ?)").bind(
          v.fingerprint, v.install,
        ),
      );
    }
    stmts.push(
      env.DB.prepare(
        "UPDATE groups SET installs = (SELECT COUNT(*) FROM group_installs WHERE fingerprint = ?1) WHERE fingerprint = ?1",
      ).bind(v.fingerprint),
    );
    if (regression) {
      stmts.push(env.DB.prepare("UPDATE groups SET status = 'new' WHERE fingerprint = ? AND status = 'fixed'").bind(v.fingerprint));
    }
    try {
      await env.DB.batch(stmts);
      stored = true;
    } catch (e) {
      // The batch is atomic. Retry only on an id collision; anything else is a real failure.
      if (!/UNIQUE|constraint/i.test(String(e)) || attempt === 4) {
        console.error("store failed", String(e));
        return fail(500, "storage error");
      }
    }
  }

  const groupExpected = existing ? existing.expected === 1 : v.expected;
  if (!groupExpected && (isNew || regression)) {
    ctx.waitUntil(
      (async () => {
        const g = await env.DB.prepare("SELECT title, count, installs FROM groups WHERE fingerprint = ?")
          .bind(v.fingerprint)
          .first<{ title: string; count: number; installs: number }>();
        const text = buildReportMessage({
          id,
          regression,
          title: g?.title ?? v.title,
          count: g?.count ?? 1,
          installs: g?.installs ?? 0,
          body: v.body,
        });
        await sendOrQueue(env, text);
      })().catch((e) => console.error("notify failed", String(e))),
    );
  }

  return json(200, { id });
}

export default {
  async fetch(request: Request, env: Env, ctx: ExecutionContext): Promise<Response> {
    const url = new URL(request.url);
    if (request.method === "POST" && url.pathname === "/v1/report") {
      try {
        return await handleReport(request, env, ctx);
      } catch (e) {
        console.error("unhandled", String(e));
        return fail(500, "internal error");
      }
    }
    return fail(404, "not found");
  },

  async scheduled(_event: ScheduledController, env: Env, _ctx: ExecutionContext): Promise<void> {
    await runDaily(env);
  },
} satisfies ExportedHandler<Env>;

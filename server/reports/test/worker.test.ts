import { createExecutionContext, createScheduledController, waitOnExecutionContext } from "cloudflare:test";
import { env as baseEnv } from "cloudflare:workers";
import { afterEach, beforeEach, describe, expect, it, vi, type MockInstance } from "vitest";
import worker from "../src/index";
import type { Env } from "../src/util";

const FP_A = "a".repeat(64);
const FP_B = "b".repeat(64);
const KEY = "test-app-key";
const DAY = 86_400_000;

const allow: RateLimit = { limit: async () => ({ success: true }) };
const deny: RateLimit = { limit: async () => ({ success: false }) };

function makeEnv(over: Partial<Env> = {}): Env {
  return { DB: baseEnv.DB, APP_KEY: KEY, RATE_LIMITER: allow, ...over };
}
const withTelegram = (over: Partial<Env> = {}) => makeEnv({ TELEGRAM_TOKEN: "TEST:token", TELEGRAM_CHAT: "42", ...over });

function report(over: Record<string, unknown> = {}) {
  return {
    schema: 1,
    kind: "job",
    app: "2.3.1",
    os: "10.0.26100",
    install: "install-1",
    mode: "clone",
    source: { type: "disk", bus: "NVMe" },
    target: { type: "disk", bus: "USB" },
    error: {
      key: "err.chunk",
      type: "IOException",
      message: "Write verification failed at byte offset <n>",
      hresult: "0x80070017",
      stack: ["DiskDuplicator.DiskTarget.Write", "DiskDuplicator.Engine.Clone"],
    },
    expected: false,
    fingerprint: FP_A,
    ...over,
  };
}

function post(body: unknown, headers: Record<string, string> = {}, raw?: string): Request {
  return new Request("https://dd-reports.example.workers.dev/v1/report", {
    method: "POST",
    headers: { "Content-Type": "application/json", "X-DD-App": KEY, "CF-Connecting-IP": "203.0.113.7", ...headers },
    body: raw ?? JSON.stringify(body),
  });
}

async function call(req: Request, e: Env = makeEnv()): Promise<Response> {
  const ctx = createExecutionContext();
  const res = await worker.fetch(req, e, ctx);
  await waitOnExecutionContext(ctx);
  return res;
}

async function runCron(e: Env): Promise<void> {
  const ctx = createExecutionContext();
  await worker.scheduled(createScheduledController({ cron: "0 4 * * *" }), e, ctx);
  await waitOnExecutionContext(ctx);
}

const q = <T>(sql: string, ...args: unknown[]) =>
  baseEnv.DB.prepare(sql).bind(...args).all<T>().then((r) => r.results);

let fetchSpy: MockInstance<typeof fetch>;

beforeEach(async () => {
  for (const t of ["reports", "group_installs", "groups", "install_daily", "outbox"]) {
    await baseEnv.DB.exec(`DELETE FROM ${t}`);
  }
  fetchSpy = vi.spyOn(globalThis, "fetch").mockImplementation(async () => new Response('{"ok":true}', { status: 200 }));
});
afterEach(() => vi.restoreAllMocks());

describe("POST /v1/report: accept and group", () => {
  it("accepts a valid report and stores it as received", async () => {
    const body = report();
    const raw = JSON.stringify(body);
    const res = await call(post(null, {}, raw));
    expect(res.status).toBe(200);
    const { id } = (await res.json()) as { id: string };
    expect(id).toMatch(/^R-[2-9A-HJKMNP-Z]{5}$/);
    const rows = await q<{ body: string; fingerprint: string; install: string }>("SELECT * FROM reports WHERE id = ?", id);
    expect(rows).toHaveLength(1);
    expect(rows[0].body).toBe(raw);
    const g = await q<{ count: number; installs: number; first_app: string; status: string; title: string }>("SELECT * FROM groups");
    expect(g).toHaveLength(1);
    expect(g[0]).toMatchObject({ count: 1, installs: 1, first_app: "2.3.1", status: "new" });
    expect(g[0].title).toContain("IOException err.chunk");
  });

  it("groups the same fingerprint and counts installs distinctly", async () => {
    await call(post(report({ install: "i1", app: "2.3.0" })));
    await call(post(report({ install: "i1", app: "2.3.1" })));
    await call(post(report({ install: "i2", app: "2.3.1" })));
    const g = await q<{ count: number; installs: number; first_app: string; last_app: string }>("SELECT * FROM groups");
    expect(g).toHaveLength(1);
    expect(g[0]).toMatchObject({ count: 3, installs: 2, first_app: "2.3.0", last_app: "2.3.1" });
    expect(await q("SELECT id FROM reports")).toHaveLength(3);
  });

  it("generates unique ids", async () => {
    const ids = new Set<string>();
    for (let i = 0; i < 20; i++) {
      ids.add(((await (await call(post(report({ install: "i" + i })))).json()) as { id: string }).id);
    }
    expect(ids.size).toBe(20);
  });

  it("does not store the client IP anywhere", async () => {
    await call(post(report()));
    const dump = JSON.stringify(await q("SELECT * FROM reports")) + JSON.stringify(await q("SELECT * FROM groups"));
    expect(dump).not.toContain("203.0.113.7");
  });
});

describe("POST /v1/report: rejections", () => {
  it.each([
    ["schema", { schema: 2 }],
    ["kind", { kind: "other" }],
    ["version", { app: "2.3" }],
    ["version text", { app: "v2.3.1" }],
    ["fingerprint short", { fingerprint: "abc" }],
    ["fingerprint non-hex", { fingerprint: "z".repeat(64) }],
  ])("400 on bad %s", async (_n, over) => {
    const res = await call(post(report(over)));
    expect(res.status).toBe(400);
    expect(((await res.json()) as { error: string }).error).toBeTruthy();
    expect(await q("SELECT id FROM reports")).toHaveLength(0);
  });

  it("400 on invalid JSON and non-object JSON", async () => {
    expect((await call(post(null, {}, "{nope"))).status).toBe(400);
    expect((await call(post(null, {}, "[1]"))).status).toBe(400);
  });

  it("401 on missing or wrong X-DD-App", async () => {
    expect((await call(post(report(), { "X-DD-App": "" }))).status).toBe(401);
    expect((await call(post(report(), { "X-DD-App": "wrong" }))).status).toBe(401);
    const noHeader = new Request("https://x/v1/report", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(report()),
    });
    expect((await call(noHeader)).status).toBe(401);
  });

  it("413 on bodies over 64 KB (declared and actual)", async () => {
    const big = JSON.stringify(report({ log: ["x".repeat(70 * 1024)] }));
    expect((await call(post(null, {}, big))).status).toBe(413);
    // No Content-Length: a stream is checked by actual size.
    const stream = new ReadableStream({
      start(c) {
        c.enqueue(new TextEncoder().encode(big));
        c.close();
      },
    });
    const req = new Request("https://x/v1/report", {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-DD-App": KEY },
      body: stream,
      duplex: "half",
    } as RequestInit);
    expect((await call(req)).status).toBe(413);
    expect(await q("SELECT id FROM reports")).toHaveLength(0);
  });

  it("415 on wrong content type", async () => {
    const res = await call(post(report(), { "Content-Type": "text/plain" }));
    expect(res.status).toBe(415);
  });

  it("429 when the rate limiter refuses", async () => {
    const res = await call(post(report()), makeEnv({ RATE_LIMITER: deny }));
    expect(res.status).toBe(429);
    expect(await q("SELECT id FROM reports")).toHaveLength(0);
  });

  it("uses the client IP as the rate-limit key", async () => {
    const limit = vi.fn(async () => ({ success: true }));
    await call(post(report()), makeEnv({ RATE_LIMITER: { limit } }));
    expect(limit).toHaveBeenCalledWith({ key: "203.0.113.7" });
  });

  it("429 after 200 reports from one install in a day", async () => {
    const day = new Date().toISOString().slice(0, 10);
    await baseEnv.DB.prepare("INSERT INTO install_daily (install, day, count) VALUES ('busy', ?, 200)").bind(day).run();
    expect((await call(post(report({ install: "busy" })))).status).toBe(429);
    expect((await call(post(report({ install: "other" })))).status).toBe(200);
  });

  it("404 for other paths and methods", async () => {
    expect((await call(new Request("https://x/"))).status).toBe(404);
    expect((await call(new Request("https://x/v1/report"))).status).toBe(404);
    expect((await call(new Request("https://x/admin"))).status).toBe(404);
    expect((await call(new Request("https://x/v1/other", { method: "POST" }))).status).toBe(404);
  });
});

describe("Telegram notifications", () => {
  it("a new non-expected group sends exactly one escaped message", async () => {
    const evil = report({
      error: {
        key: "err.x",
        type: "IOException",
        message: "bad <b>tag</b> & <script>alert(1)</script>",
        stack: ["A.B<T>.Run", "C & D"],
      },
      mode: "<i>x</i>",
    });
    const res = await call(post(evil), withTelegram());
    expect(res.status).toBe(200);
    expect(fetchSpy).toHaveBeenCalledTimes(1);
    const [url, init] = fetchSpy.mock.calls[0] as [string, RequestInit];
    expect(url).toBe("https://api.telegram.org/botTEST:token/sendMessage");
    const sent = JSON.parse(init.body as string);
    expect(sent.chat_id).toBe("42");
    expect(sent.parse_mode).toBe("HTML");
    expect(sent.text.length).toBeLessThanOrEqual(4096);
    expect(sent.text).toContain("&lt;b&gt;tag&lt;/b&gt;");
    expect(sent.text).toContain("&lt;script&gt;");
    expect(sent.text).not.toContain("<script>");
    expect(sent.text).not.toContain("<i>x</i>");
    expect(sent.text).toContain("A.B&lt;T&gt;.Run");
    expect(sent.text).toContain("C &amp; D");
    expect(sent.text).toContain("2.3.1");
    expect(sent.text).toContain("10.0.26100");
    expect(sent.text).toContain("NVMe");
    expect(sent.text).toContain("USB");
    const { id } = (await res.json()) as { id: string };
    expect(sent.text).toContain(id);
    expect(await q("SELECT id FROM outbox")).toHaveLength(0);
  });

  it("does not message again for a known group", async () => {
    await call(post(report()), withTelegram());
    await call(post(report({ install: "i2" })), withTelegram());
    expect(fetchSpy).toHaveBeenCalledTimes(1);
  });

  it("an expected group never sends a message", async () => {
    await call(post(report({ expected: true })), withTelegram());
    await call(post(report({ expected: true, install: "i2" })), withTelegram());
    expect(fetchSpy).not.toHaveBeenCalled();
    expect(await q("SELECT id FROM outbox")).toHaveLength(0);
  });

  it("keeps a long stack within 4096 characters", async () => {
    const stack = Array.from({ length: 200 }, (_, i) => `Namespace.Class${i}.Method<<>>&${"x".repeat(100)}`);
    await call(post(report({ error: { key: "k", type: "T", message: "m".repeat(5000), stack } })), withTelegram());
    const sent = JSON.parse((fetchSpy.mock.calls[0][1] as RequestInit).body as string);
    expect(sent.text.length).toBeLessThanOrEqual(4096);
  });

  it("a fixed group reports a regression for version >= fixed_in only", async () => {
    await call(post(report({ app: "2.3.0" })), withTelegram());
    fetchSpy.mockClear();
    await baseEnv.DB.prepare("UPDATE groups SET status='fixed', fixed_in='2.4.0' WHERE fingerprint=?").bind(FP_A).run();

    await call(post(report({ app: "2.3.9", install: "i2" })), withTelegram());
    expect(fetchSpy).not.toHaveBeenCalled();
    expect((await q<{ status: string }>("SELECT status FROM groups"))[0].status).toBe("fixed");

    await call(post(report({ app: "2.10.0", install: "i3" })), withTelegram());
    expect(fetchSpy).toHaveBeenCalledTimes(1);
    const sent = JSON.parse((fetchSpy.mock.calls[0][1] as RequestInit).body as string);
    expect(sent.text).toContain("Вернулась");
    expect((await q<{ status: string }>("SELECT status FROM groups"))[0].status).toBe("new");
  });

  it("failure puts the message in outbox; cron retries it", async () => {
    fetchSpy.mockImplementation(async () => new Response("nope", { status: 500 }));
    const res = await call(post(report()), withTelegram());
    expect(res.status).toBe(200);
    const box = await q<{ id: number; text: string; attempts: number }>("SELECT * FROM outbox");
    expect(box).toHaveLength(1);
    expect(box[0].attempts).toBe(1);
    expect(box[0].text).toContain("IOException");

    fetchSpy.mockClear();
    fetchSpy.mockImplementation(async () => new Response('{"ok":true}', { status: 200 }));
    await runCron(withTelegram());
    const urls = fetchSpy.mock.calls.map((c) => (JSON.parse((c[1] as RequestInit).body as string) as { text: string }).text);
    expect(urls.some((t) => t.includes("IOException"))).toBe(true);
    expect(await q("SELECT id FROM outbox")).toHaveLength(0);
  });

  it("a thrown fetch also goes to outbox, and attempts stop at 10", async () => {
    fetchSpy.mockImplementation(async () => {
      throw new Error("network down");
    });
    await call(post(report()), withTelegram());
    expect(await q("SELECT id FROM outbox")).toHaveLength(1);
    for (let i = 0; i < 12; i++) await runCron(withTelegram());
    const rows = await q<{ attempts: number; text: string }>("SELECT attempts, text FROM outbox WHERE text LIKE '%Новая ошибка%'");
    expect(rows).toHaveLength(1);
    expect(rows[0].attempts).toBe(10);
    fetchSpy.mockClear();
    await runCron(withTelegram());
    const texts = fetchSpy.mock.calls.map((c) => (JSON.parse((c[1] as RequestInit).body as string) as { text: string }).text);
    expect(texts.some((t) => t.includes("Новая ошибка"))).toBe(false);
  });

  it("without TELEGRAM_TOKEN messages go to outbox and nothing crashes", async () => {
    const res = await call(post(report()), makeEnv());
    expect(res.status).toBe(200);
    expect(fetchSpy).not.toHaveBeenCalled();
    const box = await q<{ attempts: number }>("SELECT * FROM outbox");
    expect(box).toHaveLength(1);
    expect(box[0].attempts).toBe(0);
    await runCron(makeEnv());
    expect(fetchSpy).not.toHaveBeenCalled();
  });
});

describe("daily cron", () => {
  async function seed(fp: string, over: Record<string, unknown>) {
    await call(post(report({ fingerprint: fp, ...over })));
  }

  it("digest text covers totals, new groups, top, expected line and versions", async () => {
    await seed(FP_A, { install: "i1", app: "2.3.1" });
    await seed(FP_A, { install: "i2", app: "2.3.1" });
    await seed(FP_A, { install: "i2", app: "2.3.0" });
    await seed(FP_B, { install: "i3", app: "2.3.1", expected: true });
    await baseEnv.DB.exec("DELETE FROM outbox"); // the new-group message queued while no token was set
    fetchSpy.mockClear();

    await runCron(withTelegram());
    expect(fetchSpy).toHaveBeenCalledTimes(1);
    const text = JSON.parse((fetchSpy.mock.calls[0][1] as RequestInit).body as string).text as string;
    expect(text).toContain("Сводка за 24 часа");
    expect(text).toContain("Отчётов: 4, установок: 3");
    expect(text).toContain("Новых групп: 1");
    expect(text).toContain("1. IOException err.chunk");
    expect(text).toContain("установок 2, отчётов 3");
    expect(text).toContain("Ожидаемые ошибки: 1 отчётов в 1 группах");
    expect(text).toContain("2.3.1: 3");
    expect(text).toContain("2.3.0: 1");
  });

  it("cleanup deletes only reports older than 90 days", async () => {
    await seed(FP_A, { install: "i1" });
    const old = new Date(Date.now() - 91 * DAY).toISOString();
    const recent = new Date(Date.now() - 89 * DAY).toISOString();
    const ins = baseEnv.DB.prepare("INSERT INTO reports (id, received_at, fingerprint, app, install, body) VALUES (?, ?, ?, '2.3.1', 'x', '{}')");
    await baseEnv.DB.batch([ins.bind("R-OLD22", old, FP_A), ins.bind("R-NEW22", recent, FP_A)]);

    await runCron(makeEnv());
    const ids = (await q<{ id: string }>("SELECT id FROM reports")).map((r) => r.id).sort();
    expect(ids).toContain("R-NEW22");
    expect(ids).not.toContain("R-OLD22");
    expect(ids).toHaveLength(2);
    expect(await q("SELECT fingerprint FROM groups")).toHaveLength(1);
  });
});

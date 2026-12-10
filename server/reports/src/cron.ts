import { retryOutbox, sendOrQueue, MAX_ATTEMPTS, fitMessage } from "./notify";
import { clip, escapeHtml, type Env } from "./util";

const DAY_MS = 86_400_000;
export const RETENTION_DAYS = 90;

export async function buildDigest(env: Env, now: Date): Promise<string> {
  const since = new Date(now.getTime() - DAY_MS).toISOString();
  const db = env.DB;

  const totals = await db
    .prepare("SELECT COUNT(*) AS n, COUNT(DISTINCT install) AS installs FROM reports WHERE received_at >= ?")
    .bind(since)
    .first<{ n: number; installs: number }>();
  const newGroups = await db
    .prepare("SELECT COUNT(*) AS n FROM groups WHERE first_seen >= ? AND expected = 0")
    .bind(since)
    .first<{ n: number }>();
  const expected = await db
    .prepare(
      `SELECT COUNT(*) AS n, COUNT(DISTINCT r.fingerprint) AS groups
       FROM reports r JOIN groups g ON g.fingerprint = r.fingerprint
       WHERE r.received_at >= ? AND g.expected = 1`,
    )
    .bind(since)
    .first<{ n: number; groups: number }>();
  const top = await db
    .prepare(
      `SELECT g.title AS title, COUNT(*) AS n, COUNT(DISTINCT r.install) AS installs
       FROM reports r JOIN groups g ON g.fingerprint = r.fingerprint
       WHERE r.received_at >= ? AND g.expected = 0
       GROUP BY r.fingerprint ORDER BY installs DESC, n DESC, g.title LIMIT 10`,
    )
    .bind(since)
    .all<{ title: string; n: number; installs: number }>();
  const versions = await db
    .prepare("SELECT app, COUNT(*) AS n FROM reports WHERE received_at >= ? GROUP BY app ORDER BY n DESC, app LIMIT 20")
    .bind(since)
    .all<{ app: string; n: number }>();

  const lines: string[] = [];
  lines.push("📊 <b>Сводка за 24 часа</b>");
  lines.push(`Отчётов: ${totals?.n ?? 0}, установок: ${totals?.installs ?? 0}`);
  lines.push(`Новых групп: ${newGroups?.n ?? 0}`);
  if (top.results.length) {
    lines.push("<b>Топ групп по установкам:</b>");
    top.results.forEach((g, i) =>
      lines.push(`${i + 1}. ${escapeHtml(clip(g.title, 100))} - установок ${g.installs}, отчётов ${g.n}`),
    );
  }
  lines.push(`Ожидаемые ошибки: ${expected?.n ?? 0} отчётов в ${expected?.groups ?? 0} группах`);
  if (versions.results.length) {
    lines.push("Версии: " + versions.results.map((v) => `${escapeHtml(v.app)}: ${v.n}`).join(", "));
  }
  return fitMessage(lines);
}

export async function cleanup(env: Env, now: Date): Promise<void> {
  const cutoff = new Date(now.getTime() - RETENTION_DAYS * DAY_MS).toISOString();
  await env.DB.prepare("DELETE FROM reports WHERE received_at < ?").bind(cutoff).run();
  const oldDay = new Date(now.getTime() - 3 * DAY_MS).toISOString().slice(0, 10);
  await env.DB.prepare("DELETE FROM install_daily WHERE day < ?").bind(oldDay).run();
  const oldOutbox = new Date(now.getTime() - 7 * DAY_MS).toISOString();
  await env.DB.prepare("DELETE FROM outbox WHERE attempts >= ? AND created_at < ?")
    .bind(MAX_ATTEMPTS, oldOutbox)
    .run();
}

/** Daily cron: digest, then outbox retry, then cleanup. Each step is isolated from failures of the others. */
export async function runDaily(env: Env, now: Date = new Date()): Promise<void> {
  try {
    await sendOrQueue(env, await buildDigest(env, now));
  } catch (e) {
    console.error("digest failed", String(e));
  }
  try {
    await retryOutbox(env);
  } catch (e) {
    console.error("outbox retry failed", String(e));
  }
  try {
    await cleanup(env, now);
  } catch (e) {
    console.error("cleanup failed", String(e));
  }
}

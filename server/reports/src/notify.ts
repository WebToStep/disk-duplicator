import { clip, escapeHtml, type Env } from "./util";

const TELEGRAM_LIMIT = 4096;

type Json = Record<string, unknown>;

function obj(v: unknown): Json {
  return v && typeof v === "object" && !Array.isArray(v) ? (v as Json) : {};
}

function str(v: unknown, max = 120): string {
  return typeof v === "string" || typeof v === "number" ? clip(String(v), max) : "";
}

/** Ensures the final text fits Telegram's limit by dropping trailing lines (never cutting an entity). */
export function fitMessage(lines: string[]): string {
  const out = lines.slice();
  while (out.length > 1 && out.join("\n").length > TELEGRAM_LIMIT) out.pop();
  const text = out.join("\n");
  // A single oversize line cannot be cut safely after escaping; the lines are pre-clipped, so this is a last resort.
  return text.length > TELEGRAM_LIMIT ? text.slice(0, TELEGRAM_LIMIT - 1).replace(/&[a-z]*$/, "") : text;
}

function diskLine(label: string, d: unknown): string | null {
  const o = obj(d);
  const bus = str(o.bus, 20);
  if (!bus && !o.type) return null;
  return `${label}: ${escapeHtml(bus || str(o.type, 20))}`;
}

export interface MessageInfo {
  id: string;
  regression: boolean;
  title: string;
  count: number;
  installs: number;
  body: Json;
}

/** Immediate message about a new group or a regression. Stack is shortened, all text is HTML-escaped. */
export function buildReportMessage(m: MessageInfo): string {
  const b = m.body;
  const err = obj(b.error);
  const lines: string[] = [];
  lines.push(
    (m.regression ? "♻️ <b>Вернулась ошибка</b>" : "🆕 <b>Новая ошибка</b>") +
      " " + (b.kind === "crash" ? "(падение)" : "(задание)"),
  );
  lines.push(`<b>${escapeHtml(clip(m.title, 200))}</b>`);
  lines.push(
    `Версия: ${escapeHtml(str(b.app, 20))}   ОС: ${escapeHtml(str(b.os, 30))}   Режим: ${escapeHtml(str(b.mode, 20) || "-")}`,
  );
  const disks = [diskLine("Источник", b.source), diskLine("Приёмник", b.target)].filter(Boolean);
  if (disks.length) lines.push(disks.join("   "));
  if (typeof err.hresult === "string") lines.push(`HRESULT: ${escapeHtml(str(err.hresult, 20))}`);
  const stack = Array.isArray(err.stack) ? err.stack.filter((x) => typeof x === "string").slice(0, 5) : [];
  if (stack.length) {
    lines.push("<pre>" + stack.map((s) => escapeHtml(clip(s as string, 120))).join("\n") + "</pre>");
  }
  lines.push(`Отчёт: <code>${escapeHtml(m.id)}</code>   Всего: ${m.count}, установок: ${m.installs}`);
  return fitMessage(lines);
}

/** Sends one message. Returns true only when Telegram answered 2xx. Never throws, never logs the token. */
export async function sendTelegram(env: Env, text: string): Promise<boolean> {
  if (!env.TELEGRAM_TOKEN || !env.TELEGRAM_CHAT) return false;
  try {
    const res = await fetch(`https://api.telegram.org/bot${env.TELEGRAM_TOKEN}/sendMessage`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify({
        chat_id: env.TELEGRAM_CHAT,
        text,
        parse_mode: "HTML",
        disable_web_page_preview: true,
      }),
    });
    return res.ok;
  } catch {
    return false;
  }
}

/** Sends now; on failure (or when secrets are missing) the message waits in the outbox for the cron. */
export async function sendOrQueue(env: Env, text: string): Promise<void> {
  const configured = !!(env.TELEGRAM_TOKEN && env.TELEGRAM_CHAT);
  if (configured && (await sendTelegram(env, text))) return;
  try {
    await env.DB.prepare("INSERT INTO outbox (created_at, text, attempts) VALUES (?, ?, ?)")
      .bind(new Date().toISOString(), text, configured ? 1 : 0)
      .run();
  } catch {
    // Nothing more can be done; the report itself is already stored.
  }
}

export const MAX_ATTEMPTS = 10;

/** Cron: retry queued messages, oldest first. Without secrets nothing is attempted. */
export async function retryOutbox(env: Env): Promise<void> {
  if (!env.TELEGRAM_TOKEN || !env.TELEGRAM_CHAT) return;
  const rows = await env.DB.prepare(
    "SELECT id, text FROM outbox WHERE attempts < ? ORDER BY id LIMIT 50",
  )
    .bind(MAX_ATTEMPTS)
    .all<{ id: number; text: string }>();
  for (const r of rows.results) {
    if (await sendTelegram(env, r.text)) {
      await env.DB.prepare("DELETE FROM outbox WHERE id = ?").bind(r.id).run();
    } else {
      await env.DB.prepare("UPDATE outbox SET attempts = attempts + 1 WHERE id = ?").bind(r.id).run();
    }
  }
}

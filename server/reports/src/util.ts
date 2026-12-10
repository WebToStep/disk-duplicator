export interface Env {
  DB: D1Database;
  RATE_LIMITER: RateLimit;
  APP_KEY: string;
  TELEGRAM_TOKEN?: string;
  TELEGRAM_CHAT?: string;
}

/** Parses "1.2.3" into numbers, or null if it is not a plain three-part version. */
export function parseVersion(v: unknown): [number, number, number] | null {
  if (typeof v !== "string") return null;
  const m = /^(\d+)\.(\d+)\.(\d+)$/.exec(v);
  return m ? [Number(m[1]), Number(m[2]), Number(m[3])] : null;
}

/** Semantic compare: negative, 0, positive; null if either side is not a version. */
export function compareVersions(a: unknown, b: unknown): number | null {
  const pa = parseVersion(a);
  const pb = parseVersion(b);
  if (!pa || !pb) return null;
  for (let i = 0; i < 3; i++) {
    if (pa[i] !== pb[i]) return pa[i] - pb[i];
  }
  return 0;
}

// No 0/O, 1/I/L: report numbers are read aloud and typed by people.
const ID_ALPHABET = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";

export function newReportId(): string {
  const limit = 256 - (256 % ID_ALPHABET.length);
  let out = "";
  while (out.length < 5) {
    const buf = new Uint8Array(8);
    crypto.getRandomValues(buf);
    for (const b of buf) {
      if (b < limit && out.length < 5) out += ID_ALPHABET[b % ID_ALPHABET.length];
    }
  }
  return "R-" + out;
}

export function escapeHtml(s: string): string {
  return s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
}

export function clip(s: string, max: number): string {
  return s.length <= max ? s : s.slice(0, Math.max(0, max - 1)) + "…";
}

import type { D1Migration } from "@cloudflare/vitest-pool-workers";

declare global {
  namespace Cloudflare {
    interface Env {
      DB: D1Database;
      APP_KEY: string;
      RATE_LIMITER: RateLimit;
      TELEGRAM_TOKEN?: string;
      TELEGRAM_CHAT?: string;
      TEST_MIGRATIONS: D1Migration[];
    }
  }
}

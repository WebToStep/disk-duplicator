# dd-reports

Cloudflare Worker that receives Disk Duplicator error reports (`POST /v1/report`), groups them by fingerprint in D1, notifies the owner in Telegram and sends a daily digest. Design: `docs/ERROR-REPORTS.md`, part 2. It is not part of the exe build.

- New non-expected group: immediate Telegram message. A `fixed` group hit by a version >= `fixed_in`: message marked as regression, status back to `new`. Expected errors never produce immediate messages.
- Failed or unsendable messages wait in the `outbox` table; the cron retries them (max 10 attempts). Without `TELEGRAM_TOKEN`/`TELEGRAM_CHAT` everything just queues.
- Cron `0 4 * * *` (04:00 UTC = 09:00 UTC+5): digest for the last 24 h, outbox retry, deletion of reports older than 90 days.
- Limits: body <= 64 KB, rate limiting binding per client IP (the IP is never stored), 200 reports per install per UTC day (counted in D1).
- `GET /admin` is not implemented yet (later stage); every other path or method returns 404.

Rate-limit note: the Workers Rate Limiting binding only supports periods of 10 or 60 seconds, so it is configured as 30 per 60 s, not 30 per hour.

## Local development and tests

```
cd server/reports
npm install
npm test            # vitest + @cloudflare/vitest-pool-workers, local D1 with the migration applied
npx tsc --noEmit
```

Tests mock `fetch`, so nothing ever reaches Telegram, and use no Cloudflare account. The `@cloudflare/vitest-pool-workers` package is deprecated in favour of `@cloudflare/vitest-plugin`; it still works with `vitest@4.1.0` (pinned).

## Deployment (owner, one time; not done by agents)

1. `cd server/reports && npm install`
2. `npx wrangler login`
3. `npx wrangler d1 create dd-reports`, then put the printed `database_id` into `wrangler.toml` (the current value is a placeholder).
4. `npx wrangler d1 migrations apply dd-reports --remote`
5. `npx wrangler secret put TELEGRAM_TOKEN` and `npx wrangler secret put TELEGRAM_CHAT` (bot setup: see the design document).
6. `npx wrangler deploy`. The address `https://dd-reports.<account subdomain>.workers.dev` goes into `ErrorReport.cs` as a constant.

`APP_KEY` in `wrangler.toml` is a public value, not a secret; the program sends the same value in `X-DD-App`.

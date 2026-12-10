# Disk Duplicator statistics endpoint

A small Cloudflare Worker (plain JavaScript, no dependencies) with a D1 database. It receives anonymous
usage pings and, only when the user chooses to send one, an error report from Disk Duplicator.

## Data stored

- `installs`: a random installation id (32 hex chars), first/last seen time, program version, Windows
  version string, UI language, number of pings.
- `events`: time, installation id, version, kind (`job_ok`, `job_partial`, `job_failed`, `job_cancelled`,
  `device_lost`, `crash`), mode (`backup`, `restore`, `clone`, `verify`), numeric code, short detail (300 chars max).
- `reports`: time, installation id, version, mode, summary (500 chars), log (200 000 chars). Only stored
  when the user sends a report.

IP addresses, user agents and other headers are never stored or logged. There are no CORS headers.

## API

All bodies are JSON (`Content-Type: application/json`, UTF-8, at most 256 KiB). Success: `{"ok":true}`.
Errors: `{"ok":false,"error":"..."}` with status 400 (invalid), 413 (too large), 415 (wrong content type),
429 (rate limit), 404 / 405.

- `POST /v1/ping` `{id, v, os, lang}`
- `POST /v1/event` `{id, v, kind, mode, code, detail}`; limit 30 per id per hour
- `POST /v1/report` `{id, v, mode, summary, log}`; limit 5 per id per day
- `GET /` plain-text description
- `GET /v1/stats` and `GET /v1/report/<n>`: need `Authorization: Bearer <STATS_TOKEN>`, otherwise 404

## Deploy

Run from this folder (`server/`):

```
npx wrangler login
npx wrangler d1 execute disk-duplicator-stats --remote --file=schema.sql
npx wrangler deploy
npx wrangler secret put STATS_TOKEN
```

(The schema step is only needed for a fresh database.) Without the `STATS_TOKEN` secret the stats routes
always answer 404.

## Read the statistics

```
curl -H "Authorization: Bearer YOUR_TOKEN" https://disk-duplicator-stats.YOUR-SUBDOMAIN.workers.dev/v1/stats
curl -H "Authorization: Bearer YOUR_TOKEN" https://disk-duplicator-stats.YOUR-SUBDOMAIN.workers.dev/v1/report/12
```

## Delete one installation's data

```
npx wrangler d1 execute disk-duplicator-stats --remote --command "DELETE FROM reports WHERE id='<id>'; DELETE FROM events WHERE id='<id>'; DELETE FROM installs WHERE id='<id>';"
```

## Retention

Suggested: delete reports older than 180 days, for example monthly:

```
npx wrangler d1 execute disk-duplicator-stats --remote --command "DELETE FROM reports WHERE ts < strftime('%Y-%m-%dT%H:%M:%fZ','now','-180 days');"
```

## Tests

`node test.mjs` (Node 20+, no dependencies; uses an in-memory fake of the D1 API).

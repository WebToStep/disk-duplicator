-- Disk Duplicator error reports: initial schema.

CREATE TABLE groups (
  fingerprint TEXT PRIMARY KEY,
  title       TEXT NOT NULL,                 -- type + key + first line of the message
  kind        TEXT NOT NULL,
  expected    INTEGER NOT NULL,
  first_seen  TEXT NOT NULL,
  last_seen   TEXT NOT NULL,
  count       INTEGER NOT NULL,
  installs    INTEGER NOT NULL,              -- number of distinct installs
  first_app   TEXT,
  last_app    TEXT,
  status      TEXT NOT NULL DEFAULT 'new',   -- new | known | fixed
  fixed_in    TEXT
);

CREATE TABLE reports (
  id          TEXT PRIMARY KEY,              -- R-XXXXX
  received_at TEXT NOT NULL,
  fingerprint TEXT NOT NULL REFERENCES groups(fingerprint),
  app         TEXT NOT NULL,
  install     TEXT,
  body        TEXT NOT NULL                  -- report JSON as received
);
CREATE INDEX reports_fp ON reports(fingerprint, received_at);
CREATE INDEX reports_time ON reports(received_at);

-- Which installs hit which group (source of groups.installs). Kept as long as the group.
CREATE TABLE group_installs (
  fingerprint TEXT NOT NULL,
  install     TEXT NOT NULL,
  PRIMARY KEY (fingerprint, install)
);

-- Per-install daily counter (limit 200 reports per UTC day). Old days are purged by cron.
CREATE TABLE install_daily (
  install TEXT NOT NULL,
  day     TEXT NOT NULL,                     -- YYYY-MM-DD (UTC)
  count   INTEGER NOT NULL,
  PRIMARY KEY (install, day)
);

-- Telegram messages that could not be delivered; the cron retries them.
CREATE TABLE outbox (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  created_at TEXT NOT NULL,
  text       TEXT NOT NULL,
  attempts   INTEGER NOT NULL DEFAULT 0
);

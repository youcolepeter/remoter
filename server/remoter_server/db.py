"""SQLite 存储层。

只使用标准库 sqlite3，开启 WAL 与外键；每个请求 / 每条 WebSocket 操作
使用独立连接，避免 FastAPI 线程池中的跨线程共享问题。
"""

from __future__ import annotations

import json
import sqlite3
from contextlib import contextmanager
from typing import Any, Iterator

SCHEMA_VERSION = 1

SCHEMA = """
CREATE TABLE IF NOT EXISTS devices (
    id              TEXT PRIMARY KEY,
    number          TEXT NOT NULL UNIQUE,
    name            TEXT NOT NULL,
    platform        TEXT NOT NULL DEFAULT '',
    capabilities    TEXT NOT NULL DEFAULT '{}',
    credential_hash TEXT NOT NULL,
    created_at      INTEGER NOT NULL,
    last_seen_at    INTEGER,
    revoked_at      INTEGER
);

CREATE TABLE IF NOT EXISTS pair_codes (
    code          TEXT PRIMARY KEY,
    device_id     TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
    created_at    INTEGER NOT NULL,
    expires_at    INTEGER NOT NULL,
    attempts_left INTEGER NOT NULL,
    consumed_at   INTEGER
);

CREATE TABLE IF NOT EXISTS trusts (
    a           TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
    b           TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
    pair_key    TEXT NOT NULL,
    permissions TEXT NOT NULL DEFAULT '{}',
    created_at  INTEGER NOT NULL,
    PRIMARY KEY (a, b),
    CHECK (a < b)
);

CREATE TABLE IF NOT EXISTS sessions (
    id           TEXT PRIMARY KEY,
    ticket_hash  TEXT NOT NULL,
    requester_id TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
    target_id    TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
    mode         TEXT NOT NULL,
    permissions  TEXT NOT NULL DEFAULT '[]',
    state        TEXT NOT NULL,
    created_at   INTEGER NOT NULL,
    expires_at   INTEGER NOT NULL,
    ticket_used_at INTEGER,
    accepted_at  INTEGER,
    closed_at    INTEGER,
    close_reason TEXT
);

CREATE TABLE IF NOT EXISTS audit (
    id     INTEGER PRIMARY KEY AUTOINCREMENT,
    ts     INTEGER NOT NULL,
    actor  TEXT,
    action TEXT NOT NULL,
    target TEXT,
    result TEXT NOT NULL,
    reason TEXT,
    ip     TEXT,
    meta   TEXT
);

CREATE INDEX IF NOT EXISTS idx_devices_number ON devices(number);
CREATE INDEX IF NOT EXISTS idx_pair_codes_device ON pair_codes(device_id);
CREATE INDEX IF NOT EXISTS idx_sessions_requester ON sessions(requester_id, state);
CREATE INDEX IF NOT EXISTS idx_sessions_target ON sessions(target_id, state);
CREATE INDEX IF NOT EXISTS idx_audit_ts ON audit(ts);
CREATE INDEX IF NOT EXISTS idx_audit_actor ON audit(actor);
"""


class Database:
    """轻量 SQLite 访问器；路径可以是文件，也可以是 ":memory:"。"""

    def __init__(self, path: str) -> None:
        self.path = path
        self._shared: sqlite3.Connection | None = None

    @contextmanager
    def connect(self) -> Iterator[sqlite3.Connection]:
        if self.path == ":memory:":
            if self._shared is None:
                self._shared = self._open_shared()
            yield self._shared
            self._shared.commit()
            return

        conn = sqlite3.connect(self.path, timeout=10.0)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA foreign_keys = ON")
        conn.execute("PRAGMA journal_mode = WAL")
        try:
            yield conn
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    def _open_shared(self) -> sqlite3.Connection:
        conn = sqlite3.connect(self.path, check_same_thread=False, timeout=10.0)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA foreign_keys = ON")
        return conn

    def init_schema(self) -> None:
        with self.connect() as conn:
            conn.executescript(SCHEMA)
            conn.execute(f"PRAGMA user_version = {SCHEMA_VERSION}")


def from_json(text: str | None, default: Any) -> Any:
    if not text:
        return default
    try:
        return json.loads(text)
    except (TypeError, ValueError):
        return default


def to_json(value: Any) -> str:
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))

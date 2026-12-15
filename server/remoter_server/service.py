"""领域服务：设备、配对、信任、会话票据、审计。

所有业务规则集中在 Service 中，HTTP 路由与 WebSocket 路由都调用这里，
避免两套入口出现规则漂移。
"""

from __future__ import annotations

import json
import sqlite3
from typing import Any

from . import errors
from .config import Settings
from .db import Database, from_json, to_json
from .errors import api_error
from .hub import Hub
from .schemas import (
    AuditEntry,
    DeviceView,
    PairCodeResponse,
    PairRedeemResponse,
    SessionView,
    TrustView,
)
from .security import (
    SlidingWindowLimiter,
    generate_number,
    generate_pair_code,
    hash_secret,
    hash_token,
    new_device_id,
    new_secret,
    new_token,
    now_ms,
    verify_secret,
)

PROTOCOL_VERSION = 1
SUPPORTED_VERSIONS = (0, 1)

# 与核心 crate protocol::SIGNAL_TYPES 保持一致
SIGNAL_TYPES = [
    "auth.challenge",
    "auth.response",
    "register",
    "presence",
    "pair.begin",
    "pair.confirm",
    "connect.request",
    "connect.incoming",
    "connect.accept",
    "connect.reject",
    "sdp.offer",
    "sdp.answer",
    "ice.candidate",
    "session.ready",
    "bye",
    "ping",
    "pong",
    "error",
]

DEFAULT_TRUST_PERMISSIONS = {
    "view": True,
    "control": True,
    "clipboard": True,
    "unlock": False,
    "unattended": False,
}


def normalize_number(number: str) -> str:
    cleaned = "".join(ch for ch in number if ch.isdigit())
    if len(cleaned) != 9:
        raise api_error(400, errors.E_NUMBER_INVALID)
    return cleaned


def pair_order(left: str, right: str) -> tuple[str, str]:
    return (left, right) if left < right else (right, left)


class Service:
    def __init__(self, db: Database, settings: Settings, hub: Hub) -> None:
        self.db = db
        self.settings = settings
        self.hub = hub
        # 配对码爆破防护：同一设备 10 分钟内最多尝试 5 次
        self.pair_limiter = SlidingWindowLimiter()

    # ------------------------------------------------------------------ 审计
    def audit(
        self,
        conn: sqlite3.Connection,
        actor: str | None,
        action: str,
        target: str | None = None,
        result: str = "ok",
        reason: str | None = None,
        ip: str | None = None,
        meta: dict[str, Any] | None = None,
    ) -> None:
        conn.execute(
            "INSERT INTO audit (ts, actor, action, target, result, reason, ip, meta)"
            " VALUES (?, ?, ?, ?, ?, ?, ?, ?)",
            (now_ms(), actor, action, target, result, reason, ip, to_json(meta or {})),
        )

    def record(
        self,
        actor: str | None,
        action: str,
        target: str | None = None,
        result: str = "ok",
        reason: str | None = None,
        ip: str | None = None,
        meta: dict[str, Any] | None = None,
    ) -> None:
        """独立事务写审计，用于 WebSocket 等没有现成连接的场景。"""
        with self.db.connect() as conn:
            self.audit(conn, actor, action, target, result, reason, ip, meta)

    def list_audit(self, device_id: str, limit: int = 50) -> list[AuditEntry]:
        limit = max(1, min(limit, 200))
        with self.db.connect() as conn:
            rows = conn.execute(
                "SELECT id, ts, action, target, result, reason, meta FROM audit"
                " WHERE actor = ? OR target = ? ORDER BY id DESC LIMIT ?",
                (device_id, device_id, limit),
            ).fetchall()
        return [
            AuditEntry(
                id=row["id"],
                ts=row["ts"],
                action=row["action"],
                target=row["target"],
                result=row["result"],
                reason=row["reason"],
                meta=from_json(row["meta"], {}),
            )
            for row in rows
        ]

    # ------------------------------------------------------------------ 设备
    def register(self, name: str, platform: str, capabilities: dict[str, Any], ip: str | None) -> tuple[sqlite3.Row, str]:
        secret = new_secret()
        device_id = new_device_id()
        created_at = now_ms()
        with self.db.connect() as conn:
            number = self._allocate_number(conn)
            conn.execute(
                "INSERT INTO devices (id, number, name, platform, capabilities, credential_hash, created_at)"
                " VALUES (?, ?, ?, ?, ?, ?, ?)",
                (
                    device_id,
                    number,
                    name,
                    platform,
                    to_json(capabilities),
                    hash_secret(secret),
                    created_at,
                ),
            )
            row = self._device_row(conn, device_id)
            self.audit(
                conn,
                device_id,
                "device.register",
                device_id,
                ip=ip,
                meta={"number": number, "platform": platform},
            )
        return row, secret

    def _allocate_number(self, conn: sqlite3.Connection) -> str:
        for _ in range(50):
            candidate = generate_number()
            exists = conn.execute("SELECT 1 FROM devices WHERE number = ?", (candidate,)).fetchone()
            if exists is None:
                return candidate
        raise RuntimeError("编号空间已耗尽，无法分配新编号")

    def _device_row(self, conn: sqlite3.Connection, device_id: str) -> sqlite3.Row:
        row = conn.execute("SELECT * FROM devices WHERE id = ?", (device_id,)).fetchone()
        if row is None:
            raise api_error(404, errors.E_DEVICE_NOT_FOUND)
        return row

    def find_by_number(self, number: str) -> sqlite3.Row:
        with self.db.connect() as conn:
            row = conn.execute("SELECT * FROM devices WHERE number = ?", (number,)).fetchone()
        if row is None:
            raise api_error(404, errors.E_DEVICE_NOT_FOUND)
        return row

    def authenticate(self, token: str | None) -> sqlite3.Row:
        if not token:
            raise api_error(401, errors.E_AUTH_REQUIRED)
        device_id, _, secret = token.partition(".")
        if not device_id or not secret:
            raise api_error(401, errors.E_AUTH_INVALID)
        with self.db.connect() as conn:
            row = conn.execute("SELECT * FROM devices WHERE id = ?", (device_id,)).fetchone()
        if row is None or not verify_secret(secret, row["credential_hash"]):
            raise api_error(401, errors.E_AUTH_INVALID)
        if row["revoked_at"] is not None:
            raise api_error(403, errors.E_DEVICE_REVOKED)
        return row

    def rename(self, device_id: str, name: str, ip: str | None) -> sqlite3.Row:
        with self.db.connect() as conn:
            conn.execute("UPDATE devices SET name = ? WHERE id = ?", (name.strip(), device_id))
            self.audit(conn, device_id, "device.rename", device_id, ip=ip, meta={"name": name})
            return self._device_row(conn, device_id)

    def touch(self, device_id: str) -> int:
        ts = now_ms()
        with self.db.connect() as conn:
            conn.execute("UPDATE devices SET last_seen_at = ? WHERE id = ?", (ts, device_id))
        return ts

    def revoke(self, device_id: str, ip: str | None) -> dict[str, Any]:
        """吊销设备：删除凭据可用的信任与配对码，并收尾会话。

        返回需要通知的对端清单，由路由层通过 WebSocket 下发下线与 bye。
        """
        now = now_ms()
        with self.db.connect() as conn:
            trust_rows = conn.execute(
                "SELECT a, b FROM trusts WHERE a = ? OR b = ?", (device_id, device_id)
            ).fetchall()
            session_rows = conn.execute(
                "SELECT * FROM sessions WHERE state IN ('pending', 'active')"
                " AND (requester_id = ? OR target_id = ?)",
                (device_id, device_id),
            ).fetchall()
            conn.execute("UPDATE devices SET revoked_at = ? WHERE id = ?", (now, device_id))
            conn.execute("DELETE FROM pair_codes WHERE device_id = ?", (device_id,))
            conn.execute("DELETE FROM trusts WHERE a = ? OR b = ?", (device_id, device_id))
            conn.execute(
                "UPDATE sessions SET state = 'closed', closed_at = ?, close_reason = 'device-revoked'"
                " WHERE state IN ('pending', 'active') AND (requester_id = ? OR target_id = ?)",
                (now, device_id, device_id),
            )
            self.audit(conn, device_id, "device.revoke", device_id, ip=ip)

        peers = [row["b"] if row["a"] == device_id else row["a"] for row in trust_rows]
        sessions = [
            {
                "peerId": row["target_id"] if row["requester_id"] == device_id else row["requester_id"],
                "sessionId": row["id"],
            }
            for row in session_rows
        ]
        return {"peers": peers, "sessions": sessions}

    def is_online(self, device_id: str) -> bool:
        if self.hub.is_online(device_id):
            return True
        with self.db.connect() as conn:
            row = conn.execute("SELECT last_seen_at FROM devices WHERE id = ?", (device_id,)).fetchone()
        if row is None or row["last_seen_at"] is None:
            return False
        return now_ms() - row["last_seen_at"] <= self.settings.presence_ttl_ms

    def device_view(self, viewer_id: str, row: sqlite3.Row) -> DeviceView:
        return DeviceView(
            id=row["id"],
            number=row["number"],
            name=row["name"],
            platform=row["platform"],
            online=self.is_online(row["id"]),
            lastSeenAt=row["last_seen_at"],
            trusted=viewer_id == row["id"] or self.is_trusted(viewer_id, row["id"]),
        )

    # ------------------------------------------------------------------ 配对
    def create_pair_code(self, device_id: str, ip: str | None) -> PairCodeResponse:
        now = now_ms()
        code = generate_pair_code()
        expires_at = now + self.settings.pair_ttl_ms
        with self.db.connect() as conn:
            # 同一设备只保留一个有效配对码，旧码立即作废
            conn.execute(
                "DELETE FROM pair_codes WHERE device_id = ? AND consumed_at IS NULL",
                (device_id,),
            )
            conn.execute(
                "INSERT INTO pair_codes (code, device_id, created_at, expires_at, attempts_left)"
                " VALUES (?, ?, ?, ?, ?)",
                (code, device_id, now, expires_at, self.settings.pair_max_attempts),
            )
            self.audit(
                conn,
                device_id,
                "pairing.code",
                device_id,
                ip=ip,
                meta={"expiresAt": expires_at},
            )
        return PairCodeResponse(
            code=code,
            expiresAt=expires_at,
            attemptsLeft=self.settings.pair_max_attempts,
        )

    def redeem_pair_code(self, device_id: str, code: str, ip: str | None) -> PairRedeemResponse:
        now = now_ms()
        allowed, retry_after = self.pair_limiter.allow(
            f"pair:{device_id}", self.settings.pair_max_attempts, 10 * 60 * 1000
        )
        if not allowed:
            self.record(
                device_id,
                "pairing.redeem",
                None,
                "fail",
                "E_PAIR_LOCKED",
                ip,
                {"retryAfterMs": retry_after},
            )
            raise api_error(403, errors.E_PAIR_LOCKED)
        with self.db.connect() as conn:
            row = conn.execute(
                "SELECT * FROM pair_codes WHERE code = ? AND consumed_at IS NULL",
                (code,),
            ).fetchone()
            if row is None:
                self.audit(conn, device_id, "pairing.redeem", None, "fail", "E_PAIR_CODE_INVALID", ip)
                raise api_error(400, errors.E_PAIR_CODE_INVALID)
            if row["expires_at"] <= now:
                conn.execute("DELETE FROM pair_codes WHERE code = ?", (code,))
                self.audit(conn, device_id, "pairing.redeem", row["device_id"], "fail", "E_PAIR_EXPIRED", ip)
                raise api_error(400, errors.E_PAIR_EXPIRED)
            if row["attempts_left"] <= 0:
                self.audit(conn, device_id, "pairing.redeem", row["device_id"], "fail", "E_PAIR_LOCKED", ip)
                raise api_error(403, errors.E_PAIR_LOCKED)
            if row["device_id"] == device_id:
                self.audit(conn, device_id, "pairing.redeem", device_id, "fail", "E_PAIR_SELF", ip)
                raise api_error(400, errors.E_PAIR_SELF)

            owner_id = row["device_id"]
            a, b = pair_order(device_id, owner_id)
            pair_key = new_token("pk")[3:]
            permissions = dict(DEFAULT_TRUST_PERMISSIONS)
            conn.execute(
                "INSERT INTO trusts (a, b, pair_key, permissions, created_at)"
                " VALUES (?, ?, ?, ?, ?)"
                " ON CONFLICT(a, b) DO UPDATE SET pair_key = excluded.pair_key,"
                " permissions = excluded.permissions, created_at = excluded.created_at",
                (a, b, pair_key, to_json(permissions), now),
            )
            conn.execute("UPDATE pair_codes SET consumed_at = ? WHERE code = ?", (now, code))
            peer = self._device_row(conn, owner_id)
            self.audit(
                conn,
                device_id,
                "pairing.redeem",
                owner_id,
                ip=ip,
                meta={"pair": [a, b]},
            )
            self.audit(conn, owner_id, "pairing.confirmed", device_id, ip=ip)

        return PairRedeemResponse(
            peer=self.device_view(device_id, peer),
            pairKey=pair_key,
            permissions=permissions,
            createdAt=now,
        )

    def _trust_row(self, conn: sqlite3.Connection, left: str, right: str) -> sqlite3.Row | None:
        a, b = pair_order(left, right)
        return conn.execute("SELECT * FROM trusts WHERE a = ? AND b = ?", (a, b)).fetchone()

    def is_trusted(self, left: str, right: str) -> bool:
        with self.db.connect() as conn:
            return self._trust_row(conn, left, right) is not None

    def pair_key(self, left: str, right: str) -> str | None:
        with self.db.connect() as conn:
            row = self._trust_row(conn, left, right)
        return row["pair_key"] if row else None

    def list_trusts(self, device_id: str) -> list[TrustView]:
        with self.db.connect() as conn:
            rows = conn.execute(
                "SELECT d.id AS device_id, d.number, d.name, d.platform, d.last_seen_at,"
                " t.pair_key, t.permissions, t.created_at"
                " FROM trusts t"
                " JOIN devices d ON d.id = CASE WHEN t.a = ? THEN t.b ELSE t.a END"
                " WHERE (t.a = ? OR t.b = ?) AND d.revoked_at IS NULL"
                " ORDER BY t.created_at DESC",
                (device_id, device_id, device_id),
            ).fetchall()
        return [
            TrustView(
                deviceId=row["device_id"],
                number=row["number"],
                name=row["name"],
                platform=row["platform"],
                online=self.is_online(row["device_id"]),
                lastSeenAt=row["last_seen_at"],
                pairKey=row["pair_key"],
                permissions=from_json(row["permissions"], dict(DEFAULT_TRUST_PERMISSIONS)),
                createdAt=row["created_at"],
            )
            for row in rows
        ]

    def revoke_trust(self, device_id: str, peer_id: str, ip: str | None) -> bool:
        a, b = pair_order(device_id, peer_id)
        now = now_ms()
        with self.db.connect() as conn:
            removed = conn.execute("DELETE FROM trusts WHERE a = ? AND b = ?", (a, b)).rowcount > 0
            conn.execute(
                "UPDATE sessions SET state = 'closed', closed_at = ?, close_reason = 'trust-revoked'"
                " WHERE state IN ('pending', 'active') AND"
                " ((requester_id = ? AND target_id = ?) OR (requester_id = ? AND target_id = ?))",
                (now, device_id, peer_id, peer_id, device_id),
            )
            self.audit(
                conn,
                device_id,
                "trust.revoke",
                peer_id,
                result="ok" if removed else "fail",
                ip=ip,
            )
        return removed

    # ------------------------------------------------------------------ 会话
    def create_ticket(
        self,
        requester_id: str,
        target_id: str,
        mode: str,
        permissions: list[str],
        ip: str | None,
    ) -> dict[str, Any]:
        if requester_id == target_id:
            raise api_error(400, errors.E_NOT_AUTHORIZED)
        now = now_ms()
        with self.db.connect() as conn:
            target = self._device_row(conn, target_id)
            if target["revoked_at"] is not None:
                raise api_error(403, errors.E_DEVICE_REVOKED)
            trust = self._trust_row(conn, requester_id, target_id)
            if trust is None:
                self.audit(conn, requester_id, "session.ticket", target_id, "fail", "E_TRUST_MISSING", ip)
                raise api_error(403, errors.E_TRUST_MISSING)
            trust_permissions = from_json(trust["permissions"], {})
            if mode == "unattended" and not trust_permissions.get("unattended", False):
                self.audit(conn, requester_id, "session.ticket", target_id, "fail", "E_NOT_AUTHORIZED", ip)
                raise api_error(403, errors.E_NOT_AUTHORIZED)

            session_id = new_token("sess")
            ticket = new_token("tkt")
            expires_at = now + self.settings.ticket_ttl_ms
            conn.execute(
                "INSERT INTO sessions (id, ticket_hash, requester_id, target_id, mode, permissions,"
                " state, created_at, expires_at) VALUES (?, ?, ?, ?, ?, ?, 'pending', ?, ?)",
                (
                    session_id,
                    hash_token(ticket),
                    requester_id,
                    target_id,
                    mode,
                    to_json(permissions),
                    now,
                    expires_at,
                ),
            )
            self.audit(
                conn,
                requester_id,
                "session.ticket",
                target_id,
                ip=ip,
                meta={"sessionId": session_id, "mode": mode, "permissions": permissions},
            )
        return {
            "sessionId": session_id,
            "ticket": ticket,
            "expiresAt": expires_at,
            "target": self.device_view(requester_id, target),
            "pairKey": trust["pair_key"],
        }

    def _session_row(self, conn: sqlite3.Connection, session_id: str) -> sqlite3.Row:
        row = conn.execute("SELECT * FROM sessions WHERE id = ?", (session_id,)).fetchone()
        if row is None:
            raise api_error(404, errors.E_SESSION_NOT_FOUND)
        return row

    def session_view(self, row: sqlite3.Row) -> SessionView:
        return SessionView(
            id=row["id"],
            requesterId=row["requester_id"],
            targetId=row["target_id"],
            mode=row["mode"],
            permissions=from_json(row["permissions"], []),
            state=row["state"],
            createdAt=row["created_at"],
            expiresAt=row["expires_at"],
            acceptedAt=row["accepted_at"],
            closedAt=row["closed_at"],
            closeReason=row["close_reason"],
        )

    def list_sessions(self, device_id: str, limit: int = 50) -> list[SessionView]:
        limit = max(1, min(limit, 200))
        with self.db.connect() as conn:
            rows = conn.execute(
                "SELECT * FROM sessions WHERE requester_id = ? OR target_id = ?"
                " ORDER BY created_at DESC LIMIT ?",
                (device_id, device_id, limit),
            ).fetchall()
        return [self.session_view(row) for row in rows]

    def open_session_with_ticket(
        self,
        from_id: str,
        to_id: str,
        session_id: str,
        ticket: str,
        ip: str | None,
    ) -> sqlite3.Row:
        """校验 connect.request 中的票据；票据只能使用一次。"""
        now = now_ms()
        with self.db.connect() as conn:
            row = self._session_row(conn, session_id)
            if row["requester_id"] != from_id or row["target_id"] != to_id:
                raise api_error(403, errors.E_NOT_AUTHORIZED)
            if row["state"] != "pending":
                raise api_error(409, errors.E_SESSION_STATE)
            if row["expires_at"] <= now:
                conn.execute(
                    "UPDATE sessions SET state = 'expired', closed_at = ?, close_reason = 'ticket-expired' WHERE id = ?",
                    (now, session_id),
                )
                raise api_error(410, errors.E_TICKET_EXPIRED)
            if row["ticket_used_at"] is not None:
                self.audit(conn, from_id, "session.replay", to_id, "fail", "E_TICKET_INVALID", ip)
                raise api_error(403, errors.E_TICKET_INVALID)
            if hash_token(ticket) != row["ticket_hash"]:
                self.audit(conn, from_id, "session.ticket", to_id, "fail", "E_TICKET_INVALID", ip)
                raise api_error(403, errors.E_TICKET_INVALID)
            conn.execute("UPDATE sessions SET ticket_used_at = ? WHERE id = ?", (now, session_id))
            self.audit(conn, from_id, "session.open", to_id, ip=ip, meta={"sessionId": session_id})
            return row

    def accept_session(self, from_id: str, to_id: str, session_id: str, ip: str | None) -> sqlite3.Row:
        now = now_ms()
        with self.db.connect() as conn:
            row = self._session_row(conn, session_id)
            if row["target_id"] != from_id or row["requester_id"] != to_id:
                raise api_error(403, errors.E_NOT_AUTHORIZED)
            if row["state"] != "pending":
                raise api_error(409, errors.E_SESSION_STATE)
            if row["expires_at"] <= now:
                raise api_error(410, errors.E_TICKET_EXPIRED)
            conn.execute(
                "UPDATE sessions SET state = 'active', accepted_at = ? WHERE id = ?",
                (now, session_id),
            )
            self.audit(
                conn,
                from_id,
                "session.accept",
                to_id,
                ip=ip,
                meta={"sessionId": session_id},
            )
            return self._session_row(conn, session_id)

    def reject_session(self, from_id: str, to_id: str, session_id: str, reason: str, ip: str | None) -> sqlite3.Row:
        now = now_ms()
        with self.db.connect() as conn:
            row = self._session_row(conn, session_id)
            if row["target_id"] != from_id or row["requester_id"] != to_id:
                raise api_error(403, errors.E_NOT_AUTHORIZED)
            if row["state"] != "pending":
                raise api_error(409, errors.E_SESSION_STATE)
            conn.execute(
                "UPDATE sessions SET state = 'rejected', closed_at = ?, close_reason = ? WHERE id = ?",
                (now, reason, session_id),
            )
            self.audit(
                conn,
                from_id,
                "session.reject",
                to_id,
                ip=ip,
                meta={"sessionId": session_id, "reason": reason},
            )
            return self._session_row(conn, session_id)

    def close_session(self, session_id: str, reason: str, actor: str | None, ip: str | None = None) -> sqlite3.Row | None:
        now = now_ms()
        with self.db.connect() as conn:
            row = conn.execute("SELECT * FROM sessions WHERE id = ?", (session_id,)).fetchone()
            if row is None:
                return None
            if row["state"] in ("pending", "active"):
                conn.execute(
                    "UPDATE sessions SET state = 'closed', closed_at = ?, close_reason = ? WHERE id = ?",
                    (now, reason, session_id),
                )
                self.audit(
                    conn,
                    actor,
                    "session.close",
                    row["target_id"] if actor == row["requester_id"] else row["requester_id"],
                    meta={"sessionId": session_id, "reason": reason},
                    ip=ip,
                )
            return conn.execute("SELECT * FROM sessions WHERE id = ?", (session_id,)).fetchone()

    def close_sessions_of(self, device_id: str, reason: str) -> list[sqlite3.Row]:
        """设备下线 / 吊销时收尾所有未结束会话，返回需要通知的对端。"""
        now = now_ms()
        with self.db.connect() as conn:
            rows = conn.execute(
                "SELECT * FROM sessions WHERE state IN ('pending', 'active')"
                " AND (requester_id = ? OR target_id = ?)",
                (device_id, device_id),
            ).fetchall()
            conn.execute(
                "UPDATE sessions SET state = 'closed', closed_at = ?, close_reason = ?"
                " WHERE state IN ('pending', 'active') AND (requester_id = ? OR target_id = ?)",
                (now, reason, device_id, device_id),
            )
        return rows

    def active_sessions_between(self, left: str, right: str) -> list[sqlite3.Row]:
        with self.db.connect() as conn:
            return conn.execute(
                "SELECT * FROM sessions WHERE state IN ('pending', 'active') AND"
                " ((requester_id = ? AND target_id = ?) OR (requester_id = ? AND target_id = ?))"
                " ORDER BY created_at DESC",
                (left, right, right, left),
            ).fetchall()

    def session_by_id(self, session_id: str) -> sqlite3.Row | None:
        with self.db.connect() as conn:
            return conn.execute("SELECT * FROM sessions WHERE id = ?", (session_id,)).fetchone()

    # ------------------------------------------------------------------ 统计
    def stats(self) -> tuple[int, int]:
        with self.db.connect() as conn:
            devices = conn.execute(
                "SELECT COUNT(*) AS n FROM devices WHERE revoked_at IS NULL"
            ).fetchone()["n"]
        return devices, self.hub.count()


def envelope(
    type_name: str,
    to_device: str,
    payload: dict[str, Any] | str,
    *,
    from_device: str = "server",
    signature: str = "server",
) -> dict[str, Any]:
    """构造信令信封；服务器下发的通知统一使用 from=server / sig=server。"""
    body = payload if isinstance(payload, str) else json.dumps(payload, ensure_ascii=False)
    return {
        "v": PROTOCOL_VERSION,
        "id": new_token("srv"),
        "type": type_name,
        "ts": now_ms(),
        "from": from_device,
        "to": to_device,
        "sig": signature,
        "payload": body,
    }

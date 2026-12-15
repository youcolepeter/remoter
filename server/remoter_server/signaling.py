"""WebSocket 信令转发。

职责边界（对应方案 9.7）：
- 校验信封结构与发送方身份，拒绝过期时间戳、重复消息、超大载荷；
- 只按会话票据与信任关系转发，不解析 SDP / ICE 语义；
- 不缓存、不记录载荷正文，审计只落元数据与错误码；
- 端到端签名由两端用配对密钥互相校验，服务器不参与。
"""

from __future__ import annotations

import json
import sqlite3
from typing import Any

from . import errors
from .config import Settings
from .errors import ApiError
from .hub import Hub
from .security import MessageIdCache, SlidingWindowLimiter, now_ms
from .service import SUPPORTED_VERSIONS, Service, envelope

# 客户端可以发送并可被转发的消息类型
RELAY_TYPES = {
    "connect.request",
    "connect.accept",
    "connect.reject",
    "sdp.offer",
    "sdp.answer",
    "ice.candidate",
    "bye",
    "ping",
}

# 已知但不转发的类型（服务器下发或端到端专用），按协议 13.3 安全忽略
IGNORED_TYPES = {
    "auth.challenge",
    "auth.response",
    "register",
    "presence",
    "pair.begin",
    "pair.confirm",
    "connect.incoming",
    "session.ready",
    "pong",
    "error",
}


class SignalingError(Exception):
    def __init__(self, pair: tuple[str, str]) -> None:
        self.pair = pair


def _as_str(value: Any, field: str) -> str:
    if not isinstance(value, str):
        raise SignalingError(errors.E_ENVELOPE)
    return value


def _as_int(value: Any, field: str) -> int:
    if isinstance(value, bool) or not isinstance(value, int):
        raise SignalingError(errors.E_ENVELOPE)
    return value


class Signaling:
    def __init__(self, service: Service, hub: Hub, settings: Settings) -> None:
        self.service = service
        self.hub = hub
        self.settings = settings
        self.seen = MessageIdCache()
        self.limiter = SlidingWindowLimiter()

    # ------------------------------------------------------------- 连接生命周期
    async def on_connect(self, device: sqlite3.Row) -> None:
        device_id = device["id"]
        self.service.touch(device_id)
        trusted = self.service.list_trusts(device_id)
        snapshot = [
            {"deviceId": item.deviceId, "online": item.online, "lastSeenAt": item.lastSeenAt}
            for item in trusted
        ]
        await self.hub.send_json(
            device_id,
            envelope("presence", device_id, {"kind": "snapshot", "devices": snapshot}),
        )
        peers = [item.deviceId for item in trusted if self.hub.is_online(item.deviceId)]
        for peer_id in peers:
            await self.hub.send_json(
                peer_id,
                envelope("presence", peer_id, {"kind": "update", "deviceId": device_id, "online": True}),
            )

    async def on_disconnect(self, device: sqlite3.Row) -> None:
        device_id = device["id"]
        self.service.touch(device_id)
        # 设备掉线：结束其所有未完成会话，并通知对端
        closed = self.service.close_sessions_of(device_id, "peer-offline")
        for row in closed:
            peer_id = row["target_id"] if row["requester_id"] == device_id else row["requester_id"]
            await self.hub.send_json(
                peer_id,
                envelope(
                    "bye",
                    peer_id,
                    {"sessionId": row["id"], "reason": "peer-offline"},
                ),
            )
        trusted = self.service.list_trusts(device_id)
        peers = [item.deviceId for item in trusted if self.hub.is_online(item.deviceId)]
        for peer_id in peers:
            await self.hub.send_json(
                peer_id,
                envelope("presence", peer_id, {"kind": "update", "deviceId": device_id, "online": False}),
            )

    # ------------------------------------------------------------- 入站消息
    async def handle_text(self, device: sqlite3.Row, text: str, ip: str | None) -> None:
        device_id = device["id"]
        if len(text.encode("utf-8")) > self.settings.max_payload_bytes * 2:
            await self._send_error(device_id, errors.E_PAYLOAD_TOO_LARGE)
            return
        allowed, retry_after = self.limiter.allow(
            f"signal:{device_id}", self.settings.signal_per_minute, 60_000
        )
        if not allowed:
            await self._send_error(
                device_id, errors.E_RATE_LIMITED, {"retryAfterMs": retry_after}
            )
            return
        try:
            raw = json.loads(text)
        except (TypeError, ValueError):
            await self._send_error(device_id, errors.E_ENVELOPE)
            return
        if not isinstance(raw, dict):
            await self._send_error(device_id, errors.E_ENVELOPE)
            return

        try:
            env = self._validate(device_id, raw)
            if env is None:
                return  # 未知类型，静默忽略
            await self._route(device, env, ip)
        except SignalingError as exc:
            await self._send_error(device_id, exc.pair)
        except ApiError as exc:
            await self._send_error(device_id, (exc.code, exc.message))

    def _validate(self, device_id: str, raw: dict[str, Any]) -> dict[str, Any] | None:
        version = _as_int(raw.get("v"), "v")
        if version not in SUPPORTED_VERSIONS:
            raise SignalingError(errors.E_VERSION_UNSUPPORTED)
        msg_id = _as_str(raw.get("id"), "id")
        type_name = _as_str(raw.get("type"), "type")
        ts = _as_int(raw.get("ts"), "ts")
        sender = _as_str(raw.get("from"), "from")
        target = _as_str(raw.get("to"), "to")
        signature = _as_str(raw.get("sig"), "sig")
        payload = _as_str(raw.get("payload"), "payload")

        if not msg_id or len(msg_id) > 128:
            raise SignalingError(errors.E_ENVELOPE)
        if not sender or sender != device_id:
            # 发送方必须与连接身份一致，防止冒用其他设备
            raise SignalingError(errors.E_NOT_AUTHORIZED)
        if not target or target == device_id:
            raise SignalingError(errors.E_ENVELOPE)
        if not signature or len(signature) > 512:
            raise SignalingError(errors.E_SIGNATURE_REQUIRED)
        if len(payload.encode("utf-8")) > self.settings.max_payload_bytes:
            raise SignalingError(errors.E_PAYLOAD_TOO_LARGE)
        if now_ms() - ts > self.settings.signal_skew_ms or ts - now_ms() > self.settings.signal_skew_ms:
            raise SignalingError(errors.E_STALE_TS)
        if self.seen.seen(msg_id):
            raise SignalingError(errors.E_DUPLICATE_ID)

        if type_name not in RELAY_TYPES:
            if type_name in IGNORED_TYPES:
                self.seen.add(msg_id)
                return None
            # 协议约定：未知类型安全忽略，不报错
            self.seen.add(msg_id)
            return None

        self.seen.add(msg_id)
        return {
            "v": version,
            "id": msg_id,
            "type": type_name,
            "ts": ts,
            "from": sender,
            "to": target,
            "sig": signature,
            "payload": payload,
        }

    async def _route(self, device: sqlite3.Row, env: dict[str, Any], ip: str | None) -> None:
        device_id = device["id"]
        target_id = env["to"]
        type_name = env["type"]

        if type_name == "ping":
            await self.hub.send_json(
                device_id,
                envelope("pong", device_id, {"ts": now_ms()}),
            )
            return

        try:
            payload = json.loads(env["payload"]) if env["payload"] else {}
        except (TypeError, ValueError):
            raise SignalingError(errors.E_ENVELOPE)
        if not isinstance(payload, dict):
            raise SignalingError(errors.E_ENVELOPE)

        if type_name == "connect.request":
            await self._handle_connect_request(device_id, target_id, payload, env, ip)
            return

        if type_name in ("connect.accept", "connect.reject"):
            await self._handle_answer(device_id, target_id, type_name, payload, env, ip)
            return

        if type_name == "bye":
            await self._handle_bye(device_id, target_id, payload, env, ip)
            return

        # sdp / ice：要求两端存在已接受的会话
        sessions = self.service.active_sessions_between(device_id, target_id)
        active = [row for row in sessions if row["state"] == "active"]
        if not active:
            self.service.record(
                device_id,
                "signal.reject",
                target_id,
                "fail",
                "E_NOT_AUTHORIZED",
                ip,
                {"type": type_name},
            )
            raise SignalingError(errors.E_NOT_AUTHORIZED)

        if not await self._forward(target_id, env):
            raise SignalingError(errors.E_PEER_OFFLINE)

    async def _handle_connect_request(
        self,
        device_id: str,
        target_id: str,
        payload: dict[str, Any],
        env: dict[str, Any],
        ip: str | None,
    ) -> None:
        session_id = payload.get("sessionId")
        ticket = payload.get("ticket")
        if not isinstance(session_id, str) or not isinstance(ticket, str):
            raise SignalingError(errors.E_ENVELOPE)

        self.service.open_session_with_ticket(device_id, target_id, session_id, ticket, ip)

        if not self.hub.is_online(target_id):
            self.service.close_session(session_id, "peer-offline", device_id, ip)
            raise SignalingError(errors.E_PEER_OFFLINE)

        if not await self._forward(target_id, env):
            self.service.close_session(session_id, "peer-offline", device_id, ip)
            raise SignalingError(errors.E_PEER_OFFLINE)

    async def _handle_answer(
        self,
        device_id: str,
        target_id: str,
        type_name: str,
        payload: dict[str, Any],
        env: dict[str, Any],
        ip: str | None,
    ) -> None:
        session_id = payload.get("sessionId")
        if not isinstance(session_id, str):
            raise SignalingError(errors.E_ENVELOPE)

        if type_name == "connect.accept":
            row = self.service.accept_session(device_id, target_id, session_id, ip)
        else:
            reason = payload.get("reason")
            row = self.service.reject_session(
                device_id, target_id, session_id, reason if isinstance(reason, str) else "rejected", ip
            )

        if not await self._forward(target_id, env):
            raise SignalingError(errors.E_PEER_OFFLINE)

        if type_name == "connect.accept":
            ready = {
                "sessionId": row["id"],
                "mode": row["mode"],
                "permissions": json.loads(row["permissions"]),
                "requesterId": row["requester_id"],
                "targetId": row["target_id"],
            }
            await self.hub.send_json(device_id, envelope("session.ready", device_id, ready))
            await self.hub.send_json(target_id, envelope("session.ready", target_id, ready))

    async def _handle_bye(
        self,
        device_id: str,
        target_id: str,
        payload: dict[str, Any],
        env: dict[str, Any],
        ip: str | None,
    ) -> None:
        session_id = payload.get("sessionId")
        reason = payload.get("reason")
        if isinstance(session_id, str):
            self.service.close_session(session_id, reason if isinstance(reason, str) else "bye", device_id, ip)
        else:
            for row in self.service.active_sessions_between(device_id, target_id):
                self.service.close_session(
                    row["id"], reason if isinstance(reason, str) else "bye", device_id, ip
                )
        if not await self._forward(target_id, env):
            # 对端已离线，关闭本身已经完成，不再回错误
            return

    async def _forward(self, target_id: str, env: dict[str, Any]) -> bool:
        return await self.hub.send_json(target_id, env)

    async def _send_error(
        self,
        device_id: str,
        pair: tuple[str, str],
        meta: dict[str, Any] | None = None,
    ) -> None:
        code, detail = pair
        await self.hub.send_json(
            device_id,
            envelope("error", device_id, {"code": code, "detail": detail, **(meta or {})}),
        )

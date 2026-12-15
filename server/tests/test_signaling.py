"""WebSocket 信令：身份绑定、防腐校验、票据转发与会话生命周期。"""

from __future__ import annotations

import json
from contextlib import contextmanager

import pytest
from fastapi.testclient import TestClient
from starlette.websockets import WebSocketDisconnect

from conftest import auth_headers, make_envelope, receive_until


def ws_url(device: dict) -> str:
    return f"/ws/signal?token={device['id']}.{device['secret']}"


def wait_presence_update(ws, device_id: str, online: bool, limit: int = 8) -> dict:
    for _ in range(limit):
        message = ws.receive_json()
        if message.get("type") != "presence":
            continue
        payload = json.loads(message["payload"])
        if payload.get("kind") == "update" and payload.get("deviceId") == device_id:
            if payload.get("online") is online:
                return message
    raise AssertionError("未收到预期的在线状态变更")


def create_ticket(client: TestClient, device_a: dict, device_b: dict) -> dict:
    response = client.post(
        "/api/v1/sessions",
        headers=auth_headers(device_a),
        json={"targetId": device_b["id"], "mode": "attended", "permissions": ["view", "control"]},
    )
    assert response.status_code == 200, response.text
    return response.json()


@contextmanager
def connected_pair(client: TestClient, paired):
    """建立两台设备的 WebSocket，并吃掉连接时的 presence 快照。"""
    device_a, device_b, pair_key = paired()
    ticket = create_ticket(client, device_a, device_b)
    with client.websocket_connect(ws_url(device_a)) as ws_a:
        snapshot_a = ws_a.receive_json()
        assert snapshot_a["type"] == "presence"
        with client.websocket_connect(ws_url(device_b)) as ws_b:
            snapshot_b = ws_b.receive_json()
            assert snapshot_b["type"] == "presence"
            wait_presence_update(ws_a, device_b["id"], True)
            yield device_a, device_b, pair_key, ticket, ws_a, ws_b


def activate(device_a, device_b, ticket, ws_a, ws_b) -> dict:
    """驱动 A 发起连接、B 接受，返回 session.ready 载荷。"""
    request = make_envelope(
        device_a,
        device_b,
        "connect.request",
        {
            "sessionId": ticket["sessionId"],
            "ticket": ticket["ticket"],
            "mode": "attended",
            "permissions": ["view", "control"],
        },
    )
    ws_a.send_json(request)
    incoming, _ = receive_until(ws_b, {"connect.request"})
    assert incoming["from"] == device_a["id"]
    assert incoming["to"] == device_b["id"]

    ws_b.send_json(
        make_envelope(device_b, device_a, "connect.accept", {"sessionId": ticket["sessionId"]})
    )
    accept, _ = receive_until(ws_a, {"connect.accept"})
    assert accept["from"] == device_b["id"]
    ready_a, _ = receive_until(ws_a, {"session.ready"})
    ready_b, _ = receive_until(ws_b, {"session.ready"})
    payload = json.loads(ready_a["payload"])
    assert json.loads(ready_b["payload"]) == payload
    return payload


def test_websocket_requires_valid_token(client: TestClient, register) -> None:
    device = register()
    with pytest.raises(WebSocketDisconnect):
        with client.websocket_connect(f"/ws/signal?token={device['id']}.bad") as ws:
            ws.receive_json()


def test_full_connect_flow(client: TestClient, paired) -> None:
    with connected_pair(client, paired) as (device_a, device_b, pair_key, ticket, ws_a, ws_b):
        assert len(pair_key) == 32
        ready = activate(device_a, device_b, ticket, ws_a, ws_b)
        assert ready["sessionId"] == ticket["sessionId"]
        assert ready["permissions"] == ["view", "control"]

        # SDP / ICE 仅在会话激活后放行
        ws_a.send_json(
            make_envelope(device_a, device_b, "sdp.offer", {"sdp": "v=0\r\noffer"})
        )
        offer, _ = receive_until(ws_b, {"sdp.offer"})
        assert json.loads(offer["payload"])["sdp"].endswith("offer")

        ws_b.send_json(
            make_envelope(device_b, device_a, "sdp.answer", {"sdp": "v=0\r\nanswer"})
        )
        answer, _ = receive_until(ws_a, {"sdp.answer"})
        assert json.loads(answer["payload"])["sdp"].endswith("answer")

        ws_a.send_json(
            make_envelope(
                device_a, device_b, "ice.candidate", {"candidate": "candidate:1 1 udp 192.168.1.9"}
            )
        )
        candidate, _ = receive_until(ws_b, {"ice.candidate"})
        assert "192.168.1.9" in json.loads(candidate["payload"])["candidate"]

        ws_a.send_json(
            make_envelope(device_a, device_b, "bye", {"sessionId": ticket["sessionId"], "reason": "user"})
        )
        bye, _ = receive_until(ws_b, {"bye"})
        assert json.loads(bye["payload"])["reason"] == "user"

        session = client.get(
            f"/api/v1/sessions/{ticket['sessionId']}", headers=auth_headers(device_a)
        ).json()
        assert session["state"] == "closed"


def test_sdp_before_session_is_rejected(client: TestClient, paired) -> None:
    with connected_pair(client, paired) as (device_a, device_b, _, _, ws_a, ws_b):
        ws_a.send_json(make_envelope(device_a, device_b, "sdp.offer", {"sdp": "v=0"}))
        error, _ = receive_until(ws_a, {"error"})
        assert json.loads(error["payload"])["code"] == "E_NOT_AUTHORIZED"


def test_connect_request_with_bad_ticket(client: TestClient, paired) -> None:
    with connected_pair(client, paired) as (device_a, device_b, _, ticket, ws_a, _):
        ws_a.send_json(
            make_envelope(
                device_a,
                device_b,
                "connect.request",
                {"sessionId": ticket["sessionId"], "ticket": "tkt_forged"},
            )
        )
        error, _ = receive_until(ws_a, {"error"})
        assert json.loads(error["payload"])["code"] == "E_TICKET_INVALID"


def test_ticket_cannot_be_reused(client: TestClient, paired) -> None:
    with connected_pair(client, paired) as (device_a, device_b, _, ticket, ws_a, ws_b):
        request = make_envelope(
            device_a,
            device_b,
            "connect.request",
            {"sessionId": ticket["sessionId"], "ticket": ticket["ticket"]},
        )
        ws_a.send_json(request)
        receive_until(ws_b, {"connect.request"})
        # 同一条票据换一个 msg_id 再次使用，必须被拒绝
        ws_a.send_json(
            make_envelope(
                device_a,
                device_b,
                "connect.request",
                {"sessionId": ticket["sessionId"], "ticket": ticket["ticket"]},
            )
        )
        error, _ = receive_until(ws_a, {"error"})
        assert json.loads(error["payload"])["code"] == "E_TICKET_INVALID"


def test_offline_peer_reported(client: TestClient, paired) -> None:
    device_a, device_b, _ = paired()
    ticket = create_ticket(client, device_a, device_b)
    with client.websocket_connect(ws_url(device_a)) as ws_a:
        ws_a.receive_json()  # presence 快照
        ws_a.send_json(
            make_envelope(
                device_a,
                device_b,
                "connect.request",
                {"sessionId": ticket["sessionId"], "ticket": ticket["ticket"]},
            )
        )
        error, _ = receive_until(ws_a, {"error"})
        assert json.loads(error["payload"])["code"] == "E_PEER_OFFLINE"


def test_sender_identity_is_bound_to_connection(client: TestClient, paired) -> None:
    with connected_pair(client, paired) as (device_a, device_b, _, _, ws_a, _):
        spoof = make_envelope(device_b, device_a, "ping", {})
        ws_a.send_json(spoof)
        error, _ = receive_until(ws_a, {"error"})
        assert json.loads(error["payload"])["code"] == "E_NOT_AUTHORIZED"


def test_stale_timestamp_rejected(client: TestClient, paired) -> None:
    with connected_pair(client, paired) as (device_a, device_b, _, _, ws_a, _):
        from remoter_server.security import now_ms

        stale = make_envelope(device_a, device_b, "ping", {}, ts=now_ms() - 120_000)
        ws_a.send_json(stale)
        error, _ = receive_until(ws_a, {"error"})
        assert json.loads(error["payload"])["code"] == "E_STALE_TS"


def test_duplicate_message_id_rejected(client: TestClient, paired) -> None:
    with connected_pair(client, paired) as (device_a, device_b, _, _, ws_a, _):
        first = make_envelope(device_a, device_b, "ping", {}, msg_id="dup-1")
        ws_a.send_json(first)
        receive_until(ws_a, {"pong"})
        ws_a.send_json(first)
        error, _ = receive_until(ws_a, {"error"})
        assert json.loads(error["payload"])["code"] == "E_DUPLICATE_ID"


def test_missing_signature_rejected(client: TestClient, paired) -> None:
    with connected_pair(client, paired) as (device_a, device_b, _, _, ws_a, _):
        ws_a.send_json(make_envelope(device_a, device_b, "ping", {}, signature=""))
        error, _ = receive_until(ws_a, {"error"})
        assert json.loads(error["payload"])["code"] == "E_SIGNATURE_REQUIRED"


def test_unsupported_version_rejected(client: TestClient, paired) -> None:
    with connected_pair(client, paired) as (device_a, device_b, _, _, ws_a, _):
        ws_a.send_json(make_envelope(device_a, device_b, "ping", {}, version=9))
        error, _ = receive_until(ws_a, {"error"})
        assert json.loads(error["payload"])["code"] == "E_VERSION_UNSUPPORTED"


def test_unknown_type_is_ignored(client: TestClient, paired) -> None:
    with connected_pair(client, paired) as (device_a, device_b, _, _, ws_a, _):
        ws_a.send_json(make_envelope(device_a, device_b, "future.feature", {"x": 1}))
        ws_a.send_json(make_envelope(device_a, device_b, "ping", {}))
        message, passed = receive_until(ws_a, {"pong"})
        assert message["type"] == "pong"
        assert all(item["type"] == "pong" for item in passed)


def test_peer_disconnect_closes_session(client: TestClient, paired) -> None:
    device_a, device_b, _ = paired()
    ticket = create_ticket(client, device_a, device_b)
    with client.websocket_connect(ws_url(device_a)) as ws_a:
        ws_a.receive_json()
        with client.websocket_connect(ws_url(device_b)) as ws_b:
            ws_b.receive_json()
            wait_presence_update(ws_a, device_b["id"], True)
            activate(device_a, device_b, ticket, ws_a, ws_b)
        # B 断开后，A 应收到 bye，且会话被关闭
        bye, _ = receive_until(ws_a, {"bye"})
        assert json.loads(bye["payload"])["reason"] == "peer-offline"
        session = client.get(
            f"/api/v1/sessions/{ticket['sessionId']}", headers=auth_headers(device_a)
        ).json()
        assert session["state"] == "closed"


def test_presence_broadcast_on_disconnect(client: TestClient, paired) -> None:
    device_a, device_b, _ = paired()
    with client.websocket_connect(ws_url(device_a)) as ws_a:
        ws_a.receive_json()
        with client.websocket_connect(ws_url(device_b)) as ws_b:
            ws_b.receive_json()
            wait_presence_update(ws_a, device_b["id"], True)
        wait_presence_update(ws_a, device_b["id"], False)


def test_trust_revoke_notifies_peer(client: TestClient, register) -> None:
    device_a = register("A")
    device_b = register("B")
    code = client.post("/api/v1/pairing/codes", headers=auth_headers(device_a)).json()["code"]
    client.post("/api/v1/pairing/redeem", headers=auth_headers(device_b), json={"code": code})

    with client.websocket_connect(ws_url(device_a)) as ws_a, client.websocket_connect(
        ws_url(device_b)
    ) as ws_b:
        ws_a.receive_json()
        ws_b.receive_json()
        wait_presence_update(ws_a, device_b["id"], True)
        client.delete(f"/api/v1/trusts/{device_b['id']}", headers=auth_headers(device_a))
        bye, _ = receive_until(ws_b, {"bye"})
        assert json.loads(bye["payload"])["reason"] == "trust-revoked"

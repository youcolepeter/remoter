"""会话票据、会话生命周期与审计。"""

from __future__ import annotations

from fastapi.testclient import TestClient

from conftest import auth_headers


def _pair(client: TestClient, device_a: dict, device_b: dict) -> str:
    code = client.post("/api/v1/pairing/codes", headers=auth_headers(device_a)).json()["code"]
    response = client.post(
        "/api/v1/pairing/redeem", headers=auth_headers(device_b), json={"code": code}
    )
    assert response.status_code == 200
    return response.json()["pairKey"]


def test_ticket_requires_trust(client: TestClient, register) -> None:
    device_a = register()
    device_b = register()
    response = client.post(
        "/api/v1/sessions",
        headers=auth_headers(device_a),
        json={"targetId": device_b["id"], "mode": "attended", "permissions": ["view"]},
    )
    assert response.status_code == 403
    assert response.json()["code"] == "E_TRUST_MISSING"


def test_ticket_created_for_trusted_peer(client: TestClient, paired) -> None:
    device_a, device_b, pair_key = paired()
    response = client.post(
        "/api/v1/sessions",
        headers=auth_headers(device_a),
        json={"targetId": device_b["id"], "mode": "attended", "permissions": ["view", "control"]},
    )
    assert response.status_code == 200
    body = response.json()
    assert body["sessionId"].startswith("sess_")
    assert body["ticket"].startswith("tkt_")
    assert body["pairKey"] == pair_key
    assert body["target"]["id"] == device_b["id"]
    assert body["target"]["trusted"] is True

    sessions = client.get("/api/v1/sessions", headers=auth_headers(device_a)).json()["sessions"]
    assert len(sessions) == 1
    assert sessions[0]["state"] == "pending"
    assert sessions[0]["permissions"] == ["view", "control"]


def test_unattended_requires_permission(client: TestClient, paired) -> None:
    device_a, device_b, _ = paired()
    response = client.post(
        "/api/v1/sessions",
        headers=auth_headers(device_a),
        json={"targetId": device_b["id"], "mode": "unattended", "permissions": ["view"]},
    )
    assert response.status_code == 403
    assert response.json()["code"] == "E_NOT_AUTHORIZED"


def test_unknown_permission_rejected(client: TestClient, paired) -> None:
    device_a, device_b, _ = paired()
    response = client.post(
        "/api/v1/sessions",
        headers=auth_headers(device_a),
        json={"targetId": device_b["id"], "permissions": ["root"]},
    )
    assert response.status_code == 400


def test_close_session(client: TestClient, paired) -> None:
    device_a, device_b, _ = paired()
    ticket = client.post(
        "/api/v1/sessions",
        headers=auth_headers(device_a),
        json={"targetId": device_b["id"]},
    ).json()

    closed = client.delete(f"/api/v1/sessions/{ticket['sessionId']}", headers=auth_headers(device_a))
    assert closed.status_code == 200

    detail = client.get(
        f"/api/v1/sessions/{ticket['sessionId']}", headers=auth_headers(device_b)
    ).json()
    assert detail["state"] == "closed"
    assert detail["closeReason"] == "closed-by-user"


def test_session_visible_only_to_participants(client: TestClient, paired, register) -> None:
    device_a, device_b, _ = paired()
    outsider = register("无关设备")
    ticket = client.post(
        "/api/v1/sessions",
        headers=auth_headers(device_a),
        json={"targetId": device_b["id"]},
    ).json()
    response = client.get(
        f"/api/v1/sessions/{ticket['sessionId']}", headers=auth_headers(outsider)
    )
    assert response.status_code == 404


def test_audit_records_sensitive_actions(client: TestClient, paired) -> None:
    device_a, device_b, _ = paired()
    client.post(
        "/api/v1/sessions", headers=auth_headers(device_a), json={"targetId": device_b["id"]}
    )
    entries = client.get("/api/v1/audit", headers=auth_headers(device_a)).json()["entries"]
    actions = [entry["action"] for entry in entries]
    assert "device.register" in actions
    assert "pairing.code" in actions
    assert "session.ticket" in actions
    # 审计只记录元数据，不包含凭据
    assert all("secret" not in str(entry).lower() for entry in entries)

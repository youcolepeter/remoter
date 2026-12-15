"""配对码、信任建立与吊销。"""

from __future__ import annotations

import time

from fastapi.testclient import TestClient

from conftest import auth_headers, make_settings
from remoter_server.app import create_app


def test_pair_code_is_six_digits(client: TestClient, register) -> None:
    device = register()
    response = client.post("/api/v1/pairing/codes", headers=auth_headers(device))
    assert response.status_code == 200
    body = response.json()
    assert len(body["code"]) == 6 and body["code"].isdigit()
    assert body["attemptsLeft"] == 5
    assert body["expiresAt"] > 0


def test_redeem_establishes_bidirectional_trust(client: TestClient, register) -> None:
    device_a = register("A")
    device_b = register("B")
    code = client.post("/api/v1/pairing/codes", headers=auth_headers(device_a)).json()["code"]

    redeem = client.post(
        "/api/v1/pairing/redeem", headers=auth_headers(device_b), json={"code": code}
    )
    assert redeem.status_code == 200
    body = redeem.json()
    assert body["peer"]["id"] == device_a["id"]
    assert body["permissions"]["view"] is True
    assert len(body["pairKey"]) == 32

    trust_a = client.get("/api/v1/trusts", headers=auth_headers(device_a)).json()["trusts"]
    trust_b = client.get("/api/v1/trusts", headers=auth_headers(device_b)).json()["trusts"]
    assert [item["deviceId"] for item in trust_a] == [device_b["id"]]
    assert [item["deviceId"] for item in trust_b] == [device_a["id"]]
    # 两端拿到同一把配对密钥，用于端到端信封签名
    assert trust_a[0]["pairKey"] == trust_b[0]["pairKey"] == body["pairKey"]


def test_pair_code_is_single_use(client: TestClient, register) -> None:
    device_a = register()
    device_b = register()
    code = client.post("/api/v1/pairing/codes", headers=auth_headers(device_a)).json()["code"]
    first = client.post("/api/v1/pairing/redeem", headers=auth_headers(device_b), json={"code": code})
    assert first.status_code == 200
    second = client.post("/api/v1/pairing/redeem", headers=auth_headers(device_b), json={"code": code})
    assert second.status_code == 400
    assert second.json()["code"] == "E_PAIR_CODE_INVALID"


def test_new_code_invalidates_previous(client: TestClient, register) -> None:
    device_a = register()
    device_b = register()
    first_code = client.post("/api/v1/pairing/codes", headers=auth_headers(device_a)).json()["code"]
    client.post("/api/v1/pairing/codes", headers=auth_headers(device_a))
    response = client.post(
        "/api/v1/pairing/redeem", headers=auth_headers(device_b), json={"code": first_code}
    )
    assert response.status_code == 400


def test_wrong_code_rejected(client: TestClient, register) -> None:
    device_a = register()
    device_b = register()
    client.post("/api/v1/pairing/codes", headers=auth_headers(device_a))
    response = client.post(
        "/api/v1/pairing/redeem", headers=auth_headers(device_b), json={"code": "000000"}
    )
    assert response.status_code == 400
    assert response.json()["code"] == "E_PAIR_CODE_INVALID"


def test_brute_force_is_locked(client: TestClient, register) -> None:
    device_a = register()
    device_b = register()
    client.post("/api/v1/pairing/codes", headers=auth_headers(device_a))
    codes = [f"{index:06d}" for index in range(1, 6)]
    for code in codes:
        response = client.post(
            "/api/v1/pairing/redeem", headers=auth_headers(device_b), json={"code": code}
        )
        assert response.status_code == 400
    locked = client.post(
        "/api/v1/pairing/redeem", headers=auth_headers(device_b), json={"code": "123456"}
    )
    assert locked.status_code == 403
    assert locked.json()["code"] == "E_PAIR_LOCKED"


def test_cannot_pair_with_self(client: TestClient, register) -> None:
    device = register()
    code = client.post("/api/v1/pairing/codes", headers=auth_headers(device)).json()["code"]
    response = client.post(
        "/api/v1/pairing/redeem", headers=auth_headers(device), json={"code": code}
    )
    assert response.status_code == 400
    assert response.json()["code"] == "E_PAIR_SELF"


def test_expired_code_rejected(tmp_path) -> None:
    settings = make_settings(tmp_path, pair_ttl_ms=1)
    app = create_app(settings)
    with TestClient(app) as client:
        device_a = client.post("/api/v1/devices", json={"name": "A"}).json()["device"]
        device_b = client.post("/api/v1/devices", json={"name": "B"}).json()["device"]
        code = client.post("/api/v1/pairing/codes", headers=auth_headers(device_a)).json()["code"]
        time.sleep(0.02)
        response = client.post(
            "/api/v1/pairing/redeem", headers=auth_headers(device_b), json={"code": code}
        )
        assert response.status_code == 400
        assert response.json()["code"] == "E_PAIR_EXPIRED"


def test_revoke_trust(client: TestClient, register) -> None:
    device_a = register()
    device_b = register()
    code = client.post("/api/v1/pairing/codes", headers=auth_headers(device_a)).json()["code"]
    client.post("/api/v1/pairing/redeem", headers=auth_headers(device_b), json={"code": code})

    removed = client.delete(f"/api/v1/trusts/{device_b['id']}", headers=auth_headers(device_a))
    assert removed.status_code == 200 and removed.json()["ok"] is True

    trust_a = client.get("/api/v1/trusts", headers=auth_headers(device_a)).json()["trusts"]
    assert trust_a == []
    removed_again = client.delete(
        f"/api/v1/trusts/{device_b['id']}", headers=auth_headers(device_a)
    )
    assert removed_again.json()["ok"] is False


def test_revoking_device_removes_trust(client: TestClient, register) -> None:
    device_a = register()
    device_b = register()
    code = client.post("/api/v1/pairing/codes", headers=auth_headers(device_a)).json()["code"]
    client.post("/api/v1/pairing/redeem", headers=auth_headers(device_b), json={"code": code})

    client.post("/api/v1/devices/me/revoke", headers=auth_headers(device_b))
    trust_a = client.get("/api/v1/trusts", headers=auth_headers(device_a)).json()["trusts"]
    assert trust_a == []

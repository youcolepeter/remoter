"""设备注册、编号、认证、心跳与吊销。"""

from __future__ import annotations

import pytest
from fastapi.testclient import TestClient

from conftest import auth_headers, make_settings
from remoter_server.app import create_app


def test_healthz(client: TestClient) -> None:
    response = client.get("/api/v1/healthz")
    assert response.status_code == 200
    body = response.json()
    assert body["status"] == "ok"
    assert body["protocolVersion"] == 1
    assert body["devices"] == 0


def test_protocol_metadata(client: TestClient) -> None:
    body = client.get("/api/v1/protocol").json()
    assert body["version"] == 1
    assert 1 in body["supported"]
    assert "connect.request" in body["signalTypes"]
    assert body["limits"]["maxPayloadBytes"] == 64 * 1024


def test_register_allocates_nine_digit_number(client: TestClient) -> None:
    response = client.post(
        "/api/v1/devices", json={"name": "设计工作站", "platform": "windows"}
    )
    assert response.status_code == 201
    body = response.json()
    device = body["device"]
    assert body["protocolVersion"] == 1
    assert device["id"].startswith("dev_")
    assert len(device["number"]) == 9 and device["number"].isdigit()
    assert device["number"][0] != "0"
    assert len(device["secret"]) >= 40
    assert device["name"] == "设计工作站"


def test_numbers_are_unique(client: TestClient) -> None:
    numbers = set()
    for index in range(200):
        response = client.post("/api/v1/devices", json={"name": f"设备-{index}"})
        assert response.status_code == 201
        number = response.json()["device"]["number"]
        assert number not in numbers, "编号重复分配"
        numbers.add(number)
    assert len(numbers) == 200


def test_me_requires_credentials(client: TestClient) -> None:
    response = client.get("/api/v1/devices/me")
    assert response.status_code == 401
    assert response.json()["code"] == "E_AUTH_REQUIRED"


def test_invalid_secret_rejected(client: TestClient, register) -> None:
    device = register()
    response = client.get(
        "/api/v1/devices/me",
        headers={"Authorization": f"Bearer {device['id']}.wrong-secret"},
    )
    assert response.status_code == 401
    assert response.json()["code"] == "E_AUTH_INVALID"


def test_me_returns_online_state(client: TestClient, register) -> None:
    device = register()
    body = client.get("/api/v1/devices/me", headers=auth_headers(device)).json()
    assert body["device"]["id"] == device["id"]
    assert body["device"]["number"] == device["number"]
    assert body["device"]["online"] is True
    assert body["device"]["trusted"] is True


def test_lookup_by_number_accepts_grouping(client: TestClient, register) -> None:
    viewer = register("查看方")
    target = register("被查看方")
    grouped = f"{target['number'][:3]} {target['number'][3:6]} {target['number'][6:]}"
    response = client.get(
        "/api/v1/devices/lookup",
        params={"number": grouped},
        headers=auth_headers(viewer),
    )
    assert response.status_code == 200
    body = response.json()
    assert body["id"] == target["id"]
    assert body["number"] == target["number"]
    assert body["trusted"] is False


def test_lookup_unknown_number(client: TestClient, register) -> None:
    viewer = register()
    response = client.get(
        "/api/v1/devices/lookup", params={"number": "999999999"}, headers=auth_headers(viewer)
    )
    assert response.status_code == 404
    assert response.json()["code"] == "E_DEVICE_NOT_FOUND"


@pytest.mark.parametrize("number", ["12345", "abcdefghi", "1234567890"])
def test_lookup_invalid_number(client: TestClient, register, number: str) -> None:
    viewer = register()
    response = client.get(
        "/api/v1/devices/lookup", params={"number": number}, headers=auth_headers(viewer)
    )
    assert response.status_code == 400
    assert response.json()["code"] in {"E_NUMBER_INVALID", "E_BAD_REQUEST"}


def test_rename_device(client: TestClient, register) -> None:
    device = register("旧名字")
    response = client.patch(
        "/api/v1/devices/me", json={"name": "新名字"}, headers=auth_headers(device)
    )
    assert response.status_code == 200
    assert response.json()["device"]["name"] == "新名字"


def test_heartbeat(client: TestClient, register) -> None:
    device = register()
    response = client.post("/api/v1/devices/me/heartbeat", headers=auth_headers(device))
    assert response.status_code == 200
    assert response.json()["online"] is True


def test_revoke_device_invalidates_credentials(client: TestClient, register) -> None:
    device = register()
    response = client.post("/api/v1/devices/me/revoke", headers=auth_headers(device))
    assert response.status_code == 200
    again = client.get("/api/v1/devices/me", headers=auth_headers(device))
    assert again.status_code == 403
    assert again.json()["code"] == "E_DEVICE_REVOKED"


def test_register_rate_limited(tmp_path) -> None:
    settings = make_settings(tmp_path, register_per_minute=2)
    app = create_app(settings)
    with TestClient(app) as client:
        for index in range(2):
            response = client.post("/api/v1/devices", json={"name": f"限流-{index}"})
            assert response.status_code == 201
        blocked = client.post("/api/v1/devices", json={"name": "超出限流"})
        assert blocked.status_code == 429
        assert blocked.json()["code"] == "E_RATE_LIMITED"

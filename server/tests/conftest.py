"""pytest 公共夹具：临时 SQLite、TestClient、设备注册与配对助手。"""

from __future__ import annotations

import json
import sys
import uuid
from pathlib import Path
from typing import Any, Callable

import pytest
from fastapi.testclient import TestClient

SERVER_ROOT = Path(__file__).resolve().parents[1]
if str(SERVER_ROOT) not in sys.path:
    sys.path.insert(0, str(SERVER_ROOT))

from remoter_server.app import create_app  # noqa: E402
from remoter_server.config import Settings  # noqa: E402
from remoter_server.security import now_ms  # noqa: E402


def make_settings(tmp_path: Path, **overrides: Any) -> Settings:
    base = dict(
        db_path=str(tmp_path / "remoter.db"),
        # 测试中放开 IP 维度限流，避免相互影响
        register_per_minute=10_000,
        lookup_per_minute=10_000,
        pairing_per_minute=10_000,
        signal_per_minute=10_000,
    )
    base.update(overrides)
    return Settings(**base)


@pytest.fixture()
def settings(tmp_path: Path) -> Settings:
    return make_settings(tmp_path)


@pytest.fixture()
def client(settings: Settings):
    app = create_app(settings)
    with TestClient(app) as test_client:
        yield test_client


@pytest.fixture()
def register(client: TestClient) -> Callable[..., dict]:
    def _register(name: str = "测试设备", platform: str = "windows") -> dict:
        response = client.post(
            "/api/v1/devices",
            json={"name": name, "platform": platform, "capabilities": {"hevc": True}},
        )
        assert response.status_code == 201, response.text
        return response.json()["device"]

    return _register


def auth_headers(device: dict) -> dict[str, str]:
    return {"Authorization": f"Bearer {device['id']}.{device['secret']}"}


@pytest.fixture()
def paired(client: TestClient, register: Callable[..., dict]):
    """注册两台设备并用配对码建立信任，返回 (A, B, pairKey)。"""

    def _paired() -> tuple[dict, dict, str]:
        device_a = register("工作站 A")
        device_b = register("办公室 B")
        code_response = client.post("/api/v1/pairing/codes", headers=auth_headers(device_a))
        assert code_response.status_code == 200, code_response.text
        code = code_response.json()["code"]
        redeem = client.post(
            "/api/v1/pairing/redeem",
            headers=auth_headers(device_b),
            json={"code": code},
        )
        assert redeem.status_code == 200, redeem.text
        return device_a, device_b, redeem.json()["pairKey"]

    return _paired


def make_envelope(
    sender: dict,
    target: dict,
    type_name: str,
    payload: dict | None = None,
    *,
    msg_id: str | None = None,
    ts: int | None = None,
    version: int = 1,
    signature: str = "e2e-signature",
) -> dict:
    return {
        "v": version,
        "id": msg_id or f"msg_{uuid.uuid4().hex}",
        "type": type_name,
        "ts": now_ms() if ts is None else ts,
        "from": sender["id"],
        "to": target["id"],
        "sig": signature,
        "payload": json.dumps(payload or {}, ensure_ascii=False),
    }


def receive_until(ws, types: set[str], limit: int = 12) -> tuple[dict, list[dict]]:
    """读取消息直到出现期望类型；返回 (命中消息, 途经消息列表)。"""
    passed: list[dict] = []
    for _ in range(limit):
        message = ws.receive_json()
        passed.append(message)
        if message.get("type") in types:
            return message, passed
    raise AssertionError(f"未收到期望消息 {types}，实际收到：{[m.get('type') for m in passed]}")


def receive_absent(ws, forbidden: set[str], limit: int = 3) -> list[dict]:
    """确认接下来若干条消息里没有出现禁止类型（用于校验拒绝转发）。"""
    seen: list[dict] = []
    for _ in range(limit):
        message = ws.receive_json()
        seen.append(message)
        assert message.get("type") not in forbidden, f"出现了不该转发的消息：{message}"
    return seen

"""设备注册、编号查询、心跳与吊销。"""

from __future__ import annotations

import sqlite3

from fastapi import APIRouter, Depends, Query, Request, status

from .. import errors
from ..deps import auth_device, client_ip, enforce, get_service
from ..errors import api_error
from ..schemas import (
    DeviceSecret,
    DeviceView,
    HealthResponse,
    HeartbeatResponse,
    MeResponse,
    RegisterRequest,
    RegisterResponse,
    RenameRequest,
)
from ..security import now_ms
from ..service import PROTOCOL_VERSION, SIGNAL_TYPES, SUPPORTED_VERSIONS, Service, envelope, normalize_number

router = APIRouter(prefix="/api/v1", tags=["devices"])


@router.get("/healthz", response_model=HealthResponse)
def healthz(request: Request) -> HealthResponse:
    service: Service = get_service(request)
    devices, online = service.stats()
    return HealthResponse(
        version=request.app.state.version,
        protocolVersion=PROTOCOL_VERSION,
        serverTime=now_ms(),
        devices=devices,
        online=online,
    )


@router.get("/protocol")
def protocol(request: Request) -> dict:
    settings = request.app.state.settings
    return {
        "version": PROTOCOL_VERSION,
        "supported": list(SUPPORTED_VERSIONS),
        "signalTypes": SIGNAL_TYPES,
        "limits": {
            "maxPayloadBytes": settings.max_payload_bytes,
            "signalSkewMs": settings.signal_skew_ms,
            "pairTtlMs": settings.pair_ttl_ms,
            "pairMaxAttempts": settings.pair_max_attempts,
            "ticketTtlMs": settings.ticket_ttl_ms,
            "presenceTtlMs": settings.presence_ttl_ms,
        },
    }


@router.post("/devices", response_model=RegisterResponse, status_code=status.HTTP_201_CREATED)
def register(payload: RegisterRequest, request: Request) -> RegisterResponse:
    settings = request.app.state.settings
    enforce(request, "register", settings.register_per_minute)
    service: Service = get_service(request)
    row, secret = service.register(
        payload.name, payload.platform, payload.capabilities, client_ip(request)
    )
    return RegisterResponse(
        protocolVersion=PROTOCOL_VERSION,
        device=DeviceSecret(
            id=row["id"],
            number=row["number"],
            name=row["name"],
            platform=row["platform"],
            secret=secret,
        ),
        serverTime=now_ms(),
    )


@router.get("/devices/me", response_model=MeResponse)
def me(request: Request, device: sqlite3.Row = Depends(auth_device)) -> MeResponse:
    service: Service = get_service(request)
    service.touch(device["id"])
    return MeResponse(device=service.device_view(device["id"], device), serverTime=now_ms())


@router.patch("/devices/me", response_model=MeResponse)
def rename(
    payload: RenameRequest,
    request: Request,
    device: sqlite3.Row = Depends(auth_device),
) -> MeResponse:
    service: Service = get_service(request)
    row = service.rename(device["id"], payload.name, client_ip(request))
    return MeResponse(device=service.device_view(device["id"], row), serverTime=now_ms())


@router.post("/devices/me/heartbeat", response_model=HeartbeatResponse)
def heartbeat(request: Request, device: sqlite3.Row = Depends(auth_device)) -> HeartbeatResponse:
    service: Service = get_service(request)
    service.touch(device["id"])
    return HeartbeatResponse(serverTime=now_ms())


@router.get("/devices/lookup", response_model=DeviceView)
def lookup(
    request: Request,
    number: str = Query(min_length=1, max_length=16),
    device: sqlite3.Row = Depends(auth_device),
) -> DeviceView:
    settings = request.app.state.settings
    enforce(request, "lookup", settings.lookup_per_minute)
    service: Service = get_service(request)
    normalized = normalize_number(number)
    row = service.find_by_number(normalized)
    if row["revoked_at"] is not None:
        raise api_error(404, errors.E_DEVICE_NOT_FOUND)
    service.touch(device["id"])
    return service.device_view(device["id"], row)


@router.post("/devices/me/revoke")
async def revoke(request: Request, device: sqlite3.Row = Depends(auth_device)) -> dict:
    service: Service = get_service(request)
    hub = request.app.state.hub
    device_id = device["id"]
    result = service.revoke(device_id, client_ip(request))

    sessions_by_peer: dict[str, list[str]] = {}
    for item in result["sessions"]:
        sessions_by_peer.setdefault(item["peerId"], []).append(item["sessionId"])
    for peer_id in set(result["peers"]):
        await hub.send_json(
            peer_id,
            envelope("presence", peer_id, {"kind": "update", "deviceId": device_id, "online": False}),
        )
        for session_id in sessions_by_peer.get(peer_id, []):
            await hub.send_json(
                peer_id,
                envelope("bye", peer_id, {"sessionId": session_id, "reason": "device-revoked"}),
            )
    await hub.close(device_id, code=4403, reason="device-revoked")
    return {"ok": True, "revoked": device_id}

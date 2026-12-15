"""配对码与信任关系。"""

from __future__ import annotations

import sqlite3

from fastapi import APIRouter, Depends, Request

from ..deps import auth_device, client_ip, enforce, get_service
from ..schemas import (
    PairCodeResponse,
    PairRedeemRequest,
    PairRedeemResponse,
    TrustListResponse,
)
from ..service import Service, envelope

router = APIRouter(prefix="/api/v1", tags=["pairing"])


@router.post("/pairing/codes", response_model=PairCodeResponse)
def create_code(request: Request, device: sqlite3.Row = Depends(auth_device)) -> PairCodeResponse:
    settings = request.app.state.settings
    enforce(request, "pairing", settings.pairing_per_minute)
    service: Service = get_service(request)
    return service.create_pair_code(device["id"], client_ip(request))


@router.post("/pairing/redeem", response_model=PairRedeemResponse)
async def redeem(
    payload: PairRedeemRequest,
    request: Request,
    device: sqlite3.Row = Depends(auth_device),
) -> PairRedeemResponse:
    settings = request.app.state.settings
    enforce(request, "pairing", settings.pairing_per_minute)
    service: Service = get_service(request)
    result = service.redeem_pair_code(device["id"], payload.code, client_ip(request))

    # 配对成功：通知在线的信任方刷新设备列表
    hub = request.app.state.hub
    await hub.send_json(
        result.peer.id,
        envelope(
            "presence",
            result.peer.id,
            {"kind": "update", "deviceId": device["id"], "online": True},
        ),
    )
    return result


@router.get("/trusts", response_model=TrustListResponse)
def list_trusts(request: Request, device: sqlite3.Row = Depends(auth_device)) -> TrustListResponse:
    service: Service = get_service(request)
    return TrustListResponse(trusts=service.list_trusts(device["id"]))


@router.delete("/trusts/{peer_id}")
async def revoke_trust(
    peer_id: str,
    request: Request,
    device: sqlite3.Row = Depends(auth_device),
) -> dict:
    service: Service = get_service(request)
    hub = request.app.state.hub
    device_id = device["id"]
    removed = service.revoke_trust(device_id, peer_id, client_ip(request))
    for other, target in ((device_id, peer_id), (peer_id, device_id)):
        await hub.send_json(
            other,
            envelope("bye", other, {"reason": "trust-revoked", "peerId": target}),
        )
    return {"ok": removed}

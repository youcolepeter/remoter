"""会话票据、进行中会话与审计查询。"""

from __future__ import annotations

import sqlite3

from fastapi import APIRouter, Depends, Query, Request

from .. import errors
from ..deps import auth_device, client_ip, get_service
from ..errors import api_error
from ..schemas import (
    AuditListResponse,
    DeviceView,
    SessionCreateRequest,
    SessionListResponse,
    SessionTicketResponse,
    SessionView,
)
from ..service import Service, envelope

router = APIRouter(prefix="/api/v1", tags=["sessions"])


@router.post("/sessions", response_model=SessionTicketResponse)
def create_ticket(
    payload: SessionCreateRequest,
    request: Request,
    device: sqlite3.Row = Depends(auth_device),
) -> SessionTicketResponse:
    service: Service = get_service(request)
    result = service.create_ticket(
        device["id"],
        payload.targetId,
        payload.mode,
        payload.permissions,
        client_ip(request),
    )
    target: DeviceView = result["target"]
    return SessionTicketResponse(
        sessionId=result["sessionId"],
        ticket=result["ticket"],
        expiresAt=result["expiresAt"],
        target=target,
        pairKey=result["pairKey"],
    )


@router.get("/sessions", response_model=SessionListResponse)
def list_sessions(request: Request, device: sqlite3.Row = Depends(auth_device)) -> SessionListResponse:
    service: Service = get_service(request)
    return SessionListResponse(sessions=service.list_sessions(device["id"]))


@router.get("/sessions/{session_id}", response_model=SessionView)
def get_session(
    session_id: str,
    request: Request,
    device: sqlite3.Row = Depends(auth_device),
) -> SessionView:
    service: Service = get_service(request)
    row = service.session_by_id(session_id)
    if row is None or device["id"] not in (row["requester_id"], row["target_id"]):
        raise api_error(404, errors.E_SESSION_NOT_FOUND)
    return service.session_view(row)


@router.delete("/sessions/{session_id}")
async def close_session(
    session_id: str,
    request: Request,
    device: sqlite3.Row = Depends(auth_device),
) -> dict:
    service: Service = get_service(request)
    hub = request.app.state.hub
    row = service.session_by_id(session_id)
    if row is None or device["id"] not in (row["requester_id"], row["target_id"]):
        raise api_error(404, errors.E_SESSION_NOT_FOUND)
    service.close_session(session_id, "closed-by-user", device["id"], client_ip(request))
    peer_id = row["target_id"] if row["requester_id"] == device["id"] else row["requester_id"]
    await hub.send_json(
        peer_id,
        envelope("bye", peer_id, {"sessionId": session_id, "reason": "closed-by-user"}),
    )
    await hub.send_json(
        device["id"],
        envelope("bye", device["id"], {"sessionId": session_id, "reason": "closed-by-user"}),
    )
    return {"ok": True, "sessionId": session_id}


@router.get("/audit", response_model=AuditListResponse)
def list_audit(
    request: Request,
    limit: int = Query(default=50, ge=1, le=200),
    device: sqlite3.Row = Depends(auth_device),
) -> AuditListResponse:
    service: Service = get_service(request)
    return AuditListResponse(entries=service.list_audit(device["id"], limit))

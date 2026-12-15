"""路由共享依赖：认证、客户端 IP、限流。"""

from __future__ import annotations

import sqlite3

from fastapi import Request

from . import errors
from .errors import api_error
from .security import SlidingWindowLimiter
from .service import Service


def get_service(request: Request) -> Service:
    return request.app.state.service


def get_limiter(request: Request) -> SlidingWindowLimiter:
    return request.app.state.limiter


def client_ip(request: Request) -> str:
    forwarded = request.headers.get("x-forwarded-for")
    if forwarded:
        return forwarded.split(",")[0].strip()
    if request.client is not None:
        return request.client.host
    return "unknown"


def bearer_token(request: Request) -> str | None:
    header = request.headers.get("authorization", "")
    if not header.lower().startswith("bearer "):
        return None
    return header[7:].strip()


def auth_device(request: Request) -> sqlite3.Row:
    service = get_service(request)
    return service.authenticate(bearer_token(request))


def enforce(request: Request, bucket: str, limit: int) -> None:
    """按 来源IP + 桶名 做滑动窗口限流，超限返回 429。"""
    ok, retry_after = get_limiter(request).allow(
        f"{bucket}:{client_ip(request)}", limit, 60_000
    )
    if not ok:
        raise api_error(429, errors.E_RATE_LIMITED)

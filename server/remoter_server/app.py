"""FastAPI 应用装配。

启动方式：
    python -m remoter_server                # 读取环境变量
    uvicorn remoter_server.app:create_app --factory
"""

from __future__ import annotations

import logging
from contextlib import asynccontextmanager
from typing import AsyncIterator

from fastapi import FastAPI, HTTPException, Request
from fastapi.exceptions import RequestValidationError
from fastapi.middleware.cors import CORSMiddleware
from fastapi.responses import JSONResponse

from . import __version__, errors
from .config import Settings
from .db import Database
from .hub import Hub
from .routers import devices, pairing, sessions, signaling_ws
from .security import SlidingWindowLimiter, now_ms
from .service import Service
from .signaling import Signaling

logger = logging.getLogger("remoter")


def _prune_audit(db: Database, retention_days: int) -> None:
    if retention_days <= 0:
        return
    cutoff = now_ms() - retention_days * 24 * 60 * 60 * 1000
    with db.connect() as conn:
        conn.execute("DELETE FROM audit WHERE ts < ?", (cutoff,))


def create_app(settings: Settings | None = None) -> FastAPI:
    settings = settings or Settings.from_env()

    @asynccontextmanager
    async def lifespan(app: FastAPI) -> AsyncIterator[None]:
        db = Database(settings.db_path)
        db.init_schema()
        _prune_audit(db, settings.audit_retention_days)
        hub = Hub()
        service = Service(db, settings, hub)
        app.state.db = db
        app.state.hub = hub
        app.state.service = service
        app.state.signaling = Signaling(service, hub, settings)
        logger.info("Remoter 中间寻址服务已启动 db=%s", settings.db_path)
        try:
            yield
        finally:
            logger.info("Remoter 中间寻址服务已停止")

    app = FastAPI(
        title="Remoter 中间寻址服务",
        version=__version__,
        description="设备注册与编号、配对信任、会话票据、WebSocket 信令转发与审计。纯控制面，不中继媒体。",
        lifespan=lifespan,
    )
    app.state.settings = settings
    app.state.version = __version__
    app.state.limiter = SlidingWindowLimiter()

    # 桌面端 WebView 的 Origin 是 tauri://localhost 或 http://tauri.localhost，
    # 与本地服务不同源；自用部署放开跨域，凭据仍由 Bearer Token 保护。
    app.add_middleware(
        CORSMiddleware,
        allow_origins=["*"],
        allow_credentials=False,
        allow_methods=["*"],
        allow_headers=["*"],
    )

    @app.exception_handler(errors.ApiError)
    async def api_error_handler(_: Request, exc: errors.ApiError) -> JSONResponse:
        return JSONResponse(
            status_code=exc.status_code,
            content={"code": exc.code, "detail": exc.message},
        )

    @app.exception_handler(RequestValidationError)
    async def validation_handler(_: Request, exc: RequestValidationError) -> JSONResponse:
        # Pydantic 的 ctx 里可能带 ValueError 实例，转成字符串再返回
        details = []
        for item in exc.errors():
            entry = {key: value for key, value in item.items() if key != "ctx"}
            if "ctx" in item:
                entry["ctx"] = {key: str(value) for key, value in item["ctx"].items()}
            details.append(entry)
        return JSONResponse(
            status_code=400,
            content={"code": "E_BAD_REQUEST", "detail": "请求参数不合法", "errors": details},
        )

    @app.exception_handler(HTTPException)
    async def http_error_handler(_: Request, exc: HTTPException) -> JSONResponse:
        detail = exc.detail
        if isinstance(detail, dict) and "code" in detail:
            return JSONResponse(status_code=exc.status_code, content=detail)
        return JSONResponse(
            status_code=exc.status_code,
            content={"code": "E_HTTP", "detail": str(detail)},
        )

    app.include_router(devices.router)
    app.include_router(pairing.router)
    app.include_router(sessions.router)
    app.include_router(signaling_ws.router)

    return app


def main() -> None:
    import uvicorn

    settings = Settings.from_env()
    logging.basicConfig(
        level=getattr(logging, settings.log_level.upper(), logging.INFO),
        format="%(asctime)s %(levelname)s %(name)s %(message)s",
    )
    uvicorn.run(
        create_app(settings),
        host=settings.host,
        port=settings.port,
        log_level=settings.log_level,
    )

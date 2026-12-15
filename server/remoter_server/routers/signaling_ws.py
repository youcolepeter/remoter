"""WebSocket 信令入口。

连接地址：/ws/signal?token=<设备凭据>
浏览器 / WebView 无法为 WebSocket 设置自定义头，因此凭据通过查询参数传递；
生产部署应启用 WSS，并在反向代理层关闭查询串日志。
"""

from __future__ import annotations

import logging

from fastapi import APIRouter, Query, WebSocket, WebSocketDisconnect

from ..errors import ApiError
from ..service import envelope

logger = logging.getLogger("remoter.signal")

router = APIRouter(tags=["signaling"])


@router.websocket("/ws/signal")
async def signal_socket(websocket: WebSocket, token: str | None = Query(default=None)) -> None:
    service = websocket.app.state.service
    hub = websocket.app.state.hub
    signaling = websocket.app.state.signaling

    try:
        device = service.authenticate(token)
    except ApiError as exc:
        # 未通过认证：拒绝握手（Starlette 会返回 403，测试中表现为连接失败）
        await websocket.close(code=4401 if exc.status_code == 401 else 4403)
        return

    await websocket.accept()
    device_id = device["id"]
    previous = await hub.add(device_id, websocket)
    if previous is not None:
        try:
            await previous.close(code=4409, reason="replaced-by-new-connection")
        except Exception:
            pass

    ip = websocket.client.host if websocket.client else None
    await signaling.on_connect(device)

    try:
        while True:
            text = await websocket.receive_text()
            await signaling.handle_text(device, text, ip)
    except WebSocketDisconnect:
        pass
    except Exception as exc:  # 保底：任何异常都不让连接破坏进程
        logger.warning("信令连接异常退出 device=%s error=%s", device_id, exc)
        try:
            await websocket.send_json(
                envelope("error", device_id, {"code": "E_INTERNAL", "detail": "信令处理失败"})
            )
        except Exception:
            pass
    finally:
        removed = await hub.remove(device_id, websocket)
        if removed:
            await signaling.on_disconnect(device)

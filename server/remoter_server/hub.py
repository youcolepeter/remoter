"""WebSocket 连接注册表。

服务端只做“谁在线、往哪条连接投递”的工作，不解析也不缓存业务载荷。
同一设备重复连接时以最新连接为准（旧连接会被关闭），避免出现双活
导致信令投递到过期会话。
"""

from __future__ import annotations

import asyncio
from typing import Dict, List

from fastapi import WebSocket


class Hub:
    def __init__(self) -> None:
        self._connections: Dict[str, WebSocket] = {}
        self._lock = asyncio.Lock()

    async def add(self, device_id: str, ws: WebSocket) -> WebSocket | None:
        """登记连接，返回被顶替的旧连接（调用方负责关闭）。"""
        async with self._lock:
            previous = self._connections.get(device_id)
            self._connections[device_id] = ws
            return previous

    async def remove(self, device_id: str, ws: WebSocket) -> bool:
        """仅当当前连接仍是 ws 时才移除，防止旧连接误删新连接。"""
        async with self._lock:
            if self._connections.get(device_id) is ws:
                self._connections.pop(device_id, None)
                return True
            return False

    def is_online(self, device_id: str) -> bool:
        return device_id in self._connections

    def online_ids(self) -> List[str]:
        return list(self._connections.keys())

    def count(self) -> int:
        return len(self._connections)

    async def send_json(self, device_id: str, payload: dict) -> bool:
        ws = self._connections.get(device_id)
        if ws is None:
            return False
        try:
            await ws.send_json(payload)
            return True
        except Exception:
            # 发送失败说明连接已经不可用，交给收尾流程清理
            return False

    async def send_many(self, device_ids: List[str], payload: dict) -> None:
        for device_id in device_ids:
            await self.send_json(device_id, payload)

    async def close(self, device_id: str, code: int = 4401, reason: str = "") -> bool:
        """服务端主动断开某设备的连接（吊销、顶替等）。"""
        async with self._lock:
            ws = self._connections.pop(device_id, None)
        if ws is None:
            return False
        try:
            await ws.close(code=code, reason=reason)
        except Exception:
            pass
        return True

"""HTTP 请求 / 响应模型（Pydantic v2）。

字段命名统一使用 camelCase，前端与核心 crate 的 JSON 结构保持一致。
"""

from __future__ import annotations

from typing import Any, Literal

from pydantic import BaseModel, Field, field_validator


class RegisterRequest(BaseModel):
    name: str = Field(min_length=1, max_length=64, description="设备名称")
    platform: str = Field(default="windows", max_length=64)
    capabilities: dict[str, Any] = Field(default_factory=dict)

    @field_validator("name")
    @classmethod
    def _strip_name(cls, value: str) -> str:
        value = value.strip()
        if not value:
            raise ValueError("设备名称不能为空")
        return value


class DeviceSecret(BaseModel):
    id: str
    number: str
    name: str
    platform: str
    secret: str = Field(description="设备凭据，仅注册时返回一次")


class RegisterResponse(BaseModel):
    protocolVersion: int
    device: DeviceSecret
    serverTime: int


class DeviceView(BaseModel):
    id: str
    number: str
    name: str
    platform: str
    online: bool
    lastSeenAt: int | None = None
    trusted: bool = False


class MeResponse(BaseModel):
    device: DeviceView
    serverTime: int


class HeartbeatResponse(BaseModel):
    online: Literal[True] = True
    serverTime: int


class RenameRequest(BaseModel):
    name: str = Field(min_length=1, max_length=64)


class PairCodeResponse(BaseModel):
    code: str
    expiresAt: int
    attemptsLeft: int


class PairRedeemRequest(BaseModel):
    code: str = Field(min_length=6, max_length=6)

    @field_validator("code")
    @classmethod
    def _digits(cls, value: str) -> str:
        if not value.isdigit():
            raise ValueError("配对码必须是 6 位数字")
        return value


class PairRedeemResponse(BaseModel):
    peer: DeviceView
    pairKey: str
    permissions: dict[str, bool]
    createdAt: int


class TrustView(BaseModel):
    deviceId: str
    number: str
    name: str
    platform: str
    online: bool
    lastSeenAt: int | None
    pairKey: str
    permissions: dict[str, bool]
    createdAt: int


class TrustListResponse(BaseModel):
    trusts: list[TrustView]


class SessionCreateRequest(BaseModel):
    targetId: str = Field(min_length=1, max_length=64)
    mode: Literal["attended", "unattended"] = "attended"
    permissions: list[str] = Field(default_factory=lambda: ["view", "control", "clipboard"])

    @field_validator("permissions")
    @classmethod
    def _known_permissions(cls, value: list[str]) -> list[str]:
        allowed = {"view", "control", "clipboard", "unlock", "files", "unattended"}
        unknown = [item for item in value if item not in allowed]
        if unknown:
            raise ValueError(f"未知权限: {','.join(unknown)}")
        return value


class SessionTicketResponse(BaseModel):
    sessionId: str
    ticket: str = Field(description="一次性会话票据，仅返回一次")
    expiresAt: int
    target: DeviceView
    pairKey: str


class SessionView(BaseModel):
    id: str
    requesterId: str
    targetId: str
    mode: str
    permissions: list[str]
    state: str
    createdAt: int
    expiresAt: int
    acceptedAt: int | None = None
    closedAt: int | None = None
    closeReason: str | None = None


class SessionListResponse(BaseModel):
    sessions: list[SessionView]


class AuditEntry(BaseModel):
    id: int
    ts: int
    action: str
    target: str | None
    result: str
    reason: str | None
    meta: dict[str, Any]


class AuditListResponse(BaseModel):
    entries: list[AuditEntry]


class HealthResponse(BaseModel):
    status: Literal["ok"] = "ok"
    version: str
    protocolVersion: int
    serverTime: int
    devices: int
    online: int

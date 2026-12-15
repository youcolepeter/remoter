"""统一错误码与 HTTP 异常。

错误码与客户端 / 核心 crate 保持一致，前端可以直接按 code 渲染中文提示，
不必解析自然语言。所有错误响应体形如：
    {"code": "E_PAIR_EXPIRED", "detail": "配对码已过期，请重新生成"}
"""

from __future__ import annotations

from fastapi import HTTPException


class ApiError(HTTPException):
    """携带稳定错误码的业务异常。"""

    def __init__(self, status_code: int, code: str, detail: str):
        super().__init__(status_code=status_code, detail={"code": code, "detail": detail})
        self.code = code
        self.message = detail


# ---- 认证与设备 ----
E_AUTH_REQUIRED = ("E_AUTH_REQUIRED", "缺少设备凭据，请先注册设备")
E_AUTH_INVALID = ("E_AUTH_INVALID", "设备凭据无效或已吊销")
E_DEVICE_NOT_FOUND = ("E_DEVICE_NOT_FOUND", "该编号未注册或已被吊销")
E_DEVICE_REVOKED = ("E_DEVICE_REVOKED", "设备已吊销，需要重新注册")
E_NUMBER_INVALID = ("E_NUMBER_INVALID", "编号必须是 9 位数字")

# ---- 配对与信任 ----
E_PAIR_CODE_INVALID = ("E_PAIR_CODE_INVALID", "配对码不正确")
E_PAIR_EXPIRED = ("E_PAIR_EXPIRED", "配对码已过期，请重新生成")
E_PAIR_LOCKED = ("E_PAIR_LOCKED", "配对码尝试次数已用尽，请重新生成")
E_PAIR_SELF = ("E_PAIR_SELF", "不能与本机配对")
E_TRUST_MISSING = ("E_TRUST_MISSING", "双方尚未建立信任关系，请先配对")

# ---- 会话与信令 ----
E_TICKET_INVALID = ("E_TICKET_INVALID", "会话票据无效，请重新发起连接")
E_TICKET_EXPIRED = ("E_TICKET_EXPIRED", "会话票据已过期，请重新发起连接")
E_SESSION_NOT_FOUND = ("E_SESSION_NOT_FOUND", "会话不存在或已结束")
E_SESSION_STATE = ("E_SESSION_STATE", "会话当前状态不允许该操作")
E_PEER_OFFLINE = ("E_PEER_OFFLINE", "对方设备不在线")
E_ENVELOPE = ("E_ENVELOPE", "信令消息格式不正确")
E_VERSION_UNSUPPORTED = ("E_VERSION_UNSUPPORTED", "协议版本过低，请升级客户端")
E_STALE_TS = ("E_STALE_TS", "信令时间戳超出允许窗口")
E_DUPLICATE_ID = ("E_DUPLICATE_ID", "重复的信令消息")
E_SIGNATURE_REQUIRED = ("E_SIGNATURE_REQUIRED", "信令消息缺少签名")
E_NOT_AUTHORIZED = ("E_NOT_AUTHORIZED", "无权转发该信令消息")
E_PAYLOAD_TOO_LARGE = ("E_PAYLOAD_TOO_LARGE", "信令载荷超过大小上限")

# ---- 限流 ----
E_RATE_LIMITED = ("E_RATE_LIMITED", "操作过于频繁，请稍后再试")


def api_error(status_code: int, pair: tuple[str, str]) -> ApiError:
    code, detail = pair
    return ApiError(status_code, code, detail)

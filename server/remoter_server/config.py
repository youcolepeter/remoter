"""服务端运行配置。

所有参数都可以通过环境变量覆盖，便于在 Windows Server 上用服务方式部署：
    REMOTER_DB          数据库文件路径
    REMOTER_HOST        监听地址
    REMOTER_PORT        监听端口
    REMOTER_LOG_LEVEL   uvicorn 日志级别
"""

from __future__ import annotations

import os
from dataclasses import dataclass


def _env_int(name: str, default: int) -> int:
    raw = os.environ.get(name)
    if raw is None or raw.strip() == "":
        return default
    try:
        return int(raw)
    except ValueError:
        return default


def _env_str(name: str, default: str) -> str:
    raw = os.environ.get(name)
    if raw is None or raw.strip() == "":
        return default
    return raw.strip()


@dataclass(frozen=True)
class Settings:
    """一份不可变的配置快照；测试可直接构造临时配置。"""

    db_path: str = "remoter.db"
    host: str = "127.0.0.1"
    port: int = 8787
    log_level: str = "info"

    # 配对码：5 分钟有效、最多 5 次尝试（方案 9.2）
    pair_ttl_ms: int = 5 * 60 * 1000
    pair_max_attempts: int = 5

    # 会话票据：10 分钟有效（方案 9.3）
    ticket_ttl_ms: int = 10 * 60 * 1000

    # 信令：允许 ±60 秒时钟偏差，单条载荷上限 64 KiB
    signal_skew_ms: int = 60 * 1000
    max_payload_bytes: int = 64 * 1024

    # 在线判定：WebSocket 断开后 last_seen 仍然可用的时间窗
    presence_ttl_ms: int = 90 * 1000

    # 限流：按来源 IP 或设备维度
    register_per_minute: int = 20
    lookup_per_minute: int = 240
    signal_per_minute: int = 600
    pairing_per_minute: int = 12

    # 审计保留天数（只保留连接元数据与错误码，见方案 9.7）
    audit_retention_days: int = 7

    @classmethod
    def from_env(cls) -> "Settings":
        return cls(
            db_path=_env_str("REMOTER_DB", cls.db_path),
            host=_env_str("REMOTER_HOST", cls.host),
            port=_env_int("REMOTER_PORT", cls.port),
            log_level=_env_str("REMOTER_LOG_LEVEL", cls.log_level),
            pair_ttl_ms=_env_int("REMOTER_PAIR_TTL_MS", cls.pair_ttl_ms),
            pair_max_attempts=_env_int("REMOTER_PAIR_MAX_ATTEMPTS", cls.pair_max_attempts),
            ticket_ttl_ms=_env_int("REMOTER_TICKET_TTL_MS", cls.ticket_ttl_ms),
            signal_skew_ms=_env_int("REMOTER_SIGNAL_SKEW_MS", cls.signal_skew_ms),
            max_payload_bytes=_env_int("REMOTER_MAX_PAYLOAD_BYTES", cls.max_payload_bytes),
            presence_ttl_ms=_env_int("REMOTER_PRESENCE_TTL_MS", cls.presence_ttl_ms),
            register_per_minute=_env_int("REMOTER_REGISTER_PER_MINUTE", cls.register_per_minute),
            lookup_per_minute=_env_int("REMOTER_LOOKUP_PER_MINUTE", cls.lookup_per_minute),
            signal_per_minute=_env_int("REMOTER_SIGNAL_PER_MINUTE", cls.signal_per_minute),
            pairing_per_minute=_env_int("REMOTER_PAIRING_PER_MINUTE", cls.pairing_per_minute),
            audit_retention_days=_env_int("REMOTER_AUDIT_RETENTION_DAYS", cls.audit_retention_days),
        )

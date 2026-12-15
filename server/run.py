"""开发 / 部署启动脚本。

用法：
    python run.py                     # 127.0.0.1:8787，数据库 remoter.db
    python run.py --host 0.0.0.0 --port 8787 --db D:\\remoter\\remoter.db
"""

from __future__ import annotations

import argparse
import logging
import sys
import uvicorn

from remoter_server.app import create_app
from remoter_server.config import Settings


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Remoter 中间寻址服务")
    parser.add_argument("--host", default=None, help="监听地址")
    parser.add_argument("--port", type=int, default=None, help="监听端口")
    parser.add_argument("--db", default=None, help="SQLite 数据库文件路径")
    parser.add_argument("--log-level", default=None, help="日志级别：debug/info/warning/error")
    parser.add_argument(
        "--log-file",
        default=None,
        help="同时写入日志文件（无控制台的后台启动方式下使用）",
    )
    return parser.parse_args()


def _handlers(log_file: str | None) -> list[logging.Handler]:
    """有控制台时输出到控制台；后台启动（pythonw）时只写日志文件。"""
    handlers: list[logging.Handler] = []
    if sys.stdout is not None:
        handlers.append(logging.StreamHandler())
    if log_file:
        handlers.append(logging.FileHandler(log_file, encoding="utf-8"))
    return handlers or [logging.NullHandler()]


def main() -> None:
    args = parse_args()
    base = Settings.from_env()
    settings = Settings(
        db_path=args.db or base.db_path,
        host=args.host or base.host,
        port=args.port or base.port,
        log_level=args.log_level or base.log_level,
        pair_ttl_ms=base.pair_ttl_ms,
        pair_max_attempts=base.pair_max_attempts,
        ticket_ttl_ms=base.ticket_ttl_ms,
        signal_skew_ms=base.signal_skew_ms,
        max_payload_bytes=base.max_payload_bytes,
        presence_ttl_ms=base.presence_ttl_ms,
        register_per_minute=base.register_per_minute,
        lookup_per_minute=base.lookup_per_minute,
        signal_per_minute=base.signal_per_minute,
        pairing_per_minute=base.pairing_per_minute,
        audit_retention_days=base.audit_retention_days,
    )
    logging.basicConfig(
        level=getattr(logging, settings.log_level.upper(), logging.INFO),
        format="%(asctime)s %(levelname)s %(name)s %(message)s",
        handlers=_handlers(args.log_file),
    )
    uvicorn.run(
        create_app(settings),
        host=settings.host,
        port=settings.port,
        log_level=settings.log_level,
    )


if __name__ == "__main__":
    main()

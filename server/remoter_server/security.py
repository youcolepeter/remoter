"""安全基础件：设备编号、凭据、配对码、限流与去重。

设计取舍：
- 设备凭据是 32 字节随机值（base64url 编码），服务端只保存 SHA-256 摘要。
  等价于方案 9.2 的“身份即密钥”，落地为对称凭据 + TLS/WSS 传输保护；
  公钥签名方案（Ed25519 挑战应答）列入后续增强。
- 编号是 9 位十进制、首位非零，便于口述与输入（类似常见远程工具的设备号）。
- 配对码 6 位数字，一次性使用，5 分钟过期、5 次尝试上限。
"""

from __future__ import annotations

import base64
import hashlib
import hmac
import secrets
import threading
import time
from collections import deque
from typing import Deque, Dict

BASE32_ALPHABET = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567"


def now_ms() -> int:
    """Unix 毫秒时间戳（与核心 crate 的 now_millis 对齐）。"""
    return int(time.time() * 1000)


def base32(data: bytes) -> str:
    bits = 0
    value = 0
    out = []
    for byte in data:
        value = (value << 8) | byte
        bits += 8
        while bits >= 5:
            out.append(BASE32_ALPHABET[(value >> (bits - 5)) & 31])
            bits -= 5
    if bits > 0:
        out.append(BASE32_ALPHABET[(value << (5 - bits)) & 31])
    return "".join(out)


def new_device_id() -> str:
    """设备 ID：dev_ + Base32(10 字节)，与核心 crate 的 device_id_from_public_key 同构。"""
    return "dev_" + base32(secrets.token_bytes(10)).lower()


def new_secret() -> str:
    """设备凭据：32 字节随机数的 base64url 编码。"""
    return base64.urlsafe_b64encode(secrets.token_bytes(32)).decode("ascii").rstrip("=")


def hash_secret(secret: str) -> str:
    return hashlib.sha256(secret.encode("utf-8")).hexdigest()


def verify_secret(secret: str, expected_hash: str) -> bool:
    return hmac.compare_digest(hash_secret(secret), expected_hash)


def generate_number(rng: secrets.SystemRandom | None = None) -> str:
    """生成 9 位编号，首位 1-9。"""
    source = rng or secrets.SystemRandom()
    first = source.randint(1, 9)
    rest = "".join(str(source.randint(0, 9)) for _ in range(8))
    return f"{first}{rest}"


def generate_pair_code() -> str:
    return f"{secrets.randbelow(1_000_000):06d}"


def new_token(prefix: str) -> str:
    return f"{prefix}_{secrets.token_hex(16)}"


def hash_token(token: str) -> str:
    return hashlib.sha256(token.encode("utf-8")).hexdigest()


def format_number(number: str) -> str:
    """3-3-3 分组，便于界面展示与口述。"""
    return " ".join(number[i : i + 3] for i in range(0, len(number), 3))


class SlidingWindowLimiter:
    """按 key 的滑动窗口限流；进程内内存实现，单实例部署足够。"""

    def __init__(self) -> None:
        self._hits: Dict[str, Deque[int]] = {}
        self._lock = threading.Lock()

    def allow(self, key: str, limit: int, window_ms: int) -> tuple[bool, int]:
        """返回 (是否放行, 建议等待毫秒)。"""
        now = now_ms()
        with self._lock:
            bucket = self._hits.setdefault(key, deque())
            while bucket and now - bucket[0] >= window_ms:
                bucket.popleft()
            if len(bucket) >= limit:
                retry_after = max(0, window_ms - (now - bucket[0]))
                return False, retry_after
            bucket.append(now)
            # 顺手回收长期不活跃的桶，避免内存无限增长
            if len(self._hits) > 10_000:
                for stale_key in [k for k, v in self._hits.items() if not v]:
                    self._hits.pop(stale_key, None)
            return True, 0


class MessageIdCache:
    """信令 msg_id 去重，语义与核心 crate 的 MessageIdCache 一致。"""

    def __init__(self, ttl_ms: int = 5 * 60 * 1000, max_entries: int = 10_000) -> None:
        self._ttl_ms = ttl_ms
        self._max = max_entries
        self._entries: Dict[str, int] = {}
        self._order: Deque[str] = deque()
        self._lock = threading.Lock()

    def _prune(self, now: int) -> None:
        while self._order:
            head = self._order[0]
            seen_at = self._entries.get(head)
            if seen_at is None or now - seen_at > self._ttl_ms:
                self._order.popleft()
                self._entries.pop(head, None)
            else:
                break

    def seen(self, msg_id: str) -> bool:
        now = now_ms()
        with self._lock:
            self._prune(now)
            return msg_id in self._entries

    def add(self, msg_id: str) -> None:
        now = now_ms()
        with self._lock:
            if msg_id not in self._entries:
                self._entries[msg_id] = now
                self._order.append(msg_id)
            while len(self._entries) > self._max:
                oldest = self._order.popleft()
                self._entries.pop(oldest, None)

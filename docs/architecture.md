# Architecture

This document describes how the Remoter signaling server is organized so
that new contributors can navigate the codebase quickly.

## Overall Principle

> **The server is a control plane. It never handles media.**

This is the single most important design decision. Consequences:

- No STUN/TURN. NAT traversal, DTLS-SRTP, and frame multiplexing are all
  handled by the client's WebRTC stack.
- No frame buffers. The server does not peek at SDP, ICE, or clipboard
  payloads — it only checks envelope validity and forwards to the
  intended recipient.
- Simpler audit. We record *who* sent *what kind of message* to *whom*,
  never *what* the message said.

## Module Map

```
┌────────────────────────────────────────────────────────────┐
│                          FastAPI                            │
│                                                            │
│  routers/            │    deps.py        │    hub.py        │
│   devices.py         │    auth_device()  │    Hub          │
│   pairing.py         │    client_ip()    │     add/remove  │
│   sessions.py        │    bearer_token() │     send_json   │
│   signaling_ws.py    │    enforce()       │                 │
│         │            │                   │                  │
│         └────────────┴──────────┬────────┘                  │
│                                 │                           │
│                 ┌───────────────▼───────────────┐           │
│                 │         service.py            │           │
│                 │   Service (register, pair,    │           │
│                 │   ticket, session, audit)      │           │
│                 └───────────┬───────────────────┘           │
│                             │                               │
│          ┌──────────────────┼──────────────────┐            │
│          ▼                  ▼                  ▼            │
│     db.py               security.py        signaling.py    │
│   (SQLite schema)   (numbers, codes,     (envelope         │
│   (WAL, FK)          (tokens, limiter)    ( validation,    │
│                                            ( forwarding)    │
└────────────────────────────────────────────────────────────┘
```

| Module | Responsibility |
|--------|----------------|
| `app.py` | FastAPI factory `create_app()`, lifespan, CORS, exception handlers |
| `config.py` | Immutable `Settings` dataclass, env-var overrides |
| `db.py` | SQLite schema, `Database.connect()` context manager (WAL + FK) |
| `errors.py` | Error-code tuples and the `ApiError` exception |
| `security.py` | `generate_number`, `generate_pair_code`, `hash_secret`, `SlidingWindowLimiter`, `MessageIdCache` |
| `service.py` | All business rules — `register`, `create_pair_code`, `redeem_pair_code`, `create_ticket`, session state transitions, audit writes |
| `signaling.py` | Envelope validator + dispatcher; `handle_text()` → `_validate()` → `_route()` |
| `hub.py` | WebSocket registry; same-device new connection always replaces old |
| `deps.py` | FastAPI dependencies — auth, IP, bearer token, per-IP limiter |
| `schemas.py` | Pydantic request/response models |
| `routers/*` | HTTP and WebSocket entry points — thin layers that call `service` |

## Data Flow: Device Registration

```
Client                              Server
  │  POST /v1/devices               │
  │  {name, platform, capabilities} │
  │ ─────────────────────────────▶ │
  │                                  │ service.register()
  │                                  │   new_secret() → SHA-256 summary
  │                                  │   new_device_id() → dev_ + base32
  │                                  │   generate_number() → 9-digit
  │                                  │   INSERT devices + audit
  │                                  │
  │ ◀────────────────────────────── │
  │  {device: {id, number, secret}} │   secret shown exactly once
```

## Data Flow: Pair Code → Trust

```
Client A                            Server
  │  POST /v1/pairing/codes           │
  │ ───────────────────────────────▶ │ create_pair_code()
  │ ◀────────────────────────────── │ {code: "481 923", expiresAt, …}
  │
  │  Client B enters A's code        │
  │  POST /v1/pairing/redeem         │
  │ ───────────────────────────────▶ │ redeem_pair_code()
  │                                  │   consume code, create trusts row
  │ ◀────────────────────────────── │ {peer, pairKey, permissions}
  │                                  │
  │  A trusts B  ⇔  B trusts A      │   one trusts row, CHECK(a < b)
```

## Data Flow: Session Ticket → WebRTC

```
Client A (requester)        Server               Client B (target)
  │  POST /v1/sessions/tickets │
  │  {targetId, mode, perms}   │
  │ ─────────────────────────▶ │ create_ticket()
  │ ◀───────────────────────── │ {sessionId, ticket}
  │                             │
  │  WSS /v1/signaling          │
  │  envelope(connect.request,  │
  │    {sessionId, ticket})     │
  │ ─────────────────────────▶ │
  │                             │ open_session_with_ticket()
  │                             │   (one-time use!)
  │                             │ forward to B
  │                             │ ─────────────────────────▶ │
  │                             │ ◀───────────────────────── │
  │  envelope(connect.accept)   │                            │
  │ ◀───────────────────────── │                            │
  │                             │ session.ready (both sides) │
  │ ◀───────────────────────── │ ◀───────────────────────── │
  │                             │                            │
  │  ═════════ WebRTC DTLS-SRTP ═════════════════════════════ │
  │                                                          │
```

## Trust Storage

The `trusts` table uses an undirected pair representation:

```sql
CREATE TABLE trusts (
    a           TEXT NOT NULL,
    b           TEXT NOT NULL,
    pair_key    TEXT NOT NULL,
    permissions TEXT NOT NULL DEFAULT '{}',
    created_at  INTEGER NOT NULL,
    PRIMARY KEY (a, b),
    CHECK (a < b)
);
```

`pair_order(left, right)` normalizes the direction before every write or
lookup, so trust queries are bidirectional by construction.

## Online Presence

A device is considered online if **either**:

1. It has an active WebSocket in `Hub`, **or**
2. Its `last_seen_at` was updated within the configurable TTL
   (`presence_ttl_ms`, default 90s).

This two-level model means a device can briefly appear online for a few
seconds even after its WebSocket is gone, which is useful when the client
is in the middle of reconnecting.

## Concurrency

- HTTP requests each get their own `sqlite3.connect()` — WAL mode keeps
  concurrent readers happy.
- WebSocket handlers also use the same per-operation connection pattern.
- `Hub` protects the connection map with `asyncio.Lock`.
- The two in-process limiters (`SlidingWindowLimiter`, `MessageIdCache`)
  use `threading.Lock`.

**No global locks, no connection pools.** The server is intentionally
single-instance. If you need HA, put it behind a sticky-session load
balancer and switch to a shared Redis-backed limiter — the code is
structured so that `security.py` can be swapped out cleanly.

## Testing

All 48 tests are under `tests/`. They use `pytest` + `httpx` `TestClient`
with a fresh in-memory SQLite database per fixture, so tests are fast and
fully isolated. See [development.md](development.md) for how to run them.

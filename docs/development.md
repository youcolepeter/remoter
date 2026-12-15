# Development Guide

This guide is for people who want to build Remoter locally, modify it, or
contribute code.

## Prerequisites

| Tool | Version | Notes |
|------|---------|-------|
| Python | **3.11+** (3.12 recommended) | 3.11 introduced `datetime.UTC` which we use indirectly via `time.time()` |
| .NET SDK | **8.0** | WPF requires Windows desktop target |
| OS | Windows 10/11 | Client (WPF, P/Invoke, input injection) is Windows-only |
| Git | Any | For cloning the repo |

Server is tested on Windows and Linux. Client is Windows-only by design.

## First-Time Setup

```bash
# Clone
git clone <your-fork-url> remoter
cd remoter

# ---- Server ----
cd server
python -m venv .venv

# Windows
.venv\Scripts\Activate.ps1
# Linux
# source .venv/bin/activate

pip install -r requirements.txt
pip install pytest httpx         # dev deps, not in requirements.txt

# Run
python run.py
# → 127.0.0.1:8787
# → remoter.db (created automatically if missing)

# Run tests
pytest -q
# → 48 passed
```

```bash
# ---- Client (separate terminal) ----
cd client
dotnet restore
dotnet run
```

## Walkthrough: Server Request Handling

Let's trace a typical request so you know where to look when debugging.

### 1. HTTP (register)

`POST /v1/devices`

1. **Router**: `routers/devices.py` → `router.post("/v1/devices")`
2. **Deps**: no auth required for register
3. **Schema**: `schemas.py` → `RegisterRequest` validated by FastAPI
4. **Service**: `Service.register(name, platform, capabilities, ip)`
   - calls `security.new_secret()` → 32-byte random base64url
   - calls `security.new_device_id()` → `dev_` + base32(10 bytes)
   - calls `security.generate_number()` → 9-digit unique
   - inserts into `devices` + writes one audit row
5. **Response**: `schemas.RegisterResponse` → FastAPI → JSON → HTTP 201

### 2. WebSocket (signaling)

`WSS /v1/signaling?token=<device_id>.<secret>`

1. **Router**: `routers/signaling_ws.py` → `@router.websocket`
2. **Deps**: token from query string → `service.authenticate(token)`
3. **Hub**: `Hub.add(device_id, ws)` — any previous WebSocket with same ID
   is closed (prevents stale connection routing)
4. **On connect**: `Signaling.on_connect(device)` sends presence snapshot
5. **On message**: `Signaling.handle_text(device, text, ip)`
   - size check → limiter check → JSON parse → `_validate()` → `_route()`
   - per-type dispatcher (see `docs/protocol.md`)
6. **On disconnect**: `Hub.remove()`, close sessions of this device, send
   presence `online:false` to trusted peers

## Testing Conventions

Server tests live under `server/tests/`. They use pytest + httpx.

```python
# Common pattern — see conftest.py
def test_device_register(test_client):
    resp = test_client.post("/v1/devices", json={"name": "A"})
    assert resp.status_code == 201
    body = resp.json()
    # ...
```

### 4 fixture helpers (conftest.py)

| Fixture | What it gives you |
|---------|-------------------|
| `test_client` | httpx `AsyncClient` against the app, in-memory SQLite |
| `registered` | `(client, row, secret)` tuple — an already-registered device |
| `pair` | Two paired devices `(A, B)` with trust established |
| `ws_client` | Fixture that opens a signaling WebSocket |

### Naming convention for tests

```
test_<module>_<scenario>
test_devices_register_returns_number
test_pairing_redeem_expired_code
test_sessions_ticket_one_time_use
test_signaling_connect_request_requires_active_session
```

### Writing a new test

1. Pick the right file (`test_devices.py`, `test_pairing.py`, …).
2. Reuse `registered` / `pair` where possible — keep setup short.
3. If you need a fresh fixture, add it to `conftest.py` **only** if 3+
   tests would use it. Otherwise inline.
4. Use `assert resp.status_code == 201` — **not** `assert resp.ok`.
   FastAPI 422/400 distinctions matter.
5. Always assert both the HTTP status **and** the response body shape.

### Run targeted

```bash
pytest -q                              # all 48
pytest -q tests/test_sessions.py       # one file
pytest -q -k "ticket"                  # by keyword
pytest -q --tb=short                    # shorter tracebacks
```

## Walkthrough: Code Layout

### `server/remoter_server/app.py` — where the app starts

FastAPI factory: creates `Database`, `Hub`, `Service`, `Signaling`, wires
routers, registers exception handlers. The lifespan (`@asynccontextmanager`)
is the single place where shared state is instantiated.

### `server/remoter_server/service.py` — where rules live

**If you're changing business logic, you almost certainly change this file.**
HTTP routers and WebSocket handlers are thin — they validate inputs, call
`Service`, and return what `Service` gives back. This single place keeps
the HTTP-vs-WS paths from drifting.

### `server/remoter_server/security.py` — crypto + limits

Pure functions plus two in-process classes (`SlidingWindowLimiter`,
`MessageIdCache`) — both thread-safe, both trivially swappable for a
Redis-backed variant later.

### `server/remoter_server/signaling.py` — envelope validation + routing

The tightest gate on the server. Every single byte coming in over WebSocket
passes through `_validate()`. If you add a new message type, add it to
`RELAY_TYPES` or `IGNORED_TYPES` here — otherwise it'll be silently dropped
(which is a valid protocol choice, but you should know you chose it).

### `client/Core/` — pure logic, zero Win32 calls

`Core/Engine.cs` is the orchestrator. `Api.cs` and `WsClient.cs` talk to
the server. `Signal.cs` is the envelope parser/builder matching
`server/signaling.py`. `State.cs` holds the single mutable state object.

### `client/Native/` — P/Invoke, all Windows

This is where capture, input injection, clipboard access happen. No cross-
platform attempt is made — the file names are honest about this.

## Adding a New REST Endpoint

Example — "GET audit entries for device":

1. `server/remoter_server/routers/sessions.py` (or a new file) — add
   `@router.get("/v1/audit")`.
2. `server/remoter_server/schemas.py` — add `AuditListResponse` if
   you need a new model.
3. `server/remoter_server/service.py` — the `Service` class already has
   `list_audit(device_id)`. Just wire it up.
4. `server/tests/test_sessions.py` — add `test_audit_list_*` coverage.
5. Run `pytest -q` — **all** existing tests must still pass.

## Adding a New WebSocket Message Type

Example — `clipboard.snapshot` server push:

1. `server/remoter_server/signaling.py` — add `"clipboard.snapshot"` to
   the `IGNORED_TYPES` set (server doesn't handle, just peers do), or
   to `RELAY_TYPES` if server forwards it.
2. `docs/protocol.md` — update the type table.
3. `client/Core/Signal.cs` — client-side enum / parser already handles
   unknown types by routing to a generic handler; no change required.
4. `server/tests/test_signaling.py` — add coverage.

## Client Builds

```bash
# Debug (fast)
dotnet run

# Release (optimized, self-contained false — user needs .NET 8 runtime)
dotnet publish -c Release -r win-x64 --self-contained false -o publish

# Release (self-contained — no runtime dependency, bigger bundle)
dotnet publish -c Release -r win-x64 --self-contained true -o publish
```

Output is `publish/RemoterClient3.exe`.

## Troubleshooting

### pytest can't import remoter_server

```bash
pip install -e server/     # editable install, or
cd server && python -m pytest
```

### Client fails to start WebSocket

- Is the server actually running? `curl http://127.0.0.1:8787/v1/health`
- Did you set `DefaultApiBase` in `Core/Settings.cs`?
- Is nginx forwarding the Upgrade header? See `docs/deployment.md`.
- Check nginx access logs for 421 / 101 codes.

### SQLite "database is locked"

With WAL mode enabled (default), concurrent writers are impossible but
concurrent readers are fine. If you have two server processes writing to
the same DB simultaneously, you're running multiple servers against one
file — don't do that. One server process per DB file.

### Clock drift errors (`E_STALE_TS`)

Server allows ±60 seconds. If your machine clock is badly off, either
fix NTP or temporarily increase `REMOTER_SIGNAL_SKEW_MS`. Production
should never hit this.

## Style Notes

- **English comments** in contributions are welcome. The Chinese comments
  in the original code reflect the team's background — new code can use
  either, as long as it's clear.
- Type hints are **required** for public Python functions and all fields of
  Pydantic models. Private helpers may omit them if they're trivial.
- Keep `service.py` lean. If a helper function grows beyond ~25 lines,
  consider extracting it.
- Commits: see `CONTRIBUTING.md` for the Conventional Commits style.

## Where to Ask

- **Bug / feature**: open a GitHub issue with reproduction steps.
- **Quick question**: GitHub Discussions.
- **Security**: email the maintainer privately — see `SECURITY.md`.

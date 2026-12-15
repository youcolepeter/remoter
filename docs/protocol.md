# Protocol Reference

This document is the definitive reference for Remoter's signaling protocol.
The server enforces every rule listed here. If you build a client, this
page is your contract.

## Wire Format

**Transport**: WebSocket (`wss://` in production, `ws://` locally) or HTTP.
All messages are JSON, UTF-8 encoded, ≤ 64 KiB.

## Envelope

Every message — whether HTTP 200 responses, WebSocket server pushes, or
client WebSocket sends — uses this envelope:

```json
{
  "v":        1,
  "id":       "<unique per message>",
  "type":     "<message type>",
  "ts":       1734200000000,
  "from":     "<device_id>",
  "to":       "<device_id>",
  "sig":      "<signature>",
  "payload":  "<stringified JSON>"
}
```

| Field | Type | Rules |
|-------|------|-------|
| `v` | int | Must be `1` (or currently supported `0`) |
| `id` | string | Server deduplicates; ≤ 128 chars |
| `type` | string | See [Message Types](#message-types) |
| `ts` | int | Unix milliseconds; server rejects if drift > ±60 s |
| `from` | string | **Must equal the authenticated device's ID** |
| `to` | string | Target device ID; must not equal `from` |
| `sig` | string | End-to-end; server does not verify — only checks non-empty and ≤ 512 chars |
| `payload` | string | Stringified JSON; ≤ 64 KiB UTF-8 bytes |

## Message Types

### Relayable (server forwards to `to`)

| Type | Description |
|------|-------------|
| `connect.request` | Initiator sends this with session ticket |
| `connect.accept` | Target accepts the session |
| `connect.reject` | Target rejects the session |
| `sdp.offer` | WebRTC offer |
| `sdp.answer` | WebRTC answer |
| `ice.candidate` | ICE candidate |
| `bye` | Session closed / peer gone |
| `ping` | Keep-alive |

### Ignored (server sees but does not forward)

| Type | Description |
|------|-------------|
| `auth.challenge` | Client-side only |
| `auth.response` | Client-side only |
| `register` | Handled via HTTP API, not WS |
| `presence` | Server-initiated |
| `pair.begin` | Client-side handshake |
| `pair.confirm` | Client-side handshake |
| `connect.incoming` | Server-initiated |
| `session.ready` | Server-initiated |
| `pong` | Server replies to `ping` |
| `error` | Server replies with this |

## Validation Rules (Server-Side)

For every incoming WebSocket message the server:

1. Parses JSON → dict; **rejects** with `E_ENVELOPE` if not.
2. Checks `v` is supported; **rejects** with `E_VERSION_UNSUPPORTED`.
3. Checks all envelope fields present and well-typed; **rejects** with
   `E_ENVELOPE`.
4. Checks `from` equals authenticated device ID; **rejects** with
   `E_NOT_AUTHORIZED`.
5. Checks `to` is non-empty and not self; **rejects** with `E_ENVELOPE`.
6. Checks `sig` non-empty and ≤ 512 chars; **rejects** with
   `E_SIGNATURE_REQUIRED`.
7. Checks payload ≤ 64 KiB; **rejects** with `E_PAYLOAD_TOO_LARGE`.
8. Checks `ts` within ±60 s of server clock; **rejects** with `E_STALE_TS`.
9. Checks `id` not seen recently (5-min window); **rejects** with
   `E_DUPLICATE_ID`.
10. If the type is in the ignore set → mark `id` seen → return.
11. Otherwise route based on type (see below).

## Routing Logic

### `ping` → server replies with `pong`

```json
{ "type": "ping", "payload": "" }
→
{ "type": "pong", "payload": "{\"ts\":1734200000000}" }
```

### `connect.request`

Server parses `payload.sessionId` and `payload.ticket`, calls
`open_session_with_ticket()`, and **one-time-consumes** the ticket. If
the target is offline the session is closed with reason `peer-offline`
and the requester gets an error envelope.

### `connect.accept` / `connect.reject`

- `accept`: server transitions session to `active`, sends `session.ready`
  to **both** endpoints (so both sides know the session ID and mode).
- `reject`: server transitions session to `rejected` with the supplied
  reason.

### `sdp.*` / `ice.candidate`

Server first verifies that an `active` session exists between `from` and
`to`. If none → `E_NOT_AUTHORIZED`. Then forwards to `to`.

### `bye`

If `payload.sessionId` is present, server closes that specific session.
Otherwise it closes **all** active sessions between the two devices.

## Server-initiated Messages

### `presence`

Server sends a snapshot of trusted peers' online status right after a
device connects, and sends incremental updates as peers come online /
go offline.

```jsonc
// On connect (kind: snapshot)
{ "type": "presence", "payload": "{\"kind\":\"snapshot\",\"devices\":[{\"deviceId\":\"dev_…\",\"online\":true,\"lastSeenAt\":1734200000000}]}" }

// When peer comes online (kind: update)
{ "type": "presence", "payload": "{\"kind\":\"update\",\"deviceId\":\"dev_…\",\"online\":true}" }
```

### `connect.incoming`

Not implemented on the server yet — reserved for future server-mediated
incoming call ring.

### `session.ready`

After a target sends `connect.accept`, the server notifies **both**
endpoints that the session is now active.

```json
{ "type": "session.ready",
  "payload": "{\"sessionId\":\"sess_…\",\"mode\":\"attended\",\"permissions\":[\"view\",\"control\",\"clipboard\"],\"requesterId\":\"dev_a\",\"targetId\":\"dev_b\"}" }
```

### `error`

Server replies with an error envelope when validation fails or routing
cannot proceed. The `payload` is always:

```json
{"code":"<ERROR_CODE>","detail":"<human readable>","retryAfterMs":0}
```

## Rate Limiting

| Scope | Limit | Window | Source |
|-------|-------|--------|--------|
| Register (per IP) | 20 | 60 s | `REMOTER_REGISTER_PER_MINUTE` |
| Lookup (per IP) | 240 | 60 s | `REMOTER_LOOKUP_PER_MINUTE` |
| Signals (per device) | 600 | 60 s | `REMOTER_SIGNAL_PER_MINUTE` |
| Pairing (per IP) | 12 | 60 s | `REMOTER_PAIRING_PER_MINUTE` |
| Pair-code redeem (per device) | 5 | 10 min | In-service hardcoded |

All limits are sliding-window, in-process, and return the suggestion
`retryAfterMs` when blocked.

## Session State Machine

```
          ticket issued
     ──────────────────▶
   [pending] ────accept──▶ [active]
     │   │                    │
     │   └────reject──▶ [rejected]
     │                        │
     ├────ticket-expired──▶ [expired]
     ├────peer-offline────▶ [closed]
     ├────trust-revoked──▶ [closed]
     └────bye────────────▶ [closed]
                            │
              (any terminal state, 7-day audit retention)
```

## Error Codes

All error responses use a stable code + human-readable Chinese detail
pair. See `errors.py` for the authoritative list. Key ones clients must
handle:

| Code | HTTP | Meaning |
|------|------|---------|
| `E_AUTH_REQUIRED` | 401 | No bearer token |
| `E_AUTH_INVALID` | 401 | Bad token |
| `E_DEVICE_REVOKED` | 403 | Device was revoked |
| `E_PAIR_EXPIRED` | 400 | Pair code expired |
| `E_PAIR_LOCKED` | 403 | Too many failed pair-code attempts |
| `E_TRUST_MISSING` | 403 | Not trusted by target |
| `E_TICKET_INVALID` | 403 | Bad / replayed ticket |
| `E_TICKET_EXPIRED` | 410 | Ticket timed out |
| `E_PEER_OFFLINE` | 4xx | Target has no active WebSocket |
| `E_ENVELOPE` | WS | Malformed envelope |
| `E_DUPLICATE_ID` | WS | Replayed message |
| `E_STALE_TS` | WS | Clock drift > 60 s |
| `E_RATE_LIMITED` | 429 / WS | Sliding-window limiter |

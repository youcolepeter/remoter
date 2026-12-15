# Security Policy

## Supported Versions

We actively maintain the latest major version (currently `1.x`). Security
fixes will be backported to earlier minors on a best-effort basis if the
vulnerability is critical.

## Reporting a Vulnerability

**Please do not open public GitHub issues for security reports.**

Send a private email to the maintainer describing:

- A clear description of the vulnerability
- Steps to reproduce (include sanitized payloads, not real credentials)
- Potential impact and affected versions
- Any mitigations you have already considered

We will acknowledge receipt within **48 hours** and aim to provide a fix
within **7 days** for confirmed vulnerabilities.

## Known Non-Goals (Out of Scope)

The service is intentionally a **control plane only** — it does not relay
media. The following are explicitly out of scope and will not be treated
as vulnerabilities:

- Access to `session` cookies / bearer tokens that **the client itself**
  already holds. Each device proves its own identity.
- Media plane attacks (WebRTC is P2P). NAT traversal, STUN, and DTLS-SRTP
  are delegated to the browser / client WebRTC stack.
- Denial of Service that is mitigated only by rate-limiting. We run a
  sliding-window limiter per IP and per device, but do not claim
  protection against distributed DoS.

## Design Highlights

- Device credentials are stored as SHA-256 summaries, never returned after
  registration, and transmitted only over TLS in production.
- Pair codes are **single-use**, **6-digit numeric**, expire in 5 minutes,
  and lock out after 5 failed attempts.
- Session tickets are **one-time use** and expire after 10 minutes.
- Signaling enforces **sender identity = connection identity**, server
  never trusts `from` without checking.
- Server rejects envelopes whose timestamp drifts more than ±60 seconds.
- Server strips payloads larger than 64 KiB and rate-limits signals per
  device per minute.
- All outbound device metadata (number, name, online status) is returned
  only to authenticated callers; device IDs and pairing secrets are never
  echoed outside of their intended recipient.

## Audit

All security-relevant events (register, pair, ticket issue, trust revoke,
device revoke, session close, and signaling errors) are written to an
append-only audit table. Audit rows are retained for 7 days by default and
are not exposed via any HTTP endpoint.

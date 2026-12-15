# Deployment Guide

Remoter's design goal is minimal ops overhead. This guide covers the three
common ways to deploy the signaling server — standalone, nginx-reverse-
proxied, and as a Windows service.

## Security Baseline

Before anything else, these are non-negotiable:

1. **Bind to `127.0.0.1` only.** The server is not hardened for direct
   internet exposure. All external traffic must come through a reverse
   proxy that terminates TLS.
2. **Terminate TLS at the proxy.** Clients speak HTTPS + WSS.
3. **Back up `remoter.db` regularly.** One SQLite file is the single
   source of truth.

## Option A — Standalone (Quick Test)

```bash
cd server
python -m venv .venv && .venv\Scripts\activate
pip install -r requirements.txt
python run.py
# listening on 127.0.0.1:8787, DB = remoter.db
```

Useful for local development, LAN testing, or a two-machine lab. Do **not**
use this for production — no TLS, no restart policy, no audit log rotation.

## Option B — Nginx Reverse Proxy (Recommended)

```
Internet ─▶ nginx :443 (TLS) ─▶ 127.0.0.1:8787 (server)
```

### Step 1 — Run the server

```bash
# Windows background:
pythonw run.py --log-file server.log
# or with NSSM:
nssm install RemoterSignaling pythonw.exe
nssm set RemoterSignaling AppParameters run.py --log-file C:\remoter\server.log
nssm set RemoterSignaling AppDirectory C:\remoter\server
nssm start RemoterSignaling
```

### Step 2 — nginx config snippet

```nginx
server {
    listen 443 ssl http2;
    server_name remoter.example.com;

    ssl_certificate     C:/nginx/certs/remoter.crt;
    ssl_certificate_key C:/nginx/certs/remoter.key;

    # Long timeouts for WebSocket; 3600 s covers reconnect storms.
    proxy_read_timeout      3600s;
    proxy_send_timeout      3600s;
    proxy_connect_timeout   10s;

    # Disable all buffering — WebSocket binary frames + SDP text must flow
    # through with zero additional latency.
    proxy_buffering         off;
    proxy_cache             off;
    proxy_http_version      1.1;

    proxy_set_header Upgrade    $http_upgrade;
    proxy_set_header Connection $connection_upgrade;
    proxy_set_header Host       $host;
    proxy_set_header X-Real-IP  $remote_addr;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto https;

    location /remoter/ {
        proxy_pass http://127.0.0.1:8787/;
    }
}

map $http_upgrade $connection_upgrade {
    default upgrade;
    ''      close;
}
```

### Step 3 — Update client

Change the client endpoint in `Core/Settings.cs` to match:

```csharp
public const string DefaultApiBase = "https://remoter.example.com/remoter";
```

Rebuild (`dotnet publish`) and deploy.

### Step 4 — Verify

```bash
curl https://remoter.example.com/remoter/v1/health
# expect {"status":"ok","version":"1.0.0","protocolVersion":1,...}

# nginx access log should show paths like /remoter/v1/devices
```

## Option C — Linux with systemd

```ini
# /etc/systemd/system/remoter-signaling.service
[Unit]
Description=Remoter Signaling Server
After=network.target

[Service]
Type=simple
User=remoter
Group=remoter
WorkingDirectory=/opt/remoter/server
Environment=REMOTER_DB=/opt/remoter/server/remoter.db
Environment=REMOTER_HOST=127.0.0.1
Environment=REMOTER_PORT=8787
ExecStart=/opt/remoter/server/.venv/bin/python /opt/remoter/server/run.py
Restart=on-failure
RestartSec=5

# Hardening
NoNewPrivileges=yes
ProtectSystem=full
ProtectHome=yes
PrivateTmp=yes

[Install]
WantedBy=multi-user.target
```

```bash
sudo systemctl daemon-reload
sudo systemctl enable remoter-signaling
sudo systemctl start remoter-signaling
sudo journalctl -u remoter-signaling -f
```

## Database Backup

One file → easy to copy. Use SQLite's built-in `.backup` command to avoid
copying a WAL-mid-write database:

```bash
# Cron job (Linux):
sqlite3 /opt/remoter/server/remoter.db ".backup /var/backups/remoter-$(date +\%F).db"

# PowerShell (Windows):
& "C:\Python312\python.exe" -c "import sqlite3; sqlite3.connect('remoter.db').backup('remoter-backup.db')"
```

Keep **at least 7 daily snapshots**. The audit table is automatically
pruned after `audit_retention_days` (default 7), but devices/trusts/
sessions must be recoverable.

## Migration Between Instances

Since all state lives in `remoter.db`, migration is:

1. Stop the old server.
2. Copy `remoter.db` to the new host.
3. Start the new server.
4. Point nginx at the new port.

No data re-encoding, no schema transformation, no multi-step drain. This is
one benefit of keeping the storage layer so simple.

## Scaling

Remoter is intentionally single-instance. For deployments with more than
~1k concurrent WebSocket connections, the bottleneck will be the Python
`Hub` dict and the per-process limiter — **not** SQLite (WAL handles
thousands of readers fine).

When you need more capacity, the minimal change is:

1. Put a sticky-session load balancer before the servers.
2. Replace `SlidingWindowLimiter` with a Redis-backed implementation.
3. Replace `MessageIdCache` with a Redis-backed deduplicator.

Everything else can stay. The `Service` class is stateless except for the
limiter instance — so it drops in cleanly.

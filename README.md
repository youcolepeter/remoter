# Remoter

**极简远程控制栈** — Python 寻址服务 + .NET 8 WPF 桌面客户端，WebRTC P2P 直通、服务端只做控制面。

---

<p align="center">
  <a href="https://github.com/your-org/remoter/blob/main/LICENSE"><img src="https://img.shields.io/github/license/your-org/remoteroter" alt="MIT License"></a>
  <a href="https://github.com/your-org/remoter/actions/workflows/ci.yml"><img src="https://github.com/your-org/remoter/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <img src="https://img.shields.io/badge/python-3.11%2B-blue" alt="Python 3.11+">
  <img src="https://img.shields.io/badge/.NET-8.0-blueviolet" alt=".NET 8">
</p>

Remoter 的核心设计只有一句话：**服务端不中继媒体**。它只负责设备注册、9 位编号分配、配对码信任、会话票据和 WebSocket 信令转发 —— 所有画面、键鼠、剪贴板都通过 WebRTC 点对点直连，服务端永远不碰数据面。

## ✨ 特性

- 🎯 **9 位设备编号** — 好读好记，类似成熟远程工具的体验
- 🔐 **配对码 + 信任模型** — 6 位数字、5 分钟有效、5 次尝试、一次性消费，无需预先交换证书
- 🎟️ **一次性会话票据** — 发起方承担成本，接收方拿到票据后选择接受 / 拒绝
- 📡 **WebSocket 信令** — 信封校验、消息去重、时间戳窗口、身份绑定，服务端完全不理解 SDP 语义
- 🚦 **滑动窗口限流** — 按来源 IP + 操作维度、按设备 + 信令维度双重限速
- 📒 **只追加审计** — register / pair / ticket / trust / session 事件按时间和错误码落库
- 🪶 **极简** — 一个 SQLite 文件、零后台 worker、服务端总代码量 ~800 行 Python

## 📦 安装

**克隆仓库：**

```bash
git clone https://github.com/youcolepeter/remoter.git
cd remoter
```

**服务端依赖：**

```bash
cd server
python -m venv .venv && .venv\Scripts\Activate.ps1   # Windows
# source .venv/bin/activate                          # Linux / macOS
pip install -r requirements.txt
```

**客户端依赖（Windows）：**

```bash
cd client
dotnet restore
```

## 🚀 快速开始

**服务端 3 行跑起来：**

```bash
cd server && python run.py
# → listening on 127.0.0.1:8787, DB = remoter.db
```

**客户端 3 行跑起来：**

```bash
cd client && dotnet run
# → 主窗口出现，自动连接本机 127.0.0.1:8787
```

**跑测试：**

```bash
cd server && pip install pytest httpx && pytest -q
# → 48 passed
```

可选环境变量（服务端）：

| 变量 | 默认 | 说明 |
|------|------|------|
| `REMOTER_DB` | `remoter.db` | SQLite 文件路径 |
| `REMOTER_HOST` | `127.0.0.1` | 监听地址 |
| `REMOTER_PORT` | `8787` | 监听端口 |
| `REMOTER_LOG_LEVEL` | `info` | `debug` / `info` / `warning` / `error` |

## 📖 文档

| 文档 | 读者 |
|------|------|
| [docs/architecture.md](docs/architecture.md) | 贡献者 — 模块如何协作、数据流转 |
| [docs/protocol.md](docs/protocol.md) | 想写客户端的人 — 信封结构、消息类型、状态机、错误码 |
| [docs/deployment.md](docs/deployment.md) | 自托管 — nginx 反向代理、systemd、NSSM、备份迁移 |
| [docs/development.md](docs/development.md) | 新贡献者 — 环境搭建、代码导览、测试风格 |

## 🤝 贡献

欢迎 Issue 和 Pull Request！请先阅读 [CONTRIBUTING.md](./CONTRIBUTING.md) 了解开发流程、提交信息规范和 Code of Conduct。

报告安全漏洞请走 [SECURITY.md](./SECURITY.md) 里的私邮通道，**不要**开公开 issue。

## 📄 许可证

[MIT](./LICENSE) © 2026 Remoter Contributors

---

## 项目结构速览

```
remoter/
├── server/              # Python 3.11+ / FastAPI + SQLite
│   ├── remoter_server/  # app · config · db · service · signaling · hub · security · errors · schemas · deps · routers/
│   ├── tests/           # 48 pytest 用例
│   ├── requirements.txt
│   └── run.py
├── client/              # .NET 8 / WPF
│   ├── Core/            # 纯逻辑层（Engine, Api, WsClient, Signal, Link, State …）
│   └── Native/          # P/Invoke（Capture, Inject, Clipboard, Cursor）
├── docs/                # 架构 · 协议 · 部署 · 开发
└── .github/workflows/ci.yml   # 双矩阵 Python 3.11/3.12 × Win/Ubuntu + .NET 8 + ruff
```

## 系统架构

```
┌──────────────┐    HTTP + WSS     ┌───────────────────────────────┐
│  Client A    │ ───────────────▶ │   Signaling Server (FastAPI)   │
│  (Windows)   │ ◀─────────────── │   127.0.0.1:8787                │
│  .NET 8/WPF  │                   │   SQLite (remoter.db)          │
└──────┬───────┘                   └───────────────────────────────┘
       │                                    ▲
       │ WebRTC DTLS-SRTP                  │ WSS (forward envelope)
       │                                    │
       ▼                            ┌───────┴───────┐
┌──────────────┐                    │  Client B     │
│  Peer A      │ ◀───────────────── │  (Windows)    │
└──────────────┘                    └───────────────┘
```

服务端只做"控制平面" — 谁在线、谁信任谁、哪个会话被允许、信封往哪投。画面、键鼠、剪贴板走 WebRTC 点对点，**服务端永远碰不到数据面**。

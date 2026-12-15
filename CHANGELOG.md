# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.0] - 2026-12-15

### Added

- 中间寻址服务（Python / FastAPI + SQLite）
  - 设备注册与 9 位编号分配
  - 心跳保活与在线状态
  - 6 位配对码 + 双向信任
  - 会话票据（一次性）+ 会话生命周期管理
  - WebSocket 信令转发（纯控制面，不中继媒体）
  - 消息去重、时间戳校验、滑动窗口限流
  - 审计日志（设备 / 配对 / 会话 / 信令元数据）
- 桌面客户端（.NET 8 / WPF）
  - 编号生成、寻址、配对
  - 会话发起 / 接受 / 拒绝 / 关闭
  - WebRTC DataChannel 信令通道
  - 画面采集、输入注入、剪贴板同步
  - 会话窗口全屏 / 画质设置
- 48 条服务端 pytest 用例全部通过
- 完整协议说明、部署指南、开发指南

### Security

- 设备凭据使用 SHA-256 摘要存储，不回传原文
- 配对码一次性使用，5 分钟过期、5 次尝试上限
- 会话票据一次性，仅返回一次，过期自动作废
- 信令发送方身份必须与连接身份一致
- 所有跨源通信由 Bearer Token / 配对密钥保护

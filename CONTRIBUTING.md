# Contributing

Thanks for your interest in improving Remoter! This document describes the
workflow we follow and the standards we expect from contributions.

## Code of Conduct

Please be respectful. The project is maintained by volunteers and your
contributions make a difference. Harassment, discrimination, or personal
attacks will not be tolerated.

## Reporting Issues

Before opening a new issue, please check the existing issues to avoid
duplicates. When reporting a bug, include:

- Your operating system and version
- Server Python version and client .NET version
- Clear reproduction steps
- Expected behavior vs. actual behavior
- Relevant logs (sanitize credentials and IPs)

## Pull Requests

1. Fork the repository and create a branch from `main`.
2. Make focused changes — one feature or bug fix per PR.
3. Add or update tests for your changes.
4. Run the full test suite locally before pushing.
5. Describe **what** you changed and **why** in the PR description.
6. One approval from a maintainer is required before merge.

## Development Setup

```bash
# Server
cd server
python -m venv .venv
.venv\Scripts\activate          # Windows
pip install -r requirements.txt
pip install pytest httpx
python run.py                    # start server on 127.0.0.1:8787
pytest -q                        # run tests

# Client
cd client
dotnet restore
dotnet run                       # debug build
dotnet publish -c Release -r win-x64 --self-contained false
```

## Coding Style

- **Python**: Follow PEP 8. Imports grouped as stdlib → third-party → local.
  Type hints are required for public APIs. Docstrings in Chinese match the
  existing style (the project was originally written in Chinese; English
  contributions are welcome).
- **C# / WPF**: Follow Microsoft C# coding conventions. Use `camelCase` for
  private fields, `PascalCase` for types and members. `Core/` contains pure
  logic; `Native/` contains P/Invoke wrappers. UI code belongs in the
  `.xaml` + `.xaml.cs` pair.

## Commit Messages

Use the Conventional Commits style:

```
feat(server): add endpoint for session audit history
fix(client): retry WebSocket reconnect after 429
docs: clarify ticket TTL in protocol reference
test(server): cover peer-offline edge case
```

## License

By contributing, you agree that your contributions will be licensed under
the project's [MIT License](./LICENSE).

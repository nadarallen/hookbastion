# hookbastion

SSRF-safe, signed, retrying webhook delivery service on ASP.NET Core 10 and PostgreSQL.

**Status:** M0: skeleton only, nothing is delivered yet.

## Requirements

- .NET SDK 10.0.405+
- Docker (for later milestones)

## Commands

- Build: `dotnet build -warnaserror`
- Test: `dotnet test`
- Run: `dotnet run --project src/HookBastion.Web`

## Demo

Copy `.env.example` to `.env`, set `POSTGRES_PASSWORD` (for example with `openssl rand -hex 24`), then start the stack and run the demo script:

```sh
docker compose up -d --build --wait
bash scripts/demo.sh
```

## Configuration

- `DataProtection__KeysPath`: required outside Development. All instances that share a database must share this folder; an instance that cannot decrypt an endpoint's secret keeps claiming its deliveries, and each lease runs out until the attempts are used up.

## Documentation

- [Architecture](docs/ARCHITECTURE.md)
- [Implementation Plan](docs/plans/IMPLEMENTATION_PLAN.md)
- [Architecture Decision Records](docs/decisions)

## License

MIT

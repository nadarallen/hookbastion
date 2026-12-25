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

## Documentation

- [Architecture](docs/ARCHITECTURE.md)
- [Implementation Plan](docs/plans/IMPLEMENTATION_PLAN.md)
- [Architecture Decision Records](docs/decisions)

## License

MIT

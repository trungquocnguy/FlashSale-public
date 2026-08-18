# FlashSale — Distributed Flash Sale System

> Portfolio showcase of a production-grade flash sale backend. Focus: correctness under concurrency.

## Overview

Handles flash sale purchase requests under high concurrency with guarantees:

- **Zero oversell** — Redis Lua atomic sharded stock, verified under 1,000 VU
- **Idempotency** — Redis `SET NX` + DB `UNIQUE` constraint
- **Async processing** — RabbitMQ + MassTransit (retry, DLQ, graceful shutdown)
- **Real-time updates** — SSE with Redis Pub/Sub fan-out
- **Compensation** — payment window + SAGA rollback
- **Multi-instance** — 3 API + 2 Worker behind NGINX + PgBouncer

## Architecture

```
Client → NGINX :8080 → 3× API ─┐
                               ├→ RabbitMQ → 2× Worker ─┐
                   1× SSE ─────┘                         ├→ PgBouncer → Postgres
                   1× Payment                             └→ Redis
                                     Prometheus → Grafana, Jaeger
```

## Tech Stack

- .NET 8, ASP.NET Core Minimal API, EF Core
- PostgreSQL 16, Redis 7, RabbitMQ 3.13
- MassTransit, StackExchange.Redis, OpenTelemetry, Serilog
- xUnit + Testcontainers, k6

## Quick Start

```bash
# Infra
docker compose up -d

# Migrate
dotnet ef database update -p src/FlashSale.Infrastructure -s src/FlashSale.Api

# Run
dotnet run --project src/FlashSale.Api      # :5000
dotnet run --project src/FlashSale.Worker
```

Multi-instance behind NGINX (mirrors production layout):

```bash
docker compose -f docker-compose.yml -f docker-compose.app.yml \
  up -d --build --scale api=3 --scale worker=2 --scale sse=2
curl http://localhost:8080/health/ready
# Grafana :3001  Prometheus :9090  Jaeger :16686
```

## Tests

```bash
dotnet test tests/FlashSale.UnitTests
dotnet test tests/FlashSale.IntegrationTests   # needs Docker (Testcontainers)
dotnet test                                    # all — 176 tests
```

Key suites:

- `ConcurrencyTests` — 50 concurrent, stock=10 → exactly 10 orders
- `SseFlowTests`, `ThrottlingTests`, `PaymentSagaTests`, `RedeliveryTests`

## Key Endpoints

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| POST | `/api/campaigns/{id}/activate` | Admin | Activate + init sharded stock |
| POST | `/api/campaigns/{id}/queue` | User | Enqueue purchase |
| GET | `/sse/queue/{campaignId}?token={queueToken}` | queueToken | SSE stream |
| GET | `/health/ready` | — | Readiness |
| GET | `/health/live` | — | Liveness |

## Load Test (k6)

```bash
# 100 VU smoke — stays under per-IP limit
CAMPAIGN_ID=<uuid> k6 run loadtest/scripts/load.js

# After any run, verify zero oversell
docker compose exec -T postgres psql -U flashsale -d flashsale \
  -f loadtest/sql/verify_no_oversell.sql
```

## Interview Demo (2 min)

```bash
docker compose -f docker-compose.yml -f docker-compose.app.yml \
  up -d --build --scale api=3 --scale worker=2 --scale sse=2
# 1) Health — curl /health/ready
# 2) Round-robin — docker logs flashsale-nginx | grep upstream
# 3) SSE — curl -N /sse/queue/{id}?token=...
# 4) Trace — open Jaeger http://localhost:16686 → 28 spans
```

## Notes

- Private design docs and ADRs are intentionally not published.
- Secrets in compose (`Jwt:Secret`, DB passwords) are dev-only placeholders — replace in production via env/Secrets manager.

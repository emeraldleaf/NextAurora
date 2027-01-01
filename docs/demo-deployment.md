# Demo Deployment — CatalogService (legacy single-service demo)

> **Superseded.** The full saga — all five services plus the storefront — is deployed on the shared VPS behind Caddy; see [deployed-demo.md](deployed-demo.md). This document covers the older Catalog-only demo, kept because the DemoMode/ForwardedHeaders machinery it documents is still in the code.

One-time setup to get [CatalogService](../CatalogService/) running on a public URL with the Scalar UI exposed for a public demo.

For a narrative walkthrough of the actual deploy session (what we did, why we made each call, dead ends along the way), see [demo-deployment-story.md](demo-deployment-story.md). This doc is the *recipe*; that one is the *story*.

The recipe below deploys it to [Fly.io](#flyio-path): ~15 min to set up, ~$0-$5/mo. The image comes from `Dockerfile.catalog` and runs with `DemoMode=true` against a managed Postgres, at a public HTTPS URL like `https://xxx.fly.dev/scalar/v1`.

An AWS App Runner path was documented here too. It never deployed anything, and App Runner has been [closed to new customers](https://docs.aws.amazon.com/apprunner/latest/dg/apprunner-availability-change.html) since April 30, 2026, so the path and its workflow were removed ([#67](https://github.com/emeraldleaf/NextAurora/issues/67)).

> **Security note**: the demo deploys with `DemoMode=true`, which surfaces OpenAPI + Scalar in a non-Development environment. That's a deliberate relaxation for the demo — production keeps OpenAPI hidden because the spec is reconnaissance gold. See [project-decisions.md "Why Scalar over Swagger UI"](project-decisions.md#why-scalar-over-swagger-ui).

## Backward compatibility — what this does NOT change

The demo scaffolding is fully additive. Local Aspire development, the test suite, and a hypothetical future production deploy all behave identically to before when `DemoMode` is not set:

| Surface | When `DemoMode` is absent | Why |
|---|---|---|
| `dotnet run --project NextAurora.AppHost` (local Aspire) | Unchanged | Every `DemoMode` branch in [Program.cs](../CatalogService/Program.cs) is skipped — each is gated on `DemoMode` alone or `IsDevelopment() \|\| DemoMode`, so an unset flag changes nothing. |
| Redis registration | Unchanged | Aspire's `WithReference(cache)` sets `ConnectionStrings__cache`, so the new conditional still registers `AddStackExchangeRedisCache`. Skipping only triggers when no `cache` conn string is wired at all. |
| `dotnet build` | Unchanged | Zero new warnings under `TreatWarningsAsErrors`. |
| Integration tests | Unchanged | Testcontainers provides Redis via the same `ConnectionStrings__cache` path. |
| Existing CI workflows ([ci.yml](../.github/workflows/ci.yml), [codeql.yml](../.github/workflows/codeql.yml)) | Unchanged | The Fly deploy workflow is `workflow_dispatch` only — it never fires on push or PR. |
| Production posture (if/when we deploy real prod) | Unchanged | `DemoMode` defaults to `false`. OpenAPI + Scalar stay hidden. HTTPS redirection stays on. Migrate-on-startup stays off. |

**Watch-out**: if you ever export `ConnectionStrings__catalog-db=<remote-endpoint>` in your local shell, a bare `dotnet run --project CatalogService` would try to talk to the remote DB. This is self-inflicted-only — `dotnet run --project NextAurora.AppHost` overrides connection strings before child processes inherit them, so Aspire-driven local runs are immune.

The [Dockerfile.catalog](../Dockerfile.catalog) and [.dockerignore](../.dockerignore) at the repo root are pure opt-in — Aspire runs the .NET services as `dotnet` processes (only infra deps like Postgres/SQL/Redis/Keycloak/RabbitMQ run in containers), so nothing in the local workflow invokes `docker build`.

## What gets deployed

- **CatalogService** as a single replica, scale-to-zero when idle
- **Managed Postgres** for product/stock data (Fly Postgres)
- **No Redis** — HybridCache degrades to L1-only (in-process MemoryCache). Real prod would add a managed Redis for L2.
- **No RabbitMQ / no other services** — single-service demo. Cross-service choreography (Order → Payment → Shipping saga) doesn't fit a free-tier budget; flag this as a "would need RabbitMQ + ≥2 services" caveat when walking through the deployment.

---

# Fly.io path

```
You ──[fly deploy]──> Fly remote builder
                            │
                            │ builds Dockerfile.catalog
                            ▼
                       Fly registry
                            │
                            │ rolls Machine to new revision
                            ▼
                    Fly Machine (catalog-api-demo)
                            │  ┌─ env: DemoMode=true
                            │  └─ secret: CATALOG_DB_CONNECTION_STRING
                            ▼
                    Fly Postgres (catalog-demo-db)
```

## 1. Install flyctl + sign up

```bash
brew install flyctl
fly auth signup       # opens browser → create account, add payment method
                      # (or `fly auth login` if you already have one)
```

Fly requires a payment method but the hobby tier costs ~$0 if the app sleeps when idle (which our `auto_stop_machines = "stop"` config enables).

## 2. Create the app (without deploying)

From the repo root:

```bash
fly launch --copy-config --no-deploy --name catalog-api-demo --region lax
```

- `--copy-config` uses the existing [fly.toml](../fly.toml) (don't let it overwrite)
- `--no-deploy` skips the first deploy (we don't have a Postgres yet)
- `--region lax` picks Los Angeles — it must match `primary_region` in [fly.toml](../fly.toml). Other options: `ord` (Chicago), `iad` (Ashburn), `lhr` (London), `fra` (Frankfurt)

If it asks "Would you like to copy its configuration to the new app?" → **yes**.
If it asks about a Postgres or Redis cluster → **no** (we create the Postgres separately).

## 3. Provision Postgres

```bash
fly postgres create \
  --name catalog-demo-db \
  --region lax \
  --vm-size shared-cpu-1x \
  --volume-size 1 \
  --initial-cluster-size 1
```

Confirm the prompts. When done, Fly prints connection info — **copy the password immediately**; you can't retrieve it later.

## 4. Wire the connection string as a secret

Fly Postgres exposes itself on Fly's internal network. The hostname format is `<pg-app-name>.flycast` reachable only from other Fly apps in the same org.

```bash
fly secrets set \
  "CATALOG_DB_CONNECTION_STRING=Host=catalog-demo-db.flycast;Port=5432;Database=catalog;Username=postgres;Password=<paste-password-here>;SSL Mode=Disable" \
  -a catalog-api-demo
```

Why not `ConnectionStrings__catalog-db`? Fly rejects hyphens in secret names, so a `DemoMode`-gated bridge in [Program.cs](../CatalogService/Program.cs) copies `CATALOG_DB_CONNECTION_STRING` into the `ConnectionStrings:catalog-db` slot; `SSL Mode=Disable` is required because flycast is a private overlay that doesn't speak SSL (see [demo-deployment-story.md](demo-deployment-story.md), step 7).

The database `catalog` is auto-created by EF Core migrations on first boot (because `DemoMode=true` runs `MigrateDatabaseAsync<CatalogDbContext>()` at startup). Note: the default Fly Postgres user is `postgres`, not the role we'd use in real prod.

## 5. First deploy

```bash
fly deploy --remote-only -a catalog-api-demo --config fly.toml
```

`--remote-only` builds the Docker image on Fly's builder instead of locally — sidesteps any local Docker issues. Takes ~3-5 min for the first build (subsequent builds reuse layer cache).

When done, Fly prints the public URL: `https://catalog-api-demo.fly.dev`.

## 6. Verify

```bash
URL=https://catalog-api-demo.fly.dev
curl -sS $URL/health                  # → "Healthy"
curl -sS $URL/api/v1/products         # → JSON product list (empty initially)
open $URL/scalar/v1                   # → Scalar interactive API UI
```

If `/scalar/v1` returns 404, the `DemoMode` env var didn't get baked in — check `fly config show -a catalog-api-demo`.

## 7. (Optional) Wire up the GitHub Actions workflow

For one-click subsequent deploys instead of needing `flyctl` locally:

```bash
fly tokens create deploy -a catalog-api-demo   # prints a token starting with FlyV1
```

GitHub: **Settings → Secrets and variables → Actions → New repository secret**
- Name: `FLY_API_TOKEN`
- Value: the token from above

Future deploys: **Actions → DEPLOY_CATALOG_DEMO_FLY → Run workflow**. See [.github/workflows/deploy-catalog-demo-fly.yml](../.github/workflows/deploy-catalog-demo-fly.yml).

## Tear-down

```bash
fly apps destroy catalog-api-demo
fly apps destroy catalog-demo-db
```

The `FLY_API_TOKEN` secret in GitHub can stay (it's app-scoped; destroying the app invalidates it).

---

## What this deployment demonstrates

Useful when walking someone through the deployment, or as a refresher when you come back to this later.

- **"Cheap single-service demo — the full multi-service plan in [full-saga-deployment-plan.md](full-saga-deployment-plan.md) runs the saga over RabbitMQ (same broker as local dev and CI), but that's a multi-service deployment that doesn't fit a free-tier budget."**
- **"Scalar exposed via a `DemoMode` flag — normally dev-only in `Program.cs` because OpenAPI specs are reconnaissance gold. The flag default is off, so production posture is unchanged."**
- **"HybridCache degrades to L1-only (in-process MemoryCache) when no `cache` connection string is set — registration is conditional. Real prod would add a managed Redis for L2 and pick up the same code path."**
- **"Same `Dockerfile.catalog` runs on Fly.io and on the VPS ([publish-images.yml](../.github/workflows/publish-images.yml)) — the only thing that varies is the orchestration layer, which is exactly the abstraction containers buy you."**

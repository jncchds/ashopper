# ashopper

<!-- dockerhub:github-link -->

Track what a **set of loosely specified things** costs over time, so you know when it's a good moment to buy.

You don't track a product. You track a requirement, like "any 2×16 GB DDR5 kit with CL ≤ 30" or "any AM5 motherboard with Wi-Fi". ashopper finds every product that matches, takes the cheapest in-stock offer each day, and charts the total for the whole list. It works for a PC build, or for furnishing a flat ("any No Frost fridge ≥ 300 l").

- Limit a list to the shops you care about, and add your personal discount per shop.
- Poland first. Markets are data, so Ukraine or any other country means adding a row plus a price source.

| Light | Dark |
|---|---|
| ![List page, light](docs/screenshots/list-light.png) | ![List page, dark](docs/screenshots/list-dark.png) |

More screens are in [docs/screenshots](docs/screenshots): the lists overview, the item editor and the phone layout. The UI follows the same design language as the sibling apps (abook, nopds…); see [docs/research/sibling-ui-design.md](docs/research/sibling-ui-design.md).

## Stack

| Part | Tech |
|---|---|
| API | .NET 10 minimal APIs, EF Core 10, ASP.NET Core Identity, JWT access tokens and rotating refresh tokens |
| Collector | .NET console app, run on a schedule; pluggable `IPriceSource` per market |
| UI | React 19 + TypeScript + Vite, Tailwind v4, TanStack Query, React Router, Recharts, i18next (en/pl/uk), lucide icons, typed client generated from OpenAPI |
| Data | PostgreSQL 17 (Docker) |
| Hosting | Azure Container Apps (UI nginx app, internal API app, collector and migrate jobs), images on GHCR, Bicep |

See [docs/architecture.md](docs/architecture.md) for the design and how it scales.

## Run from Docker Hub

One image, [`jncchds/ashopper`](https://hub.docker.com/r/jncchds/ashopper), for amd64 and arm64. It serves the UI and the API,
migrates the database and collects prices; all it needs is PostgreSQL:

```bash
curl -O https://raw.githubusercontent.com/jncchds/ashopper/main/docker-compose.hub.yml
printf 'DB_PASSWORD=%s\nJWT_SIGNING_KEY=%s\n' "$(openssl rand -hex 24)" "$(openssl rand -base64 48 | tr -d '\n')" > .env
docker compose -f docker-compose.hub.yml up -d        # http://localhost:8080
```

The first price sweep starts right away and takes up to two hours; products show up category by category.

## Run locally

Prerequisites: .NET 10 SDK, Node 22, Docker.

**Option A: everything in containers.** Open http://localhost:8080 afterwards.

```bash
docker compose --profile app up -d --build                    # postgres + the app
docker compose logs -f app                                    # watch real prices arrive
DEMO_PRICES=true docker compose --profile app up -d           # optional: adds made-up products with 180 days of history
```

**Option B: database in Docker, code from your IDE.** Best for development.

```bash
docker compose up -d postgres
dotnet run --project backend/src/Ashopper.Collector -- migrate
dotnet run --project backend/src/Ashopper.Collector -- collect --backfill-days 180   # fake source: 180 days of history
dotnet run --project backend/src/Ashopper.Api                                         # http://localhost:5080
cd frontend && npm install && npm run dev                                             # http://localhost:5173
```

Register any email and password. Emails (confirmation, password reset) are written to the API log in dev.

## Tests

```bash
dotnet test backend/Ashopper.slnx      # unit tests + integration tests (needs Docker: PostgreSQL via Testcontainers)
cd frontend && npm test                # vitest
```

## Working on the API contract

The API writes `backend/src/Ashopper.Api/openapi/ashopper.json` on every build. The UI's types are generated from it:

```bash
dotnet build backend/src/Ashopper.Api
cd frontend && npm run gen:api         # → src/api/schema.d.ts
```

CI fails if either generated file is out of date.

## Database migrations

```bash
dotnet ef migrations add <Name> -p backend/src/Ashopper.Infrastructure -s backend/src/Ashopper.Api -o Persistence/Migrations
```

Migrations are applied by `Ashopper.Collector migrate`: on Azure as a one-off job per deploy, locally by the `migrate` compose service. In Development the API also migrates on startup.

## Releases

On every push to `main`, `docker-publish.yml` runs the tests, pushes the image, and fills in the Docker Hub page from this
README. The three jobs are independent: failing tests don't hold back the image, so merge only with a green CI. To release a new version, raise `VERSION`. It needs the repository secrets `DOCKERHUB_USERNAME` and
`DOCKERHUB_TOKEN` (scope "Read, Write, Delete").

## Deploy to Azure (free tier)

> **Not usable right now.** The app moved to PostgreSQL, while `infra/` still creates an Azure SQL database. See the
> follow-ups in [docs/plans/04-category-sweep.md](docs/plans/04-category-sweep.md).

The free offers used:
- **Container Apps:** a free monthly grant (180k vCPU-seconds, 2M requests), and every app scales to zero.
- **Azure SQL Database:** a free offer (100k vCore-seconds and 32 GB per month, auto-pauses, `AutoPause` when exhausted, so it never bills).
- **Log Analytics:** capped at about 5 GB per month.

### 1. Azure side, one time

```bash
az group create -n ashopper -l westeurope
# OIDC identity for GitHub Actions: no stored Azure credentials
az ad app create --display-name ashopper-gh        # note appId
az ad sp create --id <appId>
az role assignment create --assignee <appId> --role Contributor --scope /subscriptions/<sub>/resourceGroups/ashopper
az ad app federated-credential create --id <appId> --parameters '{"name":"gh-main","issuer":"https://token.actions.githubusercontent.com","subject":"repo:<owner>/ashopper:environment:production","audiences":["api://AzureADTokenExchange"]}'
```

### 2. GitHub side, environment `production`

- **Variables:**
  - `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`, `AZURE_RESOURCE_GROUP`
  - optional: `APP_PREFIX` (default `ashopper`)
  - `GHCR_USERNAME`, only if the packages stay private
- **Secrets:**
  - `SQL_ADMIN_PASSWORD`
  - `JWT_SIGNING_KEY`: generate with `openssl rand -base64 48`
  - `GHCR_TOKEN`: a PAT with `read:packages`, only if the packages are private. Alternatively, make the three packages public.

### 3. First rollout

1. Run **Deploy API + collector** and **Deploy UI** by hand (Actions tab). They build and push the images. Their Azure steps fail the first time because the infrastructure doesn't exist yet.
2. Run **Deploy infrastructure**. It prints `uiUrl`.
3. Re-run **Deploy API + collector**. This runs the migrate job, then rolls out the API.

Both app deploys are manual for now. To deploy on every push to `main`, uncomment the `push` trigger in `deploy-api.yml` and `deploy-ui.yml`; each then deploys only when its side changed: `backend/**` or `frontend/**`.

## Price sources

- **Shop category pages (PL):** CPUs, motherboards, RAM, GPUs, SSDs and PSUs from Morele and MediaMarkt once a day, and from
  x-kom a few pages a day (it blocks faster readers), so an x-kom price can be up to three weeks old. On in Docker Compose, off elsewhere (`Sources:Listings:Enabled`).
- **Fake:** deterministic, with realistic waves and sales weeks, for PL and UA. For development and demos.

Others need API access:

- **Ceneo (PL):** Partner Program API, only for members of the Ceneo affiliate program. Apply first.
- **Allegro (PL):** `GET /offers/listing` requires a verified application.
- **Hotline.ua / ek.ua (UA):** no public API. It's either a partnership or scraping, so check their terms.

How to add one: [docs/architecture.md#adding-a-price-source](docs/architecture.md#adding-a-price-source).

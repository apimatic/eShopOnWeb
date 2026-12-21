# Maxio subscription billing (PublicApi)

An additive subscription capability beside the existing catalog → basket → order flow.
Maxio Advanced Billing is the system of record; `src/PublicApi` owns the HTTP surface.

## Endpoints (JWT bearer required)

| Route | Behavior |
| --- | --- |
| `GET /api/subscription-plans` | Plans from the configured Maxio product family (handle, name, price, interval); `truncated` is true if the 5-page cap was hit. |
| `POST /api/subscriptions` | Body `{ "planHandle": "…" }`. Ensures a Maxio customer for the token's user, enrolls them, returns id/plan/price/state/next billing date. Repeat posts return the same subscription. |
| `GET /api/my-subscriptions` | The caller's subscriptions, refreshed from Maxio; `stale: true` when only the local claim could be read. |

The user key comes from the token (`nameid`/`sub`/`unique_name`/`name`), resolved to the
Identity user id when possible. No user id or Maxio reference is accepted from request input.

## Configuration

Bind from the `Maxio:` section with exactly these keys: `Maxio:ApiKey`, `Maxio:Subdomain`,
`Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl` (used verbatim when set).

At startup the host maps these environment variables into that section:
`MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY`, optional
`MAXIO_BASE_URL`; `MAXIO_ENVIRONMENT` selects the SDK's US/EU server environment.
Missing or blank required values stop startup with a message naming the keys (never values).
Credentials were also loaded into .NET user-secrets for local development from those
environment variables — secret values are never stored in this repository.

Rotation takes effect on process restart: the SDK client and its options are a singleton.
The SDK request-body logger is off and its `LoggerFactory` is assigned by DI; PII body keys
are deny-listed. Writes use `MaxRetries = 0`; ambiguous outcomes are settled by reading back
by the reference the app sent. Claims use deterministic primary keys in `CatalogContext`,
so a double-click cannot reach Maxio twice.

The SDK is a project reference into the installed `maxio-advanced-billing` plugin
(`sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`). It is generated for the
plugin, not published on NuGet; on another machine or in CI, install the plugin and re-point
that path. SQL deployments need the `AddSubscriptionClaims` migration (already scaffolded).

## Verify locally

1. Trust the dev certificate once: `dotnet dev-certs https --check --trust`
   (if it reports untrusted: `dotnet dev-certs https --trust`).
2. Build: `dotnet build eShopOnWeb.sln` (the pinned 8.0 SDK rolls forward to the installed SDK).
3. Run tests: `dotnet test tests/PublicApiIntegrationTests/PublicApiIntegrationTests.csproj --filter FullyQualifiedName~SubscriptionServiceTests`.
4. Start the API from the repo root, using ports inside `APP_PORT_BLOCK_BASE..+APP_PORT_BLOCK_SIZE-1`
   (the shipped launch profile uses 52623/52624), with in-memory storage:
   `UseOnlyInMemoryDatabase=true ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/PublicApi/PublicApi.csproj --urls "https://localhost:52623;http://localhost:52624"`
5. Get a bearer token from the PublicApi (cookie auth on the Web host does not work here):
   `curl -k -X POST https://localhost:52623/api/authenticate -H "Content-Type: application/json" -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}'`
6. Use the returned token in `Authorization: Bearer <token>` for:
   `GET /api/subscription-plans`, then `POST /api/subscriptions` with
   `{"planHandle":"eshop-pro"}`, twice rapidly, then `GET /api/my-subscriptions`.
   Both POSTs must report the same subscription id and the account must list exactly one.
7. Stop the instance before starting another, by PID resolved from the port you own
   (e.g. `Get-NetTCPConnection -LocalPort 52623 -State Listen` → `Stop-Process -Id <pid>`).

In-memory storage loses claims on restart (and Maxio remains the record); use SQL Server
plus the migration to keep the local mapping across restarts.

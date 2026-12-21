# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

An additive capability alongside the one-time Catalog → Basket → Order flow. All three endpoints
require a JWT bearer token from `POST /api/authenticate`:

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans in the configured Maxio product family. `truncated` is true if the page cap was hit. |
| `POST /api/subscriptions` | Body `{ "planHandle": "<handle from the plans endpoint>" }`. Ensures a Maxio customer for the token's user, subscribes them, and returns plan/price/state/next billing date. Repeating the request is idempotent. |
| `GET /api/my-subscriptions` | Subscriptions belonging to the token's user. |

### Configuration

Settings bind only from the `Maxio:` section; no values live in this repository:

| Key | Source |
| --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` → .NET user-secrets |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` → .NET user-secrets |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` → .NET user-secrets |
| `Maxio:BaseUrl` | Optional; when set, used verbatim instead of deriving the URL from the subdomain |

Missing or blank ApiKey / Subdomain / ProductFamilyHandle stops the host at startup. The Maxio SDK
is a project reference to the plugin-shipped source (`sdk/dotnet/`); a machine without that plugin
must re-point the reference.

### Local run

```bash
dotnet user-secrets set --project src/PublicApi/PublicApi.csproj "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi/PublicApi.csproj "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi/PublicApi.csproj "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"

DOTNET_ROLL_FORWARD=Major ASPNETCORE_ENVIRONMENT=Development \
UseOnlyInMemoryDatabase=true \
ASPNETCORE_URLS="https://localhost:52343;http://localhost:52344" \
dotnet run --project src/PublicApi/PublicApi.csproj --no-launch-profile
```

The in-memory database keeps claim rows for one process lifetime only; cross-restart idempotency is
settled against Maxio by looking up the deterministic subscription reference before each create.

# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the
system of record: nothing about billing is stored locally.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans offered (the products of the configured Maxio product family) |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe the caller (201 created, 200 if the caller already has a live subscription to that plan) |
| `GET /api/my-subscriptions` | The caller's subscriptions, live first |
| `POST /api/subscriptions/{subscriptionId}/switch` `{ "planHandle": "..." }` | Move one of the caller's subscriptions to another plan |
| `POST /api/subscriptions/{subscriptionId}/cancel` | Cancel one of the caller's subscriptions immediately |

All endpoints need a JWT from `POST /api/authenticate`. The caller's identity comes from the token. Every write
is idempotent, so repeating a request returns the current state (`"changed": false`) and never creates a duplicate.
Failures return `{ StatusCode, Message, Kind, Details }`: 400 invalid plan, 404 not your subscription, 409 state
conflict, 422 refused by Maxio (with Maxio's reasons in `Details`), 502 Maxio unavailable, 503 outcome unknown,
504 timeout.

### Configuration (`Maxio:` section)

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Maxio API key. **Secret**: use user-secrets, environment variables or a secret store. Never use appsettings. |
| `Maxio:Subdomain` | yes, unless `BaseUrl` is set | Maxio site subdomain |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | no | If set, used as the API base address instead of the one derived from the subdomain |
| `Maxio:Environment` | no | `US` (default) or `EU` |
| `Maxio:DefaultPlanHandle` | no | Plan used by `POST /api/subscriptions` when the body names none |
| `Maxio:AttemptTimeoutSeconds` / `CallBudgetSeconds` / `CatalogCacheSeconds` | no | 10 / 30 / 60 |

The host refuses to start when a required key is missing. For local development, load the keys into user-secrets
from the environment:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
dotnet user-secrets set "Maxio:Environment" "$MAXIO_ENVIRONMENT"
```

The Maxio .NET SDK is referenced as a project inside the locally installed `maxio` Claude Code plugin
(`PublicApi.csproj`). A machine without the plugin at that path, CI included, must install it or re-point the
`ProjectReference`.

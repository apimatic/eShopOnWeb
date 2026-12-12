# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow, with Maxio Advanced Billing as
the system of record. Nothing about subscriptions is stored locally. All three endpoints need a JWT from
`POST /api/authenticate`, and the caller's identity comes from the token.

| Endpoint | What it does |
| --- | --- |
| `GET /api/subscription-plans` | Non-archived products of the configured product family that don't need card capture. `isComplete=false` means the list was cut short. |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Makes sure a Maxio customer exists for the user, then subscribes them. Returns `201` when created, and `200` with the same subscription on any repeat, double-click or retry. Idempotent per (user, plan). |
| `GET /api/my-subscriptions` | The caller's subscriptions as Maxio holds them: plan, price, state, next billing date. |

**Configuration** (section `Maxio:`; the host refuses to start when a required key is missing):

| Key | Source | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY`, user-secrets, or `Maxio__ApiKey` | required, secret |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | required unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | required |
| `Maxio:BaseUrl` | optional | used verbatim instead of the subdomain-derived URL |
| `Maxio:Environment` | `MAXIO_ENVIRONMENT` (optional) | `US` (default) or `EU` |
| `Maxio:RequestBudgetSeconds` / `AttemptTimeoutSeconds` / `PlanCacheSeconds` | optional | 30 / 10 / 60 |

Never put the values in `appsettings*.json`. For local development, use user-secrets:

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
```

The Maxio SDK isn't on NuGet: it ships as source inside the `maxio` Claude Code plugin. `PublicApi.csproj` references
it through the `MaxioSdkProject` MSBuild property, which you can override with `-p:MaxioSdkProject=<path to MaxioAdvancedBilling.csproj>`.

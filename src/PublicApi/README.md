# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the
system of record: nothing about a shopper's subscriptions is stored locally.

| Endpoint | Auth | Purpose |
| --- | --- | --- |
| `GET /api/subscription-plans` | JWT | Plans (products) of the configured product family. `truncated: true` means the catalog could not be read to its end. |
| `POST /api/subscriptions` `{ "planHandle": "…" }` | JWT | Subscribes the token's user. Idempotent per (user, plan): `201` when this call created it, `200` with the same subscription for any repeat, concurrent duplicate or retry after a dropped connection. |
| `GET /api/my-subscriptions` | JWT | The token's user's subscriptions (plan, price, state, next billing date). |

Errors: `400` unknown plan, `422` refused by Maxio (with its message), `503` Maxio unavailable or the outcome could not be confirmed (repeating the same request is safe), `502` integration misconfigured.

### Configuration (`Maxio:` section)

| Key | Required | Fed by environment variable |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | `MAXIO_API_KEY` |
| `Maxio:Subdomain` | yes, unless `Maxio:BaseUrl` is set | `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | yes | `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | no — used verbatim as the API base address when set | `MAXIO_BASE_URL` |
| `Maxio:Environment` | no — `US` (default) or `EU` hosting | `MAXIO_ENVIRONMENT` |

`Maxio:AttemptTimeoutSeconds` (15), `Maxio:ReadBudgetSeconds` (20), `Maxio:WriteBudgetSeconds` (30) and
`Maxio:PlanCatalogMaxPages` (5) are optional tuning keys. The host refuses to start when a required key is
missing. Keep secrets out of the repository — for local development use user-secrets:

```bash
dotnet user-secrets set "Maxio:ApiKey" "<api key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<site subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<product family handle>" --project src/PublicApi
```

The `MAXIO_*` environment variables are mapped onto these keys at the lowest precedence, so user-secrets,
appsettings and `Maxio__*` variables override them.

### Building

The Maxio .NET SDK ships as source inside the `maxio` Claude Code plugin rather than on NuGet.
`src/Infrastructure/Infrastructure.csproj` references it through the `MaxioSdkProject` MSBuild property,
whose default points at this machine's plugin install. On another machine, pass
`-p:MaxioSdkProject=<plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`.
The SDK needs the .NET 10 SDK to compile (C# 14); `global.json` rolls forward to it.

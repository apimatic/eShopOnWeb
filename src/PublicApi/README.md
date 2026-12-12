# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the
system of record: plans, customers and subscriptions live there and are read back on every request. eShopOnWeb
stores no billing state of its own.

| Endpoint | Auth | What it does |
| --- | --- | --- |
| `GET /api/subscription-plans` | JWT | Active plans in the configured product family (handle, name, price, currency, interval). |
| `POST /api/subscriptions` `{"planHandle":"..."}` | JWT | Ensures a Maxio customer exists for the caller, then enrolls them in the plan. `201` when enrolled by this request, `200` when the caller already held the plan. Repeats are idempotent. |
| `GET /api/my-subscriptions` | JWT | The caller's subscriptions: plan, price, state, next billing date. |

The caller is identified by the token's user name. Error responses use the usual `{StatusCode, Message}` body:
`400` for an unknown plan, `422` when Maxio refuses (with Maxio's reason), and `503` when Maxio is unreachable,
busy or misconfigured. A `503` is always safe to retry.

### Configuration

Settings bind from the `Maxio` section. No value is committed to the repository:

| Key | Source | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` or user-secrets | Secret. |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` or user-secrets | The Maxio site, e.g. `https://<subdomain>.chargify.com`. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` or user-secrets | The product family whose plans are offered. |
| `Maxio:BaseUrl` | optional | When set, used verbatim as the API base address instead of the subdomain. |

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

If the `MAXIO_*` variables are set they override user-secrets. The host refuses to start when a required setting is
missing.

### Building

The Maxio .NET SDK isn't on NuGet. It ships as source inside the `maxio` Claude Code plugin, and
`PublicApi.csproj` references it through the `MaxioSdkProject` property. That property defaults to the plugin
marketplace sitting next to this clone. Elsewhere, pass the SDK's location:
`dotnet build -p:MaxioSdkProject=<path>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. The SDK
compiles with C# 14, so a .NET 10 SDK is needed; `global.json` rolls forward to it. The app itself still targets
`net8.0`.

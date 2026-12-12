# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run in parallel with the basket/checkout flow. Maxio is the system of record,
and the app keeps no subscription state of its own. A shopper's Maxio customer carries the reference
`eshop:<user name>`, and each subscription carries `eshop:<user name>:<plan handle>`. Repeated,
concurrent or cut-off requests are settled by looking those references up, so a double-click never
creates a second customer or subscription.

| Endpoint | Auth | Purpose |
| --- | --- | --- |
| `GET /api/subscription-plans` | JWT | Plans offered: the products of the configured product family |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | JWT | Subscribe the caller. Returns `201` when created and `200` when it already existed. Both responses carry plan, price, state and next billing date |
| `GET /api/my-subscriptions` | JWT | The caller's subscriptions |

Configuration comes from the `Maxio:` section. The host refuses to start when a required key is missing.

| Key | Required | Source in development |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | user-secrets (from `MAXIO_API_KEY`) |
| `Maxio:Subdomain` | yes, unless `Maxio:BaseUrl` is set | user-secrets (from `MAXIO_SITE_SUBDOMAIN`) |
| `Maxio:ProductFamilyHandle` | yes | user-secrets (from `MAXIO_DEFAULT_PRODUCT_FAMILY`) |
| `Maxio:BaseUrl` | no | Overrides the API base address verbatim |

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Subscriptions are invoice-billed, because the store captures no payment method. The app sends
`remittance` on Relationship Invoicing sites and `invoice` on statement-based sites, reading the site's
architecture once at the first subscribe.

The Maxio .NET SDK ships as source inside the `maxio` Claude Code plugin and is referenced through the
`MaxioSdkProject` MSBuild property in `PublicApi.csproj`. On another machine, re-point it with
`-p:MaxioSdkProject=<path>/MaxioAdvancedBilling.csproj`.

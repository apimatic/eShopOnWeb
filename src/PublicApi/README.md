# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. Maxio is the system of record:
nothing about billing customers or subscriptions is stored locally.

| Endpoint | Auth | What it does |
| --- | --- | --- |
| `GET /api/subscription-plans` | JWT | Plans (products) in the configured Maxio product family. `truncated: true` means the list was cut short. |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | JWT | Ensures a Maxio customer for the caller and subscribes them. `201` when it created the subscription, `200` when the caller already had it (a repeat returns the same subscription). |
| `GET /api/my-subscriptions` | JWT | The caller's subscriptions to this store's plans: plan, price, state, next billing date. |

Code: `Billing/` (settings, Maxio service, the `Converge` repeat helper) and `SubscriptionEndpoints/`.
`maxio-advanced-billing-plan.md` at the repo root records the Maxio contract and the design decisions.

### Configuration (`Maxio:` section)

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Maxio API key. Secret: user-secrets in development, the deployment's secret store elsewhere. |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Maxio site subdomain (`https://<subdomain>.chargify.com`). |
| `Maxio:ProductFamilyHandle` | yes | Product family whose plans are offered. |
| `Maxio:BaseUrl` | no | When set, used verbatim as the API base address instead of the subdomain. |
| `Maxio:AttemptTimeout`, `OperationBudget`, `SettleBudget`, `CatalogCacheDuration` | no | Timeouts and cache duration as `hh:mm:ss` (defaults 10 s, 30 s, 15 s and 60 s). |

The host refuses to start when a required key is missing. Load the development values from the environment into
user-secrets (values never go into a file in this repo):

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

### How the integration behaves

- **No card capture.** Subscribing sends no payment method, so Maxio would charge the signup balance and refuse
  the signup. The app reads the site's invoicing architecture once and sends a collection method that doesn't
  charge automatically: `remittance` on Relationship Invoicing sites, `invoice` on statement-based sites. Maxio then
  issues invoices that are settled outside this app. Plans whose product requires a card are refused with `400`.
- **Repeats are safe.** The customer is keyed by the canonical eShop user name and the subscription by
  `{userName}:{planHandle}`, sent as Maxio `reference`s. A double click, a retry, two tabs, or a request cut off
  and sent again all end at the same Maxio record. The app checks Maxio first, creates only when nothing is
  found, and checks again after any failed create.
- **Errors never leak provider details.** `400` invalid request, `422` refused by Maxio (with Maxio's reasons),
  `502` billing misconfigured or unavailable, `503` outcome unconfirmed or catalog incomplete (safe to retry).

### SDK reference

The Maxio .NET SDK is not on NuGet; it ships as source inside the `maxio` Claude Code plugin. `PublicApi.csproj`
references it through the `MaxioSdkProject` MSBuild property. It defaults to the plugin installed next to this
clone. On another machine or in CI, pass `dotnet build -p:MaxioSdkProject=<path>/MaxioAdvancedBilling.csproj`.
Building needs the .NET 10 SDK (`global.json` rolls forward); PublicApi still targets `net8.0`.

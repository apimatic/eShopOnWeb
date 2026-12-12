# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run beside the one-time Catalog → Basket → Order flow. Maxio Advanced Billing is the
billing system of record; the integration lives in `src/MaxioBilling` and the endpoints in
`SubscriptionEndpoints/`. Every endpoint needs a JWT from `POST api/authenticate`; the shopper is always the
token's user.

| Endpoint | Purpose |
| --- | --- |
| `GET api/subscription-plans` | Plans of the configured product family (archived plans and plans that require a card are hidden). `truncated: true` means the list is partial. |
| `POST api/subscriptions` `{ "productHandle": "..." }` | Ensures a Maxio customer for the shopper and subscribes them. `201` created, `200` already subscribed (no second subscription), `202` outcome still being confirmed (retrying is safe), `409` the same request is in flight, `400` unknown plan, `422` Maxio rejected it, `502`/`503` Maxio unavailable. |
| `GET api/my-subscriptions` | The shopper's subscriptions as Maxio reports them: plan, price, state and next billing date. |

### Configuration

Bound from the `Maxio` section. The host refuses to start when a required key is missing.

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | The site's API key (secret) |
| `Maxio:Subdomain` | unless `Maxio:BaseUrl` is set | Site subdomain; the API address is derived from it |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address instead of the derived one (https; http only for loopback) |
| `Maxio:Environment` | no | `US` (default) or `EU` hosting region |

Never put these values in a file in this repository. For local development, load them into user-secrets from
your environment:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
dotnet user-secrets set "Maxio:Environment" "$MAXIO_ENVIRONMENT"
```

Deployments use environment variables (`Maxio__ApiKey`, ...) or a secret store.

### Building

The Maxio .NET SDK is not on NuGet: it ships as source in the `maxio` Claude Code plugin. By default,
`src/MaxioBilling/MaxioBilling.csproj` references it at `../../../marketplace/plugins/maxio/sdk/dotnet/...`
relative to the project. Elsewhere, build with
`-p:MaxioSdkProject=<path to MaxioAdvancedBilling.csproj>`. The SDK requires a .NET 10 SDK (C# 14), and
`global.json` rolls forward to it.

### Duplicate safety

Before Maxio is called, each write first inserts a primary-key claim in `CatalogContext`:
`BillingCustomerLinks` (one per shopper) and `SubscriptionEnrollments` (one per shopper and plan). The SDK never
resends a create. A create whose outcome is unknown (timeout, dropped connection) is settled by looking it up in
Maxio by the reference that was sent, never reported as a failure. With `UseOnlyInMemoryDatabase=true`, those
tables are lost on restart. Subscribe then adopts any live Maxio subscription to the same plan instead of
creating a second one.

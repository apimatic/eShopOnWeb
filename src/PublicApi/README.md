# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. **Maxio Advanced Billing is the
system of record**; this app keeps only a small `SubscriptionEnrollments` row per shopper (the duplicate-subscribe
guard and the shopper ↔ Maxio id mapping).

| Endpoint | Auth | Result |
| --- | --- | --- |
| `GET /api/subscription-plans` | JWT | Non-archived plans of the configured product family (`isPartial` is true if the listing hit its page cap) |
| `POST /api/subscriptions` `{ "planHandle": "eshop-pro" }` | JWT | `201 created`, `200 already_subscribed` (repeat/double-click), `202 pending` (outcome not yet confirmed), `400` unknown plan, `409` in progress / different plan, `422` refused by Maxio, `503` Maxio unavailable |
| `GET /api/my-subscriptions` | JWT | The caller's subscriptions read through from Maxio (plan, price, state, next billing date) |

The shopper is identified by the token's name claim. Customers and subscriptions are created in Maxio with the
deterministic references `eshop-{username}` and `eshop-sub-{username}`. If the local store is lost (for example, an
in-memory restart), the existing Maxio records are found and adopted instead of duplicated. Subscriptions are created
with invoice-style payment collection (`remittance` or `invoice`, depending on the site's architecture), because no
card is captured.

### Configuration (`Maxio:` section; never commit values)

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Site API key |
| `Maxio:Subdomain` | yes, unless `Maxio:BaseUrl` is set | Site subdomain (`https://{subdomain}.chargify.com`) |
| `Maxio:ProductFamilyHandle` | yes | Product family whose plans are offered |
| `Maxio:BaseUrl` | no | Used verbatim as the API base address instead of the subdomain-derived one (e.g. EU-hosted sites) |

The host refuses to start when a required key is missing. For local development, load them into user-secrets from
your environment:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

In other environments, use environment variables (`Maxio__ApiKey`, …) or your secret store.

### Building

The Maxio .NET SDK is not on NuGet; it ships as source inside the `maxio` Claude Code plugin. `PublicApi.csproj`
references it through the `MaxioSdkProject` MSBuild property. It defaults to the plugin path next to this clone; point it elsewhere with
`dotnet build -p:MaxioSdkProject=<path to MaxioAdvancedBilling.csproj>`. Machines (and Docker builds) without the
plugin cannot build PublicApi.

### Running against an in-memory database

```bash
cd src/PublicApi
UseOnlyInMemoryDatabase=true dotnet run --launch-profile PublicApi
```

The in-memory provider loses the enrollment rows on restart; Maxio keeps the subscriptions, and they are re-adopted
by reference on the next request. For SQL Server, apply the `AddSubscriptionEnrollment` migration.

# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions, alongside the one-time Catalog/Basket/Order flow. Maxio is the system of record: nothing about subscriptions is stored in the eShopOnWeb databases.

| Endpoint | Purpose |
|----------|---------|
| `GET /api/subscription-plans` | Plans (products) in the configured product family |
| `POST /api/subscriptions` | Subscribe the caller: `{ "planHandle": "..." }` |
| `GET /api/my-subscriptions` | The caller's subscriptions, including ended ones |

All three need a bearer token from `POST /api/authenticate`. `POST /api/subscriptions` returns `201` when it creates a subscription and `200` with `alreadySubscribed: true` when the caller already holds a live one for that plan.

### Settings

| Key | Meaning |
|-----|---------|
| `Maxio:ApiKey` | API key (secret) |
| `Maxio:Subdomain` | Site subdomain; the API address is `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered |
| `Maxio:BaseUrl` | Optional. Used as the API address instead of the one derived from the subdomain |
| `Maxio:PaymentCollectionMethod` | Optional. Defaults to `remittance` (invoice, no card captured). Use `invoice` on legacy Statements sites |

For local development keep them in user-secrets (from the repository root):

```
dotnet user-secrets set "Maxio:ApiKey" "<api key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<family handle>" --project src/PublicApi
```

Elsewhere use any configuration source, e.g. the environment variable `Maxio__ApiKey`. Without these settings the API still starts, and the subscription endpoints return `503`.

### Behaviour to know about

- The Maxio customer `reference` is the eShopOnWeb user name. Subscription references are `{userName}:{planHandle}:{n}`; Maxio keeps them unique, which stops two API instances enrolling the same shopper twice.
- Plans that require a payment method are listed with `requiresPaymentMethod: true` and refused with `422`, since this API collects no payment details.
- There is no cancel or plan-change endpoint, and no webhook handling. Manage those in Maxio; the API reads current state on every request.

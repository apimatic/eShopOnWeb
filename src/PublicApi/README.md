# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions sit beside the existing one-time checkout. Maxio is the system of record: nothing
about subscriptions is stored in the eShopOnWeb databases. The integration is written against the OpenAPI
specification in `/maxio-spec`.

All three endpoints need a bearer token from `POST /api/authenticate`.

| Endpoint | Purpose |
|----------|---------|
| `GET /api/subscription-plans` | Plans of the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe the caller. `201` when created, `200` when the caller already had that plan |
| `GET /api/my-subscriptions` | The caller's subscriptions with price, state and next billing date |

### Configuration

| Key | Required | Meaning |
|-----|----------|---------|
| `Maxio:ApiKey` | yes | API key of the Maxio site |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site subdomain; the API address is `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | no | Used verbatim as the API address instead (for example for an EU-hosted site) |

Keep the values out of the repository. Locally, use user-secrets (loaded in the `Development` environment):

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<handle>" --project src/PublicApi
```

Elsewhere, use environment variables such as `Maxio__ApiKey`. Without these settings the rest of the API
works as before and the subscription endpoints answer `503`.

### Behavior worth knowing

- **Payment collection is by invoice.** No card is captured, so subscriptions are created with
  `payment_collection_method: remittance`. Maxio bills the customer and does not charge them automatically.
- **Signup is idempotent.** A Maxio customer is found or created by the reference `eshoponweb:{user name}`.
  A live subscription to the requested plan is returned instead of creating another, including across
  application instances. After a subscription is canceled or expires, the shopper can subscribe again.
- **One subscription per plan.** A shopper can hold different plans at the same time; switching plans is not
  implemented.
- **Errors:** `404` unknown plan, `422` Maxio rejected the signup, `502` wrong credentials or product family,
  `503` not configured or Maxio unavailable.

# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions, alongside the one-time Catalog → Basket → Order flow. Maxio is the system
of record; nothing about subscriptions is stored in the eShopOnWeb databases.

All three endpoints need a bearer token from `POST /api/authenticate`.

| Endpoint | Purpose |
|----------|---------|
| `GET /api/subscription-plans` | Plans of the configured product family |
| `POST /api/subscriptions` `{"planHandle":"..."}` | Subscribe the signed-in user. `201` when created, `200` when they already hold that plan |
| `GET /api/my-subscriptions` | The signed-in user's subscriptions: state, price, next billing date |

### Configuration

| Key | Meaning |
|-----|---------|
| `Maxio:ApiKey` | API key |
| `Maxio:Subdomain` | Site subdomain; the API address is `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Used as the API base address instead. Required for EU-hosted sites |

Keep the values out of the repository. For local development use user secrets:

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<family handle>" --project src/PublicApi
```

User secrets load only in the `Development` environment; elsewhere use environment variables
(`Maxio__ApiKey`, ...) or Key Vault. Without these settings the application starts and the three
endpoints answer `503`.

### Behaviour

* **Payment.** No card is collected, so subscriptions are created with `remittance` (invoice)
  collection. Plans that require a payment method are refused with `422`.
* **One subscription per user and plan.** A user may hold different plans at once; there is no plan
  change or cancellation endpoint. After a subscription is canceled or expires, the user can
  subscribe to that plan again.
* **Idempotency.** Each customer and subscription gets a `reference` derived from the user name
  (`eshopweb:<user>` and `eshopweb:<user>:<plan>:<n>`). Maxio rejects a second record with the same
  reference, so double-clicks, retries and multiple instances cannot create duplicates.
  Changing a user's user name would detach them from their billing history.
* **Failures.** `404` unknown plan, `422` rejected by Maxio, `409` sign-up already in progress,
  `503` Maxio unreachable, throttled or misconfigured. Repeating a failed subscribe is safe.
* **Limits.** At most 4 concurrent Maxio calls per application instance (Maxio's limit is per site).
  Reads are retried on transient errors; writes are not.

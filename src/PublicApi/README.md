# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions sit alongside the basket/order flow. Maxio is the only store for them; nothing is added to the application's database.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans of the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe the caller. `201` when created, `200` when already subscribed |
| `GET /api/my-subscriptions` | The caller's subscriptions, including ended ones |

All three require a bearer token from `POST /api/authenticate`.

### Configuration

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key of the Maxio site |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site subdomain; the API address is `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | yes | Product family whose plans are offered |
| `Maxio:BaseUrl` | no | Used as the API base address as is. EU-hosted sites need `https://{subdomain}.ebilling.maxio.com` |

Never put the key in `appsettings*.json`. For local development use user secrets:

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<handle>" --project src/PublicApi
```

Elsewhere, supply them as `Maxio__ApiKey` and so on from a secret store. Without them the application still starts and the subscription endpoints answer `503`.

### Behaviour

- **One customer per user.** The Maxio customer `reference` is `eshoponweb:{user name}`.
- **No duplicate subscriptions.** A subscription `reference` is `{customer reference}:{plan handle}:{n}`. Maxio keeps references unique, so repeated and concurrent requests, also across instances, produce one subscription. `n` grows when a user signs up again after a subscription ended.
- **No card capture.** Subscriptions are created with `remittance` collection, so Maxio invoices them instead of charging automatically. Plans that require a payment method are listed but refused with `422`.
- **Failures.** Reads are retried on throttling and server errors. Writes are not replayed; after a failed write the record is looked up by reference. Outages answer `503` with `Retry-After`.

Not covered: plan changes, cancellation, metered usage and Maxio webhooks.

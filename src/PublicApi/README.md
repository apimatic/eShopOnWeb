# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions, alongside the one-time Catalog → Basket → Order flow. Maxio is the system of record:
nothing about subscriptions is stored in the eShopOnWeb databases.

### Configuration

| Key | Required | Meaning |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key of the Maxio site. Secret. |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site subdomain; requests go to `https://{subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are offered as plans. |
| `Maxio:BaseUrl` | no | Used as is as the API base address. Set it for EU-hosted sites (`https://{subdomain}.ebilling.maxio.com`). |

For local development, keep them in user secrets (run from the repository root):

```bash
dotnet user-secrets set "Maxio:ApiKey" "<api key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<family handle>" --project src/PublicApi
```

Outside development use environment variables (`Maxio__ApiKey`, ...) or a vault. Without these settings the
application still starts, and only the subscription endpoints answer `503`.

### Endpoints

All require `Authorization: Bearer <token>` from `POST /api/authenticate`.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans of the configured product family, cheapest first. |
| `POST /api/subscriptions` | Body `{"planHandle": "..."}`. `201` when a subscription is created, `200` with `alreadySubscribed: true` when the caller already has it. |
| `GET /api/my-subscriptions` | The caller's subscriptions, newest first, including ended ones. |

| Status | When |
| --- | --- |
| `400` | `planHandle` is missing. |
| `401` | No valid token, or its user does not exist. |
| `404` | No such plan in the product family. |
| `409` | The caller has a running subscription to another plan of the family. |
| `422` | Maxio refused the request, or the plan requires a payment method. |
| `503` | Billing is not configured, or Maxio is unavailable. Repeating the request is safe. |

### Behaviour

* **One running subscription per user and product family.** Plan changes and cancellation are not offered here;
  do them in Maxio. Once a subscription has ended (`canceled`, `expired`, `trial_ended`, `failed_to_create`)
  the user can subscribe again.
* **No duplicates.** The Maxio customer reference is `eshop:{user name}` and the subscription reference is
  `eshop:{user name}:{family}:{n}`. Maxio accepts each reference only once, so repeated or concurrent requests,
  even on several API instances, end up with one customer and one subscription. If a create request gets no
  answer, the subscription is looked up by reference before an error is reported.
* **Invoice billing.** No card is collected, so subscriptions are created with
  `payment_collection_method: remittance`: Maxio issues invoices instead of charging automatically. An `active`
  state therefore does not mean that money has been received.
* **Not included:** webhooks, caching of subscription state, and recording of metered usage.

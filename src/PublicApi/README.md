# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions, separate from the basket and order flow. Maxio is the system of record: nothing about subscriptions is stored in the eShop databases.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans of the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe the signed-in user: `201` when created, `200` if already subscribed |
| `GET /api/my-subscriptions` | The signed-in user's subscriptions, newest first |

All three need a bearer token from `POST /api/authenticate`.

### Configuration

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key of the site |
| `Maxio:Subdomain` | Site subdomain; the API address becomes `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional API address used instead of the derived one (EU sites: `https://{subdomain}.ebilling.maxio.com`) |

Keep the key out of the repository. For development use user secrets; elsewhere use environment variables such as `Maxio__ApiKey`.

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
```

Without these settings the API still starts, and the subscription endpoints answer `503`.

### Behaviour

- A Maxio customer is created on the first subscription, with the reference `eshop:{user name}`.
- A user holds at most one live subscription per plan. Problem states such as `past_due` count as live; after `canceled`, `expired`, `trial_ended` or `failed_to_create` the user can subscribe again.
- Subscription references are `eshop:{user name}:{plan handle}:{n}`. Maxio keeps them unique, which stops duplicates across several API instances.
- No card is captured, so subscriptions are billed by invoice (`remittance`, or `invoice` on sites without Relationship Invoicing). Plans that require a payment method are refused with `422`.
- Reads are retried on transient errors; writes are not. After a failed write the API reads back from Maxio to see whether it took effect.

Not covered: cancelling or changing plans, usage reporting for metered components, webhooks, and local caching of subscription state.

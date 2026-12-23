# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions are billed by Maxio, which is the system of record. This is separate from the basket and order flow.

| Endpoint | Purpose |
|---|---|
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe the signed-in user. `201` when created, `200` with `alreadySubscribed: true` when they already have the plan |
| `GET /api/my-subscriptions` | The signed-in user's subscriptions, with price, state and next billing date |

All three need a bearer token from `POST /api/authenticate`.

### Configuration

| Key | Required | Meaning |
|---|---|---|
| `Maxio:ApiKey` | yes | API key of the Maxio site |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Site subdomain; the API address is `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | no | Used as the API address instead. EU-hosted sites need `https://{subdomain}.ebilling.maxio.com` |

Keep the values out of source control. For local development use user-secrets:

```
dotnet user-secrets set "Maxio:Subdomain" "<your-subdomain>" --project src/PublicApi
```

Elsewhere, use environment variables such as `Maxio__ApiKey`.

### Behaviour worth knowing

- **Invoiced, not charged.** The store collects no card, so subscriptions are created with Maxio's `remittance` collection method. They are `active` straight away, with the first period shown as `balanceDue` until it is paid.
- **Plans that require a payment method** are listed with `requiresPaymentMethod: true` and cannot be subscribed to.
- **One unfinished subscription per user per plan.** A user may hold different plans at once. After a cancellation the same plan can be subscribed to again.
- **No local mapping.** Customers and subscriptions are found by references built from the user name (`eshop:{user}`), which Maxio keeps unique. This makes retries, double-clicks, restarts and multiple API instances safe. Renaming a user would separate them from their billing records.
- **Out of scope:** payment capture, plan changes, cancellation, webhooks and metered usage.

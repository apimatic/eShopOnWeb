# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscriptions (Maxio Advanced Billing)

| Endpoint | Purpose |
|----------|---------|
| `GET /api/subscription-plans` | Plans in the configured Maxio product family |
| `POST /api/subscriptions` with `{"planHandle": "..."}` | Subscribe the caller; `201` when created, `200` with `alreadySubscribed: true` when they already hold the plan |
| `GET /api/my-subscriptions` | The caller's subscriptions, including ended ones |

All require a bearer token from `POST /api/authenticate`.

### Configuration

| Key | Meaning |
|-----|---------|
| `Maxio:ApiKey` | API key of the Maxio site. Secret: use user-secrets, or the environment variable `Maxio__ApiKey` |
| `Maxio:Subdomain` | Site subdomain, giving `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Handle of the product family to offer |
| `Maxio:BaseUrl` | Optional. Replaces the derived address, e.g. for sites hosted in the EU |

Without these settings the subscription endpoints answer `503`; everything else keeps working.

### Design notes

- `maxio-spec/` is the contract for the client in `src/Infrastructure/Billing/Maxio`.
- Maxio is the only store of customers and subscriptions; nothing is persisted locally. Each customer and subscription
  is created with a `reference` derived from the user name and plan. Maxio rejects duplicate references, so repeated or
  concurrent requests, even to different instances, end up with the same records.
- A user can hold one subscription per plan. Switching between plans is not implemented.
- No card is captured, so subscriptions use invoice (`remittance`) collection, and plans that require a payment method
  are listed with `requiresPaymentMethod: true` but refused with `422`.

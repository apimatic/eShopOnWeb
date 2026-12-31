# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring plans, separate from the one-off catalog, basket and order flow. Maxio is the system of
record; nothing about subscriptions is stored in the application database.

| Endpoint (all require a JWT) | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Products in the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe: `201` when created, `200` when already subscribed |
| `GET /api/my-subscriptions` | The signed-in user's subscriptions, newest first |

### Configuration

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Secret. Use user secrets locally and a secret store elsewhere |
| `Maxio:Subdomain` | unless `BaseUrl` is set | Builds `https://{subdomain}.chargify.com` (US) |
| `Maxio:ProductFamilyHandle` | yes | Product family offered as plans |
| `Maxio:BaseUrl` | no | Replaces the derived address, e.g. `https://{subdomain}.ebilling.maxio.com` for EU sites |

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
```

If settings are missing the API still starts, and the subscription endpoints return `503`.

### Behaviour to know about

- No card is collected. Subscriptions use Maxio's `remittance` collection method, so shoppers are
  invoiced. This requires a Relationship Invoicing site. Plans configured in Maxio to require a
  payment method are listed with `requiresPaymentMethod: true` and refused with `422`.
- The Maxio customer reference is `eshop:{user name}`. Repeated or concurrent requests reuse the
  same customer and subscription because Maxio enforces unique references.
- A user can hold one running subscription per plan. After it is canceled or expires they can
  subscribe again. Changing or canceling plans is done in Maxio; this API does not do it.

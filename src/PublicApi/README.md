# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions, alongside (not replacing) the basket/checkout flow. Maxio is the system of record; the shop stores nothing about subscriptions.

All endpoints need a JWT from `POST /api/authenticate`. The shopper is always taken from the token.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe. `201` when created, `200` with `alreadySubscribed: true` when the shopper already has the plan |
| `GET /api/my-subscriptions` | The shopper's subscriptions, newest first, including ended ones |

Errors: `400` no `planHandle`, `401` no/invalid token, `404` unknown plan, `422` Maxio refused the request (or the plan needs a payment method), `503` billing unreachable or misconfigured (details in the log).

### Configuration

| Key | Meaning |
| --- | --- |
| `Maxio:ApiKey` | API key (secret) |
| `Maxio:Subdomain` | Site subdomain; the API address is `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered |
| `Maxio:BaseUrl` | Optional. Used as the API base address instead of the derived one (e.g. EU-hosted sites, `https://{subdomain}.ebilling.maxio.com`) |

For local development use user-secrets (loaded when `ASPNETCORE_ENVIRONMENT=Development`); elsewhere use `Maxio__ApiKey` etc. or a secret store.

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

### Behaviour worth knowing

- **One customer per user, one live subscription per plan.** The Maxio customer reference is the lower-cased user name; subscription references are `{user}:{plan}:{n}`. Maxio enforces uniqueness of both, so double-clicks and multiple instances cannot create duplicates.
- **No card capture.** Subscriptions use invoice (`remittance`) collection, so Maxio raises an invoice instead of charging automatically. Plans that require a payment method are refused.
- **Plan changes are not implemented.** Subscribing to a second plan creates a second subscription.
- Writes are never blindly retried. After a timeout the subscription is looked up by its reference.

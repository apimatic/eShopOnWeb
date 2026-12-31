# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time basket/order flow. Maxio is the system of record; eShopOnWeb stores no billing data of its own.

| Endpoint | Purpose |
|---|---|
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribe the signed-in user |
| `GET /api/my-subscriptions` | The signed-in user's subscriptions |

All three need a bearer token from `POST /api/authenticate`.

`POST /api/subscriptions` answers `201` when it creates a subscription, and `200` with `"created": false` when the user already holds one for that plan. Other answers: `400` no plan handle, `404` unknown plan, `422` Maxio refused the request (or the plan needs a payment method), `503` Maxio unreachable, failing or not configured.

### Configuration

| Key | Source | Notes |
|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Secret |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | |
| `Maxio:BaseUrl` | optional | Used as the API base address instead of `https://{Subdomain}.chargify.com`. EU-hosted sites set `https://{subdomain}.ebilling.maxio.com`. |

For local development, store them as user secrets (read when `ASPNETCORE_ENVIRONMENT=Development`):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Elsewhere use environment variables (`Maxio__ApiKey`, ...) or a secret store.

### Design notes

- **Identity.** A Maxio customer's `reference` is `eshop:{user name}`; a subscription's is `eshop:{user name}:{plan handle}:{n}`. The user name is used because it is what the token carries and it survives re-creating the identity database.
- **No duplicates.** A per-user lock, a check for a subscription that has not ended, and Maxio's unique-reference rule (which also holds across app instances). If a create fails or times out, the reference is read back before reporting an error. Writes are never retried automatically.
- **One subscription per plan.** A user can hold different plans at the same time. Changing plan (upgrade/downgrade) and cancelling are not part of this API.
- **No card capture.** Subscriptions use `payment_collection_method: remittance` (billed by invoice), which needs a Maxio site on Relationship Invoicing. Plans that require a payment method are listed with `requiresPaymentMethod: true` and refused.
- **Names.** eShopOnWeb collects none, so the Maxio customer gets the email's local part and `eShopOnWeb`.


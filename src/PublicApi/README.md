# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio)

This project also hosts an additive, parallel capability: recurring-subscription billing
with [Maxio Advanced Billing](https://developers.maxio.com) as the billing system of
record. It does not replace the existing one-time Catalog → Basket → Order commerce flow.

### Endpoints (JWT-authenticated)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/subscription-plans` | Lists the subscribable plans from the configured Maxio product family. |
| POST | `/api/subscriptions` | Subscribes the caller (identity from the JWT) to the plan named by `planHandle`. Idempotent — re-subscribing to a plan you already hold returns the existing subscription (`200`, `wasNewlyCreated: false`) instead of creating a duplicate (`201`). |
| GET | `/api/my-subscriptions` | Lists the caller's subscriptions (plan, state, price, next billing date, …). |

Example:

```http
POST /api/subscriptions
Authorization: Bearer {jwt}
Content-Type: application/json

{ "planHandle": "eshop-pro" }
```

### Configuration (`Maxio:` section)

Bind settings via the `Maxio` configuration section — values are supplied out-of-band and
are never committed:

| Key | Source | Purpose |
|-----|--------|---------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Advanced Billing API key (Basic-Auth username; password is the literal `x`). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; base URL is derived as `https://{Subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Handle of the product family containing the plans (handles are stable; numeric ids are not). |
| `Maxio:BaseUrl` | optional | When set, used verbatim as the API base address instead of deriving it from the subdomain. |

In development, load them into .NET user-secrets (the `PublicApi` project already has a
`UserSecretsId`):

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

### Implementation notes

- `Maxio/` contains the integration: `MaxioClient` (thin HTTP client for the verified
  Maxio REST contract), `MaxioSubscriptionBillingService` (ensure-customer /
  subscribe / list logic) and `MaxioOptions`.
- Idempotency: the Maxio customer is matched by `reference` = the eShopOnWeb username
  (usernames are email addresses in this app) and created only when the lookup 404s; a
  subscription is created only when the customer has no non-canceled subscription for
  the plan. Per-user locks serialize concurrent requests (double-click safe).
- No local persistence of the user ↔ subscription mapping is needed: Maxio is the source
  of truth, so the mapping survives app restarts even with the in-memory database.
- The seeded plans require no payment method, so subscriptions are created with
  `payment_collection_method: "remittance"` (the initial invoice is issued but not
  auto-collected; `"automatic"` is rejected by Maxio with 422 without a card on file).


# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

The `SubscriptionEndpoints` folder adds recurring-subscription billing on top of the
one-time commerce flow, with [Maxio Advanced Billing](https://developers.maxio.com) as the
billing system of record. It is purely additive — the existing Catalog/Basket/Order flow is
untouched.

### Endpoints (JWT-authenticated)

| Endpoint | Description |
|---|---|
| `GET /api/subscription-plans` | Lists the purchasable plans (recurring products) in the configured Maxio product family. |
| `POST /api/subscriptions` | Subscribes the authenticated user to a plan (`{"planHandle":"eshop-pro"}` or `{"planId":7130993}`). Returns `201` when a new subscription is created, `200` with `"created": false` when the user already subscribes to that plan. |
| `GET /api/my-subscriptions` | Lists all of the authenticated user's subscriptions (plan, price, state, current period, next billing date). Users who never subscribed get an empty list. |

All three endpoints require a bearer token from `POST /api/authenticate`.

### How idempotency works

- The Maxio **customer** is keyed by a deterministic `reference` derived from the caller's
  user name (`eshop-{userName}`). Maxio enforces reference uniqueness per site, so a
  get-or-create (plus 422-reconcile on races) guarantees one customer per eShopOnWeb user.
- The Maxio **subscription** is keyed by `eshop-sub-{userName}-{planHandle}`, so repeated
  subscribe calls for the same plan return the existing (live) subscription instead of
  creating duplicates. If the user's previous subscription to that plan has ended
  (canceled/expired — Maxio cannot reactivate those), a new subscription is created with a
  deterministic `-r{n}` reference suffix instead.
- Subscriptions are created with Maxio payment collection method `remittance`: this flow
  does not capture card details, and Maxio rejects card-less subscriptions billed
  `automatic` ("No payment method was on file"). With `remittance`, Maxio invoices the
  customer each period instead of charging a stored card.

### Configuration

Settings are bound from the `Maxio:` configuration section (see `MaxioOptions` in
`/Infrastructure/Maxio`). **No values belong in source control** — supply them via .NET
user-secrets (or environment variables):

| Key | Source | Meaning |
|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio site API key (secret) |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; the API base address is derived as `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | optional | Used verbatim as the API base address instead of deriving one from the subdomain |

Local setup (values come from the environment, never from files in this repo):

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
# optional, only when not deriving from the subdomain:
# dotnet user-secrets set --project src/PublicApi "Maxio:BaseUrl" "https://my-site.example.com"
```

User-secrets are loaded when `ASPNETCORE_ENVIRONMENT=Development` (the default for the
`PublicApi` launch profile). When configuration is missing or the configured product family
does not exist on the site, the subscription endpoints respond `503`; upstream Maxio
failures surface as `502`.

### Running locally

```bash
# from the repo root — no SQL Server needed:
UseOnlyInMemoryDatabase=true dotnet run --project src/PublicApi --launch-profile PublicApi
# Swagger UI: https://localhost:53323/swagger
```

Note: with the in-memory database the identity store is reseeded on every start. The
user ↔ Maxio mapping is unaffected because it is re-derived deterministically from the
token's claims on each call.


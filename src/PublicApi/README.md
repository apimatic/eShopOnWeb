# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

An additive, recurring-subscription capability backed by [Maxio Advanced Billing](https://developers.maxio.com)
(as the billing system of record). It runs parallel to the existing one-time Catalog → Basket →
Order flow and does not replace it.

### Endpoints (JWT-authenticated)

| Method | Route | Purpose |
|--------|-------|---------|
| GET | `/api/subscription-plans` | Lists the subscribable plans (Maxio products) of the configured product family |
| POST | `/api/subscriptions` | Subscribes the authenticated user to a plan (`{"planHandle": "eshop-pro"}`; omit to use the default plan). Idempotent — repeating it returns the user's existing subscription |
| GET | `/api/my-subscriptions` | Lists all subscriptions belonging to the authenticated user |

The caller's identity comes from the JWT (`POST /api/authenticate` returns a token). An eShopOnWeb
username maps to a Maxio customer whose unique `reference` is `eshop-{username}`; customers and
subscriptions are looked up by reference before creation (and a losing duplicate-create race is
resolved from the winner's record), so double-clicks never create duplicates. Subscriptions are
created with `payment_collection_method: remittance` (invoiced), so signup works without card
capture or 3-D Secure. Maxio is the source of truth — no local persistence is required.

### Configuration (`Maxio:` section)

No values are stored in this repository. Supply them via .NET user-secrets (local development)
and/or environment variables (containers/CI); an explicitly configured value wins over the
environment variable.

| Key | Environment variable | Notes |
|-----|----------------------|-------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio API key (Basic-auth username) |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Advanced Billing site subdomain |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family containing the plans |
| `Maxio:BaseUrl` | — | Optional override, used verbatim instead of deriving the host |
| `Maxio:Environment` | `MAXIO_ENVIRONMENT` | `US` (default, `https://{subdomain}.chargify.com`) or `EU` (`https://{subdomain}.ebilling.maxio.com`) |

```bash
# local development — store secrets outside the repo
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "<your-api-key>"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "<your-subdomain>"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "<family-handle>"
```

### Code layout

- `Maxio/` — `MaxioOptions` (configuration), `MaxioClient`/`IMaxioClient` (typed REST client;
  every endpoint/shape verified against the live API and official docs), `SubscriptionService`
  (customer/subscription orchestration and idempotency), wire models, and configuration helpers.
- `SubscriptionEndpoints/` — the three endpoints above, following this project's
  MinimalApi.Endpoint conventions.


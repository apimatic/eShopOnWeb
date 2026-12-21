# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

In addition to the one-time commerce endpoints (catalog/basket/order), this API exposes a
recurring-subscription capability backed by [Maxio Advanced Billing](https://developers.chargify.com/docs/api-docs)
as the billing system of record. It is additive: the existing cart/checkout flow is untouched.

All subscription endpoints require a JWT (obtain one from `POST /api/authenticate`) and derive
the caller's identity from the token. The eShopOnWeb username is used as the Maxio customer
`reference`, which is what makes customer lookup and enrollment idempotent.

| Endpoint | Description |
|---|---|
| `GET /api/subscription-plans` | Lists the plans (Maxio products) in the configured product family, with price, billing interval and payment requirements. |
| `POST /api/subscriptions` | Subscribes the caller to a plan. Body: `{ "productHandle": "<handle>" }` (optional — the first plan in the family is used when omitted). Returns `201` when a new subscription is created, `200` when an existing live enrollment is returned. |
| `GET /api/my-subscriptions` | Lists the caller's subscriptions, including state, plan, price and next billing date. |

### Configuration

Bind settings from the `Maxio:` configuration section — values are never hard-coded, so the same
build runs against any Maxio site and catalog:

| Key | Source environment variable | Notes |
|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Site API key (Basic-auth username; password is `x`). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Base URL defaults to `https://{Subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family containing the plans, addressed by handle (stable across catalog re-seeds; numeric ids are not). |
| `Maxio:BaseUrl` | — | Optional override: when set, used verbatim instead of deriving from the subdomain. |

For local development, load the values into .NET user secrets (never into the repository):

```bash
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi/PublicApi.csproj
```

Missing configuration surfaces as `503 Service Unavailable` (naming the missing keys, never their
values) the first time a subscription endpoint is called.

### Design notes

- **Idempotent subscribe.** A customer is looked up by reference and created only if missing;
  before creating a subscription, existing live enrollments in the same plan are checked and
  returned instead of duplicated; a deterministic `uniqueness_token` per (family, user, plan)
  guards the create call against races (Maxio answers a repeated token within 60 minutes with
  `409`, which is resolved by re-listing). A double-click can never create two customers or two
  subscriptions.
- **Payment model.** Subscriptions are enrolled with payment collection method `remittance`
  (invoiced at renewal, not auto-charged), so enrollment works without card capture or 3-D Secure.
  `current_period_ends_at` from Maxio is surfaced to clients as the next billing date.
- **Resilience.** Transient failures (network errors, timeouts, HTTP 429/5xx) are retried with
  exponential backoff honoring `Retry-After`; Maxio's 429 guidance is to slow down, not hammer.
- **Layering.** Contracts (`ISubscriptionBillingService`, billing entities, billing exceptions)
  live in ApplicationCore; the Maxio transport and orchestration live in
  Infrastructure/Maxio and are registered by `MaxioDependencies.ConfigureServices` from
  PublicApi's `Program.cs` only.
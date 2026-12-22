# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription Billing (Maxio Advanced Billing)

Recurring-subscription billing is exposed alongside the catalog endpoints, with
[Maxio Advanced Billing](https://developers.maxio.com/) as the billing system of record.
It is an additive capability — the existing one-time commerce flow (Catalog → Basket → Order)
is untouched.

All three endpoints are JWT-authenticated (same bearer token from `POST /api/authenticate`
as the other protected endpoints); the caller's identity comes exclusively from the token.

| Endpoint | Description |
|---|---|
| `GET /api/subscription-plans` | Lists the subscribable plans (products) in the configured Maxio product family. |
| `POST /api/subscriptions` | Body: `{ "planHandle": "<plan handle>" }`. Idempotently ensures a Maxio customer exists for the caller and enrolls them onto the plan. Returns `201` when a subscription was created, `200` with `"created": false` when an existing live subscription was reused. |
| `GET /api/my-subscriptions` | Lists the caller's subscriptions (plan, price, state, next billing date) as recorded by Maxio. |

### Configuration

Settings bind from the `Maxio:` configuration section (no values are stored in the repository —
supply them via .NET user-secrets or the environment variables noted below):

| Key | Source | Purpose |
|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio API key (HTTP Basic username; password is always `x` per the Maxio spec). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Maxio site subdomain, used to derive the base URL. |
| `Maxio:Environment` | `MAXIO_ENVIRONMENT` | `US` (default) → `https://{site}.chargify.com`, `EU` → `https://{site}.ebilling.maxio.com`. |
| `Maxio:BaseUrl` | — | Optional override: used verbatim instead of deriving from the subdomain. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family containing the plans. Referenced by handle (`handle:` prefix), never by numeric id, since Maxio reassigns ids on re-seed. |

Example (user-secrets):

```bash
dotnet user-secrets set --project src/PublicApi Maxio:ApiKey "<api key>"
dotnet user-secrets set --project src/PublicApi Maxio:Subdomain "<site subdomain>"
dotnet user-secrets set --project src/PublicApi Maxio:ProductFamilyHandle "<family handle>"
```

### Architecture

- `SubscriptionEndpoints/` — the three endpoints, following this project's `IEndpoint` conventions.
- `ApplicationCore/SubscriptionBilling/` + `ApplicationCore/Interfaces/ISubscriptionBillingService.cs`
  — vendor-neutral contract and models.
- `Infrastructure/Billing/Maxio/` — hand-written client built strictly against the Maxio
  OpenAPI specification (`maxio-spec/`), plus the `ISubscriptionBillingService` implementation
  with its idempotency logic (customer keyed by a stable reference; duplicate-reference races
  resolved by re-fetch; live-subscription check before create; per-customer lock).

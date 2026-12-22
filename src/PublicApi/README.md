# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

The `SubscriptionEndpoints` folder adds recurring-subscription billing on top of
the existing one-time commerce flow, with [Maxio Advanced
Billing](https://developers.chargify.com/) (formerly Chargify) as the billing
system of record. The Maxio OpenAPI specification in `/maxio-spec` is the
authoritative contract for every Maxio interaction; the integration lives in
`src/Infrastructure/Billing/Maxio`.

| Route | Method | Auth | Purpose |
|-------|--------|------|---------|
| `api/subscription-plans` | GET | JWT | Lists the plans (products of the configured Maxio product family). |
| `api/subscriptions` | POST | JWT | Subscribes the caller to a plan. Body: `{ "planHandle": "eshop-pro" }`. Idempotent — provisioning the Maxio customer and enrolling in the plan never create duplicates, even on a double-click. |
| `api/my-subscriptions` | GET | JWT | Lists the caller's subscriptions (plan, price, state, next billing date). |

The caller's identity comes from the JWT issued by `api/authenticate`; the
eShopOnWeb user id is used as the Maxio customer `reference`, which Maxio keeps
unique per site.

### Configuration

Settings bind from the `Maxio:` configuration section (no values are
hard-coded or committed):

| Key | Source | Meaning |
|-----|--------|---------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | API key (HTTP Basic username; the password is the literal `x`). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; base URL derives to `https://{subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family whose products are the subscription plans. |
| `Maxio:BaseUrl` | — | Optional override: used verbatim instead of deriving from the subdomain. |

For local development, populate the section via user-secrets (never committed):

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "<key from MAXIO_API_KEY>"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "<subdomain from MAXIO_SITE_SUBDOMAIN>"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "<family handle from MAXIO_DEFAULT_PRODUCT_FAMILY>"
```

The environment variables act as a bootstrap fallback when the section has no
value, so the same build runs against different Maxio sites and catalogs.


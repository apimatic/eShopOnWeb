# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscriptions (Maxio Advanced Billing)

Recurring-subscription billing runs alongside the one-time Catalog → Basket → Order flow, with Maxio Advanced
Billing as the system of record. Every endpoint requires a JWT from `POST /api/authenticate`; the caller's identity
comes only from the token.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans on offer: the non-archived products of the configured product family |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Ensure a Maxio customer for the caller and subscribe them. Idempotent per user and plan: `201` when created, `200` with the existing subscription on a repeat |
| `GET /api/my-subscriptions` | The caller's subscriptions: plan, price, state, next billing date |

Configuration (section `Maxio:`; no values are committed):

| Key | Source | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` or user-secrets | required (secret) |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` or user-secrets | required unless `Maxio:BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` or user-secrets | required |
| `Maxio:BaseUrl` | `Maxio__BaseUrl` or user-secrets | optional; used verbatim instead of the subdomain-derived URL |
| `Maxio:Environment` | `MAXIO_ENVIRONMENT` or user-secrets | optional; `US` (default) or `EU` |

The host refuses to start when a required key is missing. For local development:

```bash
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

Notes:
- No payment method is captured, so subscriptions use the invoice-style collection method the site supports:
  `remittance` on Relationship Invoicing sites, `invoice` on legacy statement-based sites.
- Double submits are stopped by a claim row (`BillingClaims` table in the catalog database) taken before each
  Maxio write. Writes whose outcome is unknown are settled by looking the reference up in Maxio.
- The Maxio .NET SDK ships as source inside the `maxio` Claude Code plugin and is referenced through the
  `MaxioSdkRoot` MSBuild property in `src/Infrastructure/Infrastructure.csproj`. Point it at your copy of
  `<plugin-root>/sdk/dotnet` if yours lives elsewhere.


# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio Advanced Billing)

`SubscriptionEndpoints/` adds recurring-subscription billing on top of the one-time catalog flow.
Maxio Advanced Billing is the billing system of record; the existing Catalog → Basket → Order flow
is untouched. All three endpoints are JWT-authenticated (bearer token from `POST /api/authenticate`);
the caller's identity comes from the token, never from the request body.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Lists the subscribable plans — the products of the configured Maxio product family, each with its active price points. |
| `POST /api/subscriptions` | Subscribes the caller to a plan (`{"productHandle": "…"}`). Ensures a Maxio customer exists for the user (idempotently), enrolls them, and returns plan/price/state/next-billing-date. A repeated request for the same user+plan never creates a second customer or subscription — it reports the existing one (`200`) or, if another request is mid-flight, `409`. |
| `GET /api/my-subscriptions` | Lists the caller's subscriptions as held by Maxio. |

### Configuration

Bound from the `Maxio:` configuration section — values come from environment variables or
.NET user-secrets in development and are **never** stored in the repository:

| Key | Source | Required |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | yes |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | yes, unless `BaseUrl` is set |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | yes |
| `Maxio:BaseUrl` | — | no — used verbatim as the API base address instead of deriving `https://{subdomain}.chargify.com` |
| `Maxio:Environment` | `MAXIO_ENVIRONMENT` | no — `Us` (default) or `Eu` |

The host **refuses to start** when a required key is missing or blank (fail-fast — it names the key,
never echoes a value). The API declares no sandbox environment: test traffic is kept off live
systems by the site subdomain. See `maxio-advanced-billing-plan.md` at the repo root for the
integration's contract sheet, duplicate-claim and unknown-outcome settlement design, and the
settled decisions.


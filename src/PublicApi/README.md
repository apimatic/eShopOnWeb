# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio)

Recurring-subscription billing with **Maxio Advanced Billing** as the system of record,
exposed as JWT-authenticated endpoints (see `SubscriptionEndpoints/`). This is an additive
capability parallel to the one-time catalog/basket/order flow — it does not replace it.

| Endpoint | Description |
|----------|-------------|
| `GET /api/subscription-plans` | Lists the subscribable plans (products) in the configured Maxio product family. |
| `POST /api/subscriptions` | Subscribes the authenticated shopper to a plan (`{"productHandle": "..."}`). Ensures a Maxio customer exists for the shopper first. Idempotent: repeating the call returns the existing subscription (`200`) instead of creating a duplicate (`201` on creation). |
| `GET /api/my-subscriptions` | Lists all subscriptions of the authenticated shopper. |

Maxio is called strictly against the OpenAPI specification in `/maxio-spec` (server
template `https://{subdomain}.chargify.com`, HTTP Basic auth with the API key as username).
Enrollment uses `payment_collection_method: remittance` because this flow does not capture
payment profiles. Idempotency is achieved with deterministic Maxio `reference` values
derived from the shopper's user name (`eshoponweb:customer:{userName}`,
`eshoponweb:sub:{userName}:{planHandle}`), looked up before every create.

### Configuration (`Maxio:` section)

| Key | Source | Notes |
|-----|--------|-------|
| `Maxio:ApiKey` | user-secret / env `MAXIO_API_KEY` | Secret — never commit values. |
| `Maxio:Subdomain` | user-secret / env `MAXIO_SITE_SUBDOMAIN` | Maxio site subdomain. |
| `Maxio:ProductFamilyHandle` | user-secret / env `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family containing the plans. |
| `Maxio:BaseUrl` | user-secret | Optional; used verbatim instead of `https://{subdomain}.chargify.com`. |

In development the values are loaded from .NET user-secrets
(`dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "<value>"`); environment
variables `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_DEFAULT_PRODUCT_FAMILY` are
used as a fallback when the corresponding configuration value is empty.

Requires a JWT from `POST /api/authenticate` (see the test users seeded by the app, e.g.
`demouser@microsoft.com`).


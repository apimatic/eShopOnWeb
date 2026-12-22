# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Maxio subscription billing

Recurring-subscription billing is backed by [Maxio Advanced Billing](https://developers.maxio.com/)
as the billing system of record. It is an additive, parallel capability to the one-time
Catalog → Basket → Order commerce flow: it never replaces the cart/checkout pipeline.

### Endpoints (JWT-authenticated; caller identity comes from the bearer token)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/subscription-plans` | Lists the subscribable plans (Maxio products) in the configured product family. |
| POST | `/api/subscriptions` | Subscribes the authenticated user to `{"productHandle": "..."}`. Idempotent per user + plan. |
| GET | `/api/my-subscriptions` | Lists the authenticated user's subscriptions with state and next billing date. |

Obtain a bearer token from `POST /api/authenticate` (see `AuthEndpoints`), then call the
endpoints above with `Authorization: Bearer <token>`. Tokens issued before the subscription
feature carry no user-identity claim; authenticate again after deploying this change.

### Idempotency

The Maxio customer for a user is keyed by a deterministic reference derived from the token's
user id, and each subscription by a reference derived from the user id plus the product handle.
A second subscribe click (or a lost create race) re-reads and returns the existing customer /
subscription instead of creating duplicates; a user who cancels and later re-subscribes gets a
fresh subscription reference. See `MaxioSubscriptionSignupService` in ApplicationCore.

### Configuration (`Maxio:` section, bound in `Program.cs`)

| Key | Env source | Purpose |
|-----|------------|---------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Site API key (HTTP Basic user name). Secret — never commit it. |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; the API base URL is derived as `https://{Subdomain}.chargify.com` when `BaseUrl` is unset. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family holding the plans. |
| `Maxio:BaseUrl` | — | Optional; used verbatim as the API base address instead of deriving one. |

Values live in .NET user secrets for this project (`dotnet user-secrets`), e.g.:

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "<from MAXIO_API_KEY>"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "<from MAXIO_SITE_SUBDOMAIN>"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "<from MAXIO_DEFAULT_PRODUCT_FAMILY>"
```

Note on host names: the Maxio API is reachable from this environment through the
`https://{subdomain}.chargify.com` edge (the host Maxio's own Advanced Billing SDK targets and
the one this integration was verified against). The `https://{subdomain}.maxio.com` edge rejects
TLS handshakes from this network; use `Maxio:BaseUrl` to point at any other edge verbatim.

When the configuration is incomplete the subscription endpoints respond `503` with an
explanatory message, and the app logs a warning at startup.


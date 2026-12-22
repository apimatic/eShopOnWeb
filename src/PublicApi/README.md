# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription Billing (Maxio Advanced Billing)

An additive, recurring-subscription capability alongside the one-time commerce flow
(Catalog → Basket → Order). Maxio Advanced Billing is the billing system of record;
this app stores no local subscription state. All endpoints are JWT-authenticated
(same bearer token as `POST /api/authenticate`); the caller's identity comes from the token.

| Endpoint | Description |
|---|---|
| `GET /api/subscription-plans` | Lists the subscription plans in the configured Maxio product family (price, billing interval, handle). |
| `POST /api/subscriptions` | Subscribes the caller to a plan. Body: `{ "productHandle": "<plan handle>" }`. Idempotent — a Maxio customer is ensured for the caller (keyed by username as `reference`, never duplicated) and an existing subscription to the same plan is returned instead of creating a second one (`wasCreated: false`). |
| `GET /api/my-subscriptions` | Lists the caller's subscriptions, including state and next billing date. |

### Configuration

Bind the `Maxio:` configuration section (never commit values — use user-secrets in
Development, environment variables, or a key vault in production):

| Key | Source env var | Meaning |
|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio API key (HTTP Basic username; password is the literal `X` per Maxio's API auth). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Site subdomain; base URL derives as `https://{Subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Handle of the product family containing the plans (handles are stable; numeric IDs are not). |
| `Maxio:BaseUrl` | — | Optional override: used verbatim as the API base address instead of deriving from the subdomain (e.g. EU-hosted `https://{Subdomain}.ebilling.maxio.com` or a proxy). |
| `Maxio:PaymentCollectionMethod` | — | Optional; defaults to `remittance` (invoiced, no card captured) so subscribing works without card capture / 3-D Secure. Set to `automatic` for card-on-file plans. |

Example (Development, user-secrets — values are never stored in the repo):

```bash
dotnet user-secrets set "Maxio:ApiKey" "<your-api-key>" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:Subdomain" "<your-subdomain>" --project src/PublicApi/PublicApi.csproj
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<your-family-handle>" --project src/PublicApi/PublicApi.csproj
```

Implementation: `ApplicationCore/Billing` (domain records + `ISubscriptionBillingService`),
`Infrastructure/Services/Billing` (Maxio REST client + service), endpoints in
`SubscriptionEndpoints/`. Maxio API contract verified against the official reference
(developers.maxio.com): Basic auth, `GET /product_families/handle:{handle}/products.json`,
`GET/POST /customers.json`, `GET /customers/lookup.json?reference=`,
`GET /customers/{id}/subscriptions.json`, `POST /subscriptions.json`.


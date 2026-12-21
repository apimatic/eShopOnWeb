# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription Billing (Maxio Advanced Billing)

The `SubscriptionEndpoints` folder adds recurring-subscription billing with
[Maxio Advanced Billing](https://developers.maxio.com/) as the system of record. It is an
additive, parallel capability: the one-time commerce flow (Catalog → Basket → Order) is
untouched. All three endpoints are JWT-authenticated; the caller's identity comes from the
token (see `POST /api/authenticate`).

| Endpoint | Description |
|----------|-------------|
| `GET /api/subscription-plans` | Lists the plans available in the configured Maxio product family. |
| `POST /api/subscriptions` | Subscribes the caller to a plan (`{ "productHandle": "…" }`, optional). Ensures a Maxio customer exists for the caller (idempotent) and enrolls them. Repeated calls for the same plan return the existing live subscription instead of creating a duplicate. |
| `GET /api/my-subscriptions` | Lists all subscriptions (any state) belonging to the caller, including plan, price, state and next billing date. |

### Configuration

The integration binds the `Maxio` configuration section. **Never commit values** — supply
them via .NET user secrets (`dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "…"`)
or environment variables / environment-specific configuration:

| Key | Env var | Purpose |
|-----|---------|---------|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Maxio API key (secret). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Maxio site subdomain; the API base URL is derived from it (`https://{subdomain}.chargify.com`, or `.chargify.eu` for the EU environment). |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Handle of the product family that contains the subscribable plans. Handles are stable across Maxio re-seeds; numeric IDs are not. |
| `Maxio:BaseUrl` | — | Optional. When set, used verbatim as the API base address instead of deriving one from the subdomain. |
| `Maxio:Environment` | `MAXIO_ENVIRONMENT` | Optional (default `US`). Only used to derive the base URL (`US` → `chargify.com`, `EU` → `chargify.eu`). |
| `Maxio:PaymentCollectionMethod` | — | Optional (default `remittance`). Collection method used at signup; `remittance` allows subscribing without capturing a card. |
| `Maxio:DefaultProductHandle` | — | Optional. Plan used when a subscription request does not name one and the family contains more than one plan. |

### Implementation notes

- `ISubscriptionBillingClient` (ApplicationCore) is the vendor-neutral seam;
  `MaxioBillingClient` (Infrastructure/Billing) implements it against the Maxio REST API
  using a typed `IHttpClientFactory` client with HTTP Basic authentication (API key as
  username).
- Idempotency: the caller's Identity user id is the Maxio **customer reference**; each
  user+plan subscription gets a deterministic **subscription reference**
  (`{userId}-{planHandle}`). Both are enforced unique by Maxio, and the client converges on
  the existing record when a create loses a race, so double clicks never produce duplicate
  customers or subscriptions.
- Tests: `tests/PublicApiIntegrationTests/SubscriptionEndpoints` exercises the endpoints
  against an in-memory fake of `ISubscriptionBillingClient` (no Maxio calls).


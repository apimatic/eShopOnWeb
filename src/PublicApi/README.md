# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription endpoints (Maxio)

The `SubscriptionEndpoints` folder adds recurring-subscription billing on top of the
one-time commerce flow, with [Maxio Advanced Billing](https://maxio.com) as the billing
system of record. All three endpoints are JWT-authenticated (same bearer token as the
rest of this API) and take the caller's identity from the token:

| Endpoint | Method | Purpose |
|---|---|---|
| `/api/subscription-plans` | GET | Lists the subscribable plans (Maxio products) in the configured product family |
| `/api/subscriptions` | POST | Subscribes the caller to a plan. Body: `{ "planHandle": "eshop-pro" }`. Idempotent — repeating the call returns the existing subscription |
| `/api/my-subscriptions` | GET | Lists the caller's subscriptions (plan, price, state, next billing date) |

### Configuration

Settings bind from the `Maxio` configuration section (`src/Infrastructure/Maxio/MaxioSettings.cs`):

| Key | Env var source | Notes |
|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Billing API key. **Secret** — never commit it |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Billing API site subdomain |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family containing the plans |
| `Maxio:BaseUrl` | — | Optional; used verbatim instead of deriving `https://{Subdomain}.chargify.com` |

Provide the secret via .NET user-secrets (Development) or environment/config overrides —
never via `appsettings*.json` values:

```bash
dotnet user-secrets set "Maxio:ApiKey" "<your key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<your subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<your family handle>" --project src/PublicApi
```

### How idempotency works

Maxio is the source of truth; no local DB mapping is required (so it survives restarts and
works with the in-memory EF Core provider):

- **Customer**: referenced deterministically as `eshop-{userId}` and looked up before creation.
- **Subscription**: referenced deterministically as `eshop-{userId}-{planHandle}` and looked up
  before creation. A live subscription is returned as-is; an ended one (canceled/expired) allows
  a fresh subscription under a suffixed reference.

Plans that don't require a payment method are enrolled with `remittance` (invoice) collection,
since this flow captures no card; plans that do require one are left to Maxio's enforcement.


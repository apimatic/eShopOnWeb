# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription Billing (Maxio)

The subscription endpoints integrate with **Maxio (Chargify) Advanced Billing** as the
billing system of record for recurring subscription plans. This is an additive capability
alongside the existing one-time commerce flow (Catalog → Basket → Order); it does not
replace it.

| Method | Route                     | Description                                                                  |
|--------|---------------------------|------------------------------------------------------------------------------|
| GET    | `/api/subscription-plans` | Lists the subscribable plans offered by the configured Maxio product family. |
| POST   | `/api/subscriptions`      | Subscribes the authenticated caller to a plan (idempotent — safe on retries). |
| GET    | `/api/my-subscriptions`   | Lists all subscriptions of the authenticated caller.                          |

All three endpoints require a JWT bearer token (obtain one via `POST /api/authenticate`).
The caller's identity is taken from the token; the eShopOnWeb user id is stored on the
Maxio customer `reference`, so a Maxio customer is created at most once per user and
repeated subscribe calls return the existing live subscription instead of duplicating it.

Subscribe request body:

```json
{ "planHandle": "eshop-pro" }
```

### Configuration

Settings bind from the `Maxio:` configuration section. **No values are committed to the
repository** — supply them via .NET user-secrets (or environment/app configuration):

| Key                            | Typical env var               | Meaning                                                                  |
|--------------------------------|-------------------------------|--------------------------------------------------------------------------|
| `Maxio:ApiKey`                 | `MAXIO_API_KEY`               | Billing API key (HTTP Basic auth username; password is the literal `X`). |
| `Maxio:Subdomain`              | `MAXIO_SITE_SUBDOMAIN`        | Site subdomain; base URL derives to `https://{subdomain}.chargify.com`.  |
| `Maxio:ProductFamilyHandle`    | `MAXIO_DEFAULT_PRODUCT_FAMILY`| Product family whose products are offered as plans.                      |
| `Maxio:BaseUrl`                | —                             | Optional override: used verbatim as the API base address when set.       |
| `Maxio:PaymentCollectionMethod`| —                             | Optional; defaults to `remittance` (invoice-based collection — the documented way to sign up paid plans without capturing a payment method). |

Example (user-secrets are stored outside the repository):

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "<your-api-key>"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "<your-subdomain>"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "<your-family-handle>"
```
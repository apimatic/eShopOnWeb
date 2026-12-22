# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing (Maxio)

The `SubscriptionEndpoints` + `Maxio` folders add recurring-subscription billing on top of the
existing one-time commerce flow, with **Maxio Advanced Billing** as the billing system of record.
This is an additive, parallel capability — it does not replace the Catalog → Basket → Order flow.

### Endpoints (JWT-authenticated)

| Endpoint | Description |
|---|---|
| `GET /api/subscription-plans` | Lists the subscribable plans (non-archived products of the configured Maxio product family). |
| `POST /api/subscriptions` | Subscribes the authenticated user to a plan (`{"planHandle": "..."}` or `{"planId": 123}`). Idempotent: provisioning a Maxio customer and enrolling are both safe to retry — a double-click never creates two customers or two subscriptions to the same plan. |
| `GET /api/my-subscriptions` | Lists the authenticated user's subscriptions (state, plan, price, next billing date). |

The caller's identity is taken from the verified JWT (never from the request body). The user name
is stored in Maxio as the customer `reference`, which is what makes customer provisioning
idempotent (Maxio enforces reference uniqueness, and customers are looked up before creation).

### Configuration (`Maxio:` section — no values are committed)

| Key | Source environment variable | Notes |
|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Basic-auth username (password is `X`). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Used to derive `https://{subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Product family containing the plans. |
| `Maxio:BaseUrl` | — | Optional override; used verbatim instead of deriving from the subdomain. |
| `Maxio:PaymentCollectionMethod` | — | Optional (`automatic` / `remittance` / `prepaid` / `invoice`). Omitted ⇒ site default. eShopOnWeb does not capture cards (no Billing.js), so sites that require a payment method at signup need `remittance`, otherwise signup returns 422 "No payment method was on file". |

In development, populate via .NET user-secrets (values never enter the repository):

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
dotnet user-secrets set --project src/PublicApi "Maxio:PaymentCollectionMethod" "remittance"
```


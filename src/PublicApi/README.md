# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription Billing (Maxio)

Recurring-subscription billing backed by [Maxio Advanced Billing](https://developers.maxio.com/) as the billing system of record. This is an additive capability alongside the one-time Catalog → Basket → Order commerce flow. The Maxio OpenAPI specification in `/maxio-spec` is the authoritative contract for every Maxio interaction.

All three endpoints are JWT-authenticated (like the rest of this API): the caller's identity comes from the token, and the eShopOnWeb username is the stable key used to derive Maxio customer/subscription references.

| Endpoint | Description |
|---|---|
| `GET /api/subscription-plans` | Lists the subscribable plans (Maxio products) in the configured product family. |
| `POST /api/subscriptions` | Subscribes the caller to a plan (`{ "productHandle": "..." }`). Idempotent — a repeated call returns the existing enrollment instead of creating a second customer or subscription. |
| `GET /api/my-subscriptions` | Lists the caller's subscriptions in Maxio (all states, including canceled/expired). |

Where it lives:

- `SubscriptionEndpoints/` — the endpoints (MinimalApi.Endpoint style, like the catalog endpoints).
- `src/Infrastructure/Maxio/` — the spec-faithful Maxio client (`MaxioBillingClient`) and the idempotent orchestration (`MaxioSubscriptionService`, implementing `IMaxioSubscriptionService` from ApplicationCore).

### Configuration

Settings bind from the `Maxio` configuration section — no credential values are stored in this repository:

| Key | Source environment variable | Notes |
|---|---|---|
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Sent as the Basic-auth username (password is `x`, per the spec). |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | Base address is derived as `https://{subdomain}.chargify.com` (the spec's default US server). |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | The Maxio product family containing the plans. |
| `Maxio:BaseUrl` | — | Optional override: when set, used verbatim instead of deriving from the subdomain. |

Load them into .NET user-secrets (values stay out of the repo), e.g.:

```bash
dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "$MAXIO_API_KEY"
dotnet user-secrets set --project src/PublicApi "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN"
dotnet user-secrets set --project src/PublicApi "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY"
```

The integration fails with a clear configuration error (naming the missing keys, never values) when invoked without them; the rest of the API is unaffected.
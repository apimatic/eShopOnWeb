# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing

Recurring subscriptions, with [Maxio Advanced Billing](../../maxio-spec/maxio/openapi.yaml) as the system of record. All three endpoints need a bearer token from `POST /api/authenticate`; the shopper is always the token's user.

| Endpoint | Result |
|----------|--------|
| `GET /api/subscription-plans` | The products of the configured Maxio product family |
| `POST /api/subscriptions` with `{"planHandle": "..."}` | `201` with the new subscription, or `200` with `alreadySubscribed: true` if the shopper already has one for that plan |
| `GET /api/my-subscriptions` | The shopper's subscriptions, newest first, including ended ones |

Errors use the same `StatusCode`/`Message` body as the rest of the API: `400` unusable request, `404` unknown plan, `422` refused (by Maxio, or because the plan needs a payment method), `502` Maxio answered unexpectedly (check the API key and handles in the log), `503` Maxio is unreachable or not configured.

### Configuration

| Key | Meaning |
|-----|---------|
| `Maxio:ApiKey` | Secret. Never put it in `appsettings*.json` |
| `Maxio:Subdomain` | `{site}` in `https://{site}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Product family whose products are the plans |
| `Maxio:BaseUrl` | Optional. Used verbatim instead of the address derived from the subdomain, e.g. for an EU-hosted site |

For local development, copy the environment variables into user-secrets (loaded only when `ASPNETCORE_ENVIRONMENT` is `Development`). From the repository root in PowerShell:

```powershell
dotnet user-secrets set Maxio:ApiKey $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set Maxio:Subdomain $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set Maxio:ProductFamilyHandle $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

Elsewhere, use `Maxio__ApiKey` style environment variables or a vault. Without these settings only the subscription endpoints fail; the rest of the API is unaffected.

### Design notes

- **No local copy of billing data.** Customers and subscriptions get a deterministic Maxio `reference` (`eshoponweb-{hash of user name}` and `{customer reference}:{plan handle}:{sequence}`). Maxio enforces that references are unique, so repeated or concurrent requests, even on different app instances, end up with one record. The sequence increases when a shopper signs up again after a subscription ended.
- **Renaming a user** gives them a new Maxio customer, just as it detaches them from their baskets and orders.
- **Payment.** No payment method is captured, so subscriptions use `remittance` collection: Maxio issues invoices instead of charging a card. Plans that require a payment method are listed with `requiresPaymentMethod: true` but cannot be subscribed to.
- **Retries.** Reads are retried on transient failures. Writes are sent once; if the answer is lost, the record is looked up by its reference.

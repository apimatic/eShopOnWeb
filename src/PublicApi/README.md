# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription endpoints

Shoppers can subscribe to recurring plans, with [Maxio Advanced Billing](https://developers.maxio.com) as the system of record. All three endpoints need a bearer token from `POST api/authenticate`; the shopper is always the token's user.

| Endpoint | Purpose |
| --- | --- |
| `GET api/subscription-plans` | Plans in the configured product family |
| `POST api/subscriptions` with `{ "planHandle": "..." }` | Subscribe. `201` when created, `200` with the existing subscription when the shopper already holds the plan |
| `GET api/my-subscriptions` | The shopper's subscriptions, including ended ones |

Errors: `400` missing plan or malformed body, `401` no valid token, `404` unknown plan, `422` plan needs a payment method or Maxio declined, `503` Maxio is unreachable or not configured (details are in the log).

### Configuration

| Key | Value |
| --- | --- |
| `Maxio:ApiKey` | API key. Secret: never put it in `appsettings*.json` |
| `Maxio:Subdomain` | The Maxio site; the API address becomes `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | The product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Used as is instead of the derived address, e.g. for sites hosted in the EU |

In development, use user-secrets (`dotnet user-secrets set Maxio:ApiKey <key> -p src/PublicApi`). Elsewhere, use environment variables such as `Maxio__ApiKey`.

### Design notes

- **Idempotency.** Nothing is stored locally. Customer and subscription references are derived from the user name and plan, and Maxio enforces that they are unique, even between simultaneous requests. A shopper can hold several different plans, but each only once; after one ends they can subscribe again.
- **Invoice billing.** Subscriptions use the `remittance` collection method because no card is captured. Maxio issues invoices rather than charging automatically. Plans marked as requiring a payment method are listed but cannot be subscribed to. `remittance` needs a site on Relationship Invoicing, which is Maxio's current architecture.
- **Resilience.** Requests are retried with back-off and limited to four at a time per app instance, matching Maxio's concurrency limit per site.

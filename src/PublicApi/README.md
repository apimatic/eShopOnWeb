# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time basket and checkout flow. Maxio is the system of record: the store keeps no subscription data of its own.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans (the products of the configured product family) |
| `POST /api/subscriptions` with `{"planHandle":"..."}` | Subscribe the signed-in shopper. `201` when newly enrolled, `200` with `alreadySubscribed: true` when repeated |
| `GET /api/my-subscriptions` | The signed-in shopper's subscriptions, including ended ones |

All three need a bearer token from `POST /api/authenticate`.

### Configuration

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Secret. From `MAXIO_API_KEY` |
| `Maxio:Subdomain` | yes, unless `BaseUrl` is set | From `MAXIO_SITE_SUBDOMAIN` |
| `Maxio:ProductFamilyHandle` | yes | From `MAXIO_DEFAULT_PRODUCT_FAMILY` |
| `Maxio:BaseUrl` | no | Used as the API base address instead of one built from the subdomain |
| `Maxio:Environment` | no | `US` (default) or `EU` |
| `Maxio:PaymentCollectionMethod` | no | Default `remittance` (invoice). Sites without Relationship Invoicing use `invoice` |

For local development, keep these in user-secrets (loaded in the `Development` environment). In PowerShell:

```powershell
dotnet user-secrets set "Maxio:ApiKey" $env:MAXIO_API_KEY --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" $env:MAXIO_SITE_SUBDOMAIN --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" $env:MAXIO_DEFAULT_PRODUCT_FAMILY --project src/PublicApi
```

Elsewhere, use environment variables such as `Maxio__ApiKey`. Without these settings the application still starts, and the subscription endpoints answer `503`.

### Behaviour

- **No duplicates.** A shopper maps to the Maxio customer with reference `eshop:<user name>`. A repeated or concurrent subscribe returns the existing subscription. Across several instances, Maxio's unique-reference rule provides the same guarantee.
- **One live subscription per plan.** A shopper may hold different plans at once. Resubscribing after a cancellation creates a new subscription. Changing plan, cancelling and metered usage are not implemented.
- **No payment capture.** Subscriptions are billed by invoice. Plans that require a payment method are listed with `requiresPaymentMethod: true` and refused with `422`.
- **Errors.** `400` missing plan handle, `404` unknown plan, `422` refused by Maxio or by the rule above, `502` unexpected Maxio response, `503` Maxio unreachable, throttling or not configured.

The Maxio contract is the OpenAPI specification in `maxio-spec/`; the client is in `src/Infrastructure/Billing/Maxio`. The automated tests stub Maxio and need no credentials.

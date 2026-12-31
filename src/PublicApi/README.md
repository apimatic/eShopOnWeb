# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.

## Subscription billing

Recurring subscriptions, with [Maxio Advanced Billing](https://www.maxio.com) as the system of record. This is separate from the basket/order flow. All endpoints need a bearer token from `POST /api/authenticate`; the caller is taken from the token.

| Endpoint | Purpose |
|---|---|
| `GET /api/subscription-plans` | Plans on offer: the products of the configured Maxio product family |
| `POST /api/subscriptions` | Subscribe to a plan: `{"planHandle": "..."}`. `201` when created, `200` with `alreadySubscribed: true` when the caller already has it |
| `GET /api/my-subscriptions` | The caller's subscriptions, newest first, including ended ones |

Errors: `400` missing plan or malformed body, `401` no valid token, `404` unknown plan, `422` plan needs a payment method or Maxio refused the request, `503` Maxio is unreachable or billing is not configured.

### Configuration

| Key | Value |
|---|---|
| `Maxio:ApiKey` | API key of the Maxio site (secret) |
| `Maxio:Subdomain` | Site subdomain; the API address becomes `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Handle of the product family that holds the plans |
| `Maxio:BaseUrl` | Optional. API base address, used instead of the one derived from the subdomain |

Never put the API key in `appsettings*.json`. For development use user-secrets, which are only loaded when `ASPNETCORE_ENVIRONMENT=Development` (bash):

```
dotnet user-secrets set "Maxio:ApiKey" "$MAXIO_API_KEY" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "$MAXIO_SITE_SUBDOMAIN" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "$MAXIO_DEFAULT_PRODUCT_FAMILY" --project src/PublicApi
```

Elsewhere use environment variables (`Maxio__ApiKey`, ...) or a vault.

### Design notes

- **Nothing is stored locally.** The Maxio customer is found by a reference derived from the user name (`eshoponweb:{user name}`), so the link survives restarts and database resets.
- **Subscribing is idempotent.** Each subscription gets the reference `{customer reference}:{plan}:{n}`, and Maxio enforces that references are unique, so double-clicks, retries and parallel servers cannot create duplicates. `n` goes up only when a shopper returns after a subscription has ended. A shopper can hold different plans at the same time.
- **Subscriptions are billed by invoice** (Maxio's `remittance` collection method), because no card is collected. Plans that require a payment method are listed with `requiresPaymentMethod: true` and refused on subscribe.
- **Separate environments need separate Maxio sites.** Two deployments that share a site would treat the same user name as the same customer.

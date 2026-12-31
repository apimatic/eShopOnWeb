# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time basket/order flow. Maxio is the system of record;
eShopOnWeb stores nothing about subscriptions.

All three endpoints require a bearer token from `POST /api/authenticate`. The shopper is always the
token's user.

| Endpoint | Purpose |
| --- | --- |
| `GET /api/subscription-plans` | Plans in the configured product family |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | Subscribe. `201` when created, `200` with `alreadySubscribed: true` when the caller already holds the plan |
| `GET /api/my-subscriptions` | The caller's subscriptions: plan, price, state, next billing date |

Errors: `400` missing or malformed body, `401` no valid token, `404` unknown plan, `422` refused
(the response says why), `503` billing unavailable or misconfigured (the log says why).

### Configuration

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | Secret |
| `Maxio:Subdomain` | yes, unless `BaseUrl` is set | US sites resolve to `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | yes | Only plans in this family are offered |
| `Maxio:BaseUrl` | no | Used as given instead of the subdomain. EU sites: `https://{subdomain}.ebilling.maxio.com` |
| `Maxio:PaymentCollectionMethod` | no | Default `remittance` (invoice). Legacy Statements sites use `invoice` |
| `Maxio:TimeoutSeconds` | no | Default 30 |

For local development use user secrets (read only when `ASPNETCORE_ENVIRONMENT=Development`);
elsewhere use environment variables such as `Maxio__ApiKey`.

```
dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<family handle>" --project src/PublicApi
```

### Behaviour to know about

- **Billing is by invoice.** No card is collected, so Maxio raises an invoice and charges nothing
  automatically. Plans marked "payment method required" are listed (`requiresPaymentMethod: true`)
  but cannot be subscribed to here.
- **No duplicates.** A shopper is the Maxio customer with reference `eshoponweb:{user name}`, and
  holds at most one subscription per plan until it ends. Requests are serialized per shopper in each
  instance, and Maxio's unique references cover races between instances.
- **Identity is the user name.** Renaming an account would detach it from its billing history, and a
  re-registered name would inherit it.
- A shopper may hold several different plans. Changing plan and cancelling are not implemented.

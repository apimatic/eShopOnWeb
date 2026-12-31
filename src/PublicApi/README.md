# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing

`SubscriptionEndpoints` adds recurring subscriptions next to the one-time checkout. [Maxio Advanced Billing](https://www.maxio.com) is the system of record; the contract is the OpenAPI specification in `/maxio-spec`. All endpoints need a bearer token from `POST /api/authenticate`.

| Endpoint | Purpose |
|---|---|
| `GET /api/subscription-plans` | The products of the configured Maxio product family |
| `POST /api/subscriptions` with `{ "planHandle": "..." }` | Subscribes the caller: `201` when created, `200` with the current subscription when the caller already has the plan |
| `GET /api/my-subscriptions` | The caller's subscriptions, including ended ones |

Errors: `400` no plan given, `404` unknown plan, `422` refused by Maxio (or the plan needs a payment method, which the shop does not capture), `503` Maxio is unreachable or not configured (see the log).

### Configuration

| Key | Value |
|---|---|
| `Maxio:ApiKey` | API key of the site. Secret: use user-secrets or an environment variable (`Maxio__ApiKey`), never `appsettings.json` |
| `Maxio:Subdomain` | Subdomain of the site |
| `Maxio:ProductFamilyHandle` | Handle of the product family that holds the plans |
| `Maxio:BaseUrl` | Optional. Used as is instead of `https://{Subdomain}.chargify.com`, for example for a site in the EU environment |

```
dotnet user-secrets set "Maxio:ApiKey" "<api key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<handle>" --project src/PublicApi
```

User-secrets are only read in the `Development` environment.

### Behavior worth knowing

- **Idempotency** rests on Maxio's unique `reference` values, not on local state: `eshopweb:{user name}` for customers and `eshopweb:{customer id}:{plan}:{last ended subscription id}` for subscriptions. It therefore holds across restarts and app instances. Changing these formats disconnects existing shoppers from their subscriptions.
- A shopper can hold several plans at once, but only one live subscription per plan. Ended subscriptions (`canceled`, `expired`, `failed_to_create`, `trial_ended`) can be followed by a new one.
- Subscriptions use the `remittance` collection method: Maxio invoices the shopper instead of charging a card.

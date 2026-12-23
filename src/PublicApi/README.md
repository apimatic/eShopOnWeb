# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions are offered next to the one-time catalog/basket/order flow. Maxio Advanced Billing is
the system of record: plans, customers and subscriptions live in Maxio and are read from it on every request;
nothing is mirrored into the eShopOnWeb databases.

| Endpoint | Purpose |
|----------|---------|
| `GET api/subscription-plans` | Plans of the configured product family (archived products excluded), cheapest first. |
| `POST api/subscriptions` | Subscribes the caller. Body: `{ "planHandle": "<handle>" }` (or `{ "planId": <id> }`). `201` when created, `200` with `"created": false` when the caller already has an ongoing subscription to that plan. |
| `GET api/my-subscriptions` | The caller's subscriptions, newest first (plan, price, state, next billing date). |

All three require a bearer token from `POST api/authenticate`; the subscriber is always the user in the token.

### Configuration

Settings are bound from the `Maxio` section. None has a default and none belongs in a committed file.

| Key | Meaning |
|-----|---------|
| `Maxio:ApiKey` | Maxio API key (sent as the HTTP Basic user name, password `x`). |
| `Maxio:Subdomain` | Site subdomain; the API base address is derived as `https://{subdomain}.chargify.com`. |
| `Maxio:ProductFamilyHandle` | Handle of the product family whose products are the plans. |
| `Maxio:BaseUrl` | Optional. Used verbatim as the API base address instead of the derived one (EU-hosted sites: `https://{subdomain}.ebilling.maxio.com`; also handy for a test double). |

For local development keep them in user-secrets (the project already has a `UserSecretsId`):

```
dotnet user-secrets set "Maxio:ApiKey" "<api key>" --project src/PublicApi
dotnet user-secrets set "Maxio:Subdomain" "<subdomain>" --project src/PublicApi
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<family handle>" --project src/PublicApi
```

Elsewhere use environment variables (`Maxio__ApiKey`, `Maxio__Subdomain`, ...) or your secret store. Without
these settings the API still starts; the subscription endpoints answer `503` and a warning is logged at startup.

### How it works

* **Contract.** `Infrastructure/Billing/Maxio/MaxioClient` is a hand-written typed client for exactly the
  operations used, each named after its `operationId` in the Maxio OpenAPI specification (`maxio-spec/`):
  `readSite`, `listProductsForProductFamily`, `readCustomerByReference`, `createCustomer`, `listSubscriptions`,
  `findSubscription`, `createSubscription`.
* **Identity.** A shopper maps to the Maxio customer whose `reference` is `eshoponweb-buyer:{user name}`
  (lower-cased) - the same buyer id the basket and order flows use, so the link survives restarts.
* **Idempotency.** Subscribing is "ensure", not "create": requests of one shopper are serialised in-process, the
  customer is looked up by reference before it is created, an ongoing subscription to the plan is returned as-is,
  and every new subscription carries a deterministic `reference`. Maxio rejects a duplicate customer or
  subscription reference, so even two API instances racing each other end up with one customer and one
  subscription.
* **Payment.** No payment method is captured, so subscriptions are created with
  `payment_collection_method: remittance` (invoice billing).
* **Failures.** Reads are retried with backoff; a write is never blindly replayed. Errors are returned as
  RFC 7807 problem responses: `400` invalid request, `404` unknown plan, `422` refused by Maxio (with its
  reasons), `502` Maxio rejected our credentials or answered off-contract, `503` Maxio unreachable or billing not
  configured.

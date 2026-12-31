# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.



## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions, with Maxio as the system of record. This runs alongside the one-time
Catalog → Basket → Order flow and does not change it. All endpoints require a bearer token from
`POST api/authenticate`; the shopper is always the one named in the token.

| Endpoint | Purpose |
|----------|---------|
| `GET api/subscription-plans` | Plans in the configured product family |
| `POST api/subscriptions` `{"planHandle":"..."}` | Subscribe: `201` when created, `200` with `alreadySubscribed: true` when an ongoing subscription to that plan exists |
| `GET api/my-subscriptions` | The shopper's subscriptions: plan, price, state, next billing date |

Errors: `400` no `planHandle`, `404` plan not in the catalog, `422` Maxio refused the signup (for
example, the plan requires a card, which this API does not collect), `502`/`503` billing unavailable
or misconfigured.

### Configuration

| Key | Value |
|-----|-------|
| `Maxio:ApiKey` | API key |
| `Maxio:Subdomain` | Site subdomain |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered as plans |
| `Maxio:BaseUrl` | Optional. Used verbatim instead of `https://{subdomain}.chargify.com` (needed for EU-hosted sites) |

Use user-secrets in development (`dotnet user-secrets set "Maxio:ApiKey" "<key>" --project src/PublicApi`)
or environment variables (`Maxio__ApiKey`) elsewhere. Without these settings the rest of the API runs
normally and the subscription endpoints answer `503`.

### Behaviour

- The Maxio customer `reference` is the eShopOnWeb user name, lower-cased. No local mapping is stored.
- Plans that do not require a payment method are billed by invoice (`remittance`, or `invoice` on
  sites without Relationship Invoicing), so a new subscription carries an open balance.
- No duplicates: requests for one shopper are serialized in-process, and across instances Maxio
  refuses a second customer or subscription with the same `reference`.
- Reads are retried on transient failures. Writes are never replayed; an unknown outcome is resolved
  by looking the record up.

### Tests

`dotnet test` needs no Maxio access. To run the end-to-end test against the site in user-secrets
(creates a test user and subscription, then cancels it), set `MAXIO_SANDBOX_TESTS=1`.

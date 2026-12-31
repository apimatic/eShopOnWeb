# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring plans, alongside the one-time basket and order flow. Maxio is the system of record; nothing
about subscriptions is stored in the eShopOnWeb databases. The API contract used is the OpenAPI
specification in `maxio-spec/`.

All three endpoints need a bearer token from `POST api/authenticate`. The shopper is taken from the token.

| Endpoint | Result |
|----------|--------|
| `GET api/subscription-plans` | Plans (products) in the configured product family |
| `POST api/subscriptions` with `{"planHandle":"..."}` | `201` new subscription, or `200` with `alreadySubscribed: true` if the plan is already held |
| `GET api/my-subscriptions` | The caller's subscriptions, newest first, including ended ones |

Errors: `400` no `planHandle`, `404` unknown plan, `422` refused by Maxio (message included),
`503` billing not configured or unavailable.

### Configuration

| Key | Purpose |
|-----|---------|
| `Maxio:ApiKey` | API key (secret) |
| `Maxio:Subdomain` | Site subdomain; the API address becomes `https://{subdomain}.chargify.com` |
| `Maxio:ProductFamilyHandle` | Product family whose products are offered |
| `Maxio:BaseUrl` | Optional. Used verbatim as the API address instead of the subdomain (e.g. EU hosting or a mock) |

Locally, use user secrets (loaded in the Development environment); elsewhere, environment variables
such as `Maxio__ApiKey`, or Key Vault. From the repository root, in PowerShell:

```powershell
@{ 'Maxio:ApiKey' = $env:MAXIO_API_KEY
   'Maxio:Subdomain' = $env:MAXIO_SITE_SUBDOMAIN
   'Maxio:ProductFamilyHandle' = $env:MAXIO_DEFAULT_PRODUCT_FAMILY } |
  ConvertTo-Json | dotnet user-secrets set --project src/PublicApi | Out-Null
```

The host starts without these settings and logs a warning; only the subscription endpoints fail.

### Behaviour worth knowing

- A shopper is linked to Maxio by the customer reference `eshoponweb:{user name}`, so renaming a user
  detaches them from their subscriptions.
- Repeating a subscribe never buys twice: requests are serialised per shopper, a live subscription to
  the plan is returned as is, and subscription references are unique in Maxio across API instances.
- A shopper may hold different plans at once. Changing or cancelling a plan is not implemented here.
- No card details are collected. Plans that don't require a payment method are billed by invoice
  (`remittance`, or `invoice` on legacy sites). Plans that require one are sent without that override, and
  Maxio's refusal is returned as `422`.

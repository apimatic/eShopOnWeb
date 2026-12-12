# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Subscription billing (Maxio Advanced Billing)

Recurring subscriptions run alongside the one-time Catalog → Basket → Order flow. Maxio Advanced Billing
is the system of record: nothing about a shopper's subscriptions is stored locally.

| Endpoint | Auth | Purpose |
| --- | --- | --- |
| `GET /api/subscription-plans` | JWT | Plans offered: the products of the configured Maxio product family |
| `POST /api/subscriptions` `{ "planHandle": "..." }` | JWT | Subscribe the caller. `201` when created, `200` when the caller already holds a live subscription to that plan (repeats are safe) |
| `GET /api/my-subscriptions` | JWT | The caller's subscriptions: plan, price, state, next billing date |

The caller is identified by the token's name claim. Get a token from `POST /api/authenticate`.

### Configuration

Bound from the `Maxio` section. The host refuses to start if a required key is missing or blank.

| Key | Required | Notes |
| --- | --- | --- |
| `Maxio:ApiKey` | yes | API key (HTTP Basic username) |
| `Maxio:Subdomain` | yes, unless `Maxio:BaseUrl` is set | Site subdomain; the base URL is derived from it |
| `Maxio:ProductFamilyHandle` | yes | Product family whose products are the offered plans |
| `Maxio:BaseUrl` | no | When set, used verbatim as the API base address |

In development, keep these in user-secrets (`dotnet user-secrets set "Maxio:ApiKey" "<value>"` from this
folder). When present, the environment variables `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and
`MAXIO_DEFAULT_PRODUCT_FAMILY` also feed these keys at the lowest precedence. Never commit values.

The no-card flow creates subscriptions with invoice-based collection: `remittance`, or `invoice` on legacy
statement sites, detected from the site. Maxio invoices the customer instead of charging a card.

### Building

The Maxio .NET SDK is not on NuGet. It ships as source inside the `maxio` Claude Code plugin, and
`src/Infrastructure` references it by path. If the plugin is not beside this clone, build with
`-p:MaxioSdkProject=<path to MaxioAdvancedBilling.csproj>`.

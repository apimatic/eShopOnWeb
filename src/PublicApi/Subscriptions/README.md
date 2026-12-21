# Subscription billing (Maxio Advanced Billing)

This folder adds an **additive** recurring-subscription capability to PublicApi. The
existing Catalog → Basket → Order flow is untouched. Maxio is the billing system of
record: no subscription state is persisted locally, so the API always reflects Maxio.

## Configuration

Settings are bound from the `Maxio:` section (see `MaxioSettings.cs`):

| Key | Source | Purpose |
| --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | Basic-auth username (password is the literal `x`, per spec) |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | `{site}` in the spec's `https://{site}.chargify.com` server template |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | Catalog family whose products are offered as plans |
| `Maxio:BaseUrl` | optional | Absolute HTTP(S) base URL used verbatim instead of the server template |

In Development the values are read from .NET user-secrets (`dotnet user-secrets set
"Maxio:ApiKey" ... --project src/PublicApi`). Never put their values in `appsettings*.json`,
launch profiles, scripts, fixtures, or commits.

## Endpoints (all require a JWT bearer token)

| Endpoint | Description |
| --- | --- |
| `GET /api/subscription-plans` | Active plans in the configured product family, with price, interval and price-point id |
| `POST /api/subscriptions` | Body `{ "planHandle": "<handle from the plans endpoint>" }`; `productHandle` is accepted as an alias |
| `GET /api/my-subscriptions` | Subscriptions belonging to the caller's billing customer |

`POST` returns `201` for a new subscription and `200` with `isExisting: true` when the
same user/plan was already subscribed. Both shapes contain plan, price, state and next
billing date (`nextBillingDate` from `next_assessment_at`, falling back to
`current_period_ends_at`).

## Identity and idempotency

- The stable user key comes from the JWT `nameid` claim (falling back to the legacy
  `name` claim used by older eShopOnWeb tokens). It becomes the Maxio customer
  `reference`, never an email address or a numeric local id.
- `EnsureCustomer` looks the customer up by `reference` before creating it with
  `POST /customers.json`. Maxio rejects a duplicate reference, and that race is handled
  by re-reading the customer.
- A singleton in-process gate serializes read-then-create for a given user. Before
  creating, any live (non terminal-state) subscription for the same plan is returned
  instead of enrolling again. A 400/422 from Maxio triggers one more read to adopt a
  subscription created by another process.
- Card data is never collected or forwarded. `GET /site.json` determines whether the
  site uses Relationship Invoicing: `payment_collection_method` is `remittance` there
  and `invoice` on legacy Statements sites. Both are values from the spec's
  `Collection-Method` enum.

## Spec mapping

The spec in `maxio-spec/maxio/openapi.yaml` is the contract. Operations used:

| Operation id | Path |
| --- | --- |
| `readSite` | `GET /site.json` |
| `listProductFamilies` | `GET /product_families.json` |
| `listProducts` | `GET /products.json?page&per_page` |
| `listProductPricePoints` | `GET /products/{product_id}/price_points.json` |
| `readCustomerByReference` | `GET /customers/lookup.json?reference` |
| `createCustomer` | `POST /customers.json` |
| `listCustomerSubscriptions` | `GET /customers/{customer_id}/subscriptions.json` |
| `createSubscription` | `POST /subscriptions.json` |

`BasicAuth` (`api_key:x`) and the US `https://{site}.chargify.com` server template come
from the spec's top-level `security` and `x-server-configuration`. Errors use the spec's
`errors` shape (`Error-List-Response` / `Error-Array-Map-Response`).

## Running locally

```bash
export DOTNET_ROLL_FORWARD=Major
export UseOnlyInMemoryDatabase=true
cd src/PublicApi
DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true \
  ASPNETCORE_URLS="https://localhost:52783;http://localhost:52784" \
  ASPNETCORE_ENVIRONMENT=Development \
  dotnet bin/Debug/net8.0/PublicApi.dll
```

Get a token from `POST /api/authenticate` (`demouser@microsoft.com` /
`Pass@word1` in a freshly seeded in-memory database), then send it as
`Authorization: Bearer <token>`. The storefront's cookie does not work here.
The in-memory provider resets users (and therefore Maxio customer references) on every
restart; with SQL Server the user ids are stable.
